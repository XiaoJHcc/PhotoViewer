/**
 * 共用弹出菜单（筛选下拉与主图右键菜单，MENU-03@web / FILTER-08@web：浏览器无原生弹层，自绘）。
 * createMenu({ host, t, onOpenChange }) → { open(items, anchor, options), close(), refresh(), isOpen }
 *   items: [{ id, label, type: "command"|"check"|"radio"|"separator", checked, enabled, shortcut, icon, count, countLoading }]
 *     icon 是可选图标语义 ID（如 "menu.filmstrip"），渲染在勾选列与文字之间（MENU-06）。
 *     count 为行尾条件张数（FILTER-04）；按 menu.count.trailingInset 对齐右缘，countLoading 时同位置显示流光省略号，就绪后原地换成数字。
 *   anchor: { x, y }（窗口坐标点，右键：菜单左上角对齐指针）、{ rect } 或 { rect, element }
 *     （下拉控件矩形：与入口左缘对齐并留 shell.glass.group.gap，下方不足翻到上方；带 element 时保持展开期间就地跟随入口并检测入口隐藏/移除）
 *   options: { mobile, sortGrid: [{ id, label, icon, checked, enabled }], onSelect(id), onClose(),
 *     returnFocus: HTMLElement, label, style: "menu"|"dropdown", focusFirst, keepOpen,
 *     items: () => items, getItems: () => items（兼容旧名）, getModel: () => ({ items, sortGrid, mobile }) }
 *     mobile 切换手机形态（大圆角、3 列排序网格、40pt 触控行）；sortGrid 渲染在列表顶部并参与方向键导航。
 *     getModel 在 keepOpen 刷新与外部 refresh() 时按最新结构、数量与 mobile 就地重建菜单，保持展开状态。
 *     keepOpen 时选择后就地刷新勾选与 ARIA，保持菜单、焦点与滚动；主菜单不设此开关，仍选择即关闭。
 * 行为：夹在宿主内（MENU-03）；上下键移动、回车/空格选择、Esc/点外部关闭且不穿透（MENU-03、FILTER-08）；
 * 同时只开一个；关闭后焦点回到 returnFocus。
 * 外观（SHELL-12@web / MENU-03@web）：弹层与菜单项共用玻璃材质与方向性描边；下拉项取 dropdown.*（项高由 paddingTop/lineHeight/paddingBottom 组成，当前项在勾选列画勾）。
 */
import { el } from "./dom.js";
import { codepoint, icon } from "./icons.js";

const EDGE = 4;
const MOBILE_EDGE = 8;

// FILTER-04：行尾条件张数；未就绪显示三个点并播放流光，就绪后只呈现数字。
function syncCount(row, node, item) {
    const counted = item.count !== undefined || item.countLoading;
    row.classList.toggle("has-count", Boolean(counted));
    node.hidden = !counted;
    if (!counted) return;
    if (typeof item.count === "number" && !item.countLoading) {
        node.classList.remove("is-loading");
        node.textContent = String(item.count);
        node.removeAttribute("aria-hidden");
        return;
    }
    if (!node.classList.contains("is-loading")) {
        node.replaceChildren(icon("filter.more", "pv-menu-count-loading-icon"));
    }
    node.classList.add("is-loading");
    node.setAttribute("aria-hidden", "true");
}

