using System;
using System.IO;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Decoding;

/// <summary>单次 RAW 解码的不可变结果：图像与本次请求的失败原因，绝不跨请求共享。</summary>
public readonly record struct RawDecodeResult(DecodedImage? Image, string? FailureReason)
{
    /// <summary>本次解码是否产出图像。</summary>
    public bool Success => Image != null;
}

public interface IRawDecoder
{
    bool IsSupported { get; }

    /// <summary>解码产物是否已是显示朝向(Apple ImageIO RAW 引擎为 true)。</summary>
    bool OutputPreRotated { get; }

    /// <summary>
    /// 解码 RAW 图像;<paramref name="maxSize"/> 非空时按长边上限缩渲染(ImageIO 支持),null 时全分辨率。
    /// 失败返回 null。
    /// </summary>
    Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize);

    /// <summary>
    /// 带诊断结果的解码。默认实现包装 <see cref="DecodeAsync"/>，无法细分原因时返回通用原因；
    /// 有具体失败信息的平台解码器应覆盖本方法。
    /// </summary>
    async Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        var image = await DecodeAsync(file, maxSize).ConfigureAwait(false);
        return new RawDecodeResult(image, image == null ? "RAW 解码器返回空（未提供细分原因）" : null);
    }
}

/// <summary>
/// RAW 解码门面：扩展名识别 + 平台解码器分发。
/// 四端各自注入平台解码器；可解码的机型/压缩格式取决于平台后端支持列表，
/// 不支持的文件由平台解码器以本次请求的诊断结果报告失败原因。
/// </summary>
public static class RawLoader
{
    private static IRawDecoder? _decoder;

    /// <summary>当前注入的 RAW 解码器；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IRawDecoder? CurrentOrNull => _decoder;

    // 由各平台启动时注入具体实现；未注入即视为当前平台不支持 RAW，不回退到空实现实例。
    public static void Initialize(IRawDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        // 先过冻结闸再赋值：被拒绝时解码后端保持旧实现。
        if (!PlatformFreezeGate.GuardReplace("RawDecoder", _decoder, decoder)) return;
        _decoder = decoder;
    }

    /// <summary>当前平台是否有可用的 RAW 解码器。</summary>
    public static bool IsSupported => _decoder?.IsSupported == true;

    /// <summary>当前解码器产物是否已是显示朝向。</summary>
    public static bool OutputPreRotated => _decoder?.IsSupported == true && _decoder.OutputPreRotated;

    // 与设置页「RAW」格式组的扩展名保持一致
    public static bool IsRawFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return false;
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension is ".cr2" or ".cr3" or ".nef" or ".arw" or ".dng"
            or ".raf" or ".orf" or ".rw2" or ".srw";
    }

    public static bool IsRawFile(IFileRef file)
    {
        if (file is null) return false;
        // 先用显示名识别（SAF document id 可能没有扩展名），再看本地路径。
        try
        {
            if (IsRawFile(file.Name)) return true;
        }
        catch
        {
            // Name 不可用时继续尝试本地路径。
        }

        var localPath = file.TryGetLocalPath();
        return !string.IsNullOrEmpty(localPath) && IsRawFile(localPath);
    }

    /// <summary>
    /// 解码 RAW;<paramref name="maxSize"/> 为代理长边上限(null = 全分辨率)。
    /// 只需图像时使用此便捷包装；需要本次失败原因时用 <see cref="DecodeWithDiagnosticsAsync"/>。
    /// </summary>
    public static async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    /// <summary>带本次请求独立诊断结果的 RAW 解码。</summary>
    public static Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        var decoder = _decoder;
        if (decoder?.IsSupported != true)
        {
            return Task.FromResult(new RawDecodeResult(
                null, "RAW 解码器不可用（未初始化或当前平台不支持）"));
        }

        return decoder.DecodeWithDiagnosticsAsync(file, maxSize);
    }
}
