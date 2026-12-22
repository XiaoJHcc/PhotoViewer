# Adobe Camera Raw 算法提炼与 XMP 互通调研

## 结论与推荐路线

这条需求可以落地，最现实的路线是：**XMP 互操作独立实现，RAW 开发优先复用 RAWmakase 的完整管线，Adobe DCP/LCP 由用户导入，DCP 语义指纹使用已验证的纯 C# 实现，DNG opcode 按实际格式需求补齐，`.acr` 只作为仍在验证色彩与混合边界的可选 AI 结果输入。**

不建议从通用曝光、曲线和 HSL 公式开始自写一套“看起来像 Camera Raw”的滤镜。Camera Raw 的效果取决于 RAW 解码、相机矩阵、逐机身白平衡校准、DCP LookTable、处理阶段顺序、照片统计和局部算子；只复制滑块公式无法得到相同结果。

| 目标 | 可行路线 | 实测结论 |
|---|---|---|
| 常用 XMP 调色字段读写 | .NET namespace-aware 编辑，保留未知节点 | ACR 19.0 实开与复读均接受修改值；A6703217 的 AI 表明文、FilterList 和 CompatibleVersion 在 .NET 微调前后保留；ACR 原生 sidecar 写回仍待交互环境验收 |
| 曝光、对比、色温、HSL | 固定 RAWmakase 版本的完整实现 | Sony ARW 已实际渲染并对照 ACR 19.0；干净几何样本的默认/实际 sidecar 与滑块增量均有量化结果 |
| 去雾、清晰度、Texture | 复用其实测模型和查找表；简单替代只做近似 | 已有公式、源码和实测误差；不是 Adobe 官方公式 |
| Adobe 镜头校正 | LCP/ACM + RAW 内嵌表 + DNG opcode 分路 | ACR 19.0 证实应用 Sony 内嵌畸变表；重复末值补丁把四份样本的中位几何差降至约 1 px，仍有残差 |
| Lensfun 回退 | 社区独立校准，不宣称 ACR 等同 | 已安装数据库；样本镜头有畸变/TCA/暗角条目 |
| `.acr` AI 数据 | 解析私有头、分块 JXL、内容索引 | 已证实为 sRGB 曲线编码的线性 RGB、未乘白平衡的相机通道尺度、镜头关闭几何；精确原色矩阵和 BlendParams 混合定律未闭合 |
| 与 Camera Raw 像素一致 | 以原厂导出作验收，不预设“完全一致” | 已生成 39 组 ACR 19.0 16-bit ProPhoto 参照；A7C02908 同设置默认 mean ΔE00 1.016，实际 sidecar 0.827 |
| DCP 语义指纹 | 纯 C# BCL 实现，不链接 DNG SDK | 官方 4439/4439、含合成边界总计 4476/4476 与 SDK 一致；RAWmakase 本身无 SDK 二进制依赖 |
| 四端原生接入 | 窄 C ABI + 显式像素/内存所有权 + 平台物化 | macOS P/Invoke 端到端通过，Android ARM64 CPU/Vulkan 交叉编译通过；移动真机与 iPadOS NativeAOT 待验 |

首选技术边界是 `rawmakase-core`，而不是把各个算法零散翻译成 C#。它已有 RAW 解码、DCP、LCP、调色、XMP、CPU/GPU 渲染和导出，主体 MIT 许可。应固定 release/tag 或审查过的 commit，经过窄 FFI、UniFFI 或本地 worker 接入。Android 没有官方支持结论，必须单列 NDK 构建和验收，不能默认四端同时可用。

## 1. 证据基线

### 1.1 本地素材

`~/Git/TEST` 中有 Camera Raw 19.0 DMG/PKG、Sony ARW/HIF、5 份 XMP、2 份 `.acr`。样本覆盖 ILCE-6700 与 ILCE-7CM2。

5 份 XMP 均为 Camera Raw 18.2.2、`ProcessVersion="15.4"`，包含曝光、对比、高光/阴影、白/黑点、Texture、Clarity、Dehaze、Vibrance、Saturation、八色 HSL、镜头配置和透视。`CompatibleVersion="285212672"` 与 Denoise 表只出现在 A6703217/A6703221。样本还使用 `Adobe Standard` 底档加 `Adobe Color` Look。

安装包已成功解到 `/Users/xiaojh/Git/TEST/ACRResearch/unpacked/CameraRaw_19_0`：插件约 428 MB、配置约 2.2 GB，含 3652 个 LCP、4439 个 DCP。PKG 的 Adobe Developer ID、Apple 公证和插件签名均验证通过。样本指定的 Sony LCP、两台相机的 Adobe Standard DCP 和 Adobe Color XMP 均已找到并导入实验环境。

系统 `CC` 插件目录实际安装的是 Camera Raw 18.2.2 (2512)，19.0 (2794) 来自上述 PKG。原厂验收使用 `phase2/acr-gui/ps-clone` 的 APFS 隔离克隆加载 19.0，Camera Raw 日志和全部导出读回均确认版本；未改写 `/Applications` 原安装。宿主缺少辅助功能授权，因此采用可靠的非交互 `CameraRAWOpenOptions` 打开和导出，不把无法驱动的 ACR 交互对话框当作已验收路径。

### 1.2 实验目录

所有尝试集中在一个根目录：

- `/Users/xiaojh/Git/TEST/ACRResearch/evidence`：元数据、解码结果、补丁、测试摘要。
- `/Users/xiaojh/Git/TEST/ACRResearch/src`：XMP/ACR 探针、拼图程序、.NET 编辑器、DCP 指纹工具。
- `/Users/xiaojh/Git/TEST/ACRResearch/output`：渲染图、重建图、修改后的 sidecar、可执行工具。
- `/Users/xiaojh/Git/TEST/ACRResearch/external`：开源源码、发行包和构建目录。
- `/Users/xiaojh/Git/TEST/ACRResearch/runtime`：独立导入的 DCP/LCP、Lensfun 数据。
- `/Users/xiaojh/Git/TEST/ACRResearch/phase2`：原厂对照、独立指纹、FFI、Android、兜底配置与 sidecar 契约的可复跑实验。
- `/Users/xiaojh/Git/TEST/ACRResearch/evidence/phase2`：原厂指标、表格明文、全量指纹对照、内存时间序列和当前总索引。

`/Users/xiaojh/Git/TEST/ACRResearch/evidence/test-summary.json` 是一期测试总表，`evidence/phase2/phase2-summary.json` 是当前完整证据索引，任务 1–5 的分报告均从该文件链接。上游 Sony 临时补丁已恢复，RAWmakase clone 当前无源码改动；用于干净对照的未补丁/补丁二进制分别在 `phase2/acr-gui/cargo-target-unpatched` 与 `cargo-target-patched` 独立构建。一期 `external/rawmakase-target` 的旧二进制仍含 Sony 补丁，不能用作未补丁参照。

