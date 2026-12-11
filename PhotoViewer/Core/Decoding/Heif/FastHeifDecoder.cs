using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Decoding.Heif;

/// <summary>
/// HEIF 快速解码路径:容器自解析 + <c>pvhevc</c> 原生库(静态 FFmpeg,仅 HEVC 解码器)并行解瓦片,
/// 再由 <see cref="YuvImageConverter"/> 一次融合完成色度上采样/矩阵/缩放/线性化。
/// </summary>
/// <remarks>
/// 与 libheif 回落的分工:凡是容器结构、位深、色度或传输特性超出支持面,本类返回 null 并给出原因,
/// 由调用方走 libheif。取消不是失败,按 <see cref="OperationCanceledException"/> 抛出。
///
/// 并发纪律:
/// <list type="bullet">
/// <item>瓦片:每块瓦片独占一个 pvhevc 上下文(上下文可复用,池中空闲上限 <see cref="FastHeifOptions.MaxIdleContexts"/> 个,多余关闭);
/// 整幅图需要的上下文数在开跑前**一次性预留**,避免多幅图各自持有一部分许可互相等待;</item>
/// <item>同时在用的上下文总数上限 = 处理器数(全局),**当前照片(P0)另算**:
/// 它可以直接越过仍在排队的后台请求、并用超出常规上限的上下文,否则连翻时整幅解码要么排在预取后面、
/// 要么等后台释放上下文(实测这两段等掉 130–280 ms,正是切图 p95 长尾);</item>
/// <item>同时在转换的图像数上限 = max(2, 处理器数 / 4):一张 33MP 4:2:2 文件的原生平面约 135 MB,
/// 多幅图并行会把内存推到预算之外。</item>
/// </list>
///
/// 排队通道由 <see cref="DecodeContext"/> 的票面决定(见 <see cref="LaneOf"/>):
/// P0 当前图 &gt; 沿 P0 并行的前两张预取 &gt; 普通后台;普通后台在 P0 在解时让位。
/// 两个名额按"先图像、后上下文,上下文全有或全无"的顺序取,所以不存在拿着上下文等图像的反向等待,
/// 不会有死锁;取消在任一步都会把已拿到的名额归还。
///
/// 原生库位置由平台注入:见 <see cref="Configure"/>;未配置时按 <c>DllImport("pvhevc")</c> 的默认探测加载。
/// </remarks>
public static partial class FastHeifDecoder
{
    private static readonly ILogger Log = AppLog.For(typeof(FastHeifDecoder));

    private const string LibraryName = "pvhevc";

    /// <summary>当前生效的并发与排队参数(由 <see cref="Configure"/> 一次性写入,默认值等同 Windows 头历史口径)。</summary>
    private static volatile Settings s_settings = CreateSettings(null);

    /// <summary>平台注入的硬件瓦片解码器;null 表示只走 pvhevc CPU 路径。</summary>
    private static volatile IHeifHardwareTileDecoder? s_hardwareDecoder;

    /// <summary>平台配置的 pvhevc 模块加载器;null 表示交给默认 DllImport 探测。</summary>
    private static volatile Func<IntPtr>? s_libraryLoader;

    /// <summary>
    /// 平台注入的 pvhevc 模块加载器(供同进程的其它原生导入复用同一份库);未配置时为 null。
    /// </summary>
    public static Func<IntPtr>? LibraryLoader => s_libraryLoader;

    /// <summary>
    /// 配置平台硬件 HEIF 解码器(null 表示停用)。可随时调用:硬件只作加速层,未命中或失败时回退 CPU 路径。
    /// </summary>
    /// <param name="decoder">平台硬解实现;null 停用。</param>
    public static void ConfigureHardwareDecoder(IHeifHardwareTileDecoder? decoder) => s_hardwareDecoder = decoder;

    /// <summary>配置参数快照。</summary>
    private sealed record Settings(
        int MaxIdleContexts,
        int MaxConcurrentContexts,
        int MaxCurrentContexts,
        int MaxConcurrentImages,
        int BackgroundTilesDuringCurrent,
        bool HoldBackgroundDuringCurrent);

    /// <summary>应用一次配置(可空 = 默认值),并叠加压测对照用的环境变量。</summary>
    private static Settings CreateSettings(FastHeifOptions? options)
    {
        var concurrentContexts = Math.Max(1, options?.MaxConcurrentContexts ?? Math.Max(1, Environment.ProcessorCount));
        var extraContexts = Math.Max(0, options?.MaxCurrentContextsExtra ?? Math.Clamp(concurrentContexts / 2, 2, 8));
        return new Settings(
            Math.Max(0, options?.MaxIdleContexts ?? 6),
            concurrentContexts,
            concurrentContexts + extraContexts,
            Math.Max(1, options?.MaxConcurrentImages ?? Math.Max(2, Environment.ProcessorCount / 4)),
            EnvInt("PV_HEIF_BACKGROUND_TILES", options?.BackgroundTilesDuringCurrent ?? 2),
            EnvFlag("PV_HEIF_HOLD_BACKGROUND", options?.HoldBackgroundDuringCurrent ?? true));
    }

    /// <summary>等名额时的轮询粒度:通道由票面决定,票面可能被别的请求提升,所以不能只靠信号唤醒。</summary>
    private const int AdmissionPollMs = 15;

    private static readonly object s_admissionGate = new();
    private static readonly object s_poolGate = new();
    private static readonly Stack<IntPtr> s_idleContexts = new();
    private static readonly object s_initializationGate = new();

    // 名额账:图像与上下文按通道各记一份(P0 通道不参与常规上限)
    private static int s_currentImages;
    private static int s_backgroundImages;
    private static int s_currentContexts;
    private static int s_backgroundContexts;
    private static int s_waitingCurrent;
    private static int s_waitingAlongside;

    private static int s_lastFrameBytes;
    private static int s_configured;
    private static volatile bool s_initialized;
    private static volatile bool s_available;

    private static readonly IdleContextMemoryClient s_memoryClient = new();

    // ------------------------------------------------------------------
    // P/Invoke
    // ------------------------------------------------------------------

    /// <summary><c>pv_hevc.h</c> 的帧描述(x64 下 72 字节,平面指针自偏移 16 起)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFrame
    {
        public int Width;
        public int Height;
        public int BitDepth;
        public int ChromaFormat;
        public IntPtr Y;
        public IntPtr Cb;
        public IntPtr Cr;
        public int StrideY;
        public int StrideCb;
        public int StrideCr;
        public int FullRange;
        public int Matrix;
        public int Primaries;
        public int Transfer;
    }

    [LibraryImport(LibraryName)]
    private static partial int pv_hevc_version();

    [LibraryImport(LibraryName)]
    private static partial IntPtr pv_hevc_open(int threads);

    [LibraryImport(LibraryName)]
    private static unsafe partial int pv_hevc_decode(IntPtr context, byte* annexB, int length, NativeFrame* frame);

    [LibraryImport(LibraryName)]
    private static partial void pv_hevc_close(IntPtr context);

    [LibraryImport(LibraryName)]
    private static partial IntPtr pv_hevc_last_error(IntPtr context);

    // ------------------------------------------------------------------
    // 入口
    // ------------------------------------------------------------------

    /// <summary>
    /// 读取整个文件的字节:可寻址流直接填充最终缓冲,容器解析与瓦片码流共用同一份字节。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="cancellationToken">读取与打开的取消令牌。</param>
    /// <returns>文件字节。</returns>
    public static async Task<byte[]> ReadAllBytesAsync(IFileRef file, CancellationToken cancellationToken = default)
    {
        await using var stream = await file.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        long? remaining = null;
        if (stream.CanSeek)
        {
            try { remaining = Math.Max(0, stream.Length - stream.Position); }
            catch (NotSupportedException) { }
        }
        if (remaining is not long length)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
        if (length > Array.MaxLength) throw new IOException("HEIF 文件过大,无法装入解码缓冲");
        var bytes = new byte[(int)length];
        int read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (read < bytes.Length)
        {
            Array.Resize(ref bytes, read);
            return bytes;
        }
        var extra = new byte[1];
        if (await stream.ReadAsync(extra, cancellationToken).ConfigureAwait(false) == 0) return bytes;
        using var grown = new MemoryStream();
        grown.Write(bytes);
        grown.WriteByte(extra[0]);
        await stream.CopyToAsync(grown, cancellationToken).ConfigureAwait(false);
        return grown.ToArray();
    }

