using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// 主图视口的适应区/视图区分离：零内边距时与引入适应区之前的公式逐位一致；非零内边距时适应态在适应区内
/// 居中贴边、平移极限落在适应区边缘、视口中心语义（含导航图可见范围）取适应区中心。
/// </summary>
internal static class PhotoViewportChecks
{
    /// <summary>几何比较容差（点、倍率、UV 统一用它）。</summary>
    private const double Tolerance = 1e-6;

    /// <summary>跑零内边距等价与适应区几何两组断言。</summary>
    /// <param name="c">断言收集器。</param>
    public static void Run(Checks c)
    {
        CheckZeroInsets(c);
        CheckFitArea(c);
        CheckFitAreaImageChange(c);
        CheckPanBounds(c);
        CheckSwipeGesture(c);
    }

    /// <summary>零内边距：默认与显式清零的内边距完全一致，且关键数值与引入适应区之前的手算值相同。</summary>
    /// <param name="c">断言收集器。</param>
    private static void CheckZeroInsets(Checks c)
    {
        c.Section("视口适应区：零内边距等价");
        PhotoViewport implicitZero = RunLegacySequence(explicitInsets: false);
        PhotoViewport explicitZero = RunLegacySequence(explicitInsets: true);

        c.Equal("默认内边距为零", default(EdgeInsets), implicitZero.FitInsets);
        c.Equal("显式清零后适应区宽等于视图宽", implicitZero.ViewWidth, explicitZero.FitWidth);
        c.Equal("适应倍率一致", implicitZero.FitScale, explicitZero.FitScale);
        c.Equal("缩放一致", implicitZero.Scale, explicitZero.Scale);
        c.Equal("横向平移一致", implicitZero.PanX, explicitZero.PanX);
        c.Equal("纵向平移一致", implicitZero.PanY, explicitZero.PanY);
        c.Equal("适应状态一致", implicitZero.IsFit, explicitZero.IsFit);
        c.Equal("跟随对焦一致", implicitZero.FollowsFocus, explicitZero.FollowsFocus);
        c.Equal("视口中心 UV 一致", implicitZero.CenterUV, explicitZero.CenterUV);
        c.Equal("导航图可见范围一致", implicitZero.NavigationViewport, explicitZero.NavigationViewport);
        c.Equal("图像点视图坐标一致", implicitZero.ViewPoint(.5, .5), explicitZero.ViewPoint(.5, .5));

        Near(c, "默认导航图长边取 nav.longEdge 令牌", DesignTokens.NavLongEdge,
            PhotoViewport.DefaultNavigationLongEdge);

        // 手算：1000×800 视图、4000×3000 图像 → 适应倍率 0.25；缩放/平移与导航图白框的既有口径。
        Near(c, "适应倍率 0.25", .25, implicitZero.FitScale);
        Near(c, "最终缩放 0.5", .5, implicitZero.Scale);
        Near(c, "中心定位后横向平移钳制到 500", 500, implicitZero.PanX);
        Near(c, "中心定位后纵向平移钳制到 -350", -350, implicitZero.PanY);
        var center = implicitZero.CenterUV;
        Near(c, "视口中心横向 UV 0.25", .25, center.U);
        Near(c, "视口中心纵向 UV 0.733333（-375 被钳到 -350）", 1100d / 1500, center.V);
        var navigation = implicitZero.NavigationViewport;
        double navWidth = PhotoViewport.DefaultNavigationLongEdge;
        double navHeight = navWidth * implicitZero.ImageHeight / implicitZero.ImageWidth;
        double displayedWidth = implicitZero.ImageWidth * implicitZero.Scale;
        double displayedHeight = implicitZero.ImageHeight * implicitZero.Scale;
        double expectedNavWidth = implicitZero.FitWidth / displayedWidth * navWidth;
        double expectedNavHeight = implicitZero.FitHeight / displayedHeight * navHeight;
        double expectedNavX = center.U * navWidth - expectedNavWidth / 2;
        double expectedNavY = center.V * navHeight - expectedNavHeight / 2;
        Near(c, "导航图可见框左缘按中心比例与可见宽度推导", expectedNavX, navigation.X);
        Near(c, "导航图可见框顶边按中心比例与可见高度推导", expectedNavY, navigation.Y);
        Near(c, "导航图可见框宽等于适应区占显示宽比例乘导航图宽", expectedNavWidth, navigation.Width);
        Near(c, "导航图可见框高等于适应区占显示高比例乘导航图高", expectedNavHeight, navigation.Height);
        var photoCenter = implicitZero.ViewPoint(.5, .5);
        Near(c, "照片中心横向视图坐标 1000", 1000, photoCenter.X);
        Near(c, "照片中心纵向视图坐标 50", 50, photoCenter.Y);
    }

