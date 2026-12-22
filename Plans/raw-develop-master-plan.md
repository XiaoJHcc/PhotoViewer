# PhotoViewer RawDevelop（独立调色窗口与 XMP 互通）总体计划

> **文档定位**：本文件是 PhotoViewer 引入 Adobe Camera Raw 风格无损 RAW 冲印调色（`RawDevelop`）与 XMP 双向互通的**唯一顶层分期路线图**。技术基线见 [adobe-camera-raw-algorithm-research.md](adobe-camera-raw-algorithm-research.md)。
>
> - **规范真源**：[Design/README.md](../Design/README.md) · [Design/backend/README.md](../Design/backend/README.md) · [docs/backend-architecture.md](../docs/backend-architecture.md)
> - **架构定位**：本项目**不是**从零自写渲染算法，而是**自研 XMP 互通、纯 C# DCP 指纹、窄 C ABI 封装与会话/内存治理**，并复用固定版本的第三方 Rust 渲染核心 `rawmakase-core`（0.14 预发布版）外加可控维护的分叉（Fork）。工程风险重心在于**上游分叉维护、许可证合规、Windows 实证与 XMP/评分共存安全**。
> - **推进策略**：**底座基建优先、macOS 桌面端先行（Windows 过 PoC 门禁后并行）、UI 细节后置迭代、移动端后续设计**。
> - **核心纪律**：守住主屏纯选片定位（`PRIN-03/04`、`SCOPE-02`）；严格满足 `ARCH-01` 零白名单与 `ARCH-05` 双版隔离；遵守 `SCOPE-01`（入口可见即可用，未落地能力不留占位）与零解释性文字原则；所有 UI 行为改动单独报审。

---

## 1. 产品形态与工程边界

1. **独立窗口形态（主屏零侵入）**：
   - 首期主屏**不增加任何调色控件或调色角标**，保持纯选片、高速翻页与标星体验，零额外内存与计算开销。
   - 调色以**独立原生窗口**承载（桌面独立窗，移动端后续设计全屏原生模态页），面板结构与操作习惯对照 Camera Raw，视觉语言与图标体系遵循 PhotoViewer 规范。
   - 窗口即资源生命周期边界：打开窗口按需初始化原生引擎与 `Renderer`，关闭窗口立即执行完整释放链归还内存。
2. **统一技术路线与分叉治理**：
   - **XMP 互通归入 `Core.Exif`（纯 C#）**：与现有评分原位写同层协作、共享物理文件锁，按 **「XML 语义全保真 + `xmp:Rating` 邻域原位写兼容」** 实现（详见 `RD-M0` / `RD-M1`）。
   - **RAW 渲染核心采用 `rawmakase-core` 可控 Fork**：纯 Rust `rawmakase-raw` 解码（源码已核实不链接 LibRaw，无 Android/Windows 双 LibRaw 符号冲突）。由于需长期维护 Sony `0x7037` 修复与 CPU/GPU 双端 F16/P3 输出改造，且上游处于 pre-1.0 活跃期，明确按**长期可控 Fork** 管理（锁定 commit、优先向上游提 PR、建立仓库内回归门禁护航升级）。
   - **许可证与配置合规边界**：
     - DCP 语义指纹采用纯 C# BCL 实现（4476/4476 与 DNG SDK 一致），不链接 DNG SDK 二进制；
     - **GPL-3.0 遗留审计项（`RD-M0` 必解）**：`rawmakase-model` 中 `temperature.rs`（31 行 Robertson 1968 色温表）与 `dng_tone.rs`（1025 点默认曲线）附带 `Adobe-DNG-SDK.txt`，其 §5（商业分发赔偿）与 §8（加州管辖）与 GPL-3.0 §7 存在兼容性冲突风险，必须在 `RD-M0` 裁定**净室替换**或**独立进程隔离**；
     - 应用本体不内置任何 Adobe 版权配置文件，仅提供中立的本地文件/文件夹导入与用户自行备份迁移工具，不对 Adobe 软件许可条款做越界背书。
