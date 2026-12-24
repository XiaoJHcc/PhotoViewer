using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using Windows.Foundation;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 筛选控件（FILTER-01）：排序方式、排序方向与星级筛选各占一枚弹出按钮。
/// 桌面行布局是三枚独立胶囊（FILTER-07）——各按自然宽紧凑排布、带右侧下拉箭头，
/// 空间不足时回退为同高单行胶囊；列布局固定为胶片卡片宽的双行单胶囊，按 FILTER-04 排条件 / 张数，
/// 并按 FILTER-08 在右端留出下拉尖。
/// 排序、方向、星级快捷区与星级多选区一律使用 <see cref="ToggleMenuFlyoutItem"/>，
/// 以勾选标记表达选中态；排序、方向与星级快捷区由共享状态维持组内互斥（FILTER-08）。
/// 星级快捷区覆盖多选区，多选区各条件独立并集，「全部」清空条件（FILTER-03）；
/// 菜单项带 Fluent 语义图标，星级条件末尾以原生右对齐次级文本列显示仅数字张数，未就绪留空（FILTER-04）。
/// 勾选一律由共享筛选状态回填，点选后就地校正，菜单重开时再同步一次。
/// 几何全部取共享 <see cref="WideFilterLayout"/>：行布局按钮组与开关整组居中、列布局固定胶片卡片列宽并按
/// <see cref="DesignTokens.ShellFilterLeadingInset"/> 让开整宽标题栏的 caption 区；
/// AI 版末位另有相似聚类开关（FILTER-06），标准版不创建也不留空槽（EDITION-02）。
/// </summary>
internal sealed class WindowsFilterBar : Panel
{
    /// <summary>本条筛选条是否渲染相似聚类开关（标准版为 false）。</summary>
    internal const bool ShowsSimilarityToggle = WindowsProductInfo.HasDino;

    private const string PrimaryForegroundBrushKey = "TextFillColorPrimaryBrush";
    private const string SecondaryForegroundBrushKey = "TextFillColorSecondaryBrush";

    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    /// <summary>列布局 / 行布局窄宽回退的单胶囊高度（玻璃按钮边长）。</summary>
    private static readonly double CapsuleHeight = WideFilterLayout.ColumnHeight;

    /// <summary>行布局三枚独立按钮的高度。</summary>
    private static readonly double RowButtonHeight = WideFilterLayout.RowHeight;

    /// <summary>列布局单胶囊圆角（高度一半）。</summary>
    private static readonly double CapsuleCornerRadius = CapsuleHeight / 2;

    /// <summary>行布局三枚按钮的圆角（高度一半）。</summary>
    private static readonly double RowButtonCornerRadius = RowButtonHeight / 2;

    /// <summary>行布局按钮除文字外占用的水平空间：左右内边距（含按钮描边）、箭头间距与箭头。</summary>
    private static readonly double RowEntryChrome = DesignTokens.DropdownPaddingLeft
        + DesignTokens.DropdownChevronRightInset + DesignTokens.FilterCapsuleChevronGap
        + DesignTokens.DropdownChevronSize;

    private readonly FilterBarViewModel _filter;
    private readonly Button _sortEntry;
    private readonly Button _orderEntry;
    private readonly Button _ratingEntry;
    private readonly Button _capsuleEntry;
    private readonly MenuFlyout _sortMenu;
    private readonly MenuFlyout _orderMenu;
    private readonly MenuFlyout _ratingMenu;
    private readonly MenuFlyout _capsuleMenu;
    private readonly List<MenuFlyoutSeparator> _capsuleGroupSeparators = new();
    private readonly FilterRadioGroup _sortGroup;
    private readonly FilterRadioGroup _orderGroup;
    private readonly FilterRatingGroup _ratingGroup;
    private readonly TextBlock _capsuleLabel;
    private readonly TextBlock _ratingCount;
    private readonly TextBlock _capsuleCount;
    private readonly TextBlock _measureProbe;
    private Grid? _capsuleBody;
    private FontIcon? _capsuleChevron;
    private Grid? _capsuleChevronSlot;
    private bool? _capsuleBodyIsRow;
    private readonly Button[] _segmentedEntries;
    private readonly Button[] _capsuleEntries;
#if PHOTOVIEWER_DINO
    private readonly ToggleButton _similarityToggle;
#endif
    private FilterControlMode _mode = FilterControlMode.Segmented;
    private WideFilterFrames _frames;
    private (double Sort, double Order, double Rating) _naturalWidths;
    private double _measuredScale;
    private string? _measuredRatingLabel;
    private string? _measuredCountText;
    private bool _naturalWidthsMeasured;
    private bool _measuredWithLiveProbe;
    private XamlRoot? _subscribedXamlRoot;
    private bool _syncing;
    private bool _isRowLayout = true;

    /// <summary>
    /// 创建筛选控件。
    /// </summary>
    /// <param name="filter">筛选视图模型，选项名、取值与写入都来自它。</param>
    public WindowsFilterBar(FilterBarViewModel filter)
    {
        _filter = filter;

        _sortGroup = new FilterRadioGroup(Strings.Filter.TitleSort,
            _filter.SortModes.Select(option => option.DisplayName).ToArray(),
            _filter.SortModes.Select(option => option.Value).ToArray(),
            () => _filter.SortMode,
            index =>
            {
                if (!_syncing) _filter.SortMode = (SortMode)_filter.SortModes[index].Value;
            },
            index => SortModeGlyph((SortMode)_filter.SortModes[index].Value));
        _orderGroup = new FilterRadioGroup(Strings.Filter.TitleOrder,
            _filter.SortOrders.Select(option => option.DisplayName).ToArray(),
            _filter.SortOrders.Select(option => option.Value).ToArray(),
            () => _filter.SortOrder,
            index =>
            {
                if (!_syncing) _filter.SortOrder = (SortOrder)_filter.SortOrders[index].Value;
            },
            index => SortOrderGlyph((SortOrder)_filter.SortOrders[index].Value));
        _ratingGroup = new FilterRatingGroup(_filter);

        _capsuleLabel = CreateEntryText(DesignTokens.DropdownFontSize, PrimaryForegroundBrushKey);
        _ratingCount = CreateEntryText(DesignTokens.FilterCountFontSize, SecondaryForegroundBrushKey);
        _capsuleCount = CreateEntryText(DesignTokens.FilterCountFontSize, SecondaryForegroundBrushKey);
        _measureProbe = new TextBlock
        {
            Opacity = 0,
            IsHitTestVisible = false,
            TextWrapping = TextWrapping.NoWrap,
        };
        AutomationProperties.SetAccessibilityView(_measureProbe, AccessibilityView.Raw);

        _sortEntry = CreateRowEntryButton(CreateRowEntryContent(_sortGroup.Label, null));
        _orderEntry = CreateRowEntryButton(CreateRowEntryContent(_orderGroup.Label, null));
        _ratingEntry = CreateRowEntryButton(CreateRowEntryContent(_ratingGroup.Label, _ratingCount));
        _capsuleEntry = CreateEntryButton(CreateCapsuleEntryContent(_capsuleLabel, _capsuleCount));

        _sortMenu = CreateMenu(_sortGroup.SegmentItems);
        _orderMenu = CreateMenu(_orderGroup.SegmentItems);
        _ratingMenu = CreateMenu(_ratingGroup.SegmentMenuItems);
        _capsuleMenu = CreateMenu(_sortGroup.CapsuleItems);
        AddMenuGroup(_capsuleMenu, _orderGroup.CapsuleItems, _capsuleGroupSeparators);
        AddMenuGroup(_capsuleMenu, _ratingGroup.CapsuleMenuItems, _capsuleGroupSeparators);
        _sortEntry.Flyout = _sortMenu;
        _orderEntry.Flyout = _orderMenu;
        _ratingEntry.Flyout = _ratingMenu;
        _capsuleEntry.Flyout = _capsuleMenu;
        BindExpandedState(_sortEntry, _sortMenu);
        BindExpandedState(_orderEntry, _orderMenu);
        BindExpandedState(_ratingEntry, _ratingMenu);
        BindExpandedState(_capsuleEntry, _capsuleMenu);

#if PHOTOVIEWER_DINO
        _similarityToggle = CreateSimilarityToggle();
#endif

        _segmentedEntries = new[] { _sortEntry, _orderEntry, _ratingEntry };
        _capsuleEntries = new[] { _capsuleEntry };

        Children.Add(_sortEntry);
        Children.Add(_orderEntry);
        Children.Add(_ratingEntry);
        Children.Add(_capsuleEntry);
#if PHOTOVIEWER_DINO
        Children.Add(_similarityToggle);
#endif
        Children.Add(_measureProbe);
        ApplyMode(FilterControlMode.Segmented);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _filter.PropertyChanged += OnFilterChanged;
        SyncFromViewModel();
    }

