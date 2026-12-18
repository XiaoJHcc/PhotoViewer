using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>平台中立的矩形（左上角原点、单位为逻辑点），两个原生壳的布局数学共用同一结果类型。</summary>
/// <param name="X">左边缘。</param>
/// <param name="Y">上边缘。</param>
/// <param name="Width">宽度。</param>
/// <param name="Height">高度。</param>
public readonly record struct LayoutRect(double X, double Y, double Width, double Height)
{
    /// <summary>右边缘。</summary>
    public double MaxX => X + Width;
    /// <summary>下边缘。</summary>
    public double MaxY => Y + Height;
}

/// <summary>
/// 主屏分区几何（平台中立）：文件栏/控制栏/分析栏的主轴长度与两向分区矩形。
/// 四端宽形态分区经 <see cref="ShellPaneLayout"/>、筛选经 <see cref="WideFilterLayout"/> /
/// <see cref="MobileFilterLayout"/>，手机形态经 <see cref="PhoneScreenLayout"/>。
/// </summary>
public static class MainScreenLayout
{
    /// <summary>分区之间的分隔线厚度（<c>shell.divider.thickness</c>）。</summary>
    public const double Divider = DesignTokens.ShellDividerThickness;
    /// <summary>文件栏内容宽度（筛选条与胶片栏共用）：大档卡片宽 + 胶片列表左右内边距。</summary>
    public const double FileBarContentWidth = DesignTokens.FilmCardWidth + DesignTokens.FilmListPadLeft + DesignTokens.FilmListPadRight;
    /// <summary>筛选条外边距（<c>filter.margin</c>）。</summary>
    public const double FilterMargin = DesignTokens.FilterMargin;

    /// <summary>胶片栏大档带宽：卡片高 + 列表上下内边距。</summary>
    public static double FilmstripBand => FilmCardGeometry.BandThickness(FilmCardTier.Large, horizontal: true, phone: false);

    /// <summary>分区矩形（含分隔线），坐标与宿主内容视图一致（左上角原点）。</summary>
    /// <param name="FileBar">文件栏背景分区。</param>
    /// <param name="FileDivider">文件栏与主图之间的分隔线。</param>
    /// <param name="Photo">主图分区。</param>
    /// <param name="Analysis">分析栏分区（交叉轴为 0 时表示未显示）。</param>
    /// <param name="ControlDivider">控制栏与主图之间的分隔线。</param>
    /// <param name="ControlBar">控制栏背景分区。</param>
    public readonly record struct PaneFrames(LayoutRect FileBar, LayoutRect FileDivider, LayoutRect Photo, LayoutRect Analysis,
        LayoutRect ControlDivider, LayoutRect ControlBar);

    /// <summary>文件栏主轴长度（含分隔线）：行布局为筛选条 + 胶片栏带 + 分隔线，列布局为内容宽 + 分隔线 + 附加交叉轴长度。</summary>
    /// <param name="horizontal">是否行布局。</param>
    /// <param name="filterBarMain">筛选条主轴长度。</param>
    /// <param name="extraCross">列布局的附加交叉轴长度（桌面端为相似聚类面板宽度，iOS 为安全区前导内边距）。</param>
    /// <returns>文件栏主轴长度。</returns>
    public static double FileBarMainLength(bool horizontal, double filterBarMain, double extraCross)
        => horizontal ? filterBarMain + FilmstripBand + Divider : FileBarContentWidth + Divider + extraCross;

    /// <summary>控制栏主轴长度（含分隔线）。</summary>
    /// <param name="measuredMain">控制栏文档在主轴上的量得长度。</param>
    /// <returns>控制栏主轴长度。</returns>
    public static double ControlBarMainLength(double measuredMain) => measuredMain + Divider;

    /// <summary>
    /// 两向分区矩形：文件栏与控制栏贴主轴两端，主图取剩余空间，分析栏夹在主图与控制栏之间。
    /// 传入长度为 0 表示该栏隐藏（其分区被压成零并让空间回主图），与分析栏交叉轴为 0 时同理。
    /// </summary>
    /// <param name="horizontal">是否行布局（文件栏在上、控制栏在下）。</param>
    /// <param name="width">可用宽度。</param>
    /// <param name="height">可用高度。</param>
    /// <param name="fileMain">文件栏主轴长度（含分隔线；0 表示隐藏）。</param>
    /// <param name="controlMain">控制栏主轴长度（含分隔线；0 表示隐藏）。</param>
    /// <param name="analysisCross">分析栏交叉轴长度（0 表示隐藏）。</param>
    /// <returns>六个分区矩形。</returns>
    public static PaneFrames Partition(bool horizontal, double width, double height, double fileMain, double controlMain, double analysisCross)
    {
        double file = Math.Max(0, fileMain);
        double control = Math.Max(0, controlMain);
        double analysis = Math.Max(0, analysisCross);
        if (horizontal)
        {
            double photoHeight = Math.Max(1, height - file - analysis - control);
            return new PaneFrames(
                new LayoutRect(0, 0, width, Math.Max(0, file - Divider)),
                new LayoutRect(0, file - Divider, width, Divider),
                new LayoutRect(0, file, width, photoHeight),
                new LayoutRect(0, file + photoHeight, width, analysis),
                new LayoutRect(0, height - control, width, Divider),
                new LayoutRect(0, height - control + Divider, width, Math.Max(0, control - Divider)));
        }
        double photoWidth = Math.Max(1, width - file - analysis - control);
        return new PaneFrames(
            new LayoutRect(0, 0, Math.Max(0, file - Divider), height),
            new LayoutRect(file - Divider, 0, Divider, height),
            new LayoutRect(file, 0, photoWidth, height),
            new LayoutRect(file + photoWidth, 0, analysis, height),
            new LayoutRect(width - control, 0, Divider, height),
            new LayoutRect(width - control + Divider, 0, Math.Max(0, control - Divider), height));
    }
}
