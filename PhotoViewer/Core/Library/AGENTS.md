# Core/Library — 照片目录领域实体（B2）

`namespace PhotoViewer.Core.Library`。领域实体只向下依赖 `Core.Storage` / `Core.Platform`（B0）与 `Core.Exif`（B1）；列表缩略图经注入端口消费，不回指 `Core.Image`。

| 文件 | 职责 |
|---|---|
| [ImageFile.cs](ImageFile.cs) | 单文件状态：身份探针、EXIF、评分来源、缩略图查询视图与元数据世代；列表首读与排序/评分共用同一次目录解析。 |
| [PhotoGroupMap.cs](PhotoGroupMap.cs) | 同名 RAW/HEIF/JPG 合并分组：代表 + 伴侣、索引与评分冲突聚合（`PhotoGroup`、`PhotoGroupMap`、`PhotoFormatRule`）。 |
| [ListThumbnailAccess.cs](ListThumbnailAccess.cs) | 列表缩略图端口：缓存查询、写入、移出与异步解码，实现由 B2 `Core.Image` 注入。 |

## 硬约束

- **缩略图端口**：`ImageFile.Thumbnail` 只是端口视图，淘汰与释放归缓存所有；未注入端口时没有缩略图视图，构造列表项的一方负责注入。
- **元数据世代**：刷新、外部评分写入与清除 EXIF 都推进世代；在途读取回写前核对，过期结果整批丢弃。
- **组为唯一真源**：显示名与星级冲突从 `PhotoGroup` 计算，文件不自行缓存组级结论。
- **策略读到时刻为止**：数据库开放状态与写入方式经 `IRatingPolicySource` 按需读取，不固化构造期快照。
