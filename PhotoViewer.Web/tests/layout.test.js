import { test } from "node:test";
import assert from "node:assert/strict";
import { createTokens } from "../src/core/tokens.js";
import { computeLayout, approximateTextWidth } from "../src/core/layout/index.js";
import { formatPlural } from "../src/strings.g.js";
import { resolveScreenForm, normalizeSafeArea, COMPACT_WIDTH } from "../src/core/layout/form.js";
import {
    computeControlBar,
    groupMainLength,
    ratingMainLength,
    compactRatingGlyphCenters,
    compactRatingStep,
    resolveCompactRatingStyle,
} from "../src/core/layout/controlbar.js";
import { analysisTileSize, analysisCrossSize, analysisGeometry } from "../src/core/layout/analysis.js";
import { columnSimilarity, rowSimilarityWidth, rowSimilarityHeight } from "../src/core/layout/similarity.js";
import { filmContentLength, filmItemFrame, filmCenterOffset, filmEdgeBlurFrames, filmScrollbarRect } from "../src/core/layout/film.js";
import { cardFrames, resolveCardNameLayout, smallBadgeFrame } from "../src/core/layout/card.js";
import {
    controlRatingPopoverDirection,
    placeRatingSources,
    placeRatingSelector,
    ratingSelectorMetrics,
    ratingSourcesHeight,
    ratingSourcesMetrics,
    resolveRatingSourcesDirection,
} from "../src/core/layout/ratingpopover.js";

const t = createTokens("web");
const mac = createTokens("mac");

const button = t("shell.glass.button.size");
const rowInset = t("shell.phone.rowInset");
const edgeMargin = t("shell.phone.edgeMargin");
const groupGap = t("shell.glass.group.gap");
const filterMargin = t("filter.margin");
const rowHeight = t("filter.row.height");
const toolbarPadding = t("toolbar.padding");
const toolbarGroupSpacing = t("toolbar.group.spacing");
const divider = t("shell.divider.thickness");
const filebarWidth = t("shell.filebar.content.width");
const filmBandHeight = t("film.band.height");
const cardW = t("film.card.width");
const cardH = t("film.card.height");
const cardGap = t("film.card.spacing");
const cardStepX = cardW + cardGap;
const cardStepY = cardH + cardGap;
const smallW = t("film.card.small.width");
const smallH = t("film.card.small.height");
const rowFilterBand = rowHeight + filterMargin;
const columnBarHeight = filterMargin * 2 + button * 2 + groupGap;
const wideControlCross = button + toolbarPadding * 2;

const scene = {
    width: 1200,
    height: 850,
    layoutMode: "col",
    safeArea: { top: 0, right: 0, bottom: 0, left: 0 },
    showFilmbar: true,
    showControlbar: true,
    showAnalysis: false,
    similarityExpanded: false,
    similarityItemCount: 0,
    photoCount: 12,
    exifCount: 4,
    showRating: true,
    commandCount: 6,
    phoneCommandCount: 3,
    analysisTileCount: 6,
    filterSegmentWidths: [80, 90, 120],
    hasPhoto: true,
};

function layout(overrides = {}, tokens = t, profile = "web") {
    return computeLayout({ ...scene, ...overrides }, { t: tokens, profile, measureText: approximateTextWidth });
}

test("SHELL-07：自动按紧凑宽度阈值映射紧凑横向，显式行/列恒宽，手机模式可检验", () => {
    assert.equal(COMPACT_WIDTH, 600);
    assert.deepEqual(resolveScreenForm({ width: 590, height: 800, layoutMode: "auto" }),
        { form: "phone", orientation: "portrait", mode: "phone", compact: true, reason: "compact-width" });
    assert.equal(resolveScreenForm({ width: 590, height: 800, layoutMode: "auto" }).orientation, "portrait");
    assert.equal(resolveScreenForm({ width: 800, height: 590, layoutMode: "auto" }).form, "wide");
    assert.equal(resolveScreenForm({ width: 800, height: 590, layoutMode: "auto" }).mode, "col");
    assert.equal(resolveScreenForm({ width: 390, height: 844, layoutMode: "row" }).form, "wide");
    assert.equal(resolveScreenForm({ width: 844, height: 390, layoutMode: "phone" }).orientation, "landscape");
    assert.equal(layout({ width: 390, height: 844, layoutMode: "auto" }).form, "phone");
    assert.equal(layout({ width: 600, height: 800, layoutMode: "auto" }).form, "wide");
});

test("SHELL-10：安全区只归一方向；横屏忽略底部手势条，刘海取较大侧", () => {
    assert.deepEqual(normalizeSafeArea({ top: 59, right: 0, bottom: 34, left: 0 }, "portrait"), {
        top: 59, right: 0, bottom: 34, left: 0, notchSide: "left", notchInset: 0, source: "env",
    });
    const landscape = normalizeSafeArea({ top: 0, right: 0, bottom: 34, left: 59 }, "landscape");
    assert.equal(landscape.bottom, 0);
    assert.equal(landscape.notchSide, "left");
    assert.equal(landscape.notchInset, 59);
    assert.equal(normalizeSafeArea({ left: 20, right: 20 }, "landscape").notchSide, "left");
    assert.equal(normalizeSafeArea({ left: 10, right: 40 }, "landscape").notchSide, "right");
});

test("SHELL-01：宽形态主图铺满窗口，适应区独立随分区收缩", () => {
    const col = layout();
    const controlPaneW = wideControlCross;
    assert.deepEqual(col.panes.photoView, { x: 0, y: 0, w: scene.width, h: scene.height });
    assert.deepEqual(col.panes.fitRect, {
        x: filebarWidth + divider,
        y: 0,
        w: scene.width - filebarWidth - divider - controlPaneW - divider,
        h: scene.height,
    });
    assert.deepEqual(col.panes.filePane, { x: 0, y: 0, w: filebarWidth, h: scene.height });
    assert.deepEqual(col.panes.fileDivider, { x: filebarWidth, y: 0, w: divider, h: scene.height });
    assert.deepEqual(col.panes.controlPane, {
        x: scene.width - controlPaneW, y: 0, w: controlPaneW, h: scene.height,
    });
    assert.deepEqual(col.dividers.map((entry) => entry.kind), ["file", "tool"]);

    const noControl = layout({ showControlbar: false });
    assert.equal(noControl.panes.controlPane.w, 0);
    assert.deepEqual(noControl.panes.fitRect, {
        x: filebarWidth + divider,
        y: 0,
        w: scene.width - filebarWidth - divider,
        h: scene.height,
    });
    assert.deepEqual(noControl.dividers.map((entry) => entry.kind), ["file"]);

    const noFile = layout({ showFilmbar: false });
    assert.equal(noFile.panes.filePane.w, 0);
    assert.equal(noFile.filter, null);
    assert.equal(noFile.film, null);
    assert.deepEqual(noFile.panes.fitRect, {
        x: 0,
        y: 0,
        w: scene.width - controlPaneW - divider,
        h: scene.height,
    });

    const row = layout({ layoutMode: "row" });
    const rowFileHeight = rowFilterBand + filmBandHeight;
    assert.equal(row.panes.filePane.h, row.filterBandHeight + filmBandHeight);
    assert.equal(row.panes.filePane.h, rowFileHeight);
    assert.equal(row.film.scroll.y, rowFilterBand);
    const rowFitY = rowFileHeight + divider;
    assert.deepEqual(row.panes.fitRect, {
        x: 0,
        y: rowFitY,
        w: scene.width,
        h: scene.height - wideControlCross - divider - rowFitY,
    });
});

test("FILTER-07：宽形态三枚 filter.row.height 高按钮 / 单行回退单胶囊与 AI 开关，列布局不变", () => {
    const col = layout().filter;
    const capsuleX = (filebarWidth - t("filter.control.width")) / 2;
    const toggleY = filterMargin + button + groupGap;
    const colBarHeight = filterMargin + 2 * button + groupGap + filterMargin;
    assert.equal(col.kind, "capsule");
    assert.equal(col.leadingInset, filterMargin);
    assert.deepEqual(col.composite, { x: capsuleX, y: filterMargin, w: t("filter.control.width"), h: button });
    assert.deepEqual(col.entry, { x: capsuleX, y: filterMargin, w: t("filter.control.width"), h: button });
    assert.equal(col.more, null);
    assert.deepEqual(col.controls, {});
    assert.deepEqual(col.toggle, { x: capsuleX, y: toggleY, w: t("filter.control.width"), h: button });
    assert.equal("filter.count" in layout().nodes, false);
    assert.equal(col.bar.h, colBarHeight);
    assert.equal(layout().film.lead, colBarHeight);
    assert.deepEqual(layout().film.items[0], {
        x: t("film.list.padLeft"), y: colBarHeight, w: cardW, h: cardH,
    });

    const widths = scene.filterSegmentWidths;
    const groupWidth = widths.reduce((total, value) => total + value, 0) + groupGap * 2;
    const total = groupWidth + groupGap + t("filter.toggle.width");
    const start = (scene.width - total) / 2;
    const row = layout({ layoutMode: "row" }).filter;
    assert.equal(row.kind, "segments");
    assert.equal(row.composite, null);
    assert.deepEqual(row.control, { x: start, y: filterMargin, w: groupWidth, h: rowHeight });
    assert.deepEqual(row.controls.sort, { x: start, y: filterMargin, w: widths[0], h: rowHeight });
    assert.deepEqual(row.controls.order, {
        x: start + widths[0] + groupGap, y: filterMargin, w: widths[1], h: rowHeight,
    });
    assert.deepEqual(row.controls.rating, {
        x: start + widths[0] + widths[1] + groupGap * 2, y: filterMargin, w: widths[2], h: rowHeight,
    });
    assert.deepEqual(row.toggle, {
        x: start + groupWidth + groupGap, y: filterMargin, w: t("filter.toggle.width"), h: rowHeight,
    });
    assert.equal("filter.count" in layout({ layoutMode: "row" }).nodes, false);
    assert.equal(row.bar.h, rowFilterBand);
    assert.equal(row.control.w, widths[0] + widths[1] + widths[2] + groupGap * 2);

    const standard = layout({ showSimilarity: false, layoutMode: "row" });
    assert.equal(standard.filter.toggle, null);
    assert.equal(standard.filter.control.x, (scene.width - groupWidth) / 2);
    assert.equal(standard.filter.kind, "segments");
    assert.equal(standard.filter.bar.h, rowFilterBand);

    // 按调用方量得的各段自然宽紧凑排布，不回到 1:1:1 等宽。
    const measuredWidths = [200, 87, 100];
    const measured = layout({ layoutMode: "row", filterSegmentWidths: measuredWidths }).filter;
    const measuredWidth = measuredWidths[0] + measuredWidths[1] + measuredWidths[2] + groupGap * 2;
    const measuredTotal = measuredWidth + groupGap + t("filter.toggle.width");
    const measuredStart = (scene.width - measuredTotal) / 2;
    assert.deepEqual(measured.control, { x: measuredStart, y: filterMargin, w: measuredWidth, h: rowHeight });
    assert.deepEqual(measured.controls.sort, { x: measuredStart, y: filterMargin, w: measuredWidths[0], h: rowHeight });
    assert.deepEqual(measured.controls.order, {
        x: measuredStart + measuredWidths[0] + groupGap, y: filterMargin, w: measuredWidths[1], h: rowHeight,
    });
    assert.deepEqual(measured.controls.rating, {
        x: measuredStart + measuredWidths[0] + measuredWidths[1] + groupGap * 2,
        y: filterMargin,
        w: measuredWidths[2],
        h: rowHeight,
    });
    assert.deepEqual(measured.toggle, {
        x: measuredStart + measuredWidth + groupGap,
        y: filterMargin,
        w: t("filter.toggle.width"),
        h: rowHeight,
    });

    // 极端窄宽：回退为 filter.row.height 高单行胶囊，宽度取星级按钮的自然内容宽。
    const narrowWidth = 360;
    const fallback = layout({ layoutMode: "row", width: narrowWidth }).filter;
    const fallbackStart = Math.max(
        filterMargin,
        (narrowWidth - widths[2] - groupGap - t("filter.toggle.width")) / 2,
    );
    assert.equal(fallback.kind, "capsule");
    assert.deepEqual(fallback.composite, { x: fallbackStart, y: filterMargin, w: widths[2], h: rowHeight });
    assert.deepEqual(fallback.entry, { x: fallbackStart, y: filterMargin, w: widths[2], h: rowHeight });
    assert.deepEqual(fallback.controls, {});
    assert.deepEqual(fallback.toggle, {
        x: fallbackStart + widths[2] + groupGap,
        y: filterMargin,
        w: t("filter.toggle.width"),
        h: rowHeight,
    });
    assert.equal(fallback.bar.h, rowFilterBand);
});

