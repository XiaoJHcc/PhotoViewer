using System;
using System.IO;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Decoding;

public interface IRawDecoder
{
    bool IsSupported { get; }

    /// <summary>解码产物是否已是显示朝向(Apple ImageIO RAW 引擎为 true)。</summary>
    bool OutputPreRotated { get; }

    /// <summary>
    /// 解码 RAW 图像;<paramref name="maxSize"/> 非空时按长边上限缩渲染(ImageIO 支持),null 时全分辨率。
    /// 失败返回 null,原因记录到 <see cref="RawLoader.LastDecodeError"/>。
    /// </summary>
    Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize);
}

/// <summary>
/// RAW 解码门面：扩展名识别 + 平台解码器分发。
/// 目前仅 macOS/iOS 提供实现（ImageIO 系统 RAW 引擎）；其他平台为 Noop，解码返回 null。
/// 可解码的机型/压缩格式取决于系统 ImageIO 支持列表（随 macOS/iOS 版本更新），
/// 不支持的文件由平台解码器返回 null 并记录 <see cref="LastDecodeError"/>。
/// </summary>
public static class RawLoader
{
    private static IRawDecoder? _decoder;

    /// <summary>当前注入的 RAW 解码器；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IRawDecoder? CurrentOrNull => _decoder;

    /// <summary>
    /// 最近一次 RAW 解码失败的原因。当 DecodeAsync 返回 null 时可读取此属性辅助诊断。
    /// </summary>
    private static volatile string? _lastDecodeError;

    public static string? LastDecodeError => _lastDecodeError;

    public static void SetLastDecodeError(string? error) => _lastDecodeError = error;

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
    /// </summary>
    public static Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
    {
        _lastDecodeError = null;
        var decoder = _decoder;
        if (decoder?.IsSupported != true)
        {
            _lastDecodeError = "RAW 解码器不可用（未初始化或当前平台不支持）";
            return Task.FromResult<DecodedImage?>(null);
        }
        return decoder.DecodeAsync(file, maxSize);
    }
}
