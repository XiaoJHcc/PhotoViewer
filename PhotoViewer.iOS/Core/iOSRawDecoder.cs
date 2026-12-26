using System;
using System.Threading.Tasks;
#if IOS
using Foundation;
#endif
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// iOS RAW 解码器：复用 <see cref="iOSHeifDecoder"/> 的 ImageIO 解码路径。
/// ImageIO 对 RAW 文件透明地走系统 RAW 引擎渲染（含 EXIF 方向），
/// 支持的机型/压缩格式以当前 iOS 版本为准；解码失败原因随本次请求的诊断结果返回。
/// </summary>
#if IOS
[Preserve(AllMembers = true)]
#endif
public sealed class iOSRawDecoder : IRawDecoder
{
    public bool IsSupported => OperatingSystem.IsIOS();

    /// <summary>ImageIO RAW 引擎输出即显示朝向。</summary>
    public bool OutputPreRotated => true;

    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    /// <summary>带本次请求独立诊断结果的 RAW 解码。</summary>
    public async Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        var (path, data) = await iOSHeifDecoder.PreparePathOrDataAsync(file);
        // maxSize 非空走子采样代理路径(ImageIO 对 RAW 同样按目标尺寸渲染,省峰值)
        var bmp = maxSize.HasValue
            ? iOSHeifDecoder.DecodeSubsampledWithImageIO(path, maxSize.Value, data)
            : iOSHeifDecoder.DecodeWithImageIO(path, null, data);
        return bmp != null
            ? new RawDecodeResult(bmp, null)
            : new RawDecodeResult(null, "ImageIO 无法解码该 RAW 文件（当前 iOS 版本可能不支持该机型或压缩格式）");
    }
}
