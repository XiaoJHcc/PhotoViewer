# ViewModels/Settings — 设置页视图模型

## 1. 定位与上游链接

本目录是设置页的共享视图模型：`SettingsViewModel` 按分类拆 10 个 partial、共享同一实例，`MoveCommandParameter` 承载排序命令参数。五个分页为文件 / 预览 / 控制 / EXIF / AI；live 构造经单一保存循环提交 `SettingsRepository`，draft 只写 `SettingsSession.Draft`，隔离构造不读文件。四个平台的设置页均为原生实现，共用本 VM。

上游与相关文档：[SETTINGS](../../../Design/spec/settings.md) · [RATING](../../../Design/spec/rating.md) · [EDITION](../../../Design/spec/editions.md) · [platforms.md](../../../Design/platforms.md) · [架构 §5.5](../../../Design/architecture.md#55-内存压力响应) · [DeviceCacheCapability.cs](../../Core/Decoding/DeviceCacheCapability.cs)

## 2. 代码索引

| 文件 | 分类 | 职责 |
|---|---|---|
| [MoveCommandParameter.cs](MoveCommandParameter.cs) | 共用 | 三张可排序表的 `FromIndex → ToIndex` 命令参数。 |
| [SettingsViewModel.cs](SettingsViewModel.cs) | 主类 | live / draft / 隔离构造、仓库订阅，各 partial 共用的通知与编辑分发。 |
| [SettingsViewModel.Presentation.cs](SettingsViewModel.Presentation.cs) | 共用 | `SettingsChangeImpact`、`PresentationChanged` 与白名单映射（见 §3）。 |
| [SettingsViewModel.FileFormats.cs](SettingsViewModel.FileFormats.cs) | 文件 | 扩展名启停与文件后缀解析顺序（SETTINGS-06）。 |
| [SettingsViewModel.BitmapCache.cs](SettingsViewModel.BitmapCache.cs) | 预览 | 缓存上限、解码并发与预载；默认值取平台预算源，两行提示归 `DeviceCacheCapability`（SETTINGS-06）。 |
| [SettingsViewModel.ImagePreview.cs](SettingsViewModel.ImagePreview.cs) | 预览 | 主图显示、letterbox 与缩放预设校验（SETTINGS-07）。 |
| [SettingsViewModel.Layout.cs](SettingsViewModel.Layout.cs) | 控制 | 文件栏布局模式与上下张按钮开关（SETTINGS-08、SETTINGS-17）。 |
| [SettingsViewModel.Hotkeys.cs](SettingsViewModel.Hotkeys.cs) | 控制 | 快捷键主/次绑定与冲突检测；录制由原生控件完成（SETTINGS-11）。 |
| [SettingsViewModel.Rating.cs](SettingsViewModel.Rating.cs) | 控制 | 星级显隐与安全写回开关；写入归共享 `RatingService`（RATING-01–RATING-04）。 |
| [SettingsViewModel.ExifDisplay.cs](SettingsViewModel.ExifDisplay.cs) | EXIF | EXIF 详情字段显隐与汉化偏好（SETTINGS-09）。 |
| [SettingsViewModel.AI.cs](SettingsViewModel.AI.cs) | AI | 相似阈值与数量、两类即时计算开关、清除特征数据库（仅 AI 版构建；SETTINGS-10、EDITION-06）。 |
| [SettingsViewModel.Persistence.cs](SettingsViewModel.Persistence.cs) | 共用 | 快照读写与单一保存循环；`SimilarityPanelExpanded` 走 `IViewStateStore`（SETTINGS-14）。 |

## 3. 本模块硬约束

- `PresentationChanged(SettingsChangeImpact)` 只服务原生壳的结构刷新；文本与业务绑定走 `INotifyPropertyChanged` / ReactiveUI `Changed`。
- `SettingsChangeImpact` 为 `[Flags]`：`Layout` / `Navigator` / `Rating` / `Exif` / `Commands` / `InputBindings` / `FileProjection` / `Analysis` / `Similarity`，`All` 为并集。
- `GetPresentationImpact` 是正向白名单：未列出的属性返回 `None`，新增属性默认不触发展示刷新。
- `ApplySnapshot` 与三张排序表用批次合并，最外层结束只发一次合并旗标。
- 周期内存探测与诊断文本只发属性通知、零展示事件；完整流程见 [架构 §5.5](../../../Design/architecture.md#55-内存压力响应)。

## 4. 延伸文档

- [Tools/SettingsDefaultsCheck](../../../Tools/AGENTS.md)：默认值、schema 往返与 draft 不落盘自检。
- [DEV.md](../../../DEV.md)：构建、运行与发布。
