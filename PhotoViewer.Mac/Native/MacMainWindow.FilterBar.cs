using System.ComponentModel;
using System.Globalization;
using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;

namespace PhotoViewer.Mac.Native;

public sealed partial class MacMainWindow
{
    /// <summary>FILTER-04：筛选入口文字不拦截命中，零内边距单元格确保文字起点与可用宽逐像素对齐令牌。</summary>
    private static NSTextField FilterEntryLabel(double size, NSColor color, NSTextAlignment alignment)
        => new PassThroughLabel
        {
            Cell = new MacFlushTextFieldCell(),
            Editable = false,
            Selectable = false,
            Bordered = false,
            DrawsBackground = false,
            TextColor = color,
            Font = FilterFont(size),
            Alignment = alignment,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            MaximumNumberOfLines = 1,
        };
    /// <summary>创建筛选胶囊里的原生弹出按钮：标题取自单元格 MenuItem，菜单全部是真实选项。</summary>
    private static FilterPopUpButton FilterPopup(NSControlSize size, bool bordered)
    {
        var popup = new FilterPopUpButton(CGRect.Empty)
        {
            Cell = new FilterPopUpCell(),
            ControlSize = size,
            Bordered = bordered,
            BorderShape = NSControlBorderShape.Capsule,
            Font = FilterFont(DesignTokens.DropdownFontSize),
            PullsDown = true,
        };
        var cell = (FilterPopUpCell)popup.Cell;
        // FILTER-07：菜单不含占位首项；无边框胶囊的标题由 MenuItem 单独提供。
        cell.UsesItemFromMenu = false;
        cell.MenuItem = new NSMenuItem(string.Empty);
        return popup;
    }

    /// <summary>三枚独立胶囊的翻转内容层：按钮左右内缩时，命中仍由玻璃层折算到内部弹出按钮。</summary>
    private static FlippedPane FilterPopupHost(NSPopUpButton popup)
    {
        var host = new FlippedPane();
        host.AddSubview(popup);
        return host;
    }

    /// <summary>创建独立玻璃胶囊，并让整枚胶囊（含按钮左右内缩区）都能点到内层弹出按钮。</summary>
    private static FilterGlassView FilterGlass(FlippedPane host)
        => new()
        {
            ContentView = host,
            CornerRadius = (nfloat)(DesignTokens.FilterRowHeight / 2),
            Style = NSGlassEffectViewStyle.Regular,
        };

    /// <summary>鼠标入口与键盘点击共用原生单元格的菜单定位，避免按钮另启默认菜单跟踪。</summary>
    private sealed class FilterPopUpButton(CGRect frame) : NSPopUpButton(frame, false)
    {
        /// <summary>将鼠标按下交给同一弹出菜单路径，菜单负责选择、释放与取消。</summary>
        public override void MouseDown(NSEvent nativeEvent) => Cell.PerformClick(Bounds, this);
    }

    /// <summary>顶栏独立胶囊的玻璃外框：内层按钮左右内缩，空白区仍返回该按钮，保证整枚胶囊可点。</summary>
    private sealed class FilterGlassView : MacGlassEffectView
    {
        /// <summary>先按系统玻璃的内容命中；落空时把胶囊内任意点交给唯一的弹出按钮。</summary>
        public override NSView? HitTest(CGPoint point)
        {
            if (base.HitTest(point) is { } hit) return hit;
            if (Hidden || !Frame.Contains(point) || ContentView is not { Hidden: false } content) return null;
            return content.Subviews.Reverse().OfType<NSPopUpButton>().FirstOrDefault(view => !view.Hidden);
        }
    }

    /// <summary>相似聚类开关使用系统标准按钮的按下保持状态，业务侧只读写开关值。</summary>
    private sealed class FilterToggleButton : NSButton
    {
        /// <summary>点击切换回调，参数为切换后的勾选态；调用方据此回写共享状态。</summary>
        public Action<bool>? Toggled { get; set; }

        public FilterToggleButton(string title, string tooltip)
        {
            Title = title;
            AlternateTitle = title;
            ToolTip = tooltip;
            Font = FilterFont(DesignTokens.FilterToggleFontSize);
            SetButtonType(NSButtonType.PushOnPushOff);
            Bordered = true;
            BezelStyle = NSBezelStyle.Rounded;
            BorderShape = NSControlBorderShape.Capsule;
            Alignment = NSTextAlignment.Center;
            Activated += (_, _) => Toggled?.Invoke(IsOn);
        }

