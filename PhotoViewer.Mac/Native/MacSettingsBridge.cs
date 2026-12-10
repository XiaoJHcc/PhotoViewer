using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Foundation;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>窗口状态快照 DTO，序列化为 camelCase JSON 交由 SwiftUI 侧解码渲染。</summary>
internal sealed class MacSettingsStateDto
{
    /// <summary>当前分类索引（0~4）。</summary>
    public int Category { get; set; }
    /// <summary>当前分类标题。</summary>
    public string Title { get; set; } = string.Empty;
    /// <summary>历史后退是否可用。</summary>
    public bool CanGoBack { get; set; }
    /// <summary>历史前进是否可用。</summary>
    public bool CanGoForward { get; set; }
    /// <summary>界面文案令牌（全部取自 <see cref="Strings"/>，Swift 侧不持有业务文案）。</summary>
    public MacSettingsLabelsDto Labels { get; set; } = new();
    /// <summary>文件分页状态。</summary>
    public MacFileStateDto File { get; set; } = new();
    /// <summary>预览分页状态。</summary>
    public MacPreviewStateDto Preview { get; set; } = new();
    /// <summary>控制分页状态。</summary>
    public MacControlStateDto Control { get; set; } = new();
    /// <summary>EXIF 分页状态。</summary>
    public MacExifStateDto Exif { get; set; } = new();
    /// <summary>AI 分页状态。</summary>
    public MacAiStateDto Ai { get; set; } = new();
}

