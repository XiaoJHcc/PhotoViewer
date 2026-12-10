# 后台架构现状审计、跨系统耦合与分阶段清理路线图

> **文档定位**：本文属于 `Plans/` 任务与重构待办层，基于 **2026-12-10** 代码基线（`HEAD 0d5c1ff`，累计 690 commits）对后台架构开展现状审计、跨边界耦合诊断、高风险并发与正确性缺陷盘点、年久失修欠账测绘、历史计划漂移核对，并给出分阶段清理路线图。  
> **与 `Design/backend/` 的分工**：`Design/backend/` 维护纯净的长期目标架构与后台行为契约（`ARCH-*`、`DATA-*`、`STOR-*`、`AI-*`、`EXIF-*`、`CONF-*`、`APP-*`、`DEC-*`）；本文只记录现行实现相对目标契约的差距与清理待办，不在 `Design/` 中堆砌任务补丁或现状抱怨。

---

## 1. 总体架构评估（已现代化 vs 跨边界顽疾）

### 1.1 已现代化的纵深子系统（各自边界内质量良好）

在多轮重构之后，共享层 `PhotoViewer/Core/` 内部已建成一批边界清晰、契约严谨、并发可控的纵深子系统：

| 子系统 | 代表类型与路径 | 现状评价 |
|---|---|---|
| **存储抽象与租约** | `Core/Storage/`（身份、能力、画像、修订、头部缓冲、租约） | 统一封装多端存储差异、只读/可写能力探查与文件头/流租约，边界干净。 |
| **照片身份识别** | `Core/Identity/`（L1–L3 确定性探针与匹配） | 零启发式匹配流水线已成型，分层契约明确（仅存在个别逆向调用污染，见第 2 章）。 |
| **EXIF / 星级写入链路** | `Core/Exif/`（格式只读适配器、`XmpRatingSpanLocator`、`RatingService`） | 预检 → 最小区间结构化写入 → 写后双校验与补偿回滚闭环完整。 |
| **星级同步引擎** | `Core/Rating/Sync/`（只读工作区 + 纯函数规划器 + 精准执行器） | 规划与执行解耦良好，可独立推理与测试。 |
| **设置持久化与分发** | `Core/Settings/`（不可变 `AppSettings`、`SettingsRepository`、`SettingsPresentationChanged`） | 单写者串行落盘、损坏备份与展示参数正向白名单已落地（存在编解码硬编码与线程上下文瑕疵，见第 3 章）。 |
| **图像解码与色彩管线** | `Core/Image/` + `Core/Color/`（`DecodedImage` 租约、`ImageBufferPool`、`PhotoLoadSession` 代际闸、`DecodeScheduler`、`FastHeifDecoder`、`HeifContainer`、`YuvImageConverter`、`ColorEngine` + F16 纯数值重采样） | 核心解码、池化复用、优先级调度与色彩重采样底座扎实；主要债集中在门面类膨胀与外部逆向耦合。 |
| **内存治理状态机** | `Core/Memory/MemoryGovernor.cs` | 四级迟滞状态机 + CAS 准入机制明确，能有效抑制移动端与桌面端 OOM。 |
| **AI 索引与分析展示** | `Core/AI/`（`FolderFeatureIndexer` 有界流水线、`AnalysisPresenter`） | 有界并行生产流水线与诊断/分析展示模型结构清晰。 |

### 1.2 四大结构性顽疾

尽管纵深子系统各自质量较高，但**系统间边界、组合根与工程卫生**存在四类长期累积的结构性顽疾：

1. **层级倒置与循环依赖网**：存在 4 处 `Core → ViewModels` 逆向引用、11 个 2 节点模块环、288 个 ≤4 节点短环；`Core/Exif` 中 29/30 个文件占用根命名空间 `PhotoViewer.Core`，使全 `Core.*` 对 Exif 隐式无隔离；`ImageFile` 与 `PhotoGroup` 等领域实体错放在 `Core/Image`，演变为拉扯 `Exif`/`Settings`/`AI`/`ViewModels` 的引力黑洞。
2. **进程级静态服务定位器与未声明的单窗口前提**：共享层散布 12 个静态注入槽与 15+ 静态可变容器，启动注入顺序仅靠注释约束，缺失注入时失败模式不一（抛异常 / 静默退化 / 空引用）；单列表视图模型甚至可直接关停全局解码调度器（`DecodeScheduler.Shutdown()`），阻断多窗口或独立测试沙盒演进。
3. **年久失修与半接线欠账**：`BitmapLoader`（1,927 行）、`MainViewModel`（1,441 行）、`FolderViewModel`（1,301 行）持续通过打补丁方式膨胀；`io_cache.db` 与 `MaterializedFileCache` 等基础设施处于空转/未接线状态；`features.db` 存在并发超时缺失与双版目录碰撞；Standard 版在编译期剥离特征索引器后导致 CV 抖动徽标数据断链。
4. **文档断层与计划快照漂移**：`Plans/` 目录下 60 余份历史计划文档（覆盖多轮桌面/移动重构）沉淀了大量已被推翻的旧红线与参数口径，此前缺乏长期权威的后台规范，极易误导后续排障与新功能接线。