test("TOOLBAR-02/03/05：EXIF、评分与命令组按令牌推导尺寸，整组换行/居中", () => {
    const exifItemW = t("toolbar.exif.item.width");
    const exifItemH = t("toolbar.exif.item.height");
    const exifSpacing = t("toolbar.exif.item.spacing");
    const exifPadding = t("toolbar.exif.padding");
    const exifHorizontal = exifPadding * 2 + 4 * exifItemW + 3 * exifSpacing;
    const exifVertical = 4 * exifItemH + 3 * exifSpacing;
    const ratingLength = ratingMainLength(t);
    const commandLength = 6 * button + 5 * t("toolbar.command.spacing");
    assert.equal(groupMainLength("exif", 4, "horizontal", t), exifHorizontal);
    assert.equal(groupMainLength("exif", 4, "vertical", t), exifVertical);
    assert.equal(ratingLength, 6 * t("rating.control.slot") + 2 * t("rating.control.endInset"));
    assert.equal(groupMainLength("command", 6, "horizontal", t), commandLength);

    const col = layout().control;
    const colDocumentCross = button + toolbarPadding * 2;
    const colMainTotal = exifVertical + ratingLength + commandLength + toolbarGroupSpacing * 2;
    const colMainStart = Math.max(toolbarPadding, (scene.height - colMainTotal) / 2);
    assert.deepEqual(col.document, { x: 0, y: 0, w: colDocumentCross, h: scene.height });
    assert.deepEqual(col.groups.map((group) => [group.kind, group.x, group.y, group.w, group.h]), [
        ["exif", toolbarPadding, colMainStart, button, exifVertical],
        ["rating", toolbarPadding, colMainStart + exifVertical + toolbarGroupSpacing, button, ratingLength],
        [
            "command",
            toolbarPadding,
            colMainStart + exifVertical + toolbarGroupSpacing + ratingLength + toolbarGroupSpacing,
            button,
            commandLength,
        ],
    ]);
    assert.deepEqual(col.groups[0].children[0], {
        kind: "exif", index: 0, x: 0, y: 0, w: t("shell.glass.button.size"), h: exifItemH,
    });
    assert.deepEqual(col.groups[1].children[0], {
        kind: "rating",
        index: 0,
        x: 0,
        y: t("rating.control.endInset") + 5 * t("rating.control.slot"),
        w: button,
        h: t("rating.control.slot"),
    });
    assert.deepEqual(col.groups[1].children[5], {
        kind: "rating",
        index: 5,
        x: 0,
        y: t("rating.control.endInset"),
        w: button,
        h: t("rating.control.slot"),
    });

    const rowControl = layout({ layoutMode: "row" }).control;
    const rowMainTotal = exifHorizontal + ratingLength + commandLength + toolbarGroupSpacing * 2;
    const rowMainStart = Math.max(toolbarPadding, (scene.width - rowMainTotal) / 2);
    assert.deepEqual(rowControl.groups.map((group) => [group.kind, group.x, group.y, group.w, group.h]), [
        ["exif", rowMainStart, toolbarPadding, exifHorizontal, button],
        ["rating", rowMainStart + exifHorizontal + toolbarGroupSpacing, toolbarPadding, ratingLength, button],
        [
            "command",
            rowMainStart + exifHorizontal + toolbarGroupSpacing + ratingLength + toolbarGroupSpacing,
            toolbarPadding,
            commandLength,
            button,
        ],
    ]);
    assert.deepEqual(rowControl.groups[0].children[0], {
        kind: "exif", index: 0, x: exifPadding, y: 0, w: exifItemW, h: button,
    });
    assert.deepEqual(rowControl.groups[0].children[3], {
        kind: "exif",
        index: 3,
        x: exifPadding + 3 * (exifItemW + exifSpacing),
        y: 0,
        w: exifItemW,
        h: button,
    });

    const wrapped = layout({ width: 700, height: 480, layoutMode: "row" }).control;
    const wrappedLine1 = exifHorizontal + toolbarGroupSpacing + ratingLength;
    assert.equal(wrapped.lines.length, 2);
    assert.deepEqual(wrapped.lines.map((line) => line.length), [wrappedLine1, commandLength]);
    assert.equal(wrapped.document.h, toolbarPadding * 2 + 2 * button + toolbarGroupSpacing);
    assert.equal(wrapped.groups[2].x, Math.max(toolbarPadding, (700 - commandLength) / 2));
    assert.equal(wrapped.groups[2].y, toolbarPadding + button + toolbarGroupSpacing);
});

test("TOOLBAR-02/08：单组超长从 padding 起排并标记溢出，不裁切", () => {
    const control = computeControlBar({ axis: "horizontal", mainSize: 1200, exifCount: 0, showRating: true, commandCount: 30 }, t);
    const singleGroup = 30 * button + 29 * t("toolbar.command.spacing");
    assert.equal(control.groups[1].x, toolbarPadding);
    assert.equal(control.groups[1].w, singleGroup);
    assert.equal(control.overflow, true);
    assert.equal(control.document.w, toolbarPadding * 2 + singleGroup);
});

test("TOOLBAR-01/09：空分组移除；三组全空只剩四周 padding", () => {
    const empty = computeControlBar({ axis: "vertical", mainSize: 850, exifCount: 0, showRating: false, commandCount: 0 }, t);
    const emptyCross = toolbarPadding * 2;
    assert.equal(empty.empty, true);
    assert.deepEqual(empty.document, { x: 0, y: 0, w: emptyCross, h: emptyCross });
    assert.deepEqual(empty.groups, []);
    assert.equal(layout({ exifCount: 0, showRating: false, commandCount: 0 }).panes.controlPane.w, emptyCross);

    const noExif = layout({ exifCount: 0 });
    assert.deepEqual(noExif.control.groups.map((group) => group.kind), ["rating", "command"]);
    const noRating = layout({ showRating: false });
    assert.deepEqual(noRating.control.groups.map((group) => group.kind), ["exif", "command"]);
});

test("SHELL-12：分析与控制相邻时工具区共用接缝，交叉轴取单一材质宿主", () => {
    const tile6 = analysisTileSize({ mainSize: scene.height, tileCount: 6 }, t);
    const analysisCross = tile6 + toolbarPadding + t("shell.toolRegion.spacing");
    const adjacentControlCross = button + toolbarPadding;
    const both = layout({ showAnalysis: true, analysisTileCount: 6 });
    assert.equal(both.analysis.cross, analysisCross);
    assert.equal(both.analysis.tiles[0].x, toolbarPadding);
    assert.deepEqual(both.panes.analysisPane, {
        x: scene.width - adjacentControlCross - analysisCross, y: 0, w: analysisCross, h: scene.height,
    });
    assert.deepEqual(both.panes.controlPane, {
        x: scene.width - adjacentControlCross, y: 0, w: adjacentControlCross, h: scene.height,
    });
    assert.deepEqual(both.panes.toolRegion, {
        x: scene.width - adjacentControlCross - analysisCross,
        y: 0,
        w: adjacentControlCross + analysisCross,
        h: scene.height,
    });
    assert.deepEqual(both.panes.fitRect, {
        x: filebarWidth + divider,
        y: 0,
        w: scene.width - adjacentControlCross - analysisCross - divider - (filebarWidth + divider),
        h: scene.height,
    });
    assert.deepEqual(both.dividers.map((entry) => entry.kind), ["file", "tool"]);

    const analysisOnly = layout({ showAnalysis: true, showControlbar: false });
    const loneAnalysisCross = tile6 + t("analysis.panel.padding") * 2;
    assert.deepEqual(analysisOnly.panes.analysisPane, {
        x: scene.width - loneAnalysisCross, y: 0, w: loneAnalysisCross, h: scene.height,
    });
    assert.deepEqual(analysisOnly.panes.controlPane, { x: scene.width, y: 0, w: 0, h: scene.height });
    assert.deepEqual(analysisOnly.panes.fitRect, {
        x: filebarWidth + divider,
        y: 0,
        w: scene.width - loneAnalysisCross - divider - (filebarWidth + divider),
        h: scene.height,
    });

    const controlOnly = layout();
    assert.equal(controlOnly.panes.toolRegion.w, wideControlCross);
});

test("SHELL-12：宽形态栏底跟随控制栏，手机横屏栏底跟随分析栏或实际 EXIF", () => {
    const assertToolMaterial = (result, expected) => {
        const tool = result.materials.find((entry) => entry.kind === "tool");
        assert.deepEqual(tool?.frame, expected ? result.panes.toolRegion : undefined);
        assert.equal(result.dividers.filter((entry) => entry.kind === "tool").length, expected ? 1 : 0);
    };
    for (const layoutMode of ["row", "col"]) {
        const empty = layout({ layoutMode, showExif: false, exifCount: 0, showRating: false, commandCount: 0 });
        assert.equal(empty.control.groups.length, 0);
        assertToolMaterial(empty, true);
        assertToolMaterial(layout({ layoutMode, showControlbar: false }), false);
        assertToolMaterial(layout({ layoutMode, showControlbar: false, showAnalysis: true }), true);
    }

    const phone = { layoutMode: "phone", width: 844, height: 390 };
    const visible = layout(phone);
    assert.equal(visible.exif.visible, true);
    assertToolMaterial(visible, true);
    const exifHeightCutoff = 235;
    for (const overrides of [{ showExif: false }, { exifCount: 0 }, { height: exifHeightCutoff }]) {
        const hidden = layout({ ...phone, ...overrides });
        assert.equal(hidden.exif.visible, false);
        assertToolMaterial(hidden, false);
        assertToolMaterial(layout({ ...phone, ...overrides, showAnalysis: true }), true);
    }
    assert.deepEqual(layout({ ...phone, showExif: false }).panes.fitRect, visible.panes.fitRect);
});

test("ANALYSIS-03：瓦片等边长公式与独立/相邻交叉轴", () => {
    const analysisPadding = t("analysis.panel.padding");
    const tileSpacing = t("analysis.tile.spacing");
    const expectedTile = (mainSize, tileCount) => Math.floor(
        (mainSize - analysisPadding * 2 - tileSpacing * (tileCount - 1)) / tileCount,
    );
    const main = scene.height;
    assert.equal(analysisTileSize({ mainSize: main, tileCount: 6 }, t), expectedTile(main, 6));
    assert.equal(analysisCrossSize({ mainSize: main, tileCount: 6 }, t), expectedTile(main, 6) + analysisPadding * 2);
    assert.equal(analysisTileSize({ mainSize: main, tileCount: 7 }, t), expectedTile(main, 7));
    assert.equal(analysisCrossSize({ mainSize: main, tileCount: 7 }, t), expectedTile(main, 7) + analysisPadding * 2);
    assert.equal(analysisTileSize({ mainSize: main, tileCount: 4 }, t), expectedTile(main, 4));
    assert.equal(analysisTileSize({ mainSize: main, tileCount: 5 }, t), expectedTile(main, 5));

    const adjacentTile = expectedTile(main, 6);
    const depthStart = toolbarPadding;
    const depthEnd = t("shell.toolRegion.spacing");
    const adjacent = analysisGeometry({
        axis: "vertical",
        pane: { x: 0, y: 0, w: analysisPadding * 2 + adjacentTile + depthEnd, h: main },
        tileCount: 6,
        padding: analysisPadding,
        depthStart,
        depthEnd,
    }, t);
    assert.equal(adjacent.tileSize, adjacentTile);
    assert.equal(adjacent.cross, adjacentTile + depthStart + depthEnd);
    assert.deepEqual(adjacent.tiles[0], {
        index: 0, x: depthStart, y: analysisPadding, w: adjacentTile, h: adjacentTile,
    });
    assert.equal(
        adjacent.tiles[5].y + adjacentTile,
        analysisPadding + 5 * (adjacentTile + tileSpacing) + adjacentTile,
    );

    const visible = layout({ showAnalysis: true, analysisTileCount: 7, showSimilarity: false });
    const tile7 = expectedTile(main, 7);
    const cross7 = tile7 + toolbarPadding + t("shell.toolRegion.spacing");
    assert.equal(visible.analysis.tileCount, 7);
    assert.equal(visible.analysis.cross, cross7);
    assert.equal(visible.panes.analysisPane.w, cross7);
});

