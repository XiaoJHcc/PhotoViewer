# Pikro 0.9.9 发布前整改与验收记录

> 基线审查报告：[Plans/release-readiness-audit-0.9.9.md](release-readiness-audit-0.9.9.md)（基线提交 `dd0599db`，原报告完整保留未改动）。
> Gemini Neon 通过 T3 统筹两轮整改，DeepSeek V4.1 Flash 实现模块改动与回归用例。Codex 独立复查、修正跨模块问题并复测。以下结论仅覆盖已验证的平台、构建与样本。

## 契约与模块文档更新（规范先行）

- [Design/backend/00-architecture.md](../Design/backend/00-architecture.md)：更新 `ARCH-03`（进程级 `OpenRequestChannel` 与工作区级单消费者卸任交接）与 `ARCH-07`（正式 Release 默认日志级别 `Information`、共享派发边界结构化参数与异常链脱敏、双输出端不泄露路径/客户名/原始内层异常、显式诊断模式保留完整明细、热路径缓冲刷盘）。
- [Design/backend/01-storage.md](../Design/backend/01-storage.md)：更新 `STOR-01`（Android SAF 由目录枚举/`FindFileAsync`/`CreateFileAsync` 产出的文件传递已知真实直接父目录，独立不透明 URI 返回 `null` 不回落树根）、`STOR-02`（`AtomicCreate` 为显式独立三态能力，不得由 `CreateChild`+`AtomicReplace` 自动推导）与 `STOR-06`（`IFolderRef.CreateFileWithContentAsync` 默认实现禁止建可见空文件，仅 `AtomicCreate == Supported` 且实现真实临时文件原子改名的目录可放行，SAF 明确声明 `Unsupported`）。
- [Design/backend/02-identity-db.md](../Design/backend/02-identity-db.md)：更新 `IDEN-01`（原始文件名只去一次扩展名与已规范化 stem 无限次往返幂等分离）、`IDEN-05`（特征指纹前缀升级 `v1` → `v2`，旧缓存隔离与永久库无损保留）与 `DATA-04`（特征库清库路径安全校验、兼容 schema 优先单次 `IMMEDIATE` 事务清空、`PRAGMA wal_checkpoint(TRUNCATE)` `busy` 判定与物理回收、避免对存活库/POSIX 读者 `unlink` 或误删 `-wal`/`-shm`）。
- [Design/backend/03-exif-rating.md](../Design/backend/03-exif-rating.md)：更新 `EXIF-01`（`SessionMetadataCache` 严格归属单次 `FolderLoadSession`）、`EXIF-04`（同组顺序在异步前同步确定、修订校验/预检/写盘/自写确认/写库同处组级串行保护、消费 `PhotoLoadSession.DisplayedRevision` 与缓存/已观察修订零间隙比对 `PrepareAsync`、仅认可有依据的自写确认修订、外部修订拒写后先失效像素再重载恢复、目录 `AccessDenied`/`AccessRevoked` 不静默降级、枚举 `Unsupported` 时写盘保守拒写且读盘兼容可证实来源、整组不可取消写盘区间与关闭准入闸、`Partial` 归类）与 `RSYNC-03`（按实际物理目标校验授权并去重、计划新鲜度与冲突策略执行期复核、失败磁盘真值与失效扇出、显式 `AtomicCreate == Supported` 门控与写库追踪）。
- [Design/backend/04-decode-cache.md](../Design/backend/04-decode-cache.md)：更新 `CACHE-02`（按 `StorageId` 对实际缓存、活动展示/分析与在途解码有界追踪全局单调像素代际，冷路径不滞留不广播，过期记录安全回收且无代际复用回填；本应用纯元数据自写同步更新同代际缓存与活动展示会话修订）、`CACHE-05`（调度去重键 `Ordinal`）与 `CACHE-07`（同身份刷新/外部修订重载保持视口与代际）。
- [Design/backend/07-settings-app.md](../Design/backend/07-settings-app.md)：更新 `APP-01`（进程级通道卸任交接）与 `APP-06`（关闭前先关写盘准入闸，Android 同进程重进恢复）。
- [PhotoViewer/Core/Diagnostics/AGENTS.md](../PhotoViewer/Core/Diagnostics/AGENTS.md)：就地修正旧文「默认最低级别为 `Debug`」与 `ARCH-07` 的冲突，补录 `AppLogRedactor.cs`、共享派发边界双输出端脱敏与缓冲刷盘策略。

