using System;
using System.Collections.Generic;

namespace PhotoViewer.Core.Decoding.Heif;

/// <summary>HEVC 色度采样格式。</summary>
public enum HeifChromaSampling
{
    /// <summary>单色(无 Cb/Cr 平面)。</summary>
    Monochrome = 0,

    /// <summary>4:2:0(色度水平与垂直各减半)。</summary>
    Yuv420 = 1,

    /// <summary>4:2:2(色度水平减半)。</summary>
    Yuv422 = 2,

    /// <summary>4:4:4(色度与亮度同尺寸)。</summary>
    Yuv444 = 3,
}

/// <summary>
/// 一块已解码的 YUV 瓦片:三个平面指针、行跨距,以及在输出画布中的摆放位置。
/// </summary>
/// <remarks>
/// 平面为 HEVC 原生排布(自顶向下);8 位样本按字节存,10/12 位按小端 <see cref="ushort"/> 存。
/// 解码器产出常按编码对齐向上取整(例如 <c>ispe</c> 报 1616x1080 而 SPS 解出 1664x1088),
/// 所以 <see cref="Width"/>/<see cref="Height"/> 只声明有效区域,行跨距另行给出。
/// </remarks>
public readonly struct YuvTile
{
    /// <summary>亮度平面首地址。</summary>
    public IntPtr Y { get; init; }

    /// <summary>Cb 平面首地址。</summary>
    public IntPtr Cb { get; init; }

    /// <summary>Cr 平面首地址。</summary>
    public IntPtr Cr { get; init; }

    /// <summary>亮度行跨距(字节)。</summary>
    public int StrideY { get; init; }

    /// <summary>色度行跨距(字节)。</summary>
    public int StrideCb { get; init; }

    /// <summary>色度行跨距(字节)。</summary>
    public int StrideCr { get; init; }

    /// <summary>瓦片左边界在输出画布中的 x(像素)。</summary>
    public int Column { get; init; }

    /// <summary>瓦片上边界在输出画布中的 y(像素)。</summary>
    public int Row { get; init; }

    /// <summary>瓦片有效宽度(亮度像素)。</summary>
    public int Width { get; init; }

    /// <summary>瓦片有效高度(亮度像素)。</summary>
    public int Height { get; init; }

    /// <summary>
    /// 色度样本在行内的步长(样本数):0/1 表示平面布局,2 表示半平面交错(NV12/NV21/P010)。
    /// </summary>
    /// <remarks>
    /// 交错时 <see cref="Cb"/> 与 <see cref="Cr"/> 分别指向该交错平面中首个 Cb 与 Cr 样本,
    /// 后续同类样本按本步长取样;行跨距(<see cref="StrideCb"/>/<see cref="StrideCr"/>)按交错平面整体字节数给出。
    /// </remarks>
    public int ChromaPixelStride { get; init; }

    /// <summary>
    /// 读取样本后需逻辑右移的位数:0 表示低位对齐(如 FFmpeg <c>YUV420P10LE</c>),
    /// 6 表示 P010 的高 10 位对齐(原始 <c>ushort</c> 高 10 位有效)。
    /// </summary>
    public int SampleShift { get; init; }
}

/// <summary>
/// 一次转换的完整输入:瓦片集合、画布尺寸、位深与色彩描述。
/// </summary>
/// <remarks>
/// 画布是"把瓦片当成一张图"的裁剪窗口:右/下边缘之外的瓦片像素不参与输出,
/// 解码器的对齐留白因此不会漏进画面。
/// </remarks>
public sealed class YuvImage
{
    /// <summary>瓦片集合(以 <see cref="YuvTile.Column"/>/<see cref="YuvTile.Row"/> 定位,顺序无关)。</summary>
    public required IReadOnlyList<YuvTile> Tiles { get; init; }

    /// <summary>输出画布宽(裁剪后的实际像素宽)。</summary>
    public required int CanvasWidth { get; init; }

    /// <summary>输出画布高。</summary>
    public required int CanvasHeight { get; init; }

    /// <summary>样本位深(8/10/12)。</summary>
    public int BitDepth { get; init; } = 10;

    /// <summary>色度采样格式。</summary>
    public HeifChromaSampling Chroma { get; init; } = HeifChromaSampling.Yuv422;

    /// <summary>nclx 矩阵系数代码(1=BT.709,5/6=BT.601,9=BT.2020 非恒定亮度,2=未指定→BT.601)。</summary>
    public int MatrixCode { get; init; } = 5;

    /// <summary>nclx 原色代码(1=BT.709,2=未指定→BT.709,9=BT.2020,12=Display P3)。</summary>
    public int PrimariesCode { get; init; } = 1;

    /// <summary>nclx 传输特性代码(1/6/14/15=BT.709 曲线族,2/13=sRGB 曲线,8=线性)。</summary>
    public int TransferCode { get; init; } = 13;

    /// <summary>全范围(true)或视频范围(false)。</summary>
    public bool FullRange { get; init; } = true;

    /// <summary>
    /// 源 ICC 配置文件字节;存在时按 HEIF 规定优先于 <c>nclx</c> 三元组解释编码值。
    /// </summary>
    /// <remarks>
    /// 携带 ICC 时必须走 <see cref="YuvImageConverter.TryConvertToIccEncodedRgbaF16"/> /
    /// <see cref="YuvImageConverter.TryConvertToIccEncodedBgra32"/>:那两条出口只做 YCbCr 反矩阵,
    /// 产出"该 ICC 空间内的编码值",再由色彩引擎( skcms )按 profile 转到目标空间。
    /// </remarks>
    public byte[]? IccProfile { get; init; }

    /// <summary>是否携带可用的 ICC 配置文件。</summary>
    public bool HasIccProfile => IccProfile is { Length: > 0 };
}
