# 照片身份与三库持久化规范（IDEN / DATA）

**意图**：建立零启发式的跨目录、跨格式、跨改名确定性照片身份体系，并将永久用户资产（`library.db`）、可重建 AI/CV 特征缓存（`features.db`）与可重建 I/O 元数据加速缓存（`io_cache.db`）物理隔离，从数据结构层面杜绝缓存清理误伤用户资产及 SQLite 并发锁死。

## 第一部分：确定性照片身份（IDEN）

### IDEN-01 确定性探针与规范化 · 必须

- **规则意图 / 不变量**：`PhotoIdentityProbe` 是不可变值对象，仅承载可直接验证的相机拍摄客观事实，并通过 `PhotoIdentityText` 保证内存匹配与数据库检索使用完全一致的规范化口径。
- **触发与边界**：
  - `CaptureWallTime` 仅采信 EXIF `DateTimeOriginal` 或协议枚举提供的真实拍摄时间，截断至秒精度并统一置为 `DateTimeKind.Unspecified`。
  - `CaptureTzOffset` 仅采信规范时区偏移并格式化为 `±HH:mm`（超出 ±14 小时或格式非法置 `null`）。
  - `CaptureSubSec` 提取前 3 位 ASCII 数字并右补零至 3 位毫秒字符串；无数字则置 `null`。
  - `CameraMake` 与 `CameraModel` 执行 `trim + 大写`；`CameraSerial` 执行 `trim`；`OriginalStem` 去路径、去扩展名后转小写；`PtpUmid`、`ImageUniqueId` 与 `LegacyFingerprint` 执行 `trim + 小写`。
  - 光学曝光参数整数化存储：`FocalLengthX100`、`ApertureX100`、`ExposureUs`、`Iso`。
- **并发 / 故障语义与禁止事项**：
  - **严禁时间回退**：绝不允许使用文件修改时间（`ModifiedDate`）、文件系统创建时间、文件名日期猜测或图像解码时间回填 `CaptureWallTime`。
  - **全零占位过滤**：`PhotoIdentityText.HasNonZeroIdentifier` 判定不含任何非零字母数字的唯一串（如全 `0` UUID/UMID）及 `ShutterCount <= 0` 均视为相机占位符，禁止作为强唯一键参与匹配。

### IDEN-02 零启发式 L1–L3 匹配阶梯 · 必须

- **规则意图 / 不变量**：`PhotoIdentityMatcher.Match` 对去重后的候选集（同一 `AssetId` 只计一次）严格按确定性阶梯执行匹配，宁可判为歧义或不可识别，绝不猜测归并。
- **触发与边界**：
  - **前提门控（L4 不可识别）**：既无 `CaptureWallTime` 又无 L1 强唯一键（`HasValidCaptureIdentity == false`）的探针，直接返回 `Unidentifiable`，拒绝跨目录/跨文件关联。
  - **L1 强唯一键（`ExactUnique`）**：满足以下任一即命中：
    1. 双方均有非零 `PtpUmid` 且相等；
    2. 双方均有非零 `CameraSerial` 且相等，同时均有非零 `ImageUniqueId` 且相等；
    3. 双方均有非零 `CameraSerial` 且相等，同时均有正整数 `ShutterCount` 且相等。
  - **L2 完整拍摄签名（`FullSignature`）**：需要有效 `CaptureWallTime`，且满足：同墙钟秒值 + 同 `OriginalStem` 或命中候选已登记别名（`photo_name_aliases`）+ 双方均有值的字段（`CameraModel`、`CameraSerial`、`CaptureSubSec`）均一致（允许单侧缺失互补，如无亚秒边与有亚秒边互补）。
  - **L3 改名精确签名（`RenamedExact`）**：需要有效 `CaptureWallTime`，且满足：同墙钟 + 双方均有且相等的 3 位亚秒 + 双方均有且相等的 `CameraModel` + 双方有值时一致的 `CameraSerial` + 四项曝光签名（`FocalLengthX100`、`ApertureX100`、`ExposureUs`、`Iso`）双方均有值项全一致。
  - 各层级内部均统计命中候选数：恰好 `1` 个命中并返回对应结果；`> 1` 个命中立即返回 `Ambiguous`，终止向下一层降级；L1 无命中且缺 `CaptureWallTime` 返回 `NoMatch`；全部层级均唯一无命中返回 `NoMatch`。
