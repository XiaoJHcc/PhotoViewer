# Core/Exif — 元数据读取与容器结构原语（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Exif`（`Sony/` 子目录当前同属 `PhotoViewer.Core.Exif`）。承载 EXIF/XMP/MakerNote 元数据读取编排、多容器 canonical XMP 只读定位、最小区间原位改写原语、本地调色 sidecar 写器与会话级元数据缓存；上游见 [docs/backend-architecture.md](../../../docs/backend-architecture.md)、[00-architecture.md](../../../Design/backend/00-architecture.md)、[03-exif-rating.md](../../../Design/backend/03-exif-rating.md)（EXIF-01–06）、[scope.md SCOPE-07](../../../Design/spec/scope.md)、[rating.md](../../../Design/spec/rating.md)、[architecture.md §5.3](../../../Design/architecture.md#53-评分与元数据同步) 与 [DEV.md#exif-字段名称](../../../DEV.md#exif-字段名称)。

## 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Storage`、`Core.Platform`（`DiskWriteTracker` 不可取消写盘追踪）；B1 `Core.Storage.IO`（元数据预读流、只读探测封装与 `StorageWriteLock` 物理写事务锁）。
- **主要消费方**：B2 `Core.Library`、`Core.Image`、`Core.Rating`（含 `.Sync`）、`Core.AI`；B3 `ViewModels.Analysis`、`ViewModels.Main`（含 `.File`）、`ViewModels.Tools`；B4 四端头工程。
- **硬边界**：禁止向上依赖 B2/B3/B4，不依赖其他功能性 B1 模块（`Database`/`Settings`/`Memory`/`Color`/`Decoding`）；全来源评分事务与星级矩阵同步归 B2 `Core.Rating`。

## 代码文件索引

