# 存储介质适配、照片身份库与星级同步架构计划

> **定位**：统合解决 USB / 网络 SMB / 未来网络 PTP 等慢速或只读介质的文件访问瓶颈，建立不依赖路径的照片身份识别与持久化星级数据库，并构建跨目录、跨格式、跨来源的矩阵式「星级同步」工具。
> **规范约束**：本文件为顶层架构与分期实施计划；涉及 UI 入口、设置开关、来源语义与工具窗口边界的改动须先合入 [Design/](../Design/README.md) 规范并经审批，再按四端一致落地。
> **关联文档**：[Design/architecture.md](../Design/architecture.md) · [Design/spec/rating.md](../Design/spec/rating.md) · [Design/spec/tools.md](../Design/spec/tools.md) · [Design/spec/settings.md](../Design/spec/settings.md) · [Design/spec/open.md](../Design/spec/open.md) · [rating-storage-correction-plan-1.md](rating-storage-correction-plan-1.md) · [sony-wireless-research.md](sony-wireless-research.md)
>
> **当前开放范围**：阶段 1 的存储与 I/O 优化、阶段 2 的身份与分库底座保持启用，既有文件星级读取、显示与安全写回不变。阶段 4–5 的数据库、同步引擎、原生页面与契约自检保留，但产品入口暂缓开放：四端设置不展示「星级数据库」与「数据库写入方式」，设置加载统一关闭数据库；macOS 工具侧栏与系统菜单不展示「星级同步」，共享工具导航不挂载同步页。待阶段 6 的 PTP 无线连接正式接入后，再恢复这些入口，并按各端页面实现状态开放同步工具。

---

## 0. 已确认的产品与架构口径

1. **SMB 接入边界**：现阶段沿用各操作系统提供的挂载方式（macOS Finder `/Volumes/...`、Windows `\\server\share` 与映射盘、iOS/iPadOS 文件 App 挂载、Android SAF SMB Provider），不在本计划内置独立 SMB 客户端；但存储层抽象预留无本地路径远程源（含未来 `PtpRemote` 相机与可选内置 SMB）的统一接入点。
2. **星级数据库开关与来源口径**：
   - 开关关闭（默认）：100% 保持现行 [RATING-01–06](../Design/spec/rating.md) 行为不变。
   - 开关开启 + **只读源（如 PTP 相机、只读卡）**：列表、控制栏与筛选优先显示「本地星级库值（库中无记录时回退协议/文件只读值）」；标星直接写入本地星级库，不把“本地库已标星而只读源未变”标红为错误冲突。
   - 开关开启 + **可写文件源（本地 / USB / SMB）**：本地星级库作为一等独立来源参与 [RATING-01](../Design/spec/rating.md) 一致性比较——与文件内嵌/sidecar 一致则无冲突，不一致则显示冲突三角（来源浮窗如实展示各来源真值，支持一键收敛或进入同步工具批量对齐）。
3. **无内嵌 XMP 包 RAW 的同步边界**：
   - 默认仍严守 [RATING-06](../Design/spec/rating.md)：只原位改写已有 canonical XMP 包，无包报 `Unsupported`，绝不静默创建 sidecar。
   - 仅在「星级同步」工具中提供需用户显式勾选的选项：**对无内嵌 XMP 的目标文件创建标准 `<stem>.xmp` sidecar**（不修改 RAW 原始字节，并在执行前于表格中逐行明示）。
4. **星级同步落点与核心交互**：
   - 「星级同步」纳入**工具窗口 / 浮层**体系，将 `TOOLS-01` 从“纯只读取证窗”扩展为区分「只读取证页」与「带显式确认流的写操作页」。
   - 工具核心采用**矩阵式来源表**：行按跨路径身份归并为逻辑照片，列为各来源（如 `数据库`、`HIF`、`JPG`、`ARW`、`XMP` 及附加目录中的同格列）；用户在表头**单选一个「标准列」**、**复选若干「目标列」**（例如选 `数据库` 为标准，勾选 `HIF`、`ARW`，不勾 `XMP`），实时预览差异后再显式执行同步。

---

## 1. 现状核查与架构缺口

### 1.1 存储与 I/O 现状缺口

| 缺口 | 现有代码位置与事实 | 在 USB / SMB / PTP 下的后果 |
|---|---|---|
| **快慢介质二分失真** | `FolderLoadSession` 以 `TryGetLocalPath() == null` 判断是否为慢速 Provider | macOS/Windows/iOS 挂载的 SMB 与 USB MSC 均有本地路径，被当成本地 SSD 跑 8 并发全量扫 EXIF 与激进预取 |
| **枚举期 N 次冗余 RTT** | `LocalFolderRef.GetItemsAsync` 逐项 `Directory.Exists` + 逐文件 `realpath(3)`，且未实现 `TryGetEnumeratedBasicProperties()` | 2000 张 SMB 照片仅枚举+基本属性产生数千次串行网络往返 |
| **单图多次开流与全量扫流** | 阶段 3 扫排序/评分、缩略图、完整 EXIF、主图解码各自 `OpenReadAsync` 重复解析元数据 | SMB/USB 重复握手与小包 Seek 叠加；PTP 每次 `OpenReadAsync` 触发 50MB 整图下载风暴 |
| **解码器依赖本地路径** | `ApplePresentationDecoder.RequireLocalPath`、Windows RAW 顶替预览等直接要求 `TryGetLocalPath()` | 任何非 OS 挂载的协议源（如 PTP）无法复用现有硬件解码与色彩管线 |
| **高频探活与严格时间戳比对** | `FolderViewModel.MonitorFolderAsync` 每 3s 枚举探测目录；`LocalStorageRefs` 按精确 UTC 毫秒比对 `LastWriteTimeUtc` | SMB/单通道 PTP 探活抢占带宽；FAT32/exFAT（2s 精度）与 SMB 属性缓存易误报 `ChangedExternally` |
| **调度器无介质维度预算** | `DecodeScheduler` 与 `BitmapPrefetcher` 仅看 CPU/内存压力，不看底层介质特性 | USB/SMB 与单通道 PTP 下“沿 P0 并行 2 路预取”反拖慢当前主图上屏 |

