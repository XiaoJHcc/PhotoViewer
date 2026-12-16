/**
 * 加载会话：把「切图 → 代理上屏 → 按需全分辨率 → 雾天增强」编排成一份可订阅快照。
 * 纯逻辑，不触 DOM；时间走注入的 clock，数值走注入的令牌函数 t。
 *
 * decoder = {
 *     decode(photo, "proxy" | "full", { longEdge, signal }) -> Promise<{ tier, width, height, surface }>,
 *     enhance(surface, { signal }) -> Promise<surface>,
 * }
 *
 * 主图展示产物在会话内按照片 id 保留最近若干份（cacheLimit，取设置里的缓存数量上限）：
 * 切到的照片若已有满足当前档位的产物，增强关闭时即同步换上新 surface（STATE-01「保留前一张」）；
 * 档位不足或没有产物则清图走黑屏加载（低分辨率顶替默认禁用）。
 * 雾天增强已开启时，新产物的原片不单独上屏：缓存命中暂留前一张展示图、未命中保持黑屏、
 * 同图热替换保留当前增强代理，待后台解码与增强完成后一次提交新增强图。
 *
 * new PhotoSession({ t, clock, decoder, onChange, cacheLimit })
 *     show(photo, { proxyLongEdge, wantFull }) -> boolean 切图；photo 为 null 进入空态
 *     setWantFull(bool)                          视口/分析栏可见性变化后的升级需求
 *     setProxyLongEdge(px)                       视口变大时重出代理
 *     setCacheLimit(count)                       缓存数量上限变化后裁剪
 *     setSuspended(bool)                         暂停/恢复需要访问目录的解码（STATE-05）
 *     canShowCached(photoId, { wantFull })       已缓存产物是否满足当前需求（仅缓存浏览）
 *     setEnhance(bool)                           雾天增强会话开关（无照片时不可开）；返回生效值
 *     memoryWarning()                            内存压力：自动关闭雾天增强并提示；返回是否因此关闭
 *     toast(text)                                状态提示条（STATE-03）
 *     openFailed(name, kind)                     打开失败提示条，返回文案
 *     snapshot() -> {
 *         photoId, surface, original, tier, loadingHint,
 *         error: null | { title, detail },
 *         enhance, busy,
 *         toast: null | { text, id },
 *         toastBottom,
 *     }
 *
 * new RatingWriter({ clock, latency, onToast })
 *     write(card, rating) -> Promise<boolean>    整组全来源写入（RATING-03）
 */
import { applyRatingToSource, ratingSources, ratingWriteBlockReason } from "./rating.js";
import { formatDecodeDetail, formatFailure, getString } from "../strings.g.js";

const DEFAULT_CACHE_LIMIT = 30;

// COPY-06：解码器只把明确标定为用户可见的失败（code = decode-failed）交给展示层；
// 其余内部错误消息仅用于诊断，换成受控用户原因后再上屏。
function decodeReasonOf(error) {
    return error && error.code === "decode-failed" && error.message
        ? String(error.message)
        : getString("reason.decodeFailed");
}

function positiveInt(value, fallback) {
    const number = Math.round(Number(value));
    return Number.isFinite(number) && number > 0 ? number : fallback;
}

export class PhotoSession {
    constructor({ t, clock, decoder, onChange, cacheLimit = DEFAULT_CACHE_LIMIT } = {}) {
        if (typeof t !== "function") throw new Error("PhotoSession 需要令牌函数 t");
        if (!clock) throw new Error("PhotoSession 需要 clock");
        if (!decoder) throw new Error("PhotoSession 需要 decoder");
        this._t = t;
        this._clock = clock;
        this._decoder = decoder;
        this._onChange = typeof onChange === "function" ? onChange : () => {};
        this._cache = new Map();
        this._cacheLimit = positiveInt(cacheLimit, DEFAULT_CACHE_LIMIT);

        this._photo = null;
        this._generation = 0;
        this._surface = null;
        this._original = null;
        this._tier = "none";
        // 已解码但尚未提交的展示产物：增强开启时由它携带新图原片、档位与覆盖，等增强完成再原子上屏。
        this._pending = null;
        this._loadingHint = false;
        this._error = null;
        this._enhance = false;
        this._busy = false;

        this._toast = null;
        this._toastSeq = 0;
        this._toastTimer = null;

        this._suspended = false;

        this._loadingTimer = null;
        this._proxyReq = null;
        this._fullReq = null;
        this._enhanceReq = null;
        this._enhanceToken = 0;
        this._busyTimer = null;

        this._wantFull = false;
        this._proxyLongEdge = null;
        this._proxyLongEdgeUsed = null;
    }

