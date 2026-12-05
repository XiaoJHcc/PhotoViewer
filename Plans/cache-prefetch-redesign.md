# 缓存、预载与内存压力重构计划（流畅连翻与 ±3 窗口切换）

## 1. 目标与背景

面向摄影师选片的核心场景——**连续翻下一张（推进）**与**在当前位置前后 ±3 张窗口内反复跳转对比**——重构主图代理、预载调度、GPU 纹理缓存、内存压力响应与压测基准，达到接近无感的流畅浏览体验：

1. **只预载代理，取消一切全图预载**：移除邻居 Full 预载与当前图 600 ms Full 预热；`Full` 仅在放大超出代理能力（含 100% 检视）或打开分析栏时按需解码。
2. **代理超采样倍率调整为 `1.5×`**：将 `image.proxy.overscan` 从 `2.0` 调整为 `1.5`（减少约 44% 内存与纹理占用，同时保留超采样抗二次降采样，不改变渲染器采样架构）；C# 共享会话统一读取设计令牌，消除硬编码。
3. **去除胶片栏主图缓存细边（蓝框）**：移除 `color.film.card.cachedBorder` 令牌及四端/Web 实现，保留当前项 `color.film.card.currentBorder`（2pt 亮蓝外框）。
4. **扩充四端 GPU 纹理缓存 + Metal 空纹理复用**：将四端最近纹理缓存从 2 份扩至 7 份（覆盖当前 + ±3 窗口），放宽字节上限；Apple `MetalPhotoRenderer` 补齐同尺寸空纹理复用，减少连翻时新建纹理开销。
5. **重构预载调度与修复缓存层缺陷**：
   - 当前图 P0 优先于预载启动；
   - 废除预载在 worker 槽内 1.5 s 轮询睡眠，改为调度器事件驱动出队；
   - 预载排序优先方向 +1/+2 → 反方向 -1 → 铺满 ±3 核心窗口 → 更远邻居，切图时清理已滑出新窗口的未开跑队列项；
   - 视口未上报（`ProxyTargetLongEdge <= 0`）时暂缓预载；
   - 接入 `VisibleCenterDelayMs` 滚动防抖；
   - 修复预载跳过不校验尺寸/编码且误刷 LRU、Full 覆盖漏释放旧租约、准入估值偏差（代理正方形高估与 iOS 代理编码字节低估）及 `EnsureCapacityAsync` 被在途预留顶死 P0 的问题；
   - macOS 对 RAW 渲染增加并发限流，避免多路 `CIRawFilter` 在 GPU 上互相拖慢。
6. **放宽内存压力策略（以不顶爆上限为底线、流畅度优先）**：
   - 四级进入阈值调整为 `20% / 12% / 6%`（迟滞 `+5%`），有效缓存上限推导相应提升至 `预算 × 75% − 非缓存占用`；
   - `Caution` 不再停止预载，仅清理大块空闲池、未入排名远期项并收窄预载至 ±3 核心窗口；
   - `Warning` 才收紧主缓存至核心对比窗口并停远邻预载，恢复观察期 `RecoveryHold` 由 30 s 缩短至 5 s；
   - `Critical` 作为保命红线只留当前图。
   - 统一以 `Design/architecture.md` §5.5 为唯一内存压力矩阵信源。
7. **全平台补齐 RAW 内嵌预览顶替（`IQuickPreviewDecoder`）**：按 STATE-01 为 macOS / iOS / Windows 补齐 RAW 低开销内嵌预览顶替（Android 已有）。
8. **升级压测驱动（`StressFlipDriver`）**：保留 `sequential` / `ab`，新增贴近真实选片的 `browse` 模式（随机选择 A. 向前推进下一张、B. 在锚点 ±3 窗口内跳转对比，支持固定随机种子与可选思考停顿），输出分类命中率与延迟统计。

## 2. 执行阶段

- **阶段 1（设计规范与令牌）**：更新 `Design/spec/`、`Design/apple-native.md`、`Design/tokens.json`、`Design/architecture.md`、`Design/status.md`；重新生成 `DesignTokens.g.cs` 与 `PhotoViewer.Web/src/tokens.g.js` 并通过 `--check`。
- **阶段 2（Web 参考壳）**：移除 Web 蓝框 DOM/CSS/状态与断言，更新 `viewport` 1.5× 断言并跑通 Web 测试。
- **阶段 3（Core 共享层与压测驱动）**：清理纯蓝框代码、重构 `PhotoLoadSession` / `BitmapLoader` / `DecodeScheduler` / `BitmapPrefetcher` / `MemoryGovernor`、`StressFlipDriver` 新增 `browse` 模式，同步更新 `decode-pipeline.md` 与模块 `AGENTS.md`。
- **阶段 4（四端原生壳）**：macOS / iOS / Windows / Android 同步去蓝框、扩充 7 份 GPU 纹理缓存、Metal 空纹理复用与 RAW 并发限流、Apple & Windows 补齐 RAW `IQuickPreviewDecoder`、确保 P0 先于预载、更新 `DEV.md`。
- **阶段 5（自检、构建与验证）**：更新 `Tools/CoreContractCheck/` 并全部通过，验证令牌校验、Web 测试、macOS 原生构建与验证。

## 3. 验收标准

- `python3 Tools/generate-design-tokens.py --check` 通过。
- `PhotoViewer.Web` 单元测试全绿。
- `Tools/CoreContractCheck` 全部通过（含新的代理-only 预载规划、内存压力矩阵、`browse` 压测序列与缓存租约测试）。
- `PhotoViewer.Mac` 构建与原生验收通过；四端共享及平台代码无编译错误或残留蓝框引用。