## DeepSeek V4.1 Flash 分工与交付状态

### 首轮闭环（R1，已更正审查项 1–9 映射与笔误）

| 批次 | 工作包 | 对应审查项（按 [基线报告](release-readiness-audit-0.9.9.md) §发布判断 1–9） | 结论 |
|---|---|---|---|
| R1 Wave 1 | W1：缓存/展示/导出修订失效、显示后外部修订评分防误写、A→B→A 会话隔离与千张重开有界工作池 | 项 1、4、8（重开分批） | 已落地，R2 继续收敛并发与有界追踪 |
| R1 Wave 1 | W2：大小写敏感 `.XMP` 发现/歧义拒写、Android SAF 独立不透明文档 ID 防误落树根、`DiskWriteTracker` 整组窗口/关闭闸/`Partial` 归类 | 项 2、3 | 已落地，R2 补全已知父目录传递与访问拒绝/枚举不支持策略 |
| R1 Wave 1 | W3：多点文件名 stem/指纹 `v2`、`PhotoDatabase` 并发清库读租约与 `DecodeScheduler` 序数去重键 | 项 6、7 | 已落地，R2 改为兼容 schema 事务清空优先与危险路径拒绝 |
| R1 Wave 2 | W4：Android 进程级打开通道重进与关闭/恢复闸、Windows `CurrentWasCacheHit` 转发、生产日志级别与缓冲刷盘 | 项 3（Android 关闭闸）、5、8（统计与日志） | 已落地，R2 补齐共享派发边界脱敏 |
| R1 Wave 2 | W5：`PhotoGroupMap` 单项快路径、`PhotoListProjection` 位掩码筛选与分组复用、`ThumbnailListViewModel` 分组缓存 | 项 8（全量投影） | 已落地并通过等价与性能基准验证 |
| R1 Wave 2 | W6：矩阵同步严格授权/去重、计划过期与冲突复核、失败真值与失效、`AtomicCreate` 能力与 iOS 转发、写库追踪（产品入口保持关闭） | 项 9 | 已落地，R2 收紧显式 `AtomicCreate` 与默认实现拒绝 |

### 复查返工（R2，针对审阅遗漏逐项收敛）

| 批次 | 工作包 | 解决的复查问题 | 结论 |
|---|---|---|---|
| R2 Wave 1 | R2-A：有界像素代际追踪、`PhotoLoadSession` 活动注册/展示修订暴露与自写同步、`AnalysisResultCache` 路径二级索引、`ImageFile` 线程安全修订/快速打开首读捕获与 `RefreshMetadataAsync` 复用 `sidecarIndex` | 遗漏 3 + 遗漏 1 基础设施 | 已落地并通过冷路径规模/在途不回填/计数回归 |
| R2 Wave 1 | R2-B：`PhotoDatabase` 路径安全校验、兼容 schema 单次 `IMMEDIATE` 事务清空优先、`PRAGMA wal_checkpoint(TRUNCATE)` `busy` 判定与物理回收、主库未删禁删侧文件 | 遗漏 4 | 已落地并通过长读事务并发与危险路径回归 |
| R2 Wave 1 | R2-C：`StorageCapabilities.AtomicCreate` 显式独立声明、`IFolderRef.CreateFileWithContentAsync` 默认实现禁止建空文件、`RatingSyncPlanner`/`Executor`/`WorkspaceBuilder` 拒绝 `Unknown` 与 `Unsupported`、`StorageException` 安全错误码 | 遗漏 5 + `ARCH-07` 错误码支撑 | 已落地并通过规划/执行/默认实现拒绝回归 |
| R2 Wave 1 | R2-D：`AppLogRedactor`、`AppLogFactory` 共享派发边界双端脱敏、`AppLog.DefaultRedactUserDetails` 与显式诊断模式、`Core/Diagnostics/AGENTS.md` 更新 | 补充项（`ARCH-07` 正式版全路径与内层异常脱敏） | 已落地并通过文件与平台双输出端脱敏/诊断模式回归 |
| R2 Wave 2 | R2-E-1 / R2-E-2：`PhotoRatingCoordinator` 同步顺序与统一组级串行闸、`RatingService` 检查到 `PrepareAsync` 零间隙校验与写后确认修订、失败先失效再重载恢复、消费 `PhotoLoadSession.DisplayedRevision`、双库同步序与 7 组无延时受控并发回归 | 遗漏 1（最高优先） | 已落地并通过确定性屏障并发回归 |
| R2 Wave 2 | R2-F：`AndroidStorageRefs` 枚举/`FindFile`/`CreateDocument` 传递已知真实直接父目录、本地路径透传 `CreateFileWithContentAsync` 与 SAF 声明 `Unsupported`、`XmpSidecarDiscovery` 访问拒绝/撤权不静默降级、枚举不支持写盘保守拒写且读盘兼容 8 种扩展名大小写 | 遗漏 2 + 遗漏 5（Android） | 已落地并通过共享契约回归与 Android 双版编译 |

