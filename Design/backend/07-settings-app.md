# 设置持久化、打开编排与平台装配规范（CONF / APP）

**意图**：规定设置持久化模型、展示失效通道、输入契约、外部打开流程、ViewModel 职责边界以及四端确定性的启动与关闭序列，使共享核心可独立验证且无隐式平台差异。

> **分工**：用户可见设置行为、文档格式、版本与损坏恢复以 [settings.md](../spec/settings.md)（尤其 SETTINGS-05、SETTINGS-14）为准；打开与范围规则见 [open.md](../spec/open.md)、[input.md](../spec/input.md) 与 [scope.md](../spec/scope.md)。

## 1. 设置系统（CONF）

### CONF-01 不可变设置模型与编解码 · 必须

- **意图**：运行时只消费不可变快照，编解码层只做纯结构映射，版本号只为不兼容变更而提升。
- **规则**：
  - `AppSettings` 为不可变 `sealed record`，集合属性使用 `ImmutableArray`，判重经 `ContentEquals`。文档只持久化行为设置；窗口几何、栏位显隐、相似面板展开等视图状态归 `IViewStateStore`。
  - `SettingsDocumentCodec` 按 SETTINGS-14 执行版本判定、默认值补全（`SettingsDefaults` 按 `IPerformanceBudget` 推导）、未知字段忽略、三张表按稳定 ID 保序合并与数值夹取。
  - **版本策略**：新增字段、新增表项与放宽取值范围属于前向兼容变更，不提升 `schemaVersion`；只有改名、删除语义或改变结构等不兼容变更才提升版本（旧文档按 SETTINGS-14 备份后以默认值启动）。
- **禁止与故障**：
  - 编解码层禁止夹带篡改、强制覆盖或丢弃持久化字段值的特性开关；功能开放策略与持久化模型分离（[scope.md](../spec/scope.md) SCOPE-01）。

### CONF-02 单写者仓库 · 必须

- **意图**：设置只有一个写者，写入串行、原子，失败不覆盖原文。
- **规则**：
  - `SettingsRepository` 是唯一写者，初始化读取与提交经内部写锁串行。
  - 提交前比较目标快照与 `Current`（`ContentEquals`），无变化不写盘；未修改的默认配置不生成配置文件。
  - 有效提交按序执行：归一化 → 原子持久化（文件载体唯一临时文件 + 原子替换；偏好载体同步提交并检查结果）→ 成功后发布新 `Current`。
  - 损坏、旧版、不可读与版本过高的处理按 SETTINGS-14；进入不可写状态后 `CanCommit = false`，所有提交失败且不覆盖原文。
  - `StateChanged` 可在任意线程触发，订阅方负责封送（`ARCH-09`）。

### CONF-03 草稿会话与一次性提交 · 必须

- **意图**：设置编辑期隔离于已生效设置，关闭时一次提交（[settings.md](../spec/settings.md) SETTINGS-05）。
- **规则**：
  - 设置窗口或原生设置页只编辑 `SettingsSession` / `NativeSettingsSession` 持有的草稿，编辑过程不落盘；确认或关闭时一次校验并提交，重复提交幂等。
  - 原生设置与窗口展示器端口定义在 `ViewModels.Hosting`（`ARCH-01` 归属表），由 B4 实现；端口以配置状态与回调表达，不暴露 `SettingsViewModel` 内部实现细节（应当）。

### CONF-04 展示失效正向白名单 · 必须

- **意图**：只有显式登记的设置变化才触发主屏结构刷新，且每批变化只通知一次。
- **规则**：
  - 主屏结构刷新的唯一通道为 `SettingsViewModel.PresentationChanged(SettingsChangeImpact)`，影响位：`Layout`、`Navigator`、`Rating`、`Exif`、`Commands`、`InputBindings`、`FileProjection`、`Analysis`、`Similarity`；事件在 UI 线程触发（`ARCH-09`）。
  - `GetPresentationImpact` 为正向白名单：未登记属性返回 `None`；内存探测与诊断文本只触发普通属性通知（`MEM-06`）。
  - 整份快照回填、三张可排序表修改与快捷键子项变更进入批次合并，只在最外层结束时发射一次合并后的影响位。
  - 宿主只按受影响标志局部更新对应区域。
