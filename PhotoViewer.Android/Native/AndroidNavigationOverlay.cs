using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using PhotoViewer.Android.Backdrop;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 放大指示器（导航图，IMAGE-06）：缩略图本体即无内边距的 G2 连续圆角矩形，贴主图适应区右下角，
/// 外层由 <see cref="BackdropShapeOutlineProvider"/> + <see cref="View.Elevation"/> 承接柔和投影，
/// <see cref="View.ClipToOutline"/> 给出与高光逐像素对齐的圆角裁切。画布自底向上依次是缩略图、
/// 贴底的极轻渐暗保护层、白色四角同心圆角可见框、叠在缩略图内部底部居中的等宽百分比，以及最外沿的
/// <see cref="BackdropHighlightRenderer"/> 0.5dp 液态玻璃边缘高光（API 33+ 走 45° AGSL 着色器，
/// API 24–32 自动回落均匀加色描边）；尺寸、圆角、线宽、字号与最小视觉边长取共享
/// <see cref="NavigationIndicatorGeometry"/> 的宽/紧凑两套规格。
/// 白框可单指拖动定位：按下视觉框内保留相对真实视口中心的抓取偏移，按在框外先把框心移到触点；
/// 出现第二指立即让位给主图捏合。
/// </summary>
internal sealed class AndroidNavigationOverlay : View
{
    private readonly Paint _framePaint;
    private readonly Paint _labelPaint;
    private readonly Paint _bitmapPaint = new(PaintFlags.FilterBitmap | PaintFlags.Dither | PaintFlags.AntiAlias);
    private readonly Paint _scrimPaint = new(PaintFlags.AntiAlias);
    private readonly Path _framePath = new();
    private readonly float[] _frameRadii = new float[8];
    private readonly BackdropShapeOutline _outline;
    private readonly BackdropShapeOutlineProvider _outlineProvider;
    private readonly BackdropHighlightRenderer _highlightRenderer = new();
    private readonly BackdropHighlight _highlight;
    private NavigationIndicatorStyle _style = NavigationIndicatorGeometry.Wide;
    private bool _disposed;
    private LinearGradient? _scrimShader;
    private float _scrimHeightPx;
    private int _scrimViewHeight;
    private float _density = 1f;
    private float _shadowElevation;
    private bool _compact;
    private Bitmap? _bitmap;
    private double _navWidthDp, _navHeightDp;
    private (double X, double Y, double Width, double Height) _viewport;
    private string _zoomText = "100%";
    private string? _spokenZoom;
    private Action<double, double>? _centerRequested;
    private bool _dragging;
    private double _grabX, _grabY;

    /// <summary>导航图当前位图（验收核对）。</summary>
    internal Bitmap? Bitmap => _bitmap;
    /// <summary>导航图逻辑尺寸（dp）：宿主外框即缩略图本体，无内边距。</summary>
    internal (double Width, double Height) NavSize => (_navWidthDp, _navHeightDp);
    /// <summary>可见框矩形（dp，相对导航图）。</summary>
    internal (double X, double Y, double Width, double Height) ViewportRect => _viewport;
    /// <summary>百分比文本。</summary>
    internal string ZoomText => _zoomText;
    /// <summary>当前是否为紧凑（手机）形态。</summary>
    internal bool IsCompact => _compact;

