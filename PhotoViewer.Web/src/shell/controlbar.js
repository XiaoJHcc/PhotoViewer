import { el, place, touches } from "./dom.js";
import { icon } from "./icons.js";
import { tooltipText } from "../core/input.js";
import { controlRatingPopoverDirection } from "../core/layout/ratingpopover.js";
import { compactRatingGlyphCenters, resolveCompactRatingStyle } from "../core/layout/controlbar.js";
import { formatPlural, getString } from "../strings.g.js";

const REGIONS = ["layout", "toolbar", "current", "settings", "panes", "window", "viewport"];
const RATING_COUNT = 6;
const GROUP_ORDER = ["rating", "command"];

const COMMAND_ICONS = {
    Open: "command.open",
    Previous: "command.previous",
    Next: "command.next",
    Exchange: "command.exchange",
    Fit: "command.fit",
    ZoomInPreset: "command.zoomIn",
    ZoomOutPreset: "command.zoomOut",
    ZoomInScale: "command.zoomIn",
    ZoomOutScale: "command.zoomOut",
    SetRating0: "rating.clear",
    SetRating1: "filter.rating1",
    SetRating2: "filter.rating2",
    SetRating3: "filter.rating3",
    SetRating4: "filter.rating4",
    SetRating5: "filter.rating5",
    ToggleAnalysisView: "command.analysis",
    ToggleEnhance: "command.enhance",
};

function commandGlyph(command) {
    const id = COMMAND_ICONS[command];
    return id ? icon(id, "pv-command-icon") : null;
}

function createStarGlyph() {
    return [
        icon("rating.star", "pv-rating-glyph pv-rating-outline"),
        icon("rating.starFilled", "pv-rating-glyph pv-rating-solid"),
    ];
}

function createClearGlyph() {
    return icon("rating.clear", "pv-rating-glyph pv-rating-clear");
}

function createConflictGlyph() {
    return icon("rating.warning", "pv-rating-glyph pv-rating-conflict");
}

// RATING-07：紧凑态星簇的字形与层级：冲突三角在上，其后 1→5 号星依次压在下层。
function createCompactGlyph(value) {
    const glyph = el("span", { class: "pv-rating-compact-glyph", "aria-hidden": "true" });
    glyph.dataset.rating = String(value);
    glyph.style.zIndex = String(value === 0 ? RATING_COUNT : RATING_COUNT - value);
    if (value === 0) {
        glyph.classList.add("is-conflict");
        glyph.append(icon("rating.warning", "pv-rating-compact-icon pv-rating-compact-warning"));
    } else {
        glyph.append(
            icon("rating.star", "pv-rating-compact-icon pv-rating-compact-outline"),
            icon("rating.starFilled", "pv-rating-compact-icon pv-rating-compact-solid"),
        );
    }
    return glyph;
}

function coordinateOf(axis, child) {
    return axis === "vertical" ? child.y : child.x;
}

function visualOrder(group, axis) {
    return group.children.slice().sort((a, b) => coordinateOf(axis, a) - coordinateOf(axis, b));
}

function reorder(container, nodes) {
    const current = Array.from(container.children);
    if (current.length === nodes.length && current.every((node, index) => node === nodes[index])) return;
    for (const node of nodes) container.append(node);
}