### 1.2 照片身份与数据库现状缺口

| 缺口 | 现有代码位置与事实 | 后果 |
|---|---|---|
| **单一脆性 SHA1 主键** | `PhotoFingerprint` 将 `filename_noext + DateTimeOriginal + SubSecTimeOriginal` 不可逆哈希为唯一主键 | Sony PTP `ContentInfoList` 无 `SubSecTimeOriginal`，与本地 RAW/JPG 算不出同一指纹；拷出改名即失联；缺机身标识导致双机位同秒同编号碰撞 |
| **时间语义混用** | `PhotoFingerprint.NormalizeCaptureTime` 混用 EXIF 墙钟（`Unspecified`）与回退的 `ModifiedDate`（`Utc`） | 跨时区或拷贝改变 `mtime` 后必然错配或污染身份库 |
| **资产数据与 AI 缓存混库** | `PhotoDatabase` 的 `photos.db` 在 AI 设置页「清除特征数据库」或 schema 变更时直接整库删除 | 用户手工标注的不可再生星级绝不能存放在可丢弃的 AI 缓存库中 |
| **视觉特征误用风险** | 现有 DINO/CV 仅服务选片诊断与相似聚类，连拍间余弦相似度常 >0.98 | 严禁用视觉相似度自动匹配星级；身份匹配必须 100% 基于确定性元数据规则 |

---

## 2. 统一架构设计（三大正交子系统）

整体拆分为三个低耦合、可自由组合的基础子系统，新协议（如 `PtpRemote`、未来内置 SMB）与新工作流（如跨设备星级包交换）仅需增加适配器，不侵入内核：

```text
┌────────────────────────────────────────────────────────────────────────────┐
│                            业务编排与视图模型层                             │
│  FolderVM / PhotoLoadSession   │   RatingService   │  RatingSyncViewModel  │
└──────────────┬─────────────────┴─────────┬─────────┴───────────┬───────────┘
               ▼                           ▼                     ▼
┌─────────────────────────────┐ ┌─────────────────────────┐ ┌────────────────┐
│ 1. 介质感知存储与 I/O 层     │ │ 2. 身份引擎与分库持久层  │ │ 3. 矩阵同步引擎 │
│ - StorageProfile (传输画像)  │ │ - library.db (永久资产) │ │ - SyncWorkspace│
│ - IPrefetchedMetadata       │ │ - PhotoIdentityMatcher  │ │ - SyncPlanner  │
│ - IThumbnailStreamProvider  │ │ - features.db (AI缓存)  │ │ - SyncExecutor │
│ - BufferedHeaderStream      │ │ - io_cache.db (加速层)  │ │ - IRatingStore │
│ - MaterializedFileCache     │ │                         │ │   复用原位写入 │
└─────────────────────────────┘ └─────────────────────────┘ └────────────────┘
```

---

### 2.1 子系统一：介质感知的存储与 I/O 层（`Core/Storage` & 调度）

#### A. `StorageProfile`（与 `StorageCapabilities` 正交的传输画像）

`StorageCapabilities` 继续描述「**能不能做**」（随机写/原子替换/新建/删除/持久授权）；新增值类型 `StorageProfile` 描述「**访问代价与并发边界**」，挂载于 `IStorageItemRef.Profile`：

```csharp
public enum StorageAccessTier
{
    LocalFast,       // 本机内置 SSD / 高速卷
    RemovableUsb,    // USB MSC / SD 读卡器 / Android SAF 外置存储
    NetworkFile,     // 系统挂载 SMB / NFS / NAS 共享
    RemoteProtocol,  // PTP/IP、USB-PTP、虚拟协议源（整文件拉取代价极高）
}

public readonly record struct StorageProfile(
    StorageAccessTier Tier,
    int MetadataParallelism,          // 后台元数据扫描并发上限
    int DecodeParallelism,            // 后台解码并发上限（与设置值取较小者）
    int AlongsideP0Depth,             // 沿 P0 并行预取深度上限（PTP 为 0）
    int MaxPrefetchRadius,            // 预取半径上限（null 表示沿用用户设置）
    bool PreferBufferedHeaderRead,    // 读取 EXIF/XMP/缩略图定位时优先头部顺序预读
    bool AllowFullScanMetadata,       // 是否允许对全目录自动开流扫元数据（PTP 为 false）
    TimeSpan HealthCheckInterval,     // 目录可用性探测间隔
    TimeSpan RevisionTimeTolerance);  // StorageRevision 修改时间容差（兼容 FAT32/exFAT/SMB）
```

各档默认画像基线：

| 档位 | `MetadataParallelism` | `DecodeParallelism` | `AlongsideP0Depth` | `MaxPrefetchRadius` | `PreferBufferedHeaderRead` | `AllowFullScanMetadata` | `HealthCheckInterval` | `RevisionTimeTolerance` |
|---|---:|---:|---:|---:|---|---|---:|---:|
| `LocalFast` | 8 | 不限（取设置） | 2 | 不限 | `false` | `true` | 3 s | 0 s |
| `RemovableUsb` | 2 | 1 | 1 | 3 | `true` | `true`（可见区优先） | 5 s | 2 s |
| `NetworkFile` | 3 | 1–2 | 1 | 3 | `true` | `true`（可见区优先） | 12 s | 2 s |
| `RemoteProtocol` | 1 | 1 | 0 | 0（仅协议屏幕图） | `false` | `false`（仅协议快路径） | 协议会话驱动 | 不适用 |

- **平台卷探测策略（每次打开目录仅探测一次，子项继承）**：
  - **macOS / iOS**：`statfs(2)` 读取 `f_fstypename`（`smbfs`/`afpfs`/`nfs`/`webdav` → `NetworkFile`）与 `MNT_LOCAL` / `NSURLVolumeIsRemovableKey` / `NSURLVolumeIsInternalKey`（外置卷 → `RemovableUsb`；内置非网络卷 → `LocalFast`）。
  - **Windows**：UNC 路径（`\\server\share`）或 `GetDriveTypeW == DRIVE_REMOTE` → `NetworkFile`；`DRIVE_REMOVABLE` / USB 总线外置盘 → `RemovableUsb`；本地固定盘 → `LocalFast`。
  - **Android**：内部私有/主存储本地路径 → `LocalFast`；SAF 文档按 `authority` 与卷特征归类（外置 USB/SD → `RemovableUsb`；第三方网络/SMB DocumentsProvider → `NetworkFile`；默认保守归入 `RemovableUsb`）。
  - **协议实现（未来 `PtpRemote`）**：直接返回 `RemoteProtocol`。

