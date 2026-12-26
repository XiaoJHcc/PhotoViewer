# 存储抽象与介质感知规范（STOR）

**意图**：将文件系统的路径、身份、访问能力、介质代价、权限租约与远端落地缓存解耦，使浏览、解码与评分事务以统一契约兼容本机高速卷、可移动介质、网络共享及远端协议源。

## 1. 身份与能力

### STOR-01 存储身份与地址分离 · 必须

- **意图**：`StorageItemId` 是缓存键、去重表与持久加速键中唯一稳定的存储项标识；`Path` 与 `TryGetLocalPath()` 只表达地址与可选本地优化。
- **规则**：
  - 本地身份为 `file:<规范绝对路径>`。Windows 以 `ToUpperInvariant` 序数大写归一（适配大小写不敏感的默认卷）；macOS 及需要实际拼写的卷以文件系统返回的磁盘拼写为准（含 Unicode 规范化形式），外部传入路径先解析为磁盘拼写再生成身份。
  - Android SAF 文档身份为 `android-document:<authority>:<documentId>`（`StorageItemId.FromProvider`）；其它 URI 源取规范 URI。由目录枚举、`FindFileAsync` 或 `CreateFileAsync` 产出的 SAF 文件引用须传递已知的真实直接父目录（保持相同作用域、树根与权限）；对无法证明直接父目录位于当前授权树内的独立不透明 SAF 文档 URI，推导父目录返回 `null`，不得盲目回落树根。
  - 目标不存在或最终项为符号链接时，只规范化父目录，最终项保留调用方拼写，不把链接身份合并到目标文件。
  - 目录枚举只在进入目录时解析一次规范前缀，子项身份由规范前缀与磁盘枚举名直接拼接，不逐项解析路径。
- **禁止与故障**：
  - 身份在引用构造时固化，读取 `StorageId` 不再触碰文件系统；路径解析失败时退回给定绝对路径，引用构造不抛异常。
  - 禁止把 `TryGetLocalPath() != null` 当作存在性、可写性或高速卷的判据。

### STOR-02 能力三态与实证原则 · 必须

- **意图**：`StorageCapabilities`（`RandomAccessWrite`、`AtomicReplace`、`CreateChild`、`AtomicCreate`、`Delete`、`PersistAccess`）以 `Unknown` / `Supported` / `Unsupported` 如实区分已知支持、已知不支持与未实证。`AtomicCreate` 为显式独立能力，不得仅凭 `CreateChild` 与 `AtomicReplace` 自动推导。
- **规则**：
  - 浏览与枚举期间不得为探测可写性而试写、创建探针文件或修改元数据。
  - 写入事务执行前，除确认声明能力不为 `Unsupported`，还必须实际取得可定位读写句柄（`OpenRandomAccessAsync(StorageAccessMode.ReadWrite)`）实证随机读写能力。
- **禁止与故障**：
  - 禁止凭 POSIX 权限位、只读属性、扩展名或 URI 协议推定原位写入必然成功；取不到可定位读写句柄时按 `StorageError.Unsupported` 或权限失败处理。

## 2. 介质画像与流读取

### STOR-03 介质画像（`StorageProfile`） · 必须

- **意图**：以与能力正交的四档访问代价模型（`StorageAccessTier`）统一约束后台并发与读取策略。
- **规则**：

| 档位 | 元数据并发 | 解码并发 | 沿 P0 并行深度 | 预取半径上限 | 头部预读 | 允许整扫元数据 | 探活间隔 | 修订时间容差 |
|---|---|---|---|---|---|---|---|---|
| `LocalFast` | `8` | 不额外限流 | 不额外限流 | 不额外限流 | 否 | 是 | `3s` | `0s` |
| `RemovableUsb` | `2` | `1` | `1` | `3` | 是 | 是 | `5s` | `2s` |
| `NetworkFile` | `3` | `1` | `1` | `3` | 是 | 是 | `12s` | `2s` |
| `RemoteProtocol` | `1` | `1` | `0` | `0` | 否 | 否 | 禁用 | `0s` |

  - 本地引用构造时经平台卷探测端口判定一次，枚举子项继承父目录画像；协议引用由平台提供方按卷管理器或授权根归档。
- **禁止与故障**：
  - 卷探测必须同步、幂等且不抛异常；不可用或异常时回落 `LocalFast`，不阻断引用构造。
  - 禁止按「是否有本地路径」二分调度策略：挂载点下的 USB 盘与 SMB/NFS 盘仍受慢速画像约束。

### STOR-04 修订比对（`StorageRevision`） · 必须

- **意图**：`StorageRevision(Size, LastModified, Version)` 用于原子写、安全模式预检与落地缓存复用中检测外部并发修改。
- **规则**：
  - `Matches(current, tolerance)` 逐项核对期待值中非空的字段：`Size` 精确相等；`Version` 序数精确相等；`LastModified` 差值绝对值不超过 `tolerance`（取所属引用画像的修订时间容差）。
  - 期待值三字段均为空时视为无需复核；容差不得为负。
