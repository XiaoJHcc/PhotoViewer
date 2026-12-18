import { test } from "node:test";
import assert from "node:assert/strict";
import { createTokens } from "../src/core/tokens.js";
import { manualClock } from "../src/core/clock.js";
import { createApp, normalizeSettings } from "../src/core/app.js";
import { featuresFor } from "../src/core/features.js";
import { defaultSettings, phoneCommandSelection } from "../src/core/settings.js";
import {
    DESKTOP_RATING_QUICK_FILTERS,
    RATING_FILTERS,
    SORT_KEYS,
    SORT_ORDERS,
} from "../src/core/filter.js";

const t = createTokens();
const flush = () => new Promise((resolve) => setImmediate(resolve));
const measureText = (text, size) => String(text).length * size * 0.5;

function makePhoto(folderId, name, index, overrides = {}) {
    const stem = name.replace(/\.[^.]+$/, "");
    const ext = name.slice(stem.length).toLowerCase();
    return {
        id: `${folderId}/${name}`,
        folderId,
        name,
        stem,
        ext,
        size: 1_000_000 + index * 4096,
        modified: Date.UTC(2026, 9, 12, 0, 0) + index * 60000,
        taken: Date.UTC(2026, 9, 12, 5, 0) + index * 1000,
        tzOffset: 480,
        rating: 0,
        width: 6000,
        height: 4000,
        orientation: 1,
        focus: null,
        exif: {
            aperture: 2.8,
            exposure: 1 / 250,
            iso: 400,
            focal: 50,
            equivFocal: 75,
            camera: "ILCE-7M4",
            lens: "FE 50mm F1.2 GM",
            ev: 0,
            wb: "自动",
            flash: "未闪光",
        },
        shake: false,
        fingerprint: `fp:${folderId}/${stem}`,
        extracted: true,
        fault: {},
        scene: { base: index + 10, variant: 0 },
        ...overrides,
    };
}

function makeLibrary() {
    const photos = [];
    const add = (name, index, overrides = {}) => {
        const entry = makePhoto("f1", name, index, overrides);
        photos.push(entry);
        return entry;
    };
    add("A001.ARW", 0, { rating: 3, fingerprint: "fp:f1/A001", scene: { base: 1, variant: 0 } });
    add("A001.JPG", 0, { rating: 3, fingerprint: "fp:f1/A001", scene: { base: 1, variant: 0 } });
    add("B002.JPG", 1, { rating: 3 });
    add("C003.JPG", 2, { rating: 5 });
    add("D004.JPG", 3, { rating: 4, fault: { write: true } });
    add("E005.JPG", 4, { rating: 1 });
    for (let number = 6; number <= 30; number += 1) {
        add(`P${String(number).padStart(3, "0")}.JPG`, number, { rating: 0 });
    }
    add("S031.JPG", 31, { rating: 2, scene: { base: 700, variant: 0 } });
    add("S032.JPG", 32, { rating: 2, scene: { base: 700, variant: 1 } });
    add("S033.JPG", 33, { rating: 2, scene: { base: 700, variant: 2 } });

    const single = makePhoto("one", "IMG_5000.HEIC", 0, { rating: 3, extracted: false });
    return {
        folders: [
            { id: "f1", name: "测试文件夹", photos, enumerable: true },
            { id: "one", name: "共享的照片", photos: [single], enumerable: false },
            { id: "empty", name: "空文件夹", photos: [], enumerable: true },
        ],
    };
}

function createDecoder() {
    const calls = [];
    return {
        calls,
        decode(photo, tier, options = {}) {
            const longEdge = options.longEdge ?? 1600;
            const width = tier === "full" ? photo.width : Math.min(photo.width, longEdge);
            const height = Math.round(width * (photo.height / photo.width));
            calls.push({ photo, tier, longEdge });
            return Promise.resolve({ tier, width, height, surface: { kind: tier, photoId: photo.id } });
        },
        enhance(surface) {
            return Promise.resolve({ kind: "enhanced", source: surface });
        },
    };
}

function createStore() {
    return {
        read: async (photo) => (photo.extracted ? featuresFor(photo) : null),
        compute: async (photo) => featuresFor(photo),
        extractGroup: async (photos) => {
            for (const photo of photos) photo.extracted = true;
        },
    };
}

function createStorage(map = new Map()) {
    return {
        map,
        get: (key) => (map.has(key) ? map.get(key) : null),
        set: (key, value) => {
            map.set(key, String(value));
        },
    };
}

function createFilmHost({ offset = 0, viewportLength = 600 } = {}) {
    const state = { offset, viewportLength, writes: [] };
    return {
        state,
        getOffset: () => state.offset,
        setOffset: (value) => {
            state.offset = value;
            state.writes.push(value);
        },
        viewportLength: () => state.viewportLength,
    };
}

function filmViewport(app) {
    const film = app.state.layout.film;
    if (!film) return 0;
    return film.axis === "y" ? film.scroll.h : film.scroll.w;
}

function expectedFilmOffset(app, index) {
    const film = app.state.layout.film;
    const frame = film.items[index];
    const start = film.axis === "y" ? frame.y : frame.x;
    const max = Math.max(0, film.contentLength - filmViewport(app));
    return Math.min(max, Math.max(0, start + (film.cardMain - filmViewport(app)) / 2));
}

function harness({ storage = createStorage(), settings = null, edition = "ai", width = 1200, height = 850, library = makeLibrary() } = {}) {
    const clock = manualClock();
    const film = createFilmHost();
    const decoder = createDecoder();
    const app = createApp({
        t,
        clock,
        edition,
        library,
        decoder,
        store: createStore(),
        storage,
        settings: { appleKeyboard: false, ...(settings ?? {}) },
        dpr: 1,
        reducedMotion: () => true,
        measureText,
    });
    app.setWindowSize(width, height);
    // 假滚动宿主的视口长取布局给出的胶片栏主轴长度，与真实壳层一致。
    film.state.viewportLength = filmViewport(app);
    app.bindFilmScroller(film);
    return { app, clock, library, film, storage, decoder };
}

async function settle(clock, rounds = 6) {
    for (let index = 0; index < rounds; index += 1) {
        clock.advance(200);
        await flush();
    }
}

async function settleThen(clock, promise, rounds = 6) {
    await settle(clock, rounds);
    return promise;
}

const cardIndexOf = (app, id) => app.state.cards.findIndex((card) => card.key === id);

test("FILM-01/OPEN-05：打开文件夹把目标项定位到列表中心", () => {
    const { app, film } = harness();
    assert.equal(app.openFolder("f1", { target: "f1/P025.JPG" }), true);
    assert.equal(app.state.displayedId, "f1/P025.JPG");
    assert.equal(app.state.anchorId, "f1/P025.JPG");
    assert.equal(app.state.count, 33);
    // 列布局纵向列表：筛选带下首卡起排，卡片起点 + (卡片长 − 视口长) / 2。
    const expected = expectedFilmOffset(app, 24);
    assert.equal(film.state.offset, expected);
    assert.equal(film.state.writes.at(-1), expected);
});

test("FILM-01：点选不定位、上一张/下一张定位、Exchange 不定位", () => {
    const { app, film } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    const baseline = film.state.writes.length;

    assert.equal(app.selectCard("f1/P010.JPG"), true);
    assert.equal(app.state.displayedId, "f1/P010.JPG");
    assert.equal(film.state.writes.length, baseline);

    app.navigate(1);
    assert.equal(app.state.displayedId, "f1/P011.JPG");
    const nextIndex = cardIndexOf(app, "f1/P011.JPG");
    assert.equal(film.state.writes.length, baseline + 1);
    assert.equal(film.state.writes.at(-1), expectedFilmOffset(app, nextIndex));

    const located = film.state.writes.length;
    assert.equal(app.exchange(), true);
    assert.equal(app.state.displayedId, "f1/P010.JPG");
    assert.equal(film.state.writes.length, located);
    assert.equal(app.state.anchorId, "f1/P010.JPG");
});

