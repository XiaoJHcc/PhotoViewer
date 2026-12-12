using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.iOS.Core;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using System.ComponentModel;
using ReactiveUI;
using UIKit;
using UniformTypeIdentifiers;
#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;
#endif

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 原生主屏：主图恒铺满根视图，栏位与按钮作为浮层压在照片上（栏背景是系统深色模糊材质）。
/// <para>宽形态取共享 <see cref="ShellPaneLayout.Partition"/> 的两向分区：文件栏（筛选控件 + 胶片栏）、
/// 控制栏与分析栏按行/列/自动排布，隐藏栏位把空间让给主图；
/// 手机形态按共享 <see cref="PhoneScreenLayout"/> 铺竖屏顶/底行或横屏左右两栏，轴向只由形态决定。</para>
/// <para>旋转、Split View、Stage Manager 的任意尺寸都重算几何，尺寸类别变化由特性登记触发重排。</para>
/// 主图仍由 <see cref="iOSPhotoView"/> 渲染，物理视口照旧上报共享展示会话。
/// 输入：主图长按/辅助点按上下文菜单、硬件键盘（HID → 共享手势 → 共享命令表，INPUT-01 守卫）、
/// 离散滚轮按用户绑定、适应态横向轻扫翻页、从"文件"拖入。
/// P3 功能：分析栏（细节预览 / 直方图 / 诊断瓦片，可见时主图升 Full）、AI 版相似聚类面板、
/// 增强预览（<see cref="PhotoLoadSession"/>）与工具页（sheet + 导航控制器）；细节预览手指点按触控活动主图绿框。
/// </summary>
internal sealed class iOSNativeRootViewController : UIViewController
{
    /// <summary>按住方向键的首次重复延迟（秒）；节奏取设计令牌（iOS 无读取系统键盘重复速率的公开接口）。</summary>
    private static readonly double KeyRepeatDelay = DesignTokens.ImageKeyRepeatDelay / 1000.0;
    /// <summary>按住方向键的重复间隔（秒）。</summary>
    private static readonly double KeyRepeatInterval = DesignTokens.ImageKeyRepeatInterval / 1000.0;

    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session;
    private readonly iOSExternalOpenBridge _openBridge;
    private readonly bool _automatedValidation;
    private readonly iOSPhotoView _photo = new(CGRect.Empty);
    /// <summary>主屏舞台：产品运行时恒等于根视图 bounds；验收可限制宽度模拟分屏，全部主屏内容都挂在它下面。</summary>
    private readonly UIView _stage = new();
    /// <summary>手机形态逐带安全区探针：只写 frame、只读安全区内边距，不绘制、不响应触摸，挂在舞台最底层。</summary>
    private readonly UIView _bandProbe = new();
    /// <summary>
    /// 手机形态逐带圆角探针：边距归零且不从父视图或安全区派生，只读 <c>marginsLayoutRegionWithCornerAdaptation:</c>
    /// 给出的原生圆角/窗口控件适应值，不绘制、不响应触摸，挂在舞台最底层（与安全区探针互不影响）。
    /// </summary>
    private readonly UIView _cornerProbe = new();
    private readonly UIView _photoPane = new();
    private readonly UIVisualEffectView _fileBar = BarBackground();
    private readonly UIView _fileDivider = new();
    private readonly UIVisualEffectView _toolBackground = BarBackground();
    private readonly UIView _controlDivider = new();
    /// <summary>手机竖屏顶栏背景。</summary>
    private readonly UIVisualEffectView _phoneTopBar = BarBackground();
    /// <summary>手机竖屏底栏背景。</summary>
    private readonly UIVisualEffectView _phoneBottomBar = BarBackground();
    /// <summary>手机横屏刘海侧栏背景。</summary>
    private readonly UIVisualEffectView _phoneLeadingBar = BarBackground();
    private readonly UIScrollView _controlScroll = new();
    private readonly iOSToolbarView _controlBar;
    /// <summary>星级弹窗：窗口内玻璃面板，挂在根视图上（视图树就绪后创建）。</summary>
    private iOSRatingPopup _ratingPopup = null!;
    private readonly iOSFilterControl _filterBar;
    private readonly iOSFilmstripView _filmstrip;
    private readonly iOSAnalysisPanel _analysisPane;
    private iOSGlassButtonGroup _phoneFilterGlass = null!;
    private iOSMenuButton _phoneFilter = null!;
    private iOSMenuButton _phoneMore = null!;
    private iOSGlassButtonGroup _phoneFilterMore = null!;
    private iOSMenuButton _phoneFilterSegment = null!;
    private iOSMenuButton _phoneMoreSegment = null!;
    private iOSGlassButtonGroup _phoneNavigation = null!;
    private iOSPhoneCommandGroup _phoneCommands = null!;
    private iOSRatingControl _phoneRating = null!;
    private iOSExifBlock _phoneExif = null!;
    private iOSGlassContainer _phoneGlass = null!;
#if PHOTOVIEWER_DINO
    private readonly iOSSimilarityPanel _similarityPane;
#endif
    private readonly UIView _detailHighlight = new();
    private readonly UILabel _hintLabel = new();
    private readonly UILabel _hintDetail = new();
    private bool _showsStartHint;
    /// <summary>导航图宿主：非适应态时显示在主图区右下角（半透明 #222、圆角 6）。</summary>
    private readonly UIView _navigationHost = new();
    /// <summary>导航图小图（GPU 小目标渲染 → sRGB8 → PNG）。</summary>
    private readonly UIImageView _navigationImage = new();
    /// <summary>导航图内的可见区域白框（1 点描边）。</summary>
    private readonly UIView _navigationFrame = new();
    /// <summary>当前物理缩放百分比标签。</summary>
    private readonly UILabel _zoomLabel = new();
    /// <summary>增强计算中的提示（真机解释器模式下 24MP 档需要约 1–2 秒，必须给可见反馈）。</summary>
    private readonly UILabel _enhanceBusy = new();
    /// <summary>STATE-03 提示条：评分写回失败、Full 升级失败与内存自动关闭增强共用。</summary>
    private readonly iOSStatusToast _toast = new();
    /// <summary>STATE-05 持续的文件夹不可用状态条（文本 + 原生文字按钮）。</summary>
    private readonly iOSFolderUnavailableBar _folderUnavailable = new();
    private string _lastFullError = string.Empty;
    private UIImage? _navigationBitmap;
    private DecodedImage? _navigationSource;
    private bool _navDragging;
    private double _navGrabX;
    private double _navGrabY;
    private readonly iOSContextMenuDelegate _photoMenu;
    private readonly UIDropInteraction _drop;
    private readonly HashSet<NSObject> _editingTextInputs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, ulong> _heldKeys = [];
    private NSObject? _textEditBeginField;
    private NSObject? _textEditBeginView;
    private NSObject? _textEditEndField;
    private NSObject? _textEditEndView;
    private NSTimer? _repeatDelay;
    private NSTimer? _repeatTimer;
    private int _repeatUsage = -1;
    private ulong _repeatModifiers;
    private double _detailU = .5, _detailV = .5;
    private double? _detailFrameWidth, _detailFrameHeight;
    private bool _detailVisible;
    private ShellPaneFrames _panes;
    private ScreenForm _form = ScreenForm.Wide;
    private PhoneLayout _phoneSlots;
    private PhoneLayoutInput _phoneSlotsInput;
    private bool _notchOnLeft = true;
    /// <summary>本次布局使用的安全区（横屏已去掉底部手势条），供验收按同一口径核对。</summary>
    private UIEdgeInsets _layoutSafe;
    private double? _avoidanceTuning;
    private UIEdgeInsets? _fitInsetsOverride;
    private UIEdgeInsets _formFitInsets;
    private double? _stageWidthFraction;
    private UIInterfaceOrientationMask? _supportedOrientations;
    private bool _homeIndicatorAutoHidden;
    private string _phoneBandSummary = string.Empty;
    /// <summary>胶片条顶端滚动边缘元素（iPad 列布局筛选胶囊 / 手机横屏筛选更多合体；只建一次，按形态挂接/摘下）。</summary>
    private readonly UIScrollEdgeElementContainerInteraction _filmstripTopEdge;
    /// <summary>胶片条底端滚动边缘元素（横屏上下张合体）。</summary>
    private readonly UIScrollEdgeElementContainerInteraction _filmstripBottomEdge;
    private ImageFile? _observedFile;
    private ImageFile[] _displayedFiles = [];
    private bool _sessionStarted;
    private bool _refreshPending;
    private SettingsChangeImpact _pendingSettingsImpact;
    private bool _layingOut;
    private IUITraitChangeRegistration? _traitRegistration;
    private bool _phoneControlsBuilt;
    private CGPoint _lastControlScrollOffset;
    /// <summary>控制栏当前内容摘要：输入未变时跳过一次重建，保住按钮身份与控制栏滚动位置。</summary>
    private string _controlSignature = string.Empty;
    private bool _controlsBuilt;

    /// <summary>主图宿主（验收读取视口、抓帧与手势状态）。</summary>
    internal iOSPhotoView Photo => _photo;
    /// <summary>胶片栏（验收读取可见卡片、偏移与定位动画）。</summary>
    internal iOSFilmstripView Filmstrip => _filmstrip;
    /// <summary>控制栏（验收读取分组、命令与星级控件）。</summary>
    internal iOSToolbarView ControlBar => _controlBar;
    /// <summary>星级弹窗（验收读取打开态、内容与落位）。</summary>
    internal iOSRatingPopup RatingPopup => _ratingPopup;
    /// <summary>宽形态筛选控件（验收读取形态与各矩形）。</summary>
    internal iOSFilterControl FilterBar => _filterBar;
    /// <summary>文件栏背景视图。</summary>
    internal UIView FileBarView => _fileBar;
    /// <summary>主图分区视图。</summary>
    internal UIView PhotoPane => _photoPane;
    /// <summary>文件栏分隔线。</summary>
    internal UIView FileDividerView => _fileDivider;
    /// <summary>控制栏背景视图。</summary>
    internal UIView ControlBackgroundView => _toolBackground;
    /// <summary>控制栏分隔线。</summary>
    internal UIView ControlDividerView => _controlDivider;
    /// <summary>控制栏系统滚动容器。</summary>
    internal UIScrollView ControlScroll => _controlScroll;
    /// <summary>最近一次布局算出的分区矩形（验收按几何核对，不重建模拟布局）。</summary>
    internal ShellPaneFrames Panes => _panes;
    /// <summary>最近一次布局判定的主屏形态。</summary>
    internal ScreenForm Form => _form;
    /// <summary>最近一次布局算出的手机形态槽位（宽形态下保留上一次手机形态的结果）。</summary>
    internal PhoneLayout PhoneSlots => _phoneSlots;
    /// <summary>最近一次手机形态槽位的输入（含系统安全区、两条贴角带、显隐与固有尺寸）。</summary>
    internal PhoneLayoutInput PhoneSlotsInput => _phoneSlotsInput;
    /// <summary>手机横屏时刘海是否在左（左为 <c>LandscapeRight</c>，其余按在左处理）。</summary>
    internal bool NotchOnLeft => _notchOnLeft;
    /// <summary>最近一次布局实际使用的安全区：横屏主屏已去掉底部 Home 指示条，其余与系统安全区一致。</summary>
    internal UIEdgeInsets LayoutSafeInsets => _layoutSafe;
    /// <summary>
    /// 验收缝：非空时以其中的行内间距替代 <c>shell.phone.rowInset</c> 并立即重排
    /// （行到安全区的间距，同时决定栏缘与主图避让）；为空时一律取令牌。
    /// </summary>
    internal double? AvoidanceTuningOverride
    {
        get => _avoidanceTuning;
        set
        {
            if (_avoidanceTuning == value) return;
            _avoidanceTuning = value;
            if (IsViewLoaded) View!.SetNeedsLayout();
        }
    }

    /// <summary>
    /// 验收缝：非空时替代宽形态分区与手机槽位算出的主图适应区内边距（适应区演练用），
    /// 所有布局都保留该值；设回 null 立刻恢复按形态计算的内边距。
    /// </summary>
    internal UIEdgeInsets? FitInsetsOverride
    {
        get => _fitInsetsOverride;
        set
        {
            if (_fitInsetsOverride == value) return;
            _fitInsetsOverride = value;
            if (!IsViewLoaded) return;
            _photo.SetFitInsets(_fitInsetsOverride ?? _formFitInsets);
            View!.SetNeedsLayout();
        }
    }
    /// <summary>
    /// 验收缝：非空时把主屏舞台宽度限制为窗口宽的指定比例（左对齐、高不变），用于模拟分屏；
    /// 为空时舞台恒等于根视图 bounds。设在 0–1 之外或 null 即恢复整窗。
    /// </summary>
    internal double? StageWidthFraction
    {
        get => _stageWidthFraction;
        set
        {
            if (_stageWidthFraction == value) return;
            _stageWidthFraction = value;
            if (IsViewLoaded) View!.SetNeedsLayout();
        }
    }

    /// <summary>验收缝：非空时替代 Info.plist 的支持方向（旋转演练用）；为空时沿用系统判定。</summary>
    internal UIInterfaceOrientationMask? SupportedOrientationsOverride
    {
        get => _supportedOrientations;
        set
        {
            if (_supportedOrientations == value) return;
            _supportedOrientations = value;
            if (IsViewLoaded) SetNeedsUpdateOfSupportedInterfaceOrientations();
        }
    }

    /// <summary>支持方向：验收缝优先，否则取 Info.plist 的声明。</summary>
    /// <returns>支持的方向掩码。</returns>
    public override UIInterfaceOrientationMask GetSupportedInterfaceOrientations()
        => _supportedOrientations ?? base.GetSupportedInterfaceOrientations();

    /// <summary>主屏舞台（产品运行时等于根视图；分屏演练时被限宽）。</summary>
    internal UIView Stage => _stage;
    /// <summary>手机竖屏筛选圆按钮。</summary>
    internal iOSMenuButton PhoneFilterButton => _phoneFilter;
    internal iOSGlassButtonGroup PhoneFilterGlass => _phoneFilterGlass;
    /// <summary>手机竖屏更多圆按钮。</summary>
    internal UIButton PhoneMoreButton => _phoneMore;
    /// <summary>手机横屏合体的筛选段。</summary>
    internal iOSMenuButton PhoneFilterSegment => _phoneFilterSegment;
    /// <summary>手机横屏合体的更多段。</summary>
    internal UIButton PhoneMoreSegment => _phoneMoreSegment;
    /// <summary>手机横屏筛选/更多合体。</summary>
    internal iOSGlassButtonGroup PhoneFilterMoreGroup => _phoneFilterMore;
    /// <summary>手机形态上下张合体。</summary>
    internal iOSGlassButtonGroup PhoneNavigationGroup => _phoneNavigation;
    /// <summary>手机形态可选命令组（零至三段，竖屏横向、横屏纵向）。</summary>
    internal iOSPhoneCommandGroup PhoneCommandsGroup => _phoneCommands;
    /// <summary>手机形态星级控件（与宽形态控制栏共用同一实现）。</summary>
    internal iOSRatingControl PhoneRatingControl => _phoneRating;
    /// <summary>手机形态 EXIF 块（验收读取项数、标签与几何）。</summary>
    internal iOSExifBlock PhoneExifBlock => _phoneExif;
    /// <summary>手机形态玻璃控件的共同容器（铺满舞台，只命中内部控件）。</summary>
    internal iOSGlassContainer PhoneGlassContainer => _phoneGlass;
    /// <summary>手机形态四条栏背景。</summary>
    internal (UIVisualEffectView Top, UIVisualEffectView Bottom, UIVisualEffectView Leading, UIVisualEffectView Trailing) PhoneBarBackgrounds
        => (_phoneTopBar, _phoneBottomBar, _phoneLeadingBar, _toolBackground);
    /// <summary>胶片条顶端的滚动边缘交互（横屏挂接在筛选/更多合体上）。</summary>
    internal UIScrollEdgeElementContainerInteraction FilmstripTopEdgeInteraction => _filmstripTopEdge;
    /// <summary>胶片条底端的滚动边缘交互（横屏挂接在上下张合体上）。</summary>
    internal UIScrollEdgeElementContainerInteraction FilmstripBottomEdgeInteraction => _filmstripBottomEdge;
    /// <summary>分析栏栏位背景（宽形态与手机横屏共用）。</summary>
    internal UIVisualEffectView AnalysisBarBackground => _toolBackground;
    internal UIVisualEffectView ToolBackgroundView => _toolBackground;
    internal FilmSideMeasure FilmSide { get; private set; }
    internal CGRect FilmEntryBandFrame { get; private set; }
    internal CGRect ControlBandFrame => new(
        _notchOnLeft ? (double)_stage.Bounds.Width - ToolRegionGeometry.PhonePadding - ControlContentSize : ToolRegionGeometry.PhonePadding,
        0, ControlContentSize, _stage.Bounds.Height);

    /// <summary>横屏控制列的内容宽：可选命令与圆按钮取较大边长（iOS 两者同为 44）。</summary>
    private static double ControlContentSize => Math.Max(DesignTokens.ShellGlassButtonSize, DesignTokens.ShellPhoneCommandSize);

    /// <summary>更多菜单展开时取用的主图菜单子项（与主图长按菜单同一入口）。</summary>
    /// <returns>主图菜单的顶层子项。</returns>
    internal UIMenuElement[] PhotoMenuItems() => BuildPhotoMenu().Menu.Children;

