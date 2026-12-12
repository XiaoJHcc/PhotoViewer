using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using SettingsLayoutCapabilities = PhotoViewer.Core.Settings.LayoutCapabilities;
using StorageFilePicker = PhotoViewer.Core.Storage.FilePicker;

namespace PhotoViewer.Bootstrap;

/// <summary>
/// 强类型启动装配入口：各端原生壳在这里把平台端口一次性注入共享层。
/// <para>全部注册走编译期类型检查与 <see cref="PlatformFreezeGate"/> 的冻结判定：等值重复登记幂等，
/// 装配自检通过后常规运行拒绝替换；验收与压测在隔离运行中经 <see cref="BeginAcceptanceIsolation"/>
/// 打开显式窗口。查询属性直接读取各门面的单一真源，不保留第二份弱类型槽位。</para>
/// </summary>
public static class AppBootstrap
{
    private static readonly AppPlatformSlot[] RequiredSlots =
    [
        AppPlatformSlot.StorageProfileProbe,
        AppPlatformSlot.StorageAccessSessionFactory,
        AppPlatformSlot.PresentationDecoder,
        AppPlatformSlot.PresentationEncodingPolicy,
        AppPlatformSlot.HeifDecoder,
        AppPlatformSlot.RawDecoder,
        AppPlatformSlot.PerformanceBudget,
        AppPlatformSlot.MemoryBudgetProvider,
        AppPlatformSlot.SettingsStore,
        AppPlatformSlot.ViewStateStore,
        AppPlatformSlot.LogSink,
        AppPlatformSlot.LayoutCapabilities,
        AppPlatformSlot.UiDispatcher,
        AppPlatformSlot.AppResourceProvider,
        AppPlatformSlot.FilePicker,
        AppPlatformSlot.ExternalOpenBridge,
    ];

    private static readonly AppPlatformSlot[] AllSlots =
    [
        .. RequiredSlots,
        AppPlatformSlot.InferenceAccelerator,
    ];

    private static readonly object StateGate = new();
    private static IStorageAccessSessionFactory? _storageAccessSessionFactory;
    private static ISettingsStore? _settingsStore;
    private static IViewStateStore? _viewStateStore;
    private static ExternalOpenBridge? _externalOpenBridge;
    private static InferenceAcceleration? _inferenceAccelerator;
    private static bool _layoutCapabilitiesConfigured;

    /// <summary>
    /// 安装文件选择器的可替换性守卫：Storage 只持有委托，不反向依赖 Platform 层。
    /// </summary>
    static AppBootstrap()
    {
        StorageFilePicker.InstallReplacementGuard(
            static picker => PlatformFreezeGate.GuardReplace("FilePicker", StorageFilePicker.CurrentOrNull, picker));
    }

    /// <summary>APP-05 必需槽清单（装配自检查询口径）。</summary>
    public static IReadOnlyList<AppPlatformSlot> RequiredSlotsView { get; } = Array.AsReadOnly(RequiredSlots);

    /// <summary>是否已冻结。</summary>
    public static bool IsFrozen => PlatformFreezeGate.IsFrozen;

    /// <summary>当前是否处于验收隔离窗口内。</summary>
    public static bool IsAcceptanceIsolationActive => PlatformFreezeGate.IsAcceptanceIsolationActive;

    /// <summary>冻结后经验收隔离窗口完成的替换次数（诊断用）。</summary>
    public static int PostFreezeReplacementCount => PlatformFreezeGate.PostFreezeReplacementCount;

    // ---- 强类型注册入口 ----

    /// <summary>注入卷画像探测。</summary>
    /// <param name="probe">平台卷探测；必须同步、幂等且不抛异常。</param>
    public static void RegisterStorageProfileProbe(Func<string, StorageProfile> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        LocalStorageProfile.Configure(probe);
    }

    /// <summary>注入存储访问会话工厂。</summary>
    /// <param name="factory">平台访问会话工厂。</param>
    public static void RegisterStorageAccessSessionFactory(IStorageAccessSessionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (PlatformFreezeGate.GuardReplace("StorageAccessSessionFactory", _storageAccessSessionFactory, factory))
            _storageAccessSessionFactory = factory;
    }

    /// <summary>注入展示解码器与编码协商策略（两项整体替换）。</summary>
    /// <param name="decoder">平台展示解码器。</param>
    /// <param name="policy">展示编码协商策略。</param>
    public static void RegisterPresentationDecoder(
        IPresentationImageDecoder decoder,
        IPresentationEncodingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(policy);
        BitmapLoader.InitializePresentationDecoder(decoder, policy);
    }

    /// <summary>注入 HEIF 解码后端。</summary>
    /// <param name="decoder">HEIF 解码器。</param>
    public static void RegisterHeifDecoder(IHeifDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        HeifLoader.Initialize(decoder);
    }

