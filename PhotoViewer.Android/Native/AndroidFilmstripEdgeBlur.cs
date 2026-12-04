using System;
using System.Runtime.Versioning;
using Android.Content;
using Android.Graphics;
using Android.Views;
using PhotoViewer.Android.Backdrop;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 胶片栏窗口内边缘渐糊（FILM-07@android）：取场景层的顶部/底部条带，按
/// <c>film.topEdgeBlur.radius</c> 模糊后再以 smoothstep 渐变遮罩压到窗口边缘。
/// </summary>
/// <remarks>
/// <para>
/// 只覆盖胶片栏首/末卡停靠线以外的边缘区域，命中透传：列表、入口合体与上下张按钮的触摸都落到
/// 下层视图。视图由宿主放在屏幕层内、场景层之后、玻璃控件层之前，取样源是场景层的
/// <see cref="LayerBackdropLayout.Backdrop"/>，自身不属于取样子树，因此不构成循环取样。
/// </para>
/// <para>
/// API 31–32 在 <see cref="Canvas.SaveLayer(float, float, float, float, Paint?)"/> 内绘制模糊背景，
/// 再以 9 个采样点的 smoothstep 线性渐变按 <see cref="PorterDuff.Mode.DstIn"/> 遮罩；API 33+ 把
/// 同一渐变写进 AGSL，效果链一次输出。AGSL 内容为预乘 alpha，整通道乘以遮罩 alpha 即等价于
/// <c>DstIn</c>。API 24–30 没有 <c>RenderEffect</c>，视图保持隐藏且不创建离屏节点。
/// </para>
/// <para>
/// 每个渐糊视图独享一份 <see cref="BackdropEffectScope"/> 与效果快照；离屏节点的估算占用经
/// <see cref="FootprintBytes"/> 计入进程外部内存账，视图销毁或移出窗口时释放。
/// </para>
/// </remarks>
internal sealed class AndroidFilmstripEdgeBlur : View
{
    private const string TopShaderKey = "FilmstripEdgeBlur.Top";
    private const string BottomShaderKey = "FilmstripEdgeBlur.Bottom";
    private const int GradientSampleCount = 9;

    private const string ShaderSource = """
        uniform shader content;
        uniform float height;
        uniform float transition;
        uniform float fromBottom;

        half4 main(float2 fragCoord) {
            float h = max(height, 1.0);
            float span = min(h, max(transition, 0.0));
            float y = clamp(fragCoord.y, 0.0, h);
            float alpha;
            if (fromBottom < 0.5) {
                float start = h - span;
                float u = span > 0.0 ? clamp((y - start) / span, 0.0, 1.0) : 0.0;
                alpha = 1.0 - (u * u * (3.0 - 2.0 * u));
            } else {
                float u = span > 0.0 ? clamp(y / span, 0.0, 1.0) : 1.0;
                alpha = u * u * (3.0 - 2.0 * u);
            }
            // AGSL 内容按预乘 alpha 表示：整通道乘以遮罩 alpha 与 DstIn 遮罩结果一致。
            return content.eval(fragCoord) * half(alpha);
        }
        """;

    private readonly LayerBackdrop _source;
    private readonly bool _fromBottom;
    private readonly int[] _location = new int[2];
    private BackdropEffectScope? _scope;
    private Paint? _maskPaint;
    private PorterDuffXfermode? _maskXfermode;
    private LinearGradient? _maskShader;
    private BackdropEffect _effect = BackdropEffect.None;
    private (float Density, int Width, int Height) _effectKey = (-1f, 0, 0);
    private long _footprintBytes;
    private bool _disposed;

    /// <summary>建一个胶片栏边缘渐糊视图。</summary>
    /// <param name="context">宿主上下文。</param>
    /// <param name="source">场景层录制容器；取样其 <see cref="LayerBackdropLayout.Backdrop"/>。</param>
    /// <param name="fromBottom">true 为底边渐糊（下缘满模糊向上过渡），false 为顶边渐糊。</param>
    public AndroidFilmstripEdgeBlur(Context context, LayerBackdropLayout source, bool fromBottom) : base(context)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source.Backdrop;
        _fromBottom = fromBottom;
        Clickable = false;
        Focusable = false;
        ImportantForAccessibility = ImportantForAccessibility.No;
        SetWillNotDraw(false);
        Visibility = ViewStates.Gone;

