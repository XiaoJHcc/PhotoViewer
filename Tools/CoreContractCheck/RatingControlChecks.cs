using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// RATING-07：星级控件的形态判定、槽位内矩形、六格星排的槽位与反向映射、紧凑星簇、
/// 弹窗方向表与落位、一次手势最多一次提交，以及手机竖屏槽位的端到端一致性。
/// </summary>
internal static class RatingControlChecks
{
    private const double Epsilon = 1e-6;

    public static void Run(Checks c)
    {
        RunControlGeometry(c);
        RunSlotMapping(c);
        RunCompactCluster(c);
        RunPopupDirection(c);
        RunPopupPlacement(c);
        RunExternalInBand(c);
        RunGesture(c);
        RunCompactDragZone(c);
        RunCompactDragGesture(c);
        RunPopupLayout(c);
        RunIntegration(c);
    }

    private static void RunControlGeometry(Checks c)
    {
        c.Section("星级控件形态与槽位矩形");
        double thickness = DesignTokens.ShellGlassButtonSize;
        double slot = DesignTokens.RatingControlSlot;
        double endInset = DesignTokens.RatingControlEndInset;
        double expandedLength = RatingControlGeometry.SlotCount * slot + endInset * 2;
        double compactMin = DesignTokens.RatingCompactMinLength;

        c.Equal("槽位数为六格", 6, RatingControlGeometry.SlotCount);
        c.Equal("控件交叉轴取玻璃按钮边长令牌", thickness, RatingControlGeometry.Thickness);
        c.Equal("展开态每格步长取评分控件槽位令牌", slot, RatingControlGeometry.Slot);
        c.Equal("星排端留白取端留白令牌", endInset, RatingControlGeometry.EndInset);
        c.Equal("展开态固有长度等于六格步长加两端留白", expandedLength, RatingControlGeometry.ExpandedLength);
        c.Equal("紧凑态最短长度取紧凑最短长度令牌", compactMin, RatingControlGeometry.CompactMinLength);
        c.Equal("紧凑星字号取紧凑字号令牌", DesignTokens.RatingCompactGlyphFontSize,
            RatingControlGeometry.CompactGlyph);
        c.Equal("点按阈值取手势点按阈值令牌", DesignTokens.RatingGestureTapSlop, RatingControlGeometry.TapSlop);
        c.Equal("取消阈值取手势取消阈值令牌", DesignTokens.RatingGestureCancelSlop,
            RatingControlGeometry.CancelSlop);

        c.True("可用主轴 0 为紧凑态", RatingControlGeometry.ResolveForm(0) == RatingControlForm.Compact);
        c.True("可用主轴略低于展开阈值时为紧凑态",
            RatingControlGeometry.ResolveForm(expandedLength - .01) == RatingControlForm.Compact);
        c.True("可用主轴达到展开阈值时为展开态",
            RatingControlGeometry.ResolveForm(expandedLength) == RatingControlForm.Expanded);
        c.True("可用主轴超过展开阈值时为展开态",
            RatingControlGeometry.ResolveForm(expandedLength + 100) == RatingControlForm.Expanded);

        var expandedSlot = new LayoutRect(10, 100, expandedLength + 5, thickness);
        var expanded = RatingControlGeometry.ControlFrame(expandedSlot, true);
        c.True("横排槽位内展开态宽取固有长度且主轴居中",
            Near(expanded.X, expandedSlot.X + (expandedSlot.Width - expandedLength) / 2)
            && Near(expanded.Y, expandedSlot.Y) && Near(expanded.Width, expandedLength)
            && Near(expanded.Height, thickness),
            RectText(expanded));

        double compactSlotWidth = compactMin * 2;
        var compactSlot = new LayoutRect(0, 0, compactSlotWidth, thickness);
        var compact = RatingControlGeometry.ControlFrame(compactSlot, true);
        c.True("横排槽位内紧凑态铺满主轴",
            Near(compact.X, compactSlot.X) && Near(compact.Y, compactSlot.Y)
            && Near(compact.Width, compactSlot.Width) && Near(compact.Height, thickness),
            RectText(compact));

        var verticalExpandedSlot = new LayoutRect(3, 7, thickness, expandedLength + 5);
        var verticalExpanded = RatingControlGeometry.ControlFrame(verticalExpandedSlot, false);
        c.True("竖排槽位内展开态高取固有长度且主轴居中",
            Near(verticalExpanded.X, verticalExpandedSlot.X)
            && Near(verticalExpanded.Y, verticalExpandedSlot.Y
                + (verticalExpandedSlot.Height - expandedLength) / 2)
            && Near(verticalExpanded.Width, thickness)
            && Near(verticalExpanded.Height, expandedLength),
            RectText(verticalExpanded));

        var verticalCompactSlot = new LayoutRect(3, 7, thickness, compactSlotWidth);
        var verticalCompact = RatingControlGeometry.ControlFrame(verticalCompactSlot, false);
        c.True("竖排槽位内紧凑态铺满主轴",
            Near(verticalCompact.X, verticalCompactSlot.X) && Near(verticalCompact.Y, verticalCompactSlot.Y)
            && Near(verticalCompact.Width, thickness) && Near(verticalCompact.Height, verticalCompactSlot.Height),
            RectText(verticalCompact));

        double crossHeight = thickness + 16;
        var crossSlot = new LayoutRect(0, 0, expandedLength + 5, crossHeight);
        var crossCentered = RatingControlGeometry.ControlFrame(crossSlot, true);
        c.True("槽位交叉轴高于控件时交叉轴居中",
            Near(crossCentered.Y, crossSlot.Y + (crossHeight - thickness) / 2)
            && Near(crossCentered.Height, thickness),
            RectText(crossCentered));
    }

    private static void RunSlotMapping(Checks c)
    {
        c.Section("星级槽位与主轴反向映射");
        double slot = RatingControlGeometry.Slot;
        double thickness = RatingControlGeometry.Thickness;
        int slotCount = RatingControlGeometry.SlotCount;
        int lastSlot = slotCount - 1;
        double rowLength = slotCount * slot;

        c.Equal("恰好六格时行起点为 0", 0d, RatingControlGeometry.RowStart(rowLength, slot));
        double wideRowLength = 300;
        c.Equal("行宽 300 时行起点居中", (wideRowLength - rowLength) / 2,
            RatingControlGeometry.RowStart(wideRowLength, slot));

        foreach (bool horizontal in new[] { false, true })
        {
            string axis = horizontal ? "横排" : "竖排";
            c.Equal(axis + " 0 号格主轴边长取评分控件槽位令牌", slot,
                horizontal
                    ? RatingControlGeometry.SlotRect(0, rowLength, thickness, true, slot).Width
                    : RatingControlGeometry.SlotRect(0, rowLength, thickness, false, slot).Height);

            var contiguous = true;
            for (int value = 0; value < slotCount - 1; value++)
            {
                var current = RatingControlGeometry.SlotRect(value, rowLength, thickness, horizontal, slot);
                var next = RatingControlGeometry.SlotRect(value + 1, rowLength, thickness, horizontal, slot);
                contiguous &= horizontal ? Near(current.X + current.Width, next.X) : Near(next.Y + next.Height, current.Y);
            }
            c.True(axis + " 相邻格无缝相接", contiguous);

            var roundTrip = true;
            for (int value = 0; value < slotCount; value++)
            {
                var rect = RatingControlGeometry.SlotRect(value, rowLength, thickness, horizontal, slot);
                double main = horizontal ? rect.X + rect.Width / 2 : rect.Y + rect.Height / 2;
                roundTrip &= RatingControlGeometry.ValueAt(main, rowLength, horizontal, slot) == value;
            }
            c.True(axis + " 六格中点反向映射回到原值", roundTrip);

            var centeredRow = true;
            for (int value = 0; value < slotCount; value++)
            {
                var rect = RatingControlGeometry.SlotRect(value, wideRowLength, thickness, horizontal, slot);
                double main = horizontal ? rect.X + rect.Width / 2 : rect.Y + rect.Height / 2;
                centeredRow &= RatingControlGeometry.ValueAt(main, wideRowLength, horizontal, slot) == value;
            }
            c.True(axis + " 行宽 300 的居中星排往返一致", centeredRow);

            c.True(axis + " 越过远端夹到最后一格",
                RatingControlGeometry.ValueAt(1000, rowLength, horizontal, slot)
                    == (horizontal ? lastSlot : 0));
            c.True(axis + " 越过近端夹到 0",
                RatingControlGeometry.ValueAt(-1000, rowLength, horizontal, slot)
                    == (horizontal ? 0 : lastSlot));
        }

        c.True("横排 0 号格在主轴上最左",
            Near(RatingControlGeometry.SlotRect(0, rowLength, thickness, true, slot).X, 0)
            && Near(RatingControlGeometry.SlotRect(lastSlot, rowLength, thickness, true, slot).X, lastSlot * slot));
        c.True("竖排 5 号格在顶部、0 号格在底部",
            Near(RatingControlGeometry.SlotRect(lastSlot, rowLength, thickness, false, slot).Y, 0)
            && Near(RatingControlGeometry.SlotRect(0, rowLength, thickness, false, slot).Y, lastSlot * slot));
        c.Equal("横排格子在交叉轴占满整行", thickness,
            RatingControlGeometry.SlotRect(3, rowLength, thickness, true, slot).Height);

        double largePitch = RatingPopupLayout.Slot;
        double largeRowLength = slotCount * largePitch;
        int slotIndex = 3;
        double expectedSlotX = slotIndex * largePitch;
        c.Equal("大步长第三格落在三倍步长处", expectedSlotX,
            RatingControlGeometry.SlotRect(slotIndex, largeRowLength, thickness, true, largePitch).X);
        c.Equal("大步长三倍步长位置映射回该格", slotIndex,
            RatingControlGeometry.ValueAt(expectedSlotX, largeRowLength, true, largePitch));

        foreach (double pitch in new[] { RatingControlGeometry.Slot, RatingPopupLayout.Slot })
        foreach (bool horizontal in new[] { false, true })
        {
            double pitchedRowLength = slotCount * pitch + 40;
            var pitchedRoundTrip = true;
            for (int value = 0; value < slotCount; value++)
            {
                var rect = RatingControlGeometry.SlotRect(value, pitchedRowLength, thickness, horizontal, pitch);
                double main = horizontal ? rect.X + rect.Width / 2 : rect.Y + rect.Height / 2;
                pitchedRoundTrip &= RatingControlGeometry.ValueAt(main, pitchedRowLength, horizontal, pitch) == value;
            }
            c.True($"步长 {pitch} 的{(horizontal ? "横排" : "竖排")}居中星排在更宽行内往返一致", pitchedRoundTrip);
        }
    }

