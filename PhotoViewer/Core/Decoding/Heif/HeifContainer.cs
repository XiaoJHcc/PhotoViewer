using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;

namespace PhotoViewer.Core.Decoding.Heif;

/// <summary>HEIF 图像项的类型。</summary>
public enum HeifItemKind
{
    /// <summary>单个 HEVC 图像项(<c>hvc1</c>)。</summary>
    CodedImage,

    /// <summary>派生网格项(<c>grid</c>),由多块 <c>hvc1</c> 瓦片拼成。</summary>
    Grid,
}

/// <summary>变换种类。</summary>
public enum HeifTransformKind
{
    /// <summary><c>irot</c>:显示前按 90° 的整数倍逆时针旋转。</summary>
    Rotation,

    /// <summary><c>imir</c>:显示前按指定轴镜像。</summary>
    Mirror,
}

/// <summary>
/// 一项显示变换,按 <c>iprp/ipma</c> 关联顺序依次作用(先出现先作用)。
/// </summary>
public readonly struct HeifTransform
{
    /// <summary>构造一项变换。</summary>
    /// <param name="kind">变换种类。</param>
    /// <param name="value">旋转为 90° 逆时针的整数倍(0–3);镜像为 0=垂直轴(左右翻转)、1=水平轴(上下翻转)。</param>
    public HeifTransform(HeifTransformKind kind, int value)
    {
        Kind = kind;
        Value = value;
    }

    /// <summary>变换种类。</summary>
    public HeifTransformKind Kind { get; }

    /// <summary>旋转角度单位数或镜像轴。</summary>
    public int Value { get; }

    /// <inheritdoc/>
    public override string ToString()
        => Kind == HeifTransformKind.Rotation
            ? "irot " + (Value * 90).ToString(CultureInfo.InvariantCulture) + "°CCW"
            : "imir axis=" + Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// <c>colr</c> 色彩描述:<c>nclx</c> 三元组(可选)与 ICC 配置文件(可选)。
/// </summary>
public sealed class HeifColorInfo
{
    /// <summary>是否存在 <c>nclx</c> 描述。</summary>
    public bool HasNclx { get; init; }

    /// <summary>nclx 原色代码(ISO/IEC 23001-8);1=BT.709,2=未指定,12=Display P3,9=BT.2020。</summary>
    public ushort Primaries { get; init; }

    /// <summary>nclx 传输特性代码;1/6/14/15 为 BT.709 曲线族,2/13 为 sRGB,8 为线性,16=PQ,18=HLG。</summary>
    public ushort Transfer { get; init; }

    /// <summary>nclx 矩阵系数代码;1=BT.709,5/6=BT.601,9=BT.2020 非恒定亮度。</summary>
    public ushort Matrix { get; init; }

    /// <summary>nclx 全范围标志。</summary>
    public bool FullRange { get; init; }

    /// <summary>ICC 配置文件字节(<c>prof</c>/<c>rICC</c>);无则 null。</summary>
    public byte[]? IccProfile { get; init; }

    /// <summary>是否携带可用的 ICC 配置文件(HEIF 规定 ICC 优先于 <c>nclx</c> 三元组)。</summary>
    public bool HasIccProfile => IccProfile is { Length: > 0 };

    /// <summary>无任何色彩信息时的空描述。</summary>
    public static HeifColorInfo Empty { get; } = new();

    /// <summary>
    /// 合并两处色彩描述:<paramref name="primary"/> 的字段优先,缺失项由 <paramref name="fallback"/> 补齐。
    /// </summary>
    /// <remarks>
    /// <c>colr</c> 是普通属性盒,一个项可以同时带 <c>nclx</c> 与 <c>rICC</c>/<c>prof</c> 两个盒子
    /// (libheif 的"写两个色彩描述"就是这种布局),只取第一个会丢掉另一半。网格项的 <c>colr</c>
    /// 与瓦片/缩略图项自己的 <c>colr</c> 同样需要合并,而不是二选一。
    /// </remarks>
    /// <param name="primary">优先来源;null 表示没有。</param>
    /// <param name="fallback">补齐来源;null 表示没有。</param>
    /// <returns>合并结果;两者都没有时为 <see cref="Empty"/>。</returns>
    public static HeifColorInfo Merge(HeifColorInfo? primary, HeifColorInfo? fallback)
    {
        if (primary is null || primary == Empty) return fallback ?? Empty;
        if (fallback is null || fallback == Empty) return primary;

        var nclx = primary.HasNclx ? primary : fallback.HasNclx ? fallback : null;
        var icc = primary.HasIccProfile ? primary.IccProfile : fallback.HasIccProfile ? fallback.IccProfile : null;
        if (nclx is null && icc is null) return Empty;
        return new HeifColorInfo
        {
            HasNclx = nclx is not null,
            Primaries = nclx?.Primaries ?? 0,
            Transfer = nclx?.Transfer ?? 0,
            Matrix = nclx?.Matrix ?? 0,
            FullRange = nclx?.FullRange ?? false,
            IccProfile = icc,
        };
    }

    /// <summary>供诊断输出:`nclx` 三元组 + ICC 字节数的紧凑描述。</summary>
    public override string ToString()
        => (HasNclx
                ? "nclx=(" + Primaries.ToString(CultureInfo.InvariantCulture) + "," + Transfer.ToString(CultureInfo.InvariantCulture)
                  + "," + Matrix.ToString(CultureInfo.InvariantCulture) + (FullRange ? ",full" : ",limited") + ")"
                : "nclx=none")
            + (HasIccProfile ? " icc=" + IccProfile!.Length.ToString(CultureInfo.InvariantCulture) + "B" : " icc=none");
}

/// <summary><c>pixi</c> 各通道位深。</summary>
public sealed class HeifPixelInfo
{
    /// <summary>各通道位深(按通道顺序)。</summary>
    public IReadOnlyList<int> BitsPerChannel { get; init; } = Array.Empty<int>();

    /// <summary>亮度位深;无 <c>pixi</c> 时回落到 <c>hvcC</c>。</summary>
    public int LumaBits { get; init; }

    /// <summary>色度位深;无 <c>pixi</c> 时回落到 <c>hvcC</c>。</summary>
    public int ChromaBits { get; init; }

    /// <summary>无像素信息时的空描述。</summary>
    public static HeifPixelInfo Empty { get; } = new() { LumaBits = 8, ChromaBits = 8 };
}

/// <summary>
/// 一块编码瓦片:在网格中的位置、编码尺寸与可直接送进解码器的 Annex-B 码流。
/// </summary>
public sealed class HeifTile
{
    /// <summary>构造瓦片描述。</summary>
    public HeifTile(int column, int row, int width, int height, byte[] annexB)
    {
        Column = column;
        Row = row;
        Width = width;
        Height = height;
        AnnexB = annexB;
    }

    /// <summary>列序号(从 0 起,行优先)。</summary>
    public int Column { get; }

    /// <summary>行序号(从 0 起)。</summary>
    public int Row { get; }

    /// <summary>瓦片左边界在输出画布中的 x(像素,= <see cref="Column"/> × <see cref="Width"/>)。</summary>
    public int PixelX => Column * Width;

    /// <summary>瓦片上边界在输出画布中的 y(像素,= <see cref="Row"/> × <see cref="Height"/>)。</summary>
    public int PixelY => Row * Height;

    /// <summary>瓦片编码宽(<c>ispe</c>),解码平面的有效宽度取此值。</summary>
    public int Width { get; }

    /// <summary>瓦片编码高(<c>ispe</c>)。</summary>
    public int Height { get; }

    /// <summary>
    /// Annex-B 码流:该瓦片 <c>hvcC</c> 的 VPS/SPS/PPS/SEI 依次带
    /// <c>00 00 00 01</c> 起始码,随后是项数据中按 <c>lengthSizeMinusOne</c>
    /// 长度前缀的 NAL(前缀同样改写为起始码)。
    /// </summary>
    public byte[] AnnexB { get; }
}

/// <summary>
/// 一项可独立解码的 HEVC 图像(单瓦片主图或缩略图)。
/// </summary>
public sealed class HeifCodedImage
{
    /// <summary>构造编码图像描述。</summary>
    public HeifCodedImage(int itemId, int width, int height, byte[] annexB)
    {
        ItemId = itemId;
        Width = width;
        Height = height;
        AnnexB = annexB;
    }

    /// <summary>HEIF 项 id。</summary>
    public int ItemId { get; }

    /// <summary>显示宽(应用变换之前)。</summary>
    public int Width { get; }

    /// <summary>显示高(应用变换之前)。</summary>
    public int Height { get; }

    /// <summary>Annex-B 码流,格式与 <see cref="HeifTile.AnnexB"/> 相同。</summary>
    public byte[] AnnexB { get; }

    /// <summary>该项自身的显示变换(按 ipma 顺序)。</summary>
    public IReadOnlyList<HeifTransform> Transforms { get; init; } = Array.Empty<HeifTransform>();

    /// <summary>该项的变换折算出的 EXIF 方向(1–8)。</summary>
    public int ExifOrientation { get; init; } = 1;

    /// <summary>该项生效的色彩描述。</summary>
    public HeifColorInfo Color { get; init; } = HeifColorInfo.Empty;

    /// <summary>该项生效的像素位深。</summary>
    public HeifPixelInfo PixelInfo { get; init; } = HeifPixelInfo.Empty;

    /// <summary>该项 <c>hvcC</c> 声明的色度采样格式(0=单色,1=4:2:0,2=4:2:2,3=4:4:4)。</summary>
    public int ChromaFormat { get; init; } = 1;

    /// <summary>短边(便于挑选缩略图)。</summary>
    public int ShortSide => Math.Min(Width, Height);
}

/// <summary>
/// HEIF 容器解析器:把 Sony/通用 HEIF 文件的元数据解成可直接喂给 HEVC 解码器的瓦片码流,
/// 以及显示所需的几何、变换与色彩信息。纯托管实现,不依赖原生库。
/// </summary>
/// <remarks>
/// 只覆盖本产品需要的子集:<c>ftyp</c>、<c>meta</c>(<c>hdlr</c>/<c>pitm</c>/<c>iinf</c>/<c>iloc</c>/
/// <c>idat</c>/<c>iref</c>/<c>iprp</c>),属性 <c>hvcC</c>/<c>ispe</c>/<c>colr</c>/<c>irot</c>/<c>imir</c>/
/// <c>clap</c>/<c>pixi</c>,主图类型 <c>hvc1</c> 与 <c>grid</c>。其余主图类型
/// (<c>av01</c>/<c>iovl</c>/<c>iden</c>/<c>unci</c> 等)、真正裁剪的 <c>clap</c>、尺寸不一的网格
/// 一律返回 null 并给出原因,由调用方回落 libheif。
/// </remarks>
public sealed partial class HeifContainer
{
    private const int MaxTilesPerGrid = 64;
    private const int MaxAnnexBBytes = 256 << 20;
    private const int MaxTotalAnnexBBytes = 256 * 1024 * 1024;
    internal const int MaxImageDimension = 32768;
    internal const long MaxImagePixels = 200_000_000L;

    private static readonly ILogger Log = AppLog.For(typeof(HeifContainer));

    private readonly HeifColorInfo _color = HeifColorInfo.Empty;
    private readonly HeifPixelInfo _pixelInfo = HeifPixelInfo.Empty;

    private HeifContainer()
    {
    }

    /// <summary>输出画布宽(应用变换之前的像素宽)。</summary>
    public int Width { get; private init; }

    /// <summary>输出画布高(应用变换之前的像素高)。</summary>
    public int Height { get; private init; }

    /// <summary>网格列数(单瓦片主图为 1)。</summary>
    public int Columns { get; private init; }

    /// <summary>网格行数(单瓦片主图为 1)。</summary>
    public int Rows { get; private init; }

    /// <summary>单块瓦片的编码宽(<c>ispe</c>);单瓦片主图等于 <see cref="Width"/>。</summary>
    public int TileWidth { get; private init; }

    /// <summary>单块瓦片的编码高(<c>ispe</c>);单瓦片主图等于 <see cref="Height"/>。</summary>
    public int TileHeight { get; private init; }

    /// <summary>主图种类。</summary>
    public HeifItemKind Kind { get; private init; }

    /// <summary>按行优先 <c>dimg</c> 引用顺序排列的编码瓦片。</summary>
    public IReadOnlyList<HeifTile> Tiles { get; private init; } = Array.Empty<HeifTile>();

    /// <summary>主图的显示变换(按 ipma 顺序,先出现先作用)。</summary>
    public IReadOnlyList<HeifTransform> Transforms { get; private init; } = Array.Empty<HeifTransform>();

    /// <summary>
    /// 主图变换折算出的 EXIF 方向(1–8):6 = 显示前需顺时针转 90°,8 = 逆时针转 90°,
    /// 与 <c>irot</c> 角度(逆时针)及 <c>imir</c> 轴按 ipma 顺序复合得到。
    /// </summary>
    public int ExifOrientation { get; private init; } = 1;

    /// <summary>主图生效的色彩描述(网格项自身的 <c>colr</c> 优先,否则取首块瓦片)。</summary>
    public HeifColorInfo Color
    {
        get => _color;
        private init => _color = value;
    }

    /// <summary>主图生效的像素位深(优先 <c>pixi</c>,回落到 <c>hvcC</c>)。</summary>
    public HeifPixelInfo PixelInfo
    {
        get => _pixelInfo;
        private init => _pixelInfo = value;
    }

    /// <summary>主图 <c>hvcC</c> 声明的色度采样格式(0=单色,1=4:2:0,2=4:2:2,3=4:4:4)。</summary>
    public int ChromaFormat { get; private init; } = 1;

    /// <summary>主图项 id。</summary>
    public int PrimaryItemId { get; private init; }

    /// <summary>
    /// 文件中是否存在指向主图的 <c>auxl</c> 辅助图像(通常为 alpha 平面)。
    /// 解析器忽略辅助图像,不参与解码。
    /// </summary>
    public bool HasAuxiliaryImages { get; private init; }

    /// <summary>
    /// 通过 <c>thmb</c> 引用主图的缩略图项(<c>hvc1</c>),按短边升序。
    /// </summary>
    public IReadOnlyList<HeifCodedImage> Thumbnails { get; private init; } = Array.Empty<HeifCodedImage>();

    /// <summary>
    /// 挑选短边不小于 <paramref name="minShortSide"/> 的缩略图中最接近的一项;
    /// 若无满足项则退回最大缩略图;没有缩略图时返回 null。
    /// </summary>
    /// <param name="minShortSide">所需短边下限。</param>
    public HeifCodedImage? FindThumbnail(int minShortSide)
    {
        HeifCodedImage? best = null;
        HeifCodedImage? largest = null;
        for (var i = 0; i < Thumbnails.Count; i++)
        {
            var item = Thumbnails[i];
            if (largest is null || item.ShortSide > largest.ShortSide) largest = item;
            if (item.ShortSide >= minShortSide && (best is null || item.ShortSide < best.ShortSide)) best = item;
        }
        return best ?? largest;
    }

    /// <summary>
    /// 解析整个 HEIF 文件的字节。
    /// </summary>
    /// <param name="file">完整文件字节。</param>
    /// <param name="unsupportedReason">解析失败或不受支持时的原因;成功时为 null。</param>
    /// <returns>解析结果;不支持或数据损坏时返回 null。</returns>
    public static HeifContainer? TryParse(ReadOnlySpan<byte> file, out string? unsupportedReason)
    {
        unsupportedReason = null;
        if (file.Length < 16)
        {
            unsupportedReason = "文件长度不足,不是 ISOBMFF 容器";
            return null;
        }

        try
        {
            var result = Parse(file, out var reason);
            if (result is null)
            {
                unsupportedReason = reason ?? "不支持的 HEIF 结构";
                return null;
            }
            return result;
        }
        catch (HeifParseException ex)
        {
            unsupportedReason = "容器结构损坏:" + ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException or IndexOutOfRangeException)
        {
            unsupportedReason = "容器结构损坏:" + ex.Message;
            Log.LogDebug(ex, "[HeifContainer] 解析失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 把 ipma 顺序的变换复合折算成 EXIF 方向 1–8。
    /// </summary>
    /// <remarks>
    /// 复合元表示为 (k, m),对应显示映射 <c>Flip^m ∘ Rot^k</c>(先逆时针转 k×90°,再按需左右翻转)。
    /// 后加入的变换 A 作用在当前结果上,由 <c>Rot^k ∘ Flip = Flip ∘ Rot^(−k)</c> 得
    /// <c>k' = k ± kA</c>(当前已含左右翻转取减号)、<c>m' = m ⊕ mA</c>;
    /// 其中 <c>irot a = (a,0)</c>、<c>imir 0 = (0,1)</c>、<c>imir 1 = (2,1)</c>。
    /// </remarks>
    internal static int ToExifOrientation(IReadOnlyList<HeifTransform> transforms)
    {
        var k = 0;
        var m = 0;
        for (var i = 0; i < transforms.Count; i++)
        {
            var t = transforms[i];
            if (t.Kind == HeifTransformKind.Rotation)
            {
                k = m == 0 ? (k + t.Value) & 3 : (k - t.Value) & 3;
            }
            else
            {
                // 左右翻转是生成元 FlipLR;上下翻转 = FlipLR∘Rot180,故 k2 取 2。
                var mirrorRotation = t.Value == 0 ? 0 : 2;
                k = m == 0 ? (k + mirrorRotation) & 3 : (k - mirrorRotation) & 3;
                m ^= 1;
            }
        }

        return (k, m) switch
        {
            (0, 0) => 1,
            (0, 1) => 2,
            (1, 0) => 8,
            (1, 1) => 7,
            (2, 0) => 3,
            (2, 1) => 4,
            (3, 0) => 6,
            _ => 5,
        };
    }

    private static List<HeifTransform> BuildTransforms(List<ItemProperty> props)
    {
        var list = new List<HeifTransform>(2);
        for (var i = 0; i < props.Count; i++)
        {
            var prop = props[i];
            if (prop.Type == BoxTypes.Irot) list.Add(new HeifTransform(HeifTransformKind.Rotation, prop.Rotation));
            else if (prop.Type == BoxTypes.Imir) list.Add(new HeifTransform(HeifTransformKind.Mirror, prop.MirrorAxis));
        }
        return list;
    }

    private static List<ItemProperty> CollectProperties(
        Dictionary<int, List<int>> associations,
        int itemId,
        List<ItemProperty> properties)
    {
        var result = new List<ItemProperty>(4);
        if (!associations.TryGetValue(itemId, out var indices)) return result;
        for (var i = 0; i < indices.Count; i++)
        {
            var index = indices[i];
            if (index > 0 && index <= properties.Count) result.Add(properties[index - 1]);
        }
        return result;
    }

    private static ItemProperty? FindProperty(List<ItemProperty> props, uint type)
    {
        for (var i = 0; i < props.Count; i++)
        {
            if (props[i].Type == type) return props[i];
        }
        return null;
    }

    /// <summary>
    /// 汇总一个项上全部 <c>colr</c> 盒子:<c>nclx</c> 与 ICC 各取首个有效项后合并。
    /// </summary>
    /// <remarks>
    /// 属性表里可以有多个 <c>colr</c>(典型是 <c>nclx</c> + <c>rICC</c> 各一个),
    /// 只取第一个会把另一半丢掉:丢 <c>nclx</c> 就丢了矩阵与范围,丢 ICC 就把广色域当 sRGB 解释。
    /// </remarks>
    private static HeifColorInfo CollectColor(List<ItemProperty> props)
    {
        var merged = HeifColorInfo.Empty;
        for (var i = 0; i < props.Count; i++)
        {
            if (props[i].Type != BoxTypes.Colr || props[i].Color is not { } color) continue;
            merged = HeifColorInfo.Merge(merged, color);
        }
        return merged;
    }

    private static List<int> FindReferenceTargets(Dictionary<uint, List<ItemReference>> references, uint type, int fromItemId)
    {
        var result = new List<int>(8);
        if (!references.TryGetValue(type, out var list)) return result;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].FromItemId == fromItemId)
            {
                for (var j = 0; j < list[i].Targets.Length; j++) result.Add(list[i].Targets[j]);
            }
        }
        return result;
    }
}
