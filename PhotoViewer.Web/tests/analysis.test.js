import { test } from "node:test";
import assert from "node:assert/strict";
import { createTokens } from "../src/core/tokens.js";
import { manualClock } from "../src/core/clock.js";
import { AnalysisPresenter, isValidFocus } from "../src/core/analysis.js";
import { featuresFor } from "../src/core/features.js";
import { createStore } from "../src/render/store.js";
import { GRID } from "../src/core/types.js";
import { getString } from "../src/strings.g.js";

const t = createTokens();

const flush = () => new Promise((resolve) => setImmediate(resolve));

function photo(id, overrides = {}) {
    return {
        id,
        folderId: "f",
        name: `${id}.jpg`,
        stem: id,
        ext: ".jpg",
        size: 1,
        modified: 0,
        taken: 0,
        tzOffset: 0,
        rating: 0,
        width: 6000,
        height: 4000,
        orientation: 1,
        focus: null,
        exif: {},
        shake: false,
        fingerprint: `fp-${id}`,
        extracted: true,
        scene: { base: 1, variant: 0 },
        ...overrides,
    };
}

function abortError() {
    const error = new Error("aborted");
    error.name = "AbortError";
    return error;
}

function delayed(clock, ms, value, signal, ignoreAbort) {
    if (signal?.aborted && !ignoreAbort) return Promise.reject(abortError());
    if (!ms) return Promise.resolve(value);
    return new Promise((resolve, reject) => {
        const timer = clock.setTimeout(() => resolve(value), ms);
        if (ignoreAbort) return;
        signal?.addEventListener("abort", () => {
            clock.clearTimeout(timer);
            reject(abortError());
        }, { once: true });
    });
}

function makeStore(clock, options = {}) {
    const {
        features = new Map(),
        readDelay = 0,
        computeDelay = 0,
        computeFeatures = (target) => featuresFor(target),
        failRead = false,
        failCompute = null,
        ignoreAbort = false,
    } = options;
    const calls = { read: [], compute: [] };
    const store = {
        calls,
        read(target, { signal } = {}) {
            calls.read.push({ photo: target, signal });
            if (failRead) return Promise.reject(new Error("read failed"));
            const wait = typeof readDelay === "function" ? readDelay(target) : readDelay;
            return delayed(clock, wait, features.get(target.id) ?? null, signal, ignoreAbort);
        },
        compute(target, { signal, variant, scope } = {}) {
            calls.compute.push({ photo: target, variant, scope, signal });
            if (failCompute && failCompute(scope, target)) return Promise.reject(new Error("compute failed"));
            return delayed(clock, computeDelay, computeFeatures(target, variant, scope), signal, ignoreAbort);
        },
        extractGroup: async () => {},
    };
    return store;
}

function tile(presenter, kind) {
    return presenter.tiles().find((entry) => entry.kind === kind);
}

test("ANALYSIS-01：瓦片顺序固定，对焦点瓦片只在该照片有对焦数据时出现", () => {
    const clock = manualClock();
    const presenter = new AnalysisPresenter({ t, clock, store: makeStore(clock) });

    presenter.setPhoto(photo("a"));
    assert.deepEqual(
        presenter.tiles().map((entry) => entry.kind),
        ["center", "histogram", "pca", "cosine", "sharpness", "shake"],
    );
    assert.deepEqual(
        presenter.tiles().map((entry) => entry.label),
        ["中心", "直方图", "DINO PCA", "Cosine 16,16", "锐度", "抖动拖影"],
    );

    presenter.setPhoto(photo("b", { focus: { x: 0.4, y: 0.5, w: 0.1, h: 0.08 } }));
    assert.deepEqual(
        presenter.tiles().map((entry) => entry.kind),
        ["focus", "center", "histogram", "pca", "cosine", "sharpness", "shake"],
    );
    assert.equal(tile(presenter, "focus").label, "对焦点");

    presenter.setPhoto(photo("c", { focus: { x: 0.4, y: 0.5, w: 0, h: 0.08 } }));
    assert.equal(presenter.tiles().some((entry) => entry.kind === "focus"), false);
    assert.equal(isValidFocus({ x: 0.4, y: 0.5, w: 0, h: 0.08 }), false);
});

test("ANALYSIS-01：隐藏即取消在途任务并清空诊断与准星", () => {
    const clock = manualClock();
    const store = makeStore(clock, { readDelay: 100 });
    const presenter = new AnalysisPresenter({ t, clock, store });

    presenter.setVisible(true);
    presenter.setDisplaySurfaceReady(true);
    presenter.setPhoto(photo("a"));
    assert.equal(store.calls.read.length, 1);

    presenter.clickDiagnostic(0.25, 0.75);
    assert.deepEqual(presenter.crosshair, { u: 0.25, v: 0.75 });

    presenter.setVisible(false);
    assert.equal(presenter.crosshair, null);
    assert.equal(store.calls.read[0].signal.aborted, true);
    assert.equal(clock.pendingTimers(), 0);
    assert.equal(tile(presenter, "pca").state, "empty");
    assert.equal(tile(presenter, "pca").message, "未提取");

    const reads = store.calls.read.length;
    presenter.setPhoto(photo("b"));
    assert.equal(store.calls.read.length, reads);
});

