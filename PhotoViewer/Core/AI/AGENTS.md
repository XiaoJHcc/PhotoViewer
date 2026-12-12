# Core/AI — 特征索引、CV 判定与分析呈现

## 1. 定位与上游链接

本目录是 AI 能力与诊断的共享实现：DINOv3 特征提取与持久化、CV 网格与抖动判定、相似聚类、分析栏与诊断页状态机。能力开关统一为 `PhotoViewerEdition=standard|ai`：`Directory.Build.props` 由 edition 派生产品身份，`PhotoViewer.csproj` 按 edition 排除 DINO 源与 ONNX/MathNet 包。

上游与相关文档：[架构 §5.4](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引) · [架构 §5.5](../../../Design/architecture.md#55-内存压力响应) · [SIM](../../../Design/spec/similarity.md) · [ANALYSIS](../../../Design/spec/analysis.md) · [EDITION](../../../Design/spec/editions.md) · [SCOPE](../../../Design/spec/scope.md) · [Training/AGENTS.md](../../../Training/AGENTS.md)

## 2. 代码索引

| 文件 | 职责 |
|---|---|
| [DinoModelResources.cs](DinoModelResources.cs) | 模型资源常量：平台中立逻辑资源标识、518 输入规格、patch 网格与 `ModelId`。 |
| [DinoFeatureExtractor.cs](DinoFeatureExtractor.cs) | DINOv3 推理门面：平台 EP 注入、延迟会话、sRGB8 输入与 CLS/patch 输出。 |
| [DinoFeatureCache.cs](DinoFeatureCache.cs) | CLS 向量缓存：指纹索引、单飞等待者取消隔离、统一 560 分析缩略图入口与代际门控写库；订阅特征库重置事件清缓存。 |
| [FolderFeatureIndexer.cs](FolderFeatureIndexer.cs) | 全文件夹批量索引：按指纹组补 CLS/patch/CV，有界通道与单路写库；组创建时捕获写入代际，写成功经共有特征写入事件通知。 |
| [FolderFeatureIndexSession.cs](FolderFeatureIndexSession.cs) | 批量索引会话协调：目录租赁、退后台取消、批次进度合并与覆盖率单飞统计；界面只绑定状态（标准版不编译）。 |
| [FingerprintGrouping.cs](FingerprintGrouping.cs) | 只读指纹分组：批量索引与抖动徽标共用；组内按解码代价排序，代表取最低代价。 |
| [SimilarityService.cs](SimilarityService.cs) | DINO CLS cosine 聚类：阈值/数量取设置，锚点必算、剔除同次曝光伴侣（[SIM-08](../../../Design/spec/similarity.md)）。 |
| [CvGridResult.cs](CvGridResult.cs) | CV 网格 POCO：32×32 格 × 7 标量，`cv_grid_v5_contrast` 小端 BLOB。 |
| [CvGridExtractor.cs](CvGridExtractor.cs) | CV 标量提取：纯托管 Sobel/结构张量、边宽与块对比度。 |
| [CvHeatmap.cs](CvHeatmap.cs) | 诊断图纯函数：锐度/抖动场、刚体拟合与唯一配色；四个核心函数的数值回归见 [CoreContractCheck/CvHeatmapChecks.cs](../../../Tools/CoreContractCheck/CvHeatmapChecks.cs)。 |
| [ShakeClassifier.cs](ShakeClassifier.cs) | 刚体结果映射为 `ShakeVerdict` 与标签，阈值仍集中 `CvHeatmap`。 |
| [ShakeFlagService.cs](ShakeFlagService.cs) | 按指纹读 `cv_grid` 回填 `ImageFile.IsShake`，不触发解码或推理；订阅共有特征写入事件按受影响指纹重判（[架构 §5.4](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引)）。 |
| [PatchHeatmap.cs](PatchHeatmap.cs) | patch 诊断图：SVD 前 3 主成分 RGB 与参考点 cosine。 |
| [AnalysisTile.cs](AnalysisTile.cs) | 平台中立瓦片状态：类型/角标/位图/矢量场；位图归拥有者。 |
| [IAnalysisHost.cs](IAnalysisHost.cs) | 分析栏宿主契约：可见性、即时开关、当前图、展示位图、增强态与代理/顶替标记。 |
| [AnalysisPresenter.cs](AnalysisPresenter.cs) | 分析栏状态机：只读快路径、增强现算与回退、单图 CV 回写、直方图与瓦片清理（[ANALYSIS-07/10](../../../Design/spec/analysis.md)）。 |
| [CvDiagnosticPresenter.cs](CvDiagnosticPresenter.cs) | 标准版 CV 诊断页：只读已有 CV 或显式现算，现算不写库。 |
| [DinoDiagnosticPresenter.cs](DinoDiagnosticPresenter.cs) | DINO 诊断页状态机：读库与两路推理，结果不回写库。 |
| [HeatmapBitmapBuilder.cs](HeatmapBitmapBuilder.cs) | 把 [0,1] 平面或 RGB 渲成 `DecodedImage`，放大交原生最近邻。 |
| [AnalysisDataReader.cs](AnalysisDataReader.cs) | 分析只读门面：指纹与 patch/CV 并行读取，不触发解码或推理。 |
| [AnalysisComputer.cs](AnalysisComputer.cs) | 派生层现算：PCA/中心 cosine/锐度/抖动 → `AnalysisResultCache.Entry`。 |
| [AnalysisResultCache.cs](AnalysisResultCache.cs) | 分析 LRU 与即时计算缓存：命中即 UI swap，即时项随主图缓存失效（[架构 §5.4](../../../Design/architecture.md#54-ai-特征提取与持久化dinocv-索引)）。 |

## 3. 本模块硬约束

- 能力只由 `PhotoViewerEdition=standard|ai` 派生：AI 版含 DINO 源、ONNX/MathNet 与相似面板，标准版保留 CV、直方图、指纹分组与抖动徽标。
- 派生层现算不入库：PCA、锐度与抖动判定只进内存；特征库写入只经 `FolderFeatureIndexer` 批量路径与 `AnalysisPresenter` 单图 CV 回写（后者仅限非增强的全分辨率原图）。
- 特征写入通知由 `PhotoDatabase.FeatureWritten` 两版共有；批量来源驱动分析栏重路由，单图 CV 来源由发起者按指纹抑制自身刷新，避免同一触发帧二次重载。
- 进程内派生缓存（`DinoFeatureCache` / `ShakeFlagService` / `AnalysisResultCache`）订阅 `PhotoDatabase.DatabaseReset` 整体失效；特征库门面不反向引用这些缓存。
- 即时缓存随主图缓存失效：`BitmapLoader.CacheStatusChanged` 淘汰或清空时同步移除。
- 位图所有权归 cache、presenter 或平台展示层；展示器只读，释放由拥有者完成。
- DINO 输入固定 sRGB8：`RenderInputImage` 先规范色域再采样，向量不随文件源色域漂移。
- 索引与推理共用 `BatchAnalysisContext`：准入与 CPU 调度统一，交互请求优先于批量。
- 批量索引的编排状态（租赁、取消链、代际进度、覆盖率）只在 `FolderFeatureIndexSession`；批处理 UI 只绑定其状态。
- 诊断页只读：`DinoDiagnosticPresenter` 与 `CvDiagnosticPresenter` 不回写特征库。

## 4. 延伸文档

- [Tools/CvDebugTool](../../../Tools/AGENTS.md)：CV 网格离线诊断、锐度图与抖动判定报告。
- [Tools/CoreContractCheck](../../../Tools/AGENTS.md)：分析、分版与数据库契约自检。
