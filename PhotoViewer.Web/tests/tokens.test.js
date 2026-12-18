import { test } from "node:test";
import assert from "node:assert/strict";
import { createTokens, colorToCss } from "../src/core/tokens.js";
import { applyTokenVariables } from "../src/shell/dom.js";
import baseTokens, { platformTokens } from "../src/tokens.g.js";
import { manualClock } from "../src/core/clock.js";

test("令牌：基准值可读，缺失令牌立即抛错", () => {
    const t = createTokens();
    assert.equal(t("film.card.width"), 90);
    assert.equal(t("motion.film.scroll.duration"), 350);
    assert.throws(() => t("film.card.nope"), /缺少设计令牌/);
});

test("令牌：平台配置档只覆盖登记的平台值", () => {
    assert.equal(createTokens("web")("filter.toggle.width"), 90);
    assert.equal(createTokens("mac")("filter.toggle.width"), 90);
    assert.throws(() => createTokens("vr"), /未知平台配置档/);
});

test("令牌：导出键集覆盖基准与平台覆盖，平台值真正写进 CSS 变量", () => {
    const t = createTokens("web");
    for (const name of [...Object.keys(baseTokens), ...Object.keys(platformTokens.web)]) {
        assert.ok(t.names.includes(name), `CSS 变量键集缺少 ${name}`);
        assert.equal(t.has(name), true, `平台键 ${name} 未合并`);
    }
    const root = { style: { values: new Map(), setProperty(key, value) { this.values.set(key, value); } } };
    applyTokenVariables(root, t, t.names);
    assert.equal(t("toolbar.exif.value.fontWeight"), 700);
    assert.equal(root.style.values.get("--pv-toolbar-exif-value-fontWeight"), "700");
    assert.equal(root.style.values.get("--pv-dropdown-chevron-size"), "9px");
    assert.equal(root.style.values.get("--pv-popup-shadow-offsetY"), "8px");
    assert.equal(root.style.values.get("--pv-color-popup-shadow"), "rgba(0, 0, 0, 0.451)");
    assert.equal(t.unit("film.card.width"), "pt");
    assert.equal(t.unit("image.focus.followTolerance"), "ratio");
    assert.equal(root.style.values.get("--pv-image-focus-followTolerance"), "0.05");
    assert.equal(root.style.values.get("--pv-motion-sim-params-throttle"), "150");
});

test("令牌：#AARRGGBB 转 CSS rgba", () => {
    assert.equal(colorToCss("#0A84FF"), "#0A84FF");
    assert.equal(colorToCss("#88000000"), "rgba(0, 0, 0, 0.533)");
});

test("假时钟：定时器按到期顺序执行，帧回调每步一次", () => {
    const clock = manualClock();
    const order = [];
    clock.setTimeout(() => order.push("b"), 300);
    clock.setTimeout(() => order.push("a"), 100);
    let frames = 0;
    const tick = () => { frames++; if (clock.now() < 100) clock.requestFrame(tick); };
    clock.requestFrame(tick);
    clock.advance(400);
    assert.deepEqual(order, ["a", "b"]);
    assert.ok(frames >= 6 && frames <= 8);
    assert.equal(clock.pendingTimers(), 0);
});
