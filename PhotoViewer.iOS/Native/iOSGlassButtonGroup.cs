using CoreGraphics;
using PhotoViewer.Core.Design;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 交互式玻璃胶囊底座：单一系统交互式玻璃背景 + 胶囊圆角，供合体按钮组与手机可选命令组共用。
/// 段主轴长度默认取 <see cref="DesignTokens.ShellGlassButtonSize"/>，宿主可按区域几何覆盖。
/// </summary>
internal abstract class iOSGlassCapsuleView : UIVisualEffectView
{
    private bool _vertical;

    protected iOSGlassCapsuleView() : base(new UIGlassEffect { Interactive = true })
    {
        CornerConfiguration = UICornerConfiguration.CreateCapsule();
        BackgroundColor = UIColor.Clear;
    }

    /// <summary>合体组使用单一系统玻璃背景。</summary>
    internal bool UsesSharedGlass => true;

    /// <summary>单段沿排布轴的长度；默认取玻璃按钮边长。</summary>
    internal double SegmentLength { get; set; } = DesignTokens.ShellGlassButtonSize;

    /// <summary>是否纵向排布（横屏控制列用纵排，其余横排）。</summary>
    internal bool Vertical
    {
        get => _vertical;
        set
        {
            if (_vertical == value) return;
            _vertical = value;
            SetNeedsLayout();
        }
    }

    /// <summary>按段序号计算胶囊内该段的落位矩形。</summary>
    /// <param name="slot">沿排布轴的段序号。</param>
    /// <returns>段的目标矩形。</returns>
    protected CGRect SegmentRect(int slot) => Vertical
        ? new CGRect(0, slot * SegmentLength, Bounds.Width, SegmentLength)
        : new CGRect(slot * SegmentLength, 0, SegmentLength, Bounds.Height);
}

/// <summary>
/// 合体玻璃按钮：一个交互式玻璃胶囊承载各段，段内指针高亮由系统效果提供。
/// 段主轴长度默认取 <see cref="DesignTokens.ShellGlassButtonSize"/>，宿主可按区域几何覆盖。
/// </summary>
internal sealed class iOSGlassButtonGroup : iOSGlassCapsuleView
{
    private readonly List<UIButton> _buttons = [];
    private bool _mirrored;

    /// <summary>各段的按钮实例（顺序即排布顺序，隐藏段跳过排布）。</summary>
    internal IReadOnlyList<UIButton> Buttons => _buttons;

    /// <summary>段序是否从末端起排（横屏刘海在右时整栏镜像，筛选段落在合体右侧）。</summary>
    internal bool Mirrored
    {
        get => _mirrored;
        set
        {
            if (_mirrored == value) return;
            _mirrored = value;
            SetNeedsLayout();
        }
    }

    /// <summary>追加一个按钮段。</summary>
    internal UIButton Add(string symbolName, string label, Action? action)
    {
        var button = iOSGlassButtons.Segment(symbolName, label, action);
        ContentView.AddSubview(button);
        _buttons.Add(button);
        SetNeedsLayout();
        return button;
    }

    internal iOSMenuButton AddMenu(string symbolName, string label, bool centersDismissalPreview = false)
    {
        var button = new iOSMenuButton { UsesSharedGlass = true, CentersDismissalPreview = centersDismissalPreview };
        iOSGlassButtons.Configure(button, UIButtonConfiguration.PlainButtonConfiguration, symbolName, label);
        ContentView.AddSubview(button);
        _buttons.Add(button);
        SetNeedsLayout();
        return button;
    }

    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        int visible = _buttons.Count(button => !button.Hidden);
        int index = 0;
        foreach (var button in _buttons)
        {
            if (button.Hidden) continue;
            int slot = Mirrored ? visible - 1 - index : index;
            iOSViewGeometry.SetRectIfNeeded(button, SegmentRect(slot));
            index++;
        }
    }
}

