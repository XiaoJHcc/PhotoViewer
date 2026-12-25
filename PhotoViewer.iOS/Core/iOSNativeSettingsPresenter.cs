using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Settings;
using UIKit;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// iOS 原生设置页展示器。
/// 负责以系统半屏浮窗形式承载共享设置 ViewModel 的原生编辑界面。
/// </summary>
public sealed class iOSNativeSettingsPresenter : INativeSettingsPresenter
{
    private NativeSettingsSession? _session;

    /// <summary>
    /// 尝试展示 iOS 原生设置页。
    /// </summary>
    /// <param name="settings">共享层设置 ViewModel。</param>
    /// <returns>成功接管展示时返回 true，否则返回 false。</returns>
    public bool TryPresent(SettingsViewModel settings)
    {
        var presentingController = iOSViewControllerLocator.GetPresentingController();
        if (presentingController == null)
        {
            return false;
        }

        void Present()
        {
            if (FindExistingSettingsController(presentingController) != null)
            {
                return;
            }

            if (iOSViewControllerLocator.GetTopMostViewController() is not { } topController)
            {
                return;
            }

            // 同一时刻只保留一份工作副本；关闭后由 Closed 清空，下次展示重建。
            var session = _session ??= new NativeSettingsSession(settings);
            var rootController = new iOSNativeSettingsRootViewController(session, settings, Closed);
            var navigationController = new iOSNativeSettingsNavigationController(rootController, rootController);
            // SETTINGS-03：设置页固定深色，不随系统亮/暗切换（与工具页同一口径）。
            navigationController.OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
            ConfigureSheetPresentation(navigationController.SheetPresentationController);

            topController.PresentViewController(navigationController, true, null);
        }

        if (NSThread.IsMain)
        {
            Present();
        }
        else
        {
            UIApplication.SharedApplication.BeginInvokeOnMainThread(Present);
        }

        return true;
    }

    /// <summary>设置页关闭且工作副本已提交/释放：丢弃会话引用，等待下次展示重建。</summary>
    private void Closed() => _session = null;

    /// <summary>
    /// 查找当前已经展示的原生设置导航控制器。
    /// </summary>
    /// <param name="rootController">当前宿主控制器。</param>
    /// <returns>已展示时返回导航控制器，否则返回 null。</returns>
    private static UINavigationController? FindExistingSettingsController(UIViewController rootController)
    {
        UIViewController? current = rootController;
        while (current != null)
        {
            if (current is UINavigationController navigationController &&
                navigationController.ViewControllers?.FirstOrDefault() is iOSNativeSettingsRootViewController)
            {
                return navigationController;
            }

            current = current.PresentedViewController;
        }

        return null;
    }

    /// <summary>
    /// 配置 iOS 半屏浮窗的 detents 与交互参数。
    /// 不覆写 <see cref="UISheetPresentationController.PreferredCornerRadius"/>，保持系统默认
    /// <see cref="UISheetPresentationControllerDetent.AutomaticDimension"/>，由 iOS 26 自动计算底部同心圆角与原生材质。
    /// </summary>
    /// <param name="sheetPresentationController">系统 Sheet 控制器。</param>
    internal static void ConfigureSheetPresentation(UISheetPresentationController? sheetPresentationController)
    {
        if (sheetPresentationController == null)
        {
            return;
        }

        sheetPresentationController.Detents =
        [
            UISheetPresentationControllerDetent.CreateMediumDetent(),
            UISheetPresentationControllerDetent.CreateLargeDetent(),
        ];
        sheetPresentationController.PrefersGrabberVisible = true;
        // SETTINGS-04：内容区滚动优先滚动列表，不借滚动拉大 sheet（收放由顶部把手/导航栏承担）。
        sheetPresentationController.PrefersScrollingExpandsWhenScrolledToEdge = false;
    }
}

/// <summary>
/// iOS 原生设置导航控制器。
/// 负责持有关闭代理与内容滚动守卫，确保内容区下滑不误关半屏，且系统下拉/关闭按钮都会统一提交并释放工作副本。
/// </summary>
internal sealed class iOSNativeSettingsNavigationController : UINavigationController
{
    private readonly iOSNativeSettingsDismissDelegate _dismissDelegate;
    private readonly iOSSheetScrollGuard _scrollGuard = new();

    /// <summary>内容区滚动守卫（验收核对内容滑动不触发关闭、把手与外部点击可关闭）。</summary>
    internal iOSSheetScrollGuard ScrollGuard => _scrollGuard;

    /// <summary>
    /// 初始化原生设置导航控制器。
    /// </summary>
    /// <param name="rootViewController">根控制器。</param>
    /// <param name="settingsRoot">设置页根控制器，关闭回写与释放由它统一负责。</param>
    public iOSNativeSettingsNavigationController(UIViewController rootViewController, iOSNativeSettingsRootViewController settingsRoot)
        : base(rootViewController)
    {
        ModalPresentationStyle = UIModalPresentationStyle.PageSheet;
        Delegate = _scrollGuard;
        _dismissDelegate = new iOSNativeSettingsDismissDelegate(this, settingsRoot);
    }

    /// <summary>
    /// 页面即将显示时挂接系统 dismiss 回调：presentation controller 在展示开始时才存在，
    /// 放在 viewDidLoad 会拿不到它，导致系统下拉关闭不回写设置。
    /// </summary>
    /// <param name="animated">系统动画标记。</param>
    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        _scrollGuard.Attach(TopViewController);
        if (PresentationController != null)
        {
            PresentationController.Delegate = _dismissDelegate;
        }
    }
}

/// <summary>
/// iOS 原生设置关闭代理。
/// 拦截内容区下滑到顶引起的误关闭，并统一处理关闭按钮与系统下拉收起后的设置提交。
/// </summary>
internal sealed class iOSNativeSettingsDismissDelegate : UIAdaptivePresentationControllerDelegate
{
    private readonly iOSNativeSettingsNavigationController _navigation;
    private readonly iOSNativeSettingsRootViewController _root;

    /// <summary>
    /// 初始化关闭代理。
    /// </summary>
    /// <param name="navigation">设置导航控制器。</param>
    /// <param name="root">设置页根控制器。</param>
    public iOSNativeSettingsDismissDelegate(
        iOSNativeSettingsNavigationController navigation,
        iOSNativeSettingsRootViewController root)
    {
        _navigation = navigation;
        _root = root;
    }

    /// <summary>内容滚动手势期间不因下滑到顶误关半屏；顶部把手/导航栏下拉与外部点击正常放行。</summary>
    /// <param name="presentationController">当前展示控制器。</param>
    /// <returns>允许关闭时返回 true。</returns>
    public override bool ShouldDismiss(UIPresentationController presentationController)
        => _navigation.ScrollGuard.ShouldAllowDismiss(_navigation.TopViewController);

    /// <summary>
    /// 在系统 sheet 完成关闭后提交工作副本并释放会话（重复触发只执行一次）。
    /// </summary>
    /// <param name="presentationController">当前展示控制器。</param>
    public override void DidDismiss(UIPresentationController presentationController)
    {
        _ = _root.CloseAsync();
    }
}

/// <summary>
/// iOS 原生设置页根控制器。
/// 负责展示一级分组入口并提供关闭按钮。
/// </summary>
internal sealed class iOSNativeSettingsRootViewController : UITableViewController
{
    private readonly NativeSettingsSession _session;
    private readonly SettingsViewModel _source;
    private readonly SettingsViewModel _settings;
    private readonly Action _closed;

    private readonly (string Title, string Symbol, UIColor BadgeColor, Func<UIViewController> Factory)[] _items;

    /// <summary>当前编辑会话（测试缝：验收核对关闭回写后的设置传播）。</summary>
    internal NativeSettingsSession Session => _session;

    /// <summary>源设置实例（测试缝）。</summary>
    internal SettingsViewModel Source => _source;

    /// <summary>
    /// 初始化原生设置页根控制器。
    /// </summary>
    /// <param name="session">共享原生设置会话（关闭时一次性提交）。</param>
    /// <param name="source">共享层当前生效的设置实例。</param>
    /// <param name="closed">关闭完成回调，用于让展示器丢弃会话引用。</param>
    public iOSNativeSettingsRootViewController(NativeSettingsSession session, SettingsViewModel source, Action closed)
        : base(UITableViewStyle.InsetGrouped)
    {
        _session = session;
        _source = source;
        _closed = closed;
        _settings = session.WorkingSettings;
        _items =
        [
            (Strings.Settings.CategoryFile, AppleSymbolNames.ForBadge(AppleSymbolNames.Settings.File), UIColor.SystemBlue, () => new iOSNativeFileSettingsViewController(_settings)),
            (Strings.Settings.CategoryControl, AppleSymbolNames.ForBadge(AppleSymbolNames.Settings.Control), UIColor.SystemGray, () => new iOSNativeControlSettingsViewController(_settings)),
            (Strings.Settings.CategoryExif, AppleSymbolNames.ForBadge(AppleSymbolNames.Settings.Exif), UIColor.SystemOrange, () => new iOSNativeExifSettingsViewController(_settings)),
            (Strings.Settings.CategoryAi, AppleSymbolNames.ForBadge(AppleSymbolNames.Settings.Ai), UIColor.SystemPink, () => new iOSNativeAiSettingsViewController(_settings)),
        ];
    }

    private int _closedFlag;
    private Task? _closeTask;

    /// <summary>提交工作副本并释放会话；关闭按钮与系统下拉共用，重复调用只执行一次。</summary>
    internal Task CloseAsync() => _closeTask ??= CloseCoreAsync();

    private async Task CloseCoreAsync()
    {
        if (Interlocked.Exchange(ref _closedFlag, 1) != 0) return;
        try
        {
            View?.EndEditing(true);
            await _session.ApplyAsync().ConfigureAwait(false);
        }
        finally
        {
            _session.Dispose();
            _closed();
        }
    }

    /// <summary>
    /// 初始化导航栏与表格样式。
    /// </summary>
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        Title = Strings.Settings.Title;
        NavigationItem.RightBarButtonItem = new UIBarButtonItem(UIBarButtonSystemItem.Close, (_, _) =>
        {
            _ = CloseAsync();
            DismissViewController(true, null);
        });
        // 首页与子页、工具页统一用同一层系统分组背景，sheet 玻璃在各页取到相同材质。
        TableView.BackgroundColor = UIColor.SystemGroupedBackground;
        TableView.CellLayoutMarginsFollowReadableWidth = false;
    }

    /// <summary>页面被系统或代码关闭时兜底提交：覆盖不经关闭代理的程序化 dismiss，保证会话一定释放。</summary>
    /// <param name="animated">系统动画标记。</param>
    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (IsBeingDismissed || NavigationController?.IsBeingDismissed == true)
            _ = CloseAsync();
    }

    /// <summary>
    /// 返回分组数量。
    /// </summary>
    /// <param name="tableView">当前表格。</param>
    /// <returns>固定 1 个分组。</returns>
    public override nint NumberOfSections(UITableView tableView) => 1;

    /// <summary>
    /// 返回当前分组的行数。
    /// </summary>
    /// <param name="tableView">当前表格。</param>
    /// <param name="section">分组索引。</param>
    /// <returns>一级分类数量。</returns>
    public override nint RowsInSection(UITableView tableView, nint section) => _items.Length;

    /// <summary>
    /// 构建一级分类单元格。
    /// </summary>
    /// <param name="tableView">当前表格。</param>
    /// <param name="indexPath">目标索引。</param>
    /// <returns>配置完成的原生单元格。</returns>
    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        const string reuseIdentifier = "NativeSettingsRootCell";
        var cell = tableView.DequeueReusableCell(reuseIdentifier)
            ?? new UITableViewCell(UITableViewCellStyle.Default, reuseIdentifier);

        var item = _items[indexPath.Row];
        var configuration = UIListContentConfiguration.CellConfiguration;
        configuration.Text = item.Title;
        configuration.Image = iOSCategoryIconBadge.Create(item.Symbol, item.BadgeColor);
        configuration.ImageProperties.ReservedLayoutSize = new CGSize(iOSCategoryIconBadge.Size, iOSCategoryIconBadge.Size);
        cell.ContentConfiguration = configuration;
        cell.Accessory = UITableViewCellAccessory.DisclosureIndicator;
        return cell;
    }

    /// <summary>
    /// 响应一级分类点击并推入对应详情页。
    /// </summary>
    /// <param name="tableView">当前表格。</param>
    /// <param name="indexPath">被点击的索引。</param>
    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        NavigationController?.PushViewController(_items[indexPath.Row].Factory(), true);
    }
}

