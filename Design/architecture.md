# PhotoViewer 架构与跨模块流程

> 从根 `AGENTS.md` 移出的长期说明，按需阅读。入口与文档索引见 [AGENTS.md](../AGENTS.md)。
> 后台分层导览、依赖拓扑与代码落点地图见 [docs/backend-architecture.md](../docs/backend-architecture.md)；正式后台约束性行为契约见 [Design/backend/README.md](backend/README.md)；短期重构进度、分支与下一步见 [Plans/native-rebuild-handoff.md](../Plans/native-rebuild-handoff.md)。
> 章节编号沿用原根文档（4–6），以便模块手册中的「架构文档 §4/§5/§6」引用继续有效。

## 4. 平台差异化实现

各头工程的 `Core/` 目录放置平台相关实现，启动时通过 `Program.cs` / `MainActivity` / `AppDelegate` 注入。

| 能力 | Windows | macOS | Android | iOS |
|---|---|---|---|---|
| HEIF 解码器 | `PhotoViewer.Core.Decoding.Heif.FastHeifDecoder`（共享工程；优先 `WindowsHardwareHevcDecoder` 经 `pvhevc.dll` FFmpeg `D3D11VA` 硬解 8/10bit 4:2:0 瓦片并在显存内完成拼接、色彩与 Mitchell 缩放，4:2:2/12bit 或不可用回落 `pvhevc.dll` 多核 CPU；超出支持面回落 `LibHeifDecoder`） | `MacHeifDecoder` | 展示解码器内置 `PhotoViewer.Core.Decoding.Heif.FastHeifDecoder`（优先 `AndroidHardwareHevcDecoder` VPU 硬解 8/10bit 4:2:0 瓦片，不可用或 4:2:2 回落 `libpvhevc.so`），胶片缩略图与兜底链 `AndroidLibHeifDecoder`（容器 `thmb` 项 → 快速路径 → `AndroidHeifDecoder` → libheif） | `iOSHeifDecoder`（缩略图与平台 8 位 HEIF 路径；主图走展示解码器） |
| RAW 解码器 | `WindowsRawDecoder`（系统 WIC RAW 引擎，按相机 `DefaultCrop` 裁切，支持直出 8 位 RGBA/BGRA；解码器缺失或失败时只接受与有效成像区一致的整幅内嵌 JPEG） | `MacRawDecoder`（复用 ImageIO，供缩略图与旧路径；主图走展示解码器） | `AndroidRawDecoder`（打包 LibRaw 0.22 `libpvraw.so` 全分辨率开发，`adjust_to_raw_inset_crop` 取相机成像区；`IQuickPreviewDecoder` 用内嵌预览做 STATE-01 低分辨率顶替，不拿预览冒充全分辨率） | `iOSRawDecoder`（复用 ImageIO，供缩略图兜底；主图走展示解码器：RAW 由 `ApplePresentationDecoder` 的 `CIRawFilter` 路径全分辨率解码，仅回退 ImageIO 时才是内嵌预览档） |
| 展示解码 / 编码 | `WindowsPresentationDecoder` + `WindowsPresentationEncodingPolicy`（8 位标准矩阵/纯矩阵 TRC ICC 源直出 `Rgba8` 由 D3D11 着色器线性化至 scRGB，10bit HEIF 与复杂 LUT ICC 输出 `RgbaF16` 线性 scRGB；输出由 `WindowsDisplayColor` 按实际 Advanced Color 状态选择系统管理或显示器 ICC 转换；真屏验证边界见 [status](status.md) SHELL-05） | `ApplePresentationDecoder` + `MacPresentationEncodingPolicy`（恒 RGBA16F 扩展线性 sRGB） | `AndroidPresentationDecoder` + `AndroidPresentationEncodingPolicy`（恒 8 位 Rgba8；Display P3 / sRGB 由解码器按表面能力选择） | `ApplePresentationDecoder` + `iOSPresentationEncodingPolicy`（代理 F16 / Full 8 位 Display P3 / 压力 ≥ Warning 代理也降 8 位） |
| 性能预算 | `WindowsPerformanceBudget` | `DefaultPerformanceBudget` | `AndroidPerformanceBudget` | `iOSPerformanceBudget` |
| ONNX 执行提供器 | DirectML EP | CoreML EP | XNNPACK / 平台实测加速器（失败回退 CPU） | **CPU**（CoreML EP 在 iOS 原生库中不受支持，注册失败记日志后回退，不静默） |
| 设置存储 | `FileSettingsStore`（默认，唯一临时文件 + 原子替换；验收/压测用隔离目录） | `AppleSettingsStore`（`NSUserDefaults` 单键；验收用隔离 `FileSettingsStore`） | `AndroidSettingsStorage`（`SharedPreferences` + `Commit`；压测/验收切隔离档） | `AppleSettingsStore`（`NSUserDefaults` 单键；验收用沙盒内隔离 `FileSettingsStore`） |
| 存储身份 / 本地引用 | `StorageItemId` + 共享 `LocalFileRef`/`LocalFolderRef` | `StorageItemId` + 共享 `LocalFileRef`/`LocalFolderRef` | SAF `android-document:<authority>:<documentId>` / 本地 `file:<路径>`，`AndroidStorageRefs` | `StorageItemId` + 共享 `LocalFileRef`/`LocalFolderRef`（沙盒内外统一） |
| 外部打开桥接 | `WindowsOpenPaths`（命令行/文件激活）+ `WindowsSingleInstance`（二次启动转发）→ `OpenRequestChannel` | `MacOpenPaths`（Finder / Dock / «打开方式» / 拖入）→ `OpenRequestChannel` | `AndroidBootstrapActivity` 转发 Intent（`ACTION_VIEW` / `ACTION_SEND` / `ACTION_SEND_MULTIPLE`）→ `AndroidNativeShell` → `OpenRequestChannel` | `iOSNativeAppDelegate` / scene → `iOSExternalOpenBridge` → `OpenRequestChannel`，主屏 `UIDropInteraction` 同路 |
| 存储访问 | 本地 `LocalStorageAccessSessionFactory` | 本地 `LocalStorageAccessSessionFactory`（无安全作用域书签） | `AndroidStorageAccessSessionFactory` + `AndroidStorageAccessManager`（持久授权校验/补取） | `iOSStorageAccessSessionFactory` + `iOSStorageAccessSession`（沙盒自有目录走本地，外部 URL 成对 Start/Stop 安全作用域） |
| 卷画像探测 | `WindowsStorageProfileProbe`（UNC / `GetDriveTypeW` / USB 总线） | `AppleStorageProfileProbe`（Darwin `statfs` + `NSUrl` 卷属性） | `AndroidStorageProfileProbe`（`StorageManager` / SAF authority） | `AppleStorageProfileProbe`（安全作用域内 `statfs` + `NSUrl` 卷属性） |

---

## 5. 跨模块关键流程

> 每个流程跨越多个模块,所以集中在此处而非任一子文档。子文档只描述模块内部行为,跨模块联动以**链接**指回这里。

### 5.1 图片加载流水线

