using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Tools;
#if PHOTOVIEWER_DINO
using DiagnosticViewModel = PhotoViewer.ViewModels.Tools.DinoDebugViewModel;
#else
using DiagnosticViewModel = PhotoViewer.ViewModels.Tools.CvDebugViewModel;
#endif

namespace PhotoViewer.Mac.Native;

internal static class NativeToolsAcceptance
{
    private static string DiagnosticStatus(ToolsViewModel tools)
    {
#if PHOTOVIEWER_DINO
        return tools.DinoPresenter.Status;
#else
        return tools.CvPresenter.Status;
#endif
    }

    private static bool DiagnosticBusy(ToolsViewModel tools)
    {
#if PHOTOVIEWER_DINO
        return tools.DinoPresenter.IsBusy;
#else
        return tools.CvPresenter.IsBusy;
#endif
    }

    private static bool DiagnosticHasThumbnail(ToolsViewModel tools)
    {
#if PHOTOVIEWER_DINO
        return tools.DinoPresenter.ThumbnailTile.Source != null;
#else
        return tools.CvPresenter.ThumbnailTile.Source != null;
#endif
    }

    internal static async Task RunAsync(MacMainWindow window, string output)
    {
        var checks = new List<string>();
        var main = window.Main;
        var tools = main.Tools;
        try
        {
            if (MacToolsWindowRegistry.Current != null) throw new InvalidOperationException("工具窗口未懒创建");
            NativeWindowPresenter.ShowOrActivateToolsWindow(tools);
            await WaitAsync(() => MacToolsWindowRegistry.Current is { IsOpen: true }, "工具窗口显示");
            var host = MacToolsWindowRegistry.Current!;
            var content = host.Window.ContentView!;
            if (host.Window.Appearance?.Name != NSAppearance.NameDarkAqua || host.Window.Title != "工具")
                throw new InvalidOperationException($"工具窗口标题或深色外观异常: title={host.Window.Title} appearance={host.Window.Appearance?.Name}");
            if (Math.Abs((double)content.Bounds.Width - 880) > 2 || Math.Abs((double)content.Bounds.Height - 720) > 2)
                throw new InvalidOperationException($"工具窗口内容尺寸异常：{content.Bounds}");
            var controller = host.Window.ContentViewController;
            string controllerType = controller?.GetType().Name ?? string.Empty;
            string controllerClassName = controller?.Class?.Name ?? string.Empty;
            if (controller == null || !(controllerType.Contains("NSHostingController") || controllerClassName.Contains("NSHostingController")))
                throw new InvalidOperationException("工具窗口未使用 SwiftUI 宿主外壳");
            await WaitAsync(() => host.SelectedCategory == 0, "SwiftUI 侧栏默认选中 EXIF");
            if (Descendants(content).OfType<NSButton>().Any(button => button.Title == "返回"))
                throw new InvalidOperationException("Mac 工具窗口仍有首页返回");
            await WaitAsync(() => tools.CurrentTool is ExifDetailViewModel, "默认 EXIF 落点");
            checks.Add("window: lazy singleton, dark 880×720, unified toolbar, SwiftUI NSHostingController sidebar with three categories (EXIF / diagnostic / rating sync); default EXIF");

            await WaitAsync(() => tools.ExifDetail?.Groups is { Count: > 0 }, "EXIF 分组加载");
            int groups = tools.ExifDetail!.Groups!.Count;
            int tags = tools.ExifDetail.Groups.Sum(group => group.Tags.Count);
            var page = Descendants(content).OfType<MacExifDetailView>().Single();
            var exifTable = Descendants(page).OfType<NSTableView>().SingleOrDefault()
                ?? throw new InvalidOperationException("EXIF 页未使用表格承载");
            if (exifTable.HeaderView != null || exifTable.ColumnCount != 1 || exifTable.SelectionHighlightStyle != NSTableViewSelectionHighlightStyle.None)
                throw new InvalidOperationException("EXIF 表格不是无表头单列无选中高亮");
            int expectedRows = 1 + (tools.ExifDetail.IsLoading ? 1 : 0) + groups + tags;
            await WaitAsync(() => exifTable.RowCount == expectedRows, "EXIF 表格行数");
            checks.Add($"exif: {groups} groups / {tags} tags, single virtualized NSTableView ({expectedRows} rows)");
            {
                checks.Add(MeasureExif(page, host.Window, tools.ExifDetail, "jpg"));
                string arwPath = FixturePaths.Resolve("raw", "A7C01489.ARW");
                if (File.Exists(arwPath))
                {
                    var arwFile = new ImageFile(new LocalFileRef(arwPath));
                    var arw = new ExifDetailViewModel(arwFile);
                    await WaitAsync(() => arw.Groups is { Count: > 0 } && !arw.IsLoading, "大 EXIF 加载");
                    checks.Add(MeasureExif(page, host.Window, arw, "arw"));
                    page.Show(tools.ExifDetail);
                }
                else checks.Add("exif timing (arw): fixture missing " + arwPath);
            }

            {
                // SwiftUI 侧栏收尾可能再改一次详情栏宽度，宽度变化会按设计清掉现场选择框；先等宽度稳定再点击。
                await WaitStableAsync(() => (double)exifTable.Frame.Width, 0.5, 300, "EXIF 表格宽度稳定");
                var scroll = Descendants(page).OfType<NSScrollView>().First();
                scroll.ContentView.ScrollToPoint(CGPoint.Empty);
                scroll.ReflectScrolledClipView(scroll.ContentView);
                content.LayoutSubtreeIfNeeded();
                host.Window.DisplayIfNeeded();
                var tagCells = Descendants(exifTable).OfType<MacExifDetailView.ExifTagCellView>().ToArray();
                if (tagCells.Length == 0) throw new InvalidOperationException("EXIF 标签行未实例化");
                if (tagCells.Any(cell => Descendants(cell).OfType<NSTextField>().Any()))
                    throw new InvalidOperationException("EXIF 标签行仍有文本控件");
                var cell = tagCells.FirstOrDefault(candidate => candidate.Metadata != null && candidate.TextRect(MacExifDetailView.ExifTextColumn.Value).Width > 20)
                    ?? throw new InvalidOperationException("未找到可用于点击测试的 EXIF 值列");
                string expected = cell.Metadata!.Value;
                string? accessible = cell.AccessibilityValue?.ToString();
                if (string.IsNullOrEmpty(accessible) || !accessible.Contains(cell.Metadata.Name, StringComparison.Ordinal))
                    throw new InvalidOperationException("EXIF 标签行缺少无障碍文本值");
                var rect = cell.TextRect(MacExifDetailView.ExifTextColumn.Value);
                var point = cell.ConvertPointToView(new CGPoint((double)rect.GetMidX(), (double)rect.GetMidY()), null);
                using var down = NSEvent.MouseEvent(NSEventType.LeftMouseDown, point, 0, NSProcessInfo.ProcessInfo.SystemUptime, host.Window.WindowNumber, null!, 1, 1, 1)!;
                using var up = NSEvent.MouseEvent(NSEventType.LeftMouseUp, point, 0, NSProcessInfo.ProcessInfo.SystemUptime, host.Window.WindowNumber, null!, 1, 1, 1)!;
                NSApplication.SharedApplication.PostEvent(up, false);
                exifTable.MouseDown(down);
                await Task.Delay(200);
                var overlay = page.SelectionField ?? throw new InvalidOperationException("点击 EXIF 文本未生成可选覆盖框");
                if (overlay.StringValue != expected) throw new InvalidOperationException("覆盖框文本与标签值不一致");
                if (host.Window.FirstResponder != overlay.CurrentEditor || overlay.CurrentEditor == null)
                    throw new InvalidOperationException("覆盖框未成为当前编辑框");
                await SaveWindowAsync(host.Window, Path.Combine(output, "native-tools-exif-selection.png"));
                var pasteboard = NSPasteboard.GeneralPasteboard;
                var snapshot = new List<NSPasteboardItem>();
                foreach (var item in pasteboard.PasteboardItems ?? [])
                {
                    var copy = new NSPasteboardItem();
                    foreach (string type in item.Types)
                    {
                        var data = item.GetDataForType(type);
                        if (data != null) copy.SetDataForType(data, type);
                    }
                    snapshot.Add(copy);
                }
                overlay.SelectText(overlay);
                var editor = overlay.CurrentEditor as NSTextView;
                NSApplication.SharedApplication.SendAction(new ObjCRuntime.Selector("copy:"), editor, editor);
                await Task.Delay(150);
                string? copied = pasteboard.GetStringForType(NSPasteboardType.String.GetConstant()!);
                pasteboard.ClearContents();
                if (snapshot.Count > 0) pasteboard.WriteObjects(snapshot.ToArray());
                if (copied != expected) throw new InvalidOperationException($"EXIF 文本复制内容不符：{copied}");
                scroll.ContentView.ScrollToPoint(new CGPoint(0, Math.Max(0, (double)scroll.DocumentView!.Frame.Height)));
                scroll.ReflectScrolledClipView(scroll.ContentView);
                await Task.Delay(100);
                if (page.SelectionField != null) throw new InvalidOperationException("滚动出视口后覆盖框未移除");
                checks.Add($"selection: tag cells draw text without controls and expose AX value; click on value rect covers one shared selectable field ({expected.Length} chars), copy round-trips via pasteboard, overlay cleared on scroll");
            }

            ClickCategory(host, 1);
            await WaitAsync(() => tools.CurrentTool is DiagnosticViewModel && host.SelectedCategory == 1, "侧栏选择进入诊断");
            await WaitAsync(() => DiagnosticStatus(tools) == main.CurrentFile!.Name && DiagnosticHasThumbnail(tools), "诊断就绪", 180);
            var diagnostic = Descendants(content).OfType<MacDiagnosticView>().Single();
            var tiles = Descendants(diagnostic).OfType<MacDiagnosticTile>().ToArray();
#if PHOTOVIEWER_DINO
            const int expectedTiles = 5;
#else
            const int expectedTiles = 3;
#endif
            if (tiles.Length != expectedTiles) throw new InvalidOperationException($"诊断瓦片数不是 {expectedTiles}");
            double bottom = tiles.Max(tile => (double)tile.Frame.Bottom);
            if (diagnostic.RigidText.Frame.Y < bottom || !diagnostic.RigidText.Selectable || Math.Abs((double)diagnostic.RigidText.Frame.Width - ((double)diagnostic.RigidText.Superview!.Bounds.Width - 32)) > 1)
                throw new InvalidOperationException("诊断刚体文本非网格下方整宽可复制原生文本");
            var firstRow = tiles.Take(3).ToArray();
            if (firstRow.Any(tile => Math.Abs((double)(tile.Frame.Y - firstRow[0].Frame.Y)) > .5))
                throw new InvalidOperationException("诊断首行未保持三列上沿对齐");
#if PHOTOVIEWER_DINO
            var secondRow = tiles.Skip(3).ToArray();
            if (secondRow.Any(tile => Math.Abs((double)(tile.Frame.Y - secondRow[0].Frame.Y)) > .5))
                throw new InvalidOperationException("DINO 未保持 3+2 上沿对齐");
            await SaveWindowAsync(host.Window, Path.Combine(output, "native-tools-dino.png"));
#else
            await SaveWindowAsync(host.Window, Path.Combine(output, "native-tools-cv.png"));
#endif
            checks.Add($"diagnostic: SwiftUI sidebar selection, shared presenter ready, {expectedTiles} tiles and full-width selectable rigid text");
            var sameWindow = host.Window;
            window.ShowTools();
            await Task.Delay(150);
            if (host.Window != sameWindow || tools.CurrentTool is not DiagnosticViewModel) throw new InvalidOperationException("重复打开未保留工具页");
            window.ShowTools(0);
            await WaitAsync(() => tools.CurrentTool is ExifDetailViewModel && host.SelectedCategory == 0, "系统菜单直达 EXIF");
            window.ShowTools(1);
            await WaitAsync(() => tools.CurrentTool is DiagnosticViewModel && host.SelectedCategory == 1, "系统菜单直达 DINO");
            if (host.Window != sameWindow) throw new InvalidOperationException("系统工具菜单创建了重复窗口");
            checks.Add("menu entry: EXIF and DINO direct actions reuse the same tools window and select the requested category");
            ClickCategory(host, 0);
            await WaitAsync(() => tools.CurrentTool is ExifDetailViewModel && host.SelectedCategory == 0, "常驻侧栏切回 EXIF");
            {
                var scroll = Descendants(page).OfType<NSScrollView>().First();
                scroll.ContentView.ScrollToPoint(CGPoint.Empty);
                scroll.ReflectScrolledClipView(scroll.ContentView);
            }
            await SaveWindowAsync(host.Window, Path.Combine(output, "native-tools-exif.png"));
            ClickCategory(host, 1);
            await WaitAsync(() => tools.CurrentTool is DiagnosticViewModel && host.SelectedCategory == 1, "再次进入 DINO");
            host.CloseWindow();
            window.ShowTools();
            await WaitAsync(() => host.IsOpen && tools.CurrentTool is ExifDetailViewModel, "关闭后主入口重开默认 EXIF");
            if (host.Window != sameWindow) throw new InvalidOperationException("工具窗口重开非同一实例");
            checks.Add("lifecycle: switching never removes categories, open window preserves current page, closed window reopens same instance at default EXIF");

            var file = main.CurrentFile;
            main.CurrentFile = null;
            await WaitAsync(() => tools.CurrentTool is DiagnosticViewModel && host.SelectedCategory == 1, "无照片自动落 DINO");
            host.SelectCategoryForTesting(0);
            await Task.Delay(200);
            if (host.SelectedCategory != 1 || tools.CurrentTool is not DiagnosticViewModel)
                throw new InvalidOperationException("无 EXIF 仍可选择 EXIF 页");
            main.CurrentFile = file;
            checks.Add("availability: absent photo disables EXIF and falls back to DINO without a tools home page");

            // TOOLBAR-06：控制栏 EXIF 整组入口无论窗口是否已展示都直达 EXIF 详情；
            // 主图菜单仍只前置并保留当前页；无可用 EXIF 按 TOOLS-02 回退，加载中不算缺失。
            host.CloseWindow();
            await WaitAsync(() => !host.IsOpen, "关闭工具窗");
            TapExifGroup(window);
            await WaitAsync(() => host.IsOpen && tools.CurrentTool is ExifDetailViewModel && host.SelectedCategory == 0,
                "关闭后控制栏 EXIF 入口直达详情");
            if (DiagnosticStatus(tools) != "未加载") throw new InvalidOperationException("控制栏 EXIF 入口先启动了 DINO 推理");
            checks.Add("entry: closed window + control bar EXIF group opens the same window directly at EXIF detail");

            ClickCategory(host, 1);
            await WaitAsync(() => tools.CurrentTool is DiagnosticViewModel && host.SelectedCategory == 1, "EXIF 入口测试前进入 DINO");
            TapExifGroup(window);
            await WaitAsync(() => tools.CurrentTool is ExifDetailViewModel && host.SelectedCategory == 0,
                "已展示 DINO 时 EXIF 入口切到详情");
            if (DiagnosticBusy(tools)) throw new InvalidOperationException("切到 EXIF 后诊断仍在计算");
            window.ShowTools();
            await Task.Delay(200);
            if (host.SelectedCategory != 0 || tools.CurrentTool is not ExifDetailViewModel)
                throw new InvalidOperationException("主图菜单入口未保留当前 EXIF 页");
            checks.Add("entry: open DINO page switches to EXIF on control bar click; photo menu only fronts and preserves it");

            var loading = new ImageFile(file!.File);
            main.CurrentFile = loading;
            await WaitAsync(() => tools.ExifDetail != null && !loading.IsExifLoaded, "EXIF 加载中");
            TapExifGroup(window);
            if (tools.CurrentTool is not ExifDetailViewModel || !tools.IsExifDetailEnabled)
                throw new InvalidOperationException("EXIF 加载中被当作缺 EXIF");
            checks.Add("entry: EXIF loading state keeps the EXIF entry instead of falling back");
            main.CurrentFile = file;

            host.CloseWindow();
            await WaitAsync(() => !host.IsOpen, "无照片入口测试前关闭");
            main.CurrentFile = null;
            await WaitAsync(() => !tools.IsExifDetailEnabled, "无照片时 EXIF 不可用");
            TapExifGroup(window);
            await WaitAsync(() => host.IsOpen && tools.CurrentTool is DiagnosticViewModel && host.SelectedCategory == 1,
                "无照片时控制栏 EXIF 入口回退 DINO");
            main.CurrentFile = file;
            checks.Add("entry: absent photo falls back to the platform default (DINO) instead of a tools home");

            // TOOLS-02 / TOOLS-07：侧栏与系统菜单都能进入星级同步页；页面复用唯一工具窗口。
            ClickCategory(host, 2);
            await WaitAsync(() => tools.CurrentTool is RatingSyncViewModel && host.SelectedCategory == 2, "侧栏进入星级同步");
            var ratingPage = Descendants(content).OfType<MacRatingSyncView>().Single();
            if (ratingPage.Hidden || ratingPage.Superview == null) throw new InvalidOperationException("星级同步页不存在或不可见");
            ClickCategory(host, 0);
            await WaitAsync(() => tools.CurrentTool is ExifDetailViewModel && host.SelectedCategory == 0, "切回 EXIF");
            window.ShowTools(2);
            await WaitAsync(() => tools.CurrentTool is RatingSyncViewModel && host.SelectedCategory == 2, "系统菜单直达星级同步");
            if (host.Window != sameWindow) throw new InvalidOperationException("星级同步入口创建了重复工具窗口");
            var rating = tools.RatingSync;
            await WaitAsync(() => !rating.IsScanning && rating.Workspace != null, "星级同步初始扫描");
            checks.Add("rating sync: sidebar category 2 and tools menu direct action select the same RatingSyncViewModel page");

            // TOOLS-01：星级同步页不因主屏切图清空工作区或勾选状态。
            var workspaceBefore = rating.Workspace;
            int rowsBefore = workspaceBefore?.Rows.Count ?? 0;
            main.CurrentFile = null;
            await Task.Delay(250);
            if (tools.CurrentTool is not RatingSyncViewModel || host.SelectedCategory != 2)
                throw new InvalidOperationException("无照片时离开了星级同步页");
            if (!ReferenceEquals(rating.Workspace, workspaceBefore) || (rating.Workspace?.Rows.Count ?? 0) != rowsBefore)
                throw new InvalidOperationException("主屏切图清空了星级同步工作区");
            main.CurrentFile = file;
            await Task.Delay(150);
            if (tools.CurrentTool is not RatingSyncViewModel || !ReferenceEquals(rating.Workspace, workspaceBefore))
                throw new InvalidOperationException("恢复照片后星级同步工作区被重置");
            checks.Add("rating sync (TOOLS-01): photo changes keep the loaded workspace and stay on the rating page");

            // 独立副本目录载入扫描；动态列、矩阵、标准/目标选择与 Dry-Run 摘要全部走真实数据。
            string ratingFolder = Path.Combine(output, "native-tools-rating-sync");
            if (Directory.Exists(ratingFolder)) Directory.Delete(ratingFolder, true);
            Directory.CreateDirectory(ratingFolder);
            string arwCopy = Path.Combine(ratingFolder, "A7C01489.ARW");
            string heicCopy = Path.Combine(ratingFolder, "color-srgb.heic");
            File.Copy(FixturePaths.Resolve("raw", "A7C01489.ARW"), arwCopy, true);
            File.Copy(FixturePaths.Resolve("heif", "color-srgb.heic"), heicCopy, true);

            await rating.AddFolderAsync(new LocalFolderRef(ratingFolder));
            await WaitAsync(() => !rating.IsScanning && rating.Workspace is { Rows.Count: >= 1 }, "星级同步目录扫描", 180);
            await WaitAsync(() => ratingPage.MatrixTable.RowCount >= 1
                && ratingPage.MatrixTable.ColumnCount == rating.VisibleColumns.Count + 1, "星级同步矩阵渲染");
            if (!rating.VisibleColumns.Any(column => column.Kind != RatingSyncColumnKind.Database))
                throw new InvalidOperationException("星级同步矩阵缺少动态来源列");

            // 表头随矩阵横向滚动同步偏移，固定表头与列内容始终对齐。
            var matrixScroll = ratingPage.MatrixScroll;
            double maxOffset = Math.Max(0, (double)matrixScroll.DocumentView!.Frame.Width - (double)matrixScroll.ContentView.Bounds.Width);
            if (maxOffset > 1)
            {
                matrixScroll.ContentView.ScrollToPoint(new CGPoint(maxOffset, 0));
                matrixScroll.ReflectScrolledClipView(matrixScroll.ContentView);
                await Task.Delay(100);
                if (Math.Abs((double)ratingPage.HeaderScroll.ContentView.Bounds.X - maxOffset) > 1)
                    throw new InvalidOperationException("星级同步表头未跟随横向滚动");
                matrixScroll.ContentView.ScrollToPoint(CGPoint.Empty);
                matrixScroll.ReflectScrolledClipView(matrixScroll.ContentView);
                await Task.Delay(50);
            }

            rating.AllowCreateSidecar = true;
            await WaitAsync(() => rating.VisibleColumns.Any(column => column.Kind == RatingSyncColumnKind.SidecarXmp),
                "星级同步 XMP 列");
            var heicColumn = rating.VisibleColumns.First(column =>
                column.Kind == RatingSyncColumnKind.EmbeddedFormat && column.FormatTag == "HEIC");
            var sidecarColumn = rating.VisibleColumns.First(column =>
                column.Kind == RatingSyncColumnKind.SidecarXmp && column.ScopeId == heicColumn.ScopeId);
            rating.SelectStandardColumn(heicColumn.Id);
            rating.SetTargetColumn(sidecarColumn.Id, true);
            if (rating.StandardColumnId != heicColumn.Id || !rating.TargetColumnIds.Contains(sidecarColumn.Id))
                throw new InvalidOperationException("星级同步标准列/目标列选择未生效");
            await WaitAsync(() => rating.SummaryText.Contains("待写", StringComparison.Ordinal)
                && ratingPage.ExecuteButton.Enabled, "星级同步 Dry-Run 摘要与执行按钮");
            // 截屏聚焦临时副本目录，收起主屏当前目录作用域，让标准列、目标列与预览徽标同时可见。
            var mainFolderScope = rating.Scopes.FirstOrDefault(scope =>
                scope.Kind == RatingSyncScopeKind.Folder && scope.IsCurrentMainFolder);
            if (mainFolderScope != null)
            {
                await rating.RemoveFolderAsync(mainFolderScope.Id);
                await WaitAsync(() => ratingPage.MatrixTable.ColumnCount == rating.VisibleColumns.Count + 1
                    && !rating.IsScanning, "星级同步收起主屏目录");
            }
            await SaveWindowAsync(host.Window, Path.Combine(output, "native-tools-rating-sync.png"));

            await rating.ExecuteAsync();
            await WaitAsync(() => !rating.IsExecuting && !rating.IsScanning, "星级同步执行完成", 180);
            if (rating.ErrorMessage != null) throw new InvalidOperationException("星级同步执行失败：" + rating.ErrorMessage);
            string sidecarPath = Path.Combine(ratingFolder, "color-srgb.xmp");
            if (!File.Exists(sidecarPath)) throw new InvalidOperationException("星级同步未创建 canonical .xmp");
            await WaitAsync(() => rating.Plan is { Summary.TotalExecutableCount: 0 }
                && rating.FilteredRows.Any(row => row.Cells.Values.Any(cell =>
                    cell.Kind == RatingSyncColumnKind.SidecarXmp && cell.Snapshot.ValueOrNull == 3)),
                "星级同步写后重扫");
            if (ratingPage.ExecuteButton.Enabled) throw new InvalidOperationException("写后重扫仍有可执行项");
            checks.Add($"rating sync (TOOLS-07): temp folder with {rating.VisibleColumns.Count} visible columns, matrix {ratingPage.MatrixTable.RowCount} rows, Dry-Run summary + enabled sync button, canonical .xmp created and re-scan shows rating 3");
        }
        finally
        {
            MacToolsWindowRegistry.Current?.CloseWindow();
            await File.WriteAllLinesAsync(Path.Combine(output, "native-tools-checks.txt"), checks);
        }
        Console.WriteLine("[NativeSmoke] PASS tools");
    }

