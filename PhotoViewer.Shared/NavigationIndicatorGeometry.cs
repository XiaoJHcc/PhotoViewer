using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>缩放指示器（导航图，IMAGE-06）按宽/紧凑形态解析出的样式参数（逻辑点）。</summary>
/// <param name="LongEdge">缩略图长边。</param>
/// <param name="CornerRadius">缩略图连续圆角半径。</param>
/// <param name="FrameThickness">白色可见框描边线宽。</param>
/// <param name="FrameMinCornerRadius">可见框位于缩略图内部时的最小圆角半径。</param>
/// <param name="FrameMinExtent">高倍率下可见框最小视觉边长。</param>
/// <param name="ScrimHeight">缩略图底部渐暗保护层高度。</param>
/// <param name="LabelHeight">百分比文本行高。</param>
/// <param name="PercentFontSize">百分比等宽半粗字号。</param>
/// <param name="PercentBottomInset">百分比文本距缩略图底部的内边距。</param>
/// <param name="PercentHorizontalInset">百分比文本左右最小内边距。</param>
/// <param name="ShadowBlur">外投影模糊半径。</param>
/// <param name="ShadowOffsetY">外投影纵向偏移。</param>
public readonly record struct NavigationIndicatorStyle(
    double LongEdge,
    double CornerRadius,
    double FrameThickness,
    double FrameMinCornerRadius,
    double FrameMinExtent,
    double ScrimHeight,
    double LabelHeight,
    double PercentFontSize,
    double PercentBottomInset,
    double PercentHorizontalInset,
    double ShadowBlur,
    double ShadowOffsetY);

/// <summary>矩形四角独立圆角半径（逻辑点，顺时针：左上、右上、右下、左下）。</summary>
public readonly record struct CornerRadii(
    double TopLeft,
    double TopRight,
    double BottomRight,
    double BottomLeft);

/// <summary>
/// 缩放指示器（导航图，IMAGE-06）跨平台共享几何：宽/紧凑形态规格、高倍率最小视觉框与四角容器同心圆角。
/// </summary>
public static class NavigationIndicatorGeometry
{
    /// <summary>宽形态（桌面与平板宽屏）导航图样式。</summary>
    public static readonly NavigationIndicatorStyle Wide = new(
        LongEdge: DesignTokens.NavLongEdge,
        CornerRadius: DesignTokens.NavCornerRadius,
        FrameThickness: DesignTokens.NavFrameThickness,
        FrameMinCornerRadius: DesignTokens.NavFrameMinCornerRadius,
        FrameMinExtent: DesignTokens.NavFrameMinExtent,
        ScrimHeight: DesignTokens.NavScrimHeight,
        LabelHeight: DesignTokens.NavLabelHeight,
        PercentFontSize: DesignTokens.NavPercentFontSize,
        PercentBottomInset: DesignTokens.NavPercentBottomInset,
        PercentHorizontalInset: DesignTokens.NavPercentHorizontalInset,
        ShadowBlur: DesignTokens.NavShadowBlur,
        ShadowOffsetY: DesignTokens.NavShadowOffsetY);

    /// <summary>手机形态（<c>ScreenForm != Wide</c>）紧凑版导航图样式。</summary>
    public static readonly NavigationIndicatorStyle Compact = new(
        LongEdge: DesignTokens.NavCompactLongEdge,
        CornerRadius: DesignTokens.NavCompactCornerRadius,
        FrameThickness: DesignTokens.NavCompactFrameThickness,
        FrameMinCornerRadius: DesignTokens.NavCompactFrameMinCornerRadius,
        FrameMinExtent: DesignTokens.NavCompactFrameMinExtent,
        ScrimHeight: DesignTokens.NavCompactScrimHeight,
        LabelHeight: DesignTokens.NavCompactLabelHeight,
        PercentFontSize: DesignTokens.NavCompactPercentFontSize,
        PercentBottomInset: DesignTokens.NavCompactPercentBottomInset,
        PercentHorizontalInset: DesignTokens.NavCompactPercentHorizontalInset,
        ShadowBlur: DesignTokens.NavCompactShadowBlur,
        ShadowOffsetY: DesignTokens.NavCompactShadowOffsetY);

