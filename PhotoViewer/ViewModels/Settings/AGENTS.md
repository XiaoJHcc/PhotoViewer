# ViewModels/Settings — 设置页视图模型（B3）

## 1. 定位与上游链接

`namespace PhotoViewer.ViewModels.Settings`

四端原生设置页共用的业务视图模型：按 5 个分页（文件 / 预览 / 控制 / EXIF / AI）拆分为主类与 10 个 `partial` 分文件及排序参数模型。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（CONF-01–05）· [Design/spec/settings.md](../../../Design/spec/settings.md) · [Design/spec/editions.md](../../../Design/spec/editions.md) · [Design/platforms.md](../../../Design/platforms.md) · [Design/architecture.md §5.5](../../../Design/architecture.md#55-内存压力响应)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Input`、`Core.Platform`；B1 `Core.Database`、`Core.Decoding`、`Core.Memory`、`Core.Settings`；B2 `Core.Image`。
- **主要消费方**：四端原生设置页、`PhotoViewer.Apple`、`PhotoViewer.Shared`、B3 `ViewModels.Hosting` / `ViewModels.Main*`、`Tools/CoreContractCheck`、`Tools/SettingsDefaultsCheck`。
- **硬边界**：零依赖 `ViewModels.Main*`、`ViewModels.Tools`、`ViewModels.Analysis`、`ViewModels.Hosting`；主屏结构刷新只能经 `PresentationChanged(SettingsChangeImpact)` 正向白名单通知。

## 3. 代码文件索引

| 文件 | 分类 | 职责 |
|---|---|---|
| [MoveCommandParameter.cs](MoveCommandParameter.cs) | 共用 | 三张可排序表的 `FromIndex → ToIndex` 移动命令参数。 |
| [SettingsViewModel.cs](SettingsViewModel.cs) | 主类 | live / draft / 隔离三种构造、仓库订阅、通用通知与编辑分发。 |
| [SettingsViewModel.Persistence.cs](SettingsViewModel.Persistence.cs) | 共用 | 快照读写与单一保存循环；`SimilarityPanelExpanded` 走 `IViewStateStore`。 |
| [SettingsViewModel.Presentation.cs](SettingsViewModel.Presentation.cs) | 共用 | `SettingsChangeImpact`、`PresentationChanged`、批次合并与正向白名单映射。 |
| [SettingsViewModel.FileFormats.cs](SettingsViewModel.FileFormats.cs) | 文件 | 扩展名启停与后缀解析优先级排序。 |
| [SettingsViewModel.BitmapCache.cs](SettingsViewModel.BitmapCache.cs) | 文件 | 性能模式与 GB 缓存内存上限；默认值取 `IPerformanceBudget`，后台参数由 `PerformanceModePolicy` 推导，两行设备提示取 `DeviceCacheCapability`。 |
| [SettingsViewModel.ImagePreview.cs](SettingsViewModel.ImagePreview.cs) | 预览 | 主图显示、letterbox 与缩放预设校验。 |
| [SettingsViewModel.Layout.cs](SettingsViewModel.Layout.cs) | 控制 | 文件栏布局模式与上下张按钮开关。 |
| [SettingsViewModel.Hotkeys.cs](SettingsViewModel.Hotkeys.cs) | 控制 | 快捷键主/次绑定、冲突检测与格式化；按键录制由原生控件完成。 |
| [SettingsViewModel.Rating.cs](SettingsViewModel.Rating.cs) | 控制 | 星级显隐、安全写回与数据库写入模式选项。 |
| [SettingsViewModel.ExifDisplay.cs](SettingsViewModel.ExifDisplay.cs) | EXIF | EXIF 详情字段显隐、排序与中文化偏好。 |
| [SettingsViewModel.AI.cs](SettingsViewModel.AI.cs) | AI | 相似阈值/数量与两类即时计算开关；清除特征数据库命令与入口由 `#if PHOTOVIEWER_DINO` 仅在 AI 版编译。 |

## 4. 本模块硬约束与延伸文档

- **双通道分离**：`PresentationChanged(SettingsChangeImpact)`（`Layout`/`Navigator`/`Rating`/`Exif`/`Commands`/`InputBindings`/`FileProjection`/`Analysis`/`Similarity`）只服务原生壳结构刷新，文本与业务绑定走 `INotifyPropertyChanged` / ReactiveUI `Changed`。
- **正向白名单与批次合并**：`GetPresentationImpact` 对未登记属性返回 `None`；`ApplySnapshot`、三张排序表与快捷键子项修改在最外层结束时只发一次合并标志；周期内存探测与诊断文本零展示事件。
- **草稿不落盘**：live 构造提交至 `SettingsRepository`，draft 只写 `SettingsSession.Draft`，隔离构造不读写文件。
- **延伸文档**：[Tools/SettingsDefaultsCheck](../../../Tools/AGENTS.md) · [DEV.md](../../../DEV.md)