test("FILM-01：排序、筛选与文件投影设置定位一次，评分刷新和后台重算不定位", async () => {
    const { app, clock, film } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    const baseline = film.state.writes.length;
    const assertLocated = (count) => {
        assert.equal(film.state.writes.length, count);
        const index = cardIndexOf(app, app.state.anchorId);
        assert.ok(index >= 0, "当前项应在筛选结果中");
        assert.equal(film.state.writes.at(-1), expectedFilmOffset(app, index));
    };

    app.setSort("taken", "desc");
    assertLocated(baseline + 1);
    app.setSort("taken", "desc");
    assert.equal(film.state.writes.length, baseline + 1);

    app.setRatingFilter("3");
    assertLocated(baseline + 2);
    app.setRatingFilter("3");
    assert.equal(film.state.writes.length, baseline + 2);

    const writing = app.rate("f1/A001.JPG", 2);
    await settle(clock);
    assert.equal(await writing, true);
    assert.equal(film.state.writes.length, baseline + 2);

    app.updateSettings({ sameNameAsOne: false });
    assertLocated(baseline + 3);
    app.updateSettings({ sameNameAsOne: false });
    assert.equal(film.state.writes.length, baseline + 3);

    // 关闭一种格式才真正改变文件投影；格式数组顺序会按产品表归一，倒序不构成投影变化。
    app.updateSettings({
        formats: app.settings.formats.map((format) => (format.id === "PNG" ? { ...format, enabled: false } : format)),
        sameNameAsOne: true,
    });
    assert.equal(app.settings.sameNameAsOne, true);
    assert.equal(app.settings.formats.find((format) => format.id === "PNG").enabled, false);
    assertLocated(baseline + 4);

    app.setRatingFilter("all");
    assertLocated(baseline + 5);

    film.state.offset = 9999;
    app.filmResized();
    assert.equal(film.state.writes.length, baseline + 6);
    assert.equal(film.state.offset, Math.max(0, app.state.layout.film.contentLength - filmViewport(app)));

    const clamped = film.state.writes.length;
    app.setWindowSize(1100, 850);
    assert.equal(film.state.writes.length, clamped);
});

test("FILM-04：隐藏后重新显示定位当前项，换向按新方向重算", () => {
    const { app, film } = harness();
    app.openFolder("f1", { target: "f1/P020.JPG" });
    const baseline = film.state.writes.length;

    app.toggleFilmbar();
    assert.equal(app.state.panes.film, false);
    assert.equal(film.state.writes.length, baseline);
    app.toggleFilmbar();
    assert.equal(app.state.panes.film, true);
    // FILM-04：显隐请求按布局就绪后的新几何定位（壳层在落位后调用 layoutReady）。
    app.layoutReady();
    const expectedY = expectedFilmOffset(app, 19);
    assert.equal(film.state.writes.at(-1), expectedY);

    app.setWindowSize(700, 850);
    assert.equal(app.state.layout.layoutMode, "row");
    app.layoutReady();
    // 换向按新方向与新视口（行布局胶片带宽）重算，不沿用旧视口长度。
    const expectedX = expectedFilmOffset(app, 19);
    assert.equal(film.state.writes.at(-1), expectedX);
});

test("FILM-06 / FILTER-04：三星筛选下当前照片改为两星暂留，切走后移除", async () => {
    const { app, clock } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    app.setRatingFilter("3");
    assert.equal(app.state.count, 2);
    assert.equal(app.state.displayedId, "f1/A001.JPG");

    const writing = app.rate("f1/A001.JPG", 2);
    assert.equal(await settleThen(clock, writing), true);
    assert.equal(app.state.displayedId, "f1/A001.JPG");
    assert.equal(app.state.count, 2);
    const retained = app.state.cards.find((card) => card.key === "f1/A001.JPG");
    assert.ok(retained, "当前照片应暂留在列表中");
    assert.equal(retained.photo.rating, 2);
    assert.equal(retained.companions[0].rating, 2);

    app.navigate(1);
    assert.equal(app.state.displayedId, "f1/B002.JPG");
    assert.equal(app.state.count, 1);
    assert.equal(cardIndexOf(app, "f1/A001.JPG"), -1);
});

test("FILTER-04：快照暴露条件张数与星级就绪态，切换就绪态刷新列表", async () => {
    const { app } = harness();
    app.openFolder("f1");
    await flush();
    assert.equal(app.state.ratingsReady, true);
    assert.deepEqual(app.state.ratingCounts, {
        all: 33,
        none: 25,
        "1": 1,
        "2": 3,
        "3": 2,
        "4": 1,
        "5": 1,
        rejected: 0,
        conflict: 0,
    });

    const regions = [];
    const off = app.on("change", (set) => regions.push([...set]));
    assert.equal(app.setRatingsReady(false), true);
    await flush();
    assert.equal(app.state.ratingsReady, false);
    assert.equal(app.state.ratingCounts.all, 33);
    assert.ok(regions.some((set) => set.includes("list")), "未就绪切换未刷新列表区域");
    assert.ok(!regions.some((set) => set.includes("toolbar") || set.includes("settings")), "未就绪切换刷新了无关区域");

    regions.length = 0;
    assert.equal(app.setRatingsReady(false), false);
    assert.equal(app.setRatingsReady(true), true);
    await flush();
    assert.equal(app.state.ratingsReady, true);
    assert.deepEqual(regions.flat().sort(), ["layout", "list"]);
    off();
});

test("FILTER-03/04：桌面快捷筛选覆盖多选区，快照标签与卡片数同步", () => {
    const { app } = harness();
    app.openFolder("f1");
    assert.equal(app.state.count, 33);
    assert.equal(app.state.ratingFilterLabel, "全部");

    assert.equal(app.applyRatingQuickFilter("gte3"), true);
    assert.deepEqual(app.state.ratingFilters, ["3", "4", "5"]);
    assert.equal(app.state.ratingFilterLabel, "三星以上");
    assert.equal(app.state.count, 4);

    app.toggleRatingFilter("3");
    assert.deepEqual(app.state.ratingFilters, ["4", "5"]);
    assert.equal(app.state.ratingFilterLabel, "四星以上");

    app.toggleRatingFilter("5");
    assert.deepEqual(app.state.ratingFilters, ["4"]);
    assert.equal(app.state.ratingFilterLabel, "四星");

    // 快捷 id 经 toggleRatingFilter 也按集合覆盖，不当作独立多选条件翻转。
    assert.equal(app.toggleRatingFilter("gte2"), true);
    assert.deepEqual(app.state.ratingFilters, ["2", "3", "4", "5"]);
    assert.equal(app.state.ratingFilterLabel, "二星以上");
    assert.equal(app.state.count, 7);

    app.applyRatingQuickFilter("all");
    assert.deepEqual(app.state.ratingFilters, ["all"]);
    assert.equal(app.state.ratingFilterLabel, "全部");
    assert.equal(app.state.count, 33);
});