        /// <summary>系统按下保持状态。</summary>
        public bool IsOn
        {
            get => State == NSCellStateValue.On;
            set => State = value ? NSCellStateValue.On : NSCellStateValue.Off;
        }
    }

    /// <summary>筛选胶囊入口沿用原生弹出按钮：以按钮左下角定位菜单，避开选中标记造成的左移。</summary>
    private sealed class FilterPopUpCell : NSPopUpButtonCell
    {
        /// <summary>初始化常规尺寸的原生弹出按钮单元格。</summary>
        public FilterPopUpCell() : base(string.Empty, false) => BezelStyle = NSBezelStyle.Rounded;

        /// <summary>键盘、辅助功能与程序化点击采用同一菜单定位路径。</summary>
        public override void PerformClick(CGRect cellFrame, NSView controlView) => ShowMenu(cellFrame, controlView);

        /// <summary>以胶囊自身宽度为菜单最小宽，在入口下沿外留出原生间隙后弹出。</summary>
        private bool ShowMenu(CGRect cellFrame, NSView controlView)
        {
            var menu = Menu ?? throw new InvalidOperationException("筛选菜单未初始化");
            menu.MinimumWidth = controlView.Superview?.Bounds.Width ?? cellFrame.Width;
            Highlight(true, cellFrame, controlView);
            try
            {
                double anchorY = controlView.IsFlipped ? (double)(cellFrame.Y + cellFrame.Height) + FilterMenuAnchorGap : (double)cellFrame.Y - FilterMenuAnchorGap;
                return menu.PopUpMenu(null, new CGPoint(cellFrame.X, anchorY), controlView);
            }
            finally
            {
                Highlight(false, cellFrame, controlView);
                controlView.NeedsDisplay = true;
            }
        }
    }
    /// <summary>FILTER-04：顶栏星级弹出按钮单行左右布局——条件在左并使用剩余宽度尾部截断，张数在右、箭头之前完整保留。</summary>
    private static void LayoutFilterEntryContent(NSTextField label, NSTextField count, LayoutRect frame, double trailing = DesignTokens.DropdownPaddingLeft)
    {
        double leading = DesignTokens.DropdownPaddingLeft;
        count.SizeToFit();
        double countWidth = FilterTextWidth(count.StringValue, (double)count.Font.PointSize);
        double countHeight = (double)count.Frame.Height;
        double countX = frame.MaxX - trailing - countWidth;
        count.Frame = new CGRect(countX, frame.Y + (frame.Height - countHeight) / 2, countWidth, countHeight);
        label.SizeToFit();
        double labelHeight = (double)label.Frame.Height;
        double labelX = frame.X + leading;
        double labelWidth = FilterTextWidth(label.StringValue, (double)label.Font.PointSize);
        labelWidth = Math.Max(0, Math.Min(labelWidth, countX - labelX));
        label.Frame = new CGRect(labelX, frame.Y + (frame.Height - labelHeight) / 2, labelWidth, labelHeight);
    }

    /// <summary>
    /// FILTER-04/08：单胶囊双行左对齐——条件在上、张数在下，两行间距取
    /// <see cref="DesignTokens.FilterCapsuleLineGap"/> 并整体垂直居中；右侧为原生下拉箭头预留
    /// <see cref="DesignTokens.DropdownChevronRightInset"/> + <see cref="DesignTokens.DropdownChevronSize"/> +
    /// <see cref="DesignTokens.FilterCapsuleChevronGap"/>。条件尾部省略，张数保持完整。
    /// </summary>
    private static void LayoutCapsuleEntryContent(NSTextField label, NSTextField count, LayoutRect frame, bool isFlipped)
    {
        double leading = DesignTokens.DropdownPaddingLeft;
        double trailing = DesignTokens.DropdownChevronRightInset + DesignTokens.DropdownChevronSize + DesignTokens.FilterCapsuleChevronGap;
        double available = Math.Max(0, frame.Width - leading - trailing);
        count.SizeToFit();
        double countHeight = (double)count.Frame.Height;
        label.SizeToFit();
        double labelHeight = (double)label.Frame.Height;
        // isFlipped 时 Y 向下增长，条件在较小 Y；非翻转时 Y 向上增长，条件在较大 Y。
        double start = frame.Y + (frame.Height - labelHeight - DesignTokens.FilterCapsuleLineGap - countHeight) / 2;
        double labelY = isFlipped ? start : start + countHeight + DesignTokens.FilterCapsuleLineGap;
        double countY = isFlipped ? start + labelHeight + DesignTokens.FilterCapsuleLineGap : start;
        double x = frame.X + leading;
        label.Frame = new CGRect(x, labelY, available, labelHeight);
        count.Frame = new CGRect(x, countY, available, countHeight);
    }

