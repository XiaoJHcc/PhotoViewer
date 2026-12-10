# 存储抽象与介质感知规范（STOR）

**意图**：将文件系统的路径、身份、访问能力、介质代价、权限租约与远端落地缓存彻底解耦，使上层浏览、解码与评分事务能够以统一契约兼容本机高速卷、可移动介质、网络共享及远端协议源。

## 1. 存储身份与能力契约

### STOR-01 存储身份与地址分离 · 必须

- **规则意图 / 不变量**：`StorageItemId` 是存储项在缓存键、去重表与持久加速键中的唯一稳定标识；`IStorageItemRef.Path` 与 `TryGetLocalPath()` 仅表达地址与可选本地优化，不承担身份等价判定。
- **触发与边界**：
  - 本地路径身份统一为 `file:<规范绝对路径>`：Windows 执行大写归一化（适应大小写不敏感默认卷）；macOS 与需要解析实际拼写的本地卷通过文件系统路径解析取得实际拼写，使同一文件不同大小写拼写映射到同一身份。
  - Android SAF 文档通过 `StorageItemId.FromProvider` 生成 `android-document:<authority>:<documentId>`；其它 URI 源取规范 URI。
  - 当目标路径尚不存在或最终项为符号链接时，仅规范化其父目录，最终项名称保留调用方拼写，不将符号链接身份合并到目标文件。
  - 目录枚举仅在进入父目录时解析规范前缀一次，子项身份由规范目录前缀与磁盘枚举名直接拼接，禁止对目录内文件逐项执行 `realpath` 探测。
- **并发 / 故障语义与禁止事项**：
  - 身份在引用构造阶段固化一次，读取 `StorageId` 不得再次触碰文件系统；路径探测失败时退回给定绝对路径以保证引用构造不崩溃。
  - 严禁将 `TryGetLocalPath() != null` 当作文件存在性、可写性或高速本地卷的判据。

### STOR-02 能力三态与实证原则 · 必须

- **规则意图 / 不变量**：`StorageCapabilities`（`RandomAccessWrite`、`AtomicReplace`、`CreateChild`、`Delete`、`PersistAccess`）采用 `Unknown` / `Supported` / `Unsupported` 三态模型，如实区分“已知支持”“已知不支持”与“未实证”。
- **触发与边界**：
  - 浏览与枚举期间不得为探测可写性而向磁盘发起试写、创建探针文件或修改元数据。
  - 写入事务执行前，除检查声明能力非 `Unsupported` 外，必须通过实际获取可定位的读写句柄（`IFileRef.OpenRandomAccessAsync(StorageAccessMode.ReadWrite)`）实证真实随机读写能力。
- **并发 / 故障语义与禁止事项**：
  - 严禁仅凭 POSIX 权限位、只读属性位、扩展名或 URI 协议前缀推定容器原位写入必然成功；无法取得真实可定位读写句柄时统一按 `StorageError.Unsupported` 或权限失败处理。

## 2. 介质画像与流读取模型

### STOR-03 介质画像（`StorageProfile`） · 必须

- **规则意图 / 不变量**：以与 `StorageCapabilities` 正交的四档访问代价模型（`StorageAccessTier`）描述存储介质的吞吐、延迟与时间戳特性，统一约束后台并发与读取策略。
- **触发与边界**：

