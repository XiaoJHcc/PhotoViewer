# 代理、预载与缓存重构计划（1.0× FitExact · 纯代理预载 · ±3 窗口流畅连翻）

## 1. 目标与背景

面向摄影师选片的核心场景——**连续翻下一张（推进）**与**在当前位置前后 ±3 张窗口内反复跳转对比**——把主图代理、预载调度、GPU 纹理缓存、内存压力响应与压测基准收敛到一条“单次降采样直接上屏”的链路，达到接近无感的流畅浏览体验：

1. **只预载代理，取消一切全图预载**：移除邻居 Full 预载与当前图 600 ms Full 预热；`Full` 仅在放大超出代理能力（含 100% 检视）或打开分析栏时按需解码。
2. **代理口径定为 1.0× FitExact 适应区目标**：`image.proxy.overscan` 取 1.0，`ProxyFitBox` 为主图适应区物理像素框（扣除栏位 `FitInsets`）；代理目标 = `ProxyFitBox` × 该倍率，按每张照片显示朝向等比适配且不放大源图。代理像素因而与 Fit 态绘制矩形一致，一次解码降采样直接上屏，无需超采样补偿二次降采样。
3. **Fit 态物理整像素对齐**：适应态静止、且代理显示尺寸与目标绘制尺寸误差 ≤ 2 物理像素时，绘制矩形吸附到物理整像素以消除亚像素双线性软化；离开适应态立即恢复浮点连续变换。依据见 `artifacts/experiments/proxy-1x-sharpness/`：对齐后 1.0× Fit 的锐度高于 Full 的 GPU 三线性直出，0.5px 偏移即明显发糊。
4. **Android 重采样统一 Mitchell**：普通 JPEG 与 HEIF/RAW 缩解码统一走 Skia Mitchell 核，避免不同通路在 1.0× 下出现锐度差异。
5. **设置与准入估算同步适应区口径**：缓存张数按当前主图适应区物理框的 3:2 适屏代理像素（`image.proxy.overscan` 1.0×，上限 3300 万像素）换算；解码准入按本次目标像素框与协商编码估算每像素字节。
6. **去除胶片栏主图缓存细边（蓝框）**：移除 `color.film.card.cachedBorder` 令牌及四端/Web 实现，保留当前项 `color.film.card.currentBorder`（2pt 亮蓝外框）。
7. **扩充四端 GPU 纹理缓存 + Metal 空纹理复用**：四端最近纹理缓存从 2 份扩到 7 份（覆盖当前 + ±3 窗口），放宽字节上限；Apple `MetalPhotoRenderer` 补齐同尺寸空纹理复用，减少连翻时新建纹理开销。
8. **重构预载调度与修复缓存层缺陷**：
   - 当前图 P0 优先于预载启动；
   - 预载改为调度器事件驱动出队，移除 worker 槽内的 1.5 s 轮询睡眠；
   - 预载排序优先方向 +1/+2 → 反方向 −1 → 铺满 ±3 核心窗口 → 更远邻居，切图时清理已滑出新窗口的未开跑队列项；
   - 视口未上报（代理目标长边 ≤ 0）时暂缓预载；
   - 接入 `VisibleCenterDelayMs` 滚动防抖；
   - 修复预载跳过不校验尺寸/编码且误刷 LRU、Full 覆盖漏释放旧租约、准入估值偏差（代理正方形高估与 iOS 代理编码字节低估）及 `EnsureCapacityAsync` 被在途预留顶死 P0 的问题；
   - macOS 对 RAW 渲染增加并发限流，避免多路 `CIRawFilter` 在 GPU 上互相拖慢。
9. **放宽内存压力策略（以不顶爆上限为底线、流畅度优先）**：
   - 四级进入阈值调整为 `20% / 12% / 6%`（迟滞 `+5%`），有效缓存上限推导相应提升至 `预算 × 75% − 非缓存占用`；
   - `Caution` 保留预载，仅清理大块空闲池与未入排名远期项，并把预载收窄至 ±3 核心窗口；
   - `Warning` 才收紧主缓存至核心对比窗口并停远邻预载，恢复观察期 `RecoveryHold` 由 30 s 缩短至 5 s；
   - `Critical` 作为保命红线只留当前图；
   - 内存压力矩阵以 `Design/architecture.md` §5.5 为唯一信源。