test("SIM-07：行布局按大档卡片与停靠区切宽，列布局加外边距", () => {
    const panelMargin = t("sim.panel.margin");
    const listPadding = t("sim.list.padding");
    const borderWidth = t("sim.panel.border.width");
    const dockMargin = t("sim.dock.margin");
    const actionWidth = t("sim.action.width");
    const columnWidth = Math.max(t("sim.panel.width"), t("sim.panel.minWidth"));
    assert.deepEqual(columnSimilarity(t), {
        axis: "vertical",
        width: columnWidth,
        occupation: columnWidth + panelMargin,
        minWidth: t("sim.panel.minWidth"),
        maxWidth: null,
        dockWidth: 0,
    });
    const expectedDockWidth = Math.max(actionWidth, 0) + 2 * dockMargin;
    const two = rowSimilarityWidth({ availableWidth: 600, itemCount: 2 }, t);
    const twoRaw = 2 * cardStepX + listPadding + 2 * borderWidth + two.dockWidth;
    assert.equal(two.dockWidth, expectedDockWidth);
    assert.equal(two.width, twoRaw);
    assert.equal(two.occupation, twoRaw + panelMargin);
    assert.equal(rowSimilarityHeight(t), filmBandHeight);
    const wideText = rowSimilarityWidth({
        availableWidth: 900,
        itemCount: 1,
        dockTexts: [formatPlural("similarity.failedGroups", 12)],
        measureText: approximateTextWidth,
    }, t);
    const expectedDock = Math.max(t("sim.action.width"),
        approximateTextWidth(formatPlural("similarity.failedGroups", 12), t("sim.dock.fontSize"))) + 2 * dockMargin;
    assert.equal(wideText.dockWidth, expectedDock);
    const cappedAvailable = 600;
    const cappedExpected = cappedAvailable * t("sim.panel.maxWidthRatio");
    const capped = rowSimilarityWidth({ availableWidth: cappedAvailable, itemCount: 8 }, t);
    assert.equal(capped.maxWidth, cappedExpected);
    assert.equal(capped.width, cappedExpected);
    assert.equal(capped.occupation, cappedExpected + panelMargin);
    const tinyAvailable = 200;
    const tinyExpected = tinyAvailable * t("sim.panel.maxWidthRatio");
    const tiny = rowSimilarityWidth({ availableWidth: tinyAvailable, itemCount: 2 }, t);
    assert.equal(tiny.maxWidth, tinyExpected);
    assert.equal(tiny.width, tinyExpected, "可用宽一半小于最小宽时以一半为准");

    const colOpen = layout({ similarityExpanded: true, similarityItemCount: 2 });
    assert.equal(colOpen.similarity.occupation, columnWidth + panelMargin);
    assert.equal(colOpen.panes.filePane.w, filebarWidth + columnWidth + panelMargin);
    const colPanelY = columnBarHeight;
    assert.deepEqual(colOpen.similarity.panel, {
        x: filebarWidth, y: colPanelY, w: columnWidth, h: scene.height - colPanelY,
    });
    const rowOpen = layout({ layoutMode: "row", similarityExpanded: true, similarityItemCount: 2 });
    assert.equal(rowOpen.similarity.occupation, two.occupation);
    assert.equal(rowOpen.film.scroll.w, scene.width - two.occupation);
    const cappedWidth = 700;
    const rowCapped = layout({
        width: cappedWidth, height: 850, layoutMode: "row", similarityExpanded: true, similarityItemCount: 8,
    });
    const rowCappedExpected = cappedWidth * t("sim.panel.maxWidthRatio");
    assert.equal(rowCapped.similarity.maxWidth, rowCappedExpected);
    assert.equal(rowCapped.similarity.width, rowCappedExpected);
    assert.equal(rowCapped.film.scroll.w, cappedWidth - rowCapped.similarity.occupation);
});

test("SHELL-08：手机竖屏顶行/分析/胶片/底行与按钮槽位", () => {
    const width = 390;
    const height = 844;
    const safe = { top: 59, right: 0, bottom: 34, left: 0 };
    const phone = layout({
        layoutMode: "phone",
        width,
        height,
        safeArea: safe,
        showAnalysis: true,
    });
    const controlLeft = safe.left + edgeMargin;
    const controlRight = safe.right + edgeMargin;
    const bottomInset = Math.max(
        safe.bottom - rowInset,
        Math.min(controlLeft, width - controlRight),
        rowInset,
    );
    const bottomRowY = height - bottomInset - button;
    const topRowY = Math.max(safe.top, rowInset);
    const analysisTile = Math.floor((width - rowInset * 2 - t("analysis.tile.spacing") * 5) / 6);
    const analysisCross = analysisTile + rowInset * 2;
    const filmBand = smallH + rowInset * 2;
    const filmY = bottomRowY - filmBand;
    const fitTop = topRowY + button + analysisCross;
    const exifIntrinsicW = t("toolbar.exif.padding") * 2 + 4 * t("toolbar.exif.item.width")
        + 3 * t("toolbar.exif.item.spacing");
    const exifLeft = controlLeft + button + groupGap;
    const exifRight = width - controlRight - button - groupGap;
    assert.equal(phone.form, "phone");
    assert.equal(phone.orientation, "portrait");
    assert.deepEqual(phone.panes.fitRect, {
        x: 0, y: fitTop, w: width, h: filmY - fitTop,
    });
    assert.deepEqual(phone.panes.topRow, { x: 0, y: topRowY, w: width, h: button });
    assert.deepEqual(phone.filter.entry, { x: controlLeft, y: topRowY, w: button, h: button });
    assert.deepEqual(phone.filter.more, { x: width - controlRight - button, y: topRowY, w: button, h: button });
    assert.equal(phone.filter.toggle, null);
    assert.equal(phone.exif.visible, true);
    assert.deepEqual(phone.exif.frame, {
        x: exifLeft + ((exifRight - exifLeft) - exifIntrinsicW) / 2,
        y: topRowY,
        w: exifIntrinsicW,
        h: button,
    });
    assert.equal(phone.exif.items.length, 4);
    assert.equal(phone.exif.items[0].w, t("toolbar.exif.item.width"));
    assert.deepEqual(phone.panes.analysisPane, {
        x: 0, y: topRowY + button, w: width, h: analysisCross,
    });
    assert.equal(phone.film.tier, "small");
    assert.deepEqual(phone.film.scroll, { x: 0, y: filmY, w: width, h: filmBand });
    assert.deepEqual(phone.film.items[0], { x: rowInset, y: rowInset, w: smallW, h: smallH });
    assert.deepEqual(phone.panes.bottomRow, { x: 0, y: bottomRowY, w: width, h: button });
    assert.deepEqual(phone.control.slots.previous, { x: controlLeft, y: 0, w: button, h: button });
    assert.deepEqual(phone.control.slots.next, { x: controlLeft + button, y: 0, w: button, h: button });
    const commandSize = t("shell.phone.command.size");
    const commandLength = scene.phoneCommandCount * commandSize;
    const commandX = width - controlRight - commandLength;
    const ratingStart = controlLeft + button * 2 + groupGap;
    const ratingSlotWidth = commandX - groupGap - ratingStart;
    const { children: phoneRatingChildren, ...phoneRatingSlot } = phone.control.slots.rating;
    assert.deepEqual(phoneRatingSlot, {
        x: ratingStart,
        y: 0,
        w: ratingSlotWidth,
        h: button,
        compact: ratingSlotWidth < ratingMainLength(t),
        visual: { x: ratingStart, y: 0, w: ratingSlotWidth, h: button },
    });
    assert.equal(phoneRatingChildren.length, 6);
    assert.deepEqual(phone.control.slots.command, { x: commandX, y: 0, w: commandLength, h: button });
    assert.deepEqual(
        phone.control.slots.commandSegments.map((segment) => segment.x),
        Array.from({ length: scene.phoneCommandCount }, (_, index) => commandX + index * commandSize),
    );
    assert.deepEqual(phone.nodes["control.previous"], [controlLeft, bottomRowY, button, button]);
    assert.deepEqual(phone.nodes["control.command"], [commandX, bottomRowY, commandLength, button]);
    assert.deepEqual(phone.nodes["control.command0"], [commandX, bottomRowY, commandSize, button]);
    assert.deepEqual(phone.nodes["control.command2"], [commandX + 2 * commandSize, bottomRowY, commandSize, button]);
    assert.deepEqual(phone.materials.map((entry) => entry.kind), ["top", "bottom"]);
});

test("SHELL-08：竖屏开关各管各栏，竖屏无 AI 开关", () => {
    const width = 390;
    const height = 844;
    const safe = { top: 59, bottom: 34 };
    const base = {
        layoutMode: "phone", width, height,
        safeArea: safe, showAnalysis: true,
    };
    const controlLeft = edgeMargin;
    const controlRight = edgeMargin;
    const bottomInset = Math.max(
        safe.bottom - rowInset,
        Math.min(controlLeft, width - controlRight),
        rowInset,
    );
    const bottomRowY = height - bottomInset - button;
    const topRowY = Math.max(safe.top, rowInset);
    const analysisTile = Math.floor((width - rowInset * 2 - t("analysis.tile.spacing") * 5) / 6);
    const analysisCross = analysisTile + rowInset * 2;
    const filmBand = smallH + rowInset * 2;
    const filmY = bottomRowY - filmBand;
    const commandSize = t("shell.phone.command.size");
    const commandLength = scene.phoneCommandCount * commandSize;
    const commandX = width - controlRight - commandLength;

    const noFilm = layout({ ...base, showFilmbar: false });
    assert.notEqual(noFilm.filter.entry, null);
    assert.deepEqual(noFilm.control.slots.previous, { x: controlLeft, y: 0, w: button, h: button });
    assert.equal(noFilm.materials.some((entry) => entry.kind === "bottom"), false);
    const noControl = layout({ ...base, showControlbar: false });
    assert.deepEqual(noControl.control.slots, {});
    assert.equal(noControl.panes.bottomRow, null);
    assert.equal(noControl.exif.visible, true);
    const noExif = layout({ ...base, showExif: false });
    assert.equal(noExif.exif.visible, false);
    assert.notEqual(noExif.filter.entry, null);
    const noNav = layout({ ...base, showNavigation: false });
    assert.equal(noNav.control.slots.previous, undefined);
    const noNavRatingStart = controlLeft;
    const noNavSlotWidth = commandX - groupGap - noNavRatingStart;
    const { children: noNavChildren, ...noNavSlot } = noNav.control.slots.rating;
    assert.deepEqual(noNavSlot, {
        x: noNavRatingStart,
        y: 0,
        w: noNavSlotWidth,
        h: button,
        compact: noNavSlotWidth < ratingMainLength(t),
        visual: { x: noNavRatingStart, y: 0, w: noNavSlotWidth, h: button },
    });
    assert.equal(noNavChildren.length, 6);
    const noAnalysis = layout({ ...base, showAnalysis: false });
    assert.equal(noAnalysis.materials.some((entry) => entry.kind === "top"), false);
    const fitTopWithoutAnalysis = topRowY + button + rowInset;
    assert.equal(noAnalysis.panes.fitRect.y, fitTopWithoutAnalysis);
    const noExifTop = layout({ ...base, showExif: false, showAnalysis: false });
    const noExifTopRowY = safe.top > edgeMargin ? Math.max(edgeMargin, safe.top - button) : rowInset;
    assert.equal(noExifTop.filter.entry.y, noExifTopRowY, "无 EXIF 时筛选未上移到刘海两旁");
    assert.equal(noExifTop.panes.fitRect.y, noExifTopRowY + button + rowInset);

    const cleared = layout({ ...base, phoneCommandCount: 0 });
    assert.equal(cleared.control.slots.command, undefined, "清空命令后仍留槽位");
    assert.equal(cleared.control.slots.commandSegments, undefined, "清空命令后仍留分段");
    const clearedRatingStart = controlLeft + button * 2 + groupGap;
    const clearedRatingRight = width - controlRight;
    const clearedSlotWidth = clearedRatingRight - clearedRatingStart;
    const expandedRating = ratingMainLength(t);
    const clearedVisualWidth = Math.min(clearedSlotWidth, expandedRating);
    const { children: clearedChildren, ...clearedSlot } = cleared.control.slots.rating;
    assert.deepEqual(clearedSlot, {
        x: clearedRatingStart,
        y: 0,
        w: clearedSlotWidth,
        h: button,
        compact: clearedSlotWidth < expandedRating,
        visual: {
            x: clearedRatingStart + (clearedSlotWidth - clearedVisualWidth) / 2,
            y: 0,
            w: clearedVisualWidth,
            h: button,
        },
    }, "清空命令后评分未吸收让出的宽度与组距");
    assert.equal(clearedChildren.length, 6);
    assert.equal(cleared.panes.fitRect.h, layout({ ...base }).panes.fitRect.h, "底行高度随命令数变化");

    const emptyRow = layout({ ...base, phoneCommandCount: 0, showNavigation: false, showRating: false });
    assert.deepEqual(emptyRow.control.slots, {}, "底行无内容时仍留槽位");
    assert.equal(emptyRow.panes.bottomRow, null, "底行无内容时仍预留按钮行");
    const emptyFilmY = height - bottomInset - filmBand;
    assert.equal(emptyRow.panes.fitRect.h, emptyFilmY - (topRowY + button + analysisCross),
        "底行无内容时适应区未向下延伸");
});

test("SHELL-01/10：上下布局竖屏避让底部安全区，横屏不为手势条留位", () => {
    const portrait = layout({ layoutMode: "row", width: 800, height: 1200, safeArea: { top: 20, bottom: 34 } });
    assert.equal(portrait.panes.filePane.y, 20);
    assert.equal(portrait.panes.controlPane.y + portrait.panes.controlPane.h, 1200 - 34);
    const landscape = layout({ layoutMode: "row", width: 1200, height: 800, safeArea: { top: 0, bottom: 34 } });
    assert.equal(landscape.panes.controlPane.y + landscape.panes.controlPane.h, 800);
});