1. **触发**：`MainViewModel.CurrentFile` 变化（用户切换图片）。
2. **分发**：各原生壳在 `CurrentFile` 变化时调用 `PhotoLoadSession.SetFile`，会话推进内部请求代际并调用 `BitmapLoader.GetBitmapAsync`：所需档位已在内存缓存时同步换上新图，旧图留屏到新纹理上屏（不插黑帧）；雾天增强已开启且需重算时保留前一张展示图，直到新增强图上屏；不在缓存中才立即把屏上产物置空（旧图不会冒充当前照片）并异步解码（STATE-01）。平台展示解码器实现 `IQuickPreviewDecoder` 时（已登记范围：RAW 初次解码），同一空窗期先上屏同源低分辨率顶替预览，真产物到达后原地替换；顶替图不入缓存、不触发上屏信号，真解码失败时撤下并按无图报错（STATE-02）。宿主按会话对外展示代际 `Generation` 区分切图与代理↔Full 热替换。
3. **分级代理解码**：适应态/浏览先解码**代理图**（目标 = 主图适应区物理像素框 × `image.proxy.overscan` 1.0，按每张照片显示朝向等比适配且不放大源图，代理像素与 Fit 态绘制矩形一致——配合 Fit 态物理整像素吸附做到单次降采样直接上屏；Apple 走 `CGImageSourceCreateThumbnailAtIndex`、JPEG 走 Skia codec 子采样、Windows/Android HEIF 走 HEVC 瓦片并行解码 + YUV 域重采样、RAW 走平台原生/WIC/LibRaw 缩解码，Android 普通 JPEG 与 HEIF/RAW 统一 Mitchell 核）上屏；**缩放超出代理能力 / 分析栏可见（细节预览要 100% 源）**时按需后台解码 Full，就绪后**同变换热替换**（几何基准 = 全分辨率逻辑尺寸，EXIF/`ImageOrientationInfo` 推导，`ImageSize` 恒定故无跳变）；快速翻页代际闸作废在途 Full。100% 及以上放大永远以 Full 呈现（硬约束）。缓存层两级条目同驻统一 LRU（`(StorageItemId, 尺寸档)` 键，Proxy 档命中规则：按源尺寸与显示朝向计算适应区目标，已有代理长边达到目标长边（允许 ±1px 平台取整容差）且保真度足够即复用）。**跨档复用**：请求代理时若同一 `StorageItemId` 的 Full 已驻留、长边足够且保真度不低于本次需求，直接返回 Full 而不解代理（F16 覆盖 8 位请求；iPad 8 位 Full 不满足 F16 代理请求，不得降保真度）。反向在 Full 档未命中时，只有代理产物已达源分辨率（图像长短边分别不小于已知源长短边）且保真度足够才可直接满足 Full 请求；同步缓存查询与异步请求遵循同一规则，只借原实例与调用方租约、不复制像素也不增加 Full 缓存条目。当前图（P0）代理解码失败时解码器自动回退解码 Full；两档都失败才由加载会话报「无法打开该图片」，屏上已有代理而 Full 失败只给非阻塞提示（IMAGE-03、STATE-02）。
4. **缓存 / 解码**（`BitmapLoader.GetBitmapAsync` 以 **P0** 运行，并由 `DecodeScheduler.TrackP0` 包裹，使后台工作线程在期间暂停）：
   - 先查 **LRU 内存缓存**，命中立即返回。
   - 未命中：进行**在途去重**（同一 `StorageItemId` 请求共享一个解码任务）→ **解码准入 `MemoryGovernor.TryAcquire`**（P0 豁免，非 P0 预算不足时以 `MemoryAdmissionException` 拒绝）→ **容量保障**（有效上限见 §5.5；先释放缓冲池空闲大缓冲，再按保留排名淘汰）→ 在线程池执行解码本体（`Task.Run`，续体保持在 UI 线程之外）：读取流 → 识别格式（JPG / HEIF）→ 解码 → **应用 EXIF 旋转** → 写入缓存 → 返回。Core 全程使用平台中立 `DecodedImage`（SkiaSharp 解码/旋转），由 `IFileRef` 提供流；原生壳直接把 `DecodedImage` 交 GPU 纹理上传，不再有 UI 位图适配层。返回值携带**调用方租约**（用完调用 `Release`；淘汰只归还缓存自己持有的那份，租约归零后缓冲才归还 `ImageBufferPool`）。
   - **代际闸门**：仅当 `generation == _loadGeneration && file is still CurrentFile` 时才交付上屏；过期结果直接丢弃（图片仍留在缓存中，无副作用）。
5. **显示**：原生主图宿主（`MetalPhotoView` / `iOSPhotoView` / `WindowsPhotoView` / `AndroidPhotoView`）上传纹理并按共享 `PhotoViewport` 的几何呈现；逻辑坐标系恒取全分辨率 `ImageSize`，与纹理实际像素解耦。四端均维护至少覆盖当前 + ±3 窗口的最近 GPU 纹理缓存（7 份，弱引用产物不持 CPU 租约）与同尺寸空纹理复用，使邻近窗口回切免去重复纹理上传。
6. **统一调度**（静态类 `DecodeScheduler`）：P0 当前图 / P1 可见缩略图与当前缩略图 / P2 邻居代理预取与排队缩略图 / P3 分析预热；同键去重并支持优先级提升；后台工作线程（并发度 = `Settings.NativePreloadParallelism`，Warning 压力下降为 1）在 P0 在途时暂停取新任务，纯事件驱动出队、不在 worker 槽内空睡阻塞 P1。标记为**可沿 P0 并行**的项（翻页方向上的前两张预取）不进这条队列，而走独立通道立即开跑（并发上限 `MaxAlongsideParallelism`），翻页时自动清理已滑出新窗口的未开跑队列项。
   - **预取（纯代理，不预载 Full）**：当前图 `PhotoLoadSession.SetFile`（P0）先于预载启动，随后 `BitmapPrefetcher`（最新请求优先）按浏览窗口顺序把邻居作为 P2 工作项提交：**方向 +1/+2 → 反方向 −1 → 铺满 ±3 核心窗口 → 其余按方向加权的远邻**；**预载永远只解代理档**（不再预载邻居 Full，也不再预热当前图 Full），视口未上报有效代理目标前暂缓预载；方向上的 +1/+2 邻居以“可沿 P0 并行”提交（RAW 只给方向上最近 1 张并行名额，macOS/iOS 同步限流 RAW 并发避免 GPU 互拖）；**已开跑的沿 P0 并行项不随轮次切换取消**，若用户恰好翻到该图则经 `DecodeTicket.Promote` 提权合并；滚动可见区预取接入 `VisibleCenterDelayMs` 防抖；**分析栏预热**随同项顺带执行；Caution 压力下仅收窄预载至 ±3 核心窗口，Warning / Critical 或恢复观察期内暂停预载。
   - **淘汰排名**：`ThumbnailListViewModel` 通过 `BitmapLoader.SetRetentionRanking` 上报**有序排名**（① 当前图 ② 上一张浏览过的图 ③ 翻页方向 +1 ④ 反方向 −1 ⑤ 第二张最近浏览 ⑥ 其余 ±3 窗口与远邻 ⑦ 其余最近浏览）；所有淘汰路径（容量保障 / Cleanup / 压力 Trim）统一先淘汰未入排名的 LRU，再按排名从最不重要到最重要，同排名内先 Full 再 Proxy（当前图与 ② 同排名内保持 LRU），当前图不因容量被淘汰。**预取不得挤掉比自己更重要的条目**：P2/P3 只允许淘汰排名比目标差或未入排名的条目，腾不出就跳过（不解码、不刷错误日志）。淘汰只归还缓存持有的租约，仍被借用的缓冲继续存活（租约模型）。预取与批量分析的暂停/恢复只消费进程唯一 `Core.Platform.ApplicationActivityGate`：失活取消当前代际、回前台重建令牌，桌面窗口失焦不改变活跃状态。

### 5.2 外部文件打开

1. **入口**：
   - **Windows**：`Program.Main(args)` → `WindowsNativeApplication.Run`；启动早期由 `WindowsSingleInstance.TryBecomePrimary` 决定主实例（隔离验收不注册），二次启动把激活转发给主实例后退出。命令行、文件激活与拖放都经 `WindowsOpenPaths` 转成 `LocalFileRef`/`LocalFolderRef`，再投递 `OpenRequestChannel`（选择器直接进入同一 `FolderViewModel` 打开入口）。
   - **macOS**：`Program.Main(args)` + `MacNativeApplication` 用 `MacOpenPaths.FromPaths/FromUrls` 捕获 Finder / Dock /「打开方式」/命令行；根视图拖入同路投递 `OpenRequestChannel`。
   - **Android**：`AndroidBootstrapActivity` 捕获 `ACTION_VIEW` / `ACTION_SEND` / `ACTION_SEND_MULTIPLE` 并原样转发 Intent；`AndroidNativeShell` 把 Intent、`pv-open` 与多个 URI 合并为一次打开请求，发布到共享通道。
   - **iOS**：`iOSNativeAppDelegate` / scene → `iOSExternalOpenBridge` 把 URL 转成 `LocalFileRef`/`LocalFolderRef` 后投递 `OpenRequestChannel`；主屏 `UIDropInteraction` 走同一桥接。
2. **桥接**：共享层提供实例级 `OpenRequestChannel` + `OpenCoordinator`。通道在 UI 就绪前排队，只允许一个消费者按投递顺序处理；同目标的 pending 请求去重合并，`OpenCoordinator.PublishAndWaitAsync` 供验收等待本批完成。一批只取首个可打开目标；所有显式打开都按 OPEN-08 重新枚举并完整刷新（含全部评分来源与 sidecar），失败统一经 `MainViewModel.OpenFailed`（STATE-02）。没有静态队列或静态处理器。
3. **处理**：`OpenCoordinator` 逐个 await `FolderViewModel.OpenFolderAsync` / `OpenImageAsync`，每次打开由 `FolderLoadSession` 持有存储访问租约（`IStorageAccessSessionFactory` 注入：iOS 安全作用域会话、Android SAF 会话、桌面本地会话）、取消源与工作列表；枚举成功后一次提交新列表，新快照提交成功时释放被取代会话的租约，当前快照保留到下一次提交或文件源释放，失败/取消随会话释放。
   - 文件夹 → `FolderViewModel.OpenFolderAsync`。
   - 文件 → `FolderViewModel.OpenImageAsync`——先尝试进入父文件夹；父目录访问被拒或枚举失败时回退到**单图模式**，至少让用户看到该文件。

### 5.3 评分与元数据同步

> 来源模型、安全写入与事务规则以 [spec/rating.md](spec/rating.md)（RATING-01–06）为准；本节只描述跨模块接线。

