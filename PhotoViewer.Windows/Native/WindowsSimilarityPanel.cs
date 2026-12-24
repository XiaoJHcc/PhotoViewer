using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using Windows.Foundation;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 原生相似聚类面板:相似项列表(分数柱条)、空态/未提取占位、"提取全部 / 补齐全部"按钮与进度条。
/// 三态由 <see cref="SimilarityPanelViewModel"/> 的 HasItems / HasUnindexed / IsStateIndexing 驱动,
/// 点选相似项走 <see cref="SimilarityPanelViewModel.SelectItemCommand"/> 切主图但保留主列表锚点。
/// </summary>
internal sealed class WindowsSimilarityPanel : Grid
{
    private readonly MainViewModel _main;
    private readonly SimilarityPanelViewModel _panel;
    private readonly Func<ImageFile, int, Task> _rate;
    private readonly Action<ImageFile, Button> _showSources;
    private readonly Action<ImageFile, FrameworkElement>? _showShake;
    private readonly Action<ImageFile, FrameworkElement>? _showCardRatingPopup;
    private readonly Border _frame;
    private readonly Grid _content;
    private readonly ScrollViewer _scroll;
    private readonly Stack<WindowsThumbnailCard> _pool = new();

    /// <summary>当前列表容器;换数据源时整体换新(见 <see cref="ReloadItems"/>)。</summary>
    private ItemsRepeater? _repeater;

    /// <summary>当前容器的排布;每个容器各配一份,虚拟化算法把已实现区间存在它自己身上。</summary>
    private StackLayout _stackLayout = new() { Orientation = Orientation.Vertical, Spacing = FilmstripGeometry.Spacing };

    private readonly StackPanel _emptyPanel;
    private readonly TextBlock _unindexedPlaceholder;
    private readonly TextBlock _fullPlaceholder;
    private readonly TextBlock _errorText;
    private readonly TextBlock _dockedError;
    private readonly SimilarityActionView _emptyActions;
    private readonly SimilarityActionView _dockedActions;

    private bool _isRowLayout = true;
    private double _availableWidth = double.NaN;
    private bool _refreshPending;
    private IReadOnlyList<SimilarityItem> _items = Array.Empty<SimilarityItem>();

