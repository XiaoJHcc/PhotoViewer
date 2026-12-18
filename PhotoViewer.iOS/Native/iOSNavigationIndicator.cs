using CoreAnimation;
using CoreGraphics;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 放大指示器（导航图，IMAGE-06）：
/// 外层由 iOS 26 原生 <see cref="UIVisualEffectView"/>（<see cref="UIGlassEffectStyle.Regular"/>）提供 <c>0.5pt</c> 液态玻璃边缘高光与柔和外投影；
/// 内部缩略图按双级原生容器同心圆角（<see cref="UICornerRadius.CreateContainerConcentric()"/>）无边框裁切，
/// 宽形态与手机紧凑形态的尺寸、圆角、线宽与字号取共享 <see cref="NavigationIndicatorGeometry"/>；
/// 当前放大区域以带圆角的白色边框呈现，通过 <see cref="UICornerRadius.CreateContainerConcentric(nfloat)"/>
/// 自动贴合缩略图外圆角而不被裁切，并配轻微暗影确保在亮色画面上清晰可辨；
/// 缩放百分比使用等宽数字直接叠在缩略图内部底部居中，配底部极轻渐暗保护与柔和文字投影，不拦截触摸。
/// </summary>
internal sealed class iOSNavigationIndicator : UIView
{
    private const double GlassRimInset = DesignTokens.ShellGlassBorderWidth / 2;
    private readonly UIVisualEffectView _glassHost = new(UIGlassEffect.Create(UIGlassEffectStyle.Regular));
    private readonly UIView _surface = new();
    private readonly UIImageView _imageView = new();
    private readonly CAGradientLayer _bottomScrim = new();
    private readonly UIView _viewportFrame = new();
    private readonly UILabel _zoomLabel = new();
    private readonly UIFont _wideFont = UIFont.MonospacedDigitSystemFontOfSize((nfloat)DesignTokens.NavPercentFontSize, UIFontWeight.Semibold)!;
    private readonly UIFont _compactFont = UIFont.MonospacedDigitSystemFontOfSize((nfloat)DesignTokens.NavCompactPercentFontSize, UIFontWeight.Semibold)!;
    private CGSize _lastSurfaceSize;
    private bool? _appliedCompact;

    /// <summary>建立无边框圆角缩略图宿主、原生液态玻璃微高光外缘、底部极轻渐暗层、同心圆角白框与等宽倍率标签。</summary>
    internal iOSNavigationIndicator() : base(CGRect.Empty)
    {
        BackgroundColor = UIColor.Clear;
        ClipsToBounds = false;
        Hidden = true;

        float shadowAlpha = ((DesignTokens.ColorNavShadow >> 24) & 0xFF) / 255f;
        Layer.ShadowColor = UIColor.Black.CGColor;
        Layer.ShadowOpacity = shadowAlpha;

        _glassHost.UserInteractionEnabled = false;
        _glassHost.ContentView.UserInteractionEnabled = false;

        _surface.BackgroundColor = UIColor.Clear;
        _surface.ClipsToBounds = true;
        _surface.UserInteractionEnabled = false;

        _imageView.ContentMode = UIViewContentMode.ScaleToFill;
        _imageView.UserInteractionEnabled = false;

        _bottomScrim.Colors =
        [
            UIColor.Clear.CGColor,
            iOSColors.FromToken(DesignTokens.ColorNavScrim).CGColor,
        ];
        _bottomScrim.StartPoint = new CGPoint(0.5, 0);
        _bottomScrim.EndPoint = new CGPoint(0.5, 1);

        _viewportFrame.BackgroundColor = UIColor.Clear;
        _viewportFrame.ClipsToBounds = false;
        _viewportFrame.UserInteractionEnabled = false;
        _viewportFrame.Layer.BorderColor = iOSColors.FromToken(DesignTokens.ColorNavFrame).CGColor;
        _viewportFrame.Layer.ShadowColor = UIColor.Black.CGColor;
        _viewportFrame.Layer.ShadowOpacity = shadowAlpha;
        _viewportFrame.Layer.ShadowRadius = 2.0f;
        _viewportFrame.Layer.ShadowOffset = CGSize.Empty;

        _zoomLabel.TextColor = iOSColors.FromToken(DesignTokens.ColorNavFrame);
        _zoomLabel.TextAlignment = UITextAlignment.Center;
        _zoomLabel.BackgroundColor = UIColor.Clear;
        _zoomLabel.UserInteractionEnabled = false;
        _zoomLabel.Layer.ShadowColor = UIColor.Black.CGColor;
        _zoomLabel.Layer.ShadowOpacity = 0.65f;
        _zoomLabel.Layer.ShadowRadius = 2.5f;
        _zoomLabel.Layer.ShadowOffset = new CGSize(0, 1);

        ApplyStyle(compact: false);

        _surface.AddSubview(_imageView);
        _surface.Layer.AddSublayer(_bottomScrim);
        _surface.AddSubview(_viewportFrame);
        _surface.AddSubview(_zoomLabel);
        _glassHost.ContentView.AddSubview(_surface);
        AddSubview(_glassHost);
    }

    /// <summary>按主屏形态返回导航图长边（逻辑点）。</summary>
    /// <param name="compact">是否使用紧凑（手机）形态。</param>
    internal static double LongEdgeFor(bool compact) => NavigationIndicatorGeometry.LongEdgeFor(compact);

