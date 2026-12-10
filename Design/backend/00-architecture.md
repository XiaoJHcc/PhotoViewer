# 系统分层与全局架构契约（ARCH）

**意图**：以单向无环的分层架构、明确的状态所有权与严格的平台/版本隔离，约束共享核心与四端宿主之间的耦合边界，确保任何平台能力、存储源或发行版本变化不会破坏核心不变量。

## 1. B0–B4 分层总图与模块归属

```mermaid
flowchart TD
    B4["B4 平台适配与启动装配 (四端头工程 / PhotoViewer.Apple / Tools)"]
    B3["B3 应用编排与 ViewModels (PhotoViewer/ViewModels)"]
    B2["B2 领域模型、流水线与业务服务 (ImageFile / RatingService / RatingSync / Core.AI)"]
    B1["B1 资源治理与底层引擎 (Core.Memory / Core.Database / Core.Settings / 解码与容器引擎)"]
    B0["B0 基础原语与纯契约 (Core.Design / Core.Storage / Core.Identity / Core.Color / 几何与像素原语 / PhotoViewer.Shared)"]

    B4 --> B3
    B4 --> B2
    B4 --> B1
    B4 --> B0
    B3 --> B2
    B3 --> B1
    B3 --> B0
    B2 --> B1
    B2 --> B0
    B1 --> B0
```

| 层级 | 归属模块与关键抽象 | 职责定位 |
|---|---|---|
| **B0** | `Core/Design`（`DesignTokens.g.cs`、`Strings.g.cs`、`StringCatalog`）；`Core/Storage` 纯契约（`StorageItemId`、`IStorageItemRef`、`IFileRef`、`IFolderRef`、`StorageCapabilities`、`StorageProfile`、`StorageRevision`、`IStorageAccessSession`、`StorageException`、`IPrefetchedMetadataProvider`、`IEmbeddedThumbnailProvider`、`IFileMaterializer`）；`Core/Identity`（`PhotoIdentityProbe`、`PhotoIdentityText`、`PhotoIdentityMatcher` 及兼容指纹原语 `PhotoFingerprint`）；`Core/Color` 纯标签（`ImageColorSpace`）；`Core/Input`；`Core/Platform` 纯契约（应用数据路径基础原语、`UserFacingException`、`StatusMessages`、`IUiDispatcher`、`IPerformanceBudget`、`IAppResourceProvider`、`OpenRequestChannel`）；`Core/Image` 纯原语（`DecodedImage`、`PixelEncoding`、`ImageSizeClass`、`ImageOrientationInfo`、`ProxyFitBox`、`DisplayCrop`、`ZoomPresets`）；`PhotoViewer.Shared` | 零业务编排、零 I/O、零 UI 框架依赖的基础值类型、纯数学几何计算与跨层稳定接口契约 |
| **B1** | `Core/Memory`（`MemoryGovernor`、`IMemoryClient`、`IMemoryBudgetProvider`、`PressureLevel`、`DecodePriority`）；`Core/Storage` 流与缓存实现（`LocalFileRef`、`LocalFolderRef`、`BufferedHeaderStream`、`MaterializedFileCache`）；`Core/Database`（`PhotoLibraryDatabase`、`PhotoDatabase`、`IoMetadataCacheDatabase`）；`Core/Settings`（`AppSettings`、`SettingsDocumentCodec`、`SettingsRepository`、`ISettingsStore`、`IViewStateStore`、`FileSettingsStore`）；`Core/Color` 引擎（`ColorEngine`、`SkColorSpaces`、`JpegColorMetadata`）；`Core/Image` 底层引擎（`ImageBufferPool`、`DecodeScheduler`、`SkiaImageCodec`、`HeifLoader`、`FastHeifDecoder`、`HeifContainer`、`YuvImageConverter`、`RawLoader`、`ImageEnhancer`、`HistogramRenderer`、`PhotoShareJpegExporter`）；`PhotoViewer.Heif`；`Core/Exif` 容器与读取引擎（`ExifLoader`、`SessionMetadataCache`、`ContainerRatingStore`、`XmpRatingSpanLocator`、各格式 `XmpContainerAdapter`、`RatingSourceReader`） | 进程级资源池、调度队列、数据库与设置持久化引擎、编解码/色彩引擎与容器结构原语 |
| **B2** | 照片目录领域实体（`ImageFile`、`PhotoGroupMap`）；媒体缓存与加载流水线（`BitmapLoader`、`ThumbnailService`、`PhotoLoadSession`、基于只读端口解耦的 `BitmapPrefetcher`、`BatchAnalysisContext`、`AnalysisImageLease`）；评分与同步服务（`RatingService`、`ExifMetadataGrouper`、`ExifDisplayConverters`、`Core/Rating/Sync`）；`Core/AI`（`DinoFeatureExtractor`、`DinoFeatureCache`、`CvGridExtractor`、`FolderFeatureIndexer`、`SimilarityService`、`ShakeFlagService`、`AnalysisComputer`、`AnalysisResultCache`、`AnalysisPresenter`、`DinoDiagnosticPresenter`、`CvDiagnosticPresenter`） | 围绕照片资产、评分事务、浏览会话与 AI/CV 分析的多阶段领域模型与业务服务 |
| **B3** | `ViewModels/`（`ViewModelBase`、`MainViewModel`、`FolderViewModel`、`FolderLoadSession`、`OpenCoordinator`、`ControlViewModel`、`RatingSourcesViewModel`、`FileViewModel`、`FilterBarViewModel`、`PhotoListProjection`、`SimilarityPanelViewModel`、`ThumbnailListViewModel`、`SettingsViewModel`、`SettingsSession`、`ToolsViewModel`、`RatingSyncViewModel`、`ExifDetailViewModel`、`DinoDebugViewModel`、`CvDebugViewModel`） | 连接业务流水线与原生界面的状态投影、命令绑定、打开与目录加载编排 |
| **B4** | `PhotoViewer.Apple`；`PhotoViewer.Windows`、`PhotoViewer.Mac`、`PhotoViewer.iOS`、`PhotoViewer.Android`（含 `PhotoViewer.Android.Backdrop`）；`Tools/`（`CoreContractCheck` 等独立自检与生成工具） | 平台原生解码/渲染/卷探测/权限租约/外部打开实现、宿主启动装配与离线契约校验 |

