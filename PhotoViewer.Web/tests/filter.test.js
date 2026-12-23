import { test } from "node:test";
import assert from "node:assert/strict";
import {
    FileList,
    RATING_FILTERS,
    SORT_KEYS,
    SORT_ORDERS,
    DESKTOP_RATING_QUICK_FILTERS,
    DESKTOP_RATING_MULTI_FILTERS,
    activeQuickRatingFilter,
    findQuickRatingFilter,
    ratingFilterCount,
    ratingFilterLabel,
} from "../src/core/filter.js";
import { FORMATS } from "../src/core/settings.js";
import { createLibrary } from "../src/core/library.js";

function photo(name, options = {}) {
    const dot = name.lastIndexOf(".");
    return {
        id: options.id ?? `f/${name}`,
        folderId: "f",
        name,
        stem: options.stem ?? name.slice(0, dot),
        ext: options.ext ?? name.slice(dot).toLowerCase(),
        size: options.size ?? 1000,
        modified: "modified" in options ? options.modified : 0,
        taken: "taken" in options ? options.taken : null,
        tzOffset: 480,
        rating: "rating" in options ? options.rating : 0,
        ratingState: options.ratingState,
        sidecar: options.sidecar,
        width: 6000,
        height: 4000,
        orientation: 1,
        focus: null,
        exif: {
            aperture: 2.8,
            exposure: 1 / 250,
            iso: 400,
            focal: 35,
            equivFocal: 52,
            camera: "ILCE-7M4",
            lens: null,
            ev: 0,
            wb: "自动",
            flash: null,
        },
        shake: null,
        fingerprint: options.fingerprint ?? null,
        fault: {},
        scene: { base: 1, variant: 0 },
        extracted: false,
    };
}

const names = (list) => list.cards.map((card) => card.photo.name);

function makeList(photos, options = {}) {
    const list = new FileList({ formats: FORMATS, sameNameAsOne: true, ...options });
    if (photos) list.setPhotos(photos);
    return list;
}

test("FILTER-02：文件名排序忽略大小写，同键值保持原文件顺序", () => {
    const list = makeList([photo("b.JPG"), photo("A.JPG"), photo("a.JPG"), photo("C.JPG")], { sameNameAsOne: false });
    list.setSort("name", "asc");
    assert.deepEqual(names(list), ["A.JPG", "a.JPG", "b.JPG", "C.JPG"]);
});

test("FILTER-02：排序键、方向与星级筛选取值固定", () => {
    assert.deepEqual(SORT_KEYS.map((entry) => [entry.value, entry.label]), [
        ["name", "文件名"],
        ["taken", "拍摄时间"],
        ["size", "文件大小"],
    ]);
    assert.deepEqual(SORT_ORDERS.map((entry) => [entry.value, entry.label]), [
        ["asc", "升序"],
        ["desc", "降序"],
    ]);
    assert.deepEqual(RATING_FILTERS.map((entry) => entry.value), [
        "all", "none", "1", "2", "3", "4", "5", "rejected", "conflict",
    ]);
    assert.deepEqual(RATING_FILTERS.map((entry) => entry.label), [
        "全部", "无星级", "一星", "二星", "三星", "四星", "五星", "已拒绝", "星级冲突",
    ]);
    const list = makeList([]);
    assert.equal(list.sortKey, "taken");
    assert.equal(list.sortOrder, "asc");
    assert.deepEqual(list.ratingFilters, ["all"]);
});

test("FILTER-02：换键保留方向，换方向保留键", () => {
    const list = makeList([photo("A.JPG"), photo("B.JPG")]);
    assert.equal(list.setSort("taken", "desc"), false);
    assert.equal(list.sortKey, "taken");
    assert.equal(list.sortOrder, "desc");
    list.setSort("size");
    assert.equal(list.sortKey, "size");
    assert.equal(list.sortOrder, "desc");
    list.setSort("size", "asc");
    assert.equal(list.sortOrder, "asc");
});

