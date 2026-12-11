using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Decoding;

/// <summary>原生主图解码契约；由平台提供，缩略图与未注入展示解码器时的默认路径继续使用已有解码门面。</summary>
public interface IPresentationImageDecoder
{
    /// <summary>解码主图，非空长边表示代理；编码由 <see cref="IPresentationEncodingPolicy"/> 决定，不支持时显式抛出。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="maxLongEdge">代理长边上限；null 表示全分辨率。</param>
    /// <param name="encoding">本次必须产出的像素编码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>携带源尺寸、色彩与待应用方向的解码产物。</returns>
    Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxLongEdge, PixelEncoding encoding, CancellationToken cancellationToken);
    /// <summary>
    /// 按解码目标（适应区像素框 / 长边上限 / 全分辨率）解码。默认实现把目标压成长边上限转发给旧签名，
    /// 平台解码器可覆写以按单图显示朝向精确适配适应区、避免二次缩解码。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="target">解码目标。</param>
    /// <param name="encoding">本次必须产出的像素编码。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>携带源尺寸、色彩与待应用方向的解码产物。</returns>
    Task<DecodedImage?> DecodeAsync(IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        => DecodeAsync(file, target.FallbackMaxLongEdge, encoding, cancellationToken);
    /// <summary>原生壳缺少内嵌预览时按短边子采样，返回已旋转的 sRGB8 小图，不解码全尺寸兜底。</summary>
    Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken);
}
