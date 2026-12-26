using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics;
using Android.Media;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;
using PhotoViewer.Heif;
using AndroidColorSpace = Android.Graphics.ColorSpace;
using AndroidUri = Android.Net.Uri;

namespace PhotoViewer.Android.Core;

/// <summary>
/// Android 原生主图解码器：RAW 走 LibRaw（<see cref="AndroidRawDecoder"/>，全分辨率开发 + 内嵌预览顶替）；
/// HEIF 先走共享快速路径（容器自解析 + <c>pvhevc</c> 并行解 HEVC 瓦片），不可用时直接回落 B1
/// <see cref="ILibHeifFallbackDecoder"/> 产出目标色域的 8 位 RGBA（ICC 优先、nclx、高位深不先量化），
/// 不经系统 <c>BitmapFactory</c>（其 HEIF 输出即使读到 P3 ICC 也有灰阶偏差，不能当色彩出口）；
/// 其余格式走系统解码链。
/// 代理解码目标按每张照片的显示朝向适配源图：JPEG 统一走共享 <see cref="SkiaImageCodec"/>（codec 子采样 + Mitchell 精缩，
/// 容器色域由共享解码器判定），HEIF/RAW 交由各自解码器按目标长边缩解码，PNG/WebP 仍由
/// <c>BitmapFactory</c> 采样后按 Skia Mitchell 精缩，保留不可寻址 SAF 流读到的容器色域声明；
/// 快速路径把容器方向交顶点阶段，libheif 回落则已按容器变换摆正，不再应用 HEIF 内的 EXIF Orientation 项。
/// 色彩：目标色域在每次解码开始时**捕获一次**并贯穿解码选项与产物标签，位图自报的真实色域再经
/// <see cref="ColorEngine"/> 规范到该目标（见 <see cref="AndroidBitmapPixels.ToRgba8"/>）；不做隐式降级，也不按请求标签硬标。
/// 同时实现 <see cref="IQuickPreviewDecoder"/>：RAW 首次解码空窗期用内嵌预览顶替（STATE-01）。
/// </summary>
public sealed class AndroidPresentationDecoder : IPresentationImageDecoder, IQuickPreviewDecoder
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidPresentationDecoder));

    /// <summary>pvraw 是否可用：0 未知 / 1 可用 / 2 已确认不可用（只记一次日志）。</summary>
    private static int _rawAvailability;

    /// <summary>RAW 开发是否可用（libpvraw 加载失败后不再重试，也不会静默回退内嵌预览）。</summary>
    private static bool RawAvailable => Volatile.Read(ref _rawAvailability) != 2;

    /// <summary>B1 回落端口实例：主图 libheif 段的色彩与代理缩放都经它，产物以 <see cref="HeifDecodeResult"/> 返回。</summary>
    private static readonly ILibHeifFallbackDecoder LibHeifFallback = new LibHeifColorDecoder();

    /// <summary>
    /// 在线程池解码；适应区目标按每张照片的显示朝向适配源图、不放大，代理像素与 Fit 态绘制矩形一致。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="encoding">本次必须产出的编码（Android 只支持 Rgba8）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>携带源尺寸、色彩与待应用方向的解码产物。</returns>
    public Task<DecodedImage?> DecodeAsync(IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
    {
        if (encoding != PixelEncoding.Rgba8)
            throw new NotSupportedException($"Android 展示解码器不支持编码 {encoding}");
        return Task.Run(() => Decode(file, target, cancellationToken), cancellationToken);
    }

    /// <summary>无内嵌预览的用户图片按短边缩解码；返回已旋转的 sRGB8 小图，不回退原图全尺寸。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="minShortEdge">目标短边（至少）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已转正方向的 sRGB8 小图。</returns>
    public Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken)
        => Task.Run<DecodedImage?>(() =>
        {
            int targetLongEdge = Math.Max(minShortEdge, 1) * 3;
            // RAW：只解内嵌预览（已转正的正确朝向），绝不为此全分辨率开发。
            if (RawLoader.IsRawFile(file))
            {
                using var preview = DecodeRawPreview(file, ImageColorSpace.Srgb, cancellationToken);
                return preview == null ? null : ColorEngine.ToAnalysisSrgb8(preview, preview.Orientation);
            }
            if (HeifLoader.IsHeifFile(file))
                return DecodeHeifThumbnail(file, targetLongEdge, cancellationToken);

            // 缩略图出口是 sRGB8 分析口径，直接解到 sRGB 省掉一次整图色域转换。
            using var decoded = DecodeLegacy(file, ProxyDecodeTarget.LongEdge(targetLongEdge),
                ImageColorSpace.Srgb, cancellationToken);
            if (decoded == null) return null;
            return ColorEngine.ToAnalysisSrgb8(decoded);
        }, cancellationToken);

    /// <summary>RAW 是否有内嵌预览顶替（只看扩展名，不做 I/O）。</summary>
    /// <param name="file">文件引用。</param>
    /// <returns>RAW 且 libpvraw 可用时为 true。</returns>
    public bool HasQuickPreview(IFileRef file) => RawLoader.IsRawFile(file) && RawAvailable;

    /// <summary>
    /// STATE-01 顶替预览：解 RAW 内嵌预览（Sony 1616x1080），在线程池执行。
    /// 产物与正式解码同一展示编码与方向；失败返回 null（顶替是可选优化，不报错）。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>未旋转的 RGBA8 预览；不可用时为 null。</returns>
    public Task<DecodedImage?> DecodeQuickPreviewAsync(IFileRef file, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            // 顶替图要与随后上屏的正式产物同一色域标签，故在此捕获一次。
            var preview = DecodeRawPreview(file, AndroidDisplayCapabilities.PresentationColorSpace, cancellationToken);
            if (preview != null && Logger.IsEnabled(LogLevel.Debug))
                Logger.LogDebug("[Native] RAW 顶替预览上屏 (file={File}, width={Width}, height={Height}, ms={Ms})",
                    file.Name, preview.Width, preview.Height, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return preview;
        }, cancellationToken);

    /// <summary>解 RAW 内嵌预览（展示编码 + 方向），pvraw 不可用/无预览时返回 null。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">目标色域（调用方捕获一次）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>未旋转的 RGBA8 预览；调用方负责释放。</returns>
    private static DecodedImage? DecodeRawPreview(IFileRef file, ImageColorSpace target, CancellationToken cancellationToken)
    {
        if (!RawAvailable) return null;
        try
        {
            var preview = AndroidRawDecoder.DecodeEmbeddedPreview(file, target, cancellationToken);
            Volatile.Write(ref _rawAvailability, 1);
            return preview;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            MarkRawUnavailable(exception);
            return null;
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] RAW 内嵌预览失败 (file={File}, hr={HResult})",
                file.Name, exception.HResult);
            return null;
        }
    }

    /// <summary>RAW 开发（全分辨率或代理），pvraw 不可用/失败返回 null 由会话如实报错（SCOPE-04）。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="colorTarget">目标色域（调用方捕获一次）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>未旋转的 RGBA8；失败为 null。</returns>
    private static DecodedImage? DecodeRaw(IFileRef file, ProxyDecodeTarget target, ImageColorSpace colorTarget, CancellationToken cancellationToken)
    {
        if (!RawAvailable) return null;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var image = AndroidRawDecoder.Decode(file, target, colorTarget, cancellationToken);
            Volatile.Write(ref _rawAvailability, 1);
            // 与"顶替预览上屏"日志配对，可核对真图确实晚于顶替图到达。
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                if (image == null)
                    Logger.LogDebug("[Native] RAW 解码无产物 (file={File}, ms={Ms})",
                        file.Name, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                else
                    Logger.LogDebug("[Native] RAW 解码完成 (file={File}, width={Width}, height={Height}, ms={Ms})",
                        file.Name, image.Width, image.Height, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            return image;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            MarkRawUnavailable(exception);
            return null;
        }
    }

    /// <summary>libpvraw 加载失败：只记一次，后续不再尝试 RAW 解码（也不静默改用内嵌预览）。</summary>
    private static void MarkRawUnavailable(Exception exception)
    {
        if (Interlocked.Exchange(ref _rawAvailability, 2) == 2) return;
        Logger.LogError(exception, "[Native] libpvraw 不可用，RAW 解码停用 (hr={HResult})", exception.HResult);
    }


    /// <summary>同步解码主体（在线程池执行）：HEIF 先走快速路径，再走共享 libheif 回落，其余格式用系统解码链。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解码产物；失败返回 null。</returns>
    private static DecodedImage? Decode(IFileRef file, ProxyDecodeTarget target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 目标色域只在这里捕获一次，贯穿解码选项与产物标签：解码期间渲染线程改写 SurfaceIsP3
        // 也不会让"按 P3 编码的字节"被标成 sRGB（或反之）。
        var colorTarget = AndroidDisplayCapabilities.PresentationColorSpace;
        // RAW 不落 BitmapFactory：系统只会给出内嵌预览，违反代理精度规则。失败返回 null，由会话如实报错。
        if (RawLoader.IsRawFile(file))
            return DecodeRaw(file, target, colorTarget, cancellationToken);
        if (HeifLoader.IsHeifFile(file))
            return DecodeHeif(file, target, colorTarget, cancellationToken);
        return DecodeLegacy(file, target, colorTarget, cancellationToken);
    }

    /// <summary>
    /// 验收用：强制走共享 libheif 主图回落（跳过快速路径），供色彩回归对照快速路径；产品路径不经过这里。
    /// </summary>
    /// <returns>RGBA8 产物；解不了返回 null。</returns>
    internal static Task<DecodedImage?> DecodeHeifFallbackForChecksAsync(IFileRef file, int? maxLongEdge,
        ImageColorSpace target, CancellationToken cancellationToken)
        => Task.Run(() => DecodeHeifLibHeif(file,
            maxLongEdge is { } edge ? ProxyDecodeTarget.LongEdge(edge) : ProxyDecodeTarget.Full,
            target, cancellationToken), cancellationToken);

    /// <summary>
    /// HEIF 主图回落：共享 libheif 软解，产物为显示朝向（方向 1）的 8 位 RGBA、色彩按文件真实声明转成捕获的目标色域。
    /// libheif 默认应用容器 <c>irot</c>/<c>imir</c>，源几何是全幅变换后的尺寸；PQ/HLG 与超出支持面的声明由共享解码器
    /// 拒绝并随本次结果返回原因，不按 SDR 输出。
    /// </summary>
    private static DecodedImage? DecodeHeifLibHeif(IFileRef file, ProxyDecodeTarget target, ImageColorSpace colorTarget,
        CancellationToken cancellationToken, byte[]? bytes = null)
    {
        var colorSpace = colorTarget == ImageColorSpace.DisplayP3 ? ImageColorSpace.DisplayP3 : ImageColorSpace.Srgb;
        try
        {
            bytes ??= FastHeifDecoder.ReadAllBytesAsync(file, cancellationToken).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            var result = HeifLoader.RunCpuDecodeAsync(() => Task.Run(
                () => LibHeifFallback.Decode(bytes, target, PixelEncoding.Rgba8, colorSpace, cancellationToken),
                cancellationToken)).GetAwaiter().GetResult();
            if (!result.Success)
                LogHeifFallback(file, "共享 libheif 回落：" + (result.FailureReason ?? "未知原因"));
            return result.Image;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            LogHeifFallback(file, $"共享 libheif 回落失败（{exception.GetType().Name}: {exception.Message}）");
            return null;
        }
    }

    /// <summary>用系统解码器解出位图并规范到捕获的目标色域（RAW 之外的兜底路径）。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="colorTarget">目标色域（与产物标签同一来源）。</param>
    /// <param name="orientation">写给渲染层的待应用方向。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>RGBA8 产物；系统解不了返回 null。</returns>
    private static DecodedImage? DecodeBitmapToTarget(IFileRef file, ProxyDecodeTarget target, ImageColorSpace colorTarget,
        int orientation, CancellationToken cancellationToken)
    {
        using var bitmap = DecodeBitmap(file, target, orientation, colorTarget,
            out int sourceWidth, out int sourceHeight, out int? limit, cancellationToken);
        return FinishBitmap(bitmap, colorTarget, orientation, sourceWidth, sourceHeight, limit);
    }

    /// <summary>用已打开的流解出位图并规范到捕获的目标色域；流由调用方持有，本方法只回绕位置。</summary>
    /// <param name="stream">位于文件起点的图像流。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="colorTarget">目标色域（与产物标签同一来源）。</param>
    /// <param name="orientation">写给渲染层的待应用方向。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>RGBA8 产物；系统解不了返回 null。</returns>
    private static DecodedImage? DecodeBitmapToTarget(System.IO.Stream stream, ProxyDecodeTarget target,
        ImageColorSpace colorTarget, int orientation, CancellationToken cancellationToken)
    {
        using var bitmap = DecodeBitmap(stream, target, orientation, colorTarget,
            out int sourceWidth, out int sourceHeight, out int? limit, cancellationToken);
        return FinishBitmap(bitmap, colorTarget, orientation, sourceWidth, sourceHeight, limit);
    }

    /// <summary>
    /// 位图转 RGBA8 后按 Mitchell 精缩到目标长边（不放大）：位图实际色域先显式规范到捕获的目标色域，
    /// 因此非 seekable SAF 流读到的容器色域声明不会在缩放阶段丢失；位图所有权留在调用方。
    /// </summary>
    private static DecodedImage? FinishBitmap(Bitmap? bitmap, ImageColorSpace colorTarget, int orientation,
        int sourceWidth, int sourceHeight, int? limit)
    {
        if (bitmap == null) return null;
        // 像素只从原始 ARGB_8888 存储读，位图实际色域显式规范到捕获的目标色域。
        var rgba = AndroidBitmapPixels.ToRgba8(bitmap, colorTarget, sourceWidth, sourceHeight, orientation);
        if (rgba == null || limit is not { } edge || Math.Max(rgba.Width, rgba.Height) <= edge) return rgba;
        var scaled = AndroidBitmapPixels.ScaleToLongEdge(rgba, edge, colorTarget, sourceWidth, sourceHeight, orientation);
        if (scaled == null) return rgba;
        rgba.Release();
        return scaled;
    }

    private static DecodedImage? DecodeHeif(IFileRef file, ProxyDecodeTarget target, ImageColorSpace colorTarget,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        try
        {
            bytes = FastHeifDecoder.ReadAllBytesAsync(file, cancellationToken).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            var fast = FastHeifDecoder.TryDecode(bytes, target, PixelEncoding.Rgba8, cancellationToken,
                out var reason, colorTarget);
            if (fast != null) return fast;
            LogHeifFallback(file, reason);
        }
        catch (OperationCanceledException) { throw; }
        catch (MemoryAdmissionException) { throw; }
        catch (Exception exception)
        {
            LogHeifFallback(file, $"{exception.GetType().Name}: {exception.Message}");
        }
        return bytes == null ? null : DecodeHeifLibHeif(file, target, colorTarget, cancellationToken, bytes);
    }

    private static DecodedImage? DecodeHeifThumbnail(IFileRef file, int targetLongEdge, CancellationToken cancellationToken)
    {
        byte[]? bytes = null;
        try
        {
            bytes = FastHeifDecoder.ReadAllBytesAsync(file, cancellationToken).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            using var fast = FastHeifDecoder.TryDecode(bytes, targetLongEdge, PixelEncoding.Bgra32, cancellationToken, out var reason);
            if (fast != null) return ColorEngine.ToAnalysisSrgb8(fast, fast.Orientation);
            LogHeifFallback(file, reason);
        }
        catch (OperationCanceledException) { throw; }
        catch (MemoryAdmissionException) { throw; }
        catch (Exception exception)
        {
            LogHeifFallback(file, $"{exception.GetType().Name}: {exception.Message}");
        }
        if (bytes == null) return null;
        using var fallback = DecodeHeifLibHeif(file, ProxyDecodeTarget.LongEdge(targetLongEdge),
            ImageColorSpace.Srgb, cancellationToken, bytes);
        return fallback == null ? null : ColorEngine.ToAnalysisSrgb8(fallback, fallback.Orientation);
    }

    /// <summary>已记录过回落原因的文件（限幅；回落原因只与容器能力相关，同一文件不必重复刷屏）。</summary>
    private static readonly HashSet<string> HeifFallbackLogged = new(StringComparer.Ordinal);

    /// <summary>记录一次 HEIF 快速路径回落（每文件只记第一次）。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="reason">回落原因。</param>
    private static void LogHeifFallback(IFileRef file, string? reason)
    {
        var key = file.StorageId.Value;
        lock (HeifFallbackLogged)
        {
            if (!HeifFallbackLogged.Add(key)) return;
            if (HeifFallbackLogged.Count > 256) HeifFallbackLogged.Clear();
        }

        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("[Native] HEIF 快速路径回落 (file={File}, reason={Reason})",
                file.Name, reason ?? "未知原因");
    }

    /// <summary>已记录过"JPEG 容器色域接管"的文件（每文件只记第一次）。</summary>
    private static readonly HashSet<string> JpegContainerColorLogged = new(StringComparer.Ordinal);

    /// <summary>记录一次 JPEG 容器色域接管（无 ICC 却声明广色域，系统链会丢标签）。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="declaredColorSpace">容器声明（并经 EXIF 推断）的源色域。</param>
    private static void LogJpegContainerColor(IFileRef file, ImageColorSpace declaredColorSpace)
    {
        var key = file.StorageId.Value;
        lock (JpegContainerColorLogged)
        {
            if (!JpegContainerColorLogged.Add(key)) return;
            if (JpegContainerColorLogged.Count > 256) JpegContainerColorLogged.Clear();
        }

        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("[Native] JPEG 无 ICC 但容器声明源色域 {DeclaredColorSpace}，按容器色域解码 (file={File})",
                declaredColorSpace, file.Name);
    }

    /// <summary>JPEG 等非 HEIF 格式的系统解码链（在线程池执行）。</summary>
    private static DecodedImage? DecodeLegacy(IFileRef file, ProxyDecodeTarget target, ImageColorSpace colorTarget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // 可寻址流上方向、容器色域探测与像素解码共用同一次打开：SAF 的每次 openFile 都是跨进程调用，
            // 方向、色域、尺寸与像素各自开流会把一次解码放大成多次 Binder 往返。
            var stream = file.OpenReadAsync(cancellationToken).GetAwaiter().GetResult();
            if (stream.CanSeek)
            {
                using (stream)
                    return DecodeLegacyFromStream(file, stream, target, colorTarget, cancellationToken);
            }

            // 不可寻址的管道流回绕不了：先释放这一条，干净回退到各步骤自开流的多开路径。
            stream.Dispose();
            int orientation = ReadOrientation(file);
            var container = DecodeJpegWithContainerColor(file, target, colorTarget, orientation, cancellationToken,
                out bool handled);
            return handled ? container : DecodeBitmapToTarget(file, target, colorTarget, orientation, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] 展示解码失败 (file={File}, hr={HResult})",
                file.Name, exception.HResult);
            return null;
        }
    }

    /// <summary>
    /// 在一条已打开的可寻址流上完成方向读取与像素解码：JPEG 统一走共享 Skia（codec 子采样 + Mitchell 精缩，失败再回落系统链），
    /// 其余格式走系统链；无 ICC 却声明广色域的 JPEG 失败时如实报错，不回落。所有交给
    /// <see cref="ExifInterface"/> / <see cref="BitmapFactory"/> / Skia 的流都是不关闭内层流的包装，
    /// 因此每次换消费者前把位置回绕到 0 就能继续复用同一条流。
    /// </summary>
    private static DecodedImage? DecodeLegacyFromStream(IFileRef file, System.IO.Stream stream,
        ProxyDecodeTarget target, ImageColorSpace colorTarget, CancellationToken cancellationToken)
    {
        using var guarded = new NonClosingStream(stream);
        int orientation = ReadOrientation(stream, file);
        cancellationToken.ThrowIfCancellationRequested();

        // 无 ICC 却声明广色域的 JPEG 只能由共享解码器按声明解释；这种文件失败时不得回落到会丢标签的系统链。
        ResetPosition(stream);
        bool containerColor = DeclaresWideGamutWithoutIcc(stream, out var declaredColor);
        if (containerColor) LogJpegContainerColor(file, declaredColor);

        if (IsJpegStream(stream))
        {
            var jpeg = DecodeJpegColorFromStream(file, guarded, target, colorTarget, orientation, cancellationToken);
            if (jpeg != null || containerColor) return jpeg;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return DecodeBitmapToTarget(guarded, target, colorTarget, orientation, cancellationToken);
    }

    /// <summary>
    /// 无 ICC 但容器声明广色域的 JPEG 走共享 Skia 解码（系统链只用 ICC，会把这些码值当 sRGB），
    /// 再经 <see cref="ColorEngine"/> 规范到捕获的展示目标；其余格式仍走系统链。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="colorTarget">目标色域（调用方捕获一次）。</param>
    /// <param name="orientation">EXIF 方向（共享解码器不消费，仍按系统链同一口径写进产物）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="handled">容器要求共享色彩解码时为 true；此时失败不得回到忽略声明的系统路径。</param>
    /// <returns>目标色域的产物；失败返回 null。</returns>
    private static DecodedImage? DecodeJpegWithContainerColor(IFileRef file, ProxyDecodeTarget target,
        ImageColorSpace colorTarget, int orientation, CancellationToken cancellationToken, out bool handled)
    {
        handled = false;
        try
        {
            using var stream = file.OpenReadAsync(cancellationToken).GetAwaiter().GetResult();
            if (!DeclaresWideGamutWithoutIcc(stream, out var declaredColor)) return null;
            LogJpegContainerColor(file, declaredColor);
            handled = true;
            using var guarded = new NonClosingStream(stream);
            return DecodeJpegColorFromStream(file, guarded, target, colorTarget, orientation, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] JPEG 容器色域解码失败 (file={File}, hr={HResult})",
                file.Name, exception.HResult);
            return null;
        }
    }

    /// <summary>
    /// 用共享 Skia 解码器解出目标色域的 JPEG：<see cref="SkiaImageCodec.DecodeToTarget"/> 先读源尺寸再按本图显示朝向
    /// 解析适应区长边（codec 子采样 + Mitchell 精缩），产物经 <see cref="ColorEngine"/> 规范到捕获的展示目标。
    /// 流由调用方持有，本方法不关闭它。
    /// </summary>
    /// <param name="file">文件引用（日志用）。</param>
    /// <param name="stream">位于文件起点的 JPEG 流。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="colorTarget">目标色域（调用方捕获一次）。</param>
    /// <param name="orientation">写进产物的待应用方向，同时用于按显示朝向解析适应区长边。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>目标色域的产物；失败返回 null。</returns>
    private static DecodedImage? DecodeJpegColorFromStream(IFileRef file, System.IO.Stream stream,
        ProxyDecodeTarget target, ImageColorSpace colorTarget, int orientation, CancellationToken cancellationToken)
    {
        try
        {
            ResetPosition(stream);
            cancellationToken.ThrowIfCancellationRequested();
            using var decoded = SkiaImageCodec.DecodeToTarget(stream, target, orientation);
            if (decoded == null) return null;
            cancellationToken.ThrowIfCancellationRequested();

            return ColorEngine.ToDisplayEncoding(decoded, PixelEncoding.Rgba8, colorTarget,
                cancellationToken: cancellationToken,
                sourceWidth: decoded.SourceWidth,
                sourceHeight: decoded.SourceHeight,
                orientation: orientation);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] JPEG 共享 Skia 解码失败 (file={File}, hr={HResult})",
                file.Name, exception.HResult);
            return null;
        }
    }

    /// <summary>
    /// 流是否为"无 ICC 但声明广色域"的 JPEG：只看标记段（读完恢复位置），非 JPEG、不可寻址、
    /// 有 ICC（系统链会自己做色彩管理）时都返回 false。
    /// </summary>
    /// <param name="stream">文件流；调用后位置不变。</param>
    /// <param name="declaredColorSpace">容器与 EXIF 解析出的源色域。</param>
    /// <returns>需要容器色域接管时为 true。</returns>
    private static bool DeclaresWideGamutWithoutIcc(System.IO.Stream stream, out ImageColorSpace declaredColorSpace)
    {
        declaredColorSpace = ImageColorSpace.Srgb;
        if (!stream.CanSeek) return false;
        var metadata = JpegColorMetadata.Read(stream);
        if (metadata.HasIccProfile) return false;
        declaredColorSpace = metadata.ResolveColorSpace();
        return declaredColorSpace != ImageColorSpace.Srgb;
    }

    /// <summary>流前两字节是否为 JPEG SOI 标记（读完回绕位置）；不可寻址流按"非 JPEG"处理。</summary>
    /// <param name="stream">文件流；调用后位置不变。</param>
    /// <returns>是 JPEG 时为 true。</returns>
    private static bool IsJpegStream(System.IO.Stream stream)
    {
        if (!stream.CanSeek) return false;
        try
        {
            ResetPosition(stream);
            Span<byte> head = stackalloc byte[2];
            return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length
                && head[0] == 0xFF && head[1] == 0xD8;
        }
        finally { ResetPosition(stream); }
    }

    /// <summary>
    /// 用 BitmapFactory 从文件解码（代理按 2 的幂采样），并返回未旋转源尺寸与按显示朝向解析的目标长边。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="orientation">待应用方向（适应区目标按它把框换算到源朝向）。</param>
    /// <param name="colorTarget">目标色域（与产物标签同一来源）。</param>
    /// <param name="sourceWidth">未旋转源宽。</param>
    /// <param name="sourceHeight">未旋转源高。</param>
    /// <param name="limit">本次需要的长边（null 表示无需缩小）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解码位图；系统解不了时为 null。</returns>
    private static Bitmap? DecodeBitmap(IFileRef file, ProxyDecodeTarget target, int orientation,
        ImageColorSpace colorTarget, out int sourceWidth, out int sourceHeight, out int? limit,
        CancellationToken cancellationToken)
    {
        limit = null;
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        using (var stream = file.OpenReadAsync(cancellationToken).GetAwaiter().GetResult())
            BitmapFactory.DecodeStream(stream, null, bounds);
        sourceWidth = bounds.OutWidth;
        sourceHeight = bounds.OutHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;
        cancellationToken.ThrowIfCancellationRequested();
        limit = target.ResolveMaxLongEdge(sourceWidth, sourceHeight, orientation);

        var options = CreateDecodeOptions(sourceWidth, sourceHeight, limit, colorTarget);
        using var read = file.OpenReadAsync(cancellationToken).GetAwaiter().GetResult();
        var bitmap = BitmapFactory.DecodeStream(read, null, options);
        if (bitmap == null) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return bitmap;
    }

    /// <summary>
    /// 用 BitmapFactory 从已打开的流解码（代理按 2 的幂采样），并返回未旋转源尺寸与按显示朝向解析的目标长边。
    /// </summary>
    /// <param name="stream">位于文件起点的图像流；调用方持有生命周期，本方法只回绕位置。</param>
    /// <param name="target">解码目标（适应区像素框 / 长边上限 / 全分辨率）。</param>
    /// <param name="orientation">待应用方向（适应区目标按它把框换算到源朝向）。</param>
    /// <param name="colorTarget">目标色域（与产物标签同一来源）。</param>
    /// <param name="sourceWidth">未旋转源宽。</param>
    /// <param name="sourceHeight">未旋转源高。</param>
    /// <param name="limit">本次需要的长边（null 表示无需缩小）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解码位图；系统解不了时为 null。</returns>
    private static Bitmap? DecodeBitmap(System.IO.Stream stream, ProxyDecodeTarget target, int orientation,
        ImageColorSpace colorTarget, out int sourceWidth, out int sourceHeight, out int? limit,
        CancellationToken cancellationToken)
    {
        limit = null;
        ResetPosition(stream);
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeStream(stream, null, bounds);
        sourceWidth = bounds.OutWidth;
        sourceHeight = bounds.OutHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;
        cancellationToken.ThrowIfCancellationRequested();
        limit = target.ResolveMaxLongEdge(sourceWidth, sourceHeight, orientation);

        var options = CreateDecodeOptions(sourceWidth, sourceHeight, limit, colorTarget);
        ResetPosition(stream);
        var bitmap = BitmapFactory.DecodeStream(stream, null, options);
        if (bitmap == null) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return bitmap;
    }

    /// <summary>按目标长边计算 2 的幂采样率，并携带展示口径的像素配置与首选色域。</summary>
    /// <param name="sourceWidth">未旋转源宽。</param>
    /// <param name="sourceHeight">未旋转源高。</param>
    /// <param name="limit">目标长边；null 表示全分辨率。</param>
    /// <param name="colorTarget">目标色域（与产物标签同一来源）。</param>
    /// <returns>系统解码选项。</returns>
    private static BitmapFactory.Options CreateDecodeOptions(int sourceWidth, int sourceHeight,
        int? limit, ImageColorSpace colorTarget)
    {
        int sample = 1;
        if (limit is { } maxLongEdge)
        {
            while (Math.Max(sourceWidth, sourceHeight) / (sample * 2) >= maxLongEdge) sample *= 2;
        }
        var options = new BitmapFactory.Options
        {
            InPreferredConfig = Bitmap.Config.Argb8888,
            // 位图像素按预乘 alpha 读取（与 RGBA8 展示编码口径一致）。
            InPremultiplied = true,
            InSampleSize = sample,
        };
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var named = colorTarget == ImageColorSpace.DisplayP3
                ? AndroidColorSpace.Named.DisplayP3
                : AndroidColorSpace.Named.Srgb;
            options.InPreferredColorSpace = AndroidColorSpace.Get(named!)!;
        }
        return options;
    }

    /// <summary>把流回绕到文件起点；只有可寻址流能复用同一条句柄。</summary>
    /// <param name="stream">已打开的流。</param>
    private static void ResetPosition(System.IO.Stream stream)
    {
        if (stream.CanSeek) stream.Position = 0;
    }

    /// <summary>读取 EXIF 方向；本地路径与 content URI 都支持，失败按 1（不旋转）。</summary>
    /// <param name="file">文件引用。</param>
    /// <returns>1–8 的方向码。</returns>
    private static int ReadOrientation(IFileRef file)
    {
        try
        {
            int orientation;
            string? local = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(local))
            {
                using var exif = new ExifInterface(local);
                orientation = exif.GetAttributeInt(ExifInterface.TagOrientation, 1);
            }
            else if (file.Path is { IsAbsoluteUri: true } path
                && string.Equals(path.Scheme, "content", StringComparison.OrdinalIgnoreCase))
            {
                var resolver = Application.Context.ContentResolver;
                if (resolver == null) return 1;
                var contentUri = AndroidUri.Parse(path.AbsoluteUri);
                if (contentUri == null) return 1;
                using var descriptor = resolver.OpenFileDescriptor(contentUri, "r");
                if (descriptor?.FileDescriptor == null) return 1;
                using var exif = new ExifInterface(descriptor.FileDescriptor);
                orientation = exif.GetAttributeInt(ExifInterface.TagOrientation, 1);
            }
            else return 1;
            return NormalizeOrientation(orientation);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] 读取 EXIF 方向失败 (file={File}, hr={HResult})",
                file.Name, exception.HResult);
            return 1;
        }
    }

    /// <summary>
    /// 从已打开的流读取 EXIF 方向（API 24 起的流构造）；包装成不关闭内层流，
    /// 读取后把位置回绕，调用方可以继续复用这条流。失败按 1（不旋转）。
    /// </summary>
    /// <param name="stream">位于文件起点的图像流。</param>
    /// <param name="file">文件引用（日志用）。</param>
    /// <returns>1–8 的方向码。</returns>
    private static int ReadOrientation(System.IO.Stream stream, IFileRef file)
    {
        try
        {
            ResetPosition(stream);
            using var exif = new ExifInterface(new NonClosingStream(stream));
            return NormalizeOrientation(exif.GetAttributeInt(ExifInterface.TagOrientation, 1));
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] 读取 EXIF 方向失败 (file={File}, hr={HResult})",
                file.Name, exception.HResult);
            return 1;
        }
        finally
        {
            ResetPosition(stream);
        }
    }

    /// <summary>把 EXIF 方向码收敛到 1–8，其余值按 1（不旋转）。</summary>
    private static int NormalizeOrientation(int orientation) => orientation is >= 2 and <= 8 ? orientation : 1;

    /// <summary>
    /// 只读透传包装：<see cref="ExifInterface"/> / <see cref="BitmapFactory"/> 的绑定会在 Java 侧关闭
    /// 传入的流，这里让关闭变成空操作，内层流仍由调用方持有并继续复用。
    /// </summary>
    private sealed class NonClosingStream : System.IO.Stream
    {
        private readonly System.IO.Stream _inner;

        internal NonClosingStream(System.IO.Stream inner) =>
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override int ReadByte() => _inner.ReadByte();
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        // 内层流的生命周期归调用方：只销毁包装本身。
        protected override void Dispose(bool disposing) { }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
