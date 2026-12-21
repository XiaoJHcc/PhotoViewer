using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using SkiaSharp;

namespace PhotoViewer.Core.Decoding;

/// <summary>
/// 基于 SkiaSharp 的解码/缩放/旋转/裁剪像素原语,Core 层唯一的像素操作出口。
/// 解码产物保留**文件内的编码值**:像素原样保留 JPEG/PNG 里存的值,真实源色域由 <see cref="DecodedImage.ColorSpace"/>
/// (含 ICC)声明,不在解码期先收敛到 sRGB —— 收敛到显示口径是各平台展示解码器与色彩转换的职责。
/// 所有几何变换(缩放/旋转/裁剪)保持编码、色彩标签、ICC、源尺寸与待应用方向不变,只改需要改的那一项。
/// </summary>
/// <remarks>
/// 色域表达约束:<see cref="ImageColorSpace"/> 只能用已知原色或 ICC 描述色域,而 Skia 对 JPEG/PNG 只暴露数值色彩空间
/// (实测 <c>SKColorSpace.ToProfile()</c> 恒为空,拿不到 ICC 原始字节)。因此:
/// JPEG 从容器 APP2/EXIF 自读 ICC(唯一可靠来源);非 JPEG 若原色就是 sRGB 则解码期精确换曲线后标 sRGB,
/// 能导出 ICC 时标 ICC 保留原值,否则直接解到 <see cref="PixelEncoding.RgbaF16"/> 线性 scRGB 保全广色域,
/// 绝不把广色域先钳到 sRGB 再称自己是 sRGB。
/// </remarks>
public static class SkiaImageCodec
{
    private static readonly ILogger Log = AppLog.For(typeof(SkiaImageCodec));

    /// <summary>ICC profile 的最小长度(128 字节头)。</summary>
    private const int IccMinimumLength = 128;

    /// <summary>判定"原色就是 sRGB"的 D50 适配 RGB→XYZ 矩阵容差(实测 gAMA/cHRM 老 PNG 约 1e-4,广色域 ≥ 0.09)。</summary>
    private const float SrgbPrimariesTolerance = 1e-3f;

    /// <summary>
    /// 解码出口的源色彩描述。
    /// </summary>
    /// <param name="ColorSpace">产物色彩标签。</param>
    /// <param name="IccProfile">ICC 标签随产物携带的 profile 字节。</param>
    /// <param name="DecodeColorSpace">解码期目标色彩空间;null 表示保留文件内的编码值(不做色彩管理)。</param>
    /// <param name="Encoding">产物像素编码;广色域无法用 8 位 + ICC 表达时为 RgbaF16。</param>
    private readonly record struct SourceColor(ImageColorSpace ColorSpace, byte[]? IccProfile, SKColorSpace? DecodeColorSpace, PixelEncoding Encoding);

    /// <summary>像素信息:编码 → Skia 色彩类型,色彩空间由标签/ICC 解析(可为 null,表示不做色彩管理)。</summary>
    private static SKImageInfo InfoFor(PixelEncoding encoding, int width, int height, SKColorSpace? colorSpace)
        => new(width, height, ColorEngine.ColorType(encoding), SKAlphaType.Premul, colorSpace);

    /// <summary>
    /// 全尺寸解码图像流(JPEG/PNG 等 Skia 支持格式),保留文件内的编码值与真实源色域。
    /// 产物编码通常是 Bgra32;非 JPEG 的广色域容器无法用 ICC 表达时为 RgbaF16 线性 scRGB(见类型注释)。
    /// </summary>
    /// <param name="stream">图像字节流(需可寻址,以便读取容器色彩元数据)。</param>
    /// <returns>解码结果;失败返回 null。</returns>
    public static DecodedImage? Decode(Stream stream) => DecodeToFit(stream, int.MaxValue, int.MaxValue);

    /// <summary>
    /// 按目标宽度等比缩解码(语义同 <c>Bitmap.DecodeToWidth</c>):
    /// 先按 codec 支持的采样率解码,必要时再做一次高质量精确缩放。
    /// </summary>
    /// <param name="stream">图像字节流。</param>
    /// <param name="targetWidth">目标宽度(不放大,超过原始宽度时按原始宽度)。</param>
    /// <returns>解码结果;失败返回 null。</returns>
    public static DecodedImage? DecodeToWidth(Stream stream, int targetWidth)
    {
        if (targetWidth <= 0) return null;
        return DecodeToFit(stream, targetWidth, int.MaxValue);
    }

    /// <summary>
    /// 按长边上限等比缩解码(代理图口径):codec 子采样 + Mitchell 精修,不放大。
    /// 旋转无关:长边约束对 90° 旋转对称。
    /// </summary>
    /// <param name="stream">图像字节流。</param>
    /// <param name="targetLongEdge">目标长边像素。</param>
    /// <param name="preferred8BitEncoding">8 位路径的产物编码,只允许 <see cref="PixelEncoding.Bgra32"/> 或 <see cref="PixelEncoding.Rgba8"/>。</param>
    /// <param name="outputOrientation">写入产物的待应用方向(1–8);不改像素、不改目标长边解析。</param>
    /// <param name="sourceWidth">可选的源全分辨率宽(0 表示取解码流的尺寸;顶替预览等几何覆盖场景使用)。</param>
    /// <param name="sourceHeight">可选的源全分辨率高(0 表示取解码流的尺寸)。</param>
    /// <returns>解码结果;失败返回 null。</returns>
    public static DecodedImage? DecodeToLongEdge(Stream stream, int targetLongEdge,
        PixelEncoding preferred8BitEncoding = PixelEncoding.Bgra32, int outputOrientation = 1,
        int sourceWidth = 0, int sourceHeight = 0)
    {
        if (targetLongEdge <= 0) return null;
        return DecodeToFit(stream, int.MaxValue, targetLongEdge, target: null, orientation: outputOrientation,
            preferred8BitEncoding, outputOrientation, sourceWidth, sourceHeight);
    }

    /// <summary>
    /// 按解码目标（适应区像素框 / 长边上限 / 全分辨率）缩解码：先读 codec 的源尺寸，
    /// 再由 <see cref="ProxyDecodeTarget.ResolveMaxLongEdge"/> 按单图显示朝向解析本次长边，
    /// 之后走同一套 codec 子采样 + Mitchell 精修路径；不放大源图。
    /// </summary>
    /// <param name="stream">图像字节流（需可寻址）。</param>
    /// <param name="target">解码目标。</param>
    /// <param name="orientation">源图待应用方向（仅用于适应区按显示朝向换算，不改产物像素）。</param>
    /// <param name="preferred8BitEncoding">8 位路径的产物编码,只允许 <see cref="PixelEncoding.Bgra32"/> 或 <see cref="PixelEncoding.Rgba8"/>。</param>
    /// <param name="outputOrientation">写入产物的待应用方向(1–8),供渲染层按原方向摆放。</param>
    /// <returns>解码结果;失败返回 null。</returns>
    public static DecodedImage? DecodeToTarget(Stream stream, ProxyDecodeTarget target, int orientation = 1,
        PixelEncoding preferred8BitEncoding = PixelEncoding.Bgra32, int outputOrientation = 1)
        => target.IsFull
            ? DecodeToFit(stream, int.MaxValue, int.MaxValue, target: null, orientation,
                preferred8BitEncoding, outputOrientation)
            : DecodeToFit(stream, int.MaxValue, int.MaxValue, target, orientation,
                preferred8BitEncoding, outputOrientation);