---

## 2. 已核实的跨层倒置与循环依赖清单（对照 `ARCH-01`）

### A. Core → ViewModels 逆向依赖（4 个文件）

| 源文件与精确行号 | 逆向引用的 ViewModel 类型 | 耦合性质与违背契约 |
|---|---|---|
| [BitmapPrefetcher.cs](../PhotoViewer/Core/Image/BitmapPrefetcher.cs) (`L10-12, L32-34, L164`) | `MainViewModel`、`ThumbnailListViewModel`、`SettingsViewModel` | Core 预取引擎直接订阅并读取上层 VM 状态（违背 `ARCH-01`：Core 禁止依赖 ViewModels）。 |
| [NativeWindowPresenter.cs](../PhotoViewer/Core/Platform/NativeWindowPresenter.cs) (`L2-3, L17, L23, L30, L58, L64, L70`) | `SettingsViewModel`、`ToolsViewModel` | 平台窗口展示端口接口直接以 VM 具体类型作为方法签名参数。 |
| [NativeSettingsPresenter.cs](../PhotoViewer/Core/Settings/NativeSettingsPresenter.cs) (`L2, L17, L42`) | `SettingsViewModel` | 原生设置唤起静态门面直接接收 live `SettingsViewModel`。 |
| [NativeSettingsSession.cs](../PhotoViewer/Core/Settings/NativeSettingsSession.cs) (`L4, L11, L15, L18, L26`) | `SettingsViewModel` | 原生设置会话直接持有源 VM 并自行 `new SettingsViewModel(_session)` 构造工作副本。 |

### B. 底层 Core 逆向、错层与模块间循环依赖

| 涉及模块 / 文件 | 精确代码证据 | 结构问题与环规模（对照 `ARCH-01`） |
|---|---|---|
| **`Core/Exif` 根命名空间污染** | `PhotoViewer/Core/Exif/` 下 30 个 `.cs` 文件中 29 个声明 `namespace PhotoViewer.Core;`（仅 `ExifDisplayConverters.cs` 使用 `PhotoViewer.Core.Exif`） | 使 `Core.*` 下所有命名空间无需 `using` 即可直接耦合 Exif 类型，掩盖真实依赖方向。 |
| **领域实体错置（`Core/Image` 引力黑洞）** | [ImageFile.cs](../PhotoViewer/Core/Image/ImageFile.cs)、[PhotoGroupMap.cs](../PhotoViewer/Core/Image/PhotoGroupMap.cs)（`L4` 引入 `RatingDatabaseWriteMode`） | 实为 B2 领域实体却置于图像管线层 `Core/Image`，造成 `Core/Exif`（`RatingService`）↔ `Core/Image` 双向依赖（69/11），并迫使 `Core/Image` 直接依赖 `Core/Settings`（`RatingDatabaseWriteMode`）。 |
| **基础设施反向依赖 `Core/Settings`** | `Core/Database/`（三库路径解析）与 [MemoryGovernor.cs](../PhotoViewer/Core/Memory/MemoryGovernor.cs) (`L127`) 调用 `SettingsPathHelper.GetDefaultPath("PhotoViewer")` | 底层存储与内存治理反向依赖设置模块的路径辅助类，而非由 B0 路径底座统一提供应用数据目录。 |
| **`Core/Memory` ↔ `Core/Image` 双向环** | [MemoryGovernor.cs](../PhotoViewer/Core/Memory/MemoryGovernor.cs) 与 `Core/Image` 中 `DecodePriority`（×6）、`BatchAnalysisContext`（×3）互引用 | 形成 81/9 规模双向环，内存仲裁器与图像调度语义紧耦合。 |
| **`Core/Database` ↔ `Core/Identity` 双向环** | `PhotoLibraryDatabase` ↔ [PhotoIdentityProbe.cs](../PhotoViewer/Core/Identity/PhotoIdentityProbe.cs) (`L50` 反向调用 `PhotoFingerprint.Compute`) | 形成 53/1 双向环，身份探针本应作为底层纯输入被数据库消费，却反向依赖库指纹定义。 |
| **`Core/Color` ↔ `Core/Image` 双向环** | `ColorEngine` ↔ `SkiaImageCodec` / `DecodedImage` | 形成 58/51 双向环，纯像素色彩转换与图像编码/缓冲对象互相绑定。 |
| **`Core/Image` ↔ `Core/AI` 双向环** | [BitmapPrefetcher.cs](../PhotoViewer/Core/Image/BitmapPrefetcher.cs) ↔ `AnalysisResultCache` / `AnalysisDataReader` / `ShakeFlagService` / `AnalysisComputer` | 形成 139/5 重度双向环，图像预取器直接介入 AI 分析结果消费与预计算调度。 |

