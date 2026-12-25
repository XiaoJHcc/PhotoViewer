/**
 * 控制栏几何（TOOLBAR-01/02/03/05/08、RATING-07、SHELL-08/09/12）。
 * 宽形态：EXIF → 评分 → 命令，按钮边长取 shell.glass.button.size，整组换行/换列、居中、溢出滚动；mac 配置档评分恒为展开态。
 * 手机形态：槽位随生效命令（0–3）变化，不换行/不换列/不滚动；展开态评分取 rating.control 槽位与端点内缩公式，紧凑态按剩余宽度、厚度取 shell.glass.button.size。
 * 矩形相对控制栏宿主；EXIF 块内项相对块。
 */

import { PHONE_COMMAND_LIMIT } from "../settings.js";

export const RATING_COUNT = 6;

function glass(t) {
    return t("shell.glass.button.size");
}

export function ratingMainLength(t) {
    return RATING_COUNT * t("rating.control.slot") + t("rating.control.endInset") * 2;
}

export function exifItemWidth(t) {
    return t("toolbar.exif.item.width");
}

// TOOLBAR-05：竖排无衬底变体与玻璃按钮同宽，横排取 toolbar.exif.item.width 项目宽。
export function exifColumnWidth(t) {
    return t("shell.glass.button.size");
}

export function exifItemHeight(t) {
    return t("toolbar.exif.item.height");
}

export function compactRatingLength(t) {
    return t("rating.compact.minLength");
}

/**
 * 紧凑态星簇相邻条目的中心距（RATING-07）：五颗星，冲突时最前加警示三角。
 * 首末条目中心落在胶囊两端半圆的圆心，其间等距且不超过展开态格宽。
 */
export function compactRatingStep(length, conflict, t) {
    const thickness = t("shell.glass.button.size");
    const count = conflict ? RATING_COUNT : RATING_COUNT - 1;
    return count > 1
        ? Math.min(t("rating.control.slot"), Math.max(0, length - thickness) / (count - 1))
        : 0;
}

/**
 * 紧凑态视觉呈现判定（RATING-07）：星簇相邻条目中心距达到 rating.compact.clusterMinStep 时保持星簇，
 * 否则图标堆叠过密，切换为单图标加数字（"badge"）。
 */
export function resolveCompactRatingStyle(length, conflict, t) {
    return compactRatingStep(length, conflict, t) >= t("rating.compact.clusterMinStep") - 1e-6
        ? "cluster"
        : "badge";
}

/**
 * 紧凑态星簇的字形中心（RATING-07）：五颗星，冲突时最前加警示三角。
 * 首末条目中心落在胶囊两端半圆的圆心，其间等距且不超过展开态格宽；胶囊过短时允许叠压。
 * 横排从左到右、竖排从下到上依次为三角（冲突时）与 1–5 号星。
 */
export function compactRatingGlyphCenters(length, conflict, axis, t) {
    const count = conflict ? RATING_COUNT : RATING_COUNT - 1;
    const step = compactRatingStep(length, conflict, t);
    const centers = [];
    for (let value = 0; value < RATING_COUNT; value += 1) {
        if (value === 0 && !conflict) continue;
        const item = conflict ? value : value - 1;
        const offset = (item - (count - 1) / 2) * step;
        centers.push({
            value,
            main: length / 2 + (axis === "vertical" ? -offset : offset),
        });
    }
    return centers;
}

export function phoneCommandLength(count, t) {
    return count > 0 ? count * t("shell.phone.command.size") : 0;
}

export function exifMainLength(kind, count, axis, t) {
    if (kind === "exif") {
        // TOOLBAR-05：竖排一律无衬底，只剩整项与项距，不占块内边距。
        if (axis === "vertical") {
            const itemHeight = exifItemHeight(t);
            return count > 0 ? count * itemHeight + (count - 1) * t("toolbar.exif.item.spacing") : 0;
        }
        const padding = t("toolbar.exif.padding");
        return count > 0
            ? padding * 2 + count * exifItemWidth(t) + (count - 1) * t("toolbar.exif.item.spacing")
            : 0;
    }
    if (kind === "rating") return ratingMainLength(t);
    return count > 0 ? count * glass(t) + (count - 1) * t("toolbar.command.spacing") : 0;
}

export function groupMainLength(kind, count, axis, t) {
    return exifMainLength(kind, count, axis, t);
}

