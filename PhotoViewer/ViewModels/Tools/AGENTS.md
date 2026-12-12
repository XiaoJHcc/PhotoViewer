# ViewModels/Tools — 工具页 VM

> 模块内手册。工具窗口的入口、单例、只读边界、外壳落点与诊断生命周期见 [Design/spec/tools.md](../../../Design/spec/tools.md)。

`namespace PhotoViewer.ViewModels.Tools`

| 模块 | ViewModel | 职责 |
|---|---|---|
| **组合根端口** | [ToolsHostPorts.cs](ToolsHostPorts.cs) | 工具页对主屏的窄端口 `IToolsHost`：当前照片/目录、安全写入模式与执行后主屏刷新。 |
| **工具窗口首页** | [ToolsViewModel.cs](ToolsViewModel.cs) | 工具中心：落点/空状态、单例导航、当前文件联动与离页取消；只持 `IToolsHost`。 |
| **EXIF 详情页** | [ExifDetailViewModel.cs](ExifDetailViewModel.cs) | 伴侣文件切换（RAW 优先、惰性加载），表格几何取 `ExifTableGeometry`。 |
| **DINO 诊断页** | [DinoDebugViewModel.cs](DinoDebugViewModel.cs) | AI 版中性转发层：状态与操作来自 `ViewModels/Analysis/DinoDiagnosticPresenter`。 |
| **CV 诊断页** | [CvDebugViewModel.cs](CvDebugViewModel.cs) | 标准版中性转发层：状态与操作来自 `ViewModels/Analysis/CvDiagnosticPresenter`。 |
| **星级同步页** | [RatingSyncViewModel.cs](RatingSyncViewModel.cs) | 矩阵式星级同步：目录作用域管理、后台扫描、纯内存 Dry-Run 计划、过滤、显式执行与主屏刷新（TOOLS-07）；主屏交互经 `IToolsHost`。 |

DINO/CV 两页按 `PhotoViewerEdition` 互斥：AI 版（`PHOTOVIEWER_DINO`）只暴露 DINO，标准版只暴露 CV。
