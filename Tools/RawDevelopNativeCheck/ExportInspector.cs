using System.Buffers.Binary;

namespace RawDevelopNativeCheck;

internal sealed record JpegInspection(
    bool HasSoi,
    bool HasExifApp1,
    bool HasIccProfileApp2,
    IReadOnlyList<int> MarkersBeforeScan);

internal sealed record TiffInspection(
    string ByteOrder,
    ushort Magic,
    uint ImageWidth,
    uint ImageLength,
    ushort[]? BitsPerSample,
    bool HasIccProfileTag,
    bool HasExifIfdTag);

/// <summary>
/// Minimal container readers for exported JPEG markers and the primary TIFF IFD.
/// </summary>
internal static class ExportInspector
{
    private const ushort TagImageWidth = 256;
    private const ushort TagImageLength = 257;
    private const ushort TagBitsPerSample = 258;
    private const ushort TagExifIfd = 34665;
    private const ushort TagIccProfile = 34675;

    public static JpegInspection InspectJpeg(ReadOnlySpan<byte> data)
    {
        var hasSoi = data.Length >= 2 && data[0] == 0xFF && data[1] == 0xD8;
        var markers = new List<int>();
        var hasExif = false;
        var hasIcc = false;
        if (!hasSoi) return new JpegInspection(false, false, false, markers);

        var pos = 2;
        while (pos + 4 <= data.Length)
        {
            if (data[pos] != 0xFF) break;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;

            var marker = data[pos++];
            if (marker == 0x00) continue;
            markers.Add(marker);
            if (marker == 0xD9 || marker == 0xDA) break;
            if (marker == 0xD8 || marker is >= 0xD0 and <= 0xD7 || marker == 0x01) continue;
            if (pos + 2 > data.Length) break;

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (segmentLength < 2 || pos + segmentLength > data.Length) break;

            var payload = data.Slice(pos + 2, segmentLength - 2);
            if (marker == 0xE1 && StartsWithAscii(payload, "Exif\0\0")) hasExif = true;
            if (marker == 0xE2 && StartsWithAscii(payload, "ICC_PROFILE\0")) hasIcc = true;

            pos += segmentLength;
        }

        return new JpegInspection(true, hasExif, hasIcc, markers);
    }

    public static TiffInspection InspectTiff(byte[] data)
    {
        if (data.Length < 8) throw new InvalidDataException("TIFF file is shorter than its 8-byte header.");

        bool littleEndian;
        string orderName;
        if (data[0] == (byte)'I' && data[1] == (byte)'I')
        {
            littleEndian = true;
            orderName = "II";
        }
        else if (data[0] == (byte)'M' && data[1] == (byte)'M')
        {
            littleEndian = false;
            orderName = "MM";
        }
        else
        {
            throw new InvalidDataException("TIFF byte-order mark is neither II nor MM.");
        }

        ushort ReadU16(int offset)
        {
            EnsureRange(data.Length, offset, 2);
            return littleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
        }

        uint ReadU32(int offset)
        {
            EnsureRange(data.Length, offset, 4);
            return littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        }

        var magic = ReadU16(2);
        var ifdOffset = ReadU32(4);
        EnsureRange(data.Length, ifdOffset, 2);
        var entryCount = ReadU16((int)ifdOffset);

        uint width = 0, height = 0;
        ushort[]? bitsPerSample = null;
        var hasIcc = false;
        var hasExif = false;

        for (var i = 0; i < entryCount; i++)
        {
            var entryOffset = (long)ifdOffset + 2 + (long)i * 12;
            if (entryOffset + 12 > data.Length) throw new InvalidDataException("TIFF IFD entry exceeds file size.");
            var entry = (int)entryOffset;
            var tag = ReadU16(entry);
            var type = ReadU16(entry + 2);
            var count = ReadU32(entry + 4);
            var typeSize = TypeSize(type);
            if (typeSize == 0 || count == 0) continue;

            var valueBytes = (ulong)count * (ulong)typeSize;
            var valueOffset = valueBytes <= 4
                ? (ulong)(entry + 8)
                : (ulong)ReadU32(entry + 8);
            if (valueOffset + valueBytes > (ulong)data.Length)
            {
                throw new InvalidDataException($"TIFF tag {tag} value exceeds file bounds.");
            }

            switch (tag)
            {
                case TagImageWidth when type is 3 or 4:
                    width = ReadUnsigned(valueOffset, type, ReadU16, ReadU32);
                    break;
                case TagImageLength when type is 3 or 4:
                    height = ReadUnsigned(valueOffset, type, ReadU16, ReadU32);
                    break;
                case TagBitsPerSample:
                    if (type == 3 && count == 3)
                    {
                        bitsPerSample = new ushort[3];
                        for (var s = 0; s < 3; s++) bitsPerSample[s] = ReadU16((int)valueOffset + s * 2);
                    }
                    break;
                case TagIccProfile:
                    hasIcc = true;
                    break;
                case TagExifIfd:
                    hasExif = type == 4 && count >= 1;
                    break;
            }
        }

        return new TiffInspection(orderName, magic, width, height, bitsPerSample, hasIcc, hasExif);
    }

    private static uint ReadUnsigned(ulong offset, ushort type, Func<int, ushort> readU16, Func<int, uint> readU32) =>
        type == 3 ? readU16((int)offset) : readU32((int)offset);

    private static int TypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 => 4,
        5 or 10 or 12 => 8,
        _ => 0,
    };

    private static bool StartsWithAscii(ReadOnlySpan<byte> data, string value)
    {
        if (data.Length < value.Length) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (data[i] != (byte)value[i]) return false;
        }
        return true;
    }

    private static void EnsureRange(int length, uint offset, uint size)
    {
        if ((ulong)offset + size > (ulong)length) throw new InvalidDataException("TIFF offset out of bounds.");
    }

    private static void EnsureRange(int length, int offset, int size) =>
        EnsureRange(length, (uint)Math.Max(0, offset), (uint)size);
}
