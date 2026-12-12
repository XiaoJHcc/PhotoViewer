using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Memory;

/// <summary>
/// 统一内存管家(静态门面 + 平台注入预算源)。
/// 职责:client 登记、压力状态机(周期探测 + OS 事件双源 + 迟滞)、解码准入口、压力事件快照日志。
///
/// 准入口优先级语义(2026-10-12 审查裁定):
/// - P0(当前图)豁免准入,永远放行,但仍记账保持可见;
/// - P1/P2/P3 预算不足时直接拒绝(不排队,防后台解码饿死/堵死 P0);
/// - Warning 起拒绝 P2/P3,Critical 拒绝一切非 P0;批量索引走 P3,被拒绝即自然暂停。
/// - 显式分析批次(<see cref="BatchAnalysisContext.IsActive"/>)的非 P0 请求改按实测预算/可用量/在途做 CAS 检查,
///   不按 Caution/Warning 拒绝(Critical 仍拒);被拒原因记在分析作用域上,由取图入口转成
///   <see cref="MemoryAdmissionException"/>。背压(等在途 work set 释放)只在取图入口做,本方法从不等待。
/// </summary>
public static class MemoryGovernor
{
    private static readonly ILogger Log = AppLog.For(typeof(MemoryGovernor));

    // ---- 进入阈值(可用内存占预算百分比);退出阈值 = 进入 + 迟滞带宽 ----
    /// <summary>Caution 进入阈值(%)。高级调节项,后续进设置页。</summary>
    public static double CautionEnterPercent { get; set; } = 20;
    /// <summary>Warning 进入阈值(%)。</summary>
    public static double WarningEnterPercent { get; set; } = 12;
    /// <summary>Critical 进入阈值(%)。</summary>
    public static double CriticalEnterPercent { get; set; } = 6;
    private const double HysteresisPercent = 5;

