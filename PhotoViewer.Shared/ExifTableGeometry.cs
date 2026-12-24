using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>
/// EXIF 详情页的 7 列行几何（平台中立，设计见 TOOLS-03）：
/// 首列 Tag ID 取 <c>exiftable.id.width</c>，其余按 2:2:3 分配给 名称 / 中文名 / 值，列间插入分隔线；
/// 单元格内边距与值列最大行数取自 <c>exiftable.*</c> 令牌。宿主只负责落 frame 与文本绘制。
/// </summary>
public static class ExifTableGeometry
{
    /// <summary>Tag ID 列宽（<c>exiftable.id.width</c>）。</summary>
    public const double IdColumnWidth = DesignTokens.ExiftableIdWidth;

    /// <summary>列分隔线与行分隔线厚度（<c>exiftable.divider.thickness</c>）。</summary>
    public const double DividerThickness = DesignTokens.ExiftableDividerThickness;

    /// <summary>名称/中文名/值单元格的左右内边距（<c>exiftable.cell.paddingX</c>）。</summary>
    public const double CellPaddingX = DesignTokens.ExiftableCellPaddingX;

    /// <summary>名称/中文名/值单元格的上下内边距（<c>exiftable.cell.paddingY</c>）。</summary>
    public const double CellPaddingY = DesignTokens.ExiftableCellPaddingY;

    /// <summary>值列最多显示行数（<c>exiftable.value.maxLines</c>，超出尾部截断）。</summary>
    public const int ValueMaxLines = DesignTokens.ExiftableValueMaxLines;

    /// <summary>7 列分配结果（文本列宽度已扣除单元格内边距）。</summary>
    /// <param name="NameColumn">名称列总宽（含内边距）。</param>
    /// <param name="ChineseColumn">中文名列总宽（含内边距）。</param>
    /// <param name="ValueColumn">值列总宽（含内边距）。</param>
    /// <param name="NameTextWidth">名称可用文本宽。</param>
    /// <param name="ChineseTextWidth">中文名可用文本宽。</param>
    /// <param name="ValueTextWidth">值可用文本宽。</param>
    public readonly record struct Columns(double NameColumn, double ChineseColumn, double ValueColumn,
        double NameTextWidth, double ChineseTextWidth, double ValueTextWidth);

    /// <summary>按卡片宽度计算 2:2:3 的三列宽度与各自可用文本宽。</summary>
    /// <param name="cardWidth">卡片（行容器）宽度。</param>
    /// <returns>列宽与文本宽。</returns>
    public static Columns Compute(double cardWidth) => Compute(cardWidth, includeChineseColumn: true);

    /// <summary>按卡片宽度计算列宽：含中文名列时为 7 列（2:2:3），不含时为 5 列（2:3）。</summary>
    /// <param name="cardWidth">卡片（行容器）宽度。</param>
    /// <param name="includeChineseColumn">是否显示中文名列。</param>
    /// <returns>列宽与文本宽。</returns>
    public static Columns Compute(double cardWidth, bool includeChineseColumn)
    {
        int dividerCount = includeChineseColumn ? 3 : 2;
        double columns = Math.Max(0, cardWidth - IdColumnWidth - DividerThickness * dividerCount);
        if (!includeChineseColumn)
        {
            double nameCol = columns * 2 / 5;
            double valueCol = Math.Max(0, columns - nameCol);
            return new Columns(nameCol, 0, valueCol,
                Math.Max(1, nameCol - CellPaddingX * 2),
                0,
                Math.Max(1, valueCol - CellPaddingX * 2));
        }

        double unit = columns / 7;
        double nameColumn = unit * 2;
        double chineseColumn = unit * 2;
        double valueColumn = Math.Max(0, columns - nameColumn - chineseColumn);
        return new Columns(nameColumn, chineseColumn, valueColumn,
            Math.Max(1, nameColumn - CellPaddingX * 2),
            Math.Max(1, chineseColumn - CellPaddingX * 2),
            Math.Max(1, valueColumn - CellPaddingX * 2));
    }
}
