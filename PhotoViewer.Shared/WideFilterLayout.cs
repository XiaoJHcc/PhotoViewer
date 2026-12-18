using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>宽形态筛选控件的形态（FILTER-07）：行布局三枚独立弹出按钮，或列布局/行布局放不下时的单胶囊。</summary>
public enum FilterControlMode
{
    /// <summary>顶栏三枚独立弹出按钮：排序 / 方向 / 星级+张数，高度取 <c>filter.row.height</c>，自然紧凑宽，彼此以组间距分隔。</summary>
    Segmented,

    /// <summary>左栏固定形态（同大档卡片宽 × 玻璃按钮高的双行胶囊）或顶栏极端空间不足的单行胶囊回退。</summary>
    Capsule,
}

/// <summary>
/// 宽形态筛选控件的落位结果：形态、整块筛选区在文件栏内容区内的外包矩形、三枚按钮相对外包矩形的局部矩形
/// （单胶囊时为空矩形）、相似聚类开关矩形与筛选控件自身的主轴长度。
/// </summary>
/// <param name="Mode">控件形态。</param>
/// <param name="Control">筛选按钮组外包矩形（单胶囊时即胶囊自身矩形；文件栏内容区坐标）。</param>
/// <param name="Sort">排序按钮（相对外包矩形左上角；单胶囊时为零矩形）。</param>
/// <param name="Order">升降序按钮（相对外包矩形左上角；单胶囊时为零矩形）。</param>
/// <param name="Rating">星级筛选按钮（相对外包矩形左上角；单胶囊时为零矩形）。</param>
/// <param name="Toggle">相似聚类开关矩形（文件栏内容区坐标；不含开关时为零矩形）。</param>
/// <param name="MainLength">筛选控件自身的主轴长度（含外边距）。</param>
public readonly record struct WideFilterFrames(
    FilterControlMode Mode,
    LayoutRect Control,
    LayoutRect Sort,
    LayoutRect Order,
    LayoutRect Rating,
    LayoutRect Toggle,
    double MainLength);

/// <summary>
/// 桌面宽形态筛选控件的平台中立几何（FILTER-07）：行布局为三枚独立胶囊弹出按钮（高度取 <c>filter.row.height</c>、
/// 按各自自然宽紧凑排布、按钮间留组间距、整组居中；极端空间不足时改单行胶囊），列布局固定为胶片卡片列宽的玻璃按钮高双行单胶囊。
/// </summary>
public static class WideFilterLayout
{
    /// <summary>行布局控件高度（<c>filter.row.height</c>）。</summary>
    public static double RowHeight => DesignTokens.FilterRowHeight;

    /// <summary>列布局控件高度（<c>shell.glass.button.size</c>）。</summary>
    public static double ColumnHeight => DesignTokens.ShellGlassButtonSize;

    /// <summary>按布局方向返回控件高度。</summary>
    public static double HeightFor(bool row) => row ? RowHeight : ColumnHeight;

    /// <summary>按钮之间与相似聚类开关之间的间距（<c>shell.glass.group.gap</c>）。</summary>
    public static double Gap => DesignTokens.ShellGlassGroupGap;

    /// <summary>行布局的顶部外边距（同时也是控件到内容区边缘的最小距离）。</summary>
    public static double Margin => MainScreenLayout.FilterMargin;

    /// <summary>
    /// 计算桌面宽形态筛选按钮与相似聚类开关的矩形。
    /// </summary>
    /// <param name="row">是否行布局（文件栏在上下）。</param>
    /// <param name="contentWidth">文件栏内容区宽度。</param>
    /// <param name="cardWidth">列布局的胶片卡片列宽（取当前档位卡片宽）。</param>
    /// <param name="leadingInset">列布局的前导让位（标题栏让位或安全区顶边）。</param>
    /// <param name="sortWidth">排序按钮自然宽度。</param>
    /// <param name="orderWidth">升降序按钮自然宽度。</param>
    /// <param name="ratingWidth">星级筛选按钮自然宽度（含当前条件、张数、间距与下拉箭头）。</param>
    /// <param name="capsuleWidth">行布局窄宽回退单行胶囊的自然宽度。</param>
    /// <param name="includeToggle">是否显示相似聚类开关（标准版为 false）。</param>
    /// <param name="toggleWidth">相似聚类开关宽度。</param>
    /// <returns>形态、各矩形与筛选控件主轴长度。</returns>
    public static WideFilterFrames Compute(bool row, double contentWidth, double cardWidth, double leadingInset,
        double sortWidth, double orderWidth, double ratingWidth, double capsuleWidth, bool includeToggle,
        double toggleWidth)
    {
        double toggleRun = includeToggle ? Gap + toggleWidth : 0;
        if (row)
        {
            double buttonsWidth = sortWidth + Gap + orderWidth + Gap + ratingWidth;
            bool fits = buttonsWidth + toggleRun <= contentWidth - Margin * 2;
            double controlWidth = fits ? buttonsWidth : capsuleWidth;
            double total = controlWidth + toggleRun;
            double start = Math.Max(Margin, (contentWidth - total) / 2);
            var control = new LayoutRect(start, Margin, controlWidth, RowHeight);
            var toggle = includeToggle
                ? new LayoutRect(control.MaxX + Gap, Margin, toggleWidth, RowHeight)
                : default;
            var (sort, order, rating) = fits
                ? (new LayoutRect(0, 0, sortWidth, RowHeight),
                   new LayoutRect(sortWidth + Gap, 0, orderWidth, RowHeight),
                   new LayoutRect(sortWidth + Gap + orderWidth + Gap, 0, ratingWidth, RowHeight))
                : (default, default, default);
            return new WideFilterFrames(
                fits ? FilterControlMode.Segmented : FilterControlMode.Capsule,
                control, sort, order, rating, toggle, RowHeight + Margin);
        }

        var columnControl = new LayoutRect((contentWidth - cardWidth) / 2, leadingInset, cardWidth, ColumnHeight);
        var columnToggle = includeToggle
            ? new LayoutRect(columnControl.X, columnControl.MaxY + Gap, cardWidth, ColumnHeight)
            : default;
        double mainLength = leadingInset + ColumnHeight + (includeToggle ? Gap + ColumnHeight : 0) + Margin;
        return new WideFilterFrames(
            FilterControlMode.Capsule,
            columnControl, default, default, default, columnToggle, mainLength);
    }
}