test("FILTER-02：拍摄时间缺失时回退文件修改时间", () => {
    const list = makeList([
        photo("a.JPG", { taken: 3000 }),
        photo("b.JPG", { taken: null, modified: 1000 }),
        photo("c.JPG", { taken: 2000 }),
        photo("d.JPG", { taken: null, modified: 4000 }),
    ]);
    list.setSort("taken", "asc");
    assert.deepEqual(names(list), ["b.JPG", "c.JPG", "a.JPG", "d.JPG"]);
});

test("FILTER-02：降序只翻转键值比较，同键值仍按原文件顺序", () => {
    const list = makeList([photo("a.JPG", { size: 10 }), photo("b.JPG", { size: 10 }), photo("c.JPG", { size: 5 })]);
    list.setSort("size", "asc");
    assert.deepEqual(names(list), ["c.JPG", "a.JPG", "b.JPG"]);
    list.setSort("size", "desc");
    assert.deepEqual(names(list), ["a.JPG", "b.JPG", "c.JPG"]);
});

test("FILTER-02：排序不改变成员与计数", () => {
    const list = makeList([photo("b.JPG"), photo("a.JPG"), photo("c.JPG")]);
    const before = list.count;
    list.setSort("size", "desc");
    list.setSort("name", "desc");
    assert.equal(list.count, before);
    assert.deepEqual(new Set(names(list)), new Set(["a.JPG", "b.JPG", "c.JPG"]));
});

test("FILTER-03：多选条件按并集命中，点全部或取消最后一项回到全部", () => {
    const list = makeList(ratingFixture());
    assert.equal(list.toggleRatingFilter("3"), true);
    assert.deepEqual(list.ratingFilters, ["3"]);
    assert.deepEqual(names(list), ["D.JPG", "G.JPG"]);

    list.toggleRatingFilter("5");
    assert.deepEqual(list.ratingFilters, ["3", "5"]);
    assert.deepEqual(names(list), ["D.JPG", "F.JPG", "G.JPG"]);

    list.toggleRatingFilter("3");
    assert.deepEqual(list.ratingFilters, ["5"]);
    assert.deepEqual(names(list), ["F.JPG"]);

    list.toggleRatingFilter("5");
    assert.deepEqual(list.ratingFilters, ["all"]);
    assert.equal(list.count, 7);

    list.setRatingFilters(["none", "conflict"]);
    assert.deepEqual(list.ratingFilters, ["none", "conflict"]);
    assert.deepEqual(names(list), ["A.JPG", "G.JPG"]);

    list.toggleRatingFilter("all");
    assert.deepEqual(list.ratingFilters, ["all"]);
    assert.equal(list.count, 7);
    assert.throws(() => list.setRatingFilters(["1+"]), /未知星级筛选/);
});

test("FILTER-02：同名合并的显示名带伴侣格式，且不参与排序", () => {
    const list = makeList([photo("b.JPG"), photo("b.ARW"), photo("a.JPG")]);
    list.setSort("name", "asc");
    assert.equal(list.cardOf("f/b.JPG").displayName, "b.JPG(RAW)");
    assert.deepEqual(names(list), ["a.JPG", "b.JPG"]);
});

test("FILTER-02：重算保持当前照片在列表中的位置语义（排序只换位置）", () => {
    const list = makeList([photo("A.JPG"), photo("B.JPG"), photo("C.JPG")]);
    list.setCurrent("f/B.JPG");
    list.setSort("name", "desc");
    assert.deepEqual(names(list), ["C.JPG", "B.JPG", "A.JPG"]);
    assert.equal(list.cardIndexOf("f/B.JPG"), 1);
    assert.equal(list.neighbor("f/B.JPG", 1).photo.name, "A.JPG");
});

const RATING_CASES = [
    ["all", "全部", ["A", "B", "C", "D", "E", "F", "G"]],
    ["none", "无星级", ["A"]],
    ["1", "一星", ["B"]],
    ["2", "二星", ["C"]],
    ["3", "三星", ["D", "G"]],
    ["4", "四星", ["E"]],
    ["5", "五星", ["F"]],
    ["rejected", "已拒绝", []],
    ["conflict", "星级冲突", ["G"]],
];

