using System;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Mac.Core;

/// <summary>
/// macOS RAW 解码器：复用 <see cref="MacHeifDecoder"/> 的 ImageIO 解码路径。
/// ImageIO 对 RAW 文件透明地走系统 RAW 引擎渲染（含 EXIF 方向），
/// 支持的机型/压缩格式以当前 macOS 版本为准；解码失败原因随本次请求的诊断结果返回。
/// </summary>
public sealed class MacRawDecoder : IRawDecoder
{
    public bool IsSupported => OperatingSystem.IsMacOS();

    /// <summary>ImageIO RAW 引擎输出即显示朝向。</summary>
    public bool OutputPreRotated => true;

    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    /// <summary>带本次请求独立诊断结果的 RAW 解码。</summary>
    public Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
        => Task.Run(() => Decode(file, maxSize));

    private static RawDecodeResult Decode(IFileRef file, int? maxSize)
    {
        // ImageIO 只接受真实文件路径；非本地来源明确报不支持，不用 StorageId 冒充路径。
        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return new RawDecodeResult(null, "RAW 解码需要本地文件路径（当前存储来源不支持）");
        }

        // maxSize 非空走子采样代理路径(ImageIO 对 RAW 同样按目标尺寸渲染,省峰值)
        var bmp = maxSize.HasValue
            ? MacHeifDecoder.DecodeSubsampledWithImageIO(path, maxSize.Value)
            : MacHeifDecoder.DecodeWithImageIO(path, null);
        return bmp != null
            ? new RawDecodeResult(bmp, null)
            : new RawDecodeResult(null, "ImageIO 无法解码该 RAW 文件（当前 macOS 版本可能不支持该机型或压缩格式）");
    }
}
