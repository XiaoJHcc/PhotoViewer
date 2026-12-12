# Core/Image — 展示缓存与加载流水线（B2）

## 1. 定位与上游链接

本目录是 B2 展示流水线：统一 LRU 缓存与分级解码门面、原生展示会话、邻居预取、列表缩略图服务、分析图租约、分享导出与上屏完成信号。像素载体与纯几何在 [Core/Imaging](../Imaging/AGENTS.md)（B0），调度/编解码/解码端口在 [Core/Decoding](../Decoding/AGENTS.md)（B1），缓冲池与解码票面在 [Core/Memory](../Memory/AGENTS.md)（B1），照片实体在 [Core/Library](../Library/AGENTS.md)（B2）。

上游与相关文档：[架构 §5.1 图片加载流水线](../../../Design/architecture.md#51-图片加载流水线) · [架构 §5.5 内存压力响应](../../../Design/architecture.md#55-内存压力响应) · [主图规范](../../../Design/spec/image.md) · [状态规范](../../../Design/spec/state.md) · [PhotoViewer.Heif 色彩口径](../../../PhotoViewer.Heif/AGENTS.md) · [解码流水线内部契约](decode-pipeline.md)

## 2. 代码索引

| 文件 | 职责 |
|---|---|
| [BitmapLoader.cs](BitmapLoader.cs) | 稳定门面：统一 LRU 与分级解码的对外入口，只做组合与转发（解码器注入、代理适应区框与显示尺寸查询、预取/离线/缩略图/统计入口）。 |
| [BitmapCacheStore.cs](BitmapCacheStore.cs) | 统一缓存存储：主/缩略图分区、`(StorageItemId 身份值, ImageSizeClass)` 统一键、原子 `TryAdd`/`TryUpdate` 与 `Supersedes`、跨档借用与保真判定、单图/整类失效与 `CacheStatusChanged` 发布。 |
| [BitmapEvictionPolicy.cs](BitmapEvictionPolicy.cs) | 缓存淘汰策略：`IMemoryClient` 登记、有效容量推导、保留排名与 LRU 淘汰序、`EnsureCapacityAsync`（先释放池空闲再按权限淘汰）、缩略图分区修剪与四级压力 `Trim`。 |
| [InflightDecodeCoordinator.cs](InflightDecodeCoordinator.cs) | 在途解码协调：去重与 `DecodeTicket` 单调提权、取消/准入拒绝自动重发、代理与 Full 解码本体、准入估算与 `SetActual` 实际字节复核。 |
| [AnalysisImageFacade.cs](AnalysisImageFacade.cs) | 批量分析取图：全分辨率/缩略图租约、`BatchAnalysisContext` 作用域、短命 sRGB8 转换、工作集准入与 `ReclaimForAnalysis` 定向回收。 |
| [BitmapListThumbnails.cs](BitmapListThumbnails.cs) | 列表缩略图端口的缓存实现：Thumb 档查询/写入/移出与 `ThumbnailService` 解码，供 `ImageFile` 经 `IListThumbnailAccess` 消费。 |
| [BitmapPrefetcher.cs](BitmapPrefetcher.cs) | 邻居代理预取：浏览窗口排序、队列剪枝、沿 P0 并行、滚动防抖；统一消费 `ApplicationActivityGate` 并保留诊断计数，按当前文件 `StorageProfile` 收口预取半径、后台并发与沿 P0 深度；当前图/列表/设置经只读端口、分析预热经回调端口消费（CACHE-06）。 |
| [IPrefetchPorts.cs](IPrefetchPorts.cs) | 预取只读端口：浏览侧当前照片/列表快照/翻页方向/分析栏可见性，设置侧窗口份数与后台并发及变化通知，另含分析预热回调；实现与注入在 B3 编排层。 |
| [PhotoLoadSession.cs](PhotoLoadSession.cs) | 展示会话：代际闸、代理↔Full 单调升级、顶替预览、增强与状态出口。 |
| [AnalysisImageLease.cs](AnalysisImageLease.cs) | 分析图租约：sRGB8 产物与工作集许可一次归还，推理期计入 root。 |
| [IDisplayLoadSignal.cs](IDisplayLoadSignal.cs) | 上屏完成信号：代理/编码/同步缓存命中快照、订阅句柄与完成阶段。 |
| [ThumbnailService.cs](ThumbnailService.cs) | 缩略图来源枚举与按短边选源：HEIF 回退按容器/EXIF 比例换算长边，方向对齐 + letterbox，出口统一 sRGB8。 |
| [PhotoShareJpegExporter.cs](PhotoShareJpegExporter.cs) | MENU-09 分享导出：全分辨率解码 → 归正方向 sRGB8 → 高质量临时 JPEG，或隔离目录流式复制。 |

## 3. 本模块硬约束

- **全平台中立**：只用 `DecodedImage`、`IFileRef` 与纯托管像素；不引用 UI 框架或平台位图类型。
- **租约配对**：每次成功 `TryAcquire` 恰好一次 `Release`；缓存淘汰只释放自己那份，归零才回池。
- **锁边界**：全清、容量清理、压力修剪与定向回收共用缓存闸；容量保障由容量信号量串行，缩略图超限修剪独立执行，在途解码使用并发字典。持缓存闸期间只做字典操作与纯托管租约归还，不等待解码，仅异步投递 UI 事件且回调内不得重入缓存闸。
- **100% 必走 Full**：放大到物理 100% 及细节预览只消费 Full；代理仅用于适应态与快速上屏。
- **色彩语义单源**：产物色彩只由 `SkiaImageCodec` 的 `ColorSpace`/`IccProfile` 声明，下游不按扩展名或位深猜色域。
- **准入与代际**：一切解码先经 `MemoryGovernor.TryAcquire`（P0 豁免但记账），结果仅在代际仍当前时上屏。
- **跨档不降保真**：跨档命中只借原实例与租约；F16 可满足 8 位请求，8 位不得满足 F16 请求。
- **预取只解代理**：邻居只预载代理，当前图也不预热 Full；Full 只在放大超出代理能力或分析栏可见时按需解码。
- **预取不挤重要条目**：P2/P3 只淘汰排名更差的条目；已开跑的沿 P0 并行项不随轮次取消。
- **领域实体不反向依赖**：`ImageFile`（`Core.Library`）只经 `IListThumbnailAccess` 消费列表缩略图，本模块持有实现；`Core.Library` 零引用本命名空间。
- **压测驱动器位置**：`StressFlipDriver.cs` 在 `PhotoViewer/` 工程根、命名空间 `PhotoViewer.Benchmark`，只在 `DEBUG` 或 `PHOTOVIEWER_BENCHMARK`（`-p:PhotoViewerBenchmark=true`）构建中编译，经 `IDisplayLoadSignal` 计时；本目录只提供契约。

## 4. 延伸文档

模块内部机制、并发不变量与重采样/CLHE/HEIF 细则见 [decode-pipeline.md](decode-pipeline.md)。