    /// <summary>空态提示与错误详情所在的分区视图。</summary>
    internal UIView HintHost => _photoPane;
    /// <summary>主图上下文菜单委托（验收经系统入口读取菜单内容与回调）。</summary>
    internal iOSContextMenuDelegate PhotoMenuDelegate => _photoMenu;
    /// <summary>拖放交互（验收核对委托在根视图上）。</summary>
    internal UIDropInteraction DropInteraction => _drop;
    /// <summary>分析栏（验收读取瓦片几何、presenter 状态与细节预览）。</summary>
    internal iOSAnalysisPanel AnalysisPane => _analysisPane;
    /// <summary>相似聚类面板（AI 版验收读取卡片、交叉轴与列表态）；标准版不创建。</summary>
#if PHOTOVIEWER_DINO
    internal iOSSimilarityPanel SimilarityPane => _similarityPane;
#endif
    /// <summary>主图绿框叠加层（细节预览 hover / 触控活动的联动目标）。</summary>
    internal UIView DetailHighlightView => _detailHighlight;
    /// <summary>主图绿框当前是否可见。</summary>
    internal bool DetailHighlightVisible => !_detailHighlight.Hidden;
    /// <summary>导航图宿主（验收读取可见性、位置与尺寸）。</summary>
    internal UIView NavigationHost => _navigationHost;
    /// <summary>导航图小图视图（验收核对与导航几何一致的显示尺寸）。</summary>
    internal UIImageView NavigationImageView => _navigationImage;
    /// <summary>导航图可见区域白框（验收核对矩形与共享 NavigationViewport 一致）。</summary>
    internal UIView NavigationFrameView => _navigationFrame;
    /// <summary>物理缩放百分比标签（验收核对文本）。</summary>
    internal UILabel ZoomLabel => _zoomLabel;
    /// <summary>增强计算中的提示标签（验收核对 500ms 门槛后的可见性）。</summary>
    internal UILabel EnhanceBusyLabel => _enhanceBusy;
    /// <summary>STATE-03 提示条（验收读取当前文本与可见性）。</summary>
    internal iOSStatusToast Toast => _toast;
    /// <summary>STATE-05 持续的文件夹不可用状态条（验收读取文案、按钮与落位）。</summary>
    internal iOSFolderUnavailableBar FolderUnavailableBar => _folderUnavailable;
    /// <summary>空态/加载/失败标题（STATE-01/02）。</summary>
    internal UILabel HintLabel => _hintLabel;
    /// <summary>解码失败详情文本。</summary>
    internal UILabel HintDetailLabel => _hintDetail;
    /// <summary>用共享主 VM 与展示会话构建原生主屏。</summary>
    /// <param name="main">共享主 VM。</param>
    /// <param name="session">共享展示加载会话（所有权在壳层，生命周期与根控制器一致）。</param>
    /// <param name="openBridge">与应用委托/scene 共用的外部打开桥接（拖入走同一通道）。</param>
    /// <param name="automatedValidation">是否程序化验收会话（不读写用户窗口偏好）。</param>
    public iOSNativeRootViewController(
        MainViewModel main,
        PhotoLoadSession session,
        iOSExternalOpenBridge openBridge,
        bool automatedValidation = false)
    {
        _main = main;
        _session = session;
        _openBridge = openBridge;
        _automatedValidation = automatedValidation;
        _filterBar = new iOSFilterControl(main);
        _filterBar.SetMoreMenu(BuildMoreMenu());
        _filmstrip = new iOSFilmstripView(main);
        // iOS 26 滚动边缘效果：iPad 列布局与手机横屏的纵向胶片条从浮动控件下方滚过时由系统给出边缘效果，不手调模糊。
        // 两个交互对象只建一次，按形态挂到对应控件上或摘下（一个交互对象同一时刻只能属于一个视图）。
        _filmstripTopEdge = new UIScrollEdgeElementContainerInteraction
        {
            ScrollView = _filmstrip.Collection,
            Edge = UIRectEdge.Top,
        };
        _filmstripBottomEdge = new UIScrollEdgeElementContainerInteraction
        {
            ScrollView = _filmstrip.Collection,
            Edge = UIRectEdge.Bottom,
        };
        _analysisPane = new iOSAnalysisPanel(main, session);
        _analysisPane.DetailHighlight = UpdateDetailHighlight;
        _analysisPane.DetailFocusRequested = FocusDetailPoint;
#if PHOTOVIEWER_DINO
        _similarityPane = new iOSSimilarityPanel(main) { Hidden = true };
#endif
        _controlBar = new iOSToolbarView(RequestControlsRefresh);
        // 主图菜单用触点处的 1 点透明预览：长按只弹菜单，照片不抬升、不缩小。
        _photoMenu = new iOSContextMenuDelegate(_ => BuildPhotoMenu(), stablePreview: true);
        _drop = new UIDropInteraction(new iOSDropDelegate(this));
        // 订阅在构造期完成：启动参数（--pv-open / 外部打开）可能在根控制器上屏前就选中了首图，
        // 若等到 ViewWillAppear 再订阅会漏掉那次 CurrentFile 变化而永不加载。
        _session.Changed += OnSessionChanged;
        // SCOPE-02：内存压力自动关闭增强等一次性结果由会话发出，壳只负责用 STATE-03 提示条呈现。
        _session.Notice += OnSessionNotice;
        _photo.ViewportChanged += ReportViewport;
        _photo.ViewportChanged += ApplyDetailHighlight;
        _photo.SwipeRequested += OnSwipeRequested;
        _photo.WheelScrolled += OnWheelScrolled;
        _main.FitToViewRequested += OnFitToViewRequested;
        _main.OpenFailed += OnOpenFailed;
        _main.FolderVM.AllFilesChanged += OnAllFilesChanged;
        _main.FolderVM.OpenStateChanged += OnOpenStateChanged;
        _main.FolderVM.FolderAvailabilityChanged += OnFolderAvailabilityChanged;
        _main.PropertyChanged += OnMainPropertyChanged;
        _main.Settings.PresentationChanged += OnSettingsChanged;
        _main.FileVM.ThumbnailList.PropertyChanged += OnFilesChanged;
        _main.FileVM.FilterBar.PropertyChanged += OnFilterChanged;
        _main.ControlVM.PropertyChanged += OnControlChanged;
        _main.FileVM.ThumbnailList.ScrollToCurrentRequested += OnScrollToCurrentRequested;
#if PHOTOVIEWER_DINO
        _main.FileVM.SimilarityPanel.PropertyChanged += OnSimilarityPanelChanged;
#endif
        _filmstrip.RateRequested += OnRateRequested;
        _filmstrip.RatingPopupRequested += OpenCardPopup;
        _filmstrip.CardLongPress += OnCardLongPress;
        _filmstrip.RatingAnchorMoved += CloseCardPopup;
#if PHOTOVIEWER_DINO
        _similarityPane.RatingPopupRequested += OpenCardPopup;
        _similarityPane.CardLongPress += OnCardLongPress;
        _similarityPane.RatingAnchorMoved += CloseCardPopup;
#endif
        // STATE-03：评分写回失败统一由共享事件驱动提示条（共享层只对 RolledBack/Partial/异常发事件，
        // Superseded/Canceled 不发，因此快速连按不会弹虚假失败）。
        _main.RatingWriteFailedDetailed += OnRatingWriteFailed;
        _main.RatingNotice += OnOpenFailed;
        // STATE-05：启动时把文件夹可用性交给展示会话；视图树就绪后再落位状态条。
        _session.SetStorageUnavailable(_main.FolderVM.IsFolderUnavailable);
        _observedFile = _main.CurrentFile;
        if (_observedFile != null) _observedFile.PropertyChanged += OnCurrentFileChanged;
        RestoreWindowPreferences();
    }

    /// <summary>搭建主屏视图树：主图分区、文件栏（筛选条 + 胶片栏）、控制栏、分隔线与空态提示。</summary>
    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        var root = View!;
        // 主图恒铺满根视图：窗口底与照片外露区域统一取 color.viewer.background。
        root.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorViewerBackground);
        _photoPane.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorViewerBackground);
        _photo.AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight;
        _photo.Frame = _photoPane.Bounds;
        _photoPane.AddSubview(_photo);
        _hintLabel.Font = UIFont.SystemFontOfSize((nfloat)DesignTokens.ImageHintTitleFontSize)!;
        _hintLabel.TextColor = UIColor.Label;
        _hintLabel.TextAlignment = UITextAlignment.Center;
        _hintLabel.Lines = 0;
        _hintDetail.Font = UIFont.SystemFontOfSize((nfloat)DesignTokens.ImageHintDetailFontSize)!;
        _hintDetail.TextColor = UIColor.SecondaryLabel;
        _hintDetail.TextAlignment = UITextAlignment.Center;
        _hintDetail.Lines = 0;
        _photoPane.AddSubview(_hintLabel);
        _photoPane.AddSubview(_hintDetail);
        // 细节预览绿框：3 点绿色描边，纯展示、不拦触摸。
        _detailHighlight.UserInteractionEnabled = false;
        _detailHighlight.Layer.BorderColor = UIColor.FromRGB(0, 255, 0).CGColor;
        _detailHighlight.Layer.BorderWidth = 3;
        _detailHighlight.Hidden = true;
        _photoPane.AddSubview(_detailHighlight);
        // 导航图（缩略图 + 可见框 + 百分比）：缩略图来自 GPU 小目标渲染（与 Mac 同一份共享代码路径），
        // 只在非适应态显示；白框可拖动定位（IMAGE-06），按下框内保留抓取偏移。
        _navigationHost.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorNavBackground, DesignTokens.ColorNavBackgroundAlpha);
        _navigationHost.Layer.CornerRadius = (nfloat)DesignTokens.NavCornerRadius;
        _navigationHost.ClipsToBounds = true;
        _navigationHost.Hidden = true;
        _navigationImage.ContentMode = UIViewContentMode.ScaleToFill;
        _navigationFrame.BackgroundColor = UIColor.Clear;
        _navigationFrame.UserInteractionEnabled = false;
        _navigationFrame.Layer.BorderColor = iOSColors.FromToken(DesignTokens.ColorNavFrame).CGColor;
        _navigationFrame.Layer.BorderWidth = (nfloat)DesignTokens.NavFrameThickness;
        _zoomLabel.TextColor = UIColor.White;
        _zoomLabel.Font = UIFont.SystemFontOfSize((nfloat)DesignTokens.NavPercentFontSize, UIFontWeight.Semibold)!;
        _zoomLabel.TextAlignment = UITextAlignment.Center;
        _navigationHost.AddSubview(_navigationImage);
        _navigationHost.AddSubview(_navigationFrame);
        _navigationHost.AddSubview(_zoomLabel);
        _photoPane.AddSubview(_navigationHost);
        _navigationHost.AddGestureRecognizer(new UIPanGestureRecognizer(OnNavigationPan));
        _navigationHost.AddGestureRecognizer(new UITapGestureRecognizer(OnNavigationPan));
        // 增强计算提示：开关立即生效、增强图随后替换，这里把等待显式化。
        _enhanceBusy.Text = Strings.Hint.Computing;
        _enhanceBusy.Font = UIFont.SystemFontOfSize(13, UIFontWeight.Medium)!;
        _enhanceBusy.TextColor = UIColor.White;
        _enhanceBusy.TextAlignment = UITextAlignment.Center;
        _enhanceBusy.BackgroundColor = UIColor.FromWhiteAlpha(.13f, .85f);
        _enhanceBusy.Layer.CornerRadius = (nfloat)DesignTokens.ImageBusyCornerRadius;
        _enhanceBusy.ClipsToBounds = true;
        _enhanceBusy.UserInteractionEnabled = false;
        _enhanceBusy.Hidden = true;
        _photoPane.AddSubview(_enhanceBusy);
        // STATE-03：提示条压在主图区底部，纯展示、不接收触摸。
        _photoPane.AddSubview(_toast);
        // STATE-05：文件夹不可用时在适应区底部叠一条持续状态；只有其中的文字按钮接收触摸。
        _folderUnavailable.ReopenRequested += () => _ = ReopenCurrentFolderAsync();
        _photoPane.AddSubview(_folderUnavailable);
        _photoPane.AddGestureRecognizer(new UITapGestureRecognizer(OnPhotoTapped));
        // 主图上下文菜单：手指长按与触控板/鼠标辅助点按同一入口；滚动/捏合/双击由各自的识别器负责，互不抢占。
        _photoPane.AddInteraction(new UIContextMenuInteraction(_photoMenu));
        SubscribeTextEditing();
        _fileDivider.BackgroundColor = UIColor.FromWhiteAlpha(.2f, 1);
        _controlDivider.BackgroundColor = UIColor.FromWhiteAlpha(.2f, 1);
        _controlScroll.BackgroundColor = UIColor.Clear;
        _controlScroll.ContentInsetAdjustmentBehavior = UIScrollViewContentInsetAdjustmentBehavior.Never;
        _controlScroll.Delegate = new ControlScrollObserver(this);
        _controlScroll.AddSubview(_controlBar);
        // 主图恒铺满舞台，栏位背景作为浮层压在照片上：栏背景统一取系统深色模糊材质。
        root.AddSubview(_stage);
        _stage.AddSubview(_photoPane);
        // 探针压在舞台最底层：不可见、不拦触摸，只用来读取不同元素带各自的安全区适应值。
        _bandProbe.UserInteractionEnabled = false;
        _bandProbe.BackgroundColor = UIColor.Clear;
        _stage.InsertSubview(_bandProbe, 0);
        // 圆角探针：边距归零、不继承父视图边距、也不由安全区补进边距，margins 布局区域因此只剩
        // 系统对该位置的原生圆角/窗口控件适应——横屏去掉底部手势条不必再与 Home 安全区相减或按阈值判断。
        _cornerProbe.UserInteractionEnabled = false;
        _cornerProbe.BackgroundColor = UIColor.Clear;
        _cornerProbe.PreservesSuperviewLayoutMargins = false;
        _cornerProbe.InsetsLayoutMarginsFromSafeArea = false;
        _cornerProbe.LayoutMargins = UIEdgeInsets.Zero;
        _stage.InsertSubview(_cornerProbe, 0);
        _stage.AddSubview(_phoneTopBar);
        _stage.AddSubview(_phoneBottomBar);
        _stage.AddSubview(_phoneLeadingBar);
        _stage.AddSubview(_toolBackground);
        _stage.AddSubview(_fileBar);
        _stage.AddSubview(_fileDivider);
        _stage.AddSubview(_controlDivider);
        _stage.AddSubview(_controlScroll);
        _stage.AddSubview(_filterBar);
        _stage.AddSubview(_filmstrip);
#if PHOTOVIEWER_DINO
        _stage.AddSubview(_similarityPane);