test("SHELL-09：手机横屏刘海侧列、合体筛选、无衬底 EXIF 与镜像", () => {
    const width = 844;
    const height = 390;
    const notchInset = 59;
    const side = (() => {
        const filmBand = smallW + rowInset * 2;
        const filmTrailing = Math.max(0, notchInset - rowInset) + filmBand - rowInset;
        const contentTrailing = Math.max(filmTrailing, rowInset + button * 2);
        return {
            sideWidth: contentTrailing + rowInset,
            contentTrailing,
            cardX: contentTrailing - smallW,
            filterX: contentTrailing - button * 2,
        };
    })();
    const filterY = Math.max(0, rowInset);
    const analysisTile = Math.floor((height - rowInset * 2 - t("analysis.tile.spacing") * 5) / 6);
    const analysisCross = analysisTile + rowInset * 2;
    const controlCross = button + rowInset;
    const landscape = layout({
        layoutMode: "phone",
        width,
        height,
        safeArea: { left: notchInset },
        showAnalysis: true,
    });
    const filmLead = filterY + button + rowInset;
    const filmTrail = button + rowInset * 2;
    const toolWidth = controlCross + analysisCross;
    const fitLeft = side.sideWidth + divider;
    const fitRight = width - toolWidth;
    const commandSize = t("shell.phone.command.size");
    const commandLength = scene.phoneCommandCount * commandSize;
    const controlTopInset = rowInset;
    const controlInner = height - controlTopInset * 2;
    const exifTopInset = t("toolbar.exif.padding");
    const exifItemWidth = t("toolbar.exif.item.width");
    const exifItemHeight = t("toolbar.exif.item.height");
    const exifItemSpacing = t("toolbar.exif.item.spacing");
    const exifCount = 4;
    const exifLength = exifCount * exifItemHeight + (exifCount - 1) * exifItemSpacing;
    const exifRowHeight = exifLength;
    const stackSpacing = toolbarGroupSpacing;
    const ratingAvailable = controlInner - exifLength - commandLength - stackSpacing * 2;
    const ratingLength = Math.min(ratingMainLength(t), Math.max(0, ratingAvailable));
    const entriesHeight = exifLength + ratingLength + commandLength + stackSpacing * 2;
    const stackTop = controlTopInset + Math.max(0, (controlInner - entriesHeight) / 2);
    assert.equal(landscape.orientation, "landscape");
    assert.deepEqual(landscape.panes.sideColumn, { x: 0, y: 0, w: side.sideWidth, h: height });
    assert.deepEqual(landscape.filter.composite, {
        x: side.filterX, y: filterY, w: button * 2, h: button,
    });
    assert.deepEqual(landscape.filter.entry, {
        x: side.filterX, y: filterY, w: button, h: button,
    });
    assert.deepEqual(landscape.filter.more, {
        x: side.filterX + button, y: filterY, w: button, h: button,
    });
    assert.equal(landscape.film.tier, "small");
    assert.deepEqual(landscape.film.items[0], {
        x: side.cardX, y: filmLead, w: smallW, h: smallH,
    });
    assert.equal(landscape.film.trail, filmTrail);
    assert.equal(landscape.nav.previous.y
        - (landscape.film.scroll.y + landscape.film.scroll.h - landscape.film.trail),
    rowInset, "末卡底到上下张顶未留一份 rowInset");
    const navY = height - rowInset - button;
    assert.equal(height - (navY + button), rowInset,
        "上下张底边到窗口缘未留一份 rowInset");
    assert.deepEqual(landscape.nav, {
        visible: true,
        previous: { x: side.filterX, y: navY, w: button, h: button },
        next: { x: side.filterX + button, y: navY, w: button, h: button },
    });
    assert.deepEqual(landscape.panes.analysisPane, {
        x: width - controlCross - analysisCross, y: 0, w: analysisCross, h: height,
    });
    assert.deepEqual(landscape.panes.controlPane, {
        x: width - controlCross, y: 0, w: controlCross, h: height,
    });
    assert.deepEqual(landscape.panes.fitRect, {
        x: fitLeft, y: 0, w: Math.max(1, fitRight - fitLeft), h: height,
    });
    assert.equal(landscape.exif.variant, "bare");
    assert.deepEqual(landscape.exif.frame, {
        x: width - controlCross, y: stackTop, w: button, h: exifRowHeight,
    });
    assert.equal(landscape.exif.items.length, exifCount);
    assert.equal(landscape.control.slots.exif.w, button);
    assert.equal(landscape.exif.items[0].w, button);
    const ratingY = stackTop + exifLength + stackSpacing;
    const commandY = ratingY + ratingLength + stackSpacing;
    assert.equal(landscape.control.slots.exif.x + landscape.control.slots.exif.w / 2,
        landscape.control.slots.command.x + commandSize / 2, "横屏 EXIF 容器未与命令列同轴");
    assert.equal(landscape.panes.controlPane.w, button + rowInset);
    const { children: landscapeChildren, ...landscapeSlot } = landscape.control.slots.rating;
    assert.deepEqual(landscapeSlot, {
        x: width - controlCross,
        y: ratingY,
        w: button,
        h: ratingLength,
        compact: true,
        visual: { x: width - controlCross, y: ratingY, w: button, h: ratingLength },
    });
    assert.equal(landscapeChildren.length, 6);
    assert.deepEqual(landscape.control.slots.command, {
        x: width - controlCross, y: commandY, w: button, h: commandLength,
    });
    assert.deepEqual(
        landscape.control.slots.commandSegments.map((segment) => segment.y),
        Array.from({ length: scene.phoneCommandCount }, (_, index) => commandY + index * commandSize),
    );
    assert.deepEqual(landscape.nodes["control.command"], [width - controlCross, commandY, button, commandLength]);
    assert.equal(landscape.materials[0].kind, "side");

    const mirrored = layout({
        layoutMode: "phone",
        width,
        height,
        safeArea: { right: notchInset },
        showAnalysis: true,
    });
    assert.deepEqual(mirrored.panes.sideColumn, {
        x: width - side.sideWidth, y: 0, w: side.sideWidth, h: height,
    });
    assert.deepEqual(mirrored.filter.composite, {
        x: width - side.contentTrailing, y: filterY, w: button * 2, h: button,
    });
    assert.deepEqual(mirrored.panes.controlPane, { x: 0, y: 0, w: controlCross, h: height });
    assert.deepEqual(mirrored.panes.analysisPane, { x: controlCross, y: 0, w: analysisCross, h: height });
    assert.deepEqual(mirrored.panes.fitRect, {
        x: toolWidth + divider, y: 0, w: Math.max(1, width - side.sideWidth - (toolWidth + divider)), h: height,
    });
    assert.deepEqual(mirrored.panes.topRow, {
        x: width - side.sideWidth, y: filterY, w: side.sideWidth, h: button,
    });
    assert.deepEqual(mirrored.film.items[0], {
        x: side.sideWidth - side.contentTrailing, y: filmLead, w: smallW, h: smallH,
    });
    const mirroredOrigin = rowInset;
    const { children: mirroredChildren, ...mirroredSlot } = mirrored.control.slots.rating;
    assert.deepEqual(mirroredSlot, {
        x: mirroredOrigin,
        y: ratingY,
        w: button,
        h: ratingLength,
        compact: true,
        visual: { x: mirroredOrigin, y: ratingY, w: button, h: ratingLength },
    });
    assert.equal(mirroredChildren.length, 6);
    assert.deepEqual(mirrored.control.slots.command, {
        x: mirroredOrigin, y: commandY, w: button, h: commandLength,
    });
    assert.deepEqual(mirrored.exif.frame, {
        x: mirroredOrigin, y: stackTop, w: button, h: exifRowHeight,
    });
    assert.equal(mirrored.exif.frame.x + mirrored.exif.frame.w / 2,
        mirrored.control.slots.command.x + commandSize / 2, "镜像后 EXIF 容器未与命令列同轴");
    assert.deepEqual(mirrored.nodes["control.command"], [mirroredOrigin, commandY, button, commandLength]);
    assert.equal(mirrored.analysis.tiles[0].y, landscape.analysis.tiles[0].y,
        "镜像后分析瓦片主轴起点改变");
    assert.equal(landscape.analysis.tiles[0].x, rowInset, "非镜像分析瓦片未贴朝主图内边距");
    assert.equal(mirrored.analysis.tiles[0].x, t("shell.toolRegion.spacing"), "镜像后接缝未换到控制栏一侧");
});

test("FILM-04：纵向胶片栏的顶/底渐糊帧与竖向滚动条停靠线", () => {
    const width = 844;
    const height = 390;
    const landscape = layout({
        layoutMode: "phone", width, height,
        safeArea: { left: 59 }, showAnalysis: true,
    });
    const film = landscape.film;
    const scrollbar = (layoutValue, filmValue) => filmScrollbarRect({
        axis: "y",
        scroll: filmValue.scroll,
        layout: layoutValue,
        film: filmValue,
        inset: t("scrollbar.inset"),
        thickness: t("scrollbar.thickness"),
        margin: t("scrollbar.margin"),
    });

    assert.deepEqual(filmEdgeBlurFrames(landscape, true, film), {
        top: { x: 0, y: 0, w: film.scroll.w, h: film.lead },
        bottom: { x: 0, y: film.scroll.h - film.trail, w: film.scroll.w, h: film.trail },
    });
    assert.deepEqual(filmEdgeBlurFrames(landscape, false, film), { top: null, bottom: null });
    assert.deepEqual(scrollbar(landscape, film), {
        x: film.scroll.w - t("scrollbar.thickness") - t("scrollbar.margin"),
        y: film.lead,
        w: t("scrollbar.thickness"),
        h: film.scroll.h - film.lead - film.trail,
    });

    const noNav = layout({
        layoutMode: "phone", width, height,
        safeArea: { left: 59 }, showAnalysis: true, showNavigation: false,
    });
    assert.equal(noNav.film.trail, rowInset);
    assert.equal(filmEdgeBlurFrames(noNav, true, noNav.film).bottom, null);
    assert.deepEqual(scrollbar(noNav, noNav.film), {
        x: noNav.film.scroll.w - t("scrollbar.thickness") - t("scrollbar.margin"),
        y: noNav.film.lead,
        w: t("scrollbar.thickness"),
        h: noNav.film.scroll.h - noNav.film.lead - t("scrollbar.inset"),
    });

    const col = layout();
    assert.deepEqual(filmEdgeBlurFrames(col, true, col.film).top,
        { x: 0, y: 0, w: col.film.scroll.w, h: col.film.lead });
    assert.equal(filmEdgeBlurFrames(col, true, col.film).bottom, null);
    assert.equal(scrollbar(col, col.film).y, col.film.lead);
    assert.equal(scrollbar(col, col.film).h,
        col.film.scroll.h - col.film.lead - t("scrollbar.inset"));

    const row = layout({ layoutMode: "row" });
    assert.deepEqual(filmEdgeBlurFrames(row, true, row.film), { top: null, bottom: null });
    assert.equal(scrollbar(row, row.film).y, row.film.scroll.y + t("scrollbar.inset"));
});

test("SHELL-12：竖屏顶部/底部材质只在对应栏出现时存在", () => {
    const base = {
        layoutMode: "phone", width: 390, height: 844,
        safeArea: { top: 59, bottom: 34 },
    };
    assert.deepEqual(layout({ ...base, showAnalysis: false }).materials.map((entry) => entry.kind), ["bottom"]);
    assert.deepEqual(layout({ ...base, showAnalysis: true }).materials.map((entry) => entry.kind), ["top", "bottom"]);
    assert.deepEqual(layout({ ...base, showAnalysis: true, showFilmbar: false }).materials.map((entry) => entry.kind), ["top"]);
    assert.deepEqual(layout({ ...base, showAnalysis: false, showFilmbar: false }).materials, []);
});

test("STATE-03：药丸可见时提示条整体上移，底距由药丸底距、高与叠放间距组成", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const textHeight = 14;
    const textWidth = 200;
    const paddingY = t("status.toast.paddingY");
    const paddingX = t("status.toast.paddingX");
    const stackedBottom = t("image.busy.bottomOffset") + t("image.busy.height") + t("status.toast.stackGap");
    const stackedWidth = Math.min(t("status.toast.maxWidth"), textWidth + paddingX * 2, pane.w);
    const stacked = layout().overlays.toastFrame(pane, textWidth, textHeight, true);
    assert.equal(stacked.h, textHeight + paddingY * 2);
    assert.equal(pane.y + pane.h - (stacked.y + stacked.h), stackedBottom);
    assert.equal(stacked.x, pane.x + (pane.w - stackedWidth) / 2);
    const alone = layout().overlays.toastFrame(pane, textWidth, textHeight, false);
    assert.equal(pane.y + pane.h - (alone.y + alone.h), t("status.toast.bottomMargin"));
    const clipped = layout().overlays.toastFrame(pane, 900, textHeight, false);
    assert.equal(clipped.w, t("status.toast.maxWidth"));
});

