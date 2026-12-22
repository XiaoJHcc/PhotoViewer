using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PhotoViewer.Core.RawDevelop;

public enum DcpFingerprintErrorKind
{
    InvalidData,
    Unsupported,
}

public sealed class DcpFingerprintException : ProfileCatalogException
{
    public DcpFingerprintErrorKind Kind { get; }

    public DcpFingerprintException(DcpFingerprintErrorKind kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    public DcpFingerprintException(DcpFingerprintErrorKind kind, string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = kind;
    }
}

public sealed record DcpProfileDigestDetails(
    string Name,
    string Full,
    string Render,
    string UniqueCameraModel,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<ushort> Tags)
{
    public string ProfileName => Name;

    public string CameraProfileDigest => Full;

    public string RenderDataFingerprint => Render;

    public DcpProfileFingerprint ToProfileFingerprint() => new(Name, Full, Render, UniqueCameraModel);
}

public static class DcpProfileDigest
{
    public static DcpProfileFingerprint Compute(ReadOnlySpan<byte> dcpBytes)
        => ComputeDetailed(dcpBytes).ToProfileFingerprint();

    public static DcpProfileDigestDetails ComputeDetailed(ReadOnlySpan<byte> dcpBytes)
    {
        try
        {
            var parser = new Parser(dcpBytes);
            return parser.Run();
        }
        catch (DcpFingerprintException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentOutOfRangeException
            or OverflowException or DecoderFallbackException)
        {
            throw new DcpFingerprintException(DcpFingerprintErrorKind.InvalidData, "DCP 字节布局越界或损坏。", exception);
        }
    }

    public static bool TryCompute(
        ReadOnlySpan<byte> dcpBytes,
        out DcpProfileFingerprint? result,
        out DcpFingerprintException? error)
    {
        if (TryComputeDetailed(dcpBytes, out var details, out error))
        {
            result = details!.ToProfileFingerprint();
            return true;
        }
        result = null;
        return false;
    }

    public static bool TryComputeDetailed(
        ReadOnlySpan<byte> dcpBytes,
        out DcpProfileDigestDetails? result,
        out DcpFingerprintException? error)
    {
        try
        {
            result = ComputeDetailed(dcpBytes);
            error = null;
            return true;
        }
        catch (DcpFingerprintException exception)
        {
            result = null;
            error = exception;
            return false;
        }
    }

    private const uint OneFloatBits = 0x3F800000u;
    private const double D50X = 0.3457;
    private const double D50Y = 0.3585;
    private const int ToneCurveMaxElements = 8192 * 2;
    private const float GainGammaMin = 0.125f;
    private const float GainGammaMax = 8.0f;
    private const float GainValueMin = 1f / 4096f;
    private const float GainIntegerMinMax = 4096f;
    private const float GainValueMax = 4096f;
    private const double ExposureOffsetAbsLimit = 21474836.5;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private sealed record MatrixSlot(int Rows, int[] Numerators)
    {
        public int ElementCount => Numerators.Length;
    }

    private sealed record TableSlot(int Hue, int Sat, int Val, uint[] Bits);

    private sealed class LeBufferWriter
    {
        private byte[] _buffer = new byte[512];
        public int Length { get; private set; }

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, Length);

        private Span<byte> Reserve(int count)
        {
            if (_buffer.Length - Length < count)
            {
                int nextSize = Math.Max(_buffer.Length * 2, checked(Length + count));
                Array.Resize(ref _buffer, nextSize);
            }
            var span = _buffer.AsSpan(Length, count);
            Length += count;
            return span;
        }

        public void WriteUInt16(ushort value)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
        }

        public void WriteUInt32(uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        }

