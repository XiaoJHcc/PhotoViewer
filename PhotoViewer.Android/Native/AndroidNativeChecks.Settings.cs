using System;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Google.Android.Material.BottomSheet;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 设置页体验验收（SETTINGS-04 / SETTINGS-15）：内容区手势、紧凑行高、分类箭头、勾选对齐、
/// 命令图标与页面脚注。手势断言向真实对话框窗口派发触摸，几何断言读取真实行视图。
/// </summary>
internal static partial class AndroidNativeChecks
{
    /// <summary>跑设置页体验检查；最后的标题拖动会走真实关闭路径，调用后 sheet 已关闭。</summary>
    /// <param name="sheet">当前设置 sheet（根页已构建）。</param>
    private static async Task RunSettingsExperienceChecksAsync(AndroidSettingsSheetView sheet)
    {
        try
        {
            await RunSettingsExperienceCoreAsync(sheet);
        }
        catch (Exception exception)
        {
            Check("设置体验检查（中止）", false, exception.GetType().Name + "：" + exception.Message);
        }
        finally
        {
            AndroidInputDevices.SetChecksOverride(null, null);
        }
    }

    /// <summary>
    /// EDITION-02/EDITION-06：AI 页按发行版提供控件——标准版只有「即时计算 CV」一个开关，
    /// 不出现相似聚类参数或 DINO 控件；AI 版两个即时计算开关可独立读写。断言读取真实视图树文本。
    /// </summary>
    /// <param name="sheet">当前设置 sheet。</param>
    private static async Task RunSettingsEditionChecksAsync(AndroidSettingsSheetView sheet)
    {
        sheet.ShowPageForChecks("ai");
        await Task.Delay(350);
        bool hasCv = HasText(sheet, Strings.Settings.AiImmediateCv);
        bool hasDino = HasText(sheet, Strings.Settings.AiImmediateDino);
        bool hasThreshold = HasText(sheet, Strings.Settings.AiThreshold);
        bool hasMax = HasText(sheet, Strings.Settings.AiMaxResults);
#if PHOTOVIEWER_DINO
        Check("AI 版设置页含相似聚类参数与 DINO/CV 两个开关",
            hasCv && hasDino && hasThreshold && hasMax,
            $"cv={hasCv} dino={hasDino} threshold={hasThreshold} max={hasMax}");
        var settings = sheet.Settings;
        bool previousDino = settings.AnalysisImmediateCompute;
        bool previousCv = settings.AnalysisImmediateCvCompute;
        try
        {
            settings.AnalysisImmediateCompute = true;
            settings.AnalysisImmediateCvCompute = false;
            bool dinoOnly = settings.AnalysisImmediateCompute && !settings.AnalysisImmediateCvCompute;
            settings.AnalysisImmediateCompute = false;
            settings.AnalysisImmediateCvCompute = true;
            bool cvOnly = !settings.AnalysisImmediateCompute && settings.AnalysisImmediateCvCompute;
            Check("即时计算 DINO/CV 是独立开关", dinoOnly && cvOnly,
                $"dinoOnly={dinoOnly} cvOnly={cvOnly}");
        }
        finally
        {
            settings.AnalysisImmediateCompute = previousDino;
            settings.AnalysisImmediateCvCompute = previousCv;
        }
#else
        Check("标准版设置页只有即时计算 CV",
            hasCv && !hasDino && !hasThreshold && !hasMax && !HasText(sheet, Strings.Settings.AiDiagnosisGroup),
            $"cv={hasCv} dino={hasDino} threshold={hasThreshold} max={hasMax}");
#endif
        sheet.ShowPageForChecks("root");
        await Task.Delay(150);
    }

