using System;
using System.Collections.Generic;
using System.Text;

namespace PhotoViewer.Core.Input;

/// <summary>
/// 平台中立的修饰键标志。<b>数值是设置 JSON 的持久化契约</b>(Alt=1 / Ctrl=2 / Shift=4 / Meta=8),
/// 改动数值会破坏用户既有配置。
/// </summary>
[Flags]
public enum GestureModifiers
{
    /// <summary>无修饰键。</summary>
    None = 0,
    /// <summary>Alt。</summary>
    Alt = 1,
    /// <summary>Ctrl。</summary>
    Control = 2,
    /// <summary>Shift。</summary>
    Shift = 4,
    /// <summary>Meta(macOS Cmd / Windows Win)。</summary>
    Meta = 8,
}

/// <summary>
/// 平台中立的键枚举。<b>成员名是设置 JSON 的持久化键名,禁止改名</b>;
/// 数值不参与持久化,禁止按数值转换。
/// </summary>
public enum GestureKey
{
    None, Cancel, Back, Tab, LineFeed, Clear, Return, Enter, Pause, CapsLock, Capital,
    HangulMode, KanaMode, JunjaMode, FinalMode, KanjiMode, HanjaMode, Escape, ImeConvert,
    ImeNonConvert, ImeAccept, ImeModeChange, Space, PageUp, Prior, PageDown, Next, End, Home,
    Left, Up, Right, Down, Select, Print, Execute, Snapshot, PrintScreen, Insert, Delete, Help,
    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    LWin, RWin, Apps, Sleep,
    NumPad0, NumPad1, NumPad2, NumPad3, NumPad4, NumPad5, NumPad6, NumPad7, NumPad8, NumPad9,
    Multiply, Add, Separator, Subtract, Decimal, Divide,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    NumLock, Scroll, LeftShift, RightShift, LeftCtrl, RightCtrl, LeftAlt, RightAlt,
    BrowserBack, BrowserForward, BrowserRefresh, BrowserStop, BrowserSearch, BrowserFavorites, BrowserHome,
    VolumeMute, VolumeDown, VolumeUp, MediaNextTrack, MediaPreviousTrack, MediaStop, MediaPlayPause,
    LaunchMail, SelectMedia, LaunchApplication1, LaunchApplication2,
    OemSemicolon, Oem1, OemPlus, OemComma, OemMinus, OemPeriod, OemQuestion, Oem2, OemTilde, Oem3,
    AbntC1, AbntC2, OemOpenBrackets, Oem4, OemPipe, Oem5, OemCloseBrackets, Oem6, OemQuotes, Oem7, Oem8,
    OemBackslash, Oem102, ImeProcessed, System, OemAttn, DbeAlphanumeric, OemFinish, DbeKatakana,
    DbeHiragana, OemCopy, DbeSbcsChar, OemAuto, DbeDbcsChar, OemEnlw, OemBackTab, DbeRoman, DbeNoRoman,
    Attn, CrSel, DbeEnterWordRegisterMode, ExSel, DbeEnterImeConfigureMode, EraseEof, DbeFlushString,
    Play, DbeCodeInput, DbeNoCodeInput, Zoom, NoName, DbeDetermineString, DbeEnterDialogConversionMode,
    Pa1, OemClear, DeadCharProcessed, FnLeftArrow, FnRightArrow, FnUpArrow, FnDownArrow,
    MediaHome, MediaChannelList, MediaChannelRaise, MediaChannelLower, MediaRecord,
    MediaRed, MediaGreen, MediaYellow, MediaBlue, MediaMenu, MediaMore, MediaOption,
    MediaInfo, MediaSearch, MediaSubtitle, MediaTvGuide, MediaPreviousChannel,
}

