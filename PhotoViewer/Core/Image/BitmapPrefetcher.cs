using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 位图后台预取协调器:
/// 1. 当前图前后邻居的代理预取(前 Forward / 后 Backward)
/// 2. 滚动停止后中心附近预取
/// 3. latest-wins:新请求取消旧任务后重新排队,不再整体丢弃
/// 4. 应用活跃闸:宿主上报"应用进入后台"后不再投递也不执行任何后台预取,回前台重新计划邻居
///
/// 每张邻居代理的"准入 + 解码 + 分析栏预热"作为 P2 工作项投递给 <see cref="DecodeScheduler"/>,
/// 并发度与 P0 让位由调度器统一负责(本类构造时把设置端口的 NativePreloadParallelism 同步给调度器)。
/// 预取只解代理:Full 仅在放大超出代理能力或分析栏可见时由展示会话按需解码。
/// 预取邻居后,若分析栏可见,经分析预热端口为该邻居预热分析缓存(读 DB + 派生层现算)。
/// PCA SVD 是切图卡顿的主因 — 邻居预热后切图变成纯 UI 线程 swap。
/// </summary>
public class BitmapPrefetcher : IDisposable
{
    private static readonly ILogger Log = AppLog.For<BitmapPrefetcher>();

    private readonly IPrefetchBrowseSource _browse;
    private readonly IPrefetchSettingsSource _settings;
    private readonly IPrefetchAnalysisPrewarmer _analysisPrewarmer;

    private CancellationTokenSource? _currentAroundCts;
    private CancellationTokenSource? _currentVisibleCenterCts;
    private bool _disposed;
    private int _normalParallelism = 2; // 性能模式推导的后台并发;Warning 起被 Governor 指令覆盖为 1
    private int _normalAlongsideDepth = DefaultAlongsideDepth; // 性能模式推导的沿 P0 并行深度
    // 当前文件介质画像给定的并发/沿 P0 上限（null = 不额外限流，沿用性能模式）；用于目录切换时恢复。
    private int? _profileParallelismLimit;
    private int? _profileAlongsideLimit;

    // ── 存活实例与诊断计数 ──────────────────────────────────────────────────────
    // 应用活跃状态由 Core.Platform.ApplicationActivityGate 统一维护；实例只以弱引用登记，
    // 闸门与代理目标就绪的静态事件由类型级处理器遍历存活实例。实例级订阅（内存压力与设置端口）
    // 在 Dispose 中对称注销，存活实例表随释放同步收缩。
    private static readonly object InstanceGate = new();
    private static readonly List<WeakReference<BitmapPrefetcher>> LiveInstances = new();
    private static bool _proxyTargetReadyHooked;
    private static int _backgroundPauseCount;
    private static int _foregroundResumeCount;
    private static int _foregroundReplanCount;
    private static int _suspendedScheduleCount;

    static BitmapPrefetcher()
    {
        ApplicationActivityGate.Changed += OnApplicationActivityChanged;
    }

    /// <summary>默认沿 P0 并行深度（平衡档口径）。</summary>
    private const int DefaultAlongsideDepth = 2;

    /// <summary>
    /// 单次预取轮次按介质画像收口后的范围与沿 P0 深度。
    /// <see cref="CanPrefetch"/> 为 false 表示该介质不允许任何邻居预取（如协议源仅保留屏幕图）。
    /// </summary>
    internal readonly record struct PrefetchProfilePlan(
        int Forward,
        int Backward,
        int AlongsideDepth,
        int RawAlongsideDepth,
        bool CanPrefetch,
        bool AllowLongRawLookahead);

    /// <summary>
    /// 把性能模式推导的预载份数与沿 P0 深度收口到当前文件的 <see cref="StorageProfile"/>：
    /// 预取半径为 0 时整轮不排，沿 P0 深度为 0 时整轮都不走并行通道。
    /// </summary>
    internal static PrefetchProfilePlan ResolvePrefetchPlan(
        StorageProfile profile,
        int configuredForward,
        int configuredBackward,
        int configuredAlongsideDepth = DefaultAlongsideDepth)
    {
        int radius = profile.MaxPrefetchRadius is { } configuredRadius
            ? Math.Max(0, configuredRadius)
            : int.MaxValue;
        int alongsideLimit = profile.AlongsideP0Depth is { } profileAlongside
            ? Math.Max(0, profileAlongside)
            : int.MaxValue;
        int alongsideDepth = Math.Min(Math.Max(0, configuredAlongsideDepth), alongsideLimit);
        return new PrefetchProfilePlan(
            Math.Min(Math.Max(0, configuredForward), radius),
            Math.Min(Math.Max(0, configuredBackward), radius),
            alongsideDepth,
            Math.Min(RawAlongsideDepth, alongsideDepth),
            radius > 0,
            alongsideDepth >= DefaultAlongsideDepth);
    }

