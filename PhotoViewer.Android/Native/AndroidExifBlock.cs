using System;
using System.Collections.Generic;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Graphics.Drawables.Shapes;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Shape;
using PhotoViewer.Android.Backdrop;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 栏位背景材质（SHELL-12@android）：API 31 及以上从共享照片层取样，按 blur → 单 pass 色调矩阵
/// （合并 <c>shell.bar.vibrancy.saturation</c> 与 <c>color.bar.overlay</c> × <c>shell.bar.overlay.opacity</c>）
/// 绘制；API 24–30 不取样，只画这层正式色层。产品路径不截屏、不用 <c>PixelCopy</c>、不做离屏拷贝。
/// </summary>
internal sealed class AndroidBarScrim : View
{
    private readonly AndroidPhotoMaterial? _material;
    private readonly AndroidPhotoMaterial.Consumer? _materialConsumer;
    private readonly int[] _location = new int[2];

    /// <summary>建一个栏底材质视图。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="material">共享照片层材质；null 表示不取样，只画色层（检查与低版本路径）。</param>
    public AndroidBarScrim(Context context, AndroidPhotoMaterial? material = null) : base(context)
    {
        _material = material;
        _materialConsumer = material?.CreateConsumer();
        ImportantForAccessibility = ImportantForAccessibility.No;
    }

    /// <summary>栏底色层的实际颜色（验收读取）：两种分级都铺这层同一色层。</summary>
    internal Color ColorForChecks => AndroidUiTheme.BarOverlay;

    /// <summary>本视图是否走真实照片层材质（验收读取；API 24–30 恒为 false）。</summary>
    internal bool UsesPhotoMaterialForChecks => _materialConsumer is not null;

    /// <summary>本视图实际取样的源（验收读取：与根视图照片层同一份 <see cref="IBackdrop"/>；不取样时为 null）。</summary>
    internal IBackdrop? BackdropSourceForChecks => _material?.Source;

    /// <summary>绘制栏底材质：先裁到自身边界；API 31+ 单 pass 材质已含栏底色，API 24–30 或未取样时回退铺正式色层。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        // 取样画的是整层，必须先裁到本视图边界；漏了会画到别处，且 Canvas 裁剪不会自动收回。
        int save = canvas.Save();
        try
        {
            canvas.ClipRect(0, 0, Width, Height);
            if (!(_materialConsumer?.Draw(canvas, BackdropDrawContext.ForView(this, _location)) ?? false))
                canvas.DrawColor(AndroidUiTheme.BarOverlay);
        }
        finally
        {
            canvas.RestoreToCount(save);
        }
    }

    /// <summary>释放本视图的效果 scope 并注销离屏占用。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _materialConsumer?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// EXIF 摘要块（TOOLBAR-05）：项目、内边距与整项裁剪取共享 <see cref="ExifBlockGeometry"/>；
/// 横排为带衬底的块，竖排无衬底变体直接放在栏背景上，容器宽度为项目固有宽、文字在容器内尾部截断。
/// 横排衬底分两态：独立浮在照片上时完整复用栏底配方（API 31 及以上取样，API 24–30 只铺正式栏底色层）；
/// 落在栏底之内时不再取样，只以形态圆角（宽形态取 <c>toolbar.exif.cornerRadius</c>、手机形态取 <c>toolbar.exif.compact.cornerRadius</c>）裁出 <c>color.toolbar.exif.overlay</c> 浅白半透叠色。
/// 两态都无边框；无衬底变体始终完全透明、不取样。圆角由本视图画布裁出。
/// 整块只有一个点按目标并直达 EXIF 详情（TOOLBAR-06）。
/// </summary>
internal sealed class AndroidExifBlock : View
{
    private readonly Paint _labelPaint;
    private readonly Paint _valuePaint;
    private readonly MaterialShapeDrawable _backdrop;
    private readonly AndroidPhotoMaterial? _material;
    private readonly int[] _location = new int[2];
    private readonly Path _materialClip = new();
    private readonly RectF _materialBounds = new();
    private AndroidPhotoMaterial.Consumer? _materialConsumer;
    private IReadOnlyList<ExifDisplayEntry> _items = Array.Empty<ExifDisplayEntry>();
    private int _visibleCount;
    private bool _horizontal = true;
    private bool _bare;
    private bool _useBarMaterial;
    private readonly bool _compact;

    /// <summary>整块点击（进入 EXIF 详情）。</summary>
    internal event Action? ExifActivated;