## 集成复查

- **连续销毁重进**。第一轮仍在退出时取消第二轮等待，第三轮只等待实际持有队列的消费者。新增用例在修复前有 3 项失败，修复后两版都验证了已接收的请求只完成一次。
- **评分同步的生命周期**。主文件与特征库写入共用有引用计数的组状态，各自串行。最后一笔同步完成即释放组状态。并发用例同时断言两库最终星级与活动组计数。
- **清库出错的处理**。注入最后一张表拒绝删除的 SQLite 触发器，验证三表数据全部保留，调用方收到真实错误。事务已提交时，后续空间回收失败仍发布缓存重置通知。只有明确不兼容的表结构或损坏的库才进入重建分支。
- **日志边界**。空格分隔的中文客户名、清单外后缀和异常附加字符串在旧实现的两个输出端共触发 8 项失败。正式模式按结构化字段类型保留数值、枚举和异常类型码。无参数消息、自由文本、作用域与字符串值隐藏，普通日志的文字细节相应减少。诊断构建仍保留明细。证据见[旧实现回归记录](../artifacts/acceptance/rc-review-099/r2-log-before.log)和下方最终日志。

## 评分失败反馈报审

沿用现有评分失败反馈位置，无新增控件或入口。多份同名 XMP 无法唯一归属时整组拒写，中文原因显示“存在多个同名.xmp文件，无法确定写入目标”，英文由同一文案键提供。目录不支持枚举、无法确认全部来源时沿用同名文件无法安全读取的原因。写前发现照片已被替换时沿用外部修改错误，刷新后可对新照片重新评分。

## 四端原生日志与 Apple 实测

在 `5a184e80` 之上，Windows 与 XJH-M5 的 T3 隔离工作区使用相同的 Apple 源码和共享契约测试。两台机器的本轮报告根均为 `artifacts/acceptance/native-log-apple/`，原生套件使用各自的隔离数据根。AI 模型仅使用各机已有的本地文件。

### 日志和构建