    /// <summary>从 Warning/Critical 恢复回 Normal 后的短暂观察期(期间预取保持暂停,打破告警→回填循环)。</summary>
    public static TimeSpan RecoveryHold { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>周期探测间隔(默认 2s)。</summary>
    public static TimeSpan ProbeInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>非 P0 准入的记账提交重试上限:并发争抢预留额度时防止无限自旋(拒绝语义本就允许放弃)。</summary>
    private const int MaxAdmissionAttempts = 16;

    private static readonly object _gate = new();
    private static readonly List<IMemoryClient> _clients = new();
    private static IMemoryBudgetProvider? _provider;
    private static IMemoryBudgetProvider? _budgetProvider;
    private static Timer? _timer;
    private static PressureLevel _level = PressureLevel.Normal;
    private static DateTimeOffset _returnedToNormalAt = DateTimeOffset.MinValue;
    // 本轮高压是否真的到过 Warning/Critical;只有从高压恢复才进入观察期,短暂 Caution 不触发。
    private static bool _wasHighPressure;
    private static long _reservedBytes;
    private static RollingLogFile? _eventSink;
    private static long _lastRefusalLogTicks;

    /// <summary>当前压力级别。</summary>
    public static PressureLevel CurrentLevel
    {
        get { lock (_gate) return _level; }
    }

    /// <summary>压力级别变化事件。回调在线程池线程,订阅方自行封送 UI。</summary>
    public static event Action<PressureLevel>? LevelChanged;

    /// <summary>Normal 恢复后的渐进观察期是否仍在持续。</summary>
    public static bool InRecoveryHold
    {
        get
        {
            lock (_gate)
                return _level == PressureLevel.Normal
                    && _returnedToNormalAt != DateTimeOffset.MinValue
                    && DateTimeOffset.UtcNow - _returnedToNormalAt < RecoveryHold;
        }
    }

    /// <summary>在途解码预留总额(字节)。</summary>
    public static long ReservedBytes => Interlocked.Read(ref _reservedBytes);

    /// <summary>最近一次被接受的预算源；停止后仍保留，供同实例重建与装配快照读取。</summary>
    internal static IMemoryBudgetProvider? BudgetProviderOrNull
    {
        get { lock (_gate) return _budgetProvider; }
    }

    /// <summary>当前预算(字节);未注入预算源时为 0。</summary>
    public static long BudgetBytes
    {
        get
        {
            IMemoryBudgetProvider? provider;
            lock (_gate) provider = _provider;
            try { return provider?.GetBudgetBytes() ?? 0; }
            catch { return 0; }
        }
    }

    /// <summary>当前进程驻留(字节,预算源同口径);口径不适用或未注入时为 0(未知)。</summary>
    public static long FootprintBytes
    {
        get
        {
            IMemoryBudgetProvider? provider;
            lock (_gate) provider = _provider;
            try { return provider?.GetFootprintBytes() ?? 0; }
            catch { return 0; }
        }
    }

    /// <summary>
    /// 系统物理内存读数(总量 / 当前可用),供设备能力提示展示。
    /// 未注入预算源或平台读数失败时返回 <see cref="SystemMemoryInfo.Unknown"/>,不回退为伪造数值。
    /// </summary>
    public static SystemMemoryInfo GetSystemMemoryInfo()
    {
        IMemoryBudgetProvider? provider;
        lock (_gate) provider = _provider;
        try { return provider?.GetSystemMemoryInfo() ?? SystemMemoryInfo.Unknown; }
        catch { return SystemMemoryInfo.Unknown; }
    }

    /// <summary>每轮压力探测结束(含 Initialize 的首轮)后触发,供缓存按最新 footprint 重算容量。回调在线程池线程。</summary>
    public static event Action? Probed;

    /// <summary>
    /// 注入平台预算源并启动周期探测(2s,带水位迟滞防抖)。重复调用以最后一次为准。
    /// 同一实例的重复注入是幂等的重建：停止后重开的宿主用同一预算源恢复探针与事件流，不视为替换。
    /// </summary>
    public static void Initialize(IMemoryBudgetProvider provider, string? logPath = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var eventsPath = logPath ?? AppDataRoot.MemoryEventsPath;
        // 路径在登记前规范化：裸文件名或缺目录时回落到数据根 logs/，避免登记成功后才抛参数异常。
        var directory = Path.GetDirectoryName(eventsPath);
        if (string.IsNullOrWhiteSpace(directory)) directory = AppDataRoot.LogsDirectory;
        var fileName = Path.GetFileName(eventsPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "memory-events.jsonl";
        // MEM-06 事件流按 ARCH-07 统一滚动：单文件 4 MB、保留 3 份；超限整条丢弃，绝不写出半条 JSON。
        var sink = new RollingLogFile(
            directory, fileName, RollingLogFile.DefaultMaxFileBytes, RollingLogFile.DefaultRetainedFiles,
            dropOversizedRecords: true);

        bool replaceProvider;
        try
        {
            // 先过冻结闸再启动：冻结拒绝时预算源、探测计时器与事件流都保持原状；路径问题已在登记前排除。
            replaceProvider = PlatformFreezeGate.GuardReplace("MemoryBudgetProvider", _budgetProvider, provider);
        }
        catch
        {
            sink.Dispose();
            throw;
        }

        lock (_gate)
        {
            if (replaceProvider) _budgetProvider = provider;
            _provider = provider;
            _eventSink?.Dispose();
            _eventSink = sink;
            _timer?.Dispose();
            _timer = new Timer(_ => SafeEvaluate(), null, ProbeInterval, ProbeInterval);
        }
        EvaluateNow();
        // 启动即落一条上限快照:真机据此确认预算是否真按实测(而非回退值)生效。
        WriteSnapshot("init", "startup");
    }

    /// <summary>
    /// 退出时停止周期探测并清空活动预算源与日志路径，使后续 <see cref="Initialize"/> 可重新注入。
    /// 最近一次被接受的预算源保留，供同实例重建判定与装配快照读取；
    /// 静态客户端登记保留（静态缓存跨测试/进程阶段仍注册），不清 <see cref="LevelChanged"/> /
    /// <see cref="Probed"/> 等全局事件，避免其它静态类型失效。
    /// </summary>
    public static void Shutdown()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _provider = null;
            _eventSink?.Dispose();
            _eventSink = null;
        }
    }    /// <summary>登记内存客户端。重复登记同一实例无效。</summary>
    public static void Register(IMemoryClient client)
    {
        lock (_gate)
        {
            if (!_clients.Contains(client)) _clients.Add(client);
        }
    }

