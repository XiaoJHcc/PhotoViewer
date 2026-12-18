using CoreGraphics;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Main;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// EXIF 信息块（TOOLBAR-05 / TOOLBAR-06）：圆角块内按设置顺序排 EXIF 项，每项上标签（次要色）下数值（半粗主色），
/// 居中尾部截断。横排时块高取玻璃按钮边长、项目自左向右排；竖排时块宽为项目宽、项目自上而下排。
/// 整块只有一个点按目标并直达 EXIF 详情，读屏也只暴露一个按钮元素，值为各项「名称 值」的串联。
/// <para>横排按是否落在栏底之上分两态：独立浮在照片上（<see cref="UseBarMaterial"/>，手机竖屏且分析栏关闭、无顶部栏底）
/// 复用栏底材质 <c>SystemMaterialDark</c>；位于栏底之内（边栏内横排）隐藏模糊视图、只叠
/// <c>color.toolbar.exif.overlay</c> 浅白半透层。两态都保留圆角（宽形态 12、手机形态 10）、无边框、块内边距与项目排布。</para>
/// <para>无衬底（<see cref="Bare"/>，移动端左右布局控制栏：iPad 宽形态与手机横屏）去掉衬底与块内边距，
/// 整块透明、无圆角，直接放在栏背景上；透明容器宽固定为玻璃按钮边长（44）、与按钮同宽同轴，文字在容器内尾部截断；
/// <see cref="VisibleCount"/> 限定实际显示的前若干项（横屏放不下时裁掉末尾项，被裁的项仍可从详情查看）。</para>
/// <para>项目尺寸、间距、内边距、整块尺寸与逐项矩形全部取共享 <see cref="ExifBlockGeometry"/>，
/// 槽位挤压时各项等量收窄，本类只把结果落到原生标签上。</para>
/// </summary>
internal sealed class iOSExifBlock : UIView
{
    /// <summary>独立态复用的栏底材质，与手机形态各栏背景一致。</summary>
    private const UIBlurEffectStyle BarMaterialStyle = UIBlurEffectStyle.SystemMaterialDark;

    private UIVisualEffectView? _background;
    private readonly List<UILabel> _labels = [];
    private readonly List<UILabel> _values = [];
    private readonly UIFont _labelFont;
    private readonly UIFont _valueFont;
    private readonly bool _compact;
    private IReadOnlyList<ExifDisplayEntry> _entries = Array.Empty<ExifDisplayEntry>();
    private bool _horizontal = true;
    private bool _bare;
    private bool _useBarMaterial;
    private int _visibleCount = int.MaxValue;

    /// <summary>建立深色模糊衬底、圆角裁切与整块点按识别器，并按初始衬底模式应用外观。</summary>
    /// <param name="useBarMaterial">是否使用与栏位背景相同的系统材质。</param>
    /// <param name="compact">是否使用手机形态圆角（10；false 为宽形态 12）。</param>
    internal iOSExifBlock(bool useBarMaterial = false, bool compact = false) : base(CGRect.Empty)
    {
        _useBarMaterial = useBarMaterial;
        _compact = compact;
        BackgroundColor = UIColor.Clear;
        _labelFont = UIFont.SystemFontOfSize((nfloat)DesignTokens.ToolbarExifLabelFontSize)!;
        _valueFont = UIFont.SystemFontOfSize((nfloat)DesignTokens.ToolbarExifValueFontSize, UIFontWeight.Semibold)!;
        ClipsToBounds = true;
        IsAccessibilityElement = true;
        AccessibilityTraits = UIAccessibilityTrait.Button;
        AccessibilityLabel = Strings.Toolbar.ExifBlockAccessibility;
        UserInteractionEnabled = true;
        AddGestureRecognizer(new UITapGestureRecognizer(_ => Tap()));
        ApplyChrome();
    }

    /// <summary>项目是否横排（手机竖屏顶行与 iPad 上下布局控制栏为横排，左右布局的 EXIF 列为竖排）。</summary>
    internal bool Horizontal
    {
        get => _horizontal;
        set
        {
            if (_horizontal == value) return;
            _horizontal = value;
            SetNeedsLayout();
        }
    }

    /// <summary>整块点按回调（宿主接到 EXIF 详情入口）。</summary>
    internal Action? Tapped { get; set; }