    /// <summary>外层原生液态玻璃边缘宿主（供无隐式动画验收核对）。</summary>
    internal UIVisualEffectView GlassHostView => _glassHost;

    /// <summary>内部圆角裁切容器（供无隐式动画验收核对）。</summary>
    internal UIView SurfaceView => _surface;

    /// <summary>缩略图视图（尺寸等于宿主，无内边距）。</summary>
    internal UIImageView ImageView => _imageView;

    /// <summary>白色圆角放大区域边框视图。</summary>
    internal UIView ViewportFrameView => _viewportFrame;

    /// <summary>底部渐暗保护图层（供无隐式动画验收核对）。</summary>
    internal CALayer BottomScrimLayer => _bottomScrim;

    /// <summary>叠加在缩略图内部底部的缩放百分比标签。</summary>
    internal UILabel ZoomLabel => _zoomLabel;

    /// <summary>按共享几何计算白框视觉渲染矩形（缩略图坐标系，无内边距）。</summary>
    internal static CGRect ComputeVisualViewportRect(CGRect viewport, CGSize navSize, bool compact = false)
    {
        var rect = NavigationIndicatorGeometry.ComputeVisualViewportRect(
            (double)viewport.X, (double)viewport.Y, (double)viewport.Width, (double)viewport.Height,
            (double)navSize.Width, (double)navSize.Height,
            NavigationIndicatorGeometry.StyleFor(compact).FrameMinExtent);
        return new CGRect(rect.X, rect.Y, rect.Width, rect.Height);
    }

    /// <summary>
    /// 同步写入指示器在主图适应区右下角的位置、缩略图尺寸、圆角白框与倍率文本。
    /// 调用方须在 <c>CATransaction.DisableActions = true</c> 与 <see cref="UIView.PerformWithoutAnimation"/> 中调用。
    /// </summary>
    internal void ApplyLayout(CGRect fitArea, CGSize navSize, CGRect viewport, string percentText, bool compact)
    {
        bool styleChanged = _appliedCompact != compact;
        if (styleChanged) ApplyStyle(compact);

        var style = NavigationIndicatorGeometry.StyleFor(compact);
        double width = (double)navSize.Width;
        double height = (double)navSize.Height;
        double margin = DesignTokens.NavMargin;

        var hostFrame = new CGRect(
            (double)fitArea.X + Math.Max(0, (double)fitArea.Width - width - margin),
            (double)fitArea.Y + Math.Max(0, (double)fitArea.Height - height - margin),
            width,
            height);
        if (Frame != hostFrame) Frame = hostFrame;

        var currentSize = new CGSize(width, height);
        if (styleChanged || _lastSurfaceSize != currentSize)
        {
            _lastSurfaceSize = currentSize;
            var localBounds = new CGRect(0, 0, width, height);
            var glassBounds = new CGRect(-GlassRimInset, -GlassRimInset, width + GlassRimInset * 2, height + GlassRimInset * 2);
            _glassHost.Frame = glassBounds;
            _surface.Frame = new CGRect(GlassRimInset, GlassRimInset, width, height);
            _imageView.Frame = localBounds;

            double scrimHeight = Math.Min(style.ScrimHeight, height);
            _bottomScrim.Frame = new CGRect(0, height - scrimHeight, width, scrimHeight);

            double labelX = Math.Min(style.PercentHorizontalInset, width / 4);
            double labelWidth = Math.Max(0, width - labelX * 2);
            double labelY = Math.Max(0, height - style.LabelHeight - style.PercentBottomInset);
            _zoomLabel.Frame = new CGRect(labelX, labelY, labelWidth, style.LabelHeight);

            Layer.ShadowPath = UIBezierPath.FromRoundedRect(glassBounds, (nfloat)(style.CornerRadius + GlassRimInset)).CGPath;
        }

        var visualRect = ComputeVisualViewportRect(viewport, navSize, compact);
        if (_viewportFrame.Frame != visualRect) _viewportFrame.Frame = visualRect;

        if (!string.Equals(_zoomLabel.Text, percentText, StringComparison.Ordinal))
            _zoomLabel.Text = percentText;
    }

    private void ApplyStyle(bool compact)
    {
        _appliedCompact = compact;
        var style = NavigationIndicatorGeometry.StyleFor(compact);

        Layer.ShadowRadius = (nfloat)style.ShadowBlur;
        Layer.ShadowOffset = new CGSize(0, style.ShadowOffsetY);

        _glassHost.CornerConfiguration = UICornerConfiguration.CreateUniformCorners(
            UICornerRadius.CreateFixed((nfloat)(style.CornerRadius + GlassRimInset)));
        _surface.CornerConfiguration = UICornerConfiguration.CreateUniformCorners(
            UICornerRadius.CreateContainerConcentric());
        _viewportFrame.Layer.BorderWidth = (nfloat)style.FrameThickness;
        _viewportFrame.CornerConfiguration = UICornerConfiguration.CreateCorners(
            UICornerRadius.CreateContainerConcentric((nfloat)style.FrameMinCornerRadius));
        _zoomLabel.Font = compact ? _compactFont : _wideFont;
    }
}
