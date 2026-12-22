# PhotoViewer 后台架构导览（B0–B4）

> 本文档面向人类开发者与 AI，用于快速建立 **B0–B4 分层全景、框架边界与代码落点索引**。
> 约束性行为契约、状态机阈值与持久化格式以 [Design/backend/](../Design/backend/README.md) 为唯一真源；本文档只引用规范 ID，不抄写规范正文。

## 1. 文档定位与四级阅读路径

| 阅读层级 | 文档 | 解决什么问题 | 建议耗时 |
|---|---|---|---|
| **第 1 级：架构导览** | 本文档 `docs/backend-architecture.md` | 看懂 B0–B4 拓扑、机检红线、五大边界与逻辑落点 | 3–5 分钟 |
| **第 2 级：代码索引** | [AGENTS.md](../AGENTS.md) · [PhotoViewer/AGENTS.md](../PhotoViewer/AGENTS.md) · 各模块 `AGENTS.md` | 定位具体工程、文件清单、命名空间与模块局部约束 | 按需 1–3 分钟 |
| **第 3 级：跨模块流程** | [Design/architecture.md](../Design/architecture.md) | 理解图片加载/打开/评分/AI/内存与四端看图链路（§4–§6） | 按流程查阅 |
| **第 4 级：规范真源** | [Design/backend/00-architecture.md](../Design/backend/00-architecture.md)–[07-settings-app.md](../Design/backend/07-settings-app.md) | 核对约束级不变量、参数口径与并发语义（`ARCH`/`STOR`/`IDEN`/`DATA`/`EXIF`/`RSYNC`/`DEC`/`CACHE`/`MEM`/`AI`/`CONF`/`APP`） | 改契约前必读 |

> 前端控件表现与交互规范独立维护于 [Design/spec/00-principles.md](../Design/spec/00-principles.md) 与 [Design/platforms.md](../Design/platforms.md)。

---

## 2. 全局分层鸟瞰（B0–B4）

```mermaid
flowchart TD
    B4["B4 平台适配与共享源 (四端头工程 / PhotoViewer.Shared / PhotoViewer.Apple / PhotoViewer.Heif / PhotoViewer.RawDevelop.Native / Benchmark)"]
    B3["B3 应用编排与启动装配 (PhotoViewer.Bootstrap / PhotoViewer.ViewModels.*)"]
    B2["B2 领域模型与业务流水线 (Core.Library / Core.Image / Core.Rating / Core.AI / Core.RawDevelopSession)"]
    B1["B1 资源治理与底层引擎 (Core.Storage.IO / Memory / Database / Settings / Color / Decoding / Exif / RawDevelop)"]
    B0["B0 基础原语与纯契约 (Core.Design / Platform / Diagnostics / Storage / Identity / Imaging / Input)"]
    Tools["层外工具工程 (Tools/*)"]
    Standalone["层外独立工程 (PhotoViewer.Android.Backdrop / PhotoViewer.Web)"]

    B4 --> B3
    B3 --> B2
    B2 --> B1
    B1 --> B0
    Tools -.-> B4
    Tools -.-> B3
```

### 工程与程序集拓扑

| 类别 | 工程 / 目录 | 归属层级 | 说明 |
|---|---|---|---|
| **共享核心程序集** | [PhotoViewer/](../PhotoViewer/AGENTS.md) (`net10.0`) | B0–B3（+ 压测 B4） | 唯一跨端核心 DLL，零原生 UI 依赖；`StressFlipDriver`（`PhotoViewer.Benchmark`）仅在 `DEBUG \|\| PHOTOVIEWER_BENCHMARK` 编译。 |
| **跨壳共享源** | [PhotoViewer.Shared/](../PhotoViewer.Shared/AGENTS.md) | B4 | 纯 C# 源文件目录（无独立程序集），由四端头工程及契约/类型检查工具以 `Compile Include` 共链，承载纯几何与输入命令表。 |
| | [PhotoViewer.Apple/](../PhotoViewer.Apple/AGENTS.md) | B4 | 纯源文件目录，仅由 Mac / iOS 头工程共链，承载 Apple 展示解码、Metal 渲染、偏好存储与 Apple 验收。 |
| | [PhotoViewer.Heif/](../PhotoViewer.Heif/AGENTS.md) | B4 | 纯源文件目录，由 Windows / Android 头工程及 `HeifFastDecodeTest` / `WindowsTypeCheck` 共链，实现 B1 `ILibHeifFallbackDecoder`。 |
| | [PhotoViewer.RawDevelop.Native/pvrawdevelop/](../PhotoViewer.RawDevelop.Native/pvrawdevelop/README.md) | B4 | 锁版 RAWmakase 受控 Fork 与 `pvrawdevelop` 窄 C ABI，提供 RAW 解码、F16/P3 渲染、编辑历史与 JPEG/TIFF 导出。 |
| **四端原生头工程** | [PhotoViewer.Windows/](../PhotoViewer.Windows/AGENTS.md) · [PhotoViewer.Mac/](../PhotoViewer.Mac/AGENTS.md) · [PhotoViewer.iOS/](../PhotoViewer.iOS/AGENTS.md) · [PhotoViewer.Android/](../PhotoViewer.Android/AGENTS.md) | B4 | 各自启动装配、`Core/` 平台能力适配与 `Native/` 原生 UI 宿主。 |
| **层外独立体** | [PhotoViewer.Android.Backdrop/](../PhotoViewer.Android.Backdrop/AGENTS.md) · [PhotoViewer.Web/](../PhotoViewer.Web/AGENTS.md) · [Tools/](../Tools/AGENTS.md) | 层外 | `Backdrop` 零产品依赖；`Web` 为纯 JS 参考壳（不链 .NET）；`Tools/` 可引任意层、不被任何层引用。 |

---

## 3. 依赖方向与机检硬门禁

跨层遵循 **`B(n)` 仅可引用 `B(0..n-1)` 与同层命名空间**，且同层内部必须有向无环（`ARCH-01`）。下表汇总经源码与 IL 扫描校验的实际命名空间依赖图：