/// <summary>
/// 原生设置分组列表基类：直接继承系统 <see cref="UITableViewController"/>（<see cref="UITableViewStyle.InsetGrouped"/>），
/// 由 UIKit 统一承担圆角卡片、系统边距、发丝分隔线、导航栏滚动边缘模糊、底部安全区避让与分组内拖拽排序。
/// </summary>
internal abstract class iOSNativeSettingsFormViewController : UITableViewController
{
    /// <summary>拉条行内拉条的最小宽度（行宽不足时压缩标题而不是压掉拉条）。</summary>
    private const double SliderRowSliderMinWidth = 88;

    /// <summary>拉条行当前值的最小宽度（等宽数字右对齐）。</summary>
    private const double SliderRowValueMinWidth = 64;

    private readonly List<SettingsSection> _sections = [];

    /// <summary>共享设置 ViewModel。</summary>
    protected SettingsViewModel Settings { get; }

    /// <summary>当前页面的分组清单（子类与验收只读访问）。</summary>
    protected List<SettingsSection> Sections => _sections;

    /// <summary>初始化原生分组表单基类。</summary>
    /// <param name="settings">共享设置 ViewModel。</param>
    protected iOSNativeSettingsFormViewController(SettingsViewModel settings)
        : base(UITableViewStyle.InsetGrouped)
    {
        Settings = settings;
    }

    /// <summary>初始化原生分组列表、子页关闭按钮与空白点击收键盘手势。</summary>
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        NavigationItem.RightBarButtonItem = new UIBarButtonItem(UIBarButtonSystemItem.Close, (_, _) => DismissSettings());
        TableView.BackgroundColor = UIColor.SystemGroupedBackground;
        TableView.CellLayoutMarginsFollowReadableWidth = false;
        TableView.KeyboardDismissMode = UIScrollViewKeyboardDismissMode.Interactive;
        TableView.RowHeight = UITableView.AutomaticDimension;
        TableView.EstimatedRowHeight = (nfloat)iOSNativeSettingsMetrics.ListRowHeight;
        TableView.SectionHeaderHeight = UITableView.AutomaticDimension;
        TableView.SectionFooterHeight = UITableView.AutomaticDimension;

        var dismissKeyboard = new UITapGestureRecognizer(() => View?.EndEditing(true)) { CancelsTouchesInView = false };
        dismissKeyboard.Delegate = new iOSNonControlTapDelegate();
        TableView.AddGestureRecognizer(dismissKeyboard);

