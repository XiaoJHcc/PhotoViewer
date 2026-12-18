using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PhotoViewer.Core.Design;
using Windows.Foundation;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 主屏交互玻璃控件的外观：筛选胶囊、相似聚类开关、控制栏命令圆按钮与星级胶囊共用
/// 常态白染填充、边缘高光与叠加状态层色阶（TOOLBAR-10、SHELL-12）；另承载透明方块按钮、
/// 动作按钮、内容禁用强调，以及星级槽位的槽内状态层（TOOLBAR-03：常态与禁用透明，悬停/按下只画内切正圆）。
/// <para>
/// 交互玻璃统一挂一个 <see cref="WindowsGlassBrush"/>：背板由主图桥接表面与 XAML 控件双源提供，
/// 悬停/按下/菜单展开只改同一个画刷的染色，避免模板换画刷导致模糊闪烁。
/// </para>
/// </summary>
internal static class WindowsControlStyles
{
    /// <summary>主文字色主题键。</summary>
    private const string PrimaryForegroundBrushKey = "TextFillColorPrimaryBrush";

    private static readonly Color Transparent = Color.FromArgb(0, 0, 0, 0);

    /// <summary>元素到玻璃状态的映射；元素被释放后状态随之回收。</summary>
    private static readonly ConditionalWeakTable<FrameworkElement, GlassState> States = new();

