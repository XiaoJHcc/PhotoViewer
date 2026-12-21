using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.Decoding.Heif;

/// <summary>
/// YUV 瓦片 → 呈现缓冲的转换器。
/// </summary>
/// <remarks>
/// 三条出口:
/// <list type="bullet">
/// <item>线性光 RGBA 半浮点(scRGB / 线性 sRGB 基色),供线性交换链直接采样;</item>
/// <item>sRGB 8 位 BGRA,供缩略图与分析使用;</item>
/// <item>8 位 RGBA,按请求标记为 sRGB 或 Display P3,供 Android 等 8 位展示表面使用。</item>
/// </list>
/// 另有两条例外出口供携带 ICC 的源使用(<see cref="TryConvertToIccEncodedRgbaF16"/> /
/// <see cref="TryConvertToIccEncodedBgra32"/>):只做 YCbCr 反矩阵,产出源 ICC 空间内的编码值,
/// 不线性化、不做原色转换 —— 后续由色彩引擎按 profile 转到目标空间,避免把广色域当 sRGB。
/// 目标尺寸等于画布时逐像素直通;小于画布时用 Mitchell–Netravali(B=C=1/3)可分离重采样,
/// 核支撑按缩放倍数展宽(抗锯齿),重采样在编码值(R'G'B')上完成,最后才线性化/量化。
/// 两条路径都按输出行带并行:逐像素直通无中间层;重采样每个线程只持有"一行源 + 若干行已横向重采样"
/// 的缓冲(数 MB 级),不物化全分辨率浮点 RGB 中间图像。
///
/// 原色与传递函数的支持面(超出即 <see cref="IsSupported"/> 返回 false,由调用方回落平台 HEIF 解码):
/// <list type="bullet">
/// <item>原色:nclx 1/2(BT.709,等同 sRGB 原色)、9(BT.2020)、12(Display P3);
/// 其余(470M/470BG/601/240M/电影/428/431/EBU)不猜,显式拒绝;</item>
/// <item>传递函数:1/6/14/15(BT.709 曲线族)、2/13(sRGB)、4(伽马 2.2)、5(伽马 2.8)、8(线性);
/// 7(SMPTE 240M)、11(xvYCC)、12(BT.1361)、16(PQ)、18(HLG)等显式拒绝 —— 本转换器不做 HDR tone map,
/// 不把 PQ/HLG 当 SDR 输出;</item>
/// <item>矩阵系数:1(BT.709)、5/6/2(BT.601)、9(BT.2020 非恒定亮度);其余显式拒绝。</item>
/// </list>
/// </remarks>
public static partial class YuvImageConverter
{
    /// <summary>每幅转换的并行度上限；0 表示交给线程池（默认），平台可在启动时配置。</summary>
    public static int MaxDegreeOfParallelism { get; set; }

    public static TaskScheduler? ConversionTaskScheduler { get; set; }

    /// <summary>最近一次转换的临时缓冲峰值字节数(各并行线程的并发峰值)。</summary>
    public static long LastScratchPeakBytes => Interlocked.Read(ref s_scratchPeak);

    private const int LutSize = 4096;
    private const int FullResBandRows = 8;
    private const long ScratchBudgetPerWorker = 3L << 20;
    private const int RowPaddingFloats = 8;

    private static readonly float[] s_encodeLut = BuildSrgbEncodeLut();
    private static readonly float[] s_linearizeSrgbLut = BuildLinearizeLut(TransferCurve.Srgb);
    private static readonly float[] s_linearizeBt709Lut = BuildLinearizeLut(TransferCurve.Bt709);
    private static readonly float[] s_linearizeGamma22Lut = BuildLinearizeLut(TransferCurve.Gamma22);
    private static readonly float[] s_linearizeGamma28Lut = BuildLinearizeLut(TransferCurve.Gamma28);