    /// <summary>
    /// 解码 HEIF 主图。<paramref name="file"/> 为整个文件的字节(容器解析与瓦片码流都从中切出)。
    /// </summary>
    /// <param name="file">完整文件字节。</param>
    /// <param name="maxLongEdge">目标长边上限;null 或 ≥ 画布长边时按画布尺寸输出。</param>
    /// <param name="encoding">目标编码(线性 RGBA16F、sRGB BGRA32 或 8 位 RGBA)。</param>
    /// <param name="cancellationToken">取消令牌;取消会抛出,不返回 null。</param>
    /// <param name="fallbackReason">返回 null 时的原因(不支持/解码失败);成功时为 null。</param>
    /// <param name="rgba8ColorSpace">
    /// <see cref="PixelEncoding.Rgba8"/> 的目标色彩空间(<see cref="ImageColorSpace.Srgb"/> 或 <see cref="ImageColorSpace.DisplayP3"/>);
    /// 其它编码忽略此参数。
    /// </param>
    /// <returns>未旋转的解码产物(方向在 <see cref="DecodedImage.Orientation"/>);需要回落返回 null。</returns>
    public static DecodedImage? TryDecode(
        byte[] file,
        int? maxLongEdge,
        PixelEncoding encoding,
        CancellationToken cancellationToken,
        out string? fallbackReason,
        ImageColorSpace rgba8ColorSpace = ImageColorSpace.Srgb)
    {
        fallbackReason = null;
        if (encoding is not (PixelEncoding.RgbaF16 or PixelEncoding.Bgra32 or PixelEncoding.Rgba8))
        {
            fallbackReason = "快速 HEIF 解码不支持目标编码 " + encoding;
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var container = HeifContainer.TryParse(file, out var parseReason);
        if (container is null)
        {
            fallbackReason = parseReason ?? "HEIF 容器不受支持";
            return null;
        }

        // 硬件解码不依赖 pvhevc:只有确定要回退 CPU 时才初始化原生库。
        if (s_hardwareDecoder is not { } hardware || !hardware.CanDecode(container))
        {
            if (!EnsureInitialized()) return null;
        }

        return DecodeContainer(container, maxLongEdge, encoding, rgba8ColorSpace, cancellationToken, out fallbackReason);
    }

    /// <summary>按代理解码目标（支持适应区物理框与容器显示朝向）解码 HEIF 主图。</summary>
    public static DecodedImage? TryDecode(
        byte[] file,
        ProxyDecodeTarget target,
        PixelEncoding encoding,
        CancellationToken cancellationToken,
        out string? fallbackReason,
        ImageColorSpace rgba8ColorSpace = ImageColorSpace.Srgb)
    {
        fallbackReason = null;
        if (encoding is not (PixelEncoding.RgbaF16 or PixelEncoding.Bgra32 or PixelEncoding.Rgba8))
        {
            fallbackReason = "快速 HEIF 解码不支持目标编码 " + encoding;
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var container = HeifContainer.TryParse(file, out var parseReason);
        if (container is null)
        {
            fallbackReason = parseReason ?? "HEIF 容器不受支持";
            return null;
        }

        if (s_hardwareDecoder is not { } hardware || !hardware.CanDecode(container))
        {
            if (!EnsureInitialized()) return null;
        }

        int? maxLongEdge = target.ResolveMaxLongEdge(container.Width, container.Height, container.ExifOrientation);
        return DecodeContainer(container, maxLongEdge, encoding, rgba8ColorSpace, cancellationToken, out fallbackReason);
    }

    /// <summary>
    /// 用容器自带的 <c>thmb</c> 缩略图项代替主图解码:输出尺寸与主图路径完全一致
    /// (<see cref="TargetSize"/> 仍按主图画布折算),只是像素取自相机渲染的小图。
    /// </summary>
    /// <remarks>
    /// 相机写进容器的 1616×1080 / 320×212 项就是它自己渲染的小图,解一项约 5 ms;
    /// 胶片栏一次连翻要出十几张缩略图,用主图(33MP、6 块瓦片)会与当前图解码抢满 CPU。
    /// 只在请求的目标短边不超过缩略图项短边时使用(不放大相机小图),否则、或该项编码超出支持面/解码失败时返回 null,
    /// 由调用方走主图路径。
    /// </remarks>
    /// <param name="file">完整文件字节。</param>
    /// <param name="maxLongEdge">目标长边上限(按主图画布折算目标尺寸)。</param>
    /// <param name="encoding">目标编码(RGBA16F、BGRA32 或 8 位 RGBA)。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="reason">返回 null 的原因(仅用于诊断)。</param>
    /// <param name="rgba8ColorSpace">
    /// <see cref="PixelEncoding.Rgba8"/> 的目标色彩空间;其它编码忽略此参数。
    /// </param>
    /// <returns>未旋转的缩略图项产物(方向为该 <c>thmb</c> 项自己的 <c>irot</c>/<c>imir</c>)。</returns>
    public static DecodedImage? TryDecodeContainerThumbnail(
        byte[] file,
        int maxLongEdge,
        PixelEncoding encoding,
        CancellationToken cancellationToken,
        out string? reason,
        ImageColorSpace rgba8ColorSpace = ImageColorSpace.Srgb)
    {
        reason = null;
        if (encoding is not (PixelEncoding.RgbaF16 or PixelEncoding.Bgra32 or PixelEncoding.Rgba8))
        {
            reason = "快速 HEIF 解码不支持目标编码 " + encoding;
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!EnsureInitialized())
        {
            reason = "pvhevc 不可用";
            return null;
        }

        var container = HeifContainer.TryParse(file, out var parseReason);
        if (container is null)
        {
            reason = parseReason ?? "HEIF 容器不受支持";
            return null;
        }

        var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);
        var minShortSide = Math.Min(targetWidth, targetHeight);
        // 没有缩略图项、或没有够大的(FindThumbnail 会退回最大项,那会把相机小图放大)都属于常规回落,
        // 不给原因:调用方只在真有解码失败时才值得记一条诊断。
        var item = container.FindThumbnail(minShortSide);
        if (item is null || item.ShortSide < minShortSide) return null;

        return DecodeItem(container, item, targetWidth, targetHeight, encoding, rgba8ColorSpace, cancellationToken, out reason);
    }

    // ------------------------------------------------------------------
    // 原生平面临时内存:估值与准入
    // ------------------------------------------------------------------

    /// <summary>码流对齐粒度(相机实测 <c>ispe</c> 1616×1080 的码流是 1664×1088)。</summary>
    private const int CodedAlignment = 16;

    /// <summary>行距对齐粒度(保守上界)。</summary>
    private const int StrideAlignment = 64;

    /// <summary>每块瓦片计两份表面(解码帧 + 解码器表面池保留的一份);保守估值,不是使用量上界。</summary>
    private const int NativeSurfaceCopies = 2;

    /// <summary>
    /// 估算快速 HEIF 主图解码的原生平面临时内存(纯计算):全部瓦片的 YUV 平面按 16 像素码流对齐、
    /// 64 字节行距对齐计,再乘 <see cref="NativeSurfaceCopies"/>;携带 ICC 的源另加转换中间图。
    /// </summary>
    /// <remarks>
    /// 按全瓦片估算:解码始终是全瓦片原生解码,与最终展示(代理)面积无关(<paramref name="maxLongEdge"/> 只影响 ICC 中间图)。
    /// 最终展示缓冲不计——调用方的解码准入已按产物尺寸预留。
    /// 结果是**估算**而非测量:pvhevc/FFmpeg 的缓冲与 DPB 随码流变化,两份表面只是保守取值,不保证覆盖实际峰值。
    /// </remarks>
    public static HeifScratchEstimate EstimateScratch(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace = ImageColorSpace.Srgb)
    {
        ArgumentNullException.ThrowIfNull(container);

        var bits = Math.Max(
            container.PixelInfo.BitsPerChannel.Count > 0 ? container.PixelInfo.BitsPerChannel[0] : 8,
            container.PixelInfo.LumaBits);
        var sampleBytes = bits > 8 ? 2 : 1;

        var tiles = container.Tiles;
        long planeBytes = 0;
        for (var index = 0; index < tiles.Count; index++)
        {
            var tile = tiles[index];
            if (tile.Width <= 0 || tile.Height <= 0) continue;
            planeBytes += TilePlaneBytes(tile.Width, tile.Height, container.ChromaFormat, sampleBytes);
        }

        planeBytes *= NativeSurfaceCopies;

        long iccBytes = 0;
        if (container.Color.HasIccProfile)
        {
            var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);
            var wideCodes = bits > 8 && encoding is PixelEncoding.RgbaF16 or PixelEncoding.Rgba8;
            var pixels = (long)targetWidth * targetHeight;
            iccBytes = pixels * (wideCodes ? 8 : 4);
            if (encoding == PixelEncoding.Rgba8 && rgba8ColorSpace != ImageColorSpace.DisplayP3)
                iccBytes += pixels * 4;
        }

        return new HeifScratchEstimate(planeBytes, iccBytes);
    }

