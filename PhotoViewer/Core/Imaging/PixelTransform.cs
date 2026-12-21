using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace PhotoViewer.Core.Imaging;

/// <summary>
/// 纯像素置换原语：只搬字节，不做色彩解释、不决定缓冲分配。
/// 90° 整数倍旋转与水平镜像都是整数像素置换，不需要插值，也不经过画布，
/// 因此 F16 扩展色域（负值 / 大于一）与 8 位预乘 alpha 位模式都原样保留。
/// Rgb24 没有打包画布格式，需先经 <see cref="Rgb24ToBgra32"/> 转为 Bgra32。
/// </summary>
public static class PixelTransform
{
    /// <summary>方向变换后的像素宽高（90°/270° 交换宽高）。</summary>
    /// <param name="source">源图像。</param>
    /// <param name="rotationCw">顺时针旋转角度（0/90/180/270）。</param>
    /// <returns>变换后的宽高。</returns>
    public static (int Width, int Height) RotatedSize(DecodedImage source, int rotationCw)
    {
        ValidateRotation(rotationCw);
        bool swap = rotationCw is 90 or 270;
        return swap ? (source.Height, source.Width) : (source.Width, source.Height);
    }

    /// <summary>
    /// 把源像素按顺时针旋转（可选水平镜像）写入目标缓冲；目标行距须 ≥ 变换后宽度 × 每像素字节数。
    /// 支持的编码为 Bgra32 / Rgba8 / RgbaF16；Rgb24 无打包画布格式，先转 Bgra32。
    /// </summary>
    /// <param name="source">源图像，所有权不转移。</param>
    /// <param name="destination">目标缓冲。</param>
    /// <param name="destinationStride">目标行距。</param>
    /// <param name="rotationCw">顺时针旋转角度（0/90/180/270）。</param>
    /// <param name="mirror">旋转前是否水平镜像。</param>
    public static void RotateInto(DecodedImage source, byte[] destination, int destinationStride, int rotationCw, bool mirror)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ValidateRotation(rotationCw);
        int bpp = PackedBytesPerPixel(source.Encoding);
        var (width, height) = RotatedSize(source, rotationCw);
        if (destinationStride < checked(width * bpp))
            throw new ArgumentOutOfRangeException(nameof(destinationStride));
        if (destination.LongLength < checked((long)(height - 1) * destinationStride + (long)width * bpp))
            throw new ArgumentException("目标缓冲不足", nameof(destination));

        int sw = source.Width, sh = source.Height;
        if (sw <= 0 || sh <= 0) return;

        // 先把方向折算成源行到目标缓冲的扫描参数,像素循环内不再分支。
        long destinationStart, destinationRowStep, destinationPixelStep;
        switch ((rotationCw, mirror))
        {
            case (0, false):
                destinationStart = 0;
                destinationRowStep = destinationStride;
                destinationPixelStep = bpp;
                break;
            case (0, true):
                destinationStart = (long)(sw - 1) * bpp;
                destinationRowStep = destinationStride;
                destinationPixelStep = -bpp;
                break;
            case (90, false):
                destinationStart = (long)(sh - 1) * bpp;
                destinationRowStep = -bpp;
                destinationPixelStep = destinationStride;
                break;
            case (90, true):
                destinationStart = (long)(sw - 1) * destinationStride + (long)(sh - 1) * bpp;
                destinationRowStep = -bpp;
                destinationPixelStep = -destinationStride;
                break;
            case (180, false):
                destinationStart = (long)(sh - 1) * destinationStride + (long)(sw - 1) * bpp;
                destinationRowStep = -destinationStride;
                destinationPixelStep = -bpp;
                break;
            case (180, true):
                destinationStart = (long)(sh - 1) * destinationStride;
                destinationRowStep = -destinationStride;
                destinationPixelStep = bpp;
                break;
            case (270, false):
                destinationStart = (long)(sw - 1) * destinationStride;
                destinationRowStep = bpp;
                destinationPixelStep = -destinationStride;
                break;
            default:
                destinationStart = 0;
                destinationRowStep = bpp;
                destinationPixelStep = destinationStride;
                break;
        }

