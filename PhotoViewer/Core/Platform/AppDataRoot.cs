using System;
using System.IO;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Core.Platform;

/// <summary>数据根所在平台的目录惯例：桌面端按产品显示名分目录，移动端统一落在应用沙盒内。</summary>
public enum AppDataRootProfile
{
    /// <summary>Windows / macOS：同一系统用户目录下按产品键派生独立目录。</summary>
    Desktop,

    /// <summary>iOS / Android：应用沙盒已按包身份隔离，产品共用沙盒内 <c>PhotoViewer</c> 子目录。</summary>
    Mobile,
}

/// <summary>EDITION-08 内部产品键。</summary>
public static class AppDataRootProductKeys
{
    public const string Standard = "photoviewer.standard";
    public const string Ai = "photoviewer.ai";
}

/// <summary>
/// ARCH-08 纯路径布局：由产品键、平台惯例与可选覆盖根解析数据根及固定子目录。
/// 只做路径推导，不创建目录、不写探针，供验收断言与进程外工具复用。
/// </summary>
public sealed record AppDataRootLayout
{
    /// <summary>桌面端标准版目录名；与既有安装路径一致。</summary>
    public const string DesktopStandardDirectoryName = "PhotoViewer";

    /// <summary>桌面端 AI 版目录名；与 Windows 显示名一致。</summary>
    public const string DesktopAiDirectoryName = "PhotoViewer AI";

    /// <summary>移动端沙盒内目录名；两版各自沙盒内沿用同一用户路径。</summary>
    public const string MobileDirectoryName = "PhotoViewer";

    private AppDataRootLayout(string productKey, AppDataRootProfile profile, string root)
    {
        ProductKey = productKey;
        Profile = profile;
        Root = root;
    }

    public string ProductKey { get; }

    public AppDataRootProfile Profile { get; }

    /// <summary>数据根目录（绝对路径）。</summary>
    public string Root { get; }

    /// <summary>设置文档路径。</summary>
    public string SettingsFilePath => Path.Combine(Root, "settings.json");

    /// <summary>视图状态文件路径；Apple/Android 偏好载体以包身份为域，Windows 壳沿用该文件。</summary>
    public string ViewStateFilePath => Path.Combine(Root, "native-ui.json");

    /// <summary>永久资产库路径。</summary>
    public string LibraryDatabasePath => Path.Combine(Root, "library.db");

    /// <summary>可重建特征缓存库路径。</summary>
    public string FeatureDatabasePath => Path.Combine(Root, "features.db");

    /// <summary>可重建 I/O 加速缓存库路径。</summary>
    public string IoCacheDatabasePath => Path.Combine(Root, "io_cache.db");

    /// <summary>私有日志目录。</summary>
    public string LogsDirectory => Path.Combine(Root, "logs");

    /// <summary>内存压力事件流路径。</summary>
    public string MemoryEventsPath => Path.Combine(LogsDirectory, "memory-events.jsonl");

    /// <summary>可重建缓存目录（物化文件等）。</summary>
    public string CacheDirectory => Path.Combine(Root, "cache");

    /// <summary>
    /// 解析布局。覆盖根优先于平台惯例，用于验收、压测与契约自检的隔离运行。
    /// </summary>
    /// <param name="productKey">EDITION-08 产品键。</param>
    /// <param name="baseDirectory">平台基础目录（桌面为 LocalApplicationData / ApplicationData，移动为沙盒目录）。</param>
    /// <param name="profile">桌面或移动目录惯例。</param>
    /// <param name="overrideRoot">可选覆盖根；传入后直接作为数据根。</param>
    public static AppDataRootLayout Resolve(
        string productKey,
        string baseDirectory,
        AppDataRootProfile profile,
        string? overrideRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productKey);
        if (productKey is not AppDataRootProductKeys.Standard and not AppDataRootProductKeys.Ai)
            throw new ArgumentException($"未登记的产品键：{productKey}", nameof(productKey));
        if (!Enum.IsDefined(profile))
            throw new ArgumentOutOfRangeException(nameof(profile), profile, "未登记的数据根平台惯例");

        if (!string.IsNullOrWhiteSpace(overrideRoot))
            return new AppDataRootLayout(productKey, profile, Path.GetFullPath(overrideRoot));

        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        string directoryName = profile switch
        {
            AppDataRootProfile.Desktop => productKey == AppDataRootProductKeys.Ai
                ? DesktopAiDirectoryName
                : DesktopStandardDirectoryName,
            _ => MobileDirectoryName,
        };
        return new AppDataRootLayout(
            productKey,
            profile,
            Path.GetFullPath(Path.Combine(baseDirectory, directoryName)));
    }
}

