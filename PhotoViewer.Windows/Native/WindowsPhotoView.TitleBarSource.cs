using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using DirectN;
using Microsoft.Graphics.DirectX;
using Microsoft.UI.Composition;
using Windows.Graphics;
using WinRT;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// WinUI 合成器的 <c>ICompositorInterop</c>(IID 见 <c>Microsoft.UI.Composition.Interop.h</c>):
/// 桌面合成器只有在用应用自己的 D3D11 设备建出 <c>CompositionGraphicsDevice</c> 之后才能创建绘制表面,
/// 而这份设备必须与主交换链是同一个,GPU→GPU 拷贝才不需要跨设备搬运。
/// WinRT 投影不暴露这个入口;Windows.UI.Composition 的同名接口是另一套 IID,不能混用。
/// </summary>
[ComImport]
[Guid("FAB19398-6D19-4D8A-B752-8F096C396069")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICompositorInteropWinUI
{
    /// <summary>用给定 D3D11 设备建立合成图形设备。</summary>
    /// <param name="renderingDevice">D3D11 设备的 <c>IUnknown</c>(传引用由调用方释放)。</param>
    /// <param name="graphicsDevice">返回的 <c>ICompositionGraphicsDevice</c>(调用方持有一份引用)。</param>
    /// <returns>HRESULT;设备不受支持时失败。</returns>
    [PreserveSig]
    HRESULT CreateGraphicsDevice(IntPtr renderingDevice, out IntPtr graphicsDevice);
}

/// <summary>
/// <c>ICompositionDrawingSurfaceInterop</c>(IID 见 <c>Microsoft.UI.Composition.Interop.h</c>,WinUI 版本;
/// Windows.UI.DirectComposition 的同名接口 IID 不同)。只声明本文件用到的前两个槽位:绘制期取一块
/// 可直接写入的纹理,写完提交。
/// </summary>
[ComImport]
[Guid("2D6355C2-AD57-4EAE-92E4-4C3EFF65D578")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICompositionDrawingSurfaceInteropWinUI
{
    /// <summary>
    /// 开始一次绘制:返回可写入的资源(<paramref name="iid"/> 指定类型)与它在表面内的落点。
    /// 合成器把多块表面放进同一张图集纹理,返回的纹理通常比表面大,必须按落点写。
    /// </summary>
    /// <param name="updateRect">更新矩形;传 <see cref="IntPtr.Zero"/> 表示整块表面。</param>
    /// <param name="iid">想要的资源接口,这里用 <c>ID3D11Texture2D</c>。</param>
    /// <param name="updateObject">返回的资源(调用方持有一份引用)。</param>
    /// <param name="updateOffset">表面左上角在该资源里的像素落点。</param>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT BeginDraw(IntPtr updateRect, in Guid iid, out IntPtr updateObject, out CompositionSurfacePoint updateOffset);

    /// <summary>结束绘制并提交这一块内容给合成器。</summary>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT EndDraw();
}

/// <summary>Win32 <c>POINT</c>:绘制表面在合成图集里的像素落点。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CompositionSurfacePoint
{
    /// <summary>横向像素偏移。</summary>
    public int X;

    /// <summary>纵向像素偏移。</summary>
    public int Y;
}

/// <summary>
/// <c>Windows.Foundation.IClosable</c> 的 ABI 形态(IID <c>30d5a829-7fa4-4026-83bb-d75bae4ea99e</c>):
/// WinAppSDK 的投影不给合成图形设备暴露 <c>Close</c>,只能自己 QI —— 这是归还绘制表面显存的唯一入口。
/// WinRT 接口在 <c>IInspectable</c> 三个槽位之后才是自己的方法。
/// </summary>
[ComImport]
[Guid("30D5A829-7FA4-4026-83BB-D75BAE4EA99E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IClosableWinUI
{
    /// <summary>占位:<c>IInspectable.GetIids</c>。</summary>
    /// <param name="iidCount">接口数。</param>
    /// <param name="iids">接口表。</param>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT GetIids(out uint iidCount, out IntPtr iids);

    /// <summary>占位:<c>IInspectable.GetRuntimeClassName</c>。</summary>
    /// <param name="className">运行时类名。</param>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT GetRuntimeClassName(out IntPtr className);

    /// <summary>占位:<c>IInspectable.GetTrustLevel</c>。</summary>
    /// <param name="trustLevel">信任级别。</param>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT GetTrustLevel(out int trustLevel);

    /// <summary>关闭对象并释放它名下的 GPU 资源。</summary>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT Close();
}

/// <summary>
/// 标题栏取样源的 GPU 桥接(SHELL-02):<c>CompositionVisualSurface</c> 实测取不到 <c>SwapChainPanel</c> 里的
/// 交换链内容(采样源只含 XAML 自己画的元素),所以把交换链缓冲顶部条带以 GPU→GPU 方式复制进一块
/// <c>CompositionDrawingSurface</c>,再让 XAML 采样源取这块表面 —— 采样源里因此同时有照片与标题栏栏底。
///
/// 口径:与主交换链同一个 D3D11 设备、同一种像素格式(<c>R16G16B16A16_FLOAT</c>,线性 scRGB 值域,alpha 忽略),
/// 尺寸为视口宽 × 需要的高度(物理像素);不换也不重绘主交换链,不做 CPU 回读。
/// 生命周期:外壳隐藏/关闭标题栏材质时调 <see cref="ReleaseTitleBarSource"/>;创建或拷贝失败只记一次诊断并置
/// <see cref="TitleBarSourceFailed"/>,渲染循环照常跑,外壳据此回退到交换链内标题栏区段。
/// 全部方法只在 UI 线程调用。
/// </summary>
internal sealed partial class WindowsPhotoView
{
    /// <summary>取样源一个像素的字节数(F16 四通道),用于显存记账。</summary>
    private const long TitleBarSourceBytesPerPixel = 8;

    /// <summary>玻璃桥接表面一个像素的字节数(BGRA8 四通道),用于显存记账。</summary>
    private const long GlassBridgeBytesPerPixel = 4;

    /// <summary>
    /// 玻璃桥接的线性 scRGB → 8 位 sRGB 编码着色器:
    /// WinUI <c>CompositionEffectBrush</c> 直接取样 <c>R16G16B16A16_FLOAT</c> 绘制表面时色彩空间不匹配，
    /// 因此桥接表面固定为 <c>B8G8R8A8_UNORM</c> sRGB，在 GPU 内除掉 HDR 白电平并做 sRGB 编码后写入。
    /// </summary>
    private const string BridgeBlitShader = """
        Texture2D<float4> bridgeSource : register(t0);
        cbuffer BridgeBlitParams : register(b0)
        {
            float4 bridgeParams; // xy = 图集落点(物理像素), z = 1 / sdrWhiteScale, w = 保留
        };
        float4 BridgeBlitVS(uint id : SV_VertexID) : SV_Position
        {
            float2 uv = float2(id & 1, id >> 1);
            return float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
        }
        float3 BridgeLinearToSrgb(float3 c)
        {
            c = saturate(c);
            return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055;
        }
        float4 BridgeBlitPS(float4 position : SV_Position) : SV_Target
        {
            int2 coord = int2(position.xy) - int2(bridgeParams.xy);
            float3 linearRgb = bridgeSource.Load(int3(coord, 0)).rgb * bridgeParams.z;
            return float4(BridgeLinearToSrgb(linearRgb), 1.0);
        }
        """;

    /// <summary>局部玻璃桥接的一块表面:保存后台缓冲该矩形的 sRGB 编码像素,供玻璃画刷或桥接视觉直接取样。</summary>
    private sealed class GlassBridgeSlot
    {
        /// <summary>绘制表面。</summary>
        public required CompositionDrawingSurface Surface { get; init; }

        /// <summary>绘制入口(只在表面有效期内使用)。</summary>
        public required ICompositionDrawingSurfaceInteropWinUI Interop { get; init; }

        /// <summary>该表面在交换链后台缓冲中的源矩形(物理像素,已钳到视口)。</summary>
        public RectInt32 SourceRect { get; set; }
    }

    /// <summary><c>ID3D11Texture2D</c> 的 IID:绘制期直接要一块与本设备同享的纹理,不经过 DXGI 表面包装。</summary>
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    /// <summary>交给 XAML 取样源的合成图形设备(建在 <see cref="_device"/> 上)。</summary>
    private CompositionGraphicsDevice? _titleBarGraphicsDevice;

    /// <summary>标题栏取样表面;尺寸变化即换新实例,外壳按实例变化判断是否需要立刻提交一帧。</summary>
    private CompositionDrawingSurface? _titleBarSurface;

    /// <summary>取样表面的绘制入口;只在表面存在期间有效。</summary>
    private ICompositionDrawingSurfaceInteropWinUI? _titleBarSurfaceInterop;

    /// <summary>建立取样表面所用的合成器;换了合成器(重开窗口等)必须重建图形设备。</summary>
    private Compositor? _titleBarCompositor;

    /// <summary>取样表面的像素尺寸。</summary>
    private (uint Width, uint Height) _titleBarSurfaceSize;

    /// <summary>取样源创建或拷贝失败(不再重试):外壳据此回退到交换链内标题栏区段。</summary>
    private bool _titleBarSourceFailed;

    /// <summary>是否已记过一条取样源就位诊断(只记一次,避免每帧刷日志)。</summary>
    private bool _titleBarSourceLogged;

    /// <summary>标题栏取样源占用的显存字节;总记账在 <c>UpdateGpuBytes</c> 里合并。</summary>
    private long TitleBarSourceBytes;

    /// <summary>局部玻璃桥接槽位(按 <see cref="PrepareGlassBridgeSurfaces"/> 的矩形顺序)。</summary>
    private readonly List<GlassBridgeSlot> _glassBridgeSlots = new();

    /// <summary>玻璃桥接编码用的顶点着色器。</summary>
    private IComObject<ID3D11VertexShader>? _bridgeBlitVertex;

    /// <summary>玻璃桥接编码用的像素着色器。</summary>
    private IComObject<ID3D11PixelShader>? _bridgeBlitPixel;

    /// <summary>玻璃桥接编码常量缓冲。</summary>
    private IComObject<ID3D11Buffer>? _bridgeBlitParameters;

    /// <summary>常量缓冲 staging 数组(xy=落点, z=1/sdrWhiteScale)。</summary>
    private readonly float[] _bridgeBlitData = new float[4];

    /// <summary>后台缓冲局部拷贝到 SRV 的复用来源纹理(F16, 按各槽位最大宽高分配)。</summary>
    private IComObject<ID3D11Texture2D>? _bridgeCopyTexture;

    /// <summary>来源纹理的着色器资源视图。</summary>
    private IComObject<ID3D11ShaderResourceView>? _bridgeCopyView;

    /// <summary>来源纹理当前物理像素尺寸。</summary>
    private (uint Width, uint Height) _bridgeCopySize;

    /// <summary>玻璃桥接占用的显存字节;总记账在 <c>UpdateGpuBytes</c> 里合并。</summary>
    private long GlassBridgeBytes;

    /// <summary>玻璃桥接创建或拷贝失败后的失败态:外壳据此回退到交换链内亚克力圆饼。</summary>
    private bool _glassBridgeFailed;

    /// <summary>标题栏取样源是否已失败:失败后 <see cref="PrepareTitleBarSource"/> 一直返回 null,不回退重试。</summary>
    internal bool TitleBarSourceFailed => _titleBarSourceFailed;

    /// <summary>局部玻璃桥接是否已失败:失败后 <see cref="PrepareGlassBridgeSurfaces"/> 一直返回空列表,外壳据此回退到交换链内亚克力圆饼。</summary>
    internal bool GlassBridgeFailed => _glassBridgeFailed;

    /// <summary>
    /// 准备(或复用)标题栏取样表面:宽度取视口物理宽 <see cref="_pixelWidth"/>,高度按 <paramref name="heightPx"/>
    /// 钳到视口物理高。尺寸或合成器变化时换一块新表面 —— 外壳是按表面实例判断取样源是否变化的,原地 resize
    /// 不会触发提交一帧。面板尚未布局、已失败或已释放时返回 null(外壳据此不显示材质,布局后需再次调用)。
    /// </summary>
    /// <param name="compositor">承载标题栏材质的合成器(必须与可视树同一个)。</param>
    /// <param name="heightPx">条带高度(物理像素,含模糊要取样的外扩量)。</param>
    /// <returns>可交给 <c>CompositionSurfaceBrush</c> 的表面;不可用时为 null。</returns>
    internal ICompositionSurface? PrepareTitleBarSource(Compositor compositor, int heightPx)
    {
        if (_disposed || _titleBarSourceFailed || compositor is null) return null;
        if (!_laidOut || _pixelWidth == 0 || _pixelHeight == 0) return null;

        uint width = _pixelWidth;
        uint height = (uint)Math.Clamp(heightPx, 1, (int)_pixelHeight);
        try
        {
            if (_titleBarSurface is null
                || !ReferenceEquals(_titleBarCompositor, compositor)
                || _titleBarSurfaceSize != (width, height))
            {
                CreateTitleBarSource(compositor, width, height);
            }

            return _titleBarSurface;
        }
        catch (Exception ex)
        {
            FailTitleBarSource(ex);
            return null;
        }
    }

    /// <summary>
    /// 准备(或复用)局部玻璃桥接表面:每个矩形各自一块 F16 绘制表面,由外壳的
    /// <c>CompositionSurfaceBrush</c> 拉伸到对应控件位置,让玻璃画刷取到交换链里的真实主图。
    /// 矩形先钳到视口物理范围并跳过空矩形;尺寸与顺序未变时原地复用表面(只更新源矩形),换尺寸才重建。
    /// 每个结果带调用方请求序号(过滤空矩形后仍保留原序号),外壳据此区分栏底桥接与裸主图悬浮桥接。
    /// 尚未布局、已失败或已释放时返回空列表(外壳据此回退到交换链内亚克力圆饼)。
    /// </summary>
    /// <param name="compositor">承载玻璃材质的合成器(必须与可视树同一个)。</param>
    /// <param name="physicalRects">需要桥接的局部矩形(物理像素,视口左上为原点)。</param>
    /// <param name="changed">槽位重建或任一复用槽位的源矩形改变时为 true,外壳据此立刻提交一帧。</param>
    /// <returns>每块桥接表面、其在后台缓冲中的源矩形与请求序号。</returns>
    internal IReadOnlyList<(ICompositionSurface Surface, RectInt32 SourceRect, int RequestIndex)> PrepareGlassBridgeSurfaces(
        Compositor compositor, IReadOnlyList<RectInt32> physicalRects, out bool changed)
    {
        changed = false;
        if (_disposed || _glassBridgeFailed || compositor is null || physicalRects is null
            || !_laidOut || _pixelWidth == 0 || _pixelHeight == 0)
        {
            return Array.Empty<(ICompositionSurface, RectInt32, int)>();
        }

        try
        {
            var wanted = new List<(RectInt32 Rect, int RequestIndex)>(physicalRects.Count);
            for (var requestIndex = 0; requestIndex < physicalRects.Count; requestIndex++)
            {
                var rect = physicalRects[requestIndex];
                int left = Math.Clamp(rect.X, 0, (int)_pixelWidth);
                int top = Math.Clamp(rect.Y, 0, (int)_pixelHeight);
                int right = Math.Clamp(rect.X + rect.Width, 0, (int)_pixelWidth);
                int bottom = Math.Clamp(rect.Y + rect.Height, 0, (int)_pixelHeight);
                if (right <= left || bottom <= top)
                {
                    continue;
                }

                wanted.Add((new RectInt32(left, top, right - left, bottom - top), requestIndex));
            }

            if (wanted.Count == 0)
            {
                ReleaseGlassBridgeSurfaces();
                return Array.Empty<(ICompositionSurface, RectInt32, int)>();
            }

            EnsureTitleBarGraphicsDevice(compositor);
            bool reshape = wanted.Count != _glassBridgeSlots.Count;
            for (var index = 0; !reshape && index < wanted.Count; index++)
            {
                var slot = _glassBridgeSlots[index];
                var rect = wanted[index].Rect;
                reshape = slot.SourceRect.Width != rect.Width || slot.SourceRect.Height != rect.Height;
            }

            if (reshape)
            {
                foreach (var slot in _glassBridgeSlots)
                {
                    slot.Surface.Dispose();
                }

                _glassBridgeSlots.Clear();
                foreach (var (rect, _) in wanted)
                {
                    var surface = _titleBarGraphicsDevice!.CreateDrawingSurface2(
                        new SizeInt32(rect.Width, rect.Height), DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        DirectXAlphaMode.Premultiplied);
                    if (surface.PixelFormat != DirectXPixelFormat.B8G8R8A8UIntNormalized)
                    {
                        throw new InvalidOperationException(
                            $"玻璃桥接表面的像素格式是 {surface.PixelFormat},不是 B8G8R8A8UIntNormalized");
                    }

                    _glassBridgeSlots.Add(new GlassBridgeSlot
                    {
                        Surface = surface,
                        Interop = CastExtensions.As<ICompositionDrawingSurfaceInteropWinUI>(surface),
                        SourceRect = rect,
                    });
                }

                UpdateGlassBridgeBytes();
                changed = true;
            }
            else
            {
                for (var index = 0; index < wanted.Count; index++)
                {
                    var rect = wanted[index].Rect;
                    var slot = _glassBridgeSlots[index];
                    if (slot.SourceRect.X != rect.X || slot.SourceRect.Y != rect.Y
                        || slot.SourceRect.Width != rect.Width || slot.SourceRect.Height != rect.Height)
                    {
                        slot.SourceRect = rect;
                        changed = true;
                    }
                }
            }

            var result = new List<(ICompositionSurface, RectInt32, int)>(_glassBridgeSlots.Count);
            for (var index = 0; index < _glassBridgeSlots.Count; index++)
            {
                var slot = _glassBridgeSlots[index];
                result.Add((slot.Surface, slot.SourceRect, wanted[index].RequestIndex));
            }

            return result;
        }
        catch (Exception ex)
        {
            FailGlassBridge(ex);
            return Array.Empty<(ICompositionSurface, RectInt32, int)>();
        }
    }

    /// <summary>
    /// 建立取样源:先用本视图的 D3D11 设备在给定合成器上建图形设备,再由它建 F16 绘制表面。
    /// 设备与主交换链相同是「同设备直拷」的前提;表面 alpha 忽略(条带恒不透明,alpha 只由交换链决定)。
    /// 只是尺寸变化时复用图形设备、只换表面(合成器变了才重建设备)。
    /// </summary>
    /// <param name="compositor">合成器。</param>
    /// <param name="width">表面宽(物理像素)。</param>
    /// <param name="height">表面高(物理像素)。</param>
    private void CreateTitleBarSource(Compositor compositor, uint width, uint height)
    {
        EnsureTitleBarGraphicsDevice(compositor);

        try
        {
            _titleBarSurface = _titleBarGraphicsDevice!.CreateDrawingSurface2(
                new SizeInt32((int)width, (int)height), DirectXPixelFormat.R16G16B16A16Float, DirectXAlphaMode.Ignore);
            if (_titleBarSurface.PixelFormat != DirectXPixelFormat.R16G16B16A16Float)
            {
                throw new InvalidOperationException(
                    $"标题栏取样表面的像素格式是 {_titleBarSurface.PixelFormat},不是 R16G16B16A16Float");
            }

            _titleBarSurfaceInterop = CastExtensions.As<ICompositionDrawingSurfaceInteropWinUI>(_titleBarSurface);
            _titleBarSurfaceSize = (width, height);
            TitleBarSourceBytes = (long)width * height * TitleBarSourceBytesPerPixel;
            UpdateGpuBytes();
        }
        catch (Exception)
        {
            // 表面没建起来不能留半成品:放掉这块表面,图形设备在没有别的使用者时一起归还。
            _titleBarSurfaceInterop = null;
            _titleBarSurface = null;
            _titleBarSurfaceSize = default;
            TitleBarSourceBytes = 0;
            CloseGraphicsDeviceIfUnused();
            throw;
        }
    }

    /// <summary>
    /// 在给定合成器上用本视图的 D3D11 设备建合成图形设备(同一设备才能直拷);
    /// 标题栏取样与局部玻璃桥接共用这一份设备,合成器变化时旧设备连同其表面一起作废。
    /// </summary>
    /// <param name="compositor">合成器。</param>
    private void EnsureTitleBarGraphicsDevice(Compositor compositor)
    {
        if (_titleBarGraphicsDevice is not null && ReferenceEquals(_titleBarCompositor, compositor))
        {
            return;
        }

        if (_titleBarGraphicsDevice is not null)
        {
            // 合成器变了(重开窗口):旧设备名下的绘制表面全部作废。
            ReleaseGlassBridgeSurfacesCore();
            _titleBarSurfaceInterop = null;
            _titleBarSurface = null;
            _titleBarSurfaceSize = default;
            TitleBarSourceBytes = 0;
            var stale = _titleBarGraphicsDevice;
            _titleBarGraphicsDevice = null;
            _titleBarCompositor = null;
            CloseGraphicsDevice(stale);
        }

        var interop = CastExtensions.As<ICompositorInteropWinUI>(compositor);
        IntPtr deviceUnknown = Marshal.GetIUnknownForObject(_device.Object);
        try
        {
            interop.CreateGraphicsDevice(deviceUnknown, out var devicePointer).ThrowOnError();
            try
            {
                _titleBarGraphicsDevice = MarshalInspectable<CompositionGraphicsDevice>.FromAbi(devicePointer);
            }
            finally
            {
                // FromAbi 只取托管包装,ABI 那份引用仍归我们,必须自己释放。
                MarshalInspectable<CompositionGraphicsDevice>.DisposeAbi(devicePointer);
            }
        }
        finally
        {
            Marshal.Release(deviceUnknown);
        }

        _titleBarCompositor = compositor;
    }

    /// <summary>
    /// 把交换链缓冲顶部条带复制进取样表面:照片、栏底与输出色彩转换都已画完、<c>Present</c> 之前调用,
    /// 因此拷走的就是这一帧真正上屏的像素(颜色口径与主图完全一致,不需要再做一次转换)。
    /// 先解绑渲染目标再拷;目标纹理由合成器给出,必须按它返回的落点写(表面通常落在图集的一角)。
    /// 失败只记一次诊断并置 <see cref="TitleBarSourceFailed"/>,不再抛进渲染循环。
    /// </summary>
    private unsafe void CopyTitleBarSource()
    {
        if (_disposed || _titleBarSourceFailed) return;
        if (_titleBarSurfaceInterop is null || _titleBarSurfaceSize.Width == 0 || _titleBarSurfaceSize.Height == 0) return;

        // 表面还没跟上新的视口尺寸时只拷重叠部分,不越界也不重建(重建归 PrepareTitleBarSource)。
        uint width = Math.Min(_titleBarSurfaceSize.Width, _pixelWidth);
        uint height = Math.Min(_titleBarSurfaceSize.Height, _pixelHeight);
        if (width == 0 || height == 0) return;

        try
        {
            // 后台缓冲此刻是渲染目标,先解绑再当拷贝源。
            _context.Object.OMSetRenderTargets(0, null, null);
            var iid = IID_ID3D11Texture2D;
            _titleBarSurfaceInterop.BeginDraw(IntPtr.Zero, in iid, out var updateObject, out var updateOffset).ThrowOnError();
            try
            {
                CopySwapChainStrip(updateObject, updateOffset.X, updateOffset.Y, width, height);
            }
            finally
            {
                // BeginDraw 给出的那份引用归我们;提交这一块内容给合成器。
                Marshal.Release(updateObject);
                _titleBarSurfaceInterop.EndDraw().ThrowOnError();
            }
        }
        catch (Exception ex)
        {
            FailTitleBarSource(ex);
        }
    }

    /// <summary>
    /// 把各桥接矩形从交换链后台缓冲拷到 SRV 临时纹理并经 GPU 着色器编码为 sRGB <c>B8G8R8A8_UNORM</c>
    /// 写入各自绘制表面(照片、栏底与输出色彩转换都已画完、<c>Present</c> 之前调用)。
    /// 表面比当前视口大时只写重叠部分;失败只记一次诊断并置失败标志,不抛进渲染循环。
    /// </summary>
    private unsafe void CopyGlassBridgeSurfaces()
    {
        if (_disposed || _glassBridgeFailed || _glassBridgeSlots.Count == 0) return;
        if (_pixelWidth == 0 || _pixelHeight == 0) return;

        try
        {
            uint maxWidth = 0;
            uint maxHeight = 0;
            foreach (var slot in _glassBridgeSlots)
            {
                var source = slot.SourceRect;
                int left = Math.Clamp(source.X, 0, (int)_pixelWidth);
                int top = Math.Clamp(source.Y, 0, (int)_pixelHeight);
                int right = Math.Clamp(source.X + source.Width, 0, (int)_pixelWidth);
                int bottom = Math.Clamp(source.Y + source.Height, 0, (int)_pixelHeight);
                uint w = (uint)Math.Min(source.Width, Math.Max(0, right - left));
                uint h = (uint)Math.Min(source.Height, Math.Max(0, bottom - top));
                if (w > maxWidth) maxWidth = w;
                if (h > maxHeight) maxHeight = h;
            }

            if (maxWidth == 0 || maxHeight == 0) return;

            EnsureBridgeBlitResources();
            EnsureBridgeCopyTexture(maxWidth, maxHeight);

            float sdrWhiteScale = _outputTransform?.SdrWhiteScale is > 0f and var s ? s : 1f;
            float invSdrWhiteScale = 1f / sdrWhiteScale;

            // 后台缓冲此刻是渲染目标,先解绑再当拷贝源(标题栏取样可能已经解绑,重复解绑无副作用)。
            _context.Object.OMSetRenderTargets(0, null, null);
            _context.Object.PSSetShaderResources(0, 1, NoShaderResources);
            _context.Object.OMSetBlendState(null, OpaqueBlendFactor, uint.MaxValue);
            _context.Object.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            _context.Object.VSSetShader(_bridgeBlitVertex!.Object, null, 0);
            _context.Object.PSSetShader(_bridgeBlitPixel!.Object, null, 0);
            _context.Object.PSSetConstantBuffers(0, 1, [_bridgeBlitParameters!.Object]);

            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            var rtvDesc = new D3D11_RENDER_TARGET_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,
            };

            foreach (var slot in _glassBridgeSlots)
            {
                var source = slot.SourceRect;
                int left = Math.Clamp(source.X, 0, (int)_pixelWidth);
                int top = Math.Clamp(source.Y, 0, (int)_pixelHeight);
                int right = Math.Clamp(source.X + source.Width, 0, (int)_pixelWidth);
                int bottom = Math.Clamp(source.Y + source.Height, 0, (int)_pixelHeight);
                uint width = (uint)Math.Min(source.Width, Math.Max(0, right - left));
                uint height = (uint)Math.Min(source.Height, Math.Max(0, bottom - top));
                if (width == 0 || height == 0)
                {
                    continue;
                }

                var box = new Box3D
                {
                    Left = (uint)left,
                    Top = (uint)top,
                    Front = 0,
                    Right = (uint)left + width,
                    Bottom = (uint)top + height,
                    Back = 1,
                };
                _context.Object.CopySubresourceRegion(_bridgeCopyTexture!.Object, 0, 0, 0, 0,
                    backBuffer.Object, 0, (IntPtr)(&box));

                var iid = IID_ID3D11Texture2D;
                slot.Interop.BeginDraw(IntPtr.Zero, in iid, out var updateObject, out var updateOffset).ThrowOnError();
                try
                {
                    var target = (ID3D11Texture2D)Marshal.GetObjectForIUnknown(updateObject);
                    try
                    {
                        using var rtv = _device.Object.CreateRenderTargetView(target, rtvDesc);
                        _bridgeBlitData[0] = updateOffset.X;
                        _bridgeBlitData[1] = updateOffset.Y;
                        _bridgeBlitData[2] = invSdrWhiteScale;
                        _bridgeBlitData[3] = 0f;
                        fixed (float* pointer = _bridgeBlitData)
                        {
                            _context.Object.UpdateSubresource(_bridgeBlitParameters!.Object, 0, IntPtr.Zero,
                                (IntPtr)pointer, 0, 0);
                        }

                        _context.Object.OMSetRenderTargets(1, [rtv.Object], null);
                        _context.Object.RSSetViewports(1, [new D3D11_VIEWPORT
                        {
                            TopLeftX = updateOffset.X,
                            TopLeftY = updateOffset.Y,
                            Width = width,
                            Height = height,
                            MinDepth = 0,
                            MaxDepth = 1,
                        }]);
                        _context.Object.PSSetShaderResources(0, 1, [_bridgeCopyView!.Object]);
                        _context.Object.Draw(4, 0);
                        _context.Object.OMSetRenderTargets(0, null, null);
                        _context.Object.PSSetShaderResources(0, 1, NoShaderResources);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(target);
                    }
                }
                finally
                {
                    // BeginDraw 给出的那份引用归我们;提交这一块内容给合成器。
                    Marshal.Release(updateObject);
                    slot.Interop.EndDraw().ThrowOnError();
                }
            }
        }
        catch (Exception ex)
        {
            FailGlassBridge(ex);
        }
    }

    /// <summary>懒建玻璃桥接 sRGB 编码管线(VS/PS/常量缓冲)。</summary>
    private void EnsureBridgeBlitResources()
    {
        if (_bridgeBlitVertex is not null && _bridgeBlitPixel is not null && _bridgeBlitParameters is not null)
        {
            return;
        }

        DisposeBridgeBlitResources();
        var source = Encoding.UTF8.GetBytes(BridgeBlitShader);
        _bridgeBlitVertex = _device.CreateVertexShader(
            D3D11Functions.D3DCompile(source, "glass-bridge.hlsl", "BridgeBlitVS", "vs_5_0", 0));
        _bridgeBlitPixel = _device.CreatePixelShader(
            D3D11Functions.D3DCompile(source, "glass-bridge.hlsl", "BridgeBlitPS", "ps_5_0", 0));
        _bridgeBlitParameters = _device.CreateBuffer(new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(_bridgeBlitData.Length * sizeof(float)),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
        }, null);
    }

    /// <summary>按最大槽位尺寸建立或扩容桥接来源纹理(F16 SRV)。</summary>
    /// <param name="width">需要的最小宽(物理像素)。</param>
    /// <param name="height">需要的最小高(物理像素)。</param>
    private void EnsureBridgeCopyTexture(uint width, uint height)
    {
        if (_bridgeCopyTexture is not null && _bridgeCopySize.Width >= width && _bridgeCopySize.Height >= height)
        {
            return;
        }

        uint nextWidth = Math.Max(width, _bridgeCopySize.Width);
        uint nextHeight = Math.Max(height, _bridgeCopySize.Height);
        ReleaseBridgeCopyTexture();
        _bridgeCopyTexture = _device.CreateTexture2D(new D3D11_TEXTURE2D_DESC
        {
            Width = nextWidth,
            Height = nextHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        }, null);
        _bridgeCopyView = _device.CreateShaderResourceView(_bridgeCopyTexture, null);
        _bridgeCopySize = (nextWidth, nextHeight);
        UpdateGlassBridgeBytes();
    }

    /// <summary>释放桥接来源纹理与 SRV。</summary>
    private void ReleaseBridgeCopyTexture()
    {
        _bridgeCopyView?.Dispose();
        _bridgeCopyView = null;
        _bridgeCopyTexture?.Dispose();
        _bridgeCopyTexture = null;
        _bridgeCopySize = default;
    }

    /// <summary>释放玻璃桥接编码管线(视图销毁时调用)。</summary>
    private void DisposeBridgeBlitResources()
    {
        ReleaseBridgeCopyTexture();
        _bridgeBlitParameters?.Dispose();
        _bridgeBlitParameters = null;
        _bridgeBlitPixel?.Dispose();
        _bridgeBlitPixel = null;
        _bridgeBlitVertex?.Dispose();
        _bridgeBlitVertex = null;
    }

    /// <summary>汇总玻璃桥接绘制表面与来源纹理的显存占用并通知记账。</summary>
    private void UpdateGlassBridgeBytes()
    {
        long bytes = (long)_bridgeCopySize.Width * _bridgeCopySize.Height * 8;
        foreach (var slot in _glassBridgeSlots)
        {
            bytes += (long)slot.SourceRect.Width * slot.SourceRect.Height * GlassBridgeBytesPerPixel;
        }

        GlassBridgeBytes = bytes;
        if (!_disposed) UpdateGpuBytes();
    }


    /// <summary>在 <paramref name="updateObject"/> 上按落点做一次同格式的子资源拷贝(纯 GPU,不回读)。</summary>
    /// <param name="updateObject">BeginDraw 返回的资源指针(<c>ID3D11Texture2D</c>)。</param>
    /// <param name="offsetX">表面左上角在资源内的横向落点。</param>
    /// <param name="offsetY">表面左上角在资源内的纵向落点。</param>
    /// <param name="width">拷贝宽(物理像素)。</param>
    /// <param name="height">拷贝高(物理像素)。</param>
    private unsafe void CopySwapChainStrip(IntPtr updateObject, int offsetX, int offsetY, uint width, uint height)
    {
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        CopyBackBufferRegion(updateObject, offsetX, offsetY, 0, 0, width, height, backBuffer.Object);

        if (!_titleBarSourceLogged)
        {
            _titleBarSourceLogged = true;
            NativeStartupLog.Write(
                $"title bar source: {width}x{height}px 条带已进入取样表面,图集落点={offsetX},{offsetY}");
        }
    }

    /// <summary>
    /// 从交换链后台缓冲拷一块矩形到 <paramref name="updateObject"/> 的指定落点:同格式、纯 GPU、不回读。
    /// </summary>
    /// <param name="updateObject">BeginDraw 返回的资源指针(<c>ID3D11Texture2D</c>)。</param>
    /// <param name="destX">目标左上角横向落点。</param>
    /// <param name="destY">目标左上角纵向落点。</param>
    /// <param name="sourceX">源矩形左上角横坐标(物理像素)。</param>
    /// <param name="sourceY">源矩形左上角纵坐标(物理像素)。</param>
    /// <param name="width">拷贝宽(物理像素)。</param>
    /// <param name="height">拷贝高(物理像素)。</param>
    /// <param name="backBuffer">交换链后台缓冲纹理。</param>
    private unsafe void CopyBackBufferRegion(IntPtr updateObject, int destX, int destY,
        uint sourceX, uint sourceY, uint width, uint height, ID3D11Resource backBuffer)
    {
        var target = (ID3D11Texture2D)Marshal.GetObjectForIUnknown(updateObject);
        try
        {
            var box = new Box3D
            {
                Left = sourceX,
                Top = sourceY,
                Front = 0,
                Right = sourceX + width,
                Bottom = sourceY + height,
                Back = 1,
            };
            _context.Object.CopySubresourceRegion(target, 0, (uint)destX, (uint)destY, 0,
                backBuffer, 0, (IntPtr)(&box));
        }
        finally
        {
            // 只放掉 GetObjectForIUnknown 加的那份;BeginDraw 的引用由调用方释放。
            Marshal.ReleaseComObject(target);
        }
    }

    /// <summary>
    /// 释放取样源(标题栏隐藏、材质关闭与视图销毁时调用,可多次调用):放掉表面;
    /// 图形设备在没有玻璃桥接使用者时一并归还,记账同步清零。渲染循环随后的
    /// <see cref="CopyTitleBarSource"/> 直接空转。
    /// </summary>
    internal void ReleaseTitleBarSource()
    {
        _titleBarSurfaceInterop = null;
        _titleBarSurface = null;
        _titleBarSurfaceSize = default;
        if (TitleBarSourceBytes != 0)
        {
            TitleBarSourceBytes = 0;
            // 视图销毁时总记账随后整体清零,不必在这里回写。
            if (!_disposed) UpdateGpuBytes();
        }

        CloseGraphicsDeviceIfUnused();
    }

    /// <summary>
    /// 释放全部局部玻璃桥接表面(布局不需要桥接、桥接失败与视图销毁时调用,可多次调用):
    /// 放掉表面并清零记账;图形设备在没有标题栏取样使用者时一并归还。
    /// </summary>
    internal void ReleaseGlassBridgeSurfaces()
    {
        if (_glassBridgeSlots.Count == 0 && GlassBridgeBytes == 0)
        {
            // 失败可能发生在建表面之前:设备仍要在没有任何使用者时归还。
            CloseGraphicsDeviceIfUnused();
            return;
        }

        ReleaseGlassBridgeSurfacesCore();
        CloseGraphicsDeviceIfUnused();
        if (!_disposed) UpdateGpuBytes();
    }

    /// <summary>只丢玻璃桥接表面、来源纹理与记账,不碰图形设备(换合成器时由调用方统一关闭)。</summary>
    private void ReleaseGlassBridgeSurfacesCore()
    {
        foreach (var slot in _glassBridgeSlots)
        {
            slot.Surface.Dispose();
        }

        _glassBridgeSlots.Clear();
        ReleaseBridgeCopyTexture();
        GlassBridgeBytes = 0;
    }

    /// <summary>图形设备是否还有绘制表面使用者(标题栏取样或局部玻璃桥接)。</summary>
    private bool HasDrawingSurfaceUsers => _titleBarSurface is not null || _glassBridgeSlots.Count > 0;

    /// <summary>没有绘制表面使用者时关掉合成图形设备,归还它名下的绘制表面显存。</summary>
    private void CloseGraphicsDeviceIfUnused()
    {
        if (_titleBarGraphicsDevice is null || HasDrawingSurfaceUsers)
        {
            return;
        }

        var device = _titleBarGraphicsDevice;
        _titleBarGraphicsDevice = null;
        _titleBarCompositor = null;
        // 关掉图形设备才真正归还它名下的绘制表面显存;表面本身没有自己的关闭入口。
        CloseGraphicsDevice(device);
    }

    /// <summary>
    /// 关掉合成图形设备:它名下所有绘制表面的显存随之归还。WinAppSDK 投影不给这个类型暴露 <c>Close</c>,
    /// 只能自己 QI <see cref="IClosableWinUI"/>;取不到接口时只丢引用交给运行时回收,不向上抛。
    /// </summary>
    /// <param name="device">合成图形设备。</param>
    private static void CloseGraphicsDevice(CompositionGraphicsDevice device)
    {
        try
        {
            CastExtensions.As<IClosableWinUI>(device).Close().ThrowOnError();
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("title bar source close", ex);
        }
    }

    /// <summary>
    /// 取样源不可用:释放已建资源、置失败标志并记一条诊断。之后 <see cref="PrepareTitleBarSource"/> 一直返回
    /// null,外壳回退到交换链内标题栏区段;不再重试,避免每帧失败。
    /// </summary>
    /// <param name="error">失败原因。</param>
    private void FailTitleBarSource(Exception error)
    {
        if (_titleBarSourceFailed) return;
        _titleBarSourceFailed = true;
        try
        {
            ReleaseTitleBarSource();
        }
        catch (Exception)
        {
            // 收尾失败不影响失败标志本身。
        }

        NativeStartupLog.Fail("title bar source (Microsoft.UI.Composition.Interop)", error);
    }

    /// <summary>
    /// 玻璃桥接不可用:释放已建表面、置失败标志并记一条诊断。之后 <see cref="PrepareGlassBridgeSurfaces"/>
    /// 一直返回空列表,外壳回退到交换链内亚克力圆饼;失败后保持空列表,避免每帧重试。
    /// </summary>
    /// <param name="error">失败原因。</param>
    private void FailGlassBridge(Exception error)
    {
        if (_glassBridgeFailed) return;
        _glassBridgeFailed = true;
        try
        {
            ReleaseGlassBridgeSurfaces();
        }
        catch (Exception)
        {
            // 收尾失败不影响失败标志本身。
        }

        NativeStartupLog.Fail("glass photo bridge", error);
    }
}
