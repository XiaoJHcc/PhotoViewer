using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using PhotoViewer.Core.Design;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Effects;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 交互玻璃边缘高光的配色变体：中性白与勾选态的系统蓝。
/// </summary>
internal enum WindowsGlassHighlightVariant
{
    /// <summary>中性白高光（未选中的玻璃按钮与胶囊）。</summary>
    Neutral,

    /// <summary>偏白蓝边缘高光（相似聚类开关勾选态）。</summary>
    AccentBlue,
}

/// <summary>
/// Win2D 光栅化的交互玻璃边缘高光缓存：按 <see cref="Compositor"/> 懒建共享
/// <c>CompositionGraphicsDevice</c>，按物理像素尺寸与配色缓存 1 像素级预乘高光环。
/// 高光由 <c>ArithmeticCompositeEffect</c> 以 <c>Plus</c> 方式叠加在模糊背板上，
/// 因此表面保存的是「强度即预乘 alpha」的 BGRA8 加色贡献，而不是带自身透明的颜色。
/// 所有方法只在 UI 线程调用；生成失败只记一次诊断并返回 null，绝不向调用方抛异常。
/// </summary>
internal static class WindowsGlassHighlightCache
{
    /// <summary>高光表面缓存上限；超出后清空引用重建，避免长时间累积。</summary>
    private const int MaxCachedSurfaces = 64;

    /// <summary>BGRA8 预乘像素的字节数。</summary>
    private const int BytesPerPixel = 4;

    /// <summary>生成表面的像素格式，与 <c>CompositionDrawingSurface</c> 的预乘口径一致。</summary>
    private const DirectXPixelFormat SurfaceFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;

    /// <summary>双对角光源方向的两个分量（左上主弧与右下副弧共用）。</summary>
    private const float LightDirection = 0.70710678f;

    private static readonly object Gate = new();
    private static readonly List<CacheEntry> Entries = new(16);

    private static CanvasDevice? _canvasDevice;
    private static CompositionGraphicsDevice? _graphicsDevice;
    private static Compositor? _graphicsCompositor;
    private static CompositionDrawingSurface? _transparentSurface;
    private static Compositor? _transparentCompositor;
    private static bool _failureLogged;

    /// <summary>缓存的表面键：物理尺寸、圆角、栅格化比例与配色变体。</summary>
    private readonly record struct CacheKey(
        int WidthPx,
        int HeightPx,
        int RadiusPx10,
        int Scale100,
        WindowsGlassHighlightVariant Variant);

    /// <summary>缓存项：键与表面实例。</summary>
    /// <param name="Key">查询键。</param>
    /// <param name="Surface">高光绘制表面。</param>
    private sealed record CacheEntry(CacheKey Key, CompositionDrawingSurface Surface);

    /// <summary>
    /// 取 1×1 透明绘制表面，供高光尚未就绪时占位（<c>CompositionSurfaceBrush</c> 不能接受 null 表面）。
    /// 按合成器缓存并复用。
    /// </summary>
    /// <param name="compositor">承载玻璃画刷的合成器。</param>
    /// <returns>透明表面；Win2D 不可用时为 null。</returns>
    internal static CompositionDrawingSurface? TryGetTransparentSurface(Compositor compositor)
    {
        if (compositor is null)
        {
            return null;
        }

        lock (Gate)
        {
            try
            {
                if (_transparentSurface is not null && ReferenceEquals(_transparentCompositor, compositor))
                {
                    return _transparentSurface;
                }

                var device = EnsureGraphicsDevice(compositor);
                if (device is null)
                {
                    return null;
                }

                var surface = device.CreateDrawingSurface2(
                    new SizeInt32(1, 1), SurfaceFormat, DirectXAlphaMode.Premultiplied);
                using (var session = CanvasComposition.CreateDrawingSession(surface))
                {
                    session.Clear(Color.FromArgb(0, 0, 0, 0));
                }

                _transparentSurface = surface;
                _transparentCompositor = compositor;
                return surface;
            }
            catch (Exception ex)
            {
                Fail("transparent surface", ex);
                return null;
            }
        }
    }

