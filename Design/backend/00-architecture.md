# 系统分层与全局架构契约（ARCH）

**意图**：以按命名空间可机检的单向无环分层、明确的状态所有权、按版别隔离的数据根与统一的并发约定，约束共享核心与四端宿主之间的耦合边界，使平台能力、存储源或发行版本变化不破坏核心不变量。

## 1. B0–B4 分层与命名空间归属

```mermaid
flowchart TD
    B4["B4 平台适配与启动装配 (四端头工程 / PhotoViewer.Apple / PhotoViewer.Shared / PhotoViewer.Heif)"]
    B3["B3 应用编排与启动装配 (PhotoViewer.ViewModels.* / PhotoViewer.Bootstrap)"]
    B2["B2 领域模型与业务流水线 (Core.Library / Core.Image / Core.Rating / Core.AI / Core.RawDevelopSession)"]
    B1["B1 资源治理与底层引擎 (Core.Memory / Core.Database / Core.Settings / Core.Color / Core.Decoding / Core.Exif / Core.RawDevelop / Core.Storage.IO)"]
    B0["B0 基础原语与纯契约 (Core.Design / Core.Platform / Core.Diagnostics / Core.Storage / Core.Identity / Core.Imaging / Core.Input)"]

    B4 --> B3
    B3 --> B2
    B2 --> B1
    B1 --> B0
```

层级按**命名空间**归属：每个命名空间（含其子命名空间，另有登记者除外）恰属一层，同一目录不得混放不同层级的类型。下表「代表类型」只用于定位，不构成对实现拆分方式的约束。

