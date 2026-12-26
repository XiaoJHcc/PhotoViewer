using System;
using System.Collections.Generic;
using System.Linq;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 分析栏宿主：把主 VM 的可见性、即时计算开关、当前图与展示会话的图像上报共享
/// <see cref="AnalysisPresenter"/>，与 macOS/iPad/Windows 共用同一份编排。
/// </summary>
internal sealed class AndroidAnalysisHost : IAnalysisHost
{
    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session;

    /// <summary>绑定主 VM 与展示会话。</summary>
    /// <param name="main">共享主 VM。</param>
    /// <param name="session">展示加载会话。</param>
    public AndroidAnalysisHost(MainViewModel main, PhotoLoadSession session)
    {
        _main = main;
        _session = session;
    }

    /// <summary>分析栏是否可见。</summary>
    public bool AnalysisVisible { get; private set; }
    /// <summary>DINO 即时计算开关（设置页）。</summary>
    public bool ImmediateCompute => _main.Settings.AnalysisImmediateCompute;
    /// <summary>CV 即时计算开关（设置页）。</summary>
    public bool ImmediateCvCompute => _main.Settings.AnalysisImmediateCvCompute;
    /// <summary>当前照片。</summary>
    public ImageFile? CurrentFile => _main.CurrentFile;
    /// <summary>当前展示图（原片或增强图；当前文件尚未真正上屏时为空）。</summary>
    public DecodedImage? DisplayImage => _session.ImageFor(_main.CurrentFile?.File);
    /// <summary>当前展示图是否增强图。</summary>
    public bool EnhancedDisplay => _session.IsDisplaying(_main.CurrentFile?.File) && _session.EnhancedDisplay;
    /// <summary>当前展示图是否为代理或顶替预览（单图 CV 回写闸）。</summary>
    public bool DisplayIsSubstituteOrProxy => _session.IsDisplaying(_main.CurrentFile?.File)
        && (_session.IsProxy || _session.IsSubstitute);
    /// <summary>缩略图通道是否忙（未提取回退让位）。</summary>
    public bool ThumbnailsBusy => _main.FileVM.ThumbnailList.IsThumbnailLoadingBusy();

    /// <summary>宿主状态变化。</summary>
    public event Action? HostChanged;

    /// <summary>更新可见性并通知 presenter。</summary>
    /// <param name="visible">是否可见。</param>
    public void SetVisible(bool visible)
    {
        if (AnalysisVisible == visible) return;
        AnalysisVisible = visible;
        Raise();
    }

    /// <summary>通知 presenter 重新路由（切图/展示图变化/设置变化）。</summary>
    public void Raise() => HostChanged?.Invoke();
}

