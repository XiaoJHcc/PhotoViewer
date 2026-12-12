# PhotoViewer 后台清理分阶段执行计划

> **文档定位**：本文件是 [backend-architecture-audit-and-debt.md](./backend-architecture-audit-and-debt.md) 审计结论的正式落地执行手册，面向在 Windows 开发机（`D:\Git\PhotoViewer`）按阶段推进改造的实施代理。每项里程碑均绑定唯一后台规范、明确四端同步范围、给出实现红线与可机检验收标准。
>
> - **关联规范入口**：[Design/backend/README.md](../Design/backend/README.md)（含 `00-architecture.md`–`07-settings-app.md` 及 [Design/spec/editions.md](../Design/spec/editions.md)）
> - **关联审计基线**：[Plans/backend-architecture-audit-and-debt.md](./backend-architecture-audit-and-debt.md)
> - **基线提交**：`b1560da`
> - **适用实施环境**：Windows 工作站（PowerShell 5.1；可构建并运行共享核心、`Tools/` 工具链与 Windows `standard`/`ai` 双版原生壳；macOS / iOS / Android 端在本机执行静态源码对齐，真机与平台构建验收留待对应环境补验）

---

## 1. 执行纪律与硬性红线（Execution Protocol）

### 1.1 单一规范权威

- 所有后台架构分层、数据持久化、并发语义、错误处理、缓存与装配契约，以 [Design/backend/](../Design/backend/README.md) 为**唯一权威基准**；产品可见双版边界以 [Design/spec/editions.md](../Design/spec/editions.md) 为准。
- **严禁**为图省事修改或削弱设计规范条款，**严禁**删减或放宽 [Tools/CoreContractCheck/](../Tools/CoreContractCheck/CoreContractCheck.csproj) 既有校验断言，**严禁**以反射调用、动态派发或未登记的全局静态事件绕过 `ARCH-01` 编译期依赖方向检查。

### 1.2 零未审批 UI 改动

- 全程为**纯后台、装配边界与工程卫生清理**，严禁新增任何用户可见 UI 控件、解释性文案、按钮、弹窗提示或未经审批的交互变化。
- 标准版移除或拒绝特征库清除接口（`A1`）、设置开放策略解耦（`A3`）均不得改变既定产品界面呈现（既定 UI 边界见 [editions.md](../Design/spec/editions.md) 与 [settings.md](../Design/spec/settings.md)）。

### 1.3 四端源码同步义务

- 任何修改 `PhotoViewer/` 公共命名空间、类型迁移位置、接口端口或构造函数签名的里程碑，**必须**全仓检索并同步更新以下全部工程中的调用点与 `using` 声明：
  - [PhotoViewer.Windows](../PhotoViewer.Windows/PhotoViewer.Windows.csproj)
  - [PhotoViewer.Mac](../PhotoViewer.Mac/PhotoViewer.Mac.csproj)
  - [PhotoViewer.iOS](../PhotoViewer.iOS/PhotoViewer.iOS.csproj)
  - [PhotoViewer.Android](../PhotoViewer.Android/PhotoViewer.Android.csproj)
  - [PhotoViewer.Apple](../PhotoViewer.Apple/)（链接进 Mac / iOS 的共享源）
  - [PhotoViewer.Shared](../PhotoViewer.Shared/)（链接进四端与 `CoreContractCheck` 的共享源）
  - [PhotoViewer.Heif](../PhotoViewer.Heif/)（链接进 Windows / Android / `HeifFastDecodeTest` 的共享源）
  - [Tools/](../Tools/)（含 `CoreContractCheck`、`SettingsDefaultsCheck`、`HeifFastDecodeTest`、`ColorTestTool`、`ColorEngineLutCheck`、`CvDebugTool`、`ExifTestTool`、`RawDecodeTool`、`WindowsTypeCheck`）
- 对 Windows 本机无法编译或运行的 Apple 端（`PhotoViewer.Mac`、`PhotoViewer.iOS`、`PhotoViewer.Apple`）与未接真机的 Android 端，在里程碑报告中**必须诚实标注「已完成静态源码对齐，待 macOS/iOS/Android 补编补验」**，严禁虚报已编译通过或已运行。

### 1.4 Windows PowerShell 5.1 命令与本地验证矩阵

Windows 默认终端为 **Windows PowerShell 5.1**：
- **命令语法约束**：不支持 `&&` 与 `||` 短路连接符，必须使用 `;` 分隔命令并在每步检查 `$LASTEXITCODE -ne 0` 或 `$?`；禁止假设 POSIX 工具（`grep`、`head`、`rm -rf`），使用 `rg` 或 PowerShell 原生 cmdlet。
- **提交信息编码**：所有 `git commit` 的中文提交信息必须先写入 UTF-8 无 BOM 临时文件，再使用 `git commit -F <文件>` 提交，避免 PowerShell 控制台编码污染提交历史。
- **构建与自检命令矩阵**（仓库根目录 `D:\Git\PhotoViewer` 下执行）：

```powershell
# 1. Core 契约自检（双版均需通过）
dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=ai
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project Tools/CoreContractCheck -c Release -p:PhotoViewerEdition=standard
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 2. 设置默认值自检
# 注意：D1 移除 PhotoViewer.csproj 隐式默认 edition 后，未内置传入 edition 的工具工程须显式传 -p:PhotoViewerEdition=ai|standard
dotnet run --project Tools/SettingsDefaultsCheck -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 3. HEIF 快速解码与色彩对照工具
dotnet run --project Tools/HeifFastDecodeTest -c Release -- selftest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project Tools/HeifFastDecodeTest -c Release -- e2e
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project Tools/HeifFastDecodeTest -c Release -- smoke
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project Tools/HeifFastDecodeTest -c Release -- read
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 4. 色彩引擎回归
dotnet run --project Tools/ColorTestTool -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project Tools/ColorEngineLutCheck -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 5. Windows 原生壳双版构建
dotnet build PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=standard
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet build PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=ai
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 6. Windows 原生隔离冒烟与色彩检查（按 DEV.md 显式传入 Fixtures 绝对路径）
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=standard -- --pv-native-smoke "--pv-acceptance-fixtures=$PWD/Fixtures"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=standard -- --pv-native-color "--pv-acceptance-fixtures=$PWD/Fixtures"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project PhotoViewer.Windows -c Debug -p:PhotoViewerEdition=ai -- --pv-native-smoke "--pv-acceptance-fixtures=$PWD/Fixtures"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
```

### 1.5 阶段闸门与提交规范

- **原子里程碑提交**：15 个里程碑（`A1–A4`、`B0–B3`、`C1–C4`、`D1–D3`）按序逐个实现、独立运行对应验证项、独立提交。严禁跨里程碑混杂未验证代码。
- **提交信息格式**：
  - 标题：`<type>(<scope>):后台清理<里程碑>:<功能要点>`（例如：`fix(database):后台清理A1:三库并发超时与清库代际门控`）。
  - 正文：简明写明改动内容、影响的端/模块以及本轮实跑的验证命令与结果（Apple 端未在本机运行须如实写明“静态源码对齐，待补验”）。
  - 落款：按规范附上 `Co-Authored-By: <主模型> / <子代理模型>`。
- **Phase 级人工闸门**：**每完成一个 Phase（A / B / C / D），必须暂停并向用户汇报本阶段改动摘要、验证证据与非 Windows 端待补验清单；经用户验收确认后，方可启动下一 Phase**。禁止跨 Phase 连续大改。

---

## 2. 全景进度表与阶段依赖

### 2.1 里程碑总览追踪表

| 状态 | 里程碑 | 名称 | 对应规范 ID | 提交 SHA | 验证状态 |
|---|---|---|---|---|---|
| `[x]` | **A1** | 三库并发安全、清库代际门控与标准版守卫 | `DATA-02/03/04/05/07`、`ARCH-05` | `6dfc8ef` | 双版 `CoreContractCheck`（除基线既有 2 项符号链接身份用例外通过） |
| `[x]` | **A2** | 单飞取消隔离与单图 CV 落库闭环 | `AI-03/04/06`、`ARCH-09` | `eedda3e` | 双版 `CoreContractCheck`（同上） |
| `[x]` | **A3** | 统一应用活跃闸、退出写盘有界等待与设置功能开放策略 | `APP-06`、`CONF-01/02`、`ARCH-09` | `6dbff8d` | 双版 `CoreContractCheck`（同上）、`SettingsDefaultsCheck` 与 Windows 双版构建通过 |
| `[x]` | **A4** | 准入异常统一与解码管线语义修补 | `MEM-03`、`DEC-04/05/07`、`ARCH-07` | `630ff28` | 双版 `CoreContractCheck`（同上）、`HeifFastDecodeTest` `selftest`/`e2e`、Windows 双版构建与原生冒烟通过 |
| `[x]` | **B0** | 建立 `ARCH-01` 编译产物命名空间依赖门禁与契约参数断言 | `ARCH-01`、`Design/backend/README.md §4` | `4ebc5faf` | 双版 `CoreContractCheck` 门禁通过（未登记/逆向/成环/陈旧均为 0）；全量契约仍只有基线既有 2/3 FAIL（AI 版 2、标准版 3，均为只读临时库与 `/private` 路径） |
| `[x]` | **B1** | 破除全部 4 处 `Core → ViewModels` 逆向依赖 | `ARCH-01`、`APP-01` | `02ed8222` | 双版 `CoreContractCheck` 门禁通过；`SettingsDefaultsCheck` 全过；全量契约保持基线既有 2/3 FAIL |
| `[x]` | **B2** | `Core/Exif` 命名空间归位、解除 VM 越权停机与星级索引/策略快照修复 | `ARCH-01/03/04`、`EXIF-04/05` | `c9685e66` | 双版 `CoreContractCheck` AI 3334 / Standard 2990 PASS，保持基线既有 2/3 FAIL；本机 Windows `PhotoViewer.Windows` 双版 Debug 0 警告 0 错误、双版 `--pv-native-smoke` 与 Standard `--pv-native-color` 均 PASS、Windows 双版 `CoreContractCheck` 3377 / 3344 PASS（新增回归断言后 3379 / 3346 PASS，仅余既有 2 项符号链接失败）；macOS / Android / iOS 模拟器双版构建与 `WindowsTypeCheck` 双版通过 |
| `[x]` | **B3** | 按版别独立数据根原语与 `PhotoFingerprint` 归位 B0 | `ARCH-06/08`、`IDEN-05`、`EDITION-06/08` | `f549b9e6` | 双版 `CoreContractCheck` 门禁通过（AI 3379 / Standard 3035 PASS，保持基线既有 2/3 FAIL）；本机 Windows `PhotoViewer.Windows` 双版 Debug 0 警告 0 错误、双版 `--pv-native-smoke` 与 Standard `--pv-native-color` 均 PASS、Windows 双版 `CoreContractCheck` 3377 / 3344 PASS（新增回归断言后 3379 / 3346 PASS，仅余既有 2 项符号链接失败）；`SettingsDefaultsCheck` 全过；macOS / Android / iOS 模拟器双版构建、`WindowsTypeCheck` 双版与 macOS 双版纹理缓存冒烟通过 |
| `[x]` | **C1** | 按 `ARCH-01` 归属表重组命名空间并补齐 4 处隐性断环 | `ARCH-01/04`、`DEC-01` | `70a1c01c` | 双版 `CoreContractCheck` AI 3381 / Standard 3036 PASS，保持基线既有 2/3 FAIL；Core 白名单全部清零，仅余 4 条 B3 VM 边、3 个压测根类型与 D2 `Core.Storage.IO` 登记；色彩/LUT/设置检查、macOS/Android 双版构建与 `WindowsTypeCheck` 双版通过，iOS C# 编译通过（签名环境失败） |
| `[x]` | **C2** | 拆解 `BitmapLoader`（1,927 行上帝类） | `CACHE-01..08` | `a83d3531` | `BitmapLoader` 1857→458 行，四个协作组件落地；双版 `CoreContractCheck` AI 3381 / Standard 3036 PASS，保持基线既有 2/3 FAIL；macOS/Android 双版、`WindowsTypeCheck` 双版与 HEIF 工具构建通过，Windows 双版本原生冒烟与 HEIF `selftest`/`e2e` 通过 |
| `[x]` | **C3** | 拆解 `MainViewModel` 与 `FolderViewModel`，打平 VM 环 | `APP-02/03`、`EXIF-04` | `7ae5c0b9` | 双版 `CoreContractCheck` AI 3399 / Standard 3051 PASS，保持基线既有 2/3 FAIL；4 条 B3 VM 边全部清零，命名空间与类型对白名单均为 0；评分/同步/刷新回归、设置检查、macOS/iOS/Android 双版构建与 `WindowsTypeCheck` 双版通过 |
| `[x]` | **C4** | 启动装配完整性自检与结构化日志 | `APP-04/05`、`ARCH-02/07` | `d9d16424` | 双版 `CoreContractCheck` AI 3500 / Standard 3152 PASS，保持基线既有 2/3 FAIL；共享源码与 IL `Console.Write*` 清零；设置检查、macOS/iOS/Android 双版构建与 `WindowsTypeCheck` 双版通过；macOS 真实进程 Standard 16/17、AI 17/17 槽装配冻结成功；Windows 双版本原生冒烟与 Standard 色彩实测通过，Android 重建与 Apple 设备日志待补验 |
| `[x]` | **D1** | 压测隔离、废弃签名与构建卫生清理 | `APP-07`、`ARCH-04/05`、`AI-07` | `91cb871c` | macOS Release 双版 `CoreContractCheck` AI 3527 / Standard 3179 PASS，仅余既定 2/3 项基线失败；设置、色彩/LUT、HEIF 编译、Windows 双版类型检查与 Mac/iOS/Android 双版编译通过 |
| `[x]` | **D2** | `PhotoViewer.Heif` 对齐、`Core.Storage.IO` 拆分与 0 白名单收官 | `ARCH-01/04` | `cc41d569` | 0 豁免硬门禁生效；Release 双版 AI 3526 / Standard 3178 PASS、Debug AI 3577 PASS，仅余既定基线失败；设置、HEIF 编译、Windows 双版类型检查与 Mac/iOS/Android 双版编译通过 |
| `[x]` | **D3** | 算法收口与长期文档同步 | `DEC-03`、`STOR-01` | `28bd251f` | macOS Release 双版 AI 3579 / Standard 3231 PASS、5 SKIP，仅余既定 2/3 项基线失败；53 项缩放回归通过，Windows 身份断言按平台待验；设置、色彩/LUT、HEIF 编译、Windows 双版类型检查、macOS 双版 Release、iOS 双版 C# Compile 与 Android 双版 Release 通过 |