test("STATE-05：文件夹不可用状态条贴底，提示条叠放在状态条之上", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const overlays = layout().overlays;
    const paddingY = t("status.toast.paddingY");
    const paddingX = t("status.toast.paddingX");
    const bottomMargin = t("status.toast.bottomMargin");
    const stackGap = t("status.toast.stackGap");
    const noticeTextH = 16;
    const noticeContentW = 180;
    const stackedBottom = t("image.busy.bottomOffset") + t("image.busy.height") + stackGap;
    const notice = overlays.folderNoticeFrame(pane, noticeContentW, noticeTextH, false);
    assert.equal(pane.y + pane.h - (notice.y + notice.h), bottomMargin);
    assert.equal(notice.h, noticeTextH + paddingY * 2);
    assert.equal(notice.w, noticeContentW + paddingX * 2);

    const toast = overlays.toastFrame(pane, 200, 14, false, notice.h + stackGap);
    assert.equal(pane.y + pane.h - (toast.y + toast.h), bottomMargin + notice.h + stackGap);
    assert.ok(toast.y + toast.h <= notice.y, "提示条没有叠放在状态条之上");

    const abovePill = overlays.folderNoticeFrame(pane, noticeContentW, noticeTextH, true);
    assert.equal(pane.y + pane.h - (abovePill.y + abovePill.h), stackedBottom);
    const toastAbovePill = overlays.toastFrame(pane, 200, 14, true, abovePill.h + stackGap);
    assert.equal(pane.y + pane.h - (toastAbovePill.y + toastAbovePill.h), stackedBottom + abovePill.h + stackGap);
});

test("IMAGE-06：导航图贴适应区右下角，宿主等于缩略图且百分比叠在内部底部", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const navLong = t("nav.longEdge");
    const navMargin = t("nav.margin");
    const nav = layout().overlays.navigatorFrame(pane, 300, 200);
    const navThumbH = navLong * 200 / 300;
    assert.equal(nav.thumb.w, navLong);
    assert.equal(nav.thumb.h, navThumbH);
    assert.equal(nav.w, navLong);
    assert.equal(nav.h, navThumbH);
    assert.equal(pane.x + pane.w - (nav.x + nav.w), navMargin);
    assert.equal(pane.y + pane.h - (nav.y + nav.h), navMargin);
    assert.equal(nav.label.h, t("nav.label.height"));
    assert.equal(nav.label.x - nav.x, t("nav.percent.horizontalInset"));
    assert.equal(nav.label.w, navLong - t("nav.percent.horizontalInset") * 2);
    assert.equal(nav.thumb.y + nav.thumb.h - (nav.label.y + nav.label.h), t("nav.percent.bottomInset"));
    const portrait = layout().overlays.navigatorFrame(pane, 100, 300);
    assert.equal(portrait.thumb.h, navLong);
    assert.equal(portrait.thumb.w, navLong * 100 / 300);

    const compactLong = t("nav.compact.longEdge");
    const compact = layout({ width: 390, height: 844, layoutMode: "auto" }).overlays.navigatorFrame(pane, 300, 200);
    assert.equal(compact.thumb.w, compactLong);
    assert.ok(Math.abs(compact.thumb.h - compactLong * 2 / 3) < 1e-9, `紧凑缩略图高 ${compact.thumb.h}`);
    assert.equal(compact.w, compact.thumb.w);
    assert.equal(compact.h, compact.thumb.h);
    assert.equal(pane.x + pane.w - (compact.x + compact.w), navMargin);
    assert.equal(pane.y + pane.h - (compact.y + compact.h), navMargin);
    assert.equal(compact.label.h, t("nav.compact.label.height"));
    assert.equal(compact.label.x - compact.x, t("nav.compact.percent.horizontalInset"));
    assert.equal(compact.label.w, compactLong - t("nav.compact.percent.horizontalInset") * 2);
    assert.equal(
        compact.thumb.y + compact.thumb.h - (compact.label.y + compact.label.h),
        t("nav.compact.percent.bottomInset"),
    );
});

test("IMAGE-07：计算中药丸居中贴底", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const pill = layout().overlays.busyPillFrame(pane);
    assert.deepEqual(pill, {
        x: pane.x + (pane.w - t("image.busy.width")) / 2,
        y: pane.y + pane.h - t("image.busy.bottomOffset") - t("image.busy.height"),
        w: t("image.busy.width"),
        h: t("image.busy.height"),
    });
});

test("IMAGE-10：首屏两行按行盒与间距令牌整体居中", () => {
    const pane = { x: 0, y: 0, w: 1200, h: 850 };
    const hint = layout().overlays.hintFrames(pane);
    assert.equal(hint.title.w, t("image.hint.maxWidth"));
    assert.equal(hint.title.x, (pane.w - t("image.hint.maxWidth")) / 2);
    assert.equal(hint.title.h, t("image.hint.title.lineHeight"));
    assert.equal(hint.detail.y - hint.title.y - hint.title.h, t("image.hint.rowGap"));
    assert.equal(hint.detail.h, t("image.hint.detail.lineHeight"));
    assert.equal((hint.title.y + hint.detail.y + hint.detail.h) / 2, pane.h / 2);
});

test("FILM-02/05：大档内容长度、卡片节点与小档几何", () => {
    const padLeft = t("film.list.padLeft");
    const padTop = t("film.list.padTop");
    const padBottom = t("film.list.padBottom");
    const thumbInset = t("film.card.thumb.inset");
    const thumbSize = t("film.thumb.size");
    const starSize = t("film.card.star.size");
    const badgeSize = t("film.card.badge.size");
    const badgeInset = t("film.card.badge.inset");
    assert.equal(
        filmContentLength(t, 12, "y", "large", columnBarHeight, padBottom),
        columnBarHeight + 12 * cardH + 11 * cardGap + padBottom,
    );
    assert.equal(
        filmContentLength(t, 12, "x", "large"),
        padLeft + 12 * cardW + 11 * cardGap + t("film.list.padRight"),
    );
    assert.deepEqual(filmItemFrame(t, 0, 12, "y", 800, "large", columnBarHeight, padBottom), {
        x: padLeft, y: columnBarHeight, w: cardW, h: cardH,
    });
    assert.deepEqual(filmItemFrame(t, 11, 12, "y", 800, "large", columnBarHeight, padBottom), {
        x: padLeft, y: columnBarHeight + 11 * cardStepY, w: cardW, h: cardH,
    });

    const large = cardFrames(t);
    const nameX = (cardW - t("film.card.name.width")) / 2;
    const dateX = (cardW - t("film.card.secondLine.width")) / 2;
    assert.deepEqual(large.root, { x: 0, y: 0, w: cardW, h: cardH });
    assert.deepEqual(large.surface, { x: 0, y: 0, w: cardW, h: cardH });
    assert.deepEqual(large.image, { x: thumbInset, y: thumbInset, w: thumbSize, h: thumbSize });
    assert.deepEqual(large.name, {
        x: nameX, y: t("film.card.name.y"), w: t("film.card.name.width"), h: t("film.card.name.height"),
    });
    assert.deepEqual(large.date, {
        x: dateX,
        y: t("film.card.secondLine.y"),
        w: t("film.card.secondLine.width"),
        h: t("film.card.secondLine.height"),
    });
    assert.deepEqual(large.shake, {
        x: thumbInset + thumbSize - badgeSize - badgeInset,
        y: thumbInset + badgeInset,
        w: badgeSize,
        h: badgeSize,
    });
    const starStart = (cardW - starSize * 6) / 2;
    assert.deepEqual(large.stars[5], {
        x: starStart + 5 * starSize, y: t("film.card.star.y"), w: starSize, h: starSize,
    });

    const small = cardFrames(t, "small");
    const smallThumbInset = t("film.card.small.thumb.inset");
    const smallThumbSize = t("film.card.small.thumb.size");
    const smallBadgeHeight = t("film.card.small.badge.height");
    const smallBadgeInset = t("film.card.small.badge.inset");
    const shakeDot = t("film.card.small.shakeDot.size");
    const shakeDotInset = t("film.card.small.shakeDot.inset");
    assert.deepEqual(small.root, { x: 0, y: 0, w: smallW, h: smallH });
    assert.deepEqual(small.surface, { x: 0, y: 0, w: smallW, h: smallH });
    assert.deepEqual(small.image, {
        x: smallThumbInset, y: smallThumbInset, w: smallThumbSize, h: smallThumbSize,
    });
    assert.deepEqual(small.name, {
        x: (smallW - t("film.card.small.name.width")) / 2,
        y: t("film.card.small.name.y"),
        w: t("film.card.small.name.width"),
        h: t("film.card.small.name.height"),
    });
    assert.equal(small.badge.h, smallBadgeHeight);
    assert.equal(
        small.badge.y,
        smallThumbInset + smallThumbSize - smallBadgeHeight - smallBadgeInset,
    );
    // FILM-05：小档冲突时警示三角直接替换金星，正星冲突与无冲突同宽，0 星无冲突宽为 0。
    const badgeEmpty = smallBadgeFrame(small, t, { rating: 0, conflict: false });
    const badgeZeroConflict = smallBadgeFrame(small, t, { rating: 0, conflict: true });
    const badgeRated = smallBadgeFrame(small, t, { rating: 5, conflict: false });
    const badgeRatedConflict = smallBadgeFrame(small, t, { rating: 5, conflict: true });
    assert.equal(badgeEmpty.w, 0);
    assert.ok(badgeZeroConflict.w >= smallBadgeHeight);
    assert.deepEqual(badgeRatedConflict, badgeRated);
    assert.deepEqual(small.shake, {
        x: smallThumbInset + smallThumbSize - shakeDot - shakeDotInset,
        y: smallThumbInset + shakeDotInset,
        w: shakeDot,
        h: shakeDot,
    });
    assert.equal(small.date, null);
    assert.deepEqual(small.stars, []);

    const film = layout().film;
    assert.equal(film.lead, columnBarHeight);
    assert.equal(film.contentLength, columnBarHeight + 12 * cardH + 11 * cardGap + padBottom);
    assert.equal(filmCenterOffset(film, 11, scene.height, t), Math.max(0, film.contentLength - scene.height));
    assert.deepEqual(film.cards[11].nodes["card11.root"], [
        padLeft, columnBarHeight + 11 * cardStepY, cardW, cardH,
    ]);

    // FILM-02：横向内容长度只在卡片之间计入间距，末尾不追加一份。
    const rowFilm = layout({ layoutMode: "row" }).film;
    const rowLength = padLeft + 12 * cardW + 11 * cardGap + t("film.list.padRight");
    const rowSlack = Math.max(0, scene.width - rowLength);
    assert.equal(rowFilm.contentLength, rowLength);
    assert.deepEqual(rowFilm.items[0], {
        x: padLeft + rowSlack / 2, y: padTop, w: cardW, h: cardH,
    });
});

test("RATING-04：来源浮窗宽度、条目高度与内边距由令牌推导", () => {
    const metrics = ratingSourcesMetrics(t);
    const starSize = t("popup.ratingSources.slot");
    const entryPadding = t("popup.ratingSources.entryPadding");
    const entryWidth = starSize * 6 + entryPadding * 2;
    assert.equal(metrics.starSize, starSize);
    assert.equal(metrics.entryWidth, entryWidth);
    assert.equal(metrics.contentWidth, entryWidth + t("popup.padding") * 2);
    assert.equal(metrics.shortEntryHeight,
        entryPadding * 2 + metrics.infoHeight + t("popup.ratingSources.labelGap") + starSize);
    assert.equal(ratingSourcesHeight(t, [false, false]),
        t("popup.padding") * 2 + 2 * metrics.shortEntryHeight + t("popup.ratingSources.entrySpacing"));
});

test("RATING-04：卡片默认向下、空间不足向上；控制栏横向上、竖向左", () => {
    const host = { width: 1200, height: 850 };
    const height = ratingSourcesHeight(t, [false, false]);
    const starSize = t("film.card.star.size");
    const cardTop = {
        x: (cardW - starSize * 6) / 2,
        y: t("film.card.star.y"),
        w: starSize,
        h: starSize,
    };
    assert.equal(resolveRatingSourcesDirection({ mode: "card", anchor: cardTop, host, height, t }).direction, "down");
    assert.equal(resolveRatingSourcesDirection({
        mode: "control", axis: "horizontal", anchor: cardTop, host, height, t,
    }).direction, "up");
    assert.equal(resolveRatingSourcesDirection({
        mode: "control", axis: "vertical", anchor: cardTop, host, height, t, direction: "right",
    }).direction, "right");
    const anchor = { x: 500, y: 300, w: 30, h: 30 };
    const gap = t("popup.ratingSources.arrowMargin");
    assert.deepEqual(placeRatingSources({
        anchor, host, width: ratingSourcesMetrics(t).contentWidth + 2, height: 100, direction: "right", gap,
    }), {
        x: anchor.x + anchor.w + gap,
        y: anchor.y + anchor.h / 2 - 100 / 2,
    });
});