    /// <summary>
    /// 取（或光栅化）指定几何与配色的高光表面。按物理像素空间逐点求圆角矩形 SDF 与梯度，
    /// 只遍历靠近边缘的细高光带，中部与远外部直接跳过。
    /// </summary>
    /// <param name="compositor">承载玻璃画刷的合成器。</param>
    /// <param name="widthPx">控件物理宽。</param>
    /// <param name="heightPx">控件物理高。</param>
    /// <param name="radiusPx">圆角半径（物理像素）。</param>
    /// <param name="scale">栅格化比例（DIP→物理像素），用于按 DPI 缩放线宽。</param>
    /// <param name="variant">高光配色变体。</param>
    /// <returns>高光表面；不可用时为 null。</returns>
    internal static CompositionDrawingSurface? TryGetHighlightSurface(Compositor compositor, int widthPx, int heightPx,
        float radiusPx, float scale, WindowsGlassHighlightVariant variant)
    {
        if (compositor is null || widthPx <= 0 || heightPx <= 0)
        {
            return null;
        }

        widthPx = Math.Max(1, widthPx);
        heightPx = Math.Max(1, heightPx);
        scale = scale > 0 ? scale : 1f;

        var key = new CacheKey(
            widthPx,
            heightPx,
            (int)MathF.Round(MathF.Max(0f, radiusPx) * 10f),
            (int)MathF.Round(scale * 100f),
            variant);

        lock (Gate)
        {
            try
            {
                var device = EnsureGraphicsDevice(compositor);
                if (device is null)
                {
                    return null;
                }

                foreach (var entry in Entries)
                {
                    if (entry.Key == key)
                    {
                        return entry.Surface;
                    }
                }

                var surface = device.CreateDrawingSurface2(
                    new SizeInt32(widthPx, heightPx), SurfaceFormat, DirectXAlphaMode.Premultiplied);
                var pixels = Rasterize(widthPx, heightPx, MathF.Max(0f, radiusPx), scale, variant);
                using (var bitmap = CanvasBitmap.CreateFromBytes(_canvasDevice!, pixels, widthPx, heightPx,
                           global::Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f,
                           CanvasAlphaMode.Premultiplied))
                using (var session = CanvasComposition.CreateDrawingSession(surface))
                {
                    session.DrawImage(bitmap);
                }

                if (Entries.Count >= MaxCachedSurfaces)
                {
                    // 只丢缓存引用:已有玻璃画刷仍引用着这些表面,销毁会让正在显示的玻璃变黑。
                    Entries.Clear();
                }

                Entries.Add(new CacheEntry(key, surface));
                return surface;
            }
            catch (Exception ex)
            {
                Fail("highlight surface", ex);
                return null;
            }
        }
    }

    /// <summary>
    /// 按合成器建立（或复用）Win2D 合成图形设备；换合成器时丢弃旧设备。
    /// 共享 <c>CanvasDevice</c> 只建一次。
    /// </summary>
    /// <param name="compositor">目标合成器。</param>
    /// <returns>合成图形设备；建立失败时为 null。</returns>
    private static CompositionGraphicsDevice? EnsureGraphicsDevice(Compositor compositor)
    {
        if (_graphicsDevice is not null && ReferenceEquals(_graphicsCompositor, compositor))
        {
            return _graphicsDevice;
        }

        _graphicsDevice = null;
        _graphicsCompositor = null;
        _transparentSurface = null;
        _transparentCompositor = null;
        // 旧合成器的表面不能再交给新画刷;只丢缓存引用,仍被引用的表面由合成器保活到画刷断开。
        Entries.Clear();
        _canvasDevice ??= CanvasDevice.GetSharedDevice();
        _graphicsDevice = CanvasComposition.CreateCompositionGraphicsDevice(compositor, _canvasDevice);
        _graphicsCompositor = compositor;
        return _graphicsDevice;
    }

    /// <summary>
    /// 光栅化一块 BGRA8 预乘高光环。颜色通道按强度预乘，交给 <c>Plus</c> 合成时只做加法。
    /// </summary>
    /// <param name="widthPx">表面宽（物理像素）。</param>
    /// <param name="heightPx">表面高（物理像素）。</param>
    /// <param name="radiusPx">圆角半径（物理像素）。</param>
    /// <param name="scale">栅格化比例。</param>
    /// <param name="variant">配色变体。</param>
    /// <returns>BGRA8 预乘像素（顶行在前）。</returns>
    private static byte[] Rasterize(int widthPx, int heightPx, float radiusPx, float scale,
        WindowsGlassHighlightVariant variant)
    {
        var pixels = new byte[widthPx * heightPx * BytesPerPixel];
        float halfWidth = widthPx * 0.5f;
        float halfHeight = heightPx * 0.5f;
        float radius = MathF.Min(radiusPx, MathF.Min(halfWidth, halfHeight));
        float gradientRadius = MathF.Min(radius * 1.5f, MathF.Min(halfWidth, halfHeight));

        // 按 macOS 原生玻璃按钮口径：1 DIP 细边缘高光，左上与右下对角对称，按 DPI 缩放保持同一物理观感。
        float coreWidth = MathF.Max(0.95f, 0.85f * scale);
        float coreFeather = MathF.Max(0.55f, 0.40f * scale);
        float interiorLimit = coreWidth + coreFeather + 1.0f;

        for (var y = 0; y < heightPx; y++)
        {
            float cy = (y + 0.5f) - halfHeight;
            for (var x = 0; x < widthPx; x++)
            {
                float cx = (x + 0.5f) - halfWidth;
                float sd = RoundedRectDistance(cx, cy, halfWidth, halfHeight, radius);
                if (sd > 1.0f)
                {
                    continue;
                }

                float distanceInside = MathF.Max(0f, -sd);
                if (distanceInside > interiorLimit)
                {
                    continue;
                }

                float insideMask = SmoothStep(0.5f, -0.5f, sd);
                if (insideMask <= 0f)
                {
                    continue;
                }

                var (gx, gy) = RoundedRectGradient(cx, cy, halfWidth, halfHeight, gradientRadius);
                float dot = (gx * LightDirection) + (gy * LightDirection);
                float coreProfile = 1f - SmoothStep(coreWidth, coreWidth + coreFeather, distanceInside);
                // 左上与右下对称峰值约 +0.18，暗侧自然归零（对照 macOS 实测：栏上 +47/255、黑底 +44/255）。
                float intensity = insideMask * coreProfile * (0.005f + (MathF.Abs(dot) * 0.18f));
                float alpha;
                float red;
                float green;
                float blue;
                if (variant == WindowsGlassHighlightVariant.AccentBlue)
                {
                    float bluePeak = Math.Clamp(intensity * 1.35f, 0f, 1f);
                    red = Math.Clamp(bluePeak * (200f / 255f), 0f, 1f);
                    green = Math.Clamp(bluePeak * (232f / 255f), 0f, 1f);
                    blue = bluePeak;
                    alpha = bluePeak;
                }
                else
                {
                    alpha = Math.Clamp(intensity, 0f, 1f);
                    red = alpha;
                    green = alpha;
                    blue = alpha;
                }

                int offset = ((y * widthPx) + x) * BytesPerPixel;
                pixels[offset] = ToByte(blue);
                pixels[offset + 1] = ToByte(green);
                pixels[offset + 2] = ToByte(red);
                pixels[offset + 3] = ToByte(alpha);
            }
        }

        return pixels;
    }

