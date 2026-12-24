using System.ComponentModel;
using System.Globalization;
using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.ViewModels.Tools;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 原生「星级同步」页（TOOLS-07）：顶部两行作用域/过滤策略栏、中部虚拟化矩阵与底部执行栏。
/// 矩阵按动态来源列拆列，表头选择标准列与目标列；单元格只展示真实状态与 Dry-Run 预览，
/// 所有写入由共享 <see cref="RatingSyncViewModel"/> 在用户点击「同步」后执行。
/// </summary>
internal sealed class MacRatingSyncView : NSView
{
    private const double SideMargin = 12;
    private const double TopBarHeight = 84;
    private const double HeaderHeight = 54;
    private const double BottomBarHeight = 48;
    private const double PhotoColumnWidth = 210;
    private const double SourceColumnWidth = 124;
    private const double MatrixRowHeight = 46;
    private const double SeparatorThickness = 1;
    private const double ScopeRowHeight = 28;
    private const double FilterRowHeight = 26;
    private const double TopBarSeparatorY = TopBarHeight - SeparatorThickness;

    private const string PhotoColumnId = "photo";
    private const string PhotoCellIdentifier = "ratingSyncPhoto";
    private const string SourceCellIdentifier = "ratingSyncSource";

    private static readonly NSColor PrimaryTextColor = NSColor.Label;
    private static readonly NSColor SecondaryTextColor = NSColor.SecondaryLabel;
    private static readonly NSColor ChipFillColor = NSColor.QuaternarySystemFill;
    private static readonly NSColor SeparatorColor = NSColor.Separator;
    private static readonly NSColor AccentColor = NSColor.ControlAccent;
    private static readonly NSColor CreateSidecarColor = NSColor.SystemGreen;
    private static readonly NSColor ConflictColor = NSColor.SystemOrange;
    private static readonly NSColor UnsupportedColor = NSColor.SystemRed;

    private static readonly NSFont BodyFont = NSFont.SystemFontOfSize(12) ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont SmallFont = NSFont.SystemFontOfSize(11) ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont TinyFont = NSFont.SystemFontOfSize(10, NSFontWeight.Semibold) ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont HeaderFont = NSFont.SystemFontOfSize(12, NSFontWeight.Semibold) ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont PhotoNameFont = NSFont.SystemFontOfSize(13) ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont PhotoMetaFont = NSFont.SystemFontOfSize(11) ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont StateFont = NSFont.SystemFontOfSize(12) ?? throw new InvalidOperationException("系统字体不可用");

    private readonly RatingSyncViewModel _vm;
    private readonly NSView _topBar;
    private readonly SeparatorView _topBarSeparator;
    private readonly NSButton _addFolderButton;
    private readonly NSScrollView _scopeScroll;
    private readonly FlippedView _scopeDocument;
    private readonly NSButton _refreshButton;
    private readonly NSSegmentedControl _filterControl;
    private readonly NSPopUpButton _policyControl;
    private readonly NSButton _createSidecarButton;
    private readonly NSScrollView _headerScroll;
    private readonly MatrixHeaderView _header;
    private readonly NSScrollView _scroll;
    private readonly NSTableView _table;
    private readonly MatrixTableSource _source;
    private readonly NSView _bottomBar;
    private readonly SeparatorView _bottomBarSeparator;
    private readonly NSProgressIndicator _progress;
    private readonly NSTextField _progressLabel;
    private readonly NSTextField _summaryLabel;
    private readonly NSTextField _resultLabel;
    private readonly NSButton _executeButton;
    private readonly NSTextField _emptyLabel;
    private readonly NSObject _clipBoundsObserver;

    private readonly List<ScopeChipView> _scopeChips = [];
    private readonly List<NSTableColumn> _tableColumns = [];
    private IReadOnlyList<RatingSyncColumn> _columns = Array.Empty<RatingSyncColumn>();
    private IReadOnlyList<RatingSyncRow> _rows = Array.Empty<RatingSyncRow>();
    private string _scopeSignature = string.Empty;
    private string _columnSignature = string.Empty;
    private bool _syncingControls;
    private bool _pending;
    private bool _progressPending;
    private bool _disposed;