function exifChildFrames(kind, count, axis, t, blockCross) {
    const frames = [];
    const itemWidth = exifItemWidth(t);
    const columnWidth = exifColumnWidth(t);
    const itemHeight = exifItemHeight(t);
    const spacing = t("toolbar.exif.item.spacing");
    // TOOLBAR-05：无衬底纵排与玻璃按钮同宽，和同列按钮、星级控件共用左右边线。
    if (axis === "vertical") {
        for (let index = 0; index < count; index += 1) {
            frames.push({
                kind,
                index,
                x: 0,
                y: index * (itemHeight + spacing),
                w: columnWidth,
                h: itemHeight,
            });
        }
        return frames;
    }
    const padding = t("toolbar.exif.padding");
    for (let index = 0; index < count; index += 1) {
        frames.push({
            kind,
            index,
            x: padding + index * (itemWidth + spacing),
            y: 0,
            w: itemWidth,
            h: blockCross,
        });
    }
    return frames;
}

function ratingChildFrames(axis, t, { compact = false, length = ratingMainLength(t) } = {}) {
    const cross = glass(t);
    const frames = [];
    if (compact) {
        const step = length / RATING_COUNT;
        for (let star = 0; star < RATING_COUNT; star += 1) {
            const order = axis === "vertical" ? RATING_COUNT - 1 - star : star;
            frames.push({
                kind: "rating",
                index: star,
                x: axis === "vertical" ? 0 : order * step,
                y: axis === "vertical" ? order * step : 0,
                w: axis === "vertical" ? cross : step,
                h: axis === "vertical" ? step : cross,
            });
        }
        return frames;
    }
    const slot = t("rating.control.slot");
    const inset = t("rating.control.endInset");
    for (let star = 0; star < RATING_COUNT; star += 1) {
        const order = axis === "vertical" ? RATING_COUNT - 1 - star : star;
        frames.push({
            kind: "rating",
            index: star,
            x: axis === "vertical" ? 0 : inset + order * slot,
            y: axis === "vertical" ? inset + order * slot : 0,
            w: axis === "vertical" ? cross : slot,
            h: axis === "vertical" ? slot : cross,
        });
    }
    return frames;
}

function commandChildFrames(count, axis, t) {
    const size = glass(t);
    const spacing = t("toolbar.command.spacing");
    const frames = [];
    for (let index = 0; index < count; index += 1) {
        const offset = index * (size + spacing);
        frames.push({
            kind: "command",
            index,
            x: axis === "vertical" ? 0 : offset,
            y: axis === "vertical" ? offset : 0,
            w: size,
            h: size,
        });
    }
    return frames;
}

export function computeControlBar(spec, t) {
    const {
        axis,
        mainSize,
        exifCount = 0,
        showRating = true,
        commandCount = 0,
        crossNear = t("toolbar.padding"),
        crossFar = t("toolbar.padding"),
    } = spec;
    const padding = t("toolbar.padding");
    const spacing = t("toolbar.group.spacing");
    const available = mainSize - padding * 2;
    // TOOLBAR-03：桌面端评分恒为展开态，空间不足由整组换行/换列或滚动吸收。
    const specs = [];
    if (exifCount > 0) specs.push({ kind: "exif", count: exifCount });
    if (showRating) {
        specs.push({
            kind: "rating",
            count: RATING_COUNT,
            compact: false,
            length: ratingMainLength(t),
        });
    }
    if (commandCount > 0) specs.push({ kind: "command", count: commandCount });

    const lines = [];
    let current = null;
    for (const item of specs) {
        const length = item.length ?? exifMainLength(item.kind, item.count, axis, t);
        const cross = item.kind === "exif" && axis === "vertical" ? exifColumnWidth(t) : glass(t);
        if (current && current.length + spacing + length > available) {
            lines.push(current);
            current = null;
        }
        if (!current) current = { length: 0, cross: 0, mainStart: 0, crossStart: 0, groups: [] };
        current.length += (current.groups.length ? spacing : 0) + length;
        current.groups.push({ ...item, length, cross });
        current.cross = Math.max(current.cross, cross);
    }
    if (current) lines.push(current);

    const groups = [];
    let crossCursor = crossNear;
    let mainExtent = padding;
    for (const line of lines) {
        line.mainStart = Math.max(padding, (mainSize - line.length) / 2);
        line.crossStart = crossCursor;
        let cursor = line.mainStart;
        for (const item of line.groups) {
            const cross = item.cross ?? glass(t);
            const children = item.kind === "exif"
                ? exifChildFrames(item.kind, item.count, axis, t, cross)
                : item.kind === "rating"
                    ? ratingChildFrames(axis, t, { compact: item.compact, length: item.length })
                    : commandChildFrames(item.count, axis, t);
            const crossOffset = (line.cross - cross) / 2;
            for (const child of children) {
                if (axis === "vertical") child.x += crossOffset;
                else child.y += crossOffset;
            }
            groups.push({
                kind: item.kind,
                index: groups.length,
                length: item.length,
                cross,
                compact: Boolean(item.compact),
                x: axis === "vertical" ? crossCursor : cursor,
                y: axis === "vertical" ? cursor : crossCursor,
                w: axis === "vertical" ? line.cross : item.length,
                h: axis === "vertical" ? item.length : line.cross,
                children,
            });
            cursor += item.length + spacing;
        }
        mainExtent = Math.max(mainExtent, cursor - spacing);
        crossCursor += line.cross + spacing;
    }

    const empty = groups.length === 0;
    const documentCross = empty ? crossNear + crossFar : crossCursor - spacing + crossFar;
    const documentMain = empty ? padding * 2 : Math.max(mainSize, mainExtent + padding);
    const document = axis === "vertical"
        ? { x: 0, y: 0, w: documentCross, h: documentMain }
        : { x: 0, y: 0, w: documentMain, h: documentCross };
    return {
        mode: "wide",
        axis,
        mainSize,
        document,
        paneCross: documentCross,
        groups,
        lines,
        overflow: documentMain > mainSize,
        empty,
    };
}