- 正式版将平台适配层的解码、存储、评分与异常送到 `AppLog`。参数值与异常链在写私有滚动文件和平台桥之前脱敏。Android 尚未装配时的崩溃兜底只输出固定阶段、异常类型和错误码。WinUI 首次异常钩子与独立启动文件仅编入诊断构建，iOS 启动里程碑不再复制命令行。此次不清理历史版本产生的文件。
- [Windows 与 Android 程序集](../artifacts/acceptance/native-log-apple/native-il.log)及 Mac 与 iOS 模拟器共 8 份正式版头工程 DLL 均通过 `--check-native-logs`。用 [Windows Debug 反例](../artifacts/acceptance/native-log-apple/native-il-debug-negative.log)确认门禁能检出控制台输出、首次异常钩子和直接追加文本。共享契约用合成客户名、路径、启动参数与嵌套异常验证文件与平台桥，另验正式版跳过诊断参数求值。门禁覆盖托管代码，不拦截系统或第三方原生库自行发出的诊断。Windows 验收时 FFmpeg 在硬解回落时输出了设备格式错误，未见夹具路径。
- 标准版与 AI 版的 Debug 和 Release 均通过 Windows 构建、Android `Compile`、macOS 构建和 iOS 模拟器构建。Windows 与 Android 均为 0 警告。Apple Release 有 ILLink 裁剪警告，Mac 两版分别为 57、59 条，iOS 模拟器为 129、131 条。其中标准版 25 条、AI 版 26 条来自共享 ViewModel 调用 ReactiveUI 的 `WhenAnyValue`（IL2026）。其余为第三方和系统库 IL2026、IL2104。本轮方向修复前后警告集合相同。需用实际裁剪后的发布构建验证订阅和状态刷新。模拟器构建遇到签名时间戳偏差，重试使用 `-p:CodesignDisableTimestamp=true`，未更改发布配置。
- Windows Release 共享契约为[标准版 4,877 项](../artifacts/acceptance/native-log-apple/final-core-standard.log)、[AI 版 4,962 项](../artifacts/acceptance/native-log-apple/final-core-ai.log)通过，各跳过 2 项。Mac 为标准版 4,884 项、AI 版 4,969 项通过，各跳过 5 项 Windows 路径检查。四轮均 0 失败。Mac 验证了 APFS 实际路径拼写、Unicode 等价身份和活动 WAL 在线迁移后回收旧库。
- 方向修复前，Windows 原生冒烟[标准版 62 项](../artifacts/acceptance/native-log-apple/final-win-standard-smoke/checks.json)、[AI 版 65 项](../artifacts/acceptance/native-log-apple/final-win-ai-smoke/checks.json)通过。方向修复后，两版各通过 26 项色彩、3 项评分，物理显示器校色边界保留。桌面使用中复跑完整冒烟，[标准版](../artifacts/acceptance/native-log-apple/v5-win-standard-smoke/checks.json)在标题栏屏幕取色处失败（实测 `#511C00`，目标 `#323232`），[AI 版](../artifacts/acceptance/native-log-apple/v5-win-ai-smoke/checks.json)在小键盘 3 星映射处失败。两项分别依赖合成屏幕读数和实时修饰键。需在独占桌面复测，尚未判定失败原因。共享 HEIF 工具的 `selftest`、`e2e`、`smoke` 和 `read` 通过。

### 图像方向、Apple 色彩与文件访问

- [四象限裁剪回归](../artifacts/acceptance/native-log-apple/crop-before-standard.log)在旧实现中复现 EXIF 5 和 7 的 8 项失败。显示坐标回到原始像素时，两种对角镜像互换了，正中心无法暴露这一错误。元数据、细节裁剪和 Apple 整幅绘制统一使用共享方向映射。Windows 和 Mac 双版逐像素核对 8 种方向各 4 个位置，32 项均通过。Mac 修复前的 ImageIO 整幅输出也只在 5 和 7 出错。修复后 Mac 及 iPhone、iPad 模拟器用非正方形 JPEG 核对八方向的缩略图、整图和内存字节输入，四角、尺寸和转正标记均通过。
- 两个头工程共用 `AppleImageIoDecoder`。HEIF 与 RAW 的 ImageIO 缩略和整幅回落使用命名 sRGB 绘制并标记 sRGB BGRA8。只在固定缓冲期间持有 CGContext，异常退出归还池化内存。主图的线性 F16 和 Display P3 输出保持原有契约。
- Mac、iPhone 与 iPad 模拟器的 `--pv-heif-color-check` 均通过。对仓内 Display P3 和 sRGB 两张 HEIF 分别验证主图红色块，再将分析图与平台解码的六个色块和三个灰阶采样点逐通道对照。长边 120、400、560 和全尺寸的最大偏差依次为 2、1、0、1 个 8 位码值。两张色卡没有 `thmb` 项，内嵌缩略图准确性与提速另验。
- 三端 Metal 纹理套件各通过 16 项。Mac 两张 Sony ARW 的全图、代理、ImageIO 回退和方向核对通过，输入 25 项、故障注入 8 项和本地化通过。iPhone 与 iPad 模拟器各通过 RAW 调度 8 项、存储 7 项。存储测试对真实沙盒执行写入、同名拒绝及取消清理，用替身检查系统授权 URL 的传递和成对释放。iPhone 模拟器 AI 版完成 384 维 CPU 推理。
- Mac 标准版完整 JPEG 和 RAW 冒烟通过 38 和 16 项，设置和工具专项通过。评分验收先在临时目录复制照片，选不同于原值的星级写入并重读，另验已有 XMP 侧车。运行前后 14 份仓内素材及对应的 14 份输入副本 SHA-256 均未改变。
- iPhone、iPad 模拟器标准版默认布局主图各通过 13 项，故障各 9 项，分析栏分别通过 18 和 19 项。小图按实际视口生成，代理与全图热替换检查锁定同一缩放目标。分析栏打开会请求原图，原图即时 CV 可入库，禁用后重开能读回。增强图即时 CV 只在内存，代理与顶替预览禁写由共享契约检查。
- AI 批处理按内存阈值注入 Caution 和 Warning，Mac CoreML 和 iPhone 模拟器 CPU 在 8 组样本上均完成 CLS、patch 与 CV 写入，每组仅通知一次。Mac 进程占用从 528 MiB 升至峰值 2,981 MiB，结束采样为 2,619 MiB，峰值预留 243 MiB。模拟器相应进程采样为 86、518、264 MiB。两者执行后端不同，单次短测不能判断泄漏，需连续批次分离模型首次加载成本及稳态占用。