#### B. 两个通用可选能力接口（对本地存储零侵入）

放在 `PhotoViewer/Core/Storage/`，与 [sony-wireless-research.md](sony-wireless-research.md) §6.2 保持一致并做领域一般化：

1. **`IPrefetchedMetadataProvider`**（可选由 `IFileRef` 实现）：
   - `PrefetchedPhotoMetadata? TryGetPrefetchedMetadata()`：返回枚举阶段已知的 `CaptureWallTime`、`CaptureTzOffset`、`CaptureSubSec`、`PixelSize`、`CameraMake`、`CameraModel`、`CameraSerial`、`ProtocolUniqueId`（如 Sony UMID）、`ProtocolRating`（`XmpRatingSnapshot`）。
   - `FolderLoadSession` 与 `ImageFile` 命中该接口且 `AllowFullScanMetadata == false` 时，**彻底跳过 `OpenReadAsync` 扫流**，打开 2000 张 PTP 卡内照片零额外文件下载。
2. **`IEmbeddedThumbnailProvider`**（可选由 `IFileRef` 实现）：
   - `Task<Stream?> OpenThumbnailStreamAsync(EmbeddedThumbnailTier tier, CancellationToken ct)`，`tier` 区分 `ListThumb`（胶片栏缩略图）与 `QuickPreview`（主图顶替屏幕图）。
   - `ThumbnailService` 与主图 `IQuickPreviewDecoder` 优先消费该通道；本地/SMB 文件不实现时走既有容器路径。

#### C. 本地 / USB / SMB 通用 I/O 减负机制

1. **枚举零冗余 RTT（`LocalFolderRef.GetItemsAsync` 重构）**：
   - 改用 `System.IO.Enumeration.FileSystemEnumerable<(string Name, bool IsDir, long Length, DateTime LastWriteUtc)>`，单次 OS 目录遍历同时拿到目录标记、字节大小与修改时间，取消逐项 `Directory.Exists`。
   - `LocalFolderRef` 在构造阶段做**一次**父目录规范化拼写（macOS 单次 `realpath(parent)`），子项直接拼接父规范路径，非符号链接不再逐文件触发 `realpath(3)` + `LinkTarget`。
   - `LocalFileRef` 保存枚举快照并实现 `TryGetEnumeratedBasicProperties()`，消除阶段 3 重复 `stat`。
2. **头部顺序预读缓冲流（`BufferedHeaderStream`）**：
   - 当 `file.Profile.PreferBufferedHeaderRead == true` 时，元数据读取（`ExifLoader`、`RatingSourceReader`、`ThumbnailService`、`PhotoIdentityProbeReader`）使用轻量封装流：首次顺序读入 192 KB 到 `ArrayPool<byte>`，在头部窗口内的所有 Seek/小读零网络往返；超出窗口再按 128 KB 块透明回退到底层流。
3. **可见区优先的后台元数据调度**：
   - `FolderLoadSession` 阶段 3 改为带优先级的扫描队列：当前图 → 可见胶片窗（±20）→ 其余项；当 `ThumbnailListViewModel` 报告可见区滚动时动态重排队列，用户在 SMB 2000 张目录直接拉到底部也能秒出星级与拍摄时间。
   - 仍保留 `DecodeScheduler.WaitForForegroundIdleAsync` 让位机制；在 `RemovableUsb` / `NetworkFile` 上将后台并发、预取窗口和沿 P0 并行深度收口至 `StorageProfile` 上限。
4. **单次元数据解析复用 + 持久化 I/O 加速缓存**：
   - 阶段 3 一次头部读取同时提取「拍摄时间 + 身份探针核心字段 + 内嵌评分」，避免后续算身份或查星级库再开一次流。
   - 结合 `io_cache.db`（以 `(storage_id, file_size, mtime_ticks)` 校验），二次打开同一 SMB/USB 目录命中缓存直接跳过网络开流；`OPEN-08` 显式刷新与评分写后主动失效对应条目。
5. **通用远端落地缓存（`MaterializedFileCache`）**：
   - 提供 `IFileMaterializer` 服务：对于 `TryGetLocalPath() == null` 且需要全图解码、完整 EXIF 或分析的文件，按稳定内容键（`StorageId + Revision`）分块下载到应用临时缓存目录（原子重命名 + LRU 容量上限 + 取消让出 + 支持断点续传），返回本地只读路径或流。
   - 四端现有硬件解码器（`ApplePresentationDecoder` / `WindowsPresentationDecoder` / `AndroidPresentationDecoder`）与色彩管线无需破坏性重写即可统一支持远端协议源。
6. **修订时间容差与探活节流**：
   - `RatingService` / `XmpContainerIO` / `LocalStorageRefs` 在复核 `StorageRevision.LastModified` 时遵循 `file.Profile.RevisionTimeTolerance`（大小精确比对 + 安全模式下仍做原始 XMP 包逐字节比对，既防外部修改又消除 FAT32/exFAT/SMB 2 秒粒度误报）。
   - `FolderViewModel.MonitorFolderAsync` 读取 `folder.Profile.HealthCheckInterval`，且对网络卷采用连续失败退避判定（如连续 2 次可用性失败才触发 `STATE-05`），避免 Wi-Fi 瞬时抖动打断选片。

---

### 2.2 子系统二：照片身份识别与三库分离架构（`Core/Identity` + `Core/Database`）

#### A. 数据库物理拆分（彻底隔离用户资产与可重建缓存）

位于应用数据目录，统一遵循既有 WAL 连接纪律（仅初始化设一次 `PRAGMA journal_mode=WAL`，每连接仅设 `synchronous=NORMAL; foreign_keys=ON`）：