    /// <summary>精确圆角矩形有向距离场（内部为负），与 Android Backdrop 的 <c>sdRoundedRect</c> 同式。</summary>
    /// <param name="cx">相对中心的横坐标。</param>
    /// <param name="cy">相对中心的纵坐标。</param>
    /// <param name="halfWidth">半宽。</param>
    /// <param name="halfHeight">半高。</param>
    /// <param name="radius">圆角半径。</param>
    /// <returns>有向距离。</returns>
    private static float RoundedRectDistance(float cx, float cy, float halfWidth, float halfHeight, float radius)
    {
        float qx = MathF.Abs(cx) - (halfWidth - radius);
        float qy = MathF.Abs(cy) - (halfHeight - radius);
        float outside = MathF.Sqrt((MathF.Max(qx, 0f) * MathF.Max(qx, 0f)) + (MathF.Max(qy, 0f) * MathF.Max(qy, 0f))) - radius;
        float inside = MathF.Min(MathF.Max(qx, qy), 0f);
        return outside + inside;
    }

    /// <summary>
    /// 圆角矩形 SDF 的梯度（外法线方向），与 Android Backdrop 的 <c>gradSdRoundedRect</c> 同式；
    /// 梯度半径单独放大，让高光沿圆角更宽地铺开。
    /// </summary>
    /// <param name="cx">相对中心的横坐标。</param>
    /// <param name="cy">相对中心的纵坐标。</param>
    /// <param name="halfWidth">半宽。</param>
    /// <param name="halfHeight">半高。</param>
    /// <param name="gradientRadius">梯度圆角半径。</param>
    /// <returns>归一化梯度。</returns>
    private static (float X, float Y) RoundedRectGradient(float cx, float cy, float halfWidth, float halfHeight,
        float gradientRadius)
    {
        float qx = MathF.Abs(cx) - (halfWidth - gradientRadius);
        float qy = MathF.Abs(cy) - (halfHeight - gradientRadius);
        float signX = MathF.Sign(cx);
        float signY = MathF.Sign(cy);
        if (qx >= 0f || qy >= 0f)
        {
            float px = MathF.Max(qx, 0f);
            float py = MathF.Max(qy, 0f);
            float length = MathF.Sqrt((px * px) + (py * py));
            if (length <= 1e-6f)
            {
                return (0f, 0f);
            }

            return (signX * (px / length), signY * (py / length));
        }

        float gradX = qx >= qy ? 1f : 0f;
        return (signX * gradX, signY * (1f - gradX));
    }

