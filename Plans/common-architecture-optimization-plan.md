# PhotoViewer 共通架构优化执行计划（Batch 1–4）

> **文档定位**：本文件记录继后台清理（`A1–D3`）与主屏 UI 清理（`Phase 0–5`）之后的下一阶段**跨平台共通性架构优化计划**。平台特定的原生渲染、原生设置/工具页与推理加速优化留待后续单端专项；进程级静态单例实例化（`AppServices` / 多窗口前提）已裁定延后。
>
> - **规范真源**：[Design/backend/README.md](../Design/backend/README.md) · [docs/backend-architecture.md](../docs/backend-architecture.md)
> - **纪律**：零未审批 UI 行为改动、严格守住 `ARCH-01` 零白名单与 `ARCH-05` 双版隔离、每批次独立验收（双版契约 + 四端编译检查）后独立提交。

---

## 总览路线图

| 批次 | 主题 | 核心交付 | 状态 |
|---|---|---|---|
| **Batch 1** | 门禁清零与契约卫生 | `CoreContractCheck` 双版 0 FAIL、`RawLoader` 诊断结果对象收敛、共享层 `EditionCapabilities` 收口 | 已完成 |
| **Batch 2** | 跨端 GPU 最近纹理缓存抽公共核心 | `PhotoViewer.Shared/RecentTextureCache.cs` 泛型状态机（`_current` + 7 份弱引用 LRU + 空纹理池 + 字节记账 + 压力修剪），接入 Apple / Windows / Android | 已完成 |
| **Batch 3** | 共享核心热点大文件拆解 | 拆解 HEIF 核心引擎（`YuvImageConverter` / `FastHeifDecoder` / `HeifContainer`）与数据库/核心状态机（`PhotoLibraryDatabase` / `FolderViewModel` / `PhotoRatingCoordinator` / `ImageFile` / `PhotoLoadSession`） | 进行中 |
| **Batch 4** | 端内验收/探针代码与 Release 隔离 | 引入 `-p:PhotoViewerAcceptance=true`（`DEBUG \|\| PHOTOVIEWER_ACCEPTANCE`），将四端 + `PhotoViewer.Apple` 约 6 万行验收/探针剥离出纯净 Release 发行包，并同步 Windows 发布脚本 | 待开始 |

---

## Batch 1：门禁清零与契约卫生

### B1-1：`CoreContractCheck` 基线 FAIL 清零
- 根因定位并修复 macOS 上 `AnalysisEditionChecks` 的 SQLite `readonly database` 失败（核查是否因跨用例状态/只读目录/连接池或单测清理顺序导致，禁止屏蔽断言）。
- 修复 `PhotoLibraryChecks.VerifyMigrationBackupAsync` 在 macOS `/var` → `/private/var` 符号链接路径比对误报（对齐真实路径或存储身份规范）。
- 核对 `StorageProfileChecks` 在 Windows 下目录符号链接身份用例与 `STOR-01` 规范的一致性（Windows 按 `STOR-01` 只做 `ToUpperInvariant` 归一、不解析符号链接目标；macOS 按 `realpath(3)` 解析目录符号链接）。
- **验收**：macOS 上双版（`ai` / `standard`）`CoreContractCheck` 均为 **0 FAIL**。

### B1-2：`RawLoader` 诊断结果对象收敛（`ARCH-07` / `DEC-06`）
- 参照 [HeifLoader.cs](../PhotoViewer/Core/Decoding/HeifLoader.cs) 引入不可变 `RawDecodeResult(DecodedImage? Image, string? FailureReason)`，在 `IRawDecoder` 上提供 `DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)` 默认实现，在 `RawLoader` 上提供 `DecodeWithDiagnosticsAsync` 并保留 `DecodeAsync` 便捷包装。
- 移除 `RawLoader.LastDecodeError` 与 `RawLoader.SetLastDecodeError` 进程级可变静态字段。
- 同步四端适配器（`WindowsRawDecoderAdapter`、`MacRawDecoder`、`iOSRawDecoder`、`AndroidRawDecoderAdapter`）覆写 `DecodeWithDiagnosticsAsync` 返回每请求独立失败原因；同步测试替身与 `Design/backend/04-decode-cache.md` `DEC-06`；在 `CoreContractCheck` 补并发诊断隔离断言。

