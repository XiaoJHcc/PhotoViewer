using PhotoViewer.Core.Design;
using PhotoViewer.Shared;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 原生壳几何与配色常量(唯一来源)。
/// 数值优先引用共享几何(<see cref="FilmstripGeometry"/>/<see cref="SimilarityPanelGeometry"/>/
/// <see cref="ExifTableGeometry"/>/<see cref="AnalysisPanelGeometry"/>/<see cref="NavigationIndicatorGeometry"/>)与 <see cref="DesignTokens"/>;
/// 主屏分区、筛选与控制栏几何直接取 <see cref="ShellPaneLayout"/>、<see cref="WideFilterLayout"/>、<see cref="ToolbarFlowLayout"/>；Windows 专属口径(标题栏、设置/工具窗口)
/// 仍留在这里。harness 与实现都从这里取值，避免断言与实现一起漂移。
/// </summary>
internal static class WindowsLayout
{
    // ===== 胶片条 =====

    /// <summary>胶片条滚动区最小高度(FILM-04 带宽:卡片 135 + 顶 10 + 底 10 = 155)。</summary>
    public const double FilmstripMinHeight = DesignTokens.FilmBandHeight;

    /// <summary>胶片条列表左内边距。</summary>
    public const double FilmstripPadLeft = FilmstripGeometry.HorizontalPadding;

    /// <summary>胶片条列表上内边距。</summary>
    public const double FilmstripPadTop = FilmstripGeometry.TopPadding;

    /// <summary>胶片条列表右内边距。</summary>
    public const double FilmstripPadRight = FilmstripGeometry.HorizontalPadding;

    /// <summary>胶片条列表下内边距。</summary>
    public const double FilmstripPadBottom = FilmstripGeometry.BottomPadding;

    /// <summary>卡片实际宽度(卡片即实际可见矩形;步进见 <see cref="CardPitchHorizontal"/>)。</summary>
    public const double CardWidth = DesignTokens.FilmCardWidth;

    /// <summary>卡片实际高度(卡片即实际可见矩形;步进见 <see cref="CardPitchVertical"/>)。</summary>
    public const double CardHeight = DesignTokens.FilmCardHeight;

    /// <summary>相邻卡片沿主轴的显式间距。</summary>
    public const double CardSpacing = DesignTokens.FilmCardSpacing;

    /// <summary>卡片底板圆角。</summary>
    public const double CardCornerRadius = DesignTokens.FilmCardCornerRadius;

    /// <summary>卡片上、左、右三侧相对缩略图的等宽内缩。</summary>
    public const double CardThumbInset = DesignTokens.FilmCardThumbInset;

    /// <summary>缩略图方形边长。</summary>
    public const double ThumbnailSize = DesignTokens.FilmThumbSize;

    /// <summary>缩略图圆角。</summary>
    public const double ThumbnailCornerRadius = DesignTokens.FilmThumbCornerRadius;

    /// <summary>卡片文件名文本宽(与缩略图同宽,在卡片内水平居中)。</summary>
    public const double CardNameWidth = DesignTokens.FilmCardNameWidth;

    /// <summary>卡片文件名字号(行高见 <see cref="CardNameHeight"/>)。</summary>
    public const double CardNameFontSize = DesignTokens.FilmCardNameFontSize;

    /// <summary>卡片文件名行高。</summary>
    public const double CardNameHeight = DesignTokens.FilmCardNameHeight;

    /// <summary>卡片文件名顶端相对卡片顶边的距离。</summary>
    public const double CardNameY = DesignTokens.FilmCardNameY;

    /// <summary>卡片第二行宽度(日期/相似度条)。</summary>
    public const double CardSecondLineWidth = DesignTokens.FilmCardSecondLineWidth;

    /// <summary>卡片第二行行高(日期/相似度条)。</summary>
    public const double CardSecondLineHeight = DesignTokens.FilmCardSecondLineHeight;

    /// <summary>卡片第二行顶端相对卡片顶边的距离。</summary>
    public const double CardSecondLineY = DesignTokens.FilmCardSecondLineY;

    /// <summary>卡片第二行字号。</summary>
    public const double CardSecondLineFontSize = DesignTokens.FilmCardSecondLineFontSize;

    /// <summary>卡片星级按钮边长。</summary>
    public const double CardStarSize = DesignTokens.FilmCardStarSize;