test("ANALYSIS-08：准星落准、cosine 参考点按 patch 网格、重复点同一格不重算", async () => {
    const clock = manualClock();
    const target = photo("a");
    const store = makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();

    assert.equal(tile(presenter, "pca").state, "content");
    assert.equal(tile(presenter, "cosine").label, "Cosine 16,16");

    presenter.clickDiagnostic(0.3, 0.7);
    assert.deepEqual(presenter.crosshair, { u: 0.3, v: 0.7 });
    assert.equal(tile(presenter, "cosine").label, "Cosine 9,22");

    const map = presenter.cosineMap();
    assert.ok(map instanceof Float32Array);
    assert.equal(map.length, GRID * GRID);
    assert.ok(Math.abs(map[22 * GRID + 9] - 1) < 1e-5);

    presenter.clickDiagnostic(0.31, 0.71);
    assert.equal(presenter.cosineMap(), map);

    presenter.clickBlank();
    assert.equal(presenter.crosshair, null);
    assert.equal(tile(presenter, "cosine").label, "Cosine 9,22");

    presenter.clickDiagnostic(0.05, 0.95);
    presenter.setPhoto(photo("b"));
    assert.deepEqual(presenter.crosshair, { u: 0.05, v: 0.95 });
    assert.equal(tile(presenter, "cosine").label, "Cosine 16,16");
});

test("ANALYSIS-08：点按空白清除准星但保留 cosine 参考点；无 patch 数据只动准星", async () => {
    const clock = manualClock();
    const target = photo("a");
    const bare = featuresFor(target);
    const noPatches = { ...bare, patches: null };
    const store = makeStore(clock, { features: new Map([[target.id, noPatches]]) });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();

    presenter.clickDiagnostic(0.3, 0.7);
    assert.deepEqual(presenter.crosshair, { u: 0.3, v: 0.7 });
    assert.equal(tile(presenter, "cosine").label, "Cosine 16,16");
    assert.equal(presenter.cosineMap(), null);

    presenter.clickDiagnostic(1.4, 0.2);
    assert.equal(presenter.crosshair, null);
    assert.equal(tile(presenter, "cosine").label, "Cosine 16,16");

    presenter.clickDiagnostic(0.2, 0.2);
    assert.deepEqual(presenter.crosshair, { u: 0.2, v: 0.2 });
    presenter.setPhoto(null);
    assert.equal(presenter.crosshair, null);
    assert.equal(presenter.diagnostics(), null);
});

test("ANALYSIS-09：只读库优先；缺结果且即时计算关闭时保持未提取、零推理", async () => {
    const clock = manualClock();
    const target = photo("a");
    const store = makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();
    assert.equal(store.calls.read.length, 1);
    assert.equal(store.calls.compute.length, 0);
    assert.equal(tile(presenter, "pca").state, "content");

    const emptyStore = makeStore(clock);
    const empty = new AnalysisPresenter({ t, clock, store: emptyStore });
    empty.setDisplaySurfaceReady(true);
    empty.setVisible(true);
    empty.setPhoto(photo("b"));
    await flush();
    clock.advance(2000);
    await flush();
    assert.equal(emptyStore.calls.compute.length, 0);
    assert.equal(tile(empty, "pca").state, "empty");
    assert.equal(tile(empty, "pca").message, "未提取");
    assert.equal(tile(empty, "histogram").state, "empty");
});