### C. ViewModels 内部互依与越权控制

| 涉及文件与位置 | 精确行为 | 问题本质 |
|---|---|---|
| [MainViewModel.cs](../PhotoViewer/ViewModels/Main/MainViewModel.cs) ↔ [FolderViewModel.cs](../PhotoViewer/ViewModels/Main/FolderViewModel.cs) / `ToolsViewModel` | 主窗口 VM 与子 VM 互相持有引用并直接双向调用方法/读属性 | 缺乏事件/命令解耦或单一协调者边界，局部变更易引起全图联动。 |
| [ThumbnailListViewModel.cs](../PhotoViewer/ViewModels/Main/File/ThumbnailListViewModel.cs) (`L560-563`) | `StopThumbnailLoading()` 直接调用 `DecodeScheduler.Shutdown()` | 局部列表控件 VM 越权关闭进程级全局解码调度器，直接破坏多窗口与会话隔离假设。 |

---

## 3. 高风险正确性、并发与边界缺陷（P0 / P1）

| 优先级 | 违背规范 ID | 问题域与精确代码证据 | 风险与影响 |
|---|---|---|---|
| **P0** | `DATA-03`<br>`DATA-04`<br>`DATA-07`<br>`ARCH-06` | **`features.db` 并发缺陷、删库幽灵回写与双版目录碰撞**<br>1. [PhotoDatabase.cs](../PhotoViewer/Core/Database/PhotoDatabase.cs) (`L535, L540-544`) 连接字符串与连接级 PRAGMA 缺失 `busy_timeout=5000`（`library.db` 与 `io_cache.db` 均已配置）。<br>2. [SettingsPathHelper.cs](../PhotoViewer/Core/Settings/SettingsPathHelper.cs) (`L5-29`) 硬编码应用目录字面量 `"PhotoViewer"`；Windows 解包版与未沙盒化的 macOS 中 Standard 与 AI 共写同一路径下的 `features.db`，而单实例互斥键按版本隔离。<br>3. `PhotoDatabase.DeleteDatabaseAsync` ([PhotoDatabase.cs:96-115](../PhotoViewer/Core/Database/PhotoDatabase.cs)) 仅在 `_initLock` 内清连接池并删文件重建，与在途 `FolderFeatureIndexer`、即发即忘的 [DinoFeatureCache.cs:192-203](../PhotoViewer/Core/AI/DinoFeatureCache.cs)（CLS 写入）及 [MainViewModel.cs:865,902,982](../PhotoViewer/ViewModels/Main/MainViewModel.cs)（`_ = SyncRatingToDatabaseAsync(...)`）之间无共享写门与取消闸。<br>4. [SettingsViewModel.AI.cs:161,163-177](../PhotoViewer/ViewModels/Settings/SettingsViewModel.AI.cs) 中 `ClearFeatureDatabaseConfirmedAsync` 在 Standard 版仍编译为 `public`，仅靠 UI 隐藏入口，Core 层无 edition 守卫。 | 高并发读写 `features.db` 极易触发 `SQLITE_BUSY`；双版同开互相争抢同一 SQLite 文件锁；用户执行清库期间/之后，在途异步写入可能将旧数据重新写入新建空库或回填内存缓存（幽灵回写）。 |
| **P0** | `DATA-05`<br>`STOR-07`<br>`STOR-08` | **空转 / 未接线基础设施**<br>1. [IoMetadataCacheDatabase.cs](../PhotoViewer/Core/Database/IoMetadataCacheDatabase.cs) 的 `WriteAsync` (`L103`) 与 `ReadAsync` (`L81`) 在生产路径零调用；唯一生产引用为 [RatingSyncExecutor.cs:398](../PhotoViewer/Core/Rating/Sync/RatingSyncExecutor.cs) 调用 `InvalidateStorageAsync`，每次星级同步都会白白初始化空 `io_cache.db` 并执行 `DELETE`。<br>2. `MaterializedFileCache` / `IFileMaterializer` 生产引用为 0。<br>3. `IPrefetchedMetadataProvider` 与 `IEmbeddedThumbnailProvider` 仅存在消费端接线，无实际生产提供方。 | 与 `OPEN-08` 宣称的 I/O 元数据加速层口径严重不符；持续在磁盘生成并操作无实际读取收益的空数据库；接口空悬增加维护困惑。 |
| **P0** | `AI-06`<br>`ARCH-05` | **Standard 版 CV 抖动徽标数据断链**<br>1. [PhotoViewer.csproj:35](../PhotoViewer/PhotoViewer.csproj) 在 `PhotoViewerEdition == standard` 时 `<Compile Remove="Core/AI/FolderFeatureIndexer.cs" />`。<br>2. [CvDiagnosticPresenter.cs:12](../PhotoViewer/Core/AI/CvDiagnosticPresenter.cs) 明确不落库；[PhotoDatabase.cs:273](../PhotoViewer/Core/Database/PhotoDatabase.cs) 的 `WriteCvGridAsync` 为零调用死方法；而 `ShakeFlagService` 只从 `features.db` 读取 `cv_grid`。 | Standard 版自身无法向 `features.db` 写入 `cv_grid`；在移动端独立沙盒或未运行过 AI 版桌面端的环境中，胶片栏/主图抖动徽标永久无数据。 |
| **P1** | `EXIF-04`<br>`EXIF-05` | **星级写路径策略快照滞后与 Sidecar 索引竞态**<br>1. [PhotoGroupMap.cs:33-34](../PhotoViewer/Core/Image/PhotoGroupMap.cs) 在构造 `PhotoGroup` 时快照 `EnableRatingDatabase` 与 `RatingDatabaseWriteMode`，[MainViewModel.cs:762-764](../PhotoViewer/ViewModels/Main/MainViewModel.cs) 的 `GetRatingGroup` 直接返回 `file.Group`，依赖列表重投影隐式刷新。<br>2. `RatingSidecarIndex` 仅支持 `Add`/`Find` 而不支持单条目失效或更新；新建 `.xmp` sidecar 后，[FolderLoadSession.cs:281](../PhotoViewer/ViewModels/Main/FolderLoadSession.cs) 中仍在运行的后台元数据首读会持旧索引与 `RefreshAfterRatingSyncAsync` 发生竞态。 | 设置切换或同步后存在短暂读取到过时写入策略快照的窗口；后台首读在并发新建 sidecar 时可能用旧快照覆盖最新星级状态。 |
| **P1** | `AI-04` | **`DinoFeatureCache` 共享单飞取消污染与双输入口径**<br>1. [DinoFeatureCache.cs:52-54](../PhotoViewer/Core/AI/DinoFeatureCache.cs) 使用 `Lazy<Task<float[]?>>` 在首次进入时捕获首个调用方的 `CancellationToken`。<br>2. 批量索引路径走 `BitmapLoader.AcquireAnalysisThumbnailAsync(file, 560)`，而单张懒加载走 `ThumbnailService.GetThumbnailAsync(file, 560)`，两条 560 短边获取路径缺乏统一的数值/缩放契约校验。 | 首个调用方取消任务时，会导致 `_inflight` 中共享同一 `Lazy` 的其余并发等待方无辜连带取消；两条取图链路在色彩/插值/朝向细节上存在静默漂移风险。 |
| **P1** | `CONF-01`<br>`CONF-02` | **设置编解码隐式开关覆写与事件线程脱离**<br>1. [SettingsDocumentCodec.cs:167](../PhotoViewer/Core/Settings/SettingsDocumentCodec.cs) 在反序列化时硬编码 `EnableRatingDatabase = false`（而序列化 `L441` 正常写出 `settings.EnableRatingDatabase`），与 `SETTINGS-09`、`TOOLS-07` 口径矛盾。<br>2. [SettingsRepository.cs:212,266](../PhotoViewer/Core/Settings/SettingsRepository.cs) 在 `await ...ConfigureAwait(false)` 之后直接触发 `StateChanged`，导致回调落在线程池线程。 | 即使用户或配置曾开启星级数据库，重启加载也会被静默重置为 `false`；订阅 `StateChanged` 的上层对象若未显式切回 UI 线程，易产生跨线程访问异常。 |
| **P1** | `APP-06`<br>`DEC-04`<br>`DEC-07` | **前后台活跃闸割裂、废弃开关残留、缩放语义混用与进程级错误竞态**<br>1. `BitmapPrefetcher.SetApplicationActive` 与 `BatchAnalysisContext.SetApplicationActive` 为两套独立静态开关：Android 双调、iOS 只调后者、桌面端均未调用。<br>2. [BitmapLoader.cs:200](../PhotoViewer/Core/Image/BitmapLoader.cs) 的 `IgnoreAlpha` 在四端注入编码策略后对生产主路径实际无效果，且变更该标志不会触发缓存失效。<br>3. [ThumbnailService.cs:374](../PhotoViewer/Core/Image/ThumbnailService.cs) 仍将目标短边 `120` 传给 `HeifLoader.DecodeAsync(file, target)`（该参数实际按长边口径解码）。<br>4. `HeifLoader.LastDecodeError` 为进程级 `volatile string?`，多线程并发解码时会互相覆盖错误上下文。 | 移动端前后台节流行为不一致；HEIF 宽幅/竖幅缩略图在 120 口径下尺寸偏小导致二次模糊或重采样浪费；保留无实际效用的开关与全局错误字段增加排查误导。 |

