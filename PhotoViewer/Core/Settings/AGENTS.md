# Core/Settings — 设置持久化

> 模块内手册。设置页 VM（10 个 partial + `MoveCommandParameter`）在 [ViewModels/Settings/](../../ViewModels/Settings/)，四个平台均原生实现并共享同一份 VM。

`namespace PhotoViewer.Core.Settings`

- 版本、归一化、唯一写者与失败保留 last good 的口径见 [SETTINGS-14](../../../Design/spec/settings.md)；文档只存行为设置，视图状态走 `IViewStateStore`。
- 编解码只做忠实结构映射，不以特性开关篡改持久化字段；产品功能开放由 `FeatureExposurePolicy` 独立控制（当前 `IsRatingDatabaseExposed = false`），底层设置模型与库门面保持可测。
- 本模块独有的 codec 范围：缓存张数 1–400、缓存内存 512–32768 MB、滚动预载延时 100–2000 ms（步进 100）；延时的输入与文档读写统一走 `NormalizeVisibleCenterDelayMs`。
- 仓库并发：初始化读取与提交写入经同一写锁串行；提交 = 归一化 → `SaveAsync` → 成功后发布 `Current`，未修改不写盘；不可写状态绝不覆盖原文件。

| 文件 | 职责 |
|---|---|
| [AppSettings.cs](AppSettings.cs) | 不可变快照：`sealed record` + `ImmutableArray`，`with` 派生，`ContentEquals` 判定是否写盘；只含行为设置。 |
| [SettingsCatalog.cs](SettingsCatalog.cs) | 文件格式、EXIF 字段与命令目录及默认表；命令名、提示、图标、扩展名按 id 派生，展示字段不进文档。 |
| [PhoneControlCommands.cs](PhoneControlCommands.cs) | 手机控制栏有效命令投影：跳过被组合上下张覆盖的单项，按勾选顺序最多三项。 |
| [SettingsDefaults.cs](SettingsDefaults.cs) | 首次运行默认值：按 `IPerformanceBudget` 推导缓存内存/张数与解码并发，预载份数随推荐张数收敛。 |
| [SettingsDocumentCodec.cs](SettingsDocumentCodec.cs) | 文档编解码与归一化：缺字段取默认、未知项忽略、三表按 id 合并保序、数值夹取；持久化字段忠实往返。 |
| [FeatureExposurePolicy.cs](FeatureExposurePolicy.cs) | 产品功能开放策略：当前不暴露星级数据库产品入口；产品运行入口受其门控，未来只翻策略常量。 |
| [SettingsDocumentDto.cs](SettingsDocumentDto.cs) / [SettingsDocumentJsonContext.cs](SettingsDocumentJsonContext.cs) | 文档 DTO 与源生成上下文：可空字段只表示 JSON 缺失，序列化走源生成避免反射。 |
| [SettingsRepository.cs](SettingsRepository.cs) | 唯一写者：读写经写锁串行；损坏/旧版先备份（最多 3 份）再以默认值启动；并发口径见上方条目。 |
| [SettingsSession.cs](SettingsSession.cs) | 编辑会话：持有独立 draft，`CommitAsync` 一次提交，首次成功后重复调用直接返回 true。 |
| [NativeSettingsSession.cs](NativeSettingsSession.cs) | 原生设置会话：从 live VM 建工作副本，编辑期不写盘，关闭时 `ApplyAsync` 一次提交，`Dispose` 释放。 |
| [ISettingsStore.cs](ISettingsStore.cs) | 存储契约：只负责原始 JSON 文本的读取/保存/损坏备份；解析、版本分类与备份时机归仓库。 |
| [FileSettingsStore.cs](FileSettingsStore.cs) | 本地文件载体：`LocalFileRef.AtomicWriteAsync` 原子替换；损坏备份按创建时间保留最近 3 份。 |
| [InMemorySettingsStore.cs](InMemorySettingsStore.cs) / [InMemorySettingsDocumentStore.cs](InMemorySettingsDocumentStore.cs) | 内存载体：隔离验收与工具场景；`InMemorySettingsStore` 同时实现 `IViewStateStore`。 |
| [IViewStateStore.cs](IViewStateStore.cs) | 轻量视图状态：跨会话保留但不入设置文档（当前 `SimilarityPanelExpanded`），缺失键与显式 false 区分。 |
| [NativeSettingsPresenter.cs](NativeSettingsPresenter.cs) | 原生设置展示器：`INativeSettingsPresenter` + `TryPresent`，四端各自实现原生弹窗/窗口，未注入返回 false。 |
| [LayoutMode.cs](LayoutMode.cs) | 布局枚举：`Row`/`Col`/`Auto`/`Phone`；「手机」只在支持该形态的平台出现，其余平台按自动处理。 |
| [LayoutCapabilities.cs](LayoutCapabilities.cs) | 平台布局能力开关：`PhoneLayoutSupported` 启动期注入（默认 false），设置页据此提供「手机」选项。 |
| [SettingsPathHelper.cs](SettingsPathHelper.cs) | 默认数据目录：Windows `%LOCALAPPDATA%`、Apple 沙盒 `Documents`、macOS `ApplicationData`、其他 XDG；资产库、特征库与 I/O 缓存共用。 |
