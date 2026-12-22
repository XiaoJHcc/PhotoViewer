# Core/Storage — 存储抽象（B0）与本地 IO 实现（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Storage`（B0 纯契约）与 `namespace PhotoViewer.Core.Storage.IO`（B1 本地实现与流）。统一跨介质存储引用、稳定身份、三态能力、介质画像、头部预读、随机读写、访问租约与本地物化缓存。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-01/02/07）
- 上游规范：[Design/backend/01-storage.md](../../../Design/backend/01-storage.md)（STOR-01–09）· Android SAF 端实现：[AndroidStorageRefs.cs](../../../PhotoViewer.Android/Core/AndroidStorageRefs.cs)

## 依赖与消费边界

- **依赖**：B0 `Core.Storage` 仅依赖 `Core.Design`（`StorageException` 错误文案）；B1 `Core.Storage.IO` 仅依赖 `Core.Storage` 与 `Core.Platform`（`LocalStorageProfile` 使用 `PlatformFreezeGate`）。
- **主要消费方**：B0 `Core.Platform`（仅引用 `Core.Storage`）；B1 `Core.Database`、`Core.Settings`、`Core.Exif`、`Core.Decoding`；B2 `Core.Library`、`Core.Image`、`Core.Rating`、`Core.AI`；B3 `Bootstrap`、`ViewModels.*`；B4 四端原生壳与 `PhotoViewer.Apple`；`Tools/`。
- **硬边界**：`Core.Storage` 零本地 I/O、零反引 `Core.Storage.IO` / `Core.Platform` / `Core.Identity` / `Core.Exif`（`FilePicker` 替换守卫由 `AppBootstrap` 静态构造器经委托安装；`PrefetchedPhotoMetadata` 到身份探针的转换在 B1 `Core.Exif`）。

## 代码文件索引

### B0：`PhotoViewer.Core.Storage`（纯契约，11 文件）

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [StorageRefs.cs](StorageRefs.cs) | `IStorageItemRef`、`IFileRef`、`IFolderRef`、`StorageItemBasicProperties` | 存储项、文件、目录与基础属性快照纯契约。 |
| [StorageItemId.cs](StorageItemId.cs) | `StorageItemId` | 稳定跨路径身份值类型与非 `file:` URI 归一化（`file:` URI 归 `LocalStorageIdentity`）。 |
| [StorageCapabilities.cs](StorageCapabilities.cs) | `StorageCapability`、`StorageCapabilities`、`StorageRevision` | 五项三态能力矩阵与含容差比对的修订快照。 |
| [StorageProfile.cs](StorageProfile.cs) | `StorageAccessTier`、`StorageProfile` | 四档介质画像及并发、预读、探活与时间容差基线。 |
| [StorageException.cs](StorageException.cs) | `StorageError`、`StorageException` | 语义化存储错误分类与平台异常归一化门面。 |
| [StorageAccessSession.cs](StorageAccessSession.cs) | `IStorageAccessSession`、`IStorageAccessSessionFactory` | 打开会话权限租约契约，随会话释放附加项访问权。 |
| [StorageWriteSession.cs](StorageWriteSession.cs) | `StorageAccessMode`、`IStorageRandomAccessSession` | 定长随机读写、调整长度与刷盘会话契约。 |
| [FileMaterializer.cs](FileMaterializer.cs) | `IFileMaterializer`、`IMaterializedFile` | 远端只读文件本地落地与防回收租约契约。 |
| [PrefetchedMetadata.cs](PrefetchedMetadata.cs) | `PhotoPixelSize`、`PrefetchedRating`、`PrefetchedPhotoMetadata`、`IPrefetchedMetadataProvider` | 枚举阶段已知元数据与协议星级纯值载体（不依赖 Exif 评分模型）。 |
| [EmbeddedThumbnail.cs](EmbeddedThumbnail.cs) | `EmbeddedThumbnailTier`、`IEmbeddedThumbnailProvider` | 协议源列表图/顶替预览图直出缩略流可选能力。 |
| [FilePickerService.cs](FilePickerService.cs) | `FilePickFilter`、`IFilePickerService`、`FilePicker` | 文件/目录选择器契约与启动期注入门面（`PreferFolderPicker`）。 |

### B1：`PhotoViewer.Core.Storage.IO`（本地实现与 I/O 流，9 文件）

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [IO/LocalStorageRefs.cs](IO/LocalStorageRefs.cs) | `LocalFileRef`、`LocalFolderRef` | 本地文件与目录实现：读共享、唯一临时文件原子替换、枚举附属性快照。 |
| [IO/LocalStorageIdentity.cs](IO/LocalStorageIdentity.cs) | `LocalStorageIdentity` | 本地 `file:` 身份规范化：Windows 大写、macOS `realpath(3)` 解析与枚举前缀拼接。 |
| [IO/LocalStorageProfile.cs](IO/LocalStorageProfile.cs) | `LocalStorageProfile` | 卷画像探测入口：过 `PlatformFreezeGate` 注入探针，失败回退 `LocalFast`。 |
| [IO/LocalStorageAccessSessionFactory.cs](IO/LocalStorageAccessSessionFactory.cs) | `LocalStorageAccessSessionFactory` | 本地默认访问会话工厂，非本地项按不支持拒绝。 |
| [IO/LocalRandomAccessSession.cs](IO/LocalRandomAccessSession.cs) | `LocalRandomAccessSession` | `IStorageRandomAccessSession` 本地文件实现，支持修订校验与写入刷盘。 |
| [IO/BufferedHeaderStream.cs](IO/BufferedHeaderStream.cs) | `BufferedHeaderStream` | 只读可 Seek 头部预读包装：首读 192 KB 窗口、后续 128 KB 块回退。 |
| [IO/StorageMetadataStream.cs](IO/StorageMetadataStream.cs) | `StorageMetadataStream` | 元数据打开门面：按 `Profile.PreferBufferedHeaderRead` 自动包装预读流。 |
| [IO/MaterializedFileCache.cs](IO/MaterializedFileCache.cs) | `MaterializedFileCache`、`MaterializedFile` | `IFileMaterializer` 本地缓存实现：内容键去重、断点续传、原子落地与 LRU 租约回收。 |
| [IO/StorageWriteLock.cs](IO/StorageWriteLock.cs) | `StorageWriteLock` | 进程级物理写事务锁（`StorageItemId` 排序去重互斥）与本地缺失子文件写锁身份预计算。 |

## 本模块硬约束

- **身份与地址分离**：比较一律用 `StorageItemId`（引用建立时缓存于 `StorageId`），`Path` 仅作地址与日志、`TryGetLocalPath()` 仅作本地优化；枚举只规范化父目录一次，子项前缀拼接不再逐文件 `realpath(3)` 探测。
- **画像与能力正交**：`StorageProfile` 在引用构建时探测一次、枚举子项直接继承父目录画像；`StorageRevision.Matches` 对大小精确比对、版本串按序数、修改时间按调用方传入容差比对。
- **共享读与原子写**：本地读取按读写与删除共享打开（不锁外置编辑器文件）；原子替换须写唯一临时文件后替换；物化缓存租约释放前严禁 LRU 回收对应本地文件。
- **物理写事务锁（STOR-09）**：进程内物理元数据写方共用 `StorageWriteLock`；按 `StorageItemId.Value` Ordinal 去重排序依次获取、逆序释放，锁覆盖预检/复核/提交/回读与补偿；等锁取消释放本次已取锁，新建前按 `LocalStorageIdentity` 缺失叶规则预计算身份并在锁内 `FindFileAsync` 复查。