    private static long TilePlaneBytes(int width, int height, int chromaFormat, int sampleBytes)
    {
        var codedWidth = Align(width, CodedAlignment);
        var codedHeight = Align(height, CodedAlignment);
        var strideY = Align(codedWidth * sampleBytes, StrideAlignment);

        long chromaWidth, chromaHeight;
        switch (chromaFormat)
        {
            case 0:
                chromaWidth = 0;
                chromaHeight = 0;
                break;
            case 3:
                chromaWidth = codedWidth;
                chromaHeight = codedHeight;
                break;
            case 2:
                chromaWidth = (codedWidth + 1) / 2;
                chromaHeight = codedHeight;
                break;
            case 1:
                chromaWidth = (codedWidth + 1) / 2;
                chromaHeight = (codedHeight + 1) / 2;
                break;
            default:
                // 未知色度格式按 4:4:4 估(最大平面),不按 4:2:0 低估
                chromaWidth = codedWidth;
                chromaHeight = codedHeight;
                break;
        }

        var strideC = Align(chromaWidth * sampleBytes, StrideAlignment);
        return (strideY * codedHeight) + (2 * strideC * chromaHeight);
    }

    private static long Align(long value, int alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>
    /// 为整幅主图的瓦片解码申请原生平面临时内存(入解码闸门前):P0 由 Governor 豁免放行,
    /// 非 P0 预算不足抛 <see cref="PhotoViewer.Core.Memory.MemoryAdmissionException"/> 而不返回 null——返回 null 会让调用方回落 libheif,
    /// 再分配一份同量级原生内存。未注入预算源时全放行。
    /// </summary>
    private static MemoryGovernor.AdmissionPermit? AcquirePlaneBudget(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace)
    {
        var estimate = EstimateScratch(container, maxLongEdge, encoding, rgba8ColorSpace);
        if (estimate.TotalBytes <= 0) return null;

        if (MemoryGovernor.TryAcquire(estimate.TotalBytes, DecodeContext.Priority, out var permit)) return permit;

        throw AdmissionDenied(estimate.TotalBytes);
    }

    private static PhotoViewer.Core.Memory.MemoryAdmissionException AdmissionDenied(long totalBytes)
        => new(
            "HEIF 原生解码内存预算不足:需预留 " + (totalBytes >> 20) + "MB,"
            + "级别 " + MemoryGovernor.CurrentLevel + ",优先级 " + DecodeContext.Priority,
            totalBytes);

    /// <summary>契约自检入口：按真实 P3 准入语义验证预算拒绝抛 <see cref="PhotoViewer.Core.Memory.MemoryAdmissionException"/>。</summary>
    internal static void EnsurePlaneBudgetForTest(long totalBytes)
    {
        if (MemoryGovernor.TryAcquire(totalBytes, DecodePriority.P3_Background, out var permit))
        {
            permit!.Dispose();
            return;
        }

        throw AdmissionDenied(totalBytes);
    }

    // ------------------------------------------------------------------
    // 解码与转换
    // ------------------------------------------------------------------

    private static DecodedImage? DecodeContainer(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out string? fallbackReason)
    {
        fallbackReason = null;
        var tiles = container.Tiles;
        if (tiles.Count == 0)
        {
            fallbackReason = "容器没有可解码的瓦片";
            return null;
        }

        var inFlight = HeifDecodeStats.Enter();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 原生平面临时内存准入(全瓦片估值,入闸门前;P0 豁免,非 P0 拒批抛 OOM 不回落)。
            // using 覆盖平面存活期:finally 先 ReturnContexts(平面指针失效),再由 using 归还预留。
            using var planePermit = AcquirePlaneBudget(container, maxLongEdge, encoding, rgba8ColorSpace);

            // 硬件只作加速层:先在支持面内尝试,未命中、失败或产物校验不符时无缝走 CPU pvhevc 路径。
            if (s_hardwareDecoder is { } hardware && hardware.CanDecode(container))
            {
                var hardwareResult = DecodeHardware(
                    container, maxLongEdge, encoding, rgba8ColorSpace, inFlight, cancellationToken, out var hardwareReason);
                if (hardwareResult is not null) return hardwareResult;
                cancellationToken.ThrowIfCancellationRequested();
                if (!EnsureInitialized())
                {
                    fallbackReason = hardwareReason ?? "pvhevc 不可用";
                    return null;
                }
            }
            else if (!EnsureInitialized())
            {
                fallbackReason = "pvhevc 不可用";
                return null;
            }

            var reserved = Math.Min(tiles.Count, s_settings.MaxConcurrentContexts);
            Admission? admission = null;
            var frames = new Slot[tiles.Count];
            try
            {
                admission = Admit(reserved, cancellationToken, out var gateMs, out var contextsMs);
                cancellationToken.ThrowIfCancellationRequested();
                var tilesStart = System.Diagnostics.Stopwatch.GetTimestamp();
                var failure = DecodeTiles(container, frames, admission.Lane, cancellationToken);
                var tilesDone = System.Diagnostics.Stopwatch.GetTimestamp();
                if (failure is not null)
                {
                    fallbackReason = failure;
                    return null;
                }

                var result = Convert(container, frames, maxLongEdge, encoding, rgba8ColorSpace, cancellationToken, out fallbackReason);
                HeifDecodeStats.Record(
                    inFlight,
                    admission.Lane == DecodeLane.Current,
                    gateMs,
                    contextsMs,
                    Ms(tilesStart, tilesDone),
                    Ms(tilesDone, System.Diagnostics.Stopwatch.GetTimestamp()));
                return result;
            }
            finally
            {
                // 先收回上下文(平面指针随之失效),using 随后归还预留
                ReturnContexts(frames);
                admission?.Dispose();
            }
        }
        finally
        {
            HeifDecodeStats.Leave();
        }
    }

    /// <summary>两个时间戳之间的毫秒数。</summary>
    private static double Ms(long from, long to)
        => (to - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>一块瓦片的解码结果:持有的上下文(平面指针在其上有效)与帧描述。</summary>
    private struct Slot
    {
        public IntPtr Context;
        public NativeFrame Frame;
        public int Index;
    }

    /// <summary>并行解码全部瓦片;成功返回 null,失败返回原因(已回收失败的上下文)。</summary>
    private static unsafe string? DecodeTiles(HeifContainer container, Slot[] frames, DecodeLane lane, CancellationToken cancellationToken)
    {
        string? failure = null;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = TileParallelism(container.Tiles.Count, lane),
            CancellationToken = cancellationToken,
        };

        try
        {
            Parallel.For(0, container.Tiles.Count, options, (index, state) =>
            {
                if (Volatile.Read(ref failure) is not null)
                {
                    state.Stop();
                    return;
                }

                var tile = container.Tiles[index];
                if (!TryRentContext(out var context))
                {
                    Interlocked.CompareExchange(ref failure, "pvhevc 无法创建解码上下文", null);
                    state.Stop();
                    return;
                }

                var frame = new NativeFrame();
                int status;
                fixed (byte* stream = tile.AnnexB)
                {
                    status = pv_hevc_decode(context, stream, tile.AnnexB.Length, &frame);
                }

                if (status != 0)
                {
                    var message = Marshal.PtrToStringUTF8(pv_hevc_last_error(context));
                    // 解码失败的上下文状态未知,直接关闭不再入池。
                    pv_hevc_close(context);
                    Interlocked.CompareExchange(
                        ref failure,
                        "pvhevc 解码瓦片失败(" + status + "):" + (string.IsNullOrEmpty(message) ? "无附加信息" : message),
                        null);
                    state.Stop();
                    return;
                }

                if (ValidateFrame(container, tile, frame) is { } mismatch)
                {
                    pv_hevc_close(context);
                    Interlocked.CompareExchange(ref failure, mismatch, null);
                    state.Stop();
                    return;
                }

                frames[index] = new Slot { Context = context, Frame = frame, Index = index };
            });
        }
        catch (OperationCanceledException)
        {
            // 取消是控制流:先把手上的上下文收回,再原样抛出。
            ReturnContexts(frames);
            throw;
        }

        return failure;
    }