/// <summary>设置窗口文案令牌：由 C# 用共享 <see cref="Strings"/> 填充，SwiftUI 只做渲染。</summary>
internal sealed class MacSettingsLabelsDto
{
    /// <summary>设置窗口标题。</summary>
    public string WindowTitle { get; set; } = string.Empty;
    /// <summary>文件分类名。</summary>
    public string CategoryFile { get; set; } = string.Empty;
    /// <summary>预览分类名。</summary>
    public string CategoryPreview { get; set; } = string.Empty;
    /// <summary>控制分类名。</summary>
    public string CategoryControl { get; set; } = string.Empty;
    /// <summary>EXIF 分类名。</summary>
    public string CategoryExif { get; set; } = string.Empty;
    /// <summary>AI 分类名。</summary>
    public string CategoryAi { get; set; } = string.Empty;
    /// <summary>文件页：同名合并开关标题。</summary>
    public string FileSameNameTitle { get; set; } = string.Empty;
    /// <summary>文件页：同名合并开关说明。</summary>
    public string FileSameNameSubtitle { get; set; } = string.Empty;
    /// <summary>文件页：支持的文件格式分组标题。</summary>
    public string FileFormatsHeader { get; set; } = string.Empty;
    /// <summary>文件页：缓存与预加载分组标题。</summary>
    public string FileCacheGroup { get; set; } = string.Empty;
    /// <summary>文件页：后台解码线程。</summary>
    public string FileDecodeThreads { get; set; } = string.Empty;
    /// <summary>文件页：缓存内存上限。</summary>
    public string FileCacheMemory { get; set; } = string.Empty;
    /// <summary>文件页：缓存数量上限。</summary>
    public string FileCacheCount { get; set; } = string.Empty;
    /// <summary>文件页：下一张预载数量。</summary>
    public string FilePreloadForward { get; set; } = string.Empty;
    /// <summary>文件页：上一张预载数量。</summary>
    public string FilePreloadBackward { get; set; } = string.Empty;
    /// <summary>文件页：列表滚动预载数量。</summary>
    public string FilePreloadCenter { get; set; } = string.Empty;
    /// <summary>文件页：滚动预载延时。</summary>
    public string FilePreloadDelay { get; set; } = string.Empty;
    /// <summary>预览页：缩放时显示指示器。</summary>
    public string PreviewZoomIndicator { get; set; } = string.Empty;
    /// <summary>预览页：缩放比例预设分组标题。</summary>
    public string PreviewPresets { get; set; } = string.Empty;
    /// <summary>预览页：添加预设。</summary>
    public string PreviewAddPreset { get; set; } = string.Empty;
    /// <summary>预览页：移除预设。</summary>
    public string PreviewRemovePreset { get; set; } = string.Empty;
    /// <summary>预览页：缩放比例输入框读屏标签。</summary>
    public string PreviewPresetPercentLabel { get; set; } = string.Empty;
    /// <summary>预览页：非法缩放比例校验提示。</summary>
    public string PreviewInvalidPreset { get; set; } = string.Empty;
    /// <summary>控制页：布局模式选择器标题。</summary>
    public string LayoutGroupTitle { get; set; } = string.Empty;
    /// <summary>控制页：边栏布局位置分组标题。</summary>
    public string LayoutSidebarTitle { get; set; } = string.Empty;
    /// <summary>控制页：控制栏功能分组标题。</summary>
    public string ControlCommandsGroup { get; set; } = string.Empty;
    /// <summary>控制页：苹果键盘映射分组标题。</summary>
    public string ControlAppleKeyboardGroup { get; set; } = string.Empty;
    /// <summary>控制页：使用苹果键盘开关。</summary>
    public string ControlUseAppleKeyboard { get; set; } = string.Empty;
    /// <summary>控制页：修饰键映射的「不映射」项。</summary>
    public string ControlMappingNone { get; set; } = string.Empty;
    /// <summary>控制页：快捷键录制中占位。</summary>
    public string HotkeyRecording { get; set; } = string.Empty;
    /// <summary>控制页：快捷键槽位未设置占位。</summary>
    public string HotkeyUnset { get; set; } = string.Empty;
    /// <summary>控制页：快捷键录制提示。</summary>
    public string HotkeyRecordHint { get; set; } = string.Empty;
    /// <summary>EXIF 页：EXIF 显示分组标题。</summary>
    public string ExifGroupTitle { get; set; } = string.Empty;
    /// <summary>EXIF 页：星级与写回分组标题。</summary>
    public string ExifRatingGroup { get; set; } = string.Empty;
    /// <summary>EXIF 页：显示星级开关。</summary>
    public string ExifShowRating { get; set; } = string.Empty;
    /// <summary>EXIF 页：安全修改文件星级开关。</summary>
    public string ExifSafeRating { get; set; } = string.Empty;
    /// <summary>EXIF 页：安全修改文件星级说明。</summary>
    public string ExifSafeRatingSubtitle { get; set; } = string.Empty;
    /// <summary>AI 页：相似聚类分组标题。</summary>
    public string AiSimilarityGroup { get; set; } = string.Empty;
    /// <summary>AI 页：相似度阈值。</summary>
    public string AiThreshold { get; set; } = string.Empty;
    /// <summary>AI 页：最多数量。</summary>
    public string AiMaxResults { get; set; } = string.Empty;
    /// <summary>AI 页：分析诊断分组标题。</summary>
    public string AiDiagnosisGroup { get; set; } = string.Empty;
    /// <summary>AI 页：即时计算 DINO。</summary>
    public string AiImmediateDino { get; set; } = string.Empty;
    /// <summary>AI 页：即时计算 CV。</summary>
    public string AiImmediateCv { get; set; } = string.Empty;
    /// <summary>AI 页：特征数据库分组标题。</summary>
    public string AiDatabaseGroup { get; set; } = string.Empty;
    /// <summary>清库卡片标题。</summary>
    public string DialogClearDatabaseCardTitle { get; set; } = string.Empty;
    /// <summary>清库确认弹窗标题。</summary>
    public string DialogClearDatabaseTitle { get; set; } = string.Empty;
    /// <summary>清库确认弹窗正文。</summary>
    public string DialogClearDatabaseBody { get; set; } = string.Empty;
    /// <summary>清库确认按钮。</summary>
    public string DialogClearDatabaseConfirm { get; set; } = string.Empty;
    /// <summary>通用取消按钮。</summary>
    public string DialogCancel { get; set; } = string.Empty;
    /// <summary>通用确定按钮。</summary>
    public string DialogOk { get; set; } = string.Empty;
}

/// <summary>文件格式条目。</summary>
internal sealed class MacFormatDto
{
    /// <summary>格式显示名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>扩展名文本（含分隔符）。</summary>
    public string Extensions { get; set; } = string.Empty;
    /// <summary>是否启用。</summary>
    public bool Enabled { get; set; }
}