test("RATING-04c：控制栏浮窗方向只由当前形态/刘海侧决定", () => {
    const phonePortrait = { form: "phone", orientation: "portrait", safe: { notchSide: "left" } };
    const phoneLeft = { form: "phone", orientation: "landscape", safe: { notchSide: "left" } };
    const phoneRight = { form: "phone", orientation: "landscape", safe: { notchSide: "right" } };
    assert.equal(controlRatingPopoverDirection(phonePortrait), "up");
    assert.equal(controlRatingPopoverDirection(phoneLeft), "left");
    assert.equal(controlRatingPopoverDirection(phoneRight), "right");
    assert.equal(controlRatingPopoverDirection({ form: "wide", control: { axis: "horizontal" } }), "up");
    assert.equal(controlRatingPopoverDirection({ form: "wide", control: { axis: "vertical" } }), "left");
});

test("FILM-05：手机选档扣掉手机形态两端内边距后按大/小档步长判断", () => {
    const portraitThreshold = rowInset * 2 + 5 * (cardW + cardGap);
    const portraitSmall = layout({ layoutMode: "phone", width: portraitThreshold - 1, height: 900 });
    assert.equal(portraitSmall.film.tier, "small");
    const portraitLarge = layout({ layoutMode: "phone", width: portraitThreshold, height: 900 });
    assert.equal(portraitLarge.film.tier, "large", "达到阈值宽后正好容纳 5 张大档步长卡片");
    const landscapeThreshold = rowInset * 2 + 5 * (cardH + cardGap);
    const landscapeSmall = layout({ layoutMode: "phone", width: 844, height: landscapeThreshold - 1, safeArea: { left: 59 } });
    assert.equal(landscapeSmall.film.tier, "small");
    const landscapeLarge = layout({ layoutMode: "phone", width: 844, height: landscapeThreshold, safeArea: { left: 59 } });
    assert.equal(landscapeLarge.film.tier, "large", "达到阈值高后正好容纳 5 张大档步长卡片");
});

test("SHELL-12：宽形态行布局文件栏背景从窗口顶边铺到内容末端", () => {
    const top = 24;
    const row = layout({ layoutMode: "row", safeArea: { top, bottom: 0, left: 0, right: 0 } });
    const rowFileHeight = row.filterBandHeight + filmBandHeight;
    assert.deepEqual(row.panes.filePane, { x: 0, y: top, w: scene.width, h: rowFileHeight });
    assert.deepEqual(row.materials.find((entry) => entry.kind === "file"), {
        kind: "file",
        frame: { x: 0, y: 0, w: scene.width, h: top + rowFileHeight },
    });
    const fitY = top + rowFileHeight + divider;
    assert.deepEqual(row.panes.fitRect, {
        x: 0,
        y: fitY,
        w: scene.width,
        h: scene.height - wideControlCross - divider - fitY,
    });
});

test("TOOLBAR-03：宽形态评分恒为展开态，空间不足由溢出吸收", () => {
    const ratingLength = ratingMainLength(t);
    const narrow = computeControlBar({ axis: "horizontal", mainSize: 200, exifCount: 0, showRating: true, commandCount: 0 }, t);
    const rating = narrow.groups[0];
    assert.equal(rating.w, ratingLength);
    assert.equal(rating.h, button);
    assert.equal(rating.compact, false);
    assert.equal(rating.children.length, 6);
    assert.equal(narrow.overflow, true);

    const expanded = computeControlBar({ axis: "horizontal", mainSize: 1200, exifCount: 0, showRating: true, commandCount: 0 }, t);
    assert.equal(expanded.groups[0].w, ratingLength);
    assert.deepEqual(expanded.groups[0].children[0], {
        kind: "rating",
        index: 0,
        x: t("rating.control.endInset"),
        y: 0,
        w: t("rating.control.slot"),
        h: button,
    });
    const vertical = computeControlBar({ axis: "vertical", mainSize: 850, exifCount: 0, showRating: true, commandCount: 0 }, t);
    assert.deepEqual(vertical.groups[0].children[0], {
        kind: "rating",
        index: 0,
        x: 0,
        y: t("rating.control.endInset") + 5 * t("rating.control.slot"),
        w: button,
        h: t("rating.control.slot"),
    });
});

test("TOOLBAR-05：竖排 EXIF 无衬底与按钮同宽，横排取项目宽与按钮高衬底块", () => {
    const itemHeight = t("toolbar.exif.item.height");
    const itemWidth = t("toolbar.exif.item.width");
    const itemSpacing = t("toolbar.exif.item.spacing");
    const exifLength = 4 * itemHeight + 3 * itemSpacing;
    const vertical = computeControlBar({ axis: "vertical", mainSize: 850, exifCount: 4, showRating: false, commandCount: 0 }, t);
    assert.deepEqual(vertical.groups[0], {
        kind: "exif",
        index: 0,
        length: exifLength,
        cross: button,
        compact: false,
        x: toolbarPadding,
        y: Math.max(toolbarPadding, (scene.height - exifLength) / 2),
        w: button,
        h: exifLength,
        children: vertical.groups[0].children,
    });
    assert.deepEqual(vertical.groups[0].children[3], {
        kind: "exif",
        index: 3,
        x: 0,
        y: 3 * (itemHeight + itemSpacing),
        w: button,
        h: itemHeight,
    });
    assert.equal(vertical.document.w, button + toolbarPadding * 2);

    const horizontal = computeControlBar({ axis: "horizontal", mainSize: 700, exifCount: 4, showRating: false, commandCount: 0 }, t);
    assert.equal(horizontal.groups[0].h, button);
    assert.equal(horizontal.groups[0].children[0].h, button);
    assert.equal(horizontal.groups[0].children[0].x, t("toolbar.exif.padding"));
    assert.equal(horizontal.groups[0].children[0].w, itemWidth);
});

test("SHELL-08/10：竖屏适应区与底行使用左右安全区，底距压入 home indicator", () => {
    const width = 390;
    const height = 844;
    const safe = { top: 59, right: 30, bottom: 0, left: 20 };
    const phone = layout({
        layoutMode: "phone",
        width,
        height,
        safeArea: safe,
        showAnalysis: false,
    });
    const controlLeft = safe.left + edgeMargin;
    const controlRight = safe.right + edgeMargin;
    const bottomInset = Math.max(
        safe.bottom - rowInset,
        Math.min(controlLeft, width - controlRight),
        rowInset,
    );
    const bottomRowY = height - bottomInset - button;
    const topRowY = Math.max(safe.top, rowInset);
    const fitTop = topRowY + button + rowInset;
    const filmBand = smallH + rowInset * 2;
    const filmY = bottomRowY - filmBand;
    const commandSize = t("shell.phone.command.size");
    const commandLength = scene.phoneCommandCount * commandSize;
    const commandX = width - controlRight - commandLength;
    const ratingStart = controlLeft + button * 2 + groupGap;
    assert.deepEqual(phone.panes.fitRect, {
        x: safe.left, y: fitTop, w: width - safe.left - safe.right, h: filmY - fitTop,
    });
    assert.deepEqual(phone.filter.entry, { x: controlLeft, y: topRowY, w: button, h: button });
    assert.deepEqual(phone.filter.more, {
        x: width - controlRight - button, y: topRowY, w: button, h: button,
    });
    assert.deepEqual(phone.control.slots.previous, { x: controlLeft, y: 0, w: button, h: button });
    assert.deepEqual(phone.control.slots.command, { x: commandX, y: 0, w: commandLength, h: button });
    assert.equal(phone.control.slots.rating.x, ratingStart);
    assert.equal(phone.control.slots.rating.w, commandX - groupGap - ratingStart);
    assert.equal(phone.panes.bottomRow.y, bottomRowY);
});

test("SHELL-09：横屏关闭评分释放 rating 保留位，EXIF 整项裁剪，极矮窗口不重叠", () => {
    const width = 844;
    const height = 390;
    const safe = { left: 59 };
    const buttonSize = button;
    const rowInsetLocal = rowInset;
    const side = (() => {
        const filmBand = smallW + rowInsetLocal * 2;
        const filmTrailing = Math.max(0, safe.left - rowInsetLocal) + filmBand - rowInsetLocal;
        const contentTrailing = Math.max(filmTrailing, rowInsetLocal + buttonSize * 2);
        return { sideWidth: contentTrailing + rowInsetLocal, contentTrailing };
    })();
    const analysisCross = (h) => {
        const tile = Math.floor((h - rowInsetLocal * 2 - t("analysis.tile.spacing") * 5) / 6);
        return tile + rowInsetLocal * 2;
    };
    const controlCrossBase = buttonSize + rowInsetLocal;
    const exifItemHeight = t("toolbar.exif.item.height");
    const exifItemSpacing = t("toolbar.exif.item.spacing");
    const commandSize = t("shell.phone.command.size");
    const commandLength = scene.phoneCommandCount * commandSize;
    const commandX = width - controlCrossBase;
    const stackSpacing = toolbarGroupSpacing;

    const noRating = layout({
        layoutMode: "phone", width, height,
        safeArea: safe, showAnalysis: true, showRating: false,
    });
    const noRatingInner = height - rowInsetLocal * 2;
    const noRatingExifLength = 4 * exifItemHeight + 3 * exifItemSpacing;
    const noRatingTotal = noRatingExifLength + commandLength + stackSpacing;
    const noRatingTop = rowInsetLocal + Math.max(0, (noRatingInner - noRatingTotal) / 2);
    assert.equal(noRating.control.slots.rating, undefined);
    assert.deepEqual(noRating.control.slots.exif, {
        x: commandX,
        y: noRatingTop,
        w: buttonSize,
        h: noRatingExifLength,
        items: noRating.control.slots.exif.items,
    });
    assert.deepEqual(noRating.control.slots.command, {
        x: commandX, y: noRatingTop + noRatingExifLength + stackSpacing, w: buttonSize, h: commandLength,
    });

    const shortHeight = 250;
    const noRatingShortInner = shortHeight - rowInsetLocal * 2;
    const noRatingShortBudget = noRatingShortInner - commandLength - stackSpacing;
    const noRatingShortVisible = Math.min(
        4,
        Math.floor((noRatingShortBudget + exifItemSpacing) / (exifItemHeight + exifItemSpacing)),
    );
    const noRatingShortExifLength = noRatingShortVisible * exifItemHeight
        + (noRatingShortVisible - 1) * exifItemSpacing;
    const noRatingShortTotal = noRatingShortExifLength + commandLength + stackSpacing;
    const noRatingShortTop = rowInsetLocal + Math.max(0, (noRatingShortInner - noRatingShortTotal) / 2);
    const noRatingShort = layout({
        layoutMode: "phone", width, height: shortHeight,
        safeArea: safe, showAnalysis: true, showRating: false,
    });
    assert.equal(noRatingShort.control.slots.exif.items.length, noRatingShortVisible,
        "关闭评分后 EXIF 未获得释放的空间");
    assert.deepEqual(noRatingShort.control.slots.command, {
        x: commandX,
        y: noRatingShortTop + noRatingShortExifLength + stackSpacing,
        w: buttonSize,
        h: commandLength,
    });

    const short = layout({
        layoutMode: "phone", width, height: shortHeight,
        safeArea: safe, showAnalysis: true,
    });
    assert.equal(short.exif.visible, false);
    const shortInner = shortHeight - rowInsetLocal * 2;
    const shortBaseGroups = 2;
    const shortRatingAvailable = shortInner - commandLength - stackSpacing * (shortBaseGroups - 1);
    const shortRatingLength = Math.min(ratingMainLength(t), Math.max(0, shortRatingAvailable));
    const shortStackTop = rowInsetLocal + Math.max(
        0,
        (shortInner - (shortRatingLength + commandLength + stackSpacing)) / 2,
    );
    const shortCommandY = shortStackTop + shortRatingLength + stackSpacing;
    const { children: shortChildren, ...shortSlot } = short.control.slots.rating;
    assert.deepEqual(shortSlot, {
        x: commandX,
        y: shortStackTop,
        w: buttonSize,
        h: shortRatingLength,
        compact: true,
        visual: { x: commandX, y: shortStackTop, w: buttonSize, h: shortRatingLength },
    });
    assert.equal(shortChildren.length, 6);
    assert.deepEqual(short.control.slots.command, {
        x: commandX, y: shortCommandY, w: buttonSize, h: commandLength,
    });
    assert.ok(short.control.slots.rating.y + short.control.slots.rating.h
        <= short.control.slots.command.y, "评分槽与命令槽重叠");

    const controlOff = layout({
        layoutMode: "phone", width, height,
        safeArea: safe, showAnalysis: true, showControlbar: false,
    });
    const navY = height - rowInsetLocal - buttonSize;
    const filterX = side.contentTrailing - buttonSize * 2;
    assert.deepEqual(Object.keys(controlOff.control.slots).sort(), ["next", "previous"]);
    assert.deepEqual(controlOff.control.slots.previous, { x: filterX, y: navY, w: buttonSize, h: buttonSize });
    assert.deepEqual(controlOff.control.slots.next, {
        x: filterX + buttonSize, y: navY, w: buttonSize, h: buttonSize,
    });
    const controlOffMirror = layout({
        layoutMode: "phone", width, height,
        safeArea: { right: 59 }, showAnalysis: true, showControlbar: false,
    });
    const mirrorFilterX = width - side.contentTrailing;
    assert.deepEqual(controlOffMirror.control.slots.previous, {
        x: mirrorFilterX, y: navY, w: buttonSize, h: buttonSize,
    });
    assert.deepEqual(controlOffMirror.control.slots.next, {
        x: mirrorFilterX + buttonSize, y: navY, w: buttonSize, h: buttonSize,
    });

    const tinyHeight = 120;
    const tiny = layout({
        layoutMode: "phone", width, height: tinyHeight,
        safeArea: safe, showAnalysis: true,
    });
    const tinyInner = tinyHeight - rowInsetLocal * 2;
    const tinyTotal = commandLength + stackSpacing;
    const tinyStackTop = rowInsetLocal + Math.max(0, (tinyInner - tinyTotal) / 2);
    const { rating, command, commandSegments } = tiny.control.slots;
    assert.equal(rating.h, 0);
    assert.equal(rating.compact, true);
    assert.equal(rating.y, tinyStackTop);
    assert.ok(rating.y + rating.h <= command.y, "评分槽与命令槽重叠");
    assert.deepEqual(
        commandSegments.map((segment) => segment.y - command.y),
        Array.from({ length: scene.phoneCommandCount }, (_, index) => index * commandSize),
        "命令段之间出现组距或未从上到下排列",
    );
});

