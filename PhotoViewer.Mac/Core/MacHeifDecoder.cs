using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Threading.Tasks;
#if MACOS
using Foundation;
#endif
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Apple;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Mac.Core;

public sealed class MacHeifDecoder : IHeifDecoder
{
    public bool IsSupported => OperatingSystem.IsMacOS();

    /// <summary>ImageIO 路径全部预旋转(全尺寸走 CTM、代理走 WithTransform),BitmapLoader 不再二次旋转。</summary>
    public bool OutputPreRotated => true;

    /// <summary>
    /// 解码 HEIF。maxSize = null 全分辨率(CGImageSourceCreateImageAtIndex);
    /// 非空走编解码器级子采样(CGImageSourceCreateThumbnailAtIndex,省解码成本与瞬时峰值)。
    /// </summary>
    public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
    {
        // ImageIO 只接受真实文件路径；非本地来源明确跳过，不用 StorageId 冒充路径。
        if (file.TryGetLocalPath() is not { Length: > 0 } path)
        {
            AppLog.For(typeof(MacHeifDecoder)).LogDebug("ImageIO 需要本地文件 {FileName}", file.Name);
            return Task.FromResult<DecodedImage?>(null);
        }

        return Task.Run(() =>
        {
#if MACOS
            using var pool = new NSAutoreleasePool();
#endif
            return maxSize.HasValue
                ? DecodeSubsampledWithImageIO(path, maxSize.Value, preferEmbedded: AppleImageIoDecoder.PreferEmbedded(file, maxSize.Value))
                : DecodeWithImageIO(path, null);
        });
    }

    internal static DecodedImage? DecodeSubsampledWithImageIO(string path, int maxSize, bool preferEmbedded = false)
        => AppleImageIoDecoder.DecodeSubsampled(path, maxSize, preferEmbedded: preferEmbedded);

    internal static DecodedImage? DecodeWithImageIO(string path, int? maxSize)
        => AppleImageIoDecoder.DecodeFull(path, maxSize);
}
