using System;
using System.IO;
using System.Threading.Tasks;
#if IOS
using Foundation;
#endif
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Apple;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.iOS.Core;

#if IOS
[Preserve(AllMembers = true)]
#endif
public sealed class iOSHeifDecoder : IHeifDecoder
{
    public bool IsSupported => OperatingSystem.IsIOS();

    /// <summary>ImageIO 路径全部预旋转(全尺寸走 CTM、代理走 WithTransform),BitmapLoader 不再二次旋转。</summary>
    public bool OutputPreRotated => true;

    /// <summary>
    /// 解码 HEIF。maxSize = null 全分辨率;非空走编解码器级子采样(thumbnail API,省解码成本与瞬时峰值)。
    /// 路径不可用时回退内存字节源(iOS 沙盒/书签场景)。
    /// </summary>
    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
    {
        var (path, data) = await PreparePathOrDataAsync(file);
        if (maxSize.HasValue)
            return DecodeSubsampledWithImageIO(path, maxSize.Value, data,
                preferEmbedded: AppleImageIoDecoder.PreferEmbedded(file, maxSize.Value));
        return DecodeWithImageIO(path, null, data);
    }

    /// <summary>iOS 安全作用域来源可能只有可读流。</summary>
    internal static async Task<(string? path, byte[]? data)> PreparePathOrDataAsync(IFileRef file)
    {
        try
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return (path, null);

            // 路径不可用 -> 内存读取
            await using var stream = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            return (null, ms.ToArray());
        }
        catch
        {
            return (null, null);
        }
    }

    internal static DecodedImage? DecodeSubsampledWithImageIO(string? path, int maxSize, byte[]? fileBytes = null, bool preferEmbedded = false)
        => AppleImageIoDecoder.DecodeSubsampled(path, maxSize, fileBytes, preferEmbedded);

    internal static DecodedImage? DecodeWithImageIO(string? path, int? maxSize, byte[]? fileBytes = null)
        => AppleImageIoDecoder.DecodeFull(path, maxSize, fileBytes);
}
