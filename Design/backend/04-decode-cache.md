# 图像解码、色彩、缓存与加载会话（DEC / CACHE）

> **规范定位**：本规范整合 [decode-pipeline.md](../../PhotoViewer/Core/Image/decode-pipeline.md) 的模块契约与跨端图像后台不变量，作为图像解码、色彩转换、缓冲池、统一缓存、调度预取与加载会话的唯一后台真源。主图视觉展示、缩放几何、导航图与雾天增强呈现规则以 [spec/image.md](../spec/image.md)（`IMAGE-01`–`11`）及 [spec/state.md](../spec/state.md) 为准；平台门面注入见 [architecture.md §4 与 §5.1](../architecture.md#51-图片加载流水线)。

---

## 第一部分：解码、色彩与像素处理（`DEC`）

## DEC-01 平台中立像素载体与租约 · 必须

- **不可变像素元数据契约**：`DecodedImage` 为平台中立的纯数据载体，携带 `Pixels`、`Width`、`Height`、`Stride`、`PixelEncoding`（`Bgra32` / `Rgb24` / `RgbaF16` / `Rgba8`）、`ColorSpace`、`SourceWidth`、`SourceHeight`、`Orientation`（`1–8`，已应用方向产物固定为 `1`）与可选 `IccProfile` 副本。
- **构造校验与真实字节账**：构造时必须校验 `Stride >= Width × BytesPerPixel`、缓冲长度覆盖至最后一行且 `Orientation` 位于 `1–8`；`SourceWidth` / `SourceHeight` 缺省回填当前宽高。`ByteCount` 必须取底层数组实际分配长度（池化产物即分档对齐后的真实分配字节），缓存容量记账与准入复核一律使用 `ByteCount`。
- **CAS 引用计数租约**：
  - 实例创建时默认持有 `1` 份租约；`TryAcquire` 使用原子 CAS 递增计数，归零后返回 `false`，调用方必须按缓存未命中处理。
  - 每次成功的 `TryAcquire` 必须恰好配对一次 `Release`；最后一份租约释放时，池化缓冲归还 `ImageBufferPool` 并清空 `Pixels` 引用，非池化缓冲交由 GC 回收。
  - 缓存淘汰仅释放缓存自身持有的那份租约；仍被展示或分析链路借用的像素缓冲在全部租约归零前保持有效。
  - 主路径大图分配必须经 `RentPixels` + `CreatePooled` 走缓冲池；小图与工具图允许直接分配数组。

---

## DEC-02 色彩语义单源与转换出口 · 必须

- **正交色彩标签**：`ImageColorSpace`（`Legacy` / `Srgb` / `DisplayP3` / `AdobeRgb` / `LinearSrgb` / `Icc`）与 `PixelEncoding` 严格正交；`Legacy` 与 `Srgb` 在色彩语义与转换数学上完全等价。
- **容器色彩权威判定**：
  - JPEG 色彩信息仅以 `JpegColorMetadata` 解析结果为准：优先采用有效 APP2 ICC；无 ICC 时依 EXIF `ColorSpace=2` 或 `InteropIndex=R03` 判定 Adobe RGB；其余按 sRGB 处理。
  - 非 JPEG 源采信 codec 报告的色彩空间：原色即 sRGB 时原样保留；原色一致仅传输曲线不同时在解码期精确转换至 sRGB 曲线；可导出有效 ICC 时标注 `Icc` 并保留原始编码值；无法在 8 位标准空间直接表达时必须解码至 `RgbaF16` 线性 scRGB，保留 `<0` 与 `>1` 的广色域分量。
- **单一色彩转换出口**：`ColorEngine`（基于 skcms）是 Core 唯一的色彩空间与展示编码转换出口；支持水平行带并行、取消令牌协同，且严禁转移或释放调用方输入缓冲的所有权。

---

## DEC-03 F16 纯数值几何重采样与方向 · 必须

- **禁止画布路径**：`RgbaF16` 线性光表面携带 `<0` 与 `>1` 扩展色域分量；缩放与方向变换严禁经过 Skia 画布，防止分量被钳制到 `[0, 1]`。
- **纯数值可分离缩放**：F16 缩放按倍率选择核函数：缩小 `≥ 2×` 必须使用面积平均，其余轻微缩放使用 Mitchell（$B=C=1/3$，support 2）；采用两遍可分离计算（水平遍写入 `float` 中间缓冲、垂直遍直接写入 `half` 输出），权重预计算并归一，继承源尺寸、方向、色彩标签与 ICC。
- **整数像素方向置换**：F16 表面应用 8 种 EXIF 方向时必须执行 90° 整数倍旋转与水平镜像的纯整数像素置换，不做插值；`90°/270°` 旋转时宽高及源逻辑尺寸同步互换，输出几何与 8 位路径逐像素一致。
- **8 位表面路径**：8 位 `Bgra32` / `Rgba8` 的缩放与方向变换使用 Skia canvas + Mitchell（目标 `≥ 1 MP` 时按水平行带并行绘制至独立表面，与单线程逐像素一致）。

---

## DEC-04 展示解码器与编码协商契约 · 必须

- **标准代理目标契约**：`IPresentationImageDecoder` 必须以 `ProxyDecodeTarget`（适应区物理像素框）作为标准代理目标契约，依每张照片显示朝向等比适配且不放大源图。
- **平台编码协商策略**：`IPresentationEncodingPolicy` 按尺寸档（代理 / Full）与当前内存压力等级协商目标 `PixelEncoding`：
  - **macOS**：全档恒协商 `RgbaF16` 扩展线性 sRGB；
  - **iOS**：代理协商 `RgbaF16`、Full 协商 8 位 Display P3；内存压力达到 `Warning` 及以上时代理同步降为 8 位 Display P3；
  - **Windows**：默认协商 `Rgba8`（由 D3D11 着色器线性化），对 10bit HEIF、复杂 LUT ICC 及带透明通道非 JPEG 源协商 `RgbaF16` 线性 scRGB；
  - **Android**：全档恒协商 8 位 `Rgba8`，按实际渲染表面能力选择 Display P3 或 sRGB。
- **无猜测与无孤立开关**：核心层严禁按像素编码逆向猜测色彩空间，亦严禁保留不参与解码或着色决策的孤立全局编码开关。

---

## DEC-05 HEIF 快速解码与方向契约 · 必须

- **纯托管容器解析**：`HeifContainer` 纯托管解析 ISOBMFF 子集（`ftyp`、`meta`、`hvcC`/`ispe`/`colr`/`irot`/`imir`/`clap`/`pixi`、`hvc1`/`grid`、`thmb`）。同一项上多个 `colr` 按 ICC 优先并与 `nclx` 合并；`grid` 与瓦片/缩略图按自身优先补齐缺失属性；`ipma` 变换按序复合折算为 EXIF 方向（`1–8`）。超出支持面（`av01`/`iovl`/`iden`/`unci`、裁剪 `clap`、非均一网格）时返回 null 与原因以交由回落路径。
- **硬件后端与多级回落**：`FastHeifDecoder` 支持通过 `ConfigureHardwareDecoder` 注入可插拔硬件瓦片解码后端（`IHeifHardwareTileDecoder`）或可选整图硬解后端（`IHeifHardwareImageDecoder`）；不支持、格式越界或硬件异常时必须释放硬件租约并无感回退 `pvhevc` 多核 CPU 瓦片解码；仍超出支持面时回落 `LibHeifColorDecoder`（libheif）。
- **双重准入与拒绝语义**：
  - 内部实施两道准入：同时转换图像数上限与全局 HEVC 解码上下文一次性全图预留（整幅图开跑前一次性取齐全部瓦片上下文，避免多图互等）。
  - 排队按 `DecodeContext` 票面支持 P0 越队优先与额外上下文额度，P0 在解时后台线程让位并收窄瓦片并行度。
  - 主图入闸前按全部瓦片与 ICC 中间图向 `MemoryGovernor` 预留工作内存；非 P0 遭拒批时必须显式抛出 `OutOfMemoryException`，严禁静默返回 null 诱发更大内存占用的平台回落。
- **HDR 传递特性边界**：PQ 与 HLG 等 HDR 传递特性必须明确拒绝，严禁隐式执行 tone map。
- **产物绑定方向契约**：方向语义必须显式绑定于单个产物元数据或单个解码器实例契约，严禁使用进程级共享布尔或共享错误字段跨解码器推断：
  - `FastHeifDecoder` 输出未旋转像素并在 `DecodedImage.Orientation` 携带真实方向码（`1–8`），由展示链路统一应用显示方向；
  - 已摆正输出路径（`LibHeifColorDecoder` 与各平台已摆正门面）必须在产物的 `Orientation` 固定标注 `1` 且宽高匹配显示朝向。

---

## DEC-06 RAW 解码与顶替预览契约 · 必须

- **全分辨率开发**：各平台主图与代理开发必须产出相机有效成像区全分辨率几何（Windows WIC 按 `DefaultCrop` 裁切、Apple 走 `CIRawFilter`、Android 打包 LibRaw 启用 `adjust_to_raw_inset_crop`）；仅当全分辨率开发引擎不可用时按平台边界回退且不得冒充全分辨率。
- **顶替预览生命周期**：`IQuickPreviewDecoder.HasQuickPreview` 仅允许判断扩展名/格式，严禁触发 I/O；首解空窗期以同编码内嵌预览作为顶替图上屏（`IsSubstitute = true`、`IsProxy = true`），携带全分辨率源尺寸与待应用方向，不写入缓存、不触发 `IDisplayLoadSignal` 上屏信号；真解码到达后原地替换，真解码失败时必须先撤下顶替预览再报错。
- **禁止低清冒充**：任何路径不得将低分辨率内嵌预览冒充为全分辨率 `Full` 交付缓存或 `100%` 细节预览。

---

## DEC-07 缩略图服务 · 必须

- **分级选源与输出**：`ThumbnailService` 按目标短边优先选用容器 `thmb` 项、内嵌 JPEG 预览或平台子采样路径，统一完成方向对齐、letterbox 与 sRGB8 输出。
- **传参语义一致**：向底层解码器传递目标尺寸时，必须严格保持短边或适应框语义一致，严禁误将短边参数作为长边上限缩放。

---

## DEC-08 雾天增强 · 必须

- **8 位专属约束**：`ImageEnhancer`（CLHE）仅接受 8 位编码（`Bgra32` / `Rgb24` / `Rgba8`）；误传 `RgbaF16` 等非 8 位表面必须显式抛出异常。
- **算法不变量**：按 BT.601 定点 `(77R + 150G + 29B) >> 8` 分行带统计亮度直方图 → 限对比裁剪（默认 `ClipFactor = 2.0`，溢出质量均匀回填）→ `cdfMin` 归一化单调 LUT → 保色度线性重建 `ch' = Y' + s·(ch − Y)`（逐通道收紧 `s` 至 `[0, 255]`，禁止硬钳位）。
- **展示编码往返**：展示入口 `EnhanceToDisplay` 必须先将源转至独占 sRGB8 副本执行就地增强，再经 `ColorEngine.ToDisplayEncoding` 精确还原回源展示编码与色彩空间（8 位档回 Display P3 / sRGB / ICC，F16 表面回 `RgbaF16` 线性 scRGB）。

---

## DEC-09 输出色彩管理边界 · 必须

- **输出层专属边界**：显示器色彩适配（Windows 按实际 Advanced Color 模式选择直出 scRGB 或生成传统 SDR 3D LUT、Apple `ExtendedLinearSrgb` Metal 表面转换、Android EGL P3/sRGB 表面与离屏 FBO 矩阵转换）必须严格停留在原生渲染输出层，绝对不得烘焙进共享像素缓存。
- **跨屏零重解**：显示器或输出色彩配置变化时仅重算输出转换并刷新展示适配层，严禁重新解码原始图片文件。

---

## 第二部分：缓冲池、缓存、调度、预取与会话（`CACHE`）

## CACHE-01 像素缓冲池 · 必须

- **分档与容量上限**：`ImageBufferPool` 对 `1 KB–1 MB` 按 2 的幂分档，`≥ 1 MB` 每八度分 8 个子档（对齐浪费 `≤ 12.5%`），`> 512 MB` 不入池。单档空闲张数上限：`≥ 16 MB` 为 `2`、`≥ 1 MB` 为 `8`、小档为 `64`；空闲总字节受 `MaxIdleBytes`（默认 `512 MB`）封顶。
- **精确对齐入池**：仅长度恰好落在分档边界上的数组允许归还入池；未对齐、外部创建或超域数组直接丢弃。
- **压力门控**：压力达到 `Caution` 拒绝入池并清空 `≥ 1 MB` 空闲缓冲，`Critical` 拒绝全部归还并清空全池；每次压栈入池后必须复查当前压力级别，防止与并行修剪交错重新填满。
- **释放与后台回收**：`ReleaseIdle` 从最大分档起优先丢弃空闲缓冲；单次释放 `≥ 64 MB` 或累计丢弃 `≥ 256 MB` 时，仅允许在线程池后台触发一次 gen2 回收，探测与 UI 线程严禁执行同步 GC。

---

## CACHE-02 统一缓存键与双向跨档复用 · 必须

- **统一键与原子更新**：`BitmapLoader` 缓存键固定为 `(StorageId.Value, ImageSizeClass)`（尺寸档仅 `Thumb` / `Proxy` / `Full`）。`PixelEncoding` 不入键，同键至多一条条目；并发入库通过 `TryAdd`/`TryUpdate` 原子循环与 `Supersedes` 判据吸收尺寸及保真度变化，败方立即归还自身租约。
- **保真度不可降级**：`PresentationFidelity` 定义为 `RgbaF16 = 2`、`Rgba8 = 1`（其它编码调用即抛异常）；高保真度可覆盖或满足低保真度请求，反之严禁降级复用。
- **双向跨档复用**：
  - **代理请求**：依次查 `Proxy` 档与同身份 `Full` 档；候选长边满足目标（允许 `±1 px` 平台取整容差）或已达源分辨率且保真度合格即复用。
  - **Full 请求**：先查 `Full` 档，未命中时仅当 `Proxy` 档候选在长短双维均不小于源分辨率（`IsSourceResolution`）且保真度合格时允许借用。
  - 跨档借用必须直接借用原 `DecodedImage` 实例并新增调用方租约，严禁复制像素或向对方档位新建缓存条目。
- **修订与刷新失效**：外部文件修订发生变化或触发显式刷新时，必须失效对应 `StorageId` 的受影响缓存条目。

---

## CACHE-03 在途去重与票面提权 · 必须

- **在途合并与单调提权**：同存储身份与尺寸目标的并发解码请求合并至同一条 `Lazy<Task>` 并挂接 `DecodeTicket`；更高优先级请求合入时必须就地单调提升票面（`P2 → P0`、`Alongside` 只升不降），并在返回前按 `Reusable` 复核尺寸与保真度。
- **P0 豁免重发**：当在途原请求被取消、或 P0 请求合入一个遭准入拒绝的低优先级任务时，仍在等待的 P0 请求必须豁免并自动重发一次解码，严禁将前置任务的取消或低优先级拒批误报为解码失败。

---

## CACHE-04 保留排名与淘汰纪律 · 必须

- **固定淘汰序**：容量保障与压力淘汰必须严格按以下顺序执行：未入保留排名条目（LRU 在前）→ 已入保留排名条目按重要性从低到高（排名值降序）→ 同排名先淘汰 `Full` 再淘汰 `Proxy`；排名 `0`（当前图）与 `1`（上一张）在同排名内保持 LRU，且排名 `0` 永不因容量淘汰。
- **低优先级淘汰边界**：`P2` 预取与 `P3` 分析任务仅允许淘汰未入排名或排名严格劣于目标的条目；腾不出空间时必须静默跳过，严禁淘汰高价值邻居或刷错误日志。
- **回收顺序与 P0 豁免**：容量回收先调用 `ImageBufferPool.ReleaseIdle`，再按排名淘汰缓存条目；P0 当前图在腾完所有可淘汰条目后即便在途预留仍超过上限也必须豁免放行。

---

## CACHE-05 四级统一调度器 · 必须

- **四级优先级**：`DecodeScheduler` 划分 `P0` 当前图、`P1` 可见缩略图、`P2` 代理预取、`P3` 杂项与分析预热。
- **调度通道与让位**：
  - `P0` 不进后台队列，同键已在途则忽略，否则立即执行并维护 `P0InFlightCount`（`TrackP0`）；
  - `P1–P3` 共用事件驱动优先队列，同键执行 `latest-wins` 委托替换与单调提权；`P0` 在途时后台 worker 暂停取新任务但不打断已开跑任务，严禁在槽内空睡阻塞。
- **独立并行通道与剪枝**：`runAlongsideP0: true` 项进入独立有限并发通道立即开跑；`PruneQueued` 仅清理锁内尚未开跑的低优先级排队项（`≥ P2`），不影响在途项与 `P1`。
- **并发上限与生命周期**：后台并发度取 `min(Settings.NativePreloadParallelism, StorageProfile.DecodeParallelism)`，压力达 `Warning` 起收敛为 `1`；调度器关闭仅归属应用退出阶段（遵循 `ARCH-03`）。

---

## CACHE-06 纯代理邻居预取 · 必须

- **纯代理预取边界**：`BitmapPrefetcher` 必须永远只预载 `Proxy` 档（目标 = 适应区物理像素框 × `image.proxy.overscan` 1.0，FitExact），严禁预载任何 `Full` 档；在视口上报有效框（`ProxyTargetReady`）前暂缓提交。
- **P0 优先与窗口排序**：经 UI 队列后置调度确保当前图 `P0` 启动优先于本轮预取提交；窗口顺序固定为方向 `+1`、`+2` → `−1` → `±3` 核心窗口 → 方向加权远邻；其中方向 `+1`/`+2` 以 `runAlongsideP0` 提交（RAW 默认仅最近 1 张占并行名额），已开跑 Alongside 不随切图取消；切图时自动剪枝滑出新窗口的未开跑项。
- **防抖、介质与压力收口**：`PrefetchVisibleCenter` 遵循 `VisibleCenterPreloadCount` 与 `VisibleCenterDelayMs` 防抖；预取窗口与并发同时受 `StorageProfile` 与内存压力双重收口（`Caution` 收窄至 `±3`，`Warning`/`Critical` 及恢复观察期内暂停）。
- **端口解耦约束**：分析栏可见时的邻居分析预热必须通过解耦回调端口触发，严禁预取器硬编码依赖具体 AI 实现类；`BitmapPrefetcher` 必须通过只读端口消费列表、游标与设置状态，严禁直接耦合具体 ViewModel。

---

## CACHE-07 主图加载会话 · 必须

- **代际推进规则**：`PhotoLoadSession` 仅在照片 `StorageId` 发生实质变化时递增 `Generation`；`Proxy ↔ Full` 热替换与同身份引用刷新严禁改变 `Generation`。
- **同步命中与未命中路径**：缓存同步命中直接换上新图（不插黑帧、置 `CurrentWasCacheHit = true`）；未命中立即置空屏上旧图防止错图残留，先发真解码，格式满足 `IQuickPreviewDecoder` 时补发顶替预览，并按 `status.loading.delay` 延迟暴露加载态。
- **Full 升级与单调覆盖**：物理倍率 `≥ 100%`、超出当前代理覆盖或分析栏可见时必须走 `Full`；同代际内代理覆盖必须单调增长（较小代理不得覆盖更大代理或 `Full`）。`Full` 失败且屏上已有代理时仅发非阻塞提示并保留代理。
- **存储不可用与恢复**：存储不可用时取消在途加载但保留屏上现有像素租约；恢复可用后置一次性刷新标记，触发下一轮重新解码。
- **雾天增强生命周期**：雾天增强开关跨切图持续生效，新产物到达自动重算；会话保留最近 2 份 `WeakReference` 源产物到增强图的映射缓存（不延长源租约），压力达 `Warning` 时自动关闭增强并释放全部增强产物。

---

## CACHE-08 GPU 最近纹理缓存边界 · 必须

- **独立最近纹理缓存**：四端渲染宿主各自维护非当前最近 GPU 纹理缓存（容量覆盖当前 + `±3` 核心窗口，受平台显存字节上限约束）与同尺寸空纹理复用池。
- **零 CPU 租约持有**：GPU 纹理缓存仅以弱引用校验来源像素身份，严禁持有 CPU 像素租约。
- **记账与压力清空**：GPU 纹理及空纹理占用必须如实计入各宿主 `IMemoryClient.FootprintBytes`，并在压力 `Warning` 及恢复观察期内清空。