| 层级 | 命名空间 / 子链 | 直接内部依赖 | 关键拓扑特征 |
|---|---|---|---|
| **B0** | `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Imaging`、`Core.Input` | 零内部依赖 | 5 个纯汇聚点，仅依赖 BCL |
| | `Core.Storage` | `Core.Design` | 仅纯契约，零 I/O 实现、零 B1 依赖 |
| | `Core.Platform` | `Core.Design`、`Core.Diagnostics`、`Core.Storage` | 进程基元与端口门面，零跨层引用 |
| **B1** | `Core.Storage.IO` → `Core.Settings` / `Core.Exif`（含 `Sony/` 子目录） | B0 + 同链前驱 | 存储/配置/元数据子链；`Settings` 与 `Exif` 互不引用 |
| | `Core.Database` / `Core.Memory` | B0（`Core.Design` / `Diagnostics` / `Identity` / `Imaging` / `Platform`） | 数据与内存两条平行基底，B1 内部零互引 |
| | `Core.Color` → `Core.Decoding`（含 `.Heif`） | B0 + `Core.Memory`（`Decoding` 另引 `Core.Color`） | 色彩与解码单向子链；`Color` 零回引 `Decoding` |
| | `Core.RawDevelop` | B0 `Core.Storage` / `Core.Platform` + B1 `Core.Storage.IO` / `Core.Exif` / `Core.Memory` | DCP/LCP 摘要与本地 Profile 目录索引、原生引擎端口与 Renderer 内存客户端；DCP 指纹核心 `DcpProfileDigest` 纯 BCL 零内部引用 |
| **B2** | `Core.Library` → `Core.Rating`（含 `.Sync`） | B0/B1 + `Core.Library` + `Core.Rating.Sync` | 评分业务子链；`Core.Rating.Sync` 只依赖 B0/B1 |
| | `Core.Library` → `Core.Image` → `Core.AI` | B0/B1 + `Core.Library`（`Core.AI` 另引 `Core.Image`） | 影像与分析子链；`Core.Library` 零依赖其他 B2 |
| | `Core.RawDevelopSession` | B0 `Core.Storage` / `Core.Diagnostics` + B1 `Core.RawDevelop` / `Core.Exif` / `Core.Database` / `Core.Storage.IO` | RAW 调色会话与导出队列叶节点，不依赖其他 B2 或主屏 LRU |
| **B3** | `Bootstrap` / `ViewModels` / `ViewModels.Settings` / `ViewModels.Analysis` / `ViewModels.RawDevelop` | 仅 B0–B2（`ViewModels` 基类零内部依赖） | 互不引用、零 `ViewModels.Main` 依赖的独立叶节点 |
| | `ViewModels.Hosting` / `ViewModels.Main.File` / `ViewModels.Tools` | B0–B2 + `Settings`（`Tools` 另引 `Analysis`） | 经窄端口服务主屏，零回引 `ViewModels.Main` |
| | `ViewModels.Main`（组合根） | B0–B2 + `Bootstrap` + `Hosting` + `Settings` + `Main.File` + `Tools` | 单向持有子 VM 与宿主通道，完成全应用装配 |

### 机检红线（0 白名单）

[ArchitectureDependencyChecks.cs](../Tools/CoreContractCheck/ArchitectureDependencyChecks.cs) 直接解析 `PhotoViewer.dll` 元数据与方法体 IL，锁死以下 7 类门禁：

1. **未登记命名空间**：所有 `PhotoViewer.*` 命名空间必须已登记层级归属（`ARCH-01`）。
2. **根命名空间零类型**：`PhotoViewer` 与 `PhotoViewer.Core` 不得承载任何类型（`ARCH-01`）。
3. **跨层逆向边为 0**：禁止 `B(n) -> B(>n)`（`ARCH-01`）。
4. **同层成环为 0**：同层命名空间依赖图强连通分量为 0（`ARCH-01`）。
5. **VM 端口与反向边（`APP-03`）**：`FolderViewModel`、`ToolsViewModel`、`ThumbnailListViewModel`、`SimilarityPanelViewModel` 不得持有 `MainViewModel` 字段/属性/构造参数；`ViewModels.Main.File` 与 `ViewModels.Tools` 到 `ViewModels.Main` 类型边为 0；`ViewModels.Analysis` 到 `ViewModels.Main*` 与 `ViewModels.Tools` 类型边为 0。
6. **评分与装配隔离（`APP-03` / `RSYNC-05` / `APP-04`）**：`Core.Rating*` 到 `Core.AI` 与 `ViewModels*` 类型边为 0；`PhotoViewer.Bootstrap` 到 `ViewModels*` 类型边为 0。
7. **B0 零反射绕过**：`Core.Platform` 禁止出现 `AppPlatformRegistry`；`Core/Platform` 与 `Core/Storage` 源码禁止出现 `PhotoViewer.Core.Decoding.` / `.Memory.` / `.Settings.` 等跨层类型名字符串。

> **说明**：[CoreContractCheck](../Tools/CoreContractCheck/ArchitectureDependencyChecks.cs) 按上述链路扫描实际编译产物 `PhotoViewer.dll`，任一新增命名空间或跨模块引用破坏规则均会在自检阶段直接拦截。

---

## 4. 五大框架边界（敲定边界）

### 4.1 层间职责切分边界（一句话判据）

- **B0（原语与纯契约）**：定义跨端数据形状、端口接口、数据根/活跃闸/冻结闸/日志门面，**不含任何 I/O 实现、缓存策略或 UI 编排**。
- **B1（资源治理与底层引擎）**：管理物理资源与单点技术引擎（本地 I/O、SQLite 三库、设置持久化、缓冲池/准入、色彩、解码调度、XMP 评分原位写与调色 sidecar 事务写），**不知道照片组、主列表或页面状态**。
- **B2（领域模型与业务流水线）**：承载照片目录实体与异步业务状态机（同名分组、分级展示缓存/会话/预取、全来源评分事务、AI/CV 提取与分析缓存），**不持有平台窗口或 ViewModel**。
- **B3（应用编排与启动装配）**：一侧通过 `AppBootstrap` 收口平台强类型注入与冻结，另一侧通过 `ViewModels.*` 投影可绑定状态、协调外部打开与目录会话，**不直接实现平台渲染或原生控件**。
- **B4（平台适配与共享源）**：实现 B0/B1/B3 声明的平台端口、执行五段启动装配、消费 `PhotoViewer.Shared` 纯几何与命令表，**不绕过 B2/B3 自建领域状态机**。

### 4.2 状态所有权边界（`ARCH-03`、`APP-06`）