Apple 证据放在 XJH-M5 隔离工作区的本轮报告根。评分、设置、故障与 AI 批处理见 `v3/`，冒烟、工具、输入完整性和读屏入口复测见 `v4/`，方向修复前后、色卡、RAW、分析、双版契约与最终构建日志见 `v5/`。

### UI 行为报审

- **照片细节**。有对角镜像标记的照片（EXIF 5 或 7）在非中心位置查看细节时，预览取样位置与主图对齐。Apple ImageIO 的整幅与缩略输出也按同一显示方向处理。其他标记的行为保持原样。
- **iOS 与 iPadOS 读屏**。按 RATING-07@ios，胶片栏已有的选片按钮显式成为读屏元素。由卡片打开评分弹窗，关闭且原入口仍有效可见时，VoiceOver 可回到该按钮。无新增控件、文案、手势或视觉布局。模拟器评分套件 iPhone 36 项、iPad 31 项通过。真机 VoiceOver 朗读仍待实听。

## 先前集成验收证据

### 共享层整改复测

证据保存于 `artifacts/acceptance/rc-review-099/`。共享检查使用独立的构建输出目录，Windows 原生专项各自使用隔离的数据根。

| 验证项 | 结果 |
|---|---|
| Release 共享契约 | [标准版](../artifacts/acceptance/rc-review-099/final-core-standard.log) 4,839 项通过，[AI 版](../artifacts/acceptance/rc-review-099/final-core-ai.log) 4,924 项通过，均 0 失败。各跳过 macOS 路径拼写与活动 WAL 迁移的旧库删除分支，Windows 已验证后者的保留旧库路径。 |
| Windows Debug 原生冒烟 | [标准版](../artifacts/acceptance/rc-review-099/lit-win-standard-smoke/checks.json) 62 项、[AI 版](../artifacts/acceptance/rc-review-099/lit-win-ai-smoke/checks.json) 65 项全部通过。 |
| Windows Debug 评分专项 | [标准版](../artifacts/acceptance/rc-review-099/final-win-standard-rating/rating-checks.json)与 [AI 版](../artifacts/acceptance/rc-review-099/final-win-ai-rating/rating-checks.json)各 3 项通过。 |
| Windows Debug 色彩专项 | [标准版](../artifacts/acceptance/rc-review-099/final-win-standard-color/color-checks.json)与 [AI 版](../artifacts/acceptance/rc-review-099/final-win-ai-color/color-checks.json)各 26 项通过，各有 1 项物理显示验证范围说明。 |
| Android Debug Compile | [标准版](../artifacts/acceptance/rc-review-099/final-android-standard.log)和 [AI 版](../artifacts/acceptance/rc-review-099/final-android-ai.log)均 0 警告、0 错误。本机没有连接设备。 |
| 文案生成校验 | 中英文 548 条令牌和 62 份受护文件通过 `python Tools/generate-strings.py --check`。 |

**屏幕取色条件**。Windows 标题栏使用合成材质，冒烟检查从实际屏幕取色。显示器关闭时，[标准版](../artifacts/acceptance/rc-review-099/final-win-standard-smoke/checks.json)与 [AI 版](../artifacts/acceptance/rc-review-099/final-win-ai-smoke/checks.json)在灰度 0 样本读到 `#000000`。保持构建和阈值不变，测试窗口出现后用一次零位移鼠标事件唤醒显示器，[确认屏幕开启](../artifacts/acceptance/rc-review-099/lit-sampling.log)后两版均通过。未修改系统电源方案。

