using System.Collections.Generic;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 分析栏派生结果缓存:按指纹 LRU 缓存"读库 + 派生层现算"的全部产物 — 4 张诊断位图 + ShakeField + 判定文字 +
/// patch tokens(供 cosine 切参考点)+ aspect/CV 尺寸。命中即可让分析栏直接 UI swap,不再走 SVD/锐度/抖动场重算。
///
/// 由两条路径填充:
/// 1. 分析栏宿主切图 miss 后现算入缓存(主路径)。
/// 2. <see cref="PhotoViewer.Core.Image.BitmapPrefetcher"/> 预取邻居位图时顺手预热(预热路径)。
///
/// 容量按指纹计算,LRU 淘汰。**淘汰不主动 Dispose 位图** —— 32×32 BGRA 图像为纯托管 byte[](DecodedImage),
/// GC 兜底回收;相对地,我们换来"VM/Prefetcher 并发 TryGet/Put 不会出现 use-after-dispose"的简单语义。
///
/// 另有按文件路径键的**即时计算缓存**(增强预览联动 / 未提取回退的产物):
/// - 与指纹缓存同 Entry 形状、同"不主动 Dispose"语义,但不走 LRU — 生命周期跟随主图缓存:
///   静态构造挂 <see cref="BitmapLoader.CacheStatusChanged"/>,主图位图被淘汰 / 清空时同步移除该路径
///   (含增强变体)的即时缓存项。即时计算依赖已解码主图,故项数天然受主图缓存容量约束。
/// - key 同时包含增强变体与启用的 DINO/CV 能力；项内只保留成功现算侧，不混入只读基线或失败状态。
///
/// 特征库重置事件通过 <see cref="InvalidateAll"/> 整体清空(指纹缓存与即时缓存一并清,
/// 仍只清引用,不 Dispose)。
/// </summary>
public static class AnalysisResultCache
{
    /// <summary>缓存项最大数量;每项约 16 KB(派生位图) + 1.5 MB(patch tokens) ≈ 1.5 MB,32 项 ≈ 50 MB。</summary>
    private const int Capacity = 32;

    /// <summary>
    /// 一次切图后,分析栏需要消费的全部派生数据(只读快照)。位图归本 Entry 持有 — 调用方仅作展示用,不要 Dispose。
    /// </summary>
    public sealed class Entry
    {
        /// <summary>主图原始长宽比(宽/高);未入库视 1。</summary>
        public double AspectRatio { get; init; } = 1.0;

        /// <summary>PCA-RGB(DINO patch token 前 3 主成分),null 表示未提取 patch。</summary>
        public DecodedImage? PcaBmp { get; init; }

        /// <summary>默认中心参考点(16,16)的 cosine 热力图,null 表示未提取 patch。</summary>
        public DecodedImage? CenterCosineBmp { get; init; }

        /// <summary>锐度图,null 表示未提取 CV。</summary>
        public DecodedImage? SharpnessBmp { get; init; }

        /// <summary>抖动矢量场结构,null 表示未提取 CV。</summary>
        public ShakeField? ShakeField { get; init; }

        /// <summary>抖动判定结论，按当前语言实时格式化为 <see cref="ShakeLabel"/>。</summary>
        public ShakeVerdict? ShakeVerdict { get; init; }

        /// <summary>抖动判定文字("抖动拖影 / 平移抖动 / …")，按当前语言动态解析。</summary>
        public string ShakeLabel => ShakeVerdict is { } verdict
            ? ShakeClassifier.FormatLabel(verdict)
            : Strings.Analysis.TileShake;

        /// <summary>patch token(1024×384),null 表示未提取;用于 cosine 切参考点时重算。</summary>
        public float[]? Patches { get; init; }
    }

    private static readonly object _lock = new();
    private static readonly LinkedList<KeyValuePair<string, Entry>> _order = new();
    private static readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Entry>>> _index = new();

    /// <summary>缓存代际，每次全量失效递增；回填方携带捕获值，锁内不一致即丢弃。</summary>
    private static long _cacheEpoch;

    /// <summary>取得当前缓存代际；读取/计算任务在开始前捕获，回填时校验。</summary>
    internal static long CaptureEpoch()
    {
        lock (_lock) return _cacheEpoch;
    }

    /// <summary>增强变体的即时缓存 key 后缀。</summary>
    private const string EnhancedSuffix = "#enhanced";

    /// <summary>即时计算缓存(文件路径键,含增强变体);生命周期跟随主图缓存,不走 LRU。</summary>
    private static readonly Dictionary<string, Entry> _immediate = new(System.StringComparer.Ordinal);