    /// <summary>
    /// BT.709/sRGB → Display P3 的线性基色矩阵(行优先)。取 Display P3 → sRGB 标准线性基色矩阵
    /// (即 <c>s_p3ToSrgbMatrix</c> 那三行)在双精度下求逆的结果,两者互逆:正向应用后再反向应用的
    /// 舍入误差在 1e-7 量级,远小于 1/255 的量化步长。
    /// </summary>
    private static readonly float[] s_srgbToP3Matrix =
    {
        0.8224620f, 0.1775382f, 0.0000000f,
        0.0331942f, 0.9668059f, 0.0000000f,
        0.0170827f, 0.0723975f, 0.9105200f,
    };

    /// <summary>
    /// Display P3 → BT.709/sRGB 的线性基色矩阵(行优先),由 ITU-R BT.709 与 Display P3 白点(D65)
    /// 三基色的色度坐标在双精度下推导;行和为 1,中性灰因此保持不变。
    /// </summary>
    private static readonly float[] s_p3ToSrgbMatrix =
    {
        1.2249401f, -0.2249404f, 0.0000000f,
        -0.0420569f, 1.0420569f, 0.0000000f,
        -0.0196376f, -0.0786361f, 1.0982735f,
    };

    /// <summary>BT.2020 → BT.709/sRGB 的线性基色矩阵(同法推导,行和为 1)。</summary>
    private static readonly float[] s_bt2020ToSrgbMatrix =
    {
        1.6604910f, -0.5876411f, -0.0728499f,
        -0.1245505f, 1.1328999f, -0.0083494f,
        -0.0181508f, -0.1005789f, 1.1187297f,
    };

    /// <summary>BT.2020 → Display P3 的线性基色矩阵(行和为 1)。</summary>
    private static readonly float[] s_bt2020ToP3Matrix =
    {
        1.3435783f, -0.2821797f, -0.0613986f,
        -0.0652975f, 1.0757879f, -0.0104905f,
        0.0028218f, -0.0195985f, 1.0167767f,
    };

    private static long s_scratchCurrent;
    private static long s_scratchPeak;

    // ---------------------------------------------------------------
    // 公共入口
    // ---------------------------------------------------------------

    /// <summary>
    /// 转换到线性光 RGBA 半浮点缓冲(R,G,B,A 各 2 字节小端,A=1.0)。
    /// </summary>
    /// <param name="source">解码后的瓦片与色彩描述。</param>
    /// <param name="targetWidth">目标宽;等于画布宽时不做重采样。</param>
    /// <param name="targetHeight">目标高。</param>
    /// <param name="destination">目标缓冲,按行跨距写入。</param>
    /// <param name="destinationStride">目标行跨距(字节),需 ≥ targetWidth×8。</param>
    /// <param name="unsupportedReason">不受支持时的原因;成功为 null。</param>
    /// <returns>转换成功返回 true。</returns>
    public static bool TryConvertToRgbaLinearF16(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        byte[] destination,
        int destinationStride,
        out string? unsupportedReason)
        => Convert(
            source,
            targetWidth,
            targetHeight,
            destination,
            destinationStride,
            OutputFormat.RgbaF16,
            ImageColorSpace.LinearSrgb,
            false,
            out unsupportedReason);

    /// <summary>
    /// 转换到 sRGB 8 位 BGRA(B,G,R,255)缓冲。
    /// </summary>
    /// <param name="source">解码后的瓦片与色彩描述。</param>
    /// <param name="targetWidth">目标宽;等于画布宽时不做重采样。</param>
    /// <param name="targetHeight">目标高。</param>
    /// <param name="destination">目标缓冲,按行跨距写入。</param>
    /// <param name="destinationStride">目标行跨距(字节),需 ≥ targetWidth×4。</param>
    /// <param name="unsupportedReason">不受支持时的原因;成功为 null。</param>
    /// <returns>转换成功返回 true。</returns>
    public static bool TryConvertToBgra32(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        byte[] destination,
        int destinationStride,
        out string? unsupportedReason)
        => Convert(
            source,
            targetWidth,
            targetHeight,
            destination,
            destinationStride,
            OutputFormat.Bgra32,
            ImageColorSpace.Srgb,
            false,
            out unsupportedReason);

