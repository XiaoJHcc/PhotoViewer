using System;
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
/// 常态白染填充、135° 方向性玻璃描边与叠加状态层色阶（TOOLBAR-10、SHELL-12）；
/// 另承载透明方块按钮、动作按钮、内容禁用强调，
/// 以及星级槽位的槽内状态层（TOOLBAR-03：常态与禁用透明，悬停/按下只画内切正圆）。
/// </summary>
internal static class WindowsControlStyles
{
    /// <summary>主文字色主题键。</summary>
    private const string PrimaryForegroundBrushKey = "TextFillColorPrimaryBrush";

    private static readonly Color Transparent = Color.FromArgb(0, 0, 0, 0);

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

    /// <summary>星级胶囊等玻璃外框：常态白染填充、中性 135° 描边与 1 点线宽（RATING-07、TOOLBAR-10）。</summary>
    /// <param name="border">玻璃外框。</param>
    internal static void ApplyGlassContainer(Border border)
    {
        border.Background = new SolidColorBrush(WindowsLayout.MainButtonFill);
        border.BorderBrush = CreateGlassBorderBrush();
        border.BorderThickness = new Thickness(1);
    }

    /// <summary>
    /// 交互玻璃胶囊与圆按钮五态（TOOLBAR-10）：常态白染、悬停叠 10% 白、按下叠 20% 白，
    /// 描边恒为同一中性 135° 画刷；禁用保持底色与描边，只由 <see cref="SetContentEnabled"/> 降内容不透明度。
    /// </summary>
    /// <param name="button">玻璃按钮。</param>
    internal static void ApplyGlassButton(Button button)
    {
        var normalColor = WindowsLayout.MainButtonFill;
        var hoverColor = CompositeOver(normalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemHover));
        var pressedColor = CompositeOver(normalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemPressed));
        var normal = new SolidColorBrush(normalColor);
        SetBrush(button, "ButtonBackground", normal);
        SetBrush(button, "ButtonBackgroundPointerOver", new SolidColorBrush(hoverColor));
        SetBrush(button, "ButtonBackgroundPressed", new SolidColorBrush(pressedColor));
        SetBrush(button, "ButtonBackgroundDisabled", new SolidColorBrush(normalColor));
        button.Background = normal;

        var border = CreateGlassBorderBrush();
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
    }

    /// <summary>
    /// 筛选菜单展开期间入口保持按下态（20% 白），关闭后恢复常态与悬停色；
    /// 原地修改既有画刷色值，保证按钮停留在 <c>PointerOver</c> 视觉态时也立即同步，描边不变（TOOLBAR-10）。
    /// </summary>
    /// <param name="button">菜单入口按钮。</param>
    /// <param name="expanded">菜单是否展开。</param>
    internal static void SetGlassButtonExpanded(Button button, bool expanded)
    {
        var normalColor = WindowsLayout.MainButtonFill;
        var hoverColor = CompositeOver(normalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemHover));
        var pressedColor = CompositeOver(normalColor, WindowsLayout.Token(DesignTokens.ColorMenuItemPressed));
        var activeNormal = expanded ? pressedColor : normalColor;
        var activeHover = expanded ? pressedColor : hoverColor;

        UpdateSolidBrush(button, "ButtonBackground", activeNormal);
        UpdateSolidBrush(button, "ButtonBackgroundPointerOver", activeHover);
        if (button.Background is SolidColorBrush current)
        {
            current.Color = activeNormal;
        }
        else
        {
            button.Background = new SolidColorBrush(activeNormal);
        }
    }

    /// <summary>
    /// 相似聚类开关（FILTER-06、TOOLBAR-10）：未选中四态与玻璃按钮一致；
    /// 选中态为半透明系统蓝填充配蓝色方向性描边，悬停与按下逐级提亮，文字恒纯白（TOOLBAR-10@win）。
    /// </summary>
    /// <param name="toggle">开关。</param>
    internal static void ApplyGlassToggleButton(ToggleButton toggle)
    {
        var normal = new SolidColorBrush(WindowsLayout.MainButtonFill);
        var hover = new SolidColorBrush(CompositeOver(
            WindowsLayout.MainButtonFill, WindowsLayout.Token(DesignTokens.ColorMenuItemHover)));
        var pressed = new SolidColorBrush(CompositeOver(
            WindowsLayout.MainButtonFill, WindowsLayout.Token(DesignTokens.ColorMenuItemPressed)));
        SetBrush(toggle, "ToggleButtonBackground", normal);
        SetBrush(toggle, "ToggleButtonBackgroundPointerOver", hover);
        SetBrush(toggle, "ToggleButtonBackgroundPressed", pressed);
        SetBrush(toggle, "ToggleButtonBackgroundDisabled", normal);

        var border = CreateGlassBorderBrush();
        SetBrush(toggle, "ToggleButtonBorderBrush", border);
        SetBrush(toggle, "ToggleButtonBorderBrushPointerOver", border);
        SetBrush(toggle, "ToggleButtonBorderBrushPressed", border);
        SetBrush(toggle, "ToggleButtonBorderBrushDisabled", border);

        var foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilterToggleForeground));
        SetBrush(toggle, "ToggleButtonForeground", foreground);
        SetBrush(toggle, "ToggleButtonForegroundPointerOver", foreground);
        SetBrush(toggle, "ToggleButtonForegroundPressed", foreground);
        SetBrush(toggle, "ToggleButtonForegroundDisabled", foreground);

        var shadow = WindowsLayout.Token(DesignTokens.ColorGlassBorderShadow);
        var checkedBackground = new SolidColorBrush(
            WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedBackground));
        SetBrush(toggle, "ToggleButtonBackgroundChecked", checkedBackground);
        SetBrush(toggle, "ToggleButtonBackgroundCheckedDisabled", checkedBackground);
        SetBrush(toggle, "ToggleButtonBackgroundCheckedPointerOver", new SolidColorBrush(
            WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedHoverBackground)));
        SetBrush(toggle, "ToggleButtonBackgroundCheckedPressed", new SolidColorBrush(
            WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedPressedBackground)));

        var checkedBorder = CreateGlassBorderBrush(
            WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedBorder), shadow);
        SetBrush(toggle, "ToggleButtonBorderBrushChecked", checkedBorder);
        SetBrush(toggle, "ToggleButtonBorderBrushCheckedDisabled", checkedBorder);
        var checkedHoverBorder = CreateGlassBorderBrush(
            WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedHoverBorder), shadow);
        SetBrush(toggle, "ToggleButtonBorderBrushCheckedPointerOver", checkedHoverBorder);
        SetBrush(toggle, "ToggleButtonBorderBrushCheckedPressed", checkedHoverBorder);

        var checkedForeground = new SolidColorBrush(
            WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedForeground));
        SetBrush(toggle, "ToggleButtonForegroundChecked", checkedForeground);
        SetBrush(toggle, "ToggleButtonForegroundCheckedPointerOver", checkedForeground);
        SetBrush(toggle, "ToggleButtonForegroundCheckedPressed", checkedForeground);
        SetBrush(toggle, "ToggleButtonForegroundCheckedDisabled", checkedForeground);

        toggle.Background = normal;
        toggle.BorderBrush = border;
        toggle.BorderThickness = new Thickness(1);
        toggle.Foreground = foreground;
    }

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

    private static void UpdateSolidBrush(FrameworkElement target, string key, Color color)
    {
        if (target.Resources.TryGetValue(key, out var value) && value is SolidColorBrush brush)
        {
            brush.Color = color;
            return;
        }

        target.Resources[key] = new SolidColorBrush(color);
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
}
