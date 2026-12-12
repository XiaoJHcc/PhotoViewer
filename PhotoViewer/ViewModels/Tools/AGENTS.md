# ViewModels/Tools — 工具窗口视图模型（B3）

## 1. 定位与上游链接

`namespace PhotoViewer.ViewModels.Tools`

独立单例工具窗口的共享视图模型层：工具页导航外壳、EXIF 详情、CV/DINO 诊断转发页与矩阵式星级同步页。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/03-exif-rating.md](../../../Design/backend/03-exif-rating.md)（RSYNC-01–05）· [Design/backend/06-ai-analysis.md](../../../Design/backend/06-ai-analysis.md)（AI-06）· [Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（APP-03）· [Design/spec/tools.md](../../../Design/spec/tools.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Diagnostics`、`Core.Platform`、`Core.Storage`；B1 `Core.Exif`；B2 `Core.Library`、`Core.Rating.Sync`、`Core.AI`；B3 `ViewModels.Analysis`。
- **主要消费方**：四端原生工具窗口、`ViewModels.Main`（`MainViewModel` 构造并实现 `IToolsHost`）、`Tools/CoreContractCheck`。
- **硬边界**：`CoreContractCheck` 的 `APP-03` 断言锁死 `ViewModels.Tools → ViewModels.Main*` 类型边为 0；`ToolsViewModel` 与 `RatingSyncViewModel` 只持窄端口 `IToolsHost`，严禁持有或引用 `MainViewModel`。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [ToolsHostPorts.cs](ToolsHostPorts.cs) | 工具页对主屏组合根的窄端口 `IToolsHost`：当前照片/目录、安全写入模式与同步后主屏刷新。 |
| [ToolsViewModel.cs](ToolsViewModel.cs) | 工具窗口中心：落点/空状态、单例导航、当前文件联动与离页取消；按版别创建 CV 或 DINO 诊断页。 |
| [ExifDetailViewModel.cs](ExifDetailViewModel.cs) | EXIF 详情页：伴侣文件切换（RAW 优先、惰性加载），表格几何取 `ExifTableGeometry`。 |
| [CvDebugViewModel.cs](CvDebugViewModel.cs) | 标准版 CV 诊断转发层：状态与操作委派给 `ViewModels.Analysis.CvDiagnosticPresenter`。 |
| [DinoDebugViewModel.cs](DinoDebugViewModel.cs) | **仅 AI 版**：AI 版 DINO 诊断转发层：状态与操作委派给 `ViewModels.Analysis.DinoDiagnosticPresenter`。 |
| [RatingSyncViewModel.cs](RatingSyncViewModel.cs) | 星级矩阵同步页：目录作用域管理、后台扫描、纯内存 Dry-Run 规划、过滤、显式执行与经 `IToolsHost` 刷新主屏。 |

## 4. 本模块硬约束

- **版别互斥**：AI 版（`PHOTOVIEWER_DINO`）暴露 `DinoDebugViewModel`，标准版编译排除 `DinoDebugViewModel.cs` 并暴露 `CvDebugViewModel`。
- **诊断页只读与离页取消**：`CvDebugViewModel` / `DinoDebugViewModel` 只做只读诊断转发，不触发特征库写入；切换页面或关闭工具窗取消在途扫描或诊断计算（已进入的不可取消写盘区间按 `RSYNC-04` 完成后结束）。
- **只经端口回请求**：工具页与主屏列表、评分策略、同步后刷新之间全部经 `IToolsHost` 通信，不直接访问主屏文件源或设置实例。