    /// <summary>单调平滑阶跃，可用于反向边界（<paramref name="edge0"/> &gt; <paramref name="edge1"/>）。</summary>
    /// <param name="edge0">起点边界。</param>
    /// <param name="edge1">终点边界。</param>
    /// <param name="value">输入值。</param>
    /// <returns>0–1 平滑权重。</returns>
    private static float SmoothStep(float edge0, float edge1, float value)
    {
        float t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    /// <summary>0–1 强度转字节。</summary>
    /// <param name="value">强度。</param>
    /// <returns>0–255 字节。</returns>
    private static byte ToByte(float value) => (byte)Math.Clamp(MathF.Round(value * 255f), 0f, 255f);

    /// <summary>高光生成失败:记录一条诊断(只记一次)后交给占位表面。</summary>
    /// <param name="stage">失败阶段。</param>
    /// <param name="error">异常。</param>
    private static void Fail(string stage, Exception error)
    {
        if (_failureLogged)
        {
            return;
        }

        _failureLogged = true;
        NativeStartupLog.Fail("glass highlight " + stage, error);
    }
}

/// <summary>
/// 交互玻璃画刷（TOOLBAR-10、SHELL-12 的液态玻璃材质）：官方 Win2D 合成效果链把背板
/// 先提饱和、再高斯模糊、叠半透明染色，最后用 <c>ArithmeticCompositeEffect</c> 把预乘高光环
/// 以 <c>Plus</c> 加色叠上去。背板默认取 <c>CompositionBackdropBrush</c>（栏底 XAML 内容），
/// 浮在裸主图上时改取主图桥接表面（见 <see cref="SetExternalBackdrop"/>），不做折射。
/// 染色色随悬停/按下/勾选平滑过渡，高光环按控件物理几何缓存复用。
/// </summary>
internal sealed partial class WindowsGlassBrush : XamlCompositionBrushBase
{
    /// <summary>玻璃画刷的效果工厂缓存上限；换合成器时整体丢弃。</summary>
    private const int MaxCachedFactories = 8;

    /// <summary>染色过渡时长（毫秒），与按钮状态切换的节奏一致。</summary>
    private const double TintAnimationMilliseconds = 90;

    private static readonly List<FactoryEntry> Factories = new(4);
    private static readonly UISettings UiSettings = new();

    private Color _tintColor = Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
    private WindowsGlassHighlightVariant _highlightVariant = WindowsGlassHighlightVariant.Neutral;
    private float _blurAmount = 10f;
    private float _saturation = 1.45f;

    private CompositionEffectBrush? _effectBrush;
    private CompositionBackdropBrush? _backdropBrush;
    private CompositionSurfaceBrush? _highlightBrush;

    /// <summary>外部背板表面（主图桥接）：非空时玻璃的背板改用这块表面，而不是 XAML backdrop。</summary>
    private ICompositionSurface? _externalBackdropSurface;

    /// <summary>外部背板表面到控件局部 DIP 的映射（见 <see cref="SetExternalBackdrop"/>）。</summary>
    private Matrix3x2 _externalBackdropTransform = Matrix3x2.Identity;

    /// <summary>外部背板画刷；与效果画刷同生命周期。</summary>
    private CompositionSurfaceBrush? _externalBackdropBrush;

    /// <summary>当前“Backdrop”源是否已经切成外部背板表面。</summary>
    private bool _usingExternalBackdrop;

    private double _widthDip;
    private double _heightDip;
    private double _cornerRadiusDip;
    private double _rasterizationScale = 1;

    /// <summary>染色色；已连接时同步效果画刷，未连接时只记录待连接值。</summary>
    internal Color TintColor
    {
        get => _tintColor;
        set => SetTintColor(value);
    }

    /// <summary>高光配色变体；切换后立即刷新高光表面。</summary>
    internal WindowsGlassHighlightVariant HighlightVariant
    {
        get => _highlightVariant;
        set => SetHighlightVariant(value);
    }

    /// <summary>高斯模糊半径（DIP），默认 10。</summary>
    internal float BlurAmount
    {
        get => _blurAmount;
        set
        {
            if (MathF.Abs(_blurAmount - value) < 0.001f)
            {
                return;
            }

            _blurAmount = value;
            if (CompositionBrush is not null)
            {
                // 效果工厂按模糊半径缓存,换值只能重连一次。
                DisconnectEffect();
                OnConnected();
            }
        }
    }

    /// <summary>背板饱和度，默认 1.45。</summary>
    internal float Saturation
    {
        get => _saturation;
        set
        {
            if (MathF.Abs(_saturation - value) < 0.001f)
            {
                return;
            }

            _saturation = value;
            if (CompositionBrush is not null)
            {
                DisconnectEffect();
                OnConnected();
            }
        }
    }

    /// <summary>当前是否已连接效果画刷（供验收判断高光与染色是否真的生效）。</summary>
    internal bool IsConnected => _effectBrush is not null;

    /// <summary>
    /// 设置染色色。已连接时按需播放 90ms 颜色过渡，否则直接写入效果属性；
    /// 未连接（元素尚未进入可视树）时只记录，连接时使用。
    /// </summary>
    /// <param name="color">目标染色色（可半透明）。</param>
    /// <param name="animate">是否播放过渡（系统关闭动画时自动改为直写）。</param>
    internal void SetTintColor(Color color, bool animate = false)
    {
        _tintColor = color;
        FallbackColor = color;
        if (_effectBrush is not { } effectBrush)
        {
            return;
        }

        try
        {
            if (animate && AnimationsEnabled())
            {
                var animation = effectBrush.Compositor.CreateColorKeyFrameAnimation();
                animation.Duration = TimeSpan.FromMilliseconds(TintAnimationMilliseconds);
                animation.InsertKeyFrame(1f, color);
                effectBrush.StartAnimation("Tint.Color", animation);
            }
            else
            {
                effectBrush.StopAnimation("Tint.Color");
                effectBrush.Properties.InsertColor("Tint.Color", color);
            }
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("glass tint", ex);
        }
    }