    /// <summary>RATING-04：菜单打开前关闭来源浮窗。</summary>
    internal event Action? PopupOpening;

    /// <summary>实际筛选控件边界在布局后发生变化，标题栏据此重算挖空与窄宽度回退。</summary>
    internal event Action? InteractiveBoundsChanged;

    /// <summary>验收专用：最近一次落位得到的控件形态。</summary>
    internal FilterControlMode Mode => _mode;

    /// <summary>验收专用：当前形态下的筛选入口（分段为排序 / 方向 / 星级，单胶囊为唯一入口）。</summary>
    internal IReadOnlyList<Button> Entries => _mode == FilterControlMode.Segmented ? _segmentedEntries : _capsuleEntries;

    /// <summary>验收专用：各入口当前显示的选项名。</summary>
    internal IReadOnlyList<string> EntryLabels => _mode == FilterControlMode.Segmented
        ? new[] { _sortGroup.Label.Text, _orderGroup.Label.Text, _ratingGroup.Label.Text }
        : new[] { _capsuleLabel.Text };

    /// <summary>验收专用：当前承载排序选项的入口（排序段，或单胶囊）。</summary>
    internal Button SortEntry => _mode == FilterControlMode.Segmented ? _sortEntry : _capsuleEntry;

    /// <summary>验收专用：当前承载排序选项的菜单（排序段菜单，或含三分组的单胶囊菜单）。</summary>
    internal MenuFlyout SortMenu => _mode == FilterControlMode.Segmented ? _sortMenu : _capsuleMenu;

    /// <summary>验收专用：单胶囊菜单里的筛选分组数（排序 / 方向 / 星级），不计星级组内部的分隔线。</summary>
    internal int CapsuleGroupCount => _capsuleGroupSeparators.Count + 1;

    /// <summary>验收专用：当前承载星级条件的入口（星级段，或单胶囊）。</summary>
    internal Button RatingEntry => _mode == FilterControlMode.Segmented ? _ratingEntry : _capsuleEntry;

    /// <summary>验收专用：当前承载星级条件的菜单（星级段菜单，或含三分组的单胶囊菜单）。</summary>
    internal MenuFlyout RatingMenu => _mode == FilterControlMode.Segmented ? _ratingMenu : _capsuleMenu;

    /// <summary>验收专用：当前形态实际使用的星级快捷项（组内互斥）。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> RatingQuickItems => _mode == FilterControlMode.Segmented
        ? _ratingGroup.SegmentQuickItems
        : _ratingGroup.CapsuleQuickItems;

    /// <summary>验收专用：当前形态实际使用的星级多选项（独立并集）。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> RatingMultiItems => _mode == FilterControlMode.Segmented
        ? _ratingGroup.SegmentMultiItems
        : _ratingGroup.CapsuleMultiItems;

    /// <summary>验收专用：当前形态实际使用的排序键切换项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> SortItems => _mode == FilterControlMode.Segmented
        ? _sortGroup.SegmentItems
        : _sortGroup.CapsuleItems;

    /// <summary>验收专用：当前形态实际使用的排序方向切换项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> OrderItems => _mode == FilterControlMode.Segmented
        ? _orderGroup.SegmentItems
        : _orderGroup.CapsuleItems;

    /// <summary>验收专用：顶栏排序段的切换项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> SegmentSortItems => _sortGroup.SegmentItems;

    /// <summary>验收专用：顶栏排序方向段的切换项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> SegmentOrderItems => _orderGroup.SegmentItems;

    /// <summary>验收专用：单胶囊菜单的排序键切换项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> CapsuleSortItems => _sortGroup.CapsuleItems;

    /// <summary>验收专用：单胶囊菜单的排序方向切换项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> CapsuleOrderItems => _orderGroup.CapsuleItems;

    /// <summary>验收专用：行布局排序按钮。</summary>
    internal Button SegmentSortEntry => _sortEntry;

    /// <summary>验收专用：行布局排序方向按钮。</summary>
    internal Button SegmentOrderEntry => _orderEntry;

    /// <summary>验收专用：行布局星级按钮（始终为三枚按钮第三枚）。</summary>
    internal Button SegmentRatingEntry => _ratingEntry;

    /// <summary>验收专用：本次测量的三枚按钮自然宽。</summary>
    internal (double Sort, double Order, double Rating) SegmentNaturalWidths => NaturalSegmentWidths();

    /// <summary>验收专用：星级段菜单。</summary>
    internal MenuFlyout SegmentRatingMenu => _ratingMenu;

    /// <summary>验收专用：星级段菜单的快捷项（单胶囊形态下仍须与共享状态同步）。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> SegmentRatingQuickItems => _ratingGroup.SegmentQuickItems;

    /// <summary>验收专用：星级段菜单的多选项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> SegmentRatingMultiItems => _ratingGroup.SegmentMultiItems;

    /// <summary>验收专用：单胶囊菜单的星级快捷项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> CapsuleRatingQuickItems => _ratingGroup.CapsuleQuickItems;

    /// <summary>验收专用：单胶囊菜单的星级多选项。</summary>
    internal IReadOnlyList<ToggleMenuFlyoutItem> CapsuleRatingMultiItems => _ratingGroup.CapsuleMultiItems;

    /// <summary>验收专用：单胶囊入口（分段形态下隐藏但保留内容）。</summary>
    internal Button CapsuleEntry => _capsuleEntry;

    /// <summary>验收专用：含排序、方向、星级快捷区与多选区的单胶囊菜单。</summary>
    internal MenuFlyout CapsuleMenu => _capsuleMenu;

    /// <summary>验收专用：单胶囊右端的下拉尖。</summary>
    internal FontIcon CapsuleChevron => _capsuleChevron
        ?? throw new InvalidOperationException("单胶囊下拉尖尚未构造。");

    /// <summary>验收专用：单胶囊右端承载下拉尖的固定布局槽。</summary>
    internal Grid CapsuleChevronSlot => _capsuleChevronSlot
        ?? throw new InvalidOperationException("单胶囊下拉尖布局槽尚未构造。");

    /// <summary>验收专用：星级段显示的摘要（全部 / 单选条件 / 多选）。</summary>
    internal string RatingLabel => _ratingGroup.Label.Text;

    /// <summary>验收专用：当前星级入口右侧的结果张数。</summary>
    internal string FilteredCountText => _mode == FilterControlMode.Segmented ? _ratingCount.Text : _capsuleCount.Text;

    /// <summary>验收专用：当前张数文字视图。</summary>
    internal TextBlock FilteredCountLabel => _mode == FilterControlMode.Segmented ? _ratingCount : _capsuleCount;

    /// <summary>验收专用：单胶囊左侧的星级条件摘要。</summary>
    internal string CapsuleRatingLabel => _capsuleLabel.Text;