function ratingFixture() {
    return [
        photo("A.JPG", { rating: 0 }),
        photo("B.JPG", { rating: 1 }),
        photo("C.JPG", { rating: 2 }),
        photo("D.JPG", { rating: 3 }),
        photo("E.JPG", { rating: 4 }),
        photo("F.JPG", { rating: 5 }),
        photo("G.JPG", { rating: 3 }),
        photo("G.ARW", { rating: 5 }),
    ];
}

for (const [value, label, expected] of RATING_CASES) {
    test(`FILTER-03：星级筛选「${label}」`, () => {
        const list = makeList(ratingFixture());
        const entry = RATING_FILTERS.find((item) => item.value === value);
        assert.equal(entry.label, label);
        list.setRatingFilter(value === "all" ? "none" : "all");
        assert.equal(list.setRatingFilter(value), true);
        assert.deepEqual(names(list), expected.map((name) => `${name}.JPG`));
        assert.equal(list.count, expected.length);
        assert.deepEqual(list.ratingFilters, value === "all" ? ["all"] : [value]);
    });
}

test("FILTER-03：桌面快捷区固定 5 项，多选区为 9 项去掉全部", () => {
    assert.deepEqual(DESKTOP_RATING_QUICK_FILTERS.map((entry) => [entry.id, entry.label]), [
        ["all", "全部"],
        ["gte1", "一星以上"],
        ["gte2", "二星以上"],
        ["gte3", "三星以上"],
        ["gte4", "四星以上"],
    ]);
    assert.deepEqual(DESKTOP_RATING_QUICK_FILTERS.map((entry) => entry.targets), [
        [],
        ["1", "2", "3", "4", "5"],
        ["2", "3", "4", "5"],
        ["3", "4", "5"],
        ["4", "5"],
    ]);
    assert.deepEqual(DESKTOP_RATING_MULTI_FILTERS.map((entry) => entry.value),
        ["none", "1", "2", "3", "4", "5", "rejected", "conflict"]);
});

test("FILTER-03：快捷项按条件集合精确匹配，入口文案与张数取快捷语义", () => {
    assert.equal(activeQuickRatingFilter(["all"]).id, "all");
    assert.equal(activeQuickRatingFilter(["1", "2", "3", "4", "5"]).id, "gte1");
    assert.equal(activeQuickRatingFilter(["2", "3", "4", "5"]).id, "gte2");
    assert.equal(activeQuickRatingFilter(["3", "4", "5"]).id, "gte3");
    assert.equal(activeQuickRatingFilter(["4", "5"]).id, "gte4");
    assert.equal(activeQuickRatingFilter(["2", "4"]), null);
    assert.equal(activeQuickRatingFilter(["none"]), null);
    assert.equal(findQuickRatingFilter("gte3").label, "三星以上");
    assert.equal(findQuickRatingFilter("3"), null);

    assert.equal(ratingFilterLabel(["all"]), "全部");
    assert.equal(ratingFilterLabel(["3", "4", "5"]), "三星以上");
    assert.equal(ratingFilterLabel(["3"]), "三星");
    assert.equal(ratingFilterLabel(["2", "4"]), "多选");

    const counts = { all: 7, none: 1, "1": 1, "2": 1, "3": 2, "4": 1, "5": 1, rejected: 0, conflict: 1 };
    assert.equal(ratingFilterCount(counts, "all"), 7);
    assert.equal(ratingFilterCount(counts, "gte1"), 6);
    assert.equal(ratingFilterCount(counts, "gte2"), 5);
    assert.equal(ratingFilterCount(counts, "gte3"), 4);
    assert.equal(ratingFilterCount(counts, "gte4"), 2);
    assert.equal(ratingFilterCount(counts, "conflict"), 1);
    assert.equal(ratingFilterCount({}, "gte3"), 0);
    assert.equal(ratingFilterCount({}, "5"), 0);
});

