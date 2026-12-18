# PhotoViewer.Windows — WinUI 3 原生壳（B4）

## 定位与上游链接

Windows 头工程属 **B4 层**原生壳，用 WinUI 3、D3D11 与 DXGI 构建原生界面，并向 B3 [PhotoViewer.Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md) 注册 17 槽平台能力（16 必需 + AI 版可选 DirectML 推理加速），启动完成执行 `VerifyAssemblyComplete` 自检并冻结平台注册槽。

- 后台分层与装配：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（APP-04/05） · [Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md)
- 架构：[architecture.md §5.8](../Design/architecture.md#58-windows-原生看图链路)
- 设计规则与状态：[platforms.md](../Design/platforms.md) · [Design/README.md](../Design/README.md)
- 运行、验收与发布：[DEV.md § Windows](../DEV.md#windows)
- 上游模块：[PhotoViewer.Heif/AGENTS.md](../PhotoViewer.Heif/AGENTS.md) · [PhotoViewer.Shared/AGENTS.md](../PhotoViewer.Shared/AGENTS.md)

## 代码索引

### Native/ — 启动与窗口
| 文件 | 职责 |
|---|---|
| [Program.cs](Program.cs)、[App.xaml](App.xaml)、[App.xaml.cs](App.xaml.cs)、[WindowsNativeApplication.cs](Native/WindowsNativeApplication.cs) | 入口、资源引导、调度器、应用数据根（`%LOCALAPPDATA%\PhotoViewer` / `PhotoViewer AI`）、向 B3 `AppBootstrap` 注册平台能力、外部打开与单实例桥接登记、`VerifyAssemblyComplete` 装配自检与冻结，以及退出第 7 步释放日志输出端。 |
| [WindowsDebugLogProvider.cs](Native/WindowsDebugLogProvider.cs) | 平台日志输出端：单一路径写 `Trace`（默认侦听器转调试器输出，Release 同样有效），与数据根私有滚动日志文件一起构成 `Core.Diagnostics` 的输出端。 |
| [WindowsMainWindow.cs](Native/WindowsMainWindow.cs)、[Layout](Native/WindowsMainWindow.Layout.cs)、[TitleBar](Native/WindowsMainWindow.TitleBar.cs)、[Menus](Native/WindowsMainWindow.Menus.cs)、[Input](Native/WindowsMainWindow.Input.cs)、[Color](Native/WindowsMainWindow.Color.cs) | 主窗口外壳（按职责 partial 拆分）：分区落位、标题栏、菜单、输入与显示器色彩接线。 |
| [WindowsTitleBar.cs](Native/WindowsTitleBar.cs)、[WindowsTitleBarBackdrop.cs](Native/WindowsTitleBarBackdrop.cs) | 桌面标题栏、caption 拖动区与标题栏材质。 |
| [WindowsLayout.cs](Native/WindowsLayout.cs)、[WindowsWindowMetrics.cs](Native/WindowsWindowMetrics.cs)、[WindowsWorkArea.cs](Native/WindowsWorkArea.cs) | 设计令牌 ARGB→Color 助手、设置窗口私有尺寸与显示器工作区换算。 |
| [WindowsWindowChrome.cs](Native/WindowsWindowChrome.cs)、[WindowsUiServices.cs](Native/WindowsUiServices.cs)、[WindowsImageAdapter.cs](Native/WindowsImageAdapter.cs) | 独立窗口外壳、调度/选择器门面与 XAML 位图适配。 |

### Native/ — 布局与控件
| 文件 | 职责 |
|---|---|
| [WindowsFilterBar.cs](Native/WindowsFilterBar.cs)、[WindowsFilmstripView.cs](Native/WindowsFilmstripView.cs)、[WindowsThumbnailCard.cs](Native/WindowsThumbnailCard.cs)、[WindowsControlBar.cs](Native/WindowsControlBar.cs)、[WindowsControlStyles.cs](Native/WindowsControlStyles.cs) | 筛选、胶片栏、卡片、控制栏与自绘控件状态。 |
| [WindowsAnalysisPanel.cs](Native/WindowsAnalysisPanel.cs)、[WindowsAnalysisTilePanel.cs](Native/WindowsAnalysisTilePanel.cs)、[WindowsSimilarityPanel.cs](Native/WindowsSimilarityPanel.cs) | 分析栏、等边瓦片布局与相似面板。 |
| [WindowsDiagnosticTile.cs](Native/WindowsDiagnosticTile.cs)、[WindowsDiagnosticBitmap.cs](Native/WindowsDiagnosticBitmap.cs)、[WindowsShakeFieldView.cs](Native/WindowsShakeFieldView.cs) | 诊断瓦片、诊断位图与抖动场。 |
| [WindowsRatingSourcesFlyout.cs](Native/WindowsRatingSourcesFlyout.cs)、[WindowsNavigator.cs](Native/WindowsNavigator.cs) | 评分来源浮窗与导航图。 |
| [WindowsIcons.cs](Native/WindowsIcons.cs)、[WindowsIconMetrics.cs](Native/WindowsIconMetrics.cs) | 图标入口与图标槽墨迹测量。 |

### Native/ — 设置、工具与输入
| 文件 | 职责 |
|---|---|
| [WindowsSettingsWindow.cs](Native/WindowsSettingsWindow.cs)、[WindowsSettingsPages*.cs](Native/WindowsSettingsPages.cs)、[WindowsSettingsCard.cs](Native/WindowsSettingsCard.cs)、[WindowsSettingsList.cs](Native/WindowsSettingsList.cs)、[WindowsHotkeyRecorder.cs](Native/WindowsHotkeyRecorder.cs)、[WindowsNativeSettingsPresenter.cs](Native/WindowsNativeSettingsPresenter.cs) | 设置窗口、分页、卡片、可排序列表与快捷键录制。 |
| [WindowsToolsWindow.cs](Native/WindowsToolsWindow.cs)、[WindowsExifToolPage.cs](Native/WindowsExifToolPage.cs)、[WindowsDinoToolPage.cs](Native/WindowsDinoToolPage.cs)、[WindowsNativeToolsPresenter.cs](Native/WindowsNativeToolsPresenter.cs) | 工具窗口与 EXIF/诊断页。 |
| [WindowsInput.cs](Native/WindowsInput.cs)、[WindowsKeyDispatch.cs](Native/WindowsKeyDispatch.cs)、[WindowsOpenPaths.cs](Native/WindowsOpenPaths.cs)、[WindowsSingleInstance.cs](Native/WindowsSingleInstance.cs) | 输入映射、命令分发、外部打开与单实例转发。 |
| [WindowsNativePreferences.cs](Native/WindowsNativePreferences.cs)、[WindowsProductInfo.cs](Native/WindowsProductInfo.cs)、[WindowsPresentationSignal.cs](Native/WindowsPresentationSignal.cs)、[WindowsStressSetup.cs](Native/WindowsStressSetup.cs) | 界面偏好、产品身份、呈现信号与压测设置。 |

### Native/ — 渲染与显示
| 文件 | 职责 |
|---|---|
| [WindowsPhotoView.cs](Native/WindowsPhotoView.cs)、[WindowsPhotoView.Color.cs](Native/WindowsPhotoView.Color.cs)、[WindowsPhotoView.TitleBarSource.cs](Native/WindowsPhotoView.TitleBarSource.cs) | 照片表面、交换链亚克力区段与标题栏取样。 |
| [WindowsDisplayColor.cs](Native/WindowsDisplayColor.cs)、[WindowsDisplayTransform.cs](Native/WindowsDisplayTransform.cs)、[WindowsDisplayTransform.Matrix.cs](Native/WindowsDisplayTransform.Matrix.cs) | 显示器色彩探测与宽域转换。 |

### Core/ — 解码、编码与内存
| 文件 | 职责 |
|---|---|
| [WindowsPresentationDecoder.cs](Core/WindowsPresentationDecoder.cs)、[WindowsPresentationEncodingPolicy.cs](Core/WindowsPresentationEncodingPolicy.cs)、[WindowsGpuColor.cs](Core/WindowsGpuColor.cs)、[WindowsHardwareHevcDecoder.cs](Core/WindowsHardwareHevcDecoder.cs)、[LibHeifDecoder.cs](Core/LibHeifDecoder.cs) | 展示解码入口、8 位优先编码策略、D3D11 GPU 色彩线性化契约、常驻 D3D11VA HEIF 硬解池与 libheif 回落。 |
| [WindowsRawDecoder.cs](Core/WindowsRawDecoder.cs)、[WindowsRawDecoderAdapter.cs](Core/WindowsRawDecoderAdapter.cs)、[WindowsRawSourceCache.cs](Core/WindowsRawSourceCache.cs) | WIC RAW 解码、`IRawDecoder` 适配器（WIC 不可用/失败时退回整幅内嵌 JPEG、`OutputPreRotated = false` 与代理长边缩放）与开发源缓存。 |
| [WindowsMemoryBudgetProvider.cs](Core/WindowsMemoryBudgetProvider.cs)、[WindowsPerformanceBudget.cs](Core/WindowsPerformanceBudget.cs) | 内存预算与性能默认值。 |
| [WindowsStorageProfileProbe.cs](Core/WindowsStorageProfileProbe.cs) | 本地卷画像：UNC/映射网络盘、可移动盘与 USB 总线外置盘分类，启动期注入共享探测。 |

### 验收、探针与工程文件
| 文件 | 职责 |
|---|---|
| [WindowsNativeAcceptance.cs](Native/WindowsNativeAcceptance.cs)、[WindowsAcceptanceFixtures.cs](Native/WindowsAcceptanceFixtures.cs)、[WindowsShellLayoutAcceptance.cs](Native/WindowsShellLayoutAcceptance.cs)、[WindowsColorAcceptance.cs](Native/WindowsColorAcceptance.cs) | 入口、素材登记与外壳/色彩验收。 |
| [WindowsIconAcceptance.cs](Native/WindowsIconAcceptance.cs)、[WindowsRatingAcceptance.cs](Native/WindowsRatingAcceptance.cs)、[WindowsUploadAcceptance.cs](Native/WindowsUploadAcceptance.cs)、[WindowsSettingsAcceptance.cs](Native/WindowsSettingsAcceptance.cs)、[WindowsToolsAcceptance.cs](Native/WindowsToolsAcceptance.cs) | 图标、评分浮窗、上传、设置与工具验收。 |
| [WindowsEditionAcceptance.cs](Native/WindowsEditionAcceptance.cs)、[WindowsDeploymentAcceptance.cs](Native/WindowsDeploymentAcceptance.cs)、[WindowsRawReuseAcceptance.cs](Native/WindowsRawReuseAcceptance.cs)、[NativeStartupLog.cs](Native/NativeStartupLog.cs) | 分版、部署、RAW 复用与启动诊断。 |
| [WindowsPerfProbe.cs](Native/WindowsPerfProbe.cs)、[WindowsRawProbe.cs](Native/WindowsRawProbe.cs)、[WindowsUploadStats.cs](Native/WindowsUploadStats.cs)、[WindowsHeifThumbProbe.cs](Native/WindowsHeifThumbProbe.cs) | 分段性能、RAW、上传与 HEIF 缩略图探针。 |
| [PhotoViewer.Windows.csproj](PhotoViewer.Windows.csproj)、[AppxManifest.template.xml](Msix/AppxManifest.template.xml)、[PortableSingleFile.targets](PortableSingleFile.targets)、[app.manifest](app.manifest)、[publish-win-x64-singlefile.ps1](publish-win-x64-singlefile.ps1)、[build-native-windows-hevc.ps1](build-native-windows-hevc.ps1) | 工程、清单模板、单文件发布与原生库构建。 |

## 本模块硬约束

- 根 `App.xaml` 只合并 `XamlControlsResources` 来引导 Fluent 模板；`Application.Resources` 在 `InitializeComponent()` 之后访问。
- 主图只有一条挂在 `SwapChainPanel` 上的合成交换链；平台提供单张可渲染缓冲，渲染路径按单缓冲设计。
- 切图与热替换按 `PhotoLoadSession.Generation` 区分，代际变化走 `BeginImageChange`/`ApplyImage`。
- 主图纹理按 `DecodedImage` 实例弱引用复用；大图 staging 由后台写，D3D/COM 调用只在 UI 线程。
- 设置变化只消费 `SettingsViewModel.PresentationChanged` 的 `SettingsChangeImpact` 位，按影响位刷新。
- 几何、尺寸与颜色取 `PhotoViewer.Shared` 和 `DesignTokens`，壳内不复制设计规则。
- 分析栏实现 `ViewModels/Analysis` 的 `IAnalysisHost` 并消费共享 `AnalysisPresenter`，诊断页分别用 DINO/CV 诊断呈现器。
- HEIF 色彩、位深与方向口径归 `PhotoViewer.Heif`；Windows 头只注入原生库与并发参数。
- 构建、restore 与运行显式传 `PhotoViewerEdition=standard|ai`，RID 固定 `win-x64`，两版身份与私有状态隔离。
- 设置用 `NativeSettingsSession` 工作副本一次提交；`FileSettingsStore` 原子替换，`SettingsRepository` 是唯一写者。

## 延伸文档

- [winui-notes.md](winui-notes.md)：WinUI 3 框架踩坑与工程笔记（窗口、控件、渲染、菜单、打包）。
- [DEV.md § Windows](../DEV.md#windows)：运行、验收参数与发布流程。
