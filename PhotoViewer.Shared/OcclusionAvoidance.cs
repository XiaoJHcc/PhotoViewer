namespace PhotoViewer.Shared;

/// <summary>
/// 硬件角部/边端遮挡（如折叠屏角部摄像头或启用中的屏下摄像头）的顺栏避让与主图适应区兜底（SHELL-10、SHELL-11）。
/// <para>核心原则：当活跃遮挡与任一边栏相交时，只在<b>栏内顺着栏的主轴方向</b>避让（横栏水平缩进、竖栏垂直退让），
/// 不沿交叉轴扩大栏厚或推离窗口边；居中的遮挡（如竖屏顶边中央灵动岛、横屏侧边中段刘海）仍由系统安全区处理，不在此重复缩进。</para>
/// </summary>
public static class OcclusionAvoidance
{
    /// <summary>重叠判定容差（点），忽略相切或浮点舍入误差。</summary>
    private const double OverlapEpsilon = 0.5;

    /// <summary>
    /// 横向栏（顶行、底行、行布局文件栏/分析栏/控制栏）沿水平主轴需要避让的左右距离（自窗口左右缘量起）。
    /// 仅计算与该带纵向相交且位于窗口左端或右端（非水平居中）的遮挡。
    /// </summary>
    /// <param name="bandY">横向栏在舞台坐标中的顶边。</param>
    /// <param name="bandHeight">横向栏高度。</param>
    /// <param name="stageWidth">舞台宽。</param>
    /// <param name="occlusions">舞台坐标中的活跃硬件遮挡矩形列表。</param>
    /// <returns>需要从舞台左右缘缩进的距离。</returns>
    public static (double Left, double Right) AlongHorizontalBand(
        double bandY,
        double bandHeight,
        double stageWidth,
        ReadOnlySpan<LayoutRect> occlusions)
    {
        if (bandHeight <= 0 || stageWidth <= 0 || occlusions.IsEmpty) return (0, 0);
        double bandBottom = bandY + bandHeight;
        double left = 0, right = 0;
        foreach (var occ in occlusions)
        {
            if (occ.Width <= 0 || occ.Height <= 0) continue;
            if (occ.MaxY <= bandY + OverlapEpsilon || occ.Y >= bandBottom - OverlapEpsilon) continue;
            if (occ.X <= stageWidth * 0.25 && occ.MaxX < stageWidth * 0.5)
                left = Math.Max(left, occ.MaxX);
            else if (occ.MaxX >= stageWidth * 0.75 && occ.X > stageWidth * 0.5)
                right = Math.Max(right, stageWidth - occ.X);
        }
        return (Math.Clamp(left, 0, stageWidth), Math.Clamp(right, 0, stageWidth));
    }

    /// <summary>
    /// 纵向栏（列布局文件栏/分析栏/控制栏、手机横屏左右两列）沿垂直主轴需要避让的上下距离（自窗口上下缘量起）。
    /// 仅计算与该带横向相交且位于窗口顶端或底端（非垂直居中）的遮挡。
    /// </summary>
    /// <param name="bandX">纵向栏在舞台坐标中的左缘。</param>
    /// <param name="bandWidth">纵向栏宽度。</param>
    /// <param name="stageHeight">舞台高。</param>
    /// <param name="occlusions">舞台坐标中的活跃硬件遮挡矩形列表。</param>
    /// <returns>需要从舞台上下缘退让的距离。</returns>
    public static (double Top, double Bottom) AlongVerticalBand(
        double bandX,
        double bandWidth,
        double stageHeight,
        ReadOnlySpan<LayoutRect> occlusions)
    {
        if (bandWidth <= 0 || stageHeight <= 0 || occlusions.IsEmpty) return (0, 0);
        double bandRight = bandX + bandWidth;
        double top = 0, bottom = 0;
        foreach (var occ in occlusions)
        {
            if (occ.Width <= 0 || occ.Height <= 0) continue;
            if (occ.MaxX <= bandX + OverlapEpsilon || occ.X >= bandRight - OverlapEpsilon) continue;
            if (occ.Y <= stageHeight * 0.25 && occ.MaxY < stageHeight * 0.5)
                top = Math.Max(top, occ.MaxY);
            else if (occ.MaxY >= stageHeight * 0.75 && occ.Y > stageHeight * 0.5)
                bottom = Math.Max(bottom, stageHeight - occ.Y);
        }
        return (Math.Clamp(top, 0, stageHeight), Math.Clamp(bottom, 0, stageHeight));
    }

