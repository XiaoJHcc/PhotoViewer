using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics.Drawables;
using Android.Graphics;
using Android.OS;
using Android.Text.Style;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using Microsoft.Extensions.Logging;
using PhotoViewer.Android.Backdrop;
using PhotoViewer.Android.Core;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 原生主屏根视图：按共享 <see cref="ScreenFormResolver"/> 分宽形态与手机形态。
/// 宽形态的分区交给共享 <see cref="ShellPaneLayout"/>（本端只提供真实安全区与各栏主轴长度）；
/// 手机形态的槽位全部由共享 <see cref="PhoneScreenLayout"/> 给出（竖屏顶行/分析/胶片/底行，
/// 横屏刘海侧列/分析/控制列）。主图视图在所有形态下铺满窗口，照片落在
/// <see cref="PhotoViewport.SetFitInsets"/> 给出的适应区内，放大后可越过栏缘。
/// 取样链路逐层嵌套：根视图 → 屏幕层 → 场景层 → 照片层。照片层录主图供栏底、带衬底 EXIF 与
/// 栏底与带衬底 EXIF 取样（SHELL-12@android），玻璃控件层改从场景层取样，窗口内弹层在屏幕层之外。
/// </summary>
internal sealed partial class AndroidNativeRootView : FrameLayout, ICardRatingPopupHost
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidNativeRootView));

    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session;
    private readonly AndroidPhotoView _photo;
    private readonly FrameLayout _photoPane;
    private readonly LayerBackdropLayout _screenLayer;
    private readonly LayerBackdropLayout _sceneLayer;
    private readonly LayerBackdropLayout _photoLayer;
    private readonly AndroidGlassControlLayer _glassLayer;
    private readonly AndroidPhotoMaterial _photoMaterial;
    private readonly AndroidBarScrim _fileBar;
    private readonly View _fileDivider;
    private readonly AndroidBarScrim _controlBackground;
    private readonly View _controlDivider;
    private readonly AndroidFilterBar _filterBar;
    private readonly AndroidFilmstripView _filmstrip;
    private readonly AndroidFilmstripEdgeBlur _filmstripTopEdgeBlur;
    private readonly AndroidFilmstripEdgeBlur _filmstripBottomEdgeBlur;
    private readonly AndroidControlBar _controlBar;
    private readonly AndroidControlBarScrollHost _controlScrollHost;
    private readonly AndroidAnalysisHost _analysisHost;
    private readonly AnalysisPresenter _analysisPresenter;
    private readonly AndroidAnalysisPanel _analysisPane;
#if PHOTOVIEWER_DINO
    private readonly AndroidSimilarityPanel _similarityPane;
#endif
    private readonly AndroidRatingPopup _ratingPopup;
    private readonly AndroidShakePopup _shakePopup;
    private readonly AndroidGlassPopupLayer _popupLayer;
    private readonly View _detailHighlight;
    private LayoutRect _detailRect;
    private bool _detailVisible;
    private int _statusToken;
    private bool _navigationShown;
    private readonly TextView _hintLabel;
    private readonly TextView _hintDetail;
    private readonly TextView _enhanceBusy;
    private readonly TextView _statusLabel;
    private readonly LinearLayout _folderStatus;
    private readonly TextView _folderStatusLabel;
    private readonly TextView _folderReopenButton;
    private LayoutRect _statusRect;
    private LayoutRect _folderStatusRect;
    private bool _folderUnavailable;
    private readonly AndroidNavigationOverlay _navigation;
    // 手机形态槽位：栏背景、筛选/更多、上下张、星级、可选命令组与 EXIF 块。
    private readonly AndroidBarScrim _phoneTopBar;
    private readonly AndroidBarScrim _phoneBottomBar;
    private readonly AndroidBarScrim _phoneLeadingBar;
    private readonly AndroidBarScrim _phoneTrailingBar;
    private readonly AndroidGlassButton _phoneMoreButton;
    private readonly AndroidGlassCombo _phoneNavigation;
    private readonly AndroidGlassCombo _phoneCommands;
    private readonly AndroidRatingControl _phoneRating;
    private readonly AndroidExifBlock _phoneExif;
    private AndroidGlassPopupSession? _photoMenu;
    private readonly List<(string Text, bool Checked, bool Enabled, string Icon)> _photoMenuItems = [];
    private CancellationTokenSource? _shareCts;
    private AndroidWindowInsets _windowInsets;
    private AndroidInsets _insets;
    private AndroidPaneFrames _panes;
    private ScreenForm _form = ScreenForm.Wide;
    private PhoneLayout _phoneSlots;
    private PhoneLayoutInput _phoneSlotsInput;
    private AndroidScreenForm.Metrics _formMetrics;
    private int _formMetricsWidth = -1;
    private int _formMetricsHeight = -1;
    private double _formMetricsDensity = -1;
    private bool _notchOnLeft = true;
    private EdgeInsets _fitInsets;
    private ImageFile? _observedFile;
    private ImageFile[] _displayedFiles = [];
    private DecodedImage? _navigationSource;
    private Bitmap? _navigationBitmap;
    private (double Width, double Height) _navigationSize;
    private int _navigationToken;
    private string _lastFullError = string.Empty;
    private bool _photoReady;
    private bool _startPending;
    private bool _layingOut;
    private int _layoutWidth = -1;
    private int _layoutHeight = -1;
    private bool _disposed;

    /// <summary>主图宿主（验收读取视口/手势状态）。</summary>
    internal AndroidPhotoView Photo => _photo;
    /// <summary>胶片栏（验收读取卡片与偏移）。</summary>
    internal AndroidFilmstripView Filmstrip => _filmstrip;
    /// <summary>胶片栏顶部边缘渐糊（验收读取显隐与几何）。</summary>
    internal AndroidFilmstripEdgeBlur FilmstripTopEdgeBlur => _filmstripTopEdgeBlur;
    /// <summary>胶片栏底部边缘渐糊（验收读取显隐与几何）。</summary>
    internal AndroidFilmstripEdgeBlur FilmstripBottomEdgeBlur => _filmstripBottomEdgeBlur;
    /// <summary>控制栏（验收读取分组与命令）。</summary>
    internal AndroidControlBar ControlBar => _controlBar;
    /// <summary>控制栏滚动宿主（验收读取文档尺寸与滚动范围）。</summary>
    internal AndroidControlBarScrollHost ControlScrollHostForChecks => _controlScrollHost;
    /// <summary>筛选控件（验收读取几何）。</summary>
    internal AndroidFilterBar FilterBar => _filterBar;
    /// <summary>最近一次布局算出的分区矩形（dp；手机形态为空栏位 + 适应区分区）。</summary>
    internal AndroidPaneFrames Panes => _panes;
    /// <summary>导航图宿主。</summary>
    internal AndroidNavigationOverlay Navigation => _navigation;
    /// <summary>空态提示所在的主图分区。</summary>
    internal FrameLayout PhotoPane => _photoPane;
    /// <summary>屏幕层录制容器（验收读取：根视图→屏幕层→场景层结构）。</summary>
    internal LayerBackdropLayout ScreenLayer => _screenLayer;
    /// <summary>场景层录制容器（玻璃控件层的唯一取样源）。</summary>
    internal LayerBackdropLayout SceneLayer => _sceneLayer;
    /// <summary>照片层录制容器（验收读取：取样源身份与录制状态）。</summary>
    internal LayerBackdropLayout PhotoLayer => _photoLayer;
    /// <summary>主屏玻璃控件绘制层（验收读取：锚点、配方与状态快照）。</summary>
    internal AndroidGlassControlLayer GlassControlLayer => _glassLayer;
    /// <summary>共享照片层材质（验收读取：分级、配方、效果快照、取样源与绘制计数）。</summary>
    internal AndroidPhotoMaterial PhotoMaterial => _photoMaterial;
    /// <summary>当前布局安全区（dp）；横屏已忽略手势导航条底部。</summary>
    internal AndroidInsets SafeInsets => _insets;
    /// <summary>最近一次收到的原始窗口 Insets（dp，验收用：核对旋转后由原始值重新派生）。</summary>
    internal AndroidWindowInsets WindowInsetsForChecks => _windowInsets;
    /// <summary>当前主屏形态（验收读取）。</summary>
    internal ScreenForm Form => _form;
    /// <summary>最近一次形态判定输入（窗口 dp、尺寸类别、手机设备标记）。</summary>
    internal AndroidScreenForm.Metrics FormMetrics => _formMetrics;
    /// <summary>手机形态槽位结果（非手机形态时为零值）。</summary>
    internal PhoneLayout PhoneSlots => _phoneSlots;
    /// <summary>手机形态槽位输入（验收逐项核对开关与尺寸来源）。</summary>
    internal PhoneLayoutInput PhoneSlotsInput => _phoneSlotsInput;
    /// <summary>手机横屏刘海是否在左。</summary>
    internal bool NotchOnLeft => _notchOnLeft;
    /// <summary>主图适应区四边内边距（dp）。</summary>
    internal EdgeInsets FitInsets => _fitInsets;
    /// <summary>手机竖屏「更多」按钮（验收读取矩形）。</summary>
    internal AndroidGlassButton PhoneMoreButton => _phoneMoreButton;
    /// <summary>手机上下张合体。</summary>
    internal AndroidGlassCombo PhoneNavigation => _phoneNavigation;
    /// <summary>手机可选命令组（按设置生效顺序的 1–3 段独立按钮）。</summary>
    internal AndroidGlassCombo PhoneCommands => _phoneCommands;
    /// <summary>手机星级控件。</summary>
    internal AndroidRatingControl PhoneRating => _phoneRating;
    /// <summary>手机 EXIF 块。</summary>
    internal AndroidExifBlock PhoneExif => _phoneExif;
    /// <summary>分析栏（验收读取瓦片/可见性）。</summary>
    internal AndroidAnalysisPanel AnalysisPane => _analysisPane;
