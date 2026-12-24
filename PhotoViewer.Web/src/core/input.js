/**
 * 输入映射：浏览器事件描述 → 规范手势 → 命令，含重复闸门、焦点抑制、滚轮精度分流与触屏手势识别。
 *
 * 规范手势字符串（同 core/settings.js 顶部注释）：修饰键按 Ctrl/Alt/Shift/Meta 顺序以 "+"
 * 连接，主键取 KeyboardEvent.code（"ArrowLeft"、"Digit0"、"Equal"、"Numpad0" 等）或鼠标动作
 * （"WheelUp"、"WheelDown"、"MiddleClick"），例："Ctrl+KeyN"、"Ctrl+WheelUp"。
 *
 * 公开 API：gestureFromKey / gestureFromMouse / WheelInterpreter / CommandMap / isRepeatable /
 * KeyDispatcher / gestureText / tooltipText / SwipeRecognizer / TrackpadSwipeRecognizer /
 * LongPressRecognizer / PhotoGesture。
 */
import { formatString, getString } from "../strings.g.js";

const MODIFIER_ORDER = ["ctrl", "alt", "shift", "meta"];
const MODIFIER_LABELS = { ctrl: "Ctrl", alt: "Alt", shift: "Shift", meta: "Meta" };

const MODIFIER_CODES = new Set([
    "ControlLeft", "ControlRight",
    "AltLeft", "AltRight",
    "ShiftLeft", "ShiftRight",
    "MetaLeft", "MetaRight",
    "CapsLock", "NumLock", "ScrollLock",
    "Fn", "FnLock", "Hyper", "Super", "Symbol", "OS",
]);

const NON_KEY_CODES = new Set(["Unidentified", "Dead", "Process", "Compose"]);

// SETTINGS-11：平台键位等价，小键盘加减与主键区 +/− 是同一手势。
const KEY_ALIASES = Object.freeze({
    NumpadAdd: "Equal",
    NumpadSubtract: "Minus",
});

const KEY_LABELS = Object.freeze({
    ArrowLeft: "←",
    ArrowRight: "→",
    ArrowUp: "↑",
    ArrowDown: "↓",
    Equal: "+",
    Minus: "−",
    Backquote: "`",
    Escape: "Esc",
    Tab: "Tab",
    Delete: "Delete",
    Insert: "Insert",
    Home: "Home",
    End: "End",
    PageUp: "PageUp",
    PageDown: "PageDown",
    Comma: ",",
    Period: ".",
    Slash: "/",
    Semicolon: ";",
    Quote: "'",
    BracketLeft: "[",
    BracketRight: "]",
    Backslash: "\\",
});

const LOCALIZED_KEY_TOKENS = Object.freeze({
    Space: "input.key.space",
    Enter: "input.key.enter",
    Backspace: "input.key.backspace",
    WheelUp: "input.mouse.wheelUp",
    WheelDown: "input.mouse.wheelDown",
    MiddleClick: "input.mouse.middle",
});

const NUMPAD_SYMBOLS = Object.freeze({
    NumpadAdd: "+",
    NumpadSubtract: "−",
    NumpadMultiply: "*",
    NumpadDivide: "/",
    NumpadDecimal: ".",
});

const KEY_LETTER = /^Key([A-Z])$/;
const KEY_DIGIT = /^Digit([0-9])$/;
const KEY_NUMPAD = /^Numpad([0-9])$/;
const KEY_FUNCTION = /^F([0-9]{1,2})$/;

export const WHEEL_PIXEL_NOTCH = 120;
export const WHEEL_LINE_NOTCH = 3;
export const WHEEL_DISCRETE_MIN_DELTA = 100;
export const WHEEL_PINCH_SCALE = 0.01;
export const WHEEL_ACCUMULATOR_IDLE_MS = 250;

const REPEATABLE_COMMANDS = new Set(["Previous", "Next", "ZoomInPreset", "ZoomOutPreset"]);