    /// <summary>非零内边距：适应态居中贴边、放大后的平移极限落在适应区边缘、小轴居中、中心语义与双击锚点。</summary>
    /// <param name="c">断言收集器。</param>
    private static void CheckFitArea(Checks c)
    {
        c.Section("视口适应区：非零内边距");
        Near(c, "最小物理缩放倍率取 image.zoom.minScale 令牌", DesignTokens.ImageZoomMinScale,
            PhotoViewport.MinPhysicalScale);
        Near(c, "最大物理缩放倍率取 image.zoom.maxScale 令牌", DesignTokens.ImageZoomMaxScale,
            PhotoViewport.MaxPhysicalScale);
        var viewport = FitAreaViewport();
        c.Equal("内边距原样记录", Insets, viewport.FitInsets);
        Near(c, "适应区宽 = 视图宽 − 左右内边距", 940, viewport.FitWidth);
        Near(c, "适应区高 = 视图高 − 上下内边距", 550, viewport.FitHeight);
        Near(c, "适应区中心横向偏移 (L−R)/2", 10, viewport.FitCenterX);
        Near(c, "适应区中心纵向偏移 (T−B)/2", -35, viewport.FitCenterY);
        Near(c, "适应倍率按适应区算", 550d / 3000, viewport.FitScale);
        Near(c, "适应态横向平移到适应区中心", 10, viewport.PanX);
        Near(c, "适应态纵向平移到适应区中心", -35, viewport.PanY);

        var fit = PhotoRect(viewport);
        var area = FitRect(viewport);
        c.True("适应态照片在适应区内（四边不越界）",
            fit.Left >= area.Left - Tolerance && fit.Top >= area.Top - Tolerance
            && fit.Right <= area.Right + Tolerance && fit.Bottom <= area.Bottom + Tolerance,
            $"照片 {Format(fit)} 超出适应区 {Format(area)}");
        Near(c, "适应态照片水平居中于适应区", (area.Left + area.Right) / 2, (fit.Left + fit.Right) / 2);
        Near(c, "适应态照片垂直居中于适应区", (area.Top + area.Bottom) / 2, (fit.Top + fit.Bottom) / 2);
        c.True("适应态至少有轴贴边", Near(fit.Top, area.Top) || Near(fit.Bottom, area.Bottom)
            || Near(fit.Left, area.Left) || Near(fit.Right, area.Right),
            $"照片 {Format(fit)} 在适应区 {Format(area)} 内没有贴边");
        var fitCenter = viewport.CenterUV;
        Near(c, "适应态 CenterUV 横向为 0.5", .5, fitCenter.U);
        Near(c, "适应态 CenterUV 纵向为 0.5", .5, fitCenter.V);

        // 放大态：100% 物理倍率下自适应区中心放大，平移极限让照片边缘落在适应区边缘。
        viewport.ZoomToPhysical(1);
        Near(c, "物理 100% 缩放 = 1/BackingScale", .5, viewport.Scale);
        Near(c, "以适应区中心为锚点的缩放不移动照片", 10, viewport.PanX);
        Near(c, "以适应区中心为锚点的缩放不移动照片（纵向）", -35, viewport.PanY);
        viewport.PanBy(1e6, 1e6);
        var topLeft = PhotoRect(viewport);
        Near(c, "拖到极限时照片左边缘对齐适应区左边缘", area.Left, topLeft.Left);
        Near(c, "拖到极限时照片上边缘对齐适应区上边缘", area.Top, topLeft.Top);
        viewport.PanBy(-1e6, -1e6);
        var bottomRight = PhotoRect(viewport);
        Near(c, "拖到另一极限时照片右边缘对齐适应区右边缘", area.Right, bottomRight.Right);
        Near(c, "拖到另一极限时照片下边缘对齐适应区下边缘", area.Bottom, bottomRight.Bottom);

        viewport.FitToView();
        viewport.ZoomToPhysical(1);
        var zoomed = viewport.NavigationViewport;
        double zoomedNavWidth = PhotoViewport.DefaultNavigationLongEdge;
        double zoomedNavHeight = zoomedNavWidth * viewport.ImageHeight / viewport.ImageWidth;
        double zoomedDisplayedWidth = viewport.ImageWidth * viewport.Scale;
        double zoomedDisplayedHeight = viewport.ImageHeight * viewport.Scale;
        double expectedZoomedWidth = viewport.FitWidth / zoomedDisplayedWidth * zoomedNavWidth;
        double expectedZoomedHeight = viewport.FitHeight / zoomedDisplayedHeight * zoomedNavHeight;
        var zoomedCenter = viewport.CenterUV;
        double expectedZoomedX = zoomedCenter.U * zoomedNavWidth - expectedZoomedWidth / 2;
        double expectedZoomedY = zoomedCenter.V * zoomedNavHeight - expectedZoomedHeight / 2;
        Near(c, "放大后导航框横向偏移按适应区与中心比例算", expectedZoomedX, zoomed.X);
        Near(c, "放大后导航框纵向偏移按适应区与中心比例算", expectedZoomedY, zoomed.Y);
        Near(c, "放大后导航框宽按适应区宽与显示宽比例算", expectedZoomedWidth, zoomed.Width);
        Near(c, "放大后导航框高按适应区高与显示高比例算", expectedZoomedHeight, zoomed.Height);

        // 无锚点缩放（键盘比例缩放）锚定适应区中心：照片中心不动。
        viewport.FitToView();
        viewport.ZoomBy(2, null);
        Near(c, "无锚点缩放锚定适应区中心（横向）", 10, viewport.PanX);
        Near(c, "无锚点缩放锚定适应区中心（纵向）", -35, viewport.PanY);

        // 双击/Fit 无锚点：适应态以适应区中心为不动点放大到物理 100%。
        viewport.FitToView();
        var anchorBefore = viewport.ViewPoint(.5, .5);
        viewport.ToggleFit(null);
        Near(c, "ToggleFit 放大到物理 100%", .5, viewport.Scale);
        var anchorAfter = viewport.ViewPoint(.5, .5);
        Near(c, "ToggleFit 后适应区中心的图像点不动（横向）", anchorBefore.X, anchorAfter.X);
        Near(c, "ToggleFit 后适应区中心的图像点不动（纵向）", anchorBefore.Y, anchorAfter.Y);
        Near(c, "ToggleFit 锚点就是适应区中心（横向）", 510, anchorAfter.X);
        Near(c, "ToggleFit 锚点就是适应区中心（纵向）", 365, anchorAfter.Y);

        // 照片小于适应区的轴（横向贴边、纵向留白）居中于适应区。
        var shortImage = new PhotoViewport();
        shortImage.SetFitInsets(Insets);
        shortImage.ResizeView(1000, 800, 2);
        shortImage.ApplyImage(4000, 1500, 1, 4000);
        Near(c, "短图适应态横向贴边", 10, shortImage.PanX);
        Near(c, "短图小于适应区的轴居中于适应区", -35, shortImage.PanY);
        var shortRect = PhotoRect(shortImage);
        Near(c, "短图垂直居中于适应区", 365, (shortRect.Top + shortRect.Bottom) / 2);
        shortImage.ToggleFit(null);
        Near(c, "短图放大后纵向仍在适应区内居中", -35, shortImage.PanY);

        // 对焦容差取 image.focus.followTolerance 令牌。
        var focusViewport = FitAreaViewport();
        focusViewport.SetFocus(.5, .5);
        c.True("适应态下即使有对焦点也不判定跟随", !focusViewport.IsViewCenteredOnFocusPoint);
        focusViewport.ToggleFit(null);
        focusViewport.SetFocus(.5, .5);
        c.True("视口中心落在对焦点时判定跟随", focusViewport.IsViewCenteredOnFocusPoint);
        double focusTolerance = DesignTokens.ImageFocusFollowTolerance;
        focusViewport.SetFocus(.5 + focusTolerance * .5, .5);
        c.True("对焦偏差在容差内视为居中", focusViewport.IsViewCenteredOnFocusPoint);
        focusViewport.SetFocus(.5 + focusTolerance + .01, .5);
        c.True("对焦偏差超过容差不再视为居中", !focusViewport.IsViewCenteredOnFocusPoint);

        // 缩放上下限取 image.zoom.minScale / maxScale 令牌。
        var boundsViewport = FitAreaViewport();
        boundsViewport.ToggleFit(null);
        boundsViewport.ZoomToPhysical(DesignTokens.ImageZoomMaxScale * 2);
        Near(c, "缩放上限夹到 image.zoom.maxScale 令牌", DesignTokens.ImageZoomMaxScale,
            boundsViewport.PhysicalScale);
        boundsViewport.ZoomToPhysical(DesignTokens.ImageZoomMinScale / 2);
        Near(c, "缩放下限夹到 image.zoom.minScale 令牌", DesignTokens.ImageZoomMinScale,
            boundsViewport.PhysicalScale);
    }

