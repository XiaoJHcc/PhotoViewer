using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 展示缓存的有效容量推导、保留排名与淘汰执行：
/// 向 <see cref="MemoryGovernor"/> 登记为缓存客户端（footprint = 全部分区字节），按实测预算推导主分区上限（MEM-04），
/// 维护保留排名与 LRU 淘汰序（CACHE-04），执行解码前容量保障（先 <see cref="ImageBufferPool.ReleaseIdle"/> 再按排名淘汰，
/// P0/P1 可淘汰任意非当前条目、P2/P3 只淘汰比目标更差的条目）与四级压力修剪矩阵（MEM-05）。
/// 缩略图分区按张数/字节自管，不参与主分区容量账。
/// </summary>
internal sealed class BitmapEvictionPolicy : IMemoryClient
{
    private static readonly ILogger Log = AppLog.For<BitmapEvictionPolicy>();

    /// <summary>有效主分区字节下限。</summary>
    private const long MinimumCacheBytes = 256L * 1024 * 1024;

    /// <summary>移动端自动口径的主分区张数上限。</summary>
    private const int AutomaticCacheCount = 400;

    private readonly BitmapCacheStore _cache;

    // 容量序列化(在途预留账归 MemoryGovernor,本类只序列化主分区容量检查与淘汰)
    private readonly SemaphoreSlim _capacitySemaphore = new(1, 1);

    // 淘汰保留排名：越靠前的路径越重要（0 = 当前图）。淘汰选择时先淘汰未入排名的 LRU，
    // 再按排名从最不重要到最重要淘汰；顺序与查表放在同一不可变快照里整体替换，读侧无锁且不会读到半更新状态。
    private volatile RetentionSnapshot _retention = RetentionSnapshot.Empty;

    /// <summary>保留排名的不可变快照：有序路径与路径到排名的查表必须来自同一次设置。</summary>
    private sealed class RetentionSnapshot(string[] ordered, Dictionary<string, int> rank)
    {
        public static readonly RetentionSnapshot Empty =
            new([], new Dictionary<string, int>(StringComparer.Ordinal));

        /// <summary>最重要在前的路径序列。</summary>
        public string[] Ordered { get; } = ordered;

        /// <summary>路径到排名（0 = 当前图）的查表。</summary>
        public Dictionary<string, int> Rank { get; } = rank;
    }

    // 主分区上限：条目上限四端统一为安全防线 400（MEM-04），字节上限桌面按用户设置、移动按实测预算自动推导。
    private int _maxCacheCount = AutomaticCacheCount;
    private long _maxCacheSize = 4096L * 1024 * 1024; // 4096 MB

    // 有效主分区上限(由实测预算推导,每轮 MemoryGovernor 探测后重算)
    private long _effectiveCapacityBytes;
    private int _effectiveCacheCount;
    private volatile bool _automaticCacheLimit;

    internal BitmapEvictionPolicy(BitmapCacheStore cache)
    {
        _cache = cache;
        _effectiveCapacityBytes = _maxCacheSize;
        _effectiveCacheCount = _maxCacheCount;
        MemoryGovernor.Register(this);
        MemoryGovernor.Probed += RecomputeEffectiveCapacity;
        RecomputeEffectiveCapacity();
    }

    /// <summary>内存客户端名（诊断事件里显示为缓存持有者）。</summary>
    public string Name => "BitmapLoader";

    /// <summary>全部分区当前字节数。</summary>
    public long FootprintBytes => _cache.SizeBytes;

    /// <summary>压力修剪入口（探测线程调用，不阻塞、不同步 GC）。</summary>
    public void Trim(PressureLevel level) => TrimForPressure(level);

    /// <summary>最大缓存图片数量（自动口径下不生效，见 <see cref="EffectiveCacheCount"/>）。</summary>
    internal int MaxCacheCount
    {
        get => _maxCacheCount;
        set
        {
            _maxCacheCount = Math.Max(1, value);
            RecomputeEffectiveCapacity();
            ScheduleCleanup();
        }
    }

    /// <summary>最大缓存大小（字节；自动口径下不生效，见 <see cref="EffectiveCacheCapacityBytes"/>）。</summary>
    internal long MaxCacheSize
    {
        get => _maxCacheSize;
        set
        {
            _maxCacheSize = Math.Max(MinimumCacheBytes, value); // 最小256MB
            RecomputeEffectiveCapacity();
            ScheduleCleanup();
        }
    }

    /// <summary>有效主分区字节上限（按实测预算推导并缓存）。</summary>
    internal long EffectiveCacheCapacityBytes => Interlocked.Read(ref _effectiveCapacityBytes);

    /// <summary>有效主分区张数上限：自动口径视为 400，否则取用户设置。</summary>
    internal int EffectiveCacheCount => Volatile.Read(ref _effectiveCacheCount);