    private static void RunCompactCluster(Checks c)
    {
        c.Section("紧凑星簇");
        double thickness = RatingControlGeometry.Thickness;
        double slot = RatingControlGeometry.Slot;
        int noConflictCount = RatingControlGeometry.CompactItemCount(false);
        int conflictCount = RatingControlGeometry.CompactItemCount(true);
        c.Equal("无冲突五个条目", RatingControlGeometry.SlotCount - 1, noConflictCount);
        c.Equal("冲突时加三角共六个条目", RatingControlGeometry.SlotCount, conflictCount);

        double capsule165 = 165;
        c.True("165 胶囊无冲突步长等于可用长度除以条目间隔数",
            Near(RatingControlGeometry.CompactStep(capsule165, false),
                (capsule165 - thickness) / (noConflictCount - 1)));
        c.True("165 胶囊冲突步长等于可用长度除以条目间隔数",
            Near(RatingControlGeometry.CompactStep(capsule165, true),
                (capsule165 - thickness) / (conflictCount - 1)));
        double minCapsule = DesignTokens.RatingCompactMinLength;
        c.True("最短胶囊无冲突与有冲突步长按可用长度均分",
            Near(RatingControlGeometry.CompactStep(minCapsule, false),
                    (minCapsule - thickness) / (noConflictCount - 1))
                && Near(RatingControlGeometry.CompactStep(minCapsule, true),
                    (minCapsule - thickness) / (conflictCount - 1)));
        double longCapsule = thickness + 2 * (noConflictCount - 1) * slot;
        c.True("步长不超过展开态格宽", Near(RatingControlGeometry.CompactStep(longCapsule, false), slot));
        c.True("胶囊短于控件厚度时步长为 0",
            Near(RatingControlGeometry.CompactStep(thickness - 1, false), 0));

        double radius = thickness / 2;
        c.True("165 无冲突星 1 中心落在左端半圆圆心",
            Near(capsule165 / 2.0 + RatingControlGeometry.CompactOffset(1, false, true, capsule165), radius));
        c.True("165 无冲突星 5 中心落在右端半圆圆心",
            Near(capsule165 / 2.0 + RatingControlGeometry.CompactOffset(5, false, true, capsule165),
                capsule165 - radius));
        c.True("无冲突星 3 在胶囊中心",
            Near(RatingControlGeometry.CompactOffset(3, false, true, capsule165), 0));
        var even = true;
        for (int item = 1; item < noConflictCount; item++)
            even &= Near(RatingControlGeometry.CompactOffset(item + 1, false, true, 120)
                - RatingControlGeometry.CompactOffset(item, false, true, 120),
                RatingControlGeometry.CompactStep(120, false));
        c.True("无冲突相邻星等距", even);
        c.True("无冲突时 0 号条目偏移为 0",
            Near(RatingControlGeometry.CompactOffset(0, false, true, capsule165), 0));

        c.True("165 冲突时三角在左端半圆圆心",
            Near(capsule165 / 2.0 + RatingControlGeometry.CompactOffset(0, true, true, capsule165), radius));
        c.True("冲突时星 1 紧随三角一个步长",
            Near(RatingControlGeometry.CompactOffset(1, true, true, capsule165)
                    - RatingControlGeometry.CompactOffset(0, true, true, capsule165),
                RatingControlGeometry.CompactStep(capsule165, true)));
        c.True("165 冲突时星 5 在右端半圆圆心",
            Near(capsule165 / 2.0 + RatingControlGeometry.CompactOffset(5, true, true, capsule165),
                capsule165 - radius));
        double lastOffset = ((noConflictCount - 1) - (noConflictCount - 1) / 2) * slot;
        c.True("步长封顶后整簇居中",
            Near(RatingControlGeometry.CompactOffset(1, false, true, longCapsule)
                    + RatingControlGeometry.CompactOffset(5, false, true, longCapsule), 0)
            && Near(RatingControlGeometry.CompactOffset(5, false, true, longCapsule), lastOffset));
        c.True("竖排偏移取反（星 1 在底部）",
            Near(RatingControlGeometry.CompactOffset(1, false, false, capsule165), capsule165 / 2.0 - radius));
        c.True("竖排冲突时三角偏移取反",
            Near(RatingControlGeometry.CompactOffset(0, true, false, capsule165), capsule165 / 2.0 - radius));

        double minStep = RatingControlGeometry.CompactClusterMinStep;
        double cluster5Threshold = thickness + (noConflictCount - 1) * minStep;
        double cluster6Threshold = thickness + (conflictCount - 1) * minStep;
        c.Equal("无冲突低于星簇最小步长阈值切为图标加数字", RatingCompactStyle.Badge,
            RatingControlGeometry.ResolveCompactStyle(cluster5Threshold - 1, false));
        c.Equal("无冲突达到星簇最小步长阈值保持星簇", RatingCompactStyle.Cluster,
            RatingControlGeometry.ResolveCompactStyle(cluster5Threshold, false));
        c.Equal("冲突态在五图标阈值处仍为图标加数字（六图标更密）", RatingCompactStyle.Badge,
            RatingControlGeometry.ResolveCompactStyle(cluster5Threshold, true));
        c.Equal("冲突态低于六图标阈值切为图标加数字", RatingCompactStyle.Badge,
            RatingControlGeometry.ResolveCompactStyle(cluster6Threshold - 1, true));
        c.Equal("冲突态达到六图标阈值保持星簇", RatingCompactStyle.Cluster,
            RatingControlGeometry.ResolveCompactStyle(cluster6Threshold, true));
        c.Equal("最短胶囊无冲突与冲突均为图标加数字", RatingCompactStyle.Badge,
            RatingControlGeometry.ResolveCompactStyle(minCapsule, false));
        c.Equal("最短胶囊冲突态为图标加数字", RatingCompactStyle.Badge,
            RatingControlGeometry.ResolveCompactStyle(minCapsule, true));

        double badgeGap = RatingControlGeometry.CompactBadgeGap;
        var hBadge = RatingControlGeometry.CompactBadgeLayout(88, thickness, true, 20, 18, 10, 11);
        c.True("横排图标在数字左侧且间隔为 CompactBadgeGap",
            Near(hBadge.Digit.X - hBadge.Icon.MaxX, badgeGap) && hBadge.Icon.X < hBadge.Digit.X);
        c.True("横排图标与数字整体水平居中且各自垂直居中",
            Near(hBadge.Icon.X, 88 - hBadge.Digit.MaxX)
            && Near(hBadge.Icon.Y + hBadge.Icon.Height / 2, thickness / 2)
            && Near(hBadge.Digit.Y + hBadge.Digit.Height / 2, thickness / 2));

        var vBadge = RatingControlGeometry.CompactBadgeLayout(thickness, 86, false, 20, 18, 10, 11);
        c.True("竖排图标在数字上方且间隔为 CompactBadgeGap",
            Near(vBadge.Digit.Y - vBadge.Icon.MaxY, badgeGap) && vBadge.Icon.Y < vBadge.Digit.Y);
        c.True("竖排图标与数字整体垂直居中且各自水平居中",
            Near(vBadge.Icon.Y, 86 - vBadge.Digit.MaxY)
            && Near(vBadge.Icon.X + vBadge.Icon.Width / 2, thickness / 2)
            && Near(vBadge.Digit.X + vBadge.Digit.Width / 2, thickness / 2));

        var zeroBadge = RatingControlGeometry.CompactBadgeLayout(thickness, 86, false, 20, 18, 10, 11, showDigit: false);
        c.True("0 星不显示数字时仅单图标双轴居中且数字矩形为空",
            Near(zeroBadge.Icon.X + zeroBadge.Icon.Width / 2, thickness / 2)
            && Near(zeroBadge.Icon.Y + zeroBadge.Icon.Height / 2, 43)
            && zeroBadge.Digit.Width == 0 && zeroBadge.Digit.Height == 0);
    }

