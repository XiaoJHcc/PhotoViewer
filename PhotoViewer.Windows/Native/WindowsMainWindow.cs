using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reactive;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 原生主窗口:悬停显示的标题栏 + 宽形态外壳(SHELL-01/02/11/12):主图视图铺满窗口,文件栏、分析栏与控制栏
/// 按共享 <see cref="ShellPaneLayout"/> 分区浮在其上,栏位背景由主图交换链绘制;方向切换只重排既有控件实例。
/// </summary>
internal sealed partial class WindowsMainWindow : Window
{
    /// <summary>窗口标题的应用名(标题格式 <c>文件夹名 - 文件名 - 产品名</c>,SHELL-02;产品名按发行版)。</summary>
    private static readonly string AppTitle = WindowsProductInfo.DisplayName;

    /// <summary>任务栏缩略浮窗图标:随输出复制的 icon.ico(与 EXE 图标同源)。</summary>
    private const string WindowIconFileName = "icon.ico";

    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session = new();
    private readonly WindowsPhotoView _photo;
    private readonly WindowsNavigator _navigator;
    private readonly WindowsFilmstripView _filmstrip;
    private readonly TrackpadSwipeSession _trackpadSwipe = new();
    private readonly ModifierWheelAccumulator _modifierWheel = new();
    private readonly WindowsFilterBar _filterBar;
    private readonly Grid _titleBarCaptureContent = new();
    private readonly Grid _titleBarPhotoSource = new() { IsHitTestVisible = false };
    private readonly Grid _titleBarMaterialHost = new() { IsHitTestVisible = false };
    private WindowsTitleBarBackdrop? _titleBarMaterial;
    private bool _titleBarMaterialFailed;
    private readonly WindowsControlBar _controlBar;
#if PHOTOVIEWER_DINO
    private readonly WindowsSimilarityPanel _similarity;
#endif
    private readonly WindowsAnalysisPanel _analysis;
    private WindowsRatingSourcesFlyout _ratingSources = null!;
    private WindowsShakeFlyout _shakeFlyout = null!;

    private readonly Grid _root;
    private readonly Grid _filePane;
    private readonly Grid _fileHeader;
    private readonly Image _fileHeaderIcon;
    private readonly TextBlock _fileHeaderTitle;
    private readonly Border _fileDivider;
    private readonly Border _toolHitArea;
    private readonly Border _controlDivider;
    private readonly Grid _photoHost;
    private readonly Grid _glassPhotoBridgeHost;
    private ContainerVisual? _glassPhotoBridgeContainer;
    private Compositor? _glassPhotoBridgeCompositor;
    private readonly List<SpriteVisual> _glassPhotoBridgeVisuals = new();
    private readonly List<CompositionSurfaceBrush> _glassPhotoBridgeBrushes = new();
    private readonly Grid _fitOverlay;
    private readonly Border _emptyHitArea;
    private readonly StackPanel _hintPanel;
    private readonly TextBlock _hintTitle;
    private readonly TextBlock _hintDetail;
    private readonly StackPanel _hintStartDetail;
    private readonly TextBlock _hintStartPrefix;
    private readonly TextBlock _hintStartSeparator;
    private readonly TextBlock _hintStartSuffix;
    private readonly StackPanel _toastStack;
    private readonly Border _statusToast;
    private readonly TextBlock _statusText;
    private readonly Border _folderStatus;
    private readonly TextBlock _folderStatusText;
    private readonly Button _folderReopenButton;
    private readonly Border _busyPill;
    private readonly TextBlock _busyPillText;
    private MenuFlyout _contextMenu;
    private ToggleMenuFlyoutItem _thumbnailMenuToggle = null!;
    private ToggleMenuFlyoutItem _analysisMenuToggle = null!;
    private ToggleMenuFlyoutItem _controlMenuToggle = null!;
    private ToggleMenuFlyoutItem _enhanceMenuToggle = null!;
    private readonly Rectangle _detailHighlight;
    private readonly Canvas _highlightLayer;
    private readonly KeyEventHandler _previewKeyHandler;
    private readonly PointerEventHandler _rootPointerPressed;
    private readonly PointerEventHandler _rootPointerMoved;
    private readonly PointerEventHandler _rootPointerExited;
    private readonly WindowsTitleBar _titleBar;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _statusTimer;
    private string _windowTitle = AppTitle;
    private bool _closed;
    private XamlRoot? _xamlRoot;
    private InputNonClientPointerSource? _nonClientSource;
    private bool _pointerInside;
    private double _pointerY = double.NaN;
    private bool _nonClientHover;
    private bool _moveSizeActive;
    private string _captionKey = string.Empty;
    private Rect? _detailHighlightUv;
    private bool _isRowLayout = true;
    private bool _sized;
    private bool _isTitleBarPersistent;
    private double _appIconScale = double.NaN;
    private bool _layingOut;
    private bool _shellLayoutPending;
    private Rect _fitArea;
    private LayoutRect _fileBackdrop;
    private LayoutRect _toolBackdrop;
    private Rect? _titleBarBackdrop;
    private Border _filmstripTopEdgeBlurHost = null!;
    private WindowsFilmstripTopEdgeBlur? _filmstripTopEdgeBlur;
    private readonly UISettings _uiSettings = new();
    private bool _windowIconApplied;
    private readonly IViewStateStore _viewState;
    private bool _preferencesLoaded;
    private string _lastFullError = string.Empty;

