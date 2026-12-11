# Core/Image — 解码、缓存与加载会话

## 1. 定位与上游链接

本目录负责像素契约与缓冲池、分级解码与统一缓存、原生展示会话、邻居预取与优先级调度、缩略图/HEIF/RAW 解码门面，以及方向、裁剪、直方图与雾天增强；展示编码由平台注入策略协商，Core 不含平台判断。

上游与相关文档：[架构 §5.1 图片加载流水线](../../../Design/architecture.md#51-图片加载流水线) · [架构 §5.5 内存压力响应](../../../Design/architecture.md#55-内存压力响应) · [主图规范](../../../Design/spec/image.md) · [状态规范](../../../Design/spec/state.md) · [PhotoViewer.Heif 色彩口径](../../../PhotoViewer.Heif/AGENTS.md) · [解码流水线内部契约](decode-pipeline.md)

## 2. 代码索引

| 文件 | 职责 |
|---|---|
| [IPresentationImageDecoder.cs](IPresentationImageDecoder.cs) | 平台主图解码注入：按 `ProxyDecodeTarget`（适应区框/长边/Full）与编码产出，旧长边签名继续兼容；另提供已旋转 sRGB8 缩略子采样。 |
| [IPresentationEncodingPolicy.cs](IPresentationEncodingPolicy.cs) | 按尺寸档与压力协商展示编码；平台注入，Core 不判平台。 |
| [IQuickPreviewDecoder.cs](IQuickPreviewDecoder.cs) | 可选顶替预览：只判格式不 I/O；产物须报全分辨率源尺寸与待应用方向。 |
| [IDisplayLoadSignal.cs](IDisplayLoadSignal.cs) | 上屏完成信号：代理/编码/同步缓存命中快照、订阅句柄与完成阶段。 |
| [DecodedImage.cs](DecodedImage.cs) | 平台中立像素载体：编码、色彩、源尺寸、方向、ICC 与引用租约。 |
| [ImageBufferPool.cs](ImageBufferPool.cs) | 分档像素池：租用/归还、空闲上限、压力拒收、定向释放、退出清空与后台 GC。 |
| [ImageSizeClass.cs](ImageSizeClass.cs) | Thumb / Proxy / Full 尺寸档，统一缓存键的一维。 |
| [DecodeSizeHint.cs](DecodeSizeHint.cs) | Full、ProxyTo(maxLongEdge) 或 ProxyFit(ProxyFitBox) 尺寸档提示，统一归一为 `ProxyDecodeTarget`。 |
| [ProxyFitBox.cs](ProxyFitBox.cs) | 代理适应区像素框与解码目标：按单图显示朝向解析长边、3:2 适屏像素估算（封顶 3300 万）。 |
| [DecodeContext.cs](DecodeContext.cs) | AsyncLocal 解码票面：优先级与 Alongside 只升不降。 |
| [DecodeScheduler.cs](DecodeScheduler.cs) | P0–P3 统一调度：去重/提优先级、P0 让位、沿 P0 并行独立通道（上限可为 0）、按轮次剪枝排队项。 |
| [SkiaImageCodec.cs](SkiaImageCodec.cs) | 唯一像素原语：解码、代理缩放、方向、裁剪、保存；保留源色域与元数据。 |
| [ImageOrientationMapping.cs](ImageOrientationMapping.cs) | 容器方向码→显示旋转/镜像，及显示点→容器点的唯一映射。 |
| [ImageOrientationInfo.cs](ImageOrientationInfo.cs) | 统一 HEIF 旋转与 EXIF 方向的显示几何及传感器原始尺寸。 |
| [DisplayCrop.cs](DisplayCrop.cs) | 显示朝向 1:1 方形细节裁剪：坐标反映射后只裁小块。 |
| [ImageEnhancer.cs](ImageEnhancer.cs) | CLHE 雾天增强：限对比直方图 + 保色度重建，只接受 8 位编码。 |
| [HistogramRenderer.cs](HistogramRenderer.cs) | 三通道叠加直方图；分区并行统计、F16 查表、支持取消。 |
| [BitmapLoader.cs](BitmapLoader.cs) | 统一 LRU + 分级解码：准入、在途去重、跨档复用、排名淘汰、分析取图。 |
| [BitmapPrefetcher.cs](BitmapPrefetcher.cs) | 邻居代理预取：浏览窗口排序、队列剪枝、沿 P0 并行、滚动防抖；统一消费 `ApplicationActivityGate` 并保留诊断计数，按当前文件 `StorageProfile` 收口预取半径、后台并发与沿 P0 深度；当前图/列表/设置经只读端口、分析预热经回调端口消费（CACHE-06）。 |
| [IPrefetchPorts.cs](IPrefetchPorts.cs) | 预取只读端口：浏览侧当前照片/列表快照/翻页方向/分析栏可见性，设置侧窗口份数与后台并发及变化通知，另含分析预热回调；实现与注入在 B3 编排层。 |
| [PhotoLoadSession.cs](PhotoLoadSession.cs) | 展示会话：代际闸、代理↔Full 单调升级、顶替预览、增强与状态出口。 |
| [AnalysisImageLease.cs](AnalysisImageLease.cs) | 分析图租约：sRGB8 产物与工作集许可一次归还，推理期计入 root。 |
| [BatchAnalysisContext.cs](BatchAnalysisContext.cs) | 批量分析意图：内存 CAS 准入、共享 CPU 调度器、取消代际与 root 背压。 |
| [DeviceCacheCapability.cs](DeviceCacheCapability.cs) | 设备缓存能力纯计算：张数估算、超限判定与固定文案。 |
| [ThumbnailService.cs](ThumbnailService.cs) | 缩略图来源枚举与按短边选源：HEIF 回退按容器/EXIF 比例换算长边，方向对齐 + letterbox，出口统一 sRGB8。 |
| [ThumbnailSource.cs](ThumbnailSource.cs) | 缩略图来源 POCO：字节尺寸、类别、预旋转标记与加载闭包。 |
| [JpegDimensionReader.cs](JpegDimensionReader.cs) | 字节级 JPEG SOF 解析真实宽高。 |
| [HeifOrientationReader.cs](HeifOrientationReader.cs) | 直读 HEIF 主项 irot 的方向兜底。 |
| [HeifLoader.cs](HeifLoader.cs) | HEIF 解码门面：注入、代理口径、预旋转标记、CPU 预算与每请求独立诊断结果。 |
| [RawLoader.cs](RawLoader.cs) | RAW 解码门面：扩展名识别、平台分发、代理缩渲染与预旋转标记。 |
| [ImageFile.cs](ImageFile.cs) | 单文件状态：身份探针、EXIF、评分来源、缩略图查询视图与元数据世代；列表首读与排序/评分共用同一次目录解析。 |
| [PhotoGroupMap.cs](PhotoGroupMap.cs) | 同名 RAW/HEIF/JPG 合并分组：代表 + 伴侣、索引与评分冲突聚合。 |
| [ZoomPresets.cs](ZoomPresets.cs) | 预设缩放档位查询：取上/下最近一档，端点返回 null。 |
| [Heif/HeifContainer.cs](Heif/HeifContainer.cs) | 纯托管 ISOBMFF 子集解析：主图/grid/thmb、属性、方向、色彩与位深。 |
| [Heif/FastHeifDecoder.cs](Heif/FastHeifDecoder.cs) | 自解析容器 + pvhevc 并行解瓦片；P0 优先的双闸与准入。 |
| [Heif/YuvImageConverter.cs](Heif/YuvImageConverter.cs) | YUV 融合转换：上采样/矩阵/缩放/量化一遍完成；超支持面拒绝。 |
| [Heif/HeifDecodeStats.cs](Heif/HeifDecodeStats.cs) | 整幅 HEIF 解码四段耗时环形统计，按 P0/后台分列。 |

## 3. 本模块硬约束

- **全平台中立**：只用 `DecodedImage`、`IFileRef` 与纯托管像素；不引用 UI 框架或平台位图类型。
- **租约配对**：每次成功 `TryAcquire` 恰好一次 `Release`；缓存淘汰只释放自己那份，归零才回池。
- **100% 必走 Full**：放大到物理 100% 及细节预览只消费 Full；代理仅用于适应态与快速上屏。
- **色彩语义单源**：产物色彩只由 `SkiaImageCodec` 的 `ColorSpace`/`IccProfile` 声明，下游不按扩展名或位深猜色域。
- **F16 纯数值**：F16 缩放走面积平均/Mitchell、方向走整数置换，不经 Skia 画布；8 位仍走 canvas。
- **准入与代际**：一切解码先经 `MemoryGovernor.TryAcquire`（P0 豁免但记账），结果仅在代际仍当前时上屏。
- **跨档不降保真**：跨档命中只借原实例与租约；F16 可满足 8 位请求，8 位不得满足 F16 请求。
- **预取只解代理**：邻居只预载代理，当前图也不预热 Full；Full 只在放大超出代理能力或分析栏可见时按需解码。
- **预取不挤重要条目**：P2/P3 只淘汰排名更差的条目；已开跑的沿 P0 并行项不随轮次取消。
- **压测驱动器位置**：`StressFlipDriver.cs` 在 `PhotoViewer/` 工程根，经 `IDisplayLoadSignal` 计时；本目录只提供契约。

## 4. 延伸文档

模块内部机制、并发不变量与重采样/CLHE/HEIF 细则见 [decode-pipeline.md](decode-pipeline.md)。