    /// <summary>无衬底变体：去掉衬底与圆角、项目从块缘起排（移动端左右布局控制栏直接放在栏背景上）。</summary>
    internal bool Bare
    {
        get => _bare;
        set
        {
            if (_bare == value) return;
            _bare = value;
            ApplyChrome();
            SetNeedsLayout();
        }
    }

    /// <summary>
    /// 是否复用栏底材质：仅当横排且独立浮在照片上（手机竖屏且分析栏关闭、无顶部栏底）时为 true；
    /// 边栏内横排改为只叠浅白半透层，无衬底变体忽略此配置。
    /// </summary>
    internal bool UseBarMaterial
    {
        get => _useBarMaterial;
        set
        {
            if (_useBarMaterial == value) return;
            _useBarMaterial = value;
            ApplyChrome();
        }
    }

    /// <summary>实际显示的前若干项（超过这个数量的末尾项隐藏但保留文本，供详情入口与验收读取）。</summary>
    internal int VisibleCount
    {
        get => _visibleCount;
        set
        {
            int count = Math.Max(0, value);
            if (_visibleCount == count) return;
            _visibleCount = count;
            SetNeedsLayout();
        }
    }

    /// <summary>当前实际显示的项数（项数与 <see cref="VisibleCount"/> 取小）。</summary>
    internal int ShownItemCount => Math.Min(_entries.Count, _visibleCount);

    /// <summary>当前各项的标签文本（验收核对项数与顺序）。</summary>
    internal IReadOnlyList<UILabel> ItemLabels => _labels;

    /// <summary>当前各项的数值文本（验收核对内容）。</summary>
    internal IReadOnlyList<UILabel> ItemValues => _values;

    /// <summary>深色模糊衬底视图（仅栏底材质态按需创建；验收核对材质）。</summary>
    internal UIVisualEffectView? Background => _background;

    /// <summary>模糊衬底的系统样式（验收核对与栏位材质一致）。</summary>
    internal UIBlurEffectStyle BackgroundStyleForChecks => BarMaterialStyle;

    /// <summary>是否处于独立态并复用栏底材质；无衬底时恒为 false。</summary>
    internal bool UsesBarMaterialForChecks => !_bare && _useBarMaterial;

    /// <summary>模糊衬底是否实际存在且可见；未处于栏底材质态时不存在该层。</summary>
    internal bool ShowsBlurBackdropForChecks => _background is { Hidden: false };

    /// <summary>是否处于边栏内横排态（只叠浅白半透层，不叠加第二层模糊）。</summary>
    internal bool ShowsBlockTintForChecks => !_bare && !_useBarMaterial;

    /// <summary>点按路径：识别器与验收共用同一入口，直达 EXIF 详情。</summary>
    internal void Tap() => Tapped?.Invoke();

    /// <summary>
    /// 按当前衬底模式统一应用外观：无衬底透明无圆角；独立态复用栏底模糊；边栏内横排只叠浅白半透层。
    /// 三种形态都不带边框。
    /// </summary>
    private void ApplyChrome()
    {
        if (_bare)
        {
            ReleaseBackground();
            BackgroundColor = UIColor.Clear;
            Layer.CornerRadius = 0;
        }
        else if (_useBarMaterial)
        {
            EnsureBackground();
            BackgroundColor = UIColor.Clear;
            Layer.CornerRadius = (nfloat)ExifBlockGeometry.CornerRadiusFor(_compact);
        }
        else
        {
            ReleaseBackground();
            BackgroundColor = iOSColors.FromToken(DesignTokens.ColorToolbarExifOverlay);
            Layer.CornerRadius = (nfloat)ExifBlockGeometry.CornerRadiusFor(_compact);
        }
        Layer.BorderWidth = 0;
    }

    /// <summary>按需创建栏底材质模糊层并压入最底层；离开该态即释放，不常驻冗余模糊视图。</summary>
    private void EnsureBackground()
    {
        if (_background == null)
        {
            _background = new UIVisualEffectView(UIBlurEffect.FromStyle(BarMaterialStyle));
            InsertSubview(_background, 0);
        }
        _background.Hidden = false;
    }