function parseGesture(gesture) {
    if (typeof gesture !== "string" || gesture.length === 0) return null;
    const parts = gesture.split("+");
    const mods = { ctrl: false, alt: false, shift: false, meta: false };
    let index = 0;
    while (index < parts.length) {
        const name = MODIFIER_ORDER.find((item) => MODIFIER_LABELS[item] === parts[index]);
        if (!name) break;
        mods[name] = true;
        index++;
    }
    const key = parts.slice(index).join("+");
    if (!key) return null;
    return { mods, key };
}

function composeGesture(mods, key) {
    const parts = [];
    for (const name of MODIFIER_ORDER) if (mods[name]) parts.push(MODIFIER_LABELS[name]);
    parts.push(key);
    return parts.join("+");
}

function normalizeGesture(gesture) {
    const parsed = parseGesture(gesture);
    if (!parsed) return null;
    const key = KEY_ALIASES[parsed.key] ?? parsed.key;
    const mods = { ...parsed.mods };
    // SETTINGS-11：主键区 +/− 需要 Shift，与绑定表里的 Equal/Minus 视为同一手势。
    if (key === "Equal" || key === "Minus") mods.shift = false;
    return composeGesture(mods, key);
}

function modifiersFromEvent(desc, appleKeyboard) {
    let ctrl = Boolean(desc.ctrlKey);
    let meta = Boolean(desc.metaKey);
    // SETTINGS-08：使用苹果键盘时 ⌘ 视同 Ctrl、⌃ 视同 Meta，持久化的规范手势不变。
    if (appleKeyboard) [ctrl, meta] = [meta, ctrl];
    return { ctrl, alt: Boolean(desc.altKey), shift: Boolean(desc.shiftKey), meta };
}

export function gestureFromKey(desc, opts = {}) {
    if (!desc || typeof desc.code !== "string" || desc.code.length === 0) return null;
    if (MODIFIER_CODES.has(desc.code) || NON_KEY_CODES.has(desc.code)) return null;
    const key = KEY_ALIASES[desc.code] ?? desc.code;
    const mods = modifiersFromEvent(desc, Boolean(opts.appleKeyboard));
    if (key === "Equal" || key === "Minus") mods.shift = false;
    return composeGesture(mods, key);
}

export function gestureFromMouse(desc, opts = {}) {
    if (!desc || desc.button !== 1) return null;
    return composeGesture(modifiersFromEvent(desc, Boolean(opts.appleKeyboard)), "MiddleClick");
}

function keyLabel(key) {
    if (Object.hasOwn(LOCALIZED_KEY_TOKENS, key)) return getString(LOCALIZED_KEY_TOKENS[key]);
    if (key === "NumpadEnter") return formatString("input.key.numPad", { key: getString("input.key.enter") });
    if (Object.hasOwn(NUMPAD_SYMBOLS, key)) return formatString("input.key.numPad", { key: NUMPAD_SYMBOLS[key] });
    if (Object.hasOwn(KEY_LABELS, key)) return KEY_LABELS[key];
    let match = KEY_LETTER.exec(key);
    if (match) return match[1];
    match = KEY_DIGIT.exec(key);
    if (match) return match[1];
    match = KEY_NUMPAD.exec(key);
    if (match) return formatString("input.key.numPad", { key: match[1] });
    if (KEY_FUNCTION.test(key)) return key;
    return key;
}

export function gestureText(gesture, opts = {}) {
    const normalized = normalizeGesture(gesture);
    if (!normalized) return "";
    const { mods, key } = parseGesture(normalized);
    const label = keyLabel(key);
    if (opts.apple) {
        let prefix = "";
        if (mods.ctrl) prefix += "⌘";
        if (mods.alt) prefix += "⌥";
        if (mods.meta) prefix += "⌃";
        if (mods.shift) prefix += "⇧";
        return prefix + label;
    }
    const parts = [];
    if (mods.ctrl) parts.push("Ctrl");
    if (mods.alt) parts.push("Alt");
    if (mods.shift) parts.push("Shift");
    if (mods.meta) parts.push("Win");
    parts.push(label);
    return parts.join("+");
}

