/**
 * 主屏几何汇总（SHELL-01/07–12、FILTER-07、FILM-02/05/07、TOOLBAR-02/03/05/08、ANALYSIS-03/05、SIM-07）。
 * computeLayout(scene, { t, profile, measureText }) →
 * { form, orientation, layoutMode, panes, filter, film, exif, control, analysis, similarity,
 *   materials, dividers, overlays, nodes }。
 * 坐标单位逻辑点；photoView 与各图层为窗口坐标，film.document/items 相对滚动区，
 * control 组相对控制文档，analysis.tiles 相对分析分区。
 */
import { resolveScreenForm, normalizeSafeArea } from "./form.js";
import { computePanes } from "./partition.js";
import { filterGeometry, filterBarHeight } from "./filterbar.js";
import { computeControlBar, computePhoneControl, ratingMainLength } from "./controlbar.js";
import { PHONE_COMMAND_LIMIT } from "../settings.js";
import { filmGeometry, filmTierSizes } from "./film.js";
import { cardFrames, cardNodes } from "./card.js";
import { analysisGeometry } from "./analysis.js";
import { similarityGeometry } from "./similarity.js";
import { approximateTextWidth } from "./text.js";
import { navigationStyle } from "../navigation.js";

export { approximateTextWidth } from "./text.js";
export { resolveScreenForm, normalizeSafeArea } from "./form.js";
export { filterBarHeight } from "./filterbar.js";

const LARGE_TIER_MIN_CARDS = 5;