| 分组 | 文件 | 职责 |
|---|---|---|
| 读取与模型 | [ExifLoader.cs](ExifLoader.cs) | EXIF/XMP 顶层编排（`LoadExifDataAsync`/`LoadRatingSourcesAsync`/`LoadCaptureDateAsync`/`LoadIdentityProbeAsync`），经 `OpenMetadataReadAsync` 读取。 |
| | [SessionMetadataCache.cs](SessionMetadataCache.cs) | 工作区会话级拍摄时间与评分缓存。 |
| | [PrefetchedMetadataExtensions.cs](PrefetchedMetadataExtensions.cs) | 枚举阶段预取元数据转 `PhotoIdentityProbe`：只透传协议真实字段，禁止以修改时间补拍摄时间。 |
| | [ExifFingerprintFactory.cs](ExifFingerprintFactory.cs) | 从 `ExifData` 构建 `PhotoFingerprintInput`：EXIF 墙钟原值直用，缺失时文件修改时间先转 UTC。 |
| | [ExifModels.cs](ExifModels.cs) | `ExifData` / `MetadataGroup` / `MetadataTag` POCO（含机身序列号、ImageUniqueID 与原始时区偏移）。 |
| | [ExifDisplayConverters.cs](ExifDisplayConverters.cs) | `ExifDisplayFormat`：控制栏 EXIF 摘要格式化（TOOLBAR-05），缺失值显示 `--`。 |
| 翻译与分组 | [ExifMetadataGrouper.cs](ExifMetadataGrouper.cs) | 展开 MetadataExtractor 目录并按中英文标签表与取值表分组翻译。 |
| | [ExifChinese.cs](ExifChinese.cs) / [ExifChinese.Generated.cs](ExifChinese.Generated.cs) | 中文标签名手工覆盖表与 `Tools/*.py` 生成基线。 |
| | [ExifToolTags.cs](ExifToolTags.cs) / [ExifToolTags.Generated.cs](ExifToolTags.Generated.cs) | 英文标签名/品牌覆盖表与 `Tools/*.py` 生成基线。 |
| | [ExifToolValues.cs](ExifToolValues.cs) / [ExifToolValues.Generated.cs](ExifToolValues.Generated.cs) | EXIF 取值翻译手工覆盖表与 `Tools/*.py` 生成基线。 |
| 评分与容器 | [XmpRatingReader.cs](XmpRatingReader.cs) | `xap:Rating` 语义解析唯一口径（Missing/Rated/Rejected/Invalid/Conflict/Unreadable）。 |
| | [RatingSourceReader.cs](RatingSourceReader.cs) | 枚举内嵌与已存在 sidecar 全来源，产出 `RatingSourceState` 与线程安全 `RatingSidecarIndex`（`Register` 同身份去重，`Replace` 同身份也原子替换引用并推进 `Version`）。 |
| | [XmpRatingSpanLocator.cs](XmpRatingSpanLocator.cs) | XML/RDF 结构定位 `xap:Rating`；`TryCreateEdit` / `TryCreateInsertion` 生成最小区间改写计划，`TryNormalizeRatingWhitespace` 恢复 Rating 邻域空白余量。 |
| 调色 sidecar | [XmpDevelopModel.cs](XmpDevelopModel.cs) | `XmpDevelopScalarEdit`（命名空间 URI + localName + value）、纯调色基线参数 `XmpDevelopBaseline`（不含文件名与 Rating 文件事实）、命名空间常量与结果记录。 |
| | [XmpDevelopEditor.cs](XmpDevelopEditor.cs) | `XmpDevelopEditor`：受控 `XDocument`（禁 DTD）纯内存 `crs` 标量合并，保持属性/简单元素形态，执行非目标结构语义、`Table_*` SHA-256、Rating 语义与 `-1 ↔ 5` 原位预演硬自检。 |
| | [XmpDevelopScalarReader.cs](XmpDevelopScalarReader.cs) | `XmpDevelopScalarReader`：从完整 XMP 包只读提取可交给 `UpdateAsync` 的 `crs` 标量编辑（排除受保护字段/`Table_*`/嵌套结构）、`ScalarMap`/`DiffScalarEdits` 快照比较辅助，以及基线读取 `ReadBaseline`（严格）/`TryReadBaseline`（缺 Look/绝对温等返回 false）。 |
| | [XmpDevelopBaseline.cs](XmpDevelopBaseline.cs) | `XmpDevelopBaselineBuilder.BuildPacket` / `VerifyPacket(rawFileName, rating, baseline)`：完整确定性 PV 15.4 基线（含 xpacket、Look、白平衡与各组默认标量/空选区 `PointColors`/`ColorVariance`，不写 `crs:Version` 或 Adobe UUID/Copyright）与自检。 |
| | [XmpDevelopSidecarWriter.cs](XmpDevelopSidecarWriter.cs) | `XmpDevelopSidecarWriter`：本地专有 RAW `<stem>.xmp` 事务写器（`CreateAsync(IFileRef rawFile, ...)` 同时锁 RAW 与预期 sidecar ID 并在锁内播种内嵌 Rating、不覆盖原子新建；`UpdateAsync` 限 `.xmp` 文件名、写前 revision + 全包复核、原子替换、写后新句柄回读与条件补偿）。 |
| | [XmpRatingStore.cs](XmpRatingStore.cs) | `IXmpRatingStore`、`IXmpContainerAdapter` 契约与预检/提交/回执模型。 |
| | [XmpRatingStoreFactory.cs](XmpRatingStoreFactory.cs) | 按格式选择内嵌容器适配器（JPEG/HEIF/WebP/TIFF/RAW），PNG 写入返回 `Unsupported`。 |
| | [ContainerRatingStore.cs](ContainerRatingStore.cs) | canonical 包存储：读写预检、区间独占校验、revision 复核与失败回执。 |
| | [XmpFileContainerAdapter.cs](XmpFileContainerAdapter.cs) | 独立 `.xmp` sidecar 适配器：整文件即包（偏移 0），不存在或为空返回 null。 |
| | [XmpContainerIO.cs](XmpContainerIO.cs) | 按范围精确读与定长原位写原语，写后复核版本串，外部变更报 `ChangedExternally`。 |
| | [StorageRevisionTolerance.cs](StorageRevisionTolerance.cs) | 评分写入 revision 复核：大小与版本串精确，修改时间按介质 `RevisionTimeTolerance` 比较。 |
| | [JpegXmpContainerAdapter.cs](JpegXmpContainerAdapter.cs) | JPEG APP1 canonical XMP 只读定位：校验 marker 链与段长，多包拒绝。 |
| | [HeifXmpContainerAdapter.cs](HeifXmpContainerAdapter.cs) | HEIF `meta/iinf` + `iloc` XMP extent 只读定位：共享、多 extent 与项引用拒绝。 |
| | [TiffXmpContainerAdapter.cs](TiffXmpContainerAdapter.cs) | TIFF 家族 IFD0 tag 700 结构定位：有界遍历目录、外置数据与缩略图范围。 |
| | [PngXmpContainerAdapter.cs](PngXmpContainerAdapter.cs) | PNG 只读定位：未压缩 iTXt `XML:com.adobe.xmp`，逐 chunk 校验边界与 CRC。 |
| | [WebpXmpContainerAdapter.cs](WebpXmpContainerAdapter.cs) | WebP `XMP ` chunk 只读定位：RIFF 边界、长度与偶数对齐校验。 |
| Sony | [Sony/SonyMakernoteParser.cs](Sony/SonyMakernoteParser.cs) | Sony MakerNote 解析：对焦点/框、LensSpec BCD 与加密 tag 调度。 |
| | [Sony/SonyCipherTags.cs](Sony/SonyCipherTags.cs) / [Sony/SonyCipherTags.Generated.cs](Sony/SonyCipherTags.Generated.cs) | Sony 0x94xx / 0x9050 解密逻辑与 `Tools/*.py` 生成子表；`DecodeAccelerometer940F` 只做显示格式化。 |
| | [Sony/SonyAttitudeDecoder.cs](Sony/SonyAttitudeDecoder.cs) | 0x940F 加速度计唯一真源：三轴 m/s² 导出；已校准机型输出俯仰/横滚。 |