- **单活动主窗口 / 单主列表前提**：进程内不支持并发多个独立主浏览实例。
- **进程级设施**：`MemoryGovernor`、`ImageBufferPool`、`BitmapLoader` 统一缓存、`DecodeScheduler`、三库门面（`PhotoLibraryDatabase` / `PhotoDatabase` / `IoMetadataCacheDatabase`）、`SettingsRepository`、`StorageWriteLock`、推理会话、进程级特征/分析缓存（`DinoFeatureCache` / `AnalysisResultCache`）、`AppLog` 与 `ApplicationActivityGate`。
- **工作区级实例**：`OpenRequestChannel`、`OpenCoordinator`、`FolderLoadSession`、`PhotoLoadSession`、`SessionMetadataCache` 与全部 `ViewModel` 实例。
- **前后台与关闭约束**：
  - 移动端退后台仅更新进程唯一 `ApplicationActivityGate`（推进活跃代际，取消在途预取与批量特征索引，已落盘分组保留；桌面窗口失焦不改变活跃状态）。
  - 工作区级对象在 `Dispose` 或目录切换时只能取消自身令牌与释放自身访问租约，**严禁关停进程级设施**（如 `DecodeScheduler.Shutdown` 或关闭共享库连接）。
  - 进程级回收只由宿主关闭序列逆序执行（`APP-06` 第 1–7 步）：停受理新请求与取消在途加载 → 有界等待 `DiskWriteTracker` 不可取消写盘区间 → 释放 `PhotoLoadSession` → 释放 `MainViewModel` 与窗口租约 → 刷写设置与视图状态 → 停止 `DecodeScheduler` → 释放 `ImageBufferPool`、`MemoryGovernor` 与 `AppLog`。

### 4.3 启动装配与冻结模型（`ARCH-02`、`APP-04`、`APP-05`）

1. **五段装配序**：进程环境（数据根 + 日志 + 卷探测 + 单实例）→ UI 调度（`IUiDispatcher`）→ 平台基础设施（解码/预算/存储/资源/选择器/布局口径/可选推理加速）→ 持久化与根会话（`SettingsRepository` + `IViewStateStore` + `OpenRequestChannel` + `MainViewModel` + `PhotoLoadSession`）→ 宿主接线（主窗口/外部打开/系统内存与前后台信号）。
2. **17 槽强类型分类（[AppPlatformSlot](../PhotoViewer/Bootstrap/AppPlatformSlot.cs)）**：

| 槽位分组 | 必需性 | 包含槽位（`AppPlatformSlot`） | 注入目标 / 校验口径 |
|---|---|---|---|
| **环境与调度（5 槽）** | 必需 | `LogSink`、`UiDispatcher`、`AppResourceProvider`、`LayoutCapabilities`、`ExternalOpenBridge` | B0 门面 / B3 桥接与口径 |
| **存储与持久化（5 槽）** | 必需 | `StorageProfileProbe`、`StorageAccessSessionFactory`、`FilePicker`、`SettingsStore`、`ViewStateStore` | B0/B1 存储与设置载体 |
| **解码与内存（6 槽）** | 必需 | `PresentationDecoder`、`PresentationEncodingPolicy`、`HeifDecoder`、`RawDecoder`、`PerformanceBudget`、`MemoryBudgetProvider` | B1 解码与内存门面（`PresentationDecoder`+`Policy` 整体判定） |
| **推理加速（1 槽）** | 可选 | `InferenceAccelerator`（仅 AI 版；未注入按 CPU 运行并记日志） | B3 `AppBootstrap` 记录回退契约 |

3. **一次性冻结**：装配结束调用 `AppBootstrap.VerifyAssemblyComplete`（要求 `AppDataRoot` 已就绪），缺失必需项一次性抛出 `AppAssemblyIncompleteException`；通过后冻结 B0 `PlatformFreezeGate` 与 `AppLog.Freeze`。常规运行再次注入不同实现抛 `InvalidOperationException`（等值登记幂等，供 Activity/Scene 重建复用）；验收与压测只能在覆盖数据根运行中经 `AppBootstrap.BeginAcceptanceIsolation` 打开显式隔离窗口。

### 4.4 反向通信模式（`ARCH-01`、`ARCH-09`）

- **窄端口注入**：下层声明窄接口，上层实现并注入——如 `IListThumbnailAccess`（B2 `Core.Image` → `Core.Library`）、`IPrefetchBrowseSource` / `IPrefetchSettingsSource`（B3 → B2 `Core.Image`）、`IRatingGroupSource` / `IRatingSourceContext` / `IRatingSettings` / `IRatingProjectionSink`（B3 `MainViewModel` → B2 `Core.Rating`）、`IAnalysisHost`（B4 → B3 `ViewModels.Analysis`）、`IFolderHost` / `IFilePaneHost` / `IToolsHost`（B3 组合根 → 子 VM）、`INativeSettingsPresenter` / `INativeWindowPresenter`（B4 → B3 `ViewModels.Hosting`）。
- **领域事件 + UI 线程封送**：B0–B2 领域事件（如 `PhotoDatabase.FeatureWritten` / `DatabaseReset`、`BitmapLoader.CacheStatusChanged`、`MemoryGovernor.Probed`、`SettingsRepository.StateChanged`）可在任意线程触发；B3 订阅方负责经 `IUiDispatcher` 封送，工作区级订阅方必须在 `Dispose` 中对称注销；B3 对宿主暴露的事件与可绑定属性仅在 UI 线程触发。
- **跨层落点裁决口诀**：
  - 下层类型需要**读取上层状态或触发上层动作**（如预取读取当前列表、子 VM 请求打开/切图）→ 在**下层定义窄端口接口**，由上层注入。
  - 下层完成任务后需要**广播状态变化**（如特征写库、缓存失效、内存探测）→ 由**下层发布领域事件**，上层按需订阅并在 B3 封送至 UI 线程。
  - 两个同层模块需要**共享契约或数据结构**（如 `DecodedImage`、`StorageItemId`、`ImageFile`）→ 下沉至**同层前驱或 B0 纯契约层**，禁止同层互引或反射字符串绕过。

### 4.5 版别与压测边界（`ARCH-05`、`ARCH-06`、`ARCH-08`、`DATA-07`、`APP-07`）

- **唯一版别开关**：`PhotoViewerEdition=standard|ai`（无默认值，[Directory.Build.props](../Directory.Build.props) 据此派生产品键 `photoviewer.standard` / `photoviewer.ai`、包名、显示名与独立的 `AppDataRoot` 数据根，设置/三库/日志/缓存完全隔离）。
- **编译期分版剥离**：`ai` 定义 `PHOTOVIEWER_DINO` 并引入 ONNX/MathNet；`standard` 在 [PhotoViewer.csproj](../PhotoViewer/PhotoViewer.csproj) 中直接排除 10 个 DINO/相似源文件，后台与前端均无 DINO 入口与清库入口。
- **压测条件编译**：`PhotoViewer.Benchmark`（[StressFlipDriver.cs](../PhotoViewer/StressFlipDriver.cs)）仅在 `DEBUG || PHOTOVIEWER_BENCHMARK` 编译；Release 正式包零包含，运行时消费隔离数据根与 `IDisplayLoadSignal`。
- **数据根与隔离规则**：`AppDataRoot` 按产品键解析桌面/移动私有目录；测试、契约检查与真机压测必须显式注入隔离覆盖根（`ARCH-06`、`ARCH-08`、`APP-07`），禁止读写常规产品数据根。

---

## 5. 逻辑落点速查表

