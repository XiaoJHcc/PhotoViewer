# Core/Storage — 平台中立存储抽象

> 模块内手册。本地路径统一用 [LocalStorageRefs.cs](LocalStorageRefs.cs) 的 `LocalFileRef`/`LocalFolderRef`；Android SAF 在 [AndroidStorageRefs.cs](../../../PhotoViewer.Android/Core/AndroidStorageRefs.cs)。存储访问统一经 `IStorageAccessSessionFactory` 注入；macOS 无安全作用域书签，直接走本地路径。文件选择器启动期注入 `IFilePickerService`。

`namespace PhotoViewer.Core.Storage`

- **身份与地址分离**：`StorageId` 是唯一身份（本地 `file:<文件系统认得的绝对路径>`，Windows 统一大写；SAF `android-document:<authority>:<documentId>`），在引用建立时缓存，读取只消费缓存。`Path` 只作打开地址与日志，`TryGetLocalPath()` 只作本地优化，二者都不替代身份比较或能力判断。
- **身份规范化**：macOS / iOS 在安全作用域内用 `realpath(3)` 取一次实际拼写；最终项是符号链接或尚不存在时只规范父目录、保留调用方拼写；探测不可用退回词法身份。

| 文件 | 模块 | 职责 |
|---|---|---|
| [StorageRefs.cs](StorageRefs.cs) | 存储项引用 | `IStorageItemRef`/`IFileRef`/`IFolderRef`/`StorageItemBasicProperties`；Core 与 VM 只依赖本组契约，平台实现注入。 |
| [StorageItemId.cs](StorageItemId.cs) | 唯一身份 | `StorageItemId` 的本地/提供者构造与 URI 归一化；比较一律用它，不用路径字符串。 |
| [LocalStorageIdentity.cs](LocalStorageIdentity.cs) | 本地身份规范化 | `file:` 身份串构造：Windows 大写；macOS `realpath(3)` 取实际拼写（最终项链接不跟随）；失败退回词法身份。 |
| [StorageCapabilities.cs](StorageCapabilities.cs) | 能力三态 | `Unknown`/`Supported`/`Unsupported` × 随机写、原子替换、子项新建、删除、持久授权；含写入复核用 `StorageRevision`。 |
| [StorageWriteSession.cs](StorageWriteSession.cs) | 随机读写会话 | `IStorageRandomAccessSession`：长度、修订、定长读写、`SetLengthAsync`、`FlushAsync`，全部接受取消；本地实现刷盘。 |
| [StorageException.cs](StorageException.cs) | 类型化错误 | `StorageError` 语义分类 + `StorageException`；平台异常经 `From` 归一化，调用方按语义分支而非消息文本。 |
| [LocalStorageRefs.cs](LocalStorageRefs.cs) | 本地文件系统实现 | 除 `PersistAccess` 外全能力；唯一临时文件 + 原子替换；读取按读写与删除共享打开，查看器不锁文件。 |
| [FilePickerService.cs](FilePickerService.cs) | 文件选择器门面 | `FilePickFilter` + `IFilePickerService` + `FilePicker` 门面；`PreferFolderPicker` 声明主入口为目录选择，不按 OS 判断。 |
| [StorageAccessSession.cs](StorageAccessSession.cs) | 打开会话访问租约 | `IStorageAccessSession`（`Attach` + `Dispose`）与工厂：一次打开的根/附加项权限随会话持有，换代成功释放旧租约。 |