    /// <summary>
    /// 全屏态(SHELL-03):唯一状态源是窗口当前的呈现器,标题栏、caption 与窗口按钮都从这里读;
    /// 关窗后直接返回 false。
    /// </summary>
    private bool IsFullScreen => !_closed && AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    /// <summary>
    /// 创建主窗口。
    /// </summary>
    /// <param name="main">主视图模型</param>
    /// <param name="viewState">栏位显隐的界面状态存储(与设置文档分开)</param>
    public WindowsMainWindow(MainViewModel main, IViewStateStore viewState)
    {
        _main = main;
        _viewState = viewState;
        _previewKeyHandler = OnPreviewKeyDown;
        _rootPointerPressed = OnRootPointerPressed;
        _rootPointerMoved = OnRootPointerMoved;
        _rootPointerExited = OnRootPointerExited;
        Title = AppTitle;

        _photo = new WindowsPhotoView();
        _main.FitToViewRequested += OnFitToViewRequested;
        _filmstrip = new WindowsFilmstripView(main, SelectFile, RateFile, ShowRatingSources, ShowShakeInfo,
            ShowCardRatingPopup);
        _filterBar = new WindowsFilterBar(main.FileVM.FilterBar);
        _controlBar = new WindowsControlBar(main, Execute, anchor => ShowRatingSources(main.CurrentFile!, anchor),
            main.OpenExifToolsWindow, CommandState);

        _hintTitle = new TextBlock
        {
            FontSize = DesignTokens.ImageHintTitleFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextPrimary)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _hintDetail = new TextBlock
        {
            FontSize = DesignTokens.ImageHintDetailFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextSecondary)),
            TextAlignment = TextAlignment.Left,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, DesignTokens.ImageHintRowGap, 0, 0),
        };
        // STATE-01：首屏副标题拆成三段，分隔字两侧的留白由布局给出，文案本身不插空格。
        _hintStartPrefix = HintRow(WindowsLayout.Token(DesignTokens.ColorTextSecondary));
        _hintStartSeparator = HintRow(WindowsLayout.Token(DesignTokens.ColorTextTertiary));
        _hintStartSeparator.Margin = new Thickness(
            DesignTokens.ImageHintSeparatorGap, 0, DesignTokens.ImageHintSeparatorGap, 0);
        _hintStartSuffix = HintRow(WindowsLayout.Token(DesignTokens.ColorTextSecondary));
        _hintStartDetail = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, DesignTokens.ImageHintRowGap, 0, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        _hintStartDetail.Children.Add(_hintStartPrefix);
        _hintStartDetail.Children.Add(_hintStartSeparator);
        _hintStartDetail.Children.Add(_hintStartSuffix);
        _hintPanel = new StackPanel
        {
            MaxWidth = DesignTokens.ImageHintMaxWidth,
            Margin = new Thickness(DesignTokens.ImageHintInset, 0, DesignTokens.ImageHintInset, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _hintPanel.Children.Add(_hintTitle);
        _hintPanel.Children.Add(_hintDetail);
        _hintPanel.Children.Add(_hintStartDetail);

        _navigator = new WindowsNavigator
        {
            // 导航图拖动定位（IMAGE-06）：保持当前缩放，把框心移到指针下的归一化图像点。
            CenterRequested = (u, v) => _photo.CenterOnNormalizedPoint(u, v),
        };
        _photo.SwipeRequested += direction => _main.FileVM.ThumbnailList.MoveCurrent(direction);
        _photo.TouchPointerPressed += _navigator.OnExternalTouchPointerPressed;
        _statusText = new TextBlock
        {
            FontSize = DesignTokens.StatusToastFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStatusToastForeground)),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        _statusToast = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStatusToastBackground, DesignTokens.ColorStatusToastBackgroundAlpha)),
            CornerRadius = new CornerRadius(DesignTokens.StatusToastCornerRadius),
            Padding = new Thickness(DesignTokens.StatusToastPaddingX, DesignTokens.StatusToastPaddingY,
                DesignTokens.StatusToastPaddingX, DesignTokens.StatusToastPaddingY),
            MaxWidth = DesignTokens.StatusToastMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _statusText,
        };
        // IMAGE-07：增强计算超过门槛才显示“计算中…”药丸，状态由共享会话给出。
        var busyBgColor = WindowsLayout.Token(DesignTokens.ColorImageBusyBackground);
        busyBgColor.A = (byte)Math.Round(255 * DesignTokens.ImageBusySurfaceOpacity);
        _busyPillText = new TextBlock
        {
            Text = Strings.Hint.Computing,
            FontSize = DesignTokens.ImageBusyFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStatusToastForeground)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _busyPill = new Border
        {
            Width = DesignTokens.ImageBusyWidth,
            Height = DesignTokens.ImageBusyHeight,
            Background = new SolidColorBrush(busyBgColor),
            CornerRadius = new CornerRadius(DesignTokens.ImageBusyCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, DesignTokens.ImageBusyBottomOffset),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _busyPillText,
        };

        // STATE-05：已打开目录持续不可用时的非模态状态，沿用状态提示条的颜色、字号与圆角。
        _folderStatusText = new TextBlock
        {
            Text = StatusMessages.FolderUnavailable,
            FontSize = DesignTokens.StatusToastFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStatusToastForeground)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _folderReopenButton = new Button
        {
            Content = StatusMessages.ReopenFolder,
            FontSize = DesignTokens.StatusToastFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStatusToastForeground)),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(DesignTokens.StatusToastStackGap, 0, 0, 0),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        WindowsControlStyles.ApplyToastTextAction(_folderReopenButton);
        _folderReopenButton.Click += (_, _) => _ = _main.FolderVM.ReopenFolderAsync();
        var folderStatusRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        folderStatusRow.Children.Add(_folderStatusText);
        folderStatusRow.Children.Add(_folderReopenButton);
        _folderStatus = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStatusToastBackground, DesignTokens.ColorStatusToastBackgroundAlpha)),
            CornerRadius = new CornerRadius(DesignTokens.StatusToastCornerRadius),
            Padding = new Thickness(DesignTokens.StatusToastPaddingX, DesignTokens.StatusToastPaddingY,
                DesignTokens.StatusToastPaddingX, DesignTokens.StatusToastPaddingY),
            MaxWidth = DesignTokens.StatusToastMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = folderStatusRow,
        };
        // 短提示叠放在持续状态之上；药丸收起后整组回到状态提示底边距。
        _toastStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, DesignTokens.StatusToastBottomMargin),
        };
        _toastStack.Children.Add(_statusToast);
        _toastStack.Children.Add(_folderStatus);

        // 空首屏:透明命中层盖住主图区,左键打开文件选择器;右键留给右键菜单(不能同时弹选择器)
        _emptyHitArea = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0)),
            Visibility = Visibility.Collapsed,
        };
        _emptyHitArea.PointerPressed += OnEmptyAreaPressed;
        _emptyHitArea.Tapped += OnEmptyAreaTapped;

        _detailHighlight = new Rectangle
        {
            Stroke = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorAnalysisHighlight)),
            StrokeThickness = DesignTokens.AnalysisHighlightThickness,
            Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _highlightLayer = new Canvas { IsHitTestVisible = false };
        _highlightLayer.Children.Add(_detailHighlight);
        // SHELL-11：导航图、提示块、药丸、提示条与空态命中层都相对适应区落位。
        _fitOverlay = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _fitOverlay.Children.Add(_navigator);
        _fitOverlay.Children.Add(_hintPanel);
        _fitOverlay.Children.Add(_busyPill);
        _fitOverlay.Children.Add(_toastStack);
        _fitOverlay.Children.Add(_emptyHitArea);
        // SHELL-11：主图视图恒铺满整个窗口，栏位浮在其上；照片在适应区内适应，放大后可越过栏缘。
        _photoHost = new Grid { Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorViewerBackground)) };
        _photoHost.Children.Add(_photo);
        // 局部玻璃桥接：把主图交换链里的矩形拷成合成表面，让玻璃画刷的背板取到真实照片。
        _glassPhotoBridgeHost = new Grid { IsHitTestVisible = false };
        _photoHost.Children.Add(_glassPhotoBridgeHost);
        // 取样副本补足 VisualSurface 看不到的交换链像素，上方的 XAML 仍按原顺序叠合。
        _photoHost.Children.Add(_titleBarPhotoSource);
        _photoHost.Children.Add(_highlightLayer);
        _photoHost.Children.Add(_fitOverlay);

