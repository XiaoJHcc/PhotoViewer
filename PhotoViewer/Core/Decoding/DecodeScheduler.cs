using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.Decoding;

/// <summary>
/// 统一优先级解码调度器(静态类)。
/// 收编缩略图加载与位图预取两条后台通道:按优先级排队、同 key 去重、
/// P0 在途时后台 worker 暂停取新工作(已在跑的不打断),唯独标记为"可沿 P0 并行"的项例外
/// (翻页方向上的下一、两张预取)。这类项走**独立通道**立即开跑,不占用后台 worker 池,
/// 因此不会被缩略图/远邻预取挤到本轮翻页之后(连翻时 P0 几乎一直在途,后台池根本轮不到它们)。
/// 设计见 Plans/photo-decode-scheduler-plan-1.md §2 Step 4。
/// </summary>
public static class DecodeScheduler
{
    private static readonly ILogger Log = AppLog.For(typeof(DecodeScheduler));

    private sealed class WorkItem
    {
        public required string Key;
        public required DecodePriority Priority;
        public required Func<CancellationToken, Task> Work;
        public long Seq;
        /// <summary>P0 在途时仍允许执行（翻页方向上的下一张预取），走独立通道。</summary>
        public bool RunAlongsideP0;
    }

    private static readonly object _gate = new();
    // 队列中的工作项(key 唯一);_activeKeys 覆盖在队 + 在途,用于去重
    private static readonly Dictionary<string, WorkItem> _queued = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _activeKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim _signal = new(0);
    // 可重建的全局停止源：宿主同进程退出再进入时由 Restart 换新，旧任务的 token 仍保持已取消。
    private static CancellationTokenSource _shutdownCts = new();
    private static long _seqCounter;
    private static int _workerCount;
    private static int _workerGeneration;
    private static int _p0InFlight;
    // 「可沿 P0 并行」通道当前在执行几个（上限 MaxAlongsideParallelism）
    private static int _runAlongsideP0Active;
    // 前台可见缩略图(P1)在队/在途计数,全部在 _gate 锁内加减
    private static int _p1QueuedCount;
    private static int _p1ActiveCount;
    // 前台空闲等待源:有前台工作时由等待方创建,工作归零时在锁内取出并完成
    private static TaskCompletionSource? _foregroundIdleTcs;

    /// <summary>
    /// 后台 worker 并发度上限。由调用侧同步 <c>Settings.NativePreloadParallelism</c>(BitmapPrefetcher 构造时挂钩)。
    /// </summary>
    public static volatile int MaxBackgroundParallelism = 2;

    /// <summary>
    /// 「可沿 P0 并行」通道的并发上限(翻页方向上的前两张预取):与后台 worker 池互不占用,
    /// 否则连翻时它们的解码被缩略图/远邻预取挡在队尾,翻到下一张时还没开始。
    /// </summary>
    public static int MaxAlongsideParallelism = 2;

    /// <summary>P0(当前照片解码)在途计数;> 0 时后台 worker 暂停取新工作</summary>
    public static int P0InFlightCount => Volatile.Read(ref _p0InFlight);

    /// <summary>当前是否有前台工作:P0 主图或 P1 可见缩略图在途/排队。</summary>
    public static bool HasForegroundWork
    {
        get { lock (_gate) return HasForegroundWorkLocked(); }
    }

    /// <summary>
    /// 等待前台工作(P0 主图与 P1 可见缩略图)全部结束;没有前台工作时立即完成。
    /// 后台批量元数据读取据此暂停启动新的存储读取,把有限带宽让给交互。
    /// </summary>
    /// <param name="ct">取消令牌;取消时返回的任务随之中止。</param>
    public static Task WaitForForegroundIdleAsync(CancellationToken ct = default)
    {
        Task idleTask;
        lock (_gate)
        {
            if (!HasForegroundWorkLocked()) return Task.CompletedTask;
            _foregroundIdleTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idleTask = _foregroundIdleTcs.Task;
        }
        return ct.CanBeCanceled ? idleTask.WaitAsync(ct) : idleTask;
    }

    private static bool HasForegroundWorkLocked()
        => Volatile.Read(ref _p0InFlight) > 0 || _p1QueuedCount > 0 || _p1ActiveCount > 0;