    /// <summary>
    /// 统一缩解码实现:宽 ≤ maxWidth 且长边 ≤ maxLongEdge 中取更严格的缩放;不放大。
    /// 指定目标时在读到源尺寸后按显示朝向解析长边（目标覆盖 maxLongEdge）。
    /// </summary>
    private static DecodedImage? DecodeToFit(Stream stream, int maxWidth, int maxLongEdge)
        => DecodeToFit(stream, maxWidth, maxLongEdge, target: null, orientation: 1,
            PixelEncoding.Bgra32, outputOrientation: 1);

    private static DecodedImage? DecodeToFit(
        Stream stream, int maxWidth, int maxLongEdge, ProxyDecodeTarget? target, int orientation,
        PixelEncoding preferred8BitEncoding, int outputOrientation,
        int declaredSourceWidth = 0, int declaredSourceHeight = 0)
    {
        if (preferred8BitEncoding is not (PixelEncoding.Bgra32 or PixelEncoding.Rgba8))
        {
            throw new ArgumentOutOfRangeException(nameof(preferred8BitEncoding),
                preferred8BitEncoding, "8 位解码只支持 Bgra32 或 Rgba8");
        }

        if (outputOrientation is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(outputOrientation), outputOrientation, "方向必须在 1–8");
        }