1. **动作**：键盘 `1`–`5`、清零叉或来源浮窗中的星级，作用于当前照片所属的 `PhotoGroup`（同名代表 + 伴侣 + 实际存在的 `<stem>.xmp`，及开启星级数据库后经身份匹配关联的 `library.db` 记录）。
2. **介质感知与身份基础**：
   - **存储分层**：`Core.Storage`（B0）只留纯契约——`StorageItemId`、`StorageProfile`、`StorageCapabilities`、修订复核与访问会话；本地实现与 I/O 流在 `Core.Storage.IO`（B1）：`LocalFileRef`/`LocalFolderRef`、`LocalStorageIdentity`（Windows 序数大写、macOS/iOS `realpath(3)` 取实际拼写）、卷画像探测、`BufferedHeaderStream` 头部顺序预读与 `MaterializedFileCache` 受控落地。`StorageProfile`（`LocalFast` / `RemovableUsb` / `NetworkFile` / `RemoteProtocol`）与 `StorageCapabilities` 正交，驱动 `LocalFolderRef` 单次 `FileSystemEnumerable` 枚举、`FolderLoadSession` 可见区优先后台扫描、`BitmapPrefetcher` / `DecodeScheduler` 并发与预取收口、`FolderViewModel` 经 `FolderAvailabilityMonitor` 的探活退避及 `StorageRevision` 时间容差；`IPrefetchedMetadataProvider` / `IEmbeddedThumbnailProvider` 为远端协议源预留零整图开流。
   - **三库与数据根**：`Core.Platform.AppDataRoot` 在启动期按产品键（`photoviewer.standard` / `photoviewer.ai`）注入唯一数据根，桌面端落在 `PhotoViewer` / `PhotoViewer AI` 独立目录，移动端落在各自沙盒 `PhotoViewer`，验收与压测以覆盖根隔离；设置（或平台偏好域）、视图状态、三库、日志与缓存均归属各自产品（ARCH-06/08、EDITION-06）。根内永久用户资产库 `library.db`（`PhotoLibraryDatabase`，`PRAGMA user_version` 向前增量迁移、严禁删库）、可重建 AI/CV 特征缓存 `features.db`（`PhotoDatabase`，旧 `photos.db` 经 SQLite 在线备份原子迁移）与可重建 I/O 元数据加速缓存 `io_cache.db`（`IoMetadataCacheDatabase`）物理隔离。
   - **确定性照片身份**：`ExifLoader` 与 `Core.Identity`（`PhotoIdentityProbe` / `PhotoIdentityMatcher` / `PhotoFingerprint`）基于 EXIF 拍摄墙钟、亚秒、主文件名/别名、机身与曝光参数按 L1→L2→L3→L4 确定性匹配并原地 `Enrich` 补齐缺失列，严禁 `ModifiedDate` 与视觉相似度参与身份判定。
3. **来源枚举与逻辑**：`MainViewModel.SetRatingAsync` 经 `Core.Rating` 的 B2 协调器 `PhotoRatingCoordinator` 取组（含请求取代与库写闸）后调用同目录实例级 `RatingService.SetRatingAsync`。`RatingService` 列出组的全部实际来源（内嵌、已有 sidecar、协议只读源；星级数据库开启且已入库时纳入 `Database` 来源）。不存在 sidecar 时主屏不创建，存在时必须参与读取与写入；展示与筛选取值口径按 RATING-01 收口在 `Core.Library` 的 `PhotoGroup` 与 `ViewModels.Main.File` 的 `PhotoListProjection`。
4. **预检**：逐来源由 `ContainerRatingStore` 按容器结构取 canonical XMP（JPEG APP1、HEIF `mime`/`iloc`、TIFF IFD0 tag 700、WebP `XMP ` chunk、sidecar 本体；容器适配器只做只读定位，PNG 写入不支持），包内区间由 `XmpRatingSpanLocator` 生成；无 canonical 包时不生成插入计划，按 `Unsupported` 处理；有包但缺 Rating 时，仅在结构唯一且空白足够时生成包内插入计划。核对区间最小、与容器其它数据不重叠/不共享、长度策略（等长 / Rating 附近局部空白吸收；远端 padding 移位、受控追加、整文件替换不支持）、容器记账字段、真实随机读写能力与安全模式字节/修订比对（修改时间按 `StorageProfile.RevisionTimeTolerance` 容差）。禁止正则或全文搜索定位；任一来源无法证明非目标数据安全即 `Unsupported`，整组在首次修改前失败（RATING-02）。
5. **写入**：星级数据库能力受 `FeatureExposurePolicy` 独立门控，当前产品入口未开放时一律按「关闭」执行全磁盘来源事务；开放且设置开启后按 `SETTINGS-09` 写入方式分支——「仅写入星级数据库」直接写 `library.db` 不改磁盘，「同时写入文件与数据库」对可写源先完成全来源文件事务再同步 `library.db`，只读源或无包不可写格式直接落入 `library.db` 并给非阻塞提示（RATING-03）。文件写入顺序固定为代表内嵌 → 其余文件内嵌（按格式优先级）→ 实际存在的 sidecar，含写后语义与集合校验及安全模式逆序补偿。
6. **刷新与矩阵同步**：`Applied` 与 `NoChange` 直接使用事务最终校验得到的来源快照（共享 sidecar 回填到各成员），不再重开照片做第二次读取。先更新整组评分字段，再发通知和重算筛选；失败重读磁盘真值并发 `RatingWriteFailed`（RATING-04）。跨目录、跨格式、跨来源批量对齐由工具窗口「星级同步」（`TOOLS-07`）承载，通过 `PhotoIdentityMatcher` 归并逻辑行并按用户勾选的目标列复用底层安全写入（仅在显式勾选时允许为无内嵌包目标原子新建 `.xmp`）。
7. **特征库训练快照**：仅在 `Applied` 或 `NoChange` 后用代表文件指纹更新 `features.db` 的 `photos.rating`（`PhotoDatabase.UpdateRatingAsync`）；它只给训练流水线取快照，不是产品行为真源（RATING-05）。

### 5.4 AI 特征提取与持久化（DINO/CV 索引）

> 三类原始数据(DINO CLS / DINO patch token / CV grid 7 标量)由同一批次按指纹组生成，成功部分立即入库，后续仅补缺失项。派生层(锐度热力图 / 抖动矢量场 / 刚体拟合 / PCA-RGB / 参考点 cosine)全部现算,阈值常量从不入库。详见 [Plans/dinov3-photo-ranking-plan-2-3-persistence.md](../Plans/dinov3-photo-ranking-plan-2-3-persistence.md)。

**指纹与数据库结构**：
- 指纹 = SHA1(`filename_noext` + `DateTimeOriginal` + `SubSecTimeOriginal`),同次曝光的 RAW/HIF/JPG 共享同一指纹(见 [PhotoFingerprint](../PhotoViewer/Core/Identity/PhotoFingerprint.cs))。
- 三表:`photos`(身份 + `rating` + EXIF 拍摄参数 4 列 + `cv_grid` BLOB + `cv_grid_spec` 覆盖式)、`photo_features`(CLS 纵表 `(fingerprint, model_id)`)、`photo_patches`(patch token 纵表同主键)。`model_id` 与 `cv_grid_spec` 不匹配视为缓存未命中，改算法 = 提升版本字符串即整库失效。
- EXIF 列(Plan-2-4):`focal_length` / `aperture` / `shutter_speed` 存原始值;`crop_factor = EquivFocalLength / FocalLength`,缺失为 NULL。等效焦距/光圈不入库,训练脚本自行换算。

**批量提取**(用户点"提取全部 / 补齐全部"按钮):
1. **入口**:[SimilarityPanelViewModel.StartIndexingCommand](../PhotoViewer/ViewModels/Main/File/SimilarityPanelViewModel.cs) → `FolderFeatureIndexer.RunAsync`。
2. **聚合**:`GroupByFingerprintAsync` 把 RAW+HIF/JPG 合并为指纹组,代表文件按解码代价升序(HEIF→JPG→其他→RAW)。
3. **缺失评估**:每组先 `EvaluateMissingPartsAsync(fingerprint, modelId, cvSpec)` 拿 `(needCls, needPatch, needCv)` 三元组,全齐备即跳过。
4. **有界流水线**:指纹组评估后只排缺失项；DINO 缩略图准备与推理、CV 全图准备与计算各自分阶段，队列和在途指纹组数有界。DINO 保留 560 短边输入，CV 保留全分辨率；同组代表格式失败可尝试伴侣，不重复计算已有成功部分。
5. **分析资源**:`BatchAnalysisContext` 区分用户显式提取与机会型预取，CV/色彩/HEIF 托管计算共享全核有界调度器。`BitmapLoader.AcquireAnalysisImageAsync` 优先借源分辨率缓存，未命中直接解码为短命分析图，不写浏览 LRU；所有平台编码统一转显示朝向 sRGB8。工作集准入许可覆盖到 CV 完成，不按 Caution/Warning 无限等待 Normal。DINO 批量推理使用低于交互请求的排队优先级，不新增并行模型会话。
6. **写库**:单路写入 `PhotoDatabase.WriteIndexedAsync`，成功部分立即落盘，任一 blob 为 null 则该项不更新；顺手携带代表文件 `ExifSnapshot`，写入 EXIF 4 列 + rating（任一字段为 null 走 COALESCE 保留旧值）。写库成功后 CLS 才同步进 `DinoFeatureCache._memoryCache`。
7. **进度与生命周期**:按指纹组推进而非文件，错误与资源不足如实记失败，进度合并投递 UI。统计以最新目录/特征代际提交，完成后再恢复按钮；换目录继续并独立持有访问租约，移动端退后台和宿主释放结束本轮，已入库部分保留，回前台不隐式重启。

