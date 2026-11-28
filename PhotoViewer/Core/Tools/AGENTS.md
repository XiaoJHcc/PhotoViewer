# Core/Tools — 辅助工具服务

> 模块内手册。对应的 UI 在 [ViewModels/Tools/AGENTS.md](../../ViewModels/Tools/AGENTS.md) 工具页。

`namespace PhotoViewer.Core.Tools`

| 文件 | 模块 | 职责 |
|---|---|---|
| [PhotoStatsService.cs](PhotoStatsService.cs) | 照片数据统计服务 | 递归扫描多文件夹，读取等效焦距与星级并导出 CSV（TOOLS-07）；仅 Windows。 |

统计导出只读：不修改照片、XMP、评分或数据库。