    /// <summary>
    /// 校验解码帧与容器声明一致:有效区域覆盖瓦片 <c>ispe</c>、位深与色度采样格式一致。
    /// </summary>
    /// <returns>不一致时的原因;一致为 null。</returns>
    private static string? ValidateFrame(HeifContainer container, HeifTile tile, in NativeFrame frame)
    {
        if (frame.Width < tile.Width || frame.Height < tile.Height)
        {
            return "瓦片 " + tile.Column + "," + tile.Row + " 解码尺寸 " + frame.Width + "x" + frame.Height
                + " 小于声明的 " + tile.Width + "x" + tile.Height;
        }

        if (frame.BitDepth is not (8 or 10 or 12)) return "解码位深 " + frame.BitDepth + " 不受支持";

        var bytesPerSample = frame.BitDepth > 8 ? 2 : 1;
        if (frame.StrideY < (long)frame.Width * bytesPerSample) return "解码亮度跨距小于有效宽度";
        if (frame.ChromaFormat != 0)
        {
            var chromaMinimum = 4 * bytesPerSample;
            if (frame.StrideCb < chromaMinimum || frame.StrideCr < chromaMinimum) return "解码色度跨距过小";
        }

        if (frame.ChromaFormat != container.ChromaFormat)
        {
            return "解码色度格式 " + frame.ChromaFormat + " 与容器声明 " + container.ChromaFormat + " 不一致";
        }

        var declaredBits = container.PixelInfo.BitsPerChannel;
        if (declaredBits.Count > 0 && declaredBits[0] != frame.BitDepth)
        {
            return "解码位深 " + frame.BitDepth + " 与容器 pixi 声明 " + declaredBits[0] + " 不一致";
        }

        return null;
    }

    /// <summary>把已解码的 YUV 平面一次性转成目标编码的展示缓冲。</summary>
    private static DecodedImage? Convert(
        HeifContainer container,
        Slot[] frames,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out string? fallbackReason)
    {
        fallbackReason = null;
        var yuvTiles = new YuvTile[frames.Length];
        for (var index = 0; index < frames.Length; index++)
        {
            var slot = frames[index];
            if (slot.Context == IntPtr.Zero)
            {
                fallbackReason = "瓦片解码结果缺失";
                return null;
            }

            var tile = container.Tiles[slot.Index];
            yuvTiles[index] = new YuvTile
            {
                Y = slot.Frame.Y,
                Cb = slot.Frame.Cb,
                Cr = slot.Frame.Cr,
                StrideY = slot.Frame.StrideY,
                StrideCb = slot.Frame.StrideCb,
                StrideCr = slot.Frame.StrideCr,
                Column = tile.PixelX,
                Row = tile.PixelY,
                Width = tile.Width,
                Height = tile.Height,
            };
        }

        var first = frames[0].Frame;
        var source = BuildYuvImage(yuvTiles, container.Width, container.Height, container.Color, first);
        var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);

        // 帧缓冲字节数只用于上下文池的内存记账(空闲上下文按此估算占用)。
        Volatile.Write(ref s_lastFrameBytes, FrameBytes(first));

