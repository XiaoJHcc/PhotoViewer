using AppKit;
using Foundation;
using CoreGraphics;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using System.Globalization;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Mac.Native;

/// <summary>真实胶片栏布局/顺序/滚动回归，只读照片并使用冒烟模式的隔离设置。</summary>
internal static class NativeFilmstripAcceptance
{
    /// <summary>按两向布局导出原生几何与截图，并核对从左到右/从上到下的业务顺序。</summary>
    internal static async Task RunAsync(MacMainWindow window, string output)
    {
        window.Main.Settings.SameNameAsOnePhoto = true;
        window.Main.IsThumbnailViewVisible = true;
        var filter = window.Main.FileVM.FilterBar;
        filter.SortMode = SortMode.Name;
        filter.SortOrder = SortOrder.Ascending;
        await Task.Delay(800);
        var observations = new List<string>();
        await VerifyStateLoadingAsync(window, observations);
        foreach (var mode in new[] { LayoutMode.Col, LayoutMode.Row })
        {
            window.Main.Settings.LayoutMode = mode;
            window.Window.SetContentSize(new CGSize(700, 480));
            await Task.Delay(300);
            foreach (var order in new[] { SortOrder.Ascending, SortOrder.Descending })
            {
                filter.SortOrder = order;
                await Task.Delay(250);
                var files = window.Main.FileVM.ThumbnailList.FilteredFiles;
                var expected = order == SortOrder.Ascending ? files.OrderBy(file => file.Name).ToArray() : files.OrderByDescending(file => file.Name).ToArray();
                if (!files.SequenceEqual(expected)) throw new InvalidOperationException("业务文件排序错误");
                int[] indicesToTest = files.Count <= 20
                    ? Enumerable.Range(0, files.Count).ToArray()
                    : [0, 1, 2, files.Count / 4, files.Count / 2, files.Count * 3 / 4, files.Count - 2, files.Count - 1];
                foreach (int index in indicesToTest.Distinct())
                {
                    window.Main.CurrentFile = files[index];
                    window.Main.FileVM.ThumbnailList.ScrollToCurrent();
                    await WaitScrollSettledAsync((MacFilmstripScrollView)window.FilmstripScroll);
                    window.Filmstrip.LayoutSubtreeIfNeeded();
                    var path = NSIndexPath.FromItemSection(index, 0);
                    var pathHandle = path.Handle;
                    window.Filmstrip.CollectionViewLayout!.GetLayoutAttributesForElements(window.FilmstripScroll.ContentView.Bounds);
                    if (path.Handle != pathHandle)
                        throw new InvalidOperationException($"{mode}/{order} 第 {index} 项的索引路径在重入布局后被释放");
                    var attributes = window.Filmstrip.CollectionViewLayout!.GetLayoutAttributesForItem(path) ?? throw new InvalidOperationException("卡片几何缺失");
                    var frame = attributes.Frame;
                    var clip = window.FilmstripScroll.ContentView.Bounds;
                    if (frame.X < clip.X - 1 || frame.Y < clip.Y - 1 || frame.X + frame.Width > clip.X + clip.Width + 1 || frame.Y + frame.Height > clip.Y + clip.Height + 1)
                        throw new InvalidOperationException($"{mode}/{order} 第 {index} 项未完整滚入：frame={frame}, clip={clip}, document={window.Filmstrip.Frame}");
                    double maximum = mode == LayoutMode.Row ? (double)(window.Filmstrip.Frame.Width - clip.Width) : (double)(window.Filmstrip.Frame.Height - clip.Height);
                    double centered = mode == LayoutMode.Row ? (double)(frame.X + (frame.Width - clip.Width) / 2) : (double)(frame.Y + (frame.Height - clip.Height) / 2);
                    double actual = mode == LayoutMode.Row ? (double)clip.X : (double)clip.Y;
                    if (Math.Abs(actual - Math.Clamp(centered, 0, Math.Max(0, maximum))) > 1)
                        throw new InvalidOperationException($"{mode}/{order} 第 {index} 项未居中：frame={frame}, clip={clip}");
                    if (window.Filmstrip.GetItem(path) is not MacThumbnailItem card || !ReferenceEquals(card.BoundFile, files[index]))
                        throw new InvalidOperationException($"{mode}/{order} 第 {index} 项视图与业务身份不同");
                    VerifyVisibleCards(window, $"{mode}/{order}/index-{index}");
                    if (index > 0)
                    {
                        var previousPath = NSIndexPath.FromItemSection(index - 1, 0);
                        var previous = window.Filmstrip.CollectionViewLayout.GetLayoutAttributesForItem(previousPath)!.Frame;
                        bool horizontal = mode == LayoutMode.Row;
                        if (horizontal ? Math.Abs((double)(frame.Y - previous.Y)) > .1 || frame.X <= previous.X
                            : Math.Abs((double)(frame.X - previous.X)) > .1 || frame.Y <= previous.Y)
                            throw new InvalidOperationException("胶片栏出现换行、换列或几何顺序颠倒");
                    }
                    observations.Add($"{mode}/{order}/{index}\t{files[index].Name}\t{frame}\tclip={clip}\tdocument={window.Filmstrip.Frame}");
                }
                var savedCurrent = window.Main.CurrentFile ?? throw new InvalidOperationException("居中回归缺少当前照片");
                double extent = mode == LayoutMode.Row ? (double)(window.Filmstrip.Frame.Width - window.FilmstripScroll.ContentView.Bounds.Width)
                    : (double)(window.Filmstrip.Frame.Height - window.FilmstripScroll.ContentView.Bounds.Height);
                if (extent <= 0)
                {
                    if (mode == LayoutMode.Col || files.Count > 8) throw new InvalidOperationException("溢出列表缺少滚动范围");
                    continue;
                }
                await VerifyScrollInteractionsAsync(window, observations);
                var middle = mode == LayoutMode.Row ? new CGPoint(extent / 2, 0) : new CGPoint(0, extent / 2);
                window.FilmstripScroll.ContentView.ScrollToPoint(middle);
                window.FilmstripScroll.ReflectScrolledClipView(window.FilmstripScroll.ContentView);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(250);
                VerifyVisibleCards(window, $"{mode}/{order}/manual-scroll-middle");
                for (int step = 1; step <= 4; step++)
                {
                    double fraction = step / 5.0;
                    var pos = mode == LayoutMode.Row ? new CGPoint(extent * fraction, 0) : new CGPoint(0, extent * fraction);
                    window.FilmstripScroll.ContentView.ScrollToPoint(pos);
                    window.FilmstripScroll.ReflectScrolledClipView(window.FilmstripScroll.ContentView);
                    GC.Collect();
                    await Task.Delay(40);
                    VerifyVisibleCards(window, $"{mode}/{order}/scroll-step-{step}");
                }
                window.FilmstripScroll.ContentView.ScrollToPoint(middle);
                window.FilmstripScroll.ReflectScrolledClipView(window.FilmstripScroll.ContentView);
                await Task.Delay(80);
                if (window.Main.CurrentFile != savedCurrent || Math.Abs((double)(window.FilmstripScroll.ContentView.Bounds.X - middle.X)) > 1 || Math.Abs((double)(window.FilmstripScroll.ContentView.Bounds.Y - middle.Y)) > 1)
                    throw new InvalidOperationException("手动滚动被布局重置或误改当前照片");
                if (mode == LayoutMode.Row)
                {
                    if (!window.FilmstripScroll.HasHorizontalScroller || window.FilmstripScroll.HasVerticalScroller) throw new InvalidOperationException("横向胶片栏系统滚动轴配置错误");
                    using var wheel = new CGEvent(null, CGScrollEventUnit.Line, [-1]);
                    using var nativeWheel = NSEvent.Create(wheel) ?? throw new InvalidOperationException("原生滚轮事件创建失败");
                    window.FilmstripScroll.ScrollWheel(nativeWheel);
                    if (window.FilmstripScroll.ContentView.Bounds.X <= middle.X || window.Main.CurrentFile != savedCurrent)
                        throw new InvalidOperationException("横向胶片栏纵向鼠标滚轮未滚动或误切照片");
                }
                window.Main.IsThumbnailViewVisible = false;
                window.FilmstripScroll.ContentView.ScrollToPoint(CGPoint.Empty);
                window.Main.IsThumbnailViewVisible = true;
                await WaitScrollSettledAsync((MacFilmstripScrollView)window.FilmstripScroll);
                await Task.Delay(80);
                double restored = mode == LayoutMode.Row ? (double)window.FilmstripScroll.ContentView.Bounds.X : (double)window.FilmstripScroll.ContentView.Bounds.Y;
                int restoredIndex = files.IndexOf(savedCurrent);
                var restoredPath = NSIndexPath.FromItemSection(restoredIndex, 0);
                var restoredFrame = window.Filmstrip.CollectionViewLayout!.GetLayoutAttributesForItem(restoredPath)?.Frame
                    ?? throw new InvalidOperationException("恢复后当前项几何缺失");
                double restoredCenter = mode == LayoutMode.Row
                    ? (double)(restoredFrame.X + (restoredFrame.Width - window.FilmstripScroll.ContentView.Bounds.Width) / 2)
                    : (double)(restoredFrame.Y + (restoredFrame.Height - window.FilmstripScroll.ContentView.Bounds.Height) / 2);
                double restoredExpected = Math.Clamp(restoredCenter, 0, Math.Max(0, extent));
                if (Math.Abs(restored - restoredExpected) > 1 || window.Main.CurrentFile != savedCurrent)
                    throw new InvalidOperationException($"重新显示胶片栏未定位当前照片：restored={restored:0.##}, expected={restoredExpected:0.##}, frame={restoredFrame}, clip={window.FilmstripScroll.ContentView.Bounds}, extent={extent:0.##}");
                observations.Add($"{mode}/{order}: hide/show restores current photo position");
            }
            window.Window.SetContentSize(new CGSize(900, 650));
            await Task.Delay(200);
            await VerifyFilterMenusAsync(window, observations);
            await Task.Delay(250);
            NativeSnapshots.SaveMain(window, System.IO.Path.Combine(output, "filmstrip-" + mode + ".png"));
            NativeSnapshots.SaveView(window.FilmstripScroll, System.IO.Path.Combine(output, "filmstrip-controls-" + mode + ".png"));
        }
        window.Main.Settings.LayoutMode = LayoutMode.Col;
        filter.SortOrder = SortOrder.Ascending;
        window.Main.CurrentFile = window.Main.FileVM.ThumbnailList.FilteredFiles[0];
        await Task.Delay(250);
        NativeSnapshots.SaveMain(window, System.IO.Path.Combine(output, "filmstrip-final.png"));
        await VerifyLazyCardDecodingAsync(window, observations);
        string report = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(window.Main.CurrentFile!.File.RequireLocalPath())) == "PhotoViewerTest" ? "filmstrip-five-checks.txt" : "filmstrip-many-checks.txt";
        await File.WriteAllLinesAsync(System.IO.Path.Combine(output, report), observations);
        File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
    }

    /// <summary>
    /// STATE-01：缓存命中切图保留前一张——不插黑帧、不显示加载提示、新图与几何在 SetFile 返回时已生效，
    /// 且宿主按切图语义（代际）更新视口；移除缓存后同一路径必须回到黑屏加载。
    /// 大图用两张尺寸方向完全相同的副本以覆盖按内容比较切图的行为，
    /// 小图（源尺寸落在适应区物理像素内）验证"源分辨率产物即满足该代理目标"的复用规则也走保留前一张。
    /// </summary>
    private static async Task VerifyStateLoadingAsync(MacMainWindow window, List<string> observations)
    {
        var entryFile = window.Main.CurrentFile ?? throw new InvalidOperationException("STATE-01 回归缺少进入时的当前照片");
        string entryPath = entryFile.File.RequireLocalPath();
        var entryId = entryFile.File.StorageId;
        string root = PrepareStateLoadingFixtures();
        try
        {
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            var files = window.Main.FileVM.ThumbnailList.FilteredFiles;
            if (files.Count != 4) throw new InvalidOperationException($"STATE-01 素材项目数错误：{files.Count}");
            var first = files.Single(file => file.Name == "large-a.jpg");
            var second = files.Single(file => file.Name == "large-b.jpg");
            var smallFirst = files.Single(file => file.Name == "small-a.jpg");
            var smallSecond = files.Single(file => file.Name == "small-b.jpg");
            // 缩小窗口：大图的代理档长边要高于目标才可复用（小图靠"已是源分辨率"复用，与本目标无关）。
            window.Window.SetContentSize(new CGSize(700, 480));
            await Task.Delay(250);
            window.Photo.FitToView();
            await SelectAndWaitAsync(window, first);
            await SelectAndWaitAsync(window, second);
            var cached = BitmapLoader.TryGetCached(first.File.StorageId.Value, ImageSizeClass.Proxy)
                ?? BitmapLoader.TryGetCached(first.File.StorageId.Value, ImageSizeClass.Full)
                ?? throw new InvalidOperationException("STATE-01 回归要求切走后的上一张仍留在缓存中");
            bool sawNull = false;
            bool sawLoading = false;
            void OnSwitchState()
            {
                if (window.Session.Image == null) sawNull = true;
                if (window.Session.IsLoadingVisible) sawLoading = true;
            }
            window.Session.Changed += OnSwitchState;
            int generation = window.Session.Generation;
            try
            {
                // Mac 宿主在 CurrentFile 变更里同步调用 Session.SetFile，因此赋值返回即可核对"返回瞬间"的状态。
                window.Main.CurrentFile = first;
                if (window.Session.Generation != generation + 1) throw new InvalidOperationException("缓存命中切图未推进展示会话代际");
                if (!ReferenceEquals(window.Session.Image, cached))
                    throw new InvalidOperationException($"缓存命中切图未在 SetFile 返回时换上缓存产物：image={Describe(window.Session.Image)} proxy={window.Session.IsProxy} cached={Describe(cached)} target={BitmapLoader.ProxyFitTarget} fullCached={BitmapLoader.TryGetCached(first.File.StorageId.Value, ImageSizeClass.Full) != null}");
                if (window.Photo.DisplayedGeneration != window.Session.Generation)
                    throw new InvalidOperationException("宿主未按切图语义认到缓存命中切图");
                if (!window.Photo.IsFit) throw new InvalidOperationException("缓存命中切图没有保持适应态");
            }
            finally { window.Session.Changed -= OnSwitchState; }
            if (sawNull) throw new InvalidOperationException("STATE-01 保留前一张期间主图出现空帧");
            if (sawLoading) throw new InvalidOperationException("STATE-01 保留前一张期间出现了加载提示");
            observations.Add($"PASS STATE-01 keep-previous: {first.Name} cut in from cache at generation {window.Session.Generation} (same source size/orientation as {second.Name}) with no null frame, no loading hint, viewport still fit");

            // 黑屏加载路径：移除两档展示缓存，切图必须清空旧图且在 status.loading.delay 门槛前不显示加载提示。
            BitmapLoader.RemoveCached(second.File.StorageId.Value, ImageSizeClass.Full);
            BitmapLoader.RemoveCached(second.File.StorageId.Value, ImageSizeClass.Proxy);
            bool cleared = false;
            void OnCleared()
            {
                if (window.Session.Image == null) cleared = true;
            }
            window.Session.Changed += OnCleared;
            try { window.Main.CurrentFile = second; }
            finally { window.Session.Changed -= OnCleared; }
            if (!cleared || window.Session.Image != null) throw new InvalidOperationException("缓存移除后的切图未清空旧图（应为 STATE-01 黑屏加载）");
            if (window.Session.IsLoadingVisible) throw new InvalidOperationException("黑屏加载路径的加载提示必须等 status.loading.delay 门槛");
            await WaitAsync(() => window.Session.Image != null, "缓存移除后重新解码出图");
            observations.Add($"PASS STATE-01 black-load: {second.Name} cleared the old photo after its display cache was removed and reloaded without early loading hint");

            // 小图：适应区在物理像素上不小于源图时无需缩解码，源分辨率产物即满足该代理目标，
            // 切回必须命中缓存且不经过空帧。适应区目标按主图适应区算，这里先放大窗口让该前置条件成立。
            window.Window.SetContentSize(new CGSize(1100, 780));
            await Task.Delay(300);
            await SelectAndWaitAsync(window, smallFirst);
            await SelectAndWaitAsync(window, smallSecond);
            var smallCached = BitmapLoader.TryGetCached(smallFirst.File.StorageId.Value, ImageSizeClass.Proxy)
                ?? BitmapLoader.TryGetCached(smallFirst.File.StorageId.Value, ImageSizeClass.Full)
                ?? throw new InvalidOperationException("小图的源分辨率产物未留在缓存中");
            var smallFitBox = BitmapLoader.ProxyFitTarget;
            if (smallFitBox.ResolveMaxLongEdge(smallCached.SourceWidth, smallCached.SourceHeight, smallCached.Orientation) is { } smallLimit)
                throw new InvalidOperationException(
                    $"小图 {smallCached.SourceWidth}×{smallCached.SourceHeight}（方向 {smallCached.Orientation}）在适应区 {smallFitBox.Width}×{smallFitBox.Height} 下仍需缩到长边 {smallLimit}，"
                    + "无法证明源分辨率复用规则：主图适应区物理像素必须不小于该源图");
            sawNull = false;
            sawLoading = false;
            window.Session.Changed += OnSwitchState;
            generation = window.Session.Generation;
            try
            {
                window.Main.CurrentFile = smallFirst;
                if (window.Session.Generation != generation + 1) throw new InvalidOperationException("小图缓存命中切图未推进展示会话代际");
                if (!ReferenceEquals(window.Session.Image, smallCached))
                    throw new InvalidOperationException($"小图缓存命中切图未在 SetFile 返回时换上缓存产物：image={Describe(window.Session.Image)} cached={Describe(smallCached)} fit={smallFitBox.Width}x{smallFitBox.Height}");
                if (window.Photo.DisplayedGeneration != window.Session.Generation)
                    throw new InvalidOperationException("宿主未按切图语义认到小图缓存命中切图");
                if (!window.Photo.IsFit) throw new InvalidOperationException("小图缓存命中切图没有保持适应态");
            }
            finally { window.Session.Changed -= OnSwitchState; }
            if (sawNull) throw new InvalidOperationException("小图保留前一张期间主图出现空帧");
            if (sawLoading) throw new InvalidOperationException("小图保留前一张期间出现了加载提示");
            observations.Add($"PASS STATE-01 small-cache-hit: {smallFirst.Name} ({smallCached.Width}×{smallCached.Height}, source resolution inside fit area {smallFitBox.Width}×{smallFitBox.Height}) cut in from cache at generation {window.Session.Generation} with no null frame and no loading hint");
        }
        finally
        {
            // 回到进入时的文件夹与当前照片，后续几何/交互回归依赖原目录。
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(System.IO.Path.GetDirectoryName(entryPath)!));
            var restored = window.Main.FileVM.ThumbnailList.FilteredFiles.FirstOrDefault(file => file.File.StorageId == entryId);
            if (restored != null) window.Main.CurrentFile = restored;
            await Task.Delay(150);
        }
    }

    /// <summary>创建本套件自有的 STATE-01 素材：大图两份同分辨率副本 + 两张源尺寸可落在适应区内的小图副本（作者素材只读）。</summary>
    private static string PrepareStateLoadingFixtures()
    {
        string root = System.IO.Path.GetFullPath("artifacts/acceptance/native-p2-acceptance/state-loading-fixtures");
        Directory.CreateDirectory(root);
        foreach (string stale in Directory.GetFiles(root)) File.Delete(stale);
        string large = FixturePaths.Resolve("jpeg-large", "color-p3-large.jpg");
        if (!File.Exists(large)) throw new FileNotFoundException("STATE-01 回归缺少大图素材", large);
        File.Copy(large, System.IO.Path.Combine(root, "large-a.jpg"), true);
        File.Copy(large, System.IO.Path.Combine(root, "large-b.jpg"), true);
        string small = FixturePaths.Resolve("jpeg");
        File.Copy(System.IO.Path.Combine(small, "color-srgb.jpg"), System.IO.Path.Combine(root, "small-a.jpg"), true);
        File.Copy(System.IO.Path.Combine(small, "color-p3.jpg"), System.IO.Path.Combine(root, "small-b.jpg"), true);
        return root;
    }

    /// <summary>验收失败信息用的图像摘要（编码、尺寸与是否仍持有像素）。</summary>
    private static string Describe(DecodedImage? image)
        => image == null ? "null" : $"{image.Width}×{image.Height}/{image.Encoding}/px={image.Pixels.Length}/#{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(image)}";

    /// <summary>选中一张照片并等到该代际的产物真正上屏。</summary>
    private static async Task SelectAndWaitAsync(MacMainWindow window, ImageFile file)
    {
        window.Main.CurrentFile = file;
        int expected = window.Session.Generation;
        await WaitAsync(() => window.Session.Image != null && window.Session.Generation == expected, "主图出图 " + file.Name);
    }

    /// <summary>在真实卡片上点击并执行翻页/交换/排序/筛选，核对定位条件、动画中间帧与用户接管。</summary>
    private static async Task VerifyScrollInteractionsAsync(MacMainWindow window, List<string> observations)
    {
        var scroll = (MacFilmstripScrollView)window.FilmstripScroll;
        var files = window.Main.FileVM.ThumbnailList.FilteredFiles;
        scroll.ContentView.ScrollToPoint(CGPoint.Empty);
        scroll.ReflectScrolledClipView(scroll.ContentView);
        await Task.Delay(80);
        MacThumbnailItem card;
        var clickPath = NSIndexPath.FromItemSection(1, 0);
        card = window.Filmstrip.GetItem(clickPath) as MacThumbnailItem ?? throw new InvalidOperationException("点选回归缺少可见卡片");
        var location = card.View.ConvertPointToView(new CGPoint(15, 15), null);
        var cardWindowHit = window.Window.ContentView!.HitTest(location);
        if (cardWindowHit is NSPopUpButton or NSSegmentedControl or NSGlassEffectView)
            throw new InvalidOperationException($"卡片主体被筛选玻璃层抢占：{cardWindowHit.GetType().Name}");
        using var click = NSEvent.MouseEvent(NSEventType.LeftMouseDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
            window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("卡片鼠标事件创建失败");
        card.View.MouseDown(click);
        await Task.Delay(450);
        if (window.Main.CurrentFile != files[1] || AxisOffset(scroll) > 1)
            throw new InvalidOperationException("手动点选误触居中或未切图");
        window.Main.CurrentFile = files[^1];
        await Task.Delay(100);
        if (AxisOffset(scroll) > 1) throw new InvalidOperationException("普通 CurrentFile 赋值误触居中");
        window.Main.FileVM.ThumbnailList.ScrollToCurrent();
        double maximum = scroll.Horizontal ? (double)(window.Filmstrip.Frame.Width - scroll.ContentView.Bounds.Width)
            : (double)(window.Filmstrip.Frame.Height - scroll.ContentView.Bounds.Height);
        await Task.Delay(100);
        double intermediate = AxisOffset(scroll);
        if (!NSWorkspace.SharedWorkspace.AccessibilityDisplayShouldReduceMotion && (intermediate <= 1 || intermediate >= maximum - 1))
            throw new InvalidOperationException("居中没有产生动画中间帧");
        await Task.Delay(350);
        if (Math.Abs(AxisOffset(scroll) - maximum) > 1) throw new InvalidOperationException("动画终点未受首尾边界约束");
        window.Execute("Exchange");
        await WaitScrollSettledAsync(scroll);
        await Task.Delay(80);
        if (window.Main.CurrentFile != files[1] || Math.Abs(AxisOffset(scroll) - maximum) > 1)
            throw new InvalidOperationException("切换上一张误触居中");
        window.Execute("Next");
        await WaitScrollSettledAsync(scroll);
        await Task.Delay(80);
        if (window.Main.CurrentFile != files[2] || AxisOffset(scroll) >= maximum - 1)
            throw new InvalidOperationException($"下一张命令未主动定位：offset={AxisOffset(scroll)}, maximum={maximum}");

        window.Main.CurrentFile = files[^1];
        window.Main.FileVM.ThumbnailList.ScrollToCurrent();
        await Task.Delay(60);
        using var wheel = new CGEvent(null, CGScrollEventUnit.Line, [1]);
        using var nativeWheel = NSEvent.Create(wheel) ?? throw new InvalidOperationException("动画接管滚轮创建失败");
        scroll.ScrollWheel(nativeWheel);
        if (scroll.IsAnimating) throw new InvalidOperationException("手动滚动未取消居中动画");
        await Task.Delay(450);
        double interrupted = AxisOffset(scroll);
        await Task.Delay(450);
        if (Math.Abs(AxisOffset(scroll) - interrupted) > 1)
            throw new InvalidOperationException($"手动滚动稳定后位置继续变化：before={interrupted}, after={AxisOffset(scroll)}, animating={scroll.IsAnimating}");

        scroll.ContentView.ScrollToPoint(CGPoint.Empty);
        scroll.ReflectScrolledClipView(scroll.ContentView);
        await Task.Delay(80);
        var interruptPath = NSIndexPath.FromItemSection(1, 0);
        card = window.Filmstrip.GetItem(interruptPath) as MacThumbnailItem ?? throw new InvalidOperationException("接管回归缺少可见卡片");
        window.Main.FileVM.ThumbnailList.ScrollToCurrent();
        card.View.MouseDown(click);
        await Task.Delay(450);
        if (AxisOffset(scroll) > 1 || window.Main.CurrentFile != files[1])
            throw new InvalidOperationException("点选未撤销排队中的居中请求");

        window.Main.CurrentFile = files[^1];
        window.Main.FileVM.ThumbnailList.ScrollToCurrent();
        await Task.Delay(80);
        window.Main.CurrentFile = files[0];
        window.Main.FileVM.ThumbnailList.ScrollToCurrent();
        await WaitScrollSettledAsync(scroll);
        if (AxisOffset(scroll) > 1) throw new InvalidOperationException($"连续定位未以最后请求为准：offset={AxisOffset(scroll)}, animating={scroll.IsAnimating}");

        double ExpectedCurrentOffset()
        {
            var currentFiles = window.Main.FileVM.ThumbnailList.FilteredFiles;
            var currentIndex = currentFiles.IndexOf(window.Main.CurrentFile!);
            if (currentIndex < 0) throw new InvalidOperationException("当前项不在筛选结果中");
            var path = NSIndexPath.FromItemSection(currentIndex, 0);
            var frame = window.Filmstrip.CollectionViewLayout!.GetLayoutAttributesForItem(path)?.Frame
                ?? throw new InvalidOperationException("当前项几何缺失");
            var center = scroll.Horizontal
                ? (double)(frame.X + (frame.Width - scroll.ContentView.Bounds.Width) / 2)
                : (double)(frame.Y + (frame.Height - scroll.ContentView.Bounds.Height) / 2);
            // 按筛选后的文档长度核对滚动边界。
            double currentMaximum = scroll.Horizontal
                ? (double)(window.Filmstrip.Frame.Width - scroll.ContentView.Bounds.Width)
                : (double)(window.Filmstrip.Frame.Height - scroll.ContentView.Bounds.Height);
            return Math.Clamp(center, 0, Math.Max(0, currentMaximum));
        }

        async Task VerifyProjectionLocateAsync(string operation)
        {
            await WaitScrollSettledAsync(scroll);
            await Task.Delay(80);
            var expected = ExpectedCurrentOffset();
            if (Math.Abs(AxisOffset(scroll) - expected) > 1)
                throw new InvalidOperationException($"{operation}后未定位当前项：offset={AxisOffset(scroll):0.##}, expected={expected:0.##}");
        }

        window.Main.CurrentFile = files[files.Count / 2];
        var filter = window.Main.FileVM.FilterBar;
        SortOrder original = filter.SortOrder;
        filter.SortOrder = original == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending;
        await VerifyProjectionLocateAsync("排序");
        filter.SortOrder = original;
        await VerifyProjectionLocateAsync("恢复排序");
        filter.SelectedRatingFilters = new HashSet<string>(["None"], StringComparer.Ordinal);
        await VerifyProjectionLocateAsync("筛选");
        filter.SelectedRatingFilters = new HashSet<string>(StringComparer.Ordinal);
        await VerifyProjectionLocateAsync("恢复筛选");
        window.Main.CurrentFile = window.Main.FileVM.ThumbnailList.FilteredFiles[^1];
        observations.Add($"{window.Main.Settings.LayoutMode}/{original}: card click, ordinary selection and exchange preserve offset; sort/filter center current; explicit navigation animates (intermediate={intermediate:0.##}, endpoint={maximum:0.##}); wheel/click cancel; latest request wins");
    }

    /// <summary>
    /// FILM-05：在自有延迟加载素材目录（两张自有好图副本 + 一个故意不可解码的坏文件）上核对卡片身份与几何不等解码、
    /// 滚动不等解码、坏文件仍可选为主图且不呈现伪造图像；作者照片全程只读，收尾还原进入本检查前的目录与当前照片。
    /// </summary>
    private static async Task VerifyLazyCardDecodingAsync(MacMainWindow window, List<string> observations)
    {
        var thumbnailList = window.Main.FileVM.ThumbnailList;
        var entryFile = window.Main.CurrentFile ?? throw new InvalidOperationException("延迟加载回归缺少进入时的当前照片");
        string entryPath = entryFile.File.RequireLocalPath();
        var entryId = entryFile.File.StorageId;
        var entrySize = window.Window.ContentView!.Bounds.Size;
        bool entryThumbnailVisible = window.Main.IsThumbnailViewVisible;
        string root = PrepareLazyFixtures();
        try
        {
            // 打开目录时先收起胶片栏，避免可见卡片的缩略图在打开返回前就解码完；随后立刻展开并取“仍在异步解码”的证据。
            window.Main.IsThumbnailViewVisible = false;
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            window.Main.IsThumbnailViewVisible = true;
            var files = thumbnailList.FilteredFiles;
            if (files.Count != 3) throw new InvalidOperationException($"延迟加载素材项目数错误：{files.Count}");
            var goods = files.Where(file => !file.Name.StartsWith("broken", StringComparison.Ordinal)).ToArray();
            if (goods.Length != 2 || files.Any(file => string.IsNullOrEmpty(file.Name))) throw new InvalidOperationException("延迟加载素材身份不完整");
            bool stillDecoding = thumbnailList.IsThumbnailLoadingBusy();
            if (!stillDecoding && !goods.Any(file => file.Thumbnail == null))
                throw new InvalidOperationException("打开目录后缩略图已全部解码，无法证明卡片身份与几何不等待解码");
            var cards = new MacThumbnailItem[files.Count];
            for (int index = 0; index < files.Count; index++) cards[index] = await WaitForIndexCardAsync(window, index, files[index]);
            foreach (var card in cards)
            {
                if (card.View.Hidden || card.View.Superview != window.Filmstrip)
                    throw new InvalidOperationException("延迟加载阶段出现未挂载或被隐藏的卡片");
                if (!CardLabels(card).Contains(card.BoundFile!.DisplayName))
                    throw new InvalidOperationException($"卡片未显示业务身份：{card.BoundFile.Name}");
            }
            observations.Add($"list identity/count={files.Count} and all visible cards usable with names while the good thumbnails are still decoding (busy={stillDecoding})");

            await WaitAsync(() => goods.All(file => file.Thumbnail != null), "好图缩略图异步补齐");
            await WaitAsync(() => goods.All(file => file.PhotoDate != null), "好图日期就绪");
            if (!thumbnailList.FilteredFiles.SequenceEqual(files))
                throw new InvalidOperationException("后台评级阶段改变了业务列表顺序，无法按索引核对卡片");
            foreach (var card in cards)
                if (CardLabels(card).Count < 2) throw new InvalidOperationException($"卡片缺少文件名或第二行日期：{card.BoundFile!.Name}");
            observations.Add($"good thumbnails and card name/date arrive asynchronously for {string.Join("/", goods.Select(file => file.Name))}");

            // 视口小于全部卡片时滚一下：立刻核对可见卡片身份，不需要等待任何解码。
            // 视口必须短于“筛选带 + 两张卡”，滚动后可见集合才会真正换人；全高列表把全部卡片纳入可见区时无法证明重绑。
            window.Window.SetContentSize(new CGSize(700, 300));
            await Task.Delay(150);
            var scroll = (MacFilmstripScrollView)window.FilmstripScroll;
            double extent = (double)(window.Filmstrip.Frame.Height - scroll.ContentView.Bounds.Height);
            if (extent <= 1) throw new InvalidOperationException($"延迟加载素材在竖排下未产生滚动范围：{extent}");
            var beforeScroll = GeometricVisibleIndexes(window);
            scroll.ContentView.ScrollToPoint(new CGPoint(0, extent));
            scroll.ReflectScrolledClipView(scroll.ContentView);
            await Task.Delay(40);
            window.Filmstrip.LayoutSubtreeIfNeeded();
            if (AxisOffset(scroll) <= 1) throw new InvalidOperationException("延迟加载素材的滚动没有发生");
            var visible = GeometricVisibleIndexes(window);
            if (!visible.Except(beforeScroll).Any())
                throw new InvalidOperationException($"滚动后可见卡片没有变化，无法核对滚动不等解码：offset={AxisOffset(scroll):0.##}, extent={extent:0.##}, clip={scroll.ContentView.Bounds}, before=[{string.Join(",", beforeScroll.Order())}], after=[{string.Join(",", visible.Order())}]");
            VerifyVisibleCards(window, "lazy-fixtures/manual-scroll");
            foreach (int index in visible)
                if (!CardLabels(cards[index]).Contains(files[index].DisplayName))
                    throw new InvalidOperationException($"滚动后卡片未保留业务身份：{files[index].Name}");
            observations.Add($"scrolling rebinds visible cards to their business identity immediately (visible=[{string.Join(",", visible.Order())}], offset={AxisOffset(scroll):0.##})");

            // 点坏文件卡片：身份保留、不崩、不呈现伪造图像；再点好图卡片：主图正常出图。
            var broken = files.Single(file => file.Name.StartsWith("broken", StringComparison.Ordinal));
            int brokenIndex = files.IndexOf(broken);
            int goodIndex = files.IndexOf(goods[0]);
            scroll.ContentView.ScrollToPoint(CGPoint.Empty);
            scroll.ReflectScrolledClipView(scroll.ContentView);
            await Task.Delay(60);
            await ClickCardAsync(window, await WaitForIndexCardAsync(window, brokenIndex, broken));
            if (!ReferenceEquals(window.Main.CurrentFile, broken)) throw new InvalidOperationException("坏文件卡片未保留业务身份为当前照片");
            await WaitAsync(() => window.Session.Error.Length > 0, "坏文件解码失败可见");
            if (window.Session.Image != null) throw new InvalidOperationException("坏文件在真实读图路径下呈现了伪造图像");
            observations.Add($"undecodable card stays selectable as the current photo and reports '{window.Session.Error}' without a fabricated image");

            await ClickCardAsync(window, await WaitForIndexCardAsync(window, goodIndex, goods[0]));
            if (!ReferenceEquals(window.Main.CurrentFile, goods[0])) throw new InvalidOperationException("好图卡片未切回主图身份");
            await WaitAsync(() => window.Session.Image != null && window.Session.Error.Length == 0, "好图主图出图");
            observations.Add($"{goods[0].Name} still shows the main photo after the undecodable card");
        }
        finally
        {
            window.Window.SetContentSize(entrySize);
            window.Main.IsThumbnailViewVisible = entryThumbnailVisible;
            if (window.Main.CurrentFile?.File.StorageId != entryId) await window.Main.FolderVM.OpenImageAsync(new LocalFileRef(entryPath));
            await Task.Delay(150);
        }
    }

    /// <summary>创建/刷新本套件自有的延迟加载素材目录：两张自有好图副本加一个故意不可解码的坏文件（幂等，作者照片只读）。</summary>
    private static string PrepareLazyFixtures()
    {
        string root = System.IO.Path.GetFullPath("artifacts/acceptance/native-p2-acceptance/filmstrip-lazy-fixtures");
        Directory.CreateDirectory(root);
        foreach (string stale in Directory.GetFiles(root)) File.Delete(stale);
        string sources = FixturePaths.Resolve("jpeg");
        File.Copy(System.IO.Path.Combine(sources, "color-srgb.jpg"), System.IO.Path.Combine(root, "color-srgb.jpg"), true);
        // 大图让缩略图解码真正留在异步队列里，避免小图在 OpenFolderAsync 返回前就解码完毕而失去观测窗口。
        File.Copy(FixturePaths.Resolve("jpeg-large", "color-p3-large.jpg"), System.IO.Path.Combine(root, "color-p3.jpg"), true);
        File.WriteAllBytes(System.IO.Path.Combine(root, "broken.jpg"),
            System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("PhotoViewer filmstrip broken fixture: not an image\n", 24))));
        return root;
    }

    /// <summary>在真实卡片上派发左键按下（与既有卡片点选回归同一路径）。</summary>
    private static async Task ClickCardAsync(MacMainWindow window, MacThumbnailItem card)
    {
        var location = card.View.ConvertPointToView(new CGPoint(15, 15), null);
        var cardWindowHit = window.Window.ContentView!.HitTest(location);
        if (cardWindowHit is NSPopUpButton or NSSegmentedControl or NSGlassEffectView)
            throw new InvalidOperationException($"卡片主体被筛选玻璃层抢占：{cardWindowHit.GetType().Name}");
        using var click = NSEvent.MouseEvent(NSEventType.LeftMouseDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
            window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("卡片鼠标事件创建失败");
        card.View.MouseDown(click);
        await Task.Delay(80);
    }

    /// <summary>按布局几何与当前裁剪区算出真正可见的业务索引（实例化集合可能多于几何可见项）。</summary>
    private static HashSet<int> GeometricVisibleIndexes(MacMainWindow window)
    {
        var clip = window.FilmstripScroll.ContentView.Bounds;
        return window.Filmstrip.CollectionViewLayout!.GetLayoutAttributesForElements(clip)
            .Where(attribute => attribute.IndexPath != null)
            .Where(attribute => { var intersect = CGRect.Intersect(attribute.Frame, clip); return intersect.Width > 1 && intersect.Height > 1; })
            .Select(attribute => (int)attribute.IndexPath!.Item)
            .ToHashSet();
    }

    /// <summary>等待指定业务索引的卡片真实建立并绑定到该身份。</summary>
    private static async Task<MacThumbnailItem> WaitForIndexCardAsync(MacMainWindow window, int index, ImageFile file)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            window.Filmstrip.LayoutSubtreeIfNeeded();
            var path = NSIndexPath.FromItemSection(index, 0);
            if (window.Filmstrip.GetItem(path) is MacThumbnailItem card && ReferenceEquals(card.BoundFile, file)) return card;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"胶片栏第 {index} 项（{file.Name}）卡片未建立");
            await Task.Delay(25);
        }
    }

    /// <summary>卡片当前显示的非空文字（文件名与第二行日期），隐藏的抖动徽标不计入。</summary>
    private static List<string> CardLabels(MacThumbnailItem card)
    {
        var labels = new List<string>();
        var pending = new Queue<NSView>([card.View]);
        while (pending.Count > 0)
            foreach (var subview in pending.Dequeue().Subviews)
            {
                if (subview is NSTextField field && !field.Hidden && !string.IsNullOrEmpty(field.StringValue)) labels.Add(field.StringValue);
                pending.Enqueue(subview);
            }
        return labels;
    }

    /// <summary>轮询等待真实状态并设定有限超时，失败不输出虚假的通过报告。</summary>
    private static async Task WaitAsync(Func<bool> condition, string name)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(name);
            await Task.Delay(25);
        }
    }

    /// <summary>等待胶片栏缓出动画结束并稳定。</summary>
    private static async Task WaitScrollSettledAsync(MacFilmstripScrollView scroll)
    {
        await Task.Delay(420);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (scroll.IsAnimating && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        await Task.Delay(30);
    }

    /// <summary>核对当前可见裁剪区内的每一张卡片均已实例化、挂载、未隐藏且 Frame 与布局属性严格一致（无空缺）。</summary>
    private static void VerifyVisibleCards(MacMainWindow window, string context)
    {
        var clip = window.FilmstripScroll.ContentView.Bounds;
        var files = window.Main.FileVM.ThumbnailList.FilteredFiles;
        var visibleIndexes = window.Filmstrip.IndexPathsForVisibleItems.ToArray<NSIndexPath>().Select(p => (int)p.Item).ToHashSet();
        var expectedAttrs = window.Filmstrip.CollectionViewLayout!.GetLayoutAttributesForElements(clip);
        foreach (var attr in expectedAttrs)
        {
            var intersect = CGRect.Intersect(attr.Frame, clip);
            if (intersect.IsEmpty || intersect.Width <= 1 || intersect.Height <= 1) continue;
            var indexPath = attr.IndexPath ?? throw new InvalidOperationException($"{context} 缺少 IndexPath");
            int itemIndex = (int)indexPath.Item;
            if (!visibleIndexes.Contains(itemIndex))
                throw new InvalidOperationException($"{context} 第 {itemIndex} 项未进入 IndexPathsForVisibleItems（出现空缺），visible=[{string.Join(",", visibleIndexes.Order())}], clip={clip}, frame={attr.Frame}");
            if (window.Filmstrip.GetItem(indexPath) is not MacThumbnailItem card)
                throw new InvalidOperationException($"{context} 第 {itemIndex} 项可见卡片未实例化（出现空缺），clip={clip}, frame={attr.Frame}");
            if (!ReferenceEquals(card.BoundFile, files[itemIndex]))
                throw new InvalidOperationException($"{context} 第 {itemIndex} 项可见卡片绑定文件错位");
            if (card.View.Superview != window.Filmstrip || card.View.Hidden)
                throw new InvalidOperationException($"{context} 第 {itemIndex} 项可见卡片未挂载或被隐藏");
            if (Math.Abs((double)(card.View.Frame.X - attr.Frame.X)) > .5 || Math.Abs((double)(card.View.Frame.Y - attr.Frame.Y)) > .5)
                throw new InvalidOperationException($"{context} 第 {itemIndex} 项可见卡片 Frame 错位：actual={card.View.Frame}, expected={attr.Frame}, clip={clip}");
            VerifyClearStarColor(card);
        }
    }

    /// <summary>FILM-05/RATING-04：冲突时 0 号槽位为警示三角 color.star.conflict；无冲突时未选中取 color.star.clear、选中卡取 color.film.card.selected.name。</summary>
    private static void VerifyClearStarColor(MacThumbnailItem card)
    {
        var clear = Descendants(card.View).OfType<NSButton>()
            .FirstOrDefault(button => button.ToolTip is "无星级" or "星级冲突");
        if (clear?.ContentTintColor == null) throw new InvalidOperationException("卡片缺少 0 号评分槽位");
        var color = clear.ContentTintColor;
        int red = (int)Math.Round((double)color.RedComponent * 255);
        int green = (int)Math.Round((double)color.GreenComponent * 255);
        int blue = (int)Math.Round((double)color.BlueComponent * 255);
        bool conflict = card.BoundFile?.HasRatingConflict == true;
        bool selected = card.BoundFile?.IsCurrent == true;
        uint token = conflict
            ? DesignTokens.ColorStarConflict
            : selected ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarClear;
        int expectedRed = (byte)(token >> 16), expectedGreen = (byte)(token >> 8), expectedBlue = (byte)token;
        if (red != expectedRed || green != expectedGreen || blue != expectedBlue)
            throw new InvalidOperationException($"0 号评分槽位颜色不是预期令牌：({red},{green},{blue})，冲突={conflict}，选中={selected}");
        if (conflict && !ReferenceEquals(clear.Image, MacSymbols.Get(MacSymbols.RatingConflict)))
            throw new InvalidOperationException("冲突卡片的 0 号槽位不是警示三角");
    }

    /// <summary>递归枚举视图树的后代。</summary>
    private static IEnumerable<NSView> Descendants(NSView view)
    {
        foreach (var child in view.Subviews)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    /// <summary>读取当前真实裁剪视口的滚动主轴位置。</summary>
    private static double AxisOffset(NSScrollView scroll)
        => scroll is MacFilmstripScrollView { Horizontal: true } ? (double)scroll.ContentView.Bounds.X : (double)scroll.ContentView.Bounds.Y;

    /// <summary>打开真实系统筛选菜单，以屏幕几何验证对齐、间距、图标与真实勾选，并核对星级多选与选择事件（FILTER-03/08）。</summary>
    private static async Task VerifyFilterMenusAsync(MacMainWindow window, List<string> observations)
    {
        var filter = window.Main.FileVM.FilterBar;
        var entryRatings = filter.SelectedRatingFilters;
        SortMode entryMode = filter.SortMode;
        bool capsule = window.FilterCapsuleMode;
        var views = capsule
            ? new NSView[] { window.FilterCapsuleButton }
            : [window.FilterSortButton, window.FilterOrderButton, window.FilterRatingButton];
        var menus = capsule
            ? [window.CapsuleFilterMenu]
            : new[] { window.SortFilterMenu, window.OrderFilterMenu, window.RatingFilterMenu };
        foreach (var view in views)
            if (view.Hidden) throw new InvalidOperationException("筛选入口被隐藏");
        for (int index = 0; index < menus.Length; index++)
        {
            var menu = menus[index];
            var view = views[index];
            var rect = view.Bounds;
            Exception? failure = null;
            bool inspected = false;
            var clickPoint = view.ConvertPointToView(new CGPoint(rect.GetMidX(), rect.GetMidY()), null);
            var filterHit = window.Window.ContentView!.HitTest(clickPoint);
            if (!ReferenceEquals(filterHit, view))
                throw new InvalidOperationException($"筛选区域未命中自身原生控件：{filterHit?.GetType().Name ?? "null"}");
            using var inspect = NSTimer.CreateTimer(.2, _ =>
            {
                try
                {
                    inspected = true;
                    var buttonFrame = window.Window.ConvertRectToScreen(view.ConvertRectToView(rect, null));
                    var menuFrame = menu.AccessibilityFrame;
                    if (menuFrame.Height <= 0 || Math.Abs((double)(menuFrame.X - buttonFrame.X)) > 1 || menuFrame.Width < buttonFrame.Width)
                        throw new InvalidOperationException($"筛选菜单与按钮未对齐：button={buttonFrame}, menu={menuFrame}");
                    double gap = (double)(buttonFrame.Y - menuFrame.Y - menuFrame.Height);
                    if (gap < 2 || gap > 8)
                        throw new InvalidOperationException($"筛选菜单垂直间距错误：gap={gap}, button={buttonFrame}, menu={menuFrame}");
                    VerifyFilterMenuItems(window, menu, index, capsule);
                    string badges = string.Join("/", menu.Items
                        .Where(item => !item.Hidden && !item.IsSeparatorItem && item.Badge is not null)
                        .Select(item => $"{item.Title}={item.Badge!.StringValue}"));
                    observations.Add($"filter menu {menu.Title}: button={buttonFrame}, menu={menuFrame}, gap={gap}; icons and real checkmarks retained; ratingsReady={window.Main.FileVM.FilterBar.AreRatingsLoaded}, badges=[{badges}]");
                }
                catch (Exception exception) { failure = exception; }
                finally
                {
                    menu.CancelTracking();
                    using var release = NSEvent.MouseEvent(NSEventType.LeftMouseUp, clickPoint, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                        window.Window.WindowNumber, null!, 1, 1, 0) ?? throw new InvalidOperationException("筛选鼠标释放事件创建失败");
                    NSApplication.SharedApplication.PostEvent(release, false);
                }
            });
            NSRunLoop.Main.AddTimer(inspect, NSRunLoopMode.Common);
            using (var click = NSEvent.MouseEvent(NSEventType.LeftMouseDown, clickPoint, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("筛选鼠标事件创建失败"))
                ((NSPopUpButton)view).MouseDown(click);
            if (failure != null) throw failure;
            if (!inspected) throw new InvalidOperationException("筛选胶囊动作未打开系统菜单");
        }

        NSMenuItem Item(string title) => menus.SelectMany(menu => menu.Items)
            .First(item => !item.Hidden && item.Title == title);
        void Invoke(NSMenuItem item)
        {
            if (item.Target is null || item.Action is null)
                throw new InvalidOperationException($"菜单项丢失 target/action：{item.Title}");
            item.Target.PerformSelector(item.Action, item);
        }
        string RatingTitle(string key) => filter.RatingFilters.First(option => option.Key == key).DisplayName;
        string QuickTitle(string key) => filter.DesktopRatingQuickFilters.First(option => option.Key == key).DisplayName;
        void RequireSelected(string[] keys, string context)
        {
            if (!filter.SelectedRatingFilters.SetEquals(keys))
                throw new InvalidOperationException($"{context}：{string.Join(",", filter.SelectedRatingFilters)}");
        }
        void RequireChecks(string? quickKey, string[] multiKeys)
        {
            foreach (var quick in filter.DesktopRatingQuickFilters)
            {
                var item = Item(quick.DisplayName);
                if ((item.State == NSCellStateValue.On) != (quick.Key == quickKey))
                    throw new InvalidOperationException($"快捷项勾选错误：{quick.DisplayName}, state={item.State}, expected={quick.Key == quickKey}");
            }
            foreach (var multi in filter.DesktopRatingMultiFilters)
            {
                var item = Item(multi.DisplayName);
                if ((item.State == NSCellStateValue.On) != multiKeys.Contains(multi.Key))
                    throw new InvalidOperationException($"多选项勾选错误：{multi.DisplayName}, state={item.State}");
            }
        }

        filter.SelectedRatingFilters = new HashSet<string>(["Eq3"], StringComparer.Ordinal);
        await Task.Delay(80);
        Invoke(Item(RatingTitle("Eq4")));
        await Task.Delay(80);
        if (!filter.SelectedRatingFilters.SetEquals(["Eq3", "Eq4"]))
            throw new InvalidOperationException($"星级多选未按并集更新：{string.Join(",", filter.SelectedRatingFilters)}");
        if (filter.RatingFilterLabel != "多选")
            throw new InvalidOperationException($"星级多选标题不是「多选」：{filter.RatingFilterLabel}");
        if (window.FilterRatingEntryText != "多选")
            throw new InvalidOperationException($"星级入口未显示「多选」：{window.FilterRatingEntryText}");
        RequireChecks(null, ["Eq3", "Eq4"]);
        string expectedCount = $"{filter.FilteredCount}张";
        if (window.FilteredCountText != expectedCount)
            throw new InvalidOperationException($"星级入口张数未同步：{window.FilteredCountText}, expected={expectedCount}");
        string accessibility = ((NSView)window.FilterRatingButton).AccessibilityValue?.ToString() ?? string.Empty;
        if (!accessibility.Contains(filter.RatingFilterSelectionText, StringComparison.Ordinal)
            || !accessibility.Contains(expectedCount, StringComparison.Ordinal))
            throw new InvalidOperationException($"星级胶囊读屏值未包含完整条件与张数：{accessibility}");

        // FILTER-03：快捷区组内互斥，点选即以对应集合覆盖多选区。
        Invoke(Item(QuickTitle("Gte3")));
        await Task.Delay(80);
        RequireSelected(["Eq3", "Eq4", "Eq5"], "快捷「三星以上」未覆盖多选区");
        RequireChecks("Gte3", ["Eq3", "Eq4", "Eq5"]);
        if (window.FilterRatingEntryText != "三星以上")
            throw new InvalidOperationException($"星级入口未显示「三星以上」：{window.FilterRatingEntryText}");
        if (filter.RatingFilterLabel != "三星以上")
            throw new InvalidOperationException($"星级快捷标题不是「三星以上」：{filter.RatingFilterLabel}");
        var quickItem = Item("三星以上");
        string? quickBadge = filter.GetDisplayRatingFilterCount("Gte3")?.ToString(CultureInfo.InvariantCulture);
        if (quickBadge != quickItem.Badge?.StringValue)
            throw new InvalidOperationException($"快捷项张数不符：{quickItem.Badge?.StringValue}, expected={quickBadge}");

        // 多选集合偏离快捷语义时取消快捷勾选；恢复相同集合后重新勾选。
        Invoke(Item(RatingTitle("Eq5")));
        await Task.Delay(80);
        RequireSelected(["Eq3", "Eq4"], "取消多选项后条件错误");
        RequireChecks(null, ["Eq3", "Eq4"]);
        if (window.FilterRatingEntryText != "多选")
            throw new InvalidOperationException($"多选变动后入口未显示「多选」：{window.FilterRatingEntryText}");
        Invoke(Item(RatingTitle("Eq5")));
        await Task.Delay(80);
        RequireSelected(["Eq3", "Eq4", "Eq5"], "恢复多选项后条件错误");
        RequireChecks("Gte3", ["Eq3", "Eq4", "Eq5"]);
        if (window.FilterRatingEntryText != "三星以上")
            throw new InvalidOperationException($"恢复快捷集合后入口未显示「三星以上」：{window.FilterRatingEntryText}");

        // 快捷项再次覆盖：四星以上只保留四星与五星。
        Invoke(Item(QuickTitle("Gte4")));
        await Task.Delay(80);
        RequireSelected(["Eq4", "Eq5"], "快捷「四星以上」未覆盖多选区");
        RequireChecks("Gte4", ["Eq4", "Eq5"]);
        if (window.FilterRatingEntryText != "四星以上")
            throw new InvalidOperationException($"星级入口未显示「四星以上」：{window.FilterRatingEntryText}");

        Invoke(Item(RatingTitle("Eq4")));
        Invoke(Item(RatingTitle("Eq5")));
        await Task.Delay(80);
        if (filter.SelectedRatingFilters.Count != 0 || filter.RatingFilterLabel != "全部")
            throw new InvalidOperationException($"取消全部星级条件后未回到「全部」：{filter.RatingFilterLabel}");
        RequireChecks(PhotoListProjection.AllRatings, []);

        var expectedMode = (SortMode)filter.SortModes[1].Value;
        Invoke(Item(filter.SortModes[1].DisplayName));
        if (filter.SortMode != expectedMode)
            throw new InvalidOperationException($"原生菜单选择未更新排序方式：mode={filter.SortMode}, expected={expectedMode}");
        filter.SortMode = entryMode;
        filter.SelectedRatingFilters = entryRatings;
        observations.Add("native segmented/capsule menu target/action updates shared sort mode; rating quick group overrides the multi-select union, multi changes clear/restore the quick check, and clearing all returns to 全部");
    }

    /// <summary>核对筛选菜单的条目数、语义图标、真实勾选与星级条件张数；星级菜单为快捷区 + 分隔线 + 多选区。</summary>
    private static void VerifyFilterMenuItems(MacMainWindow window, NSMenu menu, int group, bool capsule)
    {
        var filter = window.Main.FileVM.FilterBar;
        int ratingSection = filter.DesktopRatingQuickFilters.Count + 1 + filter.DesktopRatingMultiFilters.Count;
        int expectedCount = capsule
            ? filter.SortModes.Count + filter.SortOrders.Count + ratingSection + 2
            : group switch { 0 => filter.SortModes.Count, 1 => filter.SortOrders.Count, _ => ratingSection };
        if (menu.Items.Length != expectedCount)
            throw new InvalidOperationException($"筛选菜单条目数错误：{menu.Items.Length}, expected={expectedCount}");
        // 第三项为右端仅数字张数：排序方式与排序方向不显示，星级快捷区与多选区按就绪态与共享计数取数字。
        var expected = new Dictionary<string, (bool Checked, string Symbol, string? Badge)>(StringComparer.Ordinal);
        void AddSort()
        {
            foreach (var option in filter.SortModes)
                expected[option.DisplayName] = (filter.SortMode == (SortMode)option.Value, AppleSymbolNames.Filter.ForSortMode((SortMode)option.Value), null);
        }
        void AddOrder()
        {
            foreach (var option in filter.SortOrders)
                expected[option.DisplayName] = (filter.SortOrder == (SortOrder)option.Value, AppleSymbolNames.Filter.ForSortOrder((SortOrder)option.Value), null);
        }
        void AddRating()
        {
            // FILTER-03/04：快捷区（全部、一星以上–四星以上）与多选区（无星级、一星–五星、已拒绝、星级冲突）共用张数口径。
            foreach (var option in filter.DesktopRatingQuickFilters)
                AddRatingEntry(option.DisplayName, option.Key);
            foreach (var option in filter.DesktopRatingMultiFilters)
                AddRatingEntry(option.DisplayName, option.Key);

            void AddRatingEntry(string title, string key)
            {
                int? count = filter.GetDisplayRatingFilterCount(key);
                expected[title] = (filter.IsRatingFilterSelected(key),
                    AppleSymbolNames.Filter.ForRatingFilter(key),
                    count?.ToString(CultureInfo.InvariantCulture));
            }
        }
        void RequireMenuTitle(NSMenu target, int index, string? expectedTitle)
        {
            if (index >= target.Items.Length)
                throw new InvalidOperationException($"星级菜单条目数不足，缺少第 {index} 项");
            var entry = target.Items[index];
            if (expectedTitle is null)
            {
                if (!entry.IsSeparatorItem)
                    throw new InvalidOperationException($"星级菜单快捷区与多选区之间缺少分隔线：{entry.Title}");
            }
            else if (entry.IsSeparatorItem || entry.Title != expectedTitle)
            {
                throw new InvalidOperationException($"星级菜单第 {index} 项不是「{expectedTitle}」：{entry.Title}");
            }
        }
        if (capsule) { AddSort(); AddOrder(); AddRating(); }
        else if (group == 0) AddSort();
        else if (group == 1) AddOrder();
        else AddRating();
        if (capsule || group == 2)
        {
            // FILTER-03：快捷区 5 项 + 分隔线 + 多选区 8 项，固定顺序不可交错。
            int start = capsule
                ? filter.SortModes.Count + 1 + filter.SortOrders.Count + 1
                : 0;
            for (int index = 0; index < filter.DesktopRatingQuickFilters.Count; index++)
                RequireMenuTitle(menu, start + index, filter.DesktopRatingQuickFilters[index].DisplayName);
            RequireMenuTitle(menu, start + filter.DesktopRatingQuickFilters.Count, null);
            int multiStart = start + filter.DesktopRatingQuickFilters.Count + 1;
            for (int index = 0; index < filter.DesktopRatingMultiFilters.Count; index++)
                RequireMenuTitle(menu, multiStart + index, filter.DesktopRatingMultiFilters[index].DisplayName);
        }
        int visible = 0;
        foreach (var item in menu.Items)
        {
            if (item.Hidden || item.IsSeparatorItem) continue;
            visible++;
            if (!expected.TryGetValue(item.Title, out var wanted))
                throw new InvalidOperationException($"筛选菜单出现未登记选项：{item.Title}");
            if ((item.State == NSCellStateValue.On) != wanted.Checked)
                throw new InvalidOperationException($"筛选菜单勾选错误：{item.Title}, state={item.State}, expected={wanted.Checked}");
            if (!item.Enabled)
                throw new InvalidOperationException($"筛选菜单选项被误禁用：{item.Title}");
            if (!ReferenceEquals(item.Image, MacSymbols.Get(wanted.Symbol)))
                throw new InvalidOperationException($"筛选菜单图标不是共享符号：{item.Title}");
            var badge = item.Badge;
            if (wanted.Badge is null)
            {
                if (badge is not null)
                    throw new InvalidOperationException($"筛选菜单选项不应显示张数：{item.Title}, badge={badge.StringValue}");
                continue;
            }
            if (badge is null)
                throw new InvalidOperationException($"星级条件缺少张数（星级就绪={filter.AreRatingsLoaded}）：{item.Title}");
            // 只允许纯数字：不带「张」、不用千分位或空格，0 照常显示。
            string shown = badge.StringValue ?? string.Empty;
            if (shown != wanted.Badge || shown.Length == 0 || shown.Any(character => !char.IsAsciiDigit(character)))
                throw new InvalidOperationException($"星级条件张数不是纯数字：{item.Title}, badge={shown}, expected={wanted.Badge}");
        }
        if (visible != expected.Count)
            throw new InvalidOperationException($"筛选菜单可见选项数错误：{visible}, expected={expected.Count}");
    }
}
