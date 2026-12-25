using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// 移动端宽形态筛选控件的落位结果（FILTER-07）：两段合体胶囊、筛选/更多两段与控件主轴长度。
/// 移动端 AI 版相似聚类开关已收入「更多」菜单，不再在筛选条占独立槽位。
/// </summary>
/// <param name="Control">合体胶囊矩形（行布局相对主胶片列表区域坐标；列布局相对文件栏内容区坐标）。</param>
/// <param name="Filter">筛选段（相对胶囊左上角）。</param>
/// <param name="More">更多段（相对胶囊左上角）。</param>
/// <param name="MainLength">筛选控件自身占用的独立主轴长度（行布局直接叠在胶片栏右上角，为 0；列布局为前导让位 + 合体 + 外边距）。</param>
public readonly record struct MobileFilterFrames(
    LayoutRect Control,
    LayoutRect Filter,
    LayoutRect More,
    double MainLength);

/// <summary>
/// 移动端宽形态筛选控件的纯几何（FILTER-07）：筛选/更多两段合体宽 90（2 × 45）、高 44，与大档卡片外框同宽。
/// 行布局不占用胶片栏上方空间（主轴长度 0），合体直接浮叠在主胶片列表右上角（距顶、距右各 10 点），
/// 并由 <see cref="RowTrailingEdgePadding"/> 为主列表尾端留出滚出遮挡的余量；
/// 列布局沿用卡片外框内容末端对齐，前导按顶部窗口控件/安全区让位。
/// 全部以点为单位，只做算术，不依赖平台 UI 框架。
/// </summary>
public static class MobileFilterLayout
{
    /// <summary>控件高（玻璃按钮边长 44）。</summary>
    public static double Segment => DesignTokens.ShellGlassButtonSize;

    /// <summary>两段合体宽：与大档胶片卡片外框同宽（90）。</summary>
    public static double GroupWidth => FilmCardGeometry.Width(FilmCardTier.Large);

    /// <summary>单段宽：筛选与更多等分合体（45）。</summary>
    public static double SegmentWidth => GroupWidth / 2;

    /// <summary>外边距（合体到边缘的间距，10）。</summary>
    public static double Margin => MainScreenLayout.FilterMargin;

    /// <summary>行布局右上角浮叠合体在主胶片列表尾端占用的总横向范围（含左右各一份外边距，110）。</summary>
    public static double RowOverlayTrailExtent => GroupWidth + Margin * 2;

    /// <summary>行布局主胶片列表尾端附加滚动内边距，确保末张卡片可完整滚出右上角合体遮挡。</summary>
    /// <param name="tier">胶片卡片档位。</param>
    /// <returns>需追加到列表尾端的边缘留白。</returns>
    public static double RowTrailingEdgePadding(FilmCardTier tier)
        => Math.Max(0, RowOverlayTrailExtent - FilmCardGeometry.MainTrail(tier, horizontal: true));

    /// <summary>筛选控件自身占用的主轴长度：行布局叠放于胶片栏内为 0；列布局为前导让位、合体与尾部外边距之和。</summary>
    /// <param name="row">是否行布局。</param>
    /// <param name="leadingInset">列布局的前导让位（行布局忽略）。</param>
    /// <returns>独立占用的主轴长度。</returns>
    public static double MainLength(bool row, double leadingInset)
        => row ? 0 : leadingInset + Segment + Margin;

    /// <summary>
    /// 计算合体胶囊与两段的矩形：行布局直接叠在主胶片列表右上角（距顶与右缘各 <see cref="Margin"/>）；
    /// 列布局按卡片外框的内容末端对齐、顶边取前导让位。
    /// </summary>
    /// <param name="row">是否行布局。</param>
    /// <param name="contentWidth">行布局为主胶片列表宽度（不含展开的相似面板）；列布局为文件栏内容区宽度。</param>
    /// <param name="leadingInset">列布局的前导让位（行布局可传 0，或当行布局存在额外顶部安全内缩时传入）。</param>
    /// <param name="contentTrailing">列布局内容末端锚点（未给时取内容宽减外边距）。</param>
    /// <returns>合体矩形、两段局部矩形与独立主轴长度。</returns>
    public static MobileFilterFrames Compute(bool row, double contentWidth, double leadingInset,
        double? contentTrailing = null)
    {
        if (row)
        {
            double rowTrailing = contentTrailing ?? contentWidth - Margin;
            double x = Math.Max(Margin, rowTrailing - GroupWidth);
            double y = Math.Max(Margin, leadingInset);
            var control = new LayoutRect(x, y, GroupWidth, Segment);
            return new MobileFilterFrames(control, SegmentRect(0), SegmentRect(1), 0);
        }

        double trailing = contentTrailing ?? contentWidth - Margin;
        var column = FilmSideGeometry.AlignTrailing(trailing, leadingInset, GroupWidth, Segment);
        return new MobileFilterFrames(column, SegmentRect(0), SegmentRect(1), leadingInset + Segment + Margin);
    }

    /// <summary>第几段的局部矩形：两段沿主轴首尾相接，高占满控件。</summary>
    /// <param name="index">段序（0 = 筛选，1 = 更多）。</param>
    /// <returns>相对胶囊左上角的矩形。</returns>
    private static LayoutRect SegmentRect(int index) => new(index * SegmentWidth, 0, SegmentWidth, Segment);
}
