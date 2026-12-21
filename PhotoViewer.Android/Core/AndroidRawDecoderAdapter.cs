using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Android.Core;

/// <summary>
/// Android 的 <see cref="IRawDecoder"/> 适配器：复用 <see cref="AndroidRawDecoder"/> 的 LibRaw 全分辨率开发能力。
/// 产物与主图解码路径一致：未旋转的 RGBA8，方向留在 <see cref="DecodedImage.Orientation"/>，
/// 由消费方按 <see cref="OutputPreRotated"/> 决定是否再应用 EXIF 方向。
/// </summary>
internal sealed class AndroidRawDecoderAdapter : IRawDecoder
{
    /// <summary>RAW 解码在 Android 上始终可用；libpvraw 缺失时由解码失败路径如实返回 null。</summary>
    public bool IsSupported => OperatingSystem.IsAndroid();

    /// <summary>LibRaw 输出未旋转像素。</summary>
    public bool OutputPreRotated => false;

    /// <summary>
    /// 解码 RAW；<paramref name="maxSize"/> 非空时按长边上限开发。非本地来源或失败时返回 null。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="maxSize">代理长边上限；null 表示全分辨率。</param>
    /// <returns>未旋转的解码产物；不可得返回 null。</returns>
    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    /// <summary>带本次请求独立诊断结果的 RAW 解码。</summary>
    public Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
        => Task.Run(() => Decode(file, maxSize), CancellationToken.None);

    private static RawDecodeResult Decode(IFileRef file, int? maxSize)
    {
        try
        {
            var image = AndroidRawDecoder.Decode(
                file, maxSize, AndroidDisplayCapabilities.PresentationColorSpace, CancellationToken.None);
            return image != null
                ? new RawDecodeResult(image, null)
                : new RawDecodeResult(null, "LibRaw 无法解码该 RAW 文件（不支持该机型或压缩格式，或工作内存准入被拒）");
        }
        catch (Exception exception) when (exception is DllNotFoundException
            or EntryPointNotFoundException or BadImageFormatException)
        {
            return new RawDecodeResult(null, $"libpvraw 不可用：{exception.GetType().Name}");
        }
        catch (Exception exception)
        {
            return new RawDecodeResult(null, $"RAW 解码失败：{exception.GetType().Name}: {exception.Message}");
        }
    }
}