        RebuildContent();
    }

    private void DismissSettings()
    {
        if (NavigationController?.ViewControllers?.FirstOrDefault() is iOSNativeSettingsRootViewController root)
        {
            _ = root.CloseAsync();
        }
        DismissViewController(true, null);
    }

    public override void ViewWillDisappear(bool animated)
    {
        View?.EndEditing(true);
        base.ViewWillDisappear(animated);
    }

    /// <summary>子类构建原生分组列表的各个 section。</summary>
    /// <param name="sections">目标分组集合。</param>
    protected abstract void BuildSections(List<SettingsSection> sections);

    /// <summary>重新构建整页分组；保留用户滚动位置，不把长表单送回顶部。</summary>
    protected void RebuildContent()
    {
        var offset = TableView.ContentOffset;
        bool hadLayout = TableView.Bounds.Height > 0 && TableView.ContentSize.Height > 0;
        _sections.Clear();
        BuildSections(_sections);
        bool hasReorderable = _sections.Any(section => section.CanReorder);
        TableView.SetEditing(hasReorderable, false);
        TableView.AllowsSelectionDuringEditing = true;
        TableView.ReloadData();
        if (!hadLayout) return;

        TableView.LayoutIfNeeded();
        double minY = -(double)TableView.AdjustedContentInset.Top;
        double maxY = Math.Max(
            minY,
            (double)TableView.ContentSize.Height - (double)TableView.Bounds.Height + (double)TableView.AdjustedContentInset.Bottom);
        var clamped = new CGPoint(offset.X, Math.Clamp((double)offset.Y, minY, maxY));
        if (Math.Abs((double)(clamped.Y - TableView.ContentOffset.Y)) > .5)
            TableView.SetContentOffset(clamped, false);
    }

    /// <summary>按当前内容就地重算单元格高度（不调用 ReloadData，不打断输入框焦点）。</summary>
    protected void RefreshRowHeightsInPlace()
    {
        if (ViewIfLoaded?.Window == null) return;
        UIView.PerformWithoutAnimation(() =>
        {
            TableView.BeginUpdates();
            TableView.EndUpdates();
        });
    }

    /// <summary>查找指定分组在表格中的当前 section 索引；未挂入时返回 -1。</summary>
    /// <param name="section">目标分组。</param>
    /// <returns>section 索引或 -1。</returns>
    internal int SectionIndexOf(SettingsSection? section) => section == null ? -1 : _sections.IndexOf(section);

    public override nint NumberOfSections(UITableView tableView) => _sections.Count;

    public override nint RowsInSection(UITableView tableView, nint section)
        => section >= 0 && section < _sections.Count ? _sections[(int)section].RowCount : 0;

    public override string? TitleForHeader(UITableView tableView, nint section)
    {
        if (section < 0 || section >= _sections.Count) return null;
        var title = _sections[(int)section].HeaderTitle;
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    public override nfloat EstimatedHeightForHeader(UITableView tableView, nint section)
        => section >= 0 && section < _sections.Count && !string.IsNullOrWhiteSpace(_sections[(int)section].HeaderTitle) ? 32 : 0;

    public override UIView GetViewForFooter(UITableView tableView, nint section)
        => (section >= 0 && section < _sections.Count ? _sections[(int)section].FooterView : null)!;

    public override nfloat EstimatedHeightForFooter(UITableView tableView, nint section)
        => section >= 0 && section < _sections.Count && _sections[(int)section].FooterView != null ? 44 : 0;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
        => _sections[(int)indexPath.Section].GetCell(tableView, indexPath);

    public override nfloat GetHeightForRow(UITableView tableView, NSIndexPath indexPath)
        => _sections[(int)indexPath.Section].GetRowHeight(tableView, indexPath);

    public override nfloat EstimatedHeight(UITableView tableView, NSIndexPath indexPath)
        => _sections[(int)indexPath.Section].GetEstimatedRowHeight(tableView, indexPath);

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
        => _sections[(int)indexPath.Section].OnRowSelected(tableView, indexPath);

    public override UISwipeActionsConfiguration? GetTrailingSwipeActionsConfiguration(UITableView tableView, NSIndexPath indexPath)
        => indexPath.Section >= 0 && indexPath.Section < _sections.Count
            ? _sections[(int)indexPath.Section].GetTrailingSwipeActions(tableView, indexPath)
            : null;

    public override bool CanEditRow(UITableView tableView, NSIndexPath indexPath)
        => indexPath.Section >= 0 && indexPath.Section < _sections.Count && _sections[(int)indexPath.Section].CanReorder;

    public override bool CanMoveRow(UITableView tableView, NSIndexPath indexPath)
        => indexPath.Section >= 0 && indexPath.Section < _sections.Count && _sections[(int)indexPath.Section].CanReorder;

    public override UITableViewCellEditingStyle EditingStyleForRow(UITableView tableView, NSIndexPath indexPath)
        => UITableViewCellEditingStyle.None;

    public override bool ShouldIndentWhileEditing(UITableView tableView, NSIndexPath indexPath) => false;

    /// <summary>限制拖拽排序只在原分组内移动，不能跨分组拖出。</summary>
    public override NSIndexPath CustomizeMoveTarget(
        UITableView tableView,
        NSIndexPath sourceIndexPath,
        NSIndexPath proposedIndexPath)
    {
        if (proposedIndexPath.Section < sourceIndexPath.Section)
            return NSIndexPath.FromRowSection(0, sourceIndexPath.Section);
        if (proposedIndexPath.Section > sourceIndexPath.Section)
        {
            int lastRow = Math.Max(0, _sections[(int)sourceIndexPath.Section].RowCount - 1);
            return NSIndexPath.FromRowSection(lastRow, sourceIndexPath.Section);
        }
        return proposedIndexPath;
    }

    public override void MoveRow(UITableView tableView, NSIndexPath sourceIndexPath, NSIndexPath destinationIndexPath)
    {
        if (sourceIndexPath.Section != destinationIndexPath.Section) return;
        _sections[(int)sourceIndexPath.Section].OnMoveRow(tableView, (int)sourceIndexPath.Section, sourceIndexPath.Row, destinationIndexPath.Row);
    }

    /// <summary>创建原生静态行分组。</summary>
    /// <param name="title">分组标题；空字符串或 null 时不显示标题。</param>
    /// <param name="footerView">分组底部视图；可为 null。</param>
    /// <param name="rows">分组单元格列表。</param>
    /// <returns>原生静态分组。</returns>
    protected static SettingsSection CreateSection(string? title, UIView? footerView, params UITableViewCell[] rows)
        => new StaticRowsSection(title, rows, footerView);

    /// <summary>创建自定义内容单元格（撑满系统分组卡片，由系统给出圆角与材质）。</summary>
    /// <param name="content">单元格内容视图。</param>
    /// <returns>原生单元格。</returns>
    protected static UITableViewCell CreateCustomCell(UIView content)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        content.TranslatesAutoresizingMaskIntoConstraints = false;
        cell.ContentView.AddSubview(content);
        NSLayoutConstraint.ActivateConstraints(
        [
            content.TopAnchor.ConstraintEqualTo(cell.ContentView.TopAnchor),
            content.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LeadingAnchor),
            content.TrailingAnchor.ConstraintEqualTo(cell.ContentView.TrailingAnchor),
            content.BottomAnchor.ConstraintEqualTo(cell.ContentView.BottomAnchor),
        ]);
        return cell;
    }

    /// <summary>创建原生开关单元格（系统列表内容配置 + UISwitch 附件）。</summary>
    protected static UITableViewCell CreateSwitchRow(
        string title,
        string? subtitle,
        Func<bool> getter,
        Action<bool> setter,
        Action? onValueChanged = null)
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Subtitle, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        var configuration = UIListContentConfiguration.SubtitleCellConfiguration;
        configuration.Text = title;
        configuration.TextProperties.NumberOfLines = 0;
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            configuration.SecondaryText = subtitle;
            configuration.SecondaryTextProperties.Color = UIColor.SecondaryLabel;
            configuration.SecondaryTextProperties.NumberOfLines = 0;
        }
        cell.ContentConfiguration = configuration;

        var toggle = new UISwitch { On = getter() };
        toggle.ValueChanged += (_, _) =>
        {
            setter(toggle.On);
            onValueChanged?.Invoke();
        };
        cell.AccessoryView = toggle;
        return cell;
    }

    /// <summary>创建原生步进器单元格。</summary>
    protected static UITableViewCell CreateStepperRow(
        string title,
        string? subtitle,
        Func<int> getter,
        Action<int> setter,
        Func<int> minimumProvider,
        Func<int> maximumProvider,
        int step = 1,
        Func<int, string>? valueFormatter = null,
        Action? onValueChanged = null)
    {
        var valueLabel = CreateTrailingValueLabel();
        var stepper = new UIStepper { StepValue = step };
        stepper.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);

        void Refresh()
        {
            var minimum = minimumProvider();
            var maximum = Math.Max(minimum, maximumProvider());
            var value = Math.Clamp(getter(), minimum, maximum);

            stepper.MinimumValue = minimum;
            stepper.MaximumValue = maximum;
            stepper.Value = value;
            valueLabel.Text = valueFormatter?.Invoke(value) ?? value.ToString(CultureInfo.InvariantCulture);
        }

        stepper.ValueChanged += (_, _) =>
        {
            var minimum = minimumProvider();
            var maximum = Math.Max(minimum, maximumProvider());
            var newValue = Math.Clamp((int)Math.Round(stepper.Value), minimum, maximum);
            setter(newValue);
            Refresh();
            onValueChanged?.Invoke();
        };

        Refresh();

        var accessoryStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Alignment = UIStackViewAlignment.Center,
            Spacing = 10,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        accessoryStack.AddArrangedSubview(valueLabel);
        accessoryStack.AddArrangedSubview(stepper);

        return CreateAccessoryRow(title, subtitle, accessoryStack);
    }

    /// <summary>
    /// 创建原生滑条单元格：标题 → 弹性拉条 → 固定最小宽右对齐当前值，三者同行（SETTINGS-16）。
    /// 行宽不足时标题先换行收缩，拉条保有自己的最小宽度，不与数值叠压。
    /// </summary>
    protected static UITableViewCell CreateSliderRow(
        string title,
        string? subtitle,
        Func<int> getter,
        Action<int> setter,
        int minimum,
        int maximum,
        int step = 0,
        Func<int, string>? valueFormatter = null,
        Action? onValueChanged = null,
        Action? onEditingCompleted = null)
    {
        var cell = CreateRowCell();
        var contentStack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Alignment = UIStackViewAlignment.Center,
            Spacing = 12,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        var textStack = CreateTextStack(title, subtitle);
        textStack.SetContentCompressionResistancePriority(
            (float)UILayoutPriority.DefaultLow, UILayoutConstraintAxis.Horizontal);

        var valueLabel = CreateTrailingValueLabel();
        valueLabel.TextAlignment = UITextAlignment.Right;
        valueLabel.Lines = 1;
        valueLabel.SetContentHuggingPriority((float)UILayoutPriority.DefaultHigh, UILayoutConstraintAxis.Horizontal);
        valueLabel.SetContentCompressionResistancePriority(
            (float)UILayoutPriority.DefaultHigh + 1, UILayoutConstraintAxis.Horizontal);

        var slider = new UISlider
        {
            MinValue = minimum,
            MaxValue = maximum,
            Continuous = true,
        };
        slider.SetContentHuggingPriority((float)UILayoutPriority.DefaultLow - 1, UILayoutConstraintAxis.Horizontal);
        slider.SetContentCompressionResistancePriority(
            (float)UILayoutPriority.DefaultLow - 1, UILayoutConstraintAxis.Horizontal);

        contentStack.AddArrangedSubview(textStack);
        contentStack.AddArrangedSubview(slider);
        contentStack.AddArrangedSubview(valueLabel);

        var sliderMinimum = slider.WidthAnchor.ConstraintGreaterThanOrEqualTo((nfloat)SliderRowSliderMinWidth);
        var valueMinimum = valueLabel.WidthAnchor.ConstraintGreaterThanOrEqualTo((nfloat)SliderRowValueMinWidth);
        sliderMinimum.Priority = (float)UILayoutPriority.DefaultHigh;
        valueMinimum.Priority = (float)UILayoutPriority.DefaultHigh;
        NSLayoutConstraint.ActivateConstraints([sliderMinimum, valueMinimum]);

        int Snap(double raw)
        {
            var value = Math.Clamp((int)Math.Round(raw), minimum, maximum);
            if (step <= 0) return value;

            var steps = (int)Math.Round((value - minimum) / (double)step, MidpointRounding.AwayFromZero);
            return Math.Clamp(minimum + (steps * step), minimum, maximum);
        }

        void Refresh()
        {
            var value = Snap(getter());
            slider.Value = value;
            valueLabel.Text = valueFormatter?.Invoke(value) ?? value.ToString(CultureInfo.InvariantCulture);
        }

        slider.ValueChanged += (_, _) =>
        {
            setter(Snap(slider.Value));
            Refresh();
            onValueChanged?.Invoke();
        };

        slider.TouchUpInside += (_, _) => onEditingCompleted?.Invoke();
        slider.TouchUpOutside += (_, _) => onEditingCompleted?.Invoke();
        slider.TouchCancel += (_, _) => onEditingCompleted?.Invoke();

        Refresh();

        cell.ContentView.AddSubview(contentStack);
        NSLayoutConstraint.ActivateConstraints(
        [
            contentStack.TopAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            contentStack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            contentStack.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            contentStack.BottomAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
        ]);

        return cell;
    }

    /// <summary>验收：用同一构建器生成一条滑条单元格（不挂到页面），用于核对同行几何与间距。</summary>
    internal UITableViewCell CreateSliderRowForChecks(string title, string valueText)
        => CreateSliderRow(title, null, () => 85, _ => { }, 75, 95, valueFormatter: _ => valueText);

    protected static UITableViewCell CreateAccessoryRow(string title, string? subtitle, UIView? accessoryView)
    {
        var cell = CreateRowCell();
        var textStack = CreateTextStack(title, subtitle);
        cell.ContentView.AddSubview(textStack);

        var minHeight = cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44);
        minHeight.Priority = 999;

        var constraints = new List<NSLayoutConstraint>
        {
            minHeight,
            textStack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            textStack.TopAnchor.ConstraintGreaterThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            textStack.BottomAnchor.ConstraintLessThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            textStack.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
        };

        if (accessoryView != null)
        {
            accessoryView.TranslatesAutoresizingMaskIntoConstraints = false;
            cell.ContentView.AddSubview(accessoryView);
            constraints.Add(textStack.TrailingAnchor.ConstraintLessThanOrEqualTo(accessoryView.LeadingAnchor, -12));
            constraints.Add(accessoryView.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor));
            constraints.Add(accessoryView.TopAnchor.ConstraintGreaterThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor));
            constraints.Add(accessoryView.BottomAnchor.ConstraintLessThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor));
            constraints.Add(accessoryView.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor));
        }
        else
        {
            constraints.Add(textStack.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor));
        }

        NSLayoutConstraint.ActivateConstraints(constraints.ToArray());
        return cell;
    }

    protected static UITableViewCell CreateRowCell()
    {
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        cell.ContentView.DirectionalLayoutMargins = new NSDirectionalEdgeInsets(10, 16, 10, 16);
        return cell;
    }

    private static UIStackView CreateTextStack(string title, string? subtitle)
    {
        var stack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 4,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        stack.AddArrangedSubview(new UILabel
        {
            Text = title,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false,
        });

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            stack.AddArrangedSubview(new UILabel
            {
                Text = subtitle,
                Font = UIFont.PreferredFootnote!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.SecondaryLabel,
                Lines = 0,
                TranslatesAutoresizingMaskIntoConstraints = false,
            });
        }

        return stack;
    }

    protected static UILabel CreateTrailingValueLabel() => new()
    {
        Font = UIFontMetrics.DefaultMetrics.GetScaledFont(
            UIFont.MonospacedDigitSystemFontOfSize(14, UIFontWeight.Medium)!),
        AdjustsFontForContentSizeCategory = true,
        TextColor = UIColor.SecondaryLabel,
        Lines = 1,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    /// <summary>原生分组表内的单个 section 契约。</summary>
    internal abstract class SettingsSection
    {
        private readonly UIView? _footerView;

        internal string? HeaderTitle { get; }
        internal virtual UIView? FooterView => _footerView;
        internal virtual bool CanReorder => false;
        internal abstract int RowCount { get; }

        protected SettingsSection(string? headerTitle, UIView? footerView = null)
        {
            HeaderTitle = headerTitle;
            _footerView = footerView;
        }

        internal abstract UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath);
        internal virtual nfloat GetRowHeight(UITableView tableView, NSIndexPath indexPath) => UITableView.AutomaticDimension;
        internal virtual nfloat GetEstimatedRowHeight(UITableView tableView, NSIndexPath indexPath)
            => (nfloat)iOSNativeSettingsMetrics.ListRowHeight;
        internal virtual void OnRowSelected(UITableView tableView, NSIndexPath indexPath) { }
        internal virtual void OnMoveRow(UITableView tableView, int sectionIndex, int sourceRow, int destinationRow) { }
        internal virtual UISwipeActionsConfiguration? GetTrailingSwipeActions(UITableView tableView, NSIndexPath indexPath) => null;
    }

    /// <summary>静态单元格分组（开关、步进器、拉条、弹出按钮等）。</summary>
    internal sealed class StaticRowsSection(string? headerTitle, IReadOnlyList<UITableViewCell> rows, UIView? footerView = null)
        : SettingsSection(headerTitle, footerView)
    {
        internal IReadOnlyList<UITableViewCell> Rows => rows;
        internal override int RowCount => rows.Count;
        internal override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath) => rows[indexPath.Row];
    }

    /// <summary>可勾选、可选拖拽排序的原生分组（文件格式 / 控制栏功能 / 上一张下一张 / EXIF 显示）。</summary>
    internal sealed class CheckableListSection<TItem> : SettingsSection
    {
        private readonly Func<IReadOnlyList<TItem>> _itemsProvider;
        private readonly Func<TItem, string> _titleSelector;
        private readonly Func<TItem, string?> _subtitleSelector;
        private readonly Func<TItem, bool> _isEnabledGetter;
        private readonly Action<TItem, bool> _isEnabledSetter;
        private readonly Action<int, int> _moveAction;
        private readonly double _rowHeight;
        private readonly bool _showsSubtitle;
        private readonly bool _showsReorderControls;
        private readonly Func<TItem, UIImage?>? _leadingIconSelector;
        private readonly Func<TItem, UIView?>? _trailingAccessorySelector;
        private readonly Func<TItem, bool>? _isCheckmarkActiveSelector;
        private readonly Func<TItem, string?>? _accessibilityValueSelector;
        private readonly Action? _onChanged;

        internal CheckableListSection(
            string? headerTitle,
            Func<IReadOnlyList<TItem>> itemsProvider,
            Func<TItem, string> titleSelector,
            Func<TItem, string?> subtitleSelector,
            Func<TItem, bool> isEnabledGetter,
            Action<TItem, bool> isEnabledSetter,
            Action<int, int> moveAction,
            double rowHeight = 60,
            bool showsSubtitle = true,
            bool showsReorderControls = true,
            Func<TItem, UIImage?>? leadingIconSelector = null,
            Func<TItem, UIView?>? trailingAccessorySelector = null,
            Func<TItem, bool>? isCheckmarkActiveSelector = null,
            Func<TItem, string?>? accessibilityValueSelector = null,
            Action? onChanged = null)
            : base(headerTitle)
        {
            _itemsProvider = itemsProvider;
            _titleSelector = titleSelector;
            _subtitleSelector = subtitleSelector;
            _isEnabledGetter = isEnabledGetter;
            _isEnabledSetter = isEnabledSetter;
            _moveAction = moveAction;
            _rowHeight = rowHeight;
            _showsSubtitle = showsSubtitle;
            _showsReorderControls = showsReorderControls;
            _leadingIconSelector = leadingIconSelector;
            _trailingAccessorySelector = trailingAccessorySelector;
            _isCheckmarkActiveSelector = isCheckmarkActiveSelector;
            _accessibilityValueSelector = accessibilityValueSelector;
            _onChanged = onChanged;
        }

        internal override bool CanReorder => _showsReorderControls;
        internal override int RowCount => _itemsProvider().Count;

        internal override nfloat GetRowHeight(UITableView tableView, NSIndexPath indexPath) => UITableView.AutomaticDimension;

        internal override nfloat GetEstimatedRowHeight(UITableView tableView, NSIndexPath indexPath) => (nfloat)_rowHeight;

        internal override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
        {
            var reuseIdentifier = _showsSubtitle
                ? "SettingsCheckableSubtitleCell"
                : "SettingsCheckableDefaultCell";
            var cell = tableView.DequeueReusableCell(reuseIdentifier) as iOSNativeCheckableSettingsCell
                ?? new iOSNativeCheckableSettingsCell(reuseIdentifier, _showsSubtitle, _rowHeight);
            ConfigureCell(tableView, cell, (int)indexPath.Section, (int)indexPath.Row);
            return cell;
        }

        internal void ConfigureCell(UITableView tableView, iOSNativeCheckableSettingsCell cell, int sectionIndex, int row)
        {
            var items = _itemsProvider();
            if (row < 0 || row >= items.Count) return;
            var item = items[row];
            cell.Configure(
                title: _titleSelector(item),
                subtitle: _showsSubtitle ? _subtitleSelector(item) : null,
                isEnabled: _isEnabledGetter(item),
                accessibilityValue: _accessibilityValueSelector?.Invoke(item),
                icon: _leadingIconSelector?.Invoke(item),
                checkmarkActive: _isCheckmarkActiveSelector?.Invoke(item) ?? true);
            cell.ShowsReorderControl = _showsReorderControls;
            cell.SetTrailingAccessory(_trailingAccessorySelector?.Invoke(item));
            cell.AccessibilityCustomActions = BuildReorderAccessibilityActions(tableView, sectionIndex, row, items.Count);
        }

        private UIAccessibilityCustomAction[]? BuildReorderAccessibilityActions(
            UITableView tableView, int sectionIndex, int row, int count)
        {
            if (!_showsReorderControls || count <= 1 || sectionIndex < 0) return null;
            var actions = new List<UIAccessibilityCustomAction>(2);
            if (row > 0)
            {
                actions.Add(new UIAccessibilityCustomAction(Strings.Settings.HotkeyMoveUp, (UIAccessibilityCustomActionHandler)(_ =>
                {
                    PerformMove(tableView, sectionIndex, row, row - 1);
                    return true;
                })));
            }
            if (row + 1 < count)
            {
                actions.Add(new UIAccessibilityCustomAction(Strings.Settings.HotkeyMoveDown, (UIAccessibilityCustomActionHandler)(_ =>
                {
                    PerformMove(tableView, sectionIndex, row, row + 1);
                    return true;
                })));
            }
            return actions.Count > 0 ? actions.ToArray() : null;
        }

        private void PerformMove(UITableView tableView, int sectionIndex, int sourceRow, int destinationRow)
        {
            _moveAction(sourceRow, destinationRow);
            tableView.BeginUpdates();
            tableView.MoveRow(
                NSIndexPath.FromRowSection(sourceRow, sectionIndex),
                NSIndexPath.FromRowSection(destinationRow, sectionIndex));
            tableView.EndUpdates();
            RefreshInPlace(tableView, sectionIndex);
            _onChanged?.Invoke();
        }

        /// <summary>就地刷新当前分组可见行的内容与附件（不重建单元格、不重置滚动位置）。</summary>
        internal void RefreshInPlace(UITableView tableView, int sectionIndex)
        {
            if (sectionIndex < 0) return;
            foreach (var cell in tableView.VisibleCells)
            {
                if (tableView.IndexPathForCell(cell) is { } indexPath
                    && indexPath.Section == sectionIndex
                    && cell is iOSNativeCheckableSettingsCell checkable)
                {
                    ConfigureCell(tableView, checkable, sectionIndex, (int)indexPath.Row);
                }
            }
        }

        internal override void OnRowSelected(UITableView tableView, NSIndexPath indexPath)
        {
            tableView.DeselectRow(indexPath, true);
            var item = _itemsProvider()[indexPath.Row];
            _isEnabledSetter(item, !_isEnabledGetter(item));
            RefreshInPlace(tableView, indexPath.Section);
            _onChanged?.Invoke();
        }

        internal override void OnMoveRow(UITableView tableView, int sectionIndex, int sourceRow, int destinationRow)
        {
            _moveAction(sourceRow, destinationRow);
            RefreshInPlace(tableView, sectionIndex);
            _onChanged?.Invoke();
        }
    }
}

