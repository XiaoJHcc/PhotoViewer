using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DirectN;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Shared;
using PhotoViewer.Windows.Core;
using SkiaSharp;
using Windows.Foundation;
using WinRT;

namespace PhotoViewer.Windows.Native;

#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
internal sealed partial class WindowsPhotoView
{
    internal (int Recent, long Spare, long Staging, long Total) TextureMemoryForChecks
        => (_textureCache.RecentCount, _textureCache.SpareBytes, _stagedUpload?.Bytes ?? 0,
            System.Threading.Interlocked.Read(ref _gpuBytes));
}
#endif

/// <summary>
/// WinUI 3 的 <c>ISwapChainPanelNative</c>。DirectN 只带 UWP 版本的 IID(<c>f92f19d2-…</c>),
/// WinUI 3 是另一个接口(IID 见 <c>microsoft.ui.xaml.media.dxinterop.h</c>),必须自行声明。
/// 取接口只能显式调 <c>WinRT.CastExtensions.As&lt;T&gt;(panel)</c>:<c>SwapChainPanel</c> 自带同名静态
/// <c>As&lt;T&gt;</c>,写成 <c>panel.As&lt;T&gt;()</c> 会绑定到它并 QI 失败(实测 InvalidCastException)。
/// </summary>
[ComImport]
[Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISwapChainPanelNativeWinUI
{
    /// <summary>把合成交换链交给 XAML 合成器;传 null 表示脱开。</summary>
    /// <param name="swapChain">合成交换链</param>
    /// <returns>HRESULT。</returns>
    [PreserveSig]
    HRESULT SetSwapChain(IDXGISwapChain? swapChain);
}

/// <summary>
/// 交换链内亚克力的配方:WinUI <c>AcrylicBrush</c> 的运行时取值(<c>TintColor</c> / <c>TintOpacity</c> /
/// <c>TintLuminosityOpacity</c> / <c>FallbackColor</c>),栏位背景和浮动按钮衬底的亮度层不透明度受设计令牌限制。
/// </summary>
internal readonly struct AcrylicBackdropRecipe
{
    /// <summary>构建配方。</summary>
    /// <param name="tint">TintColor(sRGB 分量,0–1)。</param>
    /// <param name="tintOpacity">TintOpacity。</param>
    /// <param name="luminosityOpacity">TintLuminosityOpacity;负值表示主题画刷没有设置亮度层。</param>
    /// <param name="fallbackLinear">FallbackColor(线性 scRGB 分量,0–1),亮度层缺失时整条带用它。</param>
    public AcrylicBackdropRecipe((float R, float G, float B) tint, float tintOpacity, float luminosityOpacity,
        (float R, float G, float B) fallbackLinear)
    {
        Tint = tint;
        TintOpacity = tintOpacity;
        LuminosityOpacity = luminosityOpacity;
        FallbackLinear = fallbackLinear;
    }

    /// <summary>TintColor(sRGB 0–1);亮度层与颜色层的源色都用它。</summary>
    public (float R, float G, float B) Tint { get; }

    /// <summary>TintOpacity:颜色层不透明度。</summary>
    public float TintOpacity { get; }

    /// <summary>TintLuminosityOpacity:亮度层不透明度;负值表示未设置,此时退化为 FallbackColor 纯色带。</summary>
    public float LuminosityOpacity { get; }

    /// <summary>FallbackColor(线性 scRGB),亮度层缺失时的纯色带颜色。</summary>
    public (float R, float G, float B) FallbackLinear { get; }

    /// <summary>是否有亮度层(主题画刷设置了 <c>TintLuminosityOpacity</c>)。</summary>
    public bool HasLuminosityLayer => LuminosityOpacity >= 0;

    /// <summary>WinUI 亚克力噪点层不透明度(AcrylicBrush 的 sc_noiseOpacity)。</summary>
    public const float NoiseOpacity = 0.02f;

    /// <summary>WinUI 噪点纹理的平均灰度(NoiseAsset_256x256 六级灰阶的均值,约 128/255)。</summary>
    private const float NoiseMean = 0.503f;

    /// <summary>
    /// 背板是一整块 FallbackColor 时的亚克力结果(sRGB 0–1,含噪点均值):XAML 侧铺亚克力时用它对齐底色,
    /// 交换链内的区段在没有亮度层时也落在同一个值上。与着色器 <c>BandTint</c> 同一套混合。
    /// </summary>
    /// <returns>sRGB 分量。</returns>
    public (float R, float G, float B) SeamColor()
    {
        var fallback = (Encode(FallbackLinear.R), Encode(FallbackLinear.G), Encode(FallbackLinear.B));
        if (!HasLuminosityLayer)
        {
            return fallback;
        }

        var tintLuminance = Luminance(Tint);
        var step1 = Lerp(fallback, SetLuminance(fallback, tintLuminance), LuminosityOpacity);
        var step2 = Lerp(step1, SetLuminance(Tint, Luminance(step1)), TintOpacity);
        return Lerp(step2, (NoiseMean, NoiseMean, NoiseMean), NoiseOpacity);
    }

    private static float Encode(float linear)
    {
        linear = Math.Clamp(linear, 0f, 1f);
        return linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    private static float Luminance((float R, float G, float B) c) => 0.3f * c.R + 0.59f * c.G + 0.11f * c.B;

    private static (float R, float G, float B) Lerp((float R, float G, float B) a, (float R, float G, float B) b, float t)
        => (a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);

    /// <summary>W3C 合成规范的 SetLum + ClipColor(与着色器 bandSetLuminance 一致)。</summary>
    private static (float R, float G, float B) SetLuminance((float R, float G, float B) c, float l)
    {
        var d = l - Luminance(c);
        float r = c.R + d, g = c.G + d, b = c.B + d;
        var lo = MathF.Min(r, MathF.Min(g, b));
        var hi = MathF.Max(r, MathF.Max(g, b));
        if (lo < 0)
        {
            var k = l / MathF.Max(l - lo, 1e-5f);
            (r, g, b) = (l + (r - l) * k, l + (g - l) * k, l + (b - l) * k);
        }

        if (hi > 1)
        {
            var k = (1 - l) / MathF.Max(hi - l, 1e-5f);
            (r, g, b) = (l + (r - l) * k, l + (g - l) * k, l + (b - l) * k);
        }

        return (Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
    }

    /// <summary>与另一份配方的取值是否一致(避免重复重绘)。</summary>
    /// <param name="other">另一份配方。</param>
    /// <returns>全部取值相同返回 true。</returns>
    public bool NearlyEquals(AcrylicBackdropRecipe other)
        => Tint == other.Tint
            && Math.Abs(TintOpacity - other.TintOpacity) < 1e-4
            && Math.Abs(LuminosityOpacity - other.LuminosityOpacity) < 1e-4
            && FallbackLinear == other.FallbackLinear;
}

/// <summary>
/// 交换链内的一段亚克力背板:矩形取本视图的 DIP 坐标(栏位背景、标题栏与浮动按钮衬底),
/// 圆角半径同样以 DIP 给出,绘制时按物理倍率换算并做约 1 物理像素的抗锯齿。
/// </summary>
/// <param name="Bounds">区域(本视图 DIP 坐标)。</param>
/// <param name="CornerRadius">圆角半径(DIP);0 表示直角矩形。</param>
/// <param name="IsTitleBar">标题栏采用独立校准的亮度层。</param>
internal readonly record struct BackdropRegion(Rect Bounds, double CornerRadius, bool IsTitleBar = false);

/// <summary>
/// GPU 照片表面:D3D11 + DXGI 合成翻转链(<c>R16G16B16A16_FLOAT</c>),
/// EXIF 方向以 UV 置换在顶点着色器内完成(绝不旋转像素)、三线性 mipmap、适应/100% 缩放与拖动平移。
///
/// 契约与 macOS 的 <c>MetalPhotoView</c> 对等:只接受 <c>RgbaF16</c> + <c>LinearSrgb</c> 像素(不降级),
/// 代理图 → 全分辨率热替换保持相对平移、不跳变,100% 口径为 1 源像素 = 1 物理屏幕像素。
/// 全部方法只在 UI 线程调用,且 <see cref="SetImage"/> 必须在上层回调内同步完成。
/// </summary>
internal sealed partial class WindowsPhotoView : SwapChainPanel, IDisposable
{
    /// <summary>
    /// 着色器:顶点阶段做布局变换与 EXIF 方向的 UV 置换;像素阶段按源编码线性化,
    /// 缩小显示时在单层 mip 上做 4×4 Mitchell 重建(线性光域),其余情况三线性采样。
    /// </summary>
    private const string ShaderSource = """
        cbuffer PhotoParams : register(b0)
        {
            float4 viewportSize;    // xy = 物理视口像素
            float4 imageSize;       // xy = 显示朝向的源像素尺寸
            float4 scalePan;        // x = 每源像素的逻辑单位数, yz = 逻辑平移, w = EXIF 方向
            float4 rasterization;   // x = 物理像素 / 逻辑单位
            float4 colorRow0;       // rgb = 源线性 RGB → 线性 scRGB 矩阵第 1 行, w = colorMode(0/1/2)
            float4 colorRow1;       // rgb = 矩阵第 2 行, w = filterMode(1 = 缩小重建)
            float4 colorRow2;       // rgb = 矩阵第 3 行, w = maxMipLevel(完整 mip 链的顶层下标)
            float4 trc0;            // x = G, y = A, z = B, w = C
            float4 trc1;            // x = D, y = E, z = F
        };

        struct VSOutput
        {
            float4 position : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        VSOutput VSMain(uint id : SV_VertexID)
        {
            float2 corners[4] = { float2(-0.5, -0.5), float2(0.5, -0.5), float2(-0.5, 0.5), float2(0.5, 0.5) };
            float2 corner = corners[id];
            float2 physical = (corner * imageSize.xy * scalePan.x + float2(scalePan.y, scalePan.z)) * rasterization.x;
            VSOutput output;
            output.position = float4(physical.x * 2.0 / viewportSize.x, -physical.y * 2.0 / viewportSize.y, 0, 1);
            float2 uv = corner + 0.5;
            int orientation = (int)scalePan.w;
            if (orientation == 2) uv = float2(1 - uv.x, uv.y);
            else if (orientation == 3) uv = 1 - uv;
            else if (orientation == 4) uv = float2(uv.x, 1 - uv.y);
            else if (orientation == 5) uv = uv.yx;
            else if (orientation == 6) uv = float2(uv.y, 1 - uv.x);
            else if (orientation == 7) uv = float2(1 - uv.y, 1 - uv.x);
            else if (orientation == 8) uv = float2(1 - uv.y, uv.x);
            output.uv = uv;
            return output;
        }

        Texture2D<float4> photo : register(t0);
        SamplerState photoSampler : register(s0);
        SamplerState photoPointSampler : register(s1);

        // ICC 参数化曲线(Skia skcms 口径):x < D 时 C·x + F,否则 (A·x + B)^G + E。
        float3 DecodeTrc(float3 encoded)
        {
            encoded = max(encoded, 0.0);
            float3 high = pow(max(trc0.y * encoded + trc0.z, 0.0), trc0.x) + trc1.y;
            float3 low = trc0.w * encoded + trc1.z;
            return lerp(high, low, step(encoded, trc1.xxx));
        }

        // 采样值 → 线性 scRGB:8 位源先按 TRC 线性化并夹掉负值,再乘原色矩阵;
        // 线性 F16 源原样返回,保留已有合法负值与大于一的分量。
        float3 ToLinearScRgb(float4 sampled)
        {
            float3 result = sampled.rgb;
            if (colorRow0.w >= 0.5)
            {
                float3 encodedLinear = colorRow0.w > 1.5 ? DecodeTrc(sampled.rgb) : sampled.rgb;
                encodedLinear = max(encodedLinear, 0.0);
                result = float3(dot(colorRow0.rgb, encodedLinear), dot(colorRow1.rgb, encodedLinear), dot(colorRow2.rgb, encodedLinear));
            }
            return result;
        }

        // Mitchell–Netravali 三次核(B = C = 1/3, support 2),与 CPU 精缩同参数。
        float MitchellWeight(float x)
        {
            const float b = 1.0 / 3.0;
            const float c = 1.0 / 3.0;
            float x2 = x * x;
            float x3 = x2 * x;
            float result = 0.0;
            if (x < 1.0)
            {
                result = ((12.0 - 9.0 * b - 6.0 * c) * x3 + (-18.0 + 12.0 * b + 6.0 * c) * x2 + (6.0 - 2.0 * b)) / 6.0;
            }
            else if (x < 2.0)
            {
                result = ((-b - 6.0 * c) * x3 + (6.0 * b + 30.0 * c) * x2 + (-12.0 * b - 48.0 * c) * x + (8.0 * b + 24.0 * c)) / 6.0;
            }
            return result;
        }

        // 在指定 mip 层上点采样一个纹素(uv 以纹素中心为基准)。
        float3 PhotoMipTap(float2 origin, float2 mipSize, float lod, float2 offset)
        {
            return ToLinearScRgb(photo.SampleLevel(photoPointSampler, (origin + offset + 0.5) / mipSize, lod));
        }

        float4 PSMain(VSOutput input) : SV_Target
        {
            uint texWidth, texHeight;
            photo.GetDimensions(texWidth, texHeight);
            float2 texSize = float2(texWidth, texHeight);
            float drawWidth = imageSize.x * scalePan.x * rasterization.x;
            float drawHeight = imageSize.y * scalePan.x * rasterization.x;
            int orientation = (int)scalePan.w;
            float2 drawTexSize = orientation >= 5 ? float2(drawHeight, drawWidth) : float2(drawWidth, drawHeight);
            float minification = max(texSize.x / max(drawTexSize.x, 1.0), texSize.y / max(drawTexSize.y, 1.0));

            // 缩小显示且未触发 1:1 整像素吸附:取单层 mip,在线性光域做 4×4 Mitchell 重建。
            if (colorRow1.w > 0.5 && minification > 1.02)
            {
                float maxMip = colorRow2.w;
                float lod = min(floor(log2(minification)), maxMip);
                float2 mipSize = max(floor(texSize / exp2(lod)), float2(1.0, 1.0));
                float2 center = input.uv * mipSize - 0.5;
                float2 origin = floor(center);
                float2 fraction = center - origin;

                float wx0 = MitchellWeight(abs(-1.0 - fraction.x));
                float wx1 = MitchellWeight(abs(fraction.x));
                float wx2 = MitchellWeight(abs(1.0 - fraction.x));
                float wx3 = MitchellWeight(abs(2.0 - fraction.x));
                float wy0 = MitchellWeight(abs(-1.0 - fraction.y));
                float wy1 = MitchellWeight(abs(fraction.y));
                float wy2 = MitchellWeight(abs(1.0 - fraction.y));
                float wy3 = MitchellWeight(abs(2.0 - fraction.y));
                float weightSum = (wx0 + wx1 + wx2 + wx3) * (wy0 + wy1 + wy2 + wy3);
                float3 color =
                    PhotoMipTap(origin, mipSize, lod, float2(-1, -1)) * (wx0 * wy0) +
                    PhotoMipTap(origin, mipSize, lod, float2(0, -1)) * (wx1 * wy0) +
                    PhotoMipTap(origin, mipSize, lod, float2(1, -1)) * (wx2 * wy0) +
                    PhotoMipTap(origin, mipSize, lod, float2(2, -1)) * (wx3 * wy0) +
                    PhotoMipTap(origin, mipSize, lod, float2(-1, 0)) * (wx0 * wy1) +
                    PhotoMipTap(origin, mipSize, lod, float2(0, 0)) * (wx1 * wy1) +
                    PhotoMipTap(origin, mipSize, lod, float2(1, 0)) * (wx2 * wy1) +
                    PhotoMipTap(origin, mipSize, lod, float2(2, 0)) * (wx3 * wy1) +
                    PhotoMipTap(origin, mipSize, lod, float2(-1, 1)) * (wx0 * wy2) +
                    PhotoMipTap(origin, mipSize, lod, float2(0, 1)) * (wx1 * wy2) +
                    PhotoMipTap(origin, mipSize, lod, float2(1, 1)) * (wx2 * wy2) +
                    PhotoMipTap(origin, mipSize, lod, float2(2, 1)) * (wx3 * wy2) +
                    PhotoMipTap(origin, mipSize, lod, float2(-1, 2)) * (wx0 * wy3) +
                    PhotoMipTap(origin, mipSize, lod, float2(0, 2)) * (wx1 * wy3) +
                    PhotoMipTap(origin, mipSize, lod, float2(1, 2)) * (wx2 * wy3) +
                    PhotoMipTap(origin, mipSize, lod, float2(2, 2)) * (wx3 * wy3);
                return float4(color / weightSum, 1.0);
            }

            return float4(ToLinearScRgb(photo.Sample(photoSampler, input.uv)), 1.0);
        }

        // ===== 交换链内的背板区段 =====
        // WinUI 3 的 SwapChainPanel 不支持 XAML 背板取样,栏位背景与标题栏回退区段都在交换链内绘制:
        // 栏位背景(SHELL-12):栏边界严格钳制 → 30 DIP 高斯模糊(sRGB) → 单 pass 无中间钳制 Rec.709 鲜活度 +
        //   中性深灰叠加(对齐 iOS 27 / macOS / Android 栏底口径) → 解码回线性。
        // 标题栏回退区段(SHELL-02):保持 WinUI AcrylicBrush 配方(亮度混合 → 颜色混合 → 2% 噪点)。

        cbuffer BandParams : register(b1)
        {
            float4 bandTarget;      // xy = 目标左上(物理像素), zw = 目标尺寸
            float4 bandDestSize;    // xy = 目标缓冲尺寸(物理像素)
            float4 bandUv;          // xy = uv 起点, zw = uv 跨度
            float4 bandBlur;        // xy = 单步 uv(降采样阶段为逻辑源区单纹素 uv), z = sigma(已按降采样折算), w = 半径
            float4 bandTint;        // rgb = TintColor(sRGB), a = TintColor.A × TintOpacity
            float4 bandLuminosity;  // rgb = TintColor 的亮度层色(sRGB), a = TintLuminosityOpacity
            float4 bandSolid;       // rgb = FallbackColor(线性), a > 0.5 表示纯色回退
            float4 bandValid;       // 降采样阶段:逻辑源区 uv 里真实像素的范围(uMin, uMax, vMin, vMax)
            float4 bandCorner;      // x = 圆角半径(物理像素), 0 表示直角矩形
            float4 bandNoise;       // x = 每物理像素的噪点 uv(1 纹素 = 1 DIP 平铺), y = 噪点不透明度(0 = 无噪点)
            float4 bandToneBias;    // rgb = overlay(sRGB) × opacity, a = 1 - opacity(栏底单 pass 矩阵)
            float4 bandToneMode;    // x > 0.5 = 栏底单 pass 无钳制 Rec.709 矩阵, y = 饱和度倍数
        };

        struct BandOutput
        {
            float4 position : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        BandOutput BandVS(uint id : SV_VertexID)
        {
            float2 corners[4] = { float2(0, 0), float2(1, 0), float2(0, 1), float2(1, 1) };
            float2 corner = corners[id];
            float2 physical = bandTarget.xy + corner * bandTarget.zw;
            BandOutput output;
            output.position = float4(physical.x * 2.0 / bandDestSize.x - 1.0, -physical.y * 2.0 / bandDestSize.y + 1.0, 0, 1);
            output.uv = bandUv.xy + corner * bandUv.zw;
            return output;
        }

        Texture2D<float4> bandSource : register(t0);
        Texture2D<float4> bandNoiseTexture : register(t1);
        SamplerState bandSampler : register(s0);
        SamplerState bandNoiseSampler : register(s1);

        float3 BandLinearToSrgb(float3 c)
        {
            c = saturate(c);
            return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055;
        }

        float3 BandSrgbToLinear(float3 c)
        {
            c = saturate(c);
            return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4);
        }

        // 逻辑源区的一点:真实像素取后台缓冲拷贝,越过栏边界/逻辑源区的部分由钳位寻址取到最近的边缘像素。
        float3 BandSourceAt(float2 uv)
        {
            float2 local = (uv - bandValid.xz) / (bandValid.yw - bandValid.xz);
            return bandSource.Sample(bandSampler, local).rgb;
        }

        // 降采样 4 倍:双线性 4 采样覆盖 4x4 源纹素,顺手把线性 scRGB 夹到 [0,1] 并转成 sRGB ——
        // WinUI/D2D 的模糊与混合都在 gamma 编码值上做。
        float4 BandDownsamplePS(BandOutput input) : SV_Target
        {
            float2 texel = bandBlur.xy;
            float3 color = BandSourceAt(input.uv + texel * float2(-1, -1))
                + BandSourceAt(input.uv + texel * float2(1, -1))
                + BandSourceAt(input.uv + texel * float2(-1, 1))
                + BandSourceAt(input.uv + texel * float2(1, 1));
            return float4(BandLinearToSrgb(color * 0.25), 1.0);
        }

        // 可分离高斯的一趟:bandBlur.xy 是单步 uv 方向,sigma 已按降采样折算。
        float4 BandBlurPS(BandOutput input) : SV_Target
        {
            float2 uv = input.position.xy / bandDestSize.xy;
            float sigma = max(bandBlur.z, 0.0001);
            int radius = (int)bandBlur.w;
            float3 sum = bandSource.Sample(bandSampler, uv).rgb;
            float weightSum = 1.0;
            [loop] for (int i = 1; i <= radius; i++)
            {
                float weight = exp(-0.5 * (i * i) / (sigma * sigma));
                sum += bandSource.Sample(bandSampler, uv + bandBlur.xy * i).rgb * weight;
                sum += bandSource.Sample(bandSampler, uv - bandBlur.xy * i).rgb * weight;
                weightSum += 2.0 * weight;
            }
            return float4(sum / weightSum, 1.0);
        }

        float bandLuminance(float3 c) { return dot(c, float3(0.3, 0.59, 0.11)); }

        // W3C 合成规范的 ClipColor:SetLum 把源亮度套到目标色上并夹回色域。
        float3 bandSetLuminance(float3 c, float l)
        {
            float3 shifted = c + (l - bandLuminance(c));
            float lo = min(min(shifted.r, shifted.g), shifted.b);
            float hi = max(max(shifted.r, shifted.g), shifted.b);
            if (lo < 0.0) shifted = l + ((shifted - l) * l) / max(l - lo, 1e-5);
            if (hi > 1.0) shifted = l + ((shifted - l) * (1.0 - l)) / max(hi - l, 1e-5);
            return saturate(shifted);
        }

        // 亮度层混合(Luminosity:保留背板色相/饱和度,亮度取亮度层色)→ 颜色层混合(Color:色相/饱和度取色调色)。
        float3 BandTint(float3 blur)
        {
            float3 step1 = lerp(blur, bandSetLuminance(blur, bandLuminance(bandLuminosity.rgb)), bandLuminosity.a);
            return lerp(step1, bandSetLuminance(bandTint.rgb, bandLuminance(step1)), bandTint.a);
        }

        // SHELL-12：单 pass 无中间钳制 Rec.709 鲜活度 + 中性深灰叠色（对齐 iOS 27 / macOS / Android 栏底）。
        float3 BandMatrixTone(float3 blur)
        {
            float l = dot(blur, float3(0.2126, 0.7152, 0.0722));
            float3 saturated = l + bandToneMode.y * (blur - l);
            return saturate(saturated * bandToneBias.a + bandToneBias.rgb);
        }

        // 圆角覆盖度:用圆角矩形符号距离算,过渡带宽约 1 物理像素;半径 0 时整块就是直角矩形(覆盖度恒为 1)。
        // bandTarget 是整数像素边界,像素着色器拿到的坐标是像素中心(左缘像素中心 = 左边界 + 0.5)。
        float BandCornerCoverage(float2 position)
        {
            float radius = max(bandCorner.x, 0.0);
            float2 extent = bandTarget.zw * 0.5;
            float2 local = abs(position - (bandTarget.xy + extent));
            float2 distance = local - (extent - radius);
            float outside = length(max(distance, 0.0)) + min(max(distance.x, distance.y), 0.0) - radius;
            return radius > 0.0 ? saturate(0.5 - outside) : 1.0;
        }

        // 合成:栏底走单 pass 无钳制 Rec.709 矩阵;标题栏回退区段走亮度/颜色混合 + 噪点;圆角外按覆盖度与原照片混合。
        // 混合状态为 SrcAlpha / InvSrcAlpha(alpha 保留目标),故颜色值按非预乘输出。
        float4 BandAcrylicPS(BandOutput input) : SV_Target
        {
            float coverage = BandCornerCoverage(input.position.xy);
            if (bandToneMode.x > 0.5)
            {
                float3 color = BandMatrixTone(bandSource.Sample(bandSampler, input.uv).rgb);
                return float4(BandSrgbToLinear(color), coverage);
            }

            if (bandSolid.a > 0.5)
            {
                return float4(bandSolid.rgb, coverage);
            }

            float3 color = BandTint(bandSource.Sample(bandSampler, input.uv).rgb);
            if (bandNoise.y > 0.0)
            {
                float noise = bandNoiseTexture.Sample(bandNoiseSampler, input.position.xy * bandNoise.x).r;
                color = lerp(color, noise.xxx, bandNoise.y);
            }

            return float4(BandSrgbToLinear(color), coverage);
        }
        """;

    /// <summary>交换链缓冲数(翻转模型要求 ≥ 2)。</summary>
    private const uint BufferCount = 2;

    /// <summary>最近纹理字节上限:最多 768 MB,且不超过当期预算的 1/6;当前帧另计。</summary>
    private const long RecentTextureBytesCap = 768L * 1024 * 1024;

    /// <summary>
    /// 像素数据达到该字节数时改走后台线程上传:整幅 CPU→GPU 拷贝在 UI 线程上会直接计入切换延迟
    /// (42MP 的 F16 全幅实测 44 ms 中位、首帧 400 ms 级)。
    /// </summary>
    private const long BackgroundUploadBytes = 32L * 1024 * 1024;

    /// <summary>画布底色(照片外沿用设计稿的 #000000)。</summary>
    private static readonly float[] ClearColor = [0f, 0f, 0f, 1f];

    /// <summary>已上传纹理为空时用于解除像素着色器绑定的空槽位。</summary>
    private static readonly ID3D11ShaderResourceView[] NoShaderResources = new ID3D11ShaderResourceView[1];

    /// <summary>不参与混合的混合因子(背板只用 SrcAlpha / InvSrcAlpha,因子值不影响结果)。</summary>
    private static readonly float[] OpaqueBlendFactor = [1f, 1f, 1f, 1f];

    private readonly IComObject<ID3D11Device> _device;
    private readonly IComObject<ID3D11DeviceContext> _context;
    private readonly IComObject<ID3D11VertexShader> _vertexShader;
    private readonly IComObject<ID3D11PixelShader> _pixelShader;
    private readonly IComObject<ID3D11SamplerState> _sampler;
    private readonly IComObject<ID3D11SamplerState> _pointSampler;
    private readonly IComObject<ID3D11Buffer> _parameters;
    private readonly IComObject<IDXGISwapChain3> _swapChain;
    private readonly float[] _parameterData = new float[36];

    // ===== 交换链内的亚克力区段:SwapChainPanel 取不到 AcrylicBrush 背板,改在交换链内画同一份亚克力 =====
    private readonly IComObject<ID3D11VertexShader> _bandVertexShader;
    private readonly IComObject<ID3D11PixelShader> _bandDownsampleShader;
    private readonly IComObject<ID3D11PixelShader> _bandBlurShader;
    private readonly IComObject<ID3D11PixelShader> _bandAcrylicShader;
    private readonly IComObject<ID3D11Buffer> _bandParameters;
    private readonly IComObject<ID3D11BlendState> _backdropBlend;
    private readonly IComObject<ID3D11SamplerState> _noiseSampler;
    private readonly float[] _bandParameterData = new float[48];
    private IComObject<ID3D11Texture2D>? _noiseTexture;
    private IComObject<ID3D11ShaderResourceView>? _noiseView;
    private bool _noiseLoaded;
    private readonly Stopwatch _backdropClock = new();
    /// <summary>当前要画的区段(本视图 DIP 坐标,已滤掉零面积项);空表示不画背板。</summary>
    private BackdropRegion[] _backdropRegions = [];
    private AcrylicBackdropRecipe _backdropRecipe;
    /// <summary>各区段专用的纹理集,按区段序号复用;区段数减少时多出来的集直接释放。</summary>
    private readonly List<BackdropTextures> _backdropSets = new();
    private long _backdropBytes;
    private bool _backdropFailed;
    private bool _backdropCostLogged;
    private IComObject<ID3D11RenderTargetView>? _renderTarget;
    /// <summary>
    /// 主图纹理缓存状态机:当前纹理、最近窗口、同尺寸空纹理复用池与显存字节记账。
    /// 空纹理只留一张且只收小图(大图全分辨率纹理不值得占着),Warning 起随缓存一起清掉。
    /// </summary>
    private readonly RecentTextureCache<TextureEntry> _textureCache = new(
        entryBytes: e => e.Bytes,
        isEntryAlive: e => e.IsAlive,
        releaseEntry: e => e.Dispose(),
        prepareSpare: e => e.Rebind(null),
        recentCapacity: TextureCacheGeometry.RecentCapacity,
        spareCapacity: 1,
        maxSpareEntryBytes: BackgroundUploadBytes,
        includeSpareInRecentBudget: false);
    /// <summary>在途的大图暂存上传(同时最多一次),仅 UI 线程访问;后台线程仍在写映射内存时不能释放。</summary>
    private StagedUpload? _stagedUpload;
    private readonly PhotoViewport _viewport = new();
    /// <summary>GPU 纹理占用字节(当前 + 最近缓存),供内存管家读取;UI 线程写入。</summary>
    private long _gpuBytes;
    private GpuTextureMemoryClient? _memoryClient;
    /// <summary>当前期望上屏的帧(按实例);在途上传据此判断是否还要它。</summary>
    private WeakReference<DecodedImage>? _wanted;
    /// <summary>当前上屏照片的代际(来自 <see cref="PhotoLoadSession.Generation"/>);代际变化即切图,不是热替换。</summary>
    private int _generation;
    /// <summary>是否有当前期望帧的上传在途(0/1,可跨线程读)。</summary>
    private int _uploadPending;
    /// <summary>内存压力要求修剪缓存(0/1):Trim 在探测线程上调用,只能标记后由 UI 线程清场。</summary>
    private int _trimRequested;
    private uint _pixelWidth = 1;
    private uint _pixelHeight = 1;
    private bool _panning;
    private bool _laidOut;
    private Point _lastPointer;
    private bool _touchInertiaCancelled;
    private bool _touchPinched;
    private bool _touchMultiFinger;
    private bool _touchSwipeStartedFit;
    private bool _touchSwipeEvaluated;
    private readonly HashSet<uint> _activeTouchPointers = [];
    private double _touchSwipeDx;
    private double _touchSwipeDy;
    private double _touchSwipeVx;
    private double _touchSwipeVy;
    private (uint Width, uint Height, int FitWidth, int FitHeight, bool NeedsFull)? _reported;
    private bool _disposed;

    /// <summary>
    /// 视口或主图适应区的物理尺寸、LOD 需求变化时触发(首次布局前不触发),
    /// 供上层驱动 <c>PhotoLoadSession.UpdateViewport</c>。
    /// </summary>
    public event Action? ViewportChanged;

    /// <summary>缩放/平移/照片几何变化时触发(每帧重绘前),供导航图刷新可见框与百分比。</summary>
    public event Action? RenderStateChanged;

    /// <summary>适应态触屏单指轻扫翻页方向：-1 上一张、+1 下一张。</summary>
    public event Action<int>? SwipeRequested;

    /// <summary>主图接收到新的触屏按下，供导航图让出第二指、交还主图捏合。</summary>
    internal event Action<uint>? TouchPointerPressed;

    /// <summary>当前是否处于适应态(导航图只在非适应态显示)。</summary>
    public bool IsFit => _viewport.IsFit;

    /// <summary>当前是否已上传照片纹理。</summary>
    public bool HasImage => _textureCache.Current != null;

    /// <summary>
    /// 是否有大图上传在后台进行:期间画面仍停在上一帧(不铺占位、不清黑),纹理与新几何在完成时一起交换。
    /// 验收在换图后核对纹理尺寸/物理缩放前应等它结束。
    /// </summary>
    public bool IsUploadPending => Volatile.Read(ref _uploadPending) != 0;

    /// <summary>当前上屏纹理的像素尺寸;无纹理时为 <c>(0, 0)</c>。供定向验收核对纹理是否真的换成了新的一帧。</summary>
    internal (int Width, int Height) CurrentTextureSize
        => _textureCache.Current is { } current ? (current.Width, current.Height) : (0, 0);

    /// <summary>设置当前照片的对焦点(归一化显示朝向);两个分量都为 null 表示没有对焦点。</summary>
    /// <param name="x">归一化横坐标。</param>
    /// <param name="y">归一化纵坐标。</param>
    public void SetFocus(double? x, double? y) => _viewport.SetFocus(x, y);

    /// <summary>
    /// 读取主图表面在给定显示相对坐标(u,v ∈ [0,1],相对照片显示区域)上的像素。
    /// 仅定向验收使用(核对 EXIF 方向在主图上的实际朝向);产品路径不读回像素。
    /// </summary>
    /// <param name="u">显示区域横向相对位置 0-1。</param>
    /// <param name="v">显示区域纵向相对位置 0-1。</param>
    /// <param name="color">线性 RGB(0-1)。</param>
    /// <returns>坐标落在视口内且回读成功时为 true。</returns>
    internal unsafe bool TryReadDisplayPixel(double u, double v, out (float R, float G, float B) color)
    {
        color = default;
        if (_disposed || _renderTarget == null || _textureCache.Current == null || _pixelWidth == 0 || _pixelHeight == 0)
        {
            return false;
        }

        double raster = PhysicalPixelsPerDip;
        double x = (ActualWidth / 2) + ((u - 0.5) * _viewport.ImageWidth * _viewport.Scale) + _viewport.PanX;
        double y = (ActualHeight / 2) + ((v - 0.5) * _viewport.ImageHeight * _viewport.Scale) + _viewport.PanY;
        return ReadBackBufferPixel((int)Math.Round(x * raster), (int)Math.Round(y * raster), out color);
    }

    /// <summary>
    /// 读取主图表面的物理像素(视口左上为原点,DIP 输入),含标题栏亚克力区段。仅定向验收使用。
    /// </summary>
    /// <param name="xDip">视口内横向 DIP。</param>
    /// <param name="yDip">视口内纵向 DIP。</param>
    /// <param name="color">线性 RGB(0-1)。</param>
    /// <returns>坐标落在视口内且回读成功时为 true。</returns>
    internal bool TryReadViewportPixel(double xDip, double yDip, out (float R, float G, float B) color)
    {
        color = default;
        if (_disposed || _renderTarget == null || _pixelWidth == 0 || _pixelHeight == 0)
        {
            return false;
        }

        double raster = PhysicalPixelsPerDip;
        return ReadBackBufferPixel((int)Math.Round(xDip * raster), (int)Math.Round(yDip * raster), out color);
    }

    /// <summary>
    /// 把后台缓冲的一块物理像素区域读成 8 位 sRGB BGRA(顶行在前)。仅定向验收使用,用于导出背板区段截图。
    /// </summary>
    /// <param name="regionX">区域左上横坐标(物理像素,视口左上为原点)。</param>
    /// <param name="regionY">区域左上纵坐标(物理像素)。</param>
    /// <param name="regionWidth">区域宽(物理像素)。</param>
    /// <param name="regionHeight">区域高(物理像素)。</param>
    /// <param name="bgra">BGRA 字节。</param>
    /// <param name="rowBytes">每行字节数。</param>
    /// <returns>区域合法且回读成功时为 true。</returns>
    internal unsafe bool TryReadBackBufferSrgb(int regionX, int regionY, int regionWidth, int regionHeight,
        out byte[] bgra, out int rowBytes)
    {
        bgra = Array.Empty<byte>();
        rowBytes = 0;
        if (_disposed || _renderTarget == null || _pixelWidth == 0 || _pixelHeight == 0)
        {
            return false;
        }

        int left = Math.Clamp(regionX, 0, (int)_pixelWidth);
        int top = Math.Clamp(regionY, 0, (int)_pixelHeight);
        int right = Math.Clamp(regionX + regionWidth, 0, (int)_pixelWidth);
        int bottom = Math.Clamp(regionY + regionHeight, 0, (int)_pixelHeight);
        if (right <= left || bottom <= top)
        {
            return false;
        }

        using var staging = CreateStagingTexture();
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        RenderScene();
        _context.Object.CopyResource(staging.Object, backBuffer.Object);
        var mapped = _context.Object.Map(staging.Object, 0, D3D11_MAP.D3D11_MAP_READ, 0);
        try
        {
            int width = right - left;
            int height = bottom - top;
            rowBytes = width * 4;
            bgra = new byte[rowBytes * height];
            for (var row = 0; row < height; row++)
            {
                var pixels = (ushort*)IntPtr.Add(mapped.pData, (int)(((top + row) * mapped.RowPitch) + (left * 8)));
                for (var column = 0; column < width; column++)
                {
                    var value = pixels + (column * 4);
                    var offset = (row * rowBytes) + (column * 4);
                    bgra[offset] = LinearToSrgbByte(HalfToFloat(value[2]));
                    bgra[offset + 1] = LinearToSrgbByte(HalfToFloat(value[1]));
                    bgra[offset + 2] = LinearToSrgbByte(HalfToFloat(value[0]));
                    bgra[offset + 3] = 0xFF;
                }
            }

            return true;
        }
        finally
        {
            _context.Object.Unmap(staging.Object, 0);
            _swapChain.Present(1, 0);
        }
    }

    /// <summary>读回后台缓冲的单个物理像素(含标题栏亚克力区段);回读后照常呈现。</summary>
    /// <param name="px">物理像素横坐标。</param>
    /// <param name="py">物理像素纵坐标。</param>
    /// <param name="color">线性 RGB(0-1)。</param>
    /// <returns>坐标落在视口内且回读成功时为 true。</returns>
    private unsafe bool ReadBackBufferPixel(int px, int py, out (float R, float G, float B) color)
    {
        color = default;
        if (_disposed || _renderTarget == null || px < 0 || py < 0 || px >= _pixelWidth || py >= _pixelHeight)
        {
            return false;
        }

        using var staging = CreateStagingTexture();
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        RenderScene();
        _context.Object.CopyResource(staging.Object, backBuffer.Object);
        var mapped = _context.Object.Map(staging.Object, 0, D3D11_MAP.D3D11_MAP_READ, 0);
        try
        {
            var pixel = (ushort*)IntPtr.Add(mapped.pData, (int)((py * mapped.RowPitch) + (px * 8)));
            color = (HalfToFloat(pixel[0]), HalfToFloat(pixel[1]), HalfToFloat(pixel[2]));
            return true;
        }
        finally
        {
            _context.Object.Unmap(staging.Object, 0);
            _swapChain.Present(1, 0);
        }
    }

    /// <summary>整幅回读用的暂存纹理(与后台缓冲同尺寸同格式)。</summary>
    /// <returns>可映射读取的暂存纹理。</returns>
    private IComObject<ID3D11Texture2D> CreateStagingTexture() => _device.CreateTexture2D(new D3D11_TEXTURE2D_DESC
    {
        Width = _pixelWidth,
        Height = _pixelHeight,
        MipLevels = 1,
        ArraySize = 1,
        Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
        Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
        BindFlags = 0,
        CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        MiscFlags = 0,
    }, null);

    /// <summary>线性 scRGB 分量 → 8 位 sRGB(导出截图用)。</summary>
    /// <param name="value">线性分量。</param>
    /// <returns>0–255 的 sRGB 值。</returns>
    private static byte LinearToSrgbByte(float value)
    {
        double linear = Math.Clamp(value, 0, 1);
        double encoded = linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)Math.Clamp(Math.Round(encoded * 255), 0, 255);
    }

    /// <summary>
    /// 把主图对准给定图像点:该点在视口居中,并按给定物理缩放呈现(1.0 = 100%)。
    /// 供分析栏细节预览双击使用。
    /// </summary>
    /// <param name="u">图像点横向相对位置 0-1(显示朝向)</param>
    /// <param name="v">图像点纵向相对位置 0-1(显示朝向)</param>
    /// <param name="physicalScale">目标物理缩放(1.0 = 100%)</param>
    public void FocusOnImagePoint(double u, double v, double physicalScale = 1.0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _touchInertiaCancelled = true;
        _viewport.FocusOnPoint(u, v, physicalScale);
        Draw();
        NotifyViewportChanged();
    }

    /// <summary>
    /// 保持当前缩放，把显示朝向的归一化图像点移到视口中心（导航图拖动定位）。
    /// </summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    public void CenterOnNormalizedPoint(double u, double v)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _touchInertiaCancelled = true;
        if (_viewport.IsFit)
        {
            return;
        }

        _viewport.CenterOnNormalizedPoint(u, v);
        Draw();
        NotifyViewportChanged();
    }

    /// <summary>
    /// 把图像相对矩形(uv)换算成视口逻辑坐标矩形,供主图绿框等叠加层定位。
    /// </summary>
    /// <param name="uv">图像相对矩形</param>
    /// <param name="rect">视口逻辑坐标矩形</param>
    /// <returns>无图时为 false</returns>
    public bool TryGetImageRect(Rect uv, out Rect rect)
    {
        rect = default;
        if (_textureCache.Current == null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return false;
        }

        double x = (ActualWidth / 2) + (((uv.X - 0.5) * _viewport.ImageWidth * _viewport.Scale) + _viewport.PanX);
        double y = (ActualHeight / 2) + (((uv.Y - 0.5) * _viewport.ImageHeight * _viewport.Scale) + _viewport.PanY);
        rect = new Rect(x, y, uv.Width * _viewport.ImageWidth * _viewport.Scale, uv.Height * _viewport.ImageHeight * _viewport.Scale);
        return true;
    }

    /// <summary><c>D3D11_BOX</c> 的等价布局(复制后台缓冲的源区用)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Box3D
    {
        /// <summary>左边界(含)。</summary>
        public uint Left;

        /// <summary>上边界(含)。</summary>
        public uint Top;

        /// <summary>前边界(含)。</summary>
        public uint Front;

        /// <summary>右边界(不含)。</summary>
        public uint Right;

        /// <summary>下边界(不含)。</summary>
        public uint Bottom;

        /// <summary>后边界(不含)。</summary>
        public uint Back;
    }

    /// <summary>半精度浮点转 float。</summary>
    private static float HalfToFloat(ushort value) => (float)BitConverter.UInt16BitsToHalf(value);

    /// <summary>
    /// 导航图逻辑尺寸(长边 150、按显示朝向比例缩小,不补方形衬边);
    /// 无照片时返回 150 方形占位。
    /// </summary>
    public (double Width, double Height) NavigationSize => _viewport.NavigationSize;

    /// <summary>
    /// 导航图(逻辑坐标,无外框内边距)内的可见区域;缩放小于适应时退化为整幅照片。
    /// </summary>
    public Rect NavigationViewport
    {
        get
        {
            var (x, y, width, height) = _viewport.NavigationViewport;
            return new Rect(x, y, width, height);
        }
    }

    /// <summary>当前视口的物理像素尺寸;面板完成首次布局前为 <c>(0, 0)</c>。</summary>
    public (double Width, double Height) PhysicalViewport => _laidOut ? (_pixelWidth, _pixelHeight) : (0, 0);

    /// <summary>
    /// 主图适应区的物理像素尺寸(扣除栏位内边距);面板尚未布局或任一维不足 1 像素时为 <c>(0, 0)</c>。
    /// 代理目标按该框适配当前照片的显示朝向,与实际可绘制区域同口径。
    /// </summary>
    public (int Width, int Height) PhysicalFitViewport
    {
        get
        {
            if (!_laidOut) return (0, 0);
            double raster = PhysicalPixelsPerDip;
            int width = (int)Math.Round(_viewport.FitWidth * raster);
            int height = (int)Math.Round(_viewport.FitHeight * raster);
            return width >= 1 && height >= 1 ? (width, height) : (0, 0);
        }
    }

    /// <summary>视口中心对应的归一化图像点(显示朝向),供导航图拖动验收核对落点。</summary>
    public (double U, double V) ViewCenter => _viewport.CenterUV;

    /// <summary>当前物理缩放(每个源像素占多少物理屏幕像素)。</summary>
    public double PhysicalScale => _viewport.PhysicalScale;

    /// <summary>是否需要全分辨率:非适应态且已达/超过 100%,或放大超出代理纹理能力。</summary>
    public bool NeedsFull => _textureCache.Current != null && _viewport.NeedsFull;

    /// <summary>显示百分比(1.0 = 100%,与物理缩放同口径)。</summary>
    public double ZoomRatio => PhysicalScale;

    /// <summary>每逻辑单位(DIP)对应的物理像素数;不在可视树内时为 1。</summary>
    private double PhysicalPixelsPerDip
    {
        get
        {
            double scale = XamlRoot?.RasterizationScale ?? 1;
            return scale > 0 ? scale : 1;
        }
    }

    /// <summary>显示朝向的源像素宽(EXIF 方向 5–8 交换横纵)。</summary>
    private double DisplayWidth => _viewport.ImageWidth;

    /// <summary>显示朝向的源像素高。</summary>
    private double DisplayHeight => _viewport.ImageHeight;

    /// <summary>
    /// 建立 D3D11 设备、着色器、合成交换链并挂到本面板;仅在 UI 线程调用。
    /// 交换链先按 1×1 建好(构造期尚无布局尺寸),首次 <c>SizeChanged</c> 再 <c>ResizeBuffers</c> 到真实物理尺寸。
    /// </summary>
    public WindowsPhotoView()
    {
        NativeStartupLog.Write("photo view: 创建 D3D11 设备");
        _device = D3D11Functions.D3D11CreateDevice(null,
            D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
            D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            out _context);

        var compileFlags = 0u;
#if DEBUG
        compileFlags = (uint)(Constants.D3DCOMPILE_DEBUG | Constants.D3DCOMPILE_SKIP_OPTIMIZATION);
#endif
        NativeStartupLog.Write("photo view: 编译着色器");
        var source = Encoding.UTF8.GetBytes(ShaderSource);
        _vertexShader = _device.CreateVertexShader(D3D11Functions.D3DCompile(source, "photo.hlsl", "VSMain", "vs_5_0", compileFlags));
        _pixelShader = _device.CreatePixelShader(D3D11Functions.D3DCompile(source, "photo.hlsl", "PSMain", "ps_5_0", compileFlags));
        _bandVertexShader = _device.CreateVertexShader(D3D11Functions.D3DCompile(source, "photo.hlsl", "BandVS", "vs_5_0", compileFlags));
        _bandDownsampleShader = _device.CreatePixelShader(D3D11Functions.D3DCompile(source, "photo.hlsl", "BandDownsamplePS", "ps_5_0", compileFlags));
        _bandBlurShader = _device.CreatePixelShader(D3D11Functions.D3DCompile(source, "photo.hlsl", "BandBlurPS", "ps_5_0", compileFlags));
        _bandAcrylicShader = _device.CreatePixelShader(D3D11Functions.D3DCompile(source, "photo.hlsl", "BandAcrylicPS", "ps_5_0", compileFlags));
        _sampler = _device.CreateSamplerState(new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            BorderColor = new float[4],
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });
        _pointSampler = _device.CreateSamplerState(new D3D11_SAMPLER_DESC
        {
            // 缩小重建在单层 mip 上做 4×4 Mitchell,必须点采样才能拿到单个纹素。
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            BorderColor = new float[4],
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });
        _noiseSampler = _device.CreateSamplerState(new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            BorderColor = new float[4],
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });
        _parameters = _device.CreateBuffer(new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(_parameterData.Length * sizeof(float)),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
        }, null);
        _bandParameters = _device.CreateBuffer(new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(_bandParameterData.Length * sizeof(float)),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
        }, null);
        // 亚克力合成只按圆角覆盖度混合:颜色 SrcAlpha / InvSrcAlpha,alpha 保留目标(整幅缓冲 alpha 恒为不透明)。
        // 只在合成区段那一次绘制上绑,画完立刻解绑。
        var blendTargets = new D3D11_RENDER_TARGET_BLEND_DESC[8];
        blendTargets[0] = new D3D11_RENDER_TARGET_BLEND_DESC
        {
            BlendEnable = true,
            SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
            DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
            BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO,
            DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
            BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
            RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL,
        };
        _backdropBlend = _device.CreateBlendState(new D3D11_BLEND_DESC
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false,
            RenderTarget = blendTargets,
        });

        NativeStartupLog.Write("photo view: 创建合成交换链");
        using (var dxgiDevice = _device.AsComObject<IDXGIDevice1>(true))
        using (var adapter = dxgiDevice.GetAdapter())
        using (var factory = adapter.GetFactory2())
        {
            _swapChain = factory.CreateSwapChainForComposition<IDXGISwapChain3>(dxgiDevice, new DXGI_SWAP_CHAIN_DESC1
            {
                Width = _pixelWidth,
                Height = _pixelHeight,
                Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
                Stereo = false,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = (uint)Constants.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = BufferCount,
                Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
                AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_UNSPECIFIED,
                Flags = 0,
            }, null);
        }
        _swapChain.Object.SetColorSpace1(DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709).ThrowOnError();
        CreateRenderTarget();
        LogDisplayTopology();

        NativeStartupLog.Write("photo view: 挂载到 SwapChainPanel");
        // 必须显式走 CsWinRT 的扩展:SwapChainPanel 自带同名静态 As<T>,写成 this.As<T>() 会绑定到它并 QI 失败。
        CastExtensions.As<ISwapChainPanelNativeWinUI>(this).SetSwapChain(_swapChain.Object).ThrowOnError();
        ApplyCompositionTransform();

        SizeChanged += OnSizeChanged;
        CompositionScaleChanged += OnCompositionScaleChanged;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCanceled += OnPointerCanceled;
        PointerCaptureLost += OnPointerCaptureLost;
        DoubleTapped += OnDoubleTapped;
        ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateY
            | ManipulationModes.Scale | ManipulationModes.TranslateInertia;
        ManipulationStarted += OnManipulationStarted;
        ManipulationDelta += OnManipulationDelta;
        ManipulationInertiaStarting += OnManipulationInertiaStarting;
        ManipulationCompleted += OnManipulationCompleted;

        // 主图纹理是常驻 GPU 占用(42MP 的 F16 一帧约 350MB 含 mip 链),纳入统一内存管控:
        // Caution 仍保留最近窗口,压力到 Warning 起才丢掉非当前帧的缓存纹理。
        _memoryClient = new GpuTextureMemoryClient(this);
        MemoryGovernor.Register(_memoryClient);
    }

    /// <summary>
    /// 上传并显示一张图(传 null 清屏)。接受线性 RGBA16F,或可由着色器/硬件线性化的 8 位 RGBA 源。
    ///
    /// 三条路径:
    /// - 当前纹理或最近帧缓存里已有同一 <see cref="DecodedImage"/> 实例(引用相等)时直接复用 GPU 纹理,不上传。
    ///   实例身份就代表像素内容;缓存只持弱引用,不延长像素租约(纹理是独立的 GPU 副本)。
    /// - 像素数据小于 <see cref="BackgroundUploadBytes"/>:UI 线程同步建纹理 → UpdateSubresource → mip 链。
    /// - 更大:上一帧保持不变继续上屏,系统内存暂存纹理由后台线程逐行填满;
    ///   回到 UI 线程后只做「建带 mip 纹理 → 拷 mip0 → GenerateMips → 交换」。
    ///   同时只允许一次在途拷贝:切走又切回同一实例就继续用那次在途拷贝,切到别的帧时
    ///   把接力交给最新期望帧(连翻时不会堆积多份大拷贝);收尾时已过期的成果进最近纹理缓存而不上屏。
    ///
    /// STATE-01 / IMAGE-02:缓存命中切图不经过空图,同机型连拍的两张源尺寸与方向相同,只比几何无法区分
    /// 「切图」与「代理↔Full 热替换」,故按 <paramref name="generation"/> 判定:代际变化一律走切图语义,
    /// 代际相同而实例变化(代理→Full)才是热替换。
    /// </summary>
    /// <param name="image">已解码图像;null 表示清空画面。</param>
    /// <param name="generation">会话照片代际(<see cref="PhotoLoadSession.Generation"/>)。</param>
    public void SetImage(DecodedImage? image, int generation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (image != null)
        {
            if (image.Pixels.Length == 0) throw new ArgumentException("像素租约已归零", nameof(image));
            bool supported = image.Encoding switch
            {
                PixelEncoding.RgbaF16 => image.ColorSpace == ImageColorSpace.LinearSrgb,
                PixelEncoding.Rgba8 => WindowsGpuColor.TryDescribe(image.ColorSpace, image.IccProfile, out _),
                _ => false,
            };
            if (!supported) throw new ArgumentException("Windows 主图必须为线性 RGBA16F 或可在线性化的 8 位 RGBA", nameof(image));
        }

        TrackWanted(image, generation);
        // 期望上屏的帧按实例记录:在途上传据此判断"还要不要"。
        _wanted = image == null ? null : new WeakReference<DecodedImage>(image);
        var key = _wanted;
        bool cut = generation != _generation;
        if (cut) _touchInertiaCancelled = true;
        _generation = generation;
        RefreshUploadPending();

        // 会话的加载态/增强态等属性变化会带着同一帧重复触发 Changed;同一实例、同一代际没有任何 GPU 工作可做。
        if (image != null && _textureCache.Current is { } onScreen && onScreen.Matches(image))
        {
            if (!cut) return;

            // STATE-01:重新选中同一文件命中同一缓存实例 —— 纹理无需重传,但几何必须按切图重算
            // (适应态重新适应、跟随对焦居中到新照片的对焦点)。
            _viewport.BeginImageChange();
            _viewport.ApplyImage(image.SourceWidth, image.SourceHeight, image.Orientation, onScreen.Width);
            WindowsUploadStats.RecordCacheHit();
            Draw();
            NotifyViewportChanged();
            return;
        }

        // IMAGE-02：切图走共享 ApplyImage（适应态重新适应 / 跟随对焦 / 保持同一归一化中心）；
        // 代理↔Full 的源尺寸与对焦点相同，还原结果与热替换一致。
        _viewport.BeginImageChange();

        // 同一实例的后台拷贝仍在途(切走又切回):不重传,等它完成即可;收尾时按切图语义应用几何。
        if (key != null && _stagedUpload != null && Matches(_stagedUpload.Key, key))
        {
            return;
        }

        if (image == null || key == null)
        {
            BindTexture(null);
            _viewport.ClearTexture();
            Draw();
            NotifyViewportChanged();
            return;
        }

        if (_textureCache.TryTakeRecent(e => e.Matches(image)) is { } cached)
        {
            BindTexture(cached);
            _viewport.ApplyImage(image.SourceWidth, image.SourceHeight, image.Orientation, image.Width);
            WindowsUploadStats.RecordCacheHit();
            NativeStartupLog.Write($"photo view: 复用纹理 纹理={image.Width}x{image.Height} 缓存={_textureCache.RecentCount} " +
                $"视口={PhysicalViewport.Width}x{PhysicalViewport.Height}");
            Draw();
            NotifyViewportChanged();
            return;
        }

        if (image.ByteCount < BackgroundUploadBytes)
        {
            BindTexture(UploadSynchronously(image, key));
            _viewport.ApplyImage(image.SourceWidth, image.SourceHeight, image.Orientation, image.Width);
            NativeStartupLog.Write($"photo view: 上传照片 纹理={image.Width}x{image.Height} 源={image.SourceWidth}x{image.SourceHeight} " +
                $"方向={image.Orientation} 显示={DisplayWidth}x{DisplayHeight} 视口={PhysicalViewport.Width}x{PhysicalViewport.Height}");
            Draw();
            NotifyViewportChanged();
            return;
        }

        // 大图:同时只允许一次在途拷贝。已有别的帧在途时先让画面停在上一帧,
        // 那次拷贝收尾时会自动接力上传当前期望帧(连翻时不会把几十份 262MB 拷贝一起跑)。
        TryStartWantedUpload();
        if (Volatile.Read(ref _uploadPending) != 0)
        {
            return;
        }

        // 接力失败(实例已回收等):保持上一帧,上报状态即可。
        NativeStartupLog.Write("photo view: 大图上传未能启动,保持上一帧");
    }


    /// <summary>
    /// 主图纹理描述:自动 mip 链(GENERATE_MIPS;缩放重建取单层 mip,常规采样三线性)。
    /// _SRGB 格式的 mip 生成由 D3D11 在线性光域完成。
    /// </summary>
    /// <param name="width">纹理宽</param>
    /// <param name="height">纹理高</param>
    /// <param name="format">纹理像素格式</param>
    /// <returns>纹理描述</returns>
    private static D3D11_TEXTURE2D_DESC MippedTextureDescription(uint width, uint height, DXGI_FORMAT format) => new()
    {
        Width = width,
        Height = height,
        MipLevels = 0,
        ArraySize = 1,
        Format = format,
        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
        Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
        BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
        MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS,
    };

    /// <summary>按源编码与色彩契约选主图纹理格式与每像素字节数。</summary>
    /// <param name="image">源图像。</param>
    /// <param name="transform">着色器线性化契约。</param>
    /// <returns>纹理格式与每像素字节数。</returns>
    private static (DXGI_FORMAT Format, int BytesPerPixel) TextureFormatFor(DecodedImage image,
        WindowsGpuColorTransform transform)
    {
        if (image.Encoding == PixelEncoding.RgbaF16)
        {
            return (DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, 8);
        }

        if (image.Encoding != PixelEncoding.Rgba8)
        {
            throw new ArgumentException("主图纹理只支持 RGBA16F 与 RGBA8", nameof(image));
        }

        return transform.Mode == WindowsGpuColorTransform.HardwareSrgbAndMatrix
            ? (DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB, 4)
            : (DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 4);
    }

    /// <summary>取源图像在 GPU 上的线性化契约;不支持的色彩组合显式抛出。</summary>
    /// <param name="image">源图像。</param>
    /// <returns>着色器线性化契约。</returns>
    private static WindowsGpuColorTransform DescribeColor(DecodedImage image)
        => WindowsGpuColor.TryDescribe(image.ColorSpace, image.IccProfile, out var transform)
            ? transform
            : throw new ArgumentException("源像素色彩无法在 GPU 上线性化", nameof(image));

    /// <summary>
    /// UI 线程同步上传(小图):建纹理、整幅写入、建视图与 mip 链,分段计时进常驻统计。
    /// UpdateSubresource/GenerateMips 是同步档的 GPU 命令提交,这里量的是 CPU 提交成本(不含 GPU 完成)。
    /// </summary>
    /// <param name="image">源图(调用方保证像素租约有效)</param>
    /// <param name="key">缓存键(源图实例的弱引用)</param>
    /// <returns>可绑定的纹理条目</returns>
    private unsafe TextureEntry UploadSynchronously(DecodedImage image, WeakReference<DecodedImage> key)
    {
        long started = Stopwatch.GetTimestamp();
        var transform = DescribeColor(image);
        var (format, bytesPerPixel) = TextureFormatFor(image, transform);
        var entry = _textureCache.TryTakeSpare(e =>
            e.Width == image.Width && e.Height == image.Height && e.Format == format);
        double createMs = 0;
        if (entry is null)
        {
            var texture = _device.CreateTexture2D(MippedTextureDescription((uint)image.Width, (uint)image.Height, format), null);
            try
            {
                var view = _device.CreateShaderResourceView(texture, null);
                entry = new TextureEntry(key, texture, view, image.Width, image.Height, format, bytesPerPixel, transform);
            }
            catch
            {
                texture.Dispose();
                throw;
            }
            createMs = WindowsUploadStats.Elapsed(started);
        }
        else
        {
            entry.Rebind(key, transform);
            WindowsUploadStats.RecordReuse();
        }

        long copied = Stopwatch.GetTimestamp();
        fixed (byte* pixels = image.Pixels)
        {
            _context.Object.UpdateSubresource(entry.Texture.Object, 0, IntPtr.Zero, (IntPtr)pixels, (uint)image.Stride, 0);
        }
        double updateMs = WindowsUploadStats.Elapsed(copied);
        long mipsStarted = Stopwatch.GetTimestamp();
        _context.Object.GenerateMips(entry.View.Object);
        WindowsUploadStats.Record(new(image.Width, image.Height, false, 0, 0, createMs, updateMs,
            WindowsUploadStats.Elapsed(mipsStarted), 0, WindowsUploadStats.Elapsed(started)));
        return entry;
    }

    /// <summary>暂存纹理描述:系统内存可写、只作 GPU 内拷贝来源(不绑定任何管线阶段)。</summary>
    /// <param name="width">纹理宽</param>
    /// <param name="height">纹理高</param>
    /// <param name="format">纹理格式(必须与目标 mip 纹理一致)</param>
    /// <returns>纹理描述</returns>
    private static D3D11_TEXTURE2D_DESC StagingTextureDescription(uint width, uint height, DXGI_FORMAT format) => new()
    {
        Width = width,
        Height = height,
        MipLevels = 1,
        ArraySize = 1,
        Format = format,
        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
        Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
        BindFlags = 0,
        CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        MiscFlags = 0,
    };

    /// <summary>
    /// 大图上传的第一段(UI 线程):建系统内存暂存纹理并映射一次,不拷任何像素;
    /// 整幅像素随后由后台线程逐行写进映射内存。
    ///
    /// 为什么不是"后台线程自己 CreateTexture2D":DirectN 的 COM 封装是经典 RCW,
    /// D3D11 接口没有注册 proxy/stub,跨套间调用会 E_NOINTERFACE(实测),
    /// 所以后台线程只能做纯指针写,任何 D3D/COM 调用都必须留在 UI 线程。
    /// </summary>
    /// <param name="key">源图实例的弱引用(缓存键)</param>
    /// <param name="image">源图(读取尺寸)</param>
    private unsafe void BeginStagedUpload(WeakReference<DecodedImage> key, DecodedImage image)
    {
        var transform = DescribeColor(image);
        var (format, bytesPerPixel) = TextureFormatFor(image, transform);
        if (!image.TryAcquire()) return;
        IComObject<ID3D11Texture2D>? staging = null;
        bool transferred = false;
        long started = Stopwatch.GetTimestamp();
        try
        {
            staging = _device.CreateTexture2D(
                StagingTextureDescription((uint)image.Width, (uint)image.Height, format), null);
            double stagingMs = WindowsUploadStats.Elapsed(started);
            long mapStarted = Stopwatch.GetTimestamp();
            var mapped = _context.Object.Map(staging.Object, 0, D3D11_MAP.D3D11_MAP_WRITE, 0);
            double mapMs = WindowsUploadStats.Elapsed(mapStarted);
            if (mapped.pData == IntPtr.Zero) throw new InvalidOperationException("主图暂存纹理映射失败");
            var upload = new StagedUpload(key, image, staging, format, bytesPerPixel, transform, started, stagingMs,
                mapMs, checked((long)mapped.RowPitch * image.Height));
            staging = null;
            _stagedUpload = upload;
            transferred = true;
            Volatile.Write(ref upload.Copying, 1);
            UpdateGpuBytes();
            var destination = mapped.pData;
            var rowPitch = checked((int)mapped.RowPitch);
            _ = Task.Run(() => CopyIntoStaging(upload, destination, rowPitch));
            RefreshUploadPending();
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view staged upload", ex);
            staging?.Dispose();
            RefreshUploadPending();
        }
        finally
        {
            if (!transferred) image.Release();
        }
    }

    /// <summary>
    /// 大图上传的第二段(后台线程):把源像素逐行写进映射内存。纯指针写,不碰任何 D3D/COM 对象;
    /// 像素存活由拷贝期间持有的源图租约保证。
    /// </summary>
    /// <param name="upload">本次上传的暂存纹理</param>
    /// <param name="destination">映射内存首地址</param>
    /// <param name="rowPitch">映射内存行距(可能与源 stride 不同)</param>
    private void CopyIntoStaging(StagedUpload upload, IntPtr destination, int rowPitch)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            CopyRows(upload.Source, destination, rowPitch);
            upload.Copied = true;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view staged copy", ex);
        }
        finally
        {
            upload.Source.Release();
            Volatile.Write(ref upload.Copying, 0);
        }
        var backgroundMs = WindowsUploadStats.Elapsed(started);
        if (!TryPostToUiThread(() => CompleteStagedUpload(upload, backgroundMs)))
        {
            // 面板已释放:没人会消费这次结果,后台停止写映射内存,这里可以直接释放暂存纹理。
            upload.ReleaseTexture();
            Volatile.Write(ref _uploadPending, 0);
        }
    }

    /// <summary>把源图逐行拷进映射内存(行距各自独立)。</summary>
    /// <param name="image">源图(调用方持租约)</param>
    /// <param name="destination">映射内存首地址</param>
    /// <param name="rowPitch">映射内存行距</param>
    private static unsafe void CopyRows(DecodedImage image, IntPtr destination, int rowPitch)
    {
        fixed (byte* source = image.Pixels)
        {
            int rowBytes = Math.Min(rowPitch, image.Stride);
            for (var y = 0; y < image.Height; y++)
            {
                Buffer.MemoryCopy(
                    source + ((long)y * image.Stride),
                    (void*)(destination + (y * rowPitch)),
                    rowBytes,
                    rowBytes);
            }
        }
    }

    /// <summary>
    /// 大图上传的第三段(UI 线程):解映射、建带 mip 的纹理、把暂存纹理拷进 mip0、生成 mip 链后整体交换上屏。
    /// 已切到别的帧时不上屏,但成果直接进最近纹理缓存 —— 来回对比时下一次切回来就是零成本命中,
    /// 否则"请求快于一次拷贝"时每份成果都会被丢掉,永远出不了图。
    /// </summary>
    /// <param name="upload">本次上传的暂存纹理</param>
    /// <param name="backgroundMs">后台逐行拷贝耗时(ms)</param>
    private void CompleteStagedUpload(StagedUpload upload, double backgroundMs)
    {
        IComObject<ID3D11Texture2D>? mipped = null;
        IComObject<ID3D11ShaderResourceView>? view = null;
        try
        {
            var staging = upload.Texture;
            if (_disposed) return;
            _context.Object.Unmap(staging.Object, 0);
            if (!upload.Copied || (!IsWanted(upload.Key) && !CanRetainTextures)) return;
            var image = upload.Source;
            long started = Stopwatch.GetTimestamp();
            mipped = _device.CreateTexture2D(MippedTextureDescription((uint)image.Width, (uint)image.Height, upload.Format), null);
            double createMs = WindowsUploadStats.Elapsed(started);
            long copied = Stopwatch.GetTimestamp();
            _context.Object.CopySubresourceRegion(mipped.Object, 0, 0, 0, 0, staging.Object, 0, IntPtr.Zero);
            double updateMs = WindowsUploadStats.Elapsed(copied);
            long mipsStarted = Stopwatch.GetTimestamp();
            view = _device.CreateShaderResourceView(mipped, null);
            _context.Object.GenerateMips(view.Object);
            double mipsMs = WindowsUploadStats.Elapsed(mipsStarted);
            WindowsUploadStats.Record(new(image.Width, image.Height, true, upload.StagingMs, upload.MapMs,
                createMs, updateMs, mipsMs, backgroundMs, WindowsUploadStats.Elapsed(upload.Started)));

            var entry = new TextureEntry(upload.Key, mipped, view, image.Width, image.Height,
                upload.Format, upload.BytesPerPixel, upload.ColorTransform);
            mipped = null;
            view = null;
            if (!IsWanted(upload.Key))
            {
                _textureCache.Remember(entry, CanRetainTextures, RecentTextureByteLimit);
                return;
            }
            BindTexture(entry);
            _viewport.ApplyImage(image.SourceWidth, image.SourceHeight, image.Orientation, image.Width);
            Draw();
            NotifyViewportChanged();
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view upload complete", ex);
        }
        finally
        {
            view?.Dispose();
            mipped?.Dispose();
            upload.ReleaseTexture();
            if (ReferenceEquals(_stagedUpload, upload)) _stagedUpload = null;
            if (!_disposed)
            {
                UpdateGpuBytes();
                TryStartWantedUpload();
                RefreshUploadPending();
            }
        }
    }

    /// <summary>给定帧是否仍是当前期望上屏的那一帧(在途上传据此决定收尾时是否还要交换上屏)。</summary>
    /// <param name="key">待判断帧的弱引用</param>
    /// <returns>仍是期望帧时为 true</returns>
    private bool IsWanted(WeakReference<DecodedImage> key) => _wanted != null && Matches(_wanted, key);

    /// <summary>两个实例弱引用是否指向同一个 <see cref="DecodedImage"/>。</summary>
    /// <param name="left">其一</param>
    /// <param name="right">其二</param>
    /// <returns>引用相等时为 true</returns>
    private static bool Matches(WeakReference<DecodedImage> left, WeakReference<DecodedImage> right)
        => left.TryGetTarget(out var a) && right.TryGetTarget(out var b) && ReferenceEquals(a, b);

    /// <summary>
    /// 为当前期望帧启动一次大图后台拷贝(同时最多一次在途)。
    /// 小图、已在屏上、已有缓存或已有在途拷贝时直接返回。
    /// </summary>
    private void TryStartWantedUpload()
    {
        if (_disposed || _stagedUpload != null || _wanted == null) return;
        if (!_wanted.TryGetTarget(out var image)) return;
        if (_textureCache.Current?.Matches(image) == true || image.Pixels.Length == 0) return;
        if (image.ByteCount < BackgroundUploadBytes) return;
        if (_textureCache.TryTakeRecent(e => e.Matches(image)) is { } cached)
        {
            // 上一次拷贝其实就是这一帧(例如 A→B→A):命中最近纹理,直接上屏。
            BindTexture(cached);
            _viewport.ApplyImage(image.SourceWidth, image.SourceHeight, image.Orientation, image.Width);
            WindowsUploadStats.RecordCacheHit();
            Draw();
            NotifyViewportChanged();
            return;
        }

        BeginStagedUpload(_wanted, image);
    }

    /// <summary>按"当前期望帧是否有在途上传"刷新 <see cref="IsUploadPending"/>。</summary>
    private void RefreshUploadPending()
    {
        bool pending = _wanted?.TryGetTarget(out var image) == true && _textureCache.Current?.Matches(image) != true;
        Volatile.Write(ref _uploadPending, pending ? 1 : 0);
    }

    /// <summary>把动作投递回 UI 线程(与上层同一调度门面);调度器未就绪/已关闭时返回 false。</summary>
    /// <param name="action">UI 线程动作</param>
    /// <returns>投递成功为 true</returns>
    private static bool TryPostToUiThread(Action action)
    {
        try
        {
            PhotoViewer.Core.Platform.UiDispatcher.Post(action);
            return true;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view post to ui thread", ex);
            return false;
        }
    }

    /// <summary>把纹理条目绑到画面:退下来的旧条目转入最近缓存(实例已回收则直接释放)。</summary>
    /// <param name="entry">新条目;null 表示清空</param>
    private void BindTexture(TextureEntry? entry)
    {
        // 先解绑再释放:像素着色器仍持有视图引用时释放资源会留下悬空绑定。
        _textureCache.SwapCurrent(entry, CanRetainTextures, RecentTextureByteLimit,
            beforeRetirePrevious: _ => _context.Object.PSSetShaderResources(0, 1, NoShaderResources));
        UpdateGpuBytes();
        RefreshUploadPending();
    }

    /// <summary>Caution 仍保留最近窗口纹理;Warning/Critical 与恢复观察期一律不保留。</summary>
    private static bool CanRetainTextures => MemoryGovernor.CurrentLevel <= PressureLevel.Caution
        && !MemoryGovernor.InRecoveryHold;

    /// <summary>最近纹理字节上限:768 MB 与预算 1/6 取较小者;预算未知时用固定上限。</summary>
    private static long RecentTextureByteLimit
    {
        get
        {
            long budget = MemoryGovernor.BudgetBytes;
            return budget > 0 ? Math.Min(RecentTextureBytesCap, budget / 6) : RecentTextureBytesCap;
        }
    }

    /// <summary>刷新内存管家读取的 GPU 纹理占用(当前 + 最近缓存 + 复用空纹理的字节,含 mip 链;另含亚克力区段纹理与噪点)。</summary>
    private void UpdateGpuBytes()
    {
        long total = _textureCache.TotalBytes + _backdropBytes + TitleBarSourceBytes + GlassBridgeBytes
            + (_stagedUpload?.Bytes ?? 0);
        Interlocked.Exchange(ref _gpuBytes, total);
    }

    /// <summary>内存压力下的修剪请求(可能在探测线程调用):只标记,清场交给 UI 线程。</summary>
    private void RequestTrim()
    {
        Interlocked.Exchange(ref _trimRequested, 1);
        TryPostToUiThread(TrimCachedTextures);
    }

    /// <summary>丢掉全部非当前纹理与复用空纹理(Warning 及以上;Caution 保留最近窗口)。</summary>
    private void TrimCachedTextures()
    {
        if (Interlocked.Exchange(ref _trimRequested, 0) == 0 || _disposed) return;
        _textureCache.TrimRecentAndSpares();
        UpdateGpuBytes();
    }

    /// <summary>
    /// 主图适应区四边内边距:主图视图铺满整个窗口,栏位背景与标题栏浮在照片之上,照片只在适应区内适应、
    /// 放大后可越过栏缘。适应态重新适应,放大态只按新边界钳制平移(照片自身的绘制范围仍是整个视图)。
    /// 尚未布局时只记下内边距,首次布局由尺寸变化统一重算。
    /// </summary>
    /// <param name="insets">四边内边距(本视图 DIP,负值按 0)。</param>
    public void SetFitInsets(EdgeInsets insets)
    {
        if (_disposed) return;
        var fit = new EdgeInsets(Math.Max(0, insets.Left), Math.Max(0, insets.Top),
            Math.Max(0, insets.Right), Math.Max(0, insets.Bottom));
        if (fit == _viewport.FitInsets) return;

        double oldCenterX = _viewport.FitCenterX, oldCenterY = _viewport.FitCenterY;
        _viewport.SetFitInsets(fit);
        if (!_laidOut) return;

        // SHELL-01：栏位显隐与换向只移动适应区，放大态按适应区中心的位移平移，保持同一图像点居中（与 macOS 同口径）。
        if (_viewport.IsFit) _viewport.FitToView();
        else _viewport.PanBy(_viewport.FitCenterX - oldCenterX, _viewport.FitCenterY - oldCenterY);
        Draw();
        NotifyViewportChanged();
    }

    /// <summary>当前主图适应区四边内边距(本视图 DIP)。</summary>
    internal EdgeInsets FitInsets => _viewport.FitInsets;

    /// <summary>适应视口:照片整幅放进适应区并居中显示。</summary>
    public void FitToView()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _touchInertiaCancelled = true;
        _viewport.FitToView();
        Draw();
        NotifyViewportChanged();
    }

    /// <summary>
    /// 在“适应”与“100%”之间切换;切到 100% 时优先回到照片对焦点,否则以给定视口坐标(默认视口中心)为锚点。
    /// </summary>
    /// <param name="anchorX">锚点 X(逻辑单位);null 取视口中心或对焦点。</param>
    /// <param name="anchorY">锚点 Y(逻辑单位);null 取视口中心或对焦点。</param>
    public void ToggleFit(double? anchorX = null, double? anchorY = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _touchInertiaCancelled = true;
        _viewport.ToggleFit(anchorX.HasValue && anchorY.HasValue ? (anchorX.Value, anchorY.Value) : null);
        Draw();
        NotifyViewportChanged();
    }

    /// <summary>以视口坐标为锚点按比例缩放。</summary>
    /// <param name="factor">缩放倍率。</param>
    /// <param name="anchorX">锚点 X(逻辑单位);null 取视口中心。</param>
    /// <param name="anchorY">锚点 Y(逻辑单位);null 取视口中心。</param>
    public void ZoomBy(double factor, double? anchorX = null, double? anchorY = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _touchInertiaCancelled = true;
        _viewport.ZoomBy(factor, anchorX.HasValue && anchorY.HasValue ? (anchorX.Value, anchorY.Value) : null);
        Draw();
        NotifyViewportChanged();
    }

    /// <summary>精确滚动(触控板/高精度滚轮)平移照片;平移不改变视口与 LOD 需求,故不上报。</summary>
    /// <param name="deltaX">横向位移(逻辑单位)。</param>
    /// <param name="deltaY">纵向位移(逻辑单位)。</param>
    public void PanBy(double deltaX, double deltaY)
    {
        if (_disposed || _viewport.IsFit || _textureCache.Current == null)
        {
            return;
        }

        _viewport.PanBy(deltaX, deltaY);
        Draw();
    }

    /// <summary>释放全部 GPU 资源(按创建逆序),不触碰可视树。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 没有期望帧:在途拷贝收尾时不会交换上屏(暂存纹理按是否仍在写映射内存决定能否立即释放)。
        _wanted = null;
        Volatile.Write(ref _uploadPending, 0);
        if (_memoryClient != null)
        {
            MemoryGovernor.Unregister(_memoryClient);
            _memoryClient = null;
        }

        CastExtensions.As<ISwapChainPanelNativeWinUI>(this).SetSwapChain(null).ThrowOnError();
        _context.Object.ClearState();
        // 后台仍在写映射内存的暂存纹理不能解映射/释放(会让后台线程写进已释放内存),留给进程回收;
        // 已经写完的直接清掉。
        if (_stagedUpload is { } staged)
        {
            _stagedUpload = null;
            if (Volatile.Read(ref staged.Copying) == 0)
            {
                _context.Object.Unmap(staged.Texture.Object, 0);
                staged.ReleaseTexture();
            }
        }

        _textureCache.ClearAll();
        _backdropRegions = [];
        ReleaseBackdropTextures();
        DisposeOutputColor();
        Interlocked.Exchange(ref _gpuBytes, 0);
        _renderTarget?.Dispose();
        ReleaseGlassBridgeSurfaces();
        DisposeBridgeBlitResources();
        ReleaseTitleBarSource();
        _swapChain.Dispose();
        _noiseView?.Dispose();
        _noiseTexture?.Dispose();
        _noiseSampler.Dispose();
        _backdropBlend.Dispose();
        _bandParameters.Dispose();
        _bandAcrylicShader.Dispose();
        _bandBlurShader.Dispose();
        _bandDownsampleShader.Dispose();
        _bandVertexShader.Dispose();
        _parameters.Dispose();
        _pointSampler.Dispose();
        _sampler.Dispose();
        _pixelShader.Dispose();
        _vertexShader.Dispose();
        _context.Dispose();
        _device.Dispose();
    }

    /// <summary>视口物理尺寸变化:重建缓冲与渲染目标、重设合成矩阵、重算适应缩放并重绘。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">尺寸变化参数。</param>
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSurface("resize");

    /// <summary>跨屏 DPI 变化:逻辑尺寸可能不变,但物理缓冲必须按新栅格化比重建。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="args">事件参数。</param>
    private void OnCompositionScaleChanged(SwapChainPanel sender, object args) => UpdateSurface("composition scale");

    /// <summary>物理缓冲重建与几何重算的唯一落点;面板尚无布局尺寸时只标记未布局,不上报视口。</summary>
    /// <param name="stage">诊断阶段名。</param>
    private void UpdateSurface(string stage)
    {
        if (_disposed) return;
        try
        {
            if (ActualWidth <= 0 || ActualHeight <= 0)
            {
                // 首次布局前 ActualWidth/Height 为 0。此时交换链仍是构造期的 1×1 占位尺寸,
                // 绝不能把它当成真实视口上报:上层会据此发布 1×1 的代理适应区,
                // 整批照片的代理目标随之被压成 1 像素(实测主图退化成放大后的色块)。
                _laidOut = false;
                return;
            }
            double raster = PhysicalPixelsPerDip;
            _viewport.ResizeView(ActualWidth, ActualHeight, raster);
            _laidOut = true;
            uint width = (uint)Math.Round(ActualWidth * raster);
            uint height = (uint)Math.Round(ActualHeight * raster);
            if (width != _pixelWidth || height != _pixelHeight)
            {
                _context.Object.OMSetRenderTargets(0, null, null);
                _renderTarget?.Dispose();
                _renderTarget = null;
                _swapChain.ResizeBuffers(BufferCount, width, height, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, 0);
                _pixelWidth = width;
                _pixelHeight = height;
                CreateRenderTarget();
            }
            ApplyCompositionTransform();
            if (_viewport.IsFit) _viewport.FitToView();
            else _viewport.ClampPan();
            Draw();
            NotifyViewportChanged();
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view " + stage, ex);
        }
    }

    /// <summary>为 D3D11 自动轮转的 buffer 0 建立渲染目标；仅在 ResizeBuffers 后重建。</summary>
    private void CreateRenderTarget()
    {
        using var buffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _renderTarget = _device.CreateRenderTargetView(buffer, null);
    }

    /// <summary>
    /// 启动期记一条图形拓扑：D3D11 设备落在哪个适配器、各适配器有哪些输出（谁接着显示器）。
    /// 设备跟随"接了输出的适配器",远程/虚拟显示会话里输出挂在核显上时设备也落在核显(与解码争系统内存),
    /// 这类问题只能从这条日志判断，不涉及任何每帧开销。
    /// </summary>
    private void LogDisplayTopology()
    {
        try
        {
            using var dxgiDevice = _device.AsComObject<IDXGIDevice1>(true);
            using var adapter = dxgiDevice.GetAdapter();
            var device = adapter.GetDesc();
            var text = new StringBuilder(256);
            text.Append("photo view: 设备适配器=").Append(device.Description)
                .Append(" vendor=0x").Append(device.VendorId.ToString("X4"))
                .Append(" luid=").Append(device.AdapterLuid.HighPart.ToString("X8")).Append(':').Append(device.AdapterLuid.LowPart.ToString("X8"))
                .Append(" dedicatedMB=").Append(device.DedicatedVideoMemory.ToInt64() >> 20);
            using var factory = adapter.GetFactory2();
            var index = 0;
            foreach (var each in factory.EnumAdapters())
            {
                using (each)
                {
                    var desc = each.GetDesc();
                    text.Append(" | [").Append(index).Append("] ").Append(desc.Description);
                    foreach (var output in each.EnumOutputs())
                    {
                        using (output)
                        {
                            var od = output.GetDesc();
                            text.Append(' ').Append(od.DeviceName)
                                .Append(' ').Append(od.DesktopCoordinates.right - od.DesktopCoordinates.left)
                                .Append('x').Append(od.DesktopCoordinates.bottom - od.DesktopCoordinates.top)
                                .Append(" attached=").Append(od.AttachedToDesktop);
                        }
                    }
                }

                index++;
            }

            NativeStartupLog.Write(text.ToString());
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("display topology", ex);
        }
    }

    /// <summary>告诉合成器交换链缓冲已是物理像素,抵消 XAML 再乘一次的合成缩放。</summary>
    private void ApplyCompositionTransform()
    {
        double raster = PhysicalPixelsPerDip;
        var matrix = new DXGI_MATRIX_3X2_F { _11 = (float)(1 / raster), _22 = (float)(1 / raster) };
        _swapChain.Object.SetMatrixTransform(ref matrix).ThrowOnError();
    }

    /// <summary>按当前几何重绘一帧并呈现;无纹理时只清屏。</summary>
    private void Draw()
    {
        if (_disposed || _renderTarget == null) return;
        long started = Stopwatch.GetTimestamp();
        RenderScene();
        CopyTitleBarSource();
        // 玻璃桥接取的就是这一帧的像素;必须在 Present 之前拷进各自的绘制表面。
        CopyGlassBridgeSurfaces();
        double renderMs = WindowsUploadStats.Elapsed(started);
        long presentStarted = Stopwatch.GetTimestamp();
        _swapChain.Present(1, 0);
        WindowsUploadStats.RecordDraw(renderMs, WindowsUploadStats.Elapsed(presentStarted));
        NotifyFrameSubmitted();
        RenderStateChanged?.Invoke();
    }

    /// <summary>只把当前几何画进后台缓冲(不呈现);回读像素的验收入口在呈现前调用它。</summary>
    private unsafe void RenderScene()
    {
        if (_disposed || _renderTarget == null) return;
        _context.Object.OMSetRenderTargets(1, [_renderTarget.Object], null);
        _context.Object.ClearRenderTargetView(_renderTarget.Object, ClearColor);
        if (_textureCache.Current is { } current)
        {
            _parameterData[0] = _pixelWidth;
            _parameterData[1] = _pixelHeight;
            _parameterData[4] = (float)DisplayWidth;
            _parameterData[5] = (float)DisplayHeight;
            _parameterData[8] = (float)_viewport.Scale;
            _parameterData[9] = (float)_viewport.PanX;
            _parameterData[10] = (float)_viewport.PanY;
            _parameterData[11] = _viewport.Orientation;
            _parameterData[12] = (float)PhysicalPixelsPerDip;

            // 源线性 RGB → 线性 scRGB 的矩阵与 TRC 契约(线性 F16 源为单位矩阵、mode 0 直通)。
            var transform = current.ColorTransform;
            _parameterData[16] = transform.M00;
            _parameterData[17] = transform.M01;
            _parameterData[18] = transform.M02;
            _parameterData[19] = transform.Mode;
            _parameterData[20] = transform.M10;
            _parameterData[21] = transform.M11;
            _parameterData[22] = transform.M12;
            _parameterData[24] = transform.M20;
            _parameterData[25] = transform.M21;
            _parameterData[26] = transform.M22;
            _parameterData[27] = current.MipCount - 1;
            _parameterData[28] = transform.G;
            _parameterData[29] = transform.A;
            _parameterData[30] = transform.B;
            _parameterData[31] = transform.C;
            _parameterData[32] = transform.D;
            _parameterData[33] = transform.E;
            _parameterData[34] = transform.F;

            // 适应态静止且代理显示尺寸与目标绘制尺寸相差在容差内时,把绘制矩形吸附到物理整像素,
            // 消除亚像素双线性软化;只改本帧常量,绝不回写视口。
            double raster = PhysicalPixelsPerDip;
            double drawWidth = DisplayWidth * _viewport.Scale * raster;
            double drawHeight = DisplayHeight * _viewport.Scale * raster;
            double centerX = _pixelWidth * 0.5 + _viewport.PanX * raster;
            double centerY = _pixelHeight * 0.5 + _viewport.PanY * raster;
            var (left, top, snappedWidth, snappedHeight, snapped) = PhotoRenderSnap.ComputeDrawRectPixels(
                _pixelWidth, _pixelHeight, drawWidth, drawHeight, centerX, centerY,
                _viewport.IsFit, current.Width, current.Height, _viewport.Orientation);
            if (snapped)
            {
                // 着色器 physical = (corner * imageSize.xy * scalePan.x + float2(scalePan.y, scalePan.z)) * rasterization.x;
                // 代入下方常量后等价于 corner * (snappedWidth, snappedHeight) + (吸附中心 − 视口中心),零着色器改动。
                _parameterData[4] = (float)snappedWidth;
                _parameterData[5] = (float)snappedHeight;
                _parameterData[8] = (float)(1.0 / raster);
                _parameterData[9] = (float)((left + snappedWidth * 0.5 - _pixelWidth * 0.5) / raster);
                _parameterData[10] = (float)((top + snappedHeight * 0.5 - _pixelHeight * 0.5) / raster);
            }

            // 缩小显示且未吸附到 1:1 时由像素着色器在单层 mip 上做 Mitchell 重建;其余走三线性采样。
            _parameterData[23] = snapped ? 0f : 1f;

            fixed (float* pointer = _parameterData)
                _context.Object.UpdateSubresource(_parameters.Object, 0, IntPtr.Zero, (IntPtr)pointer, 0, 0);

            _context.Object.RSSetViewports(1, [new D3D11_VIEWPORT { Width = _pixelWidth, Height = _pixelHeight, MinDepth = 0, MaxDepth = 1 }]);
            _context.Object.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            _context.Object.VSSetShader(_vertexShader.Object, null, 0);
            _context.Object.PSSetShader(_pixelShader.Object, null, 0);
            _context.Object.VSSetConstantBuffers(0, 1, [_parameters.Object]);
            _context.Object.PSSetConstantBuffers(0, 1, [_parameters.Object]);
            _context.Object.PSSetShaderResources(0, 1, [current.View.Object]);
            _context.Object.PSSetSamplers(0, 2, [_sampler.Object, _pointSampler.Object]);
            _context.Object.Draw(4, 0);
        }

        // 亚克力区段最后画:它们取的就是这一帧照片(含黑底与前面区段)的实际像素。
        DrawBackdropRegions();
        RenderOutputColor();
    }

    /// <summary>
    /// 设置压在照片上的亚克力区段(栏位背景、标题栏与浮动按钮衬底,均用本视图的 DIP 坐标,按列表顺序绘制)。
    /// WinUI 3 的 <c>SwapChainPanel</c> 取不到 <c>AcrylicBrush</c> 背板,这些区段的亚克力由这里在交换链内绘制:
    /// 每个区段都从当时的后台缓冲取样,因此叠在前一个区段上的区段看到的是已合成完的结果(亚克力叠亚克力)。
    /// 每次正常绘制都按当前几何重画,视口/缩放/换图变化不必重新设置;区段与配方都没变时不重绘。
    /// </summary>
    /// <param name="regions">区段列表(本视图 DIP 坐标);空列表表示不画背板,宽高不超过 0.5 的项忽略。</param>
    /// <param name="recipe">亚克力配方(主题画刷的运行时取值)。</param>
    /// <param name="refreshTitleBarSource">是否需要为新的标题栏取样表面提交一帧。</param>
    public void SetBackdropRegions(IReadOnlyList<BackdropRegion> regions, AcrylicBackdropRecipe recipe,
        bool refreshTitleBarSource = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var kept = new List<BackdropRegion>(regions.Count);
        foreach (var region in regions)
        {
            if (region.Bounds.Width <= 0.5 || region.Bounds.Height <= 0.5) continue;
            kept.Add(region);
        }

        var next = kept.ToArray();
        if (RegionsEqual(_backdropRegions, next) && recipe.NearlyEquals(_backdropRecipe))
        {
            if (refreshTitleBarSource) Draw();
            return;
        }

        _backdropRegions = next;
        _backdropRecipe = recipe;
        TrimBackdropSets(next.Length);
        Draw();
    }

    /// <summary>当前要画的亚克力区段(本视图 DIP 坐标),供验收核对。</summary>
    internal IReadOnlyList<BackdropRegion> BackdropRegions => _backdropRegions;

    /// <summary>两组区段是否逐项完全一致(尺寸、位置与圆角都相同)。</summary>
    /// <param name="left">其一</param>
    /// <param name="right">其二</param>
    /// <returns>逐项相等时为 true</returns>
    private static bool RegionsEqual(BackdropRegion[] left, BackdropRegion[] right)
    {
        if (left.Length != right.Length) return false;
        for (var index = 0; index < left.Length; index++)
        {
            if (left[index] != right[index]) return false;
        }

        return true;
    }

    /// <summary>WinUI 亚克力噪点纹理是否已载入(缺资源时区段不叠噪点,只记一次诊断)。</summary>
    internal bool HasBackdropNoise => _noiseView != null;

    /// <summary>
    /// 在已画好照片的后台缓冲上补亚克力区段:逐段复制区域 → 降采样并转 sRGB → 可分离高斯
    /// → 按配方做亮度混合与颜色混合、叠 2% 噪点 → 按圆角覆盖度与原照片混合,写回同一后台缓冲。
    /// 每段都从当时的后台缓冲重新取样,所以后画的区段看到的是前面区段已经合成完的结果。
    /// 只碰 buffer 0 与自建临时纹理,不改变「单张可渲染缓冲」的既有约束。
    /// </summary>
    private unsafe void DrawBackdropRegions()
    {
        if (_backdropFailed || _renderTarget == null || _backdropRegions.Length == 0) return;
        if (_pixelWidth == 0 || _pixelHeight == 0) return;

        try
        {
            _backdropClock.Restart();
            double scale = PhysicalPixelsPerDip;
            var recipe = _backdropRecipe;
            int viewportWidth = (int)_pixelWidth;
            int viewportHeight = (int)_pixelHeight;

            EnsureNoiseTexture();
            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _context.Object.OMSetRenderTargets(0, null, null);
            _context.Object.PSSetShaderResources(0, 1, NoShaderResources);

            // WinUI 颜色混合、回退色和噪点在各段保持一致;标题栏只单独校准亮度层。
            _bandParameterData[16] = recipe.Tint.R;
            _bandParameterData[17] = recipe.Tint.G;
            _bandParameterData[18] = recipe.Tint.B;
            _bandParameterData[19] = recipe.TintOpacity;
            _bandParameterData[24] = recipe.FallbackLinear.R;
            _bandParameterData[25] = recipe.FallbackLinear.G;
            _bandParameterData[26] = recipe.FallbackLinear.B;
            _bandParameterData[27] = recipe.HasLuminosityLayer ? 0f : 1f;
            // 噪点按 DIP 平铺(WinUI 噪点画刷 1 纹素 = 1 DIP,256 × 256),原点固定在本视图左上角。
            _bandParameterData[36] = (float)(1.0 / (NoiseTileSize * scale));
            _bandParameterData[37] = _noiseView != null ? AcrylicBackdropRecipe.NoiseOpacity : 0f;
            _bandParameterData[38] = 0f;
            _bandParameterData[39] = 0f;
            // SHELL-12：栏底单 pass 无钳制 Rec.709 矩阵参数（对齐 iOS 27 / macOS / Android 栏底口径）。
            float barOpacity = (float)DesignTokens.ShellBarOverlayOpacity;
            uint barOverlay = DesignTokens.ColorBarOverlay;
            _bandParameterData[40] = barOpacity * (((barOverlay >> 16) & 0xFFu) / 255f);
            _bandParameterData[41] = barOpacity * (((barOverlay >> 8) & 0xFFu) / 255f);
            _bandParameterData[42] = barOpacity * ((barOverlay & 0xFFu) / 255f);
            _bandParameterData[43] = 1f - barOpacity;
            _bandParameterData[44] = 0f;
            _bandParameterData[45] = (float)DesignTokens.ShellBarVibrancySaturation;
            _bandParameterData[46] = 0f;
            _bandParameterData[47] = 0f;

            _context.Object.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
            _context.Object.VSSetShader(_bandVertexShader.Object, null, 0);
            _context.Object.VSSetConstantBuffers(1, 1, [_bandParameters.Object]);
            _context.Object.PSSetConstantBuffers(1, 1, [_bandParameters.Object]);
            _context.Object.PSSetSamplers(0, 1, [_sampler.Object]);
            _context.Object.PSSetSamplers(1, 1, [_noiseSampler.Object]);

            var created = false;
            var sizes = _backdropCostLogged ? null : new StringBuilder(64);
            for (var index = 0; index < _backdropRegions.Length; index++)
            {
                var region = _backdropRegions[index];
                var bounds = region.Bounds;
                int left = Math.Clamp((int)Math.Round(bounds.X * scale), 0, viewportWidth);
                int top = Math.Clamp((int)Math.Round(bounds.Y * scale), 0, viewportHeight);
                int right = Math.Clamp((int)Math.Round((bounds.X + bounds.Width) * scale), 0, viewportWidth);
                int bottom = Math.Clamp((int)Math.Round((bounds.Y + bounds.Height) * scale), 0, viewportHeight);
                if (right <= left || bottom <= top) continue;

                var luminosityGray = WindowsTitleBar.LuminosityTint;
                _bandParameterData[20] = region.IsTitleBar ? luminosityGray : recipe.Tint.R;
                _bandParameterData[21] = region.IsTitleBar ? luminosityGray : recipe.Tint.G;
                _bandParameterData[22] = region.IsTitleBar ? luminosityGray : recipe.Tint.B;
                _bandParameterData[23] = !recipe.HasLuminosityLayer ? 0f : region.IsTitleBar
                    ? WindowsTitleBar.LuminosityOpacity : recipe.LuminosityOpacity;
                // 栏底使用单 pass 无钳制 Rec.709 矩阵对齐 iOS 27；标题栏回退区段维持独立校准的亚克力配方。
                _bandParameterData[44] = region.IsTitleBar ? 0f : 1f;

                // SHELL-12：栏底模糊标准差统一取 shell.bar.blur.radius（30 DIP，与标题栏同源）。
                // 栏边界严格钳制：只复制栏矩形自身的后台缓冲区域，不再外扩栏外照片；
                // 水平/垂直高斯模糊由 D3D11_TEXTURE_ADDRESS_CLAMP 采样器在栏边界钳制，消除跨栏缘色染。
                float sigma = (float)(DesignTokens.ShellBarBlurRadius * scale);
                int margin = 0;
                int logicalLeft = left - margin;
                int logicalTop = top - margin;
                int logicalRight = right + margin;
                int logicalBottom = bottom + margin;
                int copyLeft = Math.Max(0, logicalLeft);
                int copyTop = Math.Max(0, logicalTop);
                int copyRight = Math.Min(viewportWidth, logicalRight);
                int copyBottom = Math.Min(viewportHeight, logicalBottom);
                uint logicalWidth = (uint)(logicalRight - logicalLeft);
                uint logicalHeight = (uint)(logicalBottom - logicalTop);
                uint copyWidth = (uint)(copyRight - copyLeft);
                uint copyHeight = (uint)(copyBottom - copyTop);
                if (copyWidth == 0 || copyHeight == 0) continue;

                var set = EnsureBackdropSet(index);
                if (EnsureBackdropTextures(set, copyWidth, copyHeight, logicalWidth, logicalHeight)) created = true;
                var source = set.Source;
                var sourceView = set.SourceView;
                var scratchSource = set.ScratchView[0];
                var scratchSourceSecond = set.ScratchView[1];
                var scratchTarget = set.ScratchTarget[0];
                var scratchTargetSecond = set.ScratchTarget[1];
                if (source is null || sourceView is null || scratchSource is null || scratchSourceSecond is null
                    || scratchTarget is null || scratchTargetSecond is null) continue;
                uint reducedWidth = set.ScratchSize.Width;
                uint reducedHeight = set.ScratchSize.Height;
                if (sizes != null)
                {
                    sizes.Append(index == 0 ? string.Empty : ", ")
                        .Append(region.Bounds.Width.ToString("0")).Append('x').Append(region.Bounds.Height.ToString("0"))
                        .Append(" DIP / ").Append(right - left).Append('x').Append(bottom - top)
                        .Append(" px 圆角=").Append(region.CornerRadius.ToString("0.#"));
                }

                // 1) 后台缓冲的真实像素区域 → 本段的源纹理(此时已含前面区段合成完的结果)。
                var box = new Box3D
                {
                    Left = (uint)copyLeft,
                    Top = (uint)copyTop,
                    Front = 0,
                    Right = (uint)copyRight,
                    Bottom = (uint)copyBottom,
                    Back = 1,
                };
                _context.Object.CopySubresourceRegion(source.Object, 0, 0, 0, 0, backBuffer.Object, 0, (IntPtr)(&box));

                // 本段的真实像素在逻辑源区里的范围。
                _bandParameterData[28] = (copyLeft - logicalLeft) / (float)logicalWidth;
                _bandParameterData[29] = (copyRight - logicalLeft) / (float)logicalWidth;
                _bandParameterData[30] = (copyTop - logicalTop) / (float)logicalHeight;
                _bandParameterData[31] = (copyBottom - logicalTop) / (float)logicalHeight;

                // 2) 降采样 4 倍并转 sRGB。
                SetBandTarget(scratchTarget, reducedWidth, reducedHeight);
                WriteBandParameters(0, 0, reducedWidth, reducedHeight, reducedWidth, reducedHeight, 1, 1, 0, 0,
                    1f / logicalWidth, 1f / logicalHeight, 0, 0);
                _context.Object.PSSetShader(_bandDownsampleShader.Object, null, 0);
                _context.Object.PSSetShaderResources(0, 1, [sourceView.Object]);
                _context.Object.Draw(4, 0);

                // 3) 可分离高斯:水平进第二张小图,垂直回第一张(半径按降采样折算)。
                float reducedSigma = sigma * 0.25f;
                float reducedRadius = (float)Math.Ceiling(3 * (double)reducedSigma);
                for (var pass = 0; pass < 2; pass++)
                {
                    var horizontal = pass == 0;
                    var passSource = horizontal ? scratchSource : scratchSourceSecond;
                    var passTarget = horizontal ? scratchTargetSecond : scratchTarget;
                    SetBandTarget(passTarget, reducedWidth, reducedHeight);
                    WriteBandParameters(0, 0, reducedWidth, reducedHeight, reducedWidth, reducedHeight, 1, 1, 0, 0,
                        horizontal ? 1f / reducedWidth : 0f, horizontal ? 0f : 1f / reducedHeight, reducedSigma, reducedRadius);
                    _context.Object.PSSetShaderResources(0, 1, [passSource.Object]);
                    _context.Object.PSSetShader(_bandBlurShader.Object, null, 0);
                    _context.Object.Draw(4, 0);
                }

                // 4) 合成到后台缓冲的区段矩形:采样模糊结果,按配方混合,圆角外按覆盖度与原照片混合。
                _context.Object.OMSetRenderTargets(1, [_renderTarget.Object], null);
                _context.Object.RSSetViewports(1, [new D3D11_VIEWPORT { Width = _pixelWidth, Height = _pixelHeight, MinDepth = 0, MaxDepth = 1 }]);
                float radius = (float)Math.Clamp(region.CornerRadius * scale, 0d,
                    Math.Min(right - left, bottom - top) / 2.0);
                _bandParameterData[32] = radius;
                _bandParameterData[33] = 0f;
                _bandParameterData[34] = 0f;
                _bandParameterData[35] = 0f;
                WriteBandParameters(left, top, right - left, bottom - top, _pixelWidth, _pixelHeight,
                    (right - left) / (float)logicalWidth, (bottom - top) / (float)logicalHeight,
                    (left - logicalLeft) / (float)logicalWidth, (top - logicalTop) / (float)logicalHeight, 1, 1, 0, 0);
                _context.Object.PSSetShader(_bandAcrylicShader.Object, null, 0);
                _context.Object.PSSetShaderResources(0, 1, [scratchSource.Object]);
                if (_noiseView != null)
                {
                    _context.Object.PSSetShaderResources(1, 1, [_noiseView.Object]);
                }

                // 圆角覆盖度写进 alpha,故只这一次绘制开混合,画完立刻恢复默认混合(否则后续区段的离屏阶段会被混合)。
                _context.Object.OMSetBlendState(_backdropBlend.Object, OpaqueBlendFactor, uint.MaxValue);
                _context.Object.Draw(4, 0);
                _context.Object.OMSetBlendState(null, OpaqueBlendFactor, uint.MaxValue);
            }

            _context.Object.PSSetShaderResources(0, 1, NoShaderResources);
            _context.Object.PSSetShaderResources(1, 1, NoShaderResources);
            _backdropClock.Stop();
            // 只报"纹理已就位"的稳态耗时:建纹理那一帧的量级完全不同。
            if (!_backdropCostLogged && !created)
            {
                _backdropCostLogged = true;
                NativeStartupLog.Write($"backdrop regions: 稳态绘制耗时 {_backdropClock.Elapsed.TotalMilliseconds:0.00}ms"
                    + $" 区段数={_backdropRegions.Length} [{sizes}]");
            }
        }
        catch (Exception ex)
        {
            _backdropFailed = true;
            NativeStartupLog.Fail("backdrop regions", ex);
        }
    }

    /// <summary>WinUI 亚克力噪点资源的边长(纹素;WinUI 按 1 纹素 = 1 DIP 平铺)。</summary>
    private const double NoiseTileSize = 256;

    /// <summary>
    /// 载入 WinUI 随包的亚克力噪点纹理(<c>Microsoft.UI.Xaml/Assets/NoiseAsset_256x256_PNG.png</c>,与 XAML 亚克力同一张),
    /// 只试一次;缺失或解码失败时区段不叠噪点并记一条诊断。
    /// </summary>
    private void EnsureNoiseTexture()
    {
        if (_noiseLoaded) return;
        _noiseLoaded = true;
        var path = Path.Combine(AppContext.BaseDirectory, "Microsoft.UI.Xaml", "Assets", "NoiseAsset_256x256_PNG.png");
        try
        {
            using var decoded = File.Exists(path) ? SKBitmap.Decode(path) : null;
            if (decoded == null)
            {
                NativeStartupLog.Write($"backdrop regions: 缺少 WinUI 噪点资源 {path},区段不叠噪点");
                return;
            }

            using var pixels = decoded.Copy(SKColorType.Rgba8888);
            var description = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)pixels.Width,
                Height = (uint)pixels.Height,
                MipLevels = 1,
                ArraySize = 1,
                // 不用 _SRGB 格式:混合在 gamma 编码值上做,采样值就要是编码值本身。
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            _noiseTexture = _device.CreateTexture2D(description, null);
            _context.Object.UpdateSubresource(_noiseTexture.Object, 0, IntPtr.Zero, pixels.GetPixels(), (uint)pixels.RowBytes, 0);
            _noiseView = _device.CreateShaderResourceView(_noiseTexture, null);
            UpdateBackdropBytes();
        }
        catch (Exception ex)
        {
            _noiseView?.Dispose();
            _noiseView = null;
            _noiseTexture?.Dispose();
            _noiseTexture = null;
            NativeStartupLog.Fail("backdrop noise", ex);
        }
    }

    /// <summary>绑定背板临时纹理为渲染目标并设视口。</summary>
    /// <param name="target">渲染目标视图。</param>
    /// <param name="width">目标宽(物理像素)。</param>
    /// <param name="height">目标高(物理像素)。</param>
    private void SetBandTarget(IComObject<ID3D11RenderTargetView> target, uint width, uint height)
    {
        _context.Object.OMSetRenderTargets(1, [target.Object], null);
        _context.Object.RSSetViewports(1, [new D3D11_VIEWPORT { Width = width, Height = height, MinDepth = 0, MaxDepth = 1 }]);
    }

    /// <summary>写背板常量缓冲的目标矩形与 uv 变换。</summary>
    /// <param name="x">目标左上横坐标。</param>
    /// <param name="y">目标左上纵坐标。</param>
    /// <param name="width">目标宽。</param>
    /// <param name="height">目标高。</param>
    /// <param name="destWidth">目标缓冲宽。</param>
    /// <param name="destHeight">目标缓冲高。</param>
    /// <param name="uvScaleX">uv 横向跨度。</param>
    /// <param name="uvScaleY">uv 纵向跨度。</param>
    /// <param name="uvOffsetX">uv 横向起点。</param>
    /// <param name="uvOffsetY">uv 纵向起点。</param>
    /// <param name="blurScaleX">模糊单步 uv 横向(其他阶段忽略)。</param>
    /// <param name="blurScaleY">模糊单步 uv 纵向(其他阶段忽略)。</param>
    /// <param name="blurSigma">高斯标准差(降采样后)。</param>
    /// <param name="blurRadius">高斯半径。</param>
    private void WriteBandParameters(float x, float y, float width, float height, float destWidth, float destHeight,
        float uvScaleX, float uvScaleY, float uvOffsetX, float uvOffsetY,
        float blurScaleX, float blurScaleY, float blurSigma, float blurRadius)
    {
        _bandParameterData[0] = x;
        _bandParameterData[1] = y;
        _bandParameterData[2] = width;
        _bandParameterData[3] = height;
        _bandParameterData[4] = destWidth;
        _bandParameterData[5] = destHeight;
        _bandParameterData[6] = 0;
        _bandParameterData[7] = 0;
        _bandParameterData[8] = uvOffsetX;
        _bandParameterData[9] = uvOffsetY;
        _bandParameterData[10] = uvScaleX;
        _bandParameterData[11] = uvScaleY;
        _bandParameterData[12] = blurScaleX;
        _bandParameterData[13] = blurScaleY;
        _bandParameterData[14] = blurSigma;
        _bandParameterData[15] = blurRadius;
        UploadBandParameters();
    }

    /// <summary>把背板常量数据提交给 GPU(区段循环会改 0–15、28–35 号槽,故刷新入口独立)。</summary>
    private unsafe void UploadBandParameters()
    {
        fixed (float* pointer = _bandParameterData)
            _context.Object.UpdateSubresource(_bandParameters.Object, 0, IntPtr.Zero, (IntPtr)pointer, 0, 0);
    }

    /// <summary>
    /// 按真实像素区与逻辑源区尺寸建/重建本段的背板纹理(源纹理收真实像素;两张降采样乒乓图覆盖整块逻辑源区),
    /// 尺寸未变时复用。
    /// </summary>
    /// <param name="set">本段的纹理集。</param>
    /// <param name="sourceWidth">真实像素区宽(物理像素)。</param>
    /// <param name="sourceHeight">真实像素区高(物理像素)。</param>
    /// <param name="logicalWidth">逻辑源区宽(栏边界钳制下与真实像素区等宽)。</param>
    /// <param name="logicalHeight">逻辑源区高(栏边界钳制下与真实像素区等高)。</param>
    /// <returns>本次是否新建了纹理。</returns>
    private bool EnsureBackdropTextures(BackdropTextures set, uint sourceWidth, uint sourceHeight,
        uint logicalWidth, uint logicalHeight)
    {
        if (set.Matches(sourceWidth, sourceHeight, logicalWidth, logicalHeight)) return false;
        set.Dispose();

        set.Source = _device.CreateTexture2D(BandTextureDescription(sourceWidth, sourceHeight, renderTarget: false), null);
        set.SourceView = _device.CreateShaderResourceView(set.Source, null);
        uint width = Math.Max(1, (logicalWidth + 3) / 4);
        uint height = Math.Max(1, (logicalHeight + 3) / 4);
        for (var index = 0; index < set.Scratch.Length; index++)
        {
            var texture = _device.CreateTexture2D(BandTextureDescription(width, height, renderTarget: true), null);
            set.Scratch[index] = texture;
            set.ScratchView[index] = _device.CreateShaderResourceView(texture, null);
            set.ScratchTarget[index] = _device.CreateRenderTargetView(texture, null);
        }

        set.SourceSize = (sourceWidth, sourceHeight);
        set.LogicalSize = (logicalWidth, logicalHeight);
        set.ScratchSize = (width, height);
        set.Bytes = ((long)sourceWidth * sourceHeight + (2L * width * height)) * 8;
        UpdateBackdropBytes();
        NativeStartupLog.Write($"backdrop regions: 建纹理 源={sourceWidth}x{sourceHeight} 逻辑={logicalWidth}x{logicalHeight} 降采样={width}x{height}");
        return true;
    }

    /// <summary>背板临时纹理的通用描述(RGBA16F,可作 SRV;降采样乒乓图另加 RTV)。</summary>
    /// <param name="width">宽。</param>
    /// <param name="height">高。</param>
    /// <param name="renderTarget">是否同时作渲染目标。</param>
    /// <returns>纹理描述。</returns>
    private static D3D11_TEXTURE2D_DESC BandTextureDescription(uint width, uint height, bool renderTarget) => new()
    {
        Width = width,
        Height = height,
        MipLevels = 1,
        ArraySize = 1,
        Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
        Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
        BindFlags = renderTarget
            ? (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET)
            : (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        MiscFlags = 0,
    };

    /// <summary>取第 <paramref name="index"/> 段的纹理集,不够时补建(纹理本身按需再建)。</summary>
    /// <param name="index">区段序号。</param>
    /// <returns>该段的纹理集。</returns>
    private BackdropTextures EnsureBackdropSet(int index)
    {
        while (_backdropSets.Count <= index) _backdropSets.Add(new BackdropTextures());
        return _backdropSets[index];
    }

    /// <summary>区段数减少后释放多出来的纹理集(序号从尾部开始,保留的序号与区段对应关系不变)。</summary>
    /// <param name="count">保留的纹理集数量。</param>
    private void TrimBackdropSets(int count)
    {
        if (_backdropSets.Count <= count) return;
        while (_backdropSets.Count > count)
        {
            var extra = _backdropSets[^1];
            _backdropSets.RemoveAt(_backdropSets.Count - 1);
            extra.Dispose();
        }

        UpdateBackdropBytes();
    }

    /// <summary>释放全部区段纹理与视图(设备收尾)。</summary>
    private void ReleaseBackdropTextures()
    {
        foreach (var set in _backdropSets) set.Dispose();
        _backdropSets.Clear();
        UpdateBackdropBytes();
    }

    /// <summary>刷新背板纹理占用:各区段纹理之和加上常驻的噪点纹理。</summary>
    private void UpdateBackdropBytes()
    {
        long total = _noiseTexture != null ? (long)NoiseTileSize * (long)NoiseTileSize * 4 : 0;
        foreach (var set in _backdropSets) total += set.Bytes;
        _backdropBytes = total;
        UpdateGpuBytes();
    }

    /// <summary>
    /// 视口物理尺寸、适应区物理尺寸或 LOD 需求变化时上报一次(重复值不重报,避免每帧打扰加载会话)。
    /// 适应区尺寸纳入去重键:栏位显隐只改适应区、不改视口时,代理目标仍须随之刷新。
    /// </summary>
    private void NotifyViewportChanged()
    {
        if (_disposed || !_laidOut) return;
        bool needsFull = NeedsFull;
        var (fitPixelWidth, fitPixelHeight) = PhysicalFitViewport;
        if (_reported is { } reported
            && reported.Width == _pixelWidth && reported.Height == _pixelHeight
            && reported.FitWidth == fitPixelWidth && reported.FitHeight == fitPixelHeight
            && reported.NeedsFull == needsFull)
            return;
        _reported = (_pixelWidth, _pixelHeight, fitPixelWidth, fitPixelHeight, needsFull);
        ViewportChanged?.Invoke();
    }

    /// <summary>左键按下开始拖动平移,并捕获指针以接收视口外移动。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">指针事件参数。</param>
    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            var point = e.GetCurrentPoint(this);
            if (point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
            {
                _touchInertiaCancelled = true;
                _activeTouchPointers.Add(e.Pointer.PointerId);
                if (_activeTouchPointers.Count > 1)
                {
                    _touchMultiFinger = true;
                }
                TouchPointerPressed?.Invoke(e.Pointer.PointerId);
                return;
            }

            if (!point.Properties.IsLeftButtonPressed) return;
            _lastPointer = point.Position;
            _panning = CapturePointer(e.Pointer);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view press", ex);
        }
    }

    /// <summary>拖动平移(仅放大态);平移不改变视口与 LOD 需求,故不上报。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">指针事件参数。</param>
    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning) return;
        try
        {
            var position = e.GetCurrentPoint(this).Position;
            if (_viewport.IsFit)
            {
                _lastPointer = position;
                return;
            }
            _viewport.PanBy(position.X - _lastPointer.X, position.Y - _lastPointer.Y);
            _lastPointer = position;
            Draw();
            e.Handled = true;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view move", ex);
        }
    }

    /// <summary>松开左键结束拖动；同步维护触屏活跃指集合。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">指针事件参数。</param>
    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            _activeTouchPointers.Remove(e.Pointer.PointerId);
            return;
        }

        if (!_panning) return;
        _panning = false;
        ReleasePointerCapture(e.Pointer);
    }

    /// <summary>触屏指针取消时从活跃指集合移除。</summary>
    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            _activeTouchPointers.Remove(e.Pointer.PointerId);
            return;
        }

        _panning = false;
    }

    /// <summary>指针捕获丢失(如窗口失活)时同样结束拖动。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">指针事件参数。</param>
    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            _activeTouchPointers.Remove(e.Pointer.PointerId);
        }

        _panning = false;
    }

    /// <summary>触屏多指捏合与适应态单指轻扫起手：仅处理直接触摸，鼠标/笔保持原有指针拖动。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">操作开始参数。</param>
    private void OnManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) return;
        _touchInertiaCancelled = false;
        _touchPinched = false;
        _touchMultiFinger = _activeTouchPointers.Count > 1;
        _touchSwipeStartedFit = _viewport.IsFit;
        _touchSwipeEvaluated = false;
        _touchSwipeDx = 0;
        _touchSwipeDy = 0;
        _touchSwipeVx = 0;
        _touchSwipeVy = 0;
    }

    /// <summary>触屏捏合缩放与放大态拖动（含惯性平移）；适应态只累积单指轻扫样本。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">操作增量参数。</param>
    private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        if (e.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) return;
        if (_touchInertiaCancelled && e.IsInertial)
        {
            e.Complete();
            e.Handled = true;
            return;
        }

        if (!e.IsInertial && Math.Abs(e.Delta.Scale - 1f) > 1e-4f)
        {
            _touchPinched = true;
            double factor = Math.Clamp(
                e.Delta.Scale,
                ModifierWheelAccumulator.MinStepZoom,
                ModifierWheelAccumulator.MaxStepZoom);
            _viewport.ZoomBy(factor, (e.Position.X, e.Position.Y));
            Draw();
            NotifyViewportChanged();
        }

        if (!_viewport.IsFit)
        {
            _viewport.PanBy(e.Delta.Translation.X, e.Delta.Translation.Y);
            Draw();
        }

        if (_touchSwipeStartedFit && !_touchPinched && !_touchMultiFinger && !e.IsInertial)
        {
            _touchSwipeDx = e.Cumulative.Translation.X;
            _touchSwipeDy = e.Cumulative.Translation.Y;
            _touchSwipeVx = e.Velocities.Linear.X * 1000.0;
            _touchSwipeVy = e.Velocities.Linear.Y * 1000.0;
        }

        e.Handled = true;
    }

    /// <summary>
    /// 触屏抬手进入惯性前立即评估适应态轻扫（INPUT-06），避免等虚拟惯性结束才翻页；
    /// 适应态不需要平移惯性，直接归零惯性位移。
    /// </summary>
    private void OnManipulationInertiaStarting(object sender, ManipulationInertiaStartingRoutedEventArgs e)
    {
        if (e.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) return;
        if (_touchSwipeStartedFit && !_touchPinched && !_touchMultiFinger && _viewport.IsFit && !_touchSwipeEvaluated)
        {
            _touchSwipeEvaluated = true;
            double vx = e.Velocities.Linear.X * 1000.0;
            double vy = e.Velocities.Linear.Y * 1000.0;
            int direction = PhotoSwipeGesture.Evaluate(_touchSwipeDx, _touchSwipeDy, vx, vy);
            if (direction != 0)
            {
                SwipeRequested?.Invoke(direction);
            }

            e.TranslationBehavior.DesiredDisplacement = 0;
            e.Handled = true;
        }
    }

    /// <summary>触屏操作结束：无惯性起手的慢速轻扫在这里补做一次判定并复位状态。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">操作完成参数。</param>
    private void OnManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) return;
        if (!_touchSwipeEvaluated && _touchSwipeStartedFit && !_touchPinched && !_touchMultiFinger && _viewport.IsFit)
        {
            int direction = PhotoSwipeGesture.Evaluate(_touchSwipeDx, _touchSwipeDy, _touchSwipeVx, _touchSwipeVy);
            if (direction != 0)
            {
                SwipeRequested?.Invoke(direction);
            }
        }

        _activeTouchPointers.Clear();
        _touchInertiaCancelled = false;
        _touchPinched = false;
        _touchMultiFinger = false;
        _touchSwipeStartedFit = false;
        _touchSwipeEvaluated = false;
        _touchSwipeDx = 0;
        _touchSwipeDy = 0;
        _touchSwipeVx = 0;
        _touchSwipeVy = 0;
        e.Handled = true;
    }

    /// <summary>双击在适应与 100% 之间切换,并以双击点作锚点。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">双击事件参数。</param>
    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        try
        {
            _panning = false;
            var position = e.GetPosition(this);
            ToggleFit(position.X, position.Y);
            e.Handled = true;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("photo view double tap", ex);
        }
    }

    /// <summary>
    /// 一段亚克力区段专用的 GPU 纹理:后台缓冲拷贝(源纹理,收真实像素)+ 两张 1/4 降采样乒乓图
    /// (含着色器视图与渲染目标)。按区段序号复用,尺寸不变时不重建。
    /// </summary>
    private sealed class BackdropTextures : IDisposable
    {
        /// <summary>后台缓冲拷贝的源纹理(采集真实像素)。</summary>
        internal IComObject<ID3D11Texture2D>? Source;
        /// <summary>源纹理的着色器资源视图。</summary>
        internal IComObject<ID3D11ShaderResourceView>? SourceView;
        /// <summary>两张降采样乒乓图。</summary>
        internal readonly IComObject<ID3D11Texture2D>?[] Scratch = new IComObject<ID3D11Texture2D>?[2];
        /// <summary>降采样乒乓图的着色器资源视图。</summary>
        internal readonly IComObject<ID3D11ShaderResourceView>?[] ScratchView = new IComObject<ID3D11ShaderResourceView>?[2];
        /// <summary>降采样乒乓图的渲染目标视图。</summary>
        internal readonly IComObject<ID3D11RenderTargetView>?[] ScratchTarget = new IComObject<ID3D11RenderTargetView>?[2];
        /// <summary>源纹理当前尺寸(真实像素区)。</summary>
        internal (uint Width, uint Height) SourceSize;
        /// <summary>源纹理覆盖的逻辑源区尺寸(栏边界钳制下与真实像素区等尺寸)。</summary>
        internal (uint Width, uint Height) LogicalSize;
        /// <summary>降采样乒乓图尺寸。</summary>
        internal (uint Width, uint Height) ScratchSize;
        /// <summary>本段纹理的显存占用(字节,不含共享噪点纹理)。</summary>
        internal long Bytes;

        /// <summary>现有纹理是否就是给定尺寸。</summary>
        /// <param name="sourceWidth">真实像素区宽。</param>
        /// <param name="sourceHeight">真实像素区高。</param>
        /// <param name="logicalWidth">逻辑源区宽。</param>
        /// <param name="logicalHeight">逻辑源区高。</param>
        /// <returns>尺寸一致时为 true。</returns>
        internal bool Matches(uint sourceWidth, uint sourceHeight, uint logicalWidth, uint logicalHeight)
            => Source != null && SourceSize == (sourceWidth, sourceHeight) && LogicalSize == (logicalWidth, logicalHeight);

        /// <summary>释放本段的纹理与视图。</summary>
        public void Dispose()
        {
            for (var index = 0; index < Scratch.Length; index++)
            {
                ScratchTarget[index]?.Dispose();
                ScratchTarget[index] = null;
                ScratchView[index]?.Dispose();
                ScratchView[index] = null;
                Scratch[index]?.Dispose();
                Scratch[index] = null;
            }

            SourceView?.Dispose();
            SourceView = null;
            Source?.Dispose();
            Source = null;
            SourceSize = default;
            LogicalSize = default;
            ScratchSize = default;
            Bytes = 0;
        }
    }

    /// <summary>
    /// 一次在途的大图暂存上传:系统内存可写纹理 + 建纹理/映射的 UI 线程耗时。
    /// 后台线程按 <see cref="Copying"/> 标记是否仍在写映射内存(期间不得释放)。
    /// </summary>
    private sealed class StagedUpload
    {
        private int _released;
        internal StagedUpload(WeakReference<DecodedImage> key, DecodedImage source,
            IComObject<ID3D11Texture2D> texture, DXGI_FORMAT format, int bytesPerPixel,
            WindowsGpuColorTransform colorTransform, long started, double stagingMs, double mapMs, long bytes)
        {
            Key = key;
            Source = source;
            Texture = texture;
            Format = format;
            BytesPerPixel = bytesPerPixel;
            ColorTransform = colorTransform;
            Started = started;
            StagingMs = stagingMs;
            MapMs = mapMs;
            Bytes = bytes;
        }

        internal WeakReference<DecodedImage> Key { get; }
        internal DecodedImage Source { get; }
        internal IComObject<ID3D11Texture2D> Texture { get; }
        internal DXGI_FORMAT Format { get; }
        internal int BytesPerPixel { get; }
        internal WindowsGpuColorTransform ColorTransform { get; }
        internal long Started { get; }
        internal double StagingMs { get; }
        internal double MapMs { get; }
        internal long Bytes { get; }
        internal bool Copied;
        internal int Copying;
        internal void ReleaseTexture()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Texture.Dispose();
        }
    }

    /// <summary>
    /// 一帧已上传的 GPU 纹理(纹理 + 着色器视图,已生成 mip 链),按 <see cref="DecodedImage"/> 实例身份缓存。
    /// 只持实例的弱引用:缓存的是独立的 GPU 副本,不延长像素租约,也不阻止源图回收。
    /// 条目记录纹理格式、每像素字节数与线性化契约,退成空纹理复用时一并改写契约。
    /// </summary>
    private sealed class TextureEntry : IDisposable
    {
        /// <summary>构造条目。</summary>
        /// <param name="key">源图实例的弱引用(引用相等即命中)</param>
        /// <param name="texture">已上传的主图纹理</param>
        /// <param name="view">纹理的着色器资源视图</param>
        /// <param name="width">纹理宽(像素)</param>
        /// <param name="height">纹理高(像素)</param>
        /// <param name="format">纹理格式</param>
        /// <param name="bytesPerPixel">每像素字节数</param>
        /// <param name="colorTransform">源像素线性化契约</param>
        internal TextureEntry(
            WeakReference<DecodedImage> key,
            IComObject<ID3D11Texture2D> texture,
            IComObject<ID3D11ShaderResourceView> view,
            int width,
            int height,
            DXGI_FORMAT format,
            int bytesPerPixel,
            WindowsGpuColorTransform colorTransform)
        {
            Key = key;
            Texture = texture;
            View = view;
            Width = width;
            Height = height;
            Format = format;
            BytesPerPixel = bytesPerPixel;
            ColorTransform = colorTransform;
            MipCount = 1 + (int)Math.Floor(Math.Log2(Math.Max(1, Math.Max(width, height))));
            // 完整 mip 链约多出 1/3。
            Bytes = (long)width * height * bytesPerPixel * 4 / 3;
        }

        /// <summary>纹理宽(像素)。</summary>
        internal int Width { get; }

        /// <summary>纹理高(像素)。</summary>
        internal int Height { get; }

        /// <summary>纹理格式(RGBA16F / RGBA8 UNORM / RGBA8 UNORM_SRGB)。</summary>
        internal DXGI_FORMAT Format { get; }

        /// <summary>每像素字节数。</summary>
        internal int BytesPerPixel { get; }

        /// <summary>源像素线性化契约(矩阵、TRC 与着色器模式)。</summary>
        internal WindowsGpuColorTransform ColorTransform { get; private set; }

        /// <summary>完整 mip 链层数(含 mip0)。</summary>
        internal int MipCount { get; }

        /// <summary>源图实例的弱引用;null 表示这张纹理已退成等待复用的空纹理。</summary>
        internal WeakReference<DecodedImage>? Key { get; private set; }

        /// <summary>主图纹理。</summary>
        internal IComObject<ID3D11Texture2D> Texture { get; }

        /// <summary>纹理的着色器资源视图。</summary>
        internal IComObject<ID3D11ShaderResourceView> View { get; }

        /// <summary>含 mip 链的显存占用估算(字节)。</summary>
        internal long Bytes { get; }

        /// <summary>源图实例是否仍存活(已回收的条目不会再命中)。</summary>
        internal bool IsAlive => Key is not null && Key.TryGetTarget(out _);

        /// <summary>是否就是给定实例上传的那一帧。</summary>
        /// <param name="image">待比较的已解码图像</param>
        /// <returns>引用相等时为 true</returns>
        internal bool Matches(DecodedImage image)
            => Key is not null && Key.TryGetTarget(out var target) && ReferenceEquals(target, image);

        /// <summary>把条目改挂到另一帧(复用空纹理时)或退成空纹理(<paramref name="key"/> 为 null)。</summary>
        /// <param name="key">新的源图弱引用;null 表示退成空纹理</param>
        /// <param name="colorTransform">复用空纹理时的线性化契约;null 表示保持原值</param>
        internal void Rebind(WeakReference<DecodedImage>? key, WindowsGpuColorTransform? colorTransform = null)
        {
            Key = key;
            if (colorTransform is { } transform) ColorTransform = transform;
        }

        /// <summary>释放 GPU 资源。</summary>
        public void Dispose()
        {
            View.Dispose();
            Texture.Dispose();
        }
    }

    /// <summary>
    /// 主图纹理的内存客户端:把当前帧与最近缓存帧的显存占用报给内存管家,
    /// 压力到 Warning 及以上时丢掉非当前帧的缓存纹理(清场在 UI 线程完成)。
    /// </summary>
    private sealed class GpuTextureMemoryClient : IMemoryClient
    {
        private readonly WindowsPhotoView _view;

        /// <summary>构造客户端。</summary>
        /// <param name="view">所属主图表面</param>
        internal GpuTextureMemoryClient(WindowsPhotoView view) => _view = view;

        /// <summary>压力快照里的客户端名。</summary>
        public string Name => "GpuTextures";

        /// <summary>当前帧与最近缓存帧的纹理字节合计(UI 线程写入,这里只读原子快照)。</summary>
        public long FootprintBytes => Interlocked.Read(ref _view._gpuBytes) + Interlocked.Read(ref _view._outputColorBytes);

        /// <summary>按压力级别修剪:Warning 起才标记,由 UI 线程丢掉全部非当前纹理(本方法在探测线程上,不得阻塞)。</summary>
        /// <param name="level">当前压力级别</param>
        public void Trim(PressureLevel level)
        {
            if (level < PressureLevel.Warning) return;
            _view.RequestTrim();
        }
    }
}
