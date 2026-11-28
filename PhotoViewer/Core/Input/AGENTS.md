# Core/Input — 平台中立输入模型

> 模块内手册。平台映射在四端 `*Input*`（`MacInput`、`AppleInputMapping`、`WindowsInput`、`AndroidInputMapping`），
> 命令表在 [InputCommandMap.cs](../../../PhotoViewer.Shared/InputCommandMap.cs)。

手势语义、默认绑定与持久化口径见 [Design/spec/input.md](../../../Design/spec/input.md)。

`namespace PhotoViewer.Core.Input`

`AppleKeyboardMapping.ApplyForRuntime` 提供显式配置重载，原生设置副本录制不临时改写全局映射；键/修饰键的 JSON 名值不变。

| 文件 | 职责 |
|---|---|
| [GestureModels.cs](GestureModels.cs) | `GestureKey` / `GestureModifiers` 等手势模型与 Apple 修饰键映射。 |
| [CommandTooltipText.cs](CommandTooltipText.cs) | `Format` 产出 `名称（主 / 次）`；空槽省略，各端提示共用。 |

**成员名与数值是冻结的持久化契约：改动即丢失用户快捷键配置，禁止。**