    /// <summary>卡片星级行顶端相对卡片顶边的距离。</summary>
    public const double CardStarY = DesignTokens.FilmCardStarY;

    /// <summary>卡片星级字号。</summary>
    public const double CardStarFontSize = DesignTokens.FilmCardStarFontSize;

    /// <summary>抖动徽标边长。</summary>
    public const double ShakeBadgeSize = DesignTokens.FilmCardBadgeSize;

    /// <summary>抖动徽标圆角。</summary>
    public const double ShakeBadgeCornerRadius = DesignTokens.FilmCardBadgeCornerRadius;

    /// <summary>抖动徽标贴缩略图右上角的内缩。</summary>
    public const double ShakeBadgeInset = DesignTokens.FilmCardBadgeInset;

    /// <summary>抖动徽标字号。</summary>
    public const double ShakeBadgeFontSize = DesignTokens.FilmCardBadgeFontSize;

    /// <summary>横向卡片步进(卡片宽 90 + 显式间距 6)。</summary>
    public const double CardPitchHorizontal = FilmstripGeometry.CardWidth + FilmstripGeometry.Spacing;

    /// <summary>纵向卡片步进(卡片高 135 + 显式间距 6)。</summary>
    public const double CardPitchVertical = FilmstripGeometry.CardHeight + FilmstripGeometry.Spacing;

    // ===== 评分来源浮窗 =====

    /// <summary>来源浮窗星排的评分按钮边长(RATING-04)。</summary>
    public const double RatingButtonSize = DesignTokens.ToolbarRatingButtonSize;

    // ===== 主图区提示 =====

    /// <summary>空首屏提示最大宽度。</summary>
    public const double HintMaxWidth = DesignTokens.ImageHintMaxWidth;

    /// <summary>提示块左右最小留白。</summary>
    public const double HintInset = DesignTokens.ImageHintInset;

    /// <summary>空首屏提示标题字号。</summary>
    public const double HintTitleFontSize = DesignTokens.ImageHintTitleFontSize;

    /// <summary>空首屏提示标题行高。</summary>
    public const double HintTitleLineHeight = DesignTokens.ImageHintTitleLineHeight;

    /// <summary>空首屏提示副标题字号。</summary>
    public const double HintDetailFontSize = DesignTokens.ImageHintDetailFontSize;

    /// <summary>空首屏提示副标题行高。</summary>
    public const double HintDetailLineHeight = DesignTokens.ImageHintDetailLineHeight;

    /// <summary>空首屏提示标题与副标题的行盒间距。</summary>
    public const double HintRowGap = DesignTokens.ImageHintRowGap;

    /// <summary>空首屏副标题中分隔字两侧的留白。</summary>
    public const double HintSeparatorGap = DesignTokens.ImageHintSeparatorGap;

    // ===== 增强预览计算中(IMAGE-07) =====

    /// <summary>“计算中…”药丸宽。</summary>
    public const double BusyPillWidth = DesignTokens.ImageBusyWidth;

    /// <summary>“计算中…”药丸高。</summary>
    public const double BusyPillHeight = DesignTokens.ImageBusyHeight;

    /// <summary>“计算中…”药丸圆角。</summary>
    public const double BusyPillCornerRadius = DesignTokens.ImageBusyCornerRadius;

    /// <summary>“计算中…”药丸距主图区底边距离。</summary>
    public const double BusyPillBottomOffset = DesignTokens.ImageBusyBottomOffset;

    // ===== 缩放指示器(导航图) =====

    /// <summary>导航图缩略图样式(宽形态,IMAGE-06;尺寸、圆角、线宽与字号取自共享几何)。</summary>
    public static readonly NavigationIndicatorStyle NavigatorStyle = NavigationIndicatorGeometry.Wide;

    /// <summary>导航图长边(缩放指示器缩略图上限)。</summary>
    public const double NavigatorLongEdge = DesignTokens.NavLongEdge;

    /// <summary>导航图距主图适应区右下角的边距。</summary>
    public const double NavigatorMargin = DesignTokens.NavMargin;

    /// <summary>导航图可见框与百分比文字色(IMAGE-06:白色)。</summary>
    public static readonly Color NavigatorFrameForeground = Token(DesignTokens.ColorNavFrame);

    /// <summary>导航图底部渐暗保护层底端色(IMAGE-06)。</summary>
    public static readonly Color NavigatorScrim = Token(DesignTokens.ColorNavScrim);