export function computeLayout(scene, { t, profile = "web", measureText = approximateTextWidth } = {}) {
    if (typeof t !== "function") throw new Error("computeLayout 需要令牌函数 t");
    const width = scene.width;
    const height = scene.height;
    const form = resolveScreenForm(scene);
    const safe = normalizeSafeArea(scene.safeArea, form.orientation);
    const layoutMode = form.form === "phone" ? "phone" : form.mode;
    const showFilmbar = Boolean(scene.showFilmbar);
    const showControlbar = Boolean(scene.showControlbar);
    const showAnalysis = Boolean(scene.showAnalysis);
    const showExif = scene.showExif !== false;
    const showNavigation = scene.showNavigation !== false;
    const similarityCapable = scene.showSimilarity !== false && form.form === "wide";
    const similarityExpanded = Boolean(similarityCapable && scene.similarityExpanded);
    const photoCount = scene.photoCount ?? 0;
    const exifCount = scene.exifCount ?? 0;
    const commandCount = scene.commandCount ?? 0;
    const phoneCommandCount = Math.max(0, Math.min(PHONE_COMMAND_LIMIT, scene.phoneCommandCount ?? commandCount));
    const tileCount = scene.analysisTileCount ?? 6;

    const filterBandHeight = filterBarHeight(t);
    const filmBandHeight = t("film.band.height");

    const similarity = similarityGeometry({
        expanded: similarityExpanded,
        axis: form.form === "wide" && form.mode === "col" ? "vertical" : "horizontal",
        availableWidth: width,
        itemCount: scene.similarityItemCount ?? 0,
        dockTexts: scene.similarityDockTexts ?? [],
    }, t, measureText);
    const similarityWidthBase = form.form === "wide" && showFilmbar ? similarity.occupation : 0;
    let similarityWidth = similarityWidthBase;

    const exifWantedWide = showControlbar && exifCount > 0;
    const exifWantedPortrait = showExif && exifCount > 0;
    const exifWantedLandscape = showExif && exifCount > 0 && showControlbar;
    const exifWanted = form.form === "phone"
        ? form.orientation === "portrait" ? exifWantedPortrait : exifWantedLandscape
        : exifWantedWide;

    const phoneOrientation = form.orientation;
    const button = t("shell.glass.button.size");
    const edge = t("shell.phone.edgeMargin");
    const groupGap = t("shell.glass.group.gap");
    const rowInset = t("shell.phone.rowInset");
    const adaptiveTier = form.form === "phone"
        ? choosePhoneTier({ orientation: phoneOrientation, width, height, t })
        : "large";

    const side = form.form === "phone" && phoneOrientation === "landscape"
        ? computeSideGeometry(t, safe, adaptiveTier)
        : null;
    const sideWidth = side?.sideWidth ?? 0;
    const filterY = form.form === "phone" && phoneOrientation === "landscape"
        ? Math.max(safe.top, rowInset)
        : Math.max(safe.top, t("filter.margin"));

    // SHELL-08：竖屏上下张只要求控制栏与上下张开关；横屏才要求胶片栏与上下张开关。
    const navVisible = form.form === "phone"
        ? phoneOrientation === "portrait"
            ? showControlbar && showNavigation
            : showFilmbar && showNavigation
        : false;

    // SHELL-08/10：极窄竖屏先压缩行内边距，保住筛选与更多两枚圆钮的命中区不重叠。
    const topRowSpace = width - safe.left - safe.right - button * 2 - groupGap;
    const portraitEdge = Math.max(0, Math.min(edge, topRowSpace / 2));
    const portraitControlLeft = safe.left + portraitEdge;
    const portraitControlRight = safe.right + portraitEdge;
    const portraitBottomInset = Math.max(
        safe.bottom - rowInset,
        Math.min(portraitControlLeft, width - portraitControlRight),
        rowInset,
    );

    const wideAxis = form.mode === "col" ? "vertical" : "horizontal";
    // SHELL-08：底行没有内容（上下张、评分、可选命令都为空）时不预留按钮行。
    const portraitRowVisible = form.form === "phone" && phoneOrientation === "portrait"
        ? showControlbar && (showNavigation || (scene.showRating ?? true) || phoneCommandCount > 0)
        : false;
    const phoneFilmBandHeight = form.form === "phone" && phoneOrientation === "portrait"
        ? (adaptiveTier === "small"
            ? t("film.card.small.height")
            : t("film.card.height")) + 2 * rowInset
        : filmBandHeight;
    const phoneLandscapeControlCross = form.form === "phone" && phoneOrientation === "landscape" && showControlbar
        ? button + (showAnalysis ? 0 : rowInset) + rowInset
        : 0;

    const analysisBase = {
        form: form.form,
        orientation: phoneOrientation,
        mode: form.mode,
        width,
        height,
        tileCount,
        showControlbar,
        mirror: safe.notchSide === "right",
        t,
    };
    const analysisWith = (visible, maxCross = null) => computeAnalysis({
        ...analysisBase,
        showAnalysis: visible,
        maxCross,
    }, t);
    const wideControlFor = (analysisVisible) => computeControlBar({
        axis: wideAxis,
        mainSize: form.mode === "col" ? height : width,
        exifCount: exifWanted ? exifCount : 0,
        showRating: scene.showRating ?? true,
        commandCount,
        crossNear: analysisVisible && showControlbar ? 0 : t("toolbar.padding"),
        crossFar: t("toolbar.padding"),
    }, t);

    let analysisVisible = showAnalysis;
    let analysis = analysisWith(analysisVisible);
    let wideControl = null;
    let controlCross = 0;
    let fileContentWidth = t("shell.filebar.content.width");
    let fileHeight = showFilmbar ? filterBandHeight + filmBandHeight : 0;

    if (form.form === "wide") {
        // SHELL-12：窗口收紧时分析方块先吃剩余交叉轴预算；连最小一份内边距都放不下就释放分析栏，
        // 让控制栏回到独占工具区的接缝状态；仍不够时收窄文件栏，SHELL-11 始终给主图保留最小尺寸。
        const divider = t("shell.divider.thickness");
        if (form.mode === "col") {
            const baseFileWidth = showFilmbar ? fileContentWidth + similarityWidth : 0;
            const fileDivider = showFilmbar ? divider : 0;
            const solve = (visible) => {
                const control = wideControlFor(visible);
                const cc = showControlbar ? control.paneCross : 0;
                const toolDivider = visible || showControlbar ? divider : 0;
                return {
                    control,
                    cc,
                    toolDivider,
                    budget: width - baseFileWidth - fileDivider - toolDivider - 1 - cc,
                };
            };
            let fitted = solve(analysisVisible);
            if (analysisVisible) {
                if (fitted.budget >= 1) {
                    analysis = analysisWith(true, fitted.budget);
                    if (!analysis.layout) {
                        analysisVisible = false;
                        fitted = solve(false);
                    }
                } else {
                    analysisVisible = false;
                    fitted = solve(false);
                }
            }
            wideControl = fitted.control;
            const maxControl = Math.max(0, width - baseFileWidth - fileDivider - fitted.toolDivider - 1);
            controlCross = showControlbar ? Math.min(fitted.cc, maxControl) : 0;
            const maxSimilarity = Math.max(0, width - fileDivider - fitted.toolDivider - 1 - controlCross);
            similarityWidth = Math.min(similarityWidth, maxSimilarity);
            const maxFile = Math.max(0, width - similarityWidth - fileDivider - fitted.toolDivider - 1 - controlCross);
            fileContentWidth = Math.min(fileContentWidth, maxFile);
        } else {
            const bottomInset = width > height ? 0 : safe.bottom;
            const bottom = height - bottomInset;
            const fileDivider = showFilmbar ? divider : 0;
            similarityWidth = Math.min(similarityWidth, width);
            const solve = (visible) => {
                const control = wideControlFor(visible);
                const cc = showControlbar ? control.paneCross : 0;
                const toolDivider = visible || showControlbar ? divider : 0;
                return {
                    control,
                    cc,
                    toolDivider,
                    budget: bottom - safe.top - fileHeight - fileDivider - toolDivider - 1 - cc,
                };
            };
            let fitted = solve(analysisVisible);
            if (analysisVisible) {
                if (fitted.budget >= 1) {
                    analysis = analysisWith(true, fitted.budget);
                    if (!analysis.layout) {
                        analysisVisible = false;
                        fitted = solve(false);
                    }
                } else {
                    analysisVisible = false;
                    fitted = solve(false);
                }
            }
            wideControl = fitted.control;
            const maxControl = Math.max(0, bottom - safe.top - fileHeight - fileDivider - fitted.toolDivider - 1);
            controlCross = showControlbar ? Math.min(fitted.cc, maxControl) : 0;
            const maxFile = Math.max(0, bottom - safe.top - fileDivider - fitted.toolDivider - 1 - controlCross);
            fileHeight = Math.min(fileHeight, maxFile);
        }
        if (!analysisVisible) analysis = { cross: 0, layout: null };
    } else {
        controlCross = phoneOrientation === "portrait"
            ? (portraitRowVisible ? button : 0)
            : phoneLandscapeControlCross;
    }

    const { panes, materials, dividers, safe: safeExtra } = computePanes({
        form: form.form,
        orientation: phoneOrientation,
        mode: form.mode,
        width,
        height,
        safe,
        showFilmbar,
        showControlbar: form.form === "phone" && phoneOrientation === "portrait"
            ? portraitRowVisible
            : showControlbar,
        showAnalysis: analysisVisible,
        controlCross,
        analysisCross: analysis.cross,
        similarityWidth,
        fileContentWidth,
        fileHeight,
        filterBandHeight,
        filmBandHeight: phoneFilmBandHeight,
        topRowY: form.form === "phone" && phoneOrientation === "portrait"
            ? portraitTopRowY({ safe, exif: exifWanted, t })
            : 0,
        controlLeft: portraitControlLeft,
        controlRight: portraitControlRight,
        bottomInset: portraitBottomInset,
        sideWidth,
        navVisible,
    }, t);
    // SHELL-09/11：极窄或极矮窗口仍把主图适应区留在窗口内，且至少保留最小尺寸。
    panes.fitRect = clampWindowRect(panes.fitRect, width, height);
    if (form.form === "phone" && phoneOrientation === "landscape") {
        // SHELL-09：侧列与控制列在极端尺寸下不出现窗口外负坐标。
        for (const key of ["sideColumn", "topRow", "filePane", "filmPane", "controlPane", "analysisPane", "toolRegion"]) {
            if (panes[key]?.w > 0 && panes[key]?.h > 0) {
                panes[key] = clampWindowRect(panes[key], width, height);
            }
        }
    }

    const filter = showFilmbar || form.form === "phone"
        ? filterGeometry({
            form: form.form,
            orientation: phoneOrientation,
            mode: form.mode,
            width,
            safe,
            profile,
            segmentWidth: scene.filterSegmentWidth ?? null,
            segmentWidths: scene.filterSegmentWidths ?? null,
            showSimilarity: similarityCapable,
            showFilmbar,
            fileContentWidth,
            topRowX: portraitControlLeft,
            topRowY: panes.topRow ? panes.topRow.y : 0,
            topRowRight: width - portraitControlRight,
            landscapeX: side
                ? Math.max(0, Math.min(width - button * 2,
                    safeExtra?.mirror ? width - side.contentTrailing : side.filterX))
                : 0,
            landscapeTop: filterY,
        }, t)
        : null;
    const film = showFilmbar
        ? computeFilm({
            form: form.form, orientation: phoneOrientation, mode: form.mode, width, height,
            panes, filter, safe, safeExtra, similarityWidth, adaptiveTier,
            side, filterY, navVisible, count: photoCount, fileContentWidth, fileHeight,
        }, t)
        : null;

    const control = form.form === "wide"
        ? wideControl
        : computePhoneSlots({
            orientation: phoneOrientation,
            width,
            height,
            safeTop: safe.top,
            safeBottom: safe.bottom,
            panes,
            exifVisible: exifWanted,
            exifCount,
            showRating: scene.showRating ?? true,
            showNavigation: navVisible,
            commandCount: phoneCommandCount,
            controlLeft: portraitControlLeft,
            controlRight: portraitControlRight,
            crossNear: phoneOrientation === "landscape" && showControlbar
                ? (safe.notchSide === "right" || !analysisVisible ? rowInset : 0)
                : 0,
        }, t);
    if (control && control.mode === "phone" && !(phoneOrientation === "portrait" ? portraitRowVisible : showControlbar)) {
        control.slots = {};
        control.document = { x: 0, y: 0, w: 0, h: 0 };
    }
    if (control && control.mode === "wide" && !showControlbar) {
        control.groups = [];
        control.lines = [];
        control.empty = true;
        control.document = { x: 0, y: 0, w: 0, h: 0 };
        control.paneCross = 0;
    }

    const exif = computeExif({
        form: form.form, orientation: phoneOrientation, mode: form.mode,
        panes, filter, control, materials, exifCount, exifWanted,
        wideAxis, t,
    });
    if (form.form === "phone" && phoneOrientation === "landscape" && (showAnalysis || exif.visible)) {
        materials.push({ kind: "tool", frame: panes.toolRegion });
        dividers.push({ kind: "tool", frame: { x: panes.toolEdge, y: 0, w: t("shell.divider.thickness"), h: height } });
    }

    const similarityPanel = similarityExpanded && similarity.visible !== false && showFilmbar
        ? (form.mode === "col"
            ? { x: fileContentWidth, y: filter.bar.h, w: Math.min(similarity.width, similarityWidth), h: Math.max(0, height - filter.bar.h) }
            : {
                x: film?.scroll.w ?? width,
                y: film?.scroll.y ?? 0,
                w: Math.min(similarity.width, similarityWidth),
                h: film?.scroll.h ?? similarity.height ?? t("film.band.height"),
            })
        : null;

    if (form.form === "phone") {
        // FILTER-07：手机形态没有相似聚类开关与面板。
        similarity.expanded = false;
        similarity.occupation = 0;
    }

    const navY = Math.max(0, height - rowInset - button);
    const nav = form.form === "phone" && phoneOrientation === "landscape" && navVisible
        ? {
            visible: true,
            previous: { x: filter.composite.x, y: navY, w: button, h: button },
            next: { x: filter.composite.x + button, y: navY, w: button, h: button },
        }
        : { visible: false, previous: null, next: null };

    if (nav.visible && control?.slots) {
        control.slots.previous = { ...nav.previous };
        control.slots.next = { ...nav.next };
    }

    const overlays = createOverlays(t, profile, form.mode, panes, form.form === "phone");
    const frames = cardFrames(t, adaptiveTier);
    const cards = [];
    if (film) {
        film.items.forEach((frame, index) => {
            cards.push({ index, frame, nodes: cardNodes(frames, index, frame) });
        });
        film.cards = cards;
    }

    const nodes = collectNodes({
        width, height, form, panes, filter, film, exif, control, analysis: analysis.layout,
        similarity, similarityPanel, materials, dividers, nav,
    });

    return {
        form: form.form,
        orientation: phoneOrientation,
        layoutMode,
        filterBandHeight,
        panes,
        filter,
        film,
        exif,
        control,
        analysis: showAnalysis ? analysis.layout : null,
        similarity: { ...similarity, panel: similarityPanel },
        nav,
        materials,
        dividers,
        overlays,
        nodes,
        safe: safeExtra ?? safe,
    };
}

