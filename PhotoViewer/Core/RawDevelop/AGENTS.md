# Core/RawDevelop — RAW 冲印配置文件摘要、本地目录与原生引擎端口（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.RawDevelop`。承载本地相机/镜头配置文件的纯 C# 摘要与校验（DCP 语义指纹、LCP 全文件 MD5）、内容寻址的本地 Profile 目录（`ProfileCatalog`）、中立备份迁移包（`ProfileBackupPackage`），以及 RAW 调色原生引擎窄端口（`IRawDevelopEngine` / `IRawDevelopEnginePhoto`）与 `pvrawdevelop` P/Invoke 生产实现（`RawDevelopNativeEngine` / `RawDevelopNativePhoto`）。上游分层与依赖门禁见 [docs/backend-architecture.md](../../../docs/backend-architecture.md) 与 [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)。

## 依赖与消费边界

- **依赖**：目录与 LCP 文件流读取依赖 B0 `Core.Storage` 与 B1 `Core.Storage.IO`；DCP 语义指纹核心 `DcpProfileDigest`（含 `DcpMacRoman`）仅依赖 .NET BCL，零内部命名空间引用、零原生库与 UI 依赖。原生引擎端口依赖 B0 `Core.Platform.NativeLibraryResolver`、B1 `Core.Exif`（单向 `Core.RawDevelop → Core.Exif`，使用 `XmpDevelopScalarReader` 及 `XmpDevelopScalarEdit`/`XmpDevelopBaseline` 模型，`Core.Exif` 不得反向引用本模块）与 .NET BCL P/Invoke；内存客户端依赖 B1 `Core.Memory`（单向 `Core.RawDevelop → Core.Memory`，`Core.Memory` 不回引本模块）；严禁引用 UI、`Console.Write*`、`OperatingSystem.Is*` 分支或新增 NuGet 包。
- **消费方**：本地 Profile 导入/索引、目录/备份包调用方与后续调色配方解析；`IRawDevelopEngine` 面向 B2 调色会话编排与无头集成验收；`RawDevelopMemoryClient` 由 B2 调色会话持有并注入 footprint 与 drop 回调。B1 端口只收引擎可直接读取的本机路径与托管字节/文本，`IFileRef` 解析与非本地介质物化租约归 B2，不进入引擎端口。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [DcpProfileDigest.cs](DcpProfileDigest.cs) | 纯内存 DCP 语义指纹：`DcpProfileDigest` 静态入口（`Compute` / `ComputeDetailed` / `TryCompute`）、`DcpProfileDigestComputer`（实现 `IDcpProfileFingerprint`）、`DcpProfileDigestDetails`（诊断与标签清单）、`DcpFingerprintException`（`Kind` 区分 `InvalidData` 与 `Unsupported`）。 |
| [DcpMacRoman.cs](DcpMacRoman.cs) | DCP 字符串非严格 UTF-8 字节序列的 Mac OS Roman 兼容解码表（内部查表，零编码页依赖）。 |
| [ProfileCatalogModels.cs](ProfileCatalogModels.cs) | `DcpProfileFingerprint`（`Name`/`Full`/`Render`/`UniqueCameraModel`）、`IDcpProfileFingerprint` 端口、目录条目与异常模型。 |
| [LcpProfileDigest.cs](LcpProfileDigest.cs) | LCP 全文件 MD5 流式/字节摘要与大写 32 位 hex 校验规范化。 |
| [ProfileCatalog.cs](ProfileCatalog.cs) | 本地内容寻址 Profile 目录导入、去重、原子落盘与语义摘要复核。 |
| [ProfileBackupPackage.cs](ProfileBackupPackage.cs) | Profile 中立备份包导出、结构校验、路径安全与导入合并。 |
| [ProfileCatalogJsonContext.cs](ProfileCatalogJsonContext.cs) | 目录索引 JSON 源生成编解码上下文。 |
| [RawDevelopEngineModels.cs](RawDevelopEngineModels.cs) | 原生引擎纯托管模型：`RawDevelopRenderOutputSpec`（0/1/2）、`RawDevelopViewKind`、`PvSampleFormat`、`RawDevelopExportFormat`、`RawDevelopView`（Fit/Full/Region 工厂）、`RawDevelopFrame`（构造校验样本字节长度）、`RawDevelopApplyResult`、`RawDevelopRecipeSnapshot`（`Packet`/`Edits`/`Baseline?`/`RecipeJson`）、`RawDevelopExportOptions`/`Result`、`RawDevelopEngineException`（`Status`/`Kind`/`StatusName`）。 |
| [IRawDevelopEngine.cs](IRawDevelopEngine.cs) | 原生引擎窄端口 `IRawDevelopEngine`（`OpenPhoto` 可选 `CancellationToken`）与 `IRawDevelopEnginePhoto : IDisposable`（`CancelOutstanding`、`ResetCancellation`、`UsesAiDenoise`、ApplyXmp、快照、参数/手势、Undo/Redo、Render、RenderSnapshot、Export、ExportSnapshot、ImageWidth/Height、DropRenderer）及线程与取消契约。 |
| [RawDevelopNativeMethods.cs](RawDevelopNativeMethods.cs) | 内部 C ABI 结构（`PvFrame`/`PvText`/`PvExportOptions`）与 `DllImport("pvrawdevelop", Cdecl)` 声明（含 `pv_cancel_reset`、`pv_photo_uses_ai_denoise` 及 recipe JSON 渲染/导出接口）、last-error 即时捕获及文本/帧释放辅助。 |
| [RawDevelopNativeEngine.cs](RawDevelopNativeEngine.cs) | `RawDevelopNativeEngine(libraryPath)`：经 `NativeLibraryResolver.RegisterPath` 按加载句柄登记原生库；同句柄幂等（别名/大小写路径不冲突），不同句柄抛 `InvalidOperationException`；按路径与可选令牌打开照片会话。 |
| [RawDevelopNativePhoto.cs](RawDevelopNativePhoto.cs) | `RawDevelopNativePhoto`：全部原生句柄与同步 API 封装、Open 起始 `pv_cancel_reset` 与 Open 期令牌取消回调注册、`CancelOutstanding` 非阻塞跨线程取消、显式 `ResetCancellation`（工作方法不自动 reset）、像素/文本 `Marshal.Copy` 后立即释放、Recipe 快照（`TryReadBaseline` 可空基线）、句柄生命周期与惰性 Renderer 重建。 |
| [RawDevelopMemoryClient.cs](RawDevelopMemoryClient.cs) | `RawDevelopMemoryClient`：`IMemoryClient` + `IDisposable`，footprint 回调与 Warning/Critical 单飞非阻塞 drop 投递；构造注册 `MemoryGovernor`、`Dispose` 对称注销。 |

