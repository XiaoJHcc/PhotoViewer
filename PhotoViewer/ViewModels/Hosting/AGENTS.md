# ViewModels/Hosting — 宿主端口

> 模块内手册。端口由四端原生壳在启动期注入实现或实例化，共享编排层只按端口调用，不直接引用平台窗口类型。

`namespace PhotoViewer.ViewModels.Hosting`

| 文件 | 职责 |
|---|---|
| [OpenRequestChannel.cs](OpenRequestChannel.cs) | 外部打开请求通道：实例级队列，同目标 pending 去重合并、单消费者按序处理、异常隔离后继续；就绪前请求排队不丢（APP-01）。 |
| [NativeWindowPresenter.cs](NativeWindowPresenter.cs) | 原生窗口展示门面：`INativeWindowPresenter` 由各端 UI 注入；工具窗口区分「仅前置保留当前页」与「明确切到 EXIF」（TOOLBAR-06）。 |
| [NativeSettingsPresenter.cs](NativeSettingsPresenter.cs) | 原生设置展示器：`INativeSettingsPresenter` + `TryPresent`，四端各自实现原生弹窗/窗口，未注入返回 false。 |
| [NativeSettingsSession.cs](NativeSettingsSession.cs) | 原生设置会话：从 live VM 建工作副本，编辑期不写盘，关闭时 `ApplyAsync` 一次提交，`Dispose` 释放（CONF-03）。 |

## 约束

- 打开请求只经工作区实例级通道，禁止全局静态队列或静态处理器。
- 工具窗口是工作区单例；会话与导航状态由共享层选定。
- 工具窗口端口不带工具壳 ViewModel 参数：`Hosting` 引用 `ViewModels.Tools` 会经 `Tools → Main` 形成 B3 同层环（`ARCH-01`），因此由实现方自行取得当前工作区的工具壳。
- 设置会话只编辑草稿，提交一次且幂等；`Dispose` 只释放工作副本。
