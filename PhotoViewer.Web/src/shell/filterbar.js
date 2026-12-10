import { el, place, setText, touches } from "./dom.js";
import { codepoint, icon } from "./icons.js";
import {
    SORT_KEYS,
    SORT_ORDERS,
    RATING_FILTERS,
    DESKTOP_RATING_QUICK_FILTERS,
    DESKTOP_RATING_MULTI_FILTERS,
    activeQuickRatingFilter,
    findQuickRatingFilter,
    ratingFilterCount,
    ratingFilterLabel,
} from "../core/filter.js";
import { formatPlural, formatString, getString } from "../strings.g.js";

const MENU_GROUPS = [
    { kind: "sort", label: getString("filter.title.sort"), options: SORT_KEYS, selected: (state) => [state.sortKey] },
    { kind: "order", label: getString("filter.title.order"), options: SORT_ORDERS, selected: (state) => [state.sortOrder] },
    { kind: "rating", label: getString("filter.title.rating"), options: RATING_FILTERS, selected: (state) => state.ratingFilters },
];

const RATING_LABELS = new Map(RATING_FILTERS.map((entry) => [entry.value, entry.label]));

function ratingCountItem(state, id) {
    // FILTER-04：「全部」计数立即可用，其余条件（含快捷项）在星级就绪前显示流光占位。
    if (id === "all") {
        return { count: ratingFilterCount(state.ratingCounts, id), countLoading: false };
    }
    if (state.ratingsReady) {
        return { count: ratingFilterCount(state.ratingCounts, id), countLoading: false };
    }
    return { count: null, countLoading: true };
}

function flatRatingItems(state) {
    return RATING_FILTERS.map((option) => ({
        id: option.value,
        group: "rating",
        label: option.label,
        type: "check",
        checked: state.ratingFilters.includes(option.value),
        icon: option.icon,
        ...ratingCountItem(state, option.value),
    }));
}

function desktopRatingItems(state) {
    const active = activeQuickRatingFilter(state.ratingFilters);
    const quick = DESKTOP_RATING_QUICK_FILTERS.map((option) => ({
        id: option.id,
        group: "rating",
        label: option.label,
        type: "radio",
        checked: active?.id === option.id,
        icon: option.icon,
        ...ratingCountItem(state, option.id),
    }));
    const multi = DESKTOP_RATING_MULTI_FILTERS.map((option) => ({
        id: option.value,
        group: "rating",
        label: option.label,
        type: "check",
        checked: state.ratingFilters.includes(option.value),
        icon: option.icon,
        ...ratingCountItem(state, option.value),
    }));
    return [...quick, { type: "separator" }, ...multi];
}

function ratingItems(state) {
    return state.layout?.form === "wide" ? desktopRatingItems(state) : flatRatingItems(state);
}

// FILTER-08：手机筛选菜单顶部 3 列排序网格（图标上、文字下、当前项选中）。
function sortGridItems(state) {
    return SORT_KEYS.map((option) => ({
        id: option.value,
        label: option.label,
        icon: option.icon,
        checked: state.sortKey === option.value,
    }));
}

// FILTER-08：手机筛选菜单为 9 项扁平星级 + 分隔线 + 2 项排序方向，不设桌面快捷区。
function mobileMenuItems(state) {
    const order = SORT_ORDERS.map((option) => ({
        id: option.value,
        group: "order",
        label: option.label,
        type: "radio",
        checked: state.sortOrder === option.value,
        icon: option.icon,
    }));
    return [...flatRatingItems(state), { type: "separator" }, ...order];
}

// FILTER-08：仅单一非「全部」星级条件有专属图标，多选保留入口图标。
function activeRatingFilterOf(filters) {
    const list = Array.isArray(filters) ? filters : [filters];
    if (list.length !== 1 || list[0] === "all") return null;
    return RATING_FILTERS.find((option) => option.value === list[0]) ?? null;
}