## 原生引擎端口契约要点

- **句柄生命周期**：会话句柄按 cancel → context → photo → image（`pv_image_decode_full` 全尺寸解码）→ renderer 顺序创建；任一步失败按释放顺序清理已建句柄后抛出原异常。`Dispose` 先发起非阻塞 `pv_cancel_request`，再按 renderer → image → photo → context → cancel 顺序销毁并置零，可重复调用且不抛异常；Export 句柄每次导出独立创建、运行并在 `finally` 销毁。`DropRenderer()` 销毁并置零 Renderer，下一次 `Render` 惰性重建。
- **内存与文本所有权**：`pv_text` 与 `pv_frame` 只在 `PV_STATUS_OK` 时持有原生内存，均按 `ref` 传指针结构；先 `Marshal.Copy` 到托管数组/字符串、紧接着调用一次 `pv_text_free` / `pv_frame_free` 释放（或确认原生已清零），严禁按值复制后二次释放。失败路径先捕获 `pv_last_error_kind` 与消息（避免后续释放调用的状态覆盖 last error），再清理出参并抛 `RawDevelopEngineException`。
- **像素与尺寸口径**：`RawDevelopFrame` 的 `F16Bits` 每样本为 half 位模式的 2 字节表示，字节长度严格为 `Width * Height * Channels * BytesPerSample`；`ImageWidth`/`ImageHeight` 取自 `pv_image_stats`，是方向与裁剪前的解码统计宽高，渲染输出尺寸以 `RawDevelopFrame` 宽高为准。
- **同步与串行线程约定**：所有底层调用均为同步阻塞，调用方必须放后台 worker 执行。同一 `IRawDevelopEnginePhoto` 除 `CancelOutstanding()` 外的全部方法（含 `ResetCancellation()`）须由调用方串行化到同一 worker 或串行队列，不得并发调用；Renderer 非线程并发。`CancelOutstanding()` 是唯一允许从任意其它线程并发调用的方法，只做非阻塞 `pv_cancel_request`、绝不 reset，且已释放后调用安全不抛。`Dispose` 不阻塞等待在途 worker 调用，B2 必须先停止 worker（或先取消并等待 worker 退出）再释放会话。
- **取消与显式 reset 契约**：`OpenPhoto` 开始时先 `pv_cancel_reset` 新句柄，随后将可选 `CancellationToken` 经 `CancellationToken.Register` 绑定到原生 cancel 句柄的 `pv_cancel_request` 回调，覆盖 context/photo 打开与全尺寸解码，并在返回前或清理句柄前（`using` 块结束处）解除注册。取消失败的打开按 `RawDevelopEngineException`（`Status = PV_STATUS_CANCELLED = 1`）报告并清理全部已建句柄。会话内所有工作方法**不自动 reset** 取消标志——否则会在检查后抹掉刚到达的 `CancelOutstanding`。B2 的 `RunOnEngineAsync` 必须在持有 `_engineGate` 后按顺序执行：先 `ResetCancellation()`，再检查令牌（`ThrowIfCancellationRequested`），再注册令牌回调到 `CancelOutstanding()`；只有上一项任务已结束（或明确要让在途任务继续）时才允许 reset。
- **AI Denoise 开关区分**：`UsesAiDenoise` 调 `pv_photo_uses_ai_denoise`（开关启用且 Amount > 0），不能用 `ai_denoise_amount` 数值大于 0 替代——默认 Amount 为 0.5 但开关关闭时 `UsesAiDenoise` 为 false。
- **Recipe 快照回放与导出**：`GetRecipeSnapshot` 同时取 `pv_photo_xmp_packet` 与 `pv_photo_recipe_json`，并用 `XmpDevelopScalarReader.TryReadBaseline` 提取基线——缺 `crs:Look`、缺 CameraProfile 或仅有增量温度而无绝对温度时 `Baseline` 为 null，不阻断 `Render` / `RenderSnapshot` / `Export` / `ExportSnapshot`；是否允许据此新建 sidecar 由 B2 决定拒绝。`RenderSnapshot` 走 `pv_renderer_render_output_recipe_json` 回放 `RecipeJson`，`ExportSnapshot` 走 `pv_export_run_recipe_json` 按指定快照导出，二者均不读取也不修改当前会话 `EditSession` 与 Undo/Redo History。`RenderSnapshot` 与 `Render` 共用 Renderer 惰性重建规则；`Export` 仍导出当前会话配方快照。导出与快照导出每次独立创建并销毁 Export 句柄。
- **共享解析器共存**：原生库导入统一经 B0 `Core.Platform.NativeLibraryResolver` 登记，不在本模块自行调用 `SetDllImportResolver`。`pvrawdevelop` 走 `RegisterPath`（按 `NativeLibrary.Load` 句柄判同库，同句柄幂等，不同句柄拒绝并明确抛 `InvalidOperationException`），与 `pvhevc` 的 `RegisterLoader` 在同一程序集解析器中并存；`pvhevc` 侧对冲突捕获回退不影响 `pvrawdevelop` 的显式报错。

