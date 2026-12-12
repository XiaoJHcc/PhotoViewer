# Core/Memory — 统一内存管控（MemoryGovernor）

> 模块内手册。压力响应矩阵、跨模块联动（预取节制/缓存收窄/批量索引暂停）与平台预算口径见[架构文档](../../../Design/architecture.md#55-内存压力响应) §5.5 与 [Design/platforms.md](../../../Design/platforms.md)。

`namespace PhotoViewer.Core.Memory`

- 压力事件流默认写入 `Core.Platform.AppDataRoot.MemoryEventsPath`（数据根 `logs/memory-events.jsonl`）；验收可显式传入隔离路径。事件流复用 `Core.Diagnostics.RollingLogFile`（4 MB × 3 份滚动），`Shutdown` 停计时器并释放写入器，JSONL 字段与并发语义不变。

- **P0 准入豁免**：`TryAcquire` 对 P0 放行但记账；非 P0 预算不足直接拒绝、不排队，额度检查与预留用 CAS 原子提交；Warning 拒 P2/P3、Critical 拒一切非 P0。
- **租约归零归还**：在途许可解码后按实际字节复核，`Dispose` 归还至零；本方法从不等待，背压只在取图入口做。
- **5s 恢复观察期**：仅从 Warning/Critical 恢复回 Normal 时经 `RecoveryHold` 暂停预取，打断告警→回填循环；短暂 Caution 退回 Normal 不进入观察期。
- **退出**：`Shutdown` 在锁内停周期探针并清预算源/日志路径，后续 `Initialize` 可重新注入；静态客户端与压力/探测事件保留，不清全局订阅。
- **装配登记**：`Initialize` 先经 `PlatformFreezeGate` 判定预算源再启动探测；同一实例的重复注入放行重建探针与事件流（停止后重开的宿主），冻结后不同实例抛错并保持旧预算源与计时器，验收/压测经隔离窗口替换。

| 文件 | 职责 |
|---|---|
| [MemoryGovernor.cs](MemoryGovernor.cs) | 统一内存管家：client 登记、压力状态机、解码准入与在途账本、事件快照、`Probed` 通知与退出 `Shutdown`；详见 §5.5。 |
| [MemoryAdmissionException.cs](MemoryAdmissionException.cs) | 内存准入被拒异常（含分析、HEIF 原生平面等）：携带可展示短原因 `Reason` 与被拒字节数 `Bytes`，与解码失败/真实 OOM 严格区分。 |
| [IMemoryClient.cs](IMemoryClient.cs) | 客户端契约：`Name`/`FootprintBytes`/`Trim(level)`；实现须线程安全，`Trim` 不阻塞（探测线程调用）。 |
| [IMemoryBudgetProvider.cs](IMemoryBudgetProvider.cs) | 预算源契约：预算/可用/驻留/系统内存四读数，前三者同口径；平台实测口径见 §5.5 与 [platforms.md](../../../Design/platforms.md)。 |
| [SystemMemoryInfo.cs](SystemMemoryInfo.cs) | 系统物理内存读数 `(TotalBytes, AvailableBytes)`；`Unknown = (0, -1)`，设置页把未知显式显示为「未知」。 |
| [DefaultMemoryBudgetProvider.cs](DefaultMemoryBudgetProvider.cs) | 工具/测试显式注入的预算源：CLR 可见总量 × 50% 减托管占用；只覆盖托管堆，产品壳各自注入实测口径，不得隐式回退到本实现。 |
| [ImageBufferPool.cs](ImageBufferPool.cs) | 分档像素池：租用/归还、空闲上限、压力拒收、定向释放、退出清空与后台 GC；`CreateImage` 把租用与归还回调成对交给像素载体。 |
| [DecodeContext.cs](DecodeContext.cs) | 解码优先级 `DecodePriority`、AsyncLocal 解码票面 `DecodeContext` 与只升不降的 `DecodeTicket`。 |
| [BatchAnalysisContext.cs](BatchAnalysisContext.cs) | 批量分析意图：内存 CAS 准入、共享 CPU 调度器、取消代际与 root 背压。 |
| [PerfTrace.cs](PerfTrace.cs) | 解码计时环形缓冲（200 样本）：展示缓存 P0 命中/miss 埋点，快照携带 miss p50/mean。 |
| [PressureLevel.cs](PressureLevel.cs) | `Normal`/`Caution`/`Warning`/`Critical` 四级；进入阈值 20/12/6%、退出 +5%（可用占预算比），公开静态属性可调。 |
