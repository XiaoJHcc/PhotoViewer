import { test } from "node:test";
import assert from "node:assert/strict";
import { createTokens } from "../src/core/tokens.js";
import {
    computeConcentricCornerRadii,
    computeVisualViewportRect,
    navigationStyle,
} from "../src/core/navigation.js";

const t = createTokens("web");

function near(actual, expected, message = "") {
    assert.ok(
        Math.abs(actual - expected) < 1e-9,
        `${message} 期望 ${expected}，实际 ${actual}`,
    );
}

test("IMAGE-06：宽/紧凑形态样式取对应令牌", () => {
    const regular = {
        longEdge: t("nav.longEdge"),
        cornerRadius: t("nav.cornerRadius"),
        frameThickness: t("nav.frame.thickness"),
        frameMinCornerRadius: t("nav.frame.minCornerRadius"),
        frameMinExtent: t("nav.frame.minExtent"),
        scrimHeight: t("nav.scrim.height"),
        labelHeight: t("nav.label.height"),
        percentFontSize: t("nav.percent.fontSize"),
        percentBottomInset: t("nav.percent.bottomInset"),
        percentHorizontalInset: t("nav.percent.horizontalInset"),
        shadowBlur: t("nav.shadow.blur"),
        shadowOffsetY: t("nav.shadow.offsetY"),
    };
    assert.deepEqual(navigationStyle(t, false), regular);
    assert.deepEqual(navigationStyle(t, true), {
        longEdge: t("nav.compact.longEdge"),
        cornerRadius: t("nav.compact.cornerRadius"),
        frameThickness: t("nav.compact.frame.thickness"),
        frameMinCornerRadius: t("nav.compact.frame.minCornerRadius"),
        frameMinExtent: t("nav.compact.frame.minExtent"),
        scrimHeight: t("nav.compact.scrim.height"),
        labelHeight: t("nav.compact.label.height"),
        percentFontSize: t("nav.compact.percent.fontSize"),
        percentBottomInset: t("nav.compact.percent.bottomInset"),
        percentHorizontalInset: t("nav.compact.percent.horizontalInset"),
        shadowBlur: t("nav.compact.shadow.blur"),
        shadowOffsetY: t("nav.compact.shadow.offsetY"),
    });
});

test("IMAGE-06：可见框按真实视口取形，不足最小边长时以中心扩展并钳制", () => {
    const navW = t("nav.longEdge");
    const navH = navW * 3 / 4;
    const minExtent = t("nav.frame.minExtent");
    const regularFrame = { x: navW / 4, y: navH / 4, w: navW / 4, h: navH / 4 };
    const regular = computeVisualViewportRect(
        regularFrame.x, regularFrame.y, regularFrame.w, regularFrame.h, navW, navH, minExtent,
    );
    assert.deepEqual(regular, regularFrame);

    const compactW = t("nav.compact.longEdge");
    const compactH = compactW * 3 / 4;
    const compactMin = t("nav.compact.frame.minExtent");
    const smallSide = compactMin * 0.4;
    const expandedFrame = { x: compactW * 0.45, y: compactH * 0.5, w: compactMin, h: compactMin };
    const expanded = computeVisualViewportRect(
        expandedFrame.x, expandedFrame.y, expandedFrame.w, expandedFrame.h, compactW, compactH, compactMin,
    );
    assert.deepEqual(expanded, expandedFrame);

    const clamped = computeVisualViewportRect(
        0, 0, smallSide, smallSide, compactW, compactH, compactMin,
    );
    assert.deepEqual(clamped, { x: 0, y: 0, w: compactMin, h: compactMin });

    const edge = computeVisualViewportRect(
        compactW - smallSide, compactH - smallSide, smallSide, smallSide, compactW, compactH, compactMin,
    );
    assert.deepEqual(edge, {
        x: compactW - compactMin, y: compactH - compactMin, w: compactMin, h: compactMin,
    });
});

test("IMAGE-06：四角圆角与外容器同心并在角上贴合外圆角", () => {
    const navW = t("nav.longEdge");
    const navH = navW * 3 / 4;
    const outer = t("nav.cornerRadius");
    const minCorner = t("nav.frame.minCornerRadius");
    const corner = { x: 0, y: 0, w: 20, h: 20 };
    const cornerExpected = Math.min(outer, corner.w / 2);
    assert.deepEqual(computeConcentricCornerRadii(corner, navW, navH, outer, minCorner), {
        topLeft: cornerExpected,
        topRight: minCorner,
        bottomRight: minCorner,
        bottomLeft: minCorner,
    });

    const centered = {
        x: (navW - 25) / 2,
        y: (navH - 15) / 2,
        w: 25,
        h: 15,
    };
    assert.deepEqual(computeConcentricCornerRadii(centered, navW, navH, outer, minCorner), {
        topLeft: minCorner,
        topRight: minCorner,
        bottomRight: minCorner,
        bottomLeft: minCorner,
    });

    const compactW = t("nav.compact.longEdge");
    const compactH = compactW * 3 / 4;
    const compactMin = t("nav.compact.frame.minExtent");
    const compactOuter = t("nav.compact.cornerRadius");
    const compactMinCorner = t("nav.compact.frame.minCornerRadius");
    const minExtent = {
        x: compactW - compactMin,
        y: compactH - compactMin,
        w: compactMin,
        h: compactMin,
    };
    const compact = computeConcentricCornerRadii(
        minExtent, compactW, compactH, compactOuter, compactMinCorner,
    );
    near(compact.topLeft, compactMinCorner);
    near(compact.bottomRight, Math.min(Math.max(compactOuter, compactMinCorner), compactMin / 2));
});
