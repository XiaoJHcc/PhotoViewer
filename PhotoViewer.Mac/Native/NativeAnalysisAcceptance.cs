using AppKit;
using CoreGraphics;
using PhotoViewer.Apple;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 分析栏与增强预览的原生回归，仅在隔离冒烟会话中以
/// <c>--pv-native-smoke --pv-native-analysis &lt;绝对图片路径&gt;</c> 运行。
/// 覆盖：ToggleAnalysisView 命令入口与布局合入（行/列两向的瓦片边长、间距、内边距、交叉轴尺寸）、
/// 瓦片顺序与角标、诊断瓦片点击落准星、直方图与细节预览在照片就绪后出现、
/// 增强预览开关经共享 PhotoLoadSession 生效并还原、关闭后主图恢复占满剩余区域。
/// 只读自有测试素材，不写用户照片。
/// </summary>
internal static class NativeAnalysisAcceptance
{
    /// <summary>执行分析栏回归并写出检查清单。</summary>
    /// <param name="window">真实原生主窗口。</param>
    /// <param name="output">报告输出目录。</param>
    internal static async Task RunAsync(MacMainWindow window, string output)
    {
        var checks = new List<string>();
        var main = window.Main;
        var panel = window.Analysis;
        var settings = main.Settings;
        var snapshot = settings.CreateSnapshot();
        bool filmVisible = main.IsThumbnailViewVisible, controlVisible = main.IsControlViewVisible;
        try
        {
            window.Window.SetContentSize(new CGSize(1200, 850));
            settings.LayoutMode = LayoutMode.Row;
            await SettleAsync(window);

            // 1) 初始隐藏，且不参与布局。
            if (main.IsAnalysisViewVisible || !panel.Hidden) throw new InvalidOperationException("分析栏初始应为隐藏");
            var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
            double baselinePhotoHeight = (double)window.Photo.FitArea.Height;
            checks.Add("initial: analysis panel hidden and excluded from layout");

            // 2) 命令入口：ToggleAnalysisView 打开分析栏并使主图让出空间。
            window.Execute("ToggleAnalysisView");
            await SettleAsync(window);
            if (!main.IsAnalysisViewVisible || panel.Hidden) throw new InvalidOperationException("ToggleAnalysisView 未显示分析栏");
            if ((double)window.Photo.FitArea.Height >= baselinePhotoHeight) throw new InvalidOperationException("分析栏显示后主图未让出空间");
            VerifyGeometry(window, panel, row: true, checks);
            VerifyTiles(panel, checks);

            // 3) 诊断瓦片点击 → 归一化准星（ANALYSIS-08 的同一入口）。
            panel.Presenter.OnTileClicked(0.25, 0.75);
            await SettleAsync(window);
            if (panel.Presenter.CrosshairU is not { } u || Math.Abs(u - 0.25) > 0.001
                || panel.Presenter.CrosshairV is not { } v || Math.Abs(v - 0.75) > 0.001)
                throw new InvalidOperationException($"诊断瓦片点击未落准星：{panel.Presenter.CrosshairU},{panel.Presenter.CrosshairV}");
            // ANALYSIS-08：瓦片角标/letterbox 点击等同面板空白——清准星但保留 cosine 参考点。
            int referenceX = panel.Presenter.RefGridX, referenceY = panel.Presenter.RefGridY;
            var diagnosticTile = panel.TileViews.OfType<MacDiagnosticTile>().First(tile => tile.TileClicked != null);
            double badgeInset = AnalysisPanelGeometry.BadgeOuterOffset + 1;
            var pillPoint = diagnosticTile.ConvertPointToView(new CGPoint(badgeInset, badgeInset), null);
            using (var blankClick = NSEvent.MouseEvent(NSEventType.LeftMouseDown, pillPoint, 0,
                NSProcessInfo.ProcessInfo.SystemUptime, window.Window.WindowNumber, null!, 1, 1, 1))
            {
                if (blankClick == null) throw new InvalidOperationException("角标点击事件创建失败");
                diagnosticTile.MouseDown(blankClick);
            }
            await SettleAsync(window);
            if (panel.Presenter.CrosshairU != null || panel.Presenter.CrosshairV != null)
                throw new InvalidOperationException("角标/letterbox 点击未清空准星");
            if (panel.Presenter.RefGridX != referenceX || panel.Presenter.RefGridY != referenceY)
                throw new InvalidOperationException("角标/letterbox 点击错误改动了 cosine 参考点");
            checks.Add("tiles: click sets normalised crosshair; blank/corner click clears it without moving the cosine reference");

            // 4) 直方图与细节预览在照片就绪后出内容（直方图来自当前展示图，细节来自全分辨率裁剪）。
            await WaitAsync(() => panel.Presenter.HistogramTile.Source != null, "直方图出图");
            if (panel.TileViews.OfType<MacDetailPreview>().Any() is false)
                throw new InvalidOperationException("分析栏缺少细节预览瓦片");
            await WaitAsync(() => DetailHasContent(panel), "细节预览出图");
            VerifyDetailPhysics(window, panel, checks);
            checks.Add($"ready: histogram and detail preview rendered (proxy={window.Session.IsProxy})");
            string narrow = Path.Combine(output, "detail-narrow.jpg");
            using (var bitmap = new SkiaSharp.SKBitmap(40, 400))
            {
                bitmap.Erase(SkiaSharp.SKColors.Gray);
                using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
                using var stream = File.Create(narrow);
                encoded.SaveTo(stream);
            }
            await main.FolderVM.OpenImageAsync(new LocalFileRef(narrow));
            await WaitAsync(() => window.Session.Image is { Width: 40 } && !window.Session.IsProxy
                && panel.TileViews.OfType<MacDetailPreview>().Any(preview => preview.ContentPixels == 40), "短边小于裁剪边长的细节图");
            var narrowPreview = panel.TileViews.OfType<MacDetailPreview>().First(preview => preview.UsesCropWindow);
            using (var hover = NSEvent.MouseEvent(NSEventType.LeftMouseDown, CGPoint.Empty, 0, NSProcessInfo.ProcessInfo.SystemUptime, window.Window.WindowNumber, null!, 1, 1, 1)!)
            {
                narrowPreview.MouseEntered(hover);
                var box = window.DetailHighlightFrame;
                double side = 40 * window.Photo.PointScale;
                if (!window.DetailHighlightVisible || Math.Abs((double)box.Width - side) > 1 || Math.Abs((double)box.Height - side) > 1)
                    throw new InvalidOperationException("窄图绿框没有与短边夹取后的方形源裁剪一致");
                narrowPreview.MouseExited(hover);
            }
            checks.Add("detail narrow source: a 40×400 image clips both green-box sides to the same 40px square crop");

            // 5) 增强预览：命令经共享展示会话生效 → 低对比度素材的 GPU 帧像素明显变化 → 再关一次还原原片。
            string lowContrast = Path.Combine(output, "enhance-lowcontrast.jpg");
            EnhancementAcceptance.CreateLowContrastJpeg(lowContrast);
            await main.FolderVM.OpenImageAsync(new LocalFileRef(lowContrast));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(lowContrast), "低对比度素材成为当前照片");
            // Mac 展示编码恒为 F16 线性 scRGB；这里只要求已是全分辨率（代理档不参与增强回归）。
            await WaitAsync(() => window.Session.Image != null && !window.Session.IsProxy, "低对比度素材 Full 档");
            window.Photo.FitToView();
            await SettleAsync(window);
            (double Mean, int Max) difference;
            using (var before = CapturePhotoSrgbFrame(window))
            {
                window.Execute("ToggleEnhance");
                if (!window.Session.IsEnhanced) throw new InvalidOperationException("ToggleEnhance 未开启增强预览");
                await WaitAsync(() => window.Session.EnhancedDisplay, "增强图就绪");
                var enhancedBytes = window.Session.Image?.ByteCount ?? 0;
                if (enhancedBytes <= 0) throw new InvalidOperationException("增强图缺少像素数据");
                await SettleAsync(window);
                using var after = CapturePhotoSrgbFrame(window);
                difference = EnhancementAcceptance.MeasureDifference(before, after);
                using (var beforeFile = File.Create(Path.Combine(output, "enhance-before.png"))) SkiaImageCodec.SavePng(before, beforeFile);
                using (var afterFile = File.Create(Path.Combine(output, "enhance-after.png"))) SkiaImageCodec.SavePng(after, afterFile);
                if (difference.Mean < 6 || difference.Max < 30)
                    throw new InvalidOperationException(
                        $"增强预览未改变上屏像素：平均差 {difference.Mean:0.##}、最大差 {difference.Max}（要求 ≥6 / ≥30）");
                window.Execute("ToggleEnhance");
                await SettleAsync(window);
                if (window.Session.IsEnhanced || window.Session.EnhancedDisplay) throw new InvalidOperationException("再次 ToggleEnhance 未还原原片");
                using var restored = CapturePhotoSrgbFrame(window);
                var restoreDifference = EnhancementAcceptance.MeasureDifference(before, restored);
                if (restoreDifference.Mean > 2 || restoreDifference.Max > 12)
                    throw new InvalidOperationException(
                        $"关闭增强后未还原原片：平均差 {restoreDifference.Mean:0.##}、最大差 {restoreDifference.Max}");
                checks.Add($"enhance: GPU frame changed (mean {difference.Mean:0.##}, max {difference.Max}, {enhancedBytes} bytes) and restored exactly");
            }
            // 5b) 增强不得改变方向：EXIF 6 竖拍素材增强前后源尺寸/方向与导航帧四角分类必须一致
            //     （方向丢失时画面会转 90°，四角红/蓝/白/灰的排列随之改变）。
            string portrait = Path.Combine(output, "enhance-portrait-6.jpg");
            EnhancementAcceptance.CreateOrientationJpeg(portrait, 6);
            await main.FolderVM.OpenImageAsync(new LocalFileRef(portrait));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(portrait) && window.Session.Image != null, "竖拍素材上屏");
            await SettleAsync(window);
            var portraitOriginal = window.Session.Image ?? throw new InvalidOperationException("竖拍素材展示图为空");
            string[] signatureBefore;
            using (var navigation = CaptureNavigationSrgb(window)) signatureBefore = EnhancementAcceptance.CornerSignatures(navigation);
            window.Execute("ToggleEnhance");
            await WaitAsync(() => window.Session.EnhancedDisplay, "竖拍素材增强图就绪");
            await SettleAsync(window);
            var portraitEnhanced = window.Session.Image ?? throw new InvalidOperationException("竖拍素材增强图为空");
            if (portraitEnhanced.Orientation != portraitOriginal.Orientation
                || portraitEnhanced.SourceWidth != portraitOriginal.SourceWidth
                || portraitEnhanced.SourceHeight != portraitOriginal.SourceHeight)
                throw new InvalidOperationException(
                    $"增强改写了照片几何：方向 {portraitOriginal.Orientation}→{portraitEnhanced.Orientation}、" +
                    $"源 {portraitOriginal.SourceWidth}×{portraitOriginal.SourceHeight}→{portraitEnhanced.SourceWidth}×{portraitEnhanced.SourceHeight}");
            string[] signatureAfter;
            using (var navigation = CaptureNavigationSrgb(window)) signatureAfter = EnhancementAcceptance.CornerSignatures(navigation);
            if (!signatureBefore.SequenceEqual(signatureAfter))
                throw new InvalidOperationException($"增强后四角分类改变（画面被旋转/转置）：{string.Join(",", signatureBefore)} → {string.Join(",", signatureAfter)}");
            window.Execute("ToggleEnhance");
            await WaitAsync(() => !window.Session.IsEnhanced, "竖拍素材增强关闭");
            checks.Add($"enhance orientation: EXIF {portraitEnhanced.Orientation} portrait keeps source size and corner layout ({string.Join("/", signatureAfter)})");
            NativeSnapshots.SaveMain(window, Path.Combine(output, "native-analysis-row.png"));