    /// <summary>真实鼠标按下控制栏 EXIF 整组：命中必须穿过模糊材质与块内文字，落到整块入口。</summary>
    /// <param name="window">主窗口。</param>
    private static void TapExifGroup(MacMainWindow window)
    {
        var group = window.ControlBar.Groups.FirstOrDefault()
            ?? throw new InvalidOperationException("控制栏缺少 EXIF 分组");
        var tile = group.Subviews.FirstOrDefault()
            ?? throw new InvalidOperationException("控制栏 EXIF 整组缺少信息项");
        var insideTile = new CGPoint(tile.Bounds.Width / 2, tile.Bounds.Height / 2);
        var hit = group.HitTest(tile.ConvertPointToView(insideTile, group.Superview))
            ?? throw new InvalidOperationException("EXIF 块内文字位置命中不到任何视图");
        if (hit is NSTextField || !IsInside(hit, group))
            throw new InvalidOperationException($"EXIF 块内文字吞掉了整块点击：{hit.GetType().Name}");
        using var click = NSEvent.MouseEvent(NSEventType.LeftMouseDown, insideTile, 0,
            NSProcessInfo.ProcessInfo.SystemUptime, window.Window.WindowNumber, null!, 1, 1, 1)!;
        hit.MouseDown(click);
    }

