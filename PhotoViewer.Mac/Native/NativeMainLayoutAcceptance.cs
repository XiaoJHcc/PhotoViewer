using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Mac.Native;

/// <summary>真实窗口主界面布局验收：分区拼合、筛选条、胶片栏卡片、控制栏分组与主图导航几何。</summary>
internal static class NativeMainLayoutAcceptance
{
    /// <summary>代码内固定几何允许的误差。</summary>
    private const double Exact = .01;
    /// <summary>四种参考窗口尺寸，覆盖两向布局、窄宽度常驻标题栏及恢复悬停覆盖层。</summary>
    private static readonly CGSize[] WindowSizes = [new(1200, 850), new(830, 650), new(560, 480), new(700, 480)];

    /// <summary>在隔离设置与只读素材下核对两向布局的四种窗口尺寸，输出实际几何，结束后恢复设置工作副本。</summary>
    internal static async Task RunAsync(MacMainWindow window, string output)
    {
        var settings = window.Main.Settings;
        var snapshot = settings.CreateSnapshot();
        var layoutMode = settings.LayoutMode;
        bool similarityOpen = window.Main.FileVM.FilterBar.IsSimilarityPanelOpen;
        bool filmVisible = window.Main.IsThumbnailViewVisible;
        bool controlVisible = window.Main.IsControlViewVisible;
        var geometry = new List<string>();
        var observations = new List<string>();
        var first = window.Main.CurrentFile ?? throw new InvalidOperationException("主界面布局验收缺少首图");
        Directory.CreateDirectory(output);
        try
        {
            if (window.Main.FileVM.ThumbnailList.FilteredFiles.Count < 2) throw new InvalidOperationException("主界面布局验收需要至少两张照片");
            settings.ShowRating = true;
            window.Main.IsThumbnailViewVisible = true;
            window.Main.IsControlViewVisible = true;
            // 布局几何比对要求相似聚类面板默认收起，否则文件栏宽度会多出面板的交叉轴长度，
            // 整组几何对不上。
            window.Main.FileVM.FilterBar.IsSimilarityPanelOpen = false;
            foreach (var entry in settings.ExifDisplayItems)
                entry.IsEnabled = entry.PropertyName is "Aperture" or "ExposureTime" or "Iso" or "EquivFocalLength";
            foreach (var hotkey in settings.Hotkeys)
                hotkey.IsDisplay = hotkey.Command is "Previous" or "Next" or "Exchange" or "Fit" or "ZoomInPreset" or "ZoomOutPreset";
            await Task.Delay(300);
            foreach (var mode in new[] { LayoutMode.Col, LayoutMode.Row })
            {
                settings.LayoutMode = mode;
                foreach (var size in WindowSizes)
                {
                    await SettleAsync(window, size);
                    await VerifyLayoutAsync(window, mode, size, geometry, observations);
                    NativeSnapshots.SaveMain(window, System.IO.Path.Combine(output, $"native-layout-{mode.ToString().ToLowerInvariant()}-{size.Width:0}.png"));
                    await VerifyNavigationAsync(window, observations);
                    if (Environment.GetCommandLineArgs().Contains("--pv-layout-hold") && size.Width == 830)
                    {
                        Console.WriteLine($"[NativeLayout] READY screenshot {mode}/830");
                        await Task.Delay(30000);
                    }
                }
                await VerifyPaneReleaseAsync(window, mode, observations);
            }
            await VerifyAutoOrientationAsync(window, geometry, observations);
            await VerifyStaticMatrixAsync(window, geometry, observations);
            await VerifyFilterCapsuleFallbackAsync(window, output, geometry, observations);
            await VerifyCommandButtonsAsync(window, observations);
            observations.Add("空控制组状态由 --pv-native-toolbar 覆盖");
        }
        finally
        {
            window.Main.FileVM.FilterBar.IsSimilarityPanelOpen = similarityOpen;
            settings.LayoutMode = layoutMode;
            settings.ApplySnapshot(snapshot);
            window.Main.IsThumbnailViewVisible = filmVisible;
            window.Main.IsControlViewVisible = controlVisible;
            window.Main.CurrentFile = first;
            await Task.Delay(250);
            await File.WriteAllLinesAsync(System.IO.Path.Combine(output, "native-layout-geometry.txt"), geometry);
            await File.WriteAllLinesAsync(System.IO.Path.Combine(output, "native-layout-checks.txt"), observations);
        }
    }

    /// <summary>核对外壳分区、筛选/胶片/控制栏几何全部取自共享计算，并输出实际 frame。</summary>
    private static async Task VerifyLayoutAsync(MacMainWindow window, LayoutMode mode, CGSize size, List<string> geometry, List<string> observations)
    {
        bool row = mode == LayoutMode.Row;
        string scope = $"{mode}-{size.Width:0}x{size.Height:0}";
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        if (window.Main.IsRowLayout != row) throw new InvalidOperationException($"{scope} 布局方向未按设置生效");
        var filePane = root.Subviews.Single(view => view.Subviews.Contains(window.FilmstripScroll));
        var photoPane = root.Subviews.Single(view => view.Subviews.Contains(window.Photo));
        var controlScroll = window.ControlScroll;
        int controlIndex = Array.IndexOf(root.Subviews, controlScroll);
        if (controlIndex < 1 || controlIndex + 2 >= root.Subviews.Length)
            throw new InvalidOperationException($"{scope} 根视图分区顺序改变：控制栏索引 {controlIndex}");
        var fileDivider = root.Subviews[controlIndex + 1];
        var controlDivider = root.Subviews[controlIndex + 2];
        Record(geometry, scope, "root", root.Bounds);
        Record(geometry, scope, "photoViewport", window.Photo.ConvertRectToView(window.Photo.Bounds, root));
        Record(geometry, scope, "filePane", filePane.Frame);
        Record(geometry, scope, "photoFit", window.Photo.FitArea);
        Record(geometry, scope, "controlScroll", controlScroll.Frame);
        Record(geometry, scope, "analysis", window.Analysis.Frame);

        double width = (double)root.Bounds.Width, height = (double)root.Bounds.Height;
        var panes = ExpectedPanes(window, row, width, height);
        RequireFrame(filePane.Frame, ToRect(panes.FileBar), $"{scope} 文件栏未落在共享分区");
        RequireFrame(fileDivider.Frame, ToRect(panes.FileDivider), $"{scope} 文件栏分隔线未落在共享分区");
        RequireFrame(controlScroll.Frame, ToRect(panes.ControlContent), $"{scope} 控制栏内容未落在共享工具区");
        if (window.Main.IsAnalysisViewVisible) RequireFrame(window.Analysis.Frame, ToRect(panes.Analysis), $"{scope} 分析栏未落在共享分区");
        RequireFrame(photoPane.Frame, new CGRect(0, 0, width, height), $"{scope} 主图视图未铺满根视图");
        RequireFrame(window.Photo.Frame, photoPane.Bounds, $"{scope} 主图表面未铺满根视图");
        var insets = window.Photo.FitInsets;
        RequireFrame(new CGRect((double)insets.Left, (double)insets.Top,
                width - (double)insets.Left - (double)insets.Right, height - (double)insets.Top - (double)insets.Bottom),
            ToRect(panes.Photo), $"{scope} 主图适应区未等于共享主图分区");

        VerifyControlBar(window, scope, geometry, panes.ControlContent, row);
        VerifyFilterBar(window, row, scope, filePane, panes.FileContent, geometry);
        VerifyTitlebar(window, row, scope, panes, geometry);
        await VerifyFilmstripAsync(window, row, scope, filePane, panes, geometry);
        VerifyMaterialCondition(window, row, scope, panes, observations);
        window.ShowToast("布局提示");
        var toast = window.StatusToast.Frame;
        var photoFit = window.FitArea;
        if (Math.Abs((double)(toast.X + toast.Width / 2 - photoFit.X - photoFit.Width / 2)) > .5
            || toast.Y < photoFit.Y || toast.Y + toast.Height > photoFit.Y + photoFit.Height + .5)
            throw new InvalidOperationException($"{scope} 提示条未按适应区落位：{toast} / {photoFit}");
        window.StatusToast.Hidden = true;
        observations.Add($"{scope}: 分区/主图适应区/筛选/胶片/控制栏均与共享几何一致；胶片大档固定；工具区材质按分析或实际 EXIF 出现");
        observations.Add($"{scope}: EXIF 圆角叠色/无衬底块、横竖统一原生玻璃评分胶囊与玻璃圆钮均通过断言");
    }

    /// <summary>按共享输入重算本帧分区：文件栏/控制栏/分析栏与主图适应区。</summary>
    private static ShellPaneFrames ExpectedPanes(MacMainWindow window, bool row, double width, double height)
    {
        var main = window.Main;
        bool file = main.IsThumbnailViewVisible, control = main.IsControlViewVisible, analysis = main.IsAnalysisViewVisible;
        double filterMain = window.FilterLayout.MainLength;
        double similarityColumn = 0;
#if PHOTOVIEWER_DINO
        bool similarityOpen = file && main.FileVM.FilterBar.IsSimilarityPanelOpen;
        var panel = main.FileVM.SimilarityPanel;
        if (similarityOpen)
        {
            double dock = panel.HasItems && panel.ShowActionArea ? window.Similarity.DockMeasureWidth() : 0;
            similarityColumn = row
                ? SimilarityPanelGeometry.RowWidth(panel.HasItems, panel.SimilarItems.Count, width, dock)
                : (double)window.Similarity.CrossSize + SimilarityPanelGeometry.Margin;
        }
#endif
        double fileMain = file ? MainScreenLayout.FileBarMainLength(row, filterMain, similarityColumn) : 0;
        bool joined = control && analysis;
        var measure = control ? window.ControlBar.Measure(row, row ? width : height, joined) : CGSize.Empty;
        double controlMain = control ? MainScreenLayout.ControlBarMainLength(row ? (double)measure.Height : (double)measure.Width) : 0;
        double analysisMain = row ? width : height;
        double analysisCross = analysis ? window.Analysis.CrossSize(analysisMain, joined) : 0;
        double titlebarInset = window.IsTitlebarPersistent ? DesignTokens.ShellTitlebarHeight : 0;
        return ShellPaneLayout.Partition(row, width, height, new EdgeInsets(0, titlebarInset, 0, 0),
            fileMain, controlMain, analysisCross);
    }

