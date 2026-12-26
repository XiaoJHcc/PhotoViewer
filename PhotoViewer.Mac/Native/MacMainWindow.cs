using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using System.ComponentModel;
using System.Globalization;

namespace PhotoViewer.Mac.Native;

/// <summary>AppKit 主窗口；复用共享业务 VM，加载与展示通过 PhotoLoadSession/MetalPhotoView 分离。</summary>
public sealed partial class MacMainWindow : IDisposable
{
    private const string PreferenceShowFilm = "PhotoViewer.Native.ShowFilm";
    private const string PreferenceShowControls = "PhotoViewer.Native.ShowControls";
    private const string PreferenceFullscreen = "PhotoViewer.Native.Fullscreen";
    private const string FrameAutosaveName = "PhotoViewer.Native.MainWindow";
    private readonly MainViewModel _main;
    private readonly ModifierWheelAccumulator _modifierWheel = new();
    private readonly RootView _root;
    private readonly MacBarMaterial _filePane;
    private readonly MacBarMaterial _toolBackground;
    private readonly NSView _fileDivider = Pane(MacDesignColors.Argb(DesignTokens.ColorDivider));
    private readonly NSView _controlDivider = Pane(MacDesignColors.Argb(DesignTokens.ColorDivider));
    private readonly NSTextField _hintDetail = Label("", DesignTokens.ImageHintDetailFontSize);
    private bool _showsStartHint;
    private readonly MacControlBar _controlPane;
    private readonly NSScrollView _controlScroll;
    private readonly NSView _photoPane;
    private readonly MacAnalysisPanel _analysisPane;
    private readonly NSView _detailHighlight;
    private readonly DragZone _dragLeft;
    private readonly DragZone _dragRight;
    private readonly TitlebarBackdrop _titlebarMaterial;
    private readonly NSTextField _titleLabel;
    private readonly MacFilmstripScrollView _scroll;
    private readonly FilmstripTopEdgeBlur _filmstripTopEdgeBlur;
    private readonly NSCollectionView _collection;
    private readonly MacFilmstripLayout _filmstripLayout;
    private readonly CollectionSource _source;
    private readonly NSGlassEffectContainerView _filterGroup;
    private readonly FlippedPane _filterGroupHost;
    private readonly FilterGlassView _sortGlass;
    private readonly FilterGlassView _orderGlass;
    private readonly FilterGlassView _ratingGlass;
    private readonly FilterPopUpButton _sortPopup;
    private readonly FilterPopUpButton _orderPopup;
    private readonly FilterPopUpButton _ratingPopup;
    private readonly NSPopUpButton _capsule;
    private readonly NSGlassEffectView _capsuleGlass;
    private NSMenu _sortMenu;
    private NSMenu _orderMenu;
    private NSMenu _ratingMenu;
    private NSMenu _capsuleMenu;
    private readonly NSObject _filterTarget;
    private readonly NSMenuDelegate _filterDelegate;
    private readonly List<(NSMenuItem Item, Func<bool> Checked)> _filterChecks = [];
    private readonly List<(NSMenuItem Item, string Key)> _ratingMenuItems = [];
    private readonly Dictionary<int, Action> _filterActions = [];
    private double _sortWidth;
    private double _orderWidth;
    private readonly NSTextField _ratingLabel;
    private readonly NSTextField _ratingCountLabel;
    private readonly NSTextField _capsuleRatingLabel;
    private readonly NSTextField _capsuleCountLabel;
    private NSView _activeFilterTarget = null!;
#if PHOTOVIEWER_DINO
    private readonly FilterToggleButton _similarityToggle;
    private readonly NSGlassEffectView _similarityGlass;
    private readonly MacSimilarityPanel _similarityPane;
#endif
    private readonly NSTextField _hint;
    private readonly NSTextField _busyPill;
    private readonly MacStatusToast _toast = new();
    private readonly MacFolderUnavailableBar _folderUnavailable = new();
    private readonly MacRatingSourcesPopover _ratingSources;
    private readonly MacShakePopover _shakePopover = new();
    private readonly MacNavigationIndicator _navigation;
    private NSImage? _navigationBitmap;
    private DecodedImage? _navigationSource;
    private int _navigationOrientation = -1;
    private CGSize _navigationSize;
    private readonly List<(NSMenuItem Item, Func<bool> Checked, Func<bool>? Enabled)> _menuChecks = [];
    private readonly List<(NSMenuItem Item, Func<bool> Enabled)> _menuAvailability = [];
    private NSMenu? _actionsMenu;
    private NSMenuDelegate? _menuDelegate;
    private readonly NSObject _scrollObserver;
    private readonly NSObject _liveScrollObserver;
    private readonly NSObject _controlScrollObserver;
    private readonly NSObject _inputMonitor;
    private ImageFile? _observedFile;
    private ImageFile[] _displayedFiles = [];
    /// <summary>上一次上报的首尾可见索引；未变化时跳过上报，避免反复重置滚动预载防抖计时器。</summary>
    private int _lastReportedVisibleFirst = -1;
    private int _lastReportedVisibleLast = -1;
    private string? _lastFullError;
    private bool _layingOut;
    private bool _refreshPending;
    private SettingsChangeImpact _pendingSettingsImpact;
    private bool _disposed;
    private int _scrollRequestVersion;
    private CGPoint _lastFilmstripOrigin;
    private CGPoint _lastControlOrigin;
    private CGSize _lastRootSize;
    private bool _titlebarShown;
    private bool _titlebarTouchRevealed;
    private bool _titlebarPersistent;
    private bool _titlebarBackdrop;
    private bool _titlebarTitleFits;
    private LayoutRect _fitArea;
    private WideFilterFrames _filterFrames;
    private bool _filterCapsule;
    private bool _filterToggleVisible;
    private readonly bool _automatedValidation;
    private MacNativeSettingsPresenter? _settingsPresenter;
    private (double U, double V, double? Width, double? Height)? _activeDetail;
    private readonly NSObject _deactivationObserver;
    private readonly NSObject _accessibilityObserver;
    private string? _controlSignature;
    private bool _controlsBuilt;

    /// <summary>系统窗口，外部打开和验收工具可据此定位原生界面。</summary>
    public NSWindow Window { get; }
    /// <summary>主图 Metal 表面。</summary>
    public MetalPhotoView Photo { get; }
    /// <summary>共享展示加载会话。</summary>
    public PhotoLoadSession Session { get; } = new();
    /// <summary>共享主 VM。</summary>
    public MainViewModel Main => _main;
    /// <summary>真实胶片栏与滚动容器供布局回归读取，不另建模拟列表。</summary>
    internal NSCollectionView Filmstrip => _collection;
    /// <summary>真实胶片栏滚动容器。</summary>
    internal NSScrollView FilmstripScroll => _scroll;
    /// <summary>列布局胶片栏顶部的可变半径模糊层，供可见性、几何与层级验收读取。</summary>
    internal NSView FilmstripTopEdgeBlurView => _filmstripTopEdgeBlur;
    /// <summary>实际分组控制栏供操作与几何回归读取。</summary>
    internal MacControlBar ControlBar => _controlPane;
    /// <summary>原生分析栏供几何与交互回归读取。</summary>
    internal MacAnalysisPanel Analysis => _analysisPane;
    /// <summary>是否处于自动验收会话（验收工具据此避免写用户偏好与弹窗）。</summary>
    internal bool IsAutomatedValidation => _automatedValidation;
    /// <summary>控制栏系统滚动容器供溢出与边缘验收读取。</summary>
    internal NSScrollView ControlScroll => _controlScroll;
    /// <summary>筛选条当前可点控件，供空态命中验收使用。</summary>
    internal NSView FilterBarClickTarget => _activeFilterTarget;
    /// <summary>文件栏与工具区的系统材质宿主，供材质出现条件验收读取。</summary>
    internal NSView FileBarBackground => _filePane;
    /// <summary>共同工具区的连续材质宿主。</summary>
    internal NSView ToolBackground => _toolBackground;
    /// <summary>工具区朝主图的唯一外边界分隔线。</summary>
    internal NSView ToolDivider => _controlDivider;
    /// <summary>当前筛选控件与外框的共享几何结果。</summary>
    internal WideFilterFrames FilterLayout => _filterFrames;
    /// <summary>顶栏三枚独立胶囊的系统玻璃容器，供分组间距与并排验收读取。</summary>
    internal NSGlassEffectContainerView FilterGlassGroup => _filterGroup;
    /// <summary>容器内承载三枚胶囊的翻转内容层。</summary>
    internal NSView FilterGlassGroupContent => _filterGroupHost;
    /// <summary>顶栏排序 / 方向 / 星级三枚独立胶囊与各自原生弹出按钮，供系统菜单验收读取。</summary>
    internal NSGlassEffectView FilterSortGlass => _sortGlass;
    internal NSGlassEffectView FilterOrderGlass => _orderGlass;
    internal NSGlassEffectView FilterRatingGlass => _ratingGlass;
    internal NSPopUpButton FilterSortButton => _sortPopup;
    internal NSPopUpButton FilterOrderButton => _orderPopup;
    internal NSPopUpButton FilterRatingButton => _ratingPopup;
    internal NSGlassEffectView FilterCapsuleGlass => _capsuleGlass;
    internal NSPopUpButton FilterCapsuleButton => _capsule;
    /// <summary>三枚独立胶囊与单胶囊的菜单，供系统菜单验收读取。</summary>
    internal NSMenu SortFilterMenu => _sortMenu;
    internal NSMenu OrderFilterMenu => _orderMenu;
    internal NSMenu RatingFilterMenu => _ratingMenu;
    internal NSMenu CapsuleFilterMenu => _capsuleMenu;
    /// <summary>当前筛选是否回退为单胶囊。</summary>
    internal bool FilterCapsuleMode => _filterCapsule;
    /// <summary>当前帧是否显示 AI 版相似聚类开关（标准版恒为 false）。</summary>
    internal bool FilterToggleVisible => _filterToggleVisible;
    /// <summary>当前入口左侧的星级条件摘要。</summary>
    internal string FilterRatingEntryText => _filterCapsule ? _capsuleRatingLabel.StringValue : _ratingLabel.StringValue;
    /// <summary>当前入口右侧的筛选结果张数。</summary>
    internal string FilteredCountText => _filterCapsule ? _capsuleCountLabel.StringValue : _ratingCountLabel.StringValue;
    /// <summary>当前入口的张数文字视图，供字号、颜色与几何验收。</summary>
    internal NSTextField FilterCountLabel => _filterCapsule ? _capsuleCountLabel : _ratingCountLabel;
    /// <summary>当前入口的条件文字视图，供左右布局验收。</summary>
    internal NSTextField FilterRatingLabel => _filterCapsule ? _capsuleRatingLabel : _ratingLabel;
    /// <summary>筛选控件与相似开关在窗口坐标中的联合范围。</summary>
    internal CGRect FilterUnionFrame => new(_filterUnion.X, 0, _filterUnion.Width, DesignTokens.ShellTitlebarHeight);
    private LayoutRect _filterUnion;
    /// <summary>主图适应区（窗口坐标），供验收核对避让与提示落位。</summary>
    internal CGRect FitArea => new(_fitArea.X, _fitArea.Y, _fitArea.Width, _fitArea.Height);
#if PHOTOVIEWER_DINO
    /// <summary>原生相似聚类面板供几何与交互回归读取。</summary>
    internal MacSimilarityPanel Similarity => _similarityPane;
    /// <summary>筛选条相似聚类 toggle 供原生布局验收读取。</summary>
    internal NSButton SimilarityToggle => _similarityToggle;
    /// <summary>相似聚类 toggle 的原生玻璃外框，供几何验收读取。</summary>
    internal NSGlassEffectView SimilarityToggleGlass => _similarityGlass;
    /// <summary>相似聚类 toggle 的勾选态（按钮自持，验收读取）。</summary>
    internal bool SimilarityToggleIsOn => _similarityToggle.IsOn;
#endif
    /// <summary>增强"计算中"药丸，供验收核对延迟门槛后的可见性。</summary>
    internal NSTextField EnhanceBusyPill => _busyPill;
    /// <summary>主图区底部提示条，供验收核对非模态反馈。</summary>
    internal MacStatusToast StatusToast => _toast;
    /// <summary>STATE-05 持续的文件夹不可用状态条，供验收核对文案、按钮与落位。</summary>
    internal MacFolderUnavailableBar FolderUnavailableBar => _folderUnavailable;
    /// <summary>来源浮窗（RATING-04），供验收核对冲突入口与横排列。</summary>
    internal MacRatingSourcesPopover RatingSourcesPopover => _ratingSources;
    /// <summary>FILM-05：抖动判定轻量浮层，供验收核对开合与不切图。</summary>
    internal MacShakePopover ShakePopover => _shakePopover;
    /// <summary>顶边悬停拖动区供验收核对它们是否绕开了筛选条控件。</summary>
    internal IReadOnlyList<NSView> DragZones => [_dragLeft, _dragRight];
    /// <summary>标题栏毛玻璃背景层，供验收核对它只在有背景的模式里与拖动区同时出现。</summary>
    internal NSView TitlebarMaterialView => _titlebarMaterial;
    /// <summary>行布局窄宽度时，标题栏是否为文件栏上方的常驻通栏。</summary>
    internal bool IsTitlebarPersistent => _titlebarPersistent;
    /// <summary>自绘标题文字，供验收核对它避开交通灯与筛选控件。</summary>
    internal NSTextField TitlebarLabel => _titleLabel;
    /// <summary>模拟顶边热区悬停（验收用；正常运行由鼠标热区监视器驱动显隐）。</summary>
    internal void ShowTitlebarForTesting(bool visible) => SetTitlebarVisible(visible);
    /// <summary>主图上的细节预览绿框（ANALYSIS-04/06），供验收核对它框住的源像素范围等于裁剪窗口。</summary>
    internal CGRect DetailHighlightFrame => _detailHighlight.Frame;
    /// <summary>细节预览绿框是否可见。</summary>
    internal bool DetailHighlightVisible => !_detailHighlight.Hidden;

