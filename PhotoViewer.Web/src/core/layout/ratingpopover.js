/**
 * 星级来源浮窗与纯星级 Selector 弹窗几何（RATING-04/07）。
 * 来源浮窗宽度由六格星排、条目内边距与浮窗内边距决定；条目高度按信息行单行/双行分别推导。
 * 展开方向：卡片默认向下，下方不足且上方可容纳时向上；横排控制栏向上，竖排控制栏向左。
 * Selector 的六格步长按安全区可用主轴收窄，面板沿入口方向落位后整体夹进边界。
 * 坐标与尺寸均为逻辑点；anchor/host/bounds 使用宿主坐标系。
 */

export const RATING_SOURCE_COUNT = 6;
export const RATING_SELECTOR_COUNT = 6;
// RATING-04：信息行是排版布局值（文件名单行高），字号取 popup.ratingSources.nameFontSize。
export const RATING_SOURCE_INFO_HEIGHT = 16;

export function ratingSourcesMetrics(t) {
    const starSize = t("popup.ratingSources.slot");
    const entryPadding = t("popup.ratingSources.entryPadding");
    const padding = t("popup.padding");
    const labelGap = t("popup.ratingSources.labelGap");
    const metaLineGap = t("popup.ratingSources.metaLineGap");
    const entryWidth = starSize * RATING_SOURCE_COUNT + entryPadding * 2;
    const infoHeight = RATING_SOURCE_INFO_HEIGHT;
    // RATING-04：条目四边内边距均取 entryPadding，浮窗内边距另取 popup.padding。
    const shortEntryHeight = entryPadding * 2 + infoHeight + labelGap + starSize;
    return {
        starCount: RATING_SOURCE_COUNT,
        starSize,
        entryPadding,
        padding,
        infoHeight,
        labelGap,
        metaLineGap,
        entrySpacing: t("popup.ratingSources.entrySpacing"),
        dividerHeight: t("popup.ratingSources.dividerHeight"),
        arrowMargin: t("popup.ratingSources.arrowMargin"),
        entryWidth,
        contentWidth: entryWidth + padding * 2,
        shortEntryHeight,
        longEntryHeight: shortEntryHeight + infoHeight + metaLineGap,
    };
}

/** 浮窗内容高度（不含描边）：上下内边距 + 各条目 + 条目间距。 */
export function ratingSourcesHeight(t, longFlags = []) {
    const metrics = ratingSourcesMetrics(t);
    const entries = longFlags.reduce(
        (total, long) => total + (long ? metrics.longEntryHeight : metrics.shortEntryHeight),
        0,
    );
    return metrics.padding * 2 + entries + Math.max(0, longFlags.length - 1) * metrics.entrySpacing;
}

export function controlRatingPopoverDirection(layout) {
    if (!layout) return "up";
    if (layout.form === "phone") {
        if (layout.orientation === "portrait") return "up";
        return layout.safe?.notchSide === "right" ? "right" : "left";
    }
    return layout.control?.axis === "vertical" ? "left" : "up";
}

export function resolveRatingSourcesDirection({ mode, axis = "horizontal", anchor, host, height, t, direction = null }) {
    const gap = t("popup.ratingSources.arrowMargin");
    if (direction) return { direction, gap };
    // RATING-04：底部横排控制栏向上，右侧竖排控制栏向左。
    if (mode === "control") return { direction: axis === "vertical" ? "left" : "up", gap };
    const needed = height + gap;
    const below = host.height - (anchor.y + anchor.h);
    const above = anchor.y;
    return { direction: below < needed && above >= needed ? "up" : "down", gap };
}

function clamp(value, min, max) {
    if (max < min) return min;
    return Math.min(Math.max(value, min), max);
}

// RATING-04：贴边余量不能大于可移动范围的一半，宿主极小时退化为居中，不产生反转区间。
function clampAxis(value, hostSize, size, edgeMargin) {
    const span = Math.max(0, hostSize - size);
    const margin = Math.max(0, Math.min(edgeMargin, span / 2));
    return clamp(value, margin, span - margin);
}

export function placeRatingSources({ anchor, host, width, height, direction, gap, edgeMargin = 0 }) {
    let x;
    let y;
    if (direction === "up") {
        x = anchor.x + anchor.w / 2 - width / 2;
        y = anchor.y - gap - height;
    } else if (direction === "left") {
        x = anchor.x - gap - width;
        y = anchor.y + anchor.h / 2 - height / 2;
    } else if (direction === "right") {
        x = anchor.x + anchor.w + gap;
        y = anchor.y + anchor.h / 2 - height / 2;
    } else {
        x = anchor.x + anchor.w / 2 - width / 2;
        y = anchor.y + anchor.h + gap;
    }
    return {
        x: clampAxis(x, host.width, width, edgeMargin),
        y: clampAxis(y, host.height, height, edgeMargin),
    };
}

/**
 * 纯星级 Selector 玻璃胶囊（RATING-07）的槽位与面板尺寸。
 * 六个等大方格沿主轴等分可用长度，向下取整后夹在 rating.popup.minSlot 与 rating.popup.slot 之间；
 * 面板四周内边距为 popup.padding 与 popup.ratingSources.entryPadding 之和。
 */
export function ratingSelectorMetrics(availableMain, t) {
    const chrome = 2 * (t("popup.padding") + t("popup.ratingSources.entryPadding"));
    const raw = Math.floor((availableMain - chrome) / RATING_SELECTOR_COUNT);
    const slot = Math.min(t("rating.popup.slot"), Math.max(t("rating.popup.minSlot"), raw));
    return {
        slot,
        chrome,
        main: RATING_SELECTOR_COUNT * slot + chrome,
        cross: slot + chrome,
    };
}

/** 在给定安全边界内落位弹窗：先按入口方向对齐，再整体夹进边界。 */
export function placeRatingSelector({ anchor, bounds, width, height, direction, gap }) {
    const local = {
        x: anchor.x - bounds.x,
        y: anchor.y - bounds.y,
        w: anchor.w,
        h: anchor.h,
    };
    const placed = placeRatingSources({
        anchor: local,
        host: { width: bounds.w, height: bounds.h },
        width,
        height,
        direction,
        gap,
        edgeMargin: 0,
    });
    return { x: bounds.x + placed.x, y: bounds.y + placed.y };
}