    /// <summary>切换高光配色变体并刷新表面（勾选态的系统蓝、未选中态的中性白）。</summary>
    /// <param name="variant">配色变体。</param>
    internal void SetHighlightVariant(WindowsGlassHighlightVariant variant)
    {
        if (_highlightVariant == variant)
        {
            return;
        }

        _highlightVariant = variant;
        RefreshHighlightSurface();
    }

    /// <summary>
    /// 设置外部背板表面（主图桥接）。非空时玻璃的“Backdrop”源切成这块表面，画刷只按
    /// <paramref name="transform"/> 把它映射回控件局部坐标；空值切回 XAML backdrop。
    /// 未连接时只记录，连接时按记录值建立初始源；已连接时懒建表面画刷并就地改源。
    /// </summary>
    /// <param name="surface">外部背板表面；null 表示切回默认 backdrop。</param>
    /// <param name="transform">表面像素到控件局部 DIP 的映射。</param>
    internal void SetExternalBackdrop(ICompositionSurface? surface, Matrix3x2 transform)
    {
        _externalBackdropSurface = surface;
        _externalBackdropTransform = transform;
        if (_effectBrush is not { } effectBrush)
        {
            return;
        }

        try
        {
            if (surface is not null)
            {
                _externalBackdropBrush ??= effectBrush.Compositor.CreateSurfaceBrush();
                var brush = _externalBackdropBrush;
                brush.Stretch = CompositionStretch.None;
                brush.HorizontalAlignmentRatio = 0f;
                brush.VerticalAlignmentRatio = 0f;
                brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;
                if (!ReferenceEquals(brush.Surface, surface))
                {
                    brush.Surface = surface;
                }

                if (brush.TransformMatrix != transform)
                {
                    brush.TransformMatrix = transform;
                }

                if (!_usingExternalBackdrop)
                {
                    effectBrush.SetSourceParameter("Backdrop", brush);
                    _usingExternalBackdrop = true;
                }
            }
            else
            {
                if (_usingExternalBackdrop && _backdropBrush is { } backdrop)
                {
                    effectBrush.SetSourceParameter("Backdrop", backdrop);
                    _usingExternalBackdrop = false;
                }

                if (_externalBackdropBrush is not null)
                {
                    _externalBackdropBrush.Surface = null;
                }
            }
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("glass external backdrop", ex);
        }
    }

    /// <summary>
    /// 更新控件几何（DIP）：记录后按物理像素向缓存要高光表面；尚未连接时只记录，
    /// 连接时统一按当前几何取表面。
    /// </summary>
    /// <param name="widthDip">控件宽（DIP）。</param>
    /// <param name="heightDip">控件高（DIP）。</param>
    /// <param name="cornerRadiusDip">圆角半径（DIP）。</param>
    /// <param name="rasterizationScale">栅格化比例。</param>
    internal void UpdateGeometry(double widthDip, double heightDip, double cornerRadiusDip, double rasterizationScale)
    {
        double nextWidth = Math.Max(0, widthDip);
        double nextHeight = Math.Max(0, heightDip);
        double nextCorner = Math.Max(0, cornerRadiusDip);
        double nextScale = rasterizationScale > 0 ? rasterizationScale : 1;
        if (Math.Abs(_widthDip - nextWidth) < 0.01
            && Math.Abs(_heightDip - nextHeight) < 0.01
            && Math.Abs(_cornerRadiusDip - nextCorner) < 0.01
            && Math.Abs(_rasterizationScale - nextScale) < 0.001)
        {
            return;
        }

        _widthDip = nextWidth;
        _heightDip = nextHeight;
        _cornerRadiusDip = nextCorner;
        _rasterizationScale = nextScale;
        RefreshHighlightSurface();
    }