**单图懒加载**(相似聚类切图时锚点没入库):
- `DinoFeatureCache.GetOrComputeAsync` → 进程缓存 → 数据库 → 分析缩略图（`BitmapLoader.AcquireAnalysisThumbnailAsync`，560 短边、显示朝向 sRGB8）→ ONNX 推理 → 代际门控 `WriteFeatureAsync`(只写 CLS,不写 patch)。同一指纹单飞：共享任务只使用聚合取消源，单个等待者取消只结束自身等待，最后一个等待者退出才取消共享任务；持久化成功后才进内存缓存。
- **触发条件(SCOPE-01)**:`SimilarityPanelViewModel` 只在面板展开且文件栏可见时随 `CurrentFile` / 筛选池 / 阈值变化重算;收起即取消在途计算,切图不再隐式推理。面板重新展开时按当前图重算一次。

**诊断页读库快路径**(DINO 诊断工具页):
- `TryReadCachedAsync` 同时取 patch token 与 cv_grid 7 标量;命中即跳过推理与 CV 计算，不回写库（诊断页只读；单图 CV 回写归分析栏未提取回退路径）。
- 派生层(`BuildSharpness` / `BuildShakeField` / `FitRigidMotion` / `ComputePcaRgb` / `ComputeRefCosine`)从原始数据现算 — 改阈值常量立刻见效,不需要重提整库。
- 对角线长度仍由 CV 大图的 `PixelSize` 推出，所以即使缓存命中也要 `BitmapLoader` 解码（LRU 通常已被主视图填充）。

**抖动徽标回填**:
- `ShakeFlagService.EvaluateAsync` 由 `MainViewModel` 在 `FolderVM.AllFilesChanged` 时调用；批量入库与单图 CV 回写经共有的 `PhotoDatabase.FeatureWritten` 通知，按受影响指纹作废判定并合并触发重判 — 完全不解码、不推理,只读 `cv_grid` + 尺寸算判定 → 回填 `ImageFile.IsShake` → 缩略图卡片渲染徽标。

**分析栏派生缓存**(切图无卡顿):
- `AnalysisResultCache` 按指纹 LRU 缓存"读库 + 派生层现算"的全部产物(4 张诊断位图 + ShakeField + 判定文字 + patch tokens),容量 32 项 ≈ 50 MB。
- 编排逻辑集中在平台中立的 `ViewModels/Analysis/AnalysisPresenter`（macOS / iPad / Windows / Android 原生分析栏共用同一份，各自只做位图格式适配），切图 → 全部工作推迟到 UI 线程的后台优先级(绝不阻塞主图加载);快路径:EXIF 已加载 + 缓存命中 → 同步切换；慢路径：异步读库 + 派生层现算 + 落缓存，旧图保留到新数据就绪再切换。后台读取展示图前先取租约，避免宿主释放导致释放后使用。
- `BitmapPrefetcher` 预取邻居位图后,若分析栏可见,顺手对该邻居走相同未命中流程预热缓存 → 用户前后切图通常已命中。
- PCA SVD 是切图卡顿主因（几十 ms），下沉进缓存后变成纯位图引用切换。
- 用户点击诊断瓦片重算 cosine 时产生的位图归展示器所有，切图或还原中心时显式释放；缓存拥有的位图由展示器只引用，不调用 Dispose。
- **雾天增强例外**(需开启设置"分析诊断 / 即时计算DINO/CV",默认关):展示图已是雾天增强图时分析栏不再只读库 —— 直方图(`HistogramRenderer`,新增瓦片,直接支持 F16 线性表面)与细节预览随主图自动跟随雾天增强图;4 张 DINO/CV 诊断瓦片改对雾天增强图**实时重算**(`AnalysisPresenter.ComputeDiagnosticsAsync` 跑 `CvGridExtractor` + `DinoFeatureExtractor` → 复用 `AnalysisComputer.Compute`),重算期间占位"计算中…",产物落 `AnalysisResultCache` 即时缓存(`StorageItemId` + `#enhanced` 键,不入库),再次切到该图雾天增强态直接命中;关闭雾天增强(或关闭即时计算)即回落到数据库只读路径。直方图位图始终归展示器所有，按竞态闸随主图重算。
- **未提取回退**(需开启同一设置):库/缓存均无该照片提取结果时（含快路径命中空条目）,不再显示"未提取",改走 `AnalysisPresenter` 的未提取回退对当前主图位图立即计算(与雾天增强联动共用 `ComputeDiagnosticsAsync`)——先延迟 500ms 再等主图解码与缩略图通道空闲,期间占位"计算中…";快速翻页在延迟内即被取消,零推理开销,主图浏览性能优先。产物落即时缓存(`StorageItemId` 键),翻回已算过的照片直接切换；其中 CV 在全分辨率原图上按单图回写规则入库，DINO 与增强产物只进即时缓存。未开启设置时未提取照片保持"未提取"占位。
- **即时计算缓存**:`AnalysisResultCache` 内按 `StorageItemId` 键的独立存储(雾天增强变体加 `#enhanced` 后缀),与指纹缓存同条目形状、同「不主动 Dispose」语义;不走 LRU — 生命周期跟随主图缓存:`BitmapLoader.CacheStatusChanged` 报某 `StorageItemId` 失效(淘汰/清空/内存告警精简)时同步移除该身份含雾天增强变体的即时项;"清除特征数据库"(`InvalidateAll`)也一并清空。
- **单图 CV 回写**:非增强、当前展示确为全分辨率原图（`IAnalysisHost.DisplayIsSubstituteOrProxy` 为假且像素尺寸达源分辨率）时,回退算出的 CV 网格经 `PhotoDatabase.WriteSingleCvAsync` 走同一写闸与写入代际落库,并发布共有特征写入事件；增强图、代理/顶替预览与无法计算指纹的照片不回写。自身回写通知只失效相关派生,不重复清屏或重路由。
- **入库后失效与重路由**:批量入库成功经 `PhotoDatabase.FeatureWritten`（`BatchIndex` 来源）发布；分析栏展示器订阅后先 `AnalysisResultCache.Invalidate(fingerprint)` 再重路由当前照片。单图 CV 回写（`SingleCv` 来源）由发起者按指纹抑制自身刷新,其他订阅方正常更新派生与抖动徽标。`Refresh` 自身归位到 UI 线程再触碰瓦片与宿主视图。

**清除入口**(开发者用):
- AI 设置页"清除特征数据库"按钮 → 二次确认 → `PhotoDatabase.DeleteDatabaseAsync` 推进写入代际并在写闸与初始化锁内删 `features.db`/`-wal`/`-shm` 重建空库,锁外发布库重置事件 → `DinoFeatureCache` / `ShakeFlagService` / `AnalysisResultCache` 各自订阅事件清进程缓存,徽标与分析栏派生数据即时失效;在途写入持有旧代际,提交时被丢弃。永久资产 `library.db` 与 I/O 缓存 `io_cache.db` 不参与该清除入口;标准版不提供该入口。
- 启动时检测旧 schema(残留 `feature_vector` / `heatmap` 列,或缺 `cv_image_width/height`,或缺 `focal_length`)自动删库重建,无需手动清理。

### 5.5 内存压力响应

