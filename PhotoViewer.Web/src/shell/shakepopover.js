/**
 * FILM-05：胶片卡片抖动图标点击后的轻量浮层，朝主图内侧显示抖动判定标签（强旋转抖动 / 旋转抖动 / 平移抖动）。
 * 不切换当前主图；再次点击同一入口、点击外部、Esc、切图、滚动、布局重排或隐藏胶片栏时关闭。
 */
import { el, setText } from "./dom.js";
import { icon } from "./icons.js";
import { getString } from "../strings.g.js";
import { placeRatingSources } from "../core/layout/ratingpopover.js";

const PAD_X = 10;
const PAD_Y = 6;
const GAP = 6;
const ICON_SIZE = 13;
const MIN_HEIGHT = 28;

function cardShakeDirection(layout, anchor, hostHeight, height, gap) {
    if (layout?.form === "phone") {
        if (layout.orientation === "portrait") return "up";
        return layout.safe?.notchSide === "right" ? "left" : "right";
    }
    if (layout?.layoutMode === "column") return "right";
    const needed = height + gap;
    const below = hostHeight - (anchor.y + anchor.h);
    const above = anchor.y;
    return below < needed && above >= needed ? "up" : "down";
}

export function mountShakePopover(host, ctx) {
    const { app, t, measureText } = ctx;
    let current = null;

    function close() {
        if (!current) return;
        current.panel.remove();
        current = null;
    }

    function open(anchor, card) {
        if (!anchor || !card || card.photo?.shake !== true) return false;
        if (current && current.anchor === anchor && current.cardKey === card.key) {
            close();
            return false;
        }
        close();
        ctx.ratingPopover?.close?.();

        const labelText = card.photo.shakeLabel || getString("tools.diag.tileShake");
        const panel = el("div", {
            class: "pv-shake-popover",
            role: "status",
            "aria-label": labelText,
        });
        const glyph = icon("film.shake", "pv-shake-popover-icon");
        const label = el("span", { class: "pv-shake-popover-label" });
        setText(label, labelText);
        panel.append(glyph, label);

        const fontSize = t("popup.ratingSources.nameFontSize");
        const textWidth = Math.ceil(measureText(labelText, fontSize, 600));
        const width = Math.ceil(PAD_X * 2 + ICON_SIZE + GAP + textWidth + 2);
        const height = Math.max(MIN_HEIGHT, Math.ceil(PAD_Y * 2 + Math.max(ICON_SIZE, fontSize * 1.25)));

        const hostRect = host.getBoundingClientRect();
        const anchorRect = anchor.getBoundingClientRect();
        const localAnchor = {
            x: anchorRect.left - hostRect.left,
            y: anchorRect.top - hostRect.top,
            w: anchorRect.width,
            h: anchorRect.height,
        };
        const state = app.state;
        const gap = t("rating.popup.gap");
        const edgeMargin = t("popup.ratingSources.edgeMargin");
        const direction = cardShakeDirection(state.layout, localAnchor, hostRect.height, height, gap);
        const placed = placeRatingSources({
            anchor: localAnchor,
            host: { width: hostRect.width, height: hostRect.height },
            width,
            height,
            direction,
            gap,
            edgeMargin,
        });
        panel.style.left = `${placed.x}px`;
        panel.style.top = `${placed.y}px`;
        panel.style.minWidth = `${placed.w}px`;
        panel.style.height = `${placed.h}px`;
        panel.style.borderRadius = `${placed.h / 2}px`;

        (ctx.overlay ?? host).append(panel);
        current = {
            anchor,
            cardKey: card.key,
            panel,
            displayedId: state.displayedId,
            folderId: state.folderId,
        };
        return true;
    }

    window.addEventListener("pointerdown", (event) => {
        if (!current) return;
        const target = event.target;
        if (target instanceof Node && (current.panel.contains(target) || current.anchor.contains(target))) {
            return;
        }
        close();
    }, true);

    window.addEventListener("keydown", (event) => {
        if (!current || event.key !== "Escape") return;
        event.preventDefault();
        close();
    }, true);

    host.addEventListener("scroll", () => {
        if (current) close();
    }, true);

    function update(state, regions) {
        if (!current) return;
        if (!state.panes.film
            || !current.anchor.isConnected
            || current.folderId !== state.folderId
            || current.displayedId !== state.displayedId
            || (regions && (regions.has("layout") || regions.has("window") || regions.has("list")))) {
            close();
        }
    }

    return {
        open,
        toggle: open,
        close,
        update,
        isOpen: () => current !== null,
    };
}