    // ===== 窗口内状态提示(星级写回失败等可见反馈,FILM-06) =====

    /// <summary>状态提示字号。</summary>
    public const double StatusToastFontSize = DesignTokens.StatusToastFontSize;

    /// <summary>状态提示水平内边距。</summary>
    public const double StatusToastPaddingX = DesignTokens.StatusToastPaddingX;

    /// <summary>状态提示垂直内边距。</summary>
    public const double StatusToastPaddingY = DesignTokens.StatusToastPaddingY;

    /// <summary>状态提示圆角。</summary>
    public const double StatusToastCornerRadius = DesignTokens.StatusToastCornerRadius;

    /// <summary>状态提示距主图区底边的距离。</summary>
    public const double StatusToastBottomMargin = DesignTokens.StatusToastBottomMargin;

    /// <summary>状态提示与其他底部状态元素的叠放间距。</summary>
    public const double StatusToastStackGap = DesignTokens.StatusToastStackGap;

    /// <summary>状态提示与“计算中”药丸同时可见时的底边距（药丸底距 + 药丸高 + 叠放间距）。</summary>
    public const double StatusToastStackMargin =
        DesignTokens.ImageBusyBottomOffset + DesignTokens.ImageBusyHeight + DesignTokens.StatusToastStackGap;

    /// <summary>状态提示最大宽(FILM-06:min(500, 可用宽))。</summary>
    public const double StatusToastMaxWidth = DesignTokens.StatusToastMaxWidth;

    /// <summary>状态提示停留时长(毫秒)。</summary>
    public const double StatusToastMilliseconds = DesignTokens.MotionStatusToastDuration;

    /// <summary>状态提示底色(深灰,略高于卡片底色以便在照片上可读)。</summary>
    public static readonly Color StatusToastBackground = Token(DesignTokens.ColorStatusToastBackground, DesignTokens.ColorStatusToastBackgroundAlpha);

    /// <summary>状态提示文字色(FILM-06:白字,灰字在 #222 上不足 AA)。</summary>
    public static readonly Color StatusToastForeground = Token(DesignTokens.ColorStatusToastForeground);

    // ===== 窗口 =====

    /// <summary>默认窗口宽。</summary>
    public const double DefaultWindowWidth = DesignTokens.ShellWindowDefaultWidth;

    /// <summary>默认窗口高。</summary>
    public const double DefaultWindowHeight = DesignTokens.ShellWindowDefaultHeight;

    /// <summary>最小窗口宽。</summary>
    public const double MinWindowWidth = DesignTokens.ShellWindowMinWidth;

    /// <summary>最小窗口高。</summary>
    public const double MinWindowHeight = DesignTokens.ShellWindowMinHeight;

    // ===== 悬停标题栏(SHELL-02) =====

    /// <summary>标题栏覆盖层高,同时也是自绘窗口按钮外框高。</summary>
    public const double TitleBarHeight = DesignTokens.ShellTitlebarHeight;

    /// <summary>指针进入窗口顶部该高度内才显示标题栏。</summary>
    public const double TitleBarHotZoneHeight = DesignTokens.ShellTitlebarHotzoneHeight;

    /// <summary>自绘窗口按钮外框宽(按钮紧贴窗口顶边与右缘,彼此无间距)。</summary>
    public const double TitleBarButtonWidth = DesignTokens.ShellTitlebarButtonWidth;

    /// <summary>自绘窗口按钮的 Segoe Fluent Icons 字形字号。</summary>
    public const double TitleBarButtonGlyphSize = DesignTokens.ShellTitlebarButtonGlyphSize;

    /// <summary>标题栏应用图标边长(取自 <c>icon.ico</c> 按当前 DPI 匹配的 PNG 帧)。</summary>
    public const double TitleBarIconSize = 16;

    /// <summary>标题栏应用图标距左缘;与列布局筛选胶囊、胶片卡片左缘对齐。</summary>
    public const double TitleBarIconLeftInset = DesignTokens.FilterMargin;

    /// <summary>标题栏应用图标与标题文字之间的间距。</summary>
    public const double TitleBarIconTextGap = 8;

    /// <summary>标题文字距标题栏左缘(图标前导 + 图标 + 间距)。</summary>
    public const double TitleBarTitleLeftInset = TitleBarIconLeftInset + TitleBarIconSize + TitleBarIconTextGap;