    /// <summary>注销内存客户端。</summary>
    public static void Unregister(IMemoryClient client)
    {
        lock (_gate) _clients.Remove(client);
    }

    /// <summary>
    /// 解码准入申请。获批返回 <see cref="AdmissionPermit"/>(解码完成后应 <see cref="AdmissionPermit.SetActual"/>
    /// 按实际字节复核,using 结束归还);拒绝返回 false(调用方跳过或降级,不得排队等待)。
    /// </summary>
    /// <param name="bytes">预估解码字节数。</param>
    /// <param name="priority">解码优先级。</param>
    /// <param name="permit">获批时的许可凭证。</param>
    public static bool TryAcquire(long bytes, DecodePriority priority, out AdmissionPermit? permit)
    {
        permit = null;
        if (bytes <= 0) bytes = 1;

        // 未初始化(工具/测试进程):全部放行,不记账
        IMemoryBudgetProvider? provider;
        lock (_gate) provider = _provider;
        if (provider == null)
        {
            permit = new AdmissionPermit(0);
            return true;
        }

        if (priority == DecodePriority.P0_Current)
        {
            // P0 豁免准入:永远放行,但记账(在途内存统一可见)
            Interlocked.Add(ref _reservedBytes, bytes);
            permit = new AdmissionPermit(bytes);
            return true;
        }

        // 显式分析意图:不按 Caution/Warning 拒绝,改按实际预算/可用量/在途做 CAS 检查
        // (只保留 Critical 安全拒绝)。不排队、不等待——需要背压的一侧在取图入口,不在本方法。
        if (BatchAnalysisContext.IsActive)
            return TryAcquireForAnalysis(bytes, priority, provider, out permit);

        // 检查与记账必须一次原子提交:若各自读到同一个 reserved 再分别累加,
        // 多个并发申请会同时通过"reserved + bytes <= cap",实际预留越过级别上限。
        var level = PressureLevel.Normal;
        long budget = 0;
        long available = 0;
        string reason = "cap-reject";

        for (int attempt = 0; attempt < MaxAdmissionAttempts; attempt++)
        {
            // 每轮重读级别/预算/可用:上一轮 CAS 失败期间它们可能已被别的准入或探测改变
            level = CurrentLevel;
            budget = provider.GetBudgetBytes();
            available = provider.GetAvailableBytes();

            // 级别拒绝:Warning 起 P2/P3 一律拒绝;Critical 拒绝一切非 P0
            if (level == PressureLevel.Critical ||
                (level >= PressureLevel.Warning && priority >= DecodePriority.P2_Prefetch))
            {
                reason = "level-reject";
                break;
            }

            long cap = (long)(budget * AdmissionCapRatio(level));
            long reserved = Interlocked.Read(ref _reservedBytes);

            // 双重闸门:总额不超预留上限;单次不超当前可用的一半(避免单张解码吃掉大半余量)
            if (reserved + bytes > cap) break;
            if (available != long.MaxValue && bytes > available / 2) break;

            if (Interlocked.CompareExchange(ref _reservedBytes, reserved + bytes, reserved) != reserved)
                continue;

            permit = new AdmissionPermit(bytes);
            return true;
        }

        RefusalLog(bytes, priority, level, available, budget, reason);
        return false;
    }

    /// <summary>级别对应的在途预留上限比例:Normal 50%、Caution 35%、Warning 20%、Critical 10%。</summary>
    private static double AdmissionCapRatio(PressureLevel level) => level switch
    {
        PressureLevel.Normal => 0.50,
        PressureLevel.Caution => 0.35,
        PressureLevel.Warning => 0.20,
        _ => 0.10,
    };

    // ---- 分析批次准入(显式分析意图) ----

    /// <summary>分析批次的在途预留上限比例:固定按 Normal 的 50%,不随 Caution/Warning 收紧。</summary>
    private const double AnalysisCapRatio = 0.50;

    /// <summary>分析批次还要求"总在途 + 本次"不超过当前可用量的一半(安全余量)。</summary>
    private const double AnalysisAvailableShare = 0.50;

    private const string AnalysisCapReason = "分析内存额度已满";
    private const string AnalysisAvailableReason = "系统可用内存不足";
    private const string AnalysisCriticalReason = "可用内存严重不足";

