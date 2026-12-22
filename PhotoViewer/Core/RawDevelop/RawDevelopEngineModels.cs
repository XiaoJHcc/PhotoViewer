using PhotoViewer.Core.Exif;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>原生渲染输出像素规格，数值与 <c>pv_render_output_*</c> 常量一致。</summary>
public enum RawDevelopRenderOutputSpec
{
    LinearScRgbRgba16Float = 0,
    DisplayP3Rgba16Float = 1,
    DisplayP3Rgb16 = 2,
}

/// <summary>原生渲染视图类型，数值与 <c>PV_VIEW_*</c> 常量一致。</summary>
public enum RawDevelopViewKind
{
    Fit = 0,
    Full = 1,
    Region = 2,
}

/// <summary>像素帧样本格式，数值与 <c>PV_SAMPLE_*</c> 常量一致。</summary>
public enum PvSampleFormat
{
    U8 = 0,
    U16 = 1,
    F16Bits = 2,
}

/// <summary>导出文件格式，数值与 <c>PV_EXPORT_*</c> 常量一致。</summary>
public enum RawDevelopExportFormat
{
    Jpeg = 0,
    Tiff = 1,
}

/// <summary>
/// 渲染视图参数。<see cref="Fit"/> 取长边像素上限，<see cref="Full"/> 为全尺寸输出，
/// <see cref="Region"/> 使用全尺寸输出坐标系中的像素矩形。
/// </summary>
public sealed record RawDevelopView
{
    private RawDevelopView(RawDevelopViewKind kind, uint a0, uint a1, uint a2, uint a3)
    {
        Kind = kind;
        A0 = a0;
        A1 = a1;
        A2 = a2;
        A3 = a3;
    }

    public RawDevelopViewKind Kind { get; }

    public uint A0 { get; }

    public uint A1 { get; }

    public uint A2 { get; }

    public uint A3 { get; }

    public static RawDevelopView Fit(uint longEdge)
    {
        ArgumentOutOfRangeException.ThrowIfZero(longEdge);
        return new RawDevelopView(RawDevelopViewKind.Fit, longEdge, 0, 0, 0);
    }

    public static RawDevelopView Full() =>
        new(RawDevelopViewKind.Full, 0, 0, 0, 0);

    public static RawDevelopView Region(uint x, uint y, uint width, uint height)
    {
        ArgumentOutOfRangeException.ThrowIfZero(width);
        ArgumentOutOfRangeException.ThrowIfZero(height);
        return new RawDevelopView(RawDevelopViewKind.Region, x, y, width, height);
    }

    internal (int ViewKind, uint A0, uint A1, uint A2, uint A3) ToNative() =>
        ((int)Kind, A0, A1, A2, A3);
}

/// <summary>
/// 已从原生帧复制并释放原生内存的托管像素帧。样本按像素交错紧密排列、无行填充；
/// <see cref="PvSampleFormat.F16Bits"/> 的每个样本是存储于 2 字节中的 IEEE half 位模式。
/// 构造时严格校验 <c>Pixels.Length == Width * Height * Channels * BytesPerSample</c>。
/// </summary>
public sealed record RawDevelopFrame
{
    public RawDevelopFrame(
        uint width,
        uint height,
        uint channels,
        PvSampleFormat sampleFormat,
        bool onGpu,
        byte[] pixels)
    {
        ArgumentOutOfRangeException.ThrowIfZero(width);
        ArgumentOutOfRangeException.ThrowIfZero(height);
        ArgumentOutOfRangeException.ThrowIfZero(channels);
        ArgumentNullException.ThrowIfNull(pixels);
        if (sampleFormat is not (PvSampleFormat.U8 or PvSampleFormat.U16 or PvSampleFormat.F16Bits))
            throw new ArgumentOutOfRangeException(nameof(sampleFormat), sampleFormat, null);

        int bytesPerSample = sampleFormat == PvSampleFormat.U8 ? 1 : 2;
        long expectedBytes = checked((long)width * height * channels * bytesPerSample);
        if (pixels.LongLength != expectedBytes)
        {
            throw new ArgumentException(
                $"Pixel buffer length {pixels.LongLength} does not match {width}x{height}x{channels} {sampleFormat} ({expectedBytes} bytes).",
                nameof(pixels));
        }

        Width = width;
        Height = height;
        Channels = channels;
        SampleFormat = sampleFormat;
        OnGpu = onGpu;
        Pixels = pixels;
    }

