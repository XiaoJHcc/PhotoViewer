/**
 * 分析栏几何（ANALYSIS-03/05、SHELL-12）。
 * analysisTileSize({ mainSize, tileCount, padding, spacing, maxTileSize }, t) → 等边长；
 * analysisGeometry({ axis, pane, tileCount, padding, spacing, depthStart, depthEnd, mainStart, maxCross }, t)
 *   → { tileSize, cross, tiles, fits }。
 * 宽形态独立分析栏两侧各 analysis.panel.padding；与工具区相邻时朝主图一侧取 toolbar.padding + 接缝。
 * 手机竖屏取 shell.phone.rowInset，横屏与宽形态同轴。
 * 交叉轴内边距只影响交叉轴位置；主轴从 mainStart 起排，镜像刘海时不改变主轴起点。
 */

export function analysisTileSize(spec = {}, t) {
    const padding = spec.padding ?? t("analysis.panel.padding");
    const spacing = spec.spacing ?? t("analysis.tile.spacing");
    const count = Math.max(1, spec.tileCount ?? 1);
    let size = Math.floor((spec.mainSize - padding * 2 - spacing * (count - 1)) / count);
    if (Number.isFinite(spec.maxTileSize)) size = Math.min(size, spec.maxTileSize);
    return Math.max(1, size);
}

export function analysisCrossSize(spec, t) {
    const padding = spec.padding ?? t("analysis.panel.padding");
    return analysisTileSize(spec, t) + padding * 2;
}

export function analysisGeometry(spec, t) {
    const {
        axis,
        pane,
        tileCount,
        padding = t("analysis.panel.padding"),
        spacing = t("analysis.tile.spacing"),
        depthStart = padding,
        depthEnd = padding,
        mainStart = padding,
        maxCross = null,
    } = spec;
    const mainSize = axis === "vertical" ? pane.h : pane.w;
    // SHELL-12：交叉轴预算不足时收小方块；连一份内边距加 1 点都放不下就交给调用方释放分析栏。
    if (maxCross !== null && maxCross < depthStart + depthEnd + 1) {
        return {
            axis,
            tileCount,
            tileSize: 0,
            cross: 0,
            padding,
            spacing,
            tiles: [],
            fits: false,
        };
    }
    const maxTileSize = maxCross === null ? null : Math.max(1, maxCross - depthStart - depthEnd);
    const tileSize = analysisTileSize({ mainSize, tileCount, padding, spacing, maxTileSize }, t);
    const tiles = [];
    for (let index = 0; index < tileCount; index += 1) {
        const offset = mainStart + index * (tileSize + spacing);
        tiles.push(axis === "vertical"
            ? { index, x: depthStart, y: offset, w: tileSize, h: tileSize }
            : { index, x: offset, y: depthStart, w: tileSize, h: tileSize });
    }
    return {
        axis,
        tileCount,
        tileSize,
        cross: tileSize + depthStart + depthEnd,
        padding,
        spacing,
        tiles,
        fits: true,
    };
}