| 档位 | 元数据并发 `MetadataParallelism` | 解码并发 `DecodeParallelism` | 沿 P0 并行深度 `AlongsideP0Depth` | 预取半径上限 `MaxPrefetchRadius` | 头部预读 `PreferBufferedHeaderRead` | 允许全扫流 `AllowFullScanMetadata` | 探活节奏 `HealthCheckInterval` | 修订时间容差 `RevisionTimeTolerance` |
|---|---|---|---|---|---|---|---|---|
| `LocalFast` | `8` | 不额外限流（取设置值） | `2` | 沿用设置 | `false` | `true` | `3s` | `0s` |
| `RemovableUsb` | `2` | `1` | `1` | `3` | `true` | `true` | `5s` | `2s` |
| `NetworkFile` | `3` | `1` | `1` | `3` | `true` | `true` | `12s` | `2s` |
| `RemoteProtocol` | `1` | `1` | `0` | `0` | `false` | `false` | `0`（禁用） | `0s` |

  - 本地引用构造时经平台卷探测接口（`LocalStorageProfile`）判定一次，目录枚举产出的子项直接继承父目录画像；Android SAF 等协议引用由平台提供方经卷管理器/授权根探测归档。
- **并发 / 故障语义与禁止事项**：
  - 平台卷探测必须同步、幂等且不抛异常；探测不可用或异常时安全回落 `LocalFast`，不得阻断引用构造。
  - 严禁按“是否具备本地路径”简单二分调度策略（挂载点下的 USB 盘或 SMB/NFS 网络盘虽有本地路径，仍必须受慢速画像约束）。

### STOR-04 修订比对（`StorageRevision`） · 必须

- **规则意图 / 不变量**：`StorageRevision(Size, LastModified, Version)` 用于在原子写、安全模式预检与落地缓存复用中检测外部并发修改。
- **触发与边界**：
  - `Matches(current, lastModifiedTolerance)` 对期待值中非空的字段逐项核对：`Size` 必须精确相等；`Version` 必须按序数精确相等；`LastModified` 差值绝对值不得超过传入的 `lastModifiedTolerance`（通常取所属引用 `Profile.RevisionTimeTolerance`）。
  - 期待值三字段均为空时视为无需复核；`lastModifiedTolerance` 不得为负值。
- **并发 / 故障语义与禁止事项**：
  - 严禁对 FAT32/exFAT 或 SMB/NAS 等 2 秒时间粒度卷执行零容差严格时间比较而误报外部修改；修订不匹配时必须抛出 `StorageError.ChangedExternally` 中止写入。

### STOR-05 高效枚举与头部顺序预读 · 必须

- **规则意图 / 不变量**：在浏览大目录及慢速介质时消除逐文件元数据系统调用放大与高频随机小读。
- **触发与边界**：
  - 本地目录枚举（`LocalFolderRef.GetItemsAsync`）必须使用单次系统枚举流（`FileSystemEnumerable`）在枚举目录项的同时抓取基础属性快照（`TryGetEnumeratedBasicProperties()`），后续尺寸/修改时间读取直接消费该快照而不额外发起 `stat` 查询。
  - 元数据读取统一经 `StorageMetadataStream.OpenMetadataReadAsync`：当 `Profile.PreferBufferedHeaderRead` 为 `true` 且底层流支持 `CanSeek` 时，包装为 `BufferedHeaderStream`（首次读取按 `DefaultHeaderBytes` = 192 KB 顺序预读头部窗口，超出窗口按 `DefaultChunkBytes` = 128 KB 块透明按绝对偏移回退读取）。
- **并发 / 故障语义与禁止事项**：
  - 底层流不可 Seek 时必须保持原流直接返回，不得为了包装预读流而破坏可读性或整文件缓存到内存。
  - 包装流构造失败时必须及时释放已打开的底层流，防止文件句柄泄漏。

## 3. 访问租约与扩展协议契约

### STOR-06 访问会话与权限租约（`IStorageAccessSession`） · 必须

