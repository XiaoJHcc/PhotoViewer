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
    assert.deepEqual(navigationStyle(t, false), {
        longEdge: 150,
        cornerRadius: 15,
        frameThickness: 1.5,
        frameMinCornerRadius: 4,
        frameMinExtent: 12,
        scrimHeight: 24,
        labelHeight: 15,
        percentFontSize: 11.5,
        percentBottomInset: 5,
        percentHorizontalInset: 6,
        shadowBlur: 12,
        shadowOffsetY: 4,
    });
    const compact = navigationStyle(t, true);
    assert.equal(compact.longEdge, 100);
    assert.equal(compact.cornerRadius, 10);
    assert.equal(compact.frameThickness, 1.25);
    assert.equal(compact.frameMinCornerRadius, 3);
    assert.equal(compact.frameMinExtent, 10);
    assert.equal(compact.scrimHeight, 18);
    assert.equal(compact.labelHeight, 13);
    assert.equal(compact.percentFontSize, 10);
    assert.equal(compact.percentBottomInset, 3);
    assert.equal(compact.percentHorizontalInset, 4);
    assert.equal(compact.shadowBlur, 8);
    assert.equal(compact.shadowOffsetY, 3);
});

test("IMAGE-06：可见框按真实视口取形，不足最小边长时以中心扩展并钳制", () => {
    const regular = computeVisualViewportRect(56.25, 41.25, 37.5, 30, 150, 112.5, 12);
    assert.deepEqual(regular, { x: 56.25, y: 41.25, w: 37.5, h: 30 });

    const expanded = computeVisualViewportRect(45, 37.5, 10, 10, 100, 75, 10);
    assert.deepEqual(expanded, { x: 45, y: 37.5, w: 10, h: 10 });

    const clamped = computeVisualViewportRect(0, 0, 4, 4, 100, 75, 10);
    assert.deepEqual(clamped, { x: 0, y: 0, w: 10, h: 10 });

    const edge = computeVisualViewportRect(98, 73, 4, 4, 100, 75, 10);
    assert.deepEqual(edge, { x: 90, y: 65, w: 10, h: 10 });
});

test("IMAGE-06：四角圆角与外容器同心并在角上贴合外圆角", () => {
    const corner = { x: 0, y: 0, w: 20, h: 20 };
    assert.deepEqual(computeConcentricCornerRadii(corner, 150, 112.5, 12, 4), {
        topLeft: 10,
        topRight: 4,
        bottomRight: 4,
        bottomLeft: 4,
    });

    const centered = { x: 62.5, y: 48.75, w: 25, h: 15 };
    assert.deepEqual(computeConcentricCornerRadii(centered, 150, 112.5, 12, 4), {
        topLeft: 4,
        topRight: 4,
        bottomRight: 4,
        bottomLeft: 4,
    });

    const minExtent = { x: 90, y: 65, w: 10, h: 10 };
    const compact = computeConcentricCornerRadii(minExtent, 100, 75, 9, 3);
    near(compact.topLeft, 3);
    near(compact.bottomRight, 5);
});
