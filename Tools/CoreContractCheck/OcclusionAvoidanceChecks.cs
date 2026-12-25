using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>SHELL-10/11 角部硬件遮挡顺栏避让与主图适应区兜底纯几何契约。</summary>
internal static class OcclusionAvoidanceChecks
{
    private const double Eps = 0.01;

    public static void Run(Checks c)
    {
        c.Section("角部硬件遮挡顺栏避让（SHELL-10/11）");

        // 折叠屏竖屏（466×678）右上角摄像头遮挡盒 (382, 0, 84×82) + 镜头孔 (399.67, 29.33, 37×37)
        LayoutRect[] duoPortrait = [new(399.67, 29.33, 37, 37), new(382, 0, 84, 82)];
        var (topL, topR) = OcclusionAvoidance.AlongHorizontalBand(8, 44, 466, duoPortrait);
        c.True("折叠竖屏顶行顺水平避让右上角摄像头", Near(topL, 0) && Near(topR, 84), $"L={topL:0.##} R={topR:0.##}");
        var (botL, botR) = OcclusionAvoidance.AlongHorizontalBand(600, 44, 466, duoPortrait);
        c.True("折叠竖屏底行不相交不缩进", Near(botL, 0) && Near(botR, 0), $"L={botL:0.##} R={botR:0.##}");
        double leadRight = OcclusionAvoidance.BandInsetForOcclusion(20, topR, 16);
        c.True("遮挡不二次叠加外边距（贴齐 382）", Near(leadRight + 16, 84), $"leadRight+edge={leadRight + 16:0.##}");

        // 折叠屏横屏 LandscapeRight（678×466）左上角摄像头 (0, 0, 84×82)
        LayoutRect[] duoLandRight = [new(29.33, 29.33, 37, 37), new(0, 0, 84, 82)];
        var (colT, colB) = OcclusionAvoidance.AlongVerticalBand(0, 104, 466, duoLandRight);
        c.True("折叠横屏左列顺垂直避让左上角摄像头", Near(colT, 82) && Near(colB, 0), $"T={colT:0.##} B={colB:0.##}");
        var (ctrlT, ctrlB) = OcclusionAvoidance.AlongVerticalBand(626, 44, 466, duoLandRight);
        c.True("折叠横屏右控制列不相交不退让", Near(ctrlT, 0) && Near(ctrlB, 0), $"T={ctrlT:0.##} B={ctrlB:0.##}");

        // 折叠屏横屏 LandscapeLeft（678×466）右下角摄像头 (594, 384, 84×82)
        LayoutRect[] duoLandLeft = [new(594, 384, 84, 82)];
        var (rColT, rColB) = OcclusionAvoidance.AlongVerticalBand(574, 104, 466, duoLandLeft);
        c.True("折叠横屏右列顺垂直避让右下角摄像头", Near(rColT, 0) && Near(rColB, 82), $"T={rColT:0.##} B={rColB:0.##}");

        // 常规 iPhone 居中灵动岛不触发边端顺栏缩进
        LayoutRect[] dynamicIslandPortrait = [new(139, 11, 125, 37)];
        var (diL, diR) = OcclusionAvoidance.AlongHorizontalBand(8, 44, 402, dynamicIslandPortrait);
        c.True("常规竖屏居中灵动岛不触发横栏边端缩进", Near(diL, 0) && Near(diR, 0), $"L={diL:0.##} R={diR:0.##}");

        LayoutRect[] dynamicIslandLand = [new(11, 139, 37, 125)];
        var (diT, diB) = OcclusionAvoidance.AlongVerticalBand(0, 104, 402, dynamicIslandLand);
        c.True("常规横屏居中灵动岛不触发竖栏边端退让", Near(diT, 0) && Near(diB, 0), $"T={diT:0.##} B={diB:0.##}");

        // 主图适应区兜底：折叠竖屏顶行(60)与 84×82 遮挡盒相交 → 仅上缘最小退让至 82，右缘不扣 84
        var portraitFit = OcclusionAvoidance.ApplyPhotoAvoidance(new EdgeInsets(0, 60, 0, 157), 466, 678, duoPortrait);
        c.True("折叠竖屏主图适应区仅最小退让顶缘至 82（不扣右侧 84）",
            Near(portraitFit.Left, 0) && Near(portraitFit.Top, 82) && Near(portraitFit.Right, 0) && Near(portraitFit.Bottom, 157),
            portraitFit.ToString());

        // 折叠竖屏分析栏展开（上缘 152）或宽形态行布局（上缘 156）已盖住 82 → 主图适应区零额外扣减
        var analysisFit = OcclusionAvoidance.ApplyPhotoAvoidance(new EdgeInsets(0, 152, 0, 157), 466, 678, duoPortrait);
        c.True("顶栏已覆盖遮挡时主图适应区不变",
            Near(analysisFit.Top, 152) && Near(analysisFit.Right, 0), analysisFit.ToString());

        // 折叠横屏左列宽 104 已覆盖左上角 84×82 → 主图适应区零额外扣减
        var landFit = OcclusionAvoidance.ApplyPhotoAvoidance(new EdgeInsets(104, 0, 60, 0), 678, 466, duoLandRight);
        c.True("横屏侧列已覆盖角部遮挡时主图适应区不变",
            Near(landFit.Left, 104) && Near(landFit.Top, 0) && Near(landFit.Right, 60), landFit.ToString());

        // 宽形态行布局筛选/更多支持 contentTrailing 避让右上角遮挡
        var wideRowFilter = MobileFilterLayout.Compute(true, 466, 0, contentTrailing: 382);
        c.True("宽形态行布局筛选合体顺水平左移贴齐遮挡左缘 382",
            Near(wideRowFilter.Control.MaxX, 382) && Near(wideRowFilter.Control.Y, 10),
            wideRowFilter.Control.ToString());
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= Eps;
}