    /// <summary>
    /// 把系统硬件遮挡距离折算为传给 <see cref="PhoneScreenLayout"/> 贴角带的基准值：
    /// 硬件遮挡区域自身已含系统视觉边距，直接贴遮挡外缘不再叠加 <paramref name="bandMargin"/>；
    /// 无遮挡时原样保留圆角适应值。
    /// </summary>
    /// <param name="cornerInset">同一边上的纯圆角/窗口控件适应值。</param>
    /// <param name="occlusionInset">同一边上的硬件遮挡距离（0 表示无相交遮挡）。</param>
    /// <param name="bandMargin">下游布局公式会在该带外再加的外边距（如 <c>edgeMargin</c> 或 <c>rowInset</c>）。</param>
    /// <returns>传给下游布局的带内边距。</returns>
    public static double BandInsetForOcclusion(double cornerInset, double occlusionInset, double bandMargin)
        => occlusionInset > 0
            ? Math.Max(cornerInset, Math.Max(0, occlusionInset - bandMargin))
            : cornerInset;

    /// <summary>
    /// 主图适应区遮挡兜底（SHELL-11）：若主图适应区已被边栏完整避开遮挡则原样返回；
    /// 若仍有活跃遮挡侵入适应区，则仅沿所需增幅最小的一条邻近边退让，保证适应态照片不被硬件遮挡。
    /// </summary>
    /// <param name="avoidance">由分区或手机槽位算出的四边主图避让。</param>
    /// <param name="stageWidth">舞台宽。</param>
    /// <param name="stageHeight">舞台高。</param>
    /// <param name="occlusions">舞台坐标中的活跃硬件遮挡矩形列表。</param>
    /// <returns>避开所有活跃遮挡后的主图四边避让。</returns>
    public static EdgeInsets ApplyPhotoAvoidance(
        EdgeInsets avoidance,
        double stageWidth,
        double stageHeight,
        ReadOnlySpan<LayoutRect> occlusions)
    {
        if (stageWidth <= 0 || stageHeight <= 0 || occlusions.IsEmpty) return avoidance;
        double left = avoidance.Left;
        double top = avoidance.Top;
        double right = avoidance.Right;
        double bottom = avoidance.Bottom;

        foreach (var occ in occlusions)
        {
            if (occ.Width <= 0 || occ.Height <= 0) continue;
            double fitLeft = left;
            double fitTop = top;
            double fitRight = stageWidth - right;
            double fitBottom = stageHeight - bottom;
            if (occ.MaxX <= fitLeft + OverlapEpsilon || occ.X >= fitRight - OverlapEpsilon
                || occ.MaxY <= fitTop + OverlapEpsilon || occ.Y >= fitBottom - OverlapEpsilon)
                continue;

            // 在遮挡所属的邻近边中选额外损耗最小的一边退让，避免为了避开角部摄像头牺牲更宽的一侧。
            double bestDelta = double.PositiveInfinity;
            int bestEdge = -1; // 0=Top, 1=Bottom, 2=Left, 3=Right
            if (occ.MaxY < stageHeight * 0.5)
            {
                double delta = occ.MaxY - fitTop;
                if (delta > 0 && delta < bestDelta) { bestDelta = delta; bestEdge = 0; }
            }
            if (occ.Y > stageHeight * 0.5)
            {
                double delta = fitBottom - occ.Y;
                if (delta > 0 && delta < bestDelta) { bestDelta = delta; bestEdge = 1; }
            }
            if (occ.MaxX < stageWidth * 0.5)
            {
                double delta = occ.MaxX - fitLeft;
                if (delta > 0 && delta < bestDelta) { bestDelta = delta; bestEdge = 2; }
            }
            if (occ.X > stageWidth * 0.5)
            {
                double delta = fitRight - occ.X;
                if (delta > 0 && delta < bestDelta) { bestDelta = delta; bestEdge = 3; }
            }

            switch (bestEdge)
            {
                case 0: top = Math.Max(top, occ.MaxY); break;
                case 1: bottom = Math.Max(bottom, stageHeight - occ.Y); break;
                case 2: left = Math.Max(left, occ.MaxX); break;
                case 3: right = Math.Max(right, stageWidth - occ.X); break;
            }
        }

        return new EdgeInsets(left, top, right, bottom);
    }
}