test("FILTER-04：列表未变时评分写回仍更新条件张数", async () => {
    const { app, clock } = harness();
    app.openFolder("f1");
    app.setRatingFilter("3");
    assert.equal(app.state.count, 2);
    assert.equal(app.state.ratingCounts["5"], 1);

    const writing = app.rate("f1/C003.JPG", 1);
    assert.equal(await settleThen(clock, writing), true);
    assert.equal(app.state.count, 2, "筛选外的五星卡改星不应改变列表");
    assert.equal(app.state.ratingCounts["5"], 0);
    assert.equal(app.state.ratingCounts["1"], 2);
});

test("FILTER-05：筛选排除当前照片后主图不变、无高亮，下一张落到最近邻", () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/C003.JPG" });
    app.setRatingFilter("4");

    assert.equal(app.state.displayedId, "f1/C003.JPG");
    assert.equal(app.state.photo.name, "C003.JPG");
    assert.deepEqual(app.state.cards.map((card) => card.key), ["f1/D004.JPG"]);
    assert.equal(cardIndexOf(app, app.state.anchorId), -1);

    app.navigate(1);
    assert.equal(app.state.displayedId, "f1/D004.JPG");

    app.openFolder("f1", { target: "f1/C003.JPG" });
    app.setRatingFilter("3");
    app.navigate(-1);
    assert.equal(app.state.displayedId, "f1/B002.JPG");
});

test("OPEN-03/OPEN-04：单图模式、目标不在筛选结果中仍为当前照片", () => {
    const { app } = harness();
    app.openFolder("one");
    assert.equal(app.state.singleMode, true);
    assert.equal(app.state.count, 1);
    assert.equal(app.state.folder.name, "IMG_5000.HEIC");
    assert.equal(app.state.toolbar.rating.value, 3);

    app.openFolder("f1", { target: "f1/A001.JPG" });
    app.setRatingFilter("5");
    assert.equal(app.state.count, 1);
    app.openFolder("f1", { target: "f1/B002.JPG" });
    assert.equal(app.state.displayedId, "f1/B002.JPG");
    assert.deepEqual(app.state.cards.map((card) => card.key), ["f1/C003.JPG"]);
    assert.equal(cardIndexOf(app, "f1/B002.JPG"), -1);
});

test("OPEN-05/IMAGE-06：打开回到适应态，导航图只在放大态显示", () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/P010.JPG" });
    assert.equal(app.state.viewport.isFit, true);
    assert.equal(app.state.viewport.navigator.visible, false);

    assert.equal(app.fit(), true);
    assert.equal(app.state.viewport.isFit, false);
    assert.equal(app.state.viewport.navigator.visible, true);
    assert.equal(app.state.viewport.percentText, "100%");

    app.updateSettings({ showZoomIndicator: false });
    assert.equal(app.state.viewport.navigator.visible, false);

    app.openFolder("f1", { target: "f1/P010.JPG" });
    assert.equal(app.state.viewport.isFit, true);
});

test("IMAGE-06：导航图拖动只改视口中心、保持倍率", () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/P010.JPG" });
    assert.equal(app.fit(), true);
    const percent = app.state.viewport.percentText;
    const scale = app.state.viewport.scale;
    const before = app.state.viewport.navigator.frame;

    assert.equal(app.navigateTo(0.8, 0.7), true);
    const after = app.state.viewport.navigator.frame;
    assert.ok(after.x > before.x && after.y > before.y, "框心没有跟随归一化点");
    assert.equal(app.state.viewport.percentText, percent);
    assert.equal(app.state.viewport.scale, scale);

    const fit = app.state.viewport.fitRect;
    const rect = app.state.viewport.rect;
    assert.ok(Math.abs((fit.x + fit.w / 2 - rect.x) / rect.w - 0.8) < 1e-6);
    assert.ok(Math.abs((fit.y + fit.h / 2 - rect.y) / rect.h - 0.7) < 1e-6);
});

test("SIM-05：相似项点选只改显示身份，锚点与胶片栏位置不动", async () => {
    const { app, clock, film } = harness();
    app.openFolder("f1", { target: "f1/S031.JPG" });
    app.setSimilarityExpanded(true);
    await settle(clock, 4);

    const items = app.state.similarity.items;
    assert.ok(items.length >= 2);
    const target = items.find((item) => item.card.key === "f1/S032.JPG");
    assert.ok(target);
    const anchor = app.state.anchorId;
    const writes = film.state.writes.length;

    assert.equal(app.selectSimilar("f1/S032.JPG"), true);
    assert.equal(app.state.displayedId, "f1/S032.JPG");
    assert.equal(app.state.anchorId, anchor);
    assert.equal(film.state.writes.length, writes);
    assert.equal(app.selectSimilar("f1/S032.JPG"), false);

    const current = app.state.similarity.items.filter((item) => item.current);
    assert.deepEqual(current.map((item) => item.card.key), ["f1/S032.JPG"]);
});

test("INPUT-01/02/05/10：快捷键派发、菜单抑制、按住重复与无照片命令", () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });

    assert.deepEqual(app.keyDown({ code: "ArrowRight" }), { command: "Next", handled: true });
    assert.equal(app.state.displayedId, "f1/B002.JPG");
    assert.deepEqual(app.keyDown({ code: "ArrowRight", repeat: true }), { command: "Next", handled: true });
    assert.equal(app.state.displayedId, "f1/C003.JPG");
    assert.deepEqual(app.keyDown({ code: "ArrowLeft", repeat: true }), { command: null, handled: true });
    assert.equal(app.state.displayedId, "f1/C003.JPG");

    app.setMenuOpen(true);
    assert.deepEqual(app.keyDown({ code: "ArrowRight" }), { command: null, handled: false });
    assert.equal(app.state.displayedId, "f1/C003.JPG");
    app.setMenuOpen(false);
    assert.deepEqual(app.keyDown({ code: "ArrowRight" }), { command: "Next", handled: true });

    const opened = [];
    app.on("request-open", (payload) => opened.push(payload));
    assert.deepEqual(app.keyDown({ code: "KeyN", ctrlKey: true }), { command: "Open", handled: true });
    assert.deepEqual(opened, [{ kind: "file" }]);

    const empty = harness().app;
    const emptyOpened = [];
    empty.on("request-open", (payload) => emptyOpened.push(payload));
    const result = empty.keyDown({ code: "Digit3" });
    assert.equal(result.command, "SetRating3");
    assert.equal(empty.state.displayedId, null);
    assert.deepEqual(empty.keyDown({ code: "KeyZ", repeat: true }), { command: null, handled: true });
    empty.keyDown({ code: "KeyN", ctrlKey: true });
    assert.deepEqual(emptyOpened, [{ kind: "file" }]);
    assert.equal(empty.state.toolbar.rating.enabled, false);
});

test("IMAGE-03/FILM-05：分析栏可见触发 Full 升级", async () => {
    const { app, clock } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    await settle(clock, 3);
    assert.equal(app.state.session.tier, "proxy");

    app.toggleAnalysis();
    await settle(clock, 3);
    assert.equal(app.state.session.tier, "full");
    assert.ok(app.state.analysis.tiles.length >= 6);
});