    /// <summary>前台工作归零时完成挂起的空闲等待源。调用方必须持有 <see cref="_gate"/>。</summary>
    private static void SignalForegroundIdleIfReadyLocked()
    {
        if (HasForegroundWorkLocked()) return;
        var tcs = _foregroundIdleTcs;
        if (tcs == null) return;
        _foregroundIdleTcs = null;
        // 等待源以 RunContinuationsAsynchronously 创建,完成回调不会在锁内内联执行。
        tcs.TrySetResult();
    }

    /// <summary>P0 在途归零:唤醒后台 worker 立即去取排队的 P1 缩略图,并检查前台是否已空闲。</summary>
    private static void CompleteP0()
    {
        if (Interlocked.Decrement(ref _p0InFlight) != 0) return;
        bool hasQueued;
        lock (_gate)
        {
            hasQueued = _queued.Count > 0;
            SignalForegroundIdleIfReadyLocked();
        }
        if (hasQueued) _signal.Release(Math.Max(1, MaxBackgroundParallelism));
    }

    /// <summary>
    /// 提交一个后台工作项。同 key 已在队/在途则不重复提交;
    /// 若新请求优先级更高且项还在队列中,提升其优先级。
    /// P0 项立即在独立 Task 执行,不进 worker 队列。
    /// </summary>
    /// <param name="key">去重键(如同一路径的缩略图用 path + "#thumb")</param>
    /// <param name="priority">优先级</param>
    /// <param name="work">工作本体,参数为全局停止 token</param>
    /// <param name="runAlongsideP0">
    /// 允许在 P0(当前图解码)在途时执行:只用于"翻页方向上的前两张"预取,并发上限
    /// <see cref="MaxAlongsideParallelism"/>;其余后台项照旧为 P0 让位。
    /// </param>
    public static void Submit(string key, DecodePriority priority, Func<CancellationToken, Task> work, bool runAlongsideP0 = false)
    {
        if (priority == DecodePriority.P0_Current)
        {
            lock (_gate)
            {
                if (!_activeKeys.Add(key)) return; // 同 key P0 已在途
            }
            Interlocked.Increment(ref _p0InFlight);
            _ = Task.Run(async () =>
            {
                try
                {
                    await work(_shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.LogWarning(ex, "[DecodeScheduler] P0 work failed ({Key})", key);
                }
                finally
                {
                    lock (_gate) _activeKeys.Remove(key);
                    CompleteP0();
                }
            });
            return;
        }

        lock (_gate)
        {
            if (_activeKeys.Contains(key))
            {
                // 已在队:用最新请求替换工作本体(latest-wins — 旧工作可能携带已取消的轮次 token,
                // 直接保留会导致新一轮请求被去重吞掉),高优先级请求同时提升其优先级;在途:不可干预
                if (_queued.TryGetValue(key, out var existing))
                {
                    existing.Work = work;
                    if (priority < existing.Priority)
                    {
                        // 提升为前台可见项时补记在队计数;已在队项不重复入队。
                        if (priority == DecodePriority.P1_HighValue) _p1QueuedCount++;
                        existing.Priority = priority;
                    }
                    existing.RunAlongsideP0 |= runAlongsideP0;
                }
                if (runAlongsideP0) PumpAlongsideLocked();
                return;
            }

            _queued[key] = new WorkItem
            {
                Key = key,
                Priority = priority,
                Work = work,
                Seq = Interlocked.Increment(ref _seqCounter),
                RunAlongsideP0 = runAlongsideP0,
            };
            _activeKeys.Add(key);
            if (priority == DecodePriority.P1_HighValue) _p1QueuedCount++;
            EnsureWorkersLocked();
            if (runAlongsideP0) PumpAlongsideLocked();
        }
        _signal.Release();
    }

    /// <summary>
    /// 在「可沿 P0 并行」通道有空位时立即开跑队首的同通道工作项(不占用后台 worker 池)。
    /// 调用方必须持有 <see cref="_gate"/>。
    /// </summary>
    private static void PumpAlongsideLocked()
    {
        // 0 是有效上限（整文件拉取代价极高的协议源禁止任何沿 P0 并行），不能在这里抬成 1。
        // 该类项仍留在队列里，P0 空闲后由后台 worker 按普通优先级接手。
        while (Volatile.Read(ref _runAlongsideP0Active) < Math.Max(0, MaxAlongsideParallelism))
        {
            WorkItem? next = null;
            foreach (var item in _queued.Values)
            {
                if (!item.RunAlongsideP0) continue;
                if (next == null || item.Priority < next.Priority ||
                    (item.Priority == next.Priority && item.Seq < next.Seq))
                {
                    next = item;
                }
            }
            if (next == null) return;
            _queued.Remove(next.Key);
            if (next.Priority == DecodePriority.P1_HighValue)
            {
                _p1QueuedCount--;
                _p1ActiveCount++;
            }
            _runAlongsideP0Active++;
            _ = Task.Run(() => RunItemAsync(next, alongsideLane: true));
        }
    }

    /// <summary>
    /// 执行一个已从队列取出的工作项;异常吞掉并记日志,绝不弄死调用方。
    /// 工作项的优先级(以及"沿 P0 并行"标记)在这里进入 <see cref="DecodeContext"/>,
    /// 于是它内部发起的解码在平台解码器那里也按同一优先级排队,不用给每层调用加参数。
    /// </summary>
    private static async Task RunItemAsync(WorkItem item, bool alongsideLane)
    {
        using var context = DecodeContext.Enter(item.Priority, alongsideLane);
        try
        {
            await item.Work(_shutdownCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[DecodeScheduler] work failed ({ItemKey})", item.Key);
        }
        finally
        {
            lock (_gate)
            {
                _activeKeys.Remove(item.Key);
                if (alongsideLane)
                {
                    _runAlongsideP0Active--;
                    PumpAlongsideLocked();
                }
                if (item.Priority == DecodePriority.P1_HighValue)
                {
                    _p1ActiveCount--;
                    SignalForegroundIdleIfReadyLocked();
                }
            }
        }
    }

    /// <summary>
    /// 标记一段 P0(当前照片解码)在途区间,供不走 Submit 的主图解码路径使用;
    /// 期间后台 worker 暂停取新工作。using 结束即解除。
    /// </summary>
    public static IDisposable TrackP0()
    {
        Interlocked.Increment(ref _p0InFlight);
        return new P0Scope();
    }

    private sealed class P0Scope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                CompleteP0();
        }
    }