/// <summary>
/// iOS 原生文件设置页。
/// </summary>
internal sealed class iOSNativeFileSettingsViewController : iOSNativeSettingsFormViewController
{
    private UILabel? _performanceInfo;
    private UILabel? _cacheInfo;
    private bool _infoRefreshHooked;
    private SettingsSection? _fileFormatSection;

    /// <summary>文件格式分组的当前 section 索引（验收定位真实分组）。</summary>
    internal int FileFormatSectionIndex => SectionIndexOf(_fileFormatSection);

    public iOSNativeFileSettingsViewController(SettingsViewModel settings)
        : base(settings)
    {
    }

    protected override void BuildSections(List<SettingsSection> sections)
    {
        Title = Strings.Settings.CategoryFile;

        sections.Add(CreateSection(
            null,
            null,
            CreateSwitchRow(
                Strings.Settings.FileSameNameTitle,
                Strings.Settings.FileSameNameSubtitle,
                () => Settings.SameNameAsOnePhoto,
                value => Settings.SameNameAsOnePhoto = value)));

        _fileFormatSection = new CheckableListSection<SettingsViewModel.FileFormatItem>(
            headerTitle: Strings.Settings.FileFormatsHeader,
            itemsProvider: () => Settings.FileFormats,
            titleSelector: item => item.DisplayName,
            subtitleSelector: item => item.ExtensionsText,
            isEnabledGetter: item => item.IsEnabled,
            isEnabledSetter: (item, value) => item.IsEnabled = value,
            moveAction: Settings.MoveFileFormat,
            rowHeight: 60,
            showsSubtitle: true,
            showsReorderControls: true);
        sections.Add(_fileFormatSection);

        var performanceControl = new UISegmentedControl(
            Settings.PerformanceModes.Select(mode => mode.DisplayName).ToArray())
        {
            SelectedSegment = IndexOfPerformanceMode(Settings.PerformanceMode),
        };
        performanceControl.SizeToFit();
        performanceControl.ValueChanged += (_, _) =>
        {
            var index = (int)performanceControl.SelectedSegment;
            if (index >= 0 && index < Settings.PerformanceModes.Count)
                Settings.PerformanceMode = Settings.PerformanceModes[index].Value;
        };

        var cacheRows = new List<UITableViewCell>
        {
            CreateAccessoryRow(Strings.Settings.FilePerformanceMode, null, performanceControl),
        };

        UITableViewHeaderFooterView? footer = null;
        if (Settings.ShowsCacheLimits)
        {
            var performanceInfo = CreateInfoLabel();
            var cacheInfo = CreateInfoLabel();
            _performanceInfo = performanceInfo;
            _cacheInfo = cacheInfo;
            HookInfoRefresh();

            cacheRows.Add(CreateSliderRow(
                Strings.Settings.FileCacheMemory,
                null,
                () => Settings.BitmapCacheMaxMemoryGB,
                value => Settings.BitmapCacheMaxMemoryGB = value,
                SettingsDocumentCodec.MinimumCacheMemoryGB,
                SettingsDocumentCodec.MaximumCacheMemoryGB,
                1,
                valueFormatter: Strings.Format.Gigabytes,
                onValueChanged: RefreshInfoLabels,
                onEditingCompleted: RebuildContent));
            footer = CreateCacheFooterView(performanceInfo, cacheInfo);
            RefreshInfoLabels();
        }
        else
        {
            _performanceInfo = null;
            _cacheInfo = null;
        }

        sections.Add(CreateSection(Strings.Settings.FileCacheGroup, footer, cacheRows.ToArray()));
    }

    private int IndexOfPerformanceMode(PerformanceMode mode)
    {
        for (int index = 0; index < Settings.PerformanceModes.Count; index++)
        {
            if (Settings.PerformanceModes[index].Value == mode) return index;
        }
        return 1;
    }