### 1.3 主要源码版本

- RAWmakase：0.14.0；源码审查和构建 commit `c98f08fdc77bea338380dcaae5da88f15f53cc7f`，MIT。
- RawTherapee：`ed85e6628fdc7a7ef305cb8c32c7075f70111abf`，GPL-3.0。
- darktable：`bc1c87af7a22fb3920799fa7f7a2e84f5dd9af70`，GPL-3.0。
- DNG SDK 镜像：`05481b6b67e8904ba66c465b3954a3414dfb0951`，含 DNG SDK 1.7.1、XMP 和 JXL。

## 2. Camera Raw 的真实处理链与调色算法

RAWmakase 的价值不只是“开源有一个去雾函数”，而是它用合成 DNG、线性 DCP 和 Camera Raw 18.6/18.7 的实际导出反测了阶段顺序。其公开误差同样是该项目语料上的结果，不代表 Adobe 官方公式或所有照片上的保证。

### 2.1 阶段顺序

当前实现的处理顺序是：

1. RAW 解码、去马赛克和高光恢复，位于相机 RGB。
2. 白平衡、相机矩阵、DCP HueSatMap 和 Camera Calibration。
3. Exposure 与 DNG 曝光斜坡，先在线性 Rec.2020，再转线性 ProPhoto。
4. Highlights、Shadows、Clarity、Dehaze、默认白点、Whites、Blacks，位于**未裁剪的线性 ProPhoto**。
5. RAW Saturation、DCP LookTable、增强 Look 的 HSV 表、RAW Vibrance、ProfileToneCurve 和 Look 曲线。
6. Contrast、Levels、参数/点曲线、HSL、Point Color、RGB Table、Color Grading 和输出色彩变换。

关键顺序证据：

- Contrast 在 Profile/Look 曲线之后；Whites 先于 Blacks，二者先于 Contrast。
- RAW Saturation 在 LookTable 前，Vibrance 在 LookTable 后、ProfileToneCurve 前。
- HSL 在基本曲线和点曲线之后。
- 晕影增益在线性相机空间，先于影调统计；几何重映射在采样链中执行。

源码入口：`rawmakase/docs/scene-tone-stage.md`、`tone-controls.md`、`color-mixer.md`、`lens-corrections.md`，以及 `crates/rawmakase-engine/src/develop/pipeline/`。

### 2.2 曝光、白点、黑点和对比

**Exposure** 的线性增益是 `2^(Exposure2012 + camera baseline exposure)`。随后不是简单截断，而是经过与传感器白点、照片最大值和曝光相关的白点滚降。默认黑点和 Whites/Blacks 使用实测表，且会随照片暗部统计和曝光变化。

**Contrast2012** 使用实测 S 曲线和 PV2012 的 C1 平滑、保色相割线算子。RAW 的 pivot 由曝光 0 时的 128 px 盒式缩小场景亮度决定，`Y = 0.299R + 0.587G + 0.114B`（Rec.601，保留负的黑位噪声）：

```text
lo = log2(min(Y > 1e-7))
hi = log2(max(Y))
gm = mean(log2(max(Y, 1e-5)))
t  = clamp((gm - lo) / (hi - lo), 0, 1)
pivot_linear = 0.18 * 2^(4 * (t - 0.5))
```

pivot 再作 sRGB 编码。该 pivot 与 ProfileToneCurve、Exposure、Dehaze、其它影调滑块和非负用户裁剪无关。项目文档报告的 Contrast +50 验证集 pooled median ΔE00 为 0.412，+100 为 0.499；这是实测拟合，不是 Adobe 公开公式。

### 2.3 Highlights、Shadows、Whites、Blacks

Highlights/Shadows 是局部算子：在 512 px 测量副本上，以 log2 亮度、局部 Laplacian base、照片直方图和成对交互模型计算增益。当前实现含实测 MLP 权重；两个滑块同向或反向设置时还有交互，不能分别计算后相加。

Whites/Blacks 主要使用 `white3.bin`、`white.bin`、`default_black.bin`、`blacks.bin` 等实测表。正 Whites 会依据传感器白点、照片高光分位数和动态范围伸展；部分负 Whites/正 Blacks 路径使用 `L255 = 0.25R + 0.50G + 0.25B` 的标量增益以保持色相。

因此，“高光就是压白、阴影就是提亮”的通用曲线只能作为简化实现，不能声称与 ACR 一致。

### 2.4 色温与 Tint

绝对 Kelvin/Tint 必须结合相机数据：

- DCP 的 Standard Light A / D65 ColorMatrix、ForwardMatrix 和 HueSatMap。
- RAW 的 AsShotNeutral 与厂商白平衡预设。
- 部分 Sony/Canon/Fujifilm/Olympus 机身的逐机身校准。
- DNG 的 AnalogBalance、BaselineExposure 和矩阵签名。

RAWmakase 的温度表改编了 DNG SDK `dng_temperature.cpp`，实际白平衡增益由 DCP 和相机校准共同决定。其公开统计中，521/539 张样本的 As Shot 落在 Camera Raw 的显示取整范围（50 K / 1 Tint）；加入 Olympus/OM System 后为 530/538。直接把 5300 K 映射成固定 RGB 系数无法保证与 ACR 相同。

### 2.5 八色 HSL、Saturation、Vibrance

八色 HSL 使用线性 ProPhoto HSV 的实测三维查找表：36 个色相 × 6 个饱和度 × 6 个明度，保存 Hue shift、log2 saturation factor、log2 value factor，再三线性插值。

- Hue 和正 Saturation 的强度线性缩放。
- 负 Saturation 按实际 saturation factor 线性缩放。
- Luminance 非线性：变暗强度约为 `|s|^1.6`，变亮约为 `|s|^0.79`。
- 多个滑块的改变可以叠加。

留出色块的 60 组 HSL 设置平均 ΔE00 为 0.15；项目语料的单/组合滑块约 0.64–1.42。蓝、紫覆盖相对较弱。

RAW Saturation 有解析形式，在线性 ProPhoto 中围绕亮度缩放色度：

```text
p = max(pro, 0)
Y = dot(p, [0.2880402, 0.7118741, 0.0000857])
w[c] = PRO_LUMA[c]
scale = max(1, max(p))
out[c] = max(0, Y + clamp((1 + saturation) * (p[c] - Y),
                         -scale * (1 - w[c]), +scale * (1 - w[c])))
```

RAW Vibrance 使用另一张 36 × 12 × 11 实测表，位于 LookTable 后、ProfileToneCurve 前。不能用普通 HSL saturation 统一替代。

### 2.6 Dehaze

