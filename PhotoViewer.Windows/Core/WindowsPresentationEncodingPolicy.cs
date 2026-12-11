using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// Windows 展示编码策略：D3D11 主图表面直接消费 8 位 RGBA 源，由着色器/硬件完成线性化与缩放，
/// 因此任何尺寸档与内存压力都返回 <see cref="PixelEncoding.Rgba8"/>。
/// 不能在线性化的源（复杂 LUT ICC、带透明度的非 JPEG）由解码器如实产出 RGBA16F，缓存按保真度复用。
/// </summary>
public sealed class WindowsPresentationEncodingPolicy : IPresentationEncodingPolicy
{
    /// <inheritdoc/>
    public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure) => PixelEncoding.Rgba8;
}