    /// <summary>
    /// 查询指定优先级在队列中的工作项数量(不含在途)。
    /// </summary>
    public static int GetQueuedCount(DecodePriority priority)
    {
        lock (_gate)
        {
            int count = 0;
            foreach (var item in _queued.Values)
                if (item.Priority == priority) count++;
            return count;
        }
    }

    /// <summary>
    /// 清空队列中 key 以指定后缀结尾的工作项(如 "#thumb" 清理全部待加载缩略图),返回清理数量。
    /// 在途项不受影响。
    /// </summary>
    public static int ClearQueuedByKeySuffix(string keySuffix)
    {
        lock (_gate)
        {
            var keys = _queued.Keys
                .Where(k => k.EndsWith(keySuffix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var k in keys)
            {
                if (_queued.Remove(k, out var removed) && removed.Priority == DecodePriority.P1_HighValue)
                    _p1QueuedCount--;
                _activeKeys.Remove(k);
            }
            SignalForegroundIdleIfReadyLocked();
            return keys.Count;
        }
    }

    /// <summary>
    /// 清理队列中满足 <paramref name="shouldRemove"/> 且优先级不低于 <paramref name="minPriority"/> 的未开跑工作项
    /// （同时从在途键集合移除），返回清理数量；在途项与更高优先级（数值更小）不受影响。
    /// 预取翻页时默认据此清掉旧 P2 排队项；列表停止缩略图加载时传 <see cref="DecodePriority.P1_HighValue"/>
    /// 一并回收自身已排队但未开跑的 P1/P2 缩略图任务。
    /// </summary>
    /// <param name="shouldRemove">按键判断是否移除。</param>
    /// <param name="minPriority">可移除的最低优先级（数值不小于该值才移除；默认 P2 预取，P3 一并清理）。</param>
    /// <returns>被移除的排队项数量。</returns>
    public static int PruneQueued(Func<string, bool> shouldRemove, DecodePriority minPriority = DecodePriority.P2_Prefetch)
    {
        ArgumentNullException.ThrowIfNull(shouldRemove);
        lock (_gate)
        {
            var keys = _queued
                .Where(kv => kv.Value.Priority >= minPriority && shouldRemove(kv.Key))
                .Select(kv => kv.Key)
                .ToList();
            int removed = 0;
            foreach (var key in keys)
            {
                if (!_queued.Remove(key, out var item)) continue;
                _activeKeys.Remove(key);
                if (item.Priority == DecodePriority.P1_HighValue) _p1QueuedCount--;
                removed++;
            }
            if (removed > 0) SignalForegroundIdleIfReadyLocked();
            return removed;
        }
    }

    /// <summary>
    /// 全局停止:取消所有在途工作项的 token,worker 循环退出。
    /// </summary>
    public static void Shutdown()
    {
        CancellationTokenSource source;
        lock (_gate) source = _shutdownCts;
        source.Cancel();
    }

    /// <summary>
    /// 同进程重新进入时的幂等恢复入口：仅在当前已处于关闭态时重建停止源、清掉上一轮生命周期的排队项，
    /// 并允许后续提交重新拉起后台 worker；运行态下为空操作。在途项仍按各自的旧 token 收尾。
    /// </summary>
    public static void Restart()
    {
        lock (_gate)
        {
            if (!_shutdownCts.IsCancellationRequested) return;

            // 上一代 worker 已按旧 token 退出或正在退出：重置计数并推进代数，避免它们回落后误减新一代码。
            _workerGeneration++;
            _workerCount = 0;

            // 排队项属于已结束的会话，不能再在新会话里执行；在途项继续保持登记直到自身收尾。
            int droppedForeground = _queued.Values.Count(item => item.Priority == DecodePriority.P1_HighValue);
            foreach (var key in _queued.Keys) _activeKeys.Remove(key);
            _queued.Clear();
            _p1QueuedCount = Math.Max(0, _p1QueuedCount - droppedForeground);
            SignalForegroundIdleIfReadyLocked();

            _shutdownCts = new CancellationTokenSource();
        }
    }

    private static void EnsureWorkersLocked()
    {
        int target = Math.Max(1, MaxBackgroundParallelism);
        while (_workerCount < target)
        {
            _workerCount++;
            int generation = _workerGeneration;
            _ = Task.Run(() => WorkerLoopAsync(generation));
        }
    }

    /// <summary>
    /// 后台 worker 长期循环:P0 在途时暂停取新工作,否则按优先级取下一个工作项执行。
    /// 「可沿 P0 并行」的项由 <see cref="PumpAlongsideLocked"/> 在独立通道执行,这里只在 P0 空闲时兜底接到它们。
    /// 工作项异常吞掉并记日志,绝不弄死循环。并发度下调时超额 worker 自行退出。
    /// </summary>
    /// <param name="generation">创建该 worker 时的代数；关闭后重建会推进代数，旧 worker 看到代数不符即退出。</param>
    private static async Task WorkerLoopAsync(int generation)
    {
        while (true)
        {
            WorkItem? item = null;
            CancellationToken token;
            lock (_gate)
            {
                if (generation != _workerGeneration) return;
                if (_workerCount > Math.Max(1, MaxBackgroundParallelism))
                {
                    _workerCount--;
                    return;
                }
                token = _shutdownCts.Token;
                if (!token.IsCancellationRequested && Volatile.Read(ref _p0InFlight) == 0)
                    item = DequeueNextLocked();
            }

            if (item == null)
            {
                try
                {
                    await _signal.WaitAsync(50, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }

            await RunItemAsync(item, alongsideLane: false).ConfigureAwait(false);
        }
    }

    /// <summary>取优先级最高(数值最小)、同优先级按提交先后(FIFO)的下一个工作项。</summary>
    private static WorkItem? DequeueNextLocked()
    {
        WorkItem? best = null;
        foreach (var item in _queued.Values)
        {
            if (best == null || item.Priority < best.Priority ||
                (item.Priority == best.Priority && item.Seq < best.Seq))
            {
                best = item;
            }
        }
        if (best != null)
        {
            _queued.Remove(best.Key);
            if (best.Priority == DecodePriority.P1_HighValue)
            {
                _p1QueuedCount--;
                _p1ActiveCount++;
            }
        }
        return best;
    }
}