    snapshot() {
        const toastBottom = this._busy
            ? this._t("image.busy.bottomOffset") + this._t("image.busy.height") + this._t("status.toast.stackGap")
            : this._t("status.toast.bottomMargin");
        return {
            photoId: this._photo ? this._photo.id : null,
            surface: this._surface,
            original: this._original,
            tier: this._tier,
            loadingHint: this._loadingHint,
            error: this._error ? { ...this._error } : null,
            enhance: this._enhance,
            busy: this._busy,
            suspended: this._suspended,
            toast: this._toast ? { ...this._toast } : null,
            toastBottom,
        };
    }

    show(photo, options = {}) {
        if (!photo) {
            this._reset();
            this._emit();
            return true;
        }
        const wantFull = options.wantFull === undefined ? this._wantFull : Boolean(options.wantFull);
        const same = this._photo && photo.id === this._photo.id && this._surface && !this._error;
        const cached = this._cache.get(photo.id);
        // STATE-05：目录不可用时只允许已缓存的展示结果，拒绝启动需要访问目录的解码。
        if (this._suspended && !same && !(cached && this._cacheSatisfies(cached, wantFull))) return false;
        if (same) {
            // OPEN-06：同一目标重复打开幂等，不重解码，只调整升级需求
            if (options.proxyLongEdge != null) this.setProxyLongEdge(options.proxyLongEdge);
            if (options.wantFull !== undefined) this.setWantFull(options.wantFull);
            return true;
        }

        // 增强已开启时沿用仍在屏上的「计算中」药丸，避免切图重算期间提示闪烁；
        // 待提交窗口里的旧产物随本轮请求一起作废。
        const keepBusy = this._enhance && this._busy;
        this._abortEnhance();
        this._clearBusyTimer();
        this._busy = keepBusy;
        this._pending = null;
        this._generation++;
        this._abort(this._proxyReq);
        this._abort(this._fullReq);
        this._proxyReq = null;
        this._fullReq = null;
        this._clearLoadingHint();

        this._photo = photo;
        this._error = null;
        this._loadingHint = false;
        this._wantFull = wantFull;
        if (options.proxyLongEdge != null) this._proxyLongEdge = Number(options.proxyLongEdge);
        this._proxyLongEdgeUsed = null;

        if (cached && this._cacheSatisfies(cached, this._wantFull)) {
            // STATE-01：缓存档位已满足当前需求，只剩上屏——保留前一张直到这次 emit 换上新图，
            // 不插黑帧、不起加载提示计时；新 surface 与新几何在同一次调用里生效。
            this._cacheSurface(photo.id, cached);
            const entry = {
                surface: cached.surface,
                tier: cached.tier,
                longEdge: cached.longEdge,
                sourceEdge: cached.sourceEdge,
            };
            if (this._enhance) {
                // IMAGE-07：增强未命中时保留前一张展示图，后台算完再原子提交新增强图；
                // 屏上本为空或错误态则保持黑屏，不先插入新图原片。
                this._startEnhance({ pending: entry });
            } else {
                this._commitSurface(entry);
            }
            this._emit();
            return true;
        }

        this._surface = null;
        this._original = null;
        this._tier = "none";
        // IMAGE-10 / STATE-01：缓存不满足需求即按未命中清旧图；低分辨率顶替默认禁用，
        // 需要 Full 而屏上只有代理时不得先拿代理顶替。
        this._emit();

        this._startLoadingHint();
        this._requestProxy({ longEdge: this._proxyLongEdge, keepSurface: false });
        return true;
    }

    setWantFull(want) {
        const next = Boolean(want);
        this._wantFull = next;
        if (next) this._requestFull();
    }