export function tooltipText(command, name, commandMap, opts = {}) {
    const bindings = commandMap ? commandMap.bindingsOf(command) : null;
    if (!bindings) return name;
    // TOOLBAR-04：格式「名称（主 / 次）」，空槽省略，主次相同只显示一次；与四端共享 CommandTooltipText 同源。
    const texts = [];
    for (const slot of ["primary", "secondary"]) {
        const text = gestureText(bindings[slot], opts);
        if (text && !texts.includes(text)) texts.push(text);
    }
    if (texts.length === 0) return name;
    return formatString("command.tooltipWithBindings", {
        name,
        bindings: texts.join(getString("command.bindingSeparator")),
    });
}

export class CommandMap {
    constructor(hotkeys = []) {
        this.hotkeys = [];
        this.setHotkeys(hotkeys);
    }

    setHotkeys(hotkeys = []) {
        this.hotkeys = Array.isArray(hotkeys) ? hotkeys.map((row) => ({ ...row })) : [];
    }

    // INPUT-01：按设置列表顺序取第一条命中，冲突不阻止派发。
    commandFor(gesture) {
        const wanted = normalizeGesture(gesture);
        if (!wanted) return null;
        for (const row of this.hotkeys) {
            if (normalizeGesture(row.primary) === wanted) return row.command;
            if (normalizeGesture(row.secondary) === wanted) return row.command;
        }
        return null;
    }

    bindingsOf(command) {
        const row = this.hotkeys.find((item) => item.command === command);
        if (!row) return null;
        return { primary: row.primary ?? null, secondary: row.secondary ?? null };
    }

    conflicts() {
        const slots = new Map();
        for (const row of this.hotkeys) {
            for (const slot of ["primary", "secondary"]) {
                const gesture = normalizeGesture(row[slot]);
                if (!gesture) continue;
                const list = slots.get(gesture) ?? [];
                list.push([row.command, slot]);
                slots.set(gesture, list);
            }
        }
        const result = [];
        for (const list of slots.values()) {
            if (list.length > 1) result.push(...list);
        }
        return result;
    }
}

export function isRepeatable(command) {
    return REPEATABLE_COMMANDS.has(command);
}

export class KeyDispatcher {
    constructor({ commandMap, isSuppressed = () => false } = {}) {
        this.commandMap = commandMap ?? null;
        this.suppressed = isSuppressed;
        this.held = new Set();
    }

    isSuppressed() {
        return typeof this.suppressed === "function" ? Boolean(this.suppressed()) : Boolean(this.suppressed);
    }

    keyDown(desc, opts = {}) {
        // INPUT-02：文本输入、录制与模态期间不派发，且不把按键标记为已处理。
        if (this.isSuppressed()) {
            this.held.clear();
            return { command: null, handled: false };
        }
        const gesture = gestureFromKey(desc, opts);
        if (!gesture) return { command: null, handled: false };
        const command = this.commandMap ? this.commandMap.commandFor(gesture) : null;
        // INPUT-11：未绑定按键原样放行。
        if (!command) {
            this.held.delete(gesture);
            return { command: null, handled: false };
        }
        if (desc.repeat) {
            // INPUT-05：失焦清空后不补发积压重复；不可重复命令按住只执行一次。
            if (!this.held.has(gesture)) return { command: null, handled: true };
            if (!isRepeatable(command)) return { command: null, handled: true };
            return { command, handled: true };
        }
        this.held.add(gesture);
        return { command, handled: true };
    }

    keyUp(desc, opts = {}) {
        const gesture = gestureFromKey(desc, opts);
        if (gesture) this.held.delete(gesture);
    }

    // INPUT-05：窗口失活、焦点切换、弹出菜单时清空按住状态。
    blur() {
        this.held.clear();
    }
}

export class WheelInterpreter {
    constructor(clock, opts = {}) {
        this.clock = clock;
        this.discreteDeltaThreshold = opts.discreteDeltaThreshold ?? WHEEL_DISCRETE_MIN_DELTA;
        this.pinchScale = opts.pinchScale ?? WHEEL_PINCH_SCALE;
        this.ctrlDown = false;
        this.pending = 0;
        this.lastFeedAt = null;
    }

    noteModifierKeys(state = {}) {
        this.ctrlDown = Boolean(state.ctrl);
    }