> Phase C C1–C4 本机 Windows 收口：`PhotoViewer.Windows` 双版 Debug 0 警告 0 错误；`CoreContractCheck` AI 3503 / Standard 3467 PASS、2 SKIP，仅余 2 项符号链接目录身份基线失败；`SettingsDefaultsCheck` ALL PASS；`HeifFastDecodeTest` `selftest`/`e2e` PASS；`ColorTestTool` 68 项 PASS、`ColorEngineLutCheck` 全部对照逐字节一致（缺少本地样本的检查项 SKIP）；双版 `--pv-native-smoke`（Standard 61 / AI 64 项）与 Standard `--pv-native-color`（27 项）均 0 失败、退出码 0。
>
> Phase D D1–D3 本机 macOS 收口：`CoreContractCheck` Release AI 3579 / Standard 3231 PASS、5 SKIP，仅余既定 2/3 项临时 SQLite 只读与 `/private` 路径基线失败；`SettingsDefaultsCheck`、`ColorTestTool`、`ColorEngineLutCheck`、`HeifFastDecodeTest` Release 编译、Windows 双版类型检查、macOS 双版 Release、iOS 双版 C# Compile 与 Android 双版 Release 通过。iOS 完整签名受本机 `codesign` 时间戳错误阻塞；Windows 原生、HEIF 四子命令运行与各端真机项目按第 7 章交接。

> Phase A 复审收口（iOS `CS0165` 修复、派生缓存锁内 epoch 防回填竞态、删除零调用无门控写入口、单图 CV 落库异常隔离及 `DiskWriteTracker`/`ApplicationActivityGate` 并发加固）已完成验收，正式放行 Phase B。

> 本机启用符号链接权限时，`StorageProfileChecks` 的 2 项符号链接目录身份用例在基线 `630ff28` 即失败（Windows 本地身份只做大小写归一），与 Phase A 改动无关。

### 2.2 阶段依赖图

```mermaid
flowchart LR
    subgraph PhaseA["Phase A：P0 数据安全与止血"]
        A1["A1 三库并发/清库门控/标准版守卫"] --> A2["A2 单飞隔离与单图CV闭环"]
        A2 --> A3["A3 统一活跃闸/退出等待/开放策略"]
        A3 --> A4["A4 准入异常与解码语义修补"]
    end

    subgraph PhaseB["Phase B：机检门禁与破除Core逆向"]
        B0["B0 ARCH-01 命名空间门禁"] --> B1["B1 消除4处 Core->ViewModels"]
        B1 --> B2["B2 Exif归位/禁VM停机/星级索引"]
        B2 --> B3["B3 分版数据根与指纹归B0"]
    end

    subgraph PhaseC["Phase C：彻底断环与上帝类拆解"]
        C1["C1 命名空间重组与4处隐性断环"] --> C2["C2 拆解 BitmapLoader"]
        C2 --> C3["C3 拆解 MainVM/FolderVM 与扁平化"]
        C3 --> C4["C4 装配校验与结构化日志"]
    end

    subgraph PhaseD["Phase D：卫生清零与文档收官"]
        D1["D1 压测隔离/去旧签名/去隐式edition"] --> D2["D2 Heif对齐/Storage.IO/0白名单"]
        D2 --> D3["D3 预滤波/Win归一/文档原地同步"]
    end

    PhaseA -->|"Phase A 闸门验收"| PhaseB
    PhaseB -->|"Phase B 闸门验收"| PhaseC
    PhaseC -->|"Phase C 闸门验收"| PhaseD
```

---

## 3. Phase A — P0 数据安全、并发止血与语义修补（`A1–A4`）

### A1：三库并发安全、清库代际门控与标准版守卫

#### 规范依据
- `DATA-02`（永久库迁移前在线备份、高版本只读不可用降级）
- `DATA-03`（`busy_timeout=5000`、`library.db` `synchronous=FULL`、WAL 只在建库写入）
- `DATA-04`（特征库写入代际与清库原子性、派生缓存订阅重置事件）
- `DATA-05`（`io_cache.db` 首次写入惰性建库、无库读/失效为空操作）
- `DATA-07` / `ARCH-05`（标准版特征库边界与后台清库守卫）

#### 改造范围与同步点
1. **[PhotoDatabase.cs](../PhotoViewer/Core/Database/PhotoDatabase.cs)**：
   - `OpenConnectionInternal()`（当前 `L532–546`）：连接 PRAGMA 补齐 `busy_timeout=5000;`（与 `PhotoLibraryDatabase` / `IoMetadataCacheDatabase` 对齐）。
   - 新增内部单调递增写入代际（如 `WriteGeneration`，随初始化与每次 `DeleteDatabaseAsync` 推进）与库重置事件（如 `public static event Action? DatabaseReset;`）；提供受代际门控的提交入口或重载（传入捕获代际，提交事务内复核当前代际；若已过期则静默丢弃并跳过写入，返回「已过期/未写入」状态）。
   - `DeleteDatabaseAsync`（`L96–115`）：在 `_initLock` 内严格按 `DATA-04` 顺序执行：推进写入代际 → `_initialized = false` → `SqliteConnection.ClearAllPools()` → 删除主库及 `-wal`/`-shm` → 打开新连接写 `WAL` 与空表 → 恢复 `_initialized = true`；释放锁后再触发 `DatabaseReset` 事件，防止订阅方在锁内回调再入。
   - **标准版守卫**：在 `!PHOTOVIEWER_DINO` 编译分支中移除 `DeleteDatabaseAsync` 或显式抛出 `NotSupportedException`（不得静默成功，也不得仅靠 UI 隐藏入口）。
2. **特征库写入调用方与派生缓存订阅**：
   - [FolderFeatureIndexer.cs](../PhotoViewer/Core/AI/FolderFeatureIndexer.cs)：批量轮次开始或每批次写前捕获当前写入代际，经 `PhotoDatabase.WriteIndexedAsync` 校验代际提交；过期则跳过 `DinoFeatureCache.PutMemoryCache`。
   - [DinoFeatureCache.cs](../PhotoViewer/Core/AI/DinoFeatureCache.cs)（`L192–203`）：即发即忘的 `WriteFeatureAsync` 改为捕获发起前代际；写入失败或因代际过期被丢弃时不再污染 `_memoryCache`；订阅 `PhotoDatabase.DatabaseReset` 自清 `_memoryCache` 与 `_inflight`。
   - [MainViewModel.cs](../PhotoViewer/ViewModels/Main/MainViewModel.cs)（`L865, L902, L982, L1424–1438`）：`SyncRatingToDatabaseAsync` 经代际校验提交 `UpdateRatingAsync`。
   - [ShakeFlagService.cs](../PhotoViewer/Core/AI/ShakeFlagService.cs) 与 [AnalysisResultCache.cs](../PhotoViewer/Core/AI/AnalysisResultCache.cs)：订阅 `PhotoDatabase.DatabaseReset` 自动执行自身全量失效（避免门面反向调用 B2 缓存）。
3. **[SettingsViewModel.AI.cs](../PhotoViewer/ViewModels/Settings/SettingsViewModel.AI.cs)**（`L133–185`）：
   - 将 `ClearDatabaseCommand` 与 `ClearFeatureDatabaseConfirmedAsync` 用 `#if PHOTOVIEWER_DINO` 隔离（标准版不暴露该命令/方法，或在必须保留签名的场合先做 `#if` 移除并同步核对四端及 `Tools/` 调用点；检查 [WindowsSettingsPages.Ai.cs](../PhotoViewer.Windows/Native/WindowsSettingsPages.Ai.cs)、[MacNativeSettingsPresenter.cs](../PhotoViewer.Mac/Native/MacNativeSettingsPresenter.cs)、[AndroidNativeChecks.Faults.cs](../PhotoViewer.Android/Native/AndroidNativeChecks.Faults.cs) 是否均已受 `PHOTOVIEWER_DINO` 保护）。
4. **[PhotoLibraryDatabase.cs](../PhotoViewer/Core/Database/PhotoLibraryDatabase.cs)**：
   - `OpenConnectionInternal()`（`L1244`）：改为 `PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;`。
   - `MigrateSchema`（`L1265–1295`）：当读取到 `0 < version < CurrentSchemaVersion` 时，在执行迁移事务之前，使用 `conn.BackupDatabase(backupConn)` 在同目录生成带源版本号的备份文件（如 `library.db.v{version}.bak`）；若备份抛出异常则立即中止迁移，向外报告不可用错误。
   - 当 `version > CurrentSchemaVersion`（`L1268–1272`）：记录明确状态使星级数据库进入受控不可用/只读降级态（`UserFacingException` / 只读提示通道），不破坏原库文件，浏览与文件星级写入不受影响。
5. **[IoMetadataCacheDatabase.cs](../PhotoViewer/Core/Database/IoMetadataCacheDatabase.cs)**：
   - 取消 `Initialize()`（`L29–61`）无条件在磁盘创建空库的动作，改为仅固定并校验 `_dbPath`（及内存准备状态）；库文件首次存在性建库延迟到第一次真实 `WriteAsync`（`L103`）时在 `_initLock` 内执行 `EnsureWalMode` + `EnsureSchema`。
   - 库文件尚不存在时：`ReadAsync`（`L81`）直接返回 `null`（miss）；`InvalidateStorageAsync`（[RatingSyncExecutor.cs:398](../PhotoViewer/Core/Rating/Sync/RatingSyncExecutor.cs) 唯一生产调用方）直接返回不建库。

#### 实现红线与避坑
- 严禁在 `PhotoDatabase`（B1）内直接引用或调用 `DinoFeatureCache` / `ShakeFlagService` / `AnalysisResultCache`（B2），必须通过事件解耦（`ARCH-01`）。
- 标准版 `DeleteDatabaseAsync` 若被 `CoreContractCheck`（standard 模式）或任何测试路径调用，必须验证「要么编译期不存在、要么显式拒绝抛 `NotSupportedException`」，绝不允许回落为空操作。
- `library.db` 在线备份目标路径必须落在同目录，确保同卷且有明确版本号后缀；不得在原库版本 `0` 新建表时误生成空备份。
- `DatabaseReset` 触发前必须确保 `_initLock` 已释放，避免订阅方（如 UI 刷新型订阅）在锁内产生死锁。

#### 验证与新增断言
- 在 [Tools/CoreContractCheck/](../Tools/CoreContractCheck/) 新增/扩充断言：
  - 模拟在途写入持有旧代际时调用 `PhotoDatabase.DeleteDatabaseAsync()`，验证旧代际写入被静默丢弃、新库保持干净且派生缓存被清空（`DATA-04`）。
  - 验证标准版下清库入口不可用或显式拒绝（`ARCH-05`）。
  - 验证 `library.db` `PRAGMA synchronous` 返回 `2`（`FULL`），旧版本迁移前生成 `.bak` 备份且数据完整，高 `user_version` 进入受控不可用态且不改写原库字节（`DATA-02/03`）。
  - 验证新初始化目录执行 `IoMetadataCacheDatabase.ReadAsync` 与 `InvalidateStorageAsync` 后磁盘**不生成** `io_cache.db`；首次 `WriteAsync` 后生成并可正常读写失效（`DATA-05`）。
- 运行：`CoreContractCheck`（`ai` + `standard`）及 Windows 双版编译。

#### 完成标准
- `features.db` 具备 `busy_timeout=5000` 与写入代际门控，清库原子闭环且标准版有后台硬守卫；`library.db` 具备 `FULL` 同步、迁移前在线备份与高版本只读降级；`io_cache.db` 不再产生空库；双版 `CoreContractCheck` 全通过。

---

### A2：单飞取消隔离与单图 CV 落库闭环

#### 规范依据
- `AI-03`（单图 CV 回写两版共有、排除增强/代理/无指纹图、共有特征写入事件通知、触发帧防自触发闪烁）
- `AI-04`（`DinoFeatureCache` 单飞取消隔离、批量与单图 560 短边统一入口）
- `AI-06`（`CvDiagnosticPresenter` 只读、Standard 版不增批量入口）
- `ARCH-09`（单飞共享任务取消约定）

#### 改造范围与同步点
1. **[DinoFeatureCache.cs](../PhotoViewer/Core/AI/DinoFeatureCache.cs)**：
   - 重写 `_inflight` 单飞协调（当前 `L35, L52–63`）：底层共享任务使用独立聚合 `CancellationTokenSource`，**不捕获首个调用方的 `CancellationToken`**。每个调用方登记为独立等待者并关联自身 `ct`：单个 `ct` 取消时仅退出该等待者的 `await`（抛 `OperationCanceledException`）；仅当最后一个活跃等待者退出/取消时，才取消共享的底层解码/推理任务并移除 `_inflight` 条目。
   - 合并取图入口：`GetOrComputeAsync` 原走 `ThumbnailService.GetThumbnailAsync(file.File, 560)`（`L181`），改为与 [FolderFeatureIndexer.cs:410](../PhotoViewer/Core/AI/FolderFeatureIndexer.cs) 统一的 560 短边、显示朝向 sRGB8 获取契约（统一经 `BitmapLoader.AcquireAnalysisThumbnailAsync` 或抽出共用内部入口，确保缩放/色彩/朝向与 `DinoFeatureExtractor.ExtractAsync` 前置归一完全一致）。
   - 取消污染的 `WriteFeatureAsync` 遵循 A1 写入代际，且持久化成功后才写入 `_memoryCache`（或若先写入内存、写库失败/过期则剔除，严格符合 `AI-03`）。
2. **[PhotoDatabase.cs](../PhotoViewer/Core/Database/PhotoDatabase.cs)**：
   - 移除零调用死方法 `WriteCvGridAsync`（`L273–299`）。
   - 将单图 CV 回写统一并入经 `A1` 代际门控的串行写入路径（可复用或精简为与 `WriteIndexedAsync` 同源的单一串行 SQLite 写闸，写入 `cv_grid`、`cv_grid_spec`、`cv_image_width`、`cv_image_height` 及代表文件基础身份列，`COALESCE` 保留已有 EXIF/rating）。注意该方法在 `standard` 与 `ai` 两版均编译可用。
3. **两版共享特征写入通知与单图 CV 回写闭环**：
   - 在两版共有的类型（如新静态事件总线或 `PhotoDatabase` / `AnalysisPresenter` 同级共有契约，**严禁**依赖仅 AI 版编译的 `FolderFeatureIndexer`）定义特征写入通知事件（可携带受影响指纹或写来源标识）。
   - [FolderFeatureIndexer.cs](../PhotoViewer/Core/AI/FolderFeatureIndexer.cs) 批量写入成功后通过该共有事件发布通知（移除或转发原静态 `FolderFeatureIndexer.FeaturesWritten`），[AnalysisPresenter.cs:126,831](../PhotoViewer/Core/AI/AnalysisPresenter.cs) 两版均改为订阅该共有事件。
   - [AnalysisPresenter.cs](../PhotoViewer/Core/AI/AnalysisPresenter.cs)（`L341–444`）：在「即时计算 CV」开启、`!enhanced`（非雾天增强图）、展示图确认是全分辨率原图（非代理且非顶替预览：核查 `IAnalysisHost` 暴露当前展示图是否为代理/顶替，并复核像素尺寸与原图逻辑尺寸匹配）且可计算 `PhotoFingerprint`（须满足 `IDEN-05` 时间条件）时，CV 网格提取成功后异步经 `PhotoDatabase` 单图 CV 串行写回路径落库；写库完成后发布特征写入事件。
   - **防自触发闪烁**：事件载荷区分触发源/指纹，或 `AnalysisPresenter` 记录当前已就绪并刚完成落库的 `(file, fingerprint)`，收到自身的单图 CV 回写事件时仅刷新关联派生/不重复清屏或触发二次 `Refresh()` 闪烁；批量索引写入仍正常重路由当前图。
   - [ShakeFlagService.cs](../PhotoViewer/Core/AI/ShakeFlagService.cs) 与 [MainViewModel.cs](../PhotoViewer/ViewModels/Main/MainViewModel.cs) / [SimilarityPanelViewModel.cs](../PhotoViewer/ViewModels/Main/File/SimilarityPanelViewModel.cs)：统一由共有特征写入事件触发受影响指纹的抖徽标重判（`ShakeFlagService` 读取 `cv_grid` 更新 `ImageFile.IsShake`），使 Standard 版浏览中触发分析栏原图 CV 提取后缩略图「抖」徽标自动亮起。
   - 核实 [CvDiagnosticPresenter.cs](../PhotoViewer/Core/AI/CvDiagnosticPresenter.cs) 保持完全只读，不产生任何写库调用；Standard 版不增加任何文件夹批量提取入口。

