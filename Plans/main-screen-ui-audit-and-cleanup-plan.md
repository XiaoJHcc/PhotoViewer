# 主屏 UI 深度审计与分阶段清理计划

> **文档定位**：本文件属于 `Plans/` 重构计划层，基于 **2026-12-18** 代码基线（`HEAD 1854e3bd`）对主屏 UI 体系（`Design/`、`PhotoViewer/Core/Design/`、`PhotoViewer.Shared/`、macOS / iOS·iPadOS / Windows / Android 四端原生壳与 `PhotoViewer.Web/` 参考壳）完成全栈只读审计，归纳七大类遗留问题，列出需用户裁定的 UI 行为/跨端统一项，并给出分阶段清理执行路线图。
>
> - **适用范围**：主屏 UI 及其共享几何、设计规范、令牌/图标/文案生成链路与验收边界（不主动改造设置页/工具页内部业务，仅处理与主屏混杂或共用单信源的边界）。
> - **核心纪律**：先审后改、先修规范与单信源再改四端、零未经审批的 UI 行为变更、每阶段独立验证与提交。

---

## 1. 总体诊断（七大结构性问题）

经全量扫描 `Design/tokens.json`（536 项）、`Design/` 规范文档、`PhotoViewer.Shared/`（29 文件 / 4,103 行）以及 5 路并行审计四端原生壳与 Web 参考壳主屏生产代码，确认存在七类系统性遗留债：

1. **单一信源失效与令牌体系分叉**：`tokens.json` 含 15 个全仓零代码引用令牌（其中 6 个连文档也无引用）、3 个与基准值完全相同的冗余 `platforms` 覆写、6 个未在 `Design/README.md` 登记的令牌域；移动端菜单令牌分裂为平行的 `menu.android.*`（23 项，仅 C#）与 `menu.mobile.*`（18 项，仅 Web）且数值已漂移；`platforms.md` 的平台令牌表漏记 5 项；`input.focus.ring.offset` 在令牌（`+1` 向外）、`apple-native.md`（`-2px` 内缩）与 Web CSS（`+1px`/`-2px`/`-1px` 三种写法混用）间三方冲突。
2. **文档、注释与代码多处漂移**：`Design/` 下共有 316+ 处内联令牌数值标注，各端代码注释更是普遍写死具体点数/毫秒/色值，已产生多处事实过期（如 `apple-native.md` 仍写胶片当前项为“蓝边/描边”、`WideFilterLayout.cs:61` 与 `status.md:72` 残留旧卡片宽 `96`、`WindowsFilmstripView.cs:144` 写步进 `144` 而实际为 `141`、`AndroidSimilarityPanel.cs:43` 写 `154` 而实际为 `155`、`apple-native.md:65` 写 `48×44` 内缩 4 得 `37×36`）；同时仍残留 `W-M5`/`A3`/`A5`/`阶段 0` 等历史阶段标号与大量“不再/旧壳/旧实现”补丁措辞。
3. **共享几何层滞后且四端/Web 多处绕开自算**：`PhotoViewer.Shared/MainScreenLayout.cs` 残留已过期的筛选常量（`FilterControlHeight=32`、`FilterToggleHeight=27` 与 `tokens.json` `28` 漂移）；`PhotoViewport.cs`、`FilmstripGeometry.cs`、`SimilarityPanelGeometry.cs`、`ExifTableGeometry.cs` 硬编码了已有令牌的数值；`FilmstripGeometry` 与 `FilmCardGeometry`、`RatingSourcesLayout` 与 `RatingPopupLayout` 两对文件存在明显重复；四端仍多处重复实现 `FitAspect`、`CenterOffset`、`FilmstripAnimation`、`Pitch`、`BandThickness` 与相似面板停靠区计算。
4. **主屏根视图上帝类膨胀与验收/原型代码混入生产**：四端主屏入口文件均已膨胀至 2,370–2,870 行（`MacMainWindow.cs` 2,372、`iOSNativeRootViewController.cs` 2,633、`WindowsMainWindow.cs` 2,868、`AndroidNativeRootView.cs` 2,435），叠加 `AndroidPhoneChrome.cs`（1,583 行 / 6 类合一）、`WindowsFilterBar.cs`（1,395）、`WindowsControlBar.cs`（1,328）、`WindowsAnalysisPanel.cs`（1,251）；`AndroidGlassBackdropPrototype.cs`（阶段 0 原型）仍被编译进生产 APK；`WindowsIconMetrics.cs`（478 行纯验收工具）放在 `Native/` 生产目录；四端生产类内塞入大量 `*ForChecks`/`*ForAcceptance` 接口。
5. **硬编码与共享目录绕过遍布五端**：四端几乎一致地绕过了 `ImageZoomStepIn/Out`（硬编码 `1.25`/`0.8`）、`ImageBusyFontSize`/`ColorImageBusyBackground`/`ImageBusySurfaceOpacity`、`ShotTimeText.FormatShortShotTime`（三端各自 `ToString("MM-dd HH:mm")` 且缺 `InvariantCulture`）、`ColorAnalysisHighlight`/`AnalysisHighlightThickness`、`Sim*` 与 `FilmCardLoading*` 令牌；Mac/iOS 散落硬编码评分 SF Symbols 字符串而未走 `IconCatalog`/`AppleSymbolNames`；Windows 标题栏按钮与 iOS/Android 读屏文案硬编码中文而绕过 `Strings.g.cs`。
6. **控件滥用、层级冗余与资源泄漏**：Windows 仍保留因早期“非 XAML 工程”误判而自绘的 `ProgressBar` 替代品、626 行一对一别名包装 `WindowsLayout.cs` 以及死方法 `CreateGlassBorderBrush`；Android 将 `MaterialButton`/`MaterialCardView` 抽空为透明空壳后由外部玻璃层重放，并维持脆弱的手动失效链与双重 G2 裁剪；Mac/Windows 多处热路径逐帧/逐格 `new SolidColorBrush`/`new FontFamily`/`new Line`；Mac 分析栏漏传 `BackgroundSource` 且不释放旧 `NSImage`，`MacMainWindow`/`iOSNativeRootViewController` 的 `Dispose` 存在事件与视图清理缺口。
7. **未登记的跨端偏离与真实功能/无障碍缺陷**：包括 macOS 主屏抖动瓦片丢失底图、Windows 卡片星槽误加方块悬停态、Android 长按主图菜单因 `entry ?? _photo` 导致点外吞点击、Android 小档卡片无障碍误暴露 6 星槽、Android 评分弹窗下限缩到 1dp、Web 手机竖屏 EXIF 超宽拉伸与缺少紧凑三区手势等。
8. **门禁与验收套件大量硬编码令牌值**：此前首轮仅审计了生产文件；补查 6 套门禁/验收/单测（约 9.5 万行）后发现，`Tools/CoreContractCheck/` 与 `PhotoViewer.Web/tests/layout.test.js` 等 UI 门禁大面积直接写死 `90`/`135`/`155`/`44`/`28`/`224`/`13`/`10` 等令牌具体数值，改一次 `tokens.json` 就会牵连多端门禁集体失效，同样违背单一信源原则。

