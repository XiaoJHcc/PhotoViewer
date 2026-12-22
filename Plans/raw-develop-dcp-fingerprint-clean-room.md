# RawDevelop DCP 语义指纹净室实施计划

## 目标与边界

在 `PhotoViewer.Core.RawDevelop` 实现只依赖 .NET BCL 的 DCP `CameraProfileDigest`（full）与 `RenderDataFingerprint`（render），同时返回 `ProfileName` 与 `UniqueCameraModel`，供本地 Profile 索引使用。实现不得读取、复制或改写既有 C# 指纹原型、Adobe DNG SDK 源码、RAWmakase 中的 DNG 移植源码。

允许依据：

- Adobe 公开发布的 DNG 1.7.1 格式规范中的标签、类型与数据布局。
- 独立构造的 DCP 输入与黑盒 `dcp_fingerprint` 可执行程序输出。
- 本文记录的输入/输出行为契约与外部实测结果。

黑盒对照只用于验收，不进入产品，不链接 DNG SDK。外部 Adobe DCP 仅作本机验收输入，不复制进仓库。仓库内夹具必须由独立写入器从零生成。

## 交付与验收

- 纯内存入口输入完整 DCP 字节，输出 name/full/render/UniqueCameraModel 与必要诊断；不支持或损坏输入必须显式失败。
- 支持 TIFF 大小端、DNG rational/srational/float/double/ASCII/undefined 类型及越界检查。
- 独立合成夹具覆盖本文全部分支；negative cases 覆盖 RGBTables、PGTM2 float16、截断与非法动态范围版本。
- 本机黑盒门禁：官方 4439 个 DCP 与独立分层/合成样本的 name/full/render 全一致；不通过时不得标为 `VerifiedAgainstACR`。
- 双版 `CoreContractCheck` 0 FAIL，架构门禁登记 B1 `Core.RawDevelop`。

## 输入与结果

DCP 使用 TIFF 变体：字节序 `II` 或 `MM`，magic `0x4352`，只读取 IFD0，所有数据偏移相对文件起点。IFD 条目按文件出现顺序解析；重复语义标签以后出现的有效值为准。`ColorPlanes` 在遇到矩阵时固定为 0..4 的有效值，因此条目顺序属于输入语义。

结果：

- `Name`：`ProfileName` 的 UTF-8 内容；非 ASCII 且非合法 UTF-8 时按 DNG 的 MacRoman 兼容规则处理，非法路径须记录支持边界。
- `Full`：完整 profile 指纹，大写 MD5。
- `Render`：渲染相关 profile 指纹，大写 MD5。
- `UniqueCameraModel`：tag 50708 的字符串值，只用于索引，不进入哈希。

所有哈希输入整数与浮点按 little-endian 写入。除明确只进 full 的字段外，full/render 共享主块；full 额外包含名称、组名、版权与嵌入策略。

## 标签与量化行为

| Tag | 字段 | 行为 |
|---|---|---|
| 50708 | UniqueCameraModel | 读取用于索引，不哈希 |
| 50721/50722/52531 | ColorMatrix1/2/3 | D50 xy `(0.3457,0.3585)` 归一化，仅最大坐标绝对值不在 0.99..1.01 时缩放；按 10000 量化并写 rational |
| 50778/50779/52529 | CalibrationIlluminant1/2/3 | 对应矩阵有效时写 uint16 |
| 50964/50965/52532 | ForwardMatrix1/2/3 | 按 10000 量化；矩阵维度必须匹配对应 ColorMatrix |
| 50725/50726/52538 | ReductionMatrix1/2/3 | 仅颜色通道数大于 3 且元素数为 channels×3 时量化写入 |
| 50936 | ProfileName | UTF-8 字节，仅 full |
| 52552 | ProfileGroupName | 仅 full |
| 50932 | ProfileCalibrationSignature | full 与 render |
| 50941 | ProfileEmbedPolicy | full 主块总是写 uint32，缺省 0 |
| 50942 | ProfileCopyright | 仅 full |
| 50937..50939/52537 | ProfileHueSatMapDims/Data1/2/3 | 见 HSM 规则 |
| 51107 | ProfileHueSatMapEncoding | 至少一个 HSM 有效且值非 0 时写 uint32 |
| 50981/50982/51108 | LookTableDims/Data/Encoding | 见 LookTable 规则 |
| 51109 | BaselineExposureOffset | 按分母 100、远离零四舍五入，非 0 写 double |
| 51110 | DefaultBlackRender | 非 0 写 int32 |
| 50940 | ProfileToneCurve | 见曲线规则 |
| 52549 | ProfileToneMethod | 非 0 写 int32 |
| 52544 | ProfileGainTableMap2 | 见 PGTM2 规则，独立于 ColorMatrix1 |
| 52551 | ProfileDynamicRange | 见 HDR 规则，独立于 ColorMatrix1 |
| 52533/52534/52535 | IlluminantData1/2/3 | 校验类型/count/边界，不写哈希 |

