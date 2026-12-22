# Core/RawDevelop — RAW 冲印配置文件摘要与本地目录（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.RawDevelop`。承载本地相机/镜头配置文件的纯 C# 摘要与校验（DCP 语义指纹、LCP 全文件 MD5）、内容寻址的本地 Profile 目录（`ProfileCatalog`）以及中立备份迁移包（`ProfileBackupPackage`）。上游分层与依赖门禁见 [docs/backend-architecture.md](../../../docs/backend-architecture.md) 与 [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)。

## 依赖与消费边界

- **依赖**：目录与 LCP 文件流读取依赖 B0 `Core.Storage` 与 B1 `Core.Storage.IO`；DCP 语义指纹核心 `DcpProfileDigest`（含 `DcpMacRoman`）仅依赖 .NET BCL，零内部命名空间引用、零原生库与 UI 依赖。
- **消费方**：本地 Profile 导入/索引、目录/备份包调用方与后续调色配方解析；通过 `IDcpProfileFingerprint` 端口向 `ProfileCatalog` 注入摘要器（默认实现 `DcpProfileDigestComputer`）。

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

## DCP 指纹契约要点

- **容器与 IFD0**：仅读 IFD0（TIFF 变体 magic `0x4352`，`II`/`MM` 大小端），条目按文件出现顺序处理；矩阵标量与字符串、PGTM2/HDR/IlluminantData 内部多字节字段按 TIFF 字节序解析，所有写入哈希的字节统一为小端；哈希输出为大写 MD5 hex。
- **哈希块布局**：主块以有效 CM1（3 列且行数 `>1`）为前提。顺序为各光源分支的 `uint16` 校准光源 + CM + FM + RM（CM2 分支要求行数/元素数与 CM1 对齐，CM3 分支另要求 CM2 分支有效；`ColorPlanes==0` 时首个 CM2 提升为 CM1）→ `ProfileName`/`Group`（仅 full）→ 校准签名 → `EmbedPolicy` `uint32`（仅 full，默认 0）→ 版权（仅 full）→ HSM1/2/3（按分支约束）→ HSM 编码（任一已纳入 HSM 且编码非 0）→ LookTable（表与编码一起）→ BEO → DBR → ToneCurve → ProfileToneMethod。PGTM2 的 16 字节内部 MD5 与 HDR 块（`hdr` + 非 1.0f 的 hint）独立于 CM1，位于两者末尾（HDR 仅 `count==8` 解析，其它 count 作为标签 count 不匹配忽略，忽略额外字节不生效）。`UniqueCameraModel`（50708）只作索引，不进哈希。
- **矩阵与表**：CM 按 D50 xy `(0.3457, 0.3585)` 对应 XYZ 向量计算 `M*w` 的最大有符号分量，仅在正值且越出 `[0.99, 1.01]` 时按比例缩放；矩阵/FM/RM 均按分母 10000、远离零四舍五入量化写 `(int32 分子, int32 10000)`。HSM 与 Look 均要求 dims 满足 H>0、S>1、V>0，并支持完整或省略 sat0 的 Float 表，sat0 value scale 强制 1，省略时取 `(sat1 hue, sat1 satScale, 1)`。
- **错误语义**：损坏/截断/越界/非有限数值/量化溢出、非法 PGTM2 参数与内部结构、HDR version 非 1、IlluminantData 内部结构非法返回 `InvalidData` 并抛 `DcpFingerprintException`；普通标签类型或 count 不匹配在读取前忽略并保留先前有效值（其部分截断载荷不被读取）。`RGBTables`/`RGBTablesDraft` 的 Undefined 数据与 PGTM2 `dataType=2`（float16）抛 `Kind=Unsupported` 的 `DcpFingerprintException`，`TryCompute` 返回 `false` 携带同类错误。

## 支持边界与约束

- **字符串编码**：取标签首个 NUL 之前的字节；优先严格 RFC 3629 UTF-8 解码，失败则整段按 Mac OS Roman 解码，哈希写解码后字符串的 UTF-8 字节。严格 UTF-8 拒绝代理码点字节序列（如 `ED A0 80`）后会走 MacRoman 兼容路径，该罕见非规范输入属于已记录边界。
- **BEO 量化**：先量化到分母 10000 的 rational（`round_half_away(v*10000)/10000`），再量化到分母 100 写 `double`；非有限值或 `|v| >= 21474836.5` 的非物理极端输入按显式解析失败处理。
- **语义边界**：本模块只做 DCP 指纹身份校验与 Profile 文件管理，不替代 DCP 渲染、DNG opcode 或色彩管线；遇到未覆盖语义一律返回 `Unsupported`，不产出伪造摘要。共享源码严禁 `Console.Write*`。