---

## 2. 基线审计证据清单

### 2.1 令牌、规范与单信源体系（`Design/`）

| 类别 | 精确位置与证据 | 问题性质 |
|---|---|---|
| **死令牌（代码与文档均零引用，6 项）** | `Design/tokens.json`：`color.dropdown.background` / `.hover` / `.pressed`、`color.dropdown.border` / `.hover`、`sim.panel.minHeight` | 历史清理残留，应删除（或 `sim.panel.minHeight` 接入 `SimilarityPanelGeometry`） |
| **代码零引用令牌（9 项）** | `exiftable.column.ratio`、`exiftable.divider.thickness`、`exiftable.value.maxLines`、`film.card.infoHeight`、`film.card.small.infoHeight`、`motion.film.scroll.easing`、`motion.image.zoom.duration`、`motion.sim.params.throttle`、`status.loading.holdMax` | 其中 `exiftable.*`/`motion.*`/`status.*` 为代码硬编码绕过；`film.card.*infoHeight` 需核实是否保留为公式校验令牌或退役 |
| **冗余平台覆写与浮点噪点** | `shell.bar.blur.radius@macos=30`（= base 30）、`shell.bar.overlay.opacity@macos=0.8`（= base 0.8）、`tools.window.default.height@windows=720`（= base 720）；`shell.bar.overlay.opacity@android=0.792156862745098` | 冗余覆写制造噪音；`platforms.md:33-42` 表漏记 5 个含 `platforms` 的令牌 |
| **平行分裂的菜单与强调色令牌** | `menu.android.*`（23 项，仅 C#）vs `menu.mobile.*`（18 项，仅 Web）数值分叉（圆角 32 vs 26、行高 42 vs 40、字号 16 vs 15、内边距 10 vs 8、图标 22/17 vs 20/16）；`color.menu.android.separator == color.menu.separator`；`menu.count.fontSize@android == menu.mobile.count.fontSize`；`color.filter.active.*` 与 `color.filter.toggle.checked.*` 4 对完全同值 | 违反单一信源，同一 iOS 26/27 基准被拆出两套独立命名树 |
| **未登记域与缺失元数据** | `Design/README.md:49` 仅登记 16 域，`tokens.json` 实际有 22 域（缺 `menu`/`popup`/`picker`/`dropdown`/`tooltip`/`scrollbar`）；20 个令牌缺 `spec`，4 个缺 `unit`；`Tools/generate-design-tokens.py` 生成 `tokens.g.js` 未输出 `unit`，迫使 `PhotoViewer.Web/src/shell/dom.js:51` 用名称正则猜 `px`（会把 `image.focus.followTolerance` 错写成 `0.05px`） | 元数据与生成器缺口 |
| **文档已失真 / 矛盾** | ① `Design/apple-native.md:71,132` 仍写胶片当前项用“蓝边/描边”（实已改无描边底色）；② `apple-native.md:65` 写 `48×44` 内缩 4 得 `37×36`（算术错误）；③ `apple-native.md:162` 写 Windows 用 135° 方向性玻璃描边，与 `platforms.md:257` 及代码矛盾；④ `Design/platforms.md:13,19` 仍写 Android 用 `PopupWindow`、`platforms.md:136,255` 仍写 Android 有“AI 相似开关”锚点、`platforms.md:118-119` 声称 iOS 持久化窗口帧、`platforms.md:194` 写 Android 导航图用 `Canvas.ClipPath`、`platforms.md:244` 写手机栏内 EXIF 圆角 12（实为 10）、`platforms.md:78,235` 写 macOS 星形用 `hierarchicalColor`；⑤ `Design/spec/shell.md:139` 写横屏刘海侧锚点用 `filter.margin`，而 Shared 与 Web 均为 `shell.phone.rowInset` | 长期规范文档与代码漂移 |
| **焦点环令牌三方冲突** | `tokens.json` `input.focus.ring.offset = 1`（定义向外 1pt），`apple-native.md:112` 与 `spec/toolbar.md:114` 要求 `-2px` 内缩，Web CSS 三处各写 `+1px` / `-2px` / `-1px` | 令牌、规范、实现三方不一致 |

### 2.2 共享几何层（`PhotoViewer.Shared/`）

| 文件 | 精确位置与问题 | 清理方向 |
|---|---|---|
| `MainScreenLayout.cs` | `L27-41` 硬编码 `Divider=1`、`FilterControlWidth=90`、`FilterControlHeight=32`、`FilterGap=5`、`FilterToggleHeight=27`（已漂移，令牌为 28）、`FilterMargin=10`、`FilterCountHeight=17`；`FilterBarFrames`/`FilterBarMainLength` 仅剩 1 个单测引用，`AndroidFilterBar.cs` 仅借用 `FilterFrames` 记录体当二元组 | 常量全部改引 `DesignTokens`；移除过时旧筛选条方法与测试耦合，或合并保留必要原语至 `ShellPaneLayout` |
| `PhotoViewport.cs` | `L101` 硬编码 `.05`（已有 `ImageFocusFollowTolerance`）；`L318,353` 硬编码 `.01` / `16`（已有 `ImageZoomMinScale`/`ImageZoomMaxScale`） | 全部改引 `DesignTokens` |
| `FilmstripGeometry.cs` & `FilmCardGeometry.cs` | `FilmstripGeometry.cs:95` 硬编码 `DurationSeconds = .35`、`L122` 硬编码 `< 1`（忽略 `MotionFilmScrollDuration`、`MotionFilmScrollNegligibleThreshold`）；`L19,47` 左右内边距混用 `FilmListPadLeft`；两类重复 `Step`/`ItemStart`/`ContentSize`/`ItemFrame` | `FilmstripAnimation` 改引 `DesignTokens`；统一列表几何到单一口径（`FilmCardGeometry` 作为主源，`FilmstripGeometry` 仅留动画或精简委托） |
| `SimilarityPanelGeometry.cs` | `L14-26` 硬编码 `106/154/4/1/8`，`L48` 硬编码 `/ 2`（忽略 `SimPanelMinWidth`/`SimPanelMinHeight`/`SimPanelMargin`/`SimListPadding`/`SimPanelMaxWidthRatio`） | 全部改引 `DesignTokens`，并补入跨端共享停靠区宽度/分数归一化工具 |
| `ExifTableGeometry.cs` | `L11-23` 硬编码 `60/1/10/8/3`（忽略 `ExifTableIdWidth`/`ExifTableDividerThickness`/`ExifTableCellPaddingX/Y`/`ExifTableValueMaxLines`） | 全部改引 `DesignTokens` |
| `RatingSourcesLayout.cs` & `RatingPopupLayout.cs` | 两套平行实现冲突条目排版与落位；`RatingSourcesLayout` 缺 `Right` 方向且星槽引 `ToolbarRatingButtonSize` 而 Web 引 `popup.ratingSources.slot`；`RatingControlGeometry.cs:83` 硬编码叠压遮挡参数 | 统一冲突条目排版单源、补 `Right` 方向、对齐星槽令牌 |
| `WideFilterLayout.cs` | `L11,61` 注释写死旧值 `90×44` 与 `大档 96 / 小档 64`（已漂移） | 清除注释中的写死数值 |