test("STATE-01：切回已上屏的照片同步换图，几何与新图同一次调用生效", async () => {
    const left = makePhoto("pair", "LEFT.JPG", 0, { width: 3000, height: 2000 });
    const right = makePhoto("pair", "RIGHT.JPG", 1, { width: 6000, height: 4000 });
    const library = { folders: [{ id: "pair", name: "两张", photos: [left, right], enumerable: true }] };
    const { app, clock } = harness({ library });

    app.openFolder("pair", { target: left.id });
    await settle(clock, 3);
    const surfaceLeft = app.state.session.surface;
    assert.ok(surfaceLeft, "首张未上屏");
    app.selectCard(right.id);
    await settle(clock, 3);
    assert.equal(app.state.viewport.image.width, 6000);

    app.selectCard(left.id);
    assert.equal(app.state.session.surface, surfaceLeft, "命中缓存没有同步换回已有展示产物");
    assert.equal(app.state.session.loadingHint, false, "命中缓存显示了加载提示");
    assert.equal(app.state.session.tier, "proxy");
    assert.equal(app.state.viewport.image.width, 3000, "几何没有与新图在同一次调用里生效");
    assert.equal(app.state.viewport.isFit, true);

    await settle(clock, 2);
    assert.equal(app.state.session.surface, surfaceLeft, "命中缓存后又发生了解码替换");
    assert.equal(app.state.session.loadingHint, false, "命中缓存 300 ms 后出现加载提示");
});

test("IMAGE-03：小图适应倍率高于 100% 不升 Full，分析栏可见仍升级", async () => {
    const small = makePhoto("small", "SMALL.JPG", 0, { width: 600, height: 400 });
    const library = { folders: [{ id: "small", name: "小图", photos: [small], enumerable: true }] };
    const { app, clock } = harness({ library });
    app.openFolder("small", { target: "small/SMALL.JPG" });
    await settle(clock, 2);
    assert.equal(app.state.viewport.isFit, true);
    assert.ok(app.state.viewport.physicalScale > 1, "小图适应倍率应高于物理 100%");
    assert.equal(app.state.session.tier, "proxy", "适应态不应因倍率升 Full");

    app.toggleAnalysis();
    await settle(clock, 3);
    assert.equal(app.state.session.tier, "full", "分析栏可见时应升 Full");
});

test("INPUT-04：物理 Ctrl 的精确滚动按绑定连续缩放，120 px 累积触发其他命令", () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/P010.JPG" });
    app.setModifierState({ ctrl: true });
    const before = app.state.viewport.physicalScale;
    assert.deepEqual(app.wheelOnPhoto({ deltaMode: 0, deltaY: -10, ctrlKey: true }), { handled: true });
    const after = app.state.viewport.physicalScale;
    assert.ok(Math.abs(after / before - Math.exp(10 * 0.01)) < 1e-6, `连续缩放倍率 ${after / before}`);

    const mapped = harness({
        settings: { hotkeys: [{ command: "Next", primary: "Ctrl+WheelUp", secondary: null }] },
    });
    mapped.app.openFolder("f1", { target: "f1/P010.JPG" });
    mapped.app.setModifierState({ ctrl: true });
    const start = mapped.app.state.displayedId;
    mapped.app.wheelOnPhoto({ deltaMode: 0, deltaY: -50, ctrlKey: true });
    assert.equal(mapped.app.state.displayedId, start, "未满 120 px 不应触发命令");
    mapped.app.wheelOnPhoto({ deltaMode: 0, deltaY: -70, ctrlKey: true });
    assert.notEqual(mapped.app.state.displayedId, start, "累积 120 px 应触发一次命令");
});

test("TOOLBAR-04/05/07：命令列表随设置即时变化，tooltip 含当前绑定，EXIF 取自当前照片", () => {
    const { app } = harness();
    const defaults = defaultSettings();
    app.updateSettings({
        hotkeys: [
            { command: "Open", display: true, primary: "Ctrl+KeyN", secondary: null },
            { command: "Next", display: true, primary: "KeyN", secondary: null },
        ],
        exifItems: defaults.exifItems,
    });
    assert.deepEqual(
        app.state.toolbar.commands.slice(0, 2).map((item) => item.command),
        ["Open", "Next"],
    );
    assert.equal(app.state.toolbar.commands[1].tooltip, "下一张（N）");
    assert.equal(app.state.toolbar.commands[0].enabled, true);
    assert.equal(app.state.toolbar.commands[1].enabled, false);

    app.openFolder("f1", { target: "f1/A001.JPG" });
    assert.deepEqual(
        app.state.toolbar.exif.map((item) => item.id),
        ["aperture", "exposure", "iso", "equivFocal"],
    );
    assert.deepEqual(
        app.state.toolbar.exif.map((item) => item.value),
        ["f/2.8", "1/250", "400", "75mm"],
    );
    assert.equal(app.state.toolbar.exif[0].tooltip, "光圈 · f/2.8");
    assert.equal(app.state.toolbar.rating.value, 3);

    app.updateSettings({ hotkeys: [
        { command: "Next", display: true, primary: "KeyN", secondary: "WheelDown" },
        { command: "Open", display: true, primary: "Ctrl+KeyN", secondary: null },
    ] });
    assert.deepEqual(
        app.state.toolbar.commands.slice(0, 2).map((item) => item.command),
        ["Next", "Open"],
    );
    assert.equal(app.state.toolbar.commands[0].tooltip, "下一张（N / 滚轮下）");
});

test("MENU-01/02/06/07：固定项与实时勾选，无照片雾天增强置灰，Web 不显示工具与设置", () => {
    const { app } = harness();
    const model = app.menuModel();
    assert.deepEqual(model.map((item) => item.id), ["open-file", "open-folder", "film", "analysis", "control", "enhance"]);
    assert.deepEqual(model.map((item) => item.label), ["打开文件…", "打开文件夹…", "胶片栏", "分析栏", "控制栏", "雾天增强"]);
    // MENU-06：每项都带图标角色，增强复用命令图标，同一项语义在四端不得变化。
    assert.deepEqual(model.map((item) => item.icon), [
        "menu.openFile",
        "command.open",
        "menu.filmstrip",
        "command.analysis",
        "menu.control",
        "command.enhance",
    ]);
    assert.equal(model.find((item) => item.id === "enhance").enabled, false);
    assert.equal(model.find((item) => item.id === "enhance").checked, false);
    // MENU-06：主图菜单不显示快捷键列，菜单项不带 shortcut 字段。
    assert.ok(model.every((item) => !("shortcut" in item)), "主图菜单项仍带 shortcut 字段");

    app.toggleFilmbar();
    assert.equal(app.menuModel().find((item) => item.id === "film").checked, false);
    app.toggleControlbar();
    assert.equal(app.menuModel().find((item) => item.id === "control").checked, false);

    app.openFolder("f1");
    assert.equal(app.menuModel().find((item) => item.id === "enhance").enabled, true);
    assert.equal(app.runMenu("enhance"), true);
    assert.equal(app.state.session.enhance, true);
    assert.equal(app.menuModel().find((item) => item.id === "enhance").checked, true);
});

test("SHELL-04/FILTER-09：显隐与相似开关持久化，排序与星级筛选不持久化", () => {
    const storage = createStorage();
    const first = harness({ storage });
    first.app.openFolder("f1", { target: "f1/A001.JPG" });
    first.app.toggleFilmbar();
    first.app.toggleControlbar();
    first.app.setSimilarityExpanded(true);
    first.app.setSort("taken", "desc");
    first.app.setRatingFilter("3");
    assert.equal(storage.get("PhotoViewer.Native.ShowFilm"), "false");
    assert.equal(storage.get("PhotoViewer.Native.ShowControls"), "false");
    assert.equal(storage.get("PhotoViewer.Native.SimilarityPanelExpanded"), "true");
    assert.equal(storage.get("PhotoViewer.Settings"), null);

    const second = harness({ storage });
    assert.equal(second.app.state.panes.film, false);
    assert.equal(second.app.state.panes.control, false);
    assert.equal(second.app.settings.similarityPanelExpanded, true);
    assert.equal(second.app.state.sortKey, "taken");
    assert.equal(second.app.state.sortOrder, "asc");
    assert.deepEqual(second.app.state.ratingFilters, ["all"]);
    assert.equal(second.app.state.displayedId, null);
    assert.equal(second.app.state.similarity.visible, false);

    second.app.toggleFilmbar();
    assert.equal(second.app.state.panes.film, true);
    assert.equal(second.app.state.similarity.visible, true);
});

