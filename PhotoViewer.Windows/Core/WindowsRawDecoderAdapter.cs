using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// Windows 的 <see cref="IRawDecoder"/> 适配器：复用 <see cref="WindowsRawDecoder"/> 的系统 WIC RAW 引擎，
/// 引擎不可用或开发失败时退回相机写入的整幅内嵌 JPEG。
/// 与主图解码路径同一口径：产物是未旋转像素，方向留在 <see cref="DecodedImage.Orientation"/>，
/// 由消费方按 <see cref="OutputPreRotated"/> 决定是否再应用 EXIF 方向。
/// </summary>
internal sealed class WindowsRawDecoderAdapter : IRawDecoder
{
    /// <summary>RAW 解码在 Windows 上始终可用（WIC RAW 引擎 + 内嵌整幅 JPEG 兜底），实际成败由文件与已安装解码器决定。</summary>
    public bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>WIC 与内嵌 JPEG 都产出未旋转像素。</summary>
    public bool OutputPreRotated => false;

    /// <summary>
    /// 解码 RAW；<paramref name="maxSize"/> 非空时把产物按长边上限精缩。
    /// 非本地来源、WIC 解码器缺失且无内嵌预览、或解码失败时返回 null。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="maxSize">代理长边上限；null 表示全分辨率。</param>
    /// <returns>未旋转的解码产物；不可得返回 null。</returns>
    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    /// <summary>带本次请求独立诊断结果的 RAW 解码。</summary>
    public async Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            return new RawDecodeResult(null, "RAW 解码需要本地文件路径（当前存储来源不支持）");
        }

        // 方向必须在产物创建前确定：WIC 缺方向元数据时用 EXIF 回退，避免缓存里的源方向事后不可改。
        int fallbackOrientation;
        try
        {
            var exif = await ExifLoader.LoadExifDataAsync(file).ConfigureAwait(false);
            fallbackOrientation = exif?.OrientationValue ?? 1;
        }
        catch (Exception)
        {
            fallbackOrientation = 1;
        }

        DecodedImage? image;
        try
        {
            image = await Task.Run(
                () => WindowsRawDecoder.DecodeFull(path, CancellationToken.None, out _, PixelEncoding.Rgba8,
                    fallbackOrientation)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return new RawDecodeResult(
                null, $"RAW 解码失败：{exception.GetType().Name} 0x{exception.HResult:X8}");
        }

        if (image == null)
        {
            // WIC RAW 解码器不可用（如未安装 Raw Image Extension）时退回相机整幅内嵌 JPEG。
            image = await Task.Run(() => WindowsRawDecoder.DecodeEmbeddedFullPreview(path)).ConfigureAwait(false);
            if (image == null)
            {
                return new RawDecodeResult(null, "WIC RAW 解码器不可用且没有可用的整幅内嵌预览");
            }
        }

        if (maxSize is not { } limit || Math.Max(image.Width, image.Height) <= limit)
            return new RawDecodeResult(image, null);

        var scaled = SkiaImageCodec.ScaleToLongEdge(image, limit);
        if (scaled == null) return new RawDecodeResult(image, null);
        image.Release();
        return new RawDecodeResult(scaled, null);
    }
}
