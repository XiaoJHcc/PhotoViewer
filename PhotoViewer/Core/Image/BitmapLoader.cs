using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 图片缓存服务（静态门面）。
/// 稳定对外入口与组合转发：存储分区、统一键与跨档复用由 <see cref="BitmapCacheStore"/> 承接，
/// 有效容量、保留排名与淘汰由 <see cref="BitmapEvictionPolicy"/> 承接，在途去重与票面提权由
/// <see cref="InflightDecodeCoordinator"/> 承接，批量分析取图由 <see cref="AnalysisImageFacade"/> 承接。
/// 缓存键 = (存储身份 StorageId, 尺寸档):缩略图/代理图/全分辨率同驻统一缓存，
/// 缩略图分区有独立张数/字节上限,淘汰保留排名按存储身份对所有档生效。主分区上限由实测预算推导,
/// 排名外的条目先走,当前图不因容量被淘汰。
/// 每档至多一条条目：**像素编码不进缓存键**——同一 (存储身份, 尺寸档) 只保留最新一次解码产物，
/// 编码变化按"长边足够且保真度不低于需求"复用，否则原地替换。
/// **跨档复用只借原实例**：双向命中都返回该产物并沿用它自己的缓存租约，不复制像素、不为对方档位另建条目。
/// </summary>
public static class BitmapLoader
{
    private static readonly ILogger Log = AppLog.For(typeof(BitmapLoader));

    private static IPresentationImageDecoder? _presentationDecoder;
    private static IPresentationEncodingPolicy? _encodingPolicy;

    /// <summary>当前注入的展示解码器；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IPresentationImageDecoder? PresentationDecoderOrNull => _presentationDecoder;

    /// <summary>当前注入的展示编码策略；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IPresentationEncodingPolicy? EncodingPolicyOrNull => _encodingPolicy;

    private static readonly BitmapCacheStore Store = new();
    private static readonly BitmapEvictionPolicy Eviction = new(Store);
    private static readonly InflightDecodeCoordinator Decode =
        new(Store, Eviction, () => _presentationDecoder, () => _encodingPolicy);
    private static readonly AnalysisImageFacade Analysis = new(Store, Eviction, Decode);

    /// <summary>
    /// 指定尺寸档在当下压力下协商的展示编码每像素字节数，用于准入估算与设置页预算提示；
    /// 未注入展示解码器时保留原透明度口径。
    /// </summary>
    /// <param name="sizeClass">尺寸档。</param>
    public static int PresentationBytesPerPixelFor(ImageSizeClass sizeClass) => _presentationDecoder == null
        ? 4
        : DecodedImage.BytesPerPixel(Decode.EncodingFor(sizeClass));

    /// <summary>
    /// 当前 Full 档展示编码（按当下压力协商）的每像素字节数，用于准入估算与设置页预算提示；
    /// 未注入展示解码器时保留原透明度口径。
    /// </summary>
    public static int PresentationBytesPerPixel => PresentationBytesPerPixelFor(ImageSizeClass.Full);

    /// <summary>
    /// 代理档在 Normal 压力下的展示编码每像素字节数，用于设置页按适屏尺寸估算可缓存张数；
    /// 未注入展示解码器时保留原透明度口径。
    /// </summary>
    public static int ProxyBytesPerPixel => _presentationDecoder == null
        ? 4
        : DecodedImage.BytesPerPixel(Decode.EncodingFor(ImageSizeClass.Proxy, PressureLevel.Normal));

    /// <summary>
    /// Full 档在 Normal 压力下的展示编码每像素字节数（设备能力估算用）。
    /// 与 <see cref="PresentationBytesPerPixel"/> 不同：不随当前压力变化，否则估算会随内存压力漂移。
    /// 未注入展示解码器时保留原透明度口径。
    /// </summary>
    public static int NormalFullBytesPerPixel => _presentationDecoder == null
        ? 4
        : DecodedImage.BytesPerPixel(Decode.EncodingFor(ImageSizeClass.Full, PressureLevel.Normal));

