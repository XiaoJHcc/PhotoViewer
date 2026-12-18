using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// 宽形态控制栏流式排布：命令/星级/EXIF 分组尺寸（含无衬底变体）、整组换行、行长与交叉轴、
/// 文档尺寸、行内居中与完整分组矩形。
/// </summary>
internal static class ToolbarFlowLayoutChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        c.Section("控制栏流式排布");
        double padding = DesignTokens.ToolbarPadding;
        double groupSpacing = DesignTokens.ToolbarGroupSpacing;
        double commandSize = DesignTokens.ShellGlassButtonSize;
        double commandSpacing = DesignTokens.ToolbarCommandSpacing;
        double exifPadding = DesignTokens.ToolbarExifPadding;
        double exifItemWidth = DesignTokens.ToolbarExifItemWidth;
        double exifItemHeight = DesignTokens.ToolbarExifItemHeight;
        double exifSpacing = DesignTokens.ToolbarExifItemSpacing;
        double exifColumnWidth = DesignTokens.ShellGlassButtonSize;
        double ratingExpanded = RatingControlGeometry.ExpandedLength;
        double ratingCompact = RatingControlGeometry.CompactMinLength;

        double ExifRowMain(int count) => count == 0 ? 0
            : count * exifItemWidth + (count - 1) * exifSpacing + exifPadding * 2;
        double ExifColumnMain(int count) => count == 0 ? 0
            : count * exifItemHeight + (count - 1) * exifSpacing + exifPadding * 2;
        double ExifRowBareMain(int count) => count == 0 ? 0
            : count * exifItemWidth + (count - 1) * exifSpacing;
        double ExifColumnBareMain(int count) => count == 0 ? 0
            : count * exifItemHeight + (count - 1) * exifSpacing;
        double exifColumnPaddedCross = exifColumnWidth + exifPadding * 2;
        double exifColumnBareCross = exifColumnWidth;

        c.Equal("文档外边距取工具栏内边距令牌", padding, ToolbarFlowLayout.Padding);
        c.Equal("分组间距取工具栏组间距令牌", groupSpacing, ToolbarFlowLayout.GroupSpacing);
        c.Equal("命令按钮边长取玻璃按钮边长令牌", commandSize, ToolbarFlowLayout.CommandSize);
        c.Equal("命令按钮间距取工具栏命令间距令牌", commandSpacing, ToolbarFlowLayout.CommandSpacing);

        var commandLengths = new[] { 1, 2, 3, 4, 5 };
        var lengthsMatch = true;
        foreach (int count in commandLengths)
        {
            var group = ToolbarFlowLayout.Commands(count);
            double expectedMain = count * commandSize + (count - 1) * commandSpacing;
            lengthsMatch &= Near(group.Main, expectedMain)
                && Near(group.Cross, commandSize)
                && group.Kind == ControlBarGroupKind.Command;
        }
        c.True("命令分组 1–5 个按钮的主轴长度等于按钮宽累计与间距之和，交叉轴取按钮边长", lengthsMatch);
        c.Equal("空命令分组长度为 0", 0d, ToolbarFlowLayout.Commands(0).Main);
        c.Equal("首个按钮偏移 0", 0d, ToolbarFlowLayout.CommandOffset(0));
        int offsetIndex = 2;
        c.Equal("按钮偏移为序号乘按钮宽加间距", offsetIndex * (commandSize + commandSpacing),
            ToolbarFlowLayout.CommandOffset(offsetIndex));

        var expandedRating = ToolbarFlowLayout.Rating(ratingExpanded);
        c.True("可用主轴达到展开态固有长度时星级组按展开态占位",
            Near(expandedRating.Main, ratingExpanded) && Near(expandedRating.Cross, commandSize)
            && expandedRating.Kind == ControlBarGroupKind.Rating);
        var compactRating = ToolbarFlowLayout.Rating(ratingExpanded - .01);
        c.True("可用主轴不足展开态固有长度时星级组按紧凑态最短长度占位",
            Near(compactRating.Main, ratingCompact) && Near(compactRating.Cross, commandSize));
        c.True("可用主轴超过展开态固有长度时星级组仍取展开态",
            Near(ToolbarFlowLayout.Rating(ratingExpanded + 5).Main, ratingExpanded));
        c.True("可用主轴介于紧凑与展开阈值之间时星级组取紧凑态",
            Near(ToolbarFlowLayout.Rating(ratingCompact + 10).Main, ratingCompact));

        var exifHorizontal = ToolbarFlowLayout.Exif(3, true);
        c.True("横排 EXIF 三项主轴等于项宽累计与项距加内边距、交叉轴取厚度",
            Near(exifHorizontal.Main, ExifRowMain(3)) && Near(exifHorizontal.Cross, commandSize)
            && exifHorizontal.Kind == ControlBarGroupKind.Exif,
            $"{exifHorizontal.Main}×{exifHorizontal.Cross}");
        var exifVertical = ToolbarFlowLayout.Exif(2, false);
        c.True("竖排 EXIF 两项主轴等于项高累计与项距加内边距、交叉轴取列宽加两侧内边距",
            Near(exifVertical.Main, ExifColumnMain(2)) && Near(exifVertical.Cross, exifColumnPaddedCross),
            $"{exifVertical.Main}×{exifVertical.Cross}");

        var exifMatchesBlock = true;
        for (int count = 0; count <= 7; count++)
        foreach (bool horizontal in new[] { false, true })
        {
            var block = ExifBlockGeometry.Size(count, horizontal);
            var group = ToolbarFlowLayout.Exif(count, horizontal);
            exifMatchesBlock &= Near(group.Main, horizontal ? block.Width : block.Height)
                && Near(group.Cross, horizontal ? block.Height : block.Width);
        }
        c.True("EXIF 分组尺寸与 EXIF 块几何一致（0–7 项、两向）", exifMatchesBlock);

        var bareColumn = ToolbarFlowLayout.Exif(3, false, bare: true);
        c.True("无衬底纵排三项主轴等于项高累计与项距、交叉轴取列宽",
            Near(bareColumn.Main, ExifColumnBareMain(3)) && Near(bareColumn.Cross, exifColumnBareCross)
            && Near(bareColumn.Cross, exifColumnWidth),
            $"{bareColumn.Main}×{bareColumn.Cross}");
        var bareRow = ToolbarFlowLayout.Exif(3, true, bare: true);
        c.True("无衬底横排三项主轴等于项宽累计与项距、交叉轴取厚度",
            Near(bareRow.Main, ExifRowBareMain(3)) && Near(bareRow.Cross, commandSize),
            $"{bareRow.Main}×{bareRow.Cross}");
        var paddedColumn = ToolbarFlowLayout.Exif(3, false);
        c.True("默认有衬底纵排三项主轴加两侧内边距、交叉轴取列宽加两侧内边距",
            Near(paddedColumn.Main, ExifColumnMain(3)) && Near(paddedColumn.Cross, exifColumnPaddedCross),
            $"{paddedColumn.Main}×{paddedColumn.Cross}");
        var emptyBare = ToolbarFlowLayout.Exif(0, false, bare: true);
        c.True("无衬底变体无项时尺寸为零",
            Near(emptyBare.Main, 0) && Near(emptyBare.Cross, 0),
            $"{emptyBare.Main}×{emptyBare.Cross}");

        double command3 = 3 * commandSize + 2 * commandSpacing;
        double exif3Row = ExifRowMain(3);
        double lineFirstTwo = command3 + groupSpacing + ratingExpanded;
        double lineAll = lineFirstTwo + groupSpacing + exif3Row;
        double crossHeight = commandSize + 2 * padding;
        double allDocWidth = lineAll + 2 * padding;

        var groups = new[]
        {
            ToolbarFlowLayout.Commands(3),
            ToolbarFlowLayout.Rating(ratingExpanded + 5),
            ToolbarFlowLayout.Exif(3, true),
        };
        var lines = ToolbarFlowLayout.PackLines(groups, lineFirstTwo);
        c.True("整组换行：第三组放不下时另起一行",
            lines.Count == 2 && lines[0].SequenceEqual([0, 1]) && lines[1].SequenceEqual([2]),
            Describe(lines));

        var exactFit = ToolbarFlowLayout.PackLines([groups[0], groups[1]], lineFirstTwo);
        c.True("恰好等宽时不换行", exactFit.Count == 1 && exactFit[0].Count == 2, Describe(exactFit));

        var overLong = ToolbarFlowLayout.PackLines(
            [ToolbarFlowLayout.Commands(5), ToolbarFlowLayout.Commands(1)], ToolbarFlowLayout.Commands(1).Main);
        c.True("超长分组独占一行且不被拆开",
            overLong.Count == 2 && overLong[0].SequenceEqual([0]) && overLong[1].SequenceEqual([1]),
            Describe(overLong));

        c.Equal("单行主轴长度为组宽加组间距", lineFirstTwo,
            ToolbarFlowLayout.LineLength(groups, [0, 1]));
        c.Equal("单行交叉轴取最高组", Math.Max(commandSize, RatingControlGeometry.Thickness),
            ToolbarFlowLayout.LineCross(groups, [0, 1]));

        var horizontalDoc = ToolbarFlowLayout.DocumentSize([groups[0], groups[1]], true, [[0, 1]]);
        c.True("横排文档尺寸等于主轴行宽加两侧外边距、交叉轴行高加两侧外边距",
            Near(horizontalDoc.Width, lineFirstTwo + 2 * padding) && Near(horizontalDoc.Height, crossHeight),
            $"{horizontalDoc.Width}×{horizontalDoc.Height}");
        var verticalDoc = ToolbarFlowLayout.DocumentSize([groups[0], groups[1]], false, [[0, 1]]);
        c.True("竖排文档尺寸交换宽高",
            Near(verticalDoc.Width, crossHeight) && Near(verticalDoc.Height, lineFirstTwo + 2 * padding),
            $"{verticalDoc.Width}×{verticalDoc.Height}");
        var emptyDoc = ToolbarFlowLayout.DocumentSize([], true, []);
        c.True("空文档保留纯外边距", Near(emptyDoc.Width, padding * 2) && Near(emptyDoc.Height, padding * 2),
            $"{emptyDoc.Width}×{emptyDoc.Height}");
        var joinedDoc = ToolbarFlowLayout.DocumentSize(
            [groups[0], groups[1]], true, [[0, 1]], crossLeadingPadding: 0);
        c.True("交叉轴前导内边距可与相邻工具区共边（行高 + 0 + 尾随外边距），主轴不变",
            Near(joinedDoc.Width, lineFirstTwo + 2 * padding)
            && Near(joinedDoc.Height, Math.Max(commandSize, RatingControlGeometry.Thickness) + padding),
            $"{joinedDoc.Width}×{joinedDoc.Height}");

        double centeredAvailable = 500;
        double centeredLine = 330;
        c.Equal("行在可用区内居中", Math.Max(padding, (centeredAvailable - centeredLine) / 2),
            ToolbarFlowLayout.LineStart(centeredAvailable, centeredLine));
        c.Equal("可用区不足时退回外边距", padding, ToolbarFlowLayout.LineStart(300, centeredLine));
        c.Equal("内容主轴扣两端外边距", 100 - padding * 2, ToolbarFlowLayout.ContentMain(100));
        c.Equal("内容主轴在可用长度 0 时取 1", 1d, ToolbarFlowLayout.ContentMain(0));

        c.Section("控制栏完整流式排布");
        Arrangement(c, padding, groupSpacing, commandSize, commandSpacing, ratingExpanded, exifColumnPaddedCross,
            lineFirstTwo, lineAll, allDocWidth, crossHeight);
    }

    private static void Arrangement(Checks c, double padding, double groupSpacing, double commandSize,
        double commandSpacing, double ratingExpanded, double exifColumnPaddedCross,
        double lineFirstTwo, double lineAll, double allDocWidth, double crossHeight)
    {
        var lineGroups = new[]
        {
            ToolbarFlowLayout.Commands(3),
            ToolbarFlowLayout.Rating(ratingExpanded + 5),
            ToolbarFlowLayout.Exif(3, true),
        };
        double w0 = lineGroups[0].Main;
        double w1 = lineGroups[1].Main;
        double w2 = lineGroups[2].Main;
        double groupLineMain = ToolbarFlowLayout.LineCross(lineGroups, [0, 1]);
        double x0 = padding;
        double x1 = x0 + w0 + groupSpacing;
        double x2 = x1 + w1 + groupSpacing;

        var exact = ToolbarFlowLayout.Arrange(lineGroups, true, allDocWidth);
        c.True("横排单行：文档取整行加两侧外边距、分组从外边距起排且交叉轴拉伸",
            Near(exact.Width, allDocWidth) && Near(exact.Height, crossHeight)
            && FramesEqual(exact.Groups,
                new LayoutRect(x0, padding, w0, groupLineMain),
                new LayoutRect(x1, padding, w1, groupLineMain),
                new LayoutRect(x2, padding, w2, groupLineMain)),
            Describe(exact));

        double centeredAvailable = allDocWidth + 36;
        double centeredStart = (centeredAvailable - lineAll) / 2;
        var centered = ToolbarFlowLayout.Arrange(lineGroups, true, centeredAvailable);
        c.True("横排单行在可用区内居中、文档尺寸仍取内容",
            Near(centered.Width, allDocWidth) && Near(centered.Height, crossHeight)
            && FramesEqual(centered.Groups,
                new LayoutRect(centeredStart, padding, w0, groupLineMain),
                new LayoutRect(centeredStart + w0 + groupSpacing, padding, w1, groupLineMain),
                new LayoutRect(centeredStart + w0 + groupSpacing + w1 + groupSpacing, padding, w2, groupLineMain)),
            Describe(centered));

        double wrappedContent = lineFirstTwo + (lineAll - lineFirstTwo) / 2;
        double wrappedAvailable = wrappedContent + 2 * padding;
        double wrappedStart0 = (wrappedAvailable - lineFirstTwo) / 2;
        double wrappedStart1 = (wrappedAvailable - w2) / 2;
        double wrappedDocWidth = Math.Max(lineFirstTwo, w2) + 2 * padding;
        double wrappedDocHeight = commandSize + groupSpacing + commandSize + 2 * padding;
        var wrapped = ToolbarFlowLayout.Arrange(lineGroups, true, wrappedAvailable);
        c.True("横排两行：第二行另起并各自居中、行距取组间距",
            Near(wrapped.Width, wrappedDocWidth) && Near(wrapped.Height, wrappedDocHeight)
            && FramesEqual(wrapped.Groups,
                new LayoutRect(wrappedStart0, padding, w0, commandSize),
                new LayoutRect(wrappedStart0 + w0 + groupSpacing, padding, w1, commandSize),
                new LayoutRect(wrappedStart1, padding + commandSize + groupSpacing, w2, commandSize)),
            Describe(wrapped));

        var joinedGroups = new[]
        {
            ToolbarFlowLayout.Commands(2),
            ToolbarFlowLayout.Exif(2, false),
        };
        double joinedW0 = joinedGroups[0].Main;
        double joinedW1 = joinedGroups[1].Main;
        double joinedCross = joinedGroups[1].Cross;
        double joinedLine = joinedW0 + groupSpacing + joinedW1;
        double joinedAvailable = joinedLine + 2 * padding;
        double joinedStart = (joinedAvailable - joinedLine) / 2;
        var joined = ToolbarFlowLayout.Arrange(joinedGroups, true, joinedAvailable, crossLeadingPadding: 0);
        c.True("交叉轴前导为 0 时分组贴交叉轴起点、矩形拉伸到行高",
            Near(joined.Width, joinedAvailable) && Near(joined.Height, joinedCross + padding)
            && FramesEqual(joined.Groups,
                new LayoutRect(joinedStart, 0, joinedW0, joinedCross),
                new LayoutRect(joinedStart + joinedW0 + groupSpacing, 0, joinedW1, joinedCross)),
            Describe(joined));

        double verticalStart = (allDocWidth - lineAll) / 2;
        var vertical = ToolbarFlowLayout.Arrange(lineGroups, false, allDocWidth);
        c.True("纵排单列：文档尺寸交换宽高、分组自上而下",
            Near(vertical.Width, crossHeight) && Near(vertical.Height, allDocWidth)
            && FramesEqual(vertical.Groups,
                new LayoutRect(padding, verticalStart, groupLineMain, w0),
                new LayoutRect(padding, verticalStart + w0 + groupSpacing, groupLineMain, w1),
                new LayoutRect(padding, verticalStart + w0 + groupSpacing + w1 + groupSpacing, groupLineMain, w2)),
            Describe(vertical));

        double verticalWrapAvailable = joinedW0 + joinedW1 + 2 * padding;
        double verticalWrap0Start = (verticalWrapAvailable - joinedW0) / 2;
        double verticalWrap1Start = (verticalWrapAvailable - joinedW1) / 2;
        var verticalWrapped = ToolbarFlowLayout.Arrange(joinedGroups, false, verticalWrapAvailable);
        c.True("纵排两列：列宽取各自行高并逐列后移",
            Near(verticalWrapped.Width, commandSize + groupSpacing + joinedCross + 2 * padding)
            && Near(verticalWrapped.Height, Math.Max(joinedW0, joinedW1) + 2 * padding)
            && FramesEqual(verticalWrapped.Groups,
                new LayoutRect(padding, verticalWrap0Start, commandSize, joinedW0),
                new LayoutRect(padding + commandSize + groupSpacing, verticalWrap1Start, joinedCross, joinedW1)),
            Describe(verticalWrapped));

        var overflowGroups = new[]
        {
            ToolbarFlowLayout.Commands(5),
            ToolbarFlowLayout.Commands(1),
        };
        double overflowAvailable = 100;
        double overflowW0 = overflowGroups[0].Main;
        double overflowW1 = overflowGroups[1].Main;
        double overflowDocWidth = Math.Max(overflowW0, overflowW1) + 2 * padding;
        double overflowDocHeight = commandSize + groupSpacing + commandSize + 2 * padding;
        double overflowStart0 = Math.Max(padding, (overflowAvailable - overflowW0) / 2);
        double overflowStart1 = Math.Max(padding, (overflowAvailable - overflowW1) / 2);
        var overflow = ToolbarFlowLayout.Arrange(overflowGroups, true, overflowAvailable);
        c.True("超长分组保持完整尺寸、文档按内容溢出、每行从外边距起排",
            Near(overflow.Width, overflowDocWidth) && Near(overflow.Height, overflowDocHeight)
            && FramesEqual(overflow.Groups,
                new LayoutRect(overflowStart0, padding, overflowW0, commandSize),
                new LayoutRect(overflowStart1, padding + commandSize + groupSpacing, overflowW1, commandSize)),
            Describe(overflow));

        var empty = ToolbarFlowLayout.Arrange([], true, 500);
        c.True("无分组时文档为纯外边距且无矩形",
            Near(empty.Width, padding * 2) && Near(empty.Height, padding * 2) && empty.Groups.Count == 0,
            Describe(empty));

        var commandsOnlyGroup = ToolbarFlowLayout.Commands(2);
        double commandsOnlyAvailable = commandsOnlyGroup.Main + 2 * padding;
        var commandsOnly = ToolbarFlowLayout.Arrange([commandsOnlyGroup], true, commandsOnlyAvailable);
        c.True("仅命令组（无评分、无 EXIF）",
            Near(commandsOnly.Width, commandsOnlyAvailable) && Near(commandsOnly.Height, crossHeight)
            && FramesEqual(commandsOnly.Groups,
                new LayoutRect(padding, padding, commandsOnlyGroup.Main, commandSize)),
            Describe(commandsOnly));

        double ratingOnlyAvailable = RatingControlGeometry.ExpandedLength + 2 * padding;
        var ratingOnlyGroup = ToolbarFlowLayout.Rating(ToolbarFlowLayout.ContentMain(ratingOnlyAvailable));
        var ratingOnly = ToolbarFlowLayout.Arrange([ratingOnlyGroup], true, ratingOnlyAvailable);
        c.True("仅评分组（无 EXIF、无命令）",
            Near(ratingOnly.Width, ratingOnlyAvailable) && Near(ratingOnly.Height, crossHeight)
            && FramesEqual(ratingOnly.Groups,
                new LayoutRect(padding, padding, ratingExpanded, commandSize)),
            Describe(ratingOnly));

        var exifOnlyGroup = ToolbarFlowLayout.Exif(2, false);
        double exifOnlyAvailable = exifOnlyGroup.Main + 2 * padding;
        var exifOnly = ToolbarFlowLayout.Arrange([exifOnlyGroup], true, exifOnlyAvailable);
        c.True("仅 EXIF 组（无评分、无命令）",
            Near(exifOnly.Width, exifOnlyAvailable)
            && Near(exifOnly.Height, exifColumnPaddedCross + 2 * padding)
            && FramesEqual(exifOnly.Groups,
                new LayoutRect(padding, padding, exifOnlyGroup.Main, exifColumnPaddedCross)),
            Describe(exifOnly));
    }

    private static bool FramesEqual(IReadOnlyList<LayoutRect> actual, params LayoutRect[] expected)
    {
        if (actual.Count != expected.Length) return false;
        for (int index = 0; index < expected.Length; index++)
        {
            var frame = actual[index];
            var want = expected[index];
            if (!Near(frame.X, want.X) || !Near(frame.Y, want.Y)
                || !Near(frame.Width, want.Width) || !Near(frame.Height, want.Height)) return false;
        }
        return true;
    }

    private static string Describe(ToolbarFlowDocument document)
        => $"{document.Width}×{document.Height} "
            + string.Join(" ", document.Groups.Select(frame => $"({frame.X},{frame.Y},{frame.Width},{frame.Height})"));

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string Describe(List<List<int>> lines)
        => string.Join(" | ", lines.Select(line => "[" + string.Join(",", line) + "]"));
}