    /// <summary>注入 RAW 解码后端。</summary>
    /// <param name="decoder">RAW 解码器。</param>
    public static void RegisterRawDecoder(IRawDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        RawLoader.Initialize(decoder);
    }

    /// <summary>注入性能预算。</summary>
    /// <param name="budget">平台性能预算。</param>
    public static void RegisterPerformanceBudget(IPerformanceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        PhotoViewer.Core.Platform.PerformanceBudget.Initialize(budget);
    }

    /// <summary>注入内存预算源并启动压力探测。</summary>
    /// <param name="provider">平台内存预算源。</param>
    /// <param name="eventsPath">压力事件流路径；缺省落在数据根 <c>logs/memory-events.jsonl</c>。</param>
    public static void RegisterMemoryBudgetProvider(IMemoryBudgetProvider provider, string? eventsPath = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        MemoryGovernor.Initialize(provider, eventsPath);
    }

    /// <summary>注入设置文档存储。</summary>
    /// <param name="store">设置存储。</param>
    public static void RegisterSettingsStore(ISettingsStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (PlatformFreezeGate.GuardReplace("SettingsStore", _settingsStore, store)) _settingsStore = store;
    }

    /// <summary>注入视图状态存储。</summary>
    /// <param name="store">视图状态存储。</param>
    public static void RegisterViewStateStore(IViewStateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (PlatformFreezeGate.GuardReplace("ViewStateStore", _viewStateStore, store)) _viewStateStore = store;
    }

    /// <summary>
    /// 注入手机布局能力与自动缓存口径：两项作为同一装配口径整体替换，一次注册最多计一次替换。
    /// </summary>
    /// <param name="phoneLayout">平台是否实现手机形态主屏。</param>
    /// <param name="automaticCacheLimit">缓存上限是否只按实测预算推导。</param>
    public static void RegisterLayoutCapabilities(bool phoneLayout, bool automaticCacheLimit)
    {
        lock (StateGate)
        {
            if (_layoutCapabilitiesConfigured
                && SettingsLayoutCapabilities.PhoneLayoutSupported == phoneLayout
                && BitmapLoader.AutomaticCacheLimit == automaticCacheLimit)
            {
                return;
            }

            var existing = _layoutCapabilitiesConfigured
                ? new PlatformLayoutCapabilities(
                    SettingsLayoutCapabilities.PhoneLayoutSupported,
                    BitmapLoader.AutomaticCacheLimit)
                : null;
            var incoming = new PlatformLayoutCapabilities(phoneLayout, automaticCacheLimit);
            if (!PlatformFreezeGate.GuardReplace("LayoutCapabilities", existing, incoming)) return;

            SettingsLayoutCapabilities.SetFromBootstrap(phoneLayout);
            BitmapLoader.SetAutomaticCacheLimitFromBootstrap(automaticCacheLimit);
            _layoutCapabilitiesConfigured = true;
        }
    }

    /// <summary>注入 UI 线程调度器。</summary>
    /// <param name="dispatcher">平台调度器。</param>
    public static void RegisterUiDispatcher(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        PhotoViewer.Core.Platform.UiDispatcher.Initialize(dispatcher);
    }

    /// <summary>注入打包资源访问。</summary>
    /// <param name="resources">资源访问实现。</param>
    public static void RegisterAppResources(IAppResourceProvider resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        AppResources.Initialize(resources);
    }

    /// <summary>注入文件选择器。</summary>
    /// <param name="picker">平台文件选择器。</param>
    public static void RegisterFilePicker(IFilePickerService picker)
    {
        ArgumentNullException.ThrowIfNull(picker);
        StorageFilePicker.Initialize(picker);
    }

    /// <summary>登记外部打开与单实例桥接。</summary>
    /// <param name="bridge">桥接描述。</param>
    public static void RegisterExternalOpenBridge(ExternalOpenBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        if (PlatformFreezeGate.GuardReplace("ExternalOpenBridge", _externalOpenBridge, bridge))
            _externalOpenBridge = bridge;
    }

    /// <summary>登记推理加速提供器（可选；缺省按 CPU 运行）。</summary>
    /// <param name="acceleration">执行提供器描述。</param>
    public static void RegisterInferenceAccelerator(InferenceAcceleration acceleration)
    {
        ArgumentNullException.ThrowIfNull(acceleration);
        if (PlatformFreezeGate.GuardReplace("InferenceAccelerator", _inferenceAccelerator, acceleration))
            _inferenceAccelerator = acceleration;
    }

    // ---- 强类型只读查询 ----

    /// <summary>当前卷画像探测。</summary>
    public static Func<string, StorageProfile>? StorageProfileProbe => LocalStorageProfile.DetectorOrNull;