    /// <summary>
    /// 取 WinUI 主题画刷（深色主题随 <c>XamlControlsResources</c> 一并加载）。
    /// 资源缺失时退回应用自有语义色，避免整条控制栏因一个主题键缺失而不可见。
    /// </summary>
    /// <param name="key">主题资源键。</param>
    /// <param name="fallback">资源缺失时的回退语义色。</param>
    /// <returns>主题画刷或回退画刷。</returns>
    internal static Brush ThemeBrush(string key, Color fallback)
    {
        if (Application.Current is { } application
            && application.Resources.TryGetValue(key, out var value)
            && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }

    /// <summary>
    /// 交互玻璃的 135° 方向性描边：左上与右下取高光色，中段取暗侧色，
    /// 相对控件包围盒铺满，线宽由调用方的 1 点描边给出（TOOLBAR-10@win）。
    /// 玻璃控件的边缘高光由画刷自绘，这个方向性描边画刷保留给非玻璃外壳。
    /// </summary>
    /// <param name="highlight">高光色（左上、右下）。</param>
    /// <param name="shadow">暗侧色（上下两条对角中段）。</param>
    /// <returns>方向性描边画刷。</returns>
    internal static LinearGradientBrush CreateGlassBorderBrush(Color highlight, Color shadow)
    {
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = highlight });
        brush.GradientStops.Add(new GradientStop { Offset = 0.32, Color = shadow });
        brush.GradientStops.Add(new GradientStop { Offset = 0.68, Color = shadow });
        brush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = highlight });
        return brush;
    }

    /// <summary>中性交互玻璃描边：高光与暗侧取 <c>color.glass.border.*</c> 令牌。</summary>
    /// <returns>方向性描边画刷。</returns>
    internal static LinearGradientBrush CreateGlassBorderBrush() => CreateGlassBorderBrush(
        WindowsLayout.Token(DesignTokens.ColorGlassBorderHighlight),
        WindowsLayout.Token(DesignTokens.ColorGlassBorderShadow));

    /// <summary>
    /// 标准 sRGB Porter-Duff Source-Over 合成，得到叠加状态层后的等效单层色。
    /// WinUI 的按钮模板以替换式背景表达状态，悬停与按下必须先与常态填充合成再交给模板，
    /// 才能与 Web 的「底色 + 状态层」叠出同一亮度阶梯。
    /// </summary>
    /// <param name="background">底层色（可半透明）。</param>
    /// <param name="overlay">叠加色（可半透明）。</param>
    /// <returns>合成后的单层色。</returns>
    internal static Color CompositeOver(Color background, Color overlay)
    {
        double overlayAlpha = overlay.A / 255.0;
        double backgroundAlpha = background.A / 255.0;
        double outAlpha = overlayAlpha + backgroundAlpha * (1 - overlayAlpha);
        if (outAlpha <= 0)
        {
            return Transparent;
        }

        byte Channel(byte overlayChannel, byte backgroundChannel) => (byte)Math.Round(
            (overlayChannel * overlayAlpha + backgroundChannel * backgroundAlpha * (1 - overlayAlpha)) / outAlpha);

        return Color.FromArgb(
            (byte)Math.Round(outAlpha * 255),
            Channel(overlay.R, background.R),
            Channel(overlay.G, background.G),
            Channel(overlay.B, background.B));
    }

    /// <summary>
    /// 星级胶囊等玻璃外框：常态白染玻璃底、1 点透明描边（边缘高光由玻璃画刷自绘）与
    /// <see cref="BackgroundSizing.OuterBorderEdge"/>，使高光环正好落在控件外缘（RATING-07、TOOLBAR-10）。
    /// </summary>
    /// <param name="border">玻璃外框。</param>
    internal static void ApplyGlassContainer(Border border)
    {
        var glass = new WindowsGlassBrush();
        var state = new ContainerGlassState(border, glass);
        States.Add(border, state);
        border.Background = glass;
        border.BackgroundSizing = BackgroundSizing.OuterBorderEdge;
        border.BorderBrush = new SolidColorBrush(Transparent);
        border.BorderThickness = new Thickness(1);
        AttachGeometry(state, Border.CornerRadiusProperty);
        state.Refresh(false);
    }

    /// <summary>
    /// 交互玻璃胶囊与圆按钮（TOOLBAR-10）：常态白染、悬停叠 10% 白、按下叠 20% 白，
    /// 单个玻璃画刷同时写入模板四态背景键，状态切换只改它的染色；1 点透明描边保持布局内边距不变。
    /// 禁用保持常态底色，只由 <see cref="SetContentEnabled"/> 降内容不透明度。
    /// </summary>
    /// <param name="button">玻璃按钮。</param>
    internal static void ApplyGlassButton(Button button)
    {
        var glass = new WindowsGlassBrush();
        var state = new ButtonGlassState(button, glass)
        {
            Enabled = button.IsEnabled,
        };
        States.Add(button, state);

        SetBrush(button, "ButtonBackground", glass);
        SetBrush(button, "ButtonBackgroundPointerOver", glass);
        SetBrush(button, "ButtonBackgroundPressed", glass);
        SetBrush(button, "ButtonBackgroundDisabled", glass);
        button.Background = glass;
        button.BackgroundSizing = BackgroundSizing.OuterBorderEdge;

        var border = new SolidColorBrush(Transparent);
        SetBrush(button, "ButtonBorderBrush", border);
        SetBrush(button, "ButtonBorderBrushPointerOver", border);
        SetBrush(button, "ButtonBorderBrushPressed", border);
        SetBrush(button, "ButtonBorderBrushDisabled", border);
        button.BorderBrush = border;
        button.BorderThickness = new Thickness(1);

        var foreground = ThemeBrush(PrimaryForegroundBrushKey, WindowsLayout.ExifValueForeground);
        SetBrush(button, "ButtonForeground", foreground);
        SetBrush(button, "ButtonForegroundPointerOver", foreground);
        SetBrush(button, "ButtonForegroundPressed", foreground);
        SetBrush(button, "ButtonForegroundDisabled", foreground);
        button.Foreground = foreground;

        // 指针状态完全由原生按钮的捕获驱动，只跟状态，不管手势语义。
        button.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            state.Over = true;
            state.Refresh(true);
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            state.Over = false;
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            state.Down = true;
            state.Refresh(true);
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            state.Over = false;
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        button.IsEnabledChanged += (_, _) =>
        {
            state.Enabled = button.IsEnabled;
            if (!state.Enabled)
            {
                state.Over = false;
                state.Down = false;
            }

            state.Refresh(false);
        };

        AttachGeometry(state, Control.CornerRadiusProperty);
        state.Refresh(false);
    }

    /// <summary>
    /// 筛选菜单展开期间入口保持按下态（20% 白），关闭后恢复常态与悬停色；
    /// 直接刷新同一个玻璃画刷的染色，保证按钮停留在 <c>PointerOver</c> 视觉态时也立即同步（TOOLBAR-10）。
    /// </summary>
    /// <param name="button">菜单入口按钮。</param>
    /// <param name="expanded">菜单是否展开。</param>
    internal static void SetGlassButtonExpanded(Button button, bool expanded)
    {
        if (!States.TryGetValue(button, out var state) || state is not ButtonGlassState buttonState)
        {
            return;
        }

        if (buttonState.Expanded == expanded)
        {
            return;
        }

        buttonState.Expanded = expanded;
        buttonState.Refresh(true);
    }

    /// <summary>
    /// 相似聚类开关（FILTER-06、TOOLBAR-10）：未选中态与玻璃按钮一致；
    /// 选中态换成系统蓝染色与偏白蓝高光，悬停与按下逐级提亮，文字恒纯白（TOOLBAR-10@win）。
    /// 单个画刷同时写入模板八个背景键，勾选切换只改染色与高光变体。
    /// </summary>
    /// <param name="toggle">开关。</param>
    internal static void ApplyGlassToggleButton(ToggleButton toggle)
    {
        var glass = new WindowsGlassBrush();
        var state = new ToggleGlassState(toggle, glass)
        {
            Checked = toggle.IsChecked == true,
            Enabled = toggle.IsEnabled,
        };
        States.Add(toggle, state);

        for (var index = 0; index < BackgroundKeys.Length; index++)
        {
            SetBrush(toggle, BackgroundKeys[index], glass);
        }

        toggle.Background = glass;
        toggle.BackgroundSizing = BackgroundSizing.OuterBorderEdge;

        var border = new SolidColorBrush(Transparent);
        for (var index = 0; index < BorderKeys.Length; index++)
        {
            SetBrush(toggle, BorderKeys[index], border);
        }

        toggle.BorderBrush = border;
        toggle.BorderThickness = new Thickness(1);

        var foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilterToggleForeground));
        SetBrush(toggle, "ToggleButtonForeground", foreground);
        SetBrush(toggle, "ToggleButtonForegroundPointerOver", foreground);
        SetBrush(toggle, "ToggleButtonForegroundPressed", foreground);
        SetBrush(toggle, "ToggleButtonForegroundDisabled", foreground);
        SetBrush(toggle, "ToggleButtonForegroundChecked", foreground);
        SetBrush(toggle, "ToggleButtonForegroundCheckedPointerOver", foreground);
        SetBrush(toggle, "ToggleButtonForegroundCheckedPressed", foreground);
        SetBrush(toggle, "ToggleButtonForegroundCheckedDisabled", foreground);

        toggle.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            state.Over = true;
            state.Refresh(true);
        }), handledEventsToo: true);
        toggle.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            state.Over = false;
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        toggle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            state.Down = true;
            state.Refresh(true);
        }), handledEventsToo: true);
        toggle.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        toggle.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        toggle.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            state.Over = false;
            state.Down = false;
            state.Refresh(true);
        }), handledEventsToo: true);
        toggle.IsEnabledChanged += (_, _) =>
        {
            state.Enabled = toggle.IsEnabled;
            if (!state.Enabled)
            {
                state.Over = false;
                state.Down = false;
            }

            state.Refresh(false);
        };
        toggle.Checked += (_, _) =>
        {
            state.Checked = true;
            state.Refresh(true);
        };
        toggle.Unchecked += (_, _) =>
        {
            state.Checked = false;
            state.Refresh(true);
        };

        AttachGeometry(state, Control.CornerRadiusProperty);
        state.Refresh(false);
    }

    /// <summary>取元素上挂接的玻璃画刷实例（验收用；未挂接时为 null）。</summary>
    /// <param name="element">玻璃控件。</param>
    /// <returns>玻璃画刷。</returns>
    internal static WindowsGlassBrush? GlassBrushOf(FrameworkElement element)
        => States.TryGetValue(element, out var state) ? state.Glass : null;

    /// <summary>取玻璃画刷当前记录的染色色（验收用；未挂接时为 null）。</summary>
    /// <param name="element">玻璃控件。</param>
    /// <returns>当前染色色。</returns>
    internal static Color? CurrentGlassTintOf(FrameworkElement element)
        => States.TryGetValue(element, out var state) ? state.Glass.TintColor : null;

    /// <summary>取玻璃按钮的常态/悬停/按下目标色（验收用；未挂接玻璃按钮时为 null）。</summary>
    /// <param name="button">玻璃按钮。</param>
    /// <returns>三态目标色。</returns>
    internal static (Color Normal, Color Hover, Color Pressed)? GlassButtonColors(Button button)
        => States.TryGetValue(button, out var state) && state is ButtonGlassState buttonState
            ? (buttonState.NormalColor, buttonState.HoverColor, buttonState.PressedColor)
            : null;

    /// <summary>取相似聚类开关的当前高光变体与三态目标色（验收用；未挂接玻璃开关时为 null）。</summary>
    /// <param name="toggle">玻璃开关。</param>
    /// <returns>变体与三态目标色。</returns>
    internal static GlassToggleSnapshot? GlassToggleState(ToggleButton toggle)
        => States.TryGetValue(toggle, out var state) && state is ToggleGlassState toggleState
            ? new GlassToggleSnapshot(toggleState.Glass, toggleState.Variant,
                toggleState.NormalColor, toggleState.HoverColor, toggleState.PressedColor)
            : null;

    /// <summary>透明底方形图标按钮（评分星）：悬停 #333、按下 #3A3A3A，常态与禁用无底色。</summary>
    /// <param name="button">评分按钮。</param>
    public static void ApplyTransparentSquareButton(Button button) => ApplyButtonStates(
        button,
        Transparent,
        Transparent,
        WindowsLayout.RatingHoverBackground,
        Transparent,
        WindowsLayout.RatingPressedBackground,
        Transparent,
        WindowsLayout.ExifValueForeground,
        WindowsLayout.ExifValueForeground);

    /// <summary>文字动作按钮（相似聚类动作区）：常态 #2A2A2A/#555、悬停 #3A3A3A/#666、按下 #333/#555。</summary>
    /// <param name="button">动作按钮。</param>
    public static void ApplyActionButton(Button button) => ApplyButtonStates(
        button,
        WindowsLayout.SimilarityActionBackground,
        WindowsLayout.SimilarityActionBorder,
        WindowsLayout.SimilarityActionHover,
        WindowsLayout.CommandButtonHoverBorder,
        WindowsLayout.SimilarityActionPressed,
        WindowsLayout.SimilarityActionBorder,
        WindowsLayout.SimilarityActionForeground,
        WindowsLayout.ExifValueForeground);

    /// <summary>提示条内文字动作（STATE-05）：透明底、无描边，悬停/按下取评分槽位同一状态层色，文字保持提示条前景色。</summary>
    /// <param name="button">文字动作按钮。</param>
    public static void ApplyToastTextAction(Button button) => ApplyButtonStates(
        button,
        Transparent,
        Transparent,
        WindowsLayout.RatingHoverBackground,
        Transparent,
        WindowsLayout.RatingPressedBackground,
        Transparent,
        WindowsLayout.StatusToastForeground,
        WindowsLayout.StatusToastForeground);

    /// <summary>
    /// 星级槽位（TOOLBAR-03、RATING-07）：按钮自身在常态、悬停、按下与禁用下都透明且无描边，
    /// 悬停与按下只由槽位内的内切正圆状态层表达，禁用与常态都不画状态层；
    /// 状态层取 <c>color.menu.item.hover</c> / <c>color.menu.item.pressed</c>，按下明确比悬停更亮。
    /// 不播放过渡动画，连续划过槽位时不闪。
    /// </summary>
    /// <param name="button">槽位按钮。</param>
    /// <param name="stateLayer">槽位内居中的正圆状态层（直径取槽位短边，不参与命中）。</param>
    public static void ApplyRatingSlot(Button button, Ellipse stateLayer)
    {
        // 只设 Background 不够：WinUI 模板在悬停/按下/禁用时回到主题键，四态都要显式透明。
        SetBrush(button, "ButtonBackground", Transparent);
        SetBrush(button, "ButtonBackgroundPointerOver", Transparent);
        SetBrush(button, "ButtonBackgroundPressed", Transparent);
        SetBrush(button, "ButtonBackgroundDisabled", Transparent);
        SetBrush(button, "ButtonBorderBrush", Transparent);
        SetBrush(button, "ButtonBorderBrushPointerOver", Transparent);
        SetBrush(button, "ButtonBorderBrushPressed", Transparent);
        SetBrush(button, "ButtonBorderBrushDisabled", Transparent);
        button.BorderThickness = new Thickness(0);
        button.Padding = new Thickness(0);

        var hover = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorMenuItemHover));
        var pressed = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorMenuItemPressed));
        bool over = false;
        bool down = false;

        void Apply()
        {
            stateLayer.Fill = !button.IsEnabled ? null : down ? pressed : over ? hover : null;
        }

        // 槽位按钮的按压与移出都由原生控件与指针捕获驱动，这里只跟状态，不管手势语义。
        button.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) =>
        {
            over = true;
            Apply();
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            over = false;
            down = false;
            Apply();
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            down = true;
            Apply();
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            down = false;
            Apply();
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            down = false;
            Apply();
        }), handledEventsToo: true);
        button.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            over = false;
            down = false;
            Apply();
        }), handledEventsToo: true);
        button.IsEnabledChanged += (_, _) =>
        {
            if (!button.IsEnabled)
            {
                over = false;
                down = false;
            }

            Apply();
        };
        Apply();
    }

    /// <summary>
    /// 胶片卡片与相似面板卡片内的星级槽位：四态底色与描边一律保持透明，不呈现悬停/按下底色（FILM-05）。
    /// </summary>
    /// <param name="button">卡片星级槽位按钮。</param>
    public static void ApplyHoverlessTransparentButton(Button button)
    {
        SetBrush(button, "ButtonBackground", Transparent);
        SetBrush(button, "ButtonBackgroundPointerOver", Transparent);
        SetBrush(button, "ButtonBackgroundPressed", Transparent);
        SetBrush(button, "ButtonBackgroundDisabled", Transparent);
        SetBrush(button, "ButtonBorderBrush", Transparent);
        SetBrush(button, "ButtonBorderBrushPointerOver", Transparent);
        SetBrush(button, "ButtonBorderBrushPressed", Transparent);
        SetBrush(button, "ButtonBorderBrushDisabled", Transparent);
        button.Background = new SolidColorBrush(Transparent);
        button.BorderThickness = new Thickness(0);
        button.Padding = new Thickness(0);
    }

    /// <summary>按可用状态调整控件内容：禁用只降内容不透明度，控件底色与几何不变。</summary>
    /// <param name="control">按钮。</param>
    /// <param name="enabled">是否可用。</param>
    public static void SetContentEnabled(ContentControl control, bool enabled)
    {
        control.IsEnabled = enabled;
        if (control.Content is UIElement content)
        {
            content.Opacity = enabled ? 1 : WindowsLayout.DisabledContentAlpha;
        }
    }

    /// <summary>玻璃开关八态背景键。</summary>
    private static readonly string[] BackgroundKeys =
    [
        "ToggleButtonBackground",
        "ToggleButtonBackgroundPointerOver",
        "ToggleButtonBackgroundPressed",
        "ToggleButtonBackgroundDisabled",
        "ToggleButtonBackgroundChecked",
        "ToggleButtonBackgroundCheckedPointerOver",
        "ToggleButtonBackgroundCheckedPressed",
        "ToggleButtonBackgroundCheckedDisabled",
    ];

    /// <summary>玻璃开关八态描边键（全部透明，边缘高光由画刷自绘）。</summary>
    private static readonly string[] BorderKeys =
    [
        "ToggleButtonBorderBrush",
        "ToggleButtonBorderBrushPointerOver",
        "ToggleButtonBorderBrushPressed",
        "ToggleButtonBorderBrushDisabled",
        "ToggleButtonBorderBrushChecked",
        "ToggleButtonBorderBrushCheckedPointerOver",
        "ToggleButtonBorderBrushCheckedPressed",
        "ToggleButtonBorderBrushCheckedDisabled",
    ];

    /// <summary>挂接几何同步：尺寸、加载、圆角与 <see cref="XamlRoot"/> 变化都回写画刷。</summary>
    /// <param name="state">玻璃状态。</param>
    /// <param name="cornerProperty">该元素类型的圆角依赖属性。</param>
    private static void AttachGeometry(GlassState state, DependencyProperty cornerProperty)
    {
        state.Element.SizeChanged += (_, _) => state.SyncGeometry();
        state.Element.Loaded += (_, _) =>
        {
            state.AttachRoot();
            state.SyncGeometry();
        };
        state.Element.Unloaded += (_, _) => state.DetachRoot();
        state.Element.RegisterPropertyChangedCallback(cornerProperty, (_, _) => state.SyncGeometry());
        state.AttachRoot();
        state.SyncGeometry();
    }

    private static void ApplyButtonStates(
        Button button,
        Color background,
        Color border,
        Color hoverBackground,
        Color hoverBorder,
        Color pressedBackground,
        Color pressedBorder,
        Color foreground,
        Color hoverForeground)
    {
        SetBrush(button, "ButtonBackground", background);
        SetBrush(button, "ButtonBackgroundPointerOver", hoverBackground);
        SetBrush(button, "ButtonBackgroundPressed", pressedBackground);
        // 禁用不换底色：系统默认的禁用灰底会让一排按钮在无照片时看起来是另一种控件。
        SetBrush(button, "ButtonBackgroundDisabled", background);

        SetBrush(button, "ButtonBorderBrush", border);
        SetBrush(button, "ButtonBorderBrushPointerOver", hoverBorder);
        SetBrush(button, "ButtonBorderBrushPressed", pressedBorder);
        SetBrush(button, "ButtonBorderBrushDisabled", border);

        SetBrush(button, "ButtonForeground", foreground);
        SetBrush(button, "ButtonForegroundPointerOver", hoverForeground);
        SetBrush(button, "ButtonForegroundPressed", hoverForeground);
        SetBrush(button, "ButtonForegroundDisabled", foreground);
    }

    private static void SetBrush(FrameworkElement target, string key, Color color)
        => SetBrush(target, key, new SolidColorBrush(color));

    private static void SetBrush(FrameworkElement target, string key, Brush brush)
        => target.Resources[key] = brush;

    /// <summary>玻璃控件共用状态：画刷实例与几何同步。</summary>
    private abstract class GlassState
    {
        protected GlassState(FrameworkElement element, WindowsGlassBrush glass)
        {
            Element = element;
            Glass = glass;
        }

        /// <summary>挂接的元素。</summary>
        public FrameworkElement Element { get; }

        /// <summary>元素上唯一的玻璃画刷。</summary>
        public WindowsGlassBrush Glass { get; }

        /// <summary>按当前语境刷新画刷染色（与高光变体）。</summary>
        /// <param name="animate">是否播放染色过渡。</param>
        public abstract void Refresh(bool animate);

        /// <summary>把元素当前尺寸、圆角与栅格化比例回写画刷。</summary>
        public void SyncGeometry()
        {
            var root = Element.XamlRoot;
            Glass.UpdateGeometry(Element.ActualWidth, Element.ActualHeight, CornerRadius, root?.RasterizationScale ?? 1.0);
        }

        /// <summary>挂接当前 <see cref="XamlRoot"/> 的变化（DPI 变化时重算物理几何）。</summary>
        public void AttachRoot()
        {
            var root = Element.XamlRoot;
            if (root is null || ReferenceEquals(root, _root))
            {
                return;
            }

            DetachRoot();
            _root = root;
            _rootChanged = (_, _) => SyncGeometry();
            root.Changed += _rootChanged;
        }

        /// <summary>脱离 <see cref="XamlRoot"/> 的变化通知。</summary>
        public void DetachRoot()
        {
            if (_root is not null && _rootChanged is not null)
            {
                _root.Changed -= _rootChanged;
            }

            _root = null;
            _rootChanged = null;
        }

        /// <summary>元素圆角（取左上角；主屏玻璃控件四角同值）。</summary>
        public double CornerRadius => Element switch
        {
            Border border => border.CornerRadius.TopLeft,
            Control control => control.CornerRadius.TopLeft,
            _ => 0,
        };

        private XamlRoot? _root;
        private TypedEventHandler<XamlRoot, XamlRootChangedEventArgs>? _rootChanged;
    }

    /// <summary>玻璃外框状态：常态底色统一取设计令牌 <see cref="WindowsLayout.MainButtonFill"/>（TOOLBAR-10）。</summary>
    private sealed class ContainerGlassState : GlassState
    {
        public ContainerGlassState(FrameworkElement element, WindowsGlassBrush glass)
            : base(element, glass)
        {
        }

        /// <summary>常态底色。</summary>
        public Color NormalColor => WindowsLayout.MainButtonFill;

        /// <inheritdoc/>
        public override void Refresh(bool animate) => Glass.SetTintColor(NormalColor, animate);
    }

    /// <summary>玻璃按钮状态：常态/悬停/按下/菜单展开与禁用。</summary>
    private sealed class ButtonGlassState : GlassState
    {
        public ButtonGlassState(FrameworkElement element, WindowsGlassBrush glass)
            : base(element, glass)
        {
        }

        /// <summary>指针是否在按钮上。</summary>
        public bool Over { get; set; }

        /// <summary>是否处于按下态。</summary>
        public bool Down { get; set; }

        /// <summary>菜单是否展开（入口保持按下态）。</summary>
        public bool Expanded { get; set; }

        /// <summary>控件是否可用。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>常态底色。</summary>
        public Color NormalColor => WindowsLayout.MainButtonFill;

        /// <summary>悬停色。</summary>
        public Color HoverColor => CompositeOver(NormalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemHover));

        /// <summary>按下色。</summary>
        public Color PressedColor => CompositeOver(NormalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemPressed));

        /// <summary>当前应显示的染色。</summary>
        public Color TargetColor => !Enabled
            ? NormalColor
            : Down || Expanded
                ? PressedColor
                : Over
                    ? HoverColor
                    : NormalColor;

        /// <inheritdoc/>
        public override void Refresh(bool animate) => Glass.SetTintColor(TargetColor, animate);
    }

    /// <summary>玻璃开关状态：未选中走中性玻璃，选中走系统蓝玻璃。</summary>
    private sealed class ToggleGlassState : GlassState
    {
        public ToggleGlassState(FrameworkElement element, WindowsGlassBrush glass)
            : base(element, glass)
        {
        }

        /// <summary>指针是否在开关上。</summary>
        public bool Over { get; set; }

        /// <summary>是否处于按下态。</summary>
        public bool Down { get; set; }

        /// <summary>是否勾选。</summary>
        public bool Checked { get; set; }

        /// <summary>控件是否可用。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>当前高光变体。</summary>
        public WindowsGlassHighlightVariant Variant
            => Checked ? WindowsGlassHighlightVariant.AccentBlue : WindowsGlassHighlightVariant.Neutral;

        /// <summary>常态底色。</summary>
        public Color NormalColor => Checked
            ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedBackground)
            : WindowsLayout.MainButtonFill;

        /// <summary>悬停色。</summary>
        public Color HoverColor => Checked
            ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedHoverBackground)
            : CompositeOver(NormalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemHover));

        /// <summary>按下色。</summary>
        public Color PressedColor => Checked
            ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedPressedBackground)
            : CompositeOver(NormalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemPressed));

        /// <summary>当前应显示的染色。</summary>
        public Color TargetColor => !Enabled
            ? NormalColor
            : Down
                ? PressedColor
                : Over
                    ? HoverColor
                    : NormalColor;

        /// <inheritdoc/>
        public override void Refresh(bool animate)
        {
            Glass.SetHighlightVariant(Variant);
            Glass.SetTintColor(TargetColor, animate);
        }
    }
}

/// <summary>玻璃开关的验收快照：画刷实例、高光变体与三态目标色。</summary>
/// <param name="Brush">开关上唯一的玻璃画刷。</param>
/// <param name="Variant">当前高光变体。</param>
/// <param name="Normal">常态目标色。</param>
/// <param name="Hover">悬停目标色。</param>
/// <param name="Pressed">按下目标色。</param>
internal readonly record struct GlassToggleSnapshot(
    WindowsGlassBrush Brush,
    WindowsGlassHighlightVariant Variant,
    Color Normal,
    Color Hover,
    Color Pressed);
