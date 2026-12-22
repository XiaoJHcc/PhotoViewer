# ViewModels/Main — 主屏与文件栏视图模型（B3）

## 1. 定位与上游链接

`namespace PhotoViewer.ViewModels.Main`（主屏组合根、目录/打开会话、控制栏、菜单与评分来源）· `namespace PhotoViewer.ViewModels.Main.File`（`File/` 子目录，文件栏、筛选条、缩略图列表、列表投影与相似面板）

四端原生壳共享的主屏业务编排层（主图加载会话在 `Core.Image`，分析栏状态机在 `ViewModels.Analysis`，视口变换由原生壳持有）。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（APP-01–03）· [Design/architecture.md §5.2–§5.9](../../../Design/architecture.md#52-外部文件打开) · [OPEN](../../../Design/spec/open.md) · [FILM](../../../Design/spec/film.md) · [FILTER](../../../Design/spec/filter.md) · [SIM](../../../Design/spec/similarity.md) · [RATING](../../../Design/spec/rating.md) · [MENU](../../../Design/spec/menu.md) · [TOOLBAR](../../../Design/spec/toolbar.md)

## 2. 依赖与消费边界

- **依赖**：`Main` 依赖 B0–B2（`Core.Design`、`Core.Diagnostics`、`Core.Platform`、`Core.Storage`、`Core.Database`、`Core.Decoding`、`Core.Exif`、`Core.Settings`、`Core.Library`、`Core.Image`、`Core.Rating`、`Core.Rating.Sync`、`Core.AI`）及 B3 `Bootstrap`、`ViewModels.Hosting`、`ViewModels.Settings`、`ViewModels.Tools`、`ViewModels.Main.File`；`Main.File` 仅向下依赖 Core（含 `Core.AI`、`Core.Image`、`Core.Library`）与 `ViewModels.Settings`。
- **主要消费方**：四端原生壳主屏、`PhotoViewer.Apple`、`PhotoViewer.Benchmark`（`StressFlipDriver`）、`Tools/CoreContractCheck`。
- **硬边界**：`CoreContractCheck`（APP-03）锁死 `ViewModels.Main.File → ViewModels.Main` 类型边为 0，且 `FolderViewModel` / `ThumbnailListViewModel` / `SimilarityPanelViewModel` 不持有 `MainViewModel` 成员或构造参数；子模块只经 `IFolderHost` / `IFolderSource` / `IFilePaneHost` / `IToolsHost` 交互。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [MainViewModel.cs](MainViewModel.cs) | 主屏组合根：连接文件源、文件栏、控制栏、设置与工具 VM；维护当前/上一张、锚点高亮、评分协调与外部打开/工具/文件栏窄端口实现；显式实现 `IRawDevelopMetadataRefreshSink` 转发评分协调器。 |
| [FolderHostPorts.cs](FolderHostPorts.cs) | 文件源窄端口 `IFolderHost`：当前照片、设置、存储工厂、列表投影与失败上报。 |
| [OpenCoordinator.cs](OpenCoordinator.cs) | 外部打开唯一消费者：按投递顺序串行消费 `OpenRequestChannel`，重复激活与失败上报各走固定入口。 |
| [FolderViewModel.cs](FolderViewModel.cs) | 文件/文件夹打开与刷新入口、快照提交与文件选中编排；对组合根走 `IFolderHost`，对文件栏实现 `IFolderSource`。 |
| [FolderViewModel.Availability.cs](FolderViewModel.Availability.cs) | 目录可用性状态与错误投影、探活监控、恢复入口及不可用时的单图回退。 |
| [FolderViewModel.Session.cs](FolderViewModel.Session.cs) | `FolderLoadSession` 交接与生命周期、后台元数据/评分库补齐与刷新辅助。 |
| [FolderAvailabilityMonitor.cs](FolderAvailabilityMonitor.cs) | 目录探活：`StorageProfile` 周期、单飞、网络卷容忍与前台闸；判定不可用即取消访问令牌并交文件源收口。 |
| [FolderLoadStateProjection.cs](FolderLoadStateProjection.cs) | 目录加载状态投影：目录名、卡片星级就绪态与目录可用性的唯一状态与通知来源。 |
| [FolderLoadSession.cs](FolderLoadSession.cs) | 单次打开会话：持有存储访问租约、取消源与工作列表；枚举后一次性提交快照、建 sidecar 索引并按当前图 → 可见区重排元数据扫描。 |
| [RatingSourcesViewModel.cs](RatingSourcesViewModel.cs) | 评分来源浮窗与星级弹窗状态：按组内真实来源生成条目，写入后按结果关闭。 |
| [PhotoMenuCatalog.cs](PhotoMenuCatalog.cs) | 主图上下文菜单唯一目录：定义项、分组、勾选态与分享选项，各端只映射 `Id` 与分隔。 |
| [ControlViewModel.cs](ControlViewModel.cs) | 控制栏命令集合与 EXIF 摘要项：按快捷键绑定与显隐顺序生成，文本走共享格式化。 |
| [File/FilePanePorts.cs](File/FilePanePorts.cs) | 文件栏窄端口：`IFilePaneHost`（组合根实现）与 `IFolderSource`（文件源实现）。 |
| [File/FileViewModel.cs](File/FileViewModel.cs) | 文件栏容器：组合筛选条、缩略图列表与（AI 版）相似面板，暴露分区与让位状态。 |
| [File/FilterBarViewModel.cs](File/FilterBarViewModel.cs) | 排序方式/方向、星级筛选与相似面板开关；变化经事件通知下游。 |
| [File/ThumbnailListViewModel.cs](File/ThumbnailListViewModel.cs) | 缩略图列表、可见区与定位；上报有序淘汰排名，翻页方向驱动预取。 |
| [File/PrefetchPorts.cs](File/PrefetchPorts.cs) | 预取端口适配：把当前图、可见列表快照、翻页方向、分析栏可见性与五项设置投影给 `BitmapPrefetcher`，并承担分析栏预热。 |
| [File/SimilarityPanelViewModel.cs](File/SimilarityPanelViewModel.cs) | **仅 AI 版**：相似面板三态与覆盖率绑定；触发聚类与 `FolderFeatureIndexSession` 批量索引命令。 |
| [File/PhotoListProjection.cs](File/PhotoListProjection.cs) | 格式过滤、同名合并、代表选择、星级筛选与排序的唯一纯实现（`SettingsRatingPolicySource` 同在此）。 |

## 4. 本模块硬约束与延伸文档

- **纯状态与身份比较**：只持业务状态与命令，UI 控件与原生位图留在原生壳；文件身份只比 `StorageItemId`（`StorageId`），伴侣经组映射到代表文件。
- **原子打开与唯一投影**：打开只经 `OpenCoordinator` 与 `FolderLoadSession`，失败或取消不破坏现有列表；筛选、排序、星级与同名合并只在 `PhotoListProjection` 收口。
- **业务下沉**：评分事务归 `Core.Rating.PhotoRatingCoordinator`；相似聚类只在面板展开且文件栏可见时触发，收起即取消；工作区释放严禁关停进程级设施。
- **延伸文档**：[PhotoViewer.Shared](../../../PhotoViewer.Shared/AGENTS.md) · [Tools/CoreContractCheck](../../../Tools/AGENTS.md) · [PhotoViewer.Web/AGENTS.md](../../../PhotoViewer.Web/AGENTS.md)
