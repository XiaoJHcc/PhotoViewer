# ViewModels/Analysis — 分析栏与诊断页呈现器

> 模块内手册。分析栏与诊断页的产品规则见 [ANALYSIS](../../../Design/spec/analysis.md) 与 [TOOLS](../../../Design/spec/tools.md)。

`namespace PhotoViewer.ViewModels.Analysis`

| 文件 | 职责 |
|---|---|
| [AnalysisTile.cs](AnalysisTile.cs) | 平台中立瓦片状态：类型/角标/位图/矢量场；位图归拥有者。 |
| [IAnalysisHost.cs](IAnalysisHost.cs) | 分析栏宿主契约：可见性、即时开关、当前图、展示位图、增强态与代理/顶替标记。 |
| [AnalysisPresenter.cs](AnalysisPresenter.cs) | 分析栏状态机：只读快路径、增强现算与回退、单图 CV 回写、直方图与瓦片清理（ANALYSIS-07/10）。 |
| [CvDiagnosticPresenter.cs](CvDiagnosticPresenter.cs) | 标准版 CV 诊断页：只读已有 CV 或显式现算，现算不写库。 |
| [DinoDiagnosticPresenter.cs](DinoDiagnosticPresenter.cs) | AI 版 DINO 诊断页：读库与两路推理，结果不回写库。 |
| [DiagnosticTextFormatter.cs](DiagnosticTextFormatter.cs) | DINO/CV 共用的刚体拟合文本格式化，判定标签取共享文案。 |

## 硬约束

- 只依赖 B2 及以下的 Core；不得引用 `ViewModels.Main` 或 `ViewModels.Tools`。B3 同层边界由 `CoreContractCheck` 的 APP-03 断言锁死。
- 不引用任何 UI 框架或原生位图类型；四端展示层实现 `IAnalysisHost`，只消费瓦片状态与位图。
- 诊断页只读：`DinoDiagnosticPresenter` 与 `CvDiagnosticPresenter` 不回写特征库；单图 CV 回写只经 `AnalysisPresenter`，且仅限非增强的全分辨率原图。
- 位图所有权归 `AnalysisResultCache`、presenter 或平台展示层；presenter 只读 cache 位图，替换自有位图时显式释放。
- DINO 源只随 `PhotoViewerEdition=ai` 编译；标准版保留 CV 诊断路径。
