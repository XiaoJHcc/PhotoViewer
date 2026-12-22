# Core/RawDevelopSession — RAW 调色共享会话、sidecar 写回与导出队列（B2）

## 定位与上游链接

`namespace PhotoViewer.Core.RawDevelopSession`（目录 `PhotoViewer/Core/RawDevelopSession/`）。承载独立调色窗口的单窗多图会话编排、D4 只读预览保护、sidecar 事务保存与缓存/索引扇出、latest-wins 防抖渲染、独占 FIFO 快照导出队列与 Renderer 内存压力纳管。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [00-architecture.md](../../../Design/backend/00-architecture.md)（`ARCH-01/02/07/09`）
- 上游规范：[EXIF-06](../../../Design/backend/03-exif-rating.md) · [SCOPE-07](../../../Design/spec/scope.md) · [MEM-05](../../../Design/backend/05-memory.md)

## 依赖与消费边界

- **依赖**：B0 `Core.Storage`（`IFileRef`/`IFolderRef`/`IFileMaterializer`/`StorageItemId`/`StorageException`）、B0 `Core.Diagnostics`（`AppLog`）；B1 `Core.RawDevelop`（`IRawDevelopEngine` 模型/端口与 `RawDevelopMemoryClient`）、B1 `Core.Exif`（`XmpRatingReader`/`XmpDevelopSidecarWriter` 等）、B1 `Core.Database`（`IoMetadataCacheDatabase`）、B1 `Core.Storage.IO`（`OpenMetadataReadAsync`）。
- **消费方**：B3 `ViewModels.RawDevelop`（`RawDevelopWindowViewModel`）与四端宿主、无头契约自检。不依赖其他 B2 模块、不依赖 UI 框架、不访问主屏 LRU 缓存、不含 `Console.Write*`。
- **外部注入端口**：`IRawDevelopMetadataRefreshSink.RefreshAfterSidecarWriteAsync(IReadOnlyList<StorageItemId>, CancellationToken)` 由上层实现 sidecar 写后索引推进与代际刷新（主屏由 `MainViewModel` 显式实现并委托 `PhotoRatingCoordinator.RefreshAfterSidecarWriteAsync`）；B4 或组合根注入 `IFileMaterializer` 处理非 LocalFast 介质落地。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [IRawDevelopMetadataRefreshSink.cs](IRawDevelopMetadataRefreshSink.cs) | sidecar 物理保存成功后的外部元数据刷新端口（传入 RAW 与 sidecar 的 `StorageItemId`）。 |
| [RawDevelopSessionModels.cs](RawDevelopSessionModels.cs) | `RawDevelopSessionError` 与 `RawDevelopSessionException`（按 `Error` 分支）；`RawDevelopSupport`（专有 RAW/本地来源/可写 sidecar 画像）。 |
| [RawDevelopSession.cs](RawDevelopSession.cs) | `RawDevelopSession : IAsyncDisposable`：打开/物化租约/切图代际、D4 解锁、编辑与 Undo/Redo 串行 gate、50ms latest-wins 渲染与 `FrameReady`/`WaitForIdleAsync`、串行 `SaveAsync`、独占导出队列、内存 drop 与有序关闭。 |

## 硬约束