function choosePhoneTier({ orientation, width, height, t }) {
    const main = orientation === "portrait" ? width : height;
    // FILM-05：容器内边距按形态取两份 shell.phone.rowInset，扣除后放得下 LARGE_TIER_MIN_CARDS 张大档步长即取大档。
    const mainPadding = t("shell.phone.rowInset") * 2;
    const large = orientation === "portrait" ? t("film.card.width") : t("film.card.height");
    return main - mainPadding >= LARGE_TIER_MIN_CARDS * (large + t("film.card.spacing"))
        ? "large"
        : "small";
}

function computeSideGeometry(t, safe, tier) {
    const rowInset = t("shell.phone.rowInset");
    const cardWidth = filmTierSizes(t, tier).width;
    const crossLead = rowInset;
    const crossTrail = rowInset;
    const filmBand = cardWidth + crossLead + crossTrail;
    const filmTrailing = Math.max(0, safe.notchInset - crossLead) + filmBand - crossTrail;
    const contentTrailing = Math.max(filmTrailing, rowInset + t("shell.glass.button.size") * 2);
    const sideWidth = contentTrailing + crossTrail;
    return {
        cardWidth,
        crossLead,
        crossTrail,
        filmBand,
        filmTrailing,
        contentTrailing,
        sideWidth,
        cardX: contentTrailing - cardWidth,
        filterX: contentTrailing - t("shell.glass.button.size") * 2,
    };
}