    /// <summary>非零内边距下的切图相对平移：以适应区中心为基准保存与还原。</summary>
    /// <param name="c">断言收集器。</param>
    private static void CheckFitAreaImageChange(Checks c)
    {
        c.Section("视口适应区：切图相对平移");
        var viewport = FitAreaViewport();
        viewport.ToggleFit(null);
        viewport.PanBy(100, 100);
        Near(c, "放大态平移生效", 110, viewport.PanX);
        Near(c, "放大态平移生效（纵向）", 65, viewport.PanY);
        viewport.BeginImageChange();
        viewport.ApplyImage(3000, 2250, 1, 3000);
        Near(c, "切到 3/4 尺寸照片后相对适应区中心的横向偏移按比例缩小", 85, viewport.PanX);
        Near(c, "切到 3/4 尺寸照片后相对适应区中心的纵向偏移按比例缩小", 40, viewport.PanY);
    }

    /// <summary>平移边界：与 ClampPan 逐位一致，小于适应区的轴上下界坍缩到适应区中心。</summary>
    private static void CheckPanBounds(Checks c)
    {
        c.Section("视口平移边界（IMAGE-05）");
        var viewport = FitAreaViewport();
        var fitBounds = viewport.PanBounds;
        Near(c, "适应态横轴下界等于适应区中心", viewport.FitCenterX, fitBounds.MinX);
        Near(c, "适应态横轴上界等于适应区中心", viewport.FitCenterX, fitBounds.MaxX);
        Near(c, "适应态纵轴下界等于适应区中心", viewport.FitCenterY, fitBounds.MinY);
        Near(c, "适应态纵轴上界等于适应区中心", viewport.FitCenterY, fitBounds.MaxY);

        viewport.ToggleFit(null);
        var zoomedBounds = viewport.PanBounds;
        c.True("放大态横轴具备平移余量", zoomedBounds.MaxX > zoomedBounds.MinX + 10);
        c.True("放大态纵轴具备平移余量", zoomedBounds.MaxY > zoomedBounds.MinY + 10);
        viewport.PanBy(10000, 10000);
        Near(c, "正向越界钳制等于 PanBounds.MaxX", zoomedBounds.MaxX, viewport.PanX);
        Near(c, "正向越界钳制等于 PanBounds.MaxY", zoomedBounds.MaxY, viewport.PanY);
        viewport.PanBy(-20000, -20000);
        Near(c, "负向越界钳制等于 PanBounds.MinX", zoomedBounds.MinX, viewport.PanX);
        Near(c, "负向越界钳制等于 PanBounds.MinY", zoomedBounds.MinY, viewport.PanY);
    }