    /// <summary>当前存储访问会话工厂。</summary>
    public static IStorageAccessSessionFactory? StorageAccessSessionFactory => _storageAccessSessionFactory;

    /// <summary>当前展示解码器。</summary>
    public static IPresentationImageDecoder? PresentationDecoder => BitmapLoader.PresentationDecoderOrNull;

    /// <summary>当前展示编码协商策略。</summary>
    public static IPresentationEncodingPolicy? PresentationEncodingPolicy => BitmapLoader.EncodingPolicyOrNull;

    /// <summary>当前 HEIF 解码后端。</summary>
    public static IHeifDecoder? HeifDecoder => HeifLoader.CurrentOrNull;

    /// <summary>当前 RAW 解码后端。</summary>
    public static IRawDecoder? RawDecoder => RawLoader.CurrentOrNull;

    /// <summary>当前性能预算。</summary>
    public static IPerformanceBudget? PerformanceBudget =>
        PhotoViewer.Core.Platform.PerformanceBudget.CurrentOrNull;

    /// <summary>当前内存预算源。</summary>
    public static IMemoryBudgetProvider? MemoryBudgetProvider => MemoryGovernor.BudgetProviderOrNull;

    /// <summary>当前设置文档存储。</summary>
    public static ISettingsStore? SettingsStore => _settingsStore;

    /// <summary>当前视图状态存储。</summary>
    public static IViewStateStore? ViewStateStore => _viewStateStore;

    /// <summary>当前布局与自动缓存口径；尚未配置时为 null。</summary>
    public static PlatformLayoutCapabilities? LayoutCapabilities => _layoutCapabilitiesConfigured
        ? new PlatformLayoutCapabilities(
            SettingsLayoutCapabilities.PhoneLayoutSupported,
            BitmapLoader.AutomaticCacheLimit)
        : null;

    /// <summary>当前 UI 线程调度器。</summary>
    public static IUiDispatcher? UiDispatcher => PhotoViewer.Core.Platform.UiDispatcher.CurrentOrNull;

    /// <summary>当前打包资源访问。</summary>
    public static IAppResourceProvider? AppResourceProvider => AppResources.CurrentOrNull;

    /// <summary>当前文件选择器。</summary>
    public static IFilePickerService? FilePicker => StorageFilePicker.CurrentOrNull;

    /// <summary>当前外部打开与单实例桥接。</summary>
    public static ExternalOpenBridge? ExternalOpenBridge => _externalOpenBridge;

    /// <summary>当前推理加速提供器；未注入表示按 CPU 运行。</summary>
    public static InferenceAcceleration? InferenceAccelerator => _inferenceAccelerator;

    /// <summary>
    /// 打开验收/压测隔离窗口：仅允许已注入覆盖数据根的隔离运行使用，窗口关闭后装配再次生效冻结。
    /// </summary>
    /// <param name="reason">用途（写入诊断日志）。</param>
    /// <returns>关闭窗口的句柄。</returns>
    public static IDisposable BeginAcceptanceIsolation(string reason) =>
        PlatformFreezeGate.BeginAcceptanceIsolation(reason);

    // ---- 校验与冻结 ----

    /// <summary>读取当前各端口的强类型快照。</summary>
    /// <returns>装配快照。</returns>
    public static AppPlatformSnapshot CaptureSnapshot() => new(
        StorageProfileProbe: LocalStorageProfile.DetectorOrNull,
        StorageAccessSessionFactory: _storageAccessSessionFactory,
        PresentationDecoder: BitmapLoader.PresentationDecoderOrNull,
        PresentationEncodingPolicy: BitmapLoader.EncodingPolicyOrNull,
        HeifDecoder: HeifLoader.CurrentOrNull,
        RawDecoder: RawLoader.CurrentOrNull,
        PerformanceBudget: PhotoViewer.Core.Platform.PerformanceBudget.CurrentOrNull,
        MemoryBudgetProvider: MemoryGovernor.BudgetProviderOrNull,
        SettingsStore: _settingsStore,
        ViewStateStore: _viewStateStore,
        LogSinkReady: AppLog.IsInitialized,
        LayoutCapabilities: _layoutCapabilitiesConfigured
            ? new PlatformLayoutCapabilities(
                SettingsLayoutCapabilities.PhoneLayoutSupported,
                BitmapLoader.AutomaticCacheLimit)
            : null,
        UiDispatcher: PhotoViewer.Core.Platform.UiDispatcher.CurrentOrNull,
        AppResourceProvider: AppResources.CurrentOrNull,
        FilePicker: StorageFilePicker.CurrentOrNull,
        ExternalOpenBridge: _externalOpenBridge,
        InferenceAccelerator: _inferenceAccelerator);