- **禁止与故障**：
  - 禁止因无关设置变化重建主屏或替换用户正在交互的控件。

### CONF-05 快捷键与命令契约 · 必须

- **意图**：手势与命令的持久化契约冻结，输入链路单向且无平台硬编码。
- **规则**：
  - `GestureKey` 与 `GestureModifiers` 的成员名与数值是冻结的持久化契约。
  - 输入链路：
    1. 平台中立手势模型（`Core.Input`）与命令目录（`Core.Settings` 的 `SettingsCatalog`）；
    2. 设置页绑定校验与冲突检测（B3，[settings.md](../spec/settings.md) SETTINGS-11）；
    3. 宿主把原生键码映射为 `AppGesture`（`WindowsInput`、`MacInput`、`AppleInputMapping`、`AndroidInputMapping`），再经 `PhotoViewer.Shared` 的 `InputCommandMap` 按用户绑定查得命令并派发。
- **禁止与故障**：
  - 禁止改名、重排或复用手势枚举数值；禁止平台或 ViewModel 绕过该链路硬编码快捷键分支，禁止以全局可变静态键盘映射状态替代设置快照传参。

## 2. 应用编排与四端装配（APP）

### APP-01 外部打开通道与协调器 · 必须

- **意图**：外部打开与拖入有唯一、有序、不丢失的消费路径。
- **规则**：
  - 外部打开与拖入统一经 `OpenRequestChannel` 与唯一消费者 `OpenCoordinator` 调度。桌面端可随主窗释放完成通道；移动端进程级持有的通道在窗口销毁重进期间保持开放，仅取消并等待旧消费者卸任后由新工作区独占接管，不绕过装配冻结。
  - UI 就绪前请求持续入队不丢弃；就绪后按投递顺序逐个 `await` 处理。
  - 去重：无完成句柄且与队列中待处理无句柄请求目标完全一致的请求合并；带显式完成句柄的请求永不合并。
  - 单次请求含多项时取首个可打开目标；每次显式打开执行 [open.md](../spec/open.md) OPEN-08 的重枚举、元数据缓存失效与全量刷新。
  - 打开文件优先进入父目录并选中；父目录受限或枚举失败时回退单图模式；失败经 `MainViewModel.OpenFailed` 上报，不破坏打开前的列表与当前照片。
- **禁止与故障**：
  - 禁止全局静态请求队列或静态处理器。

### APP-02 目录加载会话 · 必须

- **意图**：每次打开是一个可原子提交、可整体丢弃的会话。
- **规则**：
  - 每次打开创建独立 `FolderLoadSession`，封装访问会话（`STOR-06`）、取消令牌、工作列表、代际、sidecar 索引与后台元数据优先级队列。
  - 枚举成功前工作列表与 sidecar 索引不对外生效；成功后一次性向 `FolderViewModel` 提交新快照并按 `STOR-06` 交接租约；失败或被后发请求取消时释放自身租约，旧列表完整保留。
  - 后台元数据扫描按当前图 → 可见胶片窗 → 其余项推进，接受可见区更新并只重排未开始的项；写回遵循 `EXIF-05` 版本校验。

### APP-03 ViewModel 编排边界 · 必须

- **意图**：ViewModel 只做界面编排，持久化状态机下沉到领域服务。
- **规则**：
  - `MainViewModel` 只负责当前/上一张状态、导航与子模块连线；星级写回与库回填、特征库同步、多来源磁盘事务等状态机归 B2 服务。
  - 格式过滤、同名合并、展示代表文件选择、星级筛选与排序唯一收口于无状态的 `PhotoListProjection`。
  - 子 ViewModel 之间经窄接口、命令或事件交互。
