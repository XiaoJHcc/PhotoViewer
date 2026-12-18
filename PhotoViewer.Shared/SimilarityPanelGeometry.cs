using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// 相似聚类面板的平台中立几何（设计见 SIM-01 / SIM-07）：
/// 最小宽高与列布局宽度均取自 <c>sim.panel.*</c> 令牌；行布局从胶片栏右侧切出一段，
/// 按大档卡片步长、内边距、描边和停靠区确定所需宽度，受 <c>sim.panel.maxWidthRatio</c> 约束，
/// 再补 <c>sim.panel.margin</c> 外边距。宿主只把结果落成各自原生 frame，控件内部排布留在各壳。
/// </summary>
public static class SimilarityPanelGeometry
{
    /// <summary>面板最小宽度（<c>sim.panel.minWidth</c>）。</summary>
    public const double MinWidth = DesignTokens.SimPanelMinWidth;

    /// <summary>行布局下面板最小高度（<c>sim.panel.minHeight</c>）。</summary>
    public const double MinHeight = DesignTokens.SimPanelMinHeight;

    /// <summary>面板与主图/胶片栏之间的外边距（<c>sim.panel.margin</c>）。</summary>
    public const double Margin = DesignTokens.SimPanelMargin;

    /// <summary>面板四周描边厚度（<c>sim.panel.border.thickness</c>）。</summary>
    public const double BorderWidth = DesignTokens.SimPanelBorderWidth;

    /// <summary>行布局列表两侧内边距合计（<c>sim.list.padding</c>）。</summary>
    public const double ListPadding = DesignTokens.SimListPadding;

    /// <summary>列布局面板宽度（<c>sim.panel.width</c>）。</summary>
    public const double PanelWidth = DesignTokens.SimPanelWidth;

    /// <summary>行布局列表交叉轴长度（<c>sim.list.cross</c>）。</summary>
    public static double ListCross => DesignTokens.SimListCross;

    /// <summary>停靠动作区总宽度：按钮最小宽与内容自然宽取较大值，再加两侧停靠外边距。</summary>
    /// <param name="contentNaturalWidth">动作区文本或按钮内容的自然宽度。</param>
    /// <returns>停靠动作区宽度。</returns>
    public static double DockWidth(double contentNaturalWidth)
        => Math.Max(DesignTokens.SimActionWidth, Math.Max(0, contentNaturalWidth)) + DesignTokens.SimDockMargin * 2;

    /// <summary>
    /// 行布局从胶片栏右侧切出的总宽度（含外边距）：内容宽度 = 卡片数 × 大档卡片步长 + 列表内边距 + 两侧描边 + 停靠区宽，
    /// 不小于 <see cref="MinWidth"/> 且不超过可用宽度乘 <c>sim.panel.maxWidthRatio</c>。
    /// </summary>
    /// <param name="hasItems">是否有相似项（空态按 <see cref="MinWidth"/> 占位，且没有停靠区）。</param>
    /// <param name="itemCount">相似项数量。</param>
    /// <param name="paneWidth">文件栏/窗口的可用宽度。</param>
    /// <param name="dockWidth">列表态右侧停靠动作区的宽度（由 <see cref="DockWidth"/> 给出）；0 表示不预留，空态也没有停靠区。</param>
    /// <returns>胶片栏需要让出的宽度。</returns>
    public static double RowWidth(bool hasItems, int itemCount, double paneWidth, double dockWidth = 0)
    {
        double content = hasItems
            ? itemCount * FilmCardGeometry.Step(FilmCardTier.Large, horizontal: true) + ListPadding + BorderWidth * 2 + Math.Max(0, dockWidth)
            : MinWidth;
        return Math.Min(Math.Max(MinWidth, content), Math.Max(1, paneWidth) * DesignTokens.SimPanelMaxWidthRatio) + Margin;
    }
}
