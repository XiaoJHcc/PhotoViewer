namespace PhotoViewer.Windows.Native;

/// <summary>
/// 设置窗口与工具窗口的 Windows 私有尺寸（Win11 设置页口径，不属于主屏设计令牌）。
/// 主屏与工具表格几何直接引用 <c>DesignTokens</c> 与共享几何常量，不在这里重复。
/// </summary>
internal static class WindowsWindowMetrics
{
    /// <summary>设置窗口默认宽。</summary>
    internal const double SettingsWindowWidth = 960;

    /// <summary>设置窗口默认高。</summary>
    internal const double SettingsWindowHeight = 720;

    /// <summary>设置窗口最小宽。</summary>
    internal const double SettingsWindowMinWidth = 720;

    /// <summary>设置窗口最小高。</summary>
    internal const double SettingsWindowMinHeight = 560;

    /// <summary>设置窗口左侧分类栏宽（Win11 设置页左栏口径）。</summary>
    internal const double SettingsNavWidth = 240;

    /// <summary>设置/工具窗口标题栏高度。</summary>
    internal const double SettingsTitleBarHeight = 48;

    /// <summary>设置页内容最大宽（窗口变宽时不铺满）。</summary>
    internal const double SettingsPageMaxWidth = 800;

    /// <summary>设置页内容左右留白。</summary>
    internal const double SettingsPagePadding = 36;

    /// <summary>设置页内容顶部留白（与导航内容区顶缘对齐）。</summary>
    internal const double SettingsPageTopPadding = 0;

    /// <summary>设置卡片圆角（Win11 control radius）。</summary>
    internal const double SettingsCardCornerRadius = 4;

    /// <summary>相邻卡片间距。</summary>
    internal const double SettingsCardGap = 4;

    /// <summary>分组之间的间距。</summary>
    internal const double SettingsSectionGap = 24;

    /// <summary>可排序列表单行行高。</summary>
    internal const double SettingsListRowHeight = 48;

    /// <summary>可排序列表含副标题行高。</summary>
    internal const double SettingsListRowHeightTall = 60;

    /// <summary>快捷键录制按钮宽度。</summary>
    internal const double SettingsHotkeyButtonWidth = 120;

    /// <summary>快捷键录制按钮高度（Win11 控件高度）。</summary>
    internal const double SettingsHotkeyButtonHeight = 32;

    /// <summary>数值输入框宽度。</summary>
    internal const double SettingsNumberBoxWidth = 140;

    /// <summary>行标题与描述之间的间距。</summary>
    internal const double SettingsCardDescriptionGap = 2;

    /// <summary>滑块行右侧数值文本宽度。</summary>
    internal const double SettingsSliderValueWidth = 72;
}
