import { el, place, setText } from "./dom.js";
import { icon } from "./icons.js";
import {
    cardFrames,
    cardNameMetrics,
    resolveCardNameLayout,
    smallBadgeFrame,
    SMALL_BADGE_GAP,
    SMALL_BADGE_PADDING_X,
} from "../core/layout/card.js";
import { colorToCss } from "../core/tokens.js";
import { formatTakenFull, formatTakenShort } from "../core/exifformat.js";
import { LongPressRecognizer } from "../core/input.js";
import { displayStars, hasRatingConflict } from "../core/rating.js";
import { formatPlural, getString } from "../strings.g.js";

const SYSTEM_UI_FONT = '-apple-system, BlinkMacSystemFont, "SF Pro Text", "Segoe UI", system-ui, sans-serif';

function drawRoundedRect(ctx, x, y, w, h, r) {
    const radius = Math.min(r, w / 2, h / 2);
    ctx.beginPath();
    ctx.moveTo(x + radius, y);
    ctx.arcTo(x + w, y, x + w, y + h, radius);
    ctx.arcTo(x + w, y + h, x, y + h, radius);
    ctx.arcTo(x, y + h, x, y, radius);
    ctx.arcTo(x, y, x + w, y, radius);
    ctx.closePath();
}

function drawKnockoutTag(canvas, item, fontSize, fillCss) {
    const dpr = Math.max(1, globalThis.devicePixelRatio || 1);
    const width = Math.max(1, Math.round(item.w * dpr));
    const height = Math.max(1, Math.round(item.h * dpr));
    if (canvas.width !== width || canvas.height !== height) {
        canvas.width = width;
        canvas.height = height;
    }
    const ctx = canvas.getContext("2d");
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, item.w, item.h);
    // FILM-05：标签底色随文字色半透，文字使用 destination-out 真 Alpha 镂空。
    ctx.globalCompositeOperation = "source-over";
    ctx.fillStyle = fillCss;
    drawRoundedRect(ctx, 0, 0, item.w, item.h, item.r);
    ctx.fill();
    ctx.globalCompositeOperation = "destination-out";
    ctx.fillStyle = "#000000";
    ctx.font = `700 ${fontSize}px ${SYSTEM_UI_FONT}`;
    ctx.textAlign = "center";
    const metrics = ctx.measureText(item.text);
    const ascent = metrics.actualBoundingBoxAscent;
    const descent = metrics.actualBoundingBoxDescent;
    if (Number.isFinite(ascent) && Number.isFinite(descent) && ascent + descent > 0) {
        ctx.textBaseline = "alphabetic";
        ctx.fillText(item.text, item.w / 2, (item.h + ascent - descent) / 2);
    } else {
        ctx.textBaseline = "middle";
        ctx.fillText(item.text, item.w / 2, item.h / 2);
    }
    ctx.globalCompositeOperation = "source-over";
}

function stemOfCard(card) {
    if (card.stem) return card.stem;
    const name = card.photo?.name ?? card.displayName ?? "";
    const dot = name.lastIndexOf(".");
    return dot > 0 ? name.slice(0, dot) : name;
}

const PRIORITY_RANK = { visible: 0, near: 1, far: 2 };

function ratingLabelOf(value) {
    return value === 0
        ? getString("rating.state.missing")
        : formatPlural("format.starCount", value);
}

function takenOf(photo) {
    return photo.taken ?? photo.modified;
}

function priorityRank(priority) {
    if (typeof priority === "number" && Number.isFinite(priority)) return priority;
    return PRIORITY_RANK[priority] ?? 0;
}

function clampRatio(value) {
    const number = Number(value);
    if (!Number.isFinite(number)) return 0;
    return Math.max(0, Math.min(1, number));
}