function verticalStack(entries, mainSize, t, offset = 0) {
    const spacing = t("toolbar.group.spacing");
    const total = entries.reduce((sum, entry) => sum + entry.h, 0) + spacing * Math.max(0, entries.length - 1);
    let cursor = offset + Math.max(0, (mainSize - total) / 2);
    for (const entry of entries) {
        entry.y = cursor;
        cursor += entry.h + spacing;
    }
    return total;
}

export function computePhoneControl(spec, t) {
    const {
        orientation,
        width,
        height,
        controlLeft = t("shell.phone.edgeMargin"),
        controlRight = t("shell.phone.edgeMargin"),
        exifCount = 0,
        showRating = true,
        showNavigation = true,
        commandCount: requestedCommands = 0,
        safeTop = 0,
        safeBottom = 0,
        safe = null,
    } = spec;
    const button = glass(t);
    const commandSize = t("shell.phone.command.size");
    const gap = t("shell.glass.group.gap");
    const compactMin = compactRatingLength(t);
    const expanded = ratingMainLength(t);
    const pairLength = button * 2;
    const requestedCount = Math.max(0, Math.min(PHONE_COMMAND_LIMIT, requestedCommands));

    if (orientation === "portrait") {
        const slots = {};
        const showNav = Boolean(showNavigation);
        const navEnd = showNav ? controlLeft + pairLength : controlLeft;
        // SHELL-08：右组先保边距，边距与组距不可兼得时钳制到左组末端；实放不下才收可选命令。
        const portraitCommandX = (length) => {
            const normal = width - controlRight - length;
            return normal >= navEnd ? normal : Math.max(normal, navEnd);
        };
        const fitsPortrait = (count) => count === 0
            || portraitCommandX(count * commandSize) + count * commandSize <= width;
        let commandCount = requestedCount;
        while (commandCount > 0 && !fitsPortrait(commandCount)) commandCount -= 1;
        const commandLength = phoneCommandLength(commandCount, t);
        if (showNav) {
            slots.previous = { x: controlLeft, y: 0, w: button, h: button };
            slots.next = { x: controlLeft + button, y: 0, w: button, h: button };
        }
        const commandX = commandCount > 0
            ? portraitCommandX(commandLength)
            : Math.max(controlLeft, width - controlRight);
        if (commandCount > 0) {
            // SHELL-08：可选命令合体靠右，段与段共用一个胶囊；无命令时不留槽位与组距。
            const commandY = (button - commandSize) / 2;
            slots.command = { x: commandX, y: commandY, w: commandLength, h: commandSize };
            slots.commandSegments = Array.from({ length: commandCount }, (_, index) => ({
                index,
                x: commandX + index * commandSize,
                y: commandY,
                w: commandSize,
                h: commandSize,
            }));
        }
        const ratingStart = showNav ? controlLeft + pairLength + gap : controlLeft;
        const rightStart = commandCount > 0 ? commandX : width - controlRight;
        const slotWidth = Math.max(0, rightStart - (commandCount > 0 ? gap : 0) - ratingStart);
        if (showRating) {
            const compact = slotWidth < expanded;
            const visualWidth = compact ? slotWidth : expanded;
            const slotX = Math.min(ratingStart, rightStart);
            slots.rating = {
                x: slotX,
                y: 0,
                w: slotWidth,
                h: button,
                compact,
                visual: {
                    x: slotX + (slotWidth - visualWidth) / 2,
                    y: 0,
                    w: visualWidth,
                    h: button,
                },
                children: ratingChildFrames("horizontal", t, { compact, length: visualWidth }),
            };
        }
        return {
            mode: "phone",
            orientation,
            axis: "horizontal",
            slots,
            document: { x: 0, y: 0, w: width, h: button },
            overflow: false,
        };
    }

    const slots = {};
    const commandCount = requestedCount;
    const commandLength = phoneCommandLength(commandCount, t);
    // SHELL-09：手机形态外缘统一取 shell.phone.rowInset，同列组距仍取 toolbar.group.spacing；
    // 控制列内容避开上下系统安全区，避免顶/底安全区非零时挤压内容。
    const exterior = t("shell.phone.rowInset");
    const resolvedSafeTop = Math.max(0, Number(safeTop) || Number(safe?.top) || 0);
    const resolvedSafeBottom = Math.max(0, Number(safeBottom) || Number(safe?.bottom) || 0);
    const topInset = resolvedSafeTop + exterior;
    const bottomInset = resolvedSafeBottom + exterior;
    const inner = Math.max(0, height - topInset - bottomInset);
    const groupSpacing = t("toolbar.group.spacing");
    const itemHeight = exifItemHeight(t);
    const itemSpacing = t("toolbar.exif.item.spacing");
    const itemStep = itemHeight + itemSpacing;
    // TOOLBAR-05：无衬底透明容器与玻璃按钮同宽，项目内容在按钮内截断。
    const exifCross = exifColumnWidth(t);
    const exifX = 0;
    // TOOLBAR-02：仅显示评分时为评分保留紧凑最短长度；关闭评分或没有命令时对应保留与组距一起释放。
    const reservedRating = showRating ? compactMin : 0;
    const commandGroups = commandCount > 0 ? 1 : 0;
    const baseGroups = commandGroups + (showRating ? 1 : 0);
    const exifBudget = inner - commandLength - reservedRating - groupSpacing * baseGroups;
    let exifVisible = 0;
    if (exifCount > 0 && exifBudget >= itemHeight) {
        exifVisible = Math.min(exifCount, Math.floor((exifBudget + itemSpacing) / itemStep));
    }
    const exifLength = exifVisible > 0 ? exifVisible * itemHeight + (exifVisible - 1) * itemSpacing : 0;
    const groupCount = (exifVisible > 0 ? 1 : 0) + (showRating ? 1 : 0) + commandGroups;
    const spacingTotal = groupSpacing * Math.max(0, groupCount - 1);
    const ratingAvailable = inner - exifLength - commandLength - spacingTotal;
    const ratingHeight = showRating ? Math.min(expanded, Math.max(0, ratingAvailable)) : 0;
    const entries = [];
    if (exifVisible > 0) {
        entries.push({
            kind: "exif",
            h: exifLength,
            items: Array.from({ length: exifVisible }, (_, index) => ({
                index,
                x: 0,
                y: index * itemStep,
                w: exifCross,
                h: itemHeight,
            })),
        });
    }
    if (showRating) entries.push({ kind: "rating", h: ratingHeight, compact: ratingHeight < expanded });
    // SHELL-09：可选命令竖排合体在控制列末端，顺序从上到下，零项时整组移除。
    if (commandCount > 0) entries.push({ kind: "command", h: commandLength });
    verticalStack(entries, inner, t, topInset);
    for (const entry of entries) {
        if (entry.kind === "exif") {
            slots.exif = { x: exifX, y: entry.y, w: exifCross, h: entry.h, items: entry.items };
        } else if (entry.kind === "rating") {
            slots.rating = {
                x: 0,
                y: entry.y,
                w: button,
                h: entry.h,
                compact: entry.compact,
                visual: { x: 0, y: entry.y, w: button, h: entry.h },
                children: ratingChildFrames("vertical", t, { compact: entry.compact, length: entry.h }),
            };
        } else if (entry.kind === "command") {
            const commandX = (button - commandSize) / 2;
            slots.command = { x: commandX, y: entry.y, w: commandSize, h: commandLength };
            slots.commandSegments = Array.from({ length: commandCount }, (_, index) => ({
                index,
                x: commandX,
                y: entry.y + index * commandSize,
                w: commandSize,
                h: commandSize,
            }));
        }
    }
    return {
        mode: "phone",
        orientation,
        axis: "vertical",
        slots,
        document: { x: 0, y: 0, w: button, h: height },
        overflow: false,
    };
}
