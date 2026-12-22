# PhotoViewer — 共享核心工程（net10.0）

> 共享程序集总手册。架构分层、边界裁决与逻辑落点速查见 [../docs/backend-architecture.md](../docs/backend-architecture.md)；约束性规范与参数真源见 [../Design/backend/README.md](../Design/backend/README.md)；端到端跨模块流程见 [../Design/architecture.md](../Design/architecture.md)。

## 1. 工程定位与边界

- **目标框架**：`net10.0` 纯跨平台共享类库（[PhotoViewer.csproj](PhotoViewer.csproj)），零原生 UI 框架依赖（无 WinUI / AppKit / UIKit / AndroidX 引用），核心业务与领域流水线不含 `OperatingSystem.Is*()` 运行时平台分支（`ARCH-02`）。
- **分层承载**：承载 **B0**（基础原语与纯契约）、**B1**（资源治理与底层引擎）、**B2**（领域模型与业务流水线）、**B3**（启动装配与跨端 ViewModel 编排），以及 Debug / 压测专属 **B4** `PhotoViewer.Benchmark`（[StressFlipDriver.cs](StressFlipDriver.cs)）。
- **单向门禁**：跨层方向、同层无环、ViewModel 窄端口、评分/装配隔离与 B0 零反射绕过均由 [ArchitectureDependencyChecks.cs](../Tools/CoreContractCheck/ArchitectureDependencyChecks.cs) 扫描编译产物自动校验（`ARCH-01`）。

## 2. 构建开关、分版隔离与友元程序集

- **强制版别入参**：`PhotoViewerEdition` 必须显式传入 `standard` 或 `ai`（由头工程与工具工程 `ProjectReference` 的 `AdditionalProperties` 或 CLI `-p:` 透传），无隐式默认值（`_RequireExplicitEdition` 构建期校验）。
- **版别产物派生**：[../Directory.Build.props](../Directory.Build.props) 按 `PhotoViewerEdition` 派生产品键（`photoviewer.standard` / `photoviewer.ai`）、包名、显示名、分版产物目录（`bin/<edition>/`、`obj/<edition>/`）与独立应用数据根（`ARCH-06`、`ARCH-08`）。
- **AI 版（`ai`）**：定义编译符号 `PHOTOVIEWER_DINO`，额外引入 `Microsoft.ML.OnnxRuntime.Managed` 与 `MathNet.Numerics`；完整编译 DINO 提取、相似聚类与诊断类型。
- **标准版（`standard`）**：保留 CV 分析、直方图、指纹分组与抖动徽标；不引入 ONNX/MathNet 包，并在编译期排除以下 10 个 DINO / 相似源文件（`ARCH-05`）：
  - `Core/AI/`: `DinoFeatureCache.cs`、`DinoFeatureExtractor.cs`、`DinoModelResources.cs`、`FolderFeatureIndexer.cs`、`FolderFeatureIndexSession.cs`、`PatchHeatmap.cs`、`SimilarityService.cs`
  - `ViewModels/`: `ViewModels/Analysis/DinoDiagnosticPresenter.cs`、`ViewModels/Main/File/SimilarityPanelViewModel.cs`、`ViewModels/Tools/DinoDebugViewModel.cs`
- **基础包集合**：`ReactiveUI`、`SkiaSharp`、`MetadataExtractor`、`Microsoft.Extensions.DependencyInjection`、`Microsoft.Extensions.Logging.Abstractions`、`Microsoft.Data.Sqlite`、`XmpCore`。
- **压测条件编译**：[StressFlipDriver.cs](StressFlipDriver.cs)（`PhotoViewer.Benchmark`）仅在 `DEBUG || PHOTOVIEWER_BENCHMARK`（`-p:PhotoViewerBenchmark=true`）编译，Release 发行程序集不包含压测类型（`APP-07`）。
- **`InternalsVisibleTo`**：向 `CoreContractCheck`、`WindowsTypeCheck`、`PhotoViewer.Android`、`PhotoViewer.Windows` 及 Windows 单文件发布程序集（`$(PhotoViewerDistributionName)-$(AppVersion)-win-x64`）开放内部成员。

## 3. 根目录与跨模块入口文件

| 文件 | 命名空间 | 职责 |
|---|---|---|
| [PhotoViewer.csproj](PhotoViewer.csproj) | — | 目标框架、NuGet 依赖、版别条件排除与 `InternalsVisibleTo` 声明。 |
| [StressFlipDriver.cs](StressFlipDriver.cs) | `PhotoViewer.Benchmark` | 真机连翻压测驱动（仅 `DEBUG \|\| PHOTOVIEWER_BENCHMARK` 编译）：按展示列表翻页，经 `IDisplayLoadSignal` 计时并落盘 `stress-flip.jsonl`。 |
| [ViewModels/ViewModelBase.cs](ViewModels/ViewModelBase.cs) | `PhotoViewer.ViewModels` | 共享视图模型基类（继承 `ReactiveObject`，零内部模块依赖）。 |
| `Assets/` | — | 非代码共享资源：`Icons/` 与 `Models/`（ONNX 模型文件，由各端按各自打包机制随 AI 版分发）。 |