1. **感知**：`MemoryGovernor` 周期探测（2s）+ OS 事件直报（iOS UIKit 告警与 `DispatchSource.MemoryPressure`（Warn → Warning、Critical → Critical）；Android 周期探测及旧系统 `OnTrimMemory`），状态机带迟滞（**进入 20% / 12% / 6%、退出 +5%、好转逐级退**），以**不触发系统 OOM/Jetsam 为红线、流畅度优先**。**预算源按平台实测**：iOS 预算 = `phys_footprint + os_proc_available_memory`（含 Metal 纹理与 IOSurface，即 jetsam 上限）、回退物理内存 × 50%；macOS 预算 = 物理内存 × 50%、可用 = 预算 − `phys_footprint`；Windows 预算 = 物理内存 × 50%、footprint = 进程私有提交；Android 预算 = 按 `MemTotal` 查 AOSP MemoryLimiter 前台可见档（3.2–4.8 GB → 2 GB、4.8–6.8 GB → 4 GB、6.8–9 GB → 5 GB、9–14 GB → 8 GB、14–18 GB → 10 GB，档外按 45% / 62.5% 外推；厂商前台红线存在时取较小者，小米 Sentinel 的 PSS 红线取 90%），footprint = `RssAnon + VmSwap` + GL 纹理，可用量再受系统 `availMem − threshold` 收窄。`IMemoryBudgetProvider.GetFootprintBytes` 让缓存把“非缓存占用”从预算里扣掉。启动即写一条 `init` 快照（含 budgetMB / availMB / footprintMB），供真机确认上限。
2. **四级响应矩阵（唯一信源）**：级别上升时 Governor 对全部登记客户端同步 `Trim(level)`：
   - **Normal（可用 ≥ 20% 预算）**：满额缓存、全窗口代理预载、完整 7 份 GPU 最近纹理缓存、在途预留上限 50% 预算。
   - **Caution（可用 12%–20% 预算）**：**不停止预载、不清空核心窗口**。释放 `ImageBufferPool` ≥1 MB 空闲缓冲且拒收大档回填；`BitmapLoader` 淘汰未入排名的远期主缓存与缩略图（保留 ±3 窗口与排名内项）；`BitmapPrefetcher` 温和收窄预载至 ±3 核心窗口；GPU 纹理缓存仍保留最近窗口；在途预留上限 35% 预算。
   - **Warning（可用 6%–12% 预算或 OS 告警）**：`BitmapLoader` 主分区保留核心对比窗口（排名 0–3：当前 + 上一张 + 方向 +1/−1）、缩略图只留排名内；清空 `AnalysisResultCache` / `DinoFeatureCache` / `ShakeFlagService` / ONNX 会话并关闭雾天增强；清空最近 GPU 纹理缓存；`BitmapPrefetcher` 暂停预载、`DecodeScheduler.MaxBackgroundParallelism` 降为 1；iOS 代理编码降 8 位 P3；准入拒绝 P2/P3、在途预留上限 20% 预算。
   - **Critical（可用 < 6% 预算或 OS Critical）**：保命红线，`BitmapLoader` 全库只留当前图（排名 0），`ImageBufferPool` 全清空且拒收全部归还，准入拒绝一切非 P0（P0 仍豁免放行并记账），在途预留上限 10% 预算。
3. **准入、容量推导与恢复观察期**：一切解码（主图/缩略图/预取/索引/CV·DINO）先 `MemoryGovernor.TryAcquire` 拿在途许可（P0 豁免，非 P0 预算不足以 `MemoryAdmissionException` 拒绝、不排队，完成按实际字节复核）；显式 `FolderFeatureIndexer` 不按压力级别暂停，而按实际工作集准入和有界队列背压推进。**缓存容量由实测预算推导**（每轮探测后重算）：`有效主分区上限 = max(256MB, min(用户上限, 预算 × (1 − (Caution 进入阈值 + 5)/100) − 非缓存占用))`（默认 `75% × 预算 − 非缓存占用`），iPad/Android 置 `BitmapLoader.AutomaticCacheLimit`（忽略用户上限，张数视为 400）。腾容量时先 `ImageBufferPool.ReleaseIdle`，再按排名淘汰缓存条目，且在途预留不阻塞 P0 腾挪容量；缓冲池累计超帽丢弃 ≥256 MB 时在线程池触发一次 gen2。从 Warning / Critical 恢复回 Normal 后经 **`RecoveryHold`（5s）** 短观察期即可恢复全量预取。
4. **观测**:级别迁移、拒批与启动上限落数据根 `logs/memory-events.jsonl`（Windows `%LOCALAPPDATA%\PhotoViewer` 或 `%LOCALAPPDATA%\PhotoViewer AI`、macOS `~/Library/Application Support/PhotoViewer` 或 `PhotoViewer AI`、iOS 沙盒 `Documents/PhotoViewer/logs`、Android `files/PhotoViewer/logs`；验收覆盖根同理），含各客户端占用、footprint 与近期解码未命中统计。
5. **诊断与展示通知隔离**：`MemoryGovernor.Probed` 可以持续更新 `SettingsViewModel` 的预算与缓存说明属性，但不表示用户设置或主屏结构改变。原生主屏消费共享 `PresentationChanged(SettingsChangeImpact)`，由共享层以正向映射给出布局、导航图、评分、EXIF、命令、输入绑定、文件投影、分析与相似面板的影响；未登记属性不触发展示刷新。普通 `PropertyChanged` 仍供说明文本和精确业务绑定使用，不得据任意属性通知全量重建主屏。整份快照回填合并展示影响，快捷键子项与集合变化也进入同一通道；平台只负责在 UI 线程按影响范围更新，重复布局或未变内容不替换正在交互的控件。

---

### 5.6 macOS 原生看图链路

1. Debug 与 Release 都从 `Program.cs` 直接进入 AppKit 原生启动。`MacNativeApplication` 在启动期建立 `SettingsRepository`（生产 `AppleSettingsStore`，冒烟用隔离 `FileSettingsStore`）与 `AppleViewStateStore`，Finder/Dock/«打开方式»/命令行经 `MacOpenPaths` 投递实例级 `OpenRequestChannel`，由 `MainViewModel.OpenCoordinator` 单消费者处理；`Main.Dispose` 参与关闭。
2. `MainViewModel()` 复用文件源、筛选、评分、设置；原生加载编排使用共享 `PhotoLoadSession`，视口缩放/平移由 `MetalPhotoView` 管理。
3. BitmapLoader 启动期注入 `IPresentationImageDecoder` + `IPresentationEncodingPolicy`；Mac ImageIO 统一 JPEG/HEIF/RAW 主图与代理，产物为带源尺寸/待应用 EXIF 方向的 **RGBA16F LinearSrgb**（Mac 策略恒取 F16；iPad 编码按尺寸档/压力协商，见 §5.7）。代理同样保留广色域；代理目标 = 1.0× 适应区物理像素框按单图显示朝向等比适配，Fit 态物理整像素吸附实现单次降采样直接上屏，与 Full 共用统一 LRU、准入、租约、预取，准入估算与 GPU 记账按实际编码每像素字节。编码不进缓存键（同一 (`StorageItemId`,尺寸档) 至多一条：长边足够且保真度不低于需求即复用，否则原地替换）。内存按池化实际分配与 GPU 客户端分别记账。
4. Metal 用 ExtendedLinearSrgb 标签、RGBA16F 绘制目标、mipmap 三线性采样和 GPU 方向变换呈现（主图纹理接受 F16 线性 scRGB 与 8 位 P3 两种编码：后者用 `RGBA8Unorm_sRGB` 纹理，采样得线性 P3 再由片段着色器 3×3 矩阵换算到扩展线性 sRGB）；物理 100%/代理能力不足触发 Full，热替换沿用原生变换。导航图复用同纹理的小目标渲染。缺少内嵌预览的用户图片走原生小图子采样，避免全尺寸兜底。渲染核心（设备/管线/层/纹理上传/mipmap/方向变换/帧读回）在 [PhotoViewer.Apple/](../PhotoViewer.Apple/AGENTS.md)，视口数学在跨壳 [PhotoViewer.Shared/](../PhotoViewer.Shared/AGENTS.md)，Mac/iOS/Android 头以 Compile Include 链接；宿主 `MetalPhotoView` 只保留 AppKit 事件与图层挂载。
5. **共享源分层**：`PhotoViewport`、`MainScreenLayout`、`FilmstripGeometry`、`ControlBarLayout`、`AnalysisPanelGeometry`、`SimilarityPanelGeometry`、`ExifTableGeometry` 与 `InputCommandMap` 位于 `PhotoViewer.Shared/`（纯 C#，四头共链，见 [其手册](../PhotoViewer.Shared/AGENTS.md)）；`PhotoViewer.Apple/` 只保留展示解码、Metal、Apple 验收与 Apple 输入解码。
6. 主窗口布局结构、尺寸和边距按 [spec/shell.md](spec/shell.md)、[tokens.json](tokens.json) 与共享 `ShellPaneLayout` / `MainScreenLayout` 的几何落地，边框/圆角及适合的字体/菜单保留原生；默认顶边悬停的 32 高标题栏（交通灯原位、毛玻璃与标题文字；行布局宽度不足时改为文件栏上方常驻通栏，SHELL-02）、方形缩略图区/图标按钮与原有标识语义，顶边拖动区双击按系统偏好 `AppleActionOnDoubleClick` 缩放/最小化/不动作（[SHELL-02](spec/shell.md)；隐藏标题栏不自带该行为）；胶片栏定位条件、350ms 缓出及用户接管按 [FILM-01–04](spec/film.md) 执行，点选/交换/列表刷新不主动居中；跨屏刷新物理尺寸，F 优先定位对焦点；控制栏保留 EXIF/评分/命令三个整体分组，按空间换行/换列并居中，超长组可滚动；全屏/窗口/显隐状态持久化。设置固定深色外观，由 SwiftUI（macOS 26）承载系统分栏侧栏与分组表单，侧栏选中态用系统原生高亮（跟随强调色），显隐/排序与主次快捷键同一行，工作副本关闭回写。**分析栏、相似聚类、工具窗口与雾天增强在原生壳可用**：分析栏几何按共享 `AnalysisPanelGeometry`（正方形瓦片边长 = `floor((可用主轴长度 − 20 − 8×(n−1)) / n)`，行布局在主图下方、列布局在其右侧，交叉轴 = 边长 + 20），编排复用 `ViewModels/Analysis/AnalysisPresenter`；相似聚类面板由筛选条原生开关（布局按 FILTER-06/07）控制，面板复用 DINO CLS 相似度与卡片视觉（列布局扩宽文件栏、行布局从胶片栏右侧切出，MinWidth 106）；工具窗口为独立 AppKit 窗口（EXIF 详情 / DINO 诊断）；雾天增强下移到 `PhotoLoadSession`（开关跨切图持续生效、压力 Warning 自动关闭）。分析栏可见时主图升 Full（细节预览需全分辨率源）；共享索引读取 F16 时先转显示朝向 sRGB8，保持 CV/DINO 契约。
7. 测试设置、数据库及测试照片使用自有目录；原生控件+GPU 帧导出不能替代系统预览/跨屏人工色彩验收。验收清单见 [Plans/native-rebuild-phase-2-acceptance.md](../Plans/native-rebuild-phase-2-acceptance.md)。