    notchesFor(desc, mode, dy, wheelDelta) {
        if (mode === 2) {
            if (dy === 0) return null;
            return { direction: dy < 0 ? -1 : 1, notches: 1 };
        }
        if (mode === 1) {
            if (dy === 0) return null;
            return { direction: dy < 0 ? -1 : 1, notches: Math.abs(dy) / WHEEL_LINE_NOTCH };
        }
        if (mode !== 0) return null;
        // INPUT-04@web：浏览器没有精确/离散标志；像素模式只有 wheelDeltaY 恰为 120 的整数倍
        // 且位移足够大时才当作鼠标滚轮（Chromium/Safari），其余按触控板精确滚动处理。
        if (!Number.isFinite(wheelDelta) || wheelDelta === 0) return null;
        if (!Number.isInteger(wheelDelta) || wheelDelta % WHEEL_PIXEL_NOTCH !== 0) return null;
        if (Math.abs(dy) < this.discreteDeltaThreshold) return null;
        const direction = dy < 0 ? -1 : dy > 0 ? 1 : wheelDelta > 0 ? -1 : 1;
        return { direction, notches: Math.abs(wheelDelta) / WHEEL_PIXEL_NOTCH };
    }

    feed(desc, opts = {}) {
        if (!desc) return null;
        const now = this.clock ? this.clock.now() : 0;
        if (this.lastFeedAt !== null && now - this.lastFeedAt > WHEEL_ACCUMULATOR_IDLE_MS) this.pending = 0;
        this.lastFeedAt = now;

        const dx = Number.isFinite(desc.deltaX) ? desc.deltaX : 0;
        const dy = Number.isFinite(desc.deltaY) ? desc.deltaY : 0;
        const mode = desc.deltaMode ?? 0;
        const step = this.notchesFor(desc, mode, dy, desc.wheelDeltaY);
        if (step) {
            if (this.pending !== 0 && Math.sign(this.pending) !== step.direction) this.pending = 0;
            this.pending += step.direction * step.notches;
            const steps = Math.floor(Math.abs(this.pending) + 1e-9);
            if (steps > 0) {
                this.pending -= step.direction * steps;
                if (Math.abs(this.pending) < 1e-9) this.pending = 0;
                const mods = modifiersFromEvent(desc, Boolean(opts.appleKeyboard));
                const gesture = composeGesture(mods, step.direction < 0 ? "WheelUp" : "WheelDown");
                return { kind: "discrete", gesture, steps };
            }
            // INPUT-04：离散事件先按格累积，凑满一格才派发，避免高频事件逐帧翻页。
            return null;
        }

        if (dx === 0 && dy === 0) return null;
        const result = { kind: "precise", dx, dy };
        // INPUT-04：物理修饰键按下时按绑定表执行；Chromium/Safari 把触控板捏合投递为 ctrl+wheel，
        // 物理 Ctrl 未按下时仍按捏合解释（INPUT-04@web）。
        if (desc.ctrlKey && !this.ctrlDown && dy !== 0) {
            result.pinch = Math.exp(-dy * this.pinchScale);
        } else if (dy !== 0) {
            const mods = modifiersFromEvent(desc, Boolean(opts.appleKeyboard));
            if (mods.ctrl || mods.alt || mods.shift || mods.meta) {
                result.gesture = composeGesture(mods, dy < 0 ? "WheelUp" : "WheelDown");
            }
        }
        return result;
    }
}

export class SwipeRecognizer {
    constructor(t) {
        this.threshold = t("image.swipe.threshold");
        this.dominance = t("image.swipe.dominance");
        this.pointers = new Set();
        this.active = null;
        this.cancelled = false;
    }

    start(id, x, y) {
        this.pointers.add(id);
        // INPUT-06：第二根手指加入即作废，双指起手不翻页。
        if (this.pointers.size > 1) {
            this.active = null;
            this.cancelled = true;
            return;
        }
        this.cancelled = false;
        this.active = { id, startX: x, startY: y, x, y };
    }

    move(id, x, y) {
        if (!this.active || this.active.id !== id) return;
        this.active.x = x;
        this.active.y = y;
    }