    /// <summary>
    /// 转换到 8 位 RGBA(R,G,B,255)缓冲,色彩标记为 <paramref name="colorSpace"/>。
    /// </summary>
    /// <remarks>
    /// <paramref name="colorSpace"/> 只影响原色转换,传递函数始终是 sRGB 曲线(Display P3 也用 sRGB TRC):
    /// <list type="bullet">
    /// <item><see cref="ImageColorSpace.Srgb"/>:源为 BT.709/sRGB 原色时与原 BGRA32 路径逐像素相同(仅通道序不同);
    /// 源为 Display P3 原色时先转 sRGB 再量化。</item>
    /// <item><see cref="ImageColorSpace.DisplayP3"/>:源为 Display P3 原色时直接量化(不裁剪到 sRGB 色域);
    /// 源为 BT.709/sRGB 原色时在线性域乘以 sRGB→P3 基色矩阵后再编码量化。</item>
    /// </list>
    /// </remarks>
    /// <param name="source">解码后的瓦片与色彩描述。</param>
    /// <param name="targetWidth">目标宽;等于画布宽时不做重采样。</param>
    /// <param name="targetHeight">目标高。</param>
    /// <param name="destination">目标缓冲,按行跨距写入。</param>
    /// <param name="destinationStride">目标行跨距(字节),需 ≥ targetWidth×4。</param>
    /// <param name="colorSpace">目标 8 位色彩空间(仅接受 <see cref="ImageColorSpace.Srgb"/> 与 <see cref="ImageColorSpace.DisplayP3"/>)。</param>
    /// <param name="unsupportedReason">不受支持时的原因;成功为 null。</param>
    /// <returns>转换成功返回 true。</returns>
    public static bool TryConvertToRgba8(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        byte[] destination,
        int destinationStride,
        ImageColorSpace colorSpace,
        out string? unsupportedReason)
        => Convert(source, targetWidth, targetHeight, destination, destinationStride, OutputFormat.Rgba8, colorSpace, false, out unsupportedReason);

    /// <summary>
    /// 携带 ICC 的源:只做 YCbCr 反矩阵,输出 ICC 空间内的编码值(半浮点 RGBA,A=1.0)。
    /// </summary>
    /// <remarks>
    /// 不线性化、不做原色矩阵:编码值就是该 ICC profile 描述的 R'G'B',由色彩引擎(skcms)
    /// 按 profile 一次转到目标空间。这样 10/12 位源不会先被压成 8 位,也不会把 Display P3/BT.2020
    /// 等广色域误当 sRGB。目标空间的原色/传递函数因此完全不参与本函数。
    /// </remarks>
    /// <param name="source">解码后的瓦片与色彩描述(须带 <see cref="YuvImage.IccProfile"/>)。</param>
    /// <param name="targetWidth">目标宽;等于画布宽时不做重采样。</param>
    /// <param name="targetHeight">目标高。</param>
    /// <param name="destination">目标缓冲,按行跨距写入。</param>
    /// <param name="destinationStride">目标行跨距(字节),需 ≥ targetWidth×8。</param>
    /// <param name="unsupportedReason">不受支持时的原因;成功为 null。</param>
    /// <returns>转换成功返回 true。</returns>
    public static bool TryConvertToIccEncodedRgbaF16(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        byte[] destination,
        int destinationStride,
        out string? unsupportedReason)
        => Convert(
            source,
            targetWidth,
            targetHeight,
            destination,
            destinationStride,
            OutputFormat.RgbaF16,
            ImageColorSpace.Icc,
            true,
            out unsupportedReason);