10. **全平台补齐 RAW 内嵌预览顶替（`IQuickPreviewDecoder`）**：按 STATE-01 为 macOS / iOS / Windows 补齐 RAW 低开销内嵌预览顶替（Android 已有）。
11. **升级压测驱动（`StressFlipDriver`）**：保留 `sequential` / `ab`，新增贴近真实选片的 `browse` 模式（随机选择 A. 向前推进下一张、B. 在锚点 ±3 窗口内跳转对比，支持固定随机种子与可选思考停顿），输出分类命中率与延迟统计。

代理目标的契约细节（`ProxyFitBox` 下发、单图显示朝向适配、±1px 平台取整容差、Fit 态吸附条件与 Mitchell 核）以 [IMAGE-03](../Design/spec/image.md) 与 [decode-pipeline.md](../PhotoViewer/Core/Image/decode-pipeline.md) 为准，本计划不另行定义。

## 2. 执行阶段

| 阶段 | 内容 | 状态 |
|---|---|---|
| 1. 设计规范与令牌 | 计划合并为本文件；`Design/tokens.json` 代理倍率取 1.0，重新生成 `DesignTokens.g.cs` / `PhotoViewer.Web/src/tokens.g.js`；更新 `Design/spec/image.md`、`Design/spec/settings.md`、`Design/architecture.md`、`Design/platforms.md`、`Design/status.md` 与 `PhotoViewer/Core/Image/decode-pipeline.md` | 完成 |
| 2. Web 参考壳 | `viewport.js` 的 `proxyTargetLongEdge()` 按适应区物理尺寸与单图显示朝向计算精确适屏长边；同步测试断言并跑通 Web 全套测试 | 完成 |
| 3. 预载、缓存与内存压力 | 纯代理预载与事件驱动调度、缓存缺陷修复、去胶片栏蓝框、四端 7 份 GPU 纹理缓存 + Metal 空纹理复用、放宽内存压力、全平台 RAW 内嵌预览顶替、`StressFlipDriver` `browse` | 完成 |
| 4. Core 共享层 FitExact | `ProxyFitBox` / `BitmapLoader.ProxyFitTarget` 与按单图显示朝向的适应区目标、±1px 复用容差、共享整像素吸附几何、准入估算与 3:2 适屏口径；同步模块 `AGENTS.md` | 完成 |
| 5. 四端原生壳 FitExact | macOS / iOS / Windows / Android 上报适应区物理像素框、Fit 态整像素吸附、Android 普通 JPEG 与 HEIF/RAW 统一 Mitchell 核 | 完成 |
| 6. 自检、构建与验收 | `Tools/CoreContractCheck`、`Tools/SettingsDefaultsCheck`、`Tools/HeifFastDecodeTest`、令牌校验、Web 测试、macOS / iOS 模拟器 / Android 模拟器验收，以及 Windows 双版本构建与 `--pv-native-upload` / `--pv-native-color` 实跑 | 完成（真机与 Windows 完整 smoke/settings 待复验） |

## 3. 验收标准

- `python3 Tools/generate-design-tokens.py --check` 通过。
- `PhotoViewer.Web` 单元测试全绿。
- `Tools/CoreContractCheck` 全部通过，含代理-only 预载规划、适应区代理目标与 ±1px 容差、内存压力矩阵、`browse` 压测序列与缓存租约。
- `Tools/SettingsDefaultsCheck` 全部通过，含 3:2 适屏像素、3300 万上限与 1.0× 适应区口径。
- macOS 构建与原生验收通过；iOS 模拟器与真机套件、Android 模拟器与真机套件通过；Windows 以 `Tools/WindowsTypeCheck` 静态核对通过，不以静态核对替代四端画质结论。
- 四端共享及平台代码无蓝框引用，代理口径统一为 1.0× 适应区目标。