test("FILTER-07/TOOLBAR-05@mac：mac 配置档只在列布局首控件让位与窗口装饰上与默认档不同", () => {
    const capsuleX = (filebarWidth - t("filter.control.width")) / 2;
    const leading = mac("shell.filter.leadingInset");
    const toggleY = leading + button + groupGap;
    const colBarHeight = leading + 2 * button + groupGap + filterMargin;
    const exifItemHeight = t("toolbar.exif.item.height");
    const exifItemSpacing = t("toolbar.exif.item.spacing");
    const exifLength = 4 * exifItemHeight + 3 * exifItemSpacing;
    const ratingLength = ratingMainLength(t);
    const commandLength = 6 * button + 5 * t("toolbar.command.spacing");
    const verticalTotal = exifLength + ratingLength + commandLength + toolbarGroupSpacing * 2;
    const verticalStart = Math.max(toolbarPadding, (scene.height - verticalTotal) / 2);
    const macControlCross = button + toolbarPadding * 2;
    const col = layout({}, mac, "mac");
    assert.equal(col.filter.kind, "capsule");
    assert.equal(col.filter.leadingInset, leading);
    assert.deepEqual(col.filter.composite, {
        x: capsuleX, y: leading, w: t("filter.control.width"), h: button,
    });
    assert.deepEqual(col.filter.control, {
        x: capsuleX, y: leading, w: t("filter.control.width"), h: button,
    });
    assert.deepEqual(col.filter.entry, {
        x: capsuleX, y: leading, w: t("filter.control.width"), h: button,
    });
    assert.deepEqual(col.filter.controls, {});
    assert.deepEqual(col.filter.toggle, {
        x: capsuleX, y: toggleY, w: t("filter.control.width"), h: button,
    });
    assert.equal(col.filter.bar.h, colBarHeight);
    assert.equal(col.film.lead, colBarHeight);
    assert.equal(col.exif.variant, "bare");
    assert.deepEqual(col.exif.frame, {
        x: toolbarPadding, y: verticalStart, w: button, h: exifLength,
    });
    assert.deepEqual(col.exif.origin, { x: scene.width - macControlCross, y: 0 });
    assert.deepEqual(col.nodes["exif.block"], [
        scene.width - macControlCross + toolbarPadding, verticalStart, button, exifLength,
    ]);
    assert.deepEqual(col.exif.items[0], {
        kind: "exif", index: 0, x: 0, y: 0, w: button, h: exifItemHeight,
    });
    assert.deepEqual(col.control.document, {
        x: 0, y: 0, w: macControlCross, h: scene.height,
    });

    // FILTER-07：列布局恒为 filter.control.width × shell.glass.button.size 单胶囊，段宽覆盖不改变形态。
    const colCapsule = layout({ filterSegmentWidth: 28 }, mac, "mac");
    assert.equal(colCapsule.filter.kind, "capsule");
    assert.deepEqual(colCapsule.filter.entry, {
        x: capsuleX, y: leading, w: t("filter.control.width"), h: button,
    });
    assert.deepEqual(colCapsule.filter.controls, {});

    const widths = scene.filterSegmentWidths;
    const groupWidth = widths.reduce((total, value) => total + value, 0) + groupGap * 2;
    const toggleWidth = t("filter.toggle.width");
    const rowStart = (scene.width - groupWidth - groupGap - toggleWidth) / 2;
    const row = layout({ layoutMode: "row" }, mac, "mac");
    assert.equal(row.filter.kind, "segments");
    assert.deepEqual(row.filter.controls.sort, { x: rowStart, y: filterMargin, w: widths[0], h: rowHeight });
    assert.deepEqual(row.filter.controls.order, {
        x: rowStart + widths[0] + groupGap, y: filterMargin, w: widths[1], h: rowHeight,
    });
    assert.deepEqual(row.filter.controls.rating, {
        x: rowStart + widths[0] + widths[1] + groupGap * 2, y: filterMargin, w: widths[2], h: rowHeight,
    });
    assert.deepEqual(row.filter.toggle, {
        x: rowStart + groupWidth + groupGap, y: filterMargin, w: toggleWidth, h: rowHeight,
    });
    assert.equal(row.filter.bar.h, rowFilterBand);
    assert.equal(row.film.scroll.y, rowFilterBand);
    assert.equal(row.exif.variant, "block");

    const narrowWidth = 360;
    const capsuleStart = Math.max(
        filterMargin,
        (narrowWidth - widths[2] - groupGap - toggleWidth) / 2,
    );
    const capsule = layout({ layoutMode: "row", width: narrowWidth, height: 800 }, mac, "mac");
    assert.equal(capsule.filter.kind, "capsule");
    assert.deepEqual(capsule.filter.entry, {
        x: capsuleStart, y: filterMargin, w: widths[2], h: rowHeight,
    });
    assert.deepEqual(capsule.filter.toggle, {
        x: capsuleStart + widths[2] + groupGap, y: filterMargin, w: toggleWidth, h: rowHeight,
    });
    assert.equal(capsule.filter.bar.h, rowFilterBand);

    const measuredWidths = [100, 87, 100];
    const measured = layout({ layoutMode: "row", filterSegmentWidths: measuredWidths }, mac, "mac");
    const measuredWidth = measuredWidths[0] + measuredWidths[1] + measuredWidths[2] + groupGap * 2;
    const measuredStart = (scene.width - measuredWidth - groupGap - toggleWidth) / 2;
    assert.deepEqual(measured.filter.control, {
        x: measuredStart, y: filterMargin, w: measuredWidth, h: rowHeight,
    });
    assert.deepEqual(measured.filter.controls.sort, {
        x: measuredStart, y: filterMargin, w: measuredWidths[0], h: rowHeight,
    });
    assert.deepEqual(measured.filter.controls.order, {
        x: measuredStart + measuredWidths[0] + groupGap,
        y: filterMargin,
        w: measuredWidths[1],
        h: rowHeight,
    });
    assert.deepEqual(measured.filter.controls.rating, {
        x: measuredStart + measuredWidths[0] + measuredWidths[1] + groupGap * 2,
        y: filterMargin,
        w: measuredWidths[2],
        h: rowHeight,
    });
    assert.deepEqual(measured.filter.toggle, {
        x: measuredStart + measuredWidth + groupGap,
        y: filterMargin,
        w: toggleWidth,
        h: rowHeight,
    });
});

test("RATING-04：来源浮窗按 edgeMargin 夹取，极小宿主退让不产生反转区间", () => {
    const host = { width: 1200, height: 850 };
    const edgeMargin = t("popup.ratingSources.edgeMargin");
    const gap = t("popup.ratingSources.arrowMargin");
    const width = ratingSourcesMetrics(t).contentWidth;
    const height = ratingSourcesHeight(t, [false, false]);
    const anchor = { x: 1100, y: 300, w: 30, h: 30 };
    assert.deepEqual(placeRatingSources({
        anchor, host, width, height, direction: "right", gap, edgeMargin,
    }), {
        x: Math.min(anchor.x + anchor.w + gap, host.width - width - edgeMargin),
        y: anchor.y + anchor.h / 2 - height / 2,
    });
    const leftAnchor = { x: 10, y: 300, w: 30, h: 30 };
    assert.deepEqual(placeRatingSources({
        anchor: leftAnchor,
        host, width, height, direction: "left", gap, edgeMargin,
    }), {
        x: edgeMargin,
        y: leftAnchor.y + leftAnchor.h / 2 - height / 2,
    });
    // 宿主比浮窗还小时可移动范围为零，贴边余量退化为 0，仍返回有限非负坐标。
    assert.deepEqual(placeRatingSources({
        anchor: { x: 20, y: 10, w: 30, h: 30 },
        host: { width: 100, height: 80 },
        width, height, direction: "up", gap, edgeMargin,
    }), { x: 0, y: 0 });
});

test("RATING-07：星级选择器六格按可用主轴收窄，面板整体夹进安全边界", () => {
    const chrome = 2 * (t("popup.padding") + t("popup.ratingSources.entryPadding"));
    const maxSlot = t("rating.popup.slot");
    const minSlot = t("rating.popup.minSlot");
    const expectedMetrics = (availableMain) => {
        const slot = Math.min(maxSlot, Math.max(minSlot, Math.floor((availableMain - chrome) / 6)));
        return { slot, chrome, main: 6 * slot + chrome, cross: slot + chrome };
    };
    const wide = ratingSelectorMetrics(390, t);
    assert.deepEqual(wide, expectedMetrics(390));
    assert.deepEqual(ratingSelectorMetrics(240, t), expectedMetrics(240));
    assert.deepEqual(ratingSelectorMetrics(200, t), expectedMetrics(200));
    assert.deepEqual(ratingSelectorMetrics(100, t), expectedMetrics(100));

    const bounds = {
        x: t("popup.ratingSources.edgeMargin"),
        y: t("popup.ratingSources.edgeMargin"),
        w: 390 - 2 * t("popup.ratingSources.edgeMargin"),
        h: 844 - 2 * t("popup.ratingSources.edgeMargin"),
    };
    const gap = t("rating.popup.gap");
    const upAnchor = { x: 180, y: 790, w: 44, h: 44 };
    assert.deepEqual(placeRatingSelector({
        anchor: upAnchor, bounds, width: wide.main, height: wide.cross, direction: "up", gap,
    }), {
        x: upAnchor.x + upAnchor.w / 2 - wide.main / 2,
        y: upAnchor.y - gap - wide.cross,
    });
    const downAnchor = { x: 180, y: 10, w: 44, h: 44 };
    assert.deepEqual(placeRatingSelector({
        anchor: downAnchor, bounds, width: wide.main, height: wide.cross, direction: "down", gap,
    }), {
        x: downAnchor.x + downAnchor.w / 2 - wide.main / 2,
        y: downAnchor.y + downAnchor.h + gap,
    });
    const leftAnchor = { x: 10, y: 400, w: 44, h: 44 };
    assert.deepEqual(placeRatingSelector({
        anchor: leftAnchor, bounds, width: wide.main, height: wide.cross, direction: "left", gap,
    }), {
        x: bounds.x,
        y: leftAnchor.y + leftAnchor.h / 2 - wide.cross / 2,
    });
});

