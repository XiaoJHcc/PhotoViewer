using System;
using System.Threading;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.Decoding.Heif;

/// <summary>
/// 一次硬件瓦片解码的帧级描述:像素几何、位深、色度格式与码流色彩码点。
/// </summary>
/// <remarks>
/// 平台硬解产出的平面(如 NV12/P010)与 CPU 解码的平面在色彩码点来源上一致:
/// 容器有 <c>nclx</c> 时以容器为准,缺失时取这里给出的码流 VUI 值。
/// </remarks>
public readonly struct HeifHardwareFrameInfo
{
    /// <summary>解码帧宽(像素)。</summary>
    public int Width { get; init; }

    /// <summary>解码帧高(像素)。</summary>
    public int Height { get; init; }

    /// <summary>样本位深(8/10/12)。</summary>
    public int BitDepth { get; init; }

    /// <summary>色度采样格式(0=单色,1=4:2:0,2=4:2:2,3=4:4:4),与容器 <c>hvcC</c> 口径一致。</summary>
    public int ChromaFormat { get; init; }

    /// <summary>全范围(true)或视频范围(false)。</summary>
    public bool FullRange { get; init; }

    /// <summary>码流 VUI 矩阵系数代码(容器无 <c>nclx</c> 时使用)。</summary>
    public int Matrix { get; init; }

    /// <summary>码流 VUI 原色代码(容器无 <c>nclx</c> 时使用)。</summary>
    public int Primaries { get; init; }

    /// <summary>码流 VUI 传输特性代码(容器无 <c>nclx</c> 时使用)。</summary>
    public int Transfer { get; init; }
}

/// <summary>
/// 平台硬件 HEIF 瓦片解码器的注入点:把容器里的每块瓦片交给 VPU 解码,直接产出可转换的 YUV 平面。
/// </summary>
/// <remarks>
/// 硬件解码只作加速层:实现返回 false 或校验失败时,<see cref="FastHeifDecoder"/> 无缝回退到 pvhevc CPU 路径。
/// <see cref="TryDecodeTiles"/> 产出的平面在 <c>lease</c> 存活期内有效(<c>lease</c> 为 null 表示平面由 GC 或调用方
/// 自行保证存活),解码器须在 <see cref="YuvTile"/> 上如实声明交错色度步长与样本右移位数。
/// </remarks>
public interface IHeifHardwareTileDecoder
{
    /// <summary>判断该容器是否落在硬解能力面内(格式、位深、色度、容器特性)。</summary>
    /// <param name="container">已解析的 HEIF 容器。</param>
    /// <returns>可尝试硬件解码返回 true。</returns>
    bool CanDecode(HeifContainer container);

    /// <summary>
    /// 解码全部瓦片;成功时按容器 <c>dimg</c> 顺序返回瓦片与帧描述。
    /// </summary>
    /// <param name="container">已解析的 HEIF 容器。</param>
    /// <param name="tiles">与 <see cref="HeifContainer.Tiles"/> 等长、顺序一致的瓦片。</param>
    /// <param name="frameInfo">帧级色彩与位深描述。</param>
    /// <param name="lease">平面存活租约;null 表示无需持有。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="reason">返回 false 时的原因。</param>
    /// <returns>成功返回 true。</returns>
    bool TryDecodeTiles(
        HeifContainer container,
        out YuvTile[] tiles,
        out HeifHardwareFrameInfo frameInfo,
        out IDisposable? lease,
        CancellationToken cancellationToken,
        out string? reason);
}

/// <summary>
/// 可选的显存内整图硬件 HEIF 解码器:硬解出 GPU 瓦片后直接在显存内完成网格拼接、色彩转换与缩放,
/// 全程不回读原始 YUV 瓦片平面。实现类若同时实现 <see cref="IHeifHardwareTileDecoder"/>,
/// <see cref="FastHeifDecoder"/> 优先尝试整图硬解路径,返回 false 时自动回退。
/// </summary>
public interface IHeifHardwareImageDecoder : IHeifHardwareTileDecoder
{
    /// <summary>
    /// 硬解整幅 HEIF 主图并在显存内完成拼接、色彩转换与缩放,产出一张可直接上屏的解码图像。
    /// </summary>
    /// <param name="container">已解析的 HEIF 容器。</param>
    /// <param name="targetWidth">目标输出宽(按长边上限折算,与 CPU 代理档口径一致)。</param>
    /// <param name="targetHeight">目标输出高。</param>
    /// <param name="encoding">目标像素编码。</param>
    /// <param name="rgba8ColorSpace">
    /// <see cref="PixelEncoding.Rgba8"/> 的目标色彩空间(<see cref="ImageColorSpace.Srgb"/> 或 <see cref="ImageColorSpace.DisplayP3"/>);
    /// 其它编码忽略此参数。
    /// </param>
    /// <param name="cancellationToken">取消令牌;取消抛 <see cref="OperationCanceledException"/> 而不是返回 false。</param>
    /// <param name="image">成功时的未旋转产物(方向在 <see cref="DecodedImage.Orientation"/>);调用方持有租约。</param>
    /// <param name="reason">返回 false 时的原因(诊断用);成功时为 null。</param>
    /// <returns>成功返回 true;未命中或失败返回 false,由 <see cref="FastHeifDecoder"/> 回退 CPU 路径。</returns>
    bool TryDecodeImage(
        HeifContainer container,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out DecodedImage? image,
        out string? reason);
}