    /// <summary>验收专用：星级入口的读屏名称（含完整条件与张数）。</summary>
    internal string RatingAutomationName => AutomationProperties.GetName(RatingEntry);

#if PHOTOVIEWER_DINO
    /// <summary>验收专用：相似聚类开关。</summary>
    internal ToggleButton SimilarityToggle => _similarityToggle;
#endif

    /// <summary>
    /// 释放订阅。
    /// </summary>
    public void Detach() => _filter.PropertyChanged -= OnFilterChanged;

    internal void RefreshLocalization()
    {
        _sortGroup.RefreshLocalization(Strings.Filter.TitleSort,
            _filter.SortModes.Select(option => option.DisplayName).ToArray());
        _orderGroup.RefreshLocalization(Strings.Filter.TitleOrder,
            _filter.SortOrders.Select(option => option.DisplayName).ToArray());
        _ratingGroup.RefreshLocalization();
#if PHOTOVIEWER_DINO
        _similarityToggle.Content = Strings.Menu.Similarity;
        ToolTipService.SetToolTip(_similarityToggle, Strings.Similarity.ToggleTooltip);
#endif
        _naturalWidthsMeasured = false;
        SyncFromViewModel();
        InvalidateMeasure();
    }

    /// <summary>
    /// 切换排布方向：上下布局整组横向居中，左右布局在文件栏单列内纵排。
    /// </summary>
    /// <param name="isRowLayout">是否为上下布局。</param>
    public void SetOrientation(bool isRowLayout)
    {
        if (_isRowLayout == isRowLayout)
        {
            return;
        }

        _isRowLayout = isRowLayout;
        InvalidateMeasure();
        InvalidateArrange();
    }

    /// <summary>
    /// 计算当前宽度下的形态与矩形（纯计算，布局与验收共用）。
    /// 列布局的前导让位取 <see cref="DesignTokens.ShellFilterLeadingInset"/>：标题栏在列布局整宽盖住文件栏，
    /// 首控件按标题栏高加 filter.margin 让开 caption；行布局整组仍从 <see cref="MainScreenLayout.FilterMargin"/> 起排。
    /// 该让位计入主轴长度，胶片栏与列布局相似面板据此自然下移。
    /// </summary>
    /// <param name="row">是否行布局。</param>
    /// <param name="contentWidth">文件栏内容区宽度。</param>
    /// <returns>形态、按钮组矩形、三枚按钮局部矩形、开关矩形与主轴长度。</returns>
    internal WideFilterFrames ComputeFrames(bool row, double contentWidth)
    {
        var (sortWidth, orderWidth, ratingWidth) = NaturalSegmentWidths();
        // FILTER-07：行布局回退胶囊按星级按钮的内容自然宽，列布局仍取胶片卡片列宽。
        double capsuleWidth = ratingWidth;
        double leadingInset = row ? MainScreenLayout.FilterMargin : DesignTokens.ShellFilterLeadingInset;
        return WideFilterLayout.Compute(row, contentWidth, FilmCardGeometry.Width(FilmCardTier.Large), leadingInset,
            sortWidth, orderWidth, ratingWidth, capsuleWidth, ShowsSimilarityToggle, DesignTokens.FilterToggleWidth);
    }

    /// <summary>取得实际筛选控件的边界，供标题栏避让；不包含横向拉伸的外层网格。</summary>
    /// <param name="relativeTo">用于表示边界坐标的参考元素。</param>
    /// <returns>筛选控件（AI 版含相似聚类开关）在参考元素内的逻辑坐标边界。</returns>
    internal Rect GetInteractiveBounds(UIElement relativeTo)
    {
        var control = _frames.Control;
        double left = control.X;
        double top = control.Y;
        double right = control.MaxX;
        double bottom = control.MaxY;
#if PHOTOVIEWER_DINO
        var toggle = _frames.Toggle;
        left = Math.Min(left, toggle.X);
        top = Math.Min(top, toggle.Y);
        right = Math.Max(right, toggle.MaxX);
        bottom = Math.Max(bottom, toggle.MaxY);
#endif
        return TransformToVisual(relativeTo).TransformBounds(new Rect(left, top, right - left, bottom - top));
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        double contentWidth = double.IsInfinity(availableSize.Width) ? NaturalContentWidth() : availableSize.Width;
        var frames = ComputeFrames(_isRowLayout, contentWidth);
        // FILTER-07：形态在量测阶段就定好，切换只改可见性，避免重排后按钮内容滞后一帧。
        ApplyMode(frames.Mode);
        MeasureChildren(frames);
        return new Size(contentWidth, frames.MainLength);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        var previous = _frames;
        var frames = ComputeFrames(_isRowLayout, finalSize.Width);
        _frames = frames;
        ApplyMode(frames.Mode);

        double controlRadius = frames.Control.Height / 2;
        _capsuleEntry.CornerRadius = new CornerRadius(controlRadius);
        if (frames.Mode == FilterControlMode.Segmented)
        {
            ArrangeChild(_sortEntry, Offset(frames.Control, frames.Sort));
            ArrangeChild(_orderEntry, Offset(frames.Control, frames.Order));
            ArrangeChild(_ratingEntry, Offset(frames.Control, frames.Rating));
        }
        else
        {
            ArrangeChild(_capsuleEntry, RectOf(frames.Control));
        }
#if PHOTOVIEWER_DINO
        ApplyToggleMetrics(frames);
        ArrangeChild(_similarityToggle, RectOf(frames.Toggle));
#endif
        _measureProbe.Arrange(new Rect(0, 0, 0, 0));
        if (frames != previous)
        {
            InteractiveBoundsChanged?.Invoke();
        }

        return finalSize;
    }

    /// <summary>未知宽度下的自然宽：三枚按钮 + 组间距 + 相似聚类开关运行段 + 两侧外边距（列布局退回文件栏内容宽）。</summary>
    /// <returns>自然内容宽。</returns>
    private double NaturalContentWidth()
    {
        if (!_isRowLayout)
        {
            return MainScreenLayout.FileBarContentWidth;
        }

        var (sortWidth, orderWidth, ratingWidth) = NaturalSegmentWidths();
        double toggleRun = ShowsSimilarityToggle ? WideFilterLayout.Gap + DesignTokens.FilterToggleWidth : 0;
        return sortWidth + orderWidth + ratingWidth + WideFilterLayout.Gap * 2
            + toggleRun + WideFilterLayout.Margin * 2;
    }

    /// <summary>
    /// 排序与方向的候选文案固定，按当前缩放倍率缓存；星级按钮按当前条件文案与当前张数计算自然宽（FILTER-04、FILTER-07）。
    /// 布局阶段只读缓存或在未挂树时以独立探针兜底，不在布局遍历内修改在树子元素。
    /// </summary>
    /// <returns>排序、方向、星级三枚按钮的自然宽。</returns>
    private (double Sort, double Order, double Rating) NaturalSegmentWidths()
    {
        double scale = CurrentRasterizationScale();
        string ratingLabel = _filter.RatingFilterLabel;
        string countText = Strings.Format.PhotoCount(_filter.FilteredCount);
        if (!_naturalWidthsMeasured
            || Math.Abs(_measuredScale - scale) > 0.001
            || !string.Equals(_measuredRatingLabel, ratingLabel, StringComparison.Ordinal)
            || !string.Equals(_measuredCountText, countText, StringComparison.Ordinal))
        {
            RefreshNaturalWidths(useLiveProbe: false);
        }

        return _naturalWidths;
    }