    /// <summary>建 EXIF 块。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="material">共享照片层材质；null 表示不取样，只用正式色层（检查路径）。</param>
    /// <param name="useBarMaterial">初始是否完整复用栏位背景材质；默认叠浅白半透块底色。</param>
    /// <param name="compact">是否使用手机形态圆角（false 为宽形态圆角）。</param>
    public AndroidExifBlock(Context context, AndroidPhotoMaterial? material = null, bool useBarMaterial = false,
        bool compact = false) : base(context)
    {
        _material = material;
        _compact = compact;
        _labelPaint = AndroidUiTheme.TextPaint(context, DesignTokens.ToolbarExifLabelFontSize, AndroidUiTheme.TextSecondary);
        _valuePaint = AndroidUiTheme.TextPaint(context, DesignTokens.ToolbarExifValueFontSize, AndroidUiTheme.TextPrimary, bold: true);
        var shape = new ShapeAppearanceModel.Builder()
            .SetAllCornerSizes((float)AndroidUiTheme.Dp(context, ExifBlockGeometry.CornerRadiusFor(_compact)))
            .Build();
        _backdrop = new MaterialShapeDrawable(shape);
        _useBarMaterial = useBarMaterial;
        SyncMaterial();
        ApplyLayering();
        Clickable = true;
        Focusable = true;
        ContentDescription = Strings.Toolbar.ExifDetail;
        Click += (_, _) => ExifActivated?.Invoke();
    }

    /// <summary>当前显示的 EXIF 项（验收读取）。</summary>
    internal IReadOnlyList<ExifDisplayEntry> Items => _items;

    /// <summary>整块圆角（dp，验收读取）：按宽/手机形态取共享 EXIF 块几何。</summary>
    internal double CornerRadiusDpForChecks => ExifBlockGeometry.CornerRadiusFor(_compact);

    /// <summary>
    /// 是否完整复用栏位背景材质：手机竖屏且分析栏关闭、独立浮在照片上时为 <see langword="true"/>；
    /// 宽形态横排与手机竖屏分析栏开启（落在栏底之内）时为 <see langword="false"/>，只叠浅白半透色。
    /// </summary>
    internal bool UseBarMaterial
    {
        get => _useBarMaterial;
        set
        {
            if (_useBarMaterial == value) return;
            _useBarMaterial = value;
            SyncMaterial();
            ApplyLayering();
            Invalidate();
        }
    }

    /// <summary>衬底色层（验收读取；无衬底变体仍返回对应色层，绘制由视图背景决定）。</summary>
    internal Color BackdropColorForChecks => UseBarMaterial
        ? AndroidUiTheme.BarOverlay
        : new Color(_backdrop.FillColor?.DefaultColor ?? 0);

    /// <summary>是否使用衬底（验收读取）。</summary>
    internal bool HasBackdropForChecks => !_bare;

    /// <summary>本视图是否走真实照片层材质（验收读取；无衬底变体与 API 24–30 恒为 false）。</summary>
    internal bool UsesPhotoMaterialForChecks => _materialConsumer is not null;

    /// <summary>本视图实际取样的源（验收读取：与根视图照片层同一份 <see cref="IBackdrop"/>；不取样时为 null）。</summary>
    internal IBackdrop? BackdropSourceForChecks => UsesPhotoMaterialForChecks ? _material?.Source : null;

    /// <summary>实际显示的项数（整项裁剪后）。</summary>
    internal int ShownItemCount => Math.Min(_items.Count, Math.Max(0, _visibleCount));

    /// <summary>同步内容与变体；只改文本与绘制，不改变外部几何。</summary>
    /// <param name="items">启用的 EXIF 项。</param>
    /// <param name="horizontal">是否横排。</param>
    /// <param name="bare">是否无衬底变体。</param>
    /// <param name="visibleCount">实际显示的整项数（无衬底纵排的裁剪结果）。</param>
    internal void SetContent(IReadOnlyList<ExifDisplayEntry> items, bool horizontal, bool bare, int visibleCount)
    {
        _items = items;
        _horizontal = horizontal;
        _bare = bare;
        _visibleCount = Math.Clamp(visibleCount, 0, items.Count);
        SyncMaterial();
        UpdateBackground();
        Invalidate();
    }

    /// <summary>按分态管理照片层取样消费者：只有独立浮在照片上时持有，栏内叠色与无衬底变体都释放。</summary>
    private void SyncMaterial()
    {
        if (!_useBarMaterial || _bare)
        {
            _materialConsumer?.Dispose();
            _materialConsumer = null;
            return;
        }

        if (_materialConsumer is null && _material is { } material)
        {
            _materialConsumer = material.CreateConsumer();
        }
    }

    /// <summary>按分态选择衬底色层：独立态为栏底色层，栏内叠色为浅白半透块底色。</summary>
    private void ApplyLayering()
    {
        _backdrop.FillColor = ColorStateList.ValueOf(_useBarMaterial
            ? AndroidUiTheme.BarOverlay
            : AndroidUiTheme.ExifBlockBackground);
        UpdateBackground();
    }

