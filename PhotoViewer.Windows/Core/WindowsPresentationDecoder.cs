using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// Windows 原生主图解码器。
/// 与 macOS 的 MacPresentationDecoder 同契约:解出**未旋转**的像素,并把源尺寸与"未应用"的方向交给渲染层做顶点变换。
/// 8 位源可由 GPU 线性化时直接交出编码值(<see cref="PixelEncoding.Rgba8"/>),否则转成线性 RGBA16F;
/// 两条口径都由缓存保真度契约覆盖。
/// </summary>
/// <remarks>
/// HEIF 走 <see cref="FastHeifDecoder"/>(HEVC 瓦片并行解码),方向取容器的 <c>irot</c>/<c>imir</c>,
/// 按 ISO/IEC 23008-12 忽略 HEIF 的 EXIF Orientation 项;容器或色彩超出支持面时回落 libheif,
/// 后者已把像素按容器变换摆正,故回落路径的方向固定为 1。RAW 走系统 WIC RAW 引擎(见 <see cref="WindowsRawDecoder"/>),
/// 解出的 8 位源像素经 <see cref="WindowsRawSourceCache"/> 有界保留,紧接的代理 → Full 共用同一次开发。
/// 同时实现 <see cref="IQuickPreviewDecoder"/>:RAW 首次解码空窗期用内嵌 JPEG 顶替(STATE-01)。
/// 回落路径不做 8 位 sRGB 中转:回落产物是**按文件真实色彩声明(ICC 优先,其次 nclx)转换**的线性 RGBA16F,
/// 广色域保留到渲染层;色彩无法如实解释(HDR PQ/HLG、非支持原色)时如实返回 null 并记原因,不把未知当 sRGB。
/// </remarks>
public sealed class WindowsPresentationDecoder : IPresentationImageDecoder, IQuickPreviewDecoder
{
    /// <summary>顶替预览的目标长边(约 2 MP,与各平台内嵌预览口径一致);只补空窗,不冒充代理。</summary>
    private const int QuickPreviewLongEdge = 2048;

