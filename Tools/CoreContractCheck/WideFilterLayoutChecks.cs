using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// FILTER-07：桌面宽形态筛选控件的行布局 28 高三独立按钮 / 单行回退胶囊、整组居中、
/// 列布局固定 90×44 双行单胶囊与相似聚类开关位置。
/// </summary>
internal static class WideFilterLayoutChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("宽形态筛选控件几何");
        c.Equal("行布局控件高度取 28", 28d, WideFilterLayout.RowHeight);
        c.Equal("列布局控件高度取玻璃按钮边长 44", 44d, WideFilterLayout.ColumnHeight);
        c.Equal("按钮与开关间距 8", 8d, WideFilterLayout.Gap);
        c.Equal("行布局外边距 10", 10d, WideFilterLayout.Margin);

        RunRow(c);
        RunColumn(c);
    }

    private static void RunRow(Checks c)
    {
        var plain = WideFilterLayout.Compute(
            row: true, contentWidth: 1000, cardWidth: 96, leadingInset: 0,
            sortWidth: 104, orderWidth: 76, ratingWidth: 136, capsuleWidth: 120,
            includeToggle: false, toggleWidth: 84);
        c.True("行布局三枚独立按钮放得下时为分段模式", plain.Mode == FilterControlMode.Segmented,
            plain.Mode.ToString());
        // 104 + 8 + 76 + 8 + 136 = 332，在 1000 内居中起点 334
        c.True("行布局无开关时三枚独立按钮外包矩形在 1000 内容内居中且高 28",
            Near(plain.Control.X, 334) && Near(plain.Control.Y, 10)
            && Near(plain.Control.Width, 332) && Near(plain.Control.Height, 28),
            Rect(plain.Control));
        c.True("行布局三枚独立按钮按各自自然宽排布、间距 8、高 28",
            Near(plain.Sort.X, 0) && Near(plain.Sort.Width, 104) && Near(plain.Sort.Height, 28)
            && Near(plain.Order.X, 112) && Near(plain.Order.Width, 76) && Near(plain.Order.Height, 28)
            && Near(plain.Rating.X, 196) && Near(plain.Rating.Width, 136) && Near(plain.Rating.Height, 28),
            $"{Rect(plain.Sort)} {Rect(plain.Order)} {Rect(plain.Rating)}");
        c.True("行布局无开关时开关矩形为空", IsEmpty(plain.Toggle), Rect(plain.Toggle));
        c.Equal("行布局主轴长度为顶部 10 + 行高 28", 38d, plain.MainLength);

        var withToggle = WideFilterLayout.Compute(
            row: true, contentWidth: 1000, cardWidth: 96, leadingInset: 0,
            sortWidth: 104, orderWidth: 76, ratingWidth: 136, capsuleWidth: 120,
            includeToggle: true, toggleWidth: 84);
        // 332 + 8 + 84 = 424，居中起点 288
        c.True("行布局含开关时整组（含间距）居中",
            Near(withToggle.Control.X, 288) && Near(withToggle.Control.Width, 332), Rect(withToggle.Control));
        c.True("开关紧随筛选组并保持 8 点间距、高 28",
            Near(withToggle.Toggle.X, 628) && Near(withToggle.Toggle.Y, 10)
            && Near(withToggle.Toggle.Width, 84) && Near(withToggle.Toggle.Height, 28),
            Rect(withToggle.Toggle));
        c.Equal("行布局含开关时主轴长度不变", 38d, withToggle.MainLength);

        var overflow = WideFilterLayout.Compute(
            row: true, contentWidth: 320, cardWidth: 96, leadingInset: 0,
            sortWidth: 104, orderWidth: 76, ratingWidth: 136, capsuleWidth: 120,
            includeToggle: true, toggleWidth: 84);
        c.True("行布局三枚独立按钮放不下时改 28 高单行回退胶囊", overflow.Mode == FilterControlMode.Capsule,
            overflow.Mode.ToString());
        // 120 + 8 + 84 = 212，在 320 内居中起点 54
        c.True("行布局单胶囊取胶囊宽与 28 高、整组仍居中",
            Near(overflow.Control.X, 54) && Near(overflow.Control.Width, 120) && Near(overflow.Control.Height, 28),
            Rect(overflow.Control));
        c.True("单胶囊时三段矩形为空",
            IsEmpty(overflow.Sort) && IsEmpty(overflow.Order) && IsEmpty(overflow.Rating),
            $"{Rect(overflow.Sort)} {Rect(overflow.Order)} {Rect(overflow.Rating)}");
        c.True("行布局单胶囊时开关紧随其后且高 28",
            Near(overflow.Toggle.X, 182) && Near(overflow.Toggle.Width, 84) && Near(overflow.Toggle.Height, 28),
            Rect(overflow.Toggle));

        var cramped = WideFilterLayout.Compute(
            row: true, contentWidth: 180, cardWidth: 96, leadingInset: 0,
            sortWidth: 104, orderWidth: 76, ratingWidth: 136, capsuleWidth: 120,
            includeToggle: true, toggleWidth: 84);
        c.True("内容区连胶囊加开关都放不下时从外边距起排",
            Near(cramped.Control.X, 10) && Near(cramped.Control.Width, 120), Rect(cramped.Control));
    }

    private static void RunColumn(Checks c)
    {
        var capsule = WideFilterLayout.Compute(
            row: false, contentWidth: 110, cardWidth: 90, leadingInset: 42,
            sortWidth: 28, orderWidth: 28, ratingWidth: 28, capsuleWidth: 90,
            includeToggle: false, toggleWidth: 90);
        c.True("列布局即使三枚按钮自然宽放得下也固定为单胶囊", capsule.Mode == FilterControlMode.Capsule,
            capsule.Mode.ToString());
        c.True("列布局控件居中于内容区并贴在让位之后、保持 90×44",
            Near(capsule.Control.X, 10) && Near(capsule.Control.Y, 42)
            && Near(capsule.Control.Width, 90) && Near(capsule.Control.Height, 44),
            Rect(capsule.Control));
        c.True("列布局单胶囊的三段矩形均为空",
            IsEmpty(capsule.Sort) && IsEmpty(capsule.Order) && IsEmpty(capsule.Rating),
            $"{Rect(capsule.Sort)} {Rect(capsule.Order)} {Rect(capsule.Rating)}");
        c.True("列布局无开关时开关矩形为空", IsEmpty(capsule.Toggle), Rect(capsule.Toggle));
        c.Equal("列布局无开关时主轴长度为让位 + 44 + 外边距", 96d, capsule.MainLength);

        var withToggle = WideFilterLayout.Compute(
            row: false, contentWidth: 110, cardWidth: 90, leadingInset: 42,
            sortWidth: 90, orderWidth: 90, ratingWidth: 90, capsuleWidth: 90,
            includeToggle: true, toggleWidth: 90);
        c.True("列布局开关在单胶囊下方同宽且高 44",
            Near(withToggle.Toggle.X, 10) && Near(withToggle.Toggle.Y, 94)
            && Near(withToggle.Toggle.Width, 90) && Near(withToggle.Toggle.Height, 44),
            Rect(withToggle.Toggle));
        c.Equal("列布局含开关时主轴长度加上 8 + 44", 148d, withToggle.MainLength);

        var smallCard = WideFilterLayout.Compute(
            row: false, contentWidth: 60, cardWidth: 60, leadingInset: 0,
            sortWidth: 20, orderWidth: 20, ratingWidth: 20, capsuleWidth: 60,
            includeToggle: false, toggleWidth: 60);
        c.True("小档卡片列宽 60 时仍为同宽 44 高单胶囊",
            smallCard.Mode == FilterControlMode.Capsule
            && Near(smallCard.Control.X, 0) && Near(smallCard.Control.Width, 60)
            && Near(smallCard.Control.Height, 44),
            $"{smallCard.Mode} {Rect(smallCard.Control)}");
    }

    private static bool IsEmpty(LayoutRect rect)
        => Math.Abs(rect.X) <= Epsilon && Math.Abs(rect.Y) <= Epsilon
            && Math.Abs(rect.Width) <= Epsilon && Math.Abs(rect.Height) <= Epsilon;

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Rect(LayoutRect rect)
        => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##}×{rect.Height:0.##})";
}
