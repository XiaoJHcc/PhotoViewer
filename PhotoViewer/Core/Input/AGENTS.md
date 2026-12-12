# Core/Input — 平台中立输入模型

> 模块内手册。平台映射在四端 `*Input*`（`MacInput`、`AppleInputMapping`、`WindowsInput`、`AndroidInputMapping`），
> 命令表在 [InputCommandMap.cs](../../../PhotoViewer.Shared/InputCommandMap.cs)。

手势语义、默认绑定与持久化口径见 [Design/spec/input.md](../../../Design/spec/input.md)。

`namespace PhotoViewer.Core.Input`

`AppleKeyboardMapping` 是纯函数：`AppleMappingConfig` 由设置快照显式传入，运行与录制共用同一映射口径，鼠标手势显示按同一配置格式化，不持有全局可变状态；键名显示仍由各端负责。键/修饰键的 JSON 名值不变。

| 文件 | 职责 |
|---|---|
| [GestureModels.cs](GestureModels.cs) | `GestureKey` / `GestureModifiers` 等手势模型与 Apple 修饰键映射。 |

**成员名与数值是冻结的持久化契约：改动即丢失用户快捷键配置，禁止。**
