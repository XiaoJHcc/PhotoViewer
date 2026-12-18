using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// FILTER-07：移动端宽形态「筛选 / 更多」两段合体的宽度与分段、行布局叠放于主胶片列表右上角（不占上方空间）
/// 与尾端滚动余量、列布局按内容末端对齐（无独立相似聚类开关）。
/// </summary>
internal static class MobileFilterLayoutChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("移动端宽形态筛选合体几何");
        double segment = DesignTokens.ShellGlassButtonSize;
        double groupWidth = FilmCardGeometry.Width(FilmCardTier.Large);
        double segmentWidth = groupWidth / 2;
        double margin = DesignTokens.FilterMargin;
        double overlayTrail = groupWidth + margin * 2;
        double rowTrailingPadding = Math.Max(0, overlayTrail - FilmCardGeometry.MainTrail(FilmCardTier.Large, true));
        c.Equal("合体高取玻璃按钮边长令牌", segment, MobileFilterLayout.Segment);
        c.Equal("合体宽与大档卡片外框同宽", groupWidth, MobileFilterLayout.GroupWidth);
        c.Equal("两段等分合体宽", segmentWidth, MobileFilterLayout.SegmentWidth);
        c.Equal("行布局尾端浮叠占用范围等于合体宽加两侧外边距", overlayTrail,
            MobileFilterLayout.RowOverlayTrailExtent);
        c.Equal("大档行布局主列表尾端附加滚动留白等于浮叠范围减主列表尾内边距", rowTrailingPadding,
            MobileFilterLayout.RowTrailingEdgePadding(FilmCardTier.Large));

        const double rowContentWidth = 1000;
        var row = MobileFilterLayout.Compute(row: true, contentWidth: rowContentWidth, leadingInset: 0);
        c.True("行布局合体叠放于主列表右上角（距顶、距右各取外边距）",
            Near(row.Control.X, rowContentWidth - margin - groupWidth) && Near(row.Control.Y, margin)
            && Near(row.Control.Width, groupWidth) && Near(row.Control.Height, segment), Rect(row.Control));
        c.True("两段沿主轴首尾相接",
            Near(row.Filter.X, 0) && Near(row.Filter.Width, segmentWidth)
            && Near(row.More.X, segmentWidth) && Near(row.More.Width, segmentWidth),
            $"{Rect(row.Filter)} {Rect(row.More)}");
        c.Equal("行布局不占胶片栏上方独立空间，主轴长度为 0", 0d, row.MainLength);
        c.Equal("MainLength 快捷函数与 Compute 一致（行布局为 0）", 0d, MobileFilterLayout.MainLength(true, 20));

        // 相似面板展开后主列表变窄，合体应贴在主列表右上角，不挡相似面板。
        const double rowWithSimContentWidth = 700;
        var rowWithSim = MobileFilterLayout.Compute(row: true, contentWidth: rowWithSimContentWidth, leadingInset: 0);
        c.True("展开相似面板时合体贴主列表右上角、不越过主列表右缘",
            Near(rowWithSim.Control.X, rowWithSimContentWidth - margin - groupWidth)
            && Near(rowWithSim.Control.MaxX, rowWithSimContentWidth - margin), Rect(rowWithSim.Control));

        var narrow = MobileFilterLayout.Compute(row: true, contentWidth: groupWidth, leadingInset: 0);
        c.True("极窄主列表宽下合体左缘夹到外边距", Near(narrow.Control.X, margin), Rect(narrow.Control));

        double columnContentWidth = DesignTokens.ShellFilebarContentWidth;
        const double columnLeadingInset = 34;
        const double columnTrailing = 100;
        var column = MobileFilterLayout.Compute(row: false, contentWidth: columnContentWidth,
            leadingInset: columnLeadingInset, contentTrailing: columnTrailing);
        c.True("列布局合体右缘落在内容末端，顶边取前导让位",
            Near(column.Control.MaxX, columnTrailing) && Near(column.Control.Y, columnLeadingInset)
            && Near(column.Control.Width, groupWidth),
            Rect(column.Control));
        c.Equal("列布局主轴长度取让位、合体高与外边距之和",
            columnLeadingInset + segment + margin, column.MainLength);
        c.Equal("MainLength 快捷函数与列布局 Compute 一致",
            columnLeadingInset + segment + margin, MobileFilterLayout.MainLength(false, columnLeadingInset));

        double implicitLeadingInset = margin;
        var implicitTrailing = MobileFilterLayout.Compute(row: false, contentWidth: columnContentWidth,
            leadingInset: implicitLeadingInset);
        c.True("列布局未给内容末端时取内容宽减外边距",
            Near(implicitTrailing.Control.MaxX, columnContentWidth - margin),
            Rect(implicitTrailing.Control));
        c.Equal("列布局无遮挡主轴长度取让位、合体高与外边距之和",
            implicitLeadingInset + segment + margin, implicitTrailing.MainLength);
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Rect(LayoutRect rect) => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##},{rect.Height:0.##})";
}
