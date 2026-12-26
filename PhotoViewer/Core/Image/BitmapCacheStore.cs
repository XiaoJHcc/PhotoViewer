using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 缓存项
/// </summary>
public class BitmapCacheItem
{
    /// <summary>已解码图像。</summary>
    public DecodedImage Image { get; set; }
    public long Size { get; set; }
    public DateTime LastAccessTime { get; set; }
    public string FilePath { get; set; }

    /// <summary>
    /// 入库时观察到的文件内容修订；合成/非磁盘条目为 null，不参与修订兼容性复核。
    /// </summary>
    public StorageRevision? ContentRevision { get; set; }

    /// <summary>
    /// 本应用自写前条目的修订快照：已打开的目录枚举引用仍携带写入前的属性快照，
    /// 自写后用它仍可命中同一份像素缓存。
    /// </summary>
    internal StorageRevision? SelfWriteBaseRevision { get; set; }

    /// <summary>尺寸档(缓存键的一维)。</summary>
    public ImageSizeClass SizeClass { get; }

    public BitmapCacheItem(
        DecodedImage image,
        string filePath,
        ImageSizeClass sizeClass = ImageSizeClass.Full,
        StorageRevision? contentRevision = null)
    {
        Image = image;
        FilePath = filePath;
        SizeClass = sizeClass;
        ContentRevision = contentRevision;
        Size = image.ByteCount;
        LastAccessTime = DateTime.Now;
    }

    public void UpdateAccessTime()
    {
        LastAccessTime = DateTime.Now;
    }
}

/// <summary>统一缓存键:存储身份(StorageId,已在来源侧规范化大小写)+ 尺寸档。</summary>
internal readonly struct BitmapCacheKey : IEquatable<BitmapCacheKey>
{
    public readonly string Path;
    public readonly ImageSizeClass Class;
    public BitmapCacheKey(string path, ImageSizeClass cls) { Path = path; Class = cls; }
    public bool Equals(BitmapCacheKey other) => Class == other.Class && string.Equals(Path, other.Path, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is BitmapCacheKey other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Path), (int)Class);
}

/// <summary>
/// 统一展示缓存的存储分区：主分区(Proxy/Full)与缩略图分区各至多一条 <c>(StorageId.Value, ImageSizeClass)</c> 条目。
/// 像素编码不进键：同键只保留最新一次解码产物，编码与尺寸变化由 <see cref="Supersedes"/> 吸收，败方立即归还自身租约。
/// 跨档借用（代理请求借 Full、Full 请求借已达源分辨率的代理）只借原实例并新增调用方租约，不复制像素、不为对方档新建条目。
/// 容量、保留排名与淘汰序由 <see cref="BitmapEvictionPolicy"/> 决定，本类只提供原子存取、失效与
/// <see cref="CacheStatusChanged"/> 发布；全清、容量清理、压力修剪与定向回收共用 <see cref="EvictionGate"/>。
/// </summary>
internal sealed class BitmapCacheStore
{
    private static readonly ILogger Log = AppLog.For<BitmapCacheStore>();
    private static readonly ImageSizeClass[] SizeClasses = Enum.GetValues<ImageSizeClass>();

    private readonly ConcurrentDictionary<BitmapCacheKey, BitmapCacheItem> _cache = new();
    // 全局单调递增的像素代际号（从 1 起，永不复用）。
    private long _nextEpoch;
    // 当前持有跟踪引用的路径（在途解码、列表缩略图、活动展示会话、即时分析缓存）。
    // 与 _storageEpochs 的写/回收同由 EvictionGate 保护，读取代际保持无锁快路径。
    private readonly Dictionary<string, int> _activeTracking = new(StringComparer.Ordinal);
    // 按存储身份维护像素代际；外部修订/显式刷新推进代际并失效全部尺寸档，
    // 旧代际在途解码即使晚到也不得回填。仅在仍有活动跟踪或缓存条目时保留，否则安全回收。
    private readonly ConcurrentDictionary<string, long> _storageEpochs = new(StringComparer.Ordinal);

    // 分区计数与字节账随字典变更在同一次 EvictionGate 临界区内更新，读侧 O(1)。
    private int _fullCount;
    private long _fullSize;
    private int _thumbCount;
    private long _thumbSize;