3. **能力分期口径**：
   - **一期核心（T1）**：XMP 互通、DCP/LCP/Sony 内嵌镜头校正（含 `0x7037` 修复）、白平衡、基础影调（去雾/清晰度/纹理按近似标注）、色调曲线、混色器/点颜色/颜色分级、裁剪拉直与几何、细节基础（锐化/传统降噪）、效果（暗角/颗粒）、相机校准、前后对比、导出。
   - **后置/不承诺（T3–T4）**：局部蒙版、HDR 编辑导出、AI 降噪（含 `.acr` 线性基底注入，待交互对照闭合后再评估）、AI 选区/移除、镜头模糊、超分、旧 PV2003/2010；遇到含未渲染且影响画面的 ACR 高级字段时默认只读并需显式确认才解锁编辑。

---

## 2. B0–B4 架构落点规划

| 层级 | 模块 / 命名空间 | 职责边界 |
|---|---|---|
| **B1** | `PhotoViewer.Core.Storage.IO` | 进程级物理 `StorageItemId` 事务写锁，供 `RatingService`、`RatingSyncExecutor` 与 `Exif` sidecar 调色写入器三方共享，消除并发原子替换导致的跨 inode 覆盖风险。 |
| **B1** | `PhotoViewer.Core.Exif` | 统一承载全部 XMP 读写职责：在保留现有评分最小区间原位写（`ContainerRatingStore`）的同时，新增 sidecar 调色读写与原子事务器，杜绝双 XMP 写入入口。 |
| **B1** | `PhotoViewer.Core.RawDevelop` | 纯 C# DCP 语义指纹 / LCP MD5 校验、Profile 目录与备份迁移包索引、`RawDevelopRecipe` 不可变配方模型、支持状态分类、原生引擎窄端口（`IRawDevelopEngine`）与 `IMemoryClient` 纳管适配器。 |
| **B2** | `PhotoViewer.Core.RawDevelop.Session`（或归入 B2 编排层） | 编辑会话编排（Undo/Redo、Before/After、滑块防抖与最新生效、取消、100% 局部与代理一致）、独占导出队列、写盘后向 `SessionMetadataCache` / `IoMetadataCacheDatabase` / `RatingSidecarIndex` 的失效扇出。 |
| **B3** | `PhotoViewer.ViewModels.RawDevelop` + `ViewModels.Hosting` | 独立叶节点视图模型（零反向依赖 `ViewModels.Main`）；`ViewModels.Hosting` 新增 `IRawDevelopWindowPresenter` 宿主端口，与设置/工具窗体通道同构。 |
| **B4** | 原生引擎封装层（`pvrawdevelop`）+ 桌面头工程 | 可控 Fork 的 Rust `rawmakase-core` + 窄 C ABI 封装（全入口 `catch_unwind` 拦截），先落地 macOS 原生库与独立窗口，Windows 通过 `RD-M2` DX12 PoC 门禁后并行跟进。 |

> 最终命名空间划分在 `RD-M0` 锁定后同步登记到 [ArchitectureDependencyChecks.cs](../Tools/CoreContractCheck/ArchitectureDependencyChecks.cs) 与 [docs/backend-architecture.md](../docs/backend-architecture.md)。

---

## 3. 总览路线图（`RD-M0` – `RD-M5`）

| 阶段 | 主题 | 核心交付 | 目标平台 | 状态 |
|---|---|---|---|---|
| **RD-M0** | 前置契约、合规与 UI 报审锁定 | 拍板 D1–D7 架构/规范/合规决策、单列窗口 UI 行为报审、修订 `SCOPE-05` 与 `Design/backend/`、补验 ACR 交互 Done 写回 | 共享规范 | 进行中：规范、新建基线 ACR 读取与合规实施已过，ACR Done 待收口 |
| **RD-M1** | XMP 互通、指纹与并发底座 | 物理 `StorageId` 事务锁、纯 C# DCP/LCP 校验、`Core.Exif` 补丁式/安全序列化 XMP 读写器与完整新建基线、仓库内可复现测试集 | 共享纯 C# | 完成 |
| **RD-M2** | Rust Fork、F16 输出与双端准入 | 解决 GPL-3.0 两表合规、Sony `0x7037` 修复、CPU+GPU F16/P3 输出、全 `catch_unwind` C ABI、Windows DX12 准入 PoC、多品牌量化像素回归 | macOS（Windows 过 PoC 准入） | 完成（macOS；Windows DX12 PoC 未实证） |
| **RD-M3** | 共享会话、内存纳管与无头闭环 | `IMemoryClient` 纳管（Apple `phys_footprint` 口径）、`IFileMaterializer` 衔接、编辑会话与导出队列、独立 VM 与无头集成测试 | 共享 B1–B3 | 完成 |
| **RD-M4** | 桌面端独立调色窗口 | macOS 独立原生窗（Windows 若过 `RD-M2` 门禁则并行，否则单列跟进）+ F16 广色域画布 + 设置页 Profile 导入；按 `M4a` → `M4b` 分批开放 | macOS（Windows 条件并行） | 待启动 |
| **RD-M5** | 移动端延伸与高阶演进 | iPadOS / Android 真机内存与 Vulkan/SAF 验收、移动端全屏模态 UI 设计；按需评估共享纹理、局部蒙版、HDR、`.acr` 基底 | iPadOS / Android / 全端 | 待规划 |