test("FILTER-03：快捷选择覆盖多选区，多选变化后快捷勾选自动取消或恢复", () => {
    const list = makeList(ratingFixture());
    assert.equal(list.applyRatingQuickFilter("gte3"), true);
    assert.deepEqual(list.ratingFilters, ["3", "4", "5"]);
    assert.deepEqual(names(list), ["D.JPG", "E.JPG", "F.JPG", "G.JPG"]);
    assert.equal(activeQuickRatingFilter(list.ratingFilters).id, "gte3");

    // 快捷 id 经 toggle 也按集合覆盖，而不是当作独立条件翻转。
    assert.equal(list.toggleRatingFilter("gte4"), true);
    assert.deepEqual(list.ratingFilters, ["4", "5"]);
    assert.deepEqual(names(list), ["E.JPG", "F.JPG"]);

    list.toggleRatingFilter("4");
    assert.deepEqual(list.ratingFilters, ["5"]);
    assert.equal(activeQuickRatingFilter(list.ratingFilters), null, "多选变化后应取消快捷勾选");

    list.toggleRatingFilter("4");
    assert.deepEqual(list.ratingFilters, ["4", "5"]);
    assert.equal(activeQuickRatingFilter(list.ratingFilters).id, "gte4", "多选恢复快捷语义后应重新勾选");

    assert.equal(list.applyRatingQuickFilter("gte1"), true);
    assert.deepEqual(list.ratingFilters, ["1", "2", "3", "4", "5"]);
    assert.equal(names(list).length, 6);
    assert.equal(list.applyRatingQuickFilter("all"), true);
    assert.deepEqual(list.ratingFilters, ["all"]);
    assert.equal(list.count, 7);
    assert.equal(list.applyRatingQuickFilter("all"), false);
    assert.throws(() => list.applyRatingQuickFilter("gte5"), /未知星级快捷筛选/);
});

test("FILTER-03：同名合并关闭时星级冲突为空且不报错", () => {
    const list = makeList([photo("G.JPG", { rating: 3 }), photo("G.ARW", { rating: 5 })], { sameNameAsOne: false });
    assert.equal(list.setRatingFilter("conflict"), true);
    assert.equal(list.count, 0);
    assert.equal(list.hasRatingConflict(list.cardOf("f/G.JPG")), false);
    list.setFormatOptions({ sameNameAsOne: true });
    assert.equal(list.count, 1);
    assert.equal(list.hasRatingConflict(list.cardOf("f/G.JPG")), true);
});

test("FILTER-03：筛选不修改评分、不改变当前照片", () => {
    const data = ratingFixture();
    const list = makeList(data);
    list.setCurrent("f/D.JPG");
    list.setRatingFilter("5");
    assert.deepEqual(data.map((item) => item.rating), [0, 1, 2, 3, 4, 5, 3, 5]);
    assert.equal(list.neighbor("f/D.JPG", 0), null);
});

test("FILTER-04：业务计数含暂留项，与列表同步", () => {
    const data = [photo("A.JPG", { rating: 5 }), photo("B.JPG", { rating: 5 })];
    const list = makeList(data);
    list.setRatingFilter("5");
    list.setCurrent("f/A.JPG");
    assert.equal(list.count, 2);
    data[0].rating = 2;
    assert.equal(list.noteRatingWritten("f/A.JPG"), true);
    assert.equal(list.count, 2);
    assert.deepEqual(names(list), ["A.JPG", "B.JPG"]);
    assert.equal(list.cards.length, list.count);
    assert.equal(list.cardIndexOf("f/A.JPG"), 0);
});

test("FILTER-05：当前项被筛选排除后，翻页以重算前索引为参照落到最近前后项", () => {
    const list = makeList([
        photo("A.JPG", { rating: 1 }),
        photo("B.JPG", { rating: 5 }),
        photo("C.JPG", { rating: 2 }),
        photo("D.JPG", { rating: 3 }),
        photo("E.JPG", { rating: 5 }),
        photo("F.JPG", { rating: 1 }),
    ]);
    list.setCurrent("f/D.JPG");
    list.setRatingFilter("5");
    assert.deepEqual(names(list), ["B.JPG", "E.JPG"]);
    assert.equal(list.cardIndexOf("f/D.JPG"), -1);
    assert.equal(list.neighbor("f/D.JPG", 1).photo.name, "E.JPG");
    assert.equal(list.neighbor("f/D.JPG", -1).photo.name, "B.JPG");
});

