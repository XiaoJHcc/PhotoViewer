# PhotoViewer.Shared — 跨壳共享源（B4 / 几何与命令表）

## 定位与上游链接

`PhotoViewer.Shared/` 属 **B4 层**跨壳纯源目录（不是独立 csproj/程序集），命名空间统一 `PhotoViewer.Shared`。由 `PhotoViewer.Mac`、`PhotoViewer.iOS`、`PhotoViewer.Android`、`PhotoViewer.Windows` 四个原生头工程与 `Tools/CoreContractCheck`（以及 `Tools/WindowsTypeCheck`）以 `<Compile Include="..\PhotoViewer.Shared\**\*.cs"/>` 链接编译，并以 `<Using Include="PhotoViewer.Shared"/>` 引入命名空间；只包含纯几何、布局与输入命令表（`InputCommandMap`、`ToolbarCommandState`、`IconCatalog.g.cs`）。

后台分层与边界：[docs/backend-architecture.md](../docs/backend-architecture.md) · [00-architecture.md](../Design/backend/00-architecture.md)（ARCH-04） · 平台差异见 [platforms.md](../Design/platforms.md)。
设计口径：[shell.md](../Design/spec/shell.md) SHELL · [film.md](../Design/spec/film.md) FILM · [toolbar.md](../Design/spec/toolbar.md) TOOLBAR
[filter.md](../Design/spec/filter.md) FILTER · [rating.md](../Design/spec/rating.md) RATING · [image.md](../Design/spec/image.md) IMAGE
[input.md](../Design/spec/input.md) INPUT · [analysis.md](../Design/spec/analysis.md) ANALYSIS · [similarity.md](../Design/spec/similarity.md) SIM
[tools.md](../Design/spec/tools.md) TOOLS。

## 代码索引