    /// <summary>创建窗口、筛选、虚拟化胶片栏与控制栏，并连接共享通知。</summary>
    public MacMainWindow(MainViewModel main, bool automatedValidation = false)
    {
        _main = main;
        _automatedValidation = automatedValidation;
        _ratingSources = new MacRatingSourcesPopover(main);
        if (!automatedValidation)
        {
            var preferences = NSUserDefaults.StandardUserDefaults;
            if (preferences[PreferenceShowFilm] != null) _main.IsThumbnailViewVisible = preferences.BoolForKey(PreferenceShowFilm);
            if (preferences[PreferenceShowControls] != null) _main.IsControlViewVisible = preferences.BoolForKey(PreferenceShowControls);
        }
        double defaultWidth = DesignTokens.ShellWindowDefaultWidth, defaultHeight = DesignTokens.ShellWindowDefaultHeight;
        Window = new NSWindow(new CGRect(100, 100, defaultWidth, defaultHeight), NSWindowStyle.Titled | NSWindowStyle.Closable | NSWindowStyle.Miniaturizable | NSWindowStyle.Resizable | NSWindowStyle.FullSizeContentView, NSBackingStore.Buffered, false)
        {
            Title = MacProductInfo.DisplayName, TitleVisibility = NSWindowTitleVisibility.Hidden, TitlebarAppearsTransparent = true,
            BackgroundColor = NSColor.Black, MinSize = new CGSize(DesignTokens.ShellWindowMinWidth, DesignTokens.ShellWindowMinHeight), AcceptsMouseMovedEvents = true,
            Appearance = MacDesignColors.DarkAqua,
        };
        Window.FrameAutosaveName = FrameAutosaveName;
        _root = new RootView(new CGRect(0, 0, defaultWidth, defaultHeight));
        Window.ContentView = _root;
        _filePane = new MacBarMaterial(); _controlPane = new MacControlBar(RequestControlsRefresh); _photoPane = Pane(NSColor.Black);
        _toolBackground = new MacBarMaterial(transparentToHits: true) { Hidden = true };
        _controlScroll = new MacControlScrollView { DocumentView = _controlPane, HasVerticalScroller = false, DrawsBackground = false, BackgroundColor = NSColor.Clear, BorderType = NSBorderType.NoBorder, ScrollerStyle = NSScrollerStyle.Overlay, AutomaticallyAdjustsContentInsets = false };
        // 主图铺满窗口并垫底；栏位材质在窗口内取样其下方照片，控制文档与滚动宿主保持透明。
        _root.AddSubview(_photoPane); _root.AddSubview(_toolBackground); _root.AddSubview(_filePane); _root.AddSubview(_controlScroll);
        _root.AddSubview(_fileDivider); _root.AddSubview(_controlDivider);
        _dragLeft = new DragZone(); _dragRight = new DragZone();
        Photo = new MetalPhotoView(new CGRect(0, 0, 1000, 750));
        _main.FitToViewRequested += OnFitToViewRequested;
        _main.OpenFailed += ShowToast;
        _main.RatingWriteFailedDetailed += OnRatingWriteFailed;
        _main.RatingNotice += ShowToast;
        _photoPane.AddSubview(Photo);
        _detailHighlight = new PassThroughPane();
        _detailHighlight.Layer!.BorderColor = MacDesignColors.Argb(DesignTokens.ColorAnalysisHighlight).CGColor;
        _detailHighlight.Layer.BorderWidth = (nfloat)DesignTokens.AnalysisHighlightThickness;
        _detailHighlight.Hidden = true;
        _photoPane.AddSubview(_detailHighlight);
        _analysisPane = new MacAnalysisPanel(_main, Session) { Hidden = true };
        _analysisPane.DetailHighlight = UpdateDetailHighlight;
        _analysisPane.DetailFocusRequested = FocusDetailPoint;
        _root.AddSubview(_analysisPane);
        // SHELL-02：标题栏默认悬停覆盖，窄宽度时占顶部独立行。层序固定为毛玻璃 < 拖动区 < 标题文字；
        // 背景与标题文字透传命中，不能跟着分区一起往前提。
        _titlebarMaterial = new TitlebarBackdrop();
        _root.AddSubview(_titlebarMaterial);
        _root.AddSubview(_dragLeft); _root.AddSubview(_dragRight);
        _titleLabel = TitleLabel();
        _titleLabel.StringValue = Window.Title;
        _root.AddSubview(_titleLabel);
        _hint = Label(PhotoHintText.EmptyProductTitle, DesignTokens.ImageHintTitleFontSize);
        _hint.Alignment = NSTextAlignment.Center;
        _hint.TextColor = NSColor.Label;
        _hintDetail.Alignment = NSTextAlignment.Center;
        _hintDetail.TextColor = NSColor.SecondaryLabel;
        _hintDetail.LineBreakMode = NSLineBreakMode.ByWordWrapping;
        _hintDetail.MaximumNumberOfLines = 4;
        _photoPane.AddSubview(_hint);
        _photoPane.AddSubview(_hintDetail);
        _navigation = new MacNavigationIndicator { GestureTarget = Photo, CenterRequested = OnNavigatorCenterRequested };
        _photoPane.AddSubview(_navigation);
        _busyPill = Label(Strings.Hint.Computing, (nfloat)DesignTokens.ImageBusyFontSize);
        _busyPill.Alignment = NSTextAlignment.Center;
        _busyPill.Font = NSFont.SystemFontOfSize((nfloat)DesignTokens.ImageBusyFontSize, NSFontWeight.Medium)
            ?? throw new InvalidOperationException("系统字体不可用");
        _busyPill.TextColor = MacDesignColors.Argb(DesignTokens.ColorStatusToastForeground);
        _busyPill.WantsLayer = true;
        _busyPill.Layer!.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorImageBusyBackground)
            .ColorWithAlphaComponent((nfloat)DesignTokens.ImageBusySurfaceOpacity).CGColor;
        _busyPill.Layer.CornerRadius = (nfloat)DesignTokens.ImageBusyCornerRadius;
        _busyPill.Layer.MasksToBounds = true;
        _busyPill.Hidden = true;
        _photoPane.AddSubview(_busyPill);
        _folderUnavailable.ReopenRequested += OnReopenFolderRequested;
        _photoPane.AddSubview(_folderUnavailable);
        _photoPane.AddSubview(_toast);
        var filterBar = _main.FileVM.FilterBar;
        _sortWidth = FilterButtonWidth(filterBar.SortModes.Select(item => item.DisplayName));
        _orderWidth = FilterButtonWidth(filterBar.SortOrders.Select(item => item.DisplayName));
        _sortPopup = FilterPopup(NSControlSize.Large, bordered: false);
        _orderPopup = FilterPopup(NSControlSize.Large, bordered: false);
        _ratingPopup = FilterPopup(NSControlSize.Large, bordered: false);
        _ratingLabel = FilterEntryLabel(DesignTokens.DropdownFontSize, NSColor.Label, NSTextAlignment.Left);
        _ratingCountLabel = FilterEntryLabel(DesignTokens.FilterCountFontSize, NSColor.SecondaryLabel, NSTextAlignment.Right);
        _capsule = FilterPopup(NSControlSize.Regular, bordered: true);
        _capsule.ShowsBorderOnlyWhileMouseInside = false;
        _capsuleRatingLabel = FilterEntryLabel(DesignTokens.DropdownFontSize, NSColor.Label, NSTextAlignment.Left);
        _capsuleCountLabel = FilterEntryLabel(DesignTokens.FilterCountFontSize, NSColor.SecondaryLabel, NSTextAlignment.Left);
        _capsule.AddSubview(_capsuleRatingLabel);
        _capsule.AddSubview(_capsuleCountLabel);
        var sortHost = FilterPopupHost(_sortPopup);
        var orderHost = FilterPopupHost(_orderPopup);
        var ratingHost = FilterPopupHost(_ratingPopup);
        ratingHost.AddSubview(_ratingLabel);
        ratingHost.AddSubview(_ratingCountLabel);
        _sortGlass = FilterGlass(sortHost);
        _orderGlass = FilterGlass(orderHost);
        _ratingGlass = FilterGlass(ratingHost);
        _filterGroupHost = new FlippedPane();
        _filterGroupHost.AddSubview(_sortGlass);
        _filterGroupHost.AddSubview(_orderGlass);
        _filterGroupHost.AddSubview(_ratingGlass);
        _filterGroup = new NSGlassEffectContainerView
        {
            ContentView = _filterGroupHost,
            Spacing = (nfloat)DesignTokens.ShellGlassGroupGap,
        };
        _capsuleGlass = new MacGlassEffectView
        {
            ContentView = _capsule,
            CornerRadius = (nfloat)(DesignTokens.ShellGlassButtonSize / 2),
            Style = NSGlassEffectViewStyle.Regular,
        };
        SyncFilterEntry();
#if PHOTOVIEWER_DINO
        _similarityToggle = new FilterToggleButton(Strings.Menu.Similarity, Strings.Similarity.ToggleTooltip)
        {
            IsOn = _main.FileVM.FilterBar.IsSimilarityPanelOpen,
        };
#endif
#if PHOTOVIEWER_DINO
        _similarityToggle.Toggled = open => _main.FileVM.FilterBar.IsSimilarityPanelOpen = open;
        _similarityToggle.Bordered = true;
        _similarityToggle.ShowsBorderOnlyWhileMouseInside = true;
        _similarityToggle.ControlSize = NSControlSize.Large;
        _similarityGlass = new MacGlassEffectView
        {
            ContentView = _similarityToggle,
            CornerRadius = (nfloat)(DesignTokens.ShellGlassButtonSize / 2),
            Style = NSGlassEffectViewStyle.Regular,
        };
#endif
        _activeFilterTarget = _ratingPopup;
        _filterTarget = new FilterMenuTarget(this);
        _filterDelegate = new FilterMenuDelegate(this);
        var menus = BuildFilterMenus();
        _sortMenu = menus.Sort;
        _orderMenu = menus.Order;
        _ratingMenu = menus.Rating;
        _capsuleMenu = menus.Capsule;
        _sortPopup.Menu = _sortMenu;
        _orderPopup.Menu = _orderMenu;
        _ratingPopup.Menu = _ratingMenu;
        _capsule.Menu = _capsuleMenu;
        UnhideFilterMenuItems(_sortMenu);
        UnhideFilterMenuItems(_orderMenu);
        UnhideFilterMenuItems(_ratingMenu);
        UnhideFilterMenuItems(_capsuleMenu);
        // 原生 pullsDown 只负责箭头与菜单跟踪；入口标题由 MenuItem 或叠加文字层提供，菜单不含占位项。
        _capsule.PullsDown = true;
        _capsule.Hidden = true;
        _filmstripLayout = new MacFilmstripLayout();
        _collection = new NSCollectionView(new CGRect(0, 0, MainScreenLayout.FileBarContentWidth, 680)) { CollectionViewLayout = _filmstripLayout, Selectable = false, BackgroundColors = [NSColor.Clear] };
        _collection.RegisterClassForItem(typeof(MacThumbnailItem), "PhotoCard");
        _source = new CollectionSource(this); _collection.DataSource = _source;
        _scroll = new MacFilmstripScrollView { DocumentView = _collection, HasVerticalScroller = true, DrawsBackground = false, BorderType = NSBorderType.NoBorder, ScrollerStyle = NSScrollerStyle.Overlay, AutomaticallyAdjustsContentInsets = false };
        _scroll.ContentView.PostsBoundsChangedNotifications = true;
        _scroll.UserScrollStarted = CancelFilmstripScroll;
        _liveScrollObserver = NSNotificationCenter.DefaultCenter.AddObserver(NSScrollView.WillStartLiveScrollNotification, _ => CancelFilmstripScroll(), _scroll);
        _filePane.AddSubview(_scroll);
        _filmstripTopEdgeBlur = new FilmstripTopEdgeBlur { Hidden = true };
        _filePane.AddSubview(_filmstripTopEdgeBlur);
#if PHOTOVIEWER_DINO
        _similarityPane = new MacSimilarityPanel(_main) { Hidden = true };
        _similarityPane.ShowRatingSources = ShowRatingSources;
        _similarityPane.ShowShakeInfo = ShowShakeInfo;
        _similarityPane.ShowCardRatingPopup = ShowCardTouchRatingPopup;
        _filePane.AddSubview(_similarityPane);
#endif
        // 文件栏层序固定为 胶片列表 < 顶部模糊层 < 相似面板 < 筛选分组 < 单胶囊 < 相似开关。
        _filePane.AddSubview(_filterGroup);
        _filePane.AddSubview(_capsuleGlass);
#if PHOTOVIEWER_DINO
        _filePane.AddSubview(_similarityGlass);
#endif
        _scrollObserver = NSNotificationCenter.DefaultCenter.AddObserver(NSView.BoundsChangedNotification, _ => OnFilmstripBoundsChanged(), _scroll.ContentView);
        _lastFilmstripOrigin = _scroll.ContentView.Bounds.Location;
        _controlScroll.ContentView.PostsBoundsChangedNotifications = true;
        _controlScrollObserver = NSNotificationCenter.DefaultCenter.AddObserver(NSView.BoundsChangedNotification, _ => OnControlScrollBoundsChanged(), _controlScroll.ContentView);
        _lastControlOrigin = _controlScroll.ContentView.Bounds.Location;
        _inputMonitor = NSEvent.AddLocalMonitorForEventsMatchingMask(NSEventMask.KeyDown | NSEventMask.MouseMoved | NSEventMask.MouseExited, nativeEvent =>
        {
            if (nativeEvent.Type is NSEventType.MouseMoved or NSEventType.MouseExited)
            {
                var point = _root.ConvertPointFromView(nativeEvent.LocationInWindow, null);
                // SHELL-02：指针进入顶边热区且窗口为 key 才显示；系统全屏态交给系统，自绘标题栏不出现。
                SetTitlebarVisible(nativeEvent.Type == NSEventType.MouseMoved && nativeEvent.Window == Window
                    && Window.IsKeyWindow && point.Y >= 0 && point.Y <= DesignTokens.ShellTitlebarHotzoneHeight);
                return nativeEvent;
            }
            // RATING-04 / FILM-05：浮窗不进入模态，浮窗窗口上的按键仍按照片快捷键派发；Esc 先关闭浮窗。
            if (nativeEvent.Type != NSEventType.KeyDown
                || (nativeEvent.Window != Window && !_ratingSources.OwnsWindow(nativeEvent.Window)
                    && !_shakePopover.OwnsWindow(nativeEvent.Window))
                || Window.FirstResponder is NSTextView or NSTextField) return nativeEvent;
            if (_shakePopover.IsOpen && nativeEvent.KeyCode == 53 && _shakePopover.OwnsWindow(nativeEvent.Window))
            {
                _shakePopover.Close();
                return null!;
            }
            if (_ratingSources.IsOpen && nativeEvent.KeyCode == 53 && _ratingSources.OwnsWindow(nativeEvent.Window))
            {
                _ratingSources.Close();
                _shakePopover.Close();
                return null!;
            }
            return HandleInput(nativeEvent) ? null! : nativeEvent;
        });
        Photo.InputHandler = HandleInput;
        Photo.WindowInputHandler = HandlePhotoWindowInput;
        Photo.SwipeRequested += Move;
        Photo.PreciseModifierScrollHandler = HandlePreciseModifierScroll;
        _dragLeft.DoubleClick = HandleTitlebarDoubleClick;
        _dragRight.DoubleClick = HandleTitlebarDoubleClick;
        Photo.ViewportChanged += UpdateViewport;
        Window.DidChangeBackingProperties += OnWindowBackingPropertiesChanged;
        Window.DidEnterFullScreen += OnWindowEnteredFullScreen;
        Window.DidExitFullScreen += OnWindowExitedFullScreen;
        // 悬停形态在失焦或应用切到后台时收起；窄宽度常驻栏继续显示（SHELL-02）。
        Window.DidResignKey += OnWindowResignKey;
        _deactivationObserver = NSNotificationCenter.DefaultCenter.AddObserver(NSApplication.DidResignActiveNotification, _ => { _titlebarTouchRevealed = false; SetTitlebarVisible(false); HideDetailHighlight(); _shakePopover.Close(); });
        using (var accessibilityName = new NSString("NSWorkspaceAccessibilityDisplayOptionsDidChangeNotification"))
            _accessibilityObserver = NSWorkspace.SharedWorkspace.NotificationCenter.AddObserver(accessibilityName, _ => UiDispatcher.Post(Layout));
        Session.Changed += OnImageChanged;
        _main.FolderVM.OpenStateChanged += OnOpenStateChanged;
        _main.FolderVM.FolderAvailabilityChanged += OnFolderAvailabilityChanged;
        Session.Notice += ShowToast;
        _root.Resized = Layout;
        _root.DirectTouch = HandleTitlebarDirectTouch;
        _root.OpenDroppedPaths = paths => _ = OpenPathsAsync(paths, OpenRequestSource.DragDrop);
        _main.PropertyChanged += OnMainChanged;
        _main.Settings.PresentationChanged += OnSettingsChanged;
        _main.FileVM.ThumbnailList.PropertyChanged += OnFilesChanged;
        _main.FileVM.FilterBar.PropertyChanged += OnFilterChanged;
#if PHOTOVIEWER_DINO
        _main.FileVM.SimilarityPanel.PropertyChanged += OnSimilarityPanelChanged;
#endif
        _main.ControlVM.PropertyChanged += OnControlChanged;
        _main.FileVM.ThumbnailList.ScrollToCurrentRequested += ScrollToCurrent;
        BuildControls();
        RebuildMenus();
        OnImageChanged();
        UpdateFolderAvailability();
        // 重复外部激活（再次打开当前目录/当前照片）：前置窗口，并由协调器按 OPEN-08 原地刷新，保留当前照片、筛选、滚动与视口（不重新 Fit）。
        _main.OpenCoordinator.RepeatActivation += BringToFront;
        Window.MakeKeyAndOrderFront(null);
        if (!automatedValidation && NSUserDefaults.StandardUserDefaults.BoolForKey(PreferenceFullscreen))
            UiDispatcher.Post(() => Window.ToggleFullScreen(null));
    }

    /// <summary>安装原生设置展示器。</summary>
    public void SetSettingsPresenter(MacNativeSettingsPresenter presenter) => _settingsPresenter = presenter;
    /// <summary>打开/前置唯一的原生设置窗口。</summary>
    public void ShowSettings() => _settingsPresenter?.TryPresent(_main.Settings);
    /// <summary>全屏进入/退出时保存系统状态，自动验收不改用户窗口偏好。</summary>
    private void SaveFullscreen(bool fullscreen)
    {
        if (!_automatedValidation) NSUserDefaults.StandardUserDefaults.SetBool(fullscreen, PreferenceFullscreen);
    }
    private void OnWindowBackingPropertiesChanged(object? sender, EventArgs e)
    {
        Photo.SetFrameSize(Photo.Frame.Size);
        _analysisPane.RefreshDetailCrops();
        RefreshDetailHighlight();
    }
    private void OnWindowEnteredFullScreen(object? sender, EventArgs e)
    {
        SaveFullscreen(true);
        _titlebarTouchRevealed = false;
        SetTitlebarVisible(false);
        Layout();
    }
    private void OnWindowExitedFullScreen(object? sender, EventArgs e)
    {
        SaveFullscreen(false);
        Layout();
    }
    private void OnWindowResignKey(object? sender, EventArgs e)
    {
        _titlebarTouchRevealed = false;
        SetTitlebarVisible(false);
        HideDetailHighlight();
        _shakePopover.Close();
    }
    /// <summary>创建深色观片分区，使用 layer 而不重绘大位图。</summary>
    private static NSView Pane(NSColor color)
    {
        var pane = new FlippedPane { WantsLayer = true };
        pane.Layer!.BackgroundColor = color.CGColor;
        return pane;
    }
    /// <summary>创建只读且不拦截鼠标点击的原生标签。</summary>
    private static NSTextField Label(string text, double size)
        => new PassThroughLabel { StringValue = text, Editable = false, Selectable = false, Bordered = false, DrawsBackground = false, TextColor = NSColor.LightGray, Font = NSFont.SystemFontOfSize((nfloat)size) ?? throw new InvalidOperationException("系统字体不可用") };


    /// <summary>SHELL-02：标题栏文字——单行尾部截断，字体与颜色取平台标题栏文字样式，属于拖动区的一部分而不参与命中。</summary>
    private static NSTextField TitleLabel()
        => new PassThroughLabel
        {
            Editable = false, Selectable = false, Bordered = false, DrawsBackground = false,
            LineBreakMode = NSLineBreakMode.TruncatingTail, MaximumNumberOfLines = 1,
            TextColor = NSColor.Label,
            Font = NSFont.TitleBarFontOfSize(0) ?? NSFont.SystemFontOfSize(13) ?? throw new InvalidOperationException("系统字体不可用"),
        };

    /// <summary>
    /// 依据共享上下/左右/自动布局排列：主图表面铺满窗口、适应区由 <see cref="ShellPaneLayout"/> 给出；
    /// 文件栏/工具区使用系统材质宿主，筛选与控制文档只落共享几何。
    /// </summary>
    private void Layout()
    {
        if (_disposed || _layingOut) return;
        _layingOut = true;
        try
        {
            var previousViewport = _scroll.ContentView.Bounds.Size;
            var previousFilmstripFrame = _scroll.Frame;
            double width = (double)_root.Bounds.Width, height = (double)_root.Bounds.Height;
            _main.UpdateScreenOrientation(width, height);
            bool row = _main.IsRowLayout;
            bool fileVisible = _main.IsThumbnailViewVisible;
            bool controlVisible = _main.IsControlViewVisible;
            bool analysisVisible = _main.IsAnalysisViewVisible;
            double titlebarHeight = DesignTokens.ShellTitlebarHeight;
            double leadingInset = DesignTokens.ShellFilterLeadingInset;
            double cardWidth = FilmCardGeometry.Width(FilmCardTier.Large);
            var (rowFilter, columnFilter) = ComputeWideFilterFrames(width, leadingInset, cardWidth);
            double filterMain = row ? rowFilter.MainLength : columnFilter.MainLength;
            var zoom = TrafficLightInRoot(NSWindowButton.ZoomButton);
            double windowControlsRight = zoom.IsEmpty ? 0 : (double)zoom.X + (double)zoom.Width;
            // SHELL-02：交通灯与新筛选组实际联合范围相交时，标题栏改为文件栏上方的常驻通栏。
            _titlebarPersistent = TitleBarLayout.IsPersistent(row, fileVisible, IsFullScreen,
                rowFilter.Control.X, FilterUnionRight(rowFilter),
                0, windowControlsRight);
            double titlebarInset = _titlebarPersistent ? titlebarHeight : 0;
            double similarityColumn = 0;
#if PHOTOVIEWER_DINO
            bool similarityOpen = fileVisible && _main.FileVM.FilterBar.IsSimilarityPanelOpen;
            double bandThickness = FilmCardGeometry.BandThickness(FilmCardTier.Large, true);
            if (similarityOpen) _similarityPane.SetLayout(row, row ? bandThickness : height);
            similarityColumn = similarityOpen
                ? (row ? SimilarityRowWidth(width) : (double)_similarityPane.CrossSize + SimilarityPanelGeometry.Margin)
                : 0;
            _similarityPane.Hidden = !similarityOpen;
#endif
            double fileSize = fileVisible
                ? MainScreenLayout.FileBarMainLength(row, filterMain, similarityColumn)
                : 0;
            bool joined = controlVisible && analysisVisible;
            var controlMeasure = _controlPane.Measure(row, row ? width : height, joined);
            double controlSize = controlVisible
                ? MainScreenLayout.ControlBarMainLength(row ? (double)controlMeasure.Height : (double)controlMeasure.Width)
                : 0;
            double analysisMain = row ? width : height;
            double analysisSize = analysisVisible ? _analysisPane.CrossSize(analysisMain, joined) : 0;
            analysisSize = ToolRegionGeometry.FitAnalysis(analysisSize, row ? height - titlebarInset : width, fileSize, controlSize);
            if (joined && analysisSize == 0)
            {
                controlMeasure = _controlPane.Measure(row, analysisMain, false);
                controlSize = MainScreenLayout.ControlBarMainLength(row ? (double)controlMeasure.Height : (double)controlMeasure.Width);
                joined = false;
            }
            analysisVisible = analysisSize > 0;
            _filePane.Hidden = _fileDivider.Hidden = fileSize == 0;
            _controlScroll.Hidden = controlSize == 0;
            _analysisPane.Hidden = !analysisVisible;
            if (!analysisVisible) HideDetailHighlight();
            var safe = new EdgeInsets(0, titlebarInset, 0, 0);
            var panes = ShellPaneLayout.Partition(row, width, height, safe, fileSize, controlSize, analysisSize);
            var photoRect = panes.Photo;
            _fitArea = photoRect;
            _photoPane.Frame = new CGRect(0, 0, width, height);
            Photo.Frame = _photoPane.Bounds;
            Photo.SetFitInsets(new EdgeInsets(
                Math.Max(0, photoRect.X), Math.Max(0, photoRect.Y),
                Math.Max(0, width - photoRect.MaxX), Math.Max(0, height - photoRect.MaxY)));
            _filePane.Frame = ToFrame(panes.FileBar);
            _fileDivider.Frame = ToFrame(panes.FileDivider);
            _controlScroll.Frame = ToFrame(panes.ControlContent);
            _analysisPane.Frame = ToFrame(panes.Analysis);
            if (analysisVisible) _analysisPane.Arrange(row, analysisMain, joined);
            bool showsToolBackground = analysisVisible || controlVisible;
            var toolRegion = panes.ControlBackground;
            _toolBackground.Hidden = !showsToolBackground || toolRegion.Width <= 0 || toolRegion.Height <= 0;
            if (!_toolBackground.Hidden) _toolBackground.Frame = ToFrame(toolRegion);
            // SHELL-12：连续材质宿主只在朝主图的外边界画一条分隔线，分析与控制共处同一工具区。
            _controlDivider.Hidden = _toolBackground.Hidden;
            _controlDivider.Frame = row
                ? new CGRect(toolRegion.X, toolRegion.Y, toolRegion.Width, MainScreenLayout.Divider)
                : new CGRect(toolRegion.X, 0, MainScreenLayout.Divider, height);

            var content = panes.FileContent;
            ArrangeFilterBar(row, fileVisible, content, row ? rowFilter : columnFilter, titlebarHeight);
            // 列布局胶片列表纵贯全高并从筛选组下方滚过：可变模糊层盖在列表之上、筛选组之下。
            bool showTopEdgeBlur = !row && fileVisible && !NSWorkspace.SharedWorkspace.AccessibilityDisplayShouldReduceTransparency;
            _filmstripTopEdgeBlur.Hidden = !showTopEdgeBlur;
            if (showTopEdgeBlur)
            {
                double blurHeight = Math.Max(1, filterMain);
                double solidEnd = Math.Max(0, blurHeight - FilmstripTopEdgeBlur.TransitionHeight);
                _filmstripTopEdgeBlur.Frame = new CGRect(content.X, 0, content.Width, blurHeight);
                _filmstripTopEdgeBlur.Configure(content.Width, blurHeight, solidEnd);
            }
            _busyPill.Frame = new CGRect(
                Math.Max(0, (double)photoRect.X + ((double)photoRect.Width - DesignTokens.ImageBusyWidth) / 2),
                Math.Max(0, (double)photoRect.MaxY - DesignTokens.ImageBusyBottomOffset - DesignTokens.ImageBusyHeight),
                DesignTokens.ImageBusyWidth,
                DesignTokens.ImageBusyHeight);
            _toast.StackOverBusyPill = !_busyPill.Hidden;
            _folderUnavailable.Layout(FitArea, !_busyPill.Hidden);
            _toast.StackAboveHeight = _folderUnavailable.Hidden ? 0 : (double)_folderUnavailable.Frame.Height;
            _toast.Layout(FitArea);
            double hintWidth = Math.Max(0, Math.Min(DesignTokens.ImageHintMaxWidth,
                (double)photoRect.Width - 2 * DesignTokens.ImageHintInset));
            double hintLeft = (double)photoRect.X + ((double)photoRect.Width - hintWidth) / 2;
            double titleHeight = DesignTokens.ImageHintTitleLineHeight;
            double detailY = titleHeight + DesignTokens.ImageHintRowGap;
            double detailHeight = _showsStartHint ? DesignTokens.ImageHintDetailLineHeight : 52;
            double hintHeight = _hintDetail.Hidden ? titleHeight : detailY + detailHeight;
            double hintTop = (double)photoRect.Y + ((double)photoRect.Height - hintHeight) / 2;
            _hint.Frame = new CGRect(hintLeft, hintTop, hintWidth, titleHeight);
            _hintDetail.Frame = new CGRect(hintLeft, hintTop + detailY, hintWidth, detailHeight);
            if (fileVisible)
            {
                if (row)
                {
                    _scroll.Frame = new CGRect(content.X, content.Y + filterMain,
                        Math.Max(1, content.Width - similarityColumn), Math.Max(1, content.Height - filterMain));
                }
                else
                {
                    _scroll.Frame = new CGRect(content.X, 0, content.Width, height);
                }
            }
            double edgePadding = row ? 0 : Math.Max(0, filterMain - FilmCardGeometry.MainLead(FilmCardTier.Large, false));
            bool edgeChanged = Math.Abs(_filmstripLayout.EdgePadding - edgePadding) > .01;
            _filmstripLayout.Tier = FilmCardTier.Large;
            _filmstripLayout.EdgePadding = edgePadding;
#if PHOTOVIEWER_DINO
            if (similarityOpen)
            {
                _similarityPane.Frame = row
                    ? new CGRect(content.X + content.Width - similarityColumn, content.Y + filterMain,
                        Math.Max(1, similarityColumn - SimilarityPanelGeometry.Margin), (nfloat)_similarityPane.CrossSize)
                    : new CGRect(content.MaxX, filterMain, (nfloat)_similarityPane.CrossSize,
                        Math.Max(1, height - filterMain));
            }
#endif
            bool axisChanged = _filmstripLayout.Horizontal != row;
            if (axisChanged || previousViewport != _scroll.ContentView.Bounds.Size) CancelFilmstripScroll();
            _filmstripLayout.Horizontal = row;
            _scroll.Horizontal = row;
            _scroll.HasVerticalScroller = !row; _scroll.HasHorizontalScroller = row;
            double scrollerTopInset = !row && fileVisible ? Math.Max(0, filterMain) : 0;
            if (Math.Abs((double)_scroll.ScrollerInsets.Top - scrollerTopInset) > .01
                || _scroll.ScrollerInsets.Left != 0 || _scroll.ScrollerInsets.Bottom != 0 || _scroll.ScrollerInsets.Right != 0)
                _scroll.ScrollerInsets = new NSEdgeInsets((nfloat)scrollerTopInset, 0, 0, 0);
            if (axisChanged || edgeChanged || previousViewport != _scroll.ContentView.Bounds.Size
                || _collection.Frame.Size != _filmstripLayout.CollectionViewContentSize)
                UpdateFilmstripLayout();
            if (axisChanged) ScrollToCurrent();
            _controlPane.Arrange(_controlScroll.ContentView.Bounds.Size, row, joined);
            _controlScroll.HasHorizontalScroller = row && _controlPane.Frame.Width > (double)_controlScroll.ContentView.Bounds.Width;
            _controlScroll.HasVerticalScroller = !row && _controlPane.Frame.Height > (double)_controlScroll.ContentView.Bounds.Height;
            // TOOLBAR-08：重建/换向只夹取到合法范围，不把用户滚动位置重置回起点。
            var controlOffset = _controlScroll.ContentView.Bounds.Location;
            MacScroll.ClampOffset(_controlScroll, controlOffset, _controlPane.Frame.Size);
            // SHELL-02：悬停覆盖层在行布局挖空新筛选组（含相似开关）的实际联合范围。
            bool fileBarRow = row && fileSize > 0;
            bool titlebarCutout = TitleBarLayout.HasCutout(row, fileBarRow, _titlebarPersistent);
            double unionLeft = (double)_filterUnion.X;
            double unionRight = (double)_filterUnion.MaxX;
            double dragStart = titlebarCutout ? unionLeft : width;
            double dragEnd = titlebarCutout ? unionRight : width;
            _dragLeft.Frame = new CGRect(0, 0, _titlebarPersistent ? width : dragStart, titlebarHeight);
            _dragRight.Frame = new CGRect(dragEnd, 0, Math.Max(0, width - dragEnd), titlebarHeight);
            _titlebarBackdrop = TitleBarLayout.HasBackdrop(row, fileBarRow, _titlebarPersistent);
            _titlebarMaterial.Frame = new CGRect(0, 0, width, titlebarHeight);
            ArrangeTitlebarTitle(titlebarCutout ? dragStart : width, titlebarHeight);
            ApplyTitlebarVisibility();
            UpdateViewport();
            ReportVisible();
            UpdateRatingSourcesAnchor(_lastRootSize != _root.Bounds.Size || previousFilmstripFrame != _scroll.Frame);
            _lastRootSize = _root.Bounds.Size;
        }
        finally { _layingOut = false; }
    }

    /// <summary>把文件栏内容区坐标里的共享矩形换算成窗口坐标。</summary>
    private static CGRect Absolute(LayoutRect content, LayoutRect rect)
        => new(content.X + rect.X, content.Y + rect.Y, rect.Width, rect.Height);



    /// <summary>
    /// RATING-04：布局变化后处理来源浮窗。控制栏入口在 0 号按钮移动后关闭（重建控制栏时由
    /// <see cref="BuildControls"/> 按同一目标重开）；卡片入口只在胶片栏几何未变时继续有效，
    /// 栏位隐藏、窗口尺寸或胶片栏布局变化时直接关闭，避免静态矩形指向已经移走的卡片。
    /// </summary>
    private void UpdateRatingSourcesAnchor(bool anchorMayHaveMoved)
    {
        if (_shakePopover.IsOpen && (!_main.IsThumbnailViewVisible || anchorMayHaveMoved)) _shakePopover.Close();
        if (!_ratingSources.IsOpen) return;
        if (_ratingSources.IsAnchoredToControlBar)
        {
            if (!_main.IsControlViewVisible || _controlPane.Ratings.Count == 0)
            {
                _ratingSources.Close();
            _shakePopover.Close();
                return;
            }
            var anchor = _controlPane.Ratings[0];
            if (_ratingSources.AnchorRect != anchor.ConvertRectToView(anchor.Bounds, _root)) _ratingSources.Close();
            return;
        }
        if (!_main.IsThumbnailViewVisible || anchorMayHaveMoved) _ratingSources.Close();
    }

    /// <summary>胶片栏滚动即锚点卡片移动：卡片入口直接关闭，不让浮窗停在另一张卡片上方。</summary>
    private void OnFilmstripBoundsChanged()
    {
        var origin = _scroll.ContentView.Bounds.Location;
        if (origin != _lastFilmstripOrigin)
        {
            _lastFilmstripOrigin = origin;
            if (_ratingSources.IsOpen && !_ratingSources.IsAnchoredToControlBar) _ratingSources.Close();
            if (_shakePopover.IsOpen) _shakePopover.Close();
        }
        ReportVisible();
    }

    /// <summary>控制栏滚动同样移动锚点：只关闭，不跟随滚动反复重建。</summary>
    private void OnControlScrollBoundsChanged()
    {
        var origin = _controlScroll.ContentView.Bounds.Location;
        if (origin == _lastControlOrigin) return;
        _lastControlOrigin = origin;
        if (_ratingSources.IsOpen && _ratingSources.IsAnchoredToControlBar) _ratingSources.Close();
    }

    /// <summary>把共享布局矩形落成原生 frame（两个原生壳共用同一份几何数学）。</summary>
    /// <param name="rect">共享布局矩形。</param>
    /// <param name="yOffset">常驻标题栏在顶部占用的布局高度。</param>
    /// <returns>原生 frame。</returns>
    private static CGRect ToFrame(LayoutRect rect, double yOffset = 0) => new(rect.X, (double)rect.Y + yOffset, rect.Width, rect.Height);