test("FILTER-05：筛选结果端点的上一张/下一张不环绕", () => {
    const list = makeList([
        photo("A.JPG", { rating: 3 }),
        photo("B.JPG", { rating: 5 }),
        photo("C.JPG", { rating: 5 }),
    ]);
    list.setRatingFilter("5");
    assert.equal(list.neighbor("f/B.JPG", -1), null);
    assert.equal(list.neighbor("f/C.JPG", 1), null);
    assert.equal(list.neighbor("f/B.JPG", 1).photo.name, "C.JPG");
});

test("FILTER-05：锚点跟随当前照片，不沿用被替换照片的位置", () => {
    const list = makeList([
        photo("A.JPG", { rating: 5 }),
        photo("B.JPG", { rating: 5 }),
        photo("C.JPG", { rating: 5 }),
        photo("D.JPG", { rating: 1 }),
        photo("E.JPG", { rating: 5 }),
        photo("F.JPG", { rating: 1 }),
    ]);
    list.setCurrent("f/D.JPG");
    list.setRatingFilter("5");
    assert.deepEqual(names(list), ["A.JPG", "B.JPG", "C.JPG", "E.JPG"]);
    assert.equal(list.neighbor("f/D.JPG", 1).photo.name, "E.JPG");
    list.setCurrent("f/F.JPG");
    assert.equal(list.neighbor("f/F.JPG", -1).photo.name, "E.JPG");
    assert.equal(list.neighbor("f/F.JPG", 1), null);
});

test("FILTER-05：隐藏伴侣映射到代表卡片", () => {
    const list = makeList([
        photo("X.JPG", { rating: 3 }),
        photo("X.ARW", { rating: 3 }),
        photo("Y.JPG", { rating: 3 }),
        photo("Z.JPG", { rating: 3 }),
    ]);
    assert.deepEqual(names(list), ["X.JPG", "Y.JPG", "Z.JPG"]);
    assert.equal(list.cardIndexOf("f/X.ARW"), 0);
    assert.equal(list.cardOf("f/X.ARW").key, "f/X.JPG");
    list.setCurrent("f/X.ARW");
    assert.equal(list.neighbor("f/X.ARW", 1).photo.name, "Y.JPG");
    assert.equal(list.neighbor("f/X.ARW", -1), null);
});

test("FILM-06：当前照片改星落出筛选后暂留，切走后移除", () => {
    const data = [photo("A.JPG", { rating: 5 }), photo("B.JPG", { rating: 5 }), photo("C.JPG", { rating: 3 })];
    const list = makeList(data);
    list.setRatingFilter("5");
    list.setCurrent("f/A.JPG");
    assert.deepEqual(names(list), ["A.JPG", "B.JPG"]);

    data[0].rating = 2;
    assert.equal(list.noteRatingWritten("f/A.JPG"), true);
    assert.deepEqual(names(list), ["A.JPG", "B.JPG"]);
    assert.equal(list.count, 2);
    assert.equal(list.cardIndexOf("f/A.JPG"), 0);

    list.setCurrent("f/B.JPG");
    assert.deepEqual(names(list), ["B.JPG"]);
    assert.equal(list.count, 1);
});

test("FILM-06：非当前照片改星按筛选正常进出", () => {
    const data = [photo("A.JPG", { rating: 5 }), photo("B.JPG", { rating: 5 })];
    const list = makeList(data);
    list.setRatingFilter("5");
    list.setCurrent("f/B.JPG");
    data[0].rating = 1;
    list.noteRatingWritten("f/A.JPG");
    assert.deepEqual(names(list), ["B.JPG"]);
    data[0].rating = 5;
    list.noteRatingWritten("f/A.JPG");
    assert.deepEqual(names(list), ["A.JPG", "B.JPG"]);
});

