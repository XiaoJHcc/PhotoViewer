using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading.Tasks;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class YuvImageConverter
{
    // ---------------------------------------------------------------
    // 重采样(目标尺寸 < 画布)
    // ---------------------------------------------------------------

    private static unsafe void RunResample(Plan plan, byte* destination, ParallelOptions options)
    {
        var horizontal = ResampleTaps.Build(plan.CanvasWidth, plan.TargetWidth);
        var vertical = ResampleTaps.Build(plan.CanvasHeight, plan.TargetHeight);

        var sourceRowFloats = (3L * plan.CanvasWidth) + RowPaddingFloats;
        var horizontalRowFloats = (3L * plan.TargetWidth) + RowPaddingFloats;
        var outputRowFloats = (3L * plan.TargetWidth) + RowPaddingFloats;

        var rowBytes = horizontalRowFloats * sizeof(float);
        var cacheRows = Math.Max(8L, ScratchBudgetPerWorker / rowBytes);
        var usable = Math.Max(1.0, cacheRows - vertical.MaxTaps - 2);
        var ratio = plan.CanvasHeight / (double)plan.TargetHeight;
        // 每个输出行要跨 ratio 个源行,带宽按"源行"预算反推,再按抽头表实测最大跨距。
        var bandRows = (int)Math.Clamp((usable / ratio) - 2.0, 1.0, 256.0);
        var bandCount = (plan.TargetHeight + bandRows - 1) / bandRows;
        var maxSpan = 1;
        for (var band = 0; band < bandCount; band++)
        {
            var startY = band * bandRows;
            var endY = Math.Min(plan.TargetHeight, startY + bandRows);
            if (startY >= endY) continue;
            var first = vertical.Starts[startY];
            var last = vertical.Starts[endY - 1] + vertical.Counts[endY - 1] - 1;
            if (last - first + 1 > maxSpan) maxSpan = last - first + 1;
        }

        Parallel.For(
            0,
            bandCount,
            options,
            () => ResampleWorker.Create(sourceRowFloats, horizontalRowFloats, maxSpan, outputRowFloats),
            (band, _, worker) =>
            {
                ProcessBand(
                    plan,
                    band,
                    bandRows,
                    horizontal,
                    vertical,
                    destination,
                    worker);
                return worker;
            },
            static worker => worker.Dispose());
    }

    private static unsafe void ProcessBand(
        Plan plan,
        int band,
        int bandRows,
        ResampleTaps horizontal,
        ResampleTaps vertical,
        byte* destination,
        ResampleWorker worker)
    {
        var startY = band * bandRows;
        var endY = Math.Min(plan.TargetHeight, startY + bandRows);
        if (startY >= endY) return;

        var firstSourceRow = vertical.Starts[startY];
        var lastSourceRow = vertical.Starts[endY - 1] + vertical.Counts[endY - 1] - 1;
        var horizontalStride = worker.HorizontalRowStride;

        for (var sourceY = firstSourceRow; sourceY <= lastSourceRow; sourceY++)
        {
            ConvertRowToGammaFloat(plan, sourceY, worker.SourceRow);
            ConvolveHorizontal(
                worker.SourceRow,
                worker.HorizontalRows + ((sourceY - firstSourceRow) * horizontalStride),
                plan.TargetWidth,
                horizontal);
        }

        var outputRow = worker.OutputRow;
        for (var outputY = startY; outputY < endY; outputY++)
        {
            var count = vertical.Counts[outputY];
            var weightBase = outputY * vertical.MaxTaps;
            var tapBase = vertical.Starts[outputY];
            var first = worker.HorizontalRows + ((tapBase - firstSourceRow) * horizontalStride);

            for (int x = 0, i = 0; x < plan.TargetWidth; x++, i += 3)
            {
                var accumulator = Vector128<float>.Zero;
                for (var t = 0; t < count; t++)
                {
                    var source = first + ((long)t * horizontalStride) + i;
                    accumulator += Vector128.LoadUnsafe(ref *(float*)source) * Vector128.Create(vertical.Weights[weightBase + t]);
                }
                Vector128.StoreUnsafe(accumulator, ref *(float*)(outputRow + i));
            }

            var row = destination + ((long)outputY * plan.DestinationStride);
            switch (plan.Format)
            {
                case OutputFormat.RgbaF16:
                    PackHalf(plan, outputRow, plan.TargetWidth, row);
                    break;
                case OutputFormat.Rgba8:
                    PackRgba(plan, outputRow, plan.TargetWidth, row);
                    break;
                default:
                    PackBgra(plan, outputRow, plan.TargetWidth, row);
                    break;
            }
        }
    }

    /// <summary>把画布源行转换成 gamma 编码 R'G'B'(3 float/像素,行优先),供重采样使用。</summary>
    private static unsafe void ConvertRowToGammaFloat(Plan plan, int y, float* destination)
    {
        var tileRowBase = plan.TileRowBase(y);
        var localY = plan.LocalY(y);
        var chromaWeight = plan.ChromaWeight(localY);
        var scratch = stackalloc float[24];
        var single = stackalloc float[3];
        for (var column = 0; column < plan.Columns; column++)
        {
            var slot = tileRowBase + column;
            var tileColumn = plan.TileIndex[slot];
            if (tileColumn < 0) continue;
            var tile = plan.Tiles[tileColumn];
            var startX = column * plan.TileWidth;
            var endX = Math.Min(plan.CanvasWidth, startX + plan.TileWidth);
            var rows = plan.ResolveRows(tile, localY);
            var output = destination + ((long)startX * 3);
            var localEnd = endX - startX;

            var localX = 0;
            for (; localX + 8 <= localEnd; localX += 8)
            {
                Load8(plan, rows, localX, chromaWeight, scratch);
                var store = output + ((long)localX * 3);
                for (var i = 0; i < 8; i++)
                {
                    store[(i * 3) + 0] = scratch[i];
                    store[(i * 3) + 1] = scratch[8 + i];
                    store[(i * 3) + 2] = scratch[16 + i];
                }
            }
            for (; localX < localEnd; localX++)
            {
                Load1(plan, rows, localX, chromaWeight, single);
                var store = output + ((long)localX * 3);
                store[0] = single[0];
                store[1] = single[1];
                store[2] = single[2];
            }
        }
    }

    private static unsafe void ConvolveHorizontal(
        float* source,
        float* destination,
        int targetWidth,
        ResampleTaps taps)
    {
        for (var x = 0; x < targetWidth; x++)
        {
            var count = taps.Counts[x];
            var weightBase = x * taps.MaxTaps;
            var pixelBase = taps.Starts[x];
            var accumulator = Vector128<float>.Zero;
            for (var t = 0; t < count; t++)
            {
                var pixel = source + ((long)(pixelBase + t) * 3);
                accumulator += Vector128.LoadUnsafe(ref *(float*)pixel) * Vector128.Create(taps.Weights[weightBase + t]);
            }
            Vector128.StoreUnsafe(accumulator, ref *(float*)(destination + ((long)x * 3)));
        }
    }

    private sealed class ResampleTaps
    {
        private ResampleTaps(int[] starts, int[] counts, float[] weights, int maxTaps)
        {
            Starts = starts;
            Counts = counts;
            Weights = weights;
            MaxTaps = maxTaps;
        }

        public int[] Starts { get; }

        public int[] Counts { get; }

        public float[] Weights { get; }

        public int MaxTaps { get; }

        /// <summary>
        /// 构造 Mitchell–Netravali(B=C=1/3)一维抽头。
        /// </summary>
        /// <remarks>
        /// 缩放倍数 &gt; 1 时核支撑按倍数展宽(抗锯齿),抽头中心取 <c>(i+0.5)*ratio-0.5</c>;
        /// 越界抽头按边缘复制折算(与 Skia 的 clamp 铺贴一致),权重最后归一化。
        /// </remarks>
        public static ResampleTaps Build(int sourceLength, int targetLength)
        {
            var ratio = sourceLength / (double)targetLength;
            var filterScale = Math.Max(1.0, ratio);
            var support = 2.0 * filterScale;

            var starts = new int[targetLength];
            var counts = new int[targetLength];
            var weightList = new List<float>(targetLength * 8);
            var maxTaps = 1;

            for (var i = 0; i < targetLength; i++)
            {
                var center = ((i + 0.5) * ratio) - 0.5;
                var left = (int)Math.Ceiling(center - support);
                var right = (int)Math.Floor(center + support);
                var weightStart = weightList.Count;
                var taps = 0;
                var start = -1;
                var total = 0.0;

                for (var j = left; j <= right; j++)
                {
                    var weight = Mitchell((j - center) / filterScale);
                    var index = j < 0 ? 0 : (j >= sourceLength ? sourceLength - 1 : j);
                    if (taps == 0)
                    {
                        start = index;
                        weightList.Add(0f);
                        taps = 1;
                    }
                    else if (index == start + taps - 1)
                    {
                        // 边缘复制:同一目标像素的权重合并
                    }
                    else
                    {
                        weightList.Add(0f);
                        taps++;
                    }
                    weightList[weightStart + taps - 1] += (float)weight;
                    total += weight;
                }

                if (taps == 0 || start < 0 || total == 0.0)
                {
                    weightList.Add(1f);
                    start = Math.Clamp(i, 0, sourceLength - 1);
                    taps = 1;
                    total = 1.0;
                }
                else if (total != 1.0)
                {
                    var inverse = (float)(1.0 / total);
                    for (var t = 0; t < taps; t++) weightList[weightStart + t] *= inverse;
                }

                starts[i] = start;
                counts[i] = taps;
                if (taps > maxTaps) maxTaps = taps;
            }

            // 补齐到统一抽头数,便于按 i*maxTaps 索引。
            var weights = new float[targetLength * maxTaps];
            var cursor = 0;
            for (var i = 0; i < targetLength; i++)
            {
                var taps = counts[i];
                for (var t = 0; t < taps; t++) weights[(i * maxTaps) + t] = weightList[cursor + t];
                cursor += taps;
            }

            return new ResampleTaps(starts, counts, weights, maxTaps);
        }

        /// <summary>Mitchell–Netravali 核,B=C=1/3,支撑 2。</summary>
        private static double Mitchell(double x)
        {
            const double b = 1.0 / 3.0;
            const double c = 1.0 / 3.0;
            x = Math.Abs(x);
            if (x < 1.0)
            {
                var p = ((12.0 - (9.0 * b) - (6.0 * c)) * x) + (-18.0 + (12.0 * b) + (6.0 * c));
                return ((p * x * x) + (6.0 - (2.0 * b))) / 6.0;
            }
            if (x < 2.0)
            {
                var p = (-b - (6.0 * c)) * x;
                p = (p + ((6.0 * b) + (30.0 * c))) * x;
                p = (p + ((-12.0 * b) - (48.0 * c))) * x;
                return (p + ((8.0 * b) + (24.0 * c))) / 6.0;
            }
            return 0.0;
        }
    }

    private sealed class ResampleWorker : IDisposable
    {
        private unsafe ResampleWorker(
            float* buffer,
            long bytes,
            float* sourceRow,
            float* horizontalRows,
            float* outputRow,
            float* single,
            int horizontalRowStride)
        {
            Buffer = buffer;
            Bytes = bytes;
            SourceRow = sourceRow;
            HorizontalRows = horizontalRows;
            OutputRow = outputRow;
            Single = single;
            HorizontalRowStride = horizontalRowStride;
        }

        public unsafe float* SourceRow { get; }

        public unsafe float* HorizontalRows { get; }

        public unsafe float* OutputRow { get; }

        public unsafe float* Single { get; }

        public int HorizontalRowStride { get; }

        private unsafe float* Buffer { get; }

        private long Bytes { get; }

        public static unsafe ResampleWorker Create(
            long sourceRowFloats,
            long horizontalRowFloats,
            int maxSpan,
            long outputRowFloats)
        {
            var totalFloats = sourceRowFloats + (maxSpan * horizontalRowFloats) + outputRowFloats + 4;
            var bytes = totalFloats * sizeof(float);
            var buffer = (float*)NativeMemory.AlignedAlloc((nuint)bytes, 64);
            var cursor = buffer;
            var sourceRow = cursor;
            cursor += sourceRowFloats;
            var horizontalRows = cursor;
            cursor += maxSpan * horizontalRowFloats;
            var outputRow = cursor;
            cursor += outputRowFloats;
            var single = cursor;

            AddScratch(bytes);
            return new ResampleWorker(
                buffer,
                bytes,
                sourceRow,
                horizontalRows,
                outputRow,
                single,
                (int)horizontalRowFloats);
        }

        public unsafe void Dispose()
        {
            if (Buffer is null) return;
            AddScratch(-Bytes);
            NativeMemory.AlignedFree(Buffer);
        }
    }
}
