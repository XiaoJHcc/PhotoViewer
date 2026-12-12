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
| [PlatformFreezeGate.cs](PlatformFreezeGate.cs) | 装配冻结闸（ARCH-02）：`GuardReplace` / `GuardReplaceAll` 先判定后写字段，等值登记幂等；冻结后常规运行的替换抛 `InvalidOperationException`，验收隔离窗口（须已注入覆盖数据根）内放行并计入替换次数。零跨层依赖、零反射。 |

## 装配约束

- 各平台门面（`UiDispatcher` / `AppResources` / `PerformanceBudget` / `MemoryGovernor` / `HeifLoader` / `RawLoader` / `BitmapLoader`）先过 `PlatformFreezeGate` 再写静态字段或启动计时器：冻结拒绝时旧实例继续生效，不留半替换状态；解码器与编码策略用 `GuardReplaceAll` 一次整体判定。
- 文件选择器、卷画像探测、设置与视图状态存储、布局与自动缓存口径、外部打开与单实例桥接由头工程经 B3 `AppBootstrap` 的强类型入口注入。`FilePicker` 的替换守卫由 `AppBootstrap` 静态构造器安装，Core.Storage 只持有委托、不反向依赖 Platform。
- `LayoutCapabilities.PhoneLayoutSupported` 与 `BitmapLoader.AutomaticCacheLimit` 的 setter 直接走 `GuardReplace`：冻结后写入抛错且本地值不变；B3 `RegisterLayoutCapabilities` 整体一次判定并写入两项。
- 等值登记是幂等的（同一实例或结构相等的值不视为替换），供 Activity/场景重建重复进入；不同实现仍被冻结拒绝。
- 装配自检与冻结归 B3 `AppBootstrap`：必需端口校验通过后冻结本层冻结闸并冻结日志门面（`AppLog.Freeze`），Diagnostics 不反向依赖 Platform。
- 禁止为必需能力保留未登记的静默默认实现：缺失即抛错，工具与测试显式注入替身（`Tools/CoreContractCheck/TestPlatform.cs`），门禁逐个补缺项，不依赖前置用例副作用。