### 5.7 iOS 原生看图链路

1. **壳与启动**：Debug 与 Release 都只启动 UIKit 原生壳。`iOSNativeShell` 的启动顺序与 macOS 对齐：主线程调度 → ReactiveUI → 平台门面（展示解码器/编码策略/HEIF/RAW/预算/Governor/`iOSStorageAccessSessionFactory`/`RatingService` + `XmpRatingStoreFactory`/`SettingsRepository` + `AppleSettingsStore` + `AppleViewStateStore`/ONNX）→ `MainViewModel()`（实例级 `OpenRequestChannel`，`iOSExternalOpenBridge` 接线 `OpenCoordinator`）→ `PhotoLoadSession` → 根控制器。启动参数读 `NSProcessInfo`（iOS 不填充托管 `Main(args)`）。文件清单见 [PhotoViewer.iOS/AGENTS.md](../PhotoViewer.iOS/AGENTS.md)。
2. **主图**：`PhotoLoadSession` 只管代际/代理↔Full/租约、雾天增强态；`iOSPhotoView` 把共享 `MetalPhotoRenderer` 挂成 `CAMetalLayer` 子层，视口取共享 `PhotoViewport`。**缩放/平移是 UIKit 标准照片缩放模式，滚动视图是唯一交互真源**：透明 `UIScrollView` 内的透明缩放内容视图只在 `zoomScale=1` 时写适应态显示尺寸，视口变换在每个 `DidZoom`/`Scrolled` 回调里由 `zoomScale`/`contentOffset`/`contentInset` 反算，居中由等量内边距给出；程序化缩放（双击、键盘、细节预览定位）一律用 `ZoomToRect`/`SetZoomScale` 表达，不先写视口再回写滚动视图。**代理↔Full 热替换只换纹理、完全不碰滚动状态**（同一张照片 ImageSize 恒定），只有切图（身份/逻辑尺寸/方向变化）才走 `PhotoViewport.ApplyImage`（保持倍率与同一归一化中心、对焦跟随，见第 8 条）；布局/旋转按"同一图像点留在中心 + 同一相对缩放"重建基准。不得对带缩放变换的缩放内容视图写 `Frame`：`contentSize` 会崩掉、偏移被钳向 (0,0)，真机表现为"放大后照片被拽到左上角"。宿主先上报有效视口再 `SetFile`（零尺寸守卫，避免解出 1×1 的"合格代理"）；物理 100% 触发 Full。**导航图（缩放指示器）**在主图区右下角（安全区内、避让控制栏/分析栏），非适应态显示：GPU 小目标渲染缩略图（长边 150）+ 白色可见框 + 物理百分比；四端白框都可拖动定位（IMAGE-06）。
3. **编码协商**：`IPresentationEncodingPolicy` 平台注入——macOS 恒 RGBA16F 扩展线性 sRGB；iPad 代理档 F16、Full 档 8 位 Display P3、压力 ≥ Warning 时代理也降 8 位。渲染器统一换算到扩展线性 sRGB 后绘制，F16 代理 ↔ 8 位 P3 Full 热替换无可面色偏；8 位 P3 装不下的原色（如 Adobe RGB 红原色）钳到 P3 边界，属该编码的既有边界。Core 不含任何 `OperatingSystem.IsIOS()` 分支。
4. **主屏布局**：分区几何取跨壳 [ShellPaneLayout](../PhotoViewer.Shared/AGENTS.md)（平台只提供方向归一后的真实安全区与各栏主轴长度）：栏位背景铺到屏幕边缘、内容收在安全区、主图满幅（根控制器显式 `PrefersStatusBarHidden`）。宽形态筛选条取共享 `MobileFilterLayout`，列布局落位依赖共享 `FilmSideGeometry`；两向只看窗口尺寸；胶片栏为 `UICollectionView` + 共享 `FilmstripGeometry`（FILM-01–06、350ms 三次缓出、用户接管、减少动态效果直达终点、重新显示/换向定位当前项），筛选条为 `UIButton`+`UIMenu`，宽形态控制栏取共享 `ToolbarFlowLayout` 与 `ToolRegionGeometry`，分析栏按 `AnalysisPanelGeometry` 参与分区。规则见 [spec/shell.md](spec/shell.md)、[spec/filter.md](spec/filter.md)。
5. **输入**：主图保留原生 `UIContextMenuInteraction`（与 Mac 右键菜单同序），返回触点处 1 点透明定向预览，菜单锚在手指、照片不抬升不缩小；卡片长按与指针辅助点按打开星级弹窗，不切换当前照片。硬件键盘 `UIKey.KeyCode`（HID usage）→ 共享 `AppleInputMapping` → `AppGesture` → 用户主/次绑定，固定节奏重复（350ms/60ms），INPUT-01 守卫；离散滚轮走用户鼠标绑定；适应态单指横向轻扫 = 上一张/下一张（走共享 Previous/Next 并显式定位，放大态仍是平移）；`UIDropInteraction` 拖入经 `iOSExternalOpenBridge` 走共享 `OpenRequestChannel`/`OpenCoordinator`；设置页关闭回写后主屏即时刷新，控制栏重建按真实变化就地复用实例。
6. **分析栏、相似聚类、工具页与增强预览（与 Mac 共用展示器）**：分析栏（`iOSAnalysisHost` + `AnalysisPresenter`，细节预览按实际指针悬停或直接触控按压显示绿框、抬手即清除）、相似聚类（复用胶片栏卡片/布局，行让位、列扩宽）、工具页（浮层 + 导航控制器：EXIF 详情 7 列 / DINO 诊断）、雾天增强（`PhotoLoadSession`）。入口为主图长按菜单、控制栏命令、筛选条开关与 EXIF 信息块。雾天增强的验收比较**雾天增强前后 GPU 帧像素**（共享 `EnhancementAcceptance`：确定性低对比度素材，平均差 ≥6、最大差 ≥30，关闭后还原），并断言 EXIF 6/8 与 8 位 P3 Full 档雾天增强前后方向/源尺寸/导航帧四角排列不变。雾天增强实现为"转 sRGB8 副本 → 就地并行 CLHE → 回源展示编码"（8 位 Full 回 8 位 P3，F16 表面回 F16），计算期间主图显示 `计算中…`；真机 Release 实测与提速门见 [性能专项](../Plans/apple-performance-memory-plan-1.md)，不以模拟器结果替代。
7. **限制与验收**：iOS 的 RAW 主图/代理由共享 `ApplePresentationDecoder` 的 `CIRawFilter` 路径全分辨率解码（几何取传感器原生尺寸）；只有该路径不可用而回退 ImageIO 时才只得到内嵌预览（约 1.7MP），此时如实停在该尺寸；CoreML EP 在 iOS 原生库不受支持，DINO 走 CPU；ONNX 模型由 `BundleResource` 直接从 `PhotoViewer/Assets/Models/*.onnx` 拷入 app bundle（共享程序集不再内嵌模型，各头各自打包）。方向适配用 `UIWindowScene.RequestGeometryUpdate`；验收入口与报告路径见 [PhotoViewer.iOS/AGENTS.md](../PhotoViewer.iOS/AGENTS.md)。程序化证据见 [执行清单 §7](../Plans/native-rebuild-phase-ipad.md)，作者手验清单见 [iPad 验收](../Plans/native-rebuild-phase-ipad-acceptance.md)。

