# Core/Platform — 平台能力抽象

> 模块内手册。具体平台实现（`LibHeifDecoder` / `MacNativeApplication` / `AndroidNativeShell` 等）在各 head project 的 `Core/` 或 `Native/`，启动期经 `Initialize(...)` 注入。外部打开统一经实例级 `OpenRequestChannel` + `OpenCoordinator` 注入（[OpenCoordinator.cs](../../ViewModels/Main/OpenCoordinator.cs)）。平台矩阵见[架构文档](../../../Design/architecture.md) §4。

`namespace PhotoViewer.Core.Platform`

| 文件 | 职责 |
|---|---|
| [PerformanceBudget.cs](PerformanceBudget.cs) | 性能预算静态门面：内存上限、CPU 核数、原生预载线程上限与设置页推荐默认值（`GetRecommended*`，接口默认实现）。 |
| [OpenRequestChannel.cs](OpenRequestChannel.cs) | 外部打开请求通道：实例级队列，同目标 pending 去重合并、单消费者按序处理、异常隔离后继续；就绪前请求排队不丢。 |
| [NativeWindowPresenter.cs](NativeWindowPresenter.cs) | 原生窗口展示门面：`INativeWindowPresenter` 由各端 UI 注入；工具窗口区分「仅前置保留当前页」与「明确切到 EXIF」（TOOLBAR-06）。 |
| [UiDispatcher.cs](UiDispatcher.cs) | UI 线程调度门面：`IUiDispatcher` + 静态门面，启动期注入；附 Rx 用 `MainThreadScheduler`，Core/VM 不直接引用平台调度器。 |
| [ApplicationActivityGate.cs](ApplicationActivityGate.cs) | 进程唯一应用活跃闸：活跃状态、单调代际、失活取消/回前台重建令牌与状态变化事件；预取与批量分析只消费此闸。 |
| [DiskWriteTracker.cs](DiskWriteTracker.cs) | 不可取消写盘区间追踪：评分写回、星级同步单文件写入与特征库事务登记；提供有界等待入口，写盘不接收生命周期取消。 |
| [AppResources.cs](AppResources.cs) | 应用打包资源访问：`IAppResourceProvider` + `AppResources` 门面，启动期注入；未初始化或资源不存在时返回 null。 |
| [StatusMessages.cs](StatusMessages.cs) / [UserFacingException.cs](UserFacingException.cs) | 提示条文案与异常归类（STATE-03）；规则见 [state.md](../../../Design/spec/state.md)。 |
| [PhotoHintText.cs](PhotoHintText.cs) | 主图区提示与拍摄时间（STATE-01/02、IMAGE-10）；见 [state.md](../../../Design/spec/state.md)、[image.md](../../../Design/spec/image.md)。 |
