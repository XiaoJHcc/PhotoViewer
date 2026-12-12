# Core/Design — 设计令牌与文案运行时（B0）

## 定位与上游链接

`namespace PhotoViewer.Core.Design`（B0 基础原语）。承载从设计规范生成的设计令牌、多语言文案目录、主图提示裁决与纯显示文案格式化。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-01/07）· [Design/architecture.md](../../../Design/architecture.md)
- 上游真源：[Design/README.md](../../../Design/README.md) · [Design/tokens.json](../../../Design/tokens.json) · [Design/strings/](../../../Design/strings/) · [Design/spec/state.md](../../../Design/spec/state.md) · [Design/spec/editions.md](../../../Design/spec/editions.md)

## 依赖与消费边界

- **依赖**：零内部依赖汇点（仅依赖 BCL）。
- **主要消费方**：B0 `Core.Platform`、`Core.Storage`；B1–B3 共享核心与 ViewModel；B4 `PhotoViewer.Shared`、`PhotoViewer.Apple`、四端原生壳；`Tools/`。
- **硬边界**：零平台/UI 框架依赖、零文件 I/O、零跨层引用；`.g.cs` 生成文件禁止手改，键值与文案只从 `Design/` 源文件重新生成。

## 代码文件索引

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [DesignTokens.g.cs](DesignTokens.g.cs) | `DesignTokens` | 由 `Tools/generate-design-tokens.py` 从 `Design/tokens.json` 生成的布局、字号与颜色令牌常量（禁手改）。 |
| [Strings.g.cs](Strings.g.cs) | `Strings` | 由 `Tools/generate-strings.py` 从 `Design/strings/` 生成的强类型文案访问入口（禁手改）。 |
| [StringCatalog.cs](StringCatalog.cs) | `StringCatalog`、`CjkAutoSpacingMode` | 运行时语言回退匹配、具名占位符与复数格式化，以及中文与 ASCII 交界处 `U+2009` 光学间距。 |
| [PhotoHintText.cs](PhotoHintText.cs) | `PhotoHintText`、`ShotTimeText` | 主图失败/加载/空态提示裁决与拍摄时间格式化；`EmptyProductTitle` 受 `PHOTOVIEWER_DINO` 宏控区分标准版与 AI 版产品名。 |
| [CommandTooltipText.cs](CommandTooltipText.cs) | `CommandTooltipText` | 命令悬停提示与读屏名称拼装（`名称（主 / 次）`），去重与省略空槽；键名格式化归各端。 |

## 本模块硬约束

- **生成单源**：`DesignTokens.g.cs` 与 `Strings.g.cs` 严禁手改；变更先改 `Design/tokens.json` 或 `Design/strings/`，再跑对应生成脚本。
- **光学间距**：`StringCatalog.CjkAutoSpacing` 由各端启动时配置（Apple 保持 `None`，Windows/Android 设为 `ThinSpace`），仅中文语境插入 `U+2009`。
- **版别编译隔离**：`PhotoHintText.EmptyProductTitle` 只通过 `#if PHOTOVIEWER_DINO` 切换产品名，不引入运行时特征或 AI 模块依赖。
- **时间格式化**：`ShotTimeText` 固定 `CultureInfo.InvariantCulture` 按照片自身偏移输出当地钟面时间，不受系统区域日历或时区换算影响。