#if PHOTOVIEWER_DINO
        _similarity = new WindowsSimilarityPanel(main, RateFile, ShowRatingSources, ShowShakeInfo,
            ShowCardRatingPopup);
#endif
        _analysis = new WindowsAnalysisPanel(main, _session,
            (u, v) => _photo.FocusOnImagePoint(u, v),
            uv =>
            {
                _detailHighlightUv = uv;
                UpdateDetailHighlight();
            });

        (_fileHeader, _fileHeaderIcon, _fileHeaderTitle) = BuildFileHeader();
        _filePane = BuildFilePane();
        _fileDivider = CreateDivider();
        _controlDivider = CreateDivider();
        // 工具区占位:栏背景由交换链内亚克力绘制,这里只用透明画刷接住指针,滚轮与点击不穿透到主图。
        _toolHitArea = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        PlaceAbsolute(_analysis);
        PlaceAbsolute(_controlBar);
        _contextMenu = BuildContextMenu();
        _titleBar = new WindowsTitleBar(BuildWindowTitle(), ToggleFullScreenWindow, MinimizeWindow, ToggleMaximizeWindow, Close);

        _root = new Grid
        {
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorViewerBackground)),
            RequestedTheme = ElementTheme.Dark,
            IsTabStop = true,
            ContextFlyout = _contextMenu,
            AllowDrop = true,
        };
        _ratingSources = new WindowsRatingSourcesFlyout(main, _root, () => WindowsWorkArea.VisibleBoundsIn(_root, this));
        _shakeFlyout = new WindowsShakeFlyout();
        _filterBar.PopupOpening += CloseCardPopups;
        _titleBarCaptureContent.Children.Add(_photoHost);
        _titleBarCaptureContent.Children.Add(_filePane);
        _titleBarCaptureContent.Children.Add(_fileDivider);
        _titleBarCaptureContent.Children.Add(_toolHitArea);
        _titleBarCaptureContent.Children.Add(_analysis);
        _titleBarCaptureContent.Children.Add(_controlBar);
        _titleBarCaptureContent.Children.Add(_controlDivider);
        _root.Children.Add(_titleBarCaptureContent);
        _root.Children.Add(_titleBarMaterialHost);
        _root.Children.Add(_titleBar.Root);
        Content = _root;
        // 首帧就带图标:此后由 OnRootLoaded / XamlRoot 变化按实际 DPI 重载。
        UpdateAppIconImages(1.0);

        _root.Loaded += OnRootLoaded;
        _root.SizeChanged += OnRootSizeChanged;
        // 主图视图自身的尺寸变化(栏位显隐/换向)也要重算标题栏背板区段。
        _photo.SizeChanged += OnPhotoSizeChanged;
        // 快捷键在根元素预处置，避免冒泡阶段的焦点路径(ScrollViewer/按钮先处理方向键等)决定快捷键是否生效。
        _root.AddHandler(UIElement.PreviewKeyDownEvent, _previewKeyHandler, handledEventsToo: true);
        // 标题栏显隐只靠指针位置;主图/控件会吃掉 PointerMoved,因此在根元素用 handledEventsToo 收。
        _root.AddHandler(UIElement.PointerPressedEvent, _rootPointerPressed, handledEventsToo: true);
        _root.AddHandler(UIElement.PointerMovedEvent, _rootPointerMoved, handledEventsToo: true);
        _root.AddHandler(UIElement.PointerExitedEvent, _rootPointerExited, handledEventsToo: true);
        Activated += OnWindowActivated;
        _photoHost.PointerWheelChanged += OnPhotoWheel;
        _root.DragOver += OnDragOver;
        _root.Drop += OnDrop;

        _main.PropertyChanged += OnMainChanged;
        _main.Settings.PresentationChanged += OnSettingsPresentationChanged;
        _main.FolderVM.PropertyChanged += OnFolderChanged;
        _main.FolderVM.OpenStateChanged += UpdateHint;
        _main.FolderVM.FolderAvailabilityChanged += OnFolderAvailabilityChanged;
        _main.RatingWriteFailedDetailed += OnRatingWriteFailed;
        _main.RatingNotice += OnOpenFailed;
        _main.OpenFailed += OnOpenFailed;
