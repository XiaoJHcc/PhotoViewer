# 照片身份与三库持久化规范（IDEN / DATA）

**意图**：建立零启发式的跨目录、跨格式、跨改名确定性照片身份体系，并将永久用户资产（`library.db`）、可重建 AI/CV 特征缓存（`features.db`）与可重建 I/O 元数据加速缓存（`io_cache.db`）物理隔离，从数据结构层面杜绝缓存清理误伤用户资产及 SQLite 并发锁死。

## 1. 确定性照片身份（IDEN）

### IDEN-01 确定性探针与规范化 · 必须

- **意图**：`PhotoIdentityProbe` 是只承载可直接验证的拍摄客观事实的不可变值对象；`PhotoIdentityText` 保证内存匹配与数据库检索使用同一规范化口径。
- **规则**：
  - `CaptureWallTime` 只采信 EXIF `DateTimeOriginal` 或协议提供的真实拍摄时间，截断至秒并置为 `DateTimeKind.Unspecified`，不做时区换算。
  - `CaptureTzOffset` 只采信规范偏移并格式化为 `±HH:mm`；超出 ±14 小时或格式非法置 `null`。
  - `CaptureSubSec` 取前 3 位 ASCII 数字，不足右补零；无数字置 `null`。
  - `CameraMake`、`CameraModel` 执行 `trim + 大写`；`CameraSerial` 执行 `trim`；原始文件名进入领域时只去一次路径与最后一级扩展名得到 `OriginalStem`（如 `DSC.001.jpg` → `dsc.001`），对已规范化的 `OriginalStem` 与别名执行 `trim + 小写` 且必须对任意次往返幂等，不得二次剥离点号后缀；`PtpUmid`、`ImageUniqueId`、`LegacyFingerprint` 执行 `trim + 小写`。
  - 曝光参数整数化：`FocalLengthX100`、`ApertureX100`、`ExposureUs`、`Iso`。
- **禁止与故障**：
  - 禁止以文件修改时间、创建时间、文件名日期猜测或解码时间回填 `CaptureWallTime`。
  - 不含任何非零字母数字的唯一串（全 `0` UUID/UMID）与 `ShutterCount <= 0` 视为相机占位符，不得作为强唯一键参与匹配。

### IDEN-02 零启发式 L1–L3 匹配阶梯 · 必须

- **意图**：`PhotoIdentityMatcher.Match` 对去重后的候选集（同一 `AssetId` 只计一次）按确定性阶梯匹配，宁可判为歧义或不可识别，绝不猜测归并。
- **规则**：
  - **前提门控**：既无 `CaptureWallTime` 又无 L1 强唯一键的探针直接返回 `Unidentifiable`。
  - **L1 强唯一键（`ExactUnique`）**，满足任一即命中：
    1. 双方均有非零 `PtpUmid` 且相等；
    2. 双方均有非零 `CameraSerial` 且相等，且均有非零 `ImageUniqueId` 且相等；
    3. 双方均有非零 `CameraSerial` 且相等，且均有正 `ShutterCount` 且相等。
  - **L2 完整拍摄签名（`FullSignature`）**：同墙钟秒值 + 同 `OriginalStem` 或命中候选已登记别名 + 双方均有值的 `CameraModel`、`CameraSerial`、`CaptureSubSec` 一致（允许单侧缺失）。
  - **L3 改名精确签名（`RenamedExact`）**：同墙钟 + 双方均有且相等的亚秒 + 双方均有且相等的 `CameraModel` + 双方有值时一致的 `CameraSerial` + 四项曝光签名双方均有值项全一致。
  - 每层统计命中数：恰为 `1` 返回该层结果；`> 1` 立即返回 `Ambiguous` 并不再降级；L1 无命中且缺 `CaptureWallTime` 返回 `NoMatch`；全部层级无命中返回 `NoMatch`。
- **禁止与故障**：
  - 禁止视觉相似度、模糊文件名、时间容差窗或从 `Ambiguous` 候选中挑选参与身份匹配。
  - `Ambiguous` 与 `Unidentifiable` 不得用于创建资产或自动写入星级。

### IDEN-03 只增不覆 `Enrich` · 必须

- **意图**：多次遇到同一资产（先精简 EXIF 副片、后完整主片/RAW）时只补全空白证据，不破坏既有事实。
- **规则**：
  - 仅唯一命中（`ExactUnique`、`FullSignature`、`RenamedExact`）时执行 `PhotoIdentityProbe.Enrich(stored, incoming)`：每列 `stored` 已有有效值则保留，仅空值或占位值采纳 `incoming`。
  - `incoming.OriginalStem` 非空、不同于主 `OriginalStem` 且不在别名集合时，登记到 `photo_name_aliases`。
- **禁止与故障**：
  - 禁止因后读文件缺字段或修饰值不同而覆写已有非空身份列或主 `OriginalStem`。

### IDEN-04 身份解析事务性 · 必须

