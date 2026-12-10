# 内存治理与压力响应（MEM）

> **规范定位**：本规范定义跨端内存预算实测口径、四级迟滞压力状态机、在途内存准入控制、主分区有效缓存容量推导、全局唯一客户端修剪矩阵及观测隔离边界；跨模块总体联动见 [architecture.md §5.5](../architecture.md#55-内存压力响应)。

---

## MEM-01 四级迟滞压力状态机 · 必须

- **双通道感知**：`MemoryGovernor` 结合 **2 秒周期探测** 与 **平台 OS 告警直报** 驱动状态迁移：
  - **iOS**：接入 UIKit 内存告警及 `DispatchSource.MemoryPressure`（`Warn` 直报映射至 `Warning`，`Critical` 直报映射至 `Critical`）；
  - **Android**：接入周期探测及系统 `OnTrimMemory` 映射，严禁将 `TrimMemory.UiHidden` 视为内存压力或写入降级状态。
- **迟滞阈值与逐级回退**：压力级别分为 `Normal`、`Caution`、`Warning`、`Critical`：
  - **进入阈值**：可用预算占比 `< 20%` 进入 `Caution`、`< 12%` 进入 `Warning`、`< 6%` 进入 `Critical`。
  - **退出迟滞**：各受压级别退出必须满足 `+5%` 迟滞余量（即脱离 `Critical` 需可用 `≥ 11%`、脱离 `Warning` 需 `≥ 17%`、脱离 `Caution` 需 `≥ 25%`）；状态好转时必须逐级回退，严禁跨级直跳。
- **恢复观察期**：从 `Warning` 或 `Critical` 恢复回 `Normal` 时，必须进入 **`RecoveryHold`（5 秒）** 恢复观察期；观察期内允许正常浏览当前图，但维持全量预取与易失纹理/源缓存暂停状态，期满且仍稳定处于 `Normal` 方可恢复全量预载。
- **前后台状态隔离**：应用退入后台仅暂停预载与后台轮次，不得把后台挂起记为内存压力或触发恢复观察期。

---

## MEM-02 平台实测预算口径 · 必须

- **统一读数契约**：`IMemoryBudgetProvider` 必须向治理器与缓存系统提供同口径的四项实测读数：`BudgetBytes`（应用可用预算上限）、`AvailableBytes`（当前可用预算）、`FootprintBytes`（进程实测物理驻留）与 `TotalSystemMemoryBytes`（系统物理内存总量）。
- **四端权威口径**：

| 平台 | `BudgetBytes` 权威口径 | `FootprintBytes` 权威口径 | `AvailableBytes` 计算与收窄 |
|---|---|---|---|
| **iOS** | `phys_footprint + os_proc_available_memory`（含 Metal 纹理与 IOSurface 的真实 Jetsam 上限；不可用时回退物理内存 × `50%`） | `phys_footprint` | `os_proc_available_memory`（回退 `max(0, BudgetBytes − FootprintBytes)`） |
| **macOS** | 系统物理内存 × `50%` | `phys_footprint` | `max(0, BudgetBytes − FootprintBytes)` |
| **Windows** | 系统物理内存 × `50%` | 进程私有提交（Private Bytes） | `max(0, BudgetBytes − FootprintBytes)` |
| **Android** | 按 `MemTotal` 查 AOSP `MemoryLimiter` 前台可见档（3.2–4.8 GB → 2 GB、4.8–6.8 GB → 4 GB、6.8–9 GB → 5 GB、9–14 GB → 8 GB、14–18 GB → 10 GB，档外按 `45%`/`62.5%` 外推）；若存在厂商前台红线（如小米 Sentinel PSS 红线取 `90%`）取两者较小值 | `RssAnon + VmSwap + GL 纹理` | `max(0, BudgetBytes − FootprintBytes)`，并受系统 `availMem − threshold` 进一步收窄 |

---

## MEM-03 在途准入控制 · 必须

- **全路径 CAS 准入**：一切图像解码、缩略图、预取、RAW 开发、HEVC 解码、CV 与 DINO 分析计算前，必须先通过 `MemoryGovernor.TryAcquire(estimateBytes, priority)` 申请在途预留许可（底层采用无锁 CAS 累计）。
- **P0 豁免与非 P0 快速拒绝**：
  - `P0` 当前图请求无条件豁免放行，但必须将估算字节如实计入在途预留总量。
  - 非 `P0` 请求若导致在途预留总量超出当前级别上限，必须立即返回拒绝，严禁在准入处排队阻塞：
    - `Normal`：`50%` 预算；
    - `Caution`：`35%` 预算；
    - `Warning`：`20%` 预算；
    - `Critical`：`10%` 预算。
- **实际字节复核与幂等释放**：实际像素或工作集分配完成后，必须按真实 `ByteCount` 调用 `SetActual` 或 `TryGrow` 精确校正预留差额；许可 `Dispose` 必须保证幂等归零，防止在途预留泄漏。

---

## MEM-04 有效缓存容量推导 · 必须

- **动态推导公式**：每轮 `MemoryGovernor` 探测完成后，必须按实测预算与非缓存占用重新推导主分区有效缓存上限：
  `EffectiveCacheCapacityBytes = max(256 MB, min(UserMaxBytes, BudgetBytes × (1 − (CautionEnterThreshold + 5) / 100) − NonCacheFootprintBytes))`
  （默认 `Caution` 进入阈值 `20%` 时，安全留白系数为 `75%`）。
- **非缓存占用定义**：`NonCacheFootprintBytes = max(0, FootprintBytes − MainCacheBytes)`，涵盖缩略图分区、像素缓冲池空闲字节、原生/GPU 纹理及分析缓存等一切非主分区驻留；预算或驻留读数未知时退回用户设置上限。
- **移动端自动上限与独立分区**：移动端开启 `BitmapLoader.AutomaticCacheLimit` 时忽略用户设置的内存与张数上限，主分区张数上限视为 `400`；缩略图分区独立按张数/字节上限受控，不计入主分区容量账。

---

## MEM-05 四级客户端修剪矩阵 · 必须

- **唯一信源矩阵**：当压力等级变化或处于受压态时，`MemoryGovernor` 必须向所有已注册 `IMemoryClient` 派发 `Trim(level)`，各客户端必达行为如下表：

| 客户端 (`IMemoryClient`) | `Normal` | `Caution` | `Warning` | `Critical` |
|---|---|---|---|---|
| `BitmapLoader` | 满额按有效容量运行 | 仅淘汰未入排名的远期主缓存与缩略图（完整保留 `±3` 窗口与排名内项） | 主分区仅留排名 `0–3`（当前 / 上一张 / 方向 `+1`/`−1`），缩略图只留排名内项 | 全库仅留当前图（排名 `0`）；无排名时仅留最近访问的一张 `Full` |
| `ImageBufferPool` | 正常池化（受 `MaxIdleBytes` 封顶） | 清空 `≥ 1 MB` 空闲缓冲并拒绝 `≥ 1 MB` 归还入池 | 清空 `≥ 1 MB` 空闲缓冲并拒绝 `≥ 1 MB` 归还入池 | 清空全部空闲缓冲并拒绝全部规格缓冲归还入池 |
| `PhotoLoadSession` | 正常维持雾天增强与对比缓存 | 保持 | 异步切至 UI 线程自动关闭雾天增强、释放全部增强产物并发一次提示 | 同 `Warning` |
| GPU 最近纹理缓存（四端宿主） | 保留当前 + `±3` 最近纹理与空纹理复用 | 保留最近纹理窗口（受平台显存字节上限约束） | 清空非当前最近 GPU 纹理与多余空纹理（恢复观察期内保持清空） | 全清非当前 GPU 纹理，仅保留当前展示所需最小纹理 |
| 硬件 HEVC 解码池（Windows / Android） | 保留常驻池（上限 2 会话，15s 空闲回收） | 释放空闲硬解会话实例 | 释放所有可释放硬解会话实例 | 全清非在解硬解会话实例 |
| `FastHeifDecoder` | 全并发上下文与门控运行 | 维持运行（P0 优先、后台让位） | 释放空闲上下文并收窄后台并行度 | 释放全部空闲上下文、拒绝非 P0 预留 |
| `WindowsRawSourceCache` | 保留最多 1 份全幅源缓存（3s TTL，`min(256 MiB, 预算/32)`） | 立即清空并停止保留 | 立即清空并停止保留 | 立即清空并停止保留 |
| `BitmapPrefetcher` / `DecodeScheduler` | 全窗口代理预载；全配置后台并发 | 预载窗口收窄至 `±3` 核心窗口 | 取消在途预载轮次、暂停新预载；后台并发降为 `1` | 暂停所有预载，拒绝非 P0 调度推进 |
| `AnalysisResultCache` / `DinoFeatureCache` / `ShakeFlagService` / `DinoFeatureExtractor` | 正常缓存与 ONNX 会话常驻 | 保持 | 清空全部进程内分析派生缓存、特征缓存、抖动状态缓存并释放 ONNX 会话 | 同 `Warning` |
| `iOSPresentationEncodingPolicy` | 代理协商 `RgbaF16` | 代理保持 `RgbaF16` | 代理降级协商 8 位 `Rgba8`（Display P3） | 代理降级协商 8 位 `Rgba8`（Display P3） |

- **非阻塞修剪纪律**：`Trim(level)` 在探测或系统告警线程上调用，所有 `IMemoryClient` 实现必须保证**线程安全、非阻塞**，且严禁在 `Trim` 内调用同步 `GC.Collect` 或同步阻塞等待 UI 线程；涉及 UI 状态修改（如关闭雾天增强）必须异步派发至 UI 线程执行。

---

## MEM-06 诊断观测与 UI 刷新隔离 · 必须

- **诊断日志落盘**：启动完成首次预算探测后必须立即写入 `init` 预算快照（包含 `budgetMB`、`availMB`、`footprintMB`）；后续所有压力级别迁移、非 P0 准入拒批及各客户端占用统计必须结构化追加写入应用设置目录下的 `memory-events.jsonl`。
- **UI 刷新隔离**：周期探测事件 `MemoryGovernor.Probed` 仅允许刷新设置页诊断信息文本与主分区有效缓存容量推导，严禁触发 `PresentationChanged` 通知或导致主屏结构、控件树与正在交互视图的重建。
