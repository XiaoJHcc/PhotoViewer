# Core/Storage — 平台中立存储抽象

> 模块内手册。纯契约在 `namespace PhotoViewer.Core.Storage`（B0），本地实现与 I/O 流在 [IO/](IO/) 的 `namespace PhotoViewer.Core.Storage.IO`（B1）。本地路径统一用 [IO/LocalStorageRefs.cs](IO/LocalStorageRefs.cs) 的 `LocalFileRef`/`LocalFolderRef`；Android SAF 在 [AndroidStorageRefs.cs](../../../PhotoViewer.Android/Core/AndroidStorageRefs.cs)。存储访问统一经 `IStorageAccessSessionFactory` 注入；macOS 无安全作用域书签，直接走本地路径。文件选择器启动期注入 `IFilePickerService`：头工程经 B3 `AppBootstrap.RegisterFilePicker` 注入，替换守卫由 `AppBootstrap` 静态构造器安装（冻结后拒绝替换并保持旧实现）；`LocalStorageProfile` 的卷探测同样经 `AppBootstrap.RegisterStorageProfileProbe` 注入。

`namespace PhotoViewer.Core.Storage`（B0）· `namespace PhotoViewer.Core.Storage.IO`（B1）

- **身份与地址分离**：`StorageItemId` 是唯一身份（本地 `file:<文件系统认得的绝对路径>`，Windows 统一大写；SAF `android-document:<authority>:<documentId>`），引用上的 `StorageId` 属性返回该值，在引用建立时缓存，读取只消费缓存。`Path` 只作打开地址与日志，`TryGetLocalPath()` 只作本地优化，二者都不替代身份比较或能力判断。
- **身份规范化**：macOS / iOS 在安全作用域内用 `realpath(3)` 取一次实际拼写；最终项是符号链接或尚不存在时只规范父目录、保留调用方拼写；探测不可用退回词法身份。目录枚举只规范化父目录一次，子项身份由父规范前缀拼接，不再逐文件探测。
- **访问画像**：`StorageProfile` 描述并发边界、预取深度、元数据读取方式、探活节奏与时间戳容差，与描述「能不能做」的 `StorageCapabilities` 正交。本地引用构造时经 `LocalStorageProfile` 探测一次，枚举子项继承父目录画像。
- **修订复核**：`StorageRevision.Matches` 统一口径——大小精确、版本串按序数、修改时间按调用方传入的容差比对（慢速介质取自 `Profile.RevisionTimeTolerance`）。

| 文件 | 模块 | 职责 |
|---|---|---|
| [StorageRefs.cs](StorageRefs.cs) | 存储项引用 | `IStorageItemRef`/`IFileRef`/`IFolderRef`/`StorageItemBasicProperties`；Core 与 VM 只依赖本组契约，平台实现注入。 |
| [StorageProfile.cs](StorageProfile.cs) | 介质画像 | `StorageAccessTier` 四档与 `StorageProfile` 值类型；四档默认基线与按档取值。 |
| [IO/LocalStorageProfile.cs](IO/LocalStorageProfile.cs) | 本地画像探测 | `Configure` 注入平台卷探测，`Detect` 一次判定并按本机高速卷兜底。 |
| [StorageItemId.cs](StorageItemId.cs) | 唯一身份 | `StorageItemId` 的提供者构造与非 `file:` URI 归一化；比较一律用它，不用路径字符串。本地 `file:` 身份由 `LocalStorageIdentity` 构造。 |
| [IO/LocalStorageIdentity.cs](IO/LocalStorageIdentity.cs) | 本地身份规范化 | `file:` 身份的公开工厂（本地路径 / 已解析路径 / 枚举子项 / `file:` URI）：Windows 大写；macOS `realpath(3)` 取实际拼写（最终项链接不跟随）；失败退回词法身份。目录枚举复用一次父目录规范化。 |
| [StorageCapabilities.cs](StorageCapabilities.cs) | 能力与修订 | `Unknown`/`Supported`/`Unsupported` × 随机写、原子替换、子项新建、删除、持久授权；含写入复核用 `StorageRevision` 与容差比较。 |
| [PrefetchedMetadata.cs](PrefetchedMetadata.cs) | 预取元数据 | 枚举阶段已知的拍摄时间、尺寸、机身与协议星级（`PrefetchedRating` 纯值读数，不依赖 Exif 评分快照）；身份探针转换在 `Core.Exif.PrefetchedMetadataExtensions`。`IPrefetchedMetadataProvider` 可选能力，拍摄时间未知时为 null。 |
| [EmbeddedThumbnail.cs](EmbeddedThumbnail.cs) | 内嵌缩略图 | `EmbeddedThumbnailTier` 与 `IEmbeddedThumbnailProvider`：协议源按档直接给出缩略图流。 |
| [IO/BufferedHeaderStream.cs](IO/BufferedHeaderStream.cs) | 头部预读流 | 只读可 Seek 包装：首次顺序预读 192 KB，窗口后按 128 KB 块回退；窗口内 Seek/小读零底层往返。 |
| [IO/StorageMetadataStream.cs](IO/StorageMetadataStream.cs) | 元数据打开门面 | `OpenMetadataReadAsync`：`Profile.PreferBufferedHeaderRead` 时包装头部预读流，否则返回原流。 |
| [FileMaterializer.cs](FileMaterializer.cs) | 落地契约 | `IFileMaterializer` 返回 `IMaterializedFile` 租约（本地路径、大小、同步/异步只读流），使用期间保证文件不被回收。 |
| [IO/MaterializedFileCache.cs](IO/MaterializedFileCache.cs) | 落地缓存 | `IFileMaterializer` 本地实现：`StorageItemId + Size + Revision` 内容键、完整下载后原子落地、同键在途去重、可寻址源断点续传、跨实例命中、LRU 回收与只读租约。 |
| [StorageWriteSession.cs](StorageWriteSession.cs) | 随机读写契约 | `StorageAccessMode` 与 `IStorageRandomAccessSession`：长度、修订、定长读写、`SetLengthAsync`、`FlushAsync`，全部接受取消。 |
| [IO/LocalRandomAccessSession.cs](IO/LocalRandomAccessSession.cs) | 本地随机读写会话 | `IStorageRandomAccessSession` 的本地实现，写入后刷盘。 |
| [StorageException.cs](StorageException.cs) | 类型化错误 | `StorageError` 语义分类 + `StorageException`；平台异常经 `From` 归一化，调用方按语义分支而非消息文本。 |
| [IO/LocalStorageRefs.cs](IO/LocalStorageRefs.cs) | 本地文件系统实现 | 除 `PersistAccess` 外全能力；唯一临时文件 + 原子替换；枚举单次取名称/目录标记/大小/修改时间并附属性快照；读取按读写与删除共享打开，查看器不锁文件。 |
| [FilePickerService.cs](FilePickerService.cs) | 文件选择器门面 | `FilePickFilter` + `IFilePickerService` + `FilePicker` 门面；`PreferFolderPicker` 声明主入口为目录选择，不按 OS 判断。 |
| [StorageAccessSession.cs](StorageAccessSession.cs) | 打开会话访问租约 | `IStorageAccessSession`（`Attach` + `Dispose`）与 `IStorageAccessSessionFactory`：一次打开的根/附加项权限随会话持有，换代成功释放旧租约。 |
| [IO/LocalStorageAccessSessionFactory.cs](IO/LocalStorageAccessSessionFactory.cs) | 本地产权会话 | 本地默认工厂：非本地项按不支持拒绝。 |
