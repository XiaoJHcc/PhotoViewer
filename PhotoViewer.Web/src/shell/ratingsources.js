/**
 * 星级弹窗与来源浮窗（RATING-04/07）。
 * 卡片长按与控制栏冲突入口展示组内全部实际来源；点击任一条目的星或清零叉都走
 * app.rate 的整组写入，不单独写某一来源。
 *
 * 打开期间跟随 app 状态刷新条目；写入成功且冲突解除才关闭，失败保留并显示刷新后的来源。
 * Esc、外部点击、切图、入口隐藏/移除、布局重排、胶片栏/控制栏滚动、菜单或下拉打开时关闭。
 */
import { el, setText } from "./dom.js";
import { icon } from "./icons.js";
import { hasRatingConflict, ratingSources, representativeRating } from "../core/rating.js";
import { formatTakenShort } from "../core/exifformat.js";
import { formatPlural, getString } from "../strings.g.js";
import {
    RATING_SELECTOR_COUNT,
    placeRatingSources,
    placeRatingSelector,
    ratingSelectorMetrics,
    ratingSourcesMetrics,
    resolveRatingSourcesDirection,
    controlRatingPopoverDirection,
} from "../core/layout/ratingpopover.js";

function badgeTextOf(source) {
    if (source.kind === "sidecar") return "XMP";
    const ext = String(source.photo?.ext ?? "").replace(/^\./, "").toUpperCase();
    return ext || source.type;
}

function setPressed(button, pressed) {
    button.setAttribute("aria-pressed", pressed ? "true" : "false");
}