- **意图**：查找、匹配、新建与补齐收敛到单次数据库原子边界，消除并发解析同一新照片产生重复 `asset_id` 的竞态。
- **规则**：
  - `FindAssetAsync` 严格只读：只做索引查询与 `Match`，不开写事务、不新建、不 `Enrich`。
  - `ResolveAssetAsync` 先在内存规范化探针，`Unidentifiable` 直接返回而不申请写锁；否则在单次 `IMMEDIATE` 事务内依次执行：加载候选 → `Match` → 唯一命中则 `Enrich` 与登记别名，`NoMatch` 则以 `Guid.CreateVersion7` 插入新资产 → 提交。
- **禁止与故障**：
  - `Ambiguous` 与 `Unidentifiable` 不落库；事务内异常完整回滚，不留孤立 `photo_assets` 行或残缺别名。

### IDEN-05 双轨身份边界与指纹口径 · 必须

- **意图**：区分跨设备用户资产身份与本地特征缓存键，并定死指纹输入口径，使其跨机器、跨时区稳定。
- **规则**：
  - **资产身份**：`PhotoIdentityProbe` + `asset_id`（UUIDv7），服务于 `library.db` 的资产追踪与星级同步。
  - **特征缓存键**：`PhotoFingerprint = lower_hex(SHA1(UTF8("v2\0" + stem + "\0" + time + "\0" + subsec)))`，只服务于 `features.db` 与进程内派生分析缓存，以共享同次曝光 RAW+JPG/HEIF 的特征。
    - `stem`：仅在原始文件名进入入口时剥离一次扩展名，指纹计算本身只做 `trim + ToLowerInvariant`，不二次去扩展名（多点文件名 `DSC.001.jpg` 与 `DSC.002.jpg` 保持独立键，并与历史 `v1` 缓存自然隔离）；
    - `time`：优先 EXIF 拍摄墙钟，按原值格式化为 `yyyy-MM-ddTHH:mm:ss`（不做时区换算）；无 EXIF 拍摄时间时统一回退文件修改时间（先转为 UTC 再格式化）；两者皆无则视为无法计算指纹，不写入 `features.db`；
    - `subsec`：同 `IDEN-01` 的 3 位规则，无则空串。
  - `photo_identities.legacy_fingerprint` 只由真实拍摄墙钟计算（不含修改时间回退），作为兼容检索列。永久库存量行与别名无损保留，对历史上已被截断而无法反推原多点后缀的旧记录不猜测归并，命中多候选时按 `IDEN-02` 报告 `Ambiguous`。
- **禁止与故障**：
  - 禁止以 `PhotoFingerprint` 代替 `PhotoIdentityMatcher` 归并资产或仲裁星级。
  - 指纹格式或输入口径变化必须提升前缀版本（`v1` → `v2`），不得静默改变既有键的含义。

## 2. 三库持久化（DATA）

### DATA-01 三库物理隔离与生命周期 · 必须

- **意图**：按数据不可再生性将持久化拆为三座独立 SQLite 文件，隔离用户永久数据与可重建缓存的破坏半径。
- **规则**：

| 数据库 | 门面 | 内容 | 生命周期 |
|---|---|---|---|
| `library.db` | `PhotoLibraryDatabase` | **永久用户资产**：`photo_assets`、`photo_identities`、`photo_name_aliases`、`asset_ratings`（`Missing`/`Rated`/`Rejected` + 修订号 + 来源标记）、`rating_sync_log` | 永久保留，只做向前增量迁移；没有任何删库或重建路径 |
| `features.db` | `PhotoDatabase` | **可重建特征缓存**：`photos`（指纹、训练评分快照、EXIF 4 列、`cv_grid`）、`photo_features`、`photo_patches` | 可因算法/schema 不兼容或显式清除而整库重建 |
| `io_cache.db` | `IoMetadataCacheDatabase` | **可重建 I/O 加速缓存**：`io_metadata_cache`（主键 `(storage_id, size, mtime_ticks)` + payload） | 版本不符或损坏时整库重建 |

  - 三库路径只从数据根原语取得（`ARCH-08`）。
- **禁止与故障**：
  - 可重建库的初始化、迁移与清库只操作各自显式路径的主库及 `-wal`/`-shm`，不得枚举目录或触碰 `library.db`。

### DATA-02 Schema 版本与迁移 · 必须

- **意图**：永久库迁移受控、可回退；可重建库以版本号或算法标签无歧义失效。
- **规则**：
  - `library.db` 以 `PRAGMA user_version` 在单事务内按版本顺序向前迁移。执行迁移前必须先以 SQLite 在线备份在同目录生成带源版本号的备份文件，备份失败则中止迁移，按下一项的不可打开状态处理。`photo_identities.capture_wall_time` 允许 `NULL`，以承载仅凭 L1 识别的资产。
  - `library.db` 的 `user_version` 高于当前支持版本时拒绝打开：星级数据库相关能力整体不可用并经 `UserFacingException` 报告，浏览与文件评分不受影响，库文件保持原样。
  - `features.db` 以 `model_id` 与 `cv_grid_spec` 承载算法版本，不匹配即缓存未命中。
  - `io_cache.db` 以 `PRAGMA user_version` 校验，不一致或读取失败时删库重建。