    /// <summary>启动期注入原生主图解码器与编码协商策略；禁止在已开始解码后更换解释口径。</summary>
    /// <param name="decoder">平台展示解码器。</param>
    /// <param name="policy">展示编码协商策略。</param>
    public static void InitializePresentationDecoder(IPresentationImageDecoder decoder, IPresentationEncodingPolicy policy)
    {
        if (!Store.IsEmpty || !Decode.IsEmpty)
            throw new InvalidOperationException("主图解码器必须在加载前注入");
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(policy);
        // 两槽整体过闸：任一被冻结拒绝时都不留下只换了一半的解释口径。
        if (!PlatformFreezeGate.GuardReplaceAll(
                ("PresentationDecoder", _presentationDecoder, decoder),
                ("PresentationEncodingPolicy", _encodingPolicy, policy)))
        {
            return;
        }

        _presentationDecoder = decoder;
        _encodingPolicy = policy;
        ThumbnailService.InitializeMissingPreviewDecoder(decoder);
    }

    /// <summary>
    /// 注入的展示解码器若支持低分辨率顶替预览（STATE-01）则返回该能力，否则为 null。
    /// 未注入解码器或平台不实现时为 null，加载会话保持黑屏加载，行为与引入顶替前一致。
    /// </summary>
    public static IQuickPreviewDecoder? QuickPreviewDecoder => _presentationDecoder as IQuickPreviewDecoder;

    /// <summary>缓存状态变化事件:(路径, 尺寸档, 是否在缓存中)，在 UI 线程派发。</summary>
    public static event Action<string, ImageSizeClass, bool>? CacheStatusChanged
    {
        add => Store.CacheStatusChanged += value;
        remove => Store.CacheStatusChanged -= value;
    }

    /// <summary>
    /// 最大缓存图片数量（自动口径下不生效，见 <see cref="EffectiveCacheCount"/>）
    /// </summary>
    public static int MaxCacheCount
    {
        get => Eviction.MaxCacheCount;
        set => Eviction.MaxCacheCount = value;
    }

    /// <summary>
    /// 最大缓存大小（字节；自动口径下不生效，见 <see cref="EffectiveCacheCapacityBytes"/>）
    /// </summary>
    public static long MaxCacheSize
    {
        get => Eviction.MaxCacheSize;
        set => Eviction.MaxCacheSize = value;
    }

    /// <summary>
    /// 当前缓存数量(全部分区合计)
    /// </summary>
    public static int CurrentCacheCount => Store.Count;

    /// <summary>
    /// 当前缓存大小（字节,全部分区合计）
    /// </summary>
    public static long CurrentCacheSize => Store.SizeBytes;

    /// <summary>
    /// 检查文件是否在缓存中
    /// </summary>
    public static bool IsInCache(string filePath, ImageSizeClass sizeClass = ImageSizeClass.Full)
        => Store.Contains(filePath, sizeClass);

    /// <summary>
    /// 查询是否已有可复用代理（无副作用）：按代理请求的复用规则只查 Proxy 与 Full 档，命中即 true。
    /// 不刷新 <see cref="BitmapCacheItem.LastAccessTime"/>、不获取租约，供预取跳过判断使用。
    /// </summary>
    /// <param name="filePath">存储身份（<c>StorageId.Value</c>）。</param>
    /// <param name="hint">本次代理请求的尺寸档提示（适应区框或长边上限）。</param>
    /// <param name="requiredEncoding">本次请求的编码；null 表示按当下压力协商的代理编码。</param>
    /// <returns>任一档已有长边足够且保真度不低于需求的产物时为 true。</returns>
    public static bool HasReusableProxy(string filePath, DecodeSizeHint hint, PixelEncoding? requiredEncoding = null)
    {
        if (hint.ToDecodeTarget().IsFull) return false;
        var encoding = requiredEncoding ?? DefaultProxyReuseEncoding;
        return Store.HasReusableProxy(filePath, hint, encoding);
    }

    /// <summary>无副作用代理复用查询的默认编码：未注入策略时退回 Full 口径的 BGRA32。</summary>
    private static PixelEncoding DefaultProxyReuseEncoding
        => _encodingPolicy == null ? Decode.FullRequestEncoding : Decode.EncodingFor(ImageSizeClass.Proxy);