---

## 4. `RD-M0` 前置决策与 UI 行为报审

### 4.1 必须拍板的 7 项契约与合规决策（D1–D7）

| 决策项 | 需拍板问题 | 推荐方向 |
|---|---|---|
| **D1：产品边界与 `SCOPE-05` 修订** | [SCOPE-05](../Design/spec/scope.md) 现规定“只浏览与评分，不提供导出与越界改文件”。引入独立调色窗口与导出是对产品边界的整体扩展。 | 正式修订 `SCOPE-05` 并新立 `SCOPE` 条目：主屏维持只浏览与评分；仅在独立调色窗口中用户显式触发时，允许创建/更新 RAW sidecar 及导出新副本（绝不修改原 RAW）。 |
| **D2：Rating 播种与缺失冲突** | 新建 `.xmp` 时是否自动播种当前内嵌 Rating？遇到缺 Rating 的外部 ACR sidecar（实测 5/5 无法原位插入）如何协作？ | **已定**：新建 `.xmp` 在物理锁内播种当前内嵌 Rating；已有缺 Rating 的 ACR sidecar 在调色保存时保持缺失与冲突状态，不借整包序列化隐式补齐。 |
| **D3：XMP 写入策略与归属** | 写入器归 `Core.Exif` 后，采用何种写入方式确保不破坏既有评分原位写？ | **已定**：采用保留未知节点语义、空白与处理指令的受控 XML 序列化；强制在 `xmp:Rating` 后保留固定空白余量（≥2 空格）并以 `XmpRatingSpanLocator.TrySetValue` 做 `-1 ↔ 5` 双向预演为写前硬门禁。评分仍只走既有最小区间原位写。 |
| **D4：不支持 ACR 字段的编辑保护** | 遇到含 AI 蒙版、AI 移除、镜头模糊、未闭合 `.acr` 等“未渲染且影响画面”的 sidecar 时，是否允许直接覆盖保存？ | **默认以只读预览态进入**，屏蔽滑块修改；用户显式确认“已知部分 ACR 效果当前未渲染，保存时将原样保留”后才解锁编辑，防止盲调回 ACR 叠蒙版后画面跑偏。 |
| **D5：新建 sidecar 完整基线与 `crs:Version`** | 新建照片 sidecar 缺字段会导致不同电脑的 ACR 套用各自默认配置，引发观感漂移。 | **已定**：新建 sidecar 写出完整确定性基线（`ProcessVersion="15.4"`、`HasSettings="True"`、`AlreadyApplied="False"`、`RawFileName`、显式 `CameraProfile`/`Look`、白平衡、基础滑块显式零值、镜头开关等），不写虚假 `crs:Version`。ACR 19 已正确读取 Adobe Color、5400 K/+14 与零值滑块；原生 Done 写回仍待交互环境验收。 |
| **D6：GPL-3.0 合规收口（DNG SDK 衍生实现与配置条款）** | `rawmakase-model` 含 `Adobe-DNG-SDK.txt`（§5/§8 与 GPL-3.0 §7 冲突风险）的 `temperature.rs` 与 `dng_tone.rs`；纯 C# DCP 指纹原型同样逐块参考 DNG SDK 实现，需纳入同一审计；另需明确用户配置文件迁移的合规声明边界。 | **首选净室替换**：色温采用 BSD-3 Colour Developers Robertson 数据；默认影调使用 DCP 自带曲线，缺失时用公开 sRGB 曲线并标近似；DCP 指纹按 [净室实施计划](raw-develop-dcp-fingerprint-clean-room.md) 从公开格式与黑盒行为重建，不搬入既有原型。独立进程隔离 `pvrawdevelop` 作为后备。产品只提供中立的本地路径导入与用户自行备份工具。 |
| **D7：首期格式与平台写范围** | 首期是否限定专有 RAW 的本地 `.xmp` sidecar，主屏不加任何调色标识与渲染，Android SAF 首期只读？ | 是。主屏零侵入、不改 `EXIF-05` 主屏像素缓存热路径；JPEG/DNG 内嵌 `crs:` 写入与 Android SAF 写回后置单列。 |

