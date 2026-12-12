# Bootstrap — 强类型启动装配（B3）

## 1. 定位与上游链接

`namespace PhotoViewer.Bootstrap`

四端原生壳与工具的启动装配唯一入口：强类型端口登记、只读查询、完整性自检与策略槽冻结。

上游链接：[docs/backend-architecture.md](../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../Design/backend/00-architecture.md)（ARCH-02）· [Design/backend/07-settings-app.md](../../Design/backend/07-settings-app.md)（APP-04/05）· [Core/Platform](../Core/Platform/AGENTS.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Diagnostics`、`Core.Platform`、`Core.Storage`；B1 `Core.Decoding`、`Core.Memory`、`Core.Settings`、`Core.Storage.IO`；B2 `Core.Image`。
- **主要消费方**：四端头工程（`PhotoViewer.Windows` / `PhotoViewer.Mac` / `PhotoViewer.iOS` / `PhotoViewer.Android`）、`ViewModels.Main`（`MainViewModel` 登记访问会话工厂）、`Tools/CoreContractCheck`。
- **硬边界**：`CoreContractCheck` 的 `APP-04` 边界锁死 `Bootstrap` 零引用 `PhotoViewer.ViewModels*`（装配早于界面，不参与 B3 同层环）；B0 `Core.Platform` / `Core.Storage` 禁止用反射或类型名字符串绕过本层装配。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [AppPlatformSlot.cs](AppPlatformSlot.cs) | 17 个注册槽枚举、外部打开桥接/推理加速/布局口径记录、逐槽结论与缺项异常、`AppPlatformSnapshot` 强类型快照。 |
| [AppBootstrap.cs](AppBootstrap.cs) | 强类型注册入口、只读查询、`CaptureSnapshot` / `ValidateAssembly` / `VerifyAssemblyComplete`，冻结与验收隔离窗口透传；静态构造器安装文件选择器替换守卫。 |

## 4. 本模块硬约束

- **编译期类型**：注册入口参数为具体端口类型，装配自检只读取 `AppPlatformSnapshot`；禁止 `object` 弱类型槽、字符串反射与运行时类型转换。
- **单一真源**：只读查询直接取各门面内部静态字段（`internal *OrNull`）或本类强类型字段，不维护第二份实现副本；端口必需性与平台矩阵只在设计文档维护，代码侧唯一来源是 `RequiredSlots` 与 `AppPlatformSnapshot`。
- **先过闸再写字段**：注册入口与各门面 `Initialize` 先经 `PlatformFreezeGate.GuardReplace*`；被拒绝时旧实现保持不变，等值重复登记幂等；整体注册槽（解码器+编码策略、手机布局+自动缓存上限）一次写入。
- **装配自检与重入**：16 个必需槽 + 1 个可选槽（推理加速）；缺项一次性抛 `AppAssemblyIncompleteException`；通过后冻结 `PlatformFreezeGate` 与 `AppLog`。同进程重入（Activity/场景重建）应先读查询属性、`??` 新建，再等值注册。
- **隔离窗口**：验收与压测以覆盖数据根启动，经 `BeginAcceptanceIsolation` 打开显式替换窗口；窗口关闭后恢复冻结。