    /// <summary>
    /// 分析口准入口:按实测预算/可用量/在途做原子检查,不按 Caution/Warning 拒绝,只保留 Critical 安全拒绝。
    /// 被拒时把短原因记到当前操作作用域,由取图入口在退出作用域前抛 <see cref="MemoryAdmissionException"/>。
    /// </summary>
    private static bool TryAcquireForAnalysis(
        long bytes, DecodePriority priority, IMemoryBudgetProvider provider, out AdmissionPermit? permit)
    {
        permit = null;
        var level = PressureLevel.Normal;
        long budget = 0;
        long available = 0;
        string reason = AnalysisCapReason;

        for (int attempt = 0; attempt < MaxAdmissionAttempts; attempt++)
        {
            level = CurrentLevel;
            if (level == PressureLevel.Critical)
            {
                reason = AnalysisCriticalReason;
                break;
            }

            budget = provider.GetBudgetBytes();
            available = provider.GetAvailableBytes();
            long reserved = Interlocked.Read(ref _reservedBytes);
            if (!FitsAnalysisCeiling(reserved, bytes, budget, available, out reason)) break;

            if (Interlocked.CompareExchange(ref _reservedBytes, reserved + bytes, reserved) != reserved)
                continue;

            permit = new AdmissionPermit(bytes);
            return true;
        }

        BatchAnalysisContext.RecordAdmissionRefusal(bytes, reason);
        RefusalLog(bytes, priority, level, available, budget, "analysis-reject");
        return false;
    }

    /// <summary>
    /// 分析工作集按实际尺寸扩充预留(实际源尺寸大于估算时用,不做事后仅记账)。
    /// 允许量与单次准入同口径;失败时同样记拒绝原因。
    /// </summary>
    /// <param name="permit">既有许可。</param>
    /// <param name="extraBytes">需要增加的字节数。</param>
    internal static bool TryGrowAnalysisPermit(AdmissionPermit permit, long extraBytes)
    {
        ArgumentNullException.ThrowIfNull(permit);
        if (extraBytes <= 0) return true;

        IMemoryBudgetProvider? provider;
        lock (_gate) provider = _provider;
        if (provider == null)
        {
            AdjustReserved(extraBytes);
            permit.Grow(extraBytes);
            return true;
        }

        var level = PressureLevel.Normal;
        long budget = 0;
        long available = 0;
        string reason = AnalysisCapReason;

        for (int attempt = 0; attempt < MaxAdmissionAttempts; attempt++)
        {
            level = CurrentLevel;
            if (level == PressureLevel.Critical)
            {
                reason = AnalysisCriticalReason;
                break;
            }

            budget = provider.GetBudgetBytes();
            available = provider.GetAvailableBytes();
            long reserved = Interlocked.Read(ref _reservedBytes);
            if (!FitsAnalysisCeiling(reserved, extraBytes, budget, available, out reason)) break;

            if (Interlocked.CompareExchange(ref _reservedBytes, reserved + extraBytes, reserved) != reserved)
                continue;

            permit.Grow(extraBytes);
            return true;
        }

        BatchAnalysisContext.RecordAdmissionRefusal(extraBytes, reason);
        RefusalLog(extraBytes, DecodePriority.P3_Background, level, available, budget, "analysis-grow");
        return false;
    }

    /// <summary>
    /// 分析口径的额度判据:总在途 + 本次不超过预算的一半,且不超过可用量的一半(安全余量)。
    /// 可用量只有 unknown 哨兵(<see cref="long.MaxValue"/> 或负数)才放开;0 是真实"没有余量",必须拒。
    /// 判据用减法比较,避免 reserved + bytes 溢出。
    /// </summary>
    private static bool FitsAnalysisCeiling(long reserved, long bytes, long budget, long available, out string reason)
    {
        long budgetCap = budget > 0 ? (long)(budget * AnalysisCapRatio) : long.MaxValue;
        long availableCap = available != long.MaxValue && available >= 0
            ? (long)(available * AnalysisAvailableShare)
            : long.MaxValue;
        long ceiling = Math.Min(budgetCap, availableCap);
        if (reserved >= 0 && reserved <= ceiling && bytes <= ceiling - reserved)
        {
            reason = string.Empty;
            return true;
        }
        reason = budgetCap <= availableCap ? AnalysisCapReason : AnalysisAvailableReason;
        return false;
    }