    /// <summary>把独立胶囊放进容器：内层按钮左右各留内缩，让原生标题与下拉箭头在筛选行高胶囊里视觉居中。</summary>
    private static void ArrangeFilterGlass(MacGlassEffectView glass, NSPopUpButton popup, LayoutRect frame)
    {
        glass.Frame = new CGRect(frame.X, frame.Y, frame.Width, frame.Height);
        if (glass.ContentView is { } host)
        {
            host.Frame = new CGRect(0, 0, frame.Width, frame.Height);
            popup.Frame = new CGRect((nfloat)FilterPopupInsetX, 0, (nfloat)Math.Max(0, frame.Width - FilterPopupInsetX - FilterPopupRightInset), (nfloat)frame.Height);
        }
    }

    /// <summary>
    /// FILTER-07：以当前筛选字号实测文字宽度，得到自然紧凑的胶囊宽。
    /// 左右分别预留文字内边距与原生下拉箭头区。
    /// </summary>
    internal static double FilterButtonWidth(IEnumerable<string> titles)
        => Math.Max(FilterButtonMinWidth, titles.Select(title => FilterTextWidth(title, DesignTokens.DropdownFontSize)).DefaultIfEmpty(0).Max()
            + FilterButtonTextPadding + FilterButtonArrowSpace);

    /// <summary>FILTER-04：星级胶囊按当前条件与当前张数自然增宽，条件与张数之间留共享计数间距。</summary>
    internal static double RatingFilterWidth(string label, int count)
        => FilterTextWidth(label, DesignTokens.DropdownFontSize) + DesignTokens.FilterCountSpacing
            + FilterTextWidth(Strings.Format.PhotoCount(count), DesignTokens.FilterCountFontSize)
            + FilterButtonTextPadding + FilterButtonArrowSpace;

    /// <summary>用系统字体实测单行文字宽并向上取整，不经过原生控件 SizeToFit 的外框膨胀。</summary>
    internal static double FilterTextWidth(string text, double fontSize)
    {
        var font = FilterFont(fontSize);
        using var value = new NSString(text);
        var attributes = new NSStringAttributes { Font = font };
        return Math.Ceiling((double)value.StringSize(attributes).Width);
    }

    private static readonly Dictionary<double, NSFont> TextFonts = [];

    private static NSFont FilterFont(double size)
    {
        if (TextFonts.TryGetValue(size, out var font)) return font;
        font = NSFont.SystemFontOfSize((nfloat)size) ?? throw new InvalidOperationException("系统字体不可用");
        TextFonts[size] = font;
        return font;
    }

    /// <summary>行布局下相似聚类开关宽度：取文案实测宽加左右留白，并保证最小可点宽度。</summary>
    internal static double SimilarityToggleWidth(string title, double fontSize)
        => Math.Max(SimilarityToggleMinWidth, FilterTextWidth(title, fontSize) + SimilarityToggleTextPadding);

    /// <summary>相似聚类开关最小自然宽。</summary>
    internal const double SimilarityToggleMinWidth = 78;
    /// <summary>相似聚类开关文案左右留白合计。</summary>
    internal const double SimilarityToggleTextPadding = 24;
    /// <summary>筛选文字左内边距。</summary>
    internal const double FilterButtonTextPadding = DesignTokens.DropdownPaddingLeft;
    /// <summary>独立胶囊右侧为原生下拉箭头预留的宽度。</summary>
    internal const double FilterButtonArrowSpace = DesignTokens.DropdownChevronRightInset + DesignTokens.DropdownChevronSize + DesignTokens.FilterCapsuleChevronGap;
    /// <summary>排序/方向胶囊的最小自然宽。</summary>
    internal const double FilterButtonMinWidth = DesignTokens.FilterSegmentMinWidth;
    /// <summary>独立胶囊内弹出按钮相对玻璃左缘的内缩。</summary>
    internal const double FilterPopupInsetX = 6;
    /// <summary>独立胶囊内弹出按钮相对玻璃右缘的内缩。</summary>
    internal const double FilterPopupRightInset = 4;
    /// <summary>筛选菜单与入口之间的垂直间隙（<c>dropdown.anchorGap@macos</c>）。</summary>
    private const double FilterMenuAnchorGap = DesignTokens.DropdownAnchorGapMac;

