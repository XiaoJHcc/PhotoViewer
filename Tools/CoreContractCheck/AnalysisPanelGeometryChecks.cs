using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// ANALYSIS-02 / ANALYSIS-03：分析栏瓦片圆角（与胶片卡片缩略图区域圆角一致）、1pt 通用描边、
/// 30% 纯黑底色、外描边同心轮廓与左上角圆角矩形标签两档样式及同心关系。
/// </summary>
internal static class AnalysisPanelGeometryChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("分析栏瓦片外观与标签同心几何（ANALYSIS-02/03）");

        c.True("瓦片内容区圆角 8 与胶片卡片大小两档缩略图区圆角完全一致",
            Near(AnalysisPanelGeometry.TileInnerCornerRadius, 8)
            && Near(AnalysisPanelGeometry.TileInnerCornerRadius, DesignTokens.FilmThumbCornerRadius)
            && Near(AnalysisPanelGeometry.TileInnerCornerRadius, DesignTokens.FilmCardSmallThumbCornerRadius),
            $"inner={AnalysisPanelGeometry.TileInnerCornerRadius}, largeThumb={DesignTokens.FilmThumbCornerRadius}, smallThumb={DesignTokens.FilmCardSmallThumbCornerRadius}");

        c.True("外描边 1pt 且采用通用分隔描边令牌 color.divider，底色为 30% 纯黑（#4D000000）",
            Near(AnalysisPanelGeometry.TileBorderWidth, 1)
            && DesignTokens.ColorDivider == 0xFF333333u
            && DesignTokens.ColorAnalysisTileBackground == 0x4D000000u,
            $"border={AnalysisPanelGeometry.TileBorderWidth}, divider=0x{DesignTokens.ColorDivider:X8}, bg=0x{DesignTokens.ColorAnalysisTileBackground:X8}");

        c.True("1pt 外描边外轮廓圆角 9 = 内容区圆角 8 + 外描边 1",
            Near(AnalysisPanelGeometry.TileCornerRadius, 9)
            && Near(AnalysisPanelGeometry.TileInnerCornerRadius + AnalysisPanelGeometry.TileBorderWidth,
                AnalysisPanelGeometry.TileCornerRadius),
            $"inner={AnalysisPanelGeometry.TileInnerCornerRadius}, border={AnalysisPanelGeometry.TileBorderWidth}, outer={AnalysisPanelGeometry.TileCornerRadius}");

        c.True("左上角圆角矩形标签三级严格同心：圆角 6 + 间距 2 = 内容圆角 8，+ 外描边 1 = 外轮廓 9",
            Near(AnalysisPanelGeometry.BadgeInset, 2)
            && Near(AnalysisPanelGeometry.BadgeOuterOffset, 3)
            && Near(AnalysisPanelGeometry.BadgeCornerRadius, 6)
            && Near(AnalysisPanelGeometry.BadgeCornerRadius + AnalysisPanelGeometry.BadgeInset,
                AnalysisPanelGeometry.TileInnerCornerRadius)
            && Near(AnalysisPanelGeometry.BadgeCornerRadius + AnalysisPanelGeometry.BadgeInset + AnalysisPanelGeometry.TileBorderWidth,
                AnalysisPanelGeometry.TileCornerRadius),
            $"badgeR={AnalysisPanelGeometry.BadgeCornerRadius}, inset={AnalysisPanelGeometry.BadgeInset}, border={AnalysisPanelGeometry.TileBorderWidth}, inner={AnalysisPanelGeometry.TileInnerCornerRadius}, outer={AnalysisPanelGeometry.TileCornerRadius}");

        var wide = AnalysisPanelGeometry.BadgeStyle(compact: false);
        var compact = AnalysisPanelGeometry.BadgeStyle(compact: true);
        c.True("大布局标签正常档（字号 12、内边距 6/2、间距 2、圆角 6）",
            Near(wide.FontSize, 12) && Near(wide.PaddingX, 6) && Near(wide.PaddingY, 2)
            && Near(wide.Inset, 2) && Near(wide.CornerRadius, 6),
            $"wide={wide}");
        c.True("小布局标签偏小档（字号 9、内边距 4/2、间距 2、圆角 6）且严格小于大布局",
            Near(compact.FontSize, 9) && Near(compact.PaddingX, 4) && Near(compact.PaddingY, 2)
            && Near(compact.Inset, 2) && Near(compact.CornerRadius, 6)
            && compact.FontSize < wide.FontSize,
            $"compact={compact}");

        c.True("瓦片边长与槽位偏移公式不变（1200×7 → 161，首槽 10，步长 169）",
            Near(AnalysisPanelGeometry.TileSize(1200, 7), 161)
            && Near(AnalysisPanelGeometry.TileOffset(0, 161), 10)
            && Near(AnalysisPanelGeometry.TileOffset(1, 161), 179),
            $"size={AnalysisPanelGeometry.TileSize(1200, 7)}, o0={AnalysisPanelGeometry.TileOffset(0, 161)}, o1={AnalysisPanelGeometry.TileOffset(1, 161)}");
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= Epsilon;
}