export function createMenu({ host, t, onOpenChange = () => {} }) {
    let current = null;
    const anchorGap = t("shell.glass.group.gap");

    function close(reason = "dismiss") {
        if (!current) return;
        const { root, shield, options, cleanup } = current;
        current = null;
        cleanup();
        root.remove();
        shield.remove();
        onOpenChange(false);
        options.onClose?.(reason);
        options.returnFocus?.focus?.({ preventScroll: true });
    }

    function open(items, anchor, options = {}) {
        close("replaced");
        const dropdown = options.style === "dropdown";
        const shield = el("div", { class: "pv-menu-shield" });
        const panel = el("div", { class: "pv-menu-surface pv-glass" });
        const list = el("div", {
            class: dropdown ? "pv-menu is-dropdown" : "pv-menu",
            role: "menu",
            "aria-label": options.label ?? "",
        });
        panel.append(list);

        const anchorElement = anchor?.element ?? null;
        const fixedRect = anchor?.rect ?? null;
        const requiresRect = Boolean(anchorElement || fixedRect);
        const checkGlyph = codepoint("common.check");

        let rows = [];
        let rowItems = [];
        let marks = [];
        let counts = [];
        let tiles = [];
        let tileItems = [];
        let nav = [];
        let focused = -1;
        let mobile = false;
        let signature = "";

        function readModel() {
            if (typeof options.getModel === "function") {
                const model = options.getModel() ?? {};
                return {
                    items: model.items ?? [],
                    sortGrid: model.sortGrid ?? [],
                    mobile: Boolean(model.mobile ?? options.mobile),
                };
            }
            let readItems;
            if (typeof options.getItems === "function") readItems = options.getItems;
            else if (typeof options.items === "function") readItems = options.items;
            else if (Array.isArray(options.items)) readItems = () => options.items;
            else readItems = () => items;
            const readGrid = typeof options.sortGrid === "function" ? options.sortGrid : () => options.sortGrid;
            return {
                items: readItems() ?? [],
                sortGrid: readGrid() ?? [],
                mobile: Boolean(options.mobile),
            };
        }

        // 只把结构、数量与形态纳入签名；勾选、文案与张数在签名不变时就地同步。
        function signatureOf(model) {
            return JSON.stringify({
                mobile: model.mobile,
                items: model.items.map((item) => [item.type ?? "command", item.id ?? ""]),
                sortGrid: model.sortGrid.map((item) => item.id),
            });
        }

        function focusNav(index) {
            const entry = nav[index];
            if (!entry || entry.disabled) return;
            if (focused >= 0) nav[focused]?.node.classList.remove("is-focused");
            focused = index;
            entry.node.classList.add("is-focused");
            entry.node.focus({ preventScroll: true });
        }

        function step(delta) {
            if (nav.length === 0) return;
            let i = focused < 0 ? (delta > 0 ? -1 : 0) : focused;
            for (let n = 0; n < nav.length; n++) {
                i = (i + delta + nav.length) % nav.length;
                if (nav[i].disabled) continue;
                focusNav(i);
                const rowRect = nav[i].node.getBoundingClientRect();
                const listRect = list.getBoundingClientRect();
                if (rowRect.top < listRect.top) list.scrollTop -= listRect.top - rowRect.top;
                else if (rowRect.bottom > listRect.bottom) list.scrollTop += rowRect.bottom - listRect.bottom;
                return;
            }
        }

        function build(model) {
            mobile = model.mobile;
            signature = signatureOf(model);
            panel.classList.toggle("is-mobile", mobile);
            list.classList.toggle("is-mobile", mobile);
            list.textContent = "";
            rows = [];
            rowItems = [];
            marks = [];
            counts = [];
            tiles = [];
            tileItems = [];
            nav = [];
            focused = -1;
            const hasCheckColumn = model.items.some((item) => item.type === "check" || item.type === "radio");
            list.classList.toggle("has-check", hasCheckColumn);

            if (model.sortGrid.length > 0) {
                const grid = el("div", { class: "pv-menu-sort-grid", role: "group" });
                for (const item of model.sortGrid) {
                    const tile = el("div", {
                        class: item.checked ? "pv-menu-sort-tile is-selected" : "pv-menu-sort-tile",
                        role: "menuitemradio",
                        tabindex: "-1",
                        "aria-checked": String(Boolean(item.checked)),
                        "aria-disabled": item.enabled === false ? "true" : "false",
                        dataset: { id: item.id },
                    },
                    item.icon ? icon(item.icon, "pv-menu-sort-icon") : null,
                    el("span", { class: "pv-menu-sort-label" }, item.label ?? ""));
                    if (item.enabled === false) tile.classList.add("is-disabled");
                    const navIndex = nav.length;
                    tile.addEventListener("pointerenter", () => {
                        if (item.enabled === false) return;
                        focusNav(navIndex);
                    });
                    tile.addEventListener("pointerdown", (event) => {
                        event.stopPropagation();
                        if (item.enabled === false) return;
                        tile.classList.add("is-pressed");
                    });
                    const release = () => tile.classList.remove("is-pressed");
                    tile.addEventListener("pointerup", release);
                    tile.addEventListener("pointercancel", release);
                    tile.addEventListener("pointerleave", release);
                    tile.addEventListener("click", (event) => {
                        event.stopPropagation();
                        if (item.enabled === false) return;
                        select(item.id);
                    });
                    tiles.push(tile);
                    tileItems.push(item);
                    nav.push({ kind: "grid", node: tile, item, disabled: item.enabled === false });
                    grid.append(tile);
                }
                list.append(grid, el("div", { class: "pv-menu-sep", role: "separator" }));
            }

            for (const item of model.items) {
                if (item.type === "separator") {
                    list.append(el("div", { class: "pv-menu-sep", role: "separator" }));
                    continue;
                }
                const role = item.type === "check" ? "menuitemcheckbox" : item.type === "radio" ? "menuitemradio" : "menuitem";
                const row = el("div", {
                    class: "pv-menu-item",
                    role,
                    tabindex: "-1",
                    "aria-disabled": item.enabled === false ? "true" : "false",
                    "aria-checked": item.type === "check" || item.type === "radio" ? String(Boolean(item.checked)) : null,
                    dataset: item.group ? { id: item.id, group: item.group } : { id: item.id },
                });
                let mark = null;
                if (hasCheckColumn) {
                    mark = el("span", {
                        class: "pv-menu-mark",
                        "aria-hidden": "true",
                    }, item.checked ? checkGlyph : "");
                    row.append(mark);
                }
                // MENU-06：命令图标位于勾选列之后、文字之前；字形是装饰，可访问名称只取文字。
                if (item.icon) row.append(icon(item.icon, "pv-menu-icon"));
                row.append(
                    el("span", { class: "pv-menu-label" }, item.label),
                    el("span", { class: "pv-menu-shortcut" }, item.shortcut ?? ""));
                // FILTER-04：带条件张数（或尚未就绪）的行在行尾追加弱化张数，主图菜单项不受影响。
                const count = item.count !== undefined || item.countLoading
                    ? el("span", { class: "pv-menu-count" })
                    : null;
                if (count) {
                    row.append(count);
                    syncCount(row, count, item);
                }
                if (item.enabled === false) row.classList.add("is-disabled");
                const navIndex = nav.length;
                // MENU-03：禁用项不抢焦点，指针划过保持当前键盘焦点。
                row.addEventListener("pointerenter", () => {
                    if (item.enabled === false) return;
                    focusNav(navIndex);
                });
                row.addEventListener("pointerdown", (event) => {
                    event.stopPropagation();
                    if (item.enabled === false) return;
                    row.classList.add("is-pressed");
                });
                const release = () => row.classList.remove("is-pressed");
                row.addEventListener("pointerup", release);
                row.addEventListener("pointercancel", release);
                row.addEventListener("pointerleave", release);
                row.addEventListener("click", (event) => {
                    event.stopPropagation();
                    if (item.enabled === false) return;
                    select(item.id);
                });
                rows.push(row);
                rowItems.push(item);
                marks.push(mark);
                counts.push(count);
                nav.push({ kind: "row", node: row, item, disabled: item.enabled === false });
                list.append(row);
            }
        }

        function focusInitial(preferredId) {
            if (preferredId !== undefined) {
                const index = nav.findIndex((entry) => entry.item.id === preferredId && !entry.disabled);
                if (index >= 0) {
                    focusNav(index);
                    return;
                }
            }
            let index = nav.findIndex((entry) => entry.kind === "grid" && entry.item.checked && !entry.disabled);
            if (index < 0) {
                index = nav.findIndex((entry) => entry.kind === "row"
                    && entry.item.type !== "check"
                    && entry.item.checked
                    && !entry.disabled);
            }
            if (index >= 0) focusNav(index);
            else step(1);
        }

        function updateInPlace(model) {
            const byId = new Map(model.items.filter((item) => item.id !== undefined).map((item) => [item.id, item]));
            rowItems.forEach((item, index) => {
                const fresh = byId.get(item.id);
                if (!fresh) return;
                const checked = Boolean(fresh.checked);
                item.checked = checked;
                item.enabled = fresh.enabled;
                item.count = fresh.count;
                item.countLoading = fresh.countLoading;
                const entry = nav.find((node) => node.item === item);
                if (entry) entry.disabled = fresh.enabled === false;
                const row = rows[index];
                if (row.getAttribute("role") !== "menuitem") row.setAttribute("aria-checked", String(checked));
                if (marks[index]) marks[index].textContent = checked ? checkGlyph : "";
                if (counts[index]) syncCount(row, counts[index], fresh);
                row.setAttribute("aria-disabled", fresh.enabled === false ? "true" : "false");
                row.classList.toggle("is-disabled", fresh.enabled === false);
                if (typeof fresh.label === "string") row.querySelector(".pv-menu-label").textContent = fresh.label;
            });
            const tileById = new Map(model.sortGrid.map((item) => [item.id, item]));
            tileItems.forEach((item, index) => {
                const fresh = tileById.get(item.id);
                if (!fresh) return;
                const checked = Boolean(fresh.checked);
                item.checked = checked;
                item.enabled = fresh.enabled;
                const entry = nav.find((node) => node.item === item);
                if (entry) entry.disabled = fresh.enabled === false;
                const tile = tiles[index];
                tile.classList.toggle("is-selected", checked);
                tile.classList.toggle("is-disabled", fresh.enabled === false);
                tile.setAttribute("aria-checked", String(checked));
                tile.setAttribute("aria-disabled", fresh.enabled === false ? "true" : "false");
                if (typeof fresh.label === "string") tile.querySelector(".pv-menu-sort-label").textContent = fresh.label;
            });
        }

        function refreshModel() {
            if (!current) return;
            const next = readModel();
            if (next.mobile === mobile && signatureOf(next) === signature) {
                updateInPlace(next);
                reposition();
                return;
            }
            const focusId = nav[focused]?.item.id;
            const hadFocus = focused >= 0;
            build(next);
            reposition();
            if (hadFocus) focusInitial(focusId);
        }

        function select(id) {
            const handler = options.onSelect;
            if (options.keepOpen) {
                handler?.(id);
                if (current) refreshModel();
                return;
            }
            close("select");
            handler?.(id);
        }

        const initialModel = readModel();

        function resolveAnchorRect() {
            if (anchorElement) {
                if (!anchorElement.isConnected || anchorElement.hidden) return null;
                const r = anchorElement.getBoundingClientRect();
                if (r.width <= 0 || r.height <= 0) return null;
                const h = host.getBoundingClientRect();
                return { x: r.left - h.left, y: r.top - h.top, w: r.width, h: r.height };
            }
            return fixedRect;
        }

        const initialRect = resolveAnchorRect();
        if (requiresRect && !initialRect) {
            options.onClose?.("anchor");
            onOpenChange(false);
            return;
        }

        const root = el("div", { class: "pv-menu-layer" }, panel);
        host.append(shield, root);

        function position(rect) {
            const hostRect = host.getBoundingClientRect();
            const edge = mobile ? MOBILE_EDGE : EDGE;
            const maxH = Math.max(40, hostRect.height - edge * 2);
            panel.style.maxHeight = `${maxH}px`;
            const height = Math.min(panel.getBoundingClientRect().height, maxH);
            let x;
            let y;
            const maxW = Math.max(40, hostRect.width - edge * 2);
            panel.style.maxWidth = `${maxW}px`;
            if (rect) {
                panel.style.minWidth = mobile ? "" : `${rect.w}px`;
                // FILTER-08：弹层与入口左缘对齐，下方留 shell.glass.group.gap；下方不足翻到上方并保留同一间距。
                x = rect.x;
                y = rect.y + rect.h + anchorGap;
                if (y + height > hostRect.height - edge) y = rect.y - height - anchorGap;
            } else {
                panel.style.minWidth = "";
                // MENU-03：右键菜单左上角对齐指针。
                x = anchor.x;
                y = anchor.y;
            }
            const width = panel.getBoundingClientRect().width;
            x = Math.min(Math.max(edge, x), Math.max(edge, hostRect.width - width - edge));
            y = Math.min(Math.max(edge, y), Math.max(edge, hostRect.height - height - edge));
            panel.style.left = `${x}px`;
            panel.style.top = `${y}px`;
        }

        function reposition() {
            if (!current) return;
            const rect = resolveAnchorRect();
            if (requiresRect && !rect) {
                close("anchor");
                return;
            }
            position(rect);
        }

        build(initialModel);
        position(initialRect);

        const onKey = (event) => {
            const key = event.key;
            if (key === "ArrowDown" || key === "ArrowUp" || key === "ArrowLeft" || key === "ArrowRight") {
                event.preventDefault();
                event.stopPropagation();
                const entry = nav[focused];
                if (key === "ArrowDown") {
                    // 网格与列表是两个连续导航区：网格内向下直接进入首行，列表内继续逐行移动。
                    if (entry?.kind === "grid") {
                        const firstRow = nav.findIndex((node) => node.kind === "row" && !node.disabled);
                        if (firstRow >= 0) focusNav(firstRow);
                    } else {
                        step(1);
                    }
                } else if (key === "ArrowUp") {
                    const firstRow = nav.findIndex((node) => node.kind === "row" && !node.disabled);
                    if (entry?.kind === "row" && focused === firstRow) {
                        const grid = nav.filter((node) => node.kind === "grid" && !node.disabled);
                        const target = grid.find((node) => node.item.checked) ?? grid[grid.length - 1];
                        if (target) focusNav(nav.indexOf(target));
                    } else if (entry?.kind !== "grid") {
                        step(-1);
                    }
                } else if (entry?.kind === "grid") {
                    const grid = nav.filter((node) => node.kind === "grid");
                    const next = grid.indexOf(entry) + (key === "ArrowRight" ? 1 : -1);
                    if (next >= 0 && next < grid.length) focusNav(nav.indexOf(grid[next]));
                }
                return;
            }
            if (key === "Home") { focused = -1; step(1); }
            else if (key === "End") { focused = 0; step(-1); }
            else if (key === "Enter" || key === " ") {
                const entry = nav[focused];
                if (!entry || entry.disabled) return;
                select(entry.item.id);
            } else if (key === "Escape") close("escape");
            else if (key === "Tab") close("dismiss");
            else return;
            event.preventDefault();
            event.stopPropagation();
        };
        // MENU-03：点外部只关闭菜单，不穿透到底层照片。
        const swallow = (event) => {
            event.preventDefault();
            event.stopPropagation();
            if (event.type === "pointerdown") close("outside");
        };
        shield.addEventListener("pointerdown", swallow);
        shield.addEventListener("contextmenu", swallow);
        shield.addEventListener("wheel", swallow, { passive: false });
        window.addEventListener("keydown", onKey, true);
        const onBlur = () => close("blur");
        window.addEventListener("blur", onBlur);
        const onResize = () => close("resize");
        window.addEventListener("resize", onResize);

        current = {
            root,
            shield,
            options,
            refresh: refreshModel,
            cleanup() {
                window.removeEventListener("keydown", onKey, true);
                window.removeEventListener("blur", onBlur);
                window.removeEventListener("resize", onResize);
            },
        };
        onOpenChange(true);
        if (options.focusFirst !== false) focusInitial();
        else list.focus?.({ preventScroll: true });
    }

    return {
        open,
        close,
        refresh() {
            current?.refresh();
        },
        get isOpen() {
            return current !== null;
        },
    };
}