test("ANALYSIS-09：先读当前图既有数据；增强态下启用侧重算、禁用侧保留只读结果", async () => {
    const clock = manualClock();
    const target = photo("a");
    const store = makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setImmediateDino(true);
    presenter.setEnhanced(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();

    assert.equal(store.calls.read.length, 1, "增强态也应先读当前图既有数据");
    assert.equal(store.calls.compute.length, 1, "库已有结果时启用侧仍应按增强图重算");
    assert.equal(store.calls.compute[0].scope, "dino");
    assert.equal(store.calls.compute[0].variant, "enhanced");
    assert.equal(tile(presenter, "pca").state, "content");
    assert.equal(tile(presenter, "sharpness").state, "content", "禁用侧应保留只读 CV 结果");

    const emptyStore = makeStore(clock);
    const missing = new AnalysisPresenter({ t, clock, store: emptyStore });
    missing.setImmediateDino(true);
    missing.setEnhanced(true);
    missing.setVisible(true);
    missing.setPhoto(photo("b"));
    await flush();
    assert.equal(emptyStore.calls.read.length, 1);
    assert.equal(emptyStore.calls.compute.length, 1);
    assert.equal(emptyStore.calls.compute[0].variant, "enhanced");
    assert.equal(emptyStore.calls.compute[0].scope, "dino");
    assert.equal(tile(missing, "pca").state, "content");
    assert.equal(tile(missing, "sharpness").state, "empty", "DINO 现算不得顺带生成 CV");
});

test("ANALYSIS-09：库命中且未开雾天增强时启用侧不现算", async () => {
    const clock = manualClock();
    const target = photo("a");
    const store = makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setImmediateDino(true);
    presenter.setImmediateCv(true);
    presenter.setEnhanced(false);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();
    assert.equal(store.calls.read.length, 1);
    assert.equal(store.calls.compute.length, 0, "库命中且无增强时不应再现算");
    assert.equal(tile(presenter, "pca").state, "content");
    assert.equal(tile(presenter, "sharpness").state, "content");
});

test("ANALYSIS-09：未提取回退让位同时等缩略图通道空闲，超时后照常计算", async () => {
    const clock = manualClock();
    let busy = true;
    const store = makeStore(clock);
    const presenter = new AnalysisPresenter({ t, clock, store, thumbnailsBusy: () => busy });
    presenter.setImmediateDino(true);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(photo("a"));
    await flush();

    clock.advance(500);
    await flush();
    clock.advance(300);
    await flush();
    assert.equal(store.calls.compute.length, 0, "缩略图通道忙时不应开始计算");

    busy = false;
    clock.advance(100);
    await flush();
    assert.equal(store.calls.compute.length, 1, "通道空闲后应开始计算");

    const timeoutStore = makeStore(clock);
    const stuck = new AnalysisPresenter({ t, clock, store: timeoutStore, thumbnailsBusy: () => true });
    stuck.setImmediateDino(true);
    stuck.setDisplaySurfaceReady(true);
    stuck.setVisible(true);
    stuck.setPhoto(photo("b"));
    await flush();
    clock.advance(500);
    await flush();
    clock.advance(t("motion.analysis.fallback.yieldTimeout"));
    await flush();
    assert.equal(timeoutStore.calls.compute.length, 1, "超过让位上限后仍应计算");
});

test("ANALYSIS-09：未提取回退先延迟 500ms，快速切图期间零计算", async () => {
    const clock = manualClock();
    const first = photo("a");
    const second = photo("b");
    const store = makeStore(clock);
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setImmediateDino(true);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);

    presenter.setPhoto(first);
    await flush();
    assert.equal(tile(presenter, "pca").state, "pending");
    assert.equal(tile(presenter, "pca").message, "计算中…");
    clock.advance(499);
    await flush();
    assert.equal(store.calls.compute.length, 0);

    clock.advance(1);
    await flush();
    assert.equal(store.calls.compute.length, 1);
    assert.equal(store.calls.compute[0].variant, "original");
    assert.equal(tile(presenter, "pca").state, "content");

    const quickStore = makeStore(clock);
    const quick = new AnalysisPresenter({ t, clock, store: quickStore });
    quick.setImmediateDino(true);
    quick.setDisplaySurfaceReady(true);
    quick.setVisible(true);
    quick.setPhoto(first);
    await flush();
    clock.advance(100);
    await flush();
    quick.setPhoto(second);
    await flush();
    clock.advance(400);
    await flush();
    assert.equal(quickStore.calls.compute.length, 0);
    clock.advance(100);
    await flush();
    assert.equal(quickStore.calls.compute.length, 1);
    assert.equal(quickStore.calls.compute[0].photo.id, second.id);
});

test("ANALYSIS-10：切图保留上一张瓦片直到新数据到达，过期结果丢弃", async () => {
    const clock = manualClock();
    const a = photo("a", { shake: true, scene: { base: 11, variant: 0 } });
    const b = photo("b", { shake: false, scene: { base: 12, variant: 0 } });
    const store = makeStore(clock, {
        features: new Map([[a.id, featuresFor(a)], [b.id, featuresFor(b)]]),
        readDelay: (target) => (target.id === b.id ? 50 : 0),
    });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(a);
    await flush();
    assert.equal(tile(presenter, "shake").label, "抖动");

    presenter.setPhoto(b);
    assert.equal(tile(presenter, "shake").label, "抖动");
    assert.equal(tile(presenter, "shake").state, "content");

    clock.advance(50);
    await flush();
    assert.equal(tile(presenter, "shake").label, "稳定");

    const slow = makeStore(clock, {
        features: new Map([[a.id, featuresFor(a)], [b.id, featuresFor(b)]]),
        readDelay: (target) => (target.id === a.id ? 200 : 0),
        ignoreAbort: true,
    });
    const stale = new AnalysisPresenter({ t, clock, store: slow });
    stale.setDisplaySurfaceReady(true);
    stale.setVisible(true);
    stale.setPhoto(a);
    stale.setPhoto(b);
    await flush();
    assert.equal(tile(stale, "shake").label, "稳定");
    clock.advance(200);
    await flush();
    assert.equal(tile(stale, "shake").label, "稳定");
});