    /// <summary>
    /// 按当前缩放倍率量测三枚分段按钮的自然宽（含非整数 DPI 下 WinUI 布局取整后的边框、内边距与箭头槽占用）。
    /// 排序与方向按候选集最长文案冻结，星级按当前条件文案与张数自适应；
    /// 挂树后优先使用在树探针以获得当前 <see cref="XamlRoot"/> 的真实 DirectWrite 字距度量（FILTER-04、FILTER-07）。
    /// </summary>
    /// <param name="useLiveProbe">是否使用挂在可视化树内的测量探针（仅在布局外调用）。</param>
    private void RefreshNaturalWidths(bool useLiveProbe)
    {
        double scale = CurrentRasterizationScale();
        string ratingLabel = _filter.RatingFilterLabel;
        string countText = Strings.Format.PhotoCount(_filter.FilteredCount);
        bool live = useLiveProbe && IsLoaded && XamlRoot is not null;
        double chrome = RowEntryChromeForScale(scale);
        bool scaleChanged = !_naturalWidthsMeasured
            || Math.Abs(_measuredScale - scale) > 0.001
            || (live && !_measuredWithLiveProbe);

        double sortWidth = _naturalWidths.Sort;
        double orderWidth = _naturalWidths.Order;
        if (scaleChanged)
        {
            sortWidth = MeasureSegment(_filter.SortModes.Select(option => option.DisplayName), scale, chrome, live);
            orderWidth = MeasureSegment(_filter.SortOrders.Select(option => option.DisplayName), scale, chrome, live);
            _measuredScale = scale;
            _measuredWithLiveProbe = live;
            _naturalWidthsMeasured = true;
        }

        double ratingLabelWidth = CeilToPixel(
            MeasureText([ratingLabel], DesignTokens.DropdownFontSize, _ratingEntry.FontFamily, live),
            scale);
        double countWidth = CeilToPixel(
            MeasureText([countText], DesignTokens.FilterCountFontSize, _ratingEntry.FontFamily, live),
            scale);
        double ratingWidth = Math.Ceiling(
            ratingLabelWidth
            + RoundToPixel(DesignTokens.FilterCountSpacing, scale)
            + countWidth
            + chrome);
        _measuredRatingLabel = ratingLabel;
        _measuredCountText = countText;
        _naturalWidths = (sortWidth, orderWidth, ratingWidth);
    }

    /// <summary>单枚按钮自然宽：最长选项名加物理像素对齐后的外框占用，且不小于共享最小宽。</summary>
    private double MeasureSegment(IEnumerable<string> names, double scale, double chrome, bool useLiveProbe)
    {
        double textWidth = CeilToPixel(
            MeasureText(names, DesignTokens.DropdownFontSize, _sortEntry.FontFamily, useLiveProbe),
            scale);
        return Math.Max(DesignTokens.FilterSegmentMinWidth, Math.Ceiling(textWidth + chrome));
    }

    /// <summary>量测一组候选文案的最大宽度；挂树时使用同字体、同 DPI 的在树探针，离树时逐项新建探针兜底。</summary>
    private double MeasureText(IEnumerable<string> names, double fontSize, FontFamily? fontFamily, bool useLiveProbe)
    {
        var resolvedFont = fontFamily ?? FontFamily.XamlAutoFontFamily;
        double textWidth = 0;
        if (useLiveProbe)
        {
            _measureProbe.FontFamily = resolvedFont;
            _measureProbe.FontSize = fontSize;
            foreach (var name in names)
            {
                _measureProbe.Text = name;
                _measureProbe.InvalidateMeasure();
                _measureProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                textWidth = Math.Max(textWidth, _measureProbe.DesiredSize.Width);
            }

            _measureProbe.Text = string.Empty;
            return textWidth;
        }

        foreach (var name in names)
        {
            var probe = new TextBlock
            {
                FontFamily = resolvedFont,
                FontSize = fontSize,
                TextWrapping = TextWrapping.NoWrap,
                Text = name,
            };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            textWidth = Math.Max(textWidth, probe.DesiredSize.Width);
        }

        return textWidth;
    }

    /// <summary>当前窗口缩放倍率；尚未挂树时退回 1。</summary>
    private double CurrentRasterizationScale()
        => XamlRoot is { RasterizationScale: > 0 } root ? root.RasterizationScale : 1.0;

    /// <summary>按 WinUI 布局取整规则折算单枚行按钮的非文字水平占用（含非整数 DPI 下的偶数边距与箭头列进位）。</summary>
    private static double RowEntryChromeForScale(double scale) => Math.Max(
        RowEntryChrome,
        RoundToPixel(DesignTokens.DropdownPaddingLeft, scale)
            + RoundToPixel(DesignTokens.DropdownChevronRightInset, scale)
            + RoundToPixel(DesignTokens.FilterCapsuleChevronGap + DesignTokens.DropdownChevronSize, scale));

    private static double RoundToPixel(double dip, double scale)
        => Math.Round(dip * scale, MidpointRounding.AwayFromZero) / scale;

    private static double CeilToPixel(double dip, double scale)
        => Math.Ceiling(dip * scale) / scale;

