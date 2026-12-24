import test from "node:test";
import assert from "node:assert/strict";
import {
    formatPlural,
    getString,
    normalizeLocalePreference,
    setLocalePreference,
} from "../src/strings.g.js";
import { normalizeSettings } from "../src/core/app.js";

test("COPY-06：英文文案、单复数与系统语言回退", () => {
    assert.equal(setLocalePreference("en-US"), "en-US");
    assert.equal(getString("settings.title"), "Settings");
    assert.equal(formatPlural("format.photoCount", 1), "1 photo");
    assert.equal(formatPlural("format.photoCount", 2), "2 photos");
    assert.equal(setLocalePreference("system", "en-GB"), "en-US");
    assert.equal(setLocalePreference("system", "zh-Hans-CN"), "zh-CN");
    assert.equal(normalizeLocalePreference("fr-FR"), "system");
    setLocalePreference("zh-CN");
});

test("COPY-06：Web 设置持久化语言偏好并忽略未知值", () => {
    const base = normalizeSettings(null);
    assert.equal(base.language, "system");
    assert.equal(normalizeSettings({ language: "en-GB" }).language, "en-US");
    assert.equal(normalizeSettings({ language: "fr-FR" }).language, "system");
});