---

## 4. 年久失修 / 尚未重构的后台系统盘点（欠账地图）

基于 2026-12-10 代码基线（全仓 690 commits）按模块演化频率、职责纯度与工程卫生进行盘点：

### 4.1 高 Churn 上帝类（持续打补丁、缺乏结构拆解）

| 文件路径 | 规模与提交热度 | 职责堆积现状 | 建议拆解方向 |
|---|---|---|---|
| [BitmapLoader.cs](../PhotoViewer/Core/Image/BitmapLoader.cs) | 1,927 行 / 91 成员 / 32 commits | 混杂 LRU 存储、在途去重、跨档复用、淘汰排名、视口目标框、容量推导、分析取图、旧回退路径与废弃 `IgnoreAlpha`。 | 拆分为：`BitmapCacheStore`（缓存存储）、`BitmapEvictionPolicy`（容量与淘汰）、`InflightDecodeCoordinator`（在途去重）、`AnalysisImageFacade`（分析取图门面）。 |
| [MainViewModel.cs](../PhotoViewer/ViewModels/Main/MainViewModel.cs) | 1,441 行 / 35 commits（`#region Rating` 占 `L757-1440` 共 684 行） | 兼任应用组合根、导航控制、全组星级写回与 `library.db` 回填状态机、特征库即发即忘同步及 UI 通知。 | 将星级写回、串行闸门与 `library.db` 同步抽离为 B2 `PhotoRatingCoordinator`，使 `MainViewModel` 退回界面编排壳。 |
| [FolderViewModel.cs](../PhotoViewer/ViewModels/Main/FolderViewModel.cs) | 1,301 行 / 25 commits | 混杂加载会话生命期、目录权限/文件健康探活、错误/空态投影及 5 个对外事件。 | 拆出独立的目录可用性探活器与状态投影器，消除与 `MainViewModel` 的双向硬引用。 |
| [ImageFile.cs](../PhotoViewer/Core/Image/ImageFile.cs) | 839 行 / 23 commits | 堆叠存储句柄、EXIF 缓存、多来源星级、sidecar 索引、抖动标记与分组反向引用。 | 明确其 B2 领域实体定位，迁出 `Core/Image`，收窄可变状态与跨层辅助方法。 |
| [SimilarityPanelViewModel.cs](../PhotoViewer/ViewModels/Main/File/SimilarityPanelViewModel.cs) & [ThumbnailListViewModel.cs](../PhotoViewer/ViewModels/Main/File/ThumbnailListViewModel.cs) | 762 行 / 25 commits；604 行 | 前者承担批量特征索引创建与抖动列表刷新触发；后者越权调用 `DecodeScheduler.Shutdown()`。 | 将批量索引编排下沉至 AI 会话服务；缩略图列表只管理自身会话取消令牌，禁止关闭全局调度器。 |
| [ThumbnailService.cs](../PhotoViewer/Core/Image/ThumbnailService.cs) & [BitmapPrefetcher.cs](../PhotoViewer/Core/Image/BitmapPrefetcher.cs) | 750 行 / 18 commits；663 行 / 17 commits | 前者保留短边/长边口径混用（`L374`）及 `OutputPreRotated` 过时注释；后者直接耦合 3 个 VM 并跨越到 `Core/AI`。 | 统一 `HeifLoader` 尺寸口径并清理过期注释；通过窄状态端口接口剥离 `BitmapPrefetcher` 对 VM 与 AI 的直接依赖。 |