#if PHOTOVIEWER_DINO
    /// <summary>行布局下相似面板占用的水平长度，含列表态停靠区。</summary>
    private double SimilarityRowWidth(double paneWidth)
    {
        var panel = _main.FileVM.SimilarityPanel;
        double dockWidth = panel.HasItems && panel.ShowActionArea ? _similarityPane.DockMeasureWidth() : 0;
        return SimilarityPanelGeometry.RowWidth(panel.HasItems, panel.SimilarItems.Count, paneWidth, dockWidth);
    }
#endif

    /// <summary>
    /// 共享设置/EXIF/评级生成控制区；原生符号按钮仍由用户显隐和顺序驱动。
    /// 结构摘要不变时只就地刷新 EXIF 文本、评分显示值与命令可用态，
    /// 保住悬停、按下与键盘焦点（SHELL-12、TOOLBAR-07、TOOLBAR-11）。
    /// </summary>
    private void BuildControls()
    {
        string signature = MacControlBar.Signature(_main);
        if (_controlsBuilt && string.Equals(signature, _controlSignature, StringComparison.Ordinal))
        {
            _controlPane.UpdateExifSummary();
            _controlPane.UpdateRatingDisplay();
            _controlPane.UpdateCommandAvailability();
            _controlPane.ApplyCommandState(CommandState());
            return;
        }
        _controlSignature = signature;
        _controlsBuilt = true;
        // 结构变化可能重排分组：浮窗若锚在控制栏，按同一目标在新位置重开（RATING-04）。
        bool reopen = _ratingSources.IsOpen && _ratingSources.IsAnchoredToControlBar;
        var sourceTarget = reopen ? _main.RatingSources.Target : null;
        if (reopen) _ratingSources.Close();
        _controlPane.Rebuild(_main, Execute, rating => { if (_main.CurrentFile != null) _ = RateAsync(_main.CurrentFile, rating); }, ShowExifTools,
            anchor => { if (_main.CurrentFile is { } file) ShowRatingSources(file, anchor); });
        _controlPane.ApplyCommandState(CommandState());
        Layout();
        if (sourceTarget == null || _controlPane.Ratings.Count == 0) return;
        _main.ShowRatingSources(sourceTarget);
        PresentRatingSources(_controlPane.Ratings[0]);
    }

    /// <summary>TOOLBAR-12：供控制栏渲染命令启用态的实际状态；无已显示图像时缩放倍率不参与判定。</summary>
    /// <returns>共享命令状态。</returns>
    private ToolbarCommandState CommandState() => ToolbarCommandState.From(
        Session.Image == null ? null : Photo.PhysicalScale,
        _main.IsAnalysisViewVisible,
        Session.IsEnhanced);

    /// <summary>评分经共享全来源事务写回；失败由共享 <see cref="MainViewModel.RatingWriteFailed"/> 给出非模态提示（STATE-03）。</summary>
    public async Task RateAsync(ImageFile file, int rating)
    {
        await _main.SetRatingAsync(file, rating);
        BuildControls();
    }

    private bool IsControlBarAnchor(NSView anchor)
    {
        for (var current = anchor; current != null; current = current.Superview)
            if (ReferenceEquals(current, _controlPane)) return true;
        return false;
    }

    private NSRectEdge RatingSourcesEdge(NSView anchor)
        => IsControlBarAnchor(anchor)
            ? _main.IsRowLayout ? NSRectEdge.MinYEdge : NSRectEdge.MinXEdge
            : NSRectEdge.MaxYEdge;

    private void PresentRatingSources(NSView anchor)
    {
        bool controlBarAnchor = IsControlBarAnchor(anchor);
        var positioningRect = anchor.ConvertRectToView(anchor.Bounds, _root);
        _ratingSources.Show(_root, positioningRect, RatingSourcesEdge(anchor), controlBarAnchor);
    }

    /// <summary>RATING-04：打开来源浮窗；先收起上一处锚点，切图时浮窗由 <see cref="OnMainChanged"/> 关闭。</summary>
    /// <param name="file">来源所属照片（可以是列表里的非当前卡片）。</param>
    /// <param name="anchor">触发入口的 0 号槽位按钮。</param>
    internal void ShowRatingSources(ImageFile file, NSView anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable) return;
        _shakePopover.Close();
        _ratingSources.Close();
        _main.ShowRatingSources(file);
        PresentRatingSources(anchor);
    }

    /// <summary>
    /// RATING-04 / RATING-07：卡片直接触控长按打开星级弹窗——冲突时列出全部来源，
    /// 非冲突时打开单条目星级弹窗并复用同一原生浮窗宿主。
    /// </summary>
    internal void ShowCardTouchRatingPopup(ImageFile file, NSView anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable) return;
        _shakePopover.Close();
        _ratingSources.Close();
        if (file.HasRatingConflict)
        {
            ShowRatingSources(file, anchor);
            return;
        }
        var rect = anchor.ConvertRectToView(anchor.Bounds, _root);
        _ratingSources.ShowSingleCard(file, _root, rect,
            _main.IsRowLayout ? NSRectEdge.MaxYEdge : NSRectEdge.MaxXEdge);
    }

    /// <summary>FILM-05：卡片抖动图标点击入口——只弹抖动判定浮层，不切换主图。</summary>
    internal void ShowShakeInfo(ImageFile file, NSView anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable || file.IsShake != true) return;
        _ratingSources.Close();
        var direction = _main.IsRowLayout ? RatingPopupDirection.Down : RatingPopupDirection.Right;
        _shakePopover.Toggle(file, _root, anchor, direction);
    }

    /// <summary>共享写回失败事件转成 STATE-03 提示；Superseded/Canceled 不触发该事件，因此不提示。</summary>
    private void OnRatingWriteFailed(RatingWriteFailure failure)
    {
        string message = StatusMessages.RatingWriteFailed(
            failure.File.Name, failure.Reason, failure.IsPartial);
        AppLog.For(typeof(MacMainWindow)).LogWarning("评分写回失败 (partial={Partial}, reason={Reason})", failure.IsPartial, failure.Reason);
        ShowToast(message);
    }

    /// <summary>在主图区底部显示一条 STATE-03 提示；新提示替换旧提示并重置计时。</summary>
    /// <param name="message">提示正文。</param>
    internal void ShowToast(string message)
    {
        _toast.Show(message);
        _toast.Layout(FitArea);
    }
    /// <summary>执行当前可用命令，缩放命令直接作用于原生视口。</summary>
    public void Execute(string command)
    {
        if (command != "Open" && _main.CurrentFile == null) return;
        switch (command)
        {
            case "Open": _ = OpenPickerAsync(false); break;
            case "Previous": Move(-1); break;
            case "Next": Move(1); break;
            case "Exchange": if (_main.LastFile != null) _main.CurrentFile = _main.LastFile; break;
            case "Fit": Photo.ToggleFit(); break;
            case "ZoomInScale": Photo.ZoomBy(DesignTokens.ImageZoomStepIn); break;
            case "ZoomOutScale": Photo.ZoomBy(DesignTokens.ImageZoomStepOut); break;
            case "ZoomInPreset": ZoomPreset(1); break;
            case "ZoomOutPreset": ZoomPreset(-1); break;
            case "ToggleAnalysisView": _main.ToggleAnalysisView(); break;
            case "ToggleEnhance": Session.ToggleEnhanced(); break;
            default:
                if (command.StartsWith("SetRating", StringComparison.Ordinal) && int.TryParse(command[9..], out int rating) && _main.CurrentFile != null)
                    _ = RateAsync(_main.CurrentFile, rating);
                break;
        }
    }
    /// <summary>在已筛选列表中翻页，列表端点不环绕（FILTER-05：当前照片被筛掉时按重算前索引定位）。</summary>
    public void Move(int offset) => _main.FileVM.ThumbnailList.MoveCurrent(offset);
    /// <summary>INPUT-04：修饰键精确滚动——缩放命令输出连续倍率，其余命令按步长累积触发。</summary>
    private bool HandlePreciseModifierScroll(NSEvent nativeEvent, CGPoint anchor)
    {
        string? command = MacInput.ResolveCommand(nativeEvent, _main.Settings);
        if (!InputCommandMap.IsCommandKnown(command)) return false;
        if (command is "ZoomInScale" or "ZoomOutScale")
        {
            double dy = (double)nativeEvent.ScrollingDeltaY;
            if (Math.Abs(dy) < 1e-6) return true;
            Photo.ZoomBy(ModifierWheelAccumulator.ContinuousZoomRatio(
                command == "ZoomInScale" ? Math.Abs(dy) : -Math.Abs(dy)), anchor);
            return true;
        }
        int steps = _modifierWheel.ConsumeSteps(command!, Math.Abs((double)nativeEvent.ScrollingDeltaY),
            nativeEvent.Timestamp, InputCommandMap.IsRepeatable(command));
        for (int index = 0; index < steps; index++) Execute(command!);
        return true;
    }
    /// <summary>按内置固定档位选择邻近倍率（IMAGE-04：端点或未命中时不动作）。</summary>
    private void ZoomPreset(int direction)
    {
        double? target = ZoomPresets.Next(Photo.PhysicalScale, direction);
        if (target is double value) Photo.ZoomToPhysical(value);
    }
    /// <summary>匹配原生事件；系统设置入口及 Escape 保留，普通事件按用户手势表，无图时左键打开文件。</summary>
    private bool HandleInput(NSEvent nativeEvent)
    {
        if (nativeEvent.Type == NSEventType.KeyDown && nativeEvent.ModifierFlags.HasFlag(NSEventModifierMask.CommandKeyMask) && nativeEvent.CharactersIgnoringModifiers == ",") { ShowSettings(); return true; }
        string? command = MacInput.ResolveCommand(nativeEvent, _main.Settings);
        // INPUT-05：按住重复只放行可连续执行的命令；其余重复事件消费掉但不执行。
        if (nativeEvent.Type == NSEventType.KeyDown && nativeEvent.IsARepeat && command != null && !InputCommandMap.IsRepeatable(command)) return true;
        if (InputCommandMap.IsCommandKnown(command)) { Execute(command!); return true; }
        if (TryOpenEmptyStatePicker(nativeEvent)) return true;
        return false;
    }

    /// <summary>
    /// INPUT-03/10：无照片时只有主图分区内的左键打开文件选择器。命中视图必须就是主图本身——
    /// 空态提示是透传标签（命中落到主图上），导航图、提示条、文件栏、控制栏、分析栏、顶边拖动区与
    /// 窗口按钮（交通灯）都按各自控件处理；带修饰键的左键也不接管。
    /// </summary>
    /// <param name="nativeEvent">进入窗口派发链的原生事件。</param>
    /// <returns>事件是否已被消费。</returns>
    internal bool TryOpenEmptyStatePicker(NSEvent nativeEvent)
    {
        if (nativeEvent.Type != NSEventType.LeftMouseDown || !_main.FolderVM.IsStartScreen || Session.Image != null
            || Session.IsLoadingVisible || !string.IsNullOrWhiteSpace(Session.Error) || nativeEvent.Window != Window) return false;
        if ((nativeEvent.ModifierFlags & (NSEventModifierMask.CommandKeyMask | NSEventModifierMask.AlternateKeyMask
            | NSEventModifierMask.ControlKeyMask | NSEventModifierMask.ShiftKeyMask)) != 0) return false;
        var point = _root.ConvertPointFromView(nativeEvent.LocationInWindow, null);
        if (!FitArea.Contains(point)) return false;
        if (!Window.StyleMask.HasFlag(FullScreenStyleBit) && (_dragLeft.Frame.Contains(point) || _dragRight.Frame.Contains(point))) return false;
        var frameView = _root.Superview;
        if (frameView == null || !ReferenceEquals(frameView.HitTest(frameView.ConvertPointFromView(nativeEvent.LocationInWindow, null)), Photo)) return false;
        _ = OpenPickerAsync(false);
        return true;
    }

    /// <summary>当前照片变更时只重置加载代际，不改变原生缩放状态。</summary>
    private void OnMainChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.CurrentFile))
        {
            CancelFilmstripScroll();
            // RATING-04：浮窗是当前照片的临时视图，切图即关闭。
            _ratingSources.Close();
            _shakePopover.Close();
            if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
            _observedFile = _main.CurrentFile;
            if (_observedFile != null) _observedFile.PropertyChanged += OnCurrentFileChanged;
            Session.SetFile(_main.CurrentFile?.File);
            SetWindowTitle(_main.CurrentFile?.Name ?? MacProductInfo.DisplayName);
            _modifierWheel.Reset();
            HideDetailHighlight();
            BuildControls();
            UpdateMenuChecks();
        }
        else if (args.PropertyName is nameof(MainViewModel.IsRowLayout) or nameof(MainViewModel.IsThumbnailViewVisible) or nameof(MainViewModel.IsControlViewVisible) or nameof(MainViewModel.IsAnalysisViewVisible))
        {
            if (!_main.IsThumbnailViewVisible) CancelFilmstripScroll();
            Layout(); UpdateMenuChecks();
            _controlPane.ApplyCommandState(CommandState());
            if (args.PropertyName == nameof(MainViewModel.IsThumbnailViewVisible) && _main.IsThumbnailViewVisible) ScrollToCurrent();
            if (!_automatedValidation)
            {
                NSUserDefaults.StandardUserDefaults.SetBool(_main.IsThumbnailViewVisible, PreferenceShowFilm);
                NSUserDefaults.StandardUserDefaults.SetBool(_main.IsControlViewVisible, PreferenceShowControls);
            }
        }
    }
    /// <summary>当前文件 EXIF/星级就绪后刷新原生摘要。</summary>
    private void OnCurrentFileChanged(object? sender, PropertyChangedEventArgs args) => UiDispatcher.Post(() =>
    {
        if (_disposed || !ReferenceEquals(sender, _observedFile)) return;
        if (args.PropertyName == nameof(ImageFile.ExifData)) UpdateFocusPoint();
        if (args.PropertyName is nameof(ImageFile.Rating) or nameof(ImageFile.ExifData)
            or nameof(ImageFile.HasRatingConflict) or nameof(ImageFile.RatingSources)) BuildControls();
        UpdateMenuChecks();
    });
    /// <summary>设置影响位：按共享分流重建必要的原生结构，合并同一快照回写的多次通知。</summary>
    /// <param name="impact">本次设置变化影响的主屏区域。</param>
    private void OnSettingsChanged(SettingsChangeImpact impact)
    {
        if (impact == SettingsChangeImpact.None || _disposed) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => OnSettingsChanged(impact));
            return;
        }
        _pendingSettingsImpact |= impact;
        // 合并快照回写产生的通知，避免同一轮设置改变重复创建全部原生按钮。
        if (_refreshPending) return;
        _refreshPending = true;
        UiDispatcher.Post(() =>
        {
            _refreshPending = false;
            if (_disposed) return;
            var pending = _pendingSettingsImpact;
            _pendingSettingsImpact = SettingsChangeImpact.None;
            ApplySettingsImpact(pending);
        });
    }

    /// <summary>
    /// 只做影响范围内的刷新：菜单由命令/绑定变化驱动，控制栏由命令/绑定/EXIF/评分变化驱动，
    /// 胶片卡片只有评分与文件投影变化才重载；导航图、分析栏与相似面板只重排几何。
    /// </summary>
    /// <param name="impact">待应用的影响位。</param>
    private void ApplySettingsImpact(SettingsChangeImpact impact)
    {
        if (impact == SettingsChangeImpact.None) return;
        bool localization = (impact & SettingsChangeImpact.Localization) != 0;
        if (localization)
        {
            RebuildMenus();
            RefreshFilterLocalization();
            _busyPill.StringValue = Strings.Hint.Computing;
            _folderUnavailable.RefreshLocalization();
            _analysisPane.RefreshLocalization();
#if PHOTOVIEWER_DINO
            _similarityPane.RefreshLocalization();
#endif
            UpdateHint();
            _collection.ReloadData();
        }
        bool commands = (impact & (SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings)) != 0;
        if (commands && !localization) RebuildActionMenu();
        if (commands || localization || (impact & (SettingsChangeImpact.Exif | SettingsChangeImpact.Rating)) != 0) BuildControls();
        if ((impact & (SettingsChangeImpact.Rating | SettingsChangeImpact.FileProjection)) != 0)
        {
            _collection.ReloadData();
            _lastReportedVisibleFirst = -1;
            _lastReportedVisibleLast = -1;
            UpdateFilmstripLayout();
            ReportVisible();
        }
        Layout();
        UpdateMenuChecks();
    }
    /// <summary>控制栏自身的热键项变化：绑定改写即排队重建，不在属性通知链内同步刷新。</summary>
    private void RequestControlsRefresh() => OnSettingsChanged(SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings);
    /// <summary>共享控制摘要变化：EXIF 条目只动控制栏，命令显隐与设置同口径（菜单与控制栏）。</summary>
    private void OnControlChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_main.ControlVM.EnabledExifItems)) OnSettingsChanged(SettingsChangeImpact.Exif);
        else if (args.PropertyName == nameof(_main.ControlVM.EnabledControls)) OnSettingsChanged(SettingsChangeImpact.Commands);
    }
    /// <summary>列表原子替换后刷新 CollectionView；后台星级扫描未改变列表顺序时不打断滚动或重建卡片。</summary>
    private void OnFilesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(_main.FileVM.ThumbnailList.FilteredFiles)) return;
        var currentFiles = _main.FileVM.ThumbnailList.FilteredFiles;
        if (_displayedFiles.Length != currentFiles.Count || !_displayedFiles.SequenceEqual(currentFiles))
            CancelFilmstripScroll();
        UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            var files = _main.FileVM.ThumbnailList.FilteredFiles;
            bool sameSequence = _displayedFiles.Length == files.Count && _displayedFiles.SequenceEqual(files);
            _displayedFiles = files.ToArray();
            if (!sameSequence)
            {
                // 列表重载会重新绑定卡片：卡片入口的静态锚点矩形随之失效。
                if (_ratingSources.IsOpen && !_ratingSources.IsAnchoredToControlBar) _ratingSources.Close();
            if (_shakePopover.IsOpen) _shakePopover.Close();
                _collection.ReloadData();
                _lastReportedVisibleFirst = -1;
                _lastReportedVisibleLast = -1;
                UpdateFilmstripLayout();
            }
            Layout();
            ReportVisible();
        });
    }
    /// <summary>项目数与视口共同决定文档尺寸，重排不把滚动主轴截短成窗口高度。</summary>
    internal void UpdateFilmstripLayout()
    {
        var position = _scroll.ContentView.Bounds.Location;
        _filmstripLayout.InvalidateLayout();
        var contentSize = _filmstripLayout.CollectionViewContentSize;
        if (_collection.Frame.Size != contentSize) _collection.Frame = new CGRect(CGPoint.Empty, contentSize);
        _collection.LayoutSubtreeIfNeeded();
        MacScroll.ClampOffset(_scroll, position, _filmstripLayout.CollectionViewContentSize);
    }
    /// <summary>将会话产物直接交 Metal 上传，避免 WriteableBitmap 的第二份主图缓冲。</summary>
    private void OnImageChanged()
    {
        UpdateFocusPoint();
        Photo.SetImage(Session.Image, Session.Generation);
        UpdateHint();
        // IMAGE-07：只有共享会话越过延迟门槛才显示"计算中…"。
        _busyPill.Hidden = !Session.IsEnhancingVisible;
        // IMAGE-03：屏上已有代理时 Full 升级失败只报非阻塞提示，不覆盖主图错误标题。
        string? fullError = Session.FullError.Length > 0 ? Session.FullError : null;
        if (fullError != _lastFullError)
        {
            _lastFullError = fullError;
            if (fullError != null) ShowToast(fullError);
        }
        UpdateMenuChecks();
        _controlPane.ApplyCommandState(CommandState());
        Layout();
    }
    private void OnOpenStateChanged()
    {
        UpdateHint();
        Layout();
    }

    /// <summary>STATE-05：共享文件夹可用性变化（UI 线程）→ 会话暂停访问、状态条显隐与评分入口闸门。</summary>
    private void OnFolderAvailabilityChanged() => UpdateFolderAvailability();

    /// <summary>
    /// 同步当前文件夹的可用性：已打开的目录不可用时显示持续的底部状态与「重新打开…」，
    /// 收起评分来源浮窗并让星级控件进入禁用态；恢复后按共享状态重新显示。
    /// </summary>
    private void UpdateFolderAvailability()
    {
        bool unavailable = _main.FolderVM.IsFolderUnavailable;
        Session.SetStorageUnavailable(unavailable);
        _folderUnavailable.Hidden = !unavailable;
        if (unavailable)
        {
            _ratingSources.Close();
            _shakePopover.Close();
        }
        _controlPane.RatingGated = unavailable;
        _controlPane.UpdateRatingDisplay();
        Layout();
    }

    /// <summary>文件夹不可用状态条的「重新打开…」入口。</summary>
    private void OnReopenFolderRequested() => _ = ReopenCurrentFolderAsync();

    /// <summary>重新打开当前文件夹：共用文件夹选择器，取消或失败时保留当前快照与状态条。</summary>
    private async Task ReopenCurrentFolderAsync()
    {
        try
        {
            await _main.FolderVM.ReopenFolderAsync();
        }
        catch (Exception exception)
        {
            AppLog.For(typeof(MacMainWindow)).LogWarning(exception, "重新打开目录失败 (hr={HResult})", exception.HResult);
            if (_automatedValidation) throw new InvalidOperationException(exception.Message);
            ShowToast(StatusMessages.OpenFailed(null, StatusMessages.ReasonFor(exception)));
        }
    }

    private void UpdateHint()
    {
        var (title, detail) = PhotoHintText.Resolve(
            _main.CurrentFile != null, Session.Error, Session.IsLoadingVisible,
            touch: false, showEmpty: _main.FolderVM.IsStartScreen);
        _showsStartHint = title == PhotoHintText.EmptyProductTitle;
        _hint.StringValue = title;
        _hint.TextColor = _showsStartHint ? MacDesignColors.Argb(DesignTokens.ColorTextPrimary) : NSColor.Label;
        _hintDetail.TextColor = _showsStartHint ? MacDesignColors.Argb(DesignTokens.ColorTextSecondary) : NSColor.SecondaryLabel;
        _hintDetail.LineBreakMode = _showsStartHint ? NSLineBreakMode.TruncatingTail : NSLineBreakMode.ByWordWrapping;
        _hintDetail.MaximumNumberOfLines = _showsStartHint ? 1 : 4;
        if (_showsStartHint)
        {
            var parts = PhotoHintText.EmptyDetailParts(touch: false);
            using var paragraph = new NSMutableParagraphStyle { Alignment = NSTextAlignment.Center, LineBreakMode = NSLineBreakMode.TruncatingTail };
            using var baseText = new NSAttributedString(detail, new NSStringAttributes
            {
                Font = _hintDetail.Font,
                ForegroundColor = _hintDetail.TextColor,
                ParagraphStyle = paragraph,
            });
            using var text = new NSMutableAttributedString(baseText);
            using var gap = NSNumber.FromDouble(DesignTokens.ImageHintSeparatorGap);
            int separator = parts.Prefix.Length;
            text.AddAttribute(NSStringAttributeKey.KerningAdjustment, gap, new NSRange(separator - 1, 1 + parts.Separator.Length));
            text.AddAttribute(NSStringAttributeKey.ForegroundColor, MacDesignColors.Argb(DesignTokens.ColorTextTertiary),
                new NSRange(separator, parts.Separator.Length));
            _hintDetail.AttributedStringValue = text;
        }
        else
        {
            _hintDetail.StringValue = detail;
        }
        _hint.Hidden = title.Length == 0;
        _hintDetail.Hidden = detail.Length == 0;
    }

    /// <summary>EXIF 异步到达后同步对焦位置，避免主图先完成时 F 仍使用过期空值。</summary>
    private void UpdateFocusPoint()
    {
        var focus = _main.CurrentFile?.ExifData?.SonyFocusPosition;
        Photo.FocusPoint = focus is { ImageWidth: > 0, ImageHeight: > 0 } position
            ? new CGPoint(position.FocusX / (double)position.ImageWidth, position.FocusY / (double)position.ImageHeight) : null;
    }
    /// <summary>
    /// 上报主图适应区物理像素与细节需求：代理目标取扣掉栏位内边距的适应区，宽高不为正时会话侧忽略本次上报；
    /// full/proxy 热替换保持原生变换，分析栏可见时细节预览需要全分辨率源。
    /// </summary>
    private void UpdateViewport()
    {
        double backing = (double)Window.BackingScaleFactor;
        Session.UpdateViewport((double)Photo.FitArea.Width * backing, (double)Photo.FitArea.Height * backing, Photo.NeedsFull || _main.IsAnalysisViewVisible);
        _controlPane.ApplyCommandState(CommandState());
        if (_analysisPane != null) RefreshDetailHighlight();
        bool show = _main.Settings.ShowZoomIndicator && !Photo.IsFit && Session.Image != null;
        _navigation.Hidden = !show;
        if (!show) return;
        var image = Session.Image!;
        var size = Photo.NavigationSize;
        // 缩略图只在展示产物、方向或导航图尺寸变化时重出，保证小图始终对应当前位置（IMAGE-06）。
        if (!ReferenceEquals(_navigationSource, image) || _navigationOrientation != image.Orientation || _navigationSize != size)
        {
            using var frame = Photo.CaptureLinearFrame(navigation: true);
            using var srgb = PhotoViewer.Core.Color.ColorEngine.ToSrgb8(frame);
            var previous = _navigationBitmap;
            _navigationBitmap = MacSymbols.CreateThumbnail(srgb);
            _navigation.SetThumbnail(_navigationBitmap);
            previous?.Dispose();
            _navigationSource = image;
            _navigationOrientation = image.Orientation;
            _navigationSize = size;
        }
        _navigation.ApplyLayout(FitArea, size, Photo.NavigationViewport, $"{Photo.PhysicalScale * 100:0.##}%");
    }

    /// <summary>导航图拖动定位（IMAGE-06）：保持当前缩放，把框心移到指针下的归一化图像点。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    private void OnNavigatorCenterRequested(double u, double v) => Photo.CenterOnNormalizedPoint(u, v);
    /// <summary>细节预览高亮：在主图上叠加绿框（对焦框优先，否则为裁剪窗口）。</summary>
    /// <param name="visible">是否显示绿框。</param>
    /// <param name="u">裁剪中心归一化横坐标。</param>
    /// <param name="v">裁剪中心归一化纵坐标。</param>
    /// <param name="frameWidth">对焦框归一化宽；null 表示用裁剪区。</param>
    /// <param name="frameHeight">对焦框归一化高。</param>
    private void UpdateDetailHighlight(bool visible, double u, double v, double? frameWidth, double? frameHeight)
    {
        _activeDetail = visible ? (u, v, frameWidth, frameHeight) : null;
        RefreshDetailHighlight();
    }

    private void RefreshDetailHighlight()
    {
        if (_activeDetail is not { } source || !_main.IsAnalysisViewVisible || Session.Image == null)
        {
            _detailHighlight.Hidden = true;
            return;
        }
        var image = Session.Image;
        bool swapped = image.Orientation is >= 5 and <= 8;
        double imageWidth = swapped ? image.Height : image.Width;
        double imageHeight = swapped ? image.Width : image.Height;
        double cropSide = Math.Min(_analysisPane.CropPixels, Math.Min(imageWidth, imageHeight));
        double width = source.Width ?? cropSide / imageWidth;
        double height = source.Height ?? cropSide / imageHeight;
        double u = source.Width.HasValue ? source.U : Math.Clamp(source.U, width / 2, 1 - width / 2);
        double v = source.Height.HasValue ? source.V : Math.Clamp(source.V, height / 2, 1 - height / 2);
        double boxWidth = width * Photo.DisplayWidth * Photo.PointScale;
        double boxHeight = height * Photo.DisplayHeight * Photo.PointScale;
        var center = Photo.ViewPoint(u, v);
        _detailHighlight.Frame = new CGRect(center.X - boxWidth / 2, center.Y - boxHeight / 2, boxWidth, boxHeight);
        _detailHighlight.Hidden = false;
    }

    /// <summary>收起主图绿框并清除瓦片活动目标。</summary>
    private void HideDetailHighlight()
    {
        _activeDetail = null;
        _detailHighlight.Hidden = true;
        _analysisPane.ClearDetailHighlight();
    }

    /// <summary>细节预览双击：把主图定位到该归一化点并放大到物理 100%。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    private void FocusDetailPoint(double u, double v) => Photo.FocusOnPoint(u, v, 1);

    /// <summary>打开/前置原生工具窗口；未打开时选择默认可用工具，已打开时只前置并保留当前页（TOOLS-01）。</summary>
    public void ShowTools() => _main.OpenToolsWindow();

    /// <summary>控制栏 EXIF 整组入口：同一窗口内明确进入 EXIF 详情（TOOLBAR-06）。</summary>
    public void ShowExifTools() => _main.OpenExifToolsWindow();

    /// <summary>系统工具菜单入口：打开同一个窗口并直达指定分类。</summary>
    public void ShowTools(int category)
    {
        ShowTools();
        MacToolsWindowRegistry.Current?.SelectCategory(category);
    }

    /// <summary>把原生可见卡片交共享缩略图调度器，以 P1 优先级加载。</summary>
    private void ReportVisible()
    {
        if (!_layingOut) _collection.LayoutSubtreeIfNeeded();
        var indexes = _collection.IndexPathsForVisibleItems.ToArray<NSIndexPath>().Select(path => (int)path.Item).Order().ToArray();
        var files = _main.FileVM.ThumbnailList.FilteredFiles;
        _main.FileVM.ThumbnailList.LoadVisibleThumbnails(indexes.Where(index => index >= 0 && index < files.Count).Select(index => files[index]));
        if (indexes.Length == 0) return;
        int first = indexes[0], last = indexes[^1];
        if (first == _lastReportedVisibleFirst && last == _lastReportedVisibleLast) return;
        _lastReportedVisibleFirst = first;
        _lastReportedVisibleLast = last;
        _main.FileVM.ThumbnailList.ReportVisibleRange(first, last);
    }
    /// <summary>取消尚未执行的定位请求及正在播放的动画，保持当前可见位置。</summary>
    private void CancelFilmstripScroll()
    {
        _scrollRequestVersion++;
        _scroll.CancelAnimation();
    }

    /// <summary>显式定位请求沿主轴动画居中，首尾受边界约束；普通切图与列表刷新不触发。</summary>
    private void ScrollToCurrent()
    {
        int request = ++_scrollRequestVersion;
        UiDispatcher.Post(() =>
        {
            if (_disposed || request != _scrollRequestVersion || !_main.IsThumbnailViewVisible) return;
            int index = _main.CurrentFile == null ? -1 : _main.FileVM.ThumbnailList.FilteredFiles.IndexOf(_main.CurrentFile);
            if (index < 0) return;
            _collection.LayoutSubtreeIfNeeded();
            var path = NSIndexPath.FromItemSection(index, 0);
            var attributes = _filmstripLayout.GetLayoutAttributesForItem(path);
            if (attributes == null) return;
            var frame = attributes.Frame;
            var clip = _scroll.ContentView.Bounds;
            var document = _filmstripLayout.CollectionViewContentSize;
            bool horizontal = _filmstripLayout.Horizontal;
            // 主轴目标由共享 FilmstripGeometry 给出（与 iPad 原生壳同一份 FILM-02 几何）。
            double main = FilmstripGeometry.CenterOffset(
                horizontal ? (double)frame.X : (double)frame.Y,
                horizontal ? (double)frame.Width : (double)frame.Height,
                horizontal ? (double)clip.Width : (double)clip.Height,
                horizontal ? (double)document.Width : (double)document.Height);
            _scroll.AnimateTo(horizontal ? new CGPoint(main, clip.Y) : new CGPoint(clip.X, main));
        });
    }

    /// <summary>原生文件/目录选择与共享文件源全链路。</summary>
    public async Task OpenPickerAsync(bool folder)
    {
        try
        {
            // 视口只在共享层判定为新目标时回到适应态；取消选择器或重开当前目标都不改变视口。
            await _main.FolderVM.OpenFilePickerAsync(pickFolder: folder);
        }
        catch (Exception exception)
        {
            AppLog.For(typeof(MacMainWindow)).LogWarning(exception, "文件选择器打开失败 (hr={HResult})", exception.HResult);
            if (_automatedValidation) throw new InvalidOperationException(exception.Message);
            ShowToast(StatusMessages.OpenFailed(null, StatusMessages.ReasonFor(exception)));
        }
    }
    /// <summary>命令行等桌面入口按路径打开；一批只取首个可打开目标（OPEN-01）。</summary>
    public Task OpenPathsAsync(IEnumerable<string> paths) => OpenPathsAsync(paths, OpenRequestSource.CommandLine);

    /// <summary>把路径转成本地引用后交共享协调器；等待本批处理完成，供命令行与验收断言。</summary>
    /// <param name="paths">候选路径。</param>
    /// <param name="source">请求来源（命令行 / 拖放 / 系统打开）。</param>
    internal Task OpenPathsAsync(IEnumerable<string> paths, OpenRequestSource source)
    {
        var items = MacOpenPaths.FromPaths(paths);
        return items.Count == 0
            ? Task.CompletedTask
            : _main.OpenCoordinator.PublishAndWaitAsync(items, source);
    }

    /// <summary>重复激活当前目标（再次打开同一目录/照片）：把已有窗口前置；原地刷新由协调器按 OPEN-08 完成，保留视口（OPEN-06/08）。</summary>
    internal void BringToFront()
    {
        if (Window.IsMiniaturized) Window.Deminiaturize(null);
        Window.MakeKeyAndOrderFront(null);
    }


    /// <summary>OPEN-05：显式打开时主图回到适应态。</summary>
    private void OnFitToViewRequested() => Photo.FitToView();

    /// <summary>释放窗口观察者与渲染器，取消所有在途展示任务；重复调用安全。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _main.OpenCoordinator.RepeatActivation -= BringToFront;
        CancelFilmstripScroll();
        NSNotificationCenter.DefaultCenter.RemoveObserver(_scrollObserver); _scrollObserver.Dispose(); NSEvent.RemoveMonitor(_inputMonitor); _inputMonitor.Dispose();
        NSNotificationCenter.DefaultCenter.RemoveObserver(_liveScrollObserver); _liveScrollObserver.Dispose();
        NSNotificationCenter.DefaultCenter.RemoveObserver(_controlScrollObserver); _controlScrollObserver.Dispose();
        NSNotificationCenter.DefaultCenter.RemoveObserver(_deactivationObserver); _deactivationObserver.Dispose();
        NSWorkspace.SharedWorkspace.NotificationCenter.RemoveObserver(_accessibilityObserver); _accessibilityObserver.Dispose();
        _main.FitToViewRequested -= OnFitToViewRequested;
        _main.OpenFailed -= ShowToast;
        _main.RatingWriteFailedDetailed -= OnRatingWriteFailed;
        _main.RatingNotice -= ShowToast;
        _main.PropertyChanged -= OnMainChanged; _main.Settings.PresentationChanged -= OnSettingsChanged; _main.FileVM.ThumbnailList.PropertyChanged -= OnFilesChanged; _main.ControlVM.PropertyChanged -= OnControlChanged;
        _main.FileVM.FilterBar.PropertyChanged -= OnFilterChanged;