8. **手势与切图语义**：双击与 Fit 命令统一由共享 `PhotoViewport.ToggleFit` 决定——双击以触点为锚点到物理 100%（放大态回适应）；Fit 命令（按钮/热键）在适应态**优先以照片 Sony 对焦点为中心**放大到 100%（无对焦点取视口中心），已放大回适应。放大态切图沿用共享 `PhotoViewport.ApplyImage`（Mac/iOS/Android/Windows 同一份）：保持图像像素→屏幕点的倍率，跟随对焦时居中到新照片对焦点，否则保持同一归一化中心点；代理↔Full 仍只换纹理。**100% 口径**：原生壳是 1 源像素对 1 屏幕物理像素（与 Mac 同口径），登记在 [IMAGE-02](spec/image.md)。iOS 的滚动视图最小缩放是适应态，物理 100% 不高于适应倍率时（小图、RAW 回退 ImageIO 时的内嵌预览）双击/Fit 夹回适应态；因此回退路径下的 ARW 在 iPad 上"100%"只剩约 1.09–1.2 倍可放，属上一条 RAW 回退限制的口径后果，不是缩放状态缺陷。程序化覆盖：iOS `--pv-native-gesture-check`（含冷启动首图精确 100%、Fit 双向、切图保持倍率/中心、对焦跟随、代理→Full 不跳）+ Mac `--pv-native-smoke/layout/input/analysis`。

### 5.8 Windows 原生看图链路

1. **壳与启动**：Debug 与 Release 都只进 WinUI 3 原生壳。启动序：`WindowsSingleInstance` 决定主实例（隔离验收跳过）→ `WindowsUiDispatcher` + `SynchronizationContext` → ReactiveUI → 门面（展示解码器/编码策略/HEIF/预算/Governor/存储/设置/ONNX）→ `MainViewModel()`（实例级 `OpenRequestChannel`，命令行/文件激活由 `WindowsOpenPaths` 投递）→ `WindowsNativeSettingsPresenter` + `WindowsNativeToolsPresenter` + `NativeWindowPresenter` → `WindowsMainWindow`；设置用 `FileSettingsStore`（原子替换，验收隔离目录），本地引用统一 `LocalFileRef`/`LocalFolderRef`。文件清单见 [PhotoViewer.Windows/AGENTS.md](../PhotoViewer.Windows/AGENTS.md)。
2. **主图**：`WindowsPhotoView` = `SwapChainPanel` + D3D11 合成翻转链 `R16G16B16A16_FLOAT`；EXIF 方向在顶点着色器做 UV 置换（绝不旋转像素）；接受线性 `RgbaF16` 与可由 `WindowsGpuColor` 无损线性化的 8 位 `Rgba8`（4 B/px 上传与显存占用；sRGB/Display P3 走硬件 `_SRGB` 线性 mipmap，Adobe RGB 与参数 TRC ICC 走 7 参数着色器 EOTF + 3×3 矩阵），缩小显示时在线性光域单层 mip 上执行 4×4 Mitchell–Netravali 重建；`PhotoLoadSession` 管代际/代理↔Full/租约；100% 口径 = 1 源像素对 1 物理像素；导航图按会话帧真实编码与色彩空间经 Skia 缩到导航尺寸，白框/百分比由原生控件绘制。
3. **雾天增强与分析**：雾天增强已下移到 `PhotoLoadSession`（跨切图持续、压力 Warning 自动关闭）；`WindowsAnalysisPanel` 实现 `IAnalysisHost` 并消费共享 `AnalysisPresenter`，细节预览用 `DisplayCrop` 从容器朝向裁出显示朝向 1:1 方块；直方图/诊断瓦片/未提取回退与 Mac/iPad 同一份编排与缓存口径。
4. **布局**：五分区（筛选 / 胶片条+相似聚类 / 主图 / 分析栏 / 控制栏），主窗口去掉系统标题栏、保留系统边框，默认顶边悬停显示 32 高自绘标题栏（标题文字 + 全屏/最小化/最大化/关闭按钮，拖动区登记为系统 caption；行布局宽度不足时改为文件栏上方常驻通栏，见 SHELL-02）；文件栏内容宽 110 + 1 分隔线、卡片 90×138/项距 96·144、控制栏三组整组换行居中。
5. **设置窗口**：独立 960×720 窗口（min 720×560、不进任务栏），Win11 设置页结构：Mica 背景 + WinUI `TitleBar`（齿轮图标、透明 caption 按钮）+ `NavigationView` 左栏（240）+ 五页 `SettingsCard` 卡片（文件/预览/控制/EXIF/AI），右键菜单「设置…」入口；共享 `NativeSettingsSession` 工作副本，关闭一次性回写。应用级 `App.xaml` 只合并 `XamlControlsResources` 并固定深色主题，页面仍全部 C# 构建。缺少 `App.xaml`（XAML 元数据提供器）时 `NavigationView`/`TitleBar`/`NumberBox`/`TextBox`/`InfoBar` 无法加载，这不是控件限制；设置窗口方案见 [Plans/native-rebuild-windows-settings.md](../Plans/native-rebuild-windows-settings.md)。
6. **工具窗口**：独立 960×720 窗口（min 800×560、不进任务栏），与设置窗口同一 Win11 结构：Mica + `TitleBar`（扳手图标）+ `NavigationView` 两分类（EXIF 详情 / 诊断）+ `SettingsCard` 卡片。EXIF 详情按共享 `ExifTableGeometry` 的 7 列表格渲染并支持多格式切换；诊断页直接消费共享诊断 presenter，AI 版 DINO 五张瓦片按 3+2 同宽网格排列（第六格留空），标准版 CV 三张瓦片同排展示，均配刚体拟合文本，数据/推理不在壳内自建。入口为主图右键「工具…」与控制栏 EXIF 信息块点击；共享 `ToolsViewModel` 导航状态与 `NativeWindowPresenter` 单例，主窗口关闭一并释放。
7. **编码与色彩**：展示交换链恒为 `R16G16B16A16_FLOAT` 线性 scRGB（显式标记 `RGB_FULL_G10_NONE_P709`），展示编码策略默认协商 `Rgba8`（8 位标准矩阵/严格校验的矩阵 TRC ICC 源直接 4 B/px 上屏并在 D3D11 着色器线性化；10bit HEIF、复杂 LUT ICC 与带透明非 JPEG 源输出 `RgbaF16` 线性 scRGB，依保真度阶梯兼容同一缓存键）。JPEG 由共享 `JpegColorMetadata` 解析 ICC（优先）与无 ICC 的 EXIF Adobe RGB/R03 声明，Skia 直出 `Rgba8` 并按水平行带并行 Mitchell 精缩（1.0× FitExact），仅复杂 LUT ICC 走 `ColorEngine.ToScRgb16`；非 JPEG 的可识别广色域不先裁成 sRGB。HEIF 快速路径合并同一项的 ICC 与 nclx，优先由 `WindowsHardwareHevcDecoder`（经 `pvhevc.dll` FFmpeg `D3D11VA` 按 `(tileW, tileH, bitDepth)` 池化常驻最多 2 会话、15 秒空闲与 Caution+ 释放）在显存内完成 8/10bit 4:2:0 瓦片硬解、拼接、色彩转换与两遍可分离 Mitchell 缩放，4:2:2/12bit 或硬件不支持的档位无缝回退 `pvhevc.dll` 多核 CPU；容器或编码超出支持面回落 `LibHeifDecoder.DecodePresentationAsync`，主图不经过 sRGB8 中间态，PQ/HLG 明确拒绝。RAW 由 WIC 开发并按相机 `DefaultCrop` 裁切，默认直出 8 位 RGBA 源且对可 GPU 线性化源跳过 CPU 精缩与 F16 转换，代理与 Full 共享同一源分辨率实例与 GPU 纹理；全幅源缓存最多留一份 3 秒、容量 `min(256MiB, 应用预算/32)`，以存储身份和长度/修改时间失效，Caution/恢复观察期不保留。方向由渲染层消费，libheif 已摆正的产物方向固定 1。**F16 几何纯数值**：F16 线性表面的缩放/方向不经 Skia 画布（画布会把负值与 >1 钳到 [0,1]），缩放走可分离数值重采样（缩小 ≥2× 面积平均、轻微缩放 Mitchell）、方向走整数像素置换；8 位缩小 ≥2× 先经共享级联预滤波；普通 560→518 DINO 推理路径不变。
   - **输出**：`WindowsDisplayColor` 用窗口所在显示器的 DisplayConfig target 查询 Advanced Color 实际模式（新版结构失败再回退旧版），不能按操作系统版本或面板 HDR 能力推断。系统管理开启时原样输出 scRGB，不重复应用显示器 ICC；传统 SDR 从该显示器 DC 读取关联 ICC，矩阵/TRC profile 用 skcms、复杂 profile 用 WCS 生成宽域输入的 3D LUT，在所有主图合成结束后转换为设备 RGB，再以 sRGB 反传递函数写入浮点表面。无 profile／无法确认状态时有诊断的 sRGB 回退。窗口移动触发刷新，低频轮询补配置文件内容和色彩模式变化；只换输出转换，不重解图、不烘焙进共享缓存。HDR 下 SDR 白电平以 `SdrWhiteScale` 走单独 pass，XAML 位图不预乘（系统按 SDR 处理）；GPU 最终 pass 与 XAML 位图共用同一输出转换（不重复应用 ICC），界面亚克力遮罩与 XAML 接缝用同一配方同值。
   - **派生图**：缩略图、导航图、细节与模型输入各有显式 sRGB 出口；XAML 位图由 `WindowsImageAdapter` 应用同一显示器输出转换，显示器变化时从保留的 sRGB 源字节更新，不累积重复转换。增强回到源展示编码与色彩空间，不从像素格式猜测 P3。