function menuItemsFor(state, group) {
    if (group.kind === "rating") return ratingItems(state);
    const selected = new Set(group.selected(state));
    return group.options.map((option) => ({
        id: option.value,
        group: group.kind,
        label: option.label,
        type: "radio",
        checked: selected.has(option.value),
        icon: option.icon,
    }));
}

function ratingConditionText(state) {
    const separator = getString("filter.multiSeparator");
    return state.ratingFilters.map((value) => RATING_LABELS.get(value) ?? value).join(separator);
}

function photoCountText(count) {
    return formatPlural("format.photoCount", count);
}

function quickOrBaseId(id) {
    return Boolean(findQuickRatingFilter(id)) || RATING_FILTERS.some((option) => option.value === id);
}

function menuGroupOf(id) {
    if (quickOrBaseId(id)) return "rating";
    if (SORT_KEYS.some((option) => option.value === id)) return "sort";
    if (SORT_ORDERS.some((option) => option.value === id)) return "order";
    return null;
}

function mainMenuItems(app) {
    const items = [];
    let group = null;
    for (const item of app.menuModel()) {
        if (group !== null && item.group !== group) items.push({ type: "separator" });
        group = item.group;
        items.push(item);
    }
    return items;
}

export function mountFilterBar(host, ctx) {
    const { app, menu, t } = ctx;

    const segmentButtons = MENU_GROUPS.map((group) => {
        const text = el("span", { class: "pv-popup-label" });
        const count = group.kind === "rating" ? el("span", { class: "pv-popup-count", "aria-hidden": "true" }) : null;
        const chevron = icon("common.chevronDown", "pv-popup-chevron");
        const button = el("button", {
            class: "pv-popup is-segment pv-glass",
            type: "button",
            "aria-haspopup": "menu",
            "aria-expanded": "false",
            "aria-label": group.label,
        }, text, count, chevron);
        button.dataset.group = group.kind;
        button.addEventListener("click", () => openSegmentMenu(group, button));
        return { group, button, text, count };
    });

    const entryLabel = el("span", { class: "pv-filter-label" });
    const entryCount = el("span", { class: "pv-filter-count", "aria-hidden": "true" });
    const entryStack = el("span", { class: "pv-filter-stack" }, entryLabel, entryCount);
    const entryChevron = icon("common.chevronDown", "pv-filter-chevron");
    const entryGlyph = icon("filter.entry", "pv-filter-glyph");
    const entry = el("button", {
        class: "pv-filter-entry",
        type: "button",
        "aria-haspopup": "menu",
        "aria-expanded": "false",
        "aria-label": getString("filter.title.filter"),
    }, entryGlyph, entryStack, entryChevron);
    const more = el("button", {
        class: "pv-filter-more",
        type: "button",
        "aria-haspopup": "menu",
        "aria-expanded": "false",
        "aria-label": getString("filter.title.more"),
    }, icon("filter.more", "pv-filter-glyph"));
    const capsule = el("div", { class: "pv-filter-capsule pv-glass" });

    const toggle = app.capabilities.similarity
        ? el("button", {
            class: "pv-filter-toggle pv-glass",
            type: "button",
            role: "switch",
            "aria-checked": "false",
            "aria-label": getString("menu.similarity"),
            "data-tooltip": getString("similarity.toggleTooltip"),
        }, el("span", { class: "pv-filter-toggle-label" }, getString("menu.similarity")))
        : null;
    if (toggle) {
        toggle.addEventListener("click", () => {
            app.setSimilarityExpanded(!app.settings.similarityPanelExpanded);
        });
    }

    host.append(capsule, entry, more, ...segmentButtons.map((item) => item.button));
    if (toggle) host.append(toggle);

    entry.addEventListener("click", () => openFilterMenu(entry));
    entry.addEventListener("keydown", (event) => {
        if (event.key !== "ArrowDown") return;
        event.preventDefault();
        event.stopPropagation();
        openFilterMenu(entry);
    });
    more.addEventListener("click", () => openMoreMenu(more));

    function collapse() {
        entry.setAttribute("aria-expanded", "false");
        more.setAttribute("aria-expanded", "false");
        for (const item of segmentButtons) item.button.setAttribute("aria-expanded", "false");
    }

    function openSegmentMenu(group, button) {
        const filter = app.state.layout.filter;
        if (!filter?.controls?.[group.kind]) return;
        app.setDropdownOpen(true);
        button.setAttribute("aria-expanded", "true");
        menu.open([], { rect: filter.controls[group.kind], element: button }, {
            style: "dropdown",
            label: group.label,
            returnFocus: button,
            keepOpen: true,
            items: () => menuItemsFor(app.state, group),
            onSelect: (id) => {
                applyChoice(group.kind, id);
            },
            onClose: () => {
                collapse();
                app.setDropdownOpen(false);
            },
        });
    }

    // FILTER-08：宽形态菜单按排序 / 方向 / 星级分组；手机形态换成 3 列排序网格 + 扁平星级 + 方向。
    function filterMenuModel() {
        const state = app.state;
        if (state.layout?.form === "phone") {
            return { mobile: true, items: mobileMenuItems(state), sortGrid: sortGridItems(state) };
        }
        const items = [];
        MENU_GROUPS.forEach((group, index) => {
            if (index > 0) items.push({ type: "separator" });
            items.push(...menuItemsFor(state, group));
        });
        return { mobile: false, items, sortGrid: null };
    }

    function openFilterMenu(button) {
        const filter = app.state.layout.filter;
        if (!filter?.entry) return;
        app.setDropdownOpen(true);
        button.setAttribute("aria-expanded", "true");
        const model = filterMenuModel();
        menu.open(model.items, { rect: filter.entry, element: button }, {
            style: "dropdown",
            mobile: model.mobile,
            sortGrid: model.sortGrid,
            label: getString("filter.title.filter"),
            returnFocus: button,
            keepOpen: true,
            items: () => filterMenuModel().items,
            getModel: filterMenuModel,
            onSelect: (id) => {
                const kind = menuGroupOf(id);
                if (kind) applyChoice(kind, id);
            },
            onClose: () => {
                collapse();
                app.setDropdownOpen(false);
            },
        });
    }

    function openMoreMenu(button) {
        const filter = app.state.layout.filter;
        if (!filter?.more) return;
        button.setAttribute("aria-expanded", "true");
        app.setDropdownOpen(true);
        menu.open(mainMenuItems(app), { rect: filter.more, element: button }, {
            label: getString("filter.title.more"),
            mobile: app.state.layout?.form === "phone",
            returnFocus: button,
            onSelect: (id) => app.runMenu(id),
            onClose: () => {
                collapse();
                app.setDropdownOpen(false);
            },
        });
    }

    function applyChoice(kind, value) {
        const state = app.state;
        if (kind === "sort") app.setSort(value, state.sortOrder);
        else if (kind === "order") app.setSort(state.sortKey, value);
        else if (state.layout?.form === "wide" && findQuickRatingFilter(value)) app.applyRatingQuickFilter(value);
        else app.toggleRatingFilter(value);
    }

    // FILTER-07：形态切换隐藏原获焦控件时移出焦点，不把焦点留在 hidden 元素上。
    function releaseHiddenFocus() {
        const active = document.activeElement;
        if (active && active !== document.body && host.contains(active) && active.closest("[hidden]")) {
            active.blur();
        }
    }

    function placeControls(state) {
        const layout = state.layout;
        const filter = layout.filter;
        const phone = layout.form === "phone";
        const portrait = filter?.kind === "portrait";
        const composite = filter?.kind === "composite";
        const segments = filter?.kind === "segments";
        const capsuleMode = filter?.kind === "capsule";

        host.classList.toggle("is-row", !phone && layout.layoutMode === "row");
        host.classList.toggle("is-portrait", Boolean(portrait));
        host.classList.toggle("is-composite", Boolean(composite));

        if (!filter) {
            capsule.hidden = true;
            entry.hidden = true;
            more.hidden = true;
            for (const item of segmentButtons) item.button.hidden = true;
            if (toggle) toggle.hidden = true;
            releaseHiddenFocus();
            return;
        }

        const hasCapsule = Boolean(filter.composite) && !portrait;
        capsule.hidden = !hasCapsule;
        if (hasCapsule) place(capsule, filter.composite);

        for (const item of segmentButtons) {
            item.button.hidden = !segments;
            if (segments) place(item.button, filter.controls[item.group.kind]);
        }

        // FILTER-07：宽形态单胶囊与手机入口的差异只在字形/文字与自身材质，命中区同为一个控件。
        entry.hidden = !(capsuleMode || composite || portrait);
        entry.classList.toggle("is-icon", phone);
        entry.classList.toggle("is-capsule", capsuleMode);
        entry.classList.toggle("pv-glass", portrait);
        if (!entry.hidden) place(entry, filter.entry);
        more.hidden = !(composite || portrait);
        more.classList.toggle("pv-glass", portrait);
        if (!more.hidden) place(more, filter.more);

        if (toggle) {
            toggle.hidden = !filter.toggle;
            if (filter.toggle) place(toggle, filter.toggle);
        }
        releaseHiddenFocus();
    }

    function renderToggle() {
        if (!toggle) return;
        toggle.setAttribute("aria-checked", String(Boolean(app.settings.similarityPanelExpanded)));
    }

    // FILTER-08：手机形态有激活星级条件时入口切成强调蓝玻璃并换用对应筛选图标。
    let lastEntryGlyph = "filter.entry";
    function renderEntryState(state) {
        const phone = state.layout?.form === "phone";
        const filters = Array.isArray(state.ratingFilters) ? state.ratingFilters : [state.ratingFilters];
        const filtered = !(filters.length === 1 && filters[0] === "all");
        const active = activeRatingFilterOf(filters);
        entry.classList.toggle("is-filter-active", phone && filtered);
        const glyph = phone ? active?.icon ?? "filter.entry" : "filter.entry";
        if (glyph === lastEntryGlyph) return;
        lastEntryGlyph = glyph;
        entryGlyph.firstElementChild.textContent = codepoint(glyph);
    }

    function renderEntryLabels(state) {
        const phone = state.layout?.form === "phone";
        if (!phone) {
            const label = ratingFilterLabel(state.ratingFilters);
            const count = photoCountText(state.count);
            setText(entryLabel, label);
            setText(entryCount, count);
            entry.setAttribute("aria-label", formatString("filter.entryAria", {
                condition: ratingConditionText(state),
                count,
            }));
            return;
        }
        setText(entryLabel, "");
        setText(entryCount, "");
        entry.setAttribute("aria-label", getString("filter.title.filter"));
    }

    function renderSegmentLabels(state) {
        for (const item of segmentButtons) {
            if (item.group.kind === "rating") {
                const label = ratingFilterLabel(state.ratingFilters);
                setText(item.text, label);
                if (item.count) setText(item.count, photoCountText(state.count));
                item.button.setAttribute("aria-label", formatString("filter.ratingAria", {
                    condition: ratingConditionText(state),
                    count: photoCountText(state.count),
                }));
                continue;
            }
            const selected = item.group.selected(state);
            const labels = item.group.options
                .filter((option) => selected.includes(option.value))
                .map((option) => option.label);
            const label = labels.length > 1 ? getString("filter.multiSelect") : labels[0] ?? "";
            setText(item.text, label);
            item.button.setAttribute("aria-label", formatString("filter.sectionAria", {
                title: item.group.label,
                value: labels.join(getString("filter.multiSeparator")),
            }));
        }
    }

    return {
        update(state, regions) {
            if (touches(regions, "layout", "list", "settings", "similarity", "panes", "window")) {
                placeControls(state);
                renderEntryState(state);
                renderEntryLabels(state);
                renderSegmentLabels(state);
                renderToggle();
                // FILTER-08：菜单保持展开时，入口移动/隐藏/移除按平台能力就地重定位或关闭。
                if (menu.isOpen) menu.refresh();
            }
        },
    };
}