- **规则意图 / 不变量**：确保平台级文件访问授权（安全作用域书签、SAF 授权、本地访问会话）的生命周期与目录快照严格绑定，避免租约泄露或过早撤销。
- **触发与边界**：
  - 宿主通过注入 `IStorageAccessSessionFactory` 为每次打开请求创建 `IStorageAccessSession`，统一持有根目录及按需附加项（`Attach`）的访问租约。
  - iOS 安全作用域必须成对执行启用与停止；Android SAF 负责校验与补取持久授权，关闭会话时不主动撤销系统管理的持久授权。
  - **交接纪律**：新快照成功提交到文件源时方释放被取代会话的旧租约；打开失败或取消时随新建会话立即释放；当前活跃快照的租约保留至下次替换或工作区销毁。
  - 本地只读流（`LocalFileRef.OpenReadAsync`）必须以 `FileShare.ReadWrite | FileShare.Delete` 打开；本地原子写（`LocalFileRef.AtomicWriteAsync`）必须采用同目录唯一临时文件写入、写后 Flush（含底层刷盘）、写前后修订复核及同卷替换（保留必要文件属性与权限位），并在失败时尝试清理临时/备份文件。
- **并发 / 故障语义与禁止事项**：
  - 本地预览读流严禁独占锁定文件而阻塞外部修改、删除或本应用的原子替换；`IFolderRef.CreateFileWithContentAsync` 创建新文件前必须检查目标不存在，目标已存在时抛 `StorageError.ChangedExternally` 绝不覆盖，写入失败时尽力删除半成品。

### STOR-07 协议源快速通道（扩展契约） · 可以

- **规则意图 / 不变量**：为远端协议源（如 PTP 相机、无线传输协议）预留零开流元数据与缩略图直读扩展面，避免在浏览目录期间触发整文件拉取。
- **触发与边界**：
  - `IPrefetchedMetadataProvider`：引用可在枚举期通过 `TryGetPrefetchedMetadata()` 返回 `PrefetchedPhotoMetadata`（含拍摄墙钟、时区、亚秒、像素尺寸、机身字段、协议唯一标识与协议只读星级 `ProtocolRating`）。仅当 `Profile.AllowFullScanMetadata == false` 时，扫描管线启用该快路径跳过开流扫头；若返回 `null` 或非协议受限档位，消费者无感回落标准文件头读取路径。
  - `IEmbeddedThumbnailProvider`：引用可实现 `OpenThumbnailStreamAsync(EmbeddedThumbnailTier)`，按 `ListThumb`（胶片栏缩略图）或 `QuickPreview`（主图顶替低分辨率预览）直出缩略图流；返回 `null` 或未实现时无感回落标准解码流路径。
- **并发 / 故障语义与禁止事项**：
  - `PrefetchedPhotoMetadata.ToIdentityProbe` 转换时，协议未提供的拍摄字段必须保持 `null`，严禁以文件修改时间填补拍摄墙钟。

### STOR-08 本地物化缓存（`MaterializedFileCache`，扩展契约） · 应当

- **规则意图 / 不变量**：为不支持高效随机访问或远端只读源提供受控本地落地通道，保障多组件并发消费时的单次传输、断电抗污与租约安全。
- **触发与边界**：
  - 实现 `IFileMaterializer` 契约，以 `(StorageId, Size, Revision)` 派生稳定内容键（SHA-256 哈希映射至本地缓存文件）。
  - **在途去重与原子落盘**：同键并发请求合并为单次下载任务；下载写入临时文件，若源流可寻址则从保留的临时偏移断点续传，完整写完并校验后原子改名落位；未完成落盘的半成品绝不进入缓存索引或暴露给任何调用方。
  - **租约与容量治理**：`MaterializeAsync` 返回 `MaterializedFile` 只读租约（`OpenRead()` 仅提供只读流），持有期间引用计数锁定条目不被 LRU 淘汰；租约释放后超额条目按最近最少使用顺序回收磁盘文件。
- **并发 / 故障语义与禁止事项**：
  - 单次请求的取消令牌仅取消该调用方的等待，不中途打断同键其它正在等待的共享下载；仅当某下载全部等待方退出且非可续传完成状态时才终止下载并清理或保留合法断点。
  - 缓存实例释放后，已完整落位的缓存文件应当支持在下一实例中按内容键恢复校验复用，严禁恢复未原子落位的临时文件。