    /// <summary>真实取样时不能留不透明衬底，否则会挡住模糊；无衬底变体始终透明。</summary>
    private void UpdateBackground()
    {
        Background = _bare || UsesPhotoMaterialForChecks ? null : _backdrop;
    }

    /// <summary>当前可见项目的实际矩形（dp，验收用）：按完整块固有高度计算，再按可见项数截取。</summary>
    /// <returns>前 <see cref="ShownItemCount"/> 个可见项目矩形。</returns>
    internal IReadOnlyList<LayoutRect> ItemFramesForChecks()
    {
        int shown = ShownItemCount;
        var intrinsic = ExifBlockGeometry.Size(shown, _horizontal, _bare);
        double density = AndroidUiTheme.Density(Context!);
        double blockMain = _bare && !_horizontal
            ? intrinsic.Height
            : (_horizontal ? Width : Height) / (density == 0 ? 1 : density);
        var frames = new List<LayoutRect>(shown);
        for (int index = 0; index < shown; index++)
            frames.Add(ExifBlockGeometry.ItemRect(index, shown, _horizontal, blockMain, _bare));
        return frames;
    }

    /// <summary>绘制项目：标签在上、值在下，按字体度量成对居中，并在整项内尾部截断。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        int shown = ShownItemCount;
        if (shown <= 0 || Width < 1 || Height < 1) return;
        if (UsesPhotoMaterialForChecks) DrawPhotoMaterial(canvas);
        float density = (float)AndroidUiTheme.Density(Context!);
        // 无衬底纵排按「完整块」的固有高度计算项目，再只画放得下的前几项；
        // 若把已裁短的外框高度当整块高度，各项会被垂直压缩。
        var intrinsic = ExifBlockGeometry.Size(shown, _horizontal, _bare);
        double blockMain = _bare && !_horizontal
            ? intrinsic.Height
            : (_horizontal ? Width : Height) / density;
        float gap = AndroidUiTheme.Dp(Context!, 1);
        for (int index = 0; index < shown; index++)
        {
            var rect = ExifBlockGeometry.ItemRect(index, shown, _horizontal, blockMain, _bare);
            var item = _items[index];
            float left = (float)(rect.X * density), top = (float)(rect.Y * density);
            float width = (float)(rect.Width * density), height = (float)(rect.Height * density);
            float centerX = left + width / 2;
            _labelPaint.TextSize = AndroidUiTheme.Sp(Context!, DesignTokens.ToolbarExifLabelFontSize);
            _valuePaint.TextSize = AndroidUiTheme.Sp(Context!, DesignTokens.ToolbarExifValueFontSize);
            var labelMetrics = _labelPaint.GetFontMetrics()!;
            var valueMetrics = _valuePaint.GetFontMetrics()!;
            float labelHeight = labelMetrics.Bottom - labelMetrics.Top;
            float valueHeight = valueMetrics.Bottom - valueMetrics.Top;
            float pairTop = top + (height - (labelHeight + gap + valueHeight)) / 2;
            float labelBaseline = pairTop - labelMetrics.Top;
            float valueBaseline = pairTop + labelHeight + gap - valueMetrics.Top;
            canvas.Save();
            canvas.ClipRect(left, top, left + Math.Min(width, Width), top + height);
            AndroidUiTheme.DrawCentered(canvas, item.DisplayName, _labelPaint, centerX, labelBaseline, Math.Min(width, Width));
            AndroidUiTheme.DrawCentered(canvas, item.DisplayValue, _valuePaint, centerX, valueBaseline, Math.Min(width, Width));
            canvas.Restore();
        }
    }

    /// <summary>
    /// 独立态的栏底材质：按本视图圆角裁出照片层取样，再叠栏底色层。
    /// 圆角只在本视图画布上裁；效果层已按本视图独立，不需要把形状传给共享绘制器。
    /// </summary>
    private void DrawPhotoMaterial(Canvas canvas)
    {
        float radius = AndroidUiTheme.Dp(Context!, ExifBlockGeometry.CornerRadiusFor(_compact));
        _materialBounds.Set(0, 0, Width, Height);
        _materialClip.Reset();
        _materialClip.AddRoundRect(_materialBounds, radius, radius, Path.Direction.Cw!);
        int save = canvas.Save();
        try
        {
            canvas.ClipPath(_materialClip);
            if (!(_materialConsumer?.Draw(canvas, BackdropDrawContext.ForView(this, _location)) ?? false))
                canvas.DrawColor(AndroidUiTheme.BarOverlay);
        }
        finally
        {
            canvas.RestoreToCount(save);
        }
    }

    /// <summary>释放本视图的效果 scope 并注销离屏占用（无衬底变体同样适用）。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _materialConsumer?.Dispose();
            _materialConsumer = null;
        }

        base.Dispose(disposing);
    }
}