        // API 24–30 无 RenderEffect：保持隐藏，也不创建离屏效果节点。
        if (BackdropCapabilities.Tier < BackdropTier.Blur) return;

        _scope = new BackdropEffectScope();
        _maskPaint = new Paint { AntiAlias = false };
        _maskXfermode = new PorterDuffXfermode(PorterDuff.Mode.DstIn!);
        _maskPaint.SetXfermode(_maskXfermode);
    }

    /// <summary>渐糊方向是否为底边（验收读取）。</summary>
    internal bool FromBottom => _fromBottom;

    /// <summary>本视图是否具备真实模糊材质（API 31+；验收读取）。</summary>
    internal bool UsesBlurMaterial => _scope is not null;

    /// <summary>本视图离屏效果层的估算占用；未绘制或低版本为 0。</summary>
    internal long FootprintBytes => _footprintBytes;

    /// <summary>最近一次构建的效果快照（验收读取）。</summary>
    internal BackdropEffect EffectForChecks => _effect;

    /// <summary>绘制边缘渐糊：先裁到自身边界，再按分级走 AGSL 或渐变遮罩。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas? canvas)
    {
        if (canvas is null || _disposed || _scope is null) return;
        if (Width <= 0 || Height <= 0 || !_source.HasContent || !canvas.IsHardwareAccelerated) return;

        var effect = EffectFor();
        if (effect.IsEmpty) return;

        // 取样画的是整层，必须先裁到本视图边界；漏了会画到别处。
        int save = canvas.Save();
        try
        {
            canvas.ClipRect(0, 0, Width, Height);
            if (OperatingSystem.IsAndroidVersionAtLeast(33)) DrawShaderMask(canvas, effect);
            else if (OperatingSystem.IsAndroidVersionAtLeast(31)) DrawGradientMask(canvas, effect);
        }
        finally
        {
            canvas.RestoreToCount(save);
        }

        UpdateFootprint(effect);
    }

    /// <summary>按当前尺寸取效果链快照；尺寸或密度变化时重建。</summary>
    private BackdropEffect EffectFor()
    {
        float density = Resources?.DisplayMetrics?.Density ?? 1f;
        var key = (Density: density, Width, Height);
        if (key == _effectKey && !_effect.IsEmpty) return _effect;

        DiscardMaskShader();
        _effectKey = key;
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) _effect = BuildShaderEffect(density);
        else if (OperatingSystem.IsAndroidVersionAtLeast(31)) _effect = BuildBlurEffect(density);
        else _effect = BackdropEffect.None;
        return _effect;
    }

    /// <summary>API 33+：模糊 + AGSL smoothstep 渐变，直接输出带遮罩的预乘颜色。</summary>
    [SupportedOSPlatform("android33.0")]
    private BackdropEffect BuildShaderEffect(float density)
    {
        float radiusPx = AndroidUiTheme.Dp(Context!, DesignTokens.FilmTopEdgeBlurRadius);
        float transitionPx = AndroidUiTheme.Dp(Context!, DesignTokens.FilmTopEdgeBlurTransitionHeight);
        _scope!.Apply(scope =>
        {
            scope.Blur(radiusPx, BackdropTileMode.Clamp);
            scope.RuntimeShaderEffect(
                _fromBottom ? BottomShaderKey : TopShaderKey,
                ShaderSource,
                "content",
                shader =>
                {
                    shader.SetFloatUniform("height", Height);
                    shader.SetFloatUniform("transition", transitionPx);
                    shader.SetFloatUniform("fromBottom", _fromBottom ? 1f : 0f);
                });
        }, density, Width, Height);
        // 矩形边缘以自身边界 Clamp，离屏节点不向外扩而稀释边缘。
        return _scope.Build(paddingOverridePx: 0f);
    }

    /// <summary>API 31–32：只做模糊，渐变遮罩在画布上以 DstIn 叠加。</summary>
    [SupportedOSPlatform("android31.0")]
    private BackdropEffect BuildBlurEffect(float density)
    {
        float radiusPx = AndroidUiTheme.Dp(Context!, DesignTokens.FilmTopEdgeBlurRadius);
        _scope!.Apply(scope => scope.Blur(radiusPx, BackdropTileMode.Clamp), density, Width, Height);
        return _scope.Build(paddingOverridePx: 0f);
    }

    /// <summary>API 33+：AGSL 已含渐变，按普通取样直接绘制。</summary>
    [SupportedOSPlatform("android33.0")]
    private void DrawShaderMask(Canvas canvas, in BackdropEffect effect)
    {
        BackdropDrawer.Draw(canvas, _source, effect, BackdropDrawContext.ForView(this, _location));
    }

    /// <summary>API 31–32：在离屏图层内画模糊背景，再以渐变 DstIn 遮罩并合成回画布。</summary>
    [SupportedOSPlatform("android31.0")]
    private void DrawGradientMask(Canvas canvas, in BackdropEffect effect)
    {
        int layer = canvas.SaveLayer(0f, 0f, Width, Height, null);
        try
        {
            BackdropDrawer.Draw(canvas, _source, effect, BackdropDrawContext.ForView(this, _location));
            var shader = MaskShader();
            if (shader is null) return;

            _maskPaint!.SetShader(shader);
            canvas.DrawRect(0f, 0f, Width, Height, _maskPaint);
        }
        finally
        {
            canvas.RestoreToCount(layer);
        }
    }

    /// <summary>9 个采样点的 smoothstep 线性渐变；顶边由满模糊过渡到 0，底边由 0 过渡到满模糊。</summary>
    private LinearGradient? MaskShader()
    {
        if (_maskShader is not null) return _maskShader;

        float height = Height;
        float transition = MathF.Min(height, AndroidUiTheme.Dp(Context!, DesignTokens.FilmTopEdgeBlurTransitionHeight));
        if (transition <= 0f) return null;

        float start = _fromBottom ? 0f : height - transition;
        float end = _fromBottom ? transition : height;
        if (end <= start) return null;

        var colors = new int[GradientSampleCount];
        for (int index = 0; index < GradientSampleCount; index++)
        {
            float u = index / (float)(GradientSampleCount - 1);
            float eased = u * u * (3f - (2f * u));
            float alpha = _fromBottom ? eased : 1f - eased;
            int value = (int)MathF.Round(Math.Clamp(alpha, 0f, 1f) * 255f);
            colors[index] = (value << 24) | 0x00FFFFFF;
        }

        _maskShader = new LinearGradient(0f, start, 0f, end, colors, null, Shader.TileMode.Clamp!);
        return _maskShader;
    }

    /// <summary>把本次绘制的离屏节点估算占用记入外部内存账。</summary>
    private void UpdateFootprint(in BackdropEffect effect)
    {
        long bytes = 0;
        if (!effect.IsEmpty && Width > 0 && Height > 0)
        {
            long width = (long)Math.Ceiling(Width + (2.0 * effect.PaddingPx));
            long height = (long)Math.Ceiling(Height + (2.0 * effect.PaddingPx));
            if (width > 0 && height > 0) bytes = width * height * 4;
        }

        _footprintBytes = bytes;
    }

    /// <summary>丢弃离屏效果层与尺寸缓存；下次绘制按新尺寸重建。</summary>
    private void DiscardLayer()
    {
        _scope?.DiscardLayer();
        _effect = BackdropEffect.None;
        _effectKey = (-1f, 0, 0);
        _footprintBytes = 0;
        DiscardMaskShader();
    }

    private void DiscardMaskShader()
    {
        _maskPaint?.SetShader(null);
        _maskShader?.Dispose();
        _maskShader = null;
    }

    /// <summary>隐藏时立即释放离屏节点与外部内存账，重新显示后按新尺寸重建。</summary>
    /// <param name="changedView">可见性变化的视图。</param>
    /// <param name="visibility">新的可见性。</param>
    protected override void OnVisibilityChanged(View changedView, ViewStates visibility)
    {
        base.OnVisibilityChanged(changedView, visibility);
        if (visibility != ViewStates.Visible) DiscardLayer();
    }

    /// <summary>移出窗口时释放离屏节点，避免隐藏窗口继续占用 GPU 缓冲。</summary>
    protected override void OnDetachedFromWindow()
    {
        base.OnDetachedFromWindow();
        DiscardLayer();
    }

    /// <summary>释放效果 scope、遮罩画笔与着色器。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            DiscardLayer();
            _scope?.Dispose();
            _scope = null;
            _maskPaint?.SetXfermode(null);
            _maskPaint?.Dispose();
            _maskPaint = null;
            _maskXfermode?.Dispose();
            _maskXfermode = null;
        }

        base.Dispose(disposing);
    }
}
