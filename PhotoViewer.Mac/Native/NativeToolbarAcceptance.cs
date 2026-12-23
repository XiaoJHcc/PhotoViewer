using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Settings;
using ReactiveUI;
using SkiaSharp;
using System.ComponentModel;
using SortOrder = PhotoViewer.ViewModels.Main.File.SortOrder;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Mac.Native;

/// <summary>在真实窗口中验证分组、尺寸、排序、快捷键提示、按钮事件和自有素材的评分写回。</summary>
internal static class NativeToolbarAcceptance
{
    /// <summary>使用隔离设置与自有测试照片运行控制栏回归，结束后恢复设置工作副本。</summary>
    internal static async Task RunAsync(MacMainWindow window, string output)
    {
        var settings = window.Main.Settings;
        var snapshot = settings.CreateSnapshot();
        var first = window.Main.CurrentFile ?? throw new InvalidOperationException("工具栏验收缺少首图");
        var observations = new List<string>();
        try
        {
            settings.ShowRating = true;
            window.Main.IsControlViewVisible = true;
            foreach (var hotkey in settings.Hotkeys)
                hotkey.IsDisplay = hotkey.Command is "Previous" or "Next" or "Exchange" or "Fit" or "ZoomInPreset" or "ZoomOutPreset";
            foreach (var entry in settings.ExifDisplayItems)
                entry.IsEnabled = entry.PropertyName is "Aperture" or "ExposureTime" or "Iso" or "EquivFocalLength";
            await Task.Delay(250);
            VerifyReferenceLayouts(window, observations);
            VerifyRatingGroupColors(window);
            observations.Add("rating group: lit stars use color.star.on, hollow stars color.star.off, clear cross color.star.clear (no system secondary colour)");
            foreach (var mode in new[] { LayoutMode.Col, LayoutMode.Row })
            {
                settings.LayoutMode = mode;
                foreach (var size in new[] { new CGSize(830, 650), new CGSize(700, 480), new CGSize(1200, 850) })
                {
                    window.Window.SetContentSize(size);
                    await Task.Delay(150);
                    VerifyGeometry(window, observations);
                    NativeSnapshots.SaveMain(window, System.IO.Path.Combine(output, $"toolbar-{mode}-{size.Width:0}.png"));
                }
            }
            var surfaceButton = window.ControlBar.Commands["Next"];
            var surfaceGlass = window.ControlBar.Groups.SelectMany(group => group.Subviews).OfType<NSGlassEffectView>()
                .Single(glass => ReferenceEquals(glass.ContentView, surfaceButton));
            await VerifyButtonSurfaceAsync(surfaceGlass, surfaceButton, output);
            var next = settings.Hotkeys.Single(hotkey => hotkey.Command == "Next");
            next.IsDisplay = false;
            await Task.Delay(150);
            if (window.ControlBar.Commands.ContainsKey("Next")) throw new InvalidOperationException("控制命令显隐未刷新");
            next.IsDisplay = true;
            settings.Hotkeys.Move(settings.Hotkeys.IndexOf(next), 0);
            next.PrimaryHotkey = AppGesture.FromKey(new AppKeyGesture(GestureKey.Right, GestureModifiers.Control));
            next.SecondaryHotkey = AppGesture.FromMouse(new MouseGestureEx(MouseAction.WheelDown));
            settings.UseAppleKeyboard = true;
            settings.MapCommandTarget = AppleMappingTarget.Ctrl;
            await Task.Delay(150);
            var expected = settings.Hotkeys.Where(hotkey => hotkey.IsDisplay && AppleSymbolNames.ForCommand(hotkey.Command) != null).Select(hotkey => hotkey.Command);
            if (!window.ControlBar.Commands.Keys.SequenceEqual(expected)) throw new InvalidOperationException("工具栏未保留设置排序");
            // TOOLBAR-04：格式「名称（主 / 次）」。期望值按设计格式独立拼装，不复用共享格式化函数，
            // 这样共享实现写坏格式时这里照样会失败。
            string primaryText = MacInput.FormatGesture(next.PrimaryHotkey, settings);
            string secondaryText = MacInput.FormatGesture(next.SecondaryHotkey, settings);
            string expectedTooltip = $"{next.Name}（{primaryText} / {secondaryText}）";
            string tooltip = window.ControlBar.Commands["Next"].ToolTip ?? "";
            string spoken = window.ControlBar.Commands["Next"].AccessibilityLabel ?? "";
            if (tooltip != expectedTooltip)
                throw new InvalidOperationException($"工具栏提示不是「名称（主 / 次）」：实际 {tooltip}，期望 {expectedTooltip}");
            if (tooltip.Contains('·') || tooltip.Contains("未设置", StringComparison.Ordinal))
                throw new InvalidOperationException($"工具栏提示仍带点号分隔或未设置占位：{tooltip}");
            if (spoken != tooltip)
                throw new InvalidOperationException($"命令读屏名称未与提示同源：{spoken} / {tooltip}");
            // 只有主绑定的命令必须省略次槽，不出现空括号或“未设置”。
            var singleSlot = settings.Hotkeys.Single(hotkey => hotkey.Command == "ZoomInPreset");
            if (singleSlot.SecondaryHotkey != null) throw new InvalidOperationException("缩放预设的次绑定已被改动，无法核对空槽省略");
            string singleSlotTooltip = window.ControlBar.Commands["ZoomInPreset"].ToolTip ?? "";
            string singleSlotExpected = $"{singleSlot.Name}（{MacInput.FormatGesture(singleSlot.PrimaryHotkey, settings)}）";
            if (singleSlotTooltip != singleSlotExpected)
                throw new InvalidOperationException($"单槽提示未省略空槽：实际 {singleSlotTooltip}，期望 {singleSlotExpected}");
            observations.Add("display/order bindings and both Apple gesture tooltips update without changing photos; " +
                "tooltip and accessibility label both read 名称（主 / 次）, single-slot commands omit the empty slot, no dot separator");

            window.Main.CurrentFile = window.Main.FileVM.ThumbnailList.FilteredFiles[0];
            await Task.Delay(100);
            var before = window.Main.CurrentFile;
            var nextButton = window.ControlBar.Commands["Next"];
            nextButton.PerformClick(nextButton);
            await Task.Delay(150);
            if (window.Main.CurrentFile == before) throw new InvalidOperationException("真实下一张按钮未切换照片");
            var previousButton = window.ControlBar.Commands["Previous"];
            previousButton.PerformClick(previousButton);
            await Task.Delay(150);
            if (window.Main.CurrentFile != before) throw new InvalidOperationException("真实上一张按钮未恢复照片");
            var keyboardButton = window.ControlBar.Commands["Next"];
            window.Window.MakeKeyAndOrderFront(null);
            if (!window.Window.MakeFirstResponder(keyboardButton)) throw new InvalidOperationException("工具按钮不能取得键盘焦点");
            foreach (var type in new[] { NSEventType.KeyDown, NSEventType.KeyUp })
            {
                var key = NSEvent.KeyEvent(type, CGPoint.Empty, 0, NSProcessInfo.ProcessInfo.SystemUptime, window.Window.WindowNumber, null!, " ", " ", false, 49)!;
                NSApplication.SharedApplication.PostEvent(key, false);
            }
            await Task.Delay(250);
            if (window.Main.CurrentFile == before) throw new InvalidOperationException("工具按钮键盘空格未触发原生动作");
            window.ControlBar.Commands["Previous"].PerformClick(window.ControlBar.Commands["Previous"]);
            await Task.Delay(150);
            if (window.Main.CurrentFile != before) throw new InvalidOperationException("键盘按钮动作改变了导航语义");
            observations.Add($"native NSButton keyboard focus and Space dispatch the same command; circular command surface covers its whole {ToolbarFlowLayout.CommandSize:0}-point frame on hover / press");

            settings.ShowRating = false;
            await Task.Delay(150);
            if (window.ControlBar.Ratings.Count != 0 || window.ControlBar.Groups.Count != 2) throw new InvalidOperationException("隐藏评分仍保留空分组");
            var enabledExif = settings.ExifDisplayItems.Where(entry => entry.IsEnabled).Select(entry => entry.PropertyName).ToArray();
            var enabledCommands = settings.Hotkeys.Where(hotkey => hotkey.IsDisplay).Select(hotkey => hotkey.Command).ToArray();
            foreach (var entry in settings.ExifDisplayItems) entry.IsEnabled = false;
            foreach (var hotkey in settings.Hotkeys.Where(hotkey => enabledCommands.Contains(hotkey.Command))) hotkey.IsDisplay = false;
            await Task.Delay(150);
            if (window.ControlBar.Groups.Count != 0) throw new InvalidOperationException("空工具栏仍保留占位分组");
            foreach (bool horizontal in new[] { true, false })
            {
                var empty = window.ControlBar.Measure(horizontal, 400);
                double emptyExtent = ToolbarFlowLayout.Padding * 2;
                if (empty.Width != emptyExtent || empty.Height != emptyExtent)
                    throw new InvalidOperationException("空工具栏除外边距之外仍保留组间占位");
            }
            // 设置保存轮次可能以新项替换列表：按业务标识在当前集合上恢复启用，而不是写回已脱离列表的旧项。
            foreach (var entry in settings.ExifDisplayItems)
                entry.IsEnabled = enabledExif.Contains(entry.PropertyName);
            foreach (var hotkey in settings.Hotkeys.Where(hotkey => enabledCommands.Contains(hotkey.Command))) hotkey.IsDisplay = true;
            settings.ShowRating = true;
            var ratingCommand = settings.Hotkeys.Single(hotkey => hotkey.Command == "SetRating3");
            ratingCommand.IsDisplay = true;
            var clearRatingCommand = settings.Hotkeys.Single(hotkey => hotkey.Command == "SetRating0");
            clearRatingCommand.IsDisplay = true;
            await Task.Delay(150);
            VerifyRatingCommand(window.ControlBar.Commands["SetRating3"], "3");
            VerifyClearRatingCommand(window.ControlBar.Commands["SetRating0"]);
            NativeSnapshots.SaveView(window.ControlBar, System.IO.Path.Combine(output, "toolbar-rating-commands.png"));
            observations.Add("rating shortcut commands draw a star.fill / clear cross with the 9pt digit stacked in the centre (TOOLBAR-04)");
            settings.Hotkeys.Single(hotkey => hotkey.Command == "Open").IsDisplay = true;
            window.Main.CurrentFile = null;
            var mainMenu = NSApplication.SharedApplication.MainMenu ?? throw new InvalidOperationException("缺少系统菜单栏");
            var actionItems = mainMenu.Items.Select(item => item.Submenu).Single(submenu => submenu?.Title == "操作")!.Items;
            var enhanceItem = mainMenu.Items.Select(item => item.Submenu).Single(submenu => submenu?.Title == "显示")!.Items.Single(item => item.Title == "雾天增强");
            if (enhanceItem.Enabled || actionItems.Any(item => item.Title != "打开文件" && item.Enabled) || !actionItems.Single(item => item.Title == "打开文件").Enabled)
                throw new InvalidOperationException("照片切空后系统菜单未在同一轮立即禁用");
            await Task.Delay(150);
            if (window.ControlBar.Ratings.Any(button => button.Enabled) || !window.ControlBar.Commands["Open"].Enabled ||
                window.ControlBar.Commands.Where(pair => pair.Key != "Open").Any(pair => pair.Value.Enabled))
                throw new InvalidOperationException("空照片状态的工具栏启用状态错误");
            observations.Add("rating group hides without blank space; numbered rating commands remain distinguishable; empty state disables toolbar and menu actions synchronously");

            window.Main.CurrentFile = first;
            await Task.Delay(200);
            if (System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(first.File.RequireLocalPath())) == "toolbar")
            {
                int originalRating = first.Rating;
                try
                {
                    foreach (var mode in new[] { LayoutMode.Row, LayoutMode.Col })
                    {
                        settings.LayoutMode = mode;
                        await Task.Delay(180);
                        int targetRating = first.Rating == 3 ? 2 : 3;
                        await ClickRatingButtonAsync(window, first, targetRating, mode);
                        var exif = await ExifLoader.LoadExifDataAsync(new LocalFileRef(first.File.RequireLocalPath()));
                        if (first.Rating != targetRating || exif?.Rating != targetRating || window.Main.CurrentFile != first)
                            throw new InvalidOperationException($"{mode} 评分按钮写回/主图身份错误");
                    }
                }
                finally
                {
                    await window.RateAsync(first, originalRating);
                    settings.LayoutMode = LayoutMode.Row;
                    await Task.Delay(150);
                }
                observations.Add("real pointer down/up changes owned fixture ratings in both row and column layouts and preserves current photo");
            }
            await VerifyRatingContinuityAsync(window, observations);
            await VerifyLiveRefreshAsync(window, observations);
            await VerifyRatingConflictAsync(window, output, observations);
            await VerifyRatingSourcesLiveAsync(window, output, observations);
            await VerifySettingsImpactAsync(window, output, observations);
            foreach (var entry in settings.ExifDisplayItems) entry.IsEnabled = true;
            foreach (var hotkey in settings.Hotkeys) hotkey.IsDisplay = true;
            settings.LayoutMode = LayoutMode.Row;
            window.Window.SetContentSize(new CGSize(650, 480));
            await Task.Delay(150);
            VerifyGeometry(window, observations);
            if (!window.ControlScroll.HasHorizontalScroller || window.ControlBar.Frame.Width <= window.ControlScroll.ContentView.Bounds.Width)
                throw new InvalidOperationException("超长命令分组没有可操作的横向滚动");
            window.ControlScroll.ContentView.ScrollToPoint(new CGPoint(window.ControlBar.Frame.Width - window.ControlScroll.ContentView.Bounds.Width, 0));
            if (window.ControlScroll.ContentView.Bounds.X <= 0) throw new InvalidOperationException("超长分组不能滚入");
            await VerifyControlScrollOffsetAsync(window, settings, observations);
            observations.Add("all enabled commands remain grouped and scroll instead of clipping inaccessible actions");
        }
        finally
        {
            settings.ApplySnapshot(snapshot);
            window.Main.CurrentFile = first;
            await Task.Delay(200);
        }
        await File.WriteAllLinesAsync(System.IO.Path.Combine(output, "toolbar-ui-checks.txt"), observations);
    }

    /// <summary>核对真实分组的外边距、信息层级、按钮形状及评分方向。</summary>
    private static void VerifyGeometry(MacMainWindow window, List<string> observations)
    {
        var bar = window.ControlBar;
        bool horizontal = window.Main.IsRowLayout;
        if (bar.Groups.Count != 3 || bar.Ratings.Count != 6 || bar.ExifItemCount <= 0)
            throw new InvalidOperationException($"EXIF/评分/命令未分为三个完整区域：groups={bar.Groups.Count}/{string.Join(",", bar.GroupKinds)}, ratings={bar.Ratings.Count}, exif={bar.ExifItemCount}");
        var bounds = bar.Bounds;
        double padding = ToolbarFlowLayout.Padding;
        foreach (var group in bar.Groups)
        {
            var frame = group.Frame;
            if (frame.X < padding || frame.Y < padding || frame.X + frame.Width > bounds.Width - padding + .01
                || frame.Y + frame.Height > bounds.Height - padding + .01)
                throw new InvalidOperationException($"工具栏分组未保留 {padding} 点外边距：{frame}/{bounds}");
            foreach (var other in bar.Groups.Where(other => other != group))
                if (frame.IntersectsWith(other.Frame)) throw new InvalidOperationException("工具栏分组重叠");
        }
        VerifyGroupContents(bar, horizontal);
        VerifyControlScroller(window);
        foreach (var button in bar.Commands.Values)
        {
            bool glassHosted = bar.Groups.SelectMany(group => group.Subviews).OfType<NSGlassEffectView>()
                .Any(glass => ReferenceEquals(glass.ContentView, button));
            if (button is not MacControlBar.ToolbarButton || !glassHosted
                || button.BezelStyle != NSBezelStyle.Rounded || button.BorderShape != NSControlBorderShape.Circle
                || !button.ShowsBorderOnlyWhileMouseInside)
                throw new InvalidOperationException("命令按钮未使用 macOS 原生玻璃视图与圆钮");
        }
        foreach (var tile in bar.Groups[0] is MacControlBar.ExifBlockView exifBlock ? exifBlock.Tiles : [])
        {
            var labels = tile.Subviews.OfType<NSTextField>().ToArray();
            if (labels.Length != 2 || tile.ToolTip == null || labels[1].Font.PointSize <= labels[0].Font.PointSize)
                throw new InvalidOperationException("EXIF 标签/值层级丢失");
            // TOOLBAR-05：4 字 EXIF 标签（如等效焦距）在横排 52pt 与竖排 44pt 下均不得触发不必要截断。
            if (labels[0].Cell is { } labelCell
                && (double)labelCell.CellSize.Width > (double)labels[0].Frame.Width + .01)
                throw new InvalidOperationException(
                    $"EXIF 标签「{labels[0].StringValue}」超出槽宽触发截断：cellWidth={labelCell.CellSize.Width} > frameWidth={labels[0].Frame.Width}");
        }
        observations.Add($"{window.Main.Settings.LayoutMode}/{window.Window.ContentView!.Bounds.Size}: groups={string.Join(";", bar.Groups.Select(group => group.Frame))}; clip={window.ControlScroll.ContentView.Bounds}; document={bar.Frame}; padding/child margins/stretch retained");
        var exifMaterial = bar.Groups.OfType<MacControlBar.ExifBlockView>().FirstOrDefault();
        var ratingCapsule = bar.Groups
            .SelectMany(group => group.Subviews.OfType<MacControlBar.RatingControlView>())
            .FirstOrDefault();
        var firstCommand = bar.Commands.Values.FirstOrDefault();
        observations.Add($"{window.Main.Settings.LayoutMode}: EXIF 无衬底={exifMaterial?.Bare}; 评分控件={ratingCapsule != null}; 命令按钮={firstCommand?.BezelStyle}/{firstCommand?.BorderShape}");
    }

    private static void VerifyGroupContents(MacControlBar bar, bool horizontal)
    {
        for (int groupIndex = 0; groupIndex < bar.Groups.Count; groupIndex++)
        {
            var group = bar.Groups[groupIndex];
            var children = group is MacControlBar.ExifBlockView exifBlock ? exifBlock.Tiles.ToArray() : group.Subviews;
            switch (bar.GroupKinds[groupIndex])
            {
                case ControlBarGroupKind.Exif:
                    double blockMain = horizontal ? (double)group.Bounds.Width : (double)group.Bounds.Height;
                    for (int index = 0; index < children.Length; index++)
                    {
                        var expected = ExifBlockGeometry.ItemRect(index, children.Length, horizontal, blockMain, bare: !horizontal);
                        RequireFrame(children[index].Frame, ToRect(expected), $"组 {groupIndex} EXIF 项 {index}");
                        if (children[index].Subviews.OfType<NSTextField>().Count() != 2)
                            throw new InvalidOperationException($"组 {groupIndex} EXIF 项 {index} 缺少标签/值两行");
                    }
                    if (group is not MacControlBar.ExifBlockView exifMaterial || exifMaterial.Bare == horizontal)
                        throw new InvalidOperationException("EXIF 块形态与布局方向不符");
                    RequireExifChrome(exifMaterial, !horizontal, $"组 {groupIndex} EXIF 块");
                    break;
                case ControlBarGroupKind.Rating:
                    if (children.Length != 1) throw new InvalidOperationException("评分组不是单个星级控件");
                    var control = children[0];
                    var form = RatingControlGeometry.ResolveForm(horizontal ? (double)group.Bounds.Width : (double)group.Bounds.Height);
                    var controlFrame = RatingControlGeometry.ControlFrame(
                        new LayoutRect(0, 0, (double)group.Bounds.Width, (double)group.Bounds.Height), horizontal);
                    RequireFrame(control.Frame, ToRect(controlFrame), "评分控件外框");
                    if (control is not MacControlBar.RatingControlView ratingControl)
                        throw new InvalidOperationException("评分组缺少星级控件");
                    if (form != RatingControlForm.Expanded)
                        throw new InvalidOperationException("验收窗口下评分控件应保持展开态");
                    double main = horizontal ? (double)control.Bounds.Width : (double)control.Bounds.Height;
                    if (ratingControl.Style != NSGlassEffectViewStyle.Regular
                        || Math.Abs((double)ratingControl.CornerRadius - RatingControlGeometry.Thickness / 2) > .01
                        || ratingControl.ContentView is not { } content)
                        throw new InvalidOperationException("评分控件外框未使用系统玻璃胶囊");
                    RequireColor(ratingControl.TintColor, MacDesignColors.Argb(
                        DesignTokens.ColorToolbarButtonTint, DesignTokens.ShellGlassButtonTintOpacityMac), "评分胶囊玻璃染色");
                    double cross = horizontal ? (double)control.Bounds.Height : (double)control.Bounds.Width;
                    foreach (var button in bar.Ratings)
                    {
                        var slot = RatingControlGeometry.SlotRect((int)button.Tag, main, cross, horizontal, RatingControlGeometry.Slot);
                        RequireFrame(button.Frame, ToRect(slot), $"评分槽位 {button.Tag}");
                        if (!ReferenceEquals(button.Superview, content) || button is not MacControlBar.ToolbarButton native
                            || !native.Bordered || !native.ShowsBorderOnlyWhileMouseInside
                            || native.BezelStyle != NSBezelStyle.Rounded || native.BorderShape != NSControlBorderShape.Circle)
                            throw new InvalidOperationException($"评分槽位 {button.Tag} 未使用玻璃内容区里的原生圆形悬停按钮");
                    }
                    if (Math.Abs(main - RatingControlGeometry.ExpandedLength) > .01)
                        throw new InvalidOperationException($"评分外框主轴 {main} 不是展开态 {RatingControlGeometry.ExpandedLength}");
                    break;
                case ControlBarGroupKind.Command:
                    double commandCross = horizontal ? (double)group.Bounds.Height : (double)group.Bounds.Width;
                    double offset = Math.Max(0, (commandCross - ToolbarFlowLayout.CommandSize) / 2);
                    for (int index = 0; index < children.Length; index++)
                    {
                        double position = ToolbarFlowLayout.CommandOffset(index);
                        var expected = horizontal
                            ? new CGRect(position, offset, ToolbarFlowLayout.CommandSize, ToolbarFlowLayout.CommandSize)
                            : new CGRect(offset, position, ToolbarFlowLayout.CommandSize, ToolbarFlowLayout.CommandSize);
                        RequireFrame(children[index].Frame, expected, $"组 {groupIndex} 命令 {index}");
                        if (children[index] is not NSGlassEffectView glass
                            || glass.ContentView is not MacControlBar.ToolbarButton command
                            || command.BezelStyle != NSBezelStyle.Rounded || command.BorderShape != NSControlBorderShape.Circle
                            || !command.ShowsBorderOnlyWhileMouseInside)
                            throw new InvalidOperationException($"组 {groupIndex} 命令 {index} 未使用原生玻璃视图与圆钮");
                        RequireColor(glass.TintColor, MacDesignColors.Argb(
                            DesignTokens.ColorToolbarButtonTint, DesignTokens.ShellGlassButtonTintOpacityMac),
                            $"组 {groupIndex} 命令 {index} 玻璃染色");
                    }
                    break;
            }
        }
    }

    /// <summary>共享矩形转原生 frame。</summary>
    private static CGRect ToRect(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private static void VerifyReferenceLayouts(MacMainWindow window, List<string> observations)
    {
        var bar = window.ControlBar;
        if (bar.Groups.Count != 3 || bar.ExifItemCount != 4 || bar.Ratings.Count != 6 || bar.Commands.Count != 6)
            throw new InvalidOperationException("固定几何验收需要 4 个 EXIF、6 个评分和 6 个命令");
        try
        {
            double p = ToolbarFlowLayout.Padding;
            double gap = ToolbarFlowLayout.GroupSpacing;
            double thickness = ToolbarFlowLayout.CommandSize;
            double exifWidth = ToolbarFlowLayout.Exif(4, true).Main;
            double exifBareHeight = ToolbarFlowLayout.Exif(4, false, bare: true).Main;
            double rating = RatingControlGeometry.ExpandedLength;
            double commands = ToolbarFlowLayout.Commands(6).Main;
            double rowLine = exifWidth + gap + rating;
            double rowTotal = rowLine + gap + commands;
            double colLine = exifBareHeight + gap + rating;
            double colTotal = colLine + gap + commands;
            double[] cross = [p * 2 + thickness, p * 2 + thickness * 2 + gap, p * 2 + thickness * 3 + gap * 2];
            CGRect RowFrame(double x, double y, double width) => new(x, y, width, thickness);
            CGRect ColFrame(double x, double y, double height) => new(x, y, thickness, height);
            CGRect[] RowOneLine(double main)
            {
                double start = Math.Max(p, (main - rowTotal) / 2);
                return
                [
                    RowFrame(start, p, exifWidth),
                    RowFrame(start + exifWidth + gap, p, rating),
                    RowFrame(start + exifWidth + gap + rating + gap, p, commands),
                ];
            }
            CGRect[] RowTwoLine(double main)
            {
                double first = Math.Max(p, (main - rowLine) / 2);
                double second = Math.Max(p, (main - commands) / 2);
                double next = p + thickness + gap;
                return
                [
                    RowFrame(first, p, exifWidth),
                    RowFrame(first + exifWidth + gap, p, rating),
                    RowFrame(second, next, commands),
                ];
            }
            CGRect[] RowThreeLine(double main)
            {
                double next = p + thickness + gap;
                return
                [
                    RowFrame(Math.Max(p, (main - exifWidth) / 2), p, exifWidth),
                    RowFrame(Math.Max(p, (main - rating) / 2), next, rating),
                    RowFrame(Math.Max(p, (main - commands) / 2), next + thickness + gap, commands),
                ];
            }
            CGRect[] ColOneLine(double main)
            {
                double start = Math.Max(p, (main - colTotal) / 2);
                return
                [
                    ColFrame(p, start, exifBareHeight),
                    ColFrame(p, start + exifBareHeight + gap, rating),
                    ColFrame(p, start + exifBareHeight + gap + rating + gap, commands),
                ];
            }
            CGRect[] ColTwoLine(double main)
            {
                double first = Math.Max(p, (main - colLine) / 2);
                double second = Math.Max(p, (main - commands) / 2);
                double next = p + thickness + gap;
                return
                [
                    ColFrame(p, first, exifBareHeight),
                    ColFrame(p, first + exifBareHeight + gap, rating),
                    ColFrame(next, second, commands),
                ];
            }
            CGRect[] ColThreeLine(double main)
            {
                double next = p + thickness + gap;
                return
                [
                    ColFrame(p, Math.Max(p, (main - exifBareHeight) / 2), exifBareHeight),
                    ColFrame(next, Math.Max(p, (main - rating) / 2), rating),
                    ColFrame(next + thickness + gap, Math.Max(p, (main - commands) / 2), commands),
                ];
            }
            double rowFit = rowTotal + p * 2;
            double rowWrap = rowFit - 1;
            double rowLineFit = rowLine + p * 2;
            double rowLineWrap = rowLineFit - 1;
            double colFit = colTotal + p * 2;
            double colWrap = colFit - 1;
            double colLineFit = colLine + p * 2;
            double colLineWrap = colLineFit - 1;
            // 独立固定几何：EXIF 4 项、评分展开、命令 6 个，组距/外边距取共享流式布局。
            (bool Horizontal, double Main, double Cross, CGRect[] Frames)[] cases =
            [
                (true, rowFit, cross[0], RowOneLine(rowFit)),
                (true, rowWrap, cross[1], RowTwoLine(rowWrap)),
                (true, rowLineFit, cross[1], RowTwoLine(rowLineFit)),
                (true, rowLineWrap, cross[2], RowThreeLine(rowLineWrap)),
                (false, colFit, cross[0], ColOneLine(colFit)),
                (false, colWrap, cross[1], ColTwoLine(colWrap)),
                (false, colLineFit, cross[1], ColTwoLine(colLineFit)),
                (false, colLineWrap, cross[2], ColThreeLine(colLineWrap)),
            ];
            foreach (var test in cases)
            {
                var measured = bar.Measure(test.Horizontal, test.Main);
                double measuredCross = test.Horizontal ? (double)measured.Height : (double)measured.Width;
                if (Math.Abs(measuredCross - test.Cross) > .01)
                    throw new InvalidOperationException($"{test.Horizontal}/{test.Main} 流式交叉轴尺寸错误：{measuredCross} != {test.Cross}");
                bar.Arrange(test.Horizontal ? new CGSize(test.Main, 180) : new CGSize(180, test.Main), test.Horizontal);
                for (int index = 0; index < bar.Groups.Count; index++)
                    RequireFrame(bar.Groups[index].Frame, test.Frames[index], $"{test.Horizontal}/{test.Main} 组 {index}");
                VerifyGroupContents(bar, test.Horizontal);
            }
            VerifyNarrowRatingStaysExpanded(window, observations);
        }
        finally
        {
            var viewport = window.ControlScroll.ContentView.Bounds.Size;
            bar.Measure(window.Main.IsRowLayout, window.Main.IsRowLayout ? (double)viewport.Width : (double)viewport.Height);
            bar.Arrange(viewport, window.Main.IsRowLayout);
        }
        observations.Add($"shared flow geometry: row/column wrap thresholds derived from EXIF {ToolbarFlowLayout.Exif(bar.ExifItemCount, true).Main:0} / rating {RatingControlGeometry.ExpandedLength:0} / commands {ToolbarFlowLayout.Commands(bar.Commands.Count).Main:0}; exact fit and one point below; {ToolbarFlowLayout.Padding:0} point padding/spacing; EXIF item rects, six {RatingControlGeometry.Slot:0}×{RatingControlGeometry.Thickness:0} expanded slots and {ToolbarFlowLayout.CommandSize:0} command buttons all from shared geometry");
    }

    /// <summary>桌面窄窗口也保留完整的展开星排，由整组换列或滚动吸收空间不足。</summary>
    private static void VerifyNarrowRatingStaysExpanded(MacMainWindow window, List<string> observations)
    {
        var bar = window.ControlBar;
        int ratingIndex = Array.IndexOf(bar.GroupKinds.ToArray(), ControlBarGroupKind.Rating);
        if (ratingIndex < 0) throw new InvalidOperationException("窄窗口展开评分验收缺少评分组");
        foreach (bool horizontal in new[] { true, false })
        {
            double availableMain = RatingControlGeometry.CompactMinLength + ToolbarFlowLayout.Padding * 2;
            var sizes = new List<ToolbarGroupSize>
            {
                ToolbarFlowLayout.Exif(bar.ExifItemCount, horizontal, bare: !horizontal),
                ToolbarFlowLayout.Rating(RatingControlGeometry.ExpandedLength),
                ToolbarFlowLayout.Commands(bar.Commands.Count),
            };
            var expected = ToolbarFlowLayout.Arrange(sizes, horizontal, availableMain);
            bar.Arrange(horizontal ? new CGSize(availableMain, 180) : new CGSize(180, availableMain), horizontal);
            var group = bar.Groups[ratingIndex];
            RequireFrame(group.Frame, ToRect(expected.Groups[ratingIndex]), $"{horizontal} 窄窗口展开评分组");
            var control = group.Subviews[0];
            var controlFrame = RatingControlGeometry.ControlFrame(
                new LayoutRect(0, 0, (double)group.Bounds.Width, (double)group.Bounds.Height), horizontal);
            RequireFrame(control.Frame, ToRect(controlFrame), $"{horizontal} 窄窗口展开评分胶囊");
            double main = horizontal ? (double)control.Bounds.Width : (double)control.Bounds.Height;
            double cross = horizontal ? (double)control.Bounds.Height : (double)control.Bounds.Width;
            if (Math.Abs(main - RatingControlGeometry.ExpandedLength) > .01
                || Math.Abs(cross - RatingControlGeometry.Thickness) > .01)
                throw new InvalidOperationException(
                    $"窄窗口评分胶囊 {main}×{cross} 未保持 {RatingControlGeometry.ExpandedLength:0}×{RatingControlGeometry.Thickness:0} 展开态");
            if (control is not MacControlBar.RatingControlView glass
                || glass.Style != NSGlassEffectViewStyle.Regular
                || Math.Abs((double)glass.CornerRadius - RatingControlGeometry.Thickness / 2) > .01
                || glass.ContentView is not { } content)
                throw new InvalidOperationException("展开评分外框未使用系统玻璃胶囊");
            RequireColor(glass.TintColor, MacDesignColors.Argb(
                DesignTokens.ColorToolbarButtonTint, DesignTokens.ShellGlassButtonTintOpacityMac), "窄窗口评分胶囊玻璃染色");
            if (bar.Ratings.Count != 6 || bar.Ratings.Any(button => button.Hidden) || content.Subviews.Length != 6)
                throw new InvalidOperationException("窄窗口未完整显示六个评分槽位");
            foreach (var button in bar.Ratings)
            {
                var slot = RatingControlGeometry.SlotRect((int)button.Tag, main, cross, horizontal, RatingControlGeometry.Slot);
                RequireFrame(button.Frame, ToRect(slot), $"窄窗口评分槽位 {button.Tag}");
            }
        }
        observations.Add($"RATING-07 desktop narrow: rating stays expanded at {RatingControlGeometry.ExpandedLength:0} × {RatingControlGeometry.Thickness:0} in both directions, all six native slots remain visible");
    }

    /// <summary>
    /// TOOLBAR-08：控制栏宿主的裁剪区不得被常驻竖向滚动条挤窄。这里把样式强制设成 legacy 再排布一次，
    /// 宿主必须锁回 Overlay（接入鼠标的系统偏好就等效于 legacy），且竖向滚动条只出现在列布局且文档溢出时。
    /// </summary>
    private static void VerifyControlScroller(MacMainWindow window)
    {
        var scroll = window.ControlScroll;
        // 自然状态（进程带 -AppleShowScrollBars Always 时系统偏好就是 legacy）：宿主应在排布时已锁回 Overlay。
        if (scroll.ScrollerStyle != NSScrollerStyle.Overlay)
            throw new InvalidOperationException($"控制栏滚动条样式不是 Overlay：{scroll.ScrollerStyle}");
        RequireNoGutter(scroll, "自然排布");
        // 再把样式强制成 legacy 后重新排布一次，验证宿主每次都锁回 Overlay。
        scroll.ScrollerStyle = NSScrollerStyle.Legacy;
        scroll.Tile();
        if (scroll.ScrollerStyle != NSScrollerStyle.Overlay)
            throw new InvalidOperationException($"控制栏滚动条样式未锁回 Overlay：{scroll.ScrollerStyle}");
        RequireNoGutter(scroll, "legacy 偏好强制后");
        bool overflow = (double)window.ControlBar.Frame.Height > (double)scroll.ContentView.Bounds.Height + .5;
        bool expectedScroller = !window.Main.IsRowLayout && overflow;
        if (scroll.HasVerticalScroller != expectedScroller)
            throw new InvalidOperationException(
                $"控制栏竖向滚动条开关与布局/溢出不符：row={window.Main.IsRowLayout}, overflow={overflow}, has={scroll.HasVerticalScroller}");
    }

    /// <summary>裁剪区宽度必须等于滚动宿主宽度（竖向滚动条不得挤窄内容）。</summary>
    private static void RequireNoGutter(NSScrollView scroll, string stage)
    {
        double gutter = (double)scroll.Bounds.Width - (double)scroll.ContentView.Bounds.Width;
        if (Math.Abs(gutter) > .5)
            throw new InvalidOperationException($"{stage}控制栏裁剪区被竖向滚动条挤窄 {gutter:0.##} 点：clip {scroll.ContentView.Bounds.Width} / bar {scroll.Bounds.Width}");
    }

    /// <summary>以窗口中的真实鼠标按下/抬起驱动星级按钮，先核对命中对象再等待磁盘真值。</summary>
    private static async Task ClickRatingButtonAsync(MacMainWindow window, ImageFile file, int target, LayoutMode mode)
    {
        var button = window.ControlBar.Ratings[target];
        var location = button.ConvertPointToView(new CGPoint(button.Bounds.GetMidX(), button.Bounds.GetMidY()), null);
        var hit = window.Window.ContentView!.HitTest(location);
        if (!ReferenceEquals(hit, button))
            throw new InvalidOperationException($"{mode} 星级指针命中错误：target={target}, hit={hit?.GetType().FullName ?? "null"}, hitTag={(hit as NSButton)?.Tag.ToString() ?? "-"}, point={location}, button={button.Frame}");
        foreach (var type in new[] { NSEventType.LeftMouseDown, NSEventType.LeftMouseUp })
        {
            using var nativeEvent = NSEvent.MouseEvent(type, location, 0, NSProcessInfo.ProcessInfo.SystemUptime,
                window.Window.WindowNumber, null!, 1, 1, type == NSEventType.LeftMouseDown ? 1 : 0)
                ?? throw new InvalidOperationException("星级鼠标事件创建失败");
            NSApplication.SharedApplication.PostEvent(nativeEvent, false);
        }
        await WaitAsync(() => file.Rating == target, $"{mode} 真实指针评分写回 {target}");
    }

    /// <summary>TOOLBAR-03/RATING-04：点亮星 color.star.on、空心星 color.star.off、清零叉中性 color.star.clear；冲突时 0 号取 color.star.conflict。</summary>
    private static void VerifyRatingGroupColors(MacMainWindow window)
    {
        var bar = window.ControlBar;
        if (bar.Ratings.Count != 6) throw new InvalidOperationException("评分组按钮数量不是 6");
        int rating = window.Main.CurrentFile?.Rating ?? 0;
        if (window.Main.CurrentFile?.HasRatingConflict == true)
        {
            if (bar.Ratings[0].Image?.Template != false)
                throw new InvalidOperationException("评分组冲突三角未使用原生层级着色");
            RequireColor(bar.Ratings[0].ContentTintColor, MacDesignColors.Argb(DesignTokens.ColorStarConflict), "评分组冲突三角");
        }
        else
        {
            if (bar.Ratings[0].Image?.Template != false)
                throw new InvalidOperationException("评分组清零叉未使用原生层级着色");
            RequireColor(bar.Ratings[0].ContentTintColor, MacDesignColors.Argb(DesignTokens.ColorStarClear), "评分组清零叉");
        }
        for (int value = 1; value < 6; value++)
            RequireColor(bar.Ratings[value].ContentTintColor,
                MacDesignColors.Argb(value <= rating ? DesignTokens.ColorStarOn : DesignTokens.ColorStarOff), $"评分组 {value} 星");
    }

    /// <summary>TOOLBAR-04：评分快捷命令为星形内叠数字，数字取 ToolbarRatingDigitFontSize 半粗、按钮底色并居中，且不拦截按钮点击。</summary>
    private static void VerifyRatingCommand(NSButton button, string digit)
    {
        var label = button.Subviews.OfType<NSTextField>().SingleOrDefault(field => field.StringValue == digit)
            ?? throw new InvalidOperationException($"评分快捷命令 {digit} 缺少星形内叠数字");
        if (Math.Abs((double)label.Font.PointSize - DesignTokens.ToolbarRatingDigitFontSize) > .01)
            throw new InvalidOperationException($"评分快捷命令数字字号 {label.Font.PointSize} 不是 {DesignTokens.ToolbarRatingDigitFontSize}");
        RequireColor(label.TextColor, MacDesignColors.Argb(DesignTokens.ColorToolbarCommandBackground), "评分快捷命令数字");
        if (Math.Abs((double)(label.Frame.X + label.Frame.Width / 2) - (double)button.Bounds.Width / 2) > .75
            || Math.Abs((double)(label.Frame.Y + label.Frame.Height / 2) - (double)button.Bounds.Height / 2) > .75)
            throw new InvalidOperationException($"评分快捷命令数字未叠在星形中心：{label.Frame} / {button.Bounds}");
        if (button.Image == null || button.Title.Length != 0)
            throw new InvalidOperationException("评分快捷命令仍把数字作为并排标题显示");
        var center = button.ConvertPointToView(new CGPoint(button.Bounds.Width / 2, button.Bounds.Height / 2), null);
        var hit = button.Window?.ContentView?.HitTest(center);
        if (!ReferenceEquals(hit, button))
            throw new InvalidOperationException($"评分快捷命令中心命中不到按钮本身（星内数字拦截了点击）：{hit?.GetType().Name ?? "null"}");
        if (!ReferenceEquals(button.ContentTintColor, NSColor.Label))
            throw new InvalidOperationException("评分快捷命令星形未取主文字色 color.text.primary");
    }

    /// <summary>TOOLBAR-04：0 星是清零叉，不带叠层数字。</summary>
    private static void VerifyClearRatingCommand(NSButton button)
    {
        if (button.Image == null || button.Subviews.OfType<NSTextField>().Any())
            throw new InvalidOperationException("0 星评分快捷命令不是纯清零叉");
        if (!ReferenceEquals(button.ContentTintColor, NSColor.Label))
            throw new InvalidOperationException("0 星评分快捷命令未取主文字色 color.text.primary");
    }

    /// <summary>把两个 AppKit 颜色都转到 sRGB 后逐分量比较（令牌颜色经 MacDesignColors 生成，同一色空间）。</summary>
    private static void RequireColor(NSColor? actual, NSColor expected, string context)
    {
        var lhs = actual?.UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        var rhs = expected.UsingColorSpace(NSColorSpace.SRGBColorSpace)?.CGColor.Components;
        if (lhs == null || rhs == null || lhs.Length < 4 || rhs.Length < 4)
            throw new InvalidOperationException($"{context}颜色无法换算到 sRGB");
        for (int channel = 0; channel < 4; channel++)
            if (Math.Abs((double)lhs[channel] - (double)rhs[channel]) > .004)
                throw new InvalidOperationException($"{context}颜色不符：{actual} 预期 {expected}");
    }

    /// <summary>
    /// TOOLBAR-05：EXIF 块横排只叠栏底之上的浅白半透层（圆角 12、无边框、不叠加模糊），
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
        if (Math.Abs((double)layer.CornerRadius - ExifBlockGeometry.CornerRadius) > .01)
            throw new InvalidOperationException(
                $"{context}圆角 {layer.CornerRadius} ≠ {ExifBlockGeometry.CornerRadius:0.#}");
        if (layer.BackgroundColor is not { } actual)
            throw new InvalidOperationException($"{context}缺少叠色层");
        RequireColor(NSColor.FromCGColor(actual), MacDesignColors.Argb(DesignTokens.ColorToolbarExifOverlay),
            $"{context}叠色");
    }

    private static void RequireFrame(CGRect actual, CGRect expected, string context)
    {
        if (Math.Abs((double)(actual.X - expected.X)) > .01 || Math.Abs((double)(actual.Y - expected.Y)) > .01 ||
            Math.Abs((double)(actual.Width - expected.Width)) > .01 || Math.Abs((double)(actual.Height - expected.Height)) > .01)
            throw new InvalidOperationException($"{context}：实际 {actual}，预期 {expected}");
    }

    /// <summary>TOOLBAR-08：重建不重置用户滚动位置，换向或尺寸变化后只夹取到合法范围。</summary>
    private static async Task VerifyControlScrollOffsetAsync(MacMainWindow window, SettingsViewModel settings, List<string> observations)
    {
        var scroll = window.ControlScroll;
        double rowOffset = (double)scroll.ContentView.Bounds.X;
        if (rowOffset <= 0) throw new InvalidOperationException("控制栏横向滚动未生效，无法核对偏移保持");
        var next = settings.Hotkeys.Single(hotkey => hotkey.Command == "Next");
        var originalPrimary = next.PrimaryHotkey;
        next.PrimaryHotkey = AppGesture.FromKey(new AppKeyGesture(GestureKey.D9, GestureModifiers.Control));
        await Task.Delay(150);
        next.PrimaryHotkey = originalPrimary;
        await Task.Delay(200);
        double rebuiltOffset = (double)scroll.ContentView.Bounds.X;
        if (Math.Abs(rebuiltOffset - rowOffset) > 1)
            throw new InvalidOperationException($"控制栏重建把滚动位置从 {rowOffset:0.##} 重置为 {rebuiltOffset:0.##}");

        // 换向前把位置推到行布局的末端；换向后的文档尺寸不同，必须夹到列布局的合法范围。
        double rowMaximum = Math.Max(0, (double)window.ControlBar.Frame.Width - (double)scroll.ContentView.Bounds.Width);
        scroll.ContentView.ScrollToPoint(new CGPoint(rowMaximum, 0));
        scroll.ReflectScrolledClipView(scroll.ContentView);
        settings.LayoutMode = LayoutMode.Col;
        window.Window.SetContentSize(new CGSize(650, 480));
        await Task.Delay(250);
        var bounds = scroll.ContentView.Bounds;
        double maximumX = Math.Max(0, (double)window.ControlBar.Frame.Width - (double)bounds.Width);
        double maximumY = Math.Max(0, (double)window.ControlBar.Frame.Height - (double)bounds.Height);
        if (bounds.X < -.5 || bounds.X > maximumX + .5 || bounds.Y < -.5 || bounds.Y > maximumY + .5)
            throw new InvalidOperationException($"控制栏换向后的滚动偏移未被夹取：offset={bounds.Location}, max=({maximumX:0.##},{maximumY:0.##})");
        observations.Add($"scroll offset kept across rebuild ({rowOffset:0.##}→{rebuiltOffset:0.##}) and clamped after direction change to ({bounds.X:0.##},{bounds.Y:0.##}) within ({maximumX:0.##},{maximumY:0.##})");
    }

    /// <summary>读取整个原生玻璃控件，核对常态覆盖、真实指针命中、系统悬停配置与按下反馈。</summary>
    private static async Task VerifyButtonSurfaceAsync(NSGlassEffectView glass, NSButton button, string output)
    {
        var window = button.Window ?? throw new InvalidOperationException("命令按钮没有原生窗口");
        window.MakeKeyAndOrderFront(null);
        await Task.Delay(120);
        string path = System.IO.Path.Combine(output, "toolbar-button-surface.png");
        using var bitmap = CaptureViewRegion(window, glass, path);
        var painted = Enumerable.Range(0, bitmap.Height).Where(row =>
        {
            var color = bitmap.GetPixel(bitmap.Width / 2, row);
            return color.Alpha > 0 && Math.Max(color.Red, Math.Max(color.Green, color.Blue)) > 25;
        }).ToArray();
        if (painted.Length == 0 || painted[^1] - painted[0] < bitmap.Height * .8)
            throw new InvalidOperationException("系统玻璃表面没有覆盖方形区域");
        var location = button.ConvertPointToView(new CGPoint(button.Bounds.GetMidX(), button.Bounds.GetMidY()), null);
        using (var hover = NSEvent.MouseEvent(NSEventType.MouseMoved, location, 0,
            NSProcessInfo.ProcessInfo.SystemUptime, window.WindowNumber, null!, 1, 1, 0)!)
            NSApplication.SharedApplication.PostEvent(hover, false);
        await Task.Delay(120);
        string hovered = Path.Combine(output, "toolbar-button-hover.png");
        using (CaptureViewRegion(window, glass, hovered)) { }
        if (!ReferenceEquals(window.ContentView!.HitTest(location), button) || !button.ShowsBorderOnlyWhileMouseInside)
            throw new InvalidOperationException("真实指针未命中命令按钮，或缺少 AppKit 悬停边框配置");
        button.Cell!.Highlighted = true;
        button.NeedsDisplay = true;
        await Task.Delay(120);
        string pressed = Path.Combine(output, "toolbar-button-pressed.png");
        using (CaptureViewRegion(window, glass, pressed)) { }
        if (File.ReadAllBytes(hovered).SequenceEqual(File.ReadAllBytes(pressed))) throw new InvalidOperationException("按钮按下无可见反馈");
        button.Cell.Highlighted = false;
        using (var leave = NSEvent.MouseEvent(NSEventType.MouseMoved, CGPoint.Empty, 0,
            NSProcessInfo.ProcessInfo.SystemUptime, window.WindowNumber, null!, 1, 1, 0)!)
            NSApplication.SharedApplication.PostEvent(leave, false);
        await Task.Delay(80);
    }

    /// <summary>TOOLBAR-10：系统玻璃染色后离屏缓存无法包含玻璃合成，改从 WindowServer 窗口截图按视图矩形裁切。</summary>
    private static SKBitmap CaptureViewRegion(NSWindow window, NSView view, string path)
    {
        string full = Path.Combine(Path.GetTempPath(), $"pv-view-{Guid.NewGuid():N}.png");
        NativeSnapshots.SaveWindow(window, full);
        try
        {
            using var source = SKBitmap.Decode(full) ?? throw new InvalidOperationException("窗口截图无法读取");
            var rect = view.ConvertRectToView(view.Bounds, null);
            double scaleX = source.Width / (double)window.Frame.Width;
            double scaleY = source.Height / (double)window.Frame.Height;
            int left = Math.Clamp((int)Math.Round((double)rect.X * scaleX), 0, source.Width - 1);
            int top = Math.Clamp((int)Math.Round(((double)window.Frame.Height - ((double)rect.Y + (double)rect.Height)) * scaleY), 0, source.Height - 1);
            int width = Math.Clamp((int)Math.Round((double)rect.Width * scaleX), 1, source.Width - left);
            int height = Math.Clamp((int)Math.Round((double)rect.Height * scaleY), 1, source.Height - top);
            var crop = new SKBitmap(width, height, source.ColorType, source.AlphaType);
            using (var canvas = new SKCanvas(crop))
                canvas.DrawBitmap(source, new SKRect(left, top, left + width, top + height), new SKRect(0, 0, width, height));
            using var image = SKImage.FromBitmap(crop);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("按钮区域截图编码失败");
            using (var stream = File.Create(path)) data.SaveTo(stream);
            return crop;
        }
        finally
        {
            File.Delete(full);
        }
    }

    /// <summary>
    /// FILM-06：用胶片栏卡片的真实星级按钮改写自有可写副本，核对文件级写回、主图身份与筛选连续性的两半
    /// （当前照片改星后落出筛选仍暂留、用户切走后才移除），收尾还原评级与进入本检查时的打开状态。
    /// </summary>
    private static async Task VerifyRatingContinuityAsync(MacMainWindow window, List<string> observations)
    {
        var settings = window.Main.Settings;
        var filter = window.Main.FileVM.FilterBar;
        var thumbnailList = window.Main.FileVM.ThumbnailList;
        var entryFile = window.Main.CurrentFile ?? throw new InvalidOperationException("评分连续性回归缺少进入时的当前照片");
        string entryPath = entryFile.File.RequireLocalPath();
        var entryId = entryFile.File.StorageId;
        bool entryThumbnailVisible = window.Main.IsThumbnailViewVisible;
        string entryFilter = filter.SelectedRatingFilter;
        string fixtures = FixturePaths.Resolve("toolbar");
        var entryRatings = new Dictionary<string, int>(StringComparer.Ordinal);
        var entryLocalPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        int entryRating = 0;
        // 星级按钮只在卡片创建时按设置显隐，故先打开胶片栏与评分组再建卡片。
        settings.ShowRating = true;
        window.Main.IsThumbnailViewVisible = true;
        await Task.Delay(250);

        async Task RestoreAsync()
        {
            filter.SelectedRatingFilter = entryFilter;
            foreach (var pair in entryRatings)
            {
                var candidate = window.Main.FolderVM.AllFiles.FirstOrDefault(item => item.File.StorageId.Value == pair.Key);
                if (candidate != null && candidate.Rating != pair.Value) await window.Main.SetRatingAsync(candidate, pair.Value);
            }
            window.Main.IsThumbnailViewVisible = entryThumbnailVisible;
            if (window.Main.CurrentFile?.File.StorageId != entryId) await window.Main.FolderVM.OpenImageAsync(new LocalFileRef(entryPath));
        }

        try
        {
            // 只对自有可写副本操作：调用方传入别的图片时先切到副本目录。
            if (!IsOwnedFixtureFile(window.Main.CurrentFile)) await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(fixtures));
            await WaitAsync(() => window.Main.CurrentFile != null && thumbnailList.FilteredFiles.Count == 3, "自有评分副本载入");
            var file = window.Main.CurrentFile!;
            if (!IsOwnedFixtureFile(file)) throw new InvalidOperationException("评分连续性回归未落在自有可写副本上");
            foreach (var candidate in window.Main.FolderVM.AllFiles)
            {
                string candidatePath = candidate.File.RequireLocalPath();
                string candidateKey = candidate.File.StorageId.Value;
                entryLocalPaths[candidateKey] = candidatePath;
                entryRatings[candidateKey] = (await ExifLoader.LoadExifDataAsync(new LocalFileRef(candidatePath)))?.Rating ?? 0;
            }
            entryRating = entryRatings[file.File.StorageId.Value];
            int target = entryRating == 3 ? 2 : 3;
            var other = window.Main.FolderVM.AllFiles.First(candidate => !ReferenceEquals(candidate, file));
            // 另一张副本先与当前照片同星级，才能同时构成“当前照片改星后落出筛选”和“列表里还有符合筛选的照片”。
            if (entryRatings[other.File.StorageId.Value] != entryRating) await window.Main.SetRatingAsync(other, entryRating);
            await WaitAsync(() => file.Rating == entryRating && other.Rating == entryRating, "自有副本评级就绪");
            string key = $"Eq{entryRating}";
            filter.SelectedRatingFilter = key;
            await Task.Delay(250);
            if (!thumbnailList.FilteredFiles.Contains(file) || !thumbnailList.FilteredFiles.Contains(other))
                throw new InvalidOperationException($"筛选键 {key} 与自有副本评级不一致，无法核对暂留规则");

            window.Main.FileVM.ThumbnailList.ScrollToCurrent();
            var card = await WaitForCardAsync(window, file);
            var star = Descendants(card.View).OfType<NSButton>().SingleOrDefault(button => button.ToolTip == $"{target}星")
                ?? throw new InvalidOperationException("胶片栏卡片缺少目标星级的按钮");
            if (star.Hidden) throw new InvalidOperationException("胶片栏卡片星级按钮未按设置显示");
            var starCenter = new CGPoint(star.Bounds.Width / 2, star.Bounds.Height / 2);
            var cardHit = card.View.HitTest(star.ConvertPointToView(starCenter, card.View.Superview));
            var windowHit = window.Window.ContentView!.HitTest(star.ConvertPointToView(starCenter, null));
            if (cardHit is not NSButton || windowHit is not NSButton)
                throw new InvalidOperationException($"星级按钮未独立命中，点星会选中父卡片：card={cardHit?.GetType().Name ?? "null"}, window={windowHit?.GetType().Name ?? "null"}");
            star.PerformClick(star);
            await WaitAsync(() => file.Rating == target, $"胶片栏星级按钮写回 {target} 星");
            var written = await ExifLoader.LoadExifDataAsync(new LocalFileRef(file.File.RequireLocalPath()));
            if (file.Rating != target || written?.Rating != target)
                throw new InvalidOperationException($"胶片栏星级按钮未写回文件：memory={file.Rating}, file={written?.Rating}");
            if (!ReferenceEquals(window.Main.CurrentFile, file))
                throw new InvalidOperationException("胶片栏星级按钮改变了当前主图身份");
            if (!thumbnailList.FilteredFiles.Contains(file))
                throw new InvalidOperationException("改星后当前照片未按 FILM-06 暂留，选片进度瞬间丢失");
            observations.Add($"real filmstrip star button writes {target} stars to the owned fixture XMP without changing the current photo; the card stays listed although it no longer matches {key}");

            window.Main.CurrentFile = other;
            await WaitAsync(() => !thumbnailList.FilteredFiles.Contains(file), "切走后移除不符合筛选的照片");
            int expected = window.Main.FolderVM.AllFiles.Count(candidate => candidate.Rating == entryRating);
            if (thumbnailList.FilteredFiles.Contains(file) || thumbnailList.FilteredFiles.Count != expected)
                throw new InvalidOperationException($"切走后筛选列表与 {key} 不一致：count={thumbnailList.FilteredFiles.Count}, expected={expected}");

            await RestoreAsync();
            bool restored = filter.SelectedRatingFilter == entryFilter && window.Main.CurrentFile?.File.StorageId == entryId;
            foreach (var pair in entryRatings)
                restored &= (await ExifLoader.LoadExifDataAsync(new LocalFileRef(entryLocalPaths[pair.Key])))?.Rating == pair.Value;
            if (!restored)
                throw new InvalidOperationException("评分连续性回归未还原自有副本评级与进入时的打开状态");
            observations.Add($"leaving the photo drops it from {key} with the filtered count matching the shared filter; owned fixture stars and filter restored to {entryRating}/{entryFilter}");
        }
        finally
        {
            try { await RestoreAsync(); }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 评分连续性收尾还原失败：" + exception.Message); }
        }
    }

    /// <summary>
    /// SHELL-12：切图与评分写回只刷新内容摘要，不重挂仍在的控件——命令按钮、评分控件与 EXIF 块
    /// 保持同一实例，悬停、按下与键盘焦点因此不被打断。只对自有可写副本改写评级。
    /// </summary>
    private static async Task VerifyLiveRefreshAsync(MacMainWindow window, List<string> observations)
    {
        var settings = window.Main.Settings;
        var filter = window.Main.FileVM.FilterBar;
        var entry = window.Main.CurrentFile ?? throw new InvalidOperationException("就地刷新回归缺少进入时的当前照片");
        string entryPath = entry.File.RequireLocalPath();
        string? entryId = entry.File.StorageId.Value;
        string entryFilter = filter.SelectedRatingFilter;
        bool entryThumbnailVisible = window.Main.IsThumbnailViewVisible;
        var entryRatings = new Dictionary<string, int>(StringComparer.Ordinal);
        var entryExif = settings.ExifDisplayItems.ToDictionary(item => item.PropertyName, item => item.IsEnabled, StringComparer.Ordinal);
        var fixtures = FixturePaths.Resolve("toolbar");
        settings.ShowRating = true;
        window.Main.IsThumbnailViewVisible = true;
        filter.SelectedRatingFilter = "All";
        // 设置保存轮次可能以新项替换列表：按当前生效集合重新启用四项摘要，作为本次回归的固定前提。
        foreach (var item in settings.ExifDisplayItems)
            item.IsEnabled = item.PropertyName is "Aperture" or "ExposureTime" or "Iso" or "EquivFocalLength";
        await Task.Delay(250);
        try
        {
            if (!IsOwnedFixtureFile(window.Main.CurrentFile)) await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(fixtures));
            await WaitAsync(() => window.Main.CurrentFile != null && window.Main.FileVM.ThumbnailList.FilteredFiles.Count == 3,
                "就地刷新回归载入自有副本");
            var files = window.Main.FileVM.ThumbnailList.FilteredFiles;
            var first = files[0];
            var second = files[1];
            foreach (var candidate in window.Main.FolderVM.AllFiles)
                entryRatings[candidate.File.StorageId.Value] =
                    (await ExifLoader.LoadExifDataAsync(new LocalFileRef(candidate.File.RequireLocalPath())))?.Rating ?? 0;
            window.Main.CurrentFile = first;
            await Task.Delay(250);
            await WaitAsync(() => window.ControlBar.Groups.OfType<MacControlBar.ExifBlockView>().Any(), "就地刷新回归 EXIF 组就绪");

            var exif = window.ControlBar.Groups.OfType<MacControlBar.ExifBlockView>().Single();
            var exifTile = exif.Tiles[0];
            var ratingControl = window.ControlBar.RatingControl;
            var ratingClear = window.ControlBar.Ratings[0];
            var command = window.ControlBar.Commands["Next"];
            void RequireSameInstances(string stage)
            {
                var nowExif = window.ControlBar.Groups.OfType<MacControlBar.ExifBlockView>().SingleOrDefault();
                if (!ReferenceEquals(nowExif, exif)) throw new InvalidOperationException($"{stage}替换了 EXIF 块");
                if (!ReferenceEquals(nowExif!.Tiles[0], exifTile)) throw new InvalidOperationException($"{stage}替换了 EXIF 信息项");
                if (!ReferenceEquals(window.ControlBar.RatingControl, ratingControl))
                    throw new InvalidOperationException($"{stage}替换了评分控件");
                if (!ReferenceEquals(window.ControlBar.Ratings[0], ratingClear))
                    throw new InvalidOperationException($"{stage}替换了评分槽位按钮");
                if (!ReferenceEquals(window.ControlBar.Commands.GetValueOrDefault("Next"), command))
                    throw new InvalidOperationException($"{stage}替换了命令按钮");
            }

            command.PerformClick(command);
            await WaitAsync(() => ReferenceEquals(window.Main.CurrentFile, second), "就地刷新回归切到下一张");
            await Task.Delay(250);
            RequireSameInstances("切图后");
            if (window.ControlBar.Commands["Open"].Enabled != true)
                throw new InvalidOperationException("切图后命令可用态错误");
            observations.Add("SHELL-12: switching photos refreshes EXIF text and rating state without replacing the command button, rating control or EXIF block");

            int target = entryRatings[second.File.StorageId.Value] == 3 ? 2 : 3;
            await ClickRatingButtonAsync(window, second, target, settings.LayoutMode);
            await Task.Delay(250);
            RequireSameInstances("评分写回后");
            RequireColor(window.ControlBar.Ratings[target].ContentTintColor,
                MacDesignColors.Argb(DesignTokens.ColorStarOn), "就地刷新后点亮星");
            observations.Add("SHELL-12: a real rating writeback updates the retained rating slots in place, so hover, press and keyboard focus survive");
        }
        finally
        {
            foreach (var pair in entryRatings)
            {
                var candidate = window.Main.FolderVM.AllFiles.FirstOrDefault(file => file.File.StorageId.Value == pair.Key);
                if (candidate != null && candidate.Rating != pair.Value) await window.Main.SetRatingAsync(candidate, pair.Value);
            }
            filter.SelectedRatingFilter = entryFilter;
            window.Main.IsThumbnailViewVisible = entryThumbnailVisible;
            foreach (var item in settings.ExifDisplayItems)
                if (entryExif.TryGetValue(item.PropertyName, out bool enabled)) item.IsEnabled = enabled;
            try
            {
                if (window.Main.CurrentFile?.File.StorageId.Value != entryId)
                    await window.Main.FolderVM.OpenImageAsync(new LocalFileRef(entryPath));
            }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 就地刷新回归收尾还原失败：" + exception.Message); }
            await Task.Delay(200);
        }
    }

    /// <summary>
    /// RATING-04：用自有 JPG 副本 + 自建同名 sidecar 形成真实的两来源冲突，核对胶片栏与控制栏
    /// 0 号槽位的警示三角（几何不变）、纵向来源条目、三种实际展开方向、连续重开与指针移入、
    /// 任一条目整组统一写入、冲突解除后关闭且不误报失败，以及卡片入口不切换当前主图。
    /// </summary>
    private static async Task VerifyRatingConflictAsync(MacMainWindow window, string output, List<string> observations)
    {
        var settings = window.Main.Settings;
        var entry = window.Main.CurrentFile ?? throw new InvalidOperationException("评分冲突回归缺少进入时的当前照片");
        string entryPath = entry.File.RequireLocalPath();
        bool entryShowRating = settings.ShowRating;
        bool entryThumbnailVisible = window.Main.IsThumbnailViewVisible;
        string root = System.IO.Path.GetFullPath("artifacts/acceptance/native-p2-acceptance/rating-conflict-fixtures");
        string photoPath = System.IO.Path.Combine(root, "conflict.jpg");
        string cleanPath = System.IO.Path.Combine(root, "clean.jpg");
        string sidecarPath = System.IO.Path.Combine(root, "conflict.xmp");
        int failures = 0;
        void OnFailed(ImageFile failed, int rating) => failures++;
        try
        {
            settings.ShowRating = true;
            window.Main.IsThumbnailViewVisible = true;
            Directory.CreateDirectory(root);
            File.Copy(FixturePaths.Resolve("toolbar", "toolbar-01.jpg"), photoPath, true);
            File.Copy(FixturePaths.Resolve("toolbar", "toolbar-02.jpg"), cleanPath, true);
            File.Delete(sidecarPath);
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            await WaitAsync(() => window.Main.CurrentFile != null && window.Main.FolderVM.AllFiles.Count == 2, "冲突夹具载入");
            var conflict = window.Main.FolderVM.AllFiles.Single(file => file.Name == "conflict.jpg");
            var clean = window.Main.FolderVM.AllFiles.Single(file => file.Name == "clean.jpg");
            window.Main.CurrentFile = conflict;
            await window.Main.SetRatingAsync(conflict, 2);
            await WaitAsync(() => conflict.Rating == 2, "内嵌来源写回 2 星");
            // sidecar 是独立来源：同目录刷新会重读它，两份不同事实即构成组级冲突。
            await File.WriteAllTextAsync(sidecarPath, SidecarPacket(1));
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            await WaitAsync(() => window.Main.CurrentFile != null && window.Main.CurrentFile.HasRatingConflict
                && window.Main.CurrentFile.RatingSources.Count == 2, "来源冲突就绪");
            conflict = window.Main.CurrentFile!;
            await Task.Delay(150);

            // 控制栏 0 号：三角 + color.star.conflict，槽位几何与命中区保持不变。
            var clear = window.ControlBar.Ratings[0];
            var ratingControl = clear.Superview ?? throw new InvalidOperationException("评分槽位缺少控件外框");
            bool ratingRow = window.Main.IsRowLayout;
            double slotMain = ratingRow ? (double)ratingControl.Bounds.Width : (double)ratingControl.Bounds.Height;
            double slotCross = ratingRow ? (double)ratingControl.Bounds.Height : (double)ratingControl.Bounds.Width;
            var expectedSlot = RatingControlGeometry.SlotRect(0, slotMain, slotCross, ratingRow, RatingControlGeometry.Slot);
            if (clear.Tag != 0)
                throw new InvalidOperationException($"评分组 0 号 Tag 不是 0：{clear.Tag}");
            RequireFrame(clear.Frame, ToRect(expectedSlot), "冲突三角改变了评分组 0 号槽位几何");
            if (clear.Image?.Template != false)
                throw new InvalidOperationException("控制栏冲突三角未使用原生层级着色");
            RequireColor(clear.ContentTintColor, MacDesignColors.Argb(DesignTokens.ColorStarConflict), "控制栏冲突三角");
            if (clear.ToolTip != "星级冲突")
                throw new InvalidOperationException($"控制栏冲突入口提示错误：{clear.ToolTip}");

            window.Main.RatingWriteFailed += OnFailed;
            var currentBefore = window.Main.CurrentFile;
            var popover = window.RatingSourcesPopover;
            var sources = window.Main.RatingSources.Items;
            string[] starTips = ["无星级", "1星", "2星", "3星", "4星", "5星"];
            static double MidY(CGRect frame) => (double)(frame.Y + frame.Height / 2);
            var shortLayout = MacRatingSourcesPopover.MeasureEntryLayout("A6702544.ARW", "ARW", "1星");
            if (shortLayout.TwoLines
                || Math.Abs(MidY(shortLayout.NameFrame) - MidY(shortLayout.StatusFrame)) > .5
                || Math.Abs(MidY(shortLayout.BadgeFrame) - MidY(shortLayout.StatusFrame)) > .5
                || (double)shortLayout.NameFrame.X >= (double)shortLayout.BadgeFrame.X
                || (double)shortLayout.BadgeFrame.X >= (double)shortLayout.StatusFrame.X
                || Math.Abs((double)(shortLayout.StatusFrame.Right - shortLayout.NameFrame.X)
                    - MacRatingSourcesPopover.EntryContentWidth) > .01)
                throw new InvalidOperationException("来源三信息没有按文件名居左、来源与状态居右同行排列");
            var longLayout = MacRatingSourcesPopover.MeasureEntryLayout(
                "rating-conflict-source-with-a-deliberately-long-name.jpg", "JPG", "1星");
            if (!longLayout.TwoLines
                || Math.Abs((double)longLayout.NameFrame.Width - MacRatingSourcesPopover.EntryContentWidth) > .01
                || (double)longLayout.NameFrame.Y >= (double)longLayout.BadgeFrame.Y
                || Math.Abs(MidY(longLayout.BadgeFrame) - MidY(longLayout.StatusFrame)) > .5
                || Math.Abs((double)(longLayout.StatusFrame.Right - longLayout.NameFrame.X)
                    - MacRatingSourcesPopover.EntryContentWidth) > .01)
                throw new InvalidOperationException("长文件名没有改为双行信息布局或文件名越出浮窗宽度");
            observations.Add("RATING-04: source popover keeps three info items on one line and switches to two lines for long names");
            CGRect[]? reopenedFrames = null;
            NSView? previousContent = null;
            IntPtr previousPopover = IntPtr.Zero;
            IntPtr previousController = IntPtr.Zero;
            CGRect? initialContentFrame = null;
            foreach (var mode in new[] { LayoutMode.Row, LayoutMode.Col })
            {
                settings.LayoutMode = mode;
                await Task.Delay(200);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    clear = window.ControlBar.Ratings[0];
                    var anchorScreen = window.Window.ConvertRectToScreen(clear.ConvertRectToView(clear.Bounds, null));
                    clear.PerformClick(clear);
                    await WaitAsync(() => popover.IsOpen, $"来源浮窗展开 {mode}/{attempt}");
                    await Task.Delay(60);
                    if (previousContent == null)
                    {
                        previousPopover = popover.PopoverHandle;
                        previousController = popover.ControllerHandle;
                    }
                    else if (!ReferenceEquals(previousContent, popover.Content)
                        || previousPopover != popover.PopoverHandle
                        || previousController != popover.ControllerHandle
                        || popover.PresentationCount != 1)
                    {
                        throw new InvalidOperationException("重开没有复用主窗口唯一的 popover/controller/content");
                    }
                    previousContent = popover.Content;
                    initialContentFrame ??= popover.Content.Frame;
                    if (popover.Content.Frame != initialContentFrame.Value
                        || Math.Abs((double)popover.Content.Bounds.Width - popover.ContentSize.Width) > .01
                        || Math.Abs((double)popover.Content.Bounds.Height - popover.ContentSize.Height) > .01)
                        throw new InvalidOperationException($"第 {mode}/{attempt} 次打开的内容视图发生累计偏移或尺寸错位：frame={popover.Content.Frame}, initial={initialContentFrame.Value}, bounds={popover.Content.Bounds}, contentSize={popover.ContentSize}");
                    if (popover.Content.Layer is { BackgroundColor: not null } || (popover.Content.Layer?.BorderWidth ?? 0) > 0)
                        throw new InvalidOperationException("来源浮窗重复绘制了自定义背景或描边，覆盖了原生毛玻璃");
                    sources = window.Main.RatingSources.Items;
                    var expectedEdge = mode == LayoutMode.Row ? NSRectEdge.MinYEdge : NSRectEdge.MinXEdge;
                    if (popover.LastPreferredEdge != expectedEdge)
                        throw new InvalidOperationException($"{mode} 控制栏浮窗展开方向错误：{popover.LastPreferredEdge}");
                    var popoverFrame = (popover.Content.Window ?? throw new InvalidOperationException("来源浮窗没有原生窗口")).Frame;
                    double anchorCenterX = (double)(anchorScreen.X + anchorScreen.Width / 2);
                    double anchorCenterY = (double)(anchorScreen.Y + anchorScreen.Height / 2);
                    double popoverCenterX = (double)(popoverFrame.X + popoverFrame.Width / 2);
                    double popoverCenterY = (double)(popoverFrame.Y + popoverFrame.Height / 2);
                    if (mode == LayoutMode.Row && popoverCenterY <= anchorCenterY
                        || mode == LayoutMode.Col && popoverCenterX >= anchorCenterX)
                        throw new InvalidOperationException($"{mode} 浮窗实际位置方向错误：anchor={anchorScreen}, popover={popoverFrame}");
                    if (!popover.IsAnchoredToControlBar)
                        throw new InvalidOperationException("重开后旧关闭通知清空了控制栏锚点标记");
                    if (popover.EntryViews.Count != 2 || window.Main.RatingSources.Items.Count != 2)
                        throw new InvalidOperationException($"来源浮窗条目数错误：{popover.EntryViews.Count}");
                    if (popover.DividerViews.Count != popover.EntryViews.Count - 1)
                        throw new InvalidOperationException($"来源分割线数量错误：{popover.DividerViews.Count}");
                    for (int index = 0; index < popover.DividerViews.Count; index++)
                    {
                        var divider = popover.DividerViews[index];
                        var above = popover.EntryViews[index];
                        var below = popover.EntryViews[index + 1];
                        if (divider.Frame.Height > 1.01 || divider.Frame.Width < above.Frame.Width - .01
                            || divider.Frame.Y <= above.Frame.Y + above.Frame.Height
                            || divider.Frame.Y + divider.Frame.Height >= below.Frame.Y)
                            throw new InvalidOperationException($"来源分割线没有落在两个条目之间：{divider.Frame}");
                        if (divider.BoxType != NSBoxType.NSBoxSeparator)
                            throw new InvalidOperationException("来源分割线不是标准分隔控件");
                    }
                    var frames = popover.EntryViews.Select(entry => entry.Frame).ToArray();
                    if (reopenedFrames == null) reopenedFrames = frames;
                    for (int index = 0; index < popover.EntryViews.Count; index++)
                    {
                        var sourceEntry = popover.EntryViews[index];
                        if (index > 0)
                        {
                            var previous = popover.EntryViews[index - 1];
                            if (Math.Abs((double)sourceEntry.Frame.X - (double)previous.Frame.X) > .01
                                || (double)sourceEntry.Frame.Y <= (double)previous.Frame.Y)
                                throw new InvalidOperationException("来源条目没有按相同宽度纵向排列");
                        }
                        if (sourceEntry.Frame.X < 0 || sourceEntry.Frame.Y < 0
                            || (double)(sourceEntry.Frame.X + sourceEntry.Frame.Width) > (double)popover.Content.Bounds.Width + .01
                            || (double)(sourceEntry.Frame.Y + sourceEntry.Frame.Height) > (double)popover.Content.Bounds.Height + .01)
                            throw new InvalidOperationException($"重开后来源条目越出浮窗：{sourceEntry.Frame} / {popover.Content.Bounds}");
                        if (reopenedFrames[index] != sourceEntry.Frame)
                            throw new InvalidOperationException($"连续重开改变了条目布局：{reopenedFrames[index]} → {sourceEntry.Frame}");
                        if (sourceEntry.Name.StringValue != sources[index].Name
                            || sourceEntry.Kind.StringValue != sources[index].Kind
                            || sourceEntry.Status.StringValue != sources[index].Status)
                            throw new InvalidOperationException($"来源条目文字错误：{sourceEntry.Name.StringValue}/{sourceEntry.Kind.StringValue}/{sourceEntry.Status.StringValue}");
                        if (sourceEntry.TwoLines)
                            throw new InvalidOperationException("短文件名来源误用了双行信息布局");
                        double nameMid = MidY(sourceEntry.Name.Frame);
                        double badgeMid = MidY(sourceEntry.Badge.Frame);
                        double statusMid = MidY(sourceEntry.Status.Frame);
                        double kindMid = (double)sourceEntry.Badge.Frame.Y + MidY(sourceEntry.Kind.Frame);
                        if (Math.Abs(nameMid - statusMid) > .5 || Math.Abs(badgeMid - statusMid) > .5
                            || Math.Abs(kindMid - badgeMid) > .5
                            || sourceEntry.Name.Frame.X >= sourceEntry.Badge.Frame.X
                            || sourceEntry.Badge.Frame.X >= sourceEntry.Status.Frame.X)
                            throw new InvalidOperationException($"来源首行元素没有按同一中线垂直对齐：name={sourceEntry.Name.Frame}/{nameMid} badge={sourceEntry.Badge.Frame}/{badgeMid} status={sourceEntry.Status.Frame}/{statusMid} kind={sourceEntry.Kind.Frame}/{kindMid}");
                        if (sourceEntry.Badge.BoxType != NSBoxType.NSBoxCustom || sourceEntry.Badge.FillColor is null
                            || sourceEntry.Kind.Frame.Width >= sourceEntry.Badge.Frame.Width - .01)
                            throw new InvalidOperationException("来源标签缺少包住文字的标签式背景");
                        var stars = sourceEntry.Stars.ToArray();
                        if (stars.Length != 6 || !stars.Select(button => button.ToolTip).SequenceEqual(starTips)
                            || stars.Any(button => (double)button.Frame.Y <= (double)sourceEntry.Name.Frame.Y))
                            throw new InvalidOperationException("来源第二行缺少完整的 0–5 星级控件");
                        var barStars = window.ControlBar.Ratings;
                        if (barStars.Count != 6)
                            throw new InvalidOperationException($"控制栏评分组按钮数错误：{barStars.Count}");
                        double barStep = Math.Abs(mode == LayoutMode.Row
                            ? barStars[1].Frame.X - barStars[0].Frame.X
                            : barStars[1].Frame.Y - barStars[0].Frame.Y);
                        double entryStep = stars[1].Frame.X - stars[0].Frame.X;
                        // 来源浮窗取 RatingSourcesLayout 的星槽尺寸；控制栏评分组取 RATING-07 的槽位步长。
                        if (Math.Abs(entryStep - (RatingSourcesLayout.SlotSize + RatingSourcesLayout.SlotSpacing)) > .01
                            || Math.Abs((double)stars[0].Frame.Width - RatingSourcesLayout.SlotSize) > .01)
                            throw new InvalidOperationException($"来源星排未按共享 RatingSourcesLayout 落槽：{entryStep}/{stars[0].Frame.Width}");
                        double barSlotMain = mode == LayoutMode.Row
                            ? (double)barStars[0].Frame.Width : (double)barStars[0].Frame.Height;
                        if (Math.Abs(barStep - RatingControlGeometry.Slot) > .01
                            || Math.Abs(barSlotMain - RatingControlGeometry.Slot) > .01)
                            throw new InvalidOperationException($"控制栏评分槽位未按 RATING-07 落槽：{barStep}/{barSlotMain}");
                        double starSpan = stars[^1].Frame.Right - stars[0].Frame.X;
                        double contentInset = sourceEntry.Name.Frame.X;
                        if (Math.Abs(starSpan - (sourceEntry.Frame.Width - contentInset * 2)) > .01)
                            throw new InvalidOperationException("浮窗宽度不是由星级控件整体宽度决定");
                        if (Math.Abs((double)popover.Content.Bounds.Width
                            - (sourceEntry.Frame.Width + DesignTokens.PopupPadding * 2)) > .01)
                            throw new InvalidOperationException("浮窗内容宽不等于条目宽加内边距");
                        if (attempt == 0 && mode == LayoutMode.Row && index == 0)
                        {
                            var hoverStar = stars[1];
                            if (hoverStar is not MacControlBar.ToolbarButton native || !native.Bordered
                                || !native.ShowsBorderOnlyWhileMouseInside || native.BezelStyle != NSBezelStyle.Rounded
                                || native.BorderShape != NSControlBorderShape.Circle)
                                throw new InvalidOperationException("来源星按钮未使用 AppKit 原生悬停外观");
                            observations.Add("RATING-04: source star buttons use AppKit hover / pressed appearance");
                        }
                    }
                    if (attempt == 0 && mode == LayoutMode.Row)
                    {
                        NativeSnapshots.SaveView(popover.Content, System.IO.Path.Combine(output, "rating-sources-popover.png"));
                        NativeSnapshots.SaveView(window.ControlBar, System.IO.Path.Combine(output, "toolbar-rating-conflict.png"));
                    }
                    if (attempt == 1)
                    {
                        var popoverWindow = popover.Content.Window ?? throw new InvalidOperationException("来源浮窗没有原生窗口");
                        using var move = NSEvent.MouseEvent(NSEventType.MouseMoved, new CGPoint(20, 20), 0,
                            NSProcessInfo.ProcessInfo.SystemUptime, popoverWindow.WindowNumber, null!, 1, 1, 0)
                            ?? throw new InvalidOperationException("浮窗指针移动事件创建失败");
                        NSApplication.SharedApplication.PostEvent(move, false);
                        await Task.Delay(100);
                        if (!popover.IsOpen) throw new InvalidOperationException("指针移入后来源浮窗自动关闭");
                    }
                    popover.Close();
                    await WaitAsync(() => !popover.IsOpen, $"来源浮窗关闭 {mode}/{attempt}");
                }
            }
            if (window.Main.CurrentFile?.File.StorageId != currentBefore?.File.StorageId)
                throw new InvalidOperationException("控制栏冲突入口切换了当前主图");

            settings.LayoutMode = LayoutMode.Row;
            await Task.Delay(200);
            long footprintBefore = AppleMemoryFootprint.GetPhysFootprintBytes();
            for (int attempt = 0; attempt < 32; attempt++)
            {
                clear = window.ControlBar.Ratings[0];
                clear.PerformClick(clear);
                await WaitAsync(() => popover.IsOpen, $"浮窗复用压力展开 {attempt}");
                popover.Close();
                clear = window.ControlBar.Ratings[0];
                clear.PerformClick(clear);
                await WaitAsync(() => popover.IsOpen && window.Main.RatingSources.IsOpen, $"浮窗快速重开 {attempt}");
                await Task.Delay(30);
                if (!popover.IsOpen || !window.Main.RatingSources.IsOpen
                    || !ReferenceEquals(previousContent, popover.Content)
                    || previousPopover != popover.PopoverHandle
                    || previousController != popover.ControllerHandle
                    || popover.PresentationCount != 1
                    || popover.Content.Frame != initialContentFrame.GetValueOrDefault())
                {
                    throw new InvalidOperationException($"迟后关闭通知破坏了第 {attempt} 次快速重开、产生了新原生实例或累计了内容偏移");
                }
                popover.Close();
                await WaitAsync(() => !popover.IsOpen, $"浮窗复用压力关闭 {attempt}");
            }
            long footprintAfter = AppleMemoryFootprint.GetPhysFootprintBytes();
            observations.Add($"RATING-04: 32 rapid close/show cycles reuse one native presentation; footprint {footprintBefore} -> {footprintAfter} bytes");
            clear = window.ControlBar.Ratings[0];
            clear.PerformClick(clear);
            await WaitAsync(() => popover.IsOpen, "写入前来源浮窗展开");
            var targetStar = popover.EntryViews[0].Stars.Single(button => button.ToolTip == "3星");
            targetStar.PerformClick(targetStar);
            await WaitAsync(() => window.Main.RatingSources.Items.Count == 2
                && window.Main.RatingSources.Items.All(item => item.State.Value == 3), "浮窗来源统一写回 3 星");
            await WaitAsync(() => !popover.IsOpen, "成功且冲突解除后来源浮窗关闭");
            var embedded = await ExifLoader.LoadExifDataAsync(new LocalFileRef(photoPath));
            var written = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(sidecarPath));
            if (embedded?.Rating != 3 || written?.State != XmpRatingState.Rated || written.Value != 3)
                throw new InvalidOperationException($"浮窗评分没有同时写入内嵌与 sidecar：{embedded?.Rating}/{written?.State}/{written?.Value}");
            if (failures != 0 || window.Main.LastRatingWriteError != null)
                throw new InvalidOperationException($"成功写回被误报为失败：{failures} / {window.Main.LastRatingWriteError}");
            if (window.StatusToast.IsVisible)
                throw new InvalidOperationException($"成功写回弹出了失败提示：{window.StatusToast.Text}");
            if (conflict.HasRatingConflict)
                throw new InvalidOperationException("统一下发成功后仍保持冲突状态");
            await WaitAsync(() => window.ControlBar.Ratings[0].Image?.Template == false, "成功后恢复层级着色清零叉");
            RequireColor(window.ControlBar.Ratings[0].ContentTintColor, MacDesignColors.Argb(DesignTokens.ColorStarClear), "成功后清零叉颜色");
            observations.Add("RATING-04: conflict slot is unchanged; source rows share one vertical centre line with separators between entries; vertical source entries survive repeated reopening and pointer movement; bottom control opens upward, right control opens left, and any entry writes the whole group");

            // 卡片入口：非当前卡片的 0 号槽位只打开浮窗，不切主图、不写值。
            window.Main.CurrentFile = clean;
            await Task.Delay(200);
            if (window.ControlBar.Ratings[0].Image?.Template != false)
                throw new InvalidOperationException("无冲突时清零叉未使用原生层级着色");
            // 重新制造第二张卡片的冲突（写回成功后已收敛，这里用内存真值构造两份不同事实的展示态）。
            var conflictCard = await WaitForCardAsync(window, conflict);
            if (!ReferenceEquals(conflictCard.ClearSlot.Image, MacSymbols.Get(MacSymbols.RatingClear)))
                throw new InvalidOperationException("无冲突的胶片栏卡片仍显示警示三角");
            conflict.ApplyRatingSources([
                new RatingSourceState(XmpRatingSource.Embedded, conflict.File, new XmpRatingSnapshot(XmpRatingState.Rated, 2, XmpRatingSource.Embedded)),
                new RatingSourceState(XmpRatingSource.Sidecar, new LocalFileRef(sidecarPath), new XmpRatingSnapshot(XmpRatingState.Rated, 4, XmpRatingSource.Sidecar)),
            ]);
            await WaitAsync(() => ReferenceEquals(conflictCard.ClearSlot.Image, MacSymbols.Get(MacSymbols.RatingConflict)), "胶片栏冲突三角");
            RequireColor(conflictCard.ClearSlot.ContentTintColor, MacDesignColors.Argb(DesignTokens.ColorStarConflict), "胶片栏冲突三角");
            var valuesBefore = conflict.RatingSources.Select(source => source.Value).ToArray();
            NativeSnapshots.SaveView(conflictCard.View, System.IO.Path.Combine(output, "filmstrip-rating-conflict.png"));
            NSView? cardPreviousContent = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                conflictCard = await WaitForCardAsync(window, conflict);
                var anchorScreen = window.Window.ConvertRectToScreen(conflictCard.ClearSlot.ConvertRectToView(conflictCard.ClearSlot.Bounds, null));
                conflictCard.ClearSlot.PerformClick(conflictCard.ClearSlot);
                await WaitAsync(() => popover.IsOpen && ReferenceEquals(window.Main.RatingSources.Target, conflict), "卡片冲突入口");
                if (cardPreviousContent != null && (!ReferenceEquals(cardPreviousContent, popover.Content)
                    || previousPopover != popover.PopoverHandle || previousController != popover.ControllerHandle))
                    throw new InvalidOperationException("卡片重开没有复用同一套原生浮窗实例");
                cardPreviousContent = popover.Content;
                // 横排卡片入口默认向下；底部卡片在屏幕下方放不下时向上（RATING-04）。
                var expectedEdge = ExpectedCardEdge(window.Window, anchorScreen, (double)popover.Content.Frame.Height);
                if (popover.LastPreferredEdge != expectedEdge)
                    throw new InvalidOperationException($"横排卡片浮窗展开方向错误：{popover.LastPreferredEdge}，预期 {expectedEdge}");
                var popoverFrame = (popover.Content.Window ?? throw new InvalidOperationException("卡片来源浮窗没有原生窗口")).Frame;
                bool opensUp = expectedEdge == NSRectEdge.MinYEdge;
                bool above = (double)(popoverFrame.Y + popoverFrame.Height / 2) > (double)(anchorScreen.Y + anchorScreen.Height / 2);
                if (above != opensUp)
                    throw new InvalidOperationException($"卡片浮窗实际位置与展开方向不符：edge={expectedEdge}, anchor={anchorScreen}, popover={popoverFrame}");
                var stableFrames = popover.EntryViews.Select(entry => entry.Frame).ToArray();
                await Task.Delay(1300);
                if (!popover.IsOpen || !window.Main.RatingSources.IsOpen || !popover.OwnsWindow(window.Window))
                    throw new InvalidOperationException($"卡片浮窗停留一秒后自动关闭或丢失稳定宿主：{attempt}");
                if (!stableFrames.SequenceEqual(popover.EntryViews.Select(entry => entry.Frame)))
                    throw new InvalidOperationException($"卡片浮窗停留后内容错位：{attempt}");
                if (attempt == 0)
                    NativeSnapshots.SaveView(popover.Content, System.IO.Path.Combine(output, "rating-sources-popover-card.png"));
                if (!ReferenceEquals(window.Main.CurrentFile, clean))
                    throw new InvalidOperationException("卡片冲突入口切换了当前主图");
                if (!conflict.RatingSources.Select(source => source.Value).SequenceEqual(valuesBefore))
                    throw new InvalidOperationException("冲突三角本身写入了评分");
                popover.Close();
                await WaitAsync(() => !window.Main.RatingSources.IsOpen, "关闭浮窗同步共享状态");
            }
            observations.Add("RATING-04: a non-current filmstrip card opens downward when the screen has room below (upward when the entry sits at the bottom) without selecting or writing; three reopen cycles each remain stable for 1.3s with the same native presentation and no stale anchor bounds access");
        }
        finally
        {
            window.Main.RatingWriteFailed -= OnFailed;
            settings.ShowRating = entryShowRating;
            window.Main.IsThumbnailViewVisible = entryThumbnailVisible;
            try { await window.Main.FolderVM.OpenImageAsync(new LocalFileRef(entryPath)); }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 评分冲突回归收尾还原失败：" + exception.Message); }
            await Task.Delay(150);
        }
    }

    /// <summary>
    /// RATING-04：用自有副本核对来源浮窗与共享来源状态的实时联动——非当前卡片在外部整批刷新
    /// （含同名组替换）后条目立即更新；写入失败或写入成功但冲突仍未解除时保留并按磁盘真值刷新；
    /// Esc 与切图关闭；首卡默认向下、底部卡片向上；锚点随栏位隐藏、列表重载、布局变化或滚动失效时关闭。
    /// </summary>
    private static async Task VerifyRatingSourcesLiveAsync(MacMainWindow window, string output, List<string> observations)
    {
        var settings = window.Main.Settings;
        var filter = window.Main.FileVM.FilterBar;
        var popover = window.RatingSourcesPopover;
        var entry = window.Main.CurrentFile ?? throw new InvalidOperationException("来源实时回归缺少进入时的当前照片");
        string entryPath = entry.File.RequireLocalPath();
        var entryId = entry.File.StorageId;
        string entryFilter = filter.SelectedRatingFilter;
        var entrySort = filter.SortOrder;
        var entryLayout = settings.LayoutMode;
        bool entryThumbnailVisible = window.Main.IsThumbnailViewVisible;
        bool entryShowRating = settings.ShowRating;
        var entryFrame = window.Window.Frame;
        var pngFormat = settings.FileFormats.FirstOrDefault(item => item.Id == "png");
        bool entryPngEnabled = pngFormat?.IsEnabled ?? true;
        string root = System.IO.Path.GetFullPath("artifacts/acceptance/native-p2-acceptance/rating-sources-live-fixtures");
        string livePath = System.IO.Path.Combine(root, "live.jpg");
        string otherPath = System.IO.Path.Combine(root, "other.jpg");
        string failPath = System.IO.Path.Combine(root, "fail.jpg");
        string failPngPath = System.IO.Path.Combine(root, "fail.png");
        string liveSidecar = System.IO.Path.Combine(root, "live.xmp");
        string failSidecar = System.IO.Path.Combine(root, "fail.xmp");
        int failures = 0;
        void OnFailed(ImageFile failed, int rating) => failures++;
        try
        {
            settings.ShowRating = true;
            if (pngFormat != null) pngFormat.IsEnabled = true;
            window.Main.IsThumbnailViewVisible = true;
            settings.LayoutMode = LayoutMode.Row;
            filter.SelectedRatingFilter = "All";
            Directory.CreateDirectory(root);
            File.Copy(FixturePaths.Resolve("toolbar", "toolbar-01.jpg"), livePath, true);
            File.Copy(FixturePaths.Resolve("toolbar", "toolbar-02.jpg"), otherPath, true);
            File.Copy(FixturePaths.Resolve("toolbar", "toolbar-01.jpg"), failPath, true);
            File.Delete(liveSidecar);
            File.Delete(failSidecar);
            File.Delete(failPngPath);
            window.Main.RatingWriteFailed += OnFailed;
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            await WaitAsync(() => window.Main.CurrentFile != null && window.Main.FolderVM.AllFiles.Count == 3, "来源实时夹具载入");
            var live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            var other = window.Main.FolderVM.AllFiles.Single(file => file.Name == "other.jpg");
            var fail = window.Main.FolderVM.AllFiles.Single(file => file.Name == "fail.jpg");
            await window.Main.SetRatingAsync(live, 2);
            await window.Main.SetRatingAsync(fail, 3);
            await WaitAsync(() => live.Rating == 2 && fail.Rating == 3, "来源实时夹具初始内嵌评级");
            // 真实 sidecar 与不可写的 PNG 成员：前者形成冲突，后者让整组在预检时失败。
            await File.WriteAllTextAsync(liveSidecar, SidecarPacket(1));
            await File.WriteAllTextAsync(failSidecar, SidecarPacket(1));
            using (var bitmap = new SKBitmap(16, 16))
            using (var image = SKImage.FromBitmap(bitmap))
            using (var data = image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("PNG 夹具生成失败"))
                await File.WriteAllBytesAsync(failPngPath, data.ToArray());
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            await WaitAsync(() => window.Main.FolderVM.AllFiles.Count == 4, "来源实时夹具补齐 PNG 成员");
            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            other = window.Main.FolderVM.AllFiles.Single(file => file.Name == "other.jpg");
            fail = window.Main.FolderVM.AllFiles.Single(file => file.Name == "fail.jpg");
            if (!live.HasRatingConflict || !fail.HasRatingConflict)
                throw new InvalidOperationException($"来源实时夹具没有形成冲突：live={live.HasRatingConflict}, fail={fail.HasRatingConflict}");

            // 1) 非当前卡片的浮窗：外部整批刷新 + 组替换后条目实时跟随，不依赖再次 Show 或写评分。
            window.Main.CurrentFile = other;
            await Task.Delay(150);
            var liveGroupBefore = live.Group ?? throw new InvalidOperationException("live.jpg 未参与同名分组");
            var liveCard = await WaitForCardAsync(window, live);
            liveCard.ClearSlot.PerformClick(liveCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen && ReferenceEquals(window.Main.RatingSources.Target, live), "非当前卡片打开来源浮窗");
            await File.WriteAllTextAsync(liveSidecar, SidecarPacket(4));
            await window.Main.FolderVM.OpenFolderAsync(new LocalFolderRef(root));
            await WaitAsync(() => window.Main.RatingSources.Items.Any(item =>
                item.State.Source == XmpRatingSource.Sidecar && item.State.Value == 4), "外部整批刷新后来源条目实时跟随");
            if (!popover.IsOpen || !ReferenceEquals(window.Main.RatingSources.Target, live))
                throw new InvalidOperationException("外部整批刷新误关了来源浮窗或切换了目标");
            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            if (ReferenceEquals(liveGroupBefore, live.Group))
                throw new InvalidOperationException("目录重开没有替换同名组，实时订阅未被验证");
            await File.WriteAllTextAsync(liveSidecar, SidecarPacket(5));
            await live.RefreshMetadataAsync();
            await WaitAsync(() => window.Main.RatingSources.Items.Any(item =>
                item.State.Source == XmpRatingSource.Sidecar && item.State.Value == 5), "组替换后仍订阅目标来源");
            if (!popover.EntryViews.Select(entryView => entryView.Status.StringValue)
                .SequenceEqual(window.Main.RatingSources.Items.Select(item => item.Status)))
                throw new InvalidOperationException("来源条目没有随共享 Items 一起刷新");
            observations.Add("RATING-04: a non-current source popover follows an external full refresh and a replaced photo group without another Show/SetRating");

            // 2) 写入失败：按磁盘真值刷新后保留，并给出 STATE-03。
            popover.Close();
            await WaitAsync(() => !window.Main.RatingSources.IsOpen, "失败用例前收起来源浮窗");
            fail = window.Main.FolderVM.AllFiles.Single(file => file.Name == "fail.jpg");
            var failGroup = fail.Group ?? throw new InvalidOperationException("fail.jpg 未参与同名分组");
            if (!fail.HasRatingConflict || failGroup.Files.Count != 2)
                throw new InvalidOperationException($"失败夹具组不完整：files={failGroup.Files.Count}, conflict={fail.HasRatingConflict}");
            var failCard = await WaitForCardAsync(window, fail);
            failCard.ClearSlot.PerformClick(failCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen && ReferenceEquals(window.Main.RatingSources.Target, fail), "失败用例打开来源浮窗");
            var failItemsBefore = window.Main.RatingSources.Items
                .Select(item => (item.Name, item.Status, item.State.State)).ToArray();
            if (failItemsBefore.Single(item => item.Name == "fail.jpg").Status != "3星"
                || failItemsBefore.Single(item => item.Name == "fail.png").Status != "未设置"
                || failItemsBefore.Single(item => item.Name == "fail.xmp").Status != "1星")
                throw new InvalidOperationException($"来源状态没有区分已评分与未设置：{string.Join(";", failItemsBefore)}");
            int failuresBefore = failures;
            var failStar = popover.EntryViews[0].Stars.Single(button => button.ToolTip == "4星");
            failStar.PerformClick(failStar);
            await WaitAsync(() => failures > failuresBefore, "只读 PNG 成员让整组写回失败");
            await Task.Delay(200);
            if (!popover.IsOpen || !ReferenceEquals(window.Main.RatingSources.Target, fail))
                throw new InvalidOperationException("写入失败后来源浮窗被关闭");
            if (!window.StatusToast.IsVisible)
                throw new InvalidOperationException("写入失败没有 STATE-03 提示条");
            var failItemsAfter = window.Main.RatingSources.Items
                .Select(item => (item.Name, item.Status, item.State.State)).ToArray();
            if (!failItemsAfter.SequenceEqual(failItemsBefore))
                throw new InvalidOperationException($"写入失败后的来源刷新改写了磁盘真值：{string.Join(";", failItemsAfter)}");
            if (window.Main.FolderVM.AllFiles.Single(file => file.Name == "fail.jpg").Rating != 3)
                throw new InvalidOperationException("预检失败的整组写回仍改写了内嵌来源");
            var failedSidecar = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(failSidecar));
            if (failedSidecar.State != XmpRatingState.Rated || failedSidecar.Value != 1)
                throw new InvalidOperationException($"整组写回失败后 sidecar 被改写：{failedSidecar.State}/{failedSidecar.Value}");
            if (popover.EntryViews.Count != failItemsAfter.Length)
                throw new InvalidOperationException($"失败后来源条目数与 Items 不一致：{popover.EntryViews.Count}/{failItemsAfter.Length}");
            // 组内伴侣文件的来源变化同样实时进入浮窗：订阅的是组成员，不只是目标文件。
            var failCompanion = window.Main.FolderVM.AllFiles.Single(file => file.Name == "fail.png");
            failCompanion.ApplyRatingSources([
                new RatingSourceState(
                    XmpRatingSource.Embedded,
                    failCompanion.File,
                    new XmpRatingSnapshot(XmpRatingState.Rated, 5, XmpRatingSource.Embedded))]);
            await WaitAsync(() => window.Main.RatingSources.Items.Any(item =>
                item.Name == "fail.png" && item.Status == "5星"), "组内伴侣来源变化实时更新");
            observations.Add("RATING-04: a failed whole-group write keeps the popover open with refreshed disk truth and a STATE-03 notice");

            // 3) 写入成功但刷新后冲突仍未解除：保留浮窗并显示刷新后的来源。
            popover.Close();
            await WaitAsync(() => !window.Main.RatingSources.IsOpen, "成功冲突用例前收起来源浮窗");
            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            window.Main.CurrentFile = other;
            await Task.Delay(150);
            var successCard = await WaitForCardAsync(window, live);
            successCard.ClearSlot.PerformClick(successCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen && ReferenceEquals(window.Main.RatingSources.Target, live), "成功冲突用例打开来源浮窗");
            int successFailures = failures;
            var successTarget = live;
            // 外部来源在写回刷新时出现：用共享 ApplyRatingSources 注入第三个来源，写入因此成功但组仍有冲突。
            void InjectLateSource(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName != nameof(ImageFile.RatingSources)) return;
                if (successTarget.RatingSources.Any(source => source.File.Name == "external.xmp")) return;
                var sources = successTarget.RatingSources.ToList();
                sources.Add(new RatingSourceState(
                    XmpRatingSource.Sidecar,
                    new LocalFileRef(System.IO.Path.Combine(root, "external.xmp")),
                    new XmpRatingSnapshot(XmpRatingState.Rated, 5, XmpRatingSource.Sidecar)));
                successTarget.ApplyRatingSources(sources);
            }
            successTarget.PropertyChanged += InjectLateSource;
            try
            {
                var successStar = popover.EntryViews[0].Stars.Single(button => button.ToolTip == "3星");
                successStar.PerformClick(successStar);
                await WaitAsync(() => window.Main.RatingSources.Items.Any(item =>
                    item.Name == "external.xmp" && item.Status == "5星"), "写入成功但刷新后冲突仍在");
                await Task.Delay(200);
                if (!popover.IsOpen || !ReferenceEquals(window.Main.RatingSources.Target, successTarget))
                    throw new InvalidOperationException("写入成功但冲突仍未解除时关闭了来源浮窗");
                if (failures != successFailures || window.Main.LastRatingWriteError != null)
                    throw new InvalidOperationException("成功写入被误报为失败");
                var liveExif = await ExifLoader.LoadExifDataAsync(new LocalFileRef(livePath));
                if (liveExif?.Rating != 3)
                    throw new InvalidOperationException($"成功路径没有写回内嵌来源：{liveExif?.Rating}");
                var liveSidecarState = await RatingSourceReader.ReadSidecarAsync(new LocalFileRef(liveSidecar));
                if (liveSidecarState.State != XmpRatingState.Rated || liveSidecarState.Value != 3)
                    throw new InvalidOperationException($"成功路径没有写回 sidecar：{liveSidecarState.State}/{liveSidecarState.Value}");
                if (!popover.EntryViews.Select(entryView => entryView.Status.StringValue)
                    .SequenceEqual(window.Main.RatingSources.Items.Select(item => item.Status)))
                    throw new InvalidOperationException("写入成功后浮窗条目没有显示刷新后的来源状态");
            }
            finally
            {
                successTarget.PropertyChanged -= InjectLateSource;
            }
            observations.Add("RATING-04: a successful write keeps the popover open while the refreshed group still reports a conflict, showing the refreshed sources");

            // 4) Esc 先关浮窗；切图关闭。
            popover.Close();
            await WaitAsync(() => !window.Main.RatingSources.IsOpen, "Esc 用例前收起来源浮窗");
            window.Window.MakeKeyAndOrderFront(null);
            window.Window.MakeFirstResponder(window.Photo);
            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            var escCard = await WaitForCardAsync(window, live);
            escCard.ClearSlot.PerformClick(escCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "Esc 用例打开来源浮窗");
            await Task.Delay(150);
            if (!popover.IsOpen) throw new InvalidOperationException("Esc 用例浮窗在按键前已关闭");
            var popoverWindow = popover.Content.Window ?? throw new InvalidOperationException("来源浮窗没有原生窗口");
            PostKey(NSEventType.KeyDown, popoverWindow.WindowNumber, 53);
            try
            {
                await WaitAsync(() => !popover.IsOpen && !window.Main.RatingSources.IsOpen, "Esc 关闭来源浮窗", 2);
            }
            catch (TimeoutException)
            {
                PostKey(NSEventType.KeyDown, window.Window.WindowNumber, 53);
                await WaitAsync(() => !popover.IsOpen && !window.Main.RatingSources.IsOpen, "主窗口 Esc 关闭来源浮窗", 2);
            }
            var switchCard = await WaitForCardAsync(window, live);
            switchCard.ClearSlot.PerformClick(switchCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "切图用例打开来源浮窗");
            window.Main.CurrentFile = window.Main.FolderVM.AllFiles.First(file => !ReferenceEquals(file, window.Main.CurrentFile));
            await WaitAsync(() => !popover.IsOpen && !window.Main.RatingSources.IsOpen, "切图关闭来源浮窗");
            window.Main.CurrentFile = other;
            await Task.Delay(150);
            observations.Add("RATING-04: Esc closes the source popover first and switching photos closes it as well");

            // 5) 首卡默认向下；窗口贴屏幕底部时底部卡片向上。
            // 用单来源目标保持浮窗较低，任何支持窗口最小尺寸的屏幕都能核对两侧空间。
            var screen = window.Window.Screen ?? NSScreen.MainScreen ?? throw new InvalidOperationException("没有可用屏幕");
            var visible = screen.VisibleFrame;
            double width = Math.Min(900, (double)visible.Width - 80);
            double height = Math.Min(480, (double)visible.Height - 80);
            if (height < 480 || width < 560)
                throw new InvalidOperationException($"屏幕可用区域不足以验证卡片展开方向：{visible}");
            settings.LayoutMode = LayoutMode.Row;
            window.Window.SetFrame(new CGRect(
                (double)visible.X + 40,
                (double)visible.Y + (double)visible.Height - height - 20,
                width,
                height), true);
            await Task.Delay(350);
            other = window.Main.FolderVM.AllFiles.Single(file => file.Name == "other.jpg");
            var topCard = await WaitForCardAsync(window, other);
            var topAnchor = window.Window.ConvertRectToScreen(topCard.ClearSlot.ConvertRectToView(topCard.ClearSlot.Bounds, null));
            window.ShowRatingSources(other, topCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "顶部卡片打开来源浮窗");
            double contentHeight = (double)popover.Content.Frame.Height;
            double below = (double)(topAnchor.Y - visible.Y);
            if (below < contentHeight + 12)
                throw new InvalidOperationException($"顶部窗口下方仍无展开空间，无法核对默认向下：{below}");
            if (popover.LastPreferredEdge != NSRectEdge.MaxYEdge)
                throw new InvalidOperationException($"首卡没有默认向下：{popover.LastPreferredEdge}");
            var topFrame = (popover.Content.Window ?? throw new InvalidOperationException("来源浮窗没有原生窗口")).Frame;
            if ((double)(topFrame.Y + topFrame.Height / 2) >= (double)(topAnchor.Y + topAnchor.Height / 2))
                throw new InvalidOperationException($"首卡浮窗实际不在入口下方：anchor={topAnchor}, popover={topFrame}");
            popover.Close();
            await WaitAsync(() => !popover.IsOpen, "收起首卡浮窗");

            settings.LayoutMode = LayoutMode.Col;
            window.Window.SetFrame(new CGRect((double)visible.X + 40, (double)visible.Y, width, height), true);
            await Task.Delay(350);
            other = window.Main.FolderVM.AllFiles.Single(file => file.Name == "other.jpg");
            window.Main.CurrentFile = other;
            window.Main.FileVM.ThumbnailList.ScrollToCurrent();
            await Task.Delay(500);
            var bottomCard = await WaitForCardAsync(window, other);
            var bottomAnchor = window.Window.ConvertRectToScreen(bottomCard.ClearSlot.ConvertRectToView(bottomCard.ClearSlot.Bounds, null));
            window.ShowRatingSources(other, bottomCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "底部卡片打开来源浮窗");
            contentHeight = (double)popover.Content.Frame.Height;
            below = (double)(bottomAnchor.Y - visible.Y);
            if (below >= contentHeight + 12)
                throw new InvalidOperationException($"底部窗口仍有展开空间，无法核对向上：{below}");
            if (popover.LastPreferredEdge != NSRectEdge.MinYEdge)
                throw new InvalidOperationException($"底部卡片没有向上展开：{popover.LastPreferredEdge}");
            var bottomFrame = (popover.Content.Window ?? throw new InvalidOperationException("来源浮窗没有原生窗口")).Frame;
            if ((double)(bottomFrame.Y + bottomFrame.Height / 2) <= (double)(bottomAnchor.Y + bottomAnchor.Height / 2))
                throw new InvalidOperationException($"底部卡片浮窗实际不在入口上方：anchor={bottomAnchor}, popover={bottomFrame}");
            NativeSnapshots.SaveView(popover.Content, System.IO.Path.Combine(output, "rating-sources-popover-upward.png"));
            popover.Close();
            await WaitAsync(() => !popover.IsOpen, "收起底部卡片浮窗");
            observations.Add("RATING-04: the first card opens downward with room below, and a card at the bottom of the screen opens upward using the same content size");

            // 6) 锚点失效：隐藏栏位、列表重载、布局变化、滚动移走卡片都关闭浮窗。
            window.Window.SetFrame(entryFrame, true);
            settings.LayoutMode = LayoutMode.Row;
            await Task.Delay(350);
            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            var hiddenCard = await WaitForCardAsync(window, live);
            hiddenCard.ClearSlot.PerformClick(hiddenCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "隐藏栏位用例打开来源浮窗");
            window.Main.IsThumbnailViewVisible = false;
            await WaitAsync(() => !popover.IsOpen && !window.Main.RatingSources.IsOpen, "隐藏胶片栏关闭来源浮窗");
            window.Main.IsThumbnailViewVisible = true;
            await Task.Delay(500);

            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            var reloadCard = await WaitForCardAsync(window, live);
            reloadCard.ClearSlot.PerformClick(reloadCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "列表重载用例打开来源浮窗");
            filter.SortOrder = filter.SortOrders
                .Select(option => (SortOrder)option.Value)
                .First(order => order != filter.SortOrder);
            await WaitAsync(() => !popover.IsOpen, "列表重载关闭来源浮窗");
            filter.SortOrder = entrySort;
            await Task.Delay(300);

            live = window.Main.FolderVM.AllFiles.Single(file => file.Name == "live.jpg");
            var resizeCard = await WaitForCardAsync(window, live);
            resizeCard.ClearSlot.PerformClick(resizeCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "布局变化用例打开来源浮窗");
            var contentSize = window.Window.ContentView?.Bounds.Size ?? new CGSize(1200, 850);
            window.Window.SetContentSize(new CGSize(
                Math.Max(600, (double)contentSize.Width - 120), Math.Max(500, (double)contentSize.Height - 100)));
            await WaitAsync(() => !popover.IsOpen, "布局变化关闭来源浮窗");
            window.Window.SetFrame(entryFrame, true);
            await Task.Delay(300);

            settings.LayoutMode = LayoutMode.Col;
            window.Window.SetContentSize(new CGSize(560, 480));
            await Task.Delay(350);
            window.Main.CurrentFile = other;
            await Task.Delay(150);
            window.Main.FileVM.ThumbnailList.ScrollToCurrent();
            await Task.Delay(400);
            var current = window.Main.CurrentFile ?? throw new InvalidOperationException("滚动用例缺少当前照片");
            var currentCard = await WaitForCardAsync(window, current);
            window.ShowRatingSources(current, currentCard.ClearSlot);
            await WaitAsync(() => popover.IsOpen, "滚动用例打开来源浮窗");
            await Task.Delay(200);
            if (!popover.IsOpen) throw new InvalidOperationException("滚动用例浮窗在滚动前就已关闭");
            var clip = window.FilmstripScroll.ContentView;
            // 列布局小窗口里胶片栏可纵向滚动；滚到与当前位置不同的偏移即代表锚点卡片移走。
            double targetOffset = (double)clip.Bounds.Y > 40 ? 0 : 120;
            clip.ScrollToPoint(new CGPoint((double)clip.Bounds.X, targetOffset));
            window.FilmstripScroll.ReflectScrolledClipView(clip);
            await WaitAsync(() => !popover.IsOpen && !window.Main.RatingSources.IsOpen, "滚动移走锚点后关闭来源浮窗");
            observations.Add("RATING-04: hiding the filmstrip, reloading the list, resizing the window or scrolling the anchor away closes the source popover instead of leaving it over a moved card");
            observations.Add($"RATING-04: closed popovers keep the same native presentation alive for safe AppKit anchor access (count={popover.PresentationCount}); entries alone are refreshed");
        }
        finally
        {
            window.Main.RatingWriteFailed -= OnFailed;
            try { popover.Close(); }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 来源实时回归收尾关闭浮窗失败：" + exception.Message); }
            settings.ShowRating = entryShowRating;
            if (pngFormat != null) pngFormat.IsEnabled = entryPngEnabled;
            window.Main.IsThumbnailViewVisible = entryThumbnailVisible;
            settings.LayoutMode = entryLayout;
            filter.SelectedRatingFilter = entryFilter;
            filter.SortOrder = entrySort;
            window.Window.SetFrame(entryFrame, true);
            try
            {
                if (window.Main.CurrentFile?.File.StorageId != entryId)
                    await window.Main.FolderVM.OpenImageAsync(new LocalFileRef(entryPath));
            }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 来源实时回归收尾还原失败：" + exception.Message); }
            await Task.Delay(200);
        }
    }

    /// <summary>
    /// 设置影响分流：内存探测周期与诊断属性的属性通知（经真实设置 VM 发出）不得重建控制栏、胶片卡片
    /// 或换掉来源浮窗锚点；同一条通道上的真实设置修改仍必须立刻反映到控制栏、胶片卡片与布局。
    /// </summary>
    private static async Task VerifySettingsImpactAsync(MacMainWindow window, string output, List<string> observations)
    {
        var settings = window.Main.Settings;
        var filter = window.Main.FileVM.FilterBar;
        var popover = window.RatingSourcesPopover;
        var entry = window.Main.CurrentFile;
        string entryPath = entry?.File.RequireLocalPath() ?? string.Empty;
        string? entryId = entry?.File.StorageId.Value;
        bool entryThumbnailVisible = window.Main.IsThumbnailViewVisible;
        bool entryShowRating = settings.ShowRating;
        var entryLayout = settings.LayoutMode;
        string entryFilter = filter.SelectedRatingFilter;
        var entryFrame = window.Window.Frame;
        // 设置仓库保存后可能以新快照重建热键项，每次改写都按命令 id 重取，避免改到已脱离列表的旧项。
        SettingsViewModel.HotkeyItem NextItem() => settings.Hotkeys.Single(hotkey => hotkey.Command == "Next");
        bool entryNextDisplay = NextItem().IsDisplay;
        try
        {
            settings.ShowRating = true;
            NextItem().IsDisplay = true;
            filter.SelectedRatingFilter = "All";
            window.Main.IsThumbnailViewVisible = true;
            await Task.Delay(300);
            var file = window.Main.CurrentFile ?? throw new InvalidOperationException("设置影响回归缺少当前照片");
            int index = window.Main.FileVM.ThumbnailList.FilteredFiles.IndexOf(file);
            if (index < 0) throw new InvalidOperationException("设置影响回归的当前照片不在胶片列表内");
            var card = await WaitForCardAsync(window, file);
            window.ShowRatingSources(file, card.ClearSlot);
            await WaitAsync(() => popover.IsOpen && ReferenceEquals(window.Main.RatingSources.Target, file), "设置影响回归打开来源浮窗");
            var clearButton = window.ControlBar.Ratings.FirstOrDefault()
                ?? throw new InvalidOperationException("设置影响回归缺少评分 0 号按钮");
            var commandButton = window.ControlBar.Commands["Next"];
            var anchor = popover.AnchorRect ?? throw new InvalidOperationException("设置影响回归的来源浮窗没有锚点矩形");
            void RequireUnchanged(string stage)
            {
                if (!ReferenceEquals(window.ControlBar.Ratings.FirstOrDefault(), clearButton))
                    throw new InvalidOperationException($"{stage}重建了控制栏评分按钮（来源浮窗锚点随之换位）");
                if (!ReferenceEquals(window.ControlBar.Commands.GetValueOrDefault("Next"), commandButton))
                    throw new InvalidOperationException($"{stage}重建了控制栏命令按钮");
                var path = NSIndexPath.FromItemSection(index, 0);
                if (!ReferenceEquals(window.Filmstrip.GetItem(path), card))
                    throw new InvalidOperationException($"{stage}重载了胶片卡片");
                if (!popover.IsOpen || !ReferenceEquals(window.Main.RatingSources.Target, file))
                    throw new InvalidOperationException($"{stage}关闭了来源浮窗");
                if (popover.AnchorRect != anchor)
                    throw new InvalidOperationException($"{stage}改写了来源浮窗锚点矩形：{popover.AnchorRect} / {anchor}");
            }
            // 两个真实内存探测周期（≥4.5s）：周期诊断通知不得改变任何结构。
            await Task.Delay(4700);
            RequireUnchanged("两个内存探测周期后");
            string[] diagnostics =
            [
                nameof(SettingsViewModel.BitmapCacheCountInfo),
                nameof(SettingsViewModel.BitmapCacheCountInfoLevel),
                nameof(SettingsViewModel.PerformanceBudgetInfo),
                nameof(SettingsViewModel.PerformanceBudgetInfoLevel),
                "FutureDiagnosticText",
            ];
            foreach (var diagnostic in diagnostics)
            {
                // 走真实设置 VM 的属性通知，由共享影响分流判定为无结构影响。
                settings.RaisePropertyChanged(diagnostic);
                await Task.Delay(150);
                RequireUnchanged($"诊断通知 {diagnostic}");
            }
            observations.Add("settings impact: after two 2 s memory-probe cycles plus four diagnostic and one unknown property notifications on the real settings VM, control-bar buttons, the filmstrip card and the source-popover anchor rect keep their identity");
            NativeSnapshots.SaveMain(window, System.IO.Path.Combine(output, "toolbar-settings-impact.png"));

            popover.Close();
            await WaitAsync(() => !popover.IsOpen && !window.Main.RatingSources.IsOpen, "设置影响回归收起来源浮窗");

            // 真实设置修改仍生效：评分显隐走 Rating 影响，控制栏评分组消失、胶片卡片星级隐藏。
            settings.ShowRating = false;
            await WaitAsync(() => window.ControlBar.Ratings.Count == 0, "隐藏评分组后控制栏移除评分按钮");
            var hiddenCard = await WaitForCardAsync(window, file);
            if (!hiddenCard.ClearSlot.Hidden) throw new InvalidOperationException("隐藏评分组后胶片卡片仍显示星级按钮");
            settings.ShowRating = true;
            await WaitAsync(() => window.ControlBar.Ratings.Count == 6, "恢复评分组");
            var shownCard = await WaitForCardAsync(window, file);
            if (shownCard.ClearSlot.Hidden) throw new InvalidOperationException("恢复评分组后胶片卡片星级按钮仍隐藏");
            observations.Add("settings impact: a real ShowRating change still rebuilds the rating group and reloads filmstrip cards");

            // 仅布局影响不重建按钮：换向后命令按钮与评分按钮身份不变，几何按新方向重排。
            var layoutCommand = window.ControlBar.Commands["Next"];
            var layoutClear = window.ControlBar.Ratings.FirstOrDefault();
            settings.LayoutMode = window.Main.IsRowLayout ? LayoutMode.Col : LayoutMode.Row;
            await Task.Delay(350);
            if (!ReferenceEquals(window.ControlBar.Commands.GetValueOrDefault("Next"), layoutCommand)
                || !ReferenceEquals(window.ControlBar.Ratings.FirstOrDefault(), layoutClear))
                throw new InvalidOperationException("布局设置变化重建了控制栏按钮（应只重排几何）");
            observations.Add("settings impact: a layout-mode change re-arranges the control bar without replacing its buttons");

            // 命令显隐走 Commands 影响：按钮真的移除并恢复。
            NextItem().IsDisplay = false;
            await WaitAsync(() => !window.ControlBar.Commands.ContainsKey("Next"), "隐藏命令后控制栏移除按钮");
            NextItem().IsDisplay = true;
            await WaitAsync(() => window.ControlBar.Commands.ContainsKey("Next"), "恢复命令后控制栏重建按钮");
            observations.Add("settings impact: a real command-visibility change still removes and restores the toolbar button");
        }
        finally
        {
            try { popover.Close(); }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 设置影响回归收尾关闭浮窗失败：" + exception.Message); }
            settings.ShowRating = entryShowRating;
            try { NextItem().IsDisplay = entryNextDisplay; }
            catch (InvalidOperationException) { Console.Error.WriteLine("[NativeToolbar] 设置影响回归收尾未找到 Next 命令项"); }
            filter.SelectedRatingFilter = entryFilter;
            window.Main.IsThumbnailViewVisible = entryThumbnailVisible;
            settings.LayoutMode = entryLayout;
            window.Window.SetFrame(entryFrame, true);
            try
            {
                if (window.Main.CurrentFile?.File.StorageId.Value != entryId)
                    await window.Main.FolderVM.OpenImageAsync(new LocalFileRef(entryPath));
            }
            catch (Exception exception) { Console.Error.WriteLine("[NativeToolbar] 设置影响回归收尾还原失败：" + exception.Message); }
            await Task.Delay(200);
        }
    }

    /// <summary>写一份结构完整的最小 sidecar XMP 包，只含单个 <c>xap:Rating</c>。</summary>
    private static string SidecarPacket(int rating)
        => "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + $"<rdf:Description xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"{rating}\"/></rdf:RDF></x:xmpmeta>";

    /// <summary>
    /// 按屏幕可见区域独立推算卡片入口应有的展开方向：下方放得下就向下，否则上方放得下就向上，
    /// 两侧都不够时保留规范默认向下。与实现同口径但只用屏幕坐标推导，避免测试照抄实现变量。
    /// </summary>
    private static NSRectEdge ExpectedCardEdge(NSWindow window, CGRect anchorScreen, double contentHeight)
    {
        var screen = window.Screen ?? NSScreen.MainScreen;
        if (screen == null) return NSRectEdge.MaxYEdge;
        var visible = screen.VisibleFrame;
        double below = (double)(anchorScreen.Y - visible.Y);
        double above = (double)(visible.Y + visible.Height - (anchorScreen.Y + anchorScreen.Height));
        double required = contentHeight + 12;
        return below < required && above >= required ? NSRectEdge.MinYEdge : NSRectEdge.MaxYEdge;
    }

    /// <summary>把一次真实按键事件投进应用事件队列（本地监视器与产品路径一致）。</summary>
    private static void PostKey(NSEventType type, nint windowNumber, ushort keyCode)
    {
        var key = NSEvent.KeyEvent(type, CGPoint.Empty, 0, NSProcessInfo.ProcessInfo.SystemUptime,
            windowNumber, null!, "\u001b", "\u001b", false, keyCode)
            ?? throw new InvalidOperationException("按键事件创建失败");
        NSApplication.SharedApplication.PostEvent(key, false);
    }

    /// <summary>轮询等待真实状态并设定有限超时，失败不输出虚假的通过报告。</summary>
    private static async Task WaitAsync(Func<bool> condition, string name, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(name);
            await Task.Delay(25);
        }
    }

    /// <summary>等待胶片栏中目标照片的卡片被真实创建并绑定到该业务身份。</summary>
    private static async Task<MacThumbnailItem> WaitForCardAsync(MacMainWindow window, ImageFile file)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            int index = window.Main.FileVM.ThumbnailList.FilteredFiles.IndexOf(file);
            if (index >= 0)
            {
                window.Filmstrip.LayoutSubtreeIfNeeded();
                var path = NSIndexPath.FromItemSection(index, 0);
                if (window.Filmstrip.GetItem(path) is MacThumbnailItem card && ReferenceEquals(card.BoundFile, file)) return card;
            }
            if (DateTime.UtcNow > deadline) throw new TimeoutException("胶片栏卡片未创建");
            await Task.Delay(25);
        }
    }

    /// <summary>递归枚举视图树的全部后代，供查找卡片内部的原生按钮。</summary>
    private static IEnumerable<NSView> Descendants(NSView view)
        => view.Subviews.SelectMany(subview => new[] { subview }.Concat(Descendants(subview)));

    /// <summary>判断照片是否位于本套件自有的可写评分副本目录。</summary>
    private static bool IsOwnedFixtureFile(ImageFile? file)
        => file != null && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file.File.RequireLocalPath())) == "toolbar";
}
