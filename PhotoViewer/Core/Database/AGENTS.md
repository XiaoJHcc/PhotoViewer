# Core/Database — 照片资产、特征缓存与 I/O 缓存（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Database`。负责永久用户资产库（`library.db`）、可重建特征缓存（`features.db`）与可重建 I/O 元数据缓存（`io_cache.db`）的三库隔离与并发治理；上游见 [docs/backend-architecture.md](../../../docs/backend-architecture.md)、[00-architecture.md](../../../Design/backend/00-architecture.md)、[02-identity-db.md](../../../Design/backend/02-identity-db.md)（DATA-01–07）与 [architecture.md §5.4](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引)。

## 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Platform`。
- **主要消费方**：B2 `Core.Rating`（含 `.Sync`）、`Core.AI`；B3 `ViewModels.Analysis`、`ViewModels.Main`、`ViewModels.Settings`；B4 四端头工程、`PhotoViewer.Apple`。
- **硬边界**：禁止依赖 B2/B3/B4 与其他 B1 模块；特征入库与清库只通过 `PhotoDatabase.FeatureWritten`（`PhotoFeatureWriteNotice`）和 `DatabaseReset` 事件向 B2/B3 单向通知，门面不反向引用派生缓存。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [PhotoLibraryDatabase.cs](PhotoLibraryDatabase.cs) | 永久资产库 `library.db` 门面（partial 分部）：初始化、连接与 WAL/PRAGMA 治理、schema 创建、`PRAGMA user_version` 增量迁移（先同目录 `.v{源版本}.bak` 在线备份，高版本拒绝打开并抛 `UserFacingException`，无删库路径）、共享 SQL/时间辅助与公共 DTO。 |
| [PhotoLibraryDatabase.Identity.cs](PhotoLibraryDatabase.Identity.cs) | `PhotoLibraryDatabase` 身份分部：L1–L3 确定性身份查询与匹配、`ResolveAssetAsync`/`Enrich` 事务、候选加载、资产/身份/别名写入。 |
| [PhotoLibraryDatabase.Rating.cs](PhotoLibraryDatabase.Rating.cs) | `PhotoLibraryDatabase` 评分分部：星级读取/写入/批量查询、清除、同步审计与批处理事务、来源状态编解码。 |
| [PhotoDatabase.cs](PhotoDatabase.cs) | 可重建特征库 `features.db`：`photos`/`photo_features`/`photo_patches`；同根旧名 `photos.db` 初始化时在线备份迁移；写闸与代际门控（`PHOTOVIEWER_DINO` 控制 `DeleteDatabaseAsync`，标准版显式抛 `NotSupportedException`）。 |
| [PhotoFeatureWriteNotice.cs](PhotoFeatureWriteNotice.cs) | 特征库写入通知载荷：`FeatureWriteSource`（`None`/`BatchIndex`/`SingleCv`）与 `PhotoFeatureWriteNotice` 指纹/来源结构体。 |
| [IoMetadataCacheDatabase.cs](IoMetadataCacheDatabase.cs) | 可重建 I/O 加速缓存 `io_cache.db`：按 `(storage_id, size, mtime_ticks)` 存取序列化元数据；首次实际写入时惰性建库，无库读取/失效为空操作。 |

## 本模块硬约束

- **三库物理隔离**：默认路径只取自 `Core.Platform.AppDataRoot`；两个可重建库禁止枚举、迁移或删除其他库文件，`DeleteDatabaseAsync` 只触碰当前特征库主文件及 `-wal`/`-shm`。
- **身份解析与评分审计**：`ResolveAssetAsync` 在单次 `IMMEDIATE` 事务内执行查候选→`PhotoIdentityMatcher.Match`→`Enrich`（只补空列）与别名登记或新建 UUIDv7 资产，`Ambiguous`/`Unidentifiable` 不落库；`asset_ratings` 区分 `Missing`/`Rated`/`Rejected` 并递增 `revision`，逐条记 `rating_sync_log`。
- **SQLite 连接纪律**：`journal_mode=WAL` 仅在建库或重建的单连接上执行一次；每次开连接设 `busy_timeout=5000; foreign_keys=ON;`，`library.db` 用 `synchronous=FULL`，两可重建库用 `synchronous=NORMAL`；禁止每条连接重复写 `journal_mode`。
- **特征写闸、代际与通知**：所有写入经单一写闸串行提交并在计算前捕获代际、提交时复核。`WriteSingleCvAsync` 为两版共用单图 CV 入口（保留已有 EXIF 与 rating）。物理写入登记 `DiskWriteTracker`，批量/单图写成功在写闸外发布 `FeatureWritten`。`DeleteDatabaseAsync` 在写闸内推进代际、排空内部读租约并按 `DATA-04` 事务清空兼容库。提交后的空间回收允许延后，锁外发布 `DatabaseReset`。
- **Schema 自愈边界**：`features.db` 启动期缺关键列或残留旧列（`feature_vector`/`heatmap`/缺 `cv_image_width`/`cv_image_height`/`focal_length`）及 `io_cache.db` `user_version` 不匹配时仅自删重建；`capture_time` 缺失拒绝写入 `features.db`。
