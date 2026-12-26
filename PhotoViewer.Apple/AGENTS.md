# PhotoViewer.Apple — Apple 平台共享源（B4）

## 定位与上游链接

`PhotoViewer.Apple/` 属 **B4 层** Apple 平台共享纯源目录（不是独立程序集）：`PhotoViewer.Mac` 与 `PhotoViewer.iOS` 都以 `<Compile Include="..\PhotoViewer.Apple\**\*.cs"/>` 链接编译，命名空间统一 `PhotoViewer.Apple`。只承载两端共用的展示解码、Metal 渲染、Apple 输入/平台设施与验收探针，AppKit / UIKit 类型留在各自原生头工程。

后台分层与边界：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md) · 平台差异见 [Design/platforms.md](../Design/platforms.md)，主图口径见 [IMAGE-01–06](../Design/spec/image.md)，跨模块接线见 [Design/architecture.md](../Design/architecture.md) §5.6/5.7。

## 解码与渲染

| 文件 | 职责 |
|---|---|
| [ApplePresentationDecoder.cs](ApplePresentationDecoder.cs) | 主图解码：RAW 走 `CIRawFilter`、其余 ImageIO；F16 线性代理与 8 位 P3 Full 双出口，失败回退 ImageIO；RAW 内嵌预览顶替与 macOS/iOS 单路准入。 |
| [AppleImageIoDecoder.cs](AppleImageIoDecoder.cs) | 两端 HEIF / RAW 的 ImageIO 子采样、内嵌小图与整幅解码，预旋转并输出显式 sRGB BGRA8。 |
| [AppleBitmapConversion.cs](AppleBitmapConversion.cs) | 8 位 P3 行带绘制：8 行邻域、整图单次 pin、每 worker 独立 CGContext 与自动释放池。 |
| [MetalPhotoRenderer.cs](MetalPhotoRenderer.cs) | Metal 渲染核心：RGBA16F 绘制、八方向 UV、mipmap、导航读回、7 份最近纹理与空纹理复用、纹理字节记账。 |

## 平台设施

| 文件 | 职责 |
|---|---|
| [AppleInputMapping.cs](AppleInputMapping.cs) | 原生事件码与修饰键 → `AppGesture`；macOS keyCode 与 iOS HID usage 物理键位表。 |
| [AppleSymbolNames.cs](AppleSymbolNames.cs) | 业务命令与菜单项 → `IconCatalog` 语义 ID；SF Symbols 名称由 `Design/icons.json` 生成。 |
| [AppleSettingsStore.cs](AppleSettingsStore.cs) | 设置文档存单个 `NSUserDefaults` 键；损坏/旧版备份最多 3 份，解析归共享仓库。 |
| [AppleViewStateStore.cs](AppleViewStateStore.cs) | `IViewStateStore` 的 Apple 实现：每个视图状态一个独立偏好键，缺失返回 null。 |
| [AppleMemoryFootprint.cs](AppleMemoryFootprint.cs) | 进程 `phys_footprint` 与整机可用内存的 P/Invoke 读取；ABI 依据见硬约束。 |
| [AppleStorageProfileProbe.cs](AppleStorageProfileProbe.cs) | 本地卷画像：`statfs` 文件系统类型 + `NSUrl` 卷属性归入本机高速/可移除/网络档；Mac 与 iOS 启动期注入共享探测。 |
| [ApplePlatformLogProvider.cs](ApplePlatformLogProvider.cs) | 平台日志输出端：Foundation `NSLog`（固定单参调用、消息内 `%` 转义为 `%%`，不进可变参数 ABI），写失败只停用该输出端；私有滚动文件由 `Core.Diagnostics` 组合。 |
| [AppIcon.icon](AppIcon.icon/icon.json) | macOS / iOS 26+ 共享 Icon Composer 分层图标包（由 `Tools/generate-app-icons.py` 生成），两端构建时分别经 `actool` 编译进 `Assets.car`。 |

## 验收与探针

| 文件 | 职责 |
|---|---|
| [AppleAcceptanceChecks.cs](AppleAcceptanceChecks.cs) | Mac/iOS 共用验收：GPU 八方向角点、色卡中心像素与期望线性 scRGB 对照。 |
| [AppleBatchThroughputChecks.cs](AppleBatchThroughputChecks.cs) | 批量特征提取吞吐验收：隔离目录、Caution/Warning 起跑、三路落库与内存峰值。 |
| [AppleDecodeOptimizationProbe.cs](AppleDecodeOptimizationProbe.cs) | 解码优化探针：ImageIO/Core Image/RAW 路径对照与 iOS 行带候选。 |
| [AppleHeifThumbnailChecks.cs](AppleHeifThumbnailChecks.cs) | HEIF 小图取源与独立色卡对照，覆盖 120/400/560 档、整幅解码、朝向、色差与不足回退。 |
| [ApplePerfProbe.cs](ApplePerfProbe.cs) | 性能探针：分段计时、RAW 管线分解、代理解码并发与 SetTexture 上传。 |
| [AppleRawDecodeChecks.cs](AppleRawDecodeChecks.cs) | RAW 调度验收：单路准入、取消、前台优先、票面提升、幂等释放与顶替预览声明。 |
| [AppleTextureCacheChecks.cs](AppleTextureCacheChecks.cs) | Metal 缓存验收：真实上传/读回、LRU 与空纹理复用、字节上限、失败保帧、并发修剪。 |
| [EnhancementAcceptance.cs](EnhancementAcceptance.cs) | 增强验收工具：确定性低对比 JPEG、带 EXIF 方向码 JPEG 与导航帧四角签名。 |

## 本模块硬约束

- 本目录只用 Foundation / CoreGraphics / CoreAnimation / ImageIO / Metal 与共享 `PhotoViewer` 类型；AppKit/UIKit 类型留在各 head。
- Metal 绘制目标恒为 RGBA16F：F16 线性 scRGB 用 `RGBA16Float`，8 位 P3 用 `RGBA8Unorm_sRGB`，P3→扩展线性 sRGB 只取 `P3ToExtendedLinearSrgb`。
- `SetTexture` 先完成新纹理分配、上传与 mipmap，全部成功后才置换；任一步失败保留旧纹理并释放半成品。
- 非当前纹理按展示产物弱引用最多保留七份（覆盖当前 + ±3 窗口），合计 ≤ `min(桌面 768MiB / iOS 384MiB, 桌面 预算/6 / iOS 预算/10)` 且计入 `TextureBytes`；Caution 仍保留，Warning 及以上与恢复观察期清空。淘汰的同尺寸纹理至多两份留作空纹理复用。
- 键盘只认物理键位：macOS 用 `NSEvent.KeyCode`，iOS 用 HID usage；数字键盘 `+`/`−` 映射到 `OemPlus`/`OemMinus`。
- `CIFormat` 是托管枚举，传给 `RenderToBitmap` 前必须取 `CIFormat.Rgbah.GetConstant()`。
- 内存 ABI 以 xnu `vm_statistics64` / `HOST_VM_INFO64` 为准，读取后按返回计数校验；`mach_host_self()` 的 send right 用后归还。
- 验收与探针只写自有沙盒或 `artifacts/`；Mac 八套与 iOS 七套 `--pv-native-*` 回归是合并门。