    /// <summary>
    /// OS 内存事件直报(iOS DidReceiveMemoryWarning / Android OnTrimMemory):只升不降,立即生效并落快照。
    /// </summary>
    public static void ReportOsEvent(PressureLevel level)
    {
        if (level <= CurrentLevel) return;
        SetLevel(level, "os-event");
    }

    /// <summary>立即执行一次压力评估(周期探测与 OS 事件共用此入口)。</summary>
    public static void EvaluateNow()
    {
        IMemoryBudgetProvider? provider;
        lock (_gate) provider = _provider;
        if (provider == null) return;

        long budget = provider.GetBudgetBytes();
        long available = provider.GetAvailableBytes();
        if (budget > 0 && available != long.MaxValue)
        {
            double availPercent = 100.0 * available / budget;
            var current = CurrentLevel;
            var target = EvaluateTarget(availPercent, current);
            if (target != current)
                SetLevel(target, "probe");
        }

        // 每轮探测都通知容量推导(预算/驻留会随缓存与系统水位漂移,2s 粒度足够)
        try { Probed?.Invoke(); }
        catch (Exception ex) { Log.LogWarning(ex, "[MemoryGovernor] Probed subscriber failed"); }
    }

    /// <summary>
    /// 压力状态机:恶化按进入阈值立即抬级;好转逐级退(退出阈值 = 进入 + 5% 迟滞),一次评估只退一步。
    /// </summary>
    private static PressureLevel EvaluateTarget(double availPercent, PressureLevel current)
    {
        if (availPercent < CriticalEnterPercent) return PressureLevel.Critical;
        if (availPercent < WarningEnterPercent) return PressureLevel.Warning > current ? PressureLevel.Warning : StepDown(availPercent, current);
        if (availPercent < CautionEnterPercent) return PressureLevel.Caution > current ? PressureLevel.Caution : StepDown(availPercent, current);
        return StepDown(availPercent, current);
    }

    private static PressureLevel StepDown(double availPercent, PressureLevel current) => current switch
    {
        PressureLevel.Critical => availPercent >= CriticalEnterPercent + HysteresisPercent ? PressureLevel.Warning : current,
        PressureLevel.Warning => availPercent >= WarningEnterPercent + HysteresisPercent ? PressureLevel.Caution : current,
        PressureLevel.Caution => availPercent >= CautionEnterPercent + HysteresisPercent ? PressureLevel.Normal : current,
        _ => current,
    };

    private static void SetLevel(PressureLevel next, string reason)
    {
        PressureLevel prev;
        lock (_gate)
        {
            prev = _level;
            if (prev == next) return;
            _level = next;
            // 观察期只由"高压 → Normal"触发:短暂踩到 Caution 再退回 Normal 不进入恢复期。
            if (next >= PressureLevel.Warning)
                _wasHighPressure = true;
            else if (next == PressureLevel.Normal && _wasHighPressure)
            {
                _returnedToNormalAt = DateTimeOffset.UtcNow;
                _wasHighPressure = false;
            }
        }
        WriteSnapshot($"level:{prev}->{next}", reason);

        // 升级级联:对全部登记 client 执行压力修剪(契约:Trim 不阻塞;降级不触发)
        if (next > prev && next > PressureLevel.Normal)
        {
            IMemoryClient[] clients;
            lock (_gate) clients = _clients.ToArray();
            foreach (var client in clients)
            {
                try { client.Trim(next); }
                catch (Exception ex) { Log.LogWarning(ex, "[MemoryGovernor] client {ClientName} Trim({Next}) failed", client.Name, next); }
            }
        }

        try { LevelChanged?.Invoke(next); }
        catch (Exception ex) { Log.LogWarning(ex, "[MemoryGovernor] LevelChanged subscriber failed"); }
    }

    private static void SafeEvaluate()
    {
        try { EvaluateNow(); }
        catch (Exception ex) { Log.LogWarning(ex, "[MemoryGovernor] probe failed"); }
    }

    // ---- 账本 ----

    internal static void AdjustReserved(long delta) => Interlocked.Add(ref _reservedBytes, delta);

