/**
 * 文件列表：格式与同名合并（OPEN-02、PRIN-06）→ 星级筛选（FILTER-03）→ 排序（FILTER-02），
 * 附带暂留（FILM-06）、锚点翻页（FILTER-05）与首图回退（OPEN-04）。
 * 星级投影与组级冲突口径集中在 rating.js（RATING-01/05）。
 * 所有变更方法返回 cards 是否变化；version 在 cards 变化时 +1。
 * 星级条件张数（FILTER-04）按当前同名合并后的分组单遍统计，与筛选结果无关。
 */
import { hasRatingConflict, matchesRatingFilter, matchesRatingFilters } from "./rating.js";
import { getString } from "../strings.g.js";

export const RATING_FILTERS = Object.freeze([
    { value: "all", label: getString("filter.rating.all"), icon: "filter.all" },
    { value: "none", label: getString("filter.rating.none"), icon: "filter.unrated" },
    { value: "1", label: getString("filter.rating.one"), icon: "filter.rating1" },
    { value: "2", label: getString("filter.rating.two"), icon: "filter.rating2" },
    { value: "3", label: getString("filter.rating.three"), icon: "filter.rating3" },
    { value: "4", label: getString("filter.rating.four"), icon: "filter.rating4" },
    { value: "5", label: getString("filter.rating.five"), icon: "filter.rating5" },
    { value: "rejected", label: getString("filter.rating.rejected"), icon: "filter.rejected" },
    { value: "conflict", label: getString("filter.rating.conflict"), icon: "filter.conflict" },
]);

// FILTER-03：桌面端星级快捷区（组内互斥）；移动端与兼容路径仍使用上面的 9 项扁平条件。
export const DESKTOP_RATING_QUICK_FILTERS = Object.freeze([
    { id: "all", label: getString("filter.rating.all"), icon: "filter.all", targets: [] },
    { id: "gte1", label: getString("filter.rating.gte1"), icon: "filter.rating1", targets: ["1", "2", "3", "4", "5"] },
    { id: "gte2", label: getString("filter.rating.gte2"), icon: "filter.rating2", targets: ["2", "3", "4", "5"] },
    { id: "gte3", label: getString("filter.rating.gte3"), icon: "filter.rating3", targets: ["3", "4", "5"] },
    { id: "gte4", label: getString("filter.rating.gte4"), icon: "filter.rating4", targets: ["4", "5"] },
]);

export const DESKTOP_RATING_MULTI_FILTERS = Object.freeze(
    RATING_FILTERS.filter((entry) => entry.value !== "all"),
);

/** FILTER-03：按 id 查找桌面快捷项；非快捷项返回 null。 */
export function findQuickRatingFilter(id) {
    return DESKTOP_RATING_QUICK_FILTERS.find((entry) => entry.id === id) ?? null;
}

/** FILTER-03：当前已选条件恰好匹配的快捷预设；不匹配任意快捷语义时返回 null。 */
export function activeQuickRatingFilter(filters) {
    const list = Array.isArray(filters) ? filters : [filters];
    if (list.length === 1 && list[0] === "all") return findQuickRatingFilter("all");
    for (const quick of DESKTOP_RATING_QUICK_FILTERS) {
        if (quick.id === "all") continue;
        if (list.length === quick.targets.length && quick.targets.every((value) => list.includes(value))) {
            return quick;
        }
    }
    return null;
}

/** FILTER-04：入口条件文案；匹配快捷预设显示预设名，单选显示条件名，其余多选显示「多选」。 */
export function ratingFilterLabel(filters) {
    const quick = activeQuickRatingFilter(filters);
    if (quick) return quick.label;
    const list = Array.isArray(filters) ? filters : [filters];
    if (list.length === 1) {
        return RATING_FILTERS.find((entry) => entry.value === list[0])?.label ?? "";
    }
    return getString("filter.multiSelect");
}

/** FILTER-04：快捷项按对应数字档求并集张数，其余条件直接取该条件张数。 */
export function ratingFilterCount(counts, id) {
    const quick = findQuickRatingFilter(id);
    if (quick && quick.id !== "all") {
        return quick.targets.reduce((total, value) => total + (counts?.[value] ?? 0), 0);
    }
    return counts?.[id] ?? 0;
}

export const SORT_KEYS = Object.freeze([
    { value: "name", label: getString("filter.sort.name"), icon: "filter.sortName" },
    { value: "taken", label: getString("filter.sort.date"), icon: "filter.sortDate" },
    { value: "size", label: getString("filter.sort.size"), icon: "filter.sortSize" },
]);

export const SORT_ORDERS = Object.freeze([
    { value: "asc", label: getString("filter.order.asc"), icon: "filter.ascending" },
    { value: "desc", label: getString("filter.order.desc"), icon: "filter.descending" },
]);