    /// <summary>
    /// 仅查缓存(不触发解码);命中更新 LRU 访问时间。
    /// </summary>
    public static DecodedImage? TryGetCached(string filePath, ImageSizeClass sizeClass)
        => Store.TryGetCached(filePath, sizeClass);

    /// <summary>
    /// 只查缓存的同步取图：按 <see cref="GetBitmapAsync(IFileRef, DecodeSizeHint, DecodePriority, CancellationToken)"/>
    /// 的复用规则（代理档含跨档复用 Full，Full 档含跨档复用已达源分辨率的代理）命中即携调用方租约返回；
    /// 未命中返回 null，不解码、不排队、不并入在途任务。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="hint">尺寸档提示。</param>
    /// <returns>命中的展示产物（用完 <see cref="DecodedImage.Release"/>），未命中为 null。</returns>
    public static DecodedImage? TryAcquireCached(IFileRef file, DecodeSizeHint hint)
    {
        var filePath = file.StorageId.Value;
        var image = hint.Class == ImageSizeClass.Proxy && !hint.ToDecodeTarget().IsFull
            ? Store.TryAcquireProxy(filePath, hint, Decode.EncodingFor(ImageSizeClass.Proxy))
            : Store.TryAcquireFullFor(filePath, Decode.FullRequestEncoding);
        if (image != null) PerfTrace.RecordDecode(file.Name, true, 0, 0, image.Width, image.Height);
        return image;
    }

    internal static DecodedImage? TryAcquireOfflineImage(IFileRef file)
        => Store.TryAcquireOffline(file.StorageId.Value);

    /// <summary>
    /// 写入缩略图分区(统一 LRU 的 Thumb 档);超出分区上限时按淘汰序列修剪非保护项。
    /// </summary>
    public static void StoreThumbnail(string filePath, DecodedImage image)
    {
        Store.StoreThumbnail(filePath, image);
        Eviction.EvictThumbsToFit();
    }

    /// <summary>
    /// 移除指定路径某一档的缓存项(不存在则空操作)。
    /// </summary>
    public static void RemoveCached(string filePath, ImageSizeClass sizeClass)
        => Store.Remove(filePath, sizeClass);

    /// <summary>
    /// 清空缩略图分区(文件夹切换时整批释放,不依赖 LRU 淘汰与 finalizer)。
    /// </summary>
    public static void ClearThumbnailClass() => Store.ClearThumbnailClass();

    /// <summary>缩略图分区张数上限。</summary>
    public static int ThumbMaxCount
    {
        get => Store.ThumbMaxCount;
        set
        {
            Store.ThumbMaxCount = value;
            Eviction.EvictThumbsToFit();
        }
    }

    /// <summary>缩略图分区字节上限。</summary>
    public static long ThumbMaxBytes
    {
        get => Store.ThumbMaxBytes;
        set
        {
            Store.ThumbMaxBytes = value;
            Eviction.EvictThumbsToFit();
        }
    }

    /// <summary>
    /// 设置淘汰保留排名（最重要在前）：当前图、上一张浏览过的图、翻页方向 ±1、其余邻居、其余最近浏览。
    /// 所有淘汰路径（EnsureCapacity / Cleanup / 压力修剪）统一按该顺序决定先淘汰谁：
    /// 未入排名的按 LRU 先走，排名内从最不重要到最重要；只有当前图（排名 0）不会被容量淘汰动到。
    /// </summary>
    /// <param name="paths">按重要性排列的存储身份（<c>StorageId.Value</c>，下标越小越重要，0 = 当前图）。</param>
    public static void SetRetentionRanking(IReadOnlyList<string> paths) => Eviction.SetRetentionRanking(paths);

    /// <summary>
    /// 有效主分区字节上限：按实测预算推导并缓存（每轮 MemoryGovernor 探测后重算）。
    /// 用户上限、256MB 下限、<c>预算 × (1 − (Caution 进入阈值 + 5)/100) − 非缓存占用</c> 三者取夹取结果；
    /// 默认 Caution 进入阈值 20% 时推导系数为 75%。主分区以外占用 = max(0, 实测 footprint − 主分区缓存)，
    /// 包括缩略图与池空闲字节。<see cref="AutomaticCacheLimit"/> 为 true 时忽略用户上限，只按预算推导（iPad 自动口径）。
    /// </summary>
    public static long EffectiveCacheCapacityBytes => Eviction.EffectiveCacheCapacityBytes;