function portraitTopRowY({ safe, exif, t }) {
    const button = t("shell.glass.button.size");
    const edge = t("shell.phone.edgeMargin");
    const rowInset = t("shell.phone.rowInset");
    const base = Math.max(safe.top, rowInset);
    if (exif) return base;
    if (safe.top > edge) return Math.max(edge, safe.top - button);
    return base;
}

function computeAnalysis({ form, orientation, mode, width, height, tileCount, showAnalysis, showControlbar, mirror, maxCross = null, t }) {
    const analysisPadding = t("analysis.panel.padding");
    const seam = t("shell.toolRegion.spacing");
    const toolbarPadding = t("toolbar.padding");
    const rowInset = t("shell.phone.rowInset");
    if (!showAnalysis) return { cross: 0, layout: null };
    if (form === "phone" && orientation === "portrait") {
        const layout = analysisGeometry({
            axis: "horizontal",
            pane: { x: 0, y: 0, w: width, h: 0 },
            tileCount,
            padding: rowInset,
            depthStart: rowInset,
            depthEnd: rowInset,
            mainStart: rowInset,
        }, t);
        return { cross: layout.cross, layout };
    }
    if (form === "phone" && orientation === "landscape") {
        // SHELL-09：手机外缘取 rowInset，只有分析/控制接缝取 shell.toolRegion.spacing。
        const adjacent = showControlbar;
        const depthStart = adjacent ? (mirror ? seam : rowInset) : rowInset;
        const depthEnd = adjacent ? (mirror ? rowInset : seam) : rowInset;
        const layout = analysisGeometry({
            axis: "vertical",
            pane: { x: 0, y: 0, w: 0, h: height },
            tileCount,
            padding: rowInset,
            depthStart,
            depthEnd,
            mainStart: rowInset,
        }, t);
        return { cross: layout.cross, layout };
    }
    const axis = mode === "col" ? "vertical" : "horizontal";
    const adjacent = showAnalysis && showControlbar;
    const depthStart = adjacent ? toolbarPadding : analysisPadding;
    const depthEnd = adjacent ? seam : analysisPadding;
    const layout = analysisGeometry({
        axis,
        pane: axis === "vertical" ? { x: 0, y: 0, w: 0, h: height } : { x: 0, y: 0, w: width, h: 0 },
        tileCount,
        padding: analysisPadding,
        depthStart,
        depthEnd,
        mainStart: analysisPadding,
        maxCross,
    }, t);
    return { cross: layout.fits === false ? 0 : layout.cross, layout: layout.fits === false ? null : layout };
}