        return Encode(
            source,
            targetWidth,
            targetHeight,
            encoding,
            rgba8ColorSpace,
            container.ExifOrientation,
            container.Width,
            container.Height,
            cancellationToken,
            out fallbackReason);
    }

    /// <summary>
    /// 尝试平台硬件解码:成功且产物校验通过时直接编码返回,否则给出原因交由 CPU 路径继续。
    /// </summary>
    /// <remarks>
    /// 硬件平面由 <c>lease</c> 保活:编码与校验都在 <c>using</c> 作用域内完成,任何提前返回都会释放租约。
    /// 解码器抛出的非取消异常按"硬件不可用"处理,不打断调用方的 CPU 回退。
    /// </remarks>
    /// <returns>成功返回目标编码的图像;未命中、失败或编码失败返回 null。</returns>
    private static DecodedImage? DecodeHardware(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        int inFlight,
        CancellationToken cancellationToken,
        out string? reason)
    {
        reason = null;
        var hardware = s_hardwareDecoder;
        if (hardware is null) return null;

        // 整图硬解路径:硬解瓦片在显存内完成拼接/色彩/缩放,完全不落回 YUV 平面。
        // 未实现、未命中或失败时继续走原有瓦片路径;TryDecodeTiles 分支保持原样。
        if (hardware is IHeifHardwareImageDecoder imageDecoder)
        {
            var (imageWidth, imageHeight) = TargetSize(container, maxLongEdge);
            DecodedImage? gpuImage = null;
            var imageStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (imageDecoder.TryDecodeImage(
                        container,
                        imageWidth,
                        imageHeight,
                        encoding,
                        rgba8ColorSpace,
                        cancellationToken,
                        out gpuImage,
                        out reason))
                {
                    var imageDone = System.Diagnostics.Stopwatch.GetTimestamp();
                    HeifDecodeStats.Record(
                        inFlight,
                        LaneOf() == DecodeLane.Current,
                        0,
                        0,
                        Ms(imageStart, imageDone),
                        Ms(imageDone, System.Diagnostics.Stopwatch.GetTimestamp()));
                    return gpuImage;
                }
            }
            catch (OperationCanceledException)
            {
                gpuImage?.Release();
                throw;
            }
            catch (Exception exception)
            {
                gpuImage?.Release();
                gpuImage = null;
                reason = "硬件整图解码异常:" + exception.Message;
            }

            // 返回 false 时实现不应留下产物;防御性回收,避免失败路径泄漏租约。
            gpuImage?.Release();
            cancellationToken.ThrowIfCancellationRequested();
        }

        YuvTile[] hardwareTiles = Array.Empty<YuvTile>();
        var frameInfo = default(HeifHardwareFrameInfo);
        IDisposable? lease = null;
        var decoded = false;
        var tilesStart = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            decoded = hardware.TryDecodeTiles(
                container, out hardwareTiles, out frameInfo, out lease, cancellationToken, out reason);
        }
        catch (OperationCanceledException)
        {
            lease?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            lease?.Dispose();
            lease = null;
            decoded = false;
            reason = "硬件解码异常:" + exception.Message;
        }

        var tilesDone = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!decoded)
        {
            lease?.Dispose();
            return null;
        }

        using (lease)
        {
            if (ValidateHardwareFrame(container, hardwareTiles, frameInfo) is { } mismatch)
            {
                reason = mismatch;
                return null;
            }

            var source = BuildYuvImage(hardwareTiles, container.Width, container.Height, container.Color, frameInfo);
            var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);
            var result = Encode(
                source,
                targetWidth,
                targetHeight,
                encoding,
                rgba8ColorSpace,
                container.ExifOrientation,
                container.Width,
                container.Height,
                cancellationToken,
                out reason);
            if (result is null) return null;

            HeifDecodeStats.Record(
                inFlight,
                LaneOf() == DecodeLane.Current,
                0,
                0,
                Ms(tilesStart, tilesDone),
                Ms(tilesDone, System.Diagnostics.Stopwatch.GetTimestamp()));
            return result;
        }
    }

    /// <summary>
    /// 校验硬件产物与容器声明一致:瓦片数量与顺序、每块的有效尺寸与画布位置、位深与色度格式。
    /// </summary>
    /// <returns>不一致时的原因;一致为 null。</returns>
    private static string? ValidateHardwareFrame(
        HeifContainer container,
        YuvTile[] tiles,
        in HeifHardwareFrameInfo frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return "硬件解码帧尺寸非法";
        if (frame.BitDepth is not (8 or 10 or 12)) return "硬件解码位深 " + frame.BitDepth + " 不受支持";

        var declaredBits = container.PixelInfo.BitsPerChannel;
        if (declaredBits.Count > 0 && declaredBits[0] != frame.BitDepth)
        {
            return "硬件解码位深 " + frame.BitDepth + " 与容器 pixi 声明 " + declaredBits[0] + " 不一致";
        }

        if (frame.ChromaFormat != container.ChromaFormat)
        {
            return "硬件解码色度格式 " + frame.ChromaFormat + " 与容器声明 " + container.ChromaFormat + " 不一致";
        }

        if (tiles.Length != container.Tiles.Count)
        {
            return "硬件解码瓦片数 " + tiles.Length + " 与容器声明 " + container.Tiles.Count + " 不一致";
        }

        for (var index = 0; index < tiles.Length; index++)
        {
            var tile = tiles[index];
            var declared = container.Tiles[index];
            if (tile.Width != declared.Width || tile.Height != declared.Height)
            {
                return "硬件解码瓦片 " + index + " 有效尺寸 " + tile.Width + "x" + tile.Height
                    + " 与声明 " + declared.Width + "x" + declared.Height + " 不一致";
            }

            if (tile.Column != declared.PixelX || tile.Row != declared.PixelY)
            {
                return "硬件解码瓦片 " + index + " 位置 " + tile.Column + "," + tile.Row
                    + " 与声明 " + declared.PixelX + "," + declared.PixelY + " 不一致";
            }

            if (tile.Y == IntPtr.Zero) return "硬件解码瓦片 " + index + " 亮度平面为空";
            if (frame.ChromaFormat != 0 && (tile.Cb == IntPtr.Zero || tile.Cr == IntPtr.Zero))
            {
                return "硬件解码瓦片 " + index + " 色度平面为空";
            }
        }

        return null;
    }

    /// <summary>
    /// 解码一块 <c>thmb</c> 缩略图项并转成目标尺寸(目标尺寸由主图画布折算,与主图路径逐像素对齐)。
    /// </summary>
    /// <remarks>
    /// 相机把 1616×1080 项编码成 1664×1088 的码流(16 像素对齐),有效区域是 <c>ispe</c>:
    /// 与 libheif 一致,只取左上角 <c>ispe</c> 大小,多处的高度/宽度由 <see cref="YuvTile"/> 的有效尺寸声明。
    /// </remarks>
    private static unsafe DecodedImage? DecodeItem(
        HeifContainer container,
        HeifCodedImage item,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out string? reason)
    {
        reason = null;
        var admission = Admit(1, cancellationToken, out _, out _);
        var frames = new Slot[1];
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryRentContext(out var context))
            {
                reason = "pvhevc 无法创建解码上下文";
                return null;
            }

            var frame = new NativeFrame();
            int status;
            fixed (byte* stream = item.AnnexB)
            {
                status = pv_hevc_decode(context, stream, item.AnnexB.Length, &frame);
            }

            if (status != 0)
            {
                var message = Marshal.PtrToStringUTF8(pv_hevc_last_error(context));
                pv_hevc_close(context);
                reason = "缩略图项解码失败(" + status + "):" + (string.IsNullOrEmpty(message) ? "无附加信息" : message);
                return null;
            }

            if (ValidateItemFrame(item, frame) is { } mismatch)
            {
                pv_hevc_close(context);
                reason = mismatch;
                return null;
            }

            frames[0] = new Slot { Context = context, Frame = frame, Index = 0 };

            var tile = new YuvTile
            {
                Y = frame.Y,
                Cb = frame.Cb,
                Cr = frame.Cr,
                StrideY = frame.StrideY,
                StrideCb = frame.StrideCb,
                StrideCr = frame.StrideCr,
                Column = 0,
                Row = 0,
                Width = item.Width,
                Height = item.Height,
            };
            var source = BuildYuvImage(new[] { tile }, item.Width, item.Height, item.Color, frame);

            Volatile.Write(ref s_lastFrameBytes, FrameBytes(frame));

            return Encode(
                source,
                targetWidth,
                targetHeight,
                encoding,
                rgba8ColorSpace,
                item.ExifOrientation,
                container.Width,
                container.Height,
                cancellationToken,
                out reason);
        }
        finally
        {
            ReturnContexts(frames);
            admission.Dispose();
        }
    }

    /// <summary>校验缩略图项的解码帧与该项自身声明(<c>ispe</c>/<c>hvcC</c>/<c>pixi</c>)一致。</summary>
    /// <returns>不一致时的原因;一致为 null。</returns>
    private static string? ValidateItemFrame(HeifCodedImage item, in NativeFrame frame)
    {
        if (frame.Width < item.Width || frame.Height < item.Height)
        {
            return "缩略图项 " + item.ItemId + " 解码尺寸 " + frame.Width + "x" + frame.Height
                + " 小于声明的 " + item.Width + "x" + item.Height;
        }

        if (frame.BitDepth is not (8 or 10 or 12)) return "缩略图项解码位深 " + frame.BitDepth + " 不受支持";

        var bytesPerSample = frame.BitDepth > 8 ? 2 : 1;
        if (frame.StrideY < (long)frame.Width * bytesPerSample) return "缩略图项亮度跨距小于解码宽度";
        if (frame.ChromaFormat != 0)
        {
            var chromaMinimum = 4 * bytesPerSample;
            if (frame.StrideCb < chromaMinimum || frame.StrideCr < chromaMinimum) return "缩略图项色度跨距过小";
        }

        if (frame.ChromaFormat != item.ChromaFormat)
        {
            return "缩略图项解码色度 " + frame.ChromaFormat + " 与 hvcC 声明 " + item.ChromaFormat + " 不一致";
        }

        var declaredBits = item.PixelInfo.BitsPerChannel;
        if (declaredBits.Count > 0 && declaredBits[0] != frame.BitDepth)
        {
            return "缩略图项解码位深 " + frame.BitDepth + " 与 pixi 声明 " + declaredBits[0] + " 不一致";
        }

        return null;
    }

    /// <summary>按解码帧与容器/项的色彩声明组装转换输入。</summary>
    private static YuvImage BuildYuvImage(
        YuvTile[] tiles,
        int canvasWidth,
        int canvasHeight,
        HeifColorInfo color,
        in NativeFrame frame)
        => BuildYuvImage(
            tiles,
            canvasWidth,
            canvasHeight,
            color,
            frame.BitDepth,
            frame.ChromaFormat,
            frame.Matrix,
            frame.Primaries,
            frame.Transfer,
            frame.FullRange != 0);

    /// <summary>按硬件帧描述与容器/项的色彩声明组装转换输入。</summary>
    private static YuvImage BuildYuvImage(
        YuvTile[] tiles,
        int canvasWidth,
        int canvasHeight,
        HeifColorInfo color,
        in HeifHardwareFrameInfo frame)
        => BuildYuvImage(
            tiles,
            canvasWidth,
            canvasHeight,
            color,
            frame.BitDepth,
            frame.ChromaFormat,
            frame.Matrix,
            frame.Primaries,
            frame.Transfer,
            frame.FullRange);

    /// <summary>按位深、色度与码点组装转换输入:色彩优先取容器 nclx,缺失时回落到码流 VUI。</summary>
    private static YuvImage BuildYuvImage(
        YuvTile[] tiles,
        int canvasWidth,
        int canvasHeight,
        HeifColorInfo color,
        int bitDepth,
        int chromaFormat,
        int matrix,
        int primaries,
        int transfer,
        bool fullRange)
        => new()
        {
            Tiles = tiles,
            CanvasWidth = canvasWidth,
            CanvasHeight = canvasHeight,
            BitDepth = bitDepth,
            Chroma = chromaFormat switch
            {
                0 => HeifChromaSampling.Monochrome,
                2 => HeifChromaSampling.Yuv422,
                3 => HeifChromaSampling.Yuv444,
                _ => HeifChromaSampling.Yuv420,
            },
            // 色彩优先取容器 nclx(HEIF 权威声明),缺失时用码流 VUI 的码点。
            MatrixCode = color.HasNclx ? color.Matrix : matrix,
            PrimariesCode = color.HasNclx ? color.Primaries : primaries,
            TransferCode = color.HasNclx ? color.Transfer : transfer,
            FullRange = color.HasNclx ? color.FullRange : fullRange,
            // ICC 存在时优先级高于 nclx(HEIF 规定),由 Encode 走"码值 + 色彩引擎"出口。
            IccProfile = color.IccProfile,
        };

    /// <summary>把 YUV 平面一次性转成目标编码的展示缓冲(尺寸、编码与方向由调用方给定)。</summary>
    private static DecodedImage? Encode(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        int exifOrientation,
        int sourceWidth,
        int sourceHeight,
        CancellationToken cancellationToken,
        out string? fallbackReason)
    {
        fallbackReason = null;
        if (source.HasIccProfile)
        {
            return EncodeFromIcc(
                source,
                targetWidth,
                targetHeight,
                encoding,
                rgba8ColorSpace,
                exifOrientation,
                sourceWidth,
                sourceHeight,
                cancellationToken,
                out fallbackReason);
        }

        if (!YuvImageConverter.IsSupported(source, out var unsupported))
        {
            fallbackReason = unsupported;
            return null;
        }

        var linearHalf = encoding == PixelEncoding.RgbaF16;
        var bytesPerPixel = linearHalf ? 8 : 4;
        var stride = checked(targetWidth * bytesPerPixel);
        var buffer = ImageBufferPool.Rent(checked(stride * targetHeight));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? reason = null;
            var converted = encoding switch
            {
                PixelEncoding.RgbaF16 => YuvImageConverter.TryConvertToRgbaLinearF16(
                    source, targetWidth, targetHeight, buffer, stride, out reason),
                PixelEncoding.Rgba8 => YuvImageConverter.TryConvertToRgba8(
                    source, targetWidth, targetHeight, buffer, stride, rgba8ColorSpace, out reason),
                _ => YuvImageConverter.TryConvertToBgra32(
                    source, targetWidth, targetHeight, buffer, stride, out reason),
            };
            if (!converted)
            {
                ImageBufferPool.Return(buffer);
                fallbackReason = reason ?? "YUV 转换失败";
                return null;
            }

            return ImageBufferPool.CreateImage(
                buffer,
                targetWidth,
                targetHeight,
                stride,
                encoding,
                encoding switch
                {
                    PixelEncoding.RgbaF16 => ImageColorSpace.LinearSrgb,
                    PixelEncoding.Rgba8 => rgba8ColorSpace,
                    _ => ImageColorSpace.Srgb,
                },
                sourceWidth,
                sourceHeight,
                exifOrientation);
        }
        catch
        {
            ImageBufferPool.Return(buffer);
            throw;
        }
    }

    /// <summary>
    /// 携带 ICC 的源:先只做 YCbCr 反矩阵得到 ICC 空间内的编码值,再由色彩引擎(skcms)按 profile
    /// 一次转到目标编码,避免把广色域当 sRGB 解释。
    /// </summary>
    /// <remarks>
    /// 中间图取哪种位宽:8 位源用 8 位码值(不丢精度、峰值内存最小),10/12 位源用半浮点码值
    /// (避免先量化到 8 位再放大成浮点)。HDR(PQ/HLG)不在这里 tone map:直接给原因回落,
    /// 不把 HDR 当 SDR 输出。
    /// </remarks>
    private static DecodedImage? EncodeFromIcc(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        int exifOrientation,
        int sourceWidth,
        int sourceHeight,
        CancellationToken cancellationToken,
        out string? fallbackReason)
    {
        fallbackReason = null;
        if (source.TransferCode is 16 or 18)
        {
            fallbackReason = "ICC 与 HDR 传输特性(PQ/HLG)同时声明,不做 tone map,回落到平台 HEIF 解码";
            return null;
        }
        if (!YuvImageConverter.IsSupportedIccEncoded(source, out var unsupported))
        {
            fallbackReason = unsupported;
            return null;
        }

        var wideCodes = source.BitDepth > 8 &&
            (encoding == PixelEncoding.RgbaF16 || encoding == PixelEncoding.Rgba8);
        var stride = checked(targetWidth * (wideCodes ? 8 : 4));
        var buffer = ImageBufferPool.Rent(checked(stride * targetHeight));
        DecodedImage? coded = null;
        var owned = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? reason = null;
            var converted = wideCodes
                ? YuvImageConverter.TryConvertToIccEncodedRgbaF16(source, targetWidth, targetHeight, buffer, stride, out reason)
                : YuvImageConverter.TryConvertToIccEncodedBgra32(source, targetWidth, targetHeight, buffer, stride, out reason);
            if (!converted)
            {
                fallbackReason = reason ?? "YUV 转换失败";
                return null;
            }

            coded = ImageBufferPool.CreateImage(
                buffer,
                targetWidth,
                targetHeight,
                stride,
                wideCodes ? PixelEncoding.RgbaF16 : PixelEncoding.Bgra32,
                ImageColorSpace.Icc,
                sourceWidth,
                sourceHeight,
                exifOrientation,
                source.IccProfile);
            owned = false;

            return encoding switch
            {
                PixelEncoding.RgbaF16 => ColorEngine.ToScRgb16(coded, sourceWidth, sourceHeight, exifOrientation),
                PixelEncoding.Rgba8 => rgba8ColorSpace == ImageColorSpace.DisplayP3
                    ? ColorEngine.ToDisplayP3(coded)
                    : ToRgba8Srgb(coded, sourceWidth, sourceHeight, exifOrientation),
                _ => ColorEngine.ToSrgb8(coded),
            };
        }
        finally
        {
            if (owned) ImageBufferPool.Return(buffer);
            coded?.Release();
        }
    }

    /// <summary>
    /// ICC 空间 → 8 位 sRGB 的 RGBA 字节序:色彩引擎的 sRGB8 出口是 BGRA 布局,这里只换通道序,
    /// 不做任何再去一次的色彩换算。
    /// </summary>
    /// <param name="coded">ICC 空间内的中间图,调用方仍持有其租约。</param>
    /// <param name="sourceWidth">源(未旋转)全分辨率宽。</param>
    /// <param name="sourceHeight">源(未旋转)全分辨率高。</param>
    /// <param name="exifOrientation">待应用方向。</param>
    /// <returns>RGBA 字节序的 sRGB8;调用方持有租约。</returns>
    private static unsafe DecodedImage ToRgba8Srgb(DecodedImage coded, int sourceWidth, int sourceHeight, int exifOrientation)
    {
        using var srgb = ColorEngine.ToSrgb8(coded);
        var stride = checked(srgb.Width * 4);
        var buffer = ImageBufferPool.Rent(checked(stride * srgb.Height));
        try
        {
            var sourcePixels = srgb.Pixels;
            for (var row = 0; row < srgb.Height; row++)
            {
                var source = row * srgb.Stride;
                var target = row * stride;
                for (var x = 0; x < srgb.Width; x++, source += 4, target += 4)
                {
                    buffer[target] = sourcePixels[source + 2];
                    buffer[target + 1] = sourcePixels[source + 1];
                    buffer[target + 2] = sourcePixels[source];
                    buffer[target + 3] = 255;
                }
            }

            return ImageBufferPool.CreateImage(
                buffer,
                srgb.Width,
                srgb.Height,
                stride,
                PixelEncoding.Rgba8,
                ImageColorSpace.Srgb,
                sourceWidth,
                sourceHeight,
                exifOrientation);
        }
        catch
        {
            ImageBufferPool.Return(buffer);
            throw;
        }
    }

    /// <summary>目标尺寸:长边上限不小于画布长边时不重采样;否则按长边比例取整(与代理档口径一致)。</summary>
    private static (int Width, int Height) TargetSize(HeifContainer container, int? maxLongEdge)
    {
        var longEdge = Math.Max(container.Width, container.Height);
        if (maxLongEdge is not int limit || limit <= 0 || limit >= longEdge)
        {
            return (container.Width, container.Height);
        }

        var scale = (double)limit / longEdge;
        return (
            Math.Max(1, (int)Math.Round(container.Width * scale)),
            Math.Max(1, (int)Math.Round(container.Height * scale)));
    }

    /// <summary>一帧 YUV 平面的字节数(亮度 + 两路色度,按解码帧的宽高与位深)。</summary>
    private static int FrameBytes(in NativeFrame frame)
    {
        var bytesPerSample = frame.BitDepth > 8 ? 2 : 1;
        long chromaWidth = frame.ChromaFormat == 0 ? 0 : (frame.Width + 1) / 2;
        long chromaHeight = frame.ChromaFormat == 1 ? (frame.Height + 1) / 2 : frame.Height;
        if (frame.ChromaFormat == 3)
        {
            chromaWidth = frame.Width;
        }
        else if (frame.ChromaFormat == 0)
        {
            chromaHeight = 0;
        }

        var total = ((long)frame.Width * frame.Height + (2 * chromaWidth * chromaHeight)) * bytesPerSample;
        return total > int.MaxValue ? int.MaxValue : (int)total;
    }

    // ------------------------------------------------------------------
    // 排队通道:当前图 / 沿 P0 并行 / 普通后台
    // ------------------------------------------------------------------

    /// <summary>解码排队通道(数值越小越优先)。</summary>
    private enum DecodeLane
    {
        /// <summary>P0 当前照片:不等后台,可以用超出常规上限的上下文。</summary>
        Current = 0,
        /// <summary>翻页方向上即将上屏的预取:排普通后台之前,可在 P0 在解时继续跑(流水线要跑在前面)。</summary>
        Alongside = 1,
        /// <summary>其余后台解码。</summary>
        Background = 2,
    }

    /// <summary>
    /// 从当前异步上下文的解码票面定通道:没有票面(缩略图等)按普通后台。
    /// 票面可能被合并进同一条在途解码的 P0 请求提升,所以判票要现读,不能缓存在外层。
    /// </summary>
    private static DecodeLane LaneOf()
    {
        var ticket = DecodeContext.Current;
        if (ticket is null) return DecodeLane.Background;
        if (ticket.Priority == DecodePriority.P0_Current) return DecodeLane.Current;
        return ticket.Alongside ? DecodeLane.Alongside : DecodeLane.Background;
    }

    /// <summary>
    /// 一张图的瓦片并行度:瓦片各自单线程,并行度就是它同时抢几个核。
    /// P0 与沿 P0 并行全开;普通后台在 P0 在解时收窄(默认 2 路),把核让给当前图。
    /// </summary>
    /// <param name="tileCount">该图的瓦片数。</param>
    /// <param name="lane">入场所用通道。</param>
    /// <returns>并行度。</returns>
    private static int TileParallelism(int tileCount, DecodeLane lane)
    {
        var limit = Math.Min(tileCount, Environment.ProcessorCount);
        if (lane != DecodeLane.Background || s_settings.BackgroundTilesDuringCurrent <= 0) return limit;
        return Volatile.Read(ref s_currentImages) > 0
            ? Math.Min(limit, s_settings.BackgroundTilesDuringCurrent)
            : limit;
    }

    /// <summary>
    /// 解码入场:先取"同时在解的图像数"名额,再一次预留全部瓦片的解码上下文(全有或全无)。
    /// </summary>
    /// <remarks>
    /// P0 通道不等后台:图像名额直接放行,上下文用 <see cref="FastHeifOptions.MaxCurrentContextsExtra"/>(常规上限之外另算),
    /// 所以连翻时的整幅解码不会排在预取后面,也不会等后台释放上下文。
    /// 沿 P0 并行通道排在普通后台之前,且不受"P0 在解就让位"约束(它的意义就是在 P0 跑着的同时跑)。
    /// 普通后台在 P0 在解时让位(<see cref="FastHeifOptions.HoldBackgroundDuringCurrent"/>):只挡排队,不打断已开跑的图。
    /// 名额先图像后上下文,且上下文全有或全无,故不存在持有上下文等图像的反向等待,无死锁;
    /// 取消在任一步都归还已拿到的名额。
    /// </remarks>
    /// <param name="contextCount">本图要预留的上下文数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="gateMs">等图像名额耗时(ms)。</param>
    /// <param name="contextsMs">等上下文预留耗时(ms)。</param>
    /// <returns>释放即归还名额。</returns>
    private static Admission Admit(int contextCount, CancellationToken cancellationToken, out double gateMs, out double contextsMs)
    {
        var admission = new Admission { Lane = LaneOf() };
        var registered = admission.Lane;
        RegisterWaiter(registered);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            lock (s_admissionGate)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var lane = LaneOf();
                    if (lane != DecodeLane.Current && ImageSlotBusyLocked(lane))
                    {
                        Monitor.Wait(s_admissionGate, AdmissionPollMs);
                        continue;
                    }

                    if (lane == DecodeLane.Current) s_currentImages++;
                    else s_backgroundImages++;
                    admission.ImageAdmitted = true;
                    admission.ImageOnCurrentChannel = lane == DecodeLane.Current;
                    admission.Lane = lane;
                    break;
                }
            }

            gateMs = Ms(start, System.Diagnostics.Stopwatch.GetTimestamp());
            var contextsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (s_admissionGate)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var lane = LaneOf();
                    if (lane == DecodeLane.Current)
                    {
                        if (s_currentContexts + contextCount > s_settings.MaxCurrentContexts)
                        {
                            Monitor.Wait(s_admissionGate, AdmissionPollMs);
                            continue;
                        }

                        s_currentContexts += contextCount;
                        admission.ContextsOnCurrentChannel = true;
                    }
                    else
                    {
                        if (s_backgroundContexts + contextCount > s_settings.MaxConcurrentContexts
                            || s_waitingCurrent > 0
                            || (lane == DecodeLane.Background
                                && (s_waitingAlongside > 0 || (s_settings.HoldBackgroundDuringCurrent && s_currentImages > 0))))
                        {
                            Monitor.Wait(s_admissionGate, AdmissionPollMs);
                            continue;
                        }

                        s_backgroundContexts += contextCount;
                        admission.ContextsOnCurrentChannel = false;
                    }

                    admission.Contexts = contextCount;
                    admission.Lane = lane;
                    break;
                }
            }

            contextsMs = Ms(contextsStart, System.Diagnostics.Stopwatch.GetTimestamp());
            return admission;
        }
        catch
        {
            admission.Dispose();
            throw;
        }
        finally
        {
            UnregisterWaiter(registered);
        }
    }

    /// <summary>图像名额是否已满(按通道);调用方须持有 <see cref="s_admissionGate"/>。</summary>
    private static bool ImageSlotBusyLocked(DecodeLane lane)
        => s_backgroundImages >= s_settings.MaxConcurrentImages
            || s_waitingCurrent > 0
            || (lane == DecodeLane.Background
                && (s_waitingAlongside > 0 || (s_settings.HoldBackgroundDuringCurrent && s_currentImages > 0)));

    /// <summary>登记"有该通道的请求在等",让更低优先级的请求先让开。</summary>
    private static void RegisterWaiter(DecodeLane lane)
    {
        switch (lane)
        {
            case DecodeLane.Current:
                Interlocked.Increment(ref s_waitingCurrent);
                break;
            case DecodeLane.Alongside:
                Interlocked.Increment(ref s_waitingAlongside);
                break;
        }
    }

    /// <summary>注销等待登记。</summary>
    private static void UnregisterWaiter(DecodeLane lane)
    {
        switch (lane)
        {
            case DecodeLane.Current:
                Interlocked.Decrement(ref s_waitingCurrent);
                break;
            case DecodeLane.Alongside:
                Interlocked.Decrement(ref s_waitingAlongside);
                break;
        }
    }

    /// <summary>一次解码入场拿到的名额;释放时归还(先归还上下文,再释放本对象)。</summary>
    private sealed class Admission : IDisposable
    {
        private int _disposed;

        /// <summary>入场所用通道(决定瓦片并行度)。</summary>
        public DecodeLane Lane;

        /// <summary>图像名额是否已拿到。</summary>
        public bool ImageAdmitted;

        /// <summary>图像名额记在 P0 通道。</summary>
        public bool ImageOnCurrentChannel;

        /// <summary>上下文名额是否记在 P0 通道。</summary>
        public bool ContextsOnCurrentChannel;

        /// <summary>预留的上下文个数;0 = 尚未预留。</summary>
        public int Contexts;

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (s_admissionGate)
            {
                if (ImageAdmitted)
                {
                    if (ImageOnCurrentChannel) s_currentImages--;
                    else s_backgroundImages--;
                }

                if (Contexts > 0)
                {
                    if (ContextsOnCurrentChannel) s_currentContexts -= Contexts;
                    else s_backgroundContexts -= Contexts;
                }

                Monitor.PulseAll(s_admissionGate);
            }
        }
    }

    /// <summary>读取布尔型环境变量(压测对照实验用);缺省取 <paramref name="fallback"/>。</summary>
    private static bool EnvFlag(string name, bool fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return raw.Trim().ToLowerInvariant() is not ("0" or "false" or "off");
    }

    /// <summary>读取整数型环境变量(压测对照实验用);缺省或非法取 <paramref name="fallback"/>。</summary>
    private static int EnvInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

    // ------------------------------------------------------------------
    // 初始化与上下文池
    // ------------------------------------------------------------------

    /// <summary>
    /// 一次性配置 pvhevc 的加载方式与解码并发上限,须在首次解码前调用。
    /// </summary>
    /// <remarks>
    /// 共享工程不假定任何平台的原生库位置:未调用本方法的平台按 <c>DllImport("pvhevc")</c> 的默认探测加载
    /// (Windows 即应用目录下的 <c>pvhevc.dll</c>,Android 即 APK 的 native 库目录),完全不受本类影响;
    /// 需要自定义路径(例如单文件发布解包目录)的平台在启动时传入 <see cref="FastHeifOptions.LoadLibrary"/>。
    /// 解析器注册在共享程序集上且只认 <c>pvhevc</c> 这个名字,不影响同程序集的其它原生依赖。
    /// 每个进程只允许调用一次。
    /// </remarks>
    /// <param name="options">加载方式与并发上限。</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">解码器已初始化或已配置过。</exception>
    public static void Configure(FastHeifOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (s_initializationGate)
        {
            if (s_initialized)
            {
                throw new InvalidOperationException("FastHeifDecoder 已初始化,Configure 必须在首次解码前调用。");
            }
            if (s_configured != 0)
            {
                throw new InvalidOperationException("FastHeifDecoder 只能配置一次。");
            }

            s_settings = CreateSettings(options);
            if (options.LoadLibrary is not null)
            {
                s_libraryLoader = options.LoadLibrary;
                InstallResolver(options.LoadLibrary);
            }
            s_configured = 1;
        }
    }

    /// <summary>
    /// 串行完成一次性初始化:解析器安装 + 首次 open/close。
    /// </summary>
    /// <remarks>
    /// 并行首用会让多个线程同时触发解码器的全局初始化,现场见过一次并行首解抛异常;
    /// 因此先单线程打开再关闭一个上下文,后续并行解码不受影响。
    /// </remarks>
    /// <returns>DLL 与解码器可用时为 true。</returns>
    private static bool EnsureInitialized()
    {
        if (s_initialized) return s_available;
        lock (s_initializationGate)
        {
            if (s_initialized) return s_available;
            try
            {
                s_available = pv_hevc_version() != 0;
                if (s_available)
                {
                    var context = pv_hevc_open(1);
                    if (context != IntPtr.Zero) pv_hevc_close(context);
                    else s_available = false;
                }
            }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                s_available = false;
                Log.LogWarning(exception, "[FastHeifDecoder] pvhevc.dll 不可用");
            }

            MemoryGovernor.Register(s_memoryClient);
            s_initialized = true;
            return s_available;
        }
    }

    /// <summary>
    /// 安装平台注入的 pvhevc 加载器:只接管名字为 <c>pvhevc</c> 的导入,其余交回默认探测;
    /// 加载器返回 0 时同样交回默认探测。
    /// </summary>
    /// <remarks>同一程序集只允许一个 <c>DllImport</c> 解析器,已被占用时记录一条诊断并保留默认探测。</remarks>
    private static void InstallResolver(Func<IntPtr> loadLibrary)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(FastHeifDecoder).Assembly, (name, _, _) =>
                string.Equals(name, LibraryName, StringComparison.OrdinalIgnoreCase)
                    ? loadLibrary()
                    : IntPtr.Zero);
        }
        catch (InvalidOperationException exception)
        {
            Log.LogDebug("[FastHeifDecoder] 程序集已有 DllImport 解析器,改用默认探测:" + exception.Message);
        }
    }

    /// <summary>取一个上下文:优先复用池中空闲实例,池空时新建。</summary>
    private static bool TryRentContext(out IntPtr context)
    {
        lock (s_poolGate)
        {
            if (s_idleContexts.Count > 0)
            {
                context = s_idleContexts.Pop();
                return true;
            }
        }

        context = pv_hevc_open(1);
        return context != IntPtr.Zero;
    }

    /// <summary>归还一批瓦片持有的上下文(整幅解码结束后一次归还)。</summary>
    private static void ReturnContexts(Slot[] frames)
    {
        for (var index = 0; index < frames.Length; index++)
        {
            var context = frames[index].Context;
            if (context == IntPtr.Zero) continue;
            frames[index].Context = IntPtr.Zero;
            ReturnContext(context);
        }
    }

    /// <summary>归还一个上下文:池未满则入池复用,否则关闭。</summary>
    private static void ReturnContext(IntPtr context)
    {
        if (context == IntPtr.Zero) return;
        lock (s_poolGate)
        {
            if (s_idleContexts.Count < s_settings.MaxIdleContexts)
            {
                s_idleContexts.Push(context);
                return;
            }
        }

        pv_hevc_close(context);
    }

    /// <summary>关闭全部空闲上下文(压力修剪;不阻塞)。</summary>
    private static void TrimIdleContexts()
    {
        IntPtr[] idle;
        lock (s_poolGate)
        {
            if (s_idleContexts.Count == 0) return;
            idle = s_idleContexts.ToArray();
            s_idleContexts.Clear();
        }

        foreach (var context in idle) pv_hevc_close(context);
    }

    private static int IdleContextCount
    {
        get
        {
            lock (s_poolGate) return s_idleContexts.Count;
        }
    }

    /// <summary>
    /// 空闲解码上下文的内存记账:空闲上下文按其内部帧缓冲(最近一帧的平面字节数)估算占用,
    /// 压力 Caution 起全部关闭。
    /// </summary>
    private sealed class IdleContextMemoryClient : IMemoryClient
    {
        public string Name => "HevcContexts";

        public long FootprintBytes => (long)IdleContextCount * Volatile.Read(ref s_lastFrameBytes);

        public void Trim(PressureLevel level)
        {
            if (level < PressureLevel.Caution) return;
            TrimIdleContexts();
        }
    }
}

