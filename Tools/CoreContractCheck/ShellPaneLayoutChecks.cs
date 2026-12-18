using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// 宽形态浮层分区几何不变量（SHELL-01、SHELL-11）：栏位背景铺到窗口边缘、栏位内容收在布局安全区内、
/// 主图分区满幅；行布局上下、列布局左右；分析栏与控制栏相邻时消除内部分隔线、背景取连续并集；
/// 横屏主屏不为底部手势条保留安全区。
/// </summary>
internal static class ShellPaneLayoutChecks
{
    private const double Width = 1032;
    private const double Height = 1376;
    private const double Exact = .01;

    public static void Run(Checks checks)
    {
        checks.Section("宽形态浮层分区（SHELL-01/11）");
        TokenSources(checks);
        SafeInsets(checks);
        Row(checks);
        Column(checks);
        Joined(checks);
        NarrowToolRegion(checks);
        ZeroPanes(checks);
        FileContentOverride(checks);
    }

    private static void TokenSources(Checks checks)
    {
        checks.Equal("分区之间分隔线厚度取 shell.divider.thickness 令牌",
            DesignTokens.ShellDividerThickness, MainScreenLayout.Divider);
        checks.Equal("文件栏内容宽取大档卡片宽加胶片列表左右内边距",
            DesignTokens.FilmCardWidth + DesignTokens.FilmListPadLeft + DesignTokens.FilmListPadRight,
            MainScreenLayout.FileBarContentWidth);
        checks.Equal("胶片栏带宽取大档卡片带厚",
            FilmCardGeometry.BandThickness(FilmCardTier.Large, horizontal: true, phone: false),
            MainScreenLayout.FilmstripBand);
    }

    private static void SafeInsets(Checks checks)
    {
        var safe = new EdgeInsets(12, 24, 8, 20);
        var landscape = ShellPaneLayout.SafeInsets(safe, Height, Width);
        checks.True("横屏布局安全区去掉底部手势条余量",
            Near(landscape.Bottom, 0) && Near(landscape.Top, safe.Top)
            && Near(landscape.Left, safe.Left) && Near(landscape.Right, safe.Right),
            landscape.ToString());
        var portrait = ShellPaneLayout.SafeInsets(safe, Width, Height);
        checks.True("竖屏布局安全区保持系统四边", portrait == safe, portrait.ToString());
    }

    private static void Row(Checks checks)
    {
        var safe = new EdgeInsets(12, 24, 8, 20);
        double fileMain = 224;
        double controlMain = 85;
        var panes = ShellPaneLayout.Partition(true, Width, Height, safe, fileMain, controlMain, 0);
        checks.True("行布局文件栏背景铺满顶边与两侧",
            Near(panes.FileBar.X, 0) && Near(panes.FileBar.Y, 0) && Near(panes.FileBar.Width, Width)
            && Near(panes.FileBar.MaxY, safe.Top + fileMain - MainScreenLayout.Divider),
            panes.FileBar.ToString());
        checks.True("行布局文件栏内容收在左右安全区内",
            Near(panes.FileContent.X, safe.Left) && Near(panes.FileContent.Y, safe.Top)
            && Near(panes.FileContent.Width, Width - safe.Left - safe.Right),
            panes.FileContent.ToString());
        checks.True("行布局主图分区满幅并按安全区顶边下移、夹在两栏之间",
            Near(panes.Photo.X, 0) && Near(panes.Photo.Y, safe.Top + fileMain)
            && Near(panes.Photo.Width, Width) && Near(panes.Photo.MaxY, Height - safe.Bottom - controlMain),
            panes.Photo.ToString());
        checks.True("行布局控制栏内容收在底部安全区内",
            Near(panes.ControlContent.MaxY, Height - safe.Bottom)
            && Near(panes.ControlContent.X, safe.Left)
            && Near(panes.ControlContent.Width, Width - safe.Left - safe.Right),
            panes.ControlContent.ToString());
        checks.True("行布局工具区背景从分隔线铺到窗口底边",
            Near(panes.ControlBackground.Y, panes.ControlDivider.Y) && Near(panes.ControlBackground.MaxY, Height)
            && Near(panes.ControlBackground.Width, Width), panes.ControlBackground.ToString());
        checks.True("行布局分区首尾相接（文件分隔线 → 主图 → 控制分隔线）",
            Near(panes.FileDivider.MaxY, panes.Photo.Y) && Near(panes.ControlDivider.Y, panes.Photo.MaxY),
            $"{panes.FileDivider} / {panes.Photo} / {panes.ControlDivider}");
    }