export function mountControlBar(host, ctx) {
    const { app, t } = ctx;
    const scroll = el("div", {
        class: "pv-control-scroll is-row",
        role: "group",
        "aria-label": getString("toolbar.region"),
    });
    const documentLayer = el("div", { class: "pv-control-document" });
    const indicator = el("div", { class: "pv-control-indicator", "aria-hidden": "true" });
    indicator.hidden = true;
    const phoneLayer = el("div", { class: "pv-control-phone" });
    phoneLayer.hidden = true;
    const exifHost = el("div", { class: "pv-control-exif-host" });
    const navCapsule = el("div", {
        class: "pv-control-capsule is-nav pv-glass",
        role: "group",
        "aria-label": getString("toolbar.previousNext"),
    });
    const commandCapsule = el("div", {
        class: "pv-control-capsule is-command pv-glass",
        role: "group",
        "aria-label": getString("toolbar.commands"),
    });
    navCapsule.hidden = true;
    commandCapsule.hidden = true;
    phoneLayer.append(navCapsule, commandCapsule);
    scroll.append(documentLayer);
    documentLayer.append(exifHost);
    host.append(scroll, indicator, phoneLayer);

    const groups = new Map();
    const ratingButtons = [];
    const commandButtons = new Map();
    const compactTrigger = el("button", {
        type: "button",
        class: "pv-rating-compact-trigger",
        "aria-haspopup": "dialog",
    });
    const compactGlyphs = [];
    for (let value = 0; value < RATING_COUNT; value += 1) {
        const glyph = createCompactGlyph(value);
        compactGlyphs.push(glyph);
        compactTrigger.append(glyph);
    }
    // RATING-07：紧凑态图标加数字模式（星簇步长低于 rating.compact.clusterMinStep 时启用）。
    const compactBadge = el("span", { class: "pv-rating-compact-badge", "aria-hidden": "true" });
    compactBadge.hidden = true;
    const compactBadgeIcon = el("span", { class: "pv-rating-compact-badge-icon" }, [
        icon("rating.warning", "pv-rating-compact-icon pv-rating-compact-warning"),
        icon("rating.star", "pv-rating-compact-icon pv-rating-compact-outline"),
        icon("rating.starFilled", "pv-rating-compact-icon pv-rating-compact-solid"),
    ]);
    const compactBadgeDigit = el("span", { class: "pv-rating-compact-badge-digit" });
    compactBadgeDigit.hidden = true;
    compactBadge.append(compactBadgeIcon, compactBadgeDigit);
    compactTrigger.append(compactBadge);
    let layoutRef = null;
    let metrics = null;
    let drag = null;
    let ratingConflict = false;
    let phoneMode = false;
    let compactPreview = null;
    let compactState = null;

    function ensureGroup(kind) {
        let node = groups.get(kind);
        if (!node) {
            node = el("div", { class: `pv-control-group pv-control-${kind}` });
            node.setAttribute("role", "group");
            node.setAttribute("aria-label", kind === "rating"
                ? getString("rating.popupTitle")
                : getString("toolbar.commands"));
            if (kind === "rating") node.classList.add("pv-control-rating", "pv-glass");
            groups.set(kind, node);
            documentLayer.append(node);
        }
        return node;
    }

    function createRatingButton(value) {
        const label = value === 0
            ? getString("rating.state.missing")
            : formatPlural("format.starCount", value);
        const glyph = value === 0
            ? [createClearGlyph(), createConflictGlyph()]
            : createStarGlyph();
        const button = el("button", {
            type: "button",
            class: value === 0 ? "pv-control-rating-button is-clear" : "pv-control-rating-button is-off",
            "aria-label": label,
            "data-tooltip": label,
        }, glyph);
        button.dataset.rating = String(value);
        button.setAttribute("aria-pressed", "false");
        button.addEventListener("click", (event) => {
            if (value === 0 && app.state.toolbar.rating.conflict) {
                if (ctx.ratingPopover?.isOpenFor?.(button)) {
                    ctx.ratingPopover.close();
                    return;
                }
                ctx.ratingPopover?.openFromControl?.(button, {
                    axis: layoutRef?.axis ?? "horizontal",
                    keyboard: event.detail === 0,
                });
                return;
            }
            app.rate(undefined, value);
        });
        return button;
    }

    function commandTooltip(command) {
        const row = app.settings.hotkeys.find((entry) => entry.command === command);
        if (!row) return command;
        const bindings = { primary: row.primary ?? null, secondary: row.secondary ?? null };
        return tooltipText(command, row.name, { bindingsOf: () => bindings }, {
            apple: app.settings.appleKeyboard,
        });
    }

    function createCommandButton(command) {
        const glyph = commandGlyph(command);
        const button = el("button", { type: "button", class: "pv-control-command-button pv-glass" });
        if (glyph) button.append(glyph);
        button.dataset.command = command;
        button.dataset.tooltip = commandTooltip(command);
        button.setAttribute("aria-label", button.dataset.tooltip);
        button.addEventListener("click", () => app.runCommand(command));
        return button;
    }

    function ensureCommand(command) {
        let button = commandButtons.get(command);
        if (!button) {
            button = createCommandButton(command);
            commandButtons.set(command, button);
        }
        return button;
    }

    for (let value = 0; value < RATING_COUNT; value += 1) {
        ratingButtons.push(createRatingButton(value));
    }

    compactTrigger.addEventListener("click", (event) => {
        const rating = app.state.toolbar.rating;
        if (!rating.enabled) return;
        if (ctx.ratingPopover?.isOpenFor?.(compactTrigger)) {
            ctx.ratingPopover.close();
            return;
        }
        const keyboard = event.detail === 0;
        if (rating.conflict) {
            ctx.ratingPopover?.openFromControl?.(compactTrigger, {
                axis: layoutRef?.axis ?? "horizontal",
                keyboard,
            });
        } else {
            ctx.ratingPopover?.openSelector?.(compactTrigger, {
                keyboard,
                onPreview(value) {
                    compactPreview = value == null ? null : value;
                    if (compactState) renderCompactVisual(compactState);
                },
            });
        }
    });

    // RATING-04：冲突标签与 0 号槽位形状每次同步，宽/手机形态往返不残留旧状态。
    function applyRatingConflict(conflict) {
        ratingConflict = Boolean(conflict);
        const zero = ratingButtons[0];
        zero.classList.toggle("is-conflict", ratingConflict);
        zero.classList.toggle("is-clear", !ratingConflict);
        const label = ratingConflict
            ? getString("filter.rating.conflict")
            : getString("rating.state.missing");
        zero.setAttribute("aria-label", label);
        zero.dataset.tooltip = label;
        compactTrigger.classList.toggle("is-conflict", ratingConflict);
    }

    function renderCompactVisual({ length, conflict, value, axis }) {
        const effectiveValue = compactPreview ?? value;
        const style = resolveCompactRatingStyle(length, conflict, t);
        const isBadge = style === "badge";
        compactTrigger.dataset.compactStyle = style;
        compactTrigger.classList.toggle("is-badge", isBadge);
        compactTrigger.classList.toggle("is-vertical", axis === "vertical");
        if (isBadge) {
            for (const glyph of compactGlyphs) glyph.hidden = true;
            compactBadge.hidden = false;
            const display = Math.max(0, Math.min(RATING_COUNT - 1, Math.trunc(effectiveValue || 0)));
            const showDigit = display > 0;
            compactBadge.classList.toggle("is-conflict", conflict);
            compactBadge.classList.toggle("is-on", !conflict && showDigit);
            compactBadge.classList.toggle("is-off", !conflict && !showDigit);
            compactBadgeDigit.hidden = !showDigit;
            if (showDigit) compactBadgeDigit.textContent = String(display);
            return;
        }
        compactBadge.hidden = true;
        const centers = new Map(
            compactRatingGlyphCenters(length, conflict, axis, t).map((entry) => [entry.value, entry.main]),
        );
        for (const glyph of compactGlyphs) {
            const itemValue = Number(glyph.dataset.rating);
            if (itemValue === 0) {
                glyph.hidden = !conflict;
            } else {
                glyph.hidden = false;
                const on = !conflict && effectiveValue >= itemValue;
                glyph.classList.toggle("is-on", on);
                glyph.classList.toggle("is-off", !on);
            }
            const main = centers.get(itemValue) ?? length / 2;
            glyph.style.left = axis === "vertical" ? "50%" : `${main}px`;
            glyph.style.top = axis === "vertical" ? `${main}px` : "50%";
        }
    }

    // RATING-07：紧凑态整颗胶囊是一个入口，内部五颗星按胶囊两端半圆圆心等距排布。
    function updateCompactRating(container, visual, rating, axis) {
        container.classList.add("is-compact");
        if (compactTrigger.parentNode !== container) container.append(compactTrigger);
        compactTrigger.hidden = false;
        for (const button of ratingButtons) {
            if (button.parentNode !== container) container.insertBefore(button, compactTrigger);
            button.hidden = true;
        }
        compactTrigger.disabled = !rating.enabled;
        const conflict = Boolean(rating.conflict);
        const label = conflict
            ? getString("filter.rating.conflict")
            : (rating.value > 0
                ? formatPlural("format.starCount", rating.value)
                : getString("rating.state.missing"));
        compactTrigger.setAttribute("aria-label", label);
        compactTrigger.dataset.tooltip = label;
        const length = Math.max(0, axis === "vertical" ? visual.h : visual.w);
        if (!ctx.ratingPopover?.isOpenFor?.(compactTrigger)) compactPreview = null;
        compactState = { length, conflict, value: rating.value, axis };
        renderCompactVisual(compactState);
        syncRatingPressed(rating);
    }

    function placeRatingChild(button, child) {
        place(button, child);
        // TOOLBAR-10：悬停/按下的内切正圆直径取槽位短边，紧凑槽也不越出。
        button.style.setProperty("--pv-rating-slot", `${Math.min(child.w, child.h)}px`);
    }

    function ratingFrame(group, axis) {
        // TOOLBAR-02：分组在交叉轴被拉到该列最大长度，评分胶囊自身仍是 shell.glass.button.size 见方并居中。
        const size = t("shell.glass.button.size");
        const first = group.children[0];
        if (axis === "vertical" && group.w > size) {
            return { frame: { x: group.x + (first?.x ?? 0), y: group.y, w: size, h: group.h }, offset: first?.x ?? 0 };
        }
        if (axis === "horizontal" && group.h > size) {
            return { frame: { x: group.x, y: group.y + (first?.y ?? 0), w: group.w, h: size }, offset: first?.y ?? 0 };
        }
        return { frame: group, offset: 0 };
    }

    function syncRatingPressed(rating) {
        const conflict = Boolean(rating.conflict);
        for (let value = 0; value < RATING_COUNT; value += 1) {
            const pressed = value === 0 ? rating.value === 0 && !conflict : rating.value >= value;
            ratingButtons[value].setAttribute("aria-pressed", pressed ? "true" : "false");
        }
    }

    function updateRating(container, group, rating, axis) {
        // TOOLBAR-03：宽形态恒为展开态；从手机形态回来时收起紧凑入口。
        container.classList.remove("is-compact");
        compactTrigger.hidden = true;
        const order = visualOrder(group, axis);
        const { frame, offset } = ratingFrame(group, axis);
        place(container, frame);
        for (const child of order) {
            const button = ratingButtons[child.index];
            if (!button) continue;
            const local = axis === "vertical"
                ? { ...child, x: child.x - offset }
                : { ...child, y: child.y - offset };
            placeRatingChild(button, local);
        }
        reorder(container, order.map((child) => ratingButtons[child.index]).filter(Boolean));
        for (let value = 0; value < RATING_COUNT; value += 1) {
            ratingButtons[value].disabled = !rating.enabled;
        }
        syncRatingPressed(rating);
        applyRatingConflict(rating.conflict);
        for (let value = 1; value < RATING_COUNT; value += 1) {
            const on = rating.value >= value;
            ratingButtons[value].classList.toggle("is-on", on);
            ratingButtons[value].classList.toggle("is-off", !on);
        }
    }

    function updateCommandButton(button, item) {
        button.dataset.tooltip = item.tooltip;
        button.setAttribute("aria-label", item.tooltip);
        button.disabled = item.enabled === false;
        if ("active" in item) button.setAttribute("aria-pressed", item.active ? "true" : "false");
        else button.removeAttribute("aria-pressed");
    }

    function updateCommands(container, group, commands, axis) {
        const order = visualOrder(group, axis);
        const used = new Set();
        for (const child of order) {
            const item = commands[child.index];
            if (!item) continue;
            const button = ensureCommand(item.command);
            used.add(button);
            button.hidden = false;
            place(button, child);
            updateCommandButton(button, item);
        }
        for (const button of commandButtons.values()) {
            if (!used.has(button) && !phoneMode) button.hidden = true;
        }
        const nodes = order
            .map((child) => commands[child.index])
            .filter(Boolean)
            .map((item) => ensureCommand(item.command));
        reorder(container, nodes);
    }

    function placeSlotRating(slot, rating, axis) {
        const group = ensureGroup("rating");
        if (phoneMode && group.parentNode !== phoneLayer) phoneLayer.append(group);
        group.hidden = false;
        const visual = slot.visual ?? slot;
        place(group, visual);
        for (let value = 0; value < RATING_COUNT; value += 1) ratingButtons[value].disabled = !rating.enabled;
        applyRatingConflict(rating.conflict);
        if (!(visual.w > 0 && visual.h > 0)) {
            // 极端小屏里评分槽被压到零长：保留语义同步，不把入口重新显示成旧尺寸。
            group.hidden = true;
            compactTrigger.hidden = true;
            return;
        }
        if (slot.compact) {
            updateCompactRating(group, visual, rating, axis);
            return;
        }
        group.classList.remove("is-compact");
        compactTrigger.hidden = true;
        const pseudo = { children: slot.children ?? [] };
        const order = visualOrder(pseudo, axis);
        for (const child of order) {
            const button = ratingButtons[child.index];
            if (button) {
                button.hidden = false;
                placeRatingChild(button, child);
            }
        }
        reorder(group, order.map((child) => ratingButtons[child.index]).filter(Boolean));
        syncRatingPressed(rating);
        for (let value = 1; value < RATING_COUNT; value += 1) {
            const on = rating.value >= value;
            ratingButtons[value].classList.toggle("is-on", on);
            ratingButtons[value].classList.toggle("is-off", !on);
        }
    }

    function capsuleRect(slots) {
        if (!slots.length) return null;
        const x = Math.min(...slots.map((slot) => slot.x));
        const y = Math.min(...slots.map((slot) => slot.y));
        const w = Math.max(...slots.map((slot) => slot.x + slot.w)) - x;
        const h = Math.max(...slots.map((slot) => slot.y + slot.h)) - y;
        return { x, y, w, h };
    }

    // SHELL-08/09：手机命令是同一胶囊里的独立动作按钮，按主轴顺序排列，不是分段选择控件。
    function clearCapsuleSegments(capsule, keep) {
        for (const node of [...capsule.children]) {
            if (!node.classList.contains("pv-control-command-button") || keep?.has(node)) continue;
            node.classList.remove("is-capsule-segment");
            node.hidden = true;
            node.remove();
        }
    }

    function placeCapsule(capsule, slots, commands, axis, items) {
        const rect = capsuleRect(slots);
        if (!rect) {
            clearCapsuleSegments(capsule);
            capsule.hidden = true;
            for (const command of commands) ensureCommand(command).hidden = true;
            return;
        }
        capsule.hidden = false;
        place(capsule, rect);
        const ordered = slots.slice().sort((a, b) => coordinateOf(axis, a) - coordinateOf(axis, b));
        const buttons = commands.map((command) => ensureCommand(command));
        clearCapsuleSegments(capsule, new Set(buttons));
        for (const slot of ordered) {
            const button = buttons[slot.index];
            if (!button) continue;
            button.hidden = false;
            button.classList.add("is-capsule-segment");
            if (button.parentNode !== capsule) capsule.append(button);
            place(button, { x: slot.x - rect.x, y: slot.y - rect.y, w: slot.w, h: slot.h });
            updateCommandButton(button, items[slot.index]);
        }
        reorder(capsule, ordered.map((slot) => buttons[slot.index]).filter(Boolean));
    }

    function applyPhone(layout, state) {
        phoneMode = true;
        layoutRef = layout;
        scroll.hidden = true;
        phoneLayer.hidden = false;
        indicator.hidden = true;
        const ratingNode = groups.get("rating");
        if (ratingNode && ratingNode.parentNode !== phoneLayer) phoneLayer.append(ratingNode);
        if (exifHost.parentNode !== phoneLayer) phoneLayer.append(exifHost);
        const slots = layout.slots ?? {};
        const rating = state.toolbar.rating;
        const configured = new Map(state.toolbar.commands.map((item) => [item.command, item]));
        const commandItem = (command) => configured.get(command) ?? {
            command,
            name: app.settings.hotkeys.find((row) => row.command === command)?.name ?? command,
            enabled: command === "Open" || Boolean(state.photo),
            tooltip: commandTooltip(command),
        };
        const phoneCommands = state.toolbar.phoneCommands ?? [];
        if (slots.rating && rating.visible) placeSlotRating(slots.rating, rating, layout.axis);
        else if (groups.get("rating")) groups.get("rating").hidden = true;
        if (navCapsule.parentNode !== phoneLayer) phoneLayer.append(navCapsule);
        if (commandCapsule.parentNode !== phoneLayer) phoneLayer.append(commandCapsule);

        if (slots.previous && slots.next) {
            placeCapsule(navCapsule, [
                { ...slots.previous, index: 0 },
                { ...slots.next, index: 1 },
            ], ["Previous", "Next"], "horizontal", [commandItem("Previous"), commandItem("Next")]);
        } else {
            placeCapsule(navCapsule, [], ["Previous", "Next"], "horizontal", []);
        }

        const commandSlots = slots.commandSegments ?? [];
        const visible = phoneCommands.slice(0, commandSlots.length);
        if (commandSlots.length === 1 && visible.length === 1) {
            // SHELL-08：只剩一个可选命令时使用独立整圆玻璃按钮，状态层铺满整圆。
            commandCapsule.hidden = true;
            clearCapsuleSegments(commandCapsule);
            const button = ensureCommand(visible[0].command);
            button.hidden = false;
            button.classList.remove("is-capsule-segment");
            if (button.parentNode !== phoneLayer) phoneLayer.append(button);
            place(button, commandSlots[0]);
            updateCommandButton(button, visible[0]);
        } else {
            placeCapsule(
                commandCapsule,
                commandSlots.slice(0, visible.length),
                visible.map((item) => item.command),
                layout.axis,
                visible,
            );
        }

        const used = new Set(visible.map((item) => item.command));
        if (!navCapsule.hidden) {
            used.add("Previous");
            used.add("Next");
        }
        for (const [command, button] of commandButtons) {
            if (used.has(command)) continue;
            button.hidden = true;
            button.classList.remove("is-capsule-segment");
        }
        for (const node of groups.values()) {
            if (node !== groups.get("rating")) node.hidden = true;
        }
        const ratingGroup = groups.get("rating");
        if (ratingGroup) {
            const visual = slots.rating?.visual ?? slots.rating;
            ratingGroup.hidden = !(rating.visible && visual && visual.w > 0 && visual.h > 0);
        }
    }

    function applyWide(layout, state) {
        phoneMode = false;
        scroll.hidden = false;
        phoneLayer.hidden = true;
        navCapsule.hidden = true;
        commandCapsule.hidden = true;
        for (const button of commandButtons.values()) button.classList.remove("is-capsule-segment");
        if (exifHost.parentNode !== documentLayer) documentLayer.append(exifHost);
        layoutRef = layout;
        const vertical = layout.axis === "vertical";
        scroll.classList.toggle("is-row", !vertical);
        scroll.classList.toggle("is-col", vertical);
        documentLayer.style.width = `${layout.document.w}px`;
        documentLayer.style.height = `${layout.document.h}px`;
        const seen = new Set();
        for (const group of layout.groups) {
            if (group.kind === "exif") continue;
            const node = ensureGroup(group.kind);
            node.hidden = false;
            seen.add(group.kind);
            if (group.kind === "rating") updateRating(node, group, state.toolbar.rating, layout.axis);
            else {
                place(node, group);
                updateCommands(node, group, state.toolbar.commands, layout.axis);
            }
        }
        for (const [kind, node] of groups) {
            if (!seen.has(kind)) node.hidden = true;
            if (node.parentNode !== documentLayer) documentLayer.append(node);
        }
        reorder(documentLayer, GROUP_ORDER.map((kind) => groups.get(kind)).filter(Boolean));
        clampScroll();
        updateIndicator();
    }

    function clampScroll() {
        const width = documentLayer.offsetWidth;
        const height = documentLayer.offsetHeight;
        const maxX = Math.max(0, width - scroll.clientWidth);
        const maxY = Math.max(0, height - scroll.clientHeight);
        if (scroll.scrollLeft > maxX) scroll.scrollLeft = maxX;
        if (scroll.scrollTop > maxY) scroll.scrollTop = maxY;
    }

    function updateIndicator() {
        const layout = layoutRef;
        if (!layout || phoneMode) return;
        const width = scroll.clientWidth;
        const height = scroll.clientHeight;
        const doc = layout.document;
        const maxX = Math.max(0, doc.w - width);
        const maxY = Math.max(0, doc.h - height);
        const pad = t("scrollbar.inset");
        const margin = t("scrollbar.margin");
        const thickness = t("scrollbar.thickness");
        const minLength = t("scrollbar.thumb.minLength");
        if (layout.axis === "horizontal" && maxX > 0) {
            const track = Math.max(0, width - pad * 2);
            const thumb = Math.min(track, Math.max(minLength, track * width / doc.w));
            const offset = maxX > 0 ? scroll.scrollLeft / maxX : 0;
            metrics = { axis: "horizontal", max: maxX, track, thumb };
            indicator.hidden = false;
            Object.assign(indicator.style, {
                left: `${pad + offset * (track - thumb)}px`,
                top: `${height - margin - thickness}px`,
                width: `${thumb}px`,
                height: `${thickness}px`,
            });
            return;
        }
        if (layout.axis === "vertical" && maxY > 0) {
            const track = Math.max(0, height - pad * 2);
            const thumb = Math.min(track, Math.max(minLength, track * height / doc.h));
            const offset = maxY > 0 ? scroll.scrollTop / maxY : 0;
            metrics = { axis: "vertical", max: maxY, track, thumb };
            indicator.hidden = false;
            Object.assign(indicator.style, {
                left: `${width - margin - thickness}px`,
                top: `${pad + offset * (track - thumb)}px`,
                width: `${thickness}px`,
                height: `${thumb}px`,
            });
            return;
        }
        metrics = null;
        indicator.hidden = true;
    }

    const onScroll = () => updateIndicator();
    const onWheel = (event) => {
        if (!layoutRef || phoneMode || layoutRef.axis !== "horizontal" || event.ctrlKey) return;
        const max = scroll.scrollWidth - scroll.clientWidth;
        if (max <= 0) return;
        const unit = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? scroll.clientWidth : 1;
        const delta = (Math.abs(event.deltaX) > Math.abs(event.deltaY) ? event.deltaX : event.deltaY) * unit;
        if (!delta) return;
        const before = scroll.scrollLeft;
        scroll.scrollLeft = Math.min(max, Math.max(0, before + delta));
        if (scroll.scrollLeft !== before) event.preventDefault();
    };
    scroll.addEventListener("scroll", onScroll, { passive: true });
    scroll.addEventListener("wheel", onWheel, { passive: false });

    const onIndicatorDown = (event) => {
        if (!metrics || event.button !== 0) return;
        drag = {
            pointerId: event.pointerId,
            start: metrics.axis === "horizontal" ? event.clientX : event.clientY,
            offset: metrics.axis === "horizontal" ? scroll.scrollLeft : scroll.scrollTop,
        };
        indicator.classList.add("is-dragging");
        indicator.setPointerCapture(event.pointerId);
        event.preventDefault();
    };
    const onIndicatorMove = (event) => {
        if (!drag || !metrics || event.pointerId !== drag.pointerId) return;
        const range = metrics.track - metrics.thumb;
        if (range <= 0) return;
        const current = metrics.axis === "horizontal" ? event.clientX : event.clientY;
        const value = drag.offset + (current - drag.start) / range * metrics.max;
        const next = Math.min(metrics.max, Math.max(0, value));
        if (metrics.axis === "horizontal") scroll.scrollLeft = next;
        else scroll.scrollTop = next;
    };
    const onIndicatorUp = (event) => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        if (indicator.hasPointerCapture(event.pointerId)) indicator.releasePointerCapture(event.pointerId);
        indicator.classList.remove("is-dragging");
        drag = null;
    };
    indicator.addEventListener("pointerdown", onIndicatorDown);
    indicator.addEventListener("pointermove", onIndicatorMove);
    indicator.addEventListener("pointerup", onIndicatorUp);
    indicator.addEventListener("pointercancel", onIndicatorUp);

    function update(state, regions) {
        if (!touches(regions, ...REGIONS)) return;
        const layout = state.layout && state.layout.control;
        if (!layout) return;
        if (layout.mode === "phone") applyPhone(layout, state);
        else applyWide(layout, state);
    }

    function destroy() {
        scroll.removeEventListener("scroll", onScroll);
        scroll.removeEventListener("wheel", onWheel);
        indicator.removeEventListener("pointerdown", onIndicatorDown);
        indicator.removeEventListener("pointermove", onIndicatorMove);
        indicator.removeEventListener("pointerup", onIndicatorUp);
        indicator.removeEventListener("pointercancel", onIndicatorUp);
        scroll.remove();
        indicator.remove();
    }

    return { update, destroy, exifHost };
}