/// <summary>
/// Android 分析栏：按共享 <see cref="AnalysisPanelGeometry"/> 排布中心/对焦细节预览、直方图与
/// 当前版本的诊断瓦片；瓦片自绘，细节裁剪走共享 <see cref="DisplayCrop"/>（代理期留空）。
/// 诊断瓦片点按落准星并交给共享 presenter；细节预览在按下/真实悬停时点亮绿框，抬起或离开即清除，双击定位主图。
/// </summary>
internal sealed class AndroidAnalysisPanel : View
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidAnalysisPanel));

    private readonly AnalysisPresenter _presenter;
    private readonly PhotoLoadSession _session;
    private readonly MainViewModel _main;
    private readonly Paint _textPaint;
    private readonly Paint _placeholderPaint;
    private readonly Paint _crosshairPaint;
    private readonly Dictionary<DecodedImage, Bitmap> _images = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<AnalysisTile, ((DecodedImage? Source, double U, double V, int Pixels) Key, Bitmap? Bitmap)> _detailCrops = [];
    private readonly Dictionary<AnalysisTile, LayoutRect> _frames = [];
    private readonly Dictionary<AnalysisTile, int> _frameOrder = [];
    private readonly Dictionary<AnalysisTile, RectF> _badgeRects = [];
    private bool _horizontal = true;
    private bool _compact;
    private double _tileSize;
    private double _availableMain;
    private double _startInset;
    private bool _disposed;

    private AnalysisTile? _pointerDetail;
    private AnalysisTile? _hoverDetail;
    private AnalysisTile? _pressedTile;
    private AnalysisTile? _diagnosticDownTile;
    private AnalysisTile? _lastDetailUpTile;
    private long _lastDetailUpTime;
    private int _activePointerId = -1;
    private long _ownerDownTime;
    private bool _ownerStartedOnDetail;
    private float _downX;
    private float _downY;
    private bool _pointerMoved;
    private DecodedImage? _histogramLogged;

    private AnalysisTile? ActiveDetail => _activePointerId >= 0 ? _pointerDetail : _hoverDetail;

    /// <summary>瓦片数量变化（对焦点出现/消失）时通知宿主重新分区。</summary>
    internal event Action? TileCountChanged;
    /// <summary>活动细节目标变化后通知宿主更新主图绿框。</summary>
    internal event Action? DetailChanged;
    /// <summary>细节预览双击：把主图定位到该瓦片中心并放大到物理 100%。</summary>
    internal event Action<double, double>? DetailFocusRequested;

    /// <summary>瓦片数量（当前 presenter 顺序）。</summary>
    internal int TileCount => _presenter.Tiles.Count;
    /// <summary>当前是否有活动细节目标（指针悬停或触控按下）。</summary>
    internal bool DetailActive => ActiveDetail != null;
    /// <summary>活动瓦片的裁剪中心（归一化），不取手指在瓦片内的落点。</summary>
    internal (double U, double V) DetailPoint => ActiveDetail is { } tile ? (tile.CenterU, tile.CenterV) : (.5, .5);
    /// <summary>活动瓦片的 Sony 对焦框宽（归一化）；无对焦框为 null。</summary>
    internal double? DetailFrameWidth => ActiveDetail?.FocusFrameWidth;
    /// <summary>活动瓦片的 Sony 对焦框高（归一化）；无对焦框为 null。</summary>
    internal double? DetailFrameHeight => ActiveDetail?.FocusFrameHeight;
    /// <summary>当前瓦片布局（dp），验收脚本按它构造落点。</summary>
    internal IReadOnlyDictionary<AnalysisTile, LayoutRect> Frames => _frames;
    /// <summary>当前瓦片顺序，验收脚本按它挑细节/诊断瓦片。</summary>
    internal IReadOnlyList<AnalysisTile> Tiles => _presenter.Tiles;
    /// <summary>细节裁剪方形边长（源像素）；主图绿框按它乘当前视口缩放。</summary>
    internal int CropPixels => Math.Max(1, (int)Math.Round(_tileSize * AndroidUiTheme.Density(Context!)));
    /// <summary>当前瓦片边长（dp，验收读取）。</summary>
    internal double TileSize => _tileSize;

    /// <summary>建立分析栏并订阅 presenter。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="presenter">共享分析 presenter。</param>
    /// <param name="session">展示加载会话。</param>
    /// <param name="main">共享主 VM（当前文件判定）。</param>
    public AndroidAnalysisPanel(Context context, AnalysisPresenter presenter, PhotoLoadSession session,
        MainViewModel main) : base(context)
    {
        _presenter = presenter;
        _session = session;
        _main = main;
        _textPaint = AndroidUiTheme.TextPaint(context, DesignTokens.AnalysisBadgeFontSize,
            AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisBadgeForeground));
        _placeholderPaint = AndroidUiTheme.TextPaint(context, DesignTokens.AnalysisBadgeFontSize,
            AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisPlaceholder));
        _crosshairPaint = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisCrosshair),
            Math.Max(1, AndroidUiTheme.Dp(context, DesignTokens.AnalysisTileBorderWidth)));
        SetWillNotDraw(false);
        Clickable = true;
        _presenter.TilesChanged += OnTilesChanged;
        _presenter.CrosshairChanged += OnTilesChanged;
    }

    /// <summary>分析栏“空白点击清准星”入口（主图点按与面板空白共用）。</summary>
    internal void ClearCrosshair()
    {
        _presenter.ClearCrosshair();
        ClearDetail();
    }

    /// <summary>清除当前活动细节目标（悬停、按下与诊断落点一并结束）。</summary>
    internal void ClearDetail()
    {
        _activePointerId = -1;
        _pressedTile = null;
        _diagnosticDownTile = null;
        _pointerDetail = null;
        _hoverDetail = null;
        _detailCrops.Clear();
        TrimImages();
        DetailChanged?.Invoke();
        Invalidate();
    }

    /// <summary>位图变化后重绘。</summary>
    private void OnTilesChanged()
        => Post(() =>
        {
            if (_disposed) return;
            TrimImages();
            Invalidate();
            if ((_pointerDetail != null && !_presenter.Tiles.Contains(_pointerDetail))
                || (_hoverDetail != null && !_presenter.Tiles.Contains(_hoverDetail)))
                ClearDetail();
            if (_presenterTileCount != _presenter.Tiles.Count)
            {
                _presenterTileCount = _presenter.Tiles.Count;
                TileCountChanged?.Invoke();
            }
        });

    private int _presenterTileCount = -1;

    /// <summary>按行/列与可用主轴长度重排瓦片（dp）。</summary>
    /// <param name="horizontal">是否行布局。</param>
    /// <param name="availableMain">主轴可用长度（dp）。</param>
    /// <param name="startInset">首瓦片前导让位（dp，安全区）。</param>
    /// <param name="crossPadding">交叉轴内侧留白（dp）；手机竖屏取一份行内间距，其余形态取面板内边距。</param>
    /// <param name="compact">是否小布局（手机形态）标签样式。</param>
    internal void Arrange(bool horizontal, double availableMain, double startInset, double? crossPadding = null,
        double maxTileSize = double.PositiveInfinity, double mainPadding = AnalysisPanelGeometry.Padding,
        bool compact = false)
    {
        _horizontal = horizontal;
        _compact = compact;
        var badgeStyle = AnalysisPanelGeometry.BadgeStyle(_compact);
        _textPaint.TextSize = AndroidUiTheme.Sp(Context!, badgeStyle.FontSize);
        _placeholderPaint.TextSize = AndroidUiTheme.Sp(Context!, badgeStyle.FontSize);
        _availableMain = Math.Max(1, availableMain);
        _startInset = Math.Max(0, startInset);
        double padding = crossPadding ?? AnalysisPanelGeometry.Padding;
        var tiles = _presenter.Tiles;
        _tileSize = Math.Min(maxTileSize, AnalysisPanelGeometry.TileSize(_availableMain, tiles.Count, mainPadding));
        _frames.Clear();
        _frameOrder.Clear();
        for (int index = 0; index < tiles.Count; index++)
        {
            double offset = _startInset + AnalysisPanelGeometry.TileOffset(index, _tileSize, mainPadding);
            _frames[tiles[index]] = horizontal
                ? new LayoutRect(offset, padding, _tileSize, _tileSize)
                : new LayoutRect(padding, offset, _tileSize, _tileSize);
            _frameOrder[tiles[index]] = index;
        }
        _presenterTileCount = tiles.Count;
        TrimImages();
        Invalidate();
    }

    /// <summary>绘制所有瓦片。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        float density = (float)AndroidUiTheme.Density(Context!);
        var tileStyle = AnalysisPanelGeometry.TileStyle(_compact);
        var badgeStyle = AnalysisPanelGeometry.BadgeStyle(_compact);
        var tiles = _presenter.Tiles;
        _badgeRects.Clear();
        float borderWidth = Math.Max(1f, AndroidUiTheme.Dp(Context!, tileStyle.BorderWidth));
        float halfBorder = borderWidth / 2f;
        float frameRadius = Math.Max(0f,
            (float)((tileStyle.OuterCornerRadius - tileStyle.BorderWidth / 2.0) * density));
        float innerRadius = (float)(tileStyle.InnerCornerRadius * density);
        var tileBackground = AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisTileBackground);
        foreach (var tile in tiles)
        {
            if (!_frames.TryGetValue(tile, out var frame)) continue;
            var outer = ToRectF(frame, density);
            var frameRect = new RectF(outer.Left + halfBorder, outer.Top + halfBorder,
                outer.Right - halfBorder, outer.Bottom - halfBorder);
            var content = new RectF(outer.Left + borderWidth, outer.Top + borderWidth,
                outer.Right - borderWidth, outer.Bottom - borderWidth);
            AndroidUiTheme.DrawRounded(canvas, content, innerRadius, tileBackground);
            bool diagnostic = tile.Kind == AnalysisTileKind.Diagnostic;
            var diagRect = diagnostic ? FitAspectRect(content, _presenter.AspectRatio) : content;
            Bitmap? source = tile.Kind == AnalysisTileKind.Detail ? DetailSource(tile) : ImageFor(tile);
            canvas.Save();
            using var clip = new Path();
            clip.AddRoundRect(content, innerRadius, innerRadius, Path.Direction.Cw!);
            canvas.ClipPath(clip);
            if (diagnostic)
            {
                var background = BitmapFor(tile.Background);
                if (background != null)
                    DrawImage(canvas, background, diagRect, (float)DesignTokens.AnalysisBackgroundAlpha, true);
                if (source != null) DrawImage(canvas, source, diagRect, 1f, false);
                DrawShakeField(canvas, tile.ShakeField, diagRect, density);
                if (_presenter.CrosshairU is { } u && _presenter.CrosshairV is { } v)
                    DrawCrosshair(canvas, diagRect, u, v, density, _crosshairPaint);
            }
            else
            {
                if (tile.Kind == AnalysisTileKind.Histogram && !ReferenceEquals(_histogramLogged, tile.Source))
                {
                    _histogramLogged = tile.Source;
                    if (Logger.IsEnabled(LogLevel.Debug))
                        Logger.LogDebug("[Native] 直方图源 (width={Width}, height={Height}, pixels={Pixels}, bitmap={HasBitmap})",
                            tile.Source?.Width, tile.Source?.Height, tile.Source?.Pixels.Length, source != null);
                }
                if (source != null) DrawImage(canvas, source, content, 1f, true);
            }
            if (source == null && tile.ShakeField == null && string.IsNullOrEmpty(tile.Placeholder) == false)
            {
                AndroidUiTheme.DrawCentered(canvas, tile.Placeholder, _placeholderPaint, content.CenterX(),
                    content.CenterY() + _placeholderPaint.TextSize * .36f, content.Width() - 8 * density);
            }
            canvas.Restore();

            bool activeDetail = tile.Kind == AnalysisTileKind.Detail && ReferenceEquals(tile, ActiveDetail);
            var borderColor = activeDetail
                ? AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisHighlight)
                : AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisTileBorder);
            if (borderColor.A > 0)
            {
                using var borderPaint = AndroidUiTheme.Paint(borderColor, borderWidth);
                canvas.DrawRoundRect(frameRect, frameRadius, frameRadius, borderPaint);
            }

            // 左上角药丸角标。
            string label = tile.ShortLabel;
            if (!string.IsNullOrEmpty(label))
            {
                float outerOffset = (float)(badgeStyle.OuterOffset * density);
                float padX = (float)(badgeStyle.PaddingX * density);
                float pillHeight = (float)(badgeStyle.Height * density);
                float maxWidth = Math.Max(0f, outer.Width() - outerOffset * 2f);
                float pillWidth = Math.Min(maxWidth, _textPaint.MeasureText(label) + padX * 2f);
                var pill = new RectF(outer.Left + outerOffset, outer.Top + outerOffset,
                    outer.Left + outerOffset + pillWidth, outer.Top + outerOffset + pillHeight);
                float badgeRadius = Math.Min((float)(badgeStyle.CornerRadius * density),
                    Math.Min(pill.Width(), pill.Height()) / 2f);
                AndroidUiTheme.DrawRounded(canvas, pill, badgeRadius,
                    AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisBadgeBackground));
                AndroidUiTheme.DrawCentered(canvas, label, _textPaint, pill.CenterX(),
                    AndroidUiTheme.GlyphBaseline(_textPaint, pill.CenterY()),
                    Math.Max(0f, pill.Width() - padX * 2f));
                _badgeRects[tile] = pill;
            }
        }
    }

    /// <summary>取诊断/直方图瓦片的原生位图（同一源引用只编码一次）。</summary>
    private Bitmap? ImageFor(AnalysisTile tile) => BitmapFor(tile.Source);

    /// <summary>共享 DecodedImage → Bitmap 的瓦片缓存（按源引用，不释放源）。</summary>
    private Bitmap? BitmapFor(DecodedImage? source)
    {
        if (source == null) return null;
        if (_images.TryGetValue(source, out var cached)) return cached;
        var bitmap = AndroidBitmapConverter.FromDecodedImage($"analysis-{source.GetHashCode()}-{source.Width}x{source.Height}", source);
        if (bitmap != null)
        {
            if (_images.Count > 64) TrimImages();
            _images[source] = bitmap;
        }
        return bitmap;
    }

    /// <summary>移除当前活跃瓦片未引用的位图缓存项，交由 GC 回收（共享源由外部持有）。</summary>
    private void TrimImages()
    {
        if (_images.Count == 0) return;
        var active = new HashSet<DecodedImage>(ReferenceEqualityComparer.Instance);
        foreach (var tile in _presenter.Tiles)
        {
            if (tile.Source != null) active.Add(tile.Source);
            if (tile.Background != null) active.Add(tile.Background);
        }
        var stale = new List<DecodedImage>();
        foreach (var key in _images.Keys)
        {
            if (!active.Contains(key)) stale.Add(key);
        }
        foreach (var key in stale) _images.Remove(key);
    }

    /// <summary>细节预览裁剪：代理期与当前文件未上屏时留空，裁剪中心恒为该瓦片自身的归一化中心。</summary>
    private Bitmap? DetailSource(AnalysisTile tile)
    {
        var source = !_session.IsDisplaying(_main.CurrentFile?.File) || _session.IsProxy || _session.IsSubstitute
            ? null
            : _session.Image;
        int pixels = Math.Max(1, (int)Math.Round(_tileSize * AndroidUiTheme.Density(Context!)));
        // 裁剪中心恒为该瓦片自身的中心（对焦点/画面中心）；手指落点只决定活动目标，不移动裁剪中心。
        double u = tile.CenterU;
        double v = tile.CenterV;
        var key = (source, u, v, pixels);
        if (_detailCrops.TryGetValue(tile, out var cached) && cached.Key == key) return cached.Bitmap;
        if (source == null || !source.TryAcquire())
        {
            _detailCrops[tile] = (key, null);
            return null;
        }
        DecodedImage? crop = null;
        try { crop = DisplayCrop.CropSquare(source, source.Orientation, u, v, pixels); }
        finally { source.Release(); }
        if (crop == null)
        {
            _detailCrops[tile] = (key, null);
            return null;
        }
        try
        {
            var bitmap = AndroidBitmapConverter.FromDecodedImage($"detail-{u:0.###}-{v:0.###}-{pixels}", crop);
            _detailCrops[tile] = (key, bitmap);
            return bitmap;
        }
        finally { crop.Dispose(); }
    }

    /// <summary>按照片原宽高比在矩形内居中 letterbox；非正宽高比按 1:1 处理。</summary>
    private static RectF FitAspectRect(RectF content, double aspectRatio)
    {
        var fitted = AnalysisPanelGeometry.FitAspect(content.Left, content.Top, content.Width(), content.Height(), aspectRatio);
        return new RectF((float)fitted.X, (float)fitted.Y, (float)fitted.MaxX, (float)fitted.MaxY);
    }

    /// <summary>把位图铺满目标矩形（不裁切、不拉伸），可切换平滑插值与透明度。</summary>
    private static void DrawImage(Canvas canvas, Bitmap? bitmap, RectF dst, float alpha, bool filter)
    {
        if (bitmap == null || bitmap.IsRecycled) return;
        using var paint = new Paint(filter ? PaintFlags.FilterBitmap : 0) { FilterBitmap = filter };
        paint.Alpha = (int)Math.Clamp(alpha * 255, 0, 255);
        canvas.DrawBitmap(bitmap, new Rect(0, 0, bitmap.Width, bitmap.Height), dst, paint);
    }

    /// <summary>绘制共享准星：坐标映射到 letterbox 后的内容矩形，单臂 12dp 并夹在矩形内不越界。</summary>
    internal static void DrawCrosshair(Canvas canvas, RectF rect, double u, double v, float density, Paint paint)
    {
        float width = rect.Width();
        float height = rect.Height();
        if (width <= 0 || height <= 0) return;
        float centerX = (float)Math.Round(Math.Clamp(u, 0, 1) * width);
        float centerY = (float)Math.Round(Math.Clamp(v, 0, 1) * height);
        float arm = (float)(DesignTokens.AnalysisCrosshairArm * density);
        float armV = Math.Min(arm, height / 2f);
        float armH = Math.Min(arm, width / 2f);
        float top = Math.Max(0, centerY - armV);
        float verticalLength = Math.Min(height - top, armV * 2f);
        float left = Math.Max(0, centerX - armH);
        float horizontalLength = Math.Min(width - left, armH * 2f);
        float x = rect.Left + centerX;
        float y = rect.Top + centerY;
        canvas.DrawLine(x, rect.Top + top, x, rect.Top + top + verticalLength, paint);
        canvas.DrawLine(rect.Left + left, y, rect.Left + left + horizontalLength, y, paint);
    }

    /// <summary>叠加抖动矢量场：32×32 网格逐格画定长线段，配色与 Mac/iOS/Windows 同源。</summary>
    internal static void DrawShakeField(Canvas canvas, ShakeField? field, RectF rect, float density)
    {
        if (field == null || field.Diagonal <= 0f) return;
        if (rect.Width() <= 0 || rect.Height() <= 0) return;
        const int Grid = CvGridResult.GridSize;
        float cellWidth = rect.Width() / Grid;
        float cellHeight = rect.Height() / Grid;
        float half = Math.Min(cellWidth, cellHeight) * 0.5f * 0.85f;
        if (half < 0.5f * density) return;
        using var paint = AndroidUiTheme.Paint(Color.White, 1.4f * density);
        for (int gy = 0; gy < Grid; gy++)
        {
            for (int gx = 0; gx < Grid; gx++)
            {
                int index = gy * Grid + gx;
                if (index >= field.Mask.Length || !field.Mask[index]) continue;
                float width = field.Width[index];
                float direction = field.Direction[index];
                if (float.IsNaN(width) || float.IsNaN(direction)) continue;
                float dragR = width / field.Diagonal;
                if (dragR < CvHeatmap.DragRMinDisplay) continue;
                float rLocal = field.LocalConsistency.Length > index ? field.LocalConsistency[index] : float.NaN;
                float contrast = field.Contrast.Length > index ? CvHeatmap.ContrastFactor(field.Contrast[index]) : 1f;
                var (red, green, blue) = CvHeatmap.ColorForShake(dragR, rLocal, contrast);
                paint.Color = Color.Rgb(red, green, blue);
                float cx = rect.Left + (gx + 0.5f) * cellWidth;
                float cy = rect.Top + (gy + 0.5f) * cellHeight;
                float dx = (float)Math.Cos(direction) * half;
                float dy = (float)Math.Sin(direction) * half;
                canvas.DrawLine(cx - dx, cy - dy, cx + dx, cy + dy, paint);
            }
        }
    }

    /// <summary>
    /// 直接触控：按下即点亮落点瓦片，滑动时切换到新瓦片、滑出即清除，抬起/取消清除；
    /// 诊断瓦片只把未超过触控容差的完整点按当作落准星，避免滑动释放误点。
    /// </summary>
    /// <param name="e">事件。</param>
    /// <returns>消费。</returns>
    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _activePointerId = e.GetPointerId(0);
                _ownerDownTime = e.EventTime;
                _downX = e.GetX();
                _downY = e.GetY();
                _pointerMoved = false;
                PressAt(_downX, _downY, IsHoverPointer(e));
                return true;

            case MotionEventActions.PointerDown:
                // 只有第一根手指是 owner；后续手指不夺走活动目标。
                return true;

            case MotionEventActions.Move:
            {
                int index = e.FindPointerIndex(_activePointerId);
                if (index < 0) return true;
                float x = e.GetX(index);
                float y = e.GetY(index);
                if (IsHoverPointer(e)) _hoverDetail = HitDetail(x, y);
                if (!_pointerMoved)
                {
                    float slop = ViewConfiguration.Get(Context!)?.ScaledTouchSlop ?? 8;
                    _pointerMoved = Math.Abs(x - _downX) > slop || Math.Abs(y - _downY) > slop;
                }
                MoveTo(x, y);
                return true;
            }

            case MotionEventActions.PointerUp:
            {
                int index = e.ActionIndex;
                if (index < 0 || index >= e.PointerCount || e.GetPointerId(index) != _activePointerId)
                    return true;
                ReleaseAt(e.GetX(index), e.GetY(index), e.EventTime);
                return true;
            }

            case MotionEventActions.Up:
            {
                int index = e.FindPointerIndex(_activePointerId);
                if (index < 0) return true;
                ReleaseAt(e.GetX(index), e.GetY(index), e.EventTime);
                return true;
            }

            case MotionEventActions.Cancel:
                if (_activePointerId < 0 || e.EventTime < _ownerDownTime) return true;
                _activePointerId = -1;
                _pressedTile = null;
                _diagnosticDownTile = null;
                _pointerDetail = null;
                _hoverDetail = null;
                RefreshDetail();
                return true;

            default:
                return true;
        }
    }

    /// <summary>真实鼠标/触控板悬停：进入或移动时点亮细节瓦片，离开时清除；不做触控合成悬停。</summary>
    /// <param name="e">悬停事件。</param>
    /// <returns>消费。</returns>
    public override bool OnHoverEvent(MotionEvent? e)
    {
        if (e == null) return false;
        if (!IsHoverPointer(e)) return base.OnHoverEvent(e);
        if (_activePointerId >= 0) return true;
        switch (e.ActionMasked)
        {
            case MotionEventActions.HoverEnter:
            case MotionEventActions.HoverMove:
                SetHoverDetail(HitDetail(e.GetX(), e.GetY()));
                return true;
            case MotionEventActions.HoverExit:
                SetHoverDetail(null);
                return true;
            default:
                return base.OnHoverEvent(e);
        }
    }

    /// <summary>按下：细节瓦片立即成为 owner 的活动目标；诊断瓦片记录起点；空白保持无目标。</summary>
    private void PressAt(float x, float y, bool pointerSource)
    {
        var tile = HitTile(x, y);
        _pressedTile = tile;
        _ownerStartedOnDetail = tile?.Kind == AnalysisTileKind.Detail;
        _diagnosticDownTile = tile?.Kind == AnalysisTileKind.Diagnostic ? tile : null;
        _pointerDetail = _ownerStartedOnDetail ? tile : null;
        _hoverDetail = pointerSource && _ownerStartedOnDetail ? tile : null;
        RefreshDetail();
    }

    /// <summary>滑动：从细节起手才按 frame 命中切换；从诊断/空白起手不自动点亮细节。</summary>
    private void MoveTo(float x, float y)
    {
        var tile = HitTile(x, y);
        if (ReferenceEquals(tile, _pressedTile) == false)
        {
            _pressedTile = tile;
            _diagnosticDownTile = null;
        }
        _pointerDetail = _ownerStartedOnDetail && tile?.Kind == AnalysisTileKind.Detail ? tile : null;
        RefreshDetail();
    }

    /// <summary>抬起：清除活动目标；同一细节瓦片上的快速二次点按定位主图。</summary>
    private void ReleaseAt(float x, float y, long eventTime)
    {
        var tile = HitTile(x, y);
        var detail = _ownerStartedOnDetail && tile?.Kind == AnalysisTileKind.Detail ? tile : null;
        var diagnostic = _diagnosticDownTile != null && tile?.Kind == AnalysisTileKind.Diagnostic ? tile : null;

        _pointerDetail = null;
        _activePointerId = -1;
        RefreshDetail();

        if (detail != null && !_pointerMoved)
        {
            if (ReferenceEquals(_lastDetailUpTile, detail) && eventTime - _lastDetailUpTime <= 280)
            {
                _lastDetailUpTile = null;
                DetailFocusRequested?.Invoke(detail.CenterU, detail.CenterV);
            }
            else
            {
                _lastDetailUpTile = detail;
                _lastDetailUpTime = eventTime;
            }
        }
        else
        {
            _lastDetailUpTile = null;
        }

        if (!_pointerMoved && diagnostic != null && ReferenceEquals(diagnostic, _diagnosticDownTile))
        {
            float density = (float)AndroidUiTheme.Density(Context!);
            float borderWidth = Math.Max(1f, AndroidUiTheme.Dp(Context!, DesignTokens.AnalysisTileBorderWidth));
            var outer = ToRectF(_frames[diagnostic], density);
            var innerContent = new RectF(outer.Left + borderWidth, outer.Top + borderWidth,
                outer.Right - borderWidth, outer.Bottom - borderWidth);
            var diagRect = FitAspectRect(innerContent, _presenter.AspectRatio);
            if (_badgeRects.TryGetValue(diagnostic, out var badge) && badge.Contains(x, y))
            {
                _presenter.ClearCrosshair();
            }
            else if (diagRect.Contains(x, y))
            {
                double u = (x - diagRect.Left) / Math.Max(1, diagRect.Width());
                double v = (y - diagRect.Top) / Math.Max(1, diagRect.Height());
                _presenter.OnTileClicked(Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1));
            }
            else
            {
                _presenter.ClearCrosshair();
            }
        }
        else if (!_ownerStartedOnDetail && diagnostic == null && tile == null && !_pointerMoved)
        {
            _presenter.ClearCrosshair();
        }

        _pressedTile = null;
        _diagnosticDownTile = null;
        _ownerStartedOnDetail = false;
    }

    /// <summary>活动细节变化时才通知宿主，避免滑动过程中重复重算绿框。</summary>
    private void RefreshDetail()
    {
        var active = ActiveDetail;
        if (ReferenceEquals(active, _lastNotifiedDetail)) { Invalidate(); return; }
        _lastNotifiedDetail = active;
        DetailChanged?.Invoke();
        Invalidate();
    }

    private AnalysisTile? _lastNotifiedDetail;

    /// <summary>设置悬停目标（仅细节瓦片会点亮）。</summary>
    private void SetHoverDetail(AnalysisTile? tile)
    {
        if (ReferenceEquals(tile, _hoverDetail)) return;
        _hoverDetail = tile;
        RefreshDetail();
    }

    /// <summary>命中的瓦片（不区分类型）。</summary>
    private AnalysisTile? HitTile(float xPx, float yPx)
    {
        float density = (float)AndroidUiTheme.Density(Context!);
        float x = xPx / density;
        float y = yPx / density;
        foreach (var tile in _presenter.Tiles)
        {
            if (!_frames.TryGetValue(tile, out var frame)) continue;
            if (x >= frame.X && x <= frame.MaxX && y >= frame.Y && y <= frame.MaxY) return tile;
        }
        return null;
    }

    /// <summary>命中的细节瓦片（悬停只认细节预览）。</summary>
    private AnalysisTile? HitDetail(float xPx, float yPx)
    {
        var tile = HitTile(xPx, yPx);
        return tile?.Kind == AnalysisTileKind.Detail ? tile : null;
    }

    /// <summary>悬停只接受真实指针来源；触屏事件即使伪装成 hover 也不合成。</summary>
    private static bool IsHoverPointer(MotionEvent e)
    {
        var source = e.Source;
        if ((source & InputSourceType.Touchscreen) == InputSourceType.Touchscreen) return false;
        return (source & InputSourceType.Mouse) == InputSourceType.Mouse
            || (source & InputSourceType.Touchpad) == InputSourceType.Touchpad
            || (source & InputSourceType.Trackball) == InputSourceType.Trackball;
    }

    /// <summary>窗口不可见或失活时立即清除活动目标（ANALYSIS-04）。</summary>
    protected override void OnWindowVisibilityChanged(ViewStates visibility)
    {
        base.OnWindowVisibilityChanged(visibility);
        if (visibility != ViewStates.Visible) ClearDetail();
    }

    /// <summary>窗口失去焦点时清除悬停/按下状态，避免残留绿框。</summary>
    /// <param name="hasWindowFocus">是否仍有窗口焦点。</param>
    public override void OnWindowFocusChanged(bool hasWindowFocus)
    {
        base.OnWindowFocusChanged(hasWindowFocus);
        if (!hasWindowFocus) ClearDetail();
    }

    private static RectF ToRectF(LayoutRect rect, float density) => new(
        (float)rect.X * density, (float)rect.Y * density,
        (float)rect.MaxX * density, (float)rect.MaxY * density);

    /// <summary>释放订阅与位图（位图由转换缓存持有，面板不释放共享源）。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _presenter.TilesChanged -= OnTilesChanged;
            _presenter.CrosshairChanged -= OnTilesChanged;
            _detailCrops.Clear();
            _images.Clear();
        }
        base.Dispose(disposing);
    }
}
