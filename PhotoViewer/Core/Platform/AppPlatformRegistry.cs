using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Platform;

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

    /// <summary>日志输出端（由 <see cref="AppLog"/> 注入状态判定）。</summary>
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
/// APP-04/APP-05/ARCH-02 装配注册表：平台能力只在启动期注入一次，装配自检通过后冻结；
/// 冻结后任何常规运行的再次注入都抛 <see cref="InvalidOperationException"/>，避免在途异步任务观测到撕裂的能力视图。
/// <para>验收与压测的隔离运行（已注入覆盖数据根）可经 <see cref="BeginAcceptanceIsolation"/> 打开显式窗口，
/// 在产品装配完成后临时替换端口；窗口结束时自动恢复冻结，不存在常驻解锁入口。</para>
/// </summary>
public static class AppPlatformRegistry
{
    /// <summary>
    /// 首次使用注册表时把「可替换性守卫」交给 Core.Storage 的门面（冻结必然经过注册表，
    /// 因此冻结之后的直接调用一定能看到守卫）；避免 ModuleInitializer 与反向依赖。
    /// </summary>
    private static readonly bool StorageGuardsInstalled = InstallStorageGuards();

    private static readonly object Gate = new();
    private static readonly Dictionary<AppPlatformSlot, object> Slots = new();
    private static readonly List<IDisposable> AcceptanceWindows = new();
    private static bool _frozen;
    private static int _postFreezeReplacements;

    /// <summary>装配自检是否已通过并冻结。</summary>
    public static bool IsFrozen
    {
        get { lock (Gate) return _frozen; }
    }

    /// <summary>冻结后经验收隔离窗口完成的替换次数（诊断用）。</summary>
    public static int PostFreezeReplacementCount
    {
        get { lock (Gate) return _postFreezeReplacements; }
    }

    /// <summary>当前是否处于验收隔离窗口内。</summary>
    public static bool IsAcceptanceIsolationActive
    {
        get { lock (Gate) return AcceptanceWindows.Count > 0; }
    }

    /// <summary>注入平台能力；冻结后仅验收隔离窗口内允许替换。</summary>
    /// <param name="slot">注册槽。</param>
    /// <param name="implementation">实现实例或平台端口对象。</param>
    public static void Register(AppPlatformSlot slot, object implementation)
    {
        ArgumentNullException.ThrowIfNull(implementation);
        EnsureSlotContract(slot, implementation);
        bool replacedAfterFreeze = false;
        lock (Gate)
        {
            if (Slots.TryGetValue(slot, out var existing) && IsSameValue(existing, implementation)) return;
            if (_frozen)
            {
                if (AcceptanceWindows.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"平台注册槽 {slot} 已在启动装配自检后冻结，禁止在常规运行中替换（ARCH-02）；"
                        + "验收与压测须在隔离运行中经 AppPlatformRegistry.BeginAcceptanceIsolation 打开显式窗口。");
                }

                replacedAfterFreeze = true;
                _postFreezeReplacements++;
            }

            Slots[slot] = implementation;
        }

