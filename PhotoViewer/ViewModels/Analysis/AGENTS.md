# ViewModels/Analysis — 分析栏与诊断页呈现器（B3）

## 1. 定位与上游链接

`namespace PhotoViewer.ViewModels.Analysis`

四端共享的分析栏展示状态机、诊断页（CV / DINO）呈现器、瓦片状态模型与原生宿主端口。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/06-ai-analysis.md](../../../Design/backend/06-ai-analysis.md)（AI-02/03/06）· [Design/spec/analysis.md](../../../Design/spec/analysis.md) · [Design/spec/tools.md](../../../Design/spec/tools.md) · [Design/spec/scope.md](../../../Design/spec/scope.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Imaging`、`Core.Platform`；B1 `Core.Color`、`Core.Database`、`Core.Decoding`、`Core.Exif`；B2 `Core.Library`、`Core.Image`、`Core.AI`。
- **主要消费方**：四端原生展示层（实现 `IAnalysisHost`、绑定 `AnalysisPresenter` / `AnalysisTile`）、B3 `ViewModels.Tools`（`CvDebugViewModel` / `DinoDebugViewModel` / `ToolsViewModel`）、`Tools/CoreContractCheck`。
- **硬边界**：`CoreContractCheck` 的 `APP-03` 断言锁死 `ViewModels.Analysis` 零引用 `ViewModels.Main*` 与 `ViewModels.Tools`；严禁引用 UI 框架或平台位图类型。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [AnalysisTile.cs](AnalysisTile.cs) | 平台中立瓦片状态：`AnalysisTileKind`、角标、位图与矢量场；位图归拥有者。 |
| [IAnalysisHost.cs](IAnalysisHost.cs) | 分析栏宿主契约：可见性、即时开关、当前图、展示位图、增强态与代理/顶替标记。 |
| [AnalysisPresenter.cs](AnalysisPresenter.cs) | 分析栏状态机：只读快路径、增强现算与未提取回退、非增强全图单图 CV 回写、直方图与瓦片清理。 |
| [CvDiagnosticPresenter.cs](CvDiagnosticPresenter.cs) | 标准版 CV 诊断页呈现器：只读已有 CV 或显式现算，现算不写库。 |
| [DinoDiagnosticPresenter.cs](DinoDiagnosticPresenter.cs) | **仅 AI 版**：AI 版 DINO 诊断页呈现器：读库与两路推理，结果不回写库。 |
| [DiagnosticTextFormatter.cs](DiagnosticTextFormatter.cs) | DINO/CV 共用的刚体拟合文本格式化，判定标签取共享文案。 |

## 4. 本模块硬约束

- **跨层与宿主隔离**：只向下依赖 Core，四端展示层实现 `IAnalysisHost` 并只消费瓦片状态与 `DecodedImage`。
- **诊断页只读**：`DinoDiagnosticPresenter` 与 `CvDiagnosticPresenter` 严禁回写 `features.db`；单图 CV 回写只经 `AnalysisPresenter`，且仅限非增强的全分辨率原图。
- **位图所有权**：缓存命中位图归 `AnalysisResultCache`，presenter 只读引用不得 `Dispose`；自建位图（直方图、cosine 重算图、诊断图）在切图、还原、替换或释放时显式释放。
- **版别编译**：`DinoDiagnosticPresenter.cs` 只随 `PhotoViewerEdition=ai` 编译；标准版保留 CV 诊断与单图 CV 回写路径。