test("ANALYSIS-10：只读库按指纹缓存，切回已缓存照片直接出图", async () => {
    const clock = manualClock();
    const a = photo("a");
    const b = photo("b");
    const store = makeStore(clock, {
        features: new Map([[a.id, featuresFor(a)], [b.id, featuresFor(b)]]),
    });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(a);
    await flush();
    presenter.setPhoto(b);
    await flush();
    assert.equal(store.calls.read.length, 2);

    presenter.setPhoto(a);
    assert.equal(tile(presenter, "pca").state, "content");
    assert.equal(store.calls.read.length, 2);
});

test("ANALYSIS-10：单张读取失败回落到可区分的失败状态并可恢复", async () => {
    const clock = manualClock();
    const failingStore = makeStore(clock, { failRead: true });
    const presenter = new AnalysisPresenter({ t, clock, store: failingStore });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(photo("a"));
    await flush();
    assert.equal(failingStore.calls.read.length, 1);
    assert.equal(tile(presenter, "pca").state, "failed");
    assert.equal(tile(presenter, "pca").message, getString("analysis.state.failed"));

    const outcomeStore = makeStore(clock, { features: new Map([["b", null]]) });
    const ok = new AnalysisPresenter({ t, clock, store: outcomeStore });
    ok.setDisplaySurfaceReady(true);
    ok.setVisible(true);
    ok.setPhoto(photo("b"));
    await flush();
    assert.equal(tile(ok, "pca").state, "empty");
    assert.equal(tile(ok, "pca").message, "未提取");
    assert.notEqual(tile(ok, "pca").state, "failed");
});

test("ANALYSIS-07：直方图 256 桶、最后一次为准、隐藏或代理期清空", async () => {
    const clock = manualClock();
    const target = photo("a");
    const presenter = new AnalysisPresenter({ t, clock, store: makeStore(clock) });
    presenter.setVisible(true);
    presenter.setPhoto(target);
    presenter.setHistogramSource(new Uint8ClampedArray(16), 2, 2);
    assert.equal(presenter.histogram(), null);

    presenter.setDisplaySurfaceReady(true);
    const first = new Uint8ClampedArray([255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]);
    const second = new Uint8ClampedArray([10, 10, 10, 255, 20, 20, 20, 255, 30, 30, 30, 255, 40, 40, 40, 255]);
    presenter.setHistogramSource(first, 2, 2);
    presenter.setHistogramSource(second, 2, 2);
    assert.equal(tile(presenter, "histogram").state, "pending");
    clock.advance(16);
    await flush();

    const histogram = presenter.histogram();
    assert.equal(histogram.r.length, 256);
    assert.equal(histogram.count, 4);
    assert.equal(histogram.r[255], 0);
    assert.equal(histogram.r[10], 1);
    assert.equal(histogram.luma[10], 1);
    assert.equal(tile(presenter, "histogram").state, "content");

    presenter.setHistogramSource(first, 2, 2);
    clock.advance(16);
    await flush();
    assert.equal(presenter.histogram().r[255], 2);
    assert.equal(presenter.histogram().luma[255], 1);
    assert.equal(presenter.histogram().luma[54], 1);
    assert.equal(presenter.histogram().luma[182], 1);
    assert.equal(presenter.histogram().luma[18], 1);

    presenter.setDisplaySurfaceReady(false);
    assert.equal(presenter.histogram(), null);
    assert.equal(tile(presenter, "histogram").state, "empty");

    presenter.setVisible(false);
    assert.equal(presenter.histogram(), null);
});

test("ANALYSIS-06：代理期细节预览留空，Full 就绪后出图", () => {
    const clock = manualClock();
    const target = photo("a", { focus: { x: 0.5, y: 0.5, w: 0.1, h: 0.1 } });
    const presenter = new AnalysisPresenter({ t, clock, store: makeStore(clock) });
    presenter.setVisible(true);
    presenter.setPhoto(target);
    assert.equal(tile(presenter, "focus").state, "empty");
    assert.equal(tile(presenter, "center").state, "empty");
    assert.equal(tile(presenter, "histogram").state, "empty");

    presenter.setDisplaySurfaceReady(true);
    assert.equal(tile(presenter, "focus").state, "content");
    assert.equal(tile(presenter, "center").state, "content");
});