#### 实现红线与避坑
- 严禁将 `FolderFeatureIndexer.cs` 重新加入 Standard 版编译列表（`PhotoViewer.csproj:35` 必须保留排除）。
- 注意 `AnalysisPresenter` 在 `IAnalysisHost` 上目前仅有 `DisplayImage` 与 `EnhancedDisplay`（`IAnalysisHost.cs:9-34`），若不增补只读属性区分代理/顶替（如在 `IAnalysisHost` 增加带默认实现 `bool DisplayIsSubstituteOrProxy => false;` 并在四端宿主/展示适配器接线，或结合 `PhotoLoadSession.IsProxy` / `IsSubstitute`），仅靠尺寸比对可能误把小图代理或与源尺寸偶合的代理放行落库！四端实现 `IAnalysisHost` 处需同步核对并接线：Windows (`WindowsAnalysisPanel`)、Mac (`MacAnalysisPanel`)、iOS (`iOSAnalysisPanel`)、Android (`AndroidAnalysisPanel`) 及 `Tools/CoreContractCheck`。
- `DinoFeatureCache` 单飞等待者管理须保证引用计数无竞态（在锁内递增/递减等待计数并决定是否 cancel 共享 CTS 与移除 `_inflight`）。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 新增断言：
  - **单飞取消隔离**：两个并发等待同一指纹的调用方 `A` 和 `B`，取消 `A` 的 `CancellationToken` 后，`A` 抛出取消异常，而 `B` 正常完成并取得非空特征（`ARCH-09`、`AI-04`）。
  - **Standard 版单图 CV 落库闭环**：在 `standard` 版运行 `AnalysisPresenter`（开启即时 CV）：全分辨率原图回退后写入 `features.db` 的 `cv_grid` 并更新 `ShakeFlagService` / `ImageFile.IsShake`；代理图、顶替预览图、雾天增强图均**不写库**；`CvDiagnosticPresenter` 显式计算**不写库**；同一触发帧不重复触发二次重载（`AI-03`、`AI-06`）。
- 运行 `CoreContractCheck`（`ai` + `standard`）及 Windows 双版编译。

#### 完成标准
- `DinoFeatureCache` 共享单飞取消与 560 输入路径彻底统一；`WriteCvGridAsync` 死方法清除；Standard/AI 两版分析栏原图 CV 回退写库、特征通知与抖徽标闭环跑通，诊断页保持只读。

---

### A3：统一应用活跃闸、退出写盘有界等待与设置功能开放策略

#### 规范依据
- `APP-06`（`Core.Platform` 唯一应用活跃闸、退后台取消预取与批量提取、iOS 申请后台执行时间、退出七步有序回收）
- `CONF-01` / `CONF-02`（`SettingsDocumentCodec` 纯映射不得篡改持久化字段、功能开放策略独立、`StateChanged` 封送）
- `ARCH-09`（B3 订阅方 `IUiDispatcher` 封送、不可取消写盘区间）

#### 改造范围与同步点
1. **统一应用活跃闸（`Core.Platform`）**：
   - 在 `PhotoViewer/Core/Platform/` 新增统一应用活跃闸（如 `ApplicationActivityGate` 或 `AppLifecycleGate`）：维护 `IsActive`、单调递增活跃代际、`CancellationToken`（失活时取消、回前台重建）以及活跃状态变更事件（配合弱引用或显式注销避免内存泄漏）。
   - 移除 [BitmapPrefetcher.cs:207](../PhotoViewer/Core/Image/BitmapPrefetcher.cs) 与 [BatchAnalysisContext.cs:82](../PhotoViewer/Core/Image/BatchAnalysisContext.cs) 各自独立的 `SetApplicationActive(bool)` 静态开关（保留对预取/批量分析的诊断计数契约或迁移至统一闸门），令两者统一订阅 `Core.Platform` 应用活跃闸。
   - **四端宿主与检查点同步接线**：
     - [PhotoViewer.Android/AndroidNativeActivity.cs:122,131](../PhotoViewer.Android/AndroidNativeActivity.cs) & [AndroidNativeShell.cs:66-72](../PhotoViewer.Android/Native/AndroidNativeShell.cs) & [AndroidNativeChecks.Background.cs](../PhotoViewer.Android/Native/AndroidNativeChecks.Background.cs)
     - [PhotoViewer.iOS/Native/iOSNativeShell.cs:438-446](../PhotoViewer.iOS/Native/iOSNativeShell.cs)（同时覆盖 `BitmapPrefetcher` 与 `BatchAnalysisContext`）
     - [PhotoViewer.Windows/Native/WindowsNativeAcceptance.cs:2002,2182-2183](../PhotoViewer.Windows/Native/WindowsNativeAcceptance.cs)
     - 桌面端窗口失焦**不改变**活跃状态（`APP-06`）。
2. **退后台写盘与宿主退出有界等待**：
   - 在共享层建立统一的不可取消写盘区间追踪门面或等待入口（覆盖 `RatingService` 磁盘评分写回、`RatingSyncExecutor` 单文件写入与 `PhotoDatabase` 单次写入的活跃写任务），供宿主退出/退后台等待。
   - 宿主关闭序列（Windows [App.xaml.cs:308](../PhotoViewer.Windows/App.xaml.cs) `OnWindowClosed`、Mac `MacMainWindow`/`MacNativeApplication`、iOS/Android 退出钩子）按 `APP-06` 顺序执行：停受理新请求 → 有界等待不可取消写盘区间（例如设合理上限如 2–3 秒，超时记诊断日志后放行，避免进程永久挂死）→ 释放 `PhotoLoadSession` → 释放 `MainViewModel` 与租约 → `SettingsRepository.FlushAsync()` 与视图状态落盘 → `DecodeScheduler.Shutdown()` → 释放缓冲池与 `MemoryGovernor`。
   - **iOS 退后台**：在 [iOSNativeShell.cs](../PhotoViewer.iOS/Native/iOSNativeShell.cs) `DidEnterBackground` 中通过 `UIApplication.SharedApplication.BeginBackgroundTask` 申请后台执行时间，待不可取消写盘区间完成或到期回调时成对调用 `EndBackgroundTask`（本机仅做静态源码对齐，标注真机补验）。
3. **设置功能开放策略解耦（`CONF-01`）**：
   - 移除 [SettingsDocumentCodec.cs:167](../PhotoViewer/Core/Settings/SettingsDocumentCodec.cs) 中的硬编码 `EnableRatingDatabase = false,`；恢复忠实反序列化 `document.EnableRatingDatabase ?? defaults.EnableRatingDatabase`，使磁盘上既有的 `EnableRatingDatabase` 与 `RatingDatabaseWriteMode` 能够完整无损往返（`Serialize` 与 `Deserialize` 对称）。
   - 在 Core 层（如 `FeatureExposurePolicy` / `SettingsFeatureGate`）建立独立的功能开放策略入口（当前版本 `IsRatingDatabaseExposed = false`），由该策略控制：
     - 写入分支与读取查询门控：当前版本未开放时，`MainViewModel` / `PhotoGroup` / `SettingsViewModel` 按未开放策略走纯文件分支，不触发 `library.db` 读写；未来 PTP 版本开放时只需翻转此策略常量，无需再动编解码器。
     - 核查 [RatingDatabaseIntegrationChecks.cs](../Tools/CoreContractCheck/RatingDatabaseIntegrationChecks.cs) 等现有测试对 `EnableRatingDatabase` 的预期，确保测试显式覆盖「设置文档忠实往返」与「功能开放策略屏蔽」。
4. **`SettingsRepository.StateChanged` 线程封送核查（`CONF-02`、`ARCH-09`）**：
   - 全仓检索 `StateChanged` 所有订阅方（如 `SettingsViewModel` 等 B3 类），核查其在 `StateChanged` 回调中触及可绑定属性或 UI 状态时是否全部经 `UiDispatcher` / `IUiDispatcher` 封送回 UI 线程；修正缺失封送的订阅方。

#### 实现红线与避坑
- 切勿把 `RatingDatabaseIntegrationChecks` 中通过构造内存 `AppSettings` 测试星级库逻辑的路径误伤；开放策略应明确区分「产品运行入口策略」与「底层库/设置持久化模型忠实往返」。
- 退出等待必须**有界**（带超时 `CancellationToken` / `Task.WhenAny`），绝不能在主线程无界 `.Wait()` 导致死锁或关不掉窗口。
- iOS `BeginBackgroundTask` 到期处理回调中必须调用 `EndBackgroundTask` 并把 task id 重置为 `UIBackgroundTaskInvalid`（线程安全）。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 新增断言：
  - **活跃闸统一性**：通过 `Core.Platform` 活跃闸置 `false` 时，验证 `BitmapPrefetcher` 与 `BatchAnalysisContext` 同步失活并取消旧代际令牌；回前台后预取以新代际恢复、批量分析不隐式重启。
  - **写盘有界等待**：模拟一个耗时未超时的不可取消写盘任务和一个永久卡死的写盘任务，分别验证退出等待正常等完前者、且在超时上限内放行后者。
  - **设置往返保真**：JSON 文档中 `"enableRatingDatabase": true` 经过 `SettingsDocumentCodec.Deserialize` 与 `Serialize` 后保持 `true` 不被篡改（`CONF-01`），同时当前运行时开放策略返回关闭。
  - **B3 线程封送**：在非 UI 线程触发 `SettingsRepository.StateChanged`，验证 `SettingsViewModel` 经 `IUiDispatcher` 封送后更新可绑定属性。
- 运行：`CoreContractCheck`（`ai` + `standard`）、`SettingsDefaultsCheck`、Windows 双版构建。

#### 完成标准
- 双活跃闸完全收敛至 `Core.Platform` 且四端/测试全对齐；退出写盘有界等待就绪；`SettingsDocumentCodec.cs:167` 硬编码篡改已移除；`StateChanged` 订阅方无跨线程越权。

---

### A4：准入异常统一与解码管线语义修补

#### 规范依据
- `MEM-03`（准入拒绝统一为 `MemoryAdmissionException`，禁止自抛 `OutOfMemoryException`）
- `DEC-04`（禁止保留不参与解码或着色决策的孤立全局编码开关）
- `DEC-05` / `ARCH-07`（禁止进程级可变「最后错误」静态字段跨请求/跨线程传递失败原因）
- `DEC-07`（`ThumbnailService` 向底层解码器传递目标尺寸必须与解码器参数语义一致）

#### 改造范围与同步点
1. **统一准入异常 `MemoryAdmissionException`（`MEM-03`）**：
   - 在 [PhotoViewer/Core/Memory/](../PhotoViewer/Core/Memory/) 新增 `MemoryAdmissionException : Exception`，并将现有的 [AnalysisMemoryException.cs](../PhotoViewer/Core/Memory/AnalysisMemoryException.cs) 合并收敛为 `MemoryAdmissionException`（同步替换全仓 `AnalysisMemoryException` 引用）。
   - [FastHeifDecoder.cs:429,443](../PhotoViewer/Core/Image/Heif/FastHeifDecoder.cs)：将预算不足抛出的 `OutOfMemoryException` 替换为 `MemoryAdmissionException`（更新注释及调用方 catch 分支，确保不误落入 libheif 回落，也不吞真实系统 OOM）。
   - 核查 [MemoryAdmissionChecks.cs](../Tools/CoreContractCheck/MemoryAdmissionChecks.cs) 及 `BitmapLoader` / `FolderFeatureIndexer` 中对 `AnalysisMemoryException` / `OutOfMemoryException` 的捕获逻辑并同步更新。
2. **移除孤立开关 `BitmapLoader.IgnoreAlpha`（`DEC-04`）**：
   - 清理 [BitmapLoader.cs](../PhotoViewer/Core/Image/BitmapLoader.cs)（`L71, 85, 96, 200, 393, 1255, 1344`）中的 `IgnoreAlpha` 静态属性及无实际效用的 `Rgb24`/`Bgra32` 分支。
   - 清理 [SettingsViewModel.BitmapCache.cs:137-138, 344](../PhotoViewer/ViewModels/Settings/SettingsViewModel.BitmapCache.cs) 中对 `BitmapLoader.IgnoreAlpha` 的订阅与无效桥接（若 `AppSettings` / 设置页另有保留需核对：仅移除对生产解码无效果的 `BitmapLoader.IgnoreAlpha` 静态开关及其无效绑定，不改用户可见设置 UI；若 `SettingsViewModel.BitmapCache.cs` 的 `IgnoreAlpha` 属无 UI 残留属性一并清理）。
3. **修正 `ThumbnailService.cs:374` 尺寸语义（`DEC-07`）**：
   - [ThumbnailService.cs:374](../PhotoViewer/Core/Image/ThumbnailService.cs) 当前将目标**短边** `target` 直接传给按**长边**口径解码的 `HeifLoader.DecodeAsync(file, target)`。
   - 修正方案：先获取或探测容器宽高比（优先复用同一 `OpenMetadataReadAsync` 阶段已解析的 `HeifContainer` / `ispe` 尺寸或 `Exif` 宽高，缺失时再按合理比例或显式口径换算），将**短边目标 `targetShortSide`** 精确换算为对应的**长边上限**后传入 `HeifLoader.DecodeAsync`，确保宽幅/竖幅 HEIF 缩略图不被按长边 `120` 缩得过小。
