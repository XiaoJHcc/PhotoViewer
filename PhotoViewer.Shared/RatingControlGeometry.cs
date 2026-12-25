using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>星级控件的形态：槽位放得下固有长度时展开，否则压成紧凑胶囊（RATING-07）。</summary>
public enum RatingControlForm
{
    /// <summary>展开态：六格星排，沿槽位主轴居中。</summary>
    Expanded,

    /// <summary>紧凑态：胶囊铺满槽位主轴，空间足够时排开星簇，堆叠过密时改为图标加数字。</summary>
    Compact,
}

/// <summary>紧凑态星级控件的视觉呈现（RATING-07）：按相邻图标中心距切换星簇或单图标加数字。</summary>
public enum RatingCompactStyle
{
    /// <summary>星簇：五颗星（冲突时最前加警示三角）沿胶囊主轴均匀分布。</summary>
    Cluster,

    /// <summary>图标 + 数字：单个图标（冲突警示三角或星形），正星配当前星级数字（1–5），0 星仅单图标居中。</summary>
    Badge,
}

/// <summary>紧凑态图标加数字模式的两块视觉矩形（胶囊局部坐标，横排左图右数、竖排上图下数）。</summary>
/// <param name="Icon">图标矩形。</param>
/// <param name="Digit">数字视觉矩形（高度按大写字高传入，调用方按字体度量映射到文本基线）。</param>
public readonly record struct CompactBadgeRects(LayoutRect Icon, LayoutRect Digit);

/// <summary>星级弹窗相对入口的展开方向。</summary>
public enum RatingPopupDirection
{
    /// <summary>入口上方。</summary>
    Up,

    /// <summary>入口下方。</summary>
    Down,

    /// <summary>入口左侧。</summary>
    Left,

    /// <summary>入口右侧。</summary>
    Right,
}

/// <summary>星级弹窗的入口类型：控件入口与胶片卡片入口的方向表相反。</summary>
public enum RatingPopupAnchor
{
    /// <summary>星级控件（控制栏或手机形态槽位）。</summary>
    Control,

    /// <summary>胶片卡片。</summary>
    Card,
}

/// <summary>
/// 紧凑态星级控件三区手势的当前区域（RATING-07）：沿「控件 → 弹窗 → 主图内侧」的 1D 投影划分。
/// </summary>
public enum RatingDragZone
{
    /// <summary>下区/滑动区：从间距中线到控件侧屏幕边缘，按主轴相对位移增减星级。</summary>
    Slide,

    /// <summary>中区/拖放区：覆盖近侧半间距与整个浮窗，按弹窗星排的绝对位置选星。</summary>
    Drop,

    /// <summary>上区/取消区：越过浮窗远端边缘，清空预览且抬手不写。</summary>
    Cancel,
}

/// <summary>
/// 星级控件的平台中立几何（RATING-07）：形态判定、控件在槽位内的矩形、六格星排的槽位与
/// 「主轴坐标 → 值」映射、紧凑星簇偏移、弹窗方向表与落位夹取。各端只负责把结果换算成原生坐标。
/// </summary>
public static class RatingControlGeometry
{
    /// <summary>星排槽位数（0 号清零叉 + 1–5 星）。</summary>
    public const int SlotCount = 6;

    /// <summary>控件交叉轴长度（<c>shell.glass.button.size</c>）。</summary>
    public static double Thickness => DesignTokens.ShellGlassButtonSize;

    /// <summary>展开态每格沿主轴的步长（<c>rating.control.slot</c>）。</summary>
    public static double Slot => DesignTokens.RatingControlSlot;

    /// <summary>展开态星排两端到胶囊端的留白（<c>rating.control.endInset</c>）。</summary>
    public static double EndInset => DesignTokens.RatingControlEndInset;

    /// <summary>展开态固有主轴长度：六格步长加两端留白。</summary>
    public static double ExpandedLength => SlotCount * Slot + 2 * EndInset;

    /// <summary>紧凑态胶囊最短主轴长度（<c>rating.compact.minLength</c>）。</summary>
    public static double CompactMinLength => DesignTokens.RatingCompactMinLength;

