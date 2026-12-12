using System;
using System.Threading;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.Decoding;

/// <summary>
/// libheif 软件回落解码端口：B1 只定义契约，B4 共享源 <c>PhotoViewer.Heif</c> 实现并链接进 Windows / Android 与验证工具。
/// </summary>
/// <remarks>
/// 只接受完整文件字节并同步产出目标口径：读文件、CPU 预算与并发门控留在平台头工程，
/// 本端口只负责 libheif 之后的色彩、位深与代理缩放。
/// 支持的口径组合唯一定义产物：<see cref="PixelEncoding.Bgra32"/> + sRGB（缩略图/分析）、
/// <see cref="PixelEncoding.RgbaF16"/> + <see cref="ImageColorSpace.LinearSrgb"/>（线性主图表面）、
/// <see cref="PixelEncoding.Rgba8"/> + sRGB / Display P3（8 位展示档）；其余组合显式拒绝。
/// 失败原因随本次结果返回，绝不跨请求共享；PQ/HLG 与超出支持面的色彩声明如实拒绝，不按 SDR 输出。
/// </remarks>
public interface ILibHeifFallbackDecoder
{
    /// <summary>
    /// 解码 HEIF 主图并转成目标编码与色彩空间，产物已是显示朝向（<see cref="DecodedImage.Orientation"/> 恒为 1）。
    /// </summary>
    /// <param name="data">完整文件字节。</param>
    /// <param name="target">代理解码目标（适应区框 / 长边上限 / 全分辨率）。</param>
    /// <param name="encoding">本次必须产出的像素编码。</param>
    /// <param name="colorSpace">产物色彩空间标签，与 <paramref name="encoding"/> 一起唯一定义出口口径。</param>
    /// <param name="cancellationToken">取消令牌；取消时抛 <see cref="OperationCanceledException"/>，不返回空结果。</param>
    /// <returns>本次请求独立的解码结果；成功时图像租约归调用方。</returns>
    /// <exception cref="ArgumentException">编码与色彩空间组合不在支持面内。</exception>
    HeifDecodeResult Decode(byte[] data, ProxyDecodeTarget target, PixelEncoding encoding,
        ImageColorSpace colorSpace, CancellationToken cancellationToken);
}