test("ANALYSIS-06：同一张照片 EXIF 异步到达后插入对焦点瓦片，不清空准星", async () => {
    const clock = manualClock();
    const target = photo("a");
    const presenter = new AnalysisPresenter({
        t,
        clock,
        store: makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) }),
    });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();
    presenter.clickDiagnostic(0.4, 0.6);

    const updated = { ...target, focus: { x: 0.4, y: 0.6, w: 0.1, h: 0.1 } };
    presenter.setPhoto(updated);
    assert.equal(presenter.photo, updated);
    assert.deepEqual(presenter.crosshair, { u: 0.4, v: 0.6 });
    assert.equal(tile(presenter, "focus").state, "content");
});

test("ANALYSIS-06：裁剪窗口按显示朝向取整并夹到边界", () => {
    const clock = manualClock();
    const target = photo("a", { focus: { x: 0.005, y: 0.995, w: 0.1, h: 0.05 } });
    const presenter = new AnalysisPresenter({ t, clock, store: makeStore(clock) });
    presenter.setPhoto(target);

    assert.deepEqual(presenter.detailCrop("center", 100, 2, { width: 6000, height: 4000 }), {
        cx: 3000,
        cy: 2000,
        w: 200,
        h: 200,
    });
    assert.deepEqual(presenter.detailCrop("focus", 100, 2, { width: 6000, height: 4000 }), {
        cx: 100,
        cy: 3900,
        w: 200,
        h: 200,
    });
    assert.deepEqual(presenter.detailCrop("center", 100, 2, { width: 120, height: 80 }), {
        cx: 60,
        cy: 40,
        w: 120,
        h: 80,
    });
    assert.deepEqual(presenter.detailCrop("center", 100, 2, { width: 4000, height: 6000 }), {
        cx: 2000,
        cy: 3000,
        w: 200,
        h: 200,
    });
    assert.equal(presenter.detailCrop("center", 100, 2, { width: 0, height: 0 }), null);

    assert.deepEqual(presenter.highlightRect("focus", 100, 2, { width: 6000, height: 4000 }), {
        cx: 300,
        cy: 3900,
        w: 600,
        h: 200,
    });
    assert.deepEqual(presenter.highlightRect("center", 100, 2, { width: 6000, height: 4000 }), {
        cx: 3000,
        cy: 2000,
        w: 200,
        h: 200,
    });
});

test("ANALYSIS-04：绿框只在悬停/定格细节预览时存在，离开、换图与隐藏立即清除", () => {
    const clock = manualClock();
    const presenter = new AnalysisPresenter({ t, clock, store: makeStore(clock) });
    presenter.setVisible(true);
    presenter.setPhoto(photo("a"));

    assert.equal(presenter.hoverDetail("center"), "center");
    assert.equal(presenter.hoverKind, "center");
    presenter.setPhoto(photo("b"));
    assert.equal(presenter.hoverKind, null);

    presenter.hoverDetail("center");
    presenter.setVisible(false);
    assert.equal(presenter.hoverKind, null);

    presenter.setVisible(true);
    assert.equal(presenter.hoverDetail("pca"), null);
});

test("ANALYSIS-04：活动目标唯一，绿框与准星、双击定位互不影响", () => {
    const clock = manualClock();
    const calls = [];
    const presenter = new AnalysisPresenter({
        t,
        clock,
        store: makeStore(clock),
        onLocate: (u, v) => calls.push({ u, v }),
    });
    presenter.setVisible(true);
    const target = photo("a", { focus: { x: 0.2, y: 0.3, w: 0.1, h: 0.1 } });
    presenter.setPhoto(target);

    presenter.clickDiagnostic(0.25, 0.75);
    assert.equal(presenter.hoverKind, null);

    assert.equal(presenter.hoverDetail("center"), "center");
    assert.deepEqual(presenter.crosshair, { u: 0.25, v: 0.75 });
    assert.equal(presenter.hoverDetail("focus"), "focus");
    assert.equal(presenter.hoverKind, "focus");

    presenter.locateDetail("focus");
    assert.deepEqual(calls, [{ u: 0.2, v: 0.3 }]);
    assert.equal(presenter.hoverKind, "focus");
    assert.deepEqual(presenter.crosshair, { u: 0.25, v: 0.75 });

    presenter.hoverDetail(null);
    assert.equal(presenter.hoverKind, null);
    assert.deepEqual(presenter.crosshair, { u: 0.25, v: 0.75 });
});

test("ANALYSIS-04：双击细节预览抛出定位事件，不改变照片与评分", () => {
    const clock = manualClock();
    const calls = [];
    const presenter = new AnalysisPresenter({
        t,
        clock,
        store: makeStore(clock),
        onLocate: (u, v) => calls.push({ u, v }),
    });
    const target = photo("a", { focus: { x: 0.25, y: 0.75, w: 0.1, h: 0.1 }, rating: 3 });
    presenter.setPhoto(target);

    presenter.locateDetail("center");
    presenter.locateDetail("focus");
    presenter.locateDetail("pca");
    assert.deepEqual(calls, [{ u: 0.5, v: 0.5 }, { u: 0.25, v: 0.75 }]);
    assert.equal(presenter.photo, target);
    assert.equal(target.rating, 3);
});

