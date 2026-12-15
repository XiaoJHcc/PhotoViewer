/**
 * IMAGE-06 导航图几何（纯逻辑）：宽/紧凑形态样式、可见框最小视觉边长与四角同心圆角。
 * 与 PhotoViewer.Shared/NavigationIndicatorGeometry.cs 同一口径，单位逻辑点。
 */

export function navigationStyle(t, compact = false) {
    const prefix = compact ? "nav.compact." : "nav.";
    return {
        longEdge: t(`${prefix}longEdge`),
        cornerRadius: t(`${prefix}cornerRadius`),
        frameThickness: t(`${prefix}frame.thickness`),
        frameMinCornerRadius: t(`${prefix}frame.minCornerRadius`),
        frameMinExtent: t(`${prefix}frame.minExtent`),
        scrimHeight: t(`${prefix}scrim.height`),
        labelHeight: t(`${prefix}label.height`),
        percentFontSize: t(`${prefix}percent.fontSize`),
        percentBottomInset: t(`${prefix}percent.bottomInset`),
        percentHorizontalInset: t(`${prefix}percent.horizontalInset`),
        shadowBlur: t(`${prefix}shadow.blur`),
        shadowOffsetY: t(`${prefix}shadow.offsetY`),
    };
}

export function computeVisualViewportRect(x, y, width, height, navWidth, navHeight, minExtent) {
    const clampedNavW = Math.max(0, navWidth);
    const clampedNavH = Math.max(0, navHeight);
    if (clampedNavW <= 0 || clampedNavH <= 0) return { x: 0, y: 0, w: 0, h: 0 };

    // IMAGE-06：某轴不足最小视觉边长时以真实视口中心扩展，再钳制回缩略图。
    const minW = Math.min(Math.max(0, minExtent), clampedNavW);
    const minH = Math.min(Math.max(0, minExtent), clampedNavH);
    const visualW = Math.min(Math.max(width, minW), clampedNavW);
    const visualH = Math.min(Math.max(height, minH), clampedNavH);

    const centerX = x + width / 2;
    const centerY = y + height / 2;
    const visualX = Math.min(Math.max(centerX - visualW / 2, 0), Math.max(0, clampedNavW - visualW));
    const visualY = Math.min(Math.max(centerY - visualH / 2, 0), Math.max(0, clampedNavH - visualH));
    return { x: visualX, y: visualY, w: visualW, h: visualH };
}

export function computeConcentricCornerRadii(frame, navWidth, navHeight, outerCornerRadius, minCornerRadius) {
    // IMAGE-06：每角取距外容器两条边的最大距离，内圆角与外圆角严格同心且不被裁切。
    const maxRadius = Math.max(0, Math.min(frame.w, frame.h) / 2);
    const left = Math.max(0, frame.x);
    const top = Math.max(0, frame.y);
    const right = Math.max(0, navWidth - (frame.x + frame.w));
    const bottom = Math.max(0, navHeight - (frame.y + frame.h));
    const resolve = (dx, dy) => {
        const concentric = outerCornerRadius - Math.max(dx, dy);
        return Math.min(Math.max(Math.max(concentric, minCornerRadius), 0), maxRadius);
    };
    return {
        topLeft: resolve(left, top),
        topRight: resolve(right, top),
        bottomRight: resolve(right, bottom),
        bottomLeft: resolve(left, bottom),
    };
}
