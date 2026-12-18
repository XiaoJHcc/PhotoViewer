/**
 * 筛选入口几何（FILTER-07@web、FILTER-04）：桌面宽形态行布局为三枚独立 filter.row.height 高胶囊按钮
 * （排序 / 方向 / 星级+张数，按自然宽紧凑排布、间距取 shell.glass.group.gap），三枚与相似聚类开关放不下时回退同高单行胶囊；
 * 列布局恒为 filter.control.width × shell.glass.button.size 双行单胶囊。手机竖屏为筛选圆按钮 + 更多圆按钮，横屏为「筛选 / 更多」合体。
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
        segmentWidth = null,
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
    const rowHeight = t("filter.row.height");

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

    const capsuleWidth = t("filter.control.width");
    const rowToggleWidth = t("filter.toggle.width");
    const withToggle = showSimilarity && showFilmbar;
    // FILTER-07：行布局三枚按钮各按自然宽紧凑排布，按钮间只留组间距，不拉伸到等宽。
    const fallbackSegmentWidth = segmentWidth ?? t("filter.segment.preferredWidth");
    const widths = Array.isArray(segmentWidths) && segmentWidths.length === 3
        ? segmentWidths.map((value) => Math.max(0, Number(value) || 0))
        : [fallbackSegmentWidth, fallbackSegmentWidth, fallbackSegmentWidth];
    // FILTER-07：首控件顶部让位只有 macOS 取标题栏让位；浏览器从窗口/安全区顶边加一份外边距起排。
    const inset = profile === "mac" ? t("shell.filter.leadingInset") : safe.top + margin;

    if (mode === "col") {
        // FILTER-07：宽形态列布局恒为 filter.control.width × shell.glass.button.size 单胶囊，内排双行条件/张数与右侧下拉尖。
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

    const toggleRun = withToggle ? gap + rowToggleWidth : 0;
    const contentLeft = safe.left;
    const contentWidth = Math.max(0, width - safe.left - safe.right);
    const buttonsWidth = widths[0] + widths[1] + widths[2] + gap * 2;
    // FILTER-07：三枚按钮与开关放不下时回退为单行胶囊，宽度取星级按钮的自然内容宽。
    const fits = buttonsWidth + toggleRun <= contentWidth - margin * 2;
    const controlWidth = fits ? buttonsWidth : widths[2];
    const start = contentLeft + Math.max(margin, (contentWidth - controlWidth - toggleRun) / 2);
    const y = safe.top + margin;
    const control = { x: start, y, w: controlWidth, h: rowHeight };
    const controls = {};
    if (fits) {
        let cursor = start;
        for (const [index, name] of ["sort", "order", "rating"].entries()) {
            controls[name] = { x: cursor, y, w: widths[index], h: rowHeight };
            cursor += widths[index] + gap;
        }
    }
    const toggle = withToggle
        ? { x: start + controlWidth + gap, y, w: rowToggleWidth, h: rowHeight }
        : null;
    return {
        form: "wide",
        orientation: null,
        axis: "row",
        kind: fits ? "segments" : "capsule",
        leadingInset: y,
        composite: fits ? null : control,
        control,
        controls,
        entry: fits ? null : control,
        more: null,
        toggle,
        segments: [],
        bar: { x: 0, y: safe.top, w: width, h: rowHeight + margin },
    };
}

export function filterBarHeight(t) {
    // FILTER-07：行布局筛选带只取顶部外边距与按钮高度；底部间距由胶片带顶部留白提供。
    return t("filter.row.height") + t("filter.margin");
}
