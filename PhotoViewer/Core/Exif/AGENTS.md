# Core/Exif — 元数据读写

## 定位与上游链接

`namespace PhotoViewer.Core.Exif`（与目录一一对应，`Sony/` 子目录归属同一命名空间）。
评分来源、写入与事务口径见 [RATING-01–06](../../../Design/spec/rating.md)，跨模块接线见 [架构 §5.3](../../../Design/architecture.md#53-评分与元数据同步)，
字段命名规则见 [DEV.md#exif-字段名称](../../../DEV.md#exif-字段名称)。

## 代码索引

| 文件 | 职责 |
|---|---|
| [PrefetchedMetadataExtensions.cs](PrefetchedMetadataExtensions.cs) | 枚举阶段元数据转身份探针：只透传协议已给字段，不以文件修改时间补拍摄时间。 |
| [ExifLoader.cs](ExifLoader.cs) | EXIF/XMP 顶层编排：`LoadExifDataAsync`、`LoadRatingSourcesAsync`、`LoadCaptureDateAsync`、轻量 `LoadIdentityProbeAsync`（单次读取同时给出墙钟、身份探针与内嵌评分）；元数据开流经 `OpenMetadataReadAsync`，禁止扫流的介质命中枚举元数据时零开流。 |
| [SessionMetadataCache.cs](SessionMetadataCache.cs) | 会话级拍摄时间与评分缓存。 |
| [XmpRatingReader.cs](XmpRatingReader.cs) | `xap:Rating` 解析唯一口径：Missing / Rated / Rejected / Invalid / Conflict / Unreadable。 |
| [RatingSourceReader.cs](RatingSourceReader.cs) | 枚举内嵌与已存在 sidecar 的全部来源，产出 `RatingSourceState` / 线程安全 `RatingSidecarIndex`（单条目注册/失效与单调版本）。 |
| [XmpRatingSpanLocator.cs](XmpRatingSpanLocator.cs) | 结构化定位 `xap:Rating`；`TryCreateEdit` / `TryCreateInsertion` 生成最小改写，见 [RATING-01–06][rating] / [§5.3][arch]。 |
| [ExifFingerprintFactory.cs](ExifFingerprintFactory.cs) | 从 `ExifData` 构建 `Core.Identity.PhotoFingerprintInput`：EXIF 墙钟原值直用，无 EXIF 时把文件修改时间先转 UTC，两者皆无返回 null / false。 |
| [ExifModels.cs](ExifModels.cs) | `ExifData` / `MetadataGroup` / `MetadataTag` POCO 与评分来源快照；`ExifData` 另含机身序列号、ImageUniqueID 与原始时区偏移。 |
| [ExifMetadataGrouper.cs](ExifMetadataGrouper.cs) | 展开 MetadataExtractor 目录并按 `ExifChinese` / `ExifToolTags` / `ExifToolValues` 翻译。 |
| [ExifChinese.cs](ExifChinese.cs) | 中文标签名覆盖表；生成基线见 `ExifChinese.Generated.cs`。 |
| [ExifToolTags.cs](ExifToolTags.cs) | 英文标签名与品牌覆盖表；生成基线见 `ExifToolTags.Generated.cs`。 |
| [ExifToolValues.cs](ExifToolValues.cs) | EXIF 取值翻译；生成基线见 `ExifToolValues.Generated.cs`。 |
| [ExifDisplayConverters.cs](ExifDisplayConverters.cs) | `ExifDisplayFormat`：控制栏 EXIF 摘要格式（TOOLBAR-05），缺失为 `--`。 |
| [XmpRatingStore.cs](XmpRatingStore.cs) | `IXmpRatingStore` 契约与预检/提交/回执模型；适配器只读 canonical 包。 |
| [XmpRatingStoreFactory.cs](XmpRatingStoreFactory.cs) | 按格式选择内嵌存储：JPEG / HEIF / WebP / TIFF / RAW。 |
| [ContainerRatingStore.cs](ContainerRatingStore.cs) | canonical 包来源存储：读写预检、revision 复核与失败回执；见 [RATING-01–06][rating] / [§5.3][arch]。 |
| [XmpFileContainerAdapter.cs](XmpFileContainerAdapter.cs) | 独立 `.xmp` 来源：整文件即包（偏移 0），不存在或为空返回 null。 |
| [XmpContainerIO.cs](XmpContainerIO.cs) | 按范围精确读与定长原位写原语，写后复核版本串，外部修改报 `ChangedExternally`。 |
| [StorageRevisionTolerance.cs](StorageRevisionTolerance.cs) | 评分写入的 revision 复核：大小/版本精确，修改时间按介质容差比较。 |
| [JpegXmpContainerAdapter.cs](JpegXmpContainerAdapter.cs) | JPEG APP1 canonical XMP 定位；marker 链与段长校验，多包拒绝。 |
| [HeifXmpContainerAdapter.cs](HeifXmpContainerAdapter.cs) | HEIF 家族 `meta/iinf` + `iloc` 定位 XMP extent；共享、多 extent 与项引用拒绝。 |
| [TiffXmpContainerAdapter.cs](TiffXmpContainerAdapter.cs) | TIFF 家族按 IFD0 tag 700 结构定位；有界遍历目录、外置数据与缩略图范围。 |
| [PngXmpContainerAdapter.cs](PngXmpContainerAdapter.cs) | PNG 只读：未压缩 iTXt `XML:com.adobe.xmp`，逐 chunk 校验边界与 CRC。 |
| [WebpXmpContainerAdapter.cs](WebpXmpContainerAdapter.cs) | WebP `XMP ` chunk 定位；RIFF 边界、长度与偶数对齐校验。 |
| [Sony/SonyMakernoteParser.cs](Sony/SonyMakernoteParser.cs) | Sony MakerNote：对焦点、LensSpec BCD、加密 tag 调度（含 0x940F）。 |
| [Sony/SonyCipherTags.cs](Sony/SonyCipherTags.cs) | Sony 0x94xx / 0x9050 解密；`DecodeAccelerometer940F` 只做显示格式化。 |
| [Sony/SonyAttitudeDecoder.cs](Sony/SonyAttitudeDecoder.cs) | 0x940F 加速度计唯一真源：三轴 m/s²；已校准机型输出俯仰/横滚。 |

> **生成文件**：[ExifChinese.Generated.cs](ExifChinese.Generated.cs)、[ExifToolTags.Generated.cs](ExifToolTags.Generated.cs)、[ExifToolValues.Generated.cs](ExifToolValues.Generated.cs)、[Sony/SonyCipherTags.Generated.cs](Sony/SonyCipherTags.Generated.cs) 由 `Tools/*.py` 覆盖生成；手工修正在非生成 companion 的覆盖表中完成。

## 本模块硬约束

- 容器适配器只读：只按格式结构定位 canonical XMP 包（偏移 + 长度），不提供写或恢复入口。
- 禁止用正则、字符串搜索或全文扫描定位 XMP 与 `xap:Rating`；结构不唯一按 `Unsupported` 处理。
- 内嵌 XMP 与已存在的 `<stem>.xmp` 是独立来源；不存在的 sidecar 不创建，存在时参与读写。
- 评分写回只经 `Core.Rating` 的 `RatingService`；本模块只提供来源读取与容器写入原语，事务、补偿与结果状态以 RATING-01–06 为准。
- 预检与写入前的 revision 复核保持大小/版本精确，修改时间按 `StorageProfile.RevisionTimeTolerance` 比较；安全模式仍以原始 XMP 包逐字节校验为准。
- EXIF / Sony 覆盖表只改非生成 companion，字段名称按 [DEV.md#exif-字段名称](../../../DEV.md#exif-字段名称) 执行。
- PNG 内嵌只读；`XmpRatingStoreFactory` 对 PNG 写入返回 `Unsupported`。

[rating]: ../../../Design/spec/rating.md
[arch]: ../../../Design/architecture.md#53-评分与元数据同步