### 4.2 UI 行为改动报审清单（`RD-M0` 单独确认）

以下为首期拟引入的全部用户可见 UI 状态（遵循零解释性文字原则，具体视觉令牌待 `RD-M4` 前入 `Design/spec/raw-develop.md`）：

| 场景 / 触发条件 | 显示位置 | 显示内容与交互 |
|---|---|---|
| 主屏浏览含 `.xmp` 调色的照片 | 主屏 | **首期无任何新增显示内容或控件**（消除与“主屏零侵入”的冲突）。 |
| 进入独立调色窗口 | 主屏菜单 / 控制栏 / 快捷键 | 单个显式入口图标/菜单项（仅支持平台与支持格式可见，遵守 `SCOPE-01`）。 |
| 当前照片 `.xmp` 含未渲染且影响画面的 ACR 高级字段（AI 蒙版/移除/镜头模糊/`.acr`） | 调色窗口顶/底状态位 | 单个只读锁/兼容警告图标（点击展开仅列字段类别清单 + 解锁编辑确认按钮）；未解锁前参数控件处于只读态。 |
| 当前照片缺失指定 Adobe DCP/LCP，已回退至 `RAWmakase Color` 或 Lensfun | 配置文件 / 光学面板标题旁 | 实际生效配置名 + 轻量回退状态图标（点击可跳转设置页导入本地配置），不冒充 Adobe 配置名。 |
| 当前滑块属近似拟合算子（去雾/清晰度/纹理） | 仅内部状态与诊断记录 | UI 滑块本身不堆砌解释性提示语；诊断/验收口径明确标为 `Approximated`。 |

---

## 5. 各阶段交付与量化验收门禁

### `RD-M0`：前置契约、合规与 UI 报审锁定
- **交付**：完成 D1–D7 拍板与 §4.2 UI 报审；更新 `Design/spec/` 与 `Design/backend/`；完成 1 次人工 ACR 19.0 交互 **Done** 写回核验。
- **验收门禁**：规范修订无内部矛盾；人工 ACR Done 写回验证留存证据。

### `RD-M1`：XMP 互通、指纹与并发安全底座（纯 C#）
- **交付**：
  1. **进程级物理 `StorageId` 写锁**（`Core.Storage.IO`）：支持多目标排序加锁、可取消等待，统一接入 `RatingService`、`RatingSyncExecutor` 与新的 `Exif` 调色写入器（顺带清理 `RatingSyncExecutor` 新建回读失败残留缺口）。
  2. **纯 C# Profile 校验与目录管理**（`Core.RawDevelop`）：落地纯 BCL `CameraProfileDigest`（DCP 语义指纹）与 LCP 全文件 MD5 校验、本地导入索引与中立备份打包工具。
  3. **XMP sidecar 读写与原子事务器**（`Core.Exif`）：
     - 实现 D3 选定写入方案与 D5 完整新建基线；保留未知命名空间、`Table_*`、`FilterList`、`CompatibleVersion`、`OriginalInstanceDigest`；
     - 写前内存硬自检（C14N 非目标节点全等、`Table_*` SHA-256 不变、`XmpRatingReader` 一致、`XmpRatingSpanLocator.TrySetValue` `-1 ↔ 5` 双向预演通过）；
     - 本地原子替换（`AtomicWriteAsync` / `CreateFileWithContentAsync`）+ `DiskWriteTracker` 不可取消物理段 + 写后新句柄回读。
  4. **仓库内可复现测试集**：将脱敏/开源 XMP 样本、合成 DCP 边界样本与回归脚本收进仓库 `Fixtures/` 与 `Tools/CoreContractCheck/`（不再依赖外部 `~/Git/TEST/ACRResearch` 绝对路径）。
- **验收门禁**：
  - 双版（`ai` / `standard`）`CoreContractCheck` **0 FAIL**；
  - 既有评分全套契约与星级同步回归 100% 通过；
  - 并发压测下评分原位写与调色原子写 0 覆盖、0 跨 inode 损坏、0 Rating 空白破坏。

