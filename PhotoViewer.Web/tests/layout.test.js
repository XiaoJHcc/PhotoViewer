import { test } from "node:test";
import assert from "node:assert/strict";
import { createTokens } from "../src/core/tokens.js";
import { computeLayout, approximateTextWidth } from "../src/core/layout/index.js";
import { formatPlural } from "../src/strings.g.js";
import { resolveScreenForm, normalizeSafeArea, COMPACT_WIDTH } from "../src/core/layout/form.js";
import { computeControlBar, groupMainLength, ratingMainLength, compactRatingGlyphCenters } from "../src/core/layout/controlbar.js";
import { analysisTileSize, analysisCrossSize, analysisGeometry } from "../src/core/layout/analysis.js";
import { columnSimilarity, rowSimilarityWidth, rowSimilarityHeight } from "../src/core/layout/similarity.js";
import { filmContentLength, filmItemFrame, filmCenterOffset, filmEdgeBlurFrames, filmScrollbarRect } from "../src/core/layout/film.js";
import { cardFrames, smallBadgeFrame } from "../src/core/layout/card.js";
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

test("SHELL-07：自动 <600 映射紧凑横向，显式行/列恒宽，手机模式可检验", () => {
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
    assert.deepEqual(col.panes.photoView, { x: 0, y: 0, w: 1200, h: 850 });
    assert.deepEqual(col.panes.fitRect, { x: 111, y: 0, w: 1024, h: 850 });
    assert.deepEqual(col.panes.filePane, { x: 0, y: 0, w: 110, h: 850 });
    assert.deepEqual(col.panes.fileDivider, { x: 110, y: 0, w: 1, h: 850 });
    assert.deepEqual(col.panes.controlPane, { x: 1136, y: 0, w: 64, h: 850 });
    assert.deepEqual(col.dividers.map((entry) => entry.kind), ["file", "tool"]);

    const noControl = layout({ showControlbar: false });
    assert.equal(noControl.panes.controlPane.w, 0);
    assert.deepEqual(noControl.panes.fitRect, { x: 111, y: 0, w: 1089, h: 850 });
    assert.deepEqual(noControl.dividers.map((entry) => entry.kind), ["file"]);

    const noFile = layout({ showFilmbar: false });
    assert.equal(noFile.panes.filePane.w, 0);
    assert.equal(noFile.filter, null);
    assert.equal(noFile.film, null);
    assert.deepEqual(noFile.panes.fitRect, { x: 0, y: 0, w: 1135, h: 850 });

    const row = layout({ layoutMode: "row" });
    assert.equal(row.panes.filePane.h, row.filterBandHeight + t("film.band.height"));
    assert.equal(row.panes.filePane.h, 38 + 155);
    assert.equal(row.film.scroll.y, 38);
    assert.deepEqual(row.panes.fitRect, { x: 0, y: 194, w: 1200, h: 591 });
});

test("FILTER-07：宽形态三枚 28 高按钮 / 单行回退单胶囊与 AI 开关，列布局不变", () => {
    const col = layout().filter;
    assert.equal(col.kind, "capsule");
    assert.equal(col.leadingInset, t("filter.margin"));
    assert.deepEqual(col.composite, { x: 10, y: 10, w: 90, h: 44 });
    assert.deepEqual(col.entry, { x: 10, y: 10, w: 90, h: 44 });
    assert.equal(col.more, null);
    assert.deepEqual(col.controls, {});
    assert.deepEqual(col.toggle, { x: 10, y: 62, w: 90, h: 44 });
    assert.equal("filter.count" in layout().nodes, false);
    assert.equal(col.bar.h, 116);
    assert.equal(layout().film.lead, 116);
    assert.deepEqual(layout().film.items[0], { x: 10, y: 116, w: 90, h: 135 });

    const widths = [80, 90, 120];
    const gap = t("shell.glass.group.gap");
    const groupWidth = widths.reduce((total, value) => total + value, 0) + gap * 2;
    const total = groupWidth + gap + t("filter.toggle.width");
    const start = (1200 - total) / 2;
    const row = layout({ layoutMode: "row" }).filter;
    assert.equal(row.kind, "segments");
    assert.equal(row.composite, null);
    assert.deepEqual(row.control, { x: start, y: 10, w: groupWidth, h: 28 });
    assert.deepEqual(row.controls.sort, { x: start, y: 10, w: widths[0], h: 28 });
    assert.deepEqual(row.controls.order, { x: start + widths[0] + gap, y: 10, w: widths[1], h: 28 });
    assert.deepEqual(row.controls.rating, {
        x: start + widths[0] + widths[1] + gap * 2, y: 10, w: widths[2], h: 28,
    });
    assert.deepEqual(row.toggle, { x: start + groupWidth + gap, y: 10, w: 90, h: 28 });
    assert.equal("filter.count" in layout({ layoutMode: "row" }).nodes, false);
    assert.equal(row.bar.h, 38);
    assert.equal(row.control.w, widths[0] + widths[1] + widths[2] + gap * 2);

    const standard = layout({ showSimilarity: false, layoutMode: "row" });
    assert.equal(standard.filter.toggle, null);
    assert.equal(standard.filter.control.x, (1200 - groupWidth) / 2);
    assert.equal(standard.filter.kind, "segments");
    assert.equal(standard.filter.bar.h, 38);

    // 按调用方量得的各段自然宽紧凑排布，不回到 1:1:1 等宽。
    const measured = layout({ layoutMode: "row", filterSegmentWidths: [200, 87, 100] }).filter;
    const measuredWidth = 200 + 87 + 100 + gap * 2;
    const measuredTotal = measuredWidth + gap + 90;
    const measuredStart = (1200 - measuredTotal) / 2;
    assert.deepEqual(measured.control, { x: measuredStart, y: 10, w: measuredWidth, h: 28 });
    assert.deepEqual(measured.controls.sort, { x: measuredStart, y: 10, w: 200, h: 28 });
    assert.deepEqual(measured.controls.order, { x: measuredStart + 208, y: 10, w: 87, h: 28 });
    assert.deepEqual(measured.controls.rating, { x: measuredStart + 303, y: 10, w: 100, h: 28 });
    assert.deepEqual(measured.toggle, { x: measuredStart + measuredWidth + gap, y: 10, w: 90, h: 28 });

    // 极端窄宽：回退为 28 高单行胶囊，宽度取星级按钮的自然内容宽。
    const fallback = layout({ layoutMode: "row", width: 360 }).filter;
    assert.equal(fallback.kind, "capsule");
    assert.deepEqual(fallback.composite, { x: 71, y: 10, w: 120, h: 28 });
    assert.deepEqual(fallback.entry, { x: 71, y: 10, w: 120, h: 28 });
    assert.deepEqual(fallback.controls, {});
    assert.deepEqual(fallback.toggle, { x: 199, y: 10, w: 90, h: 28 });
    assert.equal(fallback.bar.h, 38);
});