function computeFilm(spec, t) {
    const {
        form, orientation, mode, width, height, panes, filter, safe, safeExtra,
        similarityWidth, adaptiveTier, side, filterY, navVisible, count, fileContentWidth, fileHeight,
    } = spec;
    if (form === "phone" && orientation === "portrait") {
        // FILM-07：手机竖屏胶片栏两侧与上下都只取一份 shell.phone.rowInset。
        return filmGeometry({
            axis: "x",
            tier: adaptiveTier,
            scroll: panes.filmPane,
            count,
            lead: t("shell.phone.rowInset"),
            trail: t("shell.phone.rowInset"),
            crossLead: t("shell.phone.rowInset"),
            crossTrail: t("shell.phone.rowInset"),
        }, t);
    }
    if (form === "phone" && orientation === "landscape") {
        const rowInset = t("shell.phone.rowInset");
        const entryBottom = filterY + t("shell.glass.button.size");
        const lead = entryBottom + rowInset;
        const trail = navVisible
            ? t("shell.glass.button.size") + 2 * rowInset
            : rowInset;
        const crossLead = safeExtra?.mirror ? side.sideWidth - side.contentTrailing : side.cardX;
        return filmGeometry({
            axis: "y",
            tier: adaptiveTier,
            scroll: panes.filmPane,
            count,
            lead,
            trail: Math.max(0, trail),
            crossLead,
            crossTrail: side.crossTrail,
        }, t);
    }
    if (mode === "col") {
        return filmGeometry({
            axis: "y",
            tier: "large",
            scroll: { x: 0, y: 0, w: fileContentWidth ?? t("shell.filebar.content.width"), h: height },
            count,
            lead: filter.bar.h,
            trail: t("film.list.padBottom"),
            crossLead: t("film.list.padLeft"),
            crossTrail: t("film.list.padRight"),
        }, t);
    }
    // SHELL-01：受限高度下胶片带随文件栏一起收短，不压进主图。
    const filterTop = filter?.bar.h ?? 0;
    const fileBand = fileHeight ?? (filterTop + t("film.band.height"));
    const filmTop = Math.min(fileBand, filterTop);
    const filmBand = Math.max(0, fileBand - filmTop);
    return filmGeometry({
        axis: "x",
        tier: "large",
        scroll: {
            x: 0,
            y: (panes.filePane?.y ?? 0) + filmTop,
            w: Math.max(0, width - similarityWidth),
            h: filmBand,
        },
        count,
        lead: t("film.list.padLeft"),
        trail: t("film.list.padRight"),
        crossLead: t("film.list.padTop"),
        crossTrail: t("film.list.padBottom"),
    }, t);
}