    private static void Column(Checks checks)
    {
        var safe = new EdgeInsets(12, 24, 8, 20);
        double fileMain = 117;
        double controlMain = 85;
        var panes = ShellPaneLayout.Partition(false, Width, Height, safe, fileMain, controlMain, 0);
        checks.True("列布局文件栏背景纵贯窗口且贴左边",
            Near(panes.FileBar.X, 0) && Near(panes.FileBar.Y, 0) && Near(panes.FileBar.Height, Height),
            panes.FileBar.ToString());
        checks.True("列布局文件栏内容纵贯窗口（顶部/底部安全区不推列表）且宽取固定内容宽与栏内剩余宽度较小者",
            Near(panes.FileContent.Y, 0) && Near(panes.FileContent.Height, Height)
            && Near(panes.FileContent.X, safe.Left)
            && Near(panes.FileContent.Width,
                Math.Min(MainScreenLayout.FileBarContentWidth,
                    fileMain - MainScreenLayout.Divider - safe.Left)),
            panes.FileContent.ToString());
        checks.True("列布局控制栏内容纵贯窗口并贴右边",
            Near(panes.ControlContent.Y, 0) && Near(panes.ControlContent.Height, Height)
            && Near(panes.ControlContent.MaxX, Width), panes.ControlContent.ToString());
        checks.True("列布局主图分区满幅并夹在左右栏之间",
            Near(panes.Photo.Y, 0) && Near(panes.Photo.Height, Height)
            && Near(panes.Photo.X, fileMain) && Near(panes.Photo.Width, Width - fileMain - controlMain),
            panes.Photo.ToString());
    }

    private static void Joined(Checks checks)
    {
        var safe = new EdgeInsets(0, 0, 0, 0);
        double fileMainColumn = 117;
        double fileMainRow = 224;
        double controlMain = 85;
        double analysisCross = 64;
        var column = ShellPaneLayout.Partition(false, Width, Height, safe, fileMainColumn, controlMain, analysisCross);
        checks.True("列布局分析栏与控制栏相邻时消除内部分隔线",
            Near(column.ControlDivider.Width, 0) && Near(column.ControlDivider.Height, 0),
            column.ControlDivider.ToString());
        checks.True("列布局工具区背景取分析栏到窗口右缘的连续并集",
            Near(column.ControlBackground.X, column.Analysis.X)
            && Near(column.ControlBackground.Width, Width - column.Analysis.X),
            column.ControlBackground.ToString());
        checks.True("列布局相邻时控制内容宽度含原分隔线区域",
            Near(column.ControlContent.Width, controlMain - MainScreenLayout.Divider)
            && Near(column.ControlContent.MaxX, Width),
            column.ControlContent.ToString());

        var row = ShellPaneLayout.Partition(true, Width, Height, safe, fileMainRow, controlMain, analysisCross);
        checks.True("行布局分析栏与控制栏相邻时同样消除内部隔线",
            Near(row.ControlDivider.Width, 0) && Near(row.ControlDivider.Height, 0),
            row.ControlDivider.ToString());
        checks.True("行布局工具区背景取分析栏到窗口底边的连续并集",
            Near(row.ControlBackground.Y, row.Analysis.Y) && Near(row.ControlBackground.MaxY, Height),
            row.ControlBackground.ToString());
        checks.True("行布局相邻时主图吸收两侧栏位后的剩余高度（相接处只留一条分隔线）",
            Near(row.Photo.Height, Height - fileMainRow - analysisCross
                - (controlMain - MainScreenLayout.Divider)),
            row.Photo.ToString());
    }

