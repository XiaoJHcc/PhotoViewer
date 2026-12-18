using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// TOOLBAR-05：EXIF 块的项尺寸、内边距、整块尺寸，以及固有长度与槽位挤压下的逐项矩形。
/// </summary>
internal static class ExifBlockGeometryChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("EXIF 块尺寸与逐项矩形");
        double itemWidth = DesignTokens.ToolbarExifItemWidth;
        double columnWidth = DesignTokens.ShellGlassButtonSize;
        double itemHeight = DesignTokens.ToolbarExifItemHeight;
        double spacing = DesignTokens.ToolbarExifItemSpacing;
        double padding = DesignTokens.ToolbarExifPadding;
        double thickness = DesignTokens.ShellGlassButtonSize;

        double RowWidth(int count)
            => count == 0 ? 0 : count * itemWidth + (count - 1) * spacing + padding * 2;
        double ColumnHeight(int count)
            => count == 0 ? 0 : count * itemHeight + (count - 1) * spacing + padding * 2;
        double BareRowWidth(int count)
            => count == 0 ? 0 : count * itemWidth + (count - 1) * spacing;
        double BareColumnHeight(int count)
            => count == 0 ? 0 : count * itemHeight + (count - 1) * spacing;

        c.True("EXIF 横排项宽、竖排列宽、项高、间距与内边距取对应令牌",
            Near(ExifBlockGeometry.ItemWidth, itemWidth) && Near(ExifBlockGeometry.ColumnWidth, columnWidth)
            && Near(ExifBlockGeometry.ItemHeight, itemHeight)
            && Near(ExifBlockGeometry.ItemSpacing, spacing) && Near(ExifBlockGeometry.Padding, padding),
            $"{ExifBlockGeometry.ItemWidth}/{ExifBlockGeometry.ColumnWidth}×{ExifBlockGeometry.ItemHeight}，"
            + $"间距 {ExifBlockGeometry.ItemSpacing}，内边距 {ExifBlockGeometry.Padding}");
        c.Equal("EXIF 块交叉轴取玻璃按钮边长令牌", thickness, ExifBlockGeometry.Thickness);
        c.Equal("宽形态 EXIF 块圆角取宽形态圆角令牌", DesignTokens.ToolbarExifCornerRadius,
            ExifBlockGeometry.CornerRadius);
        c.Equal("手机形态 EXIF 块圆角取手机形态圆角令牌", DesignTokens.ToolbarExifCompactCornerRadius,
            ExifBlockGeometry.CompactCornerRadius);
        c.True("按主屏形态返回 EXIF 块圆角",
            Near(ExifBlockGeometry.CornerRadiusFor(false), DesignTokens.ToolbarExifCornerRadius)
            && Near(ExifBlockGeometry.CornerRadiusFor(true), DesignTokens.ToolbarExifCompactCornerRadius));

        var emptyRow = ExifBlockGeometry.Size(0, true);
        var emptyColumn = ExifBlockGeometry.Size(0, false);
        c.True("无项时两向尺寸都为零",
            Near(emptyRow.Width, 0) && Near(emptyRow.Height, 0)
            && Near(emptyColumn.Width, 0) && Near(emptyColumn.Height, 0),
            $"{emptyRow.Width}×{emptyRow.Height} / {emptyColumn.Width}×{emptyColumn.Height}");

        bool horizontalOk = true;
        foreach (int count in new[] { 1, 4, 7 })
        {
            var size = ExifBlockGeometry.Size(count, true);
            horizontalOk &= Near(size.Width, RowWidth(count)) && Near(size.Height, thickness);
        }
        c.True("横排 1/4/7 项尺寸等于两侧内边距、项宽累计与项距之和，高取厚度", horizontalOk);

        bool verticalOk = true;
        foreach (int count in new[] { 1, 4, 7 })
        {
            var size = ExifBlockGeometry.Size(count, false);
            verticalOk &= Near(size.Width, columnWidth + padding * 2)
                && Near(size.Height, ColumnHeight(count));
        }
        c.True("竖排 1/4/7 项尺寸等于列宽加两侧内边距，高取项高累计与项距之和", verticalOk);

        const int rowCount = 4;
        double rowIntrinsic = RowWidth(rowCount);
        var rowRects = new List<string>();
        bool rowIntrinsicOk = true;
        for (int index = 0; index < rowCount; index++)
        {
            var rect = ExifBlockGeometry.ItemRect(index, rowCount, true, rowIntrinsic);
            rowIntrinsicOk &= Near(rect.X, padding + index * (itemWidth + spacing))
                && Near(rect.Width, itemWidth)
                && Near(rect.Y, 0) && Near(rect.Height, thickness);
            rowRects.Add(Rect(rect));
        }
        c.True("横排固有长度时各项从内边距起排、间距取项距、贴底内边距", rowIntrinsicOk,
            string.Join(" ", rowRects));
        var rowLast = ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, true, rowIntrinsic);
        c.True("横排末项右边贴住块右内边距", Near(rowLast.MaxX, rowIntrinsic - padding),
            rowLast.MaxX.ToString("0.##"));

        double columnIntrinsic = ColumnHeight(rowCount);
        var columnRects = new List<string>();
        bool columnIntrinsicOk = true;
        for (int index = 0; index < rowCount; index++)
        {
            var rect = ExifBlockGeometry.ItemRect(index, rowCount, false, columnIntrinsic);
            columnIntrinsicOk &= Near(rect.Y, padding + index * (itemHeight + spacing))
                && Near(rect.Height, itemHeight)
                && Near(rect.X, padding) && Near(rect.Width, columnWidth);
            columnRects.Add(Rect(rect));
        }
        c.True("竖排固有长度时各项从内边距起排、间距取项距、贴底内边距", columnIntrinsicOk,
            string.Join(" ", columnRects));
        var columnLast = ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, false, columnIntrinsic);
        c.True("竖排末项底边贴住块底内边距", Near(columnLast.MaxY, columnIntrinsic - padding),
            columnLast.MaxY.ToString("0.##"));

        const double squeezedRowMain = 150;
        double squeezedRowWidth = (squeezedRowMain - padding * 2 - (rowCount - 1) * spacing) / rowCount;
        var squeezed = ExifBlockGeometry.ItemRect(1, rowCount, true, squeezedRowMain);
        var squeezedLast = ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, true, squeezedRowMain);
        c.True("横排挤压时每项等量收窄到可用宽度",
            Near(squeezed.X, padding + squeezedRowWidth + spacing) && Near(squeezed.Width, squeezedRowWidth),
            Rect(squeezed));
        c.True("横排挤压后末项仍贴住块右内边距",
            Near(squeezedLast.MaxX, squeezedRowMain - padding), squeezedLast.MaxX.ToString("0.##"));

        const double squeezedColumnMain = 100;
        double squeezedColumnHeight = (squeezedColumnMain - padding * 2 - (rowCount - 1) * spacing) / rowCount;
        var squeezedColumn = ExifBlockGeometry.ItemRect(0, rowCount, false, squeezedColumnMain);
        var squeezedColumnLast = ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, false, squeezedColumnMain);
        c.True("竖排挤压时每项等量收窄到可用高度",
            Near(squeezedColumn.Y, padding) && Near(squeezedColumn.Height, squeezedColumnHeight),
            Rect(squeezedColumn));
        c.True("竖排挤压后末项仍贴住块底内边距",
            Near(squeezedColumnLast.MaxY, squeezedColumnMain - padding),
            squeezedColumnLast.MaxY.ToString("0.##"));

        bool neverNegative = true;
        for (int index = 0; index < 3; index++)
        {
            var rect = ExifBlockGeometry.ItemRect(index, 3, true, 10);
            neverNegative &= rect.Width >= 0 && rect.X >= 0;
        }
        c.True("空间不足时项目宽不为负且不退到内边距之前", neverNegative);

        const double extraMain = 400;
        int cappedIndex = 2;
        var capped = ExifBlockGeometry.ItemRect(cappedIndex, rowCount, true, extraMain);
        c.True("块长于固有长度时项目不拉伸、保持项宽并留在内边距内",
            Near(capped.Width, itemWidth)
            && Near(capped.X, padding + cappedIndex * (itemWidth + spacing)), Rect(capped));

        var outOfRange = ExifBlockGeometry.ItemRect(rowCount, rowCount, true, rowIntrinsic);
        var negative = ExifBlockGeometry.ItemRect(-1, rowCount, true, rowIntrinsic);
        var noItems = ExifBlockGeometry.ItemRect(0, 0, true, rowIntrinsic);
        c.True("索引越界或无项时返回零矩形",
            Near(outOfRange.Width, 0) && Near(negative.Width, 0) && Near(noItems.Width, 0),
            $"{Rect(outOfRange)} {Rect(negative)} {Rect(noItems)}");

        var bareEmpty = ExifBlockGeometry.Size(0, false, bare: true);
        c.True("无衬底变体无项时仍为零尺寸", Near(bareEmpty.Width, 0) && Near(bareEmpty.Height, 0),
            $"{bareEmpty.Width}×{bareEmpty.Height}");

        bool bareRowOk = true;
        foreach (int count in new[] { 1, 4, 7 })
        {
            var size = ExifBlockGeometry.Size(count, true, bare: true);
            bareRowOk &= Near(size.Width, BareRowWidth(count)) && Near(size.Height, thickness);
        }
        c.True("无衬底横排 1/4/7 项尺寸等于项宽累计与项距之和，高取厚度", bareRowOk);

        bool bareColumnOk = true;
        foreach (int count in new[] { 1, 4, 7 })
        {
            var size = ExifBlockGeometry.Size(count, false, bare: true);
            bareColumnOk &= Near(size.Width, columnWidth)
                && Near(size.Height, BareColumnHeight(count));
        }
        c.True("无衬底竖排 1/4/7 项尺寸等于列宽，高取项高累计与项距之和", bareColumnOk);

        bool insetRemoved = true;
        foreach (var count in new[] { 1, 4, 7 })
        {
            var paddedRow = ExifBlockGeometry.Size(count, true);
            var bareRow = ExifBlockGeometry.Size(count, true, bare: true);
            var paddedColumn = ExifBlockGeometry.Size(count, false);
            var bareColumn = ExifBlockGeometry.Size(count, false, bare: true);
            insetRemoved &= Near(paddedRow.Width - bareRow.Width, padding * 2)
                && Near(paddedRow.Height, bareRow.Height)
                && Near(paddedColumn.Width - bareColumn.Width, padding * 2)
                && Near(paddedColumn.Height - bareColumn.Height, padding * 2);
        }
        c.True("无衬底变体只去掉两侧内边距，项目与项距不变", insetRemoved);

        double bareRowIntrinsic = BareRowWidth(rowCount);
        var bareRowRects = new List<string>();
        bool bareRowIntrinsicOk = true;
        for (int index = 0; index < rowCount; index++)
        {
            var rect = ExifBlockGeometry.ItemRect(index, rowCount, true, bareRowIntrinsic, bare: true);
            bareRowIntrinsicOk &= Near(rect.X, index * (itemWidth + spacing))
                && Near(rect.Width, itemWidth)
                && Near(rect.Y, 0) && Near(rect.Height, thickness);
            bareRowRects.Add(Rect(rect));
        }
        c.True("无衬底横排从 0 起排、间距取项距、末项贴住块端", bareRowIntrinsicOk
            && Near(ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, true, bareRowIntrinsic, bare: true).MaxX,
                bareRowIntrinsic),
            string.Join(" ", bareRowRects));

        double bareColumnIntrinsic = BareColumnHeight(rowCount);
        var bareColumnRects = new List<string>();
        bool bareColumnIntrinsicOk = true;
        for (int index = 0; index < rowCount; index++)
        {
            var rect = ExifBlockGeometry.ItemRect(index, rowCount, false, bareColumnIntrinsic, bare: true);
            bareColumnIntrinsicOk &= Near(rect.Y, index * (itemHeight + spacing))
                && Near(rect.Height, itemHeight)
                && Near(rect.X, 0) && Near(rect.Width, columnWidth);
            bareColumnRects.Add(Rect(rect));
        }
        c.True("无衬底竖排从 0 起排、间距取项距、末项贴住块端", bareColumnIntrinsicOk
            && Near(ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, false, bareColumnIntrinsic, bare: true).MaxY,
                bareColumnIntrinsic),
            string.Join(" ", bareColumnRects));

        double bareSqueezedWidth = (squeezedColumnMain - (rowCount - 1) * spacing) / rowCount;
        var bareSqueezed = ExifBlockGeometry.ItemRect(1, rowCount, true, squeezedColumnMain, bare: true);
        var bareSqueezedLast = ExifBlockGeometry.ItemRect(rowCount - 1, rowCount, true, squeezedColumnMain, bare: true);
        c.True("无衬底横排挤压时每项等量收窄且末项贴住块端",
            Near(bareSqueezed.X, bareSqueezedWidth + spacing) && Near(bareSqueezed.Width, bareSqueezedWidth)
            && Near(bareSqueezedLast.MaxX, squeezedColumnMain),
            Rect(bareSqueezed) + " " + Rect(bareSqueezedLast));

        var bareCapped = ExifBlockGeometry.ItemRect(cappedIndex, rowCount, true, extraMain, bare: true);
        c.True("无衬底块长于固有长度时项目不拉伸、保持项宽",
            Near(bareCapped.Width, itemWidth) && Near(bareCapped.X, cappedIndex * (itemWidth + spacing)),
            Rect(bareCapped));

        var groupHorizontal = ToolbarFlowLayout.Exif(rowCount, true);
        var groupVertical = ToolbarFlowLayout.Exif(rowCount, false);
        c.True("工具栏 EXIF 分组尺寸与 EXIF 块固有尺寸一致",
            Near(groupHorizontal.Main, RowWidth(rowCount)) && Near(groupHorizontal.Cross, thickness)
            && Near(groupVertical.Main, ColumnHeight(rowCount))
            && Near(groupVertical.Cross, columnWidth + padding * 2),
            $"{groupHorizontal.Main}×{groupHorizontal.Cross} / {groupVertical.Main}×{groupVertical.Cross}");
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Rect(LayoutRect rect)
        => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##}×{rect.Height:0.##})";
}