4. **移除 `HeifLoader.LastDecodeError` 进程级静态字段（`DEC-05`、`ARCH-07`）**：
   - 改造 `IHeifDecoder` 与 `HeifLoader`（[HeifLoader.cs:9-46](../PhotoViewer/Core/Image/HeifLoader.cs)）返回/传递契约（例如引入不可变结果结构 `HeifDecodeResult(DecodedImage? Image, string? FailureReason)` 或 `DecodeWithDiagnosticsAsync`），彻底删除 `HeifLoader.LastDecodeError` 与 `SetLastDecodeError`。
   - **全仓同步更新全部调用方**：
     - [PhotoViewer.Heif/LibHeifColorDecoder.cs](../PhotoViewer.Heif/LibHeifColorDecoder.cs)（`L47, 68, 98, 106, 119, 134, 152, 206`）
     - [PhotoViewer.Windows/Core/LibHeifDecoder.cs](../PhotoViewer.Windows/Core/LibHeifDecoder.cs) & [WindowsPresentationDecoder.cs](../PhotoViewer.Windows/Core/WindowsPresentationDecoder.cs) & [WindowsColorAcceptance.cs](../PhotoViewer.Windows/Native/WindowsColorAcceptance.cs) & [WindowsPerfProbe.cs](../PhotoViewer.Windows/Native/WindowsPerfProbe.cs)
     - [PhotoViewer.Android/Core/AndroidLibHeifDecoder.cs](../PhotoViewer.Android/Core/AndroidLibHeifDecoder.cs) & [AndroidPresentationDecoder.cs](../PhotoViewer.Android/Core/AndroidPresentationDecoder.cs) & [AndroidNativeChecks.Color.cs](../PhotoViewer.Android/Native/AndroidNativeChecks.Color.cs)
     - [PhotoViewer.Mac/Core/MacHeifDecoder.cs](../PhotoViewer.Mac/Core/MacHeifDecoder.cs) & [PhotoViewer.iOS/Core/iOSHeifDecoder.cs](../PhotoViewer.iOS/Core/iOSHeifDecoder.cs)（若实现 `IHeifDecoder`）
     - [Tools/HeifFastDecodeTest/E2E.cs](../Tools/HeifFastDecodeTest/E2E.cs)（`L119, 308, 313, 483, 496, 500, 794, 1041`）
   - 同步排查 `RawLoader.LastDecodeError`（[RawLoader.cs:37-39](../PhotoViewer/Core/Image/RawLoader.cs)、`MacRawDecoder.cs`、`iOSRawDecoder.cs`）是否一并按同模式改为结果对象（若顺带收敛，需全端静态对齐并在交接清单登记）。

#### 实现红线与避坑
- **绝不允许**在移除 `FastHeifDecoder` 的 `OutOfMemoryException` 时破坏“预算拒绝不回落 libheif”契约——所有上层回退判断必须显式识别 `MemoryAdmissionException` 并放行（不吃掉不回退）。
- 并发解码两张不同 HEIF（一张正常、一张 PQ/HLG HDR 拒绝）时，各自结果对象携带独立错误原因，绝不串线污染。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 的 `MemoryAdmissionChecks` 验证 `FastHeifDecoder` / 分析路径预算拒绝均抛出 `MemoryAdmissionException`。
- 在 `Tools/CoreContractCheck` 或 `Tools/HeifFastDecodeTest` 新增断言：
  - 验证宽幅 HEIF（如 3:2 或 16:9）经 `ThumbnailService` 回退 `HeifLoader` 时传入的长边目标按比例换算，输出短边满足 `≥ targetShortSide`（不按长边 `120` 缩死）。
  - 验证多线程并发解码「成功 HEIF + HDR 拒绝 HEIF」时，各自失败原因通过结果对象准确返回且互不覆盖（`ARCH-07`）。
- 运行：`CoreContractCheck`（`ai` + `standard`）、`HeifFastDecodeTest`（`selftest` / `e2e` / `smoke` / `read`）、`ColorTestTool`、`ColorEngineLutCheck`、Windows 双版构建与 `Check Windows Native` / `Check Windows Color`。

#### 完成标准
- Phase A 全部 P0 止血项落地，双版 `CoreContractCheck`、`HeifFastDecodeTest`、色彩工具与 Windows 原生检查全绿。**暂停向用户汇报 Phase A 完整成果与待补验清单，获批后进入 Phase B。**

---

## 4. Phase B — 机检门禁先行、破除 `Core → ViewModels` 与数据根归位（`B0–B3`）

### B0：在 `Tools/CoreContractCheck` 建立 `ARCH-01` 编译产物命名空间依赖门禁

