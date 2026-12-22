# Core/Platform — 平台端口、数据根与装配冻结闸（B0）

## 定位与上游链接

`namespace PhotoViewer.Core.Platform`（B0 基础原语）。定义跨平台注入门面、进程唯一应用数据根、应用活跃闸、不可取消写盘追踪、提示文案组合、装配冻结闸与共享程序集原生库导入解析器。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-02/06/07/08）· [Design/architecture.md](../../../Design/architecture.md)
- 上游规范：[Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（APP-04/05/06）· [Design/spec/state.md](../../../Design/spec/state.md)（STATE-03）· 启动装配：[Bootstrap/AGENTS.md](../../Bootstrap/AGENTS.md)

## 依赖与消费边界

- **依赖**：仅依赖 `Core.Design`、`Core.Diagnostics`、`Core.Storage`。
- **主要消费方**：B1–B3 共享核心与 ViewModel（含 `Core.Storage.IO`、`Bootstrap`）；B4 四端原生壳与 `PhotoViewer.Apple`；`Tools/`。
- **硬边界**：零 UI 框架依赖、零跨层反射，不含弱类型装配注册表（强类型启动装配与校验已上移至 B3 `PhotoViewer.Bootstrap`）；外部打开注入在 `OpenRequestChannel` + `OpenCoordinator`。

## 代码文件索引

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [AppDataRoot.cs](AppDataRoot.cs) | `AppDataRoot`、`AppDataRootLayout`、`AppDataRootProfile`、`AppDataRootProductKeys` | 进程唯一应用数据根与固定子目录/三库路径推导；启动期目录创建与写探针，不可写进入只读态并经 `EnsureWritable` 拒写。 |
| [PlatformFreezeGate.cs](PlatformFreezeGate.cs) | `PlatformFreezeGate` | 装配冻结闸：`GuardReplace` / `GuardReplaceAll` 先判后写、等值幂等；冻结后常规替换抛错，仅覆盖数据根的验收隔离窗口内放行。 |
| [UiDispatcher.cs](UiDispatcher.cs) | `UiDispatcher`、`IUiDispatcher`、`UiPriority` | UI 线程调度门面与 Rx `MainThreadScheduler`，Core 与 VM 统一经此回到 UI 线程。 |
| [PerformanceBudget.cs](PerformanceBudget.cs) | `PerformanceBudget`、`IPerformanceBudget`、`DefaultPerformanceBudget` | 性能预算门面与设置推荐默认值推导（内存上限、CPU 核数、预载线程上限）。 |
| [AppResources.cs](AppResources.cs) | `AppResources`、`IAppResourceProvider` | 按平台中立逻辑标识读取打包资源流；未注入抛装配缺项异常，资源不存在返回 null。 |
| [ApplicationActivityGate.cs](ApplicationActivityGate.cs) | `ApplicationActivityGate` | 进程唯一应用活跃闸：维护活跃态、单调代际与失活取消/回前台重建令牌，供预取与批量分析消费。 |
| [DiskWriteTracker.cs](DiskWriteTracker.cs) | `DiskWriteTracker` | 不可取消写盘区间计数与有界等待入口（评分写回、星级同步单文件写入、特征库事务登记）。 |
| [StatusMessages.cs](StatusMessages.cs) | `StatusMessages` | 操作结果提示条与三段式失败文案组合（问题动作、对象、可求证原因及可选建议）与底层异常归类。 |
| [UserFacingException.cs](UserFacingException.cs) | `UserFacingException` | 携带面向用户可读消息与可选补救建议的受控异常。 |
| [EditionCapabilities.cs](EditionCapabilities.cs) | `EditionCapabilities` | 编译期确定的产品版别能力只读口径（`IsAiEdition` / `HasDino`，`ARCH-05`）。 |
| [NativeLibraryResolver.cs](NativeLibraryResolver.cs) | `NativeLibraryResolver` | 所在程序集只安装一次的 `SetDllImportResolver` 共享回调：按库名 `OrdinalIgnoreCase` 分发 `RegisterPath(name, path)` / `RegisterLoader(name, loader)`；路径方式以 `NativeLibrary.Load` 返回句柄判同库（同句柄幂等，符号链接别名/大小写路径不冲突，不同句柄拒绝，多余引用计数成对 `Free`），加载器方式同委托幂等；未知名称返回 `IntPtr.Zero` 交回默认探测。 |

## 本模块硬约束

- **先过闸再写字段**：各平台门面（`UiDispatcher` / `AppResources` / `PerformanceBudget` / `MemoryGovernor` / `HeifLoader` / `RawLoader` / `BitmapLoader` 等）写入静态字段前必须过 `PlatformFreezeGate`，拒绝时旧实例继续生效、不留半替换状态；等值登记幂等以支持场景重建。
- **禁止静默默认**：必需端口未注入前读取必须显式抛错，不得静默回退默认实现；工具与测试在 B3 `AppBootstrap` 或 `Tools/CoreContractCheck/TestPlatform.cs` 显式注入替身。
- **冻结与隔离**：装配自检与冻结由 B3 `AppBootstrap` 执行（同步冻结本闸与 `AppLog.Freeze`）；`AppDataRoot` 初始化后不可热替换，写盘只读失败不得回退到用户公共目录或其它产品目录。
- **跨模块委托**：`FilePicker` 替换守卫由 `AppBootstrap` 静态构造器安装，`Core.Storage` 只持委托、不反向依赖本模块；`Core.Diagnostics` 亦不反向依赖本模块。
- **原生库导入解析收口**：共享程序集内自定义原生库位置（如 `pvhevc`、`pvrawdevelop`）统一经 `NativeLibraryResolver` 登记路径或加载器，不各自调用 `NativeLibrary.SetDllImportResolver`（每程序集仅允许一个解析器）。`NativeLibraryResolver` 自身仅用 BCL，零内部依赖。
