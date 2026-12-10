# 设置持久化、打开编排与平台装配规范（CONF / APP）

**意图**：规定设置持久化模型、展示失效通道、输入契约、实例级外部打开流程、视图模型职责边界以及四端确定性启动与关闭序列，确保跨平台共享核心可独立验证且无隐式平台差异。

用户可见设置行为与打开规则见 [settings.md](../spec/settings.md)、[input.md](../spec/input.md)、[open.md](../spec/open.md) 与 [scope.md](../spec/scope.md)；跨模块流程索引见 [architecture.md](../architecture.md)。

---

## 第一部分：设置系统（CONF）

### CONF-01 不可变设置文档与编解码契约 · 必须

- `AppSettings` 为不可变 `sealed record`，集合属性统一使用 `ImmutableArray`，值语义判重通过 `ContentEquals` 完成；文档仅持久化行为设置，窗口几何、栏位显隐或相似面板展开等轻量视图状态归 `IViewStateStore` 独立存储。
- `SettingsDocumentCodec` 负责 `schemaVersion 2` 文档的读写与归一化：
  - **版本校验**：高于支持版本判定为 `UnsupportedVersion`，缺失版本或低于支持版本判定为 `UnsupportedLegacy`；
  - **默认值补全**：缺失字段取 `SettingsDefaults`（按平台 `IPerformanceBudget` 推导缓存内存、缓存张数、预载线程数与预载份数）；
  - **前向容错与保序合并**：忽略未知 JSON 字段与未知条目 ID；文件格式、EXIF 字段与命令快捷键三张列表按稳定 ID 与默认目录合并并保留用户排序；
  - **数值夹取**：严格夹取缩放预设、缓存张数（1–400）、缓存内存（512–32768 MB）、滚动预载延时（100–2000 ms，步进 100）、解码并发（1–32）以及相似聚类阈值/数量；
  - **策略隔离**：编解码层**必须**只作纯结构映射与归一化，严禁夹带静默篡改或丢弃持久化字段值的临时特性开关；功能开放策略与持久化模型保持分离（见 [scope.md](../spec/scope.md) SCOPE-01）。

### CONF-02 单写者仓库与损坏恢复 · 必须

- `SettingsRepository` 为设置持久化的唯一写者，初始化读取与提交写入通过内部写锁（`_writeGate`）严格串行化。
- 提交前先对比目标快照与当前 `Current` 的 `ContentEquals`，无实质变化时不触发磁盘写入；未修改的默认配置启动时不得自动生成配置文件。
- 有效提交**必须**严格按固定三步执行：归一化 → 原子持久化（`FileSettingsStore` 通过唯一临时文件与原子替换落盘；平台原生存储如 `AppleSettingsStore`、`AndroidSettingsStorage` 必须确认写入提交完成）→ 保存成功后发布新 `Current`。
- **损坏与只读保护**：
  - 读取遇到 JSON 解析失败（`Corrupted`）或旧版 schema（`UnsupportedLegacy`）时，先保留最近最多 3 份备份文件，再以默认值启动（`Recovered` / `UnsupportedLegacy`）；
  - 当读取/备份失败（`Unreadable`）或文档版本高于当前支持版本（`UnsupportedVersion`）时，置 `CanCommit = false`，此后所有提交必须失败且**必须**禁止覆盖原文件。
- 对外通知事件 `StateChanged` **必须**具备显式的线程调度契约：要么在仓库内部统一封送至 UI 线程触发，要么在契约上明确要求并由所有调用方在订阅侧调度，严禁无契约地在线程池直接回调触碰 UI 状态的订阅方。

### CONF-03 草稿会话与一次性提交 · 必须

- 设置窗口或原生设置页编辑期仅操作隔离的工作副本（`SettingsSession` / `NativeSettingsSession` 持有的 draft），编辑过程不向磁盘实时落盘；确认或关闭设置页时执行一次性校验并调用 `ApplyAsync` / `CommitAsync` 提交（见 [settings.md](../spec/settings.md) SETTINGS-05）。
- 平台设置展示器端口（`INativeSettingsPresenter`）**应当**以纯配置状态与回调契约定义端口边界，避免反向强耦合具体的 `SettingsViewModel` 内部实现细节。