test("SETTINGS-14：快捷键只持久化用户字段，展示元数据按 Command 恢复", () => {
    const storage = createStorage();
    storage.set("PhotoViewer.Settings", JSON.stringify({
        hotkeys: [{ command: "ToggleEnhance", name: "增强预览", display: false, primary: "KeyE", secondary: null }],
    }));
    const first = harness({ storage });
    const row = first.app.settings.hotkeys.find((entry) => entry.command === "ToggleEnhance");
    assert.equal(row.name, "雾天增强");
    assert.equal(row.display, false);
    first.app.updateSettings({ hotkeys: first.app.settings.hotkeys });
    const saved = JSON.parse(storage.get("PhotoViewer.Settings"));
    const savedRow = saved.hotkeys.find((entry) => entry.command === "ToggleEnhance");
    assert.deepEqual(Object.keys(savedRow).sort(), ["command", "display", "primary", "secondary"]);
    const second = harness({ storage });
    assert.equal(second.app.settings.hotkeys.find((entry) => entry.command === "ToggleEnhance").name, "雾天增强");
});

test("STATE-03/FILM-06：星级写回失败保持原值并给出提示条", async () => {
    const { app, clock } = harness();
    app.openFolder("f1", { target: "f1/D004.JPG" });
    assert.equal(app.state.toolbar.rating.value, 4);

    const writing = app.rate("f1/D004.JPG", 1);
    await settle(clock, 3);
    assert.equal(await writing, false);
    assert.equal(app.state.photo.rating, 4);
    assert.equal(app.state.toolbar.rating.value, 4);
    assert.equal(app.state.session.toast.text, "无法写入星级：D004.JPG（文件为只读，无法写入）");
});

test("STATE-05：不可用保留主图/列表/评分，只允许缓存浏览并暂停写入与提取", async () => {
    const { app, clock, decoder } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    await settle(clock, 3);
    app.selectCard("f1/B002.JPG");
    await settle(clock, 3);

    const surface = app.state.session.surface;
    const count = app.state.count;
    const keys = app.state.cards.map((card) => card.key);
    const rating = app.state.photo.rating;

    assert.equal(app.simulateFolderLoss("目录已移动"), true);
    assert.deepEqual(app.state.folderAccess, { available: false, reason: "目录已移动" });
    assert.equal(app.state.session.surface, surface);
    assert.equal(app.state.count, count);
    assert.deepEqual(app.state.cards.map((card) => card.key), keys);
    assert.equal(app.state.photo.rating, rating);

    const calls = decoder.calls.length;
    assert.equal(app.selectCard("f1/C003.JPG"), false);
    assert.equal(app.state.displayedId, "f1/B002.JPG");
    assert.equal(app.state.session.surface, surface);
    assert.equal(decoder.calls.length, calls);

    assert.equal(app.selectCard("f1/A001.JPG"), true);
    assert.equal(app.state.displayedId, "f1/A001.JPG");
    const cachedSurface = app.state.session.surface;
    assert.ok(cachedSurface);
    assert.equal(decoder.calls.length, calls);
    const cachedRating = app.state.photo.rating;

    assert.equal(await app.rate("f1/A001.JPG", 5), false);
    assert.equal(app.state.photo.rating, cachedRating);
    assert.equal(await app.extractAll(), false);

    assert.equal(app.openFolder("missing"), false);
    assert.equal(app.state.folderAccess.available, false);
    assert.equal(app.state.displayedId, "f1/A001.JPG");

    assert.equal(app.simulateFolderReopenFailure("权限已撤销"), "权限已撤销");
    assert.equal(app.openFolder("f1"), false);
    assert.equal(app.state.folderAccess.available, false);
    assert.equal(app.state.displayedId, "f1/A001.JPG");
    assert.equal(app.state.session.surface, cachedSurface);
    assert.equal(app.state.session.toast.text, "无法读取文件夹：测试文件夹（权限已撤销）");

    app.simulateFolderReopenFailure(null);
    assert.equal(app.openFolder("f1"), true);
    assert.deepEqual(app.state.folderAccess, { available: true, reason: null });
    const writing = app.rate("f1/A001.JPG", 5);
    await settle(clock, 2);
    assert.equal(await writing, true);
    assert.equal(app.state.photo.rating, 5);

    assert.equal(app.simulateFolderLoss("目录已移动"), true);
    assert.equal(app.openFolder("empty"), true);
    assert.equal(app.state.folderAccess.available, true);
});

test("STATE-05：不可用时上下张跳过未缓存结果，进行中的评分事务安全收尾", async () => {
    const { app, clock, decoder } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    await settle(clock, 3);
    app.selectCard("f1/C003.JPG");
    await settle(clock, 3);
    const writing = app.rate("f1/B002.JPG", 5);

    app.simulateFolderLoss("目录已移动");
    await settle(clock, 2);
    assert.equal(await writing, true);
    assert.equal(app.state.cards.find((card) => card.photo.id === "f1/B002.JPG").photo.rating, 5);

    const calls = decoder.calls.length;
    assert.equal(app.navigate(-1), true);
    assert.equal(app.state.displayedId, "f1/A001.JPG");
    assert.equal(decoder.calls.length, calls);
    assert.equal(app.navigate(1), true);
    assert.equal(app.state.displayedId, "f1/C003.JPG");
    assert.equal(decoder.calls.length, calls);

    assert.equal(await app.rate("f1/B002.JPG", 1), false);
    assert.equal(app.state.cards.find((card) => card.photo.id === "f1/B002.JPG").photo.rating, 5);

    app.simulateFolderReopenFailure(null);
    app.openFolder("f1", { target: "f1/D004.JPG" });
    await settle(clock, 3);
    const failing = app.rate("f1/D004.JPG", 1);
    await settle(clock, 2);
    assert.equal(await failing, false);
    assert.equal(app.state.folderAccess.available, true);
    app.openFolder("empty");
    assert.equal(app.state.folderAccess.available, true);
});

test("change 事件：同一 tick 内多次变化合并为一次派发", async () => {
    const { app } = harness();
    await flush();
    const events = [];
    app.on("change", (regions) => events.push(regions));

    app.toggleFilmbar();
    app.toggleControlbar();
    app.setSort("taken", "asc");
    assert.equal(events.length, 0);
    await flush();
    assert.equal(events.length, 1);
    const regions = events[0];
    assert.ok(regions.has("panes"));
    assert.ok(regions.has("layout"));
    assert.ok(regions.has("list"));
    assert.ok(regions.has("window") === false);
});

test("FILTER-06/SIM-07：相似开关写入设置并扩宽文件栏，关闭后几何还原", () => {
    const { app } = harness();
    const baseWidth = t("shell.filebar.content.width");
    const expandedWidth = baseWidth + t("sim.panel.width") + t("sim.panel.margin");
    app.openFolder("f1", { target: "f1/A001.JPG" });
    assert.equal(app.state.layout.panes.filePane.w, baseWidth);
    app.setSimilarityExpanded(true);
    // SIM-07：文件栏加宽 = 基准宽 + 面板宽 + 外边距。
    assert.equal(app.state.layout.panes.filePane.w, expandedWidth);
    assert.equal(app.settings.similarityPanelExpanded, true);
    app.setSimilarityExpanded(false);
    assert.equal(app.state.layout.panes.filePane.w, baseWidth);
});

