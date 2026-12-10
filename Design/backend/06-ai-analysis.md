# AI 推理、CV 分析与特征缓存规范（AI）

**意图**：以统一指纹和受控工作集为约束，规定 DINO 特征推理、CV 网格提取、批量索引流水线、分析栏派生缓存与 ONNX 资源生命周期的后台数据契约；只持久化稳定原始特征，派生诊断全部现算，严格遵守按需计算与双版本能力边界。

产品可见行为与版本边界见 [scope.md](../spec/scope.md)、[editions.md](../spec/editions.md)、[analysis.md](../spec/analysis.md) 与 [similarity.md](../spec/similarity.md)；跨模块架构索引见 [architecture.md](../architecture.md)。

## AI-01 原始特征与派生层分离 · 必须

- `features.db`（`PhotoDatabase`）仅持久化原始且版本可追踪的稳定数据：
  - `photo_features`：DINO CLS 特征向量（主键 `(fingerprint, model_id)`，L2 归一化 `float32` 小端 BLOB）；
  - `photo_patches`：DINO patch tokens（主键 `(fingerprint, model_id)`）；
  - `photos.cv_grid`：CV 32×32×7 标量网格（`CvGridResult`，小端 `float32` BLOB，附带 `cv_grid_spec` 及提取所用的源图显示朝向尺寸 `cv_image_width`、`cv_image_height`）；
  - `photos` 拍摄参数与训练快照：`focal_length`、`aperture`、`shutter_speed`、`crop_factor` 四列原始 EXIF 数值（等效换算由训练流水线按 `crop_factor` 计算，不入库）及供训练取快照的 `rating` 列（产品星级真源仍以文件与 `library.db` 为准，见 [rating.md](../spec/rating.md) RATING-05）。
- 模型与算法版本分别由 `model_id`（`DinoModelResources.ModelId`）与 `cv_grid_spec`（`CvGridResult.CurrentVersion`）携带；版本不匹配时视为缓存未命中，严禁混用旧版特征或静默回退旧算法。
- 全部派生诊断产物——包括锐度热力图、抖动矢量场、刚体运动拟合、PCA-RGB 主成分图、参考点 cosine 相似度热力图及抖动判定标签——**必须**在读取或展示时由原始特征现算（`AnalysisComputer`、`CvHeatmap`、`PatchHeatmap`、`ShakeClassifier`）；判定阈值与配色常量**必须**集中于计算层，绝不入库。

## AI-02 有界批量提取流水线与工作集背压 · 必须

- 批量提取（`FolderFeatureIndexer` + `BatchAnalysisContext`）仅在 AI 版编译与运行时启用（[editions.md](../spec/editions.md) EDITION-01）。
- **指纹聚合与缺失评估**：
  - 按 `PhotoFingerprint`（`FingerprintGrouping.GroupByFingerprintAsync`）聚合同名不同格式文件，每组代表文件按解码代价升序选择（HEIF → JPG → 其他 → RAW）；无法计算指纹的文件各自独立成组。
  - 每组读取三元组 `(needCls, needPatch, needCv)`（`EvaluateMissingPartsAsync`）；三项全齐备即跳过该组。
  - 代表文件解码失败或无法取得全分辨率有效帧时，**应当**回退尝试同组伴侣文件，并保留组内已成功路径的结果而不重复计算。
- **有界分阶段流水线**：
  - DINO 缩略图解码（目标短边 `560` 像素）与推理、CV 全分辨率解码与网格计算分别以有界队列和有限在途组数（`InflightGroupLimit`）推进；DINO 批量推理排队优先级低于交互请求。
  - `BitmapLoader.AcquireAnalysisImageAsync` 优先借用展示缓存中已存在的全分辨率图（或已达源分辨率的代理图）；未命中时在后台按全分辨率口径执行短命解码，产物不写入浏览 LRU，且所有平台统一转换为显示朝向 sRGB8（`ColorEngine.ToAnalysisSrgb8`）。
  - 工作集准入许可（`AnalysisImageLease` / `AnalysisAdmission`）生命周期**必须**覆盖至 CV 计算完成。准入不足时：存在可释放的在途分析 root 则等待其释放后重试；不存在可释放的在途 root 时，定向回收 `ImageBufferPool` 空闲缓冲与非当前图的主缓存条目（`BitmapLoader.ReclaimForAnalysis`，保留当前图与缩略图分区），回收后仍不足则明确拒绝并上抛 `AnalysisMemoryException`。
  - 批量分析取图不得按 `Caution` 或 `Warning` 级别无限等待恢复至 `Normal`，仅调用取消或进入 `PressureLevel.Critical` 时中止等待；嵌套取图（`BatchAnalysisContext.InNestedAcquire`）**必须**禁止等待外层分析 root，防止自锁。
