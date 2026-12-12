# Core/Input — 平台中立手势与无状态键盘映射（B0）

## 定位与上游链接

`namespace PhotoViewer.Core.Input`（B0 基础原语）。定义跨端持久化快捷键、鼠标手势数据模型与 Apple 修饰键无状态纯映射函数。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-01）
- 上游规范：[Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（CONF-05）· [Design/spec/input.md](../../../Design/spec/input.md) · 命令派发表：[InputCommandMap.cs](../../../PhotoViewer.Shared/InputCommandMap.cs)

## 依赖与消费边界

- **依赖**：零内部依赖汇点（仅依赖 BCL）。
- **主要消费方**：B1 `Core.Settings`；B3 `ViewModels.Settings`；B4 `PhotoViewer.Shared`、`PhotoViewer.Apple`、四端原生输入映射；`Tools/`。
- **硬边界**：不引用设置仓库、命令表或任何平台/UI 类型；不持有进程级可变状态；键名本地化与苹果符号格式化仍归各端原生实现。

## 代码文件索引

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [GestureModels.cs](GestureModels.cs) | `GestureModifiers`、`GestureKey`、`MouseAction`、`AppKeyGesture`、`MouseGestureEx`、`AppGesture`、`AppleMappingTarget`、`AppleMappingConfig`、`AppleKeyboardMapping` | 跨端键鼠手势模型（含 JSON 序列化字段）与纯函数式 Apple Command/Control/Option 映射转换。 |

## 本模块硬约束

- **持久化契约冻结**：`GestureKey`、`GestureModifiers`、`MouseAction`、`AppleMappingTarget` 的枚举成员名及数值已写入用户 `settings.json`，严禁重命名、删除或改动已有数值。
- **无状态纯函数**：`AppleKeyboardMapping` 必须由调用方显式传入 `AppleMappingConfig`（来自设置快照），运行派发、快捷键录制与鼠标手势显示共用同一口径，禁止引入全局可变静态状态。
