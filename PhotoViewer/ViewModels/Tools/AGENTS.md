# ViewModels/Tools — 工具页 VM

> 模块内手册。工具窗口的入口、单例、只读边界、外壳落点与诊断生命周期见 [Design/spec/tools.md](../../../Design/spec/tools.md)。

`namespace PhotoViewer.ViewModels.Tools`

| 模块 | ViewModel | 职责 |
|---|---|---|
| **工具窗口首页** | [ToolsViewModel.cs](ToolsViewModel.cs) | 工具中心：落点/空状态、单例导航、当前文件联动与离页取消。 |
| **EXIF 详情页** | [ExifDetailViewModel.cs](ExifDetailViewModel.cs) | 伴侣文件切换（RAW 优先、惰性加载），表格几何取 `ExifTableGeometry`。 |
| **照片数据统计** | [PhotoStatsViewModel.cs](PhotoStatsViewModel.cs) | 多文件夹 + 通配符递归扫描并导出 CSV；仅 Windows（TOOLS-07）。 |
| **DINO 诊断页** | [DinoDebugViewModel.cs](DinoDebugViewModel.cs) | AI 版中性转发层：状态与操作来自 `DinoDiagnosticPresenter`。 |
| **CV 诊断页** | [CvDebugViewModel.cs](CvDebugViewModel.cs) | 标准版中性转发层：状态与操作来自 `CvDiagnosticPresenter`。 |

DINO/CV 两页按 `PhotoViewerEdition` 互斥：AI 版（`PHOTOVIEWER_DINO`）只暴露 DINO，标准版只暴露 CV。
统计服务在 [PhotoStatsService.cs](../../Core/Tools/PhotoStatsService.cs)。