    setSuspended(value) {
        const next = Boolean(value);
        if (next === this._suspended) return false;
        this._suspended = next;
        if (next) {
            // STATE-05：暂停目录解码，在途请求作废；已上屏产物原样保留，供只读浏览。
            this._abort(this._proxyReq);
            this._abort(this._fullReq);
            this._proxyReq = null;
            this._fullReq = null;
            this._clearLoadingHint();
        } else if (this._photo && !this._error) {
            const used = this._pending ? this._pending.longEdge : this._proxyLongEdgeUsed ?? 0;
            if (!this._surface && !this._pending) {
                this._startLoadingHint();
                this._requestProxy({ longEdge: this._proxyLongEdge, keepSurface: false });
            } else if (this._wantFull && this._effectiveTier() !== "full") {
                this._requestFull();
            } else if (this._effectiveTier() === "proxy" && used < this._proxyLongEdge) {
                this._requestProxy({ longEdge: this._proxyLongEdge, keepSurface: true });
            }
        }
        this._emit();
        return true;
    }

    canShowCached(photoId, { wantFull = false } = {}) {
        const cached = photoId ? this._cache.get(photoId) : null;
        return Boolean(cached && this._cacheSatisfies(cached, Boolean(wantFull)));
    }

    setProxyLongEdge(px) {
        const next = Number(px);
        if (!Number.isFinite(next) || next <= 0 || next === this._proxyLongEdge) return;
        this._proxyLongEdge = next;
        if (!this._photo || this._error) return;

        const tier = this._effectiveTier();
        if (tier === "full") return;
        const used = this._pending ? this._pending.longEdge : this._proxyLongEdgeUsed ?? 0;

        if (!this._surface && !this._pending) {
            if (this._proxyReq) {
                // 首张代理尚未上屏：按新档位重发，加载提示照常计时
                this._abort(this._proxyReq);
                this._proxyReq = null;
                this._requestProxy({ longEdge: next, keepSurface: false });
            }
            return;
        }
        if (tier !== "proxy") return;
        if (next <= used) return;
        // 代理覆盖不足：后台重出，新图到达前旧代理或其增强图维持上屏
        this._requestProxy({ longEdge: next, keepSurface: true });
    }

    setCacheLimit(count) {
        const next = positiveInt(count, this._cacheLimit);
        if (next === this._cacheLimit) return;
        this._cacheLimit = next;
        this._trimCache();
    }

    setEnhance(on) {
        const next = Boolean(on);
        // MENU-07：无当前照片时增强不可开
        if (next && !this._photo) return false;
        if (next === this._enhance) {
            if (next && this._original && !this._enhanceReq) this._startEnhance({ revealOriginal: true });
            return this._enhance;
        }
        this._enhance = next;
        if (!next) {
            // IMAGE-07：关闭立即还原原片
            this._cancelEnhance();
            if (this._pending) this._commitPendingOriginal();
            else this._surface = this._original;
            this._emit();
            return false;
        }
        if (this._original) this._startEnhance({ revealOriginal: true });
        this._emit();
        return true;
    }

    memoryWarning() {
        if (!this._enhance) return false;
        this._enhance = false;
        this._cancelEnhance();
        if (this._pending) this._commitPendingOriginal();
        else this._surface = this._original;
        this._setToast(getString("status.enhanceClosedForMemory"));
        this._emit();
        return true;
    }

    toast(text) {
        if (this._setToast(text)) this._emit();
    }

    openFailed(name, kind = "file", reason = null) {
        // STATE-03 / COPY-03：文案统一为「动作：对象（原因）」，原因不可得时省略括号。
        const action = kind === "folder" || kind === "directory" ? "action.openFolder" : "action.openFile";
        const text = formatFailure(action, name, reason);
        this.toast(text);
        return text;
    }

    _requestProxy({ longEdge, keepSurface }) {
        if (this._suspended) return;
        this._abort(this._proxyReq);
        const gen = this._generation;
        const req = { gen, ctl: new AbortController(), longEdge, keepSurface };
        this._proxyReq = req;
        let promise;
        try {
            promise = this._decoder.decode(this._photo, "proxy", { longEdge, signal: req.ctl.signal });
        } catch (error) {
            promise = Promise.reject(error);
        }
        Promise.resolve(promise).then(
            (result) => this._onProxy(gen, req, result),
            (error) => this._onProxyError(gen, req, error),
        );
    }