const RATING_VALUES = new Set(RATING_FILTERS.map((entry) => entry.value));
const SORT_KEY_VALUES = new Set(SORT_KEYS.map((entry) => entry.value));
const SORT_ORDER_VALUES = new Set(SORT_ORDERS.map((entry) => entry.value));

function normalizeRatingFilters(value) {
    const list = Array.isArray(value) ? value : [value];
    for (const entry of list) {
        if (!RATING_VALUES.has(entry)) throw new Error(`未知星级筛选：${entry}`);
    }
    if (list.includes("all")) return ["all"];
    const selected = new Set(list);
    // FILTER-03：条件按固定顺序保存，勾选顺序不影响快照与菜单展示。
    const ordered = RATING_FILTERS
        .filter((entry) => entry.value !== "all" && selected.has(entry.value))
        .map((entry) => entry.value);
    return ordered.length > 0 ? ordered : ["all"];
}

function sameFilters(left, right) {
    return left.length === right.length && left.every((value, index) => value === right[index]);
}

function buildExtIndex(formats) {
    const index = new Map();
    formats.forEach((format, position) => {
        for (const ext of format.exts) {
            index.set(ext.toLowerCase(), {
                position,
                id: format.id,
                enabled: format.enabled !== false,
            });
        }
    });
    return index;
}

function takenOf(photo) {
    return photo.taken ?? photo.modified;
}

function compareName(a, b) {
    const left = a.toLowerCase();
    const right = b.toLowerCase();
    if (left < right) return -1;
    if (left > right) return 1;
    return 0;
}

function sourceSignature(photo) {
    // RATING-01：sidecar 与来源状态参与签名，外部刷新后冲突指示才会跟着更新。
    const sidecar = photo.sidecar;
    const sidecarText = sidecar && typeof sidecar === "object"
        ? `${sidecar.rating ?? ""}/${sidecar.state ?? sidecar.ratingState ?? ""}`
        : "-";
    return `${photo.id}:${photo.rating ?? ""}/${photo.ratingState ?? ""}/${sidecarText}`;
}

// FILTER-04：单遍遍历当前分组，按与筛选同一口径累计 9 项条件张数；冲突独立统计可与其他档重叠。
function ratingCountsOf(groups) {
    const counts = {};
    for (const entry of RATING_FILTERS) counts[entry.value] = 0;
    for (const card of groups) {
        for (const entry of RATING_FILTERS) {
            if (entry.value === "all" || matchesRatingFilter(card, entry.value)) counts[entry.value] += 1;
        }
    }
    return Object.freeze(counts);
}

function signatureOf(cards) {
    let out = "";
    for (const card of cards) {
        out += `${card.key}:${sourceSignature(card.photo)}`;
        for (const companion of card.companions) out += `|${sourceSignature(companion)}`;
        out += ";";
    }
    return out;
}

export class FileList {
    constructor({ formats = [], sameNameAsOne = true } = {}) {
        this._formats = formats;
        this._exts = buildExtIndex(formats);
        this._sameNameAsOne = sameNameAsOne !== false;
        this._photos = [];
        this._groups = [];
        this._allSorted = [];
        this._cards = [];
        this._ratingCounts = ratingCountsOf([]);
        this._cardByPhoto = new Map();
        this._cardIndex = new Map();
        this._sortKey = "taken";
        this._sortOrder = "asc";
        this._ratingFilters = ["all"];
        this._currentId = null;
        this._retainedKey = null;
        this._anchor = null;
        this._signature = "";
        this._version = 0;
        this._recompute();
    }

    get cards() {
        return this._cards;
    }

    get count() {
        return this._cards.length;
    }

    get groups() {
        return this._groups;
    }

    get sortKey() {
        return this._sortKey;
    }

    get sortOrder() {
        return this._sortOrder;
    }

    get ratingFilters() {
        return this._ratingFilters.slice();
    }

    /** FILTER-04：9 项星级条件各自的命中张数（不含 FILM-06 暂留项），只读。 */
    get ratingCounts() {
        return this._ratingCounts;
    }

    get version() {
        return this._version;
    }

    setPhotos(photos) {
        this._photos = Array.isArray(photos) ? photos.slice() : [];
        this._retainedKey = null;
        return this._recompute();
    }

    setFormatOptions({ formats, sameNameAsOne } = {}) {
        if (formats) {
            this._formats = formats;
            this._exts = buildExtIndex(formats);
        }
        if (sameNameAsOne !== undefined) this._sameNameAsOne = sameNameAsOne !== false;
        return this._recompute();
    }

    setSort(key, order) {
        if (!SORT_KEY_VALUES.has(key)) throw new Error(`未知排序键：${key}`);
        const nextOrder = order ?? this._sortOrder;
        if (!SORT_ORDER_VALUES.has(nextOrder)) throw new Error(`未知排序方向：${nextOrder}`);
        if (key === this._sortKey && nextOrder === this._sortOrder) return false;
        this._sortKey = key;
        this._sortOrder = nextOrder;
        return this._recompute();
    }