            // 6) 列布局：瓦片纵向排列，交叉轴尺寸由共享几何按边长与面板内边距得出。
            settings.LayoutMode = LayoutMode.Col;
            await SettleAsync(window);
            VerifyGeometry(window, panel, row: false, checks);
            NativeSnapshots.SaveMain(window, Path.Combine(output, "native-analysis-col.png"));

#if PHOTOVIEWER_DINO
            // 特征入库后分析栏即时刷新，不切当前照片。
            await VerifyIndexRefreshAsync(main, window, output, checks);
#endif
            await VerifyImmediateComputeIndependenceAsync(main, window, output, checks);
            await NativeEditionAnalysisChecks.RunAsync(window, output, checks);

            // 7) 关闭分析栏后主图恢复占满剩余区域。
            window.Execute("ToggleAnalysisView");
            await SettleAsync(window);
            if (main.IsAnalysisViewVisible || !panel.Hidden) throw new InvalidOperationException("ToggleAnalysisView 未关闭分析栏");
            checks.Add("close: analysis panel hidden and photo pane restored");
        }
        finally
        {
            window.Main.IsAnalysisViewVisible = false;
            settings.ApplySnapshot(snapshot);
            main.IsThumbnailViewVisible = filmVisible;
            main.IsControlViewVisible = controlVisible;
            await SettleAsync(window);
            await File.WriteAllLinesAsync(Path.Combine(output, "native-analysis-checks.txt"), checks);
        }
        Console.WriteLine("[NativeSmoke] PASS analysis");
    }

    /// <summary>
    /// ANALYSIS-06：细节裁剪窗口 = 瓦片逻辑边长 × 窗口物理倍率；
    /// 悬停细节预览时主图绿框框住的源像素范围必须等于该裁剪窗口，离开即清除。
    /// </summary>
    private static void VerifyDetailPhysics(MacMainWindow window, MacAnalysisPanel panel, List<string> checks)
    {
        var preview = panel.TileViews.OfType<MacDetailPreview>().FirstOrDefault(item => item.UsesCropWindow)
            ?? throw new InvalidOperationException("分析栏没有使用裁剪窗口的细节预览瓦片");
        double backing = (double)window.Window.BackingScaleFactor;
        double tile = (double)preview.Bounds.Width;
        int expected = Math.Max(1, (int)Math.Round(tile * backing));
        if (panel.CropPixels != expected)
            throw new InvalidOperationException($"细节裁剪边长 {panel.CropPixels} 不是瓦片 {tile}×{backing} 倍率（应为 {expected}）");
        if (preview.ContentPixels != expected)
            throw new InvalidOperationException($"细节预览位图边长 {preview.ContentPixels} 不是物理 1:1 的 {expected} 源像素");
        var center = preview.ConvertPointToView(new CGPoint(preview.Bounds.Width / 2, preview.Bounds.Height / 2), null);
        using var hover = NSEvent.MouseEvent(NSEventType.LeftMouseDown, center, 0, NSProcessInfo.ProcessInfo.SystemUptime,
            window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("细节预览悬停事件创建失败");
        preview.MouseEntered(hover);
        if (!window.DetailHighlightVisible) throw new InvalidOperationException("悬停细节预览未点亮主图绿框");
        var frame = window.DetailHighlightFrame;
        double scale = window.Photo.PointScale;
        double sourceWidth = (double)frame.Width / scale, sourceHeight = (double)frame.Height / scale;
        if (Math.Abs(sourceWidth - panel.CropPixels) > 1.5 || Math.Abs(sourceHeight - panel.CropPixels) > 1.5)
            throw new InvalidOperationException(
                $"主图绿框 {frame} 框住 {sourceWidth:0.##}×{sourceHeight:0.##} 源像素，与裁剪窗口 {panel.CropPixels} 不符");
        window.Photo.ZoomToPhysical(2);
        VerifyBox();
        window.Photo.CenterOnNormalizedPoint(.6, .4);
        VerifyBox();
        var size = window.Window.ContentView!.Bounds.Size;
        window.Window.SetContentSize(new CGSize(size.Width + 37, size.Height + 19));
        VerifyBox();
        window.Window.SetContentSize(size);
        panel.RefreshDetailCrops();
        VerifyBox();
        preview.MouseExited(hover);
        if (window.DetailHighlightVisible) throw new InvalidOperationException("离开细节预览后主图绿框未清除");
        panel.RefreshDetailCrops();
        window.Photo.ZoomToPhysical(1);
        if (window.DetailHighlightVisible) throw new InvalidOperationException("重裁或缩放自动激活了绿框");
        preview.MouseEntered(hover);
        Foundation.NSNotificationCenter.DefaultCenter.PostNotificationName(NSApplication.DidResignActiveNotification, null);
        if (window.DetailHighlightVisible) throw new InvalidOperationException("应用失活未清除绿框");
        checks.Add("detail activity: zoom / pan / resize continuously reproject source rectangle; crop refresh does not reactivate; app deactivation clears");

        void VerifyBox()
        {
            var actual = window.DetailHighlightFrame;
            var point = window.Photo.ViewPoint(.5, .5);
            double side = panel.CropPixels * window.Photo.PointScale;
            if (!window.DetailHighlightVisible || Math.Abs((double)actual.Width - side) > 1
                || Math.Abs((double)(actual.X + actual.Width / 2 - point.X)) > 1
                || Math.Abs((double)(actual.Y + actual.Height / 2 - point.Y)) > 1)
                throw new InvalidOperationException($"绿框未随最新视口投影：{actual} / center={point} side={side}");
        }
        checks.Add($"detail physics: tile {tile}×{backing}x → {expected}px crop, preview bitmap {preview.ContentPixels}px, green box frames {sourceWidth:0.##}px");
    }

    /// <summary>核对分析栏在主图与相邻栏位之间的实际几何：交叉轴尺寸、边长、间距与内边距。</summary>
    private static void VerifyGeometry(MacMainWindow window, MacAnalysisPanel panel, bool row, List<string> checks)
    {
        var tiles = panel.TileViews;
#if PHOTOVIEWER_DINO
        const int minimumTiles = 6;
#else
        const int minimumTiles = 4;
#endif
        if (tiles.Count < minimumTiles) throw new InvalidOperationException($"分析栏瓦片数不足：{tiles.Count}");
        int count = tiles.Count;
        double main = row ? (double)panel.Bounds.Width : (double)panel.Bounds.Height;
        double cross = row ? (double)panel.Bounds.Height : (double)panel.Bounds.Width;
        double expectedTile = AnalysisPanelGeometry.TileSize(main, count);
        double expectedCross = ToolRegionGeometry.AnalysisWidth(expectedTile, window.Main.IsControlViewVisible);
        if (Math.Abs(cross - expectedCross) > 1.5)
            throw new InvalidOperationException($"{(row ? "行" : "列")}布局分析栏交叉轴尺寸 {cross} 与共享工具区 {expectedCross} 不符");
        for (int i = 0; i < count; i++)
        {
            var frame = tiles[i].Frame;
            if (Math.Abs((double)frame.Width - expectedTile) > 1.5 || Math.Abs((double)frame.Height - expectedTile) > 1.5)
                throw new InvalidOperationException($"瓦片 {i} 不是 {expectedTile} 的正方形：{frame}");
            double offset = row ? (double)frame.X : (double)frame.Y;
            double expectedOffset = AnalysisPanelGeometry.TileOffset(i, expectedTile);
            if (Math.Abs(offset - expectedOffset) > 1.5)
                throw new InvalidOperationException($"瓦片 {i} 主轴起点 {offset} 与共享瓦片偏移 {expectedOffset} 不符");
            double crossOffset = row ? (double)frame.Y : (double)frame.X;
            if (Math.Abs(crossOffset - AnalysisPanelGeometry.Padding) > 1.5)
                throw new InvalidOperationException($"瓦片 {i} 交叉轴内边距 {crossOffset} 应为 {AnalysisPanelGeometry.Padding}");
        }
        checks.Add($"geometry {(row ? "row" : "col")}: {count} square tiles side={expectedTile} " +
            $"gap={AnalysisPanelGeometry.Spacing} padding={AnalysisPanelGeometry.Padding} cross={cross}");
    }

    /// <summary>核对瓦片顺序与角标与分析栏设计一致；抖动瓦片在库里有判定时角标改为判定文字。</summary>
    private static void VerifyTiles(MacAnalysisPanel panel, List<string> checks)
    {
        var labels = panel.Presenter.Tiles.Select(tile => tile.ShortLabel).ToArray();
#if PHOTOVIEWER_DINO
        string[] expected = ["中心", "直方图", "DINO PCA", "Cosine 16,16", "锐度"];
        int shakeIndex = 5;
#else
        string[] expected = ["中心", "直方图", "锐度"];
        int shakeIndex = 3;
#endif
        if (!labels.Take(expected.Length).SequenceEqual(expected))
            throw new InvalidOperationException($"分析栏瓦片顺序/角标不符：{string.Join(" | ", labels)}");
        string[] verdicts = ["抖动拖影", "信息不足", "静止纹理", "强旋转抖动", "旋转抖动", "平移抖动",
            "混乱场景（车流 / 树叶 / 各向异性纹理）", "弱信号 / 难判"];
        if (!verdicts.Contains(labels[shakeIndex], StringComparer.Ordinal))
            throw new InvalidOperationException($"抖动瓦片角标既不是占位也不是判定文字：{labels[shakeIndex]}");
        if (panel.Presenter.Tiles.Any(tile => tile.Kind == AnalysisTileKind.Detail) is false)
            throw new InvalidOperationException("分析栏缺少细节预览瓦片");
        checks.Add($"tiles: edition-specific order and labels (shake label = {labels[shakeIndex]})");
    }

    /// <summary>抓取主图 GPU 帧并裁到照片实际显示矩形，避免窗口内栏位黑底稀释增强差异。</summary>
    private static DecodedImage CapturePhotoSrgbFrame(MacMainWindow window)
    {
        using var linear = window.Photo.CaptureLinearFrame();
        using var full = ColorEngine.ToSrgb8(linear);
        double backing = (double)window.Window.BackingScaleFactor;
        var (left, top) = window.Photo.ViewPoint(0, 0);
        var (right, bottom) = window.Photo.ViewPoint(1, 1);
        int x = Math.Clamp((int)Math.Floor(Math.Min(left, right) * backing), 0, full.Width - 1);
        int y = Math.Clamp((int)Math.Floor(Math.Min(top, bottom) * backing), 0, full.Height - 1);
        int width = Math.Clamp((int)Math.Ceiling(Math.Abs(right - left) * backing), 1, full.Width - x);
        int height = Math.Clamp((int)Math.Ceiling(Math.Abs(bottom - top) * backing), 1, full.Height - y);
        int stride = width * 4;
        var pixels = new byte[stride * height];
        for (int row = 0; row < height; row++)
            Buffer.BlockCopy(full.Pixels, (y + row) * full.Stride + x * 4, pixels, row * stride, stride);
        return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, full.ColorSpace);
    }

    /// <summary>抓取导航图尺寸的 GPU 帧并归一为 BGRA8 sRGB（照片铺满小图，四角就是照片四角）。</summary>
    /// <param name="window">原生主窗口。</param>
    /// <returns>由调用方释放的 BGRA8 导航帧。</returns>
    private static DecodedImage CaptureNavigationSrgb(MacMainWindow window)
    {
        using var linear = window.Photo.CaptureLinearFrame(navigation: true);
        return ColorEngine.ToSrgb8(linear);
    }

    /// <summary>细节预览是否已贴上裁剪内容（代理期不贴内容）。</summary>
    private static bool DetailHasContent(MacAnalysisPanel panel)
        => panel.TileViews.OfType<MacDetailPreview>().All(preview => preview.HasContent);