function computePhoneSlots(spec, t) {
    const {
        orientation, width, height, safeTop, safeBottom, panes, exifVisible, exifCount,
        showRating, showNavigation, commandCount, crossNear, controlLeft, controlRight,
    } = spec;
    if (orientation === "portrait") {
        const layout = computePhoneControl({
            orientation,
            width,
            height: t("shell.glass.button.size"),
            controlLeft,
            controlRight,
            exifCount: 0,
            showRating,
            showNavigation,
            commandCount,
        }, t);
        layout.origin = { x: panes.controlPane.x, y: panes.controlPane.y };
        return layout;
    }
    const layout = computePhoneControl({
        orientation,
        width,
        height,
        safeTop,
        safeBottom,
        exifCount: exifVisible ? exifCount : 0,
        showRating,
        showNavigation: false,
        commandCount,
    }, t);
    const originX = Math.max(0, panes.controlPane.x);
    const shift = (slot, offset) => {
        slot.x += offset;
        if (slot.visual) slot.visual.x += offset;
    };
    if (crossNear) {
        for (const [name, slot] of Object.entries(layout.slots)) {
            if (name === "commandSegments") continue;
            shift(slot, crossNear);
        }
        if (layout.slots.commandSegments) {
            for (const segment of layout.slots.commandSegments) segment.x += crossNear;
        }
    }
    for (const [name, slot] of Object.entries(layout.slots)) {
        if (name === "commandSegments") continue;
        shift(slot, originX);
    }
    if (layout.slots.commandSegments) {
        for (const segment of layout.slots.commandSegments) segment.x += originX;
    }
    layout.origin = { x: 0, y: 0 };
    return layout;
}

function computeExif(spec, t) {
    const {
        form, orientation, mode, panes, filter, control, materials,
        exifCount, exifWanted, wideAxis, t: token,
    } = spec;
    if (!exifWanted || exifCount <= 0) return { visible: false, variant: null, items: [] };
    const button = token("shell.glass.button.size");
    const padding = token("toolbar.exif.padding");
    const spacing = token("toolbar.exif.item.spacing");

    if (form === "phone" && orientation === "portrait") {
        const gap = token("shell.glass.group.gap");
        const maxItemWidth = token("toolbar.exif.item.width");
        const left = (filter?.entry?.x ?? 0) + button + gap;
        const right = (filter?.more?.x ?? 0) - gap;
        const slotWidth = Math.max(0, right - left);
        if (slotWidth <= padding * 2) return { visible: false, variant: null, items: [] };
        const availableItemWidth = (slotWidth - padding * 2 - spacing * (exifCount - 1)) / exifCount;
        const itemWidth = Math.max(0, Math.min(maxItemWidth, availableItemWidth));
        if (itemWidth <= 0) return { visible: false, variant: null, items: [] };
        const blockWidth = padding * 2 + exifCount * itemWidth + spacing * (exifCount - 1);
        const blockX = left + (slotWidth - blockWidth) / 2;
        return {
            visible: true,
            host: "window",
            origin: { x: 0, y: 0 },
            variant: "block",
            // TOOLBAR-05：分析栏开启时顶行落在栏底之上，否则直接浮在照片上。
            surface: materials?.some((entry) => entry.kind === "top") ? "embedded" : "standalone",
            frame: { x: blockX, y: filter.entry.y, w: blockWidth, h: button },
            items: Array.from({ length: exifCount }, (_, index) => ({
                index,
                x: padding + index * (itemWidth + spacing),
                y: 0,
                w: itemWidth,
                h: button,
            })),
        };
    }

    if (form === "phone" && orientation === "landscape") {
        const slot = control?.slots?.exif;
        if (!slot) return { visible: false, variant: null, items: [] };
        return {
            visible: true,
            host: "control",
            origin: { x: 0, y: 0 },
            variant: "bare",
            surface: "bare",
            frame: { x: slot.x, y: slot.y, w: slot.w, h: slot.h },
            items: slot.items.map((item) => ({ ...item })),
        };
    }

    const group = control?.groups?.find((entry) => entry.kind === "exif");
    if (!group) return { visible: false, variant: null, items: [] };
    const origin = panes.controlPane;
    if (wideAxis === "vertical") {
        return {
            visible: true,
            host: "control",
            origin: { x: origin.x, y: origin.y },
            variant: "bare",
            surface: "bare",
            frame: { x: group.x, y: group.y, w: group.w, h: group.h },
            items: group.children.map((child) => ({ ...child })),
        };
    }
    return {
        visible: true,
        host: "control",
        origin: { x: origin.x, y: origin.y },
        variant: "block",
        surface: "embedded",
        frame: { x: group.x, y: group.y, w: group.w, h: group.h },
        items: group.children.map((child) => ({ ...child })),
    };
}