    /// <summary>命中视图是否落在指定祖先之内（含自身）。</summary>
    private static bool IsInside(NSView view, NSView ancestor)
    {
        for (var current = view; current != null; current = current.Superview)
            if (current == ancestor) return true;
        return false;
    }

    /// <summary>测量 EXIF 页在一次展示与逐段滚动中的耗时，输出行数、标签数与已实例化文本控件数。</summary>
    private static string MeasureExif(MacExifDetailView page, NSWindow window, ExifDetailViewModel viewModel, string label)
    {
        var content = window.ContentView!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        page.Show(viewModel);
        content.LayoutSubtreeIfNeeded();
        window.DisplayIfNeeded();
        CoreAnimation.CATransaction.Flush();
        double showMs = sw.Elapsed.TotalMilliseconds;
        var scroll = Descendants(page).OfType<NSScrollView>().First();
        double docH = (double)scroll.DocumentView!.Frame.Height, viewH = (double)scroll.ContentView.Bounds.Height;
        var steps = new List<double>();
        for (double y = 0; y <= docH - viewH; y += viewH / 4)
        {
            sw.Restart();
            scroll.ContentView.ScrollToPoint(new CGPoint(0, y));
            scroll.ReflectScrolledClipView(scroll.ContentView);
            content.LayoutSubtreeIfNeeded();
            window.DisplayIfNeeded();
            CoreAnimation.CATransaction.Flush();
            steps.Add(sw.Elapsed.TotalMilliseconds);
        }
        steps.Sort();
        int fields = Descendants(page).OfType<NSTextField>().Count();
        int tags = viewModel.Groups?.Sum(group => group.Tags.Count) ?? 0;
        string line = $"exif timing ({label}): show+layout+display {showMs:F1} ms; scroll {steps.Count} steps p50 {steps[steps.Count / 2]:F2} ms p95 {steps[(int)(steps.Count * .95)]:F2} ms max {steps[^1]:F2} ms; tags {tags}; text fields {fields}; doc {docH:F0} pt";
        Console.WriteLine("[ToolsTiming] " + line);
        return line;
    }

