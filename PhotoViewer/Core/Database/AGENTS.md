# Core/Database — 照片资产、特征缓存与 I/O 缓存

> 模块内手册。批量索引、单图懒加载与清库流程见 [architecture.md](../../../Design/architecture.md) §5；
> 三表字段见 [§5.4 AI 特征提取与持久化](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引)。

`namespace PhotoViewer.Core.Database`

三个库物理分离，均位于应用数据目录（`SettingsPathHelper` 基准目录）：`library.db` 是永久用户资产，`features.db` 与 `io_cache.db` 可随时清除重建。两个可重建库都禁止探测、迁移或删除其他库文件；`PhotoDatabase.DeleteDatabaseAsync` 只作用于当前特征库路径。

| 文件 | 职责 |
|---|---|
| [PhotoLibraryDatabase.cs](PhotoLibraryDatabase.cs) | 永久资产库 `library.db`：`photo_assets` / `photo_identities` / `photo_name_aliases` / `asset_ratings` / `rating_sync_log`。严格 `PRAGMA user_version` 向前增量迁移，迁移前在同目录生成 `.v{源版本}.bak` 在线备份；高版本进入受控不可用态并抛 `UserFacingException`；无删库路径。 |
| [PhotoDatabase.cs](PhotoDatabase.cs) | 可重建特征缓存 `features.db`：`photos` 身份/EXIF/评分/CV、`photo_features` CLS、`photo_patches` patch。生产默认路径为 `features.db`；默认目录内已有的旧名 `photos.db` 在初始化时经 SQLite 在线备份迁移。写入经写入闸与代际门控，清库后旧代际写入丢弃；标准版不提供清库入口。 |
| [PhotoFingerprint.cs](PhotoFingerprint.cs) | 文件名 + 拍摄时间 + 亚秒毫秒的规范化 SHA1；同次曝光多格式同指纹，作为 `photo_identities.legacy_fingerprint` 的兼容键。 |
| [IoMetadataCacheDatabase.cs](IoMetadataCacheDatabase.cs) | 可重建 I/O 加速缓存 `io_cache.db`：按 `(storage_id, size, mtime_ticks)` 存元数据 payload，支持按键失效、按存储引用失效与整表清空。库文件在首次实际写入时才创建，无库读取/失效为空操作。 |

**身份解析**：`PhotoLibraryDatabase.ResolveAssetAsync` 在单个立即事务内读取候选、调用 `PhotoIdentityMatcher.Match`，唯一命中时 `Enrich` 补齐空列并登记改名别名，无命中才创建新资产；`Ambiguous` / `Unidentifiable` 不落库。`asset_id` 使用 UUIDv7；身份库只补空列，不覆盖已有非空真值。`capture_wall_time` 可为 NULL，用于只靠 L1 强唯一键识别的无墙钟资产。

**星级与审计**：`asset_ratings` 区分 `Missing`（显式清除，`rating_value` 为 NULL）、`Rated`（0..5）与 `Rejected`（-1）；首次写入 `revision=1`，之后每次更新递增。`origin_kind` 取 `manual` / `sync_import` / `ptp_rate`。同步结果逐条写入 `rating_sync_log`。

**连接纪律**：`journal_mode=WAL` 是库级持久设置，只在各库 `Initialize` / 重建的单连接上写一次；每条连接统一设 `PRAGMA busy_timeout=5000; foreign_keys=ON;`，`library.db` 另设 `synchronous=FULL`，特征库与 `io_cache.db` 用 `synchronous=NORMAL`。禁止在每条新连接上写 `journal_mode`：并发连接会互相抢库锁（`SQLITE_BUSY` 重试），大图库里表现为面板/索引长时间卡死。`FindSimilarAsync` 等批量读受连接池上限约束，调用方必须自带并发度上限。

**特征库写入与清库**：所有特征库写入经单一写入闸串行提交；批量索引、单图 CLS 回写、单图 CV 回写与评分快照在计算前捕获写入代际，提交时门面复核，库已重置则丢弃。`WriteSingleCvAsync` 是两版共用的单图 CV 回写入口，只更新 `cv_grid` / spec / 显示朝向尺寸与基础身份列，已有 EXIF 与 rating 保留。物理写入区间登记 `DiskWriteTracker`，供宿主退出有界等待。批量入库与单图 CV 回写成功后在写闸外发布 `FeatureWritten`（带指纹与来源）；`DeleteDatabaseAsync` 在同一写闸与初始化锁内推进代际、清池、删本库三文件并重建空库，锁外发布 `DatabaseReset`；进程内派生缓存各自订阅事件失效，特征库门面不反向引用 AI 缓存。

`io_cache.db` 的 `user_version` 不一致时整库重建；`features.db` 启动时检测旧 schema（`feature_vector` / `heatmap` 列残留，或缺 `cv_image_width/height`，或缺 `focal_length`）自动删库重建。两者的重建都只触碰自身文件。