    setRatingFilter(value) {
        if (Array.isArray(value)) return this.setRatingFilters(value);
        if (!RATING_VALUES.has(value)) throw new Error(`未知星级筛选：${value}`);
        return this.setRatingFilters([value]);
    }

    setRatingFilters(values) {
        const next = normalizeRatingFilters(values);
        if (sameFilters(next, this._ratingFilters)) return false;
        this._ratingFilters = next;
        this._retainedKey = null;
        return this._recompute();
    }

    /** FILTER-03：桌面快捷项以对应条件集合覆盖多选区；全部回到无条件。 */
    applyRatingQuickFilter(id) {
        const quick = findQuickRatingFilter(id);
        if (!quick) throw new Error(`未知星级快捷筛选：${id}`);
        return this.setRatingFilters(quick.id === "all" ? ["all"] : quick.targets);
    }

    /** FILTER-03：除「全部」外独立勾选并按并集命中；点全部或取消最后一项都回到全部。 */
    toggleRatingFilter(value) {
        if (!RATING_VALUES.has(value)) {
            if (findQuickRatingFilter(value)) return this.applyRatingQuickFilter(value);
            throw new Error(`未知星级筛选：${value}`);
        }
        let next;
        if (value === "all") {
            next = ["all"];
        } else if (this._ratingFilters.includes(value)) {
            next = this._ratingFilters.filter((entry) => entry !== value);
            if (next.length === 0) next = ["all"];
        } else {
            next = [...this._ratingFilters.filter((entry) => entry !== "all"), value];
        }
        return this.setRatingFilters(next);
    }

    setCurrent(photoId) {
        if ((photoId ?? null) !== this._currentId) this._anchor = null;
        this._currentId = photoId ?? null;
        let changed = false;
        if (this._retainedKey && this._retainedKey !== this._currentKey()) {
            // FILM-06：离开暂留项后才移除，改星瞬间不切图也不丢项
            this._retainedKey = null;
            changed = this._recompute();
        }
        if (!this._currentId) this._anchor = null;
        else this._syncAnchor();
        return changed;
    }

    noteRatingWritten(photoId) {
        const card = this._cardByPhoto.get(photoId) ?? null;
        if (card && this._currentKey() === card.key && !this._matches(card)) {
            // FILM-06：当前照片改星落出筛选时暂留，切走后由 setCurrent 移除
            this._retainedKey = card.key;
        }
        return this._recompute();
    }

    cardOf(photoId) {
        return this._cardByPhoto.get(photoId) ?? null;
    }

    cardIndexOf(photoId) {
        const card = this._cardByPhoto.get(photoId);
        if (!card) return -1;
        return this._cardIndex.get(card.key) ?? -1;
    }

    hasRatingConflict(card) {
        if (!this._sameNameAsOne) {
            // FILTER-03：合并关闭时不再比较伴侣，但同一文件内/与已有 sidecar 的冲突仍可命中。
            return card ? hasRatingConflict({ ...card, companions: [] }) : false;
        }
        return hasRatingConflict(card);
    }

    firstCard() {
        if (this._cards.length > 0) return this._cards[0];
        // OPEN-04：筛选为空时回退枚举首项所属同名合并组的代表
        return this._groups[0] ?? null;
    }

    neighbor(currentPhotoId, delta) {
        if (!delta) return null;
        const card = this._cardByPhoto.get(currentPhotoId) ?? null;
        const key = card ? card.key : currentPhotoId;
        const index = this._cardIndex.get(key) ?? -1;
        if (index >= 0) {
            const target = index + delta;
            return target >= 0 && target < this._cards.length ? this._cards[target] : null;
        }
        const anchor = this._anchor ?? this._anchorFromAllSorted(key);
        if (!anchor) return null;
        // FILTER-05：以重算前列表中的索引为参照，落到新列表最近的前/后项
        const step = delta > 0 ? 1 : -1;
        const start = step > 0
            ? this._firstPresent(anchor, anchor.index + 1, anchor.keys.length, 1)
            : this._firstPresent(anchor, anchor.index - 1, -1, -1);
        if (start < 0) return null;
        const target = start + step * (Math.abs(delta) - 1);
        return target >= 0 && target < this._cards.length ? this._cards[target] : null;
    }

    _currentKey() {
        if (!this._currentId) return null;
        return this._cardByPhoto.get(this._currentId)?.key ?? null;
    }

    _syncAnchor() {
        const key = this._currentKey();
        if (!key) return;
        const index = this._cardIndex.get(key) ?? -1;
        if (index >= 0) this._anchor = { keys: this._cards.map((card) => card.key), index };
    }