/// <summary>
/// 原生视图落位的稳定写法：交互式玻璃的按压缩放、松手回弹由系统在按压期间驱动自身几何，
/// 重排只按**未变换**的 bounds/center 比较，几何未变就完全不写视图。
/// 不用 <c>Frame</c> 直接赋值：带变换的视图写 Frame 会由 frame 反解 bounds，
/// 把正在进行的按压缩放/回弹改成永久尺寸变化（星排格子的按压放大就是这样被冲掉的）。
/// </summary>
internal static class iOSViewGeometry
{
    /// <summary>按目标矩形设置 bounds 与 center；两者都已一致时什么都不写（保持系统驱动的变换与动画）。</summary>
    /// <param name="view">目标视图。</param>
    /// <param name="rect">目标矩形（父视图坐标，bounds 原点取 0）。</param>
    internal static void SetRectIfNeeded(UIView view, CGRect rect)
    {
        var bounds = new CGRect(0, 0, rect.Width, rect.Height);
        var center = new CGPoint(rect.GetMidX(), rect.GetMidY());
        if (view.Bounds == bounds && view.Center == center) return;
        view.Bounds = bounds;
        view.Center = center;
    }
}

/// <summary>玻璃按钮工厂：单圆按钮使用系统玻璃配置，合体段使用系统无底色配置，背景由所在玻璃容器统一承担。</summary>
internal static class iOSGlassButtons
{
    /// <summary>单圆按钮：系统玻璃按钮配置 + 系统符号，方形边长即系统胶囊形。</summary>
    /// <param name="symbolName">SF Symbols 名称。</param>
    /// <param name="label">读屏名称。</param>
    /// <param name="action">点按回调。</param>
    /// <returns>配置完成的按钮。</returns>
    internal static UIButton Round(string symbolName, string label, Action? action)
    {
        var configuration = UIButtonConfiguration.GlassButtonConfiguration;
        configuration.Image = iOSSymbols.Symbol(symbolName, DesignTokens.ToolbarCommandGlyphFontSize);
        configuration.BaseForegroundColor = UIColor.Label;
        var button = new UIButton(UIButtonType.System)
        {
            Configuration = configuration,
            PointerInteractionEnabled = true,
            AccessibilityLabel = label,
        };
        if (action != null) button.TouchUpInside += (_, _) => action();
        EnableHighlight(button, inset: false);
        return button;
    }

    internal static iOSMenuButton RoundMenu(string symbolName, string label)
    {
        var button = new iOSMenuButton();
        Configure(button, UIButtonConfiguration.GlassButtonConfiguration, symbolName, label, inset: false);
        return button;
    }

    internal static void Configure(UIButton button, UIButtonConfiguration configuration, string symbolName, string label,
        bool inset = true)
    {
        configuration.Image = iOSSymbols.Symbol(symbolName, DesignTokens.ToolbarCommandGlyphFontSize);
        configuration.BaseForegroundColor = UIColor.Label;
        button.Configuration = configuration;
        button.AccessibilityLabel = label;
        EnableHighlight(button, inset);
    }

    /// <summary>合体按钮的一段：系统无底色按钮，连续胶囊背景由所在的单一玻璃容器承担。</summary>
    /// <param name="symbolName">SF Symbols 名称。</param>
    /// <param name="label">读屏名称。</param>
    /// <param name="action">点按回调。</param>
    /// <returns>配置完成的按钮。</returns>
    internal static UIButton Segment(string symbolName, string label, Action? action)
    {
        var configuration = UIButtonConfiguration.PlainButtonConfiguration;
        configuration.Image = iOSSymbols.Symbol(symbolName, DesignTokens.ToolbarCommandGlyphFontSize);
        configuration.BaseForegroundColor = UIColor.Label;
        var button = new UIButton(UIButtonType.System)
        {
            Configuration = configuration,
            PointerInteractionEnabled = true,
            AccessibilityLabel = label,
        };
        if (action != null) button.TouchUpInside += (_, _) => action();
        EnableHighlight(button, inset: true);
        return button;
    }

    /// <summary>使用系统提供的按钮高亮指针效果；仅合体分段内缩 <c>shell.glass.stateInset</c>，独立圆按钮保持完整圆形高亮。</summary>
    internal static void EnableHighlight(UIButton button, bool inset = true)
    {
        button.PointerInteractionEnabled = true;
        button.PointerStyleProvider = (sender, _, _) =>
        {
            var preview = new UITargetedPreview(sender);
            var rect = PointerRect(sender, preview, inset);
            var shape = UIPointerShape.CreateRounded(rect, (nfloat)(Math.Min(rect.Width, rect.Height) / 2));
            return UIPointerStyle.Create(UIPointerHighlightEffect.Create(preview), shape);
        };
    }