test("TOOLBAR-02/03/05：EXIF 52×44、评分 224×44、命令 44，整组换行/居中", () => {
    assert.equal(groupMainLength("exif", 4, "horizontal", t), 2 * 6 + 4 * 52 + 3 * 2);
    assert.equal(groupMainLength("exif", 4, "vertical", t), 4 * 36 + 3 * 2);
    assert.equal(ratingMainLength(t), 224);
    assert.equal(groupMainLength("command", 6, "horizontal", t), 6 * 44 + 5 * 8);

    const col = layout().control;
    assert.deepEqual(col.document, { x: 0, y: 0, w: 64, h: 850 });
    assert.deepEqual(col.groups.map((group) => [group.kind, group.x, group.y, group.w, group.h]), [
        ["exif", 10, 76, 44, 150],
        ["rating", 10, 236, 44, 224],
        ["command", 10, 470, 44, 304],
    ]);
    assert.deepEqual(col.groups[0].children[0], { kind: "exif", index: 0, x: 0, y: 0, w: 44, h: 36 });
    assert.deepEqual(col.groups[1].children[0], { kind: "rating", index: 0, x: 0, y: 184, w: 44, h: 36 });
    assert.deepEqual(col.groups[1].children[5], { kind: "rating", index: 5, x: 0, y: 4, w: 44, h: 36 });

    const rowControl = layout({ layoutMode: "row" }).control;
    assert.deepEqual(rowControl.groups.map((group) => [group.kind, group.x, group.y, group.w, group.h]), [
        ["exif", 213, 10, 226, 44],
        ["rating", 449, 10, 224, 44],
        ["command", 683, 10, 304, 44],
    ]);
    assert.deepEqual(rowControl.groups[0].children[0], { kind: "exif", index: 0, x: 6, y: 0, w: 52, h: 44 });
    assert.deepEqual(rowControl.groups[0].children[3], { kind: "exif", index: 3, x: 168, y: 0, w: 52, h: 44 });

    const wrapped = layout({ width: 700, height: 480, layoutMode: "row" }).control;
    assert.equal(wrapped.lines.length, 2);
    assert.deepEqual(wrapped.lines.map((line) => line.length), [460, 304]);
    assert.equal(wrapped.document.h, 118);
    assert.equal(wrapped.groups[2].x, 198);
    assert.equal(wrapped.groups[2].y, 64);
});

test("TOOLBAR-02/08：单组超长从 padding 起排并标记溢出，不裁切", () => {
    const control = computeControlBar({ axis: "horizontal", mainSize: 1200, exifCount: 0, showRating: true, commandCount: 30 }, t);
    assert.equal(control.groups[1].x, 10);
    assert.equal(control.groups[1].w, 30 * 44 + 29 * 8);
    assert.equal(control.overflow, true);
    assert.equal(control.document.w, 10 + (30 * 44 + 29 * 8) + 10);
});

test("TOOLBAR-01/09：空分组移除；三组全空只剩四周 padding", () => {
    const empty = computeControlBar({ axis: "vertical", mainSize: 850, exifCount: 0, showRating: false, commandCount: 0 }, t);
    assert.equal(empty.empty, true);
    assert.deepEqual(empty.document, { x: 0, y: 0, w: 20, h: 20 });
    assert.deepEqual(empty.groups, []);
    assert.equal(layout({ exifCount: 0, showRating: false, commandCount: 0 }).panes.controlPane.w, 20);

    const noExif = layout({ exifCount: 0 });
    assert.deepEqual(noExif.control.groups.map((group) => group.kind), ["rating", "command"]);
    const noRating = layout({ showRating: false });
    assert.deepEqual(noRating.control.groups.map((group) => group.kind), ["exif", "command"]);
});

test("SHELL-12：分析与控制相邻时工具区共用 8 点接缝，交叉轴取单一材质宿主", () => {
    const both = layout({ showAnalysis: true, analysisTileCount: 6 });
    assert.equal(both.analysis.cross, 131 + 10 + 8);
    assert.equal(both.analysis.tiles[0].x, 10);
    assert.deepEqual(both.panes.analysisPane, { x: 997, y: 0, w: 149, h: 850 });
    assert.deepEqual(both.panes.controlPane, { x: 1146, y: 0, w: 54, h: 850 });
    assert.deepEqual(both.panes.toolRegion, { x: 997, y: 0, w: 203, h: 850 });
    assert.deepEqual(both.panes.fitRect, { x: 111, y: 0, w: 885, h: 850 });
    assert.deepEqual(both.dividers.map((entry) => entry.kind), ["file", "tool"]);

    const analysisOnly = layout({ showAnalysis: true, showControlbar: false });
    assert.deepEqual(analysisOnly.panes.analysisPane, { x: 1049, y: 0, w: 151, h: 850 });
    assert.deepEqual(analysisOnly.panes.controlPane, { x: 1200, y: 0, w: 0, h: 850 });
    assert.deepEqual(analysisOnly.panes.fitRect, { x: 111, y: 0, w: 937, h: 850 });

    const controlOnly = layout();
    assert.equal(controlOnly.panes.toolRegion.w, 64);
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
    for (const overrides of [{ showExif: false }, { exifCount: 0 }, { height: 235 }]) {
        const hidden = layout({ ...phone, ...overrides });
        assert.equal(hidden.exif.visible, false);
        assertToolMaterial(hidden, false);
        assertToolMaterial(layout({ ...phone, ...overrides, showAnalysis: true }), true);
    }
    assert.deepEqual(layout({ ...phone, showExif: false }).panes.fitRect, visible.panes.fitRect);
});

test("ANALYSIS-03：瓦片等边长公式与独立/相邻交叉轴", () => {
    assert.equal(analysisTileSize({ mainSize: 850, tileCount: 6 }, t), 131);
    assert.equal(analysisCrossSize({ mainSize: 850, tileCount: 6 }, t), 151);
    assert.equal(analysisTileSize({ mainSize: 850, tileCount: 7 }, t), 111);
    assert.equal(analysisCrossSize({ mainSize: 850, tileCount: 7 }, t), 131);
    assert.equal(analysisTileSize({ mainSize: 850, tileCount: 4 }, t), 201);
    assert.equal(analysisTileSize({ mainSize: 850, tileCount: 5 }, t), 159);

    const adjacent = analysisGeometry({
        axis: "vertical",
        pane: { x: 0, y: 0, w: 129, h: 850 },
        tileCount: 6,
        padding: 10,
        depthStart: 10,
        depthEnd: 8,
    }, t);
    assert.equal(adjacent.tileSize, 131);
    assert.equal(adjacent.cross, 149);
    assert.deepEqual(adjacent.tiles[0], { index: 0, x: 10, y: 10, w: 131, h: 131 });
    assert.equal(adjacent.tiles[5].y + 131, 10 + 5 * 139 + 131);

    const visible = layout({ showAnalysis: true, analysisTileCount: 7, showSimilarity: false });
    assert.equal(visible.analysis.tileCount, 7);
    assert.equal(visible.analysis.cross, 129);
    assert.equal(visible.panes.analysisPane.w, 129);
});

