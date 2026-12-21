using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class YuvImageConverter
{
    // ---------------------------------------------------------------
    // 转换计划
    // ---------------------------------------------------------------

    /// <summary>一行瓦片的三个平面入口(已按局部坐标定位)。</summary>
    private unsafe readonly ref struct TileRows
    {
        public TileRows(byte* y, byte* cb0, byte* cb1, byte* cr0, byte* cr1)
        {
            Y = y;
            Cb0 = cb0;
            Cb1 = cb1;
            Cr0 = cr0;
            Cr1 = cr1;
        }

        public readonly byte* Y;

        public readonly byte* Cb0;

        public readonly byte* Cb1;

        public readonly byte* Cr0;

        public readonly byte* Cr1;
    }

    private sealed class Plan
    {
        public Plan(
            YuvImage source,
            int targetWidth,
            int targetHeight,
            int destinationStride,
            OutputFormat format,
            ImageColorSpace rgba8ColorSpace,
            bool codeValues)
        {
            Tiles = new YuvTile[source.Tiles.Count];
            for (var i = 0; i < Tiles.Length; i++) Tiles[i] = source.Tiles[i];
            CanvasWidth = source.CanvasWidth;
            CanvasHeight = source.CanvasHeight;
            TargetWidth = targetWidth;
            TargetHeight = targetHeight;
            DestinationStride = destinationStride;
            Format = format;
            Chroma = source.Chroma;
            WideSamples = source.BitDepth > 8;
            ChromaPixelStride = source.Tiles[0].ChromaPixelStride == 2 ? 2 : 1;
            SampleShift = source.Tiles[0].SampleShift;
            IsPassthrough = targetWidth == CanvasWidth && targetHeight == CanvasHeight;
            CodeValues = codeValues;

            // 编码值出口不做任何色彩换算:原色矩阵与传递曲线都不参与。
            var curve = codeValues ? TransferCurve.Linear : CurveOf(source.TransferCode) ?? TransferCurve.Srgb;
            Curve = curve;
            LinearLut = curve switch
            {
                TransferCurve.Srgb => s_linearizeSrgbLut,
                TransferCurve.Bt709 => s_linearizeBt709Lut,
                TransferCurve.Gamma22 => s_linearizeGamma22Lut,
                TransferCurve.Gamma28 => s_linearizeGamma28Lut,
                _ => null,
            };

            var primaries = codeValues ? 1 : source.PrimariesCode;
            var (toSrgb, toP3) = Matrices(primaries);
            ToSrgb = toSrgb;
            ToP3 = toP3;

            // 8 位出口:能直接量化码值时走原快路径,否则线性化 → 原色矩阵 → sRGB 编码。
            LinearToSrgbRequired = !codeValues && (curve != TransferCurve.Srgb || ToSrgb is not null);
            Rgba8ToP3 = !codeValues && format == OutputFormat.Rgba8 && rgba8ColorSpace == ImageColorSpace.DisplayP3;

            TileWidth = Tiles[0].Width;
            TileHeight = Tiles[0].Height;
            Columns = (CanvasWidth + TileWidth - 1) / TileWidth;
            Rows = (CanvasHeight + TileHeight - 1) / TileHeight;

            // 按画布位置建索引:瓦片左上角决定格位,缺失格位用 -1 标记(校验在 DescribeUnsupported)。
            TileIndex = new int[Columns * Rows];
            Array.Fill(TileIndex, -1);
            for (var i = 0; i < Tiles.Length; i++)
            {
                var column = Tiles[i].Column / TileWidth;
                var row = Tiles[i].Row / TileHeight;
                if (column < 0 || column >= Columns || row < 0 || row >= Rows) continue;
                var slot = (row * Columns) + column;
                if (TileIndex[slot] < 0) TileIndex[slot] = i;
            }

            var depth = source.BitDepth;
            var scale = (float)(1 << (depth - 8));
            var maximum = (float)((1 << depth) - 1);
            if (source.FullRange)
            {
                LumaScale = 1f / maximum;
                LumaOffset = 0f;
                ChromaScale = 1f / maximum;
                ChromaOffset = -(1 << (depth - 1)) / maximum;
            }
            else
            {
                LumaScale = 1f / (219f * scale);
                LumaOffset = -16f / 219f;
                ChromaScale = 1f / (224f * scale);
                ChromaOffset = -128f / 224f;
            }

            ChromaMid = 128f * scale;

            var (kr, kb) = source.MatrixCode switch
            {
                1 => (0.2126f, 0.0722f),
                9 => (0.2627f, 0.0593f),
                _ => (0.299f, 0.114f),
            };
            var kg = 1f - kr - kb;
            RedFromCrScalar = 2f * (1f - kr);
            BlueFromCbScalar = 2f * (1f - kb);
            GreenFromCbScalar = 2f * kb * (1f - kb) / kg;
            GreenFromCrScalar = 2f * kr * (1f - kr) / kg;

            LumaScaleVector = Vector128.Create(LumaScale);
            LumaOffsetVector = Vector128.Create(LumaOffset);
            ChromaScaleVector = Vector128.Create(ChromaScale);
            ChromaOffsetVector = Vector128.Create(ChromaOffset);
            ChromaMidVector = Vector128.Create(ChromaMid);
            RedFromCr = Vector128.Create(RedFromCrScalar);
            BlueFromCb = Vector128.Create(BlueFromCbScalar);
            GreenFromCb = Vector128.Create(GreenFromCbScalar);
            GreenFromCr = Vector128.Create(GreenFromCrScalar);

        }

        public YuvTile[] Tiles { get; }

        public int CanvasWidth { get; }

        public int CanvasHeight { get; }

        public int TargetWidth { get; }

        public int TargetHeight { get; }

        public int DestinationStride { get; }

        public OutputFormat Format { get; }

        /// <summary>是否走 ICC 编码值出口(不线性化、不做原色转换)。</summary>
        public bool CodeValues { get; }

        /// <summary>8 位 RGBA 目标是否为 Display P3(否则按 sRGB 输出)。</summary>
        public bool Rgba8ToP3 { get; }

        /// <summary>8 位出口是否必须经"线性化 → 原色矩阵 → sRGB 编码"才能写出正确码值。</summary>
        public bool LinearToSrgbRequired { get; }

        /// <summary>源的传递曲线族。</summary>
        public TransferCurve Curve { get; }

        /// <summary>编码值 → 线性光的查表;线性传递特性时为 null(码值即线性值)。</summary>
        public float[]? LinearLut { get; }

        public bool IsPassthrough { get; }

        public HeifChromaSampling Chroma { get; }

        public bool WideSamples { get; }

        /// <summary>色度样本行内步长(1 = 平面,2 = 半平面交错);校验后只会是这两种。</summary>
        public int ChromaPixelStride { get; }

        /// <summary>样本读取后的逻辑右移位数(0 = 低位对齐)。</summary>
        public int SampleShift { get; }

        public int Columns { get; }

        public int Rows { get; }

        /// <summary>画布格位 → 瓦片下标;缺瓦片的格位为 -1。</summary>
        public int[] TileIndex { get; }

        public int TileWidth { get; }

        public int TileHeight { get; }

        /// <summary>线性源原色 → 线性 sRGB 的矩阵;null 表示源原色已是 sRGB。</summary>
        public float[]? ToSrgb { get; }

        /// <summary>线性源原色 → 线性 Display P3 的矩阵;null 表示源原色已是 Display P3。</summary>
        public float[]? ToP3 { get; }

        public float ChromaMid { get; }

        public float LumaScale { get; }

        public float LumaOffset { get; }

        public float ChromaScale { get; }

        public float ChromaOffset { get; }

        public float RedFromCrScalar { get; }

        public float BlueFromCbScalar { get; }

        public float GreenFromCbScalar { get; }

        public float GreenFromCrScalar { get; }

        public Vector128<float> LumaScaleVector { get; }

        public Vector128<float> LumaOffsetVector { get; }

        public Vector128<float> ChromaScaleVector { get; }

        public Vector128<float> ChromaOffsetVector { get; }

        public Vector128<float> ChromaMidVector { get; }

        public Vector128<float> RedFromCr { get; }

        public Vector128<float> BlueFromCb { get; }

        public Vector128<float> GreenFromCb { get; }

        public Vector128<float> GreenFromCr { get; }

        /// <summary>编码值 → 线性光(按 <see cref="Curve"/>;线性传递特性原样返回,超出 [0,1] 夹紧)。</summary>
        /// <param name="value">源编码值。</param>
        /// <returns>线性光值。</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Linearize(float value)
        {
            if (!(value > 0f)) return 0f;
            if (value >= 1f) return 1f;
            var table = LinearLut;
            if (table is null) return value;
            // 表项 i 对应 i / LutSize(见 BuildLinearizeLut),位置按同一比例换算。
            var position = value * LutSize;
            var index = (int)position;
            if (index >= LutSize) index = LutSize - 1;
            var low = table[index];
            return low + ((table[index + 1] - low) * (position - index));
        }

        /// <summary>按 nclx 原色代码取"源 → 线性 sRGB"与"源 → 线性 Display P3"的矩阵(null 表示已是该原色)。</summary>
        /// <param name="primariesCode">nclx 原色代码(1/2 = BT.709、9 = BT.2020、12 = Display P3)。</param>
        /// <returns>两个行优先的 3×3 矩阵。</returns>
        private static (float[]? ToSrgb, float[]? ToP3) Matrices(int primariesCode) => primariesCode switch
        {
            // BT.709 与 sRGB 原色相同;2 = 未指定按 BT.709 处理。
            9 => (s_bt2020ToSrgbMatrix, s_bt2020ToP3Matrix),
            12 => (s_p3ToSrgbMatrix, null),
            _ => (null, s_srgbToP3Matrix),
        };

        public int TileRowBase(int y) => Math.Min(Rows - 1, y / TileHeight) * Columns;

        public int LocalY(int y) => y - (Math.Min(Rows - 1, y / TileHeight) * TileHeight);

        /// <summary>4:2:0 下该亮度行到下一个色度行的插值权重;其余格式为 0(不需插值)。</summary>
        public float ChromaWeight(int localY)
        {
            if (Chroma != HeifChromaSampling.Yuv420) return 0f;
            var position = (localY - 0.5f) * 0.5f;
            if (position < 0f) return 0f;
            var fraction = position - MathF.Floor(position);
            return fraction;
        }

        public unsafe TileRows ResolveRows(YuvTile tile, int localY)
        {
            var chromaRow0 = localY;
            var chromaRow1 = localY;
            if (Chroma == HeifChromaSampling.Yuv420)
            {
                // 4:2:0 的色度行数按本瓦片高度取,超界在瓦片内夹紧(瓦片缝合处允许如此)。
                var tileChromaRows = (tile.Height + 1) / 2;
                var position = (localY - 0.5f) * 0.5f;
                var row = (int)MathF.Floor(position);
                if (row < 0) row = 0;
                if (row >= tileChromaRows) row = tileChromaRows - 1;
                chromaRow0 = row;
                chromaRow1 = row + 1 >= tileChromaRows ? tileChromaRows - 1 : row + 1;
            }

            var y = (byte*)tile.Y + ((long)localY * tile.StrideY);
            var cb0 = (byte*)tile.Cb + ((long)chromaRow0 * tile.StrideCb);
            var cb1 = (byte*)tile.Cb + ((long)chromaRow1 * tile.StrideCb);
            var cr0 = (byte*)tile.Cr + ((long)chromaRow0 * tile.StrideCr);
            var cr1 = (byte*)tile.Cr + ((long)chromaRow1 * tile.StrideCr);
            return new TileRows(y, cb0, cb1, cr0, cr1);
        }
    }
}