当前路线采用暗通道大气模型，与 Camera Raw 二进制中的 `Dehaze…DarkChannel…` 函数名相互印证。实现要点：

- 空气光 A：最雾 0.17% 像素的逐通道中位数。
- 在 512 px 测量副本上，以 `log2(Y / Y_A)` 引导的宽联合双边滤波估计光深。
- 空间 sigma 为长边的 0.047，range sigma 为 2 EV，暗部衰减从 `Y = 0.003` 开始。
- A 随 Exposure 和局部影调增益同步变化。

正向去雾：

```text
J = (p - g*A) / max(1 - omega(s)*d, 0.28) + g*A
omega: (0,0), (0.2,0.23), (0.5,0.46), (1,0.88)
```

d 还会受 `min_c(p_c / (g*A_c))` 限制，减少边缘 clipping 和植被渗漏。

负向加雾：

```text
I = t*p + (1 - t)*(g*A)
t = exp(-kappa(|s|)*d)
kappa: (0,0), (0.25,0.50), (0.50,1.25), (0.75,2.30), (1,4.30)
```

验证集 median ΔE00：+100 约 1.93，−100 约 1.29；独立 holdout 的 +100 约 2.25。极暗场景的小亮源、暖色日落仍可能带偏空气光估计。

### 2.7 Clarity 与 Texture

正 Clarity 使用全深度局部 Laplacian base，将对数亮度变化拆成 `G_base(base) + G_pix(l)`，由 72 个描述子和 6 成员 SiLU ensemble 预测 48 节点单调曲线。负 Clarity 是另一套四尺度双边细节模型，空间尺度为长边的 0.4%、1.5%、5%、15%，range sigma 为 2 EV。

正 Clarity +100 的留出照片 median ΔE00 约 1.50；负 Clarity 约 0.83。区域尺度残差仍存在。

Texture 在 S3 之前，对相机 RGB 每通道的 log2 值建立六层 Laplacian 金字塔，弱细节比强边缘增强更多。其模型拟合正弦光栅和边缘，二维边缘 halo 仍约为 Camera Raw 的 1.5 倍。

这些实现可以作为完整复用或继续反测的基础；单独抽出“局部对比 = 原图 + a × (原图 − 模糊图)”不具备相同行为。

### 2.8 ACR 19.0 原厂像素对照

原厂参照由隔离克隆中的 Camera Raw 19.0 非交互导出，39/39 个任务均生成全尺寸 16-bit ProPhoto TIFF。CIEDE2000 实现通过 Sharma 样例及 colour-science 随机对照。以下比较统一使用 Adobe Standard + Adobe Color、As Shot WB 和明确记录的镜头/锐化/降噪条件；几何误差单列，不把错位造成的色差全部归因于调色公式。

| 样本与条件 | mean / median / p95 ΔE00 | 几何与解释 |
|---|---|---|
| A7C02908，中性默认 | 1.016 / 0.890 / 2.060 | 中位位移 0.023 px；无 Sony 重复填充问题 |
| A7C02908，实际 sidecar | 0.827 / 0.660 / 1.970 | 中位位移 0.015 px；滑块增量相关约 0.994 |
| A6703210，中性默认，补丁后 | 2.548 / 1.650 / 7.350 | 补丁前 mean 5.285；残差仍含约 1 px 几何差 |
| A6703210，实际 sidecar，补丁后 | 3.075 / 1.630 / 10.260 | 补丁前 mean 6.833 |
| A6703036，实际 sidecar，补丁后 | 3.456 / 2.510 / 9.500 | 补丁前 mean 7.480 |

滑块增量以两引擎各自的 `tuned-base` 线性 ProPhoto 差分比较，而不是只看默认图接近程度。A7C02908 的增量线性 MAE 为 0.00945、通道相关约 0.994；A6703210/A6703036 打补丁后的 MAE 为 0.01261/0.01339。A6703217/A6703221 因 RAWmakase 缺少 RawNIND 模型，只能报告明确的 no-AI 变体，不能冒充原 AI sidecar 的跨引擎误差。ACR 自身有/无 `.acr` 缓存的原厂 AI 导出逐像素一致。

完整条件、最坏区域、几何和增量数据见 `evidence/phase2/task1-metrics.json`、`task1-patched-default-actual-metrics.json` 与 `task1-task2-report.json`。

## 3. 镜头校正的深度路线

### 3.1 LCP 与 DNG opcode 是两种数据

LCP 是 `stCamera` namespace 的 XMP/RDF 参数，不含 DNG opcode。DNG SDK 没有 LCP 加载器，也不直接读取 ARW。正确分工是：

- ARW + sidecar/LCP：自行解析 LCP/ACM，或使用 RAWmakase/RawTherapee 的行为实现。
- DNG OpcodeList1/2/3：使用 DNG SDK 或兼容实现执行。
- Sony ARW 内嵌表：读取 raw SubIFD 的 `0x7032` 晕影、`0x7035` 色差、`0x7037` 畸变，与 LCP 的 `PreferMetadataDistort` 联合处理。

DNG 的三个阶段为：List1 在线性化前，List2 在线性化后，List3 在去马赛克后。SDK 已有 `WarpRectilinear`、`WarpRectilinear2`、`WarpFisheye`、`FixVignetteRadial`、`GainMap` 及采样实现。DNG SDK 已在本地连同 XMP/JXL 构建成功。

### 3.2 LCP/ACM 数学

LCP 以光学中心为基准，坐标单位通常是 `FocalLengthX × 默认裁剪长边`；未给定时用 `FocalLength × SensorFormatFactor / 36`。径向模型为：

```text
observed_scale = 1 + k1*r^2 + k2*r^4 + k3*r^6
```

红/蓝 Chromatic Model 以绿色通道为基准，使用各自的 ScaleFactor 和径向系数。

VignetteModel 是**衰减**，可使用三阶多项式或 `VignetteModelPiecewiseParam` 分段表；真正补偿时需要求倒数，RAWmakase 在倒数前以 `max(attenuation, 0.2)` 限制最大增益。DNG `FixVignetteRadial` 存的是**增益**，不能直接抄系数。

匹配与求值还包括：

- 按镜头名、LensInfo、厂商 LensID、RAW/JPEG、机身/卡口和传感器尺寸匹配。
- 焦距线性插值，对焦距离按 `1/distance` 混合，光圈按 `2*log2(N)` 插值。
- 无对焦距离时 PerspectiveModel 默认 3 m；VignetteModel 选角部透射率最大（校正/提亮最弱）的候选曲线。
- 每个模型自己的 FocalLengthX 先归一化，再插值，避免变焦环和错误半径。
- 光学中心 `ImageXCenter/ImageYCenter`、有效半径和边界防折返必须保留。
- 现有 RAWmakase 不支持不等 X/Y 焦距比例、切向畸变和独立绿色 CA 模型，这些属于兼容边界。