    /// <summary>适应态横/竖轻扫统一判定（INPUT-06）。</summary>
    private static void CheckSwipeGesture(Checks c)
    {
        c.Section("适应态横/竖轻扫判定（INPUT-06）");
        Near(c, "轻扫位移阈值取 image.swipe.threshold 令牌", DesignTokens.ImageSwipeThreshold, PhotoSwipeGesture.Threshold);
        Near(c, "轻扫占优比取 image.swipe.dominance 令牌", DesignTokens.ImageSwipeDominance, PhotoSwipeGesture.Dominance);
        c.Equal("左滑翻到下一张", 1, PhotoSwipeGesture.Evaluate(-24, 0, -300, 0));
        c.Equal("右滑翻到上一张", -1, PhotoSwipeGesture.Evaluate(24, 0, 300, 0));
        c.Equal("上滑翻到下一张", 1, PhotoSwipeGesture.Evaluate(0, -24, 0, -300));
        c.Equal("下滑翻到上一张", -1, PhotoSwipeGesture.Evaluate(0, 24, 0, 300));
        c.Equal("低于位移阈值不翻页", 0, PhotoSwipeGesture.Evaluate(-23.9, 0, -500, 0));
        c.Equal("斜向拖动不翻页", 0, PhotoSwipeGesture.Evaluate(-30, 25, -400, 300));
        c.Equal("明显反向折返取消翻页", 0, PhotoSwipeGesture.Evaluate(-60, 0, 120, 0));
        c.Equal("纵向明显反向折返取消翻页", 0, PhotoSwipeGesture.Evaluate(0, -60, 0, 120));
        c.Equal("停顿微抖动不误取消翻页", 1, PhotoSwipeGesture.Evaluate(-60, 0, 15, 0));

        c.Section("触控板适应态轻扫与修饰键防爆（INPUT-03/04/06）");
        var swipe = new TrackpadSwipeSession();
        swipe.Begin(isFit: true);
        swipe.Feed(-15, 0, 0.01);
        swipe.Feed(-15, 0, 0.01);
        c.Equal("显式阶段左滑翻下一张", 1, swipe.End(isStillFit: true));
        swipe.Begin(isFit: true);
        swipe.Feed(0, 30, 0.01);
        c.Equal("显式阶段下滑翻上一张", -1, swipe.End(isStillFit: true));
        swipe.Begin(isFit: true);
        swipe.Feed(-50, 0, 0.01);
        swipe.Feed(10, 0, 0.01);
        c.Equal("显式阶段反向折返取消翻页", 0, swipe.End(isStillFit: true));
        swipe.Begin(isFit: false);
        swipe.Feed(-60, 0, 0.01);
        c.Equal("放大态起手整轮不翻页", 0, swipe.End(isStillFit: true));

        var stream = new TrackpadSwipeSession();
        c.Equal("流式模式未达阈值不触发", 0, stream.FeedStream(-12, 0, 1.00, isFit: true));
        c.Equal("流式模式达阈值触发一次下一张", 1, stream.FeedStream(-14, 0, 1.02, isFit: true));
        c.Equal("流式模式惯性尾巴锁存不重复翻页", 0, stream.FeedStream(-30, 0, 1.05, isFit: true));
        c.Equal("流式模式惯性持续刷新不解锁", 0, stream.FeedStream(-30, 0, 1.20, isFit: true));
        c.Equal("流式模式空闲后新轻扫翻上一张", -1, stream.FeedStream(30, 0, 1.50, isFit: true));
        c.Equal("流式模式非适应态不触发并锁存", 0, stream.FeedStream(-40, 0, 2.00, isFit: false));
        c.Equal("流式模式刚切回适应态同手势不误触发", 0, stream.FeedStream(-40, 0, 2.05, isFit: true));

        var modWheel = new ModifierWheelAccumulator();
        c.Equal("修饰键精确滚动不足一步不触发", 0, modWheel.ConsumeSteps("Next", 80, 1.00, repeatable: true));
        c.Equal("修饰键精确滚动累计满一步触发一次", 1, modWheel.ConsumeSteps("Next", 60, 1.05, repeatable: true));
        c.Equal("修饰键精确滚动余量不足再触发", 0, modWheel.ConsumeSteps("Next", 50, 1.10, repeatable: true));
        c.Equal("不可重复命令单次最多触发一次", 1, modWheel.ConsumeSteps("ToggleEnhance", 360, 2.00, repeatable: false));
        c.True("连续缩放正增量放大", ModifierWheelAccumulator.ContinuousZoomRatio(28) > 1.2);
        c.True("连续缩放负增量缩小", ModifierWheelAccumulator.ContinuousZoomRatio(-28) < 0.85);
        Near(c, "连续缩放安全上限钳制", ModifierWheelAccumulator.MaxStepZoom, ModifierWheelAccumulator.ContinuousZoomRatio(10000));
        Near(c, "连续缩放安全下限钳制", ModifierWheelAccumulator.MinStepZoom, ModifierWheelAccumulator.ContinuousZoomRatio(-10000));
    }