### 4.2 长期未动或无主模块

- **`Core/AI/CvHeatmap.cs`**（558 行）：2026-05 之后约 7 个月未再维护，需核查其与 `CvDiagnosticPresenter` / 现行 CV 网格规范的契合度，决定归档或纳入回归覆盖。
- **`Core/Input/`**（2 个文件，共 379 行）：无独立演进计划，快捷键解析、配置与平台映射分散在 `Core/Input`、`PhotoViewer.Shared`、`Core/Settings` 与四端头工程四处，边界不清。
- **`PhotoViewer.Heif/`**：目前仅剩 `LibHeifColorDecoder.cs` 1 个文件，却与 `PhotoViewer/Core/Image/Heif/` 共享同一 C# 命名空间，物理分包与逻辑归属不匹配。
- **`PhotoViewer/StressFlipDriver.cs`**（537 行）：内含 11 个可变静态字段，当前无条件编译进四端正式发布程序集，缺少条件编译隔离。

### 4.3 工程卫生历史欠账

- **命名空间失真**：`Core/Exif/` 下 29/30 个文件占用根命名空间 `PhotoViewer.Core`。
- **日志基础设施缺失**：共享工程 `PhotoViewer/` 内即存在 147 处 `Console.Write*` 调用（分布在 32 个文件中；若计入共享源与原生壳分布更广），缺乏统一的结构化日志接口与级别控制。
- **条件编译散布**：`#if PHOTOVIEWER_DINO` 出现 29 次、散布于 9 个非 AI 文件中，尚未收口为运行时版别能力接口（`IEditionCapabilities` / 策略对象）。
- **构建默认版别隐式化**：[PhotoViewer.csproj:8](../PhotoViewer/PhotoViewer.csproj) 默认 `<PhotoViewerEdition Condition="'$(PhotoViewerEdition)' == ''">ai</PhotoViewerEdition>`，未要求调用方显式指定版别，易造成无意间按 AI 版验证 Standard 行为。
- **退役框架遗留命名**：[DinoModelResources.cs:13](../PhotoViewer/Core/AI/DinoModelResources.cs) 及各平台资源提供者仍沿用 Avalonia 时代的 `"avares://PhotoViewer/Assets/Models/..."` URI 前缀。
- **过期兼容接口残留**：四端 `IPresentationImageDecoder` 仍保留旧 `int? maxLongEdge` 兼容签名；`BitmapLoader.ProxyTargetLongEdge`（[BitmapLoader.cs:636](../PhotoViewer/Core/Image/BitmapLoader.cs)）仍被 [SettingsViewModel.BitmapCache.cs:249](../PhotoViewer/ViewModels/Settings/SettingsViewModel.BitmapCache.cs) 读取。