    /// <summary>标题文字距窗口按钮组的尾部留白;与列布局筛选胶囊右缘对齐。</summary>
    public const double TitleBarTrailingInset = TitleBarIconLeftInset;

    /// <summary>标题文字可用宽低于该值就整体隐藏(尾部截断已无可读内容)。</summary>
    public const double TitleBarTitleMinWidth = 60;

    /// <summary>标题栏亚克力背板的高斯模糊标准差(与 WinUI 亚克力主题画刷同值,DIP)。</summary>
    public const double TitleBarBackdropBlurAmount = DesignTokens.ShellTitlebarBackdropBlurAmount;

    /// <summary>
    /// 主图区段与 XAML 亚克力段交界处两侧各自的渐变宽度(DIP,2σ):两边各从自己的背板结果渐变到同一个接缝值。
    /// </summary>
    public const double TitleBarBackdropSeamWidth = TitleBarBackdropBlurAmount * 2;

    /// <summary>关闭按钮悬停底色(Win11 系统 caption 关闭按钮同值,字形转白)。</summary>
    public static readonly Color TitleBarCloseHover = Token(DesignTokens.ColorTitlebarCloseHover);

    /// <summary>关闭按钮按下底色(悬停色 90% 不透明)。</summary>
    public static readonly Color TitleBarClosePressed = Token(DesignTokens.ColorTitlebarClosePressed);

    // ===== 相似聚类面板 =====

    /// <summary>相似聚类面板外框底色(<c>color.sim.panel.background</c>)。</summary>
    public static readonly Color SimilarityPanelBackground = Token(DesignTokens.ColorSimPanelBackground);

    /// <summary>相似聚类面板外框描边(<c>color.sim.panel.border</c>)。</summary>
    public static readonly Color SimilarityPanelBorder = Token(DesignTokens.ColorSimPanelBorder);

    /// <summary>相似聚类面板最小宽度。</summary>
    public const double SimilarityMinWidth = SimilarityPanelGeometry.MinWidth;

    /// <summary>相似聚类面板最小高度。</summary>
    public const double SimilarityMinHeight = SimilarityPanelGeometry.MinHeight;

    /// <summary>相似聚类列布局固定面板宽。</summary>
    public const double SimilarityPanelWidth = SimilarityPanelGeometry.PanelWidth;

    /// <summary>相似聚类面板外边距。</summary>
    public const double SimilarityPanelMargin = SimilarityPanelGeometry.Margin;

    /// <summary>面板四周描边厚度。</summary>
    public const double SimilarityPanelBorderWidth = SimilarityPanelGeometry.BorderWidth;

    /// <summary>相似聚类面板说明/占位字号。</summary>
    public const double SimilarityCaptionFontSize = 11;

    /// <summary>相似聚类"未提取"等说明文字色(<c>color.sim.caption</c>)。</summary>
    public static readonly Color SimilarityCaptionForeground = Token(DesignTokens.ColorSimCaption);

    /// <summary>相似聚类占位文字色(<c>color.sim.placeholder</c>)。</summary>
    public static readonly Color SimilarityPlaceholderForeground = Token(DesignTokens.ColorSimPlaceholder);

    /// <summary>提取按钮宽(与卡片 90 对齐)。</summary>
    public const double SimilarityActionWidth = DesignTokens.SimActionWidth;

    /// <summary>提取按钮/进度条高。</summary>
    public const double SimilarityActionHeight = DesignTokens.SimActionHeight;

    /// <summary>提取按钮/进度条圆角。</summary>
    public const double SimilarityActionCornerRadius = DesignTokens.SimActionCornerRadius;

    /// <summary>提取按钮字号。</summary>
    public const double SimilarityActionFontSize = 11;

    /// <summary>动作区两行内容的间距。</summary>
    public const double SimilarityActionSpacing = DesignTokens.SimDockSpacing;

    /// <summary>提取按钮底色(<c>color.sim.action.background</c>)。</summary>
    public static readonly Color SimilarityActionBackground = Token(DesignTokens.ColorSimActionBackground);

    /// <summary>提取按钮描边(<c>color.sim.action.border</c>)。</summary>
    public static readonly Color SimilarityActionBorder = Token(DesignTokens.ColorSimActionBorder);

    /// <summary>提取按钮文字色(<c>color.sim.action.foreground</c>)。</summary>
    public static readonly Color SimilarityActionForeground = Token(DesignTokens.ColorSimActionForeground);

