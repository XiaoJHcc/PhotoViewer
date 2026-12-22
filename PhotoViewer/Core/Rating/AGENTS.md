# Core/Rating — 全来源评分事务与星级同步（B2）

## 1. 定位与上游链接

`namespace PhotoViewer.Core.Rating`（事务入口与主屏协调器）· `namespace PhotoViewer.Core.Rating.Sync`（`Sync/` 子目录，星级同步工作区、规划与执行）

全来源评分写入事务、主屏评分协调及跨目录矩阵星级同步引擎。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/03-exif-rating.md](../../../Design/backend/03-exif-rating.md)（EXIF-04、RSYNC-01–05）· [Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（APP-03）· [Design/spec/rating.md](../../../Design/spec/rating.md) · [Design/architecture.md §5.3](../../../Design/architecture.md#53-评分与元数据同步)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Platform`、`Core.Storage`；B1 `Core.Database`、`Core.Exif`、`Core.Settings`、`Core.Storage.IO`；B2 `Core.Library`（`Sync/` 不依赖 `Core.Library` 与 `Core.Settings`）。
- **主要消费方**：B3 `ViewModels.Main`（`MainViewModel`、`RatingSourcesViewModel`）、`ViewModels.Tools`（`RatingSyncViewModel`、`IToolsHost`）及四端原生壳。
- **硬边界**：`CoreContractCheck` 的 `APP-03` 断言锁死 `Core.Rating` 与 `Core.Rating.Sync` 零引用 `Core.AI` 与 `ViewModels*`；主屏协调器只经窄端口回调界面。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [RatingService.cs](RatingService.cs) | 评分写入事务入口 `SetRatingAsync`：按 `PhotoGroup.Id` 串行、STOR-09 物理锁与锁内目标集合复核重试、预检、固定写序、逆序补偿与写后回读。 |
| [PhotoRatingCoordinator.cs](PhotoRatingCoordinator.cs) | 主屏评分协调器公开编排：请求序号与 latest-wins 取代闸、组解析、写后真值刷新与状态投影、`RefreshAfterSidecarWriteAsync`（调色 sidecar 写后先锁内等待在途评分写代际清空再分配刷新代际，链接调用方与目录令牌脱离索引后台重读与代际守卫发布，索引经 `RatingSidecarIndex.Replace` 原子替换）。 |
| [PhotoRatingCoordinator.Execution.cs](PhotoRatingCoordinator.Execution.cs) | 协调器执行层：文件评分事务、`library.db` 写库与只读回退、`features.db` 评分快照同步、只读来源补齐与失败恢复。 |
| [PhotoRatingCoordinatorPorts.cs](PhotoRatingCoordinatorPorts.cs) | 协调器端口：`IRatingGroupSource` / `IRatingSourceContext` / `IRatingSettings` / `IRatingProjectionSink`，由 B3 组合根实现。 |
| [Sync/RatingSyncWorkspaceBuilder.cs](Sync/RatingSyncWorkspaceBuilder.cs) | 星级同步工作区（`Sync`）：扫描目标作用域、L1–L3 身份归并逻辑行与收集磁盘/库真值。 |
| [Sync/RatingSyncPlanner.cs](Sync/RatingSyncPlanner.cs) | 纯内存同步规划器（`Sync`）：零 I/O 计算目标行、待写项、冲突计数与执行前规划。 |
| [Sync/RatingSyncExecutor.cs](Sync/RatingSyncExecutor.cs) | 同步执行器（`Sync`）：按显式勾选目标加物理锁复用安全写入或新建最小 `.xmp`（含回读失败清理本次新建）、批量写库。 |
| [Sync/RatingSyncModels.cs](Sync/RatingSyncModels.cs) | 星级同步作用域、列、行匹配、冲突策略、计划与执行结果模型（`Sync`）。 |
| [Sync/MinimalXmpSidecarBuilder.cs](Sync/MinimalXmpSidecarBuilder.cs) | 最小 `.xmp` sidecar 构建器（`Sync`）：仅在显式勾选且无内嵌包时按原子写创建。 |

## 4. 本模块硬约束

- **唯一写入口**：主屏评分写回只经 `RatingService`；事务预检、固定写序与结果状态以 EXIF-04 与 RATING-01–06 为准。
- **按组串行、物理锁与不可取消写盘**：同组请求串行，入闸后、`SetRatingAsync` 前做 latest-wins 取代；物理写方共用 `StorageWriteLock`（STOR-09），覆盖目标复核、预检、提交、回读与补偿；`RatingService` 锁内目标集合变化时释放重试、等锁取消返回 `Canceled`；`RatingSyncExecutor` 新建以本地预期子文件 ID 加锁且与 `WriteSidecar` 同键，回读失败经目录新句柄复核修订与完整字节均一致才删除本次新建文件。物理写盘与补偿由 `DiskWriteTracker` 登记，区间不可取消。
- **纯内存规划与显式目标**：`RatingSyncPlanner` 严禁任何磁盘或数据库 I/O；`RatingSyncExecutor` 只写显式勾选列，不修改 `Ambiguous` 行与未勾选目标。
- **不越层与失效扇出**：星级数据库同步只经 B1 `PhotoLibraryDatabase`/`PhotoDatabase`；写入成功后按受影响 `StorageId` 失效 `io_cache.db` 与会话元数据缓存，并经端口触发投影刷新。