    /// <summary>分组脚注容器：用原生 <see cref="UITableViewHeaderFooterView"/> 承接系统分组左右边距。</summary>
    private static UITableViewHeaderFooterView CreateCacheFooterView(UILabel performanceInfo, UILabel cacheInfo)
    {
        var footer = new UITableViewHeaderFooterView();
        var stack = new UIStackView([performanceInfo, cacheInfo])
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        footer.ContentView.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            stack.TopAnchor.ConstraintEqualTo(footer.ContentView.TopAnchor, 10),
            stack.LeadingAnchor.ConstraintEqualTo(footer.ContentView.LayoutMarginsGuide.LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(footer.ContentView.LayoutMarginsGuide.TrailingAnchor),
            stack.BottomAnchor.ConstraintEqualTo(footer.ContentView.BottomAnchor, -20),
        ]);
        return footer;
    }

    /// <summary>能力提示行：多行文本整段换行，不截断，支持动态字体。</summary>
    private static UILabel CreateInfoLabel() => new()
    {
        Font = UIFont.PreferredFootnote!,
        AdjustsFontForContentSizeCategory = true,
        TextColor = UIColor.SecondaryLabel,
        Lines = 0,
        LineBreakMode = UILineBreakMode.WordWrap,
        TranslatesAutoresizingMaskIntoConstraints = false,
    };

    private void HookInfoRefresh()
    {
        if (_infoRefreshHooked) return;
        _infoRefreshHooked = true;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(SettingsViewModel.PerformanceBudgetInfo)
            or nameof(SettingsViewModel.PerformanceBudgetInfoLevel)
            or nameof(SettingsViewModel.BitmapCacheCountInfo)
            or nameof(SettingsViewModel.BitmapCacheCountInfoLevel))) return;
        if (NSThread.IsMain) RefreshInfoLabels();
        else BeginInvokeOnMainThread(RefreshInfoLabels);
    }

    private void RefreshInfoLabels()
    {
        bool heightChanged = false;
        string budgetText = Settings.PerformanceBudgetInfo;
        var budgetColor = InfoColor(Settings.PerformanceBudgetInfoLevel);
        if (_performanceInfo is { } performance && !SameInfo(performance, budgetText, budgetColor))
        {
            double before = (double)performance.Bounds.Height;
            performance.Text = budgetText;
            performance.TextColor = budgetColor;
            if (performance.Bounds.Width > 1)
            {
                double after = (double)performance.SizeThatFits(new CGSize(performance.Bounds.Width, nfloat.MaxValue)).Height;
                heightChanged |= Math.Abs(after - before) > 1;
            }
        }

        string countText = Settings.BitmapCacheCountInfo;
        var countColor = InfoColor(Settings.BitmapCacheCountInfoLevel);
        if (_cacheInfo is { } cache && !SameInfo(cache, countText, countColor))
        {
            double before = (double)cache.Bounds.Height;
            cache.Text = countText;
            cache.TextColor = countColor;
            if (cache.Bounds.Width > 1)
            {
                double after = (double)cache.SizeThatFits(new CGSize(cache.Bounds.Width, nfloat.MaxValue)).Height;
                heightChanged |= Math.Abs(after - before) > 1;
            }
        }

        if (heightChanged)
        {
            RefreshRowHeightsInPlace();
        }
    }

    private static bool SameInfo(UILabel label, string text, UIColor color)
    {
        var current = label.TextColor;
        return label.Text == text && current != null && (ReferenceEquals(current, color) || current.Equals(color));
    }

    private static UIColor InfoColor(PerfInfoLevel level) => level switch
    {
        PerfInfoLevel.Error => UIColor.SystemRed,
        PerfInfoLevel.Warning => PhotoViewer.iOS.Native.iOSColors.FromToken(
            PhotoViewer.Core.Design.DesignTokens.ColorSettingsWarning),
        _ => UIColor.SecondaryLabel,
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing && _infoRefreshHooked)
        {
            _infoRefreshHooked = false;
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// iOS 原生 EXIF 设置页。
/// </summary>
internal sealed class iOSNativeExifSettingsViewController : iOSNativeSettingsFormViewController
{
    private SettingsSection? _exifDisplaySection;

    /// <summary>EXIF 显示分组的当前 section 索引（验收定位真实分组）。</summary>
    internal int ExifDisplaySectionIndex => SectionIndexOf(_exifDisplaySection);

    public iOSNativeExifSettingsViewController(SettingsViewModel settings)
        : base(settings)
    {
    }

    protected override void BuildSections(List<SettingsSection> sections)
    {
        Title = Strings.Settings.CategoryExif;

        sections.Add(CreateSection(
            null,
            null,
            CreateSwitchRow(
                Strings.Settings.ExifShowRating,
                null,
                () => Settings.ShowRating,
                value => Settings.ShowRating = value),
            CreateSwitchRow(
                Strings.Settings.ExifSafeRating,
                Strings.Settings.ExifSafeRatingSubtitle,
                () => Settings.SafeSetRating,
                value => Settings.SafeSetRating = value)));

        _exifDisplaySection = new CheckableListSection<SettingsViewModel.ExifDisplayItem>(
            headerTitle: Strings.Settings.ExifGroupTitle,
            itemsProvider: () => Settings.ExifDisplayItems,
            titleSelector: item => item.DisplayName,
            subtitleSelector: _ => null,
            isEnabledGetter: item => item.IsEnabled,
            isEnabledSetter: (item, value) => item.IsEnabled = value,
            moveAction: Settings.MoveExifDisplay,
            rowHeight: iOSNativeSettingsMetrics.ListRowHeight,
            showsSubtitle: false,
            showsReorderControls: true);
        sections.Add(_exifDisplaySection);
    }
}

/// <summary>
/// iOS 原生控制设置页：布局模式、缩放指示器开关、控制栏功能（上下张开关与命令表两张独立原生 InsetGrouped 卡片）与键盘映射。
/// 宽形态命令行与 Mac 单行布局一致；手机形态的命令表同样完整保留勾选与排序，
/// 不提供绑定编辑或键盘映射。宽形态连接键盘或鼠标后就地出现主/次绑定按钮与键盘映射分组。
/// </summary>
internal sealed class iOSNativeControlSettingsViewController : iOSNativeSettingsFormViewController
{
    private readonly iOSInputCapabilities _capabilities = new();
    private readonly iOSHotkeyRecorder _recorder;
    private readonly Dictionary<SettingsViewModel.HotkeyItem, iOSHotkeyBindingButtons> _bindingButtons = [];
    private readonly Dictionary<SettingsViewModel.HotkeyItem, iOSHotkeyCompactButton> _compactButtons = [];
    private readonly UIView _emptyInputView = new(CGRect.Empty) { UserInteractionEnabled = false };
    internal const string NavigationIconSymbol = "chevron.left.chevron.right";

    private StaticRowsSection? _layoutModeSection;
    private UIButton? _languageButton;
    private UIButton? _layoutModeButton;
    private UILabel? _layoutModeDescriptionLabel;
    private StaticRowsSection? _zoomIndicatorSection;
    private CheckableListSection<string>? _navigationSection;
    private CheckableListSection<SettingsViewModel.HotkeyItem>? _hotkeySection;
    private StaticRowsSection? _mappingSection;
    private bool _phoneForm;
    private bool _layoutModeHooked;
    private bool _compactHotkeys;
    private double _lastCompactCheckWidth = -1;
    private string? _lastContentSizeCategory;
    private WeakReference<iOSHotkeyPopoverViewController>? _presentedPopover;

    public iOSNativeControlSettingsViewController(SettingsViewModel settings) : base(settings)
    {
        _recorder = new iOSHotkeyRecorder(settings, _capabilities);
        _recorder.Changed += RefreshHotkeyRows;
        _capabilities.Changed += RefreshCapabilities;
    }

    /// <summary>外设能力（验收注入）。</summary>
    internal iOSInputCapabilities Capabilities => _capabilities;

    /// <summary>快捷键录制器（行内按钮与验收共用）。</summary>
    internal iOSHotkeyRecorder Recorder => _recorder;

    /// <summary>布局模式分组索引（验收定位真实分组）。</summary>
    internal int LayoutModeSectionIndex => SectionIndexOf(_layoutModeSection);

    /// <summary>语言单选弹出按钮。</summary>
    internal UIButton? LanguageButton => _languageButton;

    /// <summary>布局模式单选弹出按钮（验收核对下拉菜单与勾选态）。</summary>
    internal UIButton? LayoutModeButton => _layoutModeButton;

    /// <summary>布局模式当前说明标签（验收核对说明随切换同步）。</summary>
    internal UILabel? LayoutModeDescriptionLabel => _layoutModeDescriptionLabel;

    /// <summary>缩放指示器开关分组索引（验收定位真实分组）。</summary>
    internal int ZoomIndicatorSectionIndex => SectionIndexOf(_zoomIndicatorSection);

    /// <summary>上一张/下一张开关分组索引（验收定位真实分组）。</summary>
    internal int NavigationSectionIndex => SectionIndexOf(_navigationSection);

    /// <summary>控制栏命令表分组索引（验收定位真实分组）。</summary>
    internal int HotkeySectionIndex => SectionIndexOf(_hotkeySection);

    /// <summary>键盘映射分组索引；不可见或手机形态时为 -1。</summary>
    internal int KeyboardMappingSectionIndex => SectionIndexOf(_mappingSection);

    /// <summary>键盘映射分组的静态行（外设连接且宽形态时存在；验收核对弹出按钮）。</summary>
    internal IReadOnlyList<UITableViewCell>? KeyboardMappingRows
        => KeyboardMappingSectionIndex >= 0 ? _mappingSection?.Rows : null;

    /// <summary>设备本身仅支持手机形态（非折叠单屏 iPhone）：形态固定为手机，布局选择只列「手机」。</summary>
    internal static bool IsPhoneDevice
        => PhotoViewer.iOS.Native.iOSNativeShell.RootViewController is PhotoViewer.iOS.Native.iOSNativeRootViewController root
            ? !root.SupportsWideLayout
            : UIDevice.CurrentDevice.UserInterfaceIdiom == UIUserInterfaceIdiom.Phone;

    /// <summary>本页按手机形态排版：iPhone，或工作副本选了「手机」布局（SETTINGS-08）。</summary>
    internal bool PhoneForm => IsPhoneDevice || Settings.LayoutMode == LayoutMode.Phone;

    /// <summary>当前是否处于窄宽度快捷键收纳模式（行尾省略号按钮 + 浮窗，SETTINGS-01@ios）。</summary>
    internal bool UsesCompactHotkeys => _compactHotkeys;

    /// <summary>当前正在展示的快捷键浮窗（验收读取）。</summary>
    internal iOSHotkeyPopoverViewController? PresentedHotkeyPopover
        => _presentedPopover != null && _presentedPopover.TryGetTarget(out var popover)
            && popover.PresentingViewController != null
            ? popover
            : null;

    protected override void BuildSections(List<SettingsSection> sections)
    {
        Title = Strings.Settings.CategoryControl;
        _phoneForm = PhoneForm;
        _lastCompactCheckWidth = -1;
        if (!_phoneForm)
        {
            double contentWidth = EstimateHotkeyCellContentWidth();
            if (contentWidth > 0)
            {
                _compactHotkeys = ShouldUseCompactHotkeys(contentWidth, MeasureMaxCommandTitleWidth());
                _lastCompactCheckWidth = contentWidth;
                _lastContentSizeCategory = TraitCollection.PreferredContentSizeCategory;
            }
        }
        else
        {
            _compactHotkeys = false;
            DismissHotkeyPopover(animated: false);
        }
        _layoutModeSection = new StaticRowsSection(null, [CreateLanguageRow(), CreateLayoutModeRow()]);
        sections.Add(_layoutModeSection);

        _zoomIndicatorSection = new StaticRowsSection(
            null,
            [CreateSwitchRow(
                Strings.Settings.ControlZoomIndicator,
                null,
                () => Settings.ShowZoomIndicator,
                value => Settings.ShowZoomIndicator = value)]);
        sections.Add(_zoomIndicatorSection);

        _navigationSection = new CheckableListSection<string>(
            headerTitle: Strings.Settings.ControlCommandsGroup,
            itemsProvider: () => [Strings.Toolbar.PreviousNext],
            titleSelector: item => item,
            subtitleSelector: _ => null,
            isEnabledGetter: _ => Settings.ShowNavigationButtons,
            isEnabledSetter: (_, value) => Settings.ShowNavigationButtons = value,
            moveAction: (_, _) => { },
            rowHeight: iOSNativeSettingsMetrics.ListRowHeight,
            showsSubtitle: false,
            showsReorderControls: false,
            leadingIconSelector: _ => SymbolIcon(NavigationIconSymbol),
            onChanged: () =>
            {
                // 组合开关决定独立上下张是否进入可选命令组：勾号的生效态立刻重算。
                if (_phoneForm) _hotkeySection?.RefreshInPlace(TableView, HotkeySectionIndex);
            });

        // SETTINGS-08：上下张组合开关与可勾选排序的命令表各占一张原生 InsetGrouped 卡片，
        // 只有第一张带「控制栏功能」标题，第二张不建标题，卡片间由系统分组间距自然隔开。
        _hotkeySection = new CheckableListSection<SettingsViewModel.HotkeyItem>(
            headerTitle: null,
            itemsProvider: () => Settings.Hotkeys,
            titleSelector: item => item.Name,
            subtitleSelector: _ => null,
            isEnabledGetter: item => item.IsDisplay,
            isEnabledSetter: (item, value) => item.IsDisplay = value,
            moveAction: Settings.MoveHotkey,
            rowHeight: iOSNativeSettingsMetrics.ListRowHeight,
            showsSubtitle: false,
            showsReorderControls: true,
            leadingIconSelector: CommandIcon,
            trailingAccessorySelector: _phoneForm
                ? null
                : (Func<SettingsViewModel.HotkeyItem, UIView?>?)TrailingHotkeyAccessory,
            isCheckmarkActiveSelector: _phoneForm
                ? (Func<SettingsViewModel.HotkeyItem, bool>?)IsPhoneCommandActive
                : null,
            accessibilityValueSelector: _phoneForm
                ? (Func<SettingsViewModel.HotkeyItem, string?>?)PhoneCommandAccessibilityValue
                : null);

        sections.Add(_navigationSection);
        sections.Add(_hotkeySection);

        if (_phoneForm)
        {
            _mappingSection = null;
            return;
        }

        _mappingSection = new StaticRowsSection(
            Strings.Settings.ControlKeyboardGroup,
            [
                CreateSwitchRow(Strings.Settings.ControlUseAppleKeyboard, null, () => Settings.UseAppleKeyboard, value => Settings.UseAppleKeyboard = value, RefreshHotkeyRows),
                CreateMappingRow("Command", () => Settings.MapCommandTarget, value => Settings.MapCommandTarget = value),
                CreateMappingRow("Option", () => Settings.MapOptionTarget, value => Settings.MapOptionTarget = value),
                CreateMappingRow("Control", () => Settings.MapControlTarget, value => Settings.MapControlTarget = value),
            ]);

        if (_capabilities.HasExternalInput)
        {
            sections.Add(_mappingSection);
        }
    }

    /// <summary>
    /// 手机形态下该命令是否实际显示在控制栏：唯一来源是共享 <see cref="PhoneControlCommands.Resolve"/>
    /// （跳过未勾选项、组合开关开启时跳过独立上下张、最多三项），设置页不复制筛选规则。
    /// </summary>
    private bool IsPhoneCommandActive(SettingsViewModel.HotkeyItem item)
        => PhoneControlCommands.Resolve(
                Settings.Hotkeys.Where(hotkey => hotkey.IsDisplay).Select(hotkey => hotkey.Command),
                Settings.ShowNavigationButtons)
            .Contains(item.Command, StringComparer.Ordinal);

    /// <summary>手机形态命令行的读屏值：区分已勾选、已勾选但未在控制栏显示、未勾选。</summary>
    private string PhoneCommandAccessibilityValue(SettingsViewModel.HotkeyItem item)
        => item.IsDisplay
            ? (IsPhoneCommandActive(item) ? Strings.Settings.ControlChecked : Strings.Settings.ControlCheckedHiddenOnPhone)
            : Strings.Settings.ControlUnchecked;

    /// <summary>布局模式在页内变化时同步单选弹出行；若触发宽形态 ↔ 手机形态切换则按新形态重建分组。</summary>
    private void OnLayoutModeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SettingsViewModel.LayoutMode)) return;
        void Sync()
        {
            if (PhoneForm != _phoneForm) RebuildContent();
            else RefreshLayoutModeRow();
        }
        if (NSThread.IsMain) Sync();
        else BeginInvokeOnMainThread(Sync);
    }

    /// <summary>获取当前设备可选的布局模式列表（iPhone 仅含「手机」，iPad 保留全部选项）。</summary>
    private SettingsViewModel.LayoutModeItem[] AvailableLayoutModes()
        => Settings.LayoutModes.Where(item => !IsPhoneDevice || item.Value == LayoutMode.Phone).ToArray();

    /// <summary>解析当前用于显示的布局模式项（iPhone 恒为「手机」，其余优先匹配设置值并兜底「自动」）。</summary>
    private SettingsViewModel.LayoutModeItem SelectedLayoutModeItem(SettingsViewModel.LayoutModeItem[] items)
    {
        if (IsPhoneDevice) return items[0];
        return items.FirstOrDefault(item => item.Value == Settings.LayoutMode)
            ?? items.FirstOrDefault(item => item.Value == LayoutMode.Auto)
            ?? items[0];
    }

    private UITableViewCell CreateLanguageRow()
    {
        var configuration = UIButtonConfiguration.PlainButtonConfiguration;
        configuration.Indicator = UIButtonConfigurationIndicator.Popup;
        configuration.BaseForegroundColor = UIColor.SecondaryLabel;
        configuration.ContentInsets = new NSDirectionalEdgeInsets(6, 0, 6, 0);
        var button = new UIButton(UIButtonType.System)
        {
            Configuration = configuration,
            ShowsMenuAsPrimaryAction = true,
            ChangesSelectionAsPrimaryAction = true,
            AccessibilityLabel = Strings.Settings.LanguageTitle,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        button.TitleLabel?.AdjustsFontForContentSizeCategory = true;
        button.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.SetContentCompressionResistancePriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.Menu = BuildLanguageMenu();
        _languageButton = button;

        var titleLabel = new UILabel
        {
            Text = Strings.Settings.LanguageTitle,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var cell = CreateRowCell();
        cell.ContentView.AddSubview(titleLabel);
        cell.ContentView.AddSubview(button);
        NSLayoutConstraint.ActivateConstraints(
        [
            cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44),
            titleLabel.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            titleLabel.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
            titleLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(button.LeadingAnchor, -12),
            button.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            button.TopAnchor.ConstraintGreaterThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            button.BottomAnchor.ConstraintLessThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            button.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
        ]);
        return cell;
    }

    private UIMenu BuildLanguageMenu()
        => UIMenu.Create(Settings.LanguageOptions.Select(option =>
        {
            var action = UIAction.Create(option.DisplayName, null, null, _ =>
            {
                Settings.Language = option.Value;
                RefreshLanguageRow();
            });
            action.State = option.Value == Settings.Language ? UIMenuElementState.On : UIMenuElementState.Off;
            return (UIMenuElement)action;
        }).ToArray());

    private void RefreshLanguageRow()
    {
        if (_languageButton != null) _languageButton.Menu = BuildLanguageMenu();
    }

    /// <summary>构建布局模式单行弹出下拉单元格（SETTINGS-08@ios）：左侧标题+当前项说明，右侧原生 Popup 下拉按钮。</summary>
    private UITableViewCell CreateLayoutModeRow()
    {
        var items = AvailableLayoutModes();
        var selected = SelectedLayoutModeItem(items);

        var configuration = UIButtonConfiguration.PlainButtonConfiguration;
        configuration.Indicator = UIButtonConfigurationIndicator.Popup;
        configuration.BaseForegroundColor = UIColor.SecondaryLabel;
        configuration.ContentInsets = new NSDirectionalEdgeInsets(6, 0, 6, 0);
        var button = new UIButton(UIButtonType.System)
        {
            Configuration = configuration,
            ShowsMenuAsPrimaryAction = true,
            ChangesSelectionAsPrimaryAction = true,
            AccessibilityLabel = Strings.Settings.LayoutGroupTitle,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        if (button.TitleLabel != null)
        {
            button.TitleLabel.AdjustsFontForContentSizeCategory = true;
        }
        button.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.SetContentCompressionResistancePriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.Menu = BuildLayoutModeMenu(items, selected);
        _layoutModeButton = button;

        var titleLabel = new UILabel
        {
            Text = Strings.Settings.LayoutGroupTitle,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var descriptionLabel = new UILabel
        {
            Text = selected.Description,
            Font = UIFont.PreferredFootnote!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.SecondaryLabel,
            Lines = 0,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _layoutModeDescriptionLabel = descriptionLabel;

        var textStack = new UIStackView([titleLabel, descriptionLabel])
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 4,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        textStack.SetContentCompressionResistancePriority(
            (float)UILayoutPriority.DefaultLow, UILayoutConstraintAxis.Horizontal);

        var cell = CreateRowCell();
        cell.ContentView.AddSubview(textStack);
        cell.ContentView.AddSubview(button);
        var minHeight = cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44);
        minHeight.Priority = 999;
        NSLayoutConstraint.ActivateConstraints(
        [
            minHeight,
            textStack.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            textStack.TopAnchor.ConstraintGreaterThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            textStack.BottomAnchor.ConstraintLessThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            textStack.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
            textStack.TrailingAnchor.ConstraintLessThanOrEqualTo(button.LeadingAnchor, -12),
            button.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            button.TopAnchor.ConstraintGreaterThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            button.BottomAnchor.ConstraintLessThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            button.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
        ]);
        return cell;
    }

    private UIMenu BuildLayoutModeMenu(SettingsViewModel.LayoutModeItem[] items, SettingsViewModel.LayoutModeItem selected)
        => UIMenu.Create(items.Select(item =>
        {
            var action = UIAction.Create(item.DisplayName, null, null, _ =>
            {
                if (Settings.LayoutMode != item.Value) Settings.LayoutMode = item.Value;
                else RefreshLayoutModeRow();
            });
            action.State = item.Value == selected.Value ? UIMenuElementState.On : UIMenuElementState.Off;
            return (UIMenuElement)action;
        }).ToArray());

    private void RefreshLayoutModeRow()
    {
        if (_layoutModeButton == null || _layoutModeDescriptionLabel == null) return;
        var items = AvailableLayoutModes();
        var selected = SelectedLayoutModeItem(items);
        _layoutModeButton.Menu = BuildLayoutModeMenu(items, selected);
        if (_layoutModeDescriptionLabel.Text != selected.Description)
        {
            _layoutModeDescriptionLabel.Text = selected.Description;
            RefreshRowHeightsInPlace();
        }
    }

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        InputAssistantItem.LeadingBarButtonGroups = [];
        InputAssistantItem.TrailingBarButtonGroups = [];
        if (_layoutModeHooked) return;
        _layoutModeHooked = true;
        Settings.PropertyChanged += OnLayoutModeChanged;
    }

    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        UpdateCompactHotkeysMode();
    }

    private static UIImage? CommandIcon(SettingsViewModel.HotkeyItem item) => CommandIcon(item.Command);

    private static UIImage? CommandIcon(string command)
        => SymbolIcon(PhotoViewer.Apple.AppleSymbolNames.ForCommand(command));

    /// <summary>
    /// 命令图标：取命令目录登记的同一条 SF Symbols，并按命令字形字号（toolbar.command.glyph.fontSize）配置。
    /// 字形点数由这里给定，单元格只提供居中的图标槽位，不再缩放图像。
    /// </summary>
    private static UIImage? SymbolIcon(string? symbol)
        => symbol == null
            ? null
            : UIImage.GetSystemImage(symbol)
                ?.ApplyConfiguration(UIImageSymbolConfiguration.Create((nfloat)DesignTokens.ToolbarCommandGlyphFontSize))
                ?.ImageWithAlignmentRectInsets(UIEdgeInsets.Zero);

    /// <summary>
    /// 判断当前表格宽度是否足以在不挤压任何命令名的前提下行内并排容纳两个 108×28 快捷键按钮（SETTINGS-01@ios）。
    /// 不足时整表统一收纳为行尾省略号按钮 + 弹出浮窗，避免混排与截断。
    /// </summary>
    internal static bool ShouldUseCompactHotkeys(double cellContentWidth, double maxCommandTitleWidth)
    {
        if (cellContentWidth <= 0) return false;
        // 单元格前导区：左边距 16 + 勾选 22 + 间距 8 + 图标槽 24 + 间距 8 = 78；
        // 行内按钮区：标题间距 8 + 双按钮总宽 224 + 右边距 8 = 240。
        double leadingChrome = 16 + 22 + 8 + DesignTokens.SettingsMobileCommandIconSlotSize + 8;
        double inlineButtonsReserve = 8 + iOSHotkeyBindingButtons.TotalWidth + 8;
        double availableTitleWidth = cellContentWidth - leadingChrome - inlineButtonsReserve;
        return availableTitleWidth < maxCommandTitleWidth + 4;
    }

    private double EstimateHotkeyCellContentWidth()
    {
        if (HotkeySectionIndex >= 0)
        {
            foreach (var cell in TableView.VisibleCells)
            {
                if (cell is iOSNativeCheckableSettingsCell
                    && TableView.IndexPathForCell(cell) is { } indexPath
                    && indexPath.Section == HotkeySectionIndex
                    && cell.ContentView.Bounds.Width > 1)
                {
                    return (double)cell.ContentView.Bounds.Width;
                }
            }
        }
        double tableWidth = (double)TableView.Bounds.Width;
        if (tableWidth <= 1) tableWidth = (double)(View?.Bounds.Width ?? 0);
        if (tableWidth <= 1) return 0;
        double horizontalMargins = (double)(TableView.LayoutMargins.Left + TableView.LayoutMargins.Right);
        if (horizontalMargins < 32) horizontalMargins = 32;
        // 系统 InsetGrouped 单元格在编辑排序态为右侧拖拽把手预留约 44pt。
        return Math.Max(0, tableWidth - horizontalMargins - 44);
    }

    private double MeasureMaxCommandTitleWidth()
    {
        var font = UIFont.PreferredBody!;
        var attributes = new UIStringAttributes { Font = font };
        double max = 0;
        foreach (var item in Settings.Hotkeys)
        {
            if (string.IsNullOrEmpty(item.Name)) continue;
            using var text = new NSString(item.Name);
            double width = (double)text.GetSizeUsingAttributes(attributes).Width;
            if (width > max) max = width;
        }
        return max;
    }

    private void UpdateCompactHotkeysMode()
    {
        if (_phoneForm || !IsViewLoaded) return;
        double contentWidth = EstimateHotkeyCellContentWidth();
        var sizeCategory = TraitCollection.PreferredContentSizeCategory;
        if (contentWidth <= 0) return;
        if (Math.Abs(contentWidth - _lastCompactCheckWidth) < 0.5 && sizeCategory == _lastContentSizeCategory) return;
        _lastCompactCheckWidth = contentWidth;
        _lastContentSizeCategory = sizeCategory;
        bool compact = ShouldUseCompactHotkeys(contentWidth, MeasureMaxCommandTitleWidth());
        if (compact == _compactHotkeys) return;
        _compactHotkeys = compact;
        if (!compact) DismissHotkeyPopover(animated: false);
        RefreshHotkeyRows();
    }

    /// <summary>行尾快捷键控件：宽裕空间返回并排主/次按钮，窄空间统一收纳为行尾省略号按钮。</summary>
    internal UIView? TrailingHotkeyAccessory(SettingsViewModel.HotkeyItem item)
    {
        if (!_capabilities.HasExternalInput) return null;
        return _compactHotkeys ? CompactButton(item) : BindingButtons(item);
    }

    /// <summary>每行的主/次快捷键按钮组：外设连接时创建或复用，纯触控返回 null 表示不显示。</summary>
    internal iOSHotkeyBindingButtons? BindingButtons(SettingsViewModel.HotkeyItem item)
    {
        if (!_capabilities.HasExternalInput) return null;
        if (!_bindingButtons.TryGetValue(item, out var buttons))
        {
            buttons = new iOSHotkeyBindingButtons(item, _recorder, BeginRecording);
            _bindingButtons.Add(item, buttons);
        }
        buttons.SetExternal(true);
        buttons.Update();
        return buttons;
    }

    /// <summary>窄宽度下每行的省略号入口按钮：外设连接时创建或复用。</summary>
    internal iOSHotkeyCompactButton? CompactButton(SettingsViewModel.HotkeyItem item)
    {
        if (!_capabilities.HasExternalInput) return null;
        if (!_compactButtons.TryGetValue(item, out var button))
        {
            button = new iOSHotkeyCompactButton(item, _recorder, OpenHotkeyPopover);
            _compactButtons.Add(item, button);
        }
        button.SetExternal(true);
        button.Update();
        return button;
    }

    /// <summary>以系统浮窗展示指定命令的主/次快捷键编辑面板（SETTINGS-01@ios）。</summary>
    internal void OpenHotkeyPopover(SettingsViewModel.HotkeyItem item, UIButton anchor)
    {
        if (!_capabilities.HasExternalInput || _phoneForm) return;
        DismissHotkeyPopover(animated: false);
        var popover = new iOSHotkeyPopoverViewController(item, _recorder, CommandIcon(item), () =>
        {
            _presentedPopover = null;
            RefreshHotkeyRows();
        });
        popover.ConfigureAnchor(anchor);
        _presentedPopover = new WeakReference<iOSHotkeyPopoverViewController>(popover);
        PresentViewController(popover, true, null);
    }

    private void DismissHotkeyPopover(bool animated)
    {
        if (PresentedHotkeyPopover is not { } popover) return;
        _presentedPopover = null;
        popover.DismissViewController(animated, null);
    }

    /// <summary>点击行内按钮开始录制（按钮与验收共用）。</summary>
    internal void BeginRecording(SettingsViewModel.HotkeyItem item, bool secondary)
    {
        if (!_capabilities.HasExternalInput) return;
        View?.EndEditing(true);
        _recorder.BeginRecording(item, secondary, View?.Window, () => BecomeFirstResponder());
    }

    /// <summary>仅在录制态成为硬件键盘第一响应者，避免普通下拉菜单弹出时被系统键入选择借作输入宿主。</summary>
    public override bool CanBecomeFirstResponder => _recorder.IsRecording;

    /// <summary>非文本硬件键盘响应者返回零尺寸空输入视图，防止录制或菜单交互唤起软键盘（SETTINGS-01@ios）。</summary>
    public override UIView InputView => _emptyInputView;

    public override void PressesBegan(NSSet<UIPress> presses, UIPressesEvent? evt)
    {
        if (_recorder.IsRecording)
        {
            foreach (var press in presses)
            {
                if (press.Key is { } key) _recorder.CaptureKey((int)key.KeyCode, (ulong)key.ModifierFlags);
            }
            return;
        }
        base.PressesBegan(presses, evt!);
    }

    public override void PressesEnded(NSSet<UIPress> presses, UIPressesEvent? evt)
    {
        foreach (var press in presses)
        {
            if (press.Key is { } key) _recorder.UpdateModifiers((ulong)key.ModifierFlags);
        }
        if (!_recorder.IsRecording) base.PressesEnded(presses, evt!);
    }

    /// <summary>修饰键映射选项显示名：「不映射」取共享令牌，其余为修饰键名。</summary>
    private static string MappingTargetLabel(PhotoViewer.Core.Input.AppleMappingTarget target)
        => target == PhotoViewer.Core.Input.AppleMappingTarget.None ? Strings.Settings.ControlMappingNone : target.ToString();

    private UITableViewCell CreateMappingRow(
        string title,
        Func<PhotoViewer.Core.Input.AppleMappingTarget> getter,
        Action<PhotoViewer.Core.Input.AppleMappingTarget> setter)
    {
        var configuration = UIButtonConfiguration.PlainButtonConfiguration;
        configuration.Indicator = UIButtonConfigurationIndicator.Popup;
        configuration.BaseForegroundColor = UIColor.SecondaryLabel;
        configuration.ContentInsets = new NSDirectionalEdgeInsets(6, 0, 6, 0);
        var button = new UIButton(UIButtonType.System)
        {
            Configuration = configuration,
            ShowsMenuAsPrimaryAction = true,
            ChangesSelectionAsPrimaryAction = true,
            AccessibilityLabel = title,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        if (button.TitleLabel != null)
        {
            button.TitleLabel.AdjustsFontForContentSizeCategory = true;
        }
        button.SetContentHuggingPriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
        button.Menu = UIMenu.Create(Settings.AppleMappingTargets.Select(target =>
        {
            var action = UIAction.Create(MappingTargetLabel(target), null, null, _ =>
            {
                setter(target);
                RefreshHotkeyRows();
            });
            action.State = target == getter() ? UIMenuElementState.On : UIMenuElementState.Off;
            return (UIMenuElement)action;
        }).ToArray());

        var label = new UILabel
        {
            Text = title,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        var cell = new UITableViewCell(UITableViewCellStyle.Default, null)
        {
            SelectionStyle = UITableViewCellSelectionStyle.None,
        };
        cell.ContentView.DirectionalLayoutMargins = new NSDirectionalEdgeInsets(4, 16, 4, 16);
        cell.ContentView.AddSubview(label);
        cell.ContentView.AddSubview(button);
        var minHeight = cell.ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo(44);
        minHeight.Priority = 999;
        NSLayoutConstraint.ActivateConstraints(
        [
            minHeight,
            label.LeadingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.LeadingAnchor),
            label.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
            label.TrailingAnchor.ConstraintLessThanOrEqualTo(button.LeadingAnchor, -12),
            button.TrailingAnchor.ConstraintEqualTo(cell.ContentView.LayoutMarginsGuide.TrailingAnchor),
            button.TopAnchor.ConstraintGreaterThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.TopAnchor),
            button.BottomAnchor.ConstraintLessThanOrEqualTo(cell.ContentView.LayoutMarginsGuide.BottomAnchor),
            button.CenterYAnchor.ConstraintEqualTo(cell.ContentView.CenterYAnchor),
        ]);
        return cell;
    }

    /// <summary>就地刷新行与行内按钮（录制、外设能力与验收直接改工作副本后共用）。</summary>
    internal void RefreshHotkeyRows()
    {
        RefreshBindingButtons();
        _navigationSection?.RefreshInPlace(TableView, NavigationSectionIndex);
        _hotkeySection?.RefreshInPlace(TableView, HotkeySectionIndex);
    }

    private void RefreshBindingButtons()
    {
        bool external = _capabilities.HasExternalInput;
        foreach (var buttons in _bindingButtons.Values)
        {
            buttons.SetExternal(external);
            buttons.Update();
        }
        foreach (var compact in _compactButtons.Values)
        {
            compact.SetExternal(external);
            compact.Update();
        }
        PresentedHotkeyPopover?.Refresh();
    }

    /// <summary>外设连接状态变化：就地刷新命令行，并按需增删键盘映射分组（不重建命令行、不改变滚动位置）。</summary>
    private void RefreshCapabilities()
    {
        bool external = _capabilities.HasExternalInput;
        if (!external) DismissHotkeyPopover(animated: false);
        var offset = TableView.ContentOffset;
        RefreshHotkeyRows();

        if (!_phoneForm && _mappingSection != null && ViewIfLoaded != null)
        {
            int mappingIndex = KeyboardMappingSectionIndex;
            if (external && mappingIndex < 0)
            {
                int insertAt = Sections.Count;
                Sections.Add(_mappingSection);
                UIView.PerformWithoutAnimation(() =>
                {
                    TableView.InsertSections(NSIndexSet.FromIndex(insertAt), UITableViewRowAnimation.None);
                    TableView.LayoutIfNeeded();
                    TableView.SetContentOffset(offset, false);
                });
            }
            else if (!external && mappingIndex >= 0)
            {
                Sections.RemoveAt(mappingIndex);
                UIView.PerformWithoutAnimation(() =>
                {
                    TableView.DeleteSections(NSIndexSet.FromIndex(mappingIndex), UITableViewRowAnimation.None);
                    TableView.LayoutIfNeeded();
                    TableView.SetContentOffset(offset, false);
                });
            }
        }
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        UpdateCompactHotkeysMode();
        RefreshHotkeyRows();
    }

    public override void ViewWillDisappear(bool animated)
    {
        _recorder.CancelRecording();
        DismissHotkeyPopover(animated: false);
        base.ViewWillDisappear(animated);
    }

    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (NavigationController == null || NavigationController.PresentingViewController == null)
        {
            _recorder.Dispose();
            _capabilities.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_layoutModeHooked)
            {
                _layoutModeHooked = false;
                Settings.PropertyChanged -= OnLayoutModeChanged;
            }
            _capabilities.Changed -= RefreshCapabilities;
            _recorder.Changed -= RefreshHotkeyRows;
            _recorder.Dispose();
            _capabilities.Dispose();
            _emptyInputView.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// iOS 原生 AI 设置页。AI 版配置相似聚类阈值/数量与「即时计算 DINO」「即时计算 CV」两个独立开关；
/// 标准版只保留「分析诊断」组的「即时计算 CV」，不建相似聚类分组或空槽。
/// </summary>
internal sealed class iOSNativeAiSettingsViewController : iOSNativeSettingsFormViewController
{
    public iOSNativeAiSettingsViewController(SettingsViewModel settings)
        : base(settings)
    {
    }

    protected override void BuildSections(List<SettingsSection> sections)
    {
        Title = Strings.Settings.CategoryAi;

#if PHOTOVIEWER_DINO
        sections.Add(CreateSection(
            null,
            null,
            CreateSliderRow(
                Strings.Settings.AiThreshold,
                null,
                () => (int)Math.Round(Settings.SimilarityThreshold * 100),
                value => Settings.SimilarityThreshold = value / 100.0,
                (int)Math.Round(SettingsViewModel.SimilarityThresholdMin * 100),
                (int)Math.Round(SettingsViewModel.SimilarityThresholdMax * 100),
                valueFormatter: value => $"{value}%"),
            CreateSliderRow(
                Strings.Settings.AiMaxResults,
                null,
                () => Settings.SimilarityMaxResults,
                value => Settings.SimilarityMaxResults = value,
                SettingsViewModel.SimilarityMaxResultsMin,
                SettingsViewModel.SimilarityMaxResultsMax,
                valueFormatter: Strings.Format.PhotoCount)));

        sections.Add(CreateSection(
            Strings.Settings.AiDiagnosisGroup,
            null,
            CreateSwitchRow(
                Strings.Settings.AiImmediateDino,
                null,
                () => Settings.AnalysisImmediateCompute,
                value => Settings.AnalysisImmediateCompute = value),
            CreateSwitchRow(
                Strings.Settings.AiImmediateCv,
                null,
                () => Settings.AnalysisImmediateCvCompute,
                value => Settings.AnalysisImmediateCvCompute = value)));
#else
        sections.Add(CreateSection(
            null,
            null,
            CreateSwitchRow(
                Strings.Settings.AiImmediateCv,
                null,
                () => Settings.AnalysisImmediateCvCompute,
                value => Settings.AnalysisImmediateCvCompute = value)));
#endif
    }
}

/// <summary>设置页可勾选列表共用的标准行高常量。</summary>
internal static class iOSNativeSettingsMetrics
{
    /// <summary>控制栏命令表与 EXIF 显示表共用的标准行高（SETTINGS-01@ios / SETTINGS-08）。</summary>
    internal const double ListRowHeight = 52;
}

/// <summary>
/// iOS 系统「设置」风格分类图标底板（SETTINGS-03@ios）：29×29pt 连续圆角彩色底板（微渐变）+ 居中白色 SF Symbol；
/// 设置首屏四分类与工具列表共用，语义唯一取自 <see cref="AppleSymbolNames"/> / Design/icons.json。
/// </summary>
internal static class iOSCategoryIconBadge
{
    internal const double Size = 29;
    private const double CornerRadius = 7;
    private const double SymbolPointSize = 15;

    internal static UIImage Create(string symbolName, UIColor baseColor, bool enabled = true)
    {
        var rect = new CGRect(0, 0, Size, Size);
        var format = new UIGraphicsImageRendererFormat { Opaque = false };
        var renderer = new UIGraphicsImageRenderer(rect.Size, format);
        var image = renderer.CreateImage(context =>
        {
            var cg = context.CGContext;
            var path = UIBezierPath.FromRoundedRect(rect, (nfloat)CornerRadius);
            path.AddClip();

            if (enabled)
            {
                var resolved = baseColor.GetResolvedColor(UITraitCollection.FromUserInterfaceStyle(UIUserInterfaceStyle.Dark));
                resolved.GetRGBA(out nfloat r, out nfloat g, out nfloat b, out nfloat a);
                var topColor = UIColor.FromRGBA(
                    (nfloat)Math.Min(1.0, r + 0.08),
                    (nfloat)Math.Min(1.0, g + 0.08),
                    (nfloat)Math.Min(1.0, b + 0.08),
                    a).CGColor;
                var bottomColor = UIColor.FromRGBA(
                    (nfloat)Math.Max(0.0, r - 0.10),
                    (nfloat)Math.Max(0.0, g - 0.10),
                    (nfloat)Math.Max(0.0, b - 0.10),
                    a).CGColor;
                using var space = CGColorSpace.CreateDeviceRGB();
                using var gradient = new CGGradient(space, [topColor, bottomColor], [0f, 1f]);
                cg.DrawLinearGradient(gradient, new CGPoint(0, 0), new CGPoint(0, Size), 0);
            }
            else
            {
                var disabledBg = UIColor.TertiarySystemFill.GetResolvedColor(
                    UITraitCollection.FromUserInterfaceStyle(UIUserInterfaceStyle.Dark));
                disabledBg.SetFill();
                path.Fill();
            }

            var symbolConfig = UIImageSymbolConfiguration.Create((nfloat)SymbolPointSize, UIImageSymbolWeight.Semibold);
            var tint = enabled
                ? UIColor.White
                : UIColor.TertiaryLabel.GetResolvedColor(UITraitCollection.FromUserInterfaceStyle(UIUserInterfaceStyle.Dark));
            var symbol = UIImage.GetSystemImage(symbolName, symbolConfig)
                ?.ApplyTintColor(tint, UIImageRenderingMode.AlwaysOriginal);
            if (symbol != null)
            {
                var symSize = symbol.Size;
                var drawRect = new CGRect(
                    (Size - symSize.Width) / 2,
                    (Size - symSize.Height) / 2,
                    symSize.Width,
                    symSize.Height);
                symbol.Draw(drawRect);
            }
        });
        return image.ImageWithRenderingMode(UIImageRenderingMode.AlwaysOriginal);
    }
}

/// <summary>
/// iOS 原生分组表内的可勾选单元格：左侧勾选位、可选命令图标、标题、可选副标题、可选行尾附件，
/// 由所属 <see cref="UITableViewStyle.InsetGrouped"/> 表格直接提供圆角卡片、发丝分隔线与系统拖拽手柄。
/// </summary>
internal sealed class iOSNativeCheckableSettingsCell : UITableViewCell
{
    /// <summary>勾选 → 命令图标的视觉间距（SETTINGS-01）。</summary>
    private const double CheckToIconGap = 8;

    /// <summary>命令图标 → 命令名的视觉间距（SETTINGS-01）。</summary>
    private const double IconToTitleGap = 8;

    private readonly UIImageView _checkmarkView;
    private readonly UILabel _titleLabel;
    private readonly UILabel? _subtitleLabel;
    private readonly NSLayoutConstraint[] _centeredConstraints = [];
    private readonly NSLayoutConstraint[] _stackedConstraints = [];
    private readonly NSLayoutConstraint _titleTrailingDefault;
    private readonly UIImageView _iconView;
    private readonly NSLayoutConstraint _titleLeadingIcon;
    private readonly NSLayoutConstraint _titleLeadingPlain;
    private NSLayoutConstraint? _titleTrailingAccessory;
    private NSLayoutConstraint[] _accessoryConstraints = [];
    private UIView? _trailingAccessory;

    /// <summary>行尾附加控件（命令表行的主/次快捷键按钮组；验收读取）。</summary>
    internal UIView? TrailingAccessory => _trailingAccessory;

    /// <summary>命令行图标（命令表；验收读取可见性与图像）。</summary>
    internal UIImageView LeadingIconView => _iconView;

    /// <summary>标题标签（验收读取）。</summary>
    internal UILabel TitleLabel => _titleLabel;

    /// <summary>副标题标签；Default 样式为 null（验收读取）。</summary>
    internal UILabel? SubtitleLabel => _subtitleLabel;

    /// <summary>勾选标记（验收读取）。</summary>
    internal UIImageView CheckmarkView => _checkmarkView;

    /// <summary>勾选是否在当前形态实际生效；false 表示已勾选但未在手机控制栏显示（只淡化勾号）。</summary>
    internal bool CheckmarkActive { get; private set; } = true;

    public iOSNativeCheckableSettingsCell(string reuseIdentifier, bool showsSubtitle, double minHeight = 52)
        : base(UITableViewCellStyle.Default, reuseIdentifier)
    {
        // 保留系统 InsetGrouped 默认单元格背景，使其与 sheet 材质和圆角卡片完全一致。
        ContentView.BackgroundColor = UIColor.Clear;
        SelectionStyle = UITableViewCellSelectionStyle.Default;

        _checkmarkView = new UIImageView
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            TintColor = UIColor.SystemBlue,
            ContentMode = UIViewContentMode.ScaleAspectFit,
            Image = UIImage.GetSystemImage("checkmark"),
        };

        _titleLabel = new UILabel
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            Font = UIFont.PreferredBody!,
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 1,
            LineBreakMode = UILineBreakMode.TailTruncation,
        };

        _iconView = new UIImageView
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            TintColor = UIColor.Label,
            // 字形按命令字号（toolbar.command.glyph.fontSize）原尺寸居中落进槽位：
            // AspectFit 在槽位比字形窄时会静默缩小 18 点字形，缩小后与控制栏按钮不再同口径。
            ContentMode = UIViewContentMode.Center,
            Hidden = true,
        };

        ContentView.AddSubview(_checkmarkView);
        ContentView.AddSubview(_iconView);
        ContentView.AddSubview(_titleLabel);

        UILabel? subtitleLabel = null;
        if (showsSubtitle)
        {
            subtitleLabel = new UILabel
            {
                TranslatesAutoresizingMaskIntoConstraints = false,
                Font = UIFont.PreferredFootnote!,
                AdjustsFontForContentSizeCategory = true,
                TextColor = UIColor.SecondaryLabel,
                Lines = 1,
            };
            ContentView.AddSubview(subtitleLabel);
        }

        _subtitleLabel = subtitleLabel;

        var leadingInset = 16f;
        var checkmarkWidth = 22f;
        var spacing = 12f;
        // 图标槽位与字形分开：槽位取共享手机命令图标槽位令牌（24 点，Android 同值），
        // 字形按自身 18 点原尺寸居中，槽位不再参与缩放。
        var iconSlot = (nfloat)DesignTokens.SettingsMobileCommandIconSlotSize;

        var minHeightConstraint = ContentView.HeightAnchor.ConstraintGreaterThanOrEqualTo((nfloat)minHeight);
        minHeightConstraint.Priority = 999;
        minHeightConstraint.Active = true;

        _checkmarkView.WidthAnchor.ConstraintEqualTo(checkmarkWidth).Active = true;
        _checkmarkView.HeightAnchor.ConstraintEqualTo(22).Active = true;
        _checkmarkView.LeadingAnchor.ConstraintEqualTo(ContentView.LeadingAnchor, leadingInset).Active = true;
        _checkmarkView.CenterYAnchor.ConstraintEqualTo(ContentView.CenterYAnchor).Active = true;
        _iconView.WidthAnchor.ConstraintEqualTo(iconSlot).Active = true;
        _iconView.HeightAnchor.ConstraintEqualTo(iconSlot).Active = true;
        // SETTINGS-01：勾选 → 命令图标与图标 → 命令名的视觉间距同为 8。
        _iconView.LeadingAnchor.ConstraintEqualTo(_checkmarkView.TrailingAnchor, (nfloat)CheckToIconGap).Active = true;
        _iconView.CenterYAnchor.ConstraintEqualTo(ContentView.CenterYAnchor).Active = true;
        _titleLeadingPlain = _titleLabel.LeadingAnchor.ConstraintEqualTo(_checkmarkView.TrailingAnchor, spacing);
        _titleLeadingIcon = _titleLabel.LeadingAnchor.ConstraintEqualTo(_iconView.TrailingAnchor, (nfloat)IconToTitleGap);
        _titleLeadingPlain.Active = true;
        _titleTrailingDefault = _titleLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(ContentView.TrailingAnchor, -16);
        _titleTrailingDefault.Active = true;

        _centeredConstraints =
        [
            _titleLabel.CenterYAnchor.ConstraintEqualTo(ContentView.CenterYAnchor),
            _titleLabel.TopAnchor.ConstraintGreaterThanOrEqualTo(ContentView.TopAnchor, 8),
            _titleLabel.BottomAnchor.ConstraintLessThanOrEqualTo(ContentView.BottomAnchor, -8),
        ];
        if (_subtitleLabel != null)
        {
            _subtitleLabel.LeadingAnchor.ConstraintEqualTo(_titleLabel.LeadingAnchor).Active = true;
            _subtitleLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(ContentView.TrailingAnchor, -16).Active = true;
            _stackedConstraints =
            [
                _titleLabel.TopAnchor.ConstraintEqualTo(ContentView.TopAnchor, 10),
                _subtitleLabel.TopAnchor.ConstraintEqualTo(_titleLabel.BottomAnchor, 2),
                _subtitleLabel.BottomAnchor.ConstraintLessThanOrEqualTo(ContentView.BottomAnchor, -10),
            ];
        }
        NSLayoutConstraint.ActivateConstraints(_subtitleLabel == null ? _centeredConstraints : _stackedConstraints);
    }

    /// <summary>设置或移除行尾附加控件（命令表行的主/次快捷键按钮组），标题在附加控件前尾部截断。</summary>
    internal void SetTrailingAccessory(UIView? accessory)
    {
        if (ReferenceEquals(_trailingAccessory, accessory)) return;
        NSLayoutConstraint.DeactivateConstraints(_accessoryConstraints);
        _accessoryConstraints = [];
        if (_trailingAccessory != null)
        {
            _titleTrailingAccessory?.Active = false;
            _titleTrailingAccessory = null;
            _trailingAccessory.RemoveFromSuperview();
        }

        _trailingAccessory = accessory;
        if (accessory == null)
        {
            _titleTrailingDefault.Active = true;
            return;
        }

        _titleTrailingDefault.Active = false;
        accessory.TranslatesAutoresizingMaskIntoConstraints = false;
        ContentView.AddSubview(accessory);
        _titleTrailingAccessory = _titleLabel.TrailingAnchor.ConstraintLessThanOrEqualTo(accessory.LeadingAnchor, -8);
        _accessoryConstraints =
        [
            accessory.TrailingAnchor.ConstraintEqualTo(ContentView.TrailingAnchor, -8),
            accessory.CenterYAnchor.ConstraintEqualTo(ContentView.CenterYAnchor),
            _titleTrailingAccessory,
        ];
        NSLayoutConstraint.ActivateConstraints(_accessoryConstraints);
        SetNeedsLayout();
    }

    /// <summary>刷新单元格展示状态。</summary>
    public void Configure(
        string title,
        string? subtitle,
        bool isEnabled,
        string? accessibilityValue = null,
        UIImage? icon = null,
        bool checkmarkActive = true)
    {
        _titleLabel.Text = title;
        bool hasIcon = icon != null;
        _iconView.Image = icon;
        _iconView.Hidden = !hasIcon;
        _iconView.IsAccessibilityElement = false;
        _iconView.AccessibilityElementsHidden = true;
        _titleLeadingIcon.Active = hasIcon;
        _titleLeadingPlain.Active = !hasIcon;
        if (_subtitleLabel != null)
        {
            _subtitleLabel.Text = subtitle;
            bool hasSubtitle = !string.IsNullOrWhiteSpace(subtitle);
            _subtitleLabel.Hidden = !hasSubtitle;
            _subtitleLabel.IsAccessibilityElement = hasSubtitle;
            _subtitleLabel.AccessibilityElementsHidden = !hasSubtitle;
            if (hasSubtitle)
            {
                NSLayoutConstraint.DeactivateConstraints(_centeredConstraints);
                NSLayoutConstraint.ActivateConstraints(_stackedConstraints);
            }
            else
            {
                NSLayoutConstraint.DeactivateConstraints(_stackedConstraints);
                NSLayoutConstraint.ActivateConstraints(_centeredConstraints);
            }
        }

        _checkmarkView.Hidden = !isEnabled;
        CheckmarkActive = isEnabled && checkmarkActive;
        // SETTINGS-08：已勾选但未在手机控制栏生效的命令只淡化勾号（浅灰白、低不透明度）；
        // 行、图标、文字、拖拽把手与勾选操作照常可用。
        _checkmarkView.TintColor = isEnabled && !checkmarkActive
            ? UIColor.FromWhiteAlpha((nfloat)1, (nfloat)DesignTokens.SettingsPhoneInactiveCheckOpacity)
            : UIColor.SystemBlue;
        AccessibilityTraits = isEnabled
            ? AccessibilityTraits | UIAccessibilityTrait.Selected
            : AccessibilityTraits & ~UIAccessibilityTrait.Selected;
        AccessibilityValue = accessibilityValue;
    }
}