    /// <summary>
    /// 携带 ICC 的源:只做 YCbCr 反矩阵,输出 ICC 空间内的 8 位编码值(B,G,R,255)。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="TryConvertToIccEncodedRgbaF16"/> 同一口径,供 8 位目标省掉一份浮点中间图;
    /// 代价是先把码值量化到 8 位,10/12 位源请优先用半浮点出口。
    /// </remarks>
    /// <param name="source">解码后的瓦片与色彩描述(须带 <see cref="YuvImage.IccProfile"/>)。</param>
    /// <param name="targetWidth">目标宽;等于画布宽时不做重采样。</param>
    /// <param name="targetHeight">目标高。</param>
    /// <param name="destination">目标缓冲,按行跨距写入。</param>
    /// <param name="destinationStride">目标行跨距(字节),需 ≥ targetWidth×4。</param>
    /// <param name="unsupportedReason">不受支持时的原因;成功为 null。</param>
    /// <returns>转换成功返回 true。</returns>
    public static bool TryConvertToIccEncodedBgra32(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        byte[] destination,
        int destinationStride,
        out string? unsupportedReason)
        => Convert(
            source,
            targetWidth,
            targetHeight,
            destination,
            destinationStride,
            OutputFormat.Bgra32,
            ImageColorSpace.Icc,
            true,
            out unsupportedReason);

    /// <summary>检查色彩与格式是否可转换,不实际转换。</summary>
    /// <param name="source">输入描述。</param>
    /// <param name="unsupportedReason">不受支持时的原因;支持为 null。</param>
    /// <returns>支持返回 true。</returns>
    public static bool IsSupported(YuvImage source, out string? unsupportedReason)
        => (unsupportedReason = DescribeUnsupported(source, false)) is null;

    /// <summary>检查携带 ICC 的源能否走编码值出口(<see cref="TryConvertToIccEncodedRgbaF16"/> 等),不实际转换。</summary>
    /// <param name="source">输入描述。</param>
    /// <param name="unsupportedReason">不受支持时的原因;支持为 null。</param>
    /// <returns>支持返回 true。</returns>
    public static bool IsSupportedIccEncoded(YuvImage source, out string? unsupportedReason)
        => (unsupportedReason = DescribeUnsupported(source, true)) is null;

    // ---------------------------------------------------------------
    // 准备与调度
    // ---------------------------------------------------------------

    /// <summary>输出格式。</summary>
    private enum OutputFormat
    {
        /// <summary>线性光 RGBA 半浮点;编码值出口时为 ICC 空间内的编码值。</summary>
        RgbaF16,

        /// <summary>sRGB 8 位 BGRA;编码值出口时为 ICC 空间内的 8 位编码值。</summary>
        Bgra32,

        /// <summary>8 位 RGBA,目标色彩空间由调用方指定。</summary>
        Rgba8,
    }

    /// <summary>传递函数族:决定编码值 ↔ 线性光的换算曲线。</summary>
    private enum TransferCurve
    {
        /// <summary>sRGB(BT.709 的近似同族,本站点用于 nclx 2/13)。</summary>
        Srgb,

        /// <summary>BT.709/601/2020 OETF 的逆曲线(nclx 1/6/14/15)。</summary>
        Bt709,

        /// <summary>线性光(传输特性 8),编码值即线性值。</summary>
        Linear,

        /// <summary>BT.470 System M 纯幂曲线 2.2(nclx 4)。</summary>
        Gamma22,

        /// <summary>BT.470 System BG 纯幂曲线 2.8(nclx 5)。</summary>
        Gamma28,
    }