    /// <summary>按当前筛选文案和布局方向计算行布局、列布局两组共享筛选几何。</summary>
    private (WideFilterFrames Row, WideFilterFrames Column) ComputeWideFilterFrames(double width, double leadingInset, double cardWidth)
    {
        var filterBar = _main.FileVM.FilterBar;
#if PHOTOVIEWER_DINO
        const bool includeSimilarityToggle = true;
        double toggleWidth = SimilarityToggleWidth(_similarityToggle.Title, (double)_similarityToggle.Font.PointSize);
#else
        const bool includeSimilarityToggle = false;
        const double toggleWidth = 0;
#endif
        double ratingWidth = RatingFilterWidth(filterBar.RatingFilterLabel, filterBar.FilteredCount);
        var rowFilter = WideFilterLayout.Compute(true, width, cardWidth, leadingInset, _sortWidth, _orderWidth,
            ratingWidth, ratingWidth, includeSimilarityToggle, toggleWidth);
        var columnFilter = WideFilterLayout.Compute(false, MainScreenLayout.FileBarContentWidth, cardWidth,
            leadingInset, _sortWidth, _orderWidth, ratingWidth, cardWidth, includeSimilarityToggle, toggleWidth);
        return (rowFilter, columnFilter);
    }

    /// <summary>筛选控件与相似开关在筛选组内的右端范围。</summary>
    private static double FilterUnionRight(WideFilterFrames frames)
    {
#if PHOTOVIEWER_DINO
        return frames.Toggle.Width > 0 ? frames.Toggle.MaxX : frames.Control.MaxX;
#else
        return frames.Control.MaxX;
#endif
    }

    /// <summary>把三段独立胶囊或单胶囊、相似聚类开关及其入口文字落到当前文件栏内容区。</summary>
    private void ArrangeFilterBar(bool row, bool fileVisible, LayoutRect content, WideFilterFrames filterFrames, double titlebarHeight)
    {
        _filterFrames = filterFrames;
        _filterCapsule = filterFrames.Mode == FilterControlMode.Capsule;
#if PHOTOVIEWER_DINO
        _filterToggleVisible = fileVisible;
#else
        _filterToggleVisible = false;
#endif
        var controlFrame = Absolute(content, filterFrames.Control);
        bool rowSegmented = row && !_filterCapsule;
        _filterGroup.Hidden = !fileVisible || !rowSegmented;
        _sortGlass.Hidden = _orderGlass.Hidden = _ratingGlass.Hidden = _filterGroup.Hidden;
        _capsuleGlass.Hidden = !fileVisible || !_filterCapsule;
        _capsule.Hidden = _capsuleGlass.Hidden;
        _capsuleGlass.CornerRadius = (nfloat)(row ? DesignTokens.FilterRowHeight / 2 : DesignTokens.ShellGlassButtonSize / 2);
        if (_filterCapsule)
        {
            _capsuleGlass.Frame = controlFrame;
            _capsule.Frame = _capsuleGlass.Bounds;
            _activeFilterTarget = _capsule;
            _capsuleCountLabel.Alignment = row ? NSTextAlignment.Right : NSTextAlignment.Left;
            if (row)
            {
                LayoutFilterEntryContent(_capsuleRatingLabel, _capsuleCountLabel,
                    new LayoutRect(0, 0, filterFrames.Control.Width, filterFrames.Control.Height), FilterButtonArrowSpace);
            }
            else
            {
                LayoutCapsuleEntryContent(_capsuleRatingLabel, _capsuleCountLabel,
                    new LayoutRect(0, 0, filterFrames.Control.Width, filterFrames.Control.Height), _capsule.IsFlipped);
            }
        }
        else
        {
            // 三枚独立胶囊共处一个玻璃容器：容器铺满筛选组与相似开关的联合范围，子胶囊按共享矩形相对排布。
            bool withToggle = _filterToggleVisible && filterFrames.Toggle.Width > 0;
            var group = withToggle
                ? new LayoutRect(filterFrames.Control.X, filterFrames.Control.Y,
                    filterFrames.Toggle.MaxX - filterFrames.Control.X, filterFrames.Control.Height)
                : filterFrames.Control;
            _filterGroup.Frame = Absolute(content, group);
            _filterGroupHost.Frame = _filterGroup.Bounds;
            ArrangeFilterGlass(_sortGlass, _sortPopup, filterFrames.Sort);
            ArrangeFilterGlass(_orderGlass, _orderPopup, filterFrames.Order);
            ArrangeFilterGlass(_ratingGlass, _ratingPopup, filterFrames.Rating);
            LayoutFilterEntryContent(_ratingLabel, _ratingCountLabel,
                new LayoutRect(0, 0, filterFrames.Rating.Width, filterFrames.Rating.Height), FilterButtonArrowSpace);
            _activeFilterTarget = _ratingPopup;
        }
#if PHOTOVIEWER_DINO
        _similarityToggle.Hidden = _similarityGlass.Hidden = !_filterToggleVisible;
        if (_filterToggleVisible)
        {
            _similarityGlass.CornerRadius = (nfloat)(row ? DesignTokens.FilterRowHeight / 2 : DesignTokens.ShellGlassButtonSize / 2);
            if (rowSegmented)
            {
                if (!ReferenceEquals(_similarityGlass.Superview, _filterGroupHost)) _filterGroupHost.AddSubview(_similarityGlass);
                _similarityGlass.Frame = new CGRect(filterFrames.Toggle.X - filterFrames.Control.X, 0,
                    filterFrames.Toggle.Width, filterFrames.Toggle.Height);
            }
            else
            {
                if (!ReferenceEquals(_similarityGlass.Superview, _filePane)) _filePane.AddSubview(_similarityGlass);
                _similarityGlass.Frame = Absolute(content, filterFrames.Toggle);
            }
            _similarityToggle.Frame = _similarityGlass.Bounds;
        }
#endif
        _filterUnion = new LayoutRect(content.X + filterFrames.Control.X, 0,
            FilterUnionRight(filterFrames) - filterFrames.Control.X, titlebarHeight);
    }