#if PHOTOVIEWER_DINO
    /// <summary>相似聚类面板（验收读取可见性/列表）。</summary>
    internal AndroidSimilarityPanel SimilarityPane => _similarityPane;
#endif
    /// <summary>星级弹窗（验收读取方向/锚点/条目）。</summary>
    internal AndroidRatingPopup RatingPopup => _ratingPopup;
    /// <summary>窗口内弹层宿主（验收读取面板实例、模态与出入场；产品路径只经入口使用）。</summary>
    internal AndroidGlassPopupLayer PopupLayer => _popupLayer;
    /// <summary>当前是否有窗口内弹层（菜单、筛选下拉或星级弹窗）打开。</summary>
    internal bool IsGlassPopupOpen => _popupLayer.IsOpen;
    /// <summary>活动细节绿框视图。</summary>
    internal View DetailHighlightView => _detailHighlight;
    /// <summary>主图细节绿框当前是否可见（验收读取活动目标联动）。</summary>
    internal bool DetailFrameVisible => _detailVisible;
    /// <summary>共享分析编排（验收读取准星）。</summary>
    internal AnalysisPresenter AnalysisPresenterForChecks => _analysisPresenter;
    /// <summary>分析宿主（验收用：订阅 HostChanged 核对纯平移零通知、真实内容变化有通知）。</summary>
    internal AndroidAnalysisHost AnalysisHostForChecks => _analysisHost;
    /// <summary>状态提示条正文（验收用）。</summary>
    internal string? StatusTextForChecks => _statusLabel.Text;
    /// <summary>状态提示条是否可见（验收用）。</summary>
    internal bool StatusVisibleForChecks => _statusLabel.Visibility == ViewStates.Visible;
    /// <summary>短提示条矩形（dp，验收用：核对叠放顺序）。</summary>
    internal LayoutRect StatusRectForChecks => _statusRect;
    /// <summary>STATE-05 持续状态是否可见（验收用）。</summary>
    internal bool FolderStatusVisibleForChecks => _folderStatus.Visibility == ViewStates.Visible;
    /// <summary>STATE-05 持续状态正文（验收用）。</summary>
    internal string? FolderStatusTextForChecks => _folderStatusLabel.Text;
    /// <summary>STATE-05 文字按钮文案（验收用）。</summary>
    internal string? FolderReopenTextForChecks => _folderReopenButton.Text;
    /// <summary>STATE-05 文字按钮是否可点按且可被读屏聚焦（验收用）。</summary>
    internal bool FolderReopenClickableForChecks => _folderReopenButton.Clickable && _folderReopenButton.Focusable;
    /// <summary>STATE-05 持续状态外框是否不接收焦点（验收用：呈现时不抢焦点）。</summary>
    internal bool FolderStatusContainerFocusableForChecks => _folderStatus.Focusable;
    /// <summary>STATE-05 持续状态矩形（dp，验收用）。</summary>
    internal LayoutRect FolderStatusRectForChecks => _folderStatusRect;
    /// <summary>当前形态下实际生效的评分输入是否可用（验收用）。</summary>
    internal bool RatingInputEnabledForChecks => _form == ScreenForm.Wide
        ? _controlBar.RatingInputEnabledForChecks
        : _phoneRating.EnabledForChecks;
    /// <summary>主屏栏底（验收读取实际色层）：宽形态文件栏/工具区与手机四侧栏底。</summary>
    internal IReadOnlyList<(string Name, AndroidBarScrim Bar)> BarScrimsForChecks =>
    [
        ("fileBar", _fileBar), ("controlBackground", _controlBackground),
        ("phoneTop", _phoneTopBar), ("phoneBottom", _phoneBottomBar),
        ("phoneLeading", _phoneLeadingBar), ("phoneTrailing", _phoneTrailingBar),
    ];
    /// <summary>最近一次主图菜单构建出的项（文本/勾选/可用/实际绘制的图标字形，验收用只读快照；产品路径不读取）。</summary>
    internal IReadOnlyList<(string Text, bool Checked, bool Enabled, string Icon)> PhotoMenuItemsForChecks => _photoMenuItems;

    /// <summary>收起状态提示条并作废在途自动隐藏（验收用，避免上一条提示冒充本次结果）。</summary>
    internal void ResetStatusForChecks()
    {
        _statusToken++;
        _statusLabel.Visibility = ViewStates.Gone;
        RequestLayout();
    }

    /// <summary>建立主屏视图树并接线共享 VM 与会话。</summary>
    /// <param name="activity">宿主 Activity。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="session">展示加载会话。</param>
    public AndroidNativeRootView(Activity activity, MainViewModel main, PhotoLoadSession session) : base(activity)
    {
        _main = main;
        _session = session;
        // SHELL-04：栏位显隐从平台偏好恢复（分析栏仍为会话态；手机形态 EXIF 开关同一存储、默认开）。
        _main.IsThumbnailViewVisible = AndroidShellPreferences.LoadShowFilm();
        _main.IsControlViewVisible = AndroidShellPreferences.LoadShowControls();
        _main.IsExifViewVisible = AndroidShellPreferences.LoadShowExif();
        SetBackgroundColor(AndroidUiTheme.Background);
        SetClipChildren(true);

        _photoPane = new FrameLayout(activity);
        _photoPane.SetClipChildren(true);
        _photoPane.SetBackgroundColor(AndroidUiTheme.PhotoBackground);
        _photo = new AndroidPhotoView(activity);
        _main.FitToViewRequested += OnFitToViewRequested;
        _photoPane.AddView(_photo, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        // SHELL-12@android：照片层录主图（TextureView）的 RenderNode，铺满窗口、在场景层最底层；
        // 栏底、带衬底 EXIF 与玻璃控件层都从这一层取样，栏内容与取样方都不进这一层（上游取样规则）。
        _photoLayer = new LayerBackdropLayout(activity);
        _photoLayer.SetClipChildren(true);
        _photoLayer.AddView(_photoPane, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        // 取样层级：根视图 → 屏幕层 → 场景层 → 照片层。主屏现有内容与照片都进场景层；
        // 玻璃控件层在屏幕层内、场景层之后，只从场景层取样；弹层宿主仍在屏幕层之外的根视图最上层。
        _sceneLayer = new LayerBackdropLayout(activity);
        _sceneLayer.SetClipChildren(true);
        _sceneLayer.RecordsBackdrop = BackdropCapabilities.IsRenderEffectSupported;
        _sceneLayer.AddView(_photoLayer, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        _screenLayer = new LayerBackdropLayout(activity);
        _screenLayer.SetClipChildren(true);
        _screenLayer.RecordsBackdrop = BackdropCapabilities.IsRenderEffectSupported;
        _screenLayer.AddView(_sceneLayer, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        AddView(_screenLayer, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        // FILM-07：窗口内边缘渐糊取样场景层，必须位于场景层之后、玻璃控件层之前；
        // 自身不在场景层取样子树内，列表/筛选与上下张仍绘制在其上层。
        _filmstripTopEdgeBlur = new AndroidFilmstripEdgeBlur(activity, _sceneLayer, fromBottom: false);
        _screenLayer.AddView(_filmstripTopEdgeBlur,
            new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        _filmstripBottomEdgeBlur = new AndroidFilmstripEdgeBlur(activity, _sceneLayer, fromBottom: true);
        _screenLayer.AddView(_filmstripBottomEdgeBlur,
            new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        _glassLayer = new AndroidGlassControlLayer(activity, _sceneLayer);
        _screenLayer.AddView(_glassLayer, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        _photoMaterial = new AndroidPhotoMaterial(_photoLayer);
        // 共享效果层的离屏缓冲与主图纹理同属这一进程的 GPU 外部占用，一起记进预算源。
        _photo.AdditionalFootprint = () => _photoMaterial.FootprintBytes + _glassLayer.FootprintBytes
            + _filmstripTopEdgeBlur.FootprintBytes + _filmstripBottomEdgeBlur.FootprintBytes;

        _fileBar = new AndroidBarScrim(activity, _photoMaterial);
        _sceneLayer.AddView(_fileBar);
        _fileDivider = new View(activity);
        _fileDivider.SetBackgroundColor(AndroidUiTheme.Divider);
        _sceneLayer.AddView(_fileDivider);
        _controlBackground = new AndroidBarScrim(activity, _photoMaterial);
        _sceneLayer.AddView(_controlBackground);
        _controlDivider = new View(activity);
        _controlDivider.SetBackgroundColor(AndroidUiTheme.Divider);
        _sceneLayer.AddView(_controlDivider);

        _popupLayer = new AndroidGlassPopupLayer(activity);
        _filterBar = new AndroidFilterBar(activity, main, _glassLayer);
        _filterBar.PopupLayer = _popupLayer;
        // FILTER-07：筛选合体直接浮在主胶片列表上，入口自身承载触摸与锚点。
        _sceneLayer.AddView(_filterBar);
        _filmstrip = new AndroidFilmstripView(activity, main);
        _sceneLayer.AddView(_filmstrip);
        _filmstrip.RateRequested += OnRateRequested;
        _filmstrip.PopupHost = this;
        _filmstrip.Scrolled += OnFilmstripScrolled;
        _controlBar = new AndroidControlBar(activity, main, _photoMaterial, _glassLayer, CommandState);
        _controlBar.Wire(Execute, rating => { if (_main.CurrentFile != null) _ = RateAsync(_main.CurrentFile, rating); },
            ShowExifTools, OpenRatingPopupFromControlBar);
        _controlScrollHost = new AndroidControlBarScrollHost(activity, _controlBar);
        _sceneLayer.AddView(_controlScrollHost);
        _ratingPopup = new AndroidRatingPopup(this, main, _popupLayer,
            () => _windowInsets.DeriveSafe(_main.IsScreenLandscape));
        _shakePopup = new AndroidShakePopup(this, _popupLayer,
            () => _windowInsets.DeriveSafe(_main.IsScreenLandscape));
        _controlBar.RatingControl.Popup = _ratingPopup;
        _filterBar.DropdownOpening += CloseRatingPopup;

        _analysisHost = new AndroidAnalysisHost(main, session);
        _analysisPresenter = new AnalysisPresenter(_analysisHost);
        _analysisPane = new AndroidAnalysisPanel(activity, _analysisPresenter, session, main);
        _analysisPane.TileCountChanged += RequestLayout;
        _analysisPane.DetailChanged += UpdateDetailHighlight;
        _analysisPane.DetailFocusRequested += (u, v) => _photo.FocusOnPoint(u, v, 1);
        _analysisPane.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_analysisPane);
#if PHOTOVIEWER_DINO
        _similarityPane = new AndroidSimilarityPanel(activity, main);
        _similarityPane.PopupHost = this;
        _similarityPane.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_similarityPane);
#endif

        _phoneTopBar = new AndroidBarScrim(activity, _photoMaterial);
        _phoneBottomBar = new AndroidBarScrim(activity, _photoMaterial);
        _phoneLeadingBar = new AndroidBarScrim(activity, _photoMaterial);
        _phoneTrailingBar = new AndroidBarScrim(activity, _photoMaterial);
        // 栏背景压在照片之上、所有内容之下：手机形态的筛选、胶片条、分析栏与按钮都在它们上层。
        foreach (var bar in new[] { _phoneTopBar, _phoneBottomBar, _phoneLeadingBar, _phoneTrailingBar })
        {
            bar.Visibility = ViewStates.Gone;
            _sceneLayer.AddView(bar, 1);
        }
        _phoneMoreButton = new AndroidGlassButton(activity, AndroidIcons.More, Strings.Filter.TitleMore);
        _phoneMoreButton.Click += (_, _) => ShowPhotoMenuAt(_phoneMoreButton);
        _phoneMoreButton.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_phoneMoreButton);
        _glassLayer.Register(_phoneMoreButton);
        _phoneNavigation = new AndroidGlassCombo(activity, AndroidIcons.Previous, Strings.Command.Previous,
            AndroidIcons.Next, Strings.Command.Next);
        _phoneNavigation.First.Click += (_, _) => Execute("Previous");
        _phoneNavigation.Second.Click += (_, _) => Execute("Next");
        _phoneNavigation.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_phoneNavigation);
        _glassLayer.Register(_phoneNavigation);
        _phoneCommands = new AndroidGlassCombo(activity);
        _phoneCommands.CommandActivated += Execute;
        _phoneCommands.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_phoneCommands);
        _glassLayer.Register(_phoneCommands);
        _phoneRating = new AndroidRatingControl(activity);
        _phoneRating.RateRequested += rating => { if (_main.CurrentFile != null) _ = RateAsync(_main.CurrentFile, rating); };
        _phoneRating.PopupRequested += OpenRatingPopupFromPhone;
        _phoneRating.Popup = _ratingPopup;
        _phoneRating.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_phoneRating);
        _glassLayer.Register(_phoneRating);
        _phoneExif = new AndroidExifBlock(activity, _photoMaterial, useBarMaterial: true, compact: true);
        _phoneExif.ExifActivated += ShowExifTools;
        _phoneExif.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_phoneExif);
        _filterBar.MoreRequested += ShowPhotoMenuAt;

        _detailHighlight = new View(activity);
        _detailHighlight.Visibility = ViewStates.Gone;
        _detailHighlight.Clickable = false;
        _sceneLayer.AddView(_detailHighlight);

        // STATE-01：首屏空态两行提示只做展示，命中交给主图点按；提示层不拦截点按与拖入。
        _hintLabel = new TextView(activity)
        {
            Text = PhotoHintText.EmptyProductTitle,
            TextSize = (float)DesignTokens.ImageHintTitleFontSize,
            Gravity = GravityFlags.Center,
            Clickable = false,
            Focusable = false,
        };
        _hintLabel.SetTextColor(AndroidUiTheme.TextPrimary);
        _hintLabel.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        _hintLabel.SetIncludeFontPadding(false);
        _hintDetail = new TextView(activity)
        {
            Text = string.Empty,
            TextSize = (float)DesignTokens.ImageHintDetailFontSize,
            Gravity = GravityFlags.Center,
            Clickable = false,
            Focusable = false,
        };
        _hintDetail.SetTextColor(AndroidUiTheme.TextSecondary);
        _hintDetail.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        _hintDetail.SetIncludeFontPadding(false);
        _sceneLayer.AddView(_hintLabel);
        _sceneLayer.AddView(_hintDetail);

        _enhanceBusy = new TextView(activity)
        {
            Text = Strings.Hint.Computing,
            TextSize = (float)DesignTokens.ImageBusyFontSize,
            Gravity = GravityFlags.Center,
            Visibility = ViewStates.Gone,
        };
        _enhanceBusy.SetTextColor(AndroidUiTheme.FromToken(DesignTokens.ColorStatusToastForeground));
        var busyBackground = new GradientDrawable();
        busyBackground.SetColor(AndroidUiTheme.WithAlpha(
            DesignTokens.ColorImageBusyBackground, DesignTokens.ImageBusySurfaceOpacity));
        busyBackground.SetCornerRadius(AndroidUiTheme.Dp(activity, DesignTokens.ImageBusyCornerRadius));
        _enhanceBusy.Background = busyBackground;
        _sceneLayer.AddView(_enhanceBusy);

        _statusLabel = new TextView(activity)
        {
            TextSize = (float)DesignTokens.StatusToastFontSize,
            Gravity = GravityFlags.Center,
            Visibility = ViewStates.Gone,
        };
        _statusLabel.SetTextColor(AndroidUiTheme.FromToken(DesignTokens.ColorStatusToastForeground));
        var statusBackground = new GradientDrawable();
        statusBackground.SetColor(AndroidUiTheme.WithAlpha(
            DesignTokens.ColorStatusToastBackground, DesignTokens.ColorStatusToastBackgroundAlpha));
        statusBackground.SetCornerRadius((float)AndroidUiTheme.Dp(activity, DesignTokens.StatusToastCornerRadius));
        _statusLabel.Background = statusBackground;
        int statusPaddingX = AndroidUiTheme.DpPx(this, DesignTokens.StatusToastPaddingX);
        int statusPaddingY = AndroidUiTheme.DpPx(this, DesignTokens.StatusToastPaddingY);
        _statusLabel.SetPadding(statusPaddingX, statusPaddingY, statusPaddingX, statusPaddingY);
        _sceneLayer.AddView(_statusLabel);

        // STATE-05：已打开目录持续不可用时的非模态状态，沿用状态提示条的颜色、字号与圆角。
        _folderStatusLabel = new TextView(activity)
        {
            Text = StatusMessages.FolderUnavailable,
            TextSize = (float)DesignTokens.StatusToastFontSize,
            Gravity = GravityFlags.CenterVertical,
            Clickable = false,
            Focusable = false,
        };
        _folderStatusLabel.SetTextColor(AndroidUiTheme.FromToken(DesignTokens.ColorStatusToastForeground));
        _folderStatusLabel.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        _folderStatusLabel.SetIncludeFontPadding(false);
        _folderStatusLabel.SetPadding(0, 0, AndroidUiTheme.DpPx(this, DesignTokens.StatusToastStackGap), 0);
        _folderReopenButton = new TextView(activity)
        {
            Text = StatusMessages.ReopenFolder,
            TextSize = (float)DesignTokens.StatusToastFontSize,
            Gravity = GravityFlags.CenterVertical,
            Clickable = true,
            Focusable = true,
        };
        _folderReopenButton.SetTextColor(AndroidUiTheme.FromToken(DesignTokens.ColorStatusToastForeground));
        _folderReopenButton.SetTypeface(Typeface.Default, TypefaceStyle.Normal);
        _folderReopenButton.SetIncludeFontPadding(false);
        _folderReopenButton.SetPadding(0, 0, 0, 0);
        _folderReopenButton.Background = new RippleDrawable(
            AndroidX.Core.Content.ContextCompat.GetColorStateList(activity, Resource.Color.pv_glass_state_layer)
                ?? throw new InvalidOperationException("玻璃状态层颜色资源不可用"),
            null, null);
        _folderReopenButton.Click += (_, _) => _ = _main.FolderVM.ReopenFolderAsync();
        _folderStatus = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        _folderStatus.SetGravity(GravityFlags.CenterVertical);
        _folderStatus.SetPadding(statusPaddingX, statusPaddingY, statusPaddingX, statusPaddingY);
        _folderStatus.Focusable = false;
        var folderStatusBackground = new GradientDrawable();
        folderStatusBackground.SetColor(AndroidUiTheme.WithAlpha(
            DesignTokens.ColorStatusToastBackground, DesignTokens.ColorStatusToastBackgroundAlpha));
        folderStatusBackground.SetCornerRadius(
            (float)AndroidUiTheme.Dp(activity, DesignTokens.StatusToastCornerRadius));
        _folderStatus.Background = folderStatusBackground;
        _folderStatus.Visibility = ViewStates.Gone;
        _folderStatus.AddView(_folderStatusLabel,
            new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        _folderStatus.AddView(_folderReopenButton,
            new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));
        _sceneLayer.AddView(_folderStatus);

        _navigation = new AndroidNavigationOverlay(activity);
        _navigation.Wire((u, v) => _photo.CenterOnNormalizedPoint(u, v));
        _navigation.Visibility = ViewStates.Gone;
        _sceneLayer.AddView(_navigation);
        // MENU-03 / FILTER-08 / RATING-04：三处弹层共用主窗口内最上层宿主，取屏幕层最终画面。
        _popupLayer.Backdrop = BackdropCapabilities.IsRenderEffectSupported ? _screenLayer.Backdrop : null;
        _popupLayer.Surface = new AndroidGlassPopupMaterial();
        _popupLayer.SubSurface = new AndroidGlassPopupMaterial();
        _sceneLayer.DescendantInvalidated += OnSceneInvalidated;
        _screenLayer.DescendantInvalidated += OnScreenInvalidated;
        AddView(_popupLayer);

        _photo.PresentationFailed += reason => ShowStatus(
            StatusMessages.PresentationFailed(_main.CurrentFile?.Name, reason), DesignTokens.MotionStatusToastDuration);
        _photo.SurfaceReady += OnSurfaceReady;
        _photo.PresentationFrameRendered += OnPresentationFrameRendered;
        _photo.ViewportChanged += OnPhotoViewportChanged;
        _photo.SwipeRequested += direction => Execute(direction < 0 ? "Previous" : "Next");
        _photo.TapRequested += OnPhotoTapped;
        _photo.LongPressRequested += OnPhotoLongPressed;
        _photo.ResolveWheelCommand = OnResolveWheelCommand;
        _photo.ExecuteWheelCommand = Execute;
        _photo.WheelCommand = OnWheelCommand;

        _session.Changed += OnSessionChanged;
        _session.Notice += OnSessionNotice;
        _main.PropertyChanged += OnMainPropertyChanged;
        _main.Settings.PresentationChanged += OnSettingsPresentationChanged;
        _main.ControlVM.PropertyChanged += OnControlChanged;
        _main.FileVM.ThumbnailList.PropertyChanged += OnFilesChanged;
        _main.FileVM.ThumbnailList.ScrollToCurrentRequested += OnScrollToCurrentRequested;
        _main.FileVM.FilterBar.PropertyChanged += OnFilterChanged;
        _main.FolderVM.AllFilesChanged += OnAllFilesChanged;
        _main.FolderVM.OpenStateChanged += OnOpenStateChanged;
        _main.FolderVM.FolderAvailabilityChanged += OnFolderAvailabilityChanged;
#if PHOTOVIEWER_DINO
        _main.FileVM.SimilarityPanel.PropertyChanged += OnSimilarityPanelChanged;
#endif
        _main.RatingWriteFailedDetailed += OnRatingWriteFailed;
        _main.RatingNotice += OnOpenFailed;
        _main.OpenFailed += OnOpenFailed;
        _observedFile = _main.CurrentFile;
        if (_observedFile != null) _observedFile.PropertyChanged += OnCurrentFileChanged;
        ApplyFolderAvailability(_main.FolderVM.IsFolderUnavailable);
        UpdateHint();
    }

    /// <summary>系统栏/刘海/圆角 Insets（dp）；Android 15 强制 edge-to-edge 时必须走这条路径。</summary>
    /// <param name="insets">系统 Insets。</param>
    /// <returns>父类处理结果。</returns>
    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        if (insets == null) return base.OnApplyWindowInsets(insets);
        var compat = WindowInsetsCompat.ToWindowInsetsCompat(insets, this)!;
        var bars = compat.GetInsets(WindowInsetsCompat.Type.SystemBars())!;
        var cutout = compat.GetInsets(WindowInsetsCompat.Type.DisplayCutout())!;
        int navigationType = WindowInsetsCompat.Type.NavigationBars();
        var navigation = compat.GetInsets(navigationType)!;
        var tappable = compat.GetInsets(WindowInsetsCompat.Type.TappableElement())!;
        var nonNavigation = compat.GetInsets(WindowInsetsCompat.Type.SystemBars() & ~navigationType)!;
        double density = AndroidUiTheme.Density(Context!);
        bool gesture = AndroidSystemBars.IsGestureNavigation(Context!, compat);
        bool navigationModeChanged = gesture != _windowInsets.IsGestureNavigation;
        _windowInsets = new AndroidWindowInsets(
            new AndroidInsets(bars.Left / density, bars.Top / density, bars.Right / density, bars.Bottom / density),
            new AndroidInsets(cutout.Left / density, cutout.Top / density, cutout.Right / density, cutout.Bottom / density),
            navigation.Bottom / density, tappable.Bottom / density, gesture, nonNavigation.Bottom / density,
            ReadCutoutRects(insets, density), ReadCornerRadii(insets, density));
        if (navigationModeChanged && Context is Activity activity)
            AndroidSystemBars.Apply(activity, gesture);
        DeriveSafeInsets(LandscapeForInsets());
        // Insets 读数变化后一律重排：旋转期间系统栏可见性切换会让方向与读数先后到达，
        // 只按“安全区是否变化”决定会留下上一方向的缓存值。
        RequestLayout();
        return base.OnApplyWindowInsets(insets);
    }

    /// <summary>公开 <c>DisplayCutout</c> 的挖孔矩形（API 29+）；低版本返回空列表。</summary>
    private static IReadOnlyList<AndroidCutoutRect> ReadCutoutRects(WindowInsets insets, double density)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return Array.Empty<AndroidCutoutRect>();
        var displayCutout = insets.DisplayCutout;
        if (displayCutout?.BoundingRects is not { Count: > 0 } rects) return Array.Empty<AndroidCutoutRect>();
        var list = new List<AndroidCutoutRect>(rects.Count);
        foreach (var rect in rects)
            list.Add(new AndroidCutoutRect(rect.Left / density, rect.Top / density,
                rect.Right / density, rect.Bottom / density));
        return list;
    }

    /// <summary>公开 <c>WindowInsets.RoundedCorner</c>（API 31+）的四角半径；低版本或窗口无圆角时为 0。</summary>
    private static AndroidCornerRadii ReadCornerRadii(WindowInsets insets, double density)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return default;
        double Radius(int position)
        {
            var corner = insets.GetRoundedCorner(position);
            return corner == null ? 0 : corner.Radius / density;
        }
        return new AndroidCornerRadii(
            Radius((int)global::Android.Views.RoundedCornerPosition.TopLeft),
            Radius((int)global::Android.Views.RoundedCornerPosition.TopRight),
            Radius((int)global::Android.Views.RoundedCornerPosition.BottomRight),
            Radius((int)global::Android.Views.RoundedCornerPosition.BottomLeft));
    }

    /// <summary>
    /// 按方向从原始 Insets 重新派生布局安全区：横屏忽略手势导航条底部，竖屏保留底部系统栏；
    /// 旋转后旧值不会残留。返回是否发生变化。
    /// </summary>
    /// <param name="landscape">是否横屏。</param>
    private bool DeriveSafeInsets(bool landscape)
    {
        var next = _windowInsets.DeriveSafe(landscape);
        bool changed = Math.Abs(next.Left - _insets.Left) > .01 || Math.Abs(next.Top - _insets.Top) > .01
            || Math.Abs(next.Right - _insets.Right) > .01 || Math.Abs(next.Bottom - _insets.Bottom) > .01;
        // 每个布局阶段都以最新原始读数 + 当前方向重写缓存，旋转后不残留上一方向的值。
        _insets = next;
        return changed;
    }

    /// <summary>
    /// Insets 到达时的方向：窗口尺寸已落定则按实际宽高，尚未布局（0 尺寸）时用配置方向兜底；
    /// 布局阶段还会以真实宽高再派生一次。
    /// </summary>
    private bool LandscapeForInsets()
    {
        if (Width > 0 && Height > 0) return Width > Height;
        return Context?.Resources?.Configuration?.Orientation == global::Android.Content.Res.Orientation.Landscape;
    }

    /// <summary>挂上窗口后主动请求一次 Insets（TextureView 与其他子视图不消费，安全区只由根收口）。</summary>
    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        RequestApplyInsets();
    }

    /// <summary>窗口失活（系统弹窗、模态页、切后台）时收起三处弹层，不在恢复前台后残留（MENU-07、RATING-04）。</summary>
    /// <param name="hasFocus">窗口是否获得焦点。</param>
    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) return;
        DismissPhotoMenu();
        _filterBar.DismissDropdown();
        CloseRatingPopup();
    }

    /// <summary>根 ViewGroup 只在布局阶段给子视图精确尺寸，Measure 直接吃满全屏。</summary>
    /// <param name="widthMeasureSpec">宽约束。</param>
    /// <param name="heightMeasureSpec">高约束。</param>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        SetMeasuredDimension(MeasureSpec.GetSize(widthMeasureSpec), MeasureSpec.GetSize(heightMeasureSpec));
    }
    private void StartSession()
    {
        if (!_photoReady)
        {
            _startPending = true;
            return;
        }
        _startPending = false;
        var file = _main.CurrentFile;
        _lastFullError = string.Empty;
        UpdateFocusPoint();
        if (file == null)
        {
            _session.SetFile(null);
            _photo.PresentImage(null, _session.Generation);
            UpdateHint();
            return;
        }
        RefreshControlBarHard();
        OnPhotoViewportChanged();
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("[Native] 主图加载 (file={File}, storageId={StorageId})",
                file.Name, file.File.StorageId.Value);
        _session.SetFile(file.File);
        _photo.PresentImage(_session.Image, _session.Generation);
        UpdateHint();
    }

    private void OnSurfaceReady()
    {
        _photoReady = true;
        if (_startPending || _main.CurrentFile != null) StartSession();
    }

    private void OnSessionChanged()
    {
        long statsStart = AndroidFrameStats.Mark();
        try
        {
            // STATE-01：代际让视图区分「缓存命中切图」与「代理↔Full 热替换」，同一实例同代际只重绘。
            _photo.PresentImage(_session.Image, _session.Generation);
            _analysisHost.Raise();
            UpdateDetailHighlight();
            UpdateHint();
            // IMAGE-07：药丸只在增强计算持续超过共享门槛时显示。
            _enhanceBusy.Visibility = _session.IsEnhancingVisible ? ViewStates.Visible : ViewStates.Gone;
            // IMAGE-03：屏上已有代理时的 Full 失败只走提示条，不覆盖主图错误标题。
            if (_session.FullError != _lastFullError)
            {
                _lastFullError = _session.FullError;
                if (!string.IsNullOrEmpty(_lastFullError))
                    ShowStatus(_lastFullError, DesignTokens.MotionStatusToastDuration);
            }
            UpdateNavigationIndicator();
            // TOOLBAR-12：切图/增强（含内存压力下系统关闭增强）后按会话真实状态同步命令图标。
            ApplyCommandStates();
        }
        finally
        {
            AndroidFrameStats.Span(FrameStatsKind.Session, statsStart, AndroidFrameStats.Mark());
        }
    }

    /// <summary>SCOPE-02：共享会话的一次性提示（如内存压力自动关闭增强）走 STATE-03 提示条。</summary>
    /// <param name="text">提示文本。</param>
    private void OnSessionNotice(string text) => ShowStatus(text, DesignTokens.MotionStatusToastDuration);
    /// <summary>Activity 恢复（SAF 返回）后恢复栏位内容与主图：选择器期间可能丢失一帧/一次重建。</summary>
    internal void RefreshAfterResume()
    {
        CloseRatingPopup();
        RefreshControlBarHard();
        _filterBar.Refresh();
        UpdateHint();
        RequestLayout();
        _photo.Post(_photo.Draw);
    }

    /// <summary>关闭筛选下拉（返回键优先消费）。</summary>
    /// <returns>关闭了返回 true。</returns>
    internal bool DismissFilterDropdown() => _filterBar.DismissDropdown();
    private void OnRatingWriteFailed(RatingWriteFailure failure)
        => ShowStatus(StatusMessages.RatingWriteFailed(
            failure.File.Name, failure.Reason, failure.IsPartial), DesignTokens.MotionStatusToastDuration);

    /// <summary>STATE-02：共享层上报的打开失败统一用提示条呈现，不弹模态。</summary>
    /// <param name="message">失败提示正文。</param>
    private void OnOpenFailed(string message)
        => ShowStatus(message, DesignTokens.MotionStatusToastDuration);

    /// <summary>STATE-05：共享层判定当前目录不可用后，切换持续状态并把访问冻结同步给加载会话。</summary>
    private void OnFolderAvailabilityChanged() => ApplyFolderAvailability(_main.FolderVM.IsFolderUnavailable);

    /// <summary>
    /// 应用当前目录可用性：显示/收起持续状态，暂停需要访问该目录的解码，
    /// 并收起属于上一状态且不可写的星级弹窗；不抢焦点、不弹模态。
    /// </summary>
    /// <param name="unavailable">目录是否不可用。</param>
    private void ApplyFolderAvailability(bool unavailable)
    {
        _folderUnavailable = unavailable;
        _session.SetStorageUnavailable(unavailable);
        _folderStatus.Visibility = unavailable ? ViewStates.Visible : ViewStates.Gone;
        if (unavailable) CloseRatingPopup();
        // 恢复可用后评分输入与命令可用态同样要回到正常，不只是不可用方向。
        _controlBar.MarkDirty();
        UpdateRatingControls();
        RequestLayout();
    }

    /// <summary>短暂显示状态提示（与共享底部提示同义）。</summary>
    /// <param name="text">文本。</param>
    /// <param name="durationMs">时长（ms）。</param>
    internal void ShowStatus(string text, int durationMs)
    {
        _statusLabel.Text = text;
        _statusLabel.Visibility = ViewStates.Visible;
        RequestLayout();
        int token = ++_statusToken;
        PostDelayed(() =>
        {
            if (token != _statusToken) return;
            _statusLabel.Visibility = ViewStates.Gone;
            RequestLayout();
        }, durationMs);
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.CurrentFile):
                if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
                _observedFile = _main.CurrentFile;
                if (_observedFile != null) _observedFile.PropertyChanged += OnCurrentFileChanged;
                // RATING-04：浮窗属于上一张照片的临时视图，切图即关闭。
                CloseRatingPopup();
                _analysisPane.ClearDetail();
                _filmstrip.CancelScrollUpToNow();
                _controlBar.MarkDirty();
                UpdateRatingControls();
                StartSession();
                RequestLayout();
                ApplyCommandStates();
                break;
            case nameof(MainViewModel.IsRowLayout):
            case nameof(MainViewModel.IsScreenLandscape):
                // 旋转后筛选条锚点整体失效，下拉不能跟着旧坐标留在屏幕上。
                _filterBar.DismissDropdown();
                CloseRatingPopup();
                RequestLayout();
                break;
            case nameof(MainViewModel.IsThumbnailViewVisible):
                AndroidShellPreferences.SaveShowFilm(_main.IsThumbnailViewVisible);
                if (!_main.IsThumbnailViewVisible) CloseRatingPopup();
                RequestLayout();
                break;
            case nameof(MainViewModel.IsControlViewVisible):
                AndroidShellPreferences.SaveShowControls(_main.IsControlViewVisible);
                if (!_main.IsControlViewVisible) CloseRatingPopup();
                RequestLayout();
                break;
            case nameof(MainViewModel.IsExifViewVisible):
                // SHELL-04：手机形态 EXIF 开关与栏位显隐同一平台偏好存储，不进设置 JSON。
                AndroidShellPreferences.SaveShowExif(_main.IsExifViewVisible);
                RequestLayout();
                break;
            case nameof(MainViewModel.IsAnalysisViewVisible):
                if (!_main.IsAnalysisViewVisible) _analysisPane.ClearDetail();
                _analysisHost.SetVisible(_main.IsAnalysisViewVisible);
                OnPhotoViewportChanged();
                RequestLayout();
                break;
        }
    }

    /// <summary>
    /// 共享设置按“呈现影响”上报（<see cref="SettingsChangeImpact"/>）：只刷新该位集合真正涉及的部件，
    /// 不再对任意属性整条硬刷。诊断/持久化等不改变呈现的属性根本不会到达这里。
    /// </summary>
    /// <param name="impact">本次设置的呈现影响位集合。</param>
    private void OnSettingsPresentationChanged(SettingsChangeImpact impact) => ApplySettingsImpact(impact);

    private void ApplySettingsImpact(SettingsChangeImpact impact)
    {
        if (_disposed || impact == SettingsChangeImpact.None) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => ApplySettingsImpact(impact));
            return;
        }
        if ((impact & SettingsChangeImpact.Localization) != 0)
        {
            _filterBar.Refresh();
            _enhanceBusy.Text = Strings.Hint.Computing;
            _folderStatusLabel.Text = StatusMessages.FolderUnavailable;
            _folderReopenButton.Text = StatusMessages.ReopenFolder;
            _phoneMoreButton.ContentDescription = Strings.Filter.TitleMore;
            _phoneExif.ContentDescription = Strings.Toolbar.ExifDetail;
            UpdateHint();
            _analysisPresenter.RefreshLocalization();
#if PHOTOVIEWER_DINO
            _main.Tools.DinoPresenter.RefreshLocalization();
#else
            _main.Tools.CvPresenter.RefreshLocalization();
#endif
            AndroidToolsPresenter.RefreshLocalization();
            RefreshControlBarContent(true);
            UpdateRatingControls();
            _filmstrip.RefreshCardStates();
#if PHOTOVIEWER_DINO
            _similarityPane.Refresh();
#endif
            RequestLayout();
        }
        if ((impact & SettingsChangeImpact.Analysis) != 0) _analysisHost.Raise();
        if ((impact & SettingsChangeImpact.Navigator) != 0) UpdateNavigationIndicator();