#if PHOTOVIEWER_DINO
    /// <summary>
    /// 特征入库后分析栏即时刷新：复制一份唯一文件名的素材（指纹必然未入库）→ 打开它并确认四张诊断瓦片为
    /// "未提取" → 跑一次真实批量索引 → 断言瓦片自行出图，且期间没有切换当前照片。
    /// 产物写在验收输出目录并在结束时删除，不碰用户照片。
    /// </summary>
    private static async Task VerifyIndexRefreshAsync(MainViewModel main, MacMainWindow window, string output, List<string> checks)
    {
        var fixture = main.CurrentFile ?? throw new InvalidOperationException("缺少当前照片");
        string probe = Path.Combine(output, $"refresh-probe-{DateTime.UtcNow.Ticks}.jpg");
        File.Copy(fixture.File.RequireLocalPath(), probe, true);
        try
        {
            await main.FolderVM.OpenImageAsync(new LocalFileRef(probe));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(probe), "探针图成为当前照片");
            var presenter = window.Analysis.Presenter;
            await WaitAsync(() => presenter.PcaTile.Placeholder == "未提取" && presenter.SharpnessTile.Placeholder == "未提取",
                "探针图初始为未提取");
            if (main.Settings.AnalysisImmediateCompute)
                throw new InvalidOperationException("本回归要求关闭「即时计算DINO/CV」，否则无法区分库路径与现算路径");

            var indexer = new FolderFeatureIndexer();
            await indexer.RunAsync([main.CurrentFile!]);
            await WaitAsync(() => presenter.PcaTile.Source != null && presenter.SharpnessTile.Source != null
                && presenter.CosineTile.Source != null && presenter.ShakeTile.ShakeField != null, "入库后诊断瓦片自行出图");
            if (main.CurrentFile?.Name != Path.GetFileName(probe))
                throw new InvalidOperationException("回归期间当前照片被切换，无法证明是入库信号触发的刷新");
            checks.Add("index refresh: diagnostic tiles populate right after features are written, without switching photo");
        }
        finally
        {
            File.Delete(probe);
        }
    }