test("FILM-06：暂留项在重新命中筛选后不再保留", () => {
    const data = [photo("A.JPG", { rating: 5 }), photo("B.JPG", { rating: 5 })];
    const list = makeList(data);
    list.setRatingFilter("5");
    list.setCurrent("f/A.JPG");
    data[0].rating = 4;
    list.noteRatingWritten("f/A.JPG");
    assert.equal(list.count, 2);
    data[0].rating = 5;
    list.noteRatingWritten("f/A.JPG");
    assert.equal(list.count, 2);
    // 暂留标记已清除：之后由用户改筛选排除时不得继续留在列表
    list.setRatingFilter("4");
    assert.equal(list.count, 0);
});

test("FILTER-10：空结果计数为 0，筛选条件不被自动放宽", () => {
    const empty = new FileList({ formats: FORMATS, sameNameAsOne: true });
    empty.setPhotos([]);
    assert.equal(empty.count, 0);
    assert.deepEqual(empty.cards, []);
    assert.equal(empty.firstCard(), null);
    assert.equal(empty.setRatingFilter("none"), false);
    assert.deepEqual(empty.ratingFilters, ["none"]);
    assert.equal(empty.count, 0);

    const list = makeList([photo("A.JPG", { rating: 0 }), photo("B.JPG", { rating: 0 })]);
    list.setRatingFilter("5");
    assert.equal(list.count, 0);
    assert.deepEqual(list.ratingFilters, ["5"]);
    assert.equal(list.firstCard().photo.name, "A.JPG");
});

test("OPEN-02：隐藏文件与停用格式不参与列表", () => {
    const list = makeList([
        photo(".hidden.JPG"),
        photo("A.TIF"),
        photo("A.JPG"),
        photo("A.ARW"),
        photo("B.PNG"),
    ]);
    assert.deepEqual(names(list), ["A.JPG", "B.PNG"]);
    assert.equal(list.groups.length, 2);
    assert.equal(list.cardIndexOf("f/.hidden.JPG"), -1);
    assert.equal(list.cardIndexOf("f/A.TIF"), -1);
    assert.equal(list.cardOf("f/A.ARW").key, "f/A.JPG");
});

test("OPEN-02：格式优先级决定同名组的代表文件", () => {
    const list = makeList([photo("A.JPG"), photo("A.ARW")]);
    assert.equal(list.cards.length, 1);
    assert.equal(list.cards[0].key, "f/A.JPG");
    assert.equal(list.cards[0].displayName, "A.JPG(RAW)");

    const raw = FORMATS.find((format) => format.id === "RAW");
    const reordered = [raw, ...FORMATS.filter((format) => format.id !== "RAW")];
    assert.equal(list.setFormatOptions({ formats: reordered }), true);
    assert.equal(list.cards[0].key, "f/A.ARW");
    assert.equal(list.cards[0].displayName, "A.ARW(JPG)");
});

test("OPEN-02：同名合并开关即时重算且保留排序与星级筛选", () => {
    const list = makeList([photo("A.JPG", { rating: 3 }), photo("A.ARW", { rating: 5 })]);
    list.setSort("size", "desc");
    list.setRatingFilter("conflict");
    assert.equal(list.count, 1);
    assert.equal(list.setFormatOptions({ sameNameAsOne: false }), true);
    assert.equal(list.count, 0);
    assert.equal(list.sortKey, "size");
    assert.equal(list.sortOrder, "desc");
    assert.deepEqual(list.ratingFilters, ["conflict"]);
    list.setFormatOptions({ sameNameAsOne: true });
    assert.equal(list.count, 1);
});

test("OPEN-02：替换文件夹保留排序与星级筛选", () => {
    const list = makeList([photo("A.JPG", { rating: 3 }), photo("B.JPG", { rating: 5 })]);
    list.setSort("size", "desc");
    list.setRatingFilter("5");
    const next = [photo("C.JPG", { rating: 5, size: 10 }), photo("D.JPG", { rating: 5, size: 30 })];
    assert.equal(list.setPhotos(next), true);
    assert.equal(list.sortKey, "size");
    assert.equal(list.sortOrder, "desc");
    assert.deepEqual(list.ratingFilters, ["5"]);
    assert.deepEqual(names(list), ["D.JPG", "C.JPG"]);
    assert.equal(list.groups.length, 2);
});