    /// <summary>提取按钮悬停底色(<c>color.sim.action.hover</c>)。</summary>
    public static readonly Color SimilarityActionHover = Token(DesignTokens.ColorSimActionHover);

    /// <summary>提取按钮按下底色。</summary>
    public static readonly Color SimilarityActionPressed = Token(DesignTokens.ColorSimActionPressed);

    /// <summary>提取进度条前景(<c>color.sim.progress</c>)。</summary>
    public static readonly Color SimilarityProgressForeground = Token(DesignTokens.ColorSimProgress);

    /// <summary>提取进度文字字号。</summary>
    public const double SimilarityProgressFontSize = 10;

    /// <summary>相似聚类错误文字字号。</summary>
    public const double SimilarityErrorFontSize = 10;

    /// <summary>相似聚类错误文字色(<c>color.sim.error</c>)。</summary>
    public static readonly Color SimilarityErrorForeground = Token(DesignTokens.ColorSimError);

    /// <summary>相似聚类错误文字最大宽度。</summary>
    public const double SimilarityErrorMaxWidth = DesignTokens.SimErrorMaxWidth;

    // ===== 分析栏 =====

    /// <summary>分析栏内边距(<c>analysis.panel.padding</c>)。</summary>
    public const double AnalysisPadding = AnalysisPanelGeometry.Padding;

    /// <summary>分析栏瓦片间距(<c>analysis.tile.spacing</c>)。</summary>
    public const double AnalysisSpacing = AnalysisPanelGeometry.Spacing;

    /// <summary>瓦片外框描边厚度。</summary>
    public const double AnalysisTileBorderThickness = DesignTokens.AnalysisTileBorderWidth;

    /// <summary>瓦片外框圆角(内容不带自己的圆角,圆角只来自外框裁切)。</summary>
    public const double AnalysisTileCornerRadius = DesignTokens.AnalysisTileCornerRadius;

    /// <summary>瓦片药丸标签相对内描边边缘的间距。</summary>
    public const double AnalysisBadgeInset = DesignTokens.AnalysisBadgeInset;

    /// <summary>瓦片药丸标签四角圆角(与瓦片外框严格同心)。</summary>
    public const double AnalysisBadgeCornerRadius = DesignTokens.AnalysisBadgeCornerRadius;

    /// <summary>瓦片药丸标签左右内边距。</summary>
    public const double AnalysisBadgePaddingX = DesignTokens.AnalysisBadgePaddingX;

    /// <summary>瓦片药丸标签固定高度（文字垂直居中）。</summary>
    public const double AnalysisBadgeHeight = DesignTokens.AnalysisBadgeHeight;

    /// <summary>瓦片药丸标签字号。</summary>
    public const double AnalysisLabelFontSize = DesignTokens.AnalysisBadgeFontSize;

    /// <summary>瓦片占位文字字号。</summary>
    public const double AnalysisPlaceholderFontSize = DesignTokens.AnalysisBadgeFontSize;

    /// <summary>瓦片底部说明文字字号(工具页使用;分析栏不设说明)。</summary>
    public const double AnalysisCaptionFontSize = DesignTokens.AnalysisCaptionFontSize;

    /// <summary>瓦片底部说明文字色(<c>color.analysis.caption</c>)。</summary>
    public static readonly Color AnalysisCaptionForeground = Token(DesignTokens.ColorAnalysisCaption);

    /// <summary>准星单臂长度。</summary>
    public const double AnalysisCrosshairArm = DesignTokens.AnalysisCrosshairArm;

    /// <summary>细节预览与主图联动绿框的描边厚度(<c>analysis.highlight.thickness</c>)。</summary>
    public const double AnalysisHighlightThickness = DesignTokens.AnalysisHighlightThickness;

    /// <summary>抖动矢量场位图的每格像素(32 格 × 8 = 256,便于看清箭头)。</summary>
    public const int AnalysisShakeCellPixels = 8;

    /// <summary>分析栏隐藏回退计算前的延迟(<c>motion.analysis.fallback.delay</c>)。</summary>
    public const int AnalysisFallbackDelayMilliseconds = DesignTokens.MotionAnalysisFallbackDelay;

    /// <summary>分析栏直方图取样的长边上限(直方图形状与分辨率无关,避免整幅转换)。</summary>
    public const int AnalysisHistogramSampleLongEdge = (int)DesignTokens.AnalysisHistogramSampleLongEdge;