    private int _thumbMaxCount = 2000;
    private long _thumbMaxBytes = 256L * 1024 * 1024; // 256 MB

    /// <summary>全清、容量清理、压力修剪与定向回收的串行闸：持锁期间只做字典操作与纯托管租约归还，不等待解码、不调用外部回调。</summary>
    internal object EvictionGate { get; } = new();

    /// <summary>缓存状态变化事件:(路径, 尺寸档, 是否在缓存中)，在 UI 线程派发。</summary>
    internal event Action<string, ImageSizeClass, bool>? CacheStatusChanged;

    /// <summary>存储身份像素代际推进事件:(存储身份, 新代际)；在失效临界区之外同步触发。</summary>
    internal event Action<string, long>? StorageInvalidated;

    internal bool IsEmpty => _cache.IsEmpty;

    /// <summary>全部分区合计张数。</summary>
    internal int Count => FullCount + ThumbCount;

    /// <summary>全部分区合计字节数。</summary>
    internal long SizeBytes => FullSize + ThumbSize;

    /// <summary>主分区(Full/Proxy)当前张数。</summary>
    internal int FullCount => Volatile.Read(ref _fullCount);

    /// <summary>主分区(Full/Proxy)当前字节数。</summary>
    internal long FullSize => Interlocked.Read(ref _fullSize);

    /// <summary>缩略图分区当前张数。</summary>
    internal int ThumbCount => Volatile.Read(ref _thumbCount);

    /// <summary>缩略图分区当前字节数。</summary>
    internal long ThumbSize => Interlocked.Read(ref _thumbSize);

    /// <summary>缩略图分区张数上限。</summary>
    internal int ThumbMaxCount
    {
        get => _thumbMaxCount;
        set => _thumbMaxCount = Math.Max(32, value);
    }

    /// <summary>缩略图分区字节上限。</summary>
    internal long ThumbMaxBytes
    {
        get => _thumbMaxBytes;
        set => _thumbMaxBytes = Math.Max(16L * 1024 * 1024, value);
    }

    /// <summary>主分区平均条目字节数（缩略图不参与全分辨率估算）；无条目时为 0。</summary>
    internal long AverageFullItemSizeBytes
    {
        get
        {
            int count = FullCount;
            if (count <= 0) return 0;
            long total = FullSize;
            return total <= 0 ? 0 : total / count;
        }
    }

    /// <summary>全部条目快照（淘汰序与统计用）。</summary>
    internal List<KeyValuePair<BitmapCacheKey, BitmapCacheItem>> Snapshot() => _cache.ToList();

    /// <summary>指定分区的条目快照：<paramref name="thumbScope"/> 为 true 取缩略图分区，否则取主分区。</summary>
    internal List<KeyValuePair<BitmapCacheKey, BitmapCacheItem>> Snapshot(bool thumbScope)
        => _cache.Where(kv => (kv.Key.Class == ImageSizeClass.Thumb) == thumbScope).ToList();

    /// <summary>不取租约、不刷新访问时间地读取条目（用于源尺寸估算等只读判断）。</summary>
    internal bool TryPeek(string filePath, ImageSizeClass sizeClass, out BitmapCacheItem item)
        => _cache.TryGetValue(new BitmapCacheKey(filePath, sizeClass), out item!);

    internal bool Contains(string filePath, ImageSizeClass sizeClass)
        => _cache.ContainsKey(new BitmapCacheKey(filePath, sizeClass));

    /// <summary>当前存储身份的像素代际；从未失效为 0。</summary>
    internal long GetStorageEpoch(string filePath)
        => _storageEpochs.TryGetValue(filePath, out var epoch) ? epoch : 0;

    /// <summary>当前正在跟踪的路径数（验收断言用）。</summary>
    internal int TrackedEpochCount
    {
        get { lock (EvictionGate) return _storageEpochs.Count; }
    }

    /// <summary>当前持有活动跟踪引用的路径数（验收断言用）。</summary>
    internal int ActiveTrackingCount
    {
        get { lock (EvictionGate) return _activeTracking.Count; }
    }

    /// <summary>获取一条存储跟踪引用：持有时该路径的像素代际记录不会被回收。</summary>
    internal void AcquireTracking(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return;
        lock (EvictionGate)
        {
            _activeTracking[filePath] = _activeTracking.TryGetValue(filePath, out var count) ? count + 1 : 1;
        }
    }