    /// <summary>FILTER-04/08：三枚独立胶囊标题、单胶囊条件与张数，以及各自无障碍名称和值。</summary>
    private void SyncFilterEntry()
    {
        var filter = _main.FileVM.FilterBar;
        int sortIndex = filter.SortModes.FindIndex(item => (SortMode)item.Value == filter.SortMode);
        int orderIndex = filter.SortOrders.FindIndex(item => (SortOrder)item.Value == filter.SortOrder);
        string sortTitle = sortIndex >= 0 ? filter.SortModes[sortIndex].DisplayName : string.Empty;
        string orderTitle = orderIndex >= 0 ? filter.SortOrders[orderIndex].DisplayName : string.Empty;
        SetFilterPopupTitle(_sortPopup, sortTitle);
        SetFilterPopupTitle(_orderPopup, orderTitle);
        SetFilterPopupTitle(_ratingPopup, string.Empty);
        _ratingLabel.StringValue = filter.RatingFilterLabel;
        _capsuleRatingLabel.StringValue = filter.RatingFilterLabel;
        string count = Strings.Format.PhotoCount(filter.FilteredCount);
        _ratingCountLabel.StringValue = count;
        _capsuleCountLabel.StringValue = count;
        ((NSView)_sortPopup).AccessibilityLabel = new NSString(Strings.Filter.TitleSort);
        ((NSView)_sortPopup).AccessibilityValue = new NSString(sortTitle);
        ((NSView)_orderPopup).AccessibilityLabel = new NSString(Strings.Filter.TitleOrder);
        ((NSView)_orderPopup).AccessibilityValue = new NSString(orderTitle);
        ((NSView)_ratingPopup).AccessibilityLabel = new NSString(Strings.Filter.TitleRating);
        ((NSView)_ratingPopup).AccessibilityValue = new NSString(
            Strings.Filter.RatingAria(filter.RatingFilterSelectionText, count));
        ((NSView)_capsule).AccessibilityLabel = new NSString(Strings.Filter.TitleFilter);
        ((NSView)_capsule).AccessibilityValue = new NSString(
            Strings.Filter.CapsuleAria(sortTitle, orderTitle, filter.RatingFilterSelectionText, count));
    }

