import { test } from "node:test";
import assert from "node:assert/strict";
import iconCatalog from "../src/icons.g.js";
import { codepoint } from "../src/shell/icons.js";
import {
    RATING_FILTERS,
    SORT_KEYS,
    SORT_ORDERS,
    DESKTOP_RATING_QUICK_FILTERS,
} from "../src/core/filter.js";

test("ICON-01：筛选入口只引用已登记的图标语义", () => {
    const options = [
        ...RATING_FILTERS,
        ...SORT_KEYS,
        ...SORT_ORDERS,
        ...DESKTOP_RATING_QUICK_FILTERS,
    ];
    for (const option of options) {
        assert.ok(iconCatalog[option.icon], `未登记图标语义：${option.icon}`);
    }
});

test("ICON-02：Web 使用共享 Fluent 码位，未知语义显式失败", () => {
    assert.equal(codepoint("command.open"), String.fromCodePoint(iconCatalog["command.open"].codepoint));
    assert.equal(codepoint("rating.starFilled"), String.fromCodePoint(iconCatalog["rating.starFilled"].codepoint));
    assert.throws(() => codepoint("command.nope"), /未登记图标语义/);
});

test("ICON-03：Regular / Filled 与冲突语义由共享目录决定", () => {
    assert.equal(iconCatalog["rating.star"].filled, false);
    assert.equal(iconCatalog["rating.starFilled"].filled, true);
    assert.equal(iconCatalog["filter.conflict"].filled, false);
    assert.equal(iconCatalog["rating.warning"].filled, true);
    assert.notEqual(iconCatalog["filter.conflict"].codepoint, iconCatalog["rating.warning"].codepoint);
});