#endif

    private static async Task VerifyImmediateComputeIndependenceAsync(
        MainViewModel main, MacMainWindow window, string output, List<string> checks)
    {
        string probe = Path.Combine(output, $"immediate-probe-{DateTime.UtcNow.Ticks}.jpg");
        File.Copy(FixturePaths.Resolve("jpeg", "color-srgb.jpg"), probe, true);
        try
        {
            await main.FolderVM.OpenImageAsync(new LocalFileRef(probe));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(probe) && window.Session.Image != null,
                "即时计算探针上屏");
            (bool Dino, bool Cv)[] combinations = [(false, false), (false, true), (true, false), (true, true)];
            foreach (var (dino, cv) in combinations)
            {
                AnalysisResultCache.InvalidateAll();
                main.Settings.ApplySnapshot(main.Settings.CreateSnapshot() with
                {
                    AnalysisImmediateCompute = dino,
                    AnalysisImmediateCvCompute = cv,
                });
                await WaitAsync(() =>
                {
                    var presenter = window.Analysis.Presenter;
                    bool cvReady = cv
                        ? presenter.SharpnessTile.Source != null && presenter.ShakeTile.ShakeField != null
                        : presenter.SharpnessTile.Source == null && presenter.SharpnessTile.Placeholder == "未提取"
                            && presenter.ShakeTile.ShakeField == null && presenter.ShakeTile.Placeholder == "未提取";
#if PHOTOVIEWER_DINO
                    bool dinoReady = dino
                        ? presenter.PcaTile.Source != null && presenter.CosineTile.Source != null
                        : presenter.PcaTile.Source == null && presenter.PcaTile.Placeholder == "未提取"
                            && presenter.CosineTile.Source == null && presenter.CosineTile.Placeholder == "未提取";
                    return cvReady && dinoReady;
#else
                    return cvReady;
#endif
                }, $"DINO={dino}, CV={cv} 独立即时计算");
#if PHOTOVIEWER_DINO
                if (dino && !cv)
                {
                    using var image = ColorEngine.ToAnalysisSrgb8(window.Session.Image!);
                    double expectedRatio = (double)image.Width / image.Height;
                    if (Math.Abs(window.Analysis.Presenter.AspectRatio - expectedRatio) > 0.001)
                        throw new InvalidOperationException("无 CV 基线的 DINO 现算宽高比未取当前分析图尺寸");
                    checks.Add($"immediate DINO-only: missing-library inference keeps display aspect {expectedRatio:0.###}");
                }
#endif
                checks.Add($"immediate: DINO={dino}, CV={cv} computes only the enabled capability");
            }

            var fingerprint = await AnalysisDataReader.ComputeFingerprintAsync(main.CurrentFile!, CancellationToken.None);
            if (fingerprint == null || await PhotoDatabase.ReadCvGridAsync(fingerprint) != null)
                throw new InvalidOperationException("分析栏即时计算不应写入 CV 特征数据库");
            checks.Add("immediate: current-photo results stay in memory and do not write cv_grid");
        }
        finally
        {
            File.Delete(probe);
        }
    }

    /// <summary>切换布局后等待根视图重排完成。</summary>
    private static async Task SettleAsync(MacMainWindow window)
    {
        await Task.Delay(220);
        window.Window.ContentView?.LayoutSubtreeIfNeeded();
        await Task.Delay(120);
    }

    /// <summary>轮询等待条件成立，超时即失败（不放行假通过）。</summary>
    private static async Task WaitAsync(Func<bool> condition, string label)
    {
        for (int attempt = 0; attempt < 400; attempt++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new InvalidOperationException($"等待超时：{label}");
    }
}