function createOverlays(t, profile, layout, panes, compact) {
    const fit = panes.fitRect;
    const photoPane = fit;

    function navigatorFrame(pane, thumbW, thumbH) {
        const style = navigationStyle(t, compact);
        const scale = style.longEdge / Math.max(thumbW, thumbH);
        const thumbWidth = thumbW * scale;
        const thumbHeight = thumbH * scale;
        // IMAGE-06：宿主即缩略图本体，无内边距；百分比文字叠在缩略图内部底部居中。
        const x = pane.x + pane.w - t("nav.margin") - thumbWidth;
        const y = pane.y + pane.h - t("nav.margin") - thumbHeight;
        return {
            x,
            y,
            w: thumbWidth,
            h: thumbHeight,
            thumb: { x, y, w: thumbWidth, h: thumbHeight },
            label: {
                x: x + style.percentHorizontalInset,
                y: y + thumbHeight - style.percentBottomInset - style.labelHeight,
                w: Math.max(0, thumbWidth - style.percentHorizontalInset * 2),
                h: style.labelHeight,
            },
        };
    }

    function busyPillFrame(pane = photoPane) {
        const pillWidth = t("image.busy.width");
        const pillHeight = t("image.busy.height");
        return {
            x: pane.x + (pane.w - pillWidth) / 2,
            y: pane.y + pane.h - t("image.busy.bottomOffset") - pillHeight,
            w: pillWidth,
            h: pillHeight,
        };
    }

    function toastFrame(pane, textW, textH, pillVisible = false, stackOffset = 0) {
        const width = Math.min(t("status.toast.maxWidth"), textW + t("status.toast.paddingX") * 2, pane.w);
        const height = textH + t("status.toast.paddingY") * 2;
        const bottom = (pillVisible
            ? t("image.busy.bottomOffset") + t("image.busy.height") + t("status.toast.stackGap")
            : t("status.toast.bottomMargin")) + stackOffset;
        return {
            x: pane.x + (pane.w - width) / 2,
            y: pane.y + pane.h - bottom - height,
            w: width,
            h: height,
        };
    }

    // STATE-05：持续状态条与提示条同尺寸、同底距；药丸可见时同样让到药丸上方。
    function folderNoticeFrame(pane, contentW, contentH, pillVisible = false) {
        const width = Math.min(t("status.toast.maxWidth"), contentW + t("status.toast.paddingX") * 2, pane.w);
        const height = contentH + t("status.toast.paddingY") * 2;
        const bottom = pillVisible
            ? t("image.busy.bottomOffset") + t("image.busy.height") + t("status.toast.stackGap")
            : t("status.toast.bottomMargin");
        return {
            x: pane.x + (pane.w - width) / 2,
            y: pane.y + pane.h - bottom - height,
            w: width,
            h: height,
        };
    }

    function hintFrames(pane) {
        const width = Math.max(0, Math.min(t("image.hint.maxWidth"), pane.w - 2 * t("image.hint.inset")));
        const titleHeight = t("image.hint.title.lineHeight");
        const detailHeight = t("image.hint.detail.lineHeight");
        const offset = titleHeight + t("image.hint.rowGap");
        const total = offset + detailHeight;
        const top = pane.y + (pane.h - total) / 2;
        const x = pane.x + (pane.w - width) / 2;
        return {
            title: { x, y: top, w: width, h: titleHeight },
            detail: { x, y: top + offset, w: width, h: detailHeight },
        };
    }

    const dragzone = profile === "mac"
        ? layout === "col"
            ? {
                height: t("shell.titlebar.height"),
                rect: { x: 0, y: 0, w: panes.photoView.w, h: t("shell.titlebar.height") },
            }
            : { height: t("shell.titlebar.height"), rect: null }
        : null;

    return { navigatorFrame, busyPillFrame, toastFrame, folderNoticeFrame, hintFrames, dragzone };
}