    private static bool Convert(
        YuvImage source,
        int targetWidth,
        int targetHeight,
        byte[] destination,
        int destinationStride,
        OutputFormat format,
        ImageColorSpace rgba8ColorSpace,
        bool codeValues,
        out string? unsupportedReason)
    {
        unsupportedReason = DescribeUnsupported(source, codeValues);
        if (unsupportedReason is not null) return false;

        if (format == OutputFormat.Rgba8 && rgba8ColorSpace is not (ImageColorSpace.Srgb or ImageColorSpace.DisplayP3))
        {
            unsupportedReason = "8 位 RGBA 只支持 sRGB 或 Display P3 目标色彩空间,收到 " + rgba8ColorSpace;
            return false;
        }

        var bytesPerPixel = format == OutputFormat.RgbaF16 ? 8 : 4;
        if (targetWidth <= 0 || targetHeight <= 0)
        {
            unsupportedReason = "目标尺寸非法";
            return false;
        }
        if (destinationStride < (long)targetWidth * bytesPerPixel)
        {
            unsupportedReason = "目标行跨距小于目标宽 × 每像素字节数";
            return false;
        }
        var required = ((long)(targetHeight - 1) * destinationStride) + ((long)targetWidth * bytesPerPixel);
        if (destination.LongLength < required)
        {
            unsupportedReason = "目标缓冲不足";
            return false;
        }

        var plan = new Plan(source, targetWidth, targetHeight, destinationStride, format, rgba8ColorSpace, codeValues);
        Interlocked.Exchange(ref s_scratchPeak, 0);

        var options = new ParallelOptions();
        if (BatchAnalysisContext.IsActive)
        {
            // 批量分析 scope：共用全局 CPU 调度器，并发上限不超过该调度器自身并发度。
            var batchScheduler = BatchAnalysisContext.CpuScheduler;
            options.TaskScheduler = batchScheduler;
            options.MaxDegreeOfParallelism = Math.Max(1, Math.Min(Environment.ProcessorCount, batchScheduler.MaximumConcurrencyLevel));
            options.CancellationToken = BatchAnalysisContext.CancellationToken();
        }
        else
        {
            var threadLimit = MaxDegreeOfParallelism;
            if (threadLimit > 0) options.MaxDegreeOfParallelism = threadLimit;
            var scheduler = ConversionTaskScheduler;
            if (scheduler != null) options.TaskScheduler = scheduler;
        }

        unsafe
        {
            fixed (byte* destinationPointer = destination)
            {
                if (plan.IsPassthrough) RunFullResolution(plan, destinationPointer, options);
                else RunResample(plan, destinationPointer, options);
            }
        }

        return true;
    }

    /// <summary>
    /// 检查输入是否在支持面内。
    /// </summary>
    /// <param name="source">输入描述。</param>
    /// <param name="codeValues">是否走 ICC 编码值出口:该出口不做线性化与原色转换,原色/传递函数代码不参与,故不校验。</param>
    /// <returns>不受支持时的原因;支持为 null。</returns>
    private static string? DescribeUnsupported(YuvImage source, bool codeValues)
    {
        if (source.CanvasWidth <= 0 || source.CanvasHeight <= 0) return "画布尺寸非法";
        if (source.Tiles.Count == 0) return "没有瓦片";
        if (source.BitDepth is not (8 or 10 or 12)) return "位深 " + source.BitDepth + " 不受支持";
        if (source.Chroma is not (HeifChromaSampling.Monochrome or HeifChromaSampling.Yuv420
            or HeifChromaSampling.Yuv422 or HeifChromaSampling.Yuv444))
        {
            return "色度格式 " + (int)source.Chroma + " 不受支持";
        }
        // 编码值出口只做 YCbCr 反矩阵:原色与传递函数由 ICC profile 描述,这里不参与也不校验。
        if (!codeValues)
        {
            if (CurveOf(source.TransferCode) is null)
            {
                return source.TransferCode is 16 or 18
                    ? "传输特性 " + source.TransferCode + "(PQ/HLG)是 HDR,不做 tone map,回落到平台 HEIF 解码"
                    : "传输特性 " + source.TransferCode + " 不受支持,回落到平台 HEIF 解码";
            }
            if (!IsSupportedPrimaries(source.PrimariesCode))
            {
                return "原色 " + source.PrimariesCode + " 不受支持(仅支持 BT.709/未指定/BT.2020/Display P3),回落到平台 HEIF 解码";
            }
        }
        if (source.MatrixCode is not (1 or 2 or 5 or 6 or 9))
        {
            return "矩阵系数 " + source.MatrixCode + " 不受支持";
        }
        var firstChromaStride = source.Tiles[0].ChromaPixelStride;
        var firstSampleShift = source.Tiles[0].SampleShift;
        for (var i = 0; i < source.Tiles.Count; i++)
        {
            var tile = source.Tiles[i];
            if (tile.Y == IntPtr.Zero) return "瓦片亮度平面为空";
            if (source.Chroma != HeifChromaSampling.Monochrome && (tile.Cb == IntPtr.Zero || tile.Cr == IntPtr.Zero))
            {
                return "瓦片色度平面为空";
            }
            if (tile.Width <= 0 || tile.Height <= 0) return "瓦片尺寸非法";
            if (tile.StrideY < tile.Width * (source.BitDepth > 8 ? 2 : 1)) return "瓦片亮度跨距过小";

            // 高位对齐的样本(如 P010)先右移到低位;右移位数按位深留出余量,8 位源必须低位对齐。
            var sampleShift = tile.SampleShift;
            if (sampleShift < 0 || sampleShift > 16 - source.BitDepth
                || (source.BitDepth == 8 && sampleShift != 0))
            {
                return "瓦片样本右移位数 " + sampleShift + " 与位深 " + source.BitDepth + " 不匹配";
            }
            if (i > 0 && sampleShift != firstSampleShift) return "瓦片样本右移位数不一致";

            if (source.Chroma != HeifChromaSampling.Monochrome)
            {
                var chromaStride = tile.ChromaPixelStride;
                if (chromaStride is not (0 or 1 or 2)) return "瓦片色度样本步长 " + chromaStride + " 不受支持";
                if (i > 0 && chromaStride != firstChromaStride) return "瓦片色度样本步长不一致";

                // 向量路径一次读 4 个色度样本,交错布局的步长按样本数计,跨距必须容纳。
                var sampleBytes = source.BitDepth > 8 ? 2 : 1;
                var chromaMinimum = 4 * (chromaStride == 2 ? 2 : 1) * sampleBytes;
                if (tile.StrideCb < chromaMinimum) return "瓦片色度跨距过小";
                if (tile.StrideCr < chromaMinimum) return "瓦片色度跨距过小";
            }
        }
        return null;
    }

