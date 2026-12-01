/**
 * 筛选入口几何（FILTER-07@web、FILTER-04）：宽形态为一个玻璃胶囊内的三段合体（排序 / 方向 / 星级各一段），
 * 三段放不下时回退同一胶囊内的单按钮；手机竖屏为筛选圆按钮 + 更多圆按钮，横屏为「筛选 / 更多」88 合体。
 * 宽形态行布局三段 1:1:1（每段建议宽 120），列布局恒为 96×44 双行单胶囊；手机形态为圆按钮/88 合体。
 * AI 版相似聚类开关独立。筛选计数显示在入口内，不单独占几何节点。所有矩形为窗口坐标；筛选层是全窗图层。
 */

export function filterGeometry(spec, t) {
    const {
        form,
        orientation,
        mode,
        width,
        safe,
        profile = "web",
        segmentWidth = t("filter.segment.preferredWidth"),
        segmentWidths = null,
        showSimilarity = true,
        showFilmbar = true,
        fileContentWidth = t("shell.filebar.content.width"),
        topRowY = 0,
        topRowX = 0,
        topRowRight = width,
        landscapeX = 0,
        landscapeTop = 0,
    } = spec;
    const button = t("shell.glass.button.size");
    const margin = t("filter.margin");
    const gap = t("shell.glass.group.gap");

    if (form === "phone" && orientation === "portrait") {
        const entry = { x: topRowX, y: topRowY, w: button, h: button };
        const more = { x: topRowRight - button, y: topRowY, w: button, h: button };
        return {
            form,
            orientation,
            axis: "row",
            kind: "portrait",
            entry,
            more,
            composite: null,
            toggle: null,
            segments: [
                { kind: "filter", frame: entry },
                { kind: "more", frame: more },
            ],
            bar: { x: 0, y: 0, w: width, h: topRowY + button },
        };
    }

    if (form === "phone" && orientation === "landscape") {
        const total = button * 2;
        const x = landscapeX;
        const y = landscapeTop;
        const entry = { x, y, w: button, h: button };
        const more = { x: x + button, y, w: button, h: button };
        const composite = { x, y, w: total, h: button };
        return {
            form,
            orientation,
            axis: "col",
            kind: "composite",
            entry,
            more,
            composite,
            toggle: null,
            segments: [
                { kind: "filter", frame: entry },
                { kind: "more", frame: more },
            ],
            bar: { x, y, w: total, h: button },
        };
    }

    const capsuleWidth = t("film.card.width");
    const rowToggleWidth = t("filter.toggle.width");
    const withToggle = showSimilarity && showFilmbar;
    // FILTER-07：行布局三段严格 1:1:1；总宽取建议宽合计、各段内容需求之和、最长段需求 × 3 的最大值，
    // 再三等分，任一段内容超宽时其余两段同步加宽。
    const widths = Array.isArray(segmentWidths) && segmentWidths.length === 3
        ? segmentWidths
        : [segmentWidth, segmentWidth, segmentWidth];
    const sum = widths.reduce((total, value) => total + value, 0);
    const segmentedWidth = Math.max(
        t("filter.segment.preferredWidth") * 3,
        sum,
        Math.max(...widths) * 3,
    );
    const base = Math.floor(segmentedWidth / 3);
    const segmentWidthsFixed = [base, base, segmentedWidth - base * 2];
    // FILTER-07：首控件顶部让位只有 macOS 取标题栏让位；浏览器从窗口/安全区顶边加一份外边距起排。
    const inset = profile === "mac" ? t("shell.filter.leadingInset") : safe.top + margin;

    if (mode === "col") {
        // FILTER-07：宽形态列布局恒为 96×44 单胶囊，内排双行条件/张数与右侧下拉尖。
        const x = (fileContentWidth - capsuleWidth) / 2;
        const composite = { x, y: inset, w: capsuleWidth, h: button };
        const toggle = withToggle
            ? { x, y: inset + button + gap, w: capsuleWidth, h: button }
            : null;
        const barHeight = inset + button + (withToggle ? gap + button : 0) + margin;
        return {
            form: "wide",
            orientation: null,
            axis: "col",
            kind: "capsule",
            leadingInset: inset,
            composite,
            control: composite,
            controls: {},
            entry: composite,
            more: null,
            toggle,
            segments: [],
            bar: { x: 0, y: 0, w: fileContentWidth, h: barHeight },
        };
    }

    const rowHeight = button + margin * 2;
    const toggleRun = withToggle ? gap + rowToggleWidth : 0;
    const contentLeft = safe.left;
    const contentWidth = Math.max(0, width - safe.left - safe.right);
    // FILTER-07：整组含相似开关超出安全内容区时回退 96 单胶囊。
    const fits = segmentedWidth + toggleRun <= contentWidth - margin * 2;
    const controlWidth = fits ? segmentedWidth : capsuleWidth;
    const start = contentLeft + Math.max(margin, (contentWidth - controlWidth - toggleRun) / 2);
    const y = safe.top + margin;
    const control = { x: start, y, w: controlWidth, h: button };
    const controls = {};
    if (fits) {
        let cursor = start;
        for (const [index, name] of ["sort", "order", "rating"].entries()) {
            controls[name] = { x: cursor, y, w: segmentWidthsFixed[index], h: button };
            cursor += segmentWidthsFixed[index];
        }
    }
    const toggle = withToggle
        ? { x: start + controlWidth + gap, y, w: rowToggleWidth, h: button }
        : null;
    return {
        form: "wide",
        orientation: null,
        axis: "row",
        kind: fits ? "segments" : "capsule",
        leadingInset: y,
        composite: control,
        control,
        controls,
        entry: fits ? null : control,
        more: null,
        toggle,
        segments: [],
        bar: { x: 0, y: safe.top, w: width, h: rowHeight },
    };
}

export function filterBarHeight(t) {
    return t("shell.glass.button.size") + t("filter.margin") * 2;
}