    /// <summary>验收用的非对称内边距：左 40、上 90、右 20、下 160。</summary>
    private static EdgeInsets Insets => new(40, 90, 20, 160);

    /// <summary>1000×800 视图、4000×3000 图像、非对称内边距的适应态视口。</summary>
    /// <returns>已适应到适应区的视口。</returns>
    private static PhotoViewport FitAreaViewport()
    {
        var viewport = new PhotoViewport();
        viewport.SetFitInsets(Insets);
        viewport.ResizeView(1000, 800, 2);
        viewport.ApplyImage(4000, 3000, 1, 4000);
        return viewport;
    }

    /// <summary>
    /// 一段代表性操作序列：缩放视图 → 上屏 → 适应 → 比例放大 → 拖动 → 切回适应 → 手势写入 → 导航图定位。
    /// 默认内边距与显式 <see cref="PhotoViewport.SetFitInsets"/> 清零走同一条序列，用于证明两者结果逐位相同。
    /// </summary>
    /// <param name="explicitInsets">是否显式写入全零内边距。</param>
    /// <returns>序列结束后的视口。</returns>
    private static PhotoViewport RunLegacySequence(bool explicitInsets)
    {
        var viewport = new PhotoViewport();
        if (explicitInsets) viewport.SetFitInsets(new EdgeInsets(0, 0, 0, 0));
        viewport.ResizeView(1000, 800, 2);
        viewport.ApplyImage(4000, 3000, 1, 4000);
        viewport.FitToView();
        viewport.ZoomBy(2, null);
        viewport.PanBy(300, 200);
        viewport.ToggleFit(null);
        viewport.ApplyGestureView(.5, 100, 50);
        viewport.CenterOnNormalizedPoint(.25, .75);
        return viewport;
    }