    /// <summary>
    /// 按当前有效缓存可容纳适屏张数自动收口前后预载窗口：
    /// <c>前 + 后 ≤ max(3, 可缓存适屏张数 × 50%)</c>（SETTINGS-06），避免小内存下预载互相淘汰。
    /// 适屏张数未知（null）时原样返回。
    /// </summary>
    internal static (int Forward, int Backward) ClampWindowToCapacity(
        int forward, int backward, long? screenPhotoCapacity)
    {
        forward = Math.Max(0, forward);
        backward = Math.Max(0, backward);
        if (screenPhotoCapacity is not { } capacity) return (forward, backward);

        int total = forward + backward;
        int budget = (int)Math.Min(int.MaxValue, Math.Max(3L, capacity / 2));
        if (total <= budget) return (forward, backward);

        int scaledForward = (int)Math.Ceiling(budget * (double)forward / total);
        scaledForward = Math.Clamp(scaledForward, 0, Math.Min(forward, budget));
        int scaledBackward = Math.Clamp(budget - scaledForward, 0, backward);
        return (scaledForward, scaledBackward);
    }

    /// <summary>
    /// 后台解码并发：内存压力 Warning 起固定 1；否则取性能模式值与介质上限的较小者。
    /// <paramref name="profileLimit"/> 为 null 表示介质不限（沿用性能模式）。
    /// </summary>
    internal static int ResolveBackgroundParallelism(int configured, int? profileLimit, bool pressureWarning)
    {
        if (pressureWarning) return 1;
        return Math.Max(1, Math.Min(Math.Max(1, configured), profileLimit ?? int.MaxValue));
    }

    /// <summary>
    /// 沿 P0 并行通道并发上限：内存压力 Warning 起收敛到至多 1；否则取性能模式深度与介质上限的较小者。
    /// </summary>
    internal static int ResolveAlongsideParallelism(int configuredDepth, int? profileLimit, bool pressureWarning)
    {
        int depth = Math.Max(0, Math.Min(Math.Max(0, configuredDepth), profileLimit ?? int.MaxValue));
        return pressureWarning ? Math.Min(1, depth) : depth;
    }

    /// <summary>
    /// RAW 的并行预取深度：RAW 渲染是 GPU 串行瓶颈——两路并发时其中一路要 2 倍时间、总吞吐不涨
    /// （探针 decodeConcurrency：1 路 712ms；2 路 716ms + 1400ms），因此只保留 +1 一张，
    /// 既不占满「沿 P0 并行」通道，也避免三路 RAW 同时渲染把当前图拖慢。
    /// </summary>
    private const int RawAlongsideDepth = 1;

    /// <summary>
    /// RAW 提前窗口。默认 2 保留既有邻居规则；扩大时仅窗口内最近的一张 RAW 获得沿 P0 并行资格，
    /// 仍受对应方向的预载份数限制。
    /// </summary>
    public static int RawAlongsideLookahead { get; set; } = 2;

    /// <summary>
    /// 应用是否处于活跃状态，统一来自 <see cref="ApplicationActivityGate"/>。
    /// 不活跃时后台预取不投递新工作，已投递/在途的后台工作随代际令牌一并取消。
    /// </summary>
    public static bool IsApplicationActive => ApplicationActivityGate.IsActive;

    /// <summary>
    /// 当前活跃代际的取消令牌。一切后台预取工作（轮次、工作项）都必须链接它：
    /// 应用停止时一次性取消尚未开跑与在途的后台工作；恢复后换新代际，旧令牌保持已取消，迟到的旧轮次不会复活。
    /// 沿 P0 并行的项平常切图不取消，但同样链接它——应用停止仍然取消。
    /// </summary>
    public static CancellationToken ApplicationLifetimeToken => ApplicationActivityGate.Token;