## 4. B0–B3 模块目录索引（全部 26 个模块目录）

> 说明：19 个 `Core/*` 目录 + 1 个 `Bootstrap/` + 6 个 `ViewModels/*` 目录共 26 个模块目录；`Core/Storage/AGENTS.md` 同时覆盖 B0 `Core.Storage` 与 B1 `Core.Storage.IO`，其余子目录（`Decoding/Heif/`、`Exif/Sony/`、`Rating/Sync/`、`Main/File/`）归属所属父模块手册。

| 层级 | 模块目录 | 命名空间（`PhotoViewer.` 前缀省略） | 职责摘要 | 模块手册 |
|---|---|---|---|---|
| **B0** | `Core/Design/` | `Core.Design` | 生成令牌、文案目录、`CjkAutoSpacing` 与提示/时间文本纯格式化 | [Core/Design/AGENTS.md](Core/Design/AGENTS.md) |
| | `Core/Platform/` | `Core.Platform` | 应用数据根、UI 调度、性能预算、应用活跃闸、不可取消写盘追踪、装配冻结闸、原生库导入解析器 | [Core/Platform/AGENTS.md](Core/Platform/AGENTS.md) |
| | `Core/Diagnostics/` | `Core.Diagnostics` | 轻量 `ILoggerFactory` 日志门面与私有滚动日志文件输出端 | [Core/Diagnostics/AGENTS.md](Core/Diagnostics/AGENTS.md) |
| | `Core/Storage/` | `Core.Storage` | 存储纯契约：`StorageItemId`、`IFileRef`/`IFolderRef`、能力/介质画像、访问会话与选择器端口 | [Core/Storage/AGENTS.md](Core/Storage/AGENTS.md) |
| | `Core/Identity/` | `Core.Identity` | 确定性照片身份探针、规范化、L1–L3 匹配与 `features.db` 兼容指纹 | [Core/Identity/AGENTS.md](Core/Identity/AGENTS.md) |
| | `Core/Imaging/` | `Core.Imaging` | 平台中立像素载体 `DecodedImage`、色彩标签、纯像素置换、尺寸档与方向纯几何 | [Core/Imaging/AGENTS.md](Core/Imaging/AGENTS.md) |
| | `Core/Input/` | `Core.Input` | 冻结的 `GestureKey`/`GestureModifiers` 手势模型与纯函数 Apple 映射 | [Core/Input/AGENTS.md](Core/Input/AGENTS.md) |
| **B1** | `Core/Storage/IO/` | `Core.Storage.IO` | 本地文件/目录引用、身份规范化、卷画像探测槽、`BufferedHeaderStream` 与物化缓存 | [Core/Storage/AGENTS.md](Core/Storage/AGENTS.md) |
| | `Core/Memory/` | `Core.Memory` | 四级压力状态机 `MemoryGovernor`、分档缓冲池 `ImageBufferPool`、准入票面与分析作用域 | [Core/Memory/AGENTS.md](Core/Memory/AGENTS.md) |
| | `Core/Database/` | `Core.Database` | 三库物理隔离门面：`library.db`（永久资产）、`features.db`（特征缓存）、`io_cache.db`（I/O 缓存） | [Core/Database/AGENTS.md](Core/Database/AGENTS.md) |
| | `Core/Settings/` | `Core.Settings` | 不可变 `AppSettings`、源生成 JSON 编解码、单写者仓库、草稿会话、命令目录与功能门控 | [Core/Settings/AGENTS.md](Core/Settings/AGENTS.md) |
| | `Core/Color/` | `Core.Color` | skcms 色彩空间映射、JPEG APP2/APP1 色域嗅探与行带并行转换 | [Core/Color/AGENTS.md](Core/Color/AGENTS.md) |
| | `Core/Decoding/` | `Core.Decoding`（含 `.Heif`） | 四级解码调度、Skia 像素原语、HEIF/RAW/展示解码与回落端口、直方图与雾天增强 | [Core/Decoding/AGENTS.md](Core/Decoding/AGENTS.md) |
| | `Core/Exif/` | `Core.Exif`（含 `Sony/` 子目录） | 元数据加载、XMP 容器只读定位、原位安全写原语、`RatingSidecarIndex` 与 Sony 解密 | [Core/Exif/AGENTS.md](Core/Exif/AGENTS.md) |
| | `Core/RawDevelop/` | `Core.RawDevelop` | DCP 语义指纹与摘要端口、LCP 全文件 MD5、本地 Profile 目录索引与备份迁移包、原生引擎端口与 P/Invoke 实现、Renderer 内存客户端 | [Core/RawDevelop/AGENTS.md](Core/RawDevelop/AGENTS.md) |
| **B2** | `Core/Library/` | `Core.Library` | 照片实体 `ImageFile`、同名合并分组 `PhotoGroupMap` 与列表缩略图端口 `IListThumbnailAccess` | [Core/Library/AGENTS.md](Core/Library/AGENTS.md) |
| | `Core/Image/` | `Core.Image` | 统一 LRU 缓存、分级解码、展示会话 `PhotoLoadSession`、纯代理预取、缩略图与分析租约 | [Core/Image/AGENTS.md](Core/Image/AGENTS.md) |
| | `Core/Rating/` | `Core.Rating`（含 `.Sync`） | 全来源评分事务 `RatingService`、协调器 `PhotoRatingCoordinator` 与星级同步矩阵引擎 | [Core/Rating/AGENTS.md](Core/Rating/AGENTS.md) |
| | `Core/AI/` | `Core.AI` | CV 网格与抖动判定、分析派生现算与缓存；AI 版另含 DINO 提取、批量索引与相似聚类 | [Core/AI/AGENTS.md](Core/AI/AGENTS.md) |
| | `Core/RawDevelopSession/` | `Core.RawDevelopSession` | RAW 调色单窗会话、D4 只读保护、sidecar 写回与缓存失效、独占导出队列与渲染防抖 | [Core/RawDevelopSession/AGENTS.md](Core/RawDevelopSession/AGENTS.md) |
| **B3** | `Bootstrap/` | `PhotoViewer.Bootstrap` | 强类型 17 槽启动装配 `AppBootstrap`、`VerifyAssemblyComplete` 自检与冻结门控 | [Bootstrap/AGENTS.md](Bootstrap/AGENTS.md) |
| | `ViewModels/Hosting/` | `ViewModels.Hosting` | B4 实现的宿主端口：`OpenRequestChannel`、原生设置/窗口展示器与草稿会话 | [ViewModels/Hosting/AGENTS.md](ViewModels/Hosting/AGENTS.md) |
| | `ViewModels/Settings/` | `ViewModels.Settings` | 五分页 `SettingsViewModel`（10 partial）与展示失效正向白名单 `PresentationChanged` | [ViewModels/Settings/AGENTS.md](ViewModels/Settings/AGENTS.md) |
| | `ViewModels/Analysis/` | `ViewModels.Analysis` | 跨端分析栏状态机 `AnalysisPresenter`、DINO/CV 诊断呈现器与 `IAnalysisHost` | [ViewModels/Analysis/AGENTS.md](ViewModels/Analysis/AGENTS.md) |
| | `ViewModels/Tools/` | `ViewModels.Tools` | 工具窗口 VM 集合（EXIF 详情 / 诊断 / 星级同步）与对主屏窄端口 `IToolsHost` | [ViewModels/Tools/AGENTS.md](ViewModels/Tools/AGENTS.md) |
| | `ViewModels/Main/` | `ViewModels.Main`（含 `.File`） | 主屏组合根 `MainViewModel`、`OpenCoordinator`、`FolderLoadSession`、文件栏/筛选/投影 | [ViewModels/Main/AGENTS.md](ViewModels/Main/AGENTS.md) |
| | `ViewModels/RawDevelop/` | `ViewModels.RawDevelop` | 独立调色窗口视图模型 `RawDevelopWindowViewModel`（薄投影 `RawDevelopSession`，零回引 Main） | [ViewModels/RawDevelop/AGENTS.md](ViewModels/RawDevelop/AGENTS.md) |