    /// <summary>紧凑态图标字号（<c>rating.compact.glyph.fontSize</c>）。</summary>
    public static double CompactGlyph => DesignTokens.RatingCompactGlyphFontSize;

    /// <summary>紧凑态星簇允许的最小相邻图标中心距（<c>rating.compact.clusterMinStep</c>）。</summary>
    public static double CompactClusterMinStep => DesignTokens.RatingCompactClusterMinStep;

    /// <summary>紧凑态图标加数字模式的数字字号（<c>rating.compact.badge.fontSize</c>）。</summary>
    public static double CompactBadgeFontSize => DesignTokens.RatingCompactBadgeFontSize;

    /// <summary>紧凑态图标加数字模式中图标与数字之间的视觉间距（<c>rating.compact.badge.gap</c>）。</summary>
    public static double CompactBadgeGap => DesignTokens.RatingCompactBadgeGap;

    private static readonly (double Grow, double Alpha)[] OcclusionPasses = [(1.36, 0.18), (1.24, 0.25), (1.12, 0.45)];

    /// <summary>紧凑星簇按上层字形轮廓由外到内减淡下层，每圈指定放大倍数与擦除不透明度。</summary>
    public static ReadOnlySpan<(double Grow, double Alpha)> CompactOcclusionPasses => OcclusionPasses;

    /// <summary>紧凑态/卡片长按起手后视为点按、不预览的位移阈值（<c>rating.gesture.tapSlop</c>）。</summary>
    public static double TapSlop => DesignTokens.RatingGestureTapSlop;

    /// <summary>紧凑态滑动区每增减 1 星的相对拖动距离（<c>rating.gesture.slideStep</c>）。</summary>
    public static double SlideStep => DesignTokens.RatingGestureSlideStep;

    /// <summary>交叉轴越出星排/弹窗该距离即进入取消区（<c>rating.gesture.cancelSlop</c>）。</summary>
    public static double CancelSlop => DesignTokens.RatingGestureCancelSlop;

    /// <summary>
    /// 三区划分用的 1D 投影：沿「控件 → 弹窗 → 主图内侧」方向递增并取正值。
    /// </summary>
    /// <param name="x">触点横坐标。</param>
    /// <param name="y">触点纵坐标。</param>
    /// <param name="direction">弹窗展开方向。</param>
    /// <returns>投影坐标 u。</returns>
    public static double ExpansionProjection(double x, double y, RatingPopupDirection direction)
        => direction switch
        {
            RatingPopupDirection.Up => -y,
            RatingPopupDirection.Down => y,
            RatingPopupDirection.Left => -x,
            _ => x,
        };

    /// <summary>
    /// 滑动区相对步进的增星方向主轴坐标 s：横排取 x（0 在左、5 在右），
    /// 竖排取 −y（向上的值更大，即向上加星、向下减星）。
    /// </summary>
    /// <param name="x">触点横坐标。</param>
    /// <param name="y">触点纵坐标。</param>
    /// <param name="horizontalRow">星排主轴是否为水平方向。</param>
    /// <returns>增星方向的坐标 s。</returns>
    public static double IncreaseAxis(double x, double y, bool horizontalRow) => horizontalRow ? x : -y;

    /// <summary>
    /// 紧凑态三区判定（RATING-07）：以控件近边缘与浮窗近边缘的中点切分间距，向上/下/左/右旋转对称。
    /// 滑动区从间距中线一直到控件侧屏幕边缘，拖放区覆盖浮窗与近侧半间距，取消区从浮窗远端边缘之外开始；
    /// 三区在主轴以外的方向不截断，调用方无需传交叉轴范围。三个矩形须与触点在同一坐标空间。
    /// </summary>
    /// <param name="x">触点横坐标。</param>
    /// <param name="y">触点纵坐标。</param>
    /// <param name="anchor">星级控件的入口矩形。</param>
    /// <param name="panel">星级弹窗面板矩形。</param>
    /// <param name="direction">弹窗展开方向。</param>
    /// <returns>触点所在的区域。</returns>
    public static RatingDragZone ResolveCompactDragZone(double x, double y, LayoutRect anchor, LayoutRect panel,
        RatingPopupDirection direction)
    {
        double anchorNear;
        double panelNear;
        double panelFar;
        switch (direction)
        {
            case RatingPopupDirection.Up:
                anchorNear = -anchor.Y;
                panelNear = -panel.MaxY;
                panelFar = -panel.Y;
                break;
            case RatingPopupDirection.Left:
                anchorNear = -anchor.X;
                panelNear = -panel.MaxX;
                panelFar = -panel.X;
                break;
            case RatingPopupDirection.Right:
                anchorNear = anchor.MaxX;
                panelNear = panel.X;
                panelFar = panel.MaxX;
                break;
            default:
                anchorNear = anchor.MaxY;
                panelNear = panel.Y;
                panelFar = panel.MaxY;
                break;
        }
        double u = ExpansionProjection(x, y, direction);
        double split = (anchorNear + panelNear) / 2;
        if (u < split) return RatingDragZone.Slide;
        return u <= panelFar ? RatingDragZone.Drop : RatingDragZone.Cancel;
    }

