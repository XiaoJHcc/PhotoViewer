# Core/Decoding — 调度器、编解码器与解码端口（B1）

## 定位与上游链接

`namespace PhotoViewer.Core.Decoding`（`Heif/` 子目录为 `PhotoViewer.Core.Decoding.Heif`）。承载 P0–P3 统一解码调度、缩放/裁剪/增强/直方图原语、平台解码端口契约与快速 HEIF 软硬件解码器；上游见 [docs/backend-architecture.md](../../../docs/backend-architecture.md)、[00-architecture.md](../../../Design/backend/00-architecture.md)、[04-decode-cache.md](../../../Design/backend/04-decode-cache.md)（DEC-01–08、CACHE-05）与 [decode-pipeline.md](../Image/decode-pipeline.md)。

## 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Imaging`、`Core.Platform`、`Core.Storage`；B1 `Core.Memory`、`Core.Color`。
- **主要消费方**：B2 `Core.Image`、`Core.AI`；B3 `ViewModels.Analysis`、`ViewModels.Main`（含 `.File`）、`ViewModels.Settings`、`Bootstrap`；B4 四端头工程、`PhotoViewer.Apple`、`PhotoViewer.Heif`（实现 `ILibHeifFallbackDecoder`）。
- **硬边界**：禁止向上依赖 B2/B3/B4（不得引用 `PhotoViewer.Heif` 或头工程实现，libheif 回落只经 `ILibHeifFallbackDecoder` 端口）；同层单向消费 `Core.Color` 与 `Core.Memory`。

## 代码文件索引