- **并发 / 故障语义与禁止事项**：
  - **严禁启发式归并**：禁止 DINO/视觉相似度、模糊文件名（如前缀相似/流水号差值）、±1 秒容差时间窗或 `Ambiguous` 候选挑一参与身份匹配。
  - `Ambiguous` 与 `Unidentifiable` 均属于禁止自动写入状态，不得用于创建资产或自动写入星级。

### IDEN-03 只增不覆 `Enrich` 原则 · 必须

- **规则意图 / 不变量**：在生命周期中多次遇到同一资产（如先接触裁剪/精简 EXIF 副片，后接触完整主片/RAW）时，只补全空白证据而不破坏既有事实。
- **触发与边界**：
  - 仅当匹配结果为唯一命中（`ExactUnique`、`FullSignature` 或 `RenamedExact`）时，调用 `PhotoIdentityProbe.Enrich(stored, incoming)` 合并字段。
  - 对每个列，若 `stored` 已有有效值则原样保留；仅当 `stored` 为 `null`/空（或无效占位）时才采纳 `incoming` 的值。
  - 若 `incoming.OriginalStem` 非空、不同于合并后的主 `OriginalStem` 且尚未存在于别名集合，则向 `photo_name_aliases` 登记新别名。
- **并发 / 故障语义与禁止事项**：
  - 严禁因后读取的伴侣文件缺少部分字段或带有不同修饰值而覆写已有非空身份列，也不得覆盖已有的 `OriginalStem` 主名。

### IDEN-04 身份解析事务性 · 必须

- **规则意图 / 不变量**：将身份查找、匹配判定、资产新建与信息补齐收敛至单次数据库原子边界，消除并发解析同一新照片时产生重复 `asset_id` 的竞态。
- **触发与边界**：
  - `PhotoLibraryDatabase.FindAssetAsync` 为严格只读操作，仅在浏览或同步预览规划阶段执行索引查询与 `Match`，不开启写事务、不新建资产、不执行 `Enrich`。
  - `PhotoLibraryDatabase.ResolveAssetAsync` 先在内存规范化探针；若属 `Unidentifiable` 直接短路返回，不申请写锁；否则开启单次 SQLite `IMMEDIATE` 事务，依次执行“索引加载候选 → `PhotoIdentityMatcher.Match` → 唯一命中原地 `Enrich` 与登记别名，或 `NoMatch` 时生成 `UUIDv7`（`Guid.CreateVersion7`）插入新资产”并提交。
- **并发 / 故障语义与禁止事项**：
  - `Ambiguous` 与 `Unidentifiable` 结果绝不允许落库建表；事务内发生异常必须完整回滚，不得留下孤立 `photo_assets` 主行或残缺别名记录。

### IDEN-05 双轨身份边界（`PhotoIdentityProbe` vs `PhotoFingerprint`） · 必须

- **规则意图 / 不变量**：明确划分跨设备用户资产身份与本地算法特征缓存键的职责边界，避免因设计目标不同导致资产错并或缓存失配。
- **触发与边界**：
  - **资产身份真源（`PhotoIdentityProbe` + `asset_id`）**：基于 L1–L3 确定性拍摄事实与 `UUIDv7` 资产标识，服务于 `library.db` 跨目录、跨格式、跨改名用户资产追踪与星级同步。
  - **特征缓存键（`PhotoFingerprint`）**：基于 `v1\0<filename_noext>\0<capture_time>\0<subsec>` 的 40 位小写 SHA1 哈希，仅服务于 `features.db` 与内存派生分析缓存（如 `DinoFeatureCache`、`AnalysisResultCache`）同次曝光 RAW+JPG/HEIF 共享特征检索，并作为 `photo_identities.legacy_fingerprint` 兼容检索列。
- **并发 / 故障语义与禁止事项**：
  - 严禁使用 `PhotoFingerprint`（尤其含外部回退时间或无序列号/曝光校验的哈希）代替 `PhotoIdentityMatcher` 归并用户资产或仲裁星级。
  - 仅在 `CaptureWallTime` 存在时才计算 `PhotoIdentityProbe.LegacyFingerprint`；缺拍摄时间的资产不得伪造指纹。