    /// <summary>挂入可视化树后订阅 DPI 变化，并以真实缩放倍率重测候选文案自然宽。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= OnXamlRootChanged;
        }

        _subscribedXamlRoot = XamlRoot;
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed += OnXamlRootChanged;
        }

        var previous = _naturalWidths;
        RefreshNaturalWidths(useLiveProbe: true);
        if (_naturalWidths != previous)
        {
            InvalidateMeasure();
        }
    }

    /// <summary>移出可视化树时解除 DPI 订阅。</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= OnXamlRootChanged;
            _subscribedXamlRoot = null;
        }
    }

    /// <summary>窗口跨屏或 DPI 改变后按新缩放倍率重测自然宽（SHELL-05）。</summary>
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (Math.Abs(_measuredScale - CurrentRasterizationScale()) <= 0.001)
        {
            return;
        }

        var previous = _naturalWidths;
        RefreshNaturalWidths(useLiveProbe: true);
        if (_naturalWidths != previous)
        {
            InvalidateMeasure();
        }
    }

    /// <summary>按几何给出的矩形量测子控件：按钮按自身矩形，单胶囊按整块宽。</summary>
    /// <param name="frames">本次落位结果。</param>
    private void MeasureChildren(WideFilterFrames frames)
    {
        EnsureCapsuleBody(_isRowLayout);
        if (frames.Mode == FilterControlMode.Segmented)
        {
            MeasureChild(_sortEntry, Offset(frames.Control, frames.Sort));
            MeasureChild(_orderEntry, Offset(frames.Control, frames.Order));
            MeasureChild(_ratingEntry, Offset(frames.Control, frames.Rating));
        }
        else
        {
            MeasureChild(_capsuleEntry, RectOf(frames.Control));
        }
#if PHOTOVIEWER_DINO
        ApplyToggleMetrics(frames);
        MeasureChild(_similarityToggle, RectOf(frames.Toggle));
#endif
        _measureProbe.Measure(new Size(0, 0));
    }

    /// <summary>按形态切换三枚按钮与单胶囊内容：只改可见性，不重建控件，也不动已展开的菜单。</summary>
    /// <param name="mode">目标形态。</param>
    private void ApplyMode(FilterControlMode mode)
    {
        _mode = mode;
        bool segmented = mode == FilterControlMode.Segmented;
        Show(_sortEntry, segmented);
        Show(_orderEntry, segmented);
        Show(_ratingEntry, segmented);
        Show(_capsuleEntry, !segmented);
        EnsureCapsuleBody(_isRowLayout);
    }

    /// <summary>幂等设置可见性，避免每次布局都触发无效重排。</summary>
    /// <param name="element">子控件。</param>
    /// <param name="visible">是否显示。</param>
    private static void Show(UIElement element, bool visible)
    {
        var target = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != target)
        {
            element.Visibility = target;
        }
    }

    /// <summary>段矩形是相对控件左上角的局部坐标，叠加控件原点后才是本面板坐标。</summary>
    /// <param name="control">整块矩形。</param>
    /// <param name="segment">段局部矩形。</param>
    /// <returns>面板坐标矩形。</returns>
    private static Rect Offset(LayoutRect control, LayoutRect segment)
        => new(control.X + segment.X, control.Y + segment.Y, segment.Width, segment.Height);

    /// <summary>共享矩形转布局矩形。</summary>
    /// <param name="rect">共享矩形。</param>
    /// <returns>布局矩形。</returns>
    private static Rect RectOf(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>把子控件落到指定矩形。</summary>
    /// <param name="child">子控件。</param>
    /// <param name="rect">目标矩形。</param>
    private static void ArrangeChild(UIElement child, Rect rect) => child.Arrange(rect);

    /// <summary>量测子控件到指定矩形尺寸。</summary>
    /// <param name="child">子控件。</param>
    /// <param name="rect">目标矩形。</param>
    private static void MeasureChild(UIElement child, Rect rect) => child.Measure(new Size(rect.Width, rect.Height));

    /// <summary>
    /// 行布局弹出按钮：与单胶囊同一套交互玻璃外观（TOOLBAR-10），
    /// 圆角取高度一半，模板内边距清零、内容拉伸到整块。
    /// </summary>
    /// <param name="content">入口内容（当前选项文字、可选张数与右侧箭头）。</param>
    /// <returns>入口按钮。</returns>
    private static Button CreateRowEntryButton(UIElement content)
    {
        var button = new Button
        {
            Content = content,
            Margin = new Thickness(0),
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(RowButtonCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        WindowsControlStyles.ApplyGlassButton(button);
        // 边缘高光由 WindowsGlassBrush 按 OuterBorderEdge 绘制，清零透明占位描边，避免 150%/250% DPI 下
        // 1 DIP 描边 + 奇数折算边距各自向上取整导致标签槽缩水。
        button.BorderThickness = new Thickness(0);
        return button;
    }

    /// <summary>
    /// 单胶囊入口按钮：整枚胶囊直接承担交互玻璃外观（TOOLBAR-10），
    /// 圆角随落位高度取半圆端，模板内边距清零、内容拉伸到整块。
    /// </summary>
    /// <param name="content">入口内容（当前选项文字）。</param>
    /// <returns>入口按钮。</returns>
    private static Button CreateEntryButton(UIElement content)
    {
        var button = new Button
        {
            Content = content,
            Margin = new Thickness(0),
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(CapsuleCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        WindowsControlStyles.ApplyGlassButton(button);
        button.BorderThickness = new Thickness(0);
        return button;
    }

    /// <summary>入口文字：单行、超宽尾部省略；具体对齐由内容布局决定。</summary>
    /// <param name="fontSize">字号。</param>
    /// <param name="brushKey">前景主题画刷键。</param>
    /// <returns>文字控件。</returns>
    private static TextBlock CreateEntryText(double fontSize, string brushKey) => new()
    {
        FontSize = fontSize,
        Foreground = ThemeBrush(brushKey),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>
    /// FILTER-04/08：行布局按钮单行——条件在左并允许截断，可选张数在右以较小次级文字完整显示，
    /// 最右是下拉箭头。水平外边距直接取下拉令牌，箭头间距与箭头槽合并为单一偶数宽列，避免非整数 DPI 下多次取整吃像素。
    /// </summary>
    /// <param name="label">当前选项或星级条件，单行尾部省略。</param>
    /// <param name="count">星级按钮的结果张数；排序与方向为 null。</param>
    /// <returns>按钮内容。</returns>
    private static Grid CreateRowEntryContent(TextBlock label, TextBlock? count)
    {
        label.TextAlignment = TextAlignment.Left;
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.VerticalAlignment = VerticalAlignment.Center;

        var content = new Grid
        {
            Margin = new Thickness(
                DesignTokens.DropdownPaddingLeft,
                0,
                DesignTokens.DropdownChevronRightInset,
                0),
        };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(label);
        int chevronColumn = 1;
        if (count is not null)
        {
            count.TextAlignment = TextAlignment.Right;
            count.TextTrimming = TextTrimming.None;
            count.Margin = new Thickness(DesignTokens.FilterCountSpacing, 0, 0, 0);
            count.VerticalAlignment = VerticalAlignment.Center;
            chevronColumn = 2;
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(count, 1);
            content.Children.Add(count);
        }

        content.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(DesignTokens.FilterCapsuleChevronGap + DesignTokens.DropdownChevronSize),
        });
        var chevron = CreateFilterChevron();
        Grid.SetColumn(chevron.Slot, chevronColumn);
        content.Children.Add(chevron.Slot);
        return content;
    }

    /// <summary>
    /// 下拉箭头：Fluent common.chevronDown，字号与右缘内缩取 dropdown 令牌。
    /// 外层固定布局槽在合并箭头列内右对齐，字形盒以负外边距在槽内无裁切居中，左侧自然留出箭头间距。
    /// </summary>
    /// <returns>布局槽与其中的箭头图标。</returns>
    private static (Grid Slot, FontIcon Glyph) CreateFilterChevron()
    {
        var glyph = new FontIcon
        {
            FontFamily = WindowsIcons.FontForGlyph(WindowsIcons.ChevronDownGlyph),
            Glyph = WindowsIcons.ChevronDownGlyph,
            FontSize = DesignTokens.DropdownChevronSize,
            Foreground = TokenBrush(DesignTokens.ColorDropdownChevron),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(-2),
            IsHitTestVisible = false,
        };
        var slot = new Grid
        {
            Width = DesignTokens.DropdownChevronSize,
            Height = DesignTokens.DropdownChevronSize,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        slot.Children.Add(glyph);
        return (slot, glyph);
    }

    /// <summary>
    /// FILTER-04/08：单胶囊左侧条件与张数、右侧留出垂直居中的下拉尖。
    /// 列布局为双行左对齐，行布局窄宽回退为单行（左条件、右张数 + 箭头）。
    /// 按钮清零透明描边、水平外边距直接取下拉令牌、箭头间距与箭头槽合并为单一偶数宽列（16 DIP），
    /// 使 100%–250% 缩放下标签槽均精确保留 52 DIP，4 字星级条件不因 DPI 拆分取整而截断。
    /// </summary>
    /// <param name="label">当前星级条件，单行尾部省略。</param>
    /// <param name="count">结果张数，不截断。</param>
    /// <returns>单胶囊内容。</returns>
    private Grid CreateCapsuleEntryContent(TextBlock label, TextBlock count)
    {
        label.TextAlignment = TextAlignment.Left;
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        count.TextAlignment = TextAlignment.Left;
        count.TextTrimming = TextTrimming.None;

        var body = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _capsuleBody = body;

        var chevron = CreateFilterChevron();
        _capsuleChevron = chevron.Glyph;
        _capsuleChevronSlot = chevron.Slot;
        Grid.SetColumn(chevron.Slot, 1);

        var content = new Grid
        {
            Margin = new Thickness(
                DesignTokens.DropdownPaddingLeft,
                0,
                DesignTokens.DropdownChevronRightInset,
                0),
        };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(DesignTokens.FilterCapsuleChevronGap + DesignTokens.DropdownChevronSize),
        });
        content.Children.Add(body);
        content.Children.Add(chevron.Slot);
        EnsureCapsuleBody(row: false);
        return content;
    }

    /// <summary>
    /// 按布局方向重排单胶囊正文：列布局双行左对齐条件 / 张数，行布局窄宽回退单行左条件、右张数。
    /// 只重建正文网格的定义与子项，标签、张数与箭头控件保持不变。
    /// </summary>
    /// <param name="row">是否行布局。</param>
    private void EnsureCapsuleBody(bool row)
    {
        if (_capsuleBody is null || _capsuleBodyIsRow == row)
        {
            return;
        }

        _capsuleBody.Children.Clear();
        _capsuleBody.RowDefinitions.Clear();
        _capsuleBody.ColumnDefinitions.Clear();
        _capsuleBody.RowSpacing = 0;
        _capsuleBody.ColumnSpacing = 0;
        _capsuleLabel.TextAlignment = TextAlignment.Left;
        _capsuleCount.TextAlignment = row ? TextAlignment.Right : TextAlignment.Left;
        _capsuleCount.Margin = row
            ? new Thickness(DesignTokens.FilterCountSpacing, 0, 0, 0)
            : new Thickness(0);

        _capsuleBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_capsuleLabel, 0);
        Grid.SetColumn(_capsuleLabel, 0);
        Grid.SetRow(_capsuleCount, row ? 0 : 1);
        if (row)
        {
            _capsuleBody.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_capsuleCount, 1);
        }
        else
        {
            Grid.SetColumn(_capsuleCount, 0);
            _capsuleBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _capsuleBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _capsuleBody.RowSpacing = DesignTokens.FilterCapsuleLineGap;
        }

        _capsuleBody.Children.Add(_capsuleLabel);
        _capsuleBody.Children.Add(_capsuleCount);
        _capsuleBodyIsRow = row;
    }

    /// <summary>
    /// 原生菜单：沿入口左缘向下展开，展开前通知宿主关闭来源浮窗（RATING-04）并按共享状态回填全部勾选
    /// （FILTER-08：菜单重开时校正系统可能残留的切换态）。
    /// 入口用 <see cref="Button.Flyout"/> 挂载，点击、Enter 与空格都由原生按钮语义打开。
    /// </summary>
    /// <param name="items">首组选项。</param>
    /// <returns>菜单。</returns>
    private MenuFlyout CreateMenu(IEnumerable<MenuFlyoutItemBase> items)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var item in items)
        {
            menu.Items.Add(item);
        }

        menu.Opening += (_, _) =>
        {
            PopupOpening?.Invoke();
            SyncFromViewModel();
        };
        return menu;
    }

    /// <summary>菜单展开期间入口取按下态，关闭后恢复常态与悬停（TOOLBAR-10）。</summary>
    /// <param name="entry">菜单入口按钮。</param>
    /// <param name="menu">由该入口弹出的菜单。</param>
    private static void BindExpandedState(Button entry, MenuFlyout menu)
    {
        menu.Opening += (_, _) => WindowsControlStyles.SetGlassButtonExpanded(entry, true);
        menu.Closed += (_, _) => WindowsControlStyles.SetGlassButtonExpanded(entry, false);
    }

    /// <summary>
    /// 单胶囊菜单：首组为排序，其后每组前放一条组间分隔线；星级组内部的分隔线由星级组自己给出，不计入分组数。
    /// </summary>
    /// <param name="menu">单胶囊菜单。</param>
    /// <param name="items">该组选项。</param>
    /// <param name="groupSeparators">接收本组组间分隔线的列表。</param>
    private static void AddMenuGroup(MenuFlyout menu, IEnumerable<MenuFlyoutItemBase> items,
        List<MenuFlyoutSeparator> groupSeparators)
    {
        var separator = new MenuFlyoutSeparator();
        menu.Items.Add(separator);
        groupSeparators.Add(separator);

        foreach (var item in items)
        {
            menu.Items.Add(item);
        }
    }