    // ---- 快照日志 ----

    private static void RefusalLog(long bytes, DecodePriority priority, PressureLevel level, long available, long budget, string reason)
    {
        // 拒批节流:每秒最多一条(预取被拒是常态,不刷屏)
        long now = DateTimeOffset.UtcNow.Ticks;
        long last = Interlocked.Read(ref _lastRefusalLogTicks);
        if (now - last < TimeSpan.TicksPerSecond) return;
        if (Interlocked.CompareExchange(ref _lastRefusalLogTicks, now, last) != last) return;
        WriteSnapshot($"refuse:{priority}:{reason}", $"level={level}, avail={available / 1048576}MB, budget={budget / 1048576}MB");
    }

    /// <summary>
    /// 写一条压力事件快照(JSONL:时间/事件/级别/可用/预算/在途预留/各 client 占用/近期解码统计)。
    /// 供闪退现场回放;写盘失败静默(日志不是关键路径)。
    /// </summary>
    private static void WriteSnapshot(string evt, string reason)
    {
        try
        {
            RollingLogFile? sink;
            IMemoryClient[] clients;
            lock (_gate)
            {
                sink = _eventSink;
                clients = _clients.ToArray();
            }
            if (sink == null) return;

            var (missCount, missP50, missMean) = PerfTrace.RecentMissStats();
            var sb = new StringBuilder(512);
            sb.Append("{\"ts\":\"").Append(DateTimeOffset.UtcNow.ToString("o")).Append('"');
            sb.Append(",\"evt\":\"").Append(evt).Append('"');
            sb.Append(",\"reason\":\"").Append(reason.Replace("\"", "'")).Append('"');
            sb.Append(",\"level\":\"").Append(CurrentLevel).Append('"');
            if (_provider != null)
            {
                sb.Append(",\"availMB\":").Append(_provider.GetAvailableBytes() / 1048576);
                sb.Append(",\"budgetMB\":").Append(_provider.GetBudgetBytes() / 1048576);
                sb.Append(",\"footprintMB\":").Append(_provider.GetFootprintBytes() / 1048576);
            }
            sb.Append(",\"reservedMB\":").Append(ReservedBytes / 1048576);
            sb.Append(",\"decodeMiss\":{ \"n\":").Append(missCount)
              .Append(",\"p50ms\":").Append((long)missP50)
              .Append(",\"meanms\":").Append((long)missMean).Append('}');
            sb.Append(",\"clients\":[");
            for (int i = 0; i < clients.Length; i++)
            {
                if (i > 0) sb.Append(',');
                long fp = 0;
                try { fp = clients[i].FootprintBytes; } catch { /* 单个 client 读数失败不影响快照 */ }
                sb.Append("{\"").Append(clients[i].Name).Append("\":").Append(fp / 1048576).Append('}');
            }
            sb.Append("]}");
            sink.Write(sb.ToString());
        }
        catch
        {
            // 日志不是关键路径,静默
        }
    }

    /// <summary>
    /// 解码准入凭证。获批即计入在途账本;解码完成后按实际字节 <see cref="SetActual"/> 复核,
    /// Dispose 归还。幂等。
    /// </summary>
    public sealed class AdmissionPermit : IDisposable
    {
        private long _reserved;
        private int _disposed;

        internal AdmissionPermit(long reserved) => _reserved = reserved;

        /// <summary>解码完成后按实际产物字节数校正账本(多退少补)。</summary>
        public void SetActual(long actualBytes)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            long delta = actualBytes - Interlocked.Exchange(ref _reserved, actualBytes);
            if (delta != 0) AdjustReserved(delta);
        }

        /// <summary>
        /// 扩充本许可的预留额度;调用方必须先在 <see cref="MemoryGovernor"/> 侧通过分析口径的额度检查，
        /// 否则只加本凭证的账会把在途总额推过上限。
        /// </summary>
        internal void Grow(long extraBytes)
        {
            if (extraBytes <= 0 || Volatile.Read(ref _disposed) != 0) return;
            Interlocked.Add(ref _reserved, extraBytes);
        }

        /// <summary>归还在途预留。</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            long r = Interlocked.Exchange(ref _reserved, 0);
            if (r != 0) AdjustReserved(-r);
        }
    }
}