/// <summary>
/// 快速 HEIF 主图解码的原生平面临时内存估值(纯计算,不是测量)。
/// <see cref="PlaneBytes"/> = 全部瓦片的 YUV 平面(含对齐与两份表面);<see cref="IccIntermediateBytes"/> = ICC 转换中间图。
/// 不含最终展示缓冲——那部分由调用方的解码准入按产物尺寸预留。
/// </summary>
public readonly record struct HeifScratchEstimate(long PlaneBytes, long IccIntermediateBytes)
{
    /// <summary>需要向 <see cref="MemoryGovernor"/> 预留的合计字节。</summary>
    public long TotalBytes => PlaneBytes + IccIntermediateBytes;
}

/// <summary>
/// pvhevc 原生库加载方式与解码并发的可选配置;未调用 <see cref="FastHeifDecoder.Configure"/> 时全部取默认值。
/// </summary>
public sealed class FastHeifOptions
{
    /// <summary>
    /// 打开 pvhevc 原生库并返回模块句柄;null 表示交给默认 DllImport 探测(应用目录同名的 <c>pvhevc</c> 库)。
    /// 回调返回 <see cref="IntPtr.Zero"/> 时同样退回默认探测。
    /// </summary>
    public Func<IntPtr>? LoadLibrary { get; init; }