#if PHOTOVIEWER_DINO
        if ((impact & SettingsChangeImpact.Similarity) != 0) _similarityPane.Refresh();
#endif
        if ((impact & SettingsChangeImpact.FileProjection) != 0)
        {
            _filterBar.Refresh();
            UpdateHint();
        }
        var control = impact & (SettingsChangeImpact.Commands | SettingsChangeImpact.Exif
            | SettingsChangeImpact.Rating | SettingsChangeImpact.InputBindings);
        if (control != 0)
        {
            // 命令/EXIF 项集合与评分组显隐会改分组或长度，需要重新量测；绑定文本只重绘。
            bool geometry = (control & (SettingsChangeImpact.Commands | SettingsChangeImpact.Exif
                | SettingsChangeImpact.Rating)) != 0;
            RefreshControlBarContent(geometry);
        }
        if ((impact & SettingsChangeImpact.Rating) != 0)
        {
            // RATING-04：入口几何/显隐变化由卡片自身重绘，不据此收起星级弹窗。
            _filmstrip.RefreshCardStates();
            UpdateRatingControls();
#if PHOTOVIEWER_DINO
            _similarityPane.RefreshCardStates();
#endif
        }
        if ((impact & (SettingsChangeImpact.Layout | SettingsChangeImpact.FileProjection
            | SettingsChangeImpact.Analysis | SettingsChangeImpact.Similarity)) != 0)
            RequestLayout();
    }

    /// <summary>控制栏内容刷新：重建分组并重绘；只有分组集合/长度变了才重新布局。</summary>
    /// <param name="geometry">是否影响分组几何（命令/EXIF 项、评分组显隐）。</param>
    private void RefreshControlBarContent(bool geometry)
    {
        if (_disposed) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => RefreshControlBarContent(geometry));
            return;
        }
        _controlBar.MarkDirty();
        _controlBar.Invalidate();
        if (geometry) RequestLayout();
    }

    /// <summary>控制栏立即重建并在一帧后再补一次（文件/选择器返回等异步变更都走这里）。</summary>
    private void RefreshControlBarHard()
    {
        _controlBar.MarkDirty();
        _controlBar.Invalidate();
        RequestLayout();
        PostDelayed(() => { _controlBar.MarkDirty(); _controlBar.Invalidate(); RequestLayout(); }, 120);
    }

    /// <summary>
    /// 控制栏只按真实依赖刷新：EXIF 项/命令集合与评分组显隐改几何，星级透明度/写回模式只重绘。
    /// 其余属性（例如当前照片的 EXIF 值）由对应来源另行通知，不再触发整条硬刷。
    /// </summary>
    private void OnControlChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ControlViewModel.EnabledExifItems):
            case nameof(ControlViewModel.EnabledControls):
            case nameof(ControlViewModel.ShowRating):
                RefreshControlBarContent(geometry: true);
                break;
            case nameof(ControlViewModel.StarOpacity):
            case nameof(ControlViewModel.SafeSetRating):
                RefreshControlBarContent(geometry: false);
                break;
        }
    }

    private void OnFilterChanged(object? sender, PropertyChangedEventArgs args)
    {
        // 星级计数与全目录就绪态可能由后台加载线程发布：菜单行的流光→数字必须回到 UI 线程原地更新。
        if (!UiDispatcher.CheckAccess()
            && args.PropertyName is nameof(FilterBarViewModel.RatingCounts)
                or nameof(FilterBarViewModel.AreRatingsLoaded))
        {
            UiDispatcher.Post(() =>
            {
                if (_disposed) return;
                _filterBar.Refresh();
            });
            return;
        }
        _filterBar.Refresh();
        RequestLayout();
    }

    private void OnFilesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ThumbnailListViewModel.FilteredFiles)) return;
        var files = _main.FileVM.ThumbnailList.FilteredFiles;
        bool sameSequence = _displayedFiles.Length == files.Count && _displayedFiles.SequenceEqual(files);
        _displayedFiles = files.ToArray();
        if (!sameSequence)
        {
            // RATING-04：列表实际变更才会重新绑定卡片，静态锚点不再指向同一张照片。
            CloseRatingPopup();
            _filmstrip.CancelScroll();
            _filmstrip.ReloadData();
        }
        _filterBar.Refresh();
        RefreshControlBarHard();
        UpdateHint();
        RequestLayout();
    }

    /// <summary>OPEN-01：选择器或文件源打开开始/结束时首屏空态切换，提示随之显示或撤下。</summary>
    private void OnOpenStateChanged()
    {
        UpdateHint();
        RequestLayout();
    }

    private void OnAllFilesChanged()
    {
        _filterBar.Refresh();
        _controlBar.MarkDirty();
        _controlBar.Invalidate();
        // 后台星级/来源补齐只改字段、不逐项发通知：卡片按当前模型重绘，冲突三角才会即时出现。
        _filmstrip.RefreshCardStates();
#if PHOTOVIEWER_DINO
        _similarityPane.RefreshCardStates();
#endif
        UpdateHint();
    }

