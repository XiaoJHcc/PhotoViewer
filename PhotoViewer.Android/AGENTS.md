# PhotoViewer.Android — Android 原生壳（B4）

## 定位与上游链接

Android 原生壳属 **B4 层**原生宿主：`TextureView` + EGL14/GLES 主图、Material 3 主屏与半屏设置、SAF 存储、键鼠与窗口内玻璃弹层；`PhotoViewerEdition=standard|ai` 派生两个独立 ApplicationId，并向 B3 [PhotoViewer.Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md) 注册 17 槽平台能力（16 必需 + AI 版可选 NNAPI 推理加速），启动完成执行 `VerifyAssemblyComplete` 自检并冻结。

- 后台分层与装配：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md) · [07-settings-app.md](../Design/backend/07-settings-app.md)（APP-04/05） · [Bootstrap](../PhotoViewer/Bootstrap/AGENTS.md)
- 架构 §5.9 与后台生命周期：[architecture.md](../Design/architecture.md#59-android-原生壳)
- 平台与材质参数：[platforms.md](../Design/platforms.md)
- 构建/发布/验收：[DEV.md#android](../DEV.md#android)
- 共享几何与命令：[PhotoViewer.Shared/AGENTS.md](../PhotoViewer.Shared/AGENTS.md)
- HEIF 解码：[PhotoViewer.Heif/AGENTS.md](../PhotoViewer.Heif/AGENTS.md)
- Backdrop：[PhotoViewer.Android.Backdrop/AGENTS.md](../PhotoViewer.Android.Backdrop/AGENTS.md)

## 代码索引

文件列用短名，链接均指向真实文件。

### 启动与主屏宿主

| 文件 | 职责 |
|---|---|
| [App](AndroidApp.cs) · [BootstrapActivity](AndroidBootstrapActivity.cs) · [NativeActivity](AndroidNativeActivity.cs) | 进程入口、唯一 launcher 与壳 Activity。 |
| [SystemBars](AndroidSystemBars.cs) | 横屏隐系统栏与手势条，竖屏恢复。 |
| [NativeShell](Native/AndroidNativeShell.cs) | 应用数据根（沙盒 `files/PhotoViewer`，验收独立覆盖根）、向 B3 `AppBootstrap` 注册平台能力、日志输出端、外部打开桥接登记、`VerifyAssemblyComplete` 装配自检与冻结及缓存预算收口。进程级装配（数据根/日志门面/平台门面/请求通道）只做一次；Activity 重建只重绑文件选择器并重建视图，端口一律复用已登记实例（等值注册幂等）；日志门面由 OS 随进程回收，不在 Activity 销毁时关闭。 |
| [AndroidLogProvider.cs](Core/AndroidLogProvider.cs) | 平台日志输出端：按级别写 Logcat，与数据根私有滚动日志文件一起构成 `Core.Diagnostics` 的输出端。 |
| [NativeRootView](Native/AndroidNativeRootView.cs) · [Layout](Native/AndroidNativeRootView.Layout.cs) · [Menus](Native/AndroidNativeRootView.Menus.cs) · [Input](Native/AndroidNativeRootView.Input.cs) | 主屏根视图：形态落位与覆盖层、菜单/弹层协调、按键与材质失效订阅。 |
| [MainScreenLayout](Native/AndroidMainScreenLayout.cs) · [ScreenForm](Native/AndroidScreenForm.cs) | Insets/安全区派生与形态判定输入。 |
| [GlassButton](Native/AndroidGlassButton.cs) · [RatingControl](Native/AndroidRatingControl.cs) · [ExifBlock](Native/AndroidExifBlock.cs) | 手机栏底（`AndroidBarScrim`）与玻璃按钮/合体、星级控件、EXIF 锚点。 |
| [ShellPreferences](Native/AndroidShellPreferences.cs) · [AppCapabilities](Native/AndroidAppCapabilities.cs) | 栏位显隐偏好与 edition 能力常量。 |
| [MaterialTone](Native/AndroidMaterialTone.cs) · [UploadStats](Native/AndroidUploadStats.cs) · [ProcessMemory](Native/AndroidProcessMemory.cs) | 栏底单 pass 色彩矩阵、交互玻璃 AGSL 色调辅助与上传/内存读数。 |
| [PhotoViewer.Android.csproj](PhotoViewer.Android.csproj) · [AndroidManifest.xml](Properties/AndroidManifest.xml) | edition 校验、资产映射与清单。 |

### Native/ 控件、材质、设置与工具

| 文件 | 职责 |
|---|---|
| [PhotoView](Native/AndroidPhotoView.cs) · [PhotoRenderer](Native/AndroidPhotoRenderer.cs) · [PhotoView.Presentation](Native/AndroidPhotoView.Presentation.cs) | 单 `TextureView` + EGL14 主图、纹理缓存与租约。 |
| [PhotoMaterial](Native/AndroidPhotoMaterial.cs) | 照片层取样与栏底/EXIF 材质配方。 |
| [GlassControlLayer](Native/AndroidGlassControlLayer.cs) · [GlassControlMaterial](Native/AndroidGlassControlMaterial.cs) · [GlassMenu](Native/AndroidGlassMenu.cs) | 玻璃控件层/材质与菜单行排版。 |
| [GlassPopupLayer](Native/AndroidGlassPopupLayer.cs) · [GlassPopupMaterial](Native/AndroidGlassPopupMaterial.cs) · [RatingPopup](Native/AndroidRatingPopup.cs) | 窗口内弹层、屏幕层取样与星级弹窗。 |
| [FilterBar](Native/AndroidFilterBar.cs) · [FilmstripView](Native/AndroidFilmstripView.cs) · [ThumbnailCard](Native/AndroidThumbnailCard.cs) · [BitmapConverter](Native/AndroidBitmapConverter.cs) | 筛选入口、胶片栏、两档卡片与位图转换。 |
| [ControlBar](Native/AndroidControlBar.cs) · [ControlBarScrollHost](Native/AndroidControlBarScrollHost.cs) | 控制栏分组几何与滚动宿主。 |
| [AnalysisPanel](Native/AndroidAnalysisPanel.cs) · [SimilarityPanel](Native/AndroidSimilarityPanel.cs) | 分析栏细节/瓦片与相似面板。 |
| [NavigationOverlay](Native/AndroidNavigationOverlay.cs) · [NavigationDecoder](Native/AndroidNavigationDecoder.cs) | 缩放指示器与展示产物抽样缩略图。 |
| [NativeSettingsPresenter](Native/AndroidNativeSettingsPresenter.cs) · [SettingsReorderList](Native/AndroidSettingsReorderList.cs) | 设置 BottomSheet 与勾选排序表。 |
| [SheetScrollView](Native/AndroidSheetScrollView.cs) · [ToolsPresenter](Native/AndroidToolsPresenter.cs) | 半屏可见高度同步与工具页导航。 |
| [GlyphDrawable](Native/AndroidGlyphDrawable.cs) · [Icons](Native/AndroidIcons.cs) · [UiTheme](Native/AndroidUiTheme.cs) | 字形绘制（`AndroidGlyphDrawable` / `AndroidGlyphView` / `AndroidCommandIconView`）、图标分流与主题令牌。 |
| [InputMapping](Native/AndroidInputMapping.cs) · [InputDevices](Native/AndroidInputDevices.cs) | 键码映射与外设录制能力。 |

### Core/ 解码、SAF、预算与门面

| 文件 | 职责 |
|---|---|
| [PresentationDecoder](Core/AndroidPresentationDecoder.cs) · [RawDecoder](Core/AndroidRawDecoder.cs) · [RawDecoderAdapter](Core/AndroidRawDecoderAdapter.cs) · [RawReadLease](Core/AndroidRawReadLease.cs) · [BitmapPixels](Core/AndroidBitmapPixels.cs) | 展示/RAW 解码、`IRawDecoder` 适配器（LibRaw 全分辨率/代理开发、`OutputPreRotated = false`）、同次加载 RAW 文件字节共享租约、代理缩放与色域协商。 |
| [LibHeifDecoder](Core/AndroidLibHeifDecoder.cs) · [HeifDecoder](Core/AndroidHeifDecoder.cs) · [HardwareHevcDecoder](Core/AndroidHardwareHevcDecoder.cs) · [HeifJpegThumbnailExtractor](Core/HeifJpegThumbnailExtractor.cs) | HEIF 缩略图/兜底链、SoC VPU `MediaCodec` 4:2:0 8/10 位 HEVC 硬件瓦片解码池（失败回落 CPU）与内嵌 JPEG。 |
| [StorageRefs](Core/AndroidStorageRefs.cs) · [RandomAccessSession](Core/AndroidRandomAccessSession.cs) · [FilePicker](Core/AndroidFilePicker.cs) | SAF 身份、属性新鲜度、随机访问与选择器。 |
| [StorageProfileProbe](Core/AndroidStorageProfileProbe.cs) | 本地路径与 SAF 文档的卷画像：私有/主存储、外置 SD/USB、第三方网络 Provider 分类，打开时固定并由子项继承。 |
| [StorageAccessSessionFactory](Core/AndroidStorageAccessSessionFactory.cs) · [StorageAccessManager](Core/AndroidStorageAccessManager.cs) | 访问准入与持久授权补取。 |
| [UiDispatcher](Core/AndroidUiDispatcher.cs) · [AppResourceProvider](Core/AndroidAppResourceProvider.cs) · [NativeWindowPresenter](Core/AndroidNativeWindowPresenter.cs) | 线程调度、资产解析与窗口展示门面。 |
| [PresentationEncodingPolicy](Core/AndroidPresentationEncodingPolicy.cs) · [DisplayCapabilities](Core/AndroidDisplayCapabilities.cs) | 编码协商与设备色域能力。 |
| [SettingsStorage](Core/AndroidSettingsStorage.cs) | schemaVersion 2 JSON 存储与损坏备份。 |
| [PerformanceBudget](Core/AndroidPerformanceBudget.cs) · [MemoryBudgetProvider](Core/AndroidMemoryBudgetProvider.cs) · [ShareService](Core/AndroidShareService.cs) · [DebugTestDocumentsProvider](Core/DebugTestDocumentsProvider.cs) | 预算/footprint、移动端分享执行服务（MENU-09@android：后台准备原文件缓存或导出 sRGB JPEG 并经 `FileProvider` 唤起 `ACTION_SEND`）与验收 Provider。 |

### 验收、脚本与关键资源

| 文件 | 职责 |
|---|---|
| [AndroidNativeChecks](Native/AndroidNativeChecks.cs) · [AndroidNativeChecks.Harness](Native/AndroidNativeChecks.Harness.cs) | `pv-check` 入口、模式调度与夹具工具。 |
| `Native/AndroidNativeChecks.*.cs` | 模式分文件：Background/Color/Edition/Faults/Filter/Form/Input/Layout/Rating/RawRead/Storage/Zoom 与 `Glass.*` 等。 |
| [PerfProbe](Native/AndroidPerfProbe.cs) | 分段计时与内存读数探针。 |
| [build-native-android-raw.sh](build-native-android-raw.sh) · [build-native-android-hevc.sh](build-native-android-hevc.sh) · [build-native-android-libheif.ps1](build-native-android-libheif.ps1) | 原生库交叉编译；产物入库，缺库时回退。 |
| [pvraw.cpp](NativeSrc/pvraw/pvraw.cpp) | LibRaw 薄 C ABI，编译为 `libpvraw.so`。 |
| [publish-android-apk.sh](publish-android-apk.sh) · [setup-android-signing.sh](setup-android-signing.sh) | POSIX 发布与签名配置。 |
| [publish-android-apk.ps1](publish-android-apk.ps1) · [setup-android-signing.ps1](setup-android-signing.ps1) | Windows 发布与签名配置。 |
| [styles.xml](Resources/values/styles.xml) · [attrs.xml](Resources/values/attrs.xml) · [pv_glass_state_layer.xml](Resources/color/pv_glass_state_layer.xml) | 深色主题与玻璃状态层。 |

## 本模块硬约束与工程坑

- 唯一 launcher 是 [BootstrapActivity](AndroidBootstrapActivity.cs)；目标 Activity 不声明 launcher/filter，只接收转发的 Intent。
- edition 以 `PhotoViewerEdition` 为唯一开关，禁止单独覆盖 `PhotoViewerEnableDino` 或手改 ApplicationId；边界见 [DEV.md#android](../DEV.md#android) 与 [editions.md](../Design/spec/editions.md)。
- 单 `TextureView` 宿主，取样层级为照片层 → 场景层 → 屏幕层；能力分级 33+ 完整 / 31–32 无折射高光 / 24–30 仅色层，产品路径不截屏、不用 `PixelCopy`（SHELL-12@android）。
- SAF 文档身份 `android-document:<authority>:<documentId>`；零行查询不等于空目录，须回查目录投影分清 `ObjectGone` 与真空目录；属性与随机访问每次重查投影，`READ_EXTERNAL_STORAGE` 仅 API ≤32。
- 解码出口：RAW 走 `AndroidRawDecoder`（LibRaw 全分辨率），`IQuickPreviewDecoder` 顶替空窗；HEIF 先 `FastHeifDecoder`，失败落共享 libheif 出口，不经系统 `BitmapFactory`。
- `IMenu.Add` 的 itemId 恒为 0，菜单项须显式唯一 id 并共用单一点击处理。
- 主行数字 `Keycode.Num0–Num9` 须显式映射 `D0–D9`，`Num3` 不能靠枚举名解析成 `D3`。
- `TextureView` 尺寸切换先交一帧旧缓冲：`OnSizeChanged` 保留 `CenterUV`、同步 `SurfaceTexture` 尺寸并补帧。
- `ApplyFilter` 须把被同名合并隐藏的 `CurrentFile` 映射回组代表，否则星级错位。
- 无衬底 EXIF 纵排按固有块高排项目、再按可见高度裁外框；手机竖屏 EXIF 完整复用栏底材质，宽形态横排取块底色。
- `AndroidAsset` 落在 `assets/…`，共享逻辑标识 `models/…` 由 `AndroidAppResourceProvider` 映射到 `assets/Models/…`；打包前 `_PvRemoveLinuxOnnxFromApk` 移除 `runtimes/linux-arm64/native/*.so`，只留 AAR 的 `libonnxruntime.so`。

## 构建、验收与压测

- 构建、发布、签名、模拟器与 `pv-check`/`pv-stress`/`pv-perf-probe` 参数统一见 [DEV.md#android](../DEV.md#android)。
- 验收入口与未覆盖边界见 [Plans/native-rebuild-phase-android.md](../Plans/native-rebuild-phase-android.md)。