/// <summary>
/// 鼠标动作(点击/滚轮)。
/// </summary>
public enum MouseAction
{
    /// <summary>左键点击。</summary>
    LeftClick,
    /// <summary>右键点击。</summary>
    RightClick,
    /// <summary>滚轮按压(中键)。</summary>
    MiddleClick,
    /// <summary>侧键 1。</summary>
    XButton1Click,
    /// <summary>侧键 2。</summary>
    XButton2Click,
    /// <summary>滚轮上。</summary>
    WheelUp,
    /// <summary>滚轮下。</summary>
    WheelDown,
}

/// <summary>
/// 键盘快捷键手势(平台中立)。
/// </summary>
public sealed class AppKeyGesture
{
    /// <summary>键。</summary>
    public GestureKey Key { get; }

    /// <summary>修饰键。</summary>
    public GestureModifiers Modifiers { get; }

    /// <summary>
    /// 创建键盘手势。
    /// </summary>
    /// <param name="key">键。</param>
    /// <param name="modifiers">修饰键。</param>
    public AppKeyGesture(GestureKey key, GestureModifiers modifiers = GestureModifiers.None)
    {
        Key = key;
        Modifiers = modifiers;
    }

    /// <summary>
    /// 生成显示文本(修饰键 + 键名,如 "Ctrl+N")。
    /// </summary>
    /// <returns>显示文本。</returns>
    public string ToDisplayString()
    {
        var sb = new StringBuilder();
        void Plus() { if (sb.Length > 0) sb.Append('+'); }
        if (Modifiers.HasFlag(GestureModifiers.Control)) { Plus(); sb.Append("Ctrl"); }
        if (Modifiers.HasFlag(GestureModifiers.Alt)) { Plus(); sb.Append("Alt"); }
        if (Modifiers.HasFlag(GestureModifiers.Shift)) { Plus(); sb.Append("Shift"); }
        if (Modifiers.HasFlag(GestureModifiers.Meta)) { Plus(); sb.Append("Meta"); }
        Plus(); sb.Append(Key);
        return sb.ToString();
    }
}

/// <summary>
/// 鼠标手势(动作 + 修饰键)。
/// </summary>
public sealed class MouseGestureEx
{
    /// <summary>鼠标动作。</summary>
    public MouseAction Action { get; }

    /// <summary>修饰键。</summary>
    public GestureModifiers Modifiers { get; }

    /// <summary>
    /// 创建带修饰键的鼠标手势。
    /// </summary>
    /// <param name="action">鼠标动作。</param>
    /// <param name="modifiers">修饰键。</param>
    public MouseGestureEx(MouseAction action, GestureModifiers modifiers)
    {
        Action = action;
        Modifiers = modifiers;
    }

    /// <summary>
    /// 创建无修饰键的鼠标手势。
    /// </summary>
    /// <param name="action">鼠标动作。</param>
    public MouseGestureEx(MouseAction action)
    {
        Action = action;
        Modifiers = GestureModifiers.None;
    }

    /// <summary>
    /// 按默认映射配置生成显示文本(如 "⌘ 滚轮上" / "左键")。
    /// </summary>
    /// <returns>显示文本。</returns>
    public string ToDisplayString() => ToDisplayString(AppleMappingConfig.Default);

    /// <summary>
    /// 按显式映射配置生成显示文本(如 "⌘ 滚轮上" / "左键")。
    /// </summary>
    /// <param name="config">苹果键盘映射配置。</param>
    /// <returns>显示文本。</returns>
    public string ToDisplayString(in AppleMappingConfig config)
    {
        var mods = Modifiers;
        var parts = new List<string>();
        if (mods.HasFlag(GestureModifiers.Shift)) parts.Add(AppleKeyboardMapping.GetShiftDisplay(config.UseAppleKeyboard));
        if (mods.HasFlag(GestureModifiers.Control)) parts.Add(AppleKeyboardMapping.GetDisplayForModifier(GestureModifiers.Control, config));
        if (mods.HasFlag(GestureModifiers.Alt)) parts.Add(AppleKeyboardMapping.GetDisplayForModifier(GestureModifiers.Alt, config));
        if (mods.HasFlag(GestureModifiers.Meta)) parts.Add(AppleKeyboardMapping.GetDisplayForModifier(GestureModifiers.Meta, config));

        string actionName = Action switch
        {
            MouseAction.LeftClick => "Left Click",
            MouseAction.RightClick => "Right Click",
            MouseAction.MiddleClick => "Middle Click",
            MouseAction.XButton1Click => "Side 1",
            MouseAction.XButton2Click => "Side 2",
            MouseAction.WheelUp => "Wheel Up",
            MouseAction.WheelDown => "Wheel Down",
            _ => "Mouse"
        };

        parts.Add(actionName);
        return string.Join(" ", parts);
    }
}

