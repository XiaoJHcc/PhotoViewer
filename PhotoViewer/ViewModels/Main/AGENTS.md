# ViewModels/Main — 主屏视图模型

## 1. 定位与上游链接

本目录是四端原生壳共享的主屏视图模型：主图加载编排在 `Core/Image/PhotoLoadSession`，视口缩放与平移由原生壳持有，分析栏编排在 `ViewModels/Analysis/AnalysisPresenter`。

上游与相关文档：[架构 §5.2–§5.3 打开与评分](../../../Design/architecture.md#52-外部文件打开) · [架构 §5.6–§5.9 原生看图链路](../../../Design/architecture.md#56-macos-原生看图链路) · [OPEN](../../../Design/spec/open.md) · [FILM](../../../Design/spec/film.md) · [FILTER](../../../Design/spec/filter.md) · [SIM](../../../Design/spec/similarity.md) · [RATING](../../../Design/spec/rating.md) · [MENU](../../../Design/spec/menu.md) · [TOOLBAR](../../../Design/spec/toolbar.md) · [PhotoViewer.Shared](../../../PhotoViewer.Shared/AGENTS.md)

## 2. 代码索引

| 文件 | 职责 |
|---|---|
| [MainViewModel.cs](MainViewModel.cs) | 组合文件源、文件栏、控制栏、设置与工具 VM；维护当前/上一张、锚点高亮与评分/打开投影（SHELL-04、FILM-06、RATING-04）；评分事务经 `Core.Rating.PhotoRatingCoordinator`。 |
| [FolderHostPorts.cs](FolderHostPorts.cs) | 文件源对组合根的窄端口 `IFolderHost`：当前照片、设置、存储工厂、投影与失败上报。 |
| [OpenCoordinator.cs](OpenCoordinator.cs) | 外部打开的唯一消费者：按投递顺序串行打开，重复激活与失败上报各走固定入口（OPEN-06、STATE-02）。 |
| [FolderViewModel.cs](FolderViewModel.cs) | 文件/文件夹打开与 `AllFiles` 维护；首屏、空目录与目录不可用状态，事件驱动文件栏（OPEN-02–OPEN-04、STATE-05）；对组合根只经 `IFolderHost`，对文件栏只暴露 `IFolderSource`。 |
| [FolderAvailabilityMonitor.cs](FolderAvailabilityMonitor.cs) | 目录探活：`StorageProfile` 周期、单飞、网络卷失败容忍与前台闸；判定不可用即取消访问令牌并交文件源收口（STATE-05）。 |
| [FolderLoadStateProjection.cs](FolderLoadStateProjection.cs) | 目录加载状态投影：目录名、卡片星级就绪态与目录可用性的唯一状态与通知来源，文件源只转发。 |
| [FolderLoadSession.cs](FolderLoadSession.cs) | 单次打开的会话：租约、取消源与工作列表；枚举成功后一次提交快照并建立 sidecar 索引（OPEN-08）；后台元数据按当前图 → 可见胶片窗 → 其余排序，并随可见区滚动重排未开始项。 |
| [RatingSourcesViewModel.cs](RatingSourcesViewModel.cs) | 评分来源浮窗与星级弹窗的共享状态：按组内真实来源生成条目，写入后按结果关闭（RATING-04、RATING-07）。 |
| [PhotoMenuCatalog.cs](PhotoMenuCatalog.cs) | 主图上下文菜单唯一目录：给出项、分组与勾选态，各端只映射 `Id` 与分隔（MENU-01、MENU-02）。 |
| [ControlViewModel.cs](ControlViewModel.cs) | 控制栏命令集合与 EXIF 摘要项：按快捷键绑定与显隐顺序生成，文本走共享格式化（TOOLBAR-04、TOOLBAR-05）。 |
| [File/FilePanePorts.cs](File/FilePanePorts.cs) | 文件栏窄端口：`IFilePaneHost`（组合根实现）与 `IFolderSource`（文件源实现）。 |
| [File/FileViewModel.cs](File/FileViewModel.cs) | 文件栏容器：组合筛选条、缩略图列表与 AI 版相似面板，暴露分区与让位状态（FILTER-01、SIM-07）；只持窄端口。 |
| [File/FilterBarViewModel.cs](File/FilterBarViewModel.cs) | 排序方式/方向与星级筛选、相似面板开关；变化经事件通知下游（FILTER-02–FILTER-06）；排序枚举与投影同目录。 |
| [File/ThumbnailListViewModel.cs](File/ThumbnailListViewModel.cs) | 缩略图列表、可见区域与定位；上报有序淘汰排名，翻页方向驱动预取（FILM-01、FILTER-05）。 |
| [File/PrefetchPorts.cs](File/PrefetchPorts.cs) | 预取端口适配：把当前照片、筛选列表快照、翻页方向、分析栏可见性与五项设置投影给 `BitmapPrefetcher`，并承担分析栏缓存预热；当前照片取自 `IFilePaneHost`。 |
| [File/SimilarityPanelViewModel.cs](File/SimilarityPanelViewModel.cs) | 相似面板三态与覆盖率绑定；批量索引的租赁、退后台取消与进度汇总在 `Core.AI.FolderFeatureIndexSession`，本层只触发命令（SIM-01、SIM-06、SCOPE-01）。 |
| [File/PhotoListProjection.cs](File/PhotoListProjection.cs) | 格式过滤、同名合并、代表选择、星级筛选与排序的唯一实现，供列表与首图共用（FILTER-03、OPEN-04）。 |

## 3. 本模块硬约束

- 只持业务状态与命令；UI 类型与平台位图留在原生壳。
- 文件身份只比 `StorageItemId`（引用上的 `StorageId` 属性），被合并的伴侣文件经组映射到代表文件。
- 打开只经 `OpenCoordinator` 与 `FolderLoadSession`：后发请求作废旧结果，成功后一次提交快照。
- 筛选、排序、星级与同名合并只在 `PhotoListProjection` 收口，视图模型不各自重算。
- 评分事务归 `Core.Rating.PhotoRatingCoordinator`（写回、取代与库同步），本层只投影结果与事件。
- 子视图模型不持有 `MainViewModel`：`FolderViewModel` / `ToolsViewModel` / `ThumbnailListViewModel` / `SimilarityPanelViewModel` 经 `IFilePaneHost` / `IFolderSource` / `IFolderHost` 窄端口与组合根交互，组合根单向持有；同命名空间内 `ControlViewModel` / `RatingSourcesViewModel` / `OpenCoordinator` 仍保留组合根引用（`CoreContractCheck` 的 APP-03 断言锁死已解耦部分）。
- 相似聚类只在面板展开且文件栏可见时触发，收起即取消在途计算。
- 栏位显隐与命令由 VM 暴露，原生壳只做绑定与落位。

## 4. 延伸文档

- [Tools/CoreContractCheck](../../../Tools/AGENTS.md)：评分来源、文件投影与布局契约自检。
- [PhotoViewer.Web/AGENTS.md](../../../PhotoViewer.Web/AGENTS.md)：只依据 `Design/` 实现的浏览器参考壳。