    /// <summary>有效主分区张数上限：自动口径视为 400，否则取用户设置。</summary>
    public static int EffectiveCacheCount => Eviction.EffectiveCacheCount;

    /// <summary>
    /// 缓存容量是否由实测预算自动决定（iPad 壳启动时置 true）：忽略用户的缓存内存/数量上限，
    /// 只按预算推导；设置页的旧提示与开关由后续任务改为只读口径。
    /// </summary>
    public static bool AutomaticCacheLimit
    {
        get => Eviction.AutomaticCacheLimit;
        set
        {
            // 与手机布局能力同一装配口径：先过冻结判定，被拒绝时缓存容量口径保持不变。
            if (!PlatformFreezeGate.GuardReplace(
                    "LayoutCapabilities.AutomaticCacheLimit", Eviction.AutomaticCacheLimit, value))
            {
                return;
            }

            Eviction.AutomaticCacheLimit = value;
        }
    }

    /// <summary>启动装配一次写入自动缓存口径；冻结判定已由 <c>AppBootstrap</c> 对两项统一完成。</summary>
    internal static void SetAutomaticCacheLimitFromBootstrap(bool value) => Eviction.AutomaticCacheLimit = value;

    /// <summary>
    /// 按最新预算与实测占用重算有效上限。footprint 未知（如 Android 系统水位口径）时不按预算推导，
    /// 只用用户上限；自动口径下退回当前用户值/默认值。
    /// </summary>
    public static void RecomputeEffectiveCapacity() => Eviction.RecomputeEffectiveCapacity();

    // 代理适应区框打包成单个 long（宽在高 32 位、高在低 32 位），读取与发布都是原子操作。
    private static long _proxyFitTargetPacked;

    /// <summary>
    /// 当前渲染表面的代理适应区像素框（主图适应区物理像素，由展示会话下发；宽高任一不为正按未知处理）。
    /// 写入是原子发布：读侧要么看到旧框、要么看到完整新框，不会读到宽高来自两次上报的撕裂值；
    /// 首次从无（打包值 0）变为有效框时触发 <see cref="ProxyTargetReady"/>。
    /// </summary>
    public static ProxyFitBox ProxyFitTarget
    {
        get
        {
            long packed = Volatile.Read(ref _proxyFitTargetPacked);
            return new ProxyFitBox((int)(packed >> 32), (int)(uint)packed);
        }
        set
        {
            long packed = ((long)value.Width << 32) | (uint)value.Height;
            long previous = Interlocked.Exchange(ref _proxyFitTargetPacked, packed);
            var previousBox = new ProxyFitBox((int)(previous >> 32), (int)(uint)previous);
            if (!previousBox.IsValid && value.IsValid)
            {
                try { ProxyTargetReady?.Invoke(); }
                catch (Exception ex) { Log.LogWarning(ex, "[BitmapLoader] ProxyTargetReady subscriber failed"); }
            }
        }
    }

    /// <summary>
    /// 代理适应区框首次可用事件（从无效变为有效），供预取在视口就绪后补排一轮；
    /// 回调在写入线程（展示会话的 UI 线程）触发，订阅方自行封送。
    /// </summary>
    public static event Action? ProxyTargetReady;

    /// <summary>
    /// 读取逻辑显示尺寸(不解码):经 <see cref="ImageOrientationInfo"/> 统一取数——
    /// HEIF 读容器 ispe box + Default Rotation,JPEG/RAW 读 EXIF;失败返回 null。
    /// 供代理显示期的几何基准(100% 缩放语义锚定全分辨率)。
    /// </summary>
    public static Task<(int Width, int Height)?> GetLogicalDisplaySizeAsync(IFileRef file)
        => Decode.GetLogicalDisplaySizeAsync(file);