### CONF-04 展示失效正向白名单 · 必须

- 主屏原生壳结构刷新的唯一通道为 `SettingsViewModel.PresentationChanged(SettingsChangeImpact)`，影响位涵盖：`Layout`、`Navigator`、`Rating`、`Exif`、`Commands`、`InputBindings`、`FileProjection`、`Analysis`、`Similarity`。
- `GetPresentationImpact` **必须**保持正向白名单语义：未显式登记的属性返回 `SettingsChangeImpact.None`；周期性内存探测与诊断文本属性（`MEM-06` / `MemoryGovernor.Probed`）只触发普通属性通知，严禁触发 `PresentationChanged`。
- 整份快照回填（`ApplySnapshot`）、三张可排序表修改以及快捷键子项变更**必须**进入批次合并，仅在最外层结束时发射一次合并后的 `SettingsChangeImpact`。
- 各平台壳在 UI 线程消费 `PresentationChanged`，仅按受影响标志位局部更新对应区域，不得因无关设置变更重建主屏或替换用户正在交互的控件。

### CONF-05 快捷键与命令契约 · 必须

- `Core/Input` 中 `GestureKey` 与 `GestureModifiers` 的枚举成员名称与底层数值为冻结的持久化契约，**必须**保持稳定，严禁改名、重排或复用数值。
- 输入处理**必须**遵循清晰的单向四段链路：
  1. 平台中立手势模型（`Core/Input`）；
  2. 跨壳共享命令目录映射（`PhotoViewer.Shared/InputCommandMap`）；
  3. 设置页绑定校验与冲突检测（[settings.md](../spec/settings.md) SETTINGS-11）；
  4. 四端原生键码到 `AppGesture` 的映射（`WindowsInput`、`MacInput`、`AppleInputMapping`、`AndroidInputMapping`）。
- 严禁各平台或视图模型绕过该模型与命令表硬编码快捷键分支。

---

## 第二部分：应用编排与四端装配（APP）

### APP-01 实例级外部打开通道与协调器 · 必须

- 外部打开与拖入统一通过实例级 `OpenRequestChannel` 与唯一消费者 `OpenCoordinator` 调度，禁止使用全局静态请求队列或静态处理器。
- 通道在 UI 就绪前允许请求持续入队而不丢弃；就绪后由单一消费者按投递顺序逐个 `await` 处理。
- 投递去重规则：不携带完成句柄（`Completion` 为 null）且与队列中待处理无句柄请求目标完全一致（`HasSameTargets`）的请求予以合并丢弃；携带显式 `TaskCompletionSource` 完成句柄的调用永不去重合并。
- 单次请求含多项时仅按投递顺序取首个可打开目标；每次显式打开**必须**严格遵循 [open.md](../spec/open.md)（OPEN-08）执行磁盘重枚举、元数据缓存失效与全量刷新。
- 打开文件优先进入其父目录并选中目标；父目录受限或枚举失败时回退至单图模式；任何打开失败统一经 `MainViewModel.OpenFailed` 上报，且不破坏打开前的列表与当前照片。

### APP-02 目录加载会话生命周期 · 必须

- 每次打开操作创建独立的 `FolderLoadSession`，封装本次打开的存储访问租约（`STOR-06` / `IStorageAccessSession`）、取消令牌源、工作列表、代际标识、sidecar 索引以及后台元数据优先级队列。
- **原子提交与租约交接**：枚举成功完成前，工作列表与 `SidecarIndex` 不对外部列表与读取路径生效；枚举成功后一次性向 `FolderViewModel` 提交新快照并接管存储访问租约，同时释放被取代的旧会话租约；打开失败或被后发请求取消时，立即释放自身所持租约并保持旧列表完整无损。
- **可见区优先重排**：后台元数据（EXIF 与星级）扫描默认按当前图 → 可见胶片窗 → 其余项顺序推进，并接受来自胶片栏滚动或切图的可见区更新请求，仅重排尚未开始的排队项。

