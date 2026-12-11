# Core/Identity — 照片身份探针与确定性匹配

## 定位与上游链接

`namespace PhotoViewer.Core.Identity`

按 [存储介质适配、照片身份库与星级同步架构计划 §2.2](../../../Plans/storage-identity-rating-sync-plan.md) 建立跨路径、跨格式的照片身份归一：
只使用可核验的拍摄元数据，不参与视觉相似度聚类，也不以文件修改时间补拍摄时间。

## 代码索引

| 文件 | 职责 |
|---|---|
| [PhotoIdentityProbe.cs](PhotoIdentityProbe.cs) | 不可变身份探针：墙钟、时区、亚秒、原始主文件名、机身与曝光签名；构造时规范化，判定 L1 强唯一键，`Enrich` 只补空列。 |
| [PhotoIdentityText.cs](PhotoIdentityText.cs) | 字段规范化唯一口径：墙钟秒精度并统一 `Unspecified`、亚秒 3 位毫秒、厂商/机型 trim + upper、主文件名小写、时区 `+08:00`。 |
| [PhotoFingerprint.cs](PhotoFingerprint.cs) | `features.db` 特征缓存键（IDEN-05）：文件名 + 拍摄墙钟 + 亚秒的 v1 SHA1；EXIF 墙钟按字面值格式化、不做时区换算，无 EXIF 时由调用方传入 UTC 文件修改时间，两者皆无则 `TryCompute` 返回 false、`Compute` 拒绝计算。 |
| [PhotoIdentityMatcher.cs](PhotoIdentityMatcher.cs) | 候选与匹配结果类型；严格按 L1 → L2 → L3 判定，多候选一律 `Ambiguous`，缺墙钟且无 L1 强键为 `Unidentifiable`。 |

## 本模块硬约束

- 身份探针与匹配（`PhotoIdentityProbe`/`PhotoIdentityMatcher`）严禁以 `ModifiedDate` 回退；`PhotoFingerprint` 按 `IDEN-05` 作为 `features.db` 兼容指纹例外，允许无 EXIF 时使用 UTC `ModifiedDate` 回退。
- 匹配严格按 L1（UMID / 序列号 + ImageUniqueID / 序列号 + 快门计数）→ L2（同墙钟 + 同名或别名）→ L3（同墙钟 + 亚秒 + 机型 + 曝光签名）执行；同一层级命中多个候选返回 `Ambiguous`，不继续降级猜测。全零唯一串与零快门计数属于占位值，不参与 L1。
- L2 只比较双方都有值的机型、序列号与亚秒，允许 PTP 无亚秒与本地 RAW 互补；L3 要求亚秒与机型双方非空且一致，序列号双方有值必须一致，焦距/光圈/快门/ISO 双方有值必须一致。
- `Enrich` 只补空列，绝不覆盖已存非空真值；历史 v1 指纹在无 EXIF 墙钟时按 `IDEN-05` 使用 UTC 文件修改时间回退。
- 严禁视觉相似度、文件名模糊匹配与文件修改时间参与身份判定。