test("EDITION-03：DINO/CV 四种开关组合按侧独立现算，另一侧保持未提取", async () => {
    const clock = manualClock();
    const cases = [
        { dino: false, cv: false, pca: "empty", sharpness: "empty", scopes: [] },
        { dino: true, cv: false, pca: "content", sharpness: "empty", scopes: ["dino"] },
        { dino: false, cv: true, pca: "empty", sharpness: "content", scopes: ["cv"] },
        { dino: true, cv: true, pca: "content", sharpness: "content", scopes: ["cv", "dino"] },
    ];
    for (const [index, entry] of cases.entries()) {
        const store = makeStore(clock);
        const presenter = new AnalysisPresenter({ t, clock, store });
        presenter.setImmediateDino(entry.dino);
        presenter.setImmediateCv(entry.cv);
        presenter.setDisplaySurfaceReady(true);
        presenter.setVisible(true);
        presenter.setPhoto(photo(`combo-${index}`));
        await flush();
        clock.advance(500);
        await flush();
        assert.equal(tile(presenter, "pca").state, entry.pca, `组合 ${index} PCA 状态`);
        assert.equal(tile(presenter, "sharpness").state, entry.sharpness, `组合 ${index} 锐度状态`);
        assert.deepEqual(store.calls.compute.map((call) => call.scope).sort(), entry.scopes, `组合 ${index} 计算范围`);
        assert.equal(tile(presenter, "pca").message, entry.pca === "empty" ? "未提取" : null);
    }
});

test("EDITION-03：既有库结果两侧都显示，不受即时计算开关影响且不再现算", async () => {
    const clock = manualClock();
    const target = photo("a");
    const store = makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setImmediateDino(false);
    presenter.setImmediateCv(false);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();
    assert.equal(tile(presenter, "pca").state, "content");
    assert.equal(tile(presenter, "sharpness").state, "content");
    assert.equal(store.calls.compute.length, 0);
});

test("EDITION-03：一侧现算失败不影响另一侧结果，失败可区分", async () => {
    const clock = manualClock();
    const store = makeStore(clock, { failCompute: (scope) => scope === "dino" });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setImmediateDino(true);
    presenter.setImmediateCv(true);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(photo("a"));
    await flush();
    clock.advance(500);
    await flush();
    assert.equal(tile(presenter, "pca").state, "failed");
    assert.equal(tile(presenter, "pca").message, getString("analysis.state.failed"));
    assert.equal(tile(presenter, "sharpness").state, "content");
    assert.equal(tile(presenter, "shake").state, "content");
});

test("EDITION-03：隐藏分析栏取消两侧在途现算", async () => {
    const clock = manualClock();
    const store = makeStore(clock, { computeDelay: 400 });
    const presenter = new AnalysisPresenter({ t, clock, store });
    presenter.setImmediateDino(true);
    presenter.setImmediateCv(true);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(photo("a"));
    await flush();
    clock.advance(500);
    await flush();
    assert.equal(store.calls.compute.length, 2);
    const signals = store.calls.compute.map((call) => call.signal);
    presenter.setVisible(false);
    assert.ok(signals.every((signal) => signal.aborted), "隐藏后未取消两侧在途计算");
    assert.equal(clock.pendingTimers(), 0);
});

test("EDITION-02/03：标准版只有 CV 瓦片，准星不建立 cosine 参考点", async () => {
    const clock = manualClock();
    const target = photo("a");
    const store = makeStore(clock, { features: new Map([[target.id, featuresFor(target)]]) });
    const presenter = new AnalysisPresenter({ t, clock, store, dino: false });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();
    assert.deepEqual(
        presenter.tiles().map((entry) => entry.kind),
        ["center", "histogram", "sharpness", "shake"],
    );
    presenter.clickDiagnostic(0.3, 0.7);
    assert.deepEqual(presenter.crosshair, { u: 0.3, v: 0.7 });
    assert.equal(presenter.cosineMap(), null);
    assert.equal(presenter.diagnostics().patches, undefined, "标准版不读取 DINO patch");
    assert.equal(presenter.cache.get(presenter.libraryKey(target)).patches, undefined, "标准版缓存了 DINO patch");
});

test("EDITION-02：标准版即使收到 DINO 即时计算开关也不发起 DINO 任务", async () => {
    const clock = manualClock();
    const store = makeStore(clock);
    const presenter = new AnalysisPresenter({ t, clock, store, dino: false });
    presenter.setImmediateDino(true);
    presenter.setImmediateCv(true);
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(photo("a"));
    await flush();
    clock.advance(500);
    await flush();
    assert.deepEqual(store.calls.compute.map((call) => call.scope), ["cv"]);
    assert.equal(tile(presenter, "sharpness").state, "content");
    assert.equal(tile(presenter, "pca"), undefined);
    assert.equal(tile(presenter, "cosine"), undefined);
});