    /// <summary>照片在视图坐标中的外接矩形。</summary>
    /// <param name="viewport">视口。</param>
    private static (double Left, double Top, double Right, double Bottom) PhotoRect(PhotoViewport viewport)
    {
        double width = viewport.ImageWidth * viewport.Scale, height = viewport.ImageHeight * viewport.Scale;
        double centerX = viewport.ViewWidth / 2 + viewport.PanX, centerY = viewport.ViewHeight / 2 + viewport.PanY;
        return (centerX - width / 2, centerY - height / 2, centerX + width / 2, centerY + height / 2);
    }

    /// <summary>适应区在视图坐标中的矩形。</summary>
    /// <param name="viewport">视口。</param>
    private static (double Left, double Top, double Right, double Bottom) FitRect(PhotoViewport viewport)
    {
        var insets = viewport.FitInsets;
        return (insets.Left, insets.Top, insets.Left + viewport.FitWidth, insets.Top + viewport.FitHeight);
    }

    private static bool Near(double actual, double expected, double tolerance = Tolerance)
        => Math.Abs(actual - expected) <= tolerance;

    private static void Near(Checks c, string item, double expected, double actual, double tolerance = Tolerance)
        => c.True(item, Near(actual, expected, tolerance), $"期望 {expected}，实际 {actual}");

    private static string Format((double Left, double Top, double Right, double Bottom) rect)
        => $"({rect.Left:0.###},{rect.Top:0.###},{rect.Right:0.###},{rect.Bottom:0.###})";
}