    /// <summary>按槽位主轴长度判定形态：达到固有长度即为展开态，阈值即固有长度本身。</summary>
    /// <param name="availableMain">槽位沿主轴的可用长度。</param>
    /// <returns>展开态或紧凑态。</returns>
    public static RatingControlForm ResolveForm(double availableMain)
        => availableMain >= ExpandedLength - 1e-6 ? RatingControlForm.Expanded : RatingControlForm.Compact;

    /// <summary>
    /// 控件在槽位内的视觉矩形：展开态取固有长度并沿主轴居中，紧凑态铺满槽位主轴
    /// （槽位短于最短长度时仍保持槽位长度，不越出槽位）；交叉轴恒为控件厚度并居中。
    /// </summary>
    /// <param name="slot">宿主给出的槽位矩形。</param>
    /// <param name="horizontal">槽位主轴是否为水平方向。</param>
    /// <returns>控件的视觉矩形。</returns>
    public static LayoutRect ControlFrame(LayoutRect slot, bool horizontal)
    {
        double slotMain = horizontal ? slot.Width : slot.Height;
        double slotCross = horizontal ? slot.Height : slot.Width;
        double main = ResolveForm(slotMain) == RatingControlForm.Expanded ? ExpandedLength : slotMain;
        double mainStart = (slotMain - main) / 2;
        double crossStart = (slotCross - Thickness) / 2;
        return horizontal
            ? new LayoutRect(slot.X + mainStart, slot.Y + crossStart, main, Thickness)
            : new LayoutRect(slot.X + crossStart, slot.Y + mainStart, Thickness, main);
    }

    /// <summary>六格星排的起点：星排整体在行主轴长度内居中。</summary>
    /// <param name="rowLength">行沿主轴的可用长度。</param>
    /// <param name="pitch">每格步长。</param>
    /// <returns>0 号格（主轴上第一格）的起点坐标。</returns>
    public static double RowStart(double rowLength, double pitch) => (rowLength - SlotCount * pitch) / 2;

    /// <summary>
    /// 单格在行局部坐标中的矩形：横排时光标值 0 在最左、5 在最右；竖排时 5 在最上、0 在最下。
    /// 格子在交叉轴上占满整行。
    /// </summary>
    /// <param name="value">星级值（0–5，越界夹取）。</param>
    /// <param name="rowLength">行沿主轴的可用长度。</param>
    /// <param name="cross">行沿交叉轴的长度。</param>
    /// <param name="horizontal">星排主轴是否为水平方向。</param>
    /// <param name="pitch">每格步长。</param>
    /// <returns>格子的行局部矩形。</returns>
    public static LayoutRect SlotRect(int value, double rowLength, double cross, bool horizontal, double pitch)
    {
        int clamped = Math.Clamp(value, 0, SlotCount - 1);
        double start = RowStart(rowLength, pitch);
        return horizontal
            ? new LayoutRect(start + clamped * pitch, 0, pitch, cross)
            : new LayoutRect(0, start + (SlotCount - 1 - clamped) * pitch, cross, pitch);
    }