/// <summary>
/// 通用手势:键盘或鼠标,二者居一。
/// </summary>
public sealed class AppGesture
{
    /// <summary>键盘手势(非 null 时 Mouse 为 null)。</summary>
    public AppKeyGesture? Key { get; }

    /// <summary>鼠标手势(非 null 时 Key 为 null)。</summary>
    public MouseGestureEx? Mouse { get; }

    private AppGesture(AppKeyGesture? key, MouseGestureEx? mouse)
    {
        Key = key;
        Mouse = mouse;
    }

    /// <summary>
    /// 由键盘手势创建。
    /// </summary>
    /// <param name="key">键盘手势。</param>
    public static AppGesture FromKey(AppKeyGesture key) => new AppGesture(key, null);

    /// <summary>
    /// 由鼠标手势创建。
    /// </summary>
    /// <param name="mouse">鼠标手势。</param>
    public static AppGesture FromMouse(MouseGestureEx mouse) => new AppGesture(null, mouse);

    /// <summary>
    /// 按默认映射配置生成显示文本;未设置时返回"未设置"。
    /// </summary>
    /// <returns>显示文本。</returns>
    public string ToDisplayString() => ToDisplayString(AppleMappingConfig.Default);

    /// <summary>
    /// 按显式映射配置生成显示文本;未设置时返回"未设置"。
    /// </summary>
    /// <param name="config">苹果键盘映射配置。</param>
    /// <returns>显示文本。</returns>
    public string ToDisplayString(in AppleMappingConfig config)
    {
        if (Key != null)
        {
            return Key.ToDisplayString();
        }
        if (Mouse != null) return Mouse.ToDisplayString(config);
        return "Not Set";
    }
}

/// <summary>
/// 苹果键盘映射目标。
/// </summary>
public enum AppleMappingTarget
{
    /// <summary>不映射。</summary>
    None,
    /// <summary>映射为 Ctrl。</summary>
    Ctrl,
    /// <summary>映射为 Alt。</summary>
    Alt,
    /// <summary>映射为 Win(Meta)。</summary>
    Win,
}

/// <summary>
/// 苹果键盘映射配置：是否启用映射，以及 Cmd / Option / Ctrl 各自的映射目标。
/// </summary>
public readonly record struct AppleMappingConfig(
    bool UseAppleKeyboard,
    AppleMappingTarget MapCommandTarget,
    AppleMappingTarget MapOptionTarget,
    AppleMappingTarget MapControlTarget)
{
    /// <summary>
    /// 无显式设置快照时的默认映射配置：不启用苹果键盘映射，Cmd→Ctrl、Option→Alt、Ctrl→Win(Meta)。
    /// 运行时实际配置由 <c>SettingsViewModel.AppleMapping</c> 提供。
    /// </summary>
    public static readonly AppleMappingConfig Default =
        new(false, AppleMappingTarget.Ctrl, AppleMappingTarget.Alt, AppleMappingTarget.Win);
}

