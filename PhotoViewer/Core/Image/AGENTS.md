# Core/Image — 展示缓存与加载流水线（B2）

## 1. 定位与上游链接

`namespace PhotoViewer.Core.Image`

统一 LRU 展示缓存、分级解码协调、邻居代理预取、列表缩略图端口实现、分析图租约、分享导出与上屏完成信号。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/04-decode-cache.md](../../../Design/backend/04-decode-cache.md)（CACHE-01–08）· [Design/architecture.md §5.1/§5.5](../../../Design/architecture.md#51-图片加载流水线) · [Design/spec/image.md](../../../Design/spec/image.md) · [Design/spec/state.md](../../../Design/spec/state.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Imaging`、`Core.Platform`、`Core.Storage`；B1 `Core.Color`、`Core.Decoding`（含 `.Heif`）、`Core.Exif`、`Core.Memory`、`Core.Storage.IO`；B2 `Core.Library`。
- **主要消费方**：B2 `Core.AI`；B3 `Bootstrap`、`ViewModels.Analysis`、`ViewModels.Main*`、`ViewModels.Settings`；B4 `PhotoViewer.Apple`、`PhotoViewer.Benchmark`（`StressFlipDriver`）与四端原生壳。
- **硬边界**：`Core.Library` 零依赖本模块（只经 `IListThumbnailAccess` 消费）；本模块零依赖 `Core.AI`、`Core.Rating` 与 `ViewModels*`，严禁引用 UI 框架或原生位图类型。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [BitmapLoader.cs](BitmapLoader.cs) | 稳定门面：统一 LRU 与分级解码入口（解码器注入、代理适应区框与显示尺寸查询、预取/离线/缩略图/统计）。 |
| [BitmapCacheStore.cs](BitmapCacheStore.cs) | 统一缓存存储：主/缩略图分区、`(StorageItemId 身份值, ImageSizeClass)` 键、原子写入、`Supersedes`、跨档借用与 `CacheStatusChanged` 发布。 |
| [BitmapEvictionPolicy.cs](BitmapEvictionPolicy.cs) | 缓存淘汰策略：`IMemoryClient` 登记、有效容量推导、保留排名与 LRU 淘汰序、`EnsureCapacityAsync`、缩略图修剪与四级压力 `Trim`。 |
| [InflightDecodeCoordinator.cs](InflightDecodeCoordinator.cs) | 在途解码协调：去重与 `DecodeTicket` 单调提权、取消/准入拒绝重发、代理/Full 解码与 `SetActual` 实际字节复核。 |
| [AnalysisImageFacade.cs](AnalysisImageFacade.cs) | 批量分析取图：全分辨率/缩略图租约、`BatchAnalysisContext` 作用域、短命 sRGB8 转换、工作集准入与 `ReclaimForAnalysis`。 |
| [AnalysisImageLease.cs](AnalysisImageLease.cs) | 分析图租约：sRGB8 产物与工作集许可一次归还，推理期计入 root。 |
| [BitmapListThumbnails.cs](BitmapListThumbnails.cs) | `IListThumbnailAccess` 的缓存实现：Thumb 档查询/写入/移出与 `ThumbnailService` 解码。 |
| [BitmapPrefetcher.cs](BitmapPrefetcher.cs) | 邻居代理预取：窗口排序、队列剪枝、沿 P0 并行、滚动防抖；消费 `ApplicationActivityGate` 与 `StorageProfile`。 |
| [IPrefetchPorts.cs](IPrefetchPorts.cs) | 预取只读端口：`IPrefetchBrowseSource` / `IPrefetchSettingsSource` / `IPrefetchAnalysisPrewarmer`（实现与注入在 B3）。 |
| [PhotoLoadSession.cs](PhotoLoadSession.cs) | 主图展示会话：状态与展示代际闸、`SetFile`/`UpdateViewport`、`IDisplayLoadSignal`、`IMemoryClient` 与释放。 |
| [PhotoLoadSession.Loading.cs](PhotoLoadSession.Loading.cs) | 主图加载链路：真解码、低分辨率顶替预览与延迟加载态。 |
| [PhotoLoadSession.Enhancement.cs](PhotoLoadSession.Enhancement.cs) | 增强预览：开关与状态机、双槽弱引用增强缓存、待提交切换与后台增强。 |
| [IDisplayLoadSignal.cs](IDisplayLoadSignal.cs) | 上屏完成信号：代理/编码/同步缓存命中快照、订阅句柄与完成阶段。 |
| [ThumbnailService.cs](ThumbnailService.cs) | 缩略图来源枚举与按短边选源：HEIF 回退按容器/EXIF 比例换算长边，方向对齐 + letterbox，出口统一 sRGB8。 |
| [PhotoShareJpegExporter.cs](PhotoShareJpegExporter.cs) | 分享导出：全分辨率解码 → 归正方向 sRGB8 → 高质量临时 JPEG，或隔离目录流式复制。 |

## 4. 本模块硬约束与延伸文档

- **租约与全平台中立**：只用 `DecodedImage`、`IFileRef` 与纯托管像素；每次成功 `TryAcquire` 恰好一次 `Release`，淘汰只归还缓存租约，归零才回 `ImageBufferPool`。
- **锁与代际边界**：缓存闸内只做字典操作与租约归还，不等待解码，UI 事件异步投递且回调不得重入；解码先经 `MemoryGovernor.TryAcquire`（P0 豁免但记账），过期结果不上屏。
- **分级与跨档规则**：100% 及细节预览必走 Full；代理只用于适应态与快速上屏；跨档只借原实例与租约，F16 可满足 8 位、8 位不得满足 F16；P2/P3 只淘汰更差条目且已开跑沿 P0 并行项不随切图取消。
- **色彩与压测边界**：产物色彩单源由 `SkiaImageCodec` 的 `ColorSpace`/`IccProfile` 声明；`StressFlipDriver`（`PhotoViewer.Benchmark`）仅随 `DEBUG`/`PHOTOVIEWER_BENCHMARK` 编译，经 `IDisplayLoadSignal` 计时。
- **延伸文档**：[decode-pipeline.md](decode-pipeline.md) · [Core/Imaging](../Imaging/AGENTS.md) · [Core/Decoding](../Decoding/AGENTS.md) · [Core/Memory](../Memory/AGENTS.md) · [PhotoViewer.Heif](../../../PhotoViewer.Heif/AGENTS.md)