### 3.3 Sony 内嵌表与样本发现

Sony ARW 的内嵌表不是 Lensfun 或 DNG SDK 的现成输入：

- `0x7037`：有符号 short，首值为节点数，后续按 `1 + value/16384` 计算，样条得到 green source/output 半径比。
- `0x7035`：红/蓝两组值，按 `1 + value/2097152` 计算缩放。
- `0x7032`：以 `2^(2^(v/8192 - 1) - 0.5)` 得到补偿增益。

对带内嵌表的可换镜头 Sony 机身，Camera Raw 始终应用内嵌侧向 CA；畸变和晕影随 Profile Corrections/所选 LCP。固定镜头小型机的规则不同，不能统一开关。

样本确认一个具体覆盖缺口：4 份 ILCE-6700 样本的 `0x7037` 都在 11 个有效节点后重复末值，A6703036 为 `−1948`、A6703210 为 `−2070`、A6703217/A6703221 为 `−2084`。A7C02908 则是 16 个值、末值 `821`，无重复填充。RAWmakase 0.14 当前只接受全零填充，因而对前 4 份样本丢弃整条畸变曲线。允许“零或重复末值”后：

- 33 点径向曲线成功生成，取值范围合法；rawmakase-decode 368 个单测通过、2 个忽略，另有 1 个文件镜头测试通过。
- ACR 19.0 的镜头开/关对照产生约 31–34 px 的中位几何变化，证实这些 ILCE-6700 样本在 Profile Corrections 下使用内嵌畸变校正。
- 使用干净重建的未补丁/补丁二进制对照 ACR 19.0，四份样本的中位局部位移从 7.43–10.41 px 降至 0.97–1.27 px，p95 从 28.6–44.2 px 降至 4.2–4.6 px，外圈 10% 平均位移降至 2.06–2.24 px。补丁有效，但样条、中心与尺度约定仍未达到逐像素一致。
- A6703210 同设置默认图的 mean ΔE00 从 5.285 降至 2.548，实际 sidecar 从 6.833 降至 3.075；A6703210/A6703036 的滑块增量线性 MAE 分别下降约 41%/42%。这说明几何错位会同时污染默认图和调节增量指标，验收必须先对齐镜头状态。

补丁和当前对照位于 `/Users/xiaojh/Git/TEST/ACRResearch/phase2/acr-gui/task1-sony-0x7037.patch`、`/Users/xiaojh/Git/TEST/ACRResearch/evidence/phase2/task1-patched-default-actual-metrics.json` 与 `task1-task2-report.json`。后续应把这种填充形式做成独立 fixture 并上游修复，不在产品里隐式写死某张图的系数。角部/中心亮度比包含真实场景明暗，只能作为辅助指标，不能单独解释为光学暗角。

### 3.4 Lensfun 回退

Lensfun 的运行库不直接读取 LCP 或 Sony 内嵌表；`lensfun-convert-lcp` 会折叠部分 LCP 子配置，不等于 ACR 插值结果。Lensfun 数据是另一套社区校准。

本地已安装版本 1797450516：1583 个镜头、1062 台相机。`mil-sony.xml` 中样本镜头条目为 `E 18-135mm f/3.5-5.6 OSS`，带 ptlens 畸变、poly3 TCA 和 pa 晕影参数；ILCE-6700 的 crop factor 为 1.534。它可作为无 Adobe LCP 时的独立回退，但不得把结果标为 Adobe 镜头校正。

### 3.5 配置摘要已实测

样本 Sony LCP 的**全文件 MD5** 正好是 XMP 的 `LensProfileDigest`：`8F35447C751B7C64A754979F31C8B4F6`。可用它做身份校验和缓存键。

DCP 则不同：`CameraProfileDigest` 是 DNG SDK `dng_camera_profile::CalculateFingerprint(false)` 的语义指纹。实际计算结果：

| 相机 | XMP `CameraProfileDigest` | DNG SDK full | 文件 MD5 |
|---|---|---|---|
| ILCE-6700 | C531AB2F8E0BC28D785EDF9090D8480B | 完全相同 | c387e7ef7c06c77f6bfaf22d9809474e |
| ILCE-7CM2 | 6DCE037B2B8020C0CCBB224F2DE36670 | 完全相同 | a96db19bba5dbf66408aa808bcdc4fae |

证据在 `/Users/xiaojh/Git/TEST/ACRResearch/evidence/dcp-fingerprints.txt`。因此应按“语义指纹 + 名称 + 相机”匹配 DCP，不能用整文件 MD5 代替。

`phase2/dng-fingerprint` 的一期原型只依赖 .NET BCL，覆盖 TIFF 顺序解析、矩阵量化、HueSatMap 的 sat0 规则、LookTable、ToneCurve、Forward/ReductionMatrix、HDR 和 ProfileGainTableMap2 等指纹语义；当时复核为官方 4439/4439、含合成边界总计 4476/4476 与 SDK 一致。产品未搬入该衍生原型，而是按 `raw-develop-dcp-fingerprint-clean-room.md` 从公开格式与黑盒行为重写 `Core.RawDevelop`：官方 4439/4439、系统安装目录 4304/4304 的 full/render/name 全部一致，20,000 个独立随机合成差分无未解释差异。RGBTables 和 PGTM2 float16 显式报不支持，不能伪造指纹。

RAWmakase 当前没有 DNG SDK 二进制或构建依赖，只有保留 Adobe 许可通知的算法移植。常见非鱼眼 opcode 与 DCP 解析缺口预计需 23–41 人日，完整 opcode/profile 对齐约 50–95 人日；重点缺口包括 `WarpRectilinear2`、`WarpFisheye`、三光源、PGTM2 全类型、可选 opcode 严格错误语义和局部 GainMap 组合。指纹可替代不代表这些渲染语义已替代，详见 `evidence/phase2/task3-report.json`。

## 4. XMP sidecar 双向互通

### 4.1 版本与基本规则

`ProcessVersion` 是引入处理引擎的 Camera Raw 版本字符串，不是写出应用版本：

| 处理代次 | 字符串 |
|---|---|
| 2003 | 5.0 |
| 2010 | 5.7 |
| 2012 | 6.7 |
| PV4 | 10.0 |
| PV5 | 11.0 |
| PV6 | 15.4 |

PV4/5/6 继续使用 `*2012` 字段。`Version` 才是写出应用版本。`CompatibleVersion=285212672 = 0x11000000`，编码为 17.0；它更像设置模式/最低读取版本，Adobe 没有公开完整定义，必须保留而不是自行升级。

`HasSettings=False` 或 `AlreadyApplied=True` 应阻止再次应用 develop 设置。RAW sidecar 通常 `AlreadyApplied=False`；渲染后文件若设置已经烘焙，应写 True。