#if PHOTOVIEWER_DINO
        _main.FileVM.SimilarityPanel.PropertyChanged += OnSimilarityPanelChanged;
        _similarity.LayoutSizeChanged += RequestShellLayout;
#endif
        _session.Changed += OnImageChanged;
        _session.Notice += OnSessionNotice;
        _photo.ViewportChanged += OnViewportChanged;
        _photo.RenderStateChanged += OnPhotoRenderStateChanged;
        _controlBar.ContentChanged += RequestShellLayout;
        _analysis.TileCountChanged += RequestShellLayout;
        AppWindow.Changed += OnAppWindowChanged;

        LoadUiPreferences();
        _session.SetFile(_main.CurrentFile?.File);
        ApplyFolderAvailability(_main.FolderVM.IsFolderUnavailable);
        ApplyLayout();
        ApplyVisibility();
        UpdateHint();
        UpdateWindowTitle();

        ConfigureTitleBar();
    }

    /// <summary>主图像素加载会话；提交显示信号由窗口的 IDisplayLoadSignal 提供。</summary>
    internal PhotoLoadSession Session => _session;

    /// <summary>原生控制栏(验收核对 EXIF 整组入口)。</summary>
    internal WindowsControlBar ControlBar => _controlBar;

#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
    /// <summary>以启动工作目录为基准的隔离验收输出目录。</summary>
    internal static string SmokeOutputDirectory => WindowsNativeApplication.OutputDirectory
        ?? System.IO.Path.GetFullPath("artifacts/acceptance/native-win-acceptance");

    /// <summary>在构造共享视图模型前重置隔离目录的设置、界面状态与数据库，每轮从默认值开始。</summary>
    internal static void ConfigureSmokeStorage()
    {
        Directory.CreateDirectory(SmokeOutputDirectory);
        // 设置仓库在 App 创建视图模型前建立；删除上一轮的文档即回到平台默认值，未修改时也不会重新创建。
        File.Delete(WindowsNativeApplication.SettingsFilePath);
        File.Delete(WindowsNativePreferences.FilePath);
        // 每轮从空库开始:上一轮的 DINO/CV 特征会让"相似聚类空态"与"即时计算"分支走不到
        DeleteSmokeDatabase();
        PhotoDatabase.Initialize();
    }

    /// <summary>
    /// 只建立隔离目录并接上数据库，不删除上一版留下的设置、界面状态与数据库。
    /// 双版本往返逐阶段读取上一版落盘的内容，默认的每轮重置会把被验收的东西删掉(EDITION-07)。
    /// </summary>
    internal static void EnsureSmokeStorage()
    {
        Directory.CreateDirectory(SmokeOutputDirectory);
        PhotoDatabase.Initialize();
    }

    /// <summary>删除隔离数据库文件(含 WAL/SHM)。</summary>
    private static void DeleteSmokeDatabase()
    {
        var databasePath = AppDataRoot.FeatureDatabasePath;
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            if (File.Exists(databasePath + suffix))
            {
                File.Delete(databasePath + suffix);
            }
        }
    }

    /// <summary>限时等待异步解码或真实布局，不把超时当成通过。</summary>
    /// <param name="condition">就绪条件。</param>
    /// <param name="stage">超时诊断阶段。</param>
    /// <param name="timeoutSeconds">超时秒数(推理类检查适当放宽)。</param>
    /// <returns>条件满足后的任务。</returns>
    private static async Task WaitForSmokeAsync(Func<bool> condition, string stage, int timeoutSeconds = 20)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(timeoutSeconds))
            {
                throw new TimeoutException(stage);
            }

            await Task.Delay(50);
        }
    }
