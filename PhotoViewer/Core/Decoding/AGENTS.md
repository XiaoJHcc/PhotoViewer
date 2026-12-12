# Core/Decoding — 调度器、编解码器与解码端口（B1）

`namespace PhotoViewer.Core.Decoding`（`Heif/` 为 `PhotoViewer.Core.Decoding.Heif`）。向下消费 `Core.Imaging` 的像素载体与纯几何、`Core.Memory` 的缓冲池与票面、`Core.Color` 的色彩转换；平台编解码实现（ImageIO / WIC / MediaCodec）由四端在启动期注入，libheif 软件回落经本命名空间的回落端口由 B4 `PhotoViewer.Heif` 实现。

| 文件 | 职责 |
|---|---|
| [DecodeScheduler.cs](DecodeScheduler.cs) | P0–P3 统一调度：去重/提优先级、P0 让位、沿 P0 并行独立通道（上限可为 0）、按轮次剪枝排队项。 |
| [DisplayCrop.cs](DisplayCrop.cs) | 显示朝向 1:1 方形细节裁剪：坐标反映射后只裁小块（`SkiaImageCodec.Crop` + `ColorEngine` + 方向置换）。 |
| [SkiaImageCodec.cs](SkiaImageCodec.cs) | 唯一像素原语：解码、代理缩放、方向、裁剪、保存；8 位缩小 ≥2× 先做级联盒式预滤波；保留源色域与元数据。 |
| [IPresentationImageDecoder.cs](IPresentationImageDecoder.cs) | 平台主图解码注入：按 `ProxyDecodeTarget`（适应区框/长边/Full）与编码产出；另提供已旋转 sRGB8 缩略子采样。 |
| [IPresentationEncodingPolicy.cs](IPresentationEncodingPolicy.cs) | 按尺寸档与压力协商展示编码；平台注入，Core 不判平台。 |
| [IQuickPreviewDecoder.cs](IQuickPreviewDecoder.cs) | 可选顶替预览：只判格式不 I/O；产物须报全分辨率源尺寸与待应用方向。 |
| [HeifLoader.cs](HeifLoader.cs) | HEIF 解码门面与 `IHeifDecoder` 端口：注入、代理口径、预旋转标记、CPU 预算与每请求独立诊断结果。 |
| [ILibHeifFallbackDecoder.cs](ILibHeifFallbackDecoder.cs) | libheif 软件回落端口：完整文件字节 → 目标（编码, 色彩空间）产物，同步返回 `HeifDecodeResult`；由 B4 `PhotoViewer.Heif` 实现，链接进 Windows / Android / 验证工具。 |
| [RawLoader.cs](RawLoader.cs) | RAW 解码门面：扩展名识别、平台分发、代理缩渲染与预旋转标记。 |
| [ImageEnhancer.cs](ImageEnhancer.cs) | CLHE 雾天增强：限对比直方图 + 保色度重建，只接受 8 位编码。 |
| [HistogramRenderer.cs](HistogramRenderer.cs) | 三通道叠加直方图；分区并行统计、F16 查表、支持取消。 |
| [ThumbnailSource.cs](ThumbnailSource.cs) | 缩略图来源 POCO：字节尺寸、类别、预旋转标记与加载闭包。 |
| [JpegDimensionReader.cs](JpegDimensionReader.cs) | 字节级 JPEG SOF 解析真实宽高。 |
| [Heif/HeifOrientationReader.cs](Heif/HeifOrientationReader.cs) | 直读 HEIF 主项 irot 的方向兜底。 |
| [DeviceCacheCapability.cs](DeviceCacheCapability.cs) | 设备缓存能力纯计算：张数估算、超限判定与固定文案。 |
| [Heif/HeifContainer.cs](Heif/HeifContainer.cs) | 纯托管 ISOBMFF 子集解析：主图/grid/thmb、属性、方向、色彩与位深。 |
| [Heif/FastHeifDecoder.cs](Heif/FastHeifDecoder.cs) | 自解析容器 + pvhevc 并行解瓦片；P0 优先的双闸与准入。 |
| [Heif/YuvImageConverter.cs](Heif/YuvImageConverter.cs) | YUV 融合转换：上采样/矩阵/缩放/量化一遍完成；超支持面拒绝。 |
| [Heif/HeifDecodeStats.cs](Heif/HeifDecodeStats.cs) | 整幅 HEIF 解码四段耗时环形统计，按 P0/后台分列。 |
| [Heif/IHeifHardwareTileDecoder.cs](Heif/IHeifHardwareTileDecoder.cs) | 平台硬件瓦片解码端口（Windows Media Foundation / Android MediaCodec 注入）。 |

## 硬约束

- **单向**：本命名空间可引用 `Core.Color`；`Core.Color` 零引用本命名空间（方向与字节序适配走 `Core.Imaging.PixelTransform`）。
- **色彩语义单源**：产物色彩只由 `SkiaImageCodec` 的 `ColorSpace`/`IccProfile` 声明，下游不按扩展名或位深猜色域。
- **F16 纯数值**：F16 缩放走面积平均/Mitchell、方向走 `PixelTransform` 整数置换，不经 Skia 画布；8 位仍走 canvas。
- **8 位预滤波**：缩小 ≥2× 的轴逐级减半（阶段尺寸 `max(dst, cur/2)`，低于 2× 的轴保持原长留给最终精修），严格 2:1 / 1:1 的级走 Linear 快路径、其余级面积平均，直到各轴 <2×，再由 Mitchell（代理）或 Linear（模型输入）精修；预滤波每次缩放只执行一次，行带并行与单线程共用同一输入、逐像素一致。
- **准入与票面**：解码入口按 `DecodeContext` 票面排队，准入统一经 `MemoryGovernor`（P0 豁免但记账）。
- **回落端口**：libheif 软件回落只经 `ILibHeifFallbackDecoder`（B1 契约），实现方是 B4 `PhotoViewer.Heif`；Apple 端不链接，本命名空间不引用 B4 类型。
- **方向契约**：产物若已预旋转（ImageIO / libheif）则 `Orientation` 恒 1，并声明 `OutputPreRotated`，`BitmapLoader` 不再二次旋转。