    end(id) {
        const gesture = this.active && this.active.id === id ? this.active : null;
        this.pointers.delete(id);
        if (gesture) this.active = null;

        let result = null;
        if (gesture && !this.cancelled) {
            const dx = gesture.x - gesture.startX;
            const dy = gesture.y - gesture.startY;
            const absX = Math.abs(dx);
            const absY = Math.abs(dy);
            // INPUT-06：同时支持横向（左/右）与纵向（上/下）轻扫，主轴需达到阈值且不低于另一轴的 dominance 倍。
            if (absX >= this.threshold && absX >= this.dominance * absY) {
                result = dx < 0 ? "next" : "previous";
            } else if (absY >= this.threshold && absY >= this.dominance * absX) {
                result = dy < 0 ? "next" : "previous";
            }
        }
        if (this.pointers.size === 0) this.cancelled = false;
        return result;
    }
}

/**
 * 适应态触控板双指轻扫翻页（INPUT-03/06，流式锁存口径与共享 TrackpadSwipeSession 一致）：
 * 累加精确滚动的内容位移，越过阈值触发一次并锁存，后续惯性事件不重复翻页；
 * 空闲超过 idleMs 后复位；非适应态清零并锁存，直到空闲后重新接收轻扫。
 */
export class TrackpadSwipeRecognizer {
    constructor(t, clock, opts = {}) {
        this.clock = clock;
        this.threshold = t("image.swipe.threshold");
        this.dominance = t("image.swipe.dominance");
        this.idleMs = opts.idleMs ?? WHEEL_ACCUMULATOR_IDLE_MS;
        this.totalX = 0;
        this.totalY = 0;
        this.lastAt = null;
        this.latched = false;
    }

    feed(dx, dy, isFit) {
        const now = this.clock ? this.clock.now() : 0;
        if (this.lastAt !== null && now - this.lastAt > this.idleMs) {
            this.totalX = 0;
            this.totalY = 0;
            this.latched = false;
        }
        this.lastAt = now;

        if (!isFit) {
            this.totalX = 0;
            this.totalY = 0;
            this.latched = true;
            return null;
        }
        if (this.latched) return null;

        this.totalX += dx;
        this.totalY += dy;
        const absX = Math.abs(this.totalX);
        const absY = Math.abs(this.totalY);
        let result = null;
        if (absX >= this.threshold && absX >= this.dominance * absY) {
            result = this.totalX < 0 ? "next" : "previous";
        } else if (absY >= this.threshold && absY >= this.dominance * absX) {
            result = this.totalY < 0 ? "next" : "previous";
        }
        if (result) {
            this.latched = true;
            this.totalX = 0;
            this.totalY = 0;
        }
        return result;
    }

    reset() {
        this.totalX = 0;
        this.totalY = 0;
        this.lastAt = null;
        this.latched = false;
    }
}

export class LongPressRecognizer {
    constructor(clock, { delay = 500, slop = 8 } = {}) {
        this.clock = clock;
        this.delay = delay;
        this.slop = slop;
        this.active = null;
    }

    start(x, y, onFire) {
        this.cancel();
        const entry = { x, y, fired: false, timer: null };
        entry.timer = this.clock.setTimeout(() => {
            entry.timer = null;
            entry.fired = true;
            if (onFire) onFire();
        }, this.delay);
        this.active = entry;
    }

    move(x, y) {
        if (!this.active || this.active.fired) return;
        const dx = x - this.active.x;
        const dy = y - this.active.y;
        // INPUT-07：起手后移动超过拖动阈值转为平移，不弹菜单。
        if (Math.hypot(dx, dy) > this.slop) this.cancel();
    }

    end() {
        if (!this.active) return false;
        const fired = this.active.fired;
        this.cancel();
        return fired;
    }

    cancel() {
        if (this.active && this.active.timer !== null) this.clock.clearTimeout(this.active.timer);
        this.active = null;
    }
}