#if PHOTOVIEWER_DINO
    /// <summary>开关按本次落位取共享行/列高度与半圆端。</summary>
    /// <param name="frames">本次落位结果。</param>
    private void ApplyToggleMetrics(WideFilterFrames frames)
    {
        double height = frames.Toggle.Height;
        if (height <= 0)
        {
            return;
        }

        _similarityToggle.Height = height;
        _similarityToggle.CornerRadius = new CornerRadius(height / 2);
    }

    /// <summary>
    /// 相似聚类开关（FILTER-06、TOOLBAR-10）：与筛选胶囊同一套交互玻璃五态，勾选态为半透明系统蓝玻璃；
    /// 水平内边距取 <c>filter.toggle.paddingX</c>，勾选写回视图模型（持久化在设置里）。
    /// 标准版没有这个入口，不创建控件（EDITION-02）。
    /// </summary>
    /// <returns>开关。</returns>
    private ToggleButton CreateSimilarityToggle()
    {
        var toggle = new ToggleButton
        {
            Content = Strings.Menu.Similarity,
            MinWidth = 0,
            MinHeight = 0,
            FontSize = DesignTokens.FilterToggleFontSize,
            Padding = new Thickness(DesignTokens.FilterTogglePaddingX, 0, DesignTokens.FilterTogglePaddingX, 0),
            CornerRadius = new CornerRadius(CapsuleCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        WindowsControlStyles.ApplyGlassToggleButton(toggle);
        ToolTipService.SetToolTip(toggle, Strings.Similarity.ToggleTooltip);
        toggle.Checked += (_, _) =>
        {
            if (!_syncing) _filter.IsSimilarityPanelOpen = true;
        };
        toggle.Unchecked += (_, _) =>
        {
            if (!_syncing) _filter.IsSimilarityPanelOpen = false;
        };
        return toggle;
    }
#endif

    /// <summary>视图模型 → 控件（单向，不回写避免循环）。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="e">变更参数。</param>
    private void OnFilterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(FilterBarViewModel.SortMode):
            case nameof(FilterBarViewModel.SortOrder):
            case nameof(FilterBarViewModel.SelectedRatingFilters):
            case nameof(FilterBarViewModel.FilteredCount):
            case nameof(FilterBarViewModel.RatingCounts):
            case nameof(FilterBarViewModel.AreRatingsLoaded):
                SyncFromViewModel();
                break;
#if PHOTOVIEWER_DINO
            case nameof(FilterBarViewModel.IsSimilarityPanelOpen):
                SyncFromViewModel();
                break;
#endif
        }
    }

    /// <summary>
    /// 按视图模型就地同步：只改菜单项勾选与段标签文字，不重建菜单或按钮，
    /// 因此无关通知不会关掉已展开的菜单（FILTER-08）。
    /// </summary>
    private void SyncFromViewModel()
    {
        _syncing = true;
        try
        {
            _sortGroup.SyncChecks();
            _orderGroup.SyncChecks();
            _ratingGroup.SyncChecks();
            _capsuleLabel.Text = _filter.RatingFilterLabel;
            string count = Strings.Format.PhotoCount(_filter.FilteredCount);
            _ratingCount.Text = count;
            _capsuleCount.Text = count;
            if (IsLoaded && XamlRoot is not null)
            {
                RefreshNaturalWidths(useLiveProbe: true);
            }

            InvalidateMeasure();
#if PHOTOVIEWER_DINO
            _similarityToggle.IsChecked = _filter.IsSimilarityPanelOpen;
#endif
            UpdateAutomationNames();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>读屏名称随选项更新（分段报当前值与完整星级条件，单胶囊报三分组当前值）。</summary>
    private void UpdateAutomationNames()
    {
        string rating = _filter.RatingFilterSelectionText;
        string count = Strings.Format.PhotoCount(_filter.FilteredCount);
        AutomationProperties.SetName(_sortEntry, Strings.Filter.SectionAria(_sortGroup.AutomationLabel, _sortGroup.Label.Text));
        AutomationProperties.SetName(_orderEntry, Strings.Filter.SectionAria(_orderGroup.AutomationLabel, _orderGroup.Label.Text));
        AutomationProperties.SetName(_ratingEntry, Strings.Filter.RatingAria(rating, count));
        AutomationProperties.SetName(_capsuleEntry,
            Strings.Filter.CapsuleAria(_sortGroup.Label.Text, _orderGroup.Label.Text, rating, count));
    }

    /// <summary>排序键的语义前置图标（FILTER-08）。</summary>
    /// <param name="mode">排序键。</param>
    /// <returns>Fluent 字形。</returns>
    private static string SortModeGlyph(SortMode mode) => mode switch
    {
        SortMode.Date => WindowsIcons.SortDateGlyph,
        SortMode.Size => WindowsIcons.SortSizeGlyph,
        _ => WindowsIcons.DocumentGlyph,
    };

    /// <summary>排序方向的语义前置图标（FILTER-08）。</summary>
    /// <param name="order">排序方向。</param>
    /// <returns>Fluent 字形。</returns>
    private static string SortOrderGlyph(SortOrder order)
        => order == SortOrder.Descending ? WindowsIcons.DownGlyph : WindowsIcons.UpGlyph;

    /// <summary>星级条件与桌面快捷项的语义前置图标（FILTER-08）；数字档使用对应数字圆。</summary>
    /// <param name="key">条件键。</param>
    /// <returns>Fluent 字形。</returns>
    private static string RatingGlyph(string key) => WindowsIcons.ForRatingFilter(key);

    /// <summary>
    /// FILTER-04：菜单条件末尾只显示仅数字张数；星级未就绪时返回空串，让原生次级文本列留空而不是把未读取的文件算作 0。
    /// </summary>
    /// <param name="count">条件命中张数，未就绪为 null。</param>
    /// <returns>仅数字文本或空串。</returns>
    internal static string FormatRatingCountText(int? count)
        => count is { } value ? value.ToString(CultureInfo.InvariantCulture) : string.Empty;

    /// <summary>FILTER-04：菜单项读屏名称在就绪时附带条件名与张数，未就绪只报条件名。</summary>
    /// <param name="option">星级条件。</param>
    /// <param name="count">条件命中张数，未就绪为 null。</param>
    /// <returns>菜单项的读屏名称。</returns>
    internal static string FormatRatingCountAutomationName(RatingFilterOption option, int? count)
        => FormatRatingCountAutomationName(option.DisplayName, count);

    /// <summary>FILTER-04：桌面快捷项读屏名称在就绪时附带快捷名与张数，未就绪只报快捷名。</summary>
    /// <param name="option">桌面星级快捷项。</param>
    /// <param name="count">快捷项命中张数，未就绪为 null。</param>
    /// <returns>菜单项的读屏名称。</returns>
    internal static string FormatRatingCountAutomationName(RatingQuickFilterOption option, int? count)
        => FormatRatingCountAutomationName(option.DisplayName, count);

    private static string FormatRatingCountAutomationName(string displayName, int? count)
        => count is { } value ? $"{displayName}，{value}" : displayName;

    /// <summary>菜单项的 Fluent 前置图标（MENU-06 同一套字体与尺寸）。</summary>
    /// <param name="glyph">字形码位。</param>
    /// <returns>可直接作为 <c>MenuFlyoutItem.Icon</c> 的图标元素。</returns>
    private static FontIcon CreateMenuIcon(string glyph) => new()
    {
        FontFamily = WindowsIcons.FontForGlyph(glyph),
        Glyph = glyph,
        FontSize = DesignTokens.MenuIconFontSize,
    };

    /// <summary>读取 WinUI 主题画刷；缺失时退回透明，避免资源键漂移让控件构造失败。</summary>
    /// <param name="key">资源键。</param>
    /// <returns>画刷。</returns>
    private static Brush ThemeBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : TransparentBrush;

    /// <summary>把设计令牌颜色转成画刷。</summary>
    /// <param name="argb">令牌 ARGB 颜色。</param>
    /// <returns>不透明画刷。</returns>
    private static SolidColorBrush TokenBrush(uint argb) => new(WindowsLayout.Token(argb));

    /// <summary>
    /// 一个组内互斥的分组（排序方式 / 排序方向）：选项名与共享取值来自视图模型，
    /// 菜单项备两套实例——段菜单与单胶囊菜单各持一套（同一项不能同时属于两个菜单）。
    /// 选中态以 <see cref="ToggleMenuFlyoutItem.IsChecked"/> 的勾选标记表达；点选后立即按共享状态
    /// 校正整组勾选，重复点选当前项不会因系统自动翻转而取消勾选（FILTER-08）。
    /// </summary>
    private sealed class FilterRadioGroup
    {
        /// <summary>创建分组。</summary>
        /// <param name="automationLabel">读屏名称里的组名（排序方式 / 排序方向）。</param>
        /// <param name="names">选项显示名。</param>
        /// <param name="values">选项对应的共享取值。</param>
        /// <param name="currentValue">读取视图模型当前取值。</param>
        /// <param name="apply">写入视图模型。</param>
        /// <param name="glyph">选项的菜单图标字形。</param>
        internal FilterRadioGroup(string automationLabel, string[] names, object[] values,
            Func<object?> currentValue, Action<int> apply, Func<int, string> glyph)
        {
            AutomationLabel = automationLabel;
            Names = names;
            Values = values;
            CurrentValue = currentValue;
            Apply = apply;
            Label = CreateEntryText(DesignTokens.DropdownFontSize, PrimaryForegroundBrushKey);
            for (var index = 0; index < names.Length; index++)
            {
                SegmentItems.Add(CreateItem(index, glyph(index)));
                CapsuleItems.Add(CreateItem(index, glyph(index)));
            }
        }

        /// <summary>读屏名称里的组名。</summary>
        internal string AutomationLabel { get; private set; }

        /// <summary>选项显示名。</summary>
        internal string[] Names { get; }

        /// <summary>选项对应的共享取值。</summary>
        internal object[] Values { get; }

        /// <summary>读取视图模型当前取值。</summary>
        internal Func<object?> CurrentValue { get; }

        /// <summary>写入视图模型。</summary>
        internal Action<int> Apply { get; }

        /// <summary>段按钮上的当前选项文字。</summary>
        internal TextBlock Label { get; }

        /// <summary>段菜单的选项（进入本组的段弹出菜单）。</summary>
        internal List<ToggleMenuFlyoutItem> SegmentItems { get; } = new();

        /// <summary>单胶囊菜单的选项（三分组共用同一个菜单）。</summary>
        internal List<ToggleMenuFlyoutItem> CapsuleItems { get; } = new();

        internal void RefreshLocalization(string automationLabel, string[] names)
        {
            AutomationLabel = automationLabel;
            for (var index = 0; index < Names.Length; index++)
            {
                Names[index] = names[index];
                SegmentItems[index].Text = names[index];
                CapsuleItems[index].Text = names[index];
            }
            SyncChecks();
        }

        /// <summary>把共享取值同步到两套菜单的勾选态，并更新段标签。</summary>
        internal void SyncChecks()
        {
            int current = CurrentIndexOf();
            for (var index = 0; index < Names.Length; index++)
            {
                bool selected = index == current;
                SegmentItems[index].IsChecked = selected;
                CapsuleItems[index].IsChecked = selected;
            }

            Label.Text = current < 0 ? string.Empty : Names[current];
        }

        /// <summary>创建一个带勾选标记的菜单项，选中即写回共享状态（原生菜单随后自行收起）。</summary>
        /// <param name="index">选项下标。</param>
        /// <param name="glyph">选项图标字形。</param>
        /// <returns>菜单项。</returns>
        private ToggleMenuFlyoutItem CreateItem(int index, string glyph)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = Names[index],
                Icon = CreateMenuIcon(glyph),
            };
            item.Click += (_, _) =>
            {
                Apply(index);
                // WinUI 在 Click 之前已翻转本项 IsChecked；共享取值未变时不会发通知，
                // 这里显式按组内互斥回填，重复点选当前项仍保持勾选（FILTER-08）。
                SyncChecks();
            };
            return item;
        }

        /// <summary>当前值在选项里的下标；不一致时记录日志并返回 -1，避免配置漂移在 UI 回调里抛异常。</summary>
        /// <returns>下标，找不到为 -1。</returns>
        private int CurrentIndexOf()
        {
            var target = CurrentValue();
            for (var index = 0; index < Values.Length; index++)
            {
                if (Equals(Values[index], target))
                {
                    return index;
                }
            }

            NativeStartupLog.Write($"筛选选项缺少取值 {target};视图模型与控件选项不一致,已清空选择。");
            return -1;
        }
    }

    /// <summary>
    /// 星级筛选分组（FILTER-03）：桌面菜单先排快捷区（组内互斥），以分隔线隔开多选区（独立并集）；
    /// 「全部」在无条件时保持勾选；段菜单与单胶囊菜单各持一套切换项，勾选一律从共享条件集回填。
    /// </summary>
    private sealed class FilterRatingGroup
    {
        private readonly FilterBarViewModel _filter;

        /// <summary>创建星级分组。</summary>
        /// <param name="filter">筛选视图模型。</param>
        internal FilterRatingGroup(FilterBarViewModel filter)
        {
            _filter = filter;
            Label = CreateEntryText(DesignTokens.DropdownFontSize, PrimaryForegroundBrushKey);
            foreach (var option in filter.DesktopRatingQuickFilters)
            {
                SegmentQuickItems.Add(CreateQuickItem(option));
                CapsuleQuickItems.Add(CreateQuickItem(option));
            }

            foreach (var option in filter.DesktopRatingMultiFilters)
            {
                SegmentMultiItems.Add(CreateMultiItem(option));
                CapsuleMultiItems.Add(CreateMultiItem(option));
            }

            AddMenuLayout(SegmentMenuItems, SegmentQuickItems, SegmentMultiItems);
            AddMenuLayout(CapsuleMenuItems, CapsuleQuickItems, CapsuleMultiItems);
        }

        /// <summary>读屏名称里的组名。</summary>
        internal string AutomationLabel => Strings.Filter.TitleRating;

        /// <summary>段按钮上的当前条件摘要（全部 / 快捷预设 / 单条件 / 多选）。</summary>
        internal TextBlock Label { get; }

        /// <summary>段菜单的快捷项（全部、一星以上至四星以上）。</summary>
        internal List<ToggleMenuFlyoutItem> SegmentQuickItems { get; } = new();

        /// <summary>段菜单的多选项（无星级、数字档、已拒绝、星级冲突）。</summary>
        internal List<ToggleMenuFlyoutItem> SegmentMultiItems { get; } = new();

        /// <summary>单胶囊菜单的快捷项。</summary>
        internal List<ToggleMenuFlyoutItem> CapsuleQuickItems { get; } = new();

        /// <summary>单胶囊菜单的多选项。</summary>
        internal List<ToggleMenuFlyoutItem> CapsuleMultiItems { get; } = new();

        /// <summary>星级菜单条目：快捷区、分隔线、多选区。</summary>
        internal List<MenuFlyoutItemBase> SegmentMenuItems { get; } = new();

        /// <summary>单胶囊菜单条目：快捷区、分隔线、多选区。</summary>
        internal List<MenuFlyoutItemBase> CapsuleMenuItems { get; } = new();

        internal void RefreshLocalization()
        {
            for (var index = 0; index < _filter.DesktopRatingQuickFilters.Count; index++)
            {
                string name = _filter.DesktopRatingQuickFilters[index].DisplayName;
                SegmentQuickItems[index].Text = name;
                CapsuleQuickItems[index].Text = name;
            }
            for (var index = 0; index < _filter.DesktopRatingMultiFilters.Count; index++)
            {
                string name = _filter.DesktopRatingMultiFilters[index].DisplayName;
                SegmentMultiItems[index].Text = name;
                CapsuleMultiItems[index].Text = name;
            }
            SyncChecks();
        }

        /// <summary>按共享条件集回填两套菜单的快捷区与多选区勾选态、末尾张数、读屏名称与段摘要。</summary>
        internal void SyncChecks()
        {
            for (var index = 0; index < _filter.DesktopRatingQuickFilters.Count; index++)
            {
                var option = _filter.DesktopRatingQuickFilters[index];
                bool selected = _filter.IsRatingFilterSelected(option.Key);
                int? count = _filter.GetDisplayRatingFilterCount(option.Key);
                string countText = FormatRatingCountText(count);
                string accessibleName = FormatRatingCountAutomationName(option, count);
                ApplyItem(SegmentQuickItems[index], selected, countText, accessibleName);
                ApplyItem(CapsuleQuickItems[index], selected, countText, accessibleName);
            }

            for (var index = 0; index < _filter.DesktopRatingMultiFilters.Count; index++)
            {
                var option = _filter.DesktopRatingMultiFilters[index];
                bool selected = _filter.IsRatingFilterSelected(option.Key);
                // FILTER-04：菜单不关闭时就地补齐已就绪条件的张数；未就绪的条件留空。
                int? count = _filter.GetDisplayRatingFilterCount(option.Key);
                string countText = FormatRatingCountText(count);
                string accessibleName = FormatRatingCountAutomationName(option, count);
                ApplyItem(SegmentMultiItems[index], selected, countText, accessibleName);
                ApplyItem(CapsuleMultiItems[index], selected, countText, accessibleName);
            }

            Label.Text = _filter.RatingFilterLabel;
        }

        /// <summary>把一个星级菜单项同步到共享状态：勾选、末尾仅数字张数与读屏名称。</summary>
        /// <param name="item">段菜单或单胶囊菜单中的切换项。</param>
        /// <param name="selected">该条件是否被选中。</param>
        /// <param name="countText">仅数字张数；未就绪为空串。</param>
        /// <param name="accessibleName">读屏名称。</param>
        private static void ApplyItem(ToggleMenuFlyoutItem item, bool selected, string countText, string accessibleName)
        {
            item.IsChecked = selected;
            item.KeyboardAcceleratorTextOverride = countText;
            AutomationProperties.SetName(item, accessibleName);
        }

        /// <summary>按「快捷区 + 分隔线 + 多选区」排布一套菜单条目。</summary>
        private static void AddMenuLayout(List<MenuFlyoutItemBase> menuItems,
            List<ToggleMenuFlyoutItem> quickItems, List<ToggleMenuFlyoutItem> multiItems)
        {
            menuItems.AddRange(quickItems);
            menuItems.Add(new MenuFlyoutSeparator());
            menuItems.AddRange(multiItems);
        }

        /// <summary>创建桌面快捷项；点选以对应集合覆盖多选区，随后立即校正全部勾选。</summary>
        /// <param name="option">快捷项。</param>
        /// <returns>菜单项。</returns>
        private ToggleMenuFlyoutItem CreateQuickItem(RatingQuickFilterOption option)
        {
            int? count = _filter.GetDisplayRatingFilterCount(option.Key);
            var item = new ToggleMenuFlyoutItem
            {
                Text = option.DisplayName,
                Icon = CreateMenuIcon(RatingGlyph(option.Key)),
                KeyboardAcceleratorTextOverride = FormatRatingCountText(count),
            };
            AutomationProperties.SetName(item, FormatRatingCountAutomationName(option, count));
            item.Click += (_, _) =>
            {
                _filter.ApplyRatingQuickFilter(option.Key);
                // WinUI 在 Click 之前已翻转本项 IsChecked；重复点选当前快捷项时共享集合不变，
                // 这里按语义立即回填，保持快捷区勾选而不被系统取消（FILTER-03/08）。
                SyncChecks();
            };
            return item;
        }

        /// <summary>创建一个多选菜单项；点选只切换共享条件，勾选随后由共享状态回填。</summary>
        /// <param name="option">星级条件。</param>
        /// <returns>菜单项。</returns>
        private ToggleMenuFlyoutItem CreateMultiItem(RatingFilterOption option)
        {
            int? count = _filter.GetDisplayRatingFilterCount(option.Key);
            var item = new ToggleMenuFlyoutItem
            {
                Text = option.DisplayName,
                Icon = CreateMenuIcon(RatingGlyph(option.Key)),
                KeyboardAcceleratorTextOverride = FormatRatingCountText(count),
            };
            AutomationProperties.SetName(item, FormatRatingCountAutomationName(option, count));
            item.Click += (_, _) =>
            {
                _filter.ToggleRatingFilter(option.Key);
                // WinUI 在 Click 之前已翻转本项 IsChecked：空条件点「全部」会被系统取消勾选，
                // 这里按共享条件立即回填，「全部」与多选的真实状态始终一致（FILTER-03/08）。
                SyncChecks();
            };
            return item;
        }
    }
}
