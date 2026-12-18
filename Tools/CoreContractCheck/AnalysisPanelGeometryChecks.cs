using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// ANALYSIS-02 / ANALYSIS-03 / TOOLS-05：分析栏瓦片圆角（与 EXIF 区域圆角一致）、1pt 全透明占位外描边、
/// 30% 纯黑底色、外描边同心轮廓、左上角圆角矩形标签两档样式及同心关系、诊断内容原比例 letterbox 几何。
/// </summary>
internal static class AnalysisPanelGeometryChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("分析栏瓦片外观与标签同心几何（ANALYSIS-02/03）");

        c.True("大/小两档瓦片内容区圆角（12 / 10）与对应主屏形态 EXIF 区域圆角完全一致",
            Near(AnalysisPanelGeometry.TileInnerCornerRadius, 12)
            && Near(AnalysisPanelGeometry.TileInnerCornerRadius, ExifBlockGeometry.CornerRadius)
            && Near(AnalysisPanelGeometry.CompactTileInnerCornerRadius, 10)
            && Near(AnalysisPanelGeometry.CompactTileInnerCornerRadius, ExifBlockGeometry.CompactCornerRadius),
            $"wideInner={AnalysisPanelGeometry.TileInnerCornerRadius}/{ExifBlockGeometry.CornerRadius}, compactInner={AnalysisPanelGeometry.CompactTileInnerCornerRadius}/{ExifBlockGeometry.CompactCornerRadius}");

        c.True("外描边 1pt 常态全透明占位（#00000000），底色为 30% 纯黑（#4D000000）",
            Near(AnalysisPanelGeometry.TileBorderWidth, 1)
            && DesignTokens.ColorAnalysisTileBorder == 0x00000000u
            && DesignTokens.ColorAnalysisTileBackground == 0x4D000000u,
            $"border={AnalysisPanelGeometry.TileBorderWidth}, borderColor=0x{DesignTokens.ColorAnalysisTileBorder:X8}, bg=0x{DesignTokens.ColorAnalysisTileBackground:X8}");

        var wideTile = AnalysisPanelGeometry.TileStyle(compact: false);
        var compactTile = AnalysisPanelGeometry.TileStyle(compact: true);
        c.True("两档 1pt 外描边外轮廓圆角严格 = 内容区圆角 + 1（大 13 / 小 11）",
            Near(wideTile.OuterCornerRadius, 13)
            && Near(wideTile.InnerCornerRadius + wideTile.BorderWidth, wideTile.OuterCornerRadius)
            && Near(compactTile.OuterCornerRadius, 11)
            && Near(compactTile.InnerCornerRadius + compactTile.BorderWidth, compactTile.OuterCornerRadius),
            $"wide={wideTile}, compact={compactTile}");

        var wide = AnalysisPanelGeometry.BadgeStyle(compact: false);
        var compact = AnalysisPanelGeometry.BadgeStyle(compact: true);
        c.True("大布局标签定高 20 / 圆角 8（保留圆角矩形）/ 间距 4 / 外偏 5，三级严格同心（8+4=12，+1=13）",
            Near(wide.FontSize, 12) && Near(wide.Height, 20) && Near(wide.PaddingX, 6)
            && Near(wide.Inset, 4) && Near(wide.OuterOffset, 5) && Near(wide.CornerRadius, 8)
            && wide.CornerRadius < wide.Height / 2.0
            && Near(wide.CornerRadius + wide.Inset, wideTile.InnerCornerRadius)
            && Near(wide.CornerRadius + wide.OuterOffset, wideTile.OuterCornerRadius),
            $"wide={wide}");
        c.True("小布局标签定高 16 / 圆角 8（胶囊）/ 间距 2 / 外偏 3，三级严格同心（8+2=10，+1=11）",
            Near(compact.FontSize, 9) && Near(compact.Height, 16) && Near(compact.PaddingX, 4)
            && Near(compact.Inset, 2) && Near(compact.OuterOffset, 3) && Near(compact.CornerRadius, 8)
            && Near(compact.CornerRadius, compact.Height / 2.0)
            && Near(compact.CornerRadius + compact.Inset, compactTile.InnerCornerRadius)
            && Near(compact.CornerRadius + compact.OuterOffset, compactTile.OuterCornerRadius)
            && compact.FontSize < wide.FontSize,
            $"compact={compact}");

        var landscape = AnalysisPanelGeometry.FitAspect(10, 20, 120, 120, 1.5);
        var portrait = AnalysisPanelGeometry.FitAspect(10, 20, 120, 120, 2.0 / 3.0);
        var fallback = AnalysisPanelGeometry.FitAspect(0, 0, 100, 100, double.NaN);
        c.True("诊断内容原比例 letterbox：横图满宽上下留边、竖图满高左右留边、非法比例回退 1:1",
            Near(landscape.X, 10) && Near(landscape.Y, 40) && Near(landscape.Width, 120) && Near(landscape.Height, 80)
            && Near(portrait.X, 30) && Near(portrait.Y, 20) && Near(portrait.Width, 80) && Near(portrait.Height, 120)
            && Near(fallback.X, 0) && Near(fallback.Y, 0) && Near(fallback.Width, 100) && Near(fallback.Height, 100),
            $"landscape={landscape}, portrait={portrait}, fallback={fallback}");

        c.True("瓦片边长与槽位偏移公式不变（1200×7 → 161，首槽 10，步长 169）",
            Near(AnalysisPanelGeometry.TileSize(1200, 7), 161)
            && Near(AnalysisPanelGeometry.TileOffset(0, 161), 10)
            && Near(AnalysisPanelGeometry.TileOffset(1, 161), 179),
            $"size={AnalysisPanelGeometry.TileSize(1200, 7)}, o0={AnalysisPanelGeometry.TileOffset(0, 161)}, o1={AnalysisPanelGeometry.TileOffset(1, 161)}");
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= Epsilon;
}