    private static async Task SaveWindowAsync(NSWindow window, string path)
    {
        await Task.Delay(250);
        window.ContentView!.LayoutSubtreeIfNeeded();
        window.DisplayIfNeeded();
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/sbin/screencapture")
        {
            UseShellExecute = false,
            ArgumentList = { "-o", "-x", "-l", window.WindowNumber.ToString(), path },
        });
        if (process == null) throw new InvalidOperationException("系统工具窗口截图未启动");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || !File.Exists(path)) throw new InvalidOperationException("系统工具窗口截图不可用");
    }

    /// <summary>经 SwiftUI 侧栏选择绑定切换分类（与用户点击同一条绑定路径），并等待 C# 接收。</summary>
    private static void ClickCategory(MacToolsWindow host, int row)
    {
        int before = host.SelectedCategory;
        host.SelectCategoryForTesting(row);
        if (row == before) return;
        for (int i = 0; i < 40 && host.SelectedCategory != row; i++) Thread.Sleep(10);
    }

    private static IEnumerable<NSView> Descendants(NSView root)
    {
        foreach (var child in root.Subviews)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
    /// <summary>等待某个尺寸连续 stableMilliseconds 毫秒不再变化。</summary>
    private static async Task WaitStableAsync(Func<double> value, double tolerance, int stableMilliseconds, string name)
    {
        var start = DateTime.UtcNow;
        double last = value();
        var changedAt = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalSeconds < 10)
        {
            await Task.Delay(25);
            double current = value();
            if (Math.Abs(current - last) > tolerance) { last = current; changedAt = DateTime.UtcNow; }
            else if ((DateTime.UtcNow - changedAt).TotalMilliseconds >= stableMilliseconds) return;
        }
        throw new InvalidOperationException("等待稳定超时：" + name);
    }

    private static async Task WaitAsync(Func<bool> condition, string name, int timeoutSeconds = 60)
    {
        for (int i = 0; i < timeoutSeconds * 40; i++) { if (condition()) return; await Task.Delay(25); }
        throw new InvalidOperationException("等待超时：" + name);
    }
}