#endif
        _stage.AddSubview(_analysisPane);
        BuildPhoneControls(_stage);
        // 星级弹窗挂在根视图上（不进入舞台）：玻璃面板与全窗拦截层浮在所有主屏内容之上。
        _ratingPopup = new iOSRatingPopup(_main, root, CommitPopupAsync);
        WireRatingControls();
        // 尺寸类别变化（旋转、Split View、Stage Manager）走系统特性登记；普通窗口尺寸变化由 bounds 布局覆盖。
        var traitRegistration = root.RegisterForTraitChanges<UITraitHorizontalSizeClass, UITraitVerticalSizeClass>(
            (_, _) => View?.SetNeedsLayout());
        _traitRegistration = traitRegistration;
        // 拖入：整个主屏都接收"文件"里的文件/文件夹（与 Mac 根视图同一语义）。
        root.AddInteraction(_drop);
        BuildControls();
        OnSessionChanged();
        UpdateHint();
        UpdateFolderAvailability();
        RefreshScreen();
        UpdateRatingControls();
        BootTrace.Mark("native shell: main screen ready");
    }

    /// <summary>布局完成后（首次有效视口）启动展示会话；此前的切图只登记当前文件。</summary>
    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        bool autoHidden = PrefersHomeIndicatorAutoHidden;
        if (_homeIndicatorAutoHidden != autoHidden)
        {
            _homeIndicatorAutoHidden = autoHidden;
            SetNeedsUpdateOfHomeIndicatorAutoHidden();
        }
        Layout();
        StartSession();
    }

    /// <summary>安全区变化（旋转、分屏、Stage Manager 拖拽）后重排内容区。</summary>
    public override void ViewSafeAreaInsetsDidChange()
    {
        base.ViewSafeAreaInsetsDidChange();
        View!.SetNeedsLayout();
    }

    /// <summary>主屏是硬件键盘的默认第一响应者（设置页收起、文本输入结束后都重新取得焦点）。</summary>
    public override bool CanBecomeFirstResponder => true;

    /// <summary>
    /// 观片主屏隐藏状态栏（与 Info.plist 的 <c>UIStatusBarHidden</c> 同义）：
    /// <c>UIViewControllerBasedStatusBarAppearance</c> 为 true 时该键被忽略，必须由根控制器显式声明，
    /// 否则状态栏会漂在文件栏内容上（安全区顶边为 0，筛选条贴顶后与其重叠）。
    /// </summary>
    /// <returns>始终隐藏。</returns>
    public override bool PrefersStatusBarHidden() => true;

    /// <summary>SHELL-02：横屏请求 UIKit 自动隐藏 Home 指示条，竖屏使用默认显隐。</summary>
    public override bool PrefersHomeIndicatorAutoHidden
        => ViewIfLoaded?.Bounds is { } bounds && bounds.Width > bounds.Height;

    /// <summary>重新可见时取回键盘焦点：设置 sheet 关闭后由系统调用，保证快捷键立即可用。</summary>
    /// <param name="animated">系统动画标记。</param>
    public override void ViewDidAppear(bool animated)
    {
        base.ViewDidAppear(animated);
        BecomeFirstResponder();
    }

    /// <summary>
    /// 硬件键盘按下：HID usage → 共享手势 → 用户主/次绑定 → 共享命令表（与 Mac 同一张表）。
    /// 已按住的键再次到来视为系统按键重复，忽略之——重复由本类计时器统一驱动，避免双倍步进。
    /// </summary>
    /// <param name="presses">本次按下的按键集合。</param>
    /// <param name="evt">按键事件。</param>
    public override void PressesBegan(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        bool consumed = false;
        foreach (var press in presses)
        {
            if (press.Key is not { } key) continue;
            int usage = (int)key.KeyCode;
            if (usage == 41 && HandleEscapeKey())
            {
                consumed = true;
                continue;
            }
            if (_heldKeys.ContainsKey(usage))
            {
                // 系统按键重复：已消费过，重复节奏由本类计时器统一驱动。
                consumed = true;
                continue;
            }
            ulong modifiers = (ulong)key.ModifierFlags;
            if (!TryExecuteKey(usage, modifiers, out string? command)) continue;
            consumed = true;
            _heldKeys[usage] = modifiers;
            // INPUT-05：只有固定节奏有意义的命令（翻页/预设缩放）才进入按住重复。
            if (InputCommandMap.IsRepeatable(command)) StartKeyRepeat(usage, modifiers);
            else if (_repeatUsage == usage) StopKeyRepeat();
        }
        if (!consumed) base.PressesBegan(presses, evt);
    }

    /// <summary>
    /// Esc 收起星级弹窗（<see cref="PressesBegan"/> 与验收共用）：未打开时不处理，
    /// 打开时同时作废按住状态的重复目标。
    /// </summary>
    /// <returns>是否关闭了弹窗。</returns>
    internal bool HandleEscapeKey()
    {
        if (!_ratingPopup.IsOpen) return false;
        ClearHeldKeys();
        _ratingPopup.Close();
        return true;
    }

    /// <summary>硬件键盘抬起：停止该键的重复计时；未登记的按键交还系统。</summary>
    /// <param name="presses">本次抬起的按键集合。</param>
    /// <param name="evt">按键事件。</param>
    public override void PressesEnded(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        bool handled = false;
        foreach (var press in presses)
        {
            if (press.Key is not { } key) continue;
            int usage = (int)key.KeyCode;
            if (!_heldKeys.Remove(usage)) continue;
            if (_repeatUsage == usage) StopKeyRepeat();
            handled = true;
        }
        if (!handled) base.PressesEnded(presses, evt);
    }

    /// <summary>系统取消按键（来电、切后台）：清空按住状态，避免重复计时器空转。</summary>
    /// <param name="presses">被取消的按键集合。</param>
    /// <param name="evt">按键事件。</param>
    public override void PressesCancelled(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        ClearHeldKeys();
        base.PressesCancelled(presses, evt);
    }

    /// <summary>
    /// 键盘派发入口（<see cref="PressesBegan"/> 与验收共用）：INPUT-01 守卫之后按共享映射查用户绑定，
    /// 只执行本壳已实现（且控制栏可见性同一口径）的命令。
    /// </summary>
    /// <param name="usage">HID usage。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    /// <returns>是否命中并执行了命令。</returns>
    internal bool TryExecuteKey(int usage, ulong modifierFlags) => TryExecuteKey(usage, modifierFlags, out _);

    /// <summary>
    /// 键盘派发入口（带命中的命令标识）：按住重复只对 <see cref="InputCommandMap.IsRepeatable"/> 的命令启动。
    /// </summary>
    /// <param name="usage">HID usage。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    /// <param name="command">命中的共享命令标识；未命中为 null。</param>
    /// <returns>是否命中并执行了命令。</returns>
    private bool TryExecuteKey(int usage, ulong modifierFlags, out string? command)
    {
        command = null;
        if (KeyboardInputBlocked) return false;
        var gesture = AppleInputMapping.FromHidUsage(usage, modifierFlags, _main.Settings);
        command = InputCommandMap.CommandForGesture(gesture, _main.Settings);
        if (!InputCommandMap.IsCommandKnown(command) || !iOSToolbarView.IsCommandAvailable(command!))
        {
            command = null;
            return false;
        }
        Execute(command!);
        return true;
    }

    /// <summary>
    /// INPUT-01：输入控件获焦、系统模态（设置页、文档选择器、上下文菜单提交页）展示期间，
    /// 或星级弹窗打开（主图与栏位命令隔离在背景）时，照片快捷键一律不派发。
    /// Esc 在 <see cref="PressesBegan"/> 里先于本守卫处理，因此弹窗仍可收起。
    /// </summary>
    internal bool KeyboardInputBlocked => PresentedViewController != null || _editingTextInputs.Count > 0
        || _ratingPopup is { IsOpen: true };

    /// <summary>OPEN-05：显式打开时主图回到适应态。</summary>
    private void OnFitToViewRequested() => _photo.FitToView();

    /// <summary>释放会话与所有原生订阅（壳退出路径）。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_shareCts != null)
            {
                try { _shareCts.Cancel(); } catch { }
                _shareCts.Dispose();
                _shareCts = null;
            }
            _session.Changed -= OnSessionChanged;
            _session.Notice -= OnSessionNotice;
            _photo.ViewportChanged -= ReportViewport;
            _photo.SwipeRequested -= OnSwipeRequested;
            _photo.WheelScrolled -= OnWheelScrolled;
            _main.FitToViewRequested -= OnFitToViewRequested;
            _main.OpenFailed -= OnOpenFailed;
            _main.FolderVM.AllFilesChanged -= OnAllFilesChanged;
            _main.FolderVM.OpenStateChanged -= OnOpenStateChanged;
            _main.FolderVM.FolderAvailabilityChanged -= OnFolderAvailabilityChanged;
            _main.PropertyChanged -= OnMainPropertyChanged;
            _main.Settings.PresentationChanged -= OnSettingsChanged;
            _main.FileVM.ThumbnailList.PropertyChanged -= OnFilesChanged;
            _main.FileVM.FilterBar.PropertyChanged -= OnFilterChanged;
            _main.ControlVM.PropertyChanged -= OnControlChanged;
            _main.FileVM.ThumbnailList.ScrollToCurrentRequested -= OnScrollToCurrentRequested;
#if PHOTOVIEWER_DINO
            _main.FileVM.SimilarityPanel.PropertyChanged -= OnSimilarityPanelChanged;
#endif
            _filmstrip.RateRequested -= OnRateRequested;
            _filmstrip.RatingPopupRequested -= OpenCardPopup;
            _filmstrip.CardLongPress -= OnCardLongPress;
            _filmstrip.RatingAnchorMoved -= CloseCardPopup;
#if PHOTOVIEWER_DINO
            _similarityPane.RatingPopupRequested -= OpenCardPopup;
            _similarityPane.CardLongPress -= OnCardLongPress;
            _similarityPane.RatingAnchorMoved -= CloseCardPopup;
#endif
            _main.RatingWriteFailedDetailed -= OnRatingWriteFailed;
        _main.RatingNotice -= OnOpenFailed;
            _ratingPopup.Dispose();
            _traitRegistration = null;
            _photo.ViewportChanged -= ApplyDetailHighlight;
            if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
            ClearHeldKeys();
            var center = NSNotificationCenter.DefaultCenter;
            if (_textEditBeginField != null) center.RemoveObserver(_textEditBeginField);
            if (_textEditBeginView != null) center.RemoveObserver(_textEditBeginView);
            if (_textEditEndField != null) center.RemoveObserver(_textEditEndField);
            if (_textEditEndView != null) center.RemoveObserver(_textEditEndView);
            _textEditBeginField = _textEditBeginView = _textEditEndField = _textEditEndView = null;
            _controlBar.Dispose();
            _analysisPane.Dispose();
#if PHOTOVIEWER_DINO
            _similarityPane.Dispose();
#endif
            _photo.Dispose();
            _session.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// 判定主屏形态并分发：宽形态沿用两向分区，手机形态按共享槽位铺浮层。
    /// 两种形态下主图分区与主图视图都是整个舞台，栏位与按钮一律作为浮层压在照片上。
    /// 宽大于高（横屏主屏，含 iPad 行布局）时布局安全区去掉底部 Home 指示条，其余安全区原样使用。
    /// </summary>
    private void Layout()
    {
        if (_layingOut || !IsViewLoaded) return;
        _layingOut = true;
        try
        {
            var stageFrame = StageFrame();
            if (_stage.Frame != stageFrame) _stage.Frame = stageFrame;
            var bounds = _stage.Bounds;
            double width = (double)bounds.Width, height = (double)bounds.Height;
            // 横屏主屏（含行布局）不为底部 Home 指示条保留安全区；刘海、屏幕圆角与窗口控件仍由贴角带探测避让。
            var rawSafe = StageSafeInsets();
            var layoutSafe = ShellPaneLayout.SafeInsets(RawEdges(rawSafe), width, height);
            var safe = new UIEdgeInsets((nfloat)layoutSafe.Top, (nfloat)layoutSafe.Left, (nfloat)layoutSafe.Bottom, (nfloat)layoutSafe.Right);
            _layoutSafe = safe;
            _main.UpdateScreenOrientation(width, height);
            _form = ScreenFormResolver.Resolve(
                TraitCollection.HorizontalSizeClass == UIUserInterfaceSizeClass.Compact,
                TraitCollection.VerticalSizeClass == UIUserInterfaceSizeClass.Compact,
                width, height,
                UIDevice.CurrentDevice.UserInterfaceIdiom == UIUserInterfaceIdiom.Phone,
                _main.Settings.LayoutMode,
                LayoutCapabilities.PhoneLayoutSupported);
            _photoPane.Frame = bounds;
            _photo.Frame = bounds;
            if (_form == ScreenForm.Wide) LayoutWide(width, height, safe);
            else LayoutPhone(width, height, safe);
            ApplyDetailHighlight();
            LayoutOverlays();
            UpdateCommandStates();
            _ratingPopup?.RevalidateAnchor();
        }
        finally { _layingOut = false; }
    }

    /// <summary>舞台矩形：产品运行时等于根视图；验收限制宽度时左对齐、高度不变。</summary>
    /// <returns>舞台 frame。</returns>
    private CGRect StageFrame()
    {
        var bounds = View!.Bounds;
        if (_stageWidthFraction is { } fraction && fraction > 0 && fraction < 1)
            return new CGRect(0, 0, Math.Max(1, (double)bounds.Width * fraction), bounds.Height);
        return bounds;
    }

    /// <summary>
    /// 舞台实际覆盖区域内的安全区：按根视图安全区与舞台在根视图中的位置逐边相减，
    /// 舞台未触及的边（分屏右缘等）不再保留该边内边距。
    /// </summary>
    /// <returns>舞台安全区。</returns>
    private UIEdgeInsets StageSafeInsets()
    {
        var root = View!;
        var safe = root.SafeAreaInsets;
        var stage = _stage.Frame;
        double width = (double)root.Bounds.Width, height = (double)root.Bounds.Height;
        return new UIEdgeInsets(
            (nfloat)Math.Max(0, (double)safe.Top - (double)stage.Y),
            (nfloat)Math.Max(0, (double)safe.Left - (double)stage.X),
            (nfloat)Math.Max(0, (double)safe.Bottom - (height - (double)stage.GetMaxY())),
            (nfloat)Math.Max(0, (double)safe.Right - (width - (double)stage.GetMaxX())));
    }

    /// <summary>宽形态：沿用两向分区几何，栏位背景换系统深色模糊材质，主图按分区矩形留出避让。</summary>
    /// <param name="width">窗口宽。</param>
    /// <param name="height">窗口高。</param>
    /// <param name="safe">真实安全区。</param>
    private void LayoutWide(double width, double height, UIEdgeInsets safe)
    {
        HidePhoneLayers();
        bool row = _main.IsRowLayout;
        bool filmVisible = _main.IsThumbnailViewVisible;
        bool controlVisible = _main.IsControlViewVisible;
        bool analysisVisible = _main.IsAnalysisViewVisible;
        _analysisPane.PhonePortrait = false;
        _analysisPane.PhoneLandscape = false;
        _analysisPane.JoinedToControls = analysisVisible && controlVisible;
        _analysisPane.ControlsOnRight = true;
        _controlBar.JoinedToAnalysis = analysisVisible;
        _controlBar.MainInsets = UIEdgeInsets.Zero;
        const FilmCardTier tier = FilmCardTier.Large;
        double band = FilmCardGeometry.BandThickness(tier, false);
        FilmSide = FilmSideGeometry.Measure((double)safe.Left, band,
            FilmCardGeometry.CrossLead(tier, false), FilmCardGeometry.CrossTrail(tier, false), MobileFilterLayout.GroupWidth);
        // 行布局的顶部胶片栏直抵窗口顶边：入口带从窗口上缘起、不为安全区或窗口控件让位；
        // 列布局仍按入口带真实顶部遮挡 + 外边距起排。
        FilmEntryBandFrame = row
            ? new CGRect(0, 0, width, DesignTokens.ShellGlassButtonSize)
            : new CGRect(FilmSide.ContentTrailing - MobileFilterLayout.GroupWidth, 0, MobileFilterLayout.GroupWidth, height);
        double leadingInset = row
            ? 0
            : (double)ProbeInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical).Top + MainScreenLayout.FilterMargin;
        double filterMain = _filterBar.MainLength(row, leadingInset);
        double availableMain = row
            ? Math.Max(1, width - (double)safe.Left - (double)safe.Right)
            : Math.Max(1, height);
#if PHOTOVIEWER_DINO
        // 相似聚类：行布局从胶片栏右侧切出一段（宽度不超过可用宽度一半），列布局扩宽文件栏。
        bool similarityOpen = filmVisible && _main.FileVM.FilterBar.IsSimilarityPanelOpen;
        var similarityPanel = _main.FileVM.SimilarityPanel;
        // SIM-07：列表态右侧停靠区（未提取计数 / 按钮 / 进度 / 错误）要一起预留，否则 1–2 项列表会被挤成零宽。
        double similarityColumn = similarityOpen
            ? (row
                ? SimilarityPanelGeometry.RowWidth(similarityPanel.HasItems, similarityPanel.SimilarItems.Count, availableMain,
                    similarityPanel.HasItems && similarityPanel.ShowActionArea ? _similarityPane.DockMeasureWidth() : 0)
                : _similarityPane.CrossSize + SimilarityPanelGeometry.Margin)
            : 0;
#else
        // 标准版不创建相似面板，也不为它预留任何柱宽或高度。
        const double similarityColumn = 0;
#endif
#if PHOTOVIEWER_DINO
        if (similarityOpen) _similarityPane.SetLayout(row, row ? FilmCardGeometry.BandThickness(tier, true) : availableMain);
        _similarityPane.Hidden = !similarityOpen;