    /// <summary>
    /// 缓存容量是否由实测预算自动决定（iPad 壳启动时置 true）：忽略用户的缓存内存/数量上限，
    /// 只按预算推导。
    /// </summary>
    internal bool AutomaticCacheLimit
    {
        get => _automaticCacheLimit;
        set
        {
            _automaticCacheLimit = value;
            RecomputeEffectiveCapacity();
        }
    }

    /// <summary>
    /// 按最新预算与实测占用重算有效上限。footprint 未知（如 Android 系统水位口径）时不按预算推导，
    /// 只用用户上限；自动口径下退回当前用户值/默认值。
    /// </summary>
    internal void RecomputeEffectiveCapacity()
    {
        long userLimit = _maxCacheSize;
        bool automatic = _automaticCacheLimit;
        long budget = MemoryGovernor.BudgetBytes;
        long footprint = MemoryGovernor.FootprintBytes;
        long limit;
        if (budget > 0 && footprint > 0)
        {
            long nonCache = Math.Max(0, footprint - _cache.FullSize);
            double ratio = 1 - (Math.Clamp(MemoryGovernor.CautionEnterPercent, 0, 90) + 5) / 100.0;
            long derived = (long)(budget * ratio) - nonCache;
            limit = automatic ? derived : Math.Min(userLimit, derived);
        }
        else
        {
            limit = userLimit;
        }
        Interlocked.Exchange(ref _effectiveCapacityBytes, Math.Max(MinimumCacheBytes, limit));
        Volatile.Write(ref _effectiveCacheCount, automatic ? AutomaticCacheCount : _maxCacheCount);
    }