### APP-03 ViewModel 编排层职责边界 · 必须

- `MainViewModel` 仅作为主屏顶层协调者，负责当前/上一张状态、导航跳转与子模块事件连线，**必须**将复杂的底层持久化状态机（如星级库回填、特征库同步、多来源磁盘事务）下沉至 Core 服务层，严禁在 `MainViewModel` 内堆砌底层 I/O 状态机。
- 子 ViewModel 之间禁止构造期循环引用（例如 `MainViewModel ↔ FolderViewModel`、`MainViewModel ↔ ToolsViewModel`），跨层交互**必须**通过窄接口、命令或事件解耦。
- 格式过滤、同名合并、代表文件选择、星级筛选与排序逻辑**必须**唯一收口于无状态的 `PhotoListProjection`，供文件列表与首图选择共用。
- 任何 ViewModel **必须**禁止直接调用进程级基础设施的销毁接口（如 `DecodeScheduler.Shutdown()`），此类释放归宿主关闭序列统一执行。

### APP-04 四端确定性五段启动装配契约 · 必须

四端应用启动**必须**严格按以下五段有序阶段完成注入与装配；缺失必要前置注入时**必须**在启动期立即 fail-fast：

1. **进程环境与基础原语**：配置文案排版与环境参数、`LocalStorageProfile.Configure`（存储卷探测）、单实例仲裁（桌面端）与崩溃/诊断钩子；
2. **UI 调度与响应式框架**：注入平台 `IUiDispatcher`（`UiDispatcher.Initialize`）、建立主线程 `SynchronizationContext` 并绑定 ReactiveUI 调度器；
3. **平台基础设施门面**：注入 `FilePicker`、`AppResources`（`IAppResourceProvider`）、性能预算（`PerformanceBudget`）与内存预算源（`MemoryGovernor`）、`ImageBufferPool.MaxIdleBytes`、解码器族（`FastHeifDecoder`、`HeifLoader`、`RawLoader`、`BitmapLoader.InitializePresentationDecoder` 与编码策略）、`LayoutCapabilities`（含 `PhoneLayoutSupported`）、`BitmapLoader.AutomaticCacheLimit`，以及 AI 版 ONNX Execution Provider（`DinoFeatureExtractor.ConfigureSession`）；
4. **持久化与根会话**：异步初始化 `SettingsRepository`（禁止在 UI 线程无界同步死等或隐式依赖 `ConfigureAwait(false)` 规避死锁）、建立 `IViewStateStore`、`OpenRequestChannel`、`IStorageAccessSessionFactory`、`MainViewModel` 与 `PhotoLoadSession`；
5. **原生宿主与外部入口接线**：挂载主窗口/根视图控制器、注入原生设置/工具窗口展示器（`NativeSettingsPresenter`、`NativeWindowPresenter`）、接入外部打开桥接（命令行、单实例转发、Finder/Dock、Intent、Scene、拖放）以及系统内存告警与前后台生命周期信号。

### APP-05 四端平台注入能力矩阵 · 必须