| 需求 / 场景 | 归属层 | 命名空间与模块手册 | 关键文件入口 | 越界红线 |
|---|---|---|---|---|
| 文案、多语言占位符与设计令牌 | B0 | `Core.Design` · [手册](../PhotoViewer/Core/Design/AGENTS.md) | `DesignTokens.g.cs` · `StringCatalog.cs` · `Strings.g.cs` | 禁手改 `.g.cs`；平台光学间距仅在入口设 `CjkAutoSpacing` |
| 数据根、活跃闸、UI 调度与冻结 | B0 | `Core.Platform` · [手册](../PhotoViewer/Core/Platform/AGENTS.md) | `AppDataRoot.cs` · `ApplicationActivityGate.cs` · `DiskWriteTracker.cs` · `PlatformFreezeGate.cs` | 禁保留 `AppPlatformRegistry` 或跨层反射字符串；禁在模块硬编码数据目录 |
| 存储契约、介质画像与本地 I/O | B0 / B1 | `Core.Storage` / `.IO` · [手册](../PhotoViewer/Core/Storage/AGENTS.md) | `StorageRefs.cs` · `StorageProfile.cs` · `IO/LocalStorageRefs.cs` · `IO/MaterializedFileCache.cs` · `IO/StorageWriteLock.cs` | B0 禁包含 I/O 实现；身份比较只用 `StorageItemId`，禁比路径字符串；物理写事务共用 STOR-09 锁 |
| 照片身份探针、L1–L3 与指纹 | B0 | `Core.Identity` · [手册](../PhotoViewer/Core/Identity/AGENTS.md) | `PhotoIdentityProbe.cs` · `PhotoIdentityMatcher.cs` · `PhotoFingerprint.cs` | 身份匹配严禁用 `ModifiedDate` 或视觉相似度；`Enrich` 只补空列 |
| 三库持久化与隔离迁移 | B1 | `Core.Database` · [手册](../PhotoViewer/Core/Database/AGENTS.md) | `PhotoLibraryDatabase.cs` · `PhotoDatabase.cs` · `IoMetadataCacheDatabase.cs` | 禁跨库探测/删除；`library.db` 禁删库；`journal_mode=WAL` 仅初始化写一次 |
| EXIF/XMP 读取、评分原位写与调色 sidecar | B1 | `Core.Exif` · [手册](../PhotoViewer/Core/Exif/AGENTS.md) | `ExifLoader.cs` · `ContainerRatingStore.cs` · `XmpRatingSpanLocator.cs` · `XmpDevelopSidecarWriter.cs` · `*XmpContainerAdapter.cs` | 禁正则/全文扫描定位 XMP；容器适配器只读不写；评分与调色写路径分离；PNG 内嵌禁写 |
| 色彩空间、解码调度与 HEIF/RAW | B1 | `Core.Color` / `Core.Decoding` · [Color](../PhotoViewer/Core/Color/AGENTS.md) · [Decoding](../PhotoViewer/Core/Decoding/AGENTS.md) | `ColorEngine.cs` · `DecodeScheduler.cs` · `SkiaImageCodec.cs` · `Heif/FastHeifDecoder.cs` · `HeifLoader.cs` · `RawLoader.cs` | `Core.Color` 禁引 `Core.Decoding`；F16 缩放禁走 Skia 画布；不引 B4 `PhotoViewer.Heif` |
| DCP/LCP 摘要、本地 Profile 目录、原生引擎与 Renderer 内存客户端 | B1 | `Core.RawDevelop` · [手册](../PhotoViewer/Core/RawDevelop/AGENTS.md) | `DcpProfileDigest.cs` · `ProfileCatalog.cs` · `IRawDevelopEngine.cs` · `RawDevelopNativeEngine.cs` · `RawDevelopMemoryClient.cs` | DCP 语义摘要走 `IDcpProfileFingerprint`；引擎只收本机路径且实例调用须串行；内存 `Trim` 非阻塞投递单飞 drop |
| 缓冲池、准入票面与四级压力 | B1 | `Core.Memory` · [手册](../PhotoViewer/Core/Memory/AGENTS.md) | `MemoryGovernor.cs` · `ImageBufferPool.cs` · `DecodeContext.cs` · `BatchAnalysisContext.cs` | 非 P0 准入不足直接拒批（禁排队等待）；P0 豁免但必须记账；`Trim` 禁阻塞 |
| 展示缓存、加载会话、预取与缩略图 | B2 | `Core.Image` · [手册](../PhotoViewer/Core/Image/AGENTS.md) | `BitmapLoader.cs` · `PhotoLoadSession.cs` · `BitmapPrefetcher.cs` · `ThumbnailService.cs` | 预取只解代理且禁挤掉更高排名项；100% 与细节预览必走 Full；租约成对释放 |
| 照片实体与同名合并分组 | B2 | `Core.Library` · [手册](../PhotoViewer/Core/Library/AGENTS.md) | `ImageFile.cs` · `PhotoGroupMap.cs` · `ListThumbnailAccess.cs` | 禁反向引用 `Core.Image`；组级显示名与冲突不缓存在单文件实例内 |
| 全来源评分事务与星级同步 | B2 | `Core.Rating` / `.Sync` · [手册](../PhotoViewer/Core/Rating/AGENTS.md) | `RatingService.cs` · `PhotoRatingCoordinator.cs` · `Sync/RatingSyncPlanner.cs` · `Sync/RatingSyncExecutor.cs` | 机检禁引 `Core.AI` 与 `ViewModels*`；主屏禁自动新建 `.xmp`；写盘进 `DiskWriteTracker` |
| AI/CV 提取、抖动与分析缓存 | B2 | `Core.AI` · [手册](../PhotoViewer/Core/AI/AGENTS.md) | `FolderFeatureIndexer.cs` · `SimilarityService.cs` · `CvGridExtractor.cs` · `ShakeFlagService.cs` · `AnalysisResultCache.cs` | 派生图现算不入库；标准版 7 个 DINO 文件编译移除；推理与模型资源不绕过 `AppResources` |
| RAW 调色会话、sidecar 写回扇出与导出队列 | B2 | `Core.RawDevelopSession` · [手册](../PhotoViewer/Core/RawDevelopSession/AGENTS.md) | `RawDevelopSession.cs` · `IRawDevelopMetadataRefreshSink.cs` · `RawDevelopSessionModels.cs` | 引擎只读本机路径；XMP/写回用原始 `IFileRef`；远端禁写；关闭先停 worker 再 `photo.Dispose` 后释放物化租约 |
| 分析栏与诊断页呈现器 | B3 | `ViewModels.Analysis` · [手册](../PhotoViewer/ViewModels/Analysis/AGENTS.md) | `AnalysisPresenter.cs` · `IAnalysisHost.cs` · `DinoDiagnosticPresenter.cs` · `CvDiagnosticPresenter.cs` | 机检禁引 `ViewModels.Main*` 与 `ViewModels.Tools`；诊断页禁写库 |
| 设置模型、仓库、手势与命令 | B1 / B0 / B3 | `Core.Settings` · `Core.Input` · `ViewModels.Settings` · [Settings](../PhotoViewer/Core/Settings/AGENTS.md) · [VM](../PhotoViewer/ViewModels/Settings/AGENTS.md) | `AppSettings.cs` · `SettingsRepository.cs` · `GestureModels.cs` · `SettingsViewModel.Presentation.cs` | 手势枚举名值冻结禁改；展示刷新只走 `PresentationChanged` 正向白名单；草稿关闭一次提交 |
| 主屏组合根、目录打开与筛选 | B3 | `ViewModels.Main` / `.File` / `.Tools` · [Main](../PhotoViewer/ViewModels/Main/AGENTS.md) · [Tools](../PhotoViewer/ViewModels/Tools/AGENTS.md) | `MainViewModel.cs` · `OpenCoordinator.cs` · `FolderLoadSession.cs` · `File/PhotoListProjection.cs` | 机检禁子 VM 持 `MainViewModel` 或 `File`/`Tools` 回引 `Main`；筛选排序唯一收口在 `PhotoListProjection` |
| 外部打开通道与宿主端口 | B3 | `ViewModels.Hosting` · [手册](../PhotoViewer/ViewModels/Hosting/AGENTS.md) | `OpenRequestChannel.cs` · `NativeSettingsPresenter.cs` · `NativeSettingsSession.cs` · `NativeWindowPresenter.cs` | 禁全局静态打开队列；端口禁引 `ViewModels.Tools` 防 B3 同层环 |
| 四端强类型启动装配与自检 | B3 | `Bootstrap` · [手册](../PhotoViewer/Bootstrap/AGENTS.md) | `AppBootstrap.cs` · `AppPlatformSlot.cs` | 机检禁引 `ViewModels*`；禁弱类型槽或缺失必需项静默回退 |
| 四端原生壳、渲染、共享几何与解码 | B4 | 四端 `Core/` + `Native/` + 共享源 · [Shared](../PhotoViewer.Shared/AGENTS.md) · [Apple](../PhotoViewer.Apple/AGENTS.md) · [Heif](../PhotoViewer.Heif/AGENTS.md) | 见 §6.5 四端入口与适配矩阵 | `PhotoViewer.Shared` 仅限纯 C#；`PhotoViewer.Heif` 禁链进 Apple；几何与命令不复制分叉 |