### 2.3 四端原生壳与 Web 参考壳核心债汇总

| 端 | 职责堆积 / 死代码 / 泄漏 | 绕开共享 / 控件与层级问题 | 硬编码 / 单信源违背 |
|---|---|---|---|
| **macOS** | `MacMainWindow.cs`（2,372 行）混装筛选/标题栏/菜单/渐糊/材质/提示/主图；`MacAnalysisPanel.cs:148` **漏传 `BackgroundSource`** 且 `ImageFor`/`RebuildViews`/`UpdateDetailCrop` 不释放旧 `NSImage`；`Dispose` 漏解绑 `Session.Changed`；`GroupView.Clicked`、`Pane` 默认回退、`ToolbarButton.Create` 默认 `40` 为死代码；双份 Esc 监听 | `MacDiagnosticTile.ContentRect` 重复 `FitAspect`；`MacRatingSourcesPopover` 重算高度；三处复制滚动 clamp；`Layout` 每次重挂子视图修 z-order；4 处重复 `PassThrough*` 视图；`MacSymbols.Button` 用旧 `TexturedRounded` 与控制栏不统一；热路径反复构造颜色/符号图/`DarkAqua` | 窗口默认/最小尺寸、`ZoomBy(1.25/.8)`、`_busyPill` 颜色字号、`MacSimilarityPanel` 整文件复制 `sim.*` 常量、`ExifTile` 字号 `10/12`、`FilterMenuAnchorGap=8`（令牌 3）、`MM-dd HH:mm` 绕过 `ShotTimeText`、评分 SF Symbols 散落写死、偏好键重复字符串 |
| **iOS·iPadOS** | `iOSNativeRootViewController.cs`（2,633 行）堆砌 110+ 字段与全部子系统；`IsCommandAvailable => true` 永真；评分命令解析重复 3 处；`Dispose` 漏释放 `_filmstrip`/`_filterBar`/`_navigation`；`SharePhotoOption` 绕过 `ShowToast`；7 处 `Console.WriteLine/Error`；注释引用已退役 Avalonia 类型 `SimilarityScoreConverter` | `iOSDiagnosticTile.ContentRect` 重复 `FitAspect`；根控制器重复 `FitArea`/`BandThickness`/`ControlContentWidth`/`FilmColumnRight`，且底行探针 `L1106` 漏 `Math.Min(controlLeft, width-controlRight)` 项；`iOSGlassButtonGroup` 与 `iOSPhoneCommandGroup` 逐行重复胶囊逻辑；`iOSPhotoView` 背景 `#121212` 与根 `#000000` 冲突；`iOSExifBlock` 始终常驻冗余模糊层 | 绿框 `RGB(0,255,0)`/`3`、`_enhanceBusy`、`ZoomBy(1.25/.8)`、`MaximumPhysicalScale=16`、`SwipeThreshold=24`、星字号 `10`、加载 `16×16`、`PointerRect.Inset(4,4)`、导航图 `GlassRimInset=0.5`、卡片 `MM-dd HH:mm`、5 处硬编码 SF Symbols、读屏中文绕过 `Strings.g.cs` |
| **Windows** | `WindowsMainWindow.cs`（2,868）、`WindowsFilterBar.cs`（1,395）、`WindowsControlBar.cs`（1,328）、`WindowsAnalysisPanel.cs`（1,251）均严重膨胀且混入数百行验收属性；`WindowsIconMetrics.cs`（478 行纯验收）放生产目录；`WindowsControlStyles.CreateGlassBorderBrush` 为死代码；`_windowActive`/`_fileBarRight` 仅验收读；标题栏材质失败标志永不复位 | `WindowsLayout.cs`（626 行）一对一重命名别名并混入设置/工具尺寸；`WindowsAnalysisTilePanel`/`WindowsDiagnosticTile`/`WindowsFilmstripView` 绕开共享 `TileSize`/`TileOffset`/`FitAspect`/`CenterOffset`/`FilmstripAnimation`；因早期“非 XAML 工程”误判仍自绘进度条；卡片星槽误用 `ApplyTransparentSquareButton`；热路径反复 `new FontFamily`/`new SolidColorBrush`/`new Line` | `ZoomBy(1.25/.8)`、`_busyPill` 错用 Toast 令牌、`WindowsRatingSourcesFlyout` 错用 `ColorMenuItemPressed`（20% 白）代替 `ColorPopupBadgeBackground`（12% 白）、`WindowsLayout` 私有硬编码字体/尺寸、标题栏按钮文案硬编码中文、`MM-dd HH:mm` 绕过 `ShotTimeText`、残留 `W-M5`/`W-M1`/`P0` 与过期步进注释 `96↔144` |
| **Android** | **`AndroidGlassBackdropPrototype.cs`（阶段 0 原型）仍编译进生产 APK**；`AndroidNativeRootView.cs`（2,435）与 `AndroidPhoneChrome.cs`（1,583 / 6 类合一）职责过载；`AndroidGlassButton` 纯文字分支、`_touchSlop`、`DetailFrameView` 空壳、`LongClick` 重复入口为死/冗余代码；**长按菜单 `entry ?? _photo` 吞掉外部点击**；**小档卡片读屏误暴露 6 星槽** | Material 控件被抽空为透明锚点再由外部层重放，依赖脆弱的手动失效链与双重 G2 裁剪；`AndroidRatingPopup` 绕过 `RatingPopupLayout.Pitch`（夹在 `1..48` 而非 `28..44`）并重算面板高度；`AndroidScreenForm` 对 `PhoneLayout` 做事后补丁平移；`AndroidGlyphView`/`AndroidCommandIconView`/`AndroidGlyphDrawable` 三套字形绘制重叠；自写 `AndroidControlBarScrollHost` | `_enhanceBusy` 硬编码 `#222222`/13、绿框硬编码、卡片占位硬编码 `#777777`、`AndroidUiTheme` 与 `colors.xml` 重复硬编码色值、状态层读 M3 dimen 而非令牌、`AndroidSimilarityPanel` 硬编码 `10`/`11`/`44`/`4`/`0.75` 且按钮误用 `SimDockFontSize`、3 处重复 `FromToken`、读屏 `"缩放指示器"` 绕过 `Strings`、残留 `(A3)`/`(A5)`/`阶段 0` 标号 |
| **Web 参考壳** | `normalizeSettings` 旧字段兼容、`menu.js` `getItems` 兼容、死导出 `resolveLayoutMode`、死 CSS 类 `is-horizontal`/`is-vertical`/`pv-menu-count-loading-icon`、死设置 `safeSetRating`；`app.js` 4 处先 `_recomputeLayout()` 再标脏导致双算；`similarityPanelExpanded` 混入普通设置 JSON | **手机竖屏 EXIF 拉伸超 52pt**（违背 Shared 与 TOOLBAR-05）；**非冲突来源单条目长名换行显示时间**（Shared 隐藏时间保持单行）；**紧凑评分缺 `CompactRatingDragGesture` 三区手势**；手机横屏控制栏忽略 `safe.top/bottom`；横屏筛选合体激活态缺蓝描边 ring；极窄竖屏隐藏“更多”未登记；`main.js:82-84` 三条矛盾焦点序注释；`dom.js` 用正则猜 CSS `px` 单位 | `card.js`/`card.css` 双源 `3/1`、`ratingsources.css` 硬编码 `16px` × 6、`similarity.css` 全套硬编码、`photo.js` `DETAIL_LINE_HEIGHT=15` 与令牌 16 不一致、`picker.css` 跨语义借用 `shell-glass-container-spacing` 与 `tooltip-fontSize`、控制栏滚动条漏用 `scrollbar.margin`、卡片 `700ms` 吞点击补丁 |