/// <summary>
/// ARCH-06/ARCH-08 进程级应用数据根：启动期一次性注入产品键、平台目录惯例与可选覆盖根，
/// 创建固定子目录并写探针；初始化后不可变更。不可写时记录只读状态，供默认写入路径拒绝写盘。
/// </summary>
public static class AppDataRoot
{
    private static readonly object Gate = new();
    private static AppDataRootLayout? _layout;
    private static bool _isOverridden;
    private static bool _isReadOnly;
    private static string? _readOnlyReason;

    /// <summary>是否已完成启动期注入。</summary>
    public static bool IsInitialized
    {
        get { lock (Gate) return _layout != null; }
    }

    /// <summary>当前布局；未初始化时抛错，绝不回退到用户目录或另一产品目录。</summary>
    public static AppDataRootLayout Layout
    {
        get
        {
            lock (Gate)
                return _layout ?? throw new InvalidOperationException("应用数据根尚未初始化，禁止回退到用户目录或产品默认目录");
        }
    }

    /// <summary>数据根是否由启动期覆盖根解析（验收、压测与契约自检的隔离运行）。</summary>
    public static bool IsOverridden
    {
        get { lock (Gate) return _isOverridden; }
    }

    /// <summary>数据根写入探针是否失败；只读状态下产品仍可启动，但默认写入路径会报告失败。</summary>
    public static bool IsReadOnly
    {
        get { lock (Gate) return _isReadOnly; }
    }

    /// <summary>只读原因（首次目录创建或探针失败的系统错误）。</summary>
    public static string? ReadOnlyReason
    {
        get { lock (Gate) return _readOnlyReason; }
    }

    public static string Root => Layout.Root;

    public static string SettingsFilePath => Layout.SettingsFilePath;

    public static string ViewStateFilePath => Layout.ViewStateFilePath;

    public static string LibraryDatabasePath => Layout.LibraryDatabasePath;

    public static string FeatureDatabasePath => Layout.FeatureDatabasePath;

    public static string IoCacheDatabasePath => Layout.IoCacheDatabasePath;

    public static string LogsDirectory => Layout.LogsDirectory;

    public static string MemoryEventsPath => Layout.MemoryEventsPath;

    public static string CacheDirectory => Layout.CacheDirectory;

    /// <summary>
    /// 启动期注入唯一数据根。重复调用必须传入相同布局，运行中不可热替换。
    /// </summary>
    /// <param name="productKey">EDITION-08 产品键。</param>
    /// <param name="baseDirectory">平台基础目录。</param>
    /// <param name="profile">桌面或移动目录惯例。</param>
    /// <param name="overrideRoot">可选覆盖根；验收、压测与契约自检必须注入。</param>
    public static void Initialize(
        string productKey,
        string baseDirectory,
        AppDataRootProfile profile,
        string? overrideRoot = null)
    {
        var layout = AppDataRootLayout.Resolve(productKey, baseDirectory, profile, overrideRoot);
        lock (Gate)
        {
            if (_layout != null)
            {
                if (!_layout.Equals(layout))
                    throw new InvalidOperationException($"应用数据根已在 {_layout.Root} 初始化，运行中不可变更为 {layout.Root}");
                return;
            }

            _layout = layout;
            _isOverridden = !string.IsNullOrWhiteSpace(overrideRoot);
            var probe = ProbeWritable(layout);
            _isReadOnly = !probe.Writable;
            _readOnlyReason = probe.Reason;
        }
    }

    /// <summary>
    /// 在默认写入路径前执行只读守卫：数据根不可写时抛 <see cref="UserFacingException"/>，
    /// 不回退到其它产品或公共目录。
    /// </summary>
    public static void EnsureWritable()
    {
        lock (Gate)
        {
            if (_layout == null)
                throw new InvalidOperationException("应用数据根尚未初始化，禁止写入用户目录");
            if (!_isReadOnly) return;
            throw new UserFacingException(
                Strings.Reason.ReadOnly,
                _readOnlyReason is { Length: > 0 } reason ? reason : null);
        }
    }

    /// <summary>
    /// 创建固定目录并写探针；纯函数式诊断入口，不改变进程数据根状态，供只读断言复用。
    /// </summary>
    /// <param name="layout">待探测的布局。</param>
    /// <returns>是否可写及失败原因。</returns>
    public static (bool Writable, string? Reason) ProbeWritable(AppDataRootLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string? probePath = null;
        try
        {
            Directory.CreateDirectory(layout.Root);
            Directory.CreateDirectory(layout.LogsDirectory);
            Directory.CreateDirectory(layout.CacheDirectory);
            probePath = Path.Combine(layout.LogsDirectory, ".write-probe-" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }

            File.Delete(probePath);
            return (true, null);
        }
        catch (Exception exception)
        {
            if (probePath != null)
            {
                try { File.Delete(probePath); }
                catch { /* 探针清理失败不改变只读判定 */ }
            }

            return (false, exception.Message);
        }
    }
}