    /// <summary>旧单值长边入口:按长边上限转发到 <see cref="ProxyDecodeTarget"/> 目标版本。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="maxLongEdge">代理长边上限;null 表示全分辨率。</param>
    /// <param name="encoding">本次请求的像素编码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>携带源尺寸、色彩与待应用方向的解码产物。</returns>
    public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxLongEdge, PixelEncoding encoding, CancellationToken cancellationToken)
        => DecodeAsync(
            file,
            maxLongEdge is { } edge ? ProxyDecodeTarget.LongEdge(edge) : ProxyDecodeTarget.Full,
            encoding,
            cancellationToken);

    /// <summary>Windows 主图解码支持线性 RGBA16F 与可由 GPU 线性化的 8 位 RGBA;其它编码显式拒绝,不做隐式降级。</summary>
    /// <remarks>
    /// 适应区目标按各路径的源图与显示朝向解析:HEIF 快速路径取容器方向、libheif 回落取显示朝向,
    /// JPEG/PNG 取 EXIF 方向,RAW 取 WIC/EXIF 方向;解析结果只决定解码长边,不放大源图。
    /// 8 位请求优先直接返回未做色彩转换的源像素,把 EOTF 与广色域矩阵交给渲染层;
    /// 源无法在线性化的复杂色彩(或带透明度)如实回退 CPU 线性 RGBA16F。
    /// </remarks>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标(适应区像素框/长边上限/全分辨率)。</param>
    /// <param name="encoding">本次请求的像素编码(<see cref="PixelEncoding.Rgba8"/> 或 <see cref="PixelEncoding.RgbaF16"/>)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>携带源尺寸、色彩与待应用方向的解码产物。</returns>
    public async Task<DecodedImage?> DecodeAsync(IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
    {
        if (encoding is not (PixelEncoding.Rgba8 or PixelEncoding.RgbaF16))
        {
            throw new ArgumentException($"Windows 主图解码只支持 {PixelEncoding.Rgba8} 与 {PixelEncoding.RgbaF16}，收到 {encoding}。",
                nameof(encoding));
        }

        if (HeifLoader.IsHeifFile(file))
        {
            // 10bit 源绝不先量化:HEIF 始终产出线性 RGBA16F(保真度高于 8 位,缓存复用契约允许)。
            return await DecodeHeifAsync(file, target, cancellationToken).ConfigureAwait(false);
        }

        if (RawLoader.IsRawFile(file))
        {
            return await DecodeRawAsync(file, target, encoding, cancellationToken).ConfigureAwait(false);
        }

        var exif = await ExifLoader.LoadExifDataAsync(file).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        int orientation = exif?.OrientationValue ?? 1;
        var decoded = await DecodeSkiaAsync(file, target, orientation, encoding).ConfigureAwait(false);
        if (decoded == null)
        {
            return null;
        }

        // 8 位源可由渲染层线性化时直接交给它:省掉整幅 CPU ToScRgb16。
        if (decoded.Encoding == PixelEncoding.Rgba8 &&
            WindowsGpuColor.CanLinearizeOnGpu(decoded.ColorSpace, decoded.IccProfile))
        {
            return decoded;
        }

        // 解码器可能已按 F16 线性口径交出产物(广色域非 JPEG / 带透明度 8 位源),此时无需再转一次。
        if (decoded.Encoding == PixelEncoding.RgbaF16 && decoded.ColorSpace == ImageColorSpace.LinearSrgb)
        {
            return decoded;
        }

        try
        {
            return ColorEngine.ToScRgb16(
                decoded,
                decoded.SourceWidth,
                decoded.SourceHeight,
                decoded.Orientation);
        }
        finally
        {
            decoded.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken)
    {
        var exif = await ExifLoader.LoadExifDataAsync(file).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var targetLongEdge = TryComputeLongEdge(exif, minShortEdge);

        if (HeifLoader.IsHeifFile(file))
        {
            return await DecodeHeifThumbnailAsync(file, minShortEdge, targetLongEdge, cancellationToken)
                .ConfigureAwait(false);
        }

        var decoded = await DecodeSkiaAsync(file, targetLongEdge).ConfigureAwait(false);
        if (decoded == null)
        {
            return null;
        }

        DecodedImage? scaled = null;
        try
        {
            var effective = ShrinkToShortEdge(decoded, minShortEdge, targetLongEdge == null, out scaled);
            return ColorEngine.ToAnalysisSrgb8(effective, exif?.OrientationValue ?? 1);
        }
        finally
        {
            scaled?.Release();
            decoded.Release();
        }
    }

    /// <summary>RAW 是否有内嵌预览顶替（只看扩展名，不做 I/O）。</summary>
    /// <param name="file">文件引用。</param>
    /// <returns>RAW 文件为 true。</returns>
    public bool HasQuickPreview(IFileRef file) => RawLoader.IsRawFile(file);

    /// <summary>
    /// STATE-01 顶替预览：在线程池读取相机写入的内嵌 JPEG，解成与正式产物一致的线性 RGBA16F，
    /// 并携带主图全分辨率源尺寸与待应用方向；无内嵌预览或解码失败返回 null（顶替是可选优化，不升级为解码错误）。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>低分辨率展示产物（调用方负责释放）；不可用时为 null。</returns>
    public Task<DecodedImage?> DecodeQuickPreviewAsync(IFileRef file, CancellationToken cancellationToken)
        => Task.Run(() => DecodeRawQuickPreview(file, cancellationToken), cancellationToken);

    /// <summary>解 RAW 内嵌 JPEG 为可 GPU 线性化的 8 位源，几何取主图全分辨率源尺寸。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>顶替预览；不可用时为 null。</returns>
    private static DecodedImage? DecodeRawQuickPreview(IFileRef file, CancellationToken cancellationToken)
    {
        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return null;
        cancellationToken.ThrowIfCancellationRequested();

        var embedded = WindowsRawDecoder.ReadEmbeddedPreview(path);
        if (embedded is not { } preview) return null;

        DecodedImage? decoded = null;
        try
        {
            using var stream = new MemoryStream(preview.Jpeg, writable: false);
            decoded = SkiaImageCodec.DecodeToLongEdge(stream, QuickPreviewLongEdge,
                PixelEncoding.Rgba8, preview.Orientation, preview.Width, preview.Height);
            if (decoded == null) return null;
            cancellationToken.ThrowIfCancellationRequested();

            // 源几何已按主图覆盖写入产物,可直接上屏;复杂 ICC/带透明度仍回退 CPU 线性 F16。
            if (decoded.Encoding == PixelEncoding.Rgba8 &&
                WindowsGpuColor.CanLinearizeOnGpu(decoded.ColorSpace, decoded.IccProfile))
            {
                var image = decoded;
                decoded = null;
                return image;
            }

            return ColorEngine.ToScRgb16(decoded, preview.Width, preview.Height, preview.Orientation);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"[WindowsPresentationDecoder] RAW 顶替预览失败({file.Name}):{exception.Message}");
            return null;
        }
        finally
        {
            decoded?.Release();
        }
    }

    /// <summary>
    /// HEIF 主图:快速路径(容器方向显式交给渲染层);不支持时回落 libheif(像素已摆正,方向 1)。
    /// </summary>
    /// <remarks>
    /// 回落路径不再经 <see cref="HeifLoader"/> 的 sRGB8 产物,而是用
    /// <see cref="LibHeifDecoder.DecodePresentationAsync"/> 直接拿到**按文件真实色彩声明转换**的
    /// 线性 RGBA16F:广色域内容不会先在 8 位 sRGB 上被裁掉;色彩无法如实解释(例如 HDR PQ/HLG)
    /// 时返回 null,不伪造 SDR。
    /// </remarks>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标;快速路径按容器方向解析适应区,libheif 回落产物已是显示朝向。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解码产物;失败返回 null。</returns>
    private static async Task<DecodedImage?> DecodeHeifAsync(
        IFileRef file,
        ProxyDecodeTarget target,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string? reason = null;
        // 10bit 源不先量化:两条路径都请求线性 RGBA16F,保真度高于 8 位展示请求。
        var fast = await Task.Run(
            () => FastHeifDecoder.TryDecode(bytes, target, PixelEncoding.RgbaF16, cancellationToken, out reason),
            cancellationToken).ConfigureAwait(false);
        if (fast is not null)
        {
            return fast;
        }

        LogFallback(file, reason);
        var result = await LibHeifDecoder
            .DecodePresentationWithDiagnosticsAsync(bytes, target, cancellationToken).ConfigureAwait(false);
        if (result.Image == null && result.FailureReason != null)
            Console.WriteLine($"[WindowsPresentationDecoder] libheif 回落失败({file.Name}):{result.FailureReason}");
        return result.Image;
    }

    /// <summary>
    /// HEIF 缩略图:快速路径产出未旋转 sRGB8,按容器方向做到显示朝向;回落 libheif 时其产物已是显示朝向。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="minShortEdge">目标短边。</param>
    /// <param name="targetLongEdge">按 EXIF 尺寸折算的长边上限;null 表示尺寸未知。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>显示朝向的 sRGB8;失败返回 null。</returns>
    private static async Task<DecodedImage?> DecodeHeifThumbnailAsync(
        IFileRef file,
        int minShortEdge,
        int? targetLongEdge,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string? reason = null;
        var fast = await Task.Run(
            () => FastHeifDecoder.TryDecode(bytes, targetLongEdge, PixelEncoding.Bgra32, cancellationToken, out reason),
            cancellationToken).ConfigureAwait(false);

        if (fast is not null)
        {
            DecodedImage? fastScaled = null;
            try
            {
                var effective = ShrinkToShortEdge(fast, minShortEdge, targetLongEdge == null, out fastScaled);
                return ColorEngine.ToAnalysisSrgb8(effective, fast.Orientation);
            }
            finally
            {
                fastScaled?.Release();
                fast.Release();
            }
        }

        LogFallback(file, reason);
        var decoded = await HeifLoader.DecodeAsync(file, targetLongEdge).ConfigureAwait(false);
        if (decoded == null)
        {
            return null;
        }

        DecodedImage? scaled = null;
        try
        {
            var effective = ShrinkToShortEdge(decoded, minShortEdge, targetLongEdge == null, out scaled);
            return ColorEngine.ToAnalysisSrgb8(effective, 1);
        }
        finally
        {
            scaled?.Release();
            decoded.Release();
        }
    }

    /// <summary>
    /// RAW 主图:系统 WIC RAW 引擎全分辨率解码(按相机声明裁切),失败时退回相机写的整幅内嵌 JPEG;
    /// 两者都没有时如实返回 null(与 SCOPE-04 的"停在可得尺寸"口径一致,不拿小预览冒充全分辨率)。
    /// </summary>
    /// <remarks>
    /// 一次 WIC 开发很贵而原生加载总是"先代理、随后 Full":解出的 RGBA 源像素经 <see cref="WindowsRawSourceCache"/>
    /// 有界保留供紧接的 Full 共享。8 位请求且着色器能线性化时**跳过** CPU Mitchell 与 F16 转换,
    /// 直接把全分辨率源租约交给调用方(缓存复用让 Full 与代理共享同一个源实例与纹理);
    /// 需要 CPU 色彩转换的复杂 ICC、带透明度或 F16 请求仍走精缩 + <see cref="ColorEngine.ToScRgb16"/>。
    /// </remarks>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标;拿到源尺寸与 WIC/EXIF 方向后按显示朝向解析长边。</param>
    /// <param name="encoding">本次请求的像素编码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解码产物;不可得返回 null。</returns>
    private static async Task<DecodedImage?> DecodeRawAsync(
        IFileRef file,
        ProxyDecodeTarget target,
        PixelEncoding encoding,
        CancellationToken cancellationToken)
    {
        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            Console.WriteLine($"[WindowsPresentationDecoder] RAW 需要本地路径:{file.Name}");
            return null;
        }

        var identity = WindowsRawDecoder.IsAvailable(Path.GetExtension(path))
            ? WindowsRawSourceCache.TryCreateKey(file, path)
            : null;

        DecodedImage? source = null;
        DecodedImage? scaled = null;
        MemoryGovernor.AdmissionPermit? scratch = null;
        try
        {
            int? orientation;
            // 借用的租约立刻交给 source,取消与准入拒绝都由 finally 归还。
            var retained = identity is { } key ? WindowsRawSourceCache.TryAcquire(key) : null;
            source = retained?.Image;

            (int Width, int Height)? geometry = null;
            if (retained is { } resident) geometry = (resident.Image.Width, resident.Image.Height);
            else if (identity is not null) geometry = WindowsRawDecoder.TryGetSize(path);
            var estimate = EstimateScratchBytes(geometry, target.FallbackMaxLongEdge);
            if (!TryAcquireScratch((retained is null ? estimate.SourceBytes : 0) + estimate.ScaledBytes, out scratch))
            {
                return null;
            }

            if (retained is { } hit)
            {
                source = hit.Image;
                cancellationToken.ThrowIfCancellationRequested();
                orientation = hit.Orientation;
            }
            else if (identity is { } developKey)
            {
                var developed = await WindowsRawSourceCache.AcquireOrDevelopAsync(developKey, cancellationToken,
                    () => DevelopRawSourceAsync(file, path, cancellationToken)).ConfigureAwait(false);
                source = developed?.Image;
                cancellationToken.ThrowIfCancellationRequested();
                if (developed is { } result)
                {
                    source = result.Image;
                    orientation = result.Orientation;
                }
                else
                {
                    source = await Task.Run(() => WindowsRawDecoder.DecodeEmbeddedFullPreview(path), cancellationToken)
                        .ConfigureAwait(false);
                    if (source is null) return null;
                    orientation = null;
                }
            }
            else
            {
                source = await Task.Run(() => WindowsRawDecoder.DecodeEmbeddedFullPreview(path), cancellationToken)
                    .ConfigureAwait(false);
                if (source is null) return null;
                orientation = null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (orientation is null)
            {
                var exif = await ExifLoader.LoadExifDataAsync(file).ConfigureAwait(false);
                orientation = exif?.OrientationValue ?? 1;
            }

            // 8 位源且着色器能线性化:不做 CPU 精缩/色彩转换,全分辨率源直接交给调用方
            // (缓存复用让紧接的 Full 与代理共享同一实例,渲染层只上传一次源纹理)。
            if (encoding == PixelEncoding.Rgba8 && source.Encoding == PixelEncoding.Rgba8 &&
                WindowsGpuColor.CanLinearizeOnGpu(source.ColorSpace, source.IccProfile))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scratch?.SetActual(retained is null ? source.ByteCount : 0);
                var full = source;
                source = null;
                return full;
            }

            var effective = source;
            // 适应区按源图显示朝向解析,长边上限按原长边口径;null 表示源图已在目标内,保留全分辨率。
            int? resolvedLimit = target.ResolveMaxLongEdge(source.Width, source.Height, orientation.Value);
            if (resolvedLimit is int limit)
            {
                // 精缩失败时用全分辨率产物:宁可多占内存,也不把低精度代理送上屏。
                scaled = SkiaImageCodec.ScaleToLongEdge(source, limit);
                if (scaled is not null) effective = scaled;
            }

            scratch?.SetActual((retained is null ? source.ByteCount : 0) + (scaled?.ByteCount ?? 0));

            return ColorEngine.ToScRgb16(effective, source.SourceWidth, source.SourceHeight, orientation.Value);
        }
        finally
        {
            scaled?.Release();
            source?.Release();
            scratch?.Dispose();
        }
    }

    /// <summary>一次 WIC 全分辨率开发 + 方向口径(WIC 缺元数据时先读好自有 EXIF,让缓存里的源方向就是最终方向)。</summary>
    private static async Task<(DecodedImage? Image, int? Orientation)> DevelopRawSourceAsync(
        IFileRef file,
        string path,
        CancellationToken cancellationToken)
    {
        // 方向必须在创建产物前确定:源像素在缓存里被后续 Full 复用,事后无法再改它的方向元数据。
        var exif = await ExifLoader.LoadExifDataAsync(file).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        int fallbackOrientation = exif?.OrientationValue ?? 1;

        int? declared = null;
        var image = await Task.Run(
            () => WindowsRawDecoder.DecodeFull(path, cancellationToken, out declared, PixelEncoding.Rgba8, fallbackOrientation),
            cancellationToken).ConfigureAwait(false);
        if (image is null) return (null, null);

        // WIC 没有方向时 DecodeFull 已写入先读好的 EXIF 方向;有声明以 WIC 为准。
        return (image, declared ?? image.Orientation);
    }

    /// <summary>按真实源几何估算源与代理精缩的 8 位源字节数(只做算术,几何未知返回 0)。</summary>
    internal static (long SourceBytes, long ScaledBytes) EstimateScratchBytes(
        (int Width, int Height)? geometry,
        int? maxLongEdge)
    {
        if (geometry is not { } size || size.Width <= 0 || size.Height <= 0) return (0, 0);

        int bytesPerPixel = DecodedImage.BytesPerPixel(PixelEncoding.Bgra32);
        long sourceBytes = (long)size.Width * size.Height * bytesPerPixel;
        int longEdge = Math.Max(size.Width, size.Height);
        if (maxLongEdge is not int target || longEdge <= target) return (sourceBytes, 0);

        double ratio = (double)target / longEdge;
        long width = Math.Max(1, (long)Math.Round(size.Width * ratio));
        long height = Math.Max(1, (long)Math.Round(size.Height * ratio));
        return (sourceBytes, width * height * bytesPerPixel);
    }

    /// <summary>RAW 入口的临时像素准入;无临时分配时无需申请。</summary>
    private static bool TryAcquireScratch(long bytes, out MemoryGovernor.AdmissionPermit? permit)
    {
        permit = null;
        if (bytes <= 0) return true;
        return MemoryGovernor.TryAcquire(bytes, DecodeContext.Priority, out permit);
    }

    /// <summary>
    /// 解出未旋转的 8 位像素(非 HEIF/RAW):Skia 直接解码,代理按目标解析长边后子采样 + Mitchell 精修。
    /// 8 位请求让 Skia 直接解成 <see cref="PixelEncoding.Rgba8"/>(零额外通道交换),并把 EXIF 方向写进产物元数据。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标;适应区按 EXIF 方向解析。</param>
    /// <param name="orientation">源图待应用方向(用于适应区换算,并写入产物元数据)。</param>
    /// <param name="encoding">本次请求的编码;8 位请求优先直接解成 Rgba8。</param>
    /// <returns>未旋转的解码产物;失败返回 null。</returns>
    private static async Task<DecodedImage?> DecodeSkiaAsync(IFileRef file, ProxyDecodeTarget target, int orientation,
        PixelEncoding encoding)
    {
        await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        var preferred = encoding == PixelEncoding.Rgba8 ? PixelEncoding.Rgba8 : PixelEncoding.Bgra32;
        return SkiaImageCodec.DecodeToTarget(stream, target, orientation, preferred, orientation);
    }

    /// <summary>
    /// 解出未旋转的 8 位像素(非 HEIF/RAW):Skia 直接解码,代理走子采样 + Mitchell 精修。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="maxLongEdge">长边上限;null 表示全分辨率。</param>
    /// <returns>未旋转的解码产物;失败返回 null。</returns>
    private static async Task<DecodedImage?> DecodeSkiaAsync(IFileRef file, int? maxLongEdge)
    {
        await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        return maxLongEdge is int target
            ? SkiaImageCodec.DecodeToLongEdge(stream, target)
            : SkiaImageCodec.Decode(stream);
    }

    /// <summary>
    /// 尺寸未知(EXIF 缺宽高)时把产物按短边精缩到目标;已知尺寸时解码阶段已按长边上限缩放,原样返回。
    /// </summary>
    /// <param name="decoded">未旋转的解码产物。</param>
    /// <param name="minShortEdge">目标短边。</param>
    /// <param name="sizeUnknown">是否走了"尺寸未知"分支。</param>
    /// <param name="scaled">调用方负责释放的精缩产物;未精缩时为 null。</param>
    /// <returns>实际应使用的图像。</returns>
    private static DecodedImage ShrinkToShortEdge(DecodedImage decoded, int minShortEdge, bool sizeUnknown, out DecodedImage? scaled)
    {
        scaled = null;
        if (!sizeUnknown) return decoded;

        // 不放大,也不把全尺寸图丢给分析层。
        var shortEdge = Math.Min(decoded.Width, decoded.Height);
        if (shortEdge <= minShortEdge) return decoded;

        var longEdge = (int)Math.Ceiling(Math.Max(decoded.Width, decoded.Height) * (double)minShortEdge / shortEdge);
        scaled = SkiaImageCodec.ScaleToLongEdge(decoded, longEdge)
            ?? throw new UserFacingException("无法生成缩略图");
        return scaled;
    }

    /// <summary>读取整个文件的字节(HEIF 容器解析与瓦片码流都从这份缓冲切出)。</summary>
    /// <param name="file">文件引用。</param>
    /// <returns>文件字节。</returns>
    private static Task<byte[]> ReadAllBytesAsync(IFileRef file, CancellationToken cancellationToken)
        => FastHeifDecoder.ReadAllBytesAsync(file, cancellationToken);

    /// <summary>已记录过回落原因的文件名(限幅;回落原因只与容器能力相关,同一文件不必重复刷屏)。</summary>
    private static readonly HashSet<string> FallbackLogged = new(StringComparer.Ordinal);

    /// <summary>记录一次 HEIF 快速路径回落(每文件只记第一次,便于现场定位又不刷屏)。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="reason">回落原因。</param>
    private static void LogFallback(IFileRef file, string? reason)
    {
        var key = file.StorageId.Value;
        lock (FallbackLogged)
        {
            if (FallbackLogged.Contains(key)) return;
            if (FallbackLogged.Count >= 256) FallbackLogged.Clear();
            FallbackLogged.Add(key);
        }

        Console.WriteLine($"[WindowsPresentationDecoder] HEIF 回落 libheif({file.Name}):{reason ?? "未知原因"}");
    }

    /// <summary>
    /// 按 EXIF 尺寸把"短边 ≥ 目标"折算成长边上限;尺寸缺失时返回 null。
    /// </summary>
    /// <param name="exif">EXIF 数据</param>
    /// <param name="minShortEdge">目标短边</param>
    /// <returns>长边上限;null 表示尺寸未知</returns>
    private static int? TryComputeLongEdge(ExifData? exif, int minShortEdge)
    {
        if (exif?.ImageWidth is not int width || exif.ImageHeight is not int height || width <= 0 || height <= 0)
        {
            return null;
        }

        var shortEdge = Math.Min(width, height);
        return shortEdge <= minShortEdge
            ? Math.Max(width, height)
            : (int)Math.Ceiling(Math.Max(width, height) * (double)minShortEdge / shortEdge);
    }
}