    /// <inheritdoc/>
    protected override void OnConnected()
    {
        Compositor? compositor = null;
        try
        {
            compositor = CompositionTarget.GetCompositorForCurrentThread();
            DisconnectEffect();
            var factory = GetEffectFactory(compositor);
            var effectBrush = factory.CreateBrush();
            _backdropBrush = compositor.CreateBackdropBrush();
            _highlightBrush = compositor.CreateSurfaceBrush();
            _highlightBrush.Stretch = CompositionStretch.Fill;
            _highlightBrush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;

            var surface = ResolveHighlightSurface(compositor)
                          ?? WindowsGlassHighlightCache.TryGetTransparentSurface(compositor);
            if (surface is not null)
            {
                _highlightBrush.Surface = surface;
            }

            if (_externalBackdropSurface is { } externalSurface)
            {
                // 主图桥接表面：玻璃直接取样交换链里的真实照片，Backdrop 源指向桥接表面而非 XAML 背板。
                _externalBackdropBrush ??= compositor.CreateSurfaceBrush();
                var externalBrush = _externalBackdropBrush;
                externalBrush.Stretch = CompositionStretch.None;
                externalBrush.HorizontalAlignmentRatio = 0f;
                externalBrush.VerticalAlignmentRatio = 0f;
                externalBrush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;
                externalBrush.Surface = externalSurface;
                externalBrush.TransformMatrix = _externalBackdropTransform;
                effectBrush.SetSourceParameter("Backdrop", externalBrush);
                _usingExternalBackdrop = true;
            }
            else
            {
                effectBrush.SetSourceParameter("Backdrop", _backdropBrush);
                _usingExternalBackdrop = false;
            }

            effectBrush.SetSourceParameter("Highlight", _highlightBrush);
            effectBrush.Properties.InsertColor("Tint.Color", _tintColor);
            _effectBrush = effectBrush;
            FallbackColor = _tintColor;
            CompositionBrush = effectBrush;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("glass brush (Microsoft.Graphics.Canvas.UI.Composition)", ex);
            DisconnectEffect();
            if (compositor is null)
            {
                CompositionBrush = null;
                return;
            }

            try
            {
                CompositionBrush = compositor.CreateColorBrush(_tintColor);
            }
            catch (Exception fallbackError)
            {
                NativeStartupLog.Fail("glass brush fallback", fallbackError);
                CompositionBrush = null;
            }
        }
    }

    /// <inheritdoc/>
    protected override void OnDisconnected()
    {
        DisconnectEffect();
        CompositionBrush = null;
    }

    /// <summary>释放本画刷独占的效果画刷、背板画刷与表面画刷（共享缓存表面不在此释放）。</summary>
    private void DisconnectEffect()
    {
        _effectBrush?.Dispose();
        _effectBrush = null;
        _backdropBrush?.Dispose();
        _backdropBrush = null;
        _highlightBrush?.Dispose();
        _highlightBrush = null;
        _externalBackdropBrush?.Dispose();
        _externalBackdropBrush = null;
        // 外部表面与映射保留：重连时按记录值恢复取样源。
        _usingExternalBackdrop = false;
    }

    /// <summary>按当前合成器、模糊半径与饱和度取（或建立）效果工厂；工厂在缓存里跨画刷复用。</summary>
    /// <param name="compositor">合成器。</param>
    /// <returns>效果工厂。</returns>
    private CompositionEffectFactory GetEffectFactory(Compositor compositor)
    {
        for (var index = Factories.Count - 1; index >= 0; index--)
        {
            var entry = Factories[index];
            if (!ReferenceEquals(entry.Compositor, compositor))
            {
                continue;
            }

            if (MathF.Abs(entry.BlurAmount - _blurAmount) < 0.001f
                && MathF.Abs(entry.Saturation - _saturation) < 0.001f)
            {
                return entry.Factory;
            }
        }

        // 换合成器(重开窗口)时旧工厂失效,整体丢弃;同一合成器只保留最近几种配方。
        if (Factories.Count > 0 && !ReferenceEquals(Factories[0].Compositor, compositor))
        {
            foreach (var entry in Factories)
            {
                entry.Factory.Dispose();
            }

            Factories.Clear();
        }
        else if (Factories.Count >= MaxCachedFactories)
        {
            Factories[0].Factory.Dispose();
            Factories.RemoveAt(0);
        }

        var factory = compositor.CreateEffectFactory(BuildEffect(), ["Tint.Color"]);
        Factories.Add(new FactoryEntry(compositor, _blurAmount, _saturation, factory));
        return factory;
    }

    /// <summary>
    /// 官方 Win2D 合成效果链：背板 → 提饱和 → 高斯模糊 → 染色 SourceOver → 高光算术加色。
    /// 只使用 <c>CompositionEffectSourceParameter</c> 暴露背板与高光两个源。
    /// </summary>
    /// <returns>可交给 <c>CompositionEffectFactory</c> 的效果图。</returns>
    private IGraphicsEffect BuildEffect()
    {
        var backdrop = new CompositionEffectSourceParameter("Backdrop");
        var highlight = new CompositionEffectSourceParameter("Highlight");
        var vibrance = new SaturationEffect
        {
            Name = "Vibrancy",
            Source = backdrop,
            Saturation = _saturation,
        };
        var blur = new GaussianBlurEffect
        {
            Name = "Blur",
            Source = vibrance,
            BlurAmount = _blurAmount,
            BorderMode = EffectBorderMode.Hard,
            Optimization = EffectOptimization.Balanced,
        };
        var tinted = new CompositeEffect
        {
            Name = "Tinted",
            Mode = CanvasComposite.SourceOver,
            Sources =
            {
                blur,
                new ColorSourceEffect { Name = "Tint", Color = _tintColor },
            },
        };
        return new ArithmeticCompositeEffect
        {
            Name = "Glass",
            MultiplyAmount = 0f,
            Source1Amount = 1f,
            Source2Amount = 1f,
            Offset = 0f,
            ClampOutput = true,
            Source1 = tinted,
            Source2 = highlight,
        };
    }