8. **验收**：隔离验收参数与报告路径见 [DEV.md](../DEV.md#windows)，四端硬件/跨屏/稳定性验收状态与发布口径见 [status.md](status.md)。

### 5.9 Android 原生壳

1. **壳分派**：`AndroidApp` 是普通 `Android.App.Application`，不涉及任何 UI 框架。唯一 launcher 是 `AndroidBootstrapActivity`（同时接管 `ACTION_VIEW` / `ACTION_SEND` / `ACTION_SEND_MULTIPLE`），把原始 Intent 转发到 `AndroidNativeActivity` 后自身立即结束。目标 Activity 不带 launcher/filter，避免点图标绕过入口。
2. **原生壳**：`AndroidNativeActivity : AppCompatActivity` + 固定深色 `Theme.PhotoViewer.Native`（Material 3，颜色走自有 `colors.xml`，不调用 DynamicColors）。`AndroidNativeShell` 的启动序对齐 iOS：色域探测 → `AndroidUiDispatcher`（主 Looper + `SynchronizationContext`）→ ReactiveUI builder → 平台门面（FilePicker/AppResources/Heif/展示解码器/PerformanceBudget/MemoryGovernor/`AndroidStorageAccessSessionFactory` + `AndroidStorageAccessManager`/`RatingService` + `XmpRatingStoreFactory`/`SettingsRepository` + `AndroidSettingsStorage`/设置与工具展示器/DINO-NNAPI）→ `MainViewModel()`（实例级 `OpenRequestChannel`）→ `PhotoLoadSession` → `AndroidNativeRootView`。HEIF 门面注入前先 `FastHeifDecoder.Configure` 并注入 `AndroidHardwareHevcDecoder`（按 `(codecName, codedW, codedH, bitDepth, csdHash)` 常驻最多 2 个 8/10bit 4:2:0 `MediaCodec` 硬件实例，15 秒空闲或 Caution 起释放；4:2:2 或异常自动回落 `libpvhevc.so`）：原生库取 APK 的 `libpvhevc.so`（加载失败即回落），并发与空闲上下文按移动端收敛（上下文 = 处理器数 + P0 额外 2，同时解码图像数默认 2、预算 < 3 GB 时 1、另不超过 `max(1, 核数 - 1)`，空闲上下文 2）；YUV 转换每图并行度与进程共享调度器上限均取 `max(1, 核数 - 1)`，多幅转换共用执行槽而非静态均分，避免线程池扩张占满 CPU 使主 Looper 饥饿，不改变逐像素算法与 Full 触发，DINO 模型资源随后校验。主图在所有 API 级别统一由自有 `TextureView` + `SurfaceTexture` + EGL14/GLES 承载，照片层可录制取样并供栏底与带衬底 EXIF 实时模糊（**默认按设备与窗口广色域能力尝试 P3**：P3 passthrough `0x3490` → 标准 P3 `0x3363` → 显式 sRGB `0x3089`，按实际帧缓冲编码决定着色器是否先做 inverse sRGB，详见 [Android 执行清单 §8](../Plans/native-rebuild-phase-android.md)；八方向 UV、RGBA8 mipmap），视口数学复用共享 `PhotoViewport`；**RAW 由打包的 LibRaw（`libpvraw.so`）全分辨率开发**（`AndroidRawDecoder`：half_size 用于代理、sRGB 或 Display P3 原生输出、方向只写 `Orientation`），首次解码空窗期用内嵌预览顶替（`IQuickPreviewDecoder`，STATE-01），后台 RAW 开发串行且总并发 ≤2；主屏按共享 `MainScreenLayout` 叠加系统 insets；筛选条/胶片栏/控制栏/分析栏/相似面板/导航图全部原生自绘或 RecyclerView，设置/工具为 Material 3 BottomSheet。
3. **提交与后台生命周期**：`AndroidPhotoView.Presentation` 按实际 EGL 表面捕获目标色域：同色域和 GPU 缓存命中走即时直传；标准矩阵色域（sRGB / Display P3 / Adobe RGB）间转换在 `AndroidPhotoRenderer` 内经 GLES 3.0 离屏 FBO 与预乘安全着色器直接渲染进目标纹理（失败自动回退 CPU）；携带自定义 ICC 或线性空间等非矩阵转换仍走单路后台准备、行带可取消，UI 仅提交合格像素。请求源、展示源与在途转换各自持租约，切图/表面重建使旧结果失效。绘制请求按动画帧合并，Full 需求同步上报。最近纹理及空纹理另受预算字节上限，当前图不因该上限降级。RAW 主解码与内嵌预览在相同文件引用的活跃期共享文件缓冲，最终消费者释放即撤登记；文件和原生临时工作内存均准入记账。Activity OnStart/OnStop 只上报进程唯一 `ApplicationActivityGate`（失活取消在途预取与批量分析代际、回前台重建令牌但不自动续跑），不把 UiHidden 当成内存告警。
4. **存储权限**：`READ_EXTERNAL_STORAGE` 仅保留 API ≤ 32，33+ 全部交给 SAF；`MANAGE_EXTERNAL_STORAGE` / `WRITE_EXTERNAL_STORAGE` 已从清单移除。
5. **资源与依赖**：DINO 模型以 `AndroidAsset` 打进 APK（`assets/Models/`，约 +83MB；共享工程不再内嵌模型），`AndroidAppResourceProvider` 把共享逻辑标识 `models/…` 映射到 AssetManager 根下的 `Models/…`。`Microsoft.ML.OnnxRuntime` 1.24.4 在 net10.0-android 下误把 `runtimes/linux-arm64/native/*.so` 放进 `FrameworkNativeLibrary`；csproj 的 `_PvRemoveLinuxOnnxFromApk` 在 APK 打包前移除 Linux glibc 版本，保留 AAR 的 Android bionic `libonnxruntime.so`。
6. **构建与验收**：多 SDK 隔离构建、原生库编译及 `pv-check` / 压测入口见 [DEV.md](../DEV.md#android)，阶段执行细节见 [Plans/native-rebuild-phase-android.md](../Plans/native-rebuild-phase-android.md)。

## 6. 共享几何、令牌与各端视图的分工

共享工程只承载平台中立的几何、数学、数据契约与显示格式化；视图、控件、交互外观与平台材质由各原生壳实现。规范依据是 [Design/spec/](spec/00-principles.md)、[Design/tokens.json](tokens.json) 与共享几何，具体分工如下：

- **几何 / 数学**：`PhotoViewer.Shared/`（`PhotoViewport`、`MainScreenLayout`、`ShellPaneLayout`、`FilmstripGeometry`、`ControlBarLayout`、`AnalysisPanelGeometry`、`SimilarityPanelGeometry`、`ExifTableGeometry`、`InputCommandMap`），四端共链；数值令牌在 `PhotoViewer/Core/Design/DesignTokens.g.cs`（由 `Design/tokens.json` 生成）。
- **卡片 / 细节预览 / 诊断瓦片**：各端原生实现（`MacThumbnailItem`、`iOSThumbnailCard`、`WindowsThumbnailCard`、`AndroidThumbnailCard`；`MacDetailPreview` / `iOSDetailPreview` / `WindowsDiagnosticTile`；`MacDiagnosticTile` / `iOSDiagnosticTile` / `WindowsDiagnosticTile`），共享的只有 `AnalysisTile` 数据契约与 `AnalysisPresenter` 编排。
- **显示格式化**：`PhotoViewer/Core/Exif/ExifDisplayConverters.cs`（EXIF 光圈/快门/ISO 文本）；快捷键绑定模型在 `PhotoViewer/Core/Input/GestureModels.cs`，设置列表排序参数在 `PhotoViewer/ViewModels/Settings/MoveCommandParameter.cs`。
- **输入行为**：命令表与手势映射在 `PhotoViewer.Shared/InputCommandMap.cs` + 各端输入适配（`MacInput` / `AppleInputMapping` / `WindowsInput` / `AndroidInputMapping`）；横向滚轮行为由各端原生滚动事件直接实现。

---