### B1-3：共享层 `EditionCapabilities` 收口
- 在 `PhotoViewer/Core/Platform/` 新增零内部依赖的 `EditionCapabilities.cs`（暴露编译期静态常量 `IsAiEdition` / `HasDino`）。
- 梳理 `PhotoViewer/` 下非编译排除文件中的 `#if PHOTOVIEWER_DINO` 宏块：纯逻辑分支改用 `EditionCapabilities.HasDino`，仅保留引用仅 AI 版编译类型处的条件编译，确保双版 `ARCH-01` 与 `ARCH-05` 门禁 100% 通过。

---

## Batch 2：跨端 GPU 最近纹理缓存抽公共核心（`CACHE-08`）

- 在 `PhotoViewer.Shared/` 新增平台中立的 `RecentTextureCache<TTexture>`（纯 C#，零 UI/图形 API 依赖）：
  - 统一管理当前纹理、容量为 `TextureCacheGeometry.RecentCapacity`（7）的弱引用 `DecodedImage` 最近纹理 LRU、同尺寸空纹理复用池（支持按平台配置容量与单张上限）、总字节记账、命中/复用计数及受压修剪策略（Warning/Critical 清空最近与空池，保留当前）。
  - 通过委托/钩子执行平台原生释放动作，绝不持有 `DecodedImage` 强引用或 CPU 租约。
- 接入 `PhotoViewer.Apple/MetalPhotoRenderer.cs`、`PhotoViewer.Windows/Native/WindowsPhotoView.cs`、`PhotoViewer.Android/Native/AndroidPhotoRenderer.cs`；保持各端原生上传、异步暂存、着色器与显存预算公式不变。
- 在 `CoreContractCheck` 新增 `RecentTextureCacheChecks` 覆盖命中、LRU 淘汰、字节上限、空池复用、弱引用失效与压力修剪。

---

## Batch 3：共享核心热点大文件拆解

保持所有公共 API、命名空间归属与行为 100% 不变，按内聚职责拆分为独立协作类或 `partial` 文件：
1. **HEIF 解码核心**：`HeifContainer`、`FastHeifDecoder`、`YuvImageConverter`。
2. **数据库与领域状态机**：`PhotoLibraryDatabase`、`FolderViewModel`、`PhotoRatingCoordinator`、`ImageFile`、`PhotoLoadSession`。

---

## Batch 4：端内验收与探针代码剥离 Release

- 在 [Directory.Build.props](../Directory.Build.props) 统一支持 `-p:PhotoViewerAcceptance=true`（当 `Configuration == Debug` 或 `PhotoViewerAcceptance == true` 时定义 `PHOTOVIEWER_ACCEPTANCE`）。
- 四端头工程与 `PhotoViewer.Apple` 仅在 `DEBUG || PHOTOVIEWER_ACCEPTANCE` 下编译 `*Acceptance*.cs`、`*Check*.cs`、`*Probe*.cs`（排除生产用 `*StorageProfileProbe.cs`），同步条件守卫命令行参数分发入口。
- 同步更新 [PhotoViewer.Windows/publish-win-x64-singlefile.ps1](../PhotoViewer.Windows/publish-win-x64-singlefile.ps1)（先以同 Release 构型 + `-p:PhotoViewerAcceptance=true` 执行原生与双版本往返验收，再产出纯净正式包并走载荷扫描）、四端 `check-*-package.py`（增加纯净 Release 不含验收类型断言）、`Design/backend/07-settings-app.md`（`APP-07`）与 `DEV.md`。