    private void RefreshFilterLocalization()
    {
        var filter = _main.FileVM.FilterBar;
        var menus = BuildFilterMenus();
        _sortMenu = menus.Sort;
        _orderMenu = menus.Order;
        _ratingMenu = menus.Rating;
        _capsuleMenu = menus.Capsule;
        _sortPopup.Menu = _sortMenu;
        _orderPopup.Menu = _orderMenu;
        _ratingPopup.Menu = _ratingMenu;
        _capsule.Menu = _capsuleMenu;
        _sortWidth = FilterButtonWidth(filter.SortModes.Select(item => item.DisplayName));
        _orderWidth = FilterButtonWidth(filter.SortOrders.Select(item => item.DisplayName));
#if PHOTOVIEWER_DINO
        _similarityToggle.Title = Strings.Menu.Similarity;
        _similarityToggle.AlternateTitle = Strings.Menu.Similarity;
        _similarityToggle.ToolTip = Strings.Similarity.ToggleTooltip;
#endif
        SyncFilterEntry();
        UpdateFilterMenuStates();
    }

    /// <summary>弹出按钮的标题来自单元格 MenuItem，菜单本身只保留真实选项。</summary>
    private static void SetFilterPopupTitle(NSPopUpButton popup, string title)
    {
        if (popup.Cell is not FilterPopUpCell { MenuItem: { } item }) return;
        item.Title = title;
        popup.NeedsDisplay = true;
    }

    /// <summary>三段与单胶囊共用的四份菜单：三段各一组，单胶囊把三组合成一个下拉。</summary>
    private sealed record FilterMenus(NSMenu Sort, NSMenu Order, NSMenu Rating, NSMenu Capsule);

    /// <summary>构建筛选菜单：固定顺序、单选或并集多选，图标取共享符号名，勾选只来自真实状态。</summary>
    private FilterMenus BuildFilterMenus()
    {
        var filter = _main.FileVM.FilterBar;
        _filterChecks.Clear();
        _ratingMenuItems.Clear();
        _filterActions.Clear();
        var sort = FilterMenu(Strings.Filter.TitleSort);
        var order = FilterMenu(Strings.Filter.TitleOrder);
        var rating = FilterMenu(Strings.Filter.TitleRating);
        AddSortOptions(sort);
        AddOrderOptions(order);
        AddRatingOptions(rating);

        var capsule = FilterMenu(Strings.Filter.TitleFilter);
        // 单胶囊用 MenuItem 提供空标题；菜单从第一项起就是真实分组，没有占位项和前导分隔线。
        AddSortOptions(capsule);
        capsule.AddItem(NSMenuItem.SeparatorItem);
        AddOrderOptions(capsule);
        capsule.AddItem(NSMenuItem.SeparatorItem);
        AddRatingOptions(capsule);
        return new FilterMenus(sort, order, rating, capsule);

        NSMenu FilterMenu(string title)
            => new(title) { AutoEnablesItems = false, Delegate = _filterDelegate };

        void AddSortOptions(NSMenu menu)
        {
            foreach (var option in filter.SortModes)
            {
                var mode = (SortMode)option.Value;
                AddFilterOption(menu, option.DisplayName, AppleSymbolNames.Filter.ForSortMode(mode),
                    () => filter.SortMode == mode, () => filter.SortMode = mode);
            }
        }

        void AddOrderOptions(NSMenu menu)
        {
            foreach (var option in filter.SortOrders)
            {
                var value = (SortOrder)option.Value;
                AddFilterOption(menu, option.DisplayName, AppleSymbolNames.Filter.ForSortOrder(value),
                    () => filter.SortOrder == value, () => filter.SortOrder = value);
            }
        }

        // FILTER-03：桌面星级菜单由快捷区 + 分隔线 + 多选区组成。
        void AddRatingOptions(NSMenu menu)
        {
            foreach (var option in filter.DesktopRatingQuickFilters)
            {
                var key = option.Key;
                var item = AddFilterOption(menu, option.DisplayName, AppleSymbolNames.Filter.ForRatingFilter(key),
                    () => filter.IsRatingFilterSelected(key), () => filter.ApplyRatingQuickFilter(key));
                _ratingMenuItems.Add((item, key));
            }
            menu.AddItem(NSMenuItem.SeparatorItem);
            foreach (var option in filter.DesktopRatingMultiFilters)
            {
                var key = option.Key;
                var item = AddFilterOption(menu, option.DisplayName, AppleSymbolNames.Filter.ForRatingFilter(key),
                    () => filter.IsRatingFilterSelected(key), () => filter.ToggleRatingFilter(key));
                _ratingMenuItems.Add((item, key));
            }
        }
    }

