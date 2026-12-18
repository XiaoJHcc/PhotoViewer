using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// ANALYSIS-02 / ANALYSIS-03 / TOOLS-05：分析栏瓦片圆角（与 EXIF 区域圆角一致）、全透明占位外描边、
/// 纯黑底色取分析背景透明度、外描边同心轮廓、左上角圆角矩形标签两档样式及同心关系、诊断内容原比例 letterbox 几何。
/// </summary>
internal static class AnalysisPanelGeometryChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("分析栏瓦片外观与标签同心几何（ANALYSIS-02/03）");

        c.Equal("瓦片内边距取 analysis.panel.padding 令牌", DesignTokens.AnalysisPanelPadding,
            AnalysisPanelGeometry.Padding);
        c.Equal("瓦片间距取 analysis.tile.spacing 令牌", DesignTokens.AnalysisTileSpacing,
            AnalysisPanelGeometry.Spacing);

        c.True("大/小两档瓦片内容区圆角取对应令牌且与对应主屏形态 EXIF 区域圆角完全一致",
            Near(AnalysisPanelGeometry.TileInnerCornerRadius, DesignTokens.AnalysisTileInnerCornerRadius)
            && Near(AnalysisPanelGeometry.TileInnerCornerRadius, ExifBlockGeometry.CornerRadius)
            && Near(AnalysisPanelGeometry.CompactTileInnerCornerRadius,
                DesignTokens.AnalysisTileCompactInnerCornerRadius)
            && Near(AnalysisPanelGeometry.CompactTileInnerCornerRadius, ExifBlockGeometry.CompactCornerRadius),
            $"wideInner={AnalysisPanelGeometry.TileInnerCornerRadius}/{ExifBlockGeometry.CornerRadius}, compactInner={AnalysisPanelGeometry.CompactTileInnerCornerRadius}/{ExifBlockGeometry.CompactCornerRadius}");

        uint borderColor = DesignTokens.ColorAnalysisTileBorder;
        uint backgroundColor = DesignTokens.ColorAnalysisTileBackground;
        double backgroundAlpha = (backgroundColor >> 24) / 255.0;
        c.True("外描边常态全透明占位、底色为纯黑且透明度取分析背景透明度令牌",
            Near(AnalysisPanelGeometry.TileBorderWidth, DesignTokens.AnalysisTileBorderWidth)
            && (borderColor >> 24) == 0 && (borderColor & 0xFFFFFFu) == 0
            && (backgroundColor & 0xFFFFFFu) == 0
            && Math.Abs(backgroundAlpha - DesignTokens.AnalysisBackgroundAlpha) <= 0.01,
            $"border={AnalysisPanelGeometry.TileBorderWidth}, borderColor=0x{borderColor:X8}, bg=0x{backgroundColor:X8}");

        var wideTile = AnalysisPanelGeometry.TileStyle(compact: false);
        var compactTile = AnalysisPanelGeometry.TileStyle(compact: true);
        c.True("两档外描边外轮廓圆角严格等于内容区圆角加描边厚度",
            Near(wideTile.OuterCornerRadius, DesignTokens.AnalysisTileCornerRadius)
            && Near(wideTile.InnerCornerRadius + wideTile.BorderWidth, wideTile.OuterCornerRadius)
            && Near(compactTile.OuterCornerRadius, DesignTokens.AnalysisTileCompactCornerRadius)
            && Near(compactTile.InnerCornerRadius + compactTile.BorderWidth, compactTile.OuterCornerRadius),
            $"wide={wideTile}, compact={compactTile}");

        var wide = AnalysisPanelGeometry.BadgeStyle(compact: false);
        var compact = AnalysisPanelGeometry.BadgeStyle(compact: true);
        c.True("大布局标签取定高圆角矩形样式并三级严格同心（圆角加内缩等于内容圆角，加外偏等于外轮廓）",
            Near(wide.FontSize, DesignTokens.AnalysisBadgeFontSize)
            && Near(wide.Height, DesignTokens.AnalysisBadgeHeight)
            && Near(wide.PaddingX, DesignTokens.AnalysisBadgePaddingX)
            && Near(wide.Inset, DesignTokens.AnalysisBadgeInset)
            && Near(wide.OuterOffset, wideTile.BorderWidth + wide.Inset)
            && Near(wide.CornerRadius, DesignTokens.AnalysisBadgeCornerRadius)
            && wide.CornerRadius < wide.Height / 2.0
            && Near(wide.CornerRadius + wide.Inset, wideTile.InnerCornerRadius)
            && Near(wide.CornerRadius + wide.OuterOffset, wideTile.OuterCornerRadius),
            $"wide={wide}");
        c.True("小布局标签取全圆角胶囊样式并三级严格同心（圆角加内缩等于内容圆角，加外偏等于外轮廓）",
            Near(compact.FontSize, DesignTokens.AnalysisBadgeCompactFontSize)
            && Near(compact.Height, DesignTokens.AnalysisBadgeCompactHeight)
            && Near(compact.PaddingX, DesignTokens.AnalysisBadgeCompactPaddingX)
            && Near(compact.Inset, DesignTokens.AnalysisBadgeCompactInset)
            && Near(compact.OuterOffset, compactTile.BorderWidth + compact.Inset)
            && Near(compact.CornerRadius, DesignTokens.AnalysisBadgeCornerRadius)
            && Near(compact.CornerRadius, compact.Height / 2.0)
            && Near(compact.CornerRadius + compact.Inset, compactTile.InnerCornerRadius)
            && Near(compact.CornerRadius + compact.OuterOffset, compactTile.OuterCornerRadius)
            && compact.FontSize < wide.FontSize,
            $"compact={compact}");

        double containerX = 10;
        double containerY = 20;
        double containerWidth = 120;
        double containerHeight = 120;
        double landscapeAspect = 1.5;
        var landscape = AnalysisPanelGeometry.FitAspect(containerX, containerY, containerWidth, containerHeight,
            landscapeAspect);
        double expectedLandscapeHeight = containerWidth / landscapeAspect;
        double portraitAspect = 2.0 / 3.0;
        var portrait = AnalysisPanelGeometry.FitAspect(containerX, containerY, containerWidth, containerHeight,
            portraitAspect);
        double expectedPortraitWidth = containerHeight * portraitAspect;
        var fallback = AnalysisPanelGeometry.FitAspect(0, 0, 100, 100, double.NaN);
        c.True("诊断内容原比例 letterbox：横图满宽上下留边、竖图满高左右留边、非法比例回退 1:1",
            Near(landscape.X, containerX) && Near(landscape.Y, containerY + (containerHeight - expectedLandscapeHeight) / 2)
            && Near(landscape.Width, containerWidth) && Near(landscape.Height, expectedLandscapeHeight)
            && Near(portrait.X, containerX + (containerWidth - expectedPortraitWidth) / 2)
            && Near(portrait.Y, containerY) && Near(portrait.Width, expectedPortraitWidth)
            && Near(portrait.Height, containerHeight)
            && Near(fallback.X, 0) && Near(fallback.Y, 0) && Near(fallback.Width, 100) && Near(fallback.Height, 100),
            $"landscape={landscape}, portrait={portrait}, fallback={fallback}");

        const double availableMain = 1200;
        const int tileCount = 7;
        double expectedTileSize = Math.Max(1, Math.Floor(
            (availableMain - AnalysisPanelGeometry.Padding * 2 - AnalysisPanelGeometry.Spacing * (tileCount - 1))
            / tileCount));
        double tileSize = AnalysisPanelGeometry.TileSize(availableMain, tileCount);
        c.True("瓦片边长按可用主轴扣内边距与间距后均分取整，槽位从内边距起按边长加间距推进",
            Near(tileSize, expectedTileSize)
            && Near(AnalysisPanelGeometry.TileOffset(0, tileSize), AnalysisPanelGeometry.Padding)
            && Near(AnalysisPanelGeometry.TileOffset(1, tileSize),
                AnalysisPanelGeometry.Padding + tileSize + AnalysisPanelGeometry.Spacing),
            $"size={tileSize}, o0={AnalysisPanelGeometry.TileOffset(0, tileSize)}, o1={AnalysisPanelGeometry.TileOffset(1, tileSize)}");
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= Epsilon;
}