    /// <summary>即时缓存按基础存储路径的二级索引：按路径失效 O(1)，无需全键扫描。</summary>
    private static readonly Dictionary<string, HashSet<string>> _immediateByPath = new(System.StringComparer.Ordinal);

    // 跟踪引用的获取/释放必须在 _lock 外执行（BitmapLoader 缓存闸可能同步回调本类），
    // 用单消费者操作队列保证同一路径的获取/释放顺序且不与 _lock 形成锁序反转。
    private static readonly Queue<(string Path, bool Acquire)> _trackingOperations = new();
    private static bool _drainingTrackingOperations;

    /// <summary>挂主图缓存失效事件:主图位图(Full 档)被淘汰 / 清空时,同步移除该路径(含增强变体)的即时缓存项。</summary>
    static AnalysisResultCache()
    {
        PhotoDatabase.DatabaseReset += InvalidateAll;
        MemoryGovernor.Register(new CacheMemoryClient());

        BitmapLoader.CacheStatusChanged += (path, cls, inCache) =>
        {
            if (inCache || cls != ImageSizeClass.Full) return;
            RemoveImmediateForPath(path);
        };
        BitmapLoader.StorageInvalidated += (path, _) => RemoveImmediateForPath(path);
    }

    /// <summary>即时缓存路径索引条目数（验收断言用）。</summary>
    internal static int ImmediatePathIndexCountForTest
    {
        get { lock (_lock) return _immediateByPath.Count; }
    }

