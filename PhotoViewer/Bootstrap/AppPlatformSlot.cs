using System;
using System.Collections.Generic;
using System.Linq;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Bootstrap;

/// <summary>
/// APP-05 平台注入槽：必需性与各端实现见 <c>Design/backend/07-settings-app.md</c>。
/// </summary>
public enum AppPlatformSlot
{
    /// <summary>卷画像探测（本地引用构造期调用）。</summary>
    StorageProfileProbe,

    /// <summary>存储访问会话工厂（安全作用域租约）。</summary>
    StorageAccessSessionFactory,

    /// <summary>展示解码器。</summary>
    PresentationDecoder,

    /// <summary>展示编码协商策略。</summary>
    PresentationEncodingPolicy,

    /// <summary>HEIF 解码后端。</summary>
    HeifDecoder,

    /// <summary>RAW 解码后端。</summary>
    RawDecoder,

    /// <summary>性能预算。</summary>
    PerformanceBudget,

    /// <summary>内存预算与 OS 压力源。</summary>
    MemoryBudgetProvider,

    /// <summary>设置文档存储。</summary>
    SettingsStore,

    /// <summary>视图状态存储。</summary>
    ViewStateStore,

    /// <summary>日志输出端（由 <see cref="PhotoViewer.Core.Diagnostics.AppLog"/> 注入状态判定）。</summary>
    LogSink,

    /// <summary>手机布局能力与自动缓存上限口径。</summary>
    LayoutCapabilities,

    /// <summary>UI 线程调度器。</summary>
    UiDispatcher,

    /// <summary>打包资源访问。</summary>
    AppResourceProvider,

    /// <summary>文件选择器。</summary>
    FilePicker,

    /// <summary>外部打开与单实例桥接（命令行、Finder/Dock、Intent、Scene、拖放）。</summary>
    ExternalOpenBridge,

    /// <summary>推理加速提供器（仅 AI 版，可选；缺省按 CPU 运行）。</summary>
    InferenceAccelerator,
}

/// <summary>APP-05 外部打开与单实例桥接登记：平台名、接线实现与共享请求通道实例。</summary>
/// <param name="Platform">平台标识。</param>
/// <param name="Wiring">实际接线的桥接实现（静态类可用类型名描述）。</param>
/// <param name="Inbox">外部打开请求汇入的通道实例。</param>
public sealed record ExternalOpenBridge(string Platform, string Wiring, object Inbox);

/// <summary>APP-05 推理加速提供器描述；未注入时按 CPU 运行。</summary>
/// <param name="Provider">平台执行提供器名称（DirectML / CoreML / NNAPI 等）。</param>
public sealed record InferenceAcceleration(string Provider);

/// <summary>APP-05 布局与自动缓存口径，随装配一次性注入。</summary>
/// <param name="PhoneLayout">平台是否实现手机形态主屏。</param>
/// <param name="AutomaticCacheLimit">缓存上限是否只按实测预算推导。</param>
public sealed record PlatformLayoutCapabilities(bool PhoneLayout, bool AutomaticCacheLimit);

/// <summary>装配自检里单个注册槽的结论。</summary>
/// <param name="Slot">注册槽。</param>
/// <param name="Required">是否必需。</param>
/// <param name="Present">是否已注入。</param>
/// <param name="Implementation">已注入实现的类型名（未注入为 null）。</param>
public sealed record AppPlatformSlotStatus(
    AppPlatformSlot Slot,
    bool Required,
    bool Present,
    string? Implementation);

/// <summary>
/// APP-04/APP-05/ARCH-02 装配自检结论。
/// </summary>
public sealed class AppPlatformAssemblyReport
{
    internal AppPlatformAssemblyReport(
        IReadOnlyList<AppPlatformSlotStatus> slots,
        bool frozen)
    {
        Slots = slots;
        Frozen = frozen;
    }

    /// <summary>逐槽结论。</summary>
    public IReadOnlyList<AppPlatformSlotStatus> Slots { get; }

    /// <summary>校验完成后的冻结状态。</summary>
    public bool Frozen { get; }

    /// <summary>缺失的必需槽。</summary>
    public IReadOnlyList<AppPlatformSlot> MissingRequired =>
        Slots.Where(status => status.Required && !status.Present).Select(status => status.Slot).ToArray();

    /// <summary>已注入的槽。</summary>
    public IReadOnlyList<AppPlatformSlot> Present =>
        Slots.Where(status => status.Present).Select(status => status.Slot).ToArray();

    /// <summary>按登记回退契约运行的可选能力（当前仅推理加速：缺省 CPU）。</summary>
    public IReadOnlyList<AppPlatformSlot> OptionalFallbacks =>
        Slots.Where(status => !status.Required && !status.Present).Select(status => status.Slot).ToArray();
}

/// <summary>
/// 启动装配缺项：列出全部缺失的必需槽，便于一次性补齐而不是逐个试错。
/// </summary>
public sealed class AppAssemblyIncompleteException : InvalidOperationException
{
    /// <summary>创建异常。</summary>
    /// <param name="missing">缺失的必需槽。</param>
    public AppAssemblyIncompleteException(IReadOnlyList<AppPlatformSlot> missing)
        : base("启动装配缺少必需平台能力：" + string.Join("、", missing))
    {
        MissingSlots = missing;
    }

    /// <summary>缺失的必需槽。</summary>
    public IReadOnlyList<AppPlatformSlot> MissingSlots { get; }
}

/// <summary>
/// 某一时刻的平台端口强类型快照：装配自检按编译期端口类型读取，不使用弱类型槽位与运行时类型转换。
/// 未注入的端口为 null，日志输出端以 <paramref name="LogSinkReady"/> 表示其注入状态。
/// </summary>
public sealed record AppPlatformSnapshot(
    Func<string, StorageProfile>? StorageProfileProbe,
    IStorageAccessSessionFactory? StorageAccessSessionFactory,
    IPresentationImageDecoder? PresentationDecoder,
    IPresentationEncodingPolicy? PresentationEncodingPolicy,
    IHeifDecoder? HeifDecoder,
    IRawDecoder? RawDecoder,
    IPerformanceBudget? PerformanceBudget,
    IMemoryBudgetProvider? MemoryBudgetProvider,
    ISettingsStore? SettingsStore,
    IViewStateStore? ViewStateStore,
    bool LogSinkReady,
    PlatformLayoutCapabilities? LayoutCapabilities,
    IUiDispatcher? UiDispatcher,
    IAppResourceProvider? AppResourceProvider,
    IFilePickerService? FilePicker,
    ExternalOpenBridge? ExternalOpenBridge,
    InferenceAcceleration? InferenceAccelerator);
