# ViewModels/Hosting — 宿主端口与设置会话（B3）

## 1. 定位与上游链接

`namespace PhotoViewer.ViewModels.Hosting`

由四端原生壳实现的外部打开队列通道、原生窗口/设置展示器端口与原生设置草稿工作会话。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（CONF-03、APP-01/04）· [Design/spec/open.md](../../../Design/spec/open.md) · [Design/spec/settings.md](../../../Design/spec/settings.md) · [Design/spec/toolbar.md](../../../Design/spec/toolbar.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Storage`；B1 `Core.Settings`；B3 `ViewModels.Settings`。
- **主要消费方**：四端原生壳（投递 `OpenRequestChannel`、注入 `INativeWindowPresenter`、实现 `INativeSettingsPresenter`、持有 `NativeSettingsSession`）、`ViewModels.Main`（`OpenCoordinator` / `MainViewModel`）、`Tools/CoreContractCheck`、`Tools/SettingsDefaultsCheck`。
- **硬边界**：零引用 `ViewModels.Main*`、`ViewModels.Tools` 与 `ViewModels.RawDevelop`（避免 B3 同层环；调色窗口只传 `IFileRef`，由实现方自行建 VM）。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [OpenRequestChannel.cs](OpenRequestChannel.cs) | 外部打开请求通道：工作区实例级队列，无句柄同目标 pending 去重合并、单消费者按序处理、异常隔离与就绪前排队。 |
| [NativeWindowPresenter.cs](NativeWindowPresenter.cs) | 原生窗口展示器端口 `INativeWindowPresenter` 与静态门面 `NativeWindowPresenter`：设置窗与工具单例窗（前置保留当前页 / 切到 EXIF）。 |
| [RawDevelopWindowPresenter.cs](RawDevelopWindowPresenter.cs) | 独立调色窗口展示端口 `IRawDevelopWindowPresenter.ShowOrActivateWindow(IFileRef)`：只收文件引用，不引用调色 VM。 |
| [NativeSettingsPresenter.cs](NativeSettingsPresenter.cs) | 原生设置展示器端口 `INativeSettingsPresenter`：四端各自实现原生弹窗/窗口，调用方直接持有实例。 |
| [NativeSettingsSession.cs](NativeSettingsSession.cs) | 原生设置工作会话：从 live `SettingsViewModel` 建草稿副本，编辑期不写盘，关闭时 `ApplyAsync` 一次提交，`Dispose` 释放。 |

## 4. 本模块硬约束

- **工作区实例级通道**：打开请求只经实例级 `OpenRequestChannel`，严禁全局静态队列或静态处理器；带 `Completion` 句柄的请求永不合并去重。
- **工具窗口单例与零回引**：工具窗口为工作区单例；`INativeWindowPresenter` 不带工具壳 ViewModel 参数，导航与会话状态由共享层先选定。
- **草稿一次性提交**：`NativeSettingsSession` 编辑期间只写草稿不落盘，`ApplyAsync` 提交一次且幂等，并同步刷新源设置的持久化状态；`Dispose` 只释放工作副本。