    private static void RunPopupDirection(Checks c)
    {
        c.Section("星级弹窗方向表");
        var table = new (ScreenForm Form, bool RowLayout, bool NotchOnLeft, RatingPopupAnchor Anchor, RatingPopupDirection Expected)[]
        {
            (ScreenForm.Wide, true, false, RatingPopupAnchor.Control, RatingPopupDirection.Up),
            (ScreenForm.Wide, true, true, RatingPopupAnchor.Control, RatingPopupDirection.Up),
            (ScreenForm.Wide, true, false, RatingPopupAnchor.Card, RatingPopupDirection.Down),
            (ScreenForm.Wide, true, true, RatingPopupAnchor.Card, RatingPopupDirection.Down),
            (ScreenForm.Wide, false, false, RatingPopupAnchor.Control, RatingPopupDirection.Left),
            (ScreenForm.Wide, false, true, RatingPopupAnchor.Control, RatingPopupDirection.Left),
            (ScreenForm.Wide, false, false, RatingPopupAnchor.Card, RatingPopupDirection.Right),
            (ScreenForm.Wide, false, true, RatingPopupAnchor.Card, RatingPopupDirection.Right),
            (ScreenForm.PhonePortrait, true, false, RatingPopupAnchor.Control, RatingPopupDirection.Up),
            (ScreenForm.PhonePortrait, false, true, RatingPopupAnchor.Control, RatingPopupDirection.Up),
            (ScreenForm.PhonePortrait, true, false, RatingPopupAnchor.Card, RatingPopupDirection.Up),
            (ScreenForm.PhonePortrait, false, true, RatingPopupAnchor.Card, RatingPopupDirection.Up),
            (ScreenForm.PhoneLandscape, true, true, RatingPopupAnchor.Control, RatingPopupDirection.Left),
            (ScreenForm.PhoneLandscape, false, true, RatingPopupAnchor.Control, RatingPopupDirection.Left),
            (ScreenForm.PhoneLandscape, true, false, RatingPopupAnchor.Control, RatingPopupDirection.Right),
            (ScreenForm.PhoneLandscape, false, false, RatingPopupAnchor.Control, RatingPopupDirection.Right),
            (ScreenForm.PhoneLandscape, true, true, RatingPopupAnchor.Card, RatingPopupDirection.Right),
            (ScreenForm.PhoneLandscape, false, true, RatingPopupAnchor.Card, RatingPopupDirection.Right),
            (ScreenForm.PhoneLandscape, true, false, RatingPopupAnchor.Card, RatingPopupDirection.Left),
            (ScreenForm.PhoneLandscape, false, false, RatingPopupAnchor.Card, RatingPopupDirection.Left),
        };

        foreach (var (form, rowLayout, notchOnLeft, anchor, expected) in table)
        {
            var actual = RatingControlGeometry.PopupDirection(form, rowLayout, notchOnLeft, anchor);
            c.True($"{form}/{(rowLayout ? "行" : "列")}/刘海{(notchOnLeft ? "左" : "右")}/"
                + $"{(anchor == RatingPopupAnchor.Control ? "控件" : "卡片")} 向 {expected}",
                actual == expected, "实际 " + actual);
        }
    }

    private static void RunPopupPlacement(Checks c)
    {
        c.Section("星级弹窗落位");
        var anchor = new LayoutRect(250, 300, 20, 20);
        var bounds = new LayoutRect(0, 0, 500, 500);
        double gap = DesignTokens.RatingPopupGap;
        double width = 200;
        double height = 100;
        double centeredX = anchor.X + anchor.Width / 2 - width / 2;
        double centeredY = anchor.Y + anchor.Height / 2 - height / 2;

        var up = RatingControlGeometry.PlacePopup(anchor, bounds, width, height, RatingPopupDirection.Up, gap);
        c.True("向上：主轴居中、底边距入口取弹窗间距令牌",
            Near(up.X, centeredX) && Near(up.Y, anchor.Y - gap - height), RectText(up));
        var down = RatingControlGeometry.PlacePopup(anchor, bounds, width, height, RatingPopupDirection.Down, gap);
        c.True("向下：主轴居中、顶边距入口取弹窗间距令牌",
            Near(down.X, centeredX) && Near(down.Y, anchor.MaxY + gap), RectText(down));
        var left = RatingControlGeometry.PlacePopup(anchor, bounds, width, height, RatingPopupDirection.Left, gap);
        c.True("向左：交叉轴居中、右边距入口取弹窗间距令牌",
            Near(left.X, anchor.X - gap - width) && Near(left.Y, centeredY), RectText(left));
        var right = RatingControlGeometry.PlacePopup(anchor, bounds, width, height, RatingPopupDirection.Right, gap);
        c.True("向右：交叉轴居中、左边距入口取弹窗间距令牌",
            Near(right.X, anchor.MaxX + gap) && Near(right.Y, centeredY), RectText(right));

        var topClamp = RatingControlGeometry.PlacePopup(
            new LayoutRect(300, 50, 20, 20), bounds, width, height, RatingPopupDirection.Up, gap);
        c.True("向上越界夹到边界顶边", Near(topClamp.Y, bounds.Y), RectText(topClamp));
        var bottomClamp = RatingControlGeometry.PlacePopup(
            new LayoutRect(300, 450, 20, 20), bounds, width, height, RatingPopupDirection.Down, gap);
        c.True("向下越界夹到边界底边", Near(bottomClamp.Y, bounds.MaxY - height), RectText(bottomClamp));
        var leftClamp = RatingControlGeometry.PlacePopup(
            new LayoutRect(100, 300, 20, 20), bounds, width, height, RatingPopupDirection.Left, gap);
        c.True("向左越界夹到边界左边", Near(leftClamp.X, bounds.X), RectText(leftClamp));
        var rightClamp = RatingControlGeometry.PlacePopup(
            new LayoutRect(450, 300, 20, 20), bounds, width, height, RatingPopupDirection.Right, gap);
        c.True("向右越界夹到边界右边", Near(rightClamp.X, bounds.MaxX - width), RectText(rightClamp));

        var inside = true;
        foreach (var direction in Enum.GetValues<RatingPopupDirection>())
        {
            var rect = RatingControlGeometry.PlacePopup(anchor, bounds, width, height, direction, gap);
            inside &= rect.X >= bounds.X - Epsilon && rect.Y >= bounds.Y - Epsilon
                && rect.MaxX <= bounds.MaxX + Epsilon && rect.MaxY <= bounds.MaxY + Epsilon;
        }
        c.True("四向落位在边界容得下时始终留在边界内", inside);
    }

