using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PhotoViewer.Core.Decoding.Heif;

public sealed partial class HeifContainer
{
    // ------------------------------------------------------------------
    // 具体盒解析
    // ------------------------------------------------------------------

    private static int ParsePitm(ReadOnlySpan<byte> file, Box box)
    {
        var reader = new Reader(file, box.PayloadOffset, box.PayloadLength);
        var version = reader.U8();
        reader.Skip(3);
        return version == 0 ? reader.U16() : (int)reader.U32();
    }

    private static void ParseIinf(ReadOnlySpan<byte> file, Box box, Dictionary<int, uint> itemTypes)
    {
        if (box.PayloadLength < 4) throw new HeifParseException("iinf 长度不足");
        var version = file[box.PayloadOffset];
        var payloadEnd = box.PayloadOffset + box.PayloadLength;
        var start = box.PayloadOffset + 4;
        if (version == 0) start += 2;
        else start += 4;
        if (start > payloadEnd) throw new HeifParseException("iinf 长度不足");

        var entries = ReadBoxes(file, start, payloadEnd);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Type != BoxTypes.Infe) continue;
            var reader = new Reader(file, entry.PayloadOffset, entry.PayloadLength);
            var infeVersion = reader.U8();
            reader.Skip(3);
            var itemId = infeVersion >= 3 ? (int)reader.U32() : reader.U16();
            reader.Skip(2); // item_protection_index
            if (reader.Remaining < 4) continue;
            itemTypes[itemId] = reader.U32();
        }
    }

    private static void ParseIloc(ReadOnlySpan<byte> file, Box box, Dictionary<int, ItemLocation> locations)
    {
        var reader = new Reader(file, box.PayloadOffset, box.PayloadLength);
        var version = reader.U8();
        reader.Skip(3);
        var sizes = reader.U16();
        var offsetSize = (sizes >> 12) & 0xF;
        var lengthSize = (sizes >> 8) & 0xF;
        var baseOffsetSize = (sizes >> 4) & 0xF;
        var indexSize = (version == 1 || version == 2) ? sizes & 0xF : 0;
        if (offsetSize > 8 || lengthSize > 8 || baseOffsetSize > 8 || indexSize > 8)
        {
            throw new HeifParseException("iloc 字段宽度非法");
        }
        var itemCountValue = version < 2 ? (uint)reader.U16() : reader.U32();
        if (itemCountValue > int.MaxValue) throw new HeifParseException("iloc 条目数非法");
        var itemCount = (int)itemCountValue;

        for (var i = 0; i < itemCount; i++)
        {
            var itemId = version < 2 ? reader.U16() : (int)reader.U32();
            var constructionMethod = 0;
            if (version == 1 || version == 2) constructionMethod = reader.U16() & 0xF;
            reader.Skip(2); // data_reference_index
            var baseOffset = reader.USize(baseOffsetSize);
            var extentCount = reader.U16();
            var extents = new Extent[extentCount];
            for (var j = 0; j < extentCount; j++)
            {
                if (indexSize > 0) reader.Skip(indexSize);
                var offset = reader.USize(offsetSize);
                var length = reader.USize(lengthSize);
                extents[j] = new Extent(offset, length);
            }
            locations[itemId] = new ItemLocation(itemId, constructionMethod, baseOffset, extents);
        }
    }

    private static void ParseIref(ReadOnlySpan<byte> file, Box box, Dictionary<uint, List<ItemReference>> references)
    {
        if (box.PayloadLength < 4) throw new HeifParseException("iref 长度不足");
        var version = file[box.PayloadOffset];
        var idSize = version == 0 ? 2 : 4;
        var payloadEnd = box.PayloadOffset + box.PayloadLength;
        var offset = box.PayloadOffset + 4;

        while (payloadEnd - offset >= 8)
        {
            var sizeValue = BinaryPrimitives.ReadUInt32BigEndian(file.Slice(offset, 4));
            if (sizeValue > int.MaxValue) break;
            var size = (int)sizeValue;
            var type = BinaryPrimitives.ReadUInt32BigEndian(file.Slice(offset + 4, 4));
            if (size < 8 || size > payloadEnd - offset) break;

            var reader = new Reader(file, offset + 8, size - 8);
            var fromItemId = idSize == 2 ? reader.U16() : (int)reader.U32();
            var count = reader.U16();
            var targets = new int[count];
            var read = 0;
            for (var i = 0; i < count; i++)
            {
                if (reader.Remaining < idSize) break;
                targets[i] = idSize == 2 ? reader.U16() : (int)reader.U32();
                read++;
            }

            if (read != count) Array.Resize(ref targets, read);
            if (!references.TryGetValue(type, out var list))
            {
                list = new List<ItemReference>(4);
                references[type] = list;
            }
            list.Add(new ItemReference(fromItemId, targets));
            offset += size;
        }
    }

    private static void ParseIprp(
        ReadOnlySpan<byte> file,
        Box box,
        List<ItemProperty> properties,
        Dictionary<int, List<int>> associations)
    {
        var children = ReadBoxes(file, box.PayloadOffset, box.PayloadOffset + box.PayloadLength);
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child.Type == BoxTypes.Ipco)
            {
                var propertyBoxes = ReadBoxes(file, child.PayloadOffset, child.PayloadOffset + child.PayloadLength);
                for (var j = 0; j < propertyBoxes.Count; j++)
                {
                    properties.Add(ParseProperty(file, propertyBoxes[j]));
                }
            }
            else if (child.Type == BoxTypes.Ipma)
            {
                ParseIpma(file, child, associations);
            }
        }
    }

    private static void ParseIpma(ReadOnlySpan<byte> file, Box box, Dictionary<int, List<int>> associations)
    {
        var reader = new Reader(file, box.PayloadOffset, box.PayloadLength);
        var version = reader.U8();
        var flags = (int)reader.U24();
        var entryCountValue = reader.U32();
        if (entryCountValue > int.MaxValue) throw new HeifParseException("ipma 条目数非法");
        var entryCount = (int)entryCountValue;
        var wide = (flags & 1) != 0;

        for (var i = 0; i < entryCount; i++)
        {
            var itemId = version < 1 ? reader.U16() : (int)reader.U32();
            var count = reader.U8();
            var list = new List<int>(count);
            for (var j = 0; j < count; j++)
            {
                int index;
                if (wide)
                {
                    index = reader.U16() & 0x7FFF;
                }
                else
                {
                    index = reader.U8() & 0x7F;
                }
                list.Add(index);
            }
            if (!associations.TryGetValue(itemId, out var existing))
            {
                associations[itemId] = list;
            }
            else
            {
                existing.AddRange(list);
            }
        }
    }

    private static ItemProperty ParseProperty(ReadOnlySpan<byte> file, Box box)
    {
        var payload = file.Slice(box.PayloadOffset, box.PayloadLength);
        switch (box.Type)
        {
            case BoxTypes.HvcC:
                return ItemProperty.CreateHvcC(ParseHvcC(payload, box.PayloadOffset));

            case BoxTypes.Ispe:
            {
                if (payload.Length < 12) throw new HeifParseException("ispe 长度不足");
                return ItemProperty.CreateIspe(
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4)));
            }

            case BoxTypes.Colr:
                return ItemProperty.CreateColor(ParseColr(payload));

            case BoxTypes.Irot:
            {
                var angle = ReadTransformValue(payload, "irot");
                return ItemProperty.CreateIrot(angle & 0x03);
            }

            case BoxTypes.Imir:
            {
                var axis = ReadTransformValue(payload, "imir");
                return ItemProperty.CreateImir(axis & 0x01);
            }

            case BoxTypes.Clap:
            {
                if (payload.Length < 32) throw new HeifParseException("clap 长度不足");
                return ItemProperty.CreateClap(new CleanAperture(
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(24, 4)),
                    (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(28, 4))));
            }

            case BoxTypes.Pixi:
            {
                if (payload.Length < 5) throw new HeifParseException("pixi 长度不足");
                var channelCount = payload[4];
                var bits = new int[channelCount];
                for (var i = 0; i < channelCount; i++)
                {
                    if (5 + i >= payload.Length) break;
                    bits[i] = payload[5 + i];
                }
                return ItemProperty.CreatePixi(bits);
            }

            default:
                return ItemProperty.CreateOther(box.Type);
        }
    }

    /// <summary>
    /// 读取 <c>irot</c>/<c>imir</c> 的取值字节。
    /// </summary>
    /// <remarks>
    /// 规范里两者都是普通 <c>ItemProperty</c>(载荷只有 1 字节,无版本/标志),
    /// Sony 的 .HIF 与 libheif 都按 1 字节写入/读取;个别写入器按 FullBox 写成 5 字节,这里一并兼容。
    /// </remarks>
    private static byte ReadTransformValue(ReadOnlySpan<byte> payload, string name)
    {
        if (payload.Length >= 5) return payload[4];
        if (payload.Length >= 1) return payload[0];
        throw new HeifParseException(name + " 长度为 0");
    }

    private static HeifColorInfo ParseColr(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4) throw new HeifParseException("colr 长度不足");
        var type = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4));
        if (type == BoxTypes.Nclx)
        {
            if (payload.Length < 11) throw new HeifParseException("colr/nclx 长度不足");
            return new HeifColorInfo
            {
                HasNclx = true,
                Primaries = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4, 2)),
                Transfer = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6, 2)),
                Matrix = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(8, 2)),
                FullRange = (payload[10] & 0x80) != 0,
            };
        }

        if (type == BoxTypes.Prof || type == BoxTypes.Ricc)
        {
            return new HeifColorInfo { IccProfile = payload.Slice(4).ToArray() };
        }

        // 其余(如 nclc 老式三字节描述)暂不解析,回落为无色彩描述。
        return HeifColorInfo.Empty;
    }

    private static HvcCInfo ParseHvcC(ReadOnlySpan<byte> payload, int payloadAbsoluteOffset)
    {
        if (payload.Length < 23) throw new HeifParseException("hvcC 长度不足");

        var info = new HvcCInfo
        {
            ChromaFormat = payload[16] & 0x03,
            BitDepthLuma = (payload[17] & 0x07) + 8,
            BitDepthChroma = (payload[18] & 0x07) + 8,
            LengthSize = (payload[21] & 0x03) + 1,
        };

        var arrayCount = payload[22];
        var offset = 23;
        for (var i = 0; i < arrayCount; i++)
        {
            if (payload.Length - offset < 3) throw new HeifParseException("hvcC NAL 数组被截断");
            var header = payload[offset];
            var nalType = header & 0x3F;
            var nalCount = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 1, 2));
            offset += 3;

            var offsets = new int[nalCount];
            var lengths = new int[nalCount];
            for (var j = 0; j < nalCount; j++)
            {
                if (payload.Length - offset < 2) throw new HeifParseException("hvcC NAL 长度被截断");
                var length = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, 2));
                offset += 2;
                if (length > payload.Length - offset) throw new HeifParseException("hvcC NAL 数据被截断");
                offsets[j] = payloadAbsoluteOffset + offset;
                lengths[j] = length;
                offset += length;
            }
            info.Arrays.Add(new HvcCNalArray(nalType, offsets, lengths));
        }

        return info;
    }

    // ------------------------------------------------------------------
    // 盒遍历与基础类型
    // ------------------------------------------------------------------

    private static List<Box> ReadBoxes(ReadOnlySpan<byte> data, int start, int end)
    {
        if (start < 0 || end < start || end > data.Length) throw new HeifParseException("盒范围越界");
        var boxes = new List<Box>(8);
        var offset = start;
        while (end - offset >= 8)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            var type = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));
            var header = 8;
            if (size == 1)
            {
                if (end - offset < 16) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - offset;
            }

            if (size < header || size > end - offset) break;
            boxes.Add(new Box(type, offset + header, (int)size - header));
            offset += (int)size;
        }
        return boxes;
    }

    private readonly record struct Box(uint Type, int PayloadOffset, int PayloadLength);

    private readonly record struct Extent(long Offset, long Length);

    private sealed class ItemLocation
    {
        public ItemLocation(int itemId, int constructionMethod, long baseOffset, Extent[] extents)
        {
            ItemId = itemId;
            ConstructionMethod = constructionMethod;
            BaseOffset = baseOffset;
            Extents = extents;
        }

        public int ItemId { get; }

        public int ConstructionMethod { get; }

        public long BaseOffset { get; }

        public Extent[] Extents { get; }
    }

    private sealed class ItemReference
    {
        public ItemReference(int fromItemId, int[] targets)
        {
            FromItemId = fromItemId;
            Targets = targets;
        }

        public int FromItemId { get; }

        public int[] Targets { get; }
    }

    private sealed class HvcCInfo
    {
        public int LengthSize { get; set; } = 4;

        public int ChromaFormat { get; set; } = 1;

        public int BitDepthLuma { get; set; } = 8;

        public int BitDepthChroma { get; set; } = 8;

        public List<HvcCNalArray> Arrays { get; } = new(4);
    }

    private sealed class HvcCNalArray
    {
        public HvcCNalArray(int type, int[] offsets, int[] lengths)
        {
            Type = type;
            Offsets = offsets;
            Lengths = lengths;
        }

        public int Type { get; }

        public int[] Offsets { get; }

        public int[] Lengths { get; }
    }

    private readonly record struct CleanAperture(
        int WidthN,
        int WidthD,
        int HeightN,
        int HeightD,
        int HorizOffN,
        int HorizOffD,
        int VertOffN,
        int VertOffD)
    {
        /// <summary>尺寸等于编码尺寸且偏移为 0 才算恒等(不裁剪)。</summary>
        public bool IsIdentity(int codedWidth, int codedHeight)
            => HorizOffN == 0 && VertOffN == 0
                && WidthD > 0 && HeightD > 0
                && (long)WidthN == (long)WidthD * codedWidth
                && (long)HeightN == (long)HeightD * codedHeight;

        public override string ToString()
            => WidthN.ToString(CultureInfo.InvariantCulture) + "/" + WidthD.ToString(CultureInfo.InvariantCulture)
                + "x" + HeightN.ToString(CultureInfo.InvariantCulture) + "/" + HeightD.ToString(CultureInfo.InvariantCulture)
                + " off " + HorizOffN.ToString(CultureInfo.InvariantCulture) + "/" + HorizOffD.ToString(CultureInfo.InvariantCulture)
                + "," + VertOffN.ToString(CultureInfo.InvariantCulture) + "/" + VertOffD.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>ipco 中的一项属性(已解析出需要的内容)。</summary>
    private sealed class ItemProperty
    {
        public uint Type { get; private init; }

        public HvcCInfo? HvcC { get; private init; }

        public int IspeWidth { get; private init; }

        public int IspeHeight { get; private init; }

        public HeifColorInfo? Color { get; private init; }

        public int[]? BitsPerChannel { get; private init; }

        public int Rotation { get; private init; }

        public int MirrorAxis { get; private init; }

        public CleanAperture? Clap { get; private init; }

        public static ItemProperty CreateHvcC(HvcCInfo hvcc) => new() { Type = BoxTypes.HvcC, HvcC = hvcc };

        public static ItemProperty CreateIspe(int width, int height)
            => new() { Type = BoxTypes.Ispe, IspeWidth = width, IspeHeight = height };

        public static ItemProperty CreateColor(HeifColorInfo color) => new() { Type = BoxTypes.Colr, Color = color };

        public static ItemProperty CreateIrot(int angle) => new() { Type = BoxTypes.Irot, Rotation = angle };

        public static ItemProperty CreateImir(int axis) => new() { Type = BoxTypes.Imir, MirrorAxis = axis };

        public static ItemProperty CreateClap(CleanAperture clap) => new() { Type = BoxTypes.Clap, Clap = clap };

        public static ItemProperty CreatePixi(int[] bits) => new() { Type = BoxTypes.Pixi, BitsPerChannel = bits };

        public static ItemProperty CreateOther(uint type) => new() { Type = type };
    }

    /// <summary>顺序读取器,越界一律抛 <see cref="HeifParseException"/>。</summary>
    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int _end;
        private int _position;

        public Reader(ReadOnlySpan<byte> data, int start, int length)
        {
            if (start < 0 || length < 0 || length > data.Length || start > data.Length - length)
            {
                throw new HeifParseException("盒载荷越界");
            }
            _data = data;
            _position = start;
            _end = start + length;
        }

        public int Remaining => _end - _position;

        public byte U8()
        {
            Need(1);
            return _data[_position++];
        }

        public ushort U16()
        {
            Need(2);
            var value = BinaryPrimitives.ReadUInt16BigEndian(_data.Slice(_position, 2));
            _position += 2;
            return value;
        }

        public uint U24()
        {
            Need(3);
            var value = ((uint)_data[_position] << 16) | ((uint)_data[_position + 1] << 8) | _data[_position + 2];
            _position += 3;
            return value;
        }

        public uint U32()
        {
            Need(4);
            var value = BinaryPrimitives.ReadUInt32BigEndian(_data.Slice(_position, 4));
            _position += 4;
            return value;
        }

        public long USize(int bytes)
        {
            if (bytes < 0 || bytes > 8) throw new HeifParseException("读取宽度非法");
            Need(bytes);
            long value = 0;
            for (var i = 0; i < bytes; i++) value = (value << 8) | _data[_position + i];
            _position += bytes;
            return value;
        }

        public void Skip(int count)
        {
            Need(count);
            _position += count;
        }

        private void Need(int count)
        {
            if (count < 0 || count > _end - _position) throw new HeifParseException("盒载荷不完整");
        }
    }

    /// <summary>四字符码常量(以十六进制字面量写成,便于在 <c>case</c> 标签中使用)。</summary>
    private static class BoxTypes
    {
        public const uint Ftyp = 0x66747970; // 'ftyp'
        public const uint Meta = 0x6D657461; // 'meta'
        public const uint Hdlr = 0x68646C72; // 'hdlr'
        public const uint Pitm = 0x7069746D; // 'pitm'
        public const uint Iinf = 0x69696E66; // 'iinf'
        public const uint Infe = 0x696E6665; // 'infe'
        public const uint Iloc = 0x696C6F63; // 'iloc'
        public const uint Idat = 0x69646174; // 'idat'
        public const uint Iref = 0x69726566; // 'iref'
        public const uint Iprp = 0x69707270; // 'iprp'
        public const uint Ipco = 0x6970636F; // 'ipco'
        public const uint Ipma = 0x69706D61; // 'ipma'
        public const uint HvcC = 0x68766343; // 'hvcC'
        public const uint Ispe = 0x69737065; // 'ispe'
        public const uint Colr = 0x636F6C72; // 'colr'
        public const uint Nclx = 0x6E636C78; // 'nclx'
        public const uint Prof = 0x70726F66; // 'prof'
        public const uint Ricc = 0x72494343; // 'rICC'
        public const uint Irot = 0x69726F74; // 'irot'
        public const uint Imir = 0x696D6972; // 'imir'
        public const uint Clap = 0x636C6170; // 'clap'
        public const uint Pixi = 0x70697869; // 'pixi'
        public const uint Grid = 0x67726964; // 'grid'
        public const uint Hvc1 = 0x68766331; // 'hvc1'
        public const uint Dimg = 0x64696D67; // 'dimg'
        public const uint Thmb = 0x74686D62; // 'thmb'
        public const uint Auxl = 0x6175786C; // 'auxl'
        public const uint Cdsc = 0x63647363; // 'cdsc'

        public static string Name(uint type)
        {
            Span<char> chars = stackalloc char[4];
            chars[0] = (char)((type >> 24) & 0xFF);
            chars[1] = (char)((type >> 16) & 0xFF);
            chars[2] = (char)((type >> 8) & 0xFF);
            chars[3] = (char)(type & 0xFF);
            var builder = new StringBuilder(4);
            for (var i = 0; i < 4; i++)
            {
                var c = chars[i];
                builder.Append(c is >= ' ' and <= '~' ? c : '?');
            }
            return builder.ToString();
        }
    }

    private sealed class HeifParseException : Exception
    {
        public HeifParseException(string message)
            : base(message)
        {
        }
    }
}