    /// <summary>设置页体验检查主体。</summary>
    /// <param name="sheet">当前设置 sheet。</param>
    private static async Task RunSettingsExperienceCoreAsync(AndroidSettingsSheetView sheet)
    {
        var activity = _activity!;
        await Task.Delay(200);
        // SETTINGS-15：48dp 只用于单行紧凑内容；普通设置行、分类行与工具行取标准行高。
        int compactRow = (int)AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidListRowMinHeight);
        int standardRow = (int)AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidRowMinHeight);
        int rowPaddingRight = (int)AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidRowPaddingRight);
        int cardPadding = (int)AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidCardPaddingX);
        int chevronWidth = (int)AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidNavigationChevronWidth);
        int checkHit = (int)AndroidUiTheme.Dp(activity, AndroidSettingsReorderList.CheckHitSizeDp);

        // 分类导航：Tonal 圆形底板图标 + 分类标题 + 20dp 居中箭头（无副标题），标准最小行高。
        var categoryTitle = FindDescendant<TextView>(sheet, view => view.Text == Strings.Settings.CategoryFile);
        var categoryRow = categoryTitle?.Parent as ViewGroup;
        var categoryBadge = categoryRow != null && categoryRow.ChildCount > 0 ? categoryRow.GetChildAt(0) as TextView : null;
        var chevron = categoryRow == null ? null : FindDescendant<TextView>(categoryRow, view => view.Text == AndroidIcons.Forward);
        int expectedBadgeSize = (int)Math.Round(AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidCategoryIconBadgeSize));
        int categoryContentHeight = Math.Max(categoryBadge?.Height ?? 0, Math.Max(categoryTitle?.Height ?? 0, chevron?.Height ?? 0));
        int categoryHeight = Math.Max(standardRow, categoryContentHeight
            + (categoryRow?.PaddingTop ?? 0) + (categoryRow?.PaddingBottom ?? 0));
        Check("分类行带 Tonal 圆形底板图标且无副标题",
            categoryRow != null && categoryRow.ChildCount == 3
            && categoryBadge != null && categoryBadge.Text == AndroidIcons.SettingsFile
            && Math.Abs(categoryBadge.Width - expectedBadgeSize) <= 1
            && Math.Abs(categoryBadge.Height - expectedBadgeSize) <= 1
            && categoryRow.MinimumHeight == standardRow && Math.Abs(categoryRow.Height - categoryHeight) <= 1,
            categoryRow == null
                ? "row=null"
                : $"children={categoryRow.ChildCount} badge={categoryBadge?.Width}x{categoryBadge?.Height}/{expectedBadgeSize} {categoryRow.Height}px expected={categoryHeight}px min={standardRow}px");
        Check("分类箭头 20dp 容器居中且右留白为行内边距",
            categoryRow != null && chevron != null
            && Math.Abs(chevron.Width - chevronWidth) <= 1
            && (chevron.Gravity & GravityFlags.HorizontalGravityMask) == GravityFlags.CenterHorizontal
            && Math.Abs(categoryRow.Width - (chevron.Left + chevron.Width / 2.0)
                - (rowPaddingRight + chevronWidth / 2.0)) <= 1,
            categoryRow == null || chevron == null
                ? "chevron=null"
                : $"rowWidth={categoryRow.Width} chevronLeft={chevron.Left} chevronWidth={chevron.Width}"
                    + $" gravity={chevron.Gravity} expectedWidth={chevronWidth} expectedCenterFromRight={rowPaddingRight + chevronWidth / 2.0}");

        // 纯触控控制列表：单行 48dp；勾选可见字形左缘对齐 16dp，命中区仍是 44dp。
        sheet.ShowPageForChecks("control");
        await Task.Delay(300);
        AndroidInputDevices.SetChecksOverride(false, false);
        await Task.Delay(350);
        bool phoneControl = _root!.Form != ScreenForm.Wide;
        var layoutSection = sheet.LayoutSectionForChecks;
        var zoomSection = sheet.ZoomIndicatorSectionForChecks;
        Check("settings 控制页布局模式与缩放指示器各自独立无小标题",
            sheet.LayoutSectionTitleForChecks() == string.Empty
            && sheet.ZoomIndicatorSectionTitleForChecks() == string.Empty
            && layoutSection != null
            && zoomSection != null
            && !ReferenceEquals(layoutSection, zoomSection)
            && HasText(zoomSection, Strings.Settings.ControlZoomIndicator)
            && FindDescendant<global::Google.Android.Material.SwitchMaterial.SwitchMaterial>(zoomSection, _ => true) != null,
            $"layoutTitle=\"{sheet.LayoutSectionTitleForChecks()}\" zoomTitle=\"{sheet.ZoomIndicatorSectionTitleForChecks()}\"");
        // SETTINGS-08/17：控制页只有一个标题「控制栏功能」，标题下是两张独立真实卡片：
        // 第一张只放组合开关，第二张紧接放完整命令表且不占标题行。
        var navSection = sheet.NavigationSectionForChecks;
        var commandSection = sheet.CommandSectionForChecks;
        int expectedCommands = sheet.Settings.Hotkeys.Count;
        var navigationCard = navSection is ViewGroup navStack && navStack.ChildCount == 2
            ? navStack.GetChildAt(1) as AndroidSettingsReorderList
            : null;
        var commandCard = commandSection is ViewGroup commandStack && commandStack.ChildCount == 1
            ? commandStack.GetChildAt(0) as AndroidSettingsReorderList
            : null;
        Check("settings 控制页两张独立卡片只保留一个标题",
            navigationCard != null && commandCard != null && !ReferenceEquals(navigationCard, commandCard)
            && navSection is ViewGroup navGroup
            && navGroup.GetChildAt(0) is TextView navTitle && navTitle.Text == Strings.Settings.ControlCommandsGroup
            && sheet.NavigationSectionTitleForChecks() == Strings.Settings.ControlCommandsGroup
            && sheet.CommandSectionTitleForChecks() == string.Empty,
            $"navChildren={(navSection as ViewGroup)?.ChildCount ?? -1}"
                + $" navTitle=\"{sheet.NavigationSectionTitleForChecks()}\""
                + $" commandChildren={(commandSection as ViewGroup)?.ChildCount ?? -1}"
                + $" commandTitle=\"{sheet.CommandSectionTitleForChecks()}\"");
        Check("settings 第二张卡片无标题占位且沿用标准分组间距",
            navSection is { Height: > 0 } navBox && commandSection is { Height: > 0 } commandBox
            && navBox.Visibility == ViewStates.Visible && commandBox.Visibility == ViewStates.Visible
            && commandBox.Top == navBox.Bottom
            && commandBox.PaddingTop > 0
            && commandCard != null && commandCard.Top == commandBox.PaddingTop
            && sheet.NavigationRowCountForChecks == 1
            && sheet.OptionalCommandRowCountForChecks == expectedCommands
            && sheet.HotkeyRowSnapshotForChecks(expectedCommands) == null,
            $"navTop={navSection?.Top} navH={navSection?.Height} navRows={sheet.NavigationRowCountForChecks}"
                + $" commandTop={commandSection?.Top} commandPad={commandSection?.PaddingTop}"
                + $" commandCardTop={commandCard?.Top}"
                + $" commandRows={sheet.OptionalCommandRowCountForChecks}/{expectedCommands}");
        Check("settings 组合开关行无排序把手、命令行保留把手",
            sheet.NavigationRowSnapshotForChecks() is { HandleVisible: false } navRow
            && navRow.AccessibilityText.Contains(Strings.Toolbar.PreviousNext)
            && sheet.HotkeyRowSnapshotForChecks(0) is { HandleVisible: true },
            $"navRow={sheet.NavigationRowSnapshotForChecks()?.HandleVisible}"
                + $" commandRow={sheet.HotkeyRowSnapshotForChecks(0)?.HandleVisible}");
        var handleRow = sheet.HotkeyRowLayoutForChecks(0);
        float expectedHandlePx = AndroidUiTheme.Dp(activity, DesignTokens.SettingsAndroidDragHandleFontSize);
        Check("settings 拖拽把手三横线按令牌缩小弱化且保持 44dp 命中区",
            handleRow is { } hRow
            && Math.Abs(hRow.HandleTextSizePx - expectedHandlePx) <= 1
            && hRow.HandleColorArgb == AndroidUiTheme.TextTertiary.ToArgb()
            && Math.Abs(hRow.HandleHitWidth - checkHit) <= 1,
            handleRow is { } hr
                ? $"size={hr.HandleTextSizePx:0.#}px/{expectedHandlePx:0.#}px color={hr.HandleColorArgb:X8}/{AndroidUiTheme.TextTertiary.ToArgb():X8} hit={hr.HandleHitWidth}/{checkHit}"
                : "row=null");
        if (phoneControl)
        {
            // SETTINGS-08/17：手机形态同样显示独立上下张开关与完整可排序命令表；
            // 已勾选但未进入可选命令组的行只淡化勾号，并由读屏区分实际显示状态。
            var navLayout = sheet.NavigationRowLayoutForChecks();
            var navSnapshot = sheet.NavigationRowSnapshotForChecks();
            var phoneMode = sheet.Settings.LayoutModes.FirstOrDefault(
                item => item.Value == PhotoViewer.Core.Settings.LayoutMode.Phone);
            var settings = sheet.Settings;
            Check("settings 手机控制页完整命令表",
                sheet.OptionalCommandRowCountForChecks == settings.Hotkeys.Count
                && sheet.HotkeyRowLayoutForChecks(0) != null,
                $"rows={sheet.OptionalCommandRowCountForChecks} expected={settings.Hotkeys.Count}");
            Check("settings 手机上下张为 Material 勾选行",
                navLayout is { } nav && nav.MinHeight == compactRow
                && navSnapshot is { } snapshot && snapshot.AccessibilityText.Contains(Strings.Toolbar.PreviousNext),
                navLayout is { } layout ? $"minHeight={layout.MinHeight}px snapshot={navSnapshot?.AccessibilityText}" : "row=null");
            Check("settings 手机布局说明复用 LayoutModes",
                phoneMode != null && sheet.LayoutModeDescriptionForChecks() == phoneMode.Description,
                $"actual=\"{sheet.LayoutModeDescriptionForChecks()}\" expected=\"{phoneMode?.Description}\"");

            var savedDisplay = settings.Hotkeys.Select(item => item.IsDisplay).ToArray();
            bool savedNavigation = settings.ShowNavigationButtons;
            try
            {
                settings.ShowNavigationButtons = true;
                for (int index = 0; index < settings.Hotkeys.Count; index++)
                    settings.Hotkeys[index].IsDisplay = settings.Hotkeys[index].Command
                        is "Previous" or "Next" or "Exchange" or "Fit" or "ToggleAnalysisView" or "ToggleEnhance";
                sheet.RefreshControlRowsForChecks();
                await Task.Delay(350);
                var resolved = PhoneControlCommands.Resolve(
                    settings.Hotkeys.Where(item => item.IsDisplay).Select(item => item.Command), true);
                bool marked = true;
                string detail = string.Empty;
                for (int index = 0; index < settings.Hotkeys.Count; index++)
                {
                    var item = settings.Hotkeys[index];
                    bool expected = item.IsDisplay && !resolved.Contains(item.Command, StringComparer.Ordinal);
                    var row = sheet.HotkeyRowSnapshotForChecks(index);
                    bool actual = row is { CheckInactive: true }
                        && row.Value.CheckAlpha <= DesignTokens.SettingsPhoneInactiveCheckOpacity + .01;
                    if (expected != actual) marked = false;
                    if (expected && row is { } value && !value.AccessibilityText.Contains(Strings.Settings.ControlHiddenOnPhoneSuffix))
                        marked = false;
                    detail += $"{item.Command}:{expected}/{actual} ";
                }
                Check("settings 手机勾选未生效项淡化勾号并读屏区分", marked, detail);

                // 关闭组合上下张后上一张/下一张进入可选命令组，原第三项起移出：实时排序/勾选刷新。
                settings.ShowNavigationButtons = false;
                sheet.RefreshControlRowsForChecks();
                await Task.Delay(350);
                var navOff = sheet.HotkeyRowSnapshotForChecks(HotkeyIndexOf(settings.Hotkeys, "Previous"));
                var fitOff = sheet.HotkeyRowSnapshotForChecks(HotkeyIndexOf(settings.Hotkeys, "Fit"));
                Check("settings 手机组合开关改变生效项即时刷新",
                    navOff is { CheckInactive: false } && fitOff is { CheckInactive: true },
                    $"previousInactive={navOff?.CheckInactive} fitInactive={fitOff?.CheckInactive}");

                // 点按组合开关行的真实勾选框：写回工作副本并即时刷新可选命令表的未生效勾号。
                settings.ShowNavigationButtons = true;
                sheet.RefreshControlRowsForChecks();
                await Task.Delay(200);
                bool navCheckedBefore = settings.ShowNavigationButtons;
                bool toggled = sheet.ToggleNavigationCheckForChecks();
                await Task.Delay(350);
                var previousAfterToggle = sheet.HotkeyRowSnapshotForChecks(HotkeyIndexOf(settings.Hotkeys, "Previous"));
                Check("settings 点按组合开关写回并刷新可选列表",
                    toggled && settings.ShowNavigationButtons == !navCheckedBefore
                    && previousAfterToggle is { CheckInactive: false },
                    $"toggled={toggled} value={settings.ShowNavigationButtons}"
                        + $" previousInactive={previousAfterToggle?.CheckInactive}");
            }
            finally
            {
                settings.ShowNavigationButtons = savedNavigation;
                for (int index = 0; index < settings.Hotkeys.Count; index++)
                    settings.Hotkeys[index].IsDisplay = savedDisplay[index];
                sheet.RefreshControlRowsForChecks();
                await Task.Delay(250);
            }
        }
        else
        {
        var controlRow = sheet.HotkeyRowLayoutForChecks(0);
        Check("纯触控控制行统一 48dp 最小行高",
            controlRow is { } row0 && Math.Abs(row0.Height - compactRow) <= 1 && row0.MinHeight == compactRow,
            LayoutText(controlRow, $"{compactRow}px"));
        Check("勾选字形左缘对齐卡片 16dp",
            controlRow is { } row1 && Math.Abs(row1.CheckGlyphLeft - cardPadding) <= 1,
            LayoutText(controlRow, $"{cardPadding}px"));
        Check("勾选命中区保持 44dp",
            controlRow is { } row2 && Math.Abs(row2.CheckHitWidth - checkHit) <= 1,
            LayoutText(controlRow, $"{checkHit}px"));
        Check("命令图标 18dp 且未被二次放大、读屏忽略 PUA 字形",
            controlRow is { } row3 && row3.IconVisible
            && Math.Abs(row3.IconFontSizeDp - AndroidCommandIconView.GlyphSizeDp) < .01
            && Math.Abs(row3.IconTextSizePx - AndroidUiTheme.Dp(activity, AndroidCommandIconView.GlyphSizeDp)) <= 1
            && row3.IconIgnoredForAccessibility,
            LayoutText(controlRow, $"glyph={AndroidCommandIconView.GlyphSizeDp}dp"
                + $"={AndroidUiTheme.Dp(activity, AndroidCommandIconView.GlyphSizeDp):0.#}px"));

        var hotkeys = sheet.Settings.Hotkeys;
        var rating3 = sheet.HotkeyRowLayoutForChecks(HotkeyIndexOf(hotkeys, "SetRating3"));
        Check("评分图标为数字圆 3",
            rating3 is { } r3 && r3.IconVisible
            && r3.IconSymbol == AndroidIcons.ForCommand("SetRating3"),
            LayoutText(rating3, IconCatalog.FilterRating3));
        var rating0 = sheet.HotkeyRowLayoutForChecks(HotkeyIndexOf(hotkeys, "SetRating0"));
        Check("0 星图标为清零叉",
            rating0 is { } r0 && r0.IconVisible
            && r0.IconSymbol == AndroidIcons.Clear,
            LayoutText(rating0, "clear glyph"));
        var enhance = sheet.HotkeyRowLayoutForChecks(HotkeyIndexOf(hotkeys, "ToggleEnhance"));
        Check("雾天增强行显示命令图标",
            enhance is { } en && en.IconVisible
            && en.IconSymbol == AndroidIcons.ForCommand("ToggleEnhance"),
            LayoutText(enhance, IconCatalog.CommandEnhance));

        // SETTINGS-01：图标槽取独立槽位令牌（不改命中区、不放大字号），字形按排版框中心落在槽内。
        Check("命令图标槽取独立槽位令牌且字号仍为 18dp",
            controlRow is { } slotRow
            && Math.Abs(slotRow.IconFontSizeDp - DesignTokens.ToolbarCommandGlyphFontSize) < .01
            && Math.Abs(slotRow.IconSlotDp - DesignTokens.SettingsMobileCommandIconSlotSize) < .01
            && Math.Abs(slotRow.IconSlotPx - AndroidUiTheme.IconSlotPx(activity, DesignTokens.SettingsMobileCommandIconSlotSize)) <= 1,
            LayoutText(controlRow, $"slot={AndroidCommandIconView.SlotSizeDp}dp"));

        int realized = 0;
        bool everyIcon = true;
        for (int index = 0; index < hotkeys.Count; index++)
        {
            if (sheet.HotkeyRowLayoutForChecks(index) is not { } layout) continue;
            realized++;
            if (!layout.IconVisible) everyIcon = false;
        }
        Check("控制列表完整展示全部命令及图标", everyIcon && realized == hotkeys.Count, $"{realized}/{hotkeys.Count} 行已实现");

        // 连接外设时两行绑定完整显示，行高按内容增高。
        AndroidInputDevices.SetChecksOverride(true, false);
        await Task.Delay(350);
        var boundRow = sheet.HotkeyRowLayoutForChecks(0);
        Check("外设绑定行按标准行高增高且完整容纳绑定文本",
            boundRow is { } bound && bound.MinHeight == standardRow && bound.Height > standardRow
            && !bound.PrimaryChipEllipsized && !bound.SecondaryChipEllipsized,
            LayoutText(boundRow, $">{standardRow}px"));
        AndroidInputDevices.SetChecksOverride(null, null);
        await Task.Delay(250);
        }

        // SETTINGS-01：命令图标的墨迹证明（两种形态都跑）——把真实视图绘制结果与同一字号、无边界约束的参照字形
        // 按设计锚点（排版框中心）对齐比较；字形若被槽位裁切（含对称裁切）或按槽位缩小，四边余量、面积与
        // 逐像素覆盖都会与参照不一致。期望值全部按运行时 density 推导，因此同一口径可在不同密度档复核。
        foreach (var (label, glyph) in new[]
                 {
                     ("雾天增强", AndroidIcons.ForCommand("ToggleEnhance")),
                     ("评分 3 星", AndroidIcons.ForCommand("SetRating3")),
                 })
        {
            var (inkOk, inkDetail) = CommandIconInkForChecks(
                FindDescendant<AndroidCommandIconView>(sheet, view => view.Symbol == glyph),
                activity);
            Check($"命令图标墨迹完整未被裁切（{label}）", inkOk, inkDetail);
        }

        // 文件格式行：副标题（扩展名）完整显示，行高随多行内容增高。
        sheet.ShowPageForChecks("files");
        await Task.Delay(300);
        var formatRow = sheet.FormatRowLayoutForChecks(1);
        Check("文件格式行恢复标准行高且副标题完整",
            formatRow is { } format && format.MinHeight == standardRow && format.Height >= standardRow
            && format.SubtitleVisible && !format.TitleEllipsized && !format.SubtitleEllipsized,
            LayoutText(formatRow, $">={standardRow}px subtitle visible"));

        // SETTINGS-06：Android 自动管理缓存，文件页只显示「性能模式」，隐藏「缓存内存上限」与底部两行内存提示；
        // 共享模型仍维护只读诊断文本，且恒为常规级、不告警。
        var infoLabels = sheet.FileInfoLabelsForChecks;
        Check("移动端文件页隐藏底部内存提示行", infoLabels.Count == 0, $"count={infoLabels.Count}");
        Check("文件页显示性能模式入口且隐藏缓存上限",
            HasText(sheet, Strings.Settings.FilePerformanceMode)
            && !HasText(sheet, Strings.Settings.FileCacheMemory),
            $"hasPerfMode={HasText(sheet, Strings.Settings.FilePerformanceMode)} hasCacheMem={HasText(sheet, Strings.Settings.FileCacheMemory)}");

        var budgetLevel = sheet.Settings.PerformanceBudgetInfoLevel;
        var countLevel = sheet.Settings.BitmapCacheCountInfoLevel;
        Check("自动口径下内存提示不告警",
            !sheet.Settings.ShowsCacheLimits
            && budgetLevel == PerfInfoLevel.Normal && countLevel == PerfInfoLevel.Normal,
            $"showsCacheLimits={sheet.Settings.ShowsCacheLimits} perf={budgetLevel} cache={countLevel}");
        Check("提示语义色按级别接线",
            AndroidSettingsSheetView.LevelColorForChecks(PerfInfoLevel.Normal).ToArgb() == AndroidUiTheme.TextSecondary.ToArgb()
            && AndroidSettingsSheetView.LevelColorForChecks(PerfInfoLevel.Warning).ToArgb() == AndroidUiTheme.WarningText.ToArgb()
            && AndroidSettingsSheetView.LevelColorForChecks(PerfInfoLevel.Error).ToArgb() == AndroidUiTheme.ErrorText.ToArgb(),
            "常规=次要文字 / 警示=琥珀 / 错误=红");
        string budgetText = sheet.Settings.PerformanceBudgetInfo;
        string countText = sheet.Settings.BitmapCacheCountInfo;
        Check("内存提示为系统读数与两档张数",
            budgetText.Contains("系统内存") && budgetText.Contains("当前可用")
            && countText.Contains("适屏照片") && countText.Contains("3300") && countText.Contains("万像素照片")
            && !countText.Contains("最大") && !countText.Contains("缓存能力"),
            budgetText + " / " + countText);
        string infoText = budgetText + " / " + countText;
        Check("内存提示不再含 CPU 核数/预载需求/勾号",
            budgetText.Length > 0 && countText.Length > 0
            && !infoText.Contains("CPU") && !infoText.Contains("预载与对比") && !infoText.Contains("✓"),
            infoText);

        // EXIF 显示表：单行 48dp、勾选对齐，且不再有说明脚注。
        sheet.ShowPageForChecks("exif");
        await Task.Delay(300);
        var exifRatingSection = sheet.ExifRatingSectionForChecks;
        var exifDisplaySection = sheet.ExifDisplaySectionForChecks;
        Check("EXIF/星级页顶部无小标题星级区块在 EXIF 显示分组之前",
            exifRatingSection != null && exifDisplaySection != null
            && exifRatingSection.Top < exifDisplaySection.Top
            && sheet.ExifRatingSectionTitleForChecks() == string.Empty
            && HasText(exifRatingSection, Strings.Settings.ExifShowRating)
            && HasText(exifDisplaySection, Strings.Settings.ExifGroupTitle),
            $"ratingTop={exifRatingSection?.Top} displayTop={exifDisplaySection?.Top} ratingTitle=\"{sheet.ExifRatingSectionTitleForChecks()}\"");
        var exifRow = sheet.ExifRowLayoutForChecks(0);
        Check("EXIF 单行列表统一 48dp 最小行高",
            exifRow is { } exif && Math.Abs(exif.Height - compactRow) <= 1 && exif.MinHeight == compactRow,
            LayoutText(exifRow, $"{compactRow}px"));
        Check("EXIF 行勾选字形左缘对齐 16dp",
            exifRow is { } exifAlign && Math.Abs(exifAlign.CheckGlyphLeft - cardPadding) <= 1,
            LayoutText(exifRow, $"{cardPadding}px"));
        Check("EXIF 显示表无脚注", !HasText(sheet, "拖动手柄排序"), HasText(sheet, "拖动手柄排序") ? "仍有脚注" : "无脚注");

        // 控制表与 EXIF 表同一行结构，脚注同样删除。
        sheet.ShowPageForChecks("control");
        await Task.Delay(300);
        Check("控制表无脚注", !HasText(sheet, "拖动手柄排序"),
            HasText(sheet, "拖动手柄排序") ? "仍有脚注" : "无脚注");

        await CheckSheetGesturesAsync(sheet);
    }

    /// <summary>
    /// SETTINGS-04：向真实对话框窗口派发触摸，断言内容区上下滑只滚动内容、内容到顶下滑不收起，
    /// 最后从标题栏拖下关闭 sheet。
    /// </summary>
    /// <param name="sheet">当前设置 sheet。</param>
    private static async Task CheckSheetGesturesAsync(AndroidSettingsSheetView sheet)
    {
        var activity = _activity!;
        sheet.ShowPageForChecks("files");
        await Task.Delay(350);

        var dialog = AndroidNativeSettingsPresenter.CurrentDialog;
        var decor = dialog?.Window?.DecorView;
        var container = sheet.Parent as View;
        var scroll = sheet.ScrollHostForChecks;
        Check("设置内容区手势环境可读取",
            decor != null && container != null && scroll != null,
            $"decor={decor != null} container={container != null} scroll={scroll != null}");
        if (decor == null || container == null || scroll == null) return;
        BottomSheetBehavior? behavior = null;
        try
        {
            behavior = BottomSheetBehavior.From(container);
        }
        catch (Exception exception)
        {
            Check("设置 sheet 行为可读取", false, exception.Message);
            return;
        }
        if (behavior == null)
        {
            Check("设置 sheet 行为可读取", false, "behavior=null");
            return;
        }

        // SETTINGS-04：默认以半屏收起展示（不是先展开再闪回），内容高度仍是屏高 × 0.85。
        int screenHeight = activity.Resources?.DisplayMetrics?.HeightPixels ?? 0;
        var sheetParent = container.Parent as View;
        int peek = behavior.PeekHeight;
        int expectedPeek = (int)(screenHeight * DesignTokens.SettingsAndroidSheetPeekRatio);
        int expectedExpandedHeight = (int)(screenHeight * DesignTokens.SettingsAndroidSheetHeightRatio);
        int halfTolerance = Math.Max(2, (int)(screenHeight * .01));
        Check("设置 sheet 初始半屏收起",
            behavior.State == BottomSheetBehavior.StateCollapsed
            && Math.Abs(peek - expectedPeek) <= halfTolerance
            && sheetParent != null && Math.Abs(container.Top - (sheetParent.Height - peek)) <= halfTolerance,
            $"state={behavior.State} top={container.Top} parentHeight={sheetParent?.Height ?? -1}"
                + $" peek={peek} expectedTop={(sheetParent?.Height ?? 0) - peek}"
                + $" expectedPeek={expectedPeek} screen={screenHeight}");

        // SETTINGS-04：收起态内容布局只占可见的半屏，ScrollView 高度与可见区域一致；
        // 修复前内层仍按 85% 量测，底部内容落在屏外，真实上滑到末尾也看不到最后一项。
        int collapsedTop = container.Top;
        Check("收起态内容布局高度等于可见区域",
            SheetViewportMatches(sheet, container, scroll), SheetViewportText(sheet, container, scroll));
        var collapsedBounds = SheetScrollBounds(activity, decor, scroll);
        var collapsedGesture = await DragSheetToEndAsync(decor, scroll, collapsedBounds.X,
            collapsedBounds.Top, collapsedBounds.Bottom);
        Check("收起态真实上滑可到文件页末尾且最后一项完整可见",
            collapsedGesture.Ok && AndroidNativeSettingsPresenter.IsOpen
            && behavior.State == BottomSheetBehavior.StateCollapsed && Math.Abs(container.Top - collapsedTop) <= 1,
            collapsedGesture.Detail + $" state={behavior.State} top={container.Top}/{collapsedTop}"
                + $" open={AndroidNativeSettingsPresenter.IsOpen}");

        // 收起态的控制页 / EXIF 页：长表到末尾时最后一项仍完整落在可见滚动范围内。
        sheet.ShowPageForChecks("control");
        await Task.Delay(350);
        scroll.ScrollTo(0, 0);
        Check("收起态控制页内容高度等于可见区域",
            SheetViewportMatches(sheet, container, scroll), SheetViewportText(sheet, container, scroll));
        var controlTail = await ScrollSheetToEndAsync(scroll);
        Check("收起态控制页长表底部完整可见", controlTail.Ok, controlTail.Detail);

        sheet.ShowPageForChecks("exif");
        await Task.Delay(350);
        scroll.ScrollTo(0, 0);
        var exifTail = await ScrollSheetToEndAsync(scroll);
        Check("收起态 EXIF 页底部完整可见", exifTail.Ok, exifTail.Detail);

        sheet.ShowPageForChecks("files");
        await Task.Delay(350);
        scroll.FullScroll(FocusSearchDirection.Up);
        await Task.Delay(150);

        var header = sheet.HeaderForChecks;
        var headerLocation = new int[2];
        header.GetLocationInWindow(headerLocation);
        // 收起态从标题上拖：扩大到内容高度（屏高 × 0.85），不是直接关闭；拖动终点仍留在屏内。
        // 中途停住不抬起，先断言拖动中的内容高度已跟随当时的可见区域（不是只在动画结束后才修正）。
        float headerX = headerLocation[0] + header.Width / 2f;
        float headerY = headerLocation[1] + header.Height / 2f;
        float dragDistance = container.Height * .5f;
        long downTime = SystemClock.UptimeMillis();
        DispatchTouch(decor, MotionEventActions.Down, headerX, headerY, downTime, downTime);
        for (int step = 1; step <= 4; step++)
            DispatchTouch(decor, MotionEventActions.Move, headerX, headerY - dragDistance * step / 10f,
                downTime, downTime + step * 16);
        await Task.Delay(180);
        int expandedTopNow = sheetParent == null ? 0 : Math.Max(0, sheetParent.Height - container.Height);
        Check("拖动中内容高度跟随可见区域",
            container.Top < collapsedTop - 1 && container.Top > expandedTopNow + 1
            && SheetViewportMatches(sheet, container, scroll),
            $"top={container.Top} collapsedTop={collapsedTop} expandedTop={expandedTopNow} "
                + SheetViewportText(sheet, container, scroll));
        for (int step = 5; step <= 10; step++)
            DispatchTouch(decor, MotionEventActions.Move, headerX, headerY - dragDistance * step / 10f,
                downTime, downTime + step * 16);
        DispatchTouch(decor, MotionEventActions.Up, headerX, headerY - dragDistance,
            downTime, downTime + 11 * 16);
        await Task.Delay(900);
        int expandedTop = sheetParent == null ? 0 : Math.Max(0, sheetParent.Height - container.Height);
        Check("标题上拖扩大到原 85% 高度",
            behavior.State == BottomSheetBehavior.StateExpanded
            && Math.Abs(container.Height - expectedExpandedHeight) <= 2
            && Math.Abs(container.Top - expandedTop) <= 2
            && AndroidNativeSettingsPresenter.IsOpen,
            $"state={behavior.State} top={container.Top} expected={expandedTop}"
                + $" height={container.Height} expectedHeight={expectedExpandedHeight}"
                + $" headerY={headerLocation[1] + header.Height / 2f:0}"
                + $" open={AndroidNativeSettingsPresenter.IsOpen}");

        // SETTINGS-04：展开态内层高度回到 85% 内容高度，文件页末尾同样完整可见。
        Check("展开态内容布局高度等于可见区域",
            SheetViewportMatches(sheet, container, scroll), SheetViewportText(sheet, container, scroll));
        var expandedTail = await ScrollSheetToEndAsync(scroll);
        Check("展开态文件页末尾完整可见", expandedTail.Ok, expandedTail.Detail);

        bool scrollable = scroll.ChildCount > 0 && scroll.GetChildAt(0)!.Height > scroll.Height;
        await ResetSheetScrollAsync(scroll);
        var location = new int[2];
        scroll.GetLocationInWindow(location);
        // 只在滚动区可见范围内起手，事件从窗口根派发，走真实拦截链。
        int visibleTop = Math.Max(location[1], 0);
        int visibleBottom = Math.Min(location[1] + scroll.Height, decor.Height);
        float scrollCenterY = (visibleTop + visibleBottom) / 2f;
        // 落在卡片左侧的空白内边距上，避免子控件吃掉手势。
        float scrollX = location[0] + AndroidUiTheme.Dp(activity, 4);
        int topBefore = container.Top;
        int stateBefore = behavior.State;

        DispatchDrag(decor, scrollX, scrollCenterY, 0, -scroll.Height * .6f);
        await Task.Delay(450);
        Check("内容上滑只滚动内容不动 sheet",
            scrollable && scroll.ScrollY > 0 && behavior.State == stateBefore
            && Math.Abs(container.Top - topBefore) <= 1 && AndroidNativeSettingsPresenter.IsOpen,
            $"scrollable={scrollable} scrollY={scroll.ScrollY} state={behavior.State}/{stateBefore}"
                + $" top={container.Top}/{topBefore} open={AndroidNativeSettingsPresenter.IsOpen}");

        // 结束上一步可能仍在跑的惯性，再从顶端向下拖。
        await ResetSheetScrollAsync(scroll);
        int topAtRest = container.Top;
        int stateAtRest = behavior.State;
        DispatchDrag(decor, scrollX, visibleTop + (visibleBottom - visibleTop) * .2f, 0, scroll.Height * .7f);
        await Task.Delay(500);
        Check("内容已到顶下滑不收起 sheet",
            scroll.ScrollY == 0 && behavior.State == stateAtRest && Math.Abs(container.Top - topAtRest) <= 1
            && AndroidNativeSettingsPresenter.IsOpen,
            $"scrollY={scroll.ScrollY} state={behavior.State}/{stateAtRest}"
                + $" top={container.Top}/{topAtRest} open={AndroidNativeSettingsPresenter.IsOpen}");

        // 展开后再收起：内层高度回到半屏可见区域，文件页底部仍然完整可达。
        behavior.State = BottomSheetBehavior.StateCollapsed;
        await Task.Delay(800);
        int reCollapsedTop = sheetParent == null ? 0 : sheetParent.Height - peek;
        Check("重新收起后内容高度回到可见区域",
            behavior.State == BottomSheetBehavior.StateCollapsed
            && Math.Abs(container.Top - reCollapsedTop) <= 2
            && SheetViewportMatches(sheet, container, scroll),
            $"state={behavior.State} top={container.Top} expected={reCollapsedTop} "
                + SheetViewportText(sheet, container, scroll));
        var reCollapsedTail = await ScrollSheetToEndAsync(scroll);
        Check("重新收起后文件页底部仍完整可见", reCollapsedTail.Ok, reCollapsedTail.Detail);

        header.GetLocationInWindow(headerLocation);
        DispatchDrag(decor, headerLocation[0] + header.Width / 2f,
            headerLocation[1] + header.Height / 2f, 0, container.Height * .8f);
        await Task.Delay(1200);
        Check("标题栏拖下关闭 sheet", !AndroidNativeSettingsPresenter.IsOpen,
            AndroidNativeSettingsPresenter.IsOpen ? "仍打开" : "已关闭");
    }

    /// <summary>
    /// 半屏面板当前可见高度（px）：内容顶端到窗口可见底边（容器有底部 inset 内边距时一并扣除）。
    /// 收起、拖动、展开与窗口/insets 变化后，内层内容布局应当正好占这段高度。
    /// </summary>
    private static int SheetVisibleHeightPx(View content, View? container)
    {
        if (content.Height <= 0) return 0;
        int[] contentLocation = new int[2];
        content.GetLocationInWindow(contentLocation);
        int bottom = content.RootView?.Height ?? 0;
        if (container is { Height: > 0 })
        {
            int[] containerLocation = new int[2];
            container.GetLocationInWindow(containerLocation);
            int containerBottom = containerLocation[1] + container.Height - container.PaddingBottom;
            bottom = bottom > 0 ? Math.Min(bottom, containerBottom) : containerBottom;
        }
        // 浮层宿主（CoordinatorLayout）已按系统栏内缩，真正可用底边以宿主为准；
        // 只看窗口高度会把状态栏/导航栏占据的区域算进可见高度。
        if (container?.Parent is View host && host.Height > 0)
        {
            int[] hostLocation = new int[2];
            host.GetLocationInWindow(hostLocation);
            int hostBottom = hostLocation[1] + host.Height - host.PaddingBottom;
            bottom = bottom > 0 ? Math.Min(bottom, hostBottom) : hostBottom;
        }
        return Math.Clamp(bottom - contentLocation[1], 0, content.Height);
    }

    /// <summary>
    /// 半屏可见约束：内层根布局高度等于面板可见高度，ScrollView 正好填满根布局剩余区域，
    /// 且它的全局可见矩形未被屏外裁切。
    /// </summary>
    private static bool SheetViewportMatches(View content, View? container, View scroll)
    {
        int visible = SheetVisibleHeightPx(content, container);
        var root = content is ViewGroup contentGroup ? contentGroup.GetChildAt(0) : null;
        if (root == null || root.Height <= 0 || scroll.Height <= 0) return false;
        int expectedScroll = Math.Max(0, root.Height - scroll.Top);
        var rect = new Rect();
        bool fullyVisible = scroll.GetGlobalVisibleRect(rect)
            && rect.Width() == scroll.Width && rect.Height() == scroll.Height;
        int[] location = new int[2];
        scroll.GetLocationInWindow(location);
        int windowHeight = content.RootView?.Height ?? 0;
        bool onScreen = windowHeight > 0 && location[1] >= 0
            && location[1] + scroll.Height <= windowHeight;
        return Math.Abs(root.Height - visible) <= 1
            && Math.Abs(scroll.Height - expectedScroll) <= 1
            && fullyVisible && onScreen;
    }

    /// <summary>半屏可见约束的可读快照（报告用）。</summary>
    private static string SheetViewportText(View content, View? container, View scroll)
    {
        int visible = SheetVisibleHeightPx(content, container);
        var root = content is ViewGroup contentGroup ? contentGroup.GetChildAt(0) : null;
        var rect = new Rect();
        bool gotRect = scroll.GetGlobalVisibleRect(rect);
        int[] location = new int[2];
        scroll.GetLocationInWindow(location);
        int windowHeight = content.RootView?.Height ?? 0;
        return $"visible={visible} root={root?.Height ?? -1} scrollTop={scroll.Top}"
            + $" scrollHeight={scroll.Height} expectedScroll={Math.Max(0, (root?.Height ?? 0) - scroll.Top)}"
            + $" global={rect.Width()}x{rect.Height()}(ok={gotRect})"
            + $" screen={location[1]}..{location[1] + scroll.Height}/{windowHeight}";
    }

    /// <summary>滚动区在窗口内的真实可见起止与左侧空白起手点。</summary>
    private static (float X, int Top, int Bottom) SheetScrollBounds(Activity activity, View decor, View scroll)
    {
        int[] location = new int[2];
        scroll.GetLocationInWindow(location);
        int top = Math.Max(location[1], 0);
        int bottom = Math.Min(location[1] + scroll.Height, decor.Height);
        float x = location[0] + AndroidUiTheme.Dp(activity, 4);
        return (x, top, bottom);
    }

    /// <summary>把内容滚到末尾（FullScroll 真滚动路径），返回末尾项是否完整落在可见滚动范围内。</summary>
    private static async Task<(bool Ok, string Detail)> ScrollSheetToEndAsync(ScrollView scroll)
    {
        scroll.FullScroll(FocusSearchDirection.Down);
        await Task.Delay(250);
        int max = Math.Max(0, (scroll.GetChildAt(0)?.Height ?? 0) - scroll.Height);
        if (scroll.ScrollY < max - 2)
        {
            scroll.ScrollTo(0, max);
            await Task.Delay(120);
        }
        return SheetTail(scroll);
    }

    /// <summary>
    /// 在可见滚动区内派发真实单指上滑直到末尾（最多 24 轮，连续两轮无进展即停），
    /// 用来断言收起态手持手势也能看到最后一项。
    /// </summary>
    private static async Task<(bool Ok, string Detail)> DragSheetToEndAsync(
        View decor, ScrollView scroll, float x, int visibleTop, int visibleBottom)
    {
        int height = visibleBottom - visibleTop;
        int max = Math.Max(0, (scroll.GetChildAt(0)?.Height ?? 0) - scroll.Height);
        float startY = visibleTop + height * .75f;
        float distance = height * .6f;
        int previous = -1;
        int stagnant = 0;
        int rounds = 0;
        for (; rounds < 24 && scroll.ScrollY < max - 2 && stagnant < 2; rounds++)
        {
            DispatchDrag(decor, x, startY, 0, -distance);
            await Task.Delay(260);
            if (scroll.ScrollY <= previous + 2) stagnant++;
            else stagnant = 0;
            previous = scroll.ScrollY;
        }
        var tail = SheetTail(scroll);
        return (tail.Ok, $"{rounds} 次上滑 " + tail.Detail);
    }

    /// <summary>等惯性/平滑滚动结束后把内容复位到顶端；单次 ScrollTo 会被仍在跑的滚动继续推进。</summary>
    private static async Task ResetSheetScrollAsync(ScrollView scroll)
    {
        int stable = 0;
        for (int attempt = 0; attempt < 40 && stable < 2; attempt++)
        {
            scroll.ScrollTo(0, 0);
            await Task.Delay(50);
            if (scroll.ScrollY == 0) stable++;
            else stable = 0;
        }
    }

    /// <summary>末尾项完整性：滚动已到底，且最后一行条目的全局可见矩形等于自身（未被裁切）。</summary>
    private static (bool Ok, string Detail) SheetTail(ScrollView scroll)
    {
        if (scroll.GetChildAt(0) is not ViewGroup content || content.ChildCount == 0) return (false, "tail=null");
        var last = LastSheetItem(content, scroll.Height);
        var rect = new Rect();
        bool tailVisible = last != null && last.Height > 0 && last.GetGlobalVisibleRect(rect)
            && rect.Width() == last.Width && rect.Height() == last.Height;
        int max = Math.Max(0, content.Height - scroll.Height);
        bool atEnd = scroll.ScrollY >= max - 2;
        return (tailVisible && atEnd,
            $"scrollY={scroll.ScrollY} max={max} content={content.Height} viewport={scroll.Height}"
            + $" tail={last?.GetType().Name ?? "null"} tailH={last?.Height ?? -1}"
            + $" tailGlobal={rect.Width()}x{rect.Height()}"
            + $" atEnd={atEnd} tailVisible={tailVisible}");
    }

    /// <summary>最后一个能整体放进可见高度的条目：从内容末尾逐层下钻，跳过高于视口的分组容器。</summary>
    private static View? LastSheetItem(ViewGroup content, int viewport)
    {
        View? current = content;
        while (current is ViewGroup group && group.ChildCount > 0)
        {
            var last = group.GetChildAt(group.ChildCount - 1);
            if (last == null) return current;
            if (last.Height <= viewport || last is not ViewGroup lastGroup || lastGroup.ChildCount == 0)
                return last;
            current = last;
        }
        return current;
    }

    /// <summary>按命令 id 找快捷键行索引；找不到返回 -1。</summary>
    private static int HotkeyIndexOf(System.Collections.Generic.IReadOnlyList<PhotoViewer.ViewModels.Settings.SettingsViewModel.HotkeyItem> hotkeys, string command)
    {
        for (int index = 0; index < hotkeys.Count; index++)
            if (hotkeys[index].Command == command) return index;
        return -1;
    }

    /// <summary>视图树里是否有包含指定文本的可见文本行。</summary>
    private static bool HasText(View root, string text)
        => FindDescendant<TextView>(root, view => (view.Text ?? string.Empty).Contains(text, StringComparison.Ordinal)) != null;

    /// <summary>行布局快照的可读描述。</summary>
    private static string LayoutText(AndroidSettingsReorderList.RowLayoutSnapshot? layout, string expected)
        => layout is { } value
            ? $"h={value.Height} min={value.MinHeight} checkGlyphLeft={value.CheckGlyphLeft}"
                + $" checkHit={value.CheckHitWidth} icon={DescribeGlyph(value.IconSymbol)}"
                + $" font={value.IconTextSizePx:0.#}px"
                + $" slot={value.IconSlotPx:0}px/{value.IconSlotDp:0.#}dp"
                + $" axIgnored={value.IconIgnoredForAccessibility} subtitle={value.SubtitleVisible}"
                + $" ellipsize(t/s/c)={value.TitleEllipsized}/{value.SubtitleEllipsized}"
                + $"/{value.PrimaryChipEllipsized}/{value.SecondaryChipEllipsized} expected={expected}"
            : "row=null";

    /// <summary>
    /// 设置页命令图标的墨迹证明（SETTINGS-01）：把真实视图绘制结果与同一字号、无边界约束的参照字形
    /// 按设计锚点（排版框中心）比较，并核对字号是令牌 dp 的精确像素、槽位取独立槽位令牌。
    /// 期望值全部按运行时密度推导，不写死像素，因此在不同 density/fontScale 的设备上结论口径一致。
    /// </summary>
    /// <param name="icon">命令图标视图（未实现时为 null）。</param>
    /// <param name="activity">宿主 Activity。</param>
    /// <returns>是否一致与明细。</returns>
    private static (bool Ok, string Detail) CommandIconInkForChecks(AndroidCommandIconView? icon, Activity activity)
    {
        if (icon == null) return (false, "icon=null");
        if (icon.Width <= 0 || icon.Height <= 0) return (false, $"未布局 {icon.Width}x{icon.Height}");
        double density = AndroidUiTheme.Density(activity);
        float fontPx = AndroidUiTheme.Dp(activity, AndroidCommandIconView.GlyphSizeDp);
        int slotPx = AndroidUiTheme.IconSlotPx(activity, AndroidCommandIconView.SlotSizeDp);
        var product = AndroidGlyphProbe.Capture(icon.Width, icon.Height, icon.Draw);
        var reference = AndroidGlyphProbe.Reference(activity, icon.Symbol, solid: false, icon.GlyphTextSizePx);
        var (ok, note) = AndroidGlyphProbe.Compare(product, reference, icon.Width / 2f, icon.Height / 2f,
            new Rect(0, 0, icon.Width, icon.Height), icon.Width, icon.Height, density);
        bool metrics = Math.Abs(icon.GlyphTextSizePx - fontPx) <= .01
            && Math.Abs(icon.Width - slotPx) <= 1 && Math.Abs(icon.Height - slotPx) <= 1;
        return (metrics && ok, $"density={density:0.##} font={icon.GlyphTextSizePx:0.#}px expected={fontPx:0.#}px "
            + $"slot={icon.Width}x{icon.Height} expected={slotPx}px {note}");
    }

    /// <summary>向视图派发一段单指竖直拖动（DOWN → MOVE×steps → UP），走完整拦截链。</summary>
    private static void DispatchDrag(View target, float x, float y, float deltaX, float deltaY, int steps = 10)
    {
        long down = SystemClock.UptimeMillis();
        DispatchTouch(target, MotionEventActions.Down, x, y, down, down);
        for (int step = 1; step <= steps; step++)
        {
            DispatchTouch(target, MotionEventActions.Move, x + deltaX * step / steps, y + deltaY * step / steps,
                down, down + step * 16);
        }
        DispatchTouch(target, MotionEventActions.Up, x + deltaX, y + deltaY, down, down + (steps + 1) * 16);
    }

    private static void DispatchTouch(View target, MotionEventActions action, float x, float y,
        long downTime, long eventTime)
    {
        using var e = MotionEvent.Obtain(downTime, eventTime, action, x, y, 0)!;
        e.SetSource(InputSourceType.Touchscreen);
        target.DispatchTouchEvent(e);
    }
}