    private static void RunExternalInBand(Checks c)
    {
        c.Section("弹窗外起手的取消带");
        double thickness = RatingControlGeometry.Thickness;
        double popupRowLength = RatingControlGeometry.SlotCount * RatingPopupLayout.Slot;
        double halfPitch = popupRowLength / RatingControlGeometry.SlotCount / 2;
        double cancelSlop = RatingControlGeometry.CancelSlop;

        // 行布局控制栏的紧凑胶囊：弹窗在其上方，星排横排。
        var anchor = new LayoutRect(100, 300, thickness * 2, thickness);
        var panel = new LayoutRect(40, 200, 200, 92);
        var row = new LayoutRect(48, 230, popupRowLength, thickness);
        double rowCrossLow = Math.Min(anchor.Y, panel.Y) - cancelSlop;
        double rowCrossHigh = Math.Max(anchor.MaxY, panel.MaxY) + cancelSlop;
        double rowMainLow = row.X - halfPitch;
        double rowMainHigh = row.MaxX + halfPitch;
        double rowCenterX = anchor.X + anchor.Width / 2;
        double rowInsideY = anchor.Y + anchor.Height / 2;
        c.True("横排星排：带内起点可继续预览",
            RatingControlGeometry.ExternalInBand(rowCenterX, rowInsideY, anchor, panel, row, true));
        c.True("横排星排：交叉轴越出取消阈值即取消",
            !RatingControlGeometry.ExternalInBand(rowCenterX, rowCrossHigh + 1, anchor, panel, row, true)
            && !RatingControlGeometry.ExternalInBand(rowCenterX, rowCrossLow - 1, anchor, panel, row, true));
        c.True("横排星排：主轴恰好落在星排端点外半格仍可预览",
            RatingControlGeometry.ExternalInBand(rowMainHigh, rowInsideY, anchor, panel, row, true)
            && RatingControlGeometry.ExternalInBand(rowMainLow, rowInsideY, anchor, panel, row, true));
        c.True("横排星排：主轴越出星排两端半格即无预览",
            !RatingControlGeometry.ExternalInBand(rowMainHigh + .01, rowInsideY, anchor, panel, row, true)
            && !RatingControlGeometry.ExternalInBand(rowMainLow - .01, rowInsideY, anchor, panel, row, true));

        // 列布局控制栏：弹窗在控件左侧，星排竖排。
        var columnAnchor = new LayoutRect(300, 100, thickness, RatingControlGeometry.ExpandedLength);
        var columnPanel = new LayoutRect(180, 51, 112, 322);
        var columnRow = new LayoutRect(214, 101, thickness, popupRowLength);
        double columnCrossLow = Math.Min(columnAnchor.X, columnPanel.X) - cancelSlop;
        double columnCrossHigh = Math.Max(columnAnchor.MaxX, columnPanel.MaxX) + cancelSlop;
        double columnMainLow = columnRow.Y - halfPitch;
        double columnMainHigh = columnRow.MaxY + halfPitch;
        double columnCenterX = columnAnchor.X + columnAnchor.Width / 2;
        double columnInsideY = columnRow.Y + columnRow.Height / 2;
        c.True("竖排星排向左弹窗：带内起点可继续预览",
            RatingControlGeometry.ExternalInBand(columnCenterX, columnInsideY,
                columnAnchor, columnPanel, columnRow, false));
        c.True("竖排星排向左弹窗：交叉轴两侧越界即取消",
            !RatingControlGeometry.ExternalInBand(columnCrossLow - 1, columnInsideY,
                    columnAnchor, columnPanel, columnRow, false)
            && !RatingControlGeometry.ExternalInBand(columnCrossHigh + 1, columnInsideY,
                    columnAnchor, columnPanel, columnRow, false));
        c.True("竖排星排向左弹窗：主轴越出星列两端半格即无预览",
            !RatingControlGeometry.ExternalInBand(columnCenterX, columnMainLow - .01,
                    columnAnchor, columnPanel, columnRow, false)
            && !RatingControlGeometry.ExternalInBand(columnCenterX, columnMainHigh + .01,
                    columnAnchor, columnPanel, columnRow, false)
            && RatingControlGeometry.ExternalInBand(columnCenterX, columnMainLow,
                    columnAnchor, columnPanel, columnRow, false));

        // 卡片长按：卡片在胶片栏内，弹窗在其右侧且被边界夹到上缘，星排因此比卡片更靠下。
        var cardAnchor = new LayoutRect(400, 10, FilmCardGeometry.Step(FilmCardTier.Large, true), 144);
        var cardPanel = new LayoutRect(cardAnchor.MaxX + DesignTokens.RatingPopupGap, 0, 112, 322);
        var cardRow = new LayoutRect(cardPanel.X + 34, 50, thickness, popupRowLength);
        double cardCrossLow = Math.Min(cardAnchor.X, cardPanel.X) - cancelSlop;
        double cardCrossHigh = Math.Max(cardAnchor.MaxX, cardPanel.MaxX) + cancelSlop;
        double cardMainLow = cardRow.Y - halfPitch;
        double cardMainHigh = cardRow.MaxY + halfPitch;
        c.True("卡片上缘的手指不再被夹成 5 星预览",
            !RatingControlGeometry.ExternalInBand(cardAnchor.X + cardAnchor.Width / 2, cardMainLow - 1,
                cardAnchor, cardPanel, cardRow, false));
        c.True("横向落到星列范围内的手指照常预览",
            RatingControlGeometry.ExternalInBand(cardAnchor.X + cardAnchor.Width / 2,
                cardRow.Y + cardRow.Height / 2, cardAnchor, cardPanel, cardRow, false));
        c.True("侧向弹窗远端越界即取消",
            !RatingControlGeometry.ExternalInBand(cardCrossHigh + 1, cardRow.Y + cardRow.Height / 2,
                cardAnchor, cardPanel, cardRow, false));
    }

    private static void RunGesture(Checks c)
    {
        c.Section("星级手势状态机");
        double slot = RatingControlGeometry.Slot;
        double tapOffset = RatingControlGeometry.TapSlop / 2;
        double overTap = RatingControlGeometry.TapSlop + 2;

        var tap = new RatingGesture(2);
        tap.Begin(0, 0, 4);
        var tapResult = tap.End(0, 0, 4, true);
        c.True("点按异值一次提交",
            tapResult.Outcome == RatingGestureOutcome.Commit && tapResult.Value == 4, ResultText(tapResult));

        var sameTap = new RatingGesture(2);
        sameTap.Begin(0, 0, 2);
        c.True("点按原值不写",
            sameTap.End(0, 0, 2, true).Outcome == RatingGestureOutcome.None);

        var forced = new RatingGesture(2, forceCommit: true);
        forced.Begin(0, 0, 2);
        var forcedResult = forced.End(0, 0, 2, true);
        c.True("冲突时同值也提交",
            forcedResult.Outcome == RatingGestureOutcome.Commit && forcedResult.Value == 2, ResultText(forcedResult));

        var slide = new RatingGesture(0);
        slide.Begin(0, 0, 1);
        bool changed = slide.Move(slot, 0, 2, true) && slide.Move(slot * 2, 0, 3, true)
            && slide.Move(slot * 3, 0, 4, true);
        c.True("滑动 1→2→3→4 每档都刷新预览", changed && slide.Preview == 4, "预览 " + slide.Preview);
        var slideResult = slide.End(slot * 4, 0, 4, true);
        c.True("抬手只提交最后值",
            slideResult.Outcome == RatingGestureOutcome.Commit && slideResult.Value == 4, ResultText(slideResult));

        var back = new RatingGesture(3);
        back.Begin(0, 0, 3);
        back.Move(slot, 0, 4, true);
        c.True("滑回原值不写", back.End(slot, 0, 3, true).Outcome == RatingGestureOutcome.None);

        var outOfBand = new RatingGesture(3);
        outOfBand.Begin(0, 0, 4);
        c.True("越出取消带预览清空", outOfBand.Move(0, 100, 4, false) && outOfBand.Preview is null);
        c.True("抬起仍在取消带内不写", outOfBand.End(0, 100, 4, false).Outcome == RatingGestureOutcome.None);

        var reenter = new RatingGesture(3);
        reenter.Begin(0, 0, 2);
        reenter.Move(0, 100, 2, false);
        reenter.Move(0, 0, 4, true);
        var reenterResult = reenter.End(0, 0, 4, true);
        c.True("回到带内后抬手提交",
            reenterResult.Outcome == RatingGestureOutcome.Commit && reenterResult.Value == 4, ResultText(reenterResult));

        var cancelled = new RatingGesture(2);
        cancelled.Begin(0, 0, 5);
        cancelled.Cancel();
        c.True("取消后抬手不写", cancelled.End(0, 0, 5, true).Outcome == RatingGestureOutcome.None);
        c.True("第二次抬手同样不写（一次手势最多一次提交）",
            cancelled.End(0, 0, 5, true).Outcome == RatingGestureOutcome.None);

        var deferredTap = new RatingGesture(2, deferPreview: true);
        bool firstPreview = deferredTap.Begin(0, 0, 4);
        bool smallMove = deferredTap.Move(tapOffset, tapOffset, 4, true);
        c.True("延迟预览在阈值内不产生预览",
            !firstPreview && !smallMove && deferredTap.Preview is null);
        var deferredTapResult = deferredTap.End(tapOffset, tapOffset, 4, true);
        c.True("延迟预览未越阈值抬手保持弹窗",
            deferredTapResult.Outcome == RatingGestureOutcome.KeepPopup && deferredTapResult.Value == 2,
            ResultText(deferredTapResult));

        var deferredSlide = new RatingGesture(2, deferPreview: true);
        deferredSlide.Begin(0, 0, 4);
        int deferredDisplay = deferredSlide.DisplayValue;
        c.True("延迟预览越阈值后出现预览",
            deferredSlide.Move(overTap, 0, 4, true) && deferredSlide.Preview == 4);
        c.True("延迟预览直接落到异值触发选择触感",
            RatingGestureFeedback.SelectionChanged(deferredDisplay, deferredSlide.Preview));
        var deferredSlideResult = deferredSlide.End(overTap, 0, 4, true);
        c.True("延迟预览越阈值后抬手提交",
            deferredSlideResult.Outcome == RatingGestureOutcome.Commit && deferredSlideResult.Value == 4,
            ResultText(deferredSlideResult));

        var deferredOriginal = new RatingGesture(2, deferPreview: true);
        deferredOriginal.Begin(0, 0, 2);
        int originalDisplay = deferredOriginal.DisplayValue;
        bool originalPreview = deferredOriginal.Move(overTap, 0, 2, true);
        c.True("延迟预览以原值起手仍建立预览但不触发选择触感",
            originalPreview && deferredOriginal.Preview == 2
            && !RatingGestureFeedback.SelectionChanged(originalDisplay, deferredOriginal.Preview));

        outOfBand.Begin(0, 0, 4);
        int cancelDisplay = outOfBand.DisplayValue;
        outOfBand.Move(0, 100, 4, false);
        c.True("清空预览不触发选择触感",
            !RatingGestureFeedback.SelectionChanged(cancelDisplay, outOfBand.Preview));

        var zeroPopup = new RatingGesture(3, zeroOpensPopup: true);
        zeroPopup.Begin(0, 0, 0);
        var zeroPopupResult = zeroPopup.End(0, 0, 0, true);
        c.True("0 号格改为打开弹窗",
            zeroPopupResult.Outcome == RatingGestureOutcome.OpenPopup && zeroPopupResult.Value == 0,
            ResultText(zeroPopupResult));

        var zeroValue = new RatingGesture(2, zeroOpensPopup: true);
        zeroValue.Begin(0, 0, 3);
        var zeroValueResult = zeroValue.End(0, 0, 3, true);
        c.True("非 0 号格仍正常提交",
            zeroValueResult.Outcome == RatingGestureOutcome.Commit && zeroValueResult.Value == 3,
            ResultText(zeroValueResult));
    }