## 2. 架构契约

### ARCH-01 单向无环依赖 · 必须

- **规则意图 / 不变量**：依赖方向严格满足 `B(n)` 仅可引用 `B(0..n-1)` 及同层经显式声明的契约接口，禁止任何逆向依赖或跨层循环引用。
- **触发与边界**：
  - B0–B2 层严禁引用 B3 `ViewModels` 或感知任何界面视图模型类型。
  - 业务领域实体（如 `ImageFile` 与 `PhotoGroupMap`）归属 B2，不得下沉冒充底层解码原语；像素载体（`DecodedImage`）、路径解析基础原语与存储/身份契约归属 B0。
  - 禁止 B1 资源/数据库层向上依赖高层设置会话或解码层；三库门面若需解析应用数据基准目录，必须依赖 B0 路径基础原语或经 B4 装配注入。
- **并发 / 故障语义与禁止事项**：
  - 严禁在底层 `Core` 中使用隐式根命名空间（`PhotoViewer.Core`）跨越模块边界规避目录依赖。
  - 禁止以动态反射或未登记的全局事件总线绕过编译期单向依赖约束。

### ARCH-02 平台中立与依赖注入边界 · 必须

- **规则意图 / 不变量**：共享工程 `PhotoViewer` 保持纯粹跨平台能力，所有平台差异均在启动装配阶段通过显式接口由 B4 注入。
- **触发与边界**：
  - 共享工程 `PhotoViewer`（除经平台抽象接口隔离的底层明确契约外）不得引用任何原生 UI 框架（WinUI、AppKit、UIKit、AndroidX/Material），核心业务与领域流水线不得包含 `OperatingSystem.Is*()` 运行时平台分支。
  - 平台能力（展示解码器、编码策略、内存预算提供器、性能预算、设置与视图存储、文件选择器、卷画像探测、访问会话工厂、外部打开桥接、ONNX 执行提供器）必须在宿主启动阶段一次性装配注入。
- **并发 / 故障语义与禁止事项**：
  - 平台头工程严禁向共享静态字段直接写入未登记或越权的状态；缺失可选平台服务时必须按显式契约回退或记录结构化诊断，不得静默吞没异常。
  - 装配完成后运行时不得热替换全局核心引擎策略，避免在途异步任务观测到撕裂的平台能力视图。

### ARCH-03 状态所有权与单工作区前提 · 必须

- **规则意图 / 不变量**：清晰划分进程级共享基础设施与工作区/会话级实例状态的所有权与生命周期，防止多会话交叉污染或误终止共享调度器。
- **触发与边界**：
  - **进程级基础设施状态**：`MemoryGovernor`、`ImageBufferPool`、`BitmapLoader` 统一解码缓存、`DecodeScheduler`、三库 SQLite 句柄（`PhotoLibraryDatabase`、`PhotoDatabase`、`IoMetadataCacheDatabase`）、ONNX 推理会话以及进程级特征/分析缓存。
  - **工作区 / 会话实例状态**：`OpenRequestChannel`、`OpenCoordinator`、`FolderLoadSession`、`PhotoLoadSession`、`RatingService`、`SettingsRepository`、`SettingsSession` 以及全部 `ViewModels` 实例。
  - 当前架构以**单活动主窗口 / 单主列表进程**为约束边界；不假设同一进程内并发运行多个独立主浏览器实例。