#endif
        // 文件栏主轴长度按带厚给出：行布局只占胶片带 + 分隔线（筛选/更多叠在胶片栏内）；
        // 列布局 = 带 + 分隔线 + 安全区前导 + 相似聚类柱。
        double filmBandMain = FilmCardGeometry.BandThickness(tier, true);
        double fileMain = filmVisible
            ? (row
                ? filmBandMain + MainScreenLayout.Divider
                : FilmSide.Width + MainScreenLayout.Divider + similarityColumn)
            : 0;
        var measure = controlVisible ? _controlBar.Measure(row, availableMain) : CGSize.Empty;
        if (!row && controlVisible)
        {
            double leading = ToolRegionGeometry.ControlLeadingInset(analysisVisible);
            var frame = new CGRect(width - (double)measure.Width + leading, 0,
                Math.Max(1, (double)measure.Width - leading - ToolRegionGeometry.Padding), height);
            var safeProbe = ProbeInsets(frame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var cornerProbe = ProbeCornerInsets(frame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            double top = Math.Max((double)safeProbe.Top, (double)cornerProbe.Top);
            double bottom = width > height ? (double)cornerProbe.Bottom : Math.Max((double)safeProbe.Bottom, (double)cornerProbe.Bottom);
            _controlBar.MainInsets = new UIEdgeInsets((nfloat)top, 0, (nfloat)bottom, 0);
            measure = _controlBar.Measure(row, availableMain);
        }
        double controlMain = controlVisible ? MainScreenLayout.ControlBarMainLength(row ? (double)measure.Height : (double)measure.Width) : 0;
        // 分析栏的交叉轴尺寸按是否邻接控制栏取共同工具区几何。
        double analysisSize = analysisVisible ? _analysisPane.CrossSize(availableMain) : 0;
        // 行布局不为顶部安全区与窗口控件留白（交通灯直接叠在胶片栏上）；左右底仍按原安全区。
        var partitionSafe = row ? new UIEdgeInsets(0, safe.Left, safe.Bottom, safe.Right) : safe;
        analysisSize = ToolRegionGeometry.FitAnalysis(analysisSize,
            row ? height - (double)partitionSafe.Bottom : width, fileMain, controlMain);
        analysisVisible = analysisSize > 0;
        if (controlVisible && _controlBar.JoinedToAnalysis && !analysisVisible)
        {
            _controlBar.JoinedToAnalysis = false;
            measure = _controlBar.Measure(row, availableMain);
            controlMain = MainScreenLayout.ControlBarMainLength(row ? (double)measure.Height : (double)measure.Width);
        }
        _analysisPane.JoinedToControls = analysisVisible && controlVisible;
        _panes = ShellPaneLayout.Partition(row, width, height, RawEdges(partitionSafe), fileMain, controlMain, analysisSize,
            row ? null : FilmSide.FilmstripX, row ? null : FilmSide.Width - FilmSide.FilmstripX);

        var photo = _panes.Photo;
        ApplyPhotoFitInsets(new EdgeInsets(
            Math.Max(0, photo.X),
            Math.Max(0, photo.Y),
            Math.Max(0, width - photo.MaxX),
            Math.Max(0, height - photo.MaxY)));
        _analysisPane.Frame = ToFrame(_panes.Analysis);
        _analysisPane.Hidden = !analysisVisible;
        if (analysisVisible) _analysisPane.Arrange(row, availableMain, row ? (double)safe.Left : 0);
        else
        {
            _analysisPane.ClearDetailHighlight();
            HideDetailHighlight();
        }
        bool showsToolBackground = analysisVisible || controlVisible;
        ApplyBarBackground(_toolBackground, showsToolBackground ? _panes.ControlBackground : default);
        _fileBar.Frame = ToFrame(_panes.FileBar);
        _fileBar.Hidden = !filmVisible;
        _fileDivider.Frame = ToFrame(_panes.FileDivider);
        _fileDivider.Hidden = !filmVisible;
        _controlDivider.Frame = ToFrame(_panes.ControlDivider);
        _controlDivider.Hidden = !showsToolBackground || analysisVisible || !controlVisible;
        _controlScroll.Frame = ToFrame(_panes.ControlContent);
        _controlScroll.Hidden = !controlVisible;
        _filterBar.Hidden = !filmVisible;
        _filmstrip.Hidden = !filmVisible;

        if (filmVisible)
        {
            var content = _panes.FileContent;
            // 列布局的文件栏内容宽就是卡片带厚（筛选条与胶片条同宽），行布局沿用内容区宽度。
            double contentWidth = row ? content.Width : FilmCardGeometry.BandThickness(tier, false);
            double filmWidth = row ? Math.Max(1, contentWidth - similarityColumn) : contentWidth;
            if (row)
            {
                // 行布局：胶片栏贴窗口顶边，筛选/更多合体以 90 × 44 浮叠在主胶片列表右上角（距顶、距右各 10），
                // 不占独立行，也不遮挡右侧展开的相似面板；非按钮区域命中透传回胶片栏。
                var overlay = new CGRect(content.X, 0, filmWidth, filmBandMain);
                if (_filmstrip.Frame != overlay) _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
                _filmstrip.Frame = overlay;
                _filterBar.Frame = overlay;
                _filterBar.Arrange(true, filmWidth, 0);
            }
            else
            {
                // 列布局 header 铺满左栏，合体胶囊从入口带 + 外边距起排并靠内容末端对齐；胶片条纵贯窗口从 header 下方滚过。
                _filterBar.Frame = new CGRect(0, 0, FilmSide.Width, filterMain);
                _filterBar.Arrange(false, FilmSide.Width, leadingInset, FilmSide.ContentTrailing);
                var columnStrip = new CGRect(content.X, 0, contentWidth, height);
                if (_filmstrip.Frame != columnStrip) _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
                _filmstrip.Frame = columnStrip;
            }
#if PHOTOVIEWER_DINO
            if (similarityOpen)
            {
                var nextSimilarityFrame = row
                    ? new CGRect(content.X + contentWidth - similarityColumn, 0,
                        Math.Max(1, similarityColumn - SimilarityPanelGeometry.Margin), (nfloat)_similarityPane.CrossSize)
                    : new CGRect(content.X + FilmCardGeometry.BandThickness(tier, false), filterMain,
                        (nfloat)_similarityPane.CrossSize, Math.Max(1, content.Height - filterMain));
                if (_similarityPane.Frame != nextSimilarityFrame) _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
                _similarityPane.Frame = nextSimilarityFrame;
                _similarityPane.LayoutIfNeeded();
            }
#endif
        }
        bool axisChanged = _filmstrip.Horizontal != row;
        _filmstrip.SetAxis(row);
        _filmstrip.SetTier(tier);
        // 行布局在主列表尾端留出合体遮挡的滚动余量，末张卡片可完整滚出右上角按钮；列布局保留首卡停在 header 下缘的前导留白。
        _filmstrip.SetEdgePadding(
            row ? 0 : Math.Max(0, filterMain - FilmCardGeometry.MainLead(tier, false)),
            row ? MobileFilterLayout.RowTrailingEdgePadding(tier) : 0);
        _filmstrip.SetVerticalScrollIndicatorInsets(row ? 0 : filmVisible ? filterMain : 0, 0);
        SetFilmstripEdgeEffects(false, !row && filmVisible, false);
        if (filmVisible) _stage.BringSubviewToFront(_filterBar);
        // 方向变化属于显式定位条件（[FILM-04] 登记的原生增强），普通尺寸变化只约束偏移。
        if (axisChanged)
        {
            _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
            _filmstrip.ScrollToCurrent();
        }

        if (controlVisible)
        {
            double measuredMain = row ? (double)measure.Width : (double)measure.Height;
            _controlScroll.ShowsHorizontalScrollIndicator = row && measuredMain > availableMain;
            _controlScroll.ShowsVerticalScrollIndicator = !row && measuredMain > availableMain;
            // TOOLBAR-08：控制栏自绘文档必须显式上报内容尺寸，滚动位置属于用户——重排后只夹到合法范围。
            var offset = _controlScroll.ContentOffset;
            _controlBar.Arrange(_controlScroll.Bounds.Size);
            _controlScroll.ContentSize = _controlBar.Frame.Size;
            var clamped = new CGPoint(
                Math.Clamp((double)offset.X, 0, Math.Max(0, (double)_controlScroll.ContentSize.Width - (double)_controlScroll.Bounds.Width)),
                Math.Clamp((double)offset.Y, 0, Math.Max(0, (double)_controlScroll.ContentSize.Height - (double)_controlScroll.Bounds.Height)));
            if (clamped != offset) _controlScroll.SetContentOffset(clamped, false);
        }
        _lastControlScrollOffset = _controlScroll.ContentOffset;
    }

    /// <summary>
    /// 手机形态：按共享槽位铺四个栏背景、胶片条、分析栏与固定操作行；宽形态专属控件全部隐藏。
    /// 轴向只由形态决定（竖屏横向、横屏纵向），不读用户以前选过的上下/左右模式。
    /// <para>安全区分三层：按方向归一后的系统安全区交给共享几何；贴角元素带按元素在窗口中的实际位置单独探测——
    /// 竖屏顶行在共享 <see cref="PhoneScreenLayout.TopRowY"/> 给出的行位置上分左右两半探测（整条横带会跨过灵动岛），
    /// 竖屏底行、横屏刘海侧列与横屏下巴侧控制栏各探自己那一条，互不沿用。横屏主屏不为底部手势条保留安全区：
    /// 传入的 <paramref name="safe"/> 已由 <see cref="Layout"/> 去掉 <c>Bottom</c>；两条横屏带的下缘另用圆角探针读
    /// 原生圆角适应的独立读数（见 <see cref="LandscapeBandEdges"/>），不从安全区减基线、也不按阈值猜 Home。</para>
    /// </summary>
    /// <param name="width">窗口宽。</param>
    /// <param name="height">窗口高。</param>
    /// <param name="safe">舞台内布局用安全区（横屏已去掉底部 Home 指示条，见 <see cref="ShellPaneLayout.SafeInsets"/>）。</param>
    private void LayoutPhone(double width, double height, UIEdgeInsets safe)
    {
        bool portrait = _form == ScreenForm.PhonePortrait;
        _analysisPane.PhonePortrait = portrait;
        _analysisPane.PhoneLandscape = !portrait;
        iOSViewGeometry.SetRectIfNeeded(_phoneGlass, _stage.Bounds);
        double button = DesignTokens.ShellGlassButtonSize;
        double rowInset = _avoidanceTuning ?? DesignTokens.ShellPhoneRowInset;
        _notchOnLeft = ResolveNotchOnLeft();
        // 手机横屏：控制栏邻接关系决定分析栏的接缝与窗口侧内边距。
        _analysisPane.JoinedToControls = !portrait && _main.IsControlViewVisible && _main.IsAnalysisViewVisible;
        _analysisPane.ControlsOnRight = _notchOnLeft;
        // 选档（[FILM-05]）：胶片条贯穿整个主轴，按整条主轴长度选档；带厚随之决定栏位厚度与横屏卡片列宽。
        var tier = FilmCardGeometry.ResolveTier(portrait ? width : height, portrait);
        // 手机形态的卡片交叉轴两侧各留一份行内间距（8），两档同值：带厚 = 卡片交叉轴长度 + 2 × 8。
        double phoneFilmPad = rowInset;
        double filmBand = (portrait ? FilmCardGeometry.Height(tier) : FilmCardGeometry.Width(tier)) + phoneFilmPad * 2;
        var plain = new EdgeInsets(safe.Left, safe.Top, safe.Right, safe.Bottom);
        // EXIF 块尺寸取共享几何：竖屏横排为带衬底的横排块，横屏竖排为无衬底的纵排列（只剩项目与项距）。
        var enabledExif = _main.ControlVM.EnabledExifItems;
        var (exifWidth, exifHeight) = portrait
            ? ExifBlockGeometry.Size(enabledExif.Count, horizontal: true)
            : ExifBlockGeometry.Size(enabledExif.Count, horizontal: false, bare: true);
        // 生效命令先由共享解析：槽位数量与按钮内容必须同源，横竖切换只改排布方向。
        var phoneCommands = ResolvePhoneCommands();
        SyncPhoneCommands(phoneCommands);
        PhoneLayoutInput Input(EdgeInsets lead, EdgeInsets control) => new(
            Landscape: !portrait,
            NotchOnLeft: _notchOnLeft,
            Width: width,
            Height: height,
            Safe: plain,
            LeadBand: lead,
            ControlBand: control,
            FilmVisible: _main.IsThumbnailViewVisible,
            ControlVisible: _main.IsControlViewVisible,
            ExifVisible: _main.IsExifViewVisible,
            AnalysisVisible: _main.IsAnalysisViewVisible,
            ShowNavigation: _main.Settings.ShowNavigationButtons,
            FilterWidth: button,
            FilmBand: filmBand,
            FilmOuterPad: phoneFilmPad,
            AnalysisCross: 0,
            ExifCount: enabledExif.Count,
            ExifWidth: exifWidth,
            ExifHeight: exifHeight,
            ExifItemSpacing: ExifBlockGeometry.ItemSpacing,
            RatingMinLength: RatingControlGeometry.CompactMinLength,
            ButtonSize: button,
            EdgeMargin: DesignTokens.ShellPhoneEdgeMargin,
            RowInset: rowInset,
            GroupGap: DesignTokens.ShellGlassGroupGap,
            ShowRating: _main.Settings.ShowRating,
            CommandCount: phoneCommands.Length,
            CommandButtonSize: DesignTokens.ShellPhoneCommandSize);

        // 先按系统安全区搭一份输入：贴角带的探测位置只取决于窗口、安全区与显隐（不依赖带本身）。
        var provisional = Input(plain, plain);
        EdgeInsets lead, control;
        string controlOrigin;
        if (portrait)
        {
            // 顶行：贴角带只借左右两侧的适应值，上边仍是系统安全区。整条横带会跨过灵动岛，
            // 左右两半分别探测，按钮各自贴自己那一侧的圆角与显示区。
            double rowTop = PhoneScreenLayout.TopRowY(in provisional);
            var leftProbe = ProbeBand(new CGRect(0, rowTop, width / 2, button),
                UIViewLayoutRegionAdaptivityAxis.Horizontal);
            var rightProbe = ProbeBand(new CGRect(width / 2, rowTop, width / 2, button),
                UIViewLayoutRegionAdaptivityAxis.Horizontal);
            lead = new EdgeInsets(leftProbe.Left, plain.Top, rightProbe.Right, 0);
            // SHELL-08：按底行压入 Home 安全区的产品规则确定探测位置。
            double bottomTop = height - Math.Max(plain.Bottom - rowInset, rowInset) - button;
            var controlProbe = ProbeBand(new CGRect(0, bottomTop, width, button),
                UIViewLayoutRegionAdaptivityAxis.Horizontal);
            control = new EdgeInsets(controlProbe.Left, 0, controlProbe.Right, plain.Bottom);
            controlOrigin = "竖屏底行";
        }
        else
        {
            // 入口合体带：取合体的实际横向范围与窗口全高，上下分别读取安全区与独立圆角适应值。
            double leadingSafe = _notchOnLeft ? plain.Left : plain.Right;
            FilmSide = FilmSideGeometry.Measure(leadingSafe, filmBand, phoneFilmPad, phoneFilmPad, button * 2, rowInset);
            FilmEntryBandFrame = new CGRect(_notchOnLeft ? FilmSide.ContentTrailing - button * 2 : width - FilmSide.ContentTrailing,
                0, button * 2, height);
            var leadSafe = ProbeInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var leadCorner = ProbeCornerInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var (leadTop, leadBottom) = LandscapeBandEdges(leadSafe, leadCorner);
            lead = new EdgeInsets(plain.Left, leadTop, plain.Right, leadBottom);
            // 横屏控制栏：下巴侧对称的安全内缩不是实物遮挡，控制栏不避让；在自身的列宽上取上下带圆角适应值。
            var controlFrame = ControlBandFrame;
            var controlSafe = ProbeInsets(controlFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var controlCorner = ProbeCornerInsets(controlFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var (controlTop, controlBottom) = LandscapeBandEdges(controlSafe, controlCorner);
            control = new EdgeInsets(0, controlTop, 0, controlBottom);
            controlOrigin = "下巴侧控制栏列";
        }
        LogPhoneBands(plain, lead, control, controlOrigin);
        // 分析栏瓦片从安全区前导边起排，主轴长度必须扣掉起点与末端安全区，否则末端瓦片会被屏幕边缘截掉。
        double analysisMain = portrait
            ? Math.Max(1, width - plain.Left - plain.Right)
            : Math.Max(1, height - plain.Top - plain.Bottom);
        bool filmVisible = _main.IsThumbnailViewVisible;
        bool analysisVisible = _main.IsAnalysisViewVisible;
        var input = Input(lead, control) with { AnalysisCross = _analysisPane.CrossSize(analysisMain) };
        _phoneSlotsInput = input;
        var slots = PhoneScreenLayout.Compute(in input);
        _phoneSlots = slots;

        ApplyPhotoFitInsets(slots.PhotoAvoidance);

        // 宽形态专属浮层：筛选控件、控制栏与其背景、文件栏背景、两条分隔线与相似面板。
        _fileBar.Hidden = true;
        _fileDivider.Hidden = true;
        _controlDivider.Hidden = true;
        _controlScroll.Hidden = true;
        _filterBar.Hidden = true;
#if PHOTOVIEWER_DINO
        _similarityPane.Hidden = true;
#endif

        ApplyBarBackground(_phoneTopBar, slots.TopBar);
        ApplyBarBackground(_phoneBottomBar, slots.BottomBar);
        ApplyBarBackground(_phoneLeadingBar, slots.LeadingBar);
        ApplyBarBackground(_toolBackground, slots.TrailingBar);
        if (!portrait && Has(slots.TrailingBar) && !analysisVisible)
        {
            var region = slots.TrailingBar;
            double x = _notchOnLeft ? region.X : region.MaxX - MainScreenLayout.Divider;
            _controlDivider.Frame = new CGRect(x, 0, MainScreenLayout.Divider, height);
            _controlDivider.Hidden = false;
        }

        var filmFrame = ToFrame(slots.Filmstrip);
        if (_filmstrip.Frame != filmFrame) _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
        _filmstrip.Frame = filmFrame;
        _filmstrip.Hidden = !filmVisible;
        if (filmVisible)
        {
            bool axisChanged = _filmstrip.Horizontal != portrait;
            _filmstrip.SetAxis(portrait);
            _filmstrip.SetTier(tier);
            if (axisChanged)
            {
                _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
                _filmstrip.ScrollToCurrent();
            }
        }
        // 胶片条贯穿整个主轴，卡片停在栏位内缘：把「停靠线 − 该档主轴内边距」交给布局当额外的两端主轴留白。
        var padding = slots.FilmstripPadding;
        _filmstrip.SetEdgePadding(
            (portrait ? padding.Left : padding.Top) - FilmCardGeometry.MainLead(tier, portrait),
            (portrait ? padding.Right : padding.Bottom) - FilmCardGeometry.MainTrail(tier, portrait), rowInset);
        // 横屏胶片条从筛选/更多与上下张两组控件下方滚过，由系统滚动边缘效果压暗，不手调模糊；
        // 竖向指示器同步退让到首卡停靠线与可见上下张上缘，竖屏与无上下张时底端不额外退让。
        bool hasBottomNav = filmVisible && Has(slots.Navigation);
        _filmstrip.SetVerticalScrollIndicatorInsets(
            portrait ? 0 : filmVisible ? padding.Top : 0,
            portrait ? 0 : hasBottomNav ? padding.Bottom : 0);
        SetFilmstripEdgeEffects(!portrait && filmVisible, false, hasBottomNav);

        _analysisPane.Frame = ToFrame(slots.Analysis);
        _analysisPane.Hidden = !analysisVisible;
        if (analysisVisible) _analysisPane.Arrange(portrait, analysisMain, portrait ? plain.Left : plain.Top);
        else
        {
            _analysisPane.ClearDetailHighlight();
            HideDetailHighlight();
        }

        // 竖屏使用独立圆按钮；横屏保持同一末端锚点上的两段合体，不随列表显隐迁移。
        bool filterMoreGroup = !portrait && Has(slots.FilterMoreGroup);
        _phoneFilterGlass.Hidden = filterMoreGroup || !Has(slots.Filter);
        _phoneMore.Hidden = filterMoreGroup || !Has(slots.More);
        iOSViewGeometry.SetRectIfNeeded(_phoneFilterGlass, ToFrame(slots.Filter));
        if (!_phoneFilterGlass.Hidden) _phoneFilterGlass.LayoutIfNeeded();
        iOSViewGeometry.SetRectIfNeeded(_phoneMore, ToFrame(slots.More));
        _phoneFilterSegment.Hidden = !filterMoreGroup;
        _phoneMoreSegment.Hidden = !filterMoreGroup;
        _phoneFilterMore.Mirrored = !portrait && !_notchOnLeft;
        // 段的显隐变化不会自动让容器重排，显式登记一次；镜像段序同样在容器内重新计算。
        _phoneFilterMore.SetNeedsLayout();
        _phoneFilterMore.Hidden = !filterMoreGroup;
        iOSViewGeometry.SetRectIfNeeded(_phoneFilterMore, ToFrame(slots.FilterMoreGroup));
        _phoneFilterMore.LayoutIfNeeded();

        _phoneNavigation.Vertical = false;
        _phoneNavigation.Hidden = !Has(slots.Navigation);
        iOSViewGeometry.SetRectIfNeeded(_phoneNavigation, ToFrame(slots.Navigation));
        _phoneNavigation.LayoutIfNeeded();

        _phoneCommands.Vertical = !portrait;
        _phoneCommands.Hidden = !Has(slots.Commands);
        iOSViewGeometry.SetRectIfNeeded(_phoneCommands, ToFrame(slots.Commands));
        _phoneCommands.LayoutIfNeeded();

        // 显示评分关闭时共享几何移除槽位，其余内容按可见分组排布。
        _phoneRating.Horizontal = portrait;
        _phoneRating.Hidden = !Has(slots.Rating) || !_main.Settings.ShowRating;
        iOSViewGeometry.SetRectIfNeeded(_phoneRating, ToFrame(slots.Rating));
        // EXIF：竖屏是顶行中间的带衬底块；横屏是控制栏顶端的无衬底列，只显示放得下的前几项。
        _phoneExif.Horizontal = portrait;
        _phoneExif.Bare = !portrait;
        _phoneExif.VisibleCount = slots.ExifItems;
        _phoneExif.Hidden = !Has(slots.Exif);
        _phoneExif.Frame = ToFrame(slots.Exif);
        _phoneExif.LayoutIfNeeded();
    }

    /// <summary>隐藏全部手机形态浮层（宽形态路径）。</summary>
    private void HidePhoneLayers()
    {
        _phoneTopBar.Hidden = true;
        _phoneBottomBar.Hidden = true;
        _phoneLeadingBar.Hidden = true;
        _toolBackground.Hidden = true;
        _phoneFilterGlass.Hidden = true;
        _phoneMore.Hidden = true;
        _phoneFilterMore.Hidden = true;
        _phoneNavigation.Hidden = true;
        _phoneCommands.Hidden = true;
        _phoneRating.Hidden = true;
        _phoneExif.Hidden = true;
    }

    /// <summary>
    /// 主图适应区（视图坐标）：由主图视图当前尺寸与四边内边距直接算出。
    /// 比 <see cref="iOSPhotoView.FitRect"/> 更早可用——空态或主图尚未完成首轮布局时视口还没有视图尺寸，叠加层仍要能落位。
    /// </summary>
    /// <returns>适应区矩形。</returns>
    private CGRect FitArea()
    {
        var bounds = _photo.Bounds;
        var insets = _photo.FitInsets;
        return new CGRect(
            (double)insets.Left,
            (double)insets.Top,
            Math.Max(0, (double)bounds.Width - (double)insets.Left - (double)insets.Right),
            Math.Max(0, (double)bounds.Height - (double)insets.Top - (double)insets.Bottom));
    }

    /// <summary>UIKit 安全区 → 共享四边值（左、上、右、下）。</summary>
    /// <param name="insets">系统安全区或探针读数。</param>
    /// <returns>共享四边值。</returns>
    private static EdgeInsets RawEdges(UIEdgeInsets insets)
        => new((double)insets.Left, (double)insets.Top, (double)insets.Right, (double)insets.Bottom);

    /// <summary>把形态算出的主图避让交给主图视图；验收缝生效时一律保留缝里的内边距。</summary>
    /// <param name="insets">形态算出的四边避让。</param>
    private void ApplyPhotoFitInsets(EdgeInsets insets)
    {
        _formFitInsets = new UIEdgeInsets(
            (nfloat)insets.Top, (nfloat)insets.Left, (nfloat)insets.Bottom, (nfloat)insets.Right);
        _photo.SetFitInsets(_fitInsetsOverride ?? _formFitInsets);
    }

    /// <summary>栏背景按槽位矩形落位；空矩形表示该栏不出现。</summary>
    /// <param name="view">栏背景视图。</param>
    /// <param name="rect">槽位矩形。</param>
    private void ApplyBarBackground(UIVisualEffectView view, LayoutRect rect)
    {
        bool visible = Has(rect);
        view.Hidden = !visible;
        if (visible) view.Frame = ToFrame(rect);
    }

    /// <summary>槽位矩形是否非空（空槽位宽高为 0）。</summary>
    /// <param name="rect">槽位矩形。</param>
    /// <returns>需要落位时为 true。</returns>
    private static bool Has(LayoutRect rect) => rect.Width > 0 && rect.Height > 0;

    /// <summary>系统深色模糊材质栏背景：不调透明度、圆角或阴影；栏位范围内的触摸不落到照片上。</summary>
    /// <returns>铺满栏位分区的背景视图。</returns>
    private static UIVisualEffectView BarBackground()
        => new(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemMaterialDark));

    /// <summary>手机横屏时刘海在左；<c>LandscapeRight</c> 与无横屏几何（如 iPad 窄窗）都按在左处理。</summary>
    /// <returns>刘海是否在左。</returns>
    private bool ResolveNotchOnLeft()
    {
        var orientation = View?.Window?.WindowScene?.EffectiveGeometry?.InterfaceOrientation ?? UIInterfaceOrientation.Unknown;
        return orientation != UIInterfaceOrientation.LandscapeLeft;
    }

    /// <summary>
    /// 横屏贴角带的窗口缘距离：上缘取「带圆角/刘海适应的安全区域」与「原生边距区域的圆角适应」中的较大者，
    /// 下缘直接取原生圆角适应值。横屏主屏不为底部手势条保留安全区，而 Home 余量与屏幕圆角在安全区里按遮挡并集
    /// （max）合并而不是相加——从安全区读数里减基线、或按阈值判断哪部分是 Home，都会在圆角距离不大于手势条余量时
    /// 把真实圆角避让一并清零。iOS 26 的 <c>marginsLayoutRegionWithCornerAdaptation:</c> 在不从安全区补边距的视图上
    /// 只反映圆角/窗口控件适应，因此两条横屏带的下缘一律取这份独立读数，不论它比手势条余量大还是小。
    /// </summary>
    /// <param name="safeProbe">安全区布局区域给出的带内边距（含刘海、圆角与 Home 指示条）。</param>
    /// <param name="cornerProbe">原生边距布局区域给出的带内边距（只含圆角/窗口控件适应）。</param>
    /// <returns>贴角带的上缘与下缘窗口距离。</returns>
    internal static (double Top, double Bottom) LandscapeBandEdges(UIEdgeInsets safeProbe, UIEdgeInsets cornerProbe)
        => (Math.Max((double)safeProbe.Top, (double)cornerProbe.Top), (double)cornerProbe.Bottom);

    /// <summary>
    /// 探测一条贴边元素带必须保持的<b>绝对舞台缘距离</b>：把探针放进该带的舞台矩形，读它在
    /// <paramref name="axis"/> 轴上的安全区内边距（含圆角、刘海与窗口控件适应），再加上探针自身到各舞台边的距离。
    /// 探针就挂在舞台上，分屏/限宽舞台因此自动按真实舞台边界计算。
    /// </summary>
    /// <param name="frameInStage">探针在舞台坐标中的矩形（取该带实际占据的一行或一列）。</param>
    /// <param name="axis">带的延伸轴：横带取水平适应值，竖列取垂直适应值。</param>
    /// <returns>四边到舞台缘的绝对距离。</returns>
    private EdgeInsets ProbeBand(CGRect frameInStage, UIViewLayoutRegionAdaptivityAxis axis)
    {
        var insets = ProbeInsets(frameInStage, axis);
        var stage = _stage.Bounds;
        return new EdgeInsets(
            (double)frameInStage.X + (double)insets.Left,
            (double)frameInStage.Y + (double)insets.Top,
            (double)stage.Width - (double)frameInStage.GetMaxX() + (double)insets.Right,
            (double)stage.Height - (double)frameInStage.GetMaxY() + (double)insets.Bottom);
    }

    /// <summary>
    /// 把探针放到舞台上的指定矩形，读取带圆角/刘海适应的相对内边距（未换算成舞台缘距离）。
    /// 供元素带探测与验收的「控件完全落在安全区内」核对共用。
    /// </summary>
    /// <param name="frameInStage">探针在舞台坐标中的矩形。</param>
    /// <param name="axis">适应轴。</param>
    /// <returns>相对探针自身的内边距。</returns>
    internal UIEdgeInsets ProbeInsets(CGRect frameInStage, UIViewLayoutRegionAdaptivityAxis axis)
    {
        _bandProbe.Frame = frameInStage;
        _bandProbe.LayoutIfNeeded();
        return _bandProbe.GetEdgeInsets(UIViewLayoutRegion.CreateSafeAreaLayoutRegion(axis));
    }

    /// <summary>
    /// 把圆角探针放到舞台上的指定矩形，读取<b>原生圆角/窗口控件适应</b>的相对内边距：探针边距归零、
    /// 不继承父视图边距、也不从安全区补边距，因此结果不含 Home 指示条与刘海安全区，只含系统对该位置的圆角适应。
    /// 供横屏两条贴角带取独立下缘、以及验收核对原生适应值共用。
    /// </summary>
    /// <param name="frameInStage">探针在舞台坐标中的矩形。</param>
    /// <param name="axis">适应轴。</param>
    /// <returns>相对探针自身的内边距。</returns>
    internal UIEdgeInsets ProbeCornerInsets(CGRect frameInStage, UIViewLayoutRegionAdaptivityAxis axis)
    {
        _cornerProbe.Frame = frameInStage;
        _cornerProbe.LayoutIfNeeded();
        return _cornerProbe.GetEdgeInsets(UIViewLayoutRegion.CreateMarginsLayoutRegion(axis));
    }

    /// <summary>系统安全区与两条贴角带的取值变化时打一行控制台日志，便于核对刘海、圆角与 Home 指示条的避让来源。</summary>
    /// <param name="plain">系统安全区。</param>
    /// <param name="lead">贴角前导带（竖屏顶行 / 横屏刘海侧列）。</param>
    /// <param name="control">控制带（竖屏底行 / 横屏下巴侧控制栏列）。</param>
    /// <param name="controlOrigin">控制带的来源说明。</param>
    private void LogPhoneBands(EdgeInsets plain, EdgeInsets lead, EdgeInsets control, string controlOrigin)
    {
        string summary = FormattableString.Invariant(
            $"safe(T{plain.Top:0.##} L{plain.Left:0.##} B{plain.Bottom:0.##} R{plain.Right:0.##}) lead(T{lead.Top:0.##} L{lead.Left:0.##} B{lead.Bottom:0.##} R{lead.Right:0.##}) control(T{control.Top:0.##} L{control.Left:0.##} B{control.Bottom:0.##} R{control.Right:0.##}) 控制带={controlOrigin}");
        if (string.Equals(summary, _phoneBandSummary, StringComparison.Ordinal)) return;
        _phoneBandSummary = summary;
        Console.WriteLine($"[Native] 手机形态安全区 {summary}");
    }

    /// <summary>
    /// 胶片条的滚动边缘效果（iOS 26 原生）：iPad 宽形态列布局挂顶端筛选胶囊，手机横屏把顶端筛选/更多合体与
    /// 底端上下张登记为滚动边缘元素，卡片从它们下方滚过时由系统给出边缘效果；未启用边隐藏效果并摘下交互对象。
    /// </summary>
    /// <param name="landscape">是否手机横屏且胶片条可见。</param>
    /// <param name="wideColumn">是否显示 iPad 宽形态左侧胶片栏。</param>
    /// <param name="hasBottomNav">手机横屏是否显示上下张合体（决定底端边缘元素与底端效果）。</param>
    private void SetFilmstripEdgeEffects(bool landscape, bool wideColumn, bool hasBottomNav)
    {
        if (!wideColumn) AttachEdgeInteraction(_filterBar, _filmstripTopEdge, false);
        if (!landscape) AttachEdgeInteraction(_phoneFilterMore, _filmstripTopEdge, false);
        if (wideColumn) AttachEdgeInteraction(_filterBar, _filmstripTopEdge, true);
        if (landscape) AttachEdgeInteraction(_phoneFilterMore, _filmstripTopEdge, true);
        AttachEdgeInteraction(_phoneNavigation, _filmstripBottomEdge, landscape && hasBottomNav);
        _filmstrip.ConfigureScrollEdgeEffects(
            topSoft: landscape || wideColumn,
            bottomSoft: landscape && hasBottomNav);
    }

    /// <summary>把滚动边缘交互挂到元素上或摘下（只在状态变化时动视图）。</summary>
    /// <param name="host">元素视图。</param>
    /// <param name="interaction">滚动边缘交互。</param>
    /// <param name="attached">是否应挂接。</param>
    private static void AttachEdgeInteraction(UIView host, IUIInteraction interaction, bool attached)
    {
        bool present = host.Interactions.Contains(interaction);
        if (attached == present) return;
        if (attached) host.AddInteraction(interaction);
        else host.RemoveInteraction(interaction);
    }

    /// <summary>命令的读屏名称：取共享命令表名称与主/次绑定（与桌面悬停提示同一文案）。</summary>
    /// <param name="command">共享命令标识。</param>
    /// <returns>无障碍名称。</returns>
    private string CommandLabel(string command)
    {
        var hotkey = _main.Settings.Hotkeys.FirstOrDefault(item => string.Equals(item.Command, command, StringComparison.Ordinal));
        return hotkey == null
            ? command
            : CommandTooltipText.Format(hotkey.Name,
                hotkey.PrimaryHotkey == null ? null : hotkey.PrimaryHotkeyText,
                hotkey.SecondaryHotkey == null ? null : hotkey.SecondaryHotkeyText);
    }

    /// <summary>建立手机形态的操作控件：单圆筛选/更多、横屏合体、上下张、可选命令组、星级控件（同一玻璃容器内）与 EXIF 块。</summary>
    /// <param name="host">主屏舞台。</param>
    private void BuildPhoneControls(UIView host)
    {
        _phoneFilterGlass = new iOSGlassButtonGroup { SegmentLength = DesignTokens.ShellGlassButtonSize };
        _phoneFilter = _phoneFilterGlass.AddMenu("line.3.horizontal.decrease", Strings.Filter.TitleFilter, centersDismissalPreview: true);
        iOSFilterMenu.Attach(_phoneFilter, _main.FileVM.FilterBar);
        _phoneMore = iOSGlassButtons.RoundMenu("ellipsis", Strings.Filter.TitleMore);
        iOSMenuButton.Pair(_phoneFilter, _phoneMore);
        _phoneMore.Menu = BuildMoreMenu();

        _phoneFilterMore = new iOSGlassButtonGroup();
        _phoneFilterSegment = _phoneFilterMore.AddMenu("line.3.horizontal.decrease", Strings.Filter.TitleFilter);
        iOSFilterMenu.Attach(_phoneFilterSegment, _main.FileVM.FilterBar);
        _phoneMoreSegment = _phoneFilterMore.AddMenu("ellipsis", Strings.Filter.TitleMore);
        iOSMenuButton.Pair(_phoneFilterSegment, _phoneMoreSegment);
        _phoneMoreSegment.Menu = BuildMoreMenu();

        _phoneNavigation = new iOSGlassButtonGroup();
        _phoneNavigation.Add(AppleSymbolNames.ForCommand("Previous")!, CommandLabel("Previous"), () => Execute("Previous"));
        _phoneNavigation.Add(AppleSymbolNames.ForCommand("Next")!, CommandLabel("Next"), () => Execute("Next"));

        _phoneCommands = new iOSPhoneCommandGroup { SegmentLength = DesignTokens.ShellPhoneCommandSize };

        _phoneRating = new iOSRatingControl();
        _phoneExif = new iOSExifBlock(useBarMaterial: true) { Tapped = ShowExifTools };

        // 全部玻璃控件放进同一个玻璃容器：同一取样区域渲染，按压放大时与相邻玻璃按系统液态效果融合。
        // EXIF 块是模糊材质，不进玻璃容器。
        _phoneGlass = new iOSGlassContainer(DesignTokens.ShellGlassContainerSpacing);
        foreach (var view in new UIView[] { _phoneFilterGlass, _phoneMore, _phoneFilterMore, _phoneNavigation, _phoneCommands, _phoneRating })
        {
            view.Hidden = true;
            _phoneGlass.ContentView.AddSubview(view);
        }
        _phoneExif.Hidden = true;
        host.AddSubview(_phoneGlass);
        host.AddSubview(_phoneExif);
        _phoneControlsBuilt = true;
        RefreshPhoneMenus();
        UpdatePhoneExif();
        UpdateCommandStates();
    }

    /// <summary>同步手机筛选入口的读屏值。</summary>
    private void RefreshPhoneMenus()
    {
        if (!_phoneControlsBuilt) return;
        var filter = _main.FileVM.FilterBar;
        iOSFilterMenu.Refresh(_phoneFilter, filter);
        iOSFilterMenu.Refresh(_phoneFilterSegment, filter);
    }

    /// <summary>把控制栏当前的 EXIF 显示项同步到手机形态的 EXIF 块（项数不变只改文本）。</summary>
    private void UpdatePhoneExif()
    {
        if (!_phoneControlsBuilt) return;
        _phoneExif.SetEntries(_main.ControlVM.EnabledExifItems);
    }

    /// <summary>更多菜单：每次弹出时现建主图菜单内容，勾选态为当时状态。</summary>
    /// <returns>只含一个延迟元素的菜单。</returns>
    private UIMenu BuildMoreMenu() => UIMenu.Create(new UIMenuElement[]
    {
        UIDeferredMenuElement.CreateUncached(completion => completion(PhotoMenuItems())),
    });

    /// <summary>TOOLBAR-12：宽形态与手机横竖屏命令图标共用同一启用态；无已显示图像时缩放倍率不参与判定。</summary>
    private void UpdateCommandStates()
    {
        var state = ToolbarCommandState.From(
            _session.Image == null ? null : _photo.PhysicalScale,
            _main.IsAnalysisViewVisible,
            _session.IsEnhanced);
        var accent = iOSColors.FromToken(DesignTokens.ColorToolbarCommandActiveForeground);
        if (_controlsBuilt) _controlBar.ApplyCommandState(state, accent);
        if (_phoneControlsBuilt) _phoneCommands.ApplyCommandState(state, accent);
    }

    /// <summary>手机形态生效命令：勾选顺序经共享 <c>PhoneControlCommands</c> 解析（跳过未勾选项，组合开关开启时跳过独立上下张，最多三项）。</summary>
    /// <returns>生效命令标识，顺序即排布顺序。</returns>
    private string[] ResolvePhoneCommands()
        => PhoneControlCommands.Resolve(
            _main.ControlVM.EnabledControls.Select(hotkey => hotkey.Command),
            _main.Settings.ShowNavigationButtons);

    /// <summary>同步手机可选命令组：按钮按命令复用，读屏名称含实际绑定，无照片时除打开文件外禁用。</summary>
    /// <param name="commands">生效命令标识。</param>
    private void SyncPhoneCommands(IReadOnlyList<string> commands)
    {
        if (!_phoneControlsBuilt) return;
        _phoneCommands.Sync(commands, CommandLabel,
            command => string.Equals(command, "Open", StringComparison.Ordinal) || _main.CurrentFile != null,
            Execute);
        // 新建或换回的命令按钮没有上一轮的前景色：按当前状态补一次（只改内容，不碰几何）。
        UpdateCommandStates();
    }

    /// <summary>摆好主图区的空态提示、错误详情与导航图（设置入口已由长按上下文菜单承担）。</summary>
    private void LayoutOverlays()
    {
        if (!IsViewLoaded) return;
        var fit = FitArea();
        if ((double)fit.Width <= 0 || (double)fit.Height <= 0) return;
        double horizontalMargin = MainScreenLayout.FilterMargin;
        double hintWidth = Math.Max(0, Math.Min(DesignTokens.ImageHintMaxWidth, (double)fit.Width - 2 * DesignTokens.ImageHintInset));
        double hintLeft = (double)fit.X + ((double)fit.Width - hintWidth) / 2;
        double titleHeight = DesignTokens.ImageHintTitleLineHeight;
        double detailY = titleHeight + DesignTokens.ImageHintRowGap;
        double detailHeight = _showsStartHint ? DesignTokens.ImageHintDetailLineHeight
            : Math.Min(52, Math.Max(0, (double)fit.Height - detailY));
        double hintHeight = _hintDetail.Hidden ? titleHeight : detailY + detailHeight;
        double hintTop = (double)fit.Y + ((double)fit.Height - hintHeight) / 2;
        _hintLabel.Frame = new CGRect(hintLeft, hintTop, hintWidth, titleHeight);
        _hintDetail.Frame = new CGRect(hintLeft, hintTop + detailY, hintWidth, detailHeight);
        _enhanceBusy.Frame = new CGRect(
            (double)fit.X + Math.Max(0, ((double)fit.Width - DesignTokens.ImageBusyWidth) / 2),
            (double)fit.Y + Math.Max(0, (double)fit.Height - DesignTokens.ImageBusyHeight - DesignTokens.ImageBusyBottomOffset),
            DesignTokens.ImageBusyWidth, DesignTokens.ImageBusyHeight);
        // STATE-03：最大宽 500，水平居中；药丸可见时整体上移到药丸上方，药丸收起后回到距底 24。
        // STATE-05：文件夹不可用状态叠在最下方，提示条再上移到状态条之上。
        double toastLimit = Math.Max(1, Math.Min(DesignTokens.StatusToastMaxWidth, (double)fit.Width - horizontalMargin * 2));
        var toastSize = _toast.Measure(toastLimit);
        double baseBottom = _enhanceBusy.Hidden
            ? DesignTokens.StatusToastBottomMargin
            : DesignTokens.ImageBusyBottomOffset + DesignTokens.ImageBusyHeight + DesignTokens.StatusToastStackGap;
        var folderSize = _folderUnavailable.Measure(toastLimit);
        _folderUnavailable.Frame = new CGRect(
            (double)fit.X + Math.Max(0, ((double)fit.Width - folderSize.Width) / 2),
            (double)fit.Y + Math.Max(0, (double)fit.Height - folderSize.Height - baseBottom),
            folderSize.Width,
            folderSize.Height);
        double toastBottom = baseBottom
            + (_folderUnavailable.Hidden ? 0 : folderSize.Height + DesignTokens.StatusToastStackGap);
        _toast.Frame = new CGRect((double)fit.X + Math.Max(0, ((double)fit.Width - toastSize.Width) / 2),
            (double)fit.Y + Math.Max(0, (double)fit.Height - toastSize.Height - toastBottom),
            toastSize.Width, toastSize.Height);
        UpdateNavigationIndicator();
    }

    /// <summary>
    /// 导航图（与 Mac 同语义）：非适应态且设置开启时显示在主图区右下角，避开安全区与控制栏/分析栏；
    /// 小图只在展示图引用变化（切图/换档/增强）时用 GPU 小目标渲染重出，可见框与百分比每个视口回调都更新。
    /// </summary>
    /// <remarks>
    /// 指示器逐帧跟随缩放与平移，更新时机几乎总是落在 <see cref="UIScrollView"/> 的
    /// ZoomToRect / SetZoomScale 动画（以及宿主外层 UIView 动画块）里，UIKit 会把这几处
    /// Frame / Hidden / 文本改写当作隐式动画：首次出现从 (0,0) 飞向角落、白框换位置时缓慢位移、
    /// 百分比淡入淡出。它只是同步指示器，不做过渡：CATransaction 关闭本子树图层的隐式动作，
    /// <see cref="UIView.PerformWithoutAnimation"/> 再压住 UIView 级的 frame/hidden 补间，
    /// 并先写好几何再显示。只作用于导航图子树，不改 <see cref="UIView.AnimationsEnabled"/>，
    /// 双击 / Fit / 命令的缩放动画仍由滚动视图照常播放。
    /// </remarks>
    internal void UpdateNavigationIndicator()
    {
        if (!IsViewLoaded) return;
        bool show = _main.Settings.ShowZoomIndicator && !_photo.IsFit && _session.Image != null;
        CATransaction.Begin();
        CATransaction.DisableActions = true;
        try
        {
            UIView.PerformWithoutAnimation(() => ApplyNavigationIndicator(show));
        }
        finally
        {
            CATransaction.Commit();
        }
    }

    /// <summary>写入导航图的几何、小图与百分比；调用方已关闭这一子树的动画。</summary>
    /// <param name="show">是否显示（设置开启、非适应态且有照片）。</param>
    private void ApplyNavigationIndicator(bool show)
    {
        if (!show)
        {
            _navigationHost.Hidden = true;
            return;
        }
        var size = _photo.NavigationSize;
        double width = (double)size.Width, height = (double)size.Height;
        double padding = DesignTokens.NavPadding;
        double hostWidth = width + padding * 2;
        double hostHeight = height + padding * 2 + DesignTokens.NavPercentTopGap + DesignTokens.NavLabelHeight + DesignTokens.NavPercentBottomGap;
        // 导航图贴主图适应区右下角：适应区已扣掉栏位与裸按钮，不再额外避让安全区。
        var fit = FitArea();
        _navigationHost.Frame = new CGRect(
            (double)fit.X + Math.Max(0, (double)fit.Width - hostWidth - DesignTokens.NavMargin),
            (double)fit.Y + Math.Max(0, (double)fit.Height - hostHeight - DesignTokens.NavMargin), hostWidth, hostHeight);
        _navigationImage.Frame = new CGRect(padding, padding, width, height);
        _zoomLabel.Frame = new CGRect(padding, height + padding * 2, width, DesignTokens.NavLabelHeight);
        if (!ReferenceEquals(_navigationSource, _session.Image))
        {
            using var frame = _photo.CaptureLinearFrame(navigation: true);
            using var srgb = ColorEngine.ToSrgb8(frame);
            var previous = _navigationBitmap;
            _navigationBitmap = iOSSymbols.CreateThumbnail(srgb);
            _navigationImage.Image = _navigationBitmap;
            previous?.Dispose();
            _navigationSource = _session.Image;
        }
        var rectangle = _photo.NavigationViewport;
        _navigationFrame.Frame = new CGRect(padding + (double)rectangle.X, padding + (double)rectangle.Y,
            (double)rectangle.Width, (double)rectangle.Height);
        _zoomLabel.Text = $"{_photo.PhysicalScale * 100:0.##}%";
        // 几何与小图都就位后再显示：首次出现的宿主已停在右下角，不会从 (0,0) 补间。
        _navigationHost.Hidden = false;
    }

    /// <summary>
    /// 导航图点按/拖动：白框可拖动定位（IMAGE-06）。按下框内保留抓取偏移，
    /// 按在缩略图其他位置先把框心移到该点；仍经滚动视图位移，视口由回调派生。
    /// </summary>
    /// <param name="recognizer">导航图手势识别器。</param>
    private void OnNavigationPan(UIGestureRecognizer recognizer)
    {
        if (recognizer.State is UIGestureRecognizerState.Cancelled or UIGestureRecognizerState.Failed)
        {
            _navDragging = false;
            return;
        }

        var point = recognizer.LocationInView(_navigationImage);
        var navSize = _photo.NavigationSize;
        bool outside = (double)point.X < 0 || (double)point.Y < 0
            || (double)point.X > (double)navSize.Width || (double)point.Y > (double)navSize.Height;
        // 起手落在百分比标签或宿主内边距：不属于缩略图拖动区域；拖动中越出缩略图则继续按边界夹取。
        bool starting = recognizer is UITapGestureRecognizer || recognizer.State == UIGestureRecognizerState.Began;
        if (outside && starting)
        {
            _navDragging = false;
            return;
        }

        if (recognizer is UITapGestureRecognizer)
        {
            // 点按（UIKit 的 Recognized 与拖动的 Ended 同值，按识别器类型区分）：框外点按把框心移到该点；框内点按保持原位置。
            var tapRect = _photo.NavigationViewport;
            bool tapInside = (double)point.X >= (double)tapRect.X && (double)point.X <= (double)tapRect.X + (double)tapRect.Width
                && (double)point.Y >= (double)tapRect.Y && (double)point.Y <= (double)tapRect.Y + (double)tapRect.Height;
            if (!tapInside)
            {
                _navGrabX = (double)tapRect.Width / 2;
                _navGrabY = (double)tapRect.Height / 2;
                CenterNavigatorAt(point);
            }

            _navDragging = false;
            return;
        }

        if (recognizer.State == UIGestureRecognizerState.Began)
        {
            var rect = _photo.NavigationViewport;
            bool inside = (double)point.X >= (double)rect.X && (double)point.X <= (double)rect.X + (double)rect.Width
                && (double)point.Y >= (double)rect.Y && (double)point.Y <= (double)rect.Y + (double)rect.Height;
            _navGrabX = inside ? (double)point.X - (double)rect.X : (double)rect.Width / 2;
            _navGrabY = inside ? (double)point.Y - (double)rect.Y : (double)rect.Height / 2;
            _navDragging = true;
            if (!inside)
            {
                CenterNavigatorAt(point);
            }

            return;
        }

        if ((recognizer.State is UIGestureRecognizerState.Changed or UIGestureRecognizerState.Ended) && _navDragging)
        {
            CenterNavigatorAt(point);
        }

        if (recognizer.State is UIGestureRecognizerState.Ended)
        {
            _navDragging = false;
        }
    }

    /// <summary>把白框拖到触点位置，并把框心换算成归一化图像点。</summary>
    /// <param name="point">导航图内的触点。</param>
    private void CenterNavigatorAt(CGPoint point)
    {
        var size = _photo.NavigationSize;
        var rect = _photo.NavigationViewport;
        if ((double)size.Width <= 0 || (double)size.Height <= 0 || (double)rect.Width <= 0 || (double)rect.Height <= 0)
        {
            return;
        }

        double left = Math.Clamp((double)point.X - _navGrabX, 0, Math.Max(0, (double)size.Width - (double)rect.Width));
        double top = Math.Clamp((double)point.Y - _navGrabY, 0, Math.Max(0, (double)size.Height - (double)rect.Height));
        _photo.CenterOnNormalizedPoint(
            (left + (double)rect.Width / 2) / (double)size.Width,
            (top + (double)rect.Height / 2) / (double)size.Height);
    }

    /// <summary>共享布局矩形 → UIKit frame。</summary>
    /// <param name="rect">共享布局矩形。</param>
    /// <returns>UIKit frame。</returns>
    private static CGRect ToFrame(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>按共享设置与当前照片重建控制栏（验收与设置回写共用同一入口）。</summary>
    internal void BuildControls()
    {
        // 周期性内存探测会持续改写缓存提示等诊断属性，触发无关的设置通知；输入摘要相同就保持现有控件
        // （就地不重建），否则每次通知都会换掉按钮实例与控制栏滚动位置。
        string signature = ControlSignature();
        if (_controlsBuilt && string.Equals(signature, _controlSignature, StringComparison.Ordinal)) return;
        _controlSignature = signature;
        _controlsBuilt = true;
        _controlBar.Rebuild(_main, Execute, ShowExifTools);
        UpdateCommandStates();
        UpdateRatingControls();
        UpdatePhoneExif();
        Layout();
    }

    /// <summary>
    /// 控制栏内容摘要：Rebuild 实际读取的全部分组、命令、绑定与评分状态。
    /// 只用来判断"是否必须重建"，不参与任何业务状态。
    /// </summary>
    private string ControlSignature()
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(_main.Settings.ShowRating ? '1' : '0');
        // 有无当前照片决定命令按钮的可用态（TOOLBAR-09），必须参与比对。
        builder.Append(_main.CurrentFile == null ? '-' : '+');
        builder.Append('|');
        foreach (var entry in _main.ControlVM.EnabledExifItems)
            builder.Append(entry.DisplayName).Append('=').Append(entry.DisplayValue).Append(';');
        builder.Append('|');
        foreach (var hotkey in _main.ControlVM.EnabledControls)
        {
            builder.Append(hotkey.Command).Append(',').Append(hotkey.Name).Append(',')
                .Append(hotkey.PrimaryHotkeyText).Append('/').Append(hotkey.SecondaryHotkeyText).Append(';');
        }
        return builder.ToString();
    }

    /// <summary>星级写回事件：每次提交在真正落盘前触发（验收按此计数写回次数）。</summary>
    internal event Action<ImageFile, int>? RatingCommitted;

    /// <summary>一次接线：两个星级控件共用写回入口、弹窗入口与同一个弹窗实例。</summary>
    private void WireRatingControls()
    {
        foreach (var control in new[] { _phoneRating, _controlBar.RatingControl })
        {
            control.CommitRequested = OnControlCommit;
            control.PopupRequested = () => OpenControlPopup(control);
            control.Popup = _ratingPopup;
        }
    }

    /// <summary>控件入口的写回（展开态点星、紧凑态弹窗提交、读屏增减共用一个入口）。</summary>
    /// <param name="value">星级。</param>
    private void OnControlCommit(int value)
    {
        if (_main.CurrentFile is not { } file) return;
        _ = RateAsync(file, value);
    }

    /// <summary>星级弹窗的写回入口：整组写入来源，成功后由来源 VM 收起并刷新控件。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="value">星级。</param>
    private async Task CommitPopupAsync(ImageFile file, int value)
    {
        RatingCommitted?.Invoke(file, value);
        if (_main.RatingSources.IsOpen && ReferenceEquals(_main.RatingSources.Target, file))
            await _main.RatingSources.SetRatingAsync(value);
        else
            await _main.SetRatingAsync(file, value);
        UpdateRatingControls();
    }

    /// <summary>把当前照片的评分真值同步到两个星级控件（只刷新显示值，不重建控制栏）。</summary>
    private void UpdateRatingControls()
    {
        var file = _main.CurrentFile;
        int value = Math.Max(0, file?.Rating ?? 0);
        bool conflict = file?.HasRatingConflict ?? false;
        bool enabled = file != null && !_main.FolderVM.IsFolderUnavailable;
        _controlBar.RatingControl.SetState(value, conflict, enabled);
        if (_phoneRating != null) _phoneRating.SetState(value, conflict, enabled);
    }

    /// <summary>控件入口：按形态取展开方向，锚点取控件胶囊（与入口复检用同一矩形）。</summary>
    /// <param name="control">发起入口的星级控件。</param>
    /// <returns>是否打开了弹窗。</returns>
    private bool OpenControlPopup(iOSRatingControl control)
    {
        if (_main.FolderVM.IsFolderUnavailable) return false;
        if (_main.CurrentFile is not { } file) return false;
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft,
            RatingPopupAnchor.Control);
        _ratingPopup.Open(file, control.Capsule, RatingPopupAnchor.Control, direction, horizontalRow: control.Horizontal,
            focusTarget: control);
        return true;
    }

    /// <summary>卡片冲突三角入口：锚点为整张卡片，星排横排，关闭后焦点回到卡片的整卡选择按钮。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="anchor">卡片视图。</param>
    private void OpenCardPopup(ImageFile file, UIView anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable) return;
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft, RatingPopupAnchor.Card);
        _ratingPopup.Open(file, anchor, RatingPopupAnchor.Card, direction, horizontalRow: true,
            focusTarget: anchor is iOSThumbnailCard card ? card.SelectButton : anchor);
    }

    /// <summary>卡片入口所在列表滚动：只关闭卡片锚定的弹窗。</summary>
    private void CloseCardPopup() => _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);

    /// <summary>
    /// 卡片长按（两档共用）：起手打开该卡片的星级弹窗并把同一次触摸延续到弹窗星排上，
    /// 之后的移动、抬手与取消一一转发——抬手提交后由共享真值驱动收起，点按则保持弹窗。
    /// </summary>
    /// <param name="card">发起长按的卡片（弹窗锚点）。</param>
    /// <param name="state">手势状态。</param>
    /// <param name="point">卡片坐标中的触点。</param>
    private void OnCardLongPress(iOSThumbnailCard card, UIGestureRecognizerState state, CGPoint point)
    {
        if (card.BoundFile is not { } file) return;
        switch (state)
        {
            case UIGestureRecognizerState.Began:
                OpenCardPopup(file, card);
                _ratingPopup.BeginExternal(card, point);
                break;
            case UIGestureRecognizerState.Changed:
                _ratingPopup.MoveExternal(card, point);
                break;
            case UIGestureRecognizerState.Ended:
                _ratingPopup.EndExternal(card, point);
                break;
            case UIGestureRecognizerState.Cancelled:
            case UIGestureRecognizerState.Failed:
                _ratingPopup.CancelExternal();
                break;
        }
    }

    private sealed class ControlScrollObserver(iOSNativeRootViewController owner) : UIScrollViewDelegate
    {
        public override void Scrolled(UIScrollView scrollView)
        {
            if (!scrollView.Dragging && !scrollView.Decelerating) return;
            var offset = scrollView.ContentOffset;
            if (offset == owner._lastControlScrollOffset) return;
            owner._lastControlScrollOffset = offset;
            // 控制栏滚动后控件入口会移出原位：只关闭控件锚定的弹窗，卡片入口照常。
            owner._ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Control);
        }
    }

    /// <summary>执行共享命令。</summary>
    /// <param name="command">共享命令标识。</param>
    private void Execute(string command)
    {
        switch (command)
        {
            case "Open": _ = OpenFolderPickerAsync(); break;
            case "Previous": Move(-1); break;
            case "Next": Move(1); break;
            case "Exchange": if (_main.LastFile != null) _main.CurrentFile = _main.LastFile; break;
            case "Fit": _photo.ToggleFit(); break;
            case "ZoomInScale": _photo.ZoomBy(1.25); break;
            case "ZoomOutScale": _photo.ZoomBy(.8); break;
            case "ZoomInPreset": ZoomPreset(1); break;
            case "ZoomOutPreset": ZoomPreset(-1); break;
            case "ToggleAnalysisView": _main.ToggleAnalysisView(); break;
            case "ToggleEnhance": _session.ToggleEnhanced(); break;
            default:
                if (command.StartsWith("SetRating", StringComparison.Ordinal) && int.TryParse(command[9..], out int rating) && _main.CurrentFile != null)
                    _ = RateAsync(_main.CurrentFile, rating);
                break;
        }
    }

    /// <summary>在已筛选列表中翻页；选图后显式定位（[FILM-01] 上一张/下一张），列表端点不环绕。</summary>
    /// <param name="offset">±1 的方向偏移。</param>
    private void Move(int offset) => _main.FileVM.ThumbnailList.MoveCurrent(offset);

    /// <summary>按用户预设选择邻近倍率（IMAGE-04：端点或未命中时不动作）。</summary>
    /// <param name="direction">正数放大、负数缩小。</param>
    private void ZoomPreset(int direction)
    {
        double? target = ZoomPresets.Next(
            _main.Settings.ScalePresets.Select(preset => preset.Value), _photo.PhysicalScale, direction);
        if (target is double value) _photo.ZoomToPhysical(value);
    }

    /// <summary>
    /// 评分写回经共享 XMP/全来源事务；成功与失败都不在这里判"内存值是否等于请求值"
    /// （写入后内存按磁盘真值回填，重算筛选也可能改变当前照片）。失败提示统一由
    /// <see cref="OnRatingWriteFailed"/> 订阅共享 <c>RatingWriteFailed</c> 触发。
    /// </summary>
    /// <param name="file">目标照片。</param>
    /// <param name="rating">星级。</param>
    internal async Task RateAsync(ImageFile file, int rating)
    {
        RatingCommitted?.Invoke(file, rating);
        await _main.SetRatingAsync(file, rating);
        UpdateRatingControls();
    }

    /// <summary>
    /// 共享层报告评分写回失败：用 STATE-03 提示条说明对象与原因。
    /// 共享层只对真实失败（RolledBack / Partial / 异常）发事件，Superseded / Canceled 不发，故这里不做额外过滤。
    /// </summary>
    /// <param name="failure">本次失败的结果、对象与原因。</param>
    private void OnRatingWriteFailed(RatingWriteFailure failure)
        => UiDispatcher.Post(() => ShowToast(StatusMessages.RatingWriteFailed(
            failure.File.Name, failure.Reason, failure.IsPartial)));

    /// <summary>
    /// 显示 STATE-03 提示条（评分/Full 升级/内存提示共用）：新提示替换旧提示并重置 4 s 计时。
    /// </summary>
    /// <param name="message">提示文本。</param>
    internal void ShowToast(string message)
    {
        if (!IsViewLoaded || string.IsNullOrWhiteSpace(message)) return;
        _toast.Show(message);
        LayoutOverlays();
    }

    /// <summary>会话的一次性非阻塞提示（内存压力自动关闭增强）。</summary>
    /// <param name="message">提示文本。</param>
    private void OnSessionNotice(string message) => UiDispatcher.Post(() => ShowToast(message));

    /// <summary>STATE-02：共享层上报的打开失败统一用提示条呈现，不弹模态。</summary>
    /// <param name="message">失败提示正文。</param>
    private void OnOpenFailed(string message) => UiDispatcher.Post(() => ShowToast(message));

    /// <summary>卡片星级按钮写回（[FILM-05] 点星不选择父卡片，改星不切主图）。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="rating">星级。</param>
    private void OnRateRequested(ImageFile file, int rating) => _ = RateAsync(file, rating);

    /// <summary>
    /// 主图区点击：细节预览触控活动绿框时先解除（"点空白清除"）；否则空态时打开文件夹选择器
    /// （与 Mac 空首屏点开文件同义）。
    /// </summary>
    /// <param name="recognizer">点击识别器。</param>
    private void OnPhotoTapped(UITapGestureRecognizer recognizer)
    {
        var point = recognizer.LocationInView(_photoPane);
        // STATE-05：不可用状态条所在区域属于状态提示（含其中的文字按钮），不当作主图点按。
        if (!_folderUnavailable.Hidden && _folderUnavailable.Frame.Contains(point)) return;
        if (FitArea().Contains(point)) TapPhoto();
    }

    /// <summary>主图点按入口（识别器与验收共用）：解除触控活动绿框优先，其次空态打开文件夹。</summary>
    internal void TapPhoto()
    {
        if (_detailVisible || !_detailHighlight.Hidden)
        {
            _analysisPane.ClearDetailHighlight();
            HideDetailHighlight();
            return;
        }
        if (_main.FolderVM.IsStartScreen && _session.Image == null && !_session.IsLoadingVisible
            && string.IsNullOrWhiteSpace(_session.Error)) _ = OpenFolderPickerAsync();
    }

    /// <summary>
    /// 主图上下文菜单（长按 / 辅助点按）：每次弹出时现读共享状态，勾选态与栏位显隐/增强/相似聚类/EXIF 开关一致；
    /// 分享项按当前照片组动态决定直接触发或原生二级菜单。相似聚类只在宽形态 AI 版出现（紧随胶片栏），
    /// EXIF 开关只在手机形态出现（MENU-01）。
    /// </summary>
    /// <returns>菜单构建产物。</returns>
    internal iOSContextMenus.MenuResult BuildPhotoMenu() => iOSContextMenus.Photo(
        _main.IsThumbnailViewVisible, _main.IsControlViewVisible, _main.IsAnalysisViewVisible, _session.IsEnhanced,
        _main.CurrentFile != null,
        () => _ = OpenFolderPickerAsync(), _main.ToggleThumbnailView, _main.ToggleControlView, _main.ToggleAnalysisView,
        () => _session.ToggleEnhanced(), ShowTools, _main.OpenSettingWindow,
        exifVisible: _main.IsExifViewVisible,
        includeExif: _form != ScreenForm.Wide,
        toggleExif: _main.ToggleExifView,
        shareOptions: PhotoShareMenuCatalog.Build(_main.CurrentFile),
        shareAction: SharePhotoOption,
        includeSimilarity: iOSAppCapabilities.HasDino && _form == ScreenForm.Wide,
        similarityVisible: _main.FileVM.FilterBar.IsSimilarityPanelOpen,
        toggleSimilarity: () => _main.FileVM.FilterBar.IsSimilarityPanelOpen = !_main.FileVM.FilterBar.IsSimilarityPanelOpen);

    private CancellationTokenSource? _shareCts;

    private void SharePhotoOption(PhotoShareOption option)
    {
        var previous = _shareCts;
        _shareCts = null;
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
        var cts = new CancellationTokenSource();
        _shareCts = cts;
        UIView? anchor = _form != ScreenForm.Wide
            ? (_phoneControlsBuilt && !_phoneMore.Hidden ? _phoneMore
                : _phoneControlsBuilt && !_phoneFilterMore.Hidden ? _phoneMoreSegment : _photoPane)
            : _filterBar.MoreButton;
        _ = iOSShareService.ShareAsync(this, anchor, option,
            message => _toast.Show(message), cts.Token);
    }

    /// <summary>
    /// 打开/前置原生工具页（主图菜单入口）。
    /// 经共享 <c>OpenToolsWindow</c>：未展示时回到列表首页，已展示时保留当前页（TOOLS-01）。
    /// </summary>
    internal void ShowTools() => _main.OpenToolsWindow();

    /// <summary>
    /// 控制栏 EXIF 信息块入口（[TOOLBAR-06]）：无论工具页是否已展示都明确进入 EXIF 详情，
    /// 无可用 EXIF 时按 [TOOLS-02] 回退工具列表；与主图菜单共用同一个 <see cref="iOSNativeToolsPresenter"/> 实例。
    /// </summary>
    internal void ShowExifTools() => _main.OpenExifToolsWindow();

    /// <summary>适应态横向轻扫翻页：走共享命令表（上一张/下一张），由共享 Move 完成显式定位（[FILM-01]）。</summary>
    /// <param name="direction">-1 上一张、+1 下一张。</param>
    private void OnSwipeRequested(int direction) => Execute(direction < 0 ? "Previous" : "Next");

    /// <summary>
    /// 离散滚轮：按用户鼠标绑定执行命令（与 Mac 的非精确滚轮口径一致）；
    /// 无绑定时留在照片上不动作，触控板连续滚动仍由滚动视图平移。
    /// </summary>
    /// <param name="up">滚轮方向是否向上。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    private void OnWheelScrolled(bool up, ulong modifierFlags)
    {
        if (KeyboardInputBlocked) return;
        var gesture = AppleInputMapping.FromRaw(AppleInputMapping.ScrollWheel, 0, modifierFlags, 0, up ? 1 : -1, false, null, _main.Settings);
        string? command = InputCommandMap.CommandForGesture(gesture, _main.Settings);
        if (!InputCommandMap.IsCommandKnown(command) || !iOSToolbarView.IsCommandAvailable(command!)) return;
        Execute(command!);
    }

    /// <summary>订阅输入控件编辑通知，作为 INPUT-01 的"文本输入获焦"判据。</summary>
    private void SubscribeTextEditing()
    {
        var center = NSNotificationCenter.DefaultCenter;
        _textEditBeginField = center.AddObserver(UITextField.TextDidBeginEditingNotification,
            notification => { if (notification.Object is { } target) _editingTextInputs.Add(target); });
        _textEditBeginView = center.AddObserver(UITextView.TextDidBeginEditingNotification,
            notification => { if (notification.Object is { } target) _editingTextInputs.Add(target); });
        _textEditEndField = center.AddObserver(UITextField.TextDidEndEditingNotification,
            notification => OnTextEditingEnded(notification));
        _textEditEndView = center.AddObserver(UITextView.TextDidEndEditingNotification,
            notification => OnTextEditingEnded(notification));
    }

    /// <summary>文本输入结束：清焦点记录，并在没有模态展示时把键盘焦点还给主屏。</summary>
    /// <param name="notification">结束编辑通知。</param>
    private void OnTextEditingEnded(NSNotification notification)
    {
        if (notification.Object is { } target) _editingTextInputs.Remove(target);
        if (!KeyboardInputBlocked) BecomeFirstResponder();
    }

    /// <summary>按住键的首次延迟计时；到点后转入固定间隔的重复执行。</summary>
    /// <param name="usage">HID usage。</param>
    /// <param name="modifierFlags">按下时的修饰键掩码。</param>
    private void StartKeyRepeat(int usage, ulong modifierFlags)
    {
        StopKeyRepeat();
        _repeatUsage = usage;
        _repeatModifiers = modifierFlags;
        _repeatDelay = NSTimer.CreateScheduledTimer(KeyRepeatDelay, false, _ => StartRepeatTicks());
    }

    /// <summary>启动固定间隔重复：每次重新查共享绑定，设置变化或按键抬起即停。</summary>
    private void StartRepeatTicks()
    {
        _repeatDelay = null;
        if (_repeatUsage < 0) return;
        _repeatTimer = NSTimer.CreateScheduledTimer(KeyRepeatInterval, true, _ =>
        {
            if (_repeatUsage < 0 || !_heldKeys.ContainsKey(_repeatUsage) || KeyboardInputBlocked)
            {
                StopKeyRepeat();
                return;
            }
            // 绑定可能在按住期间被设置页改写：改到不可重复命令时立即停表。
            if (!TryExecuteKey(_repeatUsage, _repeatModifiers, out string? command) || !InputCommandMap.IsRepeatable(command))
                StopKeyRepeat();
        });
    }

    /// <summary>停止重复计时并清空重复目标。</summary>
    private void StopKeyRepeat()
    {
        _repeatDelay?.Invalidate();
        _repeatDelay?.Dispose();
        _repeatDelay = null;
        _repeatTimer?.Invalidate();
        _repeatTimer?.Dispose();
        _repeatTimer = null;
        _repeatUsage = -1;
    }

    /// <summary>清空按住状态与重复计时（系统取消按键、设置回写后绑定可能已变）。</summary>
    private void ClearHeldKeys()
    {
        _heldKeys.Clear();
        StopKeyRepeat();
    }

    /// <summary>原生文件夹选择器 → 共享文件源。</summary>
    internal Task OpenFolderPickerAsync() => _main.FolderVM.OpenFilePickerAsync(pickFolder: true);

    private void OnOpenStateChanged()
    {
        UpdateHint();
        LayoutOverlays();
    }

    /// <summary>STATE-05：共享文件夹可用性变化（UI 线程）→ 会话暂停访问、状态条显隐与评分入口闸门。</summary>
    private void OnFolderAvailabilityChanged() => UpdateFolderAvailability();

    /// <summary>
    /// 同步当前文件夹的可用性：已打开的目录不可用时显示持续的底部状态与「重新打开…」，
    /// 收起星级弹窗并让星级控件进入禁用态；恢复后按共享状态重新显示。
    /// </summary>
    private void UpdateFolderAvailability()
    {
        bool unavailable = _main.FolderVM.IsFolderUnavailable;
        _session.SetStorageUnavailable(unavailable);
        if (!IsViewLoaded) return;
        _folderUnavailable.Hidden = !unavailable;
        if (unavailable) _ratingPopup?.Close();
        UpdateRatingControls();
        LayoutOverlays();
    }

    /// <summary>重新打开当前文件夹：共用文件夹选择器，取消或失败时保留当前快照与状态条。</summary>
    private async Task ReopenCurrentFolderAsync()
    {
        try
        {
            await _main.FolderVM.ReopenFolderAsync();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            if (_automatedValidation) throw new InvalidOperationException(exception.Message);
            ShowToast(StatusMessages.OpenFailed(null, StatusMessages.ReasonFor(exception)));
        }
    }

    /// <summary>文件夹加载完成后刷新计数与列表。</summary>
    private void OnAllFilesChanged() => UiDispatcher.Post(RefreshScreen);

    /// <summary>当前照片变更：切换会话文件、跟踪 EXIF 到达、重建控制栏并刷新提示。</summary>
    /// <param name="sender">事件源（主 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.CurrentFile))
        {
            // 同步登记"取消此刻之前的定位"，让切图后立刻发起的显式定位（上一张/下一张）胜出（[FILM-01/02]）。
            _filmstrip.CancelScrollUpToNow();
            UiDispatcher.Post(() =>
            {
                if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
                _observedFile = _main.CurrentFile;
                if (_observedFile != null) _observedFile.PropertyChanged += OnCurrentFileChanged;
                _ratingPopup?.Close();
                // 切图后细节预览的触控活动/悬停都作废，绿框不得跟着旧裁剪中心留在新照片上。
                HideDetailHighlight();
                if (_sessionStarted) _session.SetFile(_main.CurrentFile?.File);
                BuildControls();
                UpdateHint();
            });
            return;
        }
        if (args.PropertyName is not (nameof(MainViewModel.IsRowLayout) or nameof(MainViewModel.IsThumbnailViewVisible)
            or nameof(MainViewModel.IsControlViewVisible) or nameof(MainViewModel.IsAnalysisViewVisible)
            or nameof(MainViewModel.IsExifViewVisible))) return;
        UiDispatcher.Post(() =>
        {
            _ratingPopup?.Close();
            if (!_main.IsThumbnailViewVisible) _filmstrip.CancelScrollUpToNow();
            if (!_main.IsAnalysisViewVisible)
            {
                _analysisPane.ClearDetailHighlight();
                HideDetailHighlight();
            }
            Layout();
            SaveWindowPreferences();
            // 重新显示胶片栏是显式定位条件（Mac 已登记的增强，iPad 同口径）。
            if (args.PropertyName == nameof(MainViewModel.IsThumbnailViewVisible) && _main.IsThumbnailViewVisible) _filmstrip.ScrollToCurrent();
        });
    }

    /// <summary>当前文件 EXIF/星级就绪后同步对焦点、控制栏与提示。</summary>
    /// <param name="sender">事件源（当前文件）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnCurrentFileChanged(object? sender, PropertyChangedEventArgs args) => UiDispatcher.Post(() =>
    {
        if (!ReferenceEquals(sender, _observedFile)) return;
        if (args.PropertyName == nameof(ImageFile.ExifData))
        {
            UpdateFocusPoint();
            BuildControls();
        }
        // 评分/冲突/来源只刷新星级控件显示值；不再因此重建控制栏。
        if (args.PropertyName is nameof(ImageFile.Rating) or nameof(ImageFile.HasRatingConflict)
            or nameof(ImageFile.RatingSources)) UpdateRatingControls();
    });

    /// <summary>设置影响位：按共享分流重建必要的原生结构，并合并同一快照回写的多次通知。</summary>
    /// <param name="impact">本次设置变化影响的主屏区域。</param>
    private void OnSettingsChanged(SettingsChangeImpact impact) => ApplySettingsChange(impact);

    /// <summary>验收缝：经真实设置 VM 的属性通知注入变化，由共享影响分流决定主屏刷新范围。</summary>
    /// <param name="propertyName">属性名（真实属性或未登记的诊断名）。</param>
    internal void NotifySettingsProperty(string propertyName) => _main.Settings.RaisePropertyChanged(propertyName);

    /// <summary>合并同一轮设置/EXIF 变化产生的影响位，避免重复重建全部原生按钮。</summary>
    /// <param name="impact">本次变化的影响位。</param>
    private void ApplySettingsChange(SettingsChangeImpact impact)
    {
        if (impact == SettingsChangeImpact.None) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => ApplySettingsChange(impact));
            return;
        }
        _pendingSettingsImpact |= impact;
        // 绑定可能已在设置页里改写：按住状态的重复目标立即作废，避免按旧命令继续翻页。
        if ((impact & (SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings)) != 0) ClearHeldKeys();
        if (_refreshPending || !IsViewLoaded) return;
        _refreshPending = true;
        UiDispatcher.Post(FlushSettingsChange);
    }

    /// <summary>
    /// 只做影响范围内的刷新：控制栏由命令/绑定/EXIF/评分变化驱动，胶片卡片只有评分与文件投影变化才重载；
    /// 导航图、分析栏与相似面板只重排几何，筛选条菜单由自身内容摘要保护。
    /// </summary>
    private void FlushSettingsChange()
    {
        _refreshPending = false;
        if (!IsViewLoaded) return;
        var impact = _pendingSettingsImpact;
        _pendingSettingsImpact = SettingsChangeImpact.None;
        if (impact == SettingsChangeImpact.None) return;
        if ((impact & (SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings
            | SettingsChangeImpact.Exif | SettingsChangeImpact.Rating)) != 0) BuildControls();
        if ((impact & (SettingsChangeImpact.Rating | SettingsChangeImpact.FileProjection)) != 0)
        {
            // 星级显隐等卡片绑定依赖设置：重载一次，位置由胶片栏自身约束，不改变用户滚动偏移。
            _filmstrip.ReloadData();
            _filmstrip.Collection.LayoutIfNeeded();
            _ratingPopup.RevalidateAnchor();
        }
        // 筛选条与分区几何一并刷新；文件格式变化也在这里反映到胶片栏。
        if ((impact & (SettingsChangeImpact.Layout | SettingsChangeImpact.FileProjection)) != 0) RefreshScreen();
        else
        {
            Layout();
            _filmstrip.ReportVisibleRange();
        }
#if PHOTOVIEWER_DINO
        _similarityPane.List.LayoutIfNeeded();
#endif
    }

    /// <summary>控制栏自身的热键项变化：绑定改写即排队重建，不在属性通知链内同步刷新。</summary>
    private void RequestControlsRefresh() => ApplySettingsChange(SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings);
    /// <summary>共享控制摘要变化：EXIF 条目只动控制栏，命令显隐与设置同口径（菜单与控制栏）。</summary>
    /// <param name="sender">事件源（控制 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnControlChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_main.ControlVM.EnabledExifItems)) ApplySettingsChange(SettingsChangeImpact.Exif);
        else if (args.PropertyName == nameof(_main.ControlVM.EnabledControls)) ApplySettingsChange(SettingsChangeImpact.Commands);
    }

    /// <summary>列表原子替换后重载胶片栏（不主动居中，[FILM-01]）。</summary>
    /// <param name="sender">事件源（缩略图列表 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnFilesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(_main.FileVM.ThumbnailList.FilteredFiles)) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => OnFilesChanged(sender, args));
            return;
        }
        var currentFiles = _main.FileVM.ThumbnailList.FilteredFiles;
        if (_displayedFiles.Length != currentFiles.Count || !_displayedFiles.SequenceEqual(currentFiles)) _filmstrip.CancelScroll();
        UiDispatcher.Post(() =>
        {
            var files = _main.FileVM.ThumbnailList.FilteredFiles;
            bool sameSequence = _displayedFiles.Length == files.Count && _displayedFiles.SequenceEqual(files);
            _displayedFiles = files.ToArray();
            if (!sameSequence)
            {
                _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
                _filmstrip.ReloadData();
            }
            RefreshScreen();
        });
    }

    /// <summary>筛选状态变化：同步筛选控件（不触发定位）。</summary>
    /// <param name="sender">事件源（筛选条 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnFilterChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(FilterBarViewModel.RatingCounts) or nameof(FilterBarViewModel.AreRatingsLoaded))
        {
            UiDispatcher.Post(RefreshFilterMenus);
            return;
        }
        if (args.PropertyName is nameof(FilterBarViewModel.SortMode) or nameof(FilterBarViewModel.SortOrder)
            or nameof(FilterBarViewModel.SelectedRatingFilters) or nameof(FilterBarViewModel.IsSimilarityPanelOpen))
            UiDispatcher.Post(RefreshScreen);
    }

    /// <summary>
    /// FILTER-04：星级就绪或条件张数变化只刷新三个筛选入口的菜单张数与读屏值，不重排主屏。
    /// 菜单展开期间由 <see cref="iOSFilterMenu.Refresh"/> 原地提交新菜单。
    /// </summary>
    private void RefreshFilterMenus()
    {
        if (!IsViewLoaded) return;
        _filterBar.Refresh();
        RefreshPhoneMenus();
    }