#endif

#if DEBUG || PHOTOVIEWER_BENCHMARK
    /// <summary>
    /// 压测汇总附加指标(写进 stress-flip.jsonl 的 done 行):物理视口、代理适应区与纹理上传耗时统计。
    /// 视口 = 主图区的物理像素,代理目标 = 主图适应区物理像素框(见 <see cref="BitmapLoader.ProxyFitTarget"/>)。
    /// </summary>
    internal string BuildStressSummary()
    {
        var viewport = _photo.PhysicalViewport;
        var proxy = BitmapLoader.ProxyFitTarget;
        var memory = _photo.TextureMemoryForChecks;
        return $"viewport={viewport.Width:0}x{viewport.Height:0} "
            + $"proxyTarget={proxy.Width}x{proxy.Height} "
            + $"gpuEstimateMB={memory.Total >> 20} stagingMB={memory.Staging >> 20} "
            + $"idleMB={ImageBufferPool.IdleBytes >> 20} budgetMB={PhotoViewer.Core.Memory.MemoryGovernor.BudgetBytes >> 20} "
            + $"uiHeartbeatMaxMs={_stressHeartbeatMaxMs.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)} "
            + WindowsUploadStats.Summary();
    }
#endif

    /// <summary>
    /// 释放订阅与 GPU 资源。
    /// </summary>
    public void Detach()
    {
        // 关窗后仍可能收到一次 Activated(失活):此时任何 Window 属性都会抛 COMException,统一由该标志挡住。
        _closed = true;
#if DEBUG || PHOTOVIEWER_BENCHMARK
        _stressHeartbeat?.Stop();
#endif
        DisposeDisplayColor();
        Activated -= OnWindowActivated;
        if (_xamlRoot != null)
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
        }

        _root.RemoveHandler(UIElement.PreviewKeyDownEvent, _previewKeyHandler);
        _root.RemoveHandler(UIElement.PointerPressedEvent, _rootPointerPressed);
        _root.RemoveHandler(UIElement.PointerMovedEvent, _rootPointerMoved);
        _root.RemoveHandler(UIElement.PointerExitedEvent, _rootPointerExited);
        _photo.SizeChanged -= OnPhotoSizeChanged;
        _filterBar.SizeChanged -= OnFilterBarSizeChanged;
        _filterBar.InteractiveBoundsChanged -= UpdateTitleBarChrome;
        DetachNonClientPointerSource();
        _filterBar.PopupOpening -= CloseCardPopups;
        _ratingSources.Dispose();
        _shakeFlyout.Dispose();
        _main.FitToViewRequested -= OnFitToViewRequested;
        _main.PropertyChanged -= OnMainChanged;
        _main.Settings.PresentationChanged -= OnSettingsPresentationChanged;
        _main.FolderVM.PropertyChanged -= OnFolderChanged;
        _main.FolderVM.OpenStateChanged -= UpdateHint;
        _main.FolderVM.FolderAvailabilityChanged -= OnFolderAvailabilityChanged;
        _main.RatingWriteFailedDetailed -= OnRatingWriteFailed;
        _main.RatingNotice -= OnOpenFailed;
        _main.OpenFailed -= OnOpenFailed;