- **生命周期与前后台边界**：
  - 显式批量提取任务独立持有目录访问租约，用户在提取期间切换目录时在途批次继续推进，不因 UI 切出目录而中止。
  - 移动端进入后台（`BatchAnalysisContext.SetApplicationActive(false)`）**必须**立即取消当前应用代际并中止在途批量提取，已落盘的分组结果完整保留；回到前台时切换至新代际，不隐式重启未完成批次。桌面端窗口失焦不中止批量提取。

## AI-03 特征库写入汇聚与一致性 · 必须

- 批量提取向 `features.db` 落盘**必须**汇聚为单路串行写入（`PhotoDatabase.WriteIndexedAsync`）：DINO 路径与 CV 路径各自完成后先提交已有成果，任一 BLOB 为空时保持该项不覆写，所携带的 `ExifSnapshot` 与 `rating` 字段为空时经 `COALESCE` 保留数据库旧值。
- 单图懒加载写回 CLS（`DinoFeatureCache`）与评分后更新训练快照（`PhotoDatabase.UpdateRatingAsync`）**必须**纳入统一的取消与清库互斥门控（`DATA-04`），严禁无监管的即发即忘后台写入与删库重建产生竞态。
- 批量入库成功后，**必须**通过全局事件（`FolderFeatureIndexer.FeaturesWritten` 与 `ShakeFlagService.RecheckRequested`）驱动进程缓存失效（`AnalysisResultCache.Invalidate`）与分析栏当前图重路由，防止先前缓存的「未提取」占位残留。
- `DinoFeatureCache` 的内存缓存仅在数据库读取命中或特征持久化成功后写入，避免内存中保留未落盘的孤立向量。

## AI-04 单图懒加载与输入一致性 · 必须

- 遵循 [scope.md](../spec/scope.md)（SCOPE-01、SCOPE-02）：`SimilarityService` 与 `SimilarityPanelViewModel` 仅在相似面板展开且文件栏可见时触发单图懒加载与聚类重算；面板收起或文件栏隐藏时**必须**立即取消在途计算与推理等待。
- `DinoFeatureCache` 对同一指纹的并发请求实施单飞去重；共享的解码与推理任务**必须**与单个调用方的 `CancellationToken` 解耦——单个调用方取消仅退出该调用方自身的等待，不得中止仍在被其他等待者消费的共享推理任务。
- 批量提取（`FolderFeatureIndexer`）与单图懒加载（`DinoFeatureCache`）的 DINO 输入预处理**必须**遵循同一语义口径：目标短边一致（`560`）、统一转换至显示朝向 sRGB8、按模型输入规格（`DinoModelResources.InputSize`）裁剪缩放并执行相同的均值方差归一化，确保两路产出的 CLS 向量一致。

## AI-05 分析栏展示状态机与缓存所有权 · 必须

- Windows / macOS / iOS / Android 原生分析栏**必须**共用平台中立的 `AnalysisPresenter`；所有数据库读取、派生计算与即时重算均推迟至后台优先级，严禁阻塞主图加载（`PhotoLoadSession`）。
- 切换当前照片时：
  - **快路径**：EXIF 已就绪且命中有效缓存时同步切换瓦片内容；
  - **慢路径**：异步读库、现算或执行即时重算期间保留旧图展示至新数据就绪（禁止用上一张照片冒充新结果的具体边界见 [analysis.md](../spec/analysis.md) ANALYSIS-10），后台读取展示位图前**必须**先取得位图租约并在完成后释放。