## 5. 构建、生成与契约自检入口

- **构建命令**：统一使用 VS Code Tasks 或按 [../DEV.md](../DEV.md) 显式指定 `-p:PhotoViewerEdition=standard|ai`（支持同时加 `-p:PhotoViewerBenchmark=true` 启用压测驱动；未传 `PhotoViewerEdition` 时 `_RequireExplicitEdition` 直接中止构建）。
- **双版产物目录**：标准版与 AI 版分别输出至 `bin/standard/`、`obj/standard/` 与 `bin/ai/`、`obj/ai/`，双版构建产物互不覆盖。
- **设计生成物**：`Core/Design/DesignTokens.g.cs` 与 `Core/Design/Strings.g.cs` 由 `Tools/generate-design-tokens.py` / `Tools/generate-strings.py` 从 `Design/` 生成，禁止手改。
- **契约与架构门禁**：修改命名空间、端口或核心契约后，运行 [../Tools/CoreContractCheck](../Tools/AGENTS.md) 校验双版依赖边界、端口冻结与全部核心不变量。
- **跨端类型检查**：在 macOS 上可通过 [../Tools/WindowsTypeCheck](../Tools/AGENTS.md) 联动检查共享变更对 Windows 壳与 `PhotoViewer.Shared` 的编译兼容性。