    /// <summary>诊断瓦片位图的长边像素(网格最近邻放大到可读尺寸,另一向按照片比例收)。</summary>
    public const int AnalysisDiagnosticLongEdge = (int)DesignTokens.AnalysisDiagnosticLongEdge;

    /// <summary>分析栏瓦片底色(<c>color.analysis.tile.background</c>)。</summary>
    public static readonly Color AnalysisTileBackground = Token(DesignTokens.ColorAnalysisTileBackground);

    /// <summary>分析栏瓦片外框描边(<c>color.analysis.tile.border</c>，全透明占位 1 点描边)。</summary>
    public static readonly Color AnalysisTileBorder = Token(DesignTokens.ColorAnalysisTileBorder);

    /// <summary>瓦片药丸标签底色(<c>color.analysis.badge.background</c>)。</summary>
    public static readonly Color AnalysisLabelBackground = Token(DesignTokens.ColorAnalysisBadgeBackground);

    /// <summary>瓦片药丸标签文字色(<c>color.analysis.badge.foreground</c>)。</summary>
    public static readonly Color AnalysisLabelForeground = Token(DesignTokens.ColorAnalysisBadgeForeground);

    /// <summary>瓦片占位文字色(<c>color.analysis.placeholder</c>)。</summary>
    public static readonly Color AnalysisPlaceholderForeground = Token(DesignTokens.ColorAnalysisPlaceholder);

    /// <summary>细节预览联动绿框色(<c>color.analysis.highlight</c>)。</summary>
    public static readonly Color AnalysisHighlightStroke = Token(DesignTokens.ColorAnalysisHighlight);

    /// <summary>准星线条色。</summary>
    public static readonly Color AnalysisCrosshairStroke = Token(DesignTokens.ColorAnalysisCrosshair);

    // ===== 配色 =====

    /// <summary>分隔线与控件描边。</summary>
    public static readonly Color Divider = Token(DesignTokens.ColorDivider);

    /// <summary>观片区底色。</summary>
    public static readonly Color ViewerBackground = Token(DesignTokens.ColorViewerBackground);

    /// <summary>胶片卡片底色(<c>color.film.card.background</c>)。</summary>
    public static readonly Color BlockBackground = Token(DesignTokens.ColorFilmCardBackground);

    /// <summary>当前项胶片卡片底色(<c>color.film.card.selected.background</c>)。</summary>
    public static readonly Color CardSelectedBackground = Token(DesignTokens.ColorFilmCardSelectedBackground);

    /// <summary>边栏内横排 EXIF 块的浅白半透叠色(<c>color.toolbar.exif.overlay</c>)。</summary>
    public static readonly Color ExifBlockBackground = Token(DesignTokens.ColorToolbarExifOverlay);

    /// <summary>未选中卡片缩略图槽底色。</summary>
    public static readonly Color ThumbnailWell = Token(DesignTokens.ColorFilmThumbnailWell);

    /// <summary>选中卡片缩略图槽底色。</summary>
    public static readonly Color ThumbnailSelectedWell = Token(DesignTokens.ColorFilmThumbnailSelectedWell);

    /// <summary>抖动徽标底色(橙)。</summary>
    public static readonly Color ShakeBadgeBackground = Token(DesignTokens.ColorFilmShakeBadge);

    /// <summary>评分金色(已评分)。</summary>
    public static readonly Color StarOn = Token(DesignTokens.ColorStarOn);

    /// <summary>评分灰色(未评分)。</summary>
    public static readonly Color StarOff = Token(DesignTokens.ColorStarOff);

    /// <summary>清零评分字形颜色(<c>color.star.clear</c>)。</summary>
    public static readonly Color StarClear = Token(DesignTokens.ColorStarClear);

    /// <summary>星级冲突警示三角颜色(RATING-04)。</summary>
    public static readonly Color StarConflict = Token(DesignTokens.ColorStarConflict);

    /// <summary>命令按钮底色。</summary>
    public static readonly Color CommandButtonBackground = Token(DesignTokens.ColorToolbarCommandBackground);

    public static readonly Color MainButtonFill = Token(
        DesignTokens.ColorToolbarButtonTint, DesignTokens.ShellGlassButtonTintOpacityWindows);