    /// <summary>
    /// 估算文件按 Full 档解码后的内存大小（沿用当下 Full 协商编码）。
    /// </summary>
    public static Task<long> EstimateDecodedSizeAsync(IFileRef file, CancellationToken ct = default)
        => Decode.EstimateDecodedSizeAsync(file, Decode.FullRequestEncoding, ct);

    /// <summary>
    /// 估算文件按指定展示编码解码后的内存大小：
    /// 1) 缓存里同文件 Proxy/Full 已报源尺寸时直接按源像素估算
    /// 2) EXIF 尺寸
    /// 3) 缓存平均占用
    /// 4) 兜底 100MB
    /// 每像素字节按本次目标档实际协商的编码计算，避免 F16 代理被按 8 位 Full 口径低估。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="encoding">本次目标档的展示编码。</param>
    /// <param name="ct">取消令牌。</param>
    public static Task<long> EstimateDecodedSizeAsync(IFileRef file, PixelEncoding encoding, CancellationToken ct = default)
        => Decode.EstimateDecodedSizeAsync(file, encoding, ct);

    /// <summary>
    /// 异步获取图片(分级解码):hint = Full 走全分辨率;Proxy 走代理(缓存已有足够大且保真度足够的代理即复用,否则重解码替换)。
    /// 本次编码由 <see cref="IPresentationEncodingPolicy"/> 按尺寸档与当前压力协商。
    /// 代理失败自动回退 Full(代理是性能优化,正确性优先)。返回图像携带调用方一份租约,用完 <see cref="DecodedImage.Release"/>。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="hint">尺寸档提示。</param>
    /// <param name="priority">解码优先级。</param>
    /// <param name="ct">取消令牌。</param>
    public static Task<DecodedImage?> GetBitmapAsync(
        IFileRef file, DecodeSizeHint hint, DecodePriority priority, CancellationToken ct)
        => Decode.GetBitmapAsync(file, hint, priority, ct);

    /// <summary>
    /// 异步获取图片（带缓存和EXIF旋转,Full 档,P0 优先级）；同路径并发请求在途去重，共享同一解码任务。
    /// 返回的图像携带调用方一份租约,用完必须 <see cref="DecodedImage.Release"/>。
    /// </summary>
    public static Task<DecodedImage?> GetBitmapAsync(IFileRef file, CancellationToken ct = default)
        => Decode.GetBitmapAsync(file, DecodePriority.P0_Current, ct);

    /// <summary>
    /// 异步获取图片（带缓存和EXIF旋转,Full 档,指定优先级准入）；同路径并发请求在途去重，共享同一解码任务。
    /// 返回的图像携带调用方一份租约,用完必须 <see cref="DecodedImage.Release"/>。
    /// 准入被拒(非 P0)或解码失败返回 null。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="priority">解码优先级(准入语义见 <see cref="MemoryGovernor.TryAcquire"/>)。</param>
    /// <param name="ct">取消令牌。</param>
    public static Task<DecodedImage?> GetBitmapAsync(IFileRef file, DecodePriority priority, CancellationToken ct)
        => Decode.GetBitmapAsync(file, priority, ct);

    /// <summary>
    /// 清空所有缓存(全部尺寸档)
    /// </summary>
    public static void ClearCache() => Store.ClearAll();

    /// <summary>
    /// 移除特定文件的全部尺寸档缓存
    /// </summary>
    public static void RemoveFromCache(string filePath)
    {
        foreach (var cls in Enum.GetValues<ImageSizeClass>())
            RemoveCached(filePath, cls);
    }

    /// <summary>
    /// 预加载图片（不会阻塞UI;P2 优先级准入,被拒即跳过）。只填缓存不使用图像,取到即归还租约。
    /// </summary>
    public static async Task PreloadBitmapAsync(IFileRef file, CancellationToken ct = default)
    {
        try
        {
            var img = await GetBitmapAsync(file, DecodePriority.P2_Prefetch, ct).ConfigureAwait(false);
            img?.Release();
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to preload image ({FileName})", file.Name);
        }
    }

