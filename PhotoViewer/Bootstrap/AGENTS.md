# PhotoViewer/Bootstrap — 强类型启动装配（B3）

> 模块内手册。四端原生壳的启动装配唯一入口；平台端口契约在 [Core/Platform](../Core/Platform/AGENTS.md)，必需性矩阵见 [Design/backend/07-settings-app.md](../../Design/backend/07-settings-app.md) APP-05。

`namespace PhotoViewer.Bootstrap`

| 文件 | 职责 |
|---|---|
| [AppPlatformSlot.cs](AppPlatformSlot.cs) | 17 个注册槽枚举、外部打开桥接/推理加速/布局口径记录、逐槽结论与装配缺项异常、`AppPlatformSnapshot` 强类型快照。 |
| [AppBootstrap.cs](AppBootstrap.cs) | 强类型注册入口、只读查询、`CaptureSnapshot` / `ValidateAssembly` / `VerifyAssemblyComplete`，冻结与验收隔离窗口透传；静态构造器安装文件选择器替换守卫。 |

## 装配规则

- **编译期类型**：注册入口参数为具体端口类型，装配自检只读取 `AppPlatformSnapshot`；禁止 `object` 弱类型槽、字符串反射与运行时类型转换。
- **单一真源**：只读查询直接取各门面内部静态字段（`internal *OrNull`）或本类强类型字段，不维护第二份实现副本。
- **先过闸再写字段**：注册入口与各门面 `Initialize` 先经 `PlatformFreezeGate.GuardReplace*`；被拒绝时旧实现保持不变，等值重复登记幂等。
- **整体注册**：展示解码器与编码策略、手机布局能力与自动缓存上限分别作为整体写入，一次注册最多计一次冻结后替换。
- **装配自检**：16 个必需槽 + 1 个可选槽（推理加速）；缺项一次性抛 `AppAssemblyIncompleteException`；通过后冻结 `PlatformFreezeGate` 与 `AppLog`，同进程二次自检只返回结论。
- **隔离窗口**：验收与压测以覆盖数据根启动，经 `BeginAcceptanceIsolation` 打开显式窗口；窗口关闭后恢复冻结。

## 硬约束

- 本命名空间零引用 `PhotoViewer.ViewModels*`：装配早于界面，也不参与 B3 同层环。
- 端口必需性与平台矩阵只在设计文档维护，代码侧唯一来源是 `RequiredSlots` 与 `AppPlatformSnapshot`。
- 同进程重入（Activity/场景重建）复用已注册实例；宿主先读查询属性、`??` 新建，再交给注册入口，等值登记不抛冻结异常。
