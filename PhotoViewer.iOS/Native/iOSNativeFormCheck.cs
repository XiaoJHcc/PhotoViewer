using System.Diagnostics;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using UIKit;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 验收专用（非产品行为，测试钩子）：<c>--pv-native-form-check &lt;目录&gt;</c> 核对主屏形态骨架——
/// iPhone 竖屏与两种横屏刘海方向（真实 <c>RequestGeometryUpdate</c> 旋转）、iPad 四种布局模式与
/// 1/3、1/2、2/3 限宽分屏（舞台容器 + 紧凑尺寸类别覆盖），每个配置遍历栏位显隐组合（含分析栏的
/// 无 EXIF / 控制栏关闭 / 仅分析栏三态与手机 EXIF 开关），断言：
/// 形态判定、手机槽位与实际视图 frame、主图适应区内边距与满舞台、适应区与可见控件/栏背景不相交、
/// 按钮命中区、圆角与刘海安全区（贴角耳区按设计允许伸进刘海旁的显示区；横屏不为底部手势条保留安全区，
/// 贴角带下缘取该带位置上原生边距区域的圆角适应读数、不论大小都原样保留，上缘取安全区与圆角的较大者）、胶片条两端停靠与横屏滚动边缘效果、
/// 胶片条两档选档 / 带厚 / 可见容量（记录实际值，低于共享可见下限时按停止规则记 NOTE）与小档星级角标与抖动点、
/// 筛选与更多常驻（竖屏顶行耳区 vs 带 EXIF 的行位置；横屏恒为刘海侧列顶端合体组，胶片栏开关只收起列表、
/// 上下张与栏背景，header/nav/卡片外框同落 `FilmSideGeometry` 的内容末端，入口带为 header 实际 x + 整高），
/// 胶片条全高下穿与首末卡各停靠一次（横屏首卡停在 header 下缘加行内间距、末卡停在 nav 上缘或圆角带内缩行内间距），
/// EXIF 块（竖屏独立态复用栏底模糊、开启分析栏时仅叠浅白半透层，横屏无衬底固有项宽容器且只显示放得下的前几项、文字不出容器）、
/// 横屏控制栏（外缘工具区内边距、次序 EXIF→星级→可选命令、整组在可用纵向区间居中、星级封顶展开态固有长度、
/// EXIF 开关不改变列宽、几何与胶片栏/上下张/分析栏开关无关、显示评分关闭不留空槽并把长度释放给 EXIF）、
/// 横屏镜像、手机竖屏分析栏贴顶行（瓦片再下移一份行内间距、无分隔线）与
/// 胶片条直贴底行、手机横屏右栏单块连续材质（分析栏/EXIF 出现规则、控制栏关闭贴外缘、接缝归分析框末端）、
/// 宽形态工具区单背景与「分析 + 控制」连续并集（内部分隔线隐藏归零）、
/// 手机横屏分析瓦片到控制栏元素只留共享接缝、
/// 合体筛选组两段 + 三分组菜单 + 同源更多、宽形态左右布局栏位纵贯窗口（人工注入安全区纯几何 + 自身探针）、
/// 切换保持当前照片与缩放位置、放大后照片垫在栏位下方。带 <c>--pv-native-ui-snapshots</c> 时把阶段名写入
/// <c>Documents/PhotoViewer/native-ui-snapshot-stage.txt</c> 并停留供外部截图。
/// 需要与 <c>--pv-open &lt;同一目录&gt;</c> 一起使用；所有临时设置、栏位显隐、EXIF 开关、方向与覆盖在收尾还原。
/// 报告写 Documents/PhotoViewer/native-form-checks.txt，打印 <c>[NativeSmoke] PASS form (n checks)</c> / FAIL。
/// </summary>
internal static class iOSNativeFormCheck
{
    /// <summary>验收开关。</summary>
    private const string Switch = "--pv-native-form-check";
    /// <summary>截图检查点开关。</summary>
    private const string SnapshotsSwitch = "--pv-native-ui-snapshots";
    /// <summary>截图检查点停留时间（覆盖外部轮询与截图）。</summary>
    private static readonly TimeSpan StageHold = TimeSpan.FromMilliseconds(2500);
    /// <summary>几何比较允许误差（点）。</summary>
    private const double Tolerance = .5;
    /// <summary>交互控件最小命中边长（取共享玻璃按钮边长令牌）。</summary>
    private static readonly double HitSize = DesignTokens.ShellGlassButtonSize;

    /// <summary>配置类型：真实旋转、真实窗口布局模式、限宽分屏。</summary>
    private enum SetupKind
    {
        /// <summary>iPhone 真实旋转到指定方向。</summary>
        PhoneOrientation,
        /// <summary>iPad 真实窗口下的布局模式。</summary>
        LayoutMode,
        /// <summary>iPad 限宽舞台 + 紧凑尺寸类别模拟分屏。</summary>
        Split,
    }

    /// <summary>一个形态配置：名称、准备方式、目标方向/模式/宽度比例与期望形态。</summary>
    private sealed record Config(string Name, SetupKind Kind, UIInterfaceOrientationMask Mask, LayoutMode Mode,
        double StageFraction, ScreenForm Expected);

    /// <summary>一个栏位显隐组合：栏位开关、上下张、手机 EXIF 开关与"清空 EXIF 显示项"。</summary>
    private sealed record Combo(string Name, bool Film, bool Control, bool Analysis, bool ShowNavigation, bool Exif, bool NoExif,
        bool Rating = true);

    private static readonly Combo[] Combos =
    [
        new("no-rating", true, true, false, true, true, false, false),
        new("all", true, true, false, true, true, false),
        new("film-hidden", false, true, false, true, true, false),
        new("control-hidden", true, false, false, true, true, false),
        new("analysis-shown", true, true, true, true, true, false),
        new("analysis-no-exif", true, true, true, true, false, false),
        new("analysis-control-hidden", true, false, true, true, true, false),
        new("analysis-alone", false, false, true, true, false, false),
        new("no-navigation", true, true, false, false, true, false),
        new("no-exif", true, true, false, true, true, true),
        new("exif-hidden", true, true, false, true, false, false),
        new("all-hidden", false, false, false, true, false, false),
    ];

    private static readonly Combo ShownCombo = new("all-shown", true, true, true, true, true, false);

    /// <summary>iPhone 横屏刘海在左时的槽位与输入（供另一方向做镜像比对）。</summary>
    private static PhoneLayout? notchLeftSlots;
    private static PhoneLayoutInput? notchLeftInput;
    private static double notchLeftWidth;
    /// <summary>横屏控制栏的基准槽位（胶片栏、上下张与 EXIF 全开时），供各开关关闭态比对。</summary>
    private static PhoneLayout? controlColumnSlots;
    /// <summary>横屏关闭「显示评分」时的控制栏槽位，供显示评分时的 EXIF 容量对比。</summary>
    private static PhoneLayout? ratingHiddenSlots;
    /// <summary>横屏控制栏基准组合（胶片栏/上下张/EXIF 全开）的生效命令数，供开关关闭态比对。</summary>
    private static int controlColumnCommandCount;
    /// <summary>筛选菜单写回只做一次（其余组合只核对菜单结构）。</summary>
    private static bool filterMutationChecked;

    /// <summary>解析验收开关；命中即以给定目录启动异步核对。</summary>
    /// <param name="args">进程启动参数。</param>
    /// <param name="root">原生根控制器。</param>
    /// <param name="session">原生展示会话。</param>
    public static void MaybeStart(string[] args, iOSNativeRootViewController root, PhotoLoadSession session)
    {
        string? directory = null;
        for (int index = 0; index + 1 < args.Length; index++)
        {
            if (string.Equals(args[index], Switch, StringComparison.Ordinal)) directory = args[index + 1];
        }
        if (directory == null) return;
        bool snapshots = args.Contains(SnapshotsSwitch, StringComparer.Ordinal);
        _ = RunAsync(root, session, ResolveDocumentsPath(directory), snapshots);
    }