### 2.4 门禁、契约自检与验收套件硬编码审计（6 套套件 / ~9.5 万行）

> **边界原则**：门禁清理严格区分两类数字——**必须消除**「把 `tokens.json` 里的设计值/派生结果写死在断言里」（应从 `DesignTokens.*` / `tokens` 取值并验证公式与几何不变量）；**合理保留**「纯数学函数的合成测试视口输入（如 1000×800）、素材夹具像素尺寸（如 3600×2400）、浮点/像素容差（`1e-6`/`0.5`）」。

| 门禁套件 | 重灾文件与精确证据 | 问题本质 |
|---|---|---|
| **`Tools/CoreContractCheck/`（重灾区）** | `FilmCardGeometryChecks.cs`（249 行，`DesignTokens=0`，写死 `90`/`135`/`58`/`71`/`13`/`8`/`10`/`80`/`54`/`6`/`4`/`155`/`110`/`87`/`74`/`151`/`106`/`96`/`141`/`62`/`75`）、`WideFilterLayoutChecks.cs`（131 行，`DesignTokens=0`，写死 `28`/`44`/`8`/`10`/`38`/`90`/`42`/`96`/`148`，且输入混用旧值 `96`）、`ExifBlockGeometryChecks.cs`（196 行，`DesignTokens=0`，写死 `52`/`44`/`36`/`2`/`6`/`12`/`10` 等）、`ToolbarFlowLayoutChecks.cs`（252 行，`DesignTokens=0`，写死 `10`/`44`/`8`/`224`/`64`/`56`/`20`）、`RatingControlChecks.cs`（790 行，仅 4 处令牌，写死 `44`/`36`/`4`/`224`/`64`/`18`/`8`/`216`）、`PhoneScreenLayoutChecks.cs`（2,148 行，仅 6 处令牌，私设 `FilmSidePadding=8`/`ToolPadding=10`）、`MobileFilterLayoutChecks.cs` / `TitleBarLayoutChecks.cs` / `ShellPaneLayoutChecks.cs` / `PhotoViewportChecks.cs` / `FilmstripPositioningChecks.cs`（均 `DesignTokens=0`） | 断言直接锁死当前令牌字面量而非验证公式不变量与 `DesignTokens` 一致性；且 `TitleBarLayoutChecks.cs` 锁死过时 `MainScreenLayout` 旧筛选方法 |
| **`PhotoViewer.Web/tests/`（重灾区）** | `tests/layout.test.js`（1,032 行，158+ 处写死 `110`/`1`/`155`/`90`/`135`/`254`/`59` 等令牌派生值，且 `L343` 反向锁死了手机竖屏 EXIF 拉伸 bug）；`tests/filmscroll.test.js`、`viewport.test.js`、`navigation.test.js`、`rating.test.js`（令牌引用 0–1 处）；`src/checks/index.js` 主体已走 `t(...)`（381 处），但 `L3683` 仍硬编码断言焦点环 `-1px` | 单元测试大量复写令牌与派生值，改令牌即大面积失效 |
| **macOS 原生验收** | `NativeMainLayoutAcceptance.cs`：`L346` 写死 `68`、`L411` 写死 `90`/`10`、`L415` 写死 `44`/`8`、`L889` 写死 `90`/`135`、`L999/1028` 写死 `150`；`NativeAnalysisAcceptance.cs` `L292/296` 写死 `10`/`8`；`NativeToolbarAcceptance.cs` `L131/224` 写死 `20`/`10`；`NativeToolsAcceptance.cs` `L61` 写死 `880`/`720` | 布局验收断言绕过 `DesignTokens` 直接比字面量 |
| **iOS 原生检查** | `iOSNativeLayoutCheck.cs` `L1053` 写死 `64`/`54`；`iOSNativeFormCheck.cs` `L1034` 写死分隔线 `1`；`iOSNativeRatingControlCheck.cs` 零散尺寸字面量；多文件重复写死 `controlMain=84`/`analysisCross=64` | 局部断言写死派生值/令牌值 |
| **Windows 原生验收** | `WindowsNativeAcceptance.cs` 等通过 `WindowsLayout.*` 间接取值（与生产绑在同一私有重命名表，其中含 `WindowsLayout` 私有硬编码常量）；`WindowsIconMetrics.cs`（478 行纯验收）位于生产目录 | 依赖私有别名层耦合，未能直接以 `DesignTokens` 为单源 |
| **Android 原生检查** | `AndroidNativeChecks.Form.cs` `L351` 写死小档抖动点 `(44, 6)`、大量断言名写死 `44×44`/`224`/`36dp`；`AndroidNativeChecks.Layout.cs` `L270` 写死 `shapeRadius = 22`；`AndroidNativeChecks.Glass.Backdrop.cs` 仍依赖阶段 0 废弃原型 `AndroidGlassBackdropPrototype.cs` | 断言与名称写死令牌值，且残留废弃原型检查 |

---

## 3. 需用户审批的 UI 行为与跨端统一裁定（独立审批章节）

> 按全局规范要求，以下每一项均涉及**用户可见 UI 表现、交互行为或跨端规范口径裁定**，逐条写明触发条件、当前表现与建议口径。请确认是否全部按「推荐方案」执行，或就其中单项指定不同口径。

### 3.1 明确缺陷修复（直接回归既有设计规范）

