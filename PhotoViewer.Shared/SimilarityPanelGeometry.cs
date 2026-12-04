using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// 相似聚类面板的平台中立几何（设计见 SIM-01，Mac 与 iPad 原生壳共用）：
/// 面板最小 106×154，列布局宽度取 110。行布局从胶片栏右侧切出一段，
/// 按大档卡片步长、内边距、描边和停靠区确定所需宽度，并受可用宽度一半约束，
/// 再补 4 点外边距。宿主只把结果落成各自原生 frame，控件内部排布留在各 head。
/// </summary>
public static class SimilarityPanelGeometry
{
    /// <summary>列布局下面板最小宽度（106，短于卡片内容宽度时仍保证动作区可用）。</summary>
    public const double MinWidth = 106;

    /// <summary>行布局下面板最小高度（154 点）。</summary>
    public const double MinHeight = 154;

    /// <summary>面板与主图/胶片栏之间的外边距（<c>sim.panel.margin</c>）。</summary>
    public const double Margin = 4;

    /// <summary>面板四周 1 点描边。</summary>
    public const double BorderWidth = 1;

    /// <summary>行布局列表两侧内边距合计（<c>sim.list.padding</c>，左右各 4 点）。</summary>
    public const double ListPadding = 8;

    public const double PanelWidth = DesignTokens.SimPanelWidth;

    /// <summary>行布局列表交叉轴长度：卡片高 + 上下内边距 + 两侧描边。</summary>
    public static double ListCross => DesignTokens.SimListCross;

    /// <summary>
    /// 行布局从胶片栏右侧切出的总宽度（含 4 点外边距）：内容宽度 = 卡片数 × 卡片步长 + 列表内边距 + 两侧描边 + 停靠区宽，
    /// 不小于 MinWidth 且不超过可用宽度一半。
    /// </summary>
    /// <param name="hasItems">是否有相似项（空态按 MinWidth 占位，且没有停靠区）。</param>
    /// <param name="itemCount">相似项数量。</param>
    /// <param name="paneWidth">文件栏/窗口的可用宽度。</param>
    /// <param name="dockWidth">列表态右侧停靠动作区的宽度（max(sim.action.width, 文本自然宽) + 2 × sim.dock.margin）；
    /// 0 表示不预留，空态也没有停靠区。</param>
    /// <returns>胶片栏需要让出的宽度。</returns>
    public static double RowWidth(bool hasItems, int itemCount, double paneWidth, double dockWidth = 0)
    {
        double content = hasItems
            ? itemCount * FilmstripGeometry.Step(true) + ListPadding + BorderWidth * 2 + Math.Max(0, dockWidth)
            : MinWidth;
        return Math.Min(Math.Max(MinWidth, content), Math.Max(1, paneWidth) / 2) + Margin;
    }
}
