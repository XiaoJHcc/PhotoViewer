/**
 * 主屏图标（ICON-01–04）：语义 ID 与 Regular / Filled 状态统一取 Design/icons.json 的生成目录。
 * 字体子集由 tools/subset-icons.py 从共享 Fluent 归一 TTF 生成。
 */
import { el } from "./dom.js";
import iconCatalog from "../icons.g.js";

function entryOf(id) {
    const entry = iconCatalog[id];
    if (!entry) throw new Error(`未登记图标语义：${id}`);
    return entry;
}

export function codepoint(id) {
    return String.fromCodePoint(entryOf(id).codepoint);
}

export function icon(id, className = "") {
    const entry = entryOf(id);
    const filled = entry.filled ? " pv-icon-solid" : "";
    return el("span", {
        class: `pv-icon${filled} ${className}`.trim(),
        "aria-hidden": "true",
    }, el("span", { class: "pv-icon-glyph" }, String.fromCodePoint(entry.codepoint)));
}