export function mountRatingPopover(host, ctx) {
    const { app, t, measureText } = ctx;
    const metrics = ratingSourcesMetrics(t);
    let current = null;
    let external = null;
    let selector = null;

    function ellipsize(text, maxWidth) {
        const fontSize = t("popup.ratingSources.nameFontSize");
        if (measureText(text, fontSize, 400) <= maxWidth) return text;
        // RATING-04：长名保留首尾、中间省略，避免丢失扩展名与关键区分部分。
        const candidate = (kept) => {
            const head = Math.ceil(kept / 2);
            const tail = kept - head;
            return `${text.slice(0, head)}…${text.slice(text.length - tail)}`;
        };
        let low = 0;
        let high = text.length - 1;
        while (low < high) {
            const middle = Math.ceil((low + high) / 2);
            if (measureText(candidate(middle), fontSize, 400) <= maxWidth) low = middle;
            else high = middle - 1;
        }
        return candidate(low);
    }

    function createStarButton(source, value) {
        const label = value === 0
            ? getString("rating.state.missing")
            : formatPlural("format.starCount", value);
        const button = el("button", {
            type: "button",
            class: value === 0 ? "pv-rating-source-star is-clear" : "pv-rating-source-star",
            "aria-label": label,
        });
        button.dataset.rating = String(value);
        if (value === 0) {
            button.append(icon("rating.clear", "pv-rating-source-clear"));
        } else {
            button.append(
                icon("rating.star", "pv-rating-source-glyph pv-rating-source-outline"),
                icon("rating.starFilled", "pv-rating-source-glyph pv-rating-source-solid"),
            );
        }
        const rated = source.state === "rated";
        const on = value > 0 && rated && source.value >= value;
        if (value > 0) {
            button.classList.toggle("is-on", on);
            button.classList.toggle("is-off", !on);
        }
        setPressed(button, rated && source.value === value);
        button.addEventListener("click", (event) => {
            event.stopPropagation();
            choose(source.photo.id, value);
        });
        return button;
    }

    function createEntry(source) {
        const nameText = String(source.label ?? "");
        const badgeText = badgeTextOf(source);
        const statusText = String(source.stateLabel ?? "");
        const entry = el("div", { class: "pv-rating-source", role: "group" });
        const info = el("div", { class: "pv-rating-source-info" });
        const name = el("div", { class: "pv-rating-source-name" });
        const meta = el("div", { class: "pv-rating-source-meta" });
        const badge = el("span", { class: "pv-rating-source-badge" }, badgeText);
        const status = el("span", { class: "pv-rating-source-status" }, statusText);
        const stars = el("div", { class: "pv-rating-source-stars", role: "group" });

        // RATING-04：长名按实际字体测量决定双行，文件名截断但完整名保留在 aria-label。
        const metaWidth = measureText(badgeText, t("popup.ratingSources.metaFontSize"), 400)
            + t("popup.ratingSources.badgePaddingX") * 2
            + metrics.labelGap
            + measureText(statusText, t("popup.ratingSources.metaFontSize"), 400);
        const available = metrics.entryWidth - metrics.entryPadding * 2 - metrics.labelGap - metaWidth;
        const long = measureText(nameText, t("popup.ratingSources.nameFontSize"), 400) > available;
        name.setAttribute("aria-label", nameText);
        setText(name, long ? ellipsize(nameText, metrics.entryWidth - metrics.entryPadding * 2) : nameText);
        if (long) entry.classList.add("is-long");

        meta.append(badge, status);
        info.append(name, meta);
        for (let value = 0; value < metrics.starCount; value += 1) {
            stars.append(createStarButton(source, value));
        }
        entry.append(info, stars);
        entry.dataset.source = source.kind;
        return entry;
    }

    // RATING-04：非冲突卡片只有一个条目，显示组名与拍摄时间，不列来源标签/状态。
    function createSingleEntry(card) {
        const photo = card.photo;
        const nameText = String(card.displayName ?? photo?.name ?? "");
        const taken = photo?.taken ?? photo?.modified;
        const dateText = Number.isFinite(taken) ? formatTakenShort(taken, photo?.tzOffset) : "";
        const entry = el("div", { class: "pv-rating-source is-single", role: "group" });
        const info = el("div", { class: "pv-rating-source-info" });
        const name = el("div", { class: "pv-rating-source-name" });
        const meta = el("div", { class: "pv-rating-source-meta" });
        const stars = el("div", { class: "pv-rating-source-stars", role: "group" });

        const nameFontSize = t("popup.ratingSources.nameFontSize");
        const metaFontSize = t("popup.ratingSources.metaFontSize");
        // RATING-04 / RATING-07：非冲突单条目文件名与拍摄时间同行；放不下时间时隐藏时间并保持单行。
        const metaWidth = dateText ? measureText(dateText, metaFontSize, 400) : 0;
        const available = metrics.entryWidth - metrics.entryPadding * 2;
        const gap = dateText ? metrics.labelGap : 0;
        const nameWidth = measureText(nameText, nameFontSize, 400);
        const showTime = Boolean(dateText) && nameWidth + gap + metaWidth <= available + 0.5;
        const nameAvailable = showTime ? available - gap - metaWidth : available;
        name.setAttribute("aria-label", nameText);
        setText(name, nameWidth > nameAvailable ? ellipsize(nameText, nameAvailable) : nameText);
        if (showTime) {
            meta.append(el("span", { class: "pv-rating-source-date" }, dateText));
            info.append(name, meta);
        } else {
            info.append(name);
        }

        const group = representativeRating(photo);
        const groupSource = { photo, state: group.state, value: group.value };
        for (let value = 0; value < metrics.starCount; value += 1) {
            stars.append(createStarButton(groupSource, value));
        }
        entry.append(info, stars);
        entry.dataset.source = "group";
        return entry;
    }

    function rebuild(card) {
        const sources = ratingSources(card);
        const body = current.body;
        body.replaceChildren();
        if (!hasRatingConflict(card)) {
            body.append(createSingleEntry(card));
        } else {
            sources.forEach((source, index) => {
                if (index > 0) body.append(el("div", { class: "pv-rating-source-sep", role: "separator" }));
                body.append(createEntry(source));
            });
        }
        body.dataset.conflict = String(hasRatingConflict(card));
        body.dataset.sources = String(sources.length);
    }

    function signatureOf(card) {
        const taken = card.photo?.taken ?? card.photo?.modified;
        const rows = ratingSources(card)
            .map((source) => `${source.id}|${source.label}|${source.state}|${source.value}`);
        return [
            hasRatingConflict(card) ? "conflict" : "single",
            card.displayName,
            Number.isFinite(taken) ? taken : "",
            ...rows,
        ].join("||");
    }

    function refresh(card) {
        if (!current || !card) return;
        current.card = card;
        const signature = signatureOf(card);
        if (signature !== current.signature) {
            current.signature = signature;
            rebuild(card);
        }
    }

    function anchorBox(node) {
        const hostRect = host.getBoundingClientRect();
        const rect = node.getBoundingClientRect();
        return {
            x: rect.left - hostRect.left,
            y: rect.top - hostRect.top,
            w: rect.width,
            h: rect.height,
            hostWidth: hostRect.width,
            hostHeight: hostRect.height,
        };
    }

    function position() {
        if (!current) return;
        const anchor = anchorBox(current.anchor);
        const width = current.root.offsetWidth;
        const height = current.root.offsetHeight;
        const directionOverride = current.mode === "control"
            ? controlRatingPopoverDirection(app.state.layout)
            : current.direction;
        current.direction = directionOverride;
        const { direction, gap } = resolveRatingSourcesDirection({
            mode: current.mode,
            axis: current.axis,
            direction: directionOverride,
            anchor,
            host: { width: anchor.hostWidth, height: anchor.hostHeight },
            height,
            t,
        });
        const placed = placeRatingSources({
            anchor,
            host: { width: anchor.hostWidth, height: anchor.hostHeight },
            width,
            height,
            direction,
            gap,
            edgeMargin: t("popup.ratingSources.edgeMargin"),
        });
        current.root.style.left = `${placed.x}px`;
        current.root.style.top = `${placed.y}px`;
        current.root.dataset.direction = direction;
    }

    function cardFor(state) {
        if (!current) return null;
        const byKey = current.key ? state.cards.find((entry) => entry.key === current.key) : null;
        if (byKey) return byKey;
        return state.cards.find((entry) => current.photoId
            && (entry.photo.id === current.photoId || entry.companions.some((photo) => photo.id === current.photoId)))
            ?? null;
    }

    async function choose(photoId, value) {
        if (!current) return;
        const ok = await app.rate(photoId, value);
        if (!current) return;
        const state = app.state;
        const card = cardFor(state);
        if (!card) {
            close();
            return;
        }
        refresh(card);
        position();
        // RATING-04：只有写入成功且刷新后冲突解除才关闭；失败或仍冲突时保留。
        if (ok && !hasRatingConflict(card)) close();
    }

    function isVisible(node) {
        if (!node || !node.isConnected) return false;
        if (node.closest("[hidden]")) return false;
        return node.getClientRects().length > 0;
    }

    function clearExternalHover() {
        external?.hover?.classList.remove("is-external-hover");
        if (external) external.hover = null;
    }

    function clearExternal() {
        clearExternalHover();
        external = null;
    }

    function starAt(x, y) {
        if (!current) return null;
        // 指针捕获期间仍以弹窗星槽的实际矩形命中，不让捕获元素遮蔽弹窗。
        for (const star of current.root.querySelectorAll(".pv-rating-source-star")) {
            const rect = star.getBoundingClientRect();
            if (x >= rect.left && x <= rect.right && y >= rect.top && y <= rect.bottom) return star;
        }
        return null;
    }

    // MENU-05：卡片长按起手的同一次触摸继续在弹窗星排上定位，抬手才提交一次。
    function beginExternal(pointerId) {
        if (!current || pointerId === undefined || pointerId === null) return false;
        clearExternal();
        external = { pointerId, hover: null };
        return true;
    }

    function moveExternal(pointerId, x, y) {
        if (!current || !external || external.pointerId !== pointerId) return false;
        const star = starAt(x, y);
        if (star === external.hover) return true;
        clearExternalHover();
        if (star) {
            star.classList.add("is-external-hover");
            external.hover = star;
        }
        return true;
    }

    function endExternal(pointerId, x, y) {
        if (!external || external.pointerId !== pointerId) return false;
        const star = starAt(x, y);
        clearExternal();
        if (!star) return false;
        star.click();
        return true;
    }

    function cancelExternal(pointerId) {
        if (!external) return false;
        if (pointerId !== undefined && pointerId !== null && external.pointerId !== pointerId) return false;
        clearExternal();
        return true;
    }

    function focusAnchor(anchor) {
        if (!anchor || !anchor.isConnected) return;
        anchor.focus?.({ preventScroll: true });
    }

    function keyboardOpen(anchor, options) {
        if (typeof options.keyboard === "boolean") return options.keyboard;
        try {
            return Boolean(anchor.matches?.(":focus-visible"));
        } catch {
            return false;
        }
    }

    function closeSources() {
        if (!current) return;
        clearExternal();
        const { root, cleanup } = current;
        current = null;
        for (const dispose of cleanup) dispose();
        root.remove();
        host.classList.remove("is-rating-sources-open");
    }

    function closeSelector() {
        if (!selector) return;
        const { root, cleanup, onPreview } = selector;
        selector = null;
        onPreview?.(null);
        for (const dispose of cleanup) dispose();
        root.remove();
    }

    function close(restoreFocus = false) {
        const anchor = selector?.anchor ?? current?.anchor ?? null;
        const hadOpen = Boolean(selector || current);
        closeSelector();
        closeSources();
        if (hadOpen && restoreFocus) focusAnchor(anchor);
    }

    function show(anchor, options = {}) {
        if (!anchor) return false;
        const state = app.state;
        if (state.menuOpen || state.dropdownOpen) return false;
        closeSelector();
        const mode = options.mode === "control" ? "control" : "card";
        let card = options.card ?? null;
        if (!card) {
            card = state.cards.find((entry) => entry.photo.id === state.displayedId
                || entry.companions.some((photo) => photo.id === state.displayedId)) ?? null;
        }
        if (!card) return false;
        if (current) {
            // 显式方向（控制栏）每次重开都重建，避免复用旧方向的 dataset/位置。
            const nextDirection = options.direction;
            const sameAnchor = current.anchor === anchor
                && (nextDirection == null || current.direction === nextDirection);
            if (sameAnchor) {
                current.card = card;
                current.key = card.key ?? null;
                current.photoId = card.photo?.id ?? null;
                current.displayedId = state.displayedId;
                current.conflictOnly = hasRatingConflict(card);
                current.axis = options.axis === "vertical" ? "vertical" : "horizontal";
                current.direction = nextDirection ?? null;
                current.anchorBox = anchorBox(anchor);
                refresh(card);
                position();
                return true;
            }
            closeSources();
        }

        const root = el("div", {
            class: "pv-rating-sources pv-glass",
            role: "group",
            "aria-label": getString("rating.sourcesTitle"),
        });
        root.style.setProperty("--pv-popup-ratingSources-infoHeight", `${metrics.infoHeight}px`);
        const body = el("div", { class: "pv-rating-sources-body" });
        root.append(body);
        host.append(root);

        current = {
            anchor,
            mode,
            axis: options.axis === "vertical" ? "vertical" : "horizontal",
            direction: options.direction ?? null,
            key: card.key ?? null,
            photoId: card.photo?.id ?? null,
            displayedId: state.displayedId,
            conflictOnly: hasRatingConflict(card),
            card,
            root,
            body,
            keyboard: keyboardOpen(anchor, options),
            anchorBox: anchorBox(anchor),
            signature: "",
            cleanup: [],
        };
        refresh(card);
        position();
        host.classList.add("is-rating-sources-open");

        const onOutside = (event) => {
            if (!current) return;
            if (current.root.contains(event.target) || current.anchor.contains(event.target)) return;
            close();
        };
        const onKey = (event) => {
            if (!current || event.key !== "Escape") return;
            event.preventDefault();
            event.stopImmediatePropagation();
            close(true);
        };
        const onScroll = () => {
            if (!current) return;
            const box = anchorBox(current.anchor);
            const moved = ["x", "y", "w", "h"]
                .some((key) => Math.abs(box[key] - current.anchorBox[key]) > 0.5);
            if (moved) close();
        };
        const onResize = () => close();

        document.addEventListener("pointerdown", onOutside, true);
        // 合成 click 或键盘激活没有前置 pointerdown 时也按点外处理。
        document.addEventListener("click", onOutside, true);
        window.addEventListener("keydown", onKey, true);
        window.addEventListener("resize", onResize);
        current.cleanup.push(() => document.removeEventListener("pointerdown", onOutside, true));
        current.cleanup.push(() => document.removeEventListener("click", onOutside, true));
        current.cleanup.push(() => window.removeEventListener("keydown", onKey, true));
        current.cleanup.push(() => window.removeEventListener("resize", onResize));
        for (const node of host.querySelectorAll(".pv-film-scroll, .pv-control-scroll, .pv-sim-list")) {
            node.addEventListener("scroll", onScroll, { passive: true });
            current.cleanup.push(() => node.removeEventListener("scroll", onScroll));
        }
        if (current.keyboard) {
            current.root.querySelector(".pv-rating-source-star")?.focus?.({ preventScroll: true });
        }
        return true;
    }

    // RATING-04：控制栏冲突入口统一走来源浮窗，方向按当前形态与刘海侧推导。
    function openFromControl(anchor, options = {}) {
        return show(anchor, {
            ...options,
            mode: "control",
            direction: options.direction ?? controlRatingPopoverDirection(app.state.layout),
        });
    }

    function selectorBounds(anchor) {
        const safe = app.state.layout?.safe ?? {};
        const edge = t("popup.ratingSources.edgeMargin");
        const left = Math.max(0, (safe.left ?? 0) + edge);
        const top = Math.max(0, (safe.top ?? 0) + edge);
        const right = Math.min(anchor.hostWidth, anchor.hostWidth - (safe.right ?? 0) - edge);
        const bottom = Math.min(anchor.hostHeight, anchor.hostHeight - (safe.bottom ?? 0) - edge);
        return {
            x: left,
            y: top,
            w: Math.max(1, right - left),
            h: Math.max(1, bottom - top),
        };
    }

    function positionSelector() {
        if (!selector) return;
        const anchor = anchorBox(selector.anchor);
        const bounds = selectorBounds(anchor);
        const horizontal = selector.axis === "horizontal";
        const availableMain = horizontal ? bounds.w : bounds.h;
        const sizes = ratingSelectorMetrics(availableMain, t);
        const width = horizontal ? sizes.main : sizes.cross;
        const height = horizontal ? sizes.cross : sizes.main;
        selector.root.style.width = `${width}px`;
        selector.root.style.height = `${height}px`;
        selector.root.style.setProperty("--pv-rating-selector-slot", `${sizes.slot}px`);
        const placed = placeRatingSelector({
            anchor: { x: anchor.x, y: anchor.y, w: anchor.w, h: anchor.h },
            bounds,
            width,
            height,
            direction: selector.direction,
            gap: t("rating.popup.gap"),
        });
        selector.root.style.left = `${placed.x}px`;
        selector.root.style.top = `${placed.y}px`;
    }

    function selectorValueAt(x, y) {
        if (!selector) return null;
        const rect = selector.row.getBoundingClientRect();
        const horizontal = selector.axis === "horizontal";
        const size = horizontal ? rect.width : rect.height;
        const pitch = size / RATING_SELECTOR_COUNT;
        if (!Number.isFinite(pitch) || pitch <= 0) return null;
        const main = horizontal ? x : y;
        const start = horizontal ? rect.left : rect.top;
        const index = Math.min(RATING_SELECTOR_COUNT - 1, Math.max(0, Math.floor((main - start) / pitch)));
        return horizontal ? index : RATING_SELECTOR_COUNT - 1 - index;
    }

    function previewSelector(value) {
        if (!selector) return;
        const display = value == null ? selector.currentValue : value;
        for (const slot of selector.slots) {
            const rating = Number(slot.dataset.rating);
            const previewed = value != null && (value === 0 ? rating === 0 : rating > 0 && rating <= value);
            slot.classList.toggle("is-preview", previewed);
            if (rating > 0) {
                slot.classList.toggle("is-on", display >= rating);
                slot.classList.toggle("is-off", display < rating);
            }
        }
        selector.onPreview?.(value);
    }

    function commitSelector(value) {
        if (!selector) return;
        const photoId = selector.displayedId ?? app.state.displayedId;
        // RATING-07：非冲突纯星级入口提交后立即关闭，写入在后台完成。
        close();
        app.rate(photoId, value);
    }

    function openSelector(anchor, options = {}) {
        if (!anchor) return false;
        const state = app.state;
        if (state.menuOpen || state.dropdownOpen) return false;
        const rating = state.toolbar?.rating;
        if (!rating || rating.visible === false || !rating.enabled || rating.conflict) return false;
        if (!state.displayedId) return false;
        close();
        const direction = options.direction ?? controlRatingPopoverDirection(state.layout);
        const axis = direction === "left" || direction === "right" ? "vertical" : "horizontal";
        const root = el("div", {
            class: "pv-rating-selector pv-glass",
            role: "dialog",
            "aria-label": getString("rating.popupTitle"),
            tabindex: "-1",
        });
        root.classList.toggle("is-vertical", axis === "vertical");
        root.dataset.direction = direction;
        const row = el("div", {
            class: "pv-rating-selector-row",
            role: "group",
        });
        const slots = [];
        for (let value = 0; value < RATING_SELECTOR_COUNT; value += 1) {
            const on = rating.value >= value;
            const slot = el("button", {
                type: "button",
                class: "pv-rating-selector-slot",
                "aria-label": value === 0
                    ? getString("rating.state.missing")
                    : formatPlural("format.starCount", value),
                "aria-pressed": rating.value === value ? "true" : "false",
            });
            slot.dataset.rating = String(value);
            if (value === 0) {
                slot.classList.add("is-clear");
                slot.append(icon("rating.clear", "pv-rating-selector-clear"));
            } else {
                slot.classList.add(on ? "is-on" : "is-off");
                slot.append(
                    icon("rating.star", "pv-rating-selector-glyph pv-rating-selector-outline"),
                    icon("rating.starFilled", "pv-rating-selector-glyph pv-rating-selector-solid"),
                );
            }
            slots.push(slot);
            row.append(slot);
        }
        root.append(row);
        host.append(root);
        selector = {
            anchor,
            root,
            row,
            slots,
            axis,
            direction,
            currentValue: rating.value,
            displayedId: state.displayedId,
            keyboard: keyboardOpen(anchor, options),
            anchorBox: anchorBox(anchor),
            onPreview: options.onPreview ?? null,
            drag: null,
            cleanup: [],
        };
        positionSelector();

        for (const slot of slots) {
            slot.addEventListener("pointerdown", (event) => {
                if (!selector || event.button !== 0) return;
                event.preventDefault();
                const value = Number(slot.dataset.rating);
                selector.drag = { pointerId: event.pointerId, value, slot };
                try {
                    slot.setPointerCapture?.(event.pointerId);
                } catch {
                    // 合成事件没有活动指针，按住拖动仍由同一节点的事件冒泡承担。
                }
                previewSelector(value);
            });
            slot.addEventListener("click", () => {
                // 指针点击通常已在 pointerup 提交；这里同时接住键盘激活与合成 click。
                if (!selector) return;
                commitSelector(Number(slot.dataset.rating));
            });
        }

        // 拖动/松手挂在胶囊上：指针捕获或合成事件冒泡到共同祖先都能命中。
        root.addEventListener("pointermove", (event) => {
            if (!selector?.drag || selector.drag.pointerId !== event.pointerId) return;
            const value = selectorValueAt(event.clientX, event.clientY);
            if (value == null) return;
            selector.drag.value = value;
            previewSelector(value);
        });
        root.addEventListener("pointerup", (event) => {
            if (!selector?.drag || selector.drag.pointerId !== event.pointerId) return;
            const drag = selector.drag;
            const value = selectorValueAt(event.clientX, event.clientY) ?? drag.value;
            selector.drag = null;
            try {
                if (drag.slot.hasPointerCapture?.(event.pointerId)) drag.slot.releasePointerCapture(event.pointerId);
            } catch {
                // 合成事件没有活动指针捕获。
            }
            commitSelector(value);
        });
        root.addEventListener("pointercancel", () => {
            if (!selector) return;
            selector.drag = null;
            previewSelector(null);
        });

        const onOutside = (event) => {
            if (!selector) return;
            if (selector.root.contains(event.target)) return;
            // 点自身入口交给入口的点击切换，避免先关闭再被同一次点击重新打开。
            if (selector.anchor.contains(event.target)) return;
            close();
        };
        const onKey = (event) => {
            if (!selector || event.key !== "Escape") return;
            event.preventDefault();
            event.stopImmediatePropagation();
            close(true);
        };
        const onResize = () => close();
        document.addEventListener("pointerdown", onOutside, true);
        // 点外透传：click 阶段只关闭，不拦截下方控件的激活。
        document.addEventListener("click", onOutside, true);
        window.addEventListener("keydown", onKey, true);
        window.addEventListener("resize", onResize);
        selector.cleanup.push(() => document.removeEventListener("pointerdown", onOutside, true));
        selector.cleanup.push(() => document.removeEventListener("click", onOutside, true));
        selector.cleanup.push(() => window.removeEventListener("keydown", onKey, true));
        selector.cleanup.push(() => window.removeEventListener("resize", onResize));
        if (selector.keyboard) slots[0]?.focus?.({ preventScroll: true });
        return true;
    }

    function updateSources(state, regions) {
        if (!current) return;
        if (state.menuOpen || state.dropdownOpen) {
            close();
            return;
        }
        if (regions && (regions.has("window") || regions.has("panes"))) {
            close();
            return;
        }
        if (state.displayedId !== current.displayedId) {
            close();
            return;
        }
        if (state.toolbar?.rating?.visible === false) {
            close();
            return;
        }
        const card = cardFor(state);
        if (!card || !isVisible(current.anchor)) {
            close();
            return;
        }
        if (current.mode === "card") {
            const owner = current.anchor.closest?.(".pv-card");
            if (owner && owner.dataset.key !== undefined && owner.dataset.key !== card.key) {
                close();
                return;
            }
        }
        // RATING-04：锚点因重排或滚动移动时关闭；外部来源变化只刷新内容。
        const box = anchorBox(current.anchor);
        const moved = ["x", "y", "w", "h", "hostWidth", "hostHeight"]
            .some((key) => Math.abs(box[key] - current.anchorBox[key]) > 0.5);
        if (moved) {
            close();
            return;
        }
        if (current.conflictOnly && !hasRatingConflict(card)) {
            close();
            return;
        }
        refresh(card);
        position();
    }

    function updateSelector(state, regions) {
        if (!selector) return;
        if (state.menuOpen || state.dropdownOpen) {
            close();
            return;
        }
        const rating = state.toolbar?.rating;
        if (!rating || rating.visible === false || !rating.enabled || rating.conflict) {
            close();
            return;
        }
        if (state.displayedId !== selector.displayedId) {
            close();
            return;
        }
        if (regions && (regions.has("window") || regions.has("panes") || regions.has("layout"))) {
            close();
            return;
        }
        if (!isVisible(selector.anchor)) {
            close();
            return;
        }
        const box = anchorBox(selector.anchor);
        const moved = ["x", "y", "w", "h", "hostWidth", "hostHeight"]
            .some((key) => Math.abs(box[key] - selector.anchorBox[key]) > 0.5);
        if (moved) {
            close();
            return;
        }
        positionSelector();
    }

    function update(state, regions) {
        updateSources(state, regions);
        updateSelector(state, regions);
    }

    function isOpenFor(anchor) {
        return Boolean((current && current.anchor === anchor) || (selector && selector.anchor === anchor));
    }

    return {
        open: show,
        openFromControl,
        openSelector,
        close,
        update,
        destroy: close,
        beginExternal,
        moveExternal,
        endExternal,
        cancelExternal,
        isOpenFor,
        get isOpen() {
            return current !== null || selector !== null;
        },
    };
}
