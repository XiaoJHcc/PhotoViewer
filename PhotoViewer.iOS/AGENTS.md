# PhotoViewer.iOS — iOS / iPadOS 原生壳（B4）

## 定位与上游链接

- 职责：**B4 层** UIKit + Metal 原生壳，双版本由 `PhotoViewerEdition=standard|ai` 派生；向 B3 [PhotoViewer.Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md) 注册 17 槽平台能力（16 必需 + AI 版可选 CoreML 推理加速），启动完成执行 `VerifyAssemblyComplete` 自检并冻结。
- 后台分层与装配：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（APP-04/05） · [Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md)
- 看图链路：[architecture §5.7](../Design/architecture.md#57-ios-原生看图链路)
- 平台与规范：[platforms](../Design/platforms.md) · [shell](../Design/spec/shell.md) · [image](../Design/spec/image.md)
- 构建、运行与发布：[DEV.md · iOS / iPadOS](../DEV.md#ios--ipados)
- 上游手册：[PhotoViewer.Apple](../PhotoViewer.Apple/AGENTS.md) · [PhotoViewer.Shared](../PhotoViewer.Shared/AGENTS.md)

## 代码索引

### Native/：主屏与宿主

| 文件 | 职责 |
|---|---|
| [Main.cs](Main.cs) / [iOSNativeShell.cs](Native/iOSNativeShell.cs) | 入口读 `NSProcessInfo` 参数并注入数据根；`BootTrace` 与向 B3 `AppBootstrap` 注册平台能力、日志输出端、`iOSExternalOpenBridge` 外部打开登记、`VerifyAssemblyComplete` 装配自检与冻结、退出第 7 步释放日志输出端与验收参数。 |
| [iOSNativeAppDelegate.cs](Native/iOSNativeAppDelegate.cs) / [iOSSceneBridge.cs](Native/iOSSceneBridge.cs) | app delegate（openURL、scene 配置）；scene 恢复、URLContexts 投递与固定深色。 |
| [iOSNativeRootViewController.cs](Native/iOSNativeRootViewController.cs) / [Layout](Native/iOSNativeRootViewController.Layout.cs) / [Input](Native/iOSNativeRootViewController.Input.cs) / [Overlays](Native/iOSNativeRootViewController.Overlays.cs) | 主屏宿主（按职责 partial 拆分）：形态分区、探针布局、输入菜单与浮层协调。 |
| [iOSPhotoView.cs](Native/iOSPhotoView.cs) / [iOSNavigationIndicator.cs](Native/iOSNavigationIndicator.cs) | Metal 主图 + `UIScrollView` 缩放真源；无边框圆角导航图、原生同心圆角白框与紧凑形态。 |
| [iOSContextMenus.cs](Native/iOSContextMenus.cs) / [iOSAppCapabilities.cs](Native/iOSAppCapabilities.cs) / [iOSNativeEditionCheck.cs](Native/iOSNativeEditionCheck.cs) | 主图上下文菜单；edition 能力与版本入口验收。 |
| [iOSUiServices.cs](Native/iOSUiServices.cs) / [iOSColors.cs](Native/iOSColors.cs) / [iOSSymbols.cs](Native/iOSSymbols.cs) | 主线程调度、文件选择器与窗口展示；令牌转色与 SF Symbols。 |

### Native/：栏位与控件

| 文件 | 职责 |
|---|---|
| [iOSFilmstripView.cs](Native/iOSFilmstripView.cs) | 单轴布局、两档切片、350ms 缓出定位与 `ReloadData` 显示快照。 |
| [iOSThumbnailCard.cs](Native/iOSThumbnailCard.cs) / [iOSStatusToast.cs](Native/iOSStatusToast.cs) / [iOSFolderUnavailableBar.cs](Native/iOSFolderUnavailableBar.cs) | 大小卡片与星级/抖动角标；操作结果提示条；文件夹不可用条。 |
| [iOSFilterControl.cs](Native/iOSFilterControl.cs) / [iOSFilterMenu.cs](Native/iOSFilterMenu.cs) / [iOSMenuButton.cs](Native/iOSMenuButton.cs) | 宽形态筛选/更多玻璃胶囊；三组系统菜单就地更新与散场互斥。 |
| [iOSGlassButtonGroup.cs](Native/iOSGlassButtonGroup.cs) / [iOSPhoneCommandGroup.cs](Native/iOSPhoneCommandGroup.cs) | 系统玻璃按钮/容器与几何写入；手机可选命令组按命令复用。 |
| [iOSToolbarView.cs](Native/iOSToolbarView.cs) / [iOSExifBlock.cs](Native/iOSExifBlock.cs) | 控制栏三分组就地复用；EXIF 块令牌圆角、`Bare` 模式与直达详情。 |
| [iOSRatingControl.cs](Native/iOSRatingControl.cs) / [iOSRatingRow.cs](Native/iOSRatingRow.cs) / [iOSRatingCommands.cs](Native/iOSRatingCommands.cs) | 星级胶囊自判展开/紧凑；六格星排手势、触感、冲突三角与评分命令解析。 |
| [iOSRatingCluster.cs](Native/iOSRatingCluster.cs) / [iOSRatingPopup.cs](Native/iOSRatingPopup.cs) | 紧凑态星簇叠压与图标加数字呈现；弹窗来源条目、拦截层与写回。 |

### Native/：分析、相似与工具页

| 文件 | 职责 |
|---|---|
| [iOSAnalysisHost.cs](Native/iOSAnalysisHost.cs) / [iOSAnalysisPanel.cs](Native/iOSAnalysisPanel.cs) | 分析宿主上报；面板瓦片顺序、几何、外边界与准星。 |
| [iOSDetailPreview.cs](Native/iOSDetailPreview.cs) / [iOSDiagnosticTile.cs](Native/iOSDiagnosticTile.cs) | 细节预览活动目标；诊断瓦片外观、命中与叠加。 |
| [iOSShakeFieldView.cs](Native/iOSShakeFieldView.cs) / [iOSSimilarityPanel.cs](Native/iOSSimilarityPanel.cs) | 抖动矢量场；相似面板复用胶片布局与共享 VM。 |
| [iOSToolsPresenter.cs](Native/iOSToolsPresenter.cs) / [iOSExifDetailView.cs](Native/iOSExifDetailView.cs) / [iOSDinoDiagnosticView.cs](Native/iOSDinoDiagnosticView.cs) | 工具页 sheet 导航；EXIF 详情分组/格式切换；诊断页瓦片。 |
| [iOSNativeSettingsCheck.cs](Native/iOSNativeSettingsCheck.cs) / [iOSNativeTapProbe.cs](Native/iOSNativeTapProbe.cs) / [iOSStorageRefExtensions.cs](Native/iOSStorageRefExtensions.cs) | 设置与控件验收注入；窗口命中探针；验收取本地真实路径。 |

### Core/：平台能力门面

| 文件 | 职责 |
|---|---|
| [BootTrace.cs](Core/BootTrace.cs) / [iOSExternalOpenBridge.cs](Core/iOSExternalOpenBridge.cs) | 启动里程碑与异常取证；外部打开在作用域内解析并投递 `OpenRequestChannel`。 |
| [iOSStorageAccessSessionFactory.cs](Core/iOSStorageAccessSessionFactory.cs) / [iOSStorageAccessSession.cs](Core/iOSStorageAccessSession.cs) | 打开会话租约、沙盒边界与原 URL 成对 Start/Stop。 |
| [iOSScopedStorageRefs.cs](Core/iOSScopedStorageRefs.cs) / [iOSSecurityScope.cs](Core/iOSSecurityScope.cs) / [iOSNonControlTapDelegate.cs](Core/iOSNonControlTapDelegate.cs) | 外部项引用与拼写固化；作用域探测；空白点按不吞控件触摸。 |
| [iOSViewControllerLocator.cs](Core/iOSViewControllerLocator.cs) / [iOSHeifDecoder.cs](Core/iOSHeifDecoder.cs) / [iOSRawDecoder.cs](Core/iOSRawDecoder.cs) | 顶部控制器定位；HEIF 内嵌小图优先解码；RAW 兜底。 |
| [iOSPerformanceBudget.cs](Core/iOSPerformanceBudget.cs) / [iOSMemoryBudgetProvider.cs](Core/iOSMemoryBudgetProvider.cs) | jetsam 内存预算与缓存容量推导；系统内存口径。 |
| [iOSPresentationEncodingPolicy.cs](Core/iOSPresentationEncodingPolicy.cs) / [iOSNativeSettingsPresenter.cs](Core/iOSNativeSettingsPresenter.cs) | 代理 F16 / Full 8 位 P3 协商；设置半屏浮窗与原生分组页。 |
| [iOSSheetScrollGuard.cs](Core/iOSSheetScrollGuard.cs) | 未到顶下拉不误关。 |
| [iOSInputCapabilities.cs](Core/iOSInputCapabilities.cs) / [iOSHotkeyRecorder.cs](Core/iOSHotkeyRecorder.cs) / [iOSHotkeyBindingButtons.cs](Core/iOSHotkeyBindingButtons.cs) | 外设连接判定；快捷键录制状态机；行尾主/次绑定按钮。 |
| [iOSHotkeyCaptureView.cs](Core/iOSHotkeyCaptureView.cs) | 录制捕获层：吞触摸、提交后留层到抬起、Esc 取消。 |
| [iOSShareService.cs](Core/iOSShareService.cs) | 移动端分享执行服务（MENU-09@ios）：原文件直传/缓存复制或后台全分辨率导出 sRGB JPEG，唤起原生 `UIActivityViewController`。 |

### 验收与探针

| 钩子族 | 覆盖 |
|---|---|
| [photo](Native/iOSNativePhotoCheck.cs) / [gesture](Native/iOSNativeGestureCheck.cs) / [layout](Native/iOSNativeLayoutCheck.cs) / [form](Native/iOSNativeFormCheck.cs) | 展示与滚动锚点、分区布局、手机槽位与安全区。 |
| [rating](Native/iOSNativeRatingControlCheck.cs) / [input](Native/iOSNativeInputCheck.cs) / [filter](Native/iOSFilterMenuCheck.cs) | 星级控件与弹窗、键盘/滚轮/拖入、作用域存储与原子新建、筛选菜单写回。 |
| [analysis](Native/iOSNativeAnalysisCheck.cs) / [similarity](Native/iOSNativeSimilarityCheck.cs) / [tools](Native/iOSNativeToolsCheck.cs) / [sheet](Native/iOSNativeSheetShotCheck.cs) | 分析栏、相似面板、工具页与 sheet 截图检查点。 |
| [faults](Native/iOSNativeFaultCheck.cs) / [batch](Native/iOSNativeBatchCheck.cs) / [dino](Native/iOSDinoCheck.cs) | 失败路径、AI 批量吞吐与 DINO 推理。 |

### 工程与清单

| 文件 | 职责 |
|---|---|
| [Info.plist](Info.plist) / [Entitlements.plist](Entitlements.plist) / [PrivacyInfo.xcprivacy](PrivacyInfo.xcprivacy) | 源模板身份/Scene 生命周期/深色/方向；`increased-memory-limit`；隐私清单原因码。 |
| [Linker.xml](Linker.xml) / [PhotoViewer.iOS.csproj](PhotoViewer.iOS.csproj) / [edition-identity.sh](edition-identity.sh) | 保留反射程序集；edition 校验、共享源链接、Info.plist 与 ONNX 切片。 |
| [publish.sh](publish.sh) / [publish-testflight.sh](publish-testflight.sh) / [sample](ExportOptions.AppStore.Local.sample.plist) | 完整 `dotnet publish` 验包；TestFlight 归档；描述文件映射样例。 |
| [validate-testflight-archive.sh](validate-testflight-archive.sh) / [check-testflight-device.sh](check-testflight-device.sh) / [form-check-shots.sh](form-check-shots.sh) | 归档身份核对；设备身份/冷启动巡检；截图。 |

## 本模块硬约束

- `UIScrollView` 是缩放/平移唯一真源；视口只在 `DidZoom`/`Scrolled` 反算。
- 缩放内容视图只在 `zoomScale=1` 时写尺寸；不对带缩放变换的视图写 `Frame`。
- 程序化缩放由 `CADisplayLink` 按 `motion.image.zoom.duration` 逐帧非动画写入 `SetZoomScale` + `ContentInset` + `ContentOffset` 并绘制 Metal（避免 `ZoomToRect(..., animated: true)` 只动画透明内容图层而不驱动 Metal）；代理↔Full 只 `ApplyTexture`，增强/换档不重排滚动。
- 切图与布局/旋转走 `BeginImageChange`/`ApplyImage`：保持同一图像点与相对缩放；`SetFitInsets` 变化同路径。
- `StartSession` 前先上报有效视口（零尺寸守卫）；布局前文件变化只更新当前文件。
- `NSIndexPath` 只作局部变量与参数：不 `Dispose`、不手工 retain、不做全局缓存。
- 设置刷新只按 `PresentationChanged(SettingsChangeImpact)` 影响位合并，不按 `PropertyChanged` 全量重建。
- 编码协商：代理 RGBA16F、Full 8 位 Display P3、压力 ≥ Warning 时代理降 8 位；准入按每像素字节。
- RAW 主图走 `ApplePresentationDecoder` 的 `CIRawFilter`；失败才回退 ImageIO 内嵌预览（`Width == SourceWidth` 停在预览档）。
- AI 版 ONNX 静态切片由 `_PvExpandOnnxRuntimeNativeReference` 提前 `ForceLoad`；Release 保持 `MtouchNoSymbolStrip=true` 与内存上限签名。
- `PrivacyInfo.xcprivacy` 原因码随 required-reason API 同步；启动参数只读 `NSProcessInfo.ProcessInfo.Arguments`。
- 硬件键盘取 `UIKey.KeyCode` 经 `AppleInputMapping` 映射；可重复命令按固定节奏（350ms / 60ms）重复。

## 运行、验收与发布

- 构建、模拟器/真机运行、edition 发布与 TestFlight 见 [DEV.md · iOS / iPadOS](../DEV.md#ios--ipados)。
- 验收钩子、素材与阶段清单见 [Plans/native-rebuild-phase-ipad.md](../Plans/native-rebuild-phase-ipad.md)。