test("OPEN-01：只有首屏主图可请求选择器；取消恢复，空文件夹与加载不响应", async () => {
    const { app, clock } = harness();
    const requests = [];
    app.on("request-open", ({ kind }) => {
        requests.push(kind);
        app.setPickerOpen(true);
    });
    assert.equal(app.state.isStartScreen, true);
    assert.equal(app.requestOpenFromStartScreen(), true);
    assert.equal(app.state.isStartScreen, false);
    assert.equal(app.requestOpenFromStartScreen(), false);
    app.setPickerOpen(false);
    assert.equal(app.state.isStartScreen, true);
    app.setLayoutModeOverride("phone");
    assert.equal(app.requestOpenFromStartScreen(), true);
    assert.deepEqual(requests, ["file", "folder"]);
    app.setPickerOpen(false);
    app.openFolder("empty");
    assert.equal(app.state.photo, null);
    assert.equal(app.requestOpenFromStartScreen(), false);
    app.openFolder("f1");
    assert.equal(app.state.session.surface, null);
    assert.equal(app.requestOpenFromStartScreen(), false);
    await settle(clock);
    assert.equal(app.requestOpenFromStartScreen(), false);
    assert.equal(app.requestOpen("file"), true);
});

test("FILTER-10/OPEN-02：空文件夹计数为零、主图空态，不进入单图模式", () => {
    const { app } = harness();
    assert.equal(app.openFolder("empty"), true);
    assert.equal(app.state.count, 0);
    assert.deepEqual(app.state.cards, []);
    assert.equal(app.state.displayedId, null);
    assert.equal(app.state.photo, null);
    assert.equal(app.state.folder.name, "空文件夹");
    assert.equal(app.state.singleMode, false);
});

test("INPUT-03/04：离散滚轮翻页、精确滚动平移、捏合缩放", () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/P010.JPG" });
    assert.equal(app.state.displayedId, "f1/P010.JPG");

    assert.deepEqual(app.wheelOnPhoto({ deltaMode: 0, deltaY: 120, wheelDeltaY: 120 }), { handled: true });
    assert.equal(app.state.displayedId, "f1/P011.JPG");

    assert.equal(app.state.viewport.isFit, true);
    const fitOffset = app.state.viewport.offset;
    assert.deepEqual(app.wheelOnPhoto({ deltaMode: 0, deltaY: 10 }), { handled: true });
    assert.deepEqual(app.state.viewport.offset, fitOffset);

    const before = app.state.viewport.physicalScale;
    assert.deepEqual(app.wheelOnPhoto({ deltaMode: 0, deltaY: -100, ctrlKey: true }), { handled: true });
    assert.equal(app.state.viewport.isFit, false);
    assert.ok(app.state.viewport.physicalScale > before);

    const panBefore = app.state.viewport.offset;
    app.wheelOnPhoto({ deltaMode: 0, deltaY: 40 });
    assert.notDeepEqual(app.state.viewport.offset, panBefore);
});

test("IMAGE-07/MENU-07：雾天增强需照片，内存压力关闭雾天增强并提示", async () => {
    const { app, clock } = harness();
    assert.equal(app.toggleEnhance(), false);

    app.openFolder("f1", { target: "f1/A001.JPG" });
    await settle(clock, 2);
    assert.equal(app.toggleEnhance(), true);
    assert.equal(app.state.session.enhance, true);
    assert.equal(app.menuModel().find((item) => item.id === "enhance").checked, true);

    assert.equal(app.simulateMemoryWarning(), true);
    assert.equal(app.state.session.enhance, false);
    assert.equal(app.state.session.toast.text, "内存不足，已关闭雾天增强");
});

test("ANALYSIS-04/08/09：准星、细节悬停与双击定位转发", async () => {
    const { app, clock } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    app.toggleAnalysis();
    await settle(clock, 2);

    app.clickDiagnostic(0.25, 0.75);
    assert.deepEqual(app.state.analysis.crosshair, { u: 0.25, v: 0.75 });
    assert.equal(app.hoverDetail("center"), "center");
    assert.equal(app.state.analysis.hoverKind, "center");
    assert.equal(app.state.viewport.isFit, true);

    assert.deepEqual(app.locateDetail("center"), { u: 0.5, v: 0.5 });
    assert.equal(app.state.viewport.isFit, false);

    app.clickAnalysisBlank();
    assert.equal(app.state.analysis.crosshair, null);
    assert.equal(app.hoverDetail(null), null);
});

test("OPEN-03：打开文件在不可枚举目录进入单图模式", () => {
    const { app } = harness();
    assert.equal(app.openFile("one/IMG_5000.HEIC"), true);
    assert.equal(app.state.singleMode, true);
    assert.equal(app.state.folder.name, "IMG_5000.HEIC");
    assert.equal(app.state.count, 1);
    assert.equal(app.openFile("one/missing.JPG"), false);
});

test("FILTER-09/OPEN-04：打开不改变排序、星级筛选与相似开关", () => {
    const { app } = harness();
    app.openFolder("f1");
    app.setSort("taken", "desc");
    app.setRatingFilter("3");
    app.setSimilarityExpanded(true);

    app.openFolder("one");
    assert.equal(app.state.sortKey, "taken");
    assert.equal(app.state.sortOrder, "desc");
    assert.deepEqual(app.state.ratingFilters, ["3"]);
    assert.equal(app.settings.similarityPanelExpanded, true);
    assert.equal(app.state.count, 1);

    app.openFolder("empty");
    assert.equal(app.state.sortKey, "taken");
    assert.deepEqual(app.state.ratingFilters, ["3"]);
    assert.equal(app.state.count, 0);
});

test("FILTER-03/09：多选条件跨文件夹保留，新会话回到拍摄时间升序与全部", () => {
    const first = harness();
    first.app.openFolder("f1");
    first.app.setRatingFilters(["3", "5"]);
    first.app.openFolder("one");
    assert.deepEqual(first.app.state.ratingFilters, ["3", "5"]);
    first.app.openFolder("f1");
    assert.deepEqual(first.app.state.ratingFilters, ["3", "5"]);

    const second = harness();
    assert.equal(second.app.state.sortKey, "taken");
    assert.equal(second.app.state.sortOrder, "asc");
    assert.deepEqual(second.app.state.ratingFilters, ["all"]);
});

test("FILTER-03/08：等价或空结果的条件也刷新筛选快照与列表通知", async () => {
    const { app } = harness();
    app.openFolder("f1");
    await flush();
    app.setRatingFilter("all");
    await flush();

    const events = [];
    app.on("change", (regions) => events.push(regions));
    assert.equal(app.setRatingFilter("all"), false);
    await flush();
    assert.equal(events.length, 1);
    assert.ok(events[0].has("list"));

    app.setRatingFilters(["rejected", "conflict"]);
    await flush();
    assert.deepEqual(app.state.ratingFilters, ["rejected", "conflict"]);
    assert.equal(app.state.count, 0);
    assert.ok(events.at(-1).has("list"));
});

test("SIM-03/SIM-10：提取全部转发相似面板并刷新未提取计数", async () => {
    const { app } = harness();
    app.openFile("one/IMG_5000.HEIC");
    assert.equal(app.state.similarity.unextracted, 1);

    const running = app.extractAll();
    await flush();
    await running;
    assert.equal(app.state.photo.extracted, true);
    assert.equal(app.state.similarity.unextracted, 0);
});