/// <summary>文件分页状态。</summary>
internal sealed class MacFileStateDto
{
    /// <summary>同名文件视为同一张图片。</summary>
    public bool SameNameAsOnePhoto { get; set; }
    /// <summary>支持的文件格式列表（顺序即优先级）。</summary>
    public List<MacFormatDto> Formats { get; set; } = [];
    /// <summary>后台解码线程。</summary>
    public int NativeParallelism { get; set; }
    /// <summary>后台解码线程上限。</summary>
    public int NativeParallelismMax { get; set; }
    /// <summary>缓存内存上限（MB）。</summary>
    public int CacheMemory { get; set; }
    /// <summary>缓存数量上限（张）。</summary>
    public int CacheCount { get; set; }
    /// <summary>下一张预载数量。</summary>
    public int PreloadForward { get; set; }
    /// <summary>上一张预载数量。</summary>
    public int PreloadBackward { get; set; }
    /// <summary>列表滚动预载数量。</summary>
    public int PreloadCenter { get; set; }
    /// <summary>滚动预载延时（ms）。</summary>
    public int PreloadDelay { get; set; }
    /// <summary>预载数量上限。</summary>
    public int PreloadMax { get; set; }
    /// <summary>后台解码线程的格式化文本（`format.threadCount`）。</summary>
    public string NativeParallelismText { get; set; } = string.Empty;
    /// <summary>缓存内存上限的格式化文本（`format.megabytes`）。</summary>
    public string CacheMemoryText { get; set; } = string.Empty;
    /// <summary>缓存数量上限的格式化文本（`format.photoCount`）。</summary>
    public string CacheCountText { get; set; } = string.Empty;
    /// <summary>下一张预载数量的格式化文本（`format.photoCount`）。</summary>
    public string PreloadForwardText { get; set; } = string.Empty;
    /// <summary>上一张预载数量的格式化文本（`format.photoCount`）。</summary>
    public string PreloadBackwardText { get; set; } = string.Empty;
    /// <summary>列表滚动预载数量的格式化文本（`format.photoCount`）。</summary>
    public string PreloadCenterText { get; set; } = string.Empty;
    /// <summary>滚动预载延时的格式化文本（`format.milliseconds`）。</summary>
    public string PreloadDelayText { get; set; } = string.Empty;
    /// <summary>系统内存说明（总内存/当前可用；用户上限超限时只在后面追加一句简短警告）。</summary>
    public string BudgetInfo { get; set; } = string.Empty;
    /// <summary>系统内存说明的语义级别。</summary>
    public string BudgetLevel { get; set; } = "normal";
    /// <summary>两档可缓存张数说明（可缓存 N 张适屏照片 / N 张 3300 万像素照片）。</summary>
    public string CacheCountInfo { get; set; } = string.Empty;
    /// <summary>张数说明的语义级别。</summary>
    public string CacheCountLevel { get; set; } = "normal";
    /// <summary>警告文字色（`color.settings.warning`，0xAARRGGBB）。</summary>
    public uint WarningColor { get; set; } = DesignTokens.ColorSettingsWarning;
}

/// <summary>缩放比例预设条目。</summary>
internal sealed class MacPresetDto
{
    public string Id { get; set; } = string.Empty;
    /// <summary>预设索引（重排后随之变化）。</summary>
    public int Index { get; set; }
    /// <summary>百分比文本。</summary>
    public string Text { get; set; } = string.Empty;
    /// <summary>比例换算展示文本。</summary>
    public string Display { get; set; } = string.Empty;
}

/// <summary>预览分页状态。</summary>
internal sealed class MacPreviewStateDto
{
    /// <summary>缩放时显示指示器。</summary>
    public bool ShowZoomIndicator { get; set; }
    /// <summary>缩放比例预设列表。</summary>
    public List<MacPresetDto> Presets { get; set; } = [];
}

/// <summary>控制栏功能（快捷键）条目。</summary>
internal sealed class MacHotkeyDto
{
    /// <summary>功能名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>命令图标 SF Symbols 名（SETTINGS-01：勾选与名称之间显示）。</summary>
    public string Symbol { get; set; } = string.Empty;
    /// <summary>是否在控制栏显示。</summary>
    public bool IsDisplay { get; set; }
    /// <summary>主快捷键显示文本。</summary>
    public string Primary { get; set; } = string.Empty;
    /// <summary>次快捷键显示文本。</summary>
    public string Secondary { get; set; } = string.Empty;
    /// <summary>主快捷键是否冲突。</summary>
    public bool PrimaryConflict { get; set; }
    /// <summary>次快捷键是否冲突。</summary>
    public bool SecondaryConflict { get; set; }
    /// <summary>录制态：空串 / "primary" / "secondary"。</summary>
    public string Recording { get; set; } = string.Empty;
}

