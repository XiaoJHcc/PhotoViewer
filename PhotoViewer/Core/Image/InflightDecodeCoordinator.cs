using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MetadataExtractor;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 展示解码的在途协调：同存储身份与尺寸目标的并发请求合并到同一条在途解码并共享 <see cref="DecodeTicket"/>，
/// 更高优先级加入时就地单调提权（CACHE-03）；原请求取消或 P0 合入被准入拒绝的低优先级任务时，
/// 仍在等待的有效请求自动重发。另承接解码本体（代理缩解码 + EXIF 方向、Full 解码）、准入估算与
/// 解码完成后的实际字节复核（<c>SetActual</c>），以及代理/Full 的缓存复用判据调用。
/// 票面与准入语义见 Core.Memory；像素原语与平台解码端口见 Core.Decoding。
/// </summary>
internal sealed class InflightDecodeCoordinator
{
    private static readonly ILogger Log = AppLog.For<InflightDecodeCoordinator>();

    private readonly BitmapCacheStore _cache;
    private readonly BitmapEvictionPolicy _eviction;
    private readonly Func<IPresentationImageDecoder?> _presentationDecoder;
    private readonly Func<IPresentationEncodingPolicy?> _encodingPolicy;

    // 在途解码去重：同键请求共享同一任务，完成后移除
    private readonly ConcurrentDictionary<string, InFlightDecode> _inFlight = new();

    internal InflightDecodeCoordinator(
        BitmapCacheStore cache,
        BitmapEvictionPolicy eviction,
        Func<IPresentationImageDecoder?> presentationDecoder,
        Func<IPresentationEncodingPolicy?> encodingPolicy)
    {
        _cache = cache;
        _eviction = eviction;
        _presentationDecoder = presentationDecoder;
        _encodingPolicy = encodingPolicy;
    }

    /// <summary>当前没有在途解码（启动期注入解码器的前置条件之一）。</summary>
    internal bool IsEmpty => _inFlight.IsEmpty;

    /// <summary>在途解码键的快照（诊断用）。</summary>
    internal System.Collections.Generic.ICollection<string> InFlightKeys => _inFlight.Keys;

    /// <summary>移除指定存储身份的在途登记，使新请求不再合并到旧代际在途解码。</summary>
    internal void CancelOrDetachInFlight(string filePath)
    {
        foreach (var key in _inFlight.Keys)
        {
            if (key.Equals(filePath, StringComparison.Ordinal)
                || key.StartsWith(filePath + "#", StringComparison.Ordinal))
            {
                _inFlight.TryRemove(key, out _);
            }
        }
    }

    /// <summary>本次展示解码应产出的编码：按尺寸档与当前压力向注入的策略协商（平台无关，Core 不含平台判断）。</summary>
    internal PixelEncoding EncodingFor(ImageSizeClass sizeClass)
        => (_encodingPolicy() ?? throw new InvalidOperationException("展示编码策略未注入"))
            .Select(sizeClass, MemoryGovernor.CurrentLevel);

    /// <summary>指定压力等级下该档协商的编码（设备能力估算用，不受当前压力漂移）。</summary>
    internal PixelEncoding EncodingFor(ImageSizeClass sizeClass, PressureLevel level)
        => (_encodingPolicy() ?? throw new InvalidOperationException("展示编码策略未注入"))
            .Select(sizeClass, level);

    /// <summary>Full 请求所需编码：注入策略时按 Full 档协商，未注入策略时使用 BGRA32。</summary>
    internal PixelEncoding FullRequestEncoding
        => _encodingPolicy() == null ? PixelEncoding.Bgra32 : EncodingFor(ImageSizeClass.Full);

