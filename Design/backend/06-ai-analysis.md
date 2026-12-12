# AI 推理、CV 分析与特征缓存规范（AI）

**意图**：以统一指纹与受控工作集约束 DINO 推理、CV 网格提取、批量索引、分析栏派生缓存与推理会话的数据契约；只持久化稳定原始特征，派生诊断全部现算，严格按需计算并遵守版别边界。

> **分工**：产品可见行为与版别边界见 [scope.md](../spec/scope.md)、[editions.md](../spec/editions.md)、[analysis.md](../spec/analysis.md) 与 [similarity.md](../spec/similarity.md)；跨模块索引见 [architecture.md](../architecture.md)。

### AI-01 原始特征与派生层分离 · 必须

- **意图**：特征库只存版本可追踪的原始数据，任何派生诊断都可由原始数据确定性重算。
- **规则**：
  - `features.db` 只持久化：
    - `photo_features`：DINO CLS（主键 `(fingerprint, model_id)`，L2 归一化 `float32` 小端 BLOB）；
    - `photo_patches`：DINO patch tokens（主键 `(fingerprint, model_id)`）；
    - `photos.cv_grid`：CV 32×32×7 标量网格（小端 `float32` BLOB），附 `cv_grid_spec` 与提取时源图显示朝向尺寸 `cv_image_width`、`cv_image_height`；
    - `photos` 拍摄参数 `focal_length`、`aperture`、`shutter_speed`、`crop_factor` 与训练评分快照 `rating`（`DATA-06`）。
  - 模型与算法版本由 `model_id` 与 `cv_grid_spec` 携带，不匹配视为未命中。
  - 锐度热力图、抖动矢量场、刚体拟合、PCA-RGB、参考点 cosine 热力图与抖动判定标签在读取或展示时由原始特征现算；判定阈值与配色常量集中于计算层。
- **禁止与故障**：
  - 禁止混用旧版特征或静默回退旧算法；禁止派生结果与等效焦距等换算值入库。

### AI-02 有界批量提取流水线 · 必须

- **意图**：批量提取在有限工作集内流水推进，不挤占交互、不因压力波动自锁。
- **规则**：
  - 批量提取（`FolderFeatureIndexer`）只在 AI 版存在（`ARCH-05`）。
  - 按 `PhotoFingerprint` 聚合同次曝光的不同格式文件；每组的**分析源文件**按解码代价升序选择（HEIF → JPG → 其它 → RAW），与展示代表文件（`APP-03`）相互独立；无法计算指纹的文件各自成组。
  - 每组评估 `(needCls, needPatch, needCv)`，全部齐备即跳过；分析源文件解码失败或拿不到全分辨率有效帧时，回退尝试同组其它文件并保留已成功部分（应当）。
  - DINO 取图与推理（输入口径见 `AI-04`）、CV 全分辨率解码与网格计算分别以有界队列与有限在途组数推进；批量推理排队优先级低于交互请求。
  - 分析取图优先借用展示缓存中的全分辨率图（或已达源分辨率的代理）；未命中时在后台短命解码，产物不进浏览 LRU，统一转为显示朝向 sRGB8。
  - 工作集准入许可覆盖至 CV 计算完成。准入不足时：有可释放的在途分析 root 则等待其释放后重试；否则定向回收缓冲池空闲与非当前图主缓存（保留当前图与缩略图分区），仍不足则以 `MemoryAdmissionException` 拒绝（`MEM-03`）。
  - 显式批量提取独立持有目录访问租约，用户切换目录时继续推进；前后台行为见 `APP-06`。
- **禁止与故障**：
  - 等待准入只在取消或进入 `Critical` 时中止，不得在 `Caution` / `Warning` 下无限等待回到 `Normal`；嵌套取图禁止等待外层分析 root。

### AI-03 特征库写入汇聚 · 必须

- **意图**：特征写入单路串行、增量提交，写后进程缓存即时一致。
- **规则**：
  - 批量写入汇聚为单路串行（`PhotoDatabase.WriteIndexedAsync`）：DINO 与 CV 路径各自完成即提交；空 BLOB 不覆写已有项，空的 EXIF 快照与 `rating` 经 `COALESCE` 保留旧值。
  - **单图 CV 回写**（两版均有）：分析栏 CV 未提取回退在当前照片全分辨率原图上完成时（与批量提取同一取图口径与 `cv_grid_spec`），经同一串行写入路径写入 `cv_grid` 与 `cv_image_width` / `cv_image_height`（[scope.md](../spec/scope.md) SCOPE-03）。雾天增强图、代理或顶替图上的结果以及无法计算指纹的照片不回写。
  - 批量写入、单图 CLS 回写、单图 CV 回写与评分快照更新全部受 `DATA-04` 写入代际门控。
  - 批量入库或单图 CV 回写成功后，经两版共有的特征写入事件发布通知（不绑定仅 AI 版存在的批量索引器）：驱动受影响照片的抖动重判，并使旧的缺失/未提取缓存失效；批量入库驱动分析栏当前图重路由，单图 CV 回写不得对刚刚完成展示的同一触发帧产生自触发闪烁或二次重路由。
  - `DinoFeatureCache` 只在数据库命中或持久化成功后写入内存。