| 编号 | 模块与端 | 触发条件 | 当前实际表现 | 推荐方案（修复后表现） |
|---|---|---|---|---|
| **U-01** | 分析栏抖动瓦片（macOS） | 主屏打开分析栏且当前照片有 CV 抖动数据 | 抖动瓦片纯透明底，缺少压暗的原图底层（`MacAnalysisPanel.cs:148` 漏传 `BackgroundSource`） | 补接 `view.BackgroundSource = BackgroundImageFor(tile)`，与其他三端及 macOS 工具页一致显示 `analysis.background.alpha` 压暗底图 |
| **U-02** | 主图长按菜单点外关闭（Android） | 在主图上长按唤出上下文菜单后，点击菜单外任意位置 | 菜单关闭但该次点击被吞掉、无法直接操作底层控件（因 `entry ?? _photo` 将全屏主图视作自身入口） | 长按菜单不以 `_photo` 为自身入口（仅按钮锚定菜单传入口视图），点面板外立即关闭并透传该次点击，对齐 `MENU-03@android` |
| **U-03** | 小档胶片卡片读屏（Android） | 手机形态胶片栏切到小档卡片且开启 TalkBack | 无障碍树仍暴露 0–5 六个星级虚拟节点且可触发改星 | 小档卡片 `GetVisibleVirtualViews` 不返回星槽节点、`ActivateSlot` 守卫档位，对齐 `FILM-05@android` |
| **U-04** | 胶片卡片星槽悬停（Windows） | 鼠标悬停/按下 Windows 胶片栏或相似面板大档卡片上的星级 | 出现 `#333/#3A3A3A`、4pt 圆角方块底色 | 移除卡片星槽悬停/按下底色（保留点击写回），对齐 `apple-native.md:71`「胶片卡片与卡内星级无悬停外观」 |
| **U-05** | 来源浮窗标签底色（Windows） | 打开冲突来源浮窗（RATING-04） | 来源类型标签药丸底色为 20% 白（错用 `ColorMenuItemPressed`） | 改用 `ColorPopupBadgeBackground`（12% 白），对齐 `RATING-04` 与 `apple-native.md:105` |
| **U-06** | 「计算中…」药丸视觉（Windows / Android / iOS / macOS） | 雾天增强或全图耗时超 500ms 显示药丸（IMAGE-07） | Windows 错用 Toast 令牌（#222 / 94% / 12pt），Android 写死 `#222222`/13，iOS/macOS 写死白值/字号 | 四端统一消费 `color.image.busy.background`（#212121）、`image.busy.surface.opacity`（0.85）、`image.busy.fontSize`（13） |
| **U-07** | 胶片卡片占位色（Android） | 缩略图加载失败显示占位字形（FILM-05） | Android 硬编码 `#777777`（偏暗） | 改用 `ColorTextSecondary`（`#AAAAAA`），对齐 `spec/film.md:108` |
| **U-08** | 手机竖屏 EXIF 块几何（Web） | Web 手机竖屏顶行显示 EXIF 块 | 块被拉伸铺满「筛选」与「更多」间全部宽度，单项宽超 52pt（390 宽下拉成 59pt） | 按 `ExifBlockGeometry` / `PhoneScreenLayout` 保持固有单项上限 52pt 并在区间居中，放不下时才压缩 |
| **U-09** | 非冲突卡片来源弹窗长名排版（Web） | Web 卡片长按弹窗显示非冲突单条目且文件名较长 | 拍摄时间折到第二行继续显示，整卡变双行 | 按 `RatingPopupLayout.SingleRow` 与 `spec/rating.md:80`，同行放不下时间时隐藏时间、保持单行 |
| **U-10** | 手机横屏筛选合体激活态描边（Web） | Web 手机横屏且激活星级筛选 | 筛选段只变蓝底，缺少蓝色高亮描边 ring | 补齐 `color.filter.active.border` 方向性描边，与竖屏及 `apple-native.md:54-58` 一致 |

### 3.2 跨端设计口径与取舍裁定（请确认方向）