    /// <summary>
    /// 按当前几何向高光缓存要表面；几何尚未布局时返回 1×1 透明占位。
    /// </summary>
    /// <param name="compositor">合成器。</param>
    /// <returns>高光表面或占位表面；都不可用时为 null。</returns>
    private CompositionDrawingSurface? ResolveHighlightSurface(Compositor compositor)
    {
        if (_widthDip <= 0 || _heightDip <= 0)
        {
            return WindowsGlassHighlightCache.TryGetTransparentSurface(compositor);
        }

        int widthPx = Math.Max(1, (int)Math.Round(_widthDip * _rasterizationScale));
        int heightPx = Math.Max(1, (int)Math.Round(_heightDip * _rasterizationScale));
        float radiusPx = (float)(_cornerRadiusDip * _rasterizationScale);
        return WindowsGlassHighlightCache.TryGetHighlightSurface(compositor, widthPx, heightPx, radiusPx,
                   (float)_rasterizationScale, _highlightVariant)
               ?? WindowsGlassHighlightCache.TryGetTransparentSurface(compositor);
    }

    /// <summary>已连接且几何有效时刷新高光表面；未连接时只记录几何。</summary>
    private void RefreshHighlightSurface()
    {
        if (_highlightBrush is not { } highlightBrush)
        {
            return;
        }

        var compositor = highlightBrush.Compositor;
        if (compositor is null)
        {
            return;
        }

        try
        {
            var surface = ResolveHighlightSurface(compositor);
            if (surface is not null)
            {
                highlightBrush.Surface = surface;
            }
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("glass highlight surface", ex);
        }
    }