        public void WriteInt32(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);
        }

        public void WriteUInt64(ulong value)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        }

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(Reserve(bytes.Length));
        }
    }

    private sealed class Parser
    {
        private readonly byte[] _data;
        private readonly bool _le;
        private readonly SortedSet<ushort> _seenTags = new();
        private readonly List<string> _diagnostics = new();

        private int _colorPlanes;
        private MatrixSlot? _cm1;
        private MatrixSlot? _cm2;
        private MatrixSlot? _cm3;
        private int[]? _fm1;
        private int[]? _fm2;
        private int[]? _fm3;
        private int[]? _rm1;
        private int[]? _rm2;
        private int[]? _rm3;

        private ushort _cal1;
        private ushort _cal2;
        private ushort _cal3;

        private string _name = string.Empty;
        private string _groupName = string.Empty;
        private string _calibrationSignature = string.Empty;
        private string _copyright = string.Empty;
        private string _uniqueCameraModel = string.Empty;
        private uint _embedPolicy;

        private (long H, long S, long V) _hsmDims;
        private bool _hsmDimsValid;
        private TableSlot? _hsm1;
        private TableSlot? _hsm2;
        private TableSlot? _hsm3;
        private uint _hsmEncoding;

        private (long H, long S, long V) _lookDims;
        private bool _lookDimsValid;
        private TableSlot? _lookTable;
        private uint _lookEncoding;

        private uint[]? _toneCurveBits;
        private double _baselineExposureOffset;
        private uint _defaultBlackRender;
        private uint _profileToneMethod;

        private byte[]? _pgtm2Digest;

        private bool _hdrPresent;
        private ushort _hdrDynamicRange;
        private uint _hdrHintBits = OneFloatBits;

        public Parser(ReadOnlySpan<byte> data)
        {
            _data = data.ToArray();
            _le = data.Length >= 2 && data[0] == (byte)'I';
        }

        public DcpProfileDigestDetails Run()
        {
            if (_data.Length < 8)
                throw Invalid("文件小于 TIFF/DCP 头部长度 8 字节。");
            if (!(_data[0] == (byte)'I' && _data[1] == (byte)'I') && !(_data[0] == (byte)'M' && _data[1] == (byte)'M'))
                throw Invalid("非法 TIFF 字节序标记（仅支持 II 或 MM）。");
            if (ReadU16(2) != 0x4352)
                throw Invalid("非法 DCP TIFF magic（期望 0x4352）。");

            uint ifdOffset = ReadU32(4);
            if (ifdOffset < 8 || ifdOffset > (uint)_data.Length - 2)
                throw Invalid("IFD0 偏移越界。");

            int ifd = (int)ifdOffset;
            int entryCount = ReadU16(ifd);
            if (entryCount == 0)
                throw Invalid("IFD0 为空（0 个条目）。");

            ulong ifdEnd = (ulong)(uint)ifd + 2UL + 12UL * (ulong)entryCount;
            if (ifdEnd > (ulong)_data.Length)
                throw Invalid("IFD0 条目表超出文件边界。");

            for (int i = 0; i < entryCount; i++)
            {
                int pos = ifd + 2 + 12 * i;
                ushort tag = ReadU16(pos);
                ushort type = ReadU16(pos + 2);
                uint count = ReadU32(pos + 4);
                _seenTags.Add(tag);

                int typeSize = TypeSize(type);
                if (typeSize == 0)
                    continue;

                ulong byteLength = (ulong)count * (ulong)typeSize;
                int payloadOffset;
                if (byteLength <= 4UL)
                {
                    payloadOffset = pos + 8;
                }
                else
                {
                    uint valueOffset = ReadU32(pos + 8);
                    if ((ulong)valueOffset > (ulong)_data.Length)
                        throw Invalid($"标签 {tag} 的数据 seek 偏移超出文件末尾。");
                    payloadOffset = (int)valueOffset;
                }

                Dispatch(tag, type, count, payloadOffset, byteLength);
            }

            BuildHashes(out string full, out string render);
            return new DcpProfileDigestDetails(
                _name,
                full,
                render,
                _uniqueCameraModel,
                _diagnostics.ToArray(),
                _seenTags.ToArray());
        }

        private void Dispatch(ushort tag, ushort type, uint count, int offset, ulong byteLength)
        {
            switch (tag)
            {
                case 50708:
                    if (TryReadString(type, count, offset, byteLength, tag, out string model))
                        _uniqueCameraModel = model;
                    break;
                case 50936:
                    if (TryReadString(type, count, offset, byteLength, tag, out string name))
                        _name = name;
                    break;
                case 52552:
                    if (TryReadString(type, count, offset, byteLength, tag, out string group))
                        _groupName = group;
                    break;
                case 50932:
                    if (TryReadString(type, count, offset, byteLength, tag, out string sig))
                        _calibrationSignature = sig;
                    break;
                case 50942:
                    if (TryReadString(type, count, offset, byteLength, tag, out string copyright))
                        _copyright = copyright;
                    break;

                case 50721:
                    ParseColorMatrix1(type, count, offset);
                    break;
                case 50722:
                    ParseColorMatrix2(type, count, offset);
                    break;
                case 52531:
                    ParseColorMatrix3(type, count, offset);
                    break;

                case 50964:
                    ParseForwardMatrix(type, count, offset, 1);
                    break;
                case 50965:
                    ParseForwardMatrix(type, count, offset, 2);
                    break;
                case 52532:
                    ParseForwardMatrix(type, count, offset, 3);
                    break;

                case 50725:
                    ParseReductionMatrix(type, count, offset, 1);
                    break;
                case 50726:
                    ParseReductionMatrix(type, count, offset, 2);
                    break;
                case 52538:
                    ParseReductionMatrix(type, count, offset, 3);
                    break;

                case 50778:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint cal1))
                        _cal1 = (ushort)cal1;
                    break;
                case 50779:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint cal2))
                        _cal2 = (ushort)cal2;
                    break;
                case 52529:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint cal3))
                        _cal3 = (ushort)cal3;
                    break;

                case 50937:
                    ParseHueSatMapDims(type, count, offset);
                    break;
                case 50938:
                    ParseTableData(type, count, offset, isLook: false, slotIndex: 1);
                    break;
                case 50939:
                    ParseTableData(type, count, offset, isLook: false, slotIndex: 2);
                    break;
                case 52537:
                    ParseTableData(type, count, offset, isLook: false, slotIndex: 3);
                    break;
                case 51107:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint hsmEncoding))
                        _hsmEncoding = hsmEncoding;
                    break;

                case 50981:
                    ParseLookTableDims(type, count, offset);
                    break;
                case 50982:
                    ParseTableData(type, count, offset, isLook: true, slotIndex: 1);
                    break;
                case 51108:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint lookEncoding))
                        _lookEncoding = lookEncoding;
                    break;

                case 50940:
                    ParseToneCurve(type, count, offset);
                    break;
                case 51109:
                    ParseBaselineExposureOffset(type, count, offset);
                    break;
                case 51110:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint dbr))
                        _defaultBlackRender = dbr;
                    break;
                case 52549:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint ptm))
                        _profileToneMethod = ptm;
                    break;
                case 50941:
                    if (TryReadUInt32Scalar(type, count, offset, tag, out uint embed))
                        _embedPolicy = embed;
                    break;

                case 52544:
                    if (type == 7)
                        _pgtm2Digest = ParseGainTableMap2(count, offset, byteLength);
                    break;
                case 52551:
                    if (type == 7 && count == 8)
                        ParseProfileDynamicRange(offset);
                    break;

                case 52533:
                case 52534:
                case 52535:
                    ValidateIlluminantData(type, count, offset, tag);
                    break;

                case 52539:
                case 52543:
                    if (type == 7)
                        throw new DcpFingerprintException(DcpFingerprintErrorKind.Unsupported, $"标签 {tag}（RGBTables 系列）的 Undefined 数据不受支持。");
                    break;

                default:
                    break;
            }
        }

        private static bool IsNumericType(ushort type)
            => type is 1 or 3 or 4 or 5 or 6 or 8 or 9 or 10 or 11 or 12;

        private static int TypeSize(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1,
            3 or 8 => 2,
            4 or 9 or 11 => 4,
            5 or 10 or 12 => 8,
            _ => 0,
        };

        private ushort ReadU16(int offset)
            => _le ? BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset, 2))
                   : BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(offset, 2));

        private short ReadI16(int offset)
            => _le ? BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(offset, 2))
                   : BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(offset, 2));

        private uint ReadU32(int offset)
            => _le ? BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset, 4))
                   : BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(offset, 4));

        private int ReadI32(int offset)
            => _le ? BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(offset, 4))
                   : BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(offset, 4));

        private ulong ReadU64(int offset)
            => _le ? BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(offset, 8))
                   : BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(offset, 8));

        private double ReadNumericElement(ushort type, int elementOffset) => type switch
        {
            1 => _data[elementOffset],
            6 => (sbyte)_data[elementOffset],
            3 => ReadU16(elementOffset),
            8 => ReadI16(elementOffset),
            4 => ReadU32(elementOffset),
            9 => ReadI32(elementOffset),
            5 => ReadRationalU(elementOffset),
            10 => ReadRationalS(elementOffset),
            11 => BitConverter.UInt32BitsToSingle(ReadU32(elementOffset)),
            12 => BitConverter.Int64BitsToDouble(unchecked((long)ReadU64(elementOffset))),
            _ => 0.0,
        };

        private double ReadRationalU(int offset)
        {
            uint num = ReadU32(offset);
            uint den = ReadU32(offset + 4);
            return den == 0 ? 0.0 : (double)num / den;
        }

        private double ReadRationalS(int offset)
        {
            int num = ReadI32(offset);
            int den = ReadI32(offset + 4);
            return den == 0 ? 0.0 : (double)num / den;
        }

        private bool TryReadString(ushort type, uint count, int offset, ulong byteLength, ushort tag, out string value)
        {
            value = string.Empty;
            if (type is not (1 or 2))
            {
                NoteIgnored(tag, "字符串标签类型非 ASCII/BYTE，已忽略");
                return false;
            }

            EnsureBytes(offset, byteLength);
            var span = _data.AsSpan(offset, (int)byteLength);
            int nul = span.IndexOf((byte)0);
            if (nul >= 0)
                span = span.Slice(0, nul);

            try
            {
                value = StrictUtf8.GetString(span);
            }
            catch (DecoderFallbackException)
            {
                value = DcpMacRoman.Decode(span);
                AddDiagnostic($"标签 {tag}：非严格 UTF-8 字节按 MacRoman 兼容解码");
            }
            return true;
        }

        private bool TryReadUInt32Scalar(ushort type, uint count, int offset, ushort tag, out uint value)
        {
            value = 0;
            if (!IsNumericType(type) || count < 1)
            {
                NoteIgnored(tag, "数值标量类型或 count 不匹配，已忽略");
                return false;
            }

            EnsureBytes(offset, (ulong)TypeSize(type));
            double raw = ReadNumericElement(type, offset);
            if (double.IsNaN(raw))
                throw Invalid($"标签 {tag} 数值标量为 NaN。");

            double rounded = Math.Round(raw, MidpointRounding.AwayFromZero);
            if (rounded < 0.0)
            {
                NoteIgnored(tag, "数值标量为负，已忽略");
                return false;
            }

            value = rounded >= uint.MaxValue || double.IsPositiveInfinity(rounded) ? uint.MaxValue : (uint)rounded;
            return true;
        }

        private void ParseColorMatrix1(ushort type, uint count, int offset)
        {
            if (!TryValidateMatrixShape(type, count, 50721, out int rows))
                return;
            EnsureBytes(offset, (ulong)count * (ulong)TypeSize(type));
            EnsureBytes(offset, (ulong)count * (ulong)TypeSize(type));
            var slot = BuildColorMatrixSlot(type, count, offset, rows);
            _cm1 = slot;
            if (_colorPlanes == 0)
                _colorPlanes = rows;
        }

        private void ParseColorMatrix2(ushort type, uint count, int offset)
        {
            if (!TryValidateMatrixShape(type, count, 50722, out int rows))
                return;
            EnsureBytes(offset, (ulong)count * (ulong)TypeSize(type));
            var slot = BuildColorMatrixSlot(type, count, offset, rows);
            if (_colorPlanes == 0)
            {
                _cm1 = slot;
                _colorPlanes = rows;
            }
            else
            {
                _cm2 = slot;
            }
        }

        private void ParseColorMatrix3(ushort type, uint count, int offset)
        {
            if (!TryValidateMatrixShape(type, count, 52531, out int rows))
                return;
            EnsureBytes(offset, (ulong)count * (ulong)TypeSize(type));
            var slot = BuildColorMatrixSlot(type, count, offset, rows);
            _cm3 = slot;
            if (_colorPlanes == 0)
                _colorPlanes = rows;
        }

        private bool TryValidateMatrixShape(ushort type, uint count, ushort tag, out int rows)
        {
            rows = 0;
            if (!IsNumericType(type) || count == 0 || count % 3 != 0)
            {
                NoteIgnored(tag, "矩阵类型或 count 非 3 的倍数，已忽略");
                return false;
            }

            ulong r = count / 3UL;
            if (_colorPlanes != 0)
            {
                if (count != (uint)(_colorPlanes * 3))
                {
                    NoteIgnored(tag, "矩阵 count 与已固定的 ColorPlanes 不一致，已忽略");
                    return false;
                }
            }
            else if (r < 1UL || r > 4UL)
            {
                NoteIgnored(tag, "ColorPlanes 超出 0..4 有效范围，矩阵已忽略");
                return false;
            }

            rows = (int)r;
            return true;
        }

        private MatrixSlot BuildColorMatrixSlot(ushort type, uint count, int offset, int rows)
        {
            var values = new double[count];
            int typeSize = TypeSize(type);
            for (uint i = 0; i < count; i++)
            {
                double v = ReadNumericElement(type, offset + (int)i * typeSize);
                if (!double.IsFinite(v))
                    throw Invalid("ColorMatrix 包含非有限浮点元素。");
                values[i] = v;
            }

            double wx = D50X / D50Y;
            double wy = 1.0;
            double wz = (1.0 - D50X - D50Y) / D50Y;

            double maxCoordinate = double.NegativeInfinity;
            for (int r = 0; r < rows; r++)
            {
                double mw = values[3 * r] * wx + values[3 * r + 1] * wy + values[3 * r + 2] * wz;
                if (mw > maxCoordinate)
                    maxCoordinate = mw;
            }

            if (maxCoordinate > 0.0 && (maxCoordinate < 0.99 || maxCoordinate > 1.01))
            {
                double scale = 1.0 / maxCoordinate;
                for (int i = 0; i < values.Length; i++)
                    values[i] *= scale;
            }

            return new MatrixSlot(rows, QuantizeMatrix(values));
        }

        private int[] ParseRawMatrix(ushort type, uint count, int offset, ushort tag)
        {
            EnsureBytes(offset, (ulong)count * (ulong)TypeSize(type));
            var values = new double[count];
            int typeSize = TypeSize(type);
            for (uint i = 0; i < count; i++)
            {
                double v = ReadNumericElement(type, offset + (int)i * typeSize);
                if (!double.IsFinite(v))
                    throw Invalid($"标签 {tag} 矩阵包含非有限浮点元素。");
                values[i] = v;
            }
            return QuantizeMatrix(values);
        }

        private int[] QuantizeMatrix(double[] values)
        {
            var result = new int[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                double q = Math.Round(values[i] * 10000.0, MidpointRounding.AwayFromZero);
                if (!double.IsFinite(q) || q < int.MinValue || q > int.MaxValue)
                    throw Invalid("矩阵量化到 10000 后超出 int32 范围。");
                result[i] = (int)q;
            }
            return result;
        }

        private void ParseForwardMatrix(ushort type, uint count, int offset, int index)
        {
            if (!IsNumericType(type) || _colorPlanes <= 0 || count != (uint)(_colorPlanes * 3))
            {
                NoteIgnored((ushort)(index == 1 ? 50964 : index == 2 ? 50965 : 52532), "ForwardMatrix 类型或维度与 ColorPlanes 不匹配，已忽略");
                return;
            }

            var nums = ParseRawMatrix(type, count, offset, (ushort)(index == 1 ? 50964 : index == 2 ? 50965 : 52532));
            switch (index)
            {
                case 1: _fm1 = nums; break;
                case 2: _fm2 = nums; break;
                default: _fm3 = nums; break;
            }
        }

        private void ParseReductionMatrix(ushort type, uint count, int offset, int index)
        {
            if (!IsNumericType(type) || _colorPlanes <= 3 || count != (uint)(_colorPlanes * 3))
            {
                NoteIgnored((ushort)(index == 1 ? 50725 : index == 2 ? 50726 : 52538), "ReductionMatrix 类型或维度不满足 ColorPlanes>3 约束，已忽略");
                return;
            }

            var nums = ParseRawMatrix(type, count, offset, (ushort)(index == 1 ? 50725 : index == 2 ? 50726 : 52538));
            switch (index)
            {
                case 1: _rm1 = nums; break;
                case 2: _rm2 = nums; break;
                default: _rm3 = nums; break;
            }
        }

        private void ParseHueSatMapDims(ushort type, uint count, int offset)
        {
            if (!IsNumericType(type) || count < 3)
            {
                NoteIgnored(50937, "ProfileHueSatMapDims 类型或 count 不匹配，已忽略");
                return;
            }
            int typeSize = TypeSize(type);
            EnsureBytes(offset, (ulong)(3 * typeSize));
            long h = ReadDimensionValue(type, offset, typeSize);
            long s = ReadDimensionValue(type, offset + typeSize, typeSize);
            long v = ReadDimensionValue(type, offset + 2 * typeSize, typeSize);
            _hsmDims = (h, s, v);
            _hsmDimsValid = IsTableDimsValid(h, s, v);
        }

        private long ReadDimensionValue(ushort type, int elementOffset, int typeSize)
        {
            double raw = ReadNumericElement(type, elementOffset);
            if (!double.IsFinite(raw))
                return long.MinValue;
            double rounded = Math.Round(raw, MidpointRounding.AwayFromZero);
            if (rounded < 0.0 || rounded > int.MaxValue)
                return long.MinValue;
            return (long)rounded;
        }

        private static bool IsTableDimsValid(long h, long s, long v)
            => h > 0 && s > 1 && v > 0 && h <= int.MaxValue && s <= int.MaxValue && v <= int.MaxValue;

        private void ParseLookTableDims(ushort type, uint count, int offset)
        {
            if (!IsNumericType(type) || count < 2)
            {
                NoteIgnored(50981, "ProfileLookTableDims 类型或 count 不匹配，已忽略");
                return;
            }
            int typeSize = TypeSize(type);
            EnsureBytes(offset, (ulong)((count == 2 ? 2 : 3) * typeSize));
            long h = ReadDimensionValue(type, offset, typeSize);
            long s = ReadDimensionValue(type, offset + typeSize, typeSize);
            long v = count == 2 ? 1 : ReadDimensionValue(type, offset + 2 * typeSize, typeSize);
            _lookDims = (h, s, v);
            _lookDimsValid = IsTableDimsValid(h, s, v);
        }

        private void ParseTableData(ushort type, uint count, int offset, bool isLook, int slotIndex)
        {
            ushort dimTag = (ushort)(isLook ? 50981 : 50937);
            if (type != 11)
            {
                NoteIgnored((ushort)(isLook ? 50982 : 50938), "表数据类型非 FLOAT，已忽略");
                return;
            }

            var dims = isLook ? _lookDims : _hsmDims;
            bool dimsValid = isLook ? _lookDimsValid : _hsmDimsValid;
            if (!dimsValid)
            {
                NoteIgnored(dimTag, "表数据对应的 dims 当前无效，已忽略");
                return;
            }

            ulong fullCount = 0;
            ulong omitCount = 0;
            bool hasFull = TryMulU64((ulong)dims.H, (ulong)dims.S, out ulong hs)
                && TryMulU64(hs, (ulong)dims.V, out ulong hsv)
                && TryMulU64(hsv, 3UL, out fullCount);
            bool hasOmit = hasFull
                && TryMulU64((ulong)dims.H, (ulong)(dims.S - 1), out ulong hsMinus)
                && TryMulU64(hsMinus, (ulong)dims.V, out ulong hsvm)
                && TryMulU64(hsvm, 3UL, out omitCount);

            bool isFull = hasFull && fullCount == count;
            bool isOmit = hasOmit && omitCount == count;
            if (!isFull && !isOmit)
            {
                NoteIgnored((ushort)(isLook ? 50982 : 50938), "表数据 count 与 dims 不匹配，已忽略");
                return;
            }

            EnsureBytes(offset, (ulong)count * 4UL);

            ulong expandedFloatCount = fullCount;
            if (expandedFloatCount > (ulong)int.MaxValue || expandedFloatCount > (ulong)_data.Length)
                throw Invalid("表数据展开后的元素数量超出安全边界。");

            int hInt = (int)dims.H;
            int sInt = (int)dims.S;
            int vInt = (int)dims.V;
            int inputFloatCount = (int)count;
            var inputBits = new uint[inputFloatCount];
            for (int i = 0; i < inputFloatCount; i++)
                inputBits[i] = ReadU32(offset + 4 * i);

            var expanded = new uint[(int)expandedFloatCount];
            int outIndex = 0;
            for (int v = 0; v < vInt; v++)
            {
                for (int h = 0; h < hInt; h++)
                {
                    if (isFull)
                    {
                        for (int s = 0; s < sInt; s++)
                        {
                            int src = ((v * hInt + h) * sInt + s) * 3;
                            expanded[outIndex++] = inputBits[src];
                            expanded[outIndex++] = inputBits[src + 1];
                            expanded[outIndex++] = s == 0 ? OneFloatBits : inputBits[src + 2];
                        }
                    }
                    else
                    {
                        int sat1Base = (v * hInt + h) * (sInt - 1) * 3;
                        expanded[outIndex++] = inputBits[sat1Base];
                        expanded[outIndex++] = inputBits[sat1Base + 1];
                        expanded[outIndex++] = OneFloatBits;
                        for (int s = 1; s < sInt; s++)
                        {
                            int src = sat1Base + (s - 1) * 3;
                            expanded[outIndex++] = inputBits[src];
                            expanded[outIndex++] = inputBits[src + 1];
                            expanded[outIndex++] = inputBits[src + 2];
                        }
                    }
                }
            }

            var slot = new TableSlot(hInt, sInt, vInt, expanded);
            if (isLook)
            {
                _lookTable = slot;
            }
            else if (slotIndex == 1)
            {
                _hsm1 = slot;
            }
            else if (slotIndex == 2)
            {
                _hsm2 = slot;
            }
            else
            {
                _hsm3 = slot;
            }
        }

        private void ParseToneCurve(ushort type, uint count, int offset)
        {
            if (type != 11 || count < 4 || (count & 1u) != 0)
            {
                NoteIgnored(50940, "ProfileToneCurve 类型或 count 不匹配，已忽略");
                return;
            }
            if (count > ToneCurveMaxElements)
                throw Invalid("ProfileToneCurve 点数超过 8192 上限。");
            EnsureBytes(offset, (ulong)count * 4UL);

            int floatCount = (int)count;
            var bits = new uint[floatCount];
            for (int i = 0; i < floatCount; i++)
                bits[i] = ReadU32(offset + 4 * i);

            float prevX = 0f;
            bool valid = true;
            for (int p = 0; p < floatCount; p += 2)
            {
                float x = BitConverter.UInt32BitsToSingle(bits[p]);
                float y = BitConverter.UInt32BitsToSingle(bits[p + 1]);
                if (x < 0f || x > 1f || y < 0f || y > 1f || (p > 0 && x <= prevX))
                {
                    valid = false;
                    break;
                }
                prevX = x;
            }

            _toneCurveBits = valid ? bits : null;
        }

        private void ParseBaselineExposureOffset(ushort type, uint count, int offset)
        {
            if (!IsNumericType(type) || count < 1)
            {
                NoteIgnored(51109, "BaselineExposureOffset 类型或 count 不匹配，已忽略");
                return;
            }

            EnsureBytes(offset, (ulong)TypeSize(type));
            double value = ReadNumericElement(type, offset);
            if (!double.IsFinite(value) || Math.Abs(value) >= ExposureOffsetAbsLimit)
                throw Invalid("BaselineExposureOffset 非有限值或超出量化安全范围。");

            double rationalNumerator = Math.Round(value * 10000.0, MidpointRounding.AwayFromZero);
            double rationalValue = rationalNumerator / 10000.0;
            double quantized = Math.Round(rationalValue * 100.0, MidpointRounding.AwayFromZero) / 100.0;
            _baselineExposureOffset = quantized == 0.0 ? 0.0 : quantized;
        }

        private byte[] ParseGainTableMap2(uint count, int offset, ulong byteLength)
        {
            if (count < 80)
                throw Invalid("ProfileGainTableMap2 数据长度不足 80 字节头部。");
            EnsureBytes(offset, 80UL);

            uint mapPointsV = ReadU32(offset);
            uint mapPointsH = ReadU32(offset + 4);
            ulong spacingVBits = ReadU64(offset + 8);
            ulong spacingHBits = ReadU64(offset + 16);
            ulong originVBits = ReadU64(offset + 24);
            ulong originHBits = ReadU64(offset + 32);
            uint mapPointsN = ReadU32(offset + 40);
            var weightBits = new uint[5];
            for (int i = 0; i < 5; i++)
                weightBits[i] = ReadU32(offset + 44 + 4 * i);

            uint dataType = ReadU32(offset + 64);
            uint gammaBits = ReadU32(offset + 68);
            uint gainMinBits = ReadU32(offset + 72);
            uint gainMaxBits = ReadU32(offset + 76);

            if (dataType == 2)
                throw new DcpFingerprintException(DcpFingerprintErrorKind.Unsupported, "ProfileGainTableMap2 dataType=2（float16）不受支持。");
            if (dataType is not (0 or 1 or 3))
                throw Invalid($"ProfileGainTableMap2 非法 dataType={dataType}。");

            float gamma = BitConverter.UInt32BitsToSingle(gammaBits);
            float gainMin = BitConverter.UInt32BitsToSingle(gainMinBits);
            float gainMax = BitConverter.UInt32BitsToSingle(gainMaxBits);

            if (!(gamma >= GainGammaMin && gamma <= GainGammaMax))
                throw Invalid("ProfileGainTableMap2 gamma 超出 [0.125, 8] 或非法。");
            if (mapPointsV == 0 || mapPointsH == 0 || mapPointsN == 0)
                throw Invalid("ProfileGainTableMap2 几何参数 V/H/N 必须为正。");

            if (!(gainMin >= GainValueMin))
                throw Invalid("ProfileGainTableMap2 gainMin 低于下限或为 NaN。");
            if (dataType != 3 && !(gainMin <= GainIntegerMinMax))
                throw Invalid("ProfileGainTableMap2 整数类型的 gainMin 高于 4096。");
            if (!(gainMax <= GainValueMax))
                throw Invalid("ProfileGainTableMap2 gainMax 高于 4096 或为 NaN。");

            ulong sampleCount = 0;
            ulong expectedSize = 0;
            ulong bytesPerSample = dataType == 0 ? 1UL : dataType == 1 ? 2UL : 4UL;
            if (!TryMulU64(mapPointsV, mapPointsH, out sampleCount)
                || !TryMulU64(sampleCount, mapPointsN, out sampleCount)
                || !TryMulU64(sampleCount, bytesPerSample, out ulong sampleBytes)
                || sampleBytes > ulong.MaxValue - 80UL)
                throw Invalid("ProfileGainTableMap2 几何尺寸乘法溢出。");
            expectedSize = 80UL + sampleBytes;
            if ((ulong)count < expectedSize || expectedSize > byteLength)
                throw Invalid("ProfileGainTableMap2 数据条目数量或字节数不足。");
            EnsureBytes(offset, expectedSize);

            if (dataType == 3)
            {
                int samples = (int)sampleCount;
                int sampleOffset = offset + 80;
                for (int i = 0; i < samples; i++)
                {
                    float s = BitConverter.UInt32BitsToSingle(ReadU32(sampleOffset + 4 * i));
                    if (!(s >= GainValueMin && s <= GainValueMax))
                        throw Invalid("ProfileGainTableMap2 float32 增益采样超出允许范围或含 NaN。");
                }
            }

            var inner = new LeBufferWriter();
            inner.WriteUInt32(mapPointsV);
            inner.WriteUInt32(mapPointsH);
            inner.WriteUInt64(mapPointsV == 1 ? 0x3FF0000000000000UL : spacingVBits);
            inner.WriteUInt64(mapPointsH == 1 ? 0x3FF0000000000000UL : spacingHBits);
            inner.WriteUInt64(mapPointsV == 1 ? 0UL : originVBits);
            inner.WriteUInt64(mapPointsH == 1 ? 0UL : originHBits);
            inner.WriteUInt32(mapPointsN);
            for (int i = 0; i < 5; i++)
                inner.WriteUInt32(weightBits[i]);

            bool v1Compatible = gamma == 1.0f && dataType == 3;
            if (!v1Compatible)
            {
                inner.WriteUInt32(dataType);
                inner.WriteUInt32(gammaBits);
                inner.WriteUInt32(gainMinBits);
                inner.WriteUInt32(gainMaxBits);
            }

            if (dataType == 0)
            {
                inner.WriteBytes(_data.AsSpan(offset + 80, (int)sampleCount));
            }
            else if (dataType == 1)
            {
                int sampleOffset = offset + 80;
                for (int i = 0; i < (int)sampleCount; i++)
                    inner.WriteUInt16(ReadU16(sampleOffset + 2 * i));
            }
            else
            {
                int sampleOffset = offset + 80;
                for (int i = 0; i < (int)sampleCount; i++)
                    inner.WriteUInt32(ReadU32(sampleOffset + 4 * i));
            }

            return MD5.HashData(inner.WrittenSpan);
        }

        private void ParseProfileDynamicRange(int offset)
        {
            EnsureBytes(offset, 8UL);
            ushort version = ReadU16(offset);
            if (version != 1)
                throw Invalid($"ProfileDynamicRange 内部 version={version} 不受支持（期望 1）。");
            _hdrPresent = true;
            _hdrDynamicRange = ReadU16(offset + 2);
            _hdrHintBits = ReadU32(offset + 4);
        }

        private void ValidateIlluminantData(ushort type, uint count, int offset, ushort tag)
        {
            if (type != 7 || count == 0)
                return;

            EnsureBytes(offset, 2UL);
            ushort dataType = ReadU16(offset);
            if (dataType == 0)
            {
                if (count < 18)
                    throw Invalid($"IlluminantData（标签 {tag}）xy 坐标格式长度不足 18 字节。");
                EnsureBytes(offset, 18UL);
                return;
            }

            if (dataType == 1)
            {
                if (count < 22)
                    throw Invalid($"IlluminantData（标签 {tag}）光谱格式头部不足 22 字节。");
                EnsureBytes(offset, 22UL);
                uint numLambda = ReadU32(offset + 2);
                ulong needed = 22UL + (ulong)numLambda * 8UL;
                if (numLambda < 2 || (ulong)count < needed)
                    throw Invalid($"IlluminantData（标签 {tag}）NumLambda 或长度不合法。");
                EnsureBytes(offset, needed);
                return;
            }

            throw Invalid($"IlluminantData（标签 {tag}）非法内部类型 {dataType}。");
        }

        private void EnsureBytes(int offset, ulong byteCount)
        {
            if (offset < 0 || (ulong)offset + byteCount > (ulong)_data.Length)
                throw Invalid("标签数据读取范围超出文件边界（截断）。");
        }

        private static bool TryMulU64(ulong a, ulong b, out ulong result)
        {
            if (a != 0 && b > ulong.MaxValue / a)
            {
                result = 0;
                return false;
            }
            result = a * b;
            return true;
        }

        private void BuildHashes(out string full, out string render)
        {
            var fw = new LeBufferWriter();
            var rw = new LeBufferWriter();

            void WriteShared(Action<LeBufferWriter> write)
            {
                write(fw);
                write(rw);
            }

            bool hasMainBlock = _cm1 is { Rows: > 1 };
            bool branch2Valid = hasMainBlock && _cm2 is not null && _cm1 is not null
                && _cm2.ElementCount == _cm1.ElementCount;
            bool branch3Valid = branch2Valid && _cm3 is not null && _cm1 is not null
                && _cm3.ElementCount == _cm1.ElementCount;

            if (hasMainBlock && _cm1 is not null)
            {
                WriteShared(w =>
                {
                    w.WriteUInt16(_cal1);
                    WriteRationals(w, _cm1.Numerators);
                });

                if (_fm1 is { } fm1)
                    WriteShared(w => WriteRationals(w, fm1));
                if (_rm1 is { } rm1 && _colorPlanes > 3)
                    WriteShared(w => WriteRationals(w, rm1));

                if (branch2Valid && _cm2 is not null)
                {
                    WriteShared(w =>
                    {
                        w.WriteUInt16(_cal2);
                        WriteRationals(w, _cm2.Numerators);
                    });
                    if (_fm2 is { } fm2)
                        WriteShared(w => WriteRationals(w, fm2));
                    if (_rm2 is { } rm2)
                        WriteShared(w => WriteRationals(w, rm2));
                }

                if (branch3Valid && _cm3 is not null)
                {
                    WriteShared(w =>
                    {
                        w.WriteUInt16(_cal3);
                        WriteRationals(w, _cm3.Numerators);
                    });
                    if (_fm3 is { } fm3)
                        WriteShared(w => WriteRationals(w, fm3));
                    if (_rm3 is { } rm3)
                        WriteShared(w => WriteRationals(w, rm3));
                }

                fw.WriteBytes(Utf8NoBom.GetBytes(_name));
                fw.WriteBytes(Utf8NoBom.GetBytes(_groupName));

                WriteShared(w => w.WriteBytes(Utf8NoBom.GetBytes(_calibrationSignature)));

                fw.WriteUInt32(_embedPolicy);

                fw.WriteBytes(Utf8NoBom.GetBytes(_copyright));

                int includedHsmCount = 0;
                if (_hsm1 is not null)
                {
                    WriteShared(w => WriteTableSlot(w, _hsm1));
                    includedHsmCount++;
                }
                if (branch2Valid && _hsm2 is not null)
                {
                    WriteShared(w => WriteTableSlot(w, _hsm2));
                    includedHsmCount++;
                }
                if (branch3Valid && _hsm3 is not null)
                {
                    WriteShared(w => WriteTableSlot(w, _hsm3));
                    includedHsmCount++;
                }
                if (includedHsmCount > 0 && _hsmEncoding != 0)
                    WriteShared(w => w.WriteUInt32(_hsmEncoding));

                if (_lookTable is { } look)
                {
                    WriteShared(w =>
                    {
                        WriteTableSlot(w, look);
                        if (_lookEncoding != 0)
                            w.WriteUInt32(_lookEncoding);
                    });
                }

                if (_baselineExposureOffset != 0.0)
                    WriteShared(w => w.WriteUInt64(unchecked((ulong)BitConverter.DoubleToInt64Bits(_baselineExposureOffset))));

                if (_defaultBlackRender != 0)
                    WriteShared(w => w.WriteUInt32(_defaultBlackRender));

                if (_toneCurveBits is { } curve)
                    WriteShared(w =>
                    {
                        foreach (uint bits in curve)
                            w.WriteUInt32(bits);
                    });

                if (_profileToneMethod != 0)
                    WriteShared(w => w.WriteUInt32(_profileToneMethod));
            }

            if (_pgtm2Digest is { } pgtmDigest)
                WriteShared(w => w.WriteBytes(pgtmDigest));

            if (_hdrPresent && _hdrDynamicRange != 0)
            {
                WriteShared(w =>
                {
                    w.WriteBytes("hdr"u8);
                    if (BitConverter.UInt32BitsToSingle(_hdrHintBits) != 1.0f)
                        w.WriteUInt32(_hdrHintBits);
                });
            }

            full = Convert.ToHexString(MD5.HashData(fw.WrittenSpan));
            render = Convert.ToHexString(MD5.HashData(rw.WrittenSpan));
        }

        private static void WriteRationals(LeBufferWriter writer, int[] numerators)
        {
            foreach (int num in numerators)
            {
                writer.WriteInt32(num);
                writer.WriteInt32(10000);
            }
        }

        private static void WriteTableSlot(LeBufferWriter writer, TableSlot slot)
        {
            writer.WriteUInt32((uint)slot.Hue);
            writer.WriteUInt32((uint)slot.Sat);
            writer.WriteUInt32((uint)slot.Val);
            foreach (uint bits in slot.Bits)
                writer.WriteUInt32(bits);
        }

        private void NoteIgnored(ushort tag, string reason)
        {
            if (tag != 0)
                AddDiagnostic($"标签 {tag}：{reason}");
        }

        private void AddDiagnostic(string message)
        {
            const int maxMessages = 64;
            if (_diagnostics.Count < maxMessages)
                _diagnostics.Add(message);
            else if (_diagnostics.Count == maxMessages)
                _diagnostics.Add("其余非致命诊断已省略。");
        }

        private static DcpFingerprintException Invalid(string message)
            => new(DcpFingerprintErrorKind.InvalidData, message);
    }
}

public sealed class DcpProfileDigestComputer : IDcpProfileFingerprint
{
    public DcpProfileFingerprint Compute(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = DcpProfileDigest.Compute(content.Span);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
