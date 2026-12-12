# Core/Memory — 统一内存管控与像素缓冲池（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Memory`。负责进程级内存压力状态机、无锁在途准入、分档像素缓冲池与解码票面/计时原语；上游见 [docs/backend-architecture.md](../../../docs/backend-architecture.md)、[00-architecture.md](../../../Design/backend/00-architecture.md)、[05-memory.md](../../../Design/backend/05-memory.md)（MEM-01–06）、[architecture.md §5.5](../../../Design/architecture.md#55-内存压力响应) 与 [platforms.md](../../../Design/platforms.md)。

## 依赖与消费边界

- **依赖**：B0 `Core.Diagnostics`、`Core.Imaging`、`Core.Platform`。
- **主要消费方**：B1 `Core.Color`、`Core.Decoding`（含 `.Heif`）；B2 `Core.Image`、`Core.AI`；B3 `ViewModels.Main.File`、`ViewModels.Settings`、`Bootstrap`；B4 四端头工程、`PhotoViewer.Apple`、`PhotoViewer.Heif`、`PhotoViewer.Benchmark`。
- **硬边界**：禁止依赖 B2/B3/B4 与其他 B1 模块；客户端只经 `IMemoryClient` 登记并非阻塞响应 `Trim`，本模块不反向引用缓存或调度器实现。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [MemoryGovernor.cs](MemoryGovernor.cs) | 统一内存管家：`IMemoryClient` 登记、四级压力状态机、在途准入账本、JSONL 事件流、`Probed` 通知与 `Shutdown`。 |
| [MemoryAdmissionException.cs](MemoryAdmissionException.cs) | 内存准入被拒异常：携带可展示短原因 `Reason` 与被拒字节数 `Bytes`，与解码失败/真实 OOM 严格区分。 |
| [IMemoryClient.cs](IMemoryClient.cs) | 客户端契约：`Name`、`FootprintBytes`、`Trim(level)`；实现须线程安全且非阻塞（探测线程调用）。 |
| [IMemoryBudgetProvider.cs](IMemoryBudgetProvider.cs) | 预算源契约：预算上限、可用预算、驻留内存与系统物理内存四读数，前三者须同口径。 |
| [SystemMemoryInfo.cs](SystemMemoryInfo.cs) | 系统物理内存读数 `(TotalBytes, AvailableBytes)`；`Unknown = (0, -1)` 供设置页显式呈现「未知」。 |
| [DefaultMemoryBudgetProvider.cs](DefaultMemoryBudgetProvider.cs) | 工具/测试显式注入预算源（CLR 可见总量 × 50% 减托管占用）；产品壳须注入实测口径，不得隐式回退。 |
| [ImageBufferPool.cs](ImageBufferPool.cs) | 分档像素缓冲池：租用/归还、空闲上限、受压拒收、定向释放与后台 GC；`CreateImage` 绑定像素载体归还回调。 |
| [DecodeContext.cs](DecodeContext.cs) | `DecodePriority`、`DecodeContext`（AsyncLocal 票面作用域）与只升不降的 `DecodeTicket`。 |
| [BatchAnalysisContext.cs](BatchAnalysisContext.cs) | 批量分析作用域：内存 CAS 准入、共享 CPU 调度器、取消代际与 root 背压。 |
| [PerfTrace.cs](PerfTrace.cs) | 解码计时环形缓冲（200 样本）：展示缓存 P0 命中/miss 埋点，快照携带 miss p50/mean。 |
| [PressureLevel.cs](PressureLevel.cs) | `Normal`/`Caution`/`Warning`/`Critical` 四级；进入阈值 20/12/6%、退出 +5%（可用占预算比），公开静态属性可调。 |

## 本模块硬约束

- **事件流输出**：压力事件默认写入 `Core.Platform.AppDataRoot.MemoryEventsPath`（`logs/memory-events.jsonl`），复用 `Core.Diagnostics.RollingLogFile`（4 MB × 3 份滚动）；`Shutdown` 停探针并释放写入器。
- **P0 豁免与非阻塞准入**：`TryAcquire` 对 P0 放行并记账；非 P0 超额即以 CAS 拒绝、从不排队等待，Warning 拒 P2/P3、Critical 拒一切非 P0，背压只在取图入口处理。
- **租约精确归还**：在途许可解码后按实际字节复核，`Dispose` 幂等归还至零。
- **5 秒恢复观察期**：仅从 Warning/Critical 退回 Normal 时进入 `RecoveryHold` 暂停预取以打断告警→回填循环；短暂 Caution 退回 Normal 不进入观察期。
- **装配与退出边界**：`Initialize` 经 `PlatformFreezeGate` 判定预算源后再启探针；同实例重复注入放行重建探针，冻结后不同实例抛错并保留旧源；`Shutdown` 保留静态客户端与订阅，支持重新注入。