## 第二部分：三库持久化（DATA）

### DATA-01 三库物理隔离与生命周期分层 · 必须

- **规则意图 / 不变量**：按数据不可再生性与生命周期将持久化数据库物理拆分为三座独立 SQLite 文件，彻底隔离用户永久数据与可重建缓存的破坏半径。
- **触发与边界**：

| 数据库文件 | 门面类 | 存储内容与表结构 | 生命周期与清理权限 |
|---|---|---|---|
| `library.db` | `PhotoLibraryDatabase` | **永久用户资产**：`photo_assets`、`photo_identities`、`photo_name_aliases`、`asset_ratings`（三态 `Missing`/`Rated`/`Rejected` + 修订号 + 来源标记）、`rating_sync_log` | 永久保留，只做向前增量迁移；**严禁任何自动或手动删库/重建路径** |
| `features.db` | `PhotoDatabase` | **可重建 AI/CV 缓存**：`photos`（指纹、`rating` 训练快照、EXIF 4 列、`cv_grid`）、`photo_features`（CLS 纵表）、`photo_patches`（patch 纵表） | 可随算法/schema 不兼容或开发者清除入口整库重建自身 |
| `io_cache.db` | `IoMetadataCacheDatabase` | **可重建 I/O 加速缓存**：`io_metadata_cache`（主键 `(storage_id, size, mtime_ticks)` + payload） | 版本不匹配或损坏探测失败时整库删除重建自身 |

- **并发 / 故障语义与禁止事项**：
  - `PhotoDatabase` 与 `IoMetadataCacheDatabase` 的初始化、迁移与清库逻辑仅可操作各自显式路径对应的主库及 `-wal`/`-shm` 附属文件，严禁枚举目录并探测、迁移、覆盖或删除 `library.db`。

### DATA-02 Schema 版本与迁移纪律 · 必须

- **规则意图 / 不变量**：永久库迁移必须严格受控且可追溯，可重建库以版本号或算法标签达成无歧义失效。
- **触发与边界**：
  - `library.db` 必须通过 `PRAGMA user_version` 在单事务内按版本顺序严格向前增量迁移并更新版本号；若打开时检测到 `user_version` 高于当前支持版本，必须拒绝降级打开并抛出异常。`photo_identities.capture_wall_time` 允许为 `NULL` 以承载仅凭 L1 强唯一键识别的资产。
  - `features.db` 以 `model_id` 与 `cv_grid_spec` 承载算法版本失效（版本串不匹配即视为缓存未命中）；默认目录下存在旧版库名 `photos.db` 且尚无 `features.db` 时，必须在初始化锁保护下通过 SQLite 在线备份（`BackupDatabase`）写入 `.migrating` 临时文件并原子落位后再清理旧库；若备份失败则删净临时文件、保留 `photos.db` 并中止初始化。自定义/隔离路径不做自动改名探测。
  - `io_cache.db` 通过 `PRAGMA user_version` 校验，版本号不一致或读取失败时原子删库重建。
- **并发 / 故障语义与禁止事项**：
  - 严禁对 `library.db` 使用“检测不到预期列就删库重建”的简化逻辑；旧版 `features.db` 迁移未完成落位前不得删除源库 `photos.db`。

### DATA-03 SQLite 连接与并发纪律 · 必须

- **规则意图 / 不变量**：杜绝高频并发开连接引发库级写锁争用与 `SQLITE_BUSY` 假死，保证跨模块与跨进程读写的稳定性。
- **触发与边界**：
  - `PRAGMA journal_mode=WAL;` 仅在各库首次建库或删库重建阶段的单连接初始化内写入一次；持久化于数据库文件头中，之后普通连接自动继承。
  - 三座数据库（含 `PhotoLibraryDatabase`、`PhotoDatabase`、`IoMetadataCacheDatabase`）的每次打开连接必须统一配置连接级参数：`PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;`。
- **并发 / 故障语义与禁止事项**：
  - 严禁在每次业务查询或并发打开连接时重复执行 `PRAGMA journal_mode=WAL;`。
  - 写事务必须短小且纯数据操作，禁止在持有 SQLite 写锁期间执行图片解码、长链路文件流读取或等待 UI 线程。