    /// <summary>
    /// 把行局部的主轴坐标映射回星级值（<see cref="SlotRect"/> 的逆映射）；
    /// 越过星排两端时夹到 0 / 5。
    /// </summary>
    /// <param name="main">行局部的主轴坐标（横排为 x，竖排为 y）。</param>
    /// <param name="rowLength">行沿主轴的可用长度。</param>
    /// <param name="horizontal">星排主轴是否为水平方向。</param>
    /// <param name="pitch">每格步长。</param>
    /// <returns>星级值（0–5）。</returns>
    public static int ValueAt(double main, double rowLength, bool horizontal, double pitch)
    {
        double start = RowStart(rowLength, pitch);
        int index = (int)Math.Floor((main - start) / pitch);
        int clamped = Math.Clamp(index, 0, SlotCount - 1);
        return horizontal ? clamped : SlotCount - 1 - clamped;
    }

    /// <summary>交叉轴坐标是否仍落在取消区内：星排/弹窗远端到近端一带各外扩取消阈值。</summary>
    /// <param name="cross">交叉轴坐标。</param>
    /// <param name="bandStart">取消带近端。</param>
    /// <param name="bandEnd">取消带远端。</param>
    /// <returns>落在带内（含边界）返回 true，越出即取消。</returns>
    public static bool InBand(double cross, double bandStart, double bandEnd)
        => cross >= bandStart - CancelSlop && cross <= bandEnd + CancelSlop;

    /// <summary>
    /// 起点在弹窗外的手势（紧凑胶囊、卡片长按）是否仍可继续取星：交叉轴取入口与弹窗范围的并集两侧外扩
    /// <see cref="CancelSlop"/>，主轴还要落在弹窗星排的主轴范围两侧各外扩半格之内。跨轴外扩沿用
    /// <see cref="InBand"/>；主轴半格是为了让手指还停在入口上时不凭空取到首末格——停在卡片上的手指若
    /// 落在星排主轴范围之外，旧口径会把交叉轴越界当作「在带内」而夹出 0 / 5 的预览，这里直接不产生预览。
    /// 三个矩形与坐标点必须在同一坐标空间（弹窗宿主坐标）。
    /// </summary>
    /// <param name="x">触点横坐标（宿主坐标）。</param>
    /// <param name="y">触点纵坐标（宿主坐标）。</param>
    /// <param name="anchor">手势起点的入口矩形（控件胶囊或卡片）。</param>
    /// <param name="panel">弹窗面板矩形。</param>
    /// <param name="row">弹窗星排矩形（宿主坐标；主轴长度除以 <see cref="SlotCount"/> 即一格步长）。</param>
    /// <param name="horizontalRow">星排主轴是否为水平方向。</param>
    /// <returns>仍可预览返回 true；主轴越出星排两端半格外返回 false。</returns>
    public static bool ExternalInBand(double x, double y, LayoutRect anchor, LayoutRect panel, LayoutRect row,
        bool horizontalRow)
    {
        double cross = horizontalRow ? y : x;
        double crossStart = Math.Min(horizontalRow ? anchor.Y : anchor.X, horizontalRow ? panel.Y : panel.X);
        double crossEnd = Math.Max(horizontalRow ? anchor.MaxY : anchor.MaxX, horizontalRow ? panel.MaxY : panel.MaxX);
        if (!InBand(cross, crossStart, crossEnd)) return false;

        double main = horizontalRow ? x : y;
        double mainStart = horizontalRow ? row.X : row.Y;
        double mainEnd = horizontalRow ? row.MaxX : row.MaxY;
        double halfPitch = (horizontalRow ? row.Width : row.Height) / SlotCount / 2;
        return main >= mainStart - halfPitch && main <= mainEnd + halfPitch;
    }

    /// <summary>紧凑星簇的条目数：五颗星，冲突时另加最前的警示三角。</summary>
    /// <param name="conflict">是否为冲突态。</param>
    /// <returns>簇内条目数。</returns>
    public static int CompactItemCount(bool conflict) => conflict ? SlotCount : SlotCount - 1;

