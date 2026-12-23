# Core/Image 解码流水线内部契约

> 模块内部机制与并发不变量。正式后台规范契约见 [Design/backend/04-decode-cache.md](../../../Design/backend/04-decode-cache.md)；跨模块端到端流程见[架构 §5.1 图片加载流水线](../../../Design/architecture.md#51-图片加载流水线)；返回 [AGENTS.md](AGENTS.md)。

## 1. 解码产物与租约

`DecodedImage` 的像素字段、构造校验、租约计数与池化归还契约以 [DEC-01](../../../Design/backend/04-decode-cache.md) 为唯一来源。展示流水线在租约之上只补池化接线：归还回调由 `ImageBufferPool` 在借出时注入，最后一份租约归零后先交还缓冲再清空 `Pixels`，非池化缓冲交给 GC。

`ImageBufferPool` 的边界：

- 1 KB–1 MB 按 2 的幂分档；≥1 MB 每八度 8 个子档，对齐浪费 ≤12.5%；超过 512 MB 档域直接新建，不入池。
- 每档张数上限：≥16 MB 为 2，≥1 MB 为 8，小档为 64；空闲总字节受 `MaxIdleBytes`（默认 512 MB）封顶。
- 只有长度恰好落在档位上的数组才入池；非本池产物、未对齐长度与超域缓冲直接丢弃。
- 压力从 Caution 起拒收 ≥1 MB 空闲缓冲，Critical 拒收全部；归还入栈后复查级别，避免与并行修剪交错时重新填满。
- `ReleaseIdle(bytes)` 从最大档开始丢弃空闲缓冲并返回实际释放字节，缓存腾容量时先走这里，再淘汰条目。
- 单次释放 ≥64 MB 或累计丢弃 ≥256 MB 时，在线程池后台触发一次 gen2；探测线程不做同步 GC。
- 池的空闲字节计入 footprint，因此缓存有效容量的“非缓存占用”包含它；压力修剪 Caution 清 ≥1 MB，Critical 清空。

## 2. 缓存键、跨档复用与保留排名

`BitmapCacheStore` 的缓存键是 `(StorageId.Value, ImageSizeClass)`，尺寸档只有 `Thumb`/`Proxy`/`Full`。像素编码不进键：同一键至多一条条目，编码变化靠复用判据或原地替换吸收，因此压力升降不会派生同档多份副本。

复用与替换判据：

- `Reusable(candidate, hint, requiredEncoding)`：按目标（适应区框或长边上限）与候选的源尺寸、方向解析所需长边；长边足够（允许 ±1px 平台取整容差），或产物已达源分辨率（解码器不放大），且编码保真度不低于需求。
- `IsSourceResolution` 同时比较长短边，两维都不小于源尺寸才算；单维不足仍按代理重解。
- `PresentationFidelity`：`RgbaF16` 为 2，`Rgba8` 为 1；其他编码调用即抛出，调用方不得自行猜通道布局的保真度。
- 代理档并发入库用 `Supersedes`：新产物长边更大，或长边相同而保真度更高才替换；否则保留已有条目并释放新产物，避免压力波动导致来回解码。
- 代理档写入用 `TryUpdate`/`TryAdd` 原子循环；未占优时归还新产物的租约并返回已有条目，已有条目的缓存租约不被覆盖丢失。Full 档写入同样走原子循环：同键并发收尾时替换旧条目并 `Release` 旧缓存租约，不把旧像素泄漏在缓存之外。
- `HasReusableProxy(filePath, hint, requiredEncoding?)` 只按代理复用规则查 Proxy 与 Full 档，不刷新 `LastAccessTime`、不获取租约，供预取跳过判断使用；长边上限口径由 `DecodeSizeHint.ProxyTo` 表达。

跨档规则（双向）：

- 代理请求先查 Proxy 档，再查同身份的 Full 档；两处都要求长边足够且保真度不低于本次代理编码。F16 Full 可满足 8 位代理请求；8 位 Full 不满足 F16 代理请求。
- Full 请求先查 Full 档，未命中再查 Proxy 档；候选必须实际达到源分辨率。注入编码策略后，候选编码须为 `Rgba8`/`RgbaF16`，再按保真度比较；未注入策略的兼容路径要求编码完全相同，不跨通道布局推断。
- 跨档命中只借原实例并沿用它自己的缓存租约：不复制像素、不为对方档新建条目、不改动预取档位与编码协商。
- `TryAcquireCached(file, hint)` 与异步请求同判据，只查缓存、命中携调用方租约返回，不解码、不排队，供加载会话决定“保留前一张”。

在途去重与准入（`InflightDecodeCoordinator`）：

- 键为存储身份；代理键再拼 `#fit宽x高`（适应区框）或 `#proxy长边`（长边上限口径）。同键请求合并到同一条 `Lazy<Task>`，登记项携带可提升的 `DecodeTicket`；合并结果返回前按 `Reusable` 复核，不满足目标的小产物会被丢弃并补解。
- 合并进来的更高优先级请求就地提升该解码的票面（只升不降）；P0 翻到后台已开跑的预取时，解码在原任务内按 P0 排队。
- 原请求取消而当前调用仍有效时重发，不把取消当作解码失败；P0 并入被准入拒绝的低优先级任务时，豁免并自行重发一次。
- 一切解码先 `MemoryGovernor.TryAcquire(estimate, priority)`：P0 豁免但记账；非 P0 预算不足直接拒绝，不排队。解码完成用 `ByteCount` 复核，实际超出估算时按差额处理。
- 准入估算按本次目标档实际协商的 `PixelEncoding` 计算每像素字节：代理按适应区框的 3:2 适屏像素（横竖两种朝向取较大者，上限 3300 万）`× bpp`，长边上限口径按 `targetLongEdge × max(1, targetLongEdge × 2/3) × bpp`（解码完成后 `SetActual` 精确校正），Full 按源像素 × 本次编码；`EstimateDecodedSizeAsync` 接受编码参数，避免 F16 代理被按 8 位 Full 口径低估。
- 代理解码失败时 P0 回退 Full 以保证正确性；Full 与代理都失败才向会话报错。

容量与淘汰（`BitmapEvictionPolicy`）：

- `EffectiveCacheCapacityBytes = max(256 MB, min(用户上限, 预算 × (1 − (Caution 进入阈值 + 5)/100) − 非缓存占用))`；默认 Caution 进入阈值 20% 时系数为 75%。非缓存占用 = `max(0, footprint − 主分区缓存)`，含缩略图分区与池空闲字节。每轮 Governor 探测后重算。
- 主分区张数上限四端统一为内部安全防线 400（不暴露用户张数设置）；`AutomaticCacheLimit` 为 true 时忽略用户内存上限，完全按预算推导；预算或 footprint 未知时退回用户上限。
- `EnsureCapacityAsync` 在 `主分区缓存 + 在途预留 > 有效上限` 时先 `ReleaseIdle`，再按淘汰序修剪；超大需求收到 80% 安全水位，避免边界反复淘汰。P0 当前图在腾完可淘汰条目后直接放行——并发后台预载的在途预留可能仍顶过上限，但主图加载不得因此失败；非 P0 仍要求落在上限内。
- P0/P1 可淘汰任意非当前条目；P2/P3 只淘汰排名比目标差或未入排名的条目，腾不出即跳过，不解码也不刷错误。
- 淘汰序：未入排名的 LRU 在前 → 排名从最不重要到最重要（排名值降序）→ 同排名先 Full 后 Proxy；排名 0（当前图）与 1（上一张）在同排名内保持 LRU，排名 0 永不因容量淘汰。
- 缩略图分区独立按张数/字节上限修剪，不参与主分区容量账；文件夹切换可整批 `ClearThumbnailClass`。
- 压力矩阵：Caution 只淘汰未入排名的主分区与缩略图条目（完整保留 ±3 窗口与排名内项）；Warning 主分区保留排名 ≤3（当前/上一张/方向 ±1），缩略图只留排名内；Critical 全库只留排名 0；无排名时退回“只留最近访问的一张 Full”。

批量分析取图（`AnalysisImageFacade`）：

- `AcquireAnalysisImageAsync` 在后台线程完成元数据读取、预留、回收与解码，自进 `BatchAnalysisContext` 与 P3 票面；产物经 `ColorEngine.ToAnalysisSrgb8` 统一为 sRGB8、显示朝向，不进入展示 LRU。
- 命中展示 Full 或已达源分辨率的代理时只借原实例；缓存候选不是全分辨率时丢弃并重解一次，仍不是则按伪 Full 抛 `InvalidOperationException`（与容器/EXIF 逻辑尺寸按 95% 容差比对）。
- 工作集估算 = 像素 × (源编码字节 + 12)（sRGB8 产物、方向第二份缓冲、float 亮度平面），再上浮 12.5% 加 64 KB；缩略图预留按 2 MP 起步，实际超出按差额 `TryGrow`。
- 预留不足时只要还有可释放在途分析 root 就等待其释放，无墙钟超时；出口只有取消与 Critical。无在途 root 时 `ReclaimForAnalysis` 定向回收空闲池与非当前主缓存，仍不足才明确失败；嵌套取图不等待，避免与外层 root 成环。

## 3. 加载会话代际闸与顶替预览

`PhotoLoadSession` 区分内部请求代际与对外展示代际：每次 `SetFile` 递增内部请求代际并更换 CTS，作废旧解码与旧增强；公开 `Generation` 只在提交新存储身份的展示结果或清空为黑屏时递增，同一存储身份的引用刷新、代理↔Full 热替换、代理增大与增强暂留都不变，宿主据此区分切图与热替换。

`PhotoLoadSession.SetFile`：

- 同一 `StorageId`、屏上有图且无错误时只更新文件引用，不换代、不重解；刷新重建的 `ImageFile` 因此不会重置视口。
- 其余情况递增内部请求代际、取消并更换本代际 CTS、作废在途增强、清空错误与 Full 失败态，再按当前 `needsFull` 与代理目标计算所需档位。
- 同步 `TryAcquireCached` 命中：`Image` 不经过 null，不显示加载提示，`IDisplayLoadSignal.CurrentWasCacheHit` 置 true。增强关闭或“源产物→增强图”映射命中时 `Replace` 一次直接上屏；增强已开启且映射未命中时，屏上保留前一张展示图与旧 `Generation`，新源产物进入待提交槽，后台增强完成后一次原子提交新增强图、新代际与视口。
- 未命中：`CurrentWasCacheHit` 置 false，立即 `Replace(null)` 进入黑屏加载（清空即完成新存储身份的展示代际提交），先发真解码，再在平台实现 `IQuickPreviewDecoder` 且格式可顶替时发顶替预览，最后按 `StatusLoadingDelay` 延迟暴露 `IsLoadingVisible`；`file == null` 同样置 false。增强开启时解码与增强在后台连续完成，就绪后一次原子交付增强图，不插入未增强原片帧。

缓存命中但增强未就绪的待提交槽：

- 持有新图原片租约直到增强完成、被下一次切图作废或回落提交；作废时立即归还租约，回落提交时把该原片连同档位、代理覆盖与 `Generation` 一次上屏。
- 屏上保留前一张展示图与旧 `Generation`，后台增强完成前不把未增强原片交给展示层；屏上本为空或错误态时先清错并保持黑屏。
- 待提交期间再次切图立即作废该槽与在途增强；中途关闭增强、压力到 Warning 或增强失败时取消在途增强并立即提交槽内原片，不滞留旧图，失败不自动重试。

异步解码（切图未命中、代理↔Full 热替换、代理增大、顶替预览）在后台连续完成解码与增强后一次 UI 提交，不插入未增强原片帧：切图未命中期间保持黑屏，热替换期间保持当前增强代理。切图未命中在清空黑屏时已提交新存储身份的展示代际，热替换不改变 `Generation`；增强完成只提交图像、档位与视口，不重复推进代际。

视口与升级：

- `UpdateViewport(fitWidthPixels, fitHeightPixels, needsFull)` 收到适应区物理像素框（已扣除栏位 `FitInsets`），任一维 <1 时直接忽略，避免把代理目标钳成 1 像素；有效框写入 `BitmapLoader.ProxyFitTarget`。
- 代理目标 = `ProxyFitTarget` × `DesignTokens.ImageProxyOverscan`（1.0×）按当前照片显示朝向等比适配、不放大源图；`ProxyFitTarget` 以单个 `long` 原子发布，首次从无到有时触发 `ProxyTargetReady`，预取据此补排一轮。
- 首次真解码在途时不受理视口变化发起的升级/换代理；首次代理上屏后若 `needsFull` 仍成立，补一次 Full。
- 待提交窗口内视口变化按槽内待提交档位判定，只决定增强完成后的提交或补发解码，不提前改变屏上档位与 `Generation`。
- 同代际内代理覆盖单调增长：较小代理不得覆盖更大代理或 Full；顶替预览不参与该比较，真产物永远替换顶替图。
- Full 失败且屏上已有代理时只写 `FullError` 并保留代理；仅当屏上无图时写 `Error`。重试只在 `needsFull` 上升沿或代理目标增长时发生。
- 当前代际的请求被外部取消时复位 `_fullLoading`/`_initialLoading` 并给出可见错误；屏上只有顶替图时撤下顶替图，按无图口径报错。

顶替预览生命周期：

- `HasQuickPreview` 只判扩展名/格式，不做 I/O；产物必须与正式解码同编码，`SourceWidth/SourceHeight` 为全分辨率源尺寸，`Orientation` 为待应用方向。
- 只在 `_image == null`、无错误、代际与取消令牌都仍当前时上屏；`IsSubstitute` 与 `IsProxy` 同时为真，细节预览等以代理为闸的消费方据此排除。
- 增强开启时顶替预览同样先完成增强再交付，不先上屏未增强预览。
- 顶替图不入缓存、不触发 `IDisplayLoadSignal.Subscribe`；真图到达或换文件时释放租约。真解码失败时先撤下再报错，不把预览当成功。

增强预览生命周期：

- 开关跨切图持续生效；`Image` 在增强图就绪后返回增强图，新展示产物到达自动重算。
- 会话保留最近 2 份“源展示产物实例 → 增强图”，源只持 `WeakReference`，不延长源像素租约；增强图归会话。A/B 回切或同一实例回来时直接复用，不重算。
- 增强已开启且映射未命中时，新产物的解码与增强在同一后台任务里连续完成，完成后一次 UI 提交：新增强图与当前展示代际、档位、视口同帧生效；切图未命中期间保持黑屏，同图热替换期间保持当前增强代理，均不插入未增强原片帧。
- 缓存命中暂留前一张期间，新图原片只挂在待提交槽、不进入 `Image`；关闭增强、压力 Warning 或增强失败时取消在途增强并立即提交该原片，旧展示图租约随提交归还。
- 增强图与对比缓存计入 `FootprintBytes`；压力到 Warning 时在 UI 线程关闭增强、释放全部增强图并发一次 `Notice`。
- `IsEnhancing` 表示已开启但未就绪；持续超过 `ImageBusyDelay` 才置 `IsEnhancingVisible`，失败/取消/关闭立即归 false，不静默停留。再次切图、关闭增强、Warning 与失败都取消在途增强令牌，`EnhanceToDisplay`/`EnhanceInPlace` 收到取消即释放临时缓冲。

存储不可用与释放：

- `SetStorageUnavailable(true)` 取消在途加载但保留屏上像素租约；期间 `SetFile` 只接受 `TryAcquireOfflineImage` 的缓存命中。
- 恢复可用后置一次性刷新标记，下一次 `SetFile` 按新引用重新解码。
- `Dispose` 注销内存客户端、作废代际与增强令牌、释放当前图与全部增强图。

## 4. 调度通道与预取

`DecodeScheduler` 是静态类，四个优先级：P0 当前照片、P1 可见缩略图、P2 代理预取、P3 杂项。

- P0 不进 worker 队列：同键已在途则忽略，否则立即 `Task.Run` 并递增 `P0InFlightCount`；主图路径可用 `TrackP0()` 包裹一段在途区间。
- P1–P3 进同一队列，按键去重；新请求替换队列项的 `Work`（latest-wins，避免沿用已取消轮次的令牌）并只提升优先级；同优先级按提交序号 FIFO。P1 数值小于 P2，worker 在 `P0InFlight == 0` 时纯事件驱动出队，自动先消费 P1 缩略图再执行 P2 预取，不在槽内空睡阻塞。
- 后台 worker 并发度取 `MaxBackgroundParallelism`；P0 在途时暂停取新工作，已在跑的不打断。并发度下调时超额 worker 自行退出。
- `PruneQueued(shouldRemove, minPriority = P2_Prefetch)` 在锁内移除满足条件且优先级数值不小于 `minPriority` 的未开跑排队项（同时从在途键集合移除），预取翻页时据此清掉已滑出新窗口的旧预取项；在途项与 P1 不受影响。
- `Submit(..., runAlongsideP0: true)` 的项不进 worker 队列，由独立通道立即开跑，并发上限 `MaxAlongsideParallelism`（默认 2），按优先级与序号取项；这样不会被同池的缩略图或远邻预取挡在队尾。
- 每个工作项执行时把自身优先级与 Alongside 写进 `DecodeContext`，其内部发起的平台解码因此按同一票面排队。
- 票面只升不降：`Promote` 取更小优先级并把 Alongside 置位；`CreateTicket` 不继承 P0，但继承外层 Alongside（P0 自身除外）。

`BitmapPrefetcher`：

- **只预载代理**：邻居与当前图都不解 Full；Full 只在放大超出代理能力或分析栏可见时由展示会话按需解码。
- 视口守卫：`BitmapLoader.ProxyFitTarget` 未上报（无效框）时直接跳过本轮；首次有效 `UpdateViewport` 触发 `ProxyTargetReady`，为存活实例补排一轮。
- **P0 优先**：`PrefetchAroundCurrent` 把规划与提交投递到 UI 队列，等同帧 `CurrentFile` 的同步订阅者（主窗口 `SetFile`）跑完并启动 P0 后才提交预取，沿 P0 并行项不会反超主图。
- 邻居排序：方向 +1、+2 → 反方向 −1 → 方向 +3 → 反方向 −2、−3 → 其余按“方向距离 d 计 d、反方向 d 计 2d”加权铺满。新一轮开始时 `DecodeScheduler.PruneQueued` 清掉不在本轮目标集合中的旧预取排队项（`#thumb` 缩略图项归缩略图通道，不参与剪枝）；已开跑的项不在队列中，不受影响，若恰好翻到它则由 P0 经 `DecodeTicket.Promote` 提权合并。
- 每张邻居作为 P2 工作项，入口用无副作用的 `BitmapLoader.HasReusableProxy` 判断已可复用即跳过（不刷 LRU、不取租约），未命中才按代理目标解码。
- 方向上的前 `AlongsideP0Depth` 张邻居（节能 1 / 平衡 2 / 高性能 3，受 `STOR-03` 介质收口）以 `runAlongsideP0` 提交；RAW 的并行名额默认只保留 +1 一张，避免多路 RAW 渲染互相拖慢。`RawAlongsideLookahead` 默认 2；扩大窗口时（iOS 启动期设为 4）仍只让窗口内最近一张 RAW 获得并行资格，且受该方向预载份数限制。
- 前后预载基准窗口、后台并发与滚动中心预载均由 `PerformanceMode` 自动推导，并按当前有效缓存可容纳适屏张数自动收口（`前 + 后 ≤ max(3, 可缓存适屏张数 × 50%)`）。
- 沿 P0 并行的项一旦开跑就链应用令牌与文件夹令牌，不链轮次令牌，因此切图不取消在途解码；应用停止仍取消。
- 应用活跃闸统一由 `Core.Platform.ApplicationActivityGate` 维护：失活取消当前代际令牌并拒绝新投递；回前台换新代际，让弱引用登记的存活实例重排邻居。预取只订阅该闸并保留自身诊断计数；后台状态不写内存压力、不进入恢复观察期。
- 压力响应：Caution 不收轮次、不停预载，只把窗口收窄到 ±3 核心窗口；Warning/Critical 取消在途轮次、工作项入口跳过，Warning 起后台并发降 1；从高压回 Normal 后等 `RecoveryHold + 50ms` 再重排，避开观察期右边界。
- `PrefetchVisibleCenter` 入口先检查滚动预载份数 `≤ 0`（节能档为 0 时直接返回，不触发预载），随后按档位防抖延时等待，下一次滚动触发的取消会中断等待；防抖结束后只排可见区中心附近的代理。
- 分析栏可见时，邻居解码完成后顺带算指纹与派生数据并写入 `AnalysisResultCache`，让前后切图成为纯 UI 交换。

## 5. 色彩/几何重采样与雾天增强

### 5.1 解码色彩与几何

`SkiaImageCodec` 是 Core 唯一像素操作出口，解码保留文件内的编码值，不先收敛到 sRGB：

- JPEG 的 ICC 从容器 APP2/EXIF 自读；有效 ICC 优先，其次 `EXIF ColorSpace=2`/`R03` 推 Adobe，否则 sRGB。
- 非 JPEG 用 codec 报告的色彩空间：原色即 sRGB 时原样保留；原色相同仅曲线不同（如只写 gAMA/cHRM 的 PNG）在解码期精确换到 sRGB 曲线；能导出 ICC 时标 ICC 并保留原值；无法表达时解到 `RgbaF16` + 线性 scRGB，保住建负值与 >1 的广色域分量。
- 几何变换（`ToBgra32`、`Crop`、`ScaleToLongEdge`、`ScaleToExact`、`ApplyOrientation`）一律带走编码、`ColorSpace`、`IccProfile`、源尺寸与待应用方向；`ApplyOrientation` 产物的方向契约为 1，90°/270° 时源几何随之互换，`Crop` 的源尺寸按裁剪块计。
- 8 位 `Bgra32`/`Rgba8` 的缩放走 Skia canvas：缩小 ≥2× 的轴先做级联盒式预滤波（阶段尺寸 `max(dst, cur/2)`，低于 2× 的轴保持原长），其中严格 2:1 / 1:1 的级用 `Linear` + 无 mipmap 快路径、其余级对 8 位预乘像素直接做面积平均；剩余比例再由 Mitchell（代理）或 `Linear`（模型输入）精修。≥1 MP 目标按水平行带并行，每带用整幅目标表面 + `ClipRect` 绘制，矩阵与单线程完全相同、逐像素一致。方向仍走画布整数置换；F16 走纯托管路径。

### 5.2 F16 线性纯数值重采样

F16 表面是线性光，带负值与 >1 的扩展色域；Skia 画布即使把源/目标色彩空间置空、alpha 按不透明处理，也会把分量钳到 [0,1]。因此 `ScaleToLongEdge`、`DecodeToFit` 的 F16 精缩与 `ApplyOrientation` 的 F16 方向变换都不经 canvas：

- 缩放按比例选核：缩小 ≥2× 用面积平均（重下采样的理想前置滤波），轻微缩放用 Mitchell（B=C=1/3，support 2）；两遍可分离，权重预计算并归一。
- 水平遍写 float 中间缓冲，垂直遍直接写 half，避免半精度在多次加权中累积误差；产物继承源尺寸、方向、色彩标签与 ICC。
- 方向变换是 90° 整数倍旋转与水平镜像的整数像素置换，不需要插值；产物尺寸按变换后的宽高分配。
- 回归口径：扩展色域（负值 / >1）在两个缩放分支与 8 种方向组合后都保留；F16 方向后的几何与 8 位路径逐像素一致。

### 5.3 CLHE 雾天增强

`ImageEnhancer` 只接受 8 位编码（`Bgra32`/`Rgb24`/`Rgba8`），误传 F16 显式抛出，不按字节误算。流程固定：

1. 亮度直方图：BT.601 定点 `(77R + 150G + 29B) >> 8`；按行分 8 区独立统计，最后整数合并，结果与串行一致。
2. 限对比裁剪：每 bin 封顶到 `max(1, ClipFactor × 总数 / 256)`，削下的质量均匀回填 256 个 bin；`ClipFactor` 默认 2.0。
3. 累积分布 LUT：`cdfMin` 归一化，最暗有效级映到 0，输出 0–255 单调映射。
4. 保色度重建：`ch' = Y' + s·(ch − Y)`，`s` 默认 1.0；逐通道把 `s` 收紧到重建值恰好落在 [0,255]，物理最小去饱和，不做硬钳位。亮度严格等于 `LUT[Y]`，色相与亮暗顺序不变。

`Enhance` 先租缓冲并按行拷贝再处理；`EnhanceInPlace` 只允许调用方独占的 8 位缓冲。展示入口 `EnhanceToDisplay` 先把源转 sRGB8，源本身即 sRGB8 时另取独占副本（`Crop` 整幅），增强后用 `ColorEngine.ToDisplayEncoding` 回到源的展示编码与色彩标签：8 位档保持 Display P3 / sRGB / ICC，F16 表面回 F16 线性 scRGB。

`EnhanceToDisplay` / `EnhanceInPlace` 接受取消令牌并在逐行处理间检查：取消即停止后续行、释放临时缓冲并以取消结束，不交付半成品。会话在再次切图、关闭增强、压力到 Warning 或增强失败时取消在途增强，同时立即把待提交的新图原片提交上屏，避免旧图滞留。

### 5.4 HEIF 快速路径与容器解析

`HeifContainer` 是纯托管 ISOBMFF 子集解析：`ftyp`、`meta`（`pitm`/`iinf`/`iloc`/`idat`/`iref`/`iprp`）、属性 `hvcC`/`ispe`/`colr`/`irot`/`imir`/`clap`/`pixi`、主图 `hvc1` 与 `grid`、`thmb` 缩略图项。要点：

- 同一项上的多个 `colr` 全部合并（`nclx` 与 `rICC`/`prof` 各取首个有效项）；网格项与瓦片/缩略图项按“自身优先、缺失补齐”合并，避免丢 ICC 或丢矩阵。
- 变换按 `ipma` 顺序复合，折算成 EXIF 方向；`grid` 按 `dimg` 行优先排列瓦片，画布只取 `ispe` 有效区域。
- 主图类型 `av01`/`iovl`/`iden`/`unci`、真正裁剪的 `clap`、尺寸不一的网格等超出支持面时返回 null 与具体原因，由调用方回落平台 HEIF 解码。

`FastHeifDecoder` 在支持面内走自解析 + 可插拔硬件瓦片解码（`IHeifHardwareTileDecoder`）或 `pvhevc` 并行解瓦片：

- 一次 `ReadAllBytesAsync` 读稳定长度文件并复用给快速路径与回落路径；容器解析失败、位深/色度/传输特性超出支持面或原生库与硬件后端均不可用时返回 null。
- 平台可通过 `ConfigureHardwareDecoder` 注入硬件瓦片解码后端（`IHeifHardwareTileDecoder`，如 Android `MediaCodec` 4:2:0 VPU 池）或可选整图硬解后端（`IHeifHardwareImageDecoder`，如 Windows `D3D11VA` 8/10bit 4:2:0 池 + 显存内拼接/色彩/缩放）；容器满足 `CanDecode` 时优先尝试硬件路径，任何不支持、异常或格式不符都释放租约并无感回退 `pvhevc` CPU 瓦片解码。
- 准入分两道：同时在转换的图像数（默认 `max(2, 处理器数/4)`）与全局解码上下文（默认处理器数，P0 另有额外额度）；整幅图开跑前一次性预留全部瓦片上下文，避免多图各持一部分许可互相等待。
- 排队按 `DecodeContext` 票面分 P0 / 沿 P0 并行 / 普通后台；P0 可越过排队中的后台并使用额外上下文，后台在 P0 在解时让位并收窄瓦片并行度。
- 主图在入闸前按全部瓦片与 ICC 中间图估算临时内存；P0 豁免但记账，后台拒批抛 `MemoryAdmissionException` 而不返回 null，避免再触发一次更大的回落分配。最终展示缓冲由调用方预留，容器 `thmb` 小图不加整幅预留。
- 色彩以 ICC 优先，其次 `nclx`（缺失回落码流 VUI），再交给 `YuvImageConverter`；高位深源走半浮点中间图，不先量化到 8 位；PQ/HLG 等 HDR 传递特性如实拒绝，不做 tone map。
- 产物未旋转并携带真实源尺寸与方向，由展示链路统一按容器方向摆正；分段耗时写入 `HeifDecodeStats`（gate/contexts/tiles/convert 与峰值在途图像数，按 P0/后台分列）。

`YuvImageConverter` 把色度上采样、YCbCr 反矩阵、原色转换、Mitchell–Netravali 缩放与量化放在同一遍完成，同时支持平面（`ChromaPixelStride = 0/1`）与半平面交错（NV12/NV21/P010，`ChromaPixelStride = 2`）以及高位对齐样本逻辑右移（`SampleShift`，如 P010 右移 6 位）：

- 目标尺寸等于画布时逐像素直通；缩小时在 gamma 编码的 R'G'B' 上做可分离重采样，核支撑按缩放倍数展宽。
- 按输出行带并行，每个线程只持有一行源与若干行横向结果，不物化全幅浮点中间图。
- 8 位 RGBA 的 sRGB 路径与 BGRA32 输出逐字节同值（仅通道序不同）；P3 目标在 P3 源上直接量化，不裁到 sRGB 色域。
- 携带 ICC 的源走专用出口：只做 YCbCr 反矩阵，输出该 profile 空间内的编码值，再由 `ColorEngine` 转到目标空间。
- 支持面：原色 BT.709/sRGB、BT.2020、Display P3；传递函数 BT.709 曲线族、sRGB、线性、伽马 2.2/2.8；矩阵 BT.709、BT.601、BT.2020 非恒定亮度。其余组合显式拒绝。
- 批量分析作用域内忽略注入的 `ConversionTaskScheduler` 与 `MaxDegreeOfParallelism`，改用 `BatchAnalysisContext.CpuScheduler` 并接作用域取消令牌；作用域外保持注入调度器与上限。
