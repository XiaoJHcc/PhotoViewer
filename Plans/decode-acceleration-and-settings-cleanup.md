# 解码硬件加速与设置页精简计划

> 定位：以**全品牌手机/相机拍摄的 JPG 与 HEIF** 为核心优化对象，**RAW** 保持良好支持但列为次要；**移动端（iOS / Android）省电防热优先、速度其次**，**桌面端（macOS / Windows）纯速度优先**。
> 本计划分两部分：先清理与现状脱节的设置项与预载细节，再分阶段推进 Android 与 Windows 的硬解 / GPU 着色器加速。

---

## 1. 背景与目标

当前四端主图解码均已收口至 `IPresentationImageDecoder`，呈现以下不对称现状：

| 平台 | 优化目标 | 现状 | 主要缺口 |
|---|---|---|---|
| **macOS** | 纯速度 | ImageIO（Apple 媒体引擎硬解 HEVC）+ GPU `CIContext` + `CIRawFilter` GPU | 已接近最优，无需重构解码引擎 |
| **iOS / iPadOS** | 省电 > 速度 | ImageIO（Apple 媒体引擎硬解）+ 按压力降 8 位 P3 + `CIRawFilter` GPU | 已接近最优，需收紧默认后台预载功耗 |
| **Windows** | **纯速度** | 全格式纯 CPU（`pvhevc` 多核、`SkiaImageCodec`、WIC RAW + CPU 转 F16/缩图） | 1. 4:2:0/部分 4:2:2 HEIF 未利用 GPU VPU 硬解（轻薄本 CPU 慢）；<br>2. CPU 端整图转 8 B/px `RgbaF16` 与缩图带来额外耗时和双倍上传带宽 |
| **Android** | **省电 > 速度** | 全格式纯 CPU（连手机 4:2:0 `.heic` 都在多核跑 `libpvhevc` + CPU `YuvImageConverter`） | 1. 90%+ 手机/相机 4:2:0 HEIF 未走 SoC VPU 硬解，功耗与发热高；<br>2. CPU 做 YUV→P3 与展宽 Mitchell 缩图使代理耗时反而高于 Full（~80–150 ms 额外开销） |

### 画质与兼容红线

1. 不降低 [IMAGE-03](../Design/spec/image.md) 的 1.0× FitExact 代理锐度与物理 100% 全分辨率门槛。
2. 广色域（Display P3 / 线性 scRGB）、10bit 源不先量化、容器旋转/镜像（`irot`/`imir`）与现有 CPU 参考链路一致（色差验收线：8 位平均差 ≤ 1/255，F16 平均差 ≤ 0.003）。
3. 绝不回退到存在已知色彩缺陷的系统黑盒（如 Android `BitmapFactory` 解 HEIF 的 P3 灰阶偏差）。
4. 硬件解码只作加速层：探测不支持、驱动异常、AVIF 或含 `iovl`/`clap`/PQ/HLG 等特殊容器一律无感回退至 `FastHeifDecoder` CPU 或 `LibHeifColorDecoder`。

---

## 2. UI 行为改动（需审批）