稀疏 preset 与照片 sidecar 的语义不同：preset 缺失字段表示保留当前值，不等于归零。旧 PV 字段在 `ProcessVersion >= 6.7` 时可能是惰性遗留，不能覆盖 `*2012` 字段。

### 4.2 当前 .NET 原型

`/Users/xiaojh/Git/TEST/ACRResearch/src/AcrXmpEdit` 使用 `XDocument` 只修改指定 `crs` 属性：

- 保留其它 namespace、私有属性、曲线、Look、FilterList 和 Table 内容。
- 保留 `Version`、`CompatibleVersion`、`ProcessVersion` 和镜头摘要。
- 写出后重新解析，目前只验证结果可解析；另对 `Table_*` 内容计算 SHA-256 比较。
- 输入输出必须不同，避免实验中覆盖原件。

A6703210 的 Exposure/Contrast/Dehaze/HSL 修改后，RAWmakase 成功渲染，配方精确变为 0.75 EV、Contrast 35、Dehaze 25、Magenta Saturation −20。ACR 19.0 实际打开两份修改 sidecar 时，所有受检标量、HSL、白平衡和 CompatibleVersion 均为 0 项不匹配；由 .NET 再微调为 Exposure 1.05、Contrast 40、Dehaze 28、Magenta Saturation −25 后，ACR 复读仍全部匹配。将修改值改回原值后，两份文件与原始 XMP 的 XML C14N 规范化结果完全相同，见 `/Users/xiaojh/Git/TEST/ACRResearch/evidence/xmp-roundtrip-canonical.json` 和 `evidence/phase2/task1-xmp-bidir.json`。

XDocument 会重排属性布局，所以它不是字节级保真 writer。非交互 `app.open` 不会写回 RAW sidecar：测试目录中的 sidecar 在 ACR 打开前后 SHA-256 完全不变。内存文档 XMP 的 `Version=19.0`、`AlreadyApplied=True` 和内部 Table 引用只能证明 ACR 读取及文档序列化行为，不能证明 ACR 原生 sidecar 写回；后者仍需有辅助功能权限的交互 Done 流程或 Bridge/Lightroom 宿主验收。

RAWmakase 的普通 metadata sidecar merge 能保留未知字段，但 develop XMP 导出是从 recipe 重新生成，不会保留所有私有结构，不能直接拿它代替本需求的全保真 writer。

### 4.3 `Table_*` / `CompressedSettings`

私有表已完整解码并验证：

