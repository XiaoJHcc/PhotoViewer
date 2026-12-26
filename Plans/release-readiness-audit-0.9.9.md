# Pikro 0.9.9 正式发布前后台与平台审查

审查日期 2026-12-26 · 主库 `dd0599db8dfbe37cd1bb30f7f0f0125dd6aef878` · Build 99 · 标准版与 AI 版

**建议暂缓正式版。** 最需要保护的是摄影师据以判断的照片和评分。已用隔离副本复现同路径换图后旧像素与新文件错配、已有 XMP 被漏写却报告成功、写回补偿期间退出等待误判空闲，以及返回目录后星级过期。现有分层、解码和写回底座可以保留，优先修正跨模块边界。

## 发布判断

| 顺序 | 现象 | 触发面 | 建议 |
|---|---|---|---|
| 1 | 旧图缓存命中，评分落到替换后的新文件 | 四端共享，外部导出覆盖、同名重拍、同步盘替换 | **阻断发布** |
| 2 | 已索引的 `.XMP` 漏写，结果仍为 `Applied` | 严格匹配文件名的来源，尤其 Android | **阻断受影响平台发布** |
| 3 | 写盘追踪在整组验证与补偿期间归零 | 四端共享，写后立即退出、切后台 | **阻断发布** |
| 4 | A → B → A 后筛选依据仍是旧星级 | 四端共享，外部修改保留大小与时间 | **发布前修复** |
| 5 | Android 同进程重进后外部打开通道已关闭 | Activity 真正销毁后进程仍存活 | **Android 发布前修复** |
| 6 | 多点文件名产生相同特征键，资产匹配也可能串星 | 两版 CV、AI 相似检索，永久库入口关闭 | 修正现用缓存键，永久库开放前处理存量 |
| 7 | 清特征库与读取并发时失败，大小写不同的调度任务互相吞并 | Windows AI 清库、区分大小写的存储 | 明确验收并跟进 |
| 8 | RAW 长尾、全量投影、日志与性能统计 | 低预算设备、大目录、日常选片 | 纳入性能回归，先修统计 |
| 9 | 矩阵同步的目标边界、过期预览、失败真值与原子新建 | 产品入口关闭 | 恢复入口前逐项验收 |