| 文件 | 性质 | 迁移策略 | 清除策略 |
|---|---|---|---|
| **`library.db`** | **永久用户资产库**（照片身份 + 星级 + 同步审计） | 严格 `PRAGMA user_version` 向前增量迁移，**严禁删库重建** | 不受「清除特征数据库」影响；独立提供导出/备份能力 |
| **`features.db`**（兼容迁自现 `photos.db`） | **可重建 AI/CV 特征缓存**（DINO CLS / Patch / CV Grid / 训练 EXIF 快照） | 允许 schema 升级重建 | AI 设置页「清除特征数据库」仅删此库 |
| **`io_cache.db`** | **可重建文件元数据 I/O 加速缓存**（按 `storage_id + size + mtime`） | 允许随版本重建 | 可随时安全清空，不丢任何用户数据 |

> **向后兼容**：`library.db` 中保留 `legacy_fingerprint`（即现行 `PhotoFingerprint` v1 SHA1）索引列，`features.db` 与 `Training/DatasetBuilder` 在过渡期可零破坏衔接，无需一次性重提历史特征库。

#### B. `library.db` 核心 Schema 设计

```sql
-- 1. 逻辑照片资产主表：同一次曝光产生的所有格式/副本共享同一个 asset_id
CREATE TABLE photo_assets (
    asset_id        TEXT PRIMARY KEY,      -- UUIDv7（时间有序、全局唯一）
    created_at_utc  TEXT NOT NULL,
    updated_at_utc  TEXT NOT NULL
);

-- 2. 结构化身份证据表（1:1 绑定 asset_id，随更多格式/EXIF 到达原地 Enrichment 补齐）
CREATE TABLE photo_identities (
    asset_id            TEXT PRIMARY KEY REFERENCES photo_assets(asset_id) ON DELETE CASCADE,
    -- Tier 1：强唯一键（跨改名唯一）
    ptp_umid            TEXT,              -- Sony PTP 3 32B UMID 十六进制（小写）
    image_unique_id     TEXT,              -- EXIF 0xA420 ImageUniqueID（规范化小写）
    shutter_count       INTEGER,           -- 机身快门计数（若可读）
    -- Tier 2：跨格式/跨路径通用拍摄签名
    capture_wall_time   TEXT NOT NULL,     -- EXIF DateTimeOriginal 墙钟 "yyyy-MM-ddTHH:mm:ss"（不做本地时区换算）
    capture_tz_offset   TEXT,              -- EXIF OffsetTimeOriginal，如 "+08:00"
    capture_subsec      TEXT,              -- 规范化 3 位毫秒，如 "450"；PTP 未下载原图时可为 NULL
    original_stem       TEXT NOT NULL,     -- 原始主文件名小写（去扩展名），如 "dsc01234"
    camera_make         TEXT,              -- 规范化厂商名（trim + upper）
    camera_model        TEXT,              -- 规范化机型名（trim + upper）
    camera_serial       TEXT,              -- EXIF 0xA431 BodySerialNumber / DID Serial
    -- 拍摄曝光签名（改名容错与同秒区分）
    focal_length_x100   INTEGER,           -- 焦距 × 100 整数化，避免浮点精度漂移
    aperture_x100       INTEGER,           -- F 值 × 100
    exposure_us         INTEGER,           -- 快门微秒数（或分子/分母规范串）
    iso                 INTEGER,
    -- 遗留兼容键
    legacy_fingerprint  TEXT               -- 原 PhotoFingerprint v1 SHA1（有完整字段时填充）
);

CREATE INDEX idx_id_ptp_umid      ON photo_identities(ptp_umid) WHERE ptp_umid IS NOT NULL;
CREATE INDEX idx_id_unique_id     ON photo_identities(image_unique_id) WHERE image_unique_id IS NOT NULL;
CREATE INDEX idx_id_time_stem     ON photo_identities(capture_wall_time, original_stem);
CREATE INDEX idx_id_time_subsec   ON photo_identities(capture_wall_time, capture_subsec) WHERE capture_subsec IS NOT NULL;
CREATE INDEX idx_id_legacy_fp     ON photo_identities(legacy_fingerprint) WHERE legacy_fingerprint IS NOT NULL;

-- 3. 已知别名的主文件名表（处理用户对同一资产改名后的记忆）
CREATE TABLE photo_name_aliases (
    asset_id        TEXT NOT NULL REFERENCES photo_assets(asset_id) ON DELETE CASCADE,
    stem_lower      TEXT NOT NULL,
    PRIMARY KEY (asset_id, stem_lower)
);
CREATE INDEX idx_alias_stem ON photo_name_aliases(stem_lower);

-- 4. 用户星级表（本地星级数据库真源）
CREATE TABLE asset_ratings (
    asset_id        TEXT PRIMARY KEY REFERENCES photo_assets(asset_id) ON DELETE CASCADE,
    rating_state    INTEGER NOT NULL,      -- 1=Rated(0..5), 2=Rejected(-1), 0=Missing(显式清除)
    rating_value    INTEGER,               -- 0..5 或 -1；Missing 时 NULL
    updated_at_utc  TEXT NOT NULL,
    origin_kind     TEXT NOT NULL,         -- "manual" / "sync_import" / "ptp_rate"
    origin_device   TEXT,                  -- 设备标识（为未来跨设备同步预留）
    revision        INTEGER NOT NULL DEFAULT 1
);

-- 5. 同步审计日志（便于排错与查看历史同步记录）
CREATE TABLE rating_sync_log (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    batch_id        TEXT NOT NULL,
    asset_id        TEXT NOT NULL,
    source_label    TEXT NOT NULL,
    target_label    TEXT NOT NULL,
    before_state    INTEGER NOT NULL,
    before_value    INTEGER,
    after_state     INTEGER NOT NULL,
    after_value     INTEGER,
    outcome         TEXT NOT NULL,         -- Applied / CreatedSidecar / Failed / Skipped
    executed_at_utc TEXT NOT NULL
);
```

#### C. `PhotoIdentityProbe` 提取与四级确定性匹配引擎（`PhotoIdentityMatcher`）