/// <summary>布局模式条目。</summary>
internal sealed class MacLayoutModeDto
{
    /// <summary>显示名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>说明文本。</summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>控制分页状态。</summary>
internal sealed class MacControlStateDto
{
    /// <summary>布局模式列表。</summary>
    public List<MacLayoutModeDto> LayoutModes { get; set; } = [];
    /// <summary>当前布局模式索引。</summary>
    public int LayoutIndex { get; set; }
    /// <summary>控制栏功能列表（顺序即显示顺序）。</summary>
    public List<MacHotkeyDto> Hotkeys { get; set; } = [];
    /// <summary>是否使用苹果键盘映射。</summary>
    public bool UseAppleKeyboard { get; set; }
    /// <summary>映射目标选项文本。</summary>
    public List<string> MappingTargets { get; set; } = [];
    /// <summary>⌘ Command 映射目标索引。</summary>
    public int CommandTarget { get; set; }
    /// <summary>⌥ Option 映射目标索引。</summary>
    public int OptionTarget { get; set; }
    /// <summary>⌃ Control 映射目标索引。</summary>
    public int ControlTarget { get; set; }
    /// <summary>当前是否处于手势录制态。</summary>
    public bool RecordingActive { get; set; }
}

/// <summary>EXIF 显示条目。</summary>
internal sealed class MacExifItemDto
{
    /// <summary>字段显示名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>是否显示。</summary>
    public bool Enabled { get; set; }
}

/// <summary>EXIF 分页状态。</summary>
internal sealed class MacExifStateDto
{
    /// <summary>EXIF 显示项列表（顺序即显示顺序）。</summary>
    public List<MacExifItemDto> Items { get; set; } = [];
    /// <summary>显示星级。</summary>
    public bool ShowRating { get; set; }
    /// <summary>安全修改文件星级。</summary>
    public bool SafeSetRating { get; set; }
    /// <summary>是否启用星级数据库。</summary>
    public bool EnableRatingDatabase { get; set; }
    /// <summary>数据库写入方式选项文本。</summary>
    public List<string> RatingDatabaseWriteModes { get; set; } = [];
    /// <summary>数据库写入方式当前选中索引。</summary>
    public int RatingDatabaseWriteMode { get; set; }
}

/// <summary>AI 分页状态。</summary>
internal sealed class MacAiStateDto
{
    /// <summary>相似度阈值（百分数）。</summary>
    public int SimilarityThreshold { get; set; }
    /// <summary>最多数量。</summary>
    public int MaxResults { get; set; }
    /// <summary>相似度阈值的格式化文本。</summary>
    public string SimilarityThresholdText { get; set; } = string.Empty;
    /// <summary>最多数量的格式化文本（`format.photoCount`）。</summary>
    public string MaxResultsText { get; set; } = string.Empty;
    /// <summary>是否显示 DINO 专属设置。</summary>
    public bool DinoEnabled { get; set; }
    /// <summary>即时计算 DINO。</summary>
    public bool ImmediateCompute { get; set; }
    /// <summary>即时计算 CV。</summary>
    public bool ImmediateCvCompute { get; set; }
    /// <summary>清库按钮当前文案。</summary>
    public string ClearButtonText { get; set; } = string.Empty;
    /// <summary>清库状态文字。</summary>
    public string ClearStatus { get; set; } = string.Empty;
    /// <summary>清库是否进行中。</summary>
    public bool ClearBusy { get; set; }
}

/// <summary>SwiftUI 回传的交互动作 DTO。</summary>
internal sealed class MacSettingsActionDto
{
    /// <summary>动作类型。</summary>
    public string Type { get; set; } = string.Empty;
    /// <summary>标量设置键（setBool / setInt 使用）。</summary>
    public string? Key { get; set; }
    /// <summary>文本载荷（applyPreset 使用）。</summary>
    public string? Text { get; set; }
    public string? PresetId { get; set; }
    /// <summary>录制事件字符载荷。</summary>
    public string? Characters { get; set; }
    /// <summary>布尔值。</summary>
    public bool BoolValue { get; set; }
    /// <summary>整数值。</summary>
    public int IntValue { get; set; }
    /// <summary>列表/预设索引。</summary>
    public int Index { get; set; }
    /// <summary>移动源索引。</summary>
    public int From { get; set; }
    /// <summary>移动目标索引。</summary>
    public int To { get; set; }
    /// <summary>历史导航方向。</summary>
    public bool Forward { get; set; }
    /// <summary>原生命令事件类型。</summary>
    public int EventType { get; set; }
    /// <summary>原生键码。</summary>
    public int KeyCode { get; set; }
    /// <summary>原生修饰键掩码。</summary>
    public ulong Modifiers { get; set; }
    /// <summary>鼠标按键编号。</summary>
    public int ButtonNumber { get; set; }
    /// <summary>滚轮纵向增量。</summary>
    public double ScrollingDeltaY { get; set; }
    /// <summary>是否为精确滚轮事件。</summary>
    public bool Precise { get; set; }
}

/// <summary>设置桥接 JSON 契约的 source-generated 上下文，兼容裁剪发布。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MacSettingsStateDto))]
[JsonSerializable(typeof(MacSettingsActionDto))]
internal partial class MacSettingsJsonContext : JsonSerializerContext;

/// <summary>libMacSettingsUI.dylib 的 C ABI 绑定：动态加载导出函数并提供强类型封装。
/// 每个导出入口都先 <see cref="EnsureLoaded"/>：动态库未载入时函数指针仍为 null，
/// 直接调用会跳到地址 0 崩溃（退出时关闭从未打开过的设置窗口曾命中）。</summary>
internal static unsafe class MacSettingsNative
{
    private const string LibraryName = "libMacSettingsUI.dylib";