---

## 5. 历史计划文档与现行代码的口径漂移台账

以下核对结果标明早期 `Plans/*.md` 中已被现行代码与正式规范推翻或修改的结论，后续排查与排期应以现行代码及正式规范为准，避免按过期计划返工：

| 主题 | 历史计划中的旧口径 | 现行代码 / 正式规范实际口径 |
|---|---|---|
| **Windows 展示编码** | 旧 `windows-performance-memory-plan-1/2` 记载“恒定 F16 管线” | `WindowsPresentationEncodingPolicy` 默认使用 `Rgba8`，仅在 10bit 广色域、复杂 ICC 或带透明通道的非 JPEG 图像时升级为 `F16`。 |
| **代理缩放倍率** | 旧三端 `*-performance-memory-plan-1` 写 `×2`，`native-rebuild-master-plan-1` 写 `1.5×` | 现行统一为 `1.0×` `FitExact`（锚定 `Design/tokens.json`）。 |
| **Full 预取与停留预热** | 旧 `apple-performance-memory-plan-1/2`、`android-performance-memory-plan-1` 约定 `ShouldPrefetchFull` / `PrefetchFullNeighbors` 与 600ms 停留预热 | 现行四端已全面取消 Full 原图预载，仅保留贴合视口档的预取策略。 |
| **内存恢复观察期** | 旧 `apple-decode-optimization-plan-2` 写 `30s` 冷却观察期 | 现行 `MemoryGovernor` 恢复观察期为 `5s`。 |
| **Windows RAW 解码引擎** | 旧 `color-managed-native-rendering-plan-1` ADR 曾否决 WIC、主张 `Sdcb.LibRaw` | 现行 `WindowsRawDecoder` 直接采用系统 WIC 管线。 |
| **GPU 最近纹理保留份数** | 旧三端 `*-performance-memory-plan-1` 记载保留 `2` 份 | 现行四端 GPU 纹理最近保留池统一为 `7` 份。 |
| **RAW / PNG 星级写入策略** | 旧 `core-legacy-rebuild-plan-1` 记载 RAW 优先写 `.xmp` sidecar、支持 PNG 写入 | 已被 `Design/spec/rating.md`（`RATING-01/02/06`）取代：RAW 默认内嵌写回（已有同名 sidecar 才同步写），PNG 写入明确返回 `Unsupported`。 |
| **AI 数据库与 UI 框架** | 旧 `dinov3-photo-ranking-plan-2-3/2-4` 提及单库 `photos.db`、`.axaml` 视图及 CV 共享普通 LRU | 现行拆分为 `features.db` + `library.db` + `io_cache.db` 三库；Avalonia 已全面退役；CV 取图走专用 `AcquireAnalysisImageAsync`（不污染展示 LRU）。 |
| **星级数据库与星级同步入口** | `Design/spec/settings.md` (`SETTINGS-09`)、`tools.md` (`TOOLS-01/02/07`) 与 `ViewModels/Tools/AGENTS.md` 仍将其列为标准入口 | `storage-identity-rating-sync-plan.md` §7 决定暂缓，且 `SettingsDocumentCodec.cs:167` 在加载时强行置 `EnableRatingDatabase = false` 对用户隐藏。 |