**提取规则**：
- 从文件头 EXIF（扩展 [ExifLoader.cs](../PhotoViewer/Core/Exif/ExifLoader.cs) 增加读取 `TagBodySerialNumber (0xA431)`、`TagImageUniqueId (0xA420)`、`TagTimeZoneOriginal (0x9011)` 与轻量 `LoadIdentityProbeAsync`）或 `IPrefetchedMetadataProvider` 构建不可变的 `PhotoIdentityProbe`。
- **绝对红线**：`CaptureWallTime` 只认 EXIF `DateTimeOriginal`（或 PTP `ContentInfoList` 拍摄时间），**严禁用文件系统 `ModifiedDate` 顶替**；缺失拍摄时间时标记 `HasValidCaptureIdentity = false`。

**四级确定性匹配协议（零启发式、宁报歧义不误配）**：

| 层级 | 匹配条件 | 典型打通场景 | 歧义处理 |
|---|---|---|---|
| **L1 — `ExactUnique`** | `ptp_umid` 匹配；或 `(camera_serial, image_unique_id)` 同时非空且匹配；或 `(camera_serial, shutter_count)` 同时非空且匹配 | 相机 PTP 多次重连；写入 `ImageUniqueID` 的机身任意改名 | 唯一命中直接返回并补齐缺失列 |
| **L2 — `FullSignature`** | `capture_wall_time` 相同 **AND** `original_stem`（含 `photo_name_aliases`）相同 **AND** 双方均非空时 `camera_model` / `camera_serial` / `capture_subsec` 均一致 | **核心主路径**：RAW+HIF+JPG 同次曝光跨任意目录；**PTP（无 SubSec）↔ 本地 RAW/JPG（有 SubSec）无缝对接** | 若候选集数量 `== 1` 则命中并原地 **Enrich** 补齐此前为空的列（如补入 `capture_subsec`、`exposure_sig`、`camera_serial`）；若候选数 `> 1` 返回 **`Ambiguous`** |
| **L3 — `RenamedExact`** | `capture_wall_time` 相同 **AND** **双方 `capture_subsec` 均非空且相同** **AND** `camera_model`（及有时的 `camera_serial`）相同 **AND** 曝光签名（焦距/光圈/快门/ISO 双方有值项全部一致） | 本机拷出 JPG 后批量改名（如 `西湖_001.JPG`）回配硬盘上的 `DSC01234.ARW` | 仅当候选数 `== 1` 时命中（并可登记新 `stem` 别名）；同秒无亚秒连拍或候选 `> 1` 强制返回 **`Ambiguous`** |
| **L4 — `Unidentifiable`** | 缺少 `capture_wall_time` 且无 L1 强唯一键 | 截图、剥离 EXIF 的网图 | **拒绝参与跨文件/跨目录身份关联与星级同步**；仅允许在单文件场景以自身内嵌/sidecar 处理 |

- **双文件直接配对（无库参与的目录↔目录同步）**：使用完全相同的 `PhotoIdentityMatcher` 规则在内存中对双方 `PhotoIdentityProbe` 做 L1→L2→L3 确定性归并，确保无论是否开启星级库，跨目录认图的口径完全一致。

---

### 2.3 子系统三：四来源星级模型与星级数据库接入（`Core/Exif` / `Core/Rating`）

#### A. 统一来源枚举演进

将现有 `XmpRatingSource`（`Embedded` / `Sidecar`）扩展为四类一等来源（保持既有二进制/枚举兼容）：

```csharp
public enum RatingSourceKind
{
    Embedded,  // 文件内嵌 XMP（可读写，受容器预检约束）
    Sidecar,   // 已存在的 <stem>.xmp（可读写）
    Protocol,  // 相机 PTP 协议只读星级（只读）
    Database,  // 本地 library.db 星级记录（永远可写）
}
```

#### B. 「星级数据库」开关与写策略的行为矩阵

在设置页（`SETTINGS-06` 文件页或星级分组，详见 §3）增加开关「**启用星级数据库**」（默认**关**），开启后呈现二级写入模式选择：
- **同时写入文件与数据库**（默认）：可写源走 `RatingService` 全来源文件事务，成功后原子更新 `library.db`；遇到只读源（如 PTP、只读卷）或无 XMP 包不可写格式时，直接写入 `library.db` 并在状态提示中明示「仅写入星级库」。
- **仅写入星级数据库**：浏览标星不修改磁盘原文件（高速、不触发 SMB/USB 远端写入与 `fsync`，保护原卡），事后通过「星级同步」工具一次性写回目标文件。

主屏显示、筛选与冲突判定统一收口于 `PhotoGroup` 与 `PhotoListProjection`：

| 星级数据库开关 | 当前文件源类型 | 卡片/控制栏/数字筛选取值口径 | 冲突判定（`HasRatingConflict`） |
|---|---|---|---|
| **关（默认）** | 任意 | 代表文件内嵌 Rating（现行 RATING-01/05） | 仅比较文件内嵌 + 已存在 sidecar（现行 RATING-01） |
| **开** | **只读源**（如 PTP、`Capabilities.RandomAccessWrite == Unsupported`） | 优先 `Database` 来源值；库无记录时回退 `Protocol` / 文件只读值 | 仅当单来源本身 `Invalid`/`Unreadable`/`Conflict` 时冲突；**`Database` 与只读源不一致不报错误冲突** |
| **开** | **可写文件源**（本地 / USB / SMB） | 沿用代表文件内嵌值（当写策略为「仅写数据库」时显示 `Database` 值，详见 §3 审定项） | **`Database`（若库中存在记录）作为独立来源加入全来源比较**：与所有文件来源一致则无冲突；不一致则触发红色冲突三角，来源浮窗逐条列出每个文件来源与「星级数据库」条目 |

> **关键不变量**：
> - 库中尚未有记录的照片（从未在库中标过星），`Database` 处于未入库态，**不**因为开启了星级库开关就把磁盘上已有照片全部标红成冲突！只有当 `library.db` 明确存有该照片星级、且与磁盘文件值不同时，才形成冲突并引导同步。
> - 当用户在冲突来源浮窗点选任意星级且处于「同时写入文件与数据库」策略时，文件事务成功后同步更新 `library.db`，整组立即收敛并关闭浮窗（完全对齐 `RATING-04`）。