    private static nint _library;
    private static delegate* unmanaged[Cdecl]<nint, void> _show;
    private static delegate* unmanaged[Cdecl]<nint, void> _updateState;
    private static delegate* unmanaged[Cdecl]<nint, void> _setActionHandler;
    private static delegate* unmanaged[Cdecl]<nint, void> _setCloseHandler;
    private static delegate* unmanaged[Cdecl]<void> _close;
    private static delegate* unmanaged[Cdecl]<int> _windowNumber;
    private static delegate* unmanaged[Cdecl]<int> _isDark;
    private static delegate* unmanaged[Cdecl]<int> _hasHostingController;
    private static delegate* unmanaged[Cdecl]<double, double, void> _setContentSize;
    private static delegate* unmanaged[Cdecl]<int, int, void> _beginRecording;
    private static delegate* unmanaged[Cdecl]<nint, void> _render;

    /// <summary>已载入的动态库句柄；工具窗口桥接复用同一份。</summary>
    internal static nint Library
    {
        get
        {
            EnsureLoaded();
            return _library;
        }
    }

    /// <summary>SwiftUI 回传动作的处理入口，由设置展示器在展示时挂接。</summary>
    internal static Func<string, int>? ActionSink { get; set; }
    /// <summary>窗口关闭回调入口，由设置展示器在展示时挂接。</summary>
    internal static Action? CloseSink { get; set; }