test("SIM-07：行布局按大档卡片与停靠区切宽，列布局加外边距", () => {
    assert.deepEqual(columnSimilarity(t), {
        axis: "vertical", width: 110, occupation: 114, minWidth: 106, maxWidth: null, dockWidth: 0,
    });
    const two = rowSimilarityWidth({ availableWidth: 600, itemCount: 2 }, t);
    assert.equal(two.dockWidth, 96);
    assert.equal(two.width, 2 * 96 + 8 + 2 + 96);
    assert.equal(two.occupation, 298 + 4);
    assert.equal(rowSimilarityHeight(t), 155);
    const wideText = rowSimilarityWidth({
        availableWidth: 900,
        itemCount: 1,
        dockTexts: [formatPlural("similarity.failedGroups", 12)],
        measureText: approximateTextWidth,
    }, t);
    const expectedDock = Math.max(t("sim.action.width"),
        approximateTextWidth(formatPlural("similarity.failedGroups", 12), t("sim.dock.fontSize"))) + 6;
    assert.equal(wideText.dockWidth, expectedDock);
    const capped = rowSimilarityWidth({ availableWidth: 600, itemCount: 8 }, t);
    assert.equal(capped.maxWidth, 300);
    assert.equal(capped.width, 300);
    assert.equal(capped.occupation, 304);
    const tiny = rowSimilarityWidth({ availableWidth: 200, itemCount: 2 }, t);
    assert.equal(tiny.maxWidth, 100);
    assert.equal(tiny.width, 100, "可用宽一半小于最小宽时以一半为准");

    const colOpen = layout({ similarityExpanded: true, similarityItemCount: 2 });
    assert.equal(colOpen.similarity.occupation, 114);
    assert.equal(colOpen.panes.filePane.w, 224);
    assert.deepEqual(colOpen.similarity.panel, { x: 110, y: 116, w: 110, h: 734 });
    const rowOpen = layout({ layoutMode: "row", similarityExpanded: true, similarityItemCount: 2 });
    assert.equal(rowOpen.similarity.occupation, 302);
    assert.equal(rowOpen.film.scroll.w, 1200 - 302);
    const rowCapped = layout({ width: 700, height: 850, layoutMode: "row", similarityExpanded: true, similarityItemCount: 8 });
    assert.equal(rowCapped.similarity.maxWidth, 350);
    assert.equal(rowCapped.similarity.width, 350);
    assert.equal(rowCapped.film.scroll.w, 700 - rowCapped.similarity.occupation);
});

test("SHELL-08：手机竖屏顶行/分析/胶片/底行与 44 槽位", () => {
    const phone = layout({
        layoutMode: "phone",
        width: 390,
        height: 844,
        safeArea: { top: 59, right: 0, bottom: 34, left: 0 },
        showAnalysis: true,
    });
    assert.equal(phone.form, "phone");
    assert.equal(phone.orientation, "portrait");
    assert.deepEqual(phone.panes.fitRect, { x: 0, y: 174, w: 390, h: 513 });
    assert.deepEqual(phone.panes.topRow, { x: 0, y: 59, w: 390, h: 44 });
    assert.deepEqual(phone.filter.entry, { x: 16, y: 59, w: 44, h: 44 });
    assert.deepEqual(phone.filter.more, { x: 330, y: 59, w: 44, h: 44 });
    assert.equal(phone.filter.toggle, null);
    assert.equal(phone.exif.visible, true);
    const exifIntrinsicW = t("toolbar.exif.padding") * 2 + 4 * t("toolbar.exif.item.width") + 3 * t("toolbar.exif.item.spacing");
    assert.deepEqual(phone.exif.frame, { x: 68 + (254 - exifIntrinsicW) / 2, y: 59, w: exifIntrinsicW, h: 44 });
    assert.equal(phone.exif.items.length, 4);
    assert.equal(phone.exif.items[0].w, t("toolbar.exif.item.width"));
    assert.deepEqual(phone.panes.analysisPane, { x: 0, y: 103, w: 390, h: 71 });
    assert.equal(phone.film.tier, "small");
    assert.deepEqual(phone.film.scroll, { x: 0, y: 687, w: 390, h: 87 });
    assert.deepEqual(phone.film.items[0], { x: 8, y: 8, w: 58, h: 71 });
    assert.deepEqual(phone.panes.bottomRow, { x: 0, y: 774, w: 390, h: 44 });
    assert.deepEqual(phone.control.slots.previous, { x: 16, y: 0, w: 44, h: 44 });
    assert.deepEqual(phone.control.slots.next, { x: 60, y: 0, w: 44, h: 44 });
    const { children: phoneRatingChildren, ...phoneRatingSlot } = phone.control.slots.rating;
    assert.deepEqual(phoneRatingSlot, {
        x: 112, y: 0, w: 122, h: 44, compact: true,
        visual: { x: 112, y: 0, w: 122, h: 44 },
    });
    assert.equal(phoneRatingChildren.length, 6);
    assert.deepEqual(phone.control.slots.command, { x: 242, y: 0, w: 132, h: 44 });
    assert.deepEqual(phone.control.slots.commandSegments.map((segment) => segment.x), [242, 286, 330]);
    assert.deepEqual(phone.nodes["control.previous"], [16, 774, 44, 44]);
    assert.deepEqual(phone.nodes["control.command"], [242, 774, 132, 44]);
    assert.deepEqual(phone.nodes["control.command0"], [242, 774, 44, 44]);
    assert.deepEqual(phone.nodes["control.command2"], [330, 774, 44, 44]);
    assert.deepEqual(phone.materials.map((entry) => entry.kind), ["top", "bottom"]);
});

test("SHELL-08：竖屏开关各管各栏，竖屏无 AI 开关", () => {
    const base = {
        layoutMode: "phone", width: 390, height: 844,
        safeArea: { top: 59, bottom: 34 }, showAnalysis: true,
    };
    const noFilm = layout({ ...base, showFilmbar: false });
    assert.notEqual(noFilm.filter.entry, null);
    assert.deepEqual(noFilm.control.slots.previous, { x: 16, y: 0, w: 44, h: 44 });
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
    const { children: noNavChildren, ...noNavSlot } = noNav.control.slots.rating;
    assert.deepEqual(noNavSlot, {
        x: 16, y: 0, w: 218, h: 44, compact: true,
        visual: { x: 16, y: 0, w: 218, h: 44 },
    });
    assert.equal(noNavChildren.length, 6);
    const noAnalysis = layout({ ...base, showAnalysis: false });
    assert.equal(noAnalysis.materials.some((entry) => entry.kind === "top"), false);
    assert.equal(noAnalysis.panes.fitRect.y, 111);
    const noExifTop = layout({ ...base, showExif: false, showAnalysis: false });
    assert.equal(noExifTop.filter.entry.y, 16, "无 EXIF 时筛选未上移到刘海两旁");
    assert.equal(noExifTop.panes.fitRect.y, 68);

    const cleared = layout({ ...base, phoneCommandCount: 0 });
    assert.equal(cleared.control.slots.command, undefined, "清空命令后仍留槽位");
    assert.equal(cleared.control.slots.commandSegments, undefined, "清空命令后仍留分段");
    const { children: clearedChildren, ...clearedSlot } = cleared.control.slots.rating;
    assert.deepEqual(clearedSlot, {
        x: 112, y: 0, w: 262, h: 44, compact: false,
        visual: { x: 131, y: 0, w: 224, h: 44 },
    }, "清空命令后评分未吸收让出的宽度与组距");
    assert.equal(clearedChildren.length, 6);
    assert.equal(cleared.panes.fitRect.h, layout({ ...base }).panes.fitRect.h, "底行高度随命令数变化");

    const emptyRow = layout({ ...base, phoneCommandCount: 0, showNavigation: false, showRating: false });
    assert.deepEqual(emptyRow.control.slots, {}, "底行无内容时仍留槽位");
    assert.equal(emptyRow.panes.bottomRow, null, "底行无内容时仍预留按钮行");
    assert.equal(emptyRow.panes.fitRect.h, 557, "底行无内容时适应区未向下延伸");
});