| 层级 | 命名空间（`PhotoViewer.` 前缀省略） | 职责 | 代表类型 |
|---|---|---|---|
| **B0** | `Core.Design` | 生成令牌、文案目录与纯显示文案格式化 | `DesignTokens.g.cs`、`Strings.g.cs`、`StringCatalog`、`PhotoHintText`、`ShotTimeText`、`CommandTooltipText` |
| | `Core.Platform` | 平台端口与进程级纯原语 | `IUiDispatcher`、`IPerformanceBudget`、`IAppResourceProvider`、数据根原语（`ARCH-08`）、`PlatformFreezeGate`、统一应用活跃闸与不可取消写盘追踪（`APP-06`）、`UserFacingException`、`StatusMessages` |
| | `Core.Diagnostics` | 日志门面与私有滚动输出端（`ARCH-07`） | `AppLog`、`AppLogFactory`、`RollingLogFile` |
| | `Core.Storage` | 存储纯契约 | `StorageItemId`、`IFileRef`、`IFolderRef`、`StorageCapabilities`、`StorageProfile`、`StorageRevision`、`IStorageAccessSession`、`IMaterializedFile`、`StorageException`、协议源扩展接口、文件选择端口 |
| | `Core.Identity` | 确定性身份与兼容指纹 | `PhotoIdentityProbe`、`PhotoIdentityText`、`PhotoIdentityMatcher`、`PhotoFingerprint` |
| | `Core.Imaging` | 像素载体与纯几何（零 I/O） | `DecodedImage`、`PixelEncoding`、`ImageColorSpace`、`PixelTransform`、`ImageSizeClass`、`ImageOrientationInfo`、`ProxyFitBox`、`ZoomPresets`、`DecodeSizeHint` |
| | `Core.Input` | 平台中立手势模型与无状态键盘映射 | `GestureKey`、`GestureModifiers`、`AppGesture`、`AppleMappingConfig`、`AppleKeyboardMapping` |
| **B1** | `Core.Storage.IO` | 存储实现、流与物理写事务锁 | `LocalFileRef`、`LocalFolderRef`、本地卷画像探测槽、`LocalStorageAccessSessionFactory`、`BufferedHeaderStream`、`MaterializedFileCache`、`StorageWriteLock` |
| | `Core.Memory` | 内存治理、缓冲池与准入票面 | `MemoryGovernor`、`IMemoryClient`、`IMemoryBudgetProvider`、`PressureLevel`、`DecodePriority`、`DecodeContext`、分析作用域（`BatchAnalysisContext`）、`MemoryAdmissionException`、`ImageBufferPool`、`PerfTrace` |
| | `Core.Database` | 三库门面 | `PhotoLibraryDatabase`、`PhotoDatabase`、`IoMetadataCacheDatabase` |
| | `Core.Settings` | 设置模型、持久化与命令目录 | `AppSettings`、`SettingsDocumentCodec`、`SettingsRepository`、`SettingsSession`、`ISettingsStore`、`IViewStateStore`、`SettingsCatalog`、`LayoutCapabilities` |
| | `Core.Color` | 色彩引擎 | `ColorEngine`、`JpegColorMetadata` |
| | `Core.Decoding`（含 `.Heif`） | 调度器、编解码器、容器嗅探与解码端口 | `DecodeScheduler`、`SkiaImageCodec`、`JpegDimensionReader`、`IPresentationImageDecoder`、`IPresentationEncodingPolicy`、`IQuickPreviewDecoder`、`HeifLoader`、`RawLoader`、`FastHeifDecoder`、`HeifContainer`、`HeifOrientationReader`、`YuvImageConverter`、`ImageEnhancer`、`HistogramRenderer`、`DisplayCrop` |
| | `Core.Exif`（含 `.Sony`） | 元数据读取、容器结构原语与调色 sidecar 事务写 | `ExifLoader`、`SessionMetadataCache`、`RatingSourceReader`、`RatingSidecarIndex`、各格式 `XmpContainerAdapter`、`XmpRatingSpanLocator`、`ContainerRatingStore`、`XmpDevelopSidecarWriter`、`ExifMetadataGrouper` |
| | `Core.RawDevelop` | DCP/LCP 配置文件语义摘要、本地 Profile 目录索引与备份迁移包、RAW 调色原生引擎端口与内存客户端 | `DcpProfileFingerprint`、`ProfileCatalog`、`ProfileBackupPackage`、`IRawDevelopEngine`、`IRawDevelopEnginePhoto`、`RawDevelopMemoryClient` |
| **B2** | `Core.Library` | 照片目录领域实体 | `ImageFile`、`PhotoGroup`、`PhotoGroupMap` |
| | `Core.Image` | 展示缓存与加载流水线 | `BitmapLoader`、`ThumbnailService`、`PhotoLoadSession`、`BitmapPrefetcher`、`AnalysisImageLease`、`IDisplayLoadSignal` |
| | `Core.Rating`（含 `.Sync`） | 全来源评分事务与星级同步 | `RatingService`、`PhotoRatingCoordinator`、`RatingSyncWorkspaceBuilder`、`RatingSyncPlanner`、`RatingSyncExecutor` |
| | `Core.AI` | 特征提取、相似与派生分析计算 | `FolderFeatureIndexer`、`FolderFeatureIndexSession`、`DinoFeatureCache`、`CvGridExtractor`、`ShakeFlagService`、`AnalysisResultCache`、`AnalysisComputer`、`AnalysisDataReader` |
| | `Core.RawDevelopSession` | RAW 调色单窗会话编排、D4 只读保护、sidecar 事务写与刷新扇出、独占导出队列与渲染纳管 | `RawDevelopSession`、`IRawDevelopMetadataRefreshSink`、`RawDevelopSupport`、`RawDevelopSessionException` |
| **B3** | `ViewModels.*` | 状态投影、命令绑定、打开与目录加载编排 | `MainViewModel`、`FolderViewModel`、`FolderLoadSession`、`OpenCoordinator`、`PhotoListProjection`、`SettingsViewModel`、`ToolsViewModel` |
| | `ViewModels.RawDevelop` | 独立调色窗口状态投影与命令转发（独立命名空间，禁止回引 `ViewModels.Main`） | `RawDevelopWindowViewModel` |
| | `ViewModels.Analysis` | 跨端分析栏与诊断页展示状态机及宿主端口 | `AnalysisPresenter`、`DinoDiagnosticPresenter`、`CvDiagnosticPresenter`、`IAnalysisHost`、`AnalysisTile` |
| | `ViewModels.Hosting` | 由 B4 实现的宿主端口 | `OpenRequestChannel`、原生设置展示器接口与 `NativeSettingsSession`、原生窗口展示器端口、`IRawDevelopWindowPresenter` |
| | `Bootstrap` | 强类型跨层启动装配与完整性校验 | `AppBootstrap`、`AppPlatformSlot`、`AppPlatformAssemblyReport`、`AppAssemblyIncompleteException`、`ExternalOpenBridge`、`PlatformLayoutCapabilities`、`InferenceAcceleration` |
| **B4** | 四端头工程、`PhotoViewer.Apple` | 原生解码/渲染/卷探测/权限租约/外部打开实现与启动装配 | — |
| | `PhotoViewer.Shared` | 跨壳共享源（只链接进头工程）：纯几何、布局与输入命令派发 | `InputCommandMap`、各布局几何 |
| | `PhotoViewer.Heif` | 跨壳共享源（只链接进 Windows/Android 头与诊断工具）：`Core.Decoding` libheif 回落端口的实现 | `LibHeifColorDecoder` |
| | `PhotoViewer.Benchmark` | 仅在 `DEBUG` 或 `PHOTOVIEWER_BENCHMARK` 构型编译的压测驱动；正式 Release 程序集不包含 | `StressFlipDriver` |