test("OPEN-02：设置项未变化时不算列表变化", () => {
    const list = makeList([photo("A.JPG"), photo("B.ARW")]);
    const before = list.version;
    const formats = FORMATS.map((format) => ({ ...format, exts: [...format.exts] }));
    assert.equal(list.setFormatOptions({ formats }), false);
    assert.equal(list.version, before);
});

test("OPEN-04：首图为筛选后首项，筛选为空回退枚举首项的代表", () => {
    const list = makeList([
        photo(".hidden.JPG", { rating: 5 }),
        photo("A.JPG", { rating: 0 }),
        photo("A.ARW", { rating: 0 }),
        photo("B.JPG", { rating: 5 }),
    ]);
    list.setRatingFilter("5");
    assert.equal(list.firstCard().photo.name, "B.JPG");
    list.setRatingFilter("4");
    assert.equal(list.count, 0);
    assert.equal(list.firstCard().photo.name, "A.JPG");
    assert.equal(list.firstCard().key, "f/A.JPG");
});

test("FILTER-04：version 只在列表内容或顺序变化时递增", () => {
    const list = new FileList({ formats: FORMATS, sameNameAsOne: true });
    const start = list.version;
    assert.equal(list.setPhotos([photo("B.JPG"), photo("A.JPG")]), true);
    assert.equal(list.version, start + 1);
    const afterSet = list.version;
    assert.equal(list.setSort("taken", "asc"), false);
    assert.equal(list.version, afterSet);
    assert.equal(list.setSort("name", "asc"), true);
    assert.equal(list.version, afterSet + 1);
    assert.equal(list.setSort("name", "asc"), false);
    assert.equal(list.version, afterSet + 1);
    assert.equal(list.setSort("name", "desc"), true);
    assert.equal(list.version, afterSet + 2);

    const single = makeList([photo("A.JPG")]);
    const singleVersion = single.version;
    assert.equal(single.setSort("size", "desc"), false);
    assert.equal(single.version, singleVersion);
});

test("OPEN-02：海港按默认格式与同名合并得到 65 张卡片", () => {
    const harbor = createLibrary().folders[0];
    const list = makeList(harbor.photos);
    assert.equal(list.count, 65);
    assert.equal(list.groups.length, 65);
    assert.ok(list.cards.every((card) => !card.photo.name.startsWith(".")));
    assert.ok(list.cards.every((card) => card.photo.ext !== ".tif"));
    assert.equal(list.cards.filter((card) => card.companions.length > 0).length, 25);
});

test("FILTER-04：星级菜单 9 项条件张数按当前分组统计，冲突可与数字档重叠", () => {
    const list = makeList([
        // 同名组：代表为 JPG，星级 5，伴侣 4 ⇒ 记一张、命中五星与冲突。
        photo("A.JPG", { rating: 5 }),
        photo("A.ARW", { rating: 4 }),
        photo("B.JPG", { rating: 0 }),
        photo("C.JPG", { rating: 3 }),
        photo("D.JPG", { rating: -1, ratingState: "rejected" }),
        photo("E.JPG", { rating: null, ratingState: "missing" }),
        photo("F.JPG", { rating: null, ratingState: "invalid" }),
        // 另一同名组：代表星级 3，伴侣 5。
        photo("G.JPG", { rating: 3 }),
        photo("G.ARW", { rating: 5 }),
        // 隐藏文件与停用格式不参与统计。
        photo(".hidden.JPG", { rating: 5 }),
        photo("H.TIF", { rating: 5 }),
    ]);
    assert.deepEqual(list.ratingCounts, {
        all: 7,
        none: 2,
        "1": 0,
        "2": 0,
        "3": 2,
        "4": 0,
        "5": 1,
        rejected: 1,
        conflict: 3,
    });
    assert.ok(Object.isFrozen(list.ratingCounts), "条件张数应只读");

    const overlapping = makeList([
        photo("P.JPG", { rating: 3 }),
        photo("P.ARW", { rating: 4 }),
        photo("Q.JPG", { rating: 3 }),
    ]);
    assert.equal(overlapping.ratingCounts.all, 2);
    assert.equal(overlapping.ratingCounts["3"], 2);
    assert.equal(overlapping.ratingCounts.conflict, 1);
    assert.ok(overlapping.ratingCounts["3"] + overlapping.ratingCounts.conflict > overlapping.ratingCounts.all,
        "冲突与数字档应能同时计入");
});