    /// <summary>建立顶部操作栏、表头、虚拟化表格与底部执行栏，并订阅 VM 状态。</summary>
    public MacRatingSyncView(RatingSyncViewModel viewModel)
    {
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        _topBar = new FlippedView();
        AddSubview(_topBar);

        _addFolderButton = new NSButton(CGRect.Empty)
        {
            Title = Strings.Tools.SyncAddFolder,
            BezelStyle = NSBezelStyle.Rounded,
            Bordered = true,
            ControlSize = NSControlSize.Small,
            Font = BodyFont,
        };
        _addFolderButton.Activated += (_, _) => _ = _vm.PickAndAddFolderAsync();
        _topBar.AddSubview(_addFolderButton);

        _scopeDocument = new FlippedView();
        _scopeScroll = new NSScrollView
        {
            DocumentView = _scopeDocument,
            HasHorizontalScroller = true,
            HasVerticalScroller = false,
            AutohidesScrollers = true,
            ScrollerStyle = NSScrollerStyle.Overlay,
            DrawsBackground = false,
            BorderType = NSBorderType.NoBorder,
        };
        _topBar.AddSubview(_scopeScroll);

        _refreshButton = new NSButton(CGRect.Empty)
        {
            Image = MacSymbols.Get("arrow.clockwise"),
            ImagePosition = NSCellImagePosition.ImageOnly,
            Bordered = false,
            BezelStyle = NSBezelStyle.Rounded,
            ControlSize = NSControlSize.Small,
            ToolTip = Strings.Tools.SyncRefresh,
        };
        _refreshButton.SymbolConfiguration = NSImageSymbolConfiguration.Create(13, (double)NSFontWeight.Regular);
        _refreshButton.Activated += (_, _) => _ = _vm.RefreshAsync();
        _topBar.AddSubview(_refreshButton);

        _filterControl = NSSegmentedControl.FromLabels(
            [Strings.Filter.RatingAll, Strings.Tools.SyncFilterDifferences, Strings.Tools.SyncFilterConflicts, Strings.Tools.SyncFilterIssues],
            NSSegmentSwitchTracking.SelectOne,
            OnFilterChanged);
        _filterControl.ControlSize = NSControlSize.Small;
        _filterControl.Font = BodyFont;
        _filterControl.SegmentStyle = NSSegmentStyle.Rounded;
        _topBar.AddSubview(_filterControl);

        _policyControl = new NSPopUpButton(CGRect.Empty, false)
        {
            ControlSize = NSControlSize.Small,
            Font = BodyFont,
        };
        _policyControl.AddItems([Strings.Tools.SyncPolicyFillMissing, Strings.Tools.SyncPolicyOverwrite, Strings.Tools.SyncPolicyKeepHigher]);
        _policyControl.Activated += (_, _) =>
        {
            if (_syncingControls) return;
            _vm.ConflictPolicy = (RatingSyncConflictPolicy)(int)_policyControl.IndexOfSelectedItem;
        };
        _topBar.AddSubview(_policyControl);

        _createSidecarButton = new NSButton(CGRect.Empty)
        {
            Title = Strings.Tools.SyncCreateSidecar,
            Bordered = false,
            ControlSize = NSControlSize.Small,
            Font = BodyFont,
            ToolTip = Strings.Tools.SyncCreateSidecar,
        };
        _createSidecarButton.SetButtonType(NSButtonType.Switch);
        _createSidecarButton.Activated += (_, _) =>
        {
            if (_syncingControls) return;
            _vm.AllowCreateSidecar = _createSidecarButton.State == NSCellStateValue.On;
        };
        _topBar.AddSubview(_createSidecarButton);

        _topBarSeparator = new SeparatorView();
        AddSubview(_topBarSeparator);

        _header = new MatrixHeaderView(_vm);
        _headerScroll = new NSScrollView
        {
            DocumentView = _header,
            HasHorizontalScroller = false,
            HasVerticalScroller = false,
            DrawsBackground = false,
            BorderType = NSBorderType.NoBorder,
        };
        AddSubview(_headerScroll);

        _table = new RatingSyncTableView(CGRect.Empty)
        {
            HeaderView = null,
            UsesAutomaticRowHeights = false,
            SelectionHighlightStyle = NSTableViewSelectionHighlightStyle.None,
            Style = NSTableViewStyle.Plain,
            RowSizeStyle = NSTableViewRowSizeStyle.Custom,
            RowHeight = (nfloat)MatrixRowHeight,
            IntercellSpacing = new CGSize(0, 0),
            BackgroundColor = NSColor.Clear,
            GridColor = SeparatorColor,
            GridStyleMask = NSTableViewGridStyle.SolidHorizontalLine,
            UsesAlternatingRowBackgroundColors = false,
            AllowsMultipleSelection = false,
            AllowsEmptySelection = true,
            AllowsColumnReordering = false,
            AllowsColumnResizing = false,
            ColumnAutoresizingStyle = NSTableViewColumnAutoresizingStyle.None,
            FocusRingType = NSFocusRingType.None,
        };
        _source = new MatrixTableSource(this);
        _table.Source = _source;
        _scroll = new NSScrollView
        {
            DocumentView = _table,
            HasVerticalScroller = true,
            HasHorizontalScroller = true,
            AutohidesScrollers = true,
            ScrollerStyle = NSScrollerStyle.Overlay,
            DrawsBackground = false,
            BorderType = NSBorderType.NoBorder,
        };
        AddSubview(_scroll);
        _clipBoundsObserver = NSNotificationCenter.DefaultCenter.AddObserver(
            NSView.BoundsChangedNotification, OnClipBoundsChanged, _scroll.ContentView);

        _bottomBar = new FlippedView();
        AddSubview(_bottomBar);

        _bottomBarSeparator = new SeparatorView();
        AddSubview(_bottomBarSeparator);

        _progress = new NSProgressIndicator(CGRect.Empty)
        {
            Style = NSProgressIndicatorStyle.Bar,
            Indeterminate = false,
            MinValue = 0,
            MaxValue = 1,
            ControlSize = NSControlSize.Small,
            Hidden = true,
        };
        _bottomBar.AddSubview(_progress);

        _progressLabel = SingleLineLabel(string.Empty, SmallFont, SecondaryTextColor);
        _progressLabel.Hidden = true;
        _bottomBar.AddSubview(_progressLabel);

        _summaryLabel = SingleLineLabel(string.Empty, BodyFont, SecondaryTextColor);
        _bottomBar.AddSubview(_summaryLabel);

        _resultLabel = SingleLineLabel(string.Empty, SmallFont, SecondaryTextColor);
        _bottomBar.AddSubview(_resultLabel);

        _executeButton = new NSButton(CGRect.Empty)
        {
            Title = Strings.Tools.SyncAction,
            BezelStyle = NSBezelStyle.Rounded,
            Bordered = true,
            ControlSize = NSControlSize.Regular,
            Font = BodyFont,
            KeyEquivalent = "\r",
        };
        _executeButton.SetButtonType(NSButtonType.MomentaryPushIn);
        _executeButton.Activated += (_, _) =>
        {
            if (_vm.IsExecuting) _vm.Cancel();
            else _ = _vm.ExecuteAsync();
        };
        _bottomBar.AddSubview(_executeButton);

        _emptyLabel = SingleLineLabel(string.Empty, BodyFont, SecondaryTextColor);
        _emptyLabel.Alignment = NSTextAlignment.Center;
        _emptyLabel.Hidden = true;
        AddSubview(_emptyLabel);

        _vm.StateChanged += OnStateChanged;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        Refresh();
    }

    public override bool IsFlipped => true;

    /// <summary>虚拟化矩阵表；验收据此断言行数与动态列。</summary>
    internal NSTableView MatrixTable => _table;

    /// <summary>主执行按钮；执行中变为取消按钮。</summary>
    internal NSButton ExecuteButton => _executeButton;

    /// <summary>过滤切换控件。</summary>
    internal NSSegmentedControl FilterControl => _filterControl;