## DCP 指纹契约要点

- **容器与 IFD0**：仅读 IFD0（TIFF 变体 magic `0x4352`，`II`/`MM` 大小端），条目按文件出现顺序处理；矩阵标量与字符串、PGTM2/HDR/IlluminantData 内部多字节字段按 TIFF 字节序解析，所有写入哈希的字节统一为小端；哈希输出为大写 MD5 hex。
- **哈希块布局**：主块以有效 CM1（3 列且行数 `>1`）为前提。顺序为各光源分支的 `uint16` 校准光源 + CM + FM + RM（CM2 分支要求行数/元素数与 CM1 对齐，CM3 分支另要求 CM2 分支有效；`ColorPlanes==0` 时首个 CM2 提升为 CM1）→ `ProfileName`/`Group`（仅 full）→ 校准签名 → `EmbedPolicy` `uint32`（仅 full，默认 0）→ 版权（仅 full）→ HSM1/2/3（按分支约束）→ HSM 编码（任一已纳入 HSM 且编码非 0）→ LookTable（表与编码一起）→ BEO → DBR → ToneCurve → ProfileToneMethod。PGTM2 的 16 字节内部 MD5 与 HDR 块（`hdr` + 非 1.0f 的 hint）独立于 CM1，位于两者末尾（HDR 仅 `count==8` 解析，其它 count 作为标签 count 不匹配忽略，忽略额外字节不生效）。`UniqueCameraModel`（50708）只作索引，不进哈希。
- **矩阵与表**：CM 按 D50 xy `(0.3457, 0.3585)` 对应 XYZ 向量计算 `M*w` 的最大有符号分量，仅在正值且越出 `[0.99, 1.01]` 时按比例缩放；矩阵/FM/RM 均按分母 10000、远离零四舍五入量化写 `(int32 分子, int32 10000)`。HSM 与 Look 均要求 dims 满足 H>0、S>1、V>0，并支持完整或省略 sat0 的 Float 表，sat0 value scale 强制 1，省略时取 `(sat1 hue, sat1 satScale, 1)`。
- **错误语义**：损坏/截断/越界/非有限数值/量化溢出、非法 PGTM2 参数与内部结构、HDR version 非 1、IlluminantData 内部结构非法返回 `InvalidData` 并抛 `DcpFingerprintException`；普通标签类型或 count 不匹配在读取前忽略并保留先前有效值（其部分截断载荷不被读取）。`RGBTables`/`RGBTablesDraft` 的 Undefined 数据与 PGTM2 `dataType=2`（float16）抛 `Kind=Unsupported` 的 `DcpFingerprintException`，`TryCompute` 返回 `false` 携带同类错误。

## 支持边界与约束

- **字符串编码**：取标签首个 NUL 之前的字节；优先严格 RFC 3629 UTF-8 解码，失败则整段按 Mac OS Roman 解码，哈希写解码后字符串的 UTF-8 字节。严格 UTF-8 拒绝代理码点字节序列（如 `ED A0 80`）后会走 MacRoman 兼容路径，该罕见非规范输入属于已记录边界。
- **BEO 量化**：先量化到分母 10000 的 rational（`round_half_away(v*10000)/10000`），再量化到分母 100 写 `double`；非有限值或 `|v| >= 21474836.5` 的非物理极端输入按显式解析失败处理。
- **语义边界**：Profile 目录部分只做 DCP/LCP 身份校验与文件管理，不替代 DCP 指纹之外的色彩判定；遇到未覆盖语义一律返回 `Unsupported`，不产出伪造摘要。原生引擎部分只做窄 C ABI 透传与托管模型转换，不自建调色算法或像素色彩转换。共享源码严禁 `Console.Write*`。