test("SHELL-01/10：上下布局竖屏避让底部安全区，横屏不为手势条留位", () => {
    const portrait = layout({ layoutMode: "row", width: 800, height: 1200, safeArea: { top: 20, bottom: 34 } });
    assert.equal(portrait.panes.filePane.y, 20);
    assert.equal(portrait.panes.controlPane.y + portrait.panes.controlPane.h, 1200 - 34);
    const landscape = layout({ layoutMode: "row", width: 1200, height: 800, safeArea: { top: 0, bottom: 34 } });
    assert.equal(landscape.panes.controlPane.y + landscape.panes.controlPane.h, 800);
});

test("SHELL-09：手机横屏刘海侧列、88 合体、无衬底 EXIF 与镜像", () => {
    const landscape = layout({
        layoutMode: "phone",
        width: 844,
        height: 390,
        safeArea: { left: 59 },
        showAnalysis: true,
    });
    assert.equal(landscape.orientation, "landscape");
    assert.deepEqual(landscape.panes.sideColumn, { x: 0, y: 0, w: 125, h: 390 });
    assert.deepEqual(landscape.filter.composite, { x: 29, y: 8, w: 88, h: 44 });
    assert.deepEqual(landscape.filter.entry, { x: 29, y: 8, w: 44, h: 44 });
    assert.deepEqual(landscape.filter.more, { x: 73, y: 8, w: 44, h: 44 });
    assert.equal(landscape.film.tier, "small");
    assert.deepEqual(landscape.film.items[0], { x: 59, y: 60, w: 58, h: 71 });
    assert.equal(landscape.film.trail, 60);
    assert.equal(landscape.nav.previous.y
        - (landscape.film.scroll.y + landscape.film.scroll.h - landscape.film.trail),
    t("shell.phone.rowInset"), "末卡底到上下张顶未留一份 rowInset");
    assert.equal(390 - (landscape.nav.previous.y + 44), t("shell.phone.rowInset"),
        "上下张底边到窗口缘未留一份 rowInset");
    assert.deepEqual(landscape.nav, {
        visible: true,
        previous: { x: 29, y: 338, w: 44, h: 44 },
        next: { x: 73, y: 338, w: 44, h: 44 },
    });
    assert.deepEqual(landscape.panes.analysisPane, { x: 721, y: 0, w: 71, h: 390 });
    assert.deepEqual(landscape.panes.controlPane, { x: 792, y: 0, w: 52, h: 390 });
    assert.deepEqual(landscape.panes.fitRect, { x: 126, y: 0, w: 595, h: 390 });
    assert.equal(landscape.exif.variant, "bare");
    assert.deepEqual(landscape.exif.frame, { x: 792, y: 8, w: 44, h: 150 });
    assert.equal(landscape.exif.items.length, 4);
    assert.equal(landscape.control.slots.exif.w, t("shell.glass.button.size"));
    assert.equal(landscape.exif.items[0].w, t("shell.glass.button.size"));
    assert.equal(landscape.control.slots.exif.x + landscape.control.slots.exif.w / 2,
        landscape.control.slots.command.x + t("shell.phone.command.size") / 2, "横屏 EXIF 容器未与命令列同轴");
    assert.equal(landscape.panes.controlPane.w, t("shell.glass.button.size") + t("shell.phone.rowInset"));
    const { children: landscapeChildren, ...landscapeSlot } = landscape.control.slots.rating;
    assert.deepEqual(landscapeSlot, {
        x: 792, y: 168, w: 44, h: 72, compact: true,
        visual: { x: 792, y: 168, w: 44, h: 72 },
    });
    assert.equal(landscapeChildren.length, 6);
    assert.deepEqual(landscape.control.slots.command, { x: 792, y: 250, w: 44, h: 132 });
    assert.deepEqual(landscape.control.slots.commandSegments.map((segment) => segment.y), [250, 294, 338]);
    assert.deepEqual(landscape.nodes["control.command"], [792, 250, 44, 132]);
    assert.equal(landscape.materials[0].kind, "side");

    const mirrored = layout({
        layoutMode: "phone",
        width: 844,
        height: 390,
        safeArea: { right: 59 },
        showAnalysis: true,
    });
    assert.deepEqual(mirrored.panes.sideColumn, { x: 719, y: 0, w: 125, h: 390 });
    assert.deepEqual(mirrored.filter.composite, { x: 727, y: 8, w: 88, h: 44 });
    assert.deepEqual(mirrored.panes.controlPane, { x: 0, y: 0, w: 52, h: 390 });
    assert.deepEqual(mirrored.panes.analysisPane, { x: 52, y: 0, w: 71, h: 390 });
    assert.deepEqual(mirrored.panes.fitRect, { x: 124, y: 0, w: 595, h: 390 });
    assert.deepEqual(mirrored.panes.topRow, { x: 719, y: 8, w: 125, h: 44 });
    assert.deepEqual(mirrored.film.items[0], { x: 8, y: 60, w: 58, h: 71 });
    const { children: mirroredChildren, ...mirroredSlot } = mirrored.control.slots.rating;
    assert.deepEqual(mirroredSlot, {
        x: 8, y: 168, w: 44, h: 72, compact: true,
        visual: { x: 8, y: 168, w: 44, h: 72 },
    });
    assert.equal(mirroredChildren.length, 6);
    assert.deepEqual(mirrored.control.slots.command, { x: 8, y: 250, w: 44, h: 132 });
    assert.deepEqual(mirrored.exif.frame, { x: 8, y: 8, w: 44, h: 150 });
    assert.equal(mirrored.exif.frame.x + mirrored.exif.frame.w / 2,
        mirrored.control.slots.command.x + t("shell.phone.command.size") / 2, "镜像后 EXIF 容器未与命令列同轴");
    assert.deepEqual(mirrored.nodes["control.command"], [8, 250, 44, 132]);
    assert.equal(mirrored.analysis.tiles[0].y, landscape.analysis.tiles[0].y,
        "镜像后分析瓦片主轴起点改变");
    assert.equal(landscape.analysis.tiles[0].x, 8, "非镜像分析瓦片未贴朝主图内边距");
    assert.equal(mirrored.analysis.tiles[0].x, 8, "镜像后接缝未换到控制栏一侧");
});