| 注入能力 / 契约 | Windows | macOS | iOS / iPadOS | Android |
|---|---|---|---|---|
| 卷画像探测 (`LocalStorageProfile`) | 必须：`WindowsStorageProfileProbe` | 必须：`AppleStorageProfileProbe` | 必须：`AppleStorageProfileProbe` | 必须：`AndroidStorageProfileProbe` |
| 存储访问会话 (`IStorageAccessSessionFactory`) | 必须：`LocalStorageAccessSessionFactory` | 必须：`LocalStorageAccessSessionFactory` | 必须：`iOSStorageAccessSessionFactory` | 必须：`AndroidStorageAccessSessionFactory` |
| 展示解码与编码策略 (`BitmapLoader`) | 必须：`WindowsPresentationDecoder` + `WindowsPresentationEncodingPolicy` | 必须：`ApplePresentationDecoder` + `MacPresentationEncodingPolicy` | 必须：`ApplePresentationDecoder` + `iOSPresentationEncodingPolicy` | 必须：`AndroidPresentationDecoder` + `AndroidPresentationEncodingPolicy` |
| HEIF / RAW 解码后端 | `FastHeifDecoder` + `LibHeifDecoder` + `WindowsRawDecoder` | `MacHeifDecoder` + `MacRawDecoder` | `iOSHeifDecoder` + `iOSRawDecoder`（主图走 `CIRawFilter`） | `FastHeifDecoder` + `AndroidLibHeifDecoder` + `AndroidRawDecoder` |
| 性能预算 (`IPerformanceBudget`) | 必须：`WindowsPerformanceBudget` | 必须：`DefaultPerformanceBudget` | 必须：`iOSPerformanceBudget` | 必须：`AndroidPerformanceBudget` |
| 内存预算与 OS 压力源 (`IMemoryBudgetProvider`) | 必须：`WindowsMemoryBudgetProvider` | 必须：`MacMemoryBudgetProvider` | 必须：`iOSMemoryBudgetProvider` + UIKit/`DispatchSource` | 必须：`AndroidMemoryBudgetProvider` + `OnTrimMemory` |
| 设置与视图状态存储 (`ISettingsStore` / `IViewStateStore`) | `FileSettingsStore` + `WindowsNativeViewStateStore` | `AppleSettingsStore` + `AppleViewStateStore` | `AppleSettingsStore` + `AppleViewStateStore` | `AndroidSettingsStorage` + `AndroidViewStateStore` |
| ONNX EP（仅 AI 版） | DirectML EP | CoreML EP | CPU | NNAPI EP |
| 手机布局能力 (`LayoutCapabilities.PhoneLayoutSupported`) | `false` | `false` | `true` | `true` |
| 自动缓存上限 (`BitmapLoader.AutomaticCacheLimit`) | `false` | `false` | `true` | `true` |
| 外部打开与单实例桥接 | `WindowsOpenPaths` + `WindowsSingleInstance` | `MacOpenPaths` | `iOSExternalOpenBridge` | `AndroidBootstrapActivity` → `AndroidNativeShell` |

- 表内标记「必须」的接口未注入时禁止回退至未登记的隐式实现（例如产品壳禁止回退 `DefaultMemoryBudgetProvider`）；仅隔离验收与压测驱动可替换为内存/隔离存储实现。

### APP-06 应用前后台与关闭生命周期 · 必须

- **移动端前后台切换**：Android `OnStop` 与 iOS `DidEnterBackground` 退后台信号**必须**统一经单一应用活跃闸（`BatchAnalysisContext.SetApplicationActive(false)` 及预取暂停控制）同步暂停邻居预取并中止在途批量特征提取（已落盘分组保留）；回到前台时推进新代际并恢复常规预取，严禁隐式重启已中止的批量提取任务。桌面端窗口失焦不触发该中止。
- **进程与主窗口退出**：退出序列**必须**取消在途打开与解码（不弹窗、不补写评分），并严格按依赖逆序释放资源：
  1. 释放当前图加载会话 `PhotoLoadSession`；
  2. 释放 `MainViewModel`、工具/设置窗口及其持有的活跃存储访问租约；
  3. 调用 `SettingsRepository.FlushAsync` 刷盘尚未落地的设置变更；
  4. 调用 `DecodeScheduler.Shutdown()` 停止后台解码调度线程；
  5. 释放原生像素缓冲池（`ImageBufferPool`）与内存压力探针资源（`MemoryGovernor`）。

### APP-07 契约自检与压测隔离 · 必须

- 后台核心不变量（包括设置编解码归一化与默认值、展示影响白名单、打开请求通道、指纹与分版边界、存储画像、数据库隔离与内存准入等）统一由 `Tools/CoreContractCheck` 承载自动化回归验证。
- 压测驱动器（`StressFlipDriver`）与各平台端侧验收检查器**必须**与生产业务主路径保持严格隔离：验收或压测模式必须显式使用隔离的数据目录、设置存储与视图状态存储，严禁通过可变全局静态配置污染常规产品运行语义。