test("RATING-07：紧凑星簇首末落在胶囊半圆圆心，步长不超过展开态格宽", () => {
    const compactMin = t("rating.compact.minLength");
    const slot = t("rating.control.slot");
    const compactStep = Math.min(slot, (compactMin - button) / 4);
    const center = (length, item, count, step, axis = "horizontal") => {
        const offset = (item - (count - 1) / 2) * step;
        return length / 2 + (axis === "vertical" ? -offset : offset);
    };
    assert.deepEqual(compactRatingGlyphCenters(compactMin, false, "horizontal", t), [1, 2, 3, 4, 5].map((value) => ({
        value,
        main: center(compactMin, value - 1, 5, compactStep),
    })));
    const conflictStep = Math.min(slot, (compactMin - button) / 5);
    assert.deepEqual(compactRatingGlyphCenters(compactMin, true, "horizontal", t), [0, 1, 2, 3, 4, 5].map((value) => ({
        value,
        main: center(compactMin, value, 6, conflictStep),
    })));
    // 展开长度：步长封顶 rating.control.slot，首末距端点半圆圆心为半径加端点内缩。
    const expandedLength = ratingMainLength(t);
    const expandedStep = Math.min(slot, (expandedLength - button) / 4);
    assert.deepEqual(compactRatingGlyphCenters(expandedLength, false, "horizontal", t), [1, 2, 3, 4, 5].map((value) => ({
        value,
        main: center(expandedLength, value - 1, 5, expandedStep),
    })));
    // 竖排 5 在上、1 在下。
    assert.deepEqual(compactRatingGlyphCenters(expandedLength, false, "vertical", t), [1, 2, 3, 4, 5].map((value) => ({
        value,
        main: center(expandedLength, value - 1, 5, expandedStep, "vertical"),
    })));
    // 星簇 / 图标加数字切换阈值：相邻步长达到 rating.compact.clusterMinStep 保持星簇，否则切为 badge。
    const minStep = t("rating.compact.clusterMinStep");
    const threshold5 = button + 4 * minStep;
    const threshold6 = button + 5 * minStep;
    assert.equal(compactRatingStep(threshold5, false, t), minStep);
    assert.equal(resolveCompactRatingStyle(threshold5 - 1, false, t), "badge");
    assert.equal(resolveCompactRatingStyle(threshold5, false, t), "cluster");
    assert.equal(resolveCompactRatingStyle(threshold5, true, t), "badge");
    assert.equal(resolveCompactRatingStyle(threshold6 - 1, true, t), "badge");
    assert.equal(resolveCompactRatingStyle(threshold6, true, t), "cluster");
    assert.equal(resolveCompactRatingStyle(compactMin, false, t), "badge");
    assert.equal(resolveCompactRatingStyle(compactMin, true, t), "badge");
});

test("SHELL-11/12：宽形态受限时先压缩分析方块、再释放分析栏，文件栏/主图/控制栏不重叠", () => {
    const analysisPadding = t("analysis.panel.padding");
    const tileSpacing = t("analysis.tile.spacing");
    const seam = t("shell.toolRegion.spacing");
    const analysisBaseTile = (mainSize) => Math.floor(
        (mainSize - analysisPadding * 2 - tileSpacing * 5) / 6,
    );

    const columnWidth = 300;
    const columnBudget = columnWidth - filebarWidth - divider - divider - 1 - (button + toolbarPadding);
    const columnMaxTile = Math.max(1, columnBudget - toolbarPadding - seam);
    const column = layout({ width: columnWidth, height: scene.height, showAnalysis: true });
    assert.equal(column.analysis.tileSize, Math.min(analysisBaseTile(scene.height), columnMaxTile));
    assert.equal(column.analysis.cross, column.analysis.tileSize + toolbarPadding + seam);
    assert.equal(column.panes.fitRect.w, 1);
    assert.ok(column.panes.analysisPane.x >= column.panes.fitRect.x + column.panes.fitRect.w,
        "分析栏压住主图");
    assert.ok(column.panes.controlPane.x >= column.panes.analysisPane.x + column.panes.analysisPane.w,
        "控制栏压住分析栏");

    const releasedWidth = 176;
    const releasedControlCross = Math.min(
        wideControlCross,
        Math.max(0, releasedWidth - filebarWidth - divider - divider - 1),
    );
    const released = layout({ width: releasedWidth, height: scene.height, showAnalysis: true });
    assert.equal(released.analysis, null);
    assert.equal(released.panes.fitRect.w, 1);
    assert.equal(released.panes.filePane.w, filebarWidth);
    assert.equal(released.panes.controlPane.x, releasedWidth - releasedControlCross);
    assert.ok(released.panes.filePane.x + released.panes.filePane.w <= released.panes.fitRect.x,
        "文件栏压住主图");
    assert.ok(released.panes.fitRect.x + released.panes.fitRect.w <= released.panes.controlPane.x,
        "主图压住控制栏");

    const rowHeightWindow = 300;
    const rowFileHeight = rowFilterBand + filmBandHeight;
    const rowBudget = rowHeightWindow - rowFileHeight - divider - divider - 1 - (button + toolbarPadding);
    const rowMaxTile = Math.max(1, rowBudget - toolbarPadding - seam);
    const row = layout({ width: scene.width, height: rowHeightWindow, layoutMode: "row", showAnalysis: true });
    assert.equal(row.analysis.tileSize, Math.min(analysisBaseTile(scene.width), rowMaxTile));
    assert.equal(row.analysis.cross, row.analysis.tileSize + toolbarPadding + seam);
    assert.equal(row.panes.fitRect.h, 1);
    assert.ok(row.panes.analysisPane.y >= row.panes.fitRect.y + row.panes.fitRect.h,
        "分析栏压住主图");
    assert.ok(row.panes.controlPane.y >= row.panes.analysisPane.y + row.panes.analysisPane.h,
        "控制栏压住分析栏");

    const rowReleasedHeight = 230;
    const rowReleasedMaxControl = rowReleasedHeight - rowFileHeight - divider - divider - 1;
    const rowReleasedControlCross = Math.min(wideControlCross, rowReleasedMaxControl);
    const rowReleased = layout({
        width: scene.width, height: rowReleasedHeight, layoutMode: "row", showAnalysis: true,
    });
    assert.equal(rowReleased.analysis, null);
    assert.equal(rowReleased.panes.fitRect.h, 1);
    assert.equal(rowReleased.panes.controlPane.h, rowReleasedControlCross);
    assert.ok(rowReleased.panes.filePane.y + rowReleased.panes.filePane.h
        <= rowReleased.panes.fitRect.y, "文件栏压住主图");
    assert.ok(rowReleased.panes.fitRect.y + rowReleased.panes.fitRect.h
        <= rowReleased.panes.controlPane.y, "主图压住控制栏");
});

test("SHELL-08/09：240×420 竖屏与 480×260 横屏无负宽，适应区不小于 1", () => {
    const walk = (node, path, offenders) => {
        if (!node || typeof node !== "object") return;
        if (Array.isArray(node)) {
            node.forEach((value, index) => walk(value, `${path}[${index}]`, offenders));
            return;
        }
        for (const [key, value] of Object.entries(node)) {
            if ((key === "w" || key === "h") && typeof value === "number" && value < 0) {
                offenders.push(`${path}.${key}=${value}`);
            } else if (value && typeof value === "object") {
                walk(value, `${path}.${key}`, offenders);
            }
        }
    };
    for (const [width, height] of [[240, 420], [480, 260]]) {
        const result = layout({ width, height, layoutMode: "phone" });
        assert.ok(result.panes.fitRect.w >= 1 && result.panes.fitRect.h >= 1,
            `${width}×${height} 适应区 ${result.panes.fitRect.w}×${result.panes.fitRect.h}`);
        const offenders = [];
        walk(result, "layout", offenders);
        assert.deepEqual(offenders, [], `${width}×${height} 出现负宽高：${offenders.join("、")}`);
    }
});

test("FILM-05：卡片文件名与格式标签按 完整并排→常用组合或首字母紧凑→仅文件名→省略 逐级降级", () => {
    // 确定性字符宽：文件名 6pt/字符，6pt 标签文字 3.5pt/字符（贴近真实字号比例并精确覆盖每一级宽度边界）
    const measure = (text, fontSize) => text.length * (fontSize >= 9 ? 6 : 3.5);

    // 1. 单文件：完整 → 单字母 → 仅文件名 → 尾部省略（大档槽宽 80）
    const sFull = resolveCardNameLayout(t, "large", { stem: "DSC01234", formatNames: ["JPG"] }, measure);
    assert.equal(sFull.tagMode, "full");
    assert.deepEqual(sFull.tags.map((item) => item.text), ["JPG"]);
    assert.equal(sFull.truncateStem, false);

    // stem=11*6=66；JPG=10.5+4=14.5 → 66+2.5+14.5=83>80；J=max(8,3.5+4)=8 → 66+2.5+8=76.5<=80
    const sAbbr = resolveCardNameLayout(t, "large", { stem: "12345678901", formatNames: ["JPG"] }, measure);
    assert.equal(sAbbr.tagMode, "abbreviated");
    assert.deepEqual(sAbbr.tags.map((item) => item.text), ["J"]);
    assert.equal(sAbbr.truncateStem, false);

    // stem=13*6=78 <= 80，但 78+2.5+8=88.5>80 → 仅完整文件名、无标签
    const sStemOnly = resolveCardNameLayout(t, "large", { stem: "1234567890123", formatNames: ["JPG"] }, measure);
    assert.equal(sStemOnly.tagMode, "none");
    assert.deepEqual(sStemOnly.tags, []);
    assert.equal(sStemOnly.truncateStem, false);

    // stem=15*6=90 > 80 → 尾部省略、无标签
    const sTrunc = resolveCardNameLayout(t, "large", { stem: "123456789012345", formatNames: ["JPG"] }, measure);
    assert.equal(sTrunc.tagMode, "none");
    assert.deepEqual(sTrunc.tags, []);
    assert.equal(sTrunc.truncateStem, true);

    // 2. 合并组：完整并排 → 常用组合单标签 / 非常用组合首字母并排 → 隐藏
    // stem=4*6=24；JPG(14.5)+1.5+RAW(14.5)=30.5 → 24+2.5+30.5=57<=80
    const mFull = resolveCardNameLayout(t, "large", { stem: "A001", formatNames: ["JPG", "RAW"] }, measure);
    assert.equal(mFull.tagMode, "full");
    assert.deepEqual(mFull.tags.map((item) => item.text), ["JPG", "RAW"]);

    // stem=9*6=54；完整 87>80；常用组合直接显示 J+R
    const mCompactDirect = resolveCardNameLayout(t, "large", { stem: "DSC012345", formatNames: ["JPG", "RAW"] }, measure);
    assert.equal(mCompactDirect.tagMode, "compact");
    assert.deepEqual(mCompactDirect.tags.map((item) => item.text), ["J+R"]);

    // 同宽的非常用组合 JPG+PNG 直接显示 [J][P]，不生成 J+P
    const mAbbr = resolveCardNameLayout(t, "large", { stem: "DSC012345", formatNames: ["JPG", "PNG"] }, measure);
    assert.equal(mAbbr.tagMode, "abbreviated");
    assert.deepEqual(mAbbr.tags.map((item) => item.text), ["J", "P"]);

    // stem=61.5pt；紧凑 J+R = 10.5+4=14.5 → 61.5+2.5+14.5=78.5<=80
    const measureCompact = (text, fontSize) => fontSize >= 9 ? 61.5 : text.length * 3.5;
    const mCompact = resolveCardNameLayout(t, "large", { stem: "DSC0123456", formatNames: ["JPG", "RAW"] }, measureCompact);
    assert.equal(mCompact.tagMode, "compact");
    assert.deepEqual(mCompact.tags.map((item) => item.text), ["J+R"]);

    // RAW 优先于 JPG / HEIF：顺序严格随格式优先级为 R+J / R+H
    const mCompactRawFirst = resolveCardNameLayout(t, "large", { stem: "DSC0123456", formatNames: ["RAW", "JPG"] }, measureCompact);
    assert.equal(mCompactRawFirst.tagMode, "compact");
    assert.deepEqual(mCompactRawFirst.tags.map((item) => item.text), ["R+J"]);

    const mCompactHeifRaw = resolveCardNameLayout(t, "large", { stem: "DSC0123456", formatNames: ["RAW", "HEIF"] }, measureCompact);
    assert.equal(mCompactHeifRaw.tagMode, "compact");
    assert.deepEqual(mCompactHeifRaw.tags.map((item) => item.text), ["R+H"]);

    // 非常用双格式 JPG+PNG 在放不下 [J][P] 时直接隐藏标签
    const mOther = resolveCardNameLayout(t, "large", { stem: "DSC0123456", formatNames: ["JPG", "PNG"] }, measureCompact);
    assert.equal(mOther.tagMode, "none");
    assert.deepEqual(mOther.tags, []);
    assert.equal(mOther.truncateStem, false);

    // 3. 小档卡片（槽宽 54）：单文件完整 / 单字母 / 隐藏
    const smallFull = resolveCardNameLayout(t, "small", { stem: "P001", formatNames: ["PNG"] }, measure);
    assert.equal(smallFull.tagMode, "full");
    assert.deepEqual(smallFull.tags.map((item) => item.text), ["PNG"]);

    const smallHidden = resolveCardNameLayout(t, "small", { stem: "DSC01234", formatNames: ["JPG", "RAW"] }, measure);
    assert.equal(smallHidden.tagMode, "none");
    assert.equal(smallHidden.truncateStem, false);
});
