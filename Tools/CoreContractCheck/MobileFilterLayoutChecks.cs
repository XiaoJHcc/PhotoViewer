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
        c.Equal("合体高取玻璃按钮边长 44", 44d, MobileFilterLayout.Segment);
        c.Equal("合体宽与大档卡片外框同宽 96", 96d, MobileFilterLayout.GroupWidth);
        c.Equal("两段各 48", 48d, MobileFilterLayout.SegmentWidth);
        c.Equal("行布局尾端浮叠占用范围 116", 116d, MobileFilterLayout.RowOverlayTrailExtent);
        c.Equal("大档行布局主列表尾端附加滚动留白 106", 106d, MobileFilterLayout.RowTrailingEdgePadding(FilmCardTier.Large));

        var row = MobileFilterLayout.Compute(row: true, contentWidth: 1000, leadingInset: 0);
        c.True("行布局合体叠放于主列表右上角（距顶、距右各 10）",
            Near(row.Control.X, 894) && Near(row.Control.Y, 10)
            && Near(row.Control.Width, 96) && Near(row.Control.Height, 44), Rect(row.Control));
        c.True("两段沿主轴首尾相接",
            Near(row.Filter.X, 0) && Near(row.Filter.Width, 48)
            && Near(row.More.X, 48) && Near(row.More.Width, 48), $"{Rect(row.Filter)} {Rect(row.More)}");
        c.Equal("行布局不占胶片栏上方独立空间，主轴长度为 0", 0d, row.MainLength);
        c.Equal("MainLength 快捷函数与 Compute 一致（行布局为 0）", 0d, MobileFilterLayout.MainLength(true, 20));

        // 相似面板展开切出 300 后，主列表宽 700，合体应贴在主列表右上角（700 - 10 - 96 = 594），不挡相似面板。
        var rowWithSim = MobileFilterLayout.Compute(row: true, contentWidth: 700, leadingInset: 0);
        c.True("展开相似面板时合体贴主列表右上角、不越过主列表右缘",
            Near(rowWithSim.Control.X, 594) && Near(rowWithSim.Control.MaxX, 690), Rect(rowWithSim.Control));

        var narrow = MobileFilterLayout.Compute(row: true, contentWidth: 90, leadingInset: 0);
        c.True("极窄主列表宽下合体左缘夹到外边距 10", Near(narrow.Control.X, 10), Rect(narrow.Control));

        var column = MobileFilterLayout.Compute(row: false, contentWidth: 116, leadingInset: 34, contentTrailing: 106);
        c.True("列布局合体右缘落在内容末端，顶边取前导让位",
            Near(column.Control.MaxX, 106) && Near(column.Control.Y, 34) && Near(column.Control.Width, 96),
            Rect(column.Control));
        c.Equal("列布局主轴长度 = 让位 + 合体 + 外边距（无独立相似开关）", 34d + 44 + 10, column.MainLength);
        c.Equal("MainLength 快捷函数与列布局 Compute 一致", 88d, MobileFilterLayout.MainLength(false, 34));

        var implicitTrailing = MobileFilterLayout.Compute(row: false, contentWidth: 116, leadingInset: 10);
        c.True("列布局未给内容末端时取内容宽减外边距", Near(implicitTrailing.Control.MaxX, 106),
            Rect(implicitTrailing.Control));
        c.Equal("列布局无遮挡主轴长度 = 10 + 44 + 10", 64d, implicitTrailing.MainLength);
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Rect(LayoutRect rect) => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##},{rect.Height:0.##})";
}
