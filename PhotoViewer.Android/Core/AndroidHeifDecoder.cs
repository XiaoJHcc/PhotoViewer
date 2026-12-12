using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;
using PhotoViewer.Heif;

namespace PhotoViewer.Android.Core;

public sealed class AndroidHeifDecoder : IHeifDecoder
{
    /// <summary>B1 回落端口实例:libheif 软件段的色彩、位深与代理缩放都经它,产物以 <see cref="HeifDecodeResult"/> 返回。</summary>
    private static readonly ILibHeifFallbackDecoder LibHeifFallback = new LibHeifColorDecoder();

    public bool IsSupported => OperatingSystem.IsAndroid();
    public bool OutputPreRotated => true;

    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    public async Task<HeifDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        if (!IsSupported || file is null) return new HeifDecodeResult(null, "Android HEIF 解码不可用");
        var bytes = await FastHeifDecoder.ReadAllBytesAsync(file).ConfigureAwait(false);
        return await HeifLoader.RunCpuDecodeAsync(() => Task.Run(
            () => LibHeifFallback.Decode(
                bytes,
                maxSize is int size ? ProxyDecodeTarget.LongEdge(size) : ProxyDecodeTarget.Full,
                PixelEncoding.Bgra32,
                ImageColorSpace.Srgb,
                CancellationToken.None))).ConfigureAwait(false);
    }
}