`Tools/` 不参与分层：可引用任意层，不得被任何层引用。

## 2. 架构契约

### ARCH-01 单向无环依赖 · 必须

- **意图**：依赖方向可由工具自动校验，任何逆向或循环依赖在构建期暴露。
- **规则**：
  - `B(n)` 只可引用 `B(0..n-1)` 与同层命名空间；同层命名空间之间的依赖图同样必须无环。
  - 依赖方向由 `Tools/CoreContractCheck` 基于编译产物的类型引用按 §1 归属表校验；新增命名空间须先登记归属。
  - 同层或跨层需要反向通知时，由下层定义端口或事件、上层实现或订阅。
- **禁止与故障**：
  - 禁止在 `Core` 中使用根命名空间 `PhotoViewer.Core` 承载模块类型，禁止以动态反射或未登记的全局事件绕过编译期依赖方向。

### ARCH-02 平台中立与注入边界 · 必须

- **意图**：共享工程保持纯跨平台，平台差异只在启动装配时经显式端口注入。
- **规则**：
  - 共享工程不引用任何原生 UI 框架（WinUI、AppKit、UIKit、AndroidX/Material），核心业务与领域流水线不含 `OperatingSystem.Is*()` 运行时平台分支。
  - 平台能力（展示解码器、编码策略、内存预算、性能预算、设置与视图状态存储、文件选择器、卷画像探测、访问会话工厂、外部打开桥接、推理执行提供器、日志输出端）在宿主启动阶段一次性注入，注入清单与必需性见 `APP-04`、`APP-05`。
- **禁止与故障**：
  - 必需端口缺失时启动期 fail-fast；可选端口缺失时按该端口登记的回退契约运行并记录诊断，不得静默吞没。
  - 装配自检通过后冻结平台策略注册槽：常规运行中再次注入抛 `InvalidOperationException`；隔离验收与压测只能在已注入覆盖数据根的运行里经显式窗口临时替换，产品路径不存在解冻入口。
  - 装配完成后不得热替换全局引擎策略，避免在途异步任务观测到撕裂的平台能力视图。

### ARCH-03 状态所有权与单工作区前提 · 必须

- **意图**：区分进程级基础设施与工作区级实例的生命周期，防止交叉污染或越权终止共享设施。
- **规则**：
  - **进程级**：`MemoryGovernor`、`ImageBufferPool`、`BitmapLoader` 统一缓存、`DecodeScheduler`、三库门面与连接池、`SettingsRepository`、`StorageWriteLock`、推理会话、进程级特征与分析缓存、日志端。
  - **工作区级**：`OpenRequestChannel`、`OpenCoordinator`、`FolderLoadSession`、`PhotoLoadSession`、`SessionMetadataCache`、全部 ViewModel 实例。
  - 架构以**单活动主窗口 / 单主列表**为前提，不支持同一进程内并发多个独立主浏览实例。
  - 进程级设施具备明确的初始化校验与退出回收入口，回收只由宿主关闭序列执行（`APP-06`）。
- **禁止与故障**：
  - 工作区级对象不得在 `Dispose`、目录切换或列表停止时关停或销毁进程级设施（如 `DecodeScheduler.Shutdown()`、关闭共享数据库连接）；只能取消自身提交的工作。

### ARCH-04 命名空间与程序集边界 · 必须

- **意图**：物理目录、命名空间与层级一一对应，生产程序集与测试/压测代码隔离。
- **规则**：
  - 目录与命名空间一一对应，遵循 `PhotoViewer.Core.<模块>`、`PhotoViewer.ViewModels.<模块>` 与 `PhotoViewer.Bootstrap`；禁止跨目录共享命名空间。
  - `PhotoViewer.Shared` 只承载纯几何、布局与输入派发；`PhotoViewer.Heif` 不链接进 Apple 平台。
- **禁止与故障**：
  - 发行程序集不得无条件包含压测驱动或验收固件（隔离方式见 `APP-07`）。

### ARCH-05 版别能力边界 · 必须

- **意图**：以单一构建期开关划分标准版与 AI 版，在入口与后台双层隔离 DINO 能力（产品行为见 [editions.md](../spec/editions.md)）。
- **规则**：
  - 唯一开关为 `PhotoViewerEdition`（`standard` | `ai`），构建入口必须显式传入；工程文件不提供隐式默认值，也不设第二套手工开关。
  - `standard` 在编译期移除 DINO 提取、特征缓存、相似服务、批量特征索引、DINO 诊断类型及 ONNX/MathNet 依赖，保留 CV 提取、派生分析与特征库 CV 数据读写。