        if (replacedAfterFreeze)
        {
            AppLog.For(typeof(AppPlatformRegistry)).LogWarning(
                "平台注册槽 {Slot} 在验收隔离窗口内被替换为 {Implementation}",
                slot,
                implementation.GetType().FullName);
        }
    }

    /// <summary>
    /// 一次登记多个槽：先整体做冻结判定，再统一写入，避免第二个槽被拒绝时留下半替换状态。
    /// </summary>
    /// <param name="registrations">槽与实现的组合。</param>
    public static void RegisterAll(params (AppPlatformSlot Slot, object Implementation)[] registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        foreach (var (_, implementation) in registrations) ArgumentNullException.ThrowIfNull(implementation);
        // 先整体校验类型契约，再做冻结判定与写入：任一槽不符时不得留下半替换状态。
        foreach (var (slot, implementation) in registrations) EnsureSlotContract(slot, implementation);

        bool replacedAfterFreeze = false;
        lock (Gate)
        {
            var effective = registrations
                .Where(item => !(Slots.TryGetValue(item.Slot, out var existing) && IsSameValue(existing, item.Implementation)))
                .ToArray();
            if (effective.Length == 0) return;

            if (_frozen)
            {
                if (AcceptanceWindows.Count == 0)
                {
                    throw new InvalidOperationException(
                        "平台注册槽 " + string.Join("、", effective.Select(item => item.Slot))
                        + " 已在启动装配自检后冻结，禁止在常规运行中替换（ARCH-02）。");
                }

                replacedAfterFreeze = true;
                _postFreezeReplacements += effective.Length;
            }

            foreach (var (slot, implementation) in effective) Slots[slot] = implementation;
        }

        if (replacedAfterFreeze)
        {
            AppLog.For(typeof(AppPlatformRegistry)).LogWarning(
                "平台注册槽 {Slots} 在验收隔离窗口内被替换", string.Join(",", registrations.Select(item => item.Slot)));
        }
    }

    /// <summary>
    /// 更新布局与自动缓存口径：先过同一冻结判定，再写槽；被拒绝时调用方不得写入本地字段。
    /// </summary>
    /// <param name="update">基于当前口径生成新口径。</param>
    public static void UpdateLayoutCapabilities(Func<PlatformLayoutCapabilities, PlatformLayoutCapabilities> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        PlatformLayoutCapabilities next;
        lock (Gate)
        {
            var current = Slots.TryGetValue(AppPlatformSlot.LayoutCapabilities, out var value)
                && value is PlatformLayoutCapabilities capabilities
                    ? capabilities
                    : new PlatformLayoutCapabilities(PhoneLayout: false, AutomaticCacheLimit: false);
            next = update(current);
            if (next.Equals(current)) return;
        }

        Register(AppPlatformSlot.LayoutCapabilities, next);
    }

    /// <summary>取已注入实现；未注入返回 null。</summary>
    /// <param name="slot">注册槽。</param>
    /// <returns>实现实例，未注入为 null。</returns>
    public static object? Get(AppPlatformSlot slot)
    {
        lock (Gate) return Slots.TryGetValue(slot, out var value) ? value : null;
    }

    /// <summary>取已注入实现；未注入立即抛错（禁止静默回退到默认实现）。</summary>
    /// <typeparam name="T">端口类型。</typeparam>
    /// <param name="slot">注册槽。</param>
    /// <returns>已注入实现。</returns>
    public static T Require<T>(AppPlatformSlot slot) where T : class
    {
        object? value;
        lock (Gate) Slots.TryGetValue(slot, out value);
        return value as T ?? throw new InvalidOperationException(
            value == null
                ? $"平台能力 {slot}（{typeof(T).Name}）尚未注入：请在启动装配阶段显式注入，禁止依赖默认实现。"
                : $"平台能力 {slot} 注入类型 {value.GetType().FullName} 不满足 {typeof(T).FullName}。");
    }

    /// <summary>
    /// 装配结束自检：校验必需槽齐全、记录可选能力回退，通过后冻结注册表（APP-04/APP-05/ARCH-02）。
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

        Dictionary<AppPlatformSlot, object> snapshot;
        lock (Gate) snapshot = new Dictionary<AppPlatformSlot, object>(Slots);

        var report = ValidateAssembly(snapshot, AppLog.IsInitialized);

        lock (Gate)
        {
            if (_frozen)
            {
                // 同一进程内二次装配自检（隔离运行重启壳）不改变冻结状态，只返回结论。
                return new AppPlatformAssemblyReport(report.Slots, frozen: true);
            }

            _frozen = true;
        }

        AppLog.Freeze();
        var logger = AppLog.For(typeof(AppPlatformRegistry));
        logger.LogInformation(
            "{EntryPoint} 装配自检通过并冻结：{Present}/{Total} 个平台注册槽已注入",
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

    /// <summary>
    /// 纯校验：按 APP-05 必需性核对注册槽快照，缺项一次性列出并抛出 <see cref="AppAssemblyIncompleteException"/>。
    /// </summary>
    /// <param name="slots">注册槽快照。</param>
    /// <param name="logSinkReady">日志输出端是否已注入。</param>
    /// <returns>校验通过时的逐槽结论。</returns>
    public static AppPlatformAssemblyReport ValidateAssembly(
        IReadOnlyDictionary<AppPlatformSlot, object> slots,
        bool logSinkReady)
    {
        ArgumentNullException.ThrowIfNull(slots);
        // 槽契约按运行时类型校验：注册了无关对象时不得被当作“已注入”通过必需性检查。
        foreach (var (slot, value) in slots)
        {
            if (slot == AppPlatformSlot.LogSink || value == null) continue;
            EnsureSlotContract(slot, value);
        }

        var statuses = new List<AppPlatformSlotStatus>(RequiredSlots.Length + 1);
        foreach (var slot in AllSlots)
        {
            var required = IsRequired(slot);
            if (slot == AppPlatformSlot.LogSink)
            {
                statuses.Add(new AppPlatformSlotStatus(slot, Required: true, logSinkReady, null));
                continue;
            }

            var present = slots.TryGetValue(slot, out var value) && value != null;
            statuses.Add(new AppPlatformSlotStatus(slot, required, present, present ? value!.GetType().FullName : null));
        }

        var report = new AppPlatformAssemblyReport(statuses, frozen: false);
        if (report.MissingRequired.Count > 0) throw new AppAssemblyIncompleteException(report.MissingRequired);
        return report;
    }

    /// <summary>
    /// 打开验收/压测隔离窗口：仅允许已注入覆盖数据根的运行使用，窗口关闭后装配再次生效冻结。
    /// </summary>
    /// <param name="reason">用途（写入诊断日志）。</param>
    /// <returns>关闭窗口的句柄。</returns>
    public static IDisposable BeginAcceptanceIsolation(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (!AppDataRoot.IsInitialized || !AppDataRoot.IsOverridden)
        {
            throw new InvalidOperationException(
                "验收隔离窗口只允许在已注入覆盖数据根的隔离运行中打开（ARCH-06/ARCH-08）。");
        }

        var window = new AcceptanceWindow(reason);
        lock (Gate) AcceptanceWindows.Add(window);
        AppLog.For(typeof(AppPlatformRegistry)).LogInformation("验收隔离窗口已打开：{Reason}", reason);
        return window;
    }

    private sealed class AcceptanceWindow : IDisposable
    {
        private readonly string _reason;
        private bool _disposed;

        public AcceptanceWindow(string reason) => _reason = reason;

        public void Dispose()
        {
            lock (Gate)
            {
                if (_disposed) return;
                _disposed = true;
                AcceptanceWindows.Remove(this);
            }

            AppLog.For(typeof(AppPlatformRegistry)).LogInformation("验收隔离窗口已关闭：{Reason}", _reason);
        }
    }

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

    /// <summary>APP-05 必需槽清单（装配自检查询口径）。</summary>
    public static IReadOnlyList<AppPlatformSlot> RequiredSlotsView { get; } = Array.AsReadOnly(RequiredSlots);

    private static readonly AppPlatformSlot[] AllSlots =
    [
        .. RequiredSlots,
        AppPlatformSlot.InferenceAccelerator,
    ];

    private static bool IsRequired(AppPlatformSlot slot) => Array.IndexOf(RequiredSlots, slot) >= 0;

    private static bool InstallStorageGuards()
    {
        FilePicker.InstallReplacementGuard(static picker =>
        {
            try
            {
                Register(AppPlatformSlot.FilePicker, picker);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        });
        return true;
    }

    /// <summary>
    /// 槽契约表：注册与装配校验都按实际运行时类型核对，防止把无关对象登记成平台能力。
    /// B0 不得静态引用 B1 的端口接口（ARCH-01），跨层契约按类型名在运行时解析。
    /// </summary>
    private static readonly Lazy<Dictionary<AppPlatformSlot, Type>> SlotContracts =
        new(BuildSlotContracts, LazyThreadSafetyMode.ExecutionAndPublication);

    private static Dictionary<AppPlatformSlot, Type> BuildSlotContracts()
    {
        var contracts = new Dictionary<AppPlatformSlot, Type>
        {
            [AppPlatformSlot.StorageProfileProbe] =
                typeof(Func<,>).MakeGenericType(typeof(string), typeof(StorageProfile)),
            [AppPlatformSlot.StorageAccessSessionFactory] = typeof(IStorageAccessSessionFactory),
            [AppPlatformSlot.PerformanceBudget] = typeof(IPerformanceBudget),
            [AppPlatformSlot.LayoutCapabilities] = typeof(PlatformLayoutCapabilities),
            [AppPlatformSlot.UiDispatcher] = typeof(IUiDispatcher),
            [AppPlatformSlot.AppResourceProvider] = typeof(IAppResourceProvider),
            [AppPlatformSlot.FilePicker] = typeof(IFilePickerService),
            [AppPlatformSlot.ExternalOpenBridge] = typeof(ExternalOpenBridge),
            [AppPlatformSlot.InferenceAccelerator] = typeof(InferenceAcceleration),
        };

        var crossLayer = new Dictionary<AppPlatformSlot, string>
        {
            [AppPlatformSlot.PresentationDecoder] = "PhotoViewer.Core.Decoding.IPresentationImageDecoder",
            [AppPlatformSlot.PresentationEncodingPolicy] = "PhotoViewer.Core.Decoding.IPresentationEncodingPolicy",
            [AppPlatformSlot.HeifDecoder] = "PhotoViewer.Core.Decoding.IHeifDecoder",
            [AppPlatformSlot.RawDecoder] = "PhotoViewer.Core.Decoding.IRawDecoder",
            [AppPlatformSlot.MemoryBudgetProvider] = "PhotoViewer.Core.Memory.IMemoryBudgetProvider",
            [AppPlatformSlot.SettingsStore] = "PhotoViewer.Core.Settings.ISettingsStore",
            [AppPlatformSlot.ViewStateStore] = "PhotoViewer.Core.Settings.IViewStateStore",
        };

        var assembly = typeof(AppPlatformRegistry).Assembly;
        foreach (var (slot, typeName) in crossLayer)
        {
            if (assembly.GetType(typeName, throwOnError: false) is { } type) contracts[slot] = type;
        }

        return contracts;
    }

    /// <summary>校验实现符合槽契约；没有登记契约的槽不限制。</summary>
    private static void EnsureSlotContract(AppPlatformSlot slot, object implementation)
    {
        if (!SlotContracts.Value.TryGetValue(slot, out var contract)) return;
        if (contract.IsInstanceOfType(implementation)) return;
        throw new InvalidOperationException(
            $"平台注册槽 {slot} 需要 {contract} 类型的实现，收到 {implementation.GetType().FullName}（APP-05）。");
    }

    /// <summary>
    /// 等值判定：同一实例或结构相等的记录都视为同一次注入（重建壳重复登记同值不算替换）。
    /// </summary>
    private static bool IsSameValue(object existing, object implementation)
        => ReferenceEquals(existing, implementation) || existing.Equals(implementation);
}