### `RD-M2`：Rust Fork、F16 输出与桌面双端准入
- **前置准入门（Windows）**：在进入 Windows 正式开发前，先跑通 Windows `rawmakase-core`（`gpu-dx12`）最小冒烟 PoC（编译、DX12 渲染、热滑块延迟、内存释放）。若 Windows 未通过该门禁，`RD-M4` 首期收窄为仅交付 macOS。
- **交付**：
  1. **GPL-3.0 合规落地**：按 D6 净室路线替换两张 DNG SDK 表并补充完整第三方许可清单；色温使用 BSD-3 Robertson 数据，缺失 DCP ToneCurve 的 sRGB 回退显式归类 `Approximated` 并做像素门禁。
  2. **可控 Fork 改造**：
     - 合入 Sony `0x7037` 重复末值填充修复（含回归 fixture）；
     - 改造 CPU 与 GPU 管线支持显式 `RenderOutputSpec`，输出 **线性 scRGB `Rgba16Float` / Display P3 16-bit**（在线性 sRGB 后、裁剪与传递编码前转换）。
  3. **窄 C ABI 封装（`pvrawdevelop`）**：
     - 暴露 `Context / Photo / Image / Renderer / Export / Cancel` 不透明句柄与零 Base64 像素读回；
     - **强制 FFI 异常安全**：所有 `extern "C"` 导出函数入口一律使用 `std::panic::catch_unwind` 拦截并映射为稳定 C 错误码，严禁任何 panic 穿过 FFI 边界；
     - Rust crate 构建统一 `opt-level >= 1`，显式释放序列为 `取消在途 → drop Renderer → drop Image → 帧 → Photo → Context`。
  4. **多品牌回归语料与工具入库**：在开源 CC0 语料（如 `raw.pixls.us`）上补齐 Sony、Canon、Nikon、Fujifilm（X-Trans）及含蒙版/AI 表样本的基线指标 JSON 与复跑工具（私有照片与 Adobe 文件不入库）。
  5. **近似曲线边界**：缺失 `ProfileToneCurve` 的公开 sRGB 回退显式归类 `Approximated`；普通增亮曲线的 HDR 扩展返回不支持，保留 DNG 1.7 Overrange 与非增亮曲线，HDR 编辑归 `RD-M5` 评估。
- **量化验收门禁**：
  - **原厂对照像素门禁**（同 DCP/Look/镜头对齐条件，仅 `Native` 曲线可标 `VerifiedAgainstACR`）：
    - 几何对齐样本（中位位移 ≤ 0.5 px）：默认与常规调色 **mean ΔE00 ≤ 1.5、p95 ΔE00 ≤ 3.0**（此线同时作为 `VerifiedAgainstACR` 标记的量化准入标准）；`Approximated` 配置不标该能力，另记 ACR 实测差，不以 CPU/GPU 一致性冒充原厂一致性；
    - 含镜头重映射样本（如 Sony `0x7037` 补丁样本）：相对 ACR 中位几何位移 **≤ 1.5 px**，滑块增量线性 **MAE ≤ 0.015**；
    - 近似算子（Clarity / Dehaze / Texture 极值）：显式归类 `Approximated`，回归误差不劣于基线 +10%。
  - **F16 广色域与一致性**：线性 F16 保留 >1.0 高光与负值；CPU vs GPU 像素误差 **mean |Δ| ≤ 1e-3**。
  - **性能与内存门禁**：
    - macOS Metal / Windows DX12 Fit(2048) 热滑块中位延迟 **≤ 50 ms**；
    - 完整释放链执行后，macOS `phys_footprint` / Windows 进程工作集回落至初始基线 + 50 MiB 以内；
    - 人为触发 Rust 内部 panic 测试时，C ABI 稳定返回错误码、.NET 进程 0 崩溃。
- **macOS 验收结果**：`Tools/RawDevelopNativeCheck` 在 Sony / Canon / Nikon / Fujifilm 真实 RAW 上均通过，三种输出均确认真实 GPU 参与；Fit(2048) 热滑块中位 19.41–23.94 ms，CPU/GPU mean |Δ| ≤ 2.97e-7，释放后 `phys_footprint` 增量 −0.27–0.92 MiB；上游色彩套件 23 PASS / 0 FAIL，项目双版契约与 Windows 类型检查通过。量化来源与指标入库 `Fixtures/rawdevelop/macos-m2-baseline.json`。Windows DX12 仍需 Windows 本机执行同一门禁。
- **ACR 对照边界**：Adobe Color 的基础 DCP 未携带 `ProfileToneCurve`，按 D6 走 sRGB `Approximated`；实测默认与调色 sidecar 未达到 `VerifiedAgainstACR` 阈值，结果同基线 JSON 如实登记，不宣称通过原厂等价验收。