- **禁止与故障**：
  - 禁止对 `library.db` 使用「缺列即删库重建」的逻辑。

### DATA-03 SQLite 连接与并发纪律 · 必须

- **意图**：杜绝开连接风暴与 `SQLITE_BUSY` 假死，保证跨模块与工具进程访问稳定。
- **规则**：
  - `PRAGMA journal_mode=WAL` 只在建库或重建时的单连接初始化中写入（持久化于库文件头）。
  - 每次打开连接统一配置：`foreign_keys=ON`、`busy_timeout=5000`；`library.db` 使用 `synchronous=FULL`，`features.db` 与 `io_cache.db` 使用 `synchronous=NORMAL`。
- **禁止与故障**：
  - 禁止在每次业务查询或开连接时重复执行 `journal_mode=WAL`。
  - 写事务必须短小且只含数据操作，持锁期间不得解码图片、读取长文件流或等待 UI 线程。

### DATA-04 特征库写入代际与清库原子性 · 必须

- **意图**：特征库清除或重建期间不出现句柄占用失败，也不出现删库后在途任务的幽灵回写；该安全性由门面自身保证，不依赖调用方自觉。
- **规则**：
  - `PhotoDatabase` 维护写入代际：每个写入任务开始时取得当前代际，提交时在门面内复核，代际已变化则丢弃本次写入。批量索引、单图 CLS 回写与评分快照更新全部经此门控（`AI-03`、`DATA-06`）。
  - `DeleteDatabaseAsync` 先校验路径安全（拒绝 `library.db`、`io_cache.db`、`-wal`/`-shm`/`-journal` 侧文件、目录及非法路径），再经写闸与读租约协调执行：推进写入代际 → 排空门面内活跃读租约 → 对兼容 schema 的存活库优先在单次 `IMMEDIATE` 事务内清空三张特征表（避免对存活库或 POSIX 活跃读者 `unlink` 主库或误删 `-wal`/`-shm` 造成库分裂），随后执行 `PRAGMA wal_checkpoint(TRUNCATE)` 并检查 `busy` 返回值，空闲时回收物理空间、忙时安全保留 WAL 交由后续自动收口；仅当库损坏或 schema 不兼容无法事务清空时才清连接池并先删主库，且仅在主库确实删除后才清理侧文件 → 释放锁后发布库重置事件。
  - 进程内派生缓存（`DinoFeatureCache`、`ShakeFlagService`、`AnalysisResultCache`）订阅库重置事件并全量失效；编排方在清库前取消在途批量索引只为节省无效计算。
- **禁止与故障**：
  - 清除入口不得触碰 `library.db` 与 `io_cache.db`；门面不得直接调用 B2 缓存（`ARCH-01`）。

### DATA-05 I/O 加速缓存一致性 · 必须

- **意图**：加速缓存不向元数据加载层返还陈旧内容，也不在无读写需求时产生磁盘副作用。
- **规则**：
  - 读取严格按 `(storage_id, size, mtime_ticks)` 精确匹配；payload 为元数据加载层的序列化快照，格式随 `user_version` 演进。
  - 库文件在首次实际写入时惰性创建；对尚不存在的库执行读取或失效为空操作，不得因此建库。
  - 显式刷新/打开（[open.md](../spec/open.md) OPEN-08）与本地元数据或星级写入成功后，按 `storage_id` 定向失效（触发来源见 `EXIF-05`）。

### DATA-06 特征库评分快照边界 · 必须

- **意图**：`features.db` 的 `photos.rating` 只是训练快照，不得反客为主污染真实星级。
- **规则**：
  - `photos.rating` 只供离线训练流水线读取（[rating.md](../spec/rating.md) RATING-05）。
  - 评分事务确认 `Applied` / `NoChange` 后按代表文件指纹就地更新（受 `DATA-04` 代际门控）；指纹行不存在时静默跳过，不为评分插入占位行。
- **禁止与故障**：
  - 禁止把 `photos.rating` 用于界面显示、星级筛选、来源浮窗或跨格式冲突仲裁。

### DATA-07 版别库级边界 · 必须

- **意图**：在各版别独立数据根（`ARCH-06`）的前提下，约束标准版对特征库的读写面（产品边界见 [editions.md](../spec/editions.md) EDITION-05）。
- **规则**：
  - 标准版读写 `features.db` 的通用列与 CV 数据（写入只经单图 CV 回写，`AI-03`），不写入 DINO 表。
  - 通用损坏或版本重建在两版遵循同一规则（`DATA-02`）。
- **禁止与故障**：
  - 标准版不得因自身无 DINO 能力而删除、清空或重建 `features.db`、`photo_features` 或 `photo_patches`。
