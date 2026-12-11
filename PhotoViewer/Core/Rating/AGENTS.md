# Core/Rating — 全来源评分事务与星级同步（B2）

`namespace PhotoViewer.Core.Rating`（事务入口）；`Sync/` 子目录使用子命名空间 `PhotoViewer.Core.Rating.Sync`（星级同步计划与执行），同属 B2 `Core.Rating`。向下依赖 `Core.Library`（照片实体与分组）、`Core.Exif`（来源读取与容器写入）与 `Core.Storage`；不引用 `Core.AI`。

| 文件 | 职责 |
|---|---|
| [RatingService.cs](RatingService.cs) | 评分写入事务入口 `SetRatingAsync`，按 `PhotoGroup.Id` 串行；预检、固定顺序写、逆序补偿与写后回读；见 [RATING-01–06](../../../Design/spec/rating.md) / [架构 §5.3](../../../Design/architecture.md#53-评分与元数据同步)。 |
| [PhotoRatingCoordinator.cs](PhotoRatingCoordinator.cs) | 主屏评分协调器：请求序号与 latest-wins、组级库写闸、`library.db` 写后刷新、错误聚合、`features.db` 快照同步与只读来源补齐；界面只经端口回调（[APP-03](../../../Design/backend/07-settings-app.md)、[RSYNC-05](../../../Design/backend/03-exif-rating.md)）。 |
| [PhotoRatingCoordinatorPorts.cs](PhotoRatingCoordinatorPorts.cs) | 协调器端口：`IRatingGroupSource` / `IRatingSourceContext` / `IRatingSettings` / `IRatingProjectionSink`，由 B3 组合根实现。 |
| [Sync/RatingSyncWorkspaceBuilder.cs](Sync/RatingSyncWorkspaceBuilder.cs) | 星级同步工作区：扫描目标格式、收集磁盘真值与计划输入。 |
| [Sync/RatingSyncPlanner.cs](Sync/RatingSyncPlanner.cs) | 同步计划：目标行、待写项与执行前复核。 |
| [Sync/RatingSyncExecutor.cs](Sync/RatingSyncExecutor.cs) | 按计划执行写入、逐项结果与失败补偿。 |
| [Sync/RatingSyncModels.cs](Sync/RatingSyncModels.cs) | 计划/结果/状态模型。 |
| [Sync/MinimalXmpSidecarBuilder.cs](Sync/MinimalXmpSidecarBuilder.cs) | 最小 `.xmp` sidecar 构建。 |

## 硬约束

- **唯一写入口**：评分写回只经 `RatingService`；事务、补偿与结果状态以 RATING-01–06 为准。
- **按组串行**：同组请求串行，后到请求取代在途旧值；失败按逆序补偿并如实报告逐来源结果。
- **不越层**：星级数据库同步只经 B1 数据接口，不依赖 `Core.AI` 或界面层；界面投影经 `IRatingProjectionSink` 回调。
- **不可取消写盘**：物理写入区间与 `DiskWriteTracker` 语义由 `RatingService` 保持，协调器不包取消。
