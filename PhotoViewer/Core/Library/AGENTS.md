# Core/Library — 照片目录领域实体（B2）

## 1. 定位与上游链接

`namespace PhotoViewer.Core.Library`

目录浏览与评分事务的照片领域实体、同名格式合并分组及列表缩略图访问端口。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/00-architecture.md](../../../Design/backend/00-architecture.md) · [Design/backend/03-exif-rating.md](../../../Design/backend/03-exif-rating.md)（EXIF-04）· [Design/spec/rating.md](../../../Design/spec/rating.md) · [Design/spec/filter.md](../../../Design/spec/filter.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Diagnostics`、`Core.Identity`、`Core.Imaging`、`Core.Platform`、`Core.Storage`；B1 `Core.Exif`、`Core.Settings`。
- **主要消费方**：B2 `Core.Image`、`Core.Rating`、`Core.AI`；B3 `ViewModels.Analysis`、`ViewModels.Main*`、`ViewModels.Tools`；B4 `PhotoViewer.Apple` 与四端原生壳。
- **硬边界**：零依赖 `Core.Image`、`Core.Rating`、`Core.AI` 与 `ViewModels*`；缩略图读取只经注入端口，不回指缓存实现。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [ImageFile.cs](ImageFile.cs) | 单文件领域实体：身份探针、EXIF、评分来源、缩略图视图与元数据世代；列表首读与排序/评分共用目录解析。 |
| [PhotoGroupMap.cs](PhotoGroupMap.cs) | 同名 RAW/HEIF/JPG 合并分组：代表与伴侣、组级索引、评分冲突聚合与策略端口（`PhotoGroup`、`PhotoGroupMap`、`PhotoFormatRule`、`IRatingPolicySource`）。 |
| [ListThumbnailAccess.cs](ListThumbnailAccess.cs) | 列表缩略图端口 `IListThumbnailAccess`：缓存查询、写入、移出与异步解码，实现由 B2 `Core.Image` 注入。 |

## 4. 本模块硬约束

- **缩略图端口**：`ImageFile.Thumbnail` 只是端口视图，淘汰与释放归缓存所有；未注入端口时没有缩略图视图，构造列表项的一方负责注入。
- **元数据世代**：刷新、外部评分写入与清除 EXIF 都推进世代；在途读取回写前核对，过期结果整批丢弃。
- **组为唯一真源**：显示名与星级冲突从 `PhotoGroup` 计算，文件不自行缓存组级结论。
- **策略按需读取**：数据库开放状态与写入方式经 `IRatingPolicySource` 按当前生效设置读取，不固化构造期快照。