- **禁止与故障**：
  - 禁止对 2 秒时间粒度卷（FAT32/exFAT、SMB/NAS）做零容差比较而误报外部修改；不匹配时抛 `StorageError.ChangedExternally` 并中止写入。

### STOR-05 高效枚举与头部顺序预读 · 必须

- **意图**：浏览大目录与慢速介质时消除逐文件系统调用放大与高频随机小读。
- **规则**：
  - 本地目录枚举以单次系统枚举流在枚举目录项的同时取得基础属性快照，后续尺寸与修改时间读取直接消费快照，不再逐项查询。
  - 元数据读取统一经 `OpenMetadataReadAsync`：画像要求头部预读且底层流可 Seek 时，包装为头部预读流——首读顺序预读头部窗口，窗口外按块透明回退到绝对偏移读取（窗口与块尺寸属实现调参，见 [Core/Storage/AGENTS.md](../../PhotoViewer/Core/Storage/AGENTS.md)）。
- **禁止与故障**：
  - 底层流不可 Seek 时原样返回，不为包装而整文件缓存到内存。
  - 包装失败时立即释放已打开的底层流。

## 3. 访问租约与扩展协议

### STOR-06 访问会话、读共享与原子写 · 必须

- **意图**：平台访问授权（安全作用域书签、SAF 授权、本地访问会话）的生命周期与目录快照严格绑定；本地读写不互相阻塞。
- **规则**：
  - 宿主注入 `IStorageAccessSessionFactory`，每次打开请求创建一个 `IStorageAccessSession`，持有根目录及按需附加项（`Attach`）的租约。
  - iOS 安全作用域成对启用与停止；Android SAF 校验并补取持久授权，关闭会话时不撤销系统管理的持久授权。
  - **交接纪律**：新快照成功提交到文件源时才释放被取代会话的租约；打开失败或取消时立即释放新建会话；当前快照的租约保留至下次替换或工作区销毁。
  - 本地只读流以 `FileShare.ReadWrite | FileShare.Delete` 打开。
  - 本地原子写采用同目录唯一临时文件 → 写后刷盘 → 写前后修订复核 → 同卷替换（保留必要属性与权限位），失败时尽力清理临时与备份文件。
- **禁止与故障**：
  - 读流不得独占锁定文件而阻塞外部修改、删除或本应用的原子替换。
  - `CreateFileWithContentAsync` 目标已存在时抛 `StorageError.ChangedExternally`，绝不覆盖；写入失败时尽力清理临时半成品。仅当目标目录显式声明 `AtomicCreate == Supported` 并实现真实原子新建（同目录临时文件落盘后原子改名落位；本地、iOS 安全作用域本地与 Android 本地路径正确透传，Android SAF 声明 `Unsupported`）时才允许执行；`IFolderRef` 默认实现不得调用 `CreateFileAsync` 暴露可见空文件，对 `Unknown` 与 `Unsupported` 均在规划与执行前直接以 `StorageError.Unsupported` 拒绝。

### STOR-07 协议源快速通道 · 可以

- **意图**：为远端协议源（PTP 相机、无线传输协议等）提供零开流元数据与缩略图直读扩展面，避免浏览期间整文件拉取。
- **规则**：
  - `IPrefetchedMetadataProvider`：引用可在枚举期经 `TryGetPrefetchedMetadata()` 返回拍摄墙钟、时区、亚秒、像素尺寸、机身字段、协议唯一标识与协议只读星级。仅当画像不允许整扫元数据时，扫描管线消费该快路径；返回 `null` 时回落标准头读取。
  - `IEmbeddedThumbnailProvider`：按 `ListThumb`（胶片栏）或 `QuickPreview`（主图顶替预览）直出缩略图流；返回 `null` 或未实现时回落标准解码。
- **禁止与故障**：
  - 预取元数据转换为身份探针时，协议未提供的拍摄字段保持 `null`，禁止以文件修改时间填补拍摄墙钟。

### STOR-08 本地物化缓存（`IFileMaterializer`） · 应当

- **意图**：为不支持高效随机访问的远端只读源提供单次传输、断电抗污、租约安全的本地落地通道。
- **规则**：
  - 以 `(StorageId, Size, Revision)` 派生稳定内容键映射到数据根缓存目录（`ARCH-08`）中的文件。
  - 同键并发请求合并为单次下载（遵循 `ARCH-09` 单飞取消约定）；写入临时文件，源可寻址时可断点续传，完整写完并校验后原子改名落位。
  - `MaterializeAsync` 返回只读租约，持有期间条目不被淘汰；租约释放后超额条目按 LRU 回收。
- **禁止与故障**：
  - 未原子落位的半成品不得进入索引、暴露给调用方或在下一实例中恢复；已落位文件可在下一实例按内容键校验复用。