    /// <summary>释放一条存储跟踪引用；最后一个引用释放且无缓存条目时安全回收该路径的代际记录。</summary>
    internal void ReleaseTracking(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return;
        lock (EvictionGate)
        {
            if (!_activeTracking.TryGetValue(filePath, out var count)) return;
            if (count <= 1)
            {
                _activeTracking.Remove(filePath);
                TryReclaimEpochLocked(filePath);
            }
            else
            {
                _activeTracking[filePath] = count - 1;
            }
        }
    }

    /// <summary>以 <see cref="IDisposable"/> 生命周期持有一条存储跟踪引用。</summary>
    internal IDisposable TrackStorage(string filePath)
    {
        AcquireTracking(filePath);
        return new TrackingLease(this, filePath);
    }

    /// <summary>该路径当前是否有缓存条目或活动跟踪引用（冷路径判定，O(1)）。</summary>
    internal bool IsTracked(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return false;
        lock (EvictionGate) return IsTrackedLocked(filePath);
    }

    private sealed class TrackingLease(BitmapCacheStore store, string filePath) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                store.ReleaseTracking(filePath);
        }
    }

    private bool IsTrackedLocked(string filePath)
        => _activeTracking.ContainsKey(filePath) || HasAnyCacheEntryLocked(filePath);

    private bool HasAnyCacheEntryLocked(string filePath)
    {
        foreach (var sizeClass in SizeClasses)
        {
            if (_cache.ContainsKey(new BitmapCacheKey(filePath, sizeClass))) return true;
        }
        return false;
    }

    private void TryReclaimEpochLocked(string filePath)
    {
        if (IsTrackedLocked(filePath)) return;
        _storageEpochs.TryRemove(filePath, out _);
    }

    /// <summary>是否至少有一个缓存条目记录了内容修订（导出/分析取图前的缓存复核短路）。</summary>
    internal bool HasRecordedContentRevision(string filePath)
    {
        foreach (var sizeClass in SizeClasses)
        {
            if (_cache.TryGetValue(new BitmapCacheKey(filePath, sizeClass), out var item)
                && item.ContentRevision is not null)
                return true;
        }
        return false;
    }

    /// <summary>取指定图像实例在缓存条目上记录的修订（PhotoLoadSession 展示修订快照用）。</summary>
    internal StorageRevision? GetCachedContentRevision(string filePath, DecodedImage image)
    {
        foreach (var sizeClass in SizeClasses)
        {
            if (_cache.TryGetValue(new BitmapCacheKey(filePath, sizeClass), out var item)
                && ReferenceEquals(item.Image, image))
                return item.ContentRevision;
        }
        return null;
    }

    /// <summary>取指定路径各尺寸档缓存条目上记录的去重非空内容修订（热缓存/快速打开修订保护用）。</summary>
    internal IReadOnlyList<StorageRevision> GetRecordedContentRevisions(string filePath)
    {
        List<StorageRevision>? revisions = null;
        foreach (var sizeClass in SizeClasses)
        {
            if (!_cache.TryGetValue(new BitmapCacheKey(filePath, sizeClass), out var item)
                || item.ContentRevision is not { } revision)
                continue;
            if (revisions == null)
            {
                revisions = new List<StorageRevision>(SizeClasses.Length) { revision };
                continue;
            }
            bool duplicate = false;
            foreach (var existing in revisions)
            {
                if (existing == revision)
                {
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) revisions.Add(revision);
        }
        return revisions ?? (IReadOnlyList<StorageRevision>)Array.Empty<StorageRevision>();
    }

    /// <summary>推进存储身份像素代际并失效全部尺寸档（Thumb/Proxy/Full）在缓存中的条目。</summary>
    internal long InvalidateStorage(string filePath)
    {
        var removed = new List<(BitmapCacheKey Key, BitmapCacheItem Item)>();
        long epoch;
        lock (EvictionGate)
        {
            bool hadActiveTracking = _activeTracking.ContainsKey(filePath);
            bool hadCacheEntry = HasAnyCacheEntryLocked(filePath);
            if (!hadActiveTracking && !hadCacheEntry)
            {
                // 冷路径：不记录代际也不广播，避免目录刷新用未缓存路径撑大全局代际表。
                return 0;
            }

            foreach (var sizeClass in SizeClasses)
            {
                var key = new BitmapCacheKey(filePath, sizeClass);
                if (!_cache.TryRemove(key, out var item)) continue;
                NoteRemoved(item.SizeClass, item.Size);
                removed.Add((key, item));
            }

            epoch = Interlocked.Increment(ref _nextEpoch);
            if (hadActiveTracking)
            {
                _storageEpochs[filePath] = epoch;
            }
            else
            {
                // 仅缓存条目被淘汰且无活动监听方：代际号已用于本次广播，记录本身立即回收。
                TryReclaimEpochLocked(filePath);
            }
        }
        PublishRemoved(removed);
        RaiseStorageInvalidated(filePath, epoch);
        return epoch;
    }

    /// <summary>
    /// 本应用自身纯元数据写入后的修订刷新：只更新缓存条目的已观察修订，
    /// 不推进像素代际、不失效像素缓存（EXIF-05 自写豁免）。
    /// </summary>
    internal void RecordSelfMetadataWrite(string filePath, StorageRevision? newRevision)
    {
        lock (EvictionGate)
        {
            foreach (var sizeClass in Enum.GetValues<ImageSizeClass>())
            {
                if (!_cache.TryGetValue(new BitmapCacheKey(filePath, sizeClass), out var item)) continue;
                item.SelfWriteBaseRevision ??= item.ContentRevision;
                item.ContentRevision = newRevision;
            }
        }
    }

    /// <summary>条目记录的修订与当前修订是否兼容；任一侧缺失时放行（兼容合成/非磁盘条目）。</summary>
    internal static bool IsRevisionCompatible(BitmapCacheItem item, StorageRevision? currentRevision, TimeSpan tolerance)
    {
        if (item.ContentRevision is not { } recorded || currentRevision is not { } current) return true;
        if (recorded.Matches(current, tolerance)) return true;
        return item.SelfWriteBaseRevision is { } selfWriteBase && selfWriteBase.Matches(current, tolerance);
    }

    /// <summary>仅查缓存（不触发解码）;命中更新 LRU 访问时间，不新增租约。</summary>
    internal DecodedImage? TryGetCached(
        string filePath, ImageSizeClass sizeClass, StorageRevision? currentRevision = null, TimeSpan tolerance = default)
    {
        if (!_cache.TryGetValue(new BitmapCacheKey(filePath, sizeClass), out var item)) return null;
        if (IsRevisionStale(item, filePath, currentRevision, tolerance)) return null;
        item.UpdateAccessTime();
        return item.Image;
    }

    /// <summary>
    /// 代理请求的无副作用复用查询：按代理复用规则只查 Proxy 与 Full 档，不刷新访问时间、不取租约。
    /// </summary>
    internal bool HasReusableProxy(
        string filePath, DecodeSizeHint hint, PixelEncoding requiredEncoding,
        StorageRevision? currentRevision = null, TimeSpan tolerance = default)
    {
        if (hint.ToDecodeTarget().IsFull) return false;
        if (_cache.TryGetValue(new BitmapCacheKey(filePath, ImageSizeClass.Proxy), out var proxyItem))
        {
            if (IsRevisionStale(proxyItem, filePath, currentRevision, tolerance)) return false;
            if (Reusable(proxyItem.Image, hint, requiredEncoding)) return true;
        }
        if (_cache.TryGetValue(new BitmapCacheKey(filePath, ImageSizeClass.Full), out var fullItem))
        {
            if (IsRevisionStale(fullItem, filePath, currentRevision, tolerance)) return false;
            return Reusable(fullItem.Image, hint, requiredEncoding);
        }
        return false;
    }

    /// <summary>代理请求：先查 Proxy 档，再借同身份的 Full 档（均要求长边足够且保真度不低于本次代理编码）。</summary>
    internal DecodedImage? TryAcquireProxy(
        string filePath, DecodeSizeHint hint, PixelEncoding requiredEncoding,
        StorageRevision? currentRevision = null, TimeSpan tolerance = default)
        => TryAcquireReusable(
                new BitmapCacheKey(filePath, ImageSizeClass.Proxy), hint, requiredEncoding, currentRevision, tolerance)
            ?? TryAcquireReusable(
                new BitmapCacheKey(filePath, ImageSizeClass.Full), hint, requiredEncoding, currentRevision, tolerance);

    /// <summary>Full 请求：先查 Full 档，再借已达源分辨率的代理档产物。</summary>
    internal DecodedImage? TryAcquireFullFor(
        string filePath, PixelEncoding requiredEncoding,
        StorageRevision? currentRevision = null, TimeSpan tolerance = default)
        => TryAcquireFull(filePath, currentRevision, tolerance)
            ?? TryAcquireSourceResolutionProxy(filePath, requiredEncoding, currentRevision, tolerance);

    /// <summary>Full 档直接命中：携调用方租约取出并刷新访问时间。</summary>
    internal DecodedImage? TryAcquireFull(
        string filePath, StorageRevision? currentRevision = null, TimeSpan tolerance = default)
    {
        var key = new BitmapCacheKey(filePath, ImageSizeClass.Full);
        if (!_cache.TryGetValue(key, out var item)) return null;
        if (IsRevisionStale(item, filePath, currentRevision, tolerance)) return null;
        if (!item.Image.TryAcquire()) return null;
        item.UpdateAccessTime();
        return item.Image;
    }

    /// <summary>按档取任意产物（先 Full 后 Proxy），供存储不可用期间的离线命中。</summary>
    internal DecodedImage? TryAcquireOffline(string filePath)
    {
        return TryAcquireAny(ImageSizeClass.Full) ?? TryAcquireAny(ImageSizeClass.Proxy);

        DecodedImage? TryAcquireAny(ImageSizeClass sizeClass)
        {
            var key = new BitmapCacheKey(filePath, sizeClass);
            if (!_cache.TryGetValue(key, out var item) || !item.Image.TryAcquire()) return null;
            item.UpdateAccessTime();
            return item.Image;
        }
    }

    /// <summary>条目满足本次代理目标与保真度需求时携租约取出并刷新访问时间，否则返回 null。</summary>
    private DecodedImage? TryAcquireReusable(
        BitmapCacheKey key, DecodeSizeHint hint, PixelEncoding requiredEncoding,
        StorageRevision? currentRevision, TimeSpan tolerance)
    {
        if (!_cache.TryGetValue(key, out var item)) return null;
        if (IsRevisionStale(item, key.Path, currentRevision, tolerance)) return null;
        if (!Reusable(item.Image, hint, requiredEncoding) || !item.Image.TryAcquire()) return null;
        item.UpdateAccessTime();
        return item.Image;
    }

    /// <summary>Full 请求复用代理档已达源分辨率且编码可用的产物，只借原实例并刷新访问时间。</summary>
    internal DecodedImage? TryAcquireSourceResolutionProxy(
        string filePath, PixelEncoding requiredEncoding,
        StorageRevision? currentRevision = null, TimeSpan tolerance = default)
    {
        var key = new BitmapCacheKey(filePath, ImageSizeClass.Proxy);
        if (!_cache.TryGetValue(key, out var item)) return null;
        if (IsRevisionStale(item, filePath, currentRevision, tolerance)) return null;
        if (!IsSourceResolution(item.Image) || !ReusableAsFull(item.Image.Encoding, requiredEncoding)
            || !item.Image.TryAcquire())
            return null;
        item.UpdateAccessTime();
        return item.Image;
    }

    /// <summary>条目内容修订与当前修订不兼容时按存储身份失效全部尺寸档并返回 true。</summary>
    private bool IsRevisionStale(
        BitmapCacheItem item, string filePath, StorageRevision? currentRevision, TimeSpan tolerance)
    {
        if (IsRevisionCompatible(item, currentRevision, tolerance)) return false;
        InvalidateStorage(filePath);
        return true;
    }

    private void RaiseStorageInvalidated(string filePath, long epoch)
    {
        var handler = StorageInvalidated;
        if (handler == null) return;
        foreach (var target in handler.GetInvocationList())
        {
            try
            {
                ((Action<string, long>)target)(filePath, epoch);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "StorageInvalidated subscriber failed");
            }
        }
    }

    /// <summary>
    /// 写入代理档：新产物与同档旧产物按 <see cref="Supersedes"/> 比较，未占优时归还新产物租约并返回已有条目。
    /// 返回的实例可能仍是缓存持有的那份（调用方按展示链路口径再取调用方租约），<paramref name="inserted"/>
    /// 为 false 表示本次产物未入库（不发布新增事件、不触发后续清理）。
    /// </summary>
    internal DecodedImage StoreProxy(
        string filePath, DecodedImage image, out bool inserted,
        long? expectedEpoch = null, StorageRevision? contentRevision = null)
    {
        var key = new BitmapCacheKey(filePath, ImageSizeClass.Proxy);
        var replacement = new BitmapCacheItem(image, filePath, ImageSizeClass.Proxy, contentRevision);
        bool added = true;
        bool staleEpoch = false;
        DecodedImage result = image;
        BitmapCacheItem? replaced = null;
        lock (EvictionGate)
        {
            if (expectedEpoch.HasValue && GetStorageEpoch(filePath) != expectedEpoch.Value)
            {
                added = false;
                staleEpoch = true;
            }
            else
            {
                while (true)
                {
                    if (_cache.TryGetValue(key, out var old))
                    {
                        // 同路径不同目标尺寸/编码可并发：小的或低保真度的代理不得降级已有产物，也不能覆盖时遗失缓存租约。
                        if (!Supersedes(image, old.Image))
                        {
                            added = false;
                            result = old.Image;
                            break;
                        }
                        if (!_cache.TryUpdate(key, replacement, old)) continue;
                        NoteReplaced(old.SizeClass, old.Size, replacement.Size);
                        replaced = old;
                        break;
                    }
                    if (_cache.TryAdd(key, replacement))
                    {
                        NoteAdded(replacement.SizeClass, replacement.Size);
                        break;
                    }
                }
            }
        }
        if (!added) image.Release();
        replaced?.Image.Release();
        inserted = added && !staleEpoch;
        if (inserted) PublishAdded(filePath, ImageSizeClass.Proxy);
        return result;
    }

    /// <summary>写入 Full 档：同键若有并发收尾的旧条目则原子替换并归还旧条目的缓存租约；旧代际产物不入库。</summary>
    internal bool StoreFull(
        string filePath, DecodedImage image,
        long? expectedEpoch = null, StorageRevision? contentRevision = null)
    {
        var key = new BitmapCacheKey(filePath, ImageSizeClass.Full);
        var replacement = new BitmapCacheItem(image, filePath, ImageSizeClass.Full, contentRevision);
        BitmapCacheItem? replaced = null;
        lock (EvictionGate)
        {
            if (expectedEpoch.HasValue && GetStorageEpoch(filePath) != expectedEpoch.Value)
            {
                image.Release();
                return false;
            }
            while (true)
            {
                if (_cache.TryGetValue(key, out var old))
                {
                    if (!_cache.TryUpdate(key, replacement, old)) continue;
                    NoteReplaced(old.SizeClass, old.Size, replacement.Size);
                    replaced = old;
                    break;
                }
                if (_cache.TryAdd(key, replacement))
                {
                    NoteAdded(replacement.SizeClass, replacement.Size);
                    break;
                }
            }
        }
        replaced?.Image.Release();
        PublishAdded(filePath, ImageSizeClass.Full);
        return true;
    }

    /// <summary>写入缩略图分区（原子替换同键旧条目，旧条目的缓存租约恰好归还一次）；旧代际产物不入库。</summary>
    internal bool StoreThumbnail(
        string filePath, DecodedImage image,
        long? expectedEpoch = null, StorageRevision? contentRevision = null)
    {
        var key = new BitmapCacheKey(filePath, ImageSizeClass.Thumb);
        var replacement = new BitmapCacheItem(image, filePath, ImageSizeClass.Thumb, contentRevision);
        BitmapCacheItem? replaced = null;
        lock (EvictionGate)
        {
            if (expectedEpoch.HasValue && GetStorageEpoch(filePath) != expectedEpoch.Value)
            {
                image.Release();
                return false;
            }
            while (true)
            {
                if (_cache.TryGetValue(key, out var old))
                {
                    if (!_cache.TryUpdate(key, replacement, old)) continue;
                    NoteReplaced(old.SizeClass, old.Size, replacement.Size);
                    replaced = old;
                    break;
                }
                if (_cache.TryAdd(key, replacement))
                {
                    NoteAdded(replacement.SizeClass, replacement.Size);
                    break;
                }
            }
        }
        replaced?.Image.Release();
        PublishAdded(filePath, ImageSizeClass.Thumb);
        return true;
    }

    /// <summary>移除指定路径某一档的缓存项(不存在则空操作)。</summary>
    internal void Remove(string filePath, ImageSizeClass sizeClass)
    {
        var key = new BitmapCacheKey(filePath, sizeClass);
        if (!TryRemove(key, out var item)) return;
        PublishRemoved([(key, item)]);
    }

    /// <summary>清空缩略图分区(文件夹切换时整批释放,不依赖 LRU 淘汰与 finalizer)。</summary>
    internal void ClearThumbnailClass()
        => Evict(_cache.ToList().Where(kv => kv.Key.Class == ImageSizeClass.Thumb));

    /// <summary>清空所有缓存(全部尺寸档)。</summary>
    internal void ClearAll()
    {
        lock (EvictionGate)
        {
            try
            {
                // 逐项走 TryRemove：与并发写入/淘汰竞争时只有真正移除成功的条目会归还租约，
                // 不会出现“先快照 Clear 再统一释放”导致的重复归还。
                Evict(_cache.ToList());
                Log.LogDebug("Cache cleared");
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Failed to clear cache");
            }
        }
    }

    /// <summary>原子移除单个条目（批量淘汰路径先收集再统一发布）。</summary>
    internal bool TryRemove(BitmapCacheKey key, out BitmapCacheItem item)
    {
        lock (EvictionGate)
        {
            if (!_cache.TryRemove(key, out item!)) return false;
            NoteRemoved(item.SizeClass, item.Size);
            TryReclaimEpochLocked(key.Path);
            return true;
        }
    }

    /// <summary>按淘汰键移除:UI 线程发事件,租约直接归还。</summary>
    internal void Evict(IEnumerable<KeyValuePair<BitmapCacheKey, BitmapCacheItem>> range)
    {
        var removed = new List<(BitmapCacheKey Key, BitmapCacheItem Item)>();
        foreach (var kv in range)
        {
            if (TryRemove(kv.Key, out var item))
                removed.Add((kv.Key, item));
        }
        PublishRemoved(removed);
    }

    /// <summary>发布一批已从字典移除的条目:UI 线程发事件,租约直接归还(纯托管,不回 UI 线程)。</summary>
    internal void PublishRemoved(List<(BitmapCacheKey Key, BitmapCacheItem Item)> removed)
    {
        if (removed.Count == 0) return;
        try
        {
            UiDispatcher.Post(() =>
            {
                foreach (var (key, _) in removed)
                    CacheStatusChanged?.Invoke(key.Path, key.Class, false);
            });
        }
        finally
        {
            // 已从字典移除的租约无论事件投递是否成功都必须归还，否则这张缓存项永远回不了池。
            foreach (var (_, item) in removed)
                item.Image.Release();
        }
    }

    private void PublishAdded(string filePath, ImageSizeClass sizeClass)
        => UiDispatcher.Post(() => CacheStatusChanged?.Invoke(filePath, sizeClass, true));

    /// <summary>
    /// 验收注入：绕过编码协商与准入把合成产物直接放进指定档。
    /// 供 CoreContractCheck 构造默认策略无法产出的缓存状态（Bgra32 条目、压力修剪排名）。
    /// </summary>
    internal void InjectEntryForTest(string filePath, ImageSizeClass sizeClass, DecodedImage image)
    {
        var key = new BitmapCacheKey(filePath, sizeClass);
        var replacement = new BitmapCacheItem(image, filePath, sizeClass);
        lock (EvictionGate)
        {
            if (_cache.TryGetValue(key, out var old))
            {
                _cache[key] = replacement;
                NoteReplaced(old.SizeClass, old.Size, replacement.Size);
            }
            else
            {
                _cache[key] = replacement;
                NoteAdded(replacement.SizeClass, replacement.Size);
            }
        }
    }

    private void NoteAdded(ImageSizeClass sizeClass, long size)
    {
        if (sizeClass == ImageSizeClass.Thumb)
        {
            Interlocked.Increment(ref _thumbCount);
            Interlocked.Add(ref _thumbSize, size);
        }
        else
        {
            Interlocked.Increment(ref _fullCount);
            Interlocked.Add(ref _fullSize, size);
        }
    }

    private void NoteRemoved(ImageSizeClass sizeClass, long size)
    {
        if (sizeClass == ImageSizeClass.Thumb)
        {
            Interlocked.Decrement(ref _thumbCount);
            Interlocked.Add(ref _thumbSize, -size);
        }
        else
        {
            Interlocked.Decrement(ref _fullCount);
            Interlocked.Add(ref _fullSize, -size);
        }
    }

    private void NoteReplaced(ImageSizeClass sizeClass, long oldSize, long newSize)
    {
        long delta = newSize - oldSize;
        if (delta == 0) return;
        if (sizeClass == ImageSizeClass.Thumb)
            Interlocked.Add(ref _thumbSize, delta);
        else
            Interlocked.Add(ref _fullSize, delta);
    }

    /// <summary>
    /// 已有产物是否足以满足本次代理请求：按本次目标的显示朝向解析所需长边（允许 ±1px 平台取整容差），
    /// 或产物已达源分辨率（解码器不放大）；且编码保真度不低于需求。
    /// </summary>
    internal static bool Reusable(DecodedImage candidate, DecodeSizeHint hint, PixelEncoding requiredEncoding)
    {
        if (hint.Class != ImageSizeClass.Proxy)
            return FidelityAtLeast(candidate.Encoding, requiredEncoding);

        var expected = hint.ToDecodeTarget()
            .ResolveMaxLongEdge(candidate.SourceWidth, candidate.SourceHeight, candidate.Orientation);
        bool sourceResolution = IsSourceResolution(candidate);
        // 平台缩放在长边/短边上可能只差 1px，不能因取整反复重解。
        bool sizeOk = expected is not { } edge
            ? sourceResolution
            : sourceResolution || Math.Max(candidate.Width, candidate.Height) >= edge - 1;
        return sizeOk && FidelityAtLeast(candidate.Encoding, requiredEncoding);
    }

    /// <summary>产物是否实际已达源分辨率：源尺寸已知且图像长短边分别不小于源长短边（两维都验）。</summary>
    internal static bool IsSourceResolution(DecodedImage image)
        => image.SourceWidth > 0 && image.SourceHeight > 0
            && Math.Max(image.Width, image.Height) >= Math.Max(image.SourceWidth, image.SourceHeight)
            && Math.Min(image.Width, image.Height) >= Math.Min(image.SourceWidth, image.SourceHeight);

    /// <summary>
    /// 编码保真度是否达标：解码器不放大，产物长边由源决定，故<strong>不复核长边</strong>——只复核编码，
    /// 免得源本身小于代理目标时把正确产物误判为不合格并反复重解码。
    /// </summary>
    internal static bool FidelityAtLeast(PixelEncoding actual, PixelEncoding required)
        => DecodedImage.PresentationFidelity(actual) >= DecodedImage.PresentationFidelity(required);

    /// <summary>
    /// 新产物是否应当取代缓存中的旧产物：长边更大，或长边相同而编码保真度更高。
    /// 任一项都不占优时保留旧产物（含"旧产物保真度更高"的情形），避免压力反复时来回重解码。
    /// </summary>
    internal static bool Supersedes(DecodedImage candidate, DecodedImage existing)
    {
        int candidateLongEdge = Math.Max(candidate.Width, candidate.Height);
        int existingLongEdge = Math.Max(existing.Width, existing.Height);
        if (candidateLongEdge != existingLongEdge) return candidateLongEdge > existingLongEdge;
        return DecodedImage.PresentationFidelity(candidate.Encoding) > DecodedImage.PresentationFidelity(existing.Encoding);
    }

    /// <summary>
    /// 跨档当 Full 用的编码判据：注入策略后候选必须是 F16/8 位展示编码再比保真度；
    /// 8 位互操作编码要求完全相同，不按通道布局猜保真度。
    /// </summary>
    internal static bool ReusableAsFull(PixelEncoding candidate, PixelEncoding required)
        => required switch
        {
            PixelEncoding.Bgra32 or PixelEncoding.Rgb24 => candidate == required,
            _ when candidate is PixelEncoding.Rgba8 or PixelEncoding.RgbaF16 => FidelityAtLeast(candidate, required),
            _ => false,
        };
}