    /// <summary>
    /// 批量顺序预取（如某张失败不中断，支持取消）
    /// </summary>
    public static async Task PreloadBitmapsSequentiallyAsync(IEnumerable<IFileRef> files, CancellationToken token)
    {
        foreach (var f in files)
        {
            if (token.IsCancellationRequested) break;
            try
            {
                if (!IsInCache(f.StorageId.Value))
                    await PreloadBitmapAsync(f, token).ConfigureAwait(false);
            }
            catch { /* 单个失败忽略 */ }
        }
    }

    /// <summary>
    /// 取一张分析用全分辨率图的租约：sRGB8、显示朝向、不入展示缓存，工作集许可覆盖到调用方算完。
    /// 命中展示缓存的 Full（或已达源分辨率的代理）只借原实例，未命中按 Full 口径直接解码。
    /// 准入被拒抛 <see cref="MemoryAdmissionException"/>；解码失败或只有内嵌预览的伪 Full 抛
    /// <see cref="InvalidOperationException"/>（调用方可换同组伴侣再试）；取消抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="ct">取消令牌（并入分析作用域与应用代际令牌）。</param>
    public static Task<AnalysisImageLease> AcquireAnalysisImageAsync(IFileRef file, CancellationToken ct = default)
        => Analysis.AcquireImageAsync(file, ct);

    /// <summary>
    /// 取一张分析用缩略图的租约（推理口径）：选源/缩放/色彩沿用 <see cref="ThumbnailService.GetThumbnailAsync"/>，
    /// 不经展示缓存，工作集许可覆盖到推理结束。预留按 2 MP 起步，真实尺寸由解码后的差额扩充兜住。
    /// 异常语义同 <see cref="AcquireAnalysisImageAsync"/>。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="shortSide">目标短边像素。</param>
    /// <param name="ct">取消令牌。</param>
    public static Task<AnalysisImageLease> AcquireAnalysisThumbnailAsync(
        IFileRef file, int shortSide, CancellationToken ct = default)
        => Analysis.AcquireThumbnailAsync(file, shortSide, ct);

    /// <summary>
    /// 分析入口预留不足时的定向回收：只释放空闲像素池与非当前图的主缓存条目（保留排名 0 与缩略图分区）。
    /// 不触发 <see cref="MemoryGovernor"/> 的级别级联修剪——那会让所有内存 client 按压力口径卸载会话。
    /// </summary>
    /// <param name="needBytes">期望腾出的字节数。</param>
    /// <returns>实际腾出的字节数（含池空闲缓冲）。</returns>
    public static long ReclaimForAnalysis(long needBytes) => Analysis.ReclaimForAnalysis(needBytes);

    /// <summary>
    /// 获取缓存统计信息(主分区 + 缩略图分区分列)
    /// </summary>
    public static (int count, long sizeBytes, string info) GetCacheStats()
    {
        var count = Store.FullCount;
        var size = Store.FullSize;
        long capacity = Eviction.EffectiveCacheCapacityBytes;
        var info = $"Cache: {count}/{Eviction.EffectiveCacheCount} items, {size / (1024 * 1024)}/{capacity / (1024 * 1024)} MB"
            + $"; thumbs {Store.ThumbCount}/{Store.ThumbMaxCount}, {Store.ThumbSize / (1024 * 1024)}/{Store.ThumbMaxBytes / (1024 * 1024)} MB";
        return (count, size, info);
    }

    // 系统内存告警的事件载体（iOS 壳在 DidReceiveMemoryWarning 时发送；设置页已不再展示告警快照）
    public readonly record struct MemoryWarningEvent(long sizeMB, int count, DateTimeOffset time);

    /// <summary>
    /// 验收注入：绕过编码协商与准入把合成产物直接放进指定档，供 CoreContractCheck 构造
    /// 默认策略无法产出的缓存状态（Bgra32 条目、压力修剪排名）。
    /// </summary>
    internal static void InjectCacheEntryForTest(string filePath, ImageSizeClass sizeClass, DecodedImage image)
        => Store.InjectEntryForTest(filePath, sizeClass, image);

    /// <summary>在途解码键快照，供 CoreContractCheck 校验取消/合并后去重表已清空。</summary>
    internal static ICollection<string> InFlightKeysForTest => Decode.InFlightKeys;
}