test("EDITION-01/02：缺省 AI 版保留相似入口与 6/7 瓦片", async () => {
    const { app } = harness();
    app.openFolder("f1", { target: "f1/A001.JPG" });
    app.toggleAnalysis();
    await flush();
    assert.equal(app.state.edition, "ai");
    assert.deepEqual(app.state.capabilities, { dino: true, similarity: true });
    assert.ok(app.state.layout.filter.toggle, "AI 版筛选条缺少相似聚类开关");
    assert.deepEqual(
        app.state.analysis.tiles.map((entry) => entry.kind),
        ["center", "histogram", "pca", "cosine", "sharpness", "shake"],
    );
    assert.equal(app.state.analysis.dino, true);
});

test("EDITION-02：标准版保留排序、方向与星级三项，无相似入口、分析栏 4/5 瓦片", async () => {
    const { app } = harness({ edition: "standard" });
    app.openFolder("f1", { target: "f1/A001.JPG" });
    app.toggleAnalysis();
    await flush();
    assert.equal(app.state.edition, "standard");
    assert.deepEqual(app.state.capabilities, { dino: false, similarity: false });
    assert.equal(app.state.layout.filter.toggle, null, "标准版仍留相似开关几何");
    assert.equal(app.state.layout.filter.bar.h, t("shell.glass.button.size") + 2 * t("filter.margin"), "标准版筛选带仍留开关高度");
    assert.equal(app.state.similarity.visible, false);
    assert.equal(app.state.similarity.items.length, 0);
    assert.equal(app.state.layout.similarity.occupation, 0);
    assert.deepEqual(
        app.state.analysis.tiles.map((entry) => entry.kind),
        ["center", "histogram", "sharpness", "shake"],
    );
});

test("EDITION-02：标准版行布局筛选控件整组居中", () => {
    const { app } = harness({ edition: "standard" });
    app.updateSettings({ layoutMode: "row" });
    app.setWindowSize(1200, 850);
    const filter = app.state.layout.filter;
    assert.equal(filter.axis, "row");
    assert.equal(filter.toggle, null);
    assert.equal(filter.kind, "segments");
    const widths = [
        filter.controls.sort.w,
        filter.controls.order.w,
        filter.controls.rating.w,
    ];
    assert.ok(new Set(widths).size > 1, "三枚按钮仍被拉伸为等宽");
    assert.equal(filter.control.w, widths[0] + widths[1] + widths[2] + 2 * t("shell.glass.group.gap"));
    assert.equal(filter.control.x, (1200 - filter.control.w) / 2);
    assert.equal(filter.bar.h, t("filter.row.height") + t("filter.margin"));
});

test("FILTER-07：排序/方向按最宽文案冻结（最小 68pt），星级按当前条件与张数自适应，右侧尖角预留 26pt", () => {
    const { app } = harness();
    app.updateSettings({ layoutMode: "row" });
    app.setWindowSize(1200, 850);
    const filter = app.state.layout.filter;
    const minWidth = t("filter.segment.minWidth");
    const rightReserve = t("filter.capsule.chevronGap") + t("dropdown.chevron.size")
        + t("dropdown.chevron.rightInset");
    assert.equal(rightReserve, 26, "右侧尖角预留不是 7 + 9 + 10 = 26pt");
    const widthOf = (text) => Math.ceil(measureText(text, t("dropdown.fontSize"))
        + t("dropdown.paddingLeft") + rightReserve);
    const sortWidth = Math.max(minWidth, ...SORT_KEYS.map((option) => widthOf(option.label)));
    const orderWidth = Math.max(minWidth, ...SORT_ORDERS.map((option) => widthOf(option.label)));
    const ratingWidthOf = (label, count) => Math.ceil(
        Math.ceil(measureText(label, t("dropdown.fontSize")))
        + t("filter.count.spacing")
        + Math.ceil(measureText(`${count}张`, t("filter.count.fontSize")))
        + t("dropdown.paddingLeft") + rightReserve,
    );
    assert.equal(filter.controls.sort.w, sortWidth);
    assert.equal(filter.controls.order.w, orderWidth);
    assert.equal(filter.controls.rating.w, ratingWidthOf("全部", app.state.count));

    app.applyRatingQuickFilter("gte1");
    const after = app.state.layout.filter;
    assert.equal(after.controls.sort.w, sortWidth, "星级变化不得牵动排序按钮宽");
    assert.equal(after.controls.order.w, orderWidth, "星级变化不得牵动方向按钮宽");
    assert.equal(after.controls.rating.w, ratingWidthOf("一星以上", app.state.count));
    assert.ok(after.controls.rating.w > filter.controls.rating.w, "切到更长星级预设后星级按钮应自然增宽");
});

test("EDITION-06：标准版保留已存相似展开态与 DINO 参数，但不恢复入口或任务", async () => {
    const storage = createStorage();
    storage.set("PhotoViewer.Settings", JSON.stringify({
        similarityPanelExpanded: true,
        similarityThreshold: 0.91,
        similarityMaxResults: 5,
        analysisImmediateDinoCompute: true,
        analysisImmediateCvCompute: false,
    }));
    const { app } = harness({ storage, edition: "standard" });
    app.openFolder("f1", { target: "f1/A001.JPG" });
    await flush();
    assert.equal(app.settings.similarityPanelExpanded, true, "启动改写了已存展开态");
    assert.equal(app.settings.similarityThreshold, 0.91);
    assert.equal(app.settings.similarityMaxResults, 5);
    assert.equal(app.state.similarity.visible, false);
    assert.equal(app.state.layout.panes.filePane.w, t("shell.filebar.content.width"));
    assert.equal(app.setSimilarityExpanded(false), false, "标准版响应了相似开关");
    assert.equal(app.settings.similarityPanelExpanded, true, "标准版清除了已存展开态");
    assert.equal(await app.extractAll(), false, "标准版仍可批量提取");
    assert.equal(app.state.similarity.progress, null);
});

test("EDITION-06：标准版保存只提交 CV 开关，隐藏的 DINO/相似值原样保留", () => {
    const storage = createStorage();
    storage.set("PhotoViewer.Native.SimilarityPanelExpanded", "true");
    storage.set("PhotoViewer.Settings", JSON.stringify({
        similarityThreshold: 0.9,
        similarityMaxResults: 4,
        analysisImmediateDinoCompute: true,
        analysisImmediateCvCompute: true,
    }));
    const { app } = harness({ storage, edition: "standard" });
    app.updateSettings({
        analysisImmediateCvCompute: false,
        analysisImmediateDinoCompute: false,
        similarityThreshold: 0.8,
        similarityMaxResults: 32,
        similarityPanelExpanded: false,
    });
    const saved = JSON.parse(storage.get("PhotoViewer.Settings"));
    assert.equal(saved.analysisImmediateCvCompute, false);
    assert.equal(saved.analysisImmediateDinoCompute, true, "标准版改写了不可见 DINO 值");
    assert.equal(saved.similarityThreshold, 0.9);
    assert.equal(saved.similarityMaxResults, 4);
    assert.equal("similarityPanelExpanded" in saved, false, "相似展开态不应写回设置文档");
    assert.equal(storage.get("PhotoViewer.Native.SimilarityPanelExpanded"), "true", "标准版改写了已存相似展开态");
    assert.equal("analysisImmediateCompute" in saved, false, "仍写出旧组合字段");
});