    /// <summary>命令按钮描边。</summary>
    public static readonly Color CommandButtonBorder = Token(DesignTokens.ColorToolbarCommandBorder);

    /// <summary>启用态命令图标色(TOOLBAR-12：系统蓝)。</summary>
    public static readonly Color CommandActiveForeground = Token(DesignTokens.ColorToolbarCommandActiveForeground);

    /// <summary>命令按钮悬停描边。</summary>
    public static readonly Color CommandButtonHoverBorder = Token(DesignTokens.ColorToolbarCommandHoverBorder);

    /// <summary>评分按钮悬停底色。</summary>
    public static readonly Color RatingHoverBackground = Token(DesignTokens.ColorToolbarRatingHoverBackground);

    /// <summary>评分按钮按下底色。</summary>
    public static readonly Color RatingPressedBackground = Token(DesignTokens.ColorToolbarRatingPressedBackground);

    /// <summary>禁用控件的内容不透明度；底色与描边保持常态。</summary>
    public const double DisabledContentAlpha = DesignTokens.ColorToolbarDisabledContentAlpha;

    /// <summary>提示标题文字色。</summary>
    public static readonly Color HintTitleForeground = Token(DesignTokens.ColorTextPrimary);

    /// <summary>提示副标题文字色。</summary>
    public static readonly Color HintDetailForeground = Token(DesignTokens.ColorTextSecondary);

    /// <summary>空态副标题分隔字的三级文字色。</summary>
    public static readonly Color HintDetailSeparatorForeground = Token(DesignTokens.ColorTextTertiary);

    /// <summary>卡片第二行柱状进度槽底色(<c>color.film.card.secondLine.track</c>)。</summary>
    public static readonly Color SecondLineTrack = Token(DesignTokens.ColorFilmCardSecondLineTrack);

    /// <summary>卡片第二行柱状进度填充(<c>color.film.card.secondLine.fill</c>)。</summary>
    public static readonly Color SecondLineFill = Token(DesignTokens.ColorFilmCardSecondLineFill);

    /// <summary>卡片文件名与第二行默认文字色。</summary>
    public static readonly Color CardNameForeground = Token(DesignTokens.ColorFilmCardName);

    /// <summary>当前项文件名与第二行文字色。</summary>
    public static readonly Color CardSelectedNameForeground = Token(DesignTokens.ColorFilmCardSelectedName);

    /// <summary>大档选中卡片点亮星与冲突三角的投影色(<c>color.film.card.selected.starShadow</c>)。</summary>
    public static readonly Color CardSelectedStarShadow = Token(DesignTokens.ColorFilmCardSelectedStarShadow);

    /// <summary>EXIF 标签文字色。</summary>
    public static readonly Color ExifLabelForeground = Token(DesignTokens.ColorTextSecondary);

    /// <summary>EXIF 数值文字色。</summary>
    public static readonly Color ExifValueForeground = Token(DesignTokens.ColorTextPrimary);

    // ===== 设置窗口(W-M5) =====

    /// <summary>设置窗口默认宽。</summary>
    public const double SettingsWindowWidth = 960;

    /// <summary>设置窗口默认高。</summary>
    public const double SettingsWindowHeight = 720;

    /// <summary>设置窗口最小宽。</summary>
    public const double SettingsWindowMinWidth = 720;

    /// <summary>设置窗口最小高。</summary>
    public const double SettingsWindowMinHeight = 560;

    /// <summary>设置窗口左侧分类栏宽(Win11 设置页左栏口径,窗口 960 DIP 下留足内容宽)。</summary>
    public const double SettingsNavWidth = 240;

    /// <summary>设置窗口标题栏高度。</summary>
    public const double SettingsTitleBarHeight = 48;

    /// <summary>
    /// 设置/工具窗口标题栏图标的标称字号：WinUI <c>TitleBar</c> 模板的图标槽是 16 点 <c>Viewbox(PART_Icon)</c>，
    /// 字号必须让 1.2 em 排版框（15.6 DIP）落在槽内，否则模板按槽等比缩放（16 点字形会被静默缩到 0.83）。
    /// 取与主图菜单、分类图标同一标称值；槽放不下才是模板缩放的原因，不是把字号调大能解决的。
    /// </summary>
    public const double WindowTitleIconFontSize = DesignTokens.MenuIconFontSize;