    /// <summary>
    /// 纯校验：按 APP-05 必需性核对端口快照，缺项一次性列出并抛出 <see cref="AppAssemblyIncompleteException"/>。
    /// </summary>
    /// <param name="snapshot">端口快照。</param>
    /// <returns>校验通过时的逐槽结论。</returns>
    public static AppPlatformAssemblyReport ValidateAssembly(AppPlatformSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var statuses = new List<AppPlatformSlotStatus>(AllSlots.Length);
        foreach (var slot in AllSlots)
        {
            var required = IsRequired(slot);
            if (slot == AppPlatformSlot.LogSink)
            {
                statuses.Add(new AppPlatformSlotStatus(slot, Required: true, snapshot.LogSinkReady, null));
                continue;
            }

            var implementation = ImplementationOf(snapshot, slot);
            statuses.Add(new AppPlatformSlotStatus(slot, required, implementation is not null, implementation));
        }

        var report = new AppPlatformAssemblyReport(statuses, frozen: false);
        if (report.MissingRequired.Count > 0) throw new AppAssemblyIncompleteException(report.MissingRequired);
        return report;
    }

    /// <summary>
    /// 装配结束自检：校验必需端口齐全、记录可选能力回退，通过后冻结端口替换与日志输出端
    /// （APP-04/APP-05/ARCH-02）。同一进程内二次自检不改变冻结状态，只返回结论。
    /// </summary>
    /// <param name="entryPoint">装配入口标识，用于诊断。</param>
    /// <returns>逐槽自检结论。</returns>
    public static AppPlatformAssemblyReport VerifyAssemblyComplete(string entryPoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPoint);
        if (!AppDataRoot.IsInitialized)
        {
            throw new InvalidOperationException(
                $"{entryPoint} 装配自检前必须先注入应用数据根（ARCH-08）。");
        }

        var report = ValidateAssembly(CaptureSnapshot());
        if (PlatformFreezeGate.IsFrozen) return new AppPlatformAssemblyReport(report.Slots, frozen: true);

        PlatformFreezeGate.Freeze();
        AppLog.Freeze();
        var logger = AppLog.For(typeof(AppBootstrap));
        logger.LogInformation(
            "{EntryPoint} 装配自检通过并冻结：{Present}/{Total} 个平台端口已注入",
            entryPoint,
            report.Present.Count,
            report.Slots.Count);
        foreach (var slot in report.OptionalFallbacks)
        {
            logger.LogInformation(
                "{EntryPoint} 可选平台能力 {Slot} 未注入，按登记回退契约运行（推理加速缺省 CPU）",
                entryPoint,
                slot);
        }

        return new AppPlatformAssemblyReport(report.Slots, frozen: true);
    }

    private static bool IsRequired(AppPlatformSlot slot) => Array.IndexOf(RequiredSlots, slot) >= 0;

    /// <summary>按端口给出已注入实现的类型名；未注入返回 null（装配结论用）。</summary>
    private static string? ImplementationOf(AppPlatformSnapshot snapshot, AppPlatformSlot slot) => slot switch
    {
        AppPlatformSlot.StorageProfileProbe => snapshot.StorageProfileProbe?.GetType().FullName,
        AppPlatformSlot.StorageAccessSessionFactory => snapshot.StorageAccessSessionFactory?.GetType().FullName,
        AppPlatformSlot.PresentationDecoder => snapshot.PresentationDecoder?.GetType().FullName,
        AppPlatformSlot.PresentationEncodingPolicy => snapshot.PresentationEncodingPolicy?.GetType().FullName,
        AppPlatformSlot.HeifDecoder => snapshot.HeifDecoder?.GetType().FullName,
        AppPlatformSlot.RawDecoder => snapshot.RawDecoder?.GetType().FullName,
        AppPlatformSlot.PerformanceBudget => snapshot.PerformanceBudget?.GetType().FullName,
        AppPlatformSlot.MemoryBudgetProvider => snapshot.MemoryBudgetProvider?.GetType().FullName,
        AppPlatformSlot.SettingsStore => snapshot.SettingsStore?.GetType().FullName,
        AppPlatformSlot.ViewStateStore => snapshot.ViewStateStore?.GetType().FullName,
        AppPlatformSlot.LayoutCapabilities => snapshot.LayoutCapabilities is null
            ? null
            : typeof(PlatformLayoutCapabilities).FullName,
        AppPlatformSlot.UiDispatcher => snapshot.UiDispatcher?.GetType().FullName,
        AppPlatformSlot.AppResourceProvider => snapshot.AppResourceProvider?.GetType().FullName,
        AppPlatformSlot.FilePicker => snapshot.FilePicker?.GetType().FullName,
        AppPlatformSlot.ExternalOpenBridge => snapshot.ExternalOpenBridge?.GetType().FullName,
        AppPlatformSlot.InferenceAccelerator => snapshot.InferenceAccelerator?.GetType().FullName,
        _ => null,
    };
}