    /// <summary>
    /// 设置淘汰保留排名（最重要在前）：当前图、上一张浏览过的图、翻页方向 ±1、其余邻居、其余最近浏览。
    /// 所有淘汰路径（EnsureCapacity / Cleanup / 压力修剪）统一按该顺序决定先淘汰谁：
    /// 未入排名的按 LRU 先走，排名内从最不重要到最重要；只有当前图（排名 0）不会被容量淘汰动到。
    /// </summary>
    internal void SetRetentionRanking(IReadOnlyList<string> paths)
    {
        var rank = new Dictionary<string, int>(paths.Count, StringComparer.Ordinal);
        var ordered = new string[paths.Count];
        int index = 0;
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            ordered[index] = path;
            rank.TryAdd(path, index);
            index++;
        }
        if (index != ordered.Length) Array.Resize(ref ordered, index);
        _retention = new RetentionSnapshot(ordered, rank);
    }

    /// <summary>路径在保留排名中的位置；未入排名返回 <see cref="int.MaxValue"/>（最不重要）。</summary>
    internal int RetentionRankOf(string path)
    {
        var snapshot = _retention;
        return RetentionRankOf(snapshot, path);
    }

    private static int RetentionRankOf(RetentionSnapshot snapshot, string path)
        => snapshot.Rank.TryGetValue(path, out int rank) ? rank : int.MaxValue;

    /// <summary>
    /// 淘汰选择序列（第一个最先淘汰）：
    /// 未入排名的按 LRU 在前 → 排名内从最不重要到最重要（排名数值降序）；
    /// 同一排名内先淘汰 Full 再淘汰 Proxy（缩略图档不参与主分区淘汰），当前图与排名 ② 的条目同排名内保持 LRU。
    /// </summary>
    /// <param name="thumbScope">true = 只在 Thumb 分区选;false = 只在主分区(Full/Proxy)选。</param>
    internal List<KeyValuePair<BitmapCacheKey, BitmapCacheItem>> OrderForEviction(bool thumbScope)
        => OrderForEviction(_retention, thumbScope);

    private List<KeyValuePair<BitmapCacheKey, BitmapCacheItem>> OrderForEviction(
        RetentionSnapshot snapshot, bool thumbScope)
    {
        var list = _cache.Snapshot(thumbScope);
        list.Sort(new EvictionOrderComparer(snapshot.Rank));
        return list;
    }

    /// <summary>排名淘汰序比较器（契约见 <see cref="OrderForEviction"/>）。</summary>
    private sealed class EvictionOrderComparer(Dictionary<string, int> rank)
        : IComparer<KeyValuePair<BitmapCacheKey, BitmapCacheItem>>
    {
        public int Compare(KeyValuePair<BitmapCacheKey, BitmapCacheItem> x, KeyValuePair<BitmapCacheKey, BitmapCacheItem> y)
        {
            bool xRanked = rank.TryGetValue(x.Key.Path, out int xRank);
            bool yRanked = rank.TryGetValue(y.Key.Path, out int yRank);
            if (xRanked != yRanked) return xRanked ? 1 : -1;
            if (xRanked && xRank != yRank) return yRank.CompareTo(xRank);
            // 同排名：当前图(0)与上一张(1)保持 LRU，其余先淘汰 Full
            if (xRanked && xRank > 1)
            {
                int byClass = ClassEvictionOrder(x.Key.Class).CompareTo(ClassEvictionOrder(y.Key.Class));
                if (byClass != 0) return byClass;
            }
            return x.Value.LastAccessTime.CompareTo(y.Value.LastAccessTime);
        }

        private static int ClassEvictionOrder(ImageSizeClass sizeClass) => sizeClass switch
        {
            ImageSizeClass.Full => 0,
            ImageSizeClass.Proxy => 1,
            _ => 2,
        };
    }

    /// <summary>缩略图分区超限修剪:非保护项 LRU 在前,保护项垫底。</summary>
    internal void EvictThumbsToFit()
    {
        List<(BitmapCacheKey Key, BitmapCacheItem Item)>? toRemove = null;
        int count = _cache.ThumbCount;
        long bytes = _cache.ThumbSize;
        if (count <= _cache.ThumbMaxCount && bytes <= _cache.ThumbMaxBytes) return;

        foreach (var kv in OrderForEviction(thumbScope: true))
        {
            if (count <= _cache.ThumbMaxCount && bytes <= _cache.ThumbMaxBytes) break;
            if (!_cache.TryRemove(kv.Key, out var item)) continue;
            (toRemove ??= []).Add((kv.Key, item));
            count--; bytes -= item.Size;
        }
        if (toRemove != null) _cache.PublishRemoved(toRemove);
    }

    /// <summary>
    /// 在解码前确保容量：主分区(缓存 + 在途预留) 不超过有效上限；必要时先释放空闲大缓冲，
    /// 再按排名淘汰到安全水位。缩略图分区不参与此账(上限自管,见 <see cref="EvictThumbsToFit"/>)。
    /// 在途预留账归 <see cref="MemoryGovernor"/>;淘汰只做租约归还(纯托管,无 UI 线程同步 Dispose、无阻塞 GC)。
    /// P0 当前图在腾完可淘汰条目后直接放行：并发后台预载的在途预留可能仍顶过上限，但主图加载不得因此失败。
    /// </summary>
    /// <param name="needBytes">本次解码预计字节数。</param>
    /// <param name="priority">解码优先级：P2/P3 只允许淘汰比目标排名差的条目，腾不出就跳过。</param>
    /// <param name="filePath">本次解码的目标路径（用于比较保留排名）。</param>
    /// <returns>是否已腾出足够容量。</returns>
    internal async Task<bool> EnsureCapacityAsync(long needBytes, DecodePriority priority, string filePath)
    {
        if (needBytes <= 0) return true;

        await _capacitySemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            // 本次解码的估值已在 AdmissionPermit 里计入 ReservedBytes,这里不再重复加 needBytes
            long limit = EffectiveCacheCapacityBytes;
            if (_cache.FullSize + MemoryGovernor.ReservedBytes <= limit) return true;

            // 先释放空闲池(同样计入 footprint,大数组要等 major GC 才归还系统):缓冲是纯富余,比淘汰缓存条目的代价低
            long deficit = _cache.FullSize + MemoryGovernor.ReservedBytes - limit;
            ImageBufferPool.ReleaseIdle(deficit);

            // 大需求按 80% 安全水位修剪，避免刚好卡在边界反复淘汰
            bool tooLarge = needBytes > (long)(limit * 0.6);
            long stopAt = tooLarge ? (long)(limit * 0.8) : limit;
            int targetRank = RetentionRankOf(filePath);
            // P0/P1 可淘汰任意非当前条目；预取/后台只淘汰比目标更差的条目，绝不挤掉更重要条目
            bool canEvictAny = priority <= DecodePriority.P1_HighValue;

            // 只取一次快照并排序，再按淘汰序顺序扫描到水位；避免每淘汰一条就重排整表。
            var retention = _retention;
            var ordered = OrderForEviction(retention, thumbScope: false);
            List<(BitmapCacheKey Key, BitmapCacheItem Item)>? removed = null;
            foreach (var kv in ordered)
            {
                if (_cache.FullSize + MemoryGovernor.ReservedBytes <= stopAt) break;
                int rank = RetentionRankOf(retention, kv.Key.Path);
                if (rank == 0) continue;                        // 当前图不因容量被淘汰
                if (!canEvictAny && !(rank > targetRank || (targetRank == int.MaxValue && rank == int.MaxValue)))
                    continue;                                   // P2/P3 不得挤掉排名更好或同级的条目
                if (!_cache.TryRemove(kv.Key, out var item)) continue;
                (removed ??= []).Add((kv.Key, item));
            }
            if (removed != null) _cache.PublishRemoved(removed);

            // P0 与准入豁免同口径:尽力清理后即放行,不因在途预载预留把主图挡在容量闸外。
            if (priority == DecodePriority.P0_Current) return true;
            return _cache.FullSize + MemoryGovernor.ReservedBytes <= limit;
        }
        finally
        {
            _capacitySemaphore.Release();
        }
    }

    /// <summary>后台触发一次主分区清理（不阻塞调用方）。</summary>
    internal void ScheduleCleanup() => _ = Task.Run(CleanupCache);

    /// <summary>
    /// 清理缓存(仅主分区 Full/Proxy;缩略图分区由 <see cref="EvictThumbsToFit"/> 自管)。
    /// 按排名淘汰序修剪到有效张数/字节上限内（字节超限时收到 80% 安全水位）。
    /// </summary>
    private void CleanupCache()
    {
        lock (_cache.EvictionGate)
        {
            try
            {
                int count = _cache.FullCount;
                long size = _cache.FullSize;
                int maxCount = EffectiveCacheCount;
                long limit = EffectiveCacheCapacityBytes;
                if (count <= maxCount && size <= limit) return;

                long targetSize = (long)(limit * 0.8);
                var removed = new List<(BitmapCacheKey Key, BitmapCacheItem Item)>();
                foreach (var kv in OrderForEviction(thumbScope: false))
                {
                    if (count <= maxCount && size <= targetSize) break;
                    if (RetentionRankOf(kv.Key.Path) == 0) continue;   // 当前图不因容量被淘汰
                    if (!_cache.TryRemove(kv.Key, out var item)) continue;
                    removed.Add((kv.Key, item));
                    count--;
                    size -= item.Size;
                }
                if (removed.Count == 0) return;

                _cache.PublishRemoved(removed);

                Log.LogDebug($"Cache cleanup completed: removed {removed.Count} items, " +
                                  $"current cache: {_cache.FullCount} items, {_cache.FullSize / (1024 * 1024)} MB");
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Cache cleanup failed");
            }
        }
    }

    /// <summary>
    /// 压力修剪(响应矩阵，按保留排名):
    /// Caution = 只淘汰未入排名的主分区与缩略图条目(完整保留 ±3 窗口与排名内项);
    /// Warning = 主分区只留排名 ≤3（当前 0、上一张 1、方向 +1 2、反向 −1 3），缩略图只留排名内;
    /// Critical = 全库只留排名 0（当前图）；无排名时退回"只留最近访问的 1 张 Full"。
    /// </summary>
    private void TrimForPressure(PressureLevel level)
    {
        lock (_cache.EvictionGate)
        {
            try
            {
                switch (level)
                {
                    case PressureLevel.Caution:
                    {
                        // 同一轮修剪只读一份快照：排序与“是否在排名内”不会来自两次设置。
                        var retention = _retention;
                        var victims = OrderForEviction(thumbScope: true)
                            .Where(kv => !retention.Rank.ContainsKey(kv.Key.Path))
                            .ToList();
                        victims.AddRange(OrderForEviction(thumbScope: false)
                            .Where(kv => !retention.Rank.ContainsKey(kv.Key.Path)));
                        _cache.Evict(victims);
                        break;
                    }
                    case PressureLevel.Warning:
                    {
                        var retention = _retention;
                        var victims = OrderForEviction(thumbScope: false)
                            .Where(kv => RetentionRankOf(retention, kv.Key.Path) > 3)
                            .ToList();
                        victims.AddRange(OrderForEviction(thumbScope: true)
                            .Where(kv => !retention.Rank.ContainsKey(kv.Key.Path)));
                        _cache.Evict(victims);
                        break;
                    }
                    case PressureLevel.Critical:
                    {
                        var retention = _retention;
                        var all = _cache.Snapshot();
                        if (all.Count == 0) break;
                        if (retention.Ordered.Length > 0)
                        {
                            _cache.Evict(all.Where(kv => RetentionRankOf(retention, kv.Key.Path) != 0).ToList());
                        }
                        else
                        {
                            // 没有排名(工具/测试进程):只留最近访问的 1 张 Full(当前纹理)
                            var newest = all
                                .Where(kv => kv.Key.Class == ImageSizeClass.Full)
                                .OrderByDescending(kv => kv.Value.LastAccessTime)
                                .Select(kv => (BitmapCacheKey?)kv.Key)
                                .FirstOrDefault();
                            _cache.Evict(all.Where(kv => !newest.HasValue || !kv.Key.Equals(newest.Value)).ToList());
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[BitmapLoader] Trim({Level}) failed", level);
            }
        }
    }
}