    /// <summary>
    /// 紧凑星簇相邻条目的中心距：首末条目中心落在胶囊两端半圆的圆心（距端点半个控件厚度），
    /// 其间均匀分布；胶囊越短步长越小、条目允许互相叠压，最长不超过展开态的格宽。
    /// </summary>
    /// <param name="capsuleMain">胶囊沿主轴的长度。</param>
    /// <param name="conflict">是否为冲突态（多一个条目）。</param>
    /// <returns>相邻条目中心距（不小于 0）。</returns>
    public static double CompactStep(double capsuleMain, bool conflict)
        => Math.Min(Slot, Math.Max(0, capsuleMain - Thickness) / (CompactItemCount(conflict) - 1));

    /// <summary>
    /// 紧凑星簇中单个字形中心相对胶囊中心的主轴偏移。1–5 为星，0 为冲突警示三角（仅在冲突时有效）；
    /// 条目按 <see cref="CompactStep"/> 等距排开并整体居中，冲突时三角占最前一格。
    /// 横排向右为正（三角、星 1 在左），竖排取反（三角、星 1 在下）。
    /// </summary>
    /// <param name="item">簇内条目：1–5 星，0 为冲突三角。</param>
    /// <param name="conflict">是否为冲突态（决定三角是否参与）。</param>
    /// <param name="horizontal">胶囊主轴是否为水平方向。</param>
    /// <param name="capsuleMain">胶囊沿主轴的长度。</param>
    /// <returns>沿主轴的中心偏移；无冲突时的 0 号条目返回 0。</returns>
    public static double CompactOffset(int item, bool conflict, bool horizontal, double capsuleMain)
    {
        if (item <= 0 && !conflict) return 0;
        int index = conflict ? Math.Clamp(item, 0, SlotCount - 1) : Math.Clamp(item, 1, SlotCount - 1) - 1;
        double offset = (index - (CompactItemCount(conflict) - 1) / 2.0) * CompactStep(capsuleMain, conflict);
        return horizontal ? offset : -offset;
    }

    /// <summary>
    /// 判定紧凑态视觉呈现（RATING-07）：星簇相邻图标中心距不小于 <see cref="CompactClusterMinStep"/> 时保持星簇，
    /// 低于该阈值（多图标堆叠过密，如手机横屏被 EXIF 挤压或 6 图标冲突态）时切换为图标加数字。
    /// </summary>
    /// <param name="capsuleMain">胶囊沿主轴的长度。</param>
    /// <param name="conflict">是否为冲突态（影响条目数与实际步长）。</param>
    /// <returns>星簇态或图标加数字态。</returns>
    public static RatingCompactStyle ResolveCompactStyle(double capsuleMain, bool conflict)
        => CompactStep(capsuleMain, conflict) >= CompactClusterMinStep - 1e-6
            ? RatingCompactStyle.Cluster
            : RatingCompactStyle.Badge;

    /// <summary>
    /// 紧凑态图标加数字模式的双轴视觉居中排版（胶囊局部坐标）：
    /// <paramref name="showDigit"/> 为 true 时横排图标在左、数字在右，竖排图标在上、数字在下，
    /// 两者间隔 <see cref="CompactBadgeGap"/>；为 false（0 星/未评）时仅将图标居中于胶囊，数字矩形为空。
    /// </summary>
    /// <param name="capsuleWidth">胶囊宽。</param>
    /// <param name="capsuleHeight">胶囊高。</param>
    /// <param name="horizontal">胶囊主轴是否为水平方向。</param>
    /// <param name="iconWidth">图标视觉宽。</param>
    /// <param name="iconHeight">图标视觉高。</param>
    /// <param name="digitWidth">数字视觉宽。</param>
    /// <param name="digitVisualHeight">数字视觉高（通常取字体大写字高）。</param>
    /// <param name="showDigit">是否显示数字（正星为 true，0 星/未评为 false）。</param>
    /// <returns>图标与数字的视觉矩形。</returns>
    public static CompactBadgeRects CompactBadgeLayout(
        double capsuleWidth, double capsuleHeight, bool horizontal,
        double iconWidth, double iconHeight, double digitWidth, double digitVisualHeight,
        bool showDigit = true)
    {
        if (!showDigit)
        {
            var centeredIcon = new LayoutRect(
                (capsuleWidth - iconWidth) / 2,
                (capsuleHeight - iconHeight) / 2,
                iconWidth,
                iconHeight);
            return new CompactBadgeRects(centeredIcon, default);
        }

        double gap = CompactBadgeGap;
        if (horizontal)
        {
            double totalWidth = iconWidth + gap + digitWidth;
            double startX = (capsuleWidth - totalWidth) / 2;
            var icon = new LayoutRect(startX, (capsuleHeight - iconHeight) / 2, iconWidth, iconHeight);
            var digit = new LayoutRect(startX + iconWidth + gap, (capsuleHeight - digitVisualHeight) / 2,
                digitWidth, digitVisualHeight);
            return new CompactBadgeRects(icon, digit);
        }

        double totalHeight = iconHeight + gap + digitVisualHeight;
        double startY = (capsuleHeight - totalHeight) / 2;
        var vIcon = new LayoutRect((capsuleWidth - iconWidth) / 2, startY, iconWidth, iconHeight);
        var vDigit = new LayoutRect((capsuleWidth - digitWidth) / 2, startY + iconHeight + gap,
            digitWidth, digitVisualHeight);
        return new CompactBadgeRects(vIcon, vDigit);
    }