    /// <summary>冲突策略弹出控件。</summary>
    internal NSPopUpButton ConflictPolicyControl => _policyControl;

    /// <summary>无 XMP 时新建 sidecar 复选框。</summary>
    internal NSButton CreateSidecarButton => _createSidecarButton;

    /// <summary>矩阵横向滚动容器，供表头同步验收读取。</summary>
    internal NSScrollView MatrixScroll => _scroll;

    /// <summary>固定表头滚动容器，供横向偏移同步验收读取。</summary>
    internal NSScrollView HeaderScroll => _headerScroll;

    /// <summary>按共享页面状态刷新全部原生控件；进入页面或状态变化时调用。</summary>
    internal void Sync() => Refresh();

    /// <summary>把 VM 的单次状态变化合并到下一个主线程刷新。</summary>
    private void OnStateChanged()
    {
        if (_disposed || _pending) return;
        _pending = true;
        UiDispatcher.Post(() =>
        {
            _pending = false;
            if (_disposed) return;
            Refresh();
        });
    }

    /// <summary>扫描/执行进度只更新底部进度条与文字，不重载矩阵。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed || _progressPending) return;
        if (args.PropertyName is not (nameof(RatingSyncViewModel.ProgressFraction) or nameof(RatingSyncViewModel.ProgressText)))
            return;
        _progressPending = true;
        UiDispatcher.Post(() =>
        {
            _progressPending = false;
            if (_disposed) return;
            SyncBottomBar();
            NeedsLayout = true;
        });
    }

    /// <summary>裁剪区横向滚动时同步表头偏移并保持表格内容宽度覆盖视口。</summary>
    private void OnClipBoundsChanged(NSNotification notification)
    {
        if (_disposed) return;
        SyncHeaderOffset();
        UpdateContentWidth();
    }

    /// <summary>过滤切换只改共享 VM，计划重算后由状态刷新回填控件。</summary>
    private void OnFilterChanged()
    {
        if (_syncingControls) return;
        _vm.RowFilter = (RatingSyncRowFilter)(int)_filterControl.SelectedSegment;
    }

    /// <summary>顶部作用域、过滤与策略控件按 VM 就地回填，避免重建控件丢失焦点。</summary>
    private void SyncTopBar()
    {
        _syncingControls = true;
        try
        {
            _filterControl.SelectedSegment = (int)_vm.RowFilter;
            _policyControl.SelectItem(PolicyTitle(_vm.ConflictPolicy));
            _createSidecarButton.State = _vm.AllowCreateSidecar
                ? NSCellStateValue.On
                : NSCellStateValue.Off;
        }
        finally
        {
            _syncingControls = false;
        }

        string signature = string.Join(
            "\u001f",
            _vm.Scopes.Select(scope => scope.Id + "\u001e" + scope.DisambiguatedName + "\u001e" + scope.CanRemove));
        if (!string.Equals(signature, _scopeSignature, StringComparison.Ordinal))
        {
            _scopeSignature = signature;
            RebuildScopeChips();
        }
    }

    /// <summary>按当前作用域重建胶囊；目录数量或名称变化时才发生。</summary>
    private void RebuildScopeChips()
    {
        foreach (var chip in _scopeChips)
        {
            chip.RemoveFromSuperview();
            chip.Dispose();
        }
        _scopeChips.Clear();

        foreach (var scope in _vm.Scopes)
        {
            var chip = new ScopeChipView(scope, () => _ = _vm.RemoveFolderAsync(scope.Id));
            _scopeChips.Add(chip);
            _scopeDocument.AddSubview(chip);
        }
        LayoutScopeChips();
    }

    /// <summary>胶囊从左到右排列；超出可用宽度时由外部滚动容器横向滚动。</summary>
    private void LayoutScopeChips()
    {
        double x = 0;
        foreach (var chip in _scopeChips)
        {
            chip.Frame = new CGRect(x, 1, chip.PreferredWidth, 24);
            x += chip.PreferredWidth + 6;
        }
        double width = Math.Max(x, (double)_scopeScroll.ContentView.Bounds.Width);
        _scopeDocument.Frame = new CGRect(0, 0, width, ScopeRowHeight);
    }

    /// <summary>矩阵表头与表格列只在可见列 ID 序列变化时重建；其余状态只重载数据。</summary>
    private void SyncMatrix()
    {
        var columns = _vm.VisibleColumns;
        _columns = columns;
        string signature = string.Join("\u001f", columns.Select(column => column.Id));
        if (!string.Equals(signature, _columnSignature, StringComparison.Ordinal))
        {
            _columnSignature = signature;
            RebuildTableColumns();
        }

        _header.Sync(columns, _vm.StandardColumnId, _vm.TargetColumnIds, GetColumnRects());

        _rows = _vm.FilteredRows;
        _table.ReloadData();
        UpdateContentWidth();
        _header.UpdateColumnRects(GetColumnRects());
        SyncHeaderOffset();
    }

    /// <summary>直接读取 NSTableView 实际列矩形，消除系统 Plain 表格列间距导致的表头偏移。</summary>
    private CGRect[] GetColumnRects()
    {
        int count = (int)_table.ColumnCount;
        var rects = new CGRect[count];
        for (int index = 0; index < count; index++) rects[index] = _table.RectForColumn(index);
        return rects;
    }

    /// <summary>重建照片列与动态来源列；列宽固定，横向滚动由外层容器承担。</summary>
    private void RebuildTableColumns()
    {
        foreach (var column in _tableColumns) _table.RemoveColumn(column);
        _tableColumns.Clear();

        var photoColumn = new NSTableColumn(PhotoColumnId)
        {
            Width = (nfloat)PhotoColumnWidth,
            MinWidth = (nfloat)PhotoColumnWidth,
            MaxWidth = (nfloat)PhotoColumnWidth,
            ResizingMask = NSTableColumnResizing.None,
        };
        _table.AddColumn(photoColumn);
        _tableColumns.Add(photoColumn);

        foreach (var column in _columns)
        {
            var tableColumn = new NSTableColumn(column.Id)
            {
                Width = (nfloat)SourceColumnWidth,
                MinWidth = (nfloat)SourceColumnWidth,
                MaxWidth = (nfloat)SourceColumnWidth,
                ResizingMask = NSTableColumnResizing.None,
            };
            _table.AddColumn(tableColumn);
            _tableColumns.Add(tableColumn);
        }
    }

    /// <summary>内容宽度至少覆盖视口，动态列增加时仍可横向滚动。</summary>
    private void UpdateContentWidth()
    {
        double viewport = Math.Max(1, (double)_scroll.ContentView.Bounds.Width);
        double content = _table.ColumnCount > 0
            ? (double)_table.RectForColumn(_table.ColumnCount - 1).GetMaxX()
            : PhotoColumnWidth + _columns.Count * SourceColumnWidth;
        double width = Math.Max(viewport, content);
        double tableHeight = Math.Max(1, _rows.Count * MatrixRowHeight);
        var tableFrame = _table.Frame;
        if (Math.Abs((double)tableFrame.Width - width) > 0.5 || Math.Abs((double)tableFrame.Height - tableHeight) > 0.5)
            _table.SetFrameSize(new CGSize(width, tableHeight));
        if (Math.Abs((double)_header.Frame.Width - width) > 0.5)
            _header.SetFrameSize(new CGSize(width, HeaderHeight));
        else if (Math.Abs((double)_header.Frame.Height - HeaderHeight) > 0.5)
            _header.SetFrameSize(new CGSize(width, HeaderHeight));
    }

    /// <summary>把表格裁剪区的横向偏移同步到固定表头。</summary>
    private void SyncHeaderOffset()
    {
        var origin = _scroll.ContentView.Bounds.Location;
        var headerClip = _headerScroll.ContentView;
        if (Math.Abs((double)headerClip.Bounds.X - (double)origin.X) < 0.5) return;
        headerClip.ScrollToPoint(new CGPoint(origin.X, 0));
        _headerScroll.ReflectScrolledClipView(headerClip);
    }

    /// <summary>按共享状态刷新矩阵、底部摘要与按钮可用态。</summary>
    private void Refresh()
    {
        if (_disposed) return;
        SyncTopBar();
        SyncMatrix();
        SyncBottomBar();

        bool showEmpty = _rows.Count == 0 && !_vm.IsScanning && !_vm.IsExecuting;
        if (showEmpty)
        {
            bool hasFolder = _vm.Scopes.Any(scope => scope.Kind == RatingSyncScopeKind.Folder);
            _emptyLabel.StringValue = hasFolder ? Strings.Tools.SyncEmptyNoMatches : Strings.Tools.SyncEmptyNoFolder;
        }
        _emptyLabel.Hidden = !showEmpty;

        NeedsLayout = true;
    }

    /// <summary>底部执行栏：空闲显示摘要与最近结果，扫描/执行时显示进度。</summary>
    private void SyncBottomBar()
    {
        bool busy = _vm.IsBusy;
        _progress.Hidden = !busy;
        _progressLabel.Hidden = !busy;
        _summaryLabel.Hidden = busy;
        _resultLabel.Hidden = busy;

        if (busy)
        {
            _progress.DoubleValue = _vm.ProgressFraction;
            _progressLabel.StringValue = string.IsNullOrWhiteSpace(_vm.ProgressText)
                ? _vm.IsExecuting ? Strings.Tools.SyncExecuting : Strings.Tools.SyncScanning
                : _vm.ProgressText;
        }
        else
        {
            _summaryLabel.StringValue = _vm.SummaryText;
            string? result = _vm.ErrorMessage ?? _vm.LastResultText;
            _resultLabel.StringValue = result ?? string.Empty;
            _resultLabel.TextColor = _vm.ErrorMessage != null ? UnsupportedColor : SecondaryTextColor;
        }

        _executeButton.Title = _vm.IsExecuting ? Strings.Dialog.Cancel : Strings.Tools.SyncAction;
        _executeButton.Enabled = _vm.IsExecuting || _vm.CanExecute;
        NeedsLayout = true;
    }

    /// <summary>页面布局：顶部两行操作栏、固定表头、矩阵滚动区与底部执行栏。</summary>
    public override void Layout()
    {
        base.Layout();
        double width = Math.Max(1, (double)Bounds.Width);
        double height = Math.Max(1, (double)Bounds.Height);

        _topBar.Frame = new CGRect(0, 0, width, TopBarHeight);
        _topBarSeparator.Frame = new CGRect(0, TopBarSeparatorY, width, SeparatorThickness);

        _headerScroll.Frame = new CGRect(0, TopBarHeight, width, HeaderHeight);

        double bottomY = height - BottomBarHeight;
        _scroll.Frame = new CGRect(0, TopBarHeight + HeaderHeight, width, Math.Max(0, bottomY - TopBarHeight - HeaderHeight));
        _bottomBarSeparator.Frame = new CGRect(0, bottomY, width, SeparatorThickness);
        _bottomBar.Frame = new CGRect(0, bottomY + SeparatorThickness, width, BottomBarHeight - SeparatorThickness);

        _emptyLabel.Frame = new CGRect(0, _scroll.Frame.Y + Math.Max(0, (_scroll.Frame.Height - 20) / 2), width, 20);

        LayoutTopBar(width);
        LayoutBottomBar(width);
        UpdateContentWidth();
        _header.UpdateColumnRects(GetColumnRects());
        SyncHeaderOffset();
    }

    /// <summary>顶部两行：目录作用域一行，过滤与策略一行。</summary>
    private void LayoutTopBar(double width)
    {
        double available = Math.Max(1, width - SideMargin * 2);
        double addWidth = 96;
        double refreshWidth = 26;
        double rowY = 12;
        _addFolderButton.Frame = new CGRect(SideMargin, rowY, addWidth, ScopeRowHeight);
        _refreshButton.Frame = new CGRect(width - SideMargin - refreshWidth, rowY + 1, refreshWidth, 26);
        double scopeX = SideMargin + addWidth + 8;
        double scopeWidth = Math.Max(1, width - SideMargin - refreshWidth - 8 - scopeX);
        _scopeScroll.Frame = new CGRect(scopeX, rowY, scopeWidth, ScopeRowHeight);
        LayoutScopeChips();

        double filterY = rowY + ScopeRowHeight + 6;
        double filterWidth = Math.Clamp(available * 0.44, 168, 248);
        _filterControl.Frame = new CGRect(SideMargin, filterY, filterWidth, FilterRowHeight);
        double policyX = SideMargin + filterWidth + 8;
        double policyWidth = Math.Clamp(available * 0.2, 86, 120);
        _policyControl.Frame = new CGRect(policyX, filterY, policyWidth, FilterRowHeight);
        double sidecarX = policyX + policyWidth + 10;
        double sidecarWidth = Math.Max(1, width - SideMargin - sidecarX);
        _createSidecarButton.Frame = new CGRect(sidecarX, filterY + 2, sidecarWidth, FilterRowHeight - 4);
    }

    /// <summary>底部执行栏：左侧进度或摘要，右侧主按钮。</summary>
    private void LayoutBottomBar(double width)
    {
        double buttonWidth = 92;
        double buttonX = width - SideMargin - buttonWidth;
        _executeButton.Frame = new CGRect(buttonX, 10, buttonWidth, 28);
        double contentX = SideMargin;
        double contentWidth = Math.Max(1, buttonX - 10 - contentX);

        if (_vm.IsBusy)
        {
            double progressWidth = Math.Min(120, contentWidth * 0.35);
            _progress.Frame = new CGRect(contentX, 19, progressWidth, 10);
            double labelX = contentX + progressWidth + 8;
            _progressLabel.Frame = new CGRect(labelX, 14, Math.Max(1, contentWidth - progressWidth - 8), 20);
            return;
        }

        bool hasResult = !string.IsNullOrEmpty(_resultLabel.StringValue);
        if (!hasResult)
        {
            _summaryLabel.Frame = new CGRect(contentX, 14, contentWidth, 20);
            _resultLabel.Frame = CGRect.Empty;
            return;
        }

        double resultWidth = Math.Min(contentWidth * 0.44, TextWidth(_resultLabel.StringValue, SmallFont) + 12);
        double summaryWidth = Math.Max(1, contentWidth - resultWidth - 10);
        _summaryLabel.Frame = new CGRect(contentX, 14, summaryWidth, 20);
        _resultLabel.Frame = new CGRect(contentX + summaryWidth + 10, 15, resultWidth, 18);
    }

    /// <summary>表格：网格线只画在实际行范围内，行尾以下保持背景干净。</summary>
    private sealed class RatingSyncTableView(CGRect frame) : NSTableView(frame)
    {
        public override void DrawGrid(CGRect clipRect)
        {
            double rowsHeight = Math.Min((double)Bounds.Height, RowCount * (double)RowHeight);
            double bottom = Math.Min((double)clipRect.GetMaxY(), rowsHeight);
            if (bottom <= clipRect.Y) return;
            base.DrawGrid(new CGRect(clipRect.X, clipRect.Y, clipRect.Width, bottom - clipRect.Y));
        }
    }

    /// <summary>列数或列宽变化时的表格数据源/代理。</summary>
    private sealed class MatrixTableSource(MacRatingSyncView owner) : NSTableViewSource
    {
        public override nint GetRowCount(NSTableView tableView) => owner._rows.Count;

        public override nfloat GetRowHeight(NSTableView tableView, nint row) => (nfloat)MatrixRowHeight;

        public override NSView GetViewForItem(NSTableView tableView, NSTableColumn? column, nint row)
        {
            int index = (int)row;
            if (index < 0 || index >= owner._rows.Count) return new NSView();
            var item = owner._rows[index];

            if (column?.Identifier == PhotoColumnId)
            {
                var photo = tableView.MakeView(PhotoCellIdentifier, tableView) as PhotoCellView;
                if (photo == null) photo = new PhotoCellView { Identifier = PhotoCellIdentifier };
                photo.Configure(item);
                return photo;
            }

            var source = tableView.MakeView(SourceCellIdentifier, tableView) as SourceCellView;
            if (source == null) source = new SourceCellView { Identifier = SourceCellIdentifier };
            var cellColumn = owner._columns.FirstOrDefault(candidate => candidate.Id == column?.Identifier);
            var plan = cellColumn == null ? null : owner._vm.Plan?.GetCellPlan(item.RowId, cellColumn.Id);
            var cell = cellColumn == null || !item.Cells.TryGetValue(cellColumn.Id, out var value) ? null : value;
            source.Configure(cell, plan);
            return source;
        }
    }

    /// <summary>矩阵表头：首列「照片」+ 动态来源列标题与标准/目标控件。</summary>
    internal sealed class MatrixHeaderView(RatingSyncViewModel vm) : NSView
    {
        private readonly NSTextField _photoLabel = SingleLineLabel(Strings.Tools.SyncPhoto, HeaderFont, SecondaryTextColor);
        private readonly List<SourceHeaderCell> _cells = [];
        private CGRect[] _columnRects = [];
        private string _signature = string.Empty;

        public override bool IsFlipped => true;

        /// <summary>按可见列重建或就地回填表头控件，并与 NSTableView 实际列矩形对齐。</summary>
        public void Sync(IReadOnlyList<RatingSyncColumn> columns, string? standardId, IReadOnlySet<string> targetIds, CGRect[] columnRects)
        {
            _columnRects = columnRects;
            string signature = string.Join("\u001f", columns.Select(column => column.Id));
            if (!string.Equals(signature, _signature, StringComparison.Ordinal))
            {
                _signature = signature;
                foreach (var cell in _cells)
                {
                    cell.RemoveFromSuperview();
                    cell.Dispose();
                }
                _cells.Clear();
                foreach (var column in columns)
                {
                    var cell = new SourceHeaderCell(vm, column);
                    _cells.Add(cell);
                    AddSubview(cell);
                }
                if (_photoLabel.Superview == null) AddSubview(_photoLabel);
                NeedsDisplay = true;
            }

            for (int index = 0; index < _cells.Count && index < columns.Count; index++)
                _cells[index].Configure(columns[index], columns[index].Id == standardId, targetIds.Contains(columns[index].Id));
            NeedsLayout = true;
            NeedsDisplay = true;
        }

        public void UpdateColumnRects(CGRect[] columnRects)
        {
            _columnRects = columnRects;
            NeedsLayout = true;
            NeedsDisplay = true;
        }

        public override void Layout()
        {
            base.Layout();
            double photoX = _columnRects.Length > 0 ? (double)_columnRects[0].X : 0;
            double photoW = _columnRects.Length > 0 ? (double)_columnRects[0].Width : PhotoColumnWidth;
            _photoLabel.Frame = new CGRect(photoX + SideMargin, (HeaderHeight - 18) / 2, Math.Max(1, photoW - SideMargin), 18);
            for (int index = 0; index < _cells.Count; index++)
            {
                int colIndex = index + 1;
                double x = colIndex < _columnRects.Length ? (double)_columnRects[colIndex].X : PhotoColumnWidth + index * SourceColumnWidth;
                double w = colIndex < _columnRects.Length ? (double)_columnRects[colIndex].Width : SourceColumnWidth;
                _cells[index].Frame = new CGRect(x, 0, w, HeaderHeight);
            }
        }

        public override void DrawRect(CGRect dirtyRect)
        {
            base.DrawRect(dirtyRect);
            SeparatorColor.SetFill();
            using (var bottom = NSBezierPath.FromRect(new CGRect(0, HeaderHeight - SeparatorThickness, Bounds.Width, SeparatorThickness)))
                bottom.Fill();
            for (int index = 0; index < _cells.Count; index++)
            {
                var frame = _cells[index].Frame;
                using var left = NSBezierPath.FromRect(new CGRect(frame.X, 0, SeparatorThickness, HeaderHeight));
                left.Fill();
                if (index == _cells.Count - 1)
                {
                    using var right = NSBezierPath.FromRect(new CGRect(frame.GetMaxX(), 0, SeparatorThickness, HeaderHeight));
                    right.Fill();
                }
            }
        }
    }

    /// <summary>单个来源列表头：标题 + 单选标准 / 复选目标。</summary>
    private sealed class SourceHeaderCell : NSView
    {
        private readonly RatingSyncViewModel _vm;
        private readonly NSTextField _title;
        private readonly NSButton _standard;
        private readonly NSButton _target;
        private readonly RatingSyncColumn _column;

        public SourceHeaderCell(RatingSyncViewModel vm, RatingSyncColumn column)
        {
            _vm = vm;
            _column = column;

            _title = SingleLineLabel(column.HeaderTitle, HeaderFont, PrimaryTextColor);
            _title.Alignment = NSTextAlignment.Center;
            _title.ToolTip = column.HeaderTitle;
            AddSubview(_title);

            _standard = new NSButton(CGRect.Empty)
            {
                Title = Strings.Tools.SyncStandard,
                Bordered = false,
                ControlSize = NSControlSize.Small,
                Font = SmallFont,
                Alignment = NSTextAlignment.Center,
            };
            _standard.SetButtonType(NSButtonType.Radio);
            _standard.Activated += (_, _) => _vm.SelectStandardColumn(_column.Id);
            AddSubview(_standard);

            _target = new NSButton(CGRect.Empty)
            {
                Title = Strings.Tools.SyncTarget,
                Bordered = false,
                ControlSize = NSControlSize.Small,
                Font = SmallFont,
            };
            _target.SetButtonType(NSButtonType.Switch);
            _target.Activated += (_, _) =>
                _vm.SetTargetColumn(_column.Id, _target.State == NSCellStateValue.On);
            AddSubview(_target);
        }

        public override bool IsFlipped => true;

        /// <summary>回填标题、单选与复选状态；标准列与只读列禁用目标复选。</summary>
        public void Configure(RatingSyncColumn column, bool isStandard, bool isTarget)
        {
            _title.StringValue = column.HeaderTitle;
            _title.ToolTip = column.HeaderTitle;
            _standard.State = isStandard ? NSCellStateValue.On : NSCellStateValue.Off;
            _target.State = isTarget ? NSCellStateValue.On : NSCellStateValue.Off;
            _target.Enabled = column.IsWritable && !isStandard;
            NeedsLayout = true;
        }

        public override void Layout()
        {
            base.Layout();
            double w = Math.Max(1, (double)Bounds.Width);
            _title.Frame = new CGRect(6, 7, Math.Max(1, w - 12), 17);
            double controlsWidth = 108;
            double startX = Math.Max(4, (w - controlsWidth) / 2);
            _standard.Frame = new CGRect(startX, 28, 52, 20);
            _target.Frame = new CGRect(startX + 54, 28, 54, 20);
        }
    }

    /// <summary>目录作用域胶囊：显示去重名与可点击移除按钮。</summary>
    private sealed class ScopeChipView : NSView
    {
        private readonly NSTextField _label;
        private readonly double _width;
        private readonly double _labelWidth;

        public ScopeChipView(RatingSyncScope scope, Action remove)
        {
            double textWidth = TextWidth(scope.DisambiguatedName, SmallFont);
            _labelWidth = Math.Ceiling(textWidth) + 4;
            _width = scope.CanRemove ? _labelWidth + 32 : _labelWidth + 18;
            ToolTip = scope.DisambiguatedName;

            _label = SingleLineLabel(scope.DisambiguatedName, SmallFont, PrimaryTextColor);
            _label.Alignment = scope.CanRemove ? NSTextAlignment.Left : NSTextAlignment.Center;
            AddSubview(_label);

            if (scope.CanRemove)
            {
                var button = new NSButton(CGRect.Empty)
                {
                    Title = "×",
                    Bordered = false,
                    ControlSize = NSControlSize.Mini,
                    Font = SmallFont,
                    ContentTintColor = SecondaryTextColor,
                    ToolTip = Strings.Tools.SyncRemove,
                };
                ((NSView)button).AccessibilityLabel = Strings.Tools.SyncRemoveScope(scope.DisambiguatedName);
                button.Activated += (_, _) => remove();
                AddSubview(button);
            }
        }

        public double PreferredWidth => _width;

        public override bool IsFlipped => true;

        public override void DrawRect(CGRect dirtyRect)
        {
            base.DrawRect(dirtyRect);
            using var path = NSBezierPath.FromRoundedRect(Bounds, 8, 8);
            ChipFillColor.SetFill();
            path.Fill();
        }

        public override void Layout()
        {
            base.Layout();
            if (Subviews.Length > 1)
            {
                _label.Frame = new CGRect(9, 4, Math.Max(1, _labelWidth), 16);
                Subviews[1].Frame = new CGRect(_width - 22, 2, 18, 20);
            }
            else
            {
                _label.Frame = new CGRect(0, 4, _width, 16);
            }
        }
    }

    /// <summary>首列单元格：主名、拍摄时间与身份形态标签。</summary>
    private sealed class PhotoCellView : NSTableCellView
    {
        private readonly NSTextField _name;
        private readonly NSTextField _time;
        private readonly BadgeView _badge;

        public PhotoCellView()
        {
            _name = SingleLineLabel(string.Empty, PhotoNameFont, PrimaryTextColor);
            AddSubview(_name);
            _time = SingleLineLabel(string.Empty, PhotoMetaFont, SecondaryTextColor);
            AddSubview(_time);
            _badge = new BadgeView();
            _badge.Hidden = true;
            AddSubview(_badge);
        }

        public override bool IsFlipped => true;

        /// <summary>回填照片名、时间与身份形态。</summary>
        public void Configure(RatingSyncRow row)
        {
            _name.StringValue = row.PrimaryName;
            _name.ToolTip = row.PrimaryName;
            ToolTip = row.PrimaryName;

            string time = row.CaptureWallTime is { } wallTime
                ? wallTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                : string.Empty;
            _time.StringValue = time;
            _time.ToolTip = time;
            _time.Hidden = time.Length == 0;

            _badge.Hidden = false;
            switch (row.MatchKind)
            {
                case RatingSyncRowMatchKind.RenamedMatched:
                    _badge.Configure(Strings.Tools.SyncRenamed, ChipFillColor, SecondaryTextColor);
                    break;
                case RatingSyncRowMatchKind.Ambiguous:
                    _badge.Configure(Strings.Sync.BadgeAmbiguous, ConflictColor.ColorWithAlphaComponent((nfloat)0.18), ConflictColor,
                        MacSymbols.RatingConflict);
                    break;
                case RatingSyncRowMatchKind.Unidentifiable:
                    _badge.Configure(Strings.Tools.SyncNoCaptureTime, ChipFillColor, SecondaryTextColor);
                    break;
                default:
                    _badge.Hidden = true;
                    break;
            }
            NeedsLayout = true;
        }

        public override void Layout()
        {
            base.Layout();
            double width = Math.Max(1, (double)Bounds.Width - SideMargin * 2);
            _name.Frame = new CGRect(SideMargin, 7, width, 17);
            double timeWidth = _time.Hidden ? 0 : Math.Min(width, TextWidth(_time.StringValue, PhotoMetaFont) + 8);
            _time.Frame = new CGRect(SideMargin, 27, Math.Max(1, timeWidth), 14);
            if (!_badge.Hidden)
            {
                double badgeWidth = _badge.PreferredWidth;
                double x = _time.Hidden ? SideMargin : SideMargin + timeWidth + 6;
                _badge.Frame = new CGRect(x, 26, badgeWidth, 16);
            }
        }
    }

    /// <summary>来源列单元格：真实状态文字与 Dry-Run 计划徽标。</summary>
    private sealed class SourceCellView : NSTableCellView
    {
        private readonly NSTextField _state;
        private readonly BadgeView _badge;

        public SourceCellView()
        {
            _state = SingleLineLabel(string.Empty, StateFont, PrimaryTextColor);
            AddSubview(_state);
            _badge = new BadgeView();
            _badge.Hidden = true;
            AddSubview(_badge);
        }

        public override bool IsFlipped => true;

        private bool _badgeReplacesState;

        /// <summary>按真实单元格状态与计划动作回填文字和徽标。</summary>
        public void Configure(RatingSyncCell? cell, RatingSyncPlannedCell? plan)
        {
            _state.StringValue = StateText(cell);
            _state.ToolTip = cell?.DiagnosticDetail;
            _state.Hidden = false;
            _badge.Hidden = true;
            _badgeReplacesState = false;
            NeedsLayout = true;

            if (plan == null) return;
            switch (plan.Action)
            {
                case var action when plan.IsExecutable && action is RatingSyncCellActionKind.CreateSidecar or RatingSyncCellActionKind.CreateSidecarFallback:
                    _badge.Hidden = false;
                    _badgeReplacesState = true;
                    _state.Hidden = true;
                    _badge.Configure(plan.PreviewBadge, CreateSidecarColor, NSColor.White, symbol: null, tooltip: plan.Detail);
                    break;
                case var action when plan.IsExecutable && action is RatingSyncCellActionKind.WriteEmbedded or RatingSyncCellActionKind.WriteSidecar
                    or RatingSyncCellActionKind.UpdateExistingSidecarFallback or RatingSyncCellActionKind.WriteDatabase:
                    _badge.Hidden = false;
                    _badgeReplacesState = true;
                    _state.Hidden = true;
                    _badge.Configure(plan.PreviewBadge, AccentColor, NSColor.White, symbol: null, tooltip: plan.Detail);
                    break;
                case RatingSyncCellActionKind.SkipConflict:
                    _badge.Hidden = false;
                    _badge.Configure(Strings.Sync.BadgeConflict, ConflictColor.ColorWithAlphaComponent((nfloat)0.18), ConflictColor, symbol: null, tooltip: plan.Detail);
                    break;
                case RatingSyncCellActionKind.UnsupportedNoXmpPacket:
                case RatingSyncCellActionKind.UnsupportedFormat:
                case RatingSyncCellActionKind.UnsupportedReadOnly:
                case RatingSyncCellActionKind.UnsupportedUnidentifiable:
                case RatingSyncCellActionKind.UnsupportedCorrupt:
                    _badge.Hidden = false;
                    _badge.Configure(Strings.Sync.BadgeUnsupported, UnsupportedColor.ColorWithAlphaComponent((nfloat)0.16), UnsupportedColor, symbol: null, tooltip: plan.Detail);
                    break;
            }
            NeedsLayout = true;
        }

        public override void Layout()
        {
            base.Layout();
            double width = Math.Max(1, (double)Bounds.Width);
            double badgeWidth = _badge.Hidden ? 0 : Math.Min(width - 12, _badge.PreferredWidth);
            if (_badgeReplacesState && !_badge.Hidden)
            {
                _badge.Frame = new CGRect(Math.Max(6, (width - badgeWidth) / 2), (MatrixRowHeight - 18) / 2, badgeWidth, 18);
                return;
            }

            double stateWidth = Math.Max(1, width - 20 - (badgeWidth > 0 ? badgeWidth + 6 : 0));
            _state.Frame = new CGRect(10, (MatrixRowHeight - 16) / 2, stateWidth, 16);
            if (!_badge.Hidden)
                _badge.Frame = new CGRect(width - 10 - badgeWidth, (MatrixRowHeight - 18) / 2, badgeWidth, 18);
        }

        /// <summary>真实来源状态文字，按 TOOLS-07 的优先级展示。</summary>
        private static string StateText(RatingSyncCell? cell)
        {
            if (cell == null || !cell.Exists) return "—";
            var snapshot = cell.Snapshot;
            return snapshot.State switch
            {
                XmpRatingState.Rated => snapshot.Value is { } value && value > 0
                    ? "★" + value.ToString(CultureInfo.InvariantCulture)
                    : "0",
                XmpRatingState.Rejected => "-1",
                XmpRatingState.Missing => cell.NoEmbeddedXmpPacket ? Strings.Sync.BadgeNoXmp : Strings.Tools.SyncMissingRating,
                _ => Strings.Tools.SyncIssue,
            };
        }
    }

    /// <summary>圆角徽标：可带系统符号，宽度按文字与符号自适应。</summary>
    private sealed class BadgeView : NSView
    {
        private string _text = string.Empty;
        private NSColor _fill = ChipFillColor;
        private NSColor _foreground = SecondaryTextColor;
        private NSImage? _icon;

        public override bool IsFlipped => true;

        public double PreferredWidth
        {
            get
            {
                double iconWidth = _icon == null ? 0 : 14;
                return Math.Ceiling(TextWidth(_text, TinyFont)) + iconWidth + 12;
            }
        }

        /// <summary>更新徽标文本、底色、文字色与可选符号。</summary>
        public void Configure(string text, NSColor fill, NSColor foreground, string? symbol = null, string? tooltip = null)
        {
            _text = text;
            _fill = fill;
            _foreground = foreground;
            _icon = symbol == null ? null : MacSymbols.Get(symbol, foreground);
            ToolTip = tooltip;
            NeedsDisplay = true;
        }

        public override void DrawRect(CGRect dirtyRect)
        {
            base.DrawRect(dirtyRect);
            using (var path = NSBezierPath.FromRoundedRect(Bounds, 5, 5))
            {
                _fill.SetFill();
                path.Fill();
            }

            double x = 5;
            if (_icon != null)
            {
                _icon.Draw(new CGRect(x, (Bounds.Height - 11) / 2, 11, 11));
                x += 14;
            }
            using var text = new NSAttributedString(_text, new NSStringAttributes
            {
                Font = TinyFont,
                ForegroundColor = _foreground,
            });
            double textHeight = Math.Ceiling((double)text.Size.Height);
            text.DrawAtPoint(new CGPoint(x, Math.Max(1, ((double)Bounds.Height - textHeight) / 2)));
        }
    }

    /// <summary>系统分隔线。</summary>
    private sealed class SeparatorView : NSView
    {
        public override void DrawRect(CGRect dirtyRect)
        {
            base.DrawRect(dirtyRect);
            SeparatorColor.SetFill();
            using var path = NSBezierPath.FromRect(Bounds);
            path.Fill();
        }
    }

    /// <summary>翻转坐标的容器，供自上而下布局使用。</summary>
    private class FlippedView : NSView
    {
        public override bool IsFlipped => true;
    }

    /// <summary>单个冲突策略显示名。</summary>
    private static string PolicyTitle(RatingSyncConflictPolicy policy) => policy switch
    {
        RatingSyncConflictPolicy.FillMissingOnly => Strings.Tools.SyncPolicyFillMissing,
        RatingSyncConflictPolicy.OverwriteTarget => Strings.Tools.SyncPolicyOverwrite,
        RatingSyncConflictPolicy.KeepHigherRating => Strings.Tools.SyncPolicyKeepHigher,
        _ => Strings.Tools.SyncPolicyFillMissing,
    };

    /// <summary>创建单行只读标签（尾部截断）。</summary>
    private static NSTextField SingleLineLabel(string text, NSFont font, NSColor color) => new(CGRect.Empty)
    {
        StringValue = text,
        Editable = false,
        Selectable = false,
        Bordered = false,
        DrawsBackground = false,
        Font = font,
        TextColor = color,
        LineBreakMode = NSLineBreakMode.TruncatingTail,
    };

    /// <summary>文本自然宽度。</summary>
    private static double TextWidth(string? text, NSFont font)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        using var attributed = new NSAttributedString(text, new NSStringAttributes { Font = font });
        return Math.Ceiling((double)attributed.Size.Width);
    }

    /// <summary>解除订阅、通知观察者与子视图资源。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _vm.StateChanged -= OnStateChanged;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            NSNotificationCenter.DefaultCenter.RemoveObserver(_clipBoundsObserver);
            _table.Source = null;
            _table.RemoveFromSuperview();
            _table.Dispose();
            _source.Dispose();
            _scroll.Dispose();
            _headerScroll.Dispose();
            _scopeScroll.Dispose();
        }
        base.Dispose(disposing);
    }
}
