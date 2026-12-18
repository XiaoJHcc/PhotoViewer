using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>分析瓦片外框按主屏形态解析出的圆角与描边参数（ANALYSIS-02，逻辑点）。</summary>
/// <param name="OuterCornerRadius">含 1 点外描边占位的外轮廓圆角（大 13 / 小 11）。</param>
/// <param name="InnerCornerRadius">外描边内侧内容区圆角（大 12 / 小 10，与对应形态 EXIF 块圆角一致）。</param>
/// <param name="BorderWidth">外描边占位厚度（1）。</param>
public readonly record struct AnalysisTileStyle(
    double OuterCornerRadius,
    double InnerCornerRadius,
    double BorderWidth);

/// <summary>分析瓦片左上角定高标签按主屏形态解析出的样式参数（ANALYSIS-02，逻辑点）。</summary>
/// <param name="FontSize">标签与占位文字字号。</param>
/// <param name="Height">标签固定高度（大 20 / 小 16，文字垂直居中）。</param>
/// <param name="PaddingX">标签左右内边距。</param>
/// <param name="Inset">标签相对瓦片 1 点外描边内侧的间距（大 4 / 小 2）。</param>
/// <param name="CornerRadius">标签四角圆角（大小两档均为 8：大档呈圆角矩形，小档呈全圆角胶囊，与卡片圆角严格同心）。</param>
public readonly record struct AnalysisBadgeStyle(
    double FontSize,
    double Height,
    double PaddingX,
    double Inset,
    double CornerRadius)
{
    /// <summary>标签相对瓦片外轮廓边缘的偏移（1 点外描边占位 + 内容区内缩间距：大 5 / 小 3）。</summary>
    public double OuterOffset => AnalysisPanelGeometry.TileBorderWidth + Inset;
}

/// <summary>
/// 分析栏的平台中立几何（设计见 ANALYSIS-02 / ANALYSIS-03）：
/// 正方形瓦片边长 = <c>floor((可用主轴长度 − 20 − 8×(n−1)) / n)</c>，从主轴内边距 10 起排、间距 8，
/// 外围保留 1 点全透明外描边占位（仍落于瓦片布局盒内），圆角与定高标签按主屏形态分大/小两档并严格同心：
/// 大布局内容圆角 12（同宽形态 EXIF 圆角）、外轮廓 13、标签定高 20 / 圆角 8 / 间距 4（圆角矩形）；
/// 小布局内容圆角 10（同手机形态 EXIF 圆角）、外轮廓 11、标签定高 16 / 圆角 8 / 间距 2（胶囊）。
/// <see cref="CrossSize"/> 给出独立分析栏的默认交叉轴尺寸；共同工具区取 <see cref="ToolRegionGeometry"/>，
/// 手机竖屏由宿主使用行内间距。宿主视图负责把结果落到原生瓦片 frame。
/// </summary>
public static class AnalysisPanelGeometry
{
    /// <summary>瓦片四周内边距（<c>analysis.panel.padding</c>）。</summary>
    public const double Padding = DesignTokens.AnalysisPanelPadding;
    /// <summary>瓦片间距（<c>analysis.tile.spacing</c>）。</summary>
    public const double Spacing = DesignTokens.AnalysisTileSpacing;
    /// <summary>大布局瓦片外描边外轮廓圆角（<c>analysis.tile.cornerRadius</c> = 13，= 内容区圆角 12 + 外描边 1）。</summary>
    public const double TileCornerRadius = DesignTokens.AnalysisTileCornerRadius;
    /// <summary>小布局（手机形态）瓦片外描边外轮廓圆角（<c>analysis.tile.compact.cornerRadius</c> = 11，= 内容区圆角 10 + 外描边 1）。</summary>
    public const double CompactTileCornerRadius = DesignTokens.AnalysisTileCompactCornerRadius;
    /// <summary>瓦片外描边厚度（<c>analysis.tile.border.width</c> = 1）。</summary>
    public const double TileBorderWidth = DesignTokens.AnalysisTileBorderWidth;
    /// <summary>大布局瓦片内容区圆角（<c>analysis.tile.innerCornerRadius</c> = 12，同宽形态 EXIF 圆角）。</summary>
    public const double TileInnerCornerRadius = DesignTokens.AnalysisTileInnerCornerRadius;
    /// <summary>小布局（手机形态）瓦片内容区圆角（<c>analysis.tile.compact.innerCornerRadius</c> = 10，同手机形态 EXIF 圆角）。</summary>
    public const double CompactTileInnerCornerRadius = DesignTokens.AnalysisTileCompactInnerCornerRadius;
    /// <summary>大布局标签相对内容区边缘（内描边）的间距（<c>analysis.badge.inset</c> = 4）。</summary>
    public const double BadgeInset = DesignTokens.AnalysisBadgeInset;
    /// <summary>小布局（手机形态）标签相对内容区边缘的间距（<c>analysis.badge.compact.inset</c> = 2）。</summary>
    public const double CompactBadgeInset = DesignTokens.AnalysisBadgeCompactInset;
    /// <summary>大布局标签相对瓦片外轮廓边缘的偏移（描边厚度 + 标签间距 = 5）。</summary>
    public const double BadgeOuterOffset = TileBorderWidth + BadgeInset;
    /// <summary>小布局（手机形态）标签相对瓦片外轮廓边缘的偏移（描边厚度 + 标签间距 = 3）。</summary>
    public const double CompactBadgeOuterOffset = TileBorderWidth + CompactBadgeInset;
    /// <summary>大布局标签固定高度（<c>analysis.badge.height</c> = 20）。</summary>
    public const double BadgeHeight = DesignTokens.AnalysisBadgeHeight;
    /// <summary>小布局（手机形态）标签固定高度（<c>analysis.badge.compact.height</c> = 16）。</summary>
    public const double CompactBadgeHeight = DesignTokens.AnalysisBadgeCompactHeight;
    /// <summary>左上角标签四角圆角（<c>analysis.badge.cornerRadius</c> = 8）。</summary>
    public const double BadgeCornerRadius = DesignTokens.AnalysisBadgeCornerRadius;