## 本模块硬约束

- **只读结构定位**：容器适配器只返回 canonical XMP 区间与记账上下文，不提供写入或重封装入口；禁止用正则、字符串搜索或全文扫描定位 XMP 与 `xap:Rating`，结构不唯一按 `Unsupported` 拒绝。
- **来源独立与事务归属**：内嵌 XMP 与已存在 `<stem>.xmp` 互为独立来源，主屏路径不创建缺失的 sidecar；全来源评分事务、补偿与结果状态只在 B2 `Core.Rating`（`RatingService`）编排。
- **调色写与评分原位写分离**：`XmpDevelop*` 只服务本地专有 RAW `<stem>.xmp`（SCOPE-07 / EXIF-06），限定本地路径与 `AtomicReplace`/`CreateChild` 能力，与评分共享 `StorageWriteLock` 和 `DiskWriteTracker`；只改显式 `crs` 标量并保留 `AlreadyApplied`/`HasSettings` 应用门禁、未知命名空间、`Table_*`、`FilterList`、`Look` 与 `CompatibleVersion`，不伪造 `crs:Version`、不改原始 RAW、不写 JPEG/DNG 内嵌或 Android SAF。评分写仍只走 `ContainerRatingStore` 最小区间原位写，禁止互用序列化路径。
- **原位安全证明与 PNG 只读**：预检与写前 revision 复核保持大小/版本精确并按 `StorageProfile.RevisionTimeTolerance` 比较修改时间，安全模式逐字节比对原始 XMP 包；PNG 内嵌只读，写入返回 `Unsupported`。
- **生成基线纪律**：4 份 `*.Generated.cs` 由 `Tools/*.py` 覆盖生成，手工修正只在非生成 companion 表中完成，字段名称遵循 [DEV.md#exif-字段名称](../../../DEV.md#exif-字段名称)。