test("EDITION-03：已提取图 + 增强的 DINO/CV 四组合（fake store）", async () => {
    const clock = manualClock();
    const base = featuresFor(photo("combo-fake"));
    const marker = (scope) => {
        if (scope === "dino") return { ...base, pca: new Float32Array(base.pca.length).fill(0.42) };
        return { ...base, sharpness: new Float32Array(base.sharpness.length).fill(0.42) };
    };
    const markerValue = Math.fround(0.42);
    const cases = [
        { dino: false, cv: false, calls: [], pca: base.pca[0], sharpness: base.sharpness[0] },
        { dino: true, cv: false, calls: ["dino:enhanced"], pca: markerValue, sharpness: base.sharpness[0] },
        { dino: false, cv: true, calls: ["cv:enhanced"], pca: base.pca[0], sharpness: markerValue },
        { dino: true, cv: true, calls: ["dino:enhanced", "cv:enhanced"], pca: markerValue, sharpness: markerValue },
    ];
    for (const [index, entry] of cases.entries()) {
        const target = photo(`combo-fake-${index}`);
        const store = makeStore(clock, {
            features: new Map([[target.id, base]]),
            computeFeatures: (photoValue, variant, scope) => marker(scope),
        });
        const presenter = new AnalysisPresenter({ t, clock, store });
        presenter.setImmediateDino(entry.dino);
        presenter.setImmediateCv(entry.cv);
        presenter.setEnhanced(true);
        presenter.setDisplaySurfaceReady(true);
        presenter.setVisible(true);
        presenter.setPhoto(target);
        await flush();
        assert.equal(store.calls.read.length, 1, `组合 ${index} 未先读只读库`);
        assert.deepEqual(store.calls.compute.map((call) => `${call.scope}:${call.variant}`), entry.calls,
            `组合 ${index} 增强重算范围`);
        assert.equal(tile(presenter, "pca").state, "content");
        assert.equal(tile(presenter, "sharpness").state, "content");
        const diagnostics = presenter.diagnostics();
        assert.equal(diagnostics.pca[0], entry.pca, `组合 ${index} DINO 结果`);
        assert.equal(diagnostics.sharpness[0], entry.sharpness, `组合 ${index} CV 结果`);
    }
});

test("EDITION-03：已提取图 + 增强的 DINO/CV 四组合（真实 store）", async () => {
    const cases = [
        { dino: false, cv: false, calls: [] },
        { dino: true, cv: false, calls: ["dino:enhanced"] },
        { dino: false, cv: true, calls: ["cv:enhanced"] },
        { dino: true, cv: true, calls: ["dino:enhanced", "cv:enhanced"] },
    ];
    for (const [index, entry] of cases.entries()) {
        const clock = manualClock();
        const target = photo(`combo-real-${index}`, { scene: { base: 900 + index, variant: 0 } });
        const store = createStore({ clock, readLatency: 0, computeLatency: 0 });
        const calls = [];
        const compute = store.compute.bind(store);
        store.compute = (photoValue, request = {}) => {
            calls.push(`${request.scope ?? "all"}:${request.variant ?? "original"}`);
            return compute(photoValue, request);
        };
        const presenter = new AnalysisPresenter({ t, clock, store });
        presenter.setImmediateDino(entry.dino);
        presenter.setImmediateCv(entry.cv);
        presenter.setEnhanced(true);
        presenter.setDisplaySurfaceReady(true);
        presenter.setVisible(true);
        presenter.setPhoto(target);
        for (let round = 0; round < 4; round += 1) {
            clock.advance(16);
            await flush();
        }
        assert.deepEqual(calls, entry.calls, `组合 ${index} 真实 store 增强重算范围`);
        assert.equal(tile(presenter, "pca").state, "content");
        assert.equal(tile(presenter, "sharpness").state, "content");
        assert.equal(store.stats().computed, entry.calls.length, `组合 ${index} 现算缓存条目`);

        const all = featuresFor(target);
        const enhancedSharpness = new Float32Array(all.sharpness.length);
        for (let i = 0; i < enhancedSharpness.length; i += 1) {
            enhancedSharpness[i] = Math.min(1, all.sharpness[i] * 1.22 + 0.02);
        }
        const diagnostics = presenter.diagnostics();
        // 启用侧取增强结果，禁用侧保留只读库原值。
        assert.equal(diagnostics.sharpness[0], entry.cv ? enhancedSharpness[0] : all.sharpness[0],
            `组合 ${index} CV 只读/增强结果`);
        assert.equal(diagnostics.pca[0], all.pca[0], `组合 ${index} DINO 结果应保持只读基线`);
    }
});