---

## 6. 分阶段重构清理路线图与待作者拍板事项

### 6.1 分阶段清理路线图

#### Phase A：P0 数据安全与止血（改动面小、收益直接）
1. **修补 `features.db` 并发与清库竞态**：在 `PhotoDatabase.OpenConnectionInternal()` 连接配置补齐 `busy_timeout=5000`；为 `DeleteDatabaseAsync` 引入与 `FolderFeatureIndexer`、`DinoFeatureCache`、`SyncRatingToDatabaseAsync` 共享的写门与代数取消门，杜绝删库后幽灵回写。
2. **收口 Standard 版清库后端守卫**：在 `SettingsViewModel.AI.cs` 与底层库清理入口增加 edition 守卫（或编译/运行时显式拒绝），不依赖 UI 隐藏作为唯一安全边界。
3. **修复 `DinoFeatureCache` 取消污染**：使共享 `Lazy` 内部解耦首个调用方的 `CancellationToken`（或按等待者独立取消语义实现单飞），确保单个调用方取消不波及同指纹并发等待者。
4. **统一应用前后台活跃闸**：将 `BitmapPrefetcher.SetApplicationActive` 与 `BatchAnalysisContext.SetApplicationActive` 收口为统一的应用生命周期信号，补齐桌面端与 iOS/Android 一致接线。
5. **止损空转 I/O 与无效代码**：停止 `RatingSyncExecutor` 在无生产读写时无条件调用 `IoMetadataCacheDatabase.InvalidateStorageAsync` 建空库（或视拍板决定补齐读写）；移除零调用死方法 `PhotoDatabase.WriteCvGridAsync` 及生产无效的 `BitmapLoader.IgnoreAlpha`；修正 `ThumbnailService.cs:374` 向 `HeifLoader.DecodeAsync` 传入 `120` 时的长/短边语义对齐，并消除 `HeifLoader.LastDecodeError` 静态竞态字段。