- **禁止与故障**：
  - 禁止 ViewModel 之间构造期循环引用（如 `MainViewModel ↔ FolderViewModel`、`MainViewModel ↔ ToolsViewModel`）；禁止 ViewModel 调用进程级设施的销毁接口（`ARCH-03`）。

### APP-04 四端五段启动装配 · 必须

- **意图**：四端以相同顺序完成注入，缺失必需注入时启动即失败。
- **规则**：
  1. **进程环境**：数据根解析与覆盖根注入（`ARCH-08`）、日志输出端（`ARCH-07`）、文案与环境参数、卷画像探测、单实例仲裁（桌面端）与崩溃钩子；
  2. **UI 调度**：注入 `IUiDispatcher`，建立主线程同步上下文并绑定 ReactiveUI 调度器；
  3. **平台基础设施**：文件选择器、`IAppResourceProvider`、性能预算、内存预算源、缓冲池空闲上限、解码器族与编码策略、布局能力、自动缓存上限，以及 AI 版推理加速提供器；
  4. **持久化与根会话**：异步初始化 `SettingsRepository`，建立 `IViewStateStore`、`OpenRequestChannel`、访问会话工厂、`MainViewModel` 与 `PhotoLoadSession`；
  5. **宿主接线**：挂载主窗口或根视图控制器、注入原生设置与窗口展示器、接入外部打开桥接（命令行、单实例转发、Finder/Dock、Intent、Scene、拖放）、系统内存告警与前后台信号。
  - 装配结束时由 B3 `PhotoViewer.Bootstrap.AppBootstrap` 执行一次强类型注入完整性自检，按 `APP-05` 的必需性逐项校验；通过后经 B0 `PlatformFreezeGate` 冻结平台策略注册槽（`ARCH-02`），缺项一次性列出并中止启动；B0 不得使用反射或弱类型容器承担跨层槽位校验。
- **禁止与故障**：
  - 禁止在 UI 线程无界同步等待设置初始化（`ARCH-09`）。

### APP-05 四端平台注入矩阵 · 必须

- **意图**：每项平台能力在每个平台上的实现与必需性有唯一登记。
- **规则**：

| 注入能力 | 必需性 | Windows | macOS | iOS / iPadOS | Android |
|---|---|---|---|---|---|
| 卷画像探测 | 必需 | `WindowsStorageProfileProbe` | `AppleStorageProfileProbe` | `AppleStorageProfileProbe` | `AndroidStorageProfileProbe` |
| 存储访问会话工厂 | 必需 | `LocalStorageAccessSessionFactory` | `LocalStorageAccessSessionFactory` | `iOSStorageAccessSessionFactory` | `AndroidStorageAccessSessionFactory` |
| 展示解码 + 编码策略 | 必需 | `WindowsPresentationDecoder` + `WindowsPresentationEncodingPolicy` | `ApplePresentationDecoder` + `MacPresentationEncodingPolicy` | `ApplePresentationDecoder` + `iOSPresentationEncodingPolicy` | `AndroidPresentationDecoder` + `AndroidPresentationEncodingPolicy` |
| HEIF / RAW 后端 | 必需 | `FastHeifDecoder` + libheif 回落 + `WindowsRawDecoder` | `MacHeifDecoder` + `MacRawDecoder` | `iOSHeifDecoder` + `iOSRawDecoder` | `FastHeifDecoder` + libheif 回落 + `AndroidRawDecoder` |
| 性能预算 | 必需 | `WindowsPerformanceBudget` | `DefaultPerformanceBudget`（显式注入） | `iOSPerformanceBudget` | `AndroidPerformanceBudget` |
| 内存预算与 OS 压力源 | 必需 | `WindowsMemoryBudgetProvider` | `MacMemoryBudgetProvider` | `iOSMemoryBudgetProvider` + UIKit / `DispatchSource` | `AndroidMemoryBudgetProvider` + `onTrimMemory` |
| 设置 / 视图状态存储 | 必需 | `FileSettingsStore` + `WindowsNativeViewStateStore` | `AppleSettingsStore` + `AppleViewStateStore` | `AppleSettingsStore` + `AppleViewStateStore` | `AndroidSettingsStorage` + `AndroidViewStateStore` |
| 日志输出端 | 必需 | 平台日志 + 私有日志文件 | 统一日志 + 私有日志文件 | 统一日志 + 私有日志文件 | Logcat + 私有日志文件 |
| 推理加速提供器（仅 AI 版） | 可选，缺省 CPU | DirectML | CoreML | 无（CPU） | XNNPACK 或平台实测加速器 |
| 手机布局能力 | 必需 | `false` | `false` | `true` | `true` |
| 自动缓存上限 | 必需 | `false` | `false` | `true` | `true` |
| 外部打开与单实例桥接 | 必需 | `WindowsOpenPaths` + `WindowsSingleInstance` | `MacOpenPaths` | `iOSExternalOpenBridge` | `AndroidBootstrapActivity` → `AndroidNativeShell` |