function collectNodes(spec) {
    const {
        width, height, form, panes, filter, film, exif, control, analysis,
        similarity, similarityPanel, materials, dividers, nav,
    } = spec;
    const nodes = { root: [0, 0, width, height] };
    nodes["root.photoView"] = rect(panes.photoView);
    nodes["root.fitRect"] = rect(panes.fitRect);
    if (panes.filePane && panes.filePane.w > 0) nodes["root.filePane"] = rect(panes.filePane);
    if (panes.fileDivider && panes.fileDivider.w > 0 && panes.fileDivider.h > 0) nodes["root.fileDivider"] = rect(panes.fileDivider);
    if (panes.filmPane && panes.filmPane.w > 0) nodes["root.filmPane"] = rect(panes.filmPane);
    if (panes.analysisPane && panes.analysisPane.w > 0) nodes["root.analysisPane"] = rect(panes.analysisPane);
    if (panes.controlPane && panes.controlPane.w > 0) nodes["root.controlPane"] = rect(panes.controlPane);
    if (panes.toolRegion && panes.toolRegion.w > 0 && panes.toolRegion.h > 0) nodes["root.toolRegion"] = rect(panes.toolRegion);
    if (panes.topRow) nodes["phone.topRow"] = rect(panes.topRow);
    if (panes.bottomRow) nodes["phone.bottomRow"] = rect(panes.bottomRow);
    if (panes.sideColumn) nodes["phone.sideColumn"] = rect(panes.sideColumn);
    materials.forEach((entry) => {
        nodes[`material.${entry.kind}`] = rect(entry.frame);
    });
    dividers.forEach((entry) => {
        nodes[`divider.${entry.kind}`] = rect(entry.frame);
    });
    if (filter) {
        if (filter.composite) nodes["filter.composite"] = rect(filter.composite);
        if (filter.control) nodes["filter.control"] = rect(filter.control);
        if (filter.entry) nodes["filter.entry"] = rect(filter.entry);
        if (filter.more) nodes["filter.more"] = rect(filter.more);
        if (filter.toggle) nodes["filter.toggle"] = rect(filter.toggle);
        if (filter.controls) {
            for (const [name, frame] of Object.entries(filter.controls)) {
                nodes[`filter.${name}`] = rect(frame);
            }
        }
    }
    if (film) {
        nodes.filmstripScroll = rect(film.scroll);
        nodes.filmstripClip = rect(film.clip);
        nodes.filmstripDocument = rect(film.document);
        film.cards.forEach((card) => {
            Object.assign(nodes, card.nodes);
        });
    }
    if (exif && exif.visible) {
        const origin = exif.origin ?? { x: 0, y: 0 };
        nodes["exif.block"] = [origin.x + exif.frame.x, origin.y + exif.frame.y, exif.frame.w, exif.frame.h];
        exif.items.forEach((item) => {
            nodes[`exif.item${item.index}`] = rect(item);
        });
    }
    if (control) {
        if (control.mode === "wide") {
            nodes.controlClip = [0, 0, panes.controlPane.w, panes.controlPane.h];
            nodes.controlDocument = rect(control.document);
            control.groups.forEach((group) => {
                nodes[`control.group${group.index}`] = rect(group);
                group.children.forEach((child) => {
                    nodes[`control.group${group.index}.child${child.index}`] = rect(child);
                });
            });
        } else {
            nodes.controlDocument = rect(control.document);
            const origin = control.origin ?? { x: 0, y: 0 };
            for (const [name, slot] of Object.entries(control.slots)) {
                if (name === "exif" || name === "commandSegments") continue;
                if (!slot) continue;
                nodes[`control.${name}`] = [
                    origin.x + slot.x,
                    origin.y + slot.y,
                    slot.w,
                    slot.h,
                ];
                if (slot.visual) {
                    nodes[`control.${name}Visual`] = [
                        origin.x + slot.visual.x,
                        origin.y + slot.visual.y,
                        slot.visual.w,
                        slot.visual.h,
                    ];
                }
            }
            control.slots.commandSegments?.forEach((segment) => {
                nodes[`control.command${segment.index}`] = [
                    origin.x + segment.x,
                    origin.y + segment.y,
                    segment.w,
                    segment.h,
                ];
            });
        }
    }
    if (analysis) {
        analysis.tiles.forEach((tile) => {
            nodes[`analysis.tile${tile.index}`] = rect(tile);
        });
    }
    if (similarityPanel) nodes["similarity.panel"] = rect(similarityPanel);
    if (nav?.visible) {
        nodes["phone.navPrevious"] = rect(nav.previous);
        nodes["phone.navNext"] = rect(nav.next);
    }
    if (form === "phone") nodes["phone.form"] = [0, 0, width, height];
    return nodes;
}

function rect(frame) {
    return [frame.x, frame.y, frame.w, frame.h];
}

function clampWindowRect(frame, width, height) {
    const limitW = Math.max(1, width);
    const limitH = Math.max(1, height);
    const w = Math.max(1, Math.min(frame.w, limitW));
    const h = Math.max(1, Math.min(frame.h, limitH));
    return {
        x: Math.max(0, Math.min(frame.x, limitW - w)),
        y: Math.max(0, Math.min(frame.y, limitH - h)),
        w,
        h,
    };
}