    /// <summary>按主屏形态返回对应样式。</summary>
    /// <param name="compact">是否处于手机紧凑形态（<c>ScreenForm != ScreenForm.Wide</c>）。</param>
    public static NavigationIndicatorStyle StyleFor(bool compact) => compact ? Compact : Wide;

    /// <summary>按主屏形态返回导航图长边（逻辑点）。</summary>
    /// <param name="compact">是否处于手机紧凑形态。</param>
    public static double LongEdgeFor(bool compact) => compact ? Compact.LongEdge : Wide.LongEdge;

    /// <summary>
    /// 计算可见框在缩略图坐标系内的视觉渲染矩形（无内边距）：
    /// 常规倍率下与真实视口一致；高倍率下某轴不足 <paramref name="minExtent"/> 时，
    /// 以真实视口中心为基准居中扩展至最小视觉边长并钳制于缩略图边界内。
    /// </summary>
    public static LayoutRect ComputeVisualViewportRect(
        double x, double y, double width, double height,
        double navWidth, double navHeight,
        double minExtent)
    {
        double clampedNavW = Math.Max(0, navWidth);
        double clampedNavH = Math.Max(0, navHeight);
        if (clampedNavW <= 0 || clampedNavH <= 0) return default;

        double minW = Math.Min(Math.Max(0, minExtent), clampedNavW);
        double minH = Math.Min(Math.Max(0, minExtent), clampedNavH);
        double visualW = Math.Clamp(width, minW, clampedNavW);
        double visualH = Math.Clamp(height, minH, clampedNavH);

        double centerX = x + width / 2;
        double centerY = y + height / 2;
        double visualX = Math.Clamp(centerX - visualW / 2, 0, Math.Max(0, clampedNavW - visualW));
        double visualY = Math.Clamp(centerY - visualH / 2, 0, Math.Max(0, clampedNavH - visualH));
        return new LayoutRect(visualX, visualY, visualW, visualH);
    }

    /// <summary>按形态最小边长计算可见框视觉渲染矩形。</summary>
    public static LayoutRect ComputeVisualViewportRect(
        (double X, double Y, double Width, double Height) viewport,
        (double Width, double Height) navSize,
        bool compact = false)
        => ComputeVisualViewportRect(
            viewport.X, viewport.Y, viewport.Width, viewport.Height,
            navSize.Width, navSize.Height,
            StyleFor(compact).FrameMinExtent);

    /// <summary>
    /// 计算可见框四角与外层缩略图圆角严格同心且永不被裁切的圆角半径：
    /// 每角取距外容器对应两条边的最大距离 <c>d = max(dx, dy)</c>，半径为
    /// <c>clamp(max(outerCornerRadius - d, minCornerRadius), 0, min(w, h) / 2)</c>。
    /// 由三角不等式保证：只要 <c>d &lt; outerCornerRadius</c>，内圆弧整体严格落在外圆角轮廓内。
    /// </summary>
    public static CornerRadii ComputeConcentricCornerRadii(
        LayoutRect frame,
        double navWidth,
        double navHeight,
        double outerCornerRadius,
        double minCornerRadius)
    {
        double maxRadius = Math.Max(0, Math.Min(frame.Width, frame.Height) / 2);
        double left = Math.Max(0, frame.X);
        double top = Math.Max(0, frame.Y);
        double right = Math.Max(0, navWidth - frame.MaxX);
        double bottom = Math.Max(0, navHeight - frame.MaxY);

        return new CornerRadii(
            TopLeft: ResolveCorner(left, top, outerCornerRadius, minCornerRadius, maxRadius),
            TopRight: ResolveCorner(right, top, outerCornerRadius, minCornerRadius, maxRadius),
            BottomRight: ResolveCorner(right, bottom, outerCornerRadius, minCornerRadius, maxRadius),
            BottomLeft: ResolveCorner(left, bottom, outerCornerRadius, minCornerRadius, maxRadius));
    }

    private static double ResolveCorner(double dx, double dy, double outerRadius, double minRadius, double maxRadius)
    {
        double concentric = outerRadius - Math.Max(dx, dy);
        return Math.Clamp(Math.Max(concentric, minRadius), 0, maxRadius);
    }
}