| 文件 | 职责 |
|---|---|
| [DecodeScheduler.cs](DecodeScheduler.cs) | P0–P3 统一调度：去重/提权、P0 让位、独立并行通道（上限可为 0）、按轮次剪枝排队项。 |
| [SkiaImageCodec.cs](SkiaImageCodec.cs) | 唯一像素原语：解码、代理缩放、方向、裁剪、保存；8 位缩小 ≥2× 级联预滤波；保留源色域与元数据。 |
| [DisplayCrop.cs](DisplayCrop.cs) | 显示朝向 1:1 方形细节裁剪：坐标反映射后按小块裁剪（`SkiaImageCodec.Crop` + `ColorEngine` + `PixelTransform`）。 |
| [IPresentationImageDecoder.cs](IPresentationImageDecoder.cs) | 平台主图解码端口：按 `ProxyDecodeTarget` 与编码产出，另提供已旋转 sRGB8 缩略子采样。 |
| [IPresentationEncodingPolicy.cs](IPresentationEncodingPolicy.cs) | 按尺寸档与压力等级协商展示编码；由平台注入，共享层不判断操作系统。 |
| [IQuickPreviewDecoder.cs](IQuickPreviewDecoder.cs) | 可选顶替预览端口：只判格式不做 I/O；产物须报告全分辨率源尺寸与待应用方向。 |
| [HeifLoader.cs](HeifLoader.cs) | HEIF 解码门面与 `IHeifDecoder` 端口：注入、代理口径、`OutputPreRotated`、CPU 预算与每请求独立诊断。 |
| [ILibHeifFallbackDecoder.cs](ILibHeifFallbackDecoder.cs) | libheif 软件回落端口：文件字节 → 目标（编码, 色彩空间）同步返回 `HeifDecodeResult`；B4 `PhotoViewer.Heif` 实现。 |
| [RawLoader.cs](RawLoader.cs) | RAW 解码门面：扩展名识别、平台 `IRawDecoder` 分发、代理缩渲染、预旋转标记与每请求独立诊断。 |
| [ImageEnhancer.cs](ImageEnhancer.cs) | CLHE 雾天增强：限对比亮度直方图均衡 + 保色度线性重建，只接受 8 位编码。 |
| [HistogramRenderer.cs](HistogramRenderer.cs) | 三通道叠加直方图：分区并行统计、F16 查表、支持取消。 |
| [ThumbnailSource.cs](ThumbnailSource.cs) | 缩略图来源 POCO：字节尺寸、来源类别、预旋转标记与加载闭包。 |
| [JpegDimensionReader.cs](JpegDimensionReader.cs) | 字节级 JPEG SOF 标记解析真实传感器宽高。 |
| [DeviceCacheCapability.cs](DeviceCacheCapability.cs) | 设备缓存能力纯计算：张数估算、超限判定与告警文案。 |
| [Heif/HeifContainer.cs](Heif/HeifContainer.cs) | 纯托管 ISOBMFF 子集解析：公共模型、顶层解析入口，以及变换/属性汇总与方向折算。 |
| [Heif/HeifContainer.Boxes.cs](Heif/HeifContainer.Boxes.cs) | ISOBMFF 盒遍历与 `meta`/`iinf`/`iloc`/`iref`/`iprp`/`ipma` 属性盒解析。 |
| [Heif/HeifContainer.Extraction.cs](Heif/HeifContainer.Extraction.cs) | 主图/grid/thmb 解包、Annex-B 码流拼装与项数据/色彩/位深提取。 |
| [Heif/HeifOrientationReader.cs](Heif/HeifOrientationReader.cs) | 直读 HEIF 主项 `irot`/`imir` 的方向兜底解析器。 |
| [Heif/FastHeifDecoder.cs](Heif/FastHeifDecoder.cs) | 快速 HEIF 公共入口、配置/初始化、`pvhevc` P/Invoke 与原生平面内存估值；`pvhevc` 自定义加载器经 B0 `NativeLibraryResolver.RegisterLoader` 登记（同加载器幂等，外部解析器或同名冲突时捕获 `InvalidOperationException` 记 Debug 并回退默认探测，不让 `Configure` 抛配置异常），不单独安装程序集解析器。 |
| [Heif/FastHeifDecoder.Admission.cs](Heif/FastHeifDecoder.Admission.cs) | 并发准入双闸、解码排队通道、上下文池与空闲上下文内存记账。 |
| [Heif/FastHeifDecoder.Pipeline.cs](Heif/FastHeifDecoder.Pipeline.cs) | 容器解码编排：CPU 瓦片/缩略图项解码、硬件整图与瓦片路径及产物校验。 |
| [Heif/FastHeifDecoder.Encode.cs](Heif/FastHeifDecoder.Encode.cs) | YUV 输入组装、目标尺寸折算与目标编码/ICC 色彩引擎出口。 |
| [Heif/IHeifHardwareTileDecoder.cs](Heif/IHeifHardwareTileDecoder.cs) | 平台硬件瓦片与整图解码端口（Windows Media Foundation / Android MediaCodec 注入）。 |
| [Heif/YuvImageTypes.cs](Heif/YuvImageTypes.cs) | YUV 转换数据模型：`HeifChromaSampling`、`YuvTile`、`YuvImage`。 |
| [Heif/YuvImageConverter.cs](Heif/YuvImageConverter.cs) | YUV 融合转换入口、支持面校验、调度、LUT/基色矩阵与最终色彩换算。 |
| [Heif/YuvImageConverter.Plan.cs](Heif/YuvImageConverter.Plan.cs) | 转换计划：瓦片定位、采样几何与色彩系数预计算。 |
| [Heif/YuvImageConverter.Rows.cs](Heif/YuvImageConverter.Rows.cs) | 逐像素直通行转换与 YCbCr 采样/反矩阵。 |
| [Heif/YuvImageConverter.Resample.cs](Heif/YuvImageConverter.Resample.cs) | Mitchell–Netravali 可分离重采样、抽头表与临时缓冲工作区。 |
| [Heif/YuvImageConverter.F16.cs](Heif/YuvImageConverter.F16.cs) | 半浮点 RGBA 打包与半浮点位转换。 |
| [Heif/YuvImageConverter.Rgb8.cs](Heif/YuvImageConverter.Rgb8.cs) | 8 位 BGRA/RGBA 打包与量化。 |
| [Heif/HeifDecodeStats.cs](Heif/HeifDecodeStats.cs) | 整幅 HEIF 解码四段耗时环形统计，按 P0/后台分列。 |

## 本模块硬约束

- **色彩语义单源**：产物色彩只由 `SkiaImageCodec` 的 `ColorSpace`/`IccProfile` 声明，下游严禁按扩展名或位深猜测色域。
- **F16 纯数值路径**：F16 缩放走可分离面积平均/Mitchell、方向走 `PixelTransform` 整数置换，严禁经过 Skia 画布；8 位走 canvas。
- **8 位预滤波**：缩小 ≥2× 的轴逐级减半（阶段尺寸 `max(dst, cur/2)`，低于 2× 的轴保持原长留给最终精修），严格 2:1 / 1:1 级走 Linear 快路径、其余级面积平均，各轴 <2× 后再以 Mitchell（代理）或 Linear（模型输入）精修；每次缩放只执行一次，行带并行与单线程逐像素一致。
- **准入与回落边界**：解码按 `DecodeContext` 票面排队，准入经 `MemoryGovernor`（P0 豁免记账）；libheif 回落只经 `ILibHeifFallbackDecoder`（Apple 端不链接）。
- **方向契约**：产物若已预旋转（ImageIO / libheif）则 `Orientation` 恒为 1 并声明 `OutputPreRotated`，上层不二次旋转；PQ/HLG 明确拒绝，禁止以进程级共享状态传递解码错误。
