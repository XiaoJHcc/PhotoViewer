using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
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
using Microsoft.Extensions.Logging;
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
internal sealed partial class iOSNativeRootViewController : UIViewController
{
    /// <summary>原生壳诊断日志通道。</summary>
    private static readonly ILogger Logger = AppLog.For<iOSNativeRootViewController>();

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
    /// <summary>卡片抖动浮层：窗口内玻璃胶囊，展示抖动判定标签。</summary>
    private iOSShakePopover _shakePopup = null!;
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
    /// <summary>导航图宿主：非适应态时显示在主图适应区右下角（无边框圆角缩略图 + 同心圆角白框 + 底部叠字）。</summary>
    private readonly iOSNavigationIndicator _navigation = new();
    /// <summary>增强计算中的提示（真机解释器模式下 24MP 档需要约 1–2 秒，必须给可见反馈）。</summary>
    private readonly UILabel _enhanceBusy = new();
    /// <summary>STATE-03 提示条：评分写回失败、Full 升级失败与内存自动关闭增强共用。</summary>
    private readonly iOSStatusToast _toast = new();
    /// <summary>STATE-05 持续的文件夹不可用状态条（文本 + 原生文字按钮）。</summary>
    private readonly iOSFolderUnavailableBar _folderUnavailable = new();
    private string _lastFullError = string.Empty;
    private UIImage? _navigationBitmap;
    private CGSize _navigationBitmapSize;
    private DecodedImage? _navigationSource;
    private bool _navDragging;
    private double _navGrabOffsetX;
    private double _navGrabOffsetY;
    private readonly iOSContextMenuDelegate _photoMenu;
    private readonly UIDropInteraction _drop;
    private readonly HashSet<NSObject> _editingTextInputs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, ulong> _heldKeys = [];
    private readonly ModifierWheelAccumulator _modifierWheel = new();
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
    private IUITraitChangeRegistration? _verticalBarTraitRegistration;
    private IUIInteraction? _hingeInteraction;
    private bool _hasHinge;
    private LayoutRect[] _activeOcclusions = [];
    private bool _phoneControlsBuilt;
    private CGPoint _lastControlScrollOffset;
    /// <summary>控制栏当前内容摘要：输入未变时跳过一次重建，保住按钮身份与控制栏滚动位置。</summary>
    private string _controlSignature = string.Empty;
    private bool _controlsBuilt;