本节仅涉及设置窗口「文件」页（[SETTINGS-06](../Design/spec/settings.md#settings-06-文件页--必须)），主窗口无新增或变更控件，不新增解释性文案，也不暴露“硬件加速开关”。

### 2.1 合并过时的双线程设置

- **变更前**：文件页「缓存与预加载」分组内并列显示两项步进器——「原生解码线程」与「软件解码线程」。
  - 现状中「原生解码线程」实际控制全格式共享后台调度器 `DecodeScheduler.MaxBackgroundParallelism`；「软件解码线程」在 macOS/iOS 彻底无效，在 Windows/Android 仅门控极罕见的 `libheif` 回落路径。
- **变更后**：
  - **显示条件**：四端文件页「缓存与预加载」分组内均**只显示 1 项**步进器，命名为「**后台解码线程**」（单位 `{N} 线程`）；原「软件解码线程」在四端全部移除。
  - **取值范围与默认值**（按“桌面速度 / 移动省电”分化）：
    - **macOS**：范围 `1–min(CPU核数, 8)`，默认按缓存内存比例缩放至上限（4 GB 及以上取上限）。
    - **Windows**：范围 `1–min(CPU核数, 8)`，默认 `min(clamp(核数 / 3, 2, 6), max(1, 缓存内存 GB))`。
    - **iOS / iPadOS**：范围 `1–min(CPU核数, 4)`，默认 `2`（省电优先）。
    - **Android**：范围 `1–min(CPU核数, 4)`，默认 `6 核及以上 2，否则 1`（省电防热优先）。
  - **持久化兼容（`SETTINGS-14`）**：维持 `schemaVersion = 2`，继续读写现有 JSON 字段 `NativePreloadParallelism` 以平滑承接用户配置；旧字段 `CpuPreloadParallelism` 读取时忽略、不再写出。`HeifLoader` 罕见的 `libheif` 回落并发由平台内部固定（移动端 `1`，桌面端 `min(2, 后台并发)`）。

### 2.2 保留 4 项预载设置并修正边界与移动端默认值

- **显示条件**：四端文件页均继续显示「下一张预载数量」「上一张预载数量」「列表滚动预载数量」「滚动预载延时」，控件语义与范围不变（`0–预载上限`，延时 `100–2000 ms` 步进 `100 ms`）。
- **行为修正**：
  - 「列表滚动预载数量」设为 `0` 时，停止滚动后**不再预载任何照片**（修复 `BitmapPrefetcher.PrefetchVisibleCenter` 中 `Math.Max(1, ...)` 导致设为 0 仍强制预载 1 张的缺陷）；「滚动预载延时」行仍保持可见，不动态增删行。
- **移动端默认窗口收敛（仅新装默认，不覆盖既有保存值）**：
  - 桌面端（macOS / Windows）：保持按缓存张数换算，30 张及以上默认 `10 / 5 / 5`。
  - 移动端自动缓存平台（iOS / Android）：默认改为 `5 / 3 / 3`（上限仍为 `10`，用户可手动调大），减少打开大文件夹后的后台耗电。

---

## 3. 分阶段实施方案

### 阶段 1：设置页精简与预载收口（四端）— 已完成（`9b0c772`）

1. **设计规范先行**：原地更新 [Design/spec/settings.md](../Design/spec/settings.md)、[Design/platforms.md](../Design/platforms.md) 与 [Design/status.md](../Design/status.md)。
2. **共享设置模型与调度**：
   - `SettingsViewModel.BitmapCache`、`SettingsDefaults`、`SettingsDocumentCodec`、`PerformanceBudget` 移除 UI 侧 `CpuPreloadParallelism` 绑定与默认值推导；补齐移动端默认预载窗口（`5 / 3 / 3`）；修正 `SettingsViewModel.BitmapCache.cs` 上下张注释倒置。
   - `BitmapPrefetcher.PrefetchVisibleCenter`：`VisibleCenterPreloadCount <= 0` 直接返回。
   - `HeifLoader` 按平台设置固定内部回落并发（移动端 1，桌面端 `min(2, NativePreloadParallelism)`）。
3. **四端设置 UI 与胶片栏小修**：
   - macOS（`MacSettingsUI.swift` / `MacNativeSettingsPresenter.cs`）、iOS（`iOSNativeSettingsPresenter.cs`）、Windows（`WindowsSettingsPages.File.cs`）、Android（`AndroidNativeSettingsPresenter.cs`）同步移除「软件解码线程」行并更新标题。
   - macOS（`MacMainWindow.cs`）与 iOS（`iOSFilmstripView.cs`）为 `ReportVisibleRange` 增加首尾索引去重，与 Windows / Android 一致，避免同一可见区间重复重置滚动防抖计时器。

### 阶段 2：Android 硬件加速（省电优先）— 核心代码与模拟器验收已完成（`a315932`），待广色域/VPU 真机实测

已完成并提交（`a315932`）：
- **共享 HEIF 硬件瓦片底座**：`YuvImageConverter` 新增 NV12/NV21/P010 半平面交错（`ChromaPixelStride = 2`）与高位对齐右移（`SampleShift = 6`）；新增 `IHeifHardwareTileDecoder` 并接入 `FastHeifDecoder`（硬件失败自动回退 `pvhevc` CPU）；`ColorEngine.ToDisplayEncoding` 支持透传源几何与方向；`CoreContractCheck` 新增 25 项硬件/半平面契约测试（合计 2445 PASS / 0 FAIL）。
- **Android 4:2:0 HEVC `MediaCodec` 常驻瓦片池**：新增 `AndroidHardwareHevcDecoder` 并接入 `AndroidNativeShell`（API 29+ 读系统硬件标志、严格排除软解器、8bit `YUV_420_888` / 10bit `YCBCR_P010` 逐帧核对、按 `(codecName, codedW, codedH, bitDepth, csdHash)` 常驻最多 2 实例、15 秒空闲或 `Caution+` 释放、4:2:2 与异常自动回退 `libpvhevc.so`）。
- **Android GLES 3.0 离屏 FBO 色域转换与 JPEG 零额外拷贝**：`AndroidPhotoRenderer` 新增预乘安全的离屏 FBO 着色器转换（sRGB / Display P3 / Adobe RGB 间转换直走 GPU，复杂 ICC/线性空间保留后台 CPU 准备）；`AndroidPresentationDecoder` 合并 JPEG 转换与几何透传。
- **本机验证结果**：Android Standard/AI Debug 均 0 错误 0 告警；`pv-api35` 模拟器实测 `perf` 74/74 PASS（24MP `DisplayP3 → sRGB` 离屏 FBO 转换 `submit=6.47–7.16 ms`、`maxDiff=1`）、`settings` 93/93 PASS、`color` 全部 105 项非 P3 表面检查（含 `P3 → sRGB` 预乘转换）通过。
- **待真机补验**：广色域真机完整 `color` 回归、带硬件 HEVC VPU 真机的 4:2:0 `.heic` 实测与 Release AOT 500 连翻压测；视真机 4:2:2 `.hif` 代理耗时决定是否进一步下沉 HEIF YUV 直传 GPU Shader（2A 深化项）。

分为两步，2A 零硬件碎片化风险且通吃全部格式，2B 进一步为 4:2:0 HEIF 引入 VPU 硬解。

#### 2A. GLES GPU 着色器后处理（HEIF YUV 直传 + JPG/RAW 色域转换卸载）
- **核心改动**：
  - 保留 `HeifContainer` 容器解析与 `FastHeifDecoder` 瓦片解码，但新增 **YUV 平面输出通道**（不经 CPU `YuvImageConverter` 转整幅 RGBA8）。
  - 在 `AndroidPhotoRenderer` 中增加 GLES 3.0 离屏渲染/直渲管线：上传 Y/U/V（或 NV12/P010）平面纹理，在片元着色器内一次完成色度上采样、nclx/BT.601/709/2020 矩阵、Display P3/sRGB 传递函数与 1.0× FitExact Mitchell 缩放（含 `irot`/`imir` 变换）。
  - 对无复杂 LUT ICC 的 JPG（`SkiaImageCodec` 输出 sRGB/源 RGB8）与 RAW（`libpvraw`），同样允许直接上传源 8 位像素并在 GPU Shader 完成目标色域映射与缩略（带复杂 LUT ICC 的图片继续走 CPU `ColorEngine` 兜底）。
- **预期收益**：
  - 所有 HEIF（含 4:2:2 `.hif` 与 4:2:0 `.heic`）省去 ~80–150 ms CPU 转换，代理不再慢于 Full；
  - CPU→GPU 上传体积与主线程上传时间明显下降，减少多核 CPU 峰值功耗。

#### 2B. HEIF 4:2:0 常驻 `AMediaCodec` VPU 硬解池
- **核心改动**：
  - 在 `PhotoViewer.Android/NativeSrc/` 新增薄 NDK C/C++ 模块（封装 `AMediaCodec` / `AMediaFormat`），复用现有 `HeifContainer` 拆出的单瓦片 HEVC Annex-B 码流，无需重写容器与色彩解析。
  - **硬件白名单与能力探测**：枚举 `video/hevc` 硬件解码器（显式排除 `c2.android.*` / `OMX.google.*` 等软解器），仅对 **8bit/10bit 4:2:0** 且瓦片尺寸在硬件声明范围内的 HEIF 启用；遇到 4:2:2（如索尼 `.hif`）、异常码流或任一解码错误，立即无缝回退 `libpvhevc.so` CPU 解码。
  - **常驻实例池**：按 `(tileW, tileH, bitDepth)` 缓存 1–2 个解码器实例，切图时同规格瓦片直接 `AMediaCodec_flush` 复用，避开重复建会话开销；空闲超时或 `Caution+` 内存压力时自动释放。
  - **低功耗闭环**：硬解输出的 `NV12` / `P010`（或 `AHardwareBuffer` 零拷贝纹理）直接对接 2A 的 GPU Shader，实现 **VPU 硬解 → GPU 渲染**，主核 CPU 基本不唤醒。
- **预期收益**：
  - 手机/相机 4:2:0 `.heic`（24–33MP）单张从 ~400–650 ms 降至 **~50–120 ms**，连续翻页功耗与机身温度显著下降。

### 阶段 3：Windows 硬件加速（纯速度优先）— 已完成

已完成并经 Windows 真机（RTX 4080）验收：
- **3A（D3D11 着色器线性化、8 位直传与并行 FitExact 缩放）**：
  - 新增 `WindowsGpuColor`，对标准矩阵空间（sRGB / Display P3 / Adobe RGB）及严格校验的矩阵+TRC ICC（无 LUT 标签、三通道 TRC 同源且采样表与 7 参数曲线误差 ≤ 0.001）生成 D3D11 线性化契约；复杂 LUT ICC 自动回退 CPU `ColorEngine.ToScRgb16`。
  - `WindowsPresentationEncodingPolicy` 默认协商 `PixelEncoding.Rgba8`；`SkiaImageCodec` 支持直出 `Rgba8` 及大图（≥1 MP）多核并行水平行带 Mitchell 精确缩放（与单线程 Skia 逐像素一致，保留 1.0× FitExact）；`WindowsRawDecoder` 支持直出 `32bppRGBA`，`WindowsPresentationDecoder` 对可 GPU 线性化的 WIC RAW 跳过 CPU 精缩与 F16 转换，直接移交全分辨率 8 位源并与 Full 共享同一实例与纹理。
  - `WindowsPhotoView` 放开可 GPU 线性化的 `Rgba8` 纹理（4 B/px 显存与暂存上传；sRGB/Display P3 走硬件 `R8G8B8A8_UNORM_SRGB` 线性 mipmap，Adobe RGB/自定义参数 TRC 走 `R8G8B8A8_UNORM` + 7 参数 TRC），`PSMain` 缩小态在单层 mip 上执行线性光域 4×4 Mitchell–Netravali 重建（含 EXIF 5–8 方向宽高交换校正）；空纹理按 `(width, height, format)` 隔离复用；`WindowsNavigator` 同步适配 `Rgba8`/`RgbaF16` 源帧。
- **3B（HEIF 常驻 `D3D11VA` 硬件解码池与显存内零拷贝拼接）**：
  - `PhotoViewer.Windows/NativeSrc/pvhevc/` 新增 `pvhevc_d3d11va.c` 并在 `build-native-windows-hevc.ps1` 启用官方 FFmpeg 8.1.3 `--enable-d3d11va --enable-hwaccel=hevc_d3d11va --enable-hwaccel=hevc_d3d11va2`（LGPL 2.1+，零新增非系统 DLL 依赖，体积仅增 66 KB）；`pv_d3d11_get_format` 白名单放行 `Main` / `Main 10` / `Main Still Picture`（配合 `AV_HWACCEL_FLAG_ALLOW_PROFILE_MISMATCH`）并严格拒绝软解回退。
  - 共享层新增可选整图硬解接口 `IHeifHardwareImageDecoder` 并接入 `FastHeifDecoder`；Windows 新增 `WindowsHardwareHevcDecoder`（强制 MTA 套间建后台 D3D11 设备、`ID3D11VideoDevice::CheckVideoDecoderFormat` 实测 `NV12`/`P010`、按 `(tileW, tileH, bitDepth)` 常驻最多 2 会话、15 秒空闲与 `Caution+` 释放、显存内完成瓦片拼接 + YCbCr/nclx/ICC 转换 + 两遍可分离 Mitchell 缩放 + 仅回读目标尺寸）；4:2:2（索尼 `.hif`）与 12-bit 等 FFmpeg D3D11VA 不支持的档位干净回退 `pvhevc.dll` 多核 CPU。
- **本机验证结果**：
  - `PhotoViewer.Windows`（`standard` Debug/Release、`ai` Debug）均 0 错误、0 新增告警；`SettingsDefaultsCheck` ALL PASS。
  - `--pv-native-color` 全 PASS：4 组 JPEG（sRGB / P3 ICC / Adobe ICC / Untagged Adobe）`Rgba8` GPU 回读与 CPU F16 参考差 ≤ 0.003；4:2:0 `.heic` 命中 D3D11VA 整图硬解，与 CPU `pvhevc` 全图平均 F16 差 `0.001068–0.001248`（≤ 0.003）；WIC RAW 8 位冷代理直出全分辨率且被 Full 零开销复用；RAW 顶替预览 `Rgba8` 上屏通过。
  - `--pv-native-upload` 全 PASS：4000×3000 Display P3 `Rgba8` 后台暂存严格按 4 B/px（48 MB）分配且 GPU 中心像素精确匹配线性 P3 红；空纹理按格式隔离复用；FitExact 1.0× 与 1:1 整像素吸附全部通过。
  - Release 性能与压测：真实相机 33MP/26MP `.ARW` 冷代理中位从 `2021.9 ms` 降至 `1197.7 ms`（降幅 `824.2 ms` ≥ 300 ms），`rawMatch` 6/6 逐字节一致；真实 10-bit 4:2:2 `.HIF` 6/6 干净回退 `pvhevc.dll`；4:2:0 `.heic` 稳态 `2.7–11.4 ms`；24MP 广色域 JPEG 5K FitExact 代理从 `632.5 ms` 降至 `210.1 ms`；`D:\PhotoTest` 三模式 Release 压测（`sequential` / `ab` / `browse`）全 exit=0 无回归。
  - 说明：`--pv-native-settings` 在本机 Windows 11 Build 26300 上命中既有 WinAppSDK `AppWindow.IsShownInSwitchers` `NotImplementedException`（其前序真实照片 `Rgba8` 解码已 PASS），`--pv-native-smoke` 标题栏屏幕取样依赖交互式桌面 DC（其前序导航图、满窗口 Full、文件栏亚克力 GPU 回读均已 PASS）。

### 阶段 4：Apple 端核验与四端统一回归 — 桌面/模拟器回归与文档同步已完成，仅余 Android 广色域/VPU 真机补验

- macOS / iOS 保持现有 ImageIO + `CIContext` + `CIRawFilter` 主链路，已承接阶段 1 设置精简与移动端省电默认值。
- **本机验证结果**：
  - `Tools/CoreContractCheck`（HEIF 硬件/YUV 契约项全部 PASS）、`Tools/SettingsDefaultsCheck`（ALL PASS）。
  - macOS Standard Debug 0 错误 0 告警；原生回归 `--pv-native-settings`、`--pv-native-texture-cache`、`--pv-native-filmstrip`、`--pv-native-layout` 全 PASS；`--pv-perf-probe` 跨 JPG / HEIC / ARW 夹具正常产出无回归。
  - iOS Standard Debug（`iossimulator-arm64`）0 错误 0 告警。
  - Windows Standard/AI 构建、色彩/上传原生验收与三模式 Release 压测（`sequential` / `ab` / `browse`）全通过。
- 已同步更新 [PhotoViewer/Core/Image/decode-pipeline.md](../PhotoViewer/Core/Image/decode-pipeline.md)、[Design/architecture.md](../Design/architecture.md)、[PhotoViewer.Windows/AGENTS.md](../PhotoViewer.Windows/AGENTS.md) 与 [Design/status.md](../Design/status.md)。

---

## 4. 明确不做的范围

- **不自研 RAW GPU 去马赛克引擎**：RAW 属次要目标，维护多相机型号的 Bayer/X-Trans 去马赛克与色彩科学投入产出比过低；保留 WIC / LibRaw / CIRawFilter，只做零色彩风险的 GPU 后处理加速。
- **不引入 N 卡专属 `nvJPEG` / CUDA**：避免单厂商绑定与重体积分发包；`libjpeg-turbo` + D3D11 Shader 已逼近磁盘 IO 速度。
- **不使用 Android `BitmapFactory` / `ImageDecoder` 解 HEIF**：规避厂商差异与 P3 灰阶失真。

---

## 5. 验收标准

| 阶段 | 必过验证 |
|---|---|
| **阶段 1（设置与预载）** | `Tools/CoreContractCheck`、`Tools/SettingsDefaultsCheck` 全通过；四端设置验收通过（含旧 `settings.json` 兼容读回、`VisibleCenterPreloadCount=0` 零触发验证）；四端构建 0 新增告警 |
| **阶段 2（Android）** | 1. 色彩对拍：iPhone/安卓 4:2:0 `.heic`、相机 4:2:2 `.hif`、P3/sRGB JPG、ARW 在新路径与旧 CPU 参考之间平均像素差 ≤ 1/255，方向 6/8 全部正确；<br>2. 性能与功耗：真机 Release AOT 4:2:0 `.heic` 单张 ≤ 120 ms（较 CPU 提速 ≥ 3×），4:2:2 `.hif` 代理耗时不再高于 Full；500 连翻全程 Normal、零 OOM/SIGSEGV、无异常热降频 |
| **阶段 3（Windows）** | 1. 色彩对拍：4:2:0 `.heic`、4:2:2 `.hif`、P3/AdobeRGB/sRGB JPG、ARW 与现有 F16 参考平均差 ≤ 0.003；<br>2. 性能：支持硬解的 HEIF 稳态 ≤ 60 ms/张；WIC RAW 冷代理较基线下降 ≥ 300 ms；JPG 代理 ≤ 60 ms；不支持硬解的档位验证干净回退 `pvhevc.dll`；`--pv-native-smoke/settings/color/upload` 全 PASS |
| **阶段 4（全端）** | 四端 `Design/status.md` 状态回填完整；压测 `sequential` / `ab` / `browse` 均无回归 |