- **禁止与故障**：
  - 标准版不得注册或触发 DINO 模型加载、推理、相似计算或批量特征写入；不提供特征库清除入口，后台清库接口在标准版中不得存在或必须显式拒绝，不以界面隐藏作为唯一边界。

### ARCH-06 进程与版别数据隔离 · 必须

- **意图**：每个产品只读写自己的数据根，消除跨进程静默覆盖与库锁争用。
- **规则**：
  - 标准版与 AI 版在四端都使用各自独立的数据根（`ARCH-08`）：设置、视图状态、三库、日志与缓存互不共享；移动端由应用沙盒天然保证，桌面端由产品键派生的独立目录或独立偏好域保证。
  - 同版二次启动经单实例桥接转发给主实例；跨版不转发激活。因此同一数据根在正常运行时只有一个应用进程写入。
  - 验收、契约自检与压测运行必须注入隔离的临时数据根。
- **禁止与故障**：
  - 禁止通过共享 UID、跨包私有目录、相同包身份或路径巧合访问另一产品的数据根。
  - 设置文件采用唯一临时文件原子替换（`CONF-02`），SQLite 启用 WAL 与忙等超时（`DATA-03`），以容忍工具进程与崩溃重启造成的并发访问。

### ARCH-07 错误语义与结构化日志 · 必须

- **意图**：区分用户可理解故障、可恢复领域错误与内部诊断，错误跨异步边界传递可追溯。
- **规则**：
  - 面向界面的错误经 `UserFacingException` 与受控文案映射（`StatusMessages` / `StringCatalog`）传递至展示层（前端提示见 [state.md](../spec/state.md)）。
  - 存储错误统一为 `StorageException` + `StorageError`，由调用方决定重试、降级或中止；内存准入拒绝统一为 `MemoryAdmissionException`（`MEM-03`）。
  - 共享层诊断统一经 `Core.Diagnostics` 日志抽象输出：采用 `Microsoft.Extensions.Logging.Abstractions` 的 `ILogger` 契约，按类别与级别记录，输出端由 B4 注入；结构化事件流（如内存事件，`MEM-06`）写入产品私有日志目录（`ARCH-08`），单文件 2–5 MB、滚动保留 2–3 份，写入失败不得阻断业务流程。
- **禁止与故障**：
  - 禁止经进程级可变「最后错误」静态字段跨请求或跨线程传递失败原因。
  - 共享层与平台适配层禁止直接 `Console.Write*`；禁止把开发者诊断文本直接当作用户提示。

### ARCH-08 应用数据根与目录布局 · 必须

- **意图**：所有持久文件的位置由单一原语按产品键推导，路径不在各模块散落硬编码。
- **规则**：
  - `Core.Platform` 的数据根原语按产品键（[editions.md](../spec/editions.md) EDITION-08：`photoviewer.standard` / `photoviewer.ai`）与平台惯例解析数据根；宿主可在启动期注入覆盖根（验收与压测必须注入）。
  - 数据根内的固定布局：设置文档（或平台偏好域）、视图状态、`library.db`、`features.db`、`io_cache.db`、日志目录、可重建缓存目录（物化缓存等）。
  - 偏好载体（macOS/iOS `NSUserDefaults`、Android `SharedPreferences`）以产品包身份为域，与文件型数据根同属该产品。
- **禁止与故障**：
  - 模块不得自行拼接应用目录名或依赖设置模块解析路径；三库、日志与缓存只从数据根原语取路径。
  - 数据根不可写时按 `UserFacingException` 报告并进入只读运行，不回退到其它产品或公共目录。

### ARCH-09 通用并发约定 · 必须

- **意图**：统一线程、取消与订阅生命周期规则，各模块条目只引用本条，不各自重复陈述。
- **规则**：
  - **事件线程**：B0–B2 的事件可在任意线程触发；B3 订阅方负责经 `IUiDispatcher` 封送。B3 暴露给宿主的事件与可绑定属性只在 UI 线程触发。
  - **单飞共享任务**：多个调用方合并到同一在途任务时，共享任务不得捕获任何单个调用方的 `CancellationToken`；单个调用方取消只结束自己的等待；共享任务仅在全部等待方退出且无其它消费者时才可取消。
  - **订阅与注册对称**：工作区级对象订阅进程级事件或向 `MemoryGovernor` 注册 `IMemoryClient` 时，必须在 `Dispose` 中对称注销；进程级发布方不得延长工作区对象生命周期。
  - **不可取消区间**：已开始的物理写盘区间（评分写入、星级同步单文件写入、SQLite 事务提交）使用不可取消上下文执行至完成或补偿结束。
- **禁止与故障**：
  - 禁止在 UI 线程同步等待异步任务；禁止以 `ConfigureAwait(false)` 作为规避死锁的隐式前提。
