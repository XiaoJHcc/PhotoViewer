# PhotoViewer.Mac — macOS 原生壳（B4）

## 定位与上游链接

macOS 头工程属 **B4 层** AppKit + Metal 原生壳，双版本 `PhotoViewerEdition=standard|ai`；本壳只做 AppKit 宿主、事件接线与向 B3 [PhotoViewer.Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md) 注册 17 槽平台能力（16 必需 + AI 版可选 CoreML 推理加速）并经 `VerifyAssemblyComplete` 自检冻结，共享源由 csproj 链接编译。

- 后台分层与装配：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（APP-04/05） · [Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md)
- macOS 原生看图链路：[architecture §5.6](../Design/architecture.md#56-macos-原生看图链路)
- 平台差异与实现状态：[platforms.md](../Design/platforms.md)
- 构建、运行与发包：[DEV.md#macos](../DEV.md#macos)
- Apple 共享源（解码/Metal/验收）：[PhotoViewer.Apple/AGENTS.md](../PhotoViewer.Apple/AGENTS.md)
- 跨壳共享源（几何/命令表）：[PhotoViewer.Shared/AGENTS.md](../PhotoViewer.Shared/AGENTS.md)

## 代码索引

### 启动、平台接线与 Core 适配

| 文件 | 职责 |
|---|---|
| [Program.cs](Program.cs) | 原生 AppKit 启动入口，直接交给 `MacNativeApplication.Run`。 |
| [Native/MacNativeApplication.cs](Native/MacNativeApplication.cs) | AppKit 生命周期、ReactiveUI builder、应用数据根（`~/Library/Application Support/PhotoViewer` / `PhotoViewer AI`，验收覆盖 `artifacts/`）、日志输出端、向 B3 `AppBootstrap` 注册平台能力、`MacOpenPaths` 外部打开桥接登记、`VerifyAssemblyComplete` 装配自检与冻结、退出第 7 步释放日志输出端，以及 `--pv-stress` / `--pv-perf-probe` 入口。 |
| [Native/MacUiServices.cs](Native/MacUiServices.cs) | AppKit/.NET/Rx 调度、`NSOpenPanel` 与 bundle 模型资源。 |
| [Native/MacOpenPaths.cs](Native/MacOpenPaths.cs) | 命令行、Finder/Dock/打开方式与拖入路径 → 共享存储引用，投递 `OpenRequestChannel`。 |
| [Native/MacProductInfo.cs](Native/MacProductInfo.cs) | 显示名取 `.app` 的 `CFBundleDisplayName`，缺省按编译能力回退。 |
| [Native/MacDesignColors.cs](Native/MacDesignColors.cs) | 把 `DesignTokens` 的 `0xAARRGGBB` 令牌统一转成 AppKit `NSColor`。 |
| [Core/MacHeifDecoder.cs](Core/MacHeifDecoder.cs) / [Core/MacRawDecoder.cs](Core/MacRawDecoder.cs) | 缩略图与兼容解码，维持 8 位口径；主图展示不走此入口。 |
| [Core/MacMemoryBudgetProvider.cs](Core/MacMemoryBudgetProvider.cs) | 预算 = 物理内存 × 50%，可用 = 预算 − 进程 `phys_footprint`。 |
| [Core/MacPresentationEncodingPolicy.cs](Core/MacPresentationEncodingPolicy.cs) | Mac 展示编码恒为 RGBA16F 扩展线性 sRGB。 |

### 窗口与面板

| 文件 | 职责 |
|---|---|
| [Native/MetalPhotoView.cs](Native/MetalPhotoView.cs) | `MetalPhotoRenderer.Layer` 的 AppKit 宿主，原生事件包成 `PhotoViewport` 操作。 |
| [Native/MacMainWindow.cs](Native/MacMainWindow.cs) / [Titlebar](Native/MacMainWindow.Titlebar.cs) / [FilterBar](Native/MacMainWindow.FilterBar.cs) / [Menus](Native/MacMainWindow.Menus.cs) / [Materials](Native/MacMainWindow.Materials.cs) | 主窗口宿主（按职责 partial 拆分）：共享分区、标题栏、筛选条、菜单与模糊材质层。 |
| [Native/MacNavigationIndicator.cs](Native/MacNavigationIndicator.cs) | IMAGE-06 放大指示器：无边框圆角缩略图、底部渐暗保护层、四角容器同心圆角白框、等宽百分比与拖动定位。 |
| [Native/MacControlBar.cs](Native/MacControlBar.cs) | EXIF、评分与命令三个原生分组及滚动宿主，测量取共享 `ToolbarFlowLayout`。 |
| [Native/MacRatingSourcesPopover.cs](Native/MacRatingSourcesPopover.cs) | RATING-04 来源浮窗：`NSPopover` + 共享布局/VM，每窗口复用唯一实例。 |
| [Native/MacFilmstripView.cs](Native/MacFilmstripView.cs) | 单行/单列 `NSCollectionView` 布局、可中断缓出滚动与滚轮接管。 |
| [Native/MacThumbnailItem.cs](Native/MacThumbnailItem.cs) | 虚拟化卡片：单层底板、选中底色、照片区、评级与 0 号冲突槽位。 |
| [Native/MacSimilarityPanel.cs](Native/MacSimilarityPanel.cs) | 相似聚类面板：复用卡片与单轴列表，含相似度第二行、空态与停靠区宽度。 |
| [Native/MacStatusToast.cs](Native/MacStatusToast.cs) | STATE-03 非模态结果提示条，按令牌停留后自动消失且不参与命中。 |
| [Native/MacFolderUnavailableBar.cs](Native/MacFolderUnavailableBar.cs) | STATE-05 文件夹不可用持续状态与原生「重新打开…」按钮。 |
| [Native/MacSymbols.cs](Native/MacSymbols.cs) / [Native/MacInput.cs](Native/MacInput.cs) | SF Symbol 生命周期/着色；`NSEvent` → 共享手势映射的宿主入口。 |
| [Native/MacAnalysisHost.cs](Native/MacAnalysisHost.cs) | 把分析栏可见性、即时计算与展示位图上报共享 `ViewModels/Analysis/AnalysisPresenter`。 |
| [Native/MacAnalysisPanel.cs](Native/MacAnalysisPanel.cs) / [Native/MacDetailPreview.cs](Native/MacDetailPreview.cs) | 分析栏瓦片排布与细节预览：共享几何、物理倍率裁剪、hover 绿框。 |
| [Native/MacDiagnosticTile.cs](Native/MacDiagnosticTile.cs) / [Native/MacShakeFieldView.cs](Native/MacShakeFieldView.cs) | 诊断瓦片外观与准星命中；抖动矢量场定长线段绘制。 |

### 工具、设置与工程

| 文件 | 职责 |
|---|---|
| [Native/MacToolsWindow.cs](Native/MacToolsWindow.cs) / [Native/MacExifDetailView.cs](Native/MacExifDetailView.cs) / [Native/MacDiagnosticView.cs](Native/MacDiagnosticView.cs) / [Native/MacRatingSyncView.cs](Native/MacRatingSyncView.cs) | 非模态单例工具窗：SwiftUI 双分类双栏外壳 + EXIF 表格 / DINO·CV 诊断页；星级同步矩阵页保留独立实现。 |
| [Native/MacNativeSettingsPresenter.cs](Native/MacNativeSettingsPresenter.cs) / [Native/MacSettingsBridge.cs](Native/MacSettingsBridge.cs) | 设置工作副本、校验持久化与 SwiftUI 状态/动作桥；动态库 C ABI。 |
| [Native/SwiftSettings/MacSettingsUI.swift](Native/SwiftSettings/MacSettingsUI.swift) | 设置窗口 SwiftUI 实现，以 `@_cdecl` 导出并按 JSON 动作回传。 |
| [Native/SwiftSettings/MacToolsUI.swift](Native/SwiftSettings/MacToolsUI.swift) | 工具窗口 SwiftUI 外壳，详情栏挂 C# 拥有的 `NSView`。 |
| [PhotoViewer.Mac.csproj](PhotoViewer.Mac.csproj) / [Info.plist](Info.plist) / [Entitlements.plist](Entitlements.plist) | 双版编译与打包输入；构建只改写 obj 下的 Info.plist 副本，并经 `actool` 将共享 [AppIcon.icon](../PhotoViewer.Apple/AppIcon.icon/icon.json) 编译为 `Assets.car`。 |
| [publish.sh](publish.sh) | 按 `--edition` 的 standard/ai/both 发布变体，版本取根 `Directory.Build.props`。 |

### 验收与探针

- 主套件与快照：[NativeAcceptanceRunner](Native/NativeAcceptanceRunner.cs) · [NativeSnapshots](Native/NativeSnapshots.cs) — 真实窗口回归、截屏与共享色卡/方向判定。
- 主界面分项：[NativeMainLayoutAcceptance](Native/NativeMainLayoutAcceptance.cs) · [NativeToolbarAcceptance](Native/NativeToolbarAcceptance.cs) · [NativeFilmstripAcceptance](Native/NativeFilmstripAcceptance.cs) · [NativeAnalysisAcceptance](Native/NativeAnalysisAcceptance.cs) — 布局、控制栏、胶片栏与分析栏。
- 面板与交互分项：[NativeToolsAcceptance](Native/NativeToolsAcceptance.cs) · [NativeSimilarityAcceptance](Native/NativeSimilarityAcceptance.cs) · [NativeSettingsAcceptance](Native/NativeSettingsAcceptance.cs) · [NativeInputAcceptance](Native/NativeInputAcceptance.cs) · [NativeFaultAcceptance](Native/NativeFaultAcceptance.cs) — 工具窗、相似面板、设置、输入与失败注入。
- 双版本与辅助：[NativeEditionAcceptance](Native/NativeEditionAcceptance.cs) · [NativeEditionAnalysisChecks](Native/NativeEditionAnalysisChecks.cs) · [NativeLocalizationAcceptance](Native/NativeLocalizationAcceptance.cs) · [FixturePaths](Native/FixturePaths.cs) · [NativeStorageRefExtensions](Native/NativeStorageRefExtensions.cs) — 往返回归、分析口径增量、中英文切换与素材/存储辅助。

## 本模块硬约束

- 共享源分层：展示解码与 Metal 渲染归 `PhotoViewer.Apple`，纯几何/命令表归 `PhotoViewer.Shared`，本壳只做 AppKit 宿主与事件接线。
- `MetalPhotoView.SetImage(image, generation)` 按代际区分切图与代理↔Full 热替换：代际变化走切图语义，同实例同代际只重绘。
- `NSIndexPath` 由 Foundation 规范化并按句柄复用：只作局部变量与调用参数，不 `Dispose`/`using`，不手工 retain 或跨回调保留。
- `MacInput.FromEvent` 按 `NSEventType` 只读取该事件类型的合法字段，读取无关字段会抛 `NSInternalInconsistencyException`。
- 相对路径按启动 PWD 解析；验收与临时输出绝不写入 `.app` 包内。
- 双版在 `bin/<standard|ai>/` 与 `obj/<standard|ai>/` 隔离，Bundle ID 为 `cc.xiaojh.PhotoViewer` / `.AI`；构建只改写 `obj/<edition>/` 下的 `Info.plist` 副本（完整发包与公证见 [DEV.md#macos](../DEV.md#macos)）。
- 设置窗口全进程复用同一 SwiftUI 实例，评分来源浮窗在每个主窗口复用唯一的 `NSPopover`/controller/content；关闭只收起，实例保留到窗口终结。

## 运行、验收与发布

- 构建、运行、双版发包与公证：[DEV.md#macos](../DEV.md#macos)
- 真实产品验收项目与未关闭项：[native-rebuild-phase-2-acceptance.md](../Plans/native-rebuild-phase-2-acceptance.md)