        bool parallel = sh >= 128 && (long)sw * sh >= 262_144;
        if (bpp == 4)
        {
            RotatePixels<uint>(source.Pixels, source.Stride, destination, sw, sh,
                destinationStart, destinationRowStep, destinationPixelStep, parallel);
        }
        else if (bpp == 8)
        {
            RotatePixels<ulong>(source.Pixels, source.Stride, destination, sw, sh,
                destinationStart, destinationRowStep, destinationPixelStep, parallel);
        }
        else
        {
            RotateBytes(source.Pixels, source.Stride, destination, sw, sh, bpp,
                destinationStart, destinationRowStep, destinationPixelStep, parallel);
        }
    }

    private static void RotatePixels<TPixel>(
        byte[] source, int sourceStride, byte[] destination,
        int sw, int sh, long destinationStart, long destinationRowStep, long destinationPixelStep, bool parallel)
        where TPixel : unmanaged
    {
        int bpp = Unsafe.SizeOf<TPixel>();

        void ProcessRow(int y)
        {
            ref byte sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
            ref byte destinationRef = ref MemoryMarshal.GetArrayDataReference(destination);
            long sourceOffset = (long)y * sourceStride;
            long destinationOffset = destinationStart + (long)y * destinationRowStep;
            for (var x = 0; x < sw; x++)
            {
                Unsafe.WriteUnaligned(
                    ref Unsafe.AddByteOffset(ref destinationRef, (nint)destinationOffset),
                    Unsafe.ReadUnaligned<TPixel>(ref Unsafe.AddByteOffset(ref sourceRef, (nint)sourceOffset)));
                sourceOffset += bpp;
                destinationOffset += destinationPixelStep;
            }
        }

        if (parallel) Parallel.For(0, sh, ProcessRow);
        else for (var y = 0; y < sh; y++) ProcessRow(y);
    }

    private static void RotateBytes(
        byte[] source, int sourceStride, byte[] destination,
        int sw, int sh, int bpp, long destinationStart, long destinationRowStep, long destinationPixelStep, bool parallel)
    {
        void ProcessRow(int y)
        {
            long sourceOffset = (long)y * sourceStride;
            long destinationOffset = destinationStart + (long)y * destinationRowStep;
            for (var x = 0; x < sw; x++)
            {
                for (var i = 0; i < bpp; i++)
                    destination[destinationOffset + i] = source[sourceOffset + i];
                sourceOffset += bpp;
                destinationOffset += destinationPixelStep;
            }
        }

        if (parallel) Parallel.For(0, sh, ProcessRow);
        else for (var y = 0; y < sh; y++) ProcessRow(y);
    }

    /// <summary>Rgb24 → Bgra32（alpha 置 255），无重采样，行的字节序改变、色彩语义不变。</summary>
    /// <param name="source">源图像，编码须为 Rgb24。</param>
    /// <param name="destination">目标缓冲。</param>
    /// <param name="destinationStride">目标行距。</param>
    public static void Rgb24ToBgra32(DecodedImage source, byte[] destination, int destinationStride)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (source.Encoding != PixelEncoding.Rgb24)
            throw new ArgumentException("源编码须为 Rgb24", nameof(source));
        int width = source.Width, height = source.Height;
        int rowBytes = checked(width * 4);
        if (destinationStride < rowBytes) throw new ArgumentOutOfRangeException(nameof(destinationStride));
        if (destination.LongLength < checked((long)(height - 1) * destinationStride + rowBytes))
            throw new ArgumentException("目标缓冲不足", nameof(destination));

        for (int y = 0; y < height; y++)
        {
            long sourceRow = (long)y * source.Stride;
            long targetRow = (long)y * destinationStride;
            for (int x = 0; x < width; x++)
            {
                long si = sourceRow + x * 3;
                long di = targetRow + x * 4;
                destination[di] = source.Pixels[si + 2];     // B
                destination[di + 1] = source.Pixels[si + 1]; // G
                destination[di + 2] = source.Pixels[si];     // R
                destination[di + 3] = 255;
            }
        }
    }

    /// <summary>打包像素的每像素字节数；Rgb24 需先转 Bgra32。</summary>
    private static int PackedBytesPerPixel(PixelEncoding encoding) => encoding switch
    {
        PixelEncoding.Bgra32 => 4,
        PixelEncoding.Rgba8 => 4,
        PixelEncoding.RgbaF16 => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    private static void ValidateRotation(int rotationCw)
    {
        if (rotationCw is not (0 or 90 or 180 or 270))
            throw new ArgumentOutOfRangeException(nameof(rotationCw));
    }
}
