# Core/Platform — 平台能力抽象

> 模块内手册。具体平台实现（`LibHeifDecoder` / `MacNativeApplication` / `AndroidNativeShell` 等）在各 head project 的 `Core/` 或 `Native/`，启动期经 `Initialize(...)` 注入。外部打开统一经实例级 `OpenRequestChannel` + `OpenCoordinator` 注入（[Hosting/OpenRequestChannel.cs](../../ViewModels/Hosting/OpenRequestChannel.cs) / [OpenCoordinator.cs](../../ViewModels/Main/OpenCoordinator.cs)）。平台矩阵见[架构文档](../../../Design/architecture.md) §4。

`namespace PhotoViewer.Core.Platform`

| 文件 | 职责 |
|---|---|
| [AppDataRoot.cs](AppDataRoot.cs) | 进程唯一应用数据根（ARCH-06/08）：产品键、桌面/移动目录惯例与覆盖根解析；固定 `settings.json`、视图状态、三库、`logs/`、`cache/`；启动期创建目录与写探针，不可写记录只读状态，默认写入路径经 `EnsureWritable` 抛 `UserFacingException`。 |
| [PerformanceBudget.cs](PerformanceBudget.cs) | 性能预算静态门面：内存上限、CPU 核数、原生预载线程上限与设置页推荐默认值（`GetRecommended*`，接口默认实现）。 |
| [UiDispatcher.cs](UiDispatcher.cs) | UI 线程调度门面：`IUiDispatcher` + 静态门面，启动期注入；附 Rx 用 `MainThreadScheduler`，Core/VM 不直接引用平台调度器。 |
| [ApplicationActivityGate.cs](ApplicationActivityGate.cs) | 进程唯一应用活跃闸：活跃状态、单调代际、失活取消/回前台重建令牌与状态变化事件；预取与批量分析只消费此闸。 |
| [DiskWriteTracker.cs](DiskWriteTracker.cs) | 不可取消写盘区间追踪：评分写回、星级同步单文件写入与特征库事务登记；提供有界等待入口，写盘不接收生命周期取消。 |
| [AppResources.cs](AppResources.cs) | 应用打包资源访问：`IAppResourceProvider` + `AppResources` 门面，启动期注入，按平台中立逻辑标识（如 `models/…`）取流；资源不存在时返回 null，未注入即抛 `InvalidOperationException`（装配缺项）。 |
| [StatusMessages.cs](StatusMessages.cs) / [UserFacingException.cs](UserFacingException.cs) | 提示条文案与异常归类（STATE-03）；规则见 [state.md](../../../Design/spec/state.md)。 |
| [PhotoHintText.cs](PhotoHintText.cs) | 主图区提示与拍摄时间（STATE-01/02、IMAGE-10）；见 [state.md](../../../Design/spec/state.md)、[image.md](../../../Design/spec/image.md)。 |
| [AppPlatformRegistry.cs](AppPlatformRegistry.cs) | 启动装配注册表（APP-04/05、ARCH-02）：按槽登记平台能力（含外部打开与单实例桥接），`VerifyAssemblyComplete` 校验必需项、冻结并冻结日志门面，冻结后常规运行的再次注入抛 `InvalidOperationException`；`RegisterAll` 保证多槽整体替换；隔离运行经 `BeginAcceptanceIsolation`（须已注入覆盖数据根）临时替换端口。 |

## 装配约束

- 各平台门面（`UiDispatcher` / `AppResources` / `PerformanceBudget` / `MemoryGovernor` / `HeifLoader` / `RawLoader` / `BitmapLoader`）先登记、后写静态字段或启动计时器：冻结拒绝时旧实例继续生效，不留半替换状态；解码器与编码策略用 `RegisterAll` 一次整体登记。
- 文件选择器、卷画像探测、设置与视图状态存储、布局与自动缓存口径、外部打开与单实例桥接由头工程在对应启动段落显式登记。`FilePicker.Initialize` 自身经 Core.Platform 安装的守卫（Core.Storage 只持有委托，不反向依赖）在冻结后拒绝替换并保持旧实现；验收窗口内替换仍可用。
- `LayoutCapabilities.PhoneLayoutSupported` 与 `BitmapLoader.AutomaticCacheLimit` 的 setter 走 `UpdateLayoutCapabilities`：冻结后写入抛错且本地值不变，验收窗口内可写且注册记录与实际值一致。
- 等值登记是幂等的（同一实例或结构相等的记录不视为替换），供 Activity/场景重建重复进入；不同实现仍被冻结拒绝。
- `VerifyAssemblyComplete` 通过后同时冻结日志门面（`AppLog.Freeze`，由注册表调用，避免 Diagnostics 反向依赖 Platform）。
- 禁止为必需能力保留未登记的静默默认实现：缺失即抛错，工具与测试显式注入替身（`Tools/CoreContractCheck/TestPlatform.cs`），门禁逐个补缺项，不依赖前置用例副作用。
