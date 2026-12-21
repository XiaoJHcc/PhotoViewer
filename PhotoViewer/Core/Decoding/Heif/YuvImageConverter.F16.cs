using System;
using System.Runtime.CompilerServices;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class YuvImageConverter
{
    // ---------------------------------------------------------------
    // 输出打包
    // ---------------------------------------------------------------

    private static unsafe void PackHalf8(Plan plan, float* scratch, byte* destination)
    {
        for (var i = 0; i < 8; i++)
        {
            FinishRgb(plan, scratch[i], scratch[8 + i], scratch[16 + i], out var r, out var g, out var b);
            WriteRgbaHalf(destination + (i * 8), r, g, b);
        }
    }

    private static unsafe void PackHalf1(Plan plan, float* rgb, byte* destination)
    {
        FinishRgb(plan, rgb[0], rgb[1], rgb[2], out var r, out var g, out var b);
        WriteRgbaHalf(destination, r, g, b);
    }

    private static unsafe void PackHalf(Plan plan, float* interleaved, int width, byte* destination)
    {
        for (var x = 0; x < width; x++)
        {
            var source = interleaved + ((long)x * 3);
            FinishRgb(plan, source[0], source[1], source[2], out var r, out var g, out var b);
            WriteRgbaHalf(destination + ((long)x * 8), r, g, b);
        }
    }

    /// <summary>写入 RGBA 四个半浮点(R/G 与 B/1.0 各一次 4 字节存储;alpha 为常量 0x3C00)。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void WriteRgbaHalf(byte* target, float r, float g, float b)
    {
        Unsafe.WriteUnaligned(ref *target, ToHalfBits(r) | (ToHalfBits(g) << 16));
        Unsafe.WriteUnaligned(ref *(target + 4), ToHalfBits(b) | 0x3C000000u);
    }

    /// <summary>
    /// float32 → IEEE 半浮点(就近舍入到偶数)。
    /// </summary>
    /// <remarks>
    /// 输入已由 <see cref="Linearize"/> 限制在 [0,1]:正规数走"加半个 ulp 再截断"的整数快路,
    /// 小于最小正规数 2^-14 的线性值改用次正规公式 <c>round(v·2^24)</c>,两级都保持就近舍入。
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ToHalfBits(float value)
    {
        if (value < 6.1035156e-5f) return (uint)((value * 16777216f) + 0.5f);
        var bits = BitConverter.SingleToUInt32Bits(value);
        return ((bits + 0xFFFu + ((bits >> 13) & 1u)) >> 13) - 0x1C000u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void WriteHalf(byte* target, float value)
        => Unsafe.WriteUnaligned(ref *target, BitConverter.HalfToUInt16Bits((Half)value));
}