| 文件 | 职责 |
|---|---|
| [GlobalUsings.cs](GlobalUsings.cs) | 为 Android 头补齐 `System` 与 `System.Collections.Generic` 全局 using。 |
| [PhotoViewport.cs](PhotoViewport.cs) | `PhotoViewport` 视口数学；API 清单与语义见 [IMAGE-01/02/05](../Design/spec/image.md)。 |
| [PhotoSwipeGesture.cs](PhotoSwipeGesture.cs) | `PhotoSwipeGesture` 适应态横/竖轻扫翻页判定（INPUT-06）。 |
| [TrackpadGesture.cs](TrackpadGesture.cs) | `TrackpadSwipeSession`（触控板适应态双指单次轻扫阶段/流式状态机）与 `ModifierWheelAccumulator`（修饰键精确滚动连续缩放与步长累积，INPUT-03/04/06）。 |
| [NavigationIndicatorGeometry.cs](NavigationIndicatorGeometry.cs) | IMAGE-06 导航图宽/紧凑形态样式、高倍率最小视觉框与四角同心圆角。 |
| [PhotoRenderSnap.cs](PhotoRenderSnap.cs) | 适应态绘制矩形物理整像素吸附与边缘夹取（IMAGE-03）。 |
| [MainScreenLayout.cs](MainScreenLayout.cs) | 主屏分区常量、主轴长度与两向分区矩形。 |
| [ShellPaneLayout.cs](ShellPaneLayout.cs) | SHELL-01/11 宽形态分区：栏位背景/内容、分隔线、主图、分析栏与工具区八矩形。 |
| [FilmstripGeometry.cs](FilmstripGeometry.cs) | FILM-02 大档胶片栏几何与 `FilmstripAnimation`：可见范围、缓出曲线。 |
| [FilmCardGeometry.cs](FilmCardGeometry.cs) | FILM-05 两档卡片的底板尺寸、间距、选档与可见范围。 |
| [FilmCardNameLayout.cs](FilmCardNameLayout.cs) | FILM-05 两档卡片文件名主体与行内格式标签（完整/按组合选择的紧凑标签）自适应排版。 |
| [ControlBarLayout.cs](ControlBarLayout.cs) | `ControlBarGroupKind` 控制栏业务分组类型枚举，供 `ToolbarFlowLayout` 与四端控制栏复用。 |
| [RatingSourcesLayout.cs](RatingSourcesLayout.cs) | RATING-04 来源浮窗几何：星排槽位、条目/浮窗尺寸、方向解析与落位夹取。 |
| [RatingControlGeometry.cs](RatingControlGeometry.cs) | RATING-07 星级控件几何：形态、六格槽位、取值带、弹窗方向与夹取。 |
| [RatingGesture.cs](RatingGesture.cs) | RATING-07 星级手势状态机：起手预览、移动、抬手提交、取消回滚。 |
| [RatingPopupLayout.cs](RatingPopupLayout.cs) | RATING-07 星级弹窗排版：步长收窄、横竖胶囊、卡片与来源条目。 |
| [ToolbarFlowLayout.cs](ToolbarFlowLayout.cs) | TOOLBAR-01/02 控制栏流式排布：分组尺寸、换行、行内居中与交叉轴拉伸。 |
| [FilmSideGeometry.cs](FilmSideGeometry.cs) | SHELL-09/FILM-07/FILTER-07 左侧栏末端几何：栏宽、列表 X 与末端对齐。 |
| [ToolRegionGeometry.cs](ToolRegionGeometry.cs) | SHELL-09/12 工具区几何：共同外边距、接缝间距、控制列宽与居中起点。 |
| [ExifBlockGeometry.cs](ExifBlockGeometry.cs) | TOOLBAR-05 EXIF 块：横排与无衬底纵排的项目尺寸和矩形。 |
| [WideFilterLayout.cs](WideFilterLayout.cs) | FILTER-07 桌面宽形态筛选：三枚独立紧凑胶囊、单胶囊回退与列布局双行单胶囊。 |
| [MobileFilterLayout.cs](MobileFilterLayout.cs) | FILTER-07 移动宽形态筛选/更多合体：两段与行/列布局。 |
| [TitleBarLayout.cs](TitleBarLayout.cs) | SHELL-02 桌面标题栏判定：筛选挖空与窗口控制器相交时回退常驻。 |
| [AnalysisPanelGeometry.cs](AnalysisPanelGeometry.cs) | ANALYSIS-03/05 分析栏瓦片：边长、主轴槽位与独立面板交叉轴。 |
| [SimilarityPanelGeometry.cs](SimilarityPanelGeometry.cs) | SIM-07 相似面板几何：最小尺寸、内边距与从胶片栏右侧切出的宽度。 |
| [ExifTableGeometry.cs](ExifTableGeometry.cs) | TOOLS-03 EXIF 详情 7 列：Tag ID 列、2:2:3 文本列与分隔线几何（取 `exiftable.*` 令牌）。 |
| [TextureCacheGeometry.cs](TextureCacheGeometry.cs) | CACHE-08 GPU 最近纹理窗口：当前 + 前后各 3 张，共 7 份，四端渲染宿主共用。 |
| [RecentTextureCache.cs](RecentTextureCache.cs) | CACHE-08 平台中立 GPU 最近纹理缓存状态机：当前纹理、弱引用最近 LRU、空纹理复用池、字节记账与压力修剪。 |
| [InputCommandMap.cs](InputCommandMap.cs) | INPUT-05 手势→命令查询：`CommandForGesture`、`IsCommandKnown`、`IsRepeatable`。 |
| [ToolbarCommandState.cs](ToolbarCommandState.cs) | TOOLBAR-12 三类有状态命令的共享启用态判定。 |
| [IconCatalog.g.cs](IconCatalog.g.cs) | `Design/icons.json` 生成的语义 ID、SF Symbols、Fluent 码位与墨迹边界。 |
| [ScreenForm.cs](ScreenForm.cs) | SHELL-07 主屏形态判定：宽 / 手机竖屏 / 手机横屏。 |
| [PhoneScreenLayout.cs](PhoneScreenLayout.cs) | SHELL-08–12 手机槽位几何：竖横屏槽位、栏背景、胶片停靠与主图避让。 |
| [OcclusionAvoidance.cs](OcclusionAvoidance.cs) | SHELL-10/11 角部硬件遮挡顺栏主轴避让与主图适应区兜底。 |

## 本模块硬约束

- 只允许纯 C#（`double` 数学、记录、静态表），新增文件必须同时通过四个头编译；AppKit、UIKit、Android、Windows 类型与 UI 框架依赖留在各 head。
- 坐标一律用「点」：Apple 用逻辑点，Android 把 dp 当点（`BackingScale = DisplayMetrics.Density`）；物理 100% 见 [IMAGE-01](../Design/spec/image.md)。
- 改动共享几何后复跑 Mac / iOS / Android 原生验收；Windows 通过 `Tools/WindowsTypeCheck` 类型检查与原生冒烟。
- 生成物 [IconCatalog.g.cs](IconCatalog.g.cs) 只由 `Design/icons.json` 与 `Tools/generate-icons.py` 重建，不手改。
- 几何与命令表先对照上列设计 ID；本文件只列 API 与语义，不复述 spec 规则。