    /// <summary>相对路径按沙盒 Documents 解析（与壳层 --pv-open 同一口径）。</summary>
    /// <param name="path">绝对或相对路径。</param>
    /// <returns>绝对路径。</returns>
    private static string ResolveDocumentsPath(string path)
        => Path.IsPathRooted(path) ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), path);

    /// <summary>核对主流程：载入素材 → 逐配置/组合断言 → 截图检查点 → 收尾还原 → 落盘。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="session">原生展示会话。</param>
    /// <param name="directory">自有夹具目录（绝对路径）。</param>
    /// <param name="snapshots">是否写截图检查点并停留。</param>
    private static async Task RunAsync(iOSNativeRootViewController root, PhotoLoadSession session, string directory, bool snapshots)
    {
        var lines = new List<string>();
        string output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pikro");
        Directory.CreateDirectory(output);
        string report = Path.Combine(output, "native-form-checks.txt");
        AppSettings? settings = null;
        bool entryFilm = true, entryControl = true, entryAnalysis = false;
        bool entryExifVisible = true;
        var entryExif = new HashSet<string>(StringComparer.Ordinal);
        var entryOrientation = UIInterfaceOrientation.Unknown;
        var entrySort = SortMode.Name;
        var entryOrder = SortOrder.Ascending;
        IReadOnlySet<string> entryRatingFilter = new HashSet<string>(StringComparer.Ordinal);
        MainViewModel? main = null;
        try
        {
            main = iOSNativeShell.Main ?? throw new InvalidOperationException("原生壳主 VM 未就绪");
            await WaitAsync(() => root.ViewIfLoaded?.Window != null && root.Stage.Bounds.Width > 100 && root.Photo.Bounds.Width > 100, "主屏布局");
            string[] fixtures = Directory.GetFiles(directory, "*.jpg");
            if (fixtures.Length == 0) throw new InvalidOperationException($"形态验收需要至少一张自有夹具：{directory}");
            settings = main.Settings.CreateSnapshot();
            entryFilm = main.IsThumbnailViewVisible;
            entryControl = main.IsControlViewVisible;
            entryAnalysis = main.IsAnalysisViewVisible;
            entryExifVisible = main.IsExifViewVisible;
            // 默认以 EXIF 开关打开为核对态（竖屏顶行带 EXIF、横屏控制栏带 EXIF 列），收尾还原进入时的值。
            await UiDispatcher.InvokeAsync(() => main.IsExifViewVisible = true);
            foreach (var item in main.Settings.ExifDisplayItems)
                if (item.IsEnabled) entryExif.Add(item.PropertyName);
            // 进入时可能没有任何 EXIF 显示项（历史验收会话留下的隔离设置）：临时启用默认项核对 EXIF 列，
            // 收尾仍按进入时的真实状态还原。
            var workingExif = new HashSet<string>(entryExif, StringComparer.Ordinal);
            if (workingExif.Count == 0)
            {
                foreach (var field in SettingsCatalog.DefaultExifFields)
                    if (field.IsEnabled) workingExif.Add(field.Id);
            }
            entryOrientation = CurrentOrientation(root);
            entrySort = main.FileVM.FilterBar.SortMode;
            entryOrder = main.FileVM.FilterBar.SortOrder;
            entryRatingFilter = main.FileVM.FilterBar.SelectedRatingFilters;

            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            await WaitAsync(() => main.CurrentFile != null && session.Image != null, "首图解码");
            await SettleAsync(root);
            bool compactWindow = root.TraitCollection.HorizontalSizeClass == UIUserInterfaceSizeClass.Compact
                || root.TraitCollection.VerticalSizeClass == UIUserInterfaceSizeClass.Compact;
            bool phoneDevice = !root.SupportsWideLayout || compactWindow;
            lines.Add($"PASS 素材：{fixtures.Length} 张自有夹具（{directory}），设备={(root.SupportsWideLayout ? (compactWindow ? "Foldable(外屏)" : "iPad/Foldable(展开)") : "iPhone")}，" +
                $"窗口 {Size(root.View!.Bounds.Size)}，安全区 {Insets(root.View!.SafeAreaInsets)}，起始方向 {entryOrientation}");

            var configs = BuildConfigs(phoneDevice, (double)root.View!.Bounds.Width, (double)root.View!.Bounds.Height);
            foreach (var config in configs)
            {
                await ApplyConfigAsync(root, main, config);
                var bounds = root.View!.Bounds;
                bool autoHideHomeIndicator = root.PrefersHomeIndicatorAutoHidden;
                if (autoHideHomeIndicator != (bounds.Width > bounds.Height))
                    throw new InvalidOperationException($"{config.Name} Home 指示条的自动隐藏请求与窗口方向不符");
                lines.Add($"PASS {config.Name}：Home 指示条自动隐藏请求={autoHideHomeIndicator}");
                lines.Add($"PASS 配置 {config.Name}：形态 {root.Form}，窗口 {Size(root.Stage.Bounds.Size)}，" +
                    $"方向 {CurrentOrientation(root)}，刘海在左={root.NotchOnLeft}");
                if (root.Form != ScreenForm.Wide) await VerifyFilmTierAsync(root, main, config.Name, lines);
                if (root.Form == ScreenForm.PhoneLandscape)
                    await UiDispatcher.InvokeAsync(() => iOSNativeLayoutCheck.VerifyLandscapeCornerRegions(root, config.Name, lines));
                foreach (var combo in Combos)
                {
                    await ApplyComboAsync(root, main, combo, workingExif);
                    var scope = $"{config.Name}/{combo.Name}";
                    VerifyForm(root, config, scope);
                    VerifyGeometry(root, main, scope);
                    VerifyFilters(root, scope);
                    VerifyMenus(root, main, scope);
                    if (IsLandscapeForm(root) && combo.Control) VerifyControlBar(root, main, combo, scope);
                    if (config.Kind == SetupKind.Split && combo.Name == "all")
                        VerifySplitStage(root, config, scope);
                    lines.Add($"PASS {scope}：形态/槽位/避让/可见性/命中区/圆角安全区/胶片条两端/筛选与更多常驻/菜单结构通过" +
                        $"（胶片{OnOff(combo.Film)} 控制{OnOff(combo.Control)} 分析{OnOff(combo.Analysis)}" +
                        $"{(combo.ShowNavigation ? " 有导航" : " 无导航")} EXIF开关{OnOff(combo.Exif)}{(combo.NoExif ? " 无EXIF项" : "")}）");
                    if (snapshots && combo.Name == "all") await HoldAsync(config.Name, lines);
                    if (snapshots && root.Form == ScreenForm.Wide && combo.Name == "analysis-shown")
                    {
                        await UiDispatcher.InvokeAsync(() => { root.Photo.FitToView(); root.Photo.ZoomBy(4); });
                        await SettleAsync(root);
                        await HoldAsync("tool-region-" + config.Name, lines);
                        await UiDispatcher.InvokeAsync(() => root.Photo.FitToView());
                    }
                }
                if (config.Kind == SetupKind.PhoneOrientation && IsLandscapeForm(root))
                {
                    if (root.NotchOnLeft)
                    {
                        notchLeftSlots = root.PhoneSlots;
                        notchLeftInput = root.PhoneSlotsInput;
                        notchLeftWidth = root.Stage.Bounds.Width;
                        lines.Add($"PASS {config.Name}：记录刘海在左的槽位（宽 {notchLeftWidth:0.#}）供另一方向镜像比对");
                    }
                    else
                    {
                        VerifyMirror(root, config.Name, lines);
                    }
                }
            }

            await VerifySwitchKeepsPhotoAsync(root, main, configs);
            await VerifyZoomedAsync(root, lines);
            if (!filterMutationChecked) await VerifyFilterMutationAsync(root, main, lines);
            lines.AddRange(await iOSFilterMenuCheck.RunAsync(root, main));

            if (snapshots && phoneDevice) await CaptureStateShotsAsync(root, main, workingExif, lines);
            if (snapshots && phoneDevice) await CaptureZoomedShotAsync(root, main, workingExif, lines);

            await RestoreAsync(root, main, settings, entryFilm, entryControl, entryAnalysis, entryExifVisible, entryExif,
                entryOrientation, entrySort, entryOrder, entryRatingFilter);
            lines.Add("PASS 收尾还原：方向、舞台、尺寸类别覆盖、布局模式、栏位显隐、EXIF 开关、EXIF 显示项、筛选回到进入本检查时的状态");
            if (snapshots) await WriteStageAsync("done");
            await File.WriteAllLinesAsync(report, lines);
            Console.WriteLine($"[NativeSmoke] PASS form ({lines.Count} checks)");
        }
        catch (Exception exception)
        {
            lines.Add($"FAIL {exception}");
            if (snapshots) await WriteStageAsync("done");
            await File.WriteAllLinesAsync(report, lines);
            Console.Error.WriteLine("[NativeSmoke] FAIL form " + exception);
            if (main != null && settings != null)
            {
                try
                {
                    await RestoreAsync(root, main, settings, entryFilm, entryControl, entryAnalysis, entryExifVisible,
                        entryExif, entryOrientation, entrySort, entryOrder, entryRatingFilter);
                }
                catch (Exception restoreFailure)
                {
                    Console.Error.WriteLine("[NativeSmoke] form 还原失败 " + restoreFailure.Message);
                }
            }
        }
    }

    /// <summary>按当前设备给出配置清单：iPhone 三种方向；iPad/折叠屏展开态四种布局模式加三档限宽分屏。</summary>
    /// <param name="phoneDevice">是否仅手机形态或当前紧凑窗口。</param>
    /// <param name="windowWidth">当前窗口宽（用于推导全屏手机模式与限宽分屏的横竖方向）。</param>
    /// <param name="windowHeight">当前窗口高。</param>
    /// <returns>配置清单。</returns>
    private static Config[] BuildConfigs(bool phoneDevice, double windowWidth = 0, double windowHeight = 1)
    {
        ScreenForm PhoneFor(double fraction)
            => windowWidth * fraction > windowHeight ? ScreenForm.PhoneLandscape : ScreenForm.PhonePortrait;
        return phoneDevice
            ?
            [
                new("iphone-portrait", SetupKind.PhoneOrientation, UIInterfaceOrientationMask.Portrait, LayoutMode.Auto, 0, ScreenForm.PhonePortrait),
                new("iphone-landscape-notch-left", SetupKind.PhoneOrientation, UIInterfaceOrientationMask.LandscapeRight, LayoutMode.Auto, 0, ScreenForm.PhoneLandscape),
                new("iphone-landscape-notch-right", SetupKind.PhoneOrientation, UIInterfaceOrientationMask.LandscapeLeft, LayoutMode.Auto, 0, ScreenForm.PhoneLandscape),
            ]
            :
            [
                new("ipad-row", SetupKind.LayoutMode, default, LayoutMode.Row, 0, ScreenForm.Wide),
                new("ipad-col", SetupKind.LayoutMode, default, LayoutMode.Col, 0, ScreenForm.Wide),
                new("ipad-auto", SetupKind.LayoutMode, default, LayoutMode.Auto, 0, ScreenForm.Wide),
                new("ipad-phone", SetupKind.LayoutMode, default, LayoutMode.Phone, 0, PhoneFor(1)),
                new("ipad-split-1-3", SetupKind.Split, default, LayoutMode.Auto, 1.0 / 3, PhoneFor(1.0 / 3)),
                new("ipad-split-1-2", SetupKind.Split, default, LayoutMode.Auto, 0.5, PhoneFor(0.5)),
                new("ipad-split-2-3", SetupKind.Split, default, LayoutMode.Auto, 2.0 / 3, PhoneFor(2.0 / 3)),
            ];
    }

    /// <summary>应用一个配置：真实旋转、布局模式或限宽分屏，并等待形态与窗口到位。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="config">配置。</param>
    private static async Task ApplyConfigAsync(iOSNativeRootViewController root, MainViewModel main, Config config)
    {
        switch (config.Kind)
        {
            case SetupKind.PhoneOrientation:
                await UiDispatcher.InvokeAsync(() =>
                {
                    root.StageWidthFraction = null;
                    root.TraitOverrides.RemoveTrait<UITraitHorizontalSizeClass>();
                    main.Settings.LayoutMode = LayoutMode.Auto;
                    root.SupportedOrientationsOverride = config.Mask;
                    root.SetNeedsUpdateOfSupportedInterfaceOrientations();
                });
                await RequestOrientationAsync(root, config.Mask);
                break;
            case SetupKind.LayoutMode:
                await UiDispatcher.InvokeAsync(() =>
                {
                    root.StageWidthFraction = null;
                    root.TraitOverrides.RemoveTrait<UITraitHorizontalSizeClass>();
                    main.Settings.LayoutMode = config.Mode;
                });
                break;
            case SetupKind.Split:
                await UiDispatcher.InvokeAsync(() =>
                {
                    main.Settings.LayoutMode = LayoutMode.Auto;
                    root.StageWidthFraction = config.StageFraction;
                    root.TraitOverrides.HorizontalSizeClass = UIUserInterfaceSizeClass.Compact;
                });
                await WaitAsync(() =>
                {
                    double expected = (double)root.View!.Bounds.Width * config.StageFraction;
                    return Math.Abs((double)root.Stage.Bounds.Width - expected) <= 1;
                }, $"{config.Name} 舞台宽度");
                break;
        }
        await WaitAsync(() => root.Form == config.Expected,
            $"{config.Name} 期望形态 {config.Expected}，实际 {root.Form}（窗口 {Size(root.Stage.Bounds.Size)}，" +
            $"尺寸类别 {TraitSizes(root)}，布局模式 {main.Settings.LayoutMode}）");
        await SettleAsync(root);
    }

    /// <summary>请求系统旋转到指定方向并等待界面方向到位；超时把接受状态与实际方向写进失败原因。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="mask">目标方向掩码（单一方向）。</param>
    private static async Task RequestOrientationAsync(iOSNativeRootViewController root, UIInterfaceOrientationMask mask)
    {
        var expected = mask switch
        {
            UIInterfaceOrientationMask.Portrait => UIInterfaceOrientation.Portrait,
            UIInterfaceOrientationMask.LandscapeRight => UIInterfaceOrientation.LandscapeRight,
            UIInterfaceOrientationMask.LandscapeLeft => UIInterfaceOrientation.LandscapeLeft,
            _ => throw new InvalidOperationException($"形态验收只支持单一方向请求：{mask}"),
        };
        var scene = root.View!.Window?.WindowScene
            ?? throw new InvalidOperationException("主屏尚未连接到 window scene，无法请求旋转");
        bool accepted = false;
        string failure = "未收到回调";
        scene.RequestGeometryUpdate(new UIWindowSceneGeometryPreferencesIOS(mask), error =>
        {
            accepted = error == null;
            failure = error?.LocalizedDescription ?? string.Empty;
        });
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(100);
            if (CurrentOrientation(root) == expected) break;
        }
        var actual = CurrentOrientation(root);
        if (actual != expected)
        {
            throw new InvalidOperationException(
                $"方向切换超时：请求 {mask}，实际 {actual}（accepted={accepted}，error={failure}，" +
                $"窗口 {Size(root.View!.Bounds.Size)}，形态 {root.Form}）");
        }
        await SettleAsync(root);
    }

    /// <summary>应用一个栏位显隐组合（含手机 EXIF 开关与临时清空 EXIF 显示项）并等待布局落地。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="combo">组合。</param>
    /// <param name="entryExif">进入检查时启用的 EXIF 项。</param>
    private static async Task ApplyComboAsync(iOSNativeRootViewController root, MainViewModel main, Combo combo, HashSet<string> entryExif)
    {
        await UiDispatcher.InvokeAsync(() =>
        {
            main.Settings.ShowNavigationButtons = combo.ShowNavigation;
            main.Settings.ShowRating = combo.Rating;
            main.IsThumbnailViewVisible = combo.Film;
            main.IsControlViewVisible = combo.Control;
            main.IsAnalysisViewVisible = combo.Analysis;
            main.IsExifViewVisible = combo.Exif;
            foreach (var item in main.Settings.ExifDisplayItems)
            {
                bool enabled = !combo.NoExif && entryExif.Contains(item.PropertyName);
                if (item.IsEnabled != enabled) item.IsEnabled = enabled;
            }
            root.Photo.FitToView();
        });
        await WaitAsync(() =>
        {
            if (main.IsThumbnailViewVisible != combo.Film || main.IsControlViewVisible != combo.Control
                || main.IsAnalysisViewVisible != combo.Analysis || main.Settings.ShowNavigationButtons != combo.ShowNavigation
                || main.IsExifViewVisible != combo.Exif || main.Settings.ShowRating != combo.Rating)
                return false;
            if (combo.NoExif ? main.ControlVM.EnabledExifItems.Count != 0 : entryExif.Count > 0 && main.ControlVM.EnabledExifItems.Count == 0)
                return false;
            if (root.Form == ScreenForm.Wide)
                return root.FileBarView.Hidden == !combo.Film && root.ControlScroll.Hidden == !combo.Control
                    && root.AnalysisPane.Hidden == !combo.Analysis;
            return root.PhoneSlotsInput.FilmVisible == combo.Film && root.PhoneSlotsInput.ControlVisible == combo.Control
                && root.PhoneSlotsInput.AnalysisVisible == combo.Analysis
                && root.PhoneSlotsInput.ShowNavigation == combo.ShowNavigation
                && root.PhoneSlotsInput.ExifVisible == combo.Exif
                && root.AnalysisPane.Hidden == !combo.Analysis;
        }, "栏位显隐落地");
        await SettleAsync(root);
    }

    /// <summary>断言形态判定与配置期望一致，并核对手机槽位输入的方向分量。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="config">配置。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyForm(iOSNativeRootViewController root, Config config, string scope)
    {
        if (root.Form != config.Expected)
            throw new InvalidOperationException($"{scope} 形态判定 {root.Form} ≠ 期望 {config.Expected}");
        if (root.Form == ScreenForm.Wide) return;
        var input = root.PhoneSlotsInput;
        bool landscape = root.Form == ScreenForm.PhoneLandscape;
        if (input.Landscape != landscape)
            throw new InvalidOperationException($"{scope} 手机槽位输入排布 {input.Landscape} 与形态 {root.Form} 不符");
        if (input.NotchOnLeft != root.NotchOnLeft)
            throw new InvalidOperationException($"{scope} 槽位输入刘海方向 {input.NotchOnLeft} 与判定 {root.NotchOnLeft} 不符");
        if (landscape && root.NotchOnLeft != (CurrentOrientation(root) != UIInterfaceOrientation.LandscapeLeft))
            throw new InvalidOperationException(
                $"{scope} 刘海方向与界面方向不符：方向 {CurrentOrientation(root)}，刘海在左={root.NotchOnLeft}");
    }

    /// <summary>
    /// 手机形态胶片条两档（[FILM-05]）：按胶片条主轴长度复核共享选档、槽位输入里的带厚与可见容量（记录实际值），
    /// 首个可见卡片的 frame 尺寸等于该档卡片尺寸；小档卡片必须带星级角标与抖动点，0 星且无冲突时角标隐藏。
    /// 可见容量不足 5 张时按计划停止规则记 NOTE（配置、方向、窗口、主轴长度、容量与差值），不调整档位尺寸。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="scope">报告范围名。</param>
    /// <param name="lines">报告行。</param>
    private static async Task VerifyFilmTierAsync(iOSNativeRootViewController root, MainViewModel main, string scope,
        List<string> lines)
    {
        var film = root.Filmstrip;
        bool portrait = root.Form == ScreenForm.PhonePortrait;
        // 胶片条只在可见时跟随形态换轴与换档：上一条组合可能刚把胶片栏关掉，这里先恢复再核对。
        if (!main.IsThumbnailViewVisible)
        {
            await UiDispatcher.InvokeAsync(() => main.IsThumbnailViewVisible = true);
            await SettleAsync(root);
        }
        var stage = root.Stage.Bounds;
        double mainLength = portrait ? (double)stage.Width : (double)stage.Height;
        var tier = FilmCardGeometry.ResolveTier(mainLength, portrait);
        if (film.Tier != tier)
            throw new InvalidOperationException(
                $"{scope} 卡片档位 {film.Tier} 与共享选档 {tier} 不一致（胶片条主轴 {mainLength:0.##}）");
        if (film.Horizontal != portrait)
            throw new InvalidOperationException($"{scope} 胶片条轴向 {(film.Horizontal ? "横" : "纵")} 与形态 {root.Form} 不符");
        // 手机形态两侧各一份共享行内间距：带厚 = 卡片交叉轴长度 + 2 × shell.phone.rowInset。
        double band = FilmCardGeometry.BandThickness(tier, portrait, phone: true);
        if (Math.Abs((double)root.PhoneSlotsInput.FilmBand - band) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 槽位输入带厚 {root.PhoneSlotsInput.FilmBand:0.##} ≠ 手机带厚 {band:0.##}（{tier}）");
        int capacity = FilmCardGeometry.VisibleCapacity(mainLength, tier, portrait);
        bool enough = capacity >= FilmCardGeometry.MinVisible;
        if (!enough)
        {
            // 计划停止规则：某一配置放不下 5 张时记录设备/方向/主轴长度/容量/差值，不改档位尺寸。
            lines.Add(
                $"NOTE {scope} 胶片条可见容量 {capacity} 少于 {FilmCardGeometry.MinVisible} 张：窗口 {Size(stage.Size)}、" +
                $"{(portrait ? "竖屏" : "横屏")}、胶片条主轴 {mainLength:0.##}、{tier} 步长 {FilmCardGeometry.Step(tier, portrait):0.##}、" +
                $"差 {FilmCardGeometry.MinVisible * FilmCardGeometry.Step(tier, portrait) - mainLength:0.##} 点（按计划停止规则不改档位尺寸，留作者裁定）");
        }
        await SettleAsync(root);
        var collection = film.Collection;
        collection.LayoutIfNeeded();
        var visible = collection.IndexPathsForVisibleItems.Select(path => (int)path.Item).Order().ToArray();
        if (visible.Length == 0) throw new InvalidOperationException($"{scope} 胶片条没有可见卡片");
        int firstIndex = visible[0];
        double cardWidth = FilmCardGeometry.Width(tier), cardHeight = FilmCardGeometry.Height(tier);
        var frame = film.FrameAt(firstIndex)
            ?? throw new InvalidOperationException($"{scope} 首个可见卡片 {firstIndex} 缺少布局几何");
        if (Math.Abs((double)frame.Width - cardWidth) > Tolerance || Math.Abs((double)frame.Height - cardHeight) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 首个可见卡片尺寸 {Size(frame)} ≠ {tier} 档 {cardWidth:0.##}×{cardHeight:0.##}");
        if (Math.Abs((double)(portrait ? film.Frame.Height : film.Frame.Width) - band) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 胶片条交叉轴 {(portrait ? (double)film.Frame.Height : (double)film.Frame.Width):0.##} ≠ 带厚 {band:0.##}");
        // 卡片视图（复用池里可能还没建好）：等首个可见卡片的实例出现再核对档位内部视图。
        var deadline = DateTime.UtcNow.AddSeconds(5);
        iOSThumbnailCard? card;
        while ((card = film.CardAt(firstIndex)) == null)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{scope} 首个可见卡片视图未创建（索引 {firstIndex}）");
            await Task.Delay(25);
            collection.LayoutIfNeeded();
        }
        string detail;
        if (tier == FilmCardTier.Small)
        {
            // 逐个核对小档外观：角标/抖动点存在、六格星排隐藏、角标只在有星级或有冲突时可见。
            void RequireSmallLook(iOSThumbnailCard target, string where)
            {
                if (target.SmallRatingBadge.Superview == null || target.ShakeDot.Superview == null)
                    throw new InvalidOperationException($"{scope} {where} 未带星级角标与抖动点");
                if (target.StarViews.Any(star => !star.Hidden))
                    throw new InvalidOperationException($"{scope} {where} 仍显示六格星排");
                var bound = target.BoundFile ?? throw new InvalidOperationException($"{scope} {where} 未绑定照片");
                int rating = Math.Max(0, bound.Rating);
                bool visible = main.Settings.ShowRating && (rating > 0 || bound.HasRatingConflict);
                if (target.SmallRatingBadge.Hidden == visible)
                    throw new InvalidOperationException(
                        $"{scope} {where} 星级角标可见性不符：Hidden={target.SmallRatingBadge.Hidden}，星级 {bound.Rating}、冲突 {bound.HasRatingConflict}");
                if (target.SmallRatingWarning.Hidden == bound.HasRatingConflict
                    || target.SmallRatingStar.Hidden != (bound.HasRatingConflict || rating <= 0)
                    || target.SmallRatingDigit.Hidden != (rating <= 0))
                    throw new InvalidOperationException(
                        $"{scope} {where} 小档角标子元素显隐不符：warningHidden={target.SmallRatingWarning.Hidden} starHidden={target.SmallRatingStar.Hidden} digitHidden={target.SmallRatingDigit.Hidden}（星级 {rating}、冲突 {bound.HasRatingConflict}）");
                if (visible && Math.Abs((double)target.SmallRatingBadge.Frame.Height - DesignTokens.FilmCardSmallBadgeHeight) > Tolerance)
                    throw new InvalidOperationException($"{scope} {where} 星级角标高度 {target.SmallRatingBadge.Frame.Height} 不是 {DesignTokens.FilmCardSmallBadgeHeight:0.##} 点");
            }
            async Task<iOSThumbnailCard> WaitForIndexAsync(int index)
            {
                var watch = DateTime.UtcNow.AddSeconds(5);
                while (true)
                {
                    collection.LayoutIfNeeded();
                    if (film.CardAt(index) is { BoundFile: not null } created) return created;
                    if (DateTime.UtcNow > watch)
                        throw new TimeoutException($"{scope} 卡片视图未创建（索引 {index}）");
                    await Task.Delay(25);
                }
            }

            RequireSmallLook(card, $"首个可见卡片 {firstIndex}");
            bool sawZero = false;
            foreach (var index in visible)
            {
                if (film.CardAt(index) is not { BoundFile: { } bound } candidate) continue;
                RequireSmallLook(candidate, $"卡片 {index}");
                sawZero |= Math.Max(0, bound.Rating) == 0 && !bound.HasRatingConflict;
            }
            if (!sawZero)
            {
                // 可见范围里没有 0 星照片时滚到一张 0 星（无冲突）卡片上，明确观察"角标隐藏"。
                var files = main.FileVM.ThumbnailList.FilteredFiles;
                int zeroIndex = -1;
                for (int index = 0; index < files.Count; index++)
                {
                    if (files[index].Rating <= 0 && !files[index].HasRatingConflict) { zeroIndex = index; break; }
                }
                if (zeroIndex >= 0)
                {
                    collection.ScrollToItem(NSIndexPath.FromItemSection(zeroIndex, 0), UICollectionViewScrollPosition.None, false);
                    RequireSmallLook(await WaitForIndexAsync(zeroIndex), $"0 星卡片 {zeroIndex}");
                    sawZero = true;
                }
            }
            if (!sawZero) lines.Add($"NOTE {scope} 夹具内没有 0 星且无冲突的照片，未能观察小档角标隐藏");
            detail = sawZero
                ? $"小档 {DesignTokens.FilmCardSmallWidth:0.##}×{DesignTokens.FilmCardSmallHeight:0.##}，0 星时角标隐藏、抖动点存在"
                : $"小档 {DesignTokens.FilmCardSmallWidth:0.##}×{DesignTokens.FilmCardSmallHeight:0.##}，星级角标与抖动点可见";
        }
        else
        {
            if (!card.SmallRatingBadge.Hidden || !card.ShakeDot.Hidden)
                throw new InvalidOperationException($"{scope} 大档卡片显示了小档角标/抖动点");
            if (main.Settings.ShowRating && card.StarViews.All(star => star.Hidden))
                throw new InvalidOperationException($"{scope} 大档卡片显示评分时星排却全部隐藏");
            detail = $"大档 {DesignTokens.FilmCardWidth:0.##}×{DesignTokens.FilmCardHeight:0.##}，六格星排";
        }
        lines.Add($"PASS {scope} 胶片条：主轴 {mainLength:0.##} → {tier}（可见容量 {capacity}、带厚 {band:0.##}），" +
            $"首个可见卡片 {Size(frame)}、{detail}");
    }

    /// <summary>核对槽位/分区避让、主图满舞台、适应区不相交、命中区、圆角安全区与胶片条两端。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="combo">组合。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyGeometry(iOSNativeRootViewController root, MainViewModel main, string scope)
    {
        if (root.Form != ScreenForm.Wide)
        {
            VerifyPhoneGeometry(root, main, scope);
            VerifyCornerRegion(root, scope);
            VerifyFilmstripEdges(root, scope);
        }
        else
        {
            VerifyWideGeometry(root, main, scope);
        }
        VerifyFitPlacement(root, scope);
        VerifyFitAvoidance(root, scope);
        if (root.Form != ScreenForm.Wide) VerifyHitTargets(root, scope);
    }

    /// <summary>
    /// 手机形态：槽位与实际视图 frame 逐项一致、筛选/更多常驻与合体/单按钮切换、EXIF 块（项数、材质与整项裁剪）、
    /// 空槽位视图隐藏、槽位输入可复算、主图满舞台。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyPhoneGeometry(iOSNativeRootViewController root, MainViewModel main, string scope)
    {
        bool portrait = root.Form == ScreenForm.PhonePortrait;
        var slots = root.PhoneSlots;
        var recomputed = PhoneScreenLayout.Compute(root.PhoneSlotsInput);
        if (recomputed != slots)
            throw new InvalidOperationException($"{scope} 槽位输入复算结果与最近一次布局不一致");
        if (root.Photo.Frame != root.Stage.Bounds)
            throw new InvalidOperationException($"{scope} 主图视图未铺满舞台：{CGRect(root.Photo.Frame)} vs {CGRect(root.Stage.Bounds)}");
        var bars = root.PhoneBarBackgrounds;
        // 筛选与更多常驻：横屏恒为同一合体组的两段（胶片栏开关只收起列表与上下张），竖屏为顶行/耳区的圆按钮。
        bool group = !portrait && Has(slots.FilterMoreGroup);
        var entries = new (string Name, LayoutRect Slot, UIView View)[]
        {
            ("Filter", slots.Filter, group ? root.PhoneFilterSegment : root.PhoneFilterGlass),
            ("More", slots.More, group ? root.PhoneMoreSegment : root.PhoneMoreButton),
            ("FilterMoreGroup", slots.FilterMoreGroup, root.PhoneFilterMoreGroup),
            ("Exif", slots.Exif, root.PhoneExifBlock),
            ("Navigation", slots.Navigation, root.PhoneNavigationGroup),
            ("Rating", slots.Rating, root.PhoneRatingControl),
            ("Commands", slots.Commands, root.PhoneCommandsGroup),
            ("Filmstrip", slots.Filmstrip, root.Filmstrip),
            ("Analysis", slots.Analysis, root.AnalysisPane),
            ("TopBar", slots.TopBar, bars.Top),
            ("BottomBar", slots.BottomBar, bars.Bottom),
            ("LeadingBar", slots.LeadingBar, bars.Leading),
            ("TrailingBar", slots.TrailingBar, bars.Trailing),
        };
        foreach (var (name, slot, view) in entries)
        {
            bool has = Has(slot);
            if (view.Hidden == has)
                throw new InvalidOperationException($"{scope} {name} 可见性不符：Hidden={view.Hidden}，槽位={Rect(slot)}");
            if (!has) continue;
            var actual = FrameInStage(root, view);
            if (Math.Abs((double)actual.X - slot.X) > Tolerance || Math.Abs((double)actual.Y - slot.Y) > Tolerance
                || Math.Abs((double)actual.Width - slot.Width) > Tolerance || Math.Abs((double)actual.Height - slot.Height) > Tolerance)
                throw new InvalidOperationException($"{scope} {name} frame {CGRect(actual)} 与槽位 {Rect(slot)} 不一致");
        }
        // 合体模式下两个独立圆按钮隐藏、合体组与两段都可见；竖屏只有圆按钮。
        if (group)
        {
            if (!root.PhoneFilterGlass.Hidden || !root.PhoneMoreButton.Hidden)
                throw new InvalidOperationException($"{scope} 横屏合体模式下仍显示独立筛选/更多圆按钮");
            if (root.PhoneFilterMoreGroup.Hidden || root.PhoneFilterSegment.Hidden || root.PhoneMoreSegment.Hidden)
                throw new InvalidOperationException($"{scope} 横屏合体组或两段被隐藏（胶片栏开关不应拆分入口组）");
        }
        else
        {
            if (!root.PhoneFilterMoreGroup.Hidden || !root.PhoneFilterSegment.Hidden || !root.PhoneMoreSegment.Hidden)
                throw new InvalidOperationException($"{scope} 合体按钮隐藏时其容器或段仍可见");
            if (root.PhoneFilterGlass.Hidden || root.PhoneFilterButton.Hidden || root.PhoneMoreButton.Hidden)
                throw new InvalidOperationException($"{scope} 筛选/更多未常驻");
            if (!ReferenceEquals(root.PhoneFilterButton.Superview, root.PhoneFilterGlass.ContentView)
                || FrameInStage(root, root.PhoneFilterButton) != FrameInStage(root, root.PhoneFilterGlass))
                throw new InvalidOperationException($"{scope} 筛选圆按钮未覆盖外层玻璃槽位");
        }

        VerifyPhoneCommands(root, main, slots, scope);

        // 分析栏、控制栏与手机右栏共用同一个工具区宿主：背景几何恒为共享槽位的分析/控制并集，不随显隐变化。
        if (!ReferenceEquals(root.ToolBackgroundView, root.ControlBackgroundView)
            || !ReferenceEquals(root.AnalysisBarBackground, root.ToolBackgroundView)
            || !ReferenceEquals(bars.Trailing, root.ToolBackgroundView))
            throw new InvalidOperationException($"{scope} 分析栏背景/控制栏背景/手机右栏背景不是同一个工具区宿主");
        if (portrait && !root.ToolBackgroundView.Hidden)
            throw new InvalidOperationException($"{scope} 竖屏没有工具区右栏时仍显示工具区背景");
        if (!main.Settings.ShowRating && (Has(slots.Rating) || !root.PhoneRatingControl.Hidden))
            throw new InvalidOperationException(
                $"{scope} 显示评分关闭后仍保留评分槽 {Rect(slots.Rating)}（Hidden={root.PhoneRatingControl.Hidden}）");
        if (portrait) VerifyPortraitComposition(root, scope);
        else
        {
            VerifyLandscapeColumn(root);
            VerifyTrailingColumn(root, scope);
            VerifyLandscapeSafeArea(root, scope);
        }

        VerifyPhoneExif(root, main, slots, portrait, scope);
    }

    /// <summary>
    /// 手机可选命令组（SHELL-08／SHELL-09／TOOLBAR-04）：生效项来自共享 <see cref="PhoneControlCommands.Resolve"/>，
    /// 零项整组隐藏、一项为圆形、两至三项共用胶囊；竖屏从左到右、横屏从上到下，每段为 <c>shell.phone.command.size</c> 见方，
    /// 按钮实例集合与顺序和共享解析一致，有照片时全部可执行。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="slots">当前手机槽位。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyPhoneCommands(iOSNativeRootViewController root, MainViewModel main, PhoneLayout slots, string scope)
    {
        var input = root.PhoneSlotsInput;
        var expected = PhoneControlCommands.Resolve(
            main.ControlVM.EnabledControls.Select(hotkey => hotkey.Command), input.ShowNavigation);
        if (input.CommandCount != expected.Length)
            throw new InvalidOperationException(
                $"{scope} 槽位输入命令数 {input.CommandCount} ≠ 共享生效命令 {expected.Length}");
        var bar = root.PhoneCommandsGroup;
        // 可选命令属于控制栏：控制栏隐藏时整组随栏位收起，即使设置里仍有勾选命令。
        if (!input.ControlVisible)
        {
            if (Has(slots.Commands) || !bar.Hidden)
                throw new InvalidOperationException(
                    $"{scope} 控制栏关闭时仍显示可选命令：槽位 {Rect(slots.Commands)}，Hidden={bar.Hidden}");
            return;
        }
        if (expected.Length == 0)
        {
            if (Has(slots.Commands) || !bar.Hidden || bar.Buttons.Count != 0 || bar.Commands.Count != 0)
                throw new InvalidOperationException(
                    $"{scope} 零项命令仍保留槽位或按钮：槽位 {Rect(slots.Commands)}，按钮 {bar.Buttons.Count}");
            return;
        }
        if (bar.Hidden)
            throw new InvalidOperationException($"{scope} 有 {expected.Length} 项生效命令却隐藏了命令组");
        if (bar.Buttons.Count != expected.Length || bar.Commands.Count != expected.Length)
            throw new InvalidOperationException(
                $"{scope} 命令按钮 {bar.Buttons.Count} 个 ≠ 生效命令 {expected.Length} 项");
        double size = input.CommandButtonSize;
        bool portrait = root.Form == ScreenForm.PhonePortrait;
        double mainLength = portrait ? slots.Commands.Width : slots.Commands.Height;
        if (Math.Abs(mainLength - expected.Length * size) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 命令组主轴 {mainLength:0.#} ≠ {expected.Length} × {size:0.#}");
        for (int index = 0; index < expected.Length; index++)
        {
            if (!bar.Commands.TryGetValue(expected[index], out var button)
                || !ReferenceEquals(button, bar.Buttons[index]))
                throw new InvalidOperationException(
                    $"{scope} 第 {index + 1} 段不是共享生效命令 {expected[index]}");
            if (!IsVisible(root, button) || button.Hidden)
                throw new InvalidOperationException($"{scope} 命令 {expected[index]} 不可见");
            if (string.IsNullOrEmpty(button.AccessibilityLabel))
                throw new InvalidOperationException($"{scope} 命令 {expected[index]} 缺少读屏名称");
            if (main.CurrentFile != null && !button.Enabled)
                throw new InvalidOperationException($"{scope} 有当前照片时命令 {expected[index]} 仍被禁用");
            var frame = FrameInStage(root, button);
            double expectedX = portrait ? (double)slots.Commands.X + index * size : (double)slots.Commands.X;
            double expectedY = portrait ? (double)slots.Commands.Y : (double)slots.Commands.Y + index * size;
            if (Math.Abs((double)frame.X - expectedX) > Tolerance || Math.Abs((double)frame.Y - expectedY) > Tolerance
                || Math.Abs((double)frame.Width - size) > Tolerance || Math.Abs((double)frame.Height - size) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 命令 {expected[index]} 段 {CGRect(frame)} 未按 {size:0.#} 见方沿{(portrait ? "横" : "纵")}向并列");
        }
    }

    /// <summary>
    /// 手机竖屏构图：分析栏紧接顶行（<c>analysis.Y = rowBottom</c>），瓦片再下移一份行内间距、
    /// 不画朝主图一侧的分隔线，交叉轴 = 瓦片边长 + 2 × 行内间距；胶片条下端直接贴底行（不多留一份行内间距），
    /// 两端内容留白恒为同一份行内间距，底栏背景从胶片条上缘铺到窗口底边。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyPortraitComposition(iOSNativeRootViewController root, string scope)
    {
        var slots = root.PhoneSlots;
        var input = root.PhoneSlotsInput;
        double inset = input.RowInset;
        double stageHeight = (double)root.Stage.Bounds.Height;
        double columnLeft = Math.Max(input.Safe.Left, input.ControlBand.Left) + input.EdgeMargin;
        double columnRight = input.Width - Math.Max(input.Safe.Right, input.ControlBand.Right) - input.EdgeMargin;
        double bottomGap = Math.Max(
            Math.Max(input.Safe.Bottom - inset, Math.Min(columnLeft, input.Width - columnRight)), inset);
        double bottomTop = input.Height - bottomGap - input.ButtonSize;
        if (Has(slots.Analysis))
        {
            double rowBottom = PhoneScreenLayout.TopRowY(in input) + input.ButtonSize;
            if (Math.Abs(slots.Analysis.Y - rowBottom) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏分析栏未紧接顶行：Y {slots.Analysis.Y:0.##} ≠ 顶行下缘 {rowBottom:0.##}");
            if (!root.AnalysisPane.PhonePortrait)
                throw new InvalidOperationException($"{scope} 竖屏分析栏未切到手机竖屏构图（PhonePortrait=false）");
            if (root.AnalysisPane.DividerVisible)
                throw new InvalidOperationException($"{scope} 竖屏分析栏仍绘制朝主图一侧的分隔线");
            double roughCross = AnalysisPanelGeometry.TileSize(
                Math.Max(1, input.Width - input.Safe.Left - input.Safe.Right), root.AnalysisPane.TileCount, input.RowInset)
                + DesignTokens.ShellPhoneRowInset * 2;
            var (anOccLeft, anOccRight) = OcclusionAvoidance.AlongHorizontalBand(
                rowBottom, roughCross, input.Width, root.ActiveOcclusions);
            double analysisMain = Math.Max(1, input.Width - Math.Max(input.Safe.Left, anOccLeft) - Math.Max(input.Safe.Right, anOccRight));
            double expectedCross = AnalysisPanelGeometry.TileSize(analysisMain, root.AnalysisPane.TileCount, input.RowInset)
                + DesignTokens.ShellPhoneRowInset * 2;
            if (Math.Abs(slots.Analysis.Height - expectedCross) > Tolerance
                || Math.Abs(input.AnalysisCross - expectedCross) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏分析栏交叉轴 {slots.Analysis.Height:0.##} ≠ 瓦片边长 + 2 × 行内间距 {expectedCross:0.##}");
            var tiles = root.AnalysisPane.TileViews;
            if (tiles.Count == 0) throw new InvalidOperationException($"{scope} 竖屏分析栏没有瓦片");
            foreach (var tile in tiles)
            {
                double top = (double)slots.Analysis.Y + (double)tile.Frame.Y;
                if (Math.Abs(top - rowBottom - DesignTokens.ShellPhoneRowInset) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 竖屏分析瓦片未在顶行下方留一份行内间距：瓦片上缘 {top:0.##} ≠ 顶行下缘 {rowBottom:0.##} + {DesignTokens.ShellPhoneRowInset:0.##}");
            }
            if (Has(slots.Exif) && Math.Abs(slots.Exif.MaxY - rowBottom) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏 EXIF 块下缘 {slots.Exif.MaxY:0.##} 未与顶行下缘 {rowBottom:0.##} 齐平（瓦片到 EXIF 的间距应为一份行内间距）");
        }
        if (Has(slots.Filmstrip))
        {
            double expectedBottom = input.ControlVisible ? bottomTop : bottomTop + input.ButtonSize;
            if (Math.Abs(slots.Filmstrip.MaxY - expectedBottom) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏胶片条下缘 {slots.Filmstrip.MaxY:0.##} ≠ 底行上缘 {expectedBottom:0.##}（胶片条与底行之间只留同一份行内间距）");
            if (!Has(slots.BottomBar) || Math.Abs(slots.BottomBar.Y - slots.Filmstrip.Y) > Tolerance
                || Math.Abs(slots.BottomBar.MaxY - stageHeight) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏底栏背景未从胶片条上缘铺到窗口底边：{Rect(slots.BottomBar)} / 胶片条 {Rect(slots.Filmstrip)}");
            var padding = slots.FilmstripPadding;
            if (Math.Abs(padding.Left - inset) > Tolerance || Math.Abs(padding.Right - inset) > Tolerance
                || Math.Abs(padding.Top) > Tolerance || Math.Abs(padding.Bottom) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏胶片条两端留白 {padding} 不是同一份行内间距 {inset:0.##}");
        }
    }

    /// <summary>
    /// 手机横屏刘海侧列：<see cref="FilmSideGeometry.Measure"/> 给出的内容末端同时是 header（筛选/更多合体组）、
    /// 上下张与卡片外框的右缘锚点——三者同线，不是各自居中；上缘入口带 + 10、下缘圆角带 + 10（无上下张时）。
    /// 入口组常驻：胶片栏关闭只收起列表、上下张与刘海侧栏背景，header 原位裸浮、不拆耳区。
    /// 左向结果先归一到「刘海在左」再核对。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    private static void VerifyLandscapeColumn(iOSNativeRootViewController root)
    {
        var input = root.PhoneSlotsInput;
        var slots = root.PhoneSlots;
        double width = (double)root.Stage.Bounds.Width;
        double height = (double)root.Stage.Bounds.Height;
        LayoutRect Canonical(LayoutRect rect) => input.NotchOnLeft || !Has(rect)
            ? rect
            : new LayoutRect(width - rect.MaxX, rect.Y, rect.Width, rect.Height);
        double leadingSafe = input.NotchOnLeft ? input.Safe.Left : input.Safe.Right;
        var column = FilmSideGeometry.Measure(leadingSafe, input.FilmBand, input.FilmOuterPad, input.FilmOuterPad,
            input.ButtonSize * 2, input.RowInset);
        var group = Canonical(slots.FilterMoreGroup);
        if (!Has(group))
            throw new InvalidOperationException("横屏筛选/更多合体组缺失（胶片栏开关只收起列表，不应拆分入口组）");
        if (Math.Abs(group.MaxX - column.ContentTrailing) > Tolerance
            || Math.Abs(group.Width - input.ButtonSize * 2) > Tolerance
            || Math.Abs(group.Y - (Math.Max(input.Safe.Top, input.LeadBand.Top) + ToolRegionGeometry.PhonePadding)) > Tolerance)
            throw new InvalidOperationException(
                $"横屏 header {Rect(group)} 未与内容末端 {column.ContentTrailing:0.#} 右对齐或未停在入口带 + {ToolRegionGeometry.PhonePadding:0.#}");
        double bottomDock = height - Math.Max(input.Safe.Bottom, input.LeadBand.Bottom) - ToolRegionGeometry.PhonePadding;
        var navigation = Canonical(slots.Navigation);
        bool expectNavigation = input.FilmVisible && input.ShowNavigation;
        if (Has(navigation) != expectNavigation)
            throw new InvalidOperationException(
                $"横屏上下张可见性 {Has(navigation)} 与「胶片栏 {input.FilmVisible} 且显示上下张 {input.ShowNavigation}」不符");
        if (expectNavigation && (Math.Abs(navigation.MaxX - column.ContentTrailing) > Tolerance
            || Math.Abs(navigation.MaxY - bottomDock) > Tolerance))
            throw new InvalidOperationException(
                $"横屏上下张 {Rect(navigation)} 未与 header 同线或未停在圆角带 + {ToolRegionGeometry.PhonePadding:0.#}");
        if (!input.FilmVisible)
        {
            if (Has(slots.Filmstrip) || Has(slots.Navigation) || Has(slots.LeadingBar))
                throw new InvalidOperationException(
                    $"胶片栏关闭后仍保留列表/上下张/刘海侧栏背景：{Rect(slots.Filmstrip)} / {Rect(slots.Navigation)} / {Rect(slots.LeadingBar)}");
        }
    }

    /// <summary>
    /// 手机横屏右侧栏：只由一块连续系统材质（<c>TrailingBar</c>）承载分析栏与控制栏——
    /// 有分析栏或实际 EXIF 时从最内侧栏缘一直铺到窗口外缘、上下贯通，两者都没有时透明；
    /// 控制栏关闭时分析栏直接贴窗口外缘，不为已隐藏的控制栏或下巴侧对称安全内缩留空。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyTrailingColumn(iOSNativeRootViewController root, string scope)
    {
        var slots = root.PhoneSlots;
        var input = root.PhoneSlotsInput;
        double stageWidth = (double)root.Stage.Bounds.Width;
        double stageHeight = (double)root.Stage.Bounds.Height;
        LayoutRect Canonical(LayoutRect rect) => input.NotchOnLeft || !Has(rect)
            ? rect : new LayoutRect(stageWidth - rect.MaxX, rect.Y, rect.Width, rect.Height);
        slots = slots with { Analysis = Canonical(slots.Analysis), Exif = Canonical(slots.Exif),
            TrailingBar = Canonical(slots.TrailingBar) };
        bool analysis = Has(slots.Analysis);
        bool exif = Has(slots.Exif);
        var trailing = slots.TrailingBar;
        if (analysis || exif)
        {
            if (!Has(trailing))
                throw new InvalidOperationException(
                    $"{scope} 右栏有分析栏/EXIF 却没有连续材质：分析={analysis}，EXIF={exif}");
            if (Math.Abs(trailing.Y) > Tolerance || Math.Abs(trailing.Height - stageHeight) > Tolerance)
                throw new InvalidOperationException($"{scope} 右栏材质未上下贯通：{Rect(trailing)}");
            if (Math.Abs(trailing.MaxX - stageWidth) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 右栏材质未铺到窗口外缘：末端 {trailing.MaxX:0.##} ≠ {stageWidth:0.##}");
            double controlEdge = stageWidth - PhoneScreenLayout.ControlStripWidth(input with { AnalysisVisible = analysis });
            double expectedLeft = analysis ? slots.Analysis.X : controlEdge;
            if (Math.Abs(trailing.X - expectedLeft) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 右栏材质左缘 {trailing.X:0.##} ≠ 工具区最内侧栏缘 {expectedLeft:0.##}（分析={analysis}，EXIF={exif}）");
            // 分析框右缘与控制区前缘相接，接缝归分析框末端。
            if (analysis && input.ControlVisible
                && Math.Abs(slots.Analysis.MaxX - controlEdge) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 分析框末端 {slots.Analysis.MaxX:0.##} 未与控制区前缘 {controlEdge:0.##} 相接（不应重叠或留缝）");
            if (input.ControlVisible)
            {
                // 控制内容外缘取最靠窗口缘的可见行：可选命令组在末端，其次星级；两者都没有时 EXIF 单独居中，不核对外缘。
                var outer = Has(slots.Commands) ? slots.Commands : Has(slots.Rating) ? slots.Rating : default;
                if (Has(outer))
                {
                    double contentOuter = input.NotchOnLeft ? stageWidth - outer.MaxX : outer.X;
                    if (Math.Abs(contentOuter - ToolRegionGeometry.PhonePadding) > Tolerance)
                        throw new InvalidOperationException(
                            $"{scope} 控制内容外缘距窗口缘 {contentOuter:0.##} ≠ 工具区内边距 {ToolRegionGeometry.PhonePadding:0.##}");
                }
            }
            if (analysis && !input.ControlVisible)
            {
                if (Math.Abs(slots.Analysis.MaxX - stageWidth) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 控制栏关闭时分析栏未贴窗口外缘：末端 {slots.Analysis.MaxX:0.##} ≠ {stageWidth:0.##}（不应扣对称安全内缩）");
            }
            if (analysis && root.AnalysisPane.PhonePortrait)
                throw new InvalidOperationException($"{scope} 横屏分析栏仍按竖屏构图（PhonePortrait=true）");
            if (analysis && !root.AnalysisPane.DividerVisible)
                throw new InvalidOperationException($"{scope} 横屏分析栏缺少朝主图一侧的分隔线");
            if (analysis) VerifyLandscapeAnalysisColumn(root, input, slots, scope);
        }
        else
        {
            if (Has(trailing))
                throw new InvalidOperationException(
                    $"{scope} 既无分析栏也无 EXIF 时右栏仍有材质：{Rect(trailing)}（应透明）");
        }
    }

    /// <summary>
    /// 手机横屏安全区口径（SHELL-01／SHELL-10）：布局安全区去掉底部 Home 指示条；贴角带的下缘取该带位置上
    /// <b>原生圆角适应的独立读数</b>（iOS 26 <c>marginsLayoutRegionWithCornerAdaptation:</c>，探针边距归零且不从
    /// 安全区补边距），因此手势条余量与屏幕圆角在安全区内按并集合并，无需相减或阈值判断：圆角读数不论比
    /// 手势条余量大还是小都原样进入几何。上缘取安全区探测与圆角适应的较大者。
    /// 刘海侧的上下张因此不随手势条内缩上移，真实圆角仍推动控制列。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyLandscapeSafeArea(iOSNativeRootViewController root, string scope)
    {
        var input = root.PhoneSlotsInput;
        var stage = root.Stage.Bounds;
        if (Math.Abs((double)input.Safe.Bottom) > Tolerance
            || Math.Abs((double)root.LayoutSafeInsets.Bottom) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏仍为底部手势条保留安全区：槽位 {input.Safe.Bottom:0.#}，布局 {root.LayoutSafeInsets.Bottom:0.#}");

        // 贴角带：下缘取原生边距区域的圆角适应值，上缘取安全区探测与它的较大者。
        // 只按真实入口带（header 实际 x + 整高）探测：列表交叉轴宽度不参与按钮的角适应。
        // 手机横屏的入口是筛选/更多两段各一枚共享边长圆按钮，不是宽形态筛选/更多合体组宽。
        var leadFrame = root.FilmEntryBandFrame;
        double phoneGroupWidth = DesignTokens.ShellGlassButtonSize * 2;
        if (Math.Abs((double)leadFrame.Width - phoneGroupWidth) > Tolerance
            || Math.Abs((double)leadFrame.Y) > Tolerance
            || Math.Abs((double)leadFrame.Height - (double)stage.Height) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏入口带不是合体实际 x 范围 + 整高：{CGRect(leadFrame)}（合体宽 {phoneGroupWidth:0.#}）");
        var lead = root.ProbeInsets(leadFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
        var leadCorner = root.ProbeCornerInsets(leadFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
        var controlFrame = root.ControlBandFrame;
        var control = root.ProbeInsets(controlFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
        var controlCorner = root.ProbeCornerInsets(controlFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
        var (leadTop, leadBottom) = iOSNativeRootViewController.LandscapeBandEdges(lead, leadCorner);
        var (controlTop, controlBottom) = iOSNativeRootViewController.LandscapeBandEdges(control, controlCorner);
        if (Math.Abs(input.LeadBand.Top - leadTop) > Tolerance
            || Math.Abs(input.ControlBand.Top - controlTop) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏贴角带上缘未取安全区与圆角适应的较大者：刘海列 {input.LeadBand.Top:0.#}/{leadTop:0.#}，"
                + $"控制列 {input.ControlBand.Top:0.#}/{controlTop:0.#}");
        // 圆角读数不管大小都原样保留：小于手势条余量时也不能被清零、也不能减去任何基线。
        if (Math.Abs(input.LeadBand.Bottom - leadBottom) > Tolerance
            || Math.Abs(input.ControlBand.Bottom - controlBottom) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏贴角带下缘未原样采用原生圆角适应：刘海列 {input.LeadBand.Bottom:0.#}≠{leadBottom:0.#}，"
                + $"控制列 {input.ControlBand.Bottom:0.#}≠{controlBottom:0.#}（圆角探针 {leadCorner.Bottom:0.#}/{controlCorner.Bottom:0.#}）");
        // 圆角探针只能带圆角/窗口控件适应：屏幕中段的探针不应有下缘/上缘适应值，否则边距区域被安全区污染。
        double middleStrip = Math.Min(60, (double)stage.Width);
        var middleFrame = new CGRect(((double)stage.Width - middleStrip) / 2, 0, middleStrip, (double)stage.Height);
        var middleCorner = root.ProbeCornerInsets(middleFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
        if ((double)middleCorner.Top > Tolerance || (double)middleCorner.Bottom > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 圆角探针在屏幕中段仍读出上下适应 {middleCorner.Top:0.#}/{middleCorner.Bottom:0.#}："
                + "边距区域混入了安全区或系统最小边距，不能作为独立圆角来源");

        // 圆角仍生效：真实圆角收紧控制列的可用纵向区间，整组不会落到比零圆角更靠下的位置。
        var slots = root.PhoneSlots;
        double BottomOf(PhoneLayout layout)
            => Has(layout.Commands) ? layout.Commands.MaxY : Has(layout.Rating) ? layout.Rating.MaxY : layout.Exif.MaxY;
        if (controlBottom > ToolRegionGeometry.PhonePadding + Tolerance && BottomOf(slots) > 0)
        {
            var flat = PhoneScreenLayout.Compute(input with
            {
                ControlBand = input.ControlBand with { Bottom = 0 },
            });
            if (!(BottomOf(slots) < BottomOf(flat) - 1e-6))
                throw new InvalidOperationException(
                    $"{scope} 真实圆角距离 {controlBottom:0.#} 未收紧控制列：末端 {BottomOf(slots):0.#}"
                    + $" / 零圆角 {BottomOf(flat):0.#}（命令 {Rect(slots.Commands)}，星级 {Rect(slots.Rating)}）");
        }
    }

    /// <summary>
    /// 手机横屏分析栏的交叉轴口径（SHELL-09／ANALYSIS-05）：控制栏可见时它是相邻侧——面板只留朝主图一侧的
    /// <see cref="AnalysisPanelGeometry.Padding"/>，瓦片贴相邻侧零内边距，瓦片到控制栏元素只有一份行内间距；
    /// 控制栏关闭时面板贴窗口外缘并恢复窗口侧内边距。槽位与瓦片 frame 均先归一到「刘海在左」再核对，两向同口径。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="input">当前槽位输入。</param>
    /// <param name="slots">当前槽位（分析栏等已归一到刘海在左）。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyLandscapeAnalysisColumn(iOSNativeRootViewController root, PhoneLayoutInput input,
        PhoneLayout slots, string scope)
    {
        var pane = root.AnalysisPane;
        double stageWidth = (double)root.Stage.Bounds.Width;
        var tiles = pane.TileViews;
        if (tiles.Count == 0) return;
        // 以实际瓦片边长核对交叉轴，瓦片集合增减只改面板宽度、不会让二者口径分叉。
        double tile = (double)FrameInStage(root, tiles[0]).Width;
        // 工具区共享纯数学：分析框 = 瓦片 + 朝主图内边距 + 相邻控制接缝（独立时两侧各一份内边距）。
        double expectedCross = ToolRegionGeometry.AnalysisWidth(tile, input.ControlVisible, input.RowInset);
        if (Math.Abs(slots.Analysis.Width - expectedCross) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏分析栏交叉轴 {slots.Analysis.Width:0.#} ≠ 瓦片 {tile:0.#} + "
                + $"{(input.ControlVisible ? "朝主图 10 + 接缝 8" : "两侧各 10")} 的 {expectedCross:0.#}");
        if (pane.JoinedToControls != input.ControlVisible)
            throw new InvalidOperationException(
                $"{scope} 横屏分析栏相邻侧语义 {pane.JoinedToControls} 与控制栏可见 {input.ControlVisible} 不一致");
        if (pane.ControlsOnRight != input.NotchOnLeft)
            throw new InvalidOperationException(
                $"{scope} 横屏分析栏相邻方向 {pane.ControlsOnRight} 与刘海在左 {input.NotchOnLeft} 不一致");
        double expectedDividerX = input.NotchOnLeft ? 0 : Math.Max(0, (double)pane.Bounds.Width - MainScreenLayout.Divider);
        if (Math.Abs(pane.DividerX - expectedDividerX) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏分析栏分隔线未在朝主图一侧：X {pane.DividerX:0.#} ≠ {expectedDividerX:0.#}（刘海在左={input.NotchOnLeft}）");

        double controlLeft = input.Width - ToolRegionGeometry.PhonePadding - PhoneScreenLayout.ControlContentWidth(input);
        foreach (var view in tiles)
        {
            var actual = FrameInStage(root, view);
            double x = input.NotchOnLeft ? (double)actual.X : stageWidth - (double)actual.GetMaxX();
            var frame = new LayoutRect(x, (double)actual.Y, (double)actual.Width, (double)actual.Height);
            if (Math.Abs(frame.Width - tile) > Tolerance || Math.Abs(frame.Height - tile) > Tolerance)
                throw new InvalidOperationException($"{scope} 横屏分析瓦片不是 {tile:0.#} 的正方形：{Rect(frame)}");
            double inner = frame.X - slots.Analysis.X;
            if (Math.Abs(inner - ToolRegionGeometry.PhonePadding) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 横屏分析瓦片到朝主图一侧 {inner:0.#} ≠ 工具区内边距 {ToolRegionGeometry.PhonePadding}");
            if (input.ControlVisible)
            {
                double gap = controlLeft - frame.MaxX;
                if (Math.Abs(gap - ToolRegionGeometry.Spacing) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 横屏分析瓦片到控制栏元素 {gap:0.#} ≠ 接缝 {ToolRegionGeometry.Spacing:0.#}（相邻侧零内边距、接缝只在分析框末端）");
            }
            else
            {
                double outer = slots.Analysis.MaxX - frame.MaxX;
                if (Math.Abs(outer - input.RowInset) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 控制栏关闭时横屏分析瓦片窗口侧内边距：{outer:0.#} ≠ {input.RowInset}");
            }
        }
    }

    /// <summary>
    /// EXIF 块：项数等于设置里的启用显示项；竖屏横排块按分析栏决定复用栏底模糊还是只叠浅白半透层，
    /// 横屏是无衬底列且只显示放得下的前几项
    /// （末尾项隐藏，增加一项就会压到星级）；显示与否按共享 <see cref="PhoneScreenLayout.PortraitExifShown"/> 与
    /// <see cref="PhoneScreenLayout.LandscapeExifShown"/>。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="slots">当前槽位。</param>
    /// <param name="portrait">是否竖屏。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyPhoneExif(iOSNativeRootViewController root, MainViewModel main, PhoneLayout slots,
        bool portrait, string scope)
    {
        var input = root.PhoneSlotsInput;
        var block = root.PhoneExifBlock;
        var enabledExif = main.ControlVM.EnabledExifItems;
        if (block.ItemLabels.Count != enabledExif.Count)
            throw new InvalidOperationException(
                $"{scope} EXIF 块项数 {block.ItemLabels.Count} ≠ 启用显示项 {enabledExif.Count}");
        for (int index = 0; index < enabledExif.Count; index++)
        {
            if (block.ItemLabels[index].Text != enabledExif[index].DisplayName
                || block.ItemValues[index].Text != enabledExif[index].DisplayValue)
                throw new InvalidOperationException(
                    $"{scope} EXIF 块第 {index + 1} 项与共享条目不一致：{block.ItemLabels[index].Text} " +
                    $"{block.ItemValues[index].Text}");
        }
        bool expectedShown = portrait
            ? PhoneScreenLayout.PortraitExifShown(in input)
            : PhoneScreenLayout.LandscapeExifShown(in input);
        if (Has(slots.Exif) != expectedShown)
            throw new InvalidOperationException(
                $"{scope} EXIF 槽位可见性 {Has(slots.Exif)} 与共享判定 {expectedShown} 不一致（开关={input.ExifVisible}，项数={input.ExifCount}）");
        if (!expectedShown)
        {
            if (!block.Hidden)
                throw new InvalidOperationException($"{scope} EXIF 不显示时块仍可见");
            return;
        }
        if (block.ShownItemCount != slots.ExifItems)
            throw new InvalidOperationException(
                $"{scope} EXIF 实际显示 {block.ShownItemCount} 项 ≠ 槽位放得下的 {slots.ExifItems} 项");
        for (int index = 0; index < block.ItemLabels.Count; index++)
        {
            bool visible = index < block.ShownItemCount;
            if (block.ItemLabels[index].Hidden == visible)
                throw new InvalidOperationException(
                    $"{scope} EXIF 第 {index + 1} 项可见性 {!block.ItemLabels[index].Hidden} 与显示项数 {block.ShownItemCount} 不符");
        }
        if (block.Bare == portrait)
            throw new InvalidOperationException($"{scope} EXIF 块衬底模式 {block.Bare} 与形态 {(portrait ? "竖屏" : "横屏")} 不符");
        if (Math.Abs((double)block.Layer.BorderWidth) > Tolerance)
            throw new InvalidOperationException($"{scope} EXIF 块不应带边框：{block.Layer.BorderWidth}");
        if (portrait)
        {
            var intrinsic = ExifBlockGeometry.Size(enabledExif.Count, horizontal: true);
            if (slots.Exif.Width > intrinsic.Width + Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏 EXIF 块宽 {slots.Exif.Width:0.#} 超过固有宽 {intrinsic.Width:0.#}");
            // 分析栏关闭时顶栏没有栏底，EXIF 独立浮在照片上并复用栏底模糊；分析栏开启时位于顶部栏底之上，只叠浅白半透层。
            bool barMaterial = !main.IsAnalysisViewVisible;
            if (block.UsesBarMaterialForChecks != barMaterial
                || block.ShowsBlurBackdropForChecks != barMaterial)
                throw new InvalidOperationException(
                    $"{scope} 竖屏 EXIF 块栏底材质 {block.UsesBarMaterialForChecks}/模糊可见 {block.ShowsBlurBackdropForChecks} " +
                    $"与分析栏可见 {!barMaterial} 不符");
            if (barMaterial)
            {
                if (block.BackgroundStyleForChecks != UIBlurEffectStyle.SystemMaterialDark)
                    throw new InvalidOperationException(
                        $"{scope} 竖屏独立态 EXIF 块模糊样式 {block.BackgroundStyleForChecks} 与栏位背景不一致");
                if ((block.BackgroundColor?.CGColor.Alpha ?? 0) > Tolerance)
                    throw new InvalidOperationException($"{scope} 竖屏独立态 EXIF 块不应再叠色层：{block.BackgroundColor}");
            }
            else
            {
                if (!block.ShowsBlockTintForChecks)
                    throw new InvalidOperationException($"{scope} 竖屏顶栏内 EXIF 块未切到浅白半透层");
                RequireExifBlockTint(block, $"{scope} 竖屏顶栏内 EXIF 块");
            }
            if (Math.Abs((double)block.Layer.CornerRadius - ExifBlockGeometry.CompactCornerRadius) > Tolerance)
                throw new InvalidOperationException($"{scope} 竖屏 EXIF 块圆角 {block.Layer.CornerRadius} ≠ {ExifBlockGeometry.CompactCornerRadius:0.#}");
        }
        else
        {
            var bare = ExifBlockGeometry.Size(enabledExif.Count, horizontal: false, bare: true);
            // 无衬底纵排使用固有项宽并与按钮同轴：EXIF 开关不改变控制列宽，文字在固有项宽内尾部截断。
            if (Math.Abs(slots.Exif.Width - input.ExifWidth) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 横屏无衬底 EXIF 列宽 {slots.Exif.Width:0.#} ≠ 固有项宽 {input.ExifWidth:0.#}");
            if (block.ShowsBlurBackdropForChecks || (double)block.Layer.CornerRadius > Tolerance)
                throw new InvalidOperationException($"{scope} 横屏 EXIF 列仍带衬底或圆角");
            if ((block.BackgroundColor?.CGColor.Alpha ?? 0) > Tolerance)
                throw new InvalidOperationException($"{scope} 横屏无衬底 EXIF 列应为透明：{block.BackgroundColor}");
            for (int index = 0; index < block.ShownItemCount; index++)
            {
                var label = block.ItemLabels[index].Frame;
                var value = block.ItemValues[index].Frame;
                if (label.X < -Tolerance || label.GetMaxX() > (double)block.Bounds.Width + Tolerance
                    || value.X < -Tolerance || value.GetMaxX() > (double)block.Bounds.Width + Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 横屏 EXIF 第 {index + 1} 项超出容器 {block.Bounds.Width:0.#} 点：标签 {CGRect(label)}，数值 {CGRect(value)}");
            }
            double pitch = (bare.Height + ExifBlockGeometry.ItemSpacing) / Math.Max(1, enabledExif.Count);
            double expectedHeight = slots.ExifItems * pitch - ExifBlockGeometry.ItemSpacing;
            if (Math.Abs(slots.Exif.Height - expectedHeight) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 横屏 EXIF 列高 {slots.Exif.Height:0.#} ≠ {slots.ExifItems} 项整项高 {expectedHeight:0.#}");
            // 次序：EXIF → 星级（显示评分时）→ 可选命令；相邻两组之间恒有一道组间距。
            var afterExif = Has(slots.Rating) ? slots.Rating : slots.Commands;
            if (Has(afterExif)
                && Math.Abs(afterExif.Y - (slots.Exif.MaxY + ToolRegionGeometry.GroupSpacing)) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 横屏 EXIF 列与下一组之间不是组间距：EXIF 末端 {slots.Exif.MaxY:0.#}，下一组 Y {afterExif.Y:0.#}");
            if (slots.ExifItems < enabledExif.Count)
            {
                // 裁剪规则仍是「先保星级紧凑态最短长度」：再加一项就必须把星级压到最短长度以下。
                double columnTop = Math.Max(input.Safe.Top, input.ControlBand.Top) + input.RowInset;
                double columnBottom = (double)root.Stage.Bounds.Height
                    - Math.Max(input.Safe.Bottom, input.ControlBand.Bottom) - input.RowInset;
                double nextHeight = (slots.ExifItems + 1) * pitch - ExifBlockGeometry.ItemSpacing;
                double commandLength = input.CommandCount * input.CommandButtonSize;
                int gaps = input.ShowRating && commandLength > 0 ? 2 : input.ShowRating || commandLength > 0 ? 1 : 0;
                double roomForRating = columnBottom - columnTop - nextHeight
                    - ToolRegionGeometry.GroupSpacing * gaps - commandLength;
                if (input.ShowRating && roomForRating >= input.RatingMinLength - Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 横屏 EXIF 还能再放一项（星级仍剩 {roomForRating:0.#} ≥ {input.RatingMinLength:0.#}）");
            }
        }
    }

    /// <summary>
    /// 圆角与刘海安全区：按每个可见手机控件的舞台矩形分别探测水平、垂直两种安全区布局区域——
    /// 探测到的相对内边距就是该带必须保持的窗口缘距离，核对控件自身到对应舞台边的距离不小于它。
    /// 例外只落在设计明确要求的贴边侧：横屏刘海侧按钮列（筛选/更多合体组、上下张）允许刘海侧贴近，
    /// 下巴侧控制栏（可选命令、星级、EXIF）允许下巴侧贴近；竖屏无 EXIF 时筛选与更多伸进刘海/灵动岛两旁的
    /// 显示区（上缘贴安全区、两侧贴耳区），只有下缘仍按该带安全区核对。
    /// 横屏下缘只按该控件位置上<b>原生圆角适应</b>核对（主屏不为底部手势条保留安全区，圆角读数不论大小都保留）；
    /// 竖屏下缘仍按安全区（含 Home 指示条）。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyCornerRegion(iOSNativeRootViewController root, string scope)
    {
        bool portrait = root.Form == ScreenForm.PhonePortrait;
        var stage = root.Stage.Bounds;
        // 横屏入口组常驻（胶片栏开关只收起列表，不拆分）；竖屏用两个圆按钮。
        bool group = !portrait && Has(root.PhoneSlots.FilterMoreGroup);
        if (!portrait && !group)
            throw new InvalidOperationException($"{scope} 横屏入口组缺失（胶片栏开关不应拆成耳区单按钮）");
        var targets = new List<(string Name, UIView View, string Allowed)>();
        if (portrait)
        {
            // 无 EXIF 时顶行上移进刘海两旁的显示区：上、左、右三边由耳区规则接管，只核对下缘。
            string ears = PhoneScreenLayout.TopRowY(root.PhoneSlotsInput) < root.PhoneSlotsInput.Safe.Top - Tolerance
                ? "Top,Left,Right"
                : string.Empty;
            targets.Add(("Filter", root.PhoneFilterButton, ears));
            targets.Add(("More", root.PhoneMoreButton, ears));
            targets.Add(("Navigation", root.PhoneNavigationGroup, string.Empty));
            targets.Add(("Commands", root.PhoneCommandsGroup, string.Empty));
            targets.Add(("Rating", root.PhoneRatingControl, string.Empty));
            targets.Add(("Exif", root.PhoneExifBlock, string.Empty));
        }
        else
        {
            string notchSide = root.NotchOnLeft ? "Left" : "Right";
            string chinSide = root.NotchOnLeft ? "Right" : "Left";
            targets.Add(("FilterMore", root.PhoneFilterMoreGroup, notchSide));
            targets.Add(("Navigation", root.PhoneNavigationGroup, notchSide));
            targets.Add(("Commands", root.PhoneCommandsGroup, chinSide + ",Top,Bottom"));
            targets.Add(("Rating", root.PhoneRatingControl, chinSide));
            targets.Add(("Exif", root.PhoneExifBlock, chinSide));
        }

        void Verify(string name, CGRect frame, string allowed, string edge, double required, double distance)
        {
            if (required <= Tolerance) return;
            if (distance >= required - Tolerance) return;
            if (allowed.Split(',').Contains(edge, StringComparer.Ordinal)) return;
            throw new InvalidOperationException(
                $"{scope} 控件 {name} {CGRect(frame)} 距{edge}边 {distance:0.##} 小于该带安全区 {required:0.##}" +
                $"（本形态只允许 {(allowed.Length == 0 ? "无" : allowed)} 侧贴近）");
        }

        foreach (var (name, view, allowed) in targets)
        {
            if (!IsVisible(root, view)) continue;
            var frame = FrameInStage(root, view);
            var cornerH = root.ProbeCornerInsets(frame, UIViewLayoutRegionAdaptivityAxis.Horizontal);
            var cornerV = root.ProbeCornerInsets(frame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var horizontal = root.HasVerticalBarEdge ? cornerH : root.ProbeInsets(frame, UIViewLayoutRegionAdaptivityAxis.Horizontal);
            var vertical = root.HasVerticalBarEdge ? cornerV : root.ProbeInsets(frame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            Verify(name, frame, allowed, "Left", (double)horizontal.Left, (double)frame.X);
            Verify(name, frame, allowed, "Right", (double)horizontal.Right, (double)stage.Width - (double)frame.GetMaxX());
            Verify(name, frame, allowed, "Top", (double)vertical.Top, (double)frame.Y);
            // 横屏不为底部手势条保留安全区：下缘只要求该控件位置上的原生圆角适应（读数不论大小都保留）；
            // 竖屏仍要求完整安全区（含 Home 指示条）。
            Verify(name, frame, allowed, "Bottom",
                portrait ? (double)vertical.Bottom : (double)cornerV.Bottom,
                (double)stage.Height - (double)frame.GetMaxY());
            foreach (var occ in root.ActiveOcclusions)
            {
                if (Intersects(frame, ToCGRect(occ)))
                    throw new InvalidOperationException(
                        $"{scope} 控件 {name} {CGRect(frame)} 与活跃硬件遮挡 {Rect(occ)} 相交");
            }
        }
    }

    /// <summary>
    /// 核对胶片条的某条原生滚动边缘效果：启用边必须是 <see cref="UIScrollEdgeEffectStyle.SoftStyle"/> 且可见，
    /// 未启用边隐藏。边缘效果只随浮动控件覆盖的那一侧开启（FILM-07）。
    /// </summary>
    /// <param name="effect">集合视图顶端或底端的边缘效果。</param>
    /// <param name="soft">该侧是否启用柔和边缘效果。</param>
    /// <param name="name">报告用的一侧名称。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyScrollEdgeEffect(UIScrollEdgeEffect effect, bool soft, string name, string scope)
    {
        if (effect.Hidden != !soft)
            throw new InvalidOperationException(
                $"{scope} 胶片条{name}滚动边缘效果可见性不符：Hidden={effect.Hidden}，期望{(soft ? "可见" : "隐藏")}");
        if (soft && effect.Style != UIScrollEdgeEffectStyle.SoftStyle)
            throw new InvalidOperationException(
                $"{scope} 胶片条{name}滚动边缘效果不是 SoftStyle（实际 {effect.Style?.Description ?? "null"}）");
    }

    /// <summary>
    /// 胶片条两端：主轴贯穿整个舞台、卡片停在栏位内缘的停靠线上；横屏把顶端筛选/更多与底端上下张登记为滚动边缘元素，
    /// 竖屏不挂接。同时核对原生滚动边缘效果样式与竖向指示器上下退让（FILM-07）。检查过程会滚到两端再还原原偏移。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyFilmstripEdges(iOSNativeRootViewController root, string scope)
    {
        var film = root.Filmstrip;
        var collection = film.Collection;
        var stage = root.Stage.Bounds;
        bool portrait = root.Form == ScreenForm.PhonePortrait;
        bool filmVisible = IsVisible(root, film);
        var slots = root.PhoneSlots;
        var padding = slots.FilmstripPadding;
        bool navigationVisible = !portrait && filmVisible && Has(slots.Navigation);

        if (collection.AutomaticallyAdjustsScrollIndicatorInsets)
            throw new InvalidOperationException($"{scope} 胶片条仍自动调整滚动指示器内边距（FILM-07 要求显式配置）");

        var top = root.FilmstripTopEdgeInteraction;
        var bottom = root.FilmstripBottomEdgeInteraction;
        bool topAttached = root.PhoneFilterMoreGroup.Interactions.Contains(top);
        bool bottomAttached = root.PhoneNavigationGroup.Interactions.Contains(bottom);
        if (portrait || !filmVisible)
        {
            if (topAttached || bottomAttached)
                throw new InvalidOperationException(
                    $"{scope} {(portrait ? "竖屏" : "横屏关闭胶片栏时")}仍挂接胶片条滚动边缘效果");
        }
        else
        {
            if (!topAttached)
                throw new InvalidOperationException($"{scope} 横屏未挂接胶片条顶端滚动边缘效果");
            if (bottomAttached != navigationVisible)
                throw new InvalidOperationException(
                    $"{scope} 横屏底端滚动边缘效果挂接 {bottomAttached} 与上下张可见 {navigationVisible} 不一致");
            if (!ReferenceEquals(top.ScrollView, collection) || !ReferenceEquals(bottom.ScrollView, collection))
                throw new InvalidOperationException($"{scope} 滚动边缘效果没有指向胶片条集合视图");
        }

        // FILM-07：顶端让到首卡停靠线；手机横屏有上下张时底端让到其上方，否则为零；两端合计保留最小轨道。
        VerifyScrollEdgeEffect(collection.TopEdgeEffect, !portrait && filmVisible, "顶端", scope);
        VerifyScrollEdgeEffect(collection.BottomEdgeEffect, navigationVisible, "底端", scope);
        var indicator = film.VerticalScrollIndicatorInsets;
        double expectedTop = !portrait && filmVisible ? (double)padding.Top : 0;
        double expectedBottom = navigationVisible ? (double)padding.Bottom : 0;
        if (Math.Abs((double)indicator.Top - expectedTop) > Tolerance
            || Math.Abs((double)indicator.Bottom - expectedBottom) > Tolerance
            || Math.Abs((double)indicator.Left) > Tolerance || Math.Abs((double)indicator.Right) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 竖向滚动指示器退让 {Insets(indicator)} ≠ 顶端 {expectedTop:0.#} / 底端 {expectedBottom:0.#}（FILM-07）");

        if (!filmVisible || film.DisplayCount == 0) return;
        // 手机控件必须压在胶片条之上：横屏胶片条从筛选/更多与上下张两组控件下方滚过。
        // 手机玻璃控件同在一个玻璃容器内，按容器在舞台中的层级比较。
        int filmIndex = StageIndex(root, film);
        int topIndex = StageIndex(root, root.PhoneFilterMoreGroup);
        int bottomIndex = StageIndex(root, root.PhoneNavigationGroup);
        if (filmIndex < 0 || topIndex < filmIndex || bottomIndex < filmIndex)
            throw new InvalidOperationException(
                $"{scope} 手机控件未压在胶片条之上（胶片 {filmIndex}，筛选更多 {topIndex}，上下张 {bottomIndex}）");
        var filmFrame = FrameInStage(root, film);
        if (portrait)
        {
            if (Math.Abs((double)filmFrame.X) > Tolerance || Math.Abs((double)filmFrame.GetMaxX() - (double)stage.Width) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 竖屏胶片条未横贯舞台：{CGRect(filmFrame)}，舞台宽 {stage.Width:0.#}");
        }
        else if (Math.Abs((double)filmFrame.Y) > Tolerance || Math.Abs((double)filmFrame.GetMaxY() - (double)stage.Height) > Tolerance)
        {
            throw new InvalidOperationException(
                $"{scope} 横屏胶片条未纵贯舞台：{CGRect(filmFrame)}，舞台高 {stage.Height:0.#}");
        }
        if (!portrait)
        {
            // 胶片条只占左栏里的卡片带（交叉轴 = 卡片带厚）：列宽由 FilmSideGeometry 给出，与列表不同宽。
            var input = root.PhoneSlotsInput;
            double leadingSafe = input.NotchOnLeft ? input.Safe.Left : input.Safe.Right;
            var column = FilmSideGeometry.Measure(leadingSafe, input.FilmBand, input.FilmOuterPad, input.FilmOuterPad,
                input.ButtonSize * 2, input.RowInset);
            double expectedX = input.NotchOnLeft ? column.FilmstripX : (double)stage.Width - column.FilmstripX - input.FilmBand;
            if (Math.Abs((double)filmFrame.X - expectedX) > Tolerance
                || Math.Abs((double)filmFrame.Width - input.FilmBand) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 横屏胶片条 {CGRect(filmFrame)} 未收在卡片带内（期望 X {expectedX:0.#}、宽 {input.FilmBand:0.#}）");
        }

        double lead = portrait ? padding.Left : padding.Top;
        double trail = portrait ? padding.Right : padding.Bottom;
        var document = film.DocumentSize;
        var viewport = collection.Bounds.Size;
        double mainDocument = portrait ? (double)document.Width : (double)document.Height;
        double mainViewport = portrait ? (double)viewport.Width : (double)viewport.Height;
        double limit = portrait ? (double)stage.Width : (double)stage.Height;
        var saved = collection.ContentOffset;
        try
        {
            SetMainOffset(collection, portrait, 0);
            var first = CardStageFrame(root, 0)
                ?? throw new InvalidOperationException($"{scope} 胶片条滚动到起点后没有首张卡片几何");
            double start = portrait ? (double)first.X : (double)first.Y;
            // 首卡只停靠一次：留白与该档手机形态主轴前导取较大者（两档同取 shell.phone.rowInset）。
            double expectedStart = portrait
                ? Math.Max(lead, FilmCardGeometry.MainLead(root.Filmstrip.Tier, true, phone: true))
                : Math.Max(lead, FilmCardGeometry.MainLead(root.Filmstrip.Tier, false, phone: true));
            if (Math.Abs(start - expectedStart) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 首张卡片起点 {start:0.#} 未停在停靠线 {expectedStart:0.#}（越过即滚入栏位下方）");
            if (!portrait)
            {
                double headerDock = slots.FilterMoreGroup.MaxY + root.PhoneSlotsInput.RowInset;
                if (Math.Abs(start - headerDock) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 横屏首卡 {start:0.#} 未停在 header 下缘 {slots.FilterMoreGroup.MaxY:0.#} + {root.PhoneSlotsInput.RowInset:0.#}");
                // 卡片外框右缘与 header/上下张同落内容末端：列表宽度不决定按钮的角适应，但外框仍贴同一条线。
                var input = root.PhoneSlotsInput;
                double leadingSafe = input.NotchOnLeft ? input.Safe.Left : input.Safe.Right;
                double columnTrailing = FilmSideGeometry.Measure(leadingSafe, input.FilmBand, input.FilmOuterPad,
                    input.FilmOuterPad, input.ButtonSize * 2, input.RowInset).ContentTrailing;
                double expectedEdge = input.NotchOnLeft ? columnTrailing : (double)stage.Width - columnTrailing;
                double actualEdge = input.NotchOnLeft ? (double)first.GetMaxX() : (double)first.X;
                if (Math.Abs(actualEdge - expectedEdge) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 横屏卡片靠主图侧边缘 {actualEdge:0.#} 未与 header 同线 {expectedEdge:0.#}");
            }

            SetMainOffset(collection, portrait, Math.Max(0, mainDocument - mainViewport));
            var last = CardStageFrame(root, film.DisplayCount - 1)
                ?? throw new InvalidOperationException($"{scope} 胶片条滚动到末端后没有末张卡片几何");
            double end = portrait ? (double)last.GetMaxX() : (double)last.GetMaxY();
            // 末卡停靠：竖屏到栏位内缘；横屏有上下张时停在它上缘外一份行内间距，否则停在末端圆角带内缩一份行内间距。
            var stopInput = root.PhoneSlotsInput;
            double expectedEnd = portrait
                ? limit - trail
                : Has(slots.Navigation)
                    ? slots.Navigation.Y - stopInput.RowInset
                    : (double)stage.Height - Math.Max(stopInput.Safe.Bottom, stopInput.LeadBand.Bottom)
                        - stopInput.RowInset;
            bool scrollable = mainDocument - mainViewport > Tolerance;
            if (scrollable ? Math.Abs(end - expectedEnd) > Tolerance : end > expectedEnd + Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 末张卡片末端 {end:0.#} 未停在末端停靠线 {expectedEnd:0.#}"
                    + $"（{(portrait ? "右侧留白" : Has(slots.Navigation) ? "上下张上缘 − 10" : "末端圆角带 + 10")}，留白 {trail:0.#}）");
        }
        finally
        {
            collection.SetContentOffset(saved, false);
            collection.LayoutIfNeeded();
        }
    }

    /// <summary>把胶片条主轴滚到指定偏移（交叉轴保持不变）。</summary>
    /// <param name="collection">胶片条集合视图。</param>
    /// <param name="portrait">是否竖屏（横向胶片条）。</param>
    /// <param name="offset">主轴偏移。</param>
    private static void SetMainOffset(UICollectionView collection, bool portrait, double offset)
    {
        var current = collection.ContentOffset;
        var target = portrait ? new CGPoint(offset, current.Y) : new CGPoint(current.X, offset);
        collection.SetContentOffset(target, false);
        collection.LayoutIfNeeded();
    }

    /// <summary>卡片在舞台坐标中的矩形：胶片条 frame 原点 + 布局给出的文档坐标 − 当前内容偏移。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="index">显示快照索引。</param>
    /// <returns>舞台坐标矩形；索引越界返回 null。</returns>
    private static CGRect? CardStageFrame(iOSNativeRootViewController root, int index)
    {
        var film = root.Filmstrip;
        if (film.FrameAt(index) is not { } card) return null;
        var frame = FrameInStage(root, film);
        var offset = film.ContentOffset;
        return new CGRect(
            (double)frame.X + (double)card.X - (double)offset.X,
            (double)frame.Y + (double)card.Y - (double)offset.Y,
            (double)card.Width, (double)card.Height);
    }

    /// <summary>
    /// 宽形态工具区（SHELL-12）：分析栏与控制栏相邻时共用一个连续材质宿主与一条朝主图的外分隔线，
    /// 内部不画实体线；背景覆盖可见的分析栏和控制栏。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="row">是否行布局。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyWideToolRegion(iOSNativeRootViewController root, bool row, string scope)
    {
        var panes = root.Panes;
        var stage = root.Stage.Bounds;
        var tool = root.ToolBackgroundView;
        if (!ReferenceEquals(tool, root.ControlBackgroundView) || !ReferenceEquals(tool, root.AnalysisBarBackground)
            || !ReferenceEquals(tool, root.PhoneBarBackgrounds.Trailing))
            throw new InvalidOperationException($"{scope} 分析栏背景/控制栏背景/工具区背景不是同一个宿主");
        bool analysis = !root.AnalysisPane.Hidden;
        bool control = !root.ControlScroll.Hidden;
        bool shown = analysis || control;
        if (tool.Hidden == shown)
            throw new InvalidOperationException(
                $"{scope} 工具区背景可见性不符：Hidden={tool.Hidden}，分析={analysis}、控制={control}");
        if (!analysis && !control)
        {
            if (panes.ControlBackground.Width > Tolerance && panes.ControlBackground.Height > Tolerance)
                throw new InvalidOperationException($"{scope} 分析栏与控制栏都关闭时工具区背景仍有几何 {Rect(panes.ControlBackground)}");
            return;
        }
        // 几何不依赖显隐：背景恒为分析/控制并集；控制栏单独时从朝主图的外分隔线起铺。
        var union = analysis
            ? row
                ? new LayoutRect(0, panes.Analysis.Y, (double)stage.Width, (double)stage.Height - panes.Analysis.Y)
                : new LayoutRect(panes.Analysis.X, 0, (double)stage.Width - panes.Analysis.X, (double)stage.Height)
            : row
                ? new LayoutRect(0, panes.ControlDivider.Y, (double)stage.Width, (double)stage.Height - panes.ControlDivider.Y)
                : new LayoutRect(panes.ControlDivider.X, 0, (double)stage.Width - panes.ControlDivider.X, (double)stage.Height);
        if (ToCGRect(panes.ControlBackground) != ToCGRect(union))
            throw new InvalidOperationException(
                $"{scope} 工具区背景 {Rect(panes.ControlBackground)} ≠ 分析/控制并集 {Rect(union)}");
        if (analysis)
        {
            // 分析栏自己的分隔线是外边界：内部隔线帧归零并隐藏，控制内容从分析框末端起（无重叠、无缝）。
            if (!root.ControlDividerView.Hidden || panes.ControlDivider.Width > Tolerance || panes.ControlDivider.Height > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 分析栏已显示时仍保留内部隔线：Hidden={root.ControlDividerView.Hidden}，{Rect(panes.ControlDivider)}");
            if (control && ((row && Math.Abs((double)panes.ControlContent.Y - panes.Analysis.MaxY) > Tolerance)
                || (!row && Math.Abs((double)panes.ControlContent.X - panes.Analysis.MaxX) > Tolerance)))
                throw new InvalidOperationException(
                    $"{scope} 分析框与控制内容未相接：分析 {Rect(panes.Analysis)}，控制 {Rect(panes.ControlContent)}");
            if (!root.AnalysisPane.DividerVisible)
                throw new InvalidOperationException($"{scope} 工具区朝主图的外分隔线缺失（分析栏分隔线）");
            // 左右布局的控制栏在分析栏右侧：分隔线因此固定在分析框左缘（朝主图一侧）。
            if (!row && !root.AnalysisPane.ControlsOnRight)
                throw new InvalidOperationException($"{scope} 左右布局分析栏的相邻控制方向不是右侧（分隔线会画到窗口侧）");
            if (root.AnalysisPane.TileViews.Count > 0)
            {
                var tileView = root.AnalysisPane.TileViews[0];
                double tile = (double)tileView.Frame.Width;
                double expectedCross = ToolRegionGeometry.AnalysisWidth(tile, control);
                double cross = row ? (double)panes.Analysis.Height : (double)panes.Analysis.Width;
                double inner = row ? (double)tileView.Frame.Y : (double)tileView.Frame.X;
                if (Math.Abs(cross - expectedCross) > Tolerance || Math.Abs(inner - ToolRegionGeometry.Padding) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 分析框交叉轴 {cross:0.##} 或瓦片朝主图内边距 {inner:0.##} 不符："
                        + $"瓦片 {tile:0.##} + 10 + {(control ? "接缝 8" : "外侧 10")} = {expectedCross:0.##}");
            }
        }
        else if (root.ControlDividerView.Hidden == shown
            || Math.Abs((row ? panes.ControlDivider.Height : panes.ControlDivider.Width) - MainScreenLayout.Divider) > Tolerance)
        {
            throw new InvalidOperationException(
                $"{scope} 控制栏单独时外分隔线口径不符：Hidden={root.ControlDividerView.Hidden}，{Rect(panes.ControlDivider)}");
        }
        if (root.AnalysisPane.JoinedToControls != (analysis && control))
            throw new InvalidOperationException(
                $"{scope} 控制栏相邻语义 {root.AnalysisPane.JoinedToControls} 与 分析={analysis}/控制={control} 不一致");
        if (control && root.ControlBar.JoinedToAnalysis != analysis)
            throw new InvalidOperationException(
                $"{scope} 控制栏相邻语义 JoinedToAnalysis={root.ControlBar.JoinedToAnalysis} 与分析栏可见 {analysis} 不一致");
    }

    /// <summary>
    /// 宽形态：主图满舞台、分区避让作为适应区内边距；左右布局再核对栏位内容纵贯窗口、左栏 header/入口带/卡片外框
    /// 同落内容末端（筛选胶囊只按真实入口带下移，探针 + 人工注入安全区的纯几何）、首卡停在 header 下缘、
    /// 胶片条从 header 下方滚过并压在列表之上、分析栏从窗口上缘起排。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyWideGeometry(iOSNativeRootViewController root, MainViewModel main, string scope)
    {
        bool row = root.Filmstrip.Horizontal;
        var collection = root.Filmstrip.Collection;
        if (collection.AutomaticallyAdjustsScrollIndicatorInsets)
            throw new InvalidOperationException($"{scope} 胶片条仍自动调整滚动指示器内边距（FILM-07 要求显式配置）");
        if (root.Filmstrip.Tier != FilmCardTier.Large)
            throw new InvalidOperationException($"{scope} 宽形态胶片卡片 {root.Filmstrip.Tier} ≠ 固定大档");
        if (root.Photo.Frame != root.Stage.Bounds)
            throw new InvalidOperationException($"{scope} 主图视图未铺满舞台：{CGRect(root.Photo.Frame)} vs {CGRect(root.Stage.Bounds)}");
        var panes = root.Panes;
        var bounds = root.Stage.Bounds;
        var expected = new UIEdgeInsets(
            (nfloat)Math.Max(0, (double)panes.Photo.Y),
            (nfloat)Math.Max(0, (double)panes.Photo.X),
            (nfloat)Math.Max(0, (double)bounds.Height - panes.Photo.MaxY),
            (nfloat)Math.Max(0, (double)bounds.Width - panes.Photo.MaxX));
        var actual = root.Photo.FitInsets;
        if (Math.Abs((double)actual.Top - (double)expected.Top) > Tolerance
            || Math.Abs((double)actual.Left - (double)expected.Left) > Tolerance
            || Math.Abs((double)actual.Bottom - (double)expected.Bottom) > Tolerance
            || Math.Abs((double)actual.Right - (double)expected.Right) > Tolerance)
            throw new InvalidOperationException($"{scope} 宽形态适应区内边距 {Insets(actual)} ≠ 分区避让 {Insets(expected)}");
        VerifyWideToolRegion(root, row, scope);
        VerifyWideExifMaterial(root, main, row, scope);
        if (row)
        {
            // 行布局：胶片栏直抵窗口顶边，筛选/更多合体原样叠在主列表右上角；顶端边缘交互不挂在筛选控件上。
            if (root.FilterBar.Interactions.Contains(root.FilmstripTopEdgeInteraction))
                throw new InvalidOperationException($"{scope} 上下布局不应把胶片条顶端滚动边缘交互挂在筛选控件上");
            VerifyScrollEdgeEffect(collection.TopEdgeEffect, false, "顶端", scope);
            VerifyScrollEdgeEffect(collection.BottomEdgeEffect, false, "底端", scope);
            var rowIndicator = root.Filmstrip.VerticalScrollIndicatorInsets;
            if (Math.Abs((double)rowIndicator.Top) > Tolerance || Math.Abs((double)rowIndicator.Bottom) > Tolerance
                || Math.Abs((double)rowIndicator.Left) > Tolerance || Math.Abs((double)rowIndicator.Right) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 上下布局竖向滚动指示器未回到系统默认位置：{Insets(rowIndicator)}");
            if (!main.IsThumbnailViewVisible) return;
            double rowBand = FilmCardGeometry.BandThickness(FilmCardTier.Large, true);
            if (Math.Abs((double)root.Filmstrip.Frame.Y) > Tolerance
                || Math.Abs((double)root.Filmstrip.Frame.Height - rowBand) > Tolerance
                || Math.Abs((double)root.Filmstrip.Frame.X - (double)panes.FileContent.X) > Tolerance)
                throw new InvalidOperationException($"{scope} 上下布局胶片栏未贴窗口顶边铺满文件栏：{CGRect(root.Filmstrip.Frame)}");
            if (root.FilterBar.Frame != root.Filmstrip.Frame)
                throw new InvalidOperationException(
                    $"{scope} 上下布局筛选控件未与胶片栏同框叠放：{CGRect(root.FilterBar.Frame)} / {CGRect(root.Filmstrip.Frame)}");
            var control = root.FilterBar.Frames.Control;
            if (Math.Abs((double)control.Y - MobileFilterLayout.Margin) > Tolerance
                || Math.Abs((double)control.MaxX - ((double)root.Filmstrip.Frame.Width - MobileFilterLayout.Margin)) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 上下布局筛选/更多合体未浮叠在主胶片列表右上角（距顶/右各 {MobileFilterLayout.Margin:0.##}）：{Rect(control)}");
            if (StageIndex(root, root.FilterBar) < StageIndex(root, root.Filmstrip))
                throw new InvalidOperationException($"{scope} 上下布局筛选控件未压在胶片列表之上");
            return;
        }
        // ---- 左右布局 ----
        if (Math.Abs((double)root.FilterBar.Frames.Control.Width - MobileFilterLayout.GroupWidth) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 左右布局筛选胶囊宽 {root.FilterBar.Frames.Control.Width:0.##} ≠ 合体组 {MobileFilterLayout.GroupWidth:0.##}（2 × {MobileFilterLayout.SegmentWidth:0.##}，与大档卡片同宽）");
        // 文件栏与控制栏内容纵贯窗口：顶部/底部安全区不推列表与右栏。列表内容区收在胶片条上（左栏宽由 FilmSideGeometry 给出）。
        var filmSide = root.FilmSide;
        double largeBand = FilmCardGeometry.BandThickness(FilmCardTier.Large, false);
        if (Math.Abs((double)panes.FileContent.Y) > Tolerance || Math.Abs((double)panes.FileContent.Height - (double)bounds.Height) > Tolerance
            || Math.Abs((double)panes.FileContent.X - filmSide.FilmstripX) > Tolerance
            || Math.Abs((double)panes.FileContent.Width - largeBand) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 左右布局文件栏内容未收在胶片条上：{Rect(panes.FileContent)}（期望 X {filmSide.FilmstripX:0.#}、带厚 {largeBand:0.#}、纵贯窗口）");
        if (!root.ControlScroll.Hidden && (Math.Abs((double)panes.ControlContent.Y) > Tolerance
            || Math.Abs((double)panes.ControlContent.Height - (double)bounds.Height) > Tolerance))
            throw new InvalidOperationException($"{scope} 左右布局控制栏内容未纵贯窗口：{Rect(panes.ControlContent)}");
        if (!root.Filmstrip.Hidden)
        {
            if (Math.Abs((double)root.Filmstrip.Frame.Y) > Tolerance
                || Math.Abs((double)root.Filmstrip.Frame.Height - (double)bounds.Height) > Tolerance)
                throw new InvalidOperationException($"{scope} 左右布局胶片栏未纵贯窗口：{CGRect(root.Filmstrip.Frame)}");
            if (!root.FilterBar.Interactions.Contains(root.FilmstripTopEdgeInteraction))
                throw new InvalidOperationException($"{scope} 左右布局未把胶片条顶端滚动边缘交互挂在筛选控件上");
            VerifyScrollEdgeEffect(collection.TopEdgeEffect, true, "顶端", scope);
            VerifyScrollEdgeEffect(collection.BottomEdgeEffect, false, "底端", scope);
            var columnIndicator = root.Filmstrip.VerticalScrollIndicatorInsets;
            if (Math.Abs((double)columnIndicator.Top - (double)root.FilterBar.Frame.Height) > Tolerance
                || Math.Abs((double)columnIndicator.Bottom) > Tolerance
                || Math.Abs((double)columnIndicator.Left) > Tolerance || Math.Abs((double)columnIndicator.Right) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局竖向滚动指示器退让 {Insets(columnIndicator)} ≠ 顶端 header 高度 {root.FilterBar.Frame.Height:0.#} / 底端 0");
            if (StageIndex(root, root.FilterBar) < StageIndex(root, root.Filmstrip))
                throw new InvalidOperationException($"{scope} 左右布局筛选控件未压在胶片列表之上");
            var first = root.Filmstrip.FrameAt(0)
                ?? throw new InvalidOperationException($"{scope} 左右布局首卡几何缺失");
            // SetEdgePadding 已扣掉一次主轴前导：首卡恰好停在 header 下缘（filterMain）。
            if (Math.Abs((double)first.Y - (double)root.FilterBar.Frame.Height) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局首卡未停在 header 下缘：Y {first.Y:0.##} ≠ {root.FilterBar.Frame.Height:0.##}");
            // header、入口带与卡片外框同落一条内侧末端（不是中心线）。
            if (Math.Abs((double)root.FilterBar.Frames.Control.MaxX - filmSide.ContentTrailing) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局 header 右缘 {root.FilterBar.Frames.Control.MaxX:0.##} 未与内容末端 {filmSide.ContentTrailing:0.##} 对齐");
            double cardRight = (double)root.Filmstrip.Frame.X + (double)first.X + (double)first.Width;
            if (Math.Abs(cardRight - filmSide.ContentTrailing) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局卡片外框右缘 {cardRight:0.##} 未与 header 右缘 {filmSide.ContentTrailing:0.##} 同线");
            var entryBand = root.FilmEntryBandFrame;
            if (Math.Abs((double)entryBand.X - (filmSide.ContentTrailing - MobileFilterLayout.GroupWidth)) > Tolerance
                || Math.Abs((double)entryBand.Y) > Tolerance
                || Math.Abs((double)entryBand.Width - MobileFilterLayout.GroupWidth) > Tolerance
                || Math.Abs((double)entryBand.Height - (double)bounds.Height) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局入口带不是 header 实际 x 范围 + 整高：{CGRect(entryBand)}（末端 {filmSide.ContentTrailing:0.#}）");
        }
        // 探针：窗口圆角/控件适应只推筛选胶囊自身（入口带 + 外边距），列表与右栏仍从窗口缘起排。
        double probeTop = (double)root.ProbeInsets(root.FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical).Top;
        double controlTop = (double)root.FilterBar.Frames.Control.Y;
        if (Math.Abs(controlTop - (probeTop + FilmSideGeometry.Padding)) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 筛选胶囊 Y {controlTop:0.##} ≠ 入口带 {probeTop:0.##} + 外边距 {FilmSideGeometry.Padding:0.##}（应只推按钮）");
        // 分析栏（显示时）从窗口上缘起排：列布局的主轴起点让位为 0，首枚瓦片只留分析栏自身内边距。
        if (!root.AnalysisPane.Hidden)
        {
            if (Math.Abs((double)panes.Analysis.Y) > Tolerance
                || Math.Abs((double)panes.Analysis.Height - (double)bounds.Height) > Tolerance)
                throw new InvalidOperationException($"{scope} 左右布局分析栏未纵贯窗口：{Rect(panes.Analysis)}");
            var tiles = root.AnalysisPane.TileViews;
            if (tiles.Count > 0 && Math.Abs((double)tiles[0].Frame.Y - AnalysisPanelGeometry.Padding) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局分析栏首枚瓦片 Y {tiles[0].Frame.Y:0.##} ≠ 分析栏内边距 {AnalysisPanelGeometry.Padding:0.##}（主轴起点让位应为 0，不叠加顶部安全区）");
        }
        VerifyColumnSafeInjection((double)bounds.Width, (double)bounds.Height, scope);
    }

    /// <summary>
    /// 宽形态 EXIF 块材质（SHELL-12、TOOLBAR-05）：上下布局落在工具区栏底之内，只叠浅白半透层；
    /// 左右布局取透明无衬底变体。两态都无边框，上下布局保留圆角 12。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="row">是否上下布局。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyWideExifMaterial(iOSNativeRootViewController root, MainViewModel main, bool row, string scope)
    {
        if (!main.IsControlViewVisible || root.ControlBar.ExifGroup is not { } exif) return;
        exif.LayoutIfNeeded();
        if (Math.Abs((double)exif.Layer.BorderWidth) > Tolerance)
            throw new InvalidOperationException($"{scope} 宽形态 EXIF 块不应带边框：{exif.Layer.BorderWidth}");
        if (row)
        {
            if (!exif.ShowsBlockTintForChecks || exif.UsesBarMaterialForChecks || exif.ShowsBlurBackdropForChecks)
                throw new InvalidOperationException(
                    $"{scope} 上下布局 EXIF 块材质状态错误：栏底材质 {exif.UsesBarMaterialForChecks}、" +
                    $"模糊可见 {exif.ShowsBlurBackdropForChecks}");
            RequireExifBlockTint(exif, $"{scope} 上下布局 EXIF 块");
            if (Math.Abs((double)exif.Layer.CornerRadius - ExifBlockGeometry.CornerRadius) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 上下布局 EXIF 块圆角 {exif.Layer.CornerRadius} ≠ {ExifBlockGeometry.CornerRadius:0.#}");
        }
        else
        {
            if (!exif.Bare || exif.ShowsBlurBackdropForChecks || (double)exif.Layer.CornerRadius > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 左右布局 EXIF 块应为透明无衬底、无圆角：裸排 {exif.Bare}、" +
                    $"模糊可见 {exif.ShowsBlurBackdropForChecks}、圆角 {exif.Layer.CornerRadius}");
            if ((exif.BackgroundColor?.CGColor.Alpha ?? 0) > Tolerance)
                throw new InvalidOperationException($"{scope} 左右布局无衬底 EXIF 块应为透明：{exif.BackgroundColor}");
        }
    }

    /// <summary>
    /// 人工注入安全区的纯几何核对：同一份窗口控件安全区（顶 24 / 底 20）在左右布局只推动筛选胶囊，
    /// 文件栏、控制栏与分析栏内容仍纵贯窗口；上下布局仍把内容收在安全区内。
    /// 由于不依赖真实窗口安全区，这条断言在任何设备上都能证明"窗口控件只推按钮，不推列表与右栏"。
    /// </summary>
    /// <param name="width">窗口宽。</param>
    /// <param name="height">窗口高。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyColumnSafeInjection(double width, double height, string scope)
    {
        var injected = new UIEdgeInsets(24, 12, 20, 8);
        // 左栏宽 = FilmSideGeometry 在注入安全区下的结果 + 分隔线（安全区前导推列表与栏宽，不作内容区 x）。
        double fileMain = FilmSideGeometry.Measure((double)injected.Left,
            FilmCardGeometry.BandThickness(FilmCardTier.Large, false),
            FilmCardGeometry.CrossLead(FilmCardTier.Large, false),
            FilmCardGeometry.CrossTrail(FilmCardTier.Large, false), MobileFilterLayout.GroupWidth).Width
            + MainScreenLayout.Divider;
        double controlMain = ToolRegionGeometry.ControlWidth(DesignTokens.ShellGlassButtonSize, false) + MainScreenLayout.Divider;
        double analysisCross = ToolRegionGeometry.AnalysisWidth(DesignTokens.ShellGlassButtonSize, true);
        var column = ShellPaneLayout.Partition(false, width, height, Edges(injected), fileMain, controlMain, analysisCross);
        if (Math.Abs((double)column.FileContent.Y) > Tolerance || Math.Abs((double)column.FileContent.Height - height) > Tolerance)
            throw new InvalidOperationException($"{scope} 注入安全区后列布局文件栏内容未纵贯窗口：{Rect(column.FileContent)}");
        if (Math.Abs((double)column.ControlContent.Y) > Tolerance || Math.Abs((double)column.ControlContent.Height - height) > Tolerance)
            throw new InvalidOperationException($"{scope} 注入安全区后列布局控制栏内容未纵贯窗口：{Rect(column.ControlContent)}");
        if (Math.Abs((double)column.Analysis.Y) > Tolerance || Math.Abs((double)column.Analysis.Height - height) > Tolerance)
            throw new InvalidOperationException($"{scope} 注入安全区后列布局分析栏未纵贯窗口：{Rect(column.Analysis)}");
        var row = ShellPaneLayout.Partition(true, width, height, Edges(injected), fileMain, controlMain, 0);
        if (Math.Abs((double)row.FileContent.Y - 24) > Tolerance
            || Math.Abs((double)row.ControlContent.MaxY - (height - 20)) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 注入安全区后上下布局未按安全区收内容：文件 {Rect(row.FileContent)}，控制 {Rect(row.ControlContent)}");
        // 列布局 header 铺满左栏宽，合体胶囊靠共同末端右对齐；前导让位只推胶囊自身。
        const double contentWidth = MainScreenLayout.FileBarContentWidth;
        const double trailing = contentWidth - MainScreenLayout.FilterMargin;
        var shallow = MobileFilterLayout.Compute(false, contentWidth, 10, trailing);
        var deep = MobileFilterLayout.Compute(false, contentWidth, 34, trailing);
        if (Math.Abs((double)shallow.Control.Y - 10) > Tolerance || Math.Abs((double)deep.Control.Y - 34) > Tolerance
            || Math.Abs((double)shallow.Control.MaxX - trailing) > Tolerance || Math.Abs((double)deep.Control.MaxX - trailing) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 列布局筛选胶囊未只随自身前导让位移动、或未落末端 {trailing:0.##}：{Rect(shallow.Control)} / {Rect(deep.Control)}");
    }

    /// <summary>
    /// 适应区与其他元素：可见控件/占位/胶片条/分析栏/栏背景都不与适应区相交；
    /// 不在栏背景内的裸控件按行内间距（透明栏规则）外扩后也不相交；适应态照片落在适应区内并至少一轴贴边。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyFitAvoidance(iOSNativeRootViewController root, string scope)
    {
        var fit = root.Photo.FitArea;
        if ((double)fit.Width <= 0 || (double)fit.Height <= 0)
            throw new InvalidOperationException($"{scope} 适应区为空：{CGRect(fit)}");
        bool phone = root.Form != ScreenForm.Wide;
        var bars = new List<CGRect>();
        if (phone)
        {
            var views = root.PhoneBarBackgrounds;
            foreach (var bar in new UIView[] { views.Top, views.Bottom, views.Leading, views.Trailing })
                if (IsVisible(root, bar)) bars.Add(FrameInStage(root, bar));
        }
        else
        {
            foreach (var bar in new UIView[] { root.FileBarView, root.ToolBackgroundView })
                if (IsVisible(root, bar)) bars.Add(FrameInStage(root, bar));
        }
        var elements = new List<(string Name, CGRect Frame)>();
        void Add(string name, UIView view)
        {
            if (IsVisible(root, view)) elements.Add((name, FrameInStage(root, view)));
        }

        if (phone)
        {
            var portrait = root.Form == ScreenForm.PhonePortrait;
            bool group = !portrait && Has(root.PhoneSlots.FilterMoreGroup);
            Add("Filter", group ? root.PhoneFilterSegment : root.PhoneFilterButton);
            Add("More", group ? root.PhoneMoreSegment : root.PhoneMoreButton);
            Add("Exif", root.PhoneExifBlock);
            Add("Navigation", root.PhoneNavigationGroup);
            Add("Rating", root.PhoneRatingControl);
            Add("Commands", root.PhoneCommandsGroup);
            Add("Filmstrip", root.Filmstrip);
            Add("Analysis", root.AnalysisPane);
        }
        else
        {
            Add("FilterBar", root.FilterBar);
            Add("Filmstrip", root.Filmstrip);
            Add("ControlScroll", root.ControlScroll);
            Add("Analysis", root.AnalysisPane);
        }
        foreach (var (name, frame) in elements)
        {
            if (Intersects(fit, frame))
                throw new InvalidOperationException($"{scope} {name} {CGRect(frame)} 与适应区 {CGRect(fit)} 相交");
            if (bars.Any(bar => Contains(bar, frame))) continue;
            double bare = phone ? root.PhoneSlotsInput.RowInset : 0;
            if (Intersects(fit, Expand(frame, bare)))
                throw new InvalidOperationException(
                    $"{scope} 裸控件 {name} {CGRect(frame)} 按行内间距 {bare:0.#} 外扩后与适应区 {CGRect(fit)} 相交");
        }
        foreach (var bar in bars)
        {
            if (Intersects(fit, bar))
                throw new InvalidOperationException($"{scope} 栏背景 {CGRect(bar)} 与适应区 {CGRect(fit)} 相交");
        }
        var photo = PhotoBounds(root.Photo);
        if (photo.Left < (double)fit.X - Tolerance || photo.Top < (double)fit.Y - Tolerance
            || photo.Right > (double)fit.GetMaxX() + Tolerance || photo.Bottom > (double)fit.GetMaxY() + Tolerance)
            throw new InvalidOperationException($"{scope} 适应态照片 {Format(photo)} 超出适应区 {CGRect(fit)}");
        bool touches = Math.Abs(photo.Left - (double)fit.X) <= Tolerance || Math.Abs(photo.Right - (double)fit.GetMaxX()) <= Tolerance
            || Math.Abs(photo.Top - (double)fit.Y) <= Tolerance || Math.Abs(photo.Bottom - (double)fit.GetMaxY()) <= Tolerance;
        if (!touches)
            throw new InvalidOperationException($"{scope} 适应态照片 {Format(photo)} 没有贴住适应区 {CGRect(fit)} 的任何一边");
    }

    /// <summary>主图内边距与手机形态避让一致（宽形态已由 <see cref="VerifyWideGeometry"/> 核对）。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyFitPlacement(iOSNativeRootViewController root, string scope)
    {
        if (root.Form == ScreenForm.Wide) return;
        var insets = root.Photo.FitInsets;
        var avoid = OcclusionAvoidance.ApplyPhotoAvoidance(
            root.PhoneSlots.PhotoAvoidance, (double)root.Stage.Bounds.Width, (double)root.Stage.Bounds.Height, root.ActiveOcclusions);
        if (Math.Abs((double)insets.Left - avoid.Left) > Tolerance || Math.Abs((double)insets.Top - avoid.Top) > Tolerance
            || Math.Abs((double)insets.Right - avoid.Right) > Tolerance || Math.Abs((double)insets.Bottom - avoid.Bottom) > Tolerance)
            throw new InvalidOperationException($"{scope} 主图内边距 {Insets(insets)} ≠ 手机避让 {avoid}");
    }

    /// <summary>手机形态按钮命中区不小于共享玻璃按钮边长（含合体按钮每一段）。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyHitTargets(iOSNativeRootViewController root, string scope)
    {
        var buttons = new List<(string Name, UIButton Button)>
        {
            ("Filter", root.PhoneFilterButton),
            ("More", root.PhoneMoreButton),
        };
        var groups = new (string Name, iOSGlassButtonGroup Group)[]
        {
            ("FilterMore", root.PhoneFilterMoreGroup),
            ("Navigation", root.PhoneNavigationGroup),
        };
        foreach (var (name, group) in groups)
        {
            if (!group.UsesSharedGlass)
                throw new InvalidOperationException($"{scope} {name} 横排合体组未使用单一系统玻璃背景");
            for (int index = 0; index < group.Buttons.Count; index++) buttons.Add(($"{name}[{index}]", group.Buttons[index]));
        }
        if (!root.PhoneCommandsGroup.UsesSharedGlass)
            throw new InvalidOperationException($"{scope} 可选命令组未使用单一系统玻璃背景");
        for (int index = 0; index < root.PhoneCommandsGroup.Buttons.Count; index++)
            buttons.Add(($"Commands[{index}]", root.PhoneCommandsGroup.Buttons[index]));
        foreach (var (name, button) in buttons)
        {
            if (!IsVisible(root, button)) continue;
            if (!button.PointerInteractionEnabled || button.PointerStyleProvider == null)
                throw new InvalidOperationException($"{scope} {name} 未配置系统高亮指针交互");
            var preview = new UITargetedPreview(button);
            bool segmented = name.Contains('[');
            var pointerRect = iOSGlassButtons.PointerRect(button, preview, inset: segmented);
            var rawRect = button.ConvertRectToView(button.Bounds, preview.Target.Container);
            nfloat delta = (nfloat)DesignTokens.ShellGlassStateInset;
            var expectedPointerRect = segmented ? rawRect.Inset(delta, delta) : rawRect;
            if (pointerRect != expectedPointerRect)
                throw new InvalidOperationException($"{scope} {name} 指针形状未使用预览容器坐标：{pointerRect} vs {expectedPointerRect}");
            var frame = FrameInStage(root, button);
            if ((double)frame.Width < HitSize - Tolerance || (double)frame.Height < HitSize - Tolerance)
                throw new InvalidOperationException($"{scope} {name} 命中区 {CGRect(frame)} 小于 {HitSize:0.#}×{HitSize:0.#}");
        }
    }

    /// <summary>
    /// 筛选与更多在手机形态常驻：竖屏顶行（带 EXIF 时三者同行贴安全区，不带 EXIF 时上移进刘海两旁的耳区）；
    /// 横屏是刘海侧列顶端的合体按钮（胶片栏开关只收起列表、上下张与栏背景，入口组原位裸浮，不拆成耳区单按钮）。
    /// 两种位置都核对与共享 <see cref="PhoneScreenLayout.TopRowY"/> 的对应关系与菜单入口可用。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyFilters(iOSNativeRootViewController root, string scope)
    {
        if (root.Form == ScreenForm.Wide) return;
        var slots = root.PhoneSlots;
        var input = root.PhoneSlotsInput;
        bool portrait = root.Form == ScreenForm.PhonePortrait;
        bool group = !portrait && Has(slots.FilterMoreGroup);
        if (!Has(slots.Filter) || !Has(slots.More))
            throw new InvalidOperationException(
                $"{scope} 筛选/更多未常驻：Filter={Rect(slots.Filter)}，More={Rect(slots.More)}");
        var filterOwner = group ? root.PhoneFilterSegment : root.PhoneFilterButton;
        var moreOwner = group ? root.PhoneMoreSegment : root.PhoneMoreButton;
        if (filterOwner.MenuSnapshot == null || !filterOwner.ShowsMenuAsPrimaryAction)
            throw new InvalidOperationException($"{scope} 筛选入口未接回系统菜单");
        if (moreOwner.Menu == null) throw new InvalidOperationException($"{scope} 更多入口没有菜单");
        if (!portrait)
        {
            string notchSide = root.NotchOnLeft ? "Left" : "Right";
            double notchGap = group
                ? (root.NotchOnLeft ? slots.FilterMoreGroup.X : root.Stage.Bounds.Width - slots.FilterMoreGroup.MaxX)
                : (root.NotchOnLeft ? slots.Filter.X : root.Stage.Bounds.Width - slots.More.MaxX);
            double leadTop = Math.Max(input.Safe.Top, input.LeadBand.Top) + ToolRegionGeometry.PhonePadding;
            double leadingSafe = root.NotchOnLeft ? input.Safe.Left : input.Safe.Right;
            if (notchGap > Math.Max(leadingSafe, ToolRegionGeometry.PhonePadding) + Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 筛选/更多未贴{notchSide}侧安全区：距窗口缘 {notchGap:0.#}（安全区 {leadingSafe:0.#}）");
            if (notchGap < Math.Min(root.NotchOnLeft ? input.Safe.Left : input.Safe.Right, input.EdgeMargin) - Tolerance)
                throw new InvalidOperationException($"{scope} 筛选/更多过于贴近{notchSide}窗口缘：{notchGap:0.#}");
            if (!group)
                throw new InvalidOperationException(
                    $"{scope} 横屏入口组缺失（胶片栏开关只收起列表，不应拆成耳区单按钮）：Filter={Rect(slots.Filter)}");
            if (Math.Abs(slots.FilterMoreGroup.Y - leadTop) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 合体按钮未在{notchSide}侧列顶端：Y {slots.FilterMoreGroup.Y:0.#} ≠ 入口带 {leadTop:0.#}");
            if (!Contains(ToCGRect(slots.FilterMoreGroup), ToCGRect(slots.Filter))
                || !Contains(ToCGRect(slots.FilterMoreGroup), ToCGRect(slots.More)))
                throw new InvalidOperationException(
                    $"{scope} 筛选/更多槽位不在合体按钮内：组 {Rect(slots.FilterMoreGroup)}，筛选 {Rect(slots.Filter)}，更多 {Rect(slots.More)}");
            return;
        }
        // 竖屏：两条顶行信息都与共享行位置一致。
        double rowTop = PhoneScreenLayout.TopRowY(in input);
        double exifRow = Math.Max(input.Safe.Top, input.RowInset);
        if (Math.Abs(slots.Filter.Y - rowTop) > Tolerance || Math.Abs(slots.More.Y - rowTop) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 竖屏顶行 Y {slots.Filter.Y:0.#}/{slots.More.Y:0.#} ≠ 共享行位置 {rowTop:0.#}");
        bool withExif = PhoneScreenLayout.PortraitExifShown(in input);
        if (withExif)
        {
            if (!Has(slots.Exif))
                throw new InvalidOperationException($"{scope} 带 EXIF 的顶行缺少 EXIF 块");
            if (rowTop < exifRow - Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 带 EXIF 的顶行 {rowTop:0.#} 高于安全区行 {exifRow:0.#}");
            double rowCenter = rowTop + input.ButtonSize / 2;
            if (Math.Abs(slots.Exif.Y + slots.Exif.Height / 2 - rowCenter) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} EXIF 块未与顶行按钮同排居中：块中心 {slots.Exif.Y + slots.Exif.Height / 2:0.#} ≠ 行中心 {rowCenter:0.#}");
        }
        else
        {
            if (rowTop > exifRow + Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 无 EXIF 时顶行 {rowTop:0.#} 未上移进耳区（带 EXIF 行 {exifRow:0.#}）");
            if (input.Safe.Top > input.EdgeMargin && slots.Filter.Y < input.EdgeMargin - Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 耳区按钮上缘距窗口缘 {slots.Filter.Y:0.#} 小于 edgeMargin {input.EdgeMargin:0.#}");
        }
    }

    /// <summary>
    /// 横屏下巴侧控制栏（桌面式）：内容外缘距下巴窗口缘一份工具区内边距 <c>toolbar.padding</c>（不避让系统对称安全内缩），
    /// 自上而下为 EXIF 列 → 星级控件 → 可选命令竖排合体，EXIF 与按钮同一中轴（无衬底容器使用固有项宽、
    /// 且不超过按钮与两侧边距之和）；上下张不在控制栏内。整组在原生圆角适应后的可用纵向区间居中，星级槽位封顶展开态固有长度，
    /// 末端按钮不固定在底边。可选命令组长度随生效项数变化，零项时不留槽位或组间距；组合开关切换会让独立上下张进出
    /// 可选命令组，因此控制栏几何随之变化，其余栏位/分析开关不改变它。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM（生效命令与设置）。</param>
    /// <param name="combo">当前组合。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyControlBar(iOSNativeRootViewController root, MainViewModel main, Combo combo, string scope)
    {
        var slots = root.PhoneSlots;
        var input = root.PhoneSlotsInput;
        if (combo.Rating != Has(slots.Rating))
            throw new InvalidOperationException(
                $"{scope} 评分槽位 {Rect(slots.Rating)} 与显示评分 {combo.Rating} 不符");
        var expectedCommands = PhoneControlCommands.Resolve(
            main.ControlVM.EnabledControls.Select(hotkey => hotkey.Command), input.ShowNavigation);
        if (input.CommandCount != expectedCommands.Length)
            throw new InvalidOperationException(
                $"{scope} 槽位输入命令数 {input.CommandCount} ≠ 共享生效命令 {expectedCommands.Length}");
        if (Has(slots.Commands) != (expectedCommands.Length > 0))
            throw new InvalidOperationException(
                $"{scope} 可选命令槽位 {Rect(slots.Commands)} 与生效命令 {expectedCommands.Length} 项不符");
        if (root.PhoneCommandsGroup.Commands.Count != expectedCommands.Length
            || expectedCommands.Any(command => !root.PhoneCommandsGroup.Commands.ContainsKey(command)))
            throw new InvalidOperationException(
                $"{scope} 可选命令按钮 [{string.Join(",", root.PhoneCommandsGroup.Commands.Keys)}] " +
                $"≠ 共享生效命令 [{string.Join(",", expectedCommands)}]");
        for (int index = 0; index < expectedCommands.Length; index++)
        {
            if (!ReferenceEquals(root.PhoneCommandsGroup.Buttons[index],
                root.PhoneCommandsGroup.Commands[expectedCommands[index]]))
                throw new InvalidOperationException(
                    $"{scope} 可选命令第 {index + 1} 段不是 {expectedCommands[index]}（排布顺序与共享解析不一致）");
        }
        double commandLength = input.CommandCount * input.CommandButtonSize;
        if (input.CommandCount > 0)
        {
            double mainLength = input.Landscape ? slots.Commands.Height : slots.Commands.Width;
            if (Math.Abs(mainLength - commandLength) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 可选命令组主轴 {mainLength:0.#} ≠ {input.CommandCount} × {input.CommandButtonSize:0.#}");
            for (int index = 0; index < root.PhoneCommandsGroup.Buttons.Count; index++)
            {
                var button = root.PhoneCommandsGroup.Buttons[index];
                if (!IsVisible(root, button))
                    throw new InvalidOperationException($"{scope} 可选命令第 {index + 1} 段不可见");
                var frame = FrameInStage(root, button);
                double expectedMain = (double)slots.Commands.Y + index * input.CommandButtonSize;
                if (Math.Abs((double)frame.Y - expectedMain) > Tolerance
                    || Math.Abs((double)frame.Height - input.CommandButtonSize) > Tolerance
                    || Math.Abs((double)frame.Width - input.CommandButtonSize) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 可选命令第 {index + 1} 段 {CGRect(frame)} 未按 {input.CommandButtonSize:0.#} 步长纵排");
                if (button.Enabled != (expectedCommands[index] == "Open" || main.CurrentFile != null))
                    throw new InvalidOperationException(
                        $"{scope} 可选命令 {expectedCommands[index]} 可用态与无照片禁用规则不符");
            }
        }
        // 工具区外边距：内容距下巴窗口缘一份 toolbar.padding，控制区宽另含独立时的前导内边距。
        var outer = Has(slots.Commands) ? slots.Commands : Has(slots.Rating) ? slots.Rating : slots.Exif;
        if (!Has(outer))
            throw new InvalidOperationException($"{scope} 控制栏可见时没有任何内容槽位");
        if (Has(slots.Commands) || Has(slots.Rating))
        {
            var columnRect = Has(slots.Commands) ? slots.Commands : slots.Rating;
            double chinEdge = root.NotchOnLeft ? root.Stage.Bounds.Width - columnRect.MaxX : columnRect.X;
            if (Math.Abs(chinEdge - ToolRegionGeometry.PhonePadding) > Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 控制栏内容距下巴窗口缘 {chinEdge:0.#} ≠ 工具区内边距 {ToolRegionGeometry.PhonePadding:0.#}");
            double chinSafe = root.NotchOnLeft ? input.Safe.Right : input.Safe.Left;
            if (chinSafe > ToolRegionGeometry.PhonePadding + Tolerance && chinEdge >= chinSafe - Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 控制栏仍避让对称安全内缩：外缘 {chinEdge:0.#}，安全区 {chinSafe:0.#}");
        }
        if (combo.Rating && Has(slots.Commands) && Math.Abs(slots.Rating.X - slots.Commands.X) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 星级与按钮列不在同一 X：{slots.Rating.X:0.#} vs {slots.Commands.X:0.#}");
        double axis = Has(slots.Commands) ? slots.Commands.X + input.CommandButtonSize / 2
            : Has(slots.Rating) ? slots.Rating.X + input.ButtonSize / 2
            : slots.Exif.X + slots.Exif.Width / 2;
        if (Has(slots.Exif) && Math.Abs(slots.Exif.X + slots.Exif.Width / 2 - axis) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} EXIF 列中轴 {slots.Exif.X + slots.Exif.Width / 2:0.#} ≠ 按钮中轴 {axis:0.#}");
        if (Has(slots.Exif) && Math.Abs(slots.Exif.Width - input.ExifWidth) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 横屏无衬底 EXIF 列宽 {slots.Exif.Width:0.#} ≠ 固有项宽 {input.ExifWidth:0.#}（无额外内外边距）");
        // 次序：EXIF（放得下时）→ 星级（显示评分时）→ 可选命令，项间为组间距；评分关闭时 EXIF 直接接命令组。
        if (combo.Rating && Has(slots.Exif)
            && Math.Abs(slots.Rating.Y - (slots.Exif.MaxY + ToolRegionGeometry.GroupSpacing)) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 星级未紧接 EXIF 列：星级 Y {slots.Rating.Y:0.#} ≠ EXIF 末端 {slots.Exif.MaxY:0.#} + {ToolRegionGeometry.GroupSpacing:0.#}");
        double commandsTop = Has(slots.Rating) ? slots.Rating.MaxY : Has(slots.Exif) ? slots.Exif.MaxY : double.NaN;
        if (Has(slots.Commands) && !double.IsNaN(commandsTop)
            && Math.Abs(slots.Commands.Y - (commandsTop + ToolRegionGeometry.GroupSpacing)) > Tolerance)
            throw new InvalidOperationException(
                $"{scope} 可选命令未紧接上一组：命令 Y {slots.Commands.Y:0.#} ≠ {commandsTop:0.#} + {ToolRegionGeometry.GroupSpacing:0.#}");
        if (Has(slots.Navigation))
        {
            var navigation = ToCGRect(slots.Navigation);
            foreach (var (name, target) in new (string, LayoutRect)[]
            {
                ("可选命令", slots.Commands), ("星级", slots.Rating), ("EXIF", slots.Exif),
            })
            {
                if (Has(target) && Intersects(navigation, ToCGRect(target)))
                    throw new InvalidOperationException($"{scope} 上下张 {Rect(slots.Navigation)} 落在控制栏{name} {Rect(target)} 内");
            }
        }
        if (!Has(slots.Exif) && !Has(slots.Analysis) && Has(slots.TrailingBar))
            throw new InvalidOperationException(
                $"{scope} 无 EXIF 且无分析栏时仍绘制工具区背景 {Rect(slots.TrailingBar)}（应透明）");
        // 整组居中：EXIF（放得下时）/星级/命令同轴，上下余量相等，末端按钮不固定在底边。
        double columnTop = Math.Max(input.Safe.Top, input.ControlBand.Top) + ToolRegionGeometry.PhonePadding;
        double columnBottom = (double)root.Stage.Bounds.Height
            - Math.Max(input.Safe.Bottom, input.ControlBand.Bottom) - ToolRegionGeometry.PhonePadding;
        double columnLength = Math.Max(0, columnBottom - columnTop);
        double groupTop = Has(slots.Exif) ? slots.Exif.Y : combo.Rating ? slots.Rating.Y : slots.Commands.Y;
        var bottomSlot = Has(slots.Commands) ? slots.Commands : combo.Rating ? slots.Rating : slots.Exif;
        double topMargin = groupTop - columnTop;
        double bottomMargin = columnBottom - bottomSlot.MaxY;
        if (Math.Abs(topMargin - bottomMargin) > Tolerance || topMargin < -Tolerance)
            throw new InvalidOperationException(
                $"{scope} 控制栏整组未在可用纵向区间居中：上余量 {topMargin:0.#}，下余量 {bottomMargin:0.#}"
                + $"（列 {columnTop:0.#}..{columnBottom:0.#}，EXIF {Rect(slots.Exif)}，星级 {Rect(slots.Rating)}，"
                + $"命令 {Rect(slots.Commands)}）");
        if (combo.Rating)
        {
            if (slots.Rating.Height > RatingControlGeometry.ExpandedLength + Tolerance)
                throw new InvalidOperationException(
                    $"{scope} 星级槽位 {slots.Rating.Height:0.#} 超过展开态固有长度 {RatingControlGeometry.ExpandedLength:0.#}");
            if (!Has(slots.Exif))
            {
                double expected = Math.Min(RatingControlGeometry.ExpandedLength,
                    Math.Max(0, columnLength - (input.CommandCount > 0 ? ToolRegionGeometry.GroupSpacing : 0) - commandLength));
                if (Math.Abs(slots.Rating.Height - expected) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 无 EXIF 时星级槽位 {slots.Rating.Height:0.#} ≠ 剩余长度封顶 {expected:0.#}"
                        + $"（可用 {columnLength:0.#}，命令 {commandLength:0.#}）");
                // 星级被封顶后多出的余量留在整组两端：末端按钮因此不贴列底。
                if (expected >= RatingControlGeometry.ExpandedLength - Tolerance
                    && columnLength - expected - (input.CommandCount > 0 ? ToolRegionGeometry.GroupSpacing : 0) - commandLength > Tolerance
                    && bottomMargin < Tolerance)
                {
                    throw new InvalidOperationException(
                        $"{scope} 星级封顶后整组仍贴列底（下余量 {bottomMargin:0.#}）");
                }
            }
        }
        if (combo.Name == "no-rating")
        {
            ratingHiddenSlots = slots;
            return;
        }
        if (combo.Name == "all")
        {
            controlColumnSlots = slots;
            controlColumnCommandCount = input.CommandCount;
            if (ratingHiddenSlots is { } hidden)
            {
                // 评分关闭释放评分槽与一道组间距：同样可用区里 EXIF 至少能放同样多项，且上面已核对整组重新居中。
                if (hidden.ExifItems < slots.ExifItems)
                    throw new InvalidOperationException(
                        $"{scope} 评分关闭后 EXIF 可见项 {hidden.ExifItems} 少于显示评分时 {slots.ExifItems}");
            }
            return;
        }
        if (controlColumnSlots is not { } reference)
            throw new InvalidOperationException($"{scope} 缺少 EXIF 全开时的控制栏基准");
        // 组合开关会让独立上下张进出命令组（生效项数变化），该组合允许控制列内容重排；其余开关不改变命令组。
        bool sameCommands = input.CommandCount == controlColumnCommandCount;
        if (!sameCommands)
        {
            if (input.ShowNavigation)
                throw new InvalidOperationException(
                    $"{scope} 组合开关开启时生效命令数仍变化：{controlColumnCommandCount} → {input.CommandCount}");
            return;
        }
        // 胶片栏/分析栏开关不改变控制栏几何；EXIF 开关收起那一列并让整组重新居中，几何随之改变。
        bool sameExif = Has(slots.Exif) == Has(reference.Exif);
        if (sameExif && Has(slots.Commands) && !SameRect(reference.Commands, slots.Commands))
            throw new InvalidOperationException(
                $"{scope} 可选命令组几何随开关变化：{Rect(reference.Commands)} → {Rect(slots.Commands)}");
        if (sameExif && !SameRect(reference.Rating, slots.Rating))
            throw new InvalidOperationException(
                $"{scope} 星级几何随开关变化：{Rect(reference.Rating)} → {Rect(slots.Rating)}");
        if (!Has(slots.Exif))
        {
            // EXIF 开关只收起那一列，不改变控制列宽：无衬底容器与按钮等宽同轴（共享玻璃按钮边长）。
            if (combo.Rating && (Math.Abs(slots.Rating.X - reference.Rating.X) > Tolerance
                || Math.Abs(slots.Rating.MaxX - reference.Rating.MaxX) > Tolerance))
                throw new InvalidOperationException(
                    $"{scope} 关闭 EXIF 改变了控制列宽：星级 X {reference.Rating.X:0.#}→{slots.Rating.X:0.#}，" +
                    $"末端 {reference.Rating.MaxX:0.#}→{slots.Rating.MaxX:0.#}");
            if (Has(slots.Analysis))
            {
                // 分析框末端即控制区前缘（接缝归分析框末端，不重叠也不留缝）。
                double stripNear = input.NotchOnLeft
                    ? input.Width - PhoneScreenLayout.ControlStripWidth(input with { AnalysisVisible = true })
                    : PhoneScreenLayout.ControlStripWidth(input with { AnalysisVisible = true });
                double seam = input.NotchOnLeft ? stripNear - slots.Analysis.MaxX : slots.Analysis.X - stripNear;
                if (Math.Abs(seam) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 分析框与控制区之间出现 {seam:0.#} 点缝/重叠：分析 {Rect(slots.Analysis)}，控制区前缘 {stripNear:0.#}");
            }
        }
        if (Has(slots.Exif) && combo.Rating
            && (!SameRect(reference.Rating, slots.Rating) || !SameRect(reference.Exif, slots.Exif)))
            throw new InvalidOperationException(
                $"{scope} 控制栏几何随胶片栏/分析栏开关变化：Rating {Rect(reference.Rating)}→{Rect(slots.Rating)}，" +
                $"Exif {Rect(reference.Exif)}→{Rect(slots.Exif)}");
        // 入口组常驻且不随任何开关移动：胶片栏/上下张/分析栏切换只改列表、上下张与控制列，header 固定在末端锚点上。
        if (Has(reference.FilterMoreGroup) && !SameRect(reference.FilterMoreGroup, slots.FilterMoreGroup))
            throw new InvalidOperationException(
                $"{scope} 筛选/更多合体组随开关移动：{Rect(reference.FilterMoreGroup)} → {Rect(slots.FilterMoreGroup)}");
    }

    /// <summary>核对分屏窗口的舞台宽度、右安全区扣除与主图宽度。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="config">配置。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifySplitStage(iOSNativeRootViewController root, Config config, string scope)
    {
        double expected = (double)root.View!.Bounds.Width * config.StageFraction;
        if (Math.Abs((double)root.Stage.Bounds.Width - expected) > 1)
            throw new InvalidOperationException($"{scope} 舞台宽 {(double)root.Stage.Bounds.Width:0.#} ≠ 期望 {expected:0.#}");
        var input = root.PhoneSlotsInput;
        var rootSafe = root.View!.SafeAreaInsets;
        double expectedRight = Math.Max(0, (double)rootSafe.Right - ((double)root.View!.Bounds.Width - (double)root.Stage.Bounds.Width));
        if (Math.Abs(input.Safe.Right - expectedRight) > 1)
            throw new InvalidOperationException($"{scope} 分屏右安全区 {input.Safe.Right:0.#} 未按舞台覆盖区域扣除（期望 {expectedRight:0.#}）");
        if (Math.Abs((double)root.Photo.Bounds.Width - (double)root.Stage.Bounds.Width) > Tolerance)
            throw new InvalidOperationException($"{scope} 主图宽度 {(double)root.Photo.Bounds.Width:0.#} ≠ 舞台宽 {(double)root.Stage.Bounds.Width:0.#}");
    }

    /// <summary>
    /// 核对更多菜单与筛选菜单的结构，以及主图菜单的勾选态：手机形态的栏位组末尾多一项 EXIF（与长按菜单同序同源），
    /// 宽形态不含该项；筛选是合体组的两段之一（筛选段三分组菜单、更多段与主图菜单同源），手机单按钮与合体段都必须带菜单。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyMenus(iOSNativeRootViewController root, MainViewModel main, string scope)
    {
        bool phoneForm = root.Form != ScreenForm.Wide;
        bool phoneGroup = phoneForm && Has(root.PhoneSlots.FilterMoreGroup);
        var moreOwner = phoneForm
            ? (phoneGroup ? root.PhoneMoreSegment : root.PhoneMoreButton)
            : root.FilterBar.MoreButton;
        var moreMenu = moreOwner.Menu
            ?? throw new InvalidOperationException($"{scope} 更多入口没有菜单");
        if (moreMenu.Children.Length != 1 || moreMenu.Children[0] is not UIDeferredMenuElement)
            throw new InvalidOperationException($"{scope} 更多菜单应为单个延迟元素，实际 {moreMenu.Children.Length} 项");
        var fromSource = Flatten(root.PhotoMenuItems());
        var fromLongPress = Flatten(root.BuildPhotoMenu().Menu.Children);
        if (!fromSource.SequenceEqual(fromLongPress, StringComparer.Ordinal))
            throw new InvalidOperationException($"{scope} 更多菜单内容与主图长按菜单不一致");
        var states = PhotoMenuStates(root.PhotoMenuItems());
        var expected = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["photo.film"] = main.IsThumbnailViewVisible,
            ["photo.control"] = main.IsControlViewVisible,
            ["photo.analysis"] = main.IsAnalysisViewVisible,
        };
        if (phoneForm) expected["photo.exif"] = main.IsExifViewVisible;
        else if (states.ContainsKey("photo.exif"))
            throw new InvalidOperationException($"{scope} 宽形态主图菜单仍含 EXIF 开关");
        foreach (var (identifier, value) in expected)
        {
            if (states.TryGetValue(identifier, out bool actual) && actual != value)
                throw new InvalidOperationException($"{scope} 主图菜单 {identifier} 勾选 {actual} ≠ 状态 {value}");
        }
        // 栏位组顺序：胶片栏 →（仅宽形态 AI 版）相似聚类 → 分析栏 → 控制栏 →（仅手机）EXIF。
        var titles = Flatten(root.PhotoMenuItems());
        int filmIndex = titles.IndexOf("胶片栏"), analysisIndex = titles.IndexOf("分析栏");
        int controlIndex = titles.IndexOf("控制栏"), similarityIndex = titles.IndexOf("相似聚类");
        int exifIndex = titles.IndexOf("EXIF");
        if (filmIndex < 0 || analysisIndex < 0 || controlIndex < 0)
            throw new InvalidOperationException($"{scope} 主图菜单缺少栏位组：{string.Join(" / ", titles)}");
        if (phoneForm)
        {
            if (similarityIndex >= 0)
                throw new InvalidOperationException($"{scope} 手机形态主图菜单不应含相似聚类项：{string.Join(" / ", titles)}");
            if (exifIndex < 0)
                throw new InvalidOperationException($"{scope} 手机形态主图菜单缺少 EXIF 开关：{string.Join(" / ", titles)}");
            if (exifIndex != controlIndex + 1)
                throw new InvalidOperationException(
                    $"{scope} EXIF 开关未紧随控制栏：{string.Join(" / ", titles)}");
        }
        else if (exifIndex >= 0)
        {
            throw new InvalidOperationException($"{scope} 宽形态主图菜单含 EXIF 开关");
        }
        // 宽形态 AI 版：「相似聚类」收入栏位组、紧随「胶片栏」；胶片栏隐藏时置灰但保留勾选态。
        if (iOSAppCapabilities.HasDino && !phoneForm)
        {
            if (similarityIndex < 0)
                throw new InvalidOperationException($"{scope} AI 版宽形态主图菜单缺少相似聚类项：{string.Join(" / ", titles)}");
            if (similarityIndex != filmIndex + 1)
                throw new InvalidOperationException(
                    $"{scope} 相似聚类项未紧随胶片栏：{string.Join(" / ", titles)}");
            bool open = main.FileVM.FilterBar.IsSimilarityPanelOpen;
            if (!states.TryGetValue("photo.similarity", out bool checkedValue) || checkedValue != open)
                throw new InvalidOperationException($"{scope} 相似聚类勾选态 {checkedValue} ≠ 面板展开 {open}");
            var similarityAction = FlattenActions(root.PhotoMenuItems()).SingleOrDefault(action => action.Identifier == "photo.similarity")
                ?? throw new InvalidOperationException($"{scope} 相似聚类菜单项缺少 action 标识");
            bool disabled = similarityAction.Attributes.HasFlag(UIMenuElementAttributes.Disabled);
            if (disabled == main.IsThumbnailViewVisible)
                throw new InvalidOperationException(
                    $"{scope} 相似聚类项可用性 {(!disabled ? "可用" : "置灰")} 与胶片栏可见 {main.IsThumbnailViewVisible} 不符");
            if (!root.BuildPhotoMenu().Handlers.ContainsKey("photo.similarity"))
                throw new InvalidOperationException($"{scope} 相似聚类项没有同源回调");
        }
        else if (similarityIndex >= 0)
        {
            throw new InvalidOperationException($"{scope} 当前形态不应含相似聚类项：{string.Join(" / ", titles)}");
        }
        // 合体组是两段：筛选段弹出与手机相同的三分组菜单，更多段与主图菜单同源（单个延迟元素）。
        if (!phoneForm)
        {
            if (root.FilterBar.CombinedGroup.Buttons.Count != 2)
                throw new InvalidOperationException(
                    $"{scope} 宽形态筛选合体组不是两个段：{root.FilterBar.CombinedGroup.Buttons.Count}");
            if (!root.FilterBar.CombinedGroup.UsesSharedGlass
                || root.FilterBar.CombinedGroup.Buttons.Any(button => !button.PointerInteractionEnabled || button.PointerStyleProvider == null))
                throw new InvalidOperationException($"{scope} 宽形态筛选合体未使用单一系统玻璃背景与逐段指针交互");
            if (!ReferenceEquals(root.FilterBar.CombinedGroup.Buttons[0], root.FilterBar.FilterButton)
                || !ReferenceEquals(root.FilterBar.CombinedGroup.Buttons[1], root.FilterBar.MoreButton))
                throw new InvalidOperationException($"{scope} 宽形态合体组两段不是筛选 / 更多");
            if (root.FilterBar.FilterButton.Hidden || root.FilterBar.MoreButton.Hidden)
                throw new InvalidOperationException($"{scope} 宽形态筛选 / 更多段被隐藏");
            VerifyFilterMenu(root.FilterBar.FilterButton, scope);
        }
        else
        {
            if (root.PhoneFilterButton.MenuSnapshot == null)
                throw new InvalidOperationException($"{scope} 手机筛选圆按钮没有菜单");
            if (root.PhoneFilterSegment.MenuSnapshot == null)
                throw new InvalidOperationException($"{scope} 手机合体筛选段没有菜单");
            if (!root.PhoneFilterButton.ShowsMenuAsPrimaryAction || !root.PhoneFilterSegment.ShowsMenuAsPrimaryAction
                || !root.PhoneMoreButton.ShowsMenuAsPrimaryAction || !root.PhoneMoreSegment.ShowsMenuAsPrimaryAction)
                throw new InvalidOperationException($"{scope} 手机筛选 / 更多主操作接线不符");
            if (root.PhoneMoreButton.Menu == null) throw new InvalidOperationException($"{scope} 手机更多圆按钮没有菜单");
            if (root.PhoneMoreSegment.Menu == null) throw new InvalidOperationException($"{scope} 手机合体更多段没有菜单");
            if (Has(root.PhoneSlots.FilterMoreGroup) && root.PhoneFilterMoreGroup.Buttons.Count != 2)
                throw new InvalidOperationException(
                    $"{scope} 手机横屏合体按钮不是两个段：{root.PhoneFilterMoreGroup.Buttons.Count}");
            VerifyFilterMenu(root.PhoneFilterButton, scope);
            VerifyFilterMenu(root.PhoneFilterSegment, scope);
        }
    }

    /// <summary>
    /// 筛选菜单结构：三个内联分组（排序方式并列大按钮 / 图标多选星级条件 / 图标单选方向），
    /// 每组至少一个选项；实际呈现保持系统菜单，此处只核对结构。
    /// </summary>
    /// <param name="button">带菜单的筛选入口。</param>
    /// <param name="scope">报告范围名。</param>
    private static void VerifyFilterMenu(iOSMenuButton button, string scope)
    {
        if (!button.ShowsMenuAsPrimaryAction)
            throw new InvalidOperationException($"{scope} 筛选按钮未使用系统菜单主操作");
        var menu = button.MenuSnapshot ?? throw new InvalidOperationException($"{scope} 筛选按钮没有菜单");
        if (menu.Children.Length != 3)
            throw new InvalidOperationException($"{scope} 筛选菜单应为三个内联分组，实际 {menu.Children.Length}");
        var groups = menu.Children.OfType<UIMenu>().ToArray();
        if (groups.Length != 3)
            throw new InvalidOperationException($"{scope} 筛选菜单分组不是三个 UIMenu");
        for (int index = 0; index < groups.Length; index++)
        {
            var sub = groups[index];
            bool singleSelection = (sub.Options & UIMenuOptions.SingleSelection) != 0;
            bool expectedSingleSelection = index != 1;
            if ((sub.Options & UIMenuOptions.DisplayInline) == 0 || singleSelection != expectedSingleSelection)
                throw new InvalidOperationException($"{scope} 筛选分组 {index} 的单选配置不符：{sub.Options}");
            if (sub.Children.Length == 0)
                throw new InvalidOperationException($"{scope} 筛选分组为空");
            if (index == 0 && sub.PreferredElementSize != UIMenuElementSize.Medium)
                throw new InvalidOperationException($"{scope} 排序方式分组未使用并列大按钮尺寸：{sub.PreferredElementSize}");
            foreach (var element in sub.Children)
            {
                if (element is not UIAction action)
                    throw new InvalidOperationException($"{scope} 筛选项不是 UIAction");
                if ((action.Attributes & UIMenuElementAttributes.KeepsMenuPresented) == 0)
                    throw new InvalidOperationException($"{scope} 筛选项「{action.Title}」未保持菜单展开");
                if (action.Image == null)
                    throw new InvalidOperationException($"{scope} 筛选项「{action.Title}」缺少系统图标");
            }
        }
    }

    /// <summary>筛选菜单写回：直接调用排序动作处理器，共享筛选状态改变后按钮菜单的新选项转为勾选。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="lines">报告行。</param>
    private static async Task VerifyFilterMutationAsync(iOSNativeRootViewController root, MainViewModel main, List<string> lines)
    {
        var filter = main.FileVM.FilterBar;
        var original = filter.SortMode;
        var target = filter.SortModes.Select(option => (SortMode)option.Value).FirstOrDefault(value => value != original);
        if (target == original) throw new InvalidOperationException("筛选菜单只有一个排序选项，无法核对写回");
        var result = iOSFilterMenu.Build(filter);
        if (!result.Handlers.TryGetValue($"sort:{target}", out var handler))
            throw new InvalidOperationException($"筛选菜单缺少 sort:{target} 的处理器");
        await UiDispatcher.InvokeAsync(handler);
        await WaitAsync(() => filter.SortMode == target, "排序写回共享筛选状态");
        string title = filter.SortModes.First(option => (SortMode)option.Value == target).DisplayName;
        await WaitAsync(() =>
        {
            var menu = root.PhoneFilterSegment.MenuSnapshot;
            return menu != null && SortAction(menu, title) is { State: UIMenuElementState.On };
        }, $"按钮菜单「{title}」转为勾选");
        lines.Add($"PASS 筛选菜单模型：sort:{target} 写回共享状态，菜单 action「{title}」为勾选；不代表展开菜单的屏上刷新");
        await UiDispatcher.InvokeAsync(() => filter.SortMode = original);
        await WaitAsync(() => filter.SortMode == original, "排序还原");
        filterMutationChecked = true;
    }

    /// <summary>在筛选菜单的排序分组里按标题查找 action。</summary>
    /// <param name="menu">筛选菜单。</param>
    /// <param name="title">选项标题。</param>
    /// <returns>命中的 action；没有返回 null。</returns>
    private static UIAction? SortAction(UIMenu menu, string title)
        => menu.Children.OfType<UIMenu>().SelectMany(group => group.Children.OfType<UIAction>())
            .FirstOrDefault(action => string.Equals(action.Title, title, StringComparison.Ordinal));

    /// <summary>切换配置后主图保持当前照片与归一化中心；适应区不变时物理倍率也不变。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="configs">配置清单。</param>
    private static async Task VerifySwitchKeepsPhotoAsync(iOSNativeRootViewController root, MainViewModel main, Config[] configs)
    {
        await ApplyConfigAsync(root, main, configs[0]);
        await ZoomBeyondFitAsync(root, 3);
        await UiDispatcher.InvokeAsync(() => root.Photo.CenterOnNormalizedPoint(.3, .7));
        await SettleAsync(root);
        var before = await UiDispatcher.InvokeAsync(() => (File: main.CurrentFile, Center: root.Photo.Viewport.CenterUV,
            Physical: root.Photo.PhysicalScale, Zoom: (double)root.Photo.ScrollView.ZoomScale, Fit: root.Photo.FitRect));
        if (Math.Abs(before.Center.U - .3) > .02 || Math.Abs(before.Center.V - .7) > .02)
            throw new InvalidOperationException($"切换前未能把视口中心移到 (.3,.7)：({before.Center.U:0.###},{before.Center.V:0.###})");
        await ApplyConfigAsync(root, main, configs[1]);
        await SettleAsync(root);
        var after = await UiDispatcher.InvokeAsync(() => (File: main.CurrentFile, Center: root.Photo.Viewport.CenterUV,
            Physical: root.Photo.PhysicalScale, Zoom: (double)root.Photo.ScrollView.ZoomScale, Fit: root.Photo.FitRect));
        if (!ReferenceEquals(before.File, after.File))
            throw new InvalidOperationException($"切换配置后当前照片变化：{before.File?.Name} → {after.File?.Name}");
        if (Math.Abs(before.Center.U - after.Center.U) > .02 || Math.Abs(before.Center.V - after.Center.V) > .02)
            throw new InvalidOperationException($"切换配置后视口中心 ({before.Center.U:0.###},{before.Center.V:0.###}) → " +
                $"({after.Center.U:0.###},{after.Center.V:0.###}) 偏差超过 0.02");
        bool sameFit = Math.Abs((double)before.Fit.Width - (double)after.Fit.Width) <= Tolerance
            && Math.Abs((double)before.Fit.Height - (double)after.Fit.Height) <= Tolerance;
        if (sameFit)
        {
            if (Math.Abs(before.Physical - after.Physical) > Math.Max(.01, before.Physical * .01))
                throw new InvalidOperationException($"切换配置后物理倍率 {before.Physical:0.###} → {after.Physical:0.###}（适应区相同）");
        }
        else if (Math.Abs(before.Zoom - after.Zoom) > Math.Max(1e-3, before.Zoom * .01))
        {
            throw new InvalidOperationException($"切换配置后相对缩放 {before.Zoom:0.###} → {after.Zoom:0.###}（适应区变化）");
        }
        await UiDispatcher.InvokeAsync(() => root.Photo.FitToView());
        await SettleAsync(root);
    }

    /// <summary>放大到超过适应区后核对 contentInset 避让、极限偏移贴边并垫到栏位下方。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="lines">报告行。</param>
    private static async Task VerifyZoomedAsync(iOSNativeRootViewController root, List<string> lines)
    {
        await ZoomBeyondFitAsync(root, 2);
        await SettleAsync(root);
        if (root.Photo.IsFit) throw new InvalidOperationException("放大态检查仍处于适应态");
        var insets = root.Photo.FitInsets;
        var contentInset = root.Photo.ScrollView.ContentInset;
        if ((double)contentInset.Left < (double)insets.Left - Tolerance
            || (double)contentInset.Top < (double)insets.Top - Tolerance
            || (double)contentInset.Right < (double)insets.Right - Tolerance
            || (double)contentInset.Bottom < (double)insets.Bottom - Tolerance)
            throw new InvalidOperationException($"放大态 contentInset {Insets(contentInset)} 未包含适应区避让 {Insets(insets)}");
        var fit = root.Photo.FitArea;
        var displayed = await UiDispatcher.InvokeAsync(() => (Width: root.Photo.DisplayWidth * root.Photo.PointScale,
            Height: root.Photo.DisplayHeight * root.Photo.PointScale));
        var scroll = root.Photo.ScrollView;
        await UiDispatcher.InvokeAsync(() => scroll.SetContentOffset(new CGPoint(-(double)contentInset.Left, -(double)contentInset.Top), false));
        await SettleAsync(root);
        var corner = PhotoBounds(root.Photo);
        if (displayed.Width > (double)fit.Width + Tolerance && Math.Abs(corner.Left - (double)fit.X) > 1)
            throw new InvalidOperationException($"左极限照片 {Format(corner)} 未贴住适应区 {CGRect(fit)} 左边");
        if (displayed.Height > (double)fit.Height + Tolerance && Math.Abs(corner.Top - (double)fit.Y) > 1)
            throw new InvalidOperationException($"上极限照片 {Format(corner)} 未贴住适应区 {CGRect(fit)} 上边");
        if (corner.Right <= (double)fit.GetMaxX() + Tolerance && corner.Bottom <= (double)fit.GetMaxY() + Tolerance)
            throw new InvalidOperationException($"放大态照片 {Format(corner)} 没有超出适应区（栏位下方应仍有照片）");
        await UiDispatcher.InvokeAsync(() => scroll.SetContentOffset(new CGPoint(
            Math.Max(0, (double)scroll.ContentSize.Width - (double)scroll.Bounds.Width + (double)contentInset.Right),
            Math.Max(0, (double)scroll.ContentSize.Height - (double)scroll.Bounds.Height + (double)contentInset.Bottom)), false));
        await SettleAsync(root);
        var opposite = PhotoBounds(root.Photo);
        if (displayed.Width > (double)fit.Width + Tolerance && Math.Abs(opposite.Right - (double)fit.GetMaxX()) > 1)
            throw new InvalidOperationException($"右极限照片 {Format(opposite)} 未贴住适应区 {CGRect(fit)} 右边");
        if (displayed.Height > (double)fit.Height + Tolerance && Math.Abs(opposite.Bottom - (double)fit.GetMaxY()) > 1)
            throw new InvalidOperationException($"下极限照片 {Format(opposite)} 未贴住适应区 {CGRect(fit)} 下边");
        lines.Add($"PASS 放大态：contentInset {Insets(contentInset)} 含避让 {Insets(insets)}，极限偏移贴适应区且照片垫到栏位下方（{Format(corner)}）");
        await UiDispatcher.InvokeAsync(() => root.Photo.FitToView());
        await SettleAsync(root);
    }

    /// <summary>把主图放大到显示尺寸超过适应区（至少一轴），不改动视口中心语义。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="factor">相对适应区的放大倍数。</param>
    private static async Task ZoomBeyondFitAsync(iOSNativeRootViewController root, double factor)
    {
        double target = await UiDispatcher.InvokeAsync(() =>
        {
            root.Photo.FitToView();
            var viewport = root.Photo.Viewport;
            double width = root.Photo.DisplayWidth, height = root.Photo.DisplayHeight;
            double ratio = Math.Max((double)viewport.FitWidth / Math.Max(1, width), (double)viewport.FitHeight / Math.Max(1, height));
            double physical = ratio * (double)viewport.BackingScale * factor;
            root.Photo.ZoomToPhysical(physical);
            return physical;
        });
        await WaitAsync(() => !root.Photo.IsFit && Math.Abs(root.Photo.PhysicalScale - target) <= Math.Max(.02, target * .03),
            $"放大到超过适应区（目标物理 {target:0.###}，实际 {root.Photo.PhysicalScale:0.###}）");
        await SettleAsync(root);
    }

    /// <summary>两向横屏槽位水平镜像：x' = W − x − w，避让左右互换。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="scope">报告范围名。</param>
    /// <param name="lines">报告行。</param>
    private static void VerifyMirror(iOSNativeRootViewController root, string scope, List<string> lines)
    {
        if (notchLeftSlots is not { } left || notchLeftInput is not { } leftInput)
            throw new InvalidOperationException($"{scope} 缺少刘海在左的槽位记录，无法核对镜像");
        var right = root.PhoneSlots;
        var rightInput = root.PhoneSlotsInput;
        double width = root.Stage.Bounds.Width;
        if (Math.Abs(width - notchLeftWidth) > Tolerance)
            throw new InvalidOperationException($"{scope} 两个横屏配置窗口宽不同：{width:0.#} vs {notchLeftWidth:0.#}");
        // 外屏上下非对称（如折叠屏单侧大圆角+角部摄像头）在旋转 180° 后顶/底带读数互换，此时纵向坐标按各向自身带值核对，水平仍互为镜像。
        bool verticalSymmetric = Math.Abs(leftInput.LeadBand.Top - rightInput.LeadBand.Top) <= Tolerance
            && Math.Abs(leftInput.LeadBand.Bottom - rightInput.LeadBand.Bottom) <= Tolerance
            && Math.Abs(leftInput.ControlBand.Top - rightInput.ControlBand.Top) <= Tolerance
            && Math.Abs(leftInput.ControlBand.Bottom - rightInput.ControlBand.Bottom) <= Tolerance;
        var pairs = new (string Name, LayoutRect Left, LayoutRect Right)[]
        {
            ("Filter", left.Filter, right.Filter), ("More", left.More, right.More),
            ("FilterMoreGroup", left.FilterMoreGroup, right.FilterMoreGroup), ("Exif", left.Exif, right.Exif),
            ("Navigation", left.Navigation, right.Navigation), ("Rating", left.Rating, right.Rating),
            ("Commands", left.Commands, right.Commands), ("Filmstrip", left.Filmstrip, right.Filmstrip),
            ("Analysis", left.Analysis, right.Analysis), ("TopBar", left.TopBar, right.TopBar),
            ("BottomBar", left.BottomBar, right.BottomBar), ("LeadingBar", left.LeadingBar, right.LeadingBar),
            ("TrailingBar", left.TrailingBar, right.TrailingBar),
        };
        foreach (var (name, a, b) in pairs)
        {
            if (Has(a) != Has(b))
                throw new InvalidOperationException($"{scope} {name} 镜像后可见性变化：{Rect(a)} vs {Rect(b)}");
            if (!Has(a)) continue;
            double expectedX = width - a.X - a.Width;
            bool yMatch = !verticalSymmetric || Math.Abs(b.Y - a.Y) <= Tolerance;
            if (Math.Abs(b.X - expectedX) > Tolerance || !yMatch
                || Math.Abs(b.Width - a.Width) > Tolerance || Math.Abs(b.Height - a.Height) > Tolerance)
                throw new InvalidOperationException($"{scope} {name} 未镜像：左向 {Rect(a)}，右向 {Rect(b)}（期望 X={expectedX:0.#}）");
        }
        var la = left.PhotoAvoidance;
        var ra = right.PhotoAvoidance;
        if (Math.Abs(la.Left - ra.Right) > Tolerance || Math.Abs(la.Right - ra.Left) > Tolerance
            || Math.Abs(la.Top - ra.Top) > Tolerance || Math.Abs(la.Bottom - ra.Bottom) > Tolerance)
            throw new InvalidOperationException($"{scope} 主图避让未镜像：{la} vs {ra}");
        lines.Add($"PASS {scope}：刘海左/右两组槽位与主图避让互为{(verticalSymmetric ? "水平镜像" : "水平镜像（上下按非对称硬件边各自避让）")}（宽 {width:0.#}）");
    }

    /// <summary>
    /// 手机布局的验收截图：竖屏带 EXIF / EXIF 关闭（耳区）/ 四开关全关，
    /// 横屏刘海在左（胶片栏与 EXIF 开）/ 胶片栏关闭（入口合体常驻）/ 控制栏关闭，刘海在右各一张。
    /// </summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="workingExif">当前启用的 EXIF 显示项。</param>
    /// <param name="lines">报告行。</param>
    private static async Task CaptureStateShotsAsync(iOSNativeRootViewController root, MainViewModel main,
        HashSet<string> workingExif, List<string> lines)
    {
        var configs = BuildConfigs(phoneDevice: true);
        var stages = new (Config Config, Combo Combo, string Stage)[]
        {
            (configs[0], new Combo("shot-portrait-exif", true, true, false, true, true, false), "u3-portrait-exif"),
            (configs[0], new Combo("shot-portrait-analysis", true, true, true, true, true, false), "polish-portrait-analysis"),
            (configs[0], new Combo("shot-portrait-ear", true, true, false, true, false, false), "u3-portrait-ear"),
            (configs[0], new Combo("shot-portrait-all-off", false, false, false, true, false, false), "u3-portrait-all-off"),
            (configs[1], new Combo("shot-landscape-exif", true, true, false, true, true, false), "u3-landscape-notch-left-exif"),
            (configs[1], new Combo("shot-landscape-analysis-exif", true, true, true, true, true, false), "polish-landscape-analysis-exif"),
            (configs[1], new Combo("shot-landscape-analysis-no-exif", true, true, true, true, false, false), "polish-landscape-analysis-no-exif"),
            (configs[1], new Combo("shot-landscape-analysis-control-off", true, false, true, true, false, false), "polish-landscape-analysis-control-off"),
            (configs[1], new Combo("shot-landscape-analysis-alone", false, false, true, true, false, false), "polish-landscape-analysis-alone"),
            (configs[1], new Combo("shot-landscape-film-off", false, true, false, true, true, false), "u3-landscape-notch-left-film-off"),
            (configs[1], new Combo("shot-landscape-control-off", true, false, false, true, true, false), "u3-landscape-notch-left-control-off"),
            (configs[2], new Combo("shot-landscape-notch-right", true, true, false, true, true, false), "u3-landscape-notch-right-exif"),
        };
        foreach (var (config, combo, stage) in stages)
        {
            await ApplyConfigAsync(root, main, config);
            await ApplyComboAsync(root, main, combo, workingExif);
            if (stage.StartsWith("polish-landscape-", StringComparison.Ordinal))
            {
                await UiDispatcher.InvokeAsync(() => root.Photo.ZoomBy(4));
                await SettleAsync(root);
            }
            await HoldAsync(stage, lines);
        }
        lines.Add("PASS 定版截图：竖屏带 EXIF / 耳区 / 四开关全关，横屏刘海在左三态与刘海在右各一张");
    }

    /// <summary>iPhone 竖屏放大并平移到角落的截图（照片垫在栏位下方）。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="entryExif">进入检查时启用的 EXIF 项。</param>
    /// <param name="lines">报告行。</param>
    private static async Task CaptureZoomedShotAsync(iOSNativeRootViewController root, MainViewModel main, HashSet<string> workingExif, List<string> lines)
    {
        await ApplyConfigAsync(root, main, BuildConfigs(phoneDevice: true)[0]);
        await ApplyComboAsync(root, main, ShownCombo, workingExif);
        await ZoomBeyondFitAsync(root, 2);
        await UiDispatcher.InvokeAsync(() => root.Photo.CenterOnNormalizedPoint(.2, .25));
        await SettleAsync(root);
        await HoldAsync("zoomed-under-bars", lines);
        await UiDispatcher.InvokeAsync(() => root.Photo.FitToView());
        await SettleAsync(root);
    }

    /// <summary>收尾还原：方向、舞台、尺寸类别、布局模式、栏位显隐、EXIF 开关、EXIF 显示项与筛选状态。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="settings">进入本检查时的不可变设置快照。</param>
    /// <param name="film">进入时的胶片栏显隐。</param>
    /// <param name="control">进入时的控制栏显隐。</param>
    /// <param name="analysis">进入时的分析栏显隐。</param>
    /// <param name="exifVisible">进入时的手机 EXIF 开关。</param>
    /// <param name="entryExif">进入时启用的 EXIF 项。</param>
    /// <param name="orientation">进入时的界面方向。</param>
    /// <param name="sort">进入时的排序方式。</param>
    /// <param name="order">进入时的排序方向。</param>
    /// <param name="ratingFilter">进入时的星级筛选。</param>
    private static async Task RestoreAsync(iOSNativeRootViewController root, MainViewModel main, AppSettings settings,
        bool film, bool control, bool analysis, bool exifVisible, HashSet<string> entryExif,
        UIInterfaceOrientation orientation, SortMode sort, SortOrder order, IReadOnlySet<string> ratingFilter)
    {
        await UiDispatcher.InvokeAsync(() =>
        {
            root.StageWidthFraction = null;
            root.TraitOverrides.RemoveTrait<UITraitHorizontalSizeClass>();
            root.AvoidanceTuningOverride = null;
            root.FitInsetsOverride = null;
            main.Settings.ApplySnapshot(settings);
            main.IsThumbnailViewVisible = film;
            main.IsControlViewVisible = control;
            main.IsAnalysisViewVisible = analysis;
            main.IsExifViewVisible = exifVisible;
            foreach (var item in main.Settings.ExifDisplayItems)
            {
                bool enabled = entryExif.Contains(item.PropertyName);
                if (item.IsEnabled != enabled) item.IsEnabled = enabled;
            }
            main.FileVM.FilterBar.SortMode = sort;
            main.FileVM.FilterBar.SortOrder = order;
            main.FileVM.FilterBar.SelectedRatingFilters = ratingFilter;
            root.SupportedOrientationsOverride = null;
            root.SetNeedsUpdateOfSupportedInterfaceOrientations();
        });
        await SettleAsync(root);
        var mask = orientation switch
        {
            UIInterfaceOrientation.Portrait => UIInterfaceOrientationMask.Portrait,
            UIInterfaceOrientation.PortraitUpsideDown => UIInterfaceOrientationMask.PortraitUpsideDown,
            UIInterfaceOrientation.LandscapeLeft => UIInterfaceOrientationMask.LandscapeLeft,
            UIInterfaceOrientation.LandscapeRight => UIInterfaceOrientationMask.LandscapeRight,
            _ => UIInterfaceOrientationMask.Portrait,
        };
        if (CurrentOrientation(root) != orientation)
        {
            try
            {
                await RequestOrientationAsync(root, mask);
            }
            catch (InvalidOperationException exception)
            {
                Console.WriteLine("[NativeSmoke] form 收尾旋转未生效：" + exception.Message);
            }
        }
        await UiDispatcher.InvokeAsync(() =>
        {
            root.BuildControls();
            root.Photo.FitToView();
        });
        await SettleAsync(root);
    }

    /// <summary>记录一个截图检查点并停留，供外部脚本截图。</summary>
    /// <param name="stage">检查点名（与截图文件名一致）。</param>
    /// <param name="lines">报告行。</param>
    private static async Task HoldAsync(string stage, List<string> lines)
    {
        lines.Add($"STAGE {stage}");
        await WriteStageAsync(stage);
        await Task.Delay(StageHold);
    }

    /// <summary>写入当前截图阶段名（外部脚本据此截图）。</summary>
    /// <param name="stage">阶段名；<c>done</c> 表示验收结束。</param>
    private static Task WriteStageAsync(string stage)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pikro", "native-ui-snapshot-stage.txt");
        return File.WriteAllTextAsync(path, stage);
    }

    /// <summary>轮询等待条件成立，超时即失败。</summary>
    /// <param name="condition">条件。</param>
    /// <param name="label">等待标签。</param>
    private static async Task WaitAsync(Func<bool> condition, string label)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new InvalidOperationException($"等待超时：{label}");
    }

    /// <summary>等待一轮布局落地（UIKit 布局 + 共享 VM 通知）。</summary>
    /// <param name="root">原生根控制器。</param>
    private static async Task SettleAsync(iOSNativeRootViewController root)
    {
        await Task.Delay(120);
        await UiDispatcher.InvokeAsync(() =>
        {
            root.View!.LayoutIfNeeded();
            root.Stage.LayoutIfNeeded();
        });
        await Task.Delay(80);
    }

    /// <summary>当前界面方向（以 window scene 的有效几何为准）。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <returns>界面方向；无 scene 时为 Unknown。</returns>
    private static UIInterfaceOrientation CurrentOrientation(iOSNativeRootViewController root)
        => root.View?.Window?.WindowScene?.EffectiveGeometry?.InterfaceOrientation ?? UIInterfaceOrientation.Unknown;

    /// <summary>当前是否手机横屏排布。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <returns>手机横屏形态时为 true。</returns>
    private static bool IsLandscapeForm(iOSNativeRootViewController root)
        => root.Form == ScreenForm.PhoneLandscape;

    /// <summary>照片（含适应区内边距）在舞台坐标中的外接矩形。</summary>
    /// <param name="photo">主图宿主。</param>
    /// <returns>外接矩形。</returns>
    private static (double Left, double Top, double Right, double Bottom) PhotoBounds(iOSPhotoView photo)
    {
        double width = photo.DisplayWidth * photo.PointScale, height = photo.DisplayHeight * photo.PointScale;
        double centerX = (double)photo.Bounds.Width / 2 + photo.Viewport.PanX;
        double centerY = (double)photo.Bounds.Height / 2 + photo.Viewport.PanY;
        return (centerX - width / 2, centerY - height / 2, centerX + width / 2, centerY + height / 2);
    }

    /// <summary>视图在舞台坐标中的 frame。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="view">目标视图。</param>
    /// <returns>舞台坐标矩形。</returns>
    private static CGRect FrameInStage(iOSNativeRootViewController root, UIView view)
        => view.ConvertRectToView(view.Bounds, root.Stage);

    /// <summary>视图在舞台子视图中的层级序号：取视图所在的那个舞台直接子视图（手机玻璃控件在玻璃容器里）。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="view">目标视图。</param>
    /// <returns>舞台子视图序号，不在舞台内时为 -1。</returns>
    private static int StageIndex(iOSNativeRootViewController root, UIView view)
    {
        UIView? current = view;
        while (current != null && !ReferenceEquals(current.Superview, root.Stage)) current = current.Superview;
        return current == null ? -1 : Array.IndexOf(root.Stage.Subviews, current);
    }

    /// <summary>视图自身与全部祖先都未隐藏。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="view">目标视图。</param>
    /// <returns>实际可见时为 true。</returns>
    private static bool IsVisible(iOSNativeRootViewController root, UIView view)
    {
        for (UIView? current = view; current != null && !ReferenceEquals(current, root.View); current = current.Superview)
            if (current.Hidden) return false;
        return true;
    }

    /// <summary>槽位矩形是否非空。</summary>
    /// <param name="rect">槽位矩形。</param>
    /// <returns>宽度与高度都大于 0 时为 true。</returns>
    private static bool Has(LayoutRect rect) => rect.Width > 0 && rect.Height > 0;

    /// <summary>EXIF 块是否铺了栏底之上的浅白半透层 <c>color.toolbar.exif.overlay</c>。</summary>
    /// <param name="block">EXIF 块。</param>
    /// <param name="context">失败信息。</param>
    private static void RequireExifBlockTint(iOSExifBlock block, string context)
    {
        var expected = iOSColors.FromToken(DesignTokens.ColorToolbarExifOverlay).CGColor.Components ?? [];
        var actual = block.BackgroundColor?.CGColor.Components ?? [];
        if (actual.Length != expected.Length || actual.Length < 4
            || actual.Zip(expected).Any(pair => Math.Abs((double)(pair.First - pair.Second)) > .01))
            throw new InvalidOperationException(
                $"{context}叠色 {block.BackgroundColor} 与 color.toolbar.exif.overlay 不符");
    }

    /// <summary>两个共享矩形是否一致（±0.5）。</summary>
    /// <param name="left">矩形一。</param>
    /// <param name="right">矩形二。</param>
    /// <returns>一致时为 true。</returns>
    private static bool SameRect(LayoutRect left, LayoutRect right)
        => Has(left) == Has(right)
        && Math.Abs(left.X - right.X) <= Tolerance && Math.Abs(left.Y - right.Y) <= Tolerance
        && Math.Abs(left.Width - right.Width) <= Tolerance && Math.Abs(left.Height - right.Height) <= Tolerance;

    /// <summary>共享矩形转 UIKit 矩形。</summary>
    /// <param name="rect">共享矩形。</param>
    /// <returns>UIKit 矩形。</returns>
    private static CGRect ToCGRect(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>两个矩形是否实质相交（重叠超过半个点）。</summary>
    /// <param name="left">矩形一。</param>
    /// <param name="right">矩形二。</param>
    /// <returns>相交时为 true。</returns>
    private static bool Intersects(CGRect left, CGRect right)
    {
        double width = Math.Min((double)left.GetMaxX(), (double)right.GetMaxX()) - Math.Max((double)left.X, (double)right.X);
        double height = Math.Min((double)left.GetMaxY(), (double)right.GetMaxY()) - Math.Max((double)left.Y, (double)right.Y);
        return width > Tolerance && height > Tolerance;
    }

    /// <summary>矩形向外扩张。</summary>
    /// <param name="rect">矩形。</param>
    /// <param name="amount">扩张量（点）。</param>
    /// <returns>扩张后的矩形。</returns>
    private static CGRect Expand(CGRect rect, double amount)
        => amount <= 0 ? rect : rect.Inset((nfloat)(-amount), (nfloat)(-amount));

    /// <summary>外矩形是否完整包含内矩形。</summary>
    /// <param name="outer">外矩形。</param>
    /// <param name="inner">内矩形。</param>
    /// <returns>包含时为 true。</returns>
    private static bool Contains(CGRect outer, CGRect inner)
        => (double)inner.X >= (double)outer.X - Tolerance && (double)inner.Y >= (double)outer.Y - Tolerance
            && (double)inner.GetMaxX() <= (double)outer.GetMaxX() + Tolerance
            && (double)inner.GetMaxY() <= (double)outer.GetMaxY() + Tolerance;

    /// <summary>把菜单元素（含内联子菜单）摊平成标题序列，用于比较菜单内容。</summary>
    /// <param name="elements">顶层元素。</param>
    /// <returns>标题序列。</returns>
    private static List<string> Flatten(IEnumerable<UIMenuElement> elements)
    {
        var titles = new List<string>();
        foreach (var element in elements)
        {
            switch (element)
            {
                case UIMenu menu:
                    titles.Add("[menu]");
                    titles.AddRange(Flatten(menu.Children));
                    break;
                case UIAction action:
                    titles.Add(action.Title);
                    break;
            }
        }
        return titles;
    }

    /// <summary>菜单树里全部 action（按标识读取可用性与勾选）。</summary>
    /// <param name="elements">菜单元素。</param>
    /// <returns>按显示顺序展开的 action 列表。</returns>
    private static List<UIAction> FlattenActions(IEnumerable<UIMenuElement> elements)
    {
        var actions = new List<UIAction>();
        foreach (var element in elements)
        {
            switch (element)
            {
                case UIMenu menu:
                    actions.AddRange(FlattenActions(menu.Children));
                    break;
                case UIAction action:
                    actions.Add(action);
                    break;
            }
        }
        return actions;
    }

    /// <summary>主图菜单里带勾选态的 action（按标识读取当前勾选）。</summary>
    /// <param name="elements">菜单元素。</param>
    /// <returns>标识 → 是否勾选。</returns>
    private static Dictionary<string, bool> PhotoMenuStates(IEnumerable<UIMenuElement> elements)
    {
        var states = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            switch (element)
            {
                case UIMenu menu:
                    foreach (var (key, value) in PhotoMenuStates(menu.Children)) states[key] = value;
                    break;
                case UIAction { Identifier: { Length: > 0 } identifier } action:
                    states[identifier] = action.State == UIMenuElementState.On;
                    break;
            }
        }
        return states;
    }

    /// <summary>尺寸格式化。</summary>
    /// <param name="size">尺寸。</param>
    /// <returns>文本。</returns>
    private static string Size(CGSize size) => FormattableString.Invariant($"{size.Width:0.#}×{size.Height:0.#}");

    /// <summary>原生矩形尺寸格式化。</summary>
    /// <param name="rect">原生矩形。</param>
    /// <returns>文本。</returns>
    private static string Size(CGRect rect) => FormattableString.Invariant($"{rect.Width:0.#}×{rect.Height:0.#}");

    /// <summary>矩形格式化。</summary>
    /// <param name="rect">共享矩形。</param>
    /// <returns>文本。</returns>
    private static string Rect(LayoutRect rect) => FormattableString.Invariant($"{rect.X:0.#},{rect.Y:0.#} {rect.Width:0.#}×{rect.Height:0.#}");

    /// <summary>UIKit 安全区 → 共享四边值（左、上、右、下）。</summary>
    /// <param name="insets">系统安全区或注入值。</param>
    /// <returns>共享四边值。</returns>
    private static EdgeInsets Edges(UIEdgeInsets insets)
        => new((double)insets.Left, (double)insets.Top, (double)insets.Right, (double)insets.Bottom);

    /// <summary>UIKit 矩形格式化。</summary>
    /// <param name="rect">矩形。</param>
    /// <returns>文本。</returns>
    private static string CGRect(CGRect rect) => FormattableString.Invariant($"{rect.X:0.#},{rect.Y:0.#} {rect.Width:0.#}×{rect.Height:0.#}");

    /// <summary>照片外接矩形格式化。</summary>
    /// <param name="photo">外接矩形。</param>
    /// <returns>文本。</returns>
    private static string Format((double Left, double Top, double Right, double Bottom) photo)
        => FormattableString.Invariant($"{photo.Left:0.#},{photo.Top:0.#}→{photo.Right:0.#},{photo.Bottom:0.#}");

    /// <summary>内边距格式化。</summary>
    /// <param name="insets">内边距。</param>
    /// <returns>文本。</returns>
    private static string Insets(UIEdgeInsets insets)
        => FormattableString.Invariant($"T{insets.Top:0.#} L{insets.Left:0.#} B{insets.Bottom:0.#} R{insets.Right:0.#}");

    /// <summary>开关格式化。</summary>
    /// <param name="value">状态。</param>
    /// <returns>文本。</returns>
    private static string OnOff(bool value) => value ? "开" : "关";

    /// <summary>尺寸类别格式化。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <returns>文本。</returns>
    private static string TraitSizes(iOSNativeRootViewController root)
        => $"{root.TraitCollection.HorizontalSizeClass}/{root.TraitCollection.VerticalSizeClass}";
}