    /// <summary>nclx 传输特性代码 → 本站点实现的曲线族;不支持的返回 null。</summary>
    /// <param name="code">nclx 传输特性代码。</param>
    /// <returns>曲线族;不支持时 null。</returns>
    private static TransferCurve? CurveOf(int code) => code switch
    {
        // 2 = 未指定、13 = sRGB:按 sRGB 曲线解释(桌面惯例)。
        2 or 13 => TransferCurve.Srgb,
        // 1 = BT.709、6 = BT.601、14/15 = BT.2020 10/12 位:三者是同一 OETF 曲线族(α=1.099, β≈0.018)。
        1 or 6 or 14 or 15 => TransferCurve.Bt709,
        // 4 = BT.470 System M(gamma 2.2)、5 = BT.470 System BG(gamma 2.8)。
        4 => TransferCurve.Gamma22,
        5 => TransferCurve.Gamma28,
        8 => TransferCurve.Linear,
        _ => null,
    };

    /// <summary>nclx 原色代码是否在支持面内(1/2 = BT.709 即 sRGB 原色、9 = BT.2020、12 = Display P3)。</summary>
    /// <param name="code">nclx 原色代码。</param>
    /// <returns>支持返回 true。</returns>
    private static bool IsSupportedPrimaries(int code) => code is 1 or 2 or 9 or 12;

    /// <summary>
    /// 编码值三分量 → 线性光 sRGB(按计划的原色矩阵与传递曲线;编码值出口原样返回)。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishRgb(Plan plan, float gr, float gg, float gb, out float r, out float g, out float b)
    {
        if (plan.CodeValues)
        {
            // ICC 空间内的编码值:不换曲线、不换原色,只做 [0,1] 夹紧(越界码值本身无定义)。
            r = gr < 0f ? 0f : gr > 1f ? 1f : gr;
            g = gg < 0f ? 0f : gg > 1f ? 1f : gg;
            b = gb < 0f ? 0f : gb > 1f ? 1f : gb;
            return;
        }
        var lr = plan.Linearize(gr);
        var lg = plan.Linearize(gg);
        var lb = plan.Linearize(gb);
        var matrix = plan.ToSrgb;
        if (matrix is null)
        {
            r = lr;
            g = lg;
            b = lb;
            return;
        }
        r = (matrix[0] * lr) + (matrix[1] * lg) + (matrix[2] * lb);
        g = (matrix[3] * lr) + (matrix[4] * lg) + (matrix[5] * lb);
        b = (matrix[6] * lr) + (matrix[7] * lg) + (matrix[8] * lb);
    }