    private static void RunCompactDragZone(Checks c)
    {
        c.Section("紧凑态三区几何");
        c.Equal("滑动步长取手势滑动步距令牌", DesignTokens.RatingGestureSlideStep,
            RatingControlGeometry.SlideStep);

        var selectorRow = RatingPopupLayout.Selector(RatingPopupLayout.Slot, true);
        var selectorPanel = RatingPopupLayout.PanelSize([selectorRow]);
        double panelWidth = selectorPanel.Width;
        double panelHeight = selectorPanel.Height;
        double thickness = RatingControlGeometry.Thickness;
        double entryWidth = thickness * 2;
        double gap = DesignTokens.RatingPopupGap;

        // 竖屏底栏：控件在上、浮窗向上展开，星排主轴横排。
        var upAnchor = new LayoutRect(250, 300, entryWidth, thickness);
        var upPanel = new LayoutRect(upAnchor.X + upAnchor.Width / 2 - panelWidth / 2,
            upAnchor.Y - gap - panelHeight, panelWidth, panelHeight);
        double upCenterX = upAnchor.X + upAnchor.Width / 2;
        double upSplitY = (upAnchor.Y + upPanel.MaxY) / 2;
        c.Equal("向上：控件侧屏幕边缘属于滑动区", RatingDragZone.Slide,
            RatingControlGeometry.ResolveCompactDragZone(upCenterX, upAnchor.Y + 100, upAnchor, upPanel,
                RatingPopupDirection.Up));
        c.Equal("向上：间距中线属于拖放区（含边界）", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(upCenterX, upSplitY, upAnchor, upPanel,
                RatingPopupDirection.Up));
        c.Equal("向上：浮窗中部属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(upCenterX, upPanel.Y + upPanel.Height / 2,
                upAnchor, upPanel, RatingPopupDirection.Up));
        c.Equal("向上：浮窗远端边缘仍属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(upCenterX, upPanel.Y, upAnchor, upPanel,
                RatingPopupDirection.Up));
        c.Equal("向上：越过浮窗远端即取消区", RatingDragZone.Cancel,
            RatingControlGeometry.ResolveCompactDragZone(upCenterX, upPanel.Y - .01, upAnchor, upPanel,
                RatingPopupDirection.Up));
        c.Equal("向上：滑动区在横向不截断", RatingDragZone.Slide,
            RatingControlGeometry.ResolveCompactDragZone(-5000, upAnchor.Y + 100, upAnchor, upPanel,
                RatingPopupDirection.Up));
        c.Equal("向上：拖放区在横向不截断", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(5000, upSplitY, upAnchor, upPanel,
                RatingPopupDirection.Up));

        // 向下展开：面板在控件下方。
        var downAnchor = new LayoutRect(250, 300, entryWidth, thickness);
        var downPanel = new LayoutRect(downAnchor.X + downAnchor.Width / 2 - panelWidth / 2,
            downAnchor.MaxY + gap, panelWidth, panelHeight);
        double downCenterX = downAnchor.X + downAnchor.Width / 2;
        double downSplitY = (downAnchor.MaxY + downPanel.Y) / 2;
        c.Equal("向下：控件侧属于滑动区", RatingDragZone.Slide,
            RatingControlGeometry.ResolveCompactDragZone(downCenterX, downSplitY - 1, downAnchor, downPanel,
                RatingPopupDirection.Down));
        c.Equal("向下：间距中线属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(downCenterX, downSplitY, downAnchor, downPanel,
                RatingPopupDirection.Down));
        c.Equal("向下：浮窗远端边缘属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(downCenterX, downPanel.MaxY, downAnchor, downPanel,
                RatingPopupDirection.Down));
        c.Equal("向下：越过浮窗远端即取消区", RatingDragZone.Cancel,
            RatingControlGeometry.ResolveCompactDragZone(downCenterX, downPanel.MaxY + .01, downAnchor, downPanel,
                RatingPopupDirection.Down));

        // 横屏左栏：控件在右、浮窗向左展开。
        var leftAnchor = new LayoutRect(250, 100, thickness, RatingControlGeometry.ExpandedLength);
        var leftPanel = new LayoutRect(130, 56, 112, 312);
        double leftCrossY = leftAnchor.Y + leftAnchor.Height / 2;
        c.Equal("向左：控件侧属于滑动区", RatingDragZone.Slide,
            RatingControlGeometry.ResolveCompactDragZone(leftAnchor.X + 100, leftCrossY, leftAnchor, leftPanel,
                RatingPopupDirection.Left));
        c.Equal("向左：浮窗中部属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(leftPanel.X + leftPanel.Width / 2, leftCrossY,
                leftAnchor, leftPanel, RatingPopupDirection.Left));
        c.Equal("向左：浮窗远端边缘属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(leftPanel.X, leftCrossY, leftAnchor, leftPanel,
                RatingPopupDirection.Left));
        c.Equal("向左：越过浮窗远端即取消区", RatingDragZone.Cancel,
            RatingControlGeometry.ResolveCompactDragZone(leftPanel.X - .01, leftCrossY, leftAnchor, leftPanel,
                RatingPopupDirection.Left));
        c.Equal("向左：拖放区在纵向不截断", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(leftPanel.X + leftPanel.Width / 2, -5000,
                leftAnchor, leftPanel, RatingPopupDirection.Left));

        // 横屏右栏：控件在左、浮窗向右展开，面板近缘与控件保持弹窗间距。
        var rightAnchor = new LayoutRect(250, 100, thickness, RatingControlGeometry.ExpandedLength);
        var rightPanel = new LayoutRect(rightAnchor.MaxX + gap, 56, 112, 312);
        double rightCrossY = rightAnchor.Y + rightAnchor.Height / 2;
        double rightSplitX = (rightAnchor.MaxX + rightPanel.X) / 2;
        c.Equal("向右：控件侧属于滑动区", RatingDragZone.Slide,
            RatingControlGeometry.ResolveCompactDragZone(rightSplitX - 1, rightCrossY, rightAnchor, rightPanel,
                RatingPopupDirection.Right));
        c.Equal("向右：间距中线属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(rightSplitX, rightCrossY, rightAnchor, rightPanel,
                RatingPopupDirection.Right));
        c.Equal("向右：浮窗远端边缘属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(rightPanel.MaxX, rightCrossY, rightAnchor, rightPanel,
                RatingPopupDirection.Right));
        c.Equal("向右：越过浮窗远端即取消区", RatingDragZone.Cancel,
            RatingControlGeometry.ResolveCompactDragZone(rightPanel.MaxX + .01, rightCrossY, rightAnchor,
                rightPanel, RatingPopupDirection.Right));

        // 间距为零：控件近边缘与浮窗近边缘重合，中线即该边，滑动区与拖放区零缝隙。
        var zeroAnchor = new LayoutRect(250, 300, entryWidth, thickness);
        var zeroPanel = new LayoutRect(zeroAnchor.X + zeroAnchor.Width / 2 - panelWidth / 2,
            zeroAnchor.Y - panelHeight, panelWidth, panelHeight);
        double zeroCenterX = zeroAnchor.X + zeroAnchor.Width / 2;
        c.Equal("零间距：中线以下仍是滑动区", RatingDragZone.Slide,
            RatingControlGeometry.ResolveCompactDragZone(zeroCenterX, zeroAnchor.Y + .01, zeroAnchor, zeroPanel,
                RatingPopupDirection.Up));
        c.Equal("零间距：中线属于拖放区", RatingDragZone.Drop,
            RatingControlGeometry.ResolveCompactDragZone(zeroCenterX, zeroAnchor.Y, zeroAnchor, zeroPanel,
                RatingPopupDirection.Up));

        c.Equal("增星主轴：横排取 x", 120d, RatingControlGeometry.IncreaseAxis(120, 500, true));
        c.Equal("增星主轴：竖排取 −y", -120d, RatingControlGeometry.IncreaseAxis(500, 120, false));
    }

    private static void RunCompactDragGesture(Checks c)
    {
        c.Section("紧凑态三区手势");
        var selectorRow = RatingPopupLayout.Selector(RatingPopupLayout.Slot, true);
        var selectorPanel = RatingPopupLayout.PanelSize([selectorRow]);
        double panelWidth = selectorPanel.Width;
        double panelHeight = selectorPanel.Height;
        double thickness = RatingControlGeometry.Thickness;
        double popupRowLength = RatingControlGeometry.SlotCount * RatingPopupLayout.Slot;
        double popupGap = DesignTokens.RatingPopupGap;
        double entryWidth = thickness * 2;

        var anchor = new LayoutRect(250, 300, entryWidth, thickness);
        var panel = new LayoutRect(anchor.X + anchor.Width / 2 - panelWidth / 2,
            anchor.Y - popupGap - panelHeight, panelWidth, panelHeight);
        var row = new LayoutRect(panel.X + RatingPopupLayout.EntryPadding,
            panel.Y + RatingPopupLayout.EntryPadding, popupRowLength, RatingPopupLayout.Slot);
        var start = (X: anchor.X + anchor.Width / 2, Y: anchor.Y + anchor.Height / 2);
        double pitch = row.Width / RatingControlGeometry.SlotCount;
        double RowCenterX(double value) => row.X + (value + 0.5) * pitch;
        double rowCenterY = row.Y + row.Height / 2;

        var tap = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        tap.Begin(start.X, start.Y);
        var tapResult = tap.End(start.X, start.Y);
        c.True("未越点按阈值即抬手保持弹窗",
            tapResult.Outcome == RatingGestureOutcome.KeepPopup && tapResult.Value == 2, ResultText(tapResult));

        double s = RatingControlGeometry.SlideStep;
        var small = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        small.Begin(start.X, start.Y);
        int smallDisplay = small.DisplayValue;
        bool smallChanged = small.Move(start.X + s - 1, start.Y);
        c.True("越过点按阈值但不足一个步距仍保持原星级且不触发选择触感",
            smallChanged && small.Preview == 2 && small.Moved
            && !RatingGestureFeedback.SelectionChanged(smallDisplay, small.Preview), "预览 " + small.Preview);
        c.True("不足一个步距抬手不写并收起",
            small.End(start.X + s - 1, start.Y).Outcome == RatingGestureOutcome.None);

        var step = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        step.Begin(start.X, start.Y);
        bool stepped = step.Move(start.X + s, start.Y) && step.Preview == 3
            && step.Move(start.X + s * 2, start.Y) && step.Preview == 4
            && step.Move(start.X + s * 4, start.Y) && step.Preview == 5;
        c.True($"滑动区按 {s:0.#} 点相对步进 2→3→4→5，单帧大步可循环进档", stepped, "预览 " + step.Preview);
        step.Move(start.X + s * 5, start.Y);
        bool boundary = step.Preview == 5 && step.Move(start.X + s * 4, start.Y) && step.Preview == 4;
        c.True($"到达 5 后继续外拉锚点跟手，反向 {s:0.#} 点立即降为 4", boundary, "预览 " + step.Preview);
        var stepResult = step.End(start.X + s * 4, start.Y);
        c.True("滑动区抬手只提交最终值",
            stepResult.Outcome == RatingGestureOutcome.Commit && stepResult.Value == 4, ResultText(stepResult));

        var large = new CompactRatingDragGesture(0, true, anchor, panel, row, RatingPopupDirection.Up);
        large.Begin(start.X, start.Y);
        int largeDisplay = large.DisplayValue;
        c.True($"单帧 {s * 5:0.#} 点从 0 直达 5并触发选择触感",
            large.Move(start.X + s * 5, start.Y) && large.Preview == 5
            && RatingGestureFeedback.SelectionChanged(largeDisplay, large.Preview), "预览 " + large.Preview);
        c.True($"到达 5 后反向 {s * 5:0.#} 点直达 0", large.Move(start.X, start.Y) && large.Preview == 0,
            "预览 " + large.Preview);
        large.Move(start.X - s, start.Y);
        c.True($"到达 0 后继续外拉锚点跟手，反向 {s:0.#} 点立即升为 1",
            large.Preview == 0 && large.Move(start.X, start.Y) && large.Preview == 1, "预览 " + large.Preview);

        var verticalAnchor = new LayoutRect(250, 100, thickness, RatingControlGeometry.ExpandedLength);
        var verticalPanel = new LayoutRect(130, 56, 112, 312);
        var verticalRow = new LayoutRect(142, 64, thickness, popupRowLength);
        var verticalStart = (X: verticalAnchor.X + verticalAnchor.Width / 2,
            Y: verticalAnchor.Y + verticalAnchor.Height / 2);
        var vertical = new CompactRatingDragGesture(2, false, verticalAnchor, verticalPanel, verticalRow,
            RatingPopupDirection.Left);
        vertical.Begin(verticalStart.X, verticalStart.Y);
        c.True("竖排向上拖动加星（s = −y）",
            vertical.Move(verticalStart.X, verticalStart.Y - s) && vertical.Preview == 3,
            "预览 " + vertical.Preview);
        c.True("竖排向下拖动减星", vertical.Move(verticalStart.X, verticalStart.Y) && vertical.Preview == 2,
            "预览 " + vertical.Preview);

        double dropX4 = RowCenterX(4);
        var drop = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        drop.Begin(start.X, start.Y);
        bool dropChanged = drop.Move(dropX4, rowCenterY);
        c.True("中区按星排绝对位置选星并给出 hover 与放大槽",
            dropChanged && drop.Preview == 4 && drop.DropHoverSlot == 4 && drop.ScaledSlot == 4,
            $"预览 {drop.Preview}，hover {drop.DropHoverSlot}，放大 {drop.ScaledSlot}");
        var dropResult = drop.End(dropX4, rowCenterY);
        c.True("中区抬手提交绝对位置值",
            dropResult.Outcome == RatingGestureOutcome.Commit && dropResult.Value == 4, ResultText(dropResult));

        var clamp = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        clamp.Begin(start.X, start.Y);
        c.True("中区越出星排左端夹到 0",
            clamp.Move(row.X - 1, rowCenterY) && clamp.Preview == 0, "预览 " + clamp.Preview);
        c.True("中区越出星排右端夹到 5",
            clamp.Move(row.MaxX + 1, rowCenterY) && clamp.Preview == 5, "预览 " + clamp.Preview);

        double cancelY = panel.Y - 1;
        var cancel = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        cancel.Begin(start.X, start.Y);
        cancel.Move(start.X, cancelY);
        c.True("进入取消区清空预览、hover 与放大",
            cancel.Preview is null && cancel.DropHoverSlot is null && cancel.ScaledSlot is null,
            $"区域 {cancel.Zone}，预览 {cancel.Preview}");
        c.True("取消区抬手不写", cancel.End(start.X, cancelY).Outcome == RatingGestureOutcome.None);

        double dropX5 = RowCenterX(5);
        var slideToDropToSlide = new CompactRatingDragGesture(2, true, anchor, panel, row,
            RatingPopupDirection.Up);
        slideToDropToSlide.Begin(start.X, start.Y);
        slideToDropToSlide.Move(start.X + s, start.Y);
        bool enteredDrop = slideToDropToSlide.Move(dropX5, rowCenterY)
            && slideToDropToSlide.Preview == 5;
        slideToDropToSlide.Move(dropX5, start.Y);
        bool backToSlide = slideToDropToSlide.Preview == 5 && slideToDropToSlide.DropHoverSlot is null;
        bool continued = slideToDropToSlide.Move(dropX5 - s, start.Y) && slideToDropToSlide.Preview == 4;
        c.True("下区→中区切换绝对位置，中区→下区以当前预览为新锚点续滑",
            enteredDrop && backToSlide && continued, $"预览 {slideToDropToSlide.Preview}");
        var crossResult = slideToDropToSlide.End(dropX5 - s, start.Y);
        c.True("跨区后抬手提交续滑值",
            crossResult.Outcome == RatingGestureOutcome.Commit && crossResult.Value == 4,
            ResultText(crossResult));

        var cancelToDrop = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        cancelToDrop.Begin(start.X, start.Y);
        cancelToDrop.Move(start.X, cancelY);
        c.True("上区→中区恢复绝对位置与 hover",
            cancelToDrop.Move(RowCenterX(3), rowCenterY) && cancelToDrop.Preview == 3
            && cancelToDrop.DropHoverSlot == 3,
            "预览 " + cancelToDrop.Preview);

        var cancelToSlide = new CompactRatingDragGesture(2, true, anchor, panel, row,
            RatingPopupDirection.Up);
        cancelToSlide.Begin(start.X, start.Y);
        cancelToSlide.Move(start.X, cancelY);
        c.True("上区→下区以原星级为基值恢复相对滑动",
            cancelToSlide.Move(start.X, start.Y) && cancelToSlide.Preview == 2
            && cancelToSlide.Move(start.X + s, start.Y) && cancelToSlide.Preview == 3,
            "预览 " + cancelToSlide.Preview);

        double sameDropX = RowCenterX(2);
        var sameDrop = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        sameDrop.Begin(start.X, start.Y);
        sameDrop.Move(sameDropX, rowCenterY);
        c.True("中区落回原值不写", sameDrop.End(sameDropX, rowCenterY).Outcome == RatingGestureOutcome.None);
        var forcedSame = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up,
            forceCommit: true);
        forcedSame.Begin(start.X, start.Y);
        forcedSame.Move(sameDropX, rowCenterY);
        c.True("强制提交时中区同值也写",
            forcedSame.End(sameDropX, rowCenterY).Outcome == RatingGestureOutcome.Commit);

        // 浮窗与控件几乎贴近：中区近边界离落点不足点按阈值，进入中区仍视为已拖拽。
        double closeGap = Math.Max(1, RatingControlGeometry.TapSlop - 1);
        var closePanel = new LayoutRect(panel.X, anchor.Y - closeGap - panelHeight, panelWidth, panelHeight);
        var closeDrop = new CompactRatingDragGesture(2, true, anchor, closePanel, row, RatingPopupDirection.Up);
        double closeSplitY = (anchor.Y + closePanel.MaxY) / 2;
        double closeDelta = Math.Max(.01, RatingControlGeometry.TapSlop / 4);
        double closeStartY = closeSplitY + closeDelta;
        double closeMoveY = closeSplitY - closeDelta;
        closeDrop.Begin(start.X, closeStartY);
        bool earlyDrop = closeDrop.Move(start.X, closeMoveY) && closeDrop.Zone == RatingDragZone.Drop;
        c.True("特殊场景下位移未超点按阈值，进入中区即不再按点按处理",
            earlyDrop && closeDrop.Moved, $"区域 {closeDrop.Zone}，位移 {closeStartY - closeMoveY:0.##}");
        var earlyResult = closeDrop.End(start.X, closeMoveY);
        c.True("进入中区后抬手按拖放语义提交",
            earlyResult.Outcome is RatingGestureOutcome.Commit or RatingGestureOutcome.None,
            ResultText(earlyResult));

        var once = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        once.Begin(start.X, start.Y);
        once.Move(dropX4, rowCenterY);
        var first = once.End(dropX4, rowCenterY);
        bool secondMove = once.Move(RowCenterX(5), rowCenterY);
        var second = once.End(RowCenterX(5), rowCenterY);
        c.True("一次手势最多提交一次，结束后移动与再次抬手都不写",
            first.Outcome == RatingGestureOutcome.Commit && first.Value == 4 && !secondMove
            && second.Outcome == RatingGestureOutcome.None && second.Value == 2,
            $"{ResultText(first)} / {ResultText(second)}");

        var cancelled = new CompactRatingDragGesture(2, true, anchor, panel, row, RatingPopupDirection.Up);
        cancelled.Begin(start.X, start.Y);
        cancelled.Move(dropX4, rowCenterY);
        cancelled.Cancel();
        c.True("系统取消后抬手不写", cancelled.End(dropX4, rowCenterY).Outcome == RatingGestureOutcome.None);
    }

    private static void RunPopupLayout(Checks c)
    {
        c.Section("星级弹窗条目排版");
        double padding = RatingPopupLayout.Padding;
        double entryPadding = RatingPopupLayout.EntryPadding;
        double entrySpacing = RatingPopupLayout.EntrySpacing;
        double labelGap = RatingPopupLayout.LabelGap;
        double metaLineGap = RatingPopupLayout.MetaLineGap;
        double dividerHeight = RatingPopupLayout.DividerHeight;
        double infoHeight = RatingPopupLayout.InfoHeight;
        double pitch = RatingPopupLayout.Slot;
        double contentWidth = RatingControlGeometry.SlotCount * pitch;
        double mainAxisInsets = 2 * (padding + entryPadding);
        double entryWidth = contentWidth + 2 * entryPadding;

        c.Equal("横排弹窗星排外占用等于面板与条目两侧内边距之和", mainAxisInsets,
            RatingPopupLayout.MainAxisInsets);
        c.Equal("标准步长下条目宽等于六格星排加两侧条目内边距", entryWidth,
            RatingPopupLayout.EntryWidth(pitch));

        c.Equal("空间充裕时步长取标准上限", pitch,
            RatingPopupLayout.Pitch(1000, RatingPopupLayout.MainAxisInsets));
        c.Equal("空间不足时步长取下限", RatingPopupLayout.MinSlot,
            RatingPopupLayout.Pitch(RatingPopupLayout.MainAxisInsets, RatingPopupLayout.MainAxisInsets));
        double midPitch = (RatingPopupLayout.MinSlot + pitch) / 2;
        double midAvailable = RatingPopupLayout.MainAxisInsets + midPitch * RatingControlGeometry.SlotCount;
        c.Equal("中间空间向下取整", Math.Floor(midPitch),
            RatingPopupLayout.Pitch(midAvailable, RatingPopupLayout.MainAxisInsets));
        double androidSlot = DesignTokens.RatingPopupSlotAndroid;
        c.Equal("平台步长上限覆写取 Android 令牌", androidSlot,
            RatingPopupLayout.Pitch(10000, RatingPopupLayout.MainAxisInsets, maxSlot: androidSlot));
        c.Equal("平台步长上限覆写时下限仍取最短步长令牌", RatingPopupLayout.MinSlot,
            RatingPopupLayout.Pitch(RatingPopupLayout.MainAxisInsets, RatingPopupLayout.MainAxisInsets,
                maxSlot: androidSlot));

        double singleLineHeight = entryPadding * 2 + infoHeight + labelGap + pitch;
        var row = RatingPopupLayout.SingleRow(80, 60, pitch);
        c.True("单行条目放得下时间时显示时间", !row.TwoLines && row.Time.Width > 0);
        c.Equal("单行条目宽等于六格星排加两侧条目内边距", entryWidth, row.Width);
        c.Equal("单行条目高等于两侧条目内边距加信息行、标签间距与星排步长", singleLineHeight, row.Height);
        c.Equal("单行文件名让出右侧时间宽与标签间距", contentWidth - labelGap - 60, row.Name.Width);
        c.Equal("时间贴右内边距", row.Width - entryPadding, row.Time.X + row.Time.Width);
        c.Equal("单行星排顶边等于条目内边距加信息行与标签间距", entryPadding + infoHeight + labelGap,
            row.Stars.Y);
        c.Equal("单行星排宽等于六格星排", contentWidth, row.Stars.Width);
        c.True("单行条目星排横排", row.StarsHorizontal);

        var noTime = RatingPopupLayout.SingleRow(250, 60, pitch);
        c.True("文件名放不下时不显示时间",
            noTime.Time.Width == 0 && noTime.Name.Width == contentWidth,
            $"时间宽 {noTime.Time.Width}，文件名宽 {noTime.Name.Width}");

        c.Equal("无冲突卡片显示横排卡片条目", RatingPopupMode.Card,
            RatingPopupLayout.ResolveMode(RatingPopupAnchor.Card, false));
        c.Equal("无冲突控件显示星级胶囊", RatingPopupMode.Selector,
            RatingPopupLayout.ResolveMode(RatingPopupAnchor.Control, false));
        c.Equal("冲突卡片显示来源条目", RatingPopupMode.Sources,
            RatingPopupLayout.ResolveMode(RatingPopupAnchor.Card, true));
        c.Equal("冲突控件显示来源条目", RatingPopupMode.Sources,
            RatingPopupLayout.ResolveMode(RatingPopupAnchor.Control, true));

        var selectorRow = RatingPopupLayout.Selector(pitch, true);
        var selectorColumn = RatingPopupLayout.Selector(pitch, false);
        double selectorPanelWidth = contentWidth + entryPadding * 2 + padding * 2;
        double selectorPanelHeight = pitch + entryPadding * 2 + padding * 2;
        c.Equal("横排选择器面板尺寸取星排宽、条目内边距与面板内边距之和",
            (selectorPanelWidth, selectorPanelHeight), RatingPopupLayout.PanelSize([selectorRow]));
        c.Equal("竖排选择器面板尺寸交换宽高",
            (selectorPanelHeight, selectorPanelWidth), RatingPopupLayout.PanelSize([selectorColumn]));
        c.True("选择器的六个方格沿入口主轴等距排列",
            selectorRow.StarsHorizontal && !selectorColumn.StarsHorizontal
            && selectorRow.Stars == new LayoutRect(entryPadding, entryPadding, contentWidth, pitch)
            && selectorColumn.Stars == new LayoutRect(entryPadding, entryPadding, pitch, contentWidth));
        c.True("选择器无文件信息",
            selectorRow.Name == default && selectorRow.Time == default
            && selectorColumn.Name == default && selectorColumn.Time == default);

        double sourceBadgeWidth = 40;
        double sourceStatusWidth = 50;
        double sourceMetaWidth = sourceBadgeWidth + labelGap + sourceStatusWidth;
        var source = RatingPopupLayout.Source(100, sourceBadgeWidth, sourceStatusWidth, pitch);
        c.True("来源条目短文件名保持单行", !source.TwoLines);
        c.Equal("来源条目文件名让出信息宽", contentWidth - labelGap - sourceMetaWidth, source.Name.Width);
        c.Equal("来源条目星排顶边等于条目内边距加信息行与标签间距", entryPadding + infoHeight + labelGap,
            source.Stars.Y);
        c.Equal("来源条目高等于两侧条目内边距加信息行、标签间距与星排步长", singleLineHeight, source.Height);
        c.Equal("来源状态贴右内边距", source.Width - entryPadding, source.Status.X + source.Status.Width);
        c.Equal("来源标签在状态左侧留标签间距",
            source.Width - entryPadding - sourceStatusWidth - labelGap - sourceBadgeWidth, source.Badge.X);
        c.Equal("来源信息行与文件名同高", entryPadding, source.Status.Y);

        var longSource = RatingPopupLayout.Source(200, sourceBadgeWidth, sourceStatusWidth, pitch);
        double twoLineMetaY = entryPadding + infoHeight + metaLineGap;
        double twoLineHeight = entryPadding * 2 + infoHeight * 2 + metaLineGap + labelGap + pitch;
        double twoLineStarsY = twoLineMetaY + infoHeight + labelGap;
        c.True("来源条目长文件名改为双行", longSource.TwoLines);
        c.Equal("双行文件名占满星排宽", contentWidth, longSource.Name.Width);
        c.Equal("双行信息行下移条目内边距加信息行与元信息间距", twoLineMetaY, longSource.Status.Y);
        c.Equal("双行星排顶边等于信息行下移加信息行与标签间距", twoLineStarsY, longSource.Stars.Y);
        c.Equal("双行来源条目高等于两侧内边距加两行信息、元信息间距、标签间距与星排步长",
            twoLineHeight, longSource.Height);

        var clampedSource = RatingPopupLayout.Source(100, sourceBadgeWidth, 300, pitch);
        double clampedStatusWidth = Math.Max(0, contentWidth - sourceBadgeWidth - labelGap);
        c.Equal("状态宽超限时夹进星排宽", clampedStatusWidth, clampedSource.Status.Width);
        c.Equal("夹取后状态仍贴右内边距", clampedSource.Width - entryPadding,
            clampedSource.Status.X + clampedSource.Status.Width);
        c.True("夹取后标签与状态仍靠右且不越界",
            clampedSource.Badge.X >= RatingPopupLayout.EntryPadding - Epsilon
            && clampedSource.Status.X >= clampedSource.Badge.X + clampedSource.Badge.Width - Epsilon);

        var entries = new[] { row, longSource, row };
        var panel = RatingPopupLayout.PanelSize(entries);
        double entriesPanelWidth = entryWidth + padding * 2;
        double entriesPanelHeight = padding * 2 + row.Height * 2 + longSource.Height + entrySpacing * 2;
        c.True("三条目面板宽取条目宽加两侧面板内边距", Near(panel.Width, entriesPanelWidth),
            panel.Width.ToString("0.##"));
        c.True("三条目面板高等于上下内边距、三条目高与两条间距", Near(panel.Height, entriesPanelHeight),
            panel.Height.ToString("0.##"));
        double expectedEntryTop1 = padding + row.Height + entrySpacing;
        double expectedEntryTop2 = expectedEntryTop1 + longSource.Height + entrySpacing;
        double dividerOffset = (entrySpacing - dividerHeight) / 2;
        c.Equal("首条目顶边为面板内边距", padding, RatingPopupLayout.EntryTop(entries, 0));
        c.Equal("第二条目跨过首条目与条目间距", expectedEntryTop1, RatingPopupLayout.EntryTop(entries, 1));
        c.Equal("第三条目累计前两条与间距", expectedEntryTop2, RatingPopupLayout.EntryTop(entries, 2));
        c.Equal("首条分隔线居中于条目间距", padding + row.Height + dividerOffset,
            RatingPopupLayout.DividerY(entries, 0));
        c.Equal("次条分隔线居中于条目间距",
            expectedEntryTop1 + longSource.Height + dividerOffset, RatingPopupLayout.DividerY(entries, 1));

        var single = RatingPopupLayout.PanelSize([row]);
        c.True("单条目面板尺寸为条目宽高加两侧面板内边距",
            Near(single.Width, entryWidth + padding * 2)
            && Near(single.Height, row.Height + padding * 2),
            $"{single.Width}×{single.Height}");
        c.Equal("单条目顶边为面板内边距", padding, RatingPopupLayout.EntryTop([row], 0));
        c.Equal("单条目分隔线居中于其后间距", padding + row.Height + dividerOffset,
            RatingPopupLayout.DividerY([row], 0));
        var empty = RatingPopupLayout.PanelSize([]);
        c.True("空面板为纯内边距",
            Near(empty.Width, padding * 2) && Near(empty.Height, padding * 2),
            $"{empty.Width}×{empty.Height}");
    }

    private static void RunIntegration(Checks c)
    {
        c.Section("星级控件与手机竖屏槽位");
        var exif = ExifBlockGeometry.Size(4, true);
        var input = new PhoneLayoutInput(
            Landscape: false,
            NotchOnLeft: true,
            Width: 402,
            Height: 874,
            Safe: new EdgeInsets(0, 62, 0, 34),
            LeadBand: new EdgeInsets(0, 62, 0, 0),
            ControlBand: new EdgeInsets(6.33, 0, 6.33, 34),
            FilmVisible: true,
            ControlVisible: true,
            ExifVisible: true,
            AnalysisVisible: true,
            ShowNavigation: true,
            FilterWidth: DesignTokens.FilterSegmentPreferredWidth,
            FilmBand: FilmCardGeometry.BandThickness(FilmCardTier.Small, true),
            FilmOuterPad: FilmCardGeometry.CrossLead(FilmCardTier.Small, false),
            AnalysisCross: 96,
            ExifCount: 4,
            ExifWidth: exif.Width,
            ExifHeight: exif.Height,
            ExifItemSpacing: ExifBlockGeometry.ItemSpacing,
            RatingMinLength: RatingControlGeometry.CompactMinLength,
            ButtonSize: DesignTokens.ShellGlassButtonSize,
            EdgeMargin: DesignTokens.ShellPhoneEdgeMargin,
            RowInset: DesignTokens.ShellPhoneRowInset,
            GroupGap: DesignTokens.ShellGlassGroupGap,
            CommandCount: 2);

        foreach (bool showNavigation in new[] { true, false })
        {
            var layout = PhoneScreenLayout.Compute(input with { ShowNavigation = showNavigation });
            var slot = layout.Rating;
            var frame = RatingControlGeometry.ControlFrame(slot, true);
            string label = showNavigation ? "显示上下张" : "隐藏上下张";
            bool inside = frame.X >= slot.X - Epsilon && frame.MaxX <= slot.MaxX + Epsilon
                && frame.Y >= slot.Y - Epsilon && frame.MaxY <= slot.MaxY + Epsilon;

            c.True($"{label}时控件不越出星级槽位", inside,
                $"槽位 {RectText(slot)}，控件 {RectText(frame)}");
            c.True($"{label}时槽位宽 {slot.Width:0.##} 与形态判定一致",
                (frame.Width >= RatingControlGeometry.ExpandedLength - Epsilon)
                    == (slot.Width >= RatingControlGeometry.ExpandedLength - Epsilon),
                $"槽位宽 {slot.Width:0.##}，控件宽 {frame.Width:0.##}");
        }

        var withNavigationLayout = PhoneScreenLayout.Compute(input);
        var withoutNavigationLayout = PhoneScreenLayout.Compute(input with { ShowNavigation = false });
        c.True("隐藏上下张后槽位达到展开态阈值",
            withNavigationLayout.Rating.Width < RatingControlGeometry.ExpandedLength
            && withoutNavigationLayout.Rating.Width >= RatingControlGeometry.ExpandedLength,
            $"有上下张 {withNavigationLayout.Rating.Width:0.##}，无上下张 {withoutNavigationLayout.Rating.Width:0.##}");
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) <= Epsilon;

    private static string RectText(LayoutRect rect)
        => $"({rect.X:0.##},{rect.Y:0.##},{rect.Width:0.##}×{rect.Height:0.##})";

    private static string ResultText(RatingGestureResult result) => $"{result.Outcome} {result.Value}";
}