| 编号 | 议题 | 触发条件与现状 | 推荐方案 | 备选方案 |
|---|---|---|---|---|
| **D-01** | **桌面相似聚类开关 & 移动端筛选入口激活蓝玻璃态** | 桌面勾选相似开关（macOS/Windows）或移动端激活星级筛选（Android）时：macOS 仅用原生 `NSButton(PushOnPushOff)` 默认态；Windows 切了蓝填充+高光但无 `checked.border`；Android 筛选入口无任何激活蓝态/图标切换 | **补齐缺失的激活态**：① Android 手机/宽形态筛选入口补齐激活蓝玻璃 fill+ring 与激活图标（对齐 iOS 26/27）；② macOS 原生玻璃按钮保持系统选中态并在 `platforms.md` 明确登记（不手绘破坏 AppKit 原生态）；③ Windows 玻璃按钮保持 `platforms.md:257` 的 Win2D 高光环口径，修正 `apple-native.md:162` 过期描述并移除死方法 `CreateGlassBorderBrush` | 备选：macOS 也强制手绘蓝玻璃、Windows 改用 135° 描边替代 Win2D 高光环 |
| **D-02** | **iOS 独立圆按钮指针高亮 4pt 内缩** | iPad 接触控板/鼠标悬停在控制栏命令圆钮或手机「更多」圆钮上时：当前 `iOSGlassButtonGroup.PointerRect` 对独立圆钮也做了 `Inset(4,4)`（36×36 内缩圆） | **按 `apple-native.md:35-41` 区分**：仅多段合体按钮分段内缩 `ShellGlassStateInset`（4pt），独立 44×44 圆按钮使用完整圆形高亮（不内缩） | 备选：保留全按钮统一 4pt 内缩，并在 `platforms.md` 登记为 `TOOLBAR-10@ios` 差异 |
| **D-03** | **Android 评分弹窗星槽步长与最小点击区** | Android 打开星级弹窗且可用主轴偏窄或较宽时：当前代码夹取 `[1, 48]`（绕开共享 `RatingPopupLayout.Pitch` 的 `[28, 44]`） | **保留 48dp 触控上限并修复下限**：在 `tokens.json` 为 `rating.popup.slot` 增加 `platforms.android = 48`（收口单信源），Android 接入共享 `RatingPopupLayout.Pitch`，下限不低于 `MinSlot`（或按屏幕可容纳下限有界兜底，杜绝 1dp 退化） | 备选：Android 统一改回 44dp 上限，完全不设平台覆写 |
| **D-04** | **胶片卡片加载态（Windows 静态条 & Android `"…"` 文本）** | 缩略图解码未就绪期间：macOS/iOS/Web 为 16pt 旋转指示器；Windows 为 60×4 静态灰条；Android 为文字 `"…"` | **登记或统一**：Windows 因历史误判（实已有 `App.xaml`）改为规范 16pt 加载指示器或明确登记简化；Android 如为滚动流畅度保持轻量自绘，则改为按 `film.card.loading.size/thickness` 绘制圆环（或明确登记 `@android` 差异） | 备选：两者均保留现外观，只在 `platforms.md` 显式登记 `FILM-05@win` / `@android` 差异并清理未用令牌 |
| **D-05** | **弹层静态阴影与原生 Tooltip 边界** | 打开弹层或悬停按钮时：macOS/Windows 用系统原生 Tooltip（无 `tooltip.*` 消费）；iOS/Android 的窗口内星级/菜单弹窗未额外加 `popup.shadow.*` 静态投影 | **尊重原生控件边界并修正规范**：在 `apple-native.md` 明确 macOS/Windows Tooltip 走系统原生、`tooltip.*` 仅约束自绘壳（Web）；iOS `UIGlassEffect` 弹层由系统自带阴影、Android 弹层是否补 `popup.shadow.*` 静态阴影或登记 `MENU-03@android` 差异由作者二选一（推荐：iOS 登记系统阴影，Android 补轻投影或登记为无投影差异） | 备选：四端强制自绘 Tooltip 与静态投影 |
| **D-06** | **焦点环令牌 `input.focus.ring.offset` 冲突** | 键盘 Tab 聚焦主屏控件时：`tokens.json` 为 `+1`（向外），`apple-native.md:112` 与多数 Web 控件为 `-2px`（内缩），Web 全局为 `+1px`、相似列表为 `-1px` | **统一收口为内缩**：将 `input.focus.ring.offset` 改为 `-2`（与 `input.focus.ring.width = 2` 同值内缩），同步修正 `tokens.json` 描述及 Web `app.css` / `similarity.css` 与 Android 焦点环偏移 | 备选：保持 `+1` 向外，修改 `apple-native.md` 与 Web 控件 CSS |
| **D-07** | **macOS 下拉锚点间距 `8pt` vs `3pt` & `shell.md:139` 锚点边距 `10` vs `8`** | ① macOS 筛选下拉当前与按钮间隔 `8pt`（`FilterMenuAnchorGap=8`），而 `dropdown.anchorGap=3`；② `spec/shell.md:139` 横屏刘海侧锚点写 `filter.margin`（10），Shared 与 Web 代码实际用 `shell.phone.rowInset`（8） | ① macOS 改为取 `DesignTokens.DropdownAnchorGap`（3）或若 8pt 为 macOS 26 实机视觉最佳则登记 `dropdown.anchorGap@macos = 8`；② `spec/shell.md:139` 修正为 `shell.phone.rowInset` 以匹配已通过真机验收的 Shared/iOS/Android/Web | 备选：改 Shared 与四端代码为 `filter.margin`（10） |
| **D-08** | **Web 紧凑评分三区手势 & 菜单项对齐** | Web 手机形态：① 紧凑评分胶囊目前仅点按开弹窗 + 弹窗内绝对选星，未镜像 `CompactRatingDragGesture` 三区手势；② 极窄竖屏隐藏“更多”；③ 手机菜单保留“打开文件…”；④ `similarityPanelExpanded` 写在普通设置 JSON | ① 补齐 `CompactRatingDragGesture` 镜像（或显式登记到 `RATING-07@web`）；② 极窄竖屏不再隐藏“更多”（或登记 `@web`）；③ `similarityPanelExpanded` 移至独立视图状态存储键 | 备选：将 Web 的简化行为全部显式登记到 `platforms.md` 的 `@web` 条目 |
| **D-09** | **`Design/` 与代码注释的单信源书写规则** | 当前 `Design/README.md:26` 允许正文写 `令牌名（现 350ms）`，导致 `Design/` 产生 316+ 处内联数字、代码注释遍布写死数字并持续漂移 | **升级为严格单一信源**：修订 `Design/README.md:26`，`Design/spec/`、`platforms.md`、`apple-native.md` 与代码注释**一律只写令牌名/设计 ID，不写具体数值**（校准实测表如 SHELL-02 三色锚点与 `tokens.json` 除外），并用自动化检查脚本长期防回流 | 备选：保留正文括号数值，但在 CI/检查脚本里强校验括号内数值与 `tokens.json` 一致 |
| **D-10** | **`menu.android.*` 与 `menu.mobile.*` 令牌收敛** | 两者均为对齐 iOS 26/27 `UIMenu` 的手机菜单规格，但拆成两套命名树且 6 个几何参数已产生 1–6pt 漂移（如圆角 32 vs 26、行高 42 vs 40、字号 16 vs 15） | **合并为单一 `menu.mobile.*` 域**：共有项用 `menu.mobile.*`，仅在确实存在平台度量/材质差异的个别项（如 Android sp 字号、G2 圆角）使用 `platforms.android` 覆写，删除平行 `menu.android.*` 与重复色令牌 `color.menu.android.separator` | 备选：保留两套前缀，仅删除完全同值的重复色令牌 |

---

## 4. 分阶段清理执行路线图

> 参考 `Plans/backend-cleanup-execution-plan.md` 的阶段化节奏：每阶段边界清晰、独立可验证；**每完成一个 Phase 暂停汇报验证证据，经用户确认后再进下一 Phase**。

### Phase 0：静态门禁与生成器加固（零 UI 变更）
- **目标**：先建防回流门禁，再动刀清理。
- **里程碑**：
  - **M0.1**：升级 `Tools/generate-design-tokens.py`：为 `PhotoViewer.Web/src/tokens.g.js` 同步导出 `tokenUnits` 元数据（消除 `dom.js` 正则猜 `px` 缺陷）；校验 `tokens.json` 无缺失 `spec`/`unit`、无等于基准值的冗余 `platforms` 覆写。
  - **M0.2**：新增 `Tools/check-ui-ssot.py`（支持 `--self-test` 并登记进 `Tools/AGENTS.md`）：
    1. 扫描 `tokens.json` 零引用死令牌；
    2. 扫描 `Design/**/*.md` 中不存在的令牌反引号引用；
    3. 校核 `Design/platforms.md`「令牌层平台差异」表与 `tokens.json` `platforms` 字段 100% 一致；
    4. 扫描生产代码与 `Design/spec/` 中的历史阶段号（`W-M*`/`P*-M*`/`I1-I5`/`A1-A6`/`阶段 0`）与补丁措辞；
    5. 若 D-09 批准严格单信源，同步加入「`Design/spec/` 与代码注释禁止附带令牌具体数值」检查。
- **验收**：`generate-design-tokens.py --check` + `check-ui-ssot.py --self-test` 通过。

### Phase 1：设计规范与令牌单一信源收口（`Design/`）
- **目标**：先立权威真源，让 `Design/` 与 `tokens.json` 自身零矛盾、零死项、零过期描述。
- **里程碑**：
  - **M1.1 令牌收口 (`Design/tokens.json`)**：清理 6 个死令牌与 3 个冗余平台覆写；规整 `0.792156862745098` 为清晰值；按 D-03/D-06/D-10 裁定合并 `menu.android.*`/`menu.mobile.*`、收口 `input.focus.ring.offset`、`color.filter.active.*`/`color.filter.toggle.checked.*`、补充缺失的共享令牌（如 `sim.action.height@android`、`rating.popup.slot@android`、卡片小档角标内边距等）；补齐 `Design/README.md` 令牌域登记表。
  - **M1.2 规范正文与平台表纠偏**：同步修正 `apple-native.md`（胶片当前项、48×44 算术错误、Windows 玻璃描边、Tooltip/阴影边界）、`platforms.md`（补全令牌覆写表、修正 Android `PopupWindow`/AI 开关/导航图/EXIF 圆角、修正 iOS 窗口帧与 macOS `hierarchicalColor`/相似进度条）、`spec/shell.md:139`；按 D-09 清理文档中手写令牌数值与补丁措辞。
