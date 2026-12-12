# Core/AI — 特征提取、相似聚类与派生分析计算（B2）

## 1. 定位与上游链接

`namespace PhotoViewer.Core.AI`

DINOv3 特征提取与相似聚类、CV 网格与抖动判定、分析派生现算与特征缓存；能力按 `PhotoViewerEdition=standard|ai` 在编译期分版。

上游链接：[docs/backend-architecture.md](../../../docs/backend-architecture.md) · [Design/backend/06-ai-analysis.md](../../../Design/backend/06-ai-analysis.md)（AI-01–07）· [Design/architecture.md §5.4/§5.5](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引) · [Design/spec/analysis.md](../../../Design/spec/analysis.md) · [Design/spec/similarity.md](../../../Design/spec/similarity.md) · [Design/spec/editions.md](../../../Design/spec/editions.md) · [Design/spec/scope.md](../../../Design/spec/scope.md)

## 2. 依赖与消费边界

- **依赖**：B0 `Core.Design`、`Core.Diagnostics`、`Core.Identity`、`Core.Imaging`、`Core.Platform`、`Core.Storage`；B1 `Core.Color`、`Core.Database`、`Core.Decoding`、`Core.Exif`、`Core.Memory`；B2 `Core.Library`、`Core.Image`。
- **主要消费方**：B3 `ViewModels.Analysis`、`ViewModels.Main*`、`ViewModels.Tools`；B4 `PhotoViewer.Apple` 与四端原生壳；`Tools/CvDebugTool`、`Tools/CoreContractCheck`。
- **硬边界**：严禁反向引用 `ViewModels*`；`PhotoViewer.csproj` 在标准版（`PhotoViewerEdition=standard`）下移除 7 个 DINO 源与 ONNX/MathNet 包，保留 CV、指纹分组与抖动徽标。

## 3. 代码文件索引

| 文件 | 职责 |
|---|---|
| [DinoModelResources.cs](DinoModelResources.cs) | **仅 AI 版**：模型逻辑资源标识、518 输入规格、patch 网格与 `ModelId` 常量。 |
| [DinoFeatureExtractor.cs](DinoFeatureExtractor.cs) | **仅 AI 版**：DINOv3 ONNX 推理门面：平台 EP 注入、延迟会话、sRGB8 输入与 CLS/patch 输出。 |
| [DinoFeatureCache.cs](DinoFeatureCache.cs) | **仅 AI 版**：CLS 向量缓存：指纹索引、单飞取消隔离、560 分析缩略图入口、代际门控写库与清库失效。 |
| [FolderFeatureIndexer.cs](FolderFeatureIndexer.cs) | **仅 AI 版**：全文件夹有界批量索引：按指纹组补 CLS/patch/CV，单路写库并发布 `FeatureWritten`。 |
| [FolderFeatureIndexSession.cs](FolderFeatureIndexSession.cs) | **仅 AI 版**：批量索引会话编排：目录租赁、退后台取消、批次进度合并与覆盖率统计。 |
| [PatchHeatmap.cs](PatchHeatmap.cs) | **仅 AI 版**：patch 诊断图纯计算：SVD 前 3 主成分 RGB 与参考点 cosine。 |
| [SimilarityService.cs](SimilarityService.cs) | **仅 AI 版**：DINO CLS cosine 聚类：阈值/数量取设置，锚点必算、剔除同次曝光伴侣。 |
| [FingerprintGrouping.cs](FingerprintGrouping.cs) | 只读指纹分组：批量索引与抖动徽标共用，组内按解码代价升序选分析代表。 |
| [CvGridResult.cs](CvGridResult.cs) | CV 网格数据模型：32×32×7 标量与 `cv_grid_v5_contrast` 小端 BLOB 编解码。 |
| [CvGridExtractor.cs](CvGridExtractor.cs) | CV 标量提取：纯托管 Sobel/结构张量、边宽与块对比度计算。 |
| [CvHeatmap.cs](CvHeatmap.cs) | CV 诊断图与刚体拟合纯函数：锐度/抖动场、刚体拟合与唯一配色（回归见 `CvHeatmapChecks`）。 |
| [ShakeClassifier.cs](ShakeClassifier.cs) | 刚体拟合结果映射为 `ShakeVerdict` 与共享判定标签，阈值集中于 `CvHeatmap`。 |
| [ShakeFlagService.cs](ShakeFlagService.cs) | 按指纹只读 `cv_grid` 回填 `ImageFile.IsShake`，订阅 `PhotoDatabase.FeatureWritten`/`DatabaseReset`。 |
| [HeatmapBitmapBuilder.cs](HeatmapBitmapBuilder.cs) | 将 [0,1] 平面或 RGB 渲成 `DecodedImage`，放大交原生最近邻。 |
| [AnalysisDataReader.cs](AnalysisDataReader.cs) | 分析只读门面：指纹与 patch/CV 并行读取，不触发解码或推理。 |
| [AnalysisComputer.cs](AnalysisComputer.cs) | 派生层现算：PCA/中心 cosine/锐度/抖动 → `AnalysisResultCache.Entry`。 |
| [AnalysisResultCache.cs](AnalysisResultCache.cs) | 分析指纹 LRU（32 项）与即时计算缓存；随 `DatabaseReset` 与 `BitmapLoader.CacheStatusChanged` 失效。 |

## 4. 本模块硬约束与延伸文档

- **原始入库、派生现算**：PCA、锐度、刚体拟合与抖动判定只进内存；特征库写入只经 `FolderFeatureIndexer` 与 `AnalysisPresenter` 发起的非增强原图单图 CV 回写。
- **事件解耦与缓存失效**：派生缓存各自订阅 `PhotoDatabase.DatabaseReset` 整体失效，即时项随主图缓存淘汰同步移除；`PhotoDatabase.FeatureWritten` 驱动抖动重判，单图 CV 来源由发起者抑制自身重复重路由。
- **输入与准入一致**：DINO 两路统一走 560 短边显示朝向 sRGB8；索引与推理共用 `BatchAnalysisContext` 与 `MemoryGovernor`，交互请求优先于批量；编排状态只在 `FolderFeatureIndexSession`。
- **延伸文档**：[ViewModels/Analysis](../../ViewModels/Analysis/AGENTS.md) · [Tools/AGENTS.md](../../../Tools/AGENTS.md) · [Training/AGENTS.md](../../../Training/AGENTS.md)