    _anchorFromAllSorted(key) {
        const index = this._allSorted.findIndex((card) => card.key === key);
        if (index < 0) return null;
        return { keys: this._allSorted.map((card) => card.key), index };
    }

    _firstPresent(anchor, from, to, step) {
        for (let i = from; step > 0 ? i < to : i > to; i += step) {
            const index = this._cardIndex.get(anchor.keys[i]);
            if (index !== undefined) return index;
        }
        return -1;
    }

    _isAllowed(photo) {
        if (photo.name.startsWith(".")) return false;
        const entry = this._exts.get(photo.ext);
        return Boolean(entry && entry.enabled);
    }

    _formatPosition(ext) {
        return this._exts.get(ext)?.position ?? Number.MAX_SAFE_INTEGER;
    }

    _formatId(ext) {
        return this._exts.get(ext)?.id ?? ext.replace(".", "").toUpperCase();
    }

    _formatName(ext) {
        const entry = this._exts.get(ext);
        return entry ? entry.id.toUpperCase() : null;
    }

    _stemOf(photo) {
        if (photo.stem) return photo.stem;
        const dot = photo.name.lastIndexOf(".");
        return dot > 0 ? photo.name.slice(0, dot) : photo.name;
    }

    _buildGroups() {
        const cards = [];
        const byStem = new Map();
        for (const photo of this._photos) {
            if (!this._isAllowed(photo)) continue;
            if (!this._sameNameAsOne) {
                const formatName = this._formatName(photo.ext);
                cards.push({
                    key: photo.id,
                    photo,
                    companions: [],
                    stem: this._stemOf(photo),
                    formatNames: formatName ? [formatName] : [],
                    displayName: photo.name,
                });
                continue;
            }
            const stemKey = photo.stem.toLowerCase();
            let group = byStem.get(stemKey);
            if (!group) {
                group = [];
                byStem.set(stemKey, group);
                cards.push(group);
            }
            group.push(photo);
        }
        if (!this._sameNameAsOne) return cards;
        return cards.map((group) => this._finishGroup(group));
    }

    _finishGroup(group) {
        const ordered = group
            .map((photo, index) => ({ photo, index, position: this._formatPosition(photo.ext) }))
            .sort((left, right) => left.position - right.position || left.index - right.index)
            .map((entry) => entry.photo);
        const representative = ordered[0];
        const companions = ordered.slice(1);
        const formatNames = [...new Set(ordered.map((photo) => this._formatName(photo.ext)).filter(Boolean))];
        const stem = this._stemOf(representative);
        if (companions.length === 0) {
            return {
                key: representative.id,
                photo: representative,
                companions,
                stem,
                formatNames,
                displayName: representative.name,
            };
        }
        // FILTER-02：显示名带 (RAW) 后缀，仅用于展示，不参与排序
        const ids = [...new Set(companions.map((photo) => this._formatId(photo.ext)))];
        return {
            key: representative.id,
            photo: representative,
            companions,
            stem,
            formatNames,
            displayName: `${representative.name}(${ids.join("/")})`,
        };
    }

    _matches(card) {
        return matchesRatingFilters(card, this._ratingFilters);
    }

    _compare(a, b) {
        let result;
        if (this._sortKey === "name") result = compareName(a.photo.name, b.photo.name);
        else if (this._sortKey === "taken") result = takenOf(a.photo) - takenOf(b.photo);
        else result = a.photo.size - b.photo.size;
        return this._sortOrder === "desc" ? -result : result;
    }

    _sortCards(cards) {
        return cards
            .map((card, index) => ({ card, index }))
            // FILTER-02：同键值保持原文件顺序，方向翻转不影响稳定次序
            .sort((left, right) => this._compare(left.card, right.card) || left.index - right.index)
            .map((entry) => entry.card);
    }

    _recompute() {
        this._syncAnchor();
        const groups = this._buildGroups();
        this._groups = groups;
        this._ratingCounts = ratingCountsOf(groups);

        const byPhoto = new Map();
        for (const card of groups) {
            byPhoto.set(card.photo.id, card);
            for (const companion of card.companions) byPhoto.set(companion.id, card);
        }
        this._cardByPhoto = byPhoto;

        let retained = this._retainedKey;
        if (retained) {
            const card = groups.find((entry) => entry.key === retained);
            if (!card || this._matches(card)) retained = null;
        }
        this._retainedKey = retained;

        this._allSorted = this._sortCards(groups);
        this._cards = this._sortCards(groups.filter((card) => card.key === retained || this._matches(card)));
        this._cardIndex = new Map(this._cards.map((card, index) => [card.key, index]));

        const signature = signatureOf(this._cards);
        const changed = signature !== this._signature;
        if (changed) {
            this._signature = signature;
            this._version += 1;
        }
        return changed;
    }
}