    /// <summary>
    /// 异步获取图片(分级解码):hint = Full 走全分辨率;Proxy 走代理(缓存已有足够大且保真度足够的代理即复用,否则重解码替换)。
    /// 本次编码由 <see cref="IPresentationEncodingPolicy"/> 按尺寸档与当前压力协商。
    /// 代理失败自动回退 Full(代理是性能优化,正确性优先)。返回图像携带调用方一份租约,用完 <see cref="DecodedImage.Release"/>。
    /// </summary>
    internal async Task<DecodedImage?> GetBitmapAsync(
        IFileRef file, DecodeSizeHint hint, DecodePriority priority, CancellationToken ct)
    {
        if (hint.ToDecodeTarget().IsFull)
            return await GetBitmapAsync(file, priority, ct).ConfigureAwait(false);

        var filePath = file.StorageId.Value;
        using var storageTracking = _cache.TrackStorage(filePath);
        var tolerance = file.Profile.RevisionTimeTolerance;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            // 缓存复核用修订优先取目录枚举快照（零 I/O）；仅在缓存已有修订记录时读盘复核。
            var currentRev = await ResolveCurrentRevisionAsync(file, filePath, ct).ConfigureAwait(false);
            // 本次请求的编码按当下压力协商；缓存复用要求按显示朝向解析出的长边足够且编码保真度不低于需求
            var encoding = EncodingFor(ImageSizeClass.Proxy);

            // 代理命中规则:已有代理长边 ≥ 目标（±1px 平台取整容差）且编码保真度不低于需求即复用(更大代理向下兼容,显示侧 GPU 缩放)；
            // 跨档复用:同路径 Full 已够大且保真度不低于本次需求时直接返回 Full,不再解代理
            // (Mac F16 Full 满足 F16 代理请求;iPad 8 位 Full 不满足 F16 代理请求,不得降保真度)。
            if (_cache.TryAcquireProxy(filePath, hint, encoding, currentRev, tolerance) is { } cached)
            {
                PerfTrace.RecordDecode(file.Name, true, 0, 0, cached.Width, cached.Height);
                return cached;
            }

            long startEpoch = _cache.GetStorageEpoch(filePath);
            StorageRevision? startRevision = currentRev ?? await TryReadRevisionAsync(file, ct).ConfigureAwait(false);

            // 在途键区分适应区框与长边上限口径：不同框的请求不得互相合并。
            var flightKey = hint.FitBox.IsValid
                ? $"{filePath}#fit{hint.FitBox.Width}x{hint.FitBox.Height}"
                : $"{filePath}#proxy{hint.MaxLongEdge}";
            var decode = _inFlight.GetOrAdd(flightKey,
                _ => StartProxyDecode(file, filePath, hint, encoding, ct, priority, startEpoch, startRevision));
            // 合并到在途解码的请求提升票面:翻到"预取已经在解的那一张"时,这条解码就地按 P0 排队,
            // 不会因发起它的是后台预取而继续被后台通道的让位规则挡住。
            decode.Ticket.Promote(priority, DecodeContext.Alongside);
            DecodedImage? img;
            try { img = await AwaitInFlightAsync(flightKey, decode, decode.Task.Value).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 合并任务的原请求已取消，当前请求仍有效；重发代理，不把取消误判为解码失败升级 Full。
                continue;
            }

            if (_cache.GetStorageEpoch(filePath) != startEpoch)
            {
                // 解码期间像素代际推进：旧代际产物不得复用，立即按新代际重发。
                if (!ct.IsCancellationRequested) continue;
                return null;
            }
            if (img == null)
            {
                // 代理解码失败(含准入被拒之外的解码错误):P0 回退 Full 保证正确性
                if (priority == DecodePriority.P0_Current && !ct.IsCancellationRequested)
                    return await GetBitmapAsync(file, priority, ct).ConfigureAwait(false);
                return null;
            }
            // 与已有在途任务合并时该任务的编码或长边可能低于本次需求（压力刚抬高/取整偏差）：按完整复用规则复核
            if (BitmapCacheStore.Reusable(img, hint, EncodingFor(ImageSizeClass.Proxy)) && img.TryAcquire()) return img;
        }
        return null;
    }

    /// <summary>
    /// 异步获取图片（带缓存和EXIF旋转,Full 档,指定优先级准入）；同路径并发请求在途去重，共享同一解码任务。
    /// 返回的图像携带调用方一份租约,用完必须 <see cref="DecodedImage.Release"/>。
    /// 准入被拒(非 P0)或解码失败返回 null。
    /// </summary>
    internal async Task<DecodedImage?> GetBitmapAsync(IFileRef file, DecodePriority priority, CancellationToken ct)
    {
        var filePath = file.StorageId.Value;
        using var storageTracking = _cache.TrackStorage(filePath);
        var tolerance = file.Profile.RevisionTimeTolerance;

        // 尝试上限防循环:命中后被淘汰释放 / 加入了被拒的低优先级在途任务,都重走本流程
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var currentRev = await ResolveCurrentRevisionAsync(file, filePath, ct).ConfigureAwait(false);
            // 检查缓存(命中即携租约返回;恰好被淘汰释放则按 miss 重走)
            if (_cache.TryAcquireFull(filePath, currentRev, tolerance) is { } cached)
            {
                PerfTrace.RecordDecode(file.Name, true, 0, 0, cached.Width, cached.Height);
                return cached;
            }

            var reused = _cache.TryAcquireSourceResolutionProxy(filePath, FullRequestEncoding, currentRev, tolerance);
            if (reused != null)
            {
                PerfTrace.RecordDecode(file.Name, true, 0, 0, reused.Width, reused.Height);
                return reused;
            }

            long startEpoch = _cache.GetStorageEpoch(filePath);
            StorageRevision? startRevision = currentRev ?? await TryReadRevisionAsync(file, ct).ConfigureAwait(false);

            // 缓存未命中：合并同路径的在途请求（首个请求的 ct 生效于共享任务）
            var decode = _inFlight.GetOrAdd(filePath,
                _ => StartFullDecode(file, filePath, FullRequestEncoding, ct, priority, startEpoch, startRevision));
            // 合并到在途解码的请求提升票面(P0 翻到预取已在解的那一张时,该解码就地按 P0 排队)
            decode.Ticket.Promote(priority, DecodeContext.Alongside);
            DecodedImage? img;
            try { img = await AwaitInFlightAsync(filePath, decode, decode.Task.Value).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 合并任务的原请求已取消，当前请求仍有效：重走本流程，不把取消误判为解码失败
                continue;
            }

            if (_cache.GetStorageEpoch(filePath) != startEpoch)
            {
                // 解码期间像素代际推进：旧代际产物不得复用，立即按新代际重发。
                if (!ct.IsCancellationRequested) continue;
                return null;
            }
            if (img == null)
            {
                // P0 加入了被准入拒绝的低优先级在途任务:豁免准入,自行重发一次
                if (priority == DecodePriority.P0_Current && !ct.IsCancellationRequested) continue;
                return null;
            }
            if (img.TryAcquire()) return img;
            // 完成即被淘汰释放的极端竞态:重走(此时多半命中缓存)
        }
        return null;
    }

    /// <summary>
    /// 按 Full 口径直接解码一次（分析取图用）：自带本请求票面，不入展示缓存、不并入展示在途任务。
    /// </summary>
    internal Task<DecodedImage?> DecodeFullAsync(
        IFileRef file, PixelEncoding encoding, DecodePriority priority, CancellationToken ct)
    {
        var ticket = DecodeContext.CreateTicket(priority);
        return Task.Run(() => LoadBitmapWithExifRotationAsync(file, encoding, ticket, ct), ct);
    }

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
    internal async Task<long> EstimateDecodedSizeAsync(IFileRef file, PixelEncoding encoding, CancellationToken ct = default)
    {
        int bytesPerPixel = DecodedImage.BytesPerPixel(encoding);
        try
        {
            // 0) 缓存里已有同文件的 Proxy/Full 产物时直接用它记录的源尺寸估算,
            //    避免 Proxy→Full 升级再开一次文件跑完整 metadata 扫描。
            var storageId = file.StorageId.Value;
            if (_cache.TryPeek(storageId, ImageSizeClass.Proxy, out var proxyItem)
                && proxyItem.Image.SourceWidth > 0 && proxyItem.Image.SourceHeight > 0)
            {
                return (long)proxyItem.Image.SourceWidth * proxyItem.Image.SourceHeight * bytesPerPixel;
            }
            if (_cache.TryPeek(storageId, ImageSizeClass.Full, out var fullItem)
                && fullItem.Image.SourceWidth > 0 && fullItem.Image.SourceHeight > 0)
            {
                return (long)fullItem.Image.SourceWidth * fullItem.Image.SourceHeight * bytesPerPixel;
            }

            // 1) EXIF 尺寸
            var dims = await ExifLoader.TryGetDimensionsAsync(file).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return 0;
            if (dims.HasValue && dims.Value.width > 0 && dims.Value.height > 0)
                return (long)dims.Value.width * dims.Value.height * bytesPerPixel;
        }
        catch
        {
            // 忽略，走回退
        }

        // 2) 回退到缓存平均占用
        var avg = _cache.AverageFullItemSizeBytes;
        if (avg > 0) return avg;

        // 3) 最终兜底为 100MB
        return 100L * 1024 * 1024;
    }

    /// <summary>
    /// 读取逻辑显示尺寸(不解码):经 <see cref="ImageOrientationInfo"/> 统一取数——
    /// HEIF 读容器 ispe box + Default Rotation,JPEG/RAW 读 EXIF;失败返回 null。
    /// 供代理显示期的几何基准(100% 缩放语义锚定全分辨率)与分析工作集估算。
    /// </summary>
    internal async Task<(int Width, int Height)?> GetLogicalDisplaySizeAsync(IFileRef file)
    {
        try
        {
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            var directories = ImageMetadataReader.ReadMetadata(stream);
            var info = ImageOrientationInfo.FromDirectories(directories, HeifLoader.IsHeifFile(file));
            if (info.SensorWidth <= 0 || info.SensorHeight <= 0) return null;
            return info.SwapsWidthHeight
                ? (info.SensorHeight, info.SensorWidth)
                : (info.SensorWidth, info.SensorHeight);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 在途解码的登记项:票面(<see cref="DecodeTicket"/>,可被合并进来的请求提升)+ 惰性任务。
    /// 同键(同尺寸档)的请求合并到同一条解码,票面共享。
    /// </summary>
    private sealed class InFlightDecode
    {
        public required DecodeTicket Ticket { get; init; }
        public required Lazy<Task<DecodedImage?>> Task { get; init; }
        public long StartEpoch { get; init; }
        public StorageRevision? StartRevision { get; init; }
    }

    /// <summary>登记一条在途代理解码:先建票面再包任务,保证合并进来的请求拿到的就是这条解码的票面。</summary>
    private InFlightDecode StartProxyDecode(
        IFileRef file, string filePath, DecodeSizeHint hint, PixelEncoding encoding,
        CancellationToken ct, DecodePriority priority, long startEpoch, StorageRevision? startRevision)
    {
        var ticket = DecodeContext.CreateTicket(priority);
        return new InFlightDecode
        {
            Ticket = ticket,
            StartEpoch = startEpoch,
            StartRevision = startRevision,
            Task = new Lazy<Task<DecodedImage?>>(
                () => LoadProxyAndCacheAsync(file, filePath, hint, encoding, ticket, ct, startEpoch, startRevision),
                LazyThreadSafetyMode.ExecutionAndPublication),
        };
    }

    /// <summary>登记一条在途 Full 解码(票面语义同 <see cref="StartProxyDecode"/>)。</summary>
    private InFlightDecode StartFullDecode(
        IFileRef file, string filePath, PixelEncoding encoding,
        CancellationToken ct, DecodePriority priority, long startEpoch, StorageRevision? startRevision)
    {
        var ticket = DecodeContext.CreateTicket(priority);
        return new InFlightDecode
        {
            Ticket = ticket,
            StartEpoch = startEpoch,
            StartRevision = startRevision,
            Task = new Lazy<Task<DecodedImage?>>(
                () => LoadAndCacheAsync(file, filePath, encoding, ticket, ct, startEpoch, startRevision),
                LazyThreadSafetyMode.ExecutionAndPublication),
        };
    }

    /// <summary>
    /// 缓存复核用的当前修订：优先目录枚举快照（零 I/O）；仅当缓存条目已记录修订时才读盘复核。
    /// </summary>
    private async Task<StorageRevision?> ResolveCurrentRevisionAsync(IFileRef file, string filePath, CancellationToken ct)
    {
        if (file.TryGetEnumeratedBasicProperties() is { Exists: true } enumerated)
            return enumerated.Revision;
        if (!_cache.HasRecordedContentRevision(filePath)) return null;
        return await TryReadRevisionAsync(file, ct).ConfigureAwait(false);
    }

    /// <summary>读取文件当前修订；合成或缺失文件返回 null，不抛出。</summary>
    private static async Task<StorageRevision?> TryReadRevisionAsync(IFileRef file, CancellationToken ct)
    {
        try
        {
            var properties = await file.GetBasicPropertiesAsync(ct).ConfigureAwait(false);
            return properties.Exists ? properties.Revision : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 代理解码路径:准入(按适应区目标估值)→ 平台差异化缩解码 → EXIF 旋转(平台未预旋转时)→ 入 Proxy 档缓存。
    /// 解码产物按 <see cref="ProxyDecodeTarget"/> 适配源图显示朝向且不放大源图。
    /// </summary>
    private async Task<DecodedImage?> LoadProxyAndCacheAsync(
        IFileRef file, string filePath, DecodeSizeHint hint, PixelEncoding encoding,
        DecodeTicket ticket, CancellationToken ct, long startEpoch, StorageRevision? startRevision)
    {
        using var storageTracking = _cache.TrackStorage(filePath);
        var totalSw = Stopwatch.StartNew();

        // 适应区目标按框内 3:2 常规画幅取两种朝向较大者估算；长边上限口径沿用 3:2 横图公式。
        // 解码完成后 permit.SetActual 精确校正，编码必须取本次目标档的实际字节数。
        long estimate;
        if (hint.FitBox.IsValid)
        {
            estimate = hint.FitBox.Estimate3By2Pixels() * DecodedImage.BytesPerPixel(encoding);
        }
        else
        {
            int targetLongEdge = hint.MaxLongEdge;
            estimate = (long)targetLongEdge * Math.Max(1, targetLongEdge * 2 / 3) * DecodedImage.BytesPerPixel(encoding);
        }
        if (!MemoryGovernor.TryAcquire(estimate, ticket.Priority, out var permit))
            return null;

        using (permit)
        {
            try
            {
                // 预取/后台在容量不足且腾不出比自己更差的条目时直接跳过(不解码、不记错误)
                if (!await _eviction.EnsureCapacityAsync(estimate, ticket.Priority, filePath).ConfigureAwait(false))
                    return null;

                var decodeSw = Stopwatch.StartNew();
                var image = await Task.Run(() => LoadProxyWithExifRotationAsync(file, hint, encoding, ticket, ct), ct)
                    .ConfigureAwait(false);
                decodeSw.Stop();
                if (image == null) return null;

                permit!.SetActual(image.ByteCount);

                // 旧代际在途产物即使晚到也不得回填缓存/上屏。
                if (_cache.GetStorageEpoch(filePath) != startEpoch)
                {
                    image.Release();
                    return null;
                }
                var stored = _cache.StoreProxy(filePath, image, out bool inserted, startEpoch, startRevision);
                if (_cache.GetStorageEpoch(filePath) != startEpoch) return null;
                if (!inserted) return stored;

                PerfTrace.RecordDecode(file.Name, false, totalSw.Elapsed.TotalMilliseconds,
                    decodeSw.Elapsed.TotalMilliseconds, image.Width, image.Height);
                _eviction.ScheduleCleanup();
                return image;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Failed to decode proxy ({FileName})", file.Name);
                return null;   // 代理失败不抛出,调用方回退 Full
            }
        }
    }

    /// <summary>
    /// 代理缩解码(平台差异化口径):JPEG/PNG → Skia codec 子采样+Mitchell;HEIF/RAW → 平台解码器
    /// (Apple 编解码器级子采样;Windows libheif 全解码+Mitchell;Android InSampleSize)。平台未预旋转的再应用 EXIF 旋转。
    /// </summary>
    private async Task<DecodedImage?> LoadProxyWithExifRotationAsync(
        IFileRef file, DecodeSizeHint hint, PixelEncoding encoding, DecodeTicket ticket, CancellationToken ct)
    {
        var decoder = _presentationDecoder();
        var target = hint.ToDecodeTarget();
        if (decoder != null)
        {
            // 把本请求的优先级带进平台解码器的排队(Windows HEIF 快速路径据此让 P0 越过后台预取)。
            using var _ = DecodeContext.Enter(ticket);
            return await decoder.DecodeAsync(file, target, encoding, ct).ConfigureAwait(false);
        }
        DecodedImage? proxy;
        bool preRotated;
        // 适应区目标要按显示朝向解析长边，先读方向；长边上限口径对 90° 旋转对称，不需要提前读。
        int orientation = target.HasFitBox ? await GetExifOrientationAsync(file).ConfigureAwait(false) : 1;

        if (HeifLoader.IsHeifFile(file))
        {
            // 未注入解码器时 HEIF/RAW 门面只接受长边上限：适应区取框长边作为不放大上界。
            proxy = await HeifLoader.DecodeAsync(file, target.FallbackMaxLongEdge).ConfigureAwait(false);
            preRotated = HeifLoader.OutputPreRotated;
        }
        else if (RawLoader.IsRawFile(file))
        {
            proxy = await RawLoader.DecodeAsync(file, target.FallbackMaxLongEdge).ConfigureAwait(false);
            preRotated = RawLoader.OutputPreRotated;
        }
        else
        {
            ct.ThrowIfCancellationRequested();
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            proxy = SkiaImageCodec.DecodeToTarget(stream, target, orientation);
            preRotated = false;
        }

        if (proxy == null || proxy.Width <= 0 || proxy.Height <= 0)
        {
            proxy?.Release();
            return null;
        }

        if (preRotated) return proxy;

        if (orientation == 1) orientation = await GetExifOrientationAsync(file).ConfigureAwait(false);
        if (orientation != 3 && orientation != 6 && orientation != 8)
            return proxy;

        var rotated = ApplyExifRotation(proxy, orientation);
        proxy.Release();
        return rotated;   // null(旋转失败)由调用方回退 Full
    }

    /// <summary>
    /// 等待在途任务完成（无论成败）后将其移出去重表；只移除自己那一轮登记，避免误删新一轮请求。
    /// </summary>
    private async Task<DecodedImage?> AwaitInFlightAsync(string flightKey, InFlightDecode decode, Task<DecodedImage?> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, InFlightDecode>(flightKey, decode));
        }
    }

    /// <summary>
    /// 缓存未命中路径：解码准入(Governor) → 容量保障 → 线程池解码 → 入缓存。
    /// 准入被拒(非 P0)返回 null;在途账预留于解码期,解码完成按实际字节复核,出方法归还。
    /// </summary>
    private async Task<DecodedImage?> LoadAndCacheAsync(
        IFileRef file, string filePath, PixelEncoding encoding,
        DecodeTicket ticket, CancellationToken ct, long startEpoch, StorageRevision? startRevision)
    {
        using var storageTracking = _cache.TrackStorage(filePath);
        var totalSw = Stopwatch.StartNew();

        long estimate = 0;
        try
        {
            estimate = await EstimateDecodedSizeAsync(file, encoding, ct).ConfigureAwait(false);
        }
        catch { /* 估算失败按 0(仅记账)走,不阻断解码 */ }

        // 解码准入:P0 豁免放行;非 P0 预算不足直接拒绝(不排队)
        if (!MemoryGovernor.TryAcquire(estimate, ticket.Priority, out var permit))
            return null;

        using (permit)
        {
            try
            {
                // 预取/后台在容量不足且腾不出比自己更差的条目时直接跳过(不解码、不记错误)
                if (!await _eviction.EnsureCapacityAsync(estimate, ticket.Priority, filePath).ConfigureAwait(false))
                    return null;
            }
            catch { /* 容量保障失败不致命，继续尝试加载 */ }

            try
            {
                // 加载图片（解码本体在线程池执行，续体不回 UI 线程）
                var decodeSw = Stopwatch.StartNew();
                var image = await Task.Run(() => LoadBitmapWithExifRotationAsync(file, encoding, ticket, ct), ct)
                    .ConfigureAwait(false);
                decodeSw.Stop();
                if (image == null) return null;

                // 按实际(缓冲池分档对齐后)字节复核在途账本
                permit!.SetActual(image.ByteCount);

                // 旧代际在途产物即使晚到也不得回填缓存/上屏。
                if (_cache.GetStorageEpoch(filePath) != startEpoch)
                {
                    image.Release();
                    return null;
                }
                // 添加到缓存(Full 档;创建者租约归缓存持有)。同键若有并发收尾的旧条目,
                // 原子替换并归还旧条目的缓存租约,不把旧像素泄漏在缓存之外。
                if (!_cache.StoreFull(filePath, image, startEpoch, startRevision))
                    return null;
                if (_cache.GetStorageEpoch(filePath) != startEpoch) return null;

                // P0 链路计时埋点:供压力快照与验收门判读
                PerfTrace.RecordDecode(file.Name, false, totalSw.Elapsed.TotalMilliseconds,
                    decodeSw.Elapsed.TotalMilliseconds, image.Width, image.Height);

                // 异步清理缓存
                _eviction.ScheduleCleanup();

                return image;
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Failed to load image ({FileName})", file.Name);
                throw;
            }
        }
    }

    /// <summary>
    /// 加载图片并应用EXIF旋转；平台解码器调用处带上本请求的票面(P0 不排在后台预取之后)。
    /// </summary>
    private async Task<DecodedImage?> LoadBitmapWithExifRotationAsync(
        IFileRef file, PixelEncoding encoding, DecodeTicket ticket, CancellationToken ct = default)
    {
        var decoder = _presentationDecoder();
        if (decoder != null)
        {
            using var _ = DecodeContext.Enter(ticket);
            return await decoder.DecodeAsync(file, ProxyDecodeTarget.Full, encoding, ct).ConfigureAwait(false);
        }
        try
        {
            DecodedImage? originalImage;
            // RAW 平台解码器（macOS ImageIO）内部已应用 EXIF 方向，下方不再二次旋转
            bool decoderPreRotated = false;

            // 检查是否为 HEIF 格式
            if (HeifLoader.IsHeifFile(file))
            {
                originalImage = await HeifLoader.DecodeAsync(file, null).ConfigureAwait(false);
                // 按解码器能力标记(Apple ImageIO 预旋转;libheif/BitmapFactory 不旋转)
                decoderPreRotated = HeifLoader.OutputPreRotated;
            }
            else if (RawLoader.IsRawFile(file))
            {
                originalImage = await RawLoader.DecodeAsync(file, null).ConfigureAwait(false);
                decoderPreRotated = originalImage != null && RawLoader.OutputPreRotated;
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                originalImage = SkiaImageCodec.Decode(stream);
            }

            // 验证原始图像是否有效
            if (originalImage == null || originalImage.Width <= 0 || originalImage.Height <= 0)
            {
                Log.LogWarning("Invalid image loaded from file: {FileName}", file.Name);
                originalImage?.Dispose();
                return null;
            }

            // 获取EXIF方向信息（RAW 解码器已预旋转的不再重复读取）
            var orientation = decoderPreRotated ? 1 : await GetExifOrientationAsync(file).ConfigureAwait(false);

            // 只有 3/6/8 需要旋转，其余（包括 0、1 及未知值）均视为无旋转
            if (orientation != 3 && orientation != 6 && orientation != 8)
            {
                return originalImage;
            }

            // 应用EXIF旋转，此过程会直接生成最终格式的图像
            var finalImage = ApplyExifRotation(originalImage, orientation);

            // 释放原图内存
            originalImage.Dispose();

            if (finalImage == null)
                throw new InvalidOperationException($"EXIF 旋转失败（方向值 {orientation}）");

            return finalImage;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load and rotate image ({FileName})", file.Name);
            throw;
        }
    }

    /// <summary>
    /// 获取EXIF方向值
    /// </summary>
    private static async Task<int> GetExifOrientationAsync(IFileRef file)
    {
        try
        {
            var exifData = await ExifLoader.LoadExifDataAsync(file).ConfigureAwait(false);
            return exifData?.OrientationValue ?? 1;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to read EXIF orientation for {FileName}", file.Name);
            return 1;
        }
    }

    /// <summary>应用EXIF旋转到图像（方向 3/6/8 对应的整数倍旋转）；失败返回 null 由调用方处理。</summary>
    private static DecodedImage? ApplyExifRotation(DecodedImage originalImage, int orientation)
    {
        try
        {
            DecodedImage? rotatedImage = orientation switch
            {
                3 => SkiaImageCodec.ApplyOrientation(originalImage, 180, false),
                6 => SkiaImageCodec.ApplyOrientation(originalImage, 90, false),
                8 => SkiaImageCodec.ApplyOrientation(originalImage, 270, false),
                _ => null
            };

            if (rotatedImage == null)
            {
                // 旋转失败时返回 null，由调用方处理
                return null;
            }

            return rotatedImage;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to apply EXIF rotation (orientation: {Orientation})", orientation);
            return null; // 旋转失败时返回null，由调用方处理
        }
    }
}