`RGBTablesDraft=52539` 与 `RGBTables=52543` 的 Undefined 数据显式报不支持。其它标签不参与哈希，但可保留在诊断标签清单。

## 矩阵与主块

- 矩阵元素数须符合 `ColorPlanes×3`；CM2/CM3 行数必须与 CM1 对齐。
- `ColorPlanes==0` 时，CM2 可按 Hasselblad 兼容规则提升为 CM1。
- 主矩阵哈希块以有效 CM1（3 列且多于 1 行）为前提；无主块时仍可计算独立 PGTM2/HDR 块。
- ForwardMatrix 量化按 10000，维度为对应 ColorMatrix 的转置匹配。
- ReductionMatrix 仅多于 3 色通道时参与。
- HSM2/3 仅在 CM2/CM3 有效分支内参与。

## HueSatMap 与 LookTable

HSM：

- dims 为 hue/sat/value；数据类型 Float。
- 接受完整 `H×S×V×3` 或省略 sat0 的 `H×(S-1)×V×3`，要求 `H>0 && S>1`。
- sat0 的 value scale 强制为 1；省略 sat0 时由 sat1 外推。
- 每个有效 HSM 依次写 hue、sats、values 与数据；HSM2/3 受对应矩阵有效性约束。

LookTable：

- 独立校验 dims 与数据量；二维 dims 时 values 视为 1。
- 表有效且 encoding 非 0 时写 encoding uint32。

## ToneCurve 与曝光字段

- ToneCurve 只接受 Float、偶数 count 且至少 4；点数上限 8192。
- 至少 2 个点，横纵坐标都在 `[0,1]`，横坐标严格递增；任一条件不满足则整条省略。
- 有效点按 float32 依次写入。
- BaselineExposureOffset 先量化为 `round(value×100)/100`，非 0 才写 double。
- DefaultBlackRender 与 ProfileToneMethod 仅在非 0 时写 int32。

## PGTM2

- 只接受 Undefined 数据；计算其规范化 v2/v1 字节流的 16 字节 MD5，再拼入外层 full/render。
- 支持 `dataType` 0（u8）、1（u16）、3（float32）；`dataType=2`（float16）显式报不支持。
- 校验 gamma/gain、几何、点数、条目边界、NaN 与溢出。
- `gamma==1 && dataType==3` 时不写 v2 扩展 16 字节；其它支持路径按规范化 v2 写出。

## HDR

- 只接受 Undefined、count 恰为 8、内部 version 1；其它 count 按标签不匹配忽略，不读取内部 version。
- DynamicRange 非 0 时写 ASCII `hdr`；`hintMaxOutputValue != 1.0f` 时追加 float32。
- count 为 8 且其它 version 时明确解析失败。

## 错误与兼容纪律

- 所有 offset/count 乘法、加减与 seek 做溢出检查；截断、非法字节序/magic、非法 PGTM2/HDR 内部结构显式失败。
- 普通 tag 类型或 count 不匹配时按黑盒行为忽略该标签，保留之前已解析的有效值；不得把无效标签量化为 0 参与哈希。
- 遇到尚未覆盖的数据语义时返回 Unsupported，不返回伪造摘要。
- 指纹实现只负责身份校验，不宣称替代 DCP 渲染、DNG opcode 或色彩管线。

## 净室执行记录要求

实施代理只能读取本文、PhotoViewer 工程文件及公开 DNG 规范；禁止打开 `/Users/xiaojh/Git/TEST/ACRResearch/phase2/dng-fingerprint/` 的既有 C# 源码、`external/dng_sdk/` 源码与 RAWmakase 的 DNG 移植源码。可执行黑盒工具与读取其文本输出，但不得反编译。主代理负责核对交付文件 diff，确认没有复制既有实现结构或许可头。

## 实施结果

- `Core.RawDevelop` 已落地纯 BCL 指纹与 `IDcpProfileFingerprint` 默认实现，Profile 目录与备份包完成对接；既有 C# 原型未搬入产品。
- 官方 DCP 对照 4439/4439、系统安装目录对照 4304/4304 的 name/full/render 全一致；20,000 个随机合成差分无未解释差异，PGTM2 float16 按计划显式 Unsupported。
- 仓库内独立黄金与边界用例覆盖 HDR count、LookTable Sat=1、PGTM2 gain 顺序等黑盒实测行为；standard 4463 PASS、ai 4499 PASS，均 0 FAIL。
- 真实 Sony ILCE-6700 DCP 的 `CameraProfileDigest` 与 XMP 完全一致，Sony LCP 全文件 MD5 完全一致；Profile 目录与备份包往返通过。