    _onProxy(gen, req, result) {
        if (gen !== this._generation || this._proxyReq !== req) return;
        this._proxyReq = null;
        if (req.keepSurface && this._effectiveTier() !== "proxy") return;
        if (!result || !result.surface) {
            if (!req.keepSurface) this._proxyFailed();
            return;
        }
        const hintWasVisible = this._loadingHint;
        this._clearLoadingHint();
        const entry = {
            surface: result.surface,
            tier: "proxy",
            longEdge: this._coverage(result, req.longEdge),
            sourceEdge: this._sourceEdge(),
        };
        // STATE-01：上屏产物进内存缓存，之后切回这张照片直接换图。
        this._cacheSurface(this._photo?.id, entry);
        if (this._enhance) {
            // IMAGE-07：解码完成后不把未增强原片写进 _surface；切图未命中保持黑屏，
            // 代理增大保留当前增强代理，等增强完成一次性提交。
            this._startEnhance({ pending: entry });
            if (this._wantFull) this._requestFull();
            if (hintWasVisible) this._emit();
            return;
        }
        this._commitSurface(entry);
        if (this._wantFull) this._requestFull();
        this._emit();
    }

    _onProxyError(gen, req, error) {
        if (gen !== this._generation || this._proxyReq !== req) return;
        this._proxyReq = null;
        if (req.ctl.signal.aborted || req.keepSurface) return;
        this._proxyFailed(error);
    }

    _proxyFailed(error) {
        this._clearLoadingHint();
        this._abort(this._fullReq);
        this._fullReq = null;
        this._cancelEnhance();
        this._pending = null;
        this._stopBusy();
        this._surface = null;
        this._original = null;
        this._tier = "none";
        // STATE-02 / COPY-03：失败详情为「对象（可求证原因）」，原因不透传内部错误消息。
        this._error = {
            title: getString("hint.loadErrorTitle"),
            detail: formatDecodeDetail(this._photo ? this._photo.name : "", decodeReasonOf(error)),
        };
        this._emit();
    }

    _requestFull() {
        if (this._suspended) return;
        if (!this._photo || this._effectiveTier() !== "proxy" || this._fullReq) return;
        const gen = this._generation;
        const req = { gen, ctl: new AbortController() };
        this._fullReq = req;
        let promise;
        try {
            promise = this._decoder.decode(this._photo, "full", { signal: req.ctl.signal });
        } catch (error) {
            promise = Promise.reject(error);
        }
        Promise.resolve(promise).then(
            (result) => this._onFull(gen, req, result),
            (error) => this._onFullError(gen, req, error),
        );
    }

    _onFull(gen, req, result) {
        if (gen !== this._generation || this._fullReq !== req) return;
        this._fullReq = null;
        if (!result || !result.surface) {
            this._fullFailed();
            return;
        }
        // 全分辨率已覆盖一切代理需求，在途的重出代理作废
        this._abort(this._proxyReq);
        this._proxyReq = null;
        const entry = {
            surface: result.surface,
            tier: "full",
            longEdge: this._coverage(result, 0),
            sourceEdge: this._sourceEdge(),
        };
        // STATE-01：Full 覆盖代理成为该照片的展示产物，胶片栏缓存细边也以此为口径。
        this._cacheSurface(this._photo?.id, entry);
        if (this._enhance) {
            // IMAGE-07：代理→Full 热替换期间保留当前增强代理，新档位增强完成后一帧直接替换。
            this._startEnhance({ pending: entry });
            return;
        }
        this._commitSurface(entry);
        this._emit();
    }

    _onFullError(gen, req, error) {
        if (gen !== this._generation || this._fullReq !== req) return;
        this._fullReq = null;
        if (req.ctl.signal.aborted) return;
        this._fullFailed();
    }

    _fullFailed() {
        // IMAGE-03：保留已上屏代理，不报 error，等下一次触发再试；原因不可得时省略括号。
        this._setToast(formatFailure("action.loadFull", this._photo ? this._photo.name : ""));
        this._emit();
    }