    /// <summary>从即时缓存键还原基础存储路径：即使文件名自身含 '#' 也按末尾追加后缀定位。</summary>
    private static string? BasePathOfImmediateKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        const string dinoMarker = "#dino=";
        int dinoIndex = key.LastIndexOf(dinoMarker, StringComparison.Ordinal);
        if (dinoIndex < 0) return key;
        if (dinoIndex == 0) return null;
        const string enhancedDinoMarker = "#enhanced#dino=";
        int enhancedDinoIndex = key.LastIndexOf(enhancedDinoMarker, StringComparison.Ordinal);
        if (enhancedDinoIndex >= 0
            && enhancedDinoIndex + EnhancedSuffix.Length == dinoIndex)
        {
            return enhancedDinoIndex == 0 ? null : key.Substring(0, enhancedDinoIndex);
        }
        return key.Substring(0, dinoIndex);
    }

    private static bool EnqueueTrackingOperationLocked(string path, bool acquire)
    {
        _trackingOperations.Enqueue((path, acquire));
        if (_drainingTrackingOperations) return false;
        _drainingTrackingOperations = true;
        return true;
    }

    private static void DrainTrackingOperations()
    {
        while (true)
        {
            (string Path, bool Acquire) operation;
            lock (_lock)
            {
                if (_trackingOperations.Count == 0)
                {
                    _drainingTrackingOperations = false;
                    return;
                }
                operation = _trackingOperations.Dequeue();
            }
            if (operation.Acquire)
                BitmapLoader.AcquireStorageTracking(operation.Path);
            else
                BitmapLoader.ReleaseStorageTracking(operation.Path);
        }
    }

    private static void RemoveImmediateForPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        bool drain;
        lock (_lock)
        {
            if (!_immediateByPath.Remove(path, out var keys)) return;
            foreach (var key in keys) _immediate.Remove(key);
            drain = EnqueueTrackingOperationLocked(path, acquire: false);
        }
        if (drain) DrainTrackingOperations();
    }

    /// <summary>即时缓存 key 按增强状态与本次实际计算的 DINO/CV 能力区分。</summary>
    public static string ImmediateKey(string filePath, bool enhanced, bool dino, bool cv) =>
        filePath + (enhanced ? EnhancedSuffix : "") + $"#dino={(dino ? 1 : 0)};cv={(cv ? 1 : 0)}";

    /// <summary>查询即时缓存(增强预览联动 / 未提取回退的产物);miss 返回 null。</summary>
    public static Entry? TryGetImmediate(string key)
    {
        lock (_lock)
        {
            return _immediate.TryGetValue(key, out var entry) ? entry : null;
        }
    }

    /// <summary>写入即时缓存;同 key 覆盖,位图引用沉默丢弃(GC 兜底,与指纹缓存同语义)。</summary>
    public static void PutImmediate(string key, Entry entry)
        => PutImmediate(key, entry, CaptureEpoch());

    /// <summary>
    /// 写入即时缓存,并确认缓存代际仍是 <paramref name="capturedEpoch"/>；
    /// 计算期间发生全量失效时丢弃结果，避免清库瞬间回填旧数据。
    /// </summary>
    public static void PutImmediate(string key, Entry entry, long capturedEpoch)
    {
        if (string.IsNullOrEmpty(key) || entry == null) return;
        bool drain;
        lock (_lock)
        {
            if (_cacheEpoch != capturedEpoch) return;
            _immediate[key] = entry;
            var basePath = BasePathOfImmediateKey(key);
            if (basePath == null) return;
            if (!_immediateByPath.TryGetValue(basePath, out var keys))
            {
                keys = new HashSet<string>(StringComparer.Ordinal);
                _immediateByPath[basePath] = keys;
                drain = EnqueueTrackingOperationLocked(basePath, acquire: true);
            }
            else
            {
                drain = false;
            }
            keys.Add(key);
        }
        if (drain) DrainTrackingOperations();
    }

    /// <summary>
    /// 查询缓存;命中则把项提到 LRU 头部并返回。
    /// </summary>
    /// <param name="fingerprint">指纹,空字符串视为 miss。</param>
    /// <returns>命中的项;miss 返回 null。</returns>
    public static Entry? TryGet(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return null;
        lock (_lock)
        {
            if (!_index.TryGetValue(fingerprint, out var node)) return null;
            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Value;
        }
    }

    /// <summary>
    /// 写入缓存;同 key 已存在则覆盖,超出容量则淘汰最久未访问项。位图引用沉默丢弃,GC 兜底回收。
    /// </summary>
    public static void Put(string fingerprint, Entry entry)
        => Put(fingerprint, entry, CaptureEpoch());

    /// <summary>
    /// 写入缓存,并确认缓存代际仍是 <paramref name="capturedEpoch"/>；
    /// 计算期间发生全量失效时丢弃结果，避免清库瞬间回填旧数据。
    /// </summary>
    public static void Put(string fingerprint, Entry entry, long capturedEpoch)
    {
        if (string.IsNullOrEmpty(fingerprint) || entry == null) return;

        lock (_lock)
        {
            if (_cacheEpoch != capturedEpoch) return;

            if (_index.TryGetValue(fingerprint, out var existing))
            {
                _order.Remove(existing);
                _index.Remove(fingerprint);
            }

            var node = new LinkedListNode<KeyValuePair<string, Entry>>(
                new KeyValuePair<string, Entry>(fingerprint, entry));
            _order.AddFirst(node);
            _index[fingerprint] = node;

            while (_order.Count > Capacity)
            {
                var tail = _order.Last!;
                _order.RemoveLast();
                _index.Remove(tail.Value.Key);
            }
        }
    }

    /// <summary>
    /// 清空全部缓存项(指纹缓存与即时缓存);由特征库重置事件调用。仅清引用,不 Dispose。
    /// </summary>
    public static void InvalidateAll()
    {
        bool drain = false;
        lock (_lock)
        {
            _cacheEpoch++;
            _order.Clear();
            _index.Clear();
            _immediate.Clear();
            foreach (var path in _immediateByPath.Keys)
            {
                if (EnqueueTrackingOperationLocked(path, acquire: false)) drain = true;
            }
            _immediateByPath.Clear();
        }
        if (drain) DrainTrackingOperations();
    }

    /// <summary>
    /// 作废单个指纹的派生层缓存。特征入库后必须调用：入库前算出的空 entry（"未提取"）会被缓存住，
    /// 不作废的话分析栏即使重新路由也只会再贴一次旧结果。只清引用，不 Dispose（与整体清空同语义）。
    /// </summary>
    /// <param name="fingerprint">指纹；空值忽略。</param>
    public static void Invalidate(string? fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return;
        lock (_lock)
        {
            if (!_index.Remove(fingerprint, out var node)) return;
            _order.Remove(node);
        }
    }

    // ---- 统一内存管控 ----

    /// <summary>内存客户端:指纹 LRU 与即时缓存合计占用;Warning 起整体清空(派生数据可随时现算重建)。</summary>
    private sealed class CacheMemoryClient : IMemoryClient
    {
        // 每项 ≈ 16KB 派生位图 + 1.5MB patch tokens(见类头注释)
        private const long EstimatedEntryBytes = 3L * 1024 * 1024 / 2;
        public string Name => "AnalysisResultCache";
        public long FootprintBytes
        {
            get { lock (_lock) return (_index.Count + _immediate.Count) * EstimatedEntryBytes; }
        }
        public void Trim(PressureLevel level)
        {
            if (level >= PressureLevel.Warning) InvalidateAll();
        }
    }
}