test("EDITION-06：无独立 CV 字段的旧文档继承原组合值", () => {
    const both = normalizeSettings({ analysisImmediateCompute: true });
    assert.equal(both.analysisImmediateDinoCompute, true);
    assert.equal(both.analysisImmediateCvCompute, true, "旧组合值未继承到 CV");
    const off = normalizeSettings({ analysisImmediateCompute: false });
    assert.equal(off.analysisImmediateDinoCompute, false);
    assert.equal(off.analysisImmediateCvCompute, false);

    const split = normalizeSettings({
        analysisImmediateCompute: true,
        analysisImmediateDinoCompute: true,
        analysisImmediateCvCompute: false,
    });
    assert.equal(split.analysisImmediateDinoCompute, true);
    assert.equal(split.analysisImmediateCvCompute, false, "已有独立 CV 字段仍继承旧组合值");

    const dinoOnly = normalizeSettings({ analysisImmediateDinoCompute: false });
    assert.equal(dinoOnly.analysisImmediateCvCompute, false, "缺 CV 字段且无旧组合值时应取默认关闭");
    assert.equal("analysisImmediateCompute" in both, false);
});

test("EDITION-03：两个即时计算开关独立持久化", () => {
    const storage = createStorage();
    const { app } = harness({ storage });
    app.updateSettings({ analysisImmediateDinoCompute: true, analysisImmediateCvCompute: false });
    let saved = JSON.parse(storage.get("PhotoViewer.Settings"));
    assert.equal(saved.analysisImmediateDinoCompute, true);
    assert.equal(saved.analysisImmediateCvCompute, false);
    assert.equal("analysisImmediateCompute" in saved, false);

    app.updateSettings({ analysisImmediateCvCompute: true });
    saved = JSON.parse(storage.get("PhotoViewer.Settings"));
    assert.equal(saved.analysisImmediateDinoCompute, true);
    assert.equal(saved.analysisImmediateCvCompute, true);

    const second = harness({ storage });
    assert.equal(second.app.settings.analysisImmediateDinoCompute, true);
    assert.equal(second.app.settings.analysisImmediateCvCompute, true);
});

test("SETTINGS-08：移动端默认命令表勾选五项，宽形态默认不变", () => {
    const wide = defaultSettings();
    const phone = defaultSettings({ form: "phone" });
    const checked = (settings) => settings.hotkeys.filter((row) => row.display).map((row) => row.command);
    assert.deepEqual(checked(phone), ["Previous", "Next", "Exchange", "Fit", "ToggleEnhance"]);
    assert.ok(checked(wide).includes("ZoomInPreset") && checked(wide).includes("ToggleEnhance"));
    assert.equal(checked(wide).includes("ToggleAnalysisView"), false, "宽形态默认被移动端勾选改写");
});

test("SETTINGS-08：手机命令按设置顺序筛勾选、组合开关跳过独立上下张、最多三项", () => {
    const rows = defaultSettings({ form: "phone" }).hotkeys;
    const ids = (list) => list.map((row) => row.command);
    assert.deepEqual(ids(phoneCommandSelection(rows, true)), ["Exchange", "Fit", "ToggleEnhance"]);
    const all = rows.map((row) => ({ ...row, display: true }));
    assert.deepEqual(ids(phoneCommandSelection(all, true)), ["Open", "Exchange", "Fit"]);
    assert.deepEqual(ids(phoneCommandSelection(all, false)), ["Open", "Previous", "Next"]);
    const reordered = [
        all.find((row) => row.command === "ToggleEnhance"),
        ...all.filter((row) => row.command !== "ToggleEnhance"),
    ];
    assert.deepEqual(ids(phoneCommandSelection(reordered, true)), ["ToggleEnhance", "Open", "Exchange"]);
});

test("SETTINGS-08：手机形态使用移动端默认；显式命令配置在两种形态通用且不被改写", () => {
    const phone = harness({ width: 390, height: 844 });
    const checked = (settings) => settings.hotkeys.filter((row) => row.display).map((row) => row.command);
    assert.equal(phone.app.state.layout.form, "phone");
    assert.deepEqual(checked(phone.app.settings), ["Previous", "Next", "Exchange", "Fit", "ToggleEnhance"]);
    assert.deepEqual(
        phone.app.state.toolbar.phoneCommands.map((item) => item.command),
        ["Exchange", "Fit", "ToggleEnhance"],
    );
    assert.deepEqual(
        phone.app.state.layout.control.slots.commandSegments.map((segment) => segment.w),
        [44, 44, 44],
    );

    phone.app.toggleNavigation();
    assert.deepEqual(
        phone.app.state.toolbar.phoneCommands.map((item) => item.command),
        ["Previous", "Next", "Exchange"],
        "关闭组合式上下张后独立上一张/下一张未进入命令组",
    );
    assert.equal(phone.app.state.layout.control.slots.previous, undefined);

    const storage = createStorage();
    storage.set("PhotoViewer.Settings", JSON.stringify({
        hotkeys: [
            { command: "Next", display: true, primary: "ArrowRight", secondary: null },
            { command: "Open", display: true, primary: "Ctrl+KeyN", secondary: null },
        ],
    }));
    const explicitPhone = harness({ storage, width: 390, height: 844 });
    const display = (app, command) => app.settings.hotkeys.find((row) => row.command === command).display;
    assert.equal(display(explicitPhone.app, "Next"), true);
    assert.equal(display(explicitPhone.app, "Open"), true);
    assert.equal(display(explicitPhone.app, "ToggleAnalysisView"), false,
        "已保存的命令配置被移动端默认覆盖");
    assert.deepEqual(explicitPhone.app.state.toolbar.phoneCommands.map((item) => item.command),
        ["Open", "Exchange", "Fit"], "组合开关开启时手机命令组未跳过独立的下一张");
    const explicitWide = harness({ storage });
    assert.deepEqual(explicitWide.app.state.toolbar.commands.slice(0, 2).map((item) => item.command),
        ["Next", "Open"], "显式命令配置未在宽形态生效");

    const switched = harness();
    const wideChecked = checked(switched.app.settings);
    switched.app.setWindowSize(390, 844);
    assert.deepEqual(checked(switched.app.settings),
        ["Previous", "Next", "Exchange", "Fit", "ToggleEnhance"],
        "切到手机形态后未采用移动端默认勾选");
    assert.deepEqual(
        switched.app.state.toolbar.phoneCommands.map((item) => item.command),
        ["Exchange", "Fit", "ToggleEnhance"],
    );
    switched.app.setWindowSize(1200, 850);
    assert.deepEqual(checked(switched.app.settings), wideChecked, "回到宽形态后未恢复宽形态默认");

    switched.app.setWindowSize(390, 844);
    switched.app.updateSettings({ hotkeys: switched.app.settings.hotkeys.map((row) => (
        row.command === "ToggleEnhance" ? { ...row, display: false } : { ...row }
    )) });
    switched.app.setWindowSize(1200, 850);
    switched.app.setWindowSize(390, 844);
    assert.equal(switched.app.settings.hotkeys.find((row) => row.command === "ToggleEnhance").display, false,
        "显式命令配置被形态默认覆盖");
});

test("SETTINGS-08：未改动命令表时不持久化默认勾选，重开按实际形态重取", () => {
    const storage = createStorage();
    const first = harness({ storage });
    first.app.updateSettings({ showRating: false });
    const saved = JSON.parse(storage.get("PhotoViewer.Settings"));
    assert.equal("hotkeys" in saved, false, "未改动的默认命令表被写入设置文档");

    const phone = harness({ storage, width: 390, height: 844 });
    const checked = phone.app.settings.hotkeys.filter((row) => row.display).map((row) => row.command);
    assert.deepEqual(checked,
        ["Previous", "Next", "Exchange", "Fit", "ToggleEnhance"],
        "重开为手机形态后未重新采用移动端默认");
    assert.deepEqual(
        phone.app.state.toolbar.phoneCommands.map((item) => item.command),
        ["Exchange", "Fit", "ToggleEnhance"],
    );
});