- **禁止与故障**：
  - 必需能力未注入时禁止依赖静态注入槽的隐式默认值或回退未登记的实现（如 `DefaultMemoryBudgetProvider`）；只有隔离验收与压测驱动可替换为内存或隔离存储实现（`APP-07`）。

### APP-06 前后台与关闭生命周期 · 必须

- **意图**：移动端退后台时有序暂停后台工作，退出时不打断写盘、按依赖逆序回收。
- **规则**：
  - **应用活跃闸**：`Core.Platform` 提供唯一的应用活跃闸（活跃状态 + 应用代际），邻居预取与批量特征提取都只订阅该闸。Android `onStop` 与 iOS `DidEnterBackground` 置为非活跃：推进代际、取消在途预取与批量提取（已落盘分组保留）；回到前台时以新代际恢复常规预取，不隐式重启已中止的批量提取。桌面端窗口失焦不改变活跃状态。
  - **后台写盘**：退后台时已进入不可取消区间（`ARCH-09`）的写入继续执行至完成；iOS 为此申请后台执行时间。
  - **退出序列**：
    1. 停止受理新请求与新写盘准入（关闭写盘追踪准入闸），取消在途打开、解码、预取与可取消预检阶段（不弹窗、不补写评分）；
    2. 有界等待不可取消区间完成：整组评分事务（提交、验证、补偿与最终重读）、星级同步单文件写入/新建与写库事务、特征库写入；
    3. 释放 `PhotoLoadSession`；
    4. 释放 `MainViewModel`、工具与设置窗口及其持有的访问租约；
    5. 等待 `SettingsRepository` 在途提交完成并刷写视图状态存储；
    6. 停止 `DecodeScheduler`；
    7. 释放 `ImageBufferPool`、`MemoryGovernor` 探针与日志输出端（Android 同进程真正销毁重进时在重新进入工作区前恢复写盘准入闸、调度器与内存预算源）。

### APP-07 契约自检与压测隔离 · 必须

- **意图**：后台不变量可自动回归，验收与压测不污染产品运行。
- **规则**：
  - 后台契约（设置编解码与默认值、展示影响白名单、打开请求通道、指纹与版别边界、存储画像、分层依赖方向、数据库隔离、内存准入等）由 `Tools/CoreContractCheck` 承载回归。
  - 压测驱动（`StressFlipDriver`）与端侧验收检查器经独立工具工程或显式条件编译从发行程序集剥离；运行时显式使用隔离数据根（`ARCH-06`、`ARCH-08`）。
- **禁止与故障**：
  - 禁止通过可变全局静态配置改变常规产品运行语义。