    _startEnhance({ pending = null, revealOriginal = false } = {}) {
        if (!this._enhance || this._error) return;
        const target = pending ? pending.surface : this._original;
        if (!target) return;
        if (pending) this._pending = pending;
        else if (!revealOriginal) this._pending = null;
        this._abortEnhance();
        const token = ++this._enhanceToken;
        const ctl = new AbortController();
        this._enhanceReq = { ctl, token, pending };
        // IMAGE-07：手动在当前照片开启时计算期间继续显示原片；
        // 切图/热替换的待提交窗口由 _surface 保留前一张展示图或黑屏，不回到未增强原片。
        if (revealOriginal) this._surface = target;
        if (!this._busy) {
            this._clearBusyTimer();
            this._busyTimer = this._clock.setTimeout(() => {
                this._busyTimer = null;
                if (token !== this._enhanceToken || !this._enhanceReq) return;
                this._busy = true;
                this._emit();
            }, this._t("image.busy.delay"));
        }
        let promise;
        try {
            promise = this._decoder.enhance(target, { signal: ctl.signal });
        } catch (error) {
            promise = Promise.reject(error);
        }
        Promise.resolve(promise).then(
            (result) => {
                if (token !== this._enhanceToken || ctl.signal.aborted) return;
                this._enhanceReq = null;
                this._clearBusyTimer();
                this._busy = false;
                if (pending && this._pending === pending) {
                    this._original = pending.surface;
                    this._tier = pending.tier;
                    this._proxyLongEdgeUsed = pending.longEdge;
                    this._pending = null;
                }
                this._surface = result;
                this._emit();
            },
            () => {
                if (token !== this._enhanceToken) return;
                this._enhanceReq = null;
                this._clearBusyTimer();
                this._busy = false;
                // IMAGE-07：失败立即回落提交待提交的新图原片，不滞留旧图，也不自动重试。
                if (pending && this._pending === pending) this._commitPendingOriginal();
                else this._surface = this._original;
                this._emit();
            },
        );
    }

    _commitSurface(entry) {
        this._pending = null;
        this._original = entry.surface;
        this._surface = entry.surface;
        this._tier = entry.tier;
        this._proxyLongEdgeUsed = entry.longEdge;
    }

    _commitPendingOriginal() {
        const pending = this._pending;
        if (!pending) {
            this._surface = this._original;
            return;
        }
        this._pending = null;
        this._original = pending.surface;
        this._surface = pending.surface;
        this._tier = pending.tier;
        this._proxyLongEdgeUsed = pending.longEdge;
    }

    // 对外展示档位：待提交窗口里仍是屏上旧图档位，视口/升级判断按新图待提交档位进行。
    _effectiveTier() {
        return this._pending ? this._pending.tier : this._tier;
    }

    _cancelEnhance() {
        this._abortEnhance();
        this._clearBusyTimer();
        this._busy = false;
    }

    _abortEnhance() {
        this._enhanceToken++;
        if (this._enhanceReq) {
            this._enhanceReq.ctl.abort();
            this._enhanceReq = null;
        }
    }

    _reset() {
        this._generation++;
        this._abort(this._proxyReq);
        this._abort(this._fullReq);
        this._proxyReq = null;
        this._fullReq = null;
        this._cancelEnhance();
        this._clearLoadingHint();
        this._photo = null;
        this._surface = null;
        this._original = null;
        this._tier = "none";
        this._pending = null;
        this._error = null;
        this._wantFull = false;
        this._proxyLongEdgeUsed = null;
    }

    _coverage(result, requested) {
        const width = Number(result.width) || 0;
        const height = Number(result.height) || 0;
        const edge = Math.max(width, height);
        if (edge > 0) return edge;
        return Number(requested) || 0;
    }

    _sourceEdge() {
        const photo = this._photo;
        const width = Number(photo?.width) || 0;
        const height = Number(photo?.height) || 0;
        return Math.max(width, height);
    }

    // STATE-01：命中要求缓存档位已满足当前需求——需要 Full 时必须已是 Full；否则产物长边
    // 要覆盖当前代理目标，或产物本身已是源分辨率（代理被夹到源尺寸时不会再产出更大档）。
    _cacheSatisfies(entry, wantFull) {
        if (wantFull) return entry.tier === "full";
        if (entry.tier === "full") return true;
        const target = Math.max(0, Number(this._proxyLongEdge) || 0);
        if (entry.longEdge >= target) return true;
        return entry.sourceEdge > 0 && entry.longEdge >= entry.sourceEdge;
    }

    // 最近用过的照片排到表尾；超出缓存数量上限时从表头淘汰（与胶片栏细边共用这份表）。
    _cacheSurface(photoId, entry) {
        if (!photoId || !entry || !entry.surface) return;
        this._cache.delete(photoId);
        this._cache.set(photoId, entry);
        this._trimCache();
    }

    _trimCache() {
        while (this._cache.size > this._cacheLimit) {
            this._cache.delete(this._cache.keys().next().value);
        }
    }