- **验收**：`generate-design-tokens.py --check`、`generate-icons.py --check`、`generate-strings.py --check`、`check-ui-ssot.py` 全通过。

### Phase 2：共享几何层收口（`PhotoViewer.Shared/`）
- **目标**：消除 `PhotoViewer.Shared/` 内部硬编码、过期接口与重复几何，使其成为四端唯一几何真源。
- **里程碑**：
  - **M2.1 令牌化全部共享常量**：`PhotoViewport.cs`、`FilmstripGeometry.cs`、`SimilarityPanelGeometry.cs`、`ExifTableGeometry.cs`、`MainScreenLayout.cs` 全面改引 `DesignTokens`。
  - **M2.2 退场冗余与补齐共享原语**：退休 `MainScreenLayout` 过期旧筛选条方法（同步迁移 `AndroidFilterBar.cs` 与 `TitleBarLayoutChecks.cs`）；收敛 `FilmstripGeometry` 与 `FilmCardGeometry` 重复公式；收敛 `RatingSourcesLayout` 与 `RatingPopupLayout` 冲突条目排版并补 `Right` 方向；补充共享相似停靠区宽与分数归一化计算；清理 `PhotoViewer.Shared/` 全部硬编码数字注释。
  - **M2.3 `CoreContractCheck` UI 门禁单信源化**：改造 12 个 UI 几何契约检查文件（`FilmCardGeometryChecks`、`WideFilterLayoutChecks`、`MobileFilterLayoutChecks`、`ExifBlockGeometryChecks`、`ToolbarFlowLayoutChecks`、`RatingControlChecks`、`PhoneScreenLayoutChecks`、`ShellPaneLayoutChecks`、`TitleBarLayoutChecks`、`AnalysisPanelGeometryChecks`、`FilmstripPositioningChecks`、`PhotoViewportChecks`），全部改从 `DesignTokens.*` 推导期望值并校验公式/不变量，清除断言与断言文案里的写死令牌数字（保留合成测试输入与误差容差）。
- **验收**：双版 `CoreContractCheck`（ai / standard）全通过，四端构建 0 新增错误。

### Phase 3：主屏缺陷修复与跨端行为统一（按 §3 审批结论执行）
- **目标**：优先闭环全部真实功能/无障碍/视觉缺陷（U-01–U-10 及已批准的 D-01–D-08）。
- **验收**：四端对应专项验收套件 + Web `?check=all` 与几何比对通过。

### Phase 4：四端原生壳结构瘦身、去硬编码与控件卫生
- **目标**：按端逐个拆解上帝类、清除死代码/原型/泄漏、收归硬编码、统一控件与材质层次（每端一个独立子阶段与提交）：
  - **M4A macOS (`PhotoViewer.Mac/Native/`)**：
    - 从 `MacMainWindow.cs` 拆出 `MacFilterBar`、`MacTitlebarController`、`MacMenuController`、`MacBarMaterials`（含 `FilmstripTopEdgeBlur`）；
    - 修复 `MacAnalysisPanel` `NSImage` 所有权与释放、`Dispose` 解绑 `Session.Changed`；移除 `GroupView.Clicked` 等死路径与重复 Esc/滚动 clamp；
    - 统一 `MacDiagnosticTile` 调 `FitAspect`、`MacRatingSourcesPopover` 调 `ContentHeight`、`MacThumbnailItem` 调 `ShotTimeText`、`MacSimilarityPanel`/`MacControlBar`/`MacMainWindow` 全面令牌化、评分符号走 `IconCatalog`/`AppleSymbolNames`、缓存热路径颜色/符号图/`DarkAqua`；同步清理 `NativeMainLayoutAcceptance` / `NativeAnalysisAcceptance` / `NativeToolbarAcceptance` / `NativeToolsAcceptance` 中写死的令牌值（`68`/`90`/`135`/`150`/`44`/`8`/`10`/`20`/`880`/`720`）。
  - **M4B iOS·iPadOS (`PhotoViewer.iOS/Native/`)**：
    - 从 `iOSNativeRootViewController.cs` 拆出布局与探针协调器、键盘/菜单控制器、覆盖层/导航协调器；
    - 修复底行探针漏项、`_photo` 底色统一 `ColorViewerBackground`、`SharePhotoOption` 走 `ShowToast`、`Dispose` 释放完整；合并 `iOSGlassButtonGroup` 与 `iOSPhoneCommandGroup` 共用胶囊底座；清除 `IsCommandAvailable` 永真与 `Console.Write*` 残留；
    - 统一调用共享 `FitAspect`/`BandThickness`/`ControlContentWidth`/`ShotTimeText`，全面令牌化硬编码与评分 SF Symbols，无障碍中文迁入 `Strings`；同步清理 `iOSNativeLayoutCheck` / `iOSNativeFormCheck` / `iOSNativeRatingControlCheck` 中写死的令牌值与派生常数。
  - **M4C Windows (`PhotoViewer.Windows/Native/`)**：
    - 拆解 `WindowsMainWindow.cs`（标题栏/材质桥接/覆盖层/输入协调）、瘦身 `WindowsLayout.cs`（剥离设置/工具尺寸，消除无意义的一对一令牌重命名别名）、将 `WindowsIconMetrics.cs` 明确归入验收边界并移除死方法 `CreateGlassBorderBrush` 与仅验收写回字段；
    - 统一 `WindowsAnalysisTilePanel`/`WindowsDiagnosticTile`/`WindowsFilmstripView` 接入共享 `TileSize`/`TileOffset`/`FitAspect`/`CenterOffset`/`FilmstripAnimation`；
    - 消除热路径 `new FontFamily`/`new SolidColorBrush`/`new Line` 分配；标题栏按钮文案迁入 `Strings`、时间格式走 `ShotTimeText`；清理历史“非 XAML 工程”误判注释、`W-M*` 标号与过期步进注释；同步让 `WindowsNativeAcceptance` 等验收直接基于 `DesignTokens` 与共享几何断言。
  - **M4D Android (`PhotoViewer.Android/Native/`)**：
    - 从生产构建排除/迁移 `AndroidGlassBackdropPrototype.cs`（仅保留给历史检查或退役）；
    - 拆分 `AndroidPhoneChrome.cs`（6 类按职责拆文件）与 `AndroidNativeRootView.cs`（拆出菜单/弹窗协调、覆盖层布局、材质失效订阅）；
    - 统一 `FromToken`（收归 `AndroidUiTheme`）、合并三套字形绘制逻辑、清理 `iconFont:false`/`_touchSlop`/`DetailFrameView`/`LongClick` 死代码、消除双重 G2 轮廓维护与 `AndroidUiTheme`/`colors.xml` 脱节；
    - 接入共享 `RatingPopupLayout.Pitch` 与令牌，统一硬编码色值/字号/间距/焦环，读屏文案迁入 `Strings`，清除 `(A3)`/`(A5)` 阶段号与自相矛盾注释；同步清理 `AndroidNativeChecks.Form` / `.Layout` / `.Rating` 中的写死令牌值与原型依赖检查。