**标准版 Release 性能复测**。沿用[首轮基准程序](../artifacts/acceptance/remediation-099/perf-bench/Program.cs)，[最终结果](../artifacts/acceptance/rc-review-099/final-perf.log)中 3 万条合成记录全量投影的 7 次中位数为 20.17 ms、当前线程分配 19.82 MiB，筛选 4–5 星为 23.93 ms、19.13 MiB。用同一 JPEG 的 1,000 份副本重开目录并完成全部 EXIF 加载耗时 432.1 ms，进程累计分配 384.0 MiB。累计分配量不能当作常驻内存。完整重读仍有优化空间，真实混合图库和慢介质需另测。

### 第二轮集成证据

证据目录为 `artifacts/acceptance/remediation-099-r2/`。全部使用隔离目录与 `Fixtures/` 只读输入或隔离副本。

| 验证项 | 命令 / 路径 | 实测结果 |
|---|---|---|
| Standard Release `CoreContractCheck` | `dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=standard`（[日志](../artifacts/acceptance/remediation-099-r2/core-contract-standard.log)） | **4826 PASS / 2 SKIP / 0 FAIL**（较 R1 新增 390 项，较基线 3931 新增 895 项） |
| AI Release `CoreContractCheck` | `dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=ai`（[日志](../artifacts/acceptance/remediation-099-r2/core-contract-ai.log)） | **4907 PASS / 2 SKIP / 0 FAIL**（较 R1 新增 416 项，较基线 3967 新增 940 项） |
| Windows Standard 原生冒烟 | `artifacts/acceptance/remediation-099-r2/win-std-smoke/checks.json` | **62 PASS / 0 FAIL** |
| Windows Standard 色彩专项 | `artifacts/acceptance/remediation-099-r2/win-std-color/color-checks.json` | **26 PASS / 0 FAIL**（另 1 项物理显示边界） |
| Windows AI 原生冒烟 | `artifacts/acceptance/remediation-099-r2/win-ai-smoke/checks.json` | **65 PASS / 0 FAIL** |
| Windows AI 色彩专项 | `artifacts/acceptance/remediation-099-r2/win-ai-color/color-checks.json` | **26 PASS / 0 FAIL**（另 1 项物理显示边界） |
| Android Debug 编译（Standard / AI） | `dotnet msbuild PhotoViewer.Android/PhotoViewer.Android.csproj -restore -t:Compile -v:m -p:Configuration=Debug -p:PhotoViewerEdition=standard\|ai`（[standard](../artifacts/acceptance/remediation-099-r2/android-compile-standard.log) / [ai](../artifacts/acceptance/remediation-099-r2/android-compile-ai.log)） | **双版均 0 警告 0 错误** |