- **路径与引用分离**：引擎 `OpenPhoto` 只收本机路径（LocalFast 且 `TryGetLocalPath()` 非空直接用，否则 `IFileMaterializer` 物化）；sidecar 读取、写回与缓存身份一律使用原始 `IFileRef`/`StorageId`，物化租约保留到 `photo.Dispose()` 之后释放。
- **D4 只读保护与 AI 导出门禁**：`ApplyXmp(lenient: true)` 的 `Warnings` 非空或 `Substitute` 非空进入 `IsReadOnlyPreview`；`UnlockForEditing` 仅在 `Support.CanWriteSidecar`（LocalFast 且有 local path，USB/NetworkFile 即使带 local path 也只读）时解锁。只读时编辑与保存拒绝，支持的导出继续。`CanExport` 取决于 `UsesAiDenoise`（非 Amount 数值；默认 Amount=0.5 但开关关闭时可导出），导出检查与快照捕获在同一 engine gate 内完成，拒绝时不静默改配方。
- **增量事务与扇出**：`SaveAsync` 与编辑共用 `_editGate`；只写 `DiffScalarEdits(_openedRecipe.Edits, current.Edits)` 差异标量，无差异且无拒绝条件时 No-op。`RunEditAsync` 维护非标量参数在 Open/当前保存基线的值字典 `_nonScalarBaselineValues`：Set 传入可选 `parameterName` 并在首个非标量步骤记录其 `before` 参数值入基线字典；每次 Set/Undo/Redo 后比较所有被跟踪参数的当前值与基线值，至少一个不同才令 `_unsupportedRecipeChanges = true`（无 `parameterName` 的纯非标量步骤且当前无跟踪项时亦保守置 true），全部回改到基线立即清除，Redo 再改离基线重新置位（回改清除时保留基线字典供 Redo 比较）。`RecipeJson` 与 `_openedRecipe` 全等或成功保存时清空字典与标记并推进 `_openedRecipe`。只要标记为 true、`ai_denoise_amount` 相对 `_openedAiDenoiseAmount` 变化或 opened 标量消失，不论 `diff.Count` 是否非空均抛 `UnsupportedRecipeChanges` 并保持 dirty，不写部分字段。已有 sidecar `UpdateAsync(diff)`，无 sidecar 要求 `Baseline` 非空（否则 `BaselineUnavailable`）先 `CreateAsync(baseline)` 再 `UpdateAsync(diff)`。物理写成功先提交 `HasSidecar`/`_openedRecipe`/`BeforeRecipe`/`IsDirty`/`Sidecar` 引用并扇出缓存失效与 refresh sink（refresh sink 固定传 `CancellationToken.None`，防止 Save 调用方取消造成主屏缓存/索引半扇出），最后单独尝试渲染 `BeforeFrame`（失败仅日志并置 null）。
- **线程与显式取消 reset**：所有原生 photo 方法经 `_engineGate` 串行在后台执行；B1 工作方法不自动 reset，因此 `RunOnEngineAsync` 必须在 `_engineGate` 内按序执行 `photo.ResetCancellation()` → `ct.ThrowIfCancellationRequested()` → 注册 `ct` 回调到 `photo.CancelOutstanding()`。`OpenPhoto` 传链接 token。`RenderSnapshotAsync` 链接调用方、`_closeCts` 与 `photoCts` 令牌，并在 lambda 内检查 `_closing`/`_disposed`/`openGen` 后才调用原生 `RenderSnapshot`。导出项带原子 `Started`：未开始时 `CallerToken` 回调立即 `TrySetCanceled` 使排队取消即时完成，worker 置 `Started=1` 后复查令牌再传 `item.CallerToken` 进 `RunOnEngineAsync` 执行 `ExportSnapshot`，成功后 `TrySetResult` 优先；`EnqueueExportAsync` 只 `await item.Completion.Task`（Started 后取消等待 worker 原生取消清理完成才完成）。编辑提交状态前先递增 `_latestRenderGeneration`；`OpenAsync` 两个 `WaitAsync` 用 nested try/finally 释放闸门。
- **关闭顺序**：`DisposeAsync` 在等待 `_lifecycleGate` 之前就置 closing/disposed、取消 `_closeCts`/`photoCts` 并调用当前 `photo.CancelOutstanding()`（打断持锁中的物化/OpenPhoto/BeforeRender），再拿 `_lifecycleGate`、收敛 `_exportEnqueueGate`/`_editGate`、等 worker 退出，随后 `photo.Dispose()` → `IMaterializedFile.Dispose()` → 关闭 `photoCts.Dispose()`；并发 `DisposeAsync` 共享同一 `_disposeCompletion` 等待完整收尾。切图时旧 `photoCts` 在旧 `photo`/`lease` 释放后 Dispose。`MemoryClient.Dispose()` 对称注销；导出背压 `WriteAsync` 用含关闭令牌的链接 token 且新建链接 CTS 对 `ObjectDisposedException` 做防护转换。
- **内存与异常模型**：`MemoryFootprintBytes` = 解码 `w*h*12` + 存活 Renderer `w*h*12` + 常驻 `Frame`/`BeforeFrame` 像素字节；MEM-05 `Caution` 仅记账，`Warning`/`Critical` 经 `RawDevelopMemoryClient` 与会话双重单飞投递，worker 执行 `DropRenderer` 后由下次渲染惰性重建。状态拒绝抛 `RawDevelopSessionException`（`Error` 分类），参数错误抛 `ArgumentException` 族，已释放会话抛 `ObjectDisposedException`，底层写盘/原生失败保留 `StorageException`/`RawDevelopEngineException`。
