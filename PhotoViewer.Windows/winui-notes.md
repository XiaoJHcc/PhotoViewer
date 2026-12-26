# WinUI 3 工程笔记

Windows 壳长期有效的 WinUI 3 框架事实与工程陷阱。设计规则与设计 ID 见 [platforms.md](../Design/platforms.md)，产品链路见 [architecture.md](../Design/architecture.md#58-windows-原生看图链路)。

## 窗口与标题栏

- `ExtendsContentIntoTitleBar` 保持 `false`；普通窗口 `OverlappedPresenter` 用 `SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false)` 保留系统边框、缩放边缘与圆角；全屏切到 `AppWindowPresenterKind.FullScreen`（复用原 `OverlappedPresenter` 实例，切态前后以 `DWMWA_TRANSITIONS_FORCEDISABLED` 抑制系统缩放动画，全屏态最小化与单实例前置用 `ShowWindow`）。
- 标题栏（SHELL-02）默认浮在内容之上；行布局筛选组与窗口按钮相交时，`LayoutShell` 从安全区顶边让出 `shell.titlebar.height`，标题栏转为文件栏上方的全宽常驻栏。
- caption 拖动区用 `SetRegionRects(NonClientRegionKind.Caption, …)` 按物理像素登记，随标题栏可见性与布局更新；普通窗口标题栏显示时按布局登记 caption 拖动区，行布局挖空筛选控件；全屏态（含悬停标题栏显示时）与标题栏隐藏时登记零面积矩形，清空区域会让 WinAppSDK 退回默认的整幅 caption 带。全屏悬停标题栏在覆盖层内用两段透明拦截段接住点击、双击、右键与滚轮，行布局文件栏可见时让出筛选控件；标题栏收起后两段一并收起，顶边重新穿透到主图。
- 指针进入 caption 后转为非客户区，XAML 会报 `PointerExited`；显隐判定同时消费 XAML 指针事件与 `InputNonClientPointerSource` 的非客户区事件，离开时用 `GetCursorPos` 加 `ScreenToClient` 复核真实光标。窗口失焦瞬间清空悬停态收起标题栏；失焦窗口仍可被顶边热区唤出悬停标题栏，移出窗口后收起，窄宽度常驻栏在失焦后继续可见。
- 标题栏左侧与列布局文件栏顶部共用 `icon.ico` 按 `RasterizationScale` 匹配的 PNG 帧（`WindowsTitleBar.LoadAppIcon`，无合适帧时取最大帧）；列布局标题栏收起时文件栏顶部常态显示同一图标与文件夹名，标题栏出现时该静态层先隐藏再合成背板，避免取样树把重影糊进标题栏。
- `WindowsTitleBarBackdrop` 捕获标题栏之外的内容树，用 Win2D 高斯模糊与灰度层合成材质。`CompositionVisualSurface` 不取样交换链，照片层由 `WindowsPhotoView.TitleBarSource` 在呈现前把顶部 F16 条带拷进同一 D3D11 设备的绘制表面。
- 图形设备或效果不可用时回退到交换链内的标题栏区段；材质放在内容树内，窗口化 `Popup` 加 `SystemBackdrop` 会盖住 DWM 描边与圆角。
- 窗口按钮固定为全屏、最小化、最大化、关闭，尺寸取 `shell.titlebar.button.width` × `shell.titlebar.height`，字形取 `WindowsIcons`；最大化与还原、全屏与退出全屏的字形、提示、读屏名随窗口态同步。
- 窗口标题由一个方法同时写 `Window.Title` 与标题栏文字，产品名由 `WindowsProductInfo.DisplayName` 给出。
- 全屏态由 `AppWindow.Presenter.Kind` 单一判定，不另设标志；呈现器或尺寸变化会同步触发 `Changed`，按当前呈现器重算标题栏与窗口按钮即可。全屏态（含悬停标题栏显示时）登记零面积 caption，由覆盖层内透明拦截段阻止点击穿透到底层内容（行布局挖空筛选控件），标题栏收起后恢复穿透。
- 独立设置/工具窗口在 `Activate()` 前按目标 DPI 定尺寸，文件选择器绑定自身 HWND。

## 布局与控件

- `Border` 与 `ScrollViewer` 是 sealed；自定义容器继承 `Panel`、`Grid`。`Border.Width` 含边框，选中描边用不占布局的叠加层。
- 布局回调只读可用尺寸，瓦片尺寸交给 `Measure/Arrange`；裁剪、位图创建等副作用放到布局之后。
- `ItemsRepeater` 整体替换 `ItemsSource` 不回收已实现元素，`Children` 在 WinUI 3 投影中不可访问；换数据源时连同 `ItemsRepeater` 与新的 `StackLayout` 一起重建，并还原主轴偏移。
- 虚拟化滚动区关闭 `ScrollViewer.ZoomMode`，测量约束保持有限。
- 控制栏换行由共享 `ToolbarFlowLayout` 驱动，主轴长度取主窗口按分区给出的显式尺寸；整组可换行时优先换行，单组超长才交给 `ScrollViewer`。
- `WindowsAnalysisTilePanel` 在 `MeasureOverride/ArrangeOverride` 里把子项排成等边正方形，主轴取可用尺寸，另一向参与钳制。
- 壳自绘控件走 `WindowsControlStyles`，按元素覆盖模板状态键；只设 `Background` 会让 WinUI 模板在禁用、悬停时回落到主题资源。
- 设置/工具窗口共用 `WindowsWindowChrome` 与 `WindowsSettingsCard`；卡片内容用垂直对齐加 Stretch，需要撑满的控件放进 `Content`。
- `NavigationView` 内容岛用主题键去掉额外边框与圆角；`PaneBackground` 不是可用属性。
- 可排序列表直接提供 `UIElement` 行，重排后回写共享集合；行内容在 `ContainerContentChanging` 之外维护。
- 原生菜单与标题栏的 `Icon` 槽是 16 点 `Viewbox`，模板按槽等比缩放；13 点字形的 1.2 em 排版框正好落在槽内，改字号前按 `IconCatalog.FluentInk` 核对墨迹。
- `NavigationViewItem` 的分类图标另设显式 `Width`/`Height` 为图标槽，并把 `NavigationViewItemOnLeftIconBoxHeight` 固定为同值，`Viewbox` 缩放为 1。

## 渲染、亚克力与色彩

- 主图用 `CreateSwapChainForComposition` 建合成交换链挂到 `SwapChainPanel`。平台只给一张可渲染缓冲（其余缓冲建 RTV 返回 `E_INVALIDARG`，`GetCurrentBackBufferIndex` 恒为 0），渲染路径按单缓冲设计；`SetMaximumFrameLatency` 返回 `DXGI_ERROR_INVALID_CALL`。
- 交换链空闲后，下一条触碰后台缓冲的命令会等待合成器归还缓冲；切图的解码等待与这段重叠。
- `SwapChainPanel` 不参与 XAML 亚克力取样，`AcrylicBrush` 与 `CompositionBackdropBrush` 在交换链上只看到透明。压在主图上的栏底与标题栏回退区段由 `WindowsMainWindow.UpdateBackdropRegions` 汇成 `BackdropRegion` 列表，交 `WindowsPhotoView.SetBackdropRegions` 在照片之后、输出色彩转换之前逐段绘制（SHELL-02、SHELL-12）。
- 交换链内栏底区段仅复制栏矩形自身（`margin = 0`，借 `D3D11_TEXTURE_ADDRESS_CLAMP` 严格钳制在栏边界）、4× 降采样转 sRGB、可分离高斯（`shell.bar.blur.radius` = 30 DIP）、单 pass 无中间钳制 Rec.709 色彩矩阵（`shell.bar.vibrancy.saturation`、`color.bar.overlay` × `shell.bar.overlay.opacity`，无噪点）；标题栏回退区段（`IsTitleBar = true`）保留从 `AcrylicInAppFillColorDefaultBrush` 读取的 WinUI 亚克力配方（亮度混合、颜色混合、叠 `NoiseAsset_256x256_PNG`）。圆角段按符号距离算覆盖度。
- 亚克力区段按尺寸复用纹理，字节计入 `GpuTextures`；区段只随布局、显隐、DPI 与控制栏形状变化重算。
- `D3D11CreateDevice(null, HARDWARE)` 落在接了窗口输出的适配器上；远程/虚拟会话里设备随输出落到核显，启动日志记录设备适配器与输出拓扑。
- 主图纹理按 `DecodedImage` 实例弱引用缓存，同一实例直接复用；小图复用一张同尺寸空纹理，大图像素由后台线程写进系统内存 staging，D3D/COM 调用留在 UI 线程。
- 切图与热替换按 `PhotoLoadSession.Generation` 区分；代际变化走 `BeginImageChange`/`ApplyImage`，代际相同才走代理↔Full 热替换。
- 显示器色彩按目标显示器 DisplayConfig 的 `ActiveColorMode` 探测；SDR 从显示器 DC 取 ICC，矩阵/TRC 走 skcms、复杂 profile 走 WCS。系统管理色彩时不重复应用显示器 ICC，HDR 的 SDR 白电平以 `SdrWhiteScale` 单独处理。
- 主图最终 pass 与 XAML 位图共用同一输出转换；导航图由展示帧经 Skia 降采样并处理方向，`WriteableBitmap` 在 UI 线程创建。

## 菜单、浮窗与输入

- 菜单项使用 `MenuFlyoutItem.Icon` 加 `FontIcon`，字形来自 `Design/icons.json` 生成的 `IconCatalog`（随包 Fluent UI System Icons）。
- `ToggleMenuFlyoutItem` 派生自 `MenuFlyoutItem`，沿用 `Icon` 与 `CheckedWithIcon`/`UncheckedWithIcon` 模板；它在 `Click` 之前翻转 `IsChecked`，点击处理按共享条件回填，菜单重开时整体同步。
- 评分来源浮窗（RATING-04）与抖动浮层（FILM-05）用原生 `Flyout`，`ShouldConstrainToRootBounds = false` 加 `DesktopAcrylicBackdrop` 与透明背景；窗口化弹层才有系统背景材质，约束在根内容内只剩半透明。窗口化 `Flyout` 须关闭 `AreOpenCloseAnimationsEnabled`（默认开场位移动画只移动 `FlyoutPresenter` 及其投影/描边，不同步移动 `DesktopAcrylicBackdrop`），且 `FlyoutPresenter.CornerRadius` 按物理像素不得超过实际半高（超半高会让亚克力裁剪呈梭形并与 `ThemeShadow` 九宫格错位）。
- 浮窗外形尺寸按 `XamlRoot.RasterizationScale` 分别取整内容与四侧边框再换回 DIP；位置先按共享 `RatingSourcesLayout.Place` 计算，再夹进窗口安全区与显示器工作区的可见交集，避免系统二次翻转。
- 主窗口快捷键挂在根元素 `PreviewKeyDown`，用 `AddHandler(..., handledEventsToo: true)` 接收已处理事件；未映射按键与文本编辑控件内的按键放行，设置/工具窗口各自处理键盘。
- 命令可用性由共享 `InputCommandMap.IsCommandKnown` 判定，`WindowsIcons` 只负责显示。
- 控制栏按钮的提示与读屏名同源，统一走共享 `CommandTooltipText.Format`；键名由 `WindowsInput.FormatGesture` 给出。
- DirectML 即时推理串行执行；后台分析持有图像租约，热替换后仍能安全访问像素。
- `PhotoViewer.Windows` 命名空间遮蔽 `Windows.*`，用文件级 using 或 `global::Windows` 消歧；`DispatcherQueueTimer` 用完整限定名。
- WinUI 的跨 COM 异常不一定会触发 `Application.UnhandledException`；正式版查看 `%LOCALAPPDATA%\Pikro\logs\app.log`（AI 版为 `Pikro AI\logs`）。Debug、验收和压测构建额外记录启动里程碑与限量首次异常，普通 Debug 为 `native-startup.log`，验收与压测使用隔离目录。

## 打包与构建陷阱

- 根 `App.xaml` 只合并 `XamlControlsResources`，Fluent 模板与主题资源依赖这个入口；`Application.Resources` 在 `InitializeComponent()` 之后访问。
- TFM 为 `net10.0-windows10.0.19041.0`，RID 固定 `win-x64`；构建、restore 与运行显式传 `PhotoViewerEdition=standard|ai`，输出位于 `bin/<edition>/<配置>/<TFM>/win-x64/`。
- 标准版不编译 DINO/相似实现，保留 CV；两版的应用 ID、AUMID、单实例键与私有状态各自独立，发布为两个签名 MSIX。
- `pvhevc.dll` 由 `build-native-windows-hevc.ps1` 在 MSYS2 CLANG64 工具链下构建，`FastHeifOptions.LoadLibrary` 从 `AppContext.BaseDirectory` 注入；缺失时交回默认探测。
- WinAppSDK 自带 ONNX/DirectML 原生文件与项目包同名，保留 `MicrosoftWindowsAppSDKFilesExcluded` 排除规则；`Microsoft.WindowsAppSDK.ML` 用 `ExcludeAssets=all` 排除 SDK 托管包装，ML 子包版本与 SDK 元包一致。
- `DisableTransitiveFrameworkReferences=true` 阻止 System.Reactive 传递 WindowsDesktop 框架引用；调度只使用平台注入的 `SynchronizationContextScheduler`。
- MSIX 清单由 `Msix/AppxManifest.template.xml` 在 edition 隔离的中间目录生成，`Identity.Name` 用统一包 ID，Application Id、文件关联、显示名与 PFN/AUMID 随产品分离。
- 单文件发布全内容解包并重建清单，关闭 trim/R2R；`PortableSingleFile.targets` 打入固定 `resources.pri` 回退名，支持 EXE 改名。
- 发布脚本从 Visual Studio 官方 Release x64 Redist 取 CRT，或接受 `-VCRedistDirectory`；系统目录与 `debug_nonredist` 不作为来源。
- PowerShell 脚本保留 UTF-8 BOM 以兼容 Windows PowerShell 5.1；Git Bash 调 MSBuild 用 `-p:`，避免 MSYS 改写 `/p:`。
- `app.manifest` 声明 `PerMonitorV2`，窗口与测量工具按物理像素工作。