    /// <summary>编码值三分量 → 线性光 sRGB → 线性光 Display P3(按源原色矩阵)。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishRgbToP3(Plan plan, float gr, float gg, float gb, out float r, out float g, out float b)
    {
        var lr = plan.Linearize(gr);
        var lg = plan.Linearize(gg);
        var lb = plan.Linearize(gb);
        var matrix = plan.ToP3;
        if (matrix is null)
        {
            r = lr;
            g = lg;
            b = lb;
            return;
        }
        r = (matrix[0] * lr) + (matrix[1] * lg) + (matrix[2] * lb);
        g = (matrix[3] * lr) + (matrix[4] * lg) + (matrix[5] * lb);
        b = (matrix[6] * lr) + (matrix[7] * lg) + (matrix[8] * lb);
    }

    /// <summary>sRGB 光电转换:线性光 → 编码值(4096 项表 + 线性插值)。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Encode(float value)
    {
        if (!(value > 0f)) return 0f;
        if (value >= 1f) return 1f;
        var position = value * LutSize;
        var index = (int)position;
        if (index >= LutSize) index = LutSize - 1;
        var low = s_encodeLut[index];
        return low + ((s_encodeLut[index + 1] - low) * (position - index));
    }

    /// <summary>构建 sRGB 光电转换表:线性光 → 编码值,表项按 value = i / LutSize 采样。</summary>
    /// <returns>4096 + 1 项编码表。</returns>
    private static float[] BuildSrgbEncodeLut()
    {
        var table = new float[LutSize + 1];
        for (var i = 0; i <= LutSize; i++)
        {
            var value = i / (float)LutSize;
            table[i] = value <= 0.0031308f ? value * 12.92f : (1.055f * MathF.Pow(value, 1f / 2.4f)) - 0.055f;
        }
        return table;
    }

    /// <summary>
    /// 构建编码值 → 线性光的表:sRGB EOTF、BT.709 OETF 的逆曲线,或纯幂曲线(伽马 2.2/2.8);
    /// 表项按 value = i / LutSize 采样。
    /// </summary>
    /// <param name="curve">曲线族(线性由 <see cref="Plan.LinearLut"/> 为 null 表达,不走本表)。</param>
    /// <returns>4096 + 1 项反编码表。</returns>
    private static float[] BuildLinearizeLut(TransferCurve curve)
    {
        var table = new float[LutSize + 1];
        for (var i = 0; i <= LutSize; i++)
        {
            var value = i / (float)LutSize;
            table[i] = curve switch
            {
                TransferCurve.Bt709 =>
                    // BT.709 OETF 的逆:V < 0.081 时 L = V / 4.5,否则 L = ((V + 0.099) / 1.099)^(1/0.45)。
                    value <= 0.081f ? value / 4.5f : MathF.Pow((value + 0.099f) / 1.099f, 1f / 0.45f),
                // nclx 4 = BT.470 System M(gamma 2.2)、5 = BT.470 System BG(gamma 2.8):纯幂曲线,没有膝部。
                TransferCurve.Gamma22 => MathF.Pow(value, 2.2f),
                TransferCurve.Gamma28 => MathF.Pow(value, 2.8f),
                _ => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f),
            };
        }
        return table;
    }

    private static void AddScratch(long bytes)
    {
        var current = Interlocked.Add(ref s_scratchCurrent, bytes);
        long peak;
        while (current > (peak = Interlocked.Read(ref s_scratchPeak)))
        {
            if (Interlocked.CompareExchange(ref s_scratchPeak, current, peak) == peak) break;
        }
    }
}