---

## 6. 逐层结构与模块导航（B0 → B1 → B2 → B3 → B4）

### 6.1 B0：基础原语与纯契约

仅承载平台中立契约、生成令牌与进程基元，零重 I/O、零缓存状态、零上层引用。

| 命名空间 | 职责边界 | 模块手册 / 文档 | 关键代表文件 |
|---|---|---|---|
| `PhotoViewer.Core.Design` | 设计令牌、文案目录、`CjkAutoSpacing` 与提示文本纯格式化 | [Core/Design/AGENTS.md](../PhotoViewer/Core/Design/AGENTS.md) | `DesignTokens.g.cs` · `Strings.g.cs` · `StringCatalog.cs` · `PhotoHintText.cs` |
| `PhotoViewer.Core.Platform` | 数据根、活跃闸、UI 调度、写盘追踪、装配冻结闸 | [Core/Platform/AGENTS.md](../PhotoViewer/Core/Platform/AGENTS.md) · [00-architecture.md](../Design/backend/00-architecture.md) | `AppDataRoot.cs` · `ApplicationActivityGate.cs` · `DiskWriteTracker.cs` · `PlatformFreezeGate.cs` · `UiDispatcher.cs` |
| `PhotoViewer.Core.Diagnostics` | 轻量 `ILoggerFactory` 门面与私有滚动日志文件 | [Core/Diagnostics/AGENTS.md](../PhotoViewer/Core/Diagnostics/AGENTS.md) · [00-architecture.md](../Design/backend/00-architecture.md)（`ARCH-07`） | `AppLog.cs` · `AppLogFactory.cs` · `AppLogFileSink.cs` |
| `PhotoViewer.Core.Storage` | 存储引用、能力、介质画像、访问租约与选择器契约 | [Core/Storage/AGENTS.md](../PhotoViewer/Core/Storage/AGENTS.md) · [01-storage.md](../Design/backend/01-storage.md) | `StorageRefs.cs` · `StorageItemId.cs` · `StorageProfile.cs` · `StorageCapabilities.cs` · `StorageAccessSession.cs` |
| `PhotoViewer.Core.Identity` | 确定性身份探针、L1–L3 匹配与兼容指纹 | [Core/Identity/AGENTS.md](../PhotoViewer/Core/Identity/AGENTS.md) · [02-identity-db.md](../Design/backend/02-identity-db.md) | `PhotoIdentityProbe.cs` · `PhotoIdentityText.cs` · `PhotoIdentityMatcher.cs` · `PhotoFingerprint.cs` |
| `PhotoViewer.Core.Imaging` | 像素载体、色彩标签、纯像素置换与方向几何 | [Core/Imaging/AGENTS.md](../PhotoViewer/Core/Imaging/AGENTS.md) · [04-decode-cache.md](../Design/backend/04-decode-cache.md) | `DecodedImage.cs` · `ImageColorSpace.cs` · `PixelTransform.cs` · `ImageOrientationMapping.cs` · `ProxyFitBox.cs` |
| `PhotoViewer.Core.Input` | 冻结的手势/修饰键持久化模型与无状态映射 | [Core/Input/AGENTS.md](../PhotoViewer/Core/Input/AGENTS.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（`CONF-05`） | `GestureModels.cs` |

### 6.2 B1：资源治理与底层引擎

封装本地文件系统与流、SQLite 三库、设置持久化、内存压力与缓冲池、色彩引擎、解码调度及容器元数据读写。

| 命名空间 | 职责边界 | 模块手册 / 文档 | 关键代表文件 |
|---|---|---|---|
| `PhotoViewer.Core.Storage.IO` | 本地引用、身份规范化、卷探测槽、头部预读、物化缓存与物理写事务锁 | [Core/Storage/AGENTS.md](../PhotoViewer/Core/Storage/AGENTS.md) · [01-storage.md](../Design/backend/01-storage.md) | `LocalStorageRefs.cs` · `LocalStorageIdentity.cs` · `LocalStorageProfile.cs` · `BufferedHeaderStream.cs` · `MaterializedFileCache.cs` · `StorageWriteLock.cs` |
| `PhotoViewer.Core.Memory` | 迟滞压力状态机、在途 CAS 准入、像素缓冲池与票面 | [Core/Memory/AGENTS.md](../PhotoViewer/Core/Memory/AGENTS.md) · [05-memory.md](../Design/backend/05-memory.md) | `MemoryGovernor.cs` · `ImageBufferPool.cs` · `DecodeContext.cs` · `BatchAnalysisContext.cs` · `PerfTrace.cs` |
| `PhotoViewer.Core.Database` | 三库门面、迁移备份、WAL 并发治理与特征写入闸 | [Core/Database/AGENTS.md](../PhotoViewer/Core/Database/AGENTS.md) · [02-identity-db.md](../Design/backend/02-identity-db.md) | `PhotoLibraryDatabase.cs` · `PhotoDatabase.cs` · `IoMetadataCacheDatabase.cs` · `PhotoFeatureWriteNotice.cs` |
| `PhotoViewer.Core.Settings` | 不可变设置、源生成编解码、单写者仓库与草稿会话 | [Core/Settings/AGENTS.md](../PhotoViewer/Core/Settings/AGENTS.md) · [07-settings-app.md](../Design/backend/07-settings-app.md) | `AppSettings.cs` · `SettingsDocumentCodec.cs` · `SettingsRepository.cs` · `SettingsSession.cs` · `FeatureExposurePolicy.cs` |
| `PhotoViewer.Core.Color` | `SKColorSpace` 映射、JPEG APP2/APP1 嗅探与并行转换 | [Core/Color/AGENTS.md](../PhotoViewer/Core/Color/AGENTS.md) · [04-decode-cache.md](../Design/backend/04-decode-cache.md)（`DEC-02`） | `ColorEngine.cs` · `JpegColorMetadata.cs` · `SkColorSpaces.cs` |
| `PhotoViewer.Core.Decoding`（含 `.Heif`） | 四级调度器、Skia 像素原语、解码端口、HEVC 瓦片硬解框架与增强/直方图 | [Core/Decoding/AGENTS.md](../PhotoViewer/Core/Decoding/AGENTS.md) · [04-decode-cache.md](../Design/backend/04-decode-cache.md) | `DecodeScheduler.cs` · `SkiaImageCodec.cs` · `HeifLoader.cs` · `RawLoader.cs` · `Heif/FastHeifDecoder.cs` · `ILibHeifFallbackDecoder.cs` |
| `PhotoViewer.Core.Exif`（含 `Sony/` 子目录） | EXIF/XMP 加载、容器只读定位、评分原位安全改写、调色 sidecar 事务写与 Sony 解密 | [Core/Exif/AGENTS.md](../PhotoViewer/Core/Exif/AGENTS.md) · [03-exif-rating.md](../Design/backend/03-exif-rating.md) | `ExifLoader.cs` · `RatingSourceReader.cs` · `ContainerRatingStore.cs` · `XmpRatingSpanLocator.cs` · `XmpDevelopSidecarWriter.cs` · `Sony/SonyMakernoteParser.cs` |
| `PhotoViewer.Core.RawDevelop` | DCP 语义指纹、LCP 全文件 MD5、本地 Profile 目录与备份包、原生引擎端口与实现、Renderer 内存客户端 | [Core/RawDevelop/AGENTS.md](../PhotoViewer/Core/RawDevelop/AGENTS.md) | `DcpProfileDigest.cs` · `ProfileCatalog.cs` · `IRawDevelopEngine.cs` · `RawDevelopNativePhoto.cs` · `RawDevelopMemoryClient.cs` |

### 6.3 B2：领域模型与业务流水线

建立照片与同名分组模型，驱动分级解码缓存、邻图预取、全来源评分事务及 DINO/CV 特征流水线。

| 命名空间 | 职责边界 | 模块手册 / 文档 | 关键代表文件 |
|---|---|---|---|
| `PhotoViewer.Core.Library` | 单文件实体、同名合并分组与列表缩略图端口 | [Core/Library/AGENTS.md](../PhotoViewer/Core/Library/AGENTS.md) | `ImageFile.cs` · `PhotoGroupMap.cs` · `ListThumbnailAccess.cs` |
| `PhotoViewer.Core.Image` | 统一 LRU、在途去重、展示会话、纯代理预取与分析租约 | [Core/Image/AGENTS.md](../PhotoViewer/Core/Image/AGENTS.md) · [04-decode-cache.md](../Design/backend/04-decode-cache.md) | `BitmapLoader.cs` · `BitmapCacheStore.cs` · `PhotoLoadSession.cs` · `BitmapPrefetcher.cs` · `AnalysisImageFacade.cs` |
| `PhotoViewer.Core.Rating`（含 `.Sync`） | 组级评分事务、主屏评分协调与矩阵式星级同步引擎 | [Core/Rating/AGENTS.md](../PhotoViewer/Core/Rating/AGENTS.md) · [03-exif-rating.md](../Design/backend/03-exif-rating.md) | `RatingService.cs` · `PhotoRatingCoordinator.cs` · `Sync/RatingSyncWorkspaceBuilder.cs` · `Sync/RatingSyncPlanner.cs` · `Sync/RatingSyncExecutor.cs` |
| `PhotoViewer.Core.AI` | CV 网格与抖动服务、分析派生缓存；AI 版含 DINO 提取与相似聚类 | [Core/AI/AGENTS.md](../PhotoViewer/Core/AI/AGENTS.md) · [06-ai-analysis.md](../Design/backend/06-ai-analysis.md) | `CvGridExtractor.cs` · `ShakeFlagService.cs` · `AnalysisComputer.cs` · `AnalysisResultCache.cs` · `FolderFeatureIndexer.cs`（AI）· `SimilarityService.cs`（AI） |
| `PhotoViewer.Core.RawDevelopSession` | RAW 调色单窗会话、D4 只读保护、sidecar 事务写与刷新扇出、独占导出队列与渲染防抖 | [Core/RawDevelopSession/AGENTS.md](../PhotoViewer/Core/RawDevelopSession/AGENTS.md) · [EXIF-06](../Design/backend/03-exif-rating.md) · [MEM-05](../Design/backend/05-memory.md) | `RawDevelopSession.cs` · `IRawDevelopMetadataRefreshSink.cs` · `RawDevelopSessionModels.cs` |

### 6.4 B3：应用编排与启动装配

收口四端平台端口校验与冻结，并向原生壳提供无 UI 框架依赖的状态投影、命令目录与宿主端口。

| 命名空间 | 职责边界 | 模块手册 / 文档 | 关键代表文件 |
|---|---|---|---|
| `PhotoViewer.Bootstrap` | 17 槽强类型注册、装配完整性自检与 `PlatformFreezeGate` 冻结 | [Bootstrap/AGENTS.md](../PhotoViewer/Bootstrap/AGENTS.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（`APP-04/05`） | `AppBootstrap.cs` · `AppPlatformSlot.cs` |
| `PhotoViewer.ViewModels` | 共享 VM 基类（零内部依赖） | [ViewModels/ViewModelBase.cs](../PhotoViewer/ViewModels/ViewModelBase.cs) | `ViewModelBase.cs` |
| `PhotoViewer.ViewModels.Hosting` | 外部打开通道、原生设置/窗口/调色窗口展示器端口与草稿会话 | [ViewModels/Hosting/AGENTS.md](../PhotoViewer/ViewModels/Hosting/AGENTS.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（`CONF-03` / `APP-01`） | `OpenRequestChannel.cs` · `NativeSettingsPresenter.cs` · `NativeSettingsSession.cs` · `NativeWindowPresenter.cs` · `RawDevelopWindowPresenter.cs` |
| `PhotoViewer.ViewModels.Settings` | 五页设置状态与展示失效正向白名单 `PresentationChanged` | [ViewModels/Settings/AGENTS.md](../PhotoViewer/ViewModels/Settings/AGENTS.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（`CONF-01–04`） | `SettingsViewModel.cs` · `SettingsViewModel.Presentation.cs` · `SettingsViewModel.Persistence.cs` |
| `PhotoViewer.ViewModels.Analysis` | 跨端分析栏状态机与 DINO/CV 诊断呈现器 | [ViewModels/Analysis/AGENTS.md](../PhotoViewer/ViewModels/Analysis/AGENTS.md) · [06-ai-analysis.md](../Design/backend/06-ai-analysis.md)（`AI-05/06`） | `AnalysisPresenter.cs` · `IAnalysisHost.cs` · `DinoDiagnosticPresenter.cs`（AI）· `CvDiagnosticPresenter.cs` |
| `PhotoViewer.ViewModels.Tools` | 工具窗口首页、EXIF 详情、诊断转发与星级同步 VM | [ViewModels/Tools/AGENTS.md](../PhotoViewer/ViewModels/Tools/AGENTS.md) · [03-exif-rating.md](../Design/backend/03-exif-rating.md)（`RSYNC-*`） | `ToolsViewModel.cs` · `ToolsHostPorts.cs` · `ExifDetailViewModel.cs` · `RatingSyncViewModel.cs` |
| `PhotoViewer.ViewModels.Main` / `.File` | 主屏组合根、打开协调、目录会话、文件投影与预取端口适配 | [ViewModels/Main/AGENTS.md](../PhotoViewer/ViewModels/Main/AGENTS.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（`APP-01–03`） | `MainViewModel.cs` · `OpenCoordinator.cs` · `FolderLoadSession.cs` · `File/PhotoListProjection.cs` · `File/PrefetchPorts.cs` |
| `PhotoViewer.ViewModels.RawDevelop` | 独立调色窗口状态投影与命令转发，禁止回引 `ViewModels.Main` | [ViewModels/RawDevelop/AGENTS.md](../PhotoViewer/ViewModels/RawDevelop/AGENTS.md) · [00-architecture.md](../Design/backend/00-architecture.md) | `RawDevelopWindowViewModel.cs` |

### 6.5 B4：四端启动装配、共享源链接矩阵与压测

B4 负责将共享核心与原生系统能力接线，并消费共享纯几何/命令源：

#### 四端启动装配入口与 `Core/` 适配

| 平台头工程 | 启动与装配入口 | 外部打开桥接 | `Core/` 平台适配职责 |
|---|---|---|---|
| **Windows** ([AGENTS](../PhotoViewer.Windows/AGENTS.md)) | [Program.cs](../PhotoViewer.Windows/Program.cs) → [WindowsNativeApplication.cs](../PhotoViewer.Windows/Native/WindowsNativeApplication.cs) + [App.xaml.cs](../PhotoViewer.Windows/App.xaml.cs) | `WindowsOpenPaths` + `WindowsSingleInstance` | `WindowsPresentationDecoder` / `EncodingPolicy`、`WindowsHardwareHevcDecoder` + `LibHeifDecoder`、`WindowsRawDecoder`、`WindowsGpuColor`、`WindowsMemoryBudgetProvider`、`WindowsPerformanceBudget`、`WindowsStorageProfileProbe` |
| **macOS** ([AGENTS](../PhotoViewer.Mac/AGENTS.md)) | [Program.cs](../PhotoViewer.Mac/Program.cs) → [MacNativeApplication.cs](../PhotoViewer.Mac/Native/MacNativeApplication.cs) | `MacOpenPaths` | `MacHeifDecoder`、`MacRawDecoder`、`MacMemoryBudgetProvider`、`MacPresentationEncodingPolicy`；主图/Metal/存储/卷探测/日志/输入映射复用 `PhotoViewer.Apple` |
| **iOS / iPadOS** ([AGENTS](../PhotoViewer.iOS/AGENTS.md)) | [Main.cs](../PhotoViewer.iOS/Main.cs) → [iOSNativeAppDelegate.cs](../PhotoViewer.iOS/Native/iOSNativeAppDelegate.cs) + [iOSSceneBridge.cs](../PhotoViewer.iOS/Native/iOSSceneBridge.cs) + [iOSNativeShell.cs](../PhotoViewer.iOS/Native/iOSNativeShell.cs) | `iOSExternalOpenBridge` | `iOSStorageAccessSessionFactory` / `Session` / `iOSScopedStorageRefs`、`iOSHeifDecoder`、`iOSRawDecoder`、`iOSMemoryBudgetProvider`、`iOSPerformanceBudget`、`iOSPresentationEncodingPolicy`；其余复用 `PhotoViewer.Apple` |
| **Android** ([AGENTS](../PhotoViewer.Android/AGENTS.md)) | [AndroidApp.cs](../PhotoViewer.Android/AndroidApp.cs) + [AndroidBootstrapActivity.cs](../PhotoViewer.Android/AndroidBootstrapActivity.cs) → [AndroidNativeActivity.cs](../PhotoViewer.Android/AndroidNativeActivity.cs) + [AndroidNativeShell.cs](../PhotoViewer.Android/Native/AndroidNativeShell.cs) | `AndroidBootstrapActivity` → `AndroidNativeShell` | `AndroidPresentationDecoder` / `EncodingPolicy`、`AndroidHardwareHevcDecoder` / `AndroidLibHeifDecoder`、`AndroidRawDecoder`、`AndroidStorageRefs` / `StorageAccessSessionFactory` / `StorageProfileProbe`、`AndroidSettingsStorage`、`AndroidMemoryBudgetProvider`、`AndroidPerformanceBudget`、`AndroidLogProvider` |

#### Compile-Include 共享源链接矩阵与压测

| 共享源 / 压测 | 承载职责 | Windows | macOS | iOS | Android | Tools |
|---|---|---|---|---|---|---|
| **PhotoViewer.Shared** | 视口数学 `PhotoViewport`、主屏/栏位纯几何与 `InputCommandMap` | 链接 | 链接 | 链接 | 链接 | `CoreContractCheck` · `WindowsTypeCheck` |
| **PhotoViewer.Apple** | `ApplePresentationDecoder`、Metal 渲染、Apple 存储/日志/输入与验收 | — | 链接 | 链接 | — | — |
| **PhotoViewer.Heif** | `LibHeifColorDecoder`（实现 B1 `ILibHeifFallbackDecoder`，色彩/位深口径） | 链接 | — | — | 链接 | `HeifFastDecodeTest` · `WindowsTypeCheck` |
| **PhotoViewer.Benchmark** | `StressFlipDriver`（按展示列表连翻计时、压力告警注入与 JSONL 输出） | 条件编译 | 条件编译 | 条件编译 | 条件编译 | 由 `PhotoViewer.csproj` 随 `DEBUG \|\| PHOTOVIEWER_BENCHMARK` 编译 |

#### 共享源与外围工程约束要点

- **PhotoViewer.Shared**：仅允许纯 C# 数学、记录与静态表，禁止任何平台 UI 框架类型；改动须同时通过四端编译与 `WindowsTypeCheck`。
- **PhotoViewer.Apple**：只使用 Foundation / CoreGraphics / CoreAnimation / ImageIO / Metal 与共享 `PhotoViewer` 类型；AppKit / UIKit 宿主视图留在各自头工程。
- **PhotoViewer.Heif**：只依赖 `PhotoViewer`、`LibHeifSharp` 与 `SkiaSharp`；声明产物方向恒为 `1`（`OutputPreRotated`），拒绝 PQ/HLG HDR，Apple 平台不链接。
- **层外工程隔离**：`PhotoViewer.Android.Backdrop` 零产品依赖（不引用 `PhotoViewer`）；`PhotoViewer.Web` 仅依据 `Design/` 实现，不链接 .NET 代码；`Tools/` 只作为校验与诊断入口，不被任何共享或端侧工程引用。

---

## 7. 核心跨层链路落点速览

| 核心链路 | 规范与流程入口 | B4 原生壳 | B3 编排 / 装配 | B2 领域流水线 | B1 引擎与资源 | B0 基元与契约 |
|---|---|---|---|---|---|---|
| **1. 启动装配与退出** | `APP-04/05/06` · [架构 §4](../Design/architecture.md#4-平台差异化实现) | 四端启动入口注入 17 槽与生命周期回调 | `AppBootstrap.VerifyAssemblyComplete`、`MainViewModel`、`SettingsViewModel` | 注册 `MemoryGovernor` 客户端与缓存策略 | `SettingsRepository`、`DecodeScheduler`、`MemoryGovernor`、`ImageBufferPool`、`PhotoDatabase` | `AppDataRoot`、`PlatformFreezeGate`、`DiskWriteTracker`、`AppLog` |
| **2. 外部打开与目录加载** | `APP-01/02` · [架构 §5.2](../Design/architecture.md#52-外部文件打开) | 各端 `*OpenPaths` / Bridge / SAF / 安全作用域会话 | `OpenRequestChannel` → `OpenCoordinator` → `FolderViewModel` / `FolderLoadSession` → `PhotoListProjection` | `ImageFile`、`PhotoGroupMap`、`ThumbnailService` | `LocalStorageRefs`、`ExifLoader`、`RatingSourceReader`、`IoMetadataCacheDatabase` | `IFileRef`/`IFolderRef`、`StorageItemId`、`StorageProfile`、`IStorageAccessSession` |
| **3. 图片分级加载与预取** | `DEC-*` / `CACHE-*` · [架构 §5.1](../Design/architecture.md#51-图片加载流水线) | 原生 `*PresentationDecoder`、Metal/D3D11/GLES 渲染与 7 份 GPU 缓存 | `MainViewModel.CurrentFile`、`PrefetchPorts`、`ThumbnailListViewModel` | `PhotoLoadSession`、`BitmapLoader`、`InflightDecodeCoordinator`、`BitmapPrefetcher` | `DecodeScheduler`、`SkiaImageCodec`、`ColorEngine`、`HeifLoader`/`RawLoader`、`ImageBufferPool` | `DecodedImage`、`ProxyFitBox`、`ImageOrientationMapping`、`ApplicationActivityGate` |
| **4. 内存压力与准入** | `MEM-01–06` · [架构 §5.5](../Design/architecture.md#55-内存压力响应) | 四端 `*MemoryBudgetProvider`、OS 告警与 GPU 纹理修剪 | `SettingsViewModel.BitmapCache`（`Probed` 只读说明刷新） | `BitmapEvictionPolicy`、`BitmapPrefetcher`、`AnalysisResultCache`、`DinoFeatureCache` | `MemoryGovernor`、`ImageBufferPool`、`DecodeContext`、`BatchAnalysisContext` | `RollingLogFile`（`memory-events.jsonl`）、`IUiDispatcher` |
| **5. 全来源评分与星级同步** | `EXIF-*` / `RSYNC-*` · [架构 §5.3](../Design/architecture.md#53-评分与元数据同步) | 评分控件、来源浮窗、星级同步窗口/页 | `MainViewModel`、`RatingSourcesViewModel`、`RatingSyncViewModel` | `PhotoRatingCoordinator`、`RatingService`、`RatingSyncPlanner`/`Executor`、`PhotoGroupMap` | `ContainerRatingStore`、`*XmpContainerAdapter`、`XmpRatingSpanLocator`、`PhotoLibraryDatabase`、`PhotoDatabase` | `PhotoIdentityProbe`/`Matcher`、`DiskWriteTracker`、`StorageCapabilities` |
| **6. AI/CV 分析与特征提取** | `AI-01–07` · [架构 §5.4](../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引) | 四端 `*AnalysisPanel` / `IAnalysisHost`、相似面板、诊断页、ONNX EP | `AnalysisPresenter`、`Dino/CvDiagnosticPresenter`、`SimilarityPanelViewModel`（AI） | `FolderFeatureIndexer`/`Session`、`DinoFeatureCache`、`SimilarityService`、`CvGridExtractor`、`ShakeFlagService`、`AnalysisResultCache` | `PhotoDatabase`、`BatchAnalysisContext`、`DisplayCrop`、`HistogramRenderer`、`ColorEngine` | `PhotoFingerprint`、`AppResources`、`ApplicationActivityGate`、`DecodedImage` |
