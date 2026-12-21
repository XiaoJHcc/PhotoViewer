using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;

namespace PhotoViewer.Core.Decoding.Heif;

public sealed partial class HeifContainer
{
    private static HeifContainer? Parse(ReadOnlySpan<byte> file, out string? reason)
    {
        reason = null;

        var top = ReadBoxes(file, 0, file.Length);
        Box? meta = null;
        var hasFtyp = false;
        for (var i = 0; i < top.Count; i++)
        {
            var box = top[i];
            if (box.Type == BoxTypes.Ftyp) hasFtyp = true;
            else if (box.Type == BoxTypes.Meta && meta is null) meta = box;
        }

        if (meta is null)
        {
            reason = hasFtyp ? "缺少 meta 盒,不是 HEIF 图像" : "既无 ftyp 也无 meta 盒,不是 ISOBMFF 文件";
            return null;
        }

        var metaPayload = file.Slice(meta.Value.PayloadOffset, meta.Value.PayloadLength);
        if (metaPayload.Length < 4) throw new HeifParseException("meta 盒长度不足");

        // meta 是 FullBox,子盒从 4 字节版本/标志之后开始。
        var children = ReadBoxes(file, meta.Value.PayloadOffset + 4, meta.Value.PayloadOffset + meta.Value.PayloadLength);

        var primaryItemId = -1;
        var itemTypes = new Dictionary<int, uint>();
        var itemLocations = new Dictionary<int, ItemLocation>();
        var references = new Dictionary<uint, List<ItemReference>>();
        var properties = new List<ItemProperty>();
        var associations = new Dictionary<int, List<int>>();
        var hasIdat = false;
        var idatOffset = 0;
        var idatLength = 0;

        for (var i = 0; i < children.Count; i++)
        {
            var box = children[i];
            switch (box.Type)
            {
                case BoxTypes.Pitm:
                    primaryItemId = ParsePitm(file, box);
                    break;
                case BoxTypes.Iinf:
                    ParseIinf(file, box, itemTypes);
                    break;
                case BoxTypes.Iloc:
                    ParseIloc(file, box, itemLocations);
                    break;
                case BoxTypes.Iref:
                    ParseIref(file, box, references);
                    break;
                case BoxTypes.Iprp:
                    ParseIprp(file, box, properties, associations);
                    break;
                case BoxTypes.Idat:
                    if (!hasIdat)
                    {
                        hasIdat = true;
                        idatOffset = box.PayloadOffset;
                        idatLength = box.PayloadLength;
                    }
                    break;
            }
        }

        if (primaryItemId < 0)
        {
            reason = "缺少 pitm 主图声明";
            return null;
        }

        if (!itemTypes.TryGetValue(primaryItemId, out var primaryType))
        {
            reason = "主图项 " + primaryItemId.ToString(CultureInfo.InvariantCulture) + " 在 iinf 中无定义";
            return null;
        }

        var idat = hasIdat ? file.Slice(idatOffset, idatLength) : ReadOnlySpan<byte>.Empty;

        HeifItemKind kind;
        if (primaryType == BoxTypes.Grid) kind = HeifItemKind.Grid;
        else if (primaryType == BoxTypes.Hvc1) kind = HeifItemKind.CodedImage;
        else
        {
            reason = "主图类型 " + BoxTypes.Name(primaryType) + " 不受支持(仅 hvc1 与 grid)";
            return null;
        }

        if (!itemLocations.ContainsKey(primaryItemId))
        {
            reason = "主图项 " + primaryItemId.ToString(CultureInfo.InvariantCulture) + " 缺少 iloc 位置信息";
            return null;
        }

        var primaryProps = CollectProperties(associations, primaryItemId, properties);

        // ---- 网格布局 ----
        int width, height, columns, rows, tileWidth, tileHeight;
        var tiles = new List<HeifTile>();
        var tileIds = new List<int>();
        long totalAnnexBBytes = 0;

        if (kind == HeifItemKind.Grid)
        {
            var payload = GetItemData(file, idat, itemLocations[primaryItemId], "网格项");
            if (payload.Length < 8) throw new HeifParseException("网格项数据不足 8 字节");
            var version = payload[0];
            if (version != 0)
            {
                reason = "网格项版本 " + version.ToString(CultureInfo.InvariantCulture) + " 不受支持";
                return null;
            }

            var flags = payload[1];
            rows = payload[2] + 1;
            columns = payload[3] + 1;
            var p = 4;
            if ((flags & 1) != 0)
            {
                if (p + 8 > payload.Length) throw new HeifParseException("网格项输出尺寸被截断");
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(p, 4));
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(p + 4, 4));
            }
            else
            {
                width = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(p, 2));
                height = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(p + 2, 2));
            }

            ValidateImageDimensions(width, height, "网格项输出");
            if ((long)rows * columns > MaxTilesPerGrid)
            {
                reason = "网格规模 " + rows + "x" + columns.ToString(CultureInfo.InvariantCulture) + " 超出上限";
                return null;
            }

            tileIds = FindReferenceTargets(references, BoxTypes.Dimg, primaryItemId);
            if (tileIds.Count == 0)
            {
                reason = "网格主图缺少 dimg 瓦片引用";
                return null;
            }
            if (tileIds.Count != rows * columns)
            {
                reason = "网格声明 " + rows.ToString(CultureInfo.InvariantCulture) + "x"
                    + columns.ToString(CultureInfo.InvariantCulture) + " 但 dimg 引用 "
                    + tileIds.Count.ToString(CultureInfo.InvariantCulture) + " 块瓦片";
                return null;
            }

            tileWidth = 0;
            tileHeight = 0;
            for (var i = 0; i < tileIds.Count; i++)
            {
                var tileId = tileIds[i];
                if (!itemTypes.TryGetValue(tileId, out var type) || type != BoxTypes.Hvc1)
                {
                    reason = "瓦片项 " + tileId.ToString(CultureInfo.InvariantCulture) + " 不是 hvc1";
                    return null;
                }
                if (!itemLocations.ContainsKey(tileId))
                {
                    reason = "瓦片项 " + tileId.ToString(CultureInfo.InvariantCulture) + " 缺少 iloc 位置信息";
                    return null;
                }

                var props = CollectProperties(associations, tileId, properties);
                var ispe = FindProperty(props, BoxTypes.Ispe);
                if (ispe is null)
                {
                    reason = "瓦片项 " + tileId.ToString(CultureInfo.InvariantCulture) + " 缺少 ispe 尺寸";
                    return null;
                }
                ValidateImageDimensions(ispe.IspeWidth, ispe.IspeHeight, "瓦片项 " + tileId.ToString(CultureInfo.InvariantCulture));

                if (i == 0)
                {
                    tileWidth = ispe.IspeWidth;
                    tileHeight = ispe.IspeHeight;
                }
                else if (ispe.IspeWidth != tileWidth || ispe.IspeHeight != tileHeight)
                {
                    reason = "网格瓦片尺寸不一致(首块 " + tileWidth + "x" + tileHeight.ToString(CultureInfo.InvariantCulture)
                        + ",瓦片 " + tileId.ToString(CultureInfo.InvariantCulture) + " 为 "
                        + ispe.IspeWidth + "x" + ispe.IspeHeight.ToString(CultureInfo.InvariantCulture) + ")";
                    return null;
                }

                var hvcc = FindProperty(props, BoxTypes.HvcC)?.HvcC;
                if (hvcc is null)
                {
                    reason = "瓦片项 " + tileId.ToString(CultureInfo.InvariantCulture) + " 缺少 hvcC 参数集";
                    return null;
                }

                var tilePayload = GetItemData(file, idat, itemLocations[tileId], "瓦片项");
                var tileAnnexB = BuildAnnexB(file, hvcc, tilePayload);
                totalAnnexBBytes = AddTotalAnnexBBytes(totalAnnexBBytes, tileAnnexB.Length);
                tiles.Add(new HeifTile(
                    i % columns,
                    i / columns,
                    ispe.IspeWidth,
                    ispe.IspeHeight,
                    tileAnnexB));
            }

            var mosaicWidth = (long)columns * tileWidth;
            var mosaicHeight = (long)rows * tileHeight;
            if (mosaicWidth > int.MaxValue || mosaicHeight > int.MaxValue)
            {
                throw new HeifParseException("网格拼合尺寸越界");
            }
            if (mosaicWidth < width || mosaicHeight < height)
            {
                reason = "网格画布 " + width + "x" + height.ToString(CultureInfo.InvariantCulture)
                    + " 超出瓦片拼合尺寸 " + mosaicWidth + "x" + mosaicHeight.ToString(CultureInfo.InvariantCulture);
                return null;
            }
        }
        else
        {
            var ispe = FindProperty(primaryProps, BoxTypes.Ispe);
            if (ispe is null)
            {
                reason = "主图项缺少 ispe 尺寸";
                return null;
            }
            ValidateImageDimensions(ispe.IspeWidth, ispe.IspeHeight, "主图项");
            var hvcc = FindProperty(primaryProps, BoxTypes.HvcC)?.HvcC;
            if (hvcc is null)
            {
                reason = "主图项缺少 hvcC 参数集";
                return null;
            }
            var payload = GetItemData(file, idat, itemLocations[primaryItemId], "主图项");
            width = ispe.IspeWidth;
            height = ispe.IspeHeight;
            columns = 1;
            rows = 1;
            tileWidth = width;
            tileHeight = height;
            var primaryAnnexB = BuildAnnexB(file, hvcc, payload);
            totalAnnexBBytes = AddTotalAnnexBBytes(totalAnnexBBytes, primaryAnnexB.Length);
            tiles.Add(new HeifTile(0, 0, width, height, primaryAnnexB));
        }

        // ---- 变换(同时校验 clap)----
        var transforms = new List<HeifTransform>(4);
        for (var i = 0; i < primaryProps.Count; i++)
        {
            var prop = primaryProps[i];
            switch (prop.Type)
            {
                case BoxTypes.Irot:
                    transforms.Add(new HeifTransform(HeifTransformKind.Rotation, prop.Rotation));
                    break;
                case BoxTypes.Imir:
                    transforms.Add(new HeifTransform(HeifTransformKind.Mirror, prop.MirrorAxis));
                    break;
                case BoxTypes.Clap:
                    if (prop.Clap is { } clap && !clap.IsIdentity(width, height))
                    {
                        reason = "clap 清洁光圈实际裁剪(" + clap.ToString() + "),需要 libheif 回落";
                        return null;
                    }
                    break;
            }
        }

        // ---- 色彩与位深:网格项自身的属性优先,其次取首块瓦片;同一个项的多块 colr 全部合并 ----
        var color = CollectColor(primaryProps);
        var tileProps = kind == HeifItemKind.Grid ? CollectProperties(associations, tileIds[0], properties) : null;
        if (tileProps is not null) color = HeifColorInfo.Merge(color, CollectColor(tileProps));

        var primaryHvcc = FindProperty(primaryProps, BoxTypes.HvcC)?.HvcC
            ?? (tileProps is not null ? FindProperty(tileProps, BoxTypes.HvcC)?.HvcC : null);

        var pixi = FindProperty(primaryProps, BoxTypes.Pixi)?.BitsPerChannel;
        if (pixi is null && tileProps is not null)
        {
            pixi = FindProperty(tileProps, BoxTypes.Pixi)?.BitsPerChannel;
        }

        var lumaBits = pixi is { Length: > 0 } ? pixi[0] : primaryHvcc?.BitDepthLuma ?? 8;
        var chromaBits = pixi is { Length: > 1 } ? pixi[1] : primaryHvcc?.BitDepthChroma ?? lumaBits;
        var pixelInfo = new HeifPixelInfo
        {
            BitsPerChannel = pixi ?? Array.Empty<int>(),
            LumaBits = lumaBits,
            ChromaBits = chromaBits,
        };

        var chromaFormat = primaryHvcc?.ChromaFormat ?? 1;

        // ---- 缩略图(thmb 引用主图的项)----
        var thumbnails = new List<HeifCodedImage>();
        foreach (var pair in references)
        {
            if (pair.Key != BoxTypes.Thmb) continue;
            for (var i = 0; i < pair.Value.Count; i++)
            {
                var reference = pair.Value[i];
                if (Array.IndexOf(reference.Targets, primaryItemId) < 0) continue;
                var thumbId = reference.FromItemId;
                if (!itemTypes.TryGetValue(thumbId, out var thumbType) || thumbType != BoxTypes.Hvc1) continue;
                if (!itemLocations.ContainsKey(thumbId)) continue;

                var props = CollectProperties(associations, thumbId, properties);
                var ispe = FindProperty(props, BoxTypes.Ispe);
                var hvcc = FindProperty(props, BoxTypes.HvcC)?.HvcC;
                if (ispe is null || hvcc is null) continue;
                ValidateImageDimensions(ispe.IspeWidth, ispe.IspeHeight, "缩略图项 " + thumbId.ToString(CultureInfo.InvariantCulture));

                var payload = GetItemData(file, idat, itemLocations[thumbId], "缩略图项");
                var thumbTransforms = BuildTransforms(props);
                var thumbPixi = FindProperty(props, BoxTypes.Pixi)?.BitsPerChannel;
                var thumbAnnexB = BuildAnnexB(file, hvcc, payload);
                totalAnnexBBytes = AddTotalAnnexBBytes(totalAnnexBBytes, thumbAnnexB.Length);
                thumbnails.Add(new HeifCodedImage(thumbId, ispe.IspeWidth, ispe.IspeHeight, thumbAnnexB)
                {
                    Transforms = thumbTransforms,
                    ExifOrientation = ToExifOrientation(thumbTransforms),
                    Color = HeifColorInfo.Merge(CollectColor(props), color),
                    PixelInfo = new HeifPixelInfo
                    {
                        BitsPerChannel = thumbPixi ?? Array.Empty<int>(),
                        LumaBits = thumbPixi is { Length: > 0 } ? thumbPixi[0] : hvcc.BitDepthLuma,
                        ChromaBits = thumbPixi is { Length: > 1 } ? thumbPixi[1] : hvcc.BitDepthChroma,
                    },
                    ChromaFormat = hvcc.ChromaFormat,
                });
            }
        }
        thumbnails.Sort(static (a, b) => a.ShortSide.CompareTo(b.ShortSide));

        var hasAuxiliary = false;
        if (references.TryGetValue(BoxTypes.Auxl, out var auxl))
        {
            for (var i = 0; i < auxl.Count; i++)
            {
                if (Array.IndexOf(auxl[i].Targets, primaryItemId) >= 0)
                {
                    hasAuxiliary = true;
                    break;
                }
            }
        }

        return new HeifContainer
        {
            Width = width,
            Height = height,
            Columns = columns,
            Rows = rows,
            TileWidth = tileWidth,
            TileHeight = tileHeight,
            Kind = kind,
            PrimaryItemId = primaryItemId,
            Tiles = tiles,
            Transforms = transforms,
            ExifOrientation = ToExifOrientation(transforms),
            Color = color,
            PixelInfo = pixelInfo,
            ChromaFormat = chromaFormat,
            HasAuxiliaryImages = hasAuxiliary,
            Thumbnails = thumbnails,
        };
    }

    /// <summary>
    /// 把 <c>hvcC</c> 参数集与项数据拼成 Annex-B 码流,长度前缀改写为 4 字节起始码。
    /// </summary>
    /// <remarks><paramref name="payload"/> 与 <c>hvcC</c> 的 NAL 偏移都相对同一个文件缓冲。</remarks>
    private static byte[] BuildAnnexB(ReadOnlySpan<byte> file, HvcCInfo hvcc, ReadOnlySpan<byte> payload)
    {
        // 先算长度,避免中间拼接。
        long total = 0;
        for (var i = 0; i < hvcc.Arrays.Count; i++)
        {
            var array = hvcc.Arrays[i];
            for (var j = 0; j < array.Lengths.Length; j++) total = checked(total + 4 + array.Lengths[j]);
        }

        var lengthSize = hvcc.LengthSize;
        var spans = new List<(int Offset, int Length)>(16);
        var position = 0;
        while (payload.Length - position >= lengthSize)
        {
            var nalLength = ReadBigEndian(payload.Slice(position, lengthSize));
            position += lengthSize;
            if (nalLength <= 0 || nalLength > payload.Length - position) break;
            total = checked(total + 4 + nalLength);
            spans.Add((position, nalLength));
            position += nalLength;
        }

        if (total > MaxAnnexBBytes) throw new HeifParseException("瓦片码流超过 256 MB 上限");

        var result = new byte[total];
        var write = 0;
        for (var i = 0; i < hvcc.Arrays.Count; i++)
        {
            var array = hvcc.Arrays[i];
            for (var j = 0; j < array.Lengths.Length; j++)
            {
                write += WriteStartCode(result, write);
                file.Slice(array.Offsets[j], array.Lengths[j]).CopyTo(result.AsSpan(write));
                write += array.Lengths[j];
            }
        }

        for (var i = 0; i < spans.Count; i++)
        {
            write += WriteStartCode(result, write);
            payload.Slice(spans[i].Offset, spans[i].Length).CopyTo(result.AsSpan(write));
            write += spans[i].Length;
        }

        return result;
    }

    /// <summary>累加单文件全部瓦片的 Annex-B 总量，超限立即按解析失败拒绝。</summary>
    private static long AddTotalAnnexBBytes(long total, int bytes)
    {
        long next;
        try
        {
            next = checked(total + bytes);
        }
        catch (OverflowException)
        {
            throw new HeifParseException("HEIF 瓦片码流总量超过 256 MB 上限");
        }
        if (next > MaxTotalAnnexBBytes) throw new HeifParseException("HEIF 瓦片码流总量超过 256 MB 上限");
        return next;
    }

    /// <summary>校验图像/瓦片尺寸为正数且不超单维与总像素上限。</summary>
    private static void ValidateImageDimensions(int width, int height, string what)
    {
        if (width <= 0 || height <= 0) throw new HeifParseException(what + "尺寸非法");
        if (width > MaxImageDimension || height > MaxImageDimension)
        {
            throw new HeifParseException(what + "尺寸超过 " + MaxImageDimension.ToString(CultureInfo.InvariantCulture) + " 像素上限");
        }
        if ((long)width * height > MaxImagePixels) throw new HeifParseException(what + "像素总量超过 2 亿上限");
    }

    private static int WriteStartCode(byte[] destination, int offset)
    {
        destination[offset] = 0;
        destination[offset + 1] = 0;
        destination[offset + 2] = 0;
        destination[offset + 3] = 1;
        return 4;
    }

    private static int ReadBigEndian(ReadOnlySpan<byte> data)
    {
        var value = 0;
        for (var i = 0; i < data.Length; i++) value = (value << 8) | data[i];
        return value;
    }

    /// <summary>取出项数据(construction_method 0=文件偏移,1=idat 内偏移)。</summary>
    private static ReadOnlySpan<byte> GetItemData(
        ReadOnlySpan<byte> file,
        ReadOnlySpan<byte> idat,
        ItemLocation location,
        string what)
    {
        if (location.ConstructionMethod == 2)
        {
            throw new HeifParseException(what + "使用 construction_method=2(项间引用),不受支持");
        }

        var source = location.ConstructionMethod == 1 ? idat : file;
        if (location.ConstructionMethod == 1 && idat.IsEmpty)
        {
            throw new HeifParseException(what + "引用 idat 但文件缺少 idat 盒");
        }

        if (location.Extents.Length == 1)
        {
            var extent = location.Extents[0];
            if (location.BaseOffset < 0 || extent.Offset < 0 || extent.Length < 0
                || location.BaseOffset > long.MaxValue - extent.Offset)
            {
                throw new HeifParseException(what + "数据范围越界");
            }
            var start = location.BaseOffset + extent.Offset;
            var length = extent.Length;
            if (length > MaxAnnexBBytes) throw new HeifParseException(what + "数据超过 256 MB 上限");
            if (start > source.Length || length > source.Length - start)
            {
                throw new HeifParseException(what + "数据范围越界");
            }
            return source.Slice((int)start, (int)length);
        }

        long totalLength = 0;
        for (var i = 0; i < location.Extents.Length; i++)
        {
            var extent = location.Extents[i];
            var length = extent.Length;
            if (length < 0) throw new HeifParseException(what + "数据长度非法");
            if (location.BaseOffset < 0 || extent.Offset < 0
                || location.BaseOffset > long.MaxValue - extent.Offset)
            {
                throw new HeifParseException(what + "数据范围越界");
            }
            var start = location.BaseOffset + extent.Offset;
            if (start > source.Length || length > source.Length - start)
            {
                throw new HeifParseException(what + "数据范围越界");
            }
            try
            {
                totalLength = checked(totalLength + length);
            }
            catch (OverflowException)
            {
                throw new HeifParseException(what + "数据长度溢出");
            }
            if (totalLength > MaxAnnexBBytes) throw new HeifParseException(what + "数据超过 256 MB 上限");
        }

        var buffer = new byte[(int)totalLength];
        var written = 0;
        for (var i = 0; i < location.Extents.Length; i++)
        {
            var extent = location.Extents[i];
            if (location.BaseOffset < 0 || extent.Offset < 0 || extent.Length < 0
                || location.BaseOffset > long.MaxValue - extent.Offset)
            {
                throw new HeifParseException(what + "数据范围越界");
            }
            var start = location.BaseOffset + extent.Offset;
            var length = extent.Length;
            if (start > source.Length || length > source.Length - start)
            {
                throw new HeifParseException(what + "数据范围越界");
            }
            source.Slice((int)start, (int)length).CopyTo(buffer.AsSpan(written));
            written += (int)length;
        }
        return buffer;
    }
}