- **验收**：每端完成即跑本机可验证矩阵（macOS 9 套原生验收、iOS 模拟器构建与套件、Android 双版构建、`WindowsTypeCheck` 双版、双版 `CoreContractCheck`；Windows 本机实机验收标注待 Windows 环境复跑）。

### Phase 5：Web 参考壳对齐与全端回归收尾
- **目标**：使 Web 参考壳重新成为严格、纯净的规范可执行基线。
- **里程碑**：
  - **M5.1**：`dom.js` 改读 `tokenUnits`；清理死导出/死类/旧兼容分支/`app.js` 布局双算；补齐手机横屏控制栏安全区、共享几何边界容差与事件监听收口；消除 CSS/JS 硬编码与 `picker.css` 跨语义借用；清理 `main.js:82-84` 矛盾注释及全仓数字注释；同步改造 `PhotoViewer.Web/tests/layout.test.js`、`filmscroll.test.js`、`viewport.test.js`、`navigation.test.js`、`rating.test.js` 与 `src/checks/index.js` 残留硬编码（如 `L3683` `-1px`），全部改由 `tokens` 推导期望值。
  - **M5.2**：全量运行 `generate-design-tokens.py --check`、`generate-icons.py --check`、`generate-strings.py --check`、`check-ui-ssot.py`、Web `tests/` + `?check=all` + `compare-layout-geometry.py`、四端构建与回归；同步更新 `Design/status.md` 与受影响目录的 `AGENTS.md`。

---

## 5. 环境与验证边界说明

- **当前工作机（macOS）可直接实跑**：
  - 全部 Python 生成器与静态检查脚本；
  - 双版 `CoreContractCheck`、`SettingsDefaultsCheck`、`ColorTestTool`、`WindowsTypeCheck`；
  - `PhotoViewer.Mac` 双版构建与原生验收套件；
  - `PhotoViewer.iOS` 模拟器双版构建与检查套件；
  - `PhotoViewer.Android` 双版构建（及模拟器，若已启动）；
  - `PhotoViewer.Web` Node 单元测试、`?check=all` 与几何导出比对。
- **需在 Windows 环境补验**：`PhotoViewer.Windows` 实际运行态与 `--pv-native-smoke` / `--pv-native-color`（本机通过 `WindowsTypeCheck` 保证双版 C# 编译零错）。

---

## 6. 执行与验收记录（2026-12-18 全部 Phase 0–5 完成）

| 阶段 | 提交 | 核心交付 | 验收结论 |
|---|---|---|---|
| **Phase 0** | `a7fb639e` | 升级 `generate-design-tokens.py` 输出 `tokenUnits`；`dom.js` 改读 `tokenUnits`；新增 `Tools/check-ui-ssot.py`（6 项门禁 + `--self-test`） | 生成器与 `--self-test` 全绿；Web 399/399 PASS；基线违规 402 项 |
| **Phase 1** | `f192fc0c` | `tokens.json` 死令牌/冗余覆写/元数据收口、合并 `menu.android.*`→`menu.mobile.*`、收口 `input.focus.ring.offset=-2`、`Design/` 规范纠偏与 315 处内联数值清零 | `token-schema`/`platforms-table`/`doc-token-refs`/`doc-inline-values` 全 0 违规；四端双版 0 错误 |
| **Phase 2** | `cbe4fc0f` | `PhotoViewer.Shared/` 全面令牌化并退役旧 `MainScreenLayout` 筛选方法与 3 个历史筛选令牌；`Tools/CoreContractCheck/` 13 个 UI 几何检查单信源化 | `CoreContractCheck` UI 几何 **834 PASS / 0 FAIL**；双版构建 0 警告 0 错误 |
| **Phase 3** | `a228dd2d` | 全部已审批缺陷与跨端对齐（U-01–U-10、D-01–D-08）及 `Design/platforms.md` 差异登记 | 四端双版 0 警告 0 错误；Web 399/399 PASS |
| **Phase 4 前置** | `456df9b2` | `Design/strings/` 补齐 `window.*`、`hint.zoomIndicator*`、`toolbar.exifBlockAccessibility` 并重生成 `Strings.g.cs` / `strings.g.js` | `generate-strings.py --check`（509 令牌 / 58 受护文件）全绿 |
| **Phase 4 M4C (Windows)** | `d1fe9a8f` | 拆解 `WindowsMainWindow.cs` 为 5 文件；`WindowsLayout.cs` 由 626 行瘦身至 24 行；清热路径分配、死方法、`W-M*` 标号与验收单信源化 | `WindowsTypeCheck` 双版 0 警告 0 错误（实机 `--pv-native-smoke` 待 Windows 机补验） |
| **Phase 5 M5.1 (Web)** | `b22e663a` | 消除 `app.js` 布局双算、死代码与 CSS/JS 硬编码；手机横屏补安全区；单测与 `checks/index.js` 单信源化 | `node --test PhotoViewer.Web/tests/*.test.js` **399/399 PASS** |
| **Phase 4 M4A (macOS)** | `d1951ec9` | 拆解 `MacMainWindow.cs` 为 5 文件；补 `Dispose` 解绑、合并 `MacScroll.ClampOffset` 与 `PassThrough*`、热路径缓存、共享几何/令牌接入与验收单信源化 | `PhotoViewer.Mac` 双版 0 警告 0 错误 |
| **Phase 4 M4D (Android)** | `cab1b1be` | 退役阶段 0 废弃原型；拆 `AndroidPhoneChrome.cs` 与 `AndroidNativeRootView.cs`；接入 `MotionImageZoomDuration` 与全套令牌；14 处阶段标号清零 | `PhotoViewer.Android` 双版 0 警告 0 错误；`hygiene-stage-labels` 全仓 0 违规 |
| **Phase 4 M4B (iOS)** | `3725aa92` | 拆解 `iOSNativeRootViewController.cs` 为 4 文件；修复底行探针漏项、统一背景/胶囊底座/Toast/Dispose；清 `Console.Write*` 与 Avalonia 残留；检查套件单信源化 | `PhotoViewer.iOS` 双版 0 警告 0 错误 |
| **Phase 5 M5.2 收尾** | 终版提交 | 退役最后一个零引用死令牌 `toolbar.rating.button.size`；按 macOS 26 实机验收登记 `dropdown.anchorGap@macos = 8`；修复 macOS 短列表 `MacFilmstripLayout.CollectionViewContentSize` 双加 `EdgePadding` 缺陷与 `VerifyClearStarColor` 选中态色值断言；同步各端 `AGENTS.md` | `check-ui-ssot.py` **6/6 PASS（0 违规，402 → 0）**；全量生成器 `--check` PASS；四端双版全依赖编译 0 警告 0 错误；`SettingsDefaultsCheck` ALL PASS；`CoreContractCheck` UI 几何 834/834 PASS；Web 399/399 PASS；macOS `--pv-native-input` PASS（截图类原生套件需交互桌面屏幕录制权限，layout/toolbar/filmstrip/analysis/similarity 的全部非截图逻辑与几何断言均已实机通过） |
