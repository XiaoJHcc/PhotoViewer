using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>分析瓦片左上角圆角矩形标签按主屏形态解析出的样式参数（ANALYSIS-02，逻辑点）。</summary>
/// <param name="FontSize">标签与占位文字字号。</param>
/// <param name="PaddingX">标签左右内边距。</param>
/// <param name="PaddingY">标签上下内边距。</param>
/// <param name="Inset">标签相对瓦片 1 点外描边内侧的间距。</param>
/// <param name="CornerRadius">标签四角圆角（与瓦片外框严格同心）。</param>
public readonly record struct AnalysisBadgeStyle(
    double FontSize,
    double PaddingX,
    double PaddingY,
    double Inset,
    double CornerRadius);

/// <summary>
/// 分析栏的平台中立几何（设计见 ANALYSIS-02 / ANALYSIS-03）：
/// 正方形瓦片边长 = <c>floor((可用主轴长度 − 20 − 8×(n−1)) / n)</c>，从主轴内边距 10 起排、间距 8，
/// 卡片内容区圆角与胶片卡片缩略图区域圆角一致（8），外围 1 点外描边后外轮廓圆角 9（仍落于瓦片布局盒内），
/// 左上角圆角矩形标签位于内容区内缩 2 点处、四角同心圆角 6（6 + 2 = 8、8 + 1 = 9），字号与内边距按主屏形态分大/小两档。
/// <see cref="CrossSize"/> 给出独立分析栏的默认交叉轴尺寸；共同工具区取 <see cref="ToolRegionGeometry"/>，
/// 手机竖屏由宿主使用行内间距。宿主视图负责把结果落到原生瓦片 frame。
/// </summary>
public static class AnalysisPanelGeometry
{
    /// <summary>瓦片四周内边距（<c>analysis.panel.padding</c>）。</summary>
    public const double Padding = DesignTokens.AnalysisPanelPadding;
    /// <summary>瓦片间距（<c>analysis.tile.spacing</c>）。</summary>
    public const double Spacing = DesignTokens.AnalysisTileSpacing;
    /// <summary>瓦片外描边外轮廓圆角（<c>analysis.tile.cornerRadius</c> = 9，= 内容区圆角 8 + 外描边 1）。</summary>
    public const double TileCornerRadius = DesignTokens.AnalysisTileCornerRadius;
    /// <summary>瓦片外描边厚度（<c>analysis.tile.border.width</c> = 1）。</summary>
    public const double TileBorderWidth = DesignTokens.AnalysisTileBorderWidth;
    /// <summary>瓦片内容区圆角（<c>analysis.tile.innerCornerRadius</c> = 8，同胶片卡片缩略图区域圆角）。</summary>
    public const double TileInnerCornerRadius = DesignTokens.AnalysisTileInnerCornerRadius;
    /// <summary>左上角圆角矩形标签相对内容区边缘（内描边）的间距（<c>analysis.badge.inset</c> = 2）。</summary>
    public const double BadgeInset = DesignTokens.AnalysisBadgeInset;
    /// <summary>左上角圆角矩形标签相对瓦片外轮廓边缘的偏移（描边厚度 + 标签间距 = 3）。</summary>
    public const double BadgeOuterOffset = TileBorderWidth + BadgeInset;
    /// <summary>左上角圆角矩形标签四角同心圆角（<c>analysis.badge.cornerRadius</c> = 6）。</summary>
    public const double BadgeCornerRadius = DesignTokens.AnalysisBadgeCornerRadius;

    /// <summary>大布局（宽形态与工具窗口诊断页）标签样式。</summary>
    public static readonly AnalysisBadgeStyle WideBadge = new(
        FontSize: DesignTokens.AnalysisBadgeFontSize,
        PaddingX: DesignTokens.AnalysisBadgePaddingX,
        PaddingY: DesignTokens.AnalysisBadgePaddingY,
        Inset: BadgeInset,
        CornerRadius: BadgeCornerRadius);

    /// <summary>小布局（手机形态）标签样式。</summary>
    public static readonly AnalysisBadgeStyle CompactBadge = new(
        FontSize: DesignTokens.AnalysisBadgeCompactFontSize,
        PaddingX: DesignTokens.AnalysisBadgeCompactPaddingX,
        PaddingY: DesignTokens.AnalysisBadgeCompactPaddingY,
        Inset: BadgeInset,
        CornerRadius: BadgeCornerRadius);

    /// <summary>按主屏形态返回左上角圆角矩形标签样式（<paramref name="compact"/> 对应手机形态）。</summary>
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
}