    /// <summary>系统是否允许动画（关闭动画时染色直接落值）。</summary>
    /// <returns>允许动画时为 true。</returns>
    private static bool AnimationsEnabled()
    {
        try
        {
            return UiSettings.AnimationsEnabled;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>效果工厂缓存项：合成器身份、模糊半径、饱和度与工厂实例。</summary>
    /// <param name="Compositor">工厂所属合成器。</param>
    /// <param name="BlurAmount">模糊半径。</param>
    /// <param name="Saturation">饱和度。</param>
    /// <param name="Factory">效果工厂。</param>
    private sealed record FactoryEntry(Compositor Compositor, float BlurAmount, float Saturation,
        CompositionEffectFactory Factory);
}

/// <summary>
/// 列布局胶片栏顶部渐糊：官方 Composition 背板模糊链（<c>CompositionBackdropBrush</c> →
/// <c>GaussianBlurEffect</c>）叠一层相对坐标线性渐变不透明度遮罩，挂到宿主元素的
/// <c>ElementChildVisual</c> 上。半径与过渡高度取
/// <see cref="DesignTokens.FilmTopEdgeBlurRadius"/> 与 <see cref="DesignTokens.FilmTopEdgeBlurTransitionHeight"/>，
/// 渐隐从「高度 - 过渡高度」开始按 smoothstep 降到 0，让滚动上来的卡片在筛选区下方柔和淡出。
/// 全部方法只在 UI 线程调用；构造或配置失败只记诊断并降级为无模糊，绝不向调用方抛异常。
/// </summary>
internal sealed class WindowsFilmstripTopEdgeBlur : IDisposable
{
    /// <summary>顶部渐隐用到的平滑停靠点数量（含实心段终点与两端）。</summary>
    private const int GradientStopCount = 5;

    /// <summary>承载模糊视觉的宿主元素。</summary>
    private UIElement? _host;

    /// <summary>本实例所属合成器。</summary>
    private Compositor? _compositor;

    /// <summary>背板取样画刷。</summary>
    private CompositionBackdropBrush? _backdropBrush;

    /// <summary>模糊效果工厂。</summary>
    private CompositionEffectFactory? _effectFactory;

    /// <summary>模糊效果画刷。</summary>
    private CompositionEffectBrush? _effectBrush;

    /// <summary>不透明度遮罩（顶部实心、底部渐隐）。</summary>
    private CompositionLinearGradientBrush? _maskBrush;

    /// <summary>效果画刷与遮罩的合成。</summary>
    private CompositionMaskBrush? _maskedBrush;

    /// <summary>挂在宿主元素上的模糊视觉。</summary>
    private SpriteVisual? _visual;

    /// <summary>最近一次配置的宽度（DIP）。</summary>
    private double _width = double.NaN;

    /// <summary>最近一次配置的高度（DIP）。</summary>
    private double _height = double.NaN;

    /// <summary>最近一次配置的实心段占比。</summary>
    private float _solidRatio = float.NaN;

    /// <summary>是否已释放。</summary>
    private bool _disposed;

    /// <summary>配置失败后保持无模糊降级。</summary>
    private bool _failed;

    /// <summary>
    /// 在宿主元素上建立顶部渐糊视觉；宿主只负责给出位置，尺寸由 <see cref="Configure"/> 更新。
    /// </summary>
    /// <param name="host">承载模糊视觉的元素（列布局文件栏顶部的透明命中层）。</param>
    internal WindowsFilmstripTopEdgeBlur(UIElement host)
    {
        _host = host;
        try
        {
            _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            _backdropBrush = _compositor.CreateBackdropBrush();
            _effectFactory = _compositor.CreateEffectFactory(new GaussianBlurEffect
            {
                Name = "FilmTopEdgeBlur",
                Source = new CompositionEffectSourceParameter("Backdrop"),
                BlurAmount = (float)DesignTokens.FilmTopEdgeBlurRadius,
                BorderMode = EffectBorderMode.Hard,
                Optimization = EffectOptimization.Balanced,
            });
            _effectBrush = _effectFactory.CreateBrush();
            _effectBrush.SetSourceParameter("Backdrop", _backdropBrush);

            _maskBrush = _compositor.CreateLinearGradientBrush();
            _maskBrush.MappingMode = CompositionMappingMode.Relative;
            _maskBrush.StartPoint = new Vector2(0f, 0f);
            _maskBrush.EndPoint = new Vector2(0f, 1f);

            _maskedBrush = _compositor.CreateMaskBrush();
            _maskedBrush.Source = _effectBrush;
            _maskedBrush.Mask = _maskBrush;

            _visual = _compositor.CreateSpriteVisual();
            _visual.Brush = _maskedBrush;
            _visual.IsVisible = false;
            ElementCompositionPreview.SetElementChildVisual(host, _visual);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("filmstrip top edge blur", ex);
            Dispose();
        }
    }

    /// <summary>
    /// 按宿主当前尺寸更新视觉大小与渐隐停靠点：顶部到「高度 - 过渡高度」满强度，
    /// 再按 smoothstep 平滑降到 0。尺寸与占比都没变时不重建渐变。
    /// </summary>
    /// <param name="width">宿主宽（DIP）。</param>
    /// <param name="height">宿主高（DIP）。</param>
    internal void Configure(double width, double height)
    {
        if (_disposed || _failed || _visual is not { } visual || _maskBrush is not { } maskBrush
            || _compositor is not { } compositor)
        {
            return;
        }

        try
        {
            width = Math.Max(0, width);
            height = Math.Max(1, height);
            double solidEnd = Math.Max(0, height - DesignTokens.FilmTopEdgeBlurTransitionHeight);
            float solidRatio = (float)Math.Clamp(solidEnd / Math.Max(1, height), 0, 1);
            if (Math.Abs(_width - width) < 0.01
                && Math.Abs(_height - height) < 0.01
                && Math.Abs(_solidRatio - solidRatio) < 0.0001f)
            {
                // 尺寸未变时不重建渐变，但仍要恢复显示（行布局/关闭透明效果时曾 Hide）。
                visual.IsVisible = true;
                return;
            }

            _width = width;
            _height = height;
            _solidRatio = solidRatio;

            var stops = maskBrush.ColorStops;
            stops.Clear();
            stops.Add(compositor.CreateColorGradientStop(0f, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
            stops.Add(compositor.CreateColorGradientStop(solidRatio, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
            for (var step = 1; step < GradientStopCount - 1; step++)
            {
                float t = step / (float)(GradientStopCount - 2);
                float alpha = 1f - (t * t * (3f - (2f * t)));
                byte value = (byte)Math.Clamp((int)Math.Round(alpha * 255), 0, 255);
                stops.Add(compositor.CreateColorGradientStop(
                    solidRatio + ((1f - solidRatio) * t), Color.FromArgb(value, 0xFF, 0xFF, 0xFF)));
            }

            visual.Size = new Vector2((float)width, (float)height);
            visual.IsVisible = true;
        }
        catch (Exception ex)
        {
            _failed = true;
            _width = double.NaN;
            _height = double.NaN;
            _solidRatio = float.NaN;
            NativeStartupLog.Fail("filmstrip top edge blur configure", ex);
            Hide();
        }
    }

    /// <summary>收起模糊（行布局、栏位隐藏或系统关闭透明效果时调用）。</summary>
    internal void Hide()
    {
        if (_disposed || _visual is not { } visual)
        {
            return;
        }

        try
        {
            visual.IsVisible = false;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("filmstrip top edge blur hide", ex);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_host is { } host)
        {
            try
            {
                ElementCompositionPreview.SetElementChildVisual(host, null);
            }
            catch (Exception)
            {
                // 窗口已关闭时宿主可能已脱离可视树，解除绑定失败不影响后续释放。
            }

            _host = null;
        }

        _visual?.Dispose();
        _visual = null;
        _maskedBrush?.Dispose();
        _maskedBrush = null;
        _maskBrush?.Dispose();
        _maskBrush = null;
        _effectBrush?.Dispose();
        _effectBrush = null;
        _effectFactory?.Dispose();
        _effectFactory = null;
        _backdropBrush?.Dispose();
        _backdropBrush = null;
        _compositor = null;
    }
}
