using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.Mac.Core;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Mac.Native;

/// <summary>主图区域输入回归，仅在隔离冒烟会话中以 --pv-native-smoke --pv-native-input 运行（不加载照片）。
/// 覆盖：NSEvent 必须按类型取值（一次性读取全部字段时，对鼠标/键盘事件抛 NSInternalInconsistencyException
/// 被 ObjC 桥吞掉，导致主图右键菜单、空首屏点击乃至全部快捷键失效）、空首屏左键打开文件、主图右键弹出原生上下文菜单、
/// 顶边拖动区双击按系统偏好缩放/最小化、照片拖动会话隔离（标题栏消费按下后不得沿用旧拖动锚点；用独立视图与合成小纹理验证）。
/// 点击直接投递到主图视图（与胶片栏回归一致），因为冒烟进程非最前台窗口时系统不会派发首击。</summary>
internal static class NativeInputAcceptance
{
    /// <summary>执行输入回归并写出检查清单。</summary>
    internal static async Task RunAsync(MacMainWindow window, MacNativeSettingsPresenter settings, string output)
    {
        var checks = new List<string>();
        await Task.Delay(400);
        var photo = window.Photo;
        if (window.Session.Image != null) throw new InvalidOperationException("输入回归要求未加载照片的空窗口");

        // 1) 各事件类型只读取对应字段并映射到正确手势（回归根因）。
        VerifyGestureMapping(window.Main.Settings, checks);

        // 2) 空首屏结构：提示可见、主图铺满展示区、提示不拦截点击。
        var pane = photo.Superview ?? throw new InvalidOperationException("主图缺少父视图");
        var fields = pane.Subviews.OfType<NSTextField>().ToArray();
        var detail = fields.Single(field => field.StringValue == PhotoHintText.EmptyDesktopDetail);
        var title = fields.Single(field => field.StringValue == MacProductInfo.DisplayName);
        if (detail.Hidden || title.Hidden) throw new InvalidOperationException("空首屏主标题或副标题被隐藏");
        var parts = PhotoHintText.EmptyDetailParts(touch: false);
        using var text = detail.AttributedStringValue;
        var separatorColor = text.GetAttribute(NSStringAttributeKey.ForegroundColor, parts.Prefix.Length, out _);
        var leftGap = text.GetAttribute(NSStringAttributeKey.KerningAdjustment, parts.Prefix.Length - 1, out _) as NSNumber;
        var rightGap = text.GetAttribute(NSStringAttributeKey.KerningAdjustment, parts.Prefix.Length, out _) as NSNumber;
        if (title.TextColor?.IsEqual(MacDesignColors.Argb(DesignTokens.ColorTextPrimary)) != true
            || detail.TextColor?.IsEqual(MacDesignColors.Argb(DesignTokens.ColorTextSecondary)) != true
            || separatorColor?.IsEqual(MacDesignColors.Argb(DesignTokens.ColorTextTertiary)) != true
            || leftGap?.DoubleValue != DesignTokens.ImageHintSeparatorGap || rightGap?.DoubleValue != DesignTokens.ImageHintSeparatorGap)
            throw new InvalidOperationException("空首屏文字颜色或斜线留白未取共享令牌");
        if (photo.Frame != pane.Bounds) throw new InvalidOperationException($"主图未铺满展示区域：photo={photo.Frame} pane={pane.Bounds}");
        var fit = photo.FitArea;
        var center = new CGPoint(fit.X + fit.Width / 2, fit.Y + fit.Height / 2);
        if (title.Frame.Height != DesignTokens.ImageHintTitleLineHeight || detail.Frame.Height != DesignTokens.ImageHintDetailLineHeight
            || detail.Frame.Y - title.Frame.Bottom != DesignTokens.ImageHintRowGap
            || Math.Abs((title.Frame.Top + detail.Frame.Bottom) / 2 - center.Y) > 0.5)
            throw new InvalidOperationException("空首屏两行未按令牌整体居中");
        if (title.HitTest(center) != null || detail.HitTest(center) != null)
            throw new InvalidOperationException("空首屏提示未透传点击");
        checks.Add("empty state: tokenized text, row geometry and separator, centered and passes clicks through");

        // 3) 键盘路径：默认绑定的方向键必须被主窗口消费。
        var location = photo.ConvertPointToView(center, null);
        using (var next = NSEvent.KeyEvent(NSEventType.KeyDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                   window.Window.WindowNumber, null!, "\u001c", "\u001c", false, 124))
        {
            if (photo.InputHandler?.Invoke(next!) != true) throw new InvalidOperationException("默认绑定的下一页方向键未被主窗口消费");
        }
        checks.Add("keyboard: bound arrow key reaches shared command table through photo input handler");

        // 3b) INPUT-05：重复按键不执行增强；空照片时首次按键也只消费事件，不开启增强会话。
        bool enhanced = window.Session.IsEnhanced;
        using (var repeated = NSEvent.KeyEvent(NSEventType.KeyDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                   window.Window.WindowNumber, null!, "e", "e", true, 14))
        {
            if (photo.InputHandler?.Invoke(repeated!) != true) throw new InvalidOperationException("非可重复命令的重复按键未被消费");
            if (window.Session.IsEnhanced != enhanced) throw new InvalidOperationException("按住重复错误触发了不可重复命令");
        }
        using (var first = NSEvent.KeyEvent(NSEventType.KeyDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                   window.Window.WindowNumber, null!, "e", "e", false, 14))
        {
            if (photo.InputHandler?.Invoke(first!) != true) throw new InvalidOperationException("首次按键未被主窗口消费");
            if (window.Session.IsEnhanced != enhanced) throw new InvalidOperationException("无照片时增强快捷键仍改变了会话状态");
        }
        checks.Add("key repeat: non-repeatable command consumes repeats; empty-state enhance key does not change session state");

        // 4) 空首屏左键打开文件选择器（用桩实现避免模态面板阻塞）。
        var stub = new RecordingFilePicker();
        FilePicker.Initialize(stub);
        try
        {
            using var click = NSEvent.MouseEvent(NSEventType.LeftMouseDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("左键事件创建失败");
            photo.MouseDown(click);
            for (int attempt = 0; attempt < 40 && !stub.Requested; attempt++) await Task.Delay(25);
            if (!stub.Requested) throw new InvalidOperationException("空首屏左键未打开文件选择器");
            checks.Add("empty state: left click opens file picker");
        }
        finally { FilePicker.Initialize(new MacFilePicker()); }

        // 4b) INPUT-03/10：只有主图分区内的左键打开选择器；筛选条、控制栏、标题栏与窗口外都不响应。
        await VerifyEmptyStateClickScopeAsync(window, photo, checks);

        // 5) 主图右键弹出原生上下文菜单（放行到 base.RightMouseDown 的路径）。
        VerifyContextMenu(window, photo, location, checks);

        // 5b) STATE-03：评分失败等非模态提示条替换旧提示、4 秒后自动消失，不抢焦点。
        window.ShowToast("提示 A");
        window.ShowToast("提示 B");
        if (!window.StatusToast.IsVisible || window.StatusToast.Text != "提示 B")
            throw new InvalidOperationException("新提示未替换旧提示");
        await Task.Delay(PhotoViewer.Core.Design.DesignTokens.MotionStatusToastDuration + 300);
        if (window.StatusToast.IsVisible) throw new InvalidOperationException("提示条未在停留时长后自动消失");
        checks.Add("toast: new message replaces the old one and auto-hides after the 4s dwell");

        // 6) 隐藏式标题栏(FullSizeContentView)不会自带系统“双击标题栏”动作，验证顶边拖动区自实现。
        await VerifyTitlebarDoubleClick(window, checks);

        // 6b) 照片拖动会话隔离：标题栏按下被窗口消费后，旧拖动锚点不得继续驱动主图平移。
        VerifyDragSessionIsolation(window, checks);

        // 6c) INPUT-03/04/06：触控板智能缩放、适应态双指轻扫翻页与捏合倍率保护。
        VerifyTrackpadGestures(window, checks);

        // 6d) SHELL-02：直接触控顶部热区展开、其他位置关闭，并避开行布局筛选挖空。
        await VerifyTitlebarDirectTouchAsync(window, checks);

        // 6e) ANALYSIS-04：按住细节瓦片跨瓦片滑切并拖到空白清除绿框。
        await VerifyDetailPreviewPressAsync(window, checks);

        // 6f) FILM-05 / RATING-04 / RATING-07：仅直接触控长按打开卡片星级弹窗。
        await VerifyCardRatingPopupTouchAsync(window, checks);

        // 7) 退出路径：从未展示过设置窗口时关闭设置必须是空操作，不得去调尚未载入的设置动态库
        //    （退出时 WillTerminate 会调用它；修复前函数指针为 null，直接跳到地址 0 SIGSEGV）。
        if (settings.IsPresented) throw new InvalidOperationException("输入回归不应先打开设置窗口");
        await settings.CloseWindowAsync();
        checks.Add("shutdown: closing a never-presented settings window is a no-op and does not touch the unloaded settings dylib");

        await File.WriteAllLinesAsync(Path.Combine(output, "native-input-checks.txt"), checks);
        Console.WriteLine("[NativeSmoke] PASS input");
    }

    /// <summary>
    /// SHELL-02：直接触控顶部热区展开标题栏，触摸窗口中部收起；行布局筛选挖空处留给筛选控件，
    /// 触摸该挖空处不得展开标题栏。
    /// </summary>
    private static async Task VerifyTitlebarDirectTouchAsync(MacMainWindow window, List<string> checks)
    {
        var main = window.Main;
        var settings = main.Settings;
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        var originalFrame = window.Window.Frame;
        var originalMode = settings.LayoutMode;
        bool originalFilm = main.IsThumbnailViewVisible;
        try
        {
            window.Window.SetContentSize(new CGSize(1200, 850));
            settings.LayoutMode = LayoutMode.Row;
            main.IsThumbnailViewVisible = true;
            await Task.Delay(150);
            if (!main.IsRowLayout || window.IsTitlebarPersistent)
                throw new InvalidOperationException("标题栏直触回归需要行布局非常驻标题栏");
            window.ShowTitlebarForTesting(false);
            var zones = window.DragZones;
            bool Visible() => !zones[0].Hidden && !zones[1].Hidden;
            double width = (double)root.Bounds.Width, height = (double)root.Bounds.Height;
            window.HandleTitlebarDirectTouch(new CGPoint(width / 2, height / 2));
            if (Visible()) throw new InvalidOperationException("标题栏直触回归初始未收起");
            var union = window.FilterUnionFrame;
            double hotY = Math.Min(5, DesignTokens.ShellTitlebarHotzoneHeight / 2);
            double[] candidates = [5, width - 5, (double)union.X - 20, (double)union.X + (double)union.Width + 20];
            double outsideX = candidates.First(x =>
                x > 0 && x < width && !(x >= (double)union.X && x <= (double)union.X + (double)union.Width));
            window.HandleTitlebarDirectTouch(new CGPoint(outsideX, hotY));
            if (!Visible()) throw new InvalidOperationException($"触摸顶部热区（x={outsideX:0.##}）未展开标题栏");
            window.HandleTitlebarDirectTouch(new CGPoint(width / 2, height / 2));
            if (Visible()) throw new InvalidOperationException("触摸窗口中部未收起标题栏");
            double cutoutX = (double)union.X + (double)union.Width / 2;
            window.HandleTitlebarDirectTouch(new CGPoint(cutoutX, hotY));
            if (Visible()) throw new InvalidOperationException("触摸行布局筛选挖空处错误展开了标题栏");
            checks.Add("titlebar direct touch: top hotzone outside the row filter cutout expands, mid-window touch collapses, filter cutout touch does not expand");
        }
        finally
        {
            window.HandleTitlebarDirectTouch(new CGPoint((double)root.Bounds.Width / 2, (double)root.Bounds.Height / 2));
            window.ShowTitlebarForTesting(false);
            settings.LayoutMode = originalMode;
            main.IsThumbnailViewVisible = originalFilm;
            window.Window.SetFrame(originalFrame, true);
            await Task.Delay(120);
        }
    }

    /// <summary>
    /// ANALYSIS-04：按住细节预览瓦片点亮主图绿框，拖入另一细节瓦片切换目标，拖到面板空白清除。
    /// </summary>
    private static async Task VerifyDetailPreviewPressAsync(MacMainWindow window, List<string> checks)
    {
        var main = window.Main;
        var panel = window.Analysis;
        var originalFrame = window.Window.Frame;
        var originalMode = main.Settings.LayoutMode;
        bool originalAnalysis = main.IsAnalysisViewVisible;
        var originalFile = main.CurrentFile;
        var file = new ImageFile(new LocalFileRef(FixturePaths.Resolve("jpeg", "color-srgb.jpg")));
        try
        {
            window.Window.SetContentSize(new CGSize(1200, 850));
            main.Settings.LayoutMode = LayoutMode.Row;
            main.CurrentFile = file;
            main.IsAnalysisViewVisible = true;
            await file.LoadExifDataAsync();
            typeof(ImageFile).GetProperty(nameof(ImageFile.ExifData))!.GetSetMethod(true)!.Invoke(file, new object[]
            {
                new ExifData
                {
                    ImageWidth = 1000,
                    ImageHeight = 1000,
                    SonyFocusPosition = (1000, 1000, 250, 250),
                    SonyFocusFrameSize = (200, 200),
                },
            });
            if (!await WaitForAsync(() =>
                {
                    var previews = panel.TileViews.OfType<MacDetailPreview>().ToArray();
                    return previews.Length >= 2
                        && previews.All(preview => preview.Frame.Width > 0 && preview.Frame.Height > 0)
                        && window.Session.Image != null;
                }, 80))
            {
                var previews = panel.TileViews.OfType<MacDetailPreview>().ToArray();
                throw new InvalidOperationException(
                    $"细节预览滑切回归未能准备两张细节瓦片：previews={previews.Length}, " +
                    $"frames=[{string.Join(",", previews.Select(preview => preview.Frame))}], " +
                    $"image={(window.Session.Image == null ? "null" : "ready")}, " +
                    $"focus={panel.Presenter.FocusTile.CenterU:0.##}/{panel.Presenter.FocusTile.CenterV:0.##}, " +
                    $"tiles={panel.Presenter.Tiles.Count}, visible={main.IsAnalysisViewVisible}, bounds={panel.Bounds}");
            }

            var views = panel.TileViews;
            var tiles = panel.Presenter.Tiles;
            var detailIndices = Enumerable.Range(0, Math.Min(views.Count, tiles.Count))
                .Where(index => tiles[index].Kind == AnalysisTileKind.Detail)
                .Take(2)
                .ToArray();
            if (detailIndices.Length < 2) throw new InvalidOperationException("分析栏缺少两张细节预览瓦片");
            var first = (MacDetailPreview)views[detailIndices[0]];
            var second = (MacDetailPreview)views[detailIndices[1]];
            var firstTile = tiles[detailIndices[0]];
            var secondTile = tiles[detailIndices[1]];

            NSEvent Mouse(NSEventType type, CGPoint windowPoint)
                => NSEvent.MouseEvent(type, windowPoint, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                    window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException($"{type} 事件创建失败");
            void RequireHighlightAt(AnalysisTile tile, string label)
            {
                if (!window.DetailHighlightVisible)
                    throw new InvalidOperationException($"{label}：细节按压未点亮主图绿框");
                var active = window.DetailHighlightFrame;
                var image = window.Session.Image ?? throw new InvalidOperationException("细节按压回归缺少展示图");
                bool swapped = image.Orientation is >= 5 and <= 8;
                double imageWidth = swapped ? image.Height : image.Width;
                double imageHeight = swapped ? image.Width : image.Height;
                double cropSide = Math.Min(panel.CropPixels, Math.Min(imageWidth, imageHeight));
                double width = tile.FocusFrameWidth ?? cropSide / imageWidth;
                double height = tile.FocusFrameHeight ?? cropSide / imageHeight;
                double u = tile.FocusFrameWidth.HasValue ? tile.CenterU
                    : Math.Clamp(tile.CenterU, width / 2, 1 - width / 2);
                double v = tile.FocusFrameHeight.HasValue ? tile.CenterV
                    : Math.Clamp(tile.CenterV, height / 2, 1 - height / 2);
                var expected = window.Photo.ViewPoint(u, v);
                double cx = (double)active.X + (double)active.Width / 2;
                double cy = (double)active.Y + (double)active.Height / 2;
                if (Math.Abs(cx - (double)expected.X) > 2 || Math.Abs(cy - (double)expected.Y) > 2)
                    throw new InvalidOperationException($"{label}：绿框中心 ({cx:0.##},{cy:0.##}) 与目标瓦片中心 ({expected.X:0.##},{expected.Y:0.##}) 不符");
            }

            using (var down = Mouse(NSEventType.LeftMouseDown, CenterInWindow(first)))
                first.MouseDown(down);
            RequireHighlightAt(firstTile, "按住细节瓦片");
            using (var drag = Mouse(NSEventType.LeftMouseDragged, CenterInWindow(second)))
                first.MouseDragged(drag);
            RequireHighlightAt(secondTile, "拖入另一细节瓦片");
            CGPoint? blankPanel = null;
            foreach (var candidate in new[]
                     {
                         new CGPoint(1, 1),
                         new CGPoint((double)panel.Bounds.Width - 1, (double)panel.Bounds.Height - 1),
                         new CGPoint((double)panel.Bounds.Width - 1, 1),
                         new CGPoint(1, (double)panel.Bounds.Height - 1),
                     })
                if (!panel.TileViews.Any(view => view.Frame.Contains(candidate)))
                {
                    blankPanel = candidate;
                    break;
                }
            if (blankPanel is not { } blank)
                throw new InvalidOperationException("分析栏没有可供拖出清除的空白区域");
            var blankWindow = panel.ConvertPointToView(blank, null);
            using (var drag = Mouse(NSEventType.LeftMouseDragged, blankWindow))
                first.MouseDragged(drag);
            if (window.DetailHighlightVisible) throw new InvalidOperationException("细节按压拖到空白后未清除绿框");
            using (var up = Mouse(NSEventType.LeftMouseUp, blankWindow))
                first.MouseUp(up);
            if (window.DetailHighlightVisible) throw new InvalidOperationException("细节按压抬起后绿框未保持清除");
            checks.Add("detail preview press: pressing a tile lights its green box, dragging to the other detail tile retargets it, dragging to blank clears it");
        }
        finally
        {
            panel.ClearDetailHighlight();
            main.IsAnalysisViewVisible = originalAnalysis;
            main.CurrentFile = originalFile;
            main.Settings.LayoutMode = originalMode;
            window.Window.SetFrame(originalFrame, true);
            await Task.Delay(150);
        }
    }

    /// <summary>
    /// FILM-05 / RATING-04 / RATING-07：卡片星级弹窗只由直接触控长按回调打开，
    /// 普通鼠标左键按下与右键按下都不会打开，也不触达卡片星级弹窗回调。
    /// </summary>
    private static async Task VerifyCardRatingPopupTouchAsync(MacMainWindow window, List<string> checks)
    {
        var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
        var file = new ImageFile(new LocalFileRef(FixturePaths.Resolve("jpeg", "color-srgb.jpg")));
        var source = new SingleCardSource();
        var filmstrip = window.Filmstrip;
        var originalSource = filmstrip.DataSource;
        MacThumbnailItem? item = null;
        NSView? cardView = null;
        var popover = window.RatingSourcesPopover;
        try
        {
            filmstrip.DataSource = source;
            filmstrip.ReloadData();
            filmstrip.LayoutSubtreeIfNeeded();
            if (source.Item == null && !await WaitForAsync(() => source.Item != null, 20))
            {
                await Task.Delay(60);
                filmstrip.LayoutSubtreeIfNeeded();
            }
            item = source.Item ?? filmstrip.GetItem(NSIndexPath.FromItemSection(0, 0)) as MacThumbnailItem
                ?? throw new InvalidOperationException("输入回归无法创建胶片卡片");
            int popupRequests = 0;
            item.Bind(file, true, _ => { }, (_, _) => { },
                showCardRatingPopup: (target, anchor) =>
                {
                    popupRequests++;
                    window.ShowCardTouchRatingPopup(target, anchor);
                });
            cardView = item.View;
            cardView.RemoveFromSuperview();
            cardView.Frame = new CGRect(60, 120, cardView.Frame.Width, cardView.Frame.Height);
            root.AddSubview(cardView);
            popover.Close();
            using (var click = Click(window, CenterInWindow(cardView)))
                cardView.MouseDown(click);
            if (popupRequests != 0 || popover.IsOpen)
                throw new InvalidOperationException("普通鼠标按下错误触发了卡片星级弹窗");
            using (var right = NSEvent.MouseEvent(NSEventType.RightMouseDown, CenterInWindow(cardView), 0,
                       NSProcessInfo.ProcessInfo.SystemUptime, window.Window.WindowNumber, null!, 1, 1, 1)
                   ?? throw new InvalidOperationException("右键事件创建失败"))
            {
                var rootMenu = root.Menu;
                using var cancel = NSTimer.CreateTimer(0.15, _ => rootMenu?.CancelTracking());
                NSRunLoop.Main.AddTimer(cancel, NSRunLoopMode.Common);
                try { cardView.RightMouseDown(right); }
                finally { cancel.Invalidate(); }
            }
            if (popupRequests != 0 || popover.IsOpen)
                throw new InvalidOperationException("鼠标右键错误触发了卡片星级弹窗");
            item.TriggerDirectTouchLongPressForTesting();
            if (popupRequests != 1)
                throw new InvalidOperationException($"直接触控长按回调次数错误：{popupRequests}");
            if (!await WaitForAsync(() => popover.IsOpen))
                throw new InvalidOperationException("卡片直触长按未打开星级弹窗");
            if (popover.EntryViews.Count != 1)
                throw new InvalidOperationException($"卡片星级弹窗条目数错误：{popover.EntryViews.Count}");
            var entry = popover.EntryViews[0];
            if (entry.Name.StringValue != file.DisplayName
                || entry.Status.StringValue != (ShotTimeText.FormatShortShotTime(file.PhotoDate) ?? string.Empty)
                || entry.Stars.Count != 6
                || !entry.Badge.Hidden)
                throw new InvalidOperationException("卡片星级弹窗未按文件名/时间/星排渲染单条目");
            popover.Close();
            if (!await WaitForAsync(() => !popover.IsOpen))
                throw new InvalidOperationException("卡片星级弹窗未关闭");
            checks.Add("card rating popup: only the direct-touch long-press callback opens the single-card rating popover; left mouse down and right mouse down do not");
        }
        finally
        {
            popover.Close();
            cardView?.RemoveFromSuperview();
            filmstrip.DataSource = originalSource;
            filmstrip.ReloadData();
        }
    }

    /// <summary>
    /// INPUT-03/10：空态只有主图分区内的左键打开文件选择器。筛选条控件、控制栏命令按钮、标题栏（交通灯）
    /// 区域与窗口外都不打开选择器，点击照常归各自控件；主图分区内（包括提示文字所在位置）只打开一次。
    /// </summary>
    private static async Task VerifyEmptyStateClickScopeAsync(MacMainWindow window, MetalPhotoView photo, List<string> checks)
    {
        var stub = new RecordingFilePicker();
        FilePicker.Initialize(stub);
        try
        {
            var command = window.ControlBar.Commands.Values.FirstOrDefault()
                ?? throw new InvalidOperationException("控制栏没有可点的命令按钮");
            var root = window.Window.ContentView ?? throw new InvalidOperationException("原生内容视图缺失");
            (string Name, CGPoint Point)[] blocked =
            [
                ("筛选条", CenterInWindow(window.FilterBarClickTarget)),
                ("控制栏", CenterInWindow(command)),
                ("标题栏", new CGPoint(30, (double)root.Bounds.Height - 15)),
                ("窗口外", new CGPoint(-20, 20)),
            ];
            foreach (var (name, point) in blocked)
            {
                using var click = Click(window, point);
                if (window.TryOpenEmptyStatePicker(click))
                    throw new InvalidOperationException($"空态点击{name}打开了文件选择器（应交给该分区自己的控件）");
            }
            using (var overlay = new NSButton(new CGRect(photo.Superview!.Frame.X + 20, photo.Superview.Frame.Y + 100, 60, 40)))
            {
                root.AddSubview(overlay);
                using var covered = Click(window, CenterInWindow(overlay));
                if (window.TryOpenEmptyStatePicker(covered)) throw new InvalidOperationException("主图兄弟控件被空态抢占");
                overlay.RemoveFromSuperview();
            }
            bool film = window.Main.IsThumbnailViewVisible, controls = window.Main.IsControlViewVisible;
            window.Main.IsThumbnailViewVisible = false;
            window.Main.IsControlViewVisible = false;
            await Task.Delay(80);
            foreach (var kind in new[] { NSWindowButton.CloseButton, NSWindowButton.MiniaturizeButton, NSWindowButton.ZoomButton })
            {
                var traffic = window.Window.StandardWindowButton(kind)!;
                using var trafficClick = Click(window, CenterInWindow(traffic));
                if (window.TryOpenEmptyStatePicker(trafficClick)) throw new InvalidOperationException("主图铺满时交通灯被空态抢占");
            }
            using (var titleClick = Click(window, window.DragZones[0].ConvertPointToView(new CGPoint(100, 10), null)))
                if (window.TryOpenEmptyStatePicker(titleClick)) throw new InvalidOperationException("未悬停的标题拖动区被空态抢占");
            window.Main.IsThumbnailViewVisible = film;
            window.Main.IsControlViewVisible = controls;
            await Task.Delay(120);
            if (stub.FileRequested != 0)
                throw new InvalidOperationException($"空态点击主图以外的分区仍请求了 {stub.FileRequested} 次文件选择器");

            using var photoClick = Click(window, CenterInWindow(photo));
            if (!window.TryOpenEmptyStatePicker(photoClick))
                throw new InvalidOperationException("空态主图分区内的左键未打开文件选择器");
            for (int attempt = 0; attempt < 40 && stub.FileRequested == 0; attempt++) await Task.Delay(25);
            if (stub.FileRequested != 1)
                throw new InvalidOperationException($"空态点击主图应只打开一次文件选择器（实际 {stub.FileRequested}）");
            var next = window.Main.Settings.Hotkeys.Single(item => item.Command == "Next");
            var binding = next.PrimaryHotkey;
            try
            {
                next.PrimaryHotkey = AppGesture.FromMouse(new MouseGestureEx(MouseAction.LeftClick));
                photo.MouseDown(photoClick);
                await Task.Delay(100);
                if (stub.FileRequested != 1) throw new InvalidOperationException("空态拦截破坏了用户左键绑定优先级");
            }
            finally { next.PrimaryHotkey = binding; }
            checks.Add("empty state: full native hit tree excludes sibling overlays, traffic lights and title drag zones even with all bars hidden; user left binding remains first; only valid photo click opens picker once");
        }
        finally { FilePicker.Initialize(new MacFilePicker()); }
    }

    /// <summary>视图中心在窗口坐标中的位置。</summary>
    private static CGPoint CenterInWindow(NSView view)
        => view.ConvertPointToView(new CGPoint(view.Bounds.Width / 2, view.Bounds.Height / 2), null);

    /// <summary>在窗口坐标处合成一次真实左键按下。</summary>
    private static NSEvent Click(MacMainWindow window, CGPoint point)
        => NSEvent.MouseEvent(NSEventType.LeftMouseDown, point, 0, NSProcessInfo.ProcessInfo.SystemUptime,
            window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("左键事件创建失败");

    /// <summary>标题栏双击回归：顶边拖动区内的左键双击经原生视图回调按系统偏好 AppleActionOnDoubleClick
    /// 分派缩放/最小化/不动作，区外双击不得被接管。
    /// 断言语义 —— 默认(未设或 Maximize)双击把非标准帧放大到标准帧；None 完全不动；Minimize 最小化并可还原；
    /// 主图中心双击既不被消费也不动窗口（主图自己的双击是缩放适应）。
    /// 只断言“放大”方向：AppKit 的“用户帧”由用户手动改尺寸记录，程序化设帧不会写回，故反向还原不可判定。
    /// 结束后删除应用域覆盖并还原窗口，不影响用户系统偏好与当前窗口几何。</summary>
    private static async Task VerifyTitlebarDoubleClick(MacMainWindow window, List<string> checks)
    {
        var preferences = NSUserDefaults.StandardUserDefaults;
        const string key = MacMainWindow.TitlebarDoubleClickPreference;
        var zone = window.DragZones[0];
        if (zone.Frame.Width < 1 || zone.Frame.Height < 1) throw new InvalidOperationException($"顶边拖动区未布局，双击无法命中：{zone.Frame}");
        var original = window.Window.Frame;
        try
        {
            window.Window.SetFrame(new CGRect(original.X, original.Y,
                Math.Max(window.Window.MinSize.Width, original.Width - 200),
                Math.Max(window.Window.MinSize.Height, original.Height - 200)), true);
            await Task.Delay(80);
            if (window.Window.IsZoomed) throw new InvalidOperationException("回归用窗口帧仍处于标准(缩放)尺寸，无法判定双击缩放");

            // 命中区内之前，先确认区外(主图中心)的双击不会被标题栏接管。
            var photoCentre = window.Photo.ConvertPointToView(new CGPoint(window.Photo.Bounds.Width / 2, window.Photo.Bounds.Height / 2), null);
            if (DoubleClick(window, photoCentre)) throw new InvalidOperationException("主图中心的双击被标题栏接管，会吞掉主图自身的双击缩放");

            if (preferences.StringForKey(key) is null or "Maximize")
            {
                if (!DoubleClick(window, ZonePoint(zone))) throw new InvalidOperationException("顶边拖动区内的双击未被标题栏接管");
                if (!await WaitForAsync(() => window.Window.IsZoomed)) throw new InvalidOperationException("未设置/最大化偏好下双击未把窗口放大到标准尺寸");
                checks.Add("titlebar: double click inside the top drag zone zooms to the standard frame (system default / Maximize)");
                window.Window.SetFrame(original, true);
                await Task.Delay(80);
            }

            preferences.SetString("None", key);
            var frozen = window.Window.Frame;
            if (!DoubleClick(window, ZonePoint(zone))) throw new InvalidOperationException("偏好 None 时顶边拖动区内的双击未被标题栏接管");
            await Task.Delay(120);
            if (window.Window.Frame != frozen || window.Window.IsMiniaturized) throw new InvalidOperationException("偏好 None 时双击仍改变了窗口状态");
            checks.Add("titlebar: AppleActionOnDoubleClick=None leaves the window untouched");

            preferences.SetString("Minimize", key);
            if (!DoubleClick(window, ZonePoint(zone))) throw new InvalidOperationException("偏好 Minimize 时顶边拖动区内的双击未被标题栏接管");
            if (!await WaitForAsync(() => window.Window.IsMiniaturized)) throw new InvalidOperationException("偏好 Minimize 时双击未最小化窗口");
            window.Window.Deminiaturize(null);
            if (!await WaitForAsync(() => !window.Window.IsMiniaturized)) throw new InvalidOperationException("最小化后无法还原窗口");
            checks.Add("titlebar: AppleActionOnDoubleClick=Minimize minimises the window");
            checks.Add("titlebar: double click outside the drag zone is left to the view under the cursor");
        }
        finally
        {
            // 原生壳不写该键(读的是系统全局域)，删掉应用域覆盖即恢复用户设置。
            preferences.RemoveObject(key);
            if (window.Window.IsMiniaturized) window.Window.Deminiaturize(null);
            window.Window.SetFrame(original, true);
        }
    }

    /// <summary>
    /// 照片拖动会话隔离：标题栏按下被 WindowInputHandler 消费、或一次拖动以系统窗口拖动结束后，主图不得沿用
    /// 上一次 MouseDown 留下的锚点继续平移。用独立 MetalPhotoView 与不置前的独立窗口验证，不触碰主图与加载会话：
    /// 无按下的孤立拖动无效；真实按下-拖动按视图点增量平移且倍率不变；抬起后的拖动无效；
    /// 有效拖动未抬起时再被标题栏消费的按下先清掉旧锚点，多处标题坐标拖动都不移动；随后真实的按下-拖动仍生效。
    /// </summary>
    private static void VerifyDragSessionIsolation(MacMainWindow window, List<string> checks)
    {
        var mainCentre = window.Photo.ViewCenter;
        var mainScale = window.Photo.PointScale;
        var frame = new CGRect(0, 0, 400, 300);
        var content = new NSView(frame);
        var frameWindow = new NSWindow(frame, NSWindowStyle.Borderless, NSBackingStore.Buffered, false);
        var photo = new MetalPhotoView(frame);
        var originalResponder = frameWindow.FirstResponder;
        bool consumed = false;
        photo.WindowInputHandler = _ => consumed;
        try
        {
            frameWindow.ContentView = content;
            content.AddSubview(photo);
            if (!ReferenceEquals(photo.Window, frameWindow) || frameWindow.IsVisible)
                throw new InvalidOperationException("独立拖动回归的视图未挂在不置前的独立窗口上");
            using var image = new DecodedImage(new byte[32], 2, 2, 16, PixelEncoding.RgbaF16,
                ImageColorSpace.LinearSrgb, sourceWidth: 6000, sourceHeight: 4000);
            photo.SetImage(image, 1);
            photo.ZoomToPhysical(1);
            bool pannable = double.IsFinite(photo.PointScale)
                && photo.DisplayWidth * photo.PointScale > (double)photo.Bounds.Width
                && photo.DisplayHeight * photo.PointScale > (double)photo.Bounds.Height;
            if (photo.IsFit || !pannable)
                throw new InvalidOperationException($"独立拖动会话未进入可平移的物理 100%：倍率={photo.PhysicalScale} 视图={photo.Bounds}");

            NSEvent Mouse(NSEventType type, CGPoint point)
                => NSEvent.MouseEvent(type, photo.ConvertPointToView(point, null), 0, NSProcessInfo.ProcessInfo.SystemUptime,
                    frameWindow.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException($"{type} 事件创建失败");
            void Down(CGPoint point) { using var e = Mouse(NSEventType.LeftMouseDown, point); photo.MouseDown(e); }
            void Drag(CGPoint point) { using var e = Mouse(NSEventType.LeftMouseDragged, point); photo.MouseDragged(e); }
            void Up(CGPoint point) { using var e = Mouse(NSEventType.LeftMouseUp, point); photo.MouseUp(e); }

            var scale = photo.PointScale;
            var centre = photo.ViewPoint(.5, .5);
            void Expect(string label, double deltaX, double deltaY)
            {
                var now = photo.ViewPoint(.5, .5);
                double movedX = (double)now.X - (double)centre.X, movedY = (double)now.Y - (double)centre.Y;
                if (Math.Abs(movedX - deltaX) > .01 || Math.Abs(movedY - deltaY) > .01)
                    throw new InvalidOperationException($"{label}：视图点位移 ({movedX}, {movedY})，预期 ({deltaX}, {deltaY})");
                if (Math.Abs(photo.PointScale - scale) > 1e-6)
                    throw new InvalidOperationException($"{label}：倍率 {scale} → {photo.PointScale}");
                centre = now;
            }

            Drag(new CGPoint(260, 210));
            Expect("没有 MouseDown 的孤立拖动", 0, 0);

            Down(new CGPoint(200, 150));
            Drag(new CGPoint(240, 175));
            Expect("正常按下-拖动", 40, 25);

            Up(new CGPoint(240, 175));
            Drag(new CGPoint(300, 220));
            Expect("MouseUp 之后的拖动", 0, 0);

            Down(new CGPoint(150, 140));
            Drag(new CGPoint(170, 155));
            Expect("第二次正常按下-拖动", 20, 15);

            consumed = true;
            foreach (var (down, drag) in new[]
                     {
                         (new CGPoint(16, 284), new CGPoint(140, 120)),
                         (new CGPoint(200, 292), new CGPoint(60, 200)),
                         (new CGPoint(384, 288), new CGPoint(250, 60)),
                     })
            {
                Down(down);
                Drag(drag);
                Expect($"标题栏按下 {down} 后拖动", 0, 0);
            }

            consumed = false;
            Down(new CGPoint(100, 100));
            Drag(new CGPoint(130, 120));
            Expect("标题栏消费后的正常按下-拖动", 30, 20);

            if (window.Photo.ViewCenter != mainCentre || window.Photo.PointScale != mainScale)
                throw new InvalidOperationException("独立拖动会话回归改动了主窗口照片视口");
            checks.Add("drag session: orphan drag, drag after mouse-up and title-bar consumed presses never pan the photo at unchanged zoom");
            checks.Add("drag session: a real press-drag pans by the exact view-point delta, and a consumed press clears the stale anchor at every title-bar coordinate");
        }
        finally
        {
            photo.RemoveFromSuperview();
            if (originalResponder != null) frameWindow.MakeFirstResponder(originalResponder);
            photo.Dispose();
            frameWindow.Dispose();
            content.Dispose();
        }
    }

    /// <summary>
    /// INPUT-03/04/06：用独立 <see cref="MetalPhotoView"/> 与合成小纹理验证触控板链路，
    /// 不触碰主窗口视口与加载会话：双指轻点智能缩放适应 ⇄ 100%；适应态四向轻扫翻页且忽略惯性阶段；
    /// 反向折返与放大态不翻页；连续缩放因子钳制在安全区间且倍率保持有效。
    /// </summary>
    private static void VerifyTrackpadGestures(MacMainWindow window, List<string> checks)
    {
        var mainCentre = window.Photo.ViewCenter;
        var mainScale = window.Photo.PointScale;
        var frame = new CGRect(0, 0, 400, 300);
        var content = new NSView(frame);
        var frameWindow = new NSWindow(frame, NSWindowStyle.Borderless, NSBackingStore.Buffered, false);
        var photo = new MetalPhotoView(frame);
        var originalResponder = frameWindow.FirstResponder;
        int swipes = 0, lastDirection = 0;
        photo.SwipeRequested += direction => { swipes++; lastDirection = direction; };
        try
        {
            frameWindow.ContentView = content;
            content.AddSubview(photo);
            using var image = new DecodedImage(new byte[32], 2, 2, 16, PixelEncoding.RgbaF16,
                ImageColorSpace.LinearSrgb, sourceWidth: 6000, sourceHeight: 4000);
            photo.SetImage(image, 1);
            if (!photo.IsFit) throw new InvalidOperationException("独立触控板回归未从适应态开始");

            var center = new CGPoint(200, 150);
            photo.SmartMagnifyAt(center);
            if (photo.IsFit) throw new InvalidOperationException("双指轻点智能缩放未从适应态切到 100%");
            if (Math.Abs(photo.PhysicalScale - 1) > 1e-6)
                throw new InvalidOperationException($"双指轻点智能缩放未到物理 100%：{photo.PhysicalScale}");
            photo.SmartMagnifyAt(center);
            if (!photo.IsFit) throw new InvalidOperationException("再次双指轻点未切回适应态");

            void Phase(NSEventPhase phase, double dx, double dy, double timestamp, bool momentum = false)
                => photo.ApplyTrackpadSwipePhase(phase, dx, dy, timestamp, momentum);
            void ExpectSwipe(string label, double dx, double dy, int expected)
            {
                swipes = 0; lastDirection = 0;
                Phase(NSEventPhase.Began, 0, 0, 10);
                Phase(NSEventPhase.Changed, dx * .5, dy * .5, 10.05);
                Phase(NSEventPhase.Ended, dx * .5, dy * .5, 10.1);
                if (swipes != 1 || lastDirection != expected)
                    throw new InvalidOperationException($"{label}：触发 {swipes} 次、方向 {lastDirection}，预期 1 次、方向 {expected}");
            }
            ExpectSwipe("适应态左滑", -200, 0, 1);
            ExpectSwipe("适应态上滑", 0, -200, 1);
            ExpectSwipe("适应态右滑", 200, 0, -1);
            ExpectSwipe("适应态下滑", 0, 200, -1);

            swipes = 0;
            Phase(NSEventPhase.Began, 0, 0, 20, momentum: true);
            Phase(NSEventPhase.Changed, -200, 0, 20.05, momentum: true);
            Phase(NSEventPhase.Ended, -200, 0, 20.1, momentum: true);
            if (swipes != 0) throw new InvalidOperationException("惯性阶段触发了翻页");

            swipes = 0;
            Phase(NSEventPhase.Began, 0, 0, 30);
            Phase(NSEventPhase.Changed, -200, 0, 30.05);
            Phase(NSEventPhase.Changed, 20, 0, 30.1);
            Phase(NSEventPhase.Ended, 0, 0, 30.15);
            if (swipes != 0) throw new InvalidOperationException("末速度反向折返未取消轻扫翻页");

            photo.SmartMagnifyAt(center);
            if (photo.IsFit) throw new InvalidOperationException("切到放大态失败");
            swipes = 0;
            Phase(NSEventPhase.Began, 0, 0, 40);
            Phase(NSEventPhase.Changed, -100, 0, 40.05);
            Phase(NSEventPhase.Ended, -100, 0, 40.1);
            if (swipes != 0) throw new InvalidOperationException("放大态轻扫触发了翻页");
            photo.SmartMagnifyAt(center);
            if (!photo.IsFit) throw new InvalidOperationException("放大态未切回适应态");

            // AppKit 无法合成捏合 NSEvent，改为验证同一钳制口径的连续缩放链路与倍率有效性。
            double clampedHigh = ModifierWheelAccumulator.ContinuousZoomRatio(1e6);
            double clampedLow = ModifierWheelAccumulator.ContinuousZoomRatio(-1e6);
            if (clampedHigh != ModifierWheelAccumulator.MaxStepZoom || clampedLow != ModifierWheelAccumulator.MinStepZoom)
                throw new InvalidOperationException($"连续缩放因子未钳制在 {ModifierWheelAccumulator.MinStepZoom}..{ModifierWheelAccumulator.MaxStepZoom}");
            photo.SmartMagnifyAt(center);
            photo.ZoomBy(clampedHigh, center);
            photo.ZoomBy(clampedLow, center);
            if (!double.IsFinite(photo.PointScale) || photo.PointScale <= 0)
                throw new InvalidOperationException($"连续缩放后倍率无效：{photo.PointScale}");
            photo.SmartMagnifyAt(center);
            if (!photo.IsFit) throw new InvalidOperationException("连续缩放后未恢复适应态");
            if (window.Photo.ViewCenter != mainCentre || window.Photo.PointScale != mainScale)
                throw new InvalidOperationException("独立触控板回归改动了主窗口照片视口");
            checks.Add("trackpad: smart magnify toggles fit ↔ 100%, four-way fit swipes map to ±1, momentum/reversal/zoomed swipes are ignored, continuous zoom factors are clamped");
        }
        finally
        {
            photo.RemoveFromSuperview();
            if (originalResponder != null) frameWindow.MakeFirstResponder(originalResponder);
            photo.Dispose();
            frameWindow.Dispose();
            content.Dispose();
        }
    }

    /// <summary>拖动区内一点的窗口坐标（取区内左上角内 1 点，避开边界判定）。</summary>
    private static CGPoint ZonePoint(NSView zone) => zone.ConvertPointToView(new CGPoint(1, 1), null);

    /// <summary>合成一次真实左键双击交给原生视图回调入口，返回是否被标题栏接管。</summary>
    private static bool DoubleClick(MacMainWindow window, CGPoint windowPoint)
    {
        using var click = NSEvent.MouseEvent(NSEventType.LeftMouseDown, windowPoint, 0, NSProcessInfo.ProcessInfo.SystemUptime,
            window.Window.WindowNumber, null!, 2, 2, 1) ?? throw new InvalidOperationException("双击事件创建失败");
        return window.HandleTitlebarDoubleClick(click);
    }

    /// <summary>轮询等待窗口状态生效，超时返回 false。</summary>
    private static async Task<bool> WaitForAsync(Func<bool> condition, int attempts = 40)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    /// <summary>
    /// 逐类型构造真实 NSEvent 并核对 FromEvent 不抛异常且映射到预期手势；另覆盖物理键位口径
    /// （字符为空或非 US 字符时仍按 keyCode 识别）、数字键盘缩放的 ± 别名与 Return，
    /// 以及输入派发共用的命令登记查询。
    /// </summary>
    private static void VerifyGestureMapping(SettingsViewModel settings, List<string> checks)
    {
        void Expect(string label, NSEvent? nativeEvent, Func<AppGesture, bool>? matches)
        {
            if (nativeEvent == null) throw new InvalidOperationException($"{label} 事件创建失败");
            using (nativeEvent)
            {
                AppGesture? gesture;
                try { gesture = MacInput.FromEvent(nativeEvent, settings); }
                catch (Exception exception) { throw new InvalidOperationException($"{label} FromEvent 抛异常：{exception.Message}"); }
                bool matched = matches == null ? gesture == null : gesture != null && matches(gesture);
                if (!matched) throw new InvalidOperationException($"{label} 未映射到预期手势");
            }
        }

        var location = new CGPoint(100, 100);
        double uptime = NSProcessInfo.ProcessInfo.SystemUptime;
        NSEvent Key(string characters, ushort keyCode)
            => NSEvent.KeyEvent(NSEventType.KeyDown, location, 0, uptime, 0, null!, characters, characters, false, keyCode)
                ?? throw new InvalidOperationException($"键码 {keyCode} 事件创建失败");
        Expect("LeftMouseDown", NSEvent.MouseEvent(NSEventType.LeftMouseDown, location, 0, uptime, 0, null!, 1, 1, 1),
            gesture => gesture.Mouse is { Action: MouseAction.LeftClick });
        Expect("RightMouseDown", NSEvent.MouseEvent(NSEventType.RightMouseDown, location, 0, uptime, 0, null!, 1, 1, 1),
            gesture => gesture.Mouse is { Action: MouseAction.LeftClick or MouseAction.RightClick });
        Expect("OtherMouseDown", NSEvent.MouseEvent(NSEventType.OtherMouseDown, location, 0, uptime, 0, null!, 1, 1, 1),
            gesture => gesture.Mouse != null);
        Expect("KeyDown 'n'", Key("n", 45), gesture => gesture.Key is { Key: GestureKey.N });
        Expect("KeyDown ←", Key("\u001c", 123), gesture => gesture.Key is { Key: GestureKey.Left });
        Expect("KeyUp", NSEvent.KeyEvent(NSEventType.KeyUp, location, 0, uptime, 0, null!, "n", "n", false, 45), null);
        checks.Add("gesture mapping: mouse / key / key-up events read type-specific fields without throwing");

        // 物理键位口径：非 US 布局下 CharactersIgnoringModifiers 会给别的字符甚至空串，
        // 字母/主行数字/常用标点必须仍按硬件 keyCode 识别，与 iOS HID usage 表同位置。
        (ushort KeyCode, string Characters, GestureKey Key, string Label)[] physical =
        [
            (0, "", GestureKey.A, "A 键空字符"),
            (45, "н", GestureKey.N, "非 US 字母"),
            (18, "&", GestureKey.D1, "主行数字 1"),
            (29, "à", GestureKey.D0, "主行数字 0"),
            (43, "，", GestureKey.OemComma, "全角逗号位"),
            (47, "。", GestureKey.OemPeriod, "全角句号位"),
            (44, ":", GestureKey.OemQuestion, "非 US 斜杠位"),
            (39, "§", GestureKey.OemQuotes, "引号位"),
            (41, "ñ", GestureKey.OemSemicolon, "分号位"),
            (30, "+", GestureKey.OemCloseBrackets, "右方括号位"),
            (33, "ü", GestureKey.OemOpenBrackets, "左方括号位"),
            (42, "#", GestureKey.OemPipe, "反斜杠位"),
            (50, "°", GestureKey.OemTilde, "反引号位"),
        ];
        foreach (var (keyCode, characters, key, label) in physical)
            Expect($"KeyDown keyCode {keyCode}（{label}）", Key(characters, keyCode), gesture => gesture.Key is { } actual && actual.Key == key);
        checks.Add($"physical keys: {physical.Length} letter / digit / punctuation keyCodes map by hardware position even with empty or non-US characters");

        // 特殊键与数字键盘：缩放 ± 别名到主行 =/−（命中同一条用户绑定），回车保持 Return。
        (ushort KeyCode, GestureKey Key, string Label)[] specials =
        [
            (24, GestureKey.OemPlus, "主行 ="), (27, GestureKey.OemMinus, "主行 −"),
            (69, GestureKey.OemPlus, "数字键盘 +"), (78, GestureKey.OemMinus, "数字键盘 −"),
            (36, GestureKey.Return, "Return"), (76, GestureKey.Return, "数字键盘 Enter"),
            (48, GestureKey.Tab, "Tab"), (49, GestureKey.Space, "空格"), (51, GestureKey.Back, "Backspace"),
        ];
        foreach (var (keyCode, key, label) in specials)
            Expect($"KeyDown keyCode {keyCode}（{label}）", Key("", keyCode), gesture => gesture.Key is { } actual && actual.Key == key);

        GestureModifiers Modifiers(GestureModifiers raw) => AppleKeyboardMapping.ApplyForRuntime(raw, settings.AppleMapping);
        AppGesture? WithControl(ushort keyCode)
            => AppleInputMapping.FromRaw(AppleInputMapping.KeyDown, keyCode, AppleInputMapping.ControlMask, 0, 0, false, "", settings);
        foreach (var (keypad, row, command, label) in new[]
                 {
                     ((ushort)69, (ushort)24, "ZoomInPreset", "+"),
                     ((ushort)78, (ushort)27, "ZoomOutPreset", "−"),
                 })
        {
            var keypadGesture = WithControl(keypad);
            var rowGesture = WithControl(row);
            if (keypadGesture?.Key is null || keypadGesture.Key.Modifiers != Modifiers(GestureModifiers.Control))
                throw new InvalidOperationException($"数字键盘 {label} 未按 Control 修饰键解码");
            var keypadResolved = InputCommandMap.CommandForGesture(keypadGesture, settings);
            if (keypadResolved is null || keypadResolved != InputCommandMap.CommandForGesture(rowGesture, settings))
                throw new InvalidOperationException($"数字键盘 {label} 未命中主行键的绑定：{keypadResolved ?? "null"}");
            var defaultGesture = SettingsCatalog.DefaultHotkeys.Single(hotkey => hotkey.CommandId == command).PrimaryGesture;
            if (defaultGesture?.Key is not { } expected || expected.Key != (keypad == 69 ? GestureKey.OemPlus : GestureKey.OemMinus))
                throw new InvalidOperationException($"{command} 的默认绑定不是主行 =/−，小键盘别名无法成立");
        }
        checks.Add("keypad: ± alias the main-row =/− binding (default preset zoom) and Enter/Return both map to Return");

        // 兼容回归：持久化的数字键盘 Add/Subtract 与运行时产出 OemPlus/OemMinus 必须双向等价，
        // 否则用户预设缩放会静默失效；结束时恢复用户原绑定。
        var zoomInItem = settings.Hotkeys.Single(item => item.Command == "ZoomInPreset");
        var zoomOutItem = settings.Hotkeys.Single(item => item.Command == "ZoomOutPreset");
        var zoomInBinding = zoomInItem.PrimaryHotkey;
        var zoomOutBinding = zoomOutItem.PrimaryHotkey;
        AppGesture Pair(GestureKey key) => AppGesture.FromKey(new AppKeyGesture(key, Modifiers(GestureModifiers.Control)));
        try
        {
            zoomInItem.PrimaryHotkey = Pair(GestureKey.Add);
            zoomOutItem.PrimaryHotkey = Pair(GestureKey.Subtract);
            if (InputCommandMap.CommandForGesture(WithControl(69), settings) != "ZoomInPreset" ||
                InputCommandMap.CommandForGesture(WithControl(78), settings) != "ZoomOutPreset")
                throw new InvalidOperationException("新数字键盘 ± 手势未命中 Add/Subtract 绑定");
            zoomInItem.PrimaryHotkey = Pair(GestureKey.OemPlus);
            zoomOutItem.PrimaryHotkey = Pair(GestureKey.OemMinus);
            if (InputCommandMap.CommandForGesture(Pair(GestureKey.Add), settings) != "ZoomInPreset" ||
                InputCommandMap.CommandForGesture(Pair(GestureKey.Subtract), settings) != "ZoomOutPreset")
                throw new InvalidOperationException("Add/Subtract 手势未命中 OemPlus/OemMinus 绑定");
        }
        finally
        {
            zoomInItem.PrimaryHotkey = zoomInBinding;
            zoomOutItem.PrimaryHotkey = zoomOutBinding;
        }
        checks.Add("keypad bindings: persisted Add/Subtract and runtime OemPlus/OemMinus resolve to the same command in both directions (user binding restored)");

        // 输入派发使用的命令登记查询：单一来源为 SettingsCatalog.Commands，null/空串/未登记一律 false。
        if (InputCommandMap.IsCommandKnown(null) || InputCommandMap.IsCommandKnown("") || InputCommandMap.IsCommandKnown("NoSuchCommand"))
            throw new InvalidOperationException("命令登记查询把 null/空串/未登记标识当成已登记");
        foreach (var definition in SettingsCatalog.Commands)
            if (!InputCommandMap.IsCommandKnown(definition.Id))
                throw new InvalidOperationException($"共享命令目录中的 {definition.Id} 未被登记查询识别");
        checks.Add($"command gate: IsCommandKnown follows the {SettingsCatalog.Commands.Length} settings-catalog commands; null / empty / unknown are false and SF Symbols no longer gate dispatch");
    }

    /// <summary>在真实主图上触发右键，用菜单代理捕获 MenuWillOpen，超时取消跟踪避免阻塞。</summary>
    private static void VerifyContextMenu(MacMainWindow window, MetalPhotoView photo, CGPoint location, List<string> checks)
    {
        var menu = photo.Menu ?? throw new InvalidOperationException("主图未设置上下文菜单");
        // MENU-01/MENU-06：项、顺序、固定文案与共享 SF Symbols；无照片时雾天增强置灰，工具仍可打开空态。
        string[] expected = ["打开文件…", "打开文件夹…", "胶片栏", "分析栏", "控制栏", "雾天增强", "工具…", "设置…"];
        var items = menu.Items.Where(item => item.Title.Length > 0).ToArray();
        var titles = items.Select(item => item.Title).ToArray();
        if (!titles.SequenceEqual(expected))
            throw new InvalidOperationException($"主图菜单项或顺序不符：{string.Join(" | ", titles)}");
        string[] expectedSymbols =
        [
            AppleSymbolNames.Menu.OpenFile, AppleSymbolNames.Menu.OpenFolder, AppleSymbolNames.Menu.Filmstrip,
            AppleSymbolNames.Menu.Analysis, AppleSymbolNames.Menu.Control, AppleSymbolNames.Menu.Enhance,
            AppleSymbolNames.Menu.Tools, AppleSymbolNames.Menu.Settings,
        ];
        var symbols = items.Select(item => item.Image?.AccessibilityDescription).ToArray();
        if (!symbols.SequenceEqual(expectedSymbols) || items.Any(item => item.Image is not { Template: true }))
            throw new InvalidOperationException($"主图菜单图标不符：{string.Join(" | ", symbols)}");
        var enhance = menu.Items.First(item => item.Title == "雾天增强");
        if (window.Main.CurrentFile == null && enhance.Enabled) throw new InvalidOperationException("无照片时菜单雾天增强仍可用");
        var mainMenu = NSApplication.SharedApplication.MainMenu ?? throw new InvalidOperationException("缺少系统菜单栏");
        var display = mainMenu.Items.Select(item => item.Submenu).FirstOrDefault(submenu => submenu?.Title == "显示")
            ?? throw new InvalidOperationException("系统菜单缺少显示菜单");
        string[] expectedDisplay = ["胶片栏", "分析栏", "控制栏", "雾天增强"];
        var displayItems = display.Items.Where(item => item.Title.Length > 0).ToArray();
        var displayTitles = displayItems.Select(item => item.Title).ToArray();
        if (!displayTitles.SequenceEqual(expectedDisplay) || display.Items.Count(item => item.Title.Length == 0) != 1)
            throw new InvalidOperationException($"系统显示菜单结构不符：{string.Join(" | ", displayTitles)}");
        string[] expectedDisplaySymbols = [AppleSymbolNames.Menu.Filmstrip, AppleSymbolNames.Menu.Analysis, AppleSymbolNames.Menu.Control, AppleSymbolNames.Menu.Enhance];
        if (!displayItems.Select(item => item.Image?.AccessibilityDescription).SequenceEqual(expectedDisplaySymbols))
            throw new InvalidOperationException("系统显示菜单图标不符");
        string[] expectedMenus = [MacProductInfo.DisplayName, Strings.Menu.MacFile, Strings.Menu.MacView, Strings.Menu.MacTools, Strings.Menu.MacActions];
        if (!mainMenu.Items.Select(item => item.Submenu?.Title).SequenceEqual(expectedMenus))
            throw new InvalidOperationException("系统菜单栏缺少工具/操作菜单或顺序错误");
        var tools = mainMenu.Items.Select(item => item.Submenu).Single(submenu => submenu?.Title == Strings.Menu.MacTools)!;
        string[] expectedTools = [$"{Strings.Tools.ExifTitle}…", $"{MacProductInfo.DiagnosticName}…"];
        if (!tools.Items.Select(item => item.Title).SequenceEqual(expectedTools)) throw new InvalidOperationException("系统工具菜单结构不符");
        if (tools.Items[0].Enabled || !tools.Items[1].Enabled) throw new InvalidOperationException("空照片时工具菜单可用性错误");
        var actions = mainMenu.Items.Select(item => item.Submenu).Single(submenu => submenu?.Title == "操作")!;
        var actionItems = actions.Items;
        var hotkeys = window.Main.Settings.Hotkeys;
        if (!actionItems.Select(item => item.Title).SequenceEqual(hotkeys.Select(item => item.Name)))
            throw new InvalidOperationException("操作菜单未按设置顺序列出全部控制命令");
        if (hotkeys.Any(item => !item.IsDisplay) == false || hotkeys.Where(item => !item.IsDisplay).Any(item => actionItems.All(menuItem => menuItem.Title != item.Name)))
            throw new InvalidOperationException("操作菜单遗漏了控制栏隐藏命令");
        if (actionItems.Where(item => item.Enabled).Select(item => item.Title).ToArray() is not ["打开文件"])
            throw new InvalidOperationException("无照片时操作菜单仍有照片命令可用");
        var nativeMenus = new[] { menu, mainMenu, display, tools, actions };
        if (nativeMenus.Any(nativeMenu => nativeMenu.AutoEnablesItems))
            throw new InvalidOperationException("菜单仍允许 AppKit 在打开时自动启用业务禁用项");
        for (int pass = 0; pass < 3; pass++)
        {
            foreach (var nativeMenu in nativeMenus) nativeMenu.Delegate?.MenuWillOpen(nativeMenu);
            if (enhance.Enabled || tools.Items[0].Enabled || actionItems.Any(item => item.Title != "打开文件" && item.Enabled))
                throw new InvalidOperationException($"第 {pass + 1} 次菜单更新重新启用了空态禁用项");
        }
        checks.Add("menu availability: AppKit auto-enable is off; three consecutive pre-open updates keep empty-state items disabled");
        var systemItems = mainMenu.Items.Where(item => item.Submenu != null).SelectMany(item => item.Submenu!.Items)
            .Where(item => item.Title.Length > 0).ToArray();
        if (systemItems.Any(item => item.Image is not { Template: true } || string.IsNullOrEmpty(item.Image.AccessibilityDescription)))
            throw new InvalidOperationException("系统菜单栏存在无 SF Symbols 模板图的命令项");
        if (window.Main.CurrentFile == null && display.Items.First(item => item.Title == "雾天增强").Enabled)
            throw new InvalidOperationException("无照片时系统菜单雾天增强仍可用");
        checks.Add("menu: five fixed menus, direct tools, complete actions independent of toolbar visibility, shared SF Symbols and empty-state availability");
        var probe = new MenuOpenProbe();
        var previousDelegate = menu.Delegate;
        menu.Delegate = probe;
        try
        {
            using var timer = NSTimer.CreateTimer(0.6, _ => menu.CancelTracking());
            NSRunLoop.Main.AddTimer(timer, NSRunLoopMode.Common);
            using var right = NSEvent.MouseEvent(NSEventType.RightMouseDown, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                window.Window.WindowNumber, null!, 1, 1, 1) ?? throw new InvalidOperationException("右键事件创建失败");
            photo.RightMouseDown(right);
        }
        finally { menu.Delegate = previousDelegate; }
        if (!probe.Opened) throw new InvalidOperationException("主图右键未弹出原生上下文菜单");
        checks.Add("photo area: right click opens native context menu");
    }

    /// <summary>记录菜单打开事件。</summary>
    private sealed class MenuOpenProbe : NSObject, INSMenuDelegate
    {
        public bool Opened;
        public void MenuWillOpen(NSMenu menu) => Opened = true;
    }

    /// <summary>为卡片输入回归在临时收集视图中创建一张真实卡片。</summary>
    private sealed class SingleCardSource : NSCollectionViewDataSource
    {
        public MacThumbnailItem? Item;
        public override nint GetNumberOfSections(NSCollectionView collectionView) => 1;
        [Obsolete]
        public override nint GetNumberofItems(NSCollectionView collectionView, nint section) => 1;
        public override NSCollectionViewItem GetItem(NSCollectionView collectionView, NSIndexPath indexPath)
        {
            Item = (MacThumbnailItem)collectionView.MakeItem("PhotoCard", indexPath);
            return Item;
        }
    }

    /// <summary>记录选择器调用而不弹出模态面板。</summary>
    private sealed class RecordingFilePicker : IFilePickerService
    {
        /// <summary>已请求打开文件选择器的次数（负例回归逐点清零比对）。</summary>
        public int FileRequested;
        public bool Requested => FileRequested > 0;
        public Task<IFolderRef?> PickFolderAsync(string title) => Task.FromResult<IFolderRef?>(null);
        public Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters)
        {
            FileRequested++;
            return Task.FromResult<IFileRef?>(null);
        }
    }
}