    /// <summary>加入一个筛选选项：菜单项自身携带 target/action 与语义图标，勾选态由共享状态决定。</summary>
    private NSMenuItem AddFilterOption(NSMenu menu, string title, string symbol, Func<bool> isChecked, Action apply)
    {
        var item = new NSMenuItem(title)
        {
            Target = _filterTarget,
            Action = new ObjCRuntime.Selector("applyFilter:"),
            Image = MacSymbols.Get(symbol),
            Tag = _filterActions.Count,
        };
        menu.AddItem(item);
        _filterChecks.Add((item, isChecked));
        _filterActions[(int)item.Tag] = apply;
        return item;
    }

    /// <summary>菜单展开前同步勾选与星级条件张数；不重建条目，避免菜单跟踪期间换掉正在派发的项。</summary>
    private void UpdateFilterMenuStates()
    {
        // 系统可能把下拉按钮的首项标成隐藏；这里恢复全部真实选项，菜单不含占位项。
        UnhideFilterMenuItems(_sortMenu);
        UnhideFilterMenuItems(_orderMenu);
        UnhideFilterMenuItems(_ratingMenu);
        UnhideFilterMenuItems(_capsuleMenu);
        foreach (var (item, isChecked) in _filterChecks)
            item.State = isChecked() ? NSCellStateValue.On : NSCellStateValue.Off;
        // FILTER-04：星级条件末尾只呈现数字张数；星级未就绪时原生菜单留空，就绪后 0 也照常显示。
        var filter = _main.FileVM.FilterBar;
        foreach (var (item, key) in _ratingMenuItems)
        {
            item.Badge = filter.GetDisplayRatingFilterCount(key) is { } count
                ? new NSMenuItemBadge(count.ToString(CultureInfo.InvariantCulture))
                : null;
        }
    }

    /// <summary>恢复菜单全部真实选项的可见性。</summary>
    private static void UnhideFilterMenuItems(NSMenu menu)
    {
        foreach (var item in menu.Items) item.Hidden = false;
    }

    /// <summary>筛选菜单共用的展开前同步委托。</summary>
    private sealed class FilterMenuDelegate(MacMainWindow owner) : NSMenuDelegate
    {
        public override void MenuWillOpen(NSMenu menu) => owner.UpdateFilterMenuStates();
    }

    /// <summary>应用筛选菜单选项：菜单项动作与鼠标、键盘走同一条 target/action 路径，随后同步入口文案与菜单勾选。</summary>
    private void ApplyFilterSelection(int tag)
    {
        if (_filterActions.TryGetValue(tag, out var action)) action();
        SyncFilterEntry();
        UpdateFilterMenuStates();
        Layout();
    }

    /// <summary>筛选菜单的原生 target：菜单项动作按序号回到主窗口业务回调。</summary>
    private sealed class FilterMenuTarget(MacMainWindow owner) : NSObject
    {
        [Foundation.Export("applyFilter:")]
        public void Apply(NSMenuItem item) => owner.ApplyFilterSelection((int)item.Tag);
    }
    /// <summary>业务排序/筛选状态同步回段标题与菜单勾选，程序化或文件源刷新不会留下旧态；相似聚类开关同时驱动面板显隐与重排。</summary>
    private void OnFilterChanged(object? sender, PropertyChangedEventArgs args) => UiDispatcher.Post(() =>
    {
        if (_disposed) return;
        var filter = _main.FileVM.FilterBar;
        SyncFilterEntry();
        UpdateFilterMenuStates();
#if PHOTOVIEWER_DINO
        _similarityToggle.IsOn = filter.IsSimilarityPanelOpen;
#endif
        if (args.PropertyName is nameof(FilterBarViewModel.IsSimilarityPanelOpen) or nameof(FilterBarViewModel.FilteredCount)
            or nameof(FilterBarViewModel.RatingFilterLabel)) Layout();
    });
#if PHOTOVIEWER_DINO
    /// <summary>项目数与停靠区内容变化时重算行布局面板宽度。</summary>
    private void OnSimilarityPanelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SimilarityPanelViewModel.HasItems) or nameof(SimilarityPanelViewModel.SimilarItems)
            or nameof(SimilarityPanelViewModel.UnindexedCount) or nameof(SimilarityPanelViewModel.ShowActionArea)
            or nameof(SimilarityPanelViewModel.ShowActionAreaError))
            UiDispatcher.Post(Layout);
    }
#endif
}