    /// <summary>
    /// 星级弹窗的展开方向表：一律朝主图内侧。控件入口竖屏向上、横屏向刘海对侧、宽形态行布局向上列布局向左；
    /// 卡片入口与控件入口左右相反，宽形态行布局向下、列布局向右。
    /// </summary>
    /// <param name="form">主屏形态。</param>
    /// <param name="rowLayout">宽形态是否为行布局。</param>
    /// <param name="notchOnLeft">手机横屏时刘海是否在左。</param>
    /// <param name="anchor">入口类型。</param>
    /// <returns>弹窗展开方向。</returns>
    public static RatingPopupDirection PopupDirection(
        ScreenForm form, bool rowLayout, bool notchOnLeft, RatingPopupAnchor anchor)
        => form switch
        {
            ScreenForm.PhonePortrait => RatingPopupDirection.Up,
            ScreenForm.PhoneLandscape => (anchor == RatingPopupAnchor.Control) == notchOnLeft
                ? RatingPopupDirection.Left
                : RatingPopupDirection.Right,
            _ => anchor == RatingPopupAnchor.Control
                ? (rowLayout ? RatingPopupDirection.Up : RatingPopupDirection.Left)
                : (rowLayout ? RatingPopupDirection.Down : RatingPopupDirection.Right),
        };

    /// <summary>
    /// 以入口矩形对齐弹窗并留出间距，再整体夹进边界；边界容不下时贴住边界起点。
    /// </summary>
    /// <param name="anchor">入口矩形（与 <paramref name="bounds"/> 同一坐标空间）。</param>
    /// <param name="bounds">可放置边界。</param>
    /// <param name="width">弹窗宽。</param>
    /// <param name="height">弹窗高。</param>
    /// <param name="direction">展开方向。</param>
    /// <param name="gap">入口与弹窗的间距。</param>
    /// <returns>弹窗矩形（左上角坐标与尺寸）。</returns>
    public static LayoutRect PlacePopup(LayoutRect anchor, LayoutRect bounds, double width, double height,
        RatingPopupDirection direction, double gap)
    {
        double x;
        double y;
        switch (direction)
        {
            case RatingPopupDirection.Up:
                x = anchor.X + anchor.Width / 2 - width / 2;
                y = anchor.Y - gap - height;
                break;
            case RatingPopupDirection.Left:
                x = anchor.X - gap - width;
                y = anchor.Y + anchor.Height / 2 - height / 2;
                break;
            case RatingPopupDirection.Right:
                x = anchor.MaxX + gap;
                y = anchor.Y + anchor.Height / 2 - height / 2;
                break;
            default:
                x = anchor.X + anchor.Width / 2 - width / 2;
                y = anchor.MaxY + gap;
                break;
        }
        return new LayoutRect(
            Clamp(x, bounds.X, bounds.MaxX - width),
            Clamp(y, bounds.Y, bounds.MaxY - height),
            width,
            height);
    }

    private static double Clamp(double value, double min, double max) => max < min ? min : Math.Min(Math.Max(value, min), max);
}
