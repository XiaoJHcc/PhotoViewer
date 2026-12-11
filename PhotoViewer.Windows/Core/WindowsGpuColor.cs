using System;
using System.Buffers.Binary;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Imaging;
using SkiaSharp;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// 8 位/浮点源像素在 D3D11 上线性化到线性 scRGB 的着色器契约。
/// <list type="bullet">
/// <item><see cref="PassthroughLinearF16"/>:像素已是线性 RGBA16F,直接输出,保留负值与大于一的分量。</item>
/// <item><see cref="HardwareSrgbAndMatrix"/>:<c>_SRGB</c> 纹理由硬件做 EOTF,矩阵把源线性原色映射到线性 scRGB。</item>
/// <item><see cref="UnormTrcAndMatrix"/>:UNORM 纹理,着色器按 7 参数曲线做 EOTF,再乘同一个矩阵。</item>
/// </list>
/// 只描述能在 GPU 上无损完成的转换:源必须是数值 TRC 与矩阵原色;LUT 描述的 ICC 不可用,
/// 由调用方回退 CPU <see cref="ColorEngine.ToScRgb16"/>。
/// </summary>
internal readonly struct WindowsGpuColorTransform
{
    /// <summary>线性 RGBA16F 直通。</summary>
    internal const int PassthroughLinearF16 = 0;

    /// <summary>8 位编码值由 <c>_SRGB</c> 硬件 EOTF 线性化。</summary>
    internal const int HardwareSrgbAndMatrix = 1;

    /// <summary>8 位编码值由着色器按 7 参数曲线线性化。</summary>
    internal const int UnormTrcAndMatrix = 2;

    internal WindowsGpuColorTransform(int mode,
        float m00, float m01, float m02,
        float m10, float m11, float m12,
        float m20, float m21, float m22,
        float g, float a, float b, float c, float d, float e, float f)
    {
        Mode = mode;
        M00 = m00;
        M01 = m01;
        M02 = m02;
        M10 = m10;
        M11 = m11;
        M12 = m12;
        M20 = m20;
        M21 = m21;
        M22 = m22;
        G = g;
        A = a;
        B = b;
        C = c;
        D = d;
        E = e;
        F = f;
    }

    /// <summary>着色器采样/线性化模式。</summary>
    internal int Mode { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 1 行第 1 列。</summary>
    internal float M00 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 1 行第 2 列。</summary>
    internal float M01 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 1 行第 3 列。</summary>
    internal float M02 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 2 行第 1 列。</summary>
    internal float M10 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 2 行第 2 列。</summary>
    internal float M11 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 2 行第 3 列。</summary>
    internal float M12 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 3 行第 1 列。</summary>
    internal float M20 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 3 行第 2 列。</summary>
    internal float M21 { get; }

    /// <summary>源线性 RGB → 线性 scRGB 矩阵第 3 行第 3 列。</summary>
    internal float M22 { get; }

    /// <summary>ICC 参数化曲线指数 G。</summary>
    internal float G { get; }

    /// <summary>ICC 参数化曲线斜率系数 A。</summary>
    internal float A { get; }

    /// <summary>ICC 参数化曲线偏置 B。</summary>
    internal float B { get; }

    /// <summary>ICC 参数化曲线低段斜率 C。</summary>
    internal float C { get; }

    /// <summary>ICC 参数化曲线分段点 D。</summary>
    internal float D { get; }

    /// <summary>ICC 参数化曲线高段偏置 E。</summary>
    internal float E { get; }

    /// <summary>ICC 参数化曲线低段偏置 F。</summary>
    internal float F { get; }
}

/// <summary>
/// 把源色彩标签翻译成 D3D11 纹理格式与着色器线性化契约。
/// </summary>
internal static class WindowsGpuColor
{
    /// <summary>
    /// 描述给定色彩标签在 GPU 上的线性化方式。
    /// </summary>
    /// <param name="colorSpace">源像素色彩标签。</param>
    /// <param name="iccProfile">ICC 标签携带的 profile;其余标签忽略。</param>
    /// <param name="transform">可在线性化时的着色器契约。</param>
    /// <returns>能在 GPU 上无损线性化时为 true。</returns>
    internal static bool TryDescribe(ImageColorSpace colorSpace, ReadOnlyMemory<byte> iccProfile,
        out WindowsGpuColorTransform transform)
    {
        switch (colorSpace)
        {
            case ImageColorSpace.LinearSrgb:
                transform = Passthrough();
                return true;
            case ImageColorSpace.Srgb:
            case ImageColorSpace.Legacy:
                transform = Identity(WindowsGpuColorTransform.HardwareSrgbAndMatrix);
                return true;
            case ImageColorSpace.DisplayP3:
                // Display P3 与 sRGB 共用完全一致的 EOTF,可以走硬件 _SRGB 纹理。
                return TryFromXyz(SKColorSpaceXyz.DisplayP3.Values, WindowsGpuColorTransform.HardwareSrgbAndMatrix,
                    null, out transform);
            case ImageColorSpace.AdobeRgb:
                return TryFromXyz(SKColorSpaceXyz.AdobeRgb.Values, WindowsGpuColorTransform.UnormTrcAndMatrix,
                    new SKColorSpaceTransferFn(563f / 256f, 1, 0, 0, 0, 0, 0), out transform);
            case ImageColorSpace.Icc:
                return TryFromIcc(iccProfile, out transform);
            default:
                transform = default;
                return false;
        }
    }

    /// <summary>给定色彩标签能否由 GPU 着色器线性化(判定口径同 <see cref="TryDescribe"/>)。</summary>
    /// <param name="colorSpace">源像素色彩标签。</param>
    /// <param name="iccProfile">ICC 标签携带的 profile。</param>
    /// <returns>可在线性化时为 true。</returns>
    internal static bool CanLinearizeOnGpu(ImageColorSpace colorSpace, ReadOnlyMemory<byte> iccProfile)
        => TryDescribe(colorSpace, iccProfile, out _);

    /// <summary>线性 F16 直通:单位矩阵,TRC 参数不参与。</summary>
    private static WindowsGpuColorTransform Passthrough()
        => new(WindowsGpuColorTransform.PassthroughLinearF16,
            1, 0, 0,
            0, 1, 0,
            0, 0, 1,
            1, 1, 0, 0, 0, 0, 0);

    /// <summary>原色与 sRGB 一致的 8 位源:单位矩阵。</summary>
    private static WindowsGpuColorTransform Identity(int mode)
        => new(mode,
            1, 0, 0,
            0, 1, 0,
            0, 0, 1,
            1, 1, 0, 0, 0, 0, 0);

    /// <summary>用双精度计算 <c>Invert3x3(SKColorSpaceXyz.Srgb) × xyz</c> 并组装契约。</summary>
    private static bool TryFromXyz(float[]? xyz, int mode, SKColorSpaceTransferFn? transferFunction,
        out WindowsGpuColorTransform transform)
    {
        transform = default;
        if (!TryBuildMatrix(xyz, out var m)) return false;

        var fn = transferFunction ?? SKColorSpaceTransferFn.Srgb;
        transform = new WindowsGpuColorTransform(mode,
            (float)m[0], (float)m[1], (float)m[2],
            (float)m[3], (float)m[4], (float)m[5],
            (float)m[6], (float)m[7], (float)m[8],
            fn.G, fn.A, fn.B, fn.C, fn.D, fn.E, fn.F);
        return true;
    }

    /// <summary>
    /// 严格校验 ICC 后由 Skia 解析出数值 TRC 与 RGB→XYZ 矩阵,再组装契约。
    /// 头/tag 表不是矩阵 + TRC、含 LUT 标签、任一通道采样曲线与数值 TRC 的最大误差超过 0.001、
    /// 或 Skia 给不出数值 TRC 与矩阵时一律返回 false。
    /// </summary>
    private static bool TryFromIcc(ReadOnlyMemory<byte> iccProfile, out WindowsGpuColorTransform transform)
    {
        transform = default;
        if (iccProfile.IsEmpty) return false;

        var profile = iccProfile.Span;
        if (!TryValidateMatrixTrcProfile(profile, out var trcOffsets, out var trcLengths)) return false;

        SKColorSpace? space = null;
        try
        {
            space = SKColorSpace.CreateIcc(profile);
            if (space == null || !space.IsNumericalTransferFunction) return false;
            if (!space.GetNumericalTransferFunction(out var fn)) return false;
            if (!space.ToColorSpaceXyz(out var xyz)) return false;
            if (!AllTrcsMatchNumerical(profile, trcOffsets, trcLengths, fn)) return false;

            int mode = NearlyEquals(fn, SKColorSpaceTransferFn.Srgb)
                ? WindowsGpuColorTransform.HardwareSrgbAndMatrix
                : WindowsGpuColorTransform.UnormTrcAndMatrix;
            return TryFromXyz(xyz.Values, mode, fn, out transform);
        }
        catch (Exception)
        {
            // ICC 解析失败就是不可用:交给 CPU 色彩转换,不在渲染层猜。
            return false;
        }
        finally
        {
            space?.Dispose();
        }
    }

    /// <summary>把 RGB→XYZ 矩阵换算成源线性原色 → 线性 scRGB 的矩阵(双精度计算)。</summary>
    private static bool TryBuildMatrix(float[]? xyz, out double[] matrix)
    {
        matrix = [];
        if (xyz is not { Length: 9 } || SrgbInverse.Value is not { } inverse) return false;

        var result = new double[9];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                double sum = 0;
                for (int k = 0; k < 3; k++) sum += inverse[row * 3 + k] * xyz[k * 3 + column];
                if (!double.IsFinite(sum)) return false;
                result[row * 3 + column] = sum;
            }
        }

        matrix = result;
        return true;
    }

    /// <summary>sRGB D50 适配 RGB→XYZ 矩阵的逆;取不到数值矩阵时为 null。</summary>
    private static readonly Lazy<double[]?> SrgbInverse = new(
        () => Invert3x3(SKColorSpaceXyz.Srgb.Values), System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>求 3×3 行优先矩阵的逆(双精度);不可逆时返回 null。</summary>
    private static double[]? Invert3x3(float[]? matrix)
    {
        if (matrix is not { Length: 9 }) return null;

        double a = matrix[0], b = matrix[1], c = matrix[2];
        double d = matrix[3], e = matrix[4], f = matrix[5];
        double g = matrix[6], h = matrix[7], i = matrix[8];
        double determinant = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-12) return null;

        double scale = 1 / determinant;
        return
        [
            (e * i - f * h) * scale, (c * h - b * i) * scale, (b * f - c * e) * scale,
            (f * g - d * i) * scale, (a * i - c * g) * scale, (c * d - a * f) * scale,
            (d * h - e * g) * scale, (b * g - a * h) * scale, (a * e - b * d) * scale,
        ];
    }

    /// <summary>两组 TRC 参数是否在 1e-4 内一致(用于判定能否走硬件 sRGB EOTF)。</summary>
    private static bool NearlyEquals(SKColorSpaceTransferFn left, SKColorSpaceTransferFn right)
    {
        const float tolerance = 1e-4f;
        return Math.Abs(left.G - right.G) <= tolerance
            && Math.Abs(left.A - right.A) <= tolerance
            && Math.Abs(left.B - right.B) <= tolerance
            && Math.Abs(left.C - right.C) <= tolerance
            && Math.Abs(left.D - right.D) <= tolerance
            && Math.Abs(left.E - right.E) <= tolerance
            && Math.Abs(left.F - right.F) <= tolerance;
    }

    // ===== ICC 矩阵 + TRC 的字节级严格校验 =====

    /// <summary>ICC 头 + tag 表起点。</summary>
    private const int TagTableOffset = 132;

    /// <summary>XYZ 类 tag 的最小长度(签名 + 保留 + 3 个 s15Fixed16)。</summary>
    private const int XyzTagMinimum = 20;

    /// <summary>曲线类 tag 的最小长度(签名 + 保留 + 计数/函数类型)。</summary>
    private const int CurveTagMinimum = 12;

    /// <summary>参数曲线 tag 的最小长度(还需一个函数类型字 + 至少一个参数)。</summary>
    private const int ParametricCurveTagMinimum = 14;

    private const uint AcspSignature = 0x61637370;          // 'acsp'
    private const uint RgbDataSpace = 0x52474220;           // 'RGB '
    private const uint XyzPcs = 0x58595A20;                 // 'XYZ '
    private const uint XyzTagType = 0x58595A20;             // 'XYZ '
    private const uint CurveTagType = 0x63757276;           // 'curv'
    private const uint ParametricCurveTagType = 0x70617261; // 'para'

    /// <summary>矩阵/TRC 描述必需的标签:前三项是基色 XYZ,后三项是各通道传递曲线。</summary>
    private static readonly uint[] MatrixTagSignatures =
    [
        Signature("rXYZ"), Signature("gXYZ"), Signature("bXYZ"),
        Signature("rTRC"), Signature("gTRC"), Signature("bTRC"),
    ];

    /// <summary>A2B/B2A/D2B/B2D 类查找表标签:出现任意一个就说明 profile 用 LUT 描述转换。</summary>
    private static readonly uint[] LutTagSignatures = BuildLutSignatures();

    /// <summary>
    /// 判定 profile 是否只由矩阵 + TRC 描述:acsp/RGB/XYZ 头、rXYZ/gXYZ/bXYZ 与 rTRC/gTRC/bTRC 齐备、
    /// 无任何 A2B/B2A/D2B/B2D 标签,且每个 TRC 是合法的 <c>para</c> 或 <c>curv</c> 标签。
    /// 采样曲线是否精确吻合数值 TRC 由 <see cref="AllTrcsMatchNumerical"/> 逐点复核。
    /// </summary>
    /// <param name="profile">ICC profile 字节。</param>
    /// <param name="trcOffsets">三个通道 TRC tag 在 profile 中的起始偏移。</param>
    /// <param name="trcLengths">三个通道 TRC tag 的长度。</param>
    /// <returns>满足结构条件时为 true。</returns>
    private static bool TryValidateMatrixTrcProfile(
        ReadOnlySpan<byte> profile,
        out (int R, int G, int B) trcOffsets,
        out (int R, int G, int B) trcLengths)
    {
        trcOffsets = default;
        trcLengths = default;
        if (profile.Length < TagTableOffset) return false;

        long declared = BinaryPrimitives.ReadUInt32BigEndian(profile);
        if (declared < TagTableOffset || declared > profile.Length) return false;

        int bound = (int)declared;
        if (ReadSignature(profile, 36) != AcspSignature
            || ReadSignature(profile, 16) != RgbDataSpace
            || ReadSignature(profile, 20) != XyzPcs)
        {
            return false;
        }

        long count = BinaryPrimitives.ReadUInt32BigEndian(profile.Slice(128, 4));
        if (count * 12 + TagTableOffset > bound) return false;

        Span<bool> found = stackalloc bool[6];
        Span<int> offsets = stackalloc int[3];
        Span<int> lengths = stackalloc int[3];
        for (long index = 0; index < count; index++)
        {
            int entry = TagTableOffset + (int)(index * 12);
            long offset = BinaryPrimitives.ReadUInt32BigEndian(profile.Slice(entry + 4, 4));
            long length = BinaryPrimitives.ReadUInt32BigEndian(profile.Slice(entry + 8, 4));
            if (length <= 0 || offset < TagTableOffset || offset + length > bound) return false;

            var signature = ReadSignature(profile, entry);
            if (Array.IndexOf(LutTagSignatures, signature) >= 0) return false;

            int required = Array.IndexOf(MatrixTagSignatures, signature);
            if (required < 0) continue;

            int dataOffset = (int)offset;
            int dataLength = (int)length;
            if (required < 3)
            {
                if (ReadSignature(profile, dataOffset) != XyzTagType || dataLength < XyzTagMinimum) return false;
            }
            else
            {
                var type = ReadSignature(profile, dataOffset);
                if (type == ParametricCurveTagType)
                {
                    if (dataLength < ParametricCurveTagMinimum) return false;
                    int functionType = BinaryPrimitives.ReadUInt16BigEndian(profile.Slice(dataOffset + 8, 2));
                    if (functionType > 4) return false;
                }
                else if (type == CurveTagType)
                {
                    if (dataLength < CurveTagMinimum) return false;
                    long samples = BinaryPrimitives.ReadUInt32BigEndian(profile.Slice(dataOffset + 8, 4));
                    if (samples > 65536 || dataLength < CurveTagMinimum + samples * 2) return false;
                }
                else
                {
                    return false;
                }

                offsets[required - 3] = dataOffset;
                lengths[required - 3] = dataLength;
            }

            found[required] = true;
        }

        for (int index = 0; index < found.Length; index++)
        {
            if (!found[index]) return false;
        }

        trcOffsets = (offsets[0], offsets[1], offsets[2]);
        trcLengths = (lengths[0], lengths[1], lengths[2]);
        return true;
    }

    /// <summary>
    /// 逐点复核三个通道的 TRC 与 <paramref name="fn"/> 完全一致:
    /// 三通道 tag 字节内容相同(不忽略分通道校色),且任意 <c>curv</c> 采样表与 7 参数曲线最大误差不超过 0.001。
    /// </summary>
    private static bool AllTrcsMatchNumerical(
        ReadOnlySpan<byte> profile,
        (int R, int G, int B) offsets,
        (int R, int G, int B) lengths,
        SKColorSpaceTransferFn fn)
    {
        var r = profile.Slice(offsets.R, lengths.R);
        var g = profile.Slice(offsets.G, lengths.G);
        var b = profile.Slice(offsets.B, lengths.B);
        if (!r.SequenceEqual(g) || !r.SequenceEqual(b)) return false;

        var type = ReadSignature(r, 0);
        if (type == ParametricCurveTagType) return true;
        if (type != CurveTagType) return false;

        const double maxError = 0.001;
        long samples = BinaryPrimitives.ReadUInt32BigEndian(r.Slice(8, 4));
        if (samples == 0)
        {
            return Math.Abs(EvalTransferFn(fn, 0.5) - 0.5) <= maxError
                && Math.Abs(EvalTransferFn(fn, 0.25) - 0.25) <= maxError;
        }

        if (samples == 1)
        {
            double gamma = BinaryPrimitives.ReadUInt16BigEndian(r.Slice(12, 2)) / 256.0;
            return Math.Abs(EvalTransferFn(fn, 0.25) - Math.Pow(0.25, gamma)) <= maxError
                && Math.Abs(EvalTransferFn(fn, 0.5) - Math.Pow(0.5, gamma)) <= maxError
                && Math.Abs(EvalTransferFn(fn, 0.75) - Math.Pow(0.75, gamma)) <= maxError;
        }

        for (int index = 0; index < samples; index++)
        {
            double x = index / (double)(samples - 1);
            double tableY = BinaryPrimitives.ReadUInt16BigEndian(r.Slice(12 + index * 2, 2)) / 65535.0;
            double curveY = EvalTransferFn(fn, x);
            if (Math.Abs(tableY - curveY) > maxError) return false;
        }

        return true;
    }

    private static double EvalTransferFn(SKColorSpaceTransferFn fn, double x)
        => x < fn.D
            ? fn.C * x + fn.F
            : Math.Pow(Math.Max(0.0, fn.A * x + fn.B), fn.G) + fn.E;

    private static uint[] BuildLutSignatures()
    {
        string[] prefixes = ["A2B", "B2A", "D2B", "B2D"];
        var result = new uint[prefixes.Length * 4];
        for (int index = 0; index < prefixes.Length; index++)
        {
            for (int digit = 0; digit < 4; digit++)
            {
                result[(index * 4) + digit] = Signature(prefixes[index] + (char)('0' + digit));
            }
        }

        return result;
    }

    private static uint Signature(string name)
        => ((uint)name[0] << 24) | ((uint)name[1] << 16) | ((uint)name[2] << 8) | name[3];

    private static uint ReadSignature(ReadOnlySpan<byte> bytes, int at)
        => BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(at, 4));
}