#if PHOTOVIEWER_DINO
        _main.FileVM.SimilarityPanel.PropertyChanged -= OnSimilarityPanelChanged;
#endif
        _main.FileVM.ThumbnailList.ScrollToCurrentRequested -= ScrollToCurrent;
        if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
        Window.DidChangeBackingProperties -= OnWindowBackingPropertiesChanged;
        Window.DidEnterFullScreen -= OnWindowEnteredFullScreen;
        Window.DidExitFullScreen -= OnWindowExitedFullScreen;
        Window.DidResignKey -= OnWindowResignKey;
        _root.Resized = null;
        _root.DirectTouch = null;
        _root.OpenDroppedPaths = null;
        Photo.InputHandler = null;
        Photo.WindowInputHandler = null;
        // 先收起来源浮窗与子浮窗导航图并释放它们，再拆锚点所在的控制栏/胶片栏与窗口：
        // NSPopover / 子 NSPanel 关闭时仍会触碰宿主窗口或定位视图，晚于 Window 释放会访问已释放对象。
        _ratingSources.Dispose();
        _shakePopover.Dispose();
        _navigation.Dispose();
        _folderUnavailable.ReopenRequested -= OnReopenFolderRequested;
        Session.Changed -= OnImageChanged;
        Session.Notice -= ShowToast;
        _main.FolderVM.OpenStateChanged -= OnOpenStateChanged;
        _main.FolderVM.FolderAvailabilityChanged -= OnFolderAvailabilityChanged;
        Session.Dispose(); _navigationBitmap?.Dispose(); _analysisPane.Dispose(); _controlPane.Dispose();
