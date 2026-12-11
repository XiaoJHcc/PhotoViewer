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
    public bool IsSupported => OperatingSystem.IsAndroid();
    public bool OutputPreRotated => true;

    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
        => (await DecodeWithDiagnosticsAsync(file, maxSize).ConfigureAwait(false)).Image;

    public async Task<HeifDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
    {
        if (!IsSupported || file is null) return new HeifDecodeResult(null, "Android HEIF 解码不可用");
        var bytes = await FastHeifDecoder.ReadAllBytesAsync(file).ConfigureAwait(false);
        string? reason = null;
        var image = await HeifLoader.RunCpuDecodeAsync(() => Task.Run(() =>
            LibHeifColorDecoder.Decode(bytes, maxSize, LibHeifOutput.Bgra32Srgb,
                CancellationToken.None, out reason))).ConfigureAwait(false);
        return new HeifDecodeResult(image, image == null ? (reason ?? "libheif 解码返回空") : null);
    }
}
