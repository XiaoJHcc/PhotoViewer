using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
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

    private static readonly object s_initializationGate = new();

    private static int s_configured;
    private static volatile bool s_initialized;
    private static volatile bool s_available;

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

    /// <summary>原生平面临时内存估算的合理上限;超过或中间值非法均按估算失败处理。</summary>
    private const long MaxScratchEstimateBytes = 16L << 30;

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
        if (bits <= 0) throw new OverflowException("HEIF 原生内存估算非法:位深");
        var sampleBytes = bits > 8 ? 2 : 1;

        var tiles = container.Tiles;
        if (tiles.Count == 0) throw new OverflowException("HEIF 原生内存估算非法:没有瓦片");
        long planeBytes = 0;
        for (var index = 0; index < tiles.Count; index++)
        {
            var tile = tiles[index];
            if (tile is null) throw new OverflowException("HEIF 原生内存估算非法:瓦片为空");
            if (tile.Width <= 0 || tile.Height <= 0)
                throw new OverflowException("HEIF 原生内存估算非法:瓦片尺寸");
            var tileBytes = TilePlaneBytes(tile.Width, tile.Height, container.ChromaFormat, sampleBytes);
            planeBytes = CheckedEstimateValue(checked(planeBytes + tileBytes), "planeBytes");
        }

        planeBytes = CheckedEstimateValue(checked(planeBytes * NativeSurfaceCopies), "planeBytes");

        long iccBytes = 0;
        if (container.Color.HasIccProfile)
        {
            var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);
            if (targetWidth <= 0 || targetHeight <= 0)
                throw new OverflowException("HEIF 原生内存估算非法:目标尺寸");
            var wideCodes = bits > 8 && encoding is PixelEncoding.RgbaF16 or PixelEncoding.Rgba8;
            var pixels = CheckedEstimateValue(checked((long)targetWidth * targetHeight), "iccPixels");
            iccBytes = CheckedEstimateValue(checked(pixels * (wideCodes ? 8 : 4)), "iccBytes");
            if (encoding == PixelEncoding.Rgba8 && rgba8ColorSpace != ImageColorSpace.DisplayP3)
                iccBytes = CheckedEstimateValue(checked(iccBytes + checked(pixels * 4)), "iccBytes");
        }

        _ = CheckedEstimateValue(checked(planeBytes + iccBytes), "totalBytes");
        return new HeifScratchEstimate(planeBytes, iccBytes);
    }

    private static long TilePlaneBytes(int width, int height, int chromaFormat, int sampleBytes)
    {
        if (width <= 0 || height <= 0) throw new OverflowException("HEIF 原生内存估算非法:瓦片尺寸");
        if (sampleBytes <= 0) throw new OverflowException("HEIF 原生内存估算非法:样本字节数");

        var codedWidth = Align(width, CodedAlignment);
        var codedHeight = Align(height, CodedAlignment);
        var strideY = Align(checked(codedWidth * sampleBytes), StrideAlignment);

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
                chromaWidth = checked((codedWidth + 1) / 2);
                chromaHeight = codedHeight;
                break;
            case 1:
                chromaWidth = checked((codedWidth + 1) / 2);
                chromaHeight = checked((codedHeight + 1) / 2);
                break;
            default:
                // 未知色度格式按 4:4:4 估(最大平面),不按 4:2:0 低估
                chromaWidth = codedWidth;
                chromaHeight = codedHeight;
                break;
        }

        var strideC = Align(checked(chromaWidth * sampleBytes), StrideAlignment);
        var lumaBytes = checked(strideY * codedHeight);
        var chromaPlaneBytes = checked(strideC * chromaHeight);
        var chromaBytes = checked(2 * chromaPlaneBytes);
        return CheckedEstimateValue(checked(lumaBytes + chromaBytes), "tilePlaneBytes");
    }

    private static long Align(long value, int alignment)
    {
        if (value < 0 || alignment <= 0) throw new OverflowException("HEIF 原生内存估算非法:对齐计算");
        return checked(checked(checked(value + alignment - 1) / alignment) * alignment);
    }

    private static long CheckedEstimateValue(long value, string what)
    {
        if (value <= 0 || value > MaxScratchEstimateBytes)
            throw new OverflowException("HEIF 原生内存估算非法:" + what);
        return value;
    }

    /// <summary>
    /// 为整幅主图的瓦片解码申请原生平面临时内存(入解码闸门前):P0 由 Governor 豁免放行,
    /// 非 P0 预算不足抛 <see cref="PhotoViewer.Core.Memory.MemoryAdmissionException"/> 而不返回 null;
    /// 估算溢出或越界时同样拒绝,绝不跳过准入放行。
    /// 未注入预算源时由 <see cref="MemoryGovernor.TryAcquire"/> 全放行。
    /// </summary>
    private static MemoryGovernor.AdmissionPermit? AcquirePlaneBudget(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace)
    {
        long totalBytes;
        try
        {
            var estimate = EstimateScratch(container, maxLongEdge, encoding, rgba8ColorSpace);
            totalBytes = estimate.TotalBytes;
        }
        catch (OverflowException exception)
        {
            Log.LogWarning(exception, "[FastHeifDecoder] HEIF 原生解码内存估算非法");
            throw new MemoryAdmissionException("HEIF 原生解码内存估算非法", 0, exception);
        }

        if (totalBytes <= 0 || totalBytes > MaxScratchEstimateBytes)
        {
            Log.LogWarning("[FastHeifDecoder] HEIF 原生解码内存估算非法:" + totalBytes);
            throw new MemoryAdmissionException("HEIF 原生解码内存估算非法", 0);
        }

        if (MemoryGovernor.TryAcquire(totalBytes, DecodeContext.Priority, out var permit)) return permit;

        throw AdmissionDenied(totalBytes);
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
}

/// <summary>
/// 快速 HEIF 主图解码的原生平面临时内存估值(纯计算,不是测量)。
/// <see cref="PlaneBytes"/> = 全部瓦片的 YUV 平面(含对齐与两份表面);<see cref="IccIntermediateBytes"/> = ICC 转换中间图。
/// 不含最终展示缓冲——那部分由调用方的解码准入按产物尺寸预留。
/// </summary>
public readonly record struct HeifScratchEstimate(long PlaneBytes, long IccIntermediateBytes)
{
    /// <summary>需要向 <see cref="MemoryGovernor"/> 预留的合计字节。</summary>
    public long TotalBytes => checked(PlaneBytes + IccIntermediateBytes);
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