---

### 2.4 子系统四：矩阵式「星级同步」工具架构

#### A. 核心数据模型：`RatingSyncWorkspace`（行 × 列矩阵）

1. **输入作用域（Scopes）**：
   - 默认自动包含：`当前打开的目录`（若有）+ `本地星级数据库`。
   - 支持用户随时添加/移除任意多个外部目录（`IFolderRef`，如本机拷出的 JPG 目录、USB SD 卡、SMB NAS RAW 目录）；未来自动兼容当前连接的 PTP 相机只读源。
2. **列模型（`RatingSyncColumn`）**：
   - 按 `(ScopeId, SourceSlot)` 动态聚合实际存在的来源列：
     - 数据库固定一列：`数据库`（可写）。
     - 每个目录按实际扫描到的文件扩展名与 sidecar 拆列：例如 `HIF`、`JPG`、`ARW`、`XMP`（仅目录中存在至少 1 个对应格式文件时出现；`XMP` 列在存在 `.xmp` 或启用了“允许新建 sidecar”时出现）。
     - 若工作区包含多个目录，列表头带精简目录名区分（如 `本机/JPG`、`NAS/ARW`）。
   - 每列元数据：`IsWritable`（PTP、只读卷、PNG 等为 `false`）、`IsStandard`（全局唯一单选）、`IsTarget`（复选，仅 `!IsStandard && IsWritable` 可勾选）。
3. **行模型（`RatingSyncRow`）**：
   - 跨全部作用域，通过 `PhotoIdentityMatcher` 归并出逻辑照片行：
     - `RowMatchKind`：`UniqueMatched`（正常唯一归并）/ `RenamedMatched`（L3 改名匹配，显示双方名如 `西湖_001 ↔ DSC01234`）/ `Ambiguous`（存在多候选歧义，默认锁定不参与自动写入）/ `Unidentifiable`（无 EXIF 拍摄时间，仅单作用域展示、不跨目录匹配）。
     - `Cells[columnId]`：每个单元格持有该列对此照片的真实 `RatingSourceState`（含 `Missing`、`Rated 0..5`、`Rejected -1`、`Invalid`、`Unreadable`、以及对文件列额外标记 `NoEmbeddedXmpPacket`）。

#### B. 确定性同步规划器（`RatingSyncPlanner`，纯函数、零 I/O）

当用户切换**标准列**、勾选/取消**目标列**、切换**冲突策略**或开关**「无内嵌 XMP 时新建 `.xmp`」**时，实时重算每行每格的执行计划（Dry-Run 预览）：

- **冲突处理策略（3 档）**：
  1. **仅补缺（默认保守）**：目标为 `Missing` 或 `0 星` 且标准为 `1–5`（或 `-1`）时写入；目标已有非零不同星级时标为 `SkipConflict`（保留目标）。
  2. **标准覆盖目标**：只要目标与标准值不同且标准有效，一律按标准覆盖（含将目标清零为 `0`）。
  3. **取较高星级**：仅当标准值 `> 目标值` 时写入（适合多轮初筛合并）。
- **「无内嵌 XMP 时新建 `.xmp` sidecar」选项的精确语义**（严防二义性）：
  - 当目标文件列（如 `ARW`）在预检中确认**无 canonical XMP 包**时：
    - 选项关闭（默认）：该单元格标记 `Unsupported（无 XMP 包）`，跳过不写，不创建任何文件。
    - 选项开启：该单元格动作改为 `CreateSidecarFallback`，预览明确显示 `→ 新建 .xmp`，执行时在该目标文件所在目录以原子写入方式创建标准最小 canonical `<stem>.xmp`（仅含规范 RDF/XMP 包与目标 `xap:Rating`）；若同名 `.xmp` 已存在则按 `XMP` 列的冲突策略走安全原位更新，**绝不覆盖已有其他 XMP 元数据**。
  - 当用户主动勾选了 `XMP` 列作为目标时：对已有 `.xmp` 执行安全原位更新；对缺失 `.xmp` 的行，仅当开启“允许新建 `.xmp`”时新建，否则仅更新已有 `.xmp`。
- **统计摘要**：实时给出 `待写入 N 项 / 新建 sidecar M 项 / 冲突跳过 K 项 / 不可写或歧义 L 项`。

#### C. 同步执行器（`RatingSyncExecutor`）

1. **完全复用安全写入底座**：
   - 文件内嵌与已有 sidecar 的写入直接复用 `XmpRatingStoreFactory` / `ContainerRatingStore` / `XmpContainerIO` 的结构化定位、区间独占检查、安全模式包字节校验与写后回读校验。
   - **按勾选列精准写入**：与主屏 `RatingService`“强制写整组全来源”不同，同步工具允许用户显式只写所选列（例如只写 `HIF` 和 `ARW`、不勾 `XMP`），因此由 `RatingSyncExecutor` 复用底层 `IXmpRatingStore` 按选定目标列逐项执行并独立校验，避免被迫修改用户明确未勾选的列。
   - 写入目标为 `Database` 列时，在单事务中批量写入 `library.db` 的 `asset_ratings` 并记入 `rating_sync_log`。
2. **介质限流与安全取消**：
   - 文件写入并发受目标目录 `StorageProfile` 约束（本地适度并发 / USB·SMB 串行或低并发防拥塞）。
   - 支持中途取消：取消仅拦截尚未开始物理修改的下一项，正在写入的单个文件完整提交或按安全模式恢复后再退出。
3. **写后主屏同步刷新**：
   - 同步完成后，若受影响文件属于主屏当前打开的 `FolderViewModel`，主动失效其 `SessionMetadataCache` / `io_cache` 并刷新对应 `ImageFile` 的 `RatingSources`、冲突状态与筛选结果，确保主屏与工具完全一致。

---

## 3. UI 行为改动清单（供设计评审，落地前先入 `Design/`）

> 遵循产品设计纪律：**界面严禁堆砌解释性文字**，以自解释图标、清晰表头控件、状态标签与原生分组呈现；以下全部 UI 行为须先写入 `Design/spec/` 并获确认后再在四端实施。