    _setToast(text) {
        if (text == null || text === "") return false;
        this._toast = { text: String(text), id: ++this._toastSeq };
        if (this._toastTimer != null) this._clock.clearTimeout(this._toastTimer);
        this._toastTimer = this._clock.setTimeout(() => {
            this._toastTimer = null;
            this._toast = null;
            this._emit();
        }, this._t("motion.status.toast.duration"));
        return true;
    }

    _clearLoadingHint() {
        if (this._loadingTimer != null) {
            this._clock.clearTimeout(this._loadingTimer);
            this._loadingTimer = null;
        }
        this._loadingHint = false;
    }

    _startLoadingHint() {
        this._clearLoadingHint();
        this._loadingTimer = this._clock.setTimeout(() => {
            this._loadingTimer = null;
            if (this._photo && !this._surface && !this._error && !this._suspended) {
                this._loadingHint = true;
                this._emit();
            }
        }, this._t("status.loading.delay"));
    }

    _stopBusy() {
        this._clearBusyTimer();
        this._busy = false;
    }

    _clearBusyTimer() {
        if (this._busyTimer != null) {
            this._clock.clearTimeout(this._busyTimer);
            this._busyTimer = null;
        }
    }

    _abort(request) {
        if (request && request.ctl) request.ctl.abort();
    }

    _emit() {
        this._onChange(this.snapshot());
    }
}

export class RatingWriter {
    constructor({ clock, latency = 120, onToast } = {}) {
        if (!clock) throw new Error("RatingWriter 需要 clock");
        this._clock = clock;
        this._latency = Math.max(0, Number(latency) || 0);
        this._onToast = typeof onToast === "function" ? onToast : () => {};
        this._jobs = new Map();
    }

    write(card, rating) {
        if (!card || !card.photo) return Promise.resolve(false);
        const key = card.key ?? card.photo.id;
        let job = this._jobs.get(key);
        return new Promise((resolve) => {
            if (!job) {
                job = { running: false, latest: null, waiters: [] };
                this._jobs.set(key, job);
            }
            job.waiters.push(resolve);
            const value = Number(rating);
            if (job.running) {
                // FILM-06：写回期间的重复请求排队，最终按最后一次为准
                job.latest = { card, rating: value };
                return;
            }
            job.running = true;
            this._run(job, key, { card, rating: value });
        });
    }

    async _run(job, key, first) {
        let current = first;
        let ok = false;
        for (;;) {
            ok = await this._perform(current.card, current.rating);
            if (!ok || !job.latest) break;
            current = job.latest;
            job.latest = null;
        }
        // FILM-06：全部写成功后才改内存，不先点亮再回滚
        if (ok) this._commit(current.card, current.rating);
        job.running = false;
        this._jobs.delete(key);
        const waiters = job.waiters;
        job.waiters = [];
        for (const resolve of waiters) resolve(ok);
    }

    async _perform(card, rating) {
        const sources = ratingSources(card);
        // RATING-03：全部来源已是目标值时不做任何物理写入。
        if (sources.every((source) => source.state === "rated" && source.value === rating)) return true;
        for (const file of [card.photo, ...(card.companions ?? [])]) {
            if (file.fault && file.fault.write === true) {
                // STATE-03：评分写回失败按只读原因上报。
                this._onToast(formatFailure("action.writeRating", file.name, getString("reason.fileReadOnly")));
                return false;
            }
        }
        // RATING-03：先预检全部来源；任一来源不能安全写入就在首次修改前整组失败。
        for (const source of sources) {
            const reason = ratingWriteBlockReason(source);
            if (!reason) continue;
            this._onToast(formatFailure("action.writeRating", source.label, reason));
            return false;
        }
        for (const source of sources) {
            await this._delay();
        }
        return true;
    }

    _commit(card, rating) {
        // RATING-03：同一值写进全部实际来源；不新增 sidecar，也不改其它字节。
        for (const source of ratingSources(card)) applyRatingToSource(source, rating);
        card.photo.rating = rating;
        card.photo.ratingState = "rated";
        for (const file of card.companions ?? []) {
            file.rating = rating;
            file.ratingState = "rated";
        }
    }

    _delay() {
        return new Promise((resolve) => this._clock.setTimeout(resolve, this._latency));
    }
}
