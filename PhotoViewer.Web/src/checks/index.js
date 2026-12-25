/**
 * 页内行为检查（?check=<模块|all>）：用真实 DOM 事件驱动壳层，按设计 ID 汇总到浮层、console 与
 * globalThis.pvCheckResult。每条检查前重置到已知默认场景（harbor、宽形态、auto、减少动态效果开），
 * 故障照片按字段查找而不是写死文件名。
 *
 * 覆盖：FILM / FILTER / RATING / MENU / INPUT / IMAGE / TOOLBAR / STATE / ANALYSIS / SIM / EDITION / OPEN / SHELL。
 */

import { displayStars, hasRatingConflict, ratingSources, ratingWriteBlockReason, representativeRating } from "../core/rating.js";
import { formatTakenShort } from "../core/exifformat.js";
import { createTokens } from "../core/tokens.js";
import {
    DESKTOP_RATING_MULTI_FILTERS,
    DESKTOP_RATING_QUICK_FILTERS,
    ratingFilterCount,
    ratingFilterLabel,
} from "../core/filter.js";
import { computeLayout, approximateTextWidth } from "../core/layout/index.js";
import { ratingSourcesMetrics, ratingSourcesHeight } from "../core/layout/ratingpopover.js";
import { codepoint } from "../shell/icons.js";

const MODULES = ["film", "filter", "rating", "menu", "input", "image", "toolbar", "state", "analysis", "similarity", "edition", "open", "shell", "mac"];

const KEY_OF = {
    ArrowLeft: "ArrowLeft",
    ArrowRight: "ArrowRight",
    ArrowUp: "ArrowUp",
    ArrowDown: "ArrowDown",
    Escape: "Escape",
    Enter: "Enter",
    Backquote: "`",
    Equal: "=",
    Minus: "-",
    KeyZ: "z",
    KeyF: "f",
    KeyE: "e",
    Digit0: "0",
    Digit1: "1",
    Digit2: "2",
    Digit3: "3",
    Digit4: "4",
    Digit5: "5",
};

function fluentFontLoaded(family) {
    return [...document.fonts].some((face) => face.family === family && face.status === "loaded");
}

function assertIconAnchor(h, slot, host, label) {
    const cell = slot.querySelector(".pv-icon-glyph");
    h.assert(cell !== null, `${label} 缺少 Fluent 设计单元`);
    const slotRect = slot.getBoundingClientRect();
    const hostRect = host.getBoundingClientRect();
    const cellRect = cell.getBoundingClientRect();
    const slotCenter = [slotRect.left + slotRect.width / 2, slotRect.top + slotRect.height / 2];
    const hostCenter = [hostRect.left + hostRect.width / 2, hostRect.top + hostRect.height / 2];
    const cellCenter = [cellRect.left + cellRect.width / 2, cellRect.top + cellRect.height / 2];
    for (let axis = 0; axis < 2; axis += 1) {
        h.assert(Math.abs(slotCenter[axis] - hostCenter[axis]) <= 0.5,
            `${label} 图标槽未对齐按钮中心：${slotCenter} ≠ ${hostCenter}`);
        h.assert(Math.abs(cellCenter[axis] - slotCenter[axis]) <= 0.1,
            `${label} Fluent 设计锚点未对齐槽中心：${cellCenter} ≠ ${slotCenter}`);
    }
    const expectedCell = parseFloat(getComputedStyle(slot).fontSize) * 1.2;
    h.assert(Math.abs(cellRect.width - expectedCell) <= 0.1 && Math.abs(cellRect.height - expectedCell) <= 0.1,
        `${label} Fluent 设计单元 ${cellRect.width}×${cellRect.height} ≠ ${expectedCell}`);
}

// 令牌颜色是 #AARRGGBB，getComputedStyle 返回 rgb()/rgba()；逐通道比较，允许 1/255 的取整误差。
function parseColor(value) {
    const source = String(value ?? "").trim();
    if (source.startsWith("#")) {
        const hex = source.slice(1);
        const alpha = hex.length === 8 ? parseInt(hex.slice(0, 2), 16) / 255 : 1;
        const body = hex.length === 8 ? hex.slice(2) : hex;
        return {
            r: parseInt(body.slice(0, 2), 16),
            g: parseInt(body.slice(2, 4), 16),
            b: parseInt(body.slice(4, 6), 16),
            a: alpha,
        };
    }
    // color-mix 的计算值在 Chromium 里是 color(srgb r g b / a)，分量是 0–1。
    const srgb = /^color\(srgb\s+([\d.]+)\s+([\d.]+)\s+([\d.]+)\s*(?:\/\s*([\d.]+))?\)$/.exec(source);
    if (srgb) {
        return {
            r: Math.round(parseFloat(srgb[1]) * 255),
            g: Math.round(parseFloat(srgb[2]) * 255),
            b: Math.round(parseFloat(srgb[3]) * 255),
            a: srgb[4] === undefined ? 1 : parseFloat(srgb[4]),
        };
    }
    const match = /rgba?\(([^)]+)\)/.exec(source);
    if (!match) return null;
    const parts = match[1].split(/[,/\s]+/).filter(Boolean).map(Number);
    return { r: parts[0], g: parts[1], b: parts[2], a: parts[3] ?? 1 };
}

function cssRule(fragment) {
    let fallback = null;
    for (const sheet of document.styleSheets) {
        let rules = null;
        try {
            rules = sheet.cssRules;
        } catch {
            continue;
        }
        for (const rule of rules) {
            if (!rule.selectorText) continue;
            // 先找完整选择器，避免 `:active` 命中带 `::after` 的同名前缀规则。
            if (rule.selectorText.split(",").some((selector) => selector.trim() === fragment)) return rule;
            if (fallback === null && rule.selectorText.includes(fragment)) fallback = rule;
        }
    }
    return fallback;
}

// 同一选择器可能先出现在合并声明里，按属性继续找真正声明该属性的规则。
function cssRuleProperty(fragment, property) {
    for (const sheet of document.styleSheets) {
        let rules = null;
        try {
            rules = sheet.cssRules;
        } catch {
            continue;
        }
        for (const rule of rules) {
            if (!rule.selectorText) continue;
            if (!rule.selectorText.split(",").some((selector) => selector.trim() === fragment)) continue;
            const value = rule.style.getPropertyValue(property);
            if (value) return value;
        }
    }
    return "";
}

// 把产品样式里的 :hover / :active 换成临时 class，读一次真实计算值后立即撤掉（仅检查使用）。
function computedState(node, fragment, { pseudo = null, state = ":hover" } = {}) {
    const rule = cssRule(fragment);
    if (!rule) return null;
    const marker = "pv-check-forced-state";
    const selector = rule.selectorText.replaceAll(state, `.${marker}`);
    const style = document.createElement("style");
    style.textContent = `${selector} { ${rule.style.cssText} }`;
    document.head.append(style);
    node.classList.add(marker);
    const target = pseudo ? getComputedStyle(node, pseudo) : getComputedStyle(node);
    const snapshot = {
        backgroundColor: target.backgroundColor,
        backgroundImage: target.backgroundImage,
        color: target.color,
        borderTopColor: getComputedStyle(node).borderTopColor,
        width: target.width,
        height: target.height,
        borderRadius: target.borderTopLeftRadius,
        outlineColor: target.outlineColor,
        outlineStyle: target.outlineStyle,
        outlineWidth: target.outlineWidth,
        outlineOffset: target.outlineOffset,
    };
    node.classList.remove(marker);
    style.remove();
    return snapshot;
}

function colorMatches(actual, expected, opacity) {
    const a = parseColor(actual);
    const b = parseColor(expected);
    if (!a || !b) return false;
    return Math.abs(a.r - b.r) <= 1 && Math.abs(a.g - b.g) <= 1
        && Math.abs(a.b - b.b) <= 1 && Math.abs(a.a - (opacity ?? b.a)) <= 0.01;
}

// 带自身 alpha 的颜色乘表面不透明度后叠在背景上：比较三通道与 b.a × opacity。
function colorMatchesAlpha(actual, expected, opacity) {
    const a = parseColor(actual);
    const b = parseColor(expected);
    if (!a || !b) return false;
    return Math.abs(a.r - b.r) <= 1 && Math.abs(a.g - b.g) <= 1
        && Math.abs(a.b - b.b) <= 1 && Math.abs(a.a - b.a * opacity) <= 0.01;
}

function cssNumbers(color) {
    const value = parseColor(color);
    return value ? `${value.r}, ${value.g}, ${value.b}` : "";
}

// TOOLBAR-10@web：一层方向性玻璃描边由不参与布局的伪元素绘制，135° 两端亮、中间暗。
function ringStyle(node, pseudo = "::before") {
    const style = getComputedStyle(node, pseudo);
    return {
        content: style.content,
        padding: parseFloat(style.paddingTop),
        radius: style.borderTopLeftRadius,
        backgroundImage: style.backgroundImage,
        maskImage: style.maskImage || style.webkitMaskImage || "",
        maskComposite: style.maskComposite || style.webkitMaskComposite || "",
        zIndex: style.zIndex,
    };
}

// 弹层静态软阴影：只校验静态投影的偏移、模糊与半透明黑色，不引入动效。
function assertPopupShadow(h, node, message, t) {
    const shadow = getComputedStyle(node).boxShadow;
    h.assert(shadow !== "none"
        && shadow.includes(`0px ${t("popup.shadow.offsetY")}px ${t("popup.shadow.blur")}px`),
    `${message}缺少静态软阴影：${shadow}`);
    h.assert(shadow.includes(cssNumbers(t("color.popup.shadow"))), `${message}阴影色 ${shadow}`);
}

function assertGlassRing(h, node, message) {
    const ring = ringStyle(node);
    h.assert(ring.content !== "none" && ring.content !== "normal", `${message}缺少玻璃描边伪元素`);
    h.assert(ring.backgroundImage.includes("135deg") && ring.backgroundImage.includes("linear-gradient"),
        `${message}描边不是方向性渐变：${ring.backgroundImage}`);
    h.assert(ring.maskImage.includes("linear-gradient")
        && (ring.maskComposite.includes("exclude") || ring.maskComposite.includes("xor")),
    `${message}描边未裁成单层边线：${ring.maskComposite}`);
    return ring;
}

// 状态层几何：inset 为四边内缩，radius 为左上圆角；用于区分整控件形状与内缩方块。
function stateLayer(node, pseudo = "::after") {
    const style = getComputedStyle(node, pseudo);
    return {
        inset: [style.top, style.right, style.bottom, style.left].map((value) => parseFloat(value)),
        radius: parseFloat(style.borderTopLeftRadius),
        width: parseFloat(style.width),
        height: parseFloat(style.height),
    };
}

// 整控件形状的状态层（独立圆钮 / 独立胶囊 / 窄宽单行胶囊）：inset 为 0，圆角跟随控件。
function assertFullShapeState(h, node, message) {
    const state = stateLayer(node);
    h.assert(state.inset.every((value) => Math.abs(value) <= 0.5),
        `${message}状态层未铺满控件：${state.inset}`);
    const radius = parseFloat(getComputedStyle(node).borderTopLeftRadius);
    h.assert(Math.abs(state.radius - radius) <= 0.5,
        `${message}状态层圆角 ${state.radius} ≠ 控件 ${radius}`);
    return state;
}

// ?check=all 的执行顺序：先读状态，再做会改变内存数据的提取，最后跑外壳持久化。
const CHECKS = [
    {
        id: "FILM-01",
        title: "点选/交换/评分不滚；导航/排序/筛选居中",
        async run(shell, h) {
            const { app } = shell;
            const cards = app.state.cards;
            h.assert(cards.length > 5, "harbor 卡片数不足");
            const targetIndex = 2;
            const node = h.filmCardAt(targetIndex);
            const before = h.filmOffset();
            h.click(node);
            await h.tick();
            h.assert(h.filmOffset() === before, `点选卡片改变了列表偏移：${before} → ${h.filmOffset()}`);
            h.assert(app.state.displayedId === cards[targetIndex].photo.id, "点选未切换当前照片");
            h.assert(h.currentFilmKey() === cards[targetIndex].key, "当前项高亮未跟随点选");

            h.key("ArrowRight");
            await h.tick(80);
            const nextIndex = h.cardIndex(app.state.displayedId);
            const expected = h.expectedCenter(nextIndex);
            h.assert(Math.abs(h.filmOffset() - expected) <= 1, `→ 后偏移 ${h.filmOffset()} ≠ 期望 ${expected}`);

            const offsetAfterNav = h.filmOffset();
            h.key("KeyZ");
            await h.tick(80);
            h.assert(app.state.displayedId === cards[targetIndex].photo.id, "Z 未切回上一张");
            h.assert(h.filmOffset() === offsetAfterNav, "切换上一张改变了列表偏移");

            const nextSort = app.state.sortKey === "taken" ? "name" : "taken";
            await h.openFilter("sort");
            h.click(h.menuItem(nextSort));
            await h.tick(80);
            h.assert(app.state.sortKey === nextSort, "排序未应用");
            const expectedAfterSort = h.expectedCenter(h.cardIndex(app.state.displayedId));
            h.assert(Math.abs(h.filmOffset() - expectedAfterSort) <= 1,
                `排序后偏移 ${h.filmOffset()} ≠ 当前项中心 ${expectedAfterSort}`);
            const offsetAfterSort = h.filmOffset();
            h.key("Escape");
            await h.tick(40);

            const displayBeforeStar = app.state.displayedId;
            // 排序定位后胶片栏只渲染当前项附近卡片，点星目标必须从已渲染项里挑。
            const starCard = h.domAll(".pv-card", h.filmScroller())
                .find((node) => node.querySelector(".pv-card-surface.is-current") === null);
            h.assert(starCard, "胶片栏没有可点星的非当前卡片");
            h.click(starCard.querySelectorAll(".pv-card-star")[4]);
            await h.tick(120);
            h.assert(app.state.displayedId === displayBeforeStar, "点卡片星级切换了当前照片");
            h.assert(h.filmOffset() === offsetAfterSort, "点卡片星级改变了列表偏移");

            const displayedCard = app.state.cards.find((card) => card.photo.id === displayBeforeStar);
            const rating = displayedCard.photo.rating;
            const filterId = rating >= 1 && rating <= 5 ? String(rating) : "none";
            await h.openFilter("rating");
            h.click(h.menuItem(filterId));
            await h.tick(80);
            h.assert(app.state.ratingFilters.includes(filterId), "星级筛选未应用");
            h.key("Escape");
            await h.tick(40);
            h.assert(app.state.displayedId === displayBeforeStar, "星级筛选切换了当前照片");
            const expectedAfterFilter = h.expectedCenter(h.cardIndex(app.state.displayedId));
            h.assert(Math.abs(h.filmOffset() - expectedAfterFilter) <= 1,
                `筛选后偏移 ${h.filmOffset()} ≠ 当前项中心 ${expectedAfterFilter}`);
        },
    },
    {
        id: "FILM-02",
        title: "定位目标 = 卡片起点 + (卡片长 − 视口长)/2，首尾夹取且不环绕",
        async run(shell, h) {
            const { app } = shell;
            const cards = app.state.cards;
            app.selectCard(cards[1].photo.id);
            await h.tick(60);
            h.key("ArrowLeft");
            await h.tick(80);
            h.assert(app.state.displayedId === cards[0].photo.id, "← 未到达首张");
            h.assert(h.filmOffset() === 0, `首张定位偏移 ${h.filmOffset()} ≠ 0`);
            h.key("ArrowLeft");
            await h.tick(80);
            h.assert(app.state.displayedId === cards[0].photo.id, "首张再按 ← 发生了环绕");
            h.assert(h.filmOffset() === 0, `首张重复定位偏移 ${h.filmOffset()} ≠ 0`);

            app.selectCard(cards[cards.length - 3].photo.id);
            await h.tick();
            h.key("ArrowRight");
            await h.tick(80);
            h.key("ArrowRight");
            await h.tick(120);
            const last = cards[cards.length - 1];
            h.assert(app.state.displayedId === last.photo.id, "→ 未到达末张");
            const max = h.filmMaxOffset();
            h.assert(Math.abs(h.filmOffset() - max) <= 1, `末张偏移 ${h.filmOffset()} ≠ max ${max}`);
            const settled = h.filmOffset();
            h.key("ArrowRight");
            await h.tick(100);
            h.assert(app.state.displayedId === last.photo.id, "末张再按 → 发生了环绕");
            h.assert(h.filmOffset() === settled, "端点重复请求改变了偏移");
        },
    },
    {
        id: "FILM-03",
        title: "定位动画可被滚轮接管，停在用户位置",
        async run(shell, h) {
            const { app } = shell;
            shell.setReducedMotion(false);
            shell.setWindowSize(700, 850);
            await h.tick(120);
            h.assert(app.state.layout.layoutMode === "row", "700×850 未进入行布局");
            const cards = app.state.cards;
            app.selectCard(cards[0].photo.id);
            await h.tick(60);
            for (let index = 0; index < 4; index += 1) h.key("ArrowRight");
            const targetIndex = h.cardIndex(app.state.displayedId);
            const target = h.expectedCenter(targetIndex);
            h.assert(Math.abs(target - h.filmOffset()) > 20, "动画距离过小，无法验证接管");
            h.assert(app.filmAnimating, "按 → 后定位动画未开始");
            h.wheel(h.filmScroller(), { deltaY: 3, deltaMode: 1 });
            const takenOver = h.filmOffset();
            await h.wait(500);
            const final = h.filmOffset();
            h.assert(!app.filmAnimating, "滚轮接管后动画仍在播放");
            h.assert(Math.abs(final - takenOver) <= 2, `滚轮接管后位置继续漂移：${takenOver} → ${final}`);
            h.assert(Math.abs(final - target) > 2, `最终位置仍等于动画终点 ${target}，接管失败`);
        },
    },
    {
        id: "FILM-04",
        title: "隐藏再显示、行/列切换后显式定位当前项",
        async run(shell, h) {
            const { app } = shell;
            shell.setWindowSize(700, 850);
            await h.tick(120);
            h.assert(app.state.layout.layoutMode === "row", "700×850 未进入行布局");
            const targetIndex = 12;
            app.selectCard(app.state.cards[targetIndex].photo.id);
            await h.tick(60);
            h.filmScroller().scrollLeft = 0;
            await h.tick(60);

            await h.openMainMenu();
            h.click(h.menuItem("film"));
            await h.tick(120);
            h.assert(app.state.panes.film === false, "菜单未隐藏胶片栏");
            h.assert(document.querySelector(".pv-pane-file").hidden, "文件栏仍可见");

            await h.openMainMenu();
            h.click(h.menuItem("film"));
            await h.tick(160);
            h.assert(app.state.panes.film === true, "菜单未重新显示胶片栏");
            const expectedX = h.expectedCenter(targetIndex, "x");
            h.assert(Math.abs(h.filmOffset() - expectedX) <= 1, `重新显示后偏移 ${h.filmOffset()} ≠ ${expectedX}`);

            shell.setWindowSize(1200, 850);
            await h.tick(160);
            h.assert(app.state.layout.layoutMode === "col", "1200×850 未进入列布局");
            const expectedY = h.expectedCenter(targetIndex, "y");
            h.assert(Math.abs(h.filmOffset() - expectedY) <= 1, `换列后偏移 ${h.filmOffset()} ≠ ${expectedY}`);

            shell.setWindowSize(700, 850);
            await h.tick(160);
            const expectedBack = h.expectedCenter(targetIndex, "x");
            h.assert(Math.abs(h.filmOffset() - expectedBack) <= 1, `换回行后偏移 ${h.filmOffset()} ≠ ${expectedBack}`);
        },
    },
    {
        id: "FILM-04b",
        title: "纵向胶片栏滑块可拖动：列布局与手机横屏都按 y 轴更新偏移",
        async run(shell, h) {
            const { app } = shell;
            async function dragThumb(label) {
                const scroller = h.filmScroller();
                const rect = scroller.getBoundingClientRect();
                h.pointer(scroller, "pointerdown", rect.left + 6, rect.top + 6);
                await h.tick(30);
                const track = h.dom(".pv-film-scrollbar");
                h.assert(!track.hidden, `${label} 滚动条未出现`);
                const thumb = track.querySelector(".pv-film-scrollbar-thumb");
                const box = thumb.getBoundingClientRect();
                h.assert(box.height > 0, `${label} 滑块高度为 0`);
                const before = h.filmOffset();
                const x = box.left + box.width / 2;
                const y = box.top + box.height / 2;
                h.pointer(thumb, "pointerdown", x, y);
                h.pointer(thumb, "pointermove", x, y + 36);
                h.pointer(thumb, "pointerup", x, y + 36);
                await h.tick(60);
                h.assert(h.filmOffset() > before + 4, `${label} 拖动后偏移 ${h.filmOffset()} 未超过 ${before}`);
            }

            app.setLayoutModeOverride("col");
            shell.setWindowSize(1200, 850);
            app.openFolder("harbor", { target: app.state.cards[12]?.photo.id });
            await h.tick(160);
            h.assert(app.state.layout.film.axis === "y", "列布局胶片不是纵向");
            await dragThumb("列布局");

            app.setLayoutModeOverride("phone");
            shell.setSafeArea({ top: 0, right: 0, bottom: 0, left: 59 });
            shell.setWindowSize(844, 390);
            app.openFolder("harbor", { target: app.state.cards[12]?.photo.id });
            await h.tick(160);
            h.assert(app.state.layout.orientation === "landscape", "未进入手机横屏");
            h.assert(app.state.layout.film.axis === "y", "手机横屏胶片不是纵向");
            await dragThumb("手机横屏");
            shell.setSafeArea(null);
        },
    },
    {
        id: "FILM-04c",
        title: "宽列顶部渐糊覆盖筛选带，竖向滚动条从筛选带以下开始",
        async run(shell, h) {
            const { app } = shell;
            app.setLayoutModeOverride("col");
            shell.setWindowSize(1200, 850);
            await h.tick(120);
            const film = app.state.layout.film;
            const blur = h.dom(".pv-film-top-blur");
            const blurRect = blur.getBoundingClientRect();
            const scrollRect = h.filmScroller().getBoundingClientRect();
            h.assert(!blur.hidden, "宽形态列布局缺少顶部渐糊");
            h.assert(Math.abs(blurRect.top - scrollRect.top) <= 0.5
                && Math.abs(blurRect.height - film.lead) <= 0.5,
            `顶部渐糊范围 ${blurRect.top}/${blurRect.height} ≠ 筛选带 ${film.lead}`);
            h.assert(getComputedStyle(blur).backdropFilter === `blur(${shell.t("film.topEdgeBlur.radius")}px)`,
                `顶部模糊 ${getComputedStyle(blur).backdropFilter}`);
            h.assert(getComputedStyle(blur).pointerEvents === "none", "顶部渐糊拦截命中");
            const trackRect = h.dom(".pv-film-scrollbar").getBoundingClientRect();
            h.assert(trackRect.top >= scrollRect.top + film.lead - 0.5,
                `滚动条顶端穿入筛选带：${trackRect.top} < ${scrollRect.top + film.lead}`);

            app.setLayoutModeOverride("row");
            await h.tick(120);
            h.assert(blur.hidden, "行布局仍显示列布局顶部渐糊");
            app.setLayoutModeOverride("auto");
        },
    },
    {
        id: "FILM-04d",
        title: "手机横屏顶/底渐糊对齐停靠线，竖向滚动条上下避让",
        async run(shell, h) {
            const { app } = shell;
            app.setLayoutModeOverride("phone");
            shell.setSafeArea({ top: 0, right: 0, bottom: 0, left: 59 });
            shell.setWindowSize(844, 390);
            app.openFolder("harbor", { target: app.state.cards[12]?.photo.id });
            await h.tick(160);
            h.assert(app.state.layout.orientation === "landscape", "未进入手机横屏");
            h.assert(app.state.layout.nav.visible, "手机横屏缺少上下张");

            const film = app.state.layout.film;
            const scrollRect = h.filmScroller().getBoundingClientRect();
            const topBlur = h.dom(".pv-film-top-blur");
            const bottomBlur = h.dom(".pv-film-bottom-blur");
            const topRect = topBlur.getBoundingClientRect();
            h.assert(!topBlur.hidden, "手机横屏缺少顶部渐糊");
            h.assert(Math.abs(topRect.top - scrollRect.top) <= 0.5
                && Math.abs(topRect.height - film.lead) <= 0.5,
            `顶部渐糊范围 ${topRect.top}/${topRect.height} ≠ 停靠线 ${film.lead}`);
            h.assert(getComputedStyle(topBlur).backdropFilter === `blur(${shell.t("film.topEdgeBlur.radius")}px)`,
                `顶部模糊 ${getComputedStyle(topBlur).backdropFilter}`);
            h.assert(getComputedStyle(topBlur).pointerEvents === "none", "顶部渐糊拦截命中");
            const topMask = cssRuleProperty(".pv-film-top-blur", "mask-image")
                || cssRuleProperty(".pv-film-top-blur", "-webkit-mask-image");
            h.assert(topMask.includes("to bottom"), "顶部渐糊未向上过渡");

            const bottomRect = bottomBlur.getBoundingClientRect();
            h.assert(!bottomBlur.hidden, "上下张可见时缺少底部渐糊");
            h.assert(Math.abs(bottomRect.top - (scrollRect.bottom - film.trail)) <= 0.5
                && Math.abs(bottomRect.height - film.trail) <= 0.5,
            `底部渐糊范围 ${bottomRect.top}/${bottomRect.height} ≠ 末卡停靠线 ${film.trail}`);
            h.assert(getComputedStyle(bottomBlur).backdropFilter === `blur(${shell.t("film.topEdgeBlur.radius")}px)`,
                `底部模糊 ${getComputedStyle(bottomBlur).backdropFilter}`);
            h.assert(getComputedStyle(bottomBlur).pointerEvents === "none", "底部渐糊拦截命中");
            h.assert(getComputedStyle(bottomBlur).zIndex === "1", "底部渐糊未与文件栏宿主同层");
            const bottomMask = cssRuleProperty(".pv-film-bottom-blur", "mask-image")
                || cssRuleProperty(".pv-film-bottom-blur", "-webkit-mask-image");
            h.assert(bottomMask.includes("to top"), "底部渐糊未向下过渡");

            const track = h.dom(".pv-film-scrollbar");
            const trackRect = track.getBoundingClientRect();
            h.assert(!track.hidden, "手机横屏滚动条未出现");
            h.assert(trackRect.top >= scrollRect.top + film.lead - 0.5,
                `滚动条顶端穿入入口合体：${trackRect.top} < ${scrollRect.top + film.lead}`);
            h.assert(trackRect.bottom <= scrollRect.bottom - film.trail + 0.5,
                `滚动条底端穿入上下张：${trackRect.bottom} > ${scrollRect.bottom - film.trail}`);

            app.toggleNavigation();
            await h.tick(160);
            h.assert(!app.state.layout.nav.visible, "上下张未隐藏");
            h.assert(bottomBlur.hidden, "上下张隐藏后仍显示底部渐糊");
            const hiddenTrack = h.dom(".pv-film-scrollbar").getBoundingClientRect();
            h.assert(hiddenTrack.top >= scrollRect.top + film.lead - 0.5,
                `上下张隐藏后滚动条顶端穿入入口合体：${hiddenTrack.top}`);
            h.assert(hiddenTrack.bottom <= scrollRect.bottom + 0.5,
                `上下张隐藏后滚动条越过窗口底缘：${hiddenTrack.bottom}`);

            app.toggleNavigation();
            app.setLayoutModeOverride("auto");
            shell.setSafeArea(null);
            await h.tick(120);
        },
    },
    {
        id: "FILM-05",
        title: "当前项高亮跟随锚点；抖动徽标只在 shake=true",
        async run(shell, h) {
            const { app } = shell;
            h.assert(h.currentFilmKey() === h.cardByPhotoId(app.state.anchorId).key, "当前项高亮不在锚点上");

            h.dblclick(h.photoCanvas());
            await h.tick(80);
            await h.until(() => app.state.session.tier === "full", 6000);
            const currentCard = h.filmCardAt(h.cardIndex(app.state.displayedId));

            for (const node of h.domAll(".pv-card", h.filmScroller())) {
                const key = node.dataset.key;
                const card = app.state.cards.find((entry) => entry.key === key);
                if (!card) continue;
                const badge = node.querySelector(".pv-card-badge");
                h.assert(badge.hidden === (card.photo.shake !== true),
                    `${card.displayName} 抖动徽标可见性 ${!badge.hidden} 与 shake=${card.photo.shake} 不符`);
            }

            // FILM-05：无描边，选中态用白色半透明底板与黑色文字；大档圆角三级同心，抖动标位于缩略图右上角。
            const t = (name) => shell.t(name);
            const styleCard = currentCard;
            const currentSurface = styleCard.querySelector(".pv-card-surface");
            const currentSurfaceStyle = getComputedStyle(currentSurface);
            h.assert(currentSurfaceStyle.boxShadow === "none", `选中卡片不应带描边：${currentSurfaceStyle.boxShadow}`);
            h.assert(colorMatches(currentSurfaceStyle.backgroundColor, t("color.film.card.selected.background")),
                `选中卡片底色 ${currentSurfaceStyle.backgroundColor}`);
            h.assert(colorMatches(getComputedStyle(styleCard.querySelector(".pv-card-well")).backgroundColor,
                t("color.film.thumbnail.selected.well")), "选中卡片缩略图槽底色不符");
            h.assert(currentSurfaceStyle.borderTopLeftRadius === `${t("film.card.cornerRadius")}px`,
                `大档卡片圆角 ${currentSurfaceStyle.borderTopLeftRadius}`);
            const wellStyle = getComputedStyle(styleCard.querySelector(".pv-card-well"));
            h.assert(wellStyle.borderTopLeftRadius === `${t("film.thumb.cornerRadius")}px`,
                `大档缩略图圆角 ${wellStyle.borderTopLeftRadius}`);
            const unselectedCard = h.domAll(".pv-card", h.filmScroller())
                .find((node) => node.querySelector(".pv-card-surface.is-current") === null);
            if (unselectedCard) {
                const unselectedStyle = getComputedStyle(unselectedCard.querySelector(".pv-card-surface"));
                h.assert(colorMatches(unselectedStyle.backgroundColor, t("color.film.card.background")),
                    `未选中卡片底色 ${unselectedStyle.backgroundColor}`);
                h.assert(colorMatches(getComputedStyle(unselectedCard.querySelector(".pv-card-well")).backgroundColor,
                    t("color.film.thumbnail.well")), "未选中卡片缩略图槽底色不符");
                h.assert(colorMatches(getComputedStyle(unselectedCard.querySelector(".pv-card-name")).color, t("color.film.card.name")),
                    "未选中文件名色不符");
                for (const star of unselectedCard.querySelectorAll(".pv-card-star")) {
                    h.assert(getComputedStyle(star).textShadow === "none",
                        `未选中卡片星级不应有投影：${getComputedStyle(star).textShadow}`);
                }
            }
            const shakeCard = h.domAll(".pv-card", h.filmScroller())
                .find((node) => !node.querySelector(".pv-card-badge").hidden);
            if (shakeCard) {
                const badgeEl = shakeCard.querySelector(".pv-card-badge");
                const badgeIcon = badgeEl.querySelector(".pv-card-badge-icon");
                const badgeRect = badgeEl.getBoundingClientRect();
                const imageRect = shakeCard.querySelector(".pv-card-image").getBoundingClientRect();
                const inset = t("film.card.badge.inset");
                h.assert(Math.abs((imageRect.right - badgeRect.right) - inset) <= 1,
                    `大档抖动标右内缩不符：${imageRect.right - badgeRect.right}`);
                h.assert(Math.abs((badgeRect.top - imageRect.top) - inset) <= 1,
                    `大档抖动标上内缩不符：${badgeRect.top - imageRect.top}`);
                h.assert(getComputedStyle(badgeEl).borderTopLeftRadius === `${t("film.card.badge.cornerRadius")}px`,
                    `大档抖动标圆角 ${getComputedStyle(badgeEl).borderTopLeftRadius}`);
                h.assert(colorMatches(getComputedStyle(badgeEl).backgroundColor, t("color.film.card.smallBadge.background")),
                    `大档抖动标底色 ${getComputedStyle(badgeEl).backgroundColor}`);
                h.assert(badgeIcon && badgeIcon.textContent === codepoint("film.shake"),
                    "大档抖动标图标不是 film.shake");
                h.assert(colorMatches(getComputedStyle(badgeIcon).color, t("color.film.shakeBadge")),
                    `大档抖动标图标色 ${getComputedStyle(badgeIcon).color}`);
                // FILM-05：点击抖动按钮只弹判定浮层，不切换当前主图。
                const beforeId = app.state.displayedId;
                badgeEl.click();
                const shakePop = h.dom(".pv-shake-popover");
                h.assert(shakePop !== null, "点击大档抖动按钮未弹出浮层");
                h.assert(app.state.displayedId === beforeId, "点击大档抖动按钮不应切换主图");
                h.assert(["平移抖动", "旋转抖动", "强旋转抖动"].includes(
                    shakePop.querySelector(".pv-shake-popover-label")?.textContent),
                    `大档抖动浮层文案异常：${shakePop.textContent}`);
                badgeEl.click();
                h.assert(h.domAll(".pv-shake-popover").length === 0, "再次点击大档抖动按钮未关闭浮层");
            }

            // FILM-05：第二行与文件名同色粗体；0 号槽位按组级冲突显示清零叉或警示三角。
            const dateStyle = getComputedStyle(styleCard.querySelector(".pv-card-date"));
            h.assert(dateStyle.fontWeight === "700", `第二行字重 ${dateStyle.fontWeight}`);
            h.assert(colorMatches(getComputedStyle(styleCard.querySelector(".pv-card-name")).color, t("color.film.card.selected.name")),
                "选中卡片文件名颜色不符");
            for (const star of styleCard.querySelectorAll(".pv-card-star:not(.is-on):not(.is-conflict)")) {
                h.assert(colorMatches(getComputedStyle(star).color, t("color.film.card.selected.name")),
                    "选中卡片空心星或清零叉颜色不符");
                h.assert(getComputedStyle(star).textShadow === "none",
                    `选中卡片空心星或清零叉不应有投影：${getComputedStyle(star).textShadow}`);
            }
            for (const star of styleCard.querySelectorAll(".pv-card-star.is-on, .pv-card-star.is-conflict")) {
                h.assert(getComputedStyle(star).textShadow !== "none",
                    "选中卡片点亮星或冲突三角缺少字形投影");
            }
            h.assert(colorMatches(dateStyle.color, t("color.film.card.selected.secondLine.text")),
                "选中卡片第二行拍摄时间颜色不符");
            const zero = styleCard.querySelector('.pv-card-star[data-rating="0"]');
            if (app.state.toolbar.rating.conflict) {
                const warning = zero.querySelector(".pv-card-warning");
                h.assert(getComputedStyle(warning).fontSize === `${shell.t("film.card.star.fontSize")}px`,
                    `警示三角字号 ${getComputedStyle(warning).fontSize}`);
                h.assert(colorMatches(getComputedStyle(warning).color, shell.t("color.star.conflict")),
                    `警示三角颜色 ${getComputedStyle(warning).color}`);
            } else {
                h.assert(getComputedStyle(zero).fontSize === `${shell.t("film.card.clearGlyph.size")}px`,
                    `清零叉字号 ${getComputedStyle(zero).fontSize}`);
            }
            h.assert(styleCard.querySelector(".pv-card-date").textContent.length > 0, "第二行未显示日期或 --");
            const placeholder = styleCard.querySelector(".pv-card-placeholder");
            h.assert(placeholder !== null, "缩略图占位字形未渲染");
            h.assert(placeholder.hidden === true, "缩略图就绪后仍显示占位字形");
            // FILM-05：卡片星沿用 Mac 无悬停反馈，不为 Web 另加状态。
            h.assert(cssRule(".pv-card-star:hover") === null, "卡片星新增了悬停样式");
        },
    },
    {
        id: "FILM-05c",
        title: "小档卡片角标与抖动圆同高且与缩略图、卡片三级同心，冲突以 rating.warning 替换金星",
        async run(shell, h) {
            const { app } = shell;
            app.updateSettings({ layoutMode: "phone" });
            shell.setSafeArea({ top: 0, right: 59, bottom: 0, left: 0 });
            shell.setWindowSize(844, 390);
            await h.tick(120);
            const t = (name) => shell.t(name);
            const rated = app.state.cards.find((card) => displayStars(card.photo) > 0 && !hasRatingConflict(card));
            h.assert(rated, "harbor 中找不到可显示评分的小档卡片");
            app.openFolder("harbor", { target: rated.photo.id });
            await h.tick(160);
            const node = h.filmCardByKey(rated.key);
            h.assert(node && node.classList.contains("pv-card-small"), "目标未渲染为小档卡片");
            const surface = node.querySelector(".pv-card-surface");
            const well = node.querySelector(".pv-card-well");
            h.assert(getComputedStyle(surface).borderTopLeftRadius === `${t("film.card.small.cornerRadius")}px`,
                `小档卡片圆角 ${getComputedStyle(surface).borderTopLeftRadius}`);
            h.assert(getComputedStyle(well).borderTopLeftRadius === `${t("film.card.small.thumb.cornerRadius")}px`,
                `小档缩略图圆角 ${getComputedStyle(well).borderTopLeftRadius}`);
            const badge = node.querySelector(".pv-card-small-badge");
            const star = badge.querySelector(".pv-card-small-star");
            const number = badge.querySelector(".pv-card-small-number");
            const warning = badge.querySelector(".pv-card-small-warning");
            h.assert(!badge.hidden, "有评分时小档角标未显示");
            h.assert(star.textContent === codepoint("rating.starFilled"),
                "小档角标金星不是 rating.starFilled");
            h.assert(getComputedStyle(star).fontFamily === "fluent-pv-filled",
                `小档角标金星字体 ${getComputedStyle(star).fontFamily}`);
            h.assert(fluentFontLoaded("fluent-pv-filled"), "Fluent Filled 字体未实际加载");
            h.assert(colorMatches(getComputedStyle(star).color, t("color.star.on")), "小档金星颜色不符");
            h.assert(number.textContent === String(displayStars(rated.photo)), "小档角标数字不独立或不符");
            h.assert(colorMatches(getComputedStyle(number).color, t("color.film.card.badge.foreground")), `小档数字颜色 ${getComputedStyle(number).color}`);
            h.assert(warning.hidden, "无冲突时仍显示警示三角");
            const badgeRect = badge.getBoundingClientRect();
            const imageRect = node.querySelector(".pv-card-image").getBoundingClientRect();
            const inset = t("film.card.small.badge.inset");
            h.assert(Math.abs((imageRect.right - badgeRect.right) - inset) <= 1,
                `小档角标右内缩不符：${imageRect.right - badgeRect.right}`);
            h.assert(Math.abs((imageRect.bottom - badgeRect.bottom) - inset) <= 1,
                `小档角标下内缩不符：${imageRect.bottom - badgeRect.bottom}`);
            h.assert(badgeRect.width >= t("film.card.small.badge.height"),
                `角标宽度 ${badgeRect.width} 小于高度`);

            const shakeCard = app.state.cards.find((card) => card.photo.shake === true);
            if (shakeCard) {
                app.openFolder("harbor", { target: shakeCard.photo.id });
                await h.tick(160);
                const shakeNode = h.filmCardByKey(shakeCard.key);
                const dot = shakeNode?.querySelector(".pv-card-shake-dot");
                const dotIcon = dot?.querySelector(".pv-card-shake-dot-icon");
                h.assert(dot && !dot.hidden, "抖动小档卡片未显示抖动图标");
                h.assert(dotIcon && dotIcon.textContent === codepoint("film.shake"), "小档抖动图标不是 film.shake");
                h.assert(colorMatches(getComputedStyle(dot).color, t("color.film.shakeBadge")),
                    `小档抖动图标颜色 ${getComputedStyle(dot).color}`);
                const beforeSmallId = app.state.displayedId;
                dot.click();
                const smallShakePop = h.dom(".pv-shake-popover");
                h.assert(smallShakePop !== null, "点击小档抖动按钮未弹出浮层");
                h.assert(app.state.displayedId === beforeSmallId, "点击小档抖动按钮不应切换主图");
                dot.click();
                h.assert(h.domAll(".pv-shake-popover").length === 0, "再次点击小档抖动按钮未关闭浮层");
                const dotRect = dot.getBoundingClientRect();
                const dotImg = shakeNode.querySelector(".pv-card-image").getBoundingClientRect();
                const dotSize = t("film.card.small.shakeDot.size");
                const dotInset = t("film.card.small.shakeDot.inset");
                h.assert(Math.abs(dotRect.width - dotSize) <= 0.5
                    && Math.abs(dotRect.height - dotSize) <= 0.5,
                    `小档抖动图标槽尺寸 ${dotRect.width}×${dotRect.height} 与令牌 ${dotSize} 不符`);
                h.assert(Math.abs((dotImg.right - dotRect.right) - dotInset) <= 1
                    && Math.abs((dotRect.top - dotImg.top) - dotInset) <= 1,
                    "小档抖动图标右上内缩与圆角圆心定位不符");
                h.assert(Math.abs(dotSize / 2 + dotInset - t("film.card.small.thumb.cornerRadius")) <= 0.01,
                    "小档抖动图标中心未与缩略图圆角圆心重合");
            }

            const conflict = app.state.cards.find((card) => hasRatingConflict(card));
            if (conflict) {
                app.openFolder("harbor", { target: conflict.photo.id });
                await h.tick(160);
                const conflictNode = h.filmCardByKey(conflict.key);
                const conflictBadge = conflictNode?.querySelector(".pv-card-small-badge");
                h.assert(conflictBadge && !conflictBadge.hidden, "冲突小档卡片未显示角标");
                const conflictWarning = conflictBadge.querySelector(".pv-card-small-warning");
                const conflictStar = conflictBadge.querySelector(".pv-card-small-star");
                const conflictNumber = conflictBadge.querySelector(".pv-card-small-number");
                h.assert(conflictWarning && !conflictWarning.hidden, "冲突角标未显示警示三角");
                h.assert(conflictStar && conflictStar.hidden, "冲突角标未隐藏金星，仍同时显示警示与金星");
                const conflictStars = displayStars(conflict.photo);
                h.assert(conflictNumber.hidden === (conflictStars <= 0),
                    `冲突角标数字显隐与星级 ${conflictStars} 不符`);
                if (conflictStars > 0) {
                    h.assert(conflictNumber.textContent === String(conflictStars),
                        `冲突角标数字 ${conflictNumber.textContent} 与星级 ${conflictStars} 不符`);
                }
                h.assert(conflictWarning.textContent === codepoint("rating.warning"),
                    "冲突角标警示三角不是 rating.warning");
                h.assert(getComputedStyle(conflictWarning).fontFamily === "fluent-pv-filled",
                    `冲突角标警示字体 ${getComputedStyle(conflictWarning).fontFamily}`);
                h.assert(fluentFontLoaded("fluent-pv-filled"), "冲突角标 Fluent Filled 字体未实际加载");
            }
        },
    },
    {
        id: "FILM-05d",
        title: "缩略图在途显示 film.card.loading.size 加载指示，失败退回占位字形，减少动态效果时静止",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const slow = typeof shell.decoder?.setLatencyMultiplier === "function";
            if (slow) shell.decoder.setLatencyMultiplier(8);
            try {
                app.openFolder("night");
                await h.tick(120);
                const card = h.dom(".pv-film-scroll .pv-card");
                const spinner = card.querySelector(".pv-card-loading");
                const placeholder = card.querySelector(".pv-card-placeholder");
                h.assert(spinner !== null, "未就绪卡片缺少加载指示");
                h.assert(placeholder !== null, "卡片缺少占位字形");
                h.assert(spinner.hidden === false, "缩略图在途仍未显示加载指示");
                h.assert(placeholder.hidden === true, "加载中仍显示失败占位字形");
                const style = getComputedStyle(spinner);
                h.assert(style.width === `${t("film.card.loading.size")}px`
                    && style.height === `${t("film.card.loading.size")}px`,
                `加载指示尺寸 ${style.width}×${style.height}`);
                h.assert(style.borderTopWidth === `${t("film.card.loading.thickness")}px`,
                    `加载指示线宽 ${style.borderTopWidth}`);
                h.assert(colorMatches(style.borderTopColor, t("color.text.secondary")),
                    `加载指示颜色 ${style.borderTopColor}`);
                h.assert(style.animationName === "none", "减少动态效果时加载指示仍在旋转");
                shell.setReducedMotion(false);
                await h.tick(20);
                h.assert(getComputedStyle(spinner).animationName.includes("pv-card-spin"),
                    `加载指示未旋转：${getComputedStyle(spinner).animationName}`);
                shell.setReducedMotion(true);
                await h.tick(20);
                await h.until(() => spinner.hidden === true, 8000);
                h.assert(placeholder.hidden === true, "缩略图就绪后仍显示占位字形");
            } finally {
                if (slow) shell.decoder.setLatencyMultiplier(1);
                shell.setReducedMotion(true);
            }

            app.openFolder("harbor");
            await h.tick(80);
            const failedPhoto = app.state.cards.map((entry) => entry.photo)
                .find((photo) => photo.fault?.decode === "all");
            h.assert(failedPhoto, "harbor 中找不到解码失败照片");
            app.openFolder("harbor", { target: failedPhoto.id });
            await h.tick(120);
            const node = h.filmCardByKey(h.cardByPhotoId(failedPhoto.id).key);
            h.assert(node, "解码失败卡片未渲染");
            const failedPlaceholder = node.querySelector(".pv-card-placeholder");
            const failedSpinner = node.querySelector(".pv-card-loading");
            await h.until(() => failedPlaceholder.hidden === false, 5000);
            h.assert(failedSpinner.hidden === true, "解码失败后仍显示加载指示");
        },
    },
    {
        id: "FILM-05e",
        title: "缩略图重请求/目录恢复时保留已绘制表面，只在无表面时清画布显示加载",
        async run(shell, h) {
            const { app } = shell;
            const slow = typeof shell.decoder?.setLatencyMultiplier === "function";
            if (slow) shell.decoder.setLatencyMultiplier(8);
            try {
                const photo = app.state.cards.map((card) => card.photo)
                    .find((entry) => !entry.fault?.decode && !entry.fault?.write && Number.isFinite(entry.taken));
                h.assert(photo, "harbor 中找不到可加载缩略图的照片");
                app.openFolder("harbor", { target: photo.id });
                await h.tick(80);
                const node = h.filmCardByKey(h.cardByPhotoId(photo.id).key);
                h.assert(node, "目标卡片未渲染");
                const canvas = node.querySelector(".pv-card-image");
                const spinner = node.querySelector(".pv-card-loading");
                const placeholder = node.querySelector(".pv-card-placeholder");
                const painted = () => {
                    const data = canvas.getContext("2d").getImageData(0, 0, canvas.width, canvas.height).data;
                    for (let index = 3; index < data.length; index += 4) {
                        if (data[index] !== 0) return true;
                    }
                    return false;
                };
                await h.until(painted, 10000);
                h.assert(spinner.hidden === true, "缩略图就绪后仍显示加载指示");
                const surface = canvas.toDataURL();

                // 目录不可用会取消在途请求；恢复后重请求同一条目时必须保留旧图。
                app.simulateFolderLoss();
                await h.tick(60);
                app.openFolder("harbor", { target: photo.id });
                await h.tick(30);
                h.assert(painted(), "重请求时已绘制缩略图被清空");
                h.assert(canvas.toDataURL() === surface, "重请求时旧缩略图未保留");
                h.assert(spinner.hidden === true, "已有缩略图仍显示加载指示");
                h.assert(placeholder.hidden === true, "已有缩略图仍显示失败占位字形");
                await h.until(() => spinner.hidden === true && painted(), 10000);
                h.assert(app.state.folderAccess.available === true, "目录恢复失败");
            } finally {
                if (slow) shell.decoder.setLatencyMultiplier(1);
                if (!app.state.folderAccess?.available) app.openFolder("harbor");
            }
        },
    },
    {
        id: "FILM-05b",
        title: "空列表在胶片栏留空，不写「无匹配照片」",
        async run(shell, h) {
            const { app } = shell;
            app.openFolder("empty");
            await h.tick(120);
            h.assert(app.state.count === 0, `空文件夹计数 ${app.state.count} ≠ 0`);
            h.assert(h.dom(".pv-film-scroll").textContent.trim() === "", "空列表仍显示占位文字");
            h.assert(document.querySelector(".pv-film-empty") === null, "空列表仍存在占位元素");
        },
    },
    {
        id: "FILM-06",
        title: "改星落出筛选时暂留，切走后移除，计数含暂留项",
        async run(shell, h) {
            const { app } = shell;
            await h.openFilter("rating");
            h.click(h.menuItem("3"));
            await h.tick(80);
            h.assert(app.state.ratingFilters.includes("3"), "三星筛选未应用");
            h.key("Escape");
            await h.tick(40);
            const list = app.state.cards;
            let index = list.findIndex((card, position) => card.photo.rating === 3 && position < list.length - 1);
            if (index < 0) index = 0;
            const card = list[index];
            app.selectCard(card.photo.id);
            await h.tick(60);
            const countBefore = app.state.count;
            const beforeOffset = h.filmOffset();

            h.click(h.ratingButton(2));
            await h.until(() => app.state.photo.rating === 2, 4000);
            await h.tick(80);
            h.assert(app.state.displayedId === card.photo.id, "改星切换了当前照片");
            h.assert(app.state.cards.some((entry) => entry.key === card.key), "暂留项立即被移出列表");
            h.assert(app.state.count === countBefore, `暂留项未计入计数：${app.state.count} ≠ ${countBefore}`);
            h.assert(h.filmOffset() === beforeOffset, "改星改变了列表偏移");

            h.key("ArrowRight");
            await h.tick(120);
            h.assert(!app.state.cards.some((entry) => entry.key === card.key), "切走后暂留项仍在列表");
            h.assert(app.state.count === countBefore - 1, `切走后计数 ${app.state.count} ≠ ${countBefore - 1}`);
        },
    },
    {
        id: "FILTER-01",
        title: "宽形态三枚 filter.row.height 高自然宽按钮 / filter.control.width 双行单胶囊、入口计数与 AI 开关独立",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const rowHeight = t("filter.row.height");
            const gap = t("shell.glass.group.gap");

            app.updateSettings({ layoutMode: "row" });
            await h.tick(120);
            const row = app.state.layout.filter;
            h.assert(row.kind === "segments", `行布局未使用三枚独立按钮：${row.kind}`);
            h.assert(row.control.h === rowHeight, `筛选按钮高 ${row.control.h}`);
            const widths = [row.controls.sort.w, row.controls.order.w, row.controls.rating.w];
            h.assert(new Set(widths).size > 1, `三枚按钮仍被拉伸为等宽：${widths.join("/")}`);
            h.assert(row.control.w === widths[0] + widths[1] + widths[2] + gap * 2,
                `按钮组自然宽 ${row.control.w} ≠ ${widths.join("+")}+${gap * 2}`);
            const segments = h.domAll(".pv-popup.is-segment");
            h.assert(segments.length === 3 && segments.every((node) => !node.hidden), "行布局没有三枚可见入口");
            h.assert(h.dom(".pv-filter-entry").hidden, "三枚按钮模式下仍显示单胶囊按钮");
            h.assert(h.dom(".pv-filter-capsule").hidden, "三枚按钮模式仍绘制共享玻璃胶囊");
            const names = ["sort", "order", "rating"];
            segments.forEach((node, index) => {
                const style = getComputedStyle(node);
                const rect = node.getBoundingClientRect();
                h.assert(Math.abs(rect.width - widths[index]) <= 1 && Math.abs(rect.height - rowHeight) <= 1,
                    `${names[index]} 按钮 DOM ${rect.width}×${rect.height}`);
                h.assert(style.borderTopLeftRadius === `${rowHeight / 2}px`,
                    `${names[index]} 圆角 ${style.borderTopLeftRadius}`);
                h.assert(style.backdropFilter !== "none", `${names[index]} 缺少玻璃材质`);
                const chevron = node.querySelector(".pv-popup-chevron");
                h.assert(chevron !== null && getComputedStyle(chevron).display === "block",
                    `${names[index]} 缺少右侧下拉箭头`);
                if (index > 0) {
                    h.assert(Math.abs(rect.left - segments[index - 1].getBoundingClientRect().right - gap) <= 1,
                        `${names[index]} 与前一枚按钮间距不是 ${gap}`);
                }
            });
            // FILTER-07：三枚分段右侧尖角预留由 dropdown.chevron.rightInset、chevron.size 与 filter.capsule.chevronGap 决定，文字占满余量。
            const rightInset = t("dropdown.chevron.rightInset");
            const sortButton = h.dom('.pv-popup.is-segment[data-group="sort"]');
            for (const button of segments) {
                const chevron = button.querySelector(".pv-popup-chevron");
                const label = button.querySelector(".pv-popup-label");
                const buttonRect = button.getBoundingClientRect();
                const chevronStyle = getComputedStyle(chevron);
                h.assert(chevronStyle.fontSize === `${t("dropdown.chevron.size")}px`,
                    `${button.dataset.group} 下拉尖尺寸 ${chevronStyle.fontSize}`);
                h.assert(parseFloat(chevronStyle.marginLeft) === t("filter.capsule.chevronGap"),
                    `${button.dataset.group} 下拉尖间距 ${chevronStyle.marginLeft} ≠ ${t("filter.capsule.chevronGap")}`);
                h.assert(parseFloat(getComputedStyle(label).flexGrow) === 1,
                    `${button.dataset.group} 文案未占满左侧余量`);
                h.assert(Math.abs(buttonRect.right - chevron.getBoundingClientRect().right - rightInset) <= 1,
                    `${button.dataset.group} 下拉尖距右缘 ${buttonRect.right - chevron.getBoundingClientRect().right} ≠ ${rightInset}`);
            }
            // 排序切到更短的「文件名」时按钮宽仍取最宽候选，尖角不跟着文案漂移。
            app.setSort("name", "asc");
            await h.tick(80);
            const shortChevron = sortButton.querySelector(".pv-popup-chevron");
            h.assert(sortButton.querySelector(".pv-popup-label").textContent === "文件名",
                `排序段短文案 ${sortButton.querySelector(".pv-popup-label").textContent}`);
            h.assert(Math.abs(sortButton.getBoundingClientRect().right - shortChevron.getBoundingClientRect().right - rightInset) <= 1,
                "排序短文案下尖角漂离右缘");

            const ratingSegment = h.dom('.pv-popup.is-segment[data-group="rating"]');
            const ratingLabel = ratingSegment.querySelector(".pv-popup-label");
            const ratingCount = ratingSegment.querySelector(".pv-popup-count");
            h.assert(ratingLabel.textContent === ratingFilterLabel(app.state.ratingFilters),
                `星级段条件文案 ${ratingLabel.textContent}`);
            h.assert(ratingCount !== null && ratingCount.textContent === `${app.state.count}张`,
                `星级段计数 ${ratingCount?.textContent}`);
            h.assert(document.querySelector('.pv-popup.is-segment[data-group="sort"] .pv-popup-count') === null,
                "排序段出现计数");
            h.assert(document.querySelector('.pv-popup.is-segment[data-group="order"] .pv-popup-count') === null,
                "方向段出现计数");
            h.assert(!("filter.count" in app.state.layout.nodes), "筛选几何仍为计数保留独立节点");

            const toggle = document.querySelector(".pv-filter-toggle");
            if (app.capabilities.similarity) {
                h.assert(toggle !== null, "AI 版缺少相似聚类开关");
                h.assert(toggle.getAttribute("role") === "switch", "相似聚类开关缺少 switch 语义");
                h.assert(row.toggle && row.toggle.w === t("filter.toggle.width") && row.toggle.h === rowHeight,
                    "行布局相似聚类开关不是独立 filter.toggle.width×filter.row.height");
                h.assert(getComputedStyle(toggle).borderTopLeftRadius === `${rowHeight / 2}px`,
                    `行布局相似聚类开关圆角 ${getComputedStyle(toggle).borderTopLeftRadius}`);
            } else {
                h.assert(toggle === null, "标准版仍创建相似聚类开关");
                h.assert(row.toggle === null, "标准版仍留相似开关几何");
            }

            // FILTER-07：极端窄宽回退 filter.row.height 高单行胶囊，条件 + 张数 + 下拉箭头同排。
            shell.setWindowSize(280, 800);
            await h.tick(100);
            const fallback = app.state.layout.filter;
            h.assert(fallback.kind === "capsule", `窄宽未回退单行胶囊：${fallback.kind}`);
            h.assert(fallback.entry.h === rowHeight, `窄宽回退胶囊高 ${fallback.entry.h}`);
            h.assert(h.domAll(".pv-popup.is-segment").every((node) => node.hidden), "窄宽回退下三枚按钮仍可见");
            const fallbackEntry = h.dom(".pv-filter-entry");
            h.assert(Math.round(fallbackEntry.getBoundingClientRect().height) === rowHeight,
                `窄宽回退胶囊 DOM 高 ${fallbackEntry.getBoundingClientRect().height}`);
            h.assert(getComputedStyle(fallbackEntry.querySelector(".pv-filter-stack")).flexDirection === "row",
                "窄宽回退胶囊不是单行布局");
            h.assert(getComputedStyle(fallbackEntry.querySelector(".pv-filter-count")).display !== "none",
                "窄宽回退胶囊缺少张数");
            h.assert(getComputedStyle(fallbackEntry.querySelector(".pv-filter-chevron")).display === "block",
                "窄宽回退胶囊缺少下拉箭头");
            h.assert(getComputedStyle(h.dom(".pv-filter-capsule")).borderTopLeftRadius === `${rowHeight / 2}px`,
                `窄宽回退胶囊衬底圆角 ${getComputedStyle(h.dom(".pv-filter-capsule")).borderTopLeftRadius}`);
            shell.setWindowSize(1200, 850);
            await h.tick(100);

            app.updateSettings({ layoutMode: "col" });
            await h.tick(120);
            const col = app.state.layout.filter;
            h.assert(col.kind === "capsule", `filter.control.width 宽列布局未回退单胶囊：${col.kind}`);
            h.assert(col.composite.w === t("filter.control.width"), `列胶囊宽 ${col.composite.w}`);
            h.assert(col.entry !== null && col.entry.w === t("filter.control.width"), "单胶囊入口宽不是 filter.control.width");
            h.assert(h.domAll(".pv-popup.is-segment").every((node) => node.hidden), "单胶囊下三枚按钮仍可见");
            const entry = h.dom(".pv-filter-entry");
            h.assert(!entry.hidden, "单胶囊入口未显示");
            const entryRect = entry.getBoundingClientRect();
            const colCapsule = h.dom(".pv-filter-capsule").getBoundingClientRect();
            h.assert(entryRect.left >= colCapsule.left - 0.5 && entryRect.right <= colCapsule.right + 0.5,
                "列布局入口越出胶囊");
            const stack = entry.querySelector(".pv-filter-stack");
            const chevron = entry.querySelector(".pv-filter-chevron");
            h.assert(getComputedStyle(stack).display === "flex", "列布局单胶囊未显示双行文字栈");
            h.assert(getComputedStyle(chevron).display === "block", "列布局单胶囊未显示下拉尖");
            h.assert(entry.querySelector(".pv-filter-label").textContent === ratingFilterLabel(app.state.ratingFilters),
                "单胶囊条件文案不符");
            h.assert(entry.querySelector(".pv-filter-count").textContent === `${app.state.count}张`,
                "单胶囊计数不符");
            h.assert(getComputedStyle(entry.querySelector(".pv-filter-glyph")).display === "none",
                "桌面单胶囊仍显示筛选字形");
            app.updateSettings({ layoutMode: "auto" });
            await h.tick(80);
        },
    },
    {
        id: "FILTER-03",
        title: "桌面星级快捷区 + 多选区语义联动，手机形态保持 9 项扁平",
        async run(shell, h) {
            const { app } = shell;
            await h.openFilter();
            const ratingItems = h.domAll('.pv-menu .pv-menu-item[data-group="rating"]');
            const quickLabels = DESKTOP_RATING_QUICK_FILTERS.map((entry) => entry.label);
            const multiLabels = DESKTOP_RATING_MULTI_FILTERS.map((entry) => entry.label);
            h.deepEqual(ratingItems.map((node) => node.querySelector(".pv-menu-label").textContent),
                [...quickLabels, ...multiLabels], "桌面星级快捷区与多选区顺序不符");
            h.assert(ratingItems.slice(0, 5).every((node) => node.getAttribute("role") === "menuitemradio"),
                "快捷项不是互斥单选语义");
            h.assert(ratingItems.slice(5).every((node) => node.getAttribute("role") === "menuitemcheckbox"),
                "多选项不是多选语义");
            h.assert(h.domAll(".pv-menu-sep").length >= 3, "快捷区与多选区之间缺少分割线");

            const checked = h.domAll(".pv-menu .pv-menu-item").filter((node) => node.getAttribute("aria-checked") === "true");
            h.assert(checked.length === 3, `三个分组各应有一项勾选，实际 ${checked.length}`);
            const groups = new Set(h.domAll(".pv-menu .pv-menu-item").map((node) => node.dataset.group));
            h.deepEqual([...groups], ["sort", "order", "rating"], "筛选菜单不是三分组");

            const displayed = app.state.displayedId;
            h.key("ArrowRight");
            await h.tick(80);
            h.assert(app.state.displayedId === displayed, "菜单打开期间 → 键切换了照片");
            h.assert(h.menu() !== null, "菜单因 → 键被关闭");

            h.key("Escape");
            await h.tick();
            h.assert(h.menu() === null, "Esc 未关闭筛选菜单");
            h.deepEqual(app.state.ratingFilters, ["all"], "Esc 改变了星级筛选");

            // 快捷项以对应集合覆盖多选区，重复点选保持该集合。
            await h.openFilter();
            h.click(h.menuItem("gte3"));
            await h.tick(80);
            h.deepEqual(app.state.ratingFilters, ["3", "4", "5"], "快捷选择未覆盖多选区");
            h.assert(h.menu() !== null, "选中后筛选菜单被关闭");
            h.assert(h.menuItem("gte3").getAttribute("aria-checked") === "true", "快捷项 ARIA 未原地勾选");
            h.assert(h.menuItem("all").getAttribute("aria-checked") === "false", "全部快捷项未取消");
            for (const id of ["3", "4", "5"]) {
                h.assert(h.menuItem(id).getAttribute("aria-checked") === "true", `${id} 多选项未随快捷勾选`);
            }
            h.assert(h.menuItem("conflict").getAttribute("aria-checked") === "false", "冲突项误勾选");
            h.assert(h.menu().contains(document.activeElement), "快捷选择后焦点离开了菜单");

            // 多选区变化不再匹配快捷语义时取消快捷勾选，恢复语义后重新勾选。
            h.click(h.menuItem("5"));
            await h.tick(80);
            h.deepEqual(app.state.ratingFilters, ["3", "4"], "多选取消未生效");
            h.assert(h.menuItem("gte3").getAttribute("aria-checked") === "false",
                "多选变化后快捷项仍勾选");
            h.click(h.menuItem("gte4"));
            await h.tick(80);
            h.deepEqual(app.state.ratingFilters, ["4", "5"], "快捷覆盖未生效");
            h.assert(h.menuItem("gte4").getAttribute("aria-checked") === "true", "快捷项未按语义勾选");
            h.assert(h.menuItem("gte3").getAttribute("aria-checked") === "false", "旧快捷项仍勾选");

            h.click(h.menuItem("all"));
            await h.tick(80);
            h.deepEqual(app.state.ratingFilters, ["all"], "全部快捷项未清空条件");
            h.assert(h.menuItem("all").getAttribute("aria-checked") === "true", "全部快捷项未勾选");
            h.key("Escape");
            await h.tick(40);

            // 手机形态维持原 9 项扁平多选菜单，不出现快捷区。
            app.updateSettings({ layoutMode: "phone" });
            await h.tick(120);
            await h.openFilter();
            const phoneItems = h.domAll('.pv-menu .pv-menu-item[data-group="rating"]');
            h.deepEqual(phoneItems.map((node) => node.querySelector(".pv-menu-label").textContent),
                ["全部", "无星级", "一星", "二星", "三星", "四星", "五星", "已拒绝", "星级冲突"],
                "手机形态星级菜单不是 9 项扁平");
            h.assert(phoneItems.every((node) => node.getAttribute("role") === "menuitemcheckbox"),
                "手机形态星级项不是多选语义");
            h.assert(document.querySelector('.pv-menu .pv-menu-item[data-id="gte1"]') === null,
                "手机形态出现桌面快捷项");
            h.key("Escape");
            await h.tick(40);
            app.updateSettings({ layoutMode: "auto" });
            await h.tick(80);
        },
    },
    {
        id: "FILTER-04",
        title: "星级菜单快捷区与多选区条件张数、0 照常显示、未就绪流光原地就绪",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const quickIds = DESKTOP_RATING_QUICK_FILTERS.map((entry) => entry.id);
            const multiIds = DESKTOP_RATING_MULTI_FILTERS.map((entry) => entry.value);
            const ids = [...quickIds, ...multiIds];
            const countOf = (id) => String(ratingFilterCount(app.state.ratingCounts, id));

            await h.openFilter();
            const menu = h.menu();
            const rows = h.domAll('.pv-menu .pv-menu-item[data-group="rating"]');
            h.assert(rows.length === ids.length, `星级菜单项 ${rows.length} ≠ ${ids.length}`);
            h.assert(h.domAll(".pv-menu .pv-menu-item:not([data-group='rating']) .pv-menu-count").length === 0,
                "排序或方向项显示了条件张数");
            const rights = [];
            for (const [index, id] of ids.entries()) {
                const row = rows[index];
                const node = row.querySelector(".pv-menu-count");
                h.assert(node !== null, `${id} 缺少条件张数`);
                h.assert(/^[0-9]+$/.test(node.textContent), `${id} 张数不是仅数字：${node.textContent}`);
                h.assert(node.textContent === countOf(id), `${id} 张数 ${node.textContent} ≠ ${countOf(id)}`);
                const label = row.querySelector(".pv-menu-label");
                const padding = parseFloat(getComputedStyle(node).paddingLeft);
                h.assert(padding === t("menu.count.gap"), `${id} 文案与张数间距 ${padding} ≠ ${t("menu.count.gap")}`);
                h.assert(label.getBoundingClientRect().right <= node.getBoundingClientRect().left + 0.5,
                    `${id} 张数压住了文案`);
                rights.push(node.getBoundingClientRect().right);
            }
            h.assert(Math.max(...rights) - Math.min(...rights) <= 1,
                `条件张数未右对齐：${rights.map((value) => value.toFixed(1)).join("、")}`);
            const countStyle = getComputedStyle(rows[0].querySelector(".pv-menu-count"));
            h.assert(countStyle.fontSize === `${t("menu.count.fontSize")}px`, `张数字号 ${countStyle.fontSize}`);
            h.assert(countStyle.fontVariantNumeric === "tabular-nums", "张数未使用等宽数字");
            h.assert(colorMatches(countStyle.color, t("color.menu.shortcut")), `张数颜色 ${countStyle.color}`);
            // 快捷项张数取对应数字档并集，而非某个单档计数。
            const quickGte3 = ratingFilterCount(app.state.ratingCounts, "gte3");
            h.assert(quickGte3 === app.state.ratingCounts["3"] + app.state.ratingCounts["4"]
                + app.state.ratingCounts["5"], "三星以上快捷张数不是并集计数");

            // 未就绪：「全部」立即可用，其余快捷项与多选项原地换成 Fluent 三点流光图标。
            const focused = document.activeElement;
            const scrollTop = menu.scrollTop;
            app.setRatingsReady(false);
            await h.tick(20);
            h.assert(h.menu() === menu, "切换未就绪重建或关闭了菜单");
            h.assert(document.activeElement === focused, "切换未就绪改变了焦点");
            h.assert(menu.scrollTop === scrollTop, "切换未就绪重置了滚动");
            const allNode = h.menuItem("all").querySelector(".pv-menu-count");
            h.assert(allNode.textContent === String(app.state.ratingCounts.all), "未就绪时「全部」张数丢失");
            h.assert(!allNode.classList.contains("is-loading"), "未就绪时「全部」进入加载态");
            const loadingIds = ids.filter((id) => id !== "all");
            const loadingNodes = loadingIds.map((id) => h.menuItem(id).querySelector(".pv-menu-count"));
            loadingNodes.forEach((node, index) => {
                const id = loadingIds[index];
                h.assert(node.classList.contains("is-loading"), `${id} 未就绪未进入加载态`);
                h.assert(node.querySelector(".pv-menu-count-loading-icon")?.textContent === codepoint("filter.more"),
                    `${id} 未就绪未显示 Fluent 三点图标`);
                h.assert(node.getAttribute("aria-hidden") === "true", `${id} 未就绪图标可被读屏读到`);
            });
            h.assert(getComputedStyle(loadingNodes[0]).animationName === "none", "减弱动态效果下三点图标仍在播放流光");

            shell.setReducedMotion(false);
            await h.tick(20);
            const animated = getComputedStyle(loadingNodes[0]);
            h.assert(animated.animationName.includes("pv-menu-count-shimmer"),
                `未就绪三点图标没有流光：${animated.animationName}`);
            h.assert(Math.abs(parseFloat(animated.animationDuration) * 1000 - t("motion.menu.countShimmer.duration")) <= 1,
                `流光周期 ${animated.animationDuration}`);
            shell.setReducedMotion(true);
            await h.tick(20);
            h.assert(getComputedStyle(loadingNodes[0]).animationName === "none", "减弱动态效果未关闭流光");

            // 就绪：菜单保持展开，快捷项与多选项原地换成准确数字。
            app.setRatingsReady(true);
            await h.tick(20);
            h.assert(h.menu() === menu, "就绪后菜单被关闭");
            h.assert(document.activeElement === focused, "就绪后焦点丢失");
            h.assert(menu.scrollTop === scrollTop, "就绪后滚动被重置");
            loadingNodes.forEach((node, index) => {
                const id = loadingIds[index];
                h.assert(!node.classList.contains("is-loading"), `${id} 就绪后仍处于加载态`);
                h.assert(node.textContent === countOf(id), `${id} 就绪后张数 ${node.textContent}`);
                h.assert(node.getAttribute("aria-hidden") !== "true", `${id} 就绪后张数未暴露给读屏`);
            });

            // 0 张照常显示：空文件夹没有卡片，快捷区与多选区都显示 0 且选项不隐藏。
            h.key("Escape");
            await h.tick(40);
            app.openFolder("empty");
            await h.tick(120);
            await h.openFilter();
            const emptyRows = h.domAll('.pv-menu .pv-menu-item[data-group="rating"]');
            h.assert(emptyRows.length === ids.length, "空结果时星级选项被隐藏");
            h.deepEqual(emptyRows.map((row) => row.querySelector(".pv-menu-count").textContent), ids.map(() => "0"),
                "空结果时条件张数未显示 0");
        },
    },
    {
        id: "FILTER-06",
        title: "相似聚类开关：常态白染玻璃、勾选半透蓝玻璃、整胶囊悬停/按下",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            if (!app.capabilities.similarity) {
                h.assert(document.querySelector(".pv-filter-toggle") === null, "标准版仍创建相似聚类开关");
                h.assert(app.setSimilarityExpanded(true) === false, "标准版响应了相似展开请求");
                h.assert(app.state.similarity.visible === false, "标准版恢复了相似面板");
                return;
            }
            const toggle = h.dom(".pv-filter-toggle");
            const style = () => getComputedStyle(toggle);
            const blur = `blur(${t("shell.bar.blur.radius")}px)`;

            // FILTER-06：未勾选与筛选胶囊共用白染玻璃，文字取开关前景令牌，描边只有一层方向性玻璃。
            h.assert(toggle.classList.contains("pv-glass"), "未勾选开关不是共享玻璃材质");
            h.assert(colorMatches(style().backgroundColor, t("color.toolbar.button.tint"),
                t("shell.glass.button.tint.opacity")), `未勾选白染底色 ${style().backgroundColor}`);
            h.assert(colorMatches(style().color, t("color.filter.toggle.foreground")),
                `未勾选文字色 ${style().color}`);
            h.assert(style().borderTopWidth === "0px", `玻璃描边不应占用边框：${style().borderTopWidth}`);
            h.assert(style().backdropFilter === blur, `相似开关模糊 ${style().backdropFilter}`);
            h.assert(style().borderTopLeftRadius === `${t("shell.glass.button.size") / 2}px`,
                `相似开关圆角 ${style().borderTopLeftRadius}`);
            const ring = assertGlassRing(h, toggle, "相似开关");
            h.assert(ring.padding === t("shell.glass.border.width")
                && ring.radius === style().borderTopLeftRadius, `相似开关描边几何 ${ring.padding}/${ring.radius}`);
            h.assert(ring.backgroundImage.includes(cssNumbers(t("color.glass.border.highlight")))
                && ring.backgroundImage.includes(cssNumbers(t("color.glass.border.shadow"))),
            `相似开关描边未取亮暗两端：${ring.backgroundImage}`);
            h.assert(toggle.getAttribute("aria-checked") === String(Boolean(app.settings.similarityPanelExpanded)),
                "勾选态与设置不一致");

            // 悬停 / 按下在整枚胶囊 ::after 上叠 menu 状态色，保留玻璃模糊与白染底。
            const idle = assertFullShapeState(h, toggle, "相似开关");
            h.assert(Math.abs(idle.width - style().width.replace("px", "")) <= 0.5
                && Math.abs(idle.height - style().height.replace("px", "")) <= 0.5,
            `相似开关状态层未覆盖整胶囊：${idle.width}×${idle.height}`);
            const hover = computedState(toggle, ".pv-filter-toggle:hover", { pseudo: "::after" });
            h.assert(hover !== null && colorMatches(hover.backgroundColor, t("color.menu.item.hover")),
                `未勾选悬停底色 ${hover?.backgroundColor}`);
            h.assert(hover?.borderRadius === style().borderTopLeftRadius,
                `悬停状态层不是整胶囊：${hover?.borderRadius}`);
            const pressed = computedState(toggle, ".pv-filter-toggle:active", { pseudo: "::after", state: ":active" });
            h.assert(pressed !== null && colorMatches(pressed.backgroundColor, t("color.menu.item.pressed")),
                `未勾选按下底色 ${pressed?.backgroundColor}`);
            h.assert(style().backdropFilter === blur
                && colorMatches(style().backgroundColor, t("color.toolbar.button.tint"), t("shell.glass.button.tint.opacity")),
            "悬停/按下切成了不透明黑底或丢失玻璃模糊");

            // 勾选态：半透系统蓝玻璃 + 纯白文字 + 蓝色亮侧描边。
            h.click(toggle);
            await h.tick(80);
            h.assert(app.settings.similarityPanelExpanded === true, "点击未勾选相似聚类");
            h.assert(colorMatches(style().backgroundColor, t("color.filter.toggle.checked.background")),
                `勾选态底色 ${style().backgroundColor}`);
            h.assert(colorMatches(style().color, t("color.filter.toggle.checked.foreground")),
                `勾选态文字色 ${style().color}`);
            h.assert(style().backdropFilter === blur, `勾选态丢失背景模糊：${style().backdropFilter}`);
            h.assert(style().borderTopWidth === "0px", `勾选态出现第二层描边：${style().borderTopWidth}`);
            const checkedRing = assertGlassRing(h, toggle, "勾选态相似开关");
            h.assert(checkedRing.backgroundImage.includes(cssNumbers(t("color.filter.toggle.checked.border"))),
                `勾选态描边亮侧 ${checkedRing.backgroundImage}`);
            h.assert(toggle.getAttribute("aria-checked") === "true", "勾选态未更新为 true");
            assertFullShapeState(h, toggle, "勾选态相似开关");

            const checkedHover = computedState(toggle, '.pv-filter-toggle[aria-checked="true"]:hover');
            h.assert(checkedHover !== null
                && colorMatches(checkedHover.backgroundColor, t("color.filter.toggle.checked.hover.background")),
            `勾选悬停底色 ${checkedHover?.backgroundColor}`);
            h.assert(checkedHover !== null
                && colorMatches(checkedHover.color, t("color.filter.toggle.checked.hover.foreground")),
            `勾选悬停文字色 ${checkedHover?.color}`);
            const checkedHoverLayer = computedState(toggle, '.pv-filter-toggle[aria-checked="true"]:hover',
                { pseudo: "::after" });
            h.assert(checkedHoverLayer?.backgroundColor === "rgba(0, 0, 0, 0)",
                `勾选悬停叠了白色状态层：${checkedHoverLayer?.backgroundColor}`);
            const checkedPressed = computedState(toggle, '.pv-filter-toggle[aria-checked="true"]:active',
                { state: ":active" });
            h.assert(checkedPressed !== null
                && colorMatches(checkedPressed.backgroundColor, t("color.filter.toggle.checked.pressed.background")),
            `勾选按下底色 ${checkedPressed?.backgroundColor}`);
            h.assert(style().backdropFilter === blur, "勾选悬停/按下丢失背景模糊");

            h.click(toggle);
            await h.tick(80);
            h.assert(app.settings.similarityPanelExpanded === false, "再次点击未取消相似聚类");
        },
    },
    {
        id: "FILTER-08",
        title: "筛选胶囊 / 三枚按钮外观与弹层：共享玻璃、内缩圆角状态层、入口左缘对齐 + 下拉间距、当前项画勾",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const anchorGap = t("dropdown.anchorGap");
            const capsule = h.dom(".pv-filter-capsule");
            const capsuleStyle = getComputedStyle(capsule);
            h.assert(capsuleStyle.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `筛选胶囊模糊 ${capsuleStyle.backdropFilter}`);
            h.assert(capsuleStyle.borderTopWidth === "0px", `筛选胶囊描边占用边框：${capsuleStyle.borderTopWidth}`);
            h.assert(capsuleStyle.borderTopLeftRadius === `${t("shell.glass.button.size") / 2}px`,
                `筛选胶囊圆角 ${capsuleStyle.borderTopLeftRadius}`);
            const capsuleRing = assertGlassRing(h, capsule, "筛选胶囊");
            h.assert(capsuleRing.padding === t("shell.glass.border.width"), `筛选胶囊描边宽 ${capsuleRing.padding}`);
            const entry = h.dom(".pv-filter-entry");
            h.assert(getComputedStyle(entry).backgroundColor === "rgba(0, 0, 0, 0)", "单胶囊按钮重复铺底");
            h.assert(getComputedStyle(entry).borderTopWidth === "0px", "单胶囊按钮常态画描边");
            h.assert(colorMatches(capsuleStyle.backgroundColor, t("color.toolbar.button.tint"), t("shell.glass.button.tint.opacity")),
                `筛选胶囊材质 ${capsuleStyle.backgroundColor} 与命令按钮不同`);
            const entryRect = entry.getBoundingClientRect();
            const entryState = getComputedStyle(entry, "::after");
            // FILTER-08：独立单胶囊的悬停/按下/展开层铺满整个胶囊，不内缩成方块。
            h.assert(parseFloat(entryState.top) === 0 && parseFloat(entryState.left) === 0
                && parseFloat(entryState.right) === 0 && parseFloat(entryState.bottom) === 0,
            `单胶囊状态层未铺满：${entryState.top}/${entryState.right}/${entryState.bottom}/${entryState.left}`);
            h.assert(Math.abs(parseFloat(entryState.borderTopLeftRadius) - parseFloat(capsuleStyle.borderTopLeftRadius)) <= 0.5
                && Math.abs(entryRect.height - parseFloat(entryState.height)) <= 0.5,
            `单胶囊状态层未取整胶囊形状：圆角 ${entryState.borderTopLeftRadius}、高 ${entryState.height}`);
            const entryHover = computedState(entry, ".pv-filter-entry:hover", { pseudo: "::after" });
            const entryPressed = computedState(entry, ".pv-filter-entry:active", { pseudo: "::after", state: ":active" });
            h.assert(entryHover !== null && colorMatches(entryHover.backgroundColor, t("color.menu.item.hover")),
                `单胶囊悬停 ${entryHover?.backgroundColor}`);
            h.assert(entryPressed !== null && colorMatches(entryPressed.backgroundColor, t("color.menu.item.pressed")),
                `单胶囊按下 ${entryPressed?.backgroundColor}`);

            // FILTER-04/08：单胶囊内左侧双行条件/张数、右侧下拉尖。
            const entryStyle = getComputedStyle(entry);
            const stack = entry.querySelector(".pv-filter-stack");
            const stackStyle = getComputedStyle(stack);
            const labelStyle = getComputedStyle(entry.querySelector(".pv-filter-label"));
            const entryCount = entry.querySelector(".pv-filter-count");
            const entryCountStyle = getComputedStyle(entryCount);
            const chevron = entry.querySelector(".pv-filter-chevron");
            const chevronStyle = getComputedStyle(chevron);
            h.assert(entryStyle.paddingLeft === `${t("dropdown.paddingLeft")}px`,
                `单胶囊左内边距 ${entryStyle.paddingLeft}`);
            h.assert(stackStyle.display === "flex" && stackStyle.flexDirection === "column",
                "单胶囊文字栈不是纵向双行");
            h.assert(Math.abs(parseFloat(stackStyle.rowGap) - t("filter.capsule.lineGap")) <= 0.5,
                `双行间距 ${stackStyle.rowGap}`);
            h.assert(labelStyle.fontSize === `${t("dropdown.fontSize")}px`, `条件字号 ${labelStyle.fontSize}`);
            h.assert(colorMatches(labelStyle.color, t("color.text.primary")), `条件颜色 ${labelStyle.color}`);
            h.assert(labelStyle.textOverflow === "ellipsis" && labelStyle.whiteSpace === "nowrap",
                "条件文案未尾部省略截断");
            h.assert(entryCount.textContent === `${app.state.count}张`, `张数文案 ${entryCount.textContent}`);
            h.assert(entryCountStyle.fontSize === `${t("filter.count.fontSize")}px`, `张数字号 ${entryCountStyle.fontSize}`);
            h.assert(colorMatches(entryCountStyle.color, t("color.text.secondary")), `张数颜色 ${entryCountStyle.color}`);
            h.assert(entryCountStyle.whiteSpace === "nowrap" && entryCountStyle.overflow !== "hidden",
                "张数被截断");
            h.assert(chevronStyle.display === "block" && chevronStyle.fontSize === `${t("dropdown.chevron.size")}px`,
                `下拉尖 ${chevronStyle.display}/${chevronStyle.fontSize}`);
            h.assert(colorMatches(chevronStyle.color, t("color.dropdown.chevron")), `下拉尖颜色 ${chevronStyle.color}`);
            h.assert(Math.abs(parseFloat(chevronStyle.marginLeft) - t("filter.capsule.chevronGap")) <= 0.5,
                `下拉尖与文字栈间距 ${chevronStyle.marginLeft}`);
            h.assert(Math.abs(entryRect.right - chevron.getBoundingClientRect().right - t("dropdown.chevron.rightInset")) <= 1,
                "下拉尖未贴胶囊右缘内缩");
            const entryAria = entry.getAttribute("aria-label");
            h.assert(entryAria.includes(ratingFilterLabel(app.state.ratingFilters))
                && entryAria.includes(`${app.state.count}张`), `单胶囊读屏名称 ${entryAria}`);

            await h.openFilter();
            const rect = entry.getBoundingClientRect();
            let menu = h.menu();
            let menuRect = menu.getBoundingClientRect();
            const menuStyle = getComputedStyle(menu);
            const surface = h.dom(".pv-menu-surface");
            const surfaceStyle = getComputedStyle(surface);
            const hostRect = h.dom(".pv-window").getBoundingClientRect();
            const hostLeft = hostRect.left;
            let expectedLeft = Math.min(Math.max(hostLeft + 4, rect.left), hostLeft + hostRect.width - menuRect.width - 4);
            h.assert(Math.abs(menuRect.left - expectedLeft) <= 1,
                `弹层未与单胶囊左缘对齐并夹在窗口内：${menuRect.left} ≠ ${expectedLeft}`);
            h.assert(Math.abs(menuRect.top - (rect.bottom + anchorGap)) <= 1,
                `弹层未在入口下方留 ${anchorGap}：间隙 ${menuRect.top - rect.bottom}`);
            h.assert(menuRect.width >= rect.width - 0.5, `弹层最小宽不足：${menuRect.width} < ${rect.width}`);
            h.assert(colorMatches(surfaceStyle.backgroundColor, t("color.popup.background"), t("popup.glass.web.surface.opacity")),
                `弹层底色 ${surfaceStyle.backgroundColor}`);
            h.assert(surfaceStyle.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `弹层模糊 ${surfaceStyle.backdropFilter}`);
            h.assert(surfaceStyle.borderTopWidth === "0px", `弹层描边占用边框：${surfaceStyle.borderTopWidth}`);
            assertPopupShadow(h, surface, "下拉弹层", t);
            h.assert(surfaceStyle.borderTopLeftRadius === `${t("popup.glass.web.cornerRadius")}px`,
                `弹层圆角 ${surfaceStyle.borderTopLeftRadius}`);
            assertGlassRing(h, surface, "下拉弹层");

            const items = h.domAll(".pv-menu .pv-menu-item");
            const selected = items.find((node) => node.getAttribute("aria-checked") === "true");
            h.assert(selected !== undefined, "下拉没有当前项");
            h.assert(menuStyle.minWidth === "0px", `下拉仍继承右键菜单最小宽：${menuStyle.minWidth}`);
            h.assert(menuStyle.fontSize === `${t("dropdown.fontSize")}px`, `下拉字号 ${menuStyle.fontSize}`);
            const itemStyle = getComputedStyle(selected);
            h.assert(itemStyle.paddingLeft === `${t("menu.desktop.check.inset")}px`, "下拉项左内边距不符");
            h.assert(itemStyle.paddingRight === `${t("dropdown.item.paddingX")}px`, "下拉项右内边距不符");
            // FILTER-08：下拉项与桌面菜单同为 menu.item.height 高、dropdown.fontSize 正文。
            h.assert(Math.round(selected.getBoundingClientRect().height) === t("menu.item.height"),
                `下拉项高 ${selected.getBoundingClientRect().height} ≠ ${t("menu.item.height")}`);
            h.assert(menuStyle.fontSize === `${t("menu.item.fontSize")}px`,
                `下拉字号 ${menuStyle.fontSize} ≠ ${t("menu.item.fontSize")}`);
            const itemState = getComputedStyle(selected, "::after");
            h.assert(parseFloat(itemState.left) === t("menu.web.item.inset")
                && parseFloat(itemState.right) === t("menu.web.item.inset"),
            `下拉项状态层左右内缩 ${itemState.left}/${itemState.right}`);
            h.assert(itemState.borderTopLeftRadius === `${t("menu.web.item.cornerRadius")}px`,
                `下拉项状态层圆角 ${itemState.borderTopLeftRadius}`);
            const separator = menu.querySelector(".pv-menu-sep");
            h.assert(separator !== null, "下拉菜单缺少分组分隔线");
            const separatorStyle = getComputedStyle(separator);
            h.assert(Math.round(separator.getBoundingClientRect().height) === t("menu.separator.thickness"),
                `下拉分隔线厚 ${separator.getBoundingClientRect().height}`);
            h.assert(colorMatches(separatorStyle.backgroundColor, t("color.menu.separator")),
                `下拉分隔线色 ${separatorStyle.backgroundColor}`);
            h.assert(separatorStyle.marginTop === `${t("menu.separator.paddingY")}px`
                && separatorStyle.marginBottom === `${t("menu.separator.paddingY")}px`,
            `下拉分隔线上下留白 ${separatorStyle.marginTop}/${separatorStyle.marginBottom}`);
            h.assert(separatorStyle.marginLeft === `${t("menu.desktop.separator.inset")}px`
                && separatorStyle.marginRight === `${t("menu.desktop.separator.inset")}px`,
            `下拉分隔线左右内缩 ${separatorStyle.marginLeft}/${separatorStyle.marginRight}`);
            const checkGlyph = codepoint("common.check");
            for (const item of items) {
                const mark = item.querySelector(".pv-menu-mark");
                const checked = item.getAttribute("aria-checked") === "true";
                h.assert(mark !== null, `下拉项「${item.textContent}」未让出勾选列`);
                h.assert(mark.textContent === (checked ? checkGlyph : ""), `下拉项「${item.textContent}」勾号与选中态不符`);
                const expected = item.classList.contains("is-focused") ? t("color.menu.desktop.hover") : "#00000000";
                h.assert(getComputedStyle(item).backgroundColor === "rgba(0, 0, 0, 0)",
                    `下拉项「${item.textContent}」仍整行铺底`);
                h.assert(colorMatches(getComputedStyle(item, "::after").backgroundColor, expected),
                    `下拉项「${item.textContent}」状态层 ${getComputedStyle(item, "::after").backgroundColor}`);
            }

            h.key("Escape");
            await h.tick(40);
            h.assert(h.menu() === null, "Esc 未关闭筛选菜单");
            h.assert(app.state.sortKey === "taken", "Esc 改变了排序");

            app.updateSettings({ layoutMode: "row" });
            await h.tick(120);
            const row = app.state.layout.filter;
            const rowHeight = t("filter.row.height");
            h.assert(row.kind === "segments", "行布局没有三枚独立按钮");
            const sortButton = h.dom('.pv-popup.is-segment[data-group="sort"]');
            const sortRect = sortButton.getBoundingClientRect();
            h.assert(Math.abs(sortRect.width - row.controls.sort.w) <= 1 && Math.abs(sortRect.height - rowHeight) <= 1,
                `排序按钮 DOM ${sortRect.width}×${sortRect.height}`);
            const orderButton = h.dom('.pv-popup.is-segment[data-group="order"]');
            const orderSegmentRect = orderButton.getBoundingClientRect();
            h.assert(Math.abs(orderSegmentRect.left - sortRect.right - t("shell.glass.group.gap")) <= 1,
                `按钮间距 ${orderSegmentRect.left - sortRect.right} ≠ ${t("shell.glass.group.gap")}`);
            h.assert(getComputedStyle(sortButton).backgroundColor !== "rgba(0, 0, 0, 0)", "排序按钮缺少按钮材质");
            h.assert(getComputedStyle(sortButton).backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `排序按钮模糊 ${getComputedStyle(sortButton).backdropFilter}`);
            assertGlassRing(h, sortButton, "排序按钮");
            assertGlassRing(h, orderButton, "方向按钮");
            // FILTER-08：三枚独立分段的状态层同样铺满整枚胶囊（inset 0、整胶囊圆角）。
            for (const button of [sortButton, orderButton, h.dom('.pv-popup.is-segment[data-group="rating"]')]) {
                const state = assertFullShapeState(h, button, `${button.dataset.group} 按钮`);
                h.assert(Math.abs(state.width - button.getBoundingClientRect().width) <= 0.5
                    && Math.abs(state.height - rowHeight) <= 0.5,
                `${button.dataset.group} 分段状态层未铺满胶囊：${state.width}×${state.height}`);
            }
            h.assert(getComputedStyle(sortButton).borderTopWidth === "0px"
                && getComputedStyle(orderButton).borderTopWidth === "0px", "按钮用边框绘制描边");
            h.assert(colorMatches(getComputedStyle(orderButton).color, t("color.text.primary")), "按钮文字色不是主文字色");
            for (const button of [sortButton, orderButton]) {
                const chevron = button.querySelector(".pv-popup-chevron");
                h.assert(chevron !== null && getComputedStyle(chevron).display === "block",
                    `${button.dataset.group} 按钮缺少右侧下拉箭头`);
                h.assert(getComputedStyle(chevron).fontSize === `${t("dropdown.chevron.size")}px`,
                    `${button.dataset.group} 下拉箭头尺寸 ${getComputedStyle(chevron).fontSize}`);
                h.assert(colorMatches(getComputedStyle(chevron).color, t("color.dropdown.chevron")),
                    `${button.dataset.group} 下拉箭头颜色 ${getComputedStyle(chevron).color}`);
            }
            const ratingButton = h.dom('.pv-popup.is-segment[data-group="rating"]');
            const ratingChevron = ratingButton.querySelector(".pv-popup-chevron");
            h.assert(ratingChevron !== null && getComputedStyle(ratingChevron).display === "block",
                "星级按钮缺少右侧下拉箭头");
            const ratingCount = getComputedStyle(ratingButton.querySelector(".pv-popup-count"));
            h.assert(ratingCount.fontSize === `${t("filter.count.fontSize")}px`, `星级按钮张数字号 ${ratingCount.fontSize}`);
            h.assert(colorMatches(ratingCount.color, t("color.text.secondary")), `星级按钮张数颜色 ${ratingCount.color}`);
            h.assert(parseFloat(ratingCount.marginLeft) === t("filter.count.spacing"),
                `星级按钮条件与张数间距 ${ratingCount.marginLeft}`);
            h.assert(ratingCount.zIndex === "1", `星级按钮张数未抬到状态层之上：z-index ${ratingCount.zIndex}`);
            const ratingAria = ratingButton.getAttribute("aria-label");
            h.assert(ratingAria.includes(ratingFilterLabel(app.state.ratingFilters))
                && ratingAria.includes(`${app.state.count}张`), `星级按钮读屏名称 ${ratingAria}`);
            if (row.toggle) {
                const toggle = h.dom(".pv-filter-toggle");
                h.assert(Math.round(toggle.getBoundingClientRect().height) === rowHeight,
                    `行布局相似聚类开关高 ${toggle.getBoundingClientRect().height}`);
            }

            h.click(orderButton);
            await h.tick(40);
            menu = h.menu();
            h.assert(menu !== null, "点击排序方向段未弹出菜单");
            h.deepEqual(h.domAll(".pv-menu .pv-menu-item").map((node) => node.dataset.group), ["order", "order"],
                "段菜单不是单组单选");
            const orderRect = orderButton.getBoundingClientRect();
            const orderMenuRect = menu.getBoundingClientRect();
            const orderExpectedLeft = Math.min(Math.max(hostLeft + 4, orderRect.left),
                hostLeft + hostRect.width - orderMenuRect.width - 4);
            h.assert(Math.abs(orderMenuRect.left - orderExpectedLeft) <= 1, "段菜单未与该段左缘对齐");
            h.assert(Math.abs(orderMenuRect.top - (orderRect.bottom + anchorGap)) <= 1,
                `段菜单未在入口下方留 ${anchorGap}`);
            h.assert(getComputedStyle(orderButton).backgroundColor !== "rgba(0, 0, 0, 0)", "展开段丢了玻璃材质");
            h.assert(colorMatches(getComputedStyle(orderButton, "::after").backgroundColor, t("color.menu.item.pressed")),
                `展开段未保持按下色：${getComputedStyle(orderButton, "::after").backgroundColor}`);
            const expandedState = getComputedStyle(orderButton, "::after");
            h.assert(parseFloat(expandedState.top) === 0 && parseFloat(expandedState.left) === 0
                && parseFloat(expandedState.right) === 0 && parseFloat(expandedState.bottom) === 0,
            `展开分段状态层未铺满：${expandedState.top}/${expandedState.right}/${expandedState.bottom}/${expandedState.left}`);
            h.assert(parseFloat(expandedState.borderTopLeftRadius) === rowHeight / 2,
                `展开分段状态层圆角 ${expandedState.borderTopLeftRadius}`);
            h.key("Escape");
            await h.tick(40);
            h.assert(orderButton.getAttribute("aria-expanded") === "false", "收起后展开态未清除");
            h.assert(getComputedStyle(orderButton, "::after").backgroundColor === "rgba(0, 0, 0, 0)",
                "收起后仍保留按下底色");
            app.updateSettings({ layoutMode: "auto" });
            await h.tick(80);
        },
    },
    {
        id: "FILTER-08b",
        title: "键盘 ↓ 从筛选入口打开菜单，上下键移动、回车确认后就地保持展开",
        async run(shell, h) {
            const { app } = shell;
            const entry = h.dom(".pv-filter-entry");
            entry.focus();
            entry.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", code: "ArrowDown", bubbles: true, cancelable: true }));
            await h.tick();
            h.assert(h.menu() !== null, "↓ 未从筛选入口打开菜单");
            h.key("ArrowDown");
            h.key("ArrowDown");
            h.key("ArrowDown");
            await h.tick(20);
            h.key("Enter");
            await h.tick(80);
            h.assert(app.state.sortOrder === "desc", "回车未应用到下一项");
            h.assert(h.menu() !== null, "回车后筛选菜单被关闭");
            h.assert(document.activeElement?.classList.contains("pv-menu-item"), "回车后焦点离开菜单项");
            h.key("Escape");
            await h.tick(40);
            h.assert(h.menu() === null, "Esc 未关闭筛选菜单");
            h.assert(document.activeElement === entry, "Esc 后焦点未回到筛选入口");
        },
    },
    {
        id: "FILTER-08c",
        title: "筛选菜单选择后就地更新并保持展开/焦点/滚动，入口失效时关闭，主菜单仍选择即关",
        async run(shell, h) {
            const { app } = shell;

            app.updateSettings({ layoutMode: "row" });
            await h.tick(120);
            await h.openFilter("sort");
            const sortMenu = h.menu();
            const sortButton = h.dom('.pv-popup.is-segment[data-group="sort"]');
            const beforeSort = app.state.sortKey;
            h.key("ArrowDown");
            await h.tick(20);
            h.key("Enter");
            await h.tick(60);
            h.assert(app.state.sortKey !== beforeSort, "段菜单回车未应用排序");
            h.assert(h.menu() === sortMenu, "段菜单选择后被重建或关闭");
            h.assert(sortMenu.contains(document.activeElement), "段菜单选择后焦点离开菜单");
            h.key("Escape");
            await h.tick(40);
            h.assert(document.activeElement === sortButton, "Esc 后焦点未回到排序段");

            app.updateSettings({ layoutMode: "col" });
            shell.setWindowSize(700, 360);
            app.setSort("taken", "asc");
            app.setRatingFilters(["all"]);
            await h.tick(120);
            await h.openFilter();
            const list = h.menu();
            // 桌面菜单含快捷区 5 项，向下 12 项落到多选区「三星」。
            for (let step = 0; step < 12; step += 1) h.key("ArrowDown");
            await h.tick(20);
            list.scrollTop = 24;
            const scrollBefore = list.scrollTop;
            h.key("Enter");
            await h.tick(60);
            h.assert(h.menu() === list, "星级菜单选择后被重建或关闭");
            h.assert(list.scrollTop === scrollBefore, `选择后菜单滚动位置 ${list.scrollTop} ≠ ${scrollBefore}`);
            h.assert(document.activeElement?.dataset.id === "3",
                `选择后焦点未留在当前菜单项：${document.activeElement?.className ?? "无"}/${document.activeElement?.dataset?.id ?? "-"}`);
            h.assert(h.menuItem("3").getAttribute("aria-checked") === "true", "三星勾选未原地更新");
            h.assert(h.menuItem("all").getAttribute("aria-checked") === "false", "全部未随多选取消");

            h.key("ArrowDown");
            await h.tick(20);
            h.key("Enter");
            await h.tick(60);
            h.deepEqual(app.state.ratingFilters, ["3", "4"], "多选并集未生效");
            h.assert(h.menuItem("4").getAttribute("aria-checked") === "true", "四星勾选未原地更新");

            h.click(h.menuItem("all"));
            await h.tick(60);
            h.deepEqual(app.state.ratingFilters, ["all"], "点全部未清空条件");
            h.assert(h.menu() === list, "点全部关闭了菜单");
            h.assert(h.menuItem("3").getAttribute("aria-checked") === "false", "点全部后旧条件仍勾选");

            h.click(h.menuItem("3"));
            h.click(h.menuItem("4"));
            await h.tick(60);
            h.deepEqual(app.state.ratingFilters, ["3", "4"], "多选条件未按并集保留");
            h.click(h.menuItem("3"));
            h.click(h.menuItem("4"));
            await h.tick(60);
            h.deepEqual(app.state.ratingFilters, ["all"], "取消最后一项未回到全部");
            h.assert(h.menuItem("all").getAttribute("aria-checked") === "true", "回到全部后未勾选全部");

            app.updateSettings({ layoutMode: "row" });
            await h.tick(120);
            h.assert(h.menu() === null, "筛选入口移走后菜单仍展开");
            h.assert(app.state.dropdownOpen === false, "入口移走后下拉状态未复位");

            app.updateSettings({ layoutMode: "auto" });
            shell.setWindowSize(1200, 850);
            await h.tick(120);
            await h.openMainMenu();
            h.click(h.menuItem("film"));
            await h.tick(80);
            h.assert(h.menu() === null, "主图菜单选择后未关闭");
        },
    },
    {
        id: "FILTER-08d",
        title: "手机合体筛选/更多状态层按 shell.glass.state.inset 同心内缩全圆角，竖屏圆钮状态层铺满整圆",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            app.updateSettings({ layoutMode: "phone" });
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            h.assert(app.state.layout.orientation === "portrait", "竖屏排布未生效");
            // FILTER-07/08：竖屏筛选是独立 shell.glass.button.size 圆按钮，状态层 inset 0 且与按钮同圆。
            const portraitEntry = h.dom(".pv-filter-entry");
            const portraitState = assertFullShapeState(h, portraitEntry, "竖屏筛选圆钮");
            h.assert(Math.abs(portraitState.width - t("shell.glass.button.size")) <= 0.5
                && Math.abs(portraitState.height - t("shell.glass.button.size")) <= 0.5,
            `竖屏筛选状态层 ${portraitState.width}×${portraitState.height}`);
            h.assert(parseFloat(getComputedStyle(portraitEntry).borderTopLeftRadius)
                === t("shell.glass.button.size") / 2, "竖屏筛选圆钮不是正圆");
            const portraitHover = computedState(portraitEntry, ".pv-filter-entry:hover", { pseudo: "::after" });
            h.assert(portraitHover !== null && colorMatches(portraitHover.backgroundColor, t("color.menu.item.hover")),
                `竖屏圆钮悬停 ${portraitHover?.backgroundColor}`);

            // 横屏合体：两段各取 shell.glass.button.size，状态层按 shell.glass.state.inset 同心内缩后取全圆角。
            shell.setWindowSize(844, 390);
            await h.tick(120);
            const filter = app.state.layout.filter;
            h.assert(filter.kind === "composite" && filter.composite.w === 2 * t("shell.glass.button.size"), `手机横屏筛选不是合体：${filter.kind}`);
            const entry = h.dom(".pv-filter-entry");
            const more = h.dom(".pv-filter-more");
            const inset = t("shell.glass.state.inset");
            for (const [node, label] of [[entry, "筛选段"], [more, "更多段"]]) {
                const state = stateLayer(node);
                h.assert(state.inset.every((value) => Math.abs(value - inset) <= 0.5),
                    `${label}状态层内缩 ${state.inset} ≠ ${inset}`);
                h.assert(state.radius >= Math.min(state.width, state.height) / 2, `${label}状态层圆角 ${state.radius} 不足全圆`);
                h.assert(Math.abs(state.width - (t("shell.glass.button.size") - inset * 2)) <= 0.5
                    && Math.abs(state.height - (t("shell.glass.button.size") - inset * 2)) <= 0.5,
                `${label}状态层不是同心正圆：${state.width}×${state.height}`);
                h.assert(getComputedStyle(node).backgroundColor === "rgba(0, 0, 0, 0)",
                    `${label}重复铺玻璃底`);
            }
            h.assert(parseFloat(getComputedStyle(entry).borderTopLeftRadius) === t("shell.glass.button.size") / 2
                && parseFloat(getComputedStyle(more).borderTopRightRadius) === t("shell.glass.button.size") / 2,
            "合体段外端未保留整胶囊圆角");
            const capsule = h.dom(".pv-filter-capsule");
            h.assert(getComputedStyle(capsule).backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                "合体胶囊缺少共享模糊");
            assertGlassRing(h, capsule, "合体胶囊");

            h.click(entry);
            await h.tick(40);
            h.assert(entry.getAttribute("aria-expanded") === "true", "筛选段未进入展开态");
            h.assert(colorMatches(getComputedStyle(entry, "::after").backgroundColor, t("color.menu.item.pressed")),
                `筛选段展开态不是按下色：${getComputedStyle(entry, "::after").backgroundColor}`);
            h.key("Escape");
            await h.tick(40);
            h.assert(entry.getAttribute("aria-expanded") === "false", "收起后展开态未清除");
            h.assert(getComputedStyle(entry, "::after").backgroundColor === "rgba(0, 0, 0, 0)",
                "收起后筛选段仍保留状态底色");
        },
    },
    {
        id: "FILTER-08e",
        title: "手机筛选菜单 menu.mobile.width 宽大圆角、3 列排序网格 + 9 星 + 2 方向，激活条件改蓝玻璃入口",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            app.updateSettings({ layoutMode: "phone" });
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            h.assert(app.state.layout.form === "phone" && app.state.layout.orientation === "portrait",
                "390×844 未进入手机竖屏");
            await h.openFilter();

            const surface = h.dom(".pv-menu-surface.is-mobile");
            const menu = h.dom(".pv-menu.is-mobile");
            const surfaceRect = surface.getBoundingClientRect();
            const surfaceStyle = getComputedStyle(surface);
            h.assert(surfaceRect.width >= t("menu.mobile.width"),
                `手机菜单宽 ${surfaceRect.width} < ${t("menu.mobile.width")}`);
            h.assert(surfaceStyle.borderTopLeftRadius === `${t("menu.mobile.cornerRadius")}px`,
                `手机菜单圆角 ${surfaceStyle.borderTopLeftRadius}`);
            h.assert(surfaceStyle.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `手机菜单模糊 ${surfaceStyle.backdropFilter}`);
            const filterEntry = h.dom(".pv-filter-entry");
            h.assert(Math.abs(surfaceRect.top - (filterEntry.getBoundingClientRect().bottom + t("shell.glass.group.gap"))) <= 1,
                `手机筛选弹层未在入口下方留 ${t("shell.glass.group.gap")}：${surfaceRect.top - filterEntry.getBoundingClientRect().bottom}`);
            assertGlassRing(h, surface, "手机筛选菜单");
            assertPopupShadow(h, surface, "手机筛选菜单", t);

            // FILTER-08：顶部 3 列排序网格（图标上、文字下），选中项取 iOS 浅白底。
            const grid = menu.firstElementChild;
            h.assert(grid?.classList.contains("pv-menu-sort-grid"), "手机菜单顶部不是排序网格");
            h.assert(getComputedStyle(grid).marginBottom === `${t("menu.mobile.sort.marginBottom")}px`,
                `排序网格下留白 ${getComputedStyle(grid).marginBottom}`);
            const tiles = [...grid.querySelectorAll(".pv-menu-sort-tile")];
            h.assert(tiles.length === 3, `排序网格列数 ${tiles.length} ≠ 3`);
            h.assert(getComputedStyle(grid).gridTemplateColumns.split(/\s+/).length === 3,
                `排序网格不是 3 列：${getComputedStyle(grid).gridTemplateColumns}`);
            const selectedTile = tiles.find((tile) => tile.classList.contains("is-selected"));
            h.assert(selectedTile !== undefined, "排序网格没有当前项");
            // 打开菜单时焦点可能正落在当前项上，先取掉焦点类核对常态，再逐级验证悬停 / 按下。
            const selectedFocused = selectedTile.classList.contains("is-focused");
            selectedTile.classList.remove("is-focused");
            h.assert(colorMatches(getComputedStyle(selectedTile).backgroundColor, t("color.menu.sort.selected")),
                `排序网格选中底 ${getComputedStyle(selectedTile).backgroundColor}`);
            for (const tile of tiles) {
                h.assert(Math.round(tile.getBoundingClientRect().height) === t("menu.mobile.sort.height"),
                    `排序网格高 ${tile.getBoundingClientRect().height}`);
                h.assert(Math.round(parseFloat(getComputedStyle(tile).borderTopLeftRadius))
                    === t("menu.mobile.sort.cornerRadius"), "排序网格圆角不符");
                h.assert(parseFloat(getComputedStyle(tile).rowGap) === t("menu.mobile.sort.iconGap"),
                    `排序网格图标间距 ${getComputedStyle(tile).rowGap}`);
            }
            // 选中项悬停 / 按下用本体更高一档白底，状态层保持透明，层级递进不叠色。
            selectedTile.classList.add("is-focused");
            h.assert(colorMatches(getComputedStyle(selectedTile).backgroundColor, t("color.menu.sort.selected.hover")),
                `排序网格选中悬停底 ${getComputedStyle(selectedTile).backgroundColor}`);
            h.assert(getComputedStyle(selectedTile, "::after").backgroundColor === "rgba(0, 0, 0, 0)",
                "排序网格选中悬停仍叠状态层");
            selectedTile.classList.remove("is-focused");
            selectedTile.classList.add("is-pressed");
            h.assert(colorMatches(getComputedStyle(selectedTile).backgroundColor, t("color.menu.sort.selected.pressed")),
                `排序网格选中按下底 ${getComputedStyle(selectedTile).backgroundColor}`);
            h.assert(getComputedStyle(selectedTile, "::after").backgroundColor === "rgba(0, 0, 0, 0)",
                "排序网格选中按下仍叠状态层");
            selectedTile.classList.remove("is-pressed");
            if (selectedFocused) selectedTile.classList.add("is-focused");

            const ratingItems = h.domAll('.pv-menu.is-mobile .pv-menu-item[data-group="rating"]');
            const orderItems = h.domAll('.pv-menu.is-mobile .pv-menu-item[data-group="order"]');
            h.assert(ratingItems.length === 9, `手机扁平星级 ${ratingItems.length} ≠ 9`);
            h.assert(orderItems.length === 2, `手机排序方向 ${orderItems.length} ≠ 2`);
            h.assert(ratingItems.every((row) => row.getAttribute("role") === "menuitemcheckbox"),
                "手机星级仍混入桌面快捷区单选");
            const rows = h.domAll(".pv-menu.is-mobile .pv-menu-item");
            for (const row of rows) {
                h.assert(Math.round(row.getBoundingClientRect().height) === t("menu.mobile.row.height"),
                    `手机菜单行高 ${row.getBoundingClientRect().height} ≠ ${t("menu.mobile.row.height")}`);
                const rowStyle = getComputedStyle(row);
                h.assert(rowStyle.paddingLeft === `${t("menu.mobile.row.paddingX")}px`
                    && rowStyle.paddingRight === `${t("menu.mobile.row.paddingX")}px`,
                `手机菜单行内边距 ${rowStyle.paddingLeft}/${rowStyle.paddingRight}`);
                const state = getComputedStyle(row, "::after");
                h.assert(parseFloat(state.top) === 0 && parseFloat(state.left) === 0
                    && parseFloat(state.borderTopLeftRadius) >= row.getBoundingClientRect().height / 2,
                `手机菜单行状态层不是整行胶囊：${state.top}/${state.borderTopLeftRadius}`);
            }
            h.assert(getComputedStyle(menu).fontSize === `${t("menu.mobile.row.fontSize")}px`,
                `手机菜单字号 ${getComputedStyle(menu).fontSize}`);
            h.assert(colorMatches(getComputedStyle(menu).color, t("color.text.primary")),
                `手机菜单常态前景 ${getComputedStyle(menu).color}`);
            const mobileRow = rows.find((row) => !row.classList.contains("is-focused"));
            h.assert(mobileRow !== undefined, "手机菜单没有可校验悬停的空闲行");
            mobileRow.classList.add("is-focused");
            h.assert(colorMatches(getComputedStyle(mobileRow, "::after").backgroundColor, t("color.menu.item.hover")),
                `手机菜单悬停状态层 ${getComputedStyle(mobileRow, "::after").backgroundColor}`);
            mobileRow.classList.add("is-pressed");
            h.assert(colorMatches(getComputedStyle(mobileRow, "::after").backgroundColor, t("color.menu.item.pressed")),
                `手机菜单按压状态层 ${getComputedStyle(mobileRow, "::after").backgroundColor}`);
            mobileRow.classList.remove("is-pressed");
            mobileRow.classList.remove("is-focused");
            const mobileCount = getComputedStyle(ratingItems[0].querySelector(".pv-menu-count"));
            h.assert(mobileCount.fontSize === `${t("menu.mobile.count.fontSize")}px`,
                `手机菜单张数字号 ${mobileCount.fontSize}`);
            h.assert(Math.abs(parseFloat(mobileCount.marginRight)
                - (t("menu.count.trailingInset") - t("menu.mobile.row.paddingX"))) <= 0.5,
            `手机菜单张数右内缩 ${mobileCount.marginRight}`);
            const mobileSeparatorRule = cssRule(".pv-menu.is-mobile .pv-menu-sep");
            h.assert(mobileSeparatorRule !== null
                && mobileSeparatorRule.style.margin.includes("--pv-menu-mobile-separator-paddingY"),
            "手机菜单分隔线未取手机留白令牌");

            // 选择非「全部」星级：筛选入口切强调蓝玻璃并换成对应的激活筛选图标。
            h.click(h.menuItem("3"));
            await h.tick(80);
            h.deepEqual(app.state.ratingFilters, ["3"], "手机星级未按扁平多选应用");
            const entry = h.dom(".pv-filter-entry");
            h.assert(entry.classList.contains("is-filter-active"), "激活星级条件后筛选入口未取强调态");
            // 菜单仍展开时入口处按下态，取强调蓝的按下色阶。
            h.assert(colorMatches(getComputedStyle(entry).backgroundColor, t("color.filter.active.pressed.background")),
                `筛选入口展开态底色 ${getComputedStyle(entry).backgroundColor}`);
            h.assert(getComputedStyle(entry).backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                "筛选入口强调态丢失玻璃模糊");
            h.assert(entry.querySelector(".pv-filter-glyph .pv-icon-glyph").textContent === codepoint("filter.rating3"),
                "筛选入口未换成对应星级的激活图标");

            h.key("Escape");
            await h.tick(40);
            h.assert(h.menu() === null, "Esc 未关闭手机筛选菜单");
            // 收起后回到强调玻璃常态；悬停 / 按下改玻璃自身色阶，不叠白色状态层。
            h.assert(colorMatches(getComputedStyle(entry).backgroundColor, t("color.filter.active.background")),
                `筛选入口强调底 ${getComputedStyle(entry).backgroundColor}`);
            const activeHover = computedState(entry, ".pv-filter-layer.is-portrait .pv-filter-entry.is-filter-active:hover");
            h.assert(activeHover !== null
                && colorMatches(activeHover.backgroundColor, t("color.filter.active.hover.background")),
            `竖屏强调悬停底 ${activeHover?.backgroundColor}`);
            const activeHoverRing = computedState(entry,
                ".pv-filter-layer.is-portrait .pv-filter-entry.is-filter-active:hover", { pseudo: "::before" });
            h.assert(activeHoverRing !== null
                && activeHoverRing.backgroundImage.includes(cssNumbers(t("color.filter.active.hover.border"))),
            `竖屏强调悬停描边 ${activeHoverRing?.backgroundImage}`);
            const activePressedLayer = computedState(entry,
                ".pv-filter-layer.is-portrait .pv-filter-entry.is-filter-active:active", { pseudo: "::after", state: ":active" });
            h.assert(activePressedLayer?.backgroundColor === "rgba(0, 0, 0, 0)",
                `竖屏强调按下叠了白色状态层：${activePressedLayer?.backgroundColor}`);
            h.assert(colorMatches(computedState(entry, ".pv-filter-layer.is-portrait .pv-filter-entry.is-filter-active:active",
                { state: ":active" }).backgroundColor, t("color.filter.active.pressed.background")),
            "竖屏强调按下未取按下色阶");

            // 手机横屏合体：整段取强调蓝底，悬停 / 按下在内缩正圆上加深。
            shell.setWindowSize(844, 390);
            await h.tick(120);
            const compositeEntry = h.dom(".pv-filter-entry");
            h.assert(compositeEntry.classList.contains("is-filter-active"), "横屏强调条件丢失");
            h.assert(colorMatches(getComputedStyle(compositeEntry).backgroundColor, t("color.filter.active.background")),
                `横屏强调底 ${getComputedStyle(compositeEntry).backgroundColor}`);
            const compositeHover = computedState(compositeEntry,
                ".pv-filter-layer.is-composite .pv-filter-entry.is-filter-active:hover", { pseudo: "::after" });
            h.assert(compositeHover !== null
                && colorMatches(compositeHover.backgroundColor, t("color.filter.active.hover.background")),
            `横屏强调悬停底 ${compositeHover?.backgroundColor}`);
            const compositePressed = computedState(compositeEntry,
                ".pv-filter-layer.is-composite .pv-filter-entry.is-filter-active:active",
                { pseudo: "::after", state: ":active" });
            h.assert(compositePressed !== null
                && colorMatches(compositePressed.backgroundColor, t("color.filter.active.pressed.background")),
            `横屏强调按下底 ${compositePressed?.backgroundColor}`);

            app.updateSettings({ layoutMode: "auto" });
            shell.setSafeArea(null);
        },
    },
    {
        id: "FILTER-10",
        title: "空结果胶片栏留空，筛选条件保留",
        async run(shell, h) {
            const { app } = shell;
            app.updateSettings({ sameNameAsOne: false });
            await h.tick(60);
            await h.openFilter();
            h.click(h.menuItem("rejected"));
            await h.tick(100);
            h.assert(h.menu() !== null, "选中后筛选菜单被关闭");
            h.key("Escape");
            await h.tick(40);
            app.openFolder("night");
            await h.tick(120);
            h.assert(app.state.count === 0, `空结果计数 ${app.state.count} ≠ 0`);
            h.assert(h.filmScroller().textContent.trim() === "", `胶片栏空态有文字：${h.filmScroller().textContent}`);
            h.assert(document.querySelector(".pv-film-empty") === null, "胶片栏仍有空状态元素");
            h.assert(!h.dom(".pv-filter-entry").disabled, "空结果时筛选入口被禁用");
            await h.openFilter();
            const checked = h.domAll('.pv-menu .pv-menu-item[data-group="rating"]').find((node) => node.getAttribute("aria-checked") === "true");
            h.assert(checked && checked.dataset.id === "rejected", "空结果时星级筛选条件未保留");
        },
    },
    {
        id: "MENU-01",
        title: "主图右键菜单的项、顺序、分组与勾选",
        async run(shell, h) {
            const { app } = shell;
            await h.openMainMenu();
            const nodes = [...h.menu().children].map((node) => (
                node.classList.contains("pv-menu-sep") ? "---" : node.dataset.id
            ));
            h.deepEqual(nodes, ["open-file", "open-folder", "---", "film", "analysis", "control", "---", "enhance"],
                "菜单项或分组顺序不符");
            const labels = h.domAll(".pv-menu .pv-menu-item").map((node) => node.querySelector(".pv-menu-label").textContent);
            h.deepEqual(labels, ["打开文件…", "打开文件夹…", "胶片栏", "分析栏", "控制栏", "雾天增强"], "菜单文案不符");
            // MENU-06：图标角色固定，增强复用命令图标；DOM 顺序为「勾选列 → 图标 → 文字」，不设快捷键列。
            h.deepEqual(app.menuModel().map((item) => item.icon),
                ["menu.openFile", "command.open", "menu.filmstrip", "command.analysis",
                    "menu.control", "command.enhance"], "菜单图标角色不符");
            const rows = h.domAll(".pv-menu .pv-menu-item");
            h.deepEqual(rows.map((row) => [...row.children].map((child) => child.className)),
                rows.map(() => ["pv-menu-mark", "pv-icon pv-menu-icon", "pv-menu-label"]),
                "菜单项列顺序不是「勾选列 → 图标 → 文字」");
            h.assert(document.querySelector(".pv-menu-shortcut") === null, "主图菜单仍渲染快捷键列");
            h.deepEqual(rows.map((row) => row.querySelector(".pv-menu-icon").textContent),
                app.menuModel().map((item) => codepoint(item.icon)), "菜单项图标字形不符");
            h.assert(h.menuItem("film").getAttribute("aria-checked") === "true", "胶片栏勾选未反映可见性");
            h.assert(h.menuItem("control").getAttribute("aria-checked") === "true", "控制栏勾选未反映可见性");
            h.assert(h.menuItem("analysis").getAttribute("aria-checked") === "false", "分析栏勾选未反映可见性");
            h.assert(app.state.photo !== null, "菜单打开改变了当前照片");
        },
    },
    {
        id: "MENU-02",
        title: "菜单动作与按钮同语义、隐藏文件栏扩大主图、Esc 不穿透",
        async run(shell, h) {
            const { app } = shell;
            const photoWidth = app.state.layout.panes.fitRect.w;
            await h.openMainMenu();
            h.click(h.menuItem("film"));
            await h.tick(120);
            h.assert(app.state.panes.film === false, "菜单未隐藏文件栏");
            h.assert(h.dom(".pv-pane-file").hidden, "文件栏节点仍可见");
            h.assert(app.state.layout.panes.fitRect.w > photoWidth, "隐藏文件栏后适应区未扩大");

            await h.openMainMenu();
            h.assert(h.menuItem("film").getAttribute("aria-checked") === "false", "重新弹出未读取最新勾选");
            h.click(h.menuItem("film"));
            await h.tick(120);
            h.assert(app.state.panes.film === true, "菜单未恢复文件栏");

            await h.openMainMenu();
            const displayed = app.state.displayedId;
            const viewport = JSON.stringify(app.state.viewport);
            h.key("Escape");
            await h.tick();
            h.assert(h.menu() === null, "Esc 未关闭主图菜单");
            h.assert(app.state.displayedId === displayed, "Esc 穿透到底层照片");
            h.assert(JSON.stringify(app.state.viewport) === viewport, "Esc 改变了主图视口");
        },
    },
    {
        id: "MENU-03",
        title: "自绘菜单外观：玻璃弹层、项高 menu.item.height、内缩圆角状态层、勾选列共享、系统强调蓝高亮",
        async run(shell, h) {
            const t = (name) => shell.t(name);
            const windowEl = h.dom(".pv-window");
            const canvas = h.photoCanvas();
            const photoRect = canvas.getBoundingClientRect();
            const windowRect = windowEl.getBoundingClientRect();
            const pointerX = photoRect.left + photoRect.width / 2;
            const pointerY = photoRect.top + photoRect.height / 2;
            h.contextmenu(canvas, pointerX, pointerY);
            await h.tick(20);

            const menu = h.menu();
            const menuRect = menu.getBoundingClientRect();
            const menuStyle = getComputedStyle(menu);
            const surface = h.dom(".pv-menu-surface");
            const surfaceStyle = getComputedStyle(surface);
            h.assert(Math.abs(menuRect.left - (pointerX - windowRect.left)) <= 1,
                `右键菜单位置 ${menuRect.left - windowRect.left} ≠ 指针 ${pointerX - windowRect.left}`);
            h.assert(Math.abs(menuRect.top - (pointerY - windowRect.top)) <= 1,
                `右键菜单位置 ${menuRect.top - windowRect.top} ≠ 指针 ${pointerY - windowRect.top}`);
            h.assert(colorMatches(surfaceStyle.backgroundColor, t("color.popup.background"), t("popup.glass.web.surface.opacity")),
                `弹层底色 ${surfaceStyle.backgroundColor}`);
            h.assert(surfaceStyle.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `弹层模糊 ${surfaceStyle.backdropFilter}`);
            h.assert(surfaceStyle.borderTopWidth === "0px", `弹层描边占用边框：${surfaceStyle.borderTopWidth}`);
            assertPopupShadow(h, surface, "主图菜单", t);
            h.assert(surfaceStyle.borderTopLeftRadius === `${t("popup.glass.web.cornerRadius")}px`,
                `弹层圆角 ${surfaceStyle.borderTopLeftRadius}`);
            assertGlassRing(h, surface, "主图菜单");
            h.assert(menuStyle.fontSize === `${t("menu.item.fontSize")}px`, `菜单字号 ${menuStyle.fontSize}`);
            h.assert(menuStyle.fontWeight === String(t("menu.desktop.fontWeight")), `菜单字重 ${menuStyle.fontWeight}`);
            h.assert(menuStyle.paddingTop === `${t("menu.desktop.paddingY")}px`
                && menuStyle.paddingBottom === `${t("menu.desktop.paddingY")}px`,
            `菜单上下内边距 ${menuStyle.paddingTop}/${menuStyle.paddingBottom}`);
            h.assert(colorMatches(menuStyle.color, t("color.menu.desktop.foreground")),
                `菜单常态前景 ${menuStyle.color}`);

            const items = h.domAll(".pv-menu .pv-menu-item");
            h.assert(items.every((node) => node.offsetHeight === t("menu.item.height")),
                `菜单项高 ${items.map((node) => node.offsetHeight).join(",")} ≠ ${t("menu.item.height")}`);
            const itemStyle = getComputedStyle(items[0]);
            h.assert(itemStyle.paddingLeft === `${t("menu.desktop.check.inset")}px`,
                `含勾选列的菜单项左内边距 ${itemStyle.paddingLeft}`);
            h.assert(itemStyle.paddingRight === `${t("menu.item.paddingX")}px`, `菜单项右内边距 ${itemStyle.paddingRight}`);

            // 勾选列：菜单中有勾选项时所有项都让出 menu.desktop.check.size + menu.desktop.check.gap。
            h.assert(menu.classList.contains("has-check"), "含勾选项的菜单未启用勾选列");
            for (const item of items) {
                const mark = item.querySelector(".pv-menu-mark");
                h.assert(mark !== null, `菜单项 ${item.dataset.id} 未让出勾选列`);
                h.assert(mark.offsetWidth === t("menu.desktop.check.size"), `勾选列宽 ${mark.offsetWidth}`);
                h.assert(getComputedStyle(mark).marginRight === `${t("menu.desktop.check.gap")}px`, "勾选列间距不符");
                h.assert(getComputedStyle(mark).fontSize === `${t("menu.desktop.check.fontSize")}px`,
                    `勾选字号 ${getComputedStyle(mark).fontSize}`);
            }
            const checkedMark = h.menuItem("film").querySelector(".pv-menu-mark");
            h.assert(checkedMark.textContent === codepoint("common.check"),
                `勾选字形不是 common.check：U+${checkedMark.textContent.codePointAt(0).toString(16)}`);
            h.assert(h.menuItem("analysis").querySelector(".pv-menu-mark").textContent === "", "未勾选项仍画勾号");

            // MENU-06：命令图标占勾选列右侧 menu.desktop.icon.size 列、字号 menu.desktop.icon.fontSize、与文字间距 menu.desktop.icon.gap。
            for (const item of items) {
                const glyph = item.querySelector(".pv-menu-icon");
                h.assert(glyph !== null, `菜单项 ${item.dataset.id} 缺少命令图标`);
                h.assert(glyph.offsetWidth === t("menu.desktop.icon.size"),
                    `图标列宽 ${glyph.offsetWidth} ≠ ${t("menu.desktop.icon.size")}`);
                const glyphStyle = getComputedStyle(glyph);
                h.assert(glyphStyle.marginRight === `${t("menu.desktop.icon.gap")}px`, `图标与文字间距 ${glyphStyle.marginRight}`);
                h.assert(glyphStyle.fontSize === `${t("menu.desktop.icon.fontSize")}px`, `图标字号 ${glyphStyle.fontSize}`);
                h.assert(glyphStyle.fontFamily === "fluent-pv", `菜单图标字体 ${glyphStyle.fontFamily}`);
                h.assert(fluentFontLoaded("fluent-pv"), "Fluent Regular 字体未实际加载");
                const textLeft = item.querySelector(".pv-menu-label").getBoundingClientRect().left;
                h.assert(Math.abs(textLeft - glyph.getBoundingClientRect().right - t("menu.desktop.icon.gap")) <= 0.5,
                    `图标与文字实际间距 ${textLeft - glyph.getBoundingClientRect().right}`);
            }
            // 勾选项保留图标：勾选列与图标列是两条独立的列。
            h.assert(h.menuItem("film").querySelector(".pv-menu-mark").textContent !== ""
                && h.menuItem("film").querySelector(".pv-menu-icon").textContent !== "", "勾选项丢了命令图标");
            h.assert(document.querySelector(".pv-menu-shortcut") === null, "主图菜单仍渲染快捷键列");

            // 悬停/键盘聚焦取桌面强调蓝并提至纯白前景；禁用项不显示状态层。
            const row = h.menuItem("enhance");
            h.assert(colorMatches(getComputedStyle(row).color, t("color.menu.desktop.foreground")),
                `菜单项常态前景 ${getComputedStyle(row).color}`);
            const rowState = getComputedStyle(row, "::after");
            h.assert(parseFloat(rowState.left) === t("menu.web.item.inset")
                && parseFloat(rowState.right) === t("menu.web.item.inset"),
            `悬停状态层左右内缩 ${rowState.left}/${rowState.right}`);
            h.assert(rowState.borderTopLeftRadius === `${t("menu.web.item.cornerRadius")}px`,
                `悬停状态层圆角 ${rowState.borderTopLeftRadius}`);
            h.assert(getComputedStyle(row).backgroundColor === "rgba(0, 0, 0, 0)", "悬停仍整行铺底");
            row.dispatchEvent(new PointerEvent("pointerenter", { bubbles: false }));
            await h.tick(20);
            h.assert(row.classList.contains("is-focused"), "悬停未高亮整行");
            h.assert(colorMatches(getComputedStyle(row, "::after").backgroundColor, t("color.menu.desktop.hover")),
                `悬停状态层 ${getComputedStyle(row, "::after").backgroundColor}`);
            h.assert(colorMatches(getComputedStyle(row).color, t("color.text.primary")), "悬停未把前景提至纯白");
            row.classList.add("is-pressed");
            h.assert(colorMatches(getComputedStyle(row, "::after").backgroundColor, t("color.menu.desktop.pressed")),
                `按压状态层 ${getComputedStyle(row, "::after").backgroundColor}`);
            h.assert(colorMatches(getComputedStyle(row).color, t("color.text.primary")), "按压未保持纯白前景");
            row.classList.remove("is-pressed");
            row.classList.add("is-disabled");
            h.assert(getComputedStyle(row, "::after").backgroundColor === "rgba(0, 0, 0, 0)", "禁用项仍显示状态层");
            h.assert(colorMatches(getComputedStyle(row).color, t("color.menu.foreground.disabled")),
                "禁用项标签未同步降暗");
            h.assert(colorMatches(getComputedStyle(row.querySelector(".pv-menu-icon")).color,
                t("color.menu.foreground.disabled")), "禁用项图标未同步降暗");
            const disabledCountRule = cssRule(".pv-menu-item.is-disabled .pv-menu-count");
            h.assert(disabledCountRule !== null
                && disabledCountRule.style.color.includes("--pv-color-menu-foreground-disabled"),
            "禁用项张数未同步降暗");
            row.classList.remove("is-disabled");

            // 分隔线与禁用文字。
            const separator = h.dom(".pv-menu-sep");
            const separatorStyle = getComputedStyle(separator);
            h.assert(separatorStyle.height === `${t("menu.separator.thickness")}px`,
                `分隔线厚 ${separatorStyle.height}`);
            h.assert(separatorStyle.marginTop === `${t("menu.separator.paddingY")}px`
                && separatorStyle.marginBottom === `${t("menu.separator.paddingY")}px`,
            `分隔线上下留白 ${separatorStyle.marginTop}/${separatorStyle.marginBottom}`);
            h.assert(separatorStyle.marginLeft === `${t("menu.desktop.separator.inset")}px`
                && separatorStyle.marginRight === `${t("menu.desktop.separator.inset")}px`,
            `分隔线左右内缩 ${separatorStyle.marginLeft}/${separatorStyle.marginRight}`);
            h.assert(colorMatches(separatorStyle.backgroundColor, t("color.menu.separator")), "分隔线颜色不符");

            h.key("Escape");
            await h.tick(40);
            h.assert(h.menu() === null, "Esc 未关闭菜单");
        },
    },
    {
        id: "MENU-03b",
        title: "禁用项不接收悬停焦点；手机主图触屏长按 input.longPress.delay 弹手机菜单且不触发首屏打开",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);

            // MENU-03：桌面禁用项划过不获得 .is-focused，也不画状态层。
            app.openFolder("empty");
            app.updateSettings({ layoutMode: "row" });
            shell.setWindowSize(1200, 850);
            await h.tick(120);
            await h.openMainMenu();
            const disabled = h.menuItem("enhance");
            const enabled = h.menuItem("film");
            h.assert(disabled.classList.contains("is-disabled"), "空态雾天增强未禁用");
            h.pointer(disabled, "pointerenter", disabled.getBoundingClientRect().left + 4,
                disabled.getBoundingClientRect().top + 4);
            await h.tick(20);
            h.assert(!disabled.classList.contains("is-focused"), "禁用项在 pointerenter 时获得了 .is-focused");
            h.assert(getComputedStyle(disabled, "::after").backgroundColor === "rgba(0, 0, 0, 0)",
                "禁用项仍绘制悬停状态层");
            h.pointer(enabled, "pointerenter", enabled.getBoundingClientRect().left + 4,
                enabled.getBoundingClientRect().top + 4);
            await h.tick(20);
            h.assert(enabled.classList.contains("is-focused"), "可用项未接收悬停焦点");
            h.key("Escape");
            await h.tick(40);
            h.assert(h.menu() === null, "Esc 未关闭主图菜单");

            // MENU-03：手机主图触屏静压 input.longPress.delay 弹手机形态菜单；长按抬起后的 click 不触发首屏打开。
            app.updateSettings({ layoutMode: "phone" });
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            const canvas = h.photoCanvas();
            const rect = canvas.getBoundingClientRect();
            const x = rect.left + rect.width / 2;
            const y = rect.top + rect.height / 2;
            const original = app.requestOpenFromStartScreen;
            let calls = 0;
            app.requestOpenFromStartScreen = () => {
                calls += 1;
                return false;
            };
            try {
                h.pointer(canvas, "pointerdown", x, y, { pointerType: "touch", pointerId: 31 });
                await h.wait(t("input.longPress.delay") + 120);
                const phoneMenu = h.menu();
                h.assert(phoneMenu !== null && phoneMenu.classList.contains("is-mobile"),
                    "手机主图长按未弹出手机形态菜单");
                const phoneSurface = h.dom(".pv-menu-surface.is-mobile");
                h.assert(phoneSurface.getBoundingClientRect().width >= t("menu.mobile.width") - 0.5,
                    `手机菜单宽 ${phoneSurface.getBoundingClientRect().width}`);
                h.pointer(canvas, "pointerup", x, y, { pointerType: "touch", pointerId: 31 });
                h.click(canvas);
                await h.tick(40);
                h.assert(calls === 0, `长按抬起后的 click 仍打开首屏 ${calls} 次`);
                h.assert(h.dom(".pv-picker").hidden === true, "长按后触发了空态打开选择器");
                h.assert(h.menu() !== null, "长按菜单被抬起后的 click 关闭");
                h.key("Escape");
                await h.tick(40);
                h.assert(h.menu() === null, "Esc 未关闭手机主图菜单");
                // 触摸长按会把主图的指针类型留在 touch；补一次鼠标按压，避免后续双击检查被误判为触屏。
                h.pointer(canvas, "pointerdown", x, y, { pointerType: "mouse", pointerId: 32 });
                h.pointer(canvas, "pointerup", x, y, { pointerType: "mouse", pointerId: 32 });
                await h.tick(20);
            } finally {
                app.requestOpenFromStartScreen = original;
            }
            shell.setSafeArea(null);
            app.updateSettings({ layoutMode: "auto" });
        },
    },
    {
        id: "MENU-07",
        title: "无照片时打开与栏位可用、雾天增强置灰",
        async run(shell, h) {
            const { app } = shell;
            app.openFolder("empty");
            await h.tick(120);
            h.assert(app.state.photo === null, "空文件夹仍有当前照片");
            await h.openMainMenu();
            h.assert(h.menuItem("enhance").getAttribute("aria-disabled") === "true", "无照片时雾天增强未置灰");
            h.assert(h.menuItem("enhance").classList.contains("is-disabled"), "雾天增强缺少禁用样式");
            h.assert(h.menuItem("film").getAttribute("aria-disabled") === "false", "无照片时胶片栏被禁用");
            h.assert(h.menuItem("open-file").getAttribute("aria-disabled") === "false", "无照片时打开文件被禁用");
        },
    },
    {
        id: "MENU-05",
        title: "卡片长按：非冲突单条目含拍摄时间，触屏点星只选卡，同一次触摸拖到星槽提交",
        async run(shell, h) {
            const { app } = shell;
            const writable = (card) => !card.photo.fault?.write
                && !card.companions.some((photo) => photo.fault?.write)
                && ratingSources(card).every((source) => ratingWriteBlockReason(source) === null);
            const candidates = app.state.cards.slice(0, 8);
            const target = candidates.find((card) => card.companions.length > 0
                && !hasRatingConflict(card) && writable(card) && displayStars(card.photo) !== 3);
            h.assert(target, "harbor 中找不到非冲突同名合并卡");
            const node = h.filmCardByKey(target.key);
            h.assert(node, "目标卡片未渲染");
            h.assert(!node.classList.contains("pv-card-small"), "目标不是大档卡片");

            // RATING-04：触屏点大档星行只选中卡片，不写值。
            const displayed = app.state.displayedId;
            const tapCard = candidates.find((card) => card.key !== target.key
                && !hasRatingConflict(card) && writable(card));
            h.assert(tapCard, "找不到触屏点星的目标卡片");
            const tapNode = h.filmCardByKey(tapCard.key);
            h.assert(tapNode, "触屏点星目标未渲染");
            const tapValue = displayStars(tapCard.photo) === 2 ? 3 : 2;
            const tapStar = tapNode.querySelector(`.pv-card-star[data-rating="${tapValue}"]`);
            const tapBefore = tapCard.photo.rating;
            const tapRect = tapStar.getBoundingClientRect();
            const tapX = tapRect.left + tapRect.width / 2;
            const tapY = tapRect.top + tapRect.height / 2;
            h.pointer(tapStar, "pointerdown", tapX, tapY, { pointerType: "touch", pointerId: 21 });
            h.pointer(tapStar, "pointerup", tapX, tapY, { pointerType: "touch", pointerId: 21 });
            h.click(tapStar);
            await h.tick(120);
            h.assert(app.state.displayedId === tapCard.photo.id, "触屏点星未选中卡片");
            h.assert(tapCard.photo.rating === tapBefore, `触屏点星写入了评分：${tapBefore} → ${tapCard.photo.rating}`);
            app.selectCard(displayed);
            await h.tick(80);

            // RATING-04：触屏点冲突三角只打开弹窗，不按普通星行选卡。
            const conflictTarget = app.state.cards.find((card) => hasRatingConflict(card));
            h.assert(conflictTarget, "找不到触屏冲突三角目标");
            const conflictNode = h.filmCardByKey(conflictTarget.key);
            const conflictStar = conflictNode.querySelector('.pv-card-star[data-rating="0"]');
            const conflictRect = conflictStar.getBoundingClientRect();
            const conflictX = conflictRect.left + conflictRect.width / 2;
            const conflictY = conflictRect.top + conflictRect.height / 2;
            h.pointer(conflictStar, "pointerdown", conflictX, conflictY, { pointerType: "touch", pointerId: 22 });
            h.pointer(conflictStar, "pointerup", conflictX, conflictY, { pointerType: "touch", pointerId: 22 });
            h.click(conflictStar);
            await h.tick(80);
            h.assert(document.querySelector(".pv-rating-sources") !== null, "触屏冲突三角未打开星级弹窗");
            h.assert(app.state.displayedId === displayed, "触屏冲突三角切换了主图");
            h.key("Escape");
            await h.tick(40);

            const rect = node.getBoundingClientRect();
            const x = rect.left + rect.width / 2;
            const y = rect.top + rect.height / 2;
            const touchId = 31;

            h.pointer(node, "pointerdown", x, y, { pointerType: "touch", pointerId: touchId });
            await h.wait(650);
            let popup = h.dom(".pv-rating-sources");
            h.assert(popup !== null, "胶片栏卡片长按未弹出星级弹窗");
            h.assert(h.menu() === null, "卡片长按仍弹出旧卡片菜单");

            // 非冲突组只列一个条目：组名 + 拍摄时间，不带来源标签/状态与分隔线。
            const singleEntries = popup.querySelectorAll(".pv-rating-source");
            h.assert(singleEntries.length === 1, `非冲突弹窗条目 ${singleEntries.length} ≠ 1`);
            h.assert(popup.querySelector(".pv-rating-source-badge") === null, "非冲突条目仍显示来源标签");
            h.assert(popup.querySelector(".pv-rating-source-status") === null, "非冲突条目仍显示来源状态");
            h.assert(popup.querySelector(".pv-rating-source-sep") === null, "非冲突条目仍显示多来源分隔线");
            const name = singleEntries[0].querySelector(".pv-rating-source-name");
            h.assert(name.getAttribute("aria-label") === target.displayName, `条目文件名 ${name.getAttribute("aria-label")}`);
            const date = singleEntries[0].querySelector(".pv-rating-source-date");
            const expectedDate = formatTakenShort(target.photo.taken, target.photo.tzOffset);
            h.assert(date !== null && date.textContent === expectedDate,
                `条目拍摄时间 ${date?.textContent} ≠ ${expectedDate}`);
            h.assert(singleEntries[0].querySelectorAll(".pv-rating-source-star").length === 6,
                "非冲突条目不保留六格星排");
            h.assert(singleEntries[0].querySelector('.pv-rating-source-star[data-rating="0"]') !== null,
                "非冲突条目缺少清零叉");

            // 同一次触摸：移到三星星槽、抬手提交并关闭，不先抬手再点击。
            const star3 = popup.querySelector('.pv-rating-source-star[data-rating="3"]');
            const starRect = star3.getBoundingClientRect();
            const starX = starRect.left + starRect.width / 2;
            const starY = starRect.top + starRect.height / 2;
            h.pointer(node, "pointermove", starX, starY, { pointerType: "touch", pointerId: touchId });
            await h.tick(40);
            h.assert(star3.classList.contains("is-external-hover"), "同一次触摸移动未高亮星槽");
            h.pointer(node, "pointerup", starX, starY, { pointerType: "touch", pointerId: touchId });
            await h.until(() => target.photo.rating === 3
                && document.querySelector(".pv-rating-sources") === null, 5000);
            h.assert(app.state.displayedId === displayed, "同一次触摸提交切换了主图");
            h.assert(ratingSources(target).every((source) => source.state === "rated" && source.value === 3),
                "同一次触摸提交未整组写入");
            h.click(node);
            await h.tick(80);
            h.assert(app.state.displayedId === displayed, "长按抬起触发了点选");

            // MENU-05@macOS：桌面右键卡片继续继承主图菜单，不打开卡片星级弹窗。
            h.contextmenu(node, x, y);
            await h.tick(40);
            h.assert(h.menu() !== null, "桌面右键卡片未继承主图菜单");
            h.assert(document.querySelector(".pv-rating-sources") === null, "桌面右键卡片打开了星级弹窗");
            h.key("Escape");
            await h.tick(40);

            // EDITION-02：标准版没有相似卡片，长按行为只在 AI 版验收。
            if (!app.capabilities.similarity) {
                h.assert(document.querySelector(".pv-filter-toggle") === null, "标准版仍创建相似聚类开关");
                return;
            }
            h.click(h.dom(".pv-filter-toggle"));
            await h.until(() => app.state.similarity.items.length > 0, 4000);
            await h.tick(80);
            const simCard = h.domAll(".pv-sim-item .pv-card")[0];
            const simRect = simCard.getBoundingClientRect();
            h.pointer(simCard, "pointerdown", simRect.left + simRect.width / 2, simRect.top + simRect.height / 2, { pointerType: "touch" });
            await h.wait(650);
            popup = h.dom(".pv-rating-sources");
            h.assert(popup !== null, "相似卡片长按未弹出星级弹窗");
            h.assert(popup.querySelector(".pv-rating-source-name").textContent.length > 0, "相似卡片弹窗缺少文件名");
            h.assert(popup.querySelector('.pv-rating-source-star[data-rating="0"]') !== null, "相似卡片弹窗缺少清零叉");
            h.pointer(simCard, "pointerup", simRect.left + simRect.width / 2, simRect.top + simRect.height / 2, { pointerType: "touch" });
            h.key("Escape");
            await h.tick(40);
            h.assert(document.querySelector(".pv-rating-sources") === null, "Esc 未关闭星级弹窗");
        },
    },
    {
        id: "INPUT-01",
        title: "← → 翻页、F/Ctrl+0 适应、E 雾天增强、1–5/` 评分",
        async run(shell, h) {
            const { app } = shell;
            const start = app.state.displayedId;
            h.key("ArrowRight");
            await h.tick(80);
            h.assert(app.state.displayedId !== start, "→ 未翻页");
            const moved = app.state.displayedId;
            h.key("ArrowLeft");
            await h.tick(80);
            h.assert(app.state.displayedId === start, "← 未翻回");

            h.key("KeyF");
            await h.tick(60);
            h.assert(app.state.viewport.isFit === false, "F 未切换到放大");
            h.key("KeyF");
            await h.tick(60);
            h.assert(app.state.viewport.isFit === true, "F 未切回适应");
            h.key("KeyF");
            await h.tick(40);
            h.key("Digit0", { ctrl: true });
            await h.tick(60);
            h.assert(app.state.viewport.isFit === true, "Ctrl+0 未回到适应");
            // SETTINGS-08：Apple 键盘映射下 ⌘ 视同 Ctrl，同一手势仍命中「缩放适应」。
            app.updateSettings({ appleKeyboard: true });
            h.key("KeyF");
            await h.tick(40);
            h.key("Digit0", { meta: true });
            await h.tick(60);
            h.assert(app.state.viewport.isFit === true, "⌘+0 未回到适应");
            app.updateSettings({ appleKeyboard: false });
            await h.tick(40);

            h.key("KeyE");
            await h.tick(60);
            h.assert(app.state.session.enhance === true, "E 未开启雾天增强");
            h.key("KeyE");
            await h.tick(60);
            h.assert(app.state.session.enhance === false, "E 未关闭雾天增强");

            h.key("Digit3");
            await h.until(() => app.state.photo.rating === 3, 4000);
            h.key("Backquote");
            await h.until(() => app.state.photo.rating === 0, 4000);
            h.assert(app.state.displayedId !== moved, "评分切换了当前照片");
        },
    },
    {
        id: "INPUT-02",
        title: "菜单打开期间照片快捷键被抑制",
        async run(shell, h) {
            const { app } = shell;
            await h.openFilter("sort");
            const displayed = app.state.displayedId;
            h.key("ArrowRight");
            h.key("KeyE");
            await h.tick(80);
            h.assert(app.state.displayedId === displayed, "菜单打开期间 → 仍翻页");
            h.assert(app.state.session.enhance === false, "菜单打开期间 E 仍生效");
        },
    },
    {
        id: "INPUT-05",
        title: "按住重复只对可重复命令生效",
        async run(shell, h) {
            const { app } = shell;
            const cards = app.state.cards;
            app.selectCard(cards[1].photo.id);
            await h.tick(60);
            const first = app.state.displayedId;
            h.keyDown("ArrowRight");
            h.keyDown("ArrowRight", { repeat: true });
            await h.tick(100);
            h.keyUp("ArrowRight");
            h.assert(app.state.displayedId !== first, "→ 按住重复未生效");

            const rate = app.rate.bind(app);
            let calls = 0;
            app.rate = (...args) => {
                calls += 1;
                return rate(...args);
            };
            try {
                h.keyDown("Digit1");
                h.keyDown("Digit1", { repeat: true });
                h.keyDown("Digit1", { repeat: true });
                await h.tick(60);
                h.keyUp("Digit1");
            } finally {
                delete app.rate;
            }
            h.assert(calls === 1, `评分按住重复执行了 ${calls} 次（应为 1 次）`);
        },
    },
    {
        id: "INPUT-04",
        title: "离散滚轮一格一次翻页，精确滚动不翻页，中键交换",
        async run(shell, h) {
            const { app } = shell;
            const canvas = h.photoCanvas();
            const before = app.state.displayedId;
            h.wheel(canvas, { deltaY: 3, deltaMode: 1 });
            await h.tick(100);
            h.assert(app.state.displayedId !== before, "离散滚轮未翻页");

            const afterWheel = app.state.displayedId;
            h.wheel(canvas, { deltaY: 40, deltaMode: 0 });
            await h.tick(80);
            h.assert(app.state.displayedId === afterWheel, "精确滚动被当成翻页");

            h.key("ArrowRight");
            await h.tick(100);
            const current = app.state.displayedId;
            const previous = afterWheel;
            h.pointer(canvas, "pointerdown", 10, 10, { button: 1 });
            await h.tick(100);
            h.assert(app.state.displayedId !== current, "中键未切换上一张");
            h.assert(app.state.displayedId === previous, "中键未回到上一张（History）");
        },
    },
    {
        id: "INPUT-10",
        title: "空文件夹不是首屏，主图与其他分区点击都不打开选择器",
        async run(shell, h) {
            const { app } = shell;
            app.openFolder("empty");
            await h.tick(120);
            h.assert(app.state.photo === null, "空文件夹仍有当前照片");
            const picker = h.dom(".pv-picker");
            const closed = () => picker.hidden === true;

            for (const [name, selector] of [["文件栏", ".pv-pane-file"], ["控制栏", ".pv-pane-control"], ["分析栏", ".pv-pane-analysis"]]) {
                const pane = h.dom(selector);
                if (pane.hidden) continue;
                // 直接点在分区根节点上，等同空白处点击。
                h.click(pane);
                await h.tick(40);
                h.assert(closed(), `${name}空白处点击打开了选择器`);
            }

            h.click(h.photoCanvas());
            await h.tick(40);
            h.assert(closed(), "空文件夹主图区点击错误打开了选择器");
        },
    },
    {
        id: "IMAGE-02",
        title: "双击 100% ⇄ 适应，切图保持倍率，打开文件夹回适应",
        async run(shell, h) {
            const { app } = shell;
            const canvas = h.photoCanvas();
            h.dblclick(canvas);
            await h.tick(80);
            h.assert(app.state.viewport.percentText === "100%", `双击后百分比 ${app.state.viewport.percentText}`);
            h.assert(app.state.viewport.isFit === false, "双击后仍为适应");
            h.assert(h.dom(".pv-photo-nav").hidden === false, "放大态未显示导航图");

            h.dblclick(canvas);
            await h.tick(80);
            h.assert(app.state.viewport.isFit === true, "再次双击未回到适应");
            h.assert(h.dom(".pv-photo-nav").hidden === true, "适应态仍显示导航图");

            h.dblclick(canvas);
            await h.tick(80);
            h.key("ArrowRight");
            await h.tick(120);
            h.assert(app.state.viewport.percentText === "100%", `切图后倍率变为 ${app.state.viewport.percentText}`);

            app.openFolder("night");
            await h.tick(120);
            h.assert(app.state.viewport.isFit === true, "打开文件夹后未回到适应");
        },
    },
    {
        id: "IMAGE-05",
        title: "放大态拖动平移并受边界钳制",
        async run(shell, h) {
            const { app } = shell;
            const canvas = h.photoCanvas();
            h.dblclick(canvas);
            await h.tick(80);
            const before = JSON.stringify(app.state.viewport.offset);
            const rect = canvas.getBoundingClientRect();
            const x = rect.left + rect.width / 2;
            const y = rect.top + rect.height / 2;
            h.pointer(canvas, "pointerdown", x, y);
            h.pointer(canvas, "pointermove", x + 80, y + 60);
            h.pointer(canvas, "pointerup", x + 80, y + 60);
            await h.tick(80);
            h.assert(JSON.stringify(app.state.viewport.offset) !== before, "放大态拖动未平移");
            h.assert(app.state.viewport.percentText === "100%", "拖动改变了倍率");
        },
    },
    {
        id: "IMAGE-06",
        title: "导航图白框可拖动：只改视口中心、不改倍率；按在别处先把框心移过去；第二指让位捏合",
        async run(shell, h) {
            const { app } = shell;
            const canvas = h.photoCanvas();
            h.dblclick(canvas);
            await h.tick(80);
            const nav = h.dom(".pv-photo-nav");
            h.assert(nav.hidden === false, "放大态未显示导航图");
            h.assert(getComputedStyle(nav).pointerEvents !== "none", "导航图不吃指针，无法拖动");
            const thumbNode = h.dom(".pv-photo-nav-thumb");
            const labelNode = h.dom(".pv-photo-nav-label");
            const navBox = nav.getBoundingClientRect();
            const thumbBox = thumbNode.getBoundingClientRect();
            // IMAGE-06：宿主无内边距，尺寸等于缩略图，外层只承接圆角与投影。
            h.assert(Math.abs(navBox.width - thumbBox.width) <= 0.5 && Math.abs(navBox.height - thumbBox.height) <= 0.5,
                `导航图宿主 ${navBox.width}×${navBox.height} ≠ 缩略图 ${thumbBox.width}×${thumbBox.height}`);
            h.assert(getComputedStyle(nav).backgroundColor === "rgba(0, 0, 0, 0)", "导航图宿主自绘底色");
            h.assert(getComputedStyle(nav).paddingTop === "0px", "导航图宿主仍有内边距");
            h.assert(getComputedStyle(h.dom(".pv-photo-nav-surface")).overflow === "hidden", "缩略图裁切容器未裁切");
            const labelBox = labelNode.getBoundingClientRect();
            h.assert(Math.abs((thumbBox.bottom - labelBox.bottom) - shell.t("nav.percent.bottomInset")) <= 0.6,
                `百分比距底 ${thumbBox.bottom - labelBox.bottom}`);
            h.assert(Math.abs(parseFloat(getComputedStyle(labelNode).fontSize) - shell.t("nav.percent.fontSize")) <= 0.01,
                "百分比字号未取导航图令牌");
            const percent = app.state.viewport.percentText;
            const before = { ...app.state.viewport.navigator.frame };

            const frame = h.dom(".pv-photo-nav-frame").getBoundingClientRect();
            const frameNode = h.dom(".pv-photo-nav-frame");
            const frameStyle = getComputedStyle(frameNode);
            h.assert(parseFloat(frameNode.style.borderWidth) === shell.t("nav.frame.thickness"),
                `可见框线宽 ${frameNode.style.borderWidth}`);
            const radii = app.state.viewport.navigator.radii;
            for (const [property, key] of [
                ["borderTopLeftRadius", "topLeft"],
                ["borderTopRightRadius", "topRight"],
                ["borderBottomRightRadius", "bottomRight"],
                ["borderBottomLeftRadius", "bottomLeft"],
            ]) {
                h.assert(Math.abs(parseFloat(frameStyle[property]) - radii[key]) <= 0.1,
                    `可见框 ${key} 圆角 ${frameStyle[property]} ≠ ${radii[key]}`);
            }
            const startX = frame.left + frame.width / 2;
            const startY = frame.top + frame.height / 2;
            h.pointer(nav, "pointerdown", startX, startY);
            h.pointer(nav, "pointermove", startX + 30, startY + 20);
            h.pointer(nav, "pointerup", startX + 30, startY + 20);
            await h.tick(80);
            const after = app.state.viewport.navigator.frame;
            h.assert(after.x !== before.x || after.y !== before.y, "拖动白框未改变视口中心");
            const dx = (after.x + after.w / 2) - (before.x + before.w / 2);
            const dy = (after.y + after.h / 2) - (before.y + before.h / 2);
            h.assert(dx > 0 && dy > 0, `白框未跟随指针方向：dx ${dx}, dy ${dy}`);
            h.assert(app.state.viewport.percentText === percent, `拖动改变了倍率：${percent} → ${app.state.viewport.percentText}`);
            h.assert(app.state.viewport.isFit === false, "拖动回到了适应态");

            // 按在缩略图其他位置：先把框心移到该点，再继续拖。
            const thumb = h.dom(".pv-photo-nav-thumb").getBoundingClientRect();
            const blankX = thumb.left + thumb.width * 0.15;
            const blankY = thumb.top + thumb.height * 0.15;
            h.pointer(nav, "pointerdown", blankX, blankY);
            h.pointer(nav, "pointerup", blankX, blankY);
            await h.tick(80);
            const jumped = app.state.viewport.navigator.frame;
            const centerU = (jumped.x + jumped.w / 2) / thumb.width;
            const centerV = (jumped.y + jumped.h / 2) / thumb.height;
            // 靠近缩略图边缘时中心受钳制，框留在缩略图内。
            const expectU = Math.max(0.15, jumped.w / (2 * thumb.width));
            const expectV = Math.max(0.15, jumped.h / (2 * thumb.height));
            h.assert(Math.abs(centerU - expectU) <= 0.02 && Math.abs(centerV - expectV) <= 0.02,
                `按在别处未把框心移过去：${centerU.toFixed(2)}, ${centerV.toFixed(2)} ≠ ${expectU.toFixed(2)}, ${expectV.toFixed(2)}`);
            h.assert(app.state.viewport.percentText === percent, "点按导航图改变了倍率");

            // 导航图拖动中第二指按下：取消拖动，两指交给主图捏合。
            const navRect = nav.getBoundingClientRect();
            const navX = navRect.left + navRect.width / 2;
            const navY = navRect.top + navRect.height / 2;
            const canvasRect = canvas.getBoundingClientRect();
            const canvasX = canvasRect.left + canvasRect.width / 2;
            const canvasY = canvasRect.top + canvasRect.height / 2;
            // 第二指沿两指连线向外移动，保证间距增大。
            const spanX = canvasX - navX;
            const spanY = canvasY - navY;
            const span = Math.hypot(spanX, spanY) || 1;
            const outX = canvasX + spanX / span * 80;
            const outY = canvasY + spanY / span * 80;
            h.pointer(nav, "pointerdown", navX, navY, { pointerType: "touch", pointerId: 21 });
            await h.tick(20);
            h.assert(nav.classList.contains("is-dragging"), "单指按在导航图未开始拖动");
            const frameBeforeSecond = { ...app.state.viewport.navigator.frame };
            const scaleBefore = app.state.viewport.scale;

            h.pointer(canvas, "pointerdown", canvasX, canvasY, { pointerType: "touch", pointerId: 22 });
            await h.tick(20);
            h.assert(!nav.classList.contains("is-dragging"), "第二指按下未取消导航图拖动");
            const frameAfterSecond = app.state.viewport.navigator.frame;
            h.assert(frameAfterSecond.x === frameBeforeSecond.x && frameAfterSecond.y === frameBeforeSecond.y,
                "第二指按下时导航图仍移动了视口");

            h.pointer(canvas, "pointermove", outX, outY, { pointerType: "touch", pointerId: 22 });
            await h.tick(20);
            h.assert(app.state.viewport.scale > scaleBefore,
                `两指未缩放主图：${scaleBefore} → ${app.state.viewport.scale}`);
            h.pointer(canvas, "pointerup", outX, outY, { pointerType: "touch", pointerId: 22 });
            h.pointer(nav, "pointerup", navX, navY, { pointerType: "touch", pointerId: 21 });
            await h.tick(20);
            // 恢复指针类型：后续检查模拟的是鼠标双击。
            h.pointer(canvas, "pointerdown", canvasX, canvasY);
            h.pointer(canvas, "pointerup", canvasX, canvasY);
            await h.tick(20);

            // IMAGE-06：手机形态取紧凑令牌，宿主仍等于缩略图并保持最小视觉边长。
            app.setLayoutModeOverride("phone");
            shell.setWindowSize(844, 390);
            await h.tick(160);
            const compactNav = h.dom(".pv-photo-nav");
            h.assert(compactNav.hidden === false, "手机紧凑形态未显示导航图");
            const compact = app.state.viewport.navigator;
            h.assert(compact.compact === true, "手机形态未切紧凑导航图");
            h.assert(Math.abs(Math.max(compact.thumbWidth, compact.thumbHeight) - shell.t("nav.compact.longEdge")) <= 0.5,
                `紧凑长边 ${Math.max(compact.thumbWidth, compact.thumbHeight)}`);
            const compactBox = compactNav.getBoundingClientRect();
            h.assert(Math.abs(compactBox.width - compact.thumbWidth) <= 1 && Math.abs(compactBox.height - compact.thumbHeight) <= 1,
                `紧凑宿主 ${compactBox.width}×${compactBox.height} ≠ 缩略图 ${compact.thumbWidth}×${compact.thumbHeight}`);
            h.assert(compact.frame.w >= shell.t("nav.compact.frame.minExtent") - 0.01
                && compact.frame.h >= shell.t("nav.compact.frame.minExtent") - 0.01,
            `紧凑最小视觉框 ${compact.frame.w}×${compact.frame.h}`);
        },
    },
    {
        id: "IMAGE-07",
        title: "计算中药丸字号、主文字色与白色半透明表面取令牌",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const slow = typeof shell.decoder?.setLatencyMultiplier === "function";
            const busy = h.dom(".pv-photo-busy");
            if (slow) shell.decoder.setLatencyMultiplier(8);
            try {
                if (app.state.session.enhance) {
                    h.key("KeyE");
                    await h.tick(40);
                }
                h.key("KeyE");
                await h.until(() => app.state.session.busy === true, 4000);
                h.assert(busy.hidden === false, "计算中药丸未显示");
                const style = getComputedStyle(busy);
                h.assert(style.fontSize === `${t("image.busy.fontSize")}px`, `药丸字号 ${style.fontSize}`);
                h.assert(colorMatches(style.color, t("color.text.primary")), `药丸文字色 ${style.color}`);
                h.assert(colorMatchesAlpha(style.backgroundColor, t("color.image.busy.background"),
                    t("image.busy.surface.opacity")), `药丸表面色 ${style.backgroundColor}`);
            } finally {
                if (app.state.session.enhance) h.key("KeyE");
                await h.until(() => app.state.session.busy === false, 4000);
                if (slow) shell.decoder.setLatencyMultiplier(1);
            }
        },
    },
    {
        id: "IMAGE-10b",
        title: "画布铺满窗口、适应区数据与窄主图导航用真实 DOM 核对",
        async run(shell, h) {
            const { app } = shell;
            app.setLayoutModeOverride("col");
            if (!app.state.panes.analysis) app.toggleAnalysis();
            shell.setWindowSize(560, 480);
            app.openFolder("empty");
            await h.tick(140);
            const windowRect = h.dom(".pv-window").getBoundingClientRect();
            const canvas = h.photoCanvas();
            const canvasRect = canvas.getBoundingClientRect();
            h.assert(Math.abs(canvasRect.width - windowRect.width) <= 1 && Math.abs(canvasRect.height - windowRect.height) <= 1,
                `主图画布 ${canvasRect.width}×${canvasRect.height} 未铺满窗口 ${windowRect.width}×${windowRect.height}`);
            const fit = app.state.layout.panes.fitRect;
            const host = h.dom(".pv-photo");
            h.assert(host.dataset.fitRect === `${fit.x},${fit.y},${fit.w},${fit.h}`,
                `主图实际 render fitRect ${host.dataset.fitRect} ≠ ${fit.x},${fit.y},${fit.w},${fit.h}`);
            app.openFolder("harbor");
            await h.tick(160);
            const fitAfter = app.state.layout.panes.fitRect;
            h.dblclick(canvas);
            await h.tick(100);
            const nav = h.dom(".pv-photo-nav");
            h.assert(!nav.hidden, "放大态未显示导航图");
            const navRect = nav.getBoundingClientRect();
            h.assert(Math.abs((windowRect.left + fitAfter.x + fitAfter.w) - navRect.right - shell.t("nav.margin")) <= 1,
                `导航图未贴适应区右缘 ${fitAfter.w}：${windowRect.left + fitAfter.x + fitAfter.w - navRect.right}`);
            h.assert(Math.abs((windowRect.top + fitAfter.y + fitAfter.h) - navRect.bottom - shell.t("nav.margin")) <= 1,
                `导航图未贴适应区下缘：${windowRect.top + fitAfter.y + fitAfter.h - navRect.bottom}`);
            app.fit();
        },
    },
    {
        id: "TOOLBAR-03",
        title: "评分点亮、列布局 5→0，点星不切图",
        async run(shell, h) {
            const { app } = shell;
            const displayed = app.state.displayedId;
            h.click(h.ratingButton(4));
            await h.until(() => app.state.photo.rating === 4, 4000);
            await h.tick(60);
            const buttons = h.domAll(".pv-control-rating-button");
            for (const button of buttons) {
                const value = Number(button.dataset.rating);
                if (value === 0) continue;
                h.assert(button.classList.contains("is-on") === (value <= 4), `评分按钮 ${value} 点亮状态不符`);
            }
            const rated = h.ratingButton(4);
            assertIconAnchor(h, rated.querySelector(".pv-rating-solid"), rated, "评分实心星");
            h.assert(getComputedStyle(rated.querySelector(".pv-rating-solid")).fontSize
                === `${shell.t("rating.control.glyph.fontSize")}px`,
            `控制栏星形字号 ${getComputedStyle(rated.querySelector(".pv-rating-solid")).fontSize}`);
            const clear = h.ratingButton(0).querySelector(".pv-rating-clear");
            h.assert(getComputedStyle(clear).fontSize === `${shell.t("rating.control.clearGlyph.fontSize")}px`,
                `控制栏清零叉字号 ${getComputedStyle(clear).fontSize}`);
            for (const button of buttons) {
                const value = Number(button.dataset.rating);
                const pressed = value === 0 ? false : value <= 4;
                h.assert(button.getAttribute("aria-pressed") === String(pressed),
                    `评分按钮 ${value} 的 aria-pressed ${button.getAttribute("aria-pressed")} ≠ ${pressed}`);
            }
            h.click(h.ratingButton(0));
            await h.until(() => app.state.photo.rating === 0, 4000);
            await h.tick(60);
            h.assert(h.ratingButton(0).getAttribute("aria-pressed") === "true", "清零后 0 号未标记按下");
            for (let value = 1; value < 6; value += 1) {
                h.assert(h.ratingButton(value).getAttribute("aria-pressed") === "false",
                    `清零后 ${value} 号仍标记按下`);
            }
            h.click(h.ratingButton(4));
            await h.until(() => app.state.photo.rating === 4, 4000);
            await h.tick(60);
            h.assert(app.state.displayedId === displayed, "点控制栏评分切换了当前照片");

            const ordered = button => button.getBoundingClientRect();
            const sorted = buttons.slice().sort((a, b) => ordered(a).top - ordered(b).top).map((button) => button.dataset.rating);
            h.deepEqual(sorted, ["5", "4", "3", "2", "1", "0"], "列布局评分组顺序不是 5→0");
        },
    },
    {
        id: "TOOLBAR-04",
        title: "命令按钮提示为「名称（主 / 次）」、下一张切图并定位、无照片禁用",
        async run(shell, h) {
            const { app } = shell;
            const next = h.dom('.pv-control-command-button[data-command="Next"]');
            // TOOLBAR-04：格式 `名称（主 / 次）`，不含「未设置」占位、不用点号分隔；提示走 data-tooltip。
            h.assert(next.dataset.tooltip === "下一张（→ / 滚轮下）", `按钮提示格式不符：${next.dataset.tooltip}`);
            const fit = h.dom('.pv-control-command-button[data-command="Fit"]');
            h.assert(fit.dataset.tooltip === "缩放适应（Ctrl+0 / F）", `按钮提示格式不符：${fit.dataset.tooltip}`);
            for (const button of [next, fit, h.dom('.pv-control-command-button[data-command="Previous"]')]) {
                assertIconAnchor(h, button.querySelector(".pv-command-icon"), button, button.dataset.command);
            }
            h.assert(!next.dataset.tooltip.includes("未设置"), "提示出现未设置占位");
            h.assert(!next.dataset.tooltip.includes("·"), `提示仍用点号分隔命令名与绑定：${next.dataset.tooltip}`);
            h.assert(next.getAttribute("title") === null, "命令按钮仍用浏览器原生 title");
            const before = app.state.displayedId;
            h.click(next);
            await h.tick(100);
            h.assert(app.state.displayedId !== before, "点「下一张」未切图");
            const index = h.cardIndex(app.state.displayedId);
            h.assert(Math.abs(h.filmOffset() - h.expectedCenter(index)) <= 1, "点「下一张」未定位");

            app.openFolder("empty");
            await h.tick(120);
            const commands = h.domAll(".pv-control-command-button").filter((node) => !node.hidden);
            h.assert(commands.length > 0, "空态控制栏没有命令按钮");
            h.assert(commands.every((node) => node.disabled), "空态仍有点得动的命令按钮");
            h.assert(h.domAll(".pv-control-rating-button").every((node) => node.disabled), "空态评分组未禁用");
            h.assert(h.domAll(".pv-control-exif-block").every((node) => node.textContent.includes("--")), "空态 EXIF 未显示 --");
        },
    },
    {
        id: "TOOLBAR-04a",
        title: "自绘悬停提示：延迟后出现于指针右下，按下即隐藏，不挡指针",
        async run(shell, h) {
            const t = (name) => shell.t(name);
            // 清掉上一条检查可能留下的提示与「连续划过」窗口，从独立悬停开始计时。
            document.body.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
            await h.wait(t("motion.tooltip.delay") + 50);
            const button = h.dom('.pv-control-command-button[data-command="Next"]');
            const rect = button.getBoundingClientRect();
            const x = rect.left + rect.width / 2;
            const y = rect.top + rect.height / 2;
            h.pointer(button, "pointermove", x, y);
            h.pointer(button, "pointerover", x, y);
            await h.wait(t("motion.tooltip.delay") - 120);
            const tooltip = h.dom(".pv-tooltip");
            h.assert(tooltip.hidden === true, "悬停未满延迟就显示了提示");

            await h.until(() => tooltip.hidden === false, 1200);
            h.assert(tooltip.textContent === button.dataset.tooltip, `提示内容 ${tooltip.textContent}`);
            const hostRect = h.dom(".pv-window").getBoundingClientRect();
            const tooltipRect = tooltip.getBoundingClientRect();
            const expectedLeft = Math.min(x + t("tooltip.offset.x"), hostRect.right - tooltipRect.width);
            const expectedTop = Math.min(y + t("tooltip.offset.y"), hostRect.bottom - tooltipRect.height);
            h.assert(tooltipRect.left >= expectedLeft - 1.5,
                `提示未出现在指针右下：left ${tooltipRect.left}, x ${x}, 宽 ${tooltipRect.width}, 左右界 ${hostRect.right}`);
            h.assert(tooltipRect.top >= expectedTop - 1.5,
                `提示未出现在指针右下：top ${tooltipRect.top}, y ${y}, 高 ${tooltipRect.height}, 下界 ${hostRect.bottom}`);
            const style = getComputedStyle(tooltip);
            h.assert(colorMatches(style.backgroundColor, t("color.popup.background"), t("popup.glass.web.surface.opacity")),
                `提示底色 ${style.backgroundColor}`);
            h.assert(style.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`, `提示模糊 ${style.backdropFilter}`);
            h.assert(style.borderTopWidth === "0px", `提示描边占用边框 ${style.borderTopWidth}`);
            assertGlassRing(h, tooltip, "悬停提示");
            // TOOLBAR-04：紧凑提示条圆角取 tooltip.cornerRadius，内边距取 tooltip.padding.*。
            h.assert(style.borderTopLeftRadius === `${t("tooltip.cornerRadius")}px`,
                `提示圆角 ${style.borderTopLeftRadius}`);
            h.assert(style.paddingTop === `${t("tooltip.paddingTop")}px`
                && style.paddingRight === `${t("tooltip.paddingRight")}px`
                && style.paddingBottom === `${t("tooltip.paddingBottom")}px`
                && style.paddingLeft === `${t("tooltip.paddingLeft")}px`,
            `提示内边距 ${style.paddingTop}/${style.paddingRight}/${style.paddingBottom}/${style.paddingLeft}`);
            h.assert(colorMatches(style.color, t("color.text.primary")), `提示文字色 ${style.color}`);
            h.assert(style.fontSize === `${t("tooltip.fontSize")}px`, `提示字号 ${style.fontSize}`);
            h.assert(style.maxWidth === `${t("tooltip.maxWidth")}px`, `提示最大宽 ${style.maxWidth}`);
            h.assert(style.pointerEvents === "none", `提示阻挡指针：${style.pointerEvents}`);
            assertPopupShadow(h, tooltip, "悬停提示", t);

            // 按下即隐藏；窗口内不再残留原生 title。
            h.pointer(button, "pointerdown", x, y);
            await h.tick(20);
            h.assert(tooltip.hidden === true, "按下后提示未隐藏");
            h.pointer(button, "pointerup", x, y);
            h.assert(document.querySelectorAll(".pv-window [title]").length === 0, "窗口内仍有原生 title 属性");

            // TOOLBAR-04：布局变化时提示自动收起。
            h.pointer(button, "pointermove", x, y);
            h.pointer(button, "pointerover", x, y);
            await h.until(() => tooltip.hidden === false, 1600);
            window.dispatchEvent(new Event("resize"));
            await h.tick(20);
            h.assert(tooltip.hidden === true, "窗口 resize 后提示未自动隐藏");
        },
    },
    {
        id: "TOOLBAR-04b",
        title: "评分快捷命令为圆形数字单图标（SetRating3），0 为叉",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const original = app.settings.hotkeys.map((row) => ({ ...row }));
            try {
                app.updateSettings({
                    hotkeys: original.map((row) => (row.command === "SetRating3" || row.command === "SetRating0"
                        ? { ...row, display: true }
                        : { ...row })),
                });
                await h.tick(120);
                const button = h.dom('.pv-control-command-button[data-command="SetRating3"]');
                const glyph = button.querySelector(".pv-command-icon");
                h.assert(glyph !== null, "评分快捷命令缺少圆形数字字形");
                h.assert(glyph.dataset.icon === "filter.rating3", `评分快捷命令图标 ${glyph.dataset.icon}`);
                h.assert(button.querySelector(".pv-command-rating-digit") === null, "评分快捷命令不应再叠加数字层");
                h.assert(getComputedStyle(glyph).fontSize === `${t("toolbar.command.glyph.fontSize")}px`,
                    `字形字号 ${getComputedStyle(glyph).fontSize}`);
                h.assert(getComputedStyle(glyph).fontFamily === "fluent-pv-regular",
                    `字形字体 ${getComputedStyle(glyph).fontFamily}`);
                h.assert(fluentFontLoaded("fluent-pv-regular"), "评分命令 Fluent Regular 字体未实际加载");
                h.assert(button.querySelector("svg") === null, "评分快捷命令仍用内联 SVG");
                const clearButton = h.dom('.pv-control-command-button[data-command="SetRating0"]');
                const clearGlyph = clearButton.querySelector(".pv-command-icon");
                h.assert(clearGlyph !== null && clearGlyph.dataset.icon === "rating.clear",
                    `0 星评分命令图标 ${clearGlyph ? clearGlyph.dataset.icon : "缺失"}`);
            } finally {
                app.updateSettings({ hotkeys: original });
                await h.tick(80);
            }
        },
    },
    {
        id: "TOOLBAR-10",
        title: "命令按钮常驻玻璃描边、全圆状态层与悬停同亮侧；评分槽内切正圆且禁用只降内容",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const command = h.dom('.pv-control-command-button[data-command="Next"]');
            const commandStyle = getComputedStyle(command);
            h.assert(colorMatches(commandStyle.backgroundColor, t("color.toolbar.button.tint"), t("shell.glass.button.tint.opacity")),
                `命令常态底色 ${commandStyle.backgroundColor}`);
            h.assert(commandStyle.borderTopWidth === "0px", `命令描边占用边框 ${commandStyle.borderTopWidth}`);
            h.assert(commandStyle.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `命令模糊 ${commandStyle.backdropFilter}`);
            const commandRing = assertGlassRing(h, command, "命令按钮");
            h.assert(commandRing.padding === t("shell.glass.border.width"), `命令描边宽 ${commandRing.padding}`);
            const commandState = getComputedStyle(command, "::after");
            h.assert(commandState.borderTopLeftRadius === "50%", `命令状态层不是全圆：${commandState.borderTopLeftRadius}`);
            h.assert(parseFloat(commandState.top) === 0 && parseFloat(commandState.left) === 0,
                `命令状态层未铺满内容区：${commandState.top}/${commandState.left}`);

            const hover = computedState(command, ".pv-control-command-button:hover:not(:disabled)::after", { pseudo: "::after" });
            const pressed = computedState(command, ".pv-control-command-button:active:not(:disabled)::after", { pseudo: "::after", state: ":active" });
            h.assert(hover !== null && pressed !== null, "缺少命令按钮悬停/按下状态");
            h.assert(colorMatches(hover.backgroundColor, t("color.menu.item.hover")),
                `悬停状态层 ${hover.backgroundColor}`);
            h.assert(colorMatches(pressed.backgroundColor, t("color.menu.item.pressed")),
                `按下状态层 ${pressed.backgroundColor}`);
            // TOOLBAR-10：悬停只叠状态色层，玻璃亮描边保持共享白，不换命令悬停边框。
            const hoverRing = computedState(command, ".pv-control-command-button:hover:not(:disabled)", { pseudo: "::before" });
            h.assert(hoverRing !== null
                && hoverRing.backgroundImage.includes(cssNumbers(t("color.glass.border.highlight"))),
            `悬停玻璃描边 ${hoverRing?.backgroundImage}`);
            h.assert(hoverRing !== null
                && !hoverRing.backgroundImage.includes(cssNumbers(t("color.toolbar.command.hover.border"))),
            `悬停玻璃描边仍被命令悬停边框替换：${hoverRing?.backgroundImage}`);
            h.assert(colorMatches(getComputedStyle(command).backgroundColor, t("color.toolbar.button.tint"),
                t("shell.glass.button.tint.opacity")), "命令常态底板不是共享白色色层");

            // TOOLBAR-10：所有玻璃容器的 ::before 描边压在状态层与内容边缘之上。
            const glassNodes = h.domAll(".pv-glass");
            h.assert(glassNodes.length > 0, "页面缺少共享玻璃控件");
            for (const node of glassNodes) {
                h.assert(ringStyle(node).zIndex === "2",
                    `${node.className} 玻璃描边 z-index ${ringStyle(node).zIndex} ≠ 2`);
                h.assert(getComputedStyle(node).isolation === "isolate",
                    `${node.className} 玻璃容器未建立独立层叠上下文`);
            }

            const rating = h.dom(".pv-control-rating");
            const ratingRect = rating.getBoundingClientRect();
            h.assert(!rating.classList.contains("is-compact"), "宽形态评分出现紧凑态");
            const ratingLength = 6 * t("rating.control.slot") + 2 * t("rating.control.endInset");
            h.assert(Math.round(ratingRect.height) === ratingLength
                && Math.round(ratingRect.width) === t("shell.glass.button.size"),
            `宽形态评分胶囊 ${ratingRect.width}×${ratingRect.height}`);
            const star = h.dom('.pv-control-rating-button[data-rating="3"]');
            const starRect = star.getBoundingClientRect();
            const slot = Math.min(starRect.width, starRect.height);
            h.assert(getComputedStyle(star).backgroundColor === "rgba(0, 0, 0, 0)", "评分槽常态有底色");
            h.assert(star.style.getPropertyValue("--pv-rating-slot") === `${slot}px`,
                `评分槽内切圆直径 ${star.style.getPropertyValue("--pv-rating-slot")} ≠ 槽位短边 ${slot}`);
            const circle = getComputedStyle(star, "::before");
            h.assert(circle.width === `${slot}px` && circle.height === `${slot}px`, `内切圆尺寸 ${circle.width}×${circle.height}`);
            h.assert(circle.borderTopLeftRadius === "50%", `内切圆不是正圆：${circle.borderTopLeftRadius}`);
            const ratingHover = computedState(star, ".pv-control-rating-button:hover", { pseudo: "::before" });
            const ratingPressed = computedState(star, ".pv-control-rating-button:active", { pseudo: "::before", state: ":active" });
            h.assert(ratingHover !== null && ratingPressed !== null, "缺少评分槽悬停/按下状态");
            h.assert(colorMatches(getComputedStyle(rating).backgroundColor, commandStyle.backgroundColor),
                `星级胶囊材质 ${getComputedStyle(rating).backgroundColor} ≠ 命令按钮 ${commandStyle.backgroundColor}`);
            h.assert(colorMatches(ratingHover.backgroundColor, t("color.menu.item.hover")),
                `评分悬停 ${ratingHover.backgroundColor}`);
            h.assert(colorMatches(ratingPressed.backgroundColor, t("color.menu.item.pressed")),
                `评分按下 ${ratingPressed.backgroundColor}`);
            h.assert(ratingHover.width === `${slot}px` && ratingHover.height === `${slot}px`,
                `悬停正圆越出槽位：${ratingHover.width}×${ratingHover.height}`);

            const exif = app.state.layout.exif;
            h.assert(exif.variant === "bare", `竖排 EXIF 变体 ${exif.variant}`);
            h.assert(exif.frame.w === t("shell.glass.button.size"), `竖排 EXIF 容器宽 ${exif.frame.w}`);
            const exifBlock = h.dom(".pv-control-exif-block");
            h.assert(exifBlock.classList.contains("is-bare"), "竖排 EXIF 未使用无衬底变体");
            h.assert(getComputedStyle(exifBlock).backgroundColor === "rgba(0, 0, 0, 0)", "竖排 EXIF 仍有衬底色");
            h.assert(getComputedStyle(exifBlock).backdropFilter === "none", "无衬底 EXIF 仍在模糊");
            h.assert(getComputedStyle(exifBlock, "::before").content === "none", "无衬底 EXIF 仍画玻璃描边");
            h.assert(getComputedStyle(exifBlock).boxShadow === "none", "无衬底 EXIF 出现阴影");

            app.openFolder("empty");
            await h.tick(120);
            const disabled = h.dom('.pv-control-command-button[data-command="Next"]');
            const disabledColor = parseColor(getComputedStyle(disabled).color);
            h.assert(disabled.disabled && disabledColor && Math.abs(disabledColor.a - t("color.toolbar.disabled.content.alpha")) <= 0.01,
                `命令禁用内容 alpha ${disabledColor?.a}`);
            h.assert(colorMatches(getComputedStyle(disabled).backgroundColor, t("color.toolbar.button.tint"), t("shell.glass.button.tint.opacity")),
                "命令禁用换了底色");
            const disabledStar = h.dom('.pv-control-rating-button[data-rating="3"]');
            const starColor = parseColor(getComputedStyle(disabledStar).color);
            h.assert(disabledStar.disabled && starColor && Math.abs(starColor.a - t("color.toolbar.disabled.content.alpha")) <= 0.01,
                `评分禁用内容 alpha ${starColor?.a}`);
            h.assert(h.domAll(".pv-control-rating-button").every((button) => button.disabled
                && button.hasAttribute("aria-pressed")), "禁用评分槽丢失禁用语义或 aria-pressed");
        },
    },
    {
        id: "TOOLBAR-12",
        title: "宽形态与手机横竖屏的命令图标跟随实际状态",
        async run(shell, h) {
            const { app } = shell;
            const commands = ["Fit", "ToggleAnalysisView", "ToggleEnhance"];
            const hotkeys = app.settings.hotkeys;
            const layoutMode = app.settings.layoutMode;
            const accent = shell.t("color.toolbar.command.active.foreground");
            const normal = shell.t("color.text.primary");
            const buttonFor = (command) => h.dom(`.pv-control-command-button[data-command="${command}"]:not([hidden])`);
            const assertState = (command, active) => {
                const button = buttonFor(command);
                h.assert(button.getAttribute("aria-pressed") === String(active), `${command} 的启用态不符`);
                h.assert(colorMatches(getComputedStyle(button).color, active ? accent : normal), `${command} 的图标色不符`);
            };
            try {
                app.updateSettings({ layoutMode: "col", hotkeys: hotkeys.map((row) => ({
                    ...row, display: commands.includes(row.command),
                })) });
                shell.setWindowSize(1200, 850);
                await h.tick(60);
                const backgrounds = commands.map((command) => getComputedStyle(buttonFor(command)).backgroundColor);
                const { analysis } = app.state.panes;
                app.centerOn(0.5, 0.5);
                app.toggleAnalysis();
                app.toggleEnhance();
                await h.tick(60);
                assertState("Fit", true);
                assertState("ToggleAnalysisView", !analysis);
                assertState("ToggleEnhance", true);
                h.deepEqual(commands.map((command) => getComputedStyle(buttonFor(command)).backgroundColor),
                    backgrounds, "启用态改变了命令底色");
                app.updateSettings({ layoutMode: "phone" });
                for (const [width, height] of [[390, 844], [844, 390]]) {
                    shell.setWindowSize(width, height);
                    await h.tick(60);
                    assertState("Fit", true);
                    assertState("ToggleAnalysisView", !analysis);
                    assertState("ToggleEnhance", true);
                }
                app.zoomBy(2);
                app.toggleAnalysis();
                app.toggleEnhance();
                await h.tick(60);
                assertState("Fit", false);
                assertState("ToggleAnalysisView", analysis);
                assertState("ToggleEnhance", false);
                app.openFolder("empty");
                await h.tick(60);
                h.assert(commands.every((command) => buttonFor(command).disabled
                    && buttonFor(command).getAttribute("aria-pressed") === "false"), "空态命令仍处于启用态");
            } finally {
                app.updateSettings({ layoutMode, hotkeys });
            }
        },
    },
    {
        id: "STATE-01",
        title: "缓存命中切图保留前一张，未命中即清图并延迟提示",
        async run(shell, h) {
            const { app } = shell;
            const previousFolder = app.state.folder?.id;
            app.openFolder("empty");
            await h.tick(120);
            h.assert(h.dom(".pv-photo-hint-title").hidden && h.dom(".pv-photo-hint-detail").hidden,
                "空文件夹错误显示了首屏操作提示");
            app.openFolder(previousFolder);
            await h.tick(120);
            const usable = app.state.cards
                .map((card) => card.photo)
                .filter((photo) => !(photo.fault && photo.fault.decode === "all"));
            h.assert(usable.length >= 2, "harbor 可解码照片不足");
            const [first, second] = usable;
            const cacheCount = app.settings.cacheCount;
            const hitCacheCount = Math.max(4, cacheCount);
            const slow = typeof shell.decoder?.setLatencyMultiplier === "function";

            try {
                // 缓存数量上限压到 1：把缓存收敛到一张（上屏 second 再上屏 first），
                // 之后切到 second 必然未命中，才能验证黑屏加载路径。解码放慢到 8 倍，
                // 让代理稳定超过 status.loading.delay，露出加载提示的时序。
                app.updateSettings({ cacheCount: 1 });
                if (slow) shell.decoder.setLatencyMultiplier(8);
                app.selectCard(second.id);
                await h.until(() => app.state.session.surface !== null, 8000);
                app.selectCard(first.id);
                await h.until(() => app.state.session.surface !== null, 8000);

                app.selectCard(second.id);
                // STATE-01：需要解码时切图即清旧图，不让上一张冒充当前照片。
                h.assert(app.state.session.surface === null, "未命中的切图没有清旧图");
                h.assert(app.state.session.tier === "none", `未命中的切图仍标记档位 ${app.state.session.tier}`);
                h.assert(app.state.session.loadingHint === false, "切图瞬间就显示了加载提示");
                if (slow) {
                    await h.until(() => app.state.session.loadingHint === true, 3000);
                    h.assert(app.state.session.surface === null, "加载提示出现时已不是黑屏加载");
                }
                await h.until(() => app.state.session.surface !== null, 8000);
                h.assert(app.state.session.loadingHint === false, "图到达后加载提示未撤下");
                if (slow) shell.decoder.setLatencyMultiplier(1);
                app.updateSettings({ cacheCount: hitCacheCount });

                // 两张都上屏过：切回已上屏的照片命中展示产物缓存，同步换图、不空屏、不显示提示。
                app.selectCard(first.id);
                await h.until(() => app.state.session.surface !== null, 5000);
                const surfaceFirst = app.state.session.surface;
                app.selectCard(second.id);
                await h.until(() => app.state.session.surface !== null, 5000);

                app.selectCard(first.id);
                h.assert(app.state.session.surface === surfaceFirst, "命中缓存没有同步换回该照片的展示产物");
                h.assert(app.state.session.loadingHint === false, "命中缓存切图显示了加载提示");
                h.assert(app.state.viewport.isFit === true, "命中缓存切图没有保持适应态");
                await h.tick(400);
                h.assert(app.state.session.surface === surfaceFirst, "命中缓存后又发生了解码替换");
                h.assert(app.state.session.loadingHint === false, "命中缓存 300 ms 后出现加载提示");

                // 需要 Full 而缓存只有代理：按未命中清图，低分辨率顶替默认禁用。
                h.dblclick(h.photoCanvas());
                await h.tick(80);
                h.assert(app.state.viewport.isFit === false, "双击未进入 100%");
                await h.until(() => app.state.session.tier === "full", 5000);
                app.selectCard(second.id);
                h.assert(app.state.session.surface === null, "需要 Full 时仍拿代理缓存顶替上屏");
                h.assert(app.state.session.tier === "none", `需要 Full 的未命中切图仍标记档位 ${app.state.session.tier}`);
                await h.until(() => app.state.session.surface !== null, 5000);
            } finally {
                if (slow) shell.decoder.setLatencyMultiplier(1);
                app.updateSettings({ cacheCount });
            }
        },
    },
    {
        id: "STATE-02",
        title: "解码失败显示失败文案，仍可选中评分",
        async run(shell, h) {
            const { app } = shell;
            const photo = h.harborPhoto((entry) => entry.fault?.decode === "all");
            h.assert(photo, "harbor 中找不到 decode=all 的照片");
            app.selectCard(photo.id);
            const error = h.dom(".pv-photo-error");
            await h.until(() => error.hidden === false, 5000);
            h.assert(error.textContent.includes("无法打开该图片"), `失败标题不符：${error.textContent}`);
            h.assert(error.textContent.includes(photo.name), `失败详情缺少文件名：${error.textContent}`);
            h.assert(app.state.displayedId === photo.id, "失败照片未成为当前照片");
            h.assert(app.state.session.surface === null, "失败照片不应有展示图");
        },
    },
    {
        id: "STATE-03",
        title: "写回失败星级不变、提示条出现并在超时后消失",
        async run(shell, h) {
            const { app } = shell;
            const photo = h.harborPhoto((entry) => entry.fault?.write === true);
            h.assert(photo, "harbor 中找不到 write 故障照片");
            app.selectCard(photo.id);
            await h.tick(120);
            const original = app.state.photo.rating;
            const target = original === 1 ? 2 : 1;
            h.click(h.ratingButton(target));
            const toast = h.dom(".pv-photo-toast");
            await h.until(() => toast.hidden === false, 4000);
            // STATE-03：文案统一为「动作：对象（原因）」。
            h.assert(toast.textContent === `无法写入星级：${photo.name}（文件为只读，无法写入）`, `提示条文案不符：${toast.textContent}`);
            h.assert(getComputedStyle(toast).lineHeight === `${shell.t("image.hint.detail.lineHeight")}px`,
                `提示条行高 ${getComputedStyle(toast).lineHeight}`);
            h.assert(app.state.photo.rating === original, `写回失败后星级变为 ${app.state.photo.rating}`);
            await h.until(() => toast.hidden === true, 6000);
        },
    },
    {
        id: "STATE-03b",
        title: "全分辨率失败提示且保留代理图",
        async run(shell, h) {
            const { app } = shell;
            const photo = h.harborPhoto((entry) => entry.fault?.decode === "full");
            h.assert(photo, "harbor 中找不到 decode=full 的照片");
            app.selectCard(photo.id);
            await h.until(() => app.state.session.surface !== null, 5000);
            h.dblclick(h.photoCanvas());
            await h.tick(80);
            const toast = h.dom(".pv-photo-toast");
            await h.until(() => toast.hidden === false, 5000);
            h.assert(toast.textContent === `无法载入全分辨率：${photo.name}`, `提示条文案不符：${toast.textContent}`);
            h.assert(app.state.session.surface !== null, "全分辨率失败后代理图被清空");
            h.assert(app.state.session.tier !== "full", "全分辨率失败却标记为 full");
        },
    },
    {
        id: "STATE-05",
        title: "当前文件夹不可用：保留快照、只读浏览、提示叠放与重新打开",
        async run(shell, h) {
            const { app } = shell;
            const notice = h.dom(".pv-photo-folder");
            const action = h.dom(".pv-photo-folder-action");
            const toast = h.dom(".pv-photo-toast");
            app.simulateFolderReopenFailure(null);
            try {
                app.openFolder("harbor");
                await h.tick(80);
                const usable = app.state.cards
                    .map((card) => card.photo)
                    .filter((photo) => !photo.fault?.decode && !photo.fault?.write && app.canOpen(photo));
                h.assert(usable.length >= 3, "harbor 可浏览照片不足");
                const [cachedA, cachedB, uncached] = usable;
                const cardOf = (photo) => app.state.cards.find((card) => (
                    card.photo.id === photo.id || card.companions.some((entry) => entry.id === photo.id)
                ));
                app.openFolder("harbor", { target: cachedA.id });
                await h.until(() => app.state.session.surface !== null, 6000);
                app.selectCard(cachedB.id);
                await h.until(() => app.state.displayedId === cachedB.id && app.state.session.surface !== null, 6000);

                const surface = app.state.session.surface;
                const count = app.state.count;
                const keys = app.state.cards.map((card) => card.key);
                const rating = app.state.photo.rating;
                app.simulateFolderLoss("目录已移动");
                await h.tick(80);

                h.assert(app.state.folderAccess.available === false, "文件夹没有进入不可用状态");
                h.assert(app.state.session.surface === surface, "不可用清空了已上屏的主图");
                h.assert(app.state.count === count, "不可用改变了胶片栏列表");
                h.deepEqual(app.state.cards.map((card) => card.key), keys, "不可用改变了卡片顺序");
                h.assert(app.state.photo.rating === rating, "不可用把评分当作无评分");
                h.assert(!notice.hidden, "不可用没有显示持续状态条");
                h.assert(notice.textContent.includes("文件夹不可用") && notice.textContent.includes("重新打开…"),
                    `状态条文案不符：${notice.textContent}`);
                h.assert(action.tagName === "BUTTON" && action.type === "button", "重新打开不是原生按钮");
                h.assert(!notice.contains(document.activeElement), "状态条抢走了焦点");
                const noticeStyle = getComputedStyle(notice);
                const toastStyle = getComputedStyle(toast);
                h.assert(noticeStyle.backgroundColor === toastStyle.backgroundColor, "状态条与提示条底色不同");
                h.assert(noticeStyle.borderRadius === toastStyle.borderRadius, "状态条与提示条圆角不同");
                h.assert(noticeStyle.fontSize === toastStyle.fontSize, "状态条与提示条字号不同");
                h.assert(noticeStyle.lineHeight === toastStyle.lineHeight, "状态条与提示条行高不同");
                h.assert(noticeStyle.lineHeight === `${shell.t("image.hint.detail.lineHeight")}px`,
                    `状态条行高 ${noticeStyle.lineHeight}`);
                const actionStyle = getComputedStyle(action);
                h.assert(colorMatches(actionStyle.color, shell.t("color.focus.ring")),
                    `重新打开文字色 ${actionStyle.color}`);
                h.assert(actionStyle.fontWeight === "600", `重新打开字重 ${actionStyle.fontWeight}`);
                const actionHover = computedState(action, ".pv-photo-folder-action:hover");
                const actionPressed = computedState(action, ".pv-photo-folder-action:active", { state: ":active" });
                h.assert(actionHover !== null && colorMatches(actionHover.backgroundColor, shell.t("color.menu.item.hover")),
                    `重新打开悬停色 ${actionHover?.backgroundColor}`);
                h.assert(actionPressed !== null && colorMatches(actionPressed.backgroundColor, shell.t("color.menu.item.pressed")),
                    `重新打开按下色 ${actionPressed?.backgroundColor}`);

                // 只允许在已缓存的展示结果之间浏览：未缓存卡片与需要解码的路径都不生效。
                h.click(h.filmCardByKey(cardOf(uncached).key));
                await h.tick(80);
                h.assert(app.state.displayedId === cachedB.id, "不可用时切到了未缓存照片");
                h.assert(app.state.session.surface === surface, "不可用时为未缓存照片清掉了主图");
                h.click(h.filmCardByKey(cardOf(cachedA).key));
                await h.tick(80);
                h.assert(app.state.displayedId === cachedA.id, "不可用时无法浏览已缓存照片");
                h.assert(app.state.session.surface !== null, "不可用浏览缓存照片后主图为空");

                h.dblclick(h.photoCanvas());
                await h.tick(80);
                h.assert(app.state.viewport.isFit === false, "不可用时无法缩放已加载主图");
                app.fit();
                await h.tick(40);

                const original = app.state.photo.rating;
                const target = original === 5 ? 1 : 5;
                h.click(h.ratingButton(target));
                await h.tick(160);
                h.assert(app.state.photo.rating === original, "不可用仍写入了评分");

                // STATE-05：短时提示叠放在持续状态条之上；状态条不随提示条计时消失。
                app.notify("测试提示");
                await h.tick(60);
                h.assert(!toast.hidden, "不可用时提示条没有显示");
                h.assert(toast.getBoundingClientRect().bottom <= notice.getBoundingClientRect().top + 0.5,
                    "提示条没有叠放在状态条之上");
                await h.tick(4300);
                h.assert(!notice.hidden, "状态条随提示条一起消失");
                h.assert(toast.hidden === true, "提示条没有按时消失");

                // 取消选择器保留快照与提示。
                h.click(action);
                await h.until(() => h.dom(".pv-picker").hidden === false, 3000);
                h.click(h.dom(".pv-picker-button:not(.is-primary)"));
                await h.tick(80);
                h.assert(h.dom(".pv-picker").hidden === true, "取消后选择器没有关闭");
                h.assert(app.state.folderAccess.available === false, "取消重新打开丢失了不可用状态");
                h.assert(!notice.hidden, "取消重新打开隐藏了状态条");
                h.assert(app.state.session.surface !== null, "取消重新打开清空了主图");

                // 授权失败保留快照与提示，并给出打开失败提示条。
                app.simulateFolderReopenFailure("权限已撤销");
                h.click(action);
                await h.until(() => h.dom(".pv-picker").hidden === false, 3000);
                h.click(h.dom(".pv-picker-button.is-primary"));
                await h.until(() => app.state.session.toast !== null, 3000);
                h.assert(app.state.folderAccess.available === false, "重新打开失败后离开了不可用状态");
                h.assert(!notice.hidden, "重新打开失败后隐藏了状态条");
                h.assert(app.state.session.toast.text === `无法读取文件夹：${app.state.folder.name}（权限已撤销）`,
                    `重新打开失败文案不符：${app.state.session.toast.text}`);

                // 授权成功后恢复正常操作。
                app.simulateFolderReopenFailure(null);
                h.click(action);
                await h.until(() => h.dom(".pv-picker").hidden === false, 3000);
                h.click(h.dom(".pv-picker-button.is-primary"));
                await h.until(() => app.state.folderAccess.available === true, 4000);
                h.assert(notice.hidden === true, "重新打开成功后状态条仍然显示");
                const resumed = app.state.photo.rating;
                const next = resumed === 5 ? 1 : 5;
                const ok = await app.rate(app.state.displayedId, next);
                h.assert(ok === true && app.state.photo.rating === next, "重新打开后评分写入没有恢复");
            } finally {
                app.simulateFolderReopenFailure(null);
                const openPicker = h.dom(".pv-picker");
                if (openPicker.hidden === false) h.click(h.dom(".pv-picker-button:not(.is-primary)"));
                if (!app.state.folderAccess.available) app.openFolder("harbor");
                await h.tick(40);
            }
        },
    },
    {
        id: "ANALYSIS-01",
        title: "菜单打开分析栏，瓦片等边且对焦点瓦片按对焦数据出现",
        async run(shell, h) {
            const { app } = shell;
            const withFocus = h.harborPhoto((entry) => entry.focus);
            app.selectCard(withFocus.id);
            await h.tick(60);
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            await h.tick(120);
            h.assert(app.state.panes.analysis === true, "菜单未打开分析栏");
            const dino = app.capabilities.dino;
            const focusTileCount = dino ? 7 : 5;
            const withoutFocusCount = dino ? 6 : 4;
            await h.until(() => document.querySelectorAll(".pv-analysis-tile").length === focusTileCount
                && app.state.analysis.tiles.length === focusTileCount, 4000);
            const tiles = h.domAll(".pv-analysis-tile");
            h.assert(tiles.length === focusTileCount, `有对焦点时瓦片数 ${tiles.length} ≠ ${focusTileCount}`);
            const widths = tiles.map((node) => Math.round(node.getBoundingClientRect().width));
            h.assert(widths.every((width) => Math.abs(width - widths[0]) <= 1), `瓦片不等边：${widths.join(",")}`);
            h.assert(tiles[0].dataset.kind === "focus", "首瓦片不是对焦点");
            h.assert(document.querySelector('.pv-analysis-tile[data-kind="focus"]') !== null, "有对焦点时缺少对焦点瓦片");
            h.deepEqual(tiles.map((node) => node.dataset.kind), dino
                ? ["focus", "center", "histogram", "pca", "cosine", "sharpness", "shake"]
                : ["focus", "center", "histogram", "sharpness", "shake"], "分析栏瓦片顺序不符");
            if (!dino) {
                h.assert(document.querySelector('.pv-analysis-tile[data-kind="pca"]') === null, "标准版出现 PCA 空框");
                h.assert(document.querySelector('.pv-analysis-tile[data-kind="cosine"]') === null, "标准版出现 Cosine 空框");
            }

            const withoutFocus = h.harborPhoto((entry) => !entry.focus);
            app.selectCard(withoutFocus.id);
            await h.tick(120);
            await h.until(() => document.querySelectorAll(".pv-analysis-tile").length === withoutFocusCount
                && app.state.analysis.tiles.length === withoutFocusCount, 4000);
            h.assert(document.querySelector('.pv-analysis-tile[data-kind="focus"]') === null, "无对焦点时仍出现对焦点瓦片");
        },
    },
    {
        id: "ANALYSIS-02",
        title: "瓦片外轮廓圆角分宽/手机两档、透明占位描边与纯黑底色，角标内缩、定高、圆角与字号取对应令牌",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const photo = h.harborPhoto((entry) => entry.focus && entry.extracted === true)
                ?? h.harborPhoto((entry) => entry.extracted === true);
            h.assert(photo, "harbor 中找不到已提取的照片");
            app.selectCard(photo.id);
            await h.tick(60);
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            await h.until(() => app.state.panes.analysis && h.domAll(".pv-analysis-tile").length > 0, 4000);
            await h.tick(60);

            const expectTileStyles = (label, phone) => {
                const tile = h.dom(`.pv-analysis-tile[data-kind="${app.capabilities.dino ? "pca" : "sharpness"}"]`);
                h.assert(tile, `${label}缺少诊断瓦片`);
                const style = getComputedStyle(tile);
                h.assert(tile.classList.contains("is-compact") === phone,
                    `${label}瓦片 compact 标记 ${tile.classList.contains("is-compact")}`);
                h.assert(colorMatches(style.backgroundColor, t("color.analysis.tile.background")),
                    `${label}瓦片底色 ${style.backgroundColor}`);
                h.assert(colorMatches(style.borderTopColor, t("color.analysis.tile.border")),
                    `${label}瓦片描边 ${style.borderTopColor}`);
                h.assert(style.borderTopWidth === `${t("analysis.tile.border.width")}px`,
                    `${label}瓦片描边宽 ${style.borderTopWidth}`);
                const tileRadius = t(phone ? "analysis.tile.compact.cornerRadius" : "analysis.tile.cornerRadius");
                for (const corner of ["borderTopLeftRadius", "borderTopRightRadius", "borderBottomLeftRadius", "borderBottomRightRadius"]) {
                    h.assert(style[corner] === `${tileRadius}px`,
                        `${label}瓦片圆角 ${corner}=${style[corner]}`);
                }
                h.assert(style.backgroundClip === "padding-box", `${label}瓦片背景裁切 ${style.backgroundClip}`);

                const badgeStyle = getComputedStyle(tile.querySelector(".pv-analysis-badge"));
                const inset = t(phone ? "analysis.badge.compact.inset" : "analysis.badge.inset");
                h.assert(badgeStyle.left === `${inset}px` && badgeStyle.top === `${inset}px`,
                    `${label}角标位置 ${badgeStyle.left},${badgeStyle.top}`);
                const badgeHeight = t(phone ? "analysis.badge.compact.height" : "analysis.badge.height");
                h.assert(badgeStyle.height === `${badgeHeight}px`,
                    `${label}角标高度 ${badgeStyle.height} ≠ ${badgeHeight}px`);
                for (const corner of ["borderTopLeftRadius", "borderTopRightRadius", "borderBottomLeftRadius", "borderBottomRightRadius"]) {
                    h.assert(badgeStyle[corner] === `${t("analysis.badge.cornerRadius")}px`,
                        `${label}角标圆角 ${corner}=${badgeStyle[corner]}`);
                }
                const padX = t(phone ? "analysis.badge.compact.paddingX" : "analysis.badge.paddingX");
                h.assert(badgeStyle.paddingTop === "0px" && badgeStyle.paddingBottom === "0px"
                    && badgeStyle.paddingLeft === `${padX}px` && badgeStyle.paddingRight === `${padX}px`,
                    `${label}角标内边距 ${badgeStyle.paddingTop},${badgeStyle.paddingLeft}`);
                const fontSize = t(phone ? "analysis.badge.compact.fontSize" : "analysis.badge.fontSize");
                h.assert(badgeStyle.fontSize === `${fontSize}px`,
                    `${label}角标字号 ${badgeStyle.fontSize} ≠ ${fontSize}px`);
                const placeholderStyle = getComputedStyle(tile.querySelector(".pv-analysis-placeholder"));
                h.assert(placeholderStyle.fontSize === `${fontSize}px`,
                    `${label}占位字号 ${placeholderStyle.fontSize} ≠ ${fontSize}px`);
            };

            expectTileStyles("宽形态", false);

            app.updateSettings({ layoutMode: "phone" });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            h.assert(app.state.layout.form === "phone", "手机形态未生效");
            await h.until(() => h.domAll(".pv-analysis-tile").length > 0, 4000);
            expectTileStyles("手机形态", true);
        },
    },
    {
        id: "ANALYSIS-04",
        title: "触控按下点亮、滑动切换、取消/失焦/隐藏清除，旧指针不清新目标",
        async run(shell, h) {
            const { app } = shell;
            const photo = h.harborPhoto((entry) => entry.focus && entry.extracted === true);
            h.assert(photo, "harbor 中找不到有对焦点且已提取的照片");
            app.selectCard(photo.id);
            await h.tick(60);
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            const tileCount = app.capabilities.dino ? 7 : 5;
            await h.until(() => app.state.panes.analysis && h.domAll(".pv-analysis-tile").length === tileCount, 4000);
            await h.until(() => app.state.analysis.diagnostics !== null, 4000);

            const center = h.dom('.pv-analysis-tile[data-kind="center"]');
            const focus = h.dom('.pv-analysis-tile[data-kind="focus"]');
            const point = (node) => {
                const rect = node.getBoundingClientRect();
                return { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 };
            };
            const centerPoint = point(center);
            const focusPoint = point(focus);
            h.assert(center.classList.contains("is-detail") && focus.classList.contains("is-detail"),
                "细节瓦片缺少 is-detail 标记");
            const detailHover = computedState(center, ".pv-analysis-tile.is-detail:hover");
            h.assert(detailHover !== null && colorMatches(detailHover.borderTopColor, shell.t("color.analysis.highlight")),
                `细节瓦片悬停描边 ${detailHover?.borderTopColor}`);
            h.assert(center.getAttribute("aria-pressed") === "false", "细节瓦片未暴露初始未激活状态");

            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 41 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "触控按下未立即点亮中心瓦片");
            h.assert(app.state.analysis.highlight !== null, "触控按下未显示主图绿框");
            h.assert(center.getAttribute("aria-pressed") === "true", "活动瓦片未暴露激活状态");
            h.assert(focus.getAttribute("aria-pressed") === "false", "非活动瓦片被标记为激活");
            h.assert(app.state.analysis.crosshair === null, "触控按下细节瓦片落了诊断准星");

            h.pointer(center, "pointermove", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 41 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "focus", "滑入对焦点瓦片未切换活动目标");
            h.assert(focus.getAttribute("aria-pressed") === "true", "切换后新瓦片未标记激活");
            h.assert(center.getAttribute("aria-pressed") === "false", "切换后旧瓦片仍标记激活");

            const pane = h.paneRect("analysis");
            h.pointer(center, "pointermove", pane.left + 2, pane.top + pane.height / 2, { pointerType: "touch", pointerId: 41 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "滑出细节瓦片后仍保留活动目标");
            h.assert(app.state.analysis.highlight === null, "滑出细节瓦片后绿框未清除");

            h.pointer(center, "pointermove", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 41 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "focus", "滑回细节瓦片未重新点亮");

            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 42 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "新触控未接管活动目标");
            h.pointer(focus, "pointerup", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 41 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "旧指针抬起清除了新目标");
            h.assert(app.state.analysis.highlight !== null, "旧指针抬起清除了新目标的绿框");

            h.pointer(center, "pointerup", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 42 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "抬手后未清除活动目标");
            h.assert(app.state.analysis.highlight === null, "抬手后绿框残留");
            h.assert(center.getAttribute("aria-pressed") === "false", "抬手后瓦片仍标记激活");

            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 45 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "取消前触控未点亮");
            h.pointer(center, "pointercancel", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 45 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "pointercancel 未清除活动目标");
            h.assert(app.state.analysis.highlight === null, "pointercancel 后绿框残留");
            h.pointer(center, "pointerup", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 45 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "取消后的抬起重新点亮了绿框");

            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 46 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "失去捕获前触控未点亮");
            h.pointer(center, "lostpointercapture", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 46 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "lostpointercapture 未清除活动目标");
            h.assert(app.state.analysis.highlight === null, "lostpointercapture 后绿框残留");

            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 46 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "旧指针未点亮");
            h.pointer(focus, "pointerdown", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 47 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "focus", "新触控未接管活动目标");
            h.pointer(center, "lostpointercapture", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 46 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "focus", "旧指针的 lostpointercapture 清除了新目标");
            h.assert(app.state.analysis.highlight !== null, "旧指针的 lostpointercapture 清除了新目标绿框");
            h.pointer(focus, "lostpointercapture", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 47 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "当前指针的 lostpointercapture 未清除活动目标");

            h.pointer(focus, "pointerenter", focusPoint.x, focusPoint.y, { pointerType: "mouse" });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "focus", "鼠标悬停未点亮绿框");
            h.pointer(focus, "pointerleave", focusPoint.x, focusPoint.y, { pointerType: "mouse" });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "鼠标离开未清除绿框");

            const activate = () => center.dispatchEvent(new MouseEvent("click", {
                bubbles: true, cancelable: true, detail: 0, view: window,
            }));
            activate();
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "辅助技术激活未显示绿框");
            h.assert(center.getAttribute("aria-pressed") === "true", "辅助技术激活后未暴露活动状态");
            activate();
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "辅助技术再次激活未清除绿框");
            h.assert(center.getAttribute("aria-pressed") === "false", "辅助技术清除后仍标记激活");

            // EDITION-03：标准版只有 CV 诊断瓦片可点。
            const pca = h.dom(`.pv-analysis-tile[data-kind="${app.capabilities.dino ? "pca" : "sharpness"}"]`);
            h.click(pca);
            await h.tick(60);
            const crosshair = app.state.analysis.crosshair;
            h.assert(crosshair !== null, "点诊断瓦片未落准星");
            h.assert(app.state.analysis.hoverKind === null, "点诊断瓦片点亮了细节绿框");

            const pcaPoint = point(pca);
            h.pointer(pca, "pointerdown", pcaPoint.x, pcaPoint.y, { pointerType: "touch", pointerId: 48 });
            h.pointer(pca, "pointermove", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 48 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "非细节起点的触控滑入细节瓦片点亮了绿框");
            h.pointer(pca, "pointerup", pcaPoint.x, pcaPoint.y, { pointerType: "touch", pointerId: 48 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "非细节起点的触控抬手后仍点亮");

            h.pointer(pca, "pointerdown", pcaPoint.x, pcaPoint.y, { pointerType: "touch", pointerId: 49 });
            h.pointer(pca, "pointerup", pcaPoint.x, pcaPoint.y, { pointerType: "touch", pointerId: 49 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "诊断触控点亮了细节绿框");
            h.click(pca);
            await h.tick(60);
            const touchCrosshair = app.state.analysis.crosshair;
            h.assert(touchCrosshair !== null, "触控点按诊断瓦片未落准星");
            h.assert(app.state.analysis.hoverKind === null, "触控点按诊断瓦片点亮了细节绿框");

            const beforePhoto = app.state.displayedId;
            h.dblclick(center, centerPoint.x, centerPoint.y);
            await h.tick(80);
            h.assert(app.state.displayedId === beforePhoto, "双击细节预览切换了照片");
            h.assert(app.state.analysis.hoverKind === null, "双击细节预览点亮了绿框");
            h.deepEqual(app.state.analysis.crosshair, touchCrosshair, "双击定位改变了诊断准星");

            app.fit();
            await h.tick(60);
            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 50 });
            h.pointer(center, "pointerup", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 50 });
            h.click(center);
            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 51 });
            h.pointer(center, "pointerup", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 51 });
            h.click(center);
            h.dblclick(center, centerPoint.x, centerPoint.y);
            await h.tick(100);
            h.assert(app.state.viewport.percent === "100%", `触控双击细节预览未定位：${app.state.viewport.percent}`);
            h.assert(app.state.displayedId === beforePhoto, "触控双击细节预览切换了照片");
            h.assert(app.state.analysis.hoverKind === null, "触控双击后绿框残留");
            h.deepEqual(app.state.analysis.crosshair, touchCrosshair, "触控双击定位改变了诊断准星");

            h.pointer(focus, "pointerdown", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 52 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "focus", "失焦前触控未点亮");
            window.dispatchEvent(new Event("blur"));
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "窗口失焦后仍保留活动目标");
            h.assert(app.state.analysis.highlight === null, "窗口失焦后绿框残留");
            h.pointer(focus, "pointerup", focusPoint.x, focusPoint.y, { pointerType: "touch", pointerId: 52 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "失焦后的抬起重新点亮了绿框");

            h.pointer(center, "pointerdown", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 53 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "换图前触控未点亮");
            const other = h.harborPhoto((entry) => h.cardIndex(entry.id) !== h.cardIndex(photo.id));
            h.assert(other, "harbor 中找不到另一张照片");
            app.selectCard(other.id);
            await h.tick(120);
            h.assert(app.state.displayedId !== beforePhoto, "换图未生效，无法验证清除");
            h.assert(app.state.analysis.hoverKind === null, "换图后仍保留活动目标");
            h.assert(app.state.analysis.highlight === null, "换图后绿框残留");
            h.pointer(center, "pointermove", centerPoint.x, centerPoint.y, { pointerType: "touch", pointerId: 53 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "旧手势把绿框带到了下一张");

            const hiddenTile = h.dom('.pv-analysis-tile[data-kind="center"]');
            const hiddenPoint = point(hiddenTile);
            h.pointer(hiddenTile, "pointerdown", hiddenPoint.x, hiddenPoint.y, { pointerType: "touch", pointerId: 54 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === "center", "隐藏前触控未点亮");
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            await h.until(() => app.state.panes.analysis === false, 4000);
            await h.tick(60);
            h.assert(app.state.analysis.hoverKind === null, "隐藏分析栏后仍保留活动目标");
            h.assert(app.state.analysis.highlight === null, "隐藏分析栏后绿框残留");
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            await h.until(() => app.state.panes.analysis === true, 4000);
            await h.tick(80);
            h.pointer(hiddenTile, "pointermove", hiddenPoint.x, hiddenPoint.y, { pointerType: "touch", pointerId: 54 });
            await h.tick(40);
            h.assert(app.state.analysis.hoverKind === null, "隐藏前的手势在重新显示后点亮了绿框");
        },
    },
    {
        id: "ANALYSIS-08",
        title: "点诊断瓦片落准星，面板滚轮不翻页",
        async run(shell, h) {
            const { app } = shell;
            const photo = h.harborPhoto((entry) => entry.extracted === true);
            app.selectCard(photo.id);
            await h.tick(60);
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            await h.until(() => app.state.panes.analysis && h.domAll(".pv-analysis-tile").length > 0, 4000);
            await h.until(() => app.state.analysis.diagnostics !== null, 4000);
            const tile = h.dom(`.pv-analysis-tile[data-kind="${app.capabilities.dino ? "pca" : "sharpness"}"]`);
            h.click(tile);
            await h.tick(80);
            const cross = app.state.analysis.crosshair;
            h.assert(cross && cross.u > 0 && cross.u < 1 && cross.v > 0 && cross.v < 1, "点诊断瓦片未落准星");

            const displayed = app.state.displayedId;
            h.wheel(h.dom(".pv-pane-analysis"), { deltaY: 3, deltaMode: 1 });
            await h.tick(120);
            h.assert(app.state.displayedId === displayed, "分析栏滚轮触发了翻页");
            h.assert(app.state.analysis.crosshair !== null, "面板滚轮清除了准星");
        },
    },
    {
        id: "SIM-01",
        title: "相似开关展开面板、文件栏加宽、列表与排序不变",
        async run(shell, h) {
            const { app } = shell;
            if (!app.capabilities.similarity) {
                h.assert(document.querySelector(".pv-filter-toggle") === null, "标准版仍创建相似聚类开关");
                h.assert(document.querySelector(".pv-sim") === null, "标准版仍创建相似面板");
                h.assert(app.state.similarity.visible === false, "标准版相似面板不可见");
                h.assert(app.state.layout.similarity.occupation === 0, "标准版相似面板仍占位");
                h.assert(await app.extractAll() === false, "标准版仍可批量提取");
                return;
            }
            const before = app.state.layout.panes.filePane.w;
            const counts = app.state.count;
            const sortKey = app.state.sortKey;
            h.click(h.dom(".pv-filter-toggle"));
            await h.until(() => app.state.similarity.visible === true, 4000);
            await h.tick(80);
            const sim = h.dom(".pv-sim");
            h.assert(sim.hidden === false, "相似面板未显示");
            // SIM-07：列布局文件栏加宽 = 面板宽 + sim.panel.margin；模型与实际 DOM 同时核对。
            const simRect = sim.getBoundingClientRect();
            const expectedWidth = before + shell.t("sim.panel.width") + shell.t("sim.panel.margin");
            h.assert(Math.abs(app.state.layout.panes.filePane.w - expectedWidth) <= 1,
                `文件栏宽度 ${app.state.layout.panes.filePane.w} ≠ ${expectedWidth}`);
            h.assert(Math.abs(simRect.width - app.state.layout.similarity.width) <= 1,
                `DOM 面板宽 ${simRect.width} ≠ 布局 ${app.state.layout.similarity.width}`);
            h.assert(app.state.count === counts, "打开面板改变了列表");
            h.assert(app.state.displayedId === app.state.anchorId, "打开面板改变了当前照片");
            h.assert(app.state.sortKey === sortKey, "打开面板改变了排序");
            const emptyText = h.dom(".pv-sim-empty-text");
            h.assert(getComputedStyle(emptyText).fontSize === `${shell.t("sim.empty.fontSize")}px`,
                `相似空态字号 ${getComputedStyle(emptyText).fontSize}`);
            const list = h.dom(".pv-sim-list");
            const focusRing = computedState(list, ".pv-sim-list:focus-visible", { state: ":focus-visible" });
            h.assert(focusRing !== null && focusRing.outlineStyle === "solid", "相似列表缺少焦点环");
            h.assert(focusRing.outlineWidth === `${shell.t("input.focus.ring.width")}px`,
                `相似列表焦点环宽 ${focusRing.outlineWidth}`);
            h.assert(colorMatches(focusRing.outlineColor, shell.t("color.focus.ring")),
                `相似列表焦点环颜色 ${focusRing.outlineColor}`);
            h.assert(focusRing.outlineOffset === `${shell.t("input.focus.ring.offset")}px`,
                `相似列表焦点环内缩 ${focusRing.outlineOffset}`);
            await h.until(() => app.state.similarity.items.length > 0 && app.state.similarity.calculating === false, 4000);
            h.assert(h.domAll(".pv-sim-item").length === app.state.similarity.items.length, "相似列表与状态不一致");
            const anchorId = app.state.anchorId;
            const self = app.state.similarity.items.find((item) => item.card.photo.id === anchorId
                || item.card.companions.some((photo) => photo.id === anchorId));
            h.assert(!self, `相似列表包含锚点自身：${self ? self.card.displayName : ""}`);
            const scores = app.state.similarity.items.map((item) => item.score);
            h.assert(scores.every((score, index) => index === 0 || score <= scores[index - 1] + 1e-9), "相似列表未按分数降序");
            // SIM-08：阈值与百分比都按归一分数 (cos+1)/2。
            h.assert(scores.every((score) => score >= 0.85 && score <= 1), `相似列表分数越界：${scores.join(",")}`);
            h.assert(app.state.similarity.items.every((item) => item.percent === Math.round(item.score * 100)), "百分比不是归一分数");
        },
    },
    {
        id: "SIM-07",
        title: "列布局面板与胶片栏同顶到文件栏底，行布局高取 film.band.height、宽含停靠区",
        async run(shell, h) {
            const { app } = shell;
            if (!app.capabilities.similarity) {
                h.assert(document.querySelector(".pv-sim") === null, "标准版仍创建相似面板");
                h.assert(app.state.layout.panes.filePane.w === shell.t("shell.filebar.content.width"), "标准版文件栏为相似面板让位");
                return;
            }
            h.click(h.dom(".pv-filter-toggle"));
            await h.until(() => app.state.similarity.visible === true, 4000);
            await h.until(() => app.state.similarity.items.length > 0 && app.state.similarity.calculating === false, 4000);
            await h.tick(80);

            const file = app.state.layout.panes.filePane;
            const panel = app.state.layout.similarity.panel;
            const filter = app.state.layout.filter;
            const windowRect = h.dom(".pv-window").getBoundingClientRect();
            const simRect = h.dom(".pv-sim").getBoundingClientRect();
            const domPanel = {
                x: simRect.left - windowRect.left,
                y: simRect.top - windowRect.top,
                w: simRect.width,
                h: simRect.height,
            };
            h.assert(panel.x === shell.t("shell.filebar.content.width"), `列布局面板未接在 110 宽文件栏右侧：${panel.x}`);
            h.assert(panel.y === filter.bar.h, `列布局面板未与胶片栏同顶：${panel.y} ≠ ${filter.bar.h}`);
            h.assert(panel.y + panel.h === file.y + file.h, `列布局面板未到文件栏底：${panel.y + panel.h} ≠ ${file.y + file.h}`);
            h.assert(file.w === shell.t("shell.filebar.content.width") + panel.w + shell.t("sim.panel.margin"),
                `文件栏加宽不含外边距：${file.w}`);
            h.assert(Math.abs(domPanel.x - panel.x) <= 1 && Math.abs(domPanel.y - panel.y) <= 1,
                `列布局 DOM 面板位置 ${domPanel.x},${domPanel.y} ≠ 布局 ${panel.x},${panel.y}`);
            h.assert(Math.abs(domPanel.w - panel.w) <= 1 && Math.abs(domPanel.h - panel.h) <= 1,
                `列布局 DOM 面板尺寸 ${domPanel.w}×${domPanel.h} ≠ 布局 ${panel.w}×${panel.h}`);

            shell.setWindowSize(700, 850);
            await h.tick(160);
            h.assert(app.state.layout.layoutMode === "row", "700×850 未进入行布局");
            const rowFile = app.state.layout.panes.filePane;
            const rowPanel = app.state.layout.similarity.panel;
            const rowRect = h.dom(".pv-sim").getBoundingClientRect();
            const rowDom = {
                x: rowRect.left - windowRect.left,
                y: rowRect.top - windowRect.top,
                w: rowRect.width,
                h: rowRect.height,
            };
            h.assert(Math.abs(rowPanel.h - shell.t("film.band.height")) <= 1, `行布局面板高 ${rowPanel.h} ≠ ${shell.t("film.band.height")}`);
            h.assert(rowPanel.w <= 700 * shell.t("sim.panel.maxWidthRatio") + 1,
                `行布局面板宽 ${rowPanel.w} 超过可用宽一半`);
            h.assert(Math.abs((rowFile.x + rowFile.w) - (rowPanel.x + rowPanel.w) - shell.t("sim.panel.margin")) <= 1,
                "行布局面板右侧未留外边距");
            h.assert(Math.abs(rowDom.x - rowPanel.x) <= 1 && Math.abs(rowDom.y - rowPanel.y) <= 1
                && Math.abs(rowDom.w - rowPanel.w) <= 1 && Math.abs(rowDom.h - rowPanel.h) <= 1,
                `行布局 DOM 面板 ${rowDom.x},${rowDom.y},${rowDom.w}×${rowDom.h} ≠ 布局 ${rowPanel.x},${rowPanel.y},${rowPanel.w}×${rowPanel.h}`);
            h.assert(Math.abs(app.state.layout.similarity.width - rowPanel.w) <= 1, "行布局面板宽与布局不一致");
            h.assert(app.state.layout.similarity.dockWidth >= shell.t("sim.action.width") + 2 * shell.t("sim.dock.margin"),
                `停靠区宽 ${app.state.layout.similarity.dockWidth} 未含动作区`);
            shell.setWindowSize(1200, 850);
            await h.tick(120);
        },
    },
    {
        id: "SIM-05",
        title: "点相似卡片切主图，胶片栏高亮留在锚点",
        async run(shell, h) {
            const { app } = shell;
            if (!app.capabilities.similarity) {
                h.assert(h.domAll(".pv-sim-item").length === 0, "标准版仍渲染相似项");
                h.assert(app.state.displayedId === app.state.anchorId, "标准版相似入口改变了主图");
                return;
            }
            h.click(h.dom(".pv-filter-toggle"));
            await h.until(() => app.state.similarity.items.length > 0 && app.state.similarity.calculating === false, 4000);
            await h.tick(80);
            const anchor = app.state.anchorId;
            const anchorKey = h.cardByPhotoId(anchor).key;
            const target = h.domAll(".pv-sim-item .pv-card")[0];
            const barLabel = target.querySelector(".pv-card-bar-label");
            h.assert(colorMatches(getComputedStyle(barLabel).color, shell.t("color.text.primary")),
                `相似百分比文字颜色 ${getComputedStyle(barLabel).color}`);
            h.assert(getComputedStyle(barLabel).textShadow !== "none", "相似百分比文字失去可读性阴影");
            const targetKey = target.dataset.key;
            h.click(target);
            await h.tick(80);
            h.assert(app.state.displayedId !== anchor, "点相似卡片未切换主图");
            h.assert(app.state.anchorId === anchor, "点相似卡片改变了锚点");
            h.assert(h.currentFilmKey() === anchorKey, "胶片栏高亮离开了锚点");
            h.assert(targetKey === h.cardByPhotoId(app.state.displayedId).key, "相似卡片主图身份不符");
        },
    },
    {
        id: "SIM-03",
        title: "提取全部显示进度并完成，计数收敛",
        async run(shell, h) {
            const { app } = shell;
            if (!app.capabilities.similarity) {
                const state = h.harborPhotos().map((photo) => photo.extracted);
                h.assert(await app.extractAll() === false, "标准版仍可批量提取");
                h.assert(h.harborPhotos().every((photo, index) => photo.extracted === state[index]), "标准版批量提取写入了特征库");
                h.assert(app.state.similarity.progress === null, "标准版出现提取进度");
                return;
            }
            h.click(h.dom(".pv-filter-toggle"));
            await h.until(() => app.state.similarity.visible === true, 4000);
            await h.until(() => app.state.similarity.unextracted > 0 || app.state.similarity.items.length > 0, 4000);
            const photoState = h.harborPhotos().map((photo) => [photo, photo.extracted]);
            try {
                const action = h.dom(".pv-sim-action");
                h.assert(action.hidden === false, "提取按钮不可见");
                h.assert(action.textContent === "补齐全部" || action.textContent === "提取全部", `提取按钮文案不符：${action.textContent}`);
                h.assert(getComputedStyle(action).fontSize === `${shell.t("sim.action.fontSize")}px`,
                    `提取按钮字号 ${getComputedStyle(action).fontSize}`);
                h.assert(getComputedStyle(h.dom(".pv-sim-caption")).fontSize === `${shell.t("sim.dock.fontSize")}px`,
                    "相似说明字号未沿用停靠区令牌");
                const pressed = computedState(action, ".pv-sim-action:active", { state: ":active" });
                h.assert(pressed !== null && colorMatches(pressed.backgroundColor, shell.t("color.sim.action.pressed")),
                    `相似动作按下底色 ${pressed?.backgroundColor}`);
                h.click(action);
                await h.until(() => app.state.similarity.progress !== null, 2000);
                const progress = h.dom(".pv-sim-progress");
                h.assert(progress.hidden === false, "提取进度未显示");
                h.assert(getComputedStyle(progress).fontSize === `${shell.t("sim.progress.fontSize")}px`,
                    `提取进度字号 ${getComputedStyle(progress).fontSize}`);
                await h.until(() => app.state.similarity.progress === null, 30000, 80);
                h.assert(progress.hidden === true, "提取完成后进度未收起");
                h.assert(app.state.similarity.unextracted === 0, `提取完成后仍有 ${app.state.similarity.unextracted} 张未提取`);
            } finally {
                for (const [photo, value] of photoState) photo.extracted = value;
            }
        },
    },
    {
        id: "EDITION-02",
        title: "版本入口差异：标准版四项筛选与 4/5 瓦片，AI 版五项与 6/7 瓦片",
        async run(shell, h) {
            const { app } = shell;
            const dino = app.capabilities.dino;
            const focusPhoto = h.harborPhoto((entry) => entry.focus);
            app.selectCard(focusPhoto.id);
            await h.tick(60);
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            const expected = dino ? 7 : 5;
            await h.until(() => app.state.panes.analysis
                && app.state.analysis.tiles.length === expected
                && h.domAll(".pv-analysis-tile").length === expected, 5000);
            h.deepEqual(app.state.analysis.tiles.map((tile) => tile.kind), dino
                ? ["focus", "center", "histogram", "pca", "cosine", "sharpness", "shake"]
                : ["focus", "center", "histogram", "sharpness", "shake"], "版本瓦片构成不符");

            const toggle = dino ? h.dom(".pv-filter-toggle") : document.querySelector(".pv-filter-toggle");
            if (dino) {
                h.assert(toggle !== null, "AI 版缺少相似聚类开关");
                h.assert(h.dom(".pv-sim") !== null, "AI 版缺少相似面板容器");
            } else {
                h.assert(toggle === null, "标准版仍创建相似聚类开关");
                h.assert(document.querySelector(".pv-sim") === null, "标准版仍创建相似面板");
                h.assert(app.state.layout.filter.toggle === null, "标准版筛选条仍留开关槽位");
                h.assert(app.state.analysis.dino === false, "标准版分析栏仍声明 DINO 能力");
            }
        },
    },
    {
        id: "EDITION-03",
        title: "即时计算 DINO/CV 分侧门控，另一侧保持未提取",
        async run(shell, h) {
            const { app } = shell;
            const photo = h.harborPhoto((entry) => entry.extracted !== true);
            h.assert(photo, "harbor 中找不到未提取照片");
            app.selectCard(photo.id);
            await h.tick(60);
            await h.openMainMenu();
            h.click(h.menuItem("analysis"));
            const tileState = (kind) => app.state.analysis.tiles.find((tile) => tile.kind === kind)?.state;
            const waitState = (kind, state) => h.until(() => tileState(kind) === state, 8000, 60);

            app.updateSettings({ analysisImmediateDinoCompute: false, analysisImmediateCvCompute: false });
            await waitState("sharpness", "empty");
            h.assert(tileState("sharpness") === "empty", "两侧关闭时 CV 未保持未提取");

            app.updateSettings({ analysisImmediateCvCompute: true });
            await waitState("sharpness", "content");
            h.assert(tileState("sharpness") === "content", "只开 CV 时锐度未现算");
            if (app.capabilities.dino) {
                h.assert(tileState("pca") === "empty", "只开 CV 时 DINO 被顺带现算");
                app.updateSettings({ analysisImmediateDinoCompute: true, analysisImmediateCvCompute: false });
                await waitState("pca", "content");
                await waitState("sharpness", "empty");
                h.assert(tileState("pca") === "content", "只开 DINO 时 PCA 未现算");
                h.assert(tileState("sharpness") === "empty", "只开 DINO 时 CV 被顺带现算");
            } else {
                h.assert(tileState("pca") === undefined, "标准版出现 DINO 瓦片");
                h.assert(tileState("cosine") === undefined, "标准版出现 Cosine 瓦片");
            }
            h.assert(photo.extracted !== true, "分析栏现算写入了特征库");
        },
    },
    {
        id: "EDITION-06",
        title: "即时计算字段拆分持久化，标准版保留隐藏的 DINO/相似值",
        async run(shell, h) {
            const { app } = shell;
            const before = JSON.parse(localStorage.getItem("PhotoViewer.Settings") ?? "null") ?? {};
            if (!app.capabilities.similarity) {
                app.updateSettings({ analysisImmediateCvCompute: true });
            } else {
                app.updateSettings({ analysisImmediateDinoCompute: true, analysisImmediateCvCompute: false });
            }
            const saved = JSON.parse(localStorage.getItem("PhotoViewer.Settings"));
            h.assert("analysisImmediateCompute" in saved === false, "仍写出旧组合字段");
            h.assert(typeof saved.analysisImmediateCvCompute === "boolean", "缺少独立 CV 字段");
            h.assert(typeof saved.analysisImmediateDinoCompute === "boolean", "缺少独立 DINO 字段");
            if (!app.capabilities.similarity) {
                h.assert(saved.analysisImmediateDinoCompute === (before.analysisImmediateDinoCompute ?? app.settings.analysisImmediateDinoCompute),
                    "标准版改写了不可见 DINO 开关");
                if ("similarityThreshold" in before) {
                    h.assert(saved.similarityThreshold === before.similarityThreshold, "标准版改写了相似阈值");
                }
                h.assert(!("similarityPanelExpanded" in saved), "相似展开态不应写入设置文档");
            }
        },
    },
    {
        id: "OPEN-01",
        title: "菜单「打开文件夹…」选择器打开、应用与取消",
        async run(shell, h) {
            const { app } = shell;
            const beforeCount = app.state.count;
            await h.openMainMenu();
            h.click(h.menuItem("open-folder"));
            await h.until(() => h.dom(".pv-picker").hidden === false, 3000);
            h.assert(h.dom(".pv-picker-title").textContent === "打开文件夹", "选择器标题不符");
            assertPopupShadow(h, h.dom(".pv-picker-sheet"), "打开选择器", shell.t);
            h.click(h.dom('.pv-picker-folder[data-id="night"]'));
            h.click(h.dom(".pv-picker-button.is-primary"));
            await h.until(() => app.state.folder && app.state.folder.id === "night", 4000);
            h.assert(app.state.count !== beforeCount, "打开文件夹后计数未变化");
            h.assert(app.state.viewport.isFit === true, "打开文件夹后未回到适应");
            const nightCount = app.state.count;

            await h.openMainMenu();
            h.click(h.menuItem("open-folder"));
            await h.until(() => h.dom(".pv-picker").hidden === false, 3000);
            h.click(h.domAll(".pv-picker-button").find((node) => !node.classList.contains("is-primary")));
            await h.tick(80);
            h.assert(h.dom(".pv-picker").hidden === true, "取消后选择器未关闭");
            h.assert(app.state.folder.id === "night" && app.state.count === nightCount, "取消改变了文件夹或列表");
        },
    },
    {
        id: "OPEN-01b",
        title: "首屏提示层不拦截点击；标题收到鼠标/键盘激活都打开文件",
        async run(shell, h) {
            const { app } = shell;
            const title = h.dom(".pv-photo-hint-title");
            const detail = h.dom(".pv-photo-hint-detail");
            h.assert(getComputedStyle(title).pointerEvents === "none", "首屏标题拦截了指针");
            h.assert(getComputedStyle(detail).pointerEvents === "none", "首屏副标题拦截了指针");
            h.assert(getComputedStyle(title).borderTopLeftRadius === "0px", "首屏标题仍带无意义圆角");
            const hint = title.closest(".pv-photo-hint");
            const fit = app.state.layout.panes.fitRect;
            const original = app.requestOpenFromStartScreen;
            let calls = 0;
            app.requestOpenFromStartScreen = () => {
                calls += 1;
                return false;
            };
            try {
                hint.hidden = false;
                title.hidden = false;
                title.style.pointerEvents = "auto";
                Object.assign(title.style, {
                    left: `${fit.x + fit.w / 2 - 60}px`,
                    top: `${fit.y + fit.h / 2}px`,
                    width: "120px",
                    height: "20px",
                });
                h.click(title);
                h.assert(calls === 1, `标题鼠标点击被吞掉：打开入口调用 ${calls} 次`);
                title.dispatchEvent(new MouseEvent("click", {
                    bubbles: true, cancelable: true, detail: 0, view: window, button: 0,
                }));
                h.assert(calls === 2, `标题键盘激活未打开文件：打开入口调用 ${calls} 次`);
                calls = 0;
                h.click(h.photoCanvas());
                h.assert(calls === 1, `主图首屏点击未打开文件：入口调用 ${calls} 次`);
            } finally {
                app.requestOpenFromStartScreen = original;
                title.style.pointerEvents = "";
                title.style.left = "";
                title.style.top = "";
                title.style.width = "";
                title.style.height = "";
                hint.hidden = true;
                title.hidden = true;
            }
        },
    },
    {
        id: "SHELL-01",
        title: "主图铺满窗口、独立适应区；行/列分区与栏位隐藏释放正确",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            shell.setWindowSize(1200, 850);
            await h.tick(100);
            const col = app.state.layout;
            h.assert(col.layoutMode === "col", "1200×850 未取列布局");
            h.deepEqual(col.panes.photoView, { x: 0, y: 0, w: 1200, h: 850 });
            h.deepEqual(col.panes.fitRect, {
                x: t("shell.filebar.content.width") + t("shell.divider.thickness"),
                y: 0,
                w: 1200 - t("shell.filebar.content.width") - t("shell.divider.thickness")
                    - col.panes.controlPane.w - t("shell.divider.thickness"),
                h: 850,
            });
            h.assert(col.film.scroll.w === t("shell.filebar.content.width") && col.film.scroll.h === 850,
                "列布局胶片列表没有纵贯文件栏");
            h.assert(col.filter.composite.w === t("filter.control.width"), "列布局筛选合体宽不符");

            shell.setWindowSize(700, 850);
            await h.tick(100);
            const row = app.state.layout;
            h.assert(row.layoutMode === "row", "700×850 未取行布局");
            const filterBand = t("filter.row.height") + t("filter.margin");
            h.assert(row.panes.filePane.h === filterBand + t("film.band.height"), `行布局文件栏高 ${row.panes.filePane.h}`);
            h.assert(row.film.scroll.y === filterBand, `行布局胶片带 y ${row.film.scroll.y}`);
            h.assert(row.panes.fitRect.y === filterBand + t("film.band.height") + 1, "行布局适应区未从胶片带下缘开始");

            app.toggleFilmbar();
            await h.tick(80);
            h.assert(app.state.layout.panes.filePane.h === 0 && app.state.layout.filter === null, "关闭文件栏未释放筛选与列表");
            h.assert(app.state.layout.panes.fitRect.y === 0, "关闭文件栏未把空间还给适应区");
            app.toggleFilmbar();
            app.toggleControlbar();
            await h.tick(80);
            h.assert(app.state.layout.panes.fitRect.y + app.state.layout.panes.fitRect.h === 850,
                "关闭控制栏未把空间还给适应区");
            app.toggleControlbar();
            await h.tick(80);
        },
    },
    {
        id: "SHELL-07",
        title: "自动按紧凑宽度阈值映射紧凑横向，显式行/列恒为宽形态，手机模式可检验",
        async run(shell, h) {
            const { app } = shell;
            shell.setWindowSize(590, 800);
            await h.tick(80);
            h.assert(app.state.layout.form === "phone" && app.state.layout.orientation === "portrait",
                `590×800 auto 未进入手机竖屏：${app.state.layout.form}/${app.state.layout.orientation}`);

            shell.setWindowSize(600, 800);
            await h.tick(80);
            h.assert(app.state.layout.form === "wide" && app.state.layout.layoutMode === "row",
                "600×800 auto 未回到宽形态");

            app.updateSettings({ layoutMode: "row" });
            shell.setWindowSize(390, 844);
            await h.tick(80);
            h.assert(app.state.layout.form === "wide" && app.state.layout.layoutMode === "row", "显式行随窄屏变成手机形态");

            app.updateSettings({ layoutMode: "phone" });
            shell.setWindowSize(844, 390);
            await h.tick(80);
            h.assert(app.state.layout.form === "phone" && app.state.layout.orientation === "landscape", "手机模式横屏未生效");
            h.assert(app.state.layout.panes.sideColumn !== null, "手机横屏缺少刘海侧列");
        },
    },
    {
        id: "SHELL-08",
        title: "手机竖屏：顶行/分析/主图/胶片/底行、可选命令随设置重算、按钮命中",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const originalHotkeys = app.settings.hotkeys.map((row) => ({ ...row }));
            const checkedAll = (display) => originalHotkeys.map((row) => ({ ...row, display }));
            app.updateSettings({ layoutMode: "phone", hotkeys: checkedAll(true) });
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            const layout = app.state.layout;
            h.assert(layout.orientation === "portrait", "竖屏排布未生效");
            h.assert(layout.filter.entry.x === t("shell.phone.edgeMargin"), `筛选入口左缘 ${layout.filter.entry.x}`);
            h.assert(layout.filter.entry.y === 59, `筛选入口顶边 ${layout.filter.entry.y}`);
            h.assert(layout.filter.more.x + layout.filter.more.w === 390 - t("shell.phone.edgeMargin"), "更多入口未贴右侧");
            h.assert(layout.nav.visible === false, "竖屏不应有刘海侧上下张");
            const slots = layout.control.slots;
            h.assert(slots.previous && slots.next && slots.rating && slots.command, "竖屏底部行槽位不全");
            h.assert(slots.rating.h === t("shell.glass.button.size") && slots.rating.w >= t("rating.compact.minLength"), "竖屏评分槽不符合按钮厚/紧凑下限");
            h.assert(layout.filter.toggle === null, "手机形态出现 AI 相似开关");
            const navCapsule = h.dom(".pv-control-capsule.is-nav");
            const commandCapsule = h.dom(".pv-control-capsule.is-command");
            const capsuleStyle = getComputedStyle(navCapsule);
            const navRect = navCapsule.getBoundingClientRect();
            h.assert(Math.round(navRect.width) === 2 * t("shell.glass.button.size")
                && Math.round(navRect.height) === t("shell.glass.button.size"),
                `竖屏上下张合体 ${navRect.width}×${navRect.height}`);
            h.assert(capsuleStyle.backgroundColor !== "rgba(0, 0, 0, 0)", "胶囊宿主无背景");
            h.assert(capsuleStyle.overflow === "hidden", "胶囊宿主未裁切段");

            const commandSize = t("shell.phone.command.size");
            const phoneCommands = app.state.toolbar.phoneCommands.map((item) => item.command);
            h.assert(phoneCommands.length === 3, `竖屏可选命令 ${phoneCommands.length} 项`);
            const commandRect = commandCapsule.getBoundingClientRect();
            h.assert(Math.round(commandRect.width) === 3 * commandSize
                && Math.round(commandRect.height) === t("shell.glass.button.size"),
                `竖屏可选命令合体 ${commandRect.width}×${commandRect.height}`);
            const navSegments = [...navCapsule.querySelectorAll(".pv-control-command-button")];
            const commandSegments = [...commandCapsule.querySelectorAll(".pv-control-command-button")];
            h.assert(navSegments.length === 2, `上下张合体段数 ${navSegments.length} ≠ 2`);
            h.assert(commandSegments.length === phoneCommands.length,
                `可选命令合体段数 ${commandSegments.length} ≠ 生效命令 ${phoneCommands.length}（${phoneCommands.join("/")}）`);
            for (const segment of [...navSegments, ...commandSegments]) {
                const rect = segment.getBoundingClientRect();
                h.assert(Math.round(rect.width) === commandSize && Math.round(rect.height) === t("shell.glass.button.size"),
                    `合体段 ${rect.width}×${rect.height}`);
                h.assert(getComputedStyle(segment).backgroundColor === "rgba(0, 0, 0, 0)", "合体段自绘底色");
                h.assert(getComputedStyle(segment).borderTopWidth === "0px", "合体段自绘描边");
                h.assert(segment.tabIndex === 0 && segment.getAttribute("aria-label"), "合体段不是独立可聚焦动作按钮");
            }
            // SHELL-08：合体分段状态层按 shell.glass.state.inset 同心内缩并取全圆角。
            const stateInset = t("shell.glass.state.inset");
            for (const segment of [...navSegments, ...commandSegments]) {
                const state = stateLayer(segment);
                h.assert(state.inset.every((value) => Math.abs(value - stateInset) <= 0.5),
                    `竖屏合体段状态层内缩 ${state.inset} ≠ ${stateInset}`);
                h.assert(state.radius >= Math.min(state.width, state.height) / 2, `竖屏合体段状态层圆角 ${state.radius} 不足全圆`);
                h.assert(Math.abs(state.width - (commandSize - stateInset * 2)) <= 0.5
                    && Math.abs(state.height - (commandSize - stateInset * 2)) <= 0.5,
                `竖屏合体段状态层不是正圆：${state.width}×${state.height}`);
            }
            assertGlassRing(h, navCapsule, "手机上下张合体");
            const commandOrder = commandSegments.map((segment) => segment.dataset.command);
            h.deepEqual(commandOrder, phoneCommands, "竖屏可选命令不是从左到右按设置顺序");
            h.assert(commandSegments.every((segment, index) => Math.abs(
                segment.getBoundingClientRect().left - (commandRect.left + index * commandSize)) <= 1),
            "竖屏可选命令段未在胶囊内按序等分");
            h.assert(commandCapsule.getAttribute("role") === "group"
                && commandCapsule.querySelector('[role="tab"], [role="radio"], [role="tablist"], [role="radiogroup"]') === null,
            "可选命令被表达为互斥分段控件");

            // SHELL-08：窗口变窄时命令组保持 shell.phone.command.size 段宽与右侧边距，收缩只发生在评分槽。
            shell.setWindowSize(360, 844);
            await h.tick(120);
            const narrow = app.state.layout.control.slots;
            h.assert(narrow.command.w === 3 * commandSize
                && narrow.command.x + narrow.command.w === 360 - t("shell.phone.edgeMargin"),
            "变窄后命令组宽度或右侧边距改变");
            h.assert(narrow.rating.x + narrow.rating.w === narrow.command.x - t("shell.glass.group.gap"),
                "变窄后评分槽未让到命令组前");
            shell.setWindowSize(390, 844);
            await h.tick(120);

            // SETTINGS-08：清空命令后不留槽位与组距；单项为圆形；三项共用胶囊。
            app.updateSettings({ hotkeys: checkedAll(false) });
            await h.tick(120);
            h.assert(app.state.layout.control.slots.command === undefined, "清空命令后仍留槽位");
            h.assert(h.dom(".pv-control-capsule.is-command").hidden, "清空命令后胶囊仍可见");
            const clearedRating = app.state.layout.control.slots.rating;
            h.assert(clearedRating.w > slots.rating.w, "清空命令后评分未吸收让出的宽度");
            app.toggleNavigation();
            app.updateSettings({ showRating: false });
            await h.tick(120);
            h.assert(app.state.layout.panes.bottomRow === null, "底行无内容时仍预留按钮行");
            h.assert(Object.keys(app.state.layout.control.slots).length === 0, "底行无内容时仍留槽位");
            const emptyFit = app.state.layout.panes.fitRect;
            h.assert(emptyFit.y + emptyFit.h > layout.panes.fitRect.y + layout.panes.fitRect.h,
                "底行无内容时适应区未向下延伸");
            app.toggleNavigation();
            app.updateSettings({ showRating: true });
            await h.tick(120);
            app.updateSettings({ hotkeys: originalHotkeys.map((row) => (
                row.command === "Exchange" ? { ...row, display: true } : { ...row, display: false }
            )) });
            await h.tick(120);
            // SHELL-08：仅一项可选命令时用独立整圆玻璃按钮，合体胶囊隐藏。
            const singleCapsule = h.dom(".pv-control-capsule.is-command");
            h.assert(singleCapsule.hidden, "单项命令仍使用合体胶囊");
            const singleButton = h.dom('.pv-control-command-button[data-command="Exchange"]');
            h.assert(!singleButton.hidden && singleButton.parentElement === h.dom(".pv-control-phone"),
                "单项命令未成为独立浮层按钮");
            h.assert(singleButton.classList.contains("pv-glass")
                && !singleButton.classList.contains("is-capsule-segment"), "单项命令未取独立玻璃圆按钮");
            const single = singleButton.getBoundingClientRect();
            h.assert(Math.round(single.width) === commandSize && Math.round(single.height) === commandSize,
                `单项命令未成圆形 ${single.width}×${single.height}`);
            const singleState = stateLayer(singleButton);
            h.assert(singleState.inset.every((value) => Math.abs(value) <= 0.5),
                `单项命令状态层未铺满：${singleState.inset}`);
            h.assert(getComputedStyle(singleButton, "::after").borderTopLeftRadius === "50%"
                && Math.abs(singleState.width - commandSize) <= 0.5
                && Math.abs(singleState.height - commandSize) <= 0.5,
            `单项命令状态层不是整圆：${getComputedStyle(singleButton, "::after").borderTopLeftRadius}/${singleState.width}`);
            assertGlassRing(h, singleButton, "单项命令");
            app.updateSettings({ hotkeys: checkedAll(true) });
            await h.tick(120);

            // SETTINGS-08：组合开关关闭时独立上下张进入可选命令组，合体本身消失。
            app.toggleNavigation();
            await h.tick(120);
            h.assert(h.dom(".pv-control-capsule.is-nav").hidden, "关闭组合式上下张后合体仍可见");
            h.assert(app.state.layout.control.slots.previous === undefined, "关闭组合式上下张后仍留槽位");
            const offCommands = app.state.toolbar.phoneCommands.map((item) => item.command);
            h.assert(offCommands.includes("Previous") && offCommands.includes("Next"),
                "组合开关关闭后独立上下张未进入命令组");
            h.assert(offCommands.indexOf("Previous") < offCommands.indexOf("Next"),
                "独立上下张未保持目录顺序");
            app.toggleNavigation();
            await h.tick(120);

            app.toggleFilmbar();
            await h.tick(80);
            h.assert(app.state.layout.filter.entry !== null, "关闭胶片栏把筛选入口一起隐藏了");
            const entryRect = h.dom(".pv-filter-entry").getBoundingClientRect();
            h.assert(Math.round(entryRect.width) === t("shell.glass.button.size")
                && Math.round(entryRect.height) === t("shell.glass.button.size"),
                `关闭胶片栏后筛选入口 DOM ${entryRect.width}×${entryRect.height}`);
            h.assert(app.state.layout.control.slots.previous, "关闭胶片栏后上下张被误隐藏");
            h.assert(!h.dom(".pv-control-capsule.is-nav").hidden, "关闭胶片栏后上下张合体被误隐藏");
            app.toggleFilmbar();
            await h.tick(80);

            app.toggleControlbar();
            await h.tick(80);
            h.assert(app.state.layout.control.slots === undefined || app.state.layout.control.slots.rating === undefined,
                "关闭控制栏后底部行仍占槽");
            h.assert(h.dom(".pv-control-capsule.is-nav").hidden
                && h.dom(".pv-control-capsule.is-command").hidden,
                "关闭控制栏后竖屏合体仍残留");
            app.toggleControlbar();
            app.toggleExif();
            await h.tick(80);
            h.assert(app.state.layout.exif.visible === false, "EXIF 开关没有收起 EXIF 块");
            h.assert(app.state.layout.filter.entry !== null, "EXIF 开关误隐藏筛选入口");
            app.toggleExif();
            await h.tick(80);
            app.updateSettings({ hotkeys: originalHotkeys });
            shell.setSafeArea(null);
        },
    },
    {
        id: "SHELL-09",
        title: "手机横屏：刘海侧列/主图/分析/控制列，可选命令竖排与镜像",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const originalHotkeys = app.settings.hotkeys.map((row) => ({ ...row }));
            app.updateSettings({
                layoutMode: "phone",
                hotkeys: originalHotkeys.map((row) => ({ ...row, display: true })),
            });
            if (!app.state.panes.analysis) app.toggleAnalysis();
            shell.setSafeArea({ top: 0, right: 0, bottom: 0, left: 59 });
            shell.setWindowSize(844, 390);
            await h.tick(120);
            const layout = app.state.layout;
            h.assert(layout.orientation === "landscape", "横屏排布未生效");
            h.assert(layout.panes.sideColumn.w >= layout.safe.notchInset + t("shell.phone.rowInset") + layout.film.cardCross,
                "刘海侧列宽未容纳安全区与卡片");
            h.assert(layout.filter.composite.w === 2 * t("shell.glass.button.size")
                && layout.filter.entry.w === t("shell.glass.button.size"), "横屏筛选不是两段合体");
            h.assert(layout.filter.toggle === null, "手机横屏出现 AI 相似开关");
            h.assert(layout.nav.visible === true, "横屏上下张缺失");
            h.assert(layout.panes.analysisPane.w > 0 && layout.panes.controlPane.w > 0, "分析/控制列缺失");
            const slots = layout.control.slots;
            h.assert(slots.exif && slots.rating && slots.command, "横屏控制列缺少 EXIF、评分或命令槽");
            h.assert(slots.exif.w === t("shell.glass.button.size"), "无衬底 EXIF 容器宽不是 shell.glass.button.size");
            h.assert(Math.abs(slots.exif.x + slots.exif.w / 2
                - (slots.command.x + t("shell.phone.command.size") / 2)) <= 0.01,
            "无衬底 EXIF 容器未与命令列同轴");
            h.assert(layout.panes.controlPane.w === t("shell.glass.button.size") + t("shell.phone.rowInset"),
                `横屏控制列宽 ${layout.panes.controlPane.w}`);
            h.assert(slots.commandSegments.map((segment) => segment.w)
                .every((width) => width === t("shell.glass.button.size")), "横屏命令段宽不是 shell.glass.button.size");
            const phoneCommands = app.state.toolbar.phoneCommands.map((item) => item.command);
            h.assert(phoneCommands.length === 3, `横屏可选命令 ${phoneCommands.length} 项`);
            h.assert(slots.command.h === 3 * t("shell.phone.command.size"), `横屏命令胶囊高 ${slots.command.h}`);
            const exifRect = h.dom(".pv-control-exif-block").getBoundingClientRect();
            const firstButton = h.dom(`.pv-control-command-button[data-command="${phoneCommands[0]}"]`);
            const firstRect = firstButton.getBoundingClientRect();
            h.assert(Math.abs(exifRect.width - t("shell.glass.button.size")) <= 1, `横屏 EXIF DOM 宽 ${exifRect.width}`);
            h.assert(Math.abs((exifRect.left + exifRect.width / 2) - (firstRect.left + firstRect.width / 2)) <= 1,
                "横屏 EXIF DOM 未与命令按钮同轴");
            const landNav = h.dom(".pv-control-capsule.is-nav");
            const landCommand = h.dom(".pv-control-capsule.is-command");
            const landNavRect = landNav.getBoundingClientRect();
            const landCommandRect = landCommand.getBoundingClientRect();
            h.assert(Math.round(landNavRect.width) === 2 * t("shell.glass.button.size")
                && Math.round(landNavRect.height) === t("shell.glass.button.size"),
                `横屏上下张合体 ${landNavRect.width}×${landNavRect.height}`);
            h.assert(Math.round(landCommandRect.width) === t("shell.glass.button.size")
                && Math.round(landCommandRect.height) === 3 * t("shell.phone.command.size"),
            `横屏命令合体 ${landCommandRect.width}×${landCommandRect.height}`);
            const landSegments = [...landCommand.querySelectorAll(".pv-control-command-button")];
            h.assert(landSegments.length === phoneCommands.length, "横屏命令段数与生效命令不符");
            for (const segment of landSegments) {
                const rect = segment.getBoundingClientRect();
                h.assert(Math.round(rect.width) === t("shell.glass.button.size")
                    && Math.round(rect.height) === t("shell.glass.button.size"),
                    `横屏命令段 ${rect.width}×${rect.height}`);
                h.assert(segment.tabIndex === 0 && segment.getAttribute("aria-label"), "横屏命令段不是独立可聚焦动作按钮");
            }
            // SHELL-09：竖排合体段状态层同样按 shell.glass.state.inset 同心内缩 + 全圆角。
            const verticalInset = t("shell.glass.state.inset");
            for (const segment of landSegments) {
                const state = stateLayer(segment);
                h.assert(state.inset.every((value) => Math.abs(value - verticalInset) <= 0.5),
                    `横屏命令段状态层内缩 ${state.inset} ≠ ${verticalInset}`);
                h.assert(state.radius >= Math.min(state.width, state.height) / 2, `横屏命令段状态层圆角 ${state.radius} 不足全圆`);
                h.assert(Math.abs(state.width - (t("shell.glass.button.size") - verticalInset * 2)) <= 0.5
                    && Math.abs(state.height - (t("shell.glass.button.size") - verticalInset * 2)) <= 0.5,
                `横屏命令段状态层不是正圆：${state.width}×${state.height}`);
            }
            const landNavSegments = [...landNav.querySelectorAll(".pv-control-command-button")];
            h.assert(landNavSegments.length === 2, "横屏上下张合体段数不符");
            for (const segment of landNavSegments) {
                const state = stateLayer(segment);
                h.assert(state.inset.every((value) => Math.abs(value - verticalInset) <= 0.5)
                    && state.radius >= Math.min(state.width, state.height) / 2
                    && Math.abs(state.width - (t("shell.glass.button.size") - verticalInset * 2)) <= 0.5,
                `横屏上下张段状态层 "${state.inset}"/${state.radius}/${state.width}`);
            }
            assertGlassRing(h, landCommand, "手机横屏命令合体");
            h.deepEqual(landSegments.map((segment) => segment.dataset.command), phoneCommands,
                "横屏可选命令不是从上到下按设置顺序");
            h.assert(landSegments.every((segment, index) => Math.abs(
                segment.getBoundingClientRect().top - (landCommandRect.top + index * t("shell.glass.button.size"))) <= 1),
            "横屏命令段未在胶囊内自上下等分");
            h.assert(landCommand.getAttribute("role") === "group"
                && landCommand.querySelector('[role="tab"], [role="radio"], [role="tablist"], [role="radiogroup"]') === null,
            "横屏可选命令被表达为互斥分段控件");

            // 长度缩短时先保住评分紧凑态最短长度，命令组不压缩、不重叠。
            shell.setWindowSize(844, 250);
            await h.tick(120);
            const short = app.state.layout.control.slots;
            h.assert(short.rating.h >= t("rating.compact.minLength"), `短高度评分 ${short.rating.h}`);
            h.assert(short.rating.y + short.rating.h <= short.command.y, "短高度评分与命令组重叠");
            shell.setWindowSize(844, 390);
            await h.tick(120);

            app.selectCard(app.state.cards[5].photo.id);
            await h.tick(80);

            app.toggleControlbar();
            await h.tick(100);
            h.assert(app.state.panes.control === false, "未关闭控制栏");
            h.assert(app.state.layout.nav.visible === true, "关闭控制栏把横屏上下张一起隐藏了");
            h.assert(h.dom(".pv-control-capsule.is-command").hidden, "关闭控制栏后命令合体仍可见");
            const prev = h.dom('.pv-control-command-button[data-command="Previous"]');
            h.assert(prev && !prev.hidden, "横屏上下张 DOM 仍被隐藏");
            const prevRect = prev.getBoundingClientRect();
            h.assert(Math.round(prevRect.width) === t("shell.glass.button.size"),
                `横屏上下张 DOM 宽 ${prevRect.width}`);
            h.assert(!h.dom(".pv-control-capsule.is-nav").hidden, "关闭控制栏后上下张合体被误隐藏");
            const displayed = app.state.displayedId;
            h.click(prev);
            await h.tick(100);
            h.assert(app.state.displayedId !== displayed,
                `关闭控制栏后横屏上下张不可点：${displayed} -> ${app.state.displayedId}（disabled ${prev.disabled}, cmd ${prev.dataset.command}, rect ${prevRect.left},${prevRect.top}）`);
            app.toggleControlbar();
            await h.tick(80);
            h.assert(!h.dom(".pv-control-capsule.is-command").hidden, "重新显示控制栏后命令合体未恢复");

            // SETTINGS-08：组合开关关闭时独立上下张进入竖排命令组，刘海侧合体消失。
            app.toggleNavigation();
            await h.tick(120);
            h.assert(h.dom(".pv-control-capsule.is-nav").hidden, "关闭组合式上下张后横屏合体仍残留");
            const offCommands = app.state.toolbar.phoneCommands.map((item) => item.command);
            h.assert(offCommands.includes("Previous") && offCommands.includes("Next"),
                "横屏组合开关关闭后独立上下张未进入命令组");
            h.assert(offCommands.indexOf("Previous") < offCommands.indexOf("Next"),
                "横屏独立上下张未保持目录顺序");
            h.assert(Math.round(h.dom(".pv-control-capsule.is-command").getBoundingClientRect().height)
                === 3 * t("shell.phone.command.size"), "横屏命令组三项高度不符");
            app.toggleNavigation();
            await h.tick(120);

            app.toggleFilmbar();
            await h.tick(100);
            h.assert(h.dom(".pv-control-capsule.is-nav").hidden, "横屏关闭胶片栏后上下张合体仍残留");
            h.assert(!h.dom(".pv-control-capsule.is-command").hidden, "横屏关闭胶片栏后命令合体被误隐藏");
            app.toggleFilmbar();
            await h.tick(100);

            shell.setSafeArea({ top: 0, right: 59, bottom: 0, left: 0 });
            await h.tick(100);
            const mirrored = app.state.layout;
            h.assert(mirrored.panes.sideColumn.x === 844 - mirrored.panes.sideColumn.w, "刘海在右时侧列未镜像");
            h.assert(mirrored.panes.controlPane.x === 0, "刘海在右时控制列未镜像到左侧");
            h.assert(mirrored.control.slots.command.x === t("shell.phone.rowInset"), `镜像命令列 x ${mirrored.control.slots.command.x}`);
            h.assert(mirrored.control.slots.exif.x === t("shell.phone.rowInset"), `镜像 EXIF x ${mirrored.control.slots.exif.x}`);
            h.assert(Math.abs(mirrored.control.slots.exif.x + mirrored.control.slots.exif.w / 2
                - (mirrored.control.slots.command.x + t("shell.phone.command.size") / 2)) <= 0.01,
            "镜像后 EXIF 容器未与命令列同轴");
            const windowRect = h.dom(".pv-window").getBoundingClientRect();
            const filterRect = h.dom(".pv-filter-entry").getBoundingClientRect();
            const ratingRect = h.dom(".pv-control-rating").getBoundingClientRect();
            h.assert(Math.abs(filterRect.left - windowRect.left - mirrored.filter.entry.x) <= 1,
                `镜像筛选 DOM x ${filterRect.left - windowRect.left} ≠ ${mirrored.filter.entry.x}`);
            h.assert(Math.abs(ratingRect.left - windowRect.left - mirrored.control.slots.rating.visual.x) <= 1,
                `镜像控制内容未落在布局槽位 x：${ratingRect.left - windowRect.left} ≠ ${mirrored.control.slots.rating.visual.x}`);
            app.updateSettings({ hotkeys: originalHotkeys });
            shell.setSafeArea(null);
        },
    },
    {
        id: "SHELL-10/12",
        title: "栏位背景出现条件、唯一外边界、工具区接缝与透明边栏避让",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            app.updateSettings({ layoutMode: "auto" });
            shell.setSafeArea(null);
            shell.setWindowSize(1200, 850);
            await h.tick(100);
            const wide = app.state.layout;
            h.assert(wide.materials.some((entry) => entry.kind === "file"), "宽形态文件栏缺少材质宿主");
            h.assert(wide.dividers.filter((entry) => entry.kind === "tool").length === 1, "工具区不是唯一外边界");
            h.assert(wide.panes.fitRect.x === t("shell.filebar.content.width") + 1, "适应区未让到文件栏缘");
            const substrate = h.dom(".pv-substrate");
            const substrateStyle = getComputedStyle(substrate);
            h.assert(substrate && substrateStyle.backdropFilter !== "none", "栏底缺少 backdrop-filter");
            h.assert(colorMatches(substrateStyle.backgroundColor, t("color.bar.overlay"), t("shell.bar.overlay.opacity")),
                `栏底色层 ${substrateStyle.backgroundColor}`);
            h.assert(!substrateStyle.backdropFilter.includes("saturate"), "栏底使用了自创饱和度增强");
            h.assert(substrateStyle.boxShadow === "none", "栏底使用了自创高光/内阴影");

            app.updateSettings({ layoutMode: "phone" });
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            h.assert(app.state.layout.materials.some((entry) => entry.kind === "bottom"), "竖屏胶片栏缺少底部材质");
            h.assert(!app.state.layout.materials.some((entry) => entry.kind === "top"), "无分析栏时顶部行仍有背景");
            app.toggleAnalysis();
            await h.tick(100);
            h.assert(app.state.layout.materials.some((entry) => entry.kind === "top"), "显示分析栏后顶部带仍无背景");
            h.assert(app.state.layout.panes.fitRect.y >= app.state.layout.panes.analysisPane.y
                + app.state.layout.panes.analysisPane.h, "适应区未避开分析栏");
            app.toggleAnalysis();
            app.toggleFilmbar();
            await h.tick(100);
            h.assert(!app.state.layout.materials.some((entry) => entry.kind === "bottom"), "关闭胶片栏后底部栏仍有背景");
            app.toggleFilmbar();
            await h.tick(80);
            shell.setSafeArea(null);
        },
    },
    {
        id: "SHELL-04",
        title: "栏位显隐与相似开关持久化，排序筛选不持久化",
        async run(shell, h) {
            const { app } = shell;
            await h.openMainMenu();
            h.click(h.menuItem("film"));
            await h.tick(80);
            h.assert(localStorage.getItem("PhotoViewer.Native.ShowFilm") === "false", "文件栏显隐未写入偏好");
            await h.openMainMenu();
            h.click(h.menuItem("film"));
            await h.tick(80);
            h.assert(localStorage.getItem("PhotoViewer.Native.ShowFilm") === "true", "文件栏显隐恢复未写入偏好");

            if (app.capabilities.similarity) {
                h.click(h.dom(".pv-filter-toggle"));
                await h.until(() => localStorage.getItem("PhotoViewer.Native.SimilarityPanelExpanded") === "true", 2000);
                h.click(h.dom(".pv-filter-toggle"));
                await h.tick(80);
                h.assert(localStorage.getItem("PhotoViewer.Native.SimilarityPanelExpanded") === "false", "相似开关未持久化");
            } else {
                // EDITION-02/06：标准版没有相似开关，隐藏值不因主屏操作被改写。
                h.assert(document.querySelector(".pv-filter-toggle") === null, "标准版仍创建相似开关");
                const stored = localStorage.getItem("PhotoViewer.Native.SimilarityPanelExpanded");
                h.assert(stored === null || (stored === "true") === app.settings.similarityPanelExpanded,
                    "标准版改写了已存相似展开态");
            }

            await h.openFilter("sort");
            h.click(h.menuItem("size"));
            await h.tick(80);
            h.assert(h.menu() !== null, "选中后筛选菜单被关闭");
            const settings = JSON.parse(localStorage.getItem("PhotoViewer.Settings") ?? "{}");
            h.assert(!("sortKey" in settings) && !("ratingFilter" in settings) && !("ratingFilters" in settings)
                && !("similarityPanelExpanded" in settings),
                "排序/筛选/视图状态被写入设置");
            h.assert(app.state.sortKey === "size", "排序未应用");
            h.key("Escape");
            await h.tick(40);
        },
    },
    {
        id: "SHELL-06",
        title: "图标字形只出现在 aria-hidden 文本中，纯字形控件由 aria-label 命名",
        async run(shell, h) {
            const { app } = shell;
            const windowEl = h.dom(".pv-window");

            function isPrivateUse(code) {
                return (code >= 0xE000 && code <= 0xF8FF) || code >= 0xF0000;
            }

            function privateUseOf(text) {
                for (const character of String(text ?? "")) {
                    if (isPrivateUse(character.codePointAt(0))) return character;
                }
                return null;
            }

            // 可读文本：跳过 aria-hidden 子树的文本内容。
            function readableText(node) {
                let text = "";
                for (const child of node.childNodes) {
                    if (child.nodeType === Node.TEXT_NODE) text += child.nodeValue;
                    else if (child.nodeType === Node.ELEMENT_NODE && child.getAttribute("aria-hidden") !== "true") {
                        text += readableText(child);
                    }
                }
                return text.trim();
            }

            function scan() {
                const offenders = [];
                let glyphs = 0;
                const walker = document.createTreeWalker(windowEl, NodeFilter.SHOW_TEXT);
                for (let node = walker.nextNode(); node; node = walker.nextNode()) {
                    const character = privateUseOf(node.nodeValue);
                    if (!character) continue;
                    glyphs += 1;
                    // 字形必须单独落在 aria-hidden 的 span 里，不与可读文字混排。
                    const holder = node.parentElement?.closest('span[aria-hidden="true"]');
                    const alone = holder && [...holder.textContent].every((entry) => isPrivateUse(entry.codePointAt(0)));
                    if (!alone) {
                        offenders.push(`「${character}」@ ${node.parentElement?.className || node.parentElement?.tagName}`);
                    }
                }
                // 纯字形按钮：去掉 aria-hidden 子树后没有文字时，名称必须由 aria-label 提供。
                for (const button of windowEl.querySelectorAll("button")) {
                    if (!button.querySelector(".pv-icon")) continue;
                    if (readableText(button)) continue;
                    if (button.getAttribute("aria-label") || button.getAttribute("aria-labelledby")) continue;
                    offenders.push(`按钮无名称 @ ${button.className}`);
                }
                return { offenders, glyphs };
            }

            let result = scan();
            h.assert(result.glyphs > 0, "主屏没有图标字形，检查无效");
            h.assert(result.offenders.length === 0, `字形进入可读文本：${result.offenders.slice(0, 4).join("；")}`);

            // 菜单勾选字形只在菜单打开时存在。
            await h.openMainMenu();
            result = scan();
            h.assert(result.offenders.length === 0, `菜单字形进入可读文本：${result.offenders.slice(0, 4).join("；")}`);
            h.key("Escape");
            await h.tick(20);

            // 相似面板复用卡片组件；AI 版打开一次确认列表态也满足同一条约束。
            if (app.capabilities.similarity) {
                app.setSimilarityExpanded(true);
                await h.tick(160);
                result = scan();
                h.assert(result.offenders.length === 0, `相似面板字形进入可读文本：${result.offenders.slice(0, 4).join("；")}`);
                app.setSimilarityExpanded(false);
                await h.tick(40);
            } else {
                h.assert(document.querySelector(".pv-sim") === null, "标准版仍创建相似面板");
            }
        },
    },
    {
        id: "TOOLBAR-05b",
        title: "横排 EXIF 按栏底分态叠色、竖排无衬底与 toolbar.exif.value.fontWeight 值字重；宽形态随控制文档滚动，手机竖屏留在全窗层",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            // TOOLBAR-05/10：横排 EXIF 落在栏底之上时只叠浅色层，不重复模糊，也不套交互玻璃亮描边。
            app.setLayoutModeOverride("row");
            shell.setWindowSize(1200, 850);
            await h.tick(120);
            const embedded = h.dom(".pv-control-exif-block");
            h.assert(embedded.classList.contains("is-embedded"), "横排 EXIF 未使用栏底叠色面");
            h.assert(!embedded.classList.contains("pv-glass"), "横排 EXIF 误挂交互玻璃材质");
            const embeddedStyle = getComputedStyle(embedded);
            h.assert(colorMatches(embeddedStyle.backgroundColor, t("color.toolbar.exif.overlay")),
                `横排 EXIF 背景色 ${embeddedStyle.backgroundColor}`);
            h.assert(embeddedStyle.backdropFilter === "none",
                `横排 EXIF 重复叠加模糊 ${embeddedStyle.backdropFilter}`);
            h.assert(embeddedStyle.borderTopWidth === "0px",
                `横排 EXIF 出现边框 ${embeddedStyle.borderTopWidth}`);
            h.assert(embeddedStyle.borderTopLeftRadius === `${t("toolbar.exif.cornerRadius")}px`,
                `横排 EXIF 圆角 ${embeddedStyle.borderTopLeftRadius}`);
            const embeddedRing = ringStyle(embedded);
            h.assert(embeddedRing.content === "none" || embeddedRing.content === "normal",
                `横排 EXIF 误画方向性亮描边：${embeddedRing.content}`);
            // TOOLBAR-05：Web 平台覆盖后的 toolbar.exif.value.fontWeight 注入 CSS 变量。
            const exifValue = h.dom(".pv-control-exif-value");
            h.assert(getComputedStyle(exifValue).fontWeight === String(t("toolbar.exif.value.fontWeight")),
                `EXIF 值字重 ${getComputedStyle(exifValue).fontWeight} ≠ ${t("toolbar.exif.value.fontWeight")}`);
            h.assert(getComputedStyle(document.documentElement)
                .getPropertyValue("--pv-toolbar-exif-value-fontWeight").trim() === String(t("toolbar.exif.value.fontWeight")),
            "平台覆盖令牌未注入 CSS 变量");

            app.setLayoutModeOverride("col");
            shell.setWindowSize(700, 300);
            await h.tick(120);
            const block = h.dom(".pv-control-exif-block");
            h.assert(block && block.closest(".pv-control-document"), "宽形态 EXIF 不在控制文档内");
            h.assert(block.closest(".pv-exif-layer") === null, "宽形态 EXIF 仍在全窗层");
            h.assert(block.classList.contains("is-bare"), "宽形态竖排 EXIF 不是无衬底变体");
            const before = block.getBoundingClientRect().top;
            const scroll = h.dom(".pv-control-scroll");
            h.assert(scroll.scrollHeight > scroll.clientHeight, "控制文档未溢出，无法验证滚动");
            scroll.scrollTop = 20;
            await h.tick(40);
            const moved = before - block.getBoundingClientRect().top;
            h.assert(Math.abs(moved - 20) <= 1, `EXIF 未随控制文档滚动：位移 ${moved}`);
            const indicator = h.dom(".pv-control-indicator");
            h.assert(indicator.hidden === false, "控制栏溢出时未显示滚动指示");
            const indicatorStyle = getComputedStyle(indicator);
            h.assert(parseFloat(indicatorStyle.width) === t("scrollbar.thickness"),
                `滚动指示粗细 ${indicatorStyle.width}`);
            h.assert(indicatorStyle.borderTopLeftRadius === `${t("scrollbar.radius")}px`,
                `滚动指示圆角 ${indicatorStyle.borderTopLeftRadius}`);
            h.assert(parseFloat(indicatorStyle.height) >= t("scrollbar.thumb.minLength"),
                `滚动滑块短于 ${t("scrollbar.thumb.minLength")}：${indicatorStyle.height}`);
            h.assert(colorMatches(indicatorStyle.backgroundColor, t("color.scrollbar.thumb")),
                `滚动滑块常态色 ${indicatorStyle.backgroundColor}`);
            const indicatorHover = computedState(indicator, ".pv-control-indicator:hover");
            h.assert(indicatorHover !== null && colorMatches(indicatorHover.backgroundColor, t("color.scrollbar.hover")),
                `滚动滑块悬停色 ${indicatorHover?.backgroundColor}`);
            indicator.classList.add("is-dragging");
            h.assert(colorMatches(getComputedStyle(indicator).backgroundColor, t("color.scrollbar.pressed")),
                `滚动滑块拖动色 ${getComputedStyle(indicator).backgroundColor}`);
            indicator.classList.remove("is-dragging");
            h.assert(Math.abs(parseFloat(indicatorStyle.left)
                - (scroll.clientWidth - t("scrollbar.margin") - t("scrollbar.thickness"))) <= 0.5,
            `滚动指示未贴右缘：${indicatorStyle.left}`);

            app.setLayoutModeOverride("phone");
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(120);
            if (app.state.panes.analysis) {
                app.toggleAnalysis();
                await h.tick(80);
            }
            const topBlock = h.dom(".pv-control-exif-block");
            h.assert(topBlock.closest(".pv-exif-layer"), "手机竖屏顶行 EXIF 未回到全窗层");
            h.assert(topBlock.closest(".pv-control-document") === null, "手机竖屏 EXIF 误入控制文档");
            h.assert(topBlock.classList.contains("is-standalone"), "手机竖屏独立 EXIF 未使用栏底材质");
            const barStyle = getComputedStyle(h.dom(".pv-substrate"));
            const exifStyle = getComputedStyle(topBlock);
            h.assert(exifStyle.backgroundColor === barStyle.backgroundColor,
                `手机竖屏 EXIF 背景色 ${exifStyle.backgroundColor} ≠ 栏底 ${barStyle.backgroundColor}`);
            h.assert(exifStyle.backdropFilter === barStyle.backdropFilter,
                `手机竖屏 EXIF 模糊 ${exifStyle.backdropFilter} ≠ 栏底 ${barStyle.backdropFilter}`);
            h.assert(exifStyle.borderTopWidth === "0px",
                `手机竖屏独立 EXIF 出现边框 ${exifStyle.borderTopWidth}`);
            h.assert(exifStyle.borderTopLeftRadius === `${t("toolbar.exif.compact.cornerRadius")}px`,
                `手机竖屏独立 EXIF 圆角 ${exifStyle.borderTopLeftRadius}`);

            app.toggleAnalysis();
            await h.tick(100);
            const raisedBlock = h.dom(".pv-control-exif-block");
            h.assert(raisedBlock.classList.contains("is-embedded"), "手机竖屏开启分析栏后 EXIF 未切换到栏底叠色面");
            const raisedStyle = getComputedStyle(raisedBlock);
            h.assert(colorMatches(raisedStyle.backgroundColor, t("color.toolbar.exif.overlay")),
                `手机竖屏分析栏开启后 EXIF 背景色 ${raisedStyle.backgroundColor}`);
            h.assert(raisedStyle.backdropFilter === "none",
                `手机竖屏分析栏开启后 EXIF 重复叠加模糊 ${raisedStyle.backdropFilter}`);
            h.assert(raisedStyle.borderTopWidth === "0px",
                `手机竖屏分析栏开启后 EXIF 出现边框 ${raisedStyle.borderTopWidth}`);
            h.assert(raisedStyle.borderTopLeftRadius === `${t("toolbar.exif.compact.cornerRadius")}px`,
                `手机竖屏分析栏开启后 EXIF 圆角 ${raisedStyle.borderTopLeftRadius}`);
            app.toggleAnalysis();
            await h.tick(80);
            shell.setSafeArea(null);
        },
    },
    {
        id: "INPUT-12",
        title: "DOM 焦点顺序沿文件栏→主图→分析→控制，图层用 z-index 叠放",
        async run(shell, h) {
            const windowEl = h.dom(".pv-window");
            const order = [...windowEl.children].map((node) => node.className);
            const indexOf = (name) => order.findIndex((value) => value.split(" ").includes(name));
            const filter = indexOf("pv-filter-layer");
            const file = indexOf("pv-pane-file");
            const photo = indexOf("pv-pane-photo");
            const analysis = indexOf("pv-pane-analysis");
            const control = indexOf("pv-pane-control");
            const exif = indexOf("pv-exif-layer");
            h.assert(filter >= 0 && file >= 0 && photo >= 0 && analysis >= 0 && control >= 0 && exif >= 0,
                `窗口图层缺失：${order.join(" | ")}`);
            h.assert(filter < file && file < photo && photo < analysis && analysis < control && control < exif,
                `DOM 语义顺序不符：${order.join(" | ")}`);
            h.assert(getComputedStyle(h.dom(".pv-pane-photo")).zIndex === "0", "主图未在最底图层");
            h.assert(getComputedStyle(h.dom(".pv-material-layer")).zIndex === "1", "材质层 z-index 不是 1");
            h.assert(getComputedStyle(h.dom(".pv-pane-file")).zIndex === "2", "文件栏 z-index 不是 2");
            h.assert(getComputedStyle(h.dom(".pv-filter-layer")).zIndex === "3", "筛选层 z-index 不是 3");
            h.assert(getComputedStyle(h.dom(".pv-overlay")).zIndex === "4", "覆盖层 z-index 不是 4");
        },
    },
    {
        id: "SHELL-04b",
        title: "开发参数使用会话布局 override，不写持久设置",
        async run(shell, h) {
            const { app } = shell;
            const stored = () => {
                const raw = localStorage.getItem("PhotoViewer.Settings");
                return raw ? JSON.parse(raw) : null;
            };
            const before = stored()?.layoutMode ?? "auto";
            app.setLayoutModeOverride("phone");
            await h.tick(60);
            h.assert(app.settings.layoutMode === "phone", "会话 override 未生效");
            h.assert((stored()?.layoutMode ?? "auto") === before, "开发参数写入了持久布局设置");
            app.setLayoutModeOverride(before);
            await h.tick(60);

            const filmStored = localStorage.getItem("PhotoViewer.Native.ShowFilm");
            app.toggleFilmbar({ persist: false });
            await h.tick(60);
            h.assert(localStorage.getItem("PhotoViewer.Native.ShowFilm") === filmStored, "开发参数写入了胶片栏偏好");
            app.toggleFilmbar({ persist: false });
            await h.tick(60);
            const controlStored = localStorage.getItem("PhotoViewer.Native.ShowControls");
            app.toggleControlbar({ persist: false });
            await h.tick(60);
            h.assert(localStorage.getItem("PhotoViewer.Native.ShowControls") === controlStored, "开发参数写入了控制栏偏好");
            app.toggleControlbar({ persist: false });
            await h.tick(60);
        },
    },
    {
        id: "FILTER-07@mac",
        title: "mac 配置档：列布局 shell.filter.leadingInset 让位、行三枚按钮 / 列单胶囊，其余与默认档一致",
        async run(shell, h) {
            const { app } = shell;
            if (shell.t.profile !== "mac") return;
            const t = (name) => shell.t(name);
            app.setLayoutModeOverride("col");
            shell.setWindowSize(1200, 850);
            await h.tick(100);
            const col = app.state.layout;
            h.assert(col.filter.kind === "capsule", `mac 列布局未回退 filter.control.width 胶囊：${col.filter.kind}`);
            h.assert(col.filter.leadingInset === t("shell.filter.leadingInset"), "mac 列布局未使用 shell.filter.leadingInset 让位");
            h.assert(col.filter.composite.w === t("filter.control.width")
                && col.filter.composite.h === t("shell.glass.button.size"),
                `mac 列胶囊 ${col.filter.composite.w}×${col.filter.composite.h}`);
            h.assert(col.filter.toggle.w === t("filter.toggle.width")
                && col.filter.toggle.h === t("shell.glass.button.size"),
                `mac 列 AI 开关 ${col.filter.toggle.w}×${col.filter.toggle.h}`);
            const colBarHeight = t("shell.filter.leadingInset") + 2 * t("shell.glass.button.size")
                + t("shell.glass.group.gap") + t("filter.margin");
            h.assert(col.filter.bar.h === colBarHeight, `mac 列筛选带高 ${col.filter.bar.h} ≠ ${colBarHeight}`);
            h.assert(col.exif.variant === "bare", "mac 列布局 EXIF 仍有衬底");
            h.assert(col.exif.frame.w === t("shell.glass.button.size"), `mac 纵向 EXIF 容器宽 ${col.exif.frame.w}`);
            h.assert(col.control.paneCross === t("shell.glass.button.size") + 2 * t("toolbar.padding"),
                `mac 控制列宽 ${col.control.paneCross}`);
            const windowRect = h.dom(".pv-window").getBoundingClientRect();
            const capsule = h.dom(".pv-filter-entry");
            const capsuleRect = capsule.getBoundingClientRect();
            h.assert(!capsule.hidden && Math.round(capsuleRect.width) === t("filter.control.width")
                && Math.round(capsuleRect.height) === t("shell.glass.button.size"),
                `mac 列胶囊 DOM ${capsuleRect.width}×${capsuleRect.height}`);
            const exifBlock = h.dom(".pv-control-exif-block");
            h.assert(exifBlock.classList.contains("is-bare") && !exifBlock.classList.contains("is-block"),
                "mac EXIF 未使用无衬底变体");

            app.setLayoutModeOverride("row");
            await h.tick(120);
            const rowLayout = app.state.layout;
            const rowHeight = t("filter.row.height");
            h.assert(rowLayout.filter.kind === "segments", "mac 行布局三枚按钮缺失");
            h.assert(rowLayout.filter.bar.h === rowHeight + t("filter.margin"),
                `mac 行筛选带高 ${rowLayout.filter.bar.h}`);
            h.assert(rowLayout.film.scroll.y === rowLayout.filter.bar.h,
                `mac 行胶片带 y ${rowLayout.film.scroll.y}`);
            h.assert(rowLayout.filter.toggle.h === rowHeight, "mac 行 AI 开关不是 filter.row.height 高");
            const sort = h.domAll(".pv-popup.is-segment")[0];
            const sortRect = sort.getBoundingClientRect();
            h.assert(Math.round(sortRect.width) === rowLayout.filter.controls.sort.w
                && Math.round(sortRect.height) === rowHeight,
                `mac 排序控件 DOM ${sortRect.width}×${sortRect.height}`);
            h.assert(new Set([
                rowLayout.filter.controls.sort.w,
                rowLayout.filter.controls.order.w,
                rowLayout.filter.controls.rating.w,
            ]).size > 1, "mac 行三枚按钮仍为等宽拉伸");
            h.assert(Math.abs((sortRect.left - windowRect.left) - rowLayout.filter.controls.sort.x) <= 1,
                `mac 排序控件 DOM x ${sortRect.left - windowRect.left} ≠ 布局 ${rowLayout.filter.controls.sort.x}`);

            shell.setWindowSize(360, 800);
            await h.tick(100);
            h.assert(app.state.layout.filter.kind === "capsule", "mac 窄宽度未回退单胶囊");
            const fallback = h.dom(".pv-filter-entry");
            h.assert(!fallback.hidden && Math.round(fallback.getBoundingClientRect().height) === rowHeight,
                `mac 行单胶囊 DOM 高 ${fallback.getBoundingClientRect().height}`);
            h.assert(Math.round(fallback.getBoundingClientRect().width)
                === Math.round(app.state.layout.filter.entry.w), "mac 行单胶囊宽不是内容自适应");
            h.assert(getComputedStyle(fallback.querySelector(".pv-filter-stack")).flexDirection === "row",
                "mac 行单胶囊不是单行布局");
            h.assert(h.domAll(".pv-popup.is-segment").every((node) => node.hidden), "mac 单胶囊下三枚按钮仍可见");
        },
    },
    {
        id: "SHELL-02@mac",
        title: "默认档与 mac 档的几何差异只在窗口装饰相关节点",
        async run(shell, h) {
            if (shell.t.profile !== "mac") return;
            const t = (name) => shell.t(name);
            const web = createTokens("web");
            const macTokens = createTokens("mac");
            const scene = {
                width: 1200,
                height: 850,
                safeArea: { top: 0, right: 0, bottom: 0, left: 0 },
                showFilmbar: true,
                showControlbar: true,
                showAnalysis: false,
                showSimilarity: true,
                similarityExpanded: false,
                similarityItemCount: 0,
                photoCount: 12,
                filterSegmentWidths: [90, 90, 90],
                exifCount: 4,
                showRating: true,
                commandCount: 6,
                analysisTileCount: 6,
                hasPhoto: true,
            };
            const webLayout = (layoutMode) => computeLayout({ ...scene, layoutMode },
                { t: web, profile: "web", measureText: approximateTextWidth });
            const macLayout = (layoutMode) => computeLayout({ ...scene, layoutMode },
                { t: macTokens, profile: "mac", measureText: approximateTextWidth });

            const row = webLayout("row");
            const macRow = macLayout("row");
            h.deepEqual(Object.keys(macRow.nodes).sort(), Object.keys(row.nodes).sort(), "行布局节点集合不同");
            const rowDiff = Object.keys(row.nodes).filter((name) => JSON.stringify(row.nodes[name]) !== JSON.stringify(macRow.nodes[name]));
            h.deepEqual(rowDiff, [], "行布局在窗口装饰之外出现几何差异");
            h.assert(row.overlays.dragzone === null && macRow.overlays.dragzone !== null, "行布局缺少 mac 拖动区导出");

            const col = webLayout("col");
            const macCol = macLayout("col");
            const decoration = /^(filter\.|filmstrip|card|exif\.)/;
            const colDiff = Object.keys({ ...col.nodes, ...macCol.nodes })
                .filter((name) => JSON.stringify(col.nodes[name]) !== JSON.stringify(macCol.nodes[name]))
                .filter((name) => !decoration.test(name));
            h.deepEqual(colDiff, [], "列布局在筛选让位与窗口装饰之外出现几何差异");
            h.deepEqual(macCol.nodes["root.fitRect"], col.nodes["root.fitRect"], "mac 档改变了主图适应区");
            h.deepEqual(macCol.nodes["root.controlPane"], col.nodes["root.controlPane"], "mac 档改变了控制栏列宽");
            h.deepEqual(macCol.control.groups, col.control.groups, "mac 档改变了控制栏分组几何");
            h.deepEqual(macCol.exif.frame, col.exif.frame, "mac 档改变了 EXIF 几何");
            h.assert(col.filter.leadingInset === t("filter.margin"), "默认档列布局未从外边距起排");
            h.assert(macCol.filter.leadingInset === t("shell.filter.leadingInset"), "mac 列布局未取 shell.filter.leadingInset 让位");
            h.assert(macCol.filter.leadingInset - col.filter.leadingInset
                === t("shell.filter.leadingInset") - t("filter.margin"), "让位差值不是标题栏高");
            h.assert(col.overlays.dragzone === null && macCol.overlays.dragzone?.height === t("shell.titlebar.height"),
                "mac 列布局拖动区未取标题栏高");
        },
    },
    {
        id: "RATING-04",
        title: "冲突三角打开来源浮窗：几何、方向、整组写入与关闭条件",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const popup = () => document.querySelector(".pv-rating-sources");
            const entries = () => [...document.querySelectorAll(".pv-rating-source")];
            const sourceSignature = (card) => ratingSources(card)
                .map((source) => `${source.kind}:${source.state}:${source.value}`);
            const fileState = (card) => [card.photo, ...card.companions].map((file) => ({
                file,
                rating: file.rating,
                ratingState: file.ratingState,
                sidecar: file.sidecar,
                sidecarRating: file.sidecar?.rating,
                sidecarState: file.sidecar?.state,
            }));
            const restoreFiles = (saved) => {
                for (const item of saved) {
                    item.file.rating = item.rating;
                    item.file.ratingState = item.ratingState;
                    item.file.sidecar = item.sidecar;
                    if (item.sidecar) {
                        item.sidecar.rating = item.sidecarRating;
                        item.sidecar.state = item.sidecarState;
                    }
                }
            };
            const popupRect = () => popup().getBoundingClientRect();

            // 其他检查可能留下尚未完成的整组写入；先等它们落盘，避免目标在用例中途解除冲突。
            await h.tick(700);
            // 冲突组：两个内嵌来源，取值不同；非当前卡片入口不应切主图。
            const cards = app.state.cards;
            const target = cards.find((entry) => hasRatingConflict(entry)
                && ratingSources(entry).length === 2
                && ratingSources(entry).every((source) => source.kind === "embedded" && source.state === "rated"));
            h.assert(target, "harbor 中找不到两来源冲突组");
            // 先把冲突组定位到可见范围，再选相邻卡片为当前项，验证非当前卡片入口。
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            let card = h.cardByPhotoId(target.photo.id);
            let node = h.filmCardByKey(card.key);
            h.assert(node, "冲突卡片未渲染");
            const targetIndex = app.state.cards.findIndex((entry) => entry.key === card.key);
            const baseline = app.state.cards[targetIndex + 1] ?? app.state.cards[targetIndex - 1];
            h.assert(baseline, "冲突组旁没有可用卡片");
            app.selectCard(baseline.photo.id);
            await h.tick(120);
            const zero = node.querySelector('.pv-card-star[data-rating="0"]');
            const warningCode = codepoint("rating.warning").codePointAt(0);
            const displayed = app.state.displayedId;
            h.assert(displayed !== target.photo.id, "基线卡片仍是冲突组自身");
            const sourcesBefore = sourceSignature(card);

            // RATING-04：卡片 0 号保持槽位几何，换 rating.warning + color.star.conflict。
            h.assert(zero.classList.contains("is-conflict"), "卡片 0 号未换成警示三角");
            h.assert(zero.getBoundingClientRect().width === t("film.card.star.size"),
                `卡片 0 号宽度 ${zero.getBoundingClientRect().width}`);
            const cardWarning = zero.querySelector(".pv-card-warning");
            h.assert(cardWarning.textContent.codePointAt(0) === warningCode, "卡片警示三角字形不是 rating.warning");
            h.assert(getComputedStyle(cardWarning).display !== "none", "卡片警示三角未绘制");
            h.assert(colorMatches(getComputedStyle(cardWarning).color, t("color.star.conflict")),
                `卡片警示三角颜色 ${getComputedStyle(cardWarning).color}`);

            // 卡片入口：只打开浮窗，不写值、不切主图。
            h.click(zero);
            await h.tick(80);
            h.assert(popup(), "点卡片冲突三角未打开来源浮窗");
            h.assert(app.state.displayedId === displayed, "点非当前卡片冲突三角切换了主图");
            h.deepEqual(sourceSignature(h.cardByPhotoId(target.photo.id)), sourcesBefore, "打开浮窗写了评分");

            const contentWidth = t("popup.padding") * 2
                + t("popup.ratingSources.entryPadding") * 2
                + t("popup.ratingSources.slot") * 6;
            const entryWidth = contentWidth - t("popup.padding") * 2;
            h.assert(Math.round(popup().clientWidth) === contentWidth,
                `浮窗内容宽 ${popup().clientWidth} ≠ ${contentWidth}`);
            h.assert(getComputedStyle(popup()).borderRadius === `${t("popup.ratingSources.cornerRadius")}px`,
                `浮窗圆角 ${getComputedStyle(popup()).borderRadius}`);
            h.assert(getComputedStyle(popup()).backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `浮窗模糊 ${getComputedStyle(popup()).backdropFilter}`);
            h.assert(colorMatches(getComputedStyle(popup()).backgroundColor, t("color.popup.background"),
                t("popup.glass.web.surface.opacity")), `浮窗底色 ${getComputedStyle(popup()).backgroundColor}`);
            h.assert(getComputedStyle(popup()).borderTopWidth === "0px", "浮窗描边占用边框");
            assertGlassRing(h, popup(), "星级来源浮窗");
            assertPopupShadow(h, popup(), "星级来源浮窗", t);
            const entryNodes = entries();
            h.assert(entryNodes.length === ratingSources(card).length,
                `浮窗条目 ${entryNodes.length} ≠ 来源 ${ratingSources(card).length}`);
            const metrics = ratingSourcesMetrics(t);
            h.assert(metrics.infoHeight > 0, "来源浮窗信息行高未由布局指标提供");
            for (const entry of entryNodes) {
                const box = entry.getBoundingClientRect();
                h.assert(Math.round(box.width) === entryWidth, `条目宽 ${box.width} ≠ ${entryWidth}`);
                h.assert(Math.round(box.height) === metrics.shortEntryHeight,
                    `短名条目高 ${box.height} ≠ ${metrics.shortEntryHeight}`);
                h.assert(getComputedStyle(entry).paddingLeft === `${t("popup.ratingSources.entryPadding")}px`,
                    `条目左内边距 ${getComputedStyle(entry).paddingLeft}`);
                h.assert(getComputedStyle(entry).paddingRight === `${t("popup.ratingSources.entryPadding")}px`,
                    `条目右内边距 ${getComputedStyle(entry).paddingRight}`);
                h.assert(getComputedStyle(entry).paddingTop === `${t("popup.ratingSources.entryPadding")}px`,
                    `条目上内边距 ${getComputedStyle(entry).paddingTop}`);
                h.assert(getComputedStyle(entry).paddingBottom === `${t("popup.ratingSources.entryPadding")}px`,
                    `条目下内边距 ${getComputedStyle(entry).paddingBottom}`);
                const stars = [...entry.querySelectorAll(".pv-rating-source-star")];
                h.assert(stars.length === 6, `星排槽位 ${stars.length} ≠ 6`);
                for (const star of stars) {
                    const starBox = star.getBoundingClientRect();
                    h.assert(Math.round(starBox.width) === t("popup.ratingSources.slot")
                        && Math.round(starBox.height) === t("popup.ratingSources.slot"),
                        `星槽位 ${starBox.width}×${starBox.height}`);
                }
                h.assert(getComputedStyle(entry.querySelector(".pv-rating-source-name")).fontSize
                    === `${t("popup.ratingSources.nameFontSize")}px`, "文件名字号不符");
                h.assert(getComputedStyle(entry.querySelector(".pv-rating-source-status")).fontSize
                    === `${t("popup.ratingSources.metaFontSize")}px`, "状态字号不符");
                h.assert(getComputedStyle(entry.querySelector(".pv-rating-source-badge")).paddingLeft
                    === `${t("popup.ratingSources.badgePaddingX")}px`, "来源标签水平内边距不符");
                h.assert(colorMatches(getComputedStyle(entry.querySelector(".pv-rating-source-badge")).backgroundColor,
                    t("color.popup.badge.background")), "来源标签底色不符");
                h.assert(getComputedStyle(entry.querySelector(".pv-rating-source-badge")).borderRadius
                    === `${t("popup.ratingSources.badgeCornerRadius")}px`, "来源标签圆角不符");
                h.assert(getComputedStyle(entry.querySelector(".pv-rating-source-stars")).marginTop
                    === `${t("popup.ratingSources.labelGap")}px`, "信息行与星排间距不符");
            }
            const sourceHover = computedState(entryNodes[0].querySelector('.pv-rating-source-star[data-rating="1"]'),
                ".pv-rating-source-star:hover", { pseudo: "::before" });
            h.assert(sourceHover !== null && sourceHover.borderRadius === "50%"
                && colorMatches(sourceHover.backgroundColor, t("color.menu.item.hover")),
            `来源星槽悬停不是槽内正圆：${JSON.stringify(sourceHover)}`);
            const shortPopupHeight = ratingSourcesHeight(t, [false, false]);
            h.assert(Math.round(popup().clientHeight) === shortPopupHeight,
                `浮窗内容高 ${popup().clientHeight} ≠ ${shortPopupHeight}`);
            const separator = popup().querySelector(".pv-rating-source-sep");
            h.assert(separator, "条目之间缺少分隔线");
            h.assert(Math.round(separator.getBoundingClientRect().height) === t("popup.ratingSources.dividerHeight"),
                "分隔线高度不符");
            h.assert(getComputedStyle(separator).marginTop
                === `${(t("popup.ratingSources.entrySpacing") - t("popup.ratingSources.dividerHeight")) / 2}px`,
                `分隔线间距 ${getComputedStyle(separator).marginTop}`);

            // 每个来源按自己的 rated 真值点亮，不冒充 0 星。
            const currentSources = ratingSources(card);
            for (let index = 0; index < entryNodes.length; index += 1) {
                const source = currentSources[index];
                const stars = entryNodes[index].querySelectorAll(".pv-rating-source-star");
                for (let value = 1; value < 6; value += 1) {
                    const on = source.state === "rated" && source.value >= value;
                    h.assert(stars[value].classList.contains("is-on") === on,
                        `${source.label} 第 ${value} 星点亮状态不符`);
                }
                const expectedBadge = source.kind === "sidecar"
                    ? "XMP"
                    : String(source.photo.ext ?? "").replace(/^\./, "").toUpperCase();
                h.assert(entryNodes[index].querySelector(".pv-rating-source-badge").textContent === expectedBadge,
                    `来源标签 ${entryNodes[index].querySelector(".pv-rating-source-badge").textContent} ≠ ${expectedBadge}`);
                h.assert(entryNodes[index].querySelector(".pv-rating-source-status").textContent === source.stateLabel,
                    "来源状态文案不符");
                const glyph = entryNodes[index].querySelector('.pv-rating-source-star[data-rating="1"] .pv-rating-source-glyph');
                h.assert(getComputedStyle(glyph).fontSize === `${t("rating.control.glyph.fontSize")}px`,
                    `星形字号 ${getComputedStyle(glyph).fontSize}`);
                const clear = entryNodes[index].querySelector(".pv-rating-source-clear");
                h.assert(getComputedStyle(clear).fontSize === `${t("rating.control.clearGlyph.fontSize")}px`,
                    `清零叉字号 ${getComputedStyle(clear).fontSize}`);
                h.assert(colorMatches(getComputedStyle(clear).color, t("color.star.clear")), "清零叉颜色不符");
                const one = entryNodes[index].querySelector('.pv-rating-source-star[data-rating="1"]');
                const on = source.state === "rated" && source.value >= 1;
                h.assert(colorMatches(getComputedStyle(one).color, on ? t("color.star.on") : t("color.star.off")),
                    `星形颜色不符：${getComputedStyle(one).color}`);
            }

            // 打开期间外部来源变化：不关闭，按最新来源刷新全部条目。
            const externalSource = currentSources[1];
            const externalOriginal = externalSource.photo.rating;
            let externalNext = externalOriginal === 2 ? 1 : 2;
            if (externalNext === currentSources[0].value) externalNext = externalNext === 1 ? 3 : 1;
            externalSource.photo.rating = externalNext;
            app.setSort(app.state.sortKey, app.state.sortOrder);
            await h.tick(140);
            h.assert(popup(), "外部来源变化关闭了浮窗");
            const refreshedStars = entries()[1].querySelectorAll(".pv-rating-source-star");
            for (let value = 1; value < 6; value += 1) {
                h.assert(refreshedStars[value].classList.contains("is-on")
                    === (externalSource.photo.rating >= value), `外部变化后第 ${value} 星未刷新`);
            }
            externalSource.photo.rating = externalOriginal;
            app.setSort(app.state.sortKey, app.state.sortOrder);
            await h.tick(140);

            // 卡片默认向下，以真实 0 号按钮为锚点并保留 arrowMargin。
            const zeroBox = zero.getBoundingClientRect();
            const hostBox = h.dom(".pv-window").getBoundingClientRect();
            h.assert(popup().dataset.direction === "down", `卡片展开方向 ${popup().dataset.direction}`);
            h.assert(Math.abs(popupRect().top - zeroBox.bottom - t("popup.ratingSources.arrowMargin")) <= 0.5,
                `卡片 0 号与浮窗间距 ${popupRect().top - zeroBox.bottom}`);
            h.assert(popupRect().left >= hostBox.left - 0.5 && popupRect().right <= hostBox.right + 0.5
                && popupRect().top >= hostBox.top - 0.5 && popupRect().bottom <= hostBox.bottom + 0.5,
                "浮窗未夹在宿主内");
            // RATING-04：贴边距离不小于 popup.ratingSources.edgeMargin。
            const edge = t("popup.ratingSources.edgeMargin");
            h.assert(popupRect().left >= hostBox.left + edge - 0.5
                && popupRect().right <= hostBox.right - edge + 0.5
                && popupRect().top >= hostBox.top + edge - 0.5
                && popupRect().bottom <= hostBox.bottom - edge + 0.5,
            `浮窗贴边距离不足 ${edge}：${JSON.stringify(popupRect())}`);

            // 重复点同一入口只有一层；Esc 关闭。
            h.click(zero);
            await h.tick(80);
            h.assert(document.querySelectorAll(".pv-rating-sources").length === 1, "重复打开出现多层浮窗");
            h.key("Escape");
            await h.tick(60);
            h.assert(popup() === null, "Esc 未关闭浮窗");

            // 横排胶片默认向下。
            shell.setWindowSize(700, 850);
            await h.tick(160);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            node = h.filmCardByKey(h.cardByPhotoId(target.photo.id).key);
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(80);
            h.assert(popup()?.dataset.direction === "down", `横排胶片展开方向 ${popup()?.dataset.direction}`);
            h.key("Escape");
            await h.tick(40);
            shell.setWindowSize(1200, 850);
            await h.tick(160);

            // 横排控制栏：向上；整组写入成功后冲突解除才关闭。
            shell.setWindowSize(700, 850);
            await h.tick(160);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.assert(app.state.layout.control.axis === "horizontal", "700×850 不是横排控制栏");
            let saved = fileState(h.cardByPhotoId(target.photo.id));
            let controlZero = h.ratingButton(0);
            h.assert(controlZero.classList.contains("is-conflict"), "控制栏 0 号未换成警示三角");
            h.assert(Math.round(controlZero.getBoundingClientRect().width) === t("rating.control.slot"),
                `控制栏 0 号宽度 ${controlZero.getBoundingClientRect().width}`);
            const controlWarning = controlZero.querySelector(".pv-rating-conflict");
            h.assert(controlWarning.textContent.codePointAt(0) === warningCode, "控制栏警示三角字形不是 rating.warning");
            h.assert(getComputedStyle(controlWarning).fontSize === `${t("rating.control.glyph.fontSize")}px`,
                `控制栏警示三角字号 ${getComputedStyle(controlWarning).fontSize}`);
            h.assert(colorMatches(getComputedStyle(controlWarning).color, t("color.star.conflict")),
                `控制栏警示三角颜色 ${getComputedStyle(controlWarning).color}`);
            let controlZeroBox = controlZero.getBoundingClientRect();
            const displayedBeforeWrite = app.state.displayedId;
            h.click(controlZero);
            await h.tick(80);
            h.assert(popup(), "点控制栏冲突三角未打开来源浮窗");
            h.assert(popup().dataset.direction === "up", `横排控制栏展开方向 ${popup().dataset.direction}`);
            h.assert(Math.abs(controlZeroBox.top - popupRect().bottom
                - t("popup.ratingSources.arrowMargin")) <= 0.5,
                `控制栏 0 号与浮窗间距 ${controlZeroBox.top - popupRect().bottom}`);
            h.assert(app.state.displayedId === displayedBeforeWrite, "打开控制栏浮窗切换了主图");

            h.click(entries()[0].querySelector('.pv-rating-source-star[data-rating="3"]'));
            await h.until(() => popup() === null, 5000);
            const written = h.cardByPhotoId(target.photo.id);
            h.assert(!hasRatingConflict(written), `整组写入成功后仍显示冲突（${sourceSignature(written).join("|")}）`);
            h.assert(ratingSources(written).every((source) => source.state === "rated" && source.value === 3),
                "整组写入未覆盖全部来源");
            h.assert(app.state.displayedId === displayedBeforeWrite, "写入后切换了主图");
            restoreFiles(saved);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.assert(hasRatingConflict(h.cardByPhotoId(target.photo.id)), "恢复来源后没有重新形成冲突");

            // 竖排控制栏：向左。
            shell.setWindowSize(1200, 850);
            await h.tick(160);
            h.assert(app.state.layout.control.axis === "vertical", "1200×850 不是竖排控制栏");
            controlZero = h.ratingButton(0);
            controlZeroBox = controlZero.getBoundingClientRect();
            h.click(controlZero);
            await h.tick(80);
            h.assert(popup(), "竖排控制栏未打开来源浮窗");
            h.assert(popup().dataset.direction === "left", `竖排控制栏展开方向 ${popup().dataset.direction}`);
            h.assert(Math.abs(controlZeroBox.left - popupRect().right
                - t("popup.ratingSources.arrowMargin")) <= 0.5,
                `竖排控制栏 0 号与浮窗间距 ${controlZeroBox.left - popupRect().right}`);
            h.assert(Math.abs((popupRect().top + popupRect().bottom) / 2
                - (controlZeroBox.top + controlZeroBox.bottom) / 2) <= 1,
                "竖排浮窗未以 0 号按钮垂直居中");
            h.assert(popupRect().left >= hostBox.left - 0.5, "竖排浮窗越出宿主左侧");
            h.key("Escape");
            await h.tick(60);
            h.assert(popup() === null, "竖排浮窗 Esc 未关闭");

            // 卡片下方不足且上方充足时向上；胶片栏滚动关闭。
            const last = app.state.cards[app.state.cards.length - 1];
            const lastSidecar = last.photo.sidecar;
            last.photo.sidecar = { rating: last.photo.rating === 5 ? 1 : 5 };
            app.openFolder("harbor", { target: last.photo.id });
            await h.tick(160);
            const scroller = h.filmScroller();
            scroller.scrollTop = h.filmMaxOffset("y");
            await h.tick(160);
            const lastNode = h.filmCardByKey(h.cardByPhotoId(last.photo.id).key);
            h.assert(lastNode, "末张冲突卡片未渲染");
            const lastZero = lastNode.querySelector('.pv-card-star[data-rating="0"]');
            const lastBox = lastZero.getBoundingClientRect();
            h.click(lastZero);
            await h.tick(80);
            h.assert(popup(), "末张卡片未打开来源浮窗");
            h.assert(popup().dataset.direction === "up", `卡片展开方向 ${popup().dataset.direction}`);
            h.assert(Math.abs(lastBox.top - popupRect().bottom - t("popup.ratingSources.arrowMargin")) <= 0.5,
                `卡片 0 号与浮窗间距 ${lastBox.top - popupRect().bottom}`);
            scroller.scrollTop = Math.max(0, scroller.scrollTop - 40);
            // 无头 Chrome 不派发脚本改 scrollTop 产生的 scroll 事件，这里显式补发以验证监听接线。
            scroller.dispatchEvent(new Event("scroll"));
            await h.tick(160);
            h.assert(popup() === null, "胶片栏滚动未关闭浮窗");
            last.photo.sidecar = lastSidecar;
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);

            // 布局重排、切图、入口隐藏、菜单/下拉打开时关闭。
            node = h.filmCardByKey(h.cardByPhotoId(target.photo.id).key);
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(120);
            h.assert(popup(), "重排检查前浮窗未打开");
            shell.setWindowSize(1000, 800);
            await h.tick(160);
            h.assert(popup() === null, "布局重排未关闭浮窗");
            shell.setWindowSize(1200, 850);
            await h.tick(160);

            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            node = h.filmCardByKey(h.cardByPhotoId(target.photo.id).key);
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(80);
            h.assert(popup(), "切图检查前浮窗未打开");
            const otherPhoto = h.harborPhotos().find((photo) => photo.id !== target.photo.id
                && h.state().cards.some((entry) => entry.photo.id === photo.id));
            h.assert(otherPhoto, "找不到可切换的其它照片");
            app.selectCard(otherPhoto.id);
            await h.tick(160);
            h.assert(popup() === null, "切图未关闭浮窗");

            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.click(h.ratingButton(0));
            await h.tick(80);
            h.assert(popup(), "隐藏检查前浮窗未打开");
            app.updateSettings({ showRating: false });
            await h.tick(120);
            h.assert(popup() === null, "入口隐藏未关闭浮窗");
            app.updateSettings({ showRating: true });
            await h.tick(120);

            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            node = h.filmCardByKey(h.cardByPhotoId(target.photo.id).key);
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(80);
            h.assert(popup(), "下拉检查前浮窗未打开");
            await h.openFilter("sort");
            await h.tick(80);
            h.assert(popup() === null, "下拉打开时浮窗未关闭");
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(80);
            h.assert(popup() === null, "下拉打开时仍打开了浮窗");
            h.key("Escape");
            await h.tick(60);

            // 外部点击关闭；再次打开按最新来源重建。
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            node = h.filmCardByKey(h.cardByPhotoId(target.photo.id).key);
            for (let round = 0; round < 3; round += 1) {
                h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
                await h.tick(60);
                h.assert(document.querySelectorAll(".pv-rating-sources").length === 1,
                    `第 ${round + 1} 次打开浮窗层数不为 1`);
                h.pointer(h.dom(".pv-photo-canvas"), "pointerdown", 1, 1);
                await h.tick(60);
                h.assert(popup() === null, `第 ${round + 1} 次外部点击未关闭浮窗`);
            }

            // 长文件名：独占首行、保留首尾中间省略，标签与状态第二行居右，条目高取 longEntryHeight。
            const longName = "DSC01200_LONG_FILENAME_FOR_RATING_SOURCES_LAYOUT_CHECK.JPG";
            const longSource = ratingSources(h.cardByPhotoId(target.photo.id))[0];
            const originalName = longSource.photo.name;
            longSource.photo.name = longName;
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            node = h.filmCardByKey(h.cardByPhotoId(target.photo.id).key);
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(80);
            const longEntry = entries()[0];
            h.assert(longEntry.classList.contains("is-long"), "长文件名未切换双行");
            h.assert(Math.round(longEntry.getBoundingClientRect().height) === ratingSourcesMetrics(t).longEntryHeight,
                `长名条目高 ${longEntry.getBoundingClientRect().height} ≠ ${ratingSourcesMetrics(t).longEntryHeight}`);
            const longNameNode = longEntry.querySelector(".pv-rating-source-name");
            const longMeta = longEntry.querySelector(".pv-rating-source-meta");
            h.assert(longNameNode.getAttribute("aria-label") === longName, "长名完整名称未保留在 aria-label");
            h.assert(longNameNode.textContent.includes("…") && longNameNode.textContent.length < longName.length,
                "长名未截断");
            h.assert(!longNameNode.textContent.endsWith("…"), "长名仍是尾部省略");
            h.assert(longNameNode.textContent.startsWith(longName.slice(0, 4))
                && longNameNode.textContent.endsWith(".JPG"), "长名未保留首尾（中间省略）");
            h.assert(longNameNode.scrollWidth <= longNameNode.clientWidth + 1, "长名超出浮窗内容宽");
            const longMetrics = ratingSourcesMetrics(t);
            h.assert(Math.round(longMeta.getBoundingClientRect().top - longNameNode.getBoundingClientRect().top)
                === longMetrics.infoHeight + t("popup.ratingSources.metaLineGap"), "长名第二行行距不符");
            const longPopupHeight = ratingSourcesHeight(t, [false, true]);
            h.assert(Math.round(popup().clientHeight) === longPopupHeight,
                `长名浮窗内容高 ${popup().clientHeight} ≠ ${longPopupHeight}`);
            h.key("Escape");
            await h.tick(60);
            longSource.photo.name = originalName;
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);

            // 写入失败：PNG 内嵌不可写，浮窗保留并刷新全部条目。
            const png = app.state.cards.find((entry) => entry.photo.ext === ".png"
                && !entry.photo.sidecar && entry.photo.rating !== 5);
            h.assert(png, "harbor 中找不到可制造冲突的 PNG");
            const pngSidecar = { rating: png.photo.rating === 5 ? 1 : 5 };
            png.photo.sidecar = pngSidecar;
            app.openFolder("harbor", { target: png.photo.id });
            await h.tick(160);
            const pngCard = h.cardByPhotoId(png.photo.id);
            const pngSignature = sourceSignature(pngCard);
            const pngEntryCount = ratingSources(pngCard).length;
            node = h.filmCardByKey(pngCard.key);
            h.assert(node, "PNG 冲突卡片未渲染");
            h.click(node.querySelector('.pv-card-star[data-rating="0"]'));
            await h.tick(80);
            h.assert(entries().length === pngEntryCount, "PNG 浮窗条目数与来源不符");
            h.click(entries()[0].querySelector('.pv-rating-source-star[data-rating="3"]'));
            await h.tick(400);
            h.assert(popup(), "写入失败后浮窗被关闭");
            h.assert(entries().length === pngEntryCount, "写入失败后条目未保留");
            h.deepEqual(sourceSignature(h.cardByPhotoId(png.photo.id)), pngSignature, "写入失败改动了来源状态");
            h.assert(hasRatingConflict(h.cardByPhotoId(png.photo.id)), "写入失败后冲突指示消失");
            const toast = h.dom(".pv-photo-toast");
            h.assert(toast.hidden === false && toast.textContent.includes("无法写入星级"),
                `写入失败提示不可读：${toast.hidden} ${toast.textContent}`);
            // STATE-03：提示条挂在独立 toast 层，层序高于来源浮窗且不依赖主图堆叠上下文。
            const toastLayer = toast.closest(".pv-toast-layer");
            h.assert(toastLayer !== null, "失败提示不在 .pv-toast-layer");
            h.assert(toast.closest(".pv-pane-photo") === null, "失败提示仍嵌在主图分区内");
            const toastZ = Number.parseInt(getComputedStyle(toastLayer).zIndex, 10);
            const popupZ = Number.parseInt(getComputedStyle(popup()).zIndex, 10);
            h.assert(toastZ > 890 && toastZ > popupZ,
                `提示层 z-index ${toastZ} 未高于来源浮窗 ${popupZ}`);
            h.key("Escape");
            await h.tick(60);
            png.photo.sidecar = null;
            app.openFolder("harbor", { target: baseline.photo.id });
            await h.tick(160);
            h.assert(popup() === null, "检查结束时残留浮窗");

            // RATING-04：手机条目浮窗圆角取 rating.popup.cornerRadius，贴边取 popup.ratingSources.edgeMargin。
            app.setLayoutModeOverride("phone");
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.assert(app.state.toolbar.rating.conflict === true, "手机检查前冲突已解除");
            h.click(h.dom(".pv-rating-compact-trigger"));
            await h.tick(80);
            h.assert(popup(), "手机紧凑入口未打开来源浮窗");
            h.assert(getComputedStyle(popup()).borderRadius === `${t("rating.popup.cornerRadius")}px`,
                `手机浮窗圆角 ${getComputedStyle(popup()).borderRadius}`);
            const phoneHost = h.dom(".pv-window").getBoundingClientRect();
            const phonePopup = popupRect();
            h.assert(phonePopup.left >= phoneHost.left + edge - 0.5
                && phonePopup.right <= phoneHost.right - edge + 0.5
                && phonePopup.top >= phoneHost.top + edge - 0.5
                && phonePopup.bottom <= phoneHost.bottom - edge + 0.5,
            `手机浮窗贴边距离不足 ${edge}：${JSON.stringify(phonePopup)}`);
            h.key("Escape");
            await h.tick(60);
            shell.setSafeArea(null);
            app.setLayoutModeOverride("auto");
            shell.setWindowSize(1200, 850);
            await h.tick(120);
        },
    },
    {
        id: "RATING-04b",
        title: "冲突解除且代表星仍为 0 时，卡片 0 号 aria-pressed 恢复按下",
        async run(shell, h) {
            const { app } = shell;
            const target = app.state.cards.find((entry) => displayStars(entry.photo) === 0
                && !entry.photo.sidecar
                && ratingSources(entry).every((source) => source.kind === "embedded" && source.state === "rated"));
            h.assert(target, "harbor 中找不到 0 星可写组");

            // 模拟外部应用新建同名 sidecar：来源取值不同形成组级冲突，代表星仍为 0。
            target.photo.sidecar = { rating: 3 };
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.assert(app.state.toolbar.rating.conflict === true, "新增 sidecar 后未标冲突");
            let node = h.filmCardByKey(target.key);
            h.assert(node, "目标卡片未渲染");
            let zero = node.querySelector('.pv-card-star[data-rating="0"]');
            h.assert(zero.classList.contains("is-conflict"), "冲突时卡片 0 号未换成警示三角");
            h.assert(zero.getAttribute("aria-pressed") === "false", "冲突三角仍标记为按下");

            // MENU-05：冲突时星级弹窗清零叉直接整组写 0，代表星保持 0。
            const rect = node.getBoundingClientRect();
            const x = rect.left + rect.width / 2;
            const y = rect.top + rect.height / 2;
            h.pointer(node, "pointerdown", x, y, { pointerType: "touch" });
            await h.wait(650);
            const popup = h.dom(".pv-rating-sources");
            h.assert(popup !== null, "卡片长按未弹出星级弹窗");
            h.pointer(node, "pointerup", x, y, { pointerType: "touch" });
            h.click(popup.querySelector('.pv-rating-source-star[data-rating="0"]'));
            await h.until(() => app.state.toolbar.rating.conflict === false, 4000);
            h.assert(app.state.photo?.rating === 0, "解除冲突后代表星不再是 0");

            node = h.filmCardByKey(target.key);
            zero = node.querySelector('.pv-card-star[data-rating="0"]');
            h.assert(!zero.classList.contains("is-conflict"), "冲突解除后 0 号仍是警示三角");
            h.assert(zero.classList.contains("is-clear"), "冲突解除后 0 号没有恢复清零叉");
            h.assert(zero.getAttribute("aria-pressed") === "true", "冲突解除后 0 号 aria-pressed 未恢复");
            h.assert(getComputedStyle(zero.querySelector(".pv-card-warning")).display === "none",
                "冲突解除后警示三角仍显示");
            h.assert(document.querySelector(".pv-rating-sources") === null, "出现了来源浮窗");
            delete target.photo.sidecar;
        },
    },
    {
        id: "RATING-04c",
        title: "冲突浮窗方向按当前形态/刘海侧，自身入口只关闭再点重开，手机竖屏紧凑入口向上",
        async run(shell, h) {
            const { app } = shell;
            const target = app.state.cards.find((card) => hasRatingConflict(card));
            h.assert(target, "harbor 中找不到冲突组");
            const openSources = () => {
                const compact = h.dom(".pv-control-rating").classList.contains("is-compact");
                if (compact) h.click(h.dom(".pv-rating-compact-trigger"));
                else h.click(h.ratingButton(0));
            };
            const roots = () => document.querySelectorAll(".pv-rating-sources");
            const popupDirection = async (expected) => {
                app.openFolder("harbor", { target: target.photo.id });
                await h.tick(160);
                openSources();
                try {
                    await h.until(() => roots().length === 1
                        && document.querySelector(".pv-rating-sources").dataset.direction === expected, 4000);
                } catch (error) {
                    const actual = [...roots()].map((root) => root.dataset.direction).join("/");
                    throw new Error(`${error.message}；实际 direction=${actual || "无"}，浮窗数=${roots().length}，形态=${app.state.layout?.form}，刘海=${app.state.layout?.safe?.notchSide}`);
                }
                h.key("Escape");
                await h.until(() => roots().length === 0, 4000);
                return expected;
            };
            app.setLayoutModeOverride("phone");
            shell.setSafeArea({ top: 0, right: 0, bottom: 0, left: 59 });
            shell.setWindowSize(844, 390);
            await h.tick(120);
            h.assert(await popupDirection("left") === "left", "刘海在左时浮窗未向左展开");
            shell.setSafeArea({ top: 0, right: 59, bottom: 0, left: 0 });
            await h.tick(100);
            h.assert(app.state.layout.safe.notchSide === "right", `右刘海布局 notchSide=${app.state.layout.safe.notchSide}`);
            const rightDirection = await popupDirection("right");
            h.assert(rightDirection === "right", `刘海在右时浮窗方向 ${rightDirection}`);

            // RATING-07：点按当前浮窗自身入口只关闭、不重复打开；再次点击重新打开为 1 且方向正确。
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            openSources();
            await h.until(() => roots().length === 1, 4000);
            h.assert(roots()[0].dataset.direction === "right", "首次打开方向不是右");
            openSources();
            await h.tick(60);
            h.assert(roots().length === 0, `再次点击自身入口后浮窗数 ${roots().length} ≠ 0`);
            openSources();
            await h.tick(60);
            h.assert(roots().length === 1 && roots()[0].dataset.direction === "right",
                `第三次点击未重新打开为一层/右方向：${roots().length}`);
            h.key("Escape");
            await h.tick(40);
            h.assert(roots().length === 0, "Esc 未关闭浮窗");

            // 手机竖屏紧凑态：从 shell.glass.button.size 圆钮的紧凑入口触发冲突来源浮窗，向上展开。
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            const compactGroup = h.dom(".pv-control-rating");
            h.assert(compactGroup.classList.contains("is-compact"), "390×844 未进入紧凑评分");
            const compactTrigger = h.dom(".pv-rating-compact-trigger");
            h.assert(!compactTrigger.hidden, "手机竖屏紧凑入口隐藏");
            h.click(compactTrigger);
            await h.until(() => roots().length === 1, 4000);
            h.assert(roots()[0].dataset.direction === "up",
                `手机竖屏紧凑入口方向 ${roots()[0].dataset.direction}`);
            const triggerRect = compactTrigger.getBoundingClientRect();
            const popupRect = roots()[0].getBoundingClientRect();
            h.assert(Math.abs(triggerRect.top - popupRect.bottom - shell.t("popup.ratingSources.arrowMargin")) <= 0.5,
                `紧凑入口与浮窗间距 ${triggerRect.top - popupRect.bottom}`);
            h.key("Escape");
            await h.tick(40);
            h.assert(roots().length === 0, "竖屏浮窗 Esc 未关闭");
            shell.setSafeArea(null);
            app.setLayoutModeOverride("auto");
            shell.setWindowSize(1200, 850);
            await h.tick(120);
        },
    },
    {
        id: "RATING-07",
        title: "手机紧凑评分星簇、纯星级玻璃胶囊选择器、关闭语义与冲突入口",
        async run(shell, h) {
            const { app } = shell;
            const t = (name) => shell.t(name);
            const selectorRoots = () => document.querySelectorAll(".pv-rating-selector");
            const saved = (card) => [card.photo, ...card.companions].map((file) => ({
                file,
                rating: file.rating,
                ratingState: file.ratingState,
            }));
            const restore = (entries) => {
                for (const item of entries) {
                    item.file.rating = item.rating;
                    item.file.ratingState = item.ratingState;
                }
            };
            const target = app.state.cards.find((card) => !hasRatingConflict(card)
                && ratingSources(card).length > 0
                && ratingSources(card).every((source) => source.kind === "embedded" && source.state === "rated")
                && !card.photo.sidecar);
            h.assert(target, "harbor 中找不到无冲突可写组");
            const original = saved(target);
            const next = target.photo.rating === 4 ? 3 : 4;

            app.updateSettings({ layoutMode: "phone" });
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);

            // RATING-07：手机竖屏评分进入紧凑态，五颗星按叠压次序沿胶囊均匀分布。
            const group = h.dom(".pv-control-rating");
            h.assert(group.classList.contains("is-compact"), "390×844 未进入紧凑评分");
            const trigger = h.dom(".pv-rating-compact-trigger");
            h.assert(!trigger.hidden, "紧凑入口未渲染");
            const glyphs = h.domAll(".pv-rating-compact-glyph");
            const visibleGlyphs = glyphs.filter((glyph) => !glyph.hidden);
            h.assert(visibleGlyphs.length === 5, `紧凑态可见星 ${visibleGlyphs.length} ≠ 5`);
            h.assert(glyphs.find((glyph) => glyph.dataset.rating === "0").hidden, "无冲突仍显示警示三角");
            const zIndexes = [1, 2, 3, 4, 5]
                .map((value) => Number(glyphs.find((glyph) => glyph.dataset.rating === String(value)).style.zIndex));
            h.assert(zIndexes.every((value, index) => index === 0 || zIndexes[index - 1] > value),
                `紧凑星簇叠压次序 ${zIndexes.join(">")}`);

            // 无冲突入口：点按打开纯星级全胶囊玻璃弹窗，六格等大。
            h.click(trigger);
            await h.tick(80);
            h.assert(selectorRoots().length === 1, "无冲突紧凑入口未打开星级选择器");
            const selector = h.dom(".pv-rating-selector");
            const selectorStyle = getComputedStyle(selector);
            h.assert(selector.classList.contains("pv-glass"), "星级选择器不是玻璃弹窗");
            h.assert(selectorStyle.borderTopLeftRadius === "999px", `星级选择器圆角 ${selectorStyle.borderTopLeftRadius}`);
            h.assert(selectorStyle.backdropFilter === `blur(${t("shell.bar.blur.radius")}px)`,
                `星级选择器模糊 ${selectorStyle.backdropFilter}`);
            assertPopupShadow(h, selector, "星级选择器", t);
            h.assert(selector.dataset.direction === "up", `星级选择器方向 ${selector.dataset.direction}`);
            let slots = h.domAll(".pv-rating-selector-slot");
            h.assert(slots.length === 6, `星级选择器槽位 ${slots.length} ≠ 6`);
            const widths = slots.map((slot) => slot.getBoundingClientRect().width);
            const heights = slots.map((slot) => slot.getBoundingClientRect().height);
            h.assert(widths.every((value) => Math.abs(value - widths[0]) <= 0.5)
                && heights.every((value) => Math.abs(value - heights[0]) <= 0.5), "星级选择器槽位不等大");
            h.assert(widths[0] >= t("rating.popup.minSlot") && widths[0] <= t("rating.popup.slot"),
                `星级选择器槽位 ${widths[0]} 不在 ${t("rating.popup.minSlot")}–${t("rating.popup.slot")}`);

            // 点按当前弹窗自身入口只关闭、不重复打开。
            h.click(trigger);
            await h.tick(60);
            h.assert(selectorRoots().length === 0, `点自身入口后选择器数 ${selectorRoots().length} ≠ 0`);
            h.click(trigger);
            await h.tick(60);
            h.assert(selectorRoots().length === 1
                && h.dom(".pv-rating-selector").dataset.direction === "up",
            `再次点击未重新打开为一层/上方向：${selectorRoots().length}`);

            // Esc 关闭并把焦点归还入口。
            trigger.focus();
            h.key("Escape");
            await h.tick(60);
            h.assert(selectorRoots().length === 0, "Esc 未关闭星级选择器");
            h.assert(document.activeElement === trigger, "Esc 后焦点未回到紧凑入口");

            // 点外关闭：pointerdown 落在主图上。
            h.click(trigger);
            await h.tick(60);
            h.assert(selectorRoots().length === 1, "点外检查前选择器未打开");
            h.pointer(h.photoCanvas(), "pointerdown", 1, 1);
            await h.tick(60);
            h.assert(selectorRoots().length === 0, "点外未关闭星级选择器");

            // 点选提交后立即关闭，写回在后台完成。
            h.click(trigger);
            await h.tick(60);
            slots = h.domAll(".pv-rating-selector-slot");
            h.assert(slots.length === 6, "重新打开后槽位数不符");
            h.click(slots[next]);
            await h.tick(20);
            h.assert(selectorRoots().length === 0, "点选提交后选择器未立即关闭");
            await h.until(() => app.state.toolbar.rating.value === next, 5000);
            restore(original);
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);

            // 冲突照片：紧凑入口与宽形态往返后 aria-label / data-tooltip 语义始终准确。
            const conflict = app.state.cards.find((card) => hasRatingConflict(card));
            h.assert(conflict, "harbor 中找不到冲突组");
            app.openFolder("harbor", { target: conflict.photo.id });
            await h.tick(160);
            h.assert(h.dom(".pv-control-rating").classList.contains("is-compact"), "冲突照片未进入紧凑评分");
            let conflictTrigger = h.dom(".pv-rating-compact-trigger");
            h.assert(conflictTrigger.classList.contains("is-conflict"), "冲突紧凑入口未标警示态");
            h.assert(conflictTrigger.getAttribute("aria-label") === "星级冲突"
                && conflictTrigger.dataset.tooltip === "星级冲突", "冲突紧凑入口语义不准确");

            app.setLayoutModeOverride("col");
            shell.setSafeArea(null);
            shell.setWindowSize(1200, 850);
            await h.tick(160);
            const zero = h.ratingButton(0);
            h.assert(zero.classList.contains("is-conflict"), "宽形态 0 号未标警示态");
            h.assert(zero.getAttribute("aria-label") === "星级冲突"
                && zero.dataset.tooltip === "星级冲突", "宽形态冲突入口语义不准确");

            app.setLayoutModeOverride("phone");
            shell.setSafeArea({ top: 59, right: 0, bottom: 34, left: 0 });
            shell.setWindowSize(390, 844);
            await h.tick(160);
            conflictTrigger = h.dom(".pv-rating-compact-trigger");
            h.assert(conflictTrigger.classList.contains("is-conflict"), "返回紧凑态后警示态丢失");
            h.assert(conflictTrigger.getAttribute("aria-label") === "星级冲突"
                && conflictTrigger.dataset.tooltip === "星级冲突", "返回紧凑态后语义不准确");

            // RATING-07：手机横屏（EXIF 挤压控制栏）自动切为图标加数字态，竖排上图下数；0 星仅单图标。
            shell.setSafeArea({ top: 0, right: 0, bottom: 0, left: 59 });
            shell.setWindowSize(844, 390);
            await h.tick(160);
            const landscapeTrigger = h.dom(".pv-rating-compact-trigger");
            const landscapeBadge = h.dom(".pv-rating-compact-badge");
            const landscapeBadgeIcon = h.dom(".pv-rating-compact-badge-icon");
            const landscapeBadgeDigit = h.dom(".pv-rating-compact-badge-digit");
            h.assert(landscapeTrigger.dataset.compactStyle === "badge" && !landscapeBadge.hidden,
                `横屏紧凑态未切为 badge：${landscapeTrigger.dataset.compactStyle}`);
            h.assert(landscapeBadge.classList.contains("is-conflict"), "横屏冲突态未标示警示图标");
            if (app.state.toolbar.rating.value > 0) {
                h.assert(!landscapeBadgeDigit.hidden
                    && landscapeBadgeIcon.getBoundingClientRect().bottom <= landscapeBadgeDigit.getBoundingClientRect().top + 0.5,
                "横屏正星 badge 未呈上图下数");
            }
            const zeroCard = app.state.cards.find((card) => !hasRatingConflict(card)
                && representativeRating(card.photo).state === "rated"
                && representativeRating(card.photo).value === 0);
            if (zeroCard) {
                app.openFolder("harbor", { target: zeroCard.photo.id });
                await h.tick(120);
                h.assert(landscapeBadge.classList.contains("is-off") && landscapeBadgeDigit.hidden,
                    "横屏 0 星 badge 应仅显示单图标并隐藏数字");
            }

            shell.setSafeArea(null);
            app.setLayoutModeOverride("auto");
            shell.setWindowSize(1200, 850);
            await h.tick(120);
        },
    },
    {
        id: "RATING-05",
        title: "筛选：已拒绝独立、无星级含缺失、无效不命中数字档，冲突独立于数字档",
        async run(shell, h) {
            const { app } = shell;
            const cards = app.state.cards;
            const rejected = cards.find((entry) => representativeRating(entry.photo).state === "rejected");
            const singleMissing = cards.find((entry) => ratingSources(entry).length === 1
                && representativeRating(entry.photo).state === "missing");
            const groupMissing = cards.find((entry) => ratingSources(entry).length > 1
                && ratingSources(entry).every((source) => source.state === "missing"));
            const invalid = cards.find((entry) => representativeRating(entry.photo).state === "invalid");
            const conflict = cards.find((entry) => representativeRating(entry.photo).state === "rated"
                && hasRatingConflict(entry));
            h.assert(rejected && singleMissing && groupMissing && invalid && conflict,
                "harbor 缺少已拒绝/单一缺失/多来源缺失/无效/冲突代表");

            const has = (card) => app.state.cards.some((entry) => entry.key === card.key);
            app.setRatingFilter("rejected");
            await h.tick(40);
            h.assert(has(rejected), "已拒绝未命中「已拒绝」");
            h.assert(!has(singleMissing), "缺失命中了「已拒绝」");

            app.setRatingFilter("none");
            await h.tick(40);
            h.assert(has(singleMissing), "代表缺失未命中「无星级」");
            h.assert(has(groupMissing), "多来源缺失未命中「无星级」");
            h.assert(!has(rejected), "已拒绝被并入「无星级」");

            for (const value of ["1", "2", "3", "4", "5"]) {
                app.setRatingFilter(value);
                await h.tick(20);
                h.assert(!has(invalid), `无效代表命中了「${value}」`);
            }

            const representative = representativeRating(conflict.photo);
            app.setRatingFilter(String(representative.value));
            await h.tick(40);
            h.assert(has(conflict), "冲突组未按代表命中数字档");
            app.setRatingFilter("conflict");
            await h.tick(40);
            h.assert(has(conflict), "冲突组未命中「星级冲突」");
            h.assert(has(groupMissing), "多来源缺失未命中「星级冲突」");
            h.assert(!has(singleMissing), "单一缺失来源被误判为「星级冲突」");
            app.setRatingFilter("all");
            await h.tick(40);
        },
    },
    {
        id: "RATING-05b",
        title: "已拒绝来源可整组写 0–5：写后来源为已评分并点亮对应星",
        async run(shell, h) {
            const { app } = shell;
            const target = app.state.cards.find((entry) => representativeRating(entry.photo).state === "rejected"
                && ratingSources(entry).length === 1);
            h.assert(target, "harbor 中找不到单一已拒绝样本");
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            const card = h.cardByPhotoId(target.photo.id);
            h.assert(displayStars(card.photo) === 0, "已拒绝代表点亮了星");

            h.click(h.ratingButton(0));
            await h.until(() => app.state.photo.rating === 0, 4000);
            h.assert(ratingSources(card)[0].state === "rated", "写 0 后来源仍是已拒绝");
            h.assert(displayStars(card.photo) === 0, "写 0 后代表星不是 0");

            h.click(h.ratingButton(3));
            await h.until(() => app.state.photo.rating === 3, 4000);
            h.assert(ratingSources(card)[0].state === "rated", "写 3 后来源仍是已拒绝");
            const node = h.filmCardByKey(card.key);
            h.assert(node, "目标卡片未渲染");
            const stars = Array.from(node.querySelectorAll(".pv-card-star"));
            h.assert(stars.slice(1, 4).every((button) => button.classList.contains("is-on")),
                "写 3 后 1–3 号星未点亮");
            h.assert(stars.slice(4).every((button) => !button.classList.contains("is-on")),
                "写 3 后 4–5 号星被点亮");
            h.assert(stars[0].getAttribute("aria-pressed") === "false", "写 3 后 0 号仍标记为按下");
            h.assert(app.state.toolbar.rating.value === 3, "控制栏点亮星与写入值不一致");

            target.photo.rating = -1;
            target.photo.ratingState = "rejected";
        },
    },
    {
        id: "RATING-06",
        title: "无 canonical XMP 一律不新建（含 JPEG），写入预检失败且不改来源",
        async run(shell, h) {
            const { app } = shell;
            const missing = app.state.cards.find((entry) => representativeRating(entry.photo).state === "missing"
                && entry.photo.ext === ".jpg" && ratingSources(entry).length === 1);
            h.assert(missing, "harbor 中找不到缺包 JPEG 样本");
            app.openFolder("harbor", { target: missing.photo.id });
            await h.tick(160);
            const card = h.cardByPhotoId(missing.photo.id);
            const sources = ratingSources(card);
            h.assert(sources.every((source) => source.state === "missing"), "缺包 JPEG 组不是全缺失");
            h.assert(app.state.toolbar.rating.conflict === false, "单一缺失来源被误判为冲突");

            h.click(h.ratingButton(5));

            const toast = h.dom(".pv-photo-toast");
            const expected = `无法写入星级：${missing.photo.name}（缺少XMP元数据，暂不支持新建）`;
            await h.until(() => toast.hidden === false && toast.textContent === expected, 4000);
            h.assert(app.state.photo.rating === null, "缺包 JPEG 被写入了评分");
            h.assert(ratingSources(h.cardByPhotoId(missing.photo.id)).every((source) => source.state === "missing"),
                "缺包 JPEG 的来源状态被改写");
            h.assert(h.cardByPhotoId(missing.photo.id).photo.sidecar === null
                || h.cardByPhotoId(missing.photo.id).photo.sidecar === undefined, "写入创建了 sidecar");
        },
    },
    {
        id: "RATING-06b",
        title: "PNG 内嵌来源整体挂账：写入预检失败且零修改",
        async run(shell, h) {
            const { app } = shell;
            const target = app.state.cards.find((entry) => entry.photo.ext === ".png"
                && !hasRatingConflict(entry) && !entry.photo.sidecar);
            h.assert(target, "harbor 中找不到可用的 PNG 样本");
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            const card = h.cardByPhotoId(target.photo.id);
            const before = ratingSources(card).map((source) => `${source.state}:${source.value}`);
            const rating = app.state.photo.rating;
            const value = rating === 5 ? 4 : rating + 1;

            h.click(h.ratingButton(value));
            const toast = h.dom(".pv-photo-toast");
            const expected = `无法写入星级：${target.photo.name}（PNG格式暂不支持直接写入内嵌XMP）`;
            await h.until(() => toast.hidden === false && toast.textContent === expected, 4000);
            h.assert(app.state.photo.rating === rating, `PNG 评分被改写：${app.state.photo.rating}`);
            h.assert(app.state.toolbar.rating.value === rating, "控制栏点亮星与磁盘真值不一致");
            const after = ratingSources(h.cardByPhotoId(target.photo.id)).map((source) => `${source.state}:${source.value}`);
            h.deepEqual(after, before, "PNG 来源状态被改写");
            h.assert(h.cardByPhotoId(target.photo.id).photo.sidecar === null
                || h.cardByPhotoId(target.photo.id).photo.sidecar === undefined, "PNG 写入创建了 sidecar");
        },
    },
    {
        id: "RATING-01",
        title: "OPEN-08 重复打开按磁盘真值刷新来源与冲突指示",
        async run(shell, h) {
            const { app } = shell;
            const target = app.state.cards.find((entry) => !hasRatingConflict(entry)
                && entry.photo.sidecar && ratingSources(entry).length >= 3);
            h.assert(target, "harbor 中找不到含 sidecar 的一致组");
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.assert(app.state.toolbar.rating.conflict === false, "一致组误报冲突");
            app.setRatingFilter("conflict");
            await h.tick(40);
            const before = app.state.count;

            const sidecar = target.photo.sidecar;
            const original = sidecar.rating;
            sidecar.rating = original === 5 ? 1 : 5;
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(160);
            h.assert(app.state.toolbar.rating.conflict === true, "刷新后未按磁盘真值显示冲突");
            h.assert(app.state.count === before + 1, `刷新后冲突计数 ${app.state.count} ≠ ${before + 1}`);

            sidecar.rating = original;
            app.openFolder("harbor", { target: target.photo.id });
            await h.tick(120);
            h.assert(app.state.toolbar.rating.conflict === false, "恢复来源后仍显示冲突");
            app.setRatingFilter("all");
            await h.tick(40);
        },
    },
    {
        id: "RATING-01b",
        title: "单一来源仅缺失不报冲突：卡片无警示三角，也不命中「星级冲突」",
        async run(shell, h) {
            const { app } = shell;
            const cards = app.state.cards;
            const single = cards.find((entry) => ratingSources(entry).length === 1
                && representativeRating(entry.photo).state === "missing");
            const group = cards.find((entry) => ratingSources(entry).length > 1
                && ratingSources(entry).every((source) => source.state === "missing"));
            h.assert(single && group, "harbor 缺少单一/多来源缺失样本");

            app.openFolder("harbor", { target: single.photo.id });
            await h.tick(160);
            h.assert(app.state.toolbar.rating.conflict === false, "单一缺失来源被误判为冲突");
            const node = h.filmCardByKey(single.key);
            h.assert(node, "单一缺失卡片未渲染");
            const zero = node.querySelector('.pv-card-star[data-rating="0"]');
            h.assert(!zero.classList.contains("is-conflict"), "单一缺失卡片的 0 号仍是警示三角");
            h.assert(zero.classList.contains("is-clear"), "单一缺失卡片的 0 号没有清零叉");
            h.assert(getComputedStyle(zero.querySelector(".pv-card-warning")).display === "none",
                "单一缺失卡片显示了警示三角");
            h.assert(zero.getAttribute("aria-label") === "无星级",
                `单一缺失 0 号名称是 ${zero.getAttribute("aria-label")}`);

            app.setRatingFilter("conflict");
            await h.tick(40);
            const keys = app.state.cards.map((entry) => entry.key);
            h.assert(!keys.includes(single.key), "单一缺失卡片命中了「星级冲突」");
            h.assert(keys.includes(group.key), "多来源全缺失未命中「星级冲突」");
            app.setRatingFilter("all");
            await h.tick(40);
        },
    },
];

function selectChecks(name) {
    if (!name || name === "all") return CHECKS;
    const wanted = name.toLowerCase();
    if (wanted === "mac") return CHECKS.filter((check) => check.id.endsWith("@mac"));
    const prefix = wanted === "similarity" ? "SIM" : wanted === "sim" ? "SIM" : wanted.toUpperCase();
    return CHECKS.filter((check) => check.id.split("-")[0] === prefix);
}

function createHelpers(shell) {
    const { app } = shell;
    const t = (name) => shell.t(name);
    const state = () => app.state;

    const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

    async function tick(ms = 40) {
        await Promise.resolve();
        await wait(ms);
    }

    async function until(fn, timeout = 5000, interval = 40) {
        const started = performance.now();
        let lastError = null;
        for (;;) {
            try {
                const value = await fn();
                if (value) return value;
            } catch (error) {
                lastError = error;
            }
            if (performance.now() - started > timeout) {
                throw new Error(`等待超时（${timeout}ms）${lastError ? `：${lastError.message}` : ""}`);
            }
            await wait(interval);
        }
    }

    function assert(condition, message) {
        if (!condition) throw new Error(message);
    }

    function deepEqual(actual, expected, message) {
        const left = JSON.stringify(actual);
        const right = JSON.stringify(expected);
        if (left !== right) throw new Error(`${message}：得到 ${left}，期望 ${right}`);
    }

    function dom(selector, root = document) {
        const node = root.querySelector(selector);
        if (!node) throw new Error(`找不到元素：${selector}`);
        return node;
    }

    function domAll(selector, root = document) {
        return [...root.querySelectorAll(selector)];
    }

    function click(node) {
        const rect = node.getBoundingClientRect();
        const x = rect.left + rect.width / 2;
        const y = rect.top + rect.height / 2;
        node.dispatchEvent(new MouseEvent("click", {
            bubbles: true, cancelable: true, detail: 1, view: window, button: 0, clientX: x, clientY: y,
        }));
    }

    function dblclick(node, pointX, pointY) {
        const rect = node.getBoundingClientRect();
        const x = pointX ?? rect.left + rect.width / 2;
        const y = pointY ?? rect.top + rect.height / 2;
        node.dispatchEvent(new MouseEvent("dblclick", {
            bubbles: true, cancelable: true, detail: 2, view: window, button: 0, clientX: x, clientY: y,
        }));
    }

    function keyDown(code, options = {}) {
        const init = {
            code,
            key: KEY_OF[code] ?? code,
            bubbles: true,
            cancelable: true,
            ctrlKey: Boolean(options.ctrl),
            metaKey: Boolean(options.meta),
            shiftKey: Boolean(options.shift),
            altKey: Boolean(options.alt),
            repeat: Boolean(options.repeat),
        };
        const target = options.target ?? window;
        const event = new KeyboardEvent("keydown", init);
        target.dispatchEvent(event);
        return event;
    }

    function keyUp(code, options = {}) {
        const init = {
            code,
            key: KEY_OF[code] ?? code,
            bubbles: true,
            cancelable: true,
            ctrlKey: Boolean(options.ctrl),
            metaKey: Boolean(options.meta),
            shiftKey: Boolean(options.shift),
            altKey: Boolean(options.alt),
        };
        const target = options.target ?? window;
        target.dispatchEvent(new KeyboardEvent("keyup", init));
    }

    function key(code, options = {}) {
        keyDown(code, options);
        if (!options.repeat) keyUp(code, options);
    }

    function wheel(node, options = {}) {
        const event = new Event("wheel", { bubbles: true, cancelable: true });
        const values = {
            deltaX: options.deltaX ?? 0,
            deltaY: options.deltaY ?? 0,
            deltaZ: 0,
            deltaMode: options.deltaMode ?? 0,
            ctrlKey: Boolean(options.ctrlKey),
            shiftKey: Boolean(options.shiftKey),
            altKey: Boolean(options.altKey),
            metaKey: Boolean(options.metaKey),
            wheelDeltaY: options.wheelDeltaY ?? 0,
            clientX: options.x ?? 0,
            clientY: options.y ?? 0,
        };
        for (const [name, value] of Object.entries(values)) {
            Object.defineProperty(event, name, { value, configurable: true });
        }
        node.dispatchEvent(event);
        return event;
    }

    function contextmenu(node, x, y) {
        node.dispatchEvent(new MouseEvent("contextmenu", {
            bubbles: true, cancelable: true, view: window, button: 2, clientX: x, clientY: y,
        }));
    }

    function pointer(node, type, x, y, options = {}) {
        const Ctor = globalThis.PointerEvent ?? MouseEvent;
        node.dispatchEvent(new Ctor(type, {
            bubbles: true,
            cancelable: true,
            view: window,
            clientX: x,
            clientY: y,
            button: options.button ?? 0,
            buttons: options.buttons ?? (type === "pointerup" ? 0 : 1),
            pointerId: options.pointerId ?? 1,
            pointerType: options.pointerType ?? "mouse",
            isPrimary: true,
        }));
    }

    function menu() {
        return document.querySelector(".pv-menu");
    }

    function menuItem(id) {
        return dom(`.pv-menu .pv-menu-item[data-id="${id}"]`);
    }

    async function openMainMenu() {
        const canvas = dom(".pv-photo-canvas");
        const rect = canvas.getBoundingClientRect();
        contextmenu(canvas, rect.left + rect.width / 2, rect.top + rect.height / 2);
        await tick(20);
        assert(menu() !== null, "右键未弹出主图菜单");
    }

    async function openFilter(group) {
        const segment = group ? document.querySelector(`.pv-popup.is-segment[data-group="${group}"]`) : null;
        click(segment && !segment.hidden ? segment : dom(".pv-filter-entry"));
        await tick(20);
        assert(menu() !== null, "点击筛选入口未弹出菜单");
    }

    function filmScroller() {
        return dom(".pv-film-scroll");
    }

    function filmAxis() {
        return state().layout.film?.axis ?? "x";
    }

    function filmOffset(axis = filmAxis()) {
        const node = filmScroller();
        return axis === "x" ? node.scrollLeft : node.scrollTop;
    }

    function filmMaxOffset(axis = filmAxis()) {
        const film = state().layout.film;
        const content = axis === "x" ? film.document.w : film.document.h;
        const view = axis === "x" ? film.scroll.w : film.scroll.h;
        return Math.max(0, content - view);
    }

    function expectedCenter(index, axis = filmAxis()) {
        const film = state().layout.film;
        const frame = film.items[index];
        const view = axis === "x" ? film.scroll.w : film.scroll.h;
        const start = axis === "x" ? frame.x : frame.y;
        return Math.min(Math.max(start + (film.cardMain - view) / 2, 0), filmMaxOffset(axis));
    }

    function filmCards() {
        return domAll(".pv-card", filmScroller());
    }

    function filmCardAt(index) {
        const card = state().cards[index];
        if (!card) return null;
        return filmCardByKey(card.key);
    }

    function filmCardByKey(key) {
        return filmCards().find((node) => node.dataset.key === key) ?? null;
    }

    function cardIndex(photoId) {
        return state().cards.findIndex((card) => card.photo.id === photoId || card.companions.some((photo) => photo.id === photoId));
    }

    function cardByPhotoId(photoId) {
        const card = state().cards.find((entry) => entry.photo.id === photoId || entry.companions.some((photo) => photo.id === photoId));
        if (!card) throw new Error(`列表中没有照片 ${photoId}`);
        return card;
    }

    function currentFilmKey() {
        const surface = document.querySelector(".pv-film-scroll .pv-card-surface.is-current");
        return surface ? surface.closest(".pv-card").dataset.key : null;
    }

    function harborPhotos() {
        const folder = shell.library.folders.find((entry) => entry.id === "harbor");
        return folder ? folder.photos : [];
    }

    function harborPhoto(predicate) {
        return harborPhotos().find(predicate) ?? null;
    }

    function ratingButton(value) {
        return dom(`.pv-control-rating-button[data-rating="${value}"]`);
    }

    function photoCanvas() {
        return dom(".pv-photo-canvas");
    }

    function paneRect(name) {
        const selector = { file: ".pv-pane-file", photo: ".pv-pane-photo", analysis: ".pv-pane-analysis", control: ".pv-pane-control" }[name];
        return dom(selector).getBoundingClientRect();
    }

    async function closeOverlays() {
        const shield = document.querySelector(".pv-menu-shield");
        if (shield) pointer(shield, "pointerdown", 1, 1);
        const popover = document.querySelector(".pv-rating-sources");
        if (popover) {
            const host = document.querySelector(".pv-photo-canvas") ?? document.querySelector(".pv-window");
            pointer(host, "pointerdown", 1, 1);
        }
        const picker = document.querySelector(".pv-picker:not([hidden])");
        if (picker) {
            const cancel = picker.querySelector(".pv-picker-button:not(.is-primary)");
            if (cancel) click(cancel);
        }
        await Promise.resolve();
    }

    async function reset() {
        // 检查统一按 Ctrl 解码，因此关闭 Apple 键盘映射，避免 ⌘/⌃ 互换。
        shell.setReducedMotion(true);
        await closeOverlays();
        shell.setSafeArea(null);
        const patch = {
            layoutMode: "auto",
            showRating: true,
            showNavigationButtons: true,
            showZoomIndicator: true,
            sameNameAsOne: true,
            analysisImmediateCvCompute: false,
            appleKeyboard: false,
        };
        // EDITION-06：标准版保留不可见的 DINO/相似值，不在检查重置时改写。
        if (app.capabilities.dino) patch.analysisImmediateDinoCompute = false;
        if (app.capabilities.similarity) {
            patch.similarityPanelExpanded = false;
            patch.similarityThreshold = 0.85;
            patch.similarityMaxResults = 8;
        }
        app.updateSettings(patch);
        app.setSort("taken", "asc");
        app.setRatingFilters(["all"]);
        if (app.state.panes.analysis) app.toggleAnalysis();
        if (app.state.panes.exif === false) app.toggleExif();
        if (!app.state.panes.film) app.toggleFilmbar();
        if (!app.state.panes.control) app.toggleControlbar();
        if (app.capabilities.similarity && app.settings.similarityPanelExpanded) app.setSimilarityExpanded(false);
        shell.setWindowSize(1200, 850);
        // OPEN-08：同一文件夹重开保持当前照片；检查统一从已提取、有相似伙伴的首张开始，避免上一检查的残留状态。
        app.openFolder("harbor");
        await tick(40);
        const candidates = app.state.cards.filter((card) => card.photo.extracted);
        const first = candidates.find((card) => candidates.some((other) => other.key !== card.key
            && other.photo.scene?.base === card.photo.scene?.base)) ?? candidates[0] ?? app.state.cards[0];
        app.openFolder("harbor", { target: first ? first.photo.id : undefined });
        await tick(80);
        if (!app.state.viewport.isFit) app.fit();
        await tick(40);
    }

    async function restore() {
        shell.setReducedMotion(true);
        await closeOverlays();
        shell.setWindowSize(1200, 850);
        if (!app.state.viewport.isFit) app.fit();
        await tick(20);
    }

    return {
        state, wait, tick, until, assert, deepEqual, dom, domAll, click, dblclick,
        key, keyDown, keyUp, wheel, contextmenu, pointer,
        menu, menuItem, openMainMenu, openFilter,
        filmScroller, filmOffset, filmMaxOffset, expectedCenter, filmCardAt, filmCardByKey, filmCards,
        cardIndex, cardByPhotoId, currentFilmKey,
        harborPhotos, harborPhoto, ratingButton, photoCanvas, paneRect,
        reset, restore,
    };
}

function createOverlay() {
    const root = document.createElement("div");
    root.id = "pv-check-overlay";
    root.style.cssText = [
        "position:fixed", "left:8px", "top:8px", "z-index:2147483647",
        "max-width:680px", "max-height:94vh", "overflow:hidden",
        "background:rgba(8,10,14,0.9)", "color:#e8edf4",
        "font:11px/1.5 ui-monospace,SFMono-Regular,Menlo,monospace",
        "padding:8px 10px", "border-radius:6px", "white-space:pre-wrap",
        "pointer-events:none", "box-shadow:0 6px 24px rgba(0,0,0,0.45)",
    ].join(";");
    document.body.append(root);
    return {
        update(lines) {
            root.textContent = lines.join("\n");
        },
        remove() {
            root.remove();
        },
    };
}

export async function runChecks(name, shell) {
    const selected = selectChecks(name);
    const overlay = createOverlay();
    const helpers = createHelpers(shell);
    const results = [];
    const summary = () => ({
        name,
        total: selected.length,
        pass: results.filter((entry) => entry.ok).length,
        fail: results.filter((entry) => !entry.ok).length,
        done: results.length,
        running: results.length < selected.length,
        results,
    });

    if (selected.length === 0) {
        const message = `未知检查：${name}（可用：all、${MODULES.join("、")}）`;
        overlay.update([`PV CHECK ${name}`, message]);
        globalThis.pvCheckResult = { pass: 0, fail: 0, results: [], error: message };
        console.error(message);
        return globalThis.pvCheckResult;
    }

    const render = (current) => {
        const data = summary();
        const lines = [`PV CHECK ${name}   ${data.done}/${data.total}   PASS ${data.pass}  FAIL ${data.fail}`];
        if (current) lines.push(`> ${current.id} ${current.title}`);
        for (const entry of results) {
            if (entry.ok) continue;
            lines.push(`✗ ${entry.id} ${entry.title}`);
            lines.push(`  ${entry.error}`);
        }
        const passed = results.filter((entry) => entry.ok);
        if (passed.length > 0) {
            lines.push(`✓ ${passed.slice(-12).map((entry) => entry.id).join(" ")}${passed.length > 12 ? " …" : ""}`);
        }
        overlay.update(lines);
        globalThis.pvCheckResult = data;
    };

    render(null);
    for (const check of selected) {
        render(check);
        let entry;
        try {
            await helpers.reset();
            await check.run(shell, helpers);
            entry = { id: check.id, title: check.title, ok: true, error: null };
        } catch (error) {
            entry = { id: check.id, title: check.title, ok: false, error: error && error.message ? error.message : String(error) };
            console.error(`[${check.id}] ${check.title}`, error);
        } finally {
            try {
                await helpers.restore();
            } catch (error) {
                console.error("恢复场景失败", error);
            }
        }
        results.push(entry);
        render(null);
    }

    shell.setReducedMotion(null);
    render(null);
    console.table(results.map((entry) => ({ id: entry.id, ok: entry.ok, error: entry.error ?? "" })));
    document.title = `PV CHECK ${summary().pass}/${selected.length}`;
    globalThis.pvCheckResult = summary();
    return globalThis.pvCheckResult;
}