1. 自定义 85 字符表：``0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.-:+=^!/*?`'|()[]{}@%$#``。
2. 每 5 个字符按小端 base85 累加成 u32，再取低 `chunk_len - 1` 字节拼接。
3. 前 4 字节为解压长度 LE u32，之后为 zlib。
4. 解压结果为 16 字节头 + 内嵌 XMP；第 12 字节开始的 u32 是 XMP 长度。
5. `Table_<id>` 后缀是**解压明文的 MD5 大写十六进制**。

两份样本均得到：

```xml
crs:Details="False"
crs:SuperResolution="1/1"
crs:Denoise="True"
crs:DenoiseLumaAmount="50"
```

内容 MD5、长度、ID 全部匹配，重新压缩后与原文 353 个字符**逐字节相同**。实现位于 `/Users/xiaojh/Git/TEST/ACRResearch/src/acr_xmp_probe.py`，结果在 `/Users/xiaojh/Git/TEST/ACRResearch/evidence/xmp-inventory.json` 和 `/Users/xiaojh/Git/TEST/ACRResearch/evidence/decoded-tables/`。

因此常用调色写回时应原样保留这些表；如确实编辑 Denoise 强度，可以解出、修改、重压缩并同步更新 Table 名和 `CompressedSettings` 引用，而不是把表当不可读 blob 丢掉。

A6703217 的 .NET 微调保存链已逐层核对：输入、恒等往返和微调输出均使用 `Table_0DA5471E…`，base85 字符串和解压明文 SHA-256 完全不变，`Details=False`、`SuperResolution=1/1`、`Denoise=True`、`DenoiseLumaAmount=50` 与 MD5 后缀一致，FilterList 引用不变。ACR 内存文档把内部引用改成 `71FC6FB5…`，且对 Amount 0/25/50/100 生成不同内部 ID，证明它解析了表内参数；但文档 XMP/TIFF tag 700 不包含对应 Table blob，不能据此判定 sidecar 丢表，也不能直接取得 `71FC…` 的明文。完整文件链见 `evidence/phase2/task1-table-plaintext-comparison.json`。

### 4.4 `.acr` 容器

`.acr` 不是 XML，也不是普通 DNG：

- 以 `ACR\0` 开头，声明原格式 `ARW`，包含与 XMP `OriginalInstanceDigest` 相同的摘要。
- 偏移 112 处是 little-endian TIFF。
- 样本为 6272×4168、RGB、16 bit、Compression 52546（JPEG XL）。
- 每份 40 块，网格 8×5，单块 784×848，裸 JXL codestream 以 `FF 0A` 开头。

`/Users/xiaojh/Git/TEST/ACRResearch/src/acr_container_probe.py` 可列出主 IFD 的标签和全部分块；`/Users/xiaojh/Git/TEST/ACRResearch/src/acr_reconstruct.py` 已把 A6703217 的 40 块解码并拼回 6272×4168，画面与 RAW 场景一致。结果在 `/Users/xiaojh/Git/TEST/ACRResearch/output/A6703217-acr-reconstructed.png`。

JXL codestream 已证实为 **16-bit 有损 XYB VarDCT**，声明 Rec.2020 原色、D65 白点和 sRGB 传递曲线。逆 sRGB 后是线性 RGB；它不是可直接显示的 sRGB 成片，也不是无损 RAW 数据。中性像素推得白平衡倍率 `[2.525, 1, 1.672]`，与 ARW As Shot `[2.507, 1, 1.675]` 相差不足 0.8%，说明存储值尚未乘白平衡，仍处于相机原生通道尺度。FilterList 给出 BlackLevels `165/182/198 ÷ 65535` 与 `f(x)=0.0625x+0.9375x³` 的 MapPolynomial，但黑电平扣除的精确顺序尚未闭合。

默认裁切为 `(26,20)–(6218,4148)`，即 6192×4128；`.acr` 保留裁切前 6272×4168 画幅。与镜头关闭渲染的全局 G 通道 NCC 为 0.982，镜头开启仅约 0.77–0.79，说明镜头畸变校正未烘焙进缓存。逆 sRGB 后做有效 3×3 色彩映射的 R² 约 0.95–0.96，但对照混入非 AI 渲染、JXL 有损误差和局部几何残差，不能把该矩阵当作已确认的精确相机原色矩阵。

DenoiseLumaAmount=50 时，两份样本的 BlendParams 均为 `[0.70, 0.75, 1, 1]`，并带 RGB↔YUV 二参数矩阵阶段。ACR 非交互打开虽然解析 Amount 并生成不同内部表 ID，却对 Amount 0/25/50/100 和直接修改 BlendParams 输出完全相同的像素；改变镜头状态还会使 Enhance 缓存失效并跳过 Denoise。因此该路径不能提供 0/50/100 混合回归样本，四个分量的精确定义和 RGB/YUV 混合规则仍未确定。

可复跑证据位于 `evidence/phase2/task2-acr-structure-evidence.json`、`task2-lin-lens0-regression.json` 和 `task1-task2-report.json`。早期线性注入原型已在独立源码副本编译，但执行中断，未取得像素误差；在交互 ACR 或带 Enhance context 的宿主产生严格对齐的 Denoise 端点线性 TIFF 之前，不应把 `.acr` 注入宣称为已验证能力。

## 5. 开源路线对比

| 路线 | 能提供什么 | 不能提供什么 | 许可/集成判断 |
|---|---|---|---|
| RAWmakase | 完整 RAW（纯 Rust `rawmakase-raw`，无 LibRaw 依赖）、DCP/LCP、ACR 风格管线、XMP、CPU/GPU、嵌入库 | Adobe 官方公式、所有 PV、全部私有 AI；Windows 与 Android 真机运行未验 | 首选，按长期可控 Fork 维护；主体 MIT，但 `dng_tone.rs`/`temperature.rs` 附带 `Adobe-DNG-SDK.txt`（§5/§8 与 GPL-3.0 §7 存在兼容风险，须净室替换或进程隔离） |
| RawTherapee | DCP、LCP、Sony 内嵌表和各类通用调色参考 | ACR `crs` 导入和 PV2012 官方公式 | GPL-3.0；PhotoViewer 同为 GPL-3.0，可评估代码复用及义务，另审 Adobe 数据条款 |
| ART | 多尺度调色、纹理、暗通道去雾 | ACR 互通与精确映射 | GPL-3.0 |
| darktable | 线性 Rec2020、局部对比、暗通道去雾、Lensfun 生态 | ACR `crs` 渲染 | GPL-3.0 |
| LibRaw | RAW 解码与基础输出 | 创意调色、LCP/ARW 几何校正 | LGPL-2.1 或 CDDL-1.0；适合已有 Android 解码层 |
| Lensfun | 独立镜头数据库和回退模型 | 直接读 LCP/Sony 表、ACR 相同插值 | 库 LGPL-3.0；数据 CC BY-SA 3.0 |
| Adobe DNG SDK | DNG、标准 opcode、XMP/JXL 与指纹参照 | LCP/ARW 解码、ACR 调色 UI 算法 | 只作对照工具；其许可 §5（商业分发赔偿）与 §8（加州管辖）与 GPL-3.0 §7 存在冲突风险，产品不链接 SDK，外部衍生实现按 D6 净室替换 |
| `.acr` 复用 | 未 WB、镜头关闭的 Denoise 线性中间图 | 无需模型即可得到最终成片 | 传递曲线、通道尺度和几何已验证；精确原色、黑电平与 BlendParams 仍待闭合 |

RawNIND UtNet2 可作为无 `.acr` 时的开源 Denoise 降级。其权重为 GPL-3.0 / CC BY 4.0 双许可，采用 CC BY 4.0 时需署名。权重下载尚未成功（Hugging Face 镜像返回 `No route to host`），因此没有该模型的渲染结果，A6703217/A6703221 的跨引擎 AI Denoise 验收仍未覆盖。

## 6. PhotoViewer 推荐架构

### 6.1 数据与互操作层

在共享核心中建立独立的 DevelopRecipe 与 XMP 映射，不把现有评分写入扩展成无边界 XML 重写：

- `ProcessVersion`、WB、基础影调、Presence、HSL、曲线、镜头、透视各自有明确映射和单位。
- 未识别字段保留并报告支持级别，不把“已读取数值”误报成“已渲染相同”。
- `Unsupported` / `Preserved` / `Approximated` / `VerifiedAgainstACR` 应在内部状态中分开。
- RAW 使用 `<stem>.xmp`；不修改原始 RAW。DNG/渲染文件的内嵌 XMP 和 sidecar 按 Adobe 规则分别处理。
- sidecar 写入使用 revision 复核、原子替换和外部变更检测；未知 XML 节点保留。
- 现有评分原位写入逻辑可继续独立存在，develop writer 负责完整包合并，避免两套 XML 语义互相破坏。

评分与调色的协同契约已经按现有代码核实：ARW 内嵌 Rating 与已存在 sidecar Rating 是独立事实来源，没有互相遮蔽的读取优先级；多来源任一 Missing 或值不同会形成组冲突，卡片默认显示代表文件内嵌值只是展示口径。`ContainerRatingStore` 对 sidecar 也只做等长最小区间写，不能用 develop 的整包序列化替代它。真实 ACR sidecar 缺 Rating 时，5/5 样本因命名空间候选和局部空白约束无法原位插入，属于当前评分支持边界。

develop writer 只改显式指定的 `crs` 标量子集，保留 `OriginalInstanceDigest`、`Table_*`、`FilterList`、Look、镜头摘要、未知命名空间和 Rating。本地已有 sidecar 可走 `IFileRef.AtomicWriteAsync`，新建可走 `LocalFolderRef.CreateFileWithContentAsync`；Android SAF 的 AtomicReplace 不支持，不能以 Delete→Create 或半写覆盖冒充原子写。写前除 revision 外还要复核全包内容，写后必须通过新句柄回读；USB/SMB 的 2 秒 mtime 容差不能单独承担冲突检测。

`RatingService` 的私有组锁、`RatingSyncExecutor` 和未来 develop writer 必须接入同一个进程级、按物理 `StorageId` 排序获取的事务锁，锁范围覆盖预检、提交、校验和补偿。macOS 实测表明，原子替换后旧 fd 会写到已 unlink 的 inode，跨进程则仍需 revision、内容复核和有界重试。调色新建 sidecar、缺 Rating 时是否播种、SAF 写策略及调色驱动的像素缓存失效均需先改产品规范再实现。完整契约和代码行号见 `evidence/phase2/task4-sidecar-contract.md`。

### 6.2 原生开发引擎

优先在 macOS、Windows、iOS/iPadOS 验证 `rawmakase-core`：

- 一个进程/上下文管理 RAW 打开、recipe、解码和渲染；不在每次滑块变化时重启进程。
- 用 UniFFI/C ABI 或常驻 worker 传递参数、帧和错误；大块像素避免 JSON/Base64。
- 保留 PhotoViewer 的文件访问、内存预算、取消、缓存身份和 UI 调度，不把 Rust 的目录/线程模型扩散到产品各层。
- DCP/LCP 从用户已安装位置或显式导入目录取得，并记录来源和许可。
- 交互预览与全尺寸导出必须共享同一 recipe 和阶段定义；代理图不能让局部算子的尺度发生变化。

若短期只做导出，`rawmakase-cli render` 或常驻 `serve/worker` 已足够。若需要实时调色，应使用 `rawmakase-core` 的常驻 Renderer，而不是 CLI 每次启动。

macOS ARM64 的窄 C ABI + .NET 10 P/Invoke PoC 已完整跑通：真实 ARW、真实 sidecar、Fit 帧、滑块修改、取消和释放均通过，像素经不透明句柄、指针/长度和配对的 Rust free 传输，无 Base64。Apple M5 上 Metal 首次 Fit(2048) 为 241 ms，热滑块中位 20.4 ms；CPU 热滑块中位 330.4 ms。峰值 RSS/phys_footprint 为 1865/2210 MiB，全部释放后 phys_footprint 回到 72.7 MiB。Metal 持帧时普通 RSS 会少算近 1 GiB 统一内存，因此 Apple 预算必须使用 phys_footprint。

释放顺序必须是取消在途任务 → drop Renderer → drop Image → 释放帧 → drop Photo/Session → drop Context。实测 Metal drop Renderer 可释放约 1132 MiB；只 drop Image 不会清掉 Renderer 的金字塔和降噪副本。所有 `extern "C"` 导出函数入口必须使用 `std::panic::catch_unwind` 拦截并映射为 C 错误码，禁止 Rust panic 穿透 FFI 边界引发未定义行为。`CacheLimits` 只限制磁盘缓存，不是 RAM 预算；现有公共 API 也不支持原地修改它或单独清 Renderer 缓存。封装 `IMemoryClient` 时，在途工作集先经 `MemoryGovernor.TryAcquire` 准入，`Trim` 只非阻塞投递释放请求到专用 Rust worker，避免双算驻留与在途字节；`DecodeContext` 的 AsyncLocal 优先级要在 .NET 提交点显式跨 FFI。iPadOS 采用 staticlib + `DllImport("__Internal")`、8 MiB worker 栈和 `panic=unwind`（配合全入口 `catch_unwind`），jetsam、push-out 与 allocator 行为仍需真机验证。源码和完整设计见 `phase2/ffi-poc`、`evidence/phase2/task4-ffi-report.json`、`task4-ffi-design.md`。

现有 `Renderer::render` 输出已经过 sRGB 裁剪和编码的 RGBA8，`rgb16()` 只是 `u8*257`，仅替换纹理格式不会得到线性或广色域。近期应新增显式 `RenderOutputSpec`，优先输出线性 scRGB `Rgba16Float`，与 PhotoViewer `RgbaF16 + LinearSrgb` 对齐；Display P3 要在线性 sRGB 后、裁剪和传递编码前做色域矩阵转换，并保持 CPU/GPU 同格式。wgpu 的 `Rgba16Float` 可直接保留负值和大于 1 的值；`Rgba16Unorm` 需要额外 feature 预检。中长期 Metal 可共享同一 MTLDevice 的纹理租约，Windows 则需 wgpu DX12 与 PhotoViewer D3D11 跨 API 共享句柄及 fence/keyed mutex，不能当作直接 D3D11 后端。详见 `evidence/phase2/task4-f16-source-audit.md`。

Android 已用 NDK r29 + 官方 Rust 1.100.1 对 `aarch64-linux-android` API 24 完成纯 CPU 和 `gpu-vulkan` 交叉编译。strip 后最小 CPU/Vulkan cdylib 分别为 21,439,696 B 和 22,883,728 B，Vulkan 净增 1,444,032 B；默认 edit+export 另增 6,719,632 B，产品预览应关闭默认导出特性。没有 Android 设备，Vulkan 驱动、设备丢失和实际内存仍未验证，保留 `panic=unwind`。

SAF `content://` 不能传给 `Context::open(Path)`，只在正式 RAW 解码时经 `IFileMaterializer` 物化到 `AppDataRoot.CacheDirectory` 专用子目录，租约覆盖 Photo/Image/Renderer 全生命周期；本地文件直接传路径，列表和缩略图阶段不物化全文件。Android 初期不启用 RAWmakase 自有磁盘缓存，由 PhotoViewer 统一持有物化和展示缓存。物化只解决读取，不可当作 sidecar 回写通道。包体、依赖与 SAF 审计见 `evidence/phase2/task4-android-output-report.json`、`task4-android-saf-and-integration-audit.md`。

### 6.3 镜头后端分路

- Sony/其它厂商 RAW：读取内嵌表，按厂商规则决定始终启用项与 Profile Corrections 项。
- XMP 指定 LCP：按 filename/name/digest 在导入库查找，使用 `LensProfile*Scale`，保留 `PreferMetadataDistort`；RAWmakase 只保存/写回摘要，产品侧需另做 MD5 校验层。
- DNG：走 opcode 引擎，不把 LCP 参数直接塞入 DNG 结构。
- 找不到 Adobe LCP：明确选择 Sony built-in、Lensfun 或不校正，记录实际后端。
- Sony 重复末值填充作为独立 fixture 和上游修复候选，不在产品里隐式写死某一张图的系数。

### 6.4 `.acr` 可选基底

`.acr` 只评估为“已有 Adobe AI 结果时”的可选输入。XMP 的 Table/FilterList 给出操作类型和强度，`.acr` 提供图像。现有证据支持在逆 sRGB、应用相机白平衡后接入线性 RAW 开发早期，并保留默认裁切与镜头校正到后续阶段，而不是叠加到最终显示图。精确原色矩阵、黑电平、BlendParams、多版本头部、GlobalInputDigest 和 AI 类型仍需按 §4.4 的对照实验闭合；Raw Details、SuperResolution、非 RAW Denoise 和 baked 状态要分开，注入效果目前未测。

### 6.5 无 Adobe 配置兜底与迁移

六张 Sony 样本在同一 RAWmakase 管线内比较时，RAWmakase Color 对“Adobe Standard DCP + Adobe Color”组合的 mean/median/p95 ΔE00 为 1.349/1.176/3.064，RAWmakase Standard 为 1.533/1.429/2.853，可作为无导入时的默认近似。这里的基准是 RAWmakase 使用 Adobe 配置的渲染，不是 ACR 原厂像素基准。缺库时即使 sidecar 点名 Adobe Color，当前引擎也会回退 RAWmakase Color，产品需要显式记录实际配置来源，不能把名称相同当作配置存在。

Camera Look (fitted) 的目标是机内 JPEG，不是 Adobe Color。七次真实拟合五次通过，两张 ILCE-6700 广角片因预览相关性 0.30/0.38 被质量门拒绝；拟合结果是逐照片数据，不能跨照片当机身通用 DCP。所查 RAWmakase、RawTherapee 和 ART 开放目录均没有 ILCE-6700/ILCE-7CM2 社区 DCP。

用户自有迁移包按两台机身、五个镜头和 Adobe Color 精准选件，8 个内容文件共 1,106,025 B；纯 DCP+LCP 为 997,359 B，含 manifest 的 deflate-9 zip 实测 220,114 B。DCP 用语义指纹和 UniqueCameraModel 校验，LCP 用全文件 MD5 与文件名 alias，重名不同版本按内容寻址并存，缺机身基底不跨机身顶替。包只从用户桌面本机已授权安装位置导出，在自有设备间本地迁移，不随应用或公共主机分发。完整指标与 dry-run 见 `evidence/phase2/task5-report.json`、`phase2/profile-fallback/migration/`。

## 7. 分阶段实施路线

本调研对应的正式分阶段实施计划、架构落点、前置契约决策与量化验收门禁统一维护在 [raw-develop-master-plan.md](raw-develop-master-plan.md)（`RD-M0`–`RD-M5`，底座优先、桌面先行、移动端后置），本文不再平行维护另一套阶段编号。

## 8. 验收门槛

当前建议至少保留这些检查：

1. XMP 数值逐项映射正确，未知数据不丢失，重复读写语义不漂移。
2. 解码、XMP、核心库测试全绿；当前基线为 decode 368 passed + 2 ignored + 1 文件镜头测试，interop 362 passed，core 3 个单测和 5 个 doc tests。
3. 纯 C# DCP 指纹与 DNG SDK、真实 XMP 完全一致；LCP 全文件 MD5 与真实 XMP 完全一致。
4. Sony 内嵌畸变/TCA/晕影在所有给定 ARW 上可用，重复末值和全零填充都覆盖。
5. 与 Camera Raw 同版本、同 DCP/Look、同镜头、同尺寸比较，使用 CIEDE2000、编码 MAE、亮度分区和边缘几何误差。
6. 默认渲染和调节后的“效果差分”都验收，防止用一张较接近的默认图掩盖被忽略的滑块。
7. 100% 局部、代理预览、导出、旋转/裁剪和不同长边下的局部算子尺度一致。
8. 所有外部变更、缺 profile、缺模型、不支持字段和 AI baked 状态都有显式结果，不静默降级。

## 9. 尚未完成与外部阻塞

- Windows 侧尚未执行 `rawmakase-core`（`gpu-dx12`）编译、热滑块延迟与内存释放实测，已列为 `RD-M2` 准入门；跨品牌（Canon / Nikon / Fujifilm X-Trans）与含蒙版样本尚待补充。
- `rawmakase-model` 中 `dng_tone.rs` 与 `temperature.rs` 附带的 `Adobe-DNG-SDK.txt` 与 GPL-3.0 §7 存在兼容风险，须在 `RD-M2` 按 D6 净室路线替换；DCP 指纹已完成净室重写，用户配置文件迁移包尚未核对 Adobe 通用条款原文。
- ACR 19 交互对话框已确认新建确定性基线的 Adobe Color、白平衡与零值滑块读取正确；欢迎页在当前后台输入通道下未能确认，原生 sidecar Done 写回和 Denoise 强度交互重算仍未执行。现有双向验收覆盖 ACR 读取、.NET 微调保存和 ACR 复读，不覆盖 ACR 自己写 sidecar。
- RawNIND 的 Hugging Face 镜像不可达，模型未安装，A6703217/A6703221 没有 RAWmakase 对 ACR 的 AI Denoise 像素误差。
- `.acr` 的精确相机原色、黑电平顺序和 BlendParams 混合定律未闭合；线性注入原型只编译成功，尚无渲染误差。
- iPadOS NativeAOT/jetsam/allocator 和 Android 真机 Vulkan/SAF 仍需设备验证；F16 与共享纹理是源码审计及格式 PoC，不是已完成的产品渲染链。
- RAWmakase 的 PV2003/2010 旧引擎、全部现代 AI 操作、某些 LCP 非径向模型和完整 DNG opcode/profile 语义仍需单独验证。

## 10. 主要公开来源

- [RAWmakase 仓库](https://github.com/pch/rawmakase)：MIT；[scene tone](https://github.com/pch/rawmakase/blob/main/docs/scene-tone-stage.md)、[tone controls](https://github.com/pch/rawmakase/blob/main/docs/tone-controls.md)、[color mixer](https://github.com/pch/rawmakase/blob/main/docs/color-mixer.md)、[lens corrections](https://github.com/pch/rawmakase/blob/main/docs/lens-corrections.md)、[embedding](https://github.com/pch/rawmakase/blob/main/docs/embedding.md)。
- [Adobe XMP Camera Raw namespace](https://developer.adobe.com/xmp/docs/xmp-namespaces/crs/)：官方旧版 crs 标签；现代字段需真实样本补充。
- [Adobe Process Versions](https://helpx.adobe.com/camera-raw/desktop/get-started/overview-and-setup/process-versions.html)。
- [Adobe Camera Raw settings](https://helpx.adobe.com/camera-raw/using/camera-raw-settings.html)：RAW sidecar、DNG 内嵌和数据库规则。
- [Adobe DNG 1.7.1 规范](https://helpx.adobe.com/content/dam/help/en/photoshop/pdf/DNG_Spec_1_7_1_0.pdf)。
- [Adobe Camera Model 报告](http://download.macromedia.com/pub/labs/lensprofile_creator/lensprofile_creator_cameramodel.pdf)：LCP/ACM 参数。
- [ExifTool XMP 源码](https://raw.githubusercontent.com/exiftool/exiftool/master/lib/Image/ExifTool/XMP.pm) 与 [XMP Tags](https://exiftool.org/TagNames/XMP.html)：现代 crs 字段类型和样本。
- [RawTherapee](https://github.com/Beep6581/RawTherapee)：[`lcp.cc`](https://github.com/Beep6581/RawTherapee/blob/dev/rtengine/lcp.cc)、[`lensmetadata.cc`](https://github.com/Beep6581/RawTherapee/blob/dev/rtengine/lensmetadata.cc)。
- [darktable](https://github.com/darktable-org/darktable)。
- [Lensfun 文档](https://lensfun.github.io/) 与 [lens list](https://lensfun.github.io/lenslist/)。
- [LibRaw](https://www.libraw.org/)。
- [RawNIND](https://github.com/trougnouf/rawnind_jddc)：独立 Denoise 模型。