test("FILTER-04：0 张照常记录，筛选与排序不改变条件张数", () => {
    const list = makeList([photo("A.JPG", { rating: 0 }), photo("B.JPG", { rating: 2 })]);
    const before = list.ratingCounts;
    assert.equal(before.rejected, 0);
    assert.equal(before["5"], 0);
    list.setSort("name", "desc");
    list.setRatingFilter("2");
    assert.deepEqual(list.ratingCounts, before);
});

test("FILTER-04：同名合并组只算一张，数字档取代表内嵌星级", () => {
    const list = makeList([photo("A.JPG", { rating: 4 }), photo("A.ARW", { rating: 4 })]);
    assert.equal(list.ratingCounts.all, 1);
    assert.equal(list.ratingCounts["4"], 1);
    assert.equal(list.ratingCounts.conflict, 0);
    const split = makeList([photo("A.JPG", { rating: 4 }), photo("A.ARW", { rating: 4 })], { sameNameAsOne: false });
    assert.equal(split.ratingCounts.all, 2);
    assert.equal(split.ratingCounts["4"], 2);
});

test("FILTER-04：改星暂留项计入列表业务计数但不计入菜单条件张数", () => {
    const data = [photo("A.JPG", { rating: 5 }), photo("B.JPG", { rating: 5 })];
    const list = makeList(data);
    list.setRatingFilter("5");
    list.setCurrent("f/A.JPG");
    data[0].rating = 2;
    assert.equal(list.noteRatingWritten("f/A.JPG"), true);
    assert.deepEqual(names(list), ["A.JPG", "B.JPG"]);
    assert.equal(list.count, 2);
    const counts = list.ratingCounts;
    assert.equal(counts.all, 2);
    assert.equal(counts["5"], 1, "暂留项已改两星，不应再计入五星");
    assert.equal(counts["2"], 1);
});

test("FILTER-04：增删与格式变化后条件张数随列表提交", () => {
    const list = makeList([photo("A.JPG", { rating: 3 })]);
    assert.equal(list.ratingCounts["3"], 1);
    list.setPhotos([photo("B.JPG", { rating: 3 }), photo("C.JPG", { rating: 4 })]);
    assert.deepEqual(list.ratingCounts, {
        all: 2,
        none: 0,
        "1": 0,
        "2": 0,
        "3": 1,
        "4": 1,
        "5": 0,
        rejected: 0,
        conflict: 0,
    });
});

test("FILM-05：分组卡片按当前格式优先级输出去重后的全大写 formatNames 与 stem", () => {
    const rawFirst = FORMATS.map((f) => ({ ...f }));
    const rawIndex = rawFirst.findIndex((f) => f.id === "RAW");
    const [raw] = rawFirst.splice(rawIndex, 1);
    rawFirst.unshift(raw);

    const list = new FileList({ formats: rawFirst, sameNameAsOne: true });
    list.setPhotos([
        photo("DSC01234.JPG"),
        photo("DSC01234.ARW"),
        photo("Solo.webp"),
    ]);
    assert.deepEqual(list.cardOf("f/DSC01234.ARW").formatNames, ["RAW", "JPG"]);
    assert.equal(list.cardOf("f/DSC01234.ARW").stem, "DSC01234");
    assert.deepEqual(list.cardOf("f/Solo.webp").formatNames, ["WEBP"]);
});
