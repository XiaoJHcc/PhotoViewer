/**
 * 胶片栏卡片内部节点（FILM-05）：大档 / 小档两套静态几何。
 * cardFrames(t, tier) → { tier, root, surface, image, name, date, shake, stars, badge? }
 * root 相对文档，surface 相对 root，其余相对内层占位面（surface）。
 * 小档没有第二行与逐星按钮，只有照片区、文件名、星级角标与抖动点。
 */
import { approximateTextWidth } from "./text.js";

// FILM-05：小档星级角标的水平内边距与元素间距；DOM 通过同名 CSS 变量消费，避免几何与样式双源。
export const SMALL_BADGE_PADDING_X = 3;
export const SMALL_BADGE_GAP = 1;

export function cardFrames(t, tier = "large", measureText = approximateTextWidth) {
    return tier === "small" ? smallFrames(t, measureText) : largeFrames(t);
}

export function smallBadgeFrame(frames, t, { rating = 0, conflict = false } = {}, measureText = approximateTextWidth) {
    const fontSize = t("film.card.small.badge.fontSize");
    const height = t("film.card.small.badge.height");
    const badgeInset = t("film.card.small.badge.inset");
    const value = Math.max(0, Math.min(5, Math.round(Number(rating) || 0)));
    const padX = SMALL_BADGE_PADDING_X;
    const gap = SMALL_BADGE_GAP;
    const contentWidth = (conflict ? fontSize : 0)
        + (conflict && value > 0 ? gap : 0)
        + (value > 0 ? fontSize + gap + measureText(String(value), fontSize, 700) : 0);
    // FILM-05：胶囊宽不小于高，仅警示三角时自然退化为与胶囊同高的同心圆。
    const width = contentWidth > 0 ? Math.max(height, Math.ceil(contentWidth + padX * 2)) : 0;
    return {
        x: frames.image.x + frames.image.w - width - badgeInset,
        y: frames.image.y + frames.image.h - height - badgeInset,
        w: width,
        h: height,
    };
}

function largeFrames(t) {
    const width = t("film.card.width");
    const height = t("film.card.height");
    const thumb = t("film.thumb.size");
    const thumbInset = t("film.card.thumb.inset");

    const image = { x: thumbInset, y: thumbInset, w: thumb, h: thumb };
    const nameWidth = t("film.card.name.width");
    const name = {
        x: (width - nameWidth) / 2,
        y: t("film.card.name.y"),
        w: nameWidth,
        h: t("film.card.name.height"),
    };

    const secondLineWidth = t("film.card.secondLine.width");
    const date = {
        x: (width - secondLineWidth) / 2,
        y: t("film.card.secondLine.y"),
        w: secondLineWidth,
        h: t("film.card.secondLine.height"),
    };

    // FILM-05：大档抖动标记位于缩略图右上角，内缩与圆角与缩略图同心。
    const badge = t("film.card.badge.size");
    const badgeInset = t("film.card.badge.inset");
    const shake = {
        x: image.x + thumb - badge - badgeInset,
        y: image.y + badgeInset,
        w: badge,
        h: badge,
    };

    const starSize = t("film.card.star.size");
    const starStart = (width - starSize * 6) / 2;
    const starY = t("film.card.star.y");
    const stars = [];
    for (let index = 0; index < 6; index++) {
        stars.push({ x: starStart + index * starSize, y: starY, w: starSize, h: starSize });
    }

    return {
        tier: "large",
        root: { x: 0, y: 0, w: width, h: height },
        surface: { x: 0, y: 0, w: width, h: height },
        image,
        name,
        date,
        shake,
        stars,
    };
}

function smallFrames(t, measureText = approximateTextWidth) {
    const thumbInset = t("film.card.small.thumb.inset");
    const thumb = t("film.card.small.thumb.size");
    const width = t("film.card.small.width");
    const height = t("film.card.small.height");
    const surface = { x: 0, y: 0, w: width, h: height };
    const image = { x: thumbInset, y: thumbInset, w: thumb, h: thumb };
    const nameWidth = t("film.card.small.name.width");
    const nameHeight = t("film.card.small.name.height");
    const name = {
        x: (width - nameWidth) / 2,
        y: t("film.card.small.name.y"),
        w: nameWidth,
        h: nameHeight,
    };
    // FILM-05：静态导出按一位数字估算；实际节点由 smallBadgeFrame 按当前测量与冲突态收口。
    const badge = smallBadgeFrame({ image }, t, { rating: 5, conflict: false }, measureText);
    const dot = t("film.card.small.shakeDot.size");
    const dotInset = t("film.card.small.shakeDot.inset");
    const shake = {
        x: image.x + thumb - dot - dotInset,
        y: image.y + dotInset,
        w: dot,
        h: dot,
    };
    return {
        tier: "small",
        root: { x: 0, y: 0, w: width, h: height },
        surface,
        image,
        name,
        date: null,
        badge,
        shake,
        stars: [],
    };
}

export function cardNodes(frames, index, frame) {
    const nodes = {};
    const prefix = `card${index}`;
    nodes[`${prefix}.root`] = [frame.x, frame.y, frame.w, frame.h];
    nodes[`${prefix}.surface`] = [frames.surface.x, frames.surface.y, frames.surface.w, frames.surface.h];
    const inner = (rect) => [rect.x, rect.y, rect.w, rect.h];
    nodes[`${prefix}.image`] = inner(frames.image);
    nodes[`${prefix}.name`] = inner(frames.name);
    if (frames.date) nodes[`${prefix}.date`] = inner(frames.date);
    if (frames.badge) nodes[`${prefix}.badge`] = inner(frames.badge);
    nodes[`${prefix}.shake`] = inner(frames.shake);
    frames.stars.forEach((rect, star) => {
        nodes[`${prefix}.star${star}`] = inner(rect);
    });
    return nodes;
}
