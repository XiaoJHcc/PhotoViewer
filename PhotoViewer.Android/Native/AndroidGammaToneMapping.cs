using System;
using System.Runtime.Versioning;
using Android.Graphics;

namespace PhotoViewer.Android.Native;

/// <summary>栏底与手机竖屏 EXIF 的 sRGB gamma 效果（SHELL-12@android）。</summary>
/// <remarks>
/// 按本地效果层的整像素尺寸钳制取样，让后续模糊在边界外继续使用边缘像素。
/// </remarks>
internal static class AndroidGammaToneMapping
{
    private const string ShaderSource = """
        uniform shader content;
        uniform float gamma;
        uniform float2 size;

        half4 main(float2 xy) {
            half4 color = content.eval(clamp(xy, float2(0.5), size - float2(0.5)));
            color.rgb = pow(max(color.rgb, half3(0.0)), half3(gamma));
            return color;
        }
        """;

    [SupportedOSPlatform("android33.0")]
    internal static RenderEffect CreateEffect(float gamma, int widthPx, int heightPx)
    {
        if (gamma <= 0f) throw new ArgumentOutOfRangeException(nameof(gamma));
        if (widthPx <= 0) throw new ArgumentOutOfRangeException(nameof(widthPx));
        if (heightPx <= 0) throw new ArgumentOutOfRangeException(nameof(heightPx));

        var shader = new RuntimeShader(ShaderSource);
        shader.SetFloatUniform("gamma", gamma);
        shader.SetFloatUniform("size", (float)widthPx, (float)heightPx);
        return RenderEffect.CreateRuntimeShaderEffect(shader, "content")!;
    }
}