    /// <summary>大布局（宽形态与工具窗口诊断页）瓦片外框样式。</summary>
    public static readonly AnalysisTileStyle WideTile = new(
        OuterCornerRadius: TileCornerRadius,
        InnerCornerRadius: TileInnerCornerRadius,
        BorderWidth: TileBorderWidth);

    /// <summary>小布局（手机形态）瓦片外框样式。</summary>
    public static readonly AnalysisTileStyle CompactTile = new(
        OuterCornerRadius: CompactTileCornerRadius,
        InnerCornerRadius: CompactTileInnerCornerRadius,
        BorderWidth: TileBorderWidth);

    /// <summary>按主屏形态返回瓦片外框圆角与描边样式（<paramref name="compact"/> 对应手机形态）。</summary>
    public static AnalysisTileStyle TileStyle(bool compact) => compact ? CompactTile : WideTile;

    /// <summary>大布局（宽形态与工具窗口诊断页）标签样式。</summary>
    public static readonly AnalysisBadgeStyle WideBadge = new(
        FontSize: DesignTokens.AnalysisBadgeFontSize,
        Height: BadgeHeight,
        PaddingX: DesignTokens.AnalysisBadgePaddingX,
        Inset: BadgeInset,
        CornerRadius: BadgeCornerRadius);

    /// <summary>小布局（手机形态）标签样式。</summary>
    public static readonly AnalysisBadgeStyle CompactBadge = new(
        FontSize: DesignTokens.AnalysisBadgeCompactFontSize,
        Height: CompactBadgeHeight,
        PaddingX: DesignTokens.AnalysisBadgeCompactPaddingX,
        Inset: CompactBadgeInset,
        CornerRadius: BadgeCornerRadius);

    /// <summary>按主屏形态返回左上角标签样式（<paramref name="compact"/> 对应手机形态）。</summary>
    public static AnalysisBadgeStyle BadgeStyle(bool compact) => compact ? CompactBadge : WideBadge;

    /// <summary>按可用主轴长度算正方形瓦片边长。</summary>
    /// <param name="availableMain">主轴可用长度（行布局为面板宽，列布局为面板高）。</param>
    /// <param name="count">瓦片数。</param>
    /// <returns>瓦片边长，至少 1。</returns>
    public static double TileSize(double availableMain, int count, double padding = Padding)
    {
        int n = Math.Max(1, count);
        double usable = Math.Max(0, availableMain - padding * 2 - Spacing * (n - 1));
        return Math.Max(1, Math.Floor(usable / n));
    }

    /// <summary>交叉轴尺寸（瓦片边长 + 两侧内边距）。</summary>
    /// <param name="availableMain">主轴可用长度。</param>
    /// <param name="count">瓦片数。</param>
    /// <returns>需为面板分配的交叉轴长度。</returns>
    public static double CrossSize(double availableMain, int count) => TileSize(availableMain, count) + Padding * 2;

    /// <summary>第 index 张瓦片沿主轴的起点；从主轴内边距起排，剩余不足一枚的零头留在末端。</summary>
    /// <param name="index">瓦片顺序索引。</param>
    /// <param name="tileSize">瓦片边长。</param>
    /// <returns>主轴起点。</returns>
    public static double TileOffset(int index, double tileSize, double padding = Padding)
        => padding + index * (tileSize + Spacing);

    /// <summary>
    /// 按照片原宽高比（宽/高）在给定容器矩形内居中 letterbox（不裁切、不拉伸，ANALYSIS-02 / TOOLS-05）。
    /// 非正或非有限宽高比按 1:1 处理。
    /// </summary>
    public static LayoutRect FitAspect(double containerX, double containerY, double containerWidth, double containerHeight, double aspectRatio)
    {
        double availW = Math.Max(0, containerWidth);
        double availH = Math.Max(0, containerHeight);
        if (availW <= 0 || availH <= 0) return new LayoutRect(containerX, containerY, 0, 0);
        double ratio = aspectRatio > 0 && !double.IsNaN(aspectRatio) && !double.IsInfinity(aspectRatio)
            ? aspectRatio
            : 1.0;
        double width;
        double height;
        if (availW / availH >= ratio)
        {
            height = availH;
            width = height * ratio;
        }
        else
        {
            width = availW;
            height = width / ratio;
        }
        return new LayoutRect(
            containerX + (availW - width) / 2.0,
            containerY + (availH - height) / 2.0,
            width,
            height);
    }
}