/**
 * 主图指针手势状态机（INPUT-03/06、IMAGE-06）：
 * 单指/鼠标落在导航图上进入导航图拖动；任何第二根手指按下都取消导航图拖动并改为两指捏合，
 * 锚点取两指中点。鼠标只有平移与导航图拖动，触摸另有轻扫。
 * 只负责状态与几何，DOM 捕获、导航图命中与命令派发留在壳层。
 */
export class PhotoGesture {
    constructor({ tapSlop = 6 } = {}) {
        this.tapSlop = tapSlop;
        this.pointers = new Map();
        this.mode = "none";
        this.nav = null;
        this.pan = null;
        this.pinch = null;
        this.down = null;
        this.tap = true;
    }

    get pointerCount() {
        return this.pointers.size;
    }

    begin({ id, x, y, touch = false, zoomed = false, navigator = null }) {
        this.pointers.set(id, { x, y, touch });
        this.down = { x, y };
        this.tap = true;
        if (touch && this.pointers.size > 1) {
            const navigatorCanceled = this.nav !== null;
            this.nav = null;
            this.mode = "pinch";
            this.pan = null;
            this.pinch = this._geometry();
            this.tap = false;
            return { mode: "pinch", navigatorCanceled };
        }
        if (navigator) {
            this.mode = "navigator";
            this.nav = { pointerId: id, offsetU: navigator.offsetU, offsetV: navigator.offsetV };
            return { mode: "navigator" };
        }
        if (touch) {
            this.mode = zoomed ? "pan" : "swipe";
            this.pan = zoomed ? { x, y } : null;
            return { mode: this.mode };
        }
        this.mode = zoomed ? "pan" : "none";
        this.pan = zoomed ? { x, y } : null;
        return { mode: this.mode };
    }

    move({ id, x, y }) {
        const entry = this.pointers.get(id);
        if (!entry) return null;
        entry.x = x;
        entry.y = y;
        if (this.down && Math.hypot(x - this.down.x, y - this.down.y) > this.tapSlop) this.tap = false;
        if (this.mode === "pinch" && this.pointers.size >= 2) {
            const next = this._geometry();
            const previous = this.pinch;
            this.pinch = next;
            if (!next || !previous || !(previous.distance > 0) || !(next.distance > 0)) {
                return { mode: "pinch" };
            }
            return { mode: "pinch", ratio: next.distance / previous.distance, center: next.center };
        }
        if (this.mode === "navigator" && this.nav && this.nav.pointerId === id) {
            return { mode: "navigator", offsetU: this.nav.offsetU, offsetV: this.nav.offsetV };
        }
        if (this.mode === "pan" && this.pan) {
            const dx = x - this.pan.x;
            const dy = y - this.pan.y;
            this.pan = { x, y };
            return { mode: "pan", dx, dy };
        }
        return { mode: this.mode };
    }

    end(id) {
        return this._release(id, true);
    }

    cancel(id) {
        return this._release(id, false);
    }

    _release(id, allowTap) {
        const entry = this.pointers.get(id);
        if (!entry) return null;
        const mode = this.mode;
        this.pointers.delete(id);
        let navigatorEnded = false;
        if (this.nav && this.nav.pointerId === id) {
            this.nav = null;
            navigatorEnded = true;
        }
        let pinchEnded = false;
        if (mode === "pinch") {
            if (this.pointers.size < 2) {
                this.pinch = null;
                this.mode = "none";
                pinchEnded = true;
            }
            return { mode, touch: entry.touch, tap: false, navigatorEnded, pinchEnded, done: this.pointers.size === 0 };
        }
        // INPUT-07：轻点仅在单指起落、全程未超出容差时成立；导航图上的按压归拖动。
        const tap = allowTap && mode !== "navigator" && entry.touch && this.tap && this.pointers.size === 0;
        const done = this.pointers.size === 0;
        if (done) {
            this.mode = "none";
            this.pan = null;
        }
        return { mode, touch: entry.touch, tap, navigatorEnded, pinchEnded, done };
    }

    _geometry() {
        const points = [...this.pointers.values()];
        if (points.length < 2) return null;
        const [a, b] = points;
        return {
            distance: Math.hypot(a.x - b.x, a.y - b.y),
            center: { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 },
        };
    }
}
