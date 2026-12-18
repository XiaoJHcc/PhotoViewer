using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// FILTER-07：桌面宽形态筛选控件的行布局三段独立按钮 / 单行回退胶囊、整组居中、
/// 列布局固定双行单胶囊与相似聚类开关位置（含标准版无开关形态）。
/// </summary>
internal static class WideFilterLayoutChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("宽形态筛选控件几何");
        double rowHeight = DesignTokens.FilterRowHeight;
        double columnHeight = DesignTokens.ShellGlassButtonSize;
        double gap = DesignTokens.ShellGlassGroupGap;
        double margin = DesignTokens.FilterMargin;
        c.Equal("行布局控件高度取 filter.row.height", rowHeight, WideFilterLayout.RowHeight);
        c.Equal("列布局控件高度取玻璃按钮边长令牌", columnHeight, WideFilterLayout.ColumnHeight);
        c.Equal("按钮与开关间距取玻璃组间距令牌", gap, WideFilterLayout.Gap);
        c.Equal("行布局外边距取筛选外边距令牌", margin, WideFilterLayout.Margin);

        RunRow(c, rowHeight, gap, margin);
        RunColumn(c, columnHeight, gap, margin);
    }

    private static void RunRow(Checks c, double rowHeight, double gap, double margin)
    {
        double cardWidth = DesignTokens.FilmCardWidth;
        double sortWidth = 104;
        double orderWidth = 76;
        double ratingWidth = 136;
        double capsuleWidth = 120;
        double toggleWidth = 84;
        double buttonsWidth = sortWidth + gap + orderWidth + gap + ratingWidth;

        var plain = WideFilterLayout.Compute(
            row: true, contentWidth: 1000, cardWidth: cardWidth, leadingInset: 0,
            sortWidth: sortWidth, orderWidth: orderWidth, ratingWidth: ratingWidth, capsuleWidth: capsuleWidth,
            includeToggle: false, toggleWidth: toggleWidth);
        double plainStart = Math.Max(margin, (1000 - buttonsWidth) / 2);
        c.True("行布局三枚独立按钮放得下时为分段模式", plain.Mode == FilterControlMode.Segmented,
            plain.Mode.ToString());
        c.True("行布局无开关时三枚独立按钮外包矩形在内容区内居中且高取行高令牌",
            Near(plain.Control.X, plainStart) && Near(plain.Control.Y, margin)
            && Near(plain.Control.Width, buttonsWidth) && Near(plain.Control.Height, rowHeight),
            Rect(plain.Control));
        c.True("行布局三枚独立按钮按各自自然宽排布、间距取组间距、高取行高令牌",
            Near(plain.Sort.X, 0) && Near(plain.Sort.Width, sortWidth) && Near(plain.Sort.Height, rowHeight)
            && Near(plain.Order.X, sortWidth + gap) && Near(plain.Order.Width, orderWidth)
            && Near(plain.Order.Height, rowHeight)
            && Near(plain.Rating.X, sortWidth + gap + orderWidth + gap)
            && Near(plain.Rating.Width, ratingWidth) && Near(plain.Rating.Height, rowHeight),
            $"{Rect(plain.Sort)} {Rect(plain.Order)} {Rect(plain.Rating)}");
        c.True("行布局无开关时开关矩形为空", IsEmpty(plain.Toggle), Rect(plain.Toggle));
        c.Equal("行布局主轴长度取顶部外边距加行高", margin + rowHeight, plain.MainLength);

        var withToggle = WideFilterLayout.Compute(
            row: true, contentWidth: 1000, cardWidth: cardWidth, leadingInset: 0,
            sortWidth: sortWidth, orderWidth: orderWidth, ratingWidth: ratingWidth, capsuleWidth: capsuleWidth,
            includeToggle: true, toggleWidth: toggleWidth);
        double total = buttonsWidth + gap + toggleWidth;
        double withToggleStart = Math.Max(margin, (1000 - total) / 2);
        c.True("行布局含开关时整组（含间距）居中",
            Near(withToggle.Control.X, withToggleStart) && Near(withToggle.Control.Width, buttonsWidth),
            Rect(withToggle.Control));
        c.True("开关紧随筛选组并保持组间距、高取行高令牌",
            Near(withToggle.Toggle.X, withToggle.Control.MaxX + gap) && Near(withToggle.Toggle.Y, margin)
            && Near(withToggle.Toggle.Width, toggleWidth) && Near(withToggle.Toggle.Height, rowHeight),
            Rect(withToggle.Toggle));
        c.Equal("行布局含开关时主轴长度仍为外边距加行高", margin + rowHeight, withToggle.MainLength);

        var overflow = WideFilterLayout.Compute(
            row: true, contentWidth: 320, cardWidth: cardWidth, leadingInset: 0,
            sortWidth: sortWidth, orderWidth: orderWidth, ratingWidth: ratingWidth, capsuleWidth: capsuleWidth,
            includeToggle: true, toggleWidth: toggleWidth);
        double overflowTotal = capsuleWidth + gap + toggleWidth;
        double overflowStart = Math.Max(margin, (320 - overflowTotal) / 2);
        c.True("行布局三枚独立按钮放不下时改单行回退胶囊", overflow.Mode == FilterControlMode.Capsule,
            overflow.Mode.ToString());
        c.True("行布局单胶囊取胶囊宽与行高、整组仍居中",
            Near(overflow.Control.X, overflowStart) && Near(overflow.Control.Width, capsuleWidth)
            && Near(overflow.Control.Height, rowHeight),
            Rect(overflow.Control));
        c.True("单胶囊时三段矩形为空",
            IsEmpty(overflow.Sort) && IsEmpty(overflow.Order) && IsEmpty(overflow.Rating),
            $"{Rect(overflow.Sort)} {Rect(overflow.Order)} {Rect(overflow.Rating)}");
        c.True("行布局单胶囊时开关紧随其后且高取行高令牌",
            Near(overflow.Toggle.X, overflow.Control.MaxX + gap) && Near(overflow.Toggle.Width, toggleWidth)
            && Near(overflow.Toggle.Height, rowHeight),
            Rect(overflow.Toggle));

        var cramped = WideFilterLayout.Compute(
            row: true, contentWidth: 180, cardWidth: cardWidth, leadingInset: 0,
            sortWidth: sortWidth, orderWidth: orderWidth, ratingWidth: ratingWidth, capsuleWidth: capsuleWidth,
            includeToggle: true, toggleWidth: toggleWidth);
        c.True("内容区连胶囊加开关都放不下时从外边距起排",
            Near(cramped.Control.X, margin) && Near(cramped.Control.Width, capsuleWidth), Rect(cramped.Control));
    }

    private static void RunColumn(Checks c, double columnHeight, double gap, double margin)
    {
        double cardWidth = DesignTokens.FilmCardWidth;
        double contentWidth = DesignTokens.ShellFilebarContentWidth;
        double leadingInset = DesignTokens.ShellFilterLeadingInset;
        double buttonWidth = DesignTokens.FilmCardWidth;

        var capsule = WideFilterLayout.Compute(
            row: false, contentWidth: contentWidth, cardWidth: cardWidth, leadingInset: leadingInset,
            sortWidth: buttonWidth, orderWidth: buttonWidth, ratingWidth: buttonWidth, capsuleWidth: cardWidth,
            includeToggle: false, toggleWidth: cardWidth);
        double expectedX = (contentWidth - cardWidth) / 2;
        c.True("列布局即使三枚按钮自然宽放得下也固定为单胶囊", capsule.Mode == FilterControlMode.Capsule,
            capsule.Mode.ToString());
        c.True("列布局控件居中于内容区并贴在让位之后、宽取卡片宽、高取列高令牌",
            Near(capsule.Control.X, expectedX) && Near(capsule.Control.Y, leadingInset)
            && Near(capsule.Control.Width, cardWidth) && Near(capsule.Control.Height, columnHeight),
            Rect(capsule.Control));
        c.True("列布局单胶囊的三段矩形均为空",
            IsEmpty(capsule.Sort) && IsEmpty(capsule.Order) && IsEmpty(capsule.Rating),
            $"{Rect(capsule.Sort)} {Rect(capsule.Order)} {Rect(capsule.Rating)}");
        c.True("列布局无开关时开关矩形为空", IsEmpty(capsule.Toggle), Rect(capsule.Toggle));
        c.Equal("列布局无开关时主轴长度为让位、列高与外边距之和",
            leadingInset + columnHeight + margin, capsule.MainLength);

        var withToggle = WideFilterLayout.Compute(
            row: false, contentWidth: contentWidth, cardWidth: cardWidth, leadingInset: leadingInset,
            sortWidth: buttonWidth, orderWidth: buttonWidth, ratingWidth: buttonWidth, capsuleWidth: cardWidth,
            includeToggle: true, toggleWidth: cardWidth);
        c.True("列布局开关在单胶囊下方同宽且高取列高令牌",
            Near(withToggle.Toggle.X, expectedX) && Near(withToggle.Toggle.Y, capsule.Control.MaxY + gap)
            && Near(withToggle.Toggle.Width, cardWidth) && Near(withToggle.Toggle.Height, columnHeight),
            Rect(withToggle.Toggle));
        c.Equal("列布局含开关时主轴长度加上组间距与列高",
            leadingInset + columnHeight + gap + columnHeight + margin, withToggle.MainLength);

        double smallCardWidth = 60;
        var smallCard = WideFilterLayout.Compute(
            row: false, contentWidth: smallCardWidth, cardWidth: smallCardWidth, leadingInset: 0,
            sortWidth: smallCardWidth, orderWidth: smallCardWidth, ratingWidth: smallCardWidth,
            capsuleWidth: smallCardWidth, includeToggle: false, toggleWidth: smallCardWidth);
        c.True("小档卡片列宽时仍为同宽列高单胶囊",
            smallCard.Mode == FilterControlMode.Capsule
            && Near(smallCard.Control.X, 0) && Near(smallCard.Control.Width, smallCardWidth)
            && Near(smallCard.Control.Height, columnHeight),
            $"{smallCard.Mode} {Rect(smallCard.Control)}");
    }

    private static bool IsEmpty(LayoutRect rect)
        => Math.Abs(rect.X) <= Epsilon && Math.Abs(rect.Y) <= Epsilon
            && Math.Abs(rect.Width) <= Epsilon && Math.Abs(rect.Height) <= Epsilon;

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Rect(LayoutRect rect)
        => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##}×{rect.Height:0.##})";
}