        try
        {
            // 容器色彩元数据必须在建 codec 之前扫(读完即恢复流位置),之后 codec 独占该流。
            var metadata = JpegColorMetadata.Read(stream);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return null;

            var color = ResolveSourceColor(codec, metadata, preferred8BitEncoding);
            int srcW = codec.Info.Width, srcH = codec.Info.Height;
            if (srcW <= 0 || srcH <= 0) return null;

            // 顶替预览等场景的源几何可能来自主图(内嵌 JPEG 只是它的缩小版);0 表示沿用解码流尺寸。
            int sourceWidth = declaredSourceWidth > 0 ? declaredSourceWidth : srcW;
            int sourceHeight = declaredSourceHeight > 0 ? declaredSourceHeight : srcH;

            // 适应区目标必须先知道源尺寸与显示朝向，才能解析出本次实际需要的长边；null = 源图已在目标内。
            if (target is { } decodeTarget)
                maxLongEdge = decodeTarget.ResolveMaxLongEdge(srcW, srcH, orientation) ?? int.MaxValue;

            // 计算等比缩放因子(两个约束取更严格;不放大)
            double scale = 1.0;
            if (maxWidth != int.MaxValue && maxWidth < srcW) scale = Math.Min(scale, (double)maxWidth / srcW);
            int longEdge = Math.Max(srcW, srcH);
            if (maxLongEdge != int.MaxValue && maxLongEdge < longEdge) scale = Math.Min(scale, (double)maxLongEdge / longEdge);

            if (scale >= 1.0)
            {
                using var full = SKBitmap.Decode(codec, InfoFor(color.Encoding, srcW, srcH, color.DecodeColorSpace));
                return FromSkBitmap(full, sourceWidth, sourceHeight, color.ColorSpace, color.IccProfile, outputOrientation);
            }

            int targetW = Math.Max(1, (int)Math.Round(srcW * scale));
            int targetH = Math.Max(1, (int)Math.Round(srcH * scale));

            // codec 支持的最接近采样尺寸,再做一次 Mitchell 精确缩放
            var scaled = codec.GetScaledDimensions((float)scale);
            using var sampled = SKBitmap.Decode(codec,
                InfoFor(color.Encoding, scaled.Width, scaled.Height, color.DecodeColorSpace));
            if (sampled == null) return null;

            if (sampled.Width == targetW && sampled.Height == targetH)
            {
                return FromSkBitmap(sampled, sourceWidth, sourceHeight, color.ColorSpace, color.IccProfile, outputOrientation);
            }

            // F16 广色域(非 JPEG 路径)精缩同样走数值重采样,避免色彩管理步骤把扩展色域钳到 [0,1]。
            if (color.Encoding == PixelEncoding.RgbaF16)
            {
                // 带上真实源尺寸再缩放,产物直接继承全分辨率几何(与 8 位路径一致)。
                using var sampledImage = FromSkBitmap(sampled, sourceWidth, sourceHeight, color.ColorSpace, color.IccProfile, outputOrientation);
                return sampledImage == null ? null : ScaleF16Numeric(sampledImage, targetW, targetH);
            }

            using var exact = new SKBitmap(InfoFor(color.Encoding, targetW, targetH, color.DecodeColorSpace));
            using (var sourceImage = SKImage.FromBitmap(sampled))
            {
                DrawMitchellScaled(sourceImage, exact, SKBlendMode.SrcOver);
            }
            return FromSkBitmap(exact, sourceWidth, sourceHeight, color.ColorSpace, color.IccProfile, outputOrientation);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.DecodeToFit failed");
            return null;
        }
    }

    /// <summary>
    /// 解析解码产物的真实源色域:JPEG 以容器内的 ICC / EXIF 声明为准(有效 ICC 优先);
    /// 其余格式用 codec 报告的色彩空间 —— 同原色换曲线、能导出 ICC 就保留,否则保全广色域到 F16,
    /// 不把广色域钳成 sRGB 后再自称 sRGB。
    /// </summary>
    /// <remarks>
    /// 8 位路径的编码由 <paramref name="preferred8BitEncoding"/> 决定:Rgba8 让 Skia/libjpeg-turbo 直接解成
    /// <c>Rgba8888</c>,省掉一次通道交换。非 JPEG 带半透明 alpha 时 8 位路径不安全
    /// (预乘像素逐通道做 EOTF 会偏色,硬件 <c>_SRGB</c> 尤其),此时直接解到线性 F16,由调用方按 F16 口径处理。
    /// </remarks>
    /// <param name="codec">已建立的编解码器。</param>
    /// <param name="metadata">JPEG 容器色彩元数据(非 JPEG 为空)。</param>
    /// <param name="preferred8BitEncoding">8 位路径的产物编码。</param>
    /// <returns>源色彩描述。</returns>
    private static SourceColor ResolveSourceColor(SKCodec codec, JpegColorMetadata metadata,
        PixelEncoding preferred8BitEncoding)
    {
        if (codec.EncodedFormat == SKEncodedImageFormat.Jpeg)
        {
            var space = metadata.ResolveColorSpace();
            return new SourceColor(space, space == ImageColorSpace.Icc ? metadata.IccProfile : null, null,
                preferred8BitEncoding);
        }

        // 带透明度的 8 位解码:预乘 alpha 不能逐通道线性化,统一改解成线性 F16(保留 alpha 语义)。
        if (preferred8BitEncoding == PixelEncoding.Rgba8 && codec.Info.AlphaType != SKAlphaType.Opaque)
            return new SourceColor(ImageColorSpace.LinearSrgb, null, SkColorSpaces.LinearSrgb, PixelEncoding.RgbaF16);

        var codecSpace = codec.Info.ColorSpace;
        // 未标记或数值上就是 sRGB:像素原样保留即 sRGB,无需色彩管理。
        if (codecSpace == null || codecSpace.IsSrgb)
            return new SourceColor(ImageColorSpace.Srgb, null, null, preferred8BitEncoding);
        // 原色就是 sRGB、只是曲线不同(老工具只写 gAMA/cHRM 的 PNG):解码期精确换到 sRGB 曲线,没有色域损失。
        if (HasSamePrimariesAsSrgb(codecSpace))
            return new SourceColor(ImageColorSpace.Srgb, null, SkColorSpaces.Srgb, preferred8BitEncoding);
        // 广色域且 Skia 能导出 ICC:保留原值,如实标注 ICC。
        if (TryExportIcc(codecSpace) is { } icc)
            return new SourceColor(ImageColorSpace.Icc, icc, null, preferred8BitEncoding);
        // 广色域又无法用 ICC 标签表达:直接解到 F16 线性 scRGB,色域(负值 / >1)一个不丢。
        return new SourceColor(ImageColorSpace.LinearSrgb, null, SkColorSpaces.LinearSrgb, PixelEncoding.RgbaF16);
    }

    /// <summary>色彩空间原色是否就是 sRGB(比较 D50 适配后的 RGB→XYZ 矩阵;取不到数值矩阵时按"不是"处理)。</summary>
    /// <param name="space">待判定的色彩空间。</param>
    /// <returns>原色与 sRGB 一致时为 true。</returns>
    private static bool HasSamePrimariesAsSrgb(SKColorSpace space)
    {
        try
        {
            if (!space.IsNumericalTransferFunction) return false;
            var xyz = space.ToColorSpaceXyz().Values;
            var srgb = SKColorSpaceXyz.Srgb.Values;
            if (xyz == null || srgb == null || xyz.Length < 9 || srgb.Length < 9) return false;
            for (int i = 0; i < 9; i++)
                if (Math.Abs(xyz[i] - srgb[i]) > SrgbPrimariesTolerance) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 尝试把 Skia 色彩空间导出为 ICC profile 字节。当前 SkiaSharp 对数值色彩空间恒返回空 profile
    /// (<c>SKColorSpace.ToProfile()</c> 的 Size 为 0,连 <c>CreateIcc</c> 建出来的也如此),故绝大多数文件走不到这里;
    /// 保留该分支以便 Skia 将来能导出、或遇到由 LUT 描述而保留 ICC 原字节的色彩空间时直接受益。
    /// </summary>
    /// <param name="space">待导出的色彩空间。</param>
    /// <returns>ICC profile 字节;无法导出或内容非法时返回 null。</returns>
    private static byte[]? TryExportIcc(SKColorSpace space)
    {
        try
        {
            using var profile = space.ToProfile();
            if (profile == null || profile.Buffer == IntPtr.Zero) return null;
            if (profile.Size < IccMinimumLength || profile.Size > int.MaxValue) return null;
            var bytes = new byte[profile.Size];
            Marshal.Copy(profile.Buffer, bytes, 0, bytes.Length);
            return bytes[36] == 'a' && bytes[37] == 'c' && bytes[38] == 's' && bytes[39] == 'p' ? bytes : null;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec: ICC 导出失败");
            return null;
        }
    }

    /// <summary>
    /// 按长边上限等比缩放已解码图像(Mitchell 三次滤波,不放大)。
    /// 输入支持 Bgra32/Rgb24,也支持 Rgba8/RgbaF16(输出与输入同编码);Rgb24 先转 Bgra32。
    /// Windows libheif 无子采样解码,代理图靠"全解码 + 本方法精缩"实现(画质红线:不许最近邻)。
    /// </summary>
    /// <param name="src">源图像,所有权不转移。</param>
    /// <param name="targetLongEdge">目标长边像素。</param>
    /// <returns>缩放结果;不需要缩放(源已在目标内)返回 null。</returns>
    public static DecodedImage? ScaleToLongEdge(DecodedImage src, int targetLongEdge)
        => ScaleToLongEdge(src, targetLongEdge, maxBands: null);

    /// <summary>
    /// 测试专用入口：与 <see cref="ScaleToLongEdge"/> 走同一路径（<see cref="SKBlendMode.Src"/>），
    /// 可指定行带数，供契约自检核对行带并行与单线程逐像素一致。生产路径不经过本方法。
    /// </summary>
    /// <param name="src">源图像，所有权不转移。</param>
    /// <param name="targetLongEdge">目标长边像素。</param>
    /// <param name="maxBands">显式行带数；null 为生产默认。</param>
    /// <returns>缩放结果；失败返回 null。</returns>
    internal static DecodedImage? ScaleToLongEdgeForTest(DecodedImage src, int targetLongEdge, int? maxBands)
        => ScaleToLongEdge(src, targetLongEdge, maxBands);

    private static DecodedImage? ScaleToLongEdge(DecodedImage src, int targetLongEdge, int? maxBands)
    {
        if (targetLongEdge <= 0) return null;
        int longEdge = Math.Max(src.Width, src.Height);
        if (longEdge <= targetLongEdge) return null; // 不放大;调用方用原图

        double scale = (double)targetLongEdge / longEdge;
        int targetW = Math.Max(1, (int)Math.Round(src.Width * scale));
        int targetH = Math.Max(1, (int)Math.Round(src.Height * scale));

        // Skia 无 24 位打包像素格式:Rgb24 源先转 Bgra32
        DecodedImage? converted = null;
        var effective = src;
        if (src.Encoding == PixelEncoding.Rgb24)
        {
            converted = ToBgra32(src);
            if (converted == null) return null;
            effective = converted;
        }

        try
        {
            // F16 线性表面走数值重采样:带色彩管理的画布会把扩展色域(负值 / >1)钳到 [0,1]。
            if (effective.Encoding == PixelEncoding.RgbaF16)
            {
                return ScaleF16Numeric(effective, targetW, targetH);
            }

            using var space = SkColorSpaces.Resolve(effective.ColorSpace, effective.IccProfile);
            using var dst = new SKBitmap(InfoFor(effective.Encoding, targetW, targetH, space.Space));
            using (var sourceImage = FromBytes(effective))
            {
                DrawMitchellScaled(sourceImage, dst, SKBlendMode.Src, maxBands);
            }
            return FromSkBitmap(dst, src.SourceWidth, src.SourceHeight, src.ColorSpace, IccOf(src), src.Orientation);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.ScaleToLongEdge failed");
            return null;
        }
        finally
        {
            converted?.Release();
        }
    }

    /// <summary>
    /// 用 Skia <c>Mitchell</c> 三次核将只读 <paramref name="source"/> 精缩到 <paramref name="destination"/>；
    /// 缩小 ≥2× 时先做一次级联盒式预滤波，再按输出水平行带并行绘制（每带独立表面，只裁剪到自己那些行）。
    /// 预滤波只执行一次，单线程与并行绘制共用同一缩小后的源，结果与行带数无关。
    /// </summary>
    /// <param name="source">源图像，所有权不转移。</param>
    /// <param name="destination">目标位图。</param>
    /// <param name="blendMode">绘制混合模式。</param>
    /// <param name="maxBands">显式的行带数；null 按目标面积与处理器数取生产默认。</param>
    private static void DrawMitchellScaled(SKImage source, SKBitmap destination, SKBlendMode blendMode,
        int? maxBands = null)
    {
        int dstW = destination.Width;
        int dstH = destination.Height;
        WithPrefilteredSource(source, destination, effective =>
        {
            var srcRect = SKRect.Create(0, 0, effective.Width, effective.Height);
            var dstRect = SKRect.Create(0, 0, dstW, dstH);
            var sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);

            int bands = maxBands ?? Math.Min(Math.Min(Environment.ProcessorCount, 8), dstH / 128);
            if ((long)dstW * dstH < 1_000_000 || bands <= 1)
            {
                using var canvas = new SKCanvas(destination);
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { BlendMode = blendMode };
                canvas.DrawImage(effective, srcRect, dstRect, sampling, paint);
                return;
            }

            IntPtr basePixels = destination.GetPixels();
            int rowBytes = destination.RowBytes;
            var baseInfo = destination.Info;

            // 目标先整幅清透明一次：行带只写自己那些行，SrcOver 不会叠到未初始化内存上。
            using (var clearCanvas = new SKCanvas(destination))
            {
                clearCanvas.Clear(SKColors.Transparent);
            }

            System.Threading.Tasks.Parallel.For(0, bands, band =>
            {
                int y0 = (int)((long)band * dstH / bands);
                int y1 = (int)((long)(band + 1) * dstH / bands);
                if (y1 <= y0) return;

                // 每个行带用整幅目标表面 + 行带裁剪：绘制矩阵与单线程完全相同，
                // 平移画布会让 Skia 的采样坐标在低位取整上产生 ±1 差异。
                using var surface = SKSurface.Create(baseInfo, basePixels, rowBytes);
                if (surface == null)
                {
                    throw new InvalidOperationException("无法创建并行 Mitchell 缩放行带表面");
                }

                var canvas = surface.Canvas;
                canvas.ClipRect(SKRect.Create(0, y0, dstW, y1 - y0));
                using var paint = new SKPaint { BlendMode = blendMode };
                canvas.DrawImage(effective, srcRect, dstRect, sampling, paint);
            });
        });
    }

    /// <summary>一轴是否需要先做盒式预滤波：缩小倍率仍 ≥ 2×。</summary>
    /// <param name="current">当前轴长度。</param>
    /// <param name="target">目标轴长度。</param>
    /// <returns>需要预滤波时返回 true。</returns>
    private static bool NeedsBoxPrefilter(int current, int target) => current >= 2L * target;

    /// <summary>
    /// 级联盒式预滤波的下一级长度：只有该轴仍 ≥ 2× 目标时才减半（<c>current / 2</c>，向下取整，且不小于目标），
    /// 其余轴保持原长留给最终精修——各向异性缩小时，低于 2× 的轴不提前改变采样核。
    /// </summary>
    /// <param name="current">当前轴长度。</param>
    /// <param name="target">目标轴长度。</param>
    /// <returns>下一级轴长度。</returns>
    private static int BoxPrefilterStageLength(int current, int target)
        => current >= 2L * target ? Math.Max(target, current / 2) : current;

    /// <summary>阶段是否可以走 Skia 线性快路径：该轴严格 2:1 或 1:1。</summary>
    /// <param name="current">当前轴长度。</param>
    /// <param name="next">下一级轴长度。</param>
    /// <returns>严格 2:1 或 1:1 时返回 true。</returns>
    private static bool IsBoxFastPath(int current, int next) => current == next || current == 2L * next;

    /// <summary>8 位四通道光栅类型（预滤波与面积平均的适用面）。</summary>
    /// <param name="colorType">Skia 色彩类型。</param>
    /// <returns>是 Bgra8888 或 Rgba8888 时返回 true。</returns>
    private static bool IsEightBitFourChannel(SKColorType colorType)
        => colorType is SKColorType.Bgra8888 or SKColorType.Rgba8888;

    /// <summary>
    /// 8 位表面的级联盒式预滤波：任一轴仍 ≥ 2× 目标时逐级减半，直到两轴都 &lt; 2×（等于目标即可）。
    /// 阶段位图沿用源的编码、alpha 与色彩空间，只在尺寸上向目标收敛——面积平均因此在源色彩空间里进行，
    /// 到目标色域的转换仍由最终那次绘制一次性完成。
    /// **严格 2:1 或 1:1 的轴走 Skia 线性快路径**（<see cref="SKFilterMode.Linear"/> + <see cref="SKMipmapMode.None"/> +
    /// <see cref="SKBlendMode.Src"/>，2 抽样点即盒式平均，无需 mip 全局缓存）；
    /// 任一轴不是严格 2:1/1:1 时该阶段改走**面积平均**，避免非整数倍率只平均 2 个抽样点留下的拍频。
    /// 中间级位图两两交替、画完即释放。
    /// </summary>
    /// <param name="source">源图像，所有权不转移。</param>
    /// <param name="destinationInfo">目标位图信息（提供本次缩放的尺寸上界）。</param>
    /// <returns>最后一级位图（调用方释放）；不适用 8 位四通道或两轴都无需预滤波时返回 null。</returns>
    private static SKBitmap? PrefilterByBoxHalving(SKImage source, SKImageInfo destinationInfo)
    {
        if (!IsEightBitFourChannel(destinationInfo.ColorType) || !IsEightBitFourChannel(source.ColorType))
            return null;

        int targetW = destinationInfo.Width;
        int targetH = destinationInfo.Height;
        int currentW = source.Width;
        int currentH = source.Height;
        if (!NeedsBoxPrefilter(currentW, targetW) && !NeedsBoxPrefilter(currentH, targetH)) return null;

        SKImage stageSource = source;
        SKBitmap? stageBitmap = null;
        SKImage? stageImage = null;
        try
        {
            while (NeedsBoxPrefilter(currentW, targetW) || NeedsBoxPrefilter(currentH, targetH))
            {
                int nextW = BoxPrefilterStageLength(currentW, targetW);
                int nextH = BoxPrefilterStageLength(currentH, targetH);
                var stageInfo = new SKImageInfo(nextW, nextH, source.ColorType, source.AlphaType, source.ColorSpace);
                var next = new SKBitmap(stageInfo);
                try
                {
                    if (IsBoxFastPath(currentW, nextW) && IsBoxFastPath(currentH, nextH))
                    {
                        using var canvas = new SKCanvas(next);
                        canvas.Clear(SKColors.Transparent);
                        using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
                        canvas.DrawImage(stageSource,
                            SKRect.Create(0, 0, currentW, currentH),
                            SKRect.Create(0, 0, nextW, nextH),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), paint);
                    }
                    else
                    {
                        AreaAverageStage(stageSource, next);
                    }
                }
                catch
                {
                    next.Dispose();
                    throw;
                }

                // 上一级只服务这一遍绘制：画完即释放（先释放引用它的图像，再释放位图）。
                stageImage?.Dispose();
                stageBitmap?.Dispose();
                stageBitmap = next;
                // 标记不可变后 SKImage 直接共享像素，避免可变位图被再拷一份。
                next.SetImmutable();
                stageImage = SKImage.FromBitmap(next);
                stageSource = stageImage;
                currentW = nextW;
                currentH = nextH;
            }

            var result = stageBitmap;
            stageBitmap = null;
            return result;
        }
        finally
        {
            stageImage?.Dispose();
            stageBitmap?.Dispose();
        }
    }

    /// <summary>
    /// 用二维面积平均把 8 位源填进阶段目标位图；目标位图沿用调用方的 <see cref="SKImageInfo"/>
    /// （色彩类型、alpha 语义与行距），调用方负责其生命周期。
    /// 仅接受 <see cref="SKAlphaType.Premul"/> / <see cref="SKAlphaType.Opaque"/> 的 8 位表面：
    /// 预乘 alpha 的面积平均语义明确，其它位深与 alpha 语义不走级联盒式预滤波。
    /// </summary>
    /// <param name="source">源图像（需可读取光栅像素），所有权不转移。</param>
    /// <param name="target">阶段目标位图。</param>
    private static unsafe void AreaAverageStage(SKImage source, SKBitmap target)
    {
        using var pixmap = source.PeekPixels();
        if (pixmap == null || pixmap.GetPixels() == IntPtr.Zero
            || !IsEightBitFourChannel(pixmap.ColorType) || pixmap.ColorType != target.ColorType)
        {
            throw new InvalidOperationException(
                $"级联盒式预滤波需要可读取的同格式 8 位源：{pixmap?.ColorType} → {target.ColorType}");
        }

        AreaAverage((byte*)pixmap.GetPixels(), pixmap.Width, pixmap.Height, pixmap.RowBytes,
            (byte*)target.GetPixels(), target.Width, target.Height, target.RowBytes,
            target.Info.AlphaType == SKAlphaType.Opaque);
    }

    /// <summary>
    /// 8 位预乘像素的二维面积平均：按 1-D 权重直接逐输出像素累加，不分配整图浮点中间缓冲；
    /// 输出行之间互不相交，可按行并行且无全局状态。逐像素求和顺序固定，结果确定。
    /// </summary>
    /// <param name="source">源像素起点。</param>
    /// <param name="sourceWidth">源宽。</param>
    /// <param name="sourceHeight">源高。</param>
    /// <param name="sourceStride">源行距。</param>
    /// <param name="target">目标像素起点。</param>
    /// <param name="targetWidth">目标宽。</param>
    /// <param name="targetHeight">目标高。</param>
    /// <param name="targetStride">目标行距。</param>
    /// <param name="opaque">目标为不透明表面时忽略源 alpha 字节并写满 alpha。</param>
    private static unsafe void AreaAverage(byte* source, int sourceWidth, int sourceHeight, int sourceStride,
        byte* target, int targetWidth, int targetHeight, int targetStride, bool opaque)
    {
        var horizontal = BuildAreaWeights(sourceWidth, targetWidth);
        var vertical = BuildAreaWeights(sourceHeight, targetHeight);
        IntPtr sourceBase = (IntPtr)source;
        IntPtr targetBase = (IntPtr)target;

        void WriteRow(int y)
        {
            byte* sourceRoot = (byte*)sourceBase;
            byte* targetRow = (byte*)targetBase + (long)y * targetStride;
            int verticalStart = vertical.Start[y];
            int verticalCount = vertical.Taps[y];
            for (int x = 0; x < targetWidth; x++)
            {
                int horizontalStart = horizontal.Start[x];
                int horizontalCount = horizontal.Taps[x];
                double b = 0, g = 0, r = 0, a = 0;
                for (int v = 0; v < verticalCount; v++)
                {
                    double verticalWeight = vertical.Values[verticalStart + v];
                    byte* sourceRow = sourceRoot + (long)vertical.Index[verticalStart + v] * sourceStride;
                    for (int h = 0; h < horizontalCount; h++)
                    {
                        double weight = verticalWeight * horizontal.Values[horizontalStart + h];
                        byte* pixel = sourceRow + horizontal.Index[horizontalStart + h] * 4;
                        b += pixel[0] * weight;
                        g += pixel[1] * weight;
                        r += pixel[2] * weight;
                        a += pixel[3] * weight;
                    }
                }

                byte alpha = opaque ? byte.MaxValue : ToByte(a);
                byte* targetPixel = targetRow + x * 4;
                // 预乘像素保持 color ≤ alpha：四舍五入可能让颜色比 alpha 高 1，钳到 alpha 内。
                targetPixel[0] = opaque ? ToByte(b) : Math.Min(ToByte(b), alpha);
                targetPixel[1] = opaque ? ToByte(g) : Math.Min(ToByte(g), alpha);
                targetPixel[2] = opaque ? ToByte(r) : Math.Min(ToByte(r), alpha);
                targetPixel[3] = alpha;
            }
        }

        if ((long)targetWidth * targetHeight < 262_144)
        {
            for (int y = 0; y < targetHeight; y++) WriteRow(y);
        }
        else
        {
            System.Threading.Tasks.Parallel.For(0, targetHeight, WriteRow);
        }
    }

    /// <summary>四舍五入到字节并夹取（权重已归一，正常不会越界）。</summary>
    /// <param name="value">加权和。</param>
    /// <returns>0–255 的字节。</returns>
    private static byte ToByte(double value) => (byte)Math.Clamp((int)(value + 0.5), 0, 255);

    /// <summary>
    /// 面积平均阶段的 1-D 权重：等长轴逐像素直通；缩小轴复用 <see cref="BuildWeights"/>
    /// （ratio ≥ 2 取面积权重，其余取 Mitchell）。
    /// </summary>
    /// <param name="sourceLength">源长度。</param>
    /// <param name="targetLength">目标长度。</param>
    /// <returns>权重表。</returns>
    private static ResampleWeights BuildAreaWeights(int sourceLength, int targetLength)
    {
        if (sourceLength != targetLength) return BuildWeights(sourceLength, targetLength);

        var start = new int[targetLength];
        var taps = new int[targetLength];
        var index = new int[targetLength];
        var values = new float[targetLength];
        for (var i = 0; i < targetLength; i++)
        {
            start[i] = i;
            taps[i] = 1;
            index[i] = i;
            values[i] = 1f;
        }

        return new ResampleWeights(start, taps, index, values);
    }

    /// <summary>
    /// 把源（缩小 ≥2× 时先经一次级联盒式预滤波）交给绘制回调，回调结束即释放中间位图。
    /// 预滤波因此对每次缩放只执行一次，单线程与行带并行、Mitchell 与 Linear 精修共用同一输入。
    /// 平台壳的零拷贝 8 位导航/代理缩放也复用本入口；源或目标不是 8 位四通道时回调直接拿到原源。
    /// 目标尺寸按**源朝向**给出（预滤波表面自身的宽高），与回调最终绘制到的显示朝向目标无关。
    /// 仅接受 <see cref="SKAlphaType.Premul"/> / <see cref="SKAlphaType.Opaque"/> 的 8 位表面。
    /// </summary>
    /// <param name="source">源图像，所有权不转移。</param>
    /// <param name="targetWidth">预滤波阶段目标宽（源朝向像素）。</param>
    /// <param name="targetHeight">预滤波阶段目标高（源朝向像素）。</param>
    /// <param name="targetColorType">阶段位图的色彩类型（8 位四通道时才预滤波）。</param>
    /// <param name="draw">用有效源执行绘制。</param>
    internal static void WithPrefilteredSource(SKImage source, int targetWidth, int targetHeight,
        SKColorType targetColorType, Action<SKImage> draw)
    {
        var prefiltered = PrefilterByBoxHalving(source,
            new SKImageInfo(targetWidth, targetHeight, targetColorType));
        SKImage? prefilteredImage = null;
        try
        {
            var effective = source;
            if (prefiltered != null)
            {
                prefilteredImage = SKImage.FromBitmap(prefiltered);
                effective = prefilteredImage;
            }

            draw(effective);
        }
        finally
        {
            prefilteredImage?.Dispose();
            prefiltered?.Dispose();
        }
    }

    /// <summary>目标位图版本：阶段尺寸取位图宽高，色彩类型取位图类型。</summary>
    /// <param name="source">源图像，所有权不转移。</param>
    /// <param name="destination">目标位图（提供阶段位图的尺寸与格式）。</param>
    /// <param name="draw">用有效源执行绘制。</param>
    internal static void WithPrefilteredSource(SKImage source, SKBitmap destination, Action<SKImage> draw)
        => WithPrefilteredSource(source, destination.Width, destination.Height, destination.ColorType, draw);

    /// <summary>
    /// F16 线性表面的数值重采样(纯托管、不经过 Skia 画布):扩展色域(负值 / &gt;1)逐位保留。
    /// </summary>
    /// <remarks>
    /// 为什么要自己算:Skia 会把 F16→F16 的画布绘制钳到 [0,1](实测 P3 红 1.2246/−0.042/−0.0196 缩放后变 (1,0,0);
    /// 把源与目标的色彩空间都置空、alpha 按不透明处理也一样),而线性广色域表面的负值与超一正是要保住的信息。
    /// 重采样质量按缩放比自适应、两种都不是最近邻:
    /// 缩小 ≥2× 走**面积平均**(重下采样的理想前置滤波,无振铃);
    /// 轻微缩放走 **Mitchell**(B=C=1/3, support 2,与 Skia 的 Mitchell 同族口径)。两遍都按预计算权重可分离执行。
    /// </remarks>
    /// <param name="source">F16 源图像(所有权不转移)。</param>
    /// <param name="width">目标宽。</param>
    /// <param name="height">目标高。</param>
    /// <returns>缩放结果;失败返回 null。</returns>
    private static unsafe DecodedImage? ScaleF16Numeric(DecodedImage source, int width, int height)
    {
        if (source.Encoding != PixelEncoding.RgbaF16 || width <= 0 || height <= 0) return null;
        int sw = source.Width, sh = source.Height;
        if (sw <= 0 || sh <= 0) return null;

        var horizontal = BuildWeights(sw, width);
        var vertical = BuildWeights(sh, height);

        // 水平一遍:sw×sh → width×sh(浮点中间,避免半精度在多次加权里累积误差)
        var intermediate = ArrayPool<float>.Shared.Rent(checked(width * sh * 4));
        try
        {
            fixed (byte* sourcePixels = source.Pixels)
            fixed (float* intermediatePixels = intermediate)
            {
                var sourceAddress = (nint)sourcePixels;
                var intermediateAddress = (nint)intermediatePixels;

                unsafe void HorizontalRow(int y)
                {
                    var row = (ushort*)sourceAddress + (long)y * (source.Stride / 2);
                    var targetRow = (long)y * width * 4;
                    var target = (float*)intermediateAddress;
                    for (var x = 0; x < width; x++)
                    {
                        var start = horizontal.Start[x];
                        var count = horizontal.Taps[x];
                        float r = 0, g = 0, b = 0, a = 0;
                        for (var t = 0; t < count; t++)
                        {
                            var weight = horizontal.Values[start + t];
                            var at = horizontal.Index[start + t] * 4;
                            r += (float)BitConverter.UInt16BitsToHalf(row[at]) * weight;
                            g += (float)BitConverter.UInt16BitsToHalf(row[at + 1]) * weight;
                            b += (float)BitConverter.UInt16BitsToHalf(row[at + 2]) * weight;
                            a += (float)BitConverter.UInt16BitsToHalf(row[at + 3]) * weight;
                        }
                        var at2 = targetRow + (long)x * 4;
                        target[at2] = r;
                        target[at2 + 1] = g;
                        target[at2 + 2] = b;
                        target[at2 + 3] = a;
                    }
                }

                if ((long)width * sh >= 262_144) System.Threading.Tasks.Parallel.For(0, sh, HorizontalRow);
                else for (var y = 0; y < sh; y++) HorizontalRow(y);
            }

            // 垂直一遍:width×sh → width×height,并直接写半精度
            var stride = checked(width * 8);
            var buffer = ImageBufferPool.Rent(checked(stride * height));
            try
            {
                fixed (float* midPixels = intermediate)
                fixed (byte* targetPixels = buffer)
                {
                    var midAddress = (nint)midPixels;
                    var targetAddress = (nint)targetPixels;

                    unsafe void VerticalRow(int y)
                    {
                        var mid = (float*)midAddress;
                        var start = vertical.Start[y];
                        var count = vertical.Taps[y];
                        var targetRow = (ushort*)(targetAddress + (long)y * stride);
                        for (var x = 0; x < width; x++)
                        {
                            float r = 0, g = 0, b = 0, a = 0;
                            for (var t = 0; t < count; t++)
                            {
                                var weight = vertical.Values[start + t];
                                var at = ((long)vertical.Index[start + t] * width + x) * 4;
                                r += mid[at] * weight;
                                g += mid[at + 1] * weight;
                                b += mid[at + 2] * weight;
                                a += mid[at + 3] * weight;
                            }
                            var at2 = x * 4;
                            targetRow[at2] = BitConverter.HalfToUInt16Bits((Half)r);
                            targetRow[at2 + 1] = BitConverter.HalfToUInt16Bits((Half)g);
                            targetRow[at2 + 2] = BitConverter.HalfToUInt16Bits((Half)b);
                            targetRow[at2 + 3] = BitConverter.HalfToUInt16Bits((Half)a);
                        }
                    }

                    if ((long)width * height >= 262_144) System.Threading.Tasks.Parallel.For(0, height, VerticalRow);
                    else for (var y = 0; y < height; y++) VerticalRow(y);
                }

                return ImageBufferPool.CreateImage(buffer, width, height, stride, PixelEncoding.RgbaF16,
                    source.ColorSpace, source.SourceWidth, source.SourceHeight, source.Orientation, IccOf(source));
            }
            catch
            {
                ImageBufferPool.Return(buffer);
                throw;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(intermediate);
        }
    }

    /// <summary>一维重采样权重(每个输出位置一段连续 Tap:源下标 + 已归一化权重)。</summary>
    private sealed class ResampleWeights(int[] start, int[] taps, int[] index, float[] values)
    {
        /// <summary>第 i 个输出位置在 <see cref="Values"/> 中的起点。</summary>
        public int[] Start { get; } = start;

        /// <summary>第 i 个输出位置的 Tap 数。</summary>
        public int[] Taps { get; } = taps;

        /// <summary>Tap 对应的源下标。</summary>
        public int[] Index { get; } = index;

        /// <summary>Tap 权重(同一输出位置的权重和为 1)。</summary>
        public float[] Values { get; } = values;
    }

    /// <summary>
    /// 生成一维权重:缩小 ≥2× 用面积平均(重下采样理想前置滤波),否则用 Mitchell(B=C=1/3,support 2)。
    /// </summary>
    /// <param name="sourceLength">源长度。</param>
    /// <param name="targetLength">目标长度。</param>
    /// <returns>权重表。</returns>
    private static ResampleWeights BuildWeights(int sourceLength, int targetLength)
    {
        var start = new int[targetLength];
        var taps = new int[targetLength];
        var indices = new List<int>(targetLength * 4);
        var values = new List<float>(targetLength * 4);
        var ratio = (double)sourceLength / targetLength;
        var area = ratio >= 2;

        for (var i = 0; i < targetLength; i++)
        {
            start[i] = values.Count;
            var begin = i * ratio;
            var end = (i + 1) * ratio;
            var total = 0d;
            if (area)
            {
                var first = Math.Max(0, (int)Math.Floor(begin));
                var last = Math.Min(sourceLength - 1, (int)Math.Ceiling(end) - 1);
                for (var s = first; s <= last; s++)
                {
                    var overlap = Math.Min(end, s + 1) - Math.Max(begin, s);
                    if (overlap <= 0) continue;
                    indices.Add(s);
                    values.Add((float)overlap);
                    total += overlap;
                }
            }
            else
            {
                var center = (i + 0.5) * ratio - 0.5;
                var first = Math.Max(0, (int)Math.Ceiling(center - 2));
                var last = Math.Min(sourceLength - 1, (int)Math.Floor(center + 2));
                for (var s = first; s <= last; s++)
                {
                    var weight = Mitchell(Math.Abs(s - center));
                    if (weight <= 0) continue;
                    indices.Add(s);
                    values.Add((float)weight);
                    total += weight;
                }
            }

            taps[i] = values.Count - start[i];
            if (total <= 0)
            {
                // 退化宽度(理论上不会发生):退化为最近邻一个像素,保持权重归一。
                indices.Add(Math.Clamp((int)Math.Round(begin), 0, sourceLength - 1));
                values.Add(1f);
                taps[i] = 1;
                continue;
            }

            for (var k = start[i]; k < values.Count; k++) values[k] = (float)(values[k] / total);
        }

        return new ResampleWeights(start, taps, [.. indices], [.. values]);
    }

    /// <summary>Mitchell–Netravali 三次核(B = C = 1/3,与 Skia <c>SkCubicResampler.Mitchell</c> 同参数)。</summary>
    /// <param name="x">到采样中心的距离(≥0)。</param>
    /// <returns>核权重。</returns>
    private static double Mitchell(double x)
    {
        const double b = 1d / 3, c = 1d / 3;
        var x2 = x * x;
        var x3 = x2 * x;
        if (x < 1)
            return ((12 - 9 * b - 6 * c) * x3 + (-18 + 12 * b + 6 * c) * x2 + (6 - 2 * b)) / 6;
        if (x < 2)
            return ((-b - 6 * c) * x3 + (6 * b + 30 * c) * x2 + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6;
        return 0;
    }

    /// <summary>
    /// F16 方向变换:90° 整数倍旋转 + 水平镜像都是整数像素置换,不需要插值。
    /// 逐像素搬运经 <see cref="PixelTransform"/>,既不重采样也不经过画布,因此扩展色域(负值 / &gt;1)与位模式都原样保留。
    /// </summary>
    /// <param name="src">F16 源图像(所有权不转移)。</param>
    /// <param name="rotationCw">顺时针旋转角度。</param>
    /// <param name="mirror">旋转前是否水平镜像。</param>
    /// <returns>变换后的新图像;失败返回 null。</returns>
    private static DecodedImage? OrientF16Numeric(DecodedImage src, int rotationCw, bool mirror)
    {
        var (dw, dh) = PixelTransform.RotatedSize(src, rotationCw);
        var stride = checked(dw * 8);
        var buffer = ImageBufferPool.Rent(checked(stride * dh));
        try
        {
            PixelTransform.RotateInto(src, buffer, stride, rotationCw, mirror);
            return ImageBufferPool.CreateImage(buffer, dw, dh, stride, PixelEncoding.RgbaF16, src.ColorSpace,
                rotationCw is 90 or 270 ? src.SourceHeight : src.SourceWidth,
                rotationCw is 90 or 270 ? src.SourceWidth : src.SourceHeight,
                1,
                IccOf(src));
        }
        catch
        {
            ImageBufferPool.Return(buffer);
            throw;
        }
    }

    /// <summary>
    /// Rgb24 → Bgra32 转换(alpha 置 255);输入已是 Bgra32 时返回 null(调用方无需转换)。
    /// 无重采样,行的字节序改变、色彩语义不变:色彩标签与 ICC 原样带到产物。缓冲池租用。
    /// </summary>
    /// <param name="src">源图像,所有权不转移。</param>
    /// <returns>转换结果;编码非 Rgb24 或失败返回 null。</returns>
    public static DecodedImage? ToBgra32(DecodedImage src)
    {
        if (src.Encoding != PixelEncoding.Rgb24) return null;
        int w = src.Width, h = src.Height;
        try
        {
            int stride = checked(w * 4);
            var dest = ImageBufferPool.Rent(checked(stride * h));
            try
            {
                PixelTransform.Rgb24ToBgra32(src, dest, stride);
                return ImageBufferPool.CreateImage(dest, w, h, stride, PixelEncoding.Bgra32, src.ColorSpace,
                    src.SourceWidth, src.SourceHeight, src.Orientation, IccOf(src));
            }
            catch
            {
                ImageBufferPool.Return(dest);
                throw;
            }
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.ToBgra32 failed");
            return null;
        }
    }

    /// <summary>
    /// 按顺时针角度(0/90/180/270)与可选水平镜像,把传感器朝向像素变换到显示朝向。
    /// 变换顺序:平移到源中心 → (水平镜像) → (顺时针旋转) → 平移到目标中心;返回新对象。
    /// 支持 Bgra32/Rgba8/RgbaF16(Skia 无 24 位打包格式,Rgb24 源需先转 Bgra32)。
    /// 产物已是显示朝向,故方向契约归 1,源几何在 90°/270° 时随之互换;色彩标签与 ICC 原样保留。
    /// </summary>
    /// <param name="src">源图像,所有权不转移。</param>
    /// <param name="rotationCw">顺时针旋转角度。</param>
    /// <param name="mirror">旋转前是否水平镜像。</param>
    /// <returns>变换后的新图像;编码或尺寸不受支持时返回 null。</returns>
    public static DecodedImage? ApplyOrientation(DecodedImage src, int rotationCw, bool mirror)
    {
        if (rotationCw is not (0 or 90 or 180 or 270))
            throw new ArgumentOutOfRangeException(nameof(rotationCw));
        if (src.Encoding is PixelEncoding.Rgb24) return null;

        int sw = src.Width, sh = src.Height;
        bool swap = rotationCw is 90 or 270;
        int dw = swap ? sh : sw;
        int dh = swap ? sw : sh;

        try
        {
            // F16 走逐像素置换:画布旋转会重采样,且色彩管理步骤会把扩展色域钳到 [0,1]。
            if (src.Encoding == PixelEncoding.RgbaF16) return OrientF16Numeric(src, rotationCw, mirror);

            using var space = SkColorSpaces.Resolve(src.ColorSpace, src.IccProfile);
            using var dst = new SKBitmap(InfoFor(src.Encoding, dw, dh, space.Space));
            using (var canvas = new SKCanvas(dst))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Translate(dw / 2f, dh / 2f);
                if (rotationCw != 0) canvas.RotateDegrees(rotationCw);
                if (mirror) canvas.Scale(-1, 1);
                canvas.Translate(-sw / 2f, -sh / 2f);
                canvas.DrawImage(FromBytes(src), 0, 0);
            }
            return FromSkBitmap(dst,
                swap ? src.SourceHeight : src.SourceWidth,
                swap ? src.SourceWidth : src.SourceHeight,
                src.ColorSpace, IccOf(src), orientation: 1);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.ApplyOrientation failed");
            return null;
        }
    }

    /// <summary>
    /// 按源像素坐标裁剪(行级字节拷贝,无重采样);缓冲池租用,保留源的像素编码、色彩标签与待应用方向。
    /// 产物几何就是裁剪块本身,故源尺寸按裁剪块计。
    /// </summary>
    /// <param name="src">源图像,所有权不转移。</param>
    /// <param name="x">左上角 X。</param>
    /// <param name="y">左上角 Y。</param>
    /// <param name="width">裁剪宽。</param>
    /// <param name="height">裁剪高。</param>
    /// <returns>裁剪结果;失败返回 null。</returns>
    public static DecodedImage? Crop(DecodedImage src, int x, int y, int width, int height)
    {
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > src.Width || y + height > src.Height)
            return null;

        int bpp = DecodedImage.BytesPerPixel(src.Encoding);
        var rowBytes = checked(width * bpp);
        var dest = ImageBufferPool.Rent(checked(rowBytes * height));
        for (int row = 0; row < height; row++)
        {
            Array.Copy(src.Pixels, (long)(y + row) * src.Stride + (long)x * bpp, dest, (long)row * rowBytes, rowBytes);
        }
        return ImageBufferPool.CreateImage(dest, width, height, rowBytes, src.Encoding, src.ColorSpace,
            orientation: src.Orientation, iccProfile: IccOf(src));
    }

    /// <summary>
    /// SKBitmap → DecodedImage 行级拷贝(Bgra8888 / Rgba8888 / RgbaF16);缓冲池租用。
    /// 编码由位图的色彩类型决定,色彩标签与 ICC 由调用方给出。
    /// </summary>
    /// <param name="bmp">源位图。</param>
    /// <param name="sourceWidth">可选的原始像素宽；零表示使用当前位图宽度。</param>
    /// <param name="sourceHeight">可选的原始像素高；零表示使用当前位图高度。</param>
    /// <param name="colorSpace">产物的色彩标签。</param>
    /// <param name="iccProfile">产物携带的 ICC profile。</param>
    /// <param name="orientation">产物仍待应用的方向。</param>
    /// <returns>转换结果;尺寸非法或格式不符返回 null。</returns>
    public static DecodedImage? FromSkBitmap(SKBitmap? bmp, int sourceWidth = 0, int sourceHeight = 0,
        ImageColorSpace colorSpace = ImageColorSpace.Legacy, byte[]? iccProfile = null, int orientation = 1)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return null;
        if (EncodingOf(bmp.ColorType) is not { } encoding) return null;

        long copyBytes = (long)bmp.RowBytes * bmp.Height;
        var bytes = ImageBufferPool.Rent((int)Math.Min(copyBytes, int.MaxValue));
        unsafe
        {
            var srcPtr = (byte*)bmp.GetPixels();
            if (srcPtr == null)
            {
                ImageBufferPool.Return(bytes);
                return null;
            }
            // 池化缓冲长度是分档对齐后的值,可能大于实际数据——只拷实际字节数
            fixed (byte* destPtr = bytes)
            {
                Buffer.MemoryCopy(srcPtr, destPtr, bytes.Length, copyBytes);
            }
        }
        return ImageBufferPool.CreateImage(bytes, bmp.Width, bmp.Height, bmp.RowBytes, encoding,
            colorSpace, sourceWidth, sourceHeight, orientation, iccProfile);
    }

    /// <summary>源的 ICC 字节副本;无 ICC 时返回 null(产物按"无 profile"记账,不额外分配空数组)。</summary>
    private static byte[]? IccOf(DecodedImage image) => image.IccProfile.IsEmpty ? null : image.IccProfile.ToArray();

    /// <summary>Skia 色彩类型 → 像素编码;本层不产生的类型返回 null(不猜字节序)。</summary>
    private static PixelEncoding? EncodingOf(SKColorType colorType) => colorType switch
    {
        SKColorType.Bgra8888 => PixelEncoding.Bgra32,
        SKColorType.Rgba8888 => PixelEncoding.Rgba8,
        SKColorType.RgbaF16 => PixelEncoding.RgbaF16,
        _ => null,
    };

    /// <summary>
    /// 拉伸缩放到精确尺寸（可改变纵横比；线性采样，
    /// DINO 模型输入等像素契约场景依赖此口径）。缓冲池租用。
    /// 缩小 ≥2× 的轴先做同一套级联盒式预滤波，再由既有的 Linear 采样收尾，
    /// 避免大倍率下线性点采样漏掉细节；低于 2× 的档位保持原有采样核。
    /// 只重采样、不做色彩转换：编码、色彩标签、ICC、源尺寸与方向原样保留。
    /// </summary>
    /// <param name="src">源图像，所有权不转移。</param>
    /// <param name="width">目标宽。</param>
    /// <param name="height">目标高。</param>
    /// <returns>缩放结果；失败返回 null。</returns>
    public static DecodedImage? ScaleToExact(DecodedImage src, int width, int height)
    {
        if (src.Encoding != PixelEncoding.Bgra32 || width <= 0 || height <= 0) return null;

        try
        {
            using var space = SkColorSpaces.Resolve(src.ColorSpace, src.IccProfile);
            using var dst = new SKBitmap(InfoFor(PixelEncoding.Bgra32, width, height, space.Space));
            using (var sourceImage = FromBytes(src))
            {
                WithPrefilteredSource(sourceImage, dst, effective =>
                {
                    using var canvas = new SKCanvas(dst);
                    canvas.Clear(SKColors.Transparent);
                    var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
                    canvas.DrawImage(effective,
                        SKRect.Create(0, 0, effective.Width, effective.Height),
                        SKRect.Create(0, 0, width, height),
                        sampling, new SKPaint());
                });
            }
            return FromSkBitmap(dst, src.SourceWidth, src.SourceHeight, src.ColorSpace, IccOf(src), src.Orientation);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.ScaleToExact failed");
            return null;
        }
    }

    /// <summary>
    /// 测试专用入口：按显式行带数执行与代理缩放相同的 8 位 Mitchell 缩放（SrcOver 合成），
    /// 供契约自检核对"预滤波只做一次、单线程与行带并行逐像素一致"。生产路径不经过本方法。
    /// </summary>
    /// <param name="src">源图像，所有权不转移。</param>
    /// <param name="width">目标宽。</param>
    /// <param name="height">目标高。</param>
    /// <param name="maxBands">显式行带数；null 为生产默认。</param>
    /// <returns>缩放结果；失败返回 null。</returns>
    internal static DecodedImage? ScaleMitchellForTest(DecodedImage src, int width, int height, int? maxBands)
    {
        if (src.Encoding is not (PixelEncoding.Bgra32 or PixelEncoding.Rgba8) || width <= 0 || height <= 0) return null;

        try
        {
            using var space = SkColorSpaces.Resolve(src.ColorSpace, src.IccProfile);
            using var dst = new SKBitmap(InfoFor(src.Encoding, width, height, space.Space));
            using (var sourceImage = FromBytes(src))
            {
                DrawMitchellScaled(sourceImage, dst, SKBlendMode.SrcOver, maxBands);
            }
            return FromSkBitmap(dst, src.SourceWidth, src.SourceHeight, src.ColorSpace, IccOf(src), src.Orientation);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.ScaleMitchellForTest failed");
            return null;
        }
    }

    /// <summary>
    /// 把图像编码为 PNG 写入流(供工具/训练侧落盘;不修改源图像)。
    /// </summary>
    /// <param name="image">源图像。</param>
    /// <param name="stream">目标流。</param>
    /// <returns>是否成功。</returns>
    public static bool SavePng(DecodedImage image, Stream stream)
    {
        try
        {
            using var skImage = FromBytes(image);
            using var data = skImage.Encode(SKEncodedImageFormat.Png, 100);
            if (data == null) return false;
            data.SaveTo(stream);
            return true;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.SavePng failed");
            return false;
        }
    }

    /// <summary>
    /// 把图像编码为 JPEG 写入流（MENU-09 分享导出；调用方应先经 ColorEngine 归正方向并转至 8 位目标色彩空间）。
    /// </summary>
    /// <param name="image">源图像（不修改源图像）。</param>
    /// <param name="stream">目标流。</param>
    /// <param name="quality">JPEG 质量（1–100，默认 92）。</param>
    /// <returns>是否成功。</returns>
    public static bool SaveJpeg(DecodedImage image, Stream stream, int quality = 92)
    {
        try
        {
            using var skImage = FromBytes(image);
            using var data = skImage.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100));
            if (data == null) return false;
            data.SaveTo(stream);
            return true;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "SkiaImageCodec.SaveJpeg failed");
            return false;
        }
    }

    /// <summary>从 DecodedImage 字节构造只读 SKImage(拷贝一次),携带源的色彩空间,绘制时不发生色彩转换。</summary>
    private static SKImage FromBytes(DecodedImage image)
    {
        using var space = SkColorSpaces.Resolve(image.ColorSpace, image.IccProfile);
        var info = InfoFor(image.Encoding, image.Width, image.Height, space.Space);
        var data = SKData.CreateCopy(image.Pixels);
        return SKImage.FromPixels(info, data, image.Stride);
    }
}