#if PHOTOVIEWER_DINO
    /// <summary>相似项集合/动作区变化后重排主屏（面板宽度随卡片数变化）。</summary>
    private void OnSimilarityPanelChanged(object? sender, PropertyChangedEventArgs args)
    {
        _similarityPane.Refresh();
        if (args.PropertyName is nameof(SimilarityPanelViewModel.SimilarItems)
            or nameof(SimilarityPanelViewModel.HasItems)
            or nameof(SimilarityPanelViewModel.ShowActionArea)
            or nameof(SimilarityPanelViewModel.IsStateIndexing)
            or nameof(SimilarityPanelViewModel.UnindexedCount))
        {
            // RATING-04：相似列表重排/替换后锚点卡片不再指向原项。
            if (args.PropertyName is nameof(SimilarityPanelViewModel.SimilarItems) or nameof(SimilarityPanelViewModel.HasItems))
                CloseRatingPopup();
            RequestLayout();
        }
    }
#endif

    private void OnScrollToCurrentRequested() => _filmstrip.ScrollToCurrent();

    private void OnCurrentFileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ImageFile.ExifData) or nameof(ImageFile.Rating)
            or nameof(ImageFile.HasRatingConflict) or nameof(ImageFile.RatingSources))
        {
            _controlBar.MarkDirty();
            _controlBar.Invalidate();
            UpdateRatingControls();
        }
        if (args.PropertyName is nameof(ImageFile.ExifData))
        {
            // IMAGE-02：EXIF（Sony 对焦点）异步到达后同步到共享视口，下一次 Fit/切图即用新值。
            UpdateFocusPoint();
            _analysisHost.Raise();
        }
    }
    /// <summary>释放全部订阅与子视图资源。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _main.FitToViewRequested -= OnFitToViewRequested;
            _photo.SurfaceReady -= OnSurfaceReady;
            _photo.PresentationFrameRendered -= OnPresentationFrameRendered;
            _photo.ViewportChanged -= OnPhotoViewportChanged;
            _session.Changed -= OnSessionChanged;
            _session.Notice -= OnSessionNotice;
            _main.PropertyChanged -= OnMainPropertyChanged;
            _main.Settings.PresentationChanged -= OnSettingsPresentationChanged;
            _main.ControlVM.PropertyChanged -= OnControlChanged;
            _main.FileVM.ThumbnailList.PropertyChanged -= OnFilesChanged;
            _main.FileVM.ThumbnailList.ScrollToCurrentRequested -= OnScrollToCurrentRequested;
            _main.FileVM.FilterBar.PropertyChanged -= OnFilterChanged;
            _main.FolderVM.AllFilesChanged -= OnAllFilesChanged;
            _main.FolderVM.OpenStateChanged -= OnOpenStateChanged;
            _main.FolderVM.FolderAvailabilityChanged -= OnFolderAvailabilityChanged;