### `RD-M3`：共享会话层、内存纳管与缓存协同（B1–B3）
- **交付**：
  1. **内存与存储纳管（B1 `Core.RawDevelop`）**：封装 `IMemoryClient` 接入 `MemoryGovernor`（Apple 端走 `phys_footprint` 口径；压力升高时经专用 Rust worker 非阻塞触发 `drop Renderer` 优先回收 ~1 GiB+）；非本地/USB 介质经 `IFileMaterializer` 只读物化，租约覆盖引擎持有期。
  2. **编辑会话与导出管线（B2）**：单窗多图切换、Undo/Redo、Before/After、滑块最新生效防抖、100% 局部与代理一致、D4 只读保护状态机、独占后台导出队列（JPEG / 16-bit TIFF + ICC / EXIF、可取消、不污染 LRU 缓存）。
  3. **缓存失效扇出**：sidecar 落盘成功后失效 `SessionMetadataCache` / `IoMetadataCacheDatabase`，推进 `RatingSidecarIndex`，带代际守卫刷新主屏组来源状态。
  4. **独立视图模型与宿主端口（B3）**：`ViewModels.RawDevelop`（零反向依赖 `ViewModels.Main`）+ `IRawDevelopWindowPresenter`。
- **验收门禁**：无头集成测试全通（开 ARW → 读 XMP → 只读检查 → 调参数 → F16 渲染 → 写回 XMP → 导出 → 关会话内存归零）；`CoreContractCheck` 双版 0 FAIL。
- **验收结果**：双版契约 standard 4735 / AI 4771 PASS、0 FAIL，Windows 类型检查通过；生产原生会话双版 10 项全过。保存仅写打开后真实增量，原 `CameraProfile` 与全部非目标标量保留，无 XMP 标量映射的参数变更明确拒绝；无 sidecar 新建、取消关闭、FIFO 快照导出、真实物化只读与租约释放均通过。Full 与中心 64×48 Region mean |Δ| 2.384e-7；生产会话释放后 `phys_footprint` 增量 0.09–0.13 MiB。AI 开关关闭时默认 Amount 不阻断导出，启用时明确拒绝。

### `RD-M4`：桌面端独立调色窗口（UI 迭代落地）
> 具体控件布局、令牌与交互规范在进入本阶段前补齐 `Design/spec/raw-develop.md` 后实施。

- **平台范围**：macOS 必选；Windows 仅在通过 `RD-M2` DX12 PoC 门禁后并行，否则顺延至独立子阶段。
- **窗口底座**：独立原生窗 + F16 广色域画布 + 缩放/100%/直方图/前后对比 + 可选底部胶片条 + 完成/取消/导出 + 设置页本地 Profile 导入。
- **`RD-M4a`（核心闭环首版）**：配置文件、白平衡、基础影调、光学镜头校正、裁剪拉直与几何、细节基础（锐化/传统降噪）、导出与 XMP 写回。
- **`RD-M4b`（色彩进阶与预设）**：色调曲线、混色器（HSL/黑白）、点颜色、颜色分级、效果（暗角/颗粒）、相机校准、预设与自动影调/白平衡。
- **验收门禁**：热滑块流畅（≤ 50 ms）、关窗内存回落至基线、零解释性 UI 文案、未落地能力零占位、主屏零侵入。

### `RD-M5`：移动端延伸与高阶演进（后置）
- **移动端真机与小屏设计**：
  - iPadOS：`staticlib` + NativeAOT + 8 MiB 栈与 jetsam 峰值摸底、全屏模态交互设计；
  - Android：加载已编通的 `aarch64-linux-android`（CPU ~20.5 MiB / Vulkan ~21.8 MiB）真机实测与 SAF 只读物化闭环。
- **高阶能力按需评估**：Metal 同设备纹理零拷贝、Windows DX12 ↔ D3D11 跨 API 共享句柄、局部蒙版、HDR 编辑导出、以及条件闭合后的 `.acr` 线性基底注入或可选本地 AI 降噪。