test("EDITION-03/05：真实 store 按 scope 读取与现算，CV-only 不含 DINO 且缓存分 scope", async () => {
    const clock = manualClock();
    const store = createStore({ clock, readLatency: 0, computeLatency: 0 });
    const target = photo("scope-real", { scene: { base: 1234, variant: 1 } });

    const cvReadPromise = store.read(target, { scope: "cv" });
    clock.advance(1);
    const cvRead = await cvReadPromise;
    assert.equal(cvRead.cls, undefined);
    assert.equal(cvRead.patches, undefined);
    assert.equal(cvRead.pca, undefined);
    assert.ok(cvRead.sharpness instanceof Float32Array);
    assert.ok(cvRead.shake);

    const dinoReadPromise = store.read(target, { scope: "dino" });
    clock.advance(1);
    const dinoRead = await dinoReadPromise;
    assert.equal(dinoRead.sharpness, undefined);
    assert.equal(dinoRead.shake, undefined);
    assert.ok(dinoRead.cls instanceof Float32Array);
    assert.ok(dinoRead.patches instanceof Float32Array);
    assert.ok(dinoRead.pca instanceof Float32Array);

    const allReadPromise = store.read(target, {});
    clock.advance(1);
    const allRead = await allReadPromise;
    assert.ok(allRead.cls && allRead.sharpness && allRead.shake);

    const cvPromise = store.compute(target, { scope: "cv" });
    clock.advance(1);
    const cv = await cvPromise;
    assert.equal(cv.cls, undefined);
    assert.equal(cv.patches, undefined);
    assert.equal(cv.pca, undefined);
    assert.equal(store.stats().computed, 1, "CV 现算缓存条目");
    const cvAgain = await store.compute(target, { scope: "cv" });
    assert.equal(cvAgain, cv, "同一 scope 的现算结果应复用");
    assert.equal(store.stats().computed, 1);

    const dinoPromise = store.compute(target, { scope: "dino" });
    clock.advance(1);
    const dino = await dinoPromise;
    assert.equal(dino.sharpness, undefined);
    assert.equal(dino.shake, undefined);
    assert.equal(store.stats().computed, 2, "DINO 与 CV 缓存不得串 scope");

    const allPromise = store.compute(target, {});
    clock.advance(1);
    const all = await allPromise;
    assert.ok(all.cls && all.patches && all.pca && all.sharpness && all.shake);
    assert.equal(store.stats().computed, 3, "all 与分侧缓存应分开");
});

test("EDITION-03：失败与空结果不缓存为成功", async () => {
    const clock = manualClock();
    const target = photo("empty-result");
    const store = createStore({ clock, readLatency: 0, computeLatency: 100 });
    const controller = new AbortController();
    const aborted = store.compute(target, { scope: "dino", signal: controller.signal });
    controller.abort();
    clock.advance(1);
    await assert.rejects(aborted, (error) => error.name === "AbortError");
    assert.equal(store.stats().computed, 0, "取消/失败结果被缓存");

    const retry = store.compute(target, { scope: "dino" });
    clock.advance(100);
    await retry;
    assert.equal(store.stats().computed, 1, "重试成功结果未缓存");

    let reads = 0;
    const readStore = {
        read: async () => {
            reads += 1;
            return reads === 1 ? {} : featuresFor(target);
        },
        compute: async () => featuresFor(target),
        extractGroup: async () => {},
    };
    const presenter = new AnalysisPresenter({ t, clock, store: readStore });
    presenter.setDisplaySurfaceReady(true);
    presenter.setVisible(true);
    presenter.setPhoto(target);
    await flush();
    assert.equal(tile(presenter, "pca").state, "empty");
    assert.equal(presenter.cache.has(presenter.libraryKey(target)), false, "空只读结果被缓存");
    presenter.refresh();
    await flush();
    assert.equal(reads, 2, "空结果后未重新读取");
    assert.equal(tile(presenter, "pca").state, "content");

    let computes = 0;
    const computeStore = {
        read: async () => null,
        compute: async () => {
            computes += 1;
            return computes === 1 ? {} : featuresFor(target);
        },
        extractGroup: async () => {},
    };
    const computePresenter = new AnalysisPresenter({ t, clock, store: computeStore });
    computePresenter.setImmediateDino(true);
    computePresenter.setDisplaySurfaceReady(true);
    computePresenter.setVisible(true);
    computePresenter.setPhoto(target);
    await flush();
    clock.advance(500);
    await flush();
    assert.equal(computes, 1);
    assert.equal(tile(computePresenter, "pca").state, "failed");
    assert.equal(computePresenter.cache.has(computePresenter.computeKey(target, "dino", "original")), false,
        "空现算结果被缓存");
    computePresenter.refresh();
    await flush();
    clock.advance(500);
    await flush();
    assert.equal(computes, 2, "空结果后未重新现算");
    assert.equal(tile(computePresenter, "pca").state, "content");
});