#if PHOTOVIEWER_DINO
        _main.FileVM.SimilarityPanel.PropertyChanged -= OnSimilarityPanelChanged;
        _similarity.LayoutSizeChanged -= RequestShellLayout;
#endif
        AppWindow.Changed -= OnAppWindowChanged;
        _session.Changed -= OnImageChanged;
        _session.Notice -= OnSessionNotice;
        _photo.ViewportChanged -= OnViewportChanged;
        _photo.RenderStateChanged -= OnPhotoRenderStateChanged;
        _controlBar.ContentChanged -= RequestShellLayout;
        _analysis.TileCountChanged -= RequestShellLayout;
        _statusTimer?.Stop();
        _filmstrip.Detach();
#if PHOTOVIEWER_DINO
        _similarity.Detach();
#endif
        _analysis.Detach();
        _filterBar.Detach();
        _controlBar.Detach();
        _navigator.Detach();
        _session.Dispose();
        _titleBarMaterial?.Dispose();
        _filmstripTopEdgeBlur?.Dispose();
        _filmstripTopEdgeBlur = null;
        ReleaseGlassPhotoBridge();
        _photo.Dispose();
    }

    /// <summary>OPEN-05：显式打开时主图回到适应态。</summary>
    private void OnFitToViewRequested() => _photo.FitToView();

    /// <summary>
    /// 打开外部传入的路径(命令行/验收):按 file/dir 构造本地引用后交给共享打开协调器,
    /// 一批只取首个可打开项(OPEN-01);等待打开完成,供验收与命令行使用。
    /// </summary>
    /// <param name="paths">路径集合</param>
    /// <returns>本批处理完成(成功、重复激活或失败提示已上报)后结束的任务。</returns>
    public Task OpenPathsAsync(IEnumerable<string> paths)
        => OpenPathsAsync(paths, OpenRequestSource.CommandLine);

    /// <summary>同上,由调用方给出请求来源(命令行 / 拖放)。</summary>
    /// <param name="paths">路径集合</param>
    /// <param name="source">请求来源</param>
    /// <returns>本批处理完成后的任务。</returns>
    internal Task OpenPathsAsync(IEnumerable<string> paths, OpenRequestSource source)
    {
        var items = WindowsOpenPaths.FromPaths(paths);
        // 等待处理完成:验收与命令行依赖"打开结束后再断言",协调器内部仍按共享规则串行。
        return items.Count == 0
            ? Task.CompletedTask
            : _main.OpenCoordinator.PublishAndWaitAsync(items, source);
    }

    /// <summary>把主窗口前置(重复激活 / 无路径的再次启动);最小化时先还原,全屏态走 Win32 还原。</summary>
    internal void BringToFront()
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        else if (IsFullScreen && hwnd != IntPtr.Zero && IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }

        Activate();
    }

    /// <summary>当前照片或布局变化:换图、换向、刷新提示与窗口标题。</summary>
    private void OnMainChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.CurrentFile):
                _lastFullError = string.Empty;
                _modifierWheel.Reset();
                _trackpadSwipe.Cancel();
                UpdateFocusPoint();
                _session.SetFile(_main.CurrentFile?.File);
                UpdateHint();
                UpdateWindowTitle();
                _controlBar.ApplyCommandState(CommandState());
                break;
            case nameof(MainViewModel.IsRowLayout):
                ApplyLayout();
                ApplyVisibility();
                break;
            case nameof(MainViewModel.IsThumbnailViewVisible):
            case nameof(MainViewModel.IsControlViewVisible):
            case nameof(MainViewModel.IsAnalysisViewVisible):
                ApplyVisibility();
                OnViewportChanged();
                _controlBar.ApplyCommandState(CommandState());
                break;
        }
    }

    /// <summary>文件源变化:目录名进入窗口标题(SHELL-02)。</summary>
    /// <param name="sender">文件源视图模型。</param>
    /// <param name="e">属性变化参数。</param>
    private void OnFolderChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderViewModel.FolderName))
        {
            UpdateWindowTitle();
        }
    }

    /// <summary>解码会话变化:同步展示帧、增强计算态与提示(回调内同步上传,不跨下一次 Changed 持引用)。</summary>
    private void OnImageChanged()
    {
        if (_session.IsCurrentFileDisplayed && !_session.IsSubstitute && _main.CurrentFile is { } ready)
            PixelsReady?.Invoke(ready.File);
        // EXIF 可能晚于主图到达;每次会话变化都重读对焦点,ToggleFit 才能在 F 上按对焦点放大。
        UpdateFocusPoint();
        // 会话自己管理增强态:Image 在增强就绪后返回增强图,切图/清空时立即回到新图或 null。
        // STATE-01：代际让视图区分「缓存命中切图」与「代理↔Full 热替换」,两者可能源尺寸相同。
        _photo.SetImage(_session.Image, _session.Generation);
        _busyPill.Visibility = _session.IsEnhancingVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusToastBottomMargin();
        // IMAGE-03：有代理时 Full 升级失败只走非阻塞提示，不覆盖主图错误标题；同一错误只提示一次。
        if (_session.FullError.Length > 0 && _session.FullError != _lastFullError)
        {
            ShowStatus(_session.FullError);
        }

        _lastFullError = _session.FullError;
        UpdateHint();
        UpdateNavigator();
        UpdateDetailHighlight();
        // TOOLBAR-12：切图/增强（含内存压力下系统关闭增强）后按会话真实状态同步命令图标。
        _controlBar.ApplyCommandState(CommandState());
    }

    /// <summary>SCOPE-02/STATE-03：会话的一次性提示(如内存压力自动关闭增强)走现有提示条。</summary>
    private void OnSessionNotice(string message) => ShowStatus(message);

    /// <summary>把当前文件的 Sony 对焦点同步给共享视口(归一化显示朝向)。</summary>
    private void UpdateFocusPoint()
    {
        var focus = _main.CurrentFile?.ExifData?.SonyFocusPosition;
        if (focus is { ImageWidth: > 0, ImageHeight: > 0 } position)
        {
            _photo.SetFocus(
                position.FocusX / (double)position.ImageWidth,
                position.FocusY / (double)position.ImageHeight);
            return;
        }

        _photo.SetFocus(null, null);
    }

    /// <summary>主图渲染状态变化:导航图与细节预览绿框一起跟随缩放/平移。</summary>
    private void OnPhotoRenderStateChanged()
    {
        if ((_photo.TitleBarSourceFailed && _titleBarMaterial is { IsVisible: true })
            || (_photo.GlassBridgeFailed && _glassPhotoBridgeVisuals.Count > 0))
            _root.DispatcherQueue.TryEnqueue(UpdateBackdropRegions);
        UpdateNavigator();
        UpdateDetailHighlight();
        // TOOLBAR-12：缩放/平移只按当前物理倍率改已有图标色，不重建按钮、不触发布局。
        _controlBar.ApplyCommandState(CommandState());
    }

    /// <summary>星级写回失败:窗口内给可见提示,不保留看似成功的星色(FILM-06)。</summary>
    /// <param name="failure">本次失败的结果、对象与原因。</param>
    private void OnRatingWriteFailed(RatingWriteFailure failure)
        => ShowStatus(StatusMessages.RatingWriteFailed(
            failure.File.Name, failure.Reason, failure.IsPartial));

    /// <summary>STATE-02：共享层上报的打开失败统一用提示条呈现，不弹模态。</summary>
    /// <param name="message">失败提示正文</param>
    private void OnOpenFailed(string message) => ShowStatus(message);

    /// <summary>
    /// 设置展示影响:按共享 <see cref="SettingsChangeImpact"/> 位只刷新对应结构。
    /// 未登记属性(缓存预算文本、诊断)在共享分流里是 <see cref="SettingsChangeImpact.None"/>,在这里整体忽略;
    /// 不按属性名白名单自行判断,避免各端规则分裂。
    /// </summary>
    /// <param name="impact">本次设置变化影响的主屏区域。</param>
    private void OnSettingsPresentationChanged(SettingsChangeImpact impact)
    {
        if (impact == SettingsChangeImpact.None)
        {
            return;
        }

        if ((impact & SettingsChangeImpact.Localization) != 0)
        {
            _contextMenu = BuildContextMenu();
            _root.ContextFlyout = _contextMenu;
            _filterBar.RefreshLocalization();
            _busyPillText.Text = Strings.Hint.Computing;
            _folderStatusText.Text = StatusMessages.FolderUnavailable;
            _folderReopenButton.Content = StatusMessages.ReopenFolder;
            _titleBar.RefreshLocalization();
            UpdateHint();
            ApplyVisibility();
        }

        if ((impact & SettingsChangeImpact.Navigator) != 0)
        {
            UpdateNavigator();
        }

        if ((impact & SettingsChangeImpact.Similarity) != 0)
        {
            ApplyVisibility();
            OnViewportChanged();
        }
    }

    /// <summary>视口或主图适应区的物理像素、LOD 需求变化:驱动代理/全分辨率决策。</summary>
    private void OnViewportChanged()
    {
        var viewport = _photo.PhysicalFitViewport;
        // 分析栏可见时细节预览要 100% 源 → 一并驱动 Full 解码(根 AGENTS 5.1 同口径)
#if DEBUG || PHOTOVIEWER_BENCHMARK
        _session.UpdateViewport(viewport.Width, viewport.Height, _stressFull || _photo.NeedsFull || _main.IsAnalysisViewVisible);
#else
        _session.UpdateViewport(viewport.Width, viewport.Height, _photo.NeedsFull || _main.IsAnalysisViewVisible);
#endif
    }

    /// <summary>选中胶片条卡片(FILM-01:不主动居中)。</summary>
    private void SelectFile(ImageFile file) => _main.FileVM.ThumbnailList.SelectImageCommand(file);

    /// <summary>胶片条卡片评分。</summary>
    private Task RateFile(ImageFile file, int rating) => _main.SetRatingAsync(file, rating);

}