- **并发 / 故障语义与禁止事项**：
  - 凡进程级静态基础设施均须具备明确的启动初始化校验与进程退出回收入口。
  - 严禁任何单个 ViewModel 或单次打开会话在 `Dispose` 或目录切换时越权终止或销毁进程级调度器（`DecodeScheduler`）或共享数据库连接。

### ARCH-04 模块命名空间与程序集边界 · 必须

- **规则意图 / 不变量**：物理目录结构与 C# 命名空间保持一一对应，生产分发程序集与离线测试/压测代码严格隔离。
- **触发与边界**：
  - 命名空间遵循 `PhotoViewer.Core.<模块>` 与 `PhotoViewer.ViewModels.<模块>` 约定；禁止跨目录共享同一命名空间或将子模块文件散落至根命名空间。
  - `PhotoViewer.Shared` 仅承载纯几何、布局与命令表计算；`PhotoViewer.Heif` 仅链接至非 Apple 平台及桌面诊断工具，Apple 平台不得链接。
- **并发 / 故障语义与禁止事项**：
  - 生产应用主程序集在发行构建中不得无条件混入压测驱动或验收固件逻辑（须经独立工具工程如 `Tools/CoreContractCheck` 或显式条件编译隔离承载）。

### ARCH-05 双版本能力边界（`standard` vs `ai`） · 必须

- **规则意图 / 不变量**：以单一构建期开关划分标准版（`standard`）与 AI 版（`ai`），在产品入口与后台核心双层彻底隔离 DINO 能力（外部行为与发行矩阵见 [../spec/editions.md](../spec/editions.md)）。
- **触发与边界**：
  - 唯一编译开关为 `PhotoViewerEdition`（取值 `standard` 或 `ai`），构建入口必须显式传入，不依赖未声明的隐式默认或第二套手工开关。
  - `standard` 构建在编译期移除 DINO 提取、特征缓存、相似服务、批量特征索引与 DINO 诊断类型及 ONNX/MathNet 推理依赖，仅保留本地 CV 提取、派生分析与只读 CV 能力。
- **并发 / 故障语义与禁止事项**：
  - 标准版运行时不得注册或触发任何 DINO 模型加载、特征推理、相似聚类计算或批量特征库写入，亦不得因版本差异清理、修改或破坏已有的 AI 持久数据。

### ARCH-06 多进程与同机双版数据隔离 · 必须

- **规则意图 / 不变量**：规范同一设备多进程或标准版/AI 版并存时对设置文件与 SQLite 数据库的并发访问保护，消除静默覆盖与数据损坏风险。
- **触发与边界**：
  - 移动端（iOS/iPadOS、Android）各版位于完全独立的应用沙盒，严禁通过共享 UID、跨包私有目录或同包名复用持久文件。
  - 桌面端（Windows、macOS）通过显式产品族共享区复用通用设置与共享数据库时，私有运行时状态（窗口位置、单实例锁、日志、崩溃报告、临时/后台任务状态）必须按产品键隔离。
  - 验收与契约自检运行必须注入隔离的临时根目录，严禁触碰用户生产数据目录。
- **并发 / 故障语义与禁止事项**：
  - 跨进程共享的设置文件写入必须采用同目录唯一临时文件原子替换与字段级变更合并，禁止最后关闭者全量覆盖；共享 SQLite 库必须启用 WAL 与跨连接忙等超时（参见 `DATA-03`）。
  - 禁止因路径巧合形成无锁竞争；双开同版二次激活经单实例桥接转发至同版主实例，跨版严禁互相转发激活。

### ARCH-07 错误语义与结构化诊断 · 必须

- **规则意图 / 不变量**：明确区分面向用户的可理解故障、可恢复领域错误与内部诊断日志，保证跨异步边界的错误传递线程安全且可追溯。
- **触发与边界**：
  - 面向界面的错误状态通过 `UserFacingException` 与受控字符串映射（`StatusMessages` / `StringCatalog`）逐层传递至展示层（对应前端提示见 [../spec/state.md](../spec/state.md)）。
  - 存储域错误统一封装为类型化 `StorageException`（携带明确 `StorageError` 枚举：如不支持、拒绝访问、对象消失、外部修改等），由调用方决定重试、降级单图模式或中止事务。
- **并发 / 故障语义与禁止事项**：
  - 严禁跨请求或跨线程通过进程级可变“最后错误”静态字段传递失败原因。
  - 核心层非预期异常与结构化性能轨迹应经统一诊断日志出口（如 `PerfTrace` 或受控日志通道）记录，严禁将面向开发者的散落调试打印直接当作用户提示。