    /// <summary>累计进入后台次数（宿主上报 false 的次数），验收观察用。</summary>
    public static int BackgroundPauseCount => Interlocked.CompareExchange(ref _backgroundPauseCount, 0, 0);

    /// <summary>累计回到前台次数（宿主上报 true 的次数），验收观察用。</summary>
    public static int ForegroundResumeCount => Interlocked.CompareExchange(ref _foregroundResumeCount, 0, 0);

    /// <summary>累计回前台时重新计划的实例次数（每个存活预取器重排一次邻居预取算一次），验收观察用。</summary>
    public static int ForegroundReplanCount => Interlocked.CompareExchange(ref _foregroundReplanCount, 0, 0);

    /// <summary>累计被后台状态拦下的预取投递次数（轮次与工作项各计一次），验收观察"后台确实没排新工作"用。</summary>
    public static int SuspendedScheduleCount => Interlocked.CompareExchange(ref _suspendedScheduleCount, 0, 0);

    /// <summary>
    /// 构造位图预取器,绑定只读浏览/设置端口与分析预热端口。
    /// </summary>
    /// <param name="browse">当前照片、可见列表快照、翻页方向与分析栏可见性来源</param>
    /// <param name="settings">预取窗口、滚动预载与后台并发设置来源</param>
    /// <param name="analysisPrewarmer">分析栏缓存预热端口</param>
    public BitmapPrefetcher(
        IPrefetchBrowseSource browse,
        IPrefetchSettingsSource settings,
        IPrefetchAnalysisPrewarmer analysisPrewarmer)
    {
        _browse = browse;
        _settings = settings;
        _analysisPrewarmer = analysisPrewarmer;

        // 应用活跃闸只按弱引用登记:回前台时按存活实例重新计划,不给实例增加静态订阅。
        // 代理目标首次就绪同理:静态回调只遍历弱引用存活实例,补排一次邻居预取。
        lock (InstanceGate)
        {
            LiveInstances.Add(new WeakReference<BitmapPrefetcher>(this));
            if (!_proxyTargetReadyHooked)
            {
                _proxyTargetReadyHooked = true;
                BitmapLoader.ProxyTargetReady += OnProxyTargetReady;
            }
        }

        // 调度器静态化后拿不到设置实例,这里一次性挂钩同步后台并发与沿 P0 通道上限
        _normalParallelism = Math.Max(1, _settings.BackgroundParallelism);
        _normalAlongsideDepth = Math.Max(0, _settings.AlongsideP0Depth);
        SyncSchedulerConcurrency();
        _settings.PerformanceSettingsChanged += OnPerformanceSettingsChanged;

        // 压力响应:Caution 收窄预取窗口;Warning/Critical 取消在途轮次;Normal 且过恢复观察期后恢复
        MemoryGovernor.LevelChanged += OnMemoryPressureChanged;
    }

    /// <summary>
    /// 注销实例级订阅、移出存活实例表并取消在途轮次；可由宿主在关闭序列中安全重复调用。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _settings.PerformanceSettingsChanged -= OnPerformanceSettingsChanged;
        MemoryGovernor.LevelChanged -= OnMemoryPressureChanged;

        lock (InstanceGate)
        {
            for (int i = LiveInstances.Count - 1; i >= 0; i--)
            {
                if (!LiveInstances[i].TryGetTarget(out var target)) LiveInstances.RemoveAt(i);
                else if (ReferenceEquals(target, this)) LiveInstances.RemoveAt(i);
            }

            // 最后一个实例释放后同步摘除类型级代理就绪回调，避免静态事件长期指向已空集合。
            if (LiveInstances.Count == 0 && _proxyTargetReadyHooked)
            {
                BitmapLoader.ProxyTargetReady -= OnProxyTargetReady;
                _proxyTargetReadyHooked = false;
            }
        }