#if PHOTOVIEWER_DINO
        _similarityPane.Dispose();
#endif
        Photo.ViewportChanged -= UpdateViewport;
        Photo.Dispose(); Window.Dispose();
        _toast.Dispose(); _folderUnavailable.Dispose(); _busyPill.Dispose();
    }

    /// <summary>CollectionView 按需创建卡片，不为全部文件创建视图。</summary>
    private sealed class CollectionSource(MacMainWindow owner) : NSCollectionViewDataSource
    {
        /// <summary>胶片栏始终是单个 section，集合更新后先布局再滚动。</summary>
        public override nint GetNumberOfSections(NSCollectionView collectionView) => 1;
        /// <summary>返回筛选后项目数。</summary>
        [Obsolete]
        public override nint GetNumberofItems(NSCollectionView collectionView, nint section) => owner._main.FileVM.ThumbnailList.FilteredFiles.Count;
        /// <summary>复用原生卡片并安排可见缩略图加载。</summary>
        public override NSCollectionViewItem GetItem(NSCollectionView collectionView, NSIndexPath indexPath)
        {
            var item = (MacThumbnailItem)collectionView.MakeItem("PhotoCard", indexPath);
            if (owner._filmstripLayout.GetLayoutAttributesForItem(indexPath) is { } attributes && item.View.Frame != attributes.Frame)
                item.View.Frame = attributes.Frame;
            item.View.Hidden = false;
            var file = owner._main.FileVM.ThumbnailList.FilteredFiles[(int)indexPath.Item];
            item.Bind(file, owner._main.Settings.ShowRating, selected =>
            {
                owner.CancelFilmstripScroll();
                owner._main.FileVM.ThumbnailList.SelectImageCommand(selected);
            }, (selected, rating) => _ = owner.RateAsync(selected, rating),
                showSources: owner.ShowRatingSources, showShake: owner.ShowShakeInfo,
                showCardRatingPopup: owner.ShowCardTouchRatingPopup);
            owner._main.FileVM.ThumbnailList.QueueThumbnailLoad(file, true);
            return item;
        }
    }

    /// <summary>主窗口全内容区承载，拖入照片/文件夹交共享打开逻辑。</summary>
    private sealed class RootView : NSView
    {
        public Action? Resized { get; set; }
        public Action<CGPoint>? DirectTouch { get; set; }
        public Action<string[]>? OpenDroppedPaths { get; set; }
        public override bool IsFlipped => true;
        /// <summary>注册本地 URL 拖放。</summary>
        public RootView(CGRect frame) : base(frame)
        {
            RegisterForDraggedTypes(["public.file-url"]);
            NSView_NSTouchBar.SetAllowedTouchTypes(this, NSTouchTypeMask.Direct);
        }
        /// <summary>只处理直接触控：顶部热区与中部触摸驱动标题栏显隐，不接收鼠标/触控板点击。</summary>
        public override void TouchesBeganWithEvent(NSEvent theEvent)
        {
            var touches = theEvent.TouchesMatchingPhase(NSTouchPhase.Began, this);
            if (touches.AnyObject is NSTouch touch)
                DirectTouch?.Invoke(NSTouch_NSTouchBar.GetLocation(touch, this));
            base.TouchesBeganWithEvent(theEvent);
        }
        /// <summary>窗口尺寸变化驱动原生布局。</summary>
        public override void SetFrameSize(CGSize newSize) { base.SetFrameSize(newSize); Resized?.Invoke(); }
        /// <summary>声明可读取的文件 URL 拖放。</summary>
        public override NSDragOperation DraggingEntered(INSDraggingInfo sender) => NSDragOperation.Copy;
        /// <summary>从系统 pasteboard 读取本地 URL。</summary>
        public override bool PerformDragOperation(INSDraggingInfo sender)
        {
            var objects = sender.DraggingPasteboard.ReadObjectsForClasses([new ObjCRuntime.Class(typeof(NSUrl))], null);
            var paths = objects?.OfType<NSUrl>().Select(url => url.Path).Where(path => path != null).Cast<string>().ToArray() ?? [];
            if (paths.Length == 0) return false; OpenDroppedPaths?.Invoke(paths); return true;
        }
    }

    /// <summary>文件与控制分区采用顶部为原点的布局坐标。</summary>
    private sealed class FlippedPane : NSView { public override bool IsFlipped => true; }



}
