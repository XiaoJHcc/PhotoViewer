# Core/Diagnostics — 结构化日志门面

> 模块内手册。日志契约见 [ARCH-07](../../../Design/backend/00-architecture.md#arch-07-错误语义与结构化日志--必须)，输出端由四端启动装配注入（[APP-05](../../../Design/backend/07-settings-app.md)）。

`namespace PhotoViewer.Core.Diagnostics`

| 文件 | 职责 |
|---|---|
| [AppLog.cs](AppLog.cs) | 日志门面：`AppLog.For<T>()` / `For(Type)` / `For(string)` 按类别取 `ILogger`；`InitializePlatform` 组合私有滚动文件与平台输出端。 |
| [AppLogFactory.cs](AppLogFactory.cs) | 轻量 `ILoggerFactory`：按最低级别把记录广播到全部 `ILoggerProvider`，单个输出端异常不外溢。 |
| [AppLogFileSink.cs](AppLogFileSink.cs) | 私有日志文件输出端：`AppLogFileProvider` + `RollingLogFile`（单文件 4 MB、保留 3 份、写失败静默降级）。 |

## 本模块硬约束

- 共享层诊断只经本门面输出，禁止 `Console.Write*`；工具自己的控制台输出不属于本约束。
- 通道是稳定对象：类型加载期取得的日志器在 `AppLog.Initialize` 之前与之后都可用（先绑 `NullLogger`，注入后改绑），因此静态字段声明顺序不影响输出。
- 日志目录只从 `Core.Platform.AppDataRoot.LogsDirectory` 取（ARCH-08），测试与工具显式注入隔离目录。
- 输出端写失败只停用该输出端，不抛出、不阻断业务流程；应用日志单条记录超长按上限截断。
- 默认最低级别 `Debug`：常驻切图、开目录等诊断真实落盘；文件按 4 MB × 3 份滚动，`RollingLogFile` 关闭后不再重开，单条超限记录与只保留一份的配置都不越过上限。
- 结构化事件流（JSONL）用 `dropOversizedRecords: true`：单条超限整条丢弃，不做省略号截断，保证每行仍是完整 JSON。
- 装配自检后 `AppLog.Freeze` 拒绝更换工厂（被拒绝的工厂立即释放）；宿主退出第 7 步调用 `AppLog.Shutdown` 释放工厂并关闭门面，关闭后不可重开。
- 平台输出端：Windows 走 `Trace` + `OutputDebugString`（Release 也有平台日志）；Apple 走 Foundation `NSLog`（固定单参调用 + `%%` 转义，不进可变参数 ABI）；Android 走 Logcat。