    public uint Width { get; }

    public uint Height { get; }

    public uint Channels { get; }

    public PvSampleFormat SampleFormat { get; }

    public bool OnGpu { get; }

    public byte[] Pixels { get; }

    public int BytesPerSample => SampleFormat == PvSampleFormat.U8 ? 1 : 2;

    public long SampleCount => checked((long)Width * Height * Channels);
}

/// <summary>应用 XMP 后的尽力模式跳过字段、告警与实际生效配置名回退信息。</summary>
public sealed record RawDevelopApplyResult(
    IReadOnlyList<string> Skipped,
    IReadOnlyList<string> Warnings,
    string? Substitute);

/// <summary>
/// 当前配方的不可变快照：完整 XMP 包 <paramref name="Packet"/>、经 <see cref="XmpDevelopScalarReader"/> 提取的标量编辑、
/// 可空调色基线 <paramref name="Baseline"/>（缺 Look/CameraProfile 或缺绝对温度时由 <c>TryReadBaseline</c> 返回 null，
/// 不阻断渲染或导出；是否拒绝新建 sidecar 归 B2 决定），以及原生 <c>Recipe::to_json</c> 快照文本 <paramref name="RecipeJson"/>。
/// </summary>
public sealed record RawDevelopRecipeSnapshot(
    byte[] Packet,
    IReadOnlyList<XmpDevelopScalarEdit> Edits,
    XmpDevelopBaseline? Baseline,
    string RecipeJson);

/// <summary>
/// 导出参数。<see cref="LongEdge"/> 为 0 表示原尺寸（只缩小不放大）；
/// <see cref="Replace"/> 为 false 时目标已存在将失败返回存在错误；不写出位置元数据。
/// </summary>
public sealed record RawDevelopExportOptions
{
    public RawDevelopExportOptions(
        RawDevelopExportFormat format = RawDevelopExportFormat.Jpeg,
        int quality = 95,
        uint longEdge = 0,
        bool replace = false,
        bool captureMetadata = true,
        bool developMetadata = true)
    {
        if (format is not (RawDevelopExportFormat.Jpeg or RawDevelopExportFormat.Tiff))
            throw new ArgumentOutOfRangeException(nameof(format), format, null);
        ArgumentOutOfRangeException.ThrowIfLessThan(quality, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quality, 100);

        Format = format;
        Quality = quality;
        LongEdge = longEdge;
        Replace = replace;
        CaptureMetadata = captureMetadata;
        DevelopMetadata = developMetadata;
    }

    public RawDevelopExportFormat Format { get; }

    public int Quality { get; }

    public uint LongEdge { get; }

    public bool Replace { get; }

    public bool CaptureMetadata { get; }

    public bool DevelopMetadata { get; }
}

/// <summary>导出成功后的实际输出像素宽高。</summary>
public sealed record RawDevelopExportResult(uint Width, uint Height);

/// <summary>
/// 原生引擎调用失败异常。<see cref="Status"/> 为返回的 <c>pv_status</c>，
/// <see cref="Kind"/> 为失败时立即读取的 <c>pv_last_error_kind()</c>，二者均为 C ABI 原始整数值。
/// </summary>
public sealed class RawDevelopEngineException : Exception
{
    public RawDevelopEngineException(int status, int kind, string statusName, string message)
        : base(message)
    {
        Status = status;
        Kind = kind;
        StatusName = statusName;
    }

    public int Status { get; }

    public int Kind { get; }

    public string StatusName { get; }
}