    /// <summary>共享矩形转原生 frame。</summary>
    private static CGRect ToRect(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>核对控制栏文档按共享分组尺寸换行/居中，子控件落入共享矩形。</summary>
    private static void VerifyControlBar(MacMainWindow window, string scope, List<string> geometry, LayoutRect content, bool row)
    {
        var bar = window.ControlBar;
        var clip = window.ControlScroll.ContentView.Bounds;
        Record(geometry, scope, "controlClip", clip);
        Record(geometry, scope, "controlDocument", bar.Frame);
        if ((double)bar.Frame.Width + Exact < (double)clip.Width || (double)bar.Frame.Height + Exact < (double)clip.Height)
            throw new InvalidOperationException($"{scope} 控制栏文档小于裁剪视口，右侧/底部出现空带：{bar.Frame}/{clip}");
        bool includeRating = window.Main.Settings.ShowRating;
        if (!bar.Commands.ContainsKey("Previous") || bar.Commands.Count < 2)
            throw new InvalidOperationException($"{scope} 控制栏缺少命令按钮");
        int expectedGroups = (bar.ExifItemCount > 0 ? 1 : 0) + (includeRating ? 1 : 0) + (bar.Commands.Count > 0 ? 1 : 0);
        if (bar.Groups.Count != expectedGroups) throw new InvalidOperationException($"{scope} 控制栏分组数 {bar.Groups.Count}，预期 {expectedGroups}");
        var sizes = new List<ToolbarGroupSize>();
        foreach (var kind in bar.GroupKinds)
            sizes.Add(kind switch
            {
                ControlBarGroupKind.Exif => ToolbarFlowLayout.Exif(bar.ExifItemCount, row, bare: !row),
                ControlBarGroupKind.Rating => ToolbarFlowLayout.Rating(RatingControlGeometry.ExpandedLength),
                _ => ToolbarFlowLayout.Commands(bar.Commands.Count),
            });
        bool joined = window.Main.IsControlViewVisible && window.Main.IsAnalysisViewVisible;
        var document = ToolbarFlowLayout.Arrange(sizes, row, row ? (double)clip.Width : (double)clip.Height, joined ? 0 : null);
        for (int index = 0; index < bar.Groups.Count; index++)
        {
            var group = bar.Groups[index];
            var expected = ToRect(document.Groups[index]);
            Record(geometry, scope, $"control.group{index}", group.Frame);
            RequireFrame(group.Frame, expected, $"{scope} 控制组 {index} 未落在共享流式矩形");
            VerifyControlGroupContents(bar, index, row, geometry, scope);
        }
    }

    /// <summary>核对 EXIF 项/评分槽位/命令按钮的实际 frame。</summary>
    private static void VerifyControlGroupContents(MacControlBar bar, int index, bool row, List<string> geometry, string scope)
    {
        var group = bar.Groups[index];
        var kind = bar.GroupKinds[index];
        switch (kind)
        {
            case ControlBarGroupKind.Exif:
                double blockMain = row ? (double)group.Bounds.Width : (double)group.Bounds.Height;
                var exif = group as MacControlBar.ExifBlockView
                    ?? throw new InvalidOperationException($"{scope} EXIF 未使用 EXIF 块视图");
                for (int item = 0; item < exif.Tiles.Count; item++)
                {
                    var expected = ExifBlockGeometry.ItemRect(item, exif.Tiles.Count, row, blockMain, bare: !row);
                    Record(geometry, scope, $"control.group{index}.item{item}", exif.Tiles[item].Frame);
                    RequireFrame(exif.Tiles[item].Frame, ToRect(expected), $"{scope} EXIF 项 {item}");
                }
                if (exif.Bare == row)
                    throw new InvalidOperationException($"{scope} EXIF 块形态与布局方向不符");
                RequireExifChrome(exif, !row, $"{scope} EXIF 块");
                break;
            case ControlBarGroupKind.Rating:
                var control = group.Subviews[0];
                var form = RatingControlGeometry.ResolveForm(row ? (double)group.Bounds.Width : (double)group.Bounds.Height);
                var controlFrame = RatingControlGeometry.ControlFrame(
                    new LayoutRect(0, 0, (double)group.Bounds.Width, (double)group.Bounds.Height), row);
                Record(geometry, scope, $"control.group{index}.rating", control.Frame);
                RequireFrame(control.Frame, ToRect(controlFrame), $"{scope} 评分控件外框未取共享槽位");
                if (control is not MacControlBar.RatingControlView ratingControl)
                    throw new InvalidOperationException($"{scope} 评分组缺少星级控件");
                if (ratingControl.Style != NSGlassEffectViewStyle.Regular
                    || Math.Abs((double)ratingControl.CornerRadius - RatingControlGeometry.Thickness / 2) > Exact
                    || ratingControl.ContentView is not { } content)
                    throw new InvalidOperationException($"{scope} 评分控件外框未使用系统玻璃胶囊");
                double capsuleCross = row ? (double)control.Bounds.Height : (double)control.Bounds.Width;
                if (Math.Abs((double)ratingControl.CornerRadius * 2 - capsuleCross) > Exact)
                    throw new InvalidOperationException($"{scope} 评分胶囊圆角未等于控件厚度的一半：{ratingControl.CornerRadius}/{capsuleCross}");
                if (form == RatingControlForm.Expanded)
                {
                    if (bar.Ratings.Count != RatingControlGeometry.SlotCount)
                        throw new InvalidOperationException($"{scope} 展开态评分槽位不是 {RatingControlGeometry.SlotCount} 个");
                    double main = row ? (double)control.Bounds.Width : (double)control.Bounds.Height;
                    double slotCross = row ? (double)control.Bounds.Height : (double)control.Bounds.Width;
                    foreach (var button in bar.Ratings)
                    {
                        var slot = RatingControlGeometry.SlotRect((int)button.Tag, main, slotCross, row, RatingControlGeometry.Slot);
                        if (button.Hidden) throw new InvalidOperationException($"{scope} 展开态评分槽位被隐藏");
                        Record(geometry, scope, $"control.group{index}.rating{button.Tag}", button.Frame);
                        RequireFrame(button.Frame, ToRect(slot), $"{scope} 评分槽位 {button.Tag}");
                        if (!ReferenceEquals(button.Superview, content) || button is not MacControlBar.ToolbarButton native
                            || !native.Bordered || !native.ShowsBorderOnlyWhileMouseInside
                            || native.BezelStyle != NSBezelStyle.Rounded || native.BorderShape != NSControlBorderShape.Circle)
                            throw new InvalidOperationException($"{scope} 评分槽位 {button.Tag} 未使用玻璃内容区里的原生圆形悬停按钮");
                    }
                }
                else
                    throw new InvalidOperationException($"{scope} 桌面评分未保持展开态");
                break;
            case ControlBarGroupKind.Command:
                double cross = row ? (double)group.Bounds.Height : (double)group.Bounds.Width;
                double offset = Math.Max(0, (cross - ToolbarFlowLayout.CommandSize) / 2);
                for (int button = 0; button < group.Subviews.Length; button++)
                {
                    double main = ToolbarFlowLayout.CommandOffset(button);
                    var expected = row
                        ? new CGRect(main, offset, ToolbarFlowLayout.CommandSize, ToolbarFlowLayout.CommandSize)
                        : new CGRect(offset, main, ToolbarFlowLayout.CommandSize, ToolbarFlowLayout.CommandSize);
                    RequireFrame(group.Subviews[button].Frame, expected, $"{scope} 命令按钮 {button}");
                    if (group.Subviews[button] is not NSGlassEffectView glass
                        || glass.ContentView is not MacControlBar.ToolbarButton command
                        || command.BezelStyle != NSBezelStyle.Rounded || command.BorderShape != NSControlBorderShape.Circle
                        || !command.ShowsBorderOnlyWhileMouseInside
                        || glass.Style != NSGlassEffectViewStyle.Regular)
                        throw new InvalidOperationException($"{scope} 命令按钮 {button} 未使用原生玻璃视图与圆钮");
                }
                break;
        }
    }

    /// <summary>核对筛选控件按共享 WideFilterLayout 落位：顶栏三枚独立胶囊、窄宽单行回退、列布局双行胶囊。</summary>
    private static void VerifyFilterBar(MacMainWindow window, bool row, string scope, NSView filePane, LayoutRect content, List<string> geometry)
    {
        var frames = window.FilterLayout;
        double expectedHeight = row ? WideFilterLayout.RowHeight : WideFilterLayout.ColumnHeight;
        if (Math.Abs(frames.Control.Height - expectedHeight) > Exact)
            throw new InvalidOperationException($"{scope} 筛选控件高不是 {expectedHeight}：{frames.Control}");
        if (!row && !window.FilterCapsuleMode)
            throw new InvalidOperationException($"{scope} 左栏筛选没有固定使用单胶囊");

        NSView filterView;
        if (window.FilterCapsuleMode)
        {
            var capsuleGlass = window.FilterCapsuleGlass;
            filterView = capsuleGlass;
            var popup = capsuleGlass.ContentView as NSPopUpButton
                ?? throw new InvalidOperationException($"{scope} 单胶囊回退时内容不是原生下拉按钮");
            RequireFrame(filterView.Frame, new CGRect(content.X + frames.Control.X, content.Y + frames.Control.Y,
                frames.Control.Width, frames.Control.Height), $"{scope} 单胶囊外框");
            if (Math.Abs((double)capsuleGlass.CornerRadius * 2 - expectedHeight) > Exact)
                throw new InvalidOperationException($"{scope} 单胶囊圆角未随高度对半：{capsuleGlass.CornerRadius}/{expectedHeight}");
            RequireCapsulePopup(popup, new LayoutRect(0, 0, frames.Control.Width, frames.Control.Height), scope);
            VerifyFilterCapsuleHit(window, capsuleGlass, popup, scope);
            if (row)
            {
                double expected = RatingFilterWidth(window);
                if (Math.Abs(frames.Control.Width - expected) > Exact)
                    throw new InvalidOperationException($"{scope} 顶栏单胶囊未按星级自然宽：{frames.Control.Width}，预期 {expected}");
            }
            geometry.Add($"{scope}\tfilter.capsule\t({filterView.Frame.X:0.##},{filterView.Frame.Y:0.##},{filterView.Frame.Width:0.##},{filterView.Frame.Height:0.##})");
        }
        else
        {
            var group = window.FilterGlassGroup;
            var host = window.FilterGlassGroupContent;
            if (group.Hidden) throw new InvalidOperationException($"{scope} 顶栏三枚独立胶囊容器被隐藏");
            if (Math.Abs((double)group.Spacing - WideFilterLayout.Gap) > Exact)
                throw new InvalidOperationException($"{scope} 玻璃容器分组间距不是 {WideFilterLayout.Gap}：{group.Spacing}");
            if (!ReferenceEquals(group.Superview, filePane) || !ReferenceEquals(host.Superview, group))
                throw new InvalidOperationException($"{scope} 三枚胶囊未落在同一玻璃容器内容层");
            bool withToggle = window.FilterToggleVisible && frames.Toggle.Width > 0;
            double groupWidth = (withToggle ? frames.Toggle.MaxX : frames.Control.MaxX) - frames.Control.X;
            RequireFrame(group.Frame, new CGRect(content.X + frames.Control.X, content.Y + frames.Control.Y, groupWidth, expectedHeight),
                $"{scope} 玻璃容器");
            RequireFrame(host.Frame, new CGRect(0, 0, groupWidth, expectedHeight), $"{scope} 玻璃容器内容层");
            filterView = group;
            var parts = new[]
            {
                (window.FilterSortGlass, window.FilterSortButton, frames.Sort, "sort"),
                (window.FilterOrderGlass, window.FilterOrderButton, frames.Order, "order"),
                (window.FilterRatingGlass, window.FilterRatingButton, frames.Rating, "rating"),
            };
            foreach (var (glass, popup, rect, name) in parts)
            {
                if (glass.Hidden) throw new InvalidOperationException($"{scope} 独立胶囊 {name} 被隐藏");
                if (!ReferenceEquals(glass.Superview, host))
                    throw new InvalidOperationException($"{scope} 独立胶囊 {name} 不在玻璃容器内容层");
                if (glass.Style != NSGlassEffectViewStyle.Regular || Math.Abs((double)glass.CornerRadius - WideFilterLayout.RowHeight / 2) > Exact)
                    throw new InvalidOperationException($"{scope} 独立胶囊 {name} 未使用 {WideFilterLayout.RowHeight:0} 高系统玻璃胶囊");
                RequireFrame(glass.Frame, ToRect(rect), $"{scope} 独立胶囊 {name}");
                RequireGlassTint(glass, $"{scope} 独立胶囊 {name}");
                RequireFilterPopup(popup, rect, scope, name);
                VerifyFilterCapsuleHit(window, glass, popup, $"{scope}/{name}");
                Record(geometry, scope, $"filter.{name}", new CGRect(content.X + frames.Control.X + rect.X,
                    content.Y + frames.Control.Y + rect.Y, rect.Width, rect.Height));
            }
            double minSegmentWidth = DesignTokens.FilterSegmentMinWidth;
            if (!(frames.Sort.Width >= minSegmentWidth - Exact && frames.Order.Width >= minSegmentWidth - Exact))
                throw new InvalidOperationException($"{scope} 排序/方向胶囊自然宽小于 {minSegmentWidth}：{frames.Sort.Width}/{frames.Order.Width}");
            double expectedSort = FilterButtonWidth(window.Main.FileVM.FilterBar.SortModes.Select(item => item.DisplayName));
            if (Math.Abs(frames.Sort.Width - expectedSort) > Exact)
                throw new InvalidOperationException($"{scope} 排序胶囊宽不是自然紧凑宽：{frames.Sort.Width}，预期 {expectedSort}");
            double expectedOrder = FilterButtonWidth(window.Main.FileVM.FilterBar.SortOrders.Select(item => item.DisplayName));
            if (Math.Abs(frames.Order.Width - expectedOrder) > Exact)
                throw new InvalidOperationException($"{scope} 方向胶囊宽不是自然紧凑宽：{frames.Order.Width}，预期 {expectedOrder}");
            if (Math.Abs(frames.Rating.Width - RatingFilterWidth(window)) > Exact)
                throw new InvalidOperationException($"{scope} 星级胶囊宽未随条件与张数自然调整：{frames.Rating.Width}");
            if (Math.Abs(frames.Control.Width - (frames.Sort.Width + WideFilterLayout.Gap + frames.Order.Width + WideFilterLayout.Gap + frames.Rating.Width)) > Exact)
                throw new InvalidOperationException($"{scope} 三枚胶囊与组间距不连续：{frames.Control}");
            var sortCell = window.FilterSortButton.Cell as NSPopUpButtonCell
                ?? throw new InvalidOperationException($"{scope} 排序入口不是原生弹出单元格");
            string sortTitle = window.Main.FileVM.FilterBar.SortModes
                .First(item => (SortMode)item.Value == window.Main.FileVM.FilterBar.SortMode).DisplayName;
            if (sortCell.MenuItem?.Title != sortTitle)
                throw new InvalidOperationException($"{scope} 排序胶囊标题不是当前选项：{sortCell.MenuItem?.Title}");
            var orderCell = window.FilterOrderButton.Cell as NSPopUpButtonCell
                ?? throw new InvalidOperationException($"{scope} 方向入口不是原生弹出单元格");
            string orderTitle = window.Main.FileVM.FilterBar.SortOrders
                .First(item => (SortOrder)item.Value == window.Main.FileVM.FilterBar.SortOrder).DisplayName;
            if (orderCell.MenuItem?.Title != orderTitle)
                throw new InvalidOperationException($"{scope} 方向胶囊标题不是当前选项：{orderCell.MenuItem?.Title}");
            if ((window.FilterRatingButton.Cell as NSPopUpButtonCell)?.MenuItem?.Title != string.Empty)
                throw new InvalidOperationException($"{scope} 星级胶囊不应依赖原生标题绘制条件");
            string ratingAccessibility = $"{window.Main.FileVM.FilterBar.RatingFilterSelectionText}，{window.Main.FileVM.FilterBar.FilteredCount}张";
            RequireFilterAccessibility(window.FilterSortButton, "排序方式", sortTitle, scope);
            RequireFilterAccessibility(window.FilterOrderButton, "排序方向", orderTitle, scope);
            RequireFilterAccessibility(window.FilterRatingButton, "星级筛选", ratingAccessibility, scope);
            geometry.Add($"{scope}\tfilter.segments\t({group.Frame.X:0.##},{group.Frame.Y:0.##},{group.Frame.Width:0.##},{group.Frame.Height:0.##})");
        }
        if (window.FilterCapsuleMode)
        {
            if (filterView is not NSGlassEffectView capsuleGlass)
                throw new InvalidOperationException($"{scope} 筛选控件未使用原生玻璃外框");
            RequireGlassTint(capsuleGlass, $"{scope} 单胶囊");
        }
        VerifyFilterMenuRealItems(window, scope);
        VerifyFilterEntryContent(window, row, frames, scope);
#if PHOTOVIEWER_DINO
        if (window.SimilarityToggle.Hidden)
            throw new InvalidOperationException($"{scope} 文件栏可见时相似开关被隐藏");
        var toggle = window.SimilarityToggleGlass;
        RequireGlassTint(toggle, $"{scope} 相似聚类开关");
        double expectedToggleWidth = row ? SimilarityToggleWidth(window) : FilmCardGeometry.Width(FilmCardTier.Large);
        double expectedToggleHeight = row ? WideFilterLayout.RowHeight : WideFilterLayout.ColumnHeight;
        if (Math.Abs((double)toggle.Frame.Width - expectedToggleWidth) > Exact || Math.Abs((double)toggle.Frame.Height - expectedToggleHeight) > Exact)
            throw new InvalidOperationException($"{scope} 相似聚类开关不是 {expectedToggleWidth}×{expectedToggleHeight}：{toggle.Frame}");
        if (Math.Abs((double)toggle.CornerRadius * 2 - expectedToggleHeight) > Exact)
            throw new InvalidOperationException($"{scope} 相似聚类开关圆角未随高度对半：{toggle.CornerRadius}");
        var toggleParent = row && !window.FilterCapsuleMode ? window.FilterGlassGroupContent : filePane;
        if (!ReferenceEquals(toggle.Superview, toggleParent))
            throw new InvalidOperationException($"{scope} 相似聚类开关未与筛选组并排/同层");
        var toggleFrame = row && !window.FilterCapsuleMode
            ? new CGRect(frames.Toggle.X - frames.Control.X, frames.Toggle.Y - frames.Control.Y, frames.Toggle.Width, frames.Toggle.Height)
            : new CGRect(content.X + frames.Toggle.X, content.Y + frames.Toggle.Y, frames.Toggle.Width, frames.Toggle.Height);
        RequireFrame(toggle.Frame, toggleFrame, $"{scope} 相似聚类开关");
        geometry.Add($"{scope}\tfilter.toggle\t({toggle.Frame.X:0.##},{toggle.Frame.Y:0.##},{toggle.Frame.Width:0.##},{toggle.Frame.Height:0.##})");
        if (row && window.FilterCapsuleMode && Math.Abs((double)toggle.Frame.Y - (content.Y + frames.Toggle.Y)) > Exact)
            throw new InvalidOperationException($"{scope} 行布局 toggle 未与筛选控件同轴：{toggle.Frame} / {content.Y + frames.Toggle.Y}");
        if (row && !window.FilterCapsuleMode && Math.Abs((double)toggle.Frame.Y) > Exact)
            throw new InvalidOperationException($"{scope} 行布局 toggle 未与筛选控件同轴：{toggle.Frame}");
        if (!row)
        {
            if (Math.Abs((double)filterView.Frame.Width - frames.Control.Width) > Exact
                || Math.Abs((double)filterView.Frame.X - (content.X + frames.Control.X)) > Exact)
                throw new InvalidOperationException($"{scope} 列布局筛选外框不是共享胶囊宽居中");
            if (Math.Abs((double)filterView.Frame.Y - DesignTokens.ShellFilterLeadingInset) > Exact)
                throw new InvalidOperationException($"{scope} 列布局筛选控件 y 不是 {DesignTokens.ShellFilterLeadingInset}");
            if (Math.Abs((double)toggle.Frame.Y - (content.Y + frames.Toggle.Y)) > Exact)
                throw new InvalidOperationException($"{scope} 列布局开关未在筛选组下方按组间距落位");
        }
#else
        if (filePane.Subviews.OfType<NSButton>().Any(button => !button.Hidden && button.Title == "相似聚类"))
            throw new InvalidOperationException($"{scope} 标准版残留相似开关");
#endif
        var union = window.FilterUnionFrame;
        double expectedUnionLeft = content.X + frames.Control.X;
#if PHOTOVIEWER_DINO
        double expectedUnionRight = window.FilterToggleVisible ? frames.Toggle.MaxX : frames.Control.MaxX;
#else
        double expectedUnionRight = frames.Control.MaxX;
#endif
        if (Math.Abs((double)union.X - expectedUnionLeft) > Exact || Math.Abs((double)union.Width - (expectedUnionRight - frames.Control.X)) > Exact)
            throw new InvalidOperationException($"{scope} 标题挖空联合范围未覆盖可见筛选组：{union}");
    }

    /// <summary>三枚独立胶囊各有清晰的读屏名称与当前值。</summary>
    private static void RequireFilterAccessibility(NSPopUpButton popup, string label, string value, string scope)
    {
        var view = (NSView)popup;
        if (view.AccessibilityLabel?.ToString() != label)
            throw new InvalidOperationException($"{scope} 筛选入口读屏名称错误：{view.AccessibilityLabel}");
        if (view.AccessibilityValue?.ToString() != value)
            throw new InvalidOperationException($"{scope}「{label}」读屏值错误：{view.AccessibilityValue}");
    }

    /// <summary>独立胶囊左右内缩区也必须命中内部弹出按钮，整枚胶囊任意点都可点开菜单。</summary>
    private static void VerifyFilterCapsuleHit(MacMainWindow window, NSView glass, NSView popup, string scope)
    {
        double height = (double)glass.Bounds.Height;
        foreach (double x in new[] { 1d, (double)glass.Bounds.Width - 1 })
        {
            var point = glass.ConvertPointToView(new CGPoint(x, height / 2), null);
            var hit = window.Window.ContentView!.HitTest(point);
            if (!ReferenceEquals(hit, popup))
                throw new InvalidOperationException($"{scope} 胶囊内缩区 x={x} 未命中弹出按钮：{hit?.GetType().Name ?? "null"}");
        }
    }

    /// <summary>单胶囊沿用原生弹出按钮：铺满玻璃、PullsDown、标题来自 MenuItem 并保持空串。</summary>
    private static void RequireCapsulePopup(NSPopUpButton popup, LayoutRect rect, string scope)
    {
        if (popup.Hidden) throw new InvalidOperationException($"{scope} 单胶囊入口被隐藏");
        if (!popup.PullsDown || popup.BorderShape != NSControlBorderShape.Capsule)
            throw new InvalidOperationException($"{scope} 单胶囊入口不是原生胶囊下拉");
        var cell = popup.Cell as NSPopUpButtonCell
            ?? throw new InvalidOperationException($"{scope} 单胶囊入口缺少原生弹出单元格");
        if (cell.UsesItemFromMenu || cell.MenuItem == null || cell.MenuItem.Title != string.Empty)
            throw new InvalidOperationException($"{scope} 单胶囊入口仍从菜单首项取标题");
        RequireFrame(popup.Frame, new CGRect(0, 0, rect.Width, rect.Height), $"{scope} 单胶囊入口");
    }

    /// <summary>独立胶囊的原生下拉：无边框大尺寸、PullsDown、标题来自 MenuItem，按钮在玻璃内左右微内缩。</summary>
    private static void RequireFilterPopup(NSPopUpButton popup, LayoutRect rect, string scope, string name)
    {
        if (popup.Hidden) throw new InvalidOperationException($"{scope} {name} 入口被隐藏");
        if (popup.Bordered || popup.BorderShape != NSControlBorderShape.Capsule || popup.ControlSize != NSControlSize.Large)
            throw new InvalidOperationException($"{scope} {name} 入口不是无边框大尺寸胶囊");
        if (!popup.PullsDown) throw new InvalidOperationException($"{scope} {name} 入口不是原生下拉");
        if (popup.Font == null || Math.Abs((double)popup.Font.PointSize - DesignTokens.DropdownFontSize) > Exact)
            throw new InvalidOperationException($"{scope} {name} 入口字体不是 {DesignTokens.DropdownFontSize}");
        var cell = popup.Cell as NSPopUpButtonCell
            ?? throw new InvalidOperationException($"{scope} {name} 入口缺少原生弹出单元格");
        if (cell.UsesItemFromMenu || cell.MenuItem == null)
            throw new InvalidOperationException($"{scope} {name} 入口仍从菜单首项取标题");
        float expectedX = (float)MacMainWindow.FilterPopupInsetX;
        float expectedWidth = (float)(rect.Width - MacMainWindow.FilterPopupInsetX - MacMainWindow.FilterPopupRightInset);
        RequireFrame(popup.Frame, new CGRect(expectedX, 0, expectedWidth, (float)rect.Height), $"{scope} {name} 入口");
    }

    /// <summary>筛选菜单从第一项起都是真实选项：无空占位项、无前导分隔线、无隐藏首项。</summary>
    private static void VerifyFilterMenuRealItems(MacMainWindow window, string scope)
    {
        foreach (var menu in new[] { window.SortFilterMenu, window.OrderFilterMenu, window.RatingFilterMenu, window.CapsuleFilterMenu })
        {
            if (menu.Items.Length == 0) throw new InvalidOperationException($"{scope} 筛选菜单「{menu.Title}」为空");
            if (menu.Items[0].IsSeparatorItem) throw new InvalidOperationException($"{scope} 筛选菜单「{menu.Title}」以分隔线开头");
            if (menu.Items.Any(item => !item.IsSeparatorItem && string.IsNullOrWhiteSpace(item.Title)))
                throw new InvalidOperationException($"{scope} 筛选菜单「{menu.Title}」仍有空占位项");
            if (menu.Items.Any(item => item.Hidden))
                throw new InvalidOperationException($"{scope} 筛选菜单「{menu.Title}」隐藏了首项占位");
        }
    }

    /// <summary>以当前筛选字号实测标题宽，复算自然紧凑的排序/方向胶囊宽。</summary>
    private static double FilterButtonWidth(IEnumerable<string> titles) => MacMainWindow.FilterButtonWidth(titles);

    /// <summary>星级胶囊按当前条件与张数复算自然宽。</summary>
    private static double RatingFilterWidth(MacMainWindow window)
    {
        var filter = window.Main.FileVM.FilterBar;
        return MacMainWindow.RatingFilterWidth(filter.RatingFilterLabel, filter.FilteredCount);
    }

    /// <summary>相似聚类按钮宽取共享开关宽度公式。</summary>
    private static double SimilarityToggleWidth(MacMainWindow window)
    {
#if PHOTOVIEWER_DINO
        var toggle = window.SimilarityToggle;
        return MacMainWindow.SimilarityToggleWidth(toggle.Title, (double)toggle.Font.PointSize);
#else
        return 0;
#endif
    }

    /// <summary>
    /// FILTER-04：顶栏独立胶囊与窄宽回退单行胶囊为条件左、张数右、箭头预留；左栏胶囊保持双行左对齐。
    /// </summary>
    private static void VerifyFilterEntryContent(MacMainWindow window, bool row, WideFilterFrames frames, string scope)
    {
        var filter = window.Main.FileVM.FilterBar;
        if (window.FilterRatingEntryText != filter.RatingFilterLabel)
            throw new InvalidOperationException($"{scope} 筛选条件文案不符：{window.FilterRatingEntryText}");
        string expectedCount = $"{filter.FilteredCount}张";
        if (window.FilteredCountText != expectedCount)
            throw new InvalidOperationException($"{scope} 筛选张数不符：{window.FilteredCountText}，预期 {expectedCount}");
        if (Math.Abs((double)window.FilterRatingLabel.Font.PointSize - DesignTokens.DropdownFontSize) > Exact
            || window.FilterRatingLabel.TextColor?.IsEqual(NSColor.Label) != true)
            throw new InvalidOperationException($"{scope} 筛选条件未使用 {DesignTokens.DropdownFontSize} 号系统主文字色");
        if (Math.Abs((double)window.FilterCountLabel.Font.PointSize - DesignTokens.FilterCountFontSize) > Exact
            || window.FilterCountLabel.TextColor?.IsEqual(NSColor.SecondaryLabel) != true)
            throw new InvalidOperationException($"{scope} 筛选张数未使用较小字号与系统次级色");
        var labelFrame = window.FilterRatingLabel.Frame;
        var countFrame = window.FilterCountLabel.Frame;
        if (row)
        {
            double width = window.FilterCapsuleMode ? frames.Control.Width : frames.Rating.Width;
            double height = WideLayoutHeight(row);
            double trailing = DesignTokens.DropdownChevronRightInset + DesignTokens.DropdownChevronSize + DesignTokens.FilterCapsuleChevronGap;
            if (window.FilterRatingLabel.Alignment != NSTextAlignment.Left || window.FilterCountLabel.Alignment != NSTextAlignment.Right)
                throw new InvalidOperationException($"{scope} 顶栏星级入口未左条件右张数");
            if (Math.Abs((double)labelFrame.X - DesignTokens.DropdownPaddingLeft) > Exact)
                throw new InvalidOperationException($"{scope} 顶栏条件未按可读左内边距落位：{labelFrame}");
            if (Math.Abs((double)(countFrame.X + countFrame.Width) - (width - trailing)) > Exact)
                throw new InvalidOperationException($"{scope} 顶栏张数未贴右且为箭头留白：{countFrame}, width={width}");
            if ((double)(labelFrame.X + labelFrame.Width) + DesignTokens.FilterCountSpacing > (double)countFrame.X + Exact)
                throw new InvalidOperationException($"{scope} 顶栏条件与张数间距不足：label={labelFrame}, count={countFrame}");
            if (Math.Abs(((double)labelFrame.Y + (double)labelFrame.Height / 2) - ((double)countFrame.Y + (double)countFrame.Height / 2)) > .5)
                throw new InvalidOperationException($"{scope} 顶栏条件与张数未垂直居中：label={labelFrame}, count={countFrame}");
            return;
        }
        var capsuleFrame = new LayoutRect(0, 0, frames.Control.Width, frames.Control.Height);
        double leading = DesignTokens.DropdownPaddingLeft;
        double capsuleTrailing = DesignTokens.DropdownChevronRightInset + DesignTokens.DropdownChevronSize + DesignTokens.FilterCapsuleChevronGap;
        double contentRight = capsuleFrame.MaxX - capsuleTrailing;
        if (window.FilterRatingLabel.Alignment != NSTextAlignment.Left
            || window.FilterCountLabel.Alignment != NSTextAlignment.Left)
            throw new InvalidOperationException($"{scope} 单胶囊双行未统一左对齐");
        if (Math.Abs((double)labelFrame.X - (capsuleFrame.X + leading)) > Exact
            || Math.Abs((double)countFrame.X - (capsuleFrame.X + leading)) > Exact)
            throw new InvalidOperationException($"{scope} 单胶囊双行未按 {leading} 左内边距对齐：label={labelFrame}, count={countFrame}");
        if ((double)(labelFrame.X + labelFrame.Width) > contentRight + Exact
            || (double)(countFrame.X + countFrame.Width) > contentRight + Exact)
            throw new InvalidOperationException($"{scope} 单胶囊双行越过右侧箭头预留区 {capsuleTrailing}：label={labelFrame}, count={countFrame}");
        // FILTER-04：4 字星级快捷文案（如「一星以上」）在 90×44 单胶囊 52pt 槽宽内不得因单元格内边距触发截断。
        if (window.FilterRatingLabel.Cell is { } ratingCell
            && MacMainWindow.FilterTextWidth(Strings.Filter.RatingGte1, DesignTokens.DropdownFontSize) > (double)labelFrame.Width + Exact
            || window.FilterRatingLabel.Cell is not MacFlushTextFieldCell)
            throw new InvalidOperationException($"{scope} 单胶囊条件标签未使用零内边距单元格或 4 字宽度超槽：frame={labelFrame}");
        bool flipped = window.FilterCapsuleButton.IsFlipped;
        bool labelAbove = flipped ? labelFrame.Y < countFrame.Y : labelFrame.Y > countFrame.Y;
        if (!labelAbove)
            throw new InvalidOperationException($"{scope} 单胶囊双行未按条件在上、张数在下堆叠：label={labelFrame}, count={countFrame}");
        double gap = flipped
            ? (double)countFrame.Y - ((double)labelFrame.Y + (double)labelFrame.Height)
            : (double)labelFrame.Y - ((double)countFrame.Y + (double)countFrame.Height);
        if (Math.Abs(gap - DesignTokens.FilterCapsuleLineGap) > .5)
            throw new InvalidOperationException($"{scope} 单胶囊两行间距不是 {DesignTokens.FilterCapsuleLineGap}：{gap}");
        double above = flipped
            ? (double)labelFrame.Y - capsuleFrame.Y
            : capsuleFrame.MaxY - ((double)labelFrame.Y + (double)labelFrame.Height);
        double below = flipped
            ? capsuleFrame.MaxY - ((double)countFrame.Y + (double)countFrame.Height)
            : (double)countFrame.Y - capsuleFrame.Y;
        if (Math.Abs(above - below) > .5)
            throw new InvalidOperationException($"{scope} 单胶囊双行未在胶囊内垂直居中：上={above}, 下={below}");
    }

    /// <summary>按布局方向取控件高。</summary>
    private static double WideLayoutHeight(bool row) => row ? WideFilterLayout.RowHeight : WideFilterLayout.ColumnHeight;

    /// <summary>核对文件栏/工具区材质出现条件与唯一外边界。</summary>
    private static void VerifyMaterialCondition(MacMainWindow window, bool row, string scope, ShellPaneFrames panes, List<string> observations)
    {
        if (window.FileBarBackground is not MacMainWindow.MacBarMaterial fileMaterial
            || fileMaterial.Hidden && window.Main.IsThumbnailViewVisible)
            throw new InvalidOperationException($"{scope} 文件栏未使用可见的系统栏位材质宿主");
        bool showsTool = window.Main.IsAnalysisViewVisible || window.Main.IsControlViewVisible;
        if (window.ToolBackground is not MacMainWindow.MacBarMaterial toolMaterial)
            throw new InvalidOperationException($"{scope} 工具区缺少系统栏位材质宿主");
        if ((window.ToolBackground.Hidden == showsTool))
            throw new InvalidOperationException($"{scope} 工具区材质出现条件错误：shows={showsTool}, hidden={window.ToolBackground.Hidden}");
        VerifyBarMaterial(fileMaterial, $"{scope} 文件栏");
        if (showsTool)
        {
            VerifyBarMaterial(toolMaterial, $"{scope} 工具区");
            RequireFrame(window.ToolBackground.Frame, ToRect(panes.ControlBackground), $"{scope} 工具区材质宿主未铺满共同区域");
            if (window.ToolDivider.Hidden) throw new InvalidOperationException($"{scope} 工具区缺少朝主图外边界");
            var divider = window.ToolDivider.Frame;
            if (row ? Math.Abs((double)divider.Y - (double)panes.ControlBackground.Y) > .5 || Math.Abs((double)divider.Height - MainScreenLayout.Divider) > .5
                : Math.Abs((double)divider.X - (double)panes.ControlBackground.X) > .5 || Math.Abs((double)divider.Width - MainScreenLayout.Divider) > .5)
                throw new InvalidOperationException($"{scope} 工具区外边界未落在朝主图一侧：{divider}");
        }
        else if (!window.ToolDivider.Hidden)
            throw new InvalidOperationException($"{scope} 工具区收起后分隔线仍可见");
        observations.Add($"{scope}: 文件栏材质=背景滤镜链(模糊+饱和度+深灰叠色,图层透明), 工具区材质出现={showsTool}");
    }

    /// <summary>SHELL-12：公开背景滤镜链模糊栏位下面的窗口内容并完成饱和度与深灰叠色，图层自身保持透明。</summary>
    private static void VerifyBarMaterial(MacMainWindow.MacBarMaterial material, string context)
    {
        using var key = new Foundation.NSString("backgroundFilters");
        using var radiusKey = new Foundation.NSString("inputRadius");
        string[] names = ["CICrop", "CIAffineClamp", "CIGaussianBlur", "CILinearToSRGBToneCurve", "CIColorMatrix", "CISRGBToneCurveToLinear"];
        if (material.ValueForKey(key) is not Foundation.NSArray filters)
            throw new InvalidOperationException($"{context}栏位缺少背景滤镜链");
        if (filters.Count != (nuint)names.Length)
            throw new InvalidOperationException($"{context}栏位缺少完整的六滤镜背景链");
        for (int index = 0; index < names.Length; index++)
            if (filters.GetItem<CoreImage.CIFilter>((nuint)index) is not { } filter
                || !string.Equals(filter.Name, names[index], StringComparison.Ordinal))
                throw new InvalidOperationException($"{context}栏位背景滤镜 {index} 不是 {names[index]}");
        if (filters.GetItem<CoreImage.CIFilter>(2) is not { } blur
            || blur.ValueForKey(radiusKey) is not Foundation.NSNumber radius
            || Math.Abs(radius.DoubleValue - DesignTokens.ShellBarBlurRadius) > .01
            || material.Layer?.MasksToBounds != true)
            throw new InvalidOperationException($"{context}栏位缺少受边界约束的背景模糊");
        if ((double)(material.Layer?.BackgroundColor?.Alpha ?? 1) > .01)
            throw new InvalidOperationException($"{context}图层自身应为透明：{material.Layer?.BackgroundColor}");
    }

    /// <summary>TOOLBAR-10：macOS 主屏玻璃常态底材染白色，不透明度取共享令牌。</summary>
    private static void RequireGlassTint(NSGlassEffectView glass, string context)
    {
        var expected = MacDesignColors.Argb(DesignTokens.ColorToolbarButtonTintMac, DesignTokens.ShellGlassButtonTintOpacityMac)
            .UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        var actual = glass.TintColor?.UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        if (expected == null || actual == null || actual.Length < 4 || expected.Length < 4)
            throw new InvalidOperationException($"{context}玻璃染色无法换算到 sRGB");
        for (int channel = 0; channel < 4; channel++)
            if (Math.Abs((double)actual[channel] - (double)expected[channel]) > .004)
                throw new InvalidOperationException($"{context}玻璃染色不符：{glass.TintColor}");
    }

    /// <summary>
    /// TOOLBAR-05：EXIF 块横排只叠栏底之上的浅白半透层（圆角取 toolbar.exif.cornerRadius、无边框、不叠加模糊），
    /// 竖排取透明无衬底变体（圆角 0、无边框）。
    /// </summary>
    private static void RequireExifChrome(MacControlBar.ExifBlockView exif, bool bare, string context)
    {
        var layer = exif.Layer ?? throw new InvalidOperationException($"{context}缺少图层");
        if (layer.BorderWidth != 0)
            throw new InvalidOperationException($"{context}不应带边框：{layer.BorderWidth}");
        if (exif.Subviews.OfType<NSVisualEffectView>().Any())
            throw new InvalidOperationException($"{context}不应再叠加模糊视图");
        if (bare)
        {
            if ((double)layer.CornerRadius != 0 || (double)(layer.BackgroundColor?.Alpha ?? 1) > .01)
                throw new InvalidOperationException(
                    $"{context}竖排无衬底应为透明直角：r={layer.CornerRadius}, bg={layer.BackgroundColor}");
            return;
        }
        if (Math.Abs((double)layer.CornerRadius - ExifBlockGeometry.CornerRadius) > Exact)
            throw new InvalidOperationException(
                $"{context}圆角 {layer.CornerRadius} ≠ {ExifBlockGeometry.CornerRadius:0.#}");
        var expected = MacDesignColors.Argb(DesignTokens.ColorToolbarExifOverlay)
            .UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        var actual = layer.BackgroundColor?.Components;
        if (expected == null || actual == null || actual.Length != expected.Length
            || actual.Zip(expected).Any(pair => Math.Abs((double)(pair.First - pair.Second)) > .004))
            throw new InvalidOperationException($"{context}叠色不符：{layer.BackgroundColor}");
    }

    /// <summary>
    /// SHELL-02：标题栏跨度、毛玻璃背景与标题文字。默认覆盖层高 shell.titlebar.height 且贴合窗口顶边；
    /// 行布局宽度足够时挖空新筛选组联合范围，窄宽度改为占布局高度的常驻通栏；列布局为通栏悬停覆盖层。
    /// </summary>
    private static void VerifyTitlebar(MacMainWindow window, bool row, string scope,
        ShellPaneFrames panes, List<string> geometry)
    {
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        double width = (double)root.Bounds.Width, height = DesignTokens.ShellTitlebarHeight;
        bool persistent = window.IsTitlebarPersistent;
        var zones = window.DragZones;
        if (zones.Count != 2) throw new InvalidOperationException($"{scope} 拖动区数量为 {zones.Count}，预期 2");
        var material = window.TitlebarMaterialView;
        var label = window.TitlebarLabel;
        var union = window.FilterUnionFrame;
        foreach (var zone in zones)
        {
            if (Math.Abs((double)zone.Frame.Y) > Exact || Math.Abs((double)zone.Frame.Height - height) > Exact)
                throw new InvalidOperationException($"{scope} 拖动区未贴合窗口顶边且高 {height} 点：{zone.Frame}");
            Record(geometry, scope, ReferenceEquals(zone, zones[0]) ? "titlebar.dragLeft" : "titlebar.dragRight", zone.Frame);
        }
        if (Math.Abs((double)zones[0].Frame.X) > Exact) throw new InvalidOperationException($"{scope} 左侧拖动区未从窗口左缘起：{zones[0].Frame}");
        if (Math.Abs((double)zones[1].Frame.X + (double)zones[1].Frame.Width - width) > Exact)
            throw new InvalidOperationException($"{scope} 右侧拖动区未止于窗口右缘：{zones[1].Frame}");
        if (persistent)
        {
            if (Math.Abs((double)zones[0].Frame.Width - width) > Exact || Math.Abs((double)zones[1].Frame.Width) > Exact)
                throw new InvalidOperationException($"{scope} 窄宽度常驻栏未提供完整通栏拖动区：{zones[0].Frame}/{zones[1].Frame}");
        }
        else if (row && window.Main.IsThumbnailViewVisible)
        {
            if (Math.Abs((double)zones[0].Frame.Width - union.X) > Exact)
                throw new InvalidOperationException($"{scope} 左侧拖动区未止于新筛选组左缘：{zones[0].Frame}/{union}");
            if (Math.Abs((double)zones[1].Frame.X - (double)union.X - (double)union.Width) > Exact)
                throw new InvalidOperationException($"{scope} 右侧拖动区未从新筛选组右缘起：{zones[1].Frame}/{union}");
        }
        RequireFrame(material.Frame, new CGRect(0, 0, width, height), $"{scope} 标题栏毛玻璃层未铺满窗口宽 {width}×{height}");
        Record(geometry, scope, "titlebar.material", material.Frame);
        Record(geometry, scope, "titlebar.title", label.Frame);

        int materialIndex = Array.IndexOf(root.Subviews, material);
        int leftIndex = Array.IndexOf(root.Subviews, zones[0]);
        int rightIndex = Array.IndexOf(root.Subviews, zones[1]);
        int labelIndex = Array.IndexOf(root.Subviews, label);
        int photoIndex = Array.IndexOf(root.Subviews, window.Photo.Superview);
        if (photoIndex >= materialIndex || materialIndex >= leftIndex || leftIndex >= rightIndex || rightIndex >= labelIndex)
            throw new InvalidOperationException($"{scope} 标题栏层序不是 内容 < 毛玻璃 < 拖动区 < 标题文字：{photoIndex}/{materialIndex}/{leftIndex}/{rightIndex}/{labelIndex}");

        var zoom = window.Window.StandardWindowButton(NSWindowButton.ZoomButton)
            ?? throw new InvalidOperationException($"{scope} 窗口缺少缩放按钮，无法核对标题文字让位");
        var zoomFrame = root.ConvertRectFromView(zoom.ConvertRectToView(zoom.Bounds, null), null);
        double zoomRight = (double)zoomFrame.X + (double)zoomFrame.Width;
        double expectedLeft = zoomRight + DesignTokens.ShellTitlebarTitleLeftInset;
        if ((double)label.Frame.X < expectedLeft - Exact)
            throw new InvalidOperationException(
                $"{scope} 标题文字压住了交通灯或未留 {DesignTokens.ShellTitlebarTitleLeftInset} 点间距：{label.Frame} / 交通灯 {zoomFrame}");
        double labelCentre = (double)label.Frame.Y + (double)label.Frame.Height / 2;
        double zoomCentre = (double)zoomFrame.Y + (double)zoomFrame.Height / 2;
        if (Math.Abs(labelCentre - zoomCentre) > .5)
            throw new InvalidOperationException($"{scope} 标题文字中线未对齐交通灯中线：{labelCentre} / {zoomCentre}");
        double groupLeft = union.X;
        if (persistent)
        {
            if (zoomRight <= groupLeft)
                throw new InvalidOperationException($"{scope} 常驻标题栏触发条件不成立：交通灯 {zoomRight} 未与新筛选组 {groupLeft} 相交");
            if (Math.Abs((double)panes.FileContent.Y - height) > Exact)
                throw new InvalidOperationException($"{scope} 文件栏内容未下移到常驻标题栏下方：{panes.FileContent}");
        }
        else if (row && window.Main.IsThumbnailViewVisible && (double)label.Frame.Width >= MacMainWindow.TitlebarTitleMinWidth
            && (double)label.Frame.X + (double)label.Frame.Width > groupLeft - DesignTokens.ShellTitlebarTitleLeftInset + Exact)
        {
            throw new InvalidOperationException($"{scope} 行布局标题文字压住了筛选控件：{label.Frame} / 筛选组左缘 {groupLeft}");
        }

        window.ShowTitlebarForTesting(true);
        try
        {
            bool backdrop = !row || persistent;
            if (material.Hidden != !backdrop)
                throw new InvalidOperationException($"{scope} 毛玻璃背景显隐与跨度不符（{(backdrop ? "应有" : "应无")}背景）：{material.Hidden}");
            foreach (var zone in zones)
                if (zone.Hidden) throw new InvalidOperationException($"{scope} 悬停热区后拖动区仍收起");
            if (material.HitTest(new CGPoint(material.Bounds.Width / 2, material.Bounds.Height / 2)) != null)
                throw new InvalidOperationException($"{scope} 标题栏毛玻璃背景拦截了命中");
            if (label.HitTest(new CGPoint(label.Bounds.Width / 2, label.Bounds.Height / 2)) != null)
                throw new InvalidOperationException($"{scope} 标题文字拦截了命中，点击落不到拖动区");
            if (!label.Hidden && label.StringValue != window.Window.Title)
                throw new InvalidOperationException($"{scope} 标题文字与系统窗口标题不一致：{label.StringValue} / {window.Window.Title}");
            bool fits = (double)label.Frame.Width >= MacMainWindow.TitlebarTitleMinWidth;
            if (label.Hidden == fits)
                throw new InvalidOperationException($"{scope} 标题文字显隐未按可用宽度 {label.Frame.Width:0.##} 判定：Hidden={label.Hidden}");
        }
        finally { window.ShowTitlebarForTesting(false); }
        if (persistent)
        {
            if (material.Hidden || zones.Any(zone => zone.Hidden))
                throw new InvalidOperationException($"{scope} 热区退出后窄宽度常驻栏被收起");
        }
        else if (!material.Hidden || !label.Hidden || zones.Any(zone => !zone.Hidden))
        {
            throw new InvalidOperationException($"{scope} 收起标题栏后仍有可见的覆盖层");
        }
    }

    /// <summary>核对胶片栏大档固定、首卡内容留白、文档长度与卡片内部结构，并输出前两张卡片实际几何。</summary>
    private static async Task VerifyFilmstripAsync(MacMainWindow window, bool row, string scope, NSView filePane,
        ShellPaneFrames panes, List<string> geometry)
    {
        double cardWidth = DesignTokens.FilmCardWidth, cardHeight = DesignTokens.FilmCardHeight;
        double thumbInset = DesignTokens.FilmCardThumbInset, thumbSize = DesignTokens.FilmThumbSize;
        double filmBand = cardHeight + DesignTokens.FilmListPadTop + DesignTokens.FilmListPadBottom;
        if (FilmCardGeometry.Width(FilmCardTier.Large) != cardWidth || FilmCardGeometry.Height(FilmCardTier.Large) != cardHeight
            || FilmCardGeometry.BandThickness(FilmCardTier.Large, true) != filmBand
            || FilmCardGeometry.Spacing(FilmCardTier.Large) != DesignTokens.FilmCardSpacing
            || FilmCardGeometry.ThumbInset(FilmCardTier.Large) != thumbInset || FilmCardGeometry.ThumbSize(FilmCardTier.Large) != thumbSize
            || FilmCardGeometry.MainLead(FilmCardTier.Large, true) != DesignTokens.FilmListPadLeft
            || FilmCardGeometry.MainLead(FilmCardTier.Large, false) != DesignTokens.FilmListPadTop
            || FilmCardGeometry.MainTrail(FilmCardTier.Large, false) != DesignTokens.FilmListPadBottom)
            throw new InvalidOperationException($"{scope} 胶片大档尺寸、缩略图内缩与两向内边距未取共享令牌");
        var scroll = window.FilmstripScroll;
        var layout = window.Filmstrip.CollectionViewLayout as MacFilmstripLayout ?? throw new InvalidOperationException($"{scope} 胶片栏布局类型改变");
        if (layout.Horizontal != row) throw new InvalidOperationException($"{scope} 胶片栏方向未跟随布局");
        if (layout.Tier != FilmCardTier.Large) throw new InvalidOperationException($"{scope} 宽形态胶片栏降为小档");
        var content = panes.FileContent;
        double filterMain = window.FilterLayout.MainLength;
        double similarityColumn = 0;
#if PHOTOVIEWER_DINO
        bool similarityOpen = window.Main.IsThumbnailViewVisible && window.Main.FileVM.FilterBar.IsSimilarityPanelOpen;
        if (similarityOpen)
        {
            var panel = window.Main.FileVM.SimilarityPanel;
            double dock = panel.HasItems && panel.ShowActionArea ? window.Similarity.DockMeasureWidth() : 0;
            similarityColumn = row
                ? SimilarityPanelGeometry.RowWidth(panel.HasItems, panel.SimilarItems.Count, (double)filePane.Frame.Width, dock)
                : 0;
        }
#endif
        var expectedScroll = row
            ? new CGRect(content.X, content.Y + filterMain, Math.Max(1, content.Width - similarityColumn), Math.Max(1, content.Height - filterMain))
            : new CGRect(content.X, 0, content.Width, filePane.Frame.Height);
        RequireFrame(scroll.Frame, expectedScroll, $"{scope} 胶片栏裁剪区");
        double edge = row ? 0 : Math.Max(0, filterMain - FilmCardGeometry.MainLead(FilmCardTier.Large, false));
        if (Math.Abs(layout.EdgePadding - edge) > Exact)
            throw new InvalidOperationException($"{scope} 列布局首卡内容留白 {layout.EdgePadding} 未等于筛选带 {edge}");
        scroll.ContentView.ScrollToPoint(CGPoint.Empty);
        scroll.ReflectScrolledClipView(scroll.ContentView);
        await Task.Delay(150);
        window.Filmstrip.LayoutSubtreeIfNeeded();
        var document = layout.CollectionViewContentSize;
        var clip = scroll.ContentView.Bounds;
        Record(geometry, scope, "filmstripClip", clip);
        Record(geometry, scope, "filmstripDocument", new CGRect(CGPoint.Empty, document));
        Record(geometry, scope, "filmstripScroll", scroll.Frame);
        int count = window.Main.FileVM.ThumbnailList.FilteredFiles.Count;
        double step = FilmCardGeometry.Step(FilmCardTier.Large, row);
        double leading = FilmCardGeometry.MainLead(FilmCardTier.Large, row);
        double trailing = FilmCardGeometry.MainTrail(FilmCardTier.Large, row);
        double contentLength = count == 0 ? 0 : count * step - FilmCardGeometry.Spacing(FilmCardTier.Large) + leading + trailing;
        double documentMain = row ? (double)document.Width : (double)document.Height;
        double viewportMain = row ? (double)clip.Width : (double)clip.Height;
        if (Math.Abs(documentMain - Math.Max(viewportMain, contentLength + edge)) > .5)
            throw new InvalidOperationException($"{scope} 胶片栏文档主轴长度错误：{documentMain}");
        var firstPath = NSIndexPath.FromItemSection(0, 0);
        var secondPath = NSIndexPath.FromItemSection(1, 0);
        var firstCard = layout.GetLayoutAttributesForItem(firstPath)?.Frame ?? throw new InvalidOperationException($"{scope} 首卡几何缺失");
        var secondCard = layout.GetLayoutAttributesForItem(secondPath)?.Frame ?? throw new InvalidOperationException($"{scope} 第二卡几何缺失");
        var item = FilmCardGeometry.ItemFrame(FilmCardTier.Large, row, 0, count, (double)document.Width);
        var expectedFirst = row
            ? new CGRect(item.X + edge, item.Y, item.Width, item.Height)
            : new CGRect(item.X, item.Y + edge, item.Width, item.Height);
        RequireFrame(firstCard, expectedFirst, $"{scope} 首卡位置与卡片尺寸");
        double cardStep = row ? (double)(secondCard.X - firstCard.X) : (double)(secondCard.Y - firstCard.Y);
        if (Math.Abs(cardStep - step) > Exact) throw new InvalidOperationException($"{scope} 胶片栏步长错误：{cardStep} != {step}");
        if (row ? Math.Abs((double)(secondCard.Y - firstCard.Y)) > Exact : Math.Abs((double)(secondCard.X - firstCard.X)) > Exact)
            throw new InvalidOperationException($"{scope} 胶片栏出现换行或换列：{firstCard} / {secondCard}");
        double crossTail = row ? (double)scroll.Frame.Height - ((double)firstCard.Y + (double)firstCard.Height)
            : (double)scroll.Frame.Width - ((double)firstCard.X + (double)firstCard.Width);
        if (Math.Abs(crossTail - FilmCardGeometry.CrossTrail(FilmCardTier.Large, row)) > Exact)
            throw new InvalidOperationException($"{scope} 胶片栏交叉轴内边距不是 {FilmCardGeometry.CrossTrail(FilmCardTier.Large, row)} 点：{crossTail}");
        if (count > 0 && contentLength + edge > (double)viewportMain + .5)
        {
            var lastPath = NSIndexPath.FromItemSection(count - 1, 0);
            var lastCard = layout.GetLayoutAttributesForItem(lastPath)?.Frame ?? throw new InvalidOperationException($"{scope} 末卡几何缺失");
            double tail = documentMain - (row ? (double)lastCard.X + (double)lastCard.Width : (double)lastCard.Y + (double)lastCard.Height);
            if (Math.Abs(tail - trailing) > .5) throw new InvalidOperationException($"{scope} 胶片栏末端内边距错误：{tail} != {trailing}");
        }
        if (count < 2) return;
        foreach (int index in new[] { 0, 1 })
        {
            var path = NSIndexPath.FromItemSection(index, 0);
            var expected = layout.GetLayoutAttributesForItem(path)?.Frame ?? throw new InvalidOperationException($"{scope} 第 {index} 卡几何缺失");
            if (window.Filmstrip.GetItem(path) is not MacThumbnailItem card) throw new InvalidOperationException($"{scope} 第 {index} 卡视图缺失");
            if (!ReferenceEquals(card.BoundFile, window.Main.FileVM.ThumbnailList.FilteredFiles[index]))
                throw new InvalidOperationException($"{scope} 第 {index} 卡绑定身份与业务顺序不同");
            RequireFrame(card.View.Frame, expected, $"{scope} 第 {index} 卡视图未落在布局位置", .5);
            if (card.View.IsHiddenOrHasHiddenAncestor)
                throw new InvalidOperationException($"{scope} 第 {index} 卡视图被隐藏或其祖先被隐藏");
            VerifyCard(card, index, scope, geometry);
            if (index == 1 && card.BoundFile is { } target
                && card.View.Subviews.OfType<MacThumbnailItem.ShakeBadgeView>().FirstOrDefault() is { } shakeBadge)
            {
                bool? prevShake = target.IsShake;
                string? prevLabel = target.ShakeLabel;
                var prevCurrent = window.Main.CurrentFile;
                try
                {
                    target.IsShake = true;
                    target.ShakeLabel = Strings.Tools.DiagVerdictRotation;
                    window.ShowShakeInfo(target, shakeBadge);
                    if (!window.ShakePopover.IsOpen)
                        throw new InvalidOperationException($"{scope} 抖动判定浮层未能展开");
                    if (!ReferenceEquals(window.Main.CurrentFile, prevCurrent))
                        throw new InvalidOperationException($"{scope} 点击抖动图标不应切换主图");
                    window.ShowShakeInfo(target, shakeBadge);
                    if (window.ShakePopover.IsOpen)
                        throw new InvalidOperationException($"{scope} 再次点击抖动图标未能收起浮层");
                }
                finally
                {
                    window.ShakePopover.Close();
                    target.IsShake = prevShake;
                    target.ShakeLabel = prevLabel;
                }
            }
        }
    }

    /// <summary>核对单张卡片单层底板、选中底色、缩略图、文字、抖动徽标与星级几何，并写入几何报告。</summary>
    private static void VerifyCard(MacThumbnailItem card, int index, string scope, List<string> geometry)
    {
        var surface = card.View;
        Record(geometry, scope, $"card{index}.root", card.View.Frame);
        double cardWidth = FilmCardGeometry.Width(FilmCardTier.Large);
        double cardHeight = FilmCardGeometry.Height(FilmCardTier.Large);
        if (Math.Abs((double)surface.Frame.Width - cardWidth) > Exact || Math.Abs((double)surface.Frame.Height - cardHeight) > Exact)
            throw new InvalidOperationException($"{scope} 第 {index} 卡单层底板不是 {cardWidth}×{cardHeight}：{surface.Frame}");
        var layer = surface.Layer ?? throw new InvalidOperationException($"{scope} 第 {index} 卡缺少图层");
        if (layer.BorderWidth != 0)
            throw new InvalidOperationException($"{scope} 第 {index} 卡不应带描边：{layer.BorderWidth}");
        if (Math.Abs((double)layer.CornerRadius - DesignTokens.FilmCardCornerRadius) > Exact)
            throw new InvalidOperationException($"{scope} 第 {index} 卡底板圆角 {layer.CornerRadius} ≠ {DesignTokens.FilmCardCornerRadius}");
        bool selected = card.BoundFile?.IsCurrent == true;
        if (card.IsHighlighted != selected)
            throw new InvalidOperationException($"{scope} 第 {index} 卡高亮状态与当前照片不符：{card.IsHighlighted}/{selected}");
        RequireLayerBackground(surface, selected
            ? DesignTokens.ColorFilmCardSelectedBackground
            : DesignTokens.ColorFilmCardBackground, $"{scope} 第 {index} 卡底色");
        double thumbInset = DesignTokens.FilmCardThumbInset;
        double thumbSize = DesignTokens.FilmThumbSize;
        var image = surface.Subviews.OfType<NSImageView>().Single(view => Math.Abs((double)view.Frame.Width - thumbSize) < Exact);
        Record(geometry, scope, $"card{index}.image", image.Frame);
        RequireFrame(image.Frame, new CGRect(thumbInset, thumbInset, thumbSize, thumbSize),
            $"{scope} 第 {index} 卡图片不是共享缩略图尺寸");
        RequireLayerBackground(image, selected
            ? DesignTokens.ColorFilmThumbnailSelectedWell
            : DesignTokens.ColorFilmThumbnailWell, $"{scope} 第 {index} 卡缩略图槽底色");
        var texts = surface.Subviews.OfType<NSTextField>().ToArray();
        var name = texts.Single(field => Math.Abs((double)field.Frame.Y - DesignTokens.FilmCardNameY) < Exact);
        var date = texts.Single(field => Math.Abs((double)field.Frame.Y - DesignTokens.FilmCardSecondLineY) < Exact);
        double badgeSize = DesignTokens.FilmCardBadgeSize;
        double badgeInset = DesignTokens.FilmCardBadgeInset;
        double shakeX = thumbInset + thumbSize - badgeSize - badgeInset;
        double shakeY = thumbInset + badgeInset;
        var shake = surface.Subviews.OfType<NSView>().Single(view => view is not NSTextField
            && Math.Abs((double)view.Frame.X - shakeX) < Exact && Math.Abs((double)view.Frame.Y - shakeY) < Exact
            && Math.Abs((double)view.Frame.Width - badgeSize) < Exact && Math.Abs((double)view.Frame.Height - badgeSize) < Exact);
        Record(geometry, scope, $"card{index}.name", name.Frame);
        Record(geometry, scope, $"card{index}.date", date.Frame);
        Record(geometry, scope, $"card{index}.shake", shake.Frame);
        RequireFrame(name.Frame, new CGRect(thumbInset, DesignTokens.FilmCardNameY,
            DesignTokens.FilmCardNameWidth, DesignTokens.FilmCardNameHeight), $"{scope} 第 {index} 卡文件名");
        RequireFrame(date.Frame, new CGRect(thumbInset, DesignTokens.FilmCardSecondLineY,
            DesignTokens.FilmCardSecondLineWidth, DesignTokens.FilmCardSecondLineHeight), $"{scope} 第 {index} 卡日期");
        RequireFrame(shake.Frame, new CGRect(shakeX, shakeY, badgeSize, badgeSize), $"{scope} 第 {index} 卡抖动徽标");
        uint textColor = selected ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorFilmCardName;
        uint dateColor = selected ? DesignTokens.ColorFilmCardSelectedSecondLineText : DesignTokens.ColorFilmCardSecondLineText;
        RequireTextColor(name, textColor, $"{scope} 第 {index} 卡文件名颜色");
        RequireTextColor(date, dateColor, $"{scope} 第 {index} 卡第二行颜色");
        if (shake is not MacThumbnailItem.ShakeBadgeView shakeBadge)
            throw new InvalidOperationException($"{scope} 第 {index} 卡抖动徽标类型不符：{shake.GetType().Name}");
        var iconFrame = shakeBadge.IconView.Frame;
        double iconCenterX = (double)iconFrame.X + (double)iconFrame.Width / 2;
        double iconCenterY = (double)iconFrame.Y + (double)iconFrame.Height / 2;
        if (Math.Abs(iconCenterX - (double)shake.Bounds.Width / 2) > Exact
            || Math.Abs(iconCenterY - (double)shake.Bounds.Height / 2) > Exact)
            throw new InvalidOperationException($"{scope} 第 {index} 卡抖动图标未居中：{iconFrame} / {shake.Bounds}");
        RequireLayerBackground(shake, DesignTokens.ColorFilmCardSmallBadgeBackground, $"{scope} 第 {index} 卡抖动徽标底色");
        var stars = surface.Subviews.OfType<NSButton>().ToArray();
        if (stars.Length != RatingControlGeometry.SlotCount)
            throw new InvalidOperationException(
                $"{scope} 第 {index} 卡星级数量为 {stars.Length}，预期 {RatingControlGeometry.SlotCount}");
        bool conflict = card.BoundFile?.HasRatingConflict == true;
        int fileRating = card.BoundFile?.Rating ?? 0;
        double starSize = DesignTokens.FilmCardStarSize;
        double starX = (cardWidth - stars.Length * starSize) / 2;
        for (int rating = 0; rating < stars.Length; rating++)
        {
            Record(geometry, scope, $"card{index}.star{rating}", stars[rating].Frame);
            RequireFrame(stars[rating].Frame,
                new CGRect(starX + rating * starSize, DesignTokens.FilmCardStarY, starSize, starSize),
                $"{scope} 第 {index} 卡星级 {rating}");
            if (stars[rating].Hidden) throw new InvalidOperationException($"{scope} 第 {index} 卡星级未随 ShowRating 展示");
            uint expectedTint = rating == 0
                ? conflict
                    ? DesignTokens.ColorStarConflict
                    : selected ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarClear
                : rating <= fileRating
                    ? DesignTokens.ColorStarOn
                    : selected ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarOff;
            RequireColor(stars[rating].ContentTintColor, expectedTint, $"{scope} 第 {index} 卡星级 {rating} 颜色");
            bool expectShadow = selected && (rating == 0 ? conflict : rating <= fileRating);
            if ((stars[rating].Shadow != null) != expectShadow)
                throw new InvalidOperationException($"{scope} 第 {index} 卡星级 {rating} 投影状态不符：期望 {expectShadow}");
            if (expectShadow)
            {
                var shadow = stars[rating].Shadow!;
                RequireColor(shadow.ShadowColor, DesignTokens.ColorFilmCardSelectedStarShadow,
                    $"{scope} 第 {index} 卡星级 {rating} 投影颜色");
                if (Math.Abs((double)shadow.ShadowBlurRadius - DesignTokens.FilmCardStarShadowBlur) > Exact
                    || Math.Abs((double)shadow.ShadowOffset.Height - DesignTokens.FilmCardStarShadowOffsetY) > Exact)
                    throw new InvalidOperationException(
                        $"{scope} 第 {index} 卡星级 {rating} 投影几何不符：blur={shadow.ShadowBlurRadius}, offset={shadow.ShadowOffset}");
            }
        }
    }

    /// <summary>核对视图图层底色与设计令牌一致（sRGB 分量逐通道比较）。</summary>
    private static void RequireLayerBackground(NSView view, uint argb, string context)
    {
        var expected = MacDesignColors.Argb(argb).UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        var actual = view.Layer?.BackgroundColor?.Components;
        if (expected == null || actual == null || actual.Length != expected.Length
            || actual.Zip(expected).Any(pair => Math.Abs((double)(pair.First - pair.Second)) > .004))
            throw new InvalidOperationException($"{context}不符：{view.Layer?.BackgroundColor}");
    }

    /// <summary>核对文字颜色与设计令牌一致（sRGB 分量逐通道比较）。</summary>
    private static void RequireTextColor(NSTextField field, uint argb, string context)
        => RequireColor(field.TextColor, argb, context);

    /// <summary>核对颜色与设计令牌一致（sRGB 分量逐通道比较）。</summary>
    private static void RequireColor(NSColor? color, uint argb, string context)
    {
        var expected = MacDesignColors.Argb(argb).UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        var actual = color?.UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        if (expected == null || actual == null || actual.Length != expected.Length
            || actual.Zip(expected).Any(pair => Math.Abs((double)(pair.First - pair.Second)) > .004))
            throw new InvalidOperationException($"{context}不符：{color}");
    }

    /// <summary>核对导航图长边、照片比例、物理 100% 升级 Full 后的视口包含关系，并用真实 Fit 按钮恢复。</summary>
    private static async Task VerifyNavigationAsync(MacMainWindow window, List<string> observations)
    {
        var photo = window.Photo;
        var image = window.Session.Image ?? throw new InvalidOperationException("导航验收缺少主图");
        var (imageWidth, imageHeight) = image.Orientation >= 5 ? (image.SourceHeight, image.SourceWidth) : (image.SourceWidth, image.SourceHeight);
        if (imageWidth <= 0 || imageHeight <= 0) throw new InvalidOperationException("主图缺少源尺寸，无法核对导航比例");
        photo.FitToView();
        await Task.Delay(150);
        var navigation = photo.NavigationSize;
        if (Math.Abs(Math.Max((double)navigation.Width, (double)navigation.Height) - DesignTokens.NavLongEdge) > .5)
            throw new InvalidOperationException($"导航图长边不是 {DesignTokens.NavLongEdge} 逻辑点：{navigation}");
        if (Math.Abs((double)navigation.Width / (double)navigation.Height - (double)imageWidth / imageHeight) > .01)
            throw new InvalidOperationException($"导航图比例与显示朝向照片不符：{navigation} 对 {imageWidth}x{imageHeight}");
        var fitViewport = photo.NavigationViewport;
        RequireFrame(fitViewport, new CGRect(0, 0, (double)navigation.Width, (double)navigation.Height), "适应状态下导航框未覆盖整幅照片", .5);
        photo.ZoomToPhysical(1);
        await WaitAsync(() => window.Session.Image != null && !window.Session.IsProxy, "物理 100% 升级 Full");
        if (Math.Abs(photo.PhysicalScale - 1) > .001) throw new InvalidOperationException($"物理 100% 倍率错误：{photo.PhysicalScale}");
        var upgraded = photo.NavigationSize;
        if (Math.Abs((double)upgraded.Width - (double)navigation.Width) > .5 || Math.Abs((double)upgraded.Height - (double)navigation.Height) > .5)
            throw new InvalidOperationException($"代理升级 Full 后导航几何跳变：{navigation} → {upgraded}");
        var viewport = photo.NavigationViewport;
        if ((double)viewport.X < -Exact || (double)viewport.Y < -Exact || (double)viewport.Width <= 0 || (double)viewport.Height <= 0 ||
            (double)viewport.X + (double)viewport.Width > (double)navigation.Width + Exact ||
            (double)viewport.Y + (double)viewport.Height > (double)navigation.Height + Exact)
            throw new InvalidOperationException($"放大后导航框超出 NavigationSize：{viewport}/{navigation}");

        // IMAGE-06：白框拖动定位走共享 CenterOnNormalizedPoint，拖动后视口中心落在目标归一化点附近。
        // 小素材在物理 100% 下可能整幅装进视口、无处可平移，先放到 4 倍保证两轴都能移动。
        photo.ZoomToPhysical(4);
        await Task.Delay(120);
        photo.CenterOnNormalizedPoint(.62, .58);
        await Task.Delay(120);
        var center = photo.ViewCenter;
        if (Math.Abs(center.U - .62) > .03 || Math.Abs(center.V - .58) > .03)
            throw new InvalidOperationException($"导航图拖动定位未生效：{center}");
        double backing = (double)window.Window.BackingScaleFactor;
        using var capture = photo.CaptureLinearFrame(navigation: true);
        if (Math.Abs(Math.Max((double)capture.Width, (double)capture.Height) - DesignTokens.NavLongEdge * backing) > 1.5)
            throw new InvalidOperationException($"导航图实际帧长边错误：{capture.Width}x{capture.Height} @{backing}x");
        if (Math.Abs((double)capture.Width / capture.Height - (double)navigation.Width / (double)navigation.Height) > .01)
            throw new InvalidOperationException($"导航图实际帧比例错误：{capture.Width}x{capture.Height} 对 {navigation}");
        var fit = window.ControlBar.Commands["Fit"];
        fit.PerformClick(fit);
        await Task.Delay(200);
        if (!photo.IsFit) throw new InvalidOperationException("真实 Fit 按钮未恢复适应状态");
        observations.Add($"navigation: 长边 {Math.Max((double)navigation.Width, (double)navigation.Height):0.##}、比例 {(double)navigation.Width:0.#}x{(double)navigation.Height:0.#}；100% 视口 {viewport} 包含于 NavigationSize；nav 帧 {capture.Width}x{capture.Height}@{backing}x；Fit 按钮已恢复");
    }

    /// <summary>隐藏胶片栏/控制栏分别核对适应区对应轴释放空间，恢复后分区回到原值。</summary>
    private static async Task VerifyPaneReleaseAsync(MacMainWindow window, LayoutMode mode, List<string> observations)
    {
        bool row = mode == LayoutMode.Row;
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        var filmPane = root.Subviews.Single(view => view.Subviews.Contains(window.FilmstripScroll));
        await Task.Delay(200);
        var beforeFilm = window.Photo.FitArea;
        double filmBand = row ? (double)beforeFilm.Y : (double)beforeFilm.X;
        if (filmBand <= 0) throw new InvalidOperationException($"{mode} 主图适应区旁没有可释放的胶片栏分区：{beforeFilm}");
        // 放大并离开画面中心，证明栏位开关只改变适应区，切图倍率与视图中心不跟着重排跑掉。
        window.Photo.ZoomBy(2);
        window.Photo.CenterOnNormalizedPoint(.6, .5);
        await Task.Delay(150);
        double heldScale = window.Photo.PhysicalScale;
        var heldCenter = window.Photo.ViewCenter;
        window.Main.IsThumbnailViewVisible = false;
        await Task.Delay(300);
        if (!filmPane.Hidden || ((double)filmPane.Frame.Width > .5 && (double)filmPane.Frame.Height > .5))
            throw new InvalidOperationException($"{mode} 隐藏胶片栏未收起文件栏：{filmPane.Frame}");
        RequireSize(window.Photo.FitArea, beforeFilm, filmBand, row, $"{mode} 隐藏胶片栏未释放主图{(row ? "上方" : "左侧")}空间");
        RequireZoomHeld(window, heldScale, heldCenter, $"{mode} 隐藏胶片栏");
        // SHELL-02：文件栏隐藏后无论哪种布局都是整幅宽通栏带，并且带毛玻璃背景。
        var zones = window.DragZones;
        window.ShowTitlebarForTesting(true);
        try
        {
            if (Math.Abs((double)zones[0].Frame.Width - (double)root.Bounds.Width) > Exact ||
                Math.Abs((double)zones[1].Frame.Width) > Exact)
                throw new InvalidOperationException($"{mode} 文件栏隐藏后拖动区未通栏：{zones[0].Frame}/{zones[1].Frame}");
            if (window.TitlebarMaterialView.Hidden)
                throw new InvalidOperationException($"{mode} 文件栏隐藏后标题栏未显示毛玻璃背景");
        }
        finally { window.ShowTitlebarForTesting(false); }
        observations.Add($"{mode}: 隐藏胶片栏释放{(row ? "上" : "左")}侧 {filmBand:0.##} 点，适应区 {window.Photo.FitArea}；倍率 {heldScale:0.###} 与中心保持；标题栏转为通栏带 + 毛玻璃");
        window.Main.IsThumbnailViewVisible = true;
        await Task.Delay(300);
        RequireFrame(window.Photo.FitArea, beforeFilm, $"{mode} 恢复胶片栏后适应区未还原", .5);
        RequireZoomHeld(window, heldScale, heldCenter, $"{mode} 恢复胶片栏");

        var beforeControl = window.Photo.FitArea;
        var viewport = root.Bounds;
        double controlBand = row ? (double)viewport.Height - (double)beforeControl.Y - (double)beforeControl.Height
            : (double)viewport.Width - (double)beforeControl.X - (double)beforeControl.Width;
        if (controlBand <= 0) throw new InvalidOperationException($"{mode} 主图旁没有可释放的控制栏分区：{beforeControl}");
        window.Main.IsControlViewVisible = false;
        await Task.Delay(300);
        if (!window.ControlScroll.Hidden) throw new InvalidOperationException($"{mode} 隐藏控制栏未收起控制分区");
        RequireSize(window.Photo.FitArea, beforeControl, controlBand, row, $"{mode} 隐藏控制栏未释放主图{(row ? "下方" : "右侧")}空间", false);
        RequireZoomHeld(window, heldScale, heldCenter, $"{mode} 隐藏控制栏");
        observations.Add($"{mode}: 隐藏控制栏释放{(row ? "下" : "右")}侧 {controlBand:0.##} 点，适应区 {window.Photo.FitArea}");
        window.Main.IsControlViewVisible = true;
        await Task.Delay(300);
        RequireFrame(window.Photo.FitArea, beforeControl, $"{mode} 恢复控制栏后适应区未还原", .5);
        RequireZoomHeld(window, heldScale, heldCenter, $"{mode} 恢复控制栏");
        window.Photo.FitToView();
        await Task.Delay(120);
    }

    /// <summary>核对自动布局随窗口宽高方向切换上下/左右分栏，再回到横向。</summary>
    private static async Task VerifyAutoOrientationAsync(MacMainWindow window, List<string> geometry, List<string> observations)
    {
        window.Main.Settings.LayoutMode = LayoutMode.Auto;
        await SettleAsync(window, new CGSize(1200, 850));
        if (window.Main.IsRowLayout || (double)window.Photo.FitArea.X <= 0 || (double)window.Photo.FitArea.Y > Exact)
            throw new InvalidOperationException($"自动布局在横向窗口未选择左右分栏：{window.Photo.FitArea}");
        Record(geometry, "Auto-1200x850", "photoFit", window.Photo.FitArea);
        await SettleAsync(window, new CGSize(700, 850));
        if (!window.Main.IsRowLayout || (double)window.Photo.FitArea.Y <= 0 || (double)window.Photo.FitArea.X > Exact)
            throw new InvalidOperationException($"自动布局在纵向窗口未选择上下分栏：{window.Photo.FitArea}");
        Record(geometry, "Auto-700x850", "photoFit", window.Photo.FitArea);
        await SettleAsync(window, new CGSize(850, 700));
        if (window.Main.IsRowLayout || (double)window.Photo.FitArea.X <= 0)
            throw new InvalidOperationException($"自动布局回到横向窗口未切回左右分栏：{window.Photo.FitArea}");
        Record(geometry, "Auto-850x700", "photoFit", window.Photo.FitArea);
        observations.Add("自动布局：横向窗口=左右分栏，纵向窗口=上下分栏，回到横向=左右分栏");
    }

    /// <summary>FILTER-07：顶栏空间不足时回退为筛选行高单行单胶囊；临时收窄窗口验证原生回退与右侧箭头留白，随后恢复。</summary>
    private static async Task VerifyFilterCapsuleFallbackAsync(MacMainWindow window, string output, List<string> geometry, List<string> observations)
    {
        var settings = window.Main.Settings;
        var layoutMode = settings.LayoutMode;
        var minSize = window.Window.MinSize;
        var frame = window.Window.Frame;
        bool similarityOpen = window.Main.FileVM.FilterBar.IsSimilarityPanelOpen;
        try
        {
            settings.LayoutMode = LayoutMode.Row;
            window.Main.FileVM.FilterBar.IsSimilarityPanelOpen = false;
            window.Window.MinSize = new CGSize(240, 400);
            window.Window.SetFrame(new CGRect(frame.X, frame.Y, 280, 520), true);
            await Task.Delay(350);
            if (!window.Main.IsRowLayout || !window.FilterCapsuleMode)
                throw new InvalidOperationException("行布局窄宽未回退为单胶囊");
            var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
            var filePane = root.Subviews.Single(view => view.Subviews.Contains(window.FilmstripScroll));
            var panes = ExpectedPanes(window, true, (double)root.Bounds.Width, (double)root.Bounds.Height);
            VerifyFilterBar(window, true, "Row-280x520-capsule", filePane, panes.FileContent, geometry);
            NativeSnapshots.SaveMain(window, Path.Combine(output, "native-layout-row-capsule-fallback.png"));
            observations.Add(window.FilterToggleVisible
                ? $"窄宽回退：{WideFilterLayout.RowHeight:0} 高单行单胶囊、条件与张数同行、右侧保留原生箭头，AI 开关同高紧随"
                : $"窄宽回退：{WideFilterLayout.RowHeight:0} 高单行单胶囊、条件与张数同行、右侧保留原生箭头");
        }
        finally
        {
            window.Window.MinSize = minSize;
            window.Window.SetFrame(frame, true);
            settings.LayoutMode = layoutMode;
            window.Main.FileVM.FilterBar.IsSimilarityPanelOpen = similarityOpen;
            await Task.Delay(350);
        }
    }

    /// <summary>宽形态静态矩阵：全开/全关/独立栏位/分析/评分与 EXIF 开关、AI 相似面板开合都有实际 frame 断言。</summary>
    private static async Task VerifyStaticMatrixAsync(MacMainWindow window, List<string> geometry, List<string> observations)
    {
        var settings = window.Main.Settings;
        var filter = window.Main.FileVM.FilterBar;
        var exif = settings.ExifDisplayItems;
        foreach (var mode in new[] { LayoutMode.Row, LayoutMode.Col })
        {
            settings.LayoutMode = mode;
            foreach (var size in new[] { new CGSize(1200, 850), new CGSize(560, 480) })
            {
                await SettleAsync(window, size);
                foreach (var config in StaticConfigs())
                {
                    window.Main.IsThumbnailViewVisible = config.Film;
                    window.Main.IsControlViewVisible = config.Control;
                    window.Main.IsAnalysisViewVisible = config.Analysis;
                    settings.ShowRating = config.Rating;
                    foreach (var entry in exif) entry.IsEnabled = config.Exif;
#if PHOTOVIEWER_DINO
                    filter.IsSimilarityPanelOpen = config.Similarity;
#else
                    if (config.Similarity) continue;
#endif
                    await Task.Delay(260);
                    string scope = $"matrix-{mode}-{size.Width:0}x{size.Height:0}-{config.Name}";
                    VerifyStaticFrame(window, scope, geometry, observations);
                }
            }
        }
        await Task.Delay(200);
    }

    /// <summary>静态矩阵配置：栏位、分析、评分、EXIF 与相似面板开合。</summary>
    private static IEnumerable<(string Name, bool Film, bool Control, bool Analysis, bool Rating, bool Exif, bool Similarity)> StaticConfigs()
    {
        yield return ("all-on", true, true, true, true, true, false);
        yield return ("all-off", false, false, false, false, false, false);
        yield return ("film-only", true, false, false, true, true, false);
        yield return ("control-only", false, true, false, true, true, false);
        yield return ("analysis-only", false, false, true, true, true, false);
        yield return ("rating-off", true, true, true, false, true, false);
        yield return ("exif-off", true, true, true, true, false, false);
        yield return ("control-rating-only", false, true, false, true, false, false);
        yield return ("similarity-on", true, true, false, true, true, true);
    }

    /// <summary>单帧矩阵断言：分区、适应区、筛选外框、胶片首卡、控制分组与工具区材质。</summary>
    private static void VerifyStaticFrame(MacMainWindow window, string scope, List<string> geometry, List<string> observations)
    {
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        var filePane = root.Subviews.Single(view => view.Subviews.Contains(window.FilmstripScroll));
        double width = (double)root.Bounds.Width, height = (double)root.Bounds.Height;
        var panes = ExpectedPanes(window, window.Main.IsRowLayout, width, height);
        if (!window.Main.IsThumbnailViewVisible)
        {
            if (!filePane.Hidden) throw new InvalidOperationException($"{scope} 隐藏文件栏后仍可见");
        }
        else
        {
            RequireFrame(filePane.Frame, ToRect(panes.FileBar), $"{scope} 文件栏");
            RequireFrame(window.FilmstripScroll.Frame, new CGRect(panes.FileContent.X,
                    window.Main.IsRowLayout ? panes.FileContent.Y + window.FilterLayout.MainLength : 0,
                    window.Main.IsRowLayout ? Math.Max(1, panes.FileContent.Width - SimilarityColumn(window)) : panes.FileContent.Width,
                    window.Main.IsRowLayout ? Math.Max(1, panes.FileContent.Height - window.FilterLayout.MainLength) : height),
                $"{scope} 胶片栏裁剪区");
            var layout = (MacFilmstripLayout)window.Filmstrip.CollectionViewLayout!;
            var first = layout.GetLayoutAttributesForItem(NSIndexPath.FromItemSection(0, 0))?.Frame
                ?? throw new InvalidOperationException($"{scope} 首卡几何缺失");
            double edge = window.Main.IsRowLayout ? 0 : Math.Max(0, window.FilterLayout.MainLength - FilmCardGeometry.MainLead(FilmCardTier.Large, false));
            double docWidth = (double)layout.CollectionViewContentSize.Width;
            var item = FilmCardGeometry.ItemFrame(FilmCardTier.Large, window.Main.IsRowLayout, 0,
                window.Main.FileVM.ThumbnailList.FilteredFiles.Count, docWidth);
            var expected = window.Main.IsRowLayout
                ? new CGRect(item.X + edge, item.Y, item.Width, item.Height)
                : new CGRect(item.X, item.Y + edge, item.Width, item.Height);
            RequireFrame(first, expected, $"{scope} 胶片首卡位置");
            var frames = window.FilterLayout;
            if (window.FilterCapsuleMode)
            {
                RequireFrame(window.FilterCapsuleGlass.Frame, new CGRect(panes.FileContent.X + frames.Control.X,
                    panes.FileContent.Y + frames.Control.Y, frames.Control.Width, frames.Control.Height), $"{scope} 单胶囊");
            }
            else
            {
                var group = window.FilterGlassGroup;
                if (group.Hidden) throw new InvalidOperationException($"{scope} 文件栏可见时三枚独立胶囊容器被隐藏");
                double groupWidth = (window.FilterToggleVisible && frames.Toggle.Width > 0 ? frames.Toggle.MaxX : frames.Control.MaxX) - frames.Control.X;
                RequireFrame(group.Frame, new CGRect(panes.FileContent.X + frames.Control.X,
                    panes.FileContent.Y + frames.Control.Y, groupWidth, frames.Control.Height), $"{scope} 玻璃容器");
                RequireFrame(window.FilterSortGlass.Frame, ToRect(frames.Sort), $"{scope} 排序胶囊");
                RequireFrame(window.FilterOrderGlass.Frame, ToRect(frames.Order), $"{scope} 方向胶囊");
                RequireFrame(window.FilterRatingGlass.Frame, ToRect(frames.Rating), $"{scope} 星级胶囊");
            }
            VerifyFilmstripTopEdgeBlur(window, filePane, panes.FileContent, frames.MainLength, scope);
        }
        if (window.Main.IsControlViewVisible)
        {
            RequireFrame(window.ControlScroll.Frame, ToRect(panes.ControlContent), $"{scope} 控制栏内容");
            VerifyControlBar(window, scope, geometry, panes.ControlContent, window.Main.IsRowLayout);
        }
        else if (!window.ControlScroll.Hidden) throw new InvalidOperationException($"{scope} 隐藏控制栏后仍可见");
        if (window.Main.IsAnalysisViewVisible)
            RequireFrame(window.Analysis.Frame, ToRect(panes.Analysis), $"{scope} 分析栏");
        else if (!window.Analysis.Hidden) throw new InvalidOperationException($"{scope} 隐藏分析栏后仍可见");
        var insets = window.Photo.FitInsets;
        RequireFrame(new CGRect((double)insets.Left, (double)insets.Top,
                width - (double)insets.Left - (double)insets.Right, height - (double)insets.Top - (double)insets.Bottom),
            ToRect(panes.Photo), $"{scope} 主图适应区");
        VerifyMaterialCondition(window, window.Main.IsRowLayout, scope, panes, observations);
        observations.Add($"{scope}: 文件栏={panes.FileBar.Width:0}×{panes.FileBar.Height:0}, 控制内容={panes.ControlContent.Width:0}×{panes.ControlContent.Height:0}, 分析={panes.Analysis.Width:0}×{panes.Analysis.Height:0}, 适应区={panes.Photo.Width:0}×{panes.Photo.Height:0}");
    }

    /// <summary>FILM-07@mac：核对列布局顶部可变模糊层的显隐、几何（止于首卡停靠线）、层级、命中透传、裁剪夹紧滤镜链与竖向滚动条顶缘退让。</summary>
    private static void VerifyFilmstripTopEdgeBlur(MacMainWindow window, NSView filePane, LayoutRect fileContent, double filterMain, string scope)
    {
        double expectedScrollerTop = !window.Main.IsRowLayout && window.Main.IsThumbnailViewVisible ? Math.Max(0, filterMain) : 0;
        if (Math.Abs((double)window.FilmstripScroll.ScrollerInsets.Top - expectedScrollerTop) > Exact)
            throw new InvalidOperationException($"{scope} 胶片栏竖向滚动条顶缘退让不符：actual={window.FilmstripScroll.ScrollerInsets.Top:0.##}, expected={expectedScrollerTop:0.##}");
        if (!window.Main.IsRowLayout && window.Main.IsThumbnailViewVisible
            && window.FilmstripScroll.VerticalScroller is { } scroller
            && (double)scroller.Frame.Y < expectedScrollerTop - Exact)
            throw new InvalidOperationException($"{scope} 胶片栏竖向滚动条顶端侵入顶部模糊区：scrollerY={scroller.Frame.Y:0.##}, blurBottom={expectedScrollerTop:0.##}");

        var blurView = window.FilmstripTopEdgeBlurView;
        bool shouldShow = !window.Main.IsRowLayout && window.Main.IsThumbnailViewVisible
            && !NSWorkspace.SharedWorkspace.AccessibilityDisplayShouldReduceTransparency;
        if (blurView.Hidden == shouldShow)
            throw new InvalidOperationException($"{scope} 顶部可变模糊层显隐错误：shouldShow={shouldShow}, hidden={blurView.Hidden}");
        if (!shouldShow) return;
        RequireFrame(blurView.Frame, new CGRect(fileContent.X, 0, fileContent.Width, Math.Max(1, filterMain)),
            $"{scope} 顶部可变模糊层");
        var subviews = filePane.Subviews;
        int scrollIndex = Array.IndexOf(subviews, window.FilmstripScroll);
        int blurIndex = Array.IndexOf(subviews, blurView);
        int capsuleIndex = Array.IndexOf(subviews, window.FilterCapsuleGlass);
        if (scrollIndex < 0 || blurIndex <= scrollIndex || (capsuleIndex >= 0 && blurIndex >= capsuleIndex))
            throw new InvalidOperationException($"{scope} 顶部可变模糊层层级错误：scroll={scrollIndex}, blur={blurIndex}, capsule={capsuleIndex}");
        if (blurView.HitTest(new CGPoint(blurView.Bounds.Width / 2, blurView.Bounds.Height / 2)) != null)
            throw new InvalidOperationException($"{scope} 顶部可变模糊层不得拦截命中");
        using var bgKey = new Foundation.NSString("backgroundFilters");
        using var rectKey = new Foundation.NSString("inputRectangle");
        using var radiusKey = new Foundation.NSString("inputRadius");
        if (blurView.ValueForKey(bgKey) is not Foundation.NSArray filters || filters.Count != 3
            || filters.GetItem<CoreImage.CIFilter>(0) is not { } crop
            || !string.Equals(crop.Name, "CICrop", StringComparison.Ordinal)
            || crop.ValueForKey(rectKey) is not CoreImage.CIVector cropRect
            || Math.Abs((double)cropRect.Z - Math.Ceiling(fileContent.Width)) > Exact
            || Math.Abs((double)cropRect.W - Math.Ceiling(Math.Max(1, filterMain))) > Exact
            || filters.GetItem<CoreImage.CIFilter>(1) is not { } clamp
            || !string.Equals(clamp.Name, "CIAffineClamp", StringComparison.Ordinal)
            || filters.GetItem<CoreImage.CIFilter>(2) is not { } filter
            || !string.Equals(filter.Name, "CIMaskedVariableBlur", StringComparison.Ordinal)
            || filter.ValueForKey(radiusKey) is not Foundation.NSNumber radius
            || Math.Abs(radius.DoubleValue - MacMainWindow.FilmstripTopEdgeBlur.BlurRadius) > .01)
            throw new InvalidOperationException($"{scope} 顶部可变模糊层缺少预期的 CICrop + CIAffineClamp + CIMaskedVariableBlur 滤镜链");
    }

    /// <summary>当前相似面板占用的横向/纵向附加长度。</summary>
    private static double SimilarityColumn(MacMainWindow window)
    {
#if PHOTOVIEWER_DINO
        var filter = window.Main.FileVM.FilterBar;
        if (!window.Main.IsThumbnailViewVisible || !filter.IsSimilarityPanelOpen) return 0;
        var panel = window.Main.FileVM.SimilarityPanel;
        var row = window.Main.IsRowLayout;
        double dock = panel.HasItems && panel.ShowActionArea ? window.Similarity.DockMeasureWidth() : 0;
        return row
            ? SimilarityPanelGeometry.RowWidth(panel.HasItems, panel.SimilarItems.Count, (double)window.Window.ContentView!.Bounds.Width, dock)
            : 0;
#else
        return 0;
#endif
    }

    /// <summary>用已有工具栏的真实按钮核对上一张/下一张与预设缩放语义，不新建重复按钮。</summary>
    private static async Task VerifyCommandButtonsAsync(MacMainWindow window, List<string> observations)
    {
        var files = window.Main.FileVM.ThumbnailList.FilteredFiles;
        window.Main.CurrentFile = files[0];
        await Task.Delay(300);
        var next = window.ControlBar.Commands["Next"];
        next.PerformClick(next);
        await Task.Delay(300);
        if (!ReferenceEquals(window.Main.CurrentFile, files[1])) throw new InvalidOperationException("真实下一张按钮未切换照片");
        var previous = window.ControlBar.Commands["Previous"];
        previous.PerformClick(previous);
        await Task.Delay(300);
        if (!ReferenceEquals(window.Main.CurrentFile, files[0])) throw new InvalidOperationException("真实上一张按钮未回到原照片");
        var exchange = window.ControlBar.Commands["Exchange"];
        exchange.PerformClick(exchange);
        await Task.Delay(300);
        if (!ReferenceEquals(window.Main.CurrentFile, files[1])) throw new InvalidOperationException("真实交换按钮未切回上一张");
        previous = window.ControlBar.Commands["Previous"];
        previous.PerformClick(previous);
        await Task.Delay(300);

        var presets = ZoomPresets.Default;
        window.Photo.FitToView();
        await Task.Delay(150);
        double fit = window.Photo.PhysicalScale;
        var zoomIn = window.ControlBar.Commands["ZoomInPreset"];
        zoomIn.PerformClick(zoomIn);
        await Task.Delay(200);
        double zoomed = window.Photo.PhysicalScale;
        if (zoomed <= fit || !presets.Any(value => Math.Abs(value - zoomed) < .001))
            throw new InvalidOperationException($"真实放大（预设）按钮未跳到更高预设：{fit} → {zoomed}");
        var zoomOut = window.ControlBar.Commands["ZoomOutPreset"];
        zoomOut.PerformClick(zoomOut);
        await Task.Delay(200);
        double reduced = window.Photo.PhysicalScale;
        if (reduced >= zoomed || !presets.Any(value => Math.Abs(value - reduced) < .001))
            throw new InvalidOperationException($"真实缩小（预设）按钮未跳回更低预设：{zoomed} → {reduced}");
        var fitCommand = window.ControlBar.Commands["Fit"];
        fitCommand.PerformClick(fitCommand);
        await Task.Delay(200);
        if (!window.Photo.IsFit) throw new InvalidOperationException("真实 Fit 命令未恢复适应状态");
        observations.Add($"真实工具栏按钮：Next/Previous/Exchange 切换正确；ZoomInPreset {fit:0.###}→{zoomed:0.###}、ZoomOutPreset→{reduced:0.###}、Fit 恢复适应");
    }

    /// <summary>设置窗口内容尺寸并等待根视图到位与一轮原生重排，不用固定等待掩盖失败。</summary>
    private static async Task SettleAsync(MacMainWindow window, CGSize size)
    {
        window.Window.SetContentSize(size);
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        for (int attempt = 0; attempt < 80; attempt++)
        {
            if (Math.Abs((double)root.Bounds.Width - size.Width) < .5 && Math.Abs((double)root.Bounds.Height - size.Height) < .5) break;
            await Task.Delay(25);
        }
        if (Math.Abs((double)root.Bounds.Width - size.Width) > .5 || Math.Abs((double)root.Bounds.Height - size.Height) > .5)
            throw new InvalidOperationException($"窗口内容尺寸未生效：{root.Bounds.Size} != {size}");
        await Task.Delay(220);
        root.LayoutSubtreeIfNeeded();
        window.Filmstrip.LayoutSubtreeIfNeeded();
    }

    /// <summary>栏位重排只改变适应区：当前物理倍率与视图中心必须留在原处。</summary>
    private static void RequireZoomHeld(MacMainWindow window, double scale, (double U, double V) center, string context)
    {
        var photo = window.Photo;
        if (Math.Abs(photo.PhysicalScale - scale) > .001)
            throw new InvalidOperationException($"{context} 改变了照片倍率：{scale:0.####} → {photo.PhysicalScale:0.####}");
        var now = photo.ViewCenter;
        if (Math.Abs(now.U - center.U) > .01 || Math.Abs(now.V - center.V) > .01)
            throw new InvalidOperationException($"{context} 移动了照片视图中心：({center.U:0.###},{center.V:0.###}) → ({now.U:0.###},{now.V:0.###})");
    }

    /// <summary>隐藏栏位后核对主轴变长；隐藏起始栏时归零原点，隐藏末端栏时保持原点。</summary>
    private static void RequireSize(CGRect actual, CGRect before, double released, bool row, string context, bool leading = true)
    {
        double expectedMain = (row ? (double)before.Height : (double)before.Width) + released;
        double actualMain = row ? (double)actual.Height : (double)actual.Width;
        double origin = row ? (double)actual.Y : (double)actual.X;
        double expectedOrigin = leading ? 0 : row ? (double)before.Y : (double)before.X;
        if (Math.Abs(actualMain - expectedMain) > .5 || Math.Abs(origin - expectedOrigin) > .5)
            throw new InvalidOperationException($"{context}：{before} → {actual}");
    }

    /// <summary>轮询真实状态并设有限超时，失败不输出虚假通过。</summary>
    private static async Task WaitAsync(Func<bool> condition, string name, double seconds = 30)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(seconds)) throw new TimeoutException(name);
            await Task.Delay(20);
        }
    }

    /// <summary>按允许误差比较原生 frame，失效时报告实际与预期。</summary>
    private static void RequireFrame(CGRect actual, CGRect expected, string context, double tolerance = Exact)
    {
        if (Math.Abs((double)(actual.X - expected.X)) > tolerance || Math.Abs((double)(actual.Y - expected.Y)) > tolerance ||
            Math.Abs((double)(actual.Width - expected.Width)) > tolerance || Math.Abs((double)(actual.Height - expected.Height)) > tolerance)
            throw new InvalidOperationException($"{context}：实际 {actual}，预期 {expected}");
    }

    /// <summary>把实际几何写入报告，保留小数便于复核分数点。</summary>
    private static void Record(List<string> geometry, string scope, string name, CGRect frame)
        => geometry.Add($"{scope}\t{name}\t({(double)frame.X:0.##},{(double)frame.Y:0.##},{(double)frame.Width:0.##},{(double)frame.Height:0.##})");
}