test("FILM-04：纵向胶片栏的顶/底渐糊帧与竖向滚动条停靠线", () => {
    const landscape = layout({
        layoutMode: "phone", width: 844, height: 390,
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
        top: { x: 0, y: 0, w: 125, h: film.lead },
        bottom: { x: 0, y: film.scroll.h - film.trail, w: 125, h: film.trail },
    });
    assert.deepEqual(filmEdgeBlurFrames(landscape, false, film), { top: null, bottom: null });
    assert.deepEqual(scrollbar(landscape, film), {
        x: 125 - t("scrollbar.thickness") - t("scrollbar.margin"),
        y: film.lead,
        w: t("scrollbar.thickness"),
        h: film.scroll.h - film.lead - film.trail,
    });

    const noNav = layout({
        layoutMode: "phone", width: 844, height: 390,
        safeArea: { left: 59 }, showAnalysis: true, showNavigation: false,
    });
    assert.equal(noNav.film.trail, t("shell.phone.rowInset"));
    assert.equal(filmEdgeBlurFrames(noNav, true, noNav.film).bottom, null);
    assert.deepEqual(scrollbar(noNav, noNav.film), {
        x: 125 - t("scrollbar.thickness") - t("scrollbar.margin"),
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

test("STATE-03：药丸可见时提示条整体上移，底距为 60", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const stacked = layout().overlays.toastFrame(pane, 200, 14, true);
    assert.equal(stacked.h, 14 + 6 * 2);
    assert.equal(pane.y + pane.h - (stacked.y + stacked.h), 60);
    assert.equal(stacked.x, 100 + (600 - 224) / 2);
    const alone = layout().overlays.toastFrame(pane, 200, 14, false);
    assert.equal(pane.y + pane.h - (alone.y + alone.h), 24);
    const clipped = layout().overlays.toastFrame(pane, 900, 14, false);
    assert.equal(clipped.w, 500);
});

test("STATE-05：文件夹不可用状态条贴底，提示条叠放在状态条之上", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const overlays = layout().overlays;
    const notice = overlays.folderNoticeFrame(pane, 180, 16, false);
    assert.equal(pane.y + pane.h - (notice.y + notice.h), 24);
    assert.equal(notice.h, 16 + 6 * 2);
    assert.equal(notice.w, 180 + 12 * 2);

    const toast = overlays.toastFrame(pane, 200, 14, false, notice.h + 8);
    assert.equal(pane.y + pane.h - (toast.y + toast.h), 24 + notice.h + 8);
    assert.ok(toast.y + toast.h <= notice.y, "提示条没有叠放在状态条之上");

    const abovePill = overlays.folderNoticeFrame(pane, 180, 16, true);
    assert.equal(pane.y + pane.h - (abovePill.y + abovePill.h), 60);
    const toastAbovePill = overlays.toastFrame(pane, 200, 14, true, abovePill.h + 8);
    assert.equal(pane.y + pane.h - (toastAbovePill.y + toastAbovePill.h), 60 + abovePill.h + 8);
});

test("IMAGE-06：导航图贴适应区右下 12 点，宿主等于缩略图且百分比叠在内部底部", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const nav = layout().overlays.navigatorFrame(pane, 300, 200);
    assert.equal(nav.thumb.w, 150);
    assert.equal(nav.thumb.h, 100);
    assert.equal(nav.w, 150);
    assert.equal(nav.h, 100);
    assert.equal(pane.x + pane.w - (nav.x + nav.w), 12);
    assert.equal(pane.y + pane.h - (nav.y + nav.h), 12);
    assert.equal(nav.label.h, 15);
    assert.equal(nav.label.x - nav.x, 6);
    assert.equal(nav.label.w, 150 - 12);
    assert.equal(nav.thumb.y + nav.thumb.h - (nav.label.y + nav.label.h), 5);
    const portrait = layout().overlays.navigatorFrame(pane, 100, 300);
    assert.equal(portrait.thumb.h, 150);
    assert.equal(portrait.thumb.w, 50);

    const compact = layout({ width: 390, height: 844, layoutMode: "auto" }).overlays.navigatorFrame(pane, 300, 200);
    assert.equal(compact.thumb.w, 100);
    assert.ok(Math.abs(compact.thumb.h - 100 * 2 / 3) < 1e-9, `紧凑缩略图高 ${compact.thumb.h}`);
    assert.equal(compact.w, compact.thumb.w);
    assert.equal(compact.h, compact.thumb.h);
    assert.equal(pane.x + pane.w - (compact.x + compact.w), 12);
    assert.equal(pane.y + pane.h - (compact.y + compact.h), 12);
    assert.equal(compact.label.h, 13);
    assert.equal(compact.label.x - compact.x, 4);
    assert.equal(compact.label.w, 100 - 8);
    assert.equal(compact.thumb.y + compact.thumb.h - (compact.label.y + compact.label.h), 3);
});

test("IMAGE-07：计算中药丸居中贴底 24", () => {
    const pane = { x: 100, y: 50, w: 600, h: 400 };
    const pill = layout().overlays.busyPillFrame(pane);
    assert.deepEqual(pill, { x: 100 + (600 - 96) / 2, y: 50 + 400 - 24 - 28, w: 96, h: 28 });
});

test("IMAGE-10：首屏两行按行盒与间距令牌整体居中", () => {
    const pane = { x: 0, y: 0, w: 1200, h: 850 };
    const hint = layout().overlays.hintFrames(pane);
    assert.equal(hint.title.w, 500);
    assert.equal(hint.title.x, 350);
    assert.equal(hint.title.h, 20);
    assert.equal(hint.detail.y - hint.title.y - hint.title.h, 8);
    assert.equal(hint.detail.h, 16);
    assert.equal((hint.title.y + hint.detail.y + hint.detail.h) / 2, pane.h / 2);
});

test("FILM-02/05：大档内容长度、卡片节点与小档几何", () => {
    assert.equal(filmContentLength(t, 12, "y", "large", 116, 10), 116 + 12 * 135 + 11 * 6 + 10);
    assert.equal(filmContentLength(t, 12, "x", "large"), 10 + 12 * 90 + 11 * 6 + 10);
    assert.deepEqual(filmItemFrame(t, 0, 12, "y", 800, "large", 116, 10), { x: 10, y: 116, w: 90, h: 135 });
    assert.deepEqual(filmItemFrame(t, 11, 12, "y", 800, "large", 116, 10), { x: 10, y: 116 + 11 * 141, w: 90, h: 135 });

    const large = cardFrames(t);
    assert.deepEqual(large.root, { x: 0, y: 0, w: 90, h: 135 });
    assert.deepEqual(large.surface, { x: 0, y: 0, w: 90, h: 135 });
    assert.deepEqual(large.image, { x: 5, y: 5, w: 80, h: 80 });
    assert.deepEqual(large.name, { x: 5, y: 89, w: 80, h: 12 });
    assert.deepEqual(large.date, { x: 5, y: 103, w: 80, h: 11 });
    assert.deepEqual(large.shake, { x: 66, y: 8, w: 16, h: 16 });
    assert.deepEqual(large.stars[5], { x: 73, y: 116, w: 14, h: 14 });

    const small = cardFrames(t, "small");
    assert.deepEqual(small.root, { x: 0, y: 0, w: 58, h: 71 });
    assert.deepEqual(small.surface, { x: 0, y: 0, w: 58, h: 71 });
    assert.deepEqual(small.image, { x: 2, y: 2, w: 54, h: 54 });
    assert.deepEqual(small.name, { x: 2, y: 58, w: 54, h: 11 });
    assert.equal(small.badge.h, 12);
    assert.equal(small.badge.y, 2 + 54 - 12 - 2);
    assert.deepEqual(small.shake, { x: 2 + 54 - 8 - 4, y: 2 + 4, w: 8, h: 8 });
    assert.equal(small.date, null);
    assert.deepEqual(small.stars, []);

    const film = layout().film;
    assert.equal(film.lead, 116);
    assert.equal(film.contentLength, 116 + 12 * 135 + 11 * 6 + 10);
    assert.equal(filmCenterOffset(film, 11, 850, t), Math.max(0, film.contentLength - 850));
    assert.deepEqual(film.cards[11].nodes["card11.root"], [10, 116 + 11 * 141, 90, 135]);

    // FILM-02：横向内容长度只在卡片之间计入间距，末尾不追加一份。
    const rowFilm = layout({ layoutMode: "row" }).film;
    assert.equal(rowFilm.contentLength, 10 + 12 * 90 + 11 * 6 + 10);
    assert.deepEqual(rowFilm.items[0], { x: 27, y: 10, w: 90, h: 135 });
});

test("RATING-04：来源浮窗宽度、条目高度与内边距由令牌推导", () => {
    const metrics = ratingSourcesMetrics(t);
    assert.equal(metrics.starSize, 30);
    assert.equal(metrics.entryWidth, 196);
    assert.equal(metrics.contentWidth, 204);
    assert.equal(metrics.shortEntryHeight, 68);
    assert.equal(ratingSourcesHeight(t, [false, false]), 152);
});

test("RATING-04：卡片默认向下、空间不足向上；控制栏横向上、竖向左", () => {
    const host = { width: 1200, height: 850 };
    const height = ratingSourcesHeight(t, [false, false]);
    const cardTop = { x: 3, y: 116, w: 14, h: 14 };
    assert.equal(resolveRatingSourcesDirection({ mode: "card", anchor: cardTop, host, height, t }).direction, "down");
    assert.equal(resolveRatingSourcesDirection({
        mode: "control", axis: "horizontal", anchor: cardTop, host, height, t,
    }).direction, "up");
    assert.equal(resolveRatingSourcesDirection({
        mode: "control", axis: "vertical", anchor: cardTop, host, height, t, direction: "right",
    }).direction, "right");
    assert.deepEqual(placeRatingSources({
        anchor: { x: 500, y: 300, w: 30, h: 30 }, host, width: 206, height: 100, direction: "right", gap: 12,
    }), { x: 542, y: 265 });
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

test("FILM-05：手机选档扣掉手机形态两端内边距后按 96/141 步长判断", () => {
    const portraitSmall = layout({ layoutMode: "phone", width: 495, height: 900 });
    assert.equal(portraitSmall.film.tier, "small");
    const portraitLarge = layout({ layoutMode: "phone", width: 496, height: 900 });
    assert.equal(portraitLarge.film.tier, "large", "496 宽扣 16 后正好容纳 5 张 96 步长卡片");
    const landscapeSmall = layout({ layoutMode: "phone", width: 844, height: 720, safeArea: { left: 59 } });
    assert.equal(landscapeSmall.film.tier, "small");
    const landscapeLarge = layout({ layoutMode: "phone", width: 844, height: 721, safeArea: { left: 59 } });
    assert.equal(landscapeLarge.film.tier, "large", "721 高扣 16 后正好容纳 5 张 141 步长卡片");
});

test("SHELL-12：宽形态行布局文件栏背景从窗口顶边铺到内容末端", () => {
    const row = layout({ layoutMode: "row", safeArea: { top: 24, bottom: 0, left: 0, right: 0 } });
    assert.deepEqual(row.panes.filePane, { x: 0, y: 24, w: 1200, h: row.filterBandHeight + t("film.band.height") });
    assert.deepEqual(row.materials.find((entry) => entry.kind === "file"), {
        kind: "file",
        frame: { x: 0, y: 0, w: 1200, h: 24 + row.panes.filePane.h },
    });
    assert.deepEqual(row.panes.fitRect, { x: 0, y: 218, w: 1200, h: 567 });
});

test("TOOLBAR-03：宽形态评分恒为 224 展开态，空间不足由溢出吸收", () => {
    const narrow = computeControlBar({ axis: "horizontal", mainSize: 200, exifCount: 0, showRating: true, commandCount: 0 }, t);
    const rating = narrow.groups[0];
    assert.equal(rating.w, 224);
    assert.equal(rating.h, 44);
    assert.equal(rating.compact, false);
    assert.equal(rating.children.length, 6);
    assert.equal(narrow.overflow, true);

    const expanded = computeControlBar({ axis: "horizontal", mainSize: 1200, exifCount: 0, showRating: true, commandCount: 0 }, t);
    assert.equal(expanded.groups[0].w, 224);
    assert.deepEqual(expanded.groups[0].children[0], { kind: "rating", index: 0, x: 4, y: 0, w: 36, h: 44 });
    const vertical = computeControlBar({ axis: "vertical", mainSize: 850, exifCount: 0, showRating: true, commandCount: 0 }, t);
    assert.deepEqual(vertical.groups[0].children[0], { kind: "rating", index: 0, x: 0, y: 184, w: 44, h: 36 });
});

test("TOOLBAR-05：竖排 EXIF 无衬底 44 宽容器，横排为 52 宽项与 44 高衬底块", () => {
    const vertical = computeControlBar({ axis: "vertical", mainSize: 850, exifCount: 4, showRating: false, commandCount: 0 }, t);
    assert.deepEqual(vertical.groups[0], {
        kind: "exif",
        index: 0,
        length: 150,
        cross: 44,
        compact: false,
        x: 10,
        y: 350,
        w: 44,
        h: 150,
        children: vertical.groups[0].children,
    });
    assert.deepEqual(vertical.groups[0].children[3], { kind: "exif", index: 3, x: 0, y: 114, w: 44, h: 36 });
    assert.equal(vertical.document.w, 64);

    const horizontal = computeControlBar({ axis: "horizontal", mainSize: 700, exifCount: 4, showRating: false, commandCount: 0 }, t);
    assert.equal(horizontal.groups[0].h, 44);
    assert.equal(horizontal.groups[0].children[0].h, 44);
    assert.equal(horizontal.groups[0].children[0].x, t("toolbar.exif.padding"));
});

test("SHELL-08/10：竖屏适应区与底行使用左右安全区，底距压入 home indicator", () => {
    const phone = layout({
        layoutMode: "phone",
        width: 390,
        height: 844,
        safeArea: { top: 59, right: 30, bottom: 0, left: 20 },
        showAnalysis: false,
    });
    assert.deepEqual(phone.panes.fitRect, { x: 20, y: 111, w: 340, h: 566 });
    assert.deepEqual(phone.filter.entry, { x: 36, y: 59, w: 44, h: 44 });
    assert.deepEqual(phone.filter.more, { x: 300, y: 59, w: 44, h: 44 });
    assert.deepEqual(phone.control.slots.previous, { x: 36, y: 0, w: 44, h: 44 });
    assert.deepEqual(phone.control.slots.command, { x: 212, y: 0, w: 132, h: 44 });
    assert.equal(phone.control.slots.rating.x, 132);
    assert.equal(phone.control.slots.rating.w, 72);
    assert.equal(phone.panes.bottomRow.y, 764);
});

test("SHELL-09：横屏关闭评分释放 rating 保留位，EXIF 整项裁剪，极矮窗口不重叠", () => {
    const noRating = layout({
        layoutMode: "phone", width: 844, height: 390,
        safeArea: { left: 59 }, showAnalysis: true, showRating: false,
    });
    assert.equal(noRating.control.slots.rating, undefined);
    assert.deepEqual(noRating.control.slots.exif, { x: 792, y: 49, w: 44, h: 150, items: noRating.control.slots.exif.items });
    assert.deepEqual(noRating.control.slots.command, { x: 792, y: 209, w: 44, h: 132 });

    const noRatingShort = layout({
        layoutMode: "phone", width: 844, height: 250,
        safeArea: { left: 59 }, showAnalysis: true, showRating: false,
    });
    assert.equal(noRatingShort.control.slots.exif.items.length, 2, "关闭评分后 EXIF 未获得释放的空间");
    assert.deepEqual(noRatingShort.control.slots.command, { x: 792, y: 101, w: 44, h: 132 });

    const short = layout({
        layoutMode: "phone", width: 844, height: 250,
        safeArea: { left: 59 }, showAnalysis: true,
    });
    assert.equal(short.exif.visible, false);
    const { children: shortChildren, ...shortSlot } = short.control.slots.rating;
    assert.deepEqual(shortSlot, {
        x: 792, y: 8, w: 44, h: 92, compact: true,
        visual: { x: 792, y: 8, w: 44, h: 92 },
    });
    assert.equal(shortChildren.length, 6);
    assert.deepEqual(short.control.slots.command, { x: 792, y: 110, w: 44, h: 132 });
    assert.ok(short.control.slots.rating.y + short.control.slots.rating.h
        <= short.control.slots.command.y, "评分槽与命令槽重叠");

    const controlOff = layout({
        layoutMode: "phone", width: 844, height: 390,
        safeArea: { left: 59 }, showAnalysis: true, showControlbar: false,
    });
    assert.deepEqual(Object.keys(controlOff.control.slots).sort(), ["next", "previous"]);
    assert.deepEqual(controlOff.control.slots.previous, { x: 29, y: 338, w: 44, h: 44 });
    assert.deepEqual(controlOff.control.slots.next, { x: 73, y: 338, w: 44, h: 44 });
    const controlOffMirror = layout({
        layoutMode: "phone", width: 844, height: 390,
        safeArea: { right: 59 }, showAnalysis: true, showControlbar: false,
    });
    assert.deepEqual(controlOffMirror.control.slots.previous, { x: 727, y: 338, w: 44, h: 44 });
    assert.deepEqual(controlOffMirror.control.slots.next, { x: 771, y: 338, w: 44, h: 44 });

    const tiny = layout({
        layoutMode: "phone", width: 844, height: 120,
        safeArea: { left: 59 }, showAnalysis: true,
    });
    const { rating, command, commandSegments } = tiny.control.slots;
    assert.equal(rating.h, 0);
    assert.equal(rating.compact, true);
    assert.ok(rating.y + rating.h <= command.y, "评分槽与命令槽重叠");
    assert.deepEqual(commandSegments.map((segment) => segment.y - command.y), [0, 44, 88],
        "命令段之间出现组距或未从上到下排列");
});

test("FILTER-07/TOOLBAR-05@mac：mac 配置档只在列布局首控件让位与窗口装饰上与默认档不同", () => {
    const col = layout({}, mac, "mac");
    assert.equal(col.filter.kind, "capsule");
    assert.equal(col.filter.leadingInset, mac("shell.filter.leadingInset"));
    assert.deepEqual(col.filter.composite, { x: 10, y: 42, w: 90, h: 44 });
    assert.deepEqual(col.filter.control, { x: 10, y: 42, w: 90, h: 44 });
    assert.deepEqual(col.filter.entry, { x: 10, y: 42, w: 90, h: 44 });
    assert.deepEqual(col.filter.controls, {});
    assert.deepEqual(col.filter.toggle, { x: 10, y: 94, w: 90, h: 44 });
    assert.equal(col.filter.bar.h, 148);
    assert.equal(col.film.lead, 148);
    assert.equal(col.exif.variant, "bare");
    assert.deepEqual(col.exif.frame, { x: 10, y: 76, w: 44, h: 150 });
    assert.deepEqual(col.exif.origin, { x: 1136, y: 0 });
    assert.deepEqual(col.nodes["exif.block"], [1146, 76, 44, 150]);
    assert.deepEqual(col.exif.items[0], { kind: "exif", index: 0, x: 0, y: 0, w: 44, h: 36 });
    assert.deepEqual(col.control.document, { x: 0, y: 0, w: 64, h: 850 });

    // FILTER-07：列布局恒为 90×44 单胶囊，段宽覆盖不改变形态。
    const colCapsule = layout({ filterSegmentWidth: 28 }, mac, "mac");
    assert.equal(colCapsule.filter.kind, "capsule");
    assert.deepEqual(colCapsule.filter.entry, { x: 10, y: 42, w: 90, h: 44 });
    assert.deepEqual(colCapsule.filter.controls, {});

    const gap = t("shell.glass.group.gap");
    const widths = [80, 90, 120];
    const groupWidth = widths.reduce((total, value) => total + value, 0) + gap * 2;
    const rowStart = (1200 - groupWidth - gap - 90) / 2;
    const row = layout({ layoutMode: "row" }, mac, "mac");
    assert.equal(row.filter.kind, "segments");
    assert.deepEqual(row.filter.controls.sort, { x: rowStart, y: 10, w: 80, h: 28 });
    assert.deepEqual(row.filter.controls.order, { x: rowStart + 88, y: 10, w: 90, h: 28 });
    assert.deepEqual(row.filter.controls.rating, { x: rowStart + 186, y: 10, w: 120, h: 28 });
    assert.deepEqual(row.filter.toggle, { x: rowStart + groupWidth + gap, y: 10, w: 90, h: 28 });
    assert.equal(row.filter.bar.h, 38);
    assert.equal(row.film.scroll.y, 38);
    assert.equal(row.exif.variant, "block");

    const capsule = layout({ layoutMode: "row", width: 360, height: 800 }, mac, "mac");
    assert.equal(capsule.filter.kind, "capsule");
    assert.deepEqual(capsule.filter.entry, { x: 71, y: 10, w: 120, h: 28 });
    assert.deepEqual(capsule.filter.toggle, { x: 199, y: 10, w: 90, h: 28 });
    assert.equal(capsule.filter.bar.h, 38);

    const measured = layout({ layoutMode: "row", filterSegmentWidths: [100, 87, 100] }, mac, "mac");
    const measuredWidth = 100 + 87 + 100 + gap * 2;
    const measuredStart = (1200 - measuredWidth - gap - 90) / 2;
    assert.deepEqual(measured.filter.control, { x: measuredStart, y: 10, w: measuredWidth, h: 28 });
    assert.deepEqual(measured.filter.controls.sort, { x: measuredStart, y: 10, w: 100, h: 28 });
    assert.deepEqual(measured.filter.controls.order, { x: measuredStart + 108, y: 10, w: 87, h: 28 });
    assert.deepEqual(measured.filter.controls.rating, { x: measuredStart + 203, y: 10, w: 100, h: 28 });
    assert.deepEqual(measured.filter.toggle, { x: measuredStart + measuredWidth + gap, y: 10, w: 90, h: 28 });
});

test("RATING-04：来源浮窗按 edgeMargin 8 夹取，极小宿主退让不产生反转区间", () => {
    const host = { width: 1200, height: 850 };
    const anchor = { x: 1100, y: 300, w: 30, h: 30 };
    assert.deepEqual(placeRatingSources({
        anchor, host, width: 204, height: 152, direction: "right", gap: 12, edgeMargin: 8,
    }), { x: 988, y: 239 });
    assert.deepEqual(placeRatingSources({
        anchor: { x: 10, y: 300, w: 30, h: 30 },
        host, width: 204, height: 152, direction: "left", gap: 12, edgeMargin: 8,
    }), { x: 8, y: 239 });
    // 宿主比浮窗还小时可移动范围为零，贴边余量退化为 0，仍返回有限非负坐标。
    assert.deepEqual(placeRatingSources({
        anchor: { x: 20, y: 10, w: 30, h: 30 },
        host: { width: 100, height: 80 },
        width: 204, height: 152, direction: "up", gap: 12, edgeMargin: 8,
    }), { x: 0, y: 0 });
});

test("RATING-07：星级选择器六格按可用主轴收窄，面板整体夹进安全边界", () => {
    const wide = ratingSelectorMetrics(390, t);
    assert.deepEqual(wide, { slot: 44, chrome: 24, main: 288, cross: 68 });
    assert.deepEqual(ratingSelectorMetrics(240, t), { slot: 36, chrome: 24, main: 240, cross: 60 });
    assert.deepEqual(ratingSelectorMetrics(200, t), { slot: 29, chrome: 24, main: 198, cross: 53 });
    assert.deepEqual(ratingSelectorMetrics(100, t), { slot: 28, chrome: 24, main: 192, cross: 52 });

    const bounds = { x: 8, y: 8, w: 374, h: 828 };
    assert.deepEqual(placeRatingSelector({
        anchor: { x: 180, y: 790, w: 44, h: 44 },
        bounds, width: wide.main, height: wide.cross, direction: "up", gap: t("rating.popup.gap"),
    }), { x: 58, y: 714 });
    assert.deepEqual(placeRatingSelector({
        anchor: { x: 180, y: 10, w: 44, h: 44 },
        bounds, width: wide.main, height: wide.cross, direction: "down", gap: t("rating.popup.gap"),
    }), { x: 58, y: 62 });
    assert.deepEqual(placeRatingSelector({
        anchor: { x: 10, y: 400, w: 44, h: 44 },
        bounds, width: wide.main, height: wide.cross, direction: "left", gap: t("rating.popup.gap"),
    }), { x: 8, y: 388 });
});

test("RATING-07：紧凑星簇首末落在胶囊半圆圆心，步长不超过展开态格宽", () => {
    assert.deepEqual(compactRatingGlyphCenters(64, false, "horizontal", t), [
        { value: 1, main: 22 }, { value: 2, main: 27 }, { value: 3, main: 32 },
        { value: 4, main: 37 }, { value: 5, main: 42 },
    ]);
    assert.deepEqual(compactRatingGlyphCenters(64, true, "horizontal", t), [
        { value: 0, main: 22 }, { value: 1, main: 26 }, { value: 2, main: 30 },
        { value: 3, main: 34 }, { value: 4, main: 38 }, { value: 5, main: 42 },
    ]);
    // 展开长度 224：步长封顶 rating.control.slot（36），首末距端点半圆圆心 22。
    assert.deepEqual(compactRatingGlyphCenters(224, false, "horizontal", t), [
        { value: 1, main: 40 }, { value: 2, main: 76 }, { value: 3, main: 112 },
        { value: 4, main: 148 }, { value: 5, main: 184 },
    ]);
    // 竖排 5 在上、1 在下。
    assert.deepEqual(compactRatingGlyphCenters(224, false, "vertical", t), [
        { value: 1, main: 184 }, { value: 2, main: 148 }, { value: 3, main: 112 },
        { value: 4, main: 76 }, { value: 5, main: 40 },
    ]);
});

test("SHELL-11/12：宽形态受限时先压缩分析方块、再释放分析栏，文件栏/主图/控制栏不重叠", () => {
    const column = layout({ width: 300, height: 850, showAnalysis: true });
    assert.equal(column.analysis.tileSize, 115);
    assert.equal(column.analysis.cross, 133);
    assert.equal(column.panes.fitRect.w, 1);
    assert.ok(column.panes.analysisPane.x >= column.panes.fitRect.x + column.panes.fitRect.w,
        "分析栏压住主图");
    assert.ok(column.panes.controlPane.x >= column.panes.analysisPane.x + column.panes.analysisPane.w,
        "控制栏压住分析栏");

    const released = layout({ width: 176, height: 850, showAnalysis: true });
    assert.equal(released.analysis, null);
    assert.equal(released.panes.fitRect.w, 1);
    assert.equal(released.panes.filePane.w, 110);
    assert.equal(released.panes.controlPane.x, 113);
    assert.ok(released.panes.filePane.x + released.panes.filePane.w <= released.panes.fitRect.x,
        "文件栏压住主图");
    assert.ok(released.panes.fitRect.x + released.panes.fitRect.w <= released.panes.controlPane.x,
        "主图压住控制栏");

    const row = layout({ width: 1200, height: 300, layoutMode: "row", showAnalysis: true });
    assert.equal(row.analysis.tileSize, 32);
    assert.equal(row.analysis.cross, 50);
    assert.equal(row.panes.fitRect.h, 1);
    assert.ok(row.panes.analysisPane.y >= row.panes.fitRect.y + row.panes.fitRect.h,
        "分析栏压住主图");
    assert.ok(row.panes.controlPane.y >= row.panes.analysisPane.y + row.panes.analysisPane.h,
        "控制栏压住分析栏");

    const rowReleased = layout({ width: 1200, height: 230, layoutMode: "row", showAnalysis: true });
    assert.equal(rowReleased.analysis, null);
    assert.equal(rowReleased.panes.fitRect.h, 1);
    assert.equal(rowReleased.panes.controlPane.h, 34);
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
