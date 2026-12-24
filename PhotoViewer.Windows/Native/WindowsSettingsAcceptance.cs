using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 设置窗口定向验收:真实窗口、四分类切换、控件绑定、工作副本隔离与关闭回写。
/// 由 <c>--pv-native-settings</c> 触发,只读自建隔离设置,不写用户配置。
/// </summary>
internal static class WindowsSettingsAcceptance
{
    /// <summary>运行设置窗口验收。</summary>
    /// <param name="mainWindow">主窗口(真实打开通道与解码会话)</param>
    /// <param name="main">主视图模型</param>
    /// <param name="presenter">设置窗口展示器</param>
    /// <returns>任务</returns>
    public static async Task RunAsync(
        WindowsMainWindow mainWindow,
        MainViewModel main,
        WindowsNativeSettingsPresenter presenter)
    {
        var checks = new List<string>();
        try
        {
            Directory.CreateDirectory(WindowsMainWindow.SmokeOutputDirectory);
            // 源素材只读:先把色卡复制进隔离目录,再走真实打开通道解码,不向 Fixtures 写任何东西。
            var source = WindowsAcceptanceFixtures.GetFile("jpeg/color-srgb.jpg");
            var fixtureFolder = Path.Combine(WindowsMainWindow.SmokeOutputDirectory, "fixtures", "settings");
            Directory.CreateDirectory(fixtureFolder);
            var fixtureName = Path.GetFileName(source);
            var fixturePath = Path.Combine(fixtureFolder, fixtureName);
            File.Copy(source, fixturePath, overwrite: true);
            await mainWindow.OpenPathsAsync([fixturePath]);
            // 元数据与视口就绪都是假绿:必须等到真实解码的展示图(非低分辨率顶替预览)且几何与当前文件对应。
            const int fixtureWidth = 1200;
            const int fixtureHeight = 800;
            await WaitAsync(() => mainWindow.Session.Image is { } image && !mainWindow.Session.IsSubstitute
                && image.SourceWidth == fixtureWidth && image.SourceHeight == fixtureHeight
                && main.CurrentFile?.Name == fixtureName, "真实照片解码", attempts: 400);
            var decoded = mainWindow.Session.Image!;
            checks.Add($"PASS real photo decode: {fixtureName} source={decoded.SourceWidth}x{decoded.SourceHeight}"
                + $" display={decoded.Width}x{decoded.Height} {decoded.Encoding} proxy={mainWindow.Session.IsProxy}"
                + ", not a substitute preview");
            main.OpenSettingWindow();
            var window = presenter.Window ?? throw new InvalidOperationException("设置窗口未创建");
            await WaitAsync(() => window.Root.XamlRoot != null && window.Root.ActualWidth > 0, "设置窗口布局");
            await WaitAsync(() => window.Root.ActualWidth > 900, "设置窗口尺寸");
            window.Root.UpdateLayout();
            var scale = window.Root.XamlRoot!.RasterizationScale;
            var windowWidth = window.Window.AppWindow.Size.Width / scale;

            Require(window.Root.RequestedTheme == ElementTheme.Dark, "设置窗口不是深色主题");
            Require(window.Navigation is NavigationView, "设置窗口分类不是 NavigationView");
            Require(window.TitleBarControl is TitleBar, "设置窗口没有 TitleBar 控件");
            Require(window.Window.SystemBackdrop is MicaBackdrop, "设置窗口没有 Mica 背景");
            Require(window.Navigation.MenuItems.Count == 4, "分类数不是 4");
            Require(window.Pages.Count == 4, "页面数不是 4");
            Require(FindDescendant<ComboBox>(window.Pages[0]) != null, "文件页没有性能模式 ComboBox");
            Require(Math.Abs(windowWidth - WindowsWindowMetrics.SettingsWindowWidth) < 4,
                $"窗口宽度不是 {WindowsWindowMetrics.SettingsWindowWidth:0} DIP: {windowWidth:0.0}");
            checks.Add($"PASS window: dark, Mica, NavigationView + TitleBar + ComboBox, 4 categories, window={windowWidth:0} DIP, content={window.Root.ActualWidth:0} DIP");

            // ICON-05：标题栏与分类图标的显式尺寸，以及真实像素里的墨迹边界、锚点与槽余量。
            await WindowsIconMetrics.CheckWindowChromeAsync(
                window.Root,
                window.TitleBarControl,
                window.Navigation,
                new WindowsIconMetrics.ChromeExpectations(
                    "设置窗口",
                    WindowsIcons.SettingsGlyph,
                    DesignTokens.MenuIconFontSize,
                    DesignTokens.MenuIconFontSize,
                    DesignTokens.MenuIconSize),
                WindowsSettingsWindow.NavigationCategories
                    .Select(entry => (entry.Title, WindowsIcons.ForCategory(entry.Key)))
                    .ToArray(),
                Require,
                checks);

            Require(window.Settings.PerformanceBudgetInfo.Contains("系统内存")
                && window.Settings.PerformanceBudgetInfo.Contains("可用"), "设备提示缺少系统总内存或可用内存");
            Require(window.Settings.BitmapCacheCountInfo.Contains("适屏照片")
                && window.Settings.BitmapCacheCountInfo.Contains("3300")
                && window.Settings.BitmapCacheCountInfo.Contains("万像素照片"), "缓存提示缺少两档照片张数");
            CheckDeviceCapability(window, checks);
            checks.Add(
                $"PASS budget defaults: 缓存 {Strings.Format.Gigabytes(window.Settings.BitmapCacheMaxMemoryGB)}"
                + $"; 性能模式 {SettingsViewModel.GetPerformanceModeDisplayName(window.Settings.PerformanceMode)}"
                + $"（后台并发 {window.Settings.ResolvedBackgroundParallelism} / 沿 P0 {window.Settings.ResolvedAlongsideP0Depth}）"
                + $"; 提示 1: {window.Settings.PerformanceBudgetInfo}"
                + $"; 提示 2: {window.Settings.BitmapCacheCountInfo}");

            Require(WindowsInput.FormatGesture(AppGesture.FromKey(new AppKeyGesture(GestureKey.Left))) == "←",
                "方向键显示文本不是箭头");
            Require(WindowsInput.FormatGesture(AppGesture.FromKey(new AppKeyGesture(GestureKey.D2))) == "2",
                "数字键显示文本仍是枚举名");
            Require(WindowsInput.FormatGesture(AppGesture.FromKey(new AppKeyGesture(GestureKey.Oem3))) == "`",
                "OEM 键显示文本仍是枚举名");
            Require(WindowsInput.FormatGesture(AppGesture.FromMouse(new MouseGestureEx(MouseAction.WheelUp))) == Strings.Input.MouseWheelUp,
                "滚轮显示文本与当前语言令牌不一致");
            checks.Add("PASS gesture text: arrows and mouse wheel format");

            // 输入闸门改用共享命令表:图标表只负责显示,缺图标不得让已知命令变成不可执行。
            Require(SettingsCatalog.Commands.All(definition => InputCommandMap.IsCommandKnown(definition.Id)),
                "共享命令目录中有命令未被 IsCommandKnown 收录");
            Require(!InputCommandMap.IsCommandKnown("NoSuchCommand") && !InputCommandMap.IsCommandKnown(null),
                "未知命令被当成可执行命令");
            checks.Add($"PASS command gate: all {SettingsCatalog.Commands.Length} catalog commands are known; unknown/null rejected, icon table is display-only");

            var navTop = BoundsOf(window.Navigation, window.Root).Top;
            for (var index = 0; index < 4; index++)
            {
                window.Navigation.SelectedItem = window.Navigation.MenuItems[index];
                await Task.Delay(40);
                window.Root.UpdateLayout();
                Require(window.Pages[index].Visibility == Visibility.Visible, $"分类 {index} 页面未显示");
                var pageStack = (StackPanel)((ScrollViewer)window.Pages[index]).Content;
                var pageTitle = (TextBlock)pageStack.Children[0];
                var pageTitleTop = BoundsOf(pageTitle, window.Root).Top;
                Require(Math.Abs(pageTitleTop - navTop) <= 1.0,
                    $"分类 {index} 页面标题未与顶部对齐: titleTop={pageTitleTop:0.0} navTop={navTop:0.0}");
                for (var other = 0; other < 4; other++)
                {
                    if (other != index)
                    {
                        Require(window.Pages[other].Visibility == Visibility.Collapsed,
                            $"分类 {index} 下页面 {other} 仍然可见");
                    }
                }
            }

            checks.Add($"PASS navigation: every category shows exactly one page and page titles align to top ({navTop:0.0} DIP)");
            window.Pages[3].UpdateLayout();
#if PHOTOVIEWER_DINO
            Require(FindDescendant<InfoBar>(window.Pages[3]) != null, "AI 页没有 InfoBar");
#else
            // EDITION-02：标准版这一页只有「分析诊断」组的「即时计算 CV」一个开关,没有相似聚类参数与清库入口。
            Require(FindDescendant<InfoBar>(window.Pages[3]) == null, "标准版仍显示特征数据库状态栏");
            var aiToggles = FindDescendants<ToggleSwitch>(window.Pages[3]);
            Require(aiToggles.Count == 1, $"标准版设置 AI 页开关数不是 1: {aiToggles.Count}");
            var aiTexts = FindDescendants<TextBlock>(window.Pages[3])
                .Select(text => text.Text)
                .ToList();
            Require(aiTexts.Any(text => text == Strings.Settings.AiImmediateCv), "标准版设置 AI 页缺少即时计算 CV 开关");
            Require(!aiTexts.Any(text => text.Contains("DINO", StringComparison.Ordinal)
                || text.Contains("相似", StringComparison.Ordinal)
                || text.Contains(Strings.Settings.AiDatabaseGroup, StringComparison.Ordinal)),
                "标准版设置 AI 页仍有 DINO / 相似聚类 / 特征数据库文案");
            checks.Add($"PASS edition settings AI page ({WindowsProductInfo.EditionName}): only 即时计算 CV; no similarity parameters, no DINO toggle, no feature-database entry");
#endif

            // 回到文件页做控件绑定检查。
            window.Navigation.SelectedItem = window.Navigation.MenuItems[0];
            await Task.Delay(60);
            window.Root.UpdateLayout();

            // SETTINGS-02/06：同名文件开关固定为第一项且不带分组小标题。
            var fileStack = (StackPanel)((ScrollViewer)window.Pages[0]).Content;
            Require(fileStack.Children.Count > 1 && fileStack.Children[1] is SettingsCard sameNameCard
                && sameNameCard.Header?.ToString() == Strings.Settings.FileSameNameTitle
                && sameNameCard.Content is ToggleSwitch,
                "同名文件开关不是文件页第一项");
            Require(!FindDescendants<TextBlock>(window.Pages[0]).Any(text => text.Text == "同名文件"),
                "文件页仍显示“同名文件”分组小标题");
            checks.Add("PASS SETTINGS-06 file page: same-name toggle is the first row with no group header");

            await CheckSliderRowsAsync(window, checks);

            // SETTINGS-16：标题、右半区拉条与固定宽数值保持同行。
            var memoryTitle = FindDescendants<TextBlock>(window.Pages[0])
                .FirstOrDefault(text => text.Text == Strings.Settings.FileCacheMemory)
                ?? throw new InvalidOperationException("文件页没有“缓存内存上限”行");
            var memoryRow = VisualTreeHelper.GetParent(memoryTitle) as FrameworkElement
                ?? throw new InvalidOperationException("缓存内存行缺少内容容器");
            memoryRow.UpdateLayout();
            var memorySlider = FindDescendant<Slider>(memoryRow)
                ?? throw new InvalidOperationException("缓存内存行没有拉条");
            var memoryValue = FindDescendants<TextBlock>(memoryRow)
                .FirstOrDefault(text => text.Text == Strings.Format.Gigabytes(window.Settings.BitmapCacheMaxMemoryGB))
                ?? throw new InvalidOperationException("缓存内存行没有当前值文本");
            var rowBounds = BoundsOf(memoryRow, window.Root);
            var titleBounds = BoundsOf(memoryTitle, window.Root);
            var sliderBounds = BoundsOf(memorySlider, window.Root);
            var valueBounds = BoundsOf(memoryValue, window.Root);
            static double MidY((double Left, double Top, double Right, double Bottom) bounds)
                => (bounds.Top + bounds.Bottom) / 2;
            Require(Math.Abs(MidY(titleBounds) - MidY(sliderBounds)) < 2
                && Math.Abs(MidY(valueBounds) - MidY(sliderBounds)) < 2,
                $"拉条行没有排在同一行: title={titleBounds} slider={sliderBounds} value={valueBounds}");
            Require(sliderBounds.Left >= titleBounds.Right - .5 && valueBounds.Left >= sliderBounds.Right - .5,
                $"拉条行顺序不是标题→拉条→数值: title={titleBounds} slider={sliderBounds} value={valueBounds}");
            Require(sliderBounds.Right - sliderBounds.Left >= 120 && memoryValue.MinWidth >= WindowsWindowMetrics.SettingsSliderValueWidth - .5,
                $"拉条未占满剩余宽度或数值列没有固定最小宽: slider={sliderBounds} minWidth={memoryValue.MinWidth}");
            // WinUI TextBlock 在设固定 Width 后 ActualWidth 仍只返回文字宽度，容器盒右缘取 Width 与 ActualWidth 较大值。
            var valueBoxWidth = double.IsFinite(memoryValue.Width)
                ? Math.Max(memoryValue.ActualWidth, memoryValue.Width)
                : memoryValue.ActualWidth;
            var valueInset = rowBounds.Right - (valueBounds.Left + valueBoxWidth);
            Require(memoryValue.TextAlignment == TextAlignment.Right && valueInset >= -0.5 && valueInset < 24,
                $"数值未在行尾右对齐: value={valueBounds} boxWidth={valueBoxWidth:0.0} row={rowBounds}"
                + $" align={memoryValue.HorizontalAlignment} min={memoryValue.MinWidth} actual={memoryValue.ActualWidth}"
                + $" parent={VisualTreeHelper.GetParent(memoryValue)?.GetType().Name}"
                + $" margin={memoryValue.Margin} textAlign={memoryValue.TextAlignment}");

            // 卡片没有独立标题带：内容行在卡片内垂直居中，不把拉条行挤到卡片下半区。
            FrameworkElement? memoryCard = memoryRow;
            while (memoryCard != null && memoryCard is not SettingsCard)
            {
                memoryCard = VisualTreeHelper.GetParent(memoryCard) as FrameworkElement;
            }

            Require(memoryCard != null, "拉条行不在设置卡片内");
            var cardBounds = BoundsOf(memoryCard!, window.Root);
            Require(Math.Abs((cardBounds.Top + cardBounds.Bottom) / 2 - MidY(rowBounds)) < 4,
                $"拉条行在卡片内未居中(残留空标题带?): card={cardBounds} row={rowBounds}");
            checks.Add(
                $"PASS SETTINGS-16 slider rows: 标题/拉条/数值同行且顺序正确,拉条 {sliderBounds.Right - sliderBounds.Left:0} 宽,"
                + $"数值最小宽 {memoryValue.MinWidth:0} 文本右对齐,右缘距行框 {valueInset:0.0} 像素(卡片模板内边距),"
                + $"卡片高 {cardBounds.Bottom - cardBounds.Top:0} 无空标题带");

            var toggle = FindDescendant<ToggleSwitch>(window.Pages[0])
                ?? throw new InvalidOperationException("文件页没有 ToggleSwitch");
            toggle.IsOn = !toggle.IsOn;
            await Task.Delay(20);
            Require(window.Settings.SameNameAsOnePhoto == toggle.IsOn, "开关没有写回工作副本");
            Require(main.Settings.SameNameAsOnePhoto != toggle.IsOn, "工作副本泄漏到主设置");

            var performanceCombo = FindDescendant<ComboBox>(window.Pages[0])
                ?? throw new InvalidOperationException("文件页没有性能模式下拉框");
            performanceCombo.SelectedIndex = 2;
            await Task.Delay(20);
            Require(window.Settings.PerformanceMode == PerformanceMode.HighPerformance, "性能模式下拉框没有写回工作副本");

            var slider = FindDescendant<Slider>(window.Pages[0])
                ?? throw new InvalidOperationException("文件页没有数值滑条");
            var memoryBefore = window.Settings.BitmapCacheMaxMemoryGB;
            slider.Value = memoryBefore >= SettingsDocumentCodec.MaximumCacheMemoryGB ? memoryBefore - 1 : memoryBefore + 1;
            await Task.Delay(20);
            Require(window.Settings.BitmapCacheMaxMemoryGB != memoryBefore, "数值滑条没有写回工作副本");
            checks.Add("PASS controls: toggle + performance ComboBox + GB slider write through to work copy");

            // 布局/控制页(SETTINGS-08):布局卡片与缩放指示器同组且无小标题,后接控制栏功能分组。
            window.Navigation.SelectedItem = window.Navigation.MenuItems[1];
            await Task.Delay(80);
            window.Root.UpdateLayout();
            var controlPage = window.Pages[1];
            var controlTexts = FindDescendants<TextBlock>(controlPage).Select(text => text.Text).ToArray();
            Require(!controlTexts.Contains("边栏布局位置"), "控制页仍显示“边栏布局位置”小标题");
            Require(controlTexts.Contains(Strings.Settings.ControlZoomIndicator), "控制页缺少缩放指示器开关");
            Require(controlTexts.Contains(Strings.Settings.ControlCommandsGroup), "控制页缺少控制栏功能分组标题");
            var layoutCard = FindDescendants<SettingsCard>(controlPage)
                .FirstOrDefault(card => card.Header?.ToString() == Strings.Settings.LayoutGroupTitle)
                ?? throw new InvalidOperationException("控制页没有布局模式卡片");
            var zoomCard = FindDescendants<SettingsCard>(controlPage)
                .FirstOrDefault(card => card.Header?.ToString() == Strings.Settings.ControlZoomIndicator)
                ?? throw new InvalidOperationException("控制页没有缩放指示器开关");
            var layoutZoomGap = BoundsOf(zoomCard, window.Root).Top - BoundsOf(layoutCard, window.Root).Bottom;
            Require(Math.Abs(layoutZoomGap - WindowsWindowMetrics.SettingsCardGap) <= 1.0,
                $"布局模式与缩放指示器卡片间距不是 {WindowsWindowMetrics.SettingsCardGap:0} DIP: {layoutZoomGap:0.0}");
            var zoomToggle = zoomCard.Content as ToggleSwitch
                ?? throw new InvalidOperationException("缩放指示器行没有 ToggleSwitch");
            var zoomBefore = window.Settings.ShowZoomIndicator;
            zoomToggle.IsOn = !zoomToggle.IsOn;
            await Task.Delay(20);
            Require(window.Settings.ShowZoomIndicator == zoomToggle.IsOn
                && window.Settings.ShowZoomIndicator != zoomBefore,
                "缩放指示器开关没有写回工作副本");
            Require(main.Settings.ShowZoomIndicator == zoomBefore, "缩放指示器编辑泄漏到主设置");
            checks.Add(
                $"PASS SETTINGS-08 control page: 无“边栏布局位置”小标题, 缩放指示器开关“{Strings.Settings.ControlZoomIndicator}”可切换并写入工作副本, 控制栏功能分组为“{Strings.Settings.ControlCommandsGroup}”");

            var list = FindDescendant<ListView>(controlPage);
            if (list == null)
            {
                throw new InvalidOperationException("控制页没有快捷键列表");
            }

            Require(list.Items.Count == window.Settings.Hotkeys.Count, "快捷键列表行数与共享集合不一致");
            var first = window.Settings.Hotkeys[0];
            if (list.ItemsSource is not System.Collections.IList rows || rows.Count < 2)
            {
                throw new InvalidOperationException("快捷键列表没有可重排的行集合");
            }

            // SETTINGS-01：勾选 → 命令图标 → 命令名，视觉间距 8；EXIF 显示表不带图标。
            var hotkeyIndex = -1;
            FrameworkElement? hotkeyRow = null;
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index] is FrameworkElement candidate
                    && FindDescendant<CheckBox>(candidate) is { ActualWidth: > 0 })
                {
                    hotkeyIndex = index;
                    hotkeyRow = candidate;
                    break;
                }
            }
            Require(hotkeyRow != null && hotkeyIndex >= 0, "快捷键列表没有已实现的真实行");
            var hotkeyItem = window.Settings.Hotkeys[hotkeyIndex];
            var rowCheck = FindDescendant<CheckBox>(hotkeyRow!)
                ?? throw new InvalidOperationException("快捷键行没有勾选框");
            var expectedGlyph = WindowsIcons.ForCommand(hotkeyItem.Command);
            var rowIcon = FindDescendants<FontIcon>(hotkeyRow!)
                .FirstOrDefault(icon => icon.Glyph == expectedGlyph && icon.Width == WindowsSettingsPages.HotkeyIconSize)
                ?? throw new InvalidOperationException($"快捷键行缺少命令图标: {hotkeyItem.Command}");
            Require(rowIcon.FontFamily.Source == WindowsIcons.RegularFontFamily,
                $"控制行未使用随包 Fluent Regular 字体: {hotkeyItem.Command}");
            var rowName = FindDescendants<TextBlock>(hotkeyRow!)
                .FirstOrDefault(text => text.Text == hotkeyItem.Name)
                ?? throw new InvalidOperationException("快捷键行没有命令名");
            Require(WindowsIcons.ForCommand("SetRating0") == IconCatalog.FluentGlyph(IconCatalog.RatingClear)
                && WindowsIcons.ForCommand("SetRating1") == IconCatalog.FluentGlyph(IconCatalog.FilterRating1)
                && WindowsIcons.ForCommand("SetRating2") == IconCatalog.FluentGlyph(IconCatalog.FilterRating2)
                && WindowsIcons.ForCommand("SetRating3") == IconCatalog.FluentGlyph(IconCatalog.FilterRating3)
                && WindowsIcons.ForCommand("SetRating4") == IconCatalog.FluentGlyph(IconCatalog.FilterRating4)
                && WindowsIcons.ForCommand("SetRating5") == IconCatalog.FluentGlyph(IconCatalog.FilterRating5),
                "评分快捷命令未统一映射为清零叉与数字圆单图标");
            for (var star = 0; star <= 5; star++)
            {
                var ratingGlyph = WindowsIcons.ForCommand($"SetRating{star}")!;
                Require(WindowsIcons.FontFamilyForGlyph(ratingGlyph) == WindowsIcons.RegularFontFamily,
                    $"SetRating{star} 未使用随包 Regular 字体");
            }
            var checkBounds = BoundsOf(rowCheck, window.Root);
            var iconBounds = BoundsOf(rowIcon, window.Root);
            var nameBounds = BoundsOf(rowName, window.Root);
            Require(Math.Abs(iconBounds.Left - checkBounds.Right - WindowsSettingsPages.HotkeyIconGap) < 1.5,
                $"勾选到命令图标间距不是 8: {iconBounds.Left - checkBounds.Right:0.0}");
            Require(Math.Abs(nameBounds.Left - iconBounds.Right - WindowsSettingsPages.HotkeyIconGap) < 1.5,
                $"命令图标到命令名间距不是 8: {nameBounds.Left - iconBounds.Right:0.0}"
                + $" check={checkBounds} icon={iconBounds} name={nameBounds}"
                + $" nameWidth={rowName.ActualWidth} iconWidth={rowIcon.ActualWidth} index={hotkeyIndex}");
            Require(iconBounds.Left >= checkBounds.Right && nameBounds.Left >= iconBounds.Right,
                $"命令图标与勾选/命令名重叠: check={checkBounds} icon={iconBounds} name={nameBounds}");
            window.Navigation.SelectedItem = window.Navigation.MenuItems[2];
            await Task.Delay(60);
            window.Root.UpdateLayout();
            var exifPage = window.Pages[2];
            var exifPageTexts = FindDescendants<TextBlock>(exifPage);
            Require(!exifPageTexts.Any(text => text.Text.Length == 0 && text.ActualWidth > 0),
                "EXIF 页出现空标题");
            var showRatingTitle = exifPageTexts.FirstOrDefault(text => text.Text == Strings.Settings.ExifShowRating)
                ?? throw new InvalidOperationException("EXIF 页缺少显示星级开关");
            var exifHeader = exifPageTexts.FirstOrDefault(text => text.Text == Strings.Settings.ExifGroupTitle)
                ?? throw new InvalidOperationException("EXIF 页缺少 EXIF 显示分组标题");
            Require(BoundsOf(showRatingTitle, window.Root).Top < BoundsOf(exifHeader, window.Root).Top,
                "EXIF 页星级分组未位于 EXIF 显示分组之前");
            var exifIcons = FindDescendants<FontIcon>(exifPage)
                .Count(icon => icon.Width == WindowsSettingsPages.HotkeyIconSize);
            Require(exifIcons == 0, $"EXIF 显示表不应带命令图标槽: {exifIcons}");
            checks.Add(
                $"PASS SETTINGS-01: 星级无小标题区块位于 EXIF 显示分组“{Strings.Settings.ExifGroupTitle}”之前;"
                + $" 快捷键行 勾选→图标({iconBounds.Right - iconBounds.Left:0} 宽)→命令名 间距 8/8, EXIF 表无命令图标");

            var firstRow = rows[0];
            rows.RemoveAt(0);
            rows.Insert(1, firstRow);
            await Task.Delay(80);
            Require(window.Settings.Hotkeys[1] == first, "列表重排没有回写到共享集合");
            checks.Add("PASS list: UI reorder writes back to shared collection");

            var recordButton = FindDescendant<Button>(list)
                ?? throw new InvalidOperationException("快捷键行没有录制按钮");
            var recordPeer = new ButtonAutomationPeer(recordButton);
            recordPeer.Invoke();
            await Task.Delay(40);
            var recordText = FindDescendant<TextBlock>(recordButton);
            Require(recordText?.Text == Strings.Settings.HotkeyRecording, "录制态按钮文本未切换");
            window.Recorder.Cancel();
            await Task.Delay(40);
            Require(recordText?.Text != Strings.Settings.HotkeyRecording, "取消录制后按钮文本未复位");
            checks.Add("PASS hotkey record: begin/cancel updates button state");

            // 关闭时工作副本回写主设置,布局/控制页的缩放指示器开关随关闭提交。
            window.Root.UpdateLayout();
            var workingZoom = window.Settings.ShowZoomIndicator;
            var beforeClose = main.Settings.SameNameAsOnePhoto;
            var working = window.Settings.SameNameAsOnePhoto;
            Require(main.Settings.ShowZoomIndicator != workingZoom, "回写断言前缩放指示器值未变化");
            window.Close();
            await WaitAsync(() => !presenter.IsOpen, "设置窗口关闭");
            // 关闭提交是异步写入，先等工作副本回写与释放结束再断言主设置与落盘。
            await presenter.CloseIfOpenAsync();
            await WaitAsync(
                () => main.Settings.SameNameAsOnePhoto == working,
                "关闭后工作副本回写主设置");
            Require(beforeClose != working, "回写断言前值未变化");
            Require(main.Settings.ShowZoomIndicator == workingZoom, "关闭设置没有回写缩放指示器开关");

            // SETTINGS-05/08：关闭提交后缩放指示器随设置文档落盘（隔离目录）。
            var settingsPath = AppDataRoot.SettingsFilePath;
            var persisted = false;
            for (var attempt = 0; attempt < 40 && !persisted; attempt++)
            {
                await Task.Delay(100);
                try
                {
                    using var document = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
                    persisted = document.RootElement.GetProperty("showZoomIndicator").GetBoolean() == workingZoom;
                }
                catch (IOException)
                {
                }
                catch (JsonException)
                {
                }
                catch (KeyNotFoundException)
                {
                }
            }

            Require(persisted, "关闭设置后缩放指示器开关没有落盘");
            checks.Add("PASS lifecycle: work copy applied exactly once on close; zoom indicator toggle committed and persisted to settings.json");

            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 1;
            checks.Add("FAIL " + exception);
            NativeStartupLog.Fail("native settings acceptance", exception);
            await presenter.CloseIfOpenAsync();
        }
        finally
        {
            File.WriteAllText(
                Path.Combine(WindowsMainWindow.SmokeOutputDirectory, "settings-checks.json"),
                JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static void CheckDeviceCapability(WindowsSettingsWindow window, List<string> checks)
    {
        var settings = window.Settings;
        var original = settings.CreateSnapshot();
        var capacityText = settings.BitmapCacheCountInfo;
        try
        {
            Require(WindowsSettingsCard.LevelBrush(PerfInfoLevel.Warning) is SolidColorBrush warningBrush
                && warningBrush.Color.Equals(WindowsLayout.Token(PhotoViewer.Core.Design.DesignTokens.ColorSettingsWarning)),
                "设置警告文字没有使用柔和警告色令牌");
            foreach (var memory in new[] { 1024, 32768 })
            {
                settings.BitmapCacheMaxMemory = memory;
                long bytes = memory * 1024L * 1024L;
                long pixels = PhotoViewer.Core.Decoding.DeviceCacheCapability.ScreenPhotoPixels(
                    PhotoViewer.Core.Image.BitmapLoader.ProxyFitTarget);
                long screenCount = bytes / (pixels * PhotoViewer.Core.Image.BitmapLoader.ProxyBytesPerPixel);
                long fullCount = bytes / (PhotoViewer.Core.Decoding.DeviceCacheCapability.FullPhotoPixels
                    * PhotoViewer.Core.Image.BitmapLoader.NormalFullBytesPerPixel);
                capacityText = Strings.Settings.FileCacheCapacityBoth(
                    screenCount.ToString(CultureInfo.InvariantCulture),
                    fullCount.ToString(CultureInfo.InvariantCulture));
                foreach (var mode in new[] { PerformanceMode.PowerSaver, PerformanceMode.Balanced, PerformanceMode.HighPerformance })
                {
                    settings.PerformanceMode = mode;
                    Require(settings.BitmapCacheCountInfo == capacityText,
                        "缓存张数没有按用户内存计算，或随性能模式漂移");
                }
            }

            long budget = PhotoViewer.Core.Memory.MemoryGovernor.BudgetBytes;
            if (budget > 0 && 32768L * 1024 * 1024 > budget)
            {
                Require(settings.PerformanceBudgetInfoLevel == PerfInfoLevel.Error,
                    "缓存上限超过平台预算没有报错");
                Require(settings.PerformanceBudgetInfo.Contains("（当前设置超过")
                    && settings.PerformanceBudgetInfo.EndsWith("上限）")
                    && !settings.PerformanceBudgetInfo.Contains('\n'), "超限警告没有使用简短括号格式");
            }

            window.Root.UpdateLayout();
            var hints = FindDescendants<TextBlock>(window.Pages[0]);
            Require(hints.Any(text => text.Text == settings.PerformanceBudgetInfo
                    && text.TextWrapping == TextWrapping.Wrap), "系统内存提示未绑定或不能换行");
            Require(hints.Any(text => text.Text == capacityText
                    && text.TextWrapping == TextWrapping.Wrap), "两档缓存提示未绑定或不能换行");
            checks.Add("PASS SETTINGS-06 capacity: physical total/available, estimates follow memory setting even over budget, count limit ignored, concise warning and wrapped native text");
        }
        finally
        {
            settings.BitmapCacheMaxMemory = original.BitmapCacheMaxMemory;
            settings.PerformanceMode = original.PerformanceMode;
        }
    }

    private static async Task CheckSliderRowsAsync(WindowsSettingsWindow window, List<string> checks)
    {
        var originalSize = window.Window.AppWindow.Size;
        var originalMemoryGB = window.Settings.BitmapCacheMaxMemoryGB;
        try
        {
            foreach (var width in new[] { WindowsWindowMetrics.SettingsWindowWidth, WindowsWindowMetrics.SettingsWindowMinWidth })
            {
                var scale = window.Root.XamlRoot!.RasterizationScale;
                window.Window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(
                    (int)Math.Round(width * scale), originalSize.Height));
                await Task.Delay(100);
                double? left = null;
                double? right = null;
                var count = 0;
                var aiPageSliders = 0;
                foreach (var page in new[] { 0, 3 })
                {
                    window.Navigation.SelectedItem = window.Navigation.MenuItems[page];
                    await Task.Delay(60);
                    window.Root.UpdateLayout();
                    if (page == 3)
                    {
                        aiPageSliders = FindDescendants<Slider>(window.Pages[page]).Count;
                    }

                    foreach (var slider in FindDescendants<Slider>(window.Pages[page]))
                    {
                        var controls = (FrameworkElement)VisualTreeHelper.GetParent(slider);
                        var row = (FrameworkElement)VisualTreeHelper.GetParent(controls);
                        var bounds = BoundsOf(slider, window.Root);
                        var rowBounds = BoundsOf(row, window.Root);
                        Require(bounds.Left >= (rowBounds.Left + rowBounds.Right) / 2,
                            $"SETTINGS-16 拉条未处于右半区: {bounds} row={rowBounds}");
                        Require(bounds.Right > bounds.Left && rowBounds.Right <= window.Root.ActualWidth,
                            $"SETTINGS-16 拉条溢出或没有可用宽度: {bounds} row={rowBounds} window={window.Root.ActualWidth}");
                        if (left.HasValue)
                        {
                            Require(Math.Abs(bounds.Left - left.Value) < .5 && Math.Abs(bounds.Right - right!.Value) < .5,
                                $"SETTINGS-16 拉条边缘未对齐: {bounds} expected={left}..{right}");
                        }
                        left = bounds.Left;
                        right = bounds.Right;
                        var value = FindDescendants<TextBlock>(controls).Single();
                        Require(Math.Abs(value.Width - WindowsWindowMetrics.SettingsSliderValueWidth) < .5,
                            "SETTINGS-16 数值列宽度未固定");
                        if (page == 0)
                        {
                            Require(!slider.IsThumbToolTipEnabled, "SETTINGS-16 缓存拉条仍显示内部映射气泡");
                            Require(slider.Minimum == SettingsDocumentCodec.MinimumCacheMemoryGB
                                && slider.Maximum == SettingsDocumentCodec.MaximumCacheMemoryGB
                                && slider.StepFrequency == 1 && slider.SmallChange == 1
                                && slider.SnapsTo == SliderSnapsTo.StepValues,
                                "SETTINGS-06 内存 GB 拉条范围/步进错误");
                            foreach (var gb in new[] { 1, 8, 16, 32 })
                            {
                                slider.Value = gb;
                                Require(window.Settings.BitmapCacheMaxMemoryGB == gb
                                    && value.Text == Strings.Format.Gigabytes(gb),
                                    $"SETTINGS-06 内存 GB 挡位未同步: {gb}, actual={window.Settings.BitmapCacheMaxMemoryGB}/{value.Text}");
                            }
                            Require(Math.Abs(BoundsOf(slider, window.Root).Right - bounds.Right) < .5,
                                "SETTINGS-16 数值变化导致拉条边缘移动");
                        }
                        count++;
                    }
                }
                // 文件页只剩 1 条 GB 内存拉条；AI 页标准版 0 条、AI 版 1 条（EDITION-02）。
#if PHOTOVIEWER_DINO
                const int expectedSliders = 2;
#else
                const int expectedSliders = 1;
                Require(aiPageSliders == 0, $"标准版 AI 页仍显示相似度阈值拉条: {aiPageSliders}");
#endif
                Require(count == expectedSliders, $"SETTINGS-16 拉条数量不是{expectedSliders}: {count}");
                checks.Add($"PASS SETTINGS-16 aligned right-half sliders: width={width:0}, all {count} sliders={left:0.0}..{right:0.0}; fixed value column; cache tooltips disabled; SETTINGS-06 1..32 GB stops");
            }
        }
        finally
        {
            window.Settings.BitmapCacheMaxMemoryGB = originalMemoryGB;
            window.Window.AppWindow.Resize(originalSize);
            window.Navigation.SelectedItem = window.Navigation.MenuItems[0];
            await Task.Delay(100);
            window.Root.UpdateLayout();
        }
    }

    /// <summary>轮询等待条件成立。</summary>
    /// <param name="condition">条件</param>
    /// <param name="what">失败描述</param>
    /// <param name="attempts">轮询次数(每次 50ms)</param>
    /// <returns>任务</returns>
    private static async Task WaitAsync(Func<bool> condition, string what, int attempts = 100)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new InvalidOperationException("等待超时:" + what);
    }

    /// <summary>深度优先查找第一个指定类型子元素。</summary>
    /// <typeparam name="T">元素类型</typeparam>
    /// <param name="root">根</param>
    /// <returns>元素;找不到返回 null</returns>
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                return match;
            }

            var found = FindDescendant<T>(child);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>深度优先收集全部指定类型子元素。</summary>
    /// <typeparam name="T">元素类型</typeparam>
    /// <param name="root">根</param>
    /// <returns>按视觉树顺序的全部匹配项</returns>
    private static List<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var matches = new List<T>();
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                matches.Add(match);
            }

            matches.AddRange(FindDescendants<T>(child));
        }

        return matches;
    }

    /// <summary>取元素相对窗口根的四边坐标(用于同行/居中/间距断言)。</summary>
    /// <param name="element">目标元素</param>
    /// <param name="root">共同的视觉树祖先</param>
    /// <returns>左右上下边界</returns>
    private static (double Left, double Top, double Right, double Bottom) BoundsOf(
        FrameworkElement element, UIElement root)
    {
        var origin = element.TransformToVisual(root)
            .TransformPoint(new global::Windows.Foundation.Point(0, 0));
        return (origin.X, origin.Y, origin.X + element.ActualWidth, origin.Y + element.ActualHeight);
    }

    /// <summary>断言。</summary>
    /// <param name="condition">条件</param>
    /// <param name="message">失败描述</param>
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