### DATA-04 写入汇聚与清库原子性 · 必须

- **规则意图 / 不变量**：确保可重建特征库在清除或重建期间不会出现句柄占用失败或“删库后在途后台任务幽灵回写”。
- **触发与边界**：
  - 执行 `PhotoDatabase.DeleteDatabaseAsync` 前，调用编排方必须先取消并等待全部在途批量索引（`FolderFeatureIndexer`）及后台特征写入任务结束。
  - 门面方法在初始化独占锁内依次执行：重置已初始化标志、调用 `SqliteConnection.ClearAllPools()` 释放连接池文件句柄、删除主库及 `-wal`/`-shm`、重新建库并配置 WAL 与空表结构、恢复初始化状态。
  - 删库完成后必须统一触发全部注册进程内派生缓存全量失效（`DinoFeatureCache.InvalidateAll`、`ShakeFlagService.InvalidateAll`、`AnalysisResultCache.InvalidateAll`），确保界面徽标与分析瓦片即时刷新为空态。
- **并发 / 故障语义与禁止事项**：
  - 清除入口严禁触碰 `library.db` 与 `io_cache.db`；若未先排空在途写入而直接删库重建，视为违反并发安全契约。

### DATA-05 I/O 加速缓存一致性（`io_cache.db`） · 必须

- **规则意图 / 不变量**：保证磁盘文件发生变更或用户显式刷新时，加速缓存不会向元数据加载层返还陈旧内容。
- **触发与边界**：
  - 缓存读取严格按 `(storage_id, size, mtime_ticks)` 精确三元组匹配。
  - 每次用户显式刷新/打开（参见 [../spec/open.md](../spec/open.md) OPEN-08）以及本地元数据/星级物理写入成功完成后，必须按 `storage_id` 定向失效对应条目。
- **并发 / 故障语义与禁止事项**：
  - 在读路径未实际启用或接入生产读写事务之前，不得在活跃浏览或探测流程中无意义地触发 `io_cache.db` 空库建库或无效写入。

### DATA-06 特征库评分快照边界 · 必须

- **规则意图 / 不变量**：严格限制 `features.db` 中 `photos.rating` 列的用途，避免缓存副本反客为主污染真实星级状态。
- **触发与边界**：
  - `features.db` 中的 `photos.rating` 仅作为供离线训练流水线消费的只读快照（参见 [../spec/rating.md](../spec/rating.md) RATING-05）。
  - 仅在主屏幕或写入事务确认 `Applied` / `NoChange` 后按代表文件指纹尝试就地更新（`PhotoDatabase.UpdateRatingAsync`）；若该指纹尚未因特征提取入库，则静默跳过，绝不因评分而主动 `INSERT` 占位行。
- **并发 / 故障语义与禁止事项**：
  - 严禁将 `features.db` 的 `photos.rating` 用于产品界面显示、星级筛选、来源浮窗呈现或跨格式冲突仲裁。
  - 后台快照刷新必须支持取消且妥善响应库清零/重置边界，不得静默与清库操作产生竞态损坏。

### DATA-07 双版本共享与隔离规则 · 必须

- **规则意图 / 不变量**：保证标准版（`standard`）与 AI 版（`ai`）在同机并存或共享桌面目录时互不损坏持久数据（外部行为边界见 [../spec/editions.md](../spec/editions.md) EDITION-06）。
- **触发与边界**：
  - 移动端（iOS/iPadOS、Android）两版分别处于各自独立沙盒，各自持有独立的 `library.db`、`features.db` 与 `io_cache.db`，禁止跨包共享数据目录。
  - 桌面端（Windows、macOS）两版通过显式产品族共享目录访问通用数据库时，必须严格遵守 `ARCH-06` 与 `DATA-03` 的 WAL + `busy_timeout` 跨进程并发保护。
  - 标准版对 `features.db` 保持只读通用列及只读既有 CV 数据语义，不写入 DINO/CV 特征，不向用户暴露特征库清除入口。
- **并发 / 故障语义与禁止事项**：
  - 严禁标准版因自身不包含 DINO 能力或版本差异而删除、清空或重建共享目录中的 `features.db` 或 `photo_features`/`photo_patches` 表数据。
