using System;
using System.Threading;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class FastHeifDecoder
{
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
}