#if PHOTOVIEWER_DINO
    /// <summary>
    /// 相似面板状态变化后重排主屏：行布局面板宽度 = 卡片数 × 卡宽 + 列表内边距 + 描边 + 停靠区宽（SIM-07），
    /// 从胶片栏右侧切出。集合增减或停靠区内容（未提取计数 / 动作区 / 错误文案）变化都必须重算，
    /// 否则面板停在 106 点最小宽、列表区被停靠动作区挤成零宽。
    /// </summary>
    /// <param name="sender">事件源（相似面板 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnSimilarityPanelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(SimilarityPanelViewModel.SimilarItems) or nameof(SimilarityPanelViewModel.HasItems)
            or nameof(SimilarityPanelViewModel.UnindexedCount) or nameof(SimilarityPanelViewModel.ShowActionArea)
            or nameof(SimilarityPanelViewModel.ShowActionAreaError))) return;
        UiDispatcher.Post(() =>
        {
            _ratingPopup.CloseIfAnchoredTo(RatingPopupAnchor.Card);
            Layout();
        });
    }
#endif

    /// <summary>显式定位请求（上一张/下一张、打开文件、外部打开）。</summary>
    private void OnScrollToCurrentRequested() => _filmstrip.ScrollToCurrent();

    /// <summary>刷新筛选控件与手机筛选菜单，并按最新状态重排几何。</summary>
    private void RefreshScreen()
    {
        if (!IsViewLoaded) return;
        _filterBar.Refresh();
        RefreshPhoneMenus();
        Layout();
        _filmstrip.ReportVisibleRange();
    }

    /// <summary>
    /// 细节预览高亮：把命中的细节预览中心/对焦框换算成主图上的 3 点绿框。
    /// 来自触控板 hover 或手指触控活动（两者都经细节预览的 <c>HighlightChanged</c>）。
    /// </summary>
    /// <param name="visible">是否显示绿框。</param>
    /// <param name="u">裁剪中心归一化横坐标。</param>
    /// <param name="v">裁剪中心归一化纵坐标。</param>
    /// <param name="frameWidth">对焦框归一化宽；null 表示用裁剪区。</param>
    /// <param name="frameHeight">对焦框归一化高。</param>
    private void UpdateDetailHighlight(bool visible, double u, double v, double? frameWidth, double? frameHeight)
    {
        _detailU = u;
        _detailV = v;
        _detailFrameWidth = frameWidth;
        _detailFrameHeight = frameHeight;
        _detailVisible = visible;
        ApplyDetailHighlight();
    }

    /// <summary>按当前视口与细节中心重算绿框（缩放/平移、切图与栏位显隐后都调用）。</summary>
    private void ApplyDetailHighlight()
    {
        if (!_detailVisible || !_main.IsAnalysisViewVisible || _session.Image == null)
        {
            _detailHighlight.Hidden = true;
            return;
        }
        double scale = _photo.PointScale;
        double boxWidth, boxHeight;
        if (_detailFrameWidth is { } width && _detailFrameHeight is { } height)
        {
            boxWidth = width * _photo.DisplayWidth * scale;
            boxHeight = height * _photo.DisplayHeight * scale;
        }
        else
        {
            boxWidth = boxHeight = _analysisPane.CropPixels * scale;
        }
        var center = _photo.ViewPoint(_detailU, _detailV);
        _detailHighlight.Frame = new CGRect(center.X - boxWidth / 2, center.Y - boxHeight / 2, boxWidth, boxHeight);
        _detailHighlight.Hidden = false;
    }

    /// <summary>收起主图绿框（分析栏隐藏、切图或点空白时）。</summary>
    private void HideDetailHighlight()
    {
        _detailVisible = false;
        _detailHighlight.Hidden = true;
    }

    /// <summary>细节预览双击：把主图定位到该归一化点并放大到物理 100%。</summary>
    /// <param name="u">归一化横坐标。</param>
    /// <param name="v">归一化纵坐标。</param>
    private void FocusDetailPoint(double u, double v) => _photo.FocusOnPoint(u, v, 1);

    /// <summary>首次有效布局后上报视口，再启动展示会话与压测。</summary>
    private void StartSession()
    {
        if (_sessionStarted || _photo.Bounds.Width < 1 || _photo.Bounds.Height < 1) return;
        _sessionStarted = true;
        ReportViewport();
        _session.SetFile(_main.CurrentFile?.File);
#if DEBUG || PHOTOVIEWER_BENCHMARK
        StressFlipDriver.MaybeStart(_main, _session);
#endif
    }

    /// <summary>会话产物变化：产物直接交 Metal 上传（不建第二份主图缓冲），并刷新空态/加载/错误提示。</summary>
    private void OnSessionChanged()
    {
        UpdateFocusPoint();
        _photo.SetImage(_session.Image, _session.Generation);
        // IMAGE-07：药丸只跟随共享 500ms 门槛后的可见态，避免快速增强闪烁。
        _enhanceBusy.Hidden = !_session.IsEnhancingVisible;
        UpdateCommandStates();
        UpdateHint();
        UpdateFullErrorToast();
        LayoutOverlays();
        ApplyDetailHighlight();
    }

    /// <summary>
    /// IMAGE-03：屏上有代理时 Full 升级失败只给 STATE-03 非阻塞提示，不覆盖"无法打开该图片"；
    /// 同一次失败只提示一次，成功或换文件后重新允许提示。
    /// </summary>
    private void UpdateFullErrorToast()
    {
        if (_session.FullError.Length == 0)
        {
            _lastFullError = string.Empty;
            return;
        }
        if (_session.FullError == _lastFullError) return;
        _lastFullError = _session.FullError;
        ShowToast(_session.FullError);
    }

    /// <summary>EXIF 异步到达后同步对焦位置，避免主图先完成时对焦点仍是空值。</summary>
    private void UpdateFocusPoint()
    {
        var focus = _main.CurrentFile?.ExifData?.SonyFocusPosition;
        _photo.FocusPoint = focus is { ImageWidth: > 0, ImageHeight: > 0 } position
            ? new CGPoint(position.FocusX / (double)position.ImageWidth, position.FocusY / (double)position.ImageHeight) : null;
    }

    /// <summary>
    /// 把主图适应区物理像素与细节需求上报共享会话：代理目标取扣掉栏位避让的适应区（× image.proxy.overscan），
    /// 物理 100% 触发 Full 热替换；随后同步导航图的可见框与百分比（视口变化是唯一驱动源）。
    /// </summary>
    private void ReportViewport()
    {
        double scale = _photo.TraitCollection.DisplayScale;
        _session.UpdateViewport(
            (double)_photo.FitRect.Width * scale,
            (double)_photo.FitRect.Height * scale,
            _photo.NeedsFull || _main.IsAnalysisViewVisible);
        UpdateNavigationIndicator();
        UpdateCommandStates();
    }

    /// <summary>同步空态/加载提示与解码失败详情（Full 升级失败走提示条，不占用此处）。</summary>
    private void UpdateHint()
    {
        var (title, detail) = PhotoHintText.Resolve(
            _main.CurrentFile != null, _session.Error, _session.IsLoadingVisible,
            touch: true, showEmpty: _main.FolderVM.IsStartScreen);
        _showsStartHint = title == PhotoHintText.EmptyProductTitle;
        _hintLabel.Text = title;
        _hintLabel.TextColor = _showsStartHint ? iOSColors.FromToken(DesignTokens.ColorTextPrimary) : UIColor.Label;
        _hintDetail.Lines = _showsStartHint ? 1 : 0;
        _hintDetail.TextColor = _showsStartHint ? iOSColors.FromToken(DesignTokens.ColorTextSecondary) : UIColor.SecondaryLabel;
        if (_showsStartHint)
        {
            var parts = PhotoHintText.EmptyDetailParts(touch: true);
            using var text = new NSMutableAttributedString(detail, new UIStringAttributes
            {
                Font = _hintDetail.Font,
                ForegroundColor = _hintDetail.TextColor,
            });
            using var gap = NSNumber.FromDouble(DesignTokens.ImageHintSeparatorGap);
            int separator = parts.Prefix.Length;
            text.AddAttribute(UIStringAttributeKey.KerningAdjustment, gap, new NSRange(separator - 1, 1 + parts.Separator.Length));
            text.AddAttribute(UIStringAttributeKey.ForegroundColor, iOSColors.FromToken(DesignTokens.ColorTextTertiary),
                new NSRange(separator, parts.Separator.Length));
            _hintDetail.AttributedText = text;
        }
        else
        {
            _hintDetail.Text = detail;
        }
        _hintLabel.Hidden = title.Length == 0;
        _hintDetail.Hidden = detail.Length == 0;
    }

    /// <summary>恢复栏位显隐偏好（验收会话不读写用户偏好）。</summary>
    private void RestoreWindowPreferences()
    {
        if (_automatedValidation) return;
        var defaults = NSUserDefaults.StandardUserDefaults;
        if (defaults["PhotoViewer.Native.ShowFilm"] != null) _main.IsThumbnailViewVisible = defaults.BoolForKey("PhotoViewer.Native.ShowFilm");
        if (defaults["PhotoViewer.Native.ShowControls"] != null) _main.IsControlViewVisible = defaults.BoolForKey("PhotoViewer.Native.ShowControls");
        if (defaults["PhotoViewer.Native.ShowExif"] != null) _main.IsExifViewVisible = defaults.BoolForKey("PhotoViewer.Native.ShowExif");
    }

    /// <summary>保存栏位显隐偏好（验收会话不写用户偏好）。</summary>
    private void SaveWindowPreferences()
    {
        if (_automatedValidation) return;
        var defaults = NSUserDefaults.StandardUserDefaults;
        defaults.SetBool(_main.IsThumbnailViewVisible, "PhotoViewer.Native.ShowFilm");
        defaults.SetBool(_main.IsControlViewVisible, "PhotoViewer.Native.ShowControls");
        defaults.SetBool(_main.IsExifViewVisible, "PhotoViewer.Native.ShowExif");
    }

    /// <summary>
    /// 拖入会话落地：逐项读取文件 URL（不可读项记录后跳过，属不可信外部输入），
    /// 再按一批交共享打开通道——与 openURL / scene 的多 context 同一条链路。
    /// </summary>
    /// <param name="session">系统拖入会话。</param>
    private async Task HandleDropSessionAsync(IUIDropSession session)
    {
        var urls = new List<NSUrl>();
        foreach (var item in session.Items)
        {
            try
            {
                if (await item.ItemProvider.LoadObjectAsync(new ObjCRuntime.Class(typeof(NSUrl))) is NSUrl url) urls.Add(url);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[Native] 拖入项读取失败：{exception.Message}");
            }
        }
        await PublishDroppedUrlsAsync(urls);
    }

    /// <summary>
    /// 把拖入的原生 URL 按一批投递并等待处理完成（验收与 <see cref="HandleDropSessionAsync"/> 共用）。
    /// 一批只取首个可打开目标（OPEN-01），顺序即系统给出的顺序。
    /// </summary>
    /// <param name="urls">文件/文件夹 URL。</param>
    /// <returns>成功投递并处理完成时返回 true。</returns>
    internal Task<bool> PublishDroppedUrlsAsync(IReadOnlyList<NSUrl> urls)
        => _openBridge.PublishAndWaitAsync(urls, OpenRequestSource.DragDrop);

    /// <summary>拖放委托：只接受文件 URL，拖动中给"拷贝"指示，落地后交共享打开路径。</summary>
    private sealed class iOSDropDelegate(iOSNativeRootViewController owner) : UIDropInteractionDelegate
    {
        /// <summary>会话是否携带可读取的文件/文件夹 URL。</summary>
        /// <param name="interaction">拖放交互。</param>
        /// <param name="session">拖入会话。</param>
        /// <returns>可接收时为 true。</returns>
        public override bool CanHandleSession(UIDropInteraction interaction, IUIDropSession session)
            => session.Items.Length > 0 && session.Items.All(item =>
                item.ItemProvider.HasItemConformingTo(UTTypes.FileUrl.Identifier) ||
                item.ItemProvider.CanLoadObject(new ObjCRuntime.Class(typeof(NSUrl))));

        /// <summary>拖动经过主屏时显示拷贝指示，不接受时给禁止态。</summary>
        /// <param name="interaction">拖放交互。</param>
        /// <param name="session">拖入会话。</param>
        /// <returns>系统拖放提案。</returns>
        public override UIDropProposal SessionDidUpdate(UIDropInteraction interaction, IUIDropSession session)
            => new(CanHandleSession(interaction, session) ? UIDropOperation.Copy : UIDropOperation.Forbidden);

        /// <summary>松手落地：读取 URL 并发布到共享外部打开链路。</summary>
        /// <param name="interaction">拖放交互。</param>
        /// <param name="session">拖入会话。</param>
        public override void PerformDrop(UIDropInteraction interaction, IUIDropSession session) => _ = owner.HandleDropSessionAsync(session);
    }
}
