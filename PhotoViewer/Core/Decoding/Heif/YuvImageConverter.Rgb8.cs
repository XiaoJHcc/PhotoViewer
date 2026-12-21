using System.Runtime.CompilerServices;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class YuvImageConverter
{
    private static unsafe void PackBgra8(Plan plan, float* scratch, byte* destination)
    {
        for (var i = 0; i < 8; i++)
        {
            PackBgraPixel(plan, scratch[i], scratch[8 + i], scratch[16 + i], destination + (i * 4));
        }
    }

    private static unsafe void PackBgra1(Plan plan, float* rgb, byte* destination)
        => PackBgraPixel(plan, rgb[0], rgb[1], rgb[2], destination);

    private static unsafe void PackBgra(Plan plan, float* interleaved, int width, byte* destination)
    {
        for (var x = 0; x < width; x++)
        {
            var source = interleaved + ((long)x * 3);
            PackBgraPixel(plan, source[0], source[1], source[2], destination + ((long)x * 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void PackBgraPixel(Plan plan, float gr, float gg, float gb, byte* target)
    {
        if (plan.LinearToSrgbRequired)
        {
            FinishRgb(plan, gr, gg, gb, out var r, out var g, out var b);
            target[0] = QuantizeLinear(b);
            target[1] = QuantizeLinear(g);
            target[2] = QuantizeLinear(r);
        }
        else
        {
            target[0] = QuantizeGamma(gb);
            target[1] = QuantizeGamma(gg);
            target[2] = QuantizeGamma(gr);
        }
        target[3] = 255;
    }

    private static unsafe void PackRgba8(Plan plan, float* scratch, byte* destination)
    {
        for (var i = 0; i < 8; i++)
        {
            PackRgbaPixel(plan, scratch[i], scratch[8 + i], scratch[16 + i], destination + (i * 4));
        }
    }

    private static unsafe void PackRgba1(Plan plan, float* rgb, byte* destination)
        => PackRgbaPixel(plan, rgb[0], rgb[1], rgb[2], destination);

    private static unsafe void PackRgba(Plan plan, float* interleaved, int width, byte* destination)
    {
        for (var x = 0; x < width; x++)
        {
            var source = interleaved + ((long)x * 3);
            PackRgbaPixel(plan, source[0], source[1], source[2], destination + ((long)x * 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void PackRgbaPixel(Plan plan, float gr, float gg, float gb, byte* target)
    {
        if (plan.Rgba8ToP3)
        {
            FinishRgbToP3(plan, gr, gg, gb, out var pr, out var pg, out var pb);
            target[0] = QuantizeLinear(pr);
            target[1] = QuantizeLinear(pg);
            target[2] = QuantizeLinear(pb);
        }
        else if (plan.LinearToSrgbRequired)
        {
            FinishRgb(plan, gr, gg, gb, out var sr, out var sg, out var sb);
            target[0] = QuantizeLinear(sr);
            target[1] = QuantizeLinear(sg);
            target[2] = QuantizeLinear(sb);
        }
        else
        {
            target[0] = QuantizeGamma(gr);
            target[1] = QuantizeGamma(gg);
            target[2] = QuantizeGamma(gb);
        }
        target[3] = 255;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte QuantizeGamma(float gamma)
    {
        var value = gamma * 255f;
        if (!(value > 0f)) return 0;
        if (value >= 255f) return 255;
        return (byte)(value + 0.5f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte QuantizeLinear(float linear)
    {
        if (!(linear > 0f)) return 0;
        if (linear >= 1f) return 255;
        return (byte)((Encode(linear) * 255f) + 0.5f);
    }
}