### 3.1 设置窗口（`Design/spec/settings.md` — `SETTINGS-09` EXIF 页）

- **显示条件**：四端设置「EXIF」页紧邻现有「安全修改文件星级」新增：
  1. 开关 **「星级数据库」**（默认关闭）。
  2. 分段/下拉 **「数据库写入方式」**（仅在「星级数据库」开启时可用，关闭时禁用或收起——按各端既有从属项规则）：
     - `同时写入文件与数据库`（默认）
     - `仅写入星级数据库`

### 3.2 主屏来源浮窗与冲突态（`Design/spec/rating.md` — `RATING-01` / `RATING-04`）

- **显示条件**：
  - 「星级数据库」关闭：零变化。
  - 「星级数据库」开启且当前照片在 `library.db` 中有记录（或当前为只读源）：
    - 在 `RatingSourcesViewModel` 的来源列表中增加 `星级数据库` 条目（来源标签 `DB`），与文件内嵌/sidecar 同格式排布。
    - 可写源下，若 `Database` 与文件内嵌/sidecar 取值不同，胶片栏卡片与控制栏 0 号槽位按既有规则显示红色警示三角（`rating.warning`）；点开浮窗即可一目了然看到各来源与 `DB` 各自的星级。
    - 只读源（如未来 PTP）下，控制栏与卡片正常可点选标星并写入 `DB`，不出现禁用假态也不误报冲突三角。

### 3.3 工具窗口扩展与「星级同步」页（`Design/spec/tools.md` — `TOOLS-01` / `TOOLS-02` / 新增 `TOOLS-07`）

- **工具窗口定位修订（`TOOLS-01` / `TOOLS-02`）**：
  - 工具顺序列为：`EXIF 详情`、`诊断页（DINO / CV）`、`星级同步`。
  - 明确前两项为只读取证页，`星级同步` 为显式确认写操作页；工具窗口获焦期间主屏快捷键仍不派发。
  - 无当前照片时仍可打开「星级同步」（可手动添加目录或查看数据库）。
- **「星级同步」页结构（桌面宽表格 / 移动端紧凑矩阵）**：
  1. **顶部操作栏**：
     - 目录管理：`添加目录…` 按钮 + 已载入目录的可移除标签（当前目录默认带入）。
     - 过滤切换：`全部` / `仅差异` / `仅冲突` / `异常`。
     - 策略控件：冲突策略选择（`仅补缺` / `覆盖` / `取高星`）+ 复选框 `无 XMP 时新建 .xmp`。
  2. **核心矩阵表**（复用 `EXIF 详情` 的虚拟化高性能表格能力）：
     - 首列：照片名（改名匹配时双名对照）+ 拍摄时间（`MM-dd HH:mm`）+ 异常图标（歧义/无时间）。
     - 动态来源列：每列表头包含 **来源名** + **单选「标准」标记** + **复选「目标」框**（只读列禁用目标框；标准列自动置灰/隐藏目标框）。
     - 单元格呈现：当前星级（星数 / `0` / `-1` / `缺失` / `无包`）；当本列被勾为目标且将发生写入时，以高亮徽标直观呈现变化预览（如 `0 → ★5`、`★2 → ★4`、`+XMP`、`不支持`）。
  3. **底部执行栏**：
     - 左侧精简计数摘要（待写 / 跳过 / 冲突 / 不可写）；
     - 右侧主按钮 `同步`（无待写项时禁用；执行中切换为进度条与 `取消` 按钮）。

### 3.4 需同步更新的 `Design/` 文档清单

| 文档 | 变更范围 |
|---|---|
| [Design/architecture.md](../Design/architecture.md) | 增补 `StorageProfile`、慢速介质 I/O 链路、`library.db` / `features.db` 拆库、照片身份匹配与矩阵同步跨模块流程 |
| [Design/spec/rating.md](../Design/spec/rating.md) | 扩展 `RATING-01` 四来源、`RATING-03`/`04`/`05` 星级库开关口径与 `RATING-06` 同步工具显式新建 sidecar 例外 |
| [Design/spec/tools.md](../Design/spec/tools.md) | 修订 `TOOLS-01`/`02` 写操作工具边界，新增 `TOOLS-07` 星级同步矩阵规则 |
| [Design/spec/settings.md](../Design/spec/settings.md) | `SETTINGS-09` 增加星级数据库开关与写入方式 |
| [Design/spec/open.md](../Design/spec/open.md) | `OPEN-08` 明确慢速介质 `io_cache` 失效与显式刷新语义 |
| [Design/platforms.md](../Design/platforms.md) & [status.md](../Design/status.md) | 登记四端卷探测、工具表格控件选型与新设计 ID 实现状态 |
| [Design/tokens.json](../Design/tokens.json) & [icons.json](../Design/icons.json) | 如有同步表格专用颜色/图标语义（如标准列标记、数据库来源图标），先入令牌并跑生成脚本校验 |

---

## 4. 分阶段实施路线

按「先底座、再规范、后功能与四端 UI」拆为 5 个可独立验收的阶段（远期 PTP 相机与跨设备包作为第 6 阶段平滑挂接）：

### 阶段 1：介质感知存储层与 USB / SMB I/O 优化（纯底层，无 UI 变更）
- **核心改动**：
  - `Core/Storage` 新增 `StorageProfile`、`StorageAccessTier`、`IPrefetchedMetadataProvider`、`IEmbeddedThumbnailProvider`、`BufferedHeaderStream`、`MaterializedFileCache`（基础契约与本地实现）。
  - 四端注入卷类型探测（macOS `statfs`、Windows `GetDriveType`/UNC、Android SAF authority、iOS `NSUrl` 卷属性）。
  - `LocalFolderRef.GetItemsAsync` 切换 `FileSystemEnumerable` + 父目录单次规范化 + `TryGetEnumeratedBasicProperties()`。
  - `FolderLoadSession`、`BitmapPrefetcher`、`DecodeScheduler`、`FolderViewModel`（探活与可见区优先扫描）、`RatingService`（修订时间容差）全部消费 `StorageProfile`。
