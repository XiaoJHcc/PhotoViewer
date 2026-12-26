# Core/Identity — 照片身份探针、确定性匹配与兼容指纹（B0）

## 定位与上游链接

`namespace PhotoViewer.Core.Identity`（B0 基础原语）。基于可核验拍摄元数据建立跨路径、跨格式的确定性照片身份归一化、L1–L3 匹配与兼容特征指纹。

- 架构导览：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md)（ARCH-01）
- 上游规范：[Design/backend/02-identity-db.md](../../../Design/backend/02-identity-db.md)（IDEN-01–05）

## 依赖与消费边界

- **依赖**：零内部依赖汇点（仅依赖 BCL）。
- **主要消费方**：B1 `Core.Database`、`Core.Exif`；B2 `Core.Library`、`Core.Rating`、`Core.AI`；B3 `ViewModels.Analysis`；B4 `PhotoViewer.Mac`；`Tools/`。
- **硬边界**：零 I/O、零数据库与 EXIF 解析依赖；严禁视觉相似度、文件名模糊匹配或文件修改时间参与身份判定（仅 `PhotoFingerprint` 按 `IDEN-05` 作为 `features.db` 兼容指纹在无 EXIF 时允许调用方传入 UTC 修改时间回退）。

## 代码文件索引

| 文件 | 核心类型 | 职责 |
|---|---|---|
| [PhotoIdentityProbe.cs](PhotoIdentityProbe.cs) | `PhotoIdentityProbe` | 不可变身份探针（墙钟、时区、亚秒、主文件名、机身与曝光签名），提供 L1 强唯一键判定与只补空列的 `Enrich`。 |
| [PhotoIdentityText.cs](PhotoIdentityText.cs) | `PhotoIdentityText`（`internal`） | 探针、匹配与库列共用的字段规范化口径（墙钟秒精度 `Unspecified`、3 位亚秒毫秒、机身大写、主名小写、`+08:00` 时区）。 |
| [PhotoIdentityMatcher.cs](PhotoIdentityMatcher.cs) | `PhotoIdentityCandidate`、`PhotoIdentityMatchKind`、`PhotoIdentityMatch`、`PhotoIdentityMatcher` | L1 → L2 → L3 确定性阶梯匹配；同层多候选一律 `Ambiguous`，缺墙钟且无 L1 强键为 `Unidentifiable`。 |
| [PhotoFingerprint.cs](PhotoFingerprint.cs) | `PhotoFingerprintInput`、`PhotoFingerprint` | 按 `IDEN-05` 生成 `features.db` 特征键（主文件名 + 拍摄墙钟字面值 + 亚秒）。原始文件名经 `StemFromFileName` 提取一次主名，已提取的主名保留内部点号。 |

## 本模块硬约束

- **禁止修改时间回退身份**：`PhotoIdentityProbe` 与 `PhotoIdentityMatcher` 严禁以 `ModifiedDate` 充当拍摄时间。仅 `PhotoFingerprint` 在缺少 EXIF 拍摄时间时可按 `IDEN-05` 回退到 UTC 修改时间，两者皆无则拒绝计算。
- **L1–L3 严格阶梯**：L1（UMID / 序列号 + ImageUniqueID / 序列号 + 快门计数）→ L2（同墙钟 + 同名或别名）→ L3（同墙钟 + 亚秒 + 机型 + 曝光签名）；同层命中多候选即返回 `Ambiguous`，不降级猜测；全零唯一串与零快门计数属占位值，不参与 L1。
- **双向字段对称比较**：L2 仅比较双方都有值的机型、序列号与亚秒（允许 PTP 与本地 RAW 互补）；L3 要求亚秒与机型双方非空且一致，序列号与焦距/光圈/快门/ISO 双方有值必须一致。
- **只增不覆**：`Enrich` 只补全目标空列，绝不覆盖已有非空真值。