        CancelAndDispose(ref _currentAroundCts);
        CancelAndDispose(ref _currentVisibleCenterCts);
        GC.SuppressFinalize(this);
    }

    private static void CancelAndDispose(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }

    /// <summary>性能模式变化：同步后台并发与沿 P0 并行上限，压力下由内存治理收口。</summary>
    private void OnPerformanceSettingsChanged()
    {
        if (_disposed) return;
        _normalParallelism = Math.Max(1, _settings.BackgroundParallelism);
        _normalAlongsideDepth = Math.Max(0, _settings.AlongsideP0Depth);
        SyncSchedulerConcurrency();
    }

    private void SyncSchedulerConcurrency()
    {
        bool pressureWarning = MemoryGovernor.CurrentLevel >= PressureLevel.Warning;
        DecodeScheduler.MaxBackgroundParallelism = ResolveBackgroundParallelism(
            _normalParallelism, _profileParallelismLimit, pressureWarning);
        DecodeScheduler.MaxAlongsideParallelism = ResolveAlongsideParallelism(
            _normalAlongsideDepth, _profileAlongsideLimit, pressureWarning);
    }

    /// <summary>
    /// 应用活跃闸变化：进后台只记暂停计数（不借用内存压力通道）；回前台按存活实例重新计划邻居预取。
    /// 预取工作本身的取消由统一闸的代际令牌完成。
    /// </summary>
    private static void OnApplicationActivityChanged(bool active)
    {
        if (!active)
        {
            Interlocked.Increment(ref _backgroundPauseCount);
            return;
        }

        Interlocked.Increment(ref _foregroundResumeCount);
        BitmapPrefetcher[] replan;
        lock (InstanceGate) replan = CollectLiveInstancesLocked();
        Interlocked.Add(ref _foregroundReplanCount, replan.Length);

        foreach (var instance in replan)
        {
            try
            {
                instance.ReplanForForeground();
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[BitmapPrefetcher] resume replan failed");
            }
        }
    }

    /// <summary>取存活实例并顺手剔除已被回收的弱引用（不持强引用，退出/配置重建不留残留订阅）。</summary>
    /// <returns>当前存活的预取器快照。</returns>
    private static BitmapPrefetcher[] CollectLiveInstancesLocked()
    {
        var live = new List<BitmapPrefetcher>(LiveInstances.Count);
        for (int i = LiveInstances.Count - 1; i >= 0; i--)
        {
            if (LiveInstances[i].TryGetTarget(out var instance)) live.Add(instance);
            else LiveInstances.RemoveAt(i);
        }

        return live.ToArray();
    }

    /// <summary>代理目标首次可用：视口上报前预取一直跳过，这里为存活实例补排一轮邻居预取。</summary>
    private static void OnProxyTargetReady()
    {
        BitmapPrefetcher[] live;
        lock (InstanceGate) live = CollectLiveInstancesLocked();
        foreach (var instance in live)
        {
            try
            {
                instance.PrefetchAroundCurrent();
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[BitmapPrefetcher] proxy-ready replan failed");
            }
        }
    }

    /// <summary>
    /// 后台预取准入：应用不活跃时拦下投递并记账。后台状态只走这一处判断，不复用压力状态机
    /// （否则每次进后台都会裁缓存并让回前台多等恢复观察期）。
    /// </summary>
    /// <returns>允许投递返回 true。</returns>
    private static bool CanScheduleBackgroundWork()
    {
        if (ApplicationActivityGate.IsActive) return true;
        Interlocked.Increment(ref _suspendedScheduleCount);
        return false;
    }

    /// <summary>
    /// 回前台重排：被取消的轮次不会自愈，这里重新计划邻居预取
    /// （内部投递线程池，不在调用线程上解码或等待）。
    /// </summary>
    private void ReplanForForeground() => PrefetchAroundCurrent();

    /// <summary>压力级别变化响应:Caution 只收窄预取窗口;Warning/Critical 取消在途轮次并降并发;回 Normal 过观察期后恢复。</summary>
    private void OnMemoryPressureChanged(PressureLevel level)
    {
        if (_disposed) return;
        // Caution 不取消、不停止预载:规划时把窗口收窄到 ±3 核心窗口即可。
        if (level >= PressureLevel.Warning)
        {
            _currentAroundCts?.Cancel();
            _currentVisibleCenterCts?.Cancel();
        }

        SyncSchedulerConcurrency();

        // 只有从高压恢复才需要重排(短暂 Caution 退回 Normal 未取消过在途轮次)。
        if (level == PressureLevel.Normal && MemoryGovernor.InRecoveryHold)
        {
            _ = Task.Run(async () =>
            {
                // 略过观察期右边界,避免与状态机时间戳的毫秒级抖动撞在边界上误判仍在观察期。
                await Task.Delay(MemoryGovernor.RecoveryHold + TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                if (_disposed) return;
                if (MemoryGovernor.CurrentLevel == PressureLevel.Normal && !MemoryGovernor.InRecoveryHold)
                    PrefetchAroundCurrent();
            });
        }
    }

    /// <summary>
    /// 把当前文件的后台解码与沿 P0 上限同步给调度器。介质不限（均为 null）
    /// 且此前也没有被介质收口时不动全局值，保持设置/验收注入的现场；
    /// 从受限介质切回本地时恢复性能模式推导值，避免 USB/SMB 的收口滞留到下一个目录。
    /// </summary>
    private void ApplyProfileParallelism(StorageProfile profile)
    {
        int? bgLimit = profile.DecodeParallelism;
        int? alongsideLimit = profile.AlongsideP0Depth;
        if (bgLimit is null && _profileParallelismLimit is null
            && alongsideLimit is null && _profileAlongsideLimit is null)
        {
            return;
        }
        _profileParallelismLimit = bgLimit;
        _profileAlongsideLimit = alongsideLimit;
        SyncSchedulerConcurrency();
    }

    /// <summary>
    /// 当前图片变化后调用:取消旧任务,按浏览窗口顺序预取前后邻居的代理(翻页方向优先)。
    /// 视口未上报有效代理目标时暂缓预取,由 <see cref="BitmapLoader.ProxyTargetReady"/> 补排。
    /// 应用不活跃时不排新一轮,由回前台的重排负责。
    /// </summary>
    public void PrefetchAroundCurrent()
    {
        if (_disposed) return;
        _currentAroundCts?.Cancel();
        _currentAroundCts = new CancellationTokenSource();
        var ct = _currentAroundCts.Token;
        // 画像限制先于视口就绪生效：协议/网络源的后台解码并发不必等第一轮预取才收口。
        if (_browse.CurrentFile is { } active)
        {
            ApplyProfileParallelism(active.File.Profile);
        }
        else if (_profileParallelismLimit is not null || _profileAlongsideLimit is not null)
        {
            _profileParallelismLimit = null;
            _profileAlongsideLimit = null;
            SyncSchedulerConcurrency();
        }
        if (!CanScheduleBackgroundWork()) return;
        var appToken = ApplicationLifetimeToken;

        // 主图 P0 由同帧 CurrentFile 订阅者（主窗口 SetFile）同步启动；预取必须排在本轮同步订阅
        // 全部跑完之后，否则沿 P0 并行项会反超 P0 抢占解码器。
        UiDispatcher.Post(() =>
        {
            try
            {
                if (ct.IsCancellationRequested || !IsApplicationActive) return;
                // Warning 起与恢复观察期不排新一轮;Caution 仍预载,只收窄窗口。
                if (MemoryGovernor.CurrentLevel >= PressureLevel.Warning || MemoryGovernor.InRecoveryHold) return;
                var fitBox = BitmapLoader.ProxyFitTarget;
                if (!fitBox.IsValid) return;
                if (_browse.CurrentFile is not { } current) return;
                var files = _browse.GetVisibleFiles();
                int idx = IndexOf(files, current);
                if (idx < 0) return;

                var profile = current.File.Profile;
                ApplyProfileParallelism(profile);
                var profilePlan = ResolvePrefetchPlan(
                    profile,
                    _settings.PreloadForwardCount,
                    _settings.PreloadBackwardCount,
                    _settings.AlongsideP0Depth);
                long? screenCapacity = DeviceCacheCapability.PhotoCount(
                    BitmapLoader.EffectiveCacheCapacityBytes,
                    DeviceCacheCapability.ScreenPhotoPixels(fitBox),
                    BitmapLoader.ProxyBytesPerPixel);
                var (forward, backward) = ClampWindowToCapacity(
                    profilePlan.Forward, profilePlan.Backward, screenCapacity);
                // Caution 温和收窄到 ±3 核心窗口:不停止预载,只缩小本轮范围。
                if (MemoryGovernor.CurrentLevel == PressureLevel.Caution)
                {
                    forward = Math.Min(forward, 3);
                    backward = Math.Min(backward, 3);
                }
                int direction = _browse.FlipDirection >= 0 ? 1 : -1;

                // 先固定核心顺序：方向 +1、+2 → 反方向 −1 → 方向 +3 → 反方向 −2、−3；
                // 其余邻居按"方向 d 计 d、反方向 d 计 2d"加权铺满。
                var ordered = new List<int>();
                var seen = new HashSet<int>();
                void Add(int offset)
                {
                    if (offset == 0) return;
                    if (offset > 0 && offset > forward) return;
                    if (offset < 0 && -offset > backward) return;
                    int index = idx + offset;
                    if (index < 0 || index >= files.Count) return;
                    if (seen.Add(index)) ordered.Add(index);
                }

                Add(direction);
                Add(2 * direction);
                Add(-direction);
                Add(3 * direction);
                Add(-2 * direction);
                Add(-3 * direction);

                var rest = new List<(int index, int cost)>();
                for (int i = 1; i <= forward; i++)
                {
                    int p = idx + i;
                    if (p < files.Count) rest.Add((p, direction > 0 ? i : 2 * i));
                }
                for (int i = 1; i <= backward; i++)
                {
                    int p = idx - i;
                    if (p >= 0) rest.Add((p, direction > 0 ? 2 * i : i));
                }
                foreach (var (index, _) in rest.OrderBy(t => t.cost).ThenBy(t => t.index))
                    if (seen.Add(index)) ordered.Add(index);

                // 本轮目标集合：清掉已滑出窗口的旧预取排队项（已开跑项不在队列中，不受影响）。
                // 缩略图排队项以 "#thumb" 结尾，同属 P2 但归缩略图通道自己管理，不参与预取剪枝。
                var targets = new HashSet<string>(StringComparer.Ordinal);
                foreach (var index in ordered) targets.Add(files[index].File.StorageId.Value);
                DecodeScheduler.PruneQueued(
                    key => !key.EndsWith("#thumb", StringComparison.OrdinalIgnoreCase) && !targets.Contains(key),
                    DecodePriority.P2_Prefetch);

                // 方向上的 +1/+2 邻居以"可沿 P0 并行"提交:连翻时 P0 几乎一直在途,普通预取永远排不上。
                // 两张起:预取的解码与当前图 P0 同时开始、耗时相当,一张只有"零提前量"(翻到它时才刚解完);
                // 两张才能让流水线真正跑在前面(翻第 N 张时第 N+1、N+2 张已在解)。
                // RAW 例外:Core Image 的 RAW 渲染是 GPU 串行瓶颈,两三路并行时每路反而慢到 2.5 倍,
                // 只保留一张(与 P0 并发两路)才划算。
                int aheadIndex = idx + direction;
                bool aheadExists = aheadIndex >= 0 && aheadIndex < files.Count;
                bool longRawLookahead = profilePlan.AllowLongRawLookahead && RawAlongsideLookahead > profilePlan.AlongsideDepth;
                int rawAhead = longRawLookahead
                    ? SelectRawAlongsideIndex(files, idx, direction, forward, backward, RawAlongsideLookahead)
                    : -1;
                int aheadDepth = aheadExists && RawLoader.IsRawFile(files[aheadIndex].File)
                    ? profilePlan.RawAlongsideDepth
                    : profilePlan.AlongsideDepth;
                bool IsAhead(int index)
                {
                    if (index == rawAhead) return true;
                    int offset = (index - idx) * direction;
                    if (offset < 1 || offset > (longRawLookahead ? profilePlan.AlongsideDepth : aheadDepth)) return false;
                    // 扩展口径下 +1/+2 只给非 RAW：RAW 的名额由上面唯一一张占用。
                    return !longRawLookahead || !RawLoader.IsRawFile(files[index].File);
                }

                var items = ordered
                    .Select(index => (file: files[index], alongP0: aheadExists && IsAhead(index)))
                    .ToList();
                RunQueued(items, ct, appToken);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[BitmapPrefetcher] plan failed");
            }
        });
    }

    /// <summary>
    /// 沿实际翻页方向、在已配置的前/后预载份数内找距离最近的 RAW（距离上限 <paramref name="window"/>）。
    /// 只返回一张：它获得「沿 P0 并行」资格，其余 RAW 仍按普通后台预取排。
    /// </summary>
    /// <param name="files">当前筛选后的文件列表。</param>
    /// <param name="currentIndex">当前图下标。</param>
    /// <param name="direction">翻页方向（正=向后翻，负=向前翻）。</param>
    /// <param name="forwardCount">配置的向后预载份数。</param>
    /// <param name="backwardCount">配置的向前预载份数。</param>
    /// <param name="window">RAW 提前窗口（距离上限，含）。</param>
    /// <returns>选中的 RAW 下标；窗口内没有 RAW 返回 -1。</returns>
    public static int SelectRawAlongsideIndex(IReadOnlyList<ImageFile> files, int currentIndex, int direction,
        int forwardCount, int backwardCount, int window)
    {
        if (files is null || currentIndex < 0 || currentIndex >= files.Count || direction == 0) return -1;
        int side = direction > 0 ? forwardCount : backwardCount;
        int bound = direction > 0 ? files.Count - 1 - currentIndex : currentIndex;
        int limit = Math.Min(Math.Min(window, Math.Max(0, side)), bound);
        for (int distance = 1; distance <= limit; distance++)
        {
            int index = currentIndex + Math.Sign(direction) * distance;
            if (RawLoader.IsRawFile(files[index].File)) return index;
        }

        return -1;
    }

    /// <summary>列表中的照片位置；列表为筛选排序快照，身份按引用比较。</summary>
    private static int IndexOf(IReadOnlyList<ImageFile> files, ImageFile file)
    {
        for (int i = 0; i < files.Count; i++)
            if (ReferenceEquals(files[i], file)) return i;
        return -1;
    }

    /// <summary>
    /// 滚动停止后调用:防抖后预取可见区域中心附近图片的代理。份数为 0、应用不活跃或视口未就绪时不排新一轮。
    /// </summary>
    public void PrefetchVisibleCenter(int firstIndex, int lastIndex)
    {
        if (_disposed) return;
        _currentVisibleCenterCts?.Cancel();
        // 份数为 0 即关闭列表滚动预载：不建延迟任务，滚动停止后也不解任何图。
        if (_settings.VisibleCenterPreloadCount <= 0) return;
        _currentVisibleCenterCts = new CancellationTokenSource();
        var ct = _currentVisibleCenterCts.Token;
        if (!CanScheduleBackgroundWork()) return;
        var appToken = ApplicationLifetimeToken;

        Task.Run(async () =>
        {
            try
            {
                // 滚动防抖:下一次滚动立即取消本次等待，只在停留超过门槛后才真正排预取。
                await Task.Delay(Math.Clamp(_settings.VisibleCenterDelayMs, 0, 2000), ct).ConfigureAwait(false);
                if (!IsApplicationActive) return;
                if (MemoryGovernor.CurrentLevel >= PressureLevel.Warning || MemoryGovernor.InRecoveryHold) return;
                var fitBox = BitmapLoader.ProxyFitTarget;
                if (!fitBox.IsValid) return;
                var files = _browse.GetVisibleFiles();
                if (files.Count == 0) return;
                firstIndex = Math.Max(0, Math.Min(firstIndex, files.Count - 1));
                lastIndex = Math.Max(0, Math.Min(lastIndex, files.Count - 1));
                if (lastIndex < firstIndex) return;

                int center = (firstIndex + lastIndex) / 2;
                int need = _settings.VisibleCenterPreloadCount;
                if (need <= 0) return;
                if (_browse.CurrentFile is { } current)
                {
                    ApplyProfileParallelism(current.File.Profile);
                    if (current.File.Profile.MaxPrefetchRadius is { } radius)
                    {
                        if (radius <= 0) return;
                        need = Math.Min(need, radius);
                    }
                }

                var selected = Enumerable.Range(firstIndex, lastIndex - firstIndex + 1)
                    .Select(i => (idx: i, dist: Math.Abs(i - center)))
                    .OrderBy(t => t.dist)
                    .ThenBy(t => t.idx)
                    .Take(need)
                    .Select(t => t.idx)
                    .ToList();

                var items = selected.Select(i => (file: files[i], alongP0: false)).ToList();
                RunQueued(items, ct, appToken);
            }
            catch (OperationCanceledException) { /* 下一次滚动已取代本轮 */ }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[BitmapPrefetcher] visible-center prefetch failed");
            }
        }, ct);
    }

    /// <summary>
    /// 实际预取执行:每张邻居一个 P2 工作项投递给调度器,并发度由调度器统一限制。
    /// latest-wins:新请求取消旧 CTS,旧轮次工作项执行时因 ct 已取消而空跑退出。
    /// 只解代理档,已存在可复用代理时跳过;alongP0=true 的项(翻页方向上的下一张)允许在 P0 在途时执行,
    /// 它平常切图不取消(跑完为止),但同样链接 <paramref name="appToken"/>——应用停止时取消。
    /// </summary>
    /// <param name="items">本轮目标文件与是否允许沿 P0 并行。</param>
    /// <param name="ct">本轮令牌(切图或后台状态变化即取消普通项)。</param>
    /// <param name="appToken">应用活跃代际令牌。</param>
    private void RunQueued(IReadOnlyList<(ImageFile file, bool alongP0)> items,
        CancellationToken ct, CancellationToken appToken)
    {
        foreach (var (file, alongP0) in items)
        {
            if (ct.IsCancellationRequested) break;
            if (!CanScheduleBackgroundWork()) break;
            var target = file;
            var alongside = alongP0;
            DecodeScheduler.Submit(target.File.StorageId.Value, DecodePriority.P2_Prefetch, async token =>
            {
                // 压力闸:Warning 起与恢复观察期暂停预取;Caution 只收窄窗口,不禁用。
                if (MemoryGovernor.CurrentLevel >= PressureLevel.Warning || MemoryGovernor.InRecoveryHold) return;
                // 活跃闸:暂停时已入队但还没开跑的项到这里空跑退出,不再起任何后台解码
                var folderToken = target.FolderAccessToken;
                if (!IsApplicationActive || folderToken.IsCancellationRequested) return;
                var fitBox = BitmapLoader.ProxyFitTarget;
                if (!fitBox.IsValid) return;
                var hint = DecodeSizeHint.ProxyFit(fitBox);

                // 沿 P0 并行的项一旦开跑就让它跑完：它正是即将上屏的那一张，轮次切换只阻止尚未开始的工作。
                // 否则下一张的预取每次都在"快好了"时被丢弃（取消点只在解码/绘制之后），P0 再从零解一遍。
                // 应用停止令牌对两类项都链接：后台状态不保留任何在途后台工作。
                using var linkedCts = alongside
                    ? CancellationTokenSource.CreateLinkedTokenSource(token, appToken, folderToken)
                    : CancellationTokenSource.CreateLinkedTokenSource(token, ct, appToken, folderToken);
                var lct = linkedCts.Token;
                if (lct.IsCancellationRequested) return;

                try
                {
                    var path = target.File.StorageId.Value;
                    // 无副作用命中查询:不刷 LRU、不取租约,已有可复用代理就直接跳过。
                    if (!BitmapLoader.HasReusableProxy(path, hint))
                    {
                        // 代理档预取(内部走 P2 准入,被拒即跳过)
                        var image = await BitmapLoader.GetBitmapAsync(
                            target.File, hint, DecodePriority.P2_Prefetch, lct).ConfigureAwait(false);
                        image?.Release();
                    }

                    await PrewarmAnalysisAsync(target, lct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { /* 取消正常 */ }
                catch (Exception ex)
                {
                    Log.LogWarning(ex, "[BitmapPrefetcher] preload failed for {TargetName}", target.Name);
                }
            }, runAlongsideP0: alongside);
        }
    }

    /// <summary>
    /// 为单张邻居预热分析栏缓存:仅在分析栏可见时执行(避免无谓的 PCA SVD)。
    /// 计算指纹 → 命中即返回 → miss 则读库 + 派生层现算 + 落 cache。任一阶段失败静默跳过。
    /// </summary>
    private Task PrewarmAnalysisAsync(ImageFile file, CancellationToken ct)
    {
        if (!_browse.IsAnalysisViewVisible) return Task.CompletedTask;
        if (ct.IsCancellationRequested) return Task.CompletedTask;
        return _analysisPrewarmer.PrewarmAsync(file, ct);
    }
}