    /// <summary>设置/工具窗口分类图标的标称字号：与主图菜单同一名义字号，排版框 15.6 DIP 落在 16 DIP 图标槽内。</summary>
    public const double WindowNavIconFontSize = DesignTokens.MenuIconFontSize;

    /// <summary>
    /// 设置/工具窗口分类图标槽边长：<c>NavigationViewItem</c> 模板的 IconBox（Viewbox）高度，同时作为字形元素的
    /// 显式宽高，模板不会再把字形缩到槽高。
    /// </summary>
    public const double WindowNavIconSlot = DesignTokens.MenuIconSize;

    /// <summary>设置页内容最大宽(窗口变宽时不铺满)。</summary>
    public const double SettingsPageMaxWidth = 800;

    /// <summary>设置页内容左右留白。</summary>
    public const double SettingsPagePadding = 36;

    /// <summary>设置页内容顶部留白。</summary>
    public const double SettingsPageTopPadding = 28;

    /// <summary>设置卡片圆角(Win11 control radius)。</summary>
    public const double SettingsCardCornerRadius = 4;

    /// <summary>相邻卡片间距。</summary>
    public const double SettingsCardGap = 4;

    /// <summary>分组之间的间距。</summary>
    public const double SettingsSectionGap = 24;

    /// <summary>可排序列表单行行高。</summary>
    public const double SettingsListRowHeight = 48;

    /// <summary>可排序列表含副标题行高。</summary>
    public const double SettingsListRowHeightTall = 60;

    /// <summary>快捷键录制按钮宽度。</summary>
    public const double SettingsHotkeyButtonWidth = 120;

    /// <summary>快捷键录制按钮高度(Win11 控件高度)。</summary>
    public const double SettingsHotkeyButtonHeight = 32;

    /// <summary>数值输入框宽度。</summary>
    public const double SettingsNumberBoxWidth = 140;

    /// <summary>行标题与描述之间的间距。</summary>
    public const double SettingsCardDescriptionGap = 2;

    /// <summary>滑块行右侧数值文本宽度。</summary>
    public const double SettingsSliderValueWidth = 72;

    // ===== 工具窗口 =====

    /// <summary>工具窗口默认宽(与设置窗口同口径)。</summary>
    public const double ToolsWindowWidth = DesignTokens.ToolsWindowDefaultWidthWindows;

    /// <summary>工具窗口默认高(与设置窗口同口径)。</summary>
    public const double ToolsWindowHeight = DesignTokens.ToolsWindowDefaultHeightWindows;

    /// <summary>工具窗口最小宽(EXIF 7 列表格在 720 下会折断英文单词,抬到 800)。</summary>
    public const double ToolsWindowMinWidth = DesignTokens.ToolsWindowMinWidthWindows;

    /// <summary>工具窗口最小高。</summary>
    public const double ToolsWindowMinHeight = DesignTokens.ToolsWindowMinHeightWindows;

    /// <summary>工具页 7 列表格的 Tag ID 列宽(<c>exiftable.id.width</c>)。</summary>
    public const double ToolsTableIdWidth = ExifTableGeometry.IdColumnWidth;

    /// <summary>工具页表格的单元格左右内边距。</summary>
    public const double ToolsTableCellPaddingX = ExifTableGeometry.CellPaddingX;

    /// <summary>工具页表格的单元格上下内边距。</summary>
    public const double ToolsTableCellPaddingY = ExifTableGeometry.CellPaddingY;

    /// <summary>工具页表格值列最多显示行数(值列超出三行截断)。</summary>
    public const int ToolsValueMaxLines = ExifTableGeometry.ValueMaxLines;

    /// <summary>DINO 诊断瓦片网格的列间距与行间距。</summary>
    public const double ToolsTileSpacing = AnalysisPanelGeometry.Spacing;

    /// <summary>把 <c>0xAARRGGBB</c> 设计令牌转换为 WinUI 颜色。</summary>
    /// <param name="argb">令牌颜色。</param>
    /// <returns>WinUI 颜色。</returns>
    internal static Color Token(uint argb) => Color.FromArgb(
        (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>把设计令牌颜色按不透明度叠加为自己(替代令牌里的独立 alpha 值)。</summary>
    /// <param name="argb">令牌颜色。</param>
    /// <param name="alpha">0–1 的不透明度。</param>
    /// <returns>带目标不透明度的 WinUI 颜色。</returns>
    private static Color Token(uint argb, double alpha) => Color.FromArgb(
        (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255),
        (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