- **禁止与故障**：
  - 禁止不受代际门控的即发即忘特征库写入；禁止内存中保留未落盘的孤立向量。

### AI-04 单图懒加载与输入一致性 · 必须

- **意图**：单图懒加载只在需要时发生，且与批量提取产出一致的特征。
- **规则**：
  - 相似计算只在相似面板展开且文件栏可见时触发单图懒加载与聚类重算（[scope.md](../spec/scope.md) SCOPE-01、SCOPE-02）；面板收起或文件栏隐藏立即取消在途计算。
  - `DinoFeatureCache` 对同一指纹单飞去重，遵循 `ARCH-09` 单飞取消约定。
  - 批量与单图两路的 DINO 输入经同一取图与预处理入口：目标短边 `560`、显示朝向 sRGB8、按 `DinoModelResources.InputSize` 裁剪缩放与相同的均值方差归一化，同一照片两路 CLS 一致。

### AI-05 分析栏展示状态机与缓存所有权 · 必须

- **意图**：分析栏切图不阻塞主图，缓存通道互不干扰，位图所有权清晰。
- **规则**：
  - 四端原生分析栏共用位于 B3 `ViewModels.Analysis` 的 `AnalysisPresenter`（及宿主契约 `IAnalysisHost`、`AnalysisTile`）；数据库读取、派生计算与即时重算推迟至后台优先级，不阻塞 `PhotoLoadSession`。
  - 切图：EXIF 已就绪且命中缓存时同步切换；否则异步读库或现算，期间保留旧图展示至新数据就绪（边界见 [analysis.md](../spec/analysis.md) ANALYSIS-10），后台读取展示位图前先取得位图租约。
  - `AnalysisResultCache` 两条通道：
    1. **指纹 LRU**：按 `PhotoFingerprint` 索引「读库 + 现算」结果，容量 `32` 项；
    2. **即时计算缓存**：按 `StorageId` 索引（雾天增强附 `#enhanced` 后缀并编码当前启用的 DINO/CV 能力），承载增强重算与未提取回退产物；除单图 CV 回写（`AI-03`）外不写 `features.db`，随对应 `Full` 主图缓存淘汰或清空同步失效，`InvalidateAll` 时整体清空。
  - 缓存条目持有的诊断位图归 `AnalysisResultCache` 所有，展示器与宿主只读引用；`AnalysisPresenter` 自建的位图（直方图、点击重算的 cosine 图）归展示器所有，在切图、还原中心点、替换或释放时显式释放。
  - 增强重算与未提取回退分别受 `AnalysisImmediateCompute`（DINO）与 `AnalysisImmediateCvCompute`（CV）门控；未提取回退先等待防抖（`motion.analysis.fallback.delay`）并等待主图与缩略图解码通道空闲。
- **禁止与故障**：
  - 禁止对缓存所有的位图调用 `Dispose`；快速翻页期间不得产生推理或 CV 开销。

### AI-06 诊断只读与抖动徽标 · 必须

- **意图**：诊断页与抖动徽标只消费已有数据，不产生隐式写入。
- **规则**：
  - DINO 诊断页与 CV 诊断页命中 `features.db` 时直接现算派生层；未命中时只对当前照片显式现算并保留在页面内存。
  - `ShakeFlagService` 只从 `features.db` 读取 `cv_grid` 与 `cv_image_width` / `cv_image_height` 计算抖动判定并回填 `ImageFile.IsShake`；空库直接短路，全部归为未判定。
  - 标准版保留 CV 现算、CV 诊断页与 `cv_grid` 读写（写入只经 `AI-03` 单图 CV 回写，[editions.md](../spec/editions.md) EDITION-04、EDITION-05）。
- **禁止与故障**：
  - 诊断页禁止回写 `features.db`；抖动判定全程零解码、零推理；标准版禁止隐式空写或清理 DINO 表（`DATA-07`）。

### AI-07 推理会话与模型资源 · 必须

- **意图**：推理在任何平台上都以同一算法与数值语义可用，加速能力只是可选优化。
- **规则**：
  - 宿主在启动期经 `DinoFeatureExtractor.ConfigureSession` 注册本平台可选加速执行提供器（各平台选择见 `APP-05`）。
  - 加速提供器初始化失败或推理期抛错时，记录诊断并切换为 CPU 会话重试，保持同一算法与数值语义。
  - 推理会话延迟创建，首次创建时校验输出 schema 与输入尺寸；受压卸载见 `MEM-05`。
  - 模型资产由各平台随包分发，经 `IAppResourceProvider` 按平台中立的逻辑资源标识加载。
- **禁止与故障**：
  - 禁止静默吞错或因加速失败中止服务；禁止依赖已退役 UI 框架的资源 URI 语义。