等级为本次审查建议。**当前可达性**已按生产入口复核。[功能策略](../PhotoViewer/Core/Settings/FeatureExposurePolicy.cs#L12) 关闭星级数据库，[主屏评分](../PhotoViewer/Core/Rating/PhotoRatingCoordinator.cs#L69) 受该策略约束。[工具导航](../PhotoViewer/ViewModels/Tools/ToolsViewModel.cs#L47) 只接入 EXIF 与诊断，[设计验收表](../Design/status.md#L234) 记载 macOS 屏蔽同步入口，其余三端待实现。矩阵引擎和数据库的独立复现不等于当前用户能从主屏触发。

## 现有选片链路

### 1. 旧像素与新文件可以同时生效

**已复现，双版共享层。** 在同一路径先装入 1200×800 的 JPEG，再用 6000×4000 的 P3 JPEG 覆盖，推进修改时间，重新打开目录。文件属性已变成 912375 字节，Full 请求仍拿到原来宽 1200 的实例，解码器新增调用为 0。第二组将普通 JPEG 换成方向 6 的 JPEG，仍命中旧实例。随后通过主屏 VM 评分，磁盘上新文件从 0 星变为 4 星，结果为 `Applied`。使用真实文件、真实缓存与写回，展示解码端口采用仓库可计次替身。没有声称在四端逐屏观察到旧帧。

- [刷新分支](../PhotoViewer/ViewModels/Main/FolderViewModel.Session.cs#L284) 只对恢复访问的同目录执行整项移除。[合并逻辑](../PhotoViewer/ViewModels/Main/FolderViewModel.cs#L390) 以 StorageId 复用旧对象，舍掉本次枚举引用。[缓存键](../PhotoViewer/Core/Image/BitmapCacheStore.cs#L42) 只有身份与尺寸档，[展示会话](../PhotoViewer/Core/Image/PhotoLoadSession.cs#L149) 对同身份可提前返回。写前检查证明的是当下磁盘可写，不能证明用户看到的版本与盘上一致。
- 移动端 [JPEG 分享导出](../PhotoViewer/Core/Image/PhotoShareJpegExporter.cs#L45) 也从 Full 缓存取图，需一起复测。尚未实测分享错误。
- **修复与验收**　按 [CACHE-02](../Design/backend/04-decode-cache.md#L121) 为外部修订与显式刷新建立失效边界，保留视口和选中项。区分本应用纯元数据写与外部替换。旧代际解码即使晚到也不能回填，当前图、代理、完整图、增强、缩略图、分析和导出都要验证。文件在显示与改星之间变化时，禁止无提示地把旧画面的决定写给新内容。覆盖同路径、删后重建、跨目录返回、长时间在途解码和保留时间戳的替换。

### 2. 评分读取与写入对 sidecar 名称的判断不同

**已复现，真实 JPEG 和 XMP，父目录按精确文件名查找的存储替身。** `DSC.jpg` 与 `DSC.XMP` 起始均为 3 星。索引返回 `DSC.XMP`，主屏安全写 5 星后，JPEG 为 5，XMP 仍为 3，整组报告 `Applied`。

- [目录索引](../PhotoViewer/Core/Exif/RatingSourceReader.cs#L40) 忽略大小写，且同一 stem 只存一项。[写入枚举](../PhotoViewer/Core/Rating/RatingService.cs#L536) 通过 [固定小写后缀](../PhotoViewer/Core/Exif/XmpRatingReader.cs#L227) 重新查找，写后验证复用同一路径。两次都漏掉同一来源，验证仍会成功。[Android 本地和 SAF](../PhotoViewer.Android/Core/AndroidStorageRefs.cs#L1097) 对显示名使用序数精确比较。Windows 默认卷通常掩盖该差异。
- **修复与验收**　索引、预检、写后验证、失败重读共享同一来源判定。保留真实文件引用和拼写，重新探测以发现增删。多候选无法唯一归属时整组拒写并报告歧义。至少覆盖 `.xmp`、`.XMP`、不同 stem 大小写、双份共存、扩展名相同但不同文档 ID、只读或在写前消失；断言每份文件的实际星级及非目标字节。另核对 Android [父目录推导](../PhotoViewer.Android/Core/AndroidStorageRefs.cs#L817) 对不具路径语义的嵌套文档 ID 回落树根的情况，不能凭根目录同名文件决定写入位置。后者仅为静态风险。

### 3. 退出等待没有覆盖整笔不可取消写回

**已复现等待误判，未人为强杀或造成照片损坏。** 在内嵌来源预检后插入同名 XMP，使真实事务在最终验证时报来源增加。进入逆序恢复、尚未写回原字节时，`ActiveCount=0` 且 `WaitForIdleAsync(3s)=true`。允许测试继续后原图恢复成功。

- [主屏写回](../PhotoViewer/Core/Rating/RatingService.cs#L302) 的登记范围是循环内的单次提交。[最终验证](../PhotoViewer/Core/Rating/RatingService.cs#L341)、[恢复和真值重读](../PhotoViewer/Core/Rating/RatingService.cs#L366) 在登记外。[追踪器](../PhotoViewer/Core/Platform/DiskWriteTracker.cs#L46) 在无活跃任务时立即返回。Windows [关闭](../PhotoViewer.Windows/App.xaml.cs#L350)、macOS [终止](../PhotoViewer.Mac/Native/MacNativeApplication.cs#L327)、iOS [退后台及退出](../PhotoViewer.iOS/Native/iOSNativeShell.cs#L525)、Android [销毁](../PhotoViewer.Android/Native/AndroidNativeShell.cs#L349) 都依赖它。Android [OnStop](../PhotoViewer.Android/AndroidNativeActivity.cs#L90) 只切换活跃状态。
- [结果归类](../PhotoViewer/Core/Rating/RatingService.cs#L385) 在最终重读前计算，按补偿调用是否抛错判定。来源集合变化后可返回 `RolledBack`，[现有测试](../Tools/CoreContractCheck/RatingTransactionRegressionChecks.cs#L231) 也要求此结果。[EXIF-04](../Design/backend/03-exif-rating.md#L45) 要求来源集合外变或恢复未证实时报告 `Partial`。应区分“本程序写过的字节已复原”和“整组来源已恢复一致”。
- **修复与验收**　关闭时先停新请求并取消可取消阶段，避免等待归零后预检再入闸。从首个物理提交前持续登记到整组验证、补偿和最终重读结束。用确定性同步点逐一停住首写、两来源之间、验证、恢复与重读，逐点调用退出等待。只有收尾后才应报告空闲，超时单列诊断。保留真实断电或系统强杀无法承诺跨文件原子性的边界。

### 4. 重新进入目录仍可复用旧星级

**已复现，双版真实本地 I/O。** A 目录 8 张 JPEG 均为 3 星。打开 B，在后台用独立存储调用把 A 全部改成 5 星，逐张回读确认，并恢复原 mtime，文件长度不变。重开 A 等到 `AreRatingsLoaded` 后，结果为 `5,3,3,3,3,3,3,3`。用户可能按过期星级筛掉已选照片。

[元数据缓存](../PhotoViewer/ViewModels/Main/FolderViewModel.Session.cs#L23) 位于文件夹 VM，只对同目录复用对象主动失效。新目录阶段三 [仍传入同一缓存](../PhotoViewer/ViewModels/Main/FolderViewModel.Session.cs#L321)，[首读](../PhotoViewer/Core/Library/ImageFile.Metadata.cs#L292) 按大小和时间命中。按 [OPEN-08](../Design/spec/open.md#L87) 与 [EXIF-01](../Design/backend/03-exif-rating.md#L9) 将缓存隔离到实际打开代际，显式打开不得把时间和大小相同当作内容未变的证明。验收覆盖 A → B → A、同目录重开、外部激活、时间精度低的介质，并查星级来源、冲突标记与筛选计数。

### 5. Android 的进程级通道被上一轮窗口永久关闭

**共享层复现，Android 代码路径核实，待真机。** 按 Android 宿主方式把同一 `OpenRequestChannel` 传给第一轮 VM，释放后构造第二轮 VM，通过 `PublishAndWaitAsync` 投递有效图片，抛出“打开请求通道已关闭”。

[非配置销毁](../PhotoViewer.Android/AndroidNativeActivity.cs#L156) 释放 [主 VM](../PhotoViewer.Android/Native/AndroidNativeShell.cs#L365)，继而 [释放协调器](../PhotoViewer/ViewModels/Main/MainViewModel.cs#L312)。[协调器](../PhotoViewer/ViewModels/Main/OpenCoordinator.cs#L56) 完成 [通道](../PhotoViewer/ViewModels/Hosting/OpenRequestChannel.cs#L139) 后该实例拒收请求。宿主 [重启](../PhotoViewer.Android/Native/AndroidNativeShell.cs#L401) 用 `??=` 复用旧实例，[Intent](../PhotoViewer.Android/Native/AndroidNativeShell.cs#L620) 正好走此通道。普通失焦或配置重建不会走同一销毁分支。

**修复与验收**　进程持有通道时，窗口只拥有本轮消费任务，退出应取消并等待其卸任。若通道改为每轮新建，需同步调整冻结后的桥接所有权。用相同 PID 完成结束 Activity → 从文件管理器打开 → 再分享批次 → 旋转 → 再次打开，逐一验证每次请求恰好消费一次。重启进程会掩盖此问题。

### 6. 多点文件名被多次去扩展名

**双版复现，影响范围分两层。** 令 `DSC.001.jpg`、`DSC.002.jpg` 拍摄墙钟相同，无亚秒和强唯一键。初始 stem 分别是 `dsc.001` 与 `dsc.002`。持久化第一张 5 星后查第二张，库中主名为 `dsc`，返回 `FullSignature` 并读出第一张的 5 星。独立特征指纹测试也得到相同键。

- **当前使用**　[EXIF 工厂](../PhotoViewer/Core/Exif/ExifFingerprintFactory.cs#L57) 已去扩展名，[指纹规范化](../PhotoViewer/Core/Identity/PhotoFingerprint.cs#L92) 又去一次。[特征分组](../PhotoViewer/Core/AI/FingerprintGrouping.cs#L46) 可把不同照片当伴侣，影响 CV 抖动、DINO 与相似结果。这是输入文本处理问题。未复现当前主屏因该指纹而把评分写给另一张照片。
- **后续开放**　[探针构造](../PhotoViewer/Core/Identity/PhotoIdentityProbe.cs#L37)、[数据库规范化和回读](../PhotoViewer/Core/Database/PhotoLibraryDatabase.Identity.cs#L484)、[匹配器](../PhotoViewer/Core/Identity/PhotoIdentityMatcher.cs#L194) 反复处理已经去过扩展名的字段。只允许从原文件名进入领域时去一次扩展名，已规范化的 stem 必须可以无限次往返。特征键升级要隔离旧缓存，永久资产要保留原库与别名并报告无法反推的歧义。回归点含多点名、同秒连拍、RAW+JPEG 同名、缺亚秒和多次序列化。

### 7. 并发清库与解码任务去重

- **Windows AI 已复现**　保持 `PhotoDatabase.OpenConnection()` 及读取游标存活，再调用 [清除特征库](../PhotoViewer/Core/Database/PhotoDatabase.cs#L171)，得到 `IOException`，报告库被占用。写闸和清连接池不能排空 [业务读者](../PhotoViewer/Core/Database/PhotoDatabase.cs#L254)。[设置页](../PhotoViewer/ViewModels/Settings/SettingsViewModel.AI.cs#L185) 会报告失败。此测试使用隔离空库，只证明并发清理会失败，未证明用户数据损失。建议集中管理读租约与维护期间准入，或在兼容 schema 下使用事务清空。覆盖相似检索、分析读取、写队列、清库交叠，检查库可重新打开、旧代际不能回写、永久资产库未动。
- **双版共享调度器已复现**　让 `provider:File.jpg#thumb` 在途，再提交 `provider:file.jpg#thumb`，释放第一项，第二项未执行。[调度器](../PhotoViewer/Core/Decoding/DecodeScheduler.cs#L36) 对键忽略大小写，已有在途键时 [直接返回](../PhotoViewer/Core/Decoding/DecodeScheduler.cs#L157)，而 [位图缓存](../PhotoViewer/Core/Image/BitmapCacheStore.cs#L47) 使用序数比较。应由存储层完成身份归一，后续各层按同一身份契约去重。验证两个文档各自拿到自己的缩略图，另测完全同键去重。

## 性能与资源

### Windows 连翻

标准版 Release，开启项目自带验收与压测开关。i5-13600K，窗口请求 1920×1080，实际视口 1898×1069，单进程逐组运行。36 份路径独立的仓库素材副本，18 张 6000×4000 P3 JPEG、6 张方向 6 JPEG、6 张 HEIC 和 6 张 ARW。仅一份 Sony RAW 内容重复使用。每组 100 次，间隔 100 ms，随机种子 42。统计到目标代际 `Present` 返回，不含看图停顿，不能等同显示器实际扫描完成时间。

| 模式 | 应用预算 | 中位 ms | P95 ms | 最慢 ms | 超时 |
|---|---|---:|---:|---:|---:|
| 顺序 | 默认 | 2.4 | 17.7 | 1258.8 | 0 |
| 前两张往返 | 默认 | 1.5 | 4.8 | 148.8 | 0 |
| 混合浏览 | 默认 | 2.1 | 20.0 | 2299.1 | 0 |
| 混合浏览，强制 Full | 默认 | 7.3 | 201.0 | 1643.2 | 0 |
| 混合浏览 | 模拟 2048 MB | 30.7 | 1239.3 | 2578.5 | 0 |
| 混合浏览，强制 Full | 模拟 2048 MB | 91.7 | 1221.8 | 1911.5 | 0 |

**RAW 冷解码与内存压力是主要长尾。** 同一混合序列有 14 次 ARW。默认档 2 次超过 500 ms，模拟 2048 MB 后增至 11 次，后者 ARW 中位数 1224.3 ms，像素就绪中位 1199.0 ms，就绪后提交中位 18.1 ms。同期 JPEG 和 HEIC 没有超过 500 ms 的帧。100 帧中 55 帧处于 Warning、19 帧 Critical。各段中位数不能直接相加。模拟预算用于复现压力策略，当前图有优先准入，不能当作硬上限或小内存真机实测。

[Windows RAW 路径](../PhotoViewer.Windows/Core/WindowsPresentationDecoder.cs#L354) 会先取得 WIC 开发结果，符合 [GPU 线性化条件](../PhotoViewer.Windows/Core/WindowsPresentationDecoder.cs#L388) 的 8 位源可全分辨率交付给代理。色彩专项实测请求长边 2000 仍返回 7008×4672，单份 RGBA8 像素约 125 MiB。现有机制能省去随后 Full 的重复开发，低预算下则值得比较内嵌预览首帧、正式图到达时间、重复开发次数及峰值。正式图完成慢不能直接推导用户一直看到黑屏。优先拆分首帧与正式图指标，再确定是否需要改 RAW 策略。

**当前 Windows 位图命中率指标不可用。** [窗口信号](../PhotoViewer.Windows/Native/WindowsPresentationSignal.cs#L38) 实现了代理与编码属性，遗漏 [默认值为 false 的命中属性](../PhotoViewer/Core/Image/IDisplayLoadSignal.cs#L17)。[压测](../PhotoViewer/StressFlipDriver.cs#L397) 从 [窗口](../PhotoViewer.Windows/App.xaml.cs#L289) 读取该值。六组均报 0%，往返组独立的 GPU 纹理命中率为 98%。这两个指标含义不同。应转发 [会话真实值](../PhotoViewer/Core/Image/PhotoLoadSession.cs#L60)，用明确预热命中、冷未命中和代际替换的案例校验。

### 千张打开与万张筛选

- 本地同一色卡复制 1000 份，标准版首次打开返回 12 ms，评分就绪约 93 ms，此时完整 EXIF 已加载 1 张。原地重开等待 477 ms，完整 EXIF 已加载 1000 张，期间进程托管累计分配约 392 MiB。AI 版对应 11、90、458 ms。磁盘已预热，使用内联调度器；首次打开和重开的工作量不同，分配量也不等于峰值或泄漏。[重开](../PhotoViewer/ViewModels/Main/FolderViewModel.Session.cs#L383) 逐项失效、建立任务再按介质并发度重读。建议分批生产任务、跟踪取消后的剩余 I/O 与高峰分配，同时保持重读语义。
- 独立调用 [列表投影](../PhotoViewer/ViewModels/Main/File/PhotoListProjection.cs#L79)，不同文件名的 JPEG 对象，默认设置，无真实解码。预热 3 次，测 7 次取中位。标准版 1000 / 10000 / 30000 项为 2.95 / 41.89 / 65.27 ms，每次调用线程分配约 2.8 / 27.7 / 82.1 MiB。AI 版为 3.10 / 36.51 / 64.61 ms。结果受 JIT 与 GC 影响，不能按张数外推。[评分刷新](../PhotoViewer/ViewModels/Main/MainViewModel.cs#L674) 可进入 [同步全量投影](../PhotoViewer/ViewModels/Main/File/ThumbnailListViewModel.cs#L301)。优先复用不变的格式分组、将单组改星与全量重建分开，按排序、筛选、冲突和暂留规则做等价性检查。实际 UI 停顿需要原生帧跟踪确认。

## 专业摄影能力与模块取舍

### 建议保留

共享层用编译产物验证依赖方向，启动时核对平台端口。安全写回按容器定位、同一读写句柄复核字节、等长最小修改、写后语义回读和逆序补偿的整体方向值得保留，见 [写入底座](../PhotoViewer/Core/Exif/ContainerRatingStore.cs#L220)。[设置仓库](../PhotoViewer/Core/Settings/SettingsRepository.cs#L146) 有未来版本保护和损坏备份，[永久库](../PhotoViewer/Core/Database/PhotoLibraryDatabase.cs#L148) 有版本拒绝与迁移前备份，[AI 流水线](../PhotoViewer/Core/AI/FolderFeatureIndexer.cs#L38) 已做有界并发和背压。现有证据支持定点修复和扩展回归，无需整体重写这些模块。

### 优先补强

| 领域 | 本轮证据 | 推荐投入与验收 |
|---|---|---|
| RAW 可信度 | Windows [WIC 与整幅 JPEG 回落](../PhotoViewer.Windows/Core/WindowsPresentationDecoder.cs#L354)，Apple [Core Image 失败后交给 ImageIO 内嵌预览](../PhotoViewer.Apple/ApplePresentationDecoder.cs#L192)，Android [LibRaw 不可用时停用相关路径](../PhotoViewer.Android/Core/AndroidPresentationDecoder.cs#L40)。[写回适配器](../PhotoViewer/Core/Exif/XmpRatingStoreFactory.cs#L58) 覆盖范围远大于本次两份 Sony ARW | 建立按机身、RAW 变体、方向、压缩方式、拍摄软件和平台的样本矩阵。分列“能看预览、能完整开发、能安全写回、可被外部软件重读”。回落预览要记录真实像素和来源，避免拿放大预览判断焦点。优先收齐 NEF、CR2/CR3、DNG、RAF、ORF、RW2 的支持或拒绝证据 |
| 色彩一致性 | [Mac](../PhotoViewer.Mac/Core/MacPresentationEncodingPolicy.cs#L17) 使用 F16，[iOS](../PhotoViewer.iOS/Core/iOSPresentationEncodingPolicy.cs#L19) 在 Full 或高压力用 8 位 P3，[Android](../PhotoViewer.Android/Core/AndroidPresentationEncodingPolicy.cs#L17) 使用 8 位。[共享 libheif](../PhotoViewer.Heif/LibHeifColorDecoder.cs#L374) 拒绝把 PQ/HLG 当 SDR 输出 | 先验证 SDR 端到端。对色卡、肤色、红色饱和边界和暗部渐变做代理切 Full、跨屏、休眠唤醒、ICC 更换和低内存回归。将 HDR 作为独立能力评估，保留无法解释时的明确拒绝 |
| Apple HEIF 缩略图 | [Mac](../PhotoViewer.Mac/Core/MacHeifDecoder.cs#L131) 和 [iOS](../PhotoViewer.iOS/Core/iOSHeifDecoder.cs#L136) 有 DeviceRGB 绘制后以无显式色彩标签的 BGRA 返回路径，[共享出口](../PhotoViewer/Core/Image/ThumbnailService.cs#L280) 再转 sRGB。此处仅有静态证据 | 对同一 P3 HEIF 比较内嵌缩略图、平台缩略图、主图与 AI 输入的色块值。覆盖有无 thmb 及方向组合，确认实际偏差后再决定是否统一为显式目标空间 |
| 抖动判断 | [阈值说明](../PhotoViewer/Core/AI/CvHeatmap.cs#L169) 记载 14 张样本校准，[判定器](../PhotoViewer/Core/AI/ShakeClassifier.cs#L43) 是刚体拟合结果的分级规则。代码回归不能证明跨题材泛化 | 这是最值得重新评估的算法。按机身和拍摄序列拆分校准集与独立盲测集，覆盖追焦、慢门摇摄、浅景深、主体运动、夜景点光源、长焦、高 ISO、树叶和重复纹理。报告误报、漏报和无法判断比例，尤其关注清晰片被标抖。评测后再决定是否换算法 |
| 大库相似检索 | [相似服务](../PhotoViewer/Core/AI/SimilarityService.cs#L64) 每次遍历候选、读取向量，排序后截断，并发上限 8。[内存向量表](../PhotoViewer/Core/AI/DinoFeatureCache.cs#L39) 在 Warning 或重置时清空，无平稳期容量上限。每条 384 个 float，10 万条仅向量约 146 MiB | 先量冷库、热库、快速切锚点、取消和连续换目录。优先做分批读取、按字节控制驻留、精确 Top-K，排序同分时设稳定次序。更复杂的索引应以实际规模、召回率和内存数据决定 |
| 跨端模型一致性 | 本机 Windows 权重摘要为 `b1579b92…`，与 [Windows 要求](../Tools/check-windows-package.py#L124) 一致。[Mac](../Tools/check-mac-package.py#L46)、[iOS](../Tools/check-ios-package.py#L51)、[Android](../Tools/check-android-package.py#L80) 固定另一导出 `bcba3849…`，共享 [ModelId](../PhotoViewer/Core/AI/DinoModelResources.cs#L50) | 摘要不同本身不能说明数值不同。用同一批方向、裁剪、色域已确认的输入比较向量、Top-K 和临界阈值两侧结果。若语义有差异，将模型与预处理版本纳入缓存失效 |
| 日志与用户作品信息 | [默认日志级别](../PhotoViewer/Core/Diagnostics/AppLog.cs#L104) 为 Debug，四端初始化沿用默认值。[打开目录](../PhotoViewer/ViewModels/Main/FolderViewModel.Session.cs#L179) 和 [切图](../PhotoViewer/ViewModels/Main/MainViewModel.cs#L100) 记录路径或文件名，Release 压测私有日志可见。文件输出在 [锁内逐行 Flush](../PhotoViewer/Core/Diagnostics/AppLogFileSink.cs#L193) | 正式版默认降低明细级别、移除可识别客户名和路径，精细跟踪由诊断模式启用。保留错误类别、阶段、耗时和修订比较结果。测慢盘写日志的尾延迟。本轮检查限于本地日志和平台日志桥，未做网络流量审计 |
| 基础设施与自动化 | 产品代码引用 `IoMetadataCacheDatabase` 的位置为失效调用，未见常规读入或写入；`MaterializedFileCache` 未发现生产实例化。主库 [工作流目录](../.github/workflows/) 现有 Web 发布工作流 | 将这两项当作预留能力，先测需求再接入，避免多一层陈旧缓存。优先把双版契约、关键复现和 Windows 原生专项变成可重复的合入或发版检查，真机部分独立留证 |

## 尚未开放的矩阵同步

这些问题会影响恢复入口后的写盘授权与数据一致性。保持产品入口关闭，先补执行器契约。

1. **未选择 XMP 列也写入。** 用去掉 tag 700 的 TIF，只选 TIF 目标列，允许新建 sidecar。[规划器](../PhotoViewer/Core/Rating/Sync/RatingSyncPlanner.cs#L166) 对已有 XMP 生成 `UpdateExistingSidecarFallback`，未校验 XMP 目标是否被选中。双版实测 4 星改为 5 星，其他标题内容保留。[现有自检](../Tools/CoreContractCheck/RatingSyncChecks.cs#L199) 明确期待该行为，与 [TOOLS-07](../Design/spec/tools.md#L94) 和 [RSYNC-03](../Design/backend/03-exif-rating.md#L91) 的显式授权相冲突。按实际写入的物理来源校验权限，禁止未勾选、只读、标准列被间接改动，并对多个来源落到同一目标去重。
2. **仅补缺会覆盖预览后新增的评分。** 两份 HEIC，标准 4，目标 0。生成计划后独立将目标设到 5，开启安全模式执行旧计划，磁盘回读 4，成功计数为 1。[执行路径](../PhotoViewer/Core/Rating/Sync/RatingSyncExecutor.cs#L270) 重新预检时取得新快照，却仍执行旧目标值。校验计划所依据的来源身份和修订，任何冲突策略的依据发生变化都应跳过并重算。补“取较高”、标准源外变、同路径换片和 DB 修订冲突。
3. **失败结果不能代表盘面。** [提交失败处理](../PhotoViewer/Core/Rating/Sync/RatingSyncExecutor.cs#L335) 将失败回执转为异常，[异常分支](../PhotoViewer/Core/Rating/Sync/RatingSyncExecutor.cs#L454) 写 `AfterSnapshot=before` 且返回空影响集合。若底层自愈无法证明成功，或新建后回读失败，必须重读、报告未知或部分失败并刷新受影响项。另查 [新建和读回](../PhotoViewer/Core/Rating/Sync/RatingSyncExecutor.cs#L377) 与批量写库的退出登记。
4. **平台新建语义有差异。** [默认实现](../PhotoViewer/Core/Storage/StorageRefs.cs#L73) 先创建可见空文件再原子替换，失败尝试删除。[Android SAF](../PhotoViewer.Android/Core/AndroidStorageRefs.cs#L655) 可以允许创建子项却拒绝原子替换，失败还取决于删除权限。[iOS 包装](../PhotoViewer.iOS/Core/iOSScopedStorageRefs.cs#L345) 未透传 [本地同目录临时文件再落位](../PhotoViewer/Core/Storage/IO/LocalStorageRefs.cs#L366) 的专门方法。应按实际原子新建能力规划，无法保证时在创建前拒绝。平台部分为静态核对。

## 验收证据与剩余范围

| 本轮执行 | 结果 |
|---|---|
| .NET SDK 10.0.201，Release CoreContractCheck | 标准版 3931 通过，AI 版 3967 通过。各 2 跳过、0 失败。跳过 macOS 拼写身份与活动 WAL 在线备份迁移的指定路径 |
| 设置、色彩、HEIF | SettingsDefaultsCheck 通过，ColorTestTool 68 项通过，ColorEngineLutCheck 逐字节一致，HeifFastDecodeTest 的 selftest、e2e、smoke、read 均通过 |
| Windows Debug 隔离验收 | 标准版原生 62、AI 版 65 项通过。色彩各 26 项通过，另各 1 项物理显示边界。AI 包括小批量压力切换、提取和相似结果 |
| Android Debug 编译 | 标准版与 AI 版均通过 `Compile` 目标，各 0 警告、0 错误。未安装或启动应用 |
| Windows Release 连翻 | 有验收与压测开关的标准版，6 组各 100 次，输出按进程隔离。已排除两组时间重叠的初跑数据 |
| 临时边界探针 | 双版分别运行，直接调用生产共享层，真实文件均为 Fixtures 副本。保留了观测值，探针正常结束表示复现流程执行完毕，不能当作缺陷已修复 |

常规命令见 [DEV](../DEV.md)。本机证据位于仓库忽略目录 `artifacts/acceptance/rc-dd0599db/`。其中 `evidence.json` 为机器可读汇总，`test-standard.log`、`test-ai.log` 为探针输出，`probe/` 为隔离工程，`win-*/` 和各模式 `logs/stress-flip.jsonl` 为原始报告。从仓库根运行 `dotnet run --project artifacts/acceptance/rc-dd0599db/probe -c Release -p:PhotoViewerEdition=standard -- folder` 可复查标准版，改为 `-p:PhotoViewerEdition=ai` 复查 AI 版。测试数据按轮次生成在同一证据目录的 `probe-data/`。临时探针以观察行为为目标，修复时应把每个预期改为正式回归断言。

### 建议签收顺序

1. **先锁定照片与写回。** 把第 1–4 项双版复现加入共享契约。增加 USB 拔出、网络盘短读、只读、空间不足、外部编辑器并写、来源增删和验证期退出。检查所有来源原字节差异与外部读取结果。仅在副本上注入故障。
2. **再签各原生平台。** Windows 做真多屏 ICC、HDR/ACM 切换、显卡设备恢复和不同 RAW 扩展可用性。Android 做同进程重进、SAF 大小写与授权撤销、慢 Provider、息屏退后台和低内存真机。macOS 做大小写敏感卷、外置盘与跨屏。iOS/iPadOS 做文件提供器、作用域释放、后台执行时间耗尽、恢复与内存告警。Apple 两端补广色域缩略图和 RAW 回落。
3. **最后签性能和专业能力。** 固定同机基准，分别记录首个可辨认预览、正式适屏、100% 细节、改星完成、内存恢复、万张筛选和相似检索。补入多品牌独立实拍、低速介质和持续选片长测，不能用重复色卡取代真实图库。

本次审查覆盖主库生产代码、设计契约、仓内自检和本机可执行路径。Android 无连接设备，Apple 无本机运行条件。未执行全平台实体设备验证、真实断电、整日长稳、多品牌 RAW 写后第三方往返、上架或打包复审，也未重新训练模型。未改产品代码、界面、设置或发布包。