#if PHOTOVIEWER_DINO
            _main.FileVM.SimilarityPanel.PropertyChanged -= OnSimilarityPanelChanged;
#endif
            _main.RatingWriteFailedDetailed -= OnRatingWriteFailed;
            _main.RatingNotice -= OnOpenFailed;
            _main.OpenFailed -= OnOpenFailed;
            if (_observedFile != null) _observedFile.PropertyChanged -= OnCurrentFileChanged;
            _filmstrip.RateRequested -= OnRateRequested;
            _filmstrip.PopupHost = null;
            _filmstrip.Scrolled -= OnFilmstripScrolled;
            _filterBar.DropdownOpening -= CloseRatingPopup;
#if PHOTOVIEWER_DINO
            _similarityPane.PopupHost = null;
#endif
            CancelPendingShare();
            _ratingPopup.Dispose();
            _shakePopup.Dispose();
            _sceneLayer.DescendantInvalidated -= OnSceneInvalidated;
            _screenLayer.DescendantInvalidated -= OnScreenInvalidated;
            _popupLayer.Backdrop = null;
            _popupLayer.Dispose();
            _analysisPane.TileCountChanged -= RequestLayout;
            _analysisPane.DetailChanged -= UpdateDetailHighlight;
            _analysisPresenter.Dispose();
            _photo.AdditionalFootprint = null;
            _glassLayer.Dispose();
            _filmstripTopEdgeBlur.Dispose();
            _filmstripBottomEdgeBlur.Dispose();
            _photo.Dispose();
            _photoLayer.Dispose();
            _sceneLayer.Dispose();
            _screenLayer.Dispose();
            _navigationToken++;
            _navigationBitmap?.Dispose();
            _navigationBitmap = null;
            _navigationSource = null;
            _navigation.Dispose();
        }
        base.Dispose(disposing);
    }
}
