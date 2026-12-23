# Core/Settings — 设置快照、编解码与单写者持久化（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Settings`。管理不可变应用设置快照、源生成 JSON 编解码、单写者仓库、编辑会话与功能开放策略；上游见 [docs/backend-architecture.md](../../../docs/backend-architecture.md)、[00-architecture.md](../../../Design/backend/00-architecture.md)、[07-settings-app.md](../../../Design/backend/07-settings-app.md)（CONF-01–05）与 [settings.md](../../../Design/spec/settings.md)（SETTINGS-05/09/14）。

## 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Input`、`Core.Platform`、`Core.Storage`；B1 `Core.Storage.IO`。
- **主要消费方**：B2 `Core.Library`、`Core.Rating`；B3 `ViewModels.Settings`、`ViewModels.Main`（含 `.File`）、`ViewModels.Hosting`、`Bootstrap`；B4 四端头工程、`PhotoViewer.Apple`、`PhotoViewer.Shared`。
- **硬边界**：禁止依赖 B2/B3/B4，同层仅单向消费 `Core.Storage.IO`；设置页 VM（[ViewModels/Settings/](../../ViewModels/Settings/)）与宿主端口（[ViewModels/Hosting/](../../ViewModels/Hosting/)）不在本模块。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [AppSettings.cs](AppSettings.cs) | 不可变行为设置快照：`sealed record` + `ImmutableArray`，`with` 派生与 `ContentEquals` 判重。 |
| [SettingsCatalog.cs](SettingsCatalog.cs) | 文件格式、EXIF 字段与命令目录及默认表；展示字段按 id 派生，不写入持久化文档。 |
| [PhoneControlCommands.cs](PhoneControlCommands.cs) | 手机控制栏有效命令投影：跳过被组合上下张覆盖的单项，按勾选顺序最多取三项。 |
| [PerformanceMode.cs](PerformanceMode.cs) | 性能模式枚举（`PowerSaver`/`Balanced`/`HighPerformance`）与后台并发、沿 P0 深度、预载窗口及滚动防抖的唯一策略推导出口（SETTINGS-06）。 |
| [SettingsDefaults.cs](SettingsDefaults.cs) | 首次运行默认值：性能模式默认 `Balanced`，缓存内存上限按 `IPerformanceBudget` 推导并整 GB 对齐。 |
| [SettingsDocumentCodec.cs](SettingsDocumentCodec.cs) | JSON 文档编解码与归一化：缺字段补默认、未知项忽略、三表按 id 合并保序、数值夹取。 |
| [SettingsDocumentDto.cs](SettingsDocumentDto.cs) | 文档序列化 DTO：可空字段只表达 JSON 缺失，不承担运行时业务语义。 |
| [SettingsDocumentJsonContext.cs](SettingsDocumentJsonContext.cs) | `System.Text.Json` 源生成上下文，避免运行时反射序列化。 |
| [FeatureExposurePolicy.cs](FeatureExposurePolicy.cs) | 产品功能开放策略门控（当前 `IsRatingDatabaseExposed = false`），与底层模型解耦。 |
| [RatingDatabaseWriteMode.cs](RatingDatabaseWriteMode.cs) | 星级数据库开启时的写入方式枚举：`FileAndDatabase` 与 `DatabaseOnly`（SETTINGS-09）。 |
| [SettingsRepository.cs](SettingsRepository.cs) | 唯一写者仓库：初始化与提交经写锁串行；损坏/旧版先备份再以默认值启动。 |
| [SettingsSession.cs](SettingsSession.cs) | 设置编辑会话：维护独立 draft，`CommitAsync` 一次提交且首次成功后幂等返回 true。 |
| [ISettingsStore.cs](ISettingsStore.cs) | 原始 JSON 文本存储契约（读取/保存/损坏备份）；版本分类与备份策略归仓库。 |
| [FileSettingsStore.cs](FileSettingsStore.cs) | 本地文件载体：经 `LocalFileRef.AtomicWriteAsync` 原子替换；损坏备份按创建时间留最近 3 份。 |
| [InMemorySettingsStore.cs](InMemorySettingsStore.cs) | 内存设置载体（兼实现 `IViewStateStore`），供隔离验收与工具测试注入。 |
| [InMemorySettingsDocumentStore.cs](InMemorySettingsDocumentStore.cs) | 轻量内存 JSON 文档载体，支持直接读写与篡改原始文本的回归验证。 |
| [IViewStateStore.cs](IViewStateStore.cs) | 跨会话轻量视图状态契约（如 `SimilarityPanelExpanded`），区分缺失键与显式 false。 |
| [LayoutMode.cs](LayoutMode.cs) | 布局模式枚举：`Row`/`Col`/`Auto`/`Phone`；不支持手机形态的平台将 `Phone` 按 `Auto` 处理。 |
| [LayoutCapabilities.cs](LayoutCapabilities.cs) | 平台布局能力开关：`PhoneLayoutSupported` 启动期注入并经 `PlatformFreezeGate` 冻结守卫。 |

## 本模块硬约束

- **路径与隔离**：默认配置文件固定为 `Core.Platform.AppDataRoot` 下的 `settings.json`；视图状态走 `IViewStateStore`，不混入设置文档。
- **忠实编解码**：`SettingsDocumentCodec` 只做结构映射与归一化，禁止夹带特性开关篡改持久化字段。
- **数值夹取口径**：缓存内存 1–32 GB（1024–32768 MB，步进 1024 MB，输入与读写统一走 `NormalizeCacheMemoryMB`），性能模式非法值回落 `Balanced`。
- **单写者与防覆盖**：读取与提交经同一写锁串行（归一化 → `SaveAsync` → 成功后发布 `Current`）；`ContentEquals` 未变化不落盘，不可写状态绝不覆盖原文件。
- **冻结注册**：`LayoutCapabilities.PhoneLayoutSupported` 写入走 `PlatformFreezeGate` 守卫（冻结后抛错且值不变）；B3 `AppBootstrap.RegisterLayoutCapabilities` 将本项与 `BitmapLoader.AutomaticCacheLimit` 作为同一装配口径整体写入。