- **验收标准**：
  - `CoreContractCheck` 补齐 `StorageProfile`、`FileSystemEnumerable` 大小写/链接身份、2s 时间容差与 `BufferedHeaderStream` 跨界读契约测试全通过。
  - 本机与 SMB/USB 实测：枚举 1000+ 文件零逐文件 `stat`/`realpath` 往返；慢速介质下翻页与首图上屏不被后台全量扫描阻塞。

### 阶段 2：照片身份识别引擎与 `library.db` 三库分离（纯底层，无 UI 变更）
- **核心改动**：
  - `ExifLoader` 补齐 `BodySerialNumber (0xA431)`、`ImageUniqueID (0xA420)`、`OffsetTimeOriginal` 与轻量 `LoadIdentityProbeAsync`（单次头部读取返回时间+身份+评分）。
  - 新建 `Core/Identity/`：`PhotoIdentityProbe`、`PhotoIdentityMatcher`（L1–L4 确定性匹配与 PTP 渐进补齐 Enrichment）。
  - 新建 `Core/Database/PhotoLibraryDatabase.cs`（`library.db`，版本化增量迁移）与 `IoMetadataCacheDatabase.cs`（`io_cache.db`）；将原 `PhotoDatabase` 收口为 `features.db`（兼容已有 `photos.db` 文件名或平滑迁移，确保 `DeleteDatabaseAsync` 绝不触碰 `library.db`）。
- **验收标准**：
  - `CoreContractCheck` 覆盖真实 `Fixtures/` ARW/HIF/JPG 样本的 L1/L2/L3/L4 匹配、PTP 无 SubSec → RAW 补齐、改名匹配、同秒无 SubSec 歧义拒绝、无 EXIF 时间拒绝、`library.db` 不随 AI 清库丢失等全套契约测试。

### 阶段 3：`Design/` 设计规范与令牌先行更新
- **核心改动**：
  - 原地更新 §3.4 所列全部 `Design/` 文档，完成设计 ID 登记、四端平台控件映射与 `tokens.json`/`icons.json` 校验。
  - 提交前逐项与用户复核 UI 规范细则。

### 阶段 4：星级数据库接入主屏与设置页（四端同步）
- **核心改动**：
  - `AppSettings` / `SettingsViewModel` 接入「星级数据库」开关与「写入方式」。
  - `RatingSourceKind` 扩展 4 类来源；`PhotoGroup`、`RatingService`、`MainViewModel`、`RatingSourcesViewModel` 实现开启/关闭双模式、只读源回退与可写源冲突检测。
  - macOS / Windows / iOS·iPadOS / Android 四端同步更新设置文件页与来源浮窗 `DB` 标签展示。
- **验收标准**：
  - 开关关闭时既有 `RATING-01–06` 回归测试零退化；开关开启时可写源冲突检测、浮窗收敛、只读源直接落库与重启持久化全通过。

### 阶段 5：矩阵式「星级同步」工具（共享引擎 + 四端工具页）
- **核心改动**：
  - `Core/Rating/Sync/`：`RatingSyncWorkspace`、`RatingSyncPlanner`、`RatingSyncExecutor`（含可选新建最小 canonical `.xmp` sidecar 原子写入器）。
  - `PhotoViewer/ViewModels/Tools/RatingSyncViewModel.cs` 接入 `ToolsViewModel`。
  - 四端工具窗口/浮层（macOS AppKit 表格、Windows WinUI 3 DataGrid/ListView、iOS/iPadOS `PageSheet` 矩阵视图、Android Material 3 底部浮层）按 `TOOLS-07` 实现。
- **验收标准**：
  - 真实副本端到端验证：
    1. 数据库 → 勾选 `HIF`、`ARW`、不勾 `XMP`：仅改 `HIF`/`ARW` 内嵌，`.xmp` 字节原样不动；
    2. 本机改名 `JPG` 目录 → NAS/本地 `ARW` 目录：L3 改名匹配精准写回；
    3. 无内嵌 XMP 包 RAW：未勾选新建时报告不支持、勾选后安全生成合法 `.xmp`；
    4. 同步中途取消不破坏正在写的文件，完成后主屏卡片与冲突态实时刷新。

### 阶段 6（后续演进预留，天然挂接）
- 接入平级仓库 `PtpRemote` 实现 `PtpCameraFolderRef` / `PtpCameraFileRef`（实现 `StorageProfile.RemoteProtocol` + `IPrefetchedMetadataProvider` + `IEmbeddedThumbnailProvider` + `MaterializedFileCache`），恢复四端星级库设置入口，并按各端页面实现状态开放星级同步工具。
- 扩展 `CatalogTransferEndpoint`（`library.db` 轻量增量导出/导入包），实现 iPad 现场选片后向桌面电脑传递星级并回写 NAS RAW。

---

## 5. 关键风险与防线

| 风险 | 潜在影响 | 架构防线 |
|---|---|---|
| **跨文件误匹配写错星级** | 连拍或同秒照片星级串台 | 严禁 `mtime` 与 DINO 向量参与匹配；L2/L3 严格要求唯一候选，多候选一律 `Ambiguous` 阻断自动写入 |
| **清空 AI 缓存误删用户星级** | 用户选片心血丢失 | 物理拆分 `library.db` 与 `features.db`，`library.db` 禁止任何自动删库路径并采用向前增量迁移 |
| **SMB/exFAT 时间戳精度触发写入回滚** | 合法写入被误判 `ChangedExternally` | 按 `StorageProfile.RevisionTimeTolerance` 放宽时间比较，安全模式仍以原始 XMP 包逐字节比对作真正防线 |
| **同步工具绕过安全写破坏 RAW** | 原片损坏 | `RatingSyncExecutor` 强制复用 `ContainerRatingStore` 结构化原位写与写后回读；新建 `.xmp` 仅用原子临时文件替换且不覆盖已有 `.xmp` |
| **同步工具把未勾选列顺手改掉** | 违背用户勾选意图（如不勾 `XMP` 却改了 `.xmp`） | 执行器按用户勾选列精准派发 `IXmpRatingStore`，与主屏 `RatingService` 整组强一致策略清晰分层 |