    /// <summary>指针形状使用预览容器的坐标系；合体分段按 <c>shell.glass.stateInset</c> 内缩，独立圆按钮不内缩。</summary>
    internal static CGRect PointerRect(UIButton button, UITargetedPreview preview, bool inset = true)
    {
        var rect = button.ConvertRectToView(button.Bounds, preview.Target.Container);
        if (!inset) return rect;
        nfloat delta = (nfloat)DesignTokens.ShellGlassStateInset;
        return rect.Inset(delta, delta);
    }

    /// <summary>改写命令按钮的前景启用态（TOOLBAR-12），不改变几何与命中区。</summary>
    /// <param name="button">目标按钮。</param>
    /// <param name="emphasized">是否处于对应命令的启用态。</param>
    /// <param name="accent">启用态图标色（系统蓝令牌）。</param>
    internal static void SetEmphasized(UIButton button, bool emphasized, UIColor accent)
    {
        var configuration = button.Configuration;
        if (configuration == null) return;
        configuration.BaseForegroundColor = emphasized ? accent : UIColor.Label;
        configuration.Image = emphasized
            ? configuration.Image?.ApplyTintColor(accent, UIImageRenderingMode.AlwaysOriginal)
            : configuration.Image?.ImageWithRenderingMode(UIImageRenderingMode.AlwaysTemplate);
        button.Configuration = configuration;
    }
}

/// <summary>
/// 一组相邻玻璃控件的共同容器：系统 <see cref="UIGlassContainerEffect"/> 让内容区里的玻璃元素在同一取样区域内渲染，
/// 按压放大或彼此靠近到融合距离以内时按系统液态效果相连，静止时各自独立。容器铺满宿主但自身不拦截触摸，
/// 只把命中交给内容区里的控件。
/// </summary>
internal sealed class iOSGlassContainer : UIVisualEffectView
{
    /// <summary>建立玻璃容器。</summary>
    /// <param name="spacing">相邻玻璃元素开始融合的距离。</param>
    internal iOSGlassContainer(double spacing) : base(new UIGlassContainerEffect { Spacing = (nfloat)spacing })
    {
        BackgroundColor = UIColor.Clear;
    }

    /// <summary>只命中内容区里的控件；落在控件之外时穿透到下层（主图、胶片条）。</summary>
    /// <param name="point">本视图坐标中的触点。</param>
    /// <param name="uievent">触摸事件。</param>
    /// <returns>命中的控件，或 null。</returns>
    public override UIView? HitTest(CGPoint point, UIEvent? uievent)
    {
        if (Hidden || !UserInteractionEnabled || Alpha < 0.01f) return null;
        var children = ContentView.Subviews;
        for (int index = children.Length - 1; index >= 0; index--)
        {
            var child = children[index];
            var hit = child.HitTest(child.ConvertPointFromView(point, this), uievent);
            if (hit != null) return hit;
        }
        return null;
    }
}

/// <summary>
/// 评分快捷命令的星心数字（TOOLBAR-04）：半粗、取按钮底色，叠在实心星中心；不拦点击，读屏名称仍由按钮承担。
/// 宽形态控制栏与手机形态可选命令组共用。
/// </summary>
internal sealed class iOSRatingDigitLabel : UILabel
{
    /// <summary>按令牌字号与按钮底色创建居中的只读数字标签。</summary>
    /// <param name="digit">星数（1–5）。</param>
    /// <param name="buttonSize">命令按钮边长。</param>
    internal iOSRatingDigitLabel(string digit, double buttonSize) : base(CGRect.Empty)
    {
        Text = digit;
        Font = UIFont.SystemFontOfSize((nfloat)DesignTokens.ToolbarRatingDigitFontSize, UIFontWeight.Semibold)!;
        TextColor = iOSColors.FromToken(DesignTokens.ColorToolbarCommandBackground);
        TextAlignment = UITextAlignment.Center;
        BackgroundColor = UIColor.Clear;
        UserInteractionEnabled = false;
        AccessibilityElementsHidden = true;
        SizeToFit();
        Center = new CGPoint(buttonSize / 2, buttonSize / 2);
    }
}
