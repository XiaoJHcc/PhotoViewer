# 内存治理与压力响应（MEM）

**意图**：以同口径的平台实测预算、带迟滞的四级压力状态机、非阻塞的在途准入与唯一信源的修剪矩阵，使四端在内存受限时有序让出资源而不崩溃、不卡顿。

> **分工**：跨模块联动概览见 [architecture.md §5.5](../architecture.md#55-内存压力响应)；各平台预算的实现细节见 [platforms.md](../platforms.md)。

### MEM-01 四级迟滞压力状态机 · 必须

- **意图**：压力等级随实测可用预算平滑迁移，不抖动、不跨级跳变。
- **规则**：
  - `MemoryGovernor` 结合 **2 秒周期探测** 与 **平台 OS 告警直报** 驱动迁移：
    - **iOS**：UIKit 内存告警与 `DispatchSource.MemoryPressure`（`Warn` → `Warning`，`Critical` → `Critical`）；
    - **Android**：周期探测为主；`onTrimMemory` 映射 `RUNNING_LOW` → `Caution`、`RUNNING_CRITICAL` → `Warning`、`BACKGROUND` 及以上 → `Critical`（API 34 起系统不再投递 `RUNNING_*`，以周期探测覆盖）。
  - 等级 `Normal` / `Caution` / `Warning` / `Critical`：可用预算占比 `< 20%` 进入 `Caution`、`< 12%` 进入 `Warning`、`< 6%` 进入 `Critical`；退出需 `+5%` 迟滞余量（`≥ 11%` 离开 `Critical`、`≥ 17%` 离开 `Warning`、`≥ 25%` 离开 `Caution`），好转时逐级回退。
  - 从 `Warning` 或 `Critical` 回到 `Normal` 时进入 **5 秒恢复观察期**：期间可正常浏览当前图，但预取与易失纹理/源缓存保持暂停，期满仍为 `Normal` 才恢复。
- **禁止与故障**：
  - 禁止把 `TRIM_MEMORY_UI_HIDDEN` 或应用退入后台记为内存压力或触发恢复观察期（前后台由 `APP-06` 处理）。

### MEM-02 平台实测预算口径 · 必须

- **意图**：治理器与缓存系统使用同一组平台权威读数。
- **规则**：
  - `IMemoryBudgetProvider` 提供四项读数：`BudgetBytes`（应用可用预算上限）、`AvailableBytes`（当前可用预算）、`FootprintBytes`（进程实测驻留）、`TotalSystemMemoryBytes`（物理内存总量）。

| 平台 | `BudgetBytes` | `FootprintBytes` | `AvailableBytes` |
|---|---|---|---|
| **iOS** | `phys_footprint + os_proc_available_memory`（不可用时物理内存 × `50%`） | `phys_footprint` | `os_proc_available_memory`（不可用时 `max(0, Budget − Footprint)`） |
| **macOS** | 物理内存 × `50%` | `phys_footprint` | `max(0, Budget − Footprint)` |
| **Windows** | 物理内存 × `50%` | 进程私有提交 | `max(0, Budget − Footprint)` |
| **Android** | 前台可见进程匿名内存上限：按 `MemTotal` 取 AOSP Memory Limiter 可见档（未搭载 Memory Limiter 的系统按同一档位推算），存在经登记的厂商前台红线时取较小者 | `RssAnon + VmSwap + GL 纹理` | `max(0, Budget − Footprint)`，再受系统 `availMem − threshold` 收窄 |

  - 档位数值与厂商红线登记见 [platforms.md](../platforms.md)（`SETTINGS-06@android`）。
- **禁止与故障**：
  - 产品壳禁止回退未登记的默认预算实现（`APP-05`）。

### MEM-03 在途准入控制 · 必须

- **意图**：所有大块内存工作在分配前取得许可，非当前图请求在超额时立即放弃而非排队。
- **规则**：
  - 图像解码、缩略图、预取、RAW 开发、HEVC 解码、CV 与 DINO 计算在分配前调用 `MemoryGovernor.TryAcquire(estimateBytes, priority)` 申请在途预留（无锁 CAS 累计）。
  - `P0` 无条件放行但如实计入在途预留；非 `P0` 若使在途预留总量超出当前等级上限则立即拒绝：`Normal` `50%`、`Caution` `35%`、`Warning` `20%`、`Critical` `10%`（均为占 `BudgetBytes` 的比例）。
  - 准入拒绝统一以 `MemoryAdmissionException` 表达（分析取图的拒绝同属此类，`AI-02`），调用方按优先级静默跳过或上报。
  - 实际分配完成后按真实 `ByteCount` 调用 `SetActual` 或 `TryGrow` 校正预留；许可 `Dispose` 幂等归零。
- **禁止与故障**：
  - 禁止在准入处排队阻塞；禁止自行抛出 `OutOfMemoryException` 表达准入拒绝。

### MEM-04 有效缓存容量推导 · 必须

- **意图**：主分区缓存上限随实测预算与非缓存占用动态收放。
- **规则**：
  - 每轮探测后重算：`EffectiveCacheCapacityBytes = max(256 MB, min(UserMaxBytes, BudgetBytes × (1 − (CautionEnterThreshold + 5) / 100) − NonCacheFootprintBytes))`（默认进入阈值 `20%` 时系数为 `75%`）。
  - `NonCacheFootprintBytes = max(0, FootprintBytes − MainCacheBytes)`，涵盖缩略图分区、缓冲池空闲、原生/GPU 纹理与分析缓存；预算或驻留未知时退回用户上限。
  - 移动端开启自动缓存上限时忽略用户内存与张数上限，主分区张数上限为 `400`；缩略图分区独立受控，不计入主分区容量账。

### MEM-05 四级客户端修剪矩阵 · 必须

- **意图**：压力等级下各客户端的必达行为只在本表定义，其它条目一律引用本表。
- **规则**：
  - 等级变化或处于受压态时，`MemoryGovernor` 向全部已注册 `IMemoryClient` 派发 `Trim(level)`；注册与注销遵循 `ARCH-09`。

| 客户端 | `Normal` | `Caution` | `Warning` | `Critical` |
|---|---|---|---|---|
| 展示缓存（`BitmapLoader`） | 按有效容量运行 | 只淘汰未入排名的主分区与缩略图条目（保留 `±3` 窗口与排名内项） | 主分区只留排名 `0–3`，缩略图只留排名内项 | 只留排名 `0`；无排名时只留最近访问的一张 `Full` |
| 缓冲池（`ImageBufferPool`） | 正常池化 | 清空并拒收 `≥ 1 MB` 空闲缓冲 | 同 `Caution` | 清空并拒收全部 |
| 主图会话（`PhotoLoadSession`） | 维持雾天增强 | 保持 | 在 UI 线程关闭雾天增强、释放增强产物并提示一次 | 同 `Warning` |
| GPU 最近纹理（四端宿主） | 当前 + `±3` 与空纹理复用 | 保持，受显存字节上限 | 清空非当前纹理与多余空纹理，恢复观察期内保持清空 | 只保留当前展示所需纹理 |
| 硬件 HEVC 会话池（Windows / Android） | 有上限的常驻池，空闲回收 | 释放空闲会话 | 释放全部可释放会话 | 释放全部非在解会话 |
| `FastHeifDecoder` | 全并发 | 保持（P0 优先、后台让位） | 释放空闲上下文，收窄后台并行度 | 释放全部空闲上下文，拒绝非 P0 预留 |
| RAW 开发源缓存（Windows） | 有上限的短时保留 | 清空并停止保留 | 同 `Caution` | 同 `Caution` |
| RAW 调色 Renderer（`RawDevelopMemoryClient`） | 维持解码图像、Renderer 与当前帧 | 仅记账，保持 Renderer 常驻 | 非阻塞投递单飞 drop 请求，由会话 worker 串行销毁 Renderer（下次渲染惰性重建） | 同 `Warning` |
| 预取与调度（`BitmapPrefetcher` / `DecodeScheduler`） | 全窗口代理预载，全配置并发 | 窗口收窄至 `±3` | 取消在途预载轮次并暂停，后台并发降为 `1` | 暂停全部预载，只推进 P0 |
| 分析与推理（`AnalysisResultCache` / `DinoFeatureCache` / `ShakeFlagService` / 推理会话） | 正常缓存，会话常驻 | 保持 | 清空进程内分析、特征与抖动缓存，待在途推理退出临界区后卸载推理会话 | 同 `Warning` |
| 展示编码策略（iOS） | 代理 `RgbaF16` | 代理 `RgbaF16` | 代理降为 8 位 Display P3 | 同 `Warning` |

- **禁止与故障**：
  - `Trim` 在探测或系统告警线程调用，实现必须线程安全、非阻塞；禁止在 `Trim` 内同步 GC 或同步等待 UI 线程，UI 状态修改异步派发。

### MEM-06 诊断观测与 UI 刷新隔离 · 必须

- **意图**：内存事件可追溯，周期探测不扰动界面。
- **规则**：
  - 首次预算探测后写入 `init` 快照（`budgetMB`、`availMB`、`footprintMB`）；之后的等级迁移、非 P0 准入拒绝与客户端占用统计作为结构化事件写入产品私有日志目录下的 `memory-events.jsonl`（`ARCH-07`、`ARCH-08`）。
  - `MemoryGovernor.Probed` 只允许刷新设置页诊断文本与有效容量推导。
- **禁止与故障**：
  - 探测事件禁止触发 `PresentationChanged` 或导致主屏结构、控件树与交互中视图的重建（`CONF-04`）。