export function createCard(ctx, { mode = "film", tier = "large" } = {}) {
    const { app, t, thumbs, clock, measureText } = ctx;
    const frames = cardFrames(t, tier, measureText);
    const similarity = mode === "similarity";
    const small = tier === "small";

    const root = el("div", {
        class: `pv-card pv-card-${mode}${small ? " pv-card-small" : ""}`,
        role: similarity ? "group" : "listitem",
        tabindex: "-1",
    });
    const surface = el("div", { class: "pv-card-surface" });
    const well = el("div", { class: "pv-card-well" });
    const canvas = el("canvas", { class: "pv-card-image" });
    // FILM-05：缩略图失败显示 common.photoPlaceholder，不伪造图像。
    const placeholder = icon("common.photoPlaceholder", "pv-card-placeholder");
    const loading = el("div", { class: "pv-card-loading", "aria-hidden": "true" });
    loading.hidden = true;
    const badge = el("button", {
        type: "button",
        class: "pv-card-badge",
        tabindex: "-1",
        "aria-label": getString("rating.cardShake"),
    }, icon("film.shake", "pv-card-badge-icon"));
    const smallWarning = icon("rating.warning", "pv-card-small-warning");
    const smallStar = icon("rating.starFilled", "pv-card-small-star");
    const smallNumber = el("span", { class: "pv-card-small-number" });
    const smallBadge = el("div", { class: "pv-card-small-badge" }, smallWarning, smallStar, smallNumber);
    // FILM-05：角标内衬与间距由布局常量单一提供，CSS 变量消费同一份值。
    smallBadge.style.setProperty("--pv-card-small-badge-paddingX", `${SMALL_BADGE_PADDING_X}px`);
    smallBadge.style.setProperty("--pv-card-small-badge-gap", `${SMALL_BADGE_GAP}px`);
    const shakeDot = el("button", {
        type: "button",
        class: "pv-card-shake-dot",
        tabindex: "-1",
        "aria-label": getString("rating.cardShake"),
    }, icon("film.shake", "pv-card-shake-dot-icon"));
    const onShakeClick = (event) => {
        event.stopPropagation();
        if (consumeSuppressedClick()) {
            event.preventDefault();
            return;
        }
        if (!currentCard || currentCard.photo?.shake !== true) return;
        ctx.shakePopover?.toggle(event.currentTarget, currentCard);
    };
    for (const target of [badge, shakeDot]) {
        target.addEventListener("pointerdown", (event) => event.stopPropagation());
        target.addEventListener("click", onShakeClick);
    }
    const name = el("div", { class: "pv-card-name" });
    const nameStem = el("span", { class: "pv-card-name-stem" });
    const nameTags = el("span", { class: "pv-card-name-tags", "aria-hidden": "true" });
    name.append(nameStem, nameTags);
    const nameMetrics = cardNameMetrics(t, tier);
    const tagBgNormal = colorToCss(t("color.film.card.formatTag.background"));
    const tagBgSelected = colorToCss(t("color.film.card.selected.formatTag.background"));
    const tagCanvases = [];
    const second = el("div", { class: "pv-card-second" });
    const dateText = el("div", { class: "pv-card-date" });
    const bar = el("div", { class: "pv-card-bar" });
    const barFill = el("div", { class: "pv-card-bar-fill" });
    const barLabel = el("div", { class: "pv-card-bar-label" });
    const paint = canvas.getContext("2d");

    bar.append(barFill, barLabel);
    second.append(dateText, bar);
    dateText.hidden = similarity;
    bar.hidden = !similarity;
    well.append(canvas, placeholder, loading);
    surface.append(well, name);
    if (small) surface.append(smallBadge, shakeDot);
    else surface.append(badge, second);
    root.append(surface);

    const stars = [];
    for (let index = 0; index < 6 && !small; index += 1) {
        const button = el("button", { type: "button", class: "pv-card-star", tabindex: "-1" });
        const label = ratingLabelOf(index);
        button.setAttribute("aria-label", label);
        button.dataset.tooltip = label;
        button.dataset.rating = String(index);
        if (index === 0) {
            button.classList.add("is-clear");
            // RATING-04：0 号槽位同时持有清零叉与冲突警示三角，按组级状态切换。
            button.append(
                icon("rating.clear", "pv-card-clear"),
                icon("rating.warning", "pv-card-warning"));
        } else {
            button.append(
                icon("rating.star", "pv-card-star-glyph pv-card-star-outline"),
                icon("rating.starFilled", "pv-card-star-glyph pv-card-star-solid"));
        }
        button.addEventListener("pointerdown", (event) => {
            if (event.pointerType === "touch") starTouchPress = true;
            else {
                starTouchPress = false;
                suppressClickUntil = 0;
                event.stopPropagation();
            }
        });
        button.addEventListener("click", (event) => {
            event.stopPropagation();
            if (consumeSuppressedClick()) {
                event.preventDefault();
                return;
            }
            if (!currentCard) return;
            // RATING-04：冲突三角只打开来源浮窗，不写值，也不切换主图。
            if (index === 0 && hasRatingConflict(currentCard)) {
                starTouchPress = false;
                ctx.ratingPopover?.open(button, { mode: "card", card: currentCard });
                return;
            }
            if (starTouchPress) {
                // RATING-04：触屏点普通星只选中卡片，不写值；长按转交由卡片指针流程负责。
                starTouchPress = false;
                select();
                return;
            }
            app.rate(currentCard.photo.id, index);
        });
        place(button, frames.stars[index]);
        surface.append(button);
        stars.push(button);
    }

    place(surface, frames.surface);
    place(well, frames.image);
    place(canvas, { x: 0, y: 0, w: frames.image.w, h: frames.image.h });
    if (small) {
        place(smallBadge, frames.badge);
        place(shakeDot, frames.shake);
    } else {
        place(badge, frames.shake);
        place(second, frames.date);
    }
    place(name, frames.name);
    if (!similarity) place(root, frames.root);

    let currentCard = null;
    let lastRating = null;
    let lastConflict = null;
    let lastShake = null;
    let lastCurrent = null;
    let lastShowRating = null;
    let lastPhotoId = null;
    let lastNameKey = null;
    let lastPriority = null;
    let lastThumbnailsPaused = false;
    let hasSurface = false;
    let starTouchPress = false;
    let touchPointerId = null;
    let thumbToken = 0;
    let suppressClickUntil = 0;

    function consumeSuppressedClick() {
        if (suppressClickUntil <= 0 || performance.now() >= suppressClickUntil) return false;
        suppressClickUntil = 0;
        starTouchPress = false;
        return true;
    }

    const longPress = clock && ctx.ratingPopover
        ? new LongPressRecognizer(clock, {
            delay: t("input.longPress.delay"),
            slop: t("input.longPress.slop"),
        })
        : null;

    function openRatingPopup() {
        if (!currentCard) return;
        const opened = ctx.ratingPopover?.open(root, { mode: "card", card: currentCard });
        // MENU-05：同一次触摸继续交给弹窗星排，抬手才提交。
        if (opened && touchPointerId !== null) {
            ctx.ratingPopover.beginExternal?.(touchPointerId);
        }
    }

    function ensureCanvas() {
        const dpr = Math.max(1, globalThis.devicePixelRatio || 1);
        const width = Math.max(1, Math.round(frames.image.w * dpr));
        const height = Math.max(1, Math.round(frames.image.h * dpr));
        if (canvas.width !== width || canvas.height !== height) {
            canvas.width = width;
            canvas.height = height;
            hasSurface = false;
        }
        return { width, height };
    }

    function clearCanvas() {
        const { width, height } = ensureCanvas();
        paint.clearRect(0, 0, width, height);
        hasSurface = false;
        placeholder.hidden = false;
        loading.hidden = true;
    }

    function beginLoading() {
        // FILM-05：重请求、恢复或提级时保留已画出的缩略图，只有没有 surface 才清画布显示加载指示。
        if (hasSurface) {
            placeholder.hidden = true;
            loading.hidden = true;
            return;
        }
        const { width, height } = ensureCanvas();
        paint.clearRect(0, 0, width, height);
        placeholder.hidden = true;
        loading.hidden = false;
    }

    function drawSurface(source) {
        const { width, height } = ensureCanvas();
        paint.clearRect(0, 0, width, height);
        const sourceWidth = source.width || source.naturalWidth || 0;
        const sourceHeight = source.height || source.naturalHeight || 0;
        if (!sourceWidth || !sourceHeight) {
            drawFailure();
            return;
        }
        // FILM-05：按原比例适应留边，不拉伸
        const scale = Math.min(width / sourceWidth, height / sourceHeight);
        const drawWidth = sourceWidth * scale;
        const drawHeight = sourceHeight * scale;
        paint.imageSmoothingQuality = "high";
        paint.drawImage(source, (width - drawWidth) / 2, (height - drawHeight) / 2, drawWidth, drawHeight);
        hasSurface = true;
        placeholder.hidden = true;
        loading.hidden = true;
    }

    function drawFailure() {
        // FILM-05：解码失败显示占位字形，不伪造图像
        clearCanvas();
    }

    function loadThumbnail(photo, priority) {
        if (typeof thumbs?.request !== "function") return;
        const token = (thumbToken += 1);
        lastPriority = priorityRank(priority);
        beginLoading();
        thumbs.request(photo, priority).then(
            (source) => {
                if (token !== thumbToken) return;
                drawSurface(source);
            },
            (error) => {
                if (token !== thumbToken) return;
                // FILM-05：取消不是解码失败；已有缩略图时保留，无表面才退回占位字形。
                if (error?.name === "AbortError" && hasSurface) {
                    loading.hidden = true;
                    placeholder.hidden = true;
                    return;
                }
                drawFailure();
            },
        );
    }

    function select() {
        if (!currentCard) return;
        if (similarity) app.selectSimilar(currentCard.photo.id);
        else app.selectCard(currentCard.photo.id);
    }

    root.addEventListener("click", (event) => {
        // MENU-05：长按抬起不触发点选（只吞掉紧随其后的视点点击）。
        if (consumeSuppressedClick()) {
            event.stopPropagation();
            event.preventDefault();
            return;
        }
        select();
    });
    root.addEventListener("keydown", (event) => {
        if (event.target !== root) return;
        if (event.key !== "Enter" && event.key !== " " && event.key !== "Spacebar") return;
        event.preventDefault();
        select();
    });

    // INPUT-07 / MENU-05：触屏长按打开星级弹窗；桌面右键仍走主图菜单。
    root.addEventListener("pointerdown", (event) => {
        if (!longPress || event.button !== 0) return;
        if (event.pointerType !== "touch") {
            suppressClickUntil = 0;
            return;
        }
        suppressClickUntil = 0;
        touchPointerId = event.pointerId;
        try {
            root.setPointerCapture(event.pointerId);
        } catch {
            // 合成事件没有活动指针时无法捕获；真实触摸仍由后续 pointermove/up 转发。
        }
        longPress.start(event.clientX, event.clientY, () => {
            suppressClickUntil = performance.now() + 700;
            openRatingPopup();
        });
    });
    root.addEventListener("pointermove", (event) => {
        if (!longPress || event.pointerType !== "touch") return;
        longPress.move(event.clientX, event.clientY);
        ctx.ratingPopover?.moveExternal?.(event.pointerId, event.clientX, event.clientY);
    });
    root.addEventListener("pointerup", (event) => {
        if (!longPress || event.pointerType !== "touch") return;
        if (longPress.end()) {
            // MENU-05：长按后的合成点击不得选中卡片或写入星值。
            suppressClickUntil = performance.now() + 700;
        }
        ctx.ratingPopover?.endExternal?.(event.pointerId, event.clientX, event.clientY);
        if (touchPointerId === event.pointerId) touchPointerId = null;
        try {
            if (root.hasPointerCapture?.(event.pointerId)) root.releasePointerCapture(event.pointerId);
        } catch {
            // 捕获已由浏览器释放时忽略。
        }
    });
    root.addEventListener("pointercancel", (event) => {
        longPress?.cancel();
        starTouchPress = false;
        suppressClickUntil = 0;
        ctx.ratingPopover?.cancelExternal?.(event.pointerId);
        if (touchPointerId === event.pointerId) touchPointerId = null;
    });
    // MENU-05：长按已打开弹窗后，同一次触摸在弹窗星排上拖动时不启动列表滚动。
    root.addEventListener("touchmove", (event) => {
        if (longPress?.active?.fired) event.preventDefault();
    }, { passive: false });

    function bind(card, state, info = {}) {
        if (!card) return;
        currentCard = card;
        const photo = card.photo;
        const rating = displayStars(photo);
        const conflict = hasRatingConflict(card);
        const identity = similarity ? state.displayedId : state.anchorId;
        const isCurrent = Boolean(identity)
            && (identity === photo.id || card.companions.some((companion) => companion.id === identity));
        const showRating = state.toolbar?.rating?.visible !== false;
        const shakeOn = photo.shake === true;
        const taken = takenOf(photo);

        const stem = stemOfCard(card);
        const formats = Array.isArray(card.formatNames) ? card.formatNames : [];
        const nameKey = `${stem}\u0000${formats.join(",")}\u0000${isCurrent ? 1 : 0}`;
        if (nameKey !== lastNameKey) {
            lastNameKey = nameKey;
            const resolved = resolveCardNameLayout(t, tier, { stem, formatNames: formats }, measureText);
            setText(nameStem, resolved.stem);
            nameStem.classList.toggle("is-truncated", resolved.truncateStem);
            nameStem.style.left = `${resolved.stemX}px`;
            nameStem.style.width = `${resolved.stemWidth}px`;
            name.dataset.tagMode = resolved.tagMode;
            const fillCss = isCurrent ? tagBgSelected : tagBgNormal;
            for (let index = 0; index < resolved.tags.length; index += 1) {
                let tagCanvas = tagCanvases[index];
                if (!tagCanvas) {
                    tagCanvas = el("canvas", { class: "pv-card-format-tag" });
                    tagCanvases.push(tagCanvas);
                    nameTags.append(tagCanvas);
                }
                const item = resolved.tags[index];
                tagCanvas.hidden = false;
                tagCanvas.dataset.tag = item.text;
                place(tagCanvas, item);
                drawKnockoutTag(tagCanvas, item, nameMetrics.tagFontSize, fillCss);
            }
            for (let index = resolved.tags.length; index < tagCanvases.length; index += 1) {
                tagCanvases[index].hidden = true;
                delete tagCanvases[index].dataset.tag;
            }
        }
        root.dataset.key = card.key;
        // FILM-05：完整文件名与时间走自绘悬停提示（data-tooltip），提示挂在文件名与时间两行。
        const tooltip = taken === undefined || taken === null
            ? card.displayName
            : `${card.displayName}\n${formatTakenFull(taken, photo.tzOffset)}`;
        name.dataset.tooltip = tooltip;
        dateText.dataset.tooltip = tooltip;
        const ratingLabel = conflict
            ? getString("filter.rating.conflict")
            : ratingLabelOf(rating);
        const label = `${card.displayName}，${ratingLabel}`;
        if (root.getAttribute("aria-label") !== label) root.setAttribute("aria-label", label);

        if (similarity) {
            const percent = Math.round(Number(info.percent) || 0);
            setText(barLabel, `${percent}%`);
            barFill.style.width = `${frames.date.w * clampRatio(info.barRatio)}px`;
        } else {
            setText(dateText, formatTakenShort(taken, photo.tzOffset));
        }

        if (isCurrent !== lastCurrent) {
            surface.classList.toggle("is-current", isCurrent);
            if (isCurrent) root.setAttribute("aria-current", "true");
            else root.removeAttribute("aria-current");
            lastCurrent = isCurrent;
        }
        const tabIndex = isCurrent ? 0 : -1;
        if (root.tabIndex !== tabIndex) root.tabIndex = tabIndex;

        if (showRating !== lastShowRating) {
            surface.classList.toggle("is-rating-hidden", !showRating);
            lastShowRating = showRating;
        }

        if (small) {
            const value = Math.max(0, Math.min(5, Math.round(Number(rating) || 0)));
            const visible = showRating && (conflict || value > 0);
            smallBadge.hidden = !visible;
            smallBadge.dataset.rating = String(value);
            smallBadge.dataset.conflict = String(conflict);
            // FILM-05：冲突时警示三角直接替换金星位置，正星显示三角+数字，0 星冲突仅显示三角。
            smallWarning.hidden = !conflict;
            smallStar.hidden = conflict || value <= 0;
            smallNumber.hidden = value <= 0;
            setText(smallNumber, value > 0 ? String(value) : "");
            if (visible) {
                place(smallBadge, smallBadgeFrame(frames, t, { rating: value, conflict }, measureText));
            }
        }
        if (conflict !== lastConflict && !small) {
            // RATING-04：冲突时 0 号槽位换成红色警示三角，几何与命中区不变。
            const zero = stars[0];
            zero.classList.toggle("is-conflict", conflict);
            zero.classList.toggle("is-clear", !conflict);
            const zeroLabel = conflict
                ? getString("filter.rating.conflict")
                : getString("rating.state.missing");
            zero.setAttribute("aria-label", zeroLabel);
            zero.dataset.tooltip = zeroLabel;
            // 冲突解除后星级可能仍是 0：此时星级分支不会重跑，0 号需在这里恢复按下态。
            zero.setAttribute("aria-pressed", rating === 0 && !conflict ? "true" : "false");
            lastConflict = conflict;
        }

        if (rating !== lastRating && !small) {
            for (let index = 0; index < stars.length; index += 1) {
                const button = stars[index];
                const active = index === 0 ? rating === 0 && !conflict : rating >= index;
                button.classList.toggle("is-on", index > 0 && active);
                button.setAttribute("aria-pressed", active ? "true" : "false");
            }
            lastRating = rating;
        }
        for (const button of stars) {
            if (button.tabIndex !== tabIndex) button.tabIndex = tabIndex;
        }

        if (shakeOn !== lastShake) {
            if (small) shakeDot.hidden = !shakeOn;
            else badge.hidden = !shakeOn;
            lastShake = shakeOn;
        }

        const priority = info.priority ?? "visible";
        // STATE-05：目录不可用时暂停缩略图解码；已画出的缩略图保留，恢复后重新请求。
        const thumbnailsPaused = state.folderAccess?.available === false;
        const changed = photo.id !== lastPhotoId;
        if (changed) {
            lastPhotoId = photo.id;
            clearCanvas();
        }
        if (!thumbnailsPaused && (changed || lastThumbnailsPaused
            || (lastPriority !== null && priorityRank(priority) < lastPriority))) {
            loadThumbnail(photo, priority);
        }
        lastThumbnailsPaused = thumbnailsPaused;
    }

    function destroy() {
        thumbToken += 1;
        currentCard = null;
        root.remove();
    }

    return { el: root, bind, destroy };
}
