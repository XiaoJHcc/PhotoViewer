using Android.Graphics;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 接入层材质色调辅助（SHELL-12@android / TOOLBAR-10@android）：把无中间钳制饱和度与中性灰叠加合并为
/// 单个 Rec.709 色彩矩阵，并提供 API 33+ 交互玻璃三参数亮度自适应方程的 AGSL 着色器源码。
/// </summary>
internal static class AndroidMaterialTone
{
    /// <summary>交互玻璃三参数统一方程：暗底抬升、鲜活度与高光阻尼在单个 AGSL pass 内完成。</summary>
    internal const string GlassToneShaderSource = """
        uniform shader content;
        uniform float lift;
        uniform float saturation;
        uniform float highlightDamping;

        half4 main(float2 xy) {
            half4 src = content.eval(xy);
            float3 p = src.rgb;
            float l = dot(p, float3(0.2126, 0.7152, 0.0722));
            float3 sat = float3(l) + saturation * (p - float3(l));
            float3 outRgb = clamp(float3(lift) + sat - highlightDamping * l * p, 0.0, 1.0);
            return half4(outRgb, src.a);
        }
        """;

    /// <summary>
    /// 创建单 pass 无中间钳制的色调滤镜：按 Rec.709 亮度权重提饱和后，再按 <paramref name="opacity"/>
    /// 与 <paramref name="overlayArgb"/> 的 RGB 做中性灰叠加，第五列偏移以 0..255 为单位。
    /// </summary>
    /// <param name="saturation">饱和度倍数。</param>
    /// <param name="overlayArgb">叠加色（0xAARRGGBB，仅取 RGB）。</param>
    /// <param name="opacity">叠加色不透明度（0–1）。</param>
    internal static ColorMatrixColorFilter CreateUnclampedToneColorFilter(float saturation, uint overlayArgb, float opacity)
    {
        const float rw = 0.2126f;
        const float gw = 0.7152f;
        const float bw = 0.0722f;

        float invAlpha = 1f - opacity;
        float kDiag = invAlpha * saturation;
        float kLum = invAlpha * (1f - saturation);
        float biasR = opacity * ((overlayArgb >> 16) & 0xFFu);
        float biasG = opacity * ((overlayArgb >> 8) & 0xFFu);
        float biasB = opacity * (overlayArgb & 0xFFu);

        var matrix = new ColorMatrix(
        [
            kDiag + kLum * rw, kLum * gw, kLum * bw, 0f, biasR,
            kLum * rw, kDiag + kLum * gw, kLum * bw, 0f, biasG,
            kLum * rw, kLum * gw, kDiag + kLum * bw, 0f, biasB,
            0f, 0f, 0f, 1f, 0f,
        ]);
        return new ColorMatrixColorFilter(matrix);
    }
}