    /// <summary>创建导航图视图。</summary>
    /// <param name="context">宿主上下文。</param>
    public AndroidNavigationOverlay(Context context) : base(context)
    {
        _framePaint = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorNavFrame), 1);
        _labelPaint = AndroidUiTheme.TextPaint(context, DesignTokens.NavPercentFontSize,
            AndroidUiTheme.FromToken(DesignTokens.ColorNavFrame), bold: true);
        // 等宽数字：缩放百分比逐帧变化时不抖动字宽。
        _labelPaint.FontFeatureSettings = "tnum";
        var initialShape = new BackdropRoundedRectangle((float)_style.CornerRadius, BackdropCornerStyle.Continuous);
        _outline = new BackdropShapeOutline(initialShape);
        _outlineProvider = new BackdropShapeOutlineProvider(initialShape);
        _highlight = new BackdropHighlight(
            widthDp: (float)DesignTokens.ShellGlassAndroidButtonHighlightWidth,
            alpha: 1f,
            style: new BackdropDefaultHighlightStyle(
                color: AndroidUiTheme.FromToken(DesignTokens.ShellGlassAndroidButtonHighlightColor),
                angle: (float)DesignTokens.ShellGlassAndroidButtonHighlightAngle,
                falloff: (float)DesignTokens.ShellGlassAndroidButtonHighlightFalloff));
        OutlineProvider = _outlineProvider;
        ClipToOutline = true;
        ApplyStyle(compact: false);
        SetWillNotDraw(false);
        Clickable = true;
        ContentDescription = Strings.Hint.ZoomIndicator;
    }

    /// <summary>绑定导航图定位回调。</summary>
    /// <param name="centerRequested">归一化点定位回调。</param>
    internal void Wire(Action<double, double> centerRequested) => _centerRequested = centerRequested;

    /// <summary>更新导航图内容、可见框与形态。</summary>
    /// <param name="bitmap">导航图位图（可为 null，保持旧图）。</param>
    /// <param name="navWidth">导航图宽（dp）。</param>
    /// <param name="navHeight">导航图高（dp）。</param>
    /// <param name="viewport">可见区域（dp，导航图坐标）。</param>
    /// <param name="zoomText">百分比文本。</param>
    /// <param name="compact">是否处于手机紧凑形态。</param>
    internal void SetState(Bitmap? bitmap, double navWidth, double navHeight,
        (double X, double Y, double Width, double Height) viewport, string zoomText, bool compact)
    {
        if (bitmap != null)
        {
            _bitmap = bitmap;
            Elevation = _shadowElevation;
        }
        if (_compact != compact) ApplyStyle(compact);
        _navWidthDp = navWidth;
        _navHeightDp = navHeight;
        _viewport = viewport;
        if (_spokenZoom != zoomText)
        {
            _spokenZoom = zoomText;
            _zoomText = zoomText;
            ContentDescription = Strings.Hint.ZoomIndicatorValue(zoomText);
        }
        Invalidate();
    }

    /// <summary>清空位图（无照片时释放引用，位图由 GC 处理）。</summary>
    internal void Clear()
    {
        _bitmap = null;
        Elevation = 0;
        Invalidate();
    }

    /// <summary>导航图宿主总尺寸（dp）：直接等于缩略图尺寸，不含外框内边距或外挂文字高度。</summary>
    internal (double Width, double Height) HostSize => HostSizeFor(_navWidthDp, _navHeightDp);

    /// <summary>按缩略图尺寸计算宿主外框（dp）：无边框、无内边距，宿主即缩略图本体。</summary>
    /// <param name="navWidth">缩略图宽（dp）。</param>
    /// <param name="navHeight">缩略图高（dp）。</param>
    /// <returns>宿主宽高。</returns>
    internal static (double Width, double Height) HostSizeFor(double navWidth, double navHeight)
        => (navWidth, navHeight);

    /// <summary>尺寸落定后刷新外轮廓，保证圆角投影与裁切跟随当前形状。</summary>
    /// <param name="w">新宽（px）。</param>
    /// <param name="h">新高（px）。</param>
    /// <param name="oldw">旧宽（px）。</param>
    /// <param name="oldh">旧高（px）。</param>
    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        InvalidateOutline();
    }

    /// <summary>绘制缩略图、底部渐暗、白色四角同心圆角可见框、百分比与最外沿玻璃高光（从底到顶）。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (_disposed || Width <= 0 || Height <= 0) return;
        float density = _density;

        // 1) 缩略图铺满宿主：G2 连续圆角裁切由 ClipToOutline 完成，不留内边距。
        // 缩略图不可得时不画白框、百分比与外沿高光，避免用空框冒充当前位置（IMAGE-06）。
        if (_bitmap is not { IsRecycled: false } bitmap) return;
        using (var source = new Rect(0, 0, bitmap.Width, bitmap.Height))
        using (var target = new RectF(0, 0, Width, Height))
            canvas.DrawBitmap(bitmap, source, target, _bitmapPaint);

        // 2) 底部极轻渐暗保护层：贴底，从透明渐变到 color.nav.scrim。
        float scrimHeight = (float)(Math.Min(_style.ScrimHeight, _navHeightDp) * density);
        if (scrimHeight > 0)
        {
            if (_scrimShader == null || Math.Abs(scrimHeight - _scrimHeightPx) > .5f || Height != _scrimViewHeight)
            {
                var previous = _scrimShader;
                _scrimShader = new LinearGradient(0, Height - scrimHeight, 0, Height,
                    Color.Transparent, AndroidUiTheme.FromToken(DesignTokens.ColorNavScrim), Shader.TileMode.Clamp!);
                _scrimPaint.SetShader(_scrimShader);
                previous?.Dispose();
                _scrimHeightPx = scrimHeight;
                _scrimViewHeight = Height;
            }
            canvas.DrawRect(0, Height - scrimHeight, Width, Height, _scrimPaint);
        }

        // 3) 白色可见框：共享几何给出视觉框与四角同心圆角，描边路径向内缩半个线宽。
        var visual = NavigationIndicatorGeometry.ComputeVisualViewportRect(
            _viewport.X, _viewport.Y, _viewport.Width, _viewport.Height,
            _navWidthDp, _navHeightDp, _style.FrameMinExtent);
        if (visual.Width > 0 && visual.Height > 0)
        {
            var radii = NavigationIndicatorGeometry.ComputeConcentricCornerRadii(
                visual, _navWidthDp, _navHeightDp, _style.CornerRadius, _style.FrameMinCornerRadius);
            float half = _framePaint.StrokeWidth / 2;
            float left = (float)(visual.X * density) + half;
            float top = (float)(visual.Y * density) + half;
            float right = (float)(visual.MaxX * density) - half;
            float bottom = (float)(visual.MaxY * density) - half;
            if (right - left >= 1 && bottom - top >= 1)
            {
                _frameRadii[0] = _frameRadii[1] = InsetRadius(radii.TopLeft, density, half);
                _frameRadii[2] = _frameRadii[3] = InsetRadius(radii.TopRight, density, half);
                _frameRadii[4] = _frameRadii[5] = InsetRadius(radii.BottomRight, density, half);
                _frameRadii[6] = _frameRadii[7] = InsetRadius(radii.BottomLeft, density, half);
                _framePath.Reset();
                _framePath.AddRoundRect(left, top, right, bottom, _frameRadii, Path.Direction.Cw!);
                canvas.DrawPath(_framePath, _framePaint);
            }
        }

        // 4) 百分比：缩略图内部底部居中，位于白框之上；等宽数字、白色前景与轻文字阴影。
        float labelHeight = (float)(_style.LabelHeight * density);
        float labelCenterY = Height - (float)(_style.PercentBottomInset * density) - labelHeight / 2;
        float baseline = labelCenterY;
        if (_labelPaint.GetFontMetrics() is { } metrics) baseline -= (metrics.Ascent + metrics.Descent) / 2;
        float horizontalInset = (float)(_style.PercentHorizontalInset * density);
        AndroidUiTheme.DrawCentered(canvas, _zoomText, _labelPaint, Width / 2f, baseline,
            Math.Max(1, Width - horizontalInset * 2));

        // 5) 液态玻璃边缘高光：沿 G2 连续圆角轮廓向内叠加 0.5dp 加色高光（同主屏玻璃按钮高光配方），
        // 位于渐暗层之上以保持底边通透，且 Add 混合叠在纯白可见框上仍为纯白。
        _outline.Update(Width, Height, density);
        _highlightRenderer.Draw(canvas, _outline, _highlight);
    }

    /// <summary>
    /// 单指点按/拖动导航图：按下视觉框内保留相对真实视口中心的抓取偏移，按在框外先把框心移到触点；
    /// 多指触控立即取消拖动，把捏合让给主图（IMAGE-06）。
    /// </summary>
    /// <param name="e">事件。</param>
    /// <returns>是否消费。</returns>
    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        if (e.PointerCount > 1)
        {
            _dragging = false;
            return false;
        }

        double density = _density;
        double x = e.GetX() / density;
        double y = e.GetY() / density;
        if (x < 0 || y < 0 || x > _navWidthDp || y > _navHeightDp)
        {
            _dragging = false;
            return false;
        }

        if (e.ActionMasked == MotionEventActions.Down)
        {
            var visual = NavigationIndicatorGeometry.ComputeVisualViewportRect(
                _viewport.X, _viewport.Y, _viewport.Width, _viewport.Height,
                _navWidthDp, _navHeightDp, _style.FrameMinExtent);
            bool inside = x >= visual.X && x <= visual.MaxX && y >= visual.Y && y <= visual.MaxY;
            _grabX = inside ? x - (_viewport.X + _viewport.Width / 2) : 0;
            _grabY = inside ? y - (_viewport.Y + _viewport.Height / 2) : 0;
            _dragging = true;
            if (!inside) MoveCenterTo(x, y);
            return true;
        }

        if (e.ActionMasked == MotionEventActions.Move && _dragging)
        {
            MoveCenterTo(x, y);
            return true;
        }

        if (e.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
        {
            _dragging = false;
            return true;
        }

        return false;
    }

    /// <summary>把可见框中心移到触点（保留抓取偏移），并换算成归一化图像点。</summary>
    /// <param name="x">触点横坐标（dp）。</param>
    /// <param name="y">触点纵坐标（dp）。</param>
    private void MoveCenterTo(double x, double y)
    {
        if (_navWidthDp <= 0 || _navHeightDp <= 0 || _viewport.Width <= 0 || _viewport.Height <= 0) return;
        double centerX = x - _grabX;
        double centerY = y - _grabY;
        double left = Math.Clamp(centerX - _viewport.Width / 2, 0, Math.Max(0, _navWidthDp - _viewport.Width));
        double top = Math.Clamp(centerY - _viewport.Height / 2, 0, Math.Max(0, _navHeightDp - _viewport.Height));
        _centerRequested?.Invoke(
            Math.Clamp((left + _viewport.Width / 2) / _navWidthDp, 0, 1),
            Math.Clamp((top + _viewport.Height / 2) / _navHeightDp, 0, 1));
    }

    /// <summary>按宽/紧凑形态写入描边、字号、投影与圆角轮廓。</summary>
    /// <param name="compact">是否处于手机紧凑形态。</param>
    private void ApplyStyle(bool compact)
    {
        _compact = compact;
        _style = NavigationIndicatorGeometry.StyleFor(compact);
        _density = (float)AndroidUiTheme.Density(Context!);

        _framePaint.StrokeWidth = Math.Max(1f, (float)(_style.FrameThickness * _density));
        // 轻暗影保证白框在亮色画面上依然清晰；半径与文字阴影同一量级，不做扩散。
        _framePaint.SetShadowLayer(2f * _density, 0, 0, AndroidUiTheme.FromToken(DesignTokens.ColorNavShadow));
        _labelPaint.TextSize = AndroidUiTheme.Sp(Context!, _style.PercentFontSize);
        _labelPaint.SetShadowLayer(2.5f * _density, 0, _density, Color.Argb(166, 0, 0, 0));

        // 外层投影：Elevation 由 G2 轮廓生成，模糊半径随形态（12 / 8）缩放；裁切与高光共用同一形状。
        var shape = new BackdropRoundedRectangle((float)_style.CornerRadius, BackdropCornerStyle.Continuous);
        _outline.Shape = shape;
        _outlineProvider.Shape = shape;
        _shadowElevation = (float)(_style.ShadowBlur * _density);
        Elevation = _bitmap == null ? 0 : _shadowElevation;
        _scrimPaint.SetShader(null);
        _scrimShader?.Dispose();
        _scrimShader = null;
        _scrimHeightPx = 0;
        _scrimViewHeight = 0;
        InvalidateOutline();
        Invalidate();
    }

    /// <summary>释放高光着色器、轮廓路径与画笔资源。</summary>
    /// <param name="disposing">是否释放托管包装资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            if (Handle != IntPtr.Zero) OutlineProvider = null;
            _highlightRenderer.Dispose();
            _outline.Path.Dispose();
            _outlineProvider.Dispose();
            _scrimPaint.SetShader(null);
            _scrimShader?.Dispose();
            _scrimShader = null;
            _framePaint.Dispose();
            _labelPaint.Dispose();
            _bitmapPaint.Dispose();
            _scrimPaint.Dispose();
            _framePath.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>四角圆角向内缩半个线宽，保持描边整体落在视觉框内。</summary>
    /// <param name="radiusDp">共享几何给出的圆角（dp）。</param>
    /// <param name="density">屏幕密度。</param>
    /// <param name="halfStroke">半个线宽（px）。</param>
    /// <returns>描边路径圆角（px）。</returns>
    private static float InsetRadius(double radiusDp, float density, float halfStroke)
        => Math.Max(0, (float)(radiusDp * density) - halfStroke);
}