    private static void NarrowToolRegion(Checks checks)
    {
        var safe = new EdgeInsets(0, 32, 0, 0);
        double fileMain = 197;
        double controlMain = 163;
        double availableCross = 480 - safe.Top;
        double expectedAnalysis = Math.Floor(availableCross - fileMain - controlMain
            + MainScreenLayout.Divider - 1);
        double analysis = ToolRegionGeometry.FitAnalysis(144, availableCross, fileMain, controlMain);
        var row = ShellPaneLayout.Partition(true, 560, 480, safe, fileMain, controlMain, analysis);
        checks.True("窄行布局压缩分析瓦片，保留主图及分析与控制的接缝",
            Near(row.Photo.Height, 1) && Near(row.Analysis.MaxY, row.ControlContent.Y)
            && Near(analysis, expectedAnalysis) && Near(row.ControlContent.MaxY, 480),
            row.ToString());
        double columnAvailableCross = 433.44;
        double columnFileMain = 111;
        double columnControlMain = 55;
        double expectedColumnAnalysis = Math.Floor(columnAvailableCross - columnFileMain - columnControlMain
            + MainScreenLayout.Divider - 1);
        analysis = ToolRegionGeometry.FitAnalysis(351, columnAvailableCross, columnFileMain, columnControlMain);
        var column = ShellPaneLayout.Partition(false, columnAvailableCross, Height, default,
            columnFileMain, columnControlMain, analysis);
        checks.True("窄列布局压缩分析瓦片且同控制栏共边",
            Near(analysis, expectedColumnAnalysis) && column.Photo.Width >= 1
            && Near(column.Analysis.MaxX, column.ControlContent.X), column.ToString());
        checks.True("空间容不下一枚带边距的瓦片时释放分析栏",
            Near(ToolRegionGeometry.FitAnalysis(144, 375, 197, 163), 0), "余量不足");
    }

    private static void ZeroPanes(Checks checks)
    {
        var safe = new EdgeInsets(12, 24, 8, 20);
        double fileMainRow = 224;
        double fileMainColumn = 117;
        double analysisCross = 64;
        var row = ShellPaneLayout.Partition(true, Width, Height, safe, fileMainRow, 0, 0);
        checks.True("行布局控制栏隐藏时控制分隔线、工具区背景与内容归零",
            row.ControlDivider == default && row.ControlBackground == default && row.ControlContent == default,
            $"{row.ControlDivider} / {row.ControlBackground} / {row.ControlContent}");
        checks.True("行布局控制栏隐藏后主图占到安全区底边",
            Near(row.Photo.MaxY, Height - safe.Bottom), row.Photo.ToString());

        var column = ShellPaneLayout.Partition(false, Width, Height, safe, fileMainColumn, 0, 0);
        checks.True("列布局控制栏隐藏时控制栏矩形归零、主图贴到窗口右缘",
            column.ControlDivider == default && column.ControlBackground == default
            && column.ControlContent == default && Near(column.Photo.MaxX, Width),
            $"{column.ControlDivider} / {column.ControlBackground} / {column.ControlContent} / {column.Photo}");

        var rowAnalysis = ShellPaneLayout.Partition(true, Width, Height, safe, fileMainRow, 0, analysisCross);
        checks.True("行布局仅有分析栏时分析区贴住安全区底边、工具区背景铺到窗口底边",
            Near(rowAnalysis.Analysis.Y, Height - safe.Bottom - analysisCross)
            && Near(rowAnalysis.Analysis.MaxY, Height - safe.Bottom)
            && Near(rowAnalysis.ControlBackground.Y, rowAnalysis.Analysis.Y)
            && Near(rowAnalysis.ControlBackground.MaxY, Height)
            && rowAnalysis.ControlContent == default && rowAnalysis.ControlDivider == default,
            $"{rowAnalysis.Analysis} / {rowAnalysis.ControlBackground}");

        var columnAnalysis = ShellPaneLayout.Partition(false, Width, Height, safe, fileMainColumn, 0, analysisCross);
        checks.True("列布局仅有分析栏时工具区背景从分析栏铺到窗口右缘",
            Near(columnAnalysis.Analysis.X, Width - analysisCross)
            && Near(columnAnalysis.ControlBackground.X, columnAnalysis.Analysis.X)
            && Near(columnAnalysis.ControlBackground.Width, analysisCross)
            && columnAnalysis.ControlContent == default && columnAnalysis.ControlDivider == default,
            $"{columnAnalysis.Analysis} / {columnAnalysis.ControlBackground}");
    }

    private static void FileContentOverride(Checks checks)
    {
        var safe = new EdgeInsets(62, 0, 0, 0);
        double fileMain = 168;
        double fileContentX = safe.Left;
        double fileContentWidth = fileMain - safe.Left;
        var panes = ShellPaneLayout.Partition(false, Width, Height, safe, fileMain, 0, 0,
            fileContentX, fileContentWidth);
        checks.True("列布局文件栏内容可显式给起点与宽度（胶片条从安全区前导之后起排）",
            Near(panes.FileContent.X, fileContentX) && Near(panes.FileContent.Width, fileContentWidth)
            && Near(panes.FileContent.Height, Height), panes.FileContent.ToString());
    }

    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) <= Exact;
}
