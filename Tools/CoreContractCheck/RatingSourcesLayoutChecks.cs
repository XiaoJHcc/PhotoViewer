using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// RATING-04：来源浮窗宽度、单行/双行条目、信息行靠右、展开方向、边界夹取与中部省略。
/// </summary>
internal static class RatingSourcesLayoutChecks
{
    public static void Run(Checks c)
    {
        c.Section("评分来源浮窗几何");
        double slotSize = DesignTokens.PopupRatingSourcesSlot;
        double entryPadding = DesignTokens.PopupRatingSourcesEntryPadding;
        double labelGap = DesignTokens.PopupRatingSourcesLabelGap;
        double metaLineGap = DesignTokens.PopupRatingSourcesMetaLineGap;
        double entrySpacing = DesignTokens.PopupRatingSourcesEntrySpacing;
        double popupPadding = DesignTokens.PopupPadding;
        double arrowGap = DesignTokens.PopupRatingSourcesArrowMargin;
        double entryWidth = RatingControlGeometry.SlotCount * slotSize + entryPadding * 2;
        double entryContentWidth = RatingControlGeometry.SlotCount * slotSize;
        double contentWidth = entryWidth + popupPadding * 2;

        c.Equal("槽位数为六个", 6, RatingSourcesLayout.SlotCount);
        c.Equal("星槽取来源浮窗星槽令牌", slotSize, RatingSourcesLayout.SlotSize);
        c.Equal("条目宽等于六格星排加两侧条目内边距", entryWidth, RatingSourcesLayout.EntryWidth);
        c.Equal("条目内容宽等于六格星排", entryContentWidth, RatingSourcesLayout.EntryContentWidth);
        c.Equal("浮窗内容宽等于条目宽加两侧浮窗内边距", contentWidth, RatingSourcesLayout.ContentWidth);

        // 短条目：文件名 + 来源标签(含两侧内边距) + 状态同行。
        double shortBadge = 12 + DesignTokens.PopupRatingSourcesBadgePaddingX * 2;
        var shortEntry = RatingSourcesLayout.MeasureEntry(80, shortBadge, 20);
        double singleLineHeight = entryPadding * 2 + RatingSourcesLayout.InfoHeight + labelGap + slotSize;
        double metaWidth = shortBadge + labelGap + 20;
        c.True("短文件名保持单行", !shortEntry.TwoLines);
        c.Equal("单行条目高等于两侧内边距加信息行、标签间距与星槽", singleLineHeight, shortEntry.Height);
        c.Equal("单行文件名让出右侧信息宽", entryContentWidth - labelGap - metaWidth, shortEntry.NameWidth);
        c.Equal("状态贴右内边距", entryWidth - entryPadding, shortEntry.StatusX + shortEntry.StatusWidth);
        c.Equal("来源标签在状态左侧留标签间距",
            shortEntry.StatusX - labelGap, shortEntry.BadgeX + shortEntry.BadgeWidth);
        c.Equal("星排顶边等于条目内边距加信息行与标签间距", entryPadding + RatingSourcesLayout.InfoHeight + labelGap,
            shortEntry.StarsY);

        var longEntry = RatingSourcesLayout.MeasureEntry(400, 30, 20);
        double twoLineMetaY = entryPadding + RatingSourcesLayout.InfoHeight + metaLineGap;
        double twoLineHeight = entryPadding * 2 + RatingSourcesLayout.InfoHeight * 2 + metaLineGap + labelGap + slotSize;
        double twoLineStarsY = twoLineMetaY + RatingSourcesLayout.InfoHeight + labelGap;
        c.True("长文件名改为双行", longEntry.TwoLines);
        c.Equal("双行文件名占满内容宽", RatingSourcesLayout.EntryContentWidth, longEntry.NameWidth);
        c.Equal("双行条目高等于两侧内边距加两行信息、元信息间距、标签间距与星槽", twoLineHeight, longEntry.Height);
        c.Equal("双行信息行下移条目内边距加信息行与元信息间距", twoLineMetaY, longEntry.MetaY);
        c.Equal("双行星排顶边等于信息行下移加信息行与标签间距", twoLineStarsY, longEntry.StarsY);

        double clampedBadge = 150;
        var clamped = RatingSourcesLayout.MeasureEntry(10, clampedBadge, 100);
        c.Equal("状态宽超出时夹进可用宽度", entryContentWidth - clampedBadge - labelGap, clamped.StatusWidth);
        c.True("标签与状态仍靠右且不越界",
            clamped.StatusX + clamped.StatusWidth <= entryWidth - entryPadding + .001
            && clamped.BadgeX >= entryPadding - .001);

        c.Equal("两条目内容高等于上下浮窗内边距、两条目高与条目间距",
            popupPadding * 2 + shortEntry.Height + longEntry.Height + entrySpacing,
            RatingSourcesLayout.ContentHeight([shortEntry, longEntry]));
        c.Equal("空条目不撑高，仅保留上下浮窗内边距", popupPadding * 2,
            RatingSourcesLayout.ContentHeight([]));

        c.Section("评分来源浮窗展开方向与落位");
        c.True("横排控制栏向上", RatingSourcesLayout.ResolveDirection(
            RatingSourcesAnchorKind.Control, true, 500, 500, 100) == RatingSourcesDirection.Up);
        c.True("竖排控制栏向左", RatingSourcesLayout.ResolveDirection(
            RatingSourcesAnchorKind.Control, false, 500, 500, 100) == RatingSourcesDirection.Left);
        c.True("卡片下方够放时向下", RatingSourcesLayout.ResolveDirection(
            RatingSourcesAnchorKind.Card, true, 500, 500, 100) == RatingSourcesDirection.Down);
        c.True("卡片下方不足且上方够放时向上", RatingSourcesLayout.ResolveDirection(
            RatingSourcesAnchorKind.Card, true, 500, 100, 100) == RatingSourcesDirection.Up);
        c.True("上下都不足时保留向下", RatingSourcesLayout.ResolveDirection(
            RatingSourcesAnchorKind.Card, true, 50, 50, 100) == RatingSourcesDirection.Down);

        var anchor = new LayoutRect(100, 100, 20, 20);
        var bounds = new LayoutRect(0, 0, 500, 500);
        double popupWidth = 200;
        double popupHeight = 100;
        double centeredX = anchor.X + anchor.Width / 2 - popupWidth / 2;
        double centeredY = anchor.Y + anchor.Height / 2 - popupHeight / 2;
        var down = RatingSourcesLayout.Place(anchor, bounds, popupWidth, popupHeight, RatingSourcesDirection.Down);
        c.True("向下居中并对齐箭头余量",
            Math.Abs(down.X - centeredX) < .001 && Math.Abs(down.Y - (anchor.MaxY + arrowGap)) < .001);
        var up = RatingSourcesLayout.Place(anchor, bounds, popupWidth, popupHeight, RatingSourcesDirection.Up);
        c.True("向上时越界夹到边界起点", Math.Abs(up.X - centeredX) < .001 && Math.Abs(up.Y - bounds.Y) < .001);
        var left = RatingSourcesLayout.Place(anchor, bounds, popupWidth, popupHeight, RatingSourcesDirection.Left);
        c.True("向左时越界夹到边界起点", Math.Abs(left.X - bounds.X) < .001 && Math.Abs(left.Y - centeredY) < .001);
        var right = RatingSourcesLayout.Place(anchor, bounds, popupWidth, popupHeight, RatingSourcesDirection.Right);
        c.True("向右时对齐箭头余量并纵向居中",
            Math.Abs(right.X - (anchor.MaxX + arrowGap)) < .001 && Math.Abs(right.Y - centeredY) < .001);
        var clampedRight = RatingSourcesLayout.Place(new LayoutRect(490, 480, 10, 10), bounds, popupWidth, popupHeight,
            RatingSourcesDirection.Down);
        c.True("右下越界时贴住边界",
            Math.Abs(clampedRight.X - (bounds.MaxX - popupWidth)) < .001
            && Math.Abs(clampedRight.Y - (bounds.MaxY - popupHeight)) < .001);
        var clampedRightDirection = RatingSourcesLayout.Place(new LayoutRect(490, 480, 10, 10), bounds, popupWidth,
            popupHeight, RatingSourcesDirection.Right);
        c.True("向右右下越界时贴住边界",
            Math.Abs(clampedRightDirection.X - (bounds.MaxX - popupWidth)) < .001
            && Math.Abs(clampedRightDirection.Y - (bounds.MaxY - popupHeight)) < .001);

        c.Section("评分来源浮窗中部省略");
        double Measure(string text) => text.Length * 10;
        c.Equal("放得下时原样返回", "abcdef", RatingSourcesLayout.EllipsizeMiddle("abcdef", 60, Measure));
        var ellipsized = RatingSourcesLayout.EllipsizeMiddle("abcdefghij.jpg", 70, Measure);
        c.True("超宽时保留首尾并插入省略号",
            ellipsized == "abc…jpg" && ellipsized.StartsWith("abc", StringComparison.Ordinal)
            && ellipsized.EndsWith("jpg", StringComparison.Ordinal), ellipsized);
        c.True("保留字数二分取最大可容纳值", Measure(ellipsized) <= 70);
    }
}