- `AnalysisResultCache` 维护两条互不干扰的存储通道：
  1. **指纹 LRU 缓存**：按 `PhotoFingerprint` 索引“读库 + 派生层现算”结果，容量约 32 项；
  2. **即时计算缓存**：按 `StorageId` 索引（雾天增强状态附加 `#enhanced` 后缀，并编码当前启用的 DINO/CV 能力标识），用于承载雾天增强重算与未提取回退产物；绝不写入 `features.db`，且随 `BitmapLoader.CacheStatusChanged` 上报对应 `Full` 级主图缓存淘汰或清空时同步失效，并在 `InvalidateAll` 时整体清空。
- **严格位图所有权**：
  - 缓存条目（指纹 LRU 与即时缓存）持有的四张诊断位图归 `AnalysisResultCache` 所有，`AnalysisPresenter` 与平台宿主仅作只读引用，**必须**禁止对其调用 `Dispose`；
  - `AnalysisPresenter` 自行创建的位图（直方图位图与用户点击重算的参考点 cosine 位图）归展示器所有，**必须**在切图、还原中心点、替换或展示器释放时显式释放。
- 雾天增强重算与未提取回退**必须**分别受独立的即时计算开关门控（`AnalysisImmediateCompute` 门控 DINO、`AnalysisImmediateCvCompute` 门控 CV）；未提取回退在执行前**必须**先等待防抖延迟（`motion.analysis.fallback.delay`，500 ms）并等待主图与缩略图解码通道空闲，确保快速翻页期间零推理与零 CV 开销。

## AI-06 诊断只读与抖动徽标数据闭环 · 必须

- DINO 诊断页（`DinoDiagnosticPresenter`）与 CV 诊断页（`CvDiagnosticPresenter`）遵循只读数据库原则：命中 `features.db` 时跳过推理或 CV 提取，直接现算派生层；未命中时仅对当前照片显式现算并留在页面内存状态中，**必须**禁止回写 `features.db`。
- `ShakeFlagService` 仅从 `features.db` 读取 `cv_grid` 与 `cv_image_width` / `cv_image_height` 计算刚体运动与抖动判定，并回填 `ImageFile.IsShake`；全过程**必须**保持零图像解码与零 AI 推理，空库时直接短路并将所有条目归为未判定。
- 标准版与 AI 版在 CV 能力上的数据闭环**必须**保持自洽（[editions.md](../spec/editions.md) EDITION-01、EDITION-04、EDITION-05）：标准版完整保留 CV 现算、CV 诊断页与只读 `cv_grid` 消费，不得因未编译 DINO 索引器而产生隐式空写、越权清理 DINO 表或重建共享数据库。

## AI-07 ONNX 执行提供器与资源加载契约 · 必须

- 各平台在启动期通过 `DinoFeatureExtractor.ConfigureSession` 注册本平台 ONNX Execution Provider：Windows 注册 DirectML EP，macOS 注册 CoreML EP，Android 注册 NNAPI EP，iOS 使用 CPU（CoreML EP 在 iOS 原生库中不受支持）。
- GPU EP 初始化失败或推理期抛错时，**必须**记录可读诊断日志并显式切换为 CPU 会话重试（`UsesGpuExecutionProvider = false`），保持同一算法与数值语义，禁止静默吞错或中止服务。
- ONNX `InferenceSession` 采用延迟创建，并在首次创建时通过校验输出 schema 与输入尺寸确认模型合法性；在 `MemoryGovernor` 进入 `Warning` 及以上压力级别时受控卸载释放（受推理优先级互斥闸约束，等待当前在途推理退出临界区后释放）。
- 模型资产（`DinoModelResources.ModelAssetUri`）由各平台头工程随包分发，并通过平台注入的 `IAppResourceProvider`（`AppResources.OpenAsset`）按中立逻辑资源标识加载，不依赖任何已退役 UI 框架的资源打包协议或私有 URI 语义。