#### 规范依据
- `ARCH-01`（单向无环分层依赖：`B(n)` 只可引用 `B(0..n-1)` 与同层命名空间；同层无环；禁止根 `PhotoViewer.Core` 承载类型）
- [Design/backend/README.md §4](../Design/backend/README.md#4-抽象层级与参数真源)（`Tools/CoreContractCheck` 断言代码常量与规范参数一致）

#### 改造范围与同步点
1. **在 [Tools/CoreContractCheck/](../Tools/CoreContractCheck/CoreContractCheck.csproj) 新增 `ArchitectureDependencyChecks.cs`**：
   - 基于 `System.Reflection.Metadata`（或 `MetadataLoadContext` + `PEReader`）直接解析编译产物 `PhotoViewer.dll` 的全量类型引用（涵盖：基类 `BaseType`、实现接口 `InterfaceImplementation`、字段类型、方法参数/返回/泛型约束签名、属性/事件签名、自定义特性以及方法体 IL 指令中引用的 `TypeReference` / `MemberReference` / `MethodSpecification`）。
   - **全命名空间登记表**：内建与 [00-architecture.md §1](../Design/backend/00-architecture.md#1-b0b4-分层与命名空间归属) 完全一致的命名空间 → 层级（`B0`–`B3`）映射；遇到未登记的新命名空间或直接落入根 `PhotoViewer.Core` 的类型，**立即 FAIL**（基线现存 `Core/Exif` 占用 `PhotoViewer.Core` 作为显式白名单项先登记，待 `B2` 清除）。
   - **跨层与同层成环校验**：
     - 跨层引用若出现 `B(from) < B(to)`，判定违规；
     - 构建同层命名空间有向依赖图执行 Tarjan / DFS 环检测，发现强连通分量/环判定违规。
   - **棘轮白名单（Ratchet Allowlist）**：
     - 将基线 `b1560da` 尚未迁移的历史违规（`Core → ViewModels`、`Core/Exif` 根命名空间、`ImageFile/PhotoGroupMap`、`Core/Database/Settings` 环、`Core/Color ↔ Core/Image`、`Core/Memory ↔ Core/Image`、`Core/Database ↔ Core/Identity`、`Core/Image ↔ Core/AI`、`Core.Storage` 本地 I/O 等）以 `(SourceNamespace, TargetNamespace)` 或精确类型对显式登记在白名单中。
     - **双刃棘轮规则**：实际扫描发现**未登记的新违规** → **FAIL**；白名单中**已消除的旧违规未同步从白名单删除** → **同样判定 FAIL**（强制白名单只缩不扩、随重构实时归零）。
2. **补充 `Design/backend/` 跨端契约参数断言**：
   - 在 `CoreContractCheck` 中核对并补充 `Design/backend/` 关键常量与代码中常量的逐项一致断言：
     - `MEM-01`：迟滞进入阈值 `20% / 12% / 6%`、退出余量 `+5%`、恢复观察期 `5s`、探测间隔 `2s`；
     - `MEM-03`：在途准入上限 `50% / 35% / 20% / 10%`；
     - `MEM-04`：最低有效容量 `256 MB`、移动端张数上限 `400`；
     - `STOR-03`：四档 `StorageProfile` 并发、预取上限、探活间隔与修订容差（`0s / 2s / 2s / 0s`）；
     - `AI-04` / `AI-05`：DINO 短边 `560`、指纹缓存容量 `32` 项；
     - `CACHE-08`：GPU 最近纹理覆盖 `±3` 核心窗口（`7` 份）。

#### 实现红线与避坑
- **绝不能**仅用源码文本 `using` 扫描代替 IL/元数据扫描：`global using`、`ImplicitUsings`、同命名空间直接访问和泛型实参只有扫描编译产物元数据才能零漏网捕获。
- 必须确保 `CoreContractCheck` 在 `PhotoViewerEdition=ai` 与 `PhotoViewerEdition=standard` 两版下**各自**通过门禁检查（注意两版参与编译的源文件集不同，白名单判定需兼容或按版别精准校验，避免 Standard 版因为排除 `Core/AI` 部分文件而误触发「白名单未删」假失败）。
- 注意编译器生成的匿名类型/状态机类型（`<...>d__`）需归属到其声明/外层真实命名空间，避免把状态机字段漏检或误报为无命名空间类型。
- 注意 `PhotoViewer/StressFlipDriver.cs` 当前位于根命名空间 `PhotoViewer` 且引用 `ViewModels.Main` 与 `Core.*`：`B0` 阶段将其登记为压测隔离前白名单项，待 `D1` 从 Release 发行程序集剥离（在 `DEBUG`/`PHOTOVIEWER_BENCHMARK` 构型下按 `APP-07` 显式归类为非发行压测夹具）。

#### 验证与新增断言
- 故意在测试分支（不提交）验证一次负向场景或用内建单元测试验证：若存在未登记命名空间、新增逆向依赖或已修复条目仍留在白名单时，校验器明确报出源类型 → 目标类型并退出非零。
- 实跑 `CoreContractCheck`（`ai` + `standard`），确认基线白名单精确匹配现存违规且契约参数全通过。

#### 完成标准
- `ARCH-01` 编译产物依赖检查与契约参数断言在 `CoreContractCheck` 双版生效并构成硬门禁，白名单与基线违规一一对应。

---

### B1：破除全部 4 处 `Core → ViewModels` 逆向依赖

#### 规范依据
- `ARCH-01`（Core 层零引用 `ViewModels`）
- `APP-01`（`OpenRequestChannel` 归属 `ViewModels.Hosting`）
- `CONF-03`（`NativeWindowPresenter`、`NativeSettingsPresenter`、`NativeSettingsSession` 归属 `ViewModels.Hosting`）
- `CACHE-06`（`BitmapPrefetcher` 经窄只读端口消费列表、游标与设置，经回调端口触发分析预热）

#### 改造范围与同步点
1. **宿主端口上移至 B3 `PhotoViewer.ViewModels.Hosting`**：
   - 将以下 4 个文件从 `Core/` 迁入 `PhotoViewer/ViewModels/Hosting/` 并改为 `namespace PhotoViewer.ViewModels.Hosting;`：
     - [NativeWindowPresenter.cs](../PhotoViewer/Core/Platform/NativeWindowPresenter.cs) → `ViewModels/Hosting/NativeWindowPresenter.cs`
     - [NativeSettingsPresenter.cs](../PhotoViewer/Core/Settings/NativeSettingsPresenter.cs) → `ViewModels/Hosting/NativeSettingsPresenter.cs`
     - [NativeSettingsSession.cs](../PhotoViewer/Core/Settings/NativeSettingsSession.cs) → `ViewModels/Hosting/NativeSettingsSession.cs`
     - [OpenRequestChannel.cs](../PhotoViewer/Core/Platform/OpenRequestChannel.cs) → `ViewModels/Hosting/OpenRequestChannel.cs`（保持按 `ARCH-01 §1` 与 `APP-01` 位于 `ViewModels.Hosting`）
   - 全仓同步更新所有 `using` 与调用点：
     - `PhotoViewer/ViewModels/`（`MainViewModel`、`SettingsViewModel`、`ToolsViewModel`、`OpenCoordinator` 等）
     - `PhotoViewer.Windows/`（`App.xaml.cs`、`WindowsNativeApplication.cs`、`WindowsNativeSettingsPresenter.cs`、`WindowsNativeToolsPresenter.cs` 等）
     - `PhotoViewer.Mac/`（`MacNativeApplication.cs`、`MacOpenPaths.cs`、`MacNativeSettingsPresenter.cs` 等）
     - `PhotoViewer.iOS/`（`iOSNativeShell.cs`、`iOSExternalOpenBridge.cs`、`iOSNativeSettingsPresenter.cs` 等）
     - `PhotoViewer.Android/`（`AndroidNativeShell.cs`、`AndroidNativeWindowPresenter.cs`、`AndroidNativeSettingsPresenter.cs` 等）
     - `Tools/`（`CoreContractCheck`、`SettingsDefaultsCheck` 等）
2. **解耦 [BitmapPrefetcher.cs](../PhotoViewer/Core/Image/BitmapPrefetcher.cs)**（`L10–13, L32–34, L164–185`）：
   - 在 `PhotoViewer.Core.Image` 定义窄只读端口与回调契约（例如 `IPrefetchBrowseSource` / `IPrefetchSettingsSource` 与分析预热回调 `Action<ImageFile, DecodedImage, CancellationToken>` 或窄接口 `IPrefetchAnalysisPrewarmer`）：
     - 列表与游标只读端口提供：当前照片、可见列表快照、忙碌状态、方向/变化通知；
     - 设置端口提供：`NativePreloadParallelism`、前后预载份数、`VisibleCenterPreloadCount`、`VisibleCenterDelayMs` 及变化事件；
     - 彻底移除 `using PhotoViewer.ViewModels.*` 与 `using PhotoViewer.Core.AI`（同时一并切断 `Core/Image → ViewModels` 与 `Core/Image → Core/AI` 的单侧）。
   - 在 B3 `MainViewModel` / 组合根提供上述端口适配器并注入 `BitmapPrefetcher`。
3. **收缩 B0 棘轮白名单**：
   - 从 `ArchitectureDependencyChecks` 白名单中移除全部 `Core → ViewModels` 条目（及 `BitmapPrefetcher → Core.AI` 条目）。

#### 实现红线与避坑
- 注意 `BitmapPrefetcher` 的弱引用活跃实例登记、P0 优先投递到 UI 队列的时序（`CACHE-06`）、`AlongsideDepth` 以及 `StorageProfile` 并发收口语义必须 100% 保持原样。
- 迁入 `ViewModels.Hosting` 后，检查 `PhotoViewer/Core/Platform/AGENTS.md`、`PhotoViewer/Core/Settings/AGENTS.md`、`PhotoViewer/Core/Image/AGENTS.md` 中的类型路径是否留到 D3 统一更新（或在 B1 不引入临时注释）。

#### 验证与新增断言
- 更新 `Tools/CoreContractCheck/PrefetchHarness.cs`、`OpenRequestChannelChecks.cs` 等适配新命名空间与窄端口构造函数。
- 运行 `CoreContractCheck`（`ai` + `standard`）：验证 `B0` 门禁中 **0 条 `Core → ViewModels` 白名单** 全部清零且通过；运行 `SettingsDefaultsCheck` 与 Windows 双版编译。

#### 完成标准
- 共享层 `PhotoViewer.Core.*` 对 `PhotoViewer.ViewModels.*` 实现零引用；四端及 `Tools/` 编译/静态源码对齐完成；B0 门禁 `Core → ViewModels` 违规归零。

---

### B2：`Core/Exif` 命名空间归位 + 解除 VM 越权停机 + 星级索引与策略快照修复

#### 规范依据
- `ARCH-01` / `ARCH-04`（目录与命名空间一一对应：`PhotoViewer.Core.Exif`）
- `ARCH-03`（工作区级 VM 不得调用进程级 `DecodeScheduler.Shutdown()`）
- `EXIF-04`（评分事务执行时实时读取当前生效写入策略，禁止构造期快照滞后）
- `EXIF-05`（`RatingSidecarIndex` 单条目增删/失效、写后失效扇出、后台扫描写回前校验索引/会话版本）

#### 改造范围与同步点
1. **`Core/Exif` 29 个文件命名空间归位**：
   - 将 [PhotoViewer/Core/Exif/](../PhotoViewer/Core/Exif/) 下全部 29 个声明 `namespace PhotoViewer.Core;` 的文件（含 `Sony/` 下 4 个文件：`SonyMakernoteParser.cs`、`SonyCipherTags.cs`、`SonyCipherTags.Generated.cs`、`SonyAttitudeDecoder.cs`）统一改为 `namespace PhotoViewer.Core.Exif;`（与仅有的 `ExifDisplayConverters.cs` 一致；注：`Exif*.Generated.cs` 若由 `Tools/generate-exiftool-tags.py`、`Tools/generate-chinese-template.py` 生成，**须同步更新生成脚本模板**再重跑生成，避免下次生成还原成 `PhotoViewer.Core`）。
   - 全仓补齐 `using PhotoViewer.Core.Exif;`（`PhotoViewer/`、四端头工程、`PhotoViewer.Shared`、`Tools/`）。
   - **同步更新 B0 棘轮白名单**：取消根 `PhotoViewer.Core` 豁免条目，同时将因命名空间归位而显式暴露的真实依赖（如 B1 `Core.Exif` 对 B2 `Core.Image` 的引用等）准确登记进 B0 白名单，待 C1 彻底断环清除。
2. **解除 `ThumbnailListViewModel` 越权停机（`ARCH-03`）**：
   - [ThumbnailListViewModel.cs:560–563](../PhotoViewer/ViewModels/Main/File/ThumbnailListViewModel.cs)：移除 `StopThumbnailLoading()` 对 `DecodeScheduler.Shutdown()` 的调用。
   - 改为取消并重置本列表会话私有的 `CancellationTokenSource`，并调用 `DecodeScheduler` 新增的**按列表/缩略图键前缀清理排队项**方法（如 `PruneQueued(key => key.StartsWith(..., StringComparison.Ordinal), DecodePriority.P1_Thumbnail)`），只回收自身未开跑任务，绝不关停共享后台 worker 线程。
3. **修复 `RatingSidecarIndex` 与星级写入策略快照（`EXIF-04` / `EXIF-05`）**：
   - [RatingSourceReader.cs:34](../PhotoViewer/Core/Exif/RatingSourceReader.cs)（`RatingSidecarIndex`）：从只增不改的静态快照升级为线程安全的并发映射或带版本号索引，新增按目录/文件名或 `StorageItemId` 的单条目更新与失效方法（如 `Register(IFileRef)`、`Remove(...)`、`Invalidate(...)`）及单调 `Version`。
   - **写后失效扇出（`EXIF-05`）**：主屏 `RatingService` 写入成功、星级同步单文件写入成功（含新建 `.xmp`）以及显式刷新/打开后，同步更新/失效 `RatingSidecarIndex` 对应条目、`SessionMetadataCache` 条目及 `IoMetadataCacheDatabase.InvalidateStorageAsync`。
   - **后台首读版本校验**：[FolderLoadSession.cs](../PhotoViewer/ViewModels/Main/FolderLoadSession.cs)（`L281` 附近后台元数据首读）在读取前记录索引/会话版本，写回 `ImageFile` 来源前核对版本；若已过期则丢弃并重新枚举实际来源，防止用旧快照覆盖新建 sidecar 后的状态。
   - **消除 `PhotoGroup` 策略快照滞后（`EXIF-04`）**：[PhotoGroupMap.cs:25-35, 52-55](../PhotoViewer/Core/Image/PhotoGroupMap.cs) 与 [MainViewModel.cs:762-764](../PhotoViewer/ViewModels/Main/MainViewModel.cs)——`PhotoGroup` 不再构造期固化 `EnableRatingDatabase` 与 `RatingDatabaseWriteMode` 静态值（或改为按需读取注入/当前生效策略源，同时受 `A3` 的功能开放策略门控），确保 `MainViewModel.SetRatingAsync` 与 `PhotoGroup` 属性永远读到事务执行时刻的最新生效策略。

#### 实现红线与避坑
- 改 `ExifToolTags.Generated.cs` / `ExifChinese.Generated.cs` 时务必检查对应 Python 生成器，否则代码与工具生成模板漂移。
- `DecodeScheduler.PruneQueued` 当前默认 `minPriority = P2_Prefetch`，为缩略图会话取消排队项时须允许传 `P1_Thumbnail`，且只移除**未开跑排队项**，已在跑的项通过会话 CTS 协作取消。
- 切忌在 B2 阶段把 `RatingService` 强行搬迁到 `Core.Rating`（留待 C1 与 `ImageFile`/`PhotoGroupMap` 协同断环），保持每步里程碑边界清晰。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 新增断言：
  - 调用 `ThumbnailListViewModel.StopThumbnailLoading()` 后，向 `DecodeScheduler` 新提交任务仍能正常调度完成（调度器未被关闭，`ARCH-03`）。
  - 模拟 `FolderLoadSession` 后台元数据首读期间并发新增 `.xmp` sidecar 并触发失效扇出：验证旧版本后台任务不覆盖新来源，`RatingSidecarIndex` 准确反映新增 sidecar（`EXIF-05`）。
  - 模拟切换 `RatingDatabaseWriteMode`（不重建 `PhotoGroup`）：验证立即读取/写入时执行最新策略，不受构造期旧快照滞后影响（`EXIF-04`）。
- 运行 `CoreContractCheck`（`ai` + `standard`）及 Windows 双版编译。

#### 完成标准
- `PhotoViewer.Core` 根命名空间在共享 Core 中彻底清零；`DecodeScheduler.Shutdown()` 仅归属宿主退出流程；`RatingSidecarIndex` 竞态与 `PhotoGroup` 策略快照滞后问题根除。

---

### B3：按版别独立数据根原语 + `PhotoFingerprint` 归位 B0

#### 规范依据
- `ARCH-06`（同机双版数据根完全隔离，禁止跨版读取/访问另一产品目录）
- `ARCH-08`（`Core.Platform` 数据根原语按产品键派生、固定子目录布局、支持启动期注入覆盖根）
- `EDITION-06` / `EDITION-08`（内部产品键 `photoviewer.standard` / `photoviewer.ai`、桌面独立目录与独立偏好域、移动沙盒隔离）
- `IDEN-05`（`PhotoFingerprint` 归位 B0、输入口径严格定死）

#### 改造范围与同步点
1. **在 `Core.Platform` 建立统一应用数据根原语（`AppDataRoot`）**：
   - 取代 [SettingsPathHelper.cs](../PhotoViewer/Core/Settings/SettingsPathHelper.cs)（保留/删除其硬编码 `"PhotoViewer"` 逻辑，B1 `Core.Database` 与 `Core.Memory` 不再依赖 `Core.Settings`）。
   - **已拍板数据根目录规则（严格硬约束，禁止偏离）**：
     - **桌面端（Windows / macOS）**：按显示名/产品键派生独立目录——
       - **Standard 版**（`photoviewer.standard`）：`PhotoViewer`（Windows 为 `%LocalApplicationData%\PhotoViewer`，macOS 为 `~/Library/Application Support/PhotoViewer`）——与既有标准版一致，零迁移；
       - **AI 版**（`photoviewer.ai`）：`PhotoViewer AI`（Windows 为 `%LocalApplicationData%\PhotoViewer AI`，与 Windows 显示名/产品键派生目录一致；macOS 为 `~/Library/Application Support/PhotoViewer AI`）。
     - **移动端（iOS / Android）**：应用沙盒已按 Bundle ID / ApplicationId（`cc.xiaojh.PhotoViewer` / `cc.xiaojh.PhotoViewer.AI`）天然隔离；用户数据保留沙盒内 `PhotoViewer` 根（`Documents/PhotoViewer/` / `files/PhotoViewer/`），验收与压测写入该根下的隔离覆盖根，日志统一落在覆盖根 `logs/`（压测为 `acceptance/stress/logs/`）。
     - **旧共享目录边界（`ARCH-06`）**：桌面 AI 版**严禁**在运行时跨目录读取、探测或自动迁移 Standard 的 `PhotoViewer/` 数据根（完全干净隔离；历史数据搬迁属于发布外部运维任务，不在应用内执行）。
   - **覆盖根注入**：支持宿主启动第 1 段（`APP-04`）通过 `AppDataRoot.Initialize(...)` 显式注入产品键与可选覆盖根目录（验收、压测、`CoreContractCheck` 必须注入隔离临时根）；运行中不可变更。
   - **固定子目录布局（`ARCH-08`）**：统一导出设置文件（`settings.json`）、视图状态路径、`library.db`、`features.db`、`io_cache.db`、日志目录（`logs/`，将 `MemoryGovernor` 的 `memory-events.jsonl` 迁入私有日志目录）、可重建缓存目录（`cache/`，供 `MaterializedFileCache` 等使用）。
   - **不可写降级**：数据根目录创建或写探针不可写时按 `UserFacingException` 上报并进入只读模式，**严禁**回退到另一产品目录或公共目录。
2. **三库、设置与内存日志路径统一切换**：
   - [PhotoLibraryDatabase.cs:1249-1255](../PhotoViewer/Core/Database/PhotoLibraryDatabase.cs)、[PhotoDatabase.cs:548-554](../PhotoViewer/Core/Database/PhotoDatabase.cs)、[IoMetadataCacheDatabase.cs:244-250](../PhotoViewer/Core/Database/IoMetadataCacheDatabase.cs)、[MemoryGovernor.cs:127-128](../PhotoViewer/Core/Memory/MemoryGovernor.cs) 与 `FileSettingsStore` 全部改从 `Core.Platform` 数据根原语取路径（解除 `Core.Database` / `Core.Memory` 对 `Core.Settings` 的依赖）。
   - 同步核查四端启动段注入覆盖根与偏好域（Windows `WindowsNativeApplication`、`WindowsProductInfo`；Mac `MacNativeApplication`、`AppleSettingsStore`、`AppleViewStateStore`；iOS `iOSNativeShell`；Android `AndroidNativeShell`；`Tools/CoreContractCheck/Program.cs`、`Tools/SettingsDefaultsCheck`）。
3. **`PhotoFingerprint` 归位 B0 `Core.Identity` 与 `IDEN-05` 口径核对**：
   - 将 [PhotoFingerprint.cs](../PhotoViewer/Core/Database/PhotoFingerprint.cs) 迁入 `PhotoViewer/Core/Identity/PhotoFingerprint.cs`（`namespace PhotoViewer.Core.Identity;`），打破 `Core.Database ↔ Core.Identity` 双向环。
   - 将依赖 B1 `ExifData` 的 `BuildInput(string filename, ExifData? exif, DateTime? fallbackTime = null)` 工厂重载迁出至 `Core.Exif`（如 `ExifFingerprintExtensions` / `ExifFingerprintFactory`），确保 B0 `Core.Identity` 零向上引用 `Core.Exif`。
   - **核对并修补 `IDEN-05` 口径**（对照 `PhotoFingerprint.cs:66-77, 100-108` 现行偏差）：
     - 区分「EXIF 墙钟（`Unspecified` 原值格式化，绝不做 `.ToUniversalTime()` 时区换算）」与「文件修改时间回退（先转为 UTC 再格式化）」；
     - 两者皆无时明确判定为**不可计算指纹**（返回 `null` / `TryBuildInput` 返回 `false`），**不得**以空时间字符串计算伪指纹写入 `features.db`。
4. **收缩 B0 棘轮白名单**：
   - 从 `ArchitectureDependencyChecks` 移除 `Core.Database → Core.Settings`、`Core.Memory → Core.Settings` 与 `Core.Database ↔ Core.Identity` 白名单条目。

#### 实现红线与避坑
- 切勿在 `AppDataRoot` 中使用 `OperatingSystem.Is*()` 分散写业务规则——桌面端产品目录名（`PhotoViewer` vs `PhotoViewer AI`）与移动端沙盒目录名由四端宿主第 1 段注入或按 `Core.Platform` 登记的统一路径布局接口装配，遵循 `ARCH-02`。
- 核实 `PhotoDatabase` 迁移旧 `photos.db → features.db` 逻辑（`PhotoDatabase.cs:557+`）只在同一数据根目录内部探测，绝不跨版扫描目录。
- `PhotoFingerprint` 口径核对时，确认现有样本（`PhotoDatabase` / `CoreContractCheck`）在 `DateTimeOriginal` 为 `DateTimeKind.Unspecified` 时保持字节完全一致（仍是 `v1\0`），只在 `Kind == Local` 或双缺时间时纠正旧 bug。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 新增断言：
  - **数据根隔离**：`photoviewer.standard` 与 `photoviewer.ai` 在桌面口径下解析出独立根目录（`PhotoViewer` vs `PhotoViewer AI`），且两套路径下的三库与 `memory-events.jsonl` 互不重叠；覆盖根注入生效。
  - **`IDEN-05` 指纹口径**：
    1. 同一 EXIF 拍摄时间（哪怕构造为 `Unspecified` 与不同本地时区环境）输出同一指纹，不发生时区偏移；
    2. 缺 EXIF 时间但有 `ModifiedDate` 时按 UTC 格式化；
    3. 两者皆无时拒绝生成指纹，不写入 `features.db`。
- 运行 `CoreContractCheck`（`ai` + `standard`）、`SettingsDefaultsCheck` 及 Windows 双版构建与冒烟。

#### 完成标准
- 双版数据根在架构与路径层彻底隔离；`SettingsPathHelper` 退出历史舞台；`PhotoFingerprint` 归位 B0 且满足 `IDEN-05`；B0 门禁中数据库/内存/身份相关白名单全部清零。**暂停向用户汇报 Phase B 完整成果与待补验清单，获批后进入 Phase C。**

---

## 5. Phase C — 彻底断环、拆解三大上帝类与结构化日志（`C1–C4`）

### C1：按 `ARCH-01` 归属表重组命名空间并补齐 4 处隐性断环

#### 规范依据
- `ARCH-01`（B0–B3 完整归属表落地、消除同层环与跨层环）
- `ARCH-04`（物理目录与命名空间严格一致）
- `DEC-01`（`DecodedImage` 经构造注入的归还契约返还池化缓冲）

#### 改造范围与同步点（严格按断环前置顺序执行）
1. **步骤 1 — `Core.Imaging`（B0）落位与 `DecodedImage` 解耦**：
   - 将纯像素载体与纯几何类型迁入 `PhotoViewer/Core/Imaging/`（`namespace PhotoViewer.Core.Imaging;`）：
     - `DecodedImage`（含 `PixelEncoding`）、`ImageSizeClass`、`ImageOrientationInfo`、`ImageOrientationMapping`、`ProxyFitBox`、`ZoomPresets`、`DecodeSizeHint`、`JpegDimensionReader`、`HeifOrientationReader`。
   - 将 `ImageColorSpace` 明确放在 B0 `Core.Imaging`（使 `DecodedImage` 无需向下或反向引用 B1 `Core.Color`；`ColorEngine`、`JpegColorMetadata` 留在 B1 `Core.Color` 向下消费 `Core.Imaging`）。
   - **切断 `DecodedImage → ImageBufferPool` 静态依赖（`DEC-01`）**：将 `DecodedImage.CreatePooled` 与最后一份租约释放时的归还逻辑改为接收构造注入的归还委托/接口（如 `Action<byte[]>? returnToPool`），由 B1 `ImageBufferPool` 在借出/创建池化 `DecodedImage` 时传入该归还回调。B0 `Core.Imaging` 零引用 B1 `Core.Memory`。
2. **步骤 2 — 打破 `Core.Color ↔ Core.Decoding`（B1 同层环）**：
   - [ColorEngine.cs:105–111](../PhotoViewer/Core/Color/ColorEngine.cs)（`RotateForAnalysis` 调用 `SkiaImageCodec.ApplyOrientation`）及 `L157` 附近对 `SkiaImageCodec.ToBgra32` 的 2 处反向调用：
     - 将像素方向旋转/格式适配纯算法（或供 `ColorEngine` 使用的独立静态旋转/像素拷贝原语，或由调用方/B1 `Core.Decoding` 注册旋转委托，或将 `ToAnalysisSrgb8` 面向 `SkiaImageCodec` 的旋转上移至 `Core.Decoding`/`Core.Image` 门面，亦或将不依赖解码器的纯像素方向置换下沉到 `Core.Imaging` 像素工具）彻底剥离，保证 `Core.Decoding → Core.Color` 单向依赖、`Core.Color` 零引用 `Core.Decoding`。
3. **步骤 3 — `Core.Memory`（B1）与 `Core.Decoding`（B1，含 `.Heif`）落位**：
   - 将 [ImageBufferPool.cs](../PhotoViewer/Core/Image/ImageBufferPool.cs)、[DecodePriority.cs / DecodeContext.cs](../PhotoViewer/Core/Image/DecodeContext.cs)、[BatchAnalysisContext.cs](../PhotoViewer/Core/Image/BatchAnalysisContext.cs) 迁入 `PhotoViewer/Core/Memory/`（`namespace PhotoViewer.Core.Memory;`）。
   - 将调度器、编解码器与解码端口迁入 `PhotoViewer/Core/Decoding/`（`namespace PhotoViewer.Core.Decoding;`，子目录 `Heif/` 使用 `namespace PhotoViewer.Core.Decoding.Heif;`）：
     - `DecodeScheduler`、`SkiaImageCodec`、`IPresentationImageDecoder`、`IPresentationEncodingPolicy`、`IQuickPreviewDecoder`、`HeifLoader`、`RawLoader`、`ImageEnhancer`、`HistogramRenderer`、`DisplayCrop`（依赖 `SkiaImageCodec` 与 `ColorEngine`，属解码侧像素门面）、`ThumbnailSource`、`DeviceCacheCapability`、`Heif/*`（`FastHeifDecoder`、`HeifContainer`、`HeifDecodeStats`、`IHeifHardwareTileDecoder`、`YuvImageConverter`）。
4. **步骤 4 — `Core.Library`（B2）与 `Core.Rating`（B2）落位并防止 `Core.Library ↔ Core.Image` 成环**：
   - 将 [ImageFile.cs](../PhotoViewer/Core/Image/ImageFile.cs) 与 [PhotoGroupMap.cs](../PhotoViewer/Core/Image/PhotoGroupMap.cs)（`PhotoGroup`、`PhotoGroupMap`、`PhotoFormatRule`）迁入 `PhotoViewer/Core/Library/`（`namespace PhotoViewer.Core.Library;`）。
   - **关键断环**：[ImageFile.cs:88–107, 359](../PhotoViewer/Core/Image/ImageFile.cs) 直接调用 `BitmapLoader.TryGetCached`/`StoreThumbnail`/`RemoveCached` 与 `ThumbnailService.GetThumbnailAsync`。必须将列表缩略图的缓存查询视图、存储与异步加载职责从 `ImageFile` 剥离至 B2 `Core.Image`（或由 `Core.Image` 提供静态/实例扩展与 `ThumbnailListViewModel` 消费，或由 `ImageFile` 通过 B2 `Core.Image` 注册的缩略图状态端口/弱缓存视图访问而不直接引用 `BitmapLoader`/`ThumbnailService`），确保 **`Core.Image → Core.Library` 单向无环**。
   - 将 [RatingService.cs](../PhotoViewer/Core/Exif/RatingService.cs) 迁入 `PhotoViewer/Core/Rating/`（`namespace PhotoViewer.Core.Rating;`），与 `Core/Rating/Sync/` 共属 B2 `Core.Rating`（解除 B1 `Core.Exif → Core.Library/Core.Image` 的跨层逆向）。
   - 拆分 [PrefetchedPhotoMetadata](../PhotoViewer/Core/Storage/PrefetchedMetadata.cs) 对 `Core.Exif.XmpRatingSnapshot` 的 B0→B1 依赖：将纯值评分摘要下沉至 B0，或拆成不依赖 Exif 的 DTO，消除该类型对白名单的依赖。
   - 保留 `Core.Image`（B2）：`BitmapLoader`、`ThumbnailService`、`PhotoLoadSession`、`BitmapPrefetcher`、`AnalysisImageLease`、`IDisplayLoadSignal`、`PhotoShareJpegExporter`（入口消费 `BitmapLoader`）。
5. **全仓调用点同步与收缩 B0 白名单**：
   - 全仓（`PhotoViewer/`、四端原生壳、`PhotoViewer.Apple`、`PhotoViewer.Shared`、`PhotoViewer.Heif`、`Tools/`）更新命名空间 `using`。
   - **特别检查反射调用点**：[AndroidNativeChecks.Harness.cs:375](../PhotoViewer.Android/Native/AndroidNativeChecks.Harness.cs) 对 `BitmapLoader` 私有字段的反射，若类型所在命名空间不变则兼容，仍须核对。
   - **C1 达成 Core 层全部白名单清零**：仅余 4 条 B3 VM 双向边留 C3、3 条压测根类型留 D1、`Core.Storage.IO` 拆分留 D2。

#### 实现红线与避坑
- 切忌一次性移动文件后再改命名空间——必须按上述 1→2→3→4 顺序边解耦边迁移，每步保证共享工程编译概念清晰。
- `DecodedImage` 的 `Pixels` 在最后一份租约归零后必须先触发归还回调再清空数组引用，避免把空数组或已被清空后的引用传给缓冲池。
- 核对 `Core/AI` 与 `Core/Image`：`BitmapPrefetcher`（`Core.Image`）已于 B1 移除对 `Core.AI` 的引用；此时检查 `Core.AI` 是否需要调用 `Core.Image`（`BitmapLoader.AcquireAnalysisImageAsync`）与 `Core.Library`（`ImageFile`），形成 `Core.AI → Core.Image → Core.Library` 的纯 DAG 无环路径。

#### 验证与新增断言
- 运行 `CoreContractCheck`（`ai` + `standard`）：B0 架构门禁**零新增违规、Core 层白名单全部清零**（仅余 4 条 B3 VM 双向边留 C3、3 条压测根类型留 D1、`Core.Storage.IO` 留 D2），全契约通过。
- 运行 `HeifFastDecodeTest`（全子命令）、`ColorTestTool`、`ColorEngineLutCheck`、`SettingsDefaultsCheck`、Windows 双版构建与 `Check Windows Native` / `Check Windows Color`。

#### 完成标准
- `B0–B3` 分层命名空间与 [00-architecture.md §1](../Design/backend/00-architecture.md#1-b0b4-分层与命名空间归属) 归属表完全对齐（`Core.Storage.IO` 拆分留 D2）；`PrefetchedPhotoMetadata` 仅携带纯值评分摘要（不依赖 `Core.Exif.XmpRatingSnapshot`，纯值摘要下沉 B0 或拆分 DTO）；全仓库模块间循环依赖清零。

---

### C2：拆解 `BitmapLoader`（1,927 行上帝类）

#### 规范依据
- `CACHE-01`–`CACHE-08`（缓冲池、统一缓存键、跨档复用、在途去重、票面提权、保留排名、淘汰序、分析取图）
- `MEM-03`–`MEM-05`（准入预留、有效容量推导、四级修剪矩阵）

#### 改造范围与同步点
1. **在 `PhotoViewer/Core/Image/` 内将 `BitmapLoader` 拆分为 4 个高内聚协作组件 + 薄门面**：
   - **`BitmapCacheStore`**：承接主分区与缩略图分区统一存储、`(StorageId.Value, ImageSizeClass)` 原子 `TryAdd`/`TryUpdate`、`Supersedes` 比较替换、跨档借用查询（`Proxy ↔ Full` 双向规则与 `PresentationFidelity` 判定）、单图/整类失效与 `CacheStatusChanged` 发布。
   - **`BitmapEvictionPolicy`**：承接 `MemoryGovernor` 注册的 `IMemoryClient`、`EffectiveCacheCapacityBytes` 动态计算（`MEM-04`）、保留排名表（`0..N` 排名与 LRU 次序）、`EnsureCapacityAsync`（先 `ImageBufferPool.ReleaseIdle` 后按排名淘汰，P0/P1 vs P2/P3 淘汰权限边界）以及四级压力 `Trim` 执行。
   - **`InflightDecodeCoordinator`**：承接在途去重、`DecodeTicket` 票面单调提权、P0 并入低优先级取消/准入拒绝时的自动重发、`DecodeScheduler.TrackP0` 包裹以及解码完成后 `MemoryGovernor` 实际字节校正（`SetActual`）。
   - **`AnalysisImageFacade`**：承接 `AcquireAnalysisImageAsync` / `AcquireAnalysisThumbnailAsync`、`BatchAnalysisContext` 作用域接入、短命分析 sRGB8 转换与有界工作集准入回收（`ReclaimForAnalysis`）。
2. **`BitmapLoader` 保留为稳定门面**：
   - 对外（`PhotoLoadSession`、`BitmapPrefetcher`、`ThumbnailService`、`FolderFeatureIndexer`、四端宿主与 `Tools/`）维持清晰稳定的调用入口，并将原 `BitmapLoader.cs` 缩减为薄门面转发与组合。
   - 如 [AndroidNativeChecks.Harness.cs:375](../PhotoViewer.Android/Native/AndroidNativeChecks.Harness.cs) 对私有字段 `_presentationDecoder` 有反射读取，须确认该字段位置或同步更新该验收工具（或者在 C4 正式注入校验中提供受控替换/只读诊断接口给验收套件）。

#### 实现红线与避坑
- 拆解过程中**绝不能**改变缓存键、租约计数、`Supersedes`、保留排名淘汰序、分析取图禁止进展示 LRU 等任何现有行为契约。
- 避免将拆出的 4 个内部类做成彼此互相持锁导致死锁——锁定边界须明确：容量推导/淘汰序决策与在途字典锁分层，不在持缓存锁期间等待解码或调用 `MemoryGovernor` 外部回调。

#### 验证与新增断言
- 运行全套 `CoreContractCheck`（重点：`PresentationCacheChecks`、`ProxyFitExactChecks`、`MemoryAdmissionChecks`、`PrefetchPlanningChecks`、`PrefetchLifecycleChecks`、`AnalysisEditionChecks`），验证双版全绿。
- 运行 `HeifFastDecodeTest`、Windows 双版构建与 `Check Windows Native`（含 `--pv-native-upload`）。

#### 完成标准
- `BitmapLoader.cs` 1,927 行单体已拆解为职责清晰的 4 个核心组件 + 薄门面，缓存/淘汰/去重/分析取图行为零回退。

---

### C3：拆解 `MainViewModel` 与 `FolderViewModel`，打平 VM 环

#### 规范依据
- `APP-02`（`FolderLoadSession` 原子提交与后台扫描生命周期）
- `APP-03`（ViewModel 只做界面编排，持久化/事务状态机下沉到 B2 服务；禁止 VM 构造期循环引用）
- `EXIF-04` / `RSYNC-05`（全来源评分协调、代际取代、`library.db` 与 `features.db` 快照同步）

#### 改造范围与同步点
1. **将 `MainViewModel` 684 行 `#region Rating` 下沉为 B2 `PhotoRatingCoordinator`**：
   - 在 `PhotoViewer/Core/Rating/`（B2）新建 `PhotoRatingCoordinator`，承接：`SetRatingAsync`、请求序号与最新取代（`latest-wins`）、组级串行数据库写闸门（`_databaseWriteGates`）、`library.db` 写后刷新、错误聚合、`features.db` `UpdateRatingAsync` 快照同步、以及 `RatingService` 调用。
   - **避免成环**：`PhotoRatingCoordinator` 位于 `Core.Rating`（B2），只向下依赖 `Core.Library` / `Core.Database` / `Core.Exif` / `Core.Settings`，**绝不引用 `Core.AI`**（若需要知会特征库评分快照同步，保持仅调用 B1 `PhotoDatabase.UpdateRatingAsync`，或通过 B0 `Core.Identity.PhotoFingerprint` 计算指纹后提交）。
   - `MainViewModel`（B3）保留界面状态投影（`LastRatingWriteOutcome` / `LastRatingWriteError` / 提示条触发与 UI 列表刷新绑定），通过向 `PhotoRatingCoordinator` 发起异步请求并消费结果更新 VM 属性。
2. **拆解 `FolderViewModel`（1,301 行）**：
   - 将目录可用性定时探活（受 `StorageProfile` 探活间隔驱动，如 `3s/5s/12s/禁用`）拆出为独立的 `FolderAvailabilityMonitor`（或轻量探活器）；
   - 将空态/错误态/加载状态投影与对外事件整理收口，削减 `FolderViewModel` 体积。
3. **打平 `MainViewModel ↔ FolderViewModel / ToolsViewModel` 双向硬引用（`APP-03`）**：
   - 审查并解除 `FolderViewModel` 与 `ToolsViewModel` 构造函数或属性中对 `MainViewModel` 具体类型的反向引用；改为：
     - 子 VM 只通过窄接口/委托或对外事件（命令/状态变更流）向组合根（`MainViewModel`）发出请求；
     - `MainViewModel` 单向持有并协调 `FolderViewModel`、`ToolsViewModel`、`SettingsViewModel`；
     - 检查 B0 `CoreContractCheck` 或新增 B3 VM 子图无环检测（保证 `MainViewModel → 子 VM` 为有向无环图，零双向引用）。
4. **下沉 `SimilarityPanelViewModel` 批量索引编排**：
   - 将 [SimilarityPanelViewModel.cs](../PhotoViewer/ViewModels/Main/File/SimilarityPanelViewModel.cs) 中的批量特征索引生命周期编排（目录租赁保留、退后台取消接管、代际进度汇总）下沉至 `Core.AI` 批处理会话协调器，ViewModel 仅绑定状态与触发命令。

#### 实现红线与避坑
- 核对四端头工程是否直接构造或访问 `FolderViewModel` / `ToolsViewModel` / `SimilarityPanelViewModel` 内部原引用 `MainViewModel` 的成员，必须同步更新所有绑定点。
- `PhotoRatingCoordinator` 不可取消区间（`ARCH-09`）与 `A3` 的退出有界等待注册必须保持无缝衔接，不因类迁移漏掉写盘等待追踪。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 核查：
  - `RatingChecks`、`RatingTransactionRegressionChecks`、`RatingDatabaseIntegrationChecks`、`RatingSyncChecks`、`RefreshRegressionChecks` 全部通过。
  - 新增静态检查/反射检查断言：`FolderViewModel`、`ToolsViewModel`、`ThumbnailListViewModel`、`SimilarityPanelViewModel` 不持有 `MainViewModel` 字段或构造函数参数（`APP-03`）。
- 运行 Windows 双版构建与 `Check Windows Native`（`standard` + `ai`）。

#### 完成标准
- `MainViewModel` 回归轻量编排壳（`#region Rating` 已下沉 `Core.Rating`）；`FolderViewModel` 职责拆分完成；ViewModel 层消除双向硬引用环。

---

### C4：启动装配完整性自检与结构化日志

#### 规范依据
- `APP-04`（四端五段启动装配、装配结束执行注入完整性自检）
- `APP-05`（四端平台注入矩阵与必需性；缺必需能力 fail-fast，禁止回退未登记默认实现）
- `ARCH-02`（装配完成后禁止热替换全局策略）
- `ARCH-07`（`Core.Diagnostics` + `Microsoft.Extensions.Logging.Abstractions` 替换 `Console.Write*`，私有日志滚动输出）

#### 改造范围与同步点
1. **启动装配校验与装配冻结（`APP-04`、`APP-05`、`ARCH-02`）**：
   - 在共享层建立统一的启动装配校验入口（如 `AppBootstrapValidator` / `AppPlatformRegistry`，跨 B0–B3 完成各注册槽检查）：
     - 在四端第 5 段装配结束时调用一次 `VerifyAssemblyComplete(...)`：
     - **必需项**（按 `APP-05` 表：卷画像探测、访问会话工厂、展示解码器、编码策略、HEIF/RAW 后端、性能预算、内存预算源、设置/视图状态存储、日志输出端、布局/自动缓存能力、UI 调度器、`IAppResourceProvider`、文件选择器、外部打开与单实例桥接）若未显式注入，**立即抛出明确的启动失败异常（fail-fast）**；
     - **可选项**（仅 AI 版推理加速提供器）未注入时记录明确结构化诊断日志并按 CPU 回退；
     - **移除未登记静默默认回退**（如 `MemoryGovernor` / `IPerformanceBudget` 等禁止隐式回退 `DefaultMemoryBudgetProvider` 掩盖漏注；`CoreContractCheck` 自身可显式注入测试替身）。
     - **装配冻结标志**：装配校验通过后锁定注册槽，之后在常规产品运行中若再次修改全局引擎/策略端口，抛出 `InvalidOperationException`（测试/验收隔离入口须在初始化前注入或使用明确测试替身）。
2. **结构化日志抽象与四端输出端（`ARCH-07`）**：
   - [PhotoViewer.csproj](../PhotoViewer/PhotoViewer.csproj) 引入 `Microsoft.Extensions.Logging.Abstractions`（按仓库中央包管理 `Directory.Packages.props` 登记版本）。
   - 在 `PhotoViewer/Core/Diagnostics/`（B0）建立轻量日志门面/工厂（如 `AppLog.Factory` / `AppLog.For<T>()` + `ILogger`），支持按类别与 `LogLevel` 输出。
   - **四端注入带文件上限与滚动保留的私有日志文件输出端**（写入 B3 建立的 `AppDataRoot` 私有日志目录，同时桥接各平台原生日志）：
     - Windows：平台调试/输出日志 + 私有滚动日志文件；
     - macOS / iOS：Apple 统一日志（`OSLog`）+ 私有滚动日志文件（静态对齐）；
     - Android：Logcat + 私有滚动日志文件。
   - **清零共享层 `Console.Write*`**：系统替换 `PhotoViewer/` 全部 32 个文件共计 147 处 `Console.Write` / `Console.WriteLine` / `Console.Error.Write*` 为对应级别的结构化 `ILogger` 调用（`LogDebug` / `LogInformation` / `LogWarning` / `LogError`）。
   - 在 [Tools/CoreContractCheck/](../Tools/CoreContractCheck/) 新增源码/IL 防回流门禁：扫描共享核心 `PhotoViewer/`（排除条件隔离的压测/调试工具外，**零 `Console.Write*` 调用**），违规即 FAIL。

#### 实现红线与避坑
- 注意检查 `Directory.Packages.props` 是否采用 Central Package Management（CPM），新增 `Microsoft.Extensions.Logging.Abstractions` 必须在 `Directory.Packages.props` 统一声明版本并在 `PhotoViewer.csproj` 引用。
- **日志文件滚动上限**：四端私有日志文件输出端必须设置单文件字节上限与最大保留份数（例如单文件 ≤ 2–5 MB、滚动保留 2–3 份），且日志写入失败不得崩溃主流程。
- 注意 `CoreContractCheck` 自身运行在控制台，不要误把 `Tools/CoreContractCheck` 自己的 `Console.WriteLine` 扫描进去——防回流扫描对象严格限定为 `PhotoViewer/` 生产程序集。
- `AndroidNativeChecks.Harness.cs` 若有测试期替换解码器的逻辑，检查其与「装配冻结」的边界，避免测试专用隔离通道被误拦截（测试模式/隔离启动在校验前替换或提供专用测试装配开关）。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 新增断言：
  - **装配缺项 fail-fast**：模拟缺失任一必需端口时校验失败抛出异常；全部注入后校验通过并冻结，再次重复覆盖全局策略端口抛出异常（`APP-04`、`APP-05`、`ARCH-02`）。
  - **日志滚动测试**：向私有日志输出端写入超限日志条目，验证自动滚动截断且文件总大小受控（`ARCH-07`）。
  - **`Console.Write*` 零残留门禁**：扫描 `PhotoViewer.dll`（及源码）确认生产代码无 `System.Console::Write*` 调用。
- 运行 `CoreContractCheck`（`ai` + `standard`）、`SettingsDefaultsCheck`、Windows 双版构建与原生冒烟。

#### 完成标准
- 四端启动装配序列与自检门禁对齐；共享工程全面接入 `ILogger`、`Console.Write*` 彻底清零；日志滚动落入 `AppDataRoot` 私有日志目录。**暂停向用户汇报 Phase C 完整成果与待补验清单，获批后进入 Phase D。**

---

## 6. Phase D — 工程卫生清零、平台专项与文档同步（`D1–D3`）

### D1：压测隔离、废弃签名与构建卫生清理

#### 规范依据
- `APP-07`（压测驱动通过条件编译或独立工具工程从发行程序集剥离）
- `ARCH-04` / `ARCH-05`（不保留隐式默认 `PhotoViewerEdition`，显式传入）
- `DEC-04`（移除旧长边兼容签名与 `ProxyTargetLongEdge`）
- `AI-07`（移除退役 UI 框架 `avares://` 资源 URI，使用平台中立逻辑标识）
- `AI-01`（核查 `CvHeatmap.cs` 与现行规范一致并确保回归覆盖）

#### 改造范围与同步点
1. **压测驱动隔离（`APP-07`）**：
   - 将 [PhotoViewer/StressFlipDriver.cs](../PhotoViewer/StressFlipDriver.cs)（及 [PhotoViewer.csproj](../PhotoViewer/PhotoViewer.csproj) 编译配置）改为仅在 `DEBUG` 或显式压测符号（如 `PHOTOVIEWER_BENCHMARK`）下编译进程序集（Release 正式发行包默认**不包含** `StressFlipDriver` 类型及其 11 个静态可变字段）。
   - 同步以 `#if DEBUG || PHOTOVIEWER_BENCHMARK` 包裹四端与 `CoreContractCheck` 中的压测入口调用点（[Windows App.xaml.cs:228-251](../PhotoViewer.Windows/App.xaml.cs)、[WindowsNativeApplication.cs:123](../PhotoViewer.Windows/Native/WindowsNativeApplication.cs)、[MacNativeApplication.cs:195-200](../PhotoViewer.Mac/Native/MacNativeApplication.cs)、[iOSNativeShell.cs:360-364](../PhotoViewer.iOS/Native/iOSNativeShell.cs)、[iOSNativeRootViewController.cs:2464](../PhotoViewer.iOS/Native/iOSNativeRootViewController.cs)、[AndroidNativeShell.cs:207-229](../PhotoViewer.Android/Native/AndroidNativeShell.cs)、[StressFlipDriverChecks.cs](../Tools/CoreContractCheck/StressFlipDriverChecks.cs)）；同时核对 `DEV.md` 提到的 Release 压测命令构建任务（若需要 Release 压测构建，则传 `-p:PhotoViewerBenchmark=true` 开启 `PHOTOVIEWER_BENCHMARK`，确保日常正式发行脚本不传该参数从而保持剥离）。
2. **移除废弃签名与属性（`DEC-04`）**：
   - 移除 [IPresentationImageDecoder.cs:16](../PhotoViewer/Core/Image/IPresentationImageDecoder.cs)（C1 迁入 `Core/Decoding/` 后）的旧 `Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxLongEdge, ...)` 接口方法及四端实现类的对应兼容实现；全仓统一走 `ProxyDecodeTarget`。
   - 移除 `BitmapLoader.ProxyTargetLongEdge`（[BitmapLoader.cs:636](../PhotoViewer/Core/Image/BitmapLoader.cs)），并将以下调用方全部迁移至 `ProxyFitBox` / `ProxyFitTarget` 口径：
     - [SettingsViewModel.BitmapCache.cs:249](../PhotoViewer/ViewModels/Settings/SettingsViewModel.BitmapCache.cs)
     - [Tools/SettingsDefaultsCheck/Program.cs:38](../Tools/SettingsDefaultsCheck/Program.cs)
     - [Tools/CoreContractCheck/ProxyFitExactChecks.cs:109,111](../Tools/CoreContractCheck/ProxyFitExactChecks.cs)
     - [PhotoViewer.Mac/Native/NativeFilmstripAcceptance.cs:201](../PhotoViewer.Mac/Native/NativeFilmstripAcceptance.cs)
     - [PhotoViewer.Android/Native/AndroidNativeChecks.Harness.cs:227,234](../PhotoViewer.Android/Native/AndroidNativeChecks.Harness.cs)
3. **移除隐式默认 Edition（`ARCH-05`）**：
   - 删除 [PhotoViewer.csproj:8](../PhotoViewer/PhotoViewer.csproj) 中的 `<PhotoViewerEdition Condition="'$(PhotoViewerEdition)' == ''">ai</PhotoViewerEdition>`，改为当 `PhotoViewerEdition` 未显式传入（或非 `standard`/`ai`）时在构建期直接 `Error` 中止，与四个原生头工程规则对齐。
   - **同步补齐 `Tools/` 工程**：核查 `Tools/` 下所有直接引用 `PhotoViewer.csproj` 的工程（目前 `SettingsDefaultsCheck`、`HeifFastDecodeTest`、`ColorTestTool`、`ColorEngineLutCheck`、`CvDebugTool`、`ExifTestTool`、`RawDecodeTool`、`WindowsTypeCheck` 未在 csproj 传 `PhotoViewerEdition`），按各自用途明确处理（默认或显式接受 `-p:PhotoViewerEdition=...` 或在项目文件中默认绑定明确调试/标准变体，同时更新 `.vscode/tasks.json` 若有调用）。
4. **替换 `avares://` 资源 URI（`AI-07`）**：
   - 将 [DinoModelResources.cs:13](../PhotoViewer/Core/AI/DinoModelResources.cs) 的 `"avares://PhotoViewer/Assets/Models/dinov3_vits16.onnx"` 替换为平台中立逻辑资源标识（如 `"models/dinov3_vits16.onnx"`）。
   - 同步更新四端 `IAppResourceProvider` 实现（Windows、`Mac`、`iOS` [iOSUiServices.cs:183](../PhotoViewer.iOS/Native/iOSUiServices.cs)、`Android` [AndroidAppResourceProvider.cs:14,21](../PhotoViewer.Android/Core/AndroidAppResourceProvider.cs) 及 `PhotoViewer.Android.csproj:66` 注释）。
5. **核查 `CvHeatmap.cs` 与清理 `decode-pipeline.md`**：
   - 核查 [CvHeatmap.cs](../PhotoViewer/Core/AI/CvHeatmap.cs)（实为现行 CV 诊断/抖动判定核心计算类，被 `CvDiagnosticPresenter`、`DinoDiagnosticPresenter`、`ShakeClassifier`、`ShakeFlagService`、四端震动视图与 `Tools/CvDebugTool` 活跃引用）：确认其阈值常量和计算口径与 `AI-01`、`AI-06` 完全一致，并在 `CoreContractCheck` 核实其核心派生函数（`BuildSharpness`、`BuildShakeField`、`FitRigidMotion`、`ColorForShake`）均在回归覆盖内。
   - 清理 [decode-pipeline.md](../PhotoViewer/Core/Image/decode-pipeline.md) 中与 `DEC-01` 重复的载体契约描述以及 `L85` 等处的旧 `ProxyTargetLongEdge` / 单值长边口径描述。

#### 实现红线与避坑
- 移除 `PhotoViewer.csproj` 隐式 `PhotoViewerEdition` 后，务必逐个执行 `Tools/` 下每一个工具工程的 `dotnet build -c Release`（传参或不传参视设定而定），确保无任何构建脚本或 IDE Task 断裂。
- 注意区分 `CoreContractCheck` 在 Release 下是否默认带 `StressFlipDriverChecks`——若 `CoreContractCheck` 在 `-c Release` 运行且不带压测符号，需在 `StressFlipDriverChecks` 上加对应 `#if` 或为压测检查单独保留测试开关，确保 Release 正式包不含压测驱动。

#### 验证与新增断言
- 验证不传 `-p:PhotoViewerEdition` 直接 `dotnet build PhotoViewer/PhotoViewer.csproj` 时按预期报错退出。
- 在 `CoreContractCheck` 新增反射扫描断言：检查 Release 正式编译（无 `PHOTOVIEWER_BENCHMARK`）的 `PhotoViewer.dll` 中**不存在** `StressFlipDriver` 类型；检查不存在 `avares://` 字面量残留。
- 运行全套验证命令（`CoreContractCheck` 双版、`SettingsDefaultsCheck`、`HeifFastDecodeTest`、`ColorTestTool`、`ColorEngineLutCheck`、Windows 双版 Release & Debug 构建与原生冒烟）。

#### 完成标准
- 发行包剥离压测驱动；无废弃 `maxLongEdge` 与 `ProxyTargetLongEdge` 残留；`PhotoViewer.csproj` 无隐式版别默认值；`avares://` 清零；`CvHeatmap` 回归覆盖与 `decode-pipeline.md` 口径干净。

---

### D2：`PhotoViewer.Heif` 对齐、`Core.Storage.IO` 拆分与 0 白名单收官

#### 规范依据
- `ARCH-01`（B0 `Core.Storage` 纯契约零 I/O；B1 `Core.Storage.IO` 承载本地实现；B4 `PhotoViewer.Heif` 使用自身命名空间实现 `Core.Decoding` 回落端口）
- `ARCH-04`（物理目录与命名空间严格对应）

#### 改造范围与同步点
1. **`PhotoViewer.Heif` 命名空间与回落端口对齐**：
   - 将 [PhotoViewer.Heif/LibHeifColorDecoder.cs](../PhotoViewer.Heif/LibHeifColorDecoder.cs) 从旧 `Core.Image` 共享命名空间改为独立命名空间 `namespace PhotoViewer.Heif;`；实现 B1 `PhotoViewer.Core.Decoding` 中定义的 libheif 回落解码端口（明确属于 B4 跨壳共享源，只链接进 Windows / Android / `Tools/HeifFastDecodeTest`，绝不链接进 Apple）。
   - 同步更新 Windows（`LibHeifDecoder.cs`）、Android（`AndroidLibHeifDecoder.cs`）与 `Tools/HeifFastDecodeTest` 对 `PhotoViewer.Heif` 的引用。
2. **拆分 `Core.Storage`（B0）与 `Core.Storage.IO`（B1）**：
   - 将 [PhotoViewer/Core/Storage/](../PhotoViewer/Core/Storage/) 中的本地实现与 I/O 流类型迁入 `PhotoViewer/Core/Storage/IO/`（`namespace PhotoViewer.Core.Storage.IO;`）：
     - `LocalStorageRefs.cs`（`LocalFileRef`、`LocalFolderRef`）
     - `LocalStorageIdentity.cs`
     - `LocalStorageProfile.cs`
     - `LocalStorageAccessSessionFactory`（来自 `StorageAccessSession.cs` 的本地默认实现部分）
     - `StorageWriteSession.cs`（若包含具体原子写本地文件 I/O 实现）
     - `BufferedHeaderStream.cs`
     - `MaterializedFileCache.cs`
   - 确保 B0 `PhotoViewer.Core.Storage` 仅保留纯契约与抽象模型（`StorageItemId`、`IFileRef`、`IFolderRef`、`StorageCapabilities`、`StorageProfile`、`StorageRevision`、`IStorageAccessSession`、`StorageException`、`IPrefetchedMetadataProvider`、`IEmbeddedThumbnailProvider`、`IFileMaterializer`、文件选择端口等），**绝对零本地磁盘/网络 I/O 实现**，不引用任何 B1 模块。
   - 全仓同步更新 `using PhotoViewer.Core.Storage.IO;`（`PhotoViewer/`、四端原生壳、`Tools/CoreContractCheck` 等）。
3. **彻底删除 B0 依赖校验器历史白名单机制（0 豁免）**：
   - 此时 `Core.Storage` 与 `Core.Storage.IO` 拆分完成，白名单应已为空。
   - 在 [Tools/CoreContractCheck/ArchitectureDependencyChecks.cs](../Tools/CoreContractCheck/) 中**物理删除**白名单数据结构与豁免分支，实现 100% 零豁免硬校验。

#### 实现红线与避坑
- 注意 `LocalStorageIdentity.cs:4` 带有 `[assembly: InternalsVisibleTo("PhotoViewer.iOS")]` 等程序集友元特性——拆目录后确保该特性（或 `Storage` 相关 internal 访问）不破坏 iOS / `CoreContractCheck` 对本地路径规范化接口的访问。
- `Core.Storage` 纯契约（B0）不得引入 `System.IO.FileSystem` 物理文件写盘或 `Core.Platform` 以上层命名空间。

#### 验证与新增断言
- 运行 `CoreContractCheck`（`ai` + `standard`）：验证在 **0 豁免白名单** 模式下全项通过，且 `Core.Storage`（B0）零向上依赖、零 `Core.Storage.IO` 引用。
- 运行 `HeifFastDecodeTest`（`selftest` / `e2e` / `smoke` / `read`）验证 `PhotoViewer.Heif` 端口接线无误。
- 运行 Windows 双版构建与原生冒烟。

#### 完成标准
- `PhotoViewer.Heif` 命名空间与端口归属 B4 对齐；`Core.Storage` 达成纯契约零 I/O；`CoreContractCheck` 的 `ARCH-01` 检查正式实现 **0 白名单、0 豁免**。

---

### D3：算法收口与长期文档同步

#### 规范依据
- `DEC-03`（8 位路径缩小 ≥ 2× 时须先做等效预滤波）
- `STOR-01`（Windows 本地身份使用 `ToUpperInvariant` 序数大写归一）
- [Design/backend/README.md](../Design/backend/README.md) & 仓库根目录 [AGENTS.md](../AGENTS.md)（文档职责划分与长期真实状态原地更新）

#### 改造范围与同步点
1. **8 位 Skia 缩小 ≥ 2× 预滤波收口（`DEC-03`）**：
   - 检查 [SkiaImageCodec.cs](../PhotoViewer/Core/Image/SkiaImageCodec.cs)（C1 迁入 `Core/Decoding/` 后）中全部 8 位缩放路径（含 `DecodeToFit`、`ScaleToLongEdge`、`ScaleToExact`、`DrawMitchellScaled`）：
     - 对已解码的 8 位表面直接缩小时（若缩放比 `scale <= 0.5`，即缩小 ≥ 2×），或 codec 无法提供足够近的子采样档使剩余缩小比降至 `< 2×` 时，显式补齐等效预滤波（如级联盒式/面积平均/mip 预滤波至剩余比例 `< 2×` 后再做 Mitchell 精确缩放，或按缩放比展宽重采样），确保大目标行带并行与单线程结果逐像素一致。
2. **核实 Windows 身份归一口径（`STOR-01`）**：
   - 核实 `LocalStorageIdentity.cs`（`L33, L75`）及所有 Windows 本地路径归一与键比较处（含 `StorageItemId` 生成与目录枚举拼接）均统一使用 `ToUpperInvariant()`，无区域性 `ToUpper()` 或遗漏小写路径分支。
3. **长期文档原地同步**（严禁在任何长期规范/手册文档中写任务笔记、阶段编号或堆砌补丁）：
   - **[DEV.md](../DEV.md)**：撤销 `L29` 等处关于“通用设置与可复用分析数据走显式产品族共享区”的旧描述，原地更新为双版独立数据根；核对压测/工具命令参数（如 `PHOTOVIEWER_BENCHMARK` / 显式 `-p:PhotoViewerEdition`）。
   - **[Design/architecture.md](../Design/architecture.md)**：原地更新已迁移类型的命名空间路径与描述（如 `PhotoFingerprint` 归位 `Core.Identity`、`RatingService` 归位 `Core.Rating`、`PhotoGroupMap` 归位 `Core.Library`、统一应用活跃闸、`PhotoRatingCoordinator`、`MemoryAdmissionException` 等，去掉旧静态入口过时叙述）。
   - **[Design/platforms.md](../Design/platforms.md)**：原地更新已改名/迁层的文件路径与入口符号（如 `Core/Exif/RatingService.cs` → `Core/Rating/RatingService.cs`、`Core/Image/PhotoGroupMap.cs` → `Core/Library/PhotoGroupMap.cs` 等）。
   - **各模块 `AGENTS.md`**：仅原地更新结构/命名空间/文件名确已变更的模块手册（`PhotoViewer/Core/Database/AGENTS.md`、`PhotoViewer/Core/Exif/AGENTS.md`、`PhotoViewer/Core/Identity/AGENTS.md`、`PhotoViewer/Core/Image/AGENTS.md`、`PhotoViewer/Core/Memory/AGENTS.md`、`PhotoViewer/Core/Platform/AGENTS.md`、`PhotoViewer/Core/Settings/AGENTS.md`、`PhotoViewer/Core/Storage/AGENTS.md`、`PhotoViewer/Core/AI/AGENTS.md`、`PhotoViewer/ViewModels/Main/AGENTS.md`、`PhotoViewer.Heif/AGENTS.md` 等），新增 `Core/Library`、`Core/Rating`、`Core/Decoding`、`Core/Imaging`、`Core/Diagnostics` 等对应边界索引（控制篇幅，不与 `Design/backend/` 重复叙述规则）。
   - **[Design/status.md](../Design/status.md)**：按实际验证状态原地刷新受本次重构影响的规范 ID（如 `ANALYSIS-09`、`SETTINGS-09` 等在 Windows 已程序化通过的项，苹果/安卓未实跑项诚实标为 `代码核对` 或 `待核验`）。
   - **[Plans/backend-architecture-audit-and-debt.md](./backend-architecture-audit-and-debt.md)** / 本执行计划：回填 15 项里程碑全部提交 SHA 与最终状态。

#### 实现红线与避坑
- 文档同步严格遵守全局规则：**只原地更新长期事实，绝不出现“不再……”“用户更正”“Phase A 已修复……”等补丁式字样**。
- 8 位预滤波修改后，必须使用 `ColorTestTool`、`ColorEngineLutCheck` 与 `Check Windows Color` 交叉检验色彩还原与清晰度无偏移/伪影，且多线程行带并行与单线程基准逐像素误差在 `0` 或规定容差内。

#### 验证与新增断言
- 在 `Tools/CoreContractCheck` 新增 `DEC-03` 8 位大倍率缩小（≥ 2×）混叠抑制与并行/单线程逐像素一致断言，以及 `STOR-01` Windows 大小写路径归一断言。
- 完整运行第 1.4 节列出的全部 Windows 本机验证矩阵（`CoreContractCheck` 双版、`SettingsDefaultsCheck`、`HeifFastDecodeTest` 4 子命令、`ColorTestTool`、`ColorEngineLutCheck`、Windows 双版 Debug/Release 构建与原生 `smoke`/`color` 检查）。

#### 完成标准
- 8 位缩小预滤波与 Windows 身份口径核验完成；长期文档与代码 100% 同步；全套本机验证矩阵全部通过。**向用户提交 Phase D 总结、全仓收尾结果及第 7 章待补验交接清单。**

---

## 7. 平台构建与真机补验交接清单

Phase A–D 已在 macOS 完成共享 Core 实测、Windows C# 类型检查、macOS 双版 Release、iOS 双版 C# Compile 与 Android 双版 Release。以下项目须在对应平台运行并关闭；编译结果不能替代原生运行与真机验收。本轮已在 Windows 本机完成构建、原生冒烟、色彩专项与 HEIF 子命令实跑，结果见下表。

| 状态 | 平台 | 补验项目 | 关联里程碑与规范 ID | 当前证据与验证命令 / 依据（按 `DEV.md`） |
|---|---|---|---|---|
| `[x]` | **Windows** | Standard & AI 双版 Debug/Release 原生构建与原生冒烟，Standard 原生色彩检查；覆盖展示解码目标、资源逻辑标识、结构化日志与独立数据根 | `A1–D3`、`ARCH-05/06/08`、`APP-04/05` | Debug/Release 双版四构建均 0 警告 0 错误；Standard `--pv-native-smoke` 62 PASS / 0 FAIL、AI 65 PASS / 0 FAIL；Standard `--pv-native-color` 26 PASS + 1 BOUNDARY / 0 FAIL |
| `[x]` | **Windows** | `HeifFastDecodeTest` 的 `selftest` / `e2e` / `smoke` / `read` 全运行，覆盖新 libheif 回落端口与既有色彩/租约契约 | `D2`、`DEC-02/05/06` | `selftest` / `e2e` / `smoke` / `read` 全部 PASS；`e2e` 快速路径与 libheif 回落逐色块最大 Δ≈0.0005（容差 0.020），48 位通道与 8 位逐色块一致 |
| `[x]` | **Windows** | 实跑 STOR-01 大小写身份断言：混合大小写、`file:` URI、目录枚举拼接与缺失文件身份一致 | `D3`、`STOR-01` | 双版 `CoreContractCheck` 的 STOR-01 18 项 Windows 断言全部 PASS（混合大小写、全大写、`file:` URI、枚举拼接、缺失文件与创建后身份不变） |
| `[ ]` | **Windows** | D1 压测构型运行：`-p:PhotoViewerBenchmark=true` 下核对 `--pv-stress` 的 browse / sequential / ab 与 `--pv-perf-probe` | `D1`、`APP-07` | 构建通过不等于运行通过；按 `DEV.md` 构建后以真实照片目录运行，核对 `logs/stress-flip.jsonl` 的完成阶段、`pixelsReadyMs` 与内存账 |
| `[ ]` | **macOS** | Standard & AI 原生套件冒烟，验证命名空间、宿主端口、结构化日志与独立数据根 `PhotoViewer` / `PhotoViewer AI` | `A1–D3`、`ARCH-01/06/08`、`APP-04/05/06` | 双版 Release 构建已通过；从包内可执行文件运行 `--pv-native-smoke` 全套件 |
| `[ ]` | **macOS** | 实测 Finder 拖入与目录枚举的 Unicode 规范化一致（NFD/NFC、大小写不敏感/敏感卷） | `D3`、`STOR-01` | 运行 `MacOpenPaths` 拖入与目录枚举实测，对照 `StorageItemId` 一致性 |
| `[ ]` | **macOS / Windows** | 8 位 ≥2× 预滤波后的色彩、导航图与缩略图观感；核对 DINO 新旧预处理输入及既有特征向量的 cosine 影响 | `C1`、`D3`、`DEC-03`、`AI-04` | 53 项共享缩放回归与 `ColorTestTool` / `ColorEngineLutCheck` 已通过；Windows 导航图 EXIF 5–8 大图回归随 `--pv-native-smoke` 通过（1200×800 方向 6 → 150×225，四边最暗 123，四角按显示朝向）；P3 / RAW / 透明原生观感与 DINO 特征 cosine 仍待核 |
| `[ ]` | **iOS / iPadOS** | Standard & AI 模拟器/真机完整签名构建与核心验收套件，验证沙盒数据根、代理标记与启动装配 | `A1–D3`、`ARCH-01/08`、`APP-04/05` | 双版 Release C# Compile 已通过；完整签名受本机 `codesign` 时间戳错误阻塞。修复签名环境后以 `simctl` / `devicectl` 跑 `--pv-native-{photo,analysis,similarity,tools,settings,faults,edition}-check` |
| `[ ]` | **iOS / iPadOS** | 退后台活跃闸、预取/批量取消与 `BeginBackgroundTask` 保护不可取消写盘区间 | `A3`、`APP-06`、`ARCH-09` | 真机触发评分写入/特征写库瞬间按 Home，核对写盘完成与日志收尾 |
| `[ ]` | **iOS / iPadOS** | APFS 上 `library.db` 的 `synchronous=FULL` 连续评分事务延迟 | `A1`、`DATA-03` | 真机运行 `--pv-native-rating-control-check` 并连续点选/快捷键评分 |
| `[ ]` | **Android** | Standard & AI 真机/模拟器 `pv-check` 全套件（`all`、`background`、`color`、`storage`、`rating-perf`、`edition`、`faults`），并核对 RAW 代理预滤波观感 | `A1–D3`、`APP-05/06`、`DEC-03/05/07` | 双版 Release 完整构建已通过；按 DEV 构建验收包后用 `adb shell am start ... --es pv-check <mode>` |
| `[ ]` | **Android** | NNAPI 对比 XNNPACK / CPU 推理性能与数值一致性，落地推理加速提供器切换 | `C4`、`APP-05`、`AI-07` | AI 版真机对照 `dinov3_vits16.onnx` 在 NNAPI / XNNPACK / CPU 下的单次耗时与 `cos_mean` |

本机双版 `CoreContractCheck` 合计 3613 / 3577 PASS、各 2 SKIP（macOS 专有 realpath 与 Windows 活动 WAL 迁移降级路径），另有 2 项既有的符号链接子项身份断言失败：Windows 身份按设计只做大小写归一、不跟随链接，这两条断言按 macOS realpath 口径编写，与本轮改动无关，待统一平台口径后单独处理。

独立仓 `Training/DatasetBuilder` 直接引用共享工程，需在其仓库显式绑定并透传 `PhotoViewerEdition=ai`；预滤波口径变化后，训练渲染缓存与既有特征库应按抽样 cosine 结果决定是否重建。