#### Phase B：破除 `Core → ViewModels` 逆向依赖与命名空间归位
1. **引入窄端口接口隔离 VM**：为 `BitmapPrefetcher`、`NativeWindowPresenter`、`NativeSettingsPresenter` / `NativeSettingsSession` 定义 Core 层纯端口/状态快照接口，彻底清除 `Core/` 下所有 `using PhotoViewer.ViewModels.*`。
2. **迁回 `Core/Exif` 命名空间**：将 `Core/Exif/` 中 29 个占用 `PhotoViewer.Core` 的文件统一迁入 `PhotoViewer.Core.Exif`，显式暴露真实跨模块依赖。
3. **下沉基础设施依赖**：将 `SettingsPathHelper` 与 `PhotoFingerprint` 计算逻辑下沉至 B0 基础设施/身份层，解除 `Core/Database`、`Core/Memory` 对 `Core/Settings` 以及 `Core/Identity` 对 `Core/Database` 的逆向环。
4. **解除 VM 越权停机**：移除 `ThumbnailListViewModel.StopThumbnailLoading()` 对 `DecodeScheduler.Shutdown()` 的调用，改由会话级 `CancellationTokenSource` 与键前缀清理控制任务回收。
5. **修复星级索引与策略快照时序**：为 `RatingSidecarIndex` 补齐单文件增删/失效能力；消除 `PhotoGroup` 上缓存过时写入策略快照导致的延迟生效，确保读取实时策略或显式版本失效。

#### Phase C：拆解 God Class 与收口编排层
1. **迁出领域实体**：将 `ImageFile` 与 `PhotoGroup` / `PhotoGroupMap` 从 `Core/Image` 独立为领域层模块，打破 `Core/Image` 引力黑洞及 `Exif ↔ Image`、`AI ↔ Image`、`Memory ↔ Image`、`Color ↔ Image` 双向环。
2. **拆解三大上帝类**：
   - 将 `MainViewModel` 684 行 `#region Rating` 抽离为 B2 `PhotoRatingCoordinator`；
   - 拆出 `FolderViewModel` 的目录探活与加载状态机；
   - 拆分 `BitmapLoader` 为缓存存储、淘汰/容量策略、在途去重协调与分析取图门面。
3. **打平 `MainViewModel ↔ FolderViewModel / ToolsViewModel` 环**：改为单向命令/状态流或组合根协调。
4. **收口启动校验与结构化日志**：建立统一的四端 Bootstrap 注入完整性自检器（取代散落静态槽隐式顺序）与跨平台结构化日志抽象，逐步替换共享层 147+ 处 `Console.Write*`。

#### Phase D：工程卫生与历史包袱清零
1. **条件隔离压测工具**：将 `StressFlipDriver` 通过构建配置（Debug / Benchmark 符号）从正式发行包中剥离。
2. **清理过期签名与属性**：移除四端 `IPresentationImageDecoder` 旧 `int? maxLongEdge` 兼容重载及 `BitmapLoader.ProxyTargetLongEdge`（迁移设置估算到 `FitBox`）。
3. **理顺模块与命名遗留**：归并 `PhotoViewer.Heif` 与 `PhotoViewer/Core/Image/Heif` 命名空间与工程边界；将 `avares://` 逻辑资源 URI 替换为平台中立的资源标识（如 `appres://` 或逻辑键）；评估将 `#if PHOTOVIEWER_DINO` 收口为版别能力策略，并消除 `PhotoViewer.csproj` 的隐式默认 edition。

---

### 6.2 需作者明确拍板的 3 项产品 / 排期决策

在推进 Phase A–D（尤其是 P0 问题落地与 `Design/` 契约对齐）前，以下 3 项涉及产品口径与版本隔离边界，需作者明确裁定：

1. **Standard 版 CV 抖动徽标的最终口径**：
   - *选项 1*：允许 Standard 版拥有仅写入 `cv_grid` 的轻量持久化路径（补齐 `WriteCvGridAsync` 或独立轻量库接线），使列表抖动徽标在两版均可用；
   - *选项 2*：在 `EDITION-01` 中明确规定 Standard 版仅在诊断页即时计算单张 CV、**不**维护持久化库且列表不显示依赖 `features.db` 的抖动徽标（或仅对内存会话有效）。
2. **同机双版（Standard / AI）数据目录策略**：
   - 在 Windows 解包版与未沙盒化的 macOS 环境中，是否按版别共享目录规则保留共享 `features.db` 并补充跨进程文件锁/显式版别标识，还是彻底改为按 Edition 隔离各自应用数据目录（彻底消除双开抢锁）？
3. **`library.db` / 星级同步与 `io_cache.db` 的开放排期**：
   - `SETTINGS-09`、`TOOLS-01/02/07` 仍把星级数据库与同步入口列为正式规范，而代码通过 `SettingsDocumentCodec.cs:167` 暂缓隐藏；同时 `io_cache.db` 仅有失效调用无读写。需确认：是在 `Design/spec/` 中明确标注两者的阶段性隐藏条件，还是在近期阶段补全 `io_cache.db` 生产读写与 `library.db` 正式开放？