    /// <summary>首次调用时从 app bundle 的 MonoBundle 载入 SwiftUI 动态库。</summary>
    internal static void EnsureLoaded()
    {
        if (_library != 0) return;
        string monoBundle = System.IO.Path.Combine(NSBundle.MainBundle.BundlePath, "Contents", "MonoBundle", LibraryName);
        string path = File.Exists(monoBundle) ? monoBundle : System.IO.Path.Combine(AppContext.BaseDirectory, LibraryName);
        if (!File.Exists(path)) throw new InvalidOperationException($"原生设置动态库缺失：{path}");
        _library = NativeLibrary.Load(path);
        _show = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "pv_settings_show");
        _updateState = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "pv_settings_update_state");
        _setActionHandler = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "pv_settings_set_action_handler");
        _setCloseHandler = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "pv_settings_set_close_handler");
        _close = (delegate* unmanaged[Cdecl]<void>)NativeLibrary.GetExport(_library, "pv_settings_close");
        _windowNumber = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(_library, "pv_settings_window_number");
        _isDark = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(_library, "pv_settings_is_dark");
        _hasHostingController = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(_library, "pv_settings_has_hosting_controller");
        _setContentSize = (delegate* unmanaged[Cdecl]<double, double, void>)NativeLibrary.GetExport(_library, "pv_settings_set_content_size");
        _beginRecording = (delegate* unmanaged[Cdecl]<int, int, void>)NativeLibrary.GetExport(_library, "pv_settings_begin_recording");
        _render = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "pv_settings_render");
        _setActionHandler((nint)(delegate* unmanaged[Cdecl]<nint, int>)&HandleAction);
        _setCloseHandler((nint)(delegate* unmanaged[Cdecl]<void>)&HandleClose);
    }

    /// <summary>展示（或复用）设置窗口并载入状态 JSON。</summary>
    internal static void Show(string json) { EnsureLoaded(); InvokeUtf8(json, _show); }

    /// <summary>用最新状态 JSON 刷新窗口。</summary>
    internal static void UpdateState(string json) { EnsureLoaded(); InvokeUtf8(json, _updateState); }

    /// <summary>关闭设置窗口。</summary>
    internal static void Close() { EnsureLoaded(); _close(); }

    /// <summary>窗口号，供宿主截图取证。</summary>
    internal static int WindowNumber() { EnsureLoaded(); return _windowNumber(); }

    /// <summary>窗口是否为深色外观。</summary>
    internal static bool IsDark() { EnsureLoaded(); return _isDark() != 0; }

    /// <summary>内容控制器是否已挂载 SwiftUI 宿主视图。</summary>
    internal static bool HasHostingController() { EnsureLoaded(); return _hasHostingController() != 0; }

    /// <summary>调整窗口内容尺寸。</summary>
    internal static void SetContentSize(double width, double height) { EnsureLoaded(); _setContentSize(width, height); }

    /// <summary>进入快捷键录制态。</summary>
    internal static void BeginRecording(int index, bool primary) { EnsureLoaded(); _beginRecording(index, primary ? 1 : 0); }

    /// <summary>把窗口内容导出为 PNG。</summary>
    internal static void Render(string path) { EnsureLoaded(); InvokeUtf8(path, _render); }

    /// <summary>把托管字符串以 UTF-8 传入 C 函数。</summary>
    private static void InvokeUtf8(string value, delegate* unmanaged[Cdecl]<nint, void> function)
    {
        IntPtr pointer = Marshal.StringToCoTaskMemUTF8(value);
        try { function(pointer); }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    /// <summary>SwiftUI 动作回传入口：转交处理并返回消费标记。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HandleAction(nint utf8Json)
    {
        try { return ActionSink?.Invoke(Marshal.PtrToStringUTF8(utf8Json) ?? string.Empty) ?? 0; }
        catch (Exception exception)
        {
            Console.Error.WriteLine("[MacSettingsUI] action failed: " + exception);
            return 0;
        }
    }

    /// <summary>窗口关闭回传入口。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HandleClose()
    {
        try { CloseSink?.Invoke(); }
        catch (Exception exception) { Console.Error.WriteLine("[MacSettingsUI] close failed: " + exception); }
    }
}

/// <summary>libMacSettingsUI.dylib 中工具窗口导出的 C ABI 绑定：与设置共用同一动态库句柄。
/// 每个入口先取 <see cref="MacSettingsNative.Library"/>，确保函数指针已解析。</summary>
internal static unsafe class MacToolsNative
{
    private static delegate* unmanaged[Cdecl]<nint, void> _setSelectHandler;
    private static delegate* unmanaged[Cdecl]<nint, nint> _create;
    private static delegate* unmanaged[Cdecl]<nint, void> _updateState;
    private static delegate* unmanaged[Cdecl]<int, void> _select;
    private static bool _bound;

    /// <summary>SwiftUI 侧栏分类选择回传入口，由工具窗口在创建时挂接。</summary>
    internal static Action<int>? SelectSink { get; set; }

    /// <summary>解析工具窗口导出函数并注册选择回调（只做一次）。</summary>
    private static void EnsureLoaded()
    {
        nint library = MacSettingsNative.Library;
        if (_bound) return;
        _setSelectHandler = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(library, "pv_tools_set_select_handler");
        _create = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(library, "pv_tools_create");
        _updateState = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(library, "pv_tools_update_state");
        _select = (delegate* unmanaged[Cdecl]<int, void>)NativeLibrary.GetExport(library, "pv_tools_select");
        _setSelectHandler((nint)(delegate* unmanaged[Cdecl]<int, void>)&HandleSelect);
        _bound = true;
    }

    /// <summary>创建（或复用）工具窗口，返回窗口指针。</summary>
    internal static nint Create(nint detailView)
    {
        EnsureLoaded();
        return _create(detailView);
    }

    /// <summary>推送选中分类与 EXIF 可用性状态 JSON。</summary>
    internal static void UpdateState(string json)
    {
        EnsureLoaded();
        IntPtr pointer = Marshal.StringToCoTaskMemUTF8(json);
        try { _updateState(pointer); }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    /// <summary>程序化选择分类（验收用），与用户点击走同一绑定路径。</summary>
    internal static void Select(int index)
    {
        EnsureLoaded();
        _select(index);
    }

    /// <summary>SwiftUI 侧栏选择回传入口。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HandleSelect(int index)
    {
        try { SelectSink?.Invoke(index); }
        catch (Exception exception) { Console.Error.WriteLine("[MacToolsUI] select failed: " + exception); }
    }
}