    /// <summary>空闲上下文池上限;超出上限的归还即关闭,避免空闲解码器长占内存。</summary>
    public int MaxIdleContexts { get; init; } = 6;

    /// <summary>全局同时在用的解码上下文上限(默认处理器数)。</summary>
    public int MaxConcurrentContexts { get; init; } = Math.Max(1, Environment.ProcessorCount);

    /// <summary>
    /// 当前照片通道在常规上限之外额外放宽的上下文数:保证 P0 不等后台释放上下文。
    /// 默认按核数收敛(处理器数的一半,2–8)。
    /// </summary>
    public int MaxCurrentContextsExtra { get; init; }
        = Math.Clamp(Math.Max(1, Environment.ProcessorCount) / 2, 2, 8);

    /// <summary>同时在转换的图像上限(默认 max(2, 处理器数 / 4))。</summary>
    public int MaxConcurrentImages { get; init; } = Math.Max(2, Environment.ProcessorCount / 4);

    /// <summary>后台起解(进瓦片阶段)时若当前图在解,瓦片并行度上限;0 表示不收窄。</summary>
    public int BackgroundTilesDuringCurrent { get; init; } = 2;

    /// <summary>当前图在解时普通后台是否让位(只影响排队,不影响已开跑的图)。</summary>
    public bool HoldBackgroundDuringCurrent { get; init; } = true;
}
