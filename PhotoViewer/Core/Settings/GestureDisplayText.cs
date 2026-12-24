using System.Collections.Generic;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;

namespace PhotoViewer.Core.Settings;

/// <summary>
/// 手势显示文本格式化（按当前语言输出键鼠动作名，保留苹果键盘符号映射）。
/// </summary>
public static class GestureDisplayText
{
    /// <summary>将手势格式化为当前语言的可读文本；空绑定返回 <c>settings.hotkey.unset</c>。</summary>
    public static string Format(AppGesture? gesture, in AppleMappingConfig config)
    {
        if (gesture == null) return Strings.Settings.HotkeyUnset;
        if (gesture.Key is { } key) return key.ToDisplayString();
        if (gesture.Mouse is { } mouse)
        {
            var mods = mouse.Modifiers;
            var parts = new List<string>();
            if (mods.HasFlag(GestureModifiers.Shift)) parts.Add(AppleKeyboardMapping.GetShiftDisplay(config.UseAppleKeyboard));
            if (mods.HasFlag(GestureModifiers.Control)) parts.Add(AppleKeyboardMapping.GetDisplayForModifier(GestureModifiers.Control, config));
            if (mods.HasFlag(GestureModifiers.Alt)) parts.Add(AppleKeyboardMapping.GetDisplayForModifier(GestureModifiers.Alt, config));
            if (mods.HasFlag(GestureModifiers.Meta)) parts.Add(AppleKeyboardMapping.GetDisplayForModifier(GestureModifiers.Meta, config));
            parts.Add(MouseActionLabel(mouse.Action));
            return string.Join(" ", parts);
        }

        return Strings.Settings.HotkeyUnset;
    }

    /// <summary>返回当前语言下的鼠标动作显示名。</summary>
    public static string MouseActionLabel(MouseAction action) => action switch
    {
        MouseAction.LeftClick => Strings.Input.MouseLeft,
        MouseAction.RightClick => Strings.Input.MouseRight,
        MouseAction.MiddleClick => Strings.Input.MouseMiddle,
        MouseAction.XButton1Click => Strings.Input.MouseXButton1,
        MouseAction.XButton2Click => Strings.Input.MouseXButton2,
        MouseAction.WheelUp => Strings.Input.MouseWheelUp,
        MouseAction.WheelDown => Strings.Input.MouseWheelDown,
        _ => Strings.Input.MouseUnknown,
    };
}