    /// <summary>移除并释放栏底材质模糊层。</summary>
    private void ReleaseBackground()
    {
        if (_background == null) return;
        _background.RemoveFromSuperview();
        _background.Dispose();
        _background = null;
    }

    /// <summary>
    /// 更新块内 EXIF 项：项数不变时只改文本，项数变化时重建标签视图；读屏值与布局随之刷新。
    /// </summary>
    /// <param name="entries">按设置顺序的 EXIF 展示条目。</param>
    internal void SetEntries(IReadOnlyList<ExifDisplayEntry> entries)
    {
        _entries = entries;
        if (_labels.Count != entries.Count) Rebuild();
        else UpdateText();
        UpdateAccessibilityValue();
        SetNeedsLayout();
    }

    /// <summary>
    /// 铺满衬底，并按共享矩形把每项的标签/数值对在项目内竖直居中；项目矩形再按块自身 bounds 夹取——
    /// 无衬底纵排的透明容器与按钮同宽（44），超出部分由标签尾部截断。
    /// </summary>
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        if (_background != null) _background.Frame = Bounds;
        int shown = ShownItemCount;
        double mainLength = Horizontal ? (double)Bounds.Width : (double)Bounds.Height;
        double labelHeight = _labelFont.LineHeight;
        double valueHeight = _valueFont.LineHeight;
        double pairHeight = labelHeight + 1 + valueHeight;
        for (int index = 0; index < _labels.Count; index++)
        {
            bool visible = index < shown;
            _labels[index].Hidden = !visible;
            _values[index].Hidden = !visible;
            if (!visible) continue;
            var rect = ExifBlockGeometry.ItemRect(index, shown, Horizontal, mainLength, Bare);
            double width = Math.Min(rect.Width, (double)Bounds.Width);
            double x = Math.Clamp(rect.X, 0, Math.Max(0, (double)Bounds.Width - width));
            double top = rect.Y + (rect.Height - pairHeight) / 2;
            _labels[index].Frame = new CGRect(x, top, width, labelHeight);
            _values[index].Frame = new CGRect(x, top + labelHeight + 1, width, valueHeight);
        }
    }

    /// <summary>按当前项数重建标签视图（旧视图先摘下再释放，避免叠在块上）。</summary>
    private void Rebuild()
    {
        foreach (var label in _labels) label.RemoveFromSuperview();
        foreach (var label in _values) label.RemoveFromSuperview();
        foreach (var label in _labels) label.Dispose();
        foreach (var label in _values) label.Dispose();
        _labels.Clear();
        _values.Clear();
        foreach (var entry in _entries)
        {
            var label = TextLabel(entry.DisplayName, _labelFont, UIColor.SecondaryLabel);
            var value = TextLabel(entry.DisplayValue, _valueFont, UIColor.Label);
            _labels.Add(label);
            _values.Add(value);
            AddSubview(label);
            AddSubview(value);
        }
    }

    /// <summary>项数不变的就地刷新：只替换文本，保住现有视图与读屏焦点。</summary>
    private void UpdateText()
    {
        int count = Math.Min(_entries.Count, _labels.Count);
        for (int index = 0; index < count; index++)
        {
            _labels[index].Text = _entries[index].DisplayName;
            _values[index].Text = _entries[index].DisplayValue;
        }
    }

    /// <summary>读屏值：各项「名称 值」按共享列表分隔符串联。</summary>
    private void UpdateAccessibilityValue()
        => AccessibilityValue = string.Join(Strings.Pattern.ListSeparator,
            _entries.Select(entry => $"{entry.DisplayName} {entry.DisplayValue}"));

    /// <summary>生成居中的单行标签：尾部截断、不接收触摸。</summary>
    /// <param name="text">文本。</param>
    /// <param name="font">字号。</param>
    /// <param name="color">文字颜色。</param>
    /// <returns>配置完成的标签。</returns>
    private static UILabel TextLabel(string text, UIFont font, UIColor color) => new(CGRect.Empty)
    {
        Text = text,
        Font = font,
        TextColor = color,
        TextAlignment = UITextAlignment.Center,
        LineBreakMode = UILineBreakMode.TailTruncation,
        BackgroundColor = UIColor.Clear,
        UserInteractionEnabled = false,
    };

    /// <summary>释放按需创建的模糊层。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing) ReleaseBackground();
        base.Dispose(disposing);
    }
}
