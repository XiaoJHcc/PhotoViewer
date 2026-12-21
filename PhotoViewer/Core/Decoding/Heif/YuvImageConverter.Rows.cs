using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class YuvImageConverter
{
    // ---------------------------------------------------------------
    // 逐像素直通(目标尺寸 == 画布)
    // ---------------------------------------------------------------

    private static unsafe void RunFullResolution(Plan plan, byte* destination, ParallelOptions options)
    {
        var bands = (plan.TargetHeight + FullResBandRows - 1) / FullResBandRows;
        if (options.MaxDegreeOfParallelism == 1 && options.TaskScheduler == TaskScheduler.Default)
        {
            RunFullResolutionRange(plan, destination, 0, bands);
            return;
        }
        Parallel.For(0, bands, options, band =>
        {
            var startY = band * FullResBandRows;
            var endY = Math.Min(plan.TargetHeight, startY + FullResBandRows);
            var scratch = stackalloc float[24];
            var single = stackalloc float[3];
            for (var y = startY; y < endY; y++)
            {
                var row = destination + ((long)y * plan.DestinationStride);
                ConvertRow(plan, y, row, scratch, single);
            }
        });
    }

    private static unsafe void RunFullResolutionRange(Plan plan, byte* destination, int firstBand, int lastBand)
    {
        var scratch = stackalloc float[24];
        var single = stackalloc float[3];
        for (var band = firstBand; band < lastBand; band++)
        {
            var startY = band * FullResBandRows;
            var endY = Math.Min(plan.TargetHeight, startY + FullResBandRows);
            for (var y = startY; y < endY; y++)
            {
                var row = destination + ((long)y * plan.DestinationStride);
                ConvertRow(plan, y, row, scratch, single);
            }
        }
    }

    /// <summary>按输出格式把一整行画布像素写进目标缓冲。</summary>
    private static unsafe void ConvertRow(Plan plan, int y, byte* destination, float* scratch, float* single)
    {
        switch (plan.Format)
        {
            case OutputFormat.RgbaF16:
                ConvertRowToHalf(plan, y, destination, scratch, single);
                break;
            case OutputFormat.Rgba8:
                ConvertRowToRgba8(plan, y, destination, scratch, single);
                break;
            default:
                ConvertRowToBgra(plan, y, destination, scratch, single);
                break;
        }
    }

    private static unsafe void ConvertRowToHalf(Plan plan, int y, byte* destination, float* scratch, float* single)
    {
        var tileRowBase = plan.TileRowBase(y);
        var localY = plan.LocalY(y);
        var chromaWeight = plan.ChromaWeight(localY);
        for (var column = 0; column < plan.Columns; column++)
        {
            var slot = tileRowBase + column;
            var tileColumn = plan.TileIndex[slot];
            if (tileColumn < 0) continue;
            var tile = plan.Tiles[tileColumn];
            var startX = column * plan.TileWidth;
            var endX = Math.Min(plan.CanvasWidth, startX + plan.TileWidth);
            var output = destination + ((long)startX * 8);
            var localEnd = endX - startX;
            var rows = plan.ResolveRows(tile, localY);

            var localX = 0;
            for (; localX + 8 <= localEnd; localX += 8)
            {
                Load8(plan, rows, localX, chromaWeight, scratch);
                PackHalf8(plan, scratch, output + ((long)localX * 8));
            }
            for (; localX < localEnd; localX++)
            {
                Load1(plan, rows, localX, chromaWeight, single);
                PackHalf1(plan, single, output + ((long)localX * 8));
            }
        }
    }

    private static unsafe void ConvertRowToBgra(Plan plan, int y, byte* destination, float* scratch, float* single)
    {
        var tileRowBase = plan.TileRowBase(y);
        var localY = plan.LocalY(y);
        var chromaWeight = plan.ChromaWeight(localY);
        for (var column = 0; column < plan.Columns; column++)
        {
            var slot = tileRowBase + column;
            var tileColumn = plan.TileIndex[slot];
            if (tileColumn < 0) continue;
            var tile = plan.Tiles[tileColumn];
            var startX = column * plan.TileWidth;
            var endX = Math.Min(plan.CanvasWidth, startX + plan.TileWidth);
            var output = destination + ((long)startX * 4);
            var localEnd = endX - startX;
            var rows = plan.ResolveRows(tile, localY);

            var localX = 0;
            for (; localX + 8 <= localEnd; localX += 8)
            {
                Load8(plan, rows, localX, chromaWeight, scratch);
                PackBgra8(plan, scratch, output + ((long)localX * 4));
            }
            for (; localX < localEnd; localX++)
            {
                Load1(plan, rows, localX, chromaWeight, single);
                PackBgra1(plan, single, output + ((long)localX * 4));
            }
        }
    }

    private static unsafe void ConvertRowToRgba8(Plan plan, int y, byte* destination, float* scratch, float* single)
    {
        var tileRowBase = plan.TileRowBase(y);
        var localY = plan.LocalY(y);
        var chromaWeight = plan.ChromaWeight(localY);
        for (var column = 0; column < plan.Columns; column++)
        {
            var slot = tileRowBase + column;
            var tileColumn = plan.TileIndex[slot];
            if (tileColumn < 0) continue;
            var tile = plan.Tiles[tileColumn];
            var startX = column * plan.TileWidth;
            var endX = Math.Min(plan.CanvasWidth, startX + plan.TileWidth);
            var output = destination + ((long)startX * 4);
            var localEnd = endX - startX;
            var rows = plan.ResolveRows(tile, localY);

            var localX = 0;
            for (; localX + 8 <= localEnd; localX += 8)
            {
                Load8(plan, rows, localX, chromaWeight, scratch);
                PackRgba8(plan, scratch, output + ((long)localX * 4));
            }
            for (; localX < localEnd; localX++)
            {
                Load1(plan, rows, localX, chromaWeight, single);
                PackRgba1(plan, single, output + ((long)localX * 4));
            }
        }
    }

    // ---------------------------------------------------------------
    // 采样与色彩换算
    // ---------------------------------------------------------------

    /// <summary>取 8 个连续像素的 Y/Cb/Cr,按平面写入 <paramref name="destination"/>(各 8 个 float)。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Load8(
        Plan plan,
        in TileRows rows,
        int localX,
        float chromaWeight,
        float* destination)
    {
        Vector128<float> y0, y1, cb0, cb1, cr0, cr1;
        var chroma = plan.Chroma;
        var chromaStride = plan.ChromaPixelStride;
        var sampleShift = plan.SampleShift;

        if (chroma == HeifChromaSampling.Monochrome)
        {
            cb0 = cb1 = cr0 = cr1 = plan.ChromaMidVector;
        }
        else if (chroma == HeifChromaSampling.Yuv444)
        {
            Load8Samples(plan.WideSamples, rows.Cb0, localX, chromaStride, sampleShift, out cb0, out cb1);
            Load8Samples(plan.WideSamples, rows.Cr0, localX, chromaStride, sampleShift, out cr0, out cr1);
        }
        else
        {
            var chromaX = localX >> 1;
            var cb = Load4Samples(plan.WideSamples, rows.Cb0, chromaX, chromaStride, sampleShift);
            var cr = Load4Samples(plan.WideSamples, rows.Cr0, chromaX, chromaStride, sampleShift);
            if (chromaWeight > 0f)
            {
                var nextCb = Load4Samples(plan.WideSamples, rows.Cb1, chromaX, chromaStride, sampleShift);
                var nextCr = Load4Samples(plan.WideSamples, rows.Cr1, chromaX, chromaStride, sampleShift);
                cb += (nextCb - cb) * Vector128.Create(chromaWeight);
                cr += (nextCr - cr) * Vector128.Create(chromaWeight);
            }
            cb0 = Vector128.Shuffle(cb, Vector128.Create(0, 0, 1, 1));
            cb1 = Vector128.Shuffle(cb, Vector128.Create(2, 2, 3, 3));
            cr0 = Vector128.Shuffle(cr, Vector128.Create(0, 0, 1, 1));
            cr1 = Vector128.Shuffle(cr, Vector128.Create(2, 2, 3, 3));
        }

        Load8Samples(plan.WideSamples, rows.Y, localX, 1, sampleShift, out y0, out y1);

        Store4(plan, y0, cb0, cr0, destination, 0);
        Store4(plan, y1, cb1, cr1, destination, 4);
    }

    /// <summary>标量版本,用于不足 8 像素的尾部。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Load1(
        Plan plan,
        in TileRows rows,
        int localX,
        float chromaWeight,
        float* destination)
    {
        var wide = plan.WideSamples;
        var chromaStride = plan.ChromaPixelStride;
        var sampleShift = plan.SampleShift;
        var luma = ReadSample(wide, rows.Y, localX, 1, sampleShift);

        float cb;
        float cr;
        if (plan.Chroma == HeifChromaSampling.Monochrome)
        {
            cb = plan.ChromaMid;
            cr = plan.ChromaMid;
        }
        else
        {
            var chromaX = plan.Chroma == HeifChromaSampling.Yuv444 ? localX : localX >> 1;
            cb = ReadSample(wide, rows.Cb0, chromaX, chromaStride, sampleShift);
            cr = ReadSample(wide, rows.Cr0, chromaX, chromaStride, sampleShift);
            if (chromaWeight > 0f)
            {
                var nextCb = ReadSample(wide, rows.Cb1, chromaX, chromaStride, sampleShift);
                var nextCr = ReadSample(wide, rows.Cr1, chromaX, chromaStride, sampleShift);
                cb += (nextCb - cb) * chromaWeight;
                cr += (nextCr - cr) * chromaWeight;
            }
        }

        Color(plan, luma, cb, cr, out var r, out var g, out var b);
        destination[0] = r;
        destination[1] = g;
        destination[2] = b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Load8Samples(
        bool wide,
        byte* row,
        int index,
        int pixelStride,
        int sampleShift,
        out Vector128<float> low,
        out Vector128<float> high)
    {
        if (wide)
        {
            var samples = (ushort*)row;
            var baseIndex = index * pixelStride;
            var raw = pixelStride == 1
                ? Vector128.LoadUnsafe(ref *(ushort*)(row + ((long)index * 2)))
                : Vector128.Create(
                    samples[baseIndex],
                    samples[baseIndex + pixelStride],
                    samples[baseIndex + (pixelStride * 2)],
                    samples[baseIndex + (pixelStride * 3)],
                    samples[baseIndex + (pixelStride * 4)],
                    samples[baseIndex + (pixelStride * 5)],
                    samples[baseIndex + (pixelStride * 6)],
                    samples[baseIndex + (pixelStride * 7)]);
            if (sampleShift > 0) raw = Vector128.ShiftRightLogical(raw, sampleShift);
            low = Vector128.ConvertToSingle(Vector128.AsInt32(Vector128.WidenLower(raw)));
            high = Vector128.ConvertToSingle(Vector128.AsInt32(Vector128.WidenUpper(raw)));
        }
        else
        {
            var raw = pixelStride == 1
                ? Vector128.Create(Vector64.LoadUnsafe(ref *(row + index)), Vector64<byte>.Zero)
                : Vector128.Create(
                    row[index * pixelStride],
                    row[(index * pixelStride) + pixelStride],
                    row[(index * pixelStride) + (pixelStride * 2)],
                    row[(index * pixelStride) + (pixelStride * 3)],
                    row[(index * pixelStride) + (pixelStride * 4)],
                    row[(index * pixelStride) + (pixelStride * 5)],
                    row[(index * pixelStride) + (pixelStride * 6)],
                    row[(index * pixelStride) + (pixelStride * 7)],
                    (byte)0, (byte)0, (byte)0, (byte)0, (byte)0, (byte)0, (byte)0, (byte)0);
            // 8 位源按校验恒为低位对齐;显式右移只为让路径对任意调用方保持同一语义。
            if (sampleShift > 0) raw = Vector128.ShiftRightLogical(raw, sampleShift);
            var pairs = Vector128.WidenLower(raw);
            low = Vector128.ConvertToSingle(Vector128.AsInt32(Vector128.WidenLower(pairs)));
            high = Vector128.ConvertToSingle(Vector128.AsInt32(Vector128.WidenUpper(pairs)));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector128<float> Load4Samples(bool wide, byte* row, int index, int pixelStride, int sampleShift)
    {
        if (wide)
        {
            var samples = (ushort*)row;
            var baseIndex = index * pixelStride;
            var raw = pixelStride == 1
                ? Vector128.Create(
                    Vector64.LoadUnsafe(ref *(ushort*)(row + ((long)index * 2))),
                    Vector64<ushort>.Zero)
                : Vector128.Create(
                    samples[baseIndex],
                    samples[baseIndex + pixelStride],
                    samples[baseIndex + (pixelStride * 2)],
                    samples[baseIndex + (pixelStride * 3)],
                    (ushort)0, (ushort)0, (ushort)0, (ushort)0);
            if (sampleShift > 0) raw = Vector128.ShiftRightLogical(raw, sampleShift);
            return Vector128.ConvertToSingle(Vector128.AsInt32(Vector128.WidenLower(raw)));
        }
        if (pixelStride == 1)
        {
            var scalar = row + index;
            return Vector128.ConvertToSingle(Vector128.Create((int)scalar[0], scalar[1], scalar[2], scalar[3]));
        }
        var start = index * pixelStride;
        return Vector128.ConvertToSingle(Vector128.Create(
            (int)row[start],
            row[start + pixelStride],
            row[start + (pixelStride * 2)],
            row[start + (pixelStride * 3)]));
    }

    /// <summary>读一个样本:按行内步长定位,高位对齐的源先逻辑右移到低位。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int ReadSample(bool wide, byte* row, int index, int pixelStride, int sampleShift)
    {
        var position = index * pixelStride;
        if (!wide) return row[position];
        var value = ((ushort*)row)[position];
        return sampleShift > 0 ? value >> sampleShift : value;
    }

    /// <summary>
    /// 4 像素的 R'G'B' 写入平面布局的临时行:R 在前 8 个 float、G 次之、B 最后,
    /// <paramref name="channelOffset"/> 决定落在每组的哪 4 个槽位(0–3 或 4–7)。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Store4(
        Plan plan,
        Vector128<float> y,
        Vector128<float> cb,
        Vector128<float> cr,
        float* destination,
        int channelOffset)
    {
        var luma = (y * plan.LumaScaleVector) + plan.LumaOffsetVector;
        var blue = (cb * plan.ChromaScaleVector) + plan.ChromaOffsetVector;
        var red = (cr * plan.ChromaScaleVector) + plan.ChromaOffsetVector;
        Vector128.StoreUnsafe(luma + (red * plan.RedFromCr), ref *(float*)(destination + channelOffset));
        Vector128.StoreUnsafe(
            luma - (blue * plan.GreenFromCb) - (red * plan.GreenFromCr),
            ref *(float*)(destination + 8 + channelOffset));
        Vector128.StoreUnsafe(luma + (blue * plan.BlueFromCb), ref *(float*)(destination + 16 + channelOffset));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Color(Plan plan, float y, float cb, float cr, out float r, out float g, out float b)
    {
        var luma = (y * plan.LumaScale) + plan.LumaOffset;
        var blue = (cb * plan.ChromaScale) + plan.ChromaOffset;
        var red = (cr * plan.ChromaScale) + plan.ChromaOffset;
        r = luma + (red * plan.RedFromCrScalar);
        g = luma - (blue * plan.GreenFromCbScalar) - (red * plan.GreenFromCrScalar);
        b = luma + (blue * plan.BlueFromCbScalar);
    }

}