R2 新增的重点确定性回归（全部包含在上述双版 `CoreContractCheck` 实测中）：
- **受控并发评分与修订一致（无 `Task.Delay` 猜测）**：旧请求人为延迟被 `Superseded` 不覆盖新请求；`3→4→5` 突发与前笔写完到解除闸之间排队连续 `Applied` 不误拒；检查与 `PrepareAsync` 之间外部替换被拒且不作为新基线；提交与写后校验之间外部修改被捕获不标自写；失败先失效再重载恢复后重试 `Applied`；热缓存 `PhotoLoadSession.DisplayedRevision`（`ObservedContentRevision == null`）与快速打开阶段一防误写；`library.db` 与 `features.db` 同步单调顺序验证。
- **侧车来源与不透明父目录**：不透明 ID 目录已知直接父目录传递成功写回双来源，独立不透明 URI 不猜树根；目录 `AccessDenied`/`AccessRevoked` 写盘拒写、严格读抛出、宽松读报 `Unreadable` 不静默漏源；目录枚举 `Unsupported` 读盘兼容 `.XMP`/`.Xmp`、写盘保守拒写零修改。
- **有界代际追踪、O(1) 分析失效与无 EXIF 刷新计数**：5×500 冷路径不污染 `_storageEpochs` 且零无效广播，热缓存/活动会话/在途解码/含 `#` 即时分析项失效并安全回收归零、晚到旧代际不回填；10 张无 EXIF 文件带有效 `RatingSidecarIndex` 刷新时父目录 `GetItemsAsync`/`FindFileAsync` 计数均为 `0`。
- **特征库并发清库与危险路径**：长读事务保持 WAL 读标记期间 `DeleteDatabaseAsync()` 事务清空成功（`checkpoint busy` 安全处理不删主库与侧文件、读者快照不损坏、新连接见 0 行、`library.db`/`io_cache.db` 未动），读者关闭后再次清库完成物理回收；拒绝 `library.db`/`io_cache.db`/`-wal`/`-shm`/`-journal`/目录/空路径。
- **显式原子新建能力**：`Unknown`、仅声明 `CreateChild+AtomicReplace` 及 `Unsupported` 目录在 `IFolderRef.CreateFileWithContentAsync` 默认实现、`RatingSyncPlanner`、`RatingSyncExecutor` 均被拒绝且零空文件/零 `CreateFileAsync` 调用。
- **`ARCH-07` 双输出端脱敏与诊断模式**：含真实格式化 Windows/Unix/`content://` 路径及多层含路径内层异常的日志，在文件与平台双输出端均零客户名/路径泄露且保留级别、类别、阶段、安全数值与 `StorageException(ObjectGone)`/`IOException`/`FileNotFoundException` 类型码；显式诊断模式完整保留明细。

### 首轮专项证据

证据目录：`artifacts/acceptance/remediation-099/`。
- Windows Release 压测命中率（`ab` 20 翻）：`cacheHitRate = 0.950`（基线 `0.000`）、`texHitRate = 0.900`、`p50Ms = 2.3`、`timeouts = 0`。
- 列表投影与千张重开基准（Standard Release）：`Project` 中位耗时/分配 1k `1.27ms / 0.67MiB`、10k `18.96ms / 6.61MiB`、30k `38.71ms / 19.82MiB`（分配降 ~76%）；千张重开 `444.1ms / 384.4MiB`。
- `ColorTestTool`（Release）：`68 PASS / 0 FAIL`；`HeifFastDecodeTest`（Release）：`selftest` / `e2e` / `smoke` / `read` 4 套件全部 PASS。

## 未闭环、未验项与保留待验范围

- **发布前复核**。独占 Windows 桌面重跑双版原生冒烟。Apple 裁剪发布构建核对 ReactiveUI 订阅，Mac AI 版以多批次采样确认内存稳态。HEIF 内嵌小图需使用带 `thmb` 的实拍样本。
- **无本机运行/真机条件的未验项（明确未验）**：
  - **macOS / iOS / iPadOS**。Mac 当前卷不区分大小写，大小写敏感卷、外置盘、跨屏和多进程长事务仍需专项验证。iOS 与 iPadOS 仍需真机验证 Files 和第三方文件提供器的实际授权、后台执行时间耗尽、内存压力终止及恢复。
  - **Android 真机/模拟器**：本机无连接设备，仅完成双版 `Compile` 与共享层行为镜像回归；同进程 Activity 销毁重进（同 PID）、真实 SAF Provider（含不透明 documentId 已知父目录、大小写敏感卷、访问撤权与非原子新建拒绝）、慢介质、息屏退后台与低内存真机仍待实体机签收。
  - **Windows 真多屏/HDR/ACM 切换与硬件设备恢复**：需物理显示器与系统配置实测。
- **按口径保留的有证据待验项（未擅自改算法、UI 或阈值）**：
  - 多品牌独立实拍 RAW 样本矩阵（NEF/CR2/CR3/DNG/RAF/ORF/RW2）与低预算 RAW 首帧/正式图策略取舍；
  - HDR（PQ/HLG）支持评估（当前保持明确拒绝，不做隐式 tone map）；
  - 抖动判断算法（独立盲测集评估后再决定是否换算法）；
  - 跨端 DINO 模型导出数值一致性比对与重训；
  - 十万级大库相似检索索引改造；
  - 真实断电、操作系统强杀与多软件并发写回长稳测试。
- **产品范围**。`FeatureExposurePolicy.IsRatingDatabaseAvailable` 保持 `false`，矩阵同步入口保持关闭。验收使用隔离数据，未改动训练仓库、用户照片或配置。
