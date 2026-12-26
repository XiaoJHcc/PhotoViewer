# Core/Diagnostics — 结构化日志门面与私有滚动输出端（B0）

## 定位与上游链接

`namespace PhotoViewer.Core.Diagnostics`（B0 基础原语）。提供进程级类别日志门面、多输出端广播工厂及私有滚动日志文件写入器。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-07）
- 上游规范：[Design/backend/07-settings-app.md](../../../Design/backend/07-settings-app.md)（APP-05/06）

## 依赖与消费边界

- **依赖**：零内部依赖汇点（仅依赖 `Microsoft.Extensions.Logging.Abstractions` 与 BCL）。
- **主要消费方**：B0 `Core.Platform`；B1–B3 全部模块（`Core.*`、`ViewModels.*`、`Bootstrap`）；B4 四端原生壳与 `PhotoViewer.Apple`；`Tools/`。
- **硬边界**：禁止反向依赖 `Core.Platform`（日志目录由外部从 `AppDataRoot.LogsDirectory` 传入，`Freeze`/`Shutdown` 由宿主装配与退出序列调用）；共享层诊断严禁使用 `Console.Write*`。

## 代码文件索引

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [AppLog.cs](AppLog.cs) | `AppLog` | 日志门面：`For<T>()` / `For(Type)` / `For(string)` 返回稳定通道，`InitializePlatform` 组合滚动文件与平台输出端（可选 `diagnosticMode`），支持 `Freeze` 与 `Shutdown`。 |
| [AppLogFactory.cs](AppLogFactory.cs) | `AppLogFactory` | 轻量 `ILoggerFactory`：按最低级别广播记录至所有已注册 `ILoggerProvider`，在共享派发边界统一执行脱敏（`RedactUserDetails`），单个输出端异常隔离不外溢。 |
| [AppLogRedactor.cs](AppLogRedactor.cs) | `AppLogRedactor` | 共享派发边界脱敏器，按参数类型筛选诊断数据，保留异常类型与错误码。 |
| [AppLogFileSink.cs](AppLogFileSink.cs) | `AppLogFileProvider`、`RollingLogFile` | 私有滚动日志文件输出端（默认单文件 4 MB、保留 3 份），信息级走写流缓冲、`Warning` 及以上立即刷盘，写失败静默停用而不阻断业务。 |

## 本模块硬约束

- **稳定通道**：`AppLog.For*` 在未初始化时绑定 `NullLogger`，`Initialize` 后即时改绑已有与新建通道，因此静态字段初始化顺序不影响落盘。
- **默认级别与默认脱敏（ARCH-07）**：正式 Release 默认最低级别为 `Information` 且 `DefaultRedactUserDetails = true`；Debug、端内验收与压测构型默认 `Debug` 且不脱敏，显式诊断模式同样开放 `Debug` 与完整明细。
- **双输出端统一脱敏**：正式版由 `AppLogFactory` 统一筛选后再分发给文件与平台输出端。日志类别与消息模板使用固定常量，动态信息只通过命名参数传递。需要保留的阶段、结果和错误码采用枚举，耗时与数量采用数值。无参数消息、插值文本、字符串值与任意对象在正式模式下隐藏。异常链仅保留类型名与枚举型 `Data["pv.error_code"]` 或 `HResult`，原始作用域和异常对象不传给输出端。
- **滚动上限与缓冲刷盘**：`RollingLogFile` 默认 4 MB × 3 份滚动，关闭后不可重开，单条超限记录按上限截断（单份配置与总保留字节不越限）；信息级热路径写入留在写流缓冲，`Warning` 及以上、显式 `Flush`、滚动与释放时落盘。
- **JSONL 完整性**：供 `memory-events.jsonl` 等结构化事件流复用时须启用 `dropOversizedRecords: true`，单条超限整条丢弃而不做省略号截断，确保每行保持完整 JSON。
- **生命周期冻结与关闭**：`AppLog.Freeze` 后拒绝更换工厂并立即释放被拒工厂；宿主退出序列调用 `AppLog.Shutdown` 释放工厂并关闭门面，关闭后不可重开。
- **平台输出端**：Windows 走 `Trace.WriteLine`（Release 有效）；Apple 走 `NSLog` 固定单参调用并转义 `%%`；Android 走 Logcat。