    /// <summary>主图宿主（验收读取视口、抓帧与手势状态）。</summary>
    internal iOSPhotoView Photo => _photo;
    /// <summary>非文本硬件键盘响应者的空输入视图，防止菜单键入选择唤起系统软键盘（SETTINGS-01@ios）。</summary>
    private readonly UIView _emptyInputView = new(CGRect.Empty) { UserInteractionEnabled = false };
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
    /// <summary>当前设备/窗口是否支持宽形态：非手机设备、具备折叠铰链的折叠屏，或当前已处于双轴常规尺寸类别（SHELL-07）。</summary>
    internal bool SupportsWideLayout
        => UIDevice.CurrentDevice.UserInterfaceIdiom != UIUserInterfaceIdiom.Phone
            || _hasHinge
            || (TraitCollection.HorizontalSizeClass == UIUserInterfaceSizeClass.Regular
                && TraitCollection.VerticalSizeClass == UIUserInterfaceSizeClass.Regular);
    /// <summary>系统当前是否启用了侧边垂直栏占位（iOS 27.1+ 折叠屏外屏等）。</summary>
    internal bool HasVerticalBarEdge
        => OperatingSystem.IsIOSVersionAtLeast(27, 1)
            && TraitCollection.VerticalBarEdge != UIVerticalBarEdge.Unspecified;
    /// <summary>最近一次布局读取到的活跃硬件遮挡矩形（舞台坐标，供验收与几何核对共用）。</summary>
    internal LayoutRect[] ActiveOcclusions => _activeOcclusions;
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
    internal CGRect ControlBandFrame
    {
        get
        {
            if (_phoneSlotsInput.Width <= 0 || _phoneSlotsInput.Height <= 0)
                return new CGRect(
                    _notchOnLeft ? (double)_stage.Bounds.Width - ToolRegionGeometry.PhonePadding - DesignTokens.ShellGlassButtonSize : ToolRegionGeometry.PhonePadding,
                    0, DesignTokens.ShellGlassButtonSize, _stage.Bounds.Height);
            double contentWidth = PhoneScreenLayout.ControlContentWidth(in _phoneSlotsInput);
            return new CGRect(
                _notchOnLeft ? _phoneSlotsInput.Width - ToolRegionGeometry.PhonePadding - contentWidth : ToolRegionGeometry.PhonePadding,
                0, contentWidth, _phoneSlotsInput.Height);
        }
    }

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
    /// <summary>导航图控件（验收读取可见性、位置、尺寸与子层）。</summary>
    internal iOSNavigationIndicator NavigationIndicator => _navigation;
    /// <summary>导航图宿主（验收读取可见性、位置与尺寸）。</summary>
    internal UIView NavigationHost => _navigation;
    /// <summary>导航图小图视图（验收核对与导航几何一致的显示尺寸）。</summary>
    internal UIImageView NavigationImageView => _navigation.ImageView;
    /// <summary>导航图可见区域白框视图（验收核对矩形与共享 NavigationViewport 一致）。</summary>
    internal UIView NavigationFrameView => _navigation.ViewportFrameView;
    /// <summary>物理缩放百分比标签（验收核对文本）。</summary>
    internal UILabel ZoomLabel => _navigation.ZoomLabel;
    /// <summary>增强计算中的提示标签（验收核对共享延迟门槛后的可见性）。</summary>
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
        _photo.PreciseModifierWheelHandler = OnPreciseModifierWheel;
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
        _filmstrip.ShakePopupRequested += OpenShakePopup;
        _filmstrip.CardLongPress += OnCardLongPress;
        _filmstrip.RatingAnchorMoved += CloseCardPopup;
#if PHOTOVIEWER_DINO
        _similarityPane.RatingPopupRequested += OpenCardPopup;
        _similarityPane.ShakePopupRequested += OpenShakePopup;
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
        InputAssistantItem.LeadingBarButtonGroups = [];
        InputAssistantItem.TrailingBarButtonGroups = [];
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
        // 细节预览绿框：令牌绿色描边，纯展示、不拦触摸。
        _detailHighlight.UserInteractionEnabled = false;
        _detailHighlight.Layer.BorderColor = iOSColors.FromToken(DesignTokens.ColorAnalysisHighlight).CGColor;
        _detailHighlight.Layer.BorderWidth = (nfloat)DesignTokens.AnalysisHighlightThickness;
        _detailHighlight.Hidden = true;
        _photoPane.AddSubview(_detailHighlight);
        // 导航图（无边框连续圆角缩略图 + 同心圆角白框 + 内部底部等宽倍率数字）：
        // 缩略图来自 GPU 小目标渲染，只在非适应态显示；单指拖动定位（IMAGE-06），双指让位给主图捏合缩放。
        _photoPane.AddSubview(_navigation);
        var navPan = new UIPanGestureRecognizer(OnNavigationPan)
        {
            MinimumNumberOfTouches = 1,
            MaximumNumberOfTouches = 1,
            Delegate = new NavigationGestureDelegate(),
        };
        var navTap = new UITapGestureRecognizer(OnNavigationPan)
        {
            NumberOfTouchesRequired = 1,
        };
        _navigation.AddGestureRecognizer(navPan);
        _navigation.AddGestureRecognizer(navTap);
        // 增强计算提示：开关立即生效、增强图随后替换，这里把等待显式化。
        _enhanceBusy.Text = Strings.Hint.Computing;
        _enhanceBusy.Font = UIFont.SystemFontOfSize((nfloat)DesignTokens.ImageBusyFontSize, UIFontWeight.Medium)!;
        _enhanceBusy.TextColor = iOSColors.FromToken(DesignTokens.ColorStatusToastForeground);
        _enhanceBusy.TextAlignment = UITextAlignment.Center;
        _enhanceBusy.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorImageBusyBackground)
            .ColorWithAlpha((nfloat)DesignTokens.ImageBusySurfaceOpacity);
        _enhanceBusy.Layer.CornerRadius = (nfloat)DesignTokens.ImageBusyCornerRadius;
        _enhanceBusy.ClipsToBounds = true;
        _enhanceBusy.UserInteractionEnabled = false;
        _enhanceBusy.Hidden = true;
        _photoPane.AddSubview(_enhanceBusy);
        // STATE-03：提示条压在主图区底部，纯展示、不接收触摸。
        _photoPane.AddSubview(_toast);
        // STATE-05：文件夹不可用时在适应区底部叠一条持续状态；只有其中的文字按钮接收触摸。
        _folderUnavailable.ReopenRequested += OnFolderReopenRequested;
        _photoPane.AddSubview(_folderUnavailable);
        _photoPane.AddGestureRecognizer(new UITapGestureRecognizer(OnPhotoTapped));
        // 主图上下文菜单：手指长按与触控板/鼠标辅助点按同一入口；滚动/捏合/双击由各自的识别器负责，互不抢占。
        _photoPane.AddInteraction(new UIContextMenuInteraction(_photoMenu));
        SubscribeTextEditing();
        _fileDivider.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorDivider);
        _controlDivider.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorDivider);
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
        // 星级弹窗与抖动浮层挂在根视图上（不进入舞台）：玻璃面板与全窗拦截层浮在所有主屏内容之上。
        _ratingPopup = new iOSRatingPopup(_main, root, CommitPopupAsync);
        _shakePopup = new iOSShakePopover(root);
        WireRatingControls();
        // 尺寸类别变化（旋转、Split View、Stage Manager）走系统特性登记；普通窗口尺寸变化由 bounds 布局覆盖。
        var traitRegistration = root.RegisterForTraitChanges<UITraitHorizontalSizeClass, UITraitVerticalSizeClass>(
            (_, _) => View?.SetNeedsLayout());
        _traitRegistration = traitRegistration;
        if (OperatingSystem.IsIOSVersionAtLeast(27, 1))
        {
            AttachFoldableObservers(root);
        }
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

    [System.Runtime.Versioning.SupportedOSPlatform("ios27.1")]
    private void AttachFoldableObservers(UIView root)
    {
        _verticalBarTraitRegistration = root.RegisterForTraitChanges(
            UITraitCollection.SystemTraitsAffectingVerticalBarEdge,
            (_, _) => View?.SetNeedsLayout());
        var hingeInteraction = new UIHingeInteraction((_, update) =>
        {
            bool hasHinge = OperatingSystem.IsIOSVersionAtLeast(27, 1) && update.Hinge != null;
            if (_hasHinge == hasHinge) return;
            _hasHinge = hasHinge;
            View?.SetNeedsLayout();
        });
        root.AddInteraction(hingeInteraction);
        _hingeInteraction = hingeInteraction;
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
    /// 主屏仅接收硬件键盘事件，不提供文本编辑：返回零尺寸空输入视图，防止系统上下文菜单的键入选择
    /// 在筛选/更多或主图菜单弹出时唤起屏幕软键盘（SETTINGS-01@ios）。
    /// </summary>
    public override UIView InputView => _emptyInputView;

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
            _photo.PreciseModifierWheelHandler = null;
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
            _filmstrip.ShakePopupRequested -= OpenShakePopup;
            _filmstrip.CardLongPress -= OnCardLongPress;
            _filmstrip.RatingAnchorMoved -= CloseCardPopup;
#if PHOTOVIEWER_DINO
            _similarityPane.RatingPopupRequested -= OpenCardPopup;
            _similarityPane.ShakePopupRequested -= OpenShakePopup;
            _similarityPane.CardLongPress -= OnCardLongPress;
            _similarityPane.RatingAnchorMoved -= CloseCardPopup;
#endif
            _main.RatingWriteFailedDetailed -= OnRatingWriteFailed;
        _main.RatingNotice -= OnOpenFailed;
            _ratingPopup.Dispose();
            _shakePopup?.Dispose();
            _traitRegistration = null;
            _verticalBarTraitRegistration = null;
            if (_hingeInteraction != null)
            {
                ViewIfLoaded?.RemoveInteraction(_hingeInteraction);
                _hingeInteraction = null;
            }
            _photo.ViewportChanged -= ApplyDetailHighlight;
            if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
            ClearHeldKeys();
            _folderUnavailable.ReopenRequested -= OnFolderReopenRequested;
            _navigationBitmap?.Dispose();
            _navigationBitmap = null;
            _navigationSource = null;
            var center = NSNotificationCenter.DefaultCenter;
            if (_textEditBeginField != null) center.RemoveObserver(_textEditBeginField);
            if (_textEditBeginView != null) center.RemoveObserver(_textEditBeginView);
            if (_textEditEndField != null) center.RemoveObserver(_textEditEndField);
            if (_textEditEndView != null) center.RemoveObserver(_textEditEndView);
            _textEditBeginField = _textEditBeginView = _textEditEndField = _textEditEndView = null;
            _controlBar.Dispose();
            _filterBar.Dispose();
            _filmstrip.Dispose();
            _navigation.Dispose();
            _analysisPane.Dispose();
#if PHOTOVIEWER_DINO
            _similarityPane.Dispose();
#endif
            _photo.Dispose();
            _detailHighlight.Dispose();
            _hintLabel.Dispose();
            _hintDetail.Dispose();
            _enhanceBusy.Dispose();
            _toast.Dispose();
            _folderUnavailable.Dispose();
            _phoneFilter?.Dispose();
            _phoneMore?.Dispose();
            _phoneFilterSegment?.Dispose();
            _phoneMoreSegment?.Dispose();
            _phoneFilterGlass?.Dispose();
            _phoneFilterMore?.Dispose();
            _phoneNavigation?.Dispose();
            _phoneCommands?.Dispose();
            _phoneRating?.Dispose();
            _phoneExif?.Dispose();
            _phoneGlass?.Dispose();
            _photoPane.Dispose();
            _emptyInputView.Dispose();
            _session.Dispose();
        }
        base.Dispose(disposing);
    }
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
        builder.Append(StringCatalog.CurrentLocale).Append('|');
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
        if (unavailable)
        {
            _ratingPopup?.Close();
            _shakePopup?.Close();
        }
        UpdateRatingControls();
        LayoutOverlays();
    }

    private void OnFolderReopenRequested() => _ = ReopenCurrentFolderAsync();

    /// <summary>重新打开当前文件夹：共用文件夹选择器，取消或失败时保留当前快照与状态条。</summary>
    private async Task ReopenCurrentFolderAsync()
    {
        try
        {
            await _main.FolderVM.ReopenFolderAsync();
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "重新打开当前文件夹失败");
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
            _modifierWheel.Reset();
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
        // 评分/冲突/来源只刷新星级控件显示值，不因此重建控制栏。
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
            | SettingsChangeImpact.Exif | SettingsChangeImpact.Rating | SettingsChangeImpact.Localization)) != 0) BuildControls();
        if ((impact & SettingsChangeImpact.Localization) != 0)
        {
            _enhanceBusy.Text = Strings.Hint.Computing;
            _folderUnavailable.RefreshLocalization();
            _analysisPane.RefreshLocalization();
            if (_phoneFilter != null) _phoneFilter.AccessibilityLabel = Strings.Filter.TitleFilter;
            if (_phoneMore != null) _phoneMore.AccessibilityLabel = Strings.Filter.TitleMore;
            if (_phoneFilterSegment != null) _phoneFilterSegment.AccessibilityLabel = Strings.Filter.TitleFilter;
            if (_phoneMoreSegment != null) _phoneMoreSegment.AccessibilityLabel = Strings.Filter.TitleMore;
            UpdateHint();
#if PHOTOVIEWER_DINO
            _similarityPane.RefreshLocalization();
#endif
        }
        if ((impact & (SettingsChangeImpact.Rating | SettingsChangeImpact.FileProjection | SettingsChangeImpact.Localization)) != 0)
        {
            // 星级显隐等卡片绑定依赖设置：重载一次，位置由胶片栏自身约束，不改变用户滚动偏移。
            _filmstrip.ReloadData();
            _filmstrip.Collection.LayoutIfNeeded();
            _ratingPopup.RevalidateAnchor();
        }
        // 筛选条与分区几何一并刷新；文件格式变化也在这里反映到胶片栏。
        if ((impact & (SettingsChangeImpact.Layout | SettingsChangeImpact.FileProjection | SettingsChangeImpact.Localization)) != 0) RefreshScreen();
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
                _shakePopup?.Close();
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
    /// 否则面板停在最小宽、列表区被停靠动作区挤成零宽。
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
            _shakePopup?.Close();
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
        // IMAGE-07：药丸只跟随共享延迟门槛后的可见态，避免快速增强闪烁。
        _enhanceBusy.Hidden = !_session.IsEnhancingVisible;
        UpdateCommandStates();
        UpdateHint();
        UpdateFullErrorToast();
        LayoutOverlays();
        ApplyDetailHighlight();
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
}