/// <summary>
/// 苹果键盘映射纯函数：开启"使用苹果键盘"后，把 Cmd/Option/Ctrl 按显式配置映射到目标修饰键。
/// </summary>
public static class AppleKeyboardMapping
{
    /// <summary>
    /// 运行时映射:把事件携带的修饰键按显式配置转换。
    /// </summary>
    /// <param name="mods">原始修饰键。</param>
    /// <param name="config">苹果键盘映射配置。</param>
    /// <returns>映射后的修饰键。</returns>
    public static GestureModifiers ApplyForRuntime(GestureModifiers mods, in AppleMappingConfig config)
        => ApplyForRuntime(mods, config.UseAppleKeyboard, config.MapCommandTarget, config.MapOptionTarget, config.MapControlTarget);

    /// <summary>用指定设置映射修饰键。</summary>
    /// <param name="mods">原始修饰键。</param>
    /// <param name="useAppleKeyboard">是否启用苹果键盘映射。</param>
    /// <param name="command">Cmd(Meta) 的映射目标。</param>
    /// <param name="option">Option(Alt) 的映射目标。</param>
    /// <param name="control">Ctrl 的映射目标。</param>
    /// <returns>映射后的修饰键。</returns>
    public static GestureModifiers ApplyForRuntime(
        GestureModifiers mods,
        bool useAppleKeyboard,
        AppleMappingTarget command,
        AppleMappingTarget option,
        AppleMappingTarget control)
    {
        if (!useAppleKeyboard) return mods;

        var result = mods;
        result = ApplySource(result, GestureModifiers.Meta, command); // Cmd
        result = ApplySource(result, GestureModifiers.Alt, option);  // Option
        result = ApplySource(result, GestureModifiers.Control, control); // Ctrl
        return result;
    }

    /// <summary>
    /// 显示目标修饰键的文本(若有映射到此目标则按 Cmd ⌘ → Option ⌥ → Ctrl ⌃ 优先展示符号)。
    /// </summary>
    /// <param name="targetFlag">目标修饰键。</param>
    /// <param name="config">苹果键盘映射配置。</param>
    /// <returns>显示文本。</returns>
    public static string GetDisplayForModifier(GestureModifiers targetFlag, in AppleMappingConfig config)
    {
        string defaultName = targetFlag switch
        {
            GestureModifiers.Control => "Ctrl",
            GestureModifiers.Alt => "Alt",
            GestureModifiers.Meta => "Win",
            _ => targetFlag.ToString()
        };

        if (!config.UseAppleKeyboard) return defaultName;

        bool cmd = ToModifiers(config.MapCommandTarget) == targetFlag;
        bool opt = ToModifiers(config.MapOptionTarget) == targetFlag;
        bool ctl = ToModifiers(config.MapControlTarget) == targetFlag;

        if (cmd) return "⌘";
        if (opt) return "⌥";
        if (ctl) return "⌃";
        return defaultName;
    }

    /// <summary>
    /// Shift 的显示文本(开启苹果键盘时显示 ⇧)。
    /// </summary>
    /// <param name="useAppleKeyboard">是否启用苹果键盘映射。</param>
    /// <returns>显示文本。</returns>
    public static string GetShiftDisplay(bool useAppleKeyboard) => useAppleKeyboard ? "⇧" : "Shift";

    /// <summary>把来源修饰键替换为目标映射。</summary>
    private static GestureModifiers ApplySource(GestureModifiers current, GestureModifiers sourceFlag, AppleMappingTarget target)
    {
        if (target == AppleMappingTarget.None) return current;
        if (!current.HasFlag(sourceFlag)) return current;

        current &= ~sourceFlag;                 // 去掉原来源键
        current |= ToModifiers(target);         // 添加目标键
        return current;
    }

    /// <summary>映射目标转修饰键标志。</summary>
    private static GestureModifiers ToModifiers(AppleMappingTarget target) => target switch
    {
        AppleMappingTarget.Ctrl => GestureModifiers.Control,
        AppleMappingTarget.Alt => GestureModifiers.Alt,
        AppleMappingTarget.Win => GestureModifiers.Meta,
        _ => 0
    };
}