    /// <summary>
    /// 创建相似聚类面板。
    /// </summary>
    /// <param name="main">主视图模型</param>
    /// <param name="rate">评分回调</param>
    /// <param name="showSources">冲突卡片的来源浮窗入口</param>
    public WindowsSimilarityPanel(MainViewModel main, Func<ImageFile, int, Task> rate,
        Action<ImageFile, Button> showSources, Action<ImageFile, FrameworkElement>? showShake = null,
        Action<ImageFile, FrameworkElement>? showCardRatingPopup = null)
    {
        _main = main;
        _panel = main.FileVM.SimilarityPanel;
        _rate = rate;
        _showSources = showSources;
        _showShake = showShake;
        _showCardRatingPopup = showCardRatingPopup;

        _emptyActions = new SimilarityActionView(StartIndexing, showUnindexedCount: false);
        _dockedActions = new SimilarityActionView(StartIndexing, showUnindexedCount: true);

        _unindexedPlaceholder = Placeholder(Strings.Similarity.EmptyNotExtracted);
        _fullPlaceholder = Placeholder(Strings.Similarity.EmptyNone);
        _errorText = new TextBlock
        {
            FontSize = DesignTokens.SimDockFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimError)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = DesignTokens.SimErrorMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        // SIM-10：列表态的动作区同样承载提取错误，与空态栈共享同一错误文本。
        _dockedError = new TextBlock
        {
            FontSize = DesignTokens.SimDockFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimError)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = DesignTokens.SimErrorMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _dockedActions.Children.Add(_dockedError);
        _emptyPanel = new StackPanel
        {
            Spacing = DesignTokens.SimEmptySpacing,
            Margin = new Thickness(DesignTokens.SimEmptyMargin),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _emptyPanel.Children.Add(_unindexedPlaceholder);
        _emptyPanel.Children.Add(_fullPlaceholder);
        _emptyPanel.Children.Add(_emptyActions);
        _emptyPanel.Children.Add(_errorText);

        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollMode = ScrollMode.Enabled,
            ZoomMode = ZoomMode.Disabled,
            Visibility = Visibility.Collapsed,
        };

        _content = new Grid();
        _content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _content.Children.Add(_scroll);
        _content.Children.Add(_dockedActions);
        _content.Children.Add(_emptyPanel);

        _frame = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimPanelBackground)),
            BorderBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimPanelBorder)),
            BorderThickness = new Thickness(SimilarityPanelGeometry.BorderWidth),
            CornerRadius = new CornerRadius(DesignTokens.SimPanelCornerRadius),
            Margin = new Thickness(0, 0, SimilarityPanelGeometry.Margin, 0),
            MinWidth = SimilarityPanelGeometry.MinWidth,
            MinHeight = SimilarityPanelGeometry.MinHeight,
            Child = _content,
        };
        Children.Add(_frame);

        _main.PropertyChanged += OnMainChanged;
        _main.Settings.PresentationChanged += OnSettingsPresentationChanged;
        _panel.PropertyChanged += OnPanelChanged;
        _isRowLayout = _main.IsRowLayout;
        ApplyOrientation();
        ReloadItems();
        Refresh();
    }

    /// <summary>面板宽度因停靠区内容或列表项数变化时通知主窗口重排。</summary>
    internal event Action? LayoutSizeChanged;

    /// <summary>释放订阅。</summary>
    public void Detach()
    {
        _main.PropertyChanged -= OnMainChanged;
        _main.Settings.PresentationChanged -= OnSettingsPresentationChanged;
        _panel.PropertyChanged -= OnPanelChanged;
        if (_repeater is { } repeater)
        {
            UnbindRealizedCards(repeater);
        }

        _pool.Clear();
    }

    /// <summary>验收专用:列表是否可见。</summary>
    internal bool ListVisible => _scroll.Visibility == Visibility.Visible;

    /// <summary>验收专用:列表项数。</summary>
    internal int ItemCount => _items.Count;

    /// <summary>验收专用:空态占位是否可见。</summary>
    internal bool EmptyVisible => _emptyPanel.Visibility == Visibility.Visible;

    /// <summary>验收专用:动作按钮文案。</summary>
    internal string ActionButtonText => _emptyActions.ButtonText;

    /// <summary>切换单行/单列布局:上下布局列表横排、动作区贴右;左右布局列表竖排、动作区贴底。</summary>
    /// <param name="isRowLayout">是否为上下布局</param>
    public void SetOrientation(bool isRowLayout)
    {
        _isRowLayout = isRowLayout;
        ApplyOrientation();
        ReloadItems();
    }

    /// <summary>
    /// 按可用宽度落面板宽度(SIM-01/SIM-07):行布局取共享 <see cref="SimilarityPanelGeometry.RowWidth"/>
    /// （已含停靠区、可用宽一半上限与外边距）;列布局固定 <see cref="SimilarityPanelGeometry.PanelWidth"/> 加同一份外边距。
    /// </summary>
    /// <param name="availableWidth">文件栏/窗口可用宽度。</param>
    /// <param name="hasItems">是否有相似项。</param>
    /// <param name="itemCount">相似项数量。</param>
    internal void SetAvailableWidth(double availableWidth, bool hasItems, int itemCount)
    {
        _availableWidth = availableWidth;
        if (availableWidth <= 1)
        {
            // 首帧布局前宽度未知：交给内容自然宽度,布局完成后再夹到一半。
            Width = double.NaN;
            MaxWidth = double.PositiveInfinity;
            return;
        }

        if (_isRowLayout)
        {
            double dockWidth = DockMeasureWidth();
            double width = Math.Max(0,
                SimilarityPanelGeometry.RowWidth(hasItems, itemCount, availableWidth, dockWidth));
            Width = width;
            MaxWidth = width;
            // RowWidth 已含 4 点外边距；面板占满该宽度，外框再让出右边距，卡片才不会被裁掉 4 点。
            _frame.Margin = new Thickness(0, 0, SimilarityPanelGeometry.Margin, 0);
            return;
        }

        // SIM-07：列布局面板宽 sim.panel.width，文件栏再加一份 sim.panel.margin 作右侧留白。
        Width = SimilarityPanelGeometry.PanelWidth + SimilarityPanelGeometry.Margin;
        MaxWidth = Width;
        _frame.Margin = new Thickness(0, 0, SimilarityPanelGeometry.Margin, 0);
    }

    /// <summary>
    /// 行布局列表态右侧停靠区的自然宽度(SIM-07):取共享 <see cref="SimilarityPanelGeometry.DockWidth"/>。
    /// 用无限宽测一次动作区后读 <see cref="UIElement.DesiredSize"/>,面板自身宽度不参与这次测量,
    /// 因此不会形成"宽度→测量→宽度"的布局循环。空态或动作区未显示时不预留。
    /// </summary>
    /// <returns>停靠区宽度;不预留时为 0。</returns>
    private double DockMeasureWidth()
    {
        if (!_isRowLayout || _dockedActions.Visibility != Visibility.Visible)
        {
            return 0;
        }

        _dockedActions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // DesiredSize 已含动作区自身左右外边距;DockWidth 会再补两侧 sim.dock.margin,先扣除避免重复。
        double contentWidth = Math.Max(0,
            _dockedActions.DesiredSize.Width - _dockedActions.Margin.Left - _dockedActions.Margin.Right);
        return SimilarityPanelGeometry.DockWidth(contentWidth);
    }

    /// <summary>应用当前方向的列表轴与动作区停靠位置。</summary>
    private void ApplyOrientation()
    {
        _stackLayout.Orientation = _isRowLayout ? Orientation.Horizontal : Orientation.Vertical;
        _scroll.HorizontalScrollMode = _isRowLayout ? ScrollMode.Enabled : ScrollMode.Disabled;
        _scroll.VerticalScrollMode = _isRowLayout ? ScrollMode.Disabled : ScrollMode.Enabled;
        _scroll.HorizontalScrollBarVisibility = _isRowLayout ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _scroll.VerticalScrollBarVisibility = _isRowLayout ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        // SIM-07:行布局填满主窗口分配的 155 高,列布局填满文件栏高。
        _frame.VerticalAlignment = VerticalAlignment.Stretch;

        Grid.SetRow(_dockedActions, _isRowLayout ? 0 : 1);
        Grid.SetColumn(_dockedActions, _isRowLayout ? 1 : 0);
        // 行布局停靠区的左右留白取 sim.dock.margin，与 RowWidth 预留的停靠区宽度同口径。
        _dockedActions.Margin = _isRowLayout
            ? new Thickness(DesignTokens.SimDockMargin, DesignTokens.SimDockMargin,
                DesignTokens.SimDockMargin, DesignTokens.SimDockMargin)
            : new Thickness(
                DesignTokens.SimDockMargin,
                DesignTokens.SimDockMargin,
                DesignTokens.SimDockMargin,
                DesignTokens.SimListPadding);
        _dockedActions.VerticalAlignment = _isRowLayout ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        if (_repeater is { } repeater)
        {
            ApplyRepeaterLayout(repeater);
        }
    }

    /// <summary>SIM-07:行布局列表在 155 高描边内垂直居中,列布局列表贴顶居中。</summary>
    /// <param name="repeater">列表容器。</param>
    private void ApplyRepeaterLayout(ItemsRepeater repeater)
    {
        if (_isRowLayout)
        {
            repeater.VerticalAlignment = VerticalAlignment.Center;
            repeater.HorizontalAlignment = HorizontalAlignment.Left;
            repeater.Margin = new Thickness(DesignTokens.SimEmptyMargin, 0, DesignTokens.SimEmptyMargin, 0);
        }
        else
        {
            repeater.VerticalAlignment = VerticalAlignment.Top;
            repeater.HorizontalAlignment = HorizontalAlignment.Center;
            repeater.Margin = new Thickness(DesignTokens.SimEmptyMargin);
        }
    }

    /// <summary>面板状态变化:合并到一轮刷新。</summary>
    private void OnPanelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => ScheduleRefresh();

    /// <summary>面板宽度是否发生变化(含 NaN 与有限值互变)。</summary>
    private static bool WidthChanged(double previous, double current)
    {
        if (double.IsNaN(previous) || double.IsNaN(current))
        {
            return double.IsNaN(previous) != double.IsNaN(current);
        }

        return Math.Abs(previous - current) > 0.5;
    }

    /// <summary>设置展示影响:星级显隐切换时刷新已实现卡片。</summary>
    /// <param name="impact">本次设置变化影响的主屏区域。</param>
    private void OnSettingsPresentationChanged(SettingsChangeImpact impact)
    {
        if ((impact & SettingsChangeImpact.Localization) != 0)
        {
            _unindexedPlaceholder.Text = Strings.Similarity.EmptyNotExtracted;
            _fullPlaceholder.Text = Strings.Similarity.EmptyNone;
            Refresh();
            if (_repeater is { } localizedRepeater)
            {
                RefreshCardLocalization(localizedRepeater);
            }
        }

        if ((impact & SettingsChangeImpact.Rating) != 0 && _repeater is { } repeater)
        {
            RefreshCardRatingVisibility(repeater);
        }
    }

    /// <summary>递归刷新已实现卡片的本地化读屏文案。</summary>
    private static void RefreshCardLocalization(DependencyObject container)
    {
        if (container is WindowsThumbnailCard card)
        {
            card.RefreshLocalization();
            return;
        }

        int children = VisualTreeHelper.GetChildrenCount(container);
        for (int index = 0; index < children; index++)
        {
            RefreshCardLocalization(VisualTreeHelper.GetChild(container, index));
        }
    }

    /// <summary>递归刷新已实现卡片的星级显隐。</summary>
    private void RefreshCardRatingVisibility(DependencyObject container)
    {
        if (container is WindowsThumbnailCard card)
        {
            card.SetShowRating(_main.Settings.ShowRating);
            return;
        }

        int children = VisualTreeHelper.GetChildrenCount(container);
        for (int index = 0; index < children; index++)
        {
            RefreshCardRatingVisibility(VisualTreeHelper.GetChild(container, index));
        }
    }

    /// <summary>布局方向变化时重排。</summary>
    private void OnMainChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsRowLayout))
        {
            SetOrientation(_main.IsRowLayout);
        }
    }

    /// <summary>合并刷新:一轮内多次变化只重建一次。</summary>
    private void ScheduleRefresh()
    {
        if (_refreshPending)
        {
            return;
        }

        _refreshPending = true;
        UiDispatcher.Post(() =>
        {
            _refreshPending = false;
            Refresh();
        }, UiPriority.Background);
    }

    /// <summary>按视图模型状态刷新列表与动作区。</summary>
    private void Refresh()
    {
        try
        {
            if (!ReferenceEquals(_items, _panel.SimilarItems))
            {
                ReloadItems();
            }

            bool hasItems = _panel.HasItems;
            _scroll.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            _dockedActions.Visibility = hasItems && _panel.ShowActionArea ? Visibility.Visible : Visibility.Collapsed;
            _emptyPanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            _unindexedPlaceholder.Visibility = _panel.ShowUnindexedPlaceholder ? Visibility.Visible : Visibility.Collapsed;
            _fullPlaceholder.Visibility = _panel.ShowFullPlaceholder ? Visibility.Visible : Visibility.Collapsed;
            _errorText.Text = _panel.IndexError ?? string.Empty;
            _errorText.Visibility = _panel.HasIndexError ? Visibility.Visible : Visibility.Collapsed;
            _dockedError.Text = _panel.IndexError ?? string.Empty;
            _dockedError.Visibility = _panel.ShowActionAreaError ? Visibility.Visible : Visibility.Collapsed;

            _emptyActions.Refresh(_panel);
            _dockedActions.Refresh(_panel);

            // 停靠区内容(未提取张数、按钮、进度、错误)变了，行布局要重算面板宽度(SIM-07)。
            // 文本在上一步才落定，这里重算才能量到新的自然宽。
            if (_isRowLayout && _availableWidth > 1)
            {
                double previousWidth = Width;
                SetAvailableWidth(_availableWidth, hasItems, _panel.SimilarItems.Count);
                if (WidthChanged(previousWidth, Width))
                {
                    LayoutSizeChanged?.Invoke();
                }
            }
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("similarity panel refresh", ex);
        }
    }

    /// <summary>
    /// 新建列表容器。换数据源必须换新容器:ItemsRepeater 替换 ItemsSource 只重置自己的实现索引,
    /// 已实现的卡片不会随之撤下,旧卡片会一直留在容器里(见 <see cref="ReloadItems"/>)。
    /// </summary>
    private ItemsRepeater CreateRepeater()
    {
        // 每个容器各配一份 StackLayout:虚拟化算法把已实现区间存在 Layout 自己身上,
        // 新旧容器共用一份会把上一个容器的实现状态当成当前状态。
        _stackLayout = new StackLayout { Orientation = Orientation.Vertical, Spacing = FilmstripGeometry.Spacing };
        ApplyOrientation();
        var repeater = new ItemsRepeater
        {
            Layout = _stackLayout,
            ItemTemplate = new ItemFactory(this),
        };
        ApplyRepeaterLayout(repeater);
        return repeater;
    }

    /// <summary>
    /// 重建相似项列表(引用变化时)。数据源整体换一份时容器也整体换新:
    /// ItemsRepeater 换 ItemsSource 不回收已实现的元素,旧卡片会积在视觉树里(还继续持有位图与文件属性订阅)。
    /// 旧容器连同它的卡片一起脱离视觉树,卡片逐个解绑。
    /// </summary>
    private void ReloadItems()
    {
        _items = _panel.SimilarItems;
        if (_repeater is { } previous)
        {
            _scroll.Content = null;
            UnbindRealizedCards(previous);
        }

        _pool.Clear();
        var repeater = CreateRepeater();
        repeater.ItemsSource = _items;
        _scroll.Content = repeater;
        _repeater = repeater;
    }

    /// <summary>解绑被丢弃容器上挂着的卡片,避免残留缩略图位图与文件属性订阅。</summary>
    private static void UnbindRealizedCards(DependencyObject container)
    {
        if (container is WindowsThumbnailCard card)
        {
            card.Unbind();
            return;
        }

        int children = VisualTreeHelper.GetChildrenCount(container);
        for (int index = 0; index < children; index++)
        {
            UnbindRealizedCards(VisualTreeHelper.GetChild(container, index));
        }
    }

    /// <summary>取一张卡片:回收池优先,否则新建。</summary>
    private WindowsThumbnailCard RentCard(SimilarityItem item)
    {
        var card = _pool.Count > 0
            ? _pool.Pop()
            : new WindowsThumbnailCard(SelectItem, _rate, _showSources, _showShake, _showCardRatingPopup);
        card.Bind(item.File, _main.Settings.ShowRating,
            secondLineText: $"{Math.Clamp(item.Score, 0, 1) * 100:0}%",
            secondLineProgress: SimilarityProgressFraction(item.Score),
            highlightMainImage: true);
        _main.FileVM.ThumbnailList.QueueThumbnailLoad(item.File, true);
        return card;
    }

    /// <summary>归还卡片。</summary>
    private void ReturnCard(WindowsThumbnailCard card)
    {
        card.Unbind();
        _pool.Push(card);
    }

    /// <summary>触发批量特征提取。</summary>
    private void StartIndexing() => _panel.StartIndexingCommand();

    /// <summary>点选相似项:切主图但保留主列表锚点,不触发相似面板重排。</summary>
    private void SelectItem(ImageFile file)
    {
        var item = _items.FirstOrDefault(candidate => ReferenceEquals(candidate.File, file));
        if (item != null)
        {
            _panel.SelectItemCommand(item);
        }
    }

    /// <summary>分数 → 柱条占比（低于 <c>sim.score.lowerBound</c> 为 0，满分为 1）。</summary>
    private static double SimilarityProgressFraction(double score)
    {
        double lowerBound = DesignTokens.SimScoreLowerBound;
        return (Math.Clamp(score, lowerBound, 1) - lowerBound) / (1 - lowerBound);
    }

    /// <summary>占位文本。</summary>
    private static TextBlock Placeholder(string text) => new()
    {
        Text = text,
        FontSize = DesignTokens.SimEmptyFontSize,
        Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimPlaceholder)),
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

    /// <summary>
    /// 动作区(未提取张数 + "提取全部/补齐全部"按钮,提取中原地换成进度条)。
    /// 空态与有列表两处各用一个实例:空态不重复显示「N 张未提取」(SIM-02),
    /// 列表态停靠区才显示计数。
    /// </summary>
    private sealed class SimilarityActionView : StackPanel
    {
        private readonly TextBlock _caption;
        private readonly Button _button;
        private readonly Border _progressTrack;
        private readonly Border _progressFill;
        private readonly TextBlock _progressText;
        private readonly Grid _progressHost;
        private readonly bool _showUnindexedCount;

        /// <summary>
        /// 创建动作区。
        /// </summary>
        /// <param name="start">开始提取回调</param>
        /// <param name="showUnindexedCount">
        /// 是否显示「N 张未提取」:列表态停靠区显示,空态不重复计数(SIM-02)。
        /// </param>
        public SimilarityActionView(Action start, bool showUnindexedCount)
        {
            _showUnindexedCount = showUnindexedCount;
            Spacing = DesignTokens.SimDockSpacing;
            HorizontalAlignment = HorizontalAlignment.Center;
            _caption = new TextBlock
            {
                FontSize = DesignTokens.SimDockFontSize,
                Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimCaption)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            _button = new Button
            {
                Width = DesignTokens.SimActionWidth,
                Height = DesignTokens.SimActionHeight,
                FontSize = DesignTokens.SimActionFontSize,
                CornerRadius = new CornerRadius(DesignTokens.SimActionCornerRadius),
                BorderThickness = new Thickness(DesignTokens.SimPanelBorderWidth),
                BorderBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimActionBorder)),
                Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimActionBackground)),
                Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimActionForeground)),
                HorizontalAlignment = HorizontalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            WindowsControlStyles.ApplyActionButton(_button);
            _button.Click += (_, _) => start();
            // 这里用两条 Border 自绘进度：底槽 + 按比例填充，避免依赖系统 ProgressBar 模板。
            _progressTrack = new Border
            {
                Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimActionBackground)),
                CornerRadius = new CornerRadius(DesignTokens.SimActionCornerRadius),
                BorderBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimActionBorder)),
                BorderThickness = new Thickness(DesignTokens.SimPanelBorderWidth),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            _progressFill = new Border
            {
                Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimProgress)),
                CornerRadius = new CornerRadius(
                    DesignTokens.SimActionCornerRadius - DesignTokens.SimPanelBorderWidth),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Width = 0,
            };
            _progressText = new TextBlock
            {
                FontSize = DesignTokens.SimProgressFontSize,
                Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorSimActionForeground)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _progressHost = new Grid
            {
                Width = DesignTokens.SimActionWidth,
                Height = DesignTokens.SimActionHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            _progressHost.Children.Add(_progressTrack);
            _progressHost.Children.Add(_progressFill);
            _progressHost.Children.Add(_progressText);

            var buttons = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
            buttons.Children.Add(_button);
            buttons.Children.Add(_progressHost);
            Children.Add(_caption);
            Children.Add(buttons);
        }

        /// <summary>验收专用:按钮当前文案。</summary>
        public string ButtonText => _button.Content as string ?? string.Empty;

        /// <summary>
        /// 按面板状态刷新:按钮文案/显隐、进度条或不定态、未提取张数。
        /// </summary>
        /// <param name="panel">相似聚类面板视图模型</param>
        public void Refresh(SimilarityPanelViewModel panel)
        {
            _caption.Text = Strings.Similarity.CaptionUnextracted(panel.UnindexedCount);
            _caption.Visibility = _showUnindexedCount && panel.HasUnindexed
                ? Visibility.Visible
                : Visibility.Collapsed;
            _button.Content = panel.HasItems ? Strings.Similarity.ActionFillAll : Strings.Similarity.ActionExtractAll;
            _button.Visibility = panel.ShowActionButton ? Visibility.Visible : Visibility.Collapsed;
            _progressHost.Visibility = panel.IsStateIndexing ? Visibility.Visible : Visibility.Collapsed;

            // 总数未知(本轮分组还没统计出来)走不定态:整条填满 + 短文本,不显示 0 / 0。
            if (panel.IsIndexTotalUnknown)
            {
                _progressFill.Width = Math.Max(0,
                    DesignTokens.SimActionWidth - (DesignTokens.SimPanelBorderWidth * 2));
                _progressText.Text = Strings.Similarity.Extracting;
                return;
            }

            double fraction = Math.Clamp(panel.IndexProgress / (double)Math.Max(1, panel.IndexTotal), 0, 1);
            _progressFill.Width = Math.Max(0,
                (DesignTokens.SimActionWidth - (DesignTokens.SimPanelBorderWidth * 2)) * fraction);
            _progressText.Text = Strings.Similarity.Progress(panel.IndexProgress, panel.IndexTotal);
        }
    }

    /// <summary>卡片工厂:虚拟化容器由 ItemsRepeater 负责,这里只做取用/回收与绑定。</summary>
    private sealed class ItemFactory : IElementFactory
    {
        private readonly WindowsSimilarityPanel _owner;

        /// <summary>
        /// 创建工厂。
        /// </summary>
        /// <param name="owner">所属面板</param>
        public ItemFactory(WindowsSimilarityPanel owner) => _owner = owner;

        /// <inheritdoc/>
        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            // 这里是从原生 ItemsRepeater 调进来的 COM 边界:抛出去会变成 stowed exception 直接杀进程,
            // 所以必须自己兜住并给一个占位元素。
            try
            {
                if (args.Data is not SimilarityItem item)
                {
                    return new Border();
                }

                return _owner.RentCard(item);
            }
            catch (Exception ex)
            {
                NativeStartupLog.Fail("similarity card create", ex);
                return new Border();
            }
        }

        /// <inheritdoc/>
        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            try
            {
                if (args.Element is WindowsThumbnailCard card)
                {
                    _owner.ReturnCard(card);
                }
            }
            catch (Exception ex)
            {
                NativeStartupLog.Fail("similarity card recycle", ex);
            }
        }
    }
}
