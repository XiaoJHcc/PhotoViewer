# ViewModels/RawDevelop — 独立 RAW 调色窗口视图模型（B3）

## 定位与上游链接

`namespace PhotoViewer.ViewModels.RawDevelop`（目录 `PhotoViewer/ViewModels/RawDevelop/`）。独立调色窗口的状态投影与命令转发，绑定单窗多图会话 `RawDevelopSession`。

上游链接：[00-architecture.md](../../../Design/backend/00-architecture.md)（`ARCH-01`、`APP-03`）· [03-exif-rating.md](../../../Design/backend/03-exif-rating.md)（`EXIF-06`）· [scope.md SCOPE-07](../../../Design/spec/scope.md) · [raw-develop-master-plan.md](../../../Plans/raw-develop-master-plan.md)（`RD-M3`）

## 依赖与消费边界

- **依赖**：B0 `Core.Storage`（`IFileRef`）、B0 `Core.Platform`（`UiDispatcher`）；B1 `Core.RawDevelop`（帧与导出模型类型）；B2 `Core.RawDevelopSession`；`ReactiveUI`。
- **消费方**：四端原生调色窗口壳；宿主窗口展示端口 `IRawDevelopWindowPresenter` 在 `ViewModels.Hosting`，由 B4 原生壳实现。
- **硬边界**：零引用 `ViewModels.Main*`、`ViewModels.Tools` 与 `ViewModels.Hosting`；`CoreContractCheck` 锁死 `ViewModels.RawDevelop → ViewModels.Main` 类型边为 0。不持有原生 UI 控件与位图，无产品文案。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [RawDevelopWindowViewModel.cs](RawDevelopWindowViewModel.cs) | `RawDevelopWindowViewModel : ViewModelBase, IAsyncDisposable`：投影会话当前文件、Frame/BeforeFrame、脏标记、Undo/Redo、D4 只读与编辑/导出能力；薄转发打开、参数、撤销/重做、手势释放、保存、解锁、导出与空闲等待；事件经 `UiDispatcher.Post` 封送，`DisposeAsync` 退订并释放会话。 |

## 硬约束

- **薄投影与转发**：业务状态机与写盘事务全部在 `RawDevelopSession` 内完成，本层不复制状态或自造防抖/代际逻辑。
- **事件 UI 封送**：`FrameReady`/`StateChanged` 可在后台线程触发；`FrameReady` 单独 `UiDispatcher.Post` 即时发 `Frame` 通知，`StateChanged` 经 `Interlocked` 单飞合并后在 `UiDispatcher.Post` 批次发含 `Frame` 在内的状态属性（保证切图清帧与首帧失败通知；`Post` 同步抛错复位单飞标志供重试）；开始释放后未执行的已投递回调不再发通知。
- **释放对称**：`DisposeAsync` 用 `SemaphoreSlim` 串行，`_disposeStarted` 标志一经置位即阻止业务命令调用；`session.DisposeAsync` 成功后才置 `_disposed`（幂等返回），失败上抛且保留 `_disposeStarted` 供后续 `DisposeAsync` 重试。
