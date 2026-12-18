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
    private readonly MenuFlyout _contextMenu;
    private ToggleMenuFlyoutItem _thumbnailMenuToggle = null!;
    private ToggleMenuFlyoutItem _analysisMenuToggle = null!;
    private ToggleMenuFlyoutItem _controlMenuToggle = null!;
    private ToggleMenuFlyoutItem _enhanceMenuToggle = null!;
    private readonly Rectangle _detailHighlight;
    private readonly Canvas _highlightLayer;
    private readonly KeyEventHandler _previewKeyHandler;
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
    private bool _windowActive = true;
    private string _captionKey = string.Empty;
    private Rect? _detailHighlightUv;
    private bool _isRowLayout = true;
    private bool _sized;
    private bool _isTitleBarPersistent;
    private double _appIconScale = double.NaN;
    private bool _layingOut;
    private bool _shellLayoutPending;
    private Rect _fitArea;
    /// <summary>列布局文件栏右缘(含相似面板扩宽与分隔线);标题栏不再从这里起,只供文件栏亚克力区段与验收使用。</summary>
    private double _fileBarRight;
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
        _rootPointerMoved = OnRootPointerMoved;
        _rootPointerExited = OnRootPointerExited;
        Title = AppTitle;

        _photo = new WindowsPhotoView();
        _main.FitToViewRequested += OnFitToViewRequested;
        _filmstrip = new WindowsFilmstripView(main, SelectFile, RateFile, ShowRatingSources);
        _filterBar = new WindowsFilterBar(main.FileVM.FilterBar);
        _controlBar = new WindowsControlBar(main, Execute, anchor => ShowRatingSources(main.CurrentFile!, anchor),
            main.OpenExifToolsWindow, CommandState);

        _hintTitle = new TextBlock
        {
            FontSize = WindowsLayout.HintTitleFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.HintTitleForeground),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _hintDetail = new TextBlock
        {
            FontSize = WindowsLayout.HintDetailFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.HintDetailForeground),
            TextAlignment = TextAlignment.Left,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, WindowsLayout.HintRowGap, 0, 0),
        };
        // STATE-01：首屏副标题拆成三段，分隔字两侧的留白由布局给出，文案本身不插空格。
        _hintStartPrefix = HintRow(WindowsLayout.HintDetailForeground);
        _hintStartSeparator = HintRow(WindowsLayout.HintDetailSeparatorForeground);
        _hintStartSeparator.Margin = new Thickness(
            WindowsLayout.HintSeparatorGap, 0, WindowsLayout.HintSeparatorGap, 0);
        _hintStartSuffix = HintRow(WindowsLayout.HintDetailForeground);
        _hintStartDetail = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, WindowsLayout.HintRowGap, 0, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        _hintStartDetail.Children.Add(_hintStartPrefix);
        _hintStartDetail.Children.Add(_hintStartSeparator);
        _hintStartDetail.Children.Add(_hintStartSuffix);
        _hintPanel = new StackPanel
        {
            MaxWidth = WindowsLayout.HintMaxWidth,
            Margin = new Thickness(WindowsLayout.HintInset, 0, WindowsLayout.HintInset, 0),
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
        _statusText = new TextBlock
        {
            FontSize = WindowsLayout.StatusToastFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.StatusToastForeground),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        _statusToast = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.StatusToastBackground),
            CornerRadius = new CornerRadius(WindowsLayout.StatusToastCornerRadius),
            Padding = new Thickness(WindowsLayout.StatusToastPaddingX, WindowsLayout.StatusToastPaddingY,
                WindowsLayout.StatusToastPaddingX, WindowsLayout.StatusToastPaddingY),
            MaxWidth = WindowsLayout.StatusToastMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _statusText,
        };
        // IMAGE-07：增强计算超过门槛才显示“计算中…”药丸，状态由共享会话给出。
        var busyBgColor = WindowsLayout.Token(DesignTokens.ColorImageBusyBackground);
        busyBgColor.A = (byte)Math.Round(255 * DesignTokens.ImageBusySurfaceOpacity);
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
            Child = new TextBlock
            {
                Text = Strings.Hint.Computing,
                FontSize = DesignTokens.ImageBusyFontSize,
                Foreground = new SolidColorBrush(WindowsLayout.StatusToastForeground),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        // STATE-05：已打开目录持续不可用时的非模态状态，沿用状态提示条的颜色、字号与圆角。
        _folderStatusText = new TextBlock
        {
            Text = StatusMessages.FolderUnavailable,
            FontSize = WindowsLayout.StatusToastFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.StatusToastForeground),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _folderReopenButton = new Button
        {
            Content = StatusMessages.ReopenFolder,
            FontSize = WindowsLayout.StatusToastFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.StatusToastForeground),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(WindowsLayout.StatusToastStackGap, 0, 0, 0),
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
            Background = new SolidColorBrush(WindowsLayout.StatusToastBackground),
            CornerRadius = new CornerRadius(WindowsLayout.StatusToastCornerRadius),
            Padding = new Thickness(WindowsLayout.StatusToastPaddingX, WindowsLayout.StatusToastPaddingY,
                WindowsLayout.StatusToastPaddingX, WindowsLayout.StatusToastPaddingY),
            MaxWidth = WindowsLayout.StatusToastMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = folderStatusRow,
        };
        // 短提示叠放在持续状态之上；药丸收起后整组回到距底 24。
        _toastStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, WindowsLayout.StatusToastBottomMargin),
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

        _detailHighlight = new Rectangle
        {
            Stroke = new SolidColorBrush(WindowsLayout.AnalysisHighlightStroke),
            StrokeThickness = WindowsLayout.AnalysisHighlightThickness,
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
        _photoHost = new Grid { Background = new SolidColorBrush(WindowsLayout.ViewerBackground) };
        _photoHost.Children.Add(_photo);
        // 局部玻璃桥接：把主图交换链里的矩形拷成合成表面，让玻璃画刷的背板取到真实照片。
        _glassPhotoBridgeHost = new Grid { IsHitTestVisible = false };
        _photoHost.Children.Add(_glassPhotoBridgeHost);
        // 取样副本补足 VisualSurface 看不到的交换链像素，上方的 XAML 仍按原顺序叠合。
        _photoHost.Children.Add(_titleBarPhotoSource);
        _photoHost.Children.Add(_highlightLayer);
        _photoHost.Children.Add(_fitOverlay);

#if PHOTOVIEWER_DINO
        _similarity = new WindowsSimilarityPanel(main, RateFile, ShowRatingSources);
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
            Background = new SolidColorBrush(WindowsLayout.ViewerBackground),
            RequestedTheme = ElementTheme.Dark,
            IsTabStop = true,
            ContextFlyout = _contextMenu,
            AllowDrop = true,
        };
        _ratingSources = new WindowsRatingSourcesFlyout(main, _root, () => WindowsWorkArea.VisibleBoundsIn(_root, this));
        _filterBar.PopupOpening += _ratingSources.Close;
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
        // 快捷键在根元素预处置:冒泡阶段的焦点路径(ScrollViewer/按钮先处理方向键等)不再决定快捷键是否生效。
        _root.AddHandler(UIElement.PreviewKeyDownEvent, _previewKeyHandler, handledEventsToo: true);
        // 标题栏显隐只靠指针位置;主图/控件会吃掉 PointerMoved,因此在根元素用 handledEventsToo 收。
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

    /// <summary>
    /// 释放订阅与 GPU 资源。
    /// </summary>
    public void Detach()
    {
        // 关窗后仍可能收到一次 Activated(失活):此时任何 Window 属性都会抛 COMException,统一由该标志挡住。
        _closed = true;
        _stressHeartbeat?.Stop();
        DisposeDisplayColor();
        Activated -= OnWindowActivated;
        if (_xamlRoot != null)
        {
            _xamlRoot.Changed -= OnXamlRootChanged;
        }

        _root.RemoveHandler(UIElement.PreviewKeyDownEvent, _previewKeyHandler);
        _root.RemoveHandler(UIElement.PointerMovedEvent, _rootPointerMoved);
        _root.RemoveHandler(UIElement.PointerExitedEvent, _rootPointerExited);
        _photo.SizeChanged -= OnPhotoSizeChanged;
        _filterBar.SizeChanged -= OnFilterBarSizeChanged;
        _filterBar.InteractiveBoundsChanged -= UpdateTitleBarChrome;
        DetachNonClientPointerSource();
        _filterBar.PopupOpening -= _ratingSources.Close;
        _ratingSources.Dispose();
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
    /// 执行命令(可复用的命令交给共享 ControlViewModel,视口相关命令由壳实现)。
    /// </summary>
    /// <param name="command">命令标识</param>
    public void Execute(string command)
    {
        switch (command)
        {
            case "Open":
                OpenFilePicker();
                return;
            case "Fit":
                // EXIF 可能异步晚到：执行适应/100% 前刷新一次对焦点。
                UpdateFocusPoint();
                _photo.ToggleFit();
                return;
            case "ZoomInPreset":
                ZoomPreset(+1);
                return;
            case "ZoomOutPreset":
                ZoomPreset(-1);
                return;
            case "ZoomInScale":
                _photo.ZoomBy(1.25);
                return;
            case "ZoomOutScale":
                _photo.ZoomBy(0.8);
                return;
            case "ToggleEnhance":
                ToggleEnhance();
                return;
        }

        // Exchange 由共享命令直接写 CurrentFile:上一张为空时会把当前照片置空,
        // 与其他三端一样按键不动作,而不是落进共享实现。
        if (command == "Exchange" && _main.LastFile == null)
        {
            return;
        }

        // Open / Previous / Next / Exchange / SetRating0-5 与视口无关,直接复用共享命令实现
        var shared = _main.ControlVM.GetCommandByName(command);
        if (shared == null)
        {
            // 命令标识来自可编辑设置;未知命令记录后忽略,不能把异常抛过 COM 边界。
            NativeStartupLog.Write($"命令分发缺少「{command}」,已忽略。");
            return;
        }

        shared.Execute(Unit.Default);
    }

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

    private void ShowRatingSources(ImageFile file, Button anchor)
    {
        bool controlBarAnchor = ReferenceEquals(anchor, _controlBar.RatingZeroButton);
        _ratingSources.Show(file, anchor, controlBarAnchor, _isRowLayout);
    }

    /// <summary>
    /// 构建文件栏:筛选条 + 胶片条;AI 版另有相似聚类面板。子控件按 <see cref="LayoutShell"/> 算出的矩形绝对落位:
    /// 行布局筛选条横跨整行、相似面板从胶片栏右端切出;列布局筛选条与胶片栏占 110 主列,相似面板接在主列右侧。
    /// 标准版不创建相似面板,不占位也不留空槽(EDITION-02)。栏背景由交换链内亚克力绘制,这里只铺透明命中底。
    /// </summary>
    private Grid BuildFilePane()
    {
        var pane = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        PlaceAbsolute(_filterBar);
        PlaceAbsolute(_filmstrip);
        // 列布局顶部渐糊层:压在胶片栏上、筛选条下,只模糊滚动到筛选区下方的卡片。
        _filmstripTopEdgeBlurHost = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        PlaceAbsolute(_filmstripTopEdgeBlurHost);
        // 筛选条压在胶片带之上（行布局两者同带并排，列布局筛选条固定在上缘）。
        pane.Children.Add(_filmstrip);
        pane.Children.Add(_filmstripTopEdgeBlurHost);
        pane.Children.Add(_filterBar);
        pane.Children.Add(_fileHeader);
#if PHOTOVIEWER_DINO
        PlaceAbsolute(_similarity);
        pane.Children.Add(_similarity);
#endif
        return pane;
    }

    /// <summary>
    /// 列布局文件栏顶部的常态静态层(SHELL-02):筛选条上方 0..32 带显示应用图标与当前文件夹名,
    /// 标题栏出现时隐藏并由标题栏在同一坐标绘制图标与完整标题;纯展示,不参与命中。
    /// </summary>
    /// <returns>静态层容器、图标与文件夹名文本。</returns>
    private static (Grid Header, Image Icon, TextBlock Title) BuildFileHeader()
    {
        var icon = new Image
        {
            Width = WindowsLayout.TitleBarIconSize,
            Height = WindowsLayout.TitleBarIconSize,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(WindowsLayout.TitleBarIconLeftInset, 0, 0, 0),
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false,
        };
        var title = new TextBlock
        {
            Text = AppTitle,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(WindowsLayout.TitleBarTitleLeftInset, 0, WindowsLayout.TitleBarTrailingInset, 0),
            MaxWidth = MainScreenLayout.FileBarContentWidth
                - WindowsLayout.TitleBarTitleLeftInset - WindowsLayout.TitleBarTrailingInset,
            IsHitTestVisible = false,
        };
        if (Application.Current.Resources.TryGetValue("CaptionTextBlockStyle", out var value) && value is Style style)
        {
            title.Style = style;
        }

        var header = new Grid
        {
            Width = MainScreenLayout.FileBarContentWidth,
            Height = WindowsLayout.TitleBarHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        header.Children.Add(icon);
        header.Children.Add(title);
        return (header, icon, title);
    }

    /// <summary>列布局文件栏顶部静态层显隐:只在列布局、文件栏可见且标题栏收起时显示。</summary>
    private void UpdateFileHeaderVisibility()
    {
        bool show = !_isRowLayout && _main.IsThumbnailViewVisible && !_titleBar.IsVisible;
        _fileHeader.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>静态层文案:当前文件夹名,空时取当前文件名,再空取应用名;无当前文件时取应用名。</summary>
    /// <returns>文件夹名或应用名。</returns>
    private string BuildFileHeaderTitle()
    {
        if (_main.CurrentFile == null)
        {
            return AppTitle;
        }

        var folder = _main.FolderVM.FolderName?.Trim();
        if (!string.IsNullOrEmpty(folder))
        {
            return folder;
        }

        var name = _main.CurrentFile.Name?.Trim();
        return string.IsNullOrEmpty(name) ? AppTitle : name;
    }

    /// <summary>按当前 DPI 从 icon.ico 重载标题栏与文件栏顶部静态层的应用图标;比例未变时不重复加载。</summary>
    /// <param name="scale">目标栅格化比例;null 表示取当前 XamlRoot。</param>
    private void UpdateAppIconImages(double? scale = null)
    {
        var target = scale ?? _root.XamlRoot?.RasterizationScale ?? 1.0;
        if (!double.IsNaN(_appIconScale) && Math.Abs(_appIconScale - target) < 0.01)
        {
            return;
        }

        _appIconScale = target;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, WindowIconFileName);
        var source = WindowsTitleBar.LoadAppIcon(path, target);
        _titleBar.SetIconSource(source);
        _fileHeaderIcon.Source = source;
    }

    /// <summary>栏位分隔线(SHELL-01/SHELL-12):1 点 <c>color.divider</c>,不参与命中。</summary>
    /// <returns>分隔线元素。</returns>
    private static Border CreateDivider() => new()
    {
        Background = new SolidColorBrush(WindowsLayout.Divider),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
    };

    /// <summary>按左上角绝对落位的元素:位置由外边距给出,尺寸由显式宽高给出。</summary>
    /// <param name="element">待落位的元素。</param>
    private static void PlaceAbsolute(FrameworkElement element)
    {
        element.HorizontalAlignment = HorizontalAlignment.Left;
        element.VerticalAlignment = VerticalAlignment.Top;
    }

    /// <summary>把元素落到给定矩形(父元素坐标)。</summary>
    /// <param name="element">元素。</param>
    /// <param name="x">左缘。</param>
    /// <param name="y">上缘。</param>
    /// <param name="width">宽。</param>
    /// <param name="height">高。</param>
    private static void Place(FrameworkElement element, double x, double y, double width, double height)
    {
        var margin = new Thickness(x, y, 0, 0);
        if (element.Margin != margin)
        {
            element.Margin = margin;
        }

        width = Math.Max(0, width);
        height = Math.Max(0, height);
        if (element.Width != width)
        {
            element.Width = width;
        }

        if (element.Height != height)
        {
            element.Height = height;
        }
    }

    /// <summary>把元素落到共享几何矩形。</summary>
    /// <param name="element">元素。</param>
    /// <param name="rect">目标矩形(父元素坐标)。</param>
    private static void Place(FrameworkElement element, LayoutRect rect)
        => Place(element, rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>
    /// 构建右键菜单(工具/设置窗口入口)。MENU-06:每项带语义前置图标,
    /// 勾选项(ToggleMenuFlyoutItem)同样带图标 —— WinUI 1.8 的 ToggleMenuFlyoutItem 与本机模板
    /// 都支持 Icon(CheckedWithIcon/UncheckedWithIcon 状态),勾选列与图标列并存,勾选不只靠图标表达。
    /// </summary>
    private MenuFlyout BuildContextMenu()
    {
        var menu = new MenuFlyout();
        var state = new PhotoMenuState(
            _main.CurrentFile != null, _main.IsThumbnailViewVisible, _main.IsAnalysisViewVisible,
            _main.IsControlViewVisible, _session.IsEnhanced);
        int group = -1;
        foreach (var entry in PhotoMenuCatalog.Build(state, includeOpenFile: true))
        {
            if (entry.Group != group)
            {
                if (group >= 0) menu.Items.Add(new MenuFlyoutSeparator());
                group = entry.Group;
            }
            switch (entry.Id)
            {
                case PhotoMenuItemId.OpenFile:
                    var openFile = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.DocumentGlyph) };
                    openFile.Click += (_, _) => OpenFilePicker();
                    menu.Items.Add(openFile);
                    break;
                case PhotoMenuItemId.OpenFolder:
                    var openFolder = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.FolderGlyph) };
                    openFolder.Click += (_, _) => OpenFilePicker(pickFolder: true);
                    menu.Items.Add(openFolder);
                    break;
                case PhotoMenuItemId.Filmstrip:
                    _thumbnailMenuToggle = ToggleItem(entry, WindowsIcons.PhotosGlyph);
                    _thumbnailMenuToggle.Click += (_, _) => _main.ToggleThumbnailView();
                    menu.Items.Add(_thumbnailMenuToggle);
                    break;
                case PhotoMenuItemId.Analysis:
                    _analysisMenuToggle = ToggleItem(entry, WindowsIcons.AnalysisGridGlyph);
                    _analysisMenuToggle.Click += (_, _) => _main.ToggleAnalysisView();
                    menu.Items.Add(_analysisMenuToggle);
                    break;
                case PhotoMenuItemId.ControlBar:
                    _controlMenuToggle = ToggleItem(entry, WindowsIcons.SliderGlyph);
                    _controlMenuToggle.Click += (_, _) => _main.ToggleControlView();
                    menu.Items.Add(_controlMenuToggle);
                    break;
                case PhotoMenuItemId.Enhance:
                    _enhanceMenuToggle = ToggleItem(entry, WindowsIcons.EnhanceGlyph);
                    _enhanceMenuToggle.Click += (_, _) => ToggleEnhance();
                    menu.Items.Add(_enhanceMenuToggle);
                    break;
                case PhotoMenuItemId.Tools:
                    var tools = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.ToolsGlyph) };
                    tools.Click += (_, _) => _main.OpenToolsWindow();
                    menu.Items.Add(tools);
                    break;
                case PhotoMenuItemId.Settings:
                    var settings = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.SettingsGlyph) };
                    settings.Click += (_, _) => _main.OpenSettingWindow();
                    menu.Items.Add(settings);
                    break;
            }
        }

        menu.Opening += (_, _) =>
        {
            _ratingSources.Close();
            _thumbnailMenuToggle.IsChecked = _main.IsThumbnailViewVisible;
            _analysisMenuToggle.IsChecked = _main.IsAnalysisViewVisible;
            _controlMenuToggle.IsChecked = _main.IsControlViewVisible;
            _enhanceMenuToggle.IsChecked = _session.IsEnhanced;
            // MENU-07：无当前照片时雾天增强置灰，其余项照常可用。
            _enhanceMenuToggle.IsEnabled = _main.CurrentFile != null;
        };
        return menu;
    }

    /// <summary>共享目录的勾选项落成 WinUI 开关项：文案、勾选与前置图标来自同一项（MENU-06）。</summary>
    private static ToggleMenuFlyoutItem ToggleItem(PhotoMenuItem entry, string glyph) => new()
    {
        Text = entry.Text,
        IsChecked = entry.Checked,
        IsEnabled = entry.Enabled,
        Icon = MenuGlyph(glyph),
    };

    /// <summary>MENU-06:菜单项的语义前置图标(系统 Fluent 字形,尺寸随原生菜单图标列)。</summary>
    /// <param name="glyph">字形码位。</param>
    /// <returns>可直接作为 <c>MenuFlyoutItem.Icon</c> 的图标元素。</returns>
    private static FontIcon MenuGlyph(string glyph) => new()
    {
        FontFamily = new FontFamily(WindowsIcons.RegularFontFamily),
        Glyph = glyph,
        FontSize = DesignTokens.MenuIconFontSize,
    };

    /// <summary>
    /// 去掉系统标题栏、保留系统边框与缩放边缘(SHELL-02):内容顶到窗口上边缘,
    /// 拖动区由登记的系统 caption 承担,窗口按钮自绘。全屏态由 <see cref="ToggleFullScreenWindow"/>
    /// 切到系统的 <see cref="FullScreenPresenter"/>。
    /// </summary>
    private void ConfigureTitleBar()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            throw new InvalidOperationException("原生壳要求 OverlappedPresenter,无法配置悬停标题栏。");
        }

        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        NativeStartupLog.Write("title bar: 系统标题栏已移除,使用悬停显示的自绘标题栏");
    }

    /// <summary>最小化窗口(自绘最小化按钮;全屏态用 Win32 最小化,呈现器保持全屏)。</summary>
    private void MinimizeWindow()
    {
        if (_closed)
        {
            return;
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
            return;
        }

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, SwMinimize);
        }
    }

    /// <summary>最大化 / 还原窗口(全屏态下先退出全屏并最大化)。</summary>
    private void ToggleMaximizeWindow()
    {
        if (_closed)
        {
            return;
        }

        if (IsFullScreen)
        {
            RunWithoutWindowTransitions(() =>
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                EnsureOverlappedChrome();
                if (AppWindow.Presenter is OverlappedPresenter overlapped
                    && overlapped.State != OverlappedPresenterState.Maximized)
                {
                    overlapped.Maximize();
                }
            });
            SyncTitleBarState();
            UpdateTitleBarChrome();
            return;
        }

        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        if (presenter.State == OverlappedPresenterState.Maximized)
        {
            presenter.Restore();
        }
        else
        {
            presenter.Maximize();
        }
    }

    /// <summary>全屏 / 退出全屏(SHELL-03):切系统全屏呈现器,退出时由系统回到进入前的窗口态。</summary>
    private void ToggleFullScreenWindow()
    {
        if (_closed)
        {
            return;
        }

        if (IsFullScreen)
        {
            ExitFullScreen();
            return;
        }

        RunWithoutWindowTransitions(() => AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen));
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>退出全屏:切回普通呈现器并恢复自绘标题栏外观。</summary>
    private void ExitFullScreen()
    {
        RunWithoutWindowTransitions(() =>
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            EnsureOverlappedChrome();
        });
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>系统还原全屏窗口时同步标题栏与窗口外观。</summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange) _displayColor?.Refresh();
        if (!args.DidPresenterChange && !args.DidSizeChange && !args.DidVisibilityChange)
        {
            return;
        }

        EnsureOverlappedChrome();
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>
    /// 在关闭窗口过渡动画的窗口上执行窗口态切换:切呈现器前把 <c>DWMWA_TRANSITIONS_FORCEDISABLED</c>
    /// 置 1,切完恢复,进全屏与退出全屏都不播系统缩放/淡出动画(SHELL-03)。
    /// </summary>
    /// <param name="action">窗口态切换</param>
    private void RunWithoutWindowTransitions(Action action)
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == IntPtr.Zero)
        {
            action();
            return;
        }

        var disabled = 1;
        DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int));
        try
        {
            action();
        }
        finally
        {
            disabled = 0;
            DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int));
        }
    }

    /// <summary>
    /// 防御性恢复普通窗口外观(SHELL-02):呈现器回到 <see cref="OverlappedPresenter"/> 后
    /// 必须仍是有边框、无系统标题栏的自绘标题栏形态。
    /// </summary>
    private void EnsureOverlappedChrome()
    {
        if (!_closed && AppWindow.Presenter is OverlappedPresenter presenter && (!presenter.HasBorder || presenter.HasTitleBar))
        {
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        }
    }

    /// <summary>
    /// 设窗口图标(SHELL-02):Win11 任务栏悬停缩略浮窗读窗口图标,不走 EXE 资源,
    /// 因此用随输出复制的 icon.ico 显式设置一次;缺失时只记诊断,不阻塞启动。
    /// </summary>
    private void ApplyWindowIcon()
    {
        if (_windowIconApplied)
        {
            return;
        }

        _windowIconApplied = true;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, WindowIconFileName);
        if (!System.IO.File.Exists(path))
        {
            NativeStartupLog.Write($"window icon: 缺少 {path},任务栏缩略浮窗将回落到系统默认图标");
            return;
        }

        try
        {
            AppWindow.SetIcon(path);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("设置窗口图标失败", ex);
        }
    }

    /// <summary>窗口首次布局完成后设定初始尺寸并让根元素获得键盘焦点。</summary>
    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        InitializeDisplayColor();
        if (_xamlRoot == null)
        {
            // 跨屏/缩放变化时逻辑尺寸可能不变,只能从 XamlRoot.Changed 拿到新的物理倍率。
            _xamlRoot = _root.XamlRoot;
            if (_xamlRoot != null)
            {
                _xamlRoot.Changed += OnXamlRootChanged;
            }

            _filterBar.SizeChanged += OnFilterBarSizeChanged;
            _filterBar.InteractiveBoundsChanged += UpdateTitleBarChrome;
        }

        if (!_sized)
        {
            _sized = true;
            var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
            AppWindow.Resize(new SizeInt32(
                (int)Math.Round(WindowsLayout.DefaultWindowWidth * scale),
                (int)Math.Round(WindowsLayout.DefaultWindowHeight * scale)));
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = (int)Math.Round(WindowsLayout.MinWindowWidth * scale);
                presenter.PreferredMinimumHeight = (int)Math.Round(WindowsLayout.MinWindowHeight * scale);
            }
        }

        _root.Focus(FocusState.Programmatic);
        ApplyWindowIcon();
        UpdateAppIconImages();
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>窗口尺寸变化:同步方向判定后按新尺寸重排外壳(含相似面板宽度、标题栏跨度与拖动区)。</summary>
    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _ratingSources.Close();
        _main.UpdateScreenOrientation(e.NewSize.Width, e.NewSize.Height);
        LayoutShell();
    }

    /// <summary>主图视图尺寸变化:重算标题栏与其重叠的背板区段。</summary>
    /// <param name="sender">主图视图</param>
    /// <param name="e">尺寸变化参数</param>
    private void OnPhotoSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarChrome();

    /// <summary>跨屏栅格化比例变化时重载图标并重算物理拖动区,即使逻辑窗口尺寸不变。</summary>
    /// <param name="sender">当前 XAML 根</param>
    /// <param name="args">根布局变化参数</param>
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateAppIconImages();
        UpdateTitleBarChrome();
    }

    /// <summary>筛选条完成换向布局后重算筛选挖空与标题可用宽,避免使用布局前的旧尺寸。</summary>
    /// <param name="sender">筛选条</param>
    /// <param name="args">布局尺寸变化参数</param>
    private void OnFilterBarSizeChanged(object sender, SizeChangedEventArgs args) => UpdateTitleBarChrome();

    /// <summary>换向:各栏位切换主轴方向后按新几何重排(SHELL-01:只重排,不重建视图、不重载照片)。</summary>
    private void ApplyLayout()
    {
        _ratingSources.Close();
        _isRowLayout = _main.IsRowLayout;
        _filmstrip.SetOrientation(_isRowLayout);
        _filterBar.SetOrientation(_isRowLayout);
        _controlBar.SetOrientation(_isRowLayout);
#if PHOTOVIEWER_DINO
        _similarity.SetOrientation(_isRowLayout);
#endif
        _analysis.SetOrientation(_isRowLayout);
        // 构造期 ActualWidth/Height 还是 0;此时别更新方向,否则 Auto 布局会先按竖屏建一遍再切列布局。
        if (_root.ActualWidth > 0 && _root.ActualHeight > 0)
        {
            _main.UpdateScreenOrientation(_root.ActualWidth, _root.ActualHeight);
        }

        LayoutShell();
    }

    /// <summary>栏位显隐(跨会话持久化 SHELL-04;分析栏仍为会话态)。</summary>
    private void ApplyVisibility()
    {
        // 由 ToggleButton.Checked / 设置变化直接调用,异常一旦跨 COM 边界就是进程级崩溃,这里兜住。
        try
        {
            _ratingSources.Close();
            _filePane.Visibility = _main.IsThumbnailViewVisible ? Visibility.Visible : Visibility.Collapsed;
            _controlBar.Visibility = _main.IsControlViewVisible ? Visibility.Visible : Visibility.Collapsed;
            _analysis.Visibility = _main.IsAnalysisViewVisible ? Visibility.Visible : Visibility.Collapsed;
#if PHOTOVIEWER_DINO
            _similarity.Visibility = _main.FileVM.IsSimilarityPanelOpen ? Visibility.Visible : Visibility.Collapsed;
#endif

            UpdateDetailHighlight();
            if (!_main.IsThumbnailViewVisible)
            {
                // 隐藏胶片条即废弃未完成的定位目标(FILM-03)
                _filmstrip.CancelLocate();
            }

            LayoutShell();
            SaveUiPreferences();
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("apply visibility", ex);
        }
    }

    /// <summary>栏位内容尺寸变化(控制栏分组、分析栏瓦片数)后合并到下一轮重排,避免一轮内多次通知反复落位。</summary>
    private void RequestShellLayout()
    {
        if (_shellLayoutPending || _closed)
        {
            return;
        }

        _shellLayoutPending = true;
        UiDispatcher.Post(() =>
        {
            _shellLayoutPending = false;
            LayoutShell();
        }, UiPriority.Normal);
    }

    /// <summary>
    /// 宽形态外壳排布(SHELL-01、SHELL-11、SHELL-12):分区取共享 <see cref="ShellPaneLayout.Partition"/>,
    /// 主图视图恒铺满窗口、适应区为分区里的主图矩形;文件栏与工具区浮在主图上,
    /// 背景由交换链内亚克力绘制(<see cref="UpdateBackdropRegions"/>),工具区只在朝主图一侧画一条分隔线。
    /// 行布局窄宽度常驻标题栏(SHELL-02)按安全区顶边让出 32 点,文件栏整体下移、主图适应区随之让位。
    /// </summary>
    private void LayoutShell()
    {
        double width = _root.ActualWidth;
        double height = _root.ActualHeight;
        if (_closed || _layingOut || width <= 0 || height <= 0)
        {
            return;
        }

        _layingOut = true;
        try
        {
            bool row = _main.IsRowLayout;
            bool fileVisible = _main.IsThumbnailViewVisible;
            bool controlVisible = _main.IsControlViewVisible;
            bool analysisVisible = _main.IsAnalysisViewVisible;

            // SHELL-02：筛选组与窗口按钮实际相交时改为文件栏上方常驻通栏；筛选几何只取共享计算,不等布局回读。
            var rowFilter = _filterBar.ComputeFrames(true, width);
            double filterRight = WindowsFilterBar.ShowsSimilarityToggle ? rowFilter.Toggle.MaxX : rowFilter.Control.MaxX;
            bool persistent = TitleBarLayout.IsPersistent(row, fileVisible, IsFullScreen,
                rowFilter.Control.X, filterRight, width - _titleBar.ButtonsWidth, width);
            if (_isTitleBarPersistent != persistent)
            {
                _isTitleBarPersistent = persistent;
                RefreshTitleBarVisibility();
            }

            var safe = new EdgeInsets(0, persistent ? WindowsLayout.TitleBarHeight : 0, 0, 0);
            var filterFrames = row ? rowFilter : _filterBar.ComputeFrames(false, MainScreenLayout.FileBarContentWidth);
            double filterMain = filterFrames.MainLength;

            double similarityWidth = 0;
#if PHOTOVIEWER_DINO
            bool similarityOpen = fileVisible && _main.FileVM.IsSimilarityPanelOpen;
            var similarityPanel = _main.FileVM.SimilarityPanel;
            _similarity.SetAvailableWidth(width, similarityPanel.HasItems, similarityPanel.SimilarItems.Count);
            similarityWidth = similarityOpen && !double.IsNaN(_similarity.Width) ? _similarity.Width : 0;
#endif
            double fileMain = fileVisible
                ? MainScreenLayout.FileBarMainLength(row, filterMain, row ? 0 : similarityWidth)
                : 0;

            bool joined = controlVisible && analysisVisible;
            _controlBar.SetJoined(joined);
            _analysis.SetJoinedToControls(joined);
            var document = _controlBar.MeasureDocument(row, row ? width : height, joined);
            double controlMain = controlVisible
                ? MainScreenLayout.ControlBarMainLength(row ? document.Height : document.Width)
                : 0;
            double analysisMain = row ? width : height;
            double analysisCross = analysisVisible
                ? ToolRegionGeometry.AnalysisWidth(
                    AnalysisPanelGeometry.TileSize(analysisMain, Math.Max(1, _analysis.TileCount)), joined)
                : 0;
            analysisCross = ToolRegionGeometry.FitAnalysis(analysisCross, row ? height - safe.Top - safe.Bottom : width, fileMain, controlMain);
            if (joined && analysisCross == 0)
            {
                _controlBar.SetJoined(false);
                _analysis.SetJoinedToControls(false);
                document = _controlBar.MeasureDocument(row, analysisMain, false);
                controlMain = MainScreenLayout.ControlBarMainLength(row ? document.Height : document.Width);
            }
            analysisVisible = analysisCross > 0;
            _analysis.Visibility = analysisVisible ? Visibility.Visible : Visibility.Collapsed;

            var panes = ShellPaneLayout.Partition(row, width, height, safe, fileMain, controlMain, analysisCross);

            // 文件栏:筛选条在内容区顶端,胶片带接在其下;列布局相似面板接在 110 主列右侧,行布局从胶片带右端切出。
            var content = panes.FileContent;
            double paneWidth = row ? content.Width : Math.Max(0, fileMain - MainScreenLayout.Divider - content.X);
            Place(_filePane, content.X, content.Y, paneWidth, content.Height);
            double filterWidth = row ? content.Width : MainScreenLayout.FileBarContentWidth;
            Place(_filterBar, 0, 0, filterWidth, filterMain);
            if (row)
            {
                Place(_filmstrip, 0, filterMain, Math.Max(0, content.Width - similarityWidth), MainScreenLayout.FilmstripBand);
                _filmstrip.SetTopLeadInset(0);
                HideFilmstripTopEdgeBlur();
            }
            else
            {
                // 胶片栏从文件栏顶缘起铺:列表前导内边距让筛选区,滚动条也退到筛选区下方。
                Place(_filmstrip, 0, 0, MainScreenLayout.FileBarContentWidth, content.Height);
                _filmstrip.SetTopLeadInset(filterMain);
                if (fileVisible && TransparencyEffectsEnabled())
                {
                    double blurHeight = Math.Max(1, filterMain);
                    Place(_filmstripTopEdgeBlurHost, 0, 0, MainScreenLayout.FileBarContentWidth, blurHeight);
                    _filmstripTopEdgeBlurHost.Visibility = Visibility.Visible;
                    EnsureFilmstripTopEdgeBlur();
                    _filmstripTopEdgeBlur?.Configure(MainScreenLayout.FileBarContentWidth, blurHeight);
                }
                else
                {
                    HideFilmstripTopEdgeBlur();
                }
            }
#if PHOTOVIEWER_DINO
            if (similarityWidth > 0)
            {
                if (row)
                {
                    Place(_similarity, content.Width - similarityWidth, filterMain, similarityWidth, MainScreenLayout.FilmstripBand);
                }
                else
                {
                    Place(_similarity, MainScreenLayout.FileBarContentWidth, filterMain, similarityWidth,
                        Math.Max(0, content.Height - filterMain));
                }
            }
#endif
            _fileDivider.Visibility = fileVisible ? Visibility.Visible : Visibility.Collapsed;
            Place(_fileDivider, panes.FileDivider);
            _fileBarRight = fileVisible && !row ? panes.FileDivider.MaxX : 0;
            _fileBackdrop = fileVisible
                ? (row
                    ? new LayoutRect(0, 0, width, panes.FileDivider.MaxY)
                    : new LayoutRect(0, 0, panes.FileDivider.MaxX, height))
                : default;

            // SHELL-12：宽形态按栏位显隐铺连续材质，工具区只画朝主图的外边界。
            var toolRegion = panes.ControlBackground;
            bool toolVisible = (analysisVisible || controlVisible) && toolRegion.Width > 0 && toolRegion.Height > 0;
            _toolHitArea.Visibility = toolVisible ? Visibility.Visible : Visibility.Collapsed;
            Place(_toolHitArea, toolRegion);
            _toolBackdrop = toolVisible ? toolRegion : default;
            _controlDivider.Visibility = toolVisible ? Visibility.Visible : Visibility.Collapsed;
            if (row)
            {
                Place(_controlDivider, toolRegion.X, toolRegion.Y, toolRegion.Width, MainScreenLayout.Divider);
            }
            else
            {
                Place(_controlDivider, toolRegion.X, 0, MainScreenLayout.Divider, height);
            }

            if (analysisVisible)
            {
                Place(_analysis, panes.Analysis);
            }

            if (controlVisible)
            {
                Place(_controlBar, panes.ControlContent);
            }

            // SHELL-11：适应区 = 分区里的主图矩形;主图视图本身铺满窗口。
            var photo = panes.Photo;
            _fitArea = new Rect(photo.X, photo.Y, photo.Width, photo.Height);
            _photo.SetFitInsets(new EdgeInsets(
                Math.Max(0, photo.X), Math.Max(0, photo.Y),
                Math.Max(0, width - photo.MaxX), Math.Max(0, height - photo.MaxY)));
            Place(_fitOverlay, photo);
            // 细节预览绿框只画在适应区内:栏位背景在交换链里,XAML 绿框越界会透出在栏位上。
            _highlightLayer.Clip = new RectangleGeometry { Rect = _fitArea };
            UpdateStatusToastWidth();
        }
        finally
        {
            _layingOut = false;
        }

        UpdateFileHeaderVisibility();
        UpdateTitleBarChrome();
    }

    /// <summary>创建(或复用)列布局胶片栏顶部渐糊视觉;宿主尚未进树或创建失败时保持无模糊。</summary>
    private void EnsureFilmstripTopEdgeBlur()
    {
        if (_filmstripTopEdgeBlur is not null || _closed)
        {
            return;
        }

        try
        {
            _filmstripTopEdgeBlur = new WindowsFilmstripTopEdgeBlur(_filmstripTopEdgeBlurHost);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("filmstrip top edge blur", ex);
        }
    }

    /// <summary>收起列布局胶片栏顶部渐糊(行布局、栏位隐藏或系统关闭透明效果)。</summary>
    private void HideFilmstripTopEdgeBlur()
    {
        _filmstripTopEdgeBlurHost.Visibility = Visibility.Collapsed;
        _filmstripTopEdgeBlur?.Hide();
    }

    /// <summary>系统是否开启透明效果;读取失败按开启处理,只影响顶部渐糊的显隐。</summary>
    /// <returns>开启时为 true。</returns>
    private bool TransparencyEffectsEnabled()
    {
        try
        {
            return _uiSettings.AdvancedEffectsEnabled;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>读取栏位显隐的平台偏好(SHELL-04);缺失时保留共享默认值。</summary>
    private void LoadUiPreferences()
    {
        if (_viewState.GetBool(WindowsNativePreferences.ShowFilmKey) is { } showFilm)
        {
            _main.IsThumbnailViewVisible = showFilm;
        }

        if (_viewState.GetBool(WindowsNativePreferences.ShowControlsKey) is { } showControls)
        {
            _main.IsControlViewVisible = showControls;
        }

        _preferencesLoaded = true;
    }

    /// <summary>写入栏位显隐的平台偏好;首帧读取前不写入。</summary>
    private void SaveUiPreferences()
    {
        if (!_preferencesLoaded)
        {
            return;
        }

        _viewState.SetBool(WindowsNativePreferences.ShowFilmKey, _main.IsThumbnailViewVisible);
        _viewState.SetBool(WindowsNativePreferences.ShowControlsKey, _main.IsControlViewVisible);
    }

#if PHOTOVIEWER_DINO
    /// <summary>相似面板内容变化时同步宽度(项数会改变行布局切出的宽度)。</summary>
    private void OnSimilarityPanelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SimilarityPanelViewModel.HasItems)
            or nameof(SimilarityPanelViewModel.SimilarItems)
            or nameof(SimilarityPanelViewModel.ShowActionArea))
        {
            RequestShellLayout();
        }
    }
#endif

    /// <summary>窗口失焦收起标题栏并撤掉分析栏绿框;重新激活后设真实窗口图标。</summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (_closed)
        {
            return;
        }

        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            HandleWindowDeactivated();
            return;
        }

        _windowActive = true;
        RefreshTitleBarVisibility();
        ApplyWindowIcon();
    }

    internal void SimulateWindowDeactivatedForAcceptance() => HandleWindowDeactivated();

    /// <summary>验收:恢复活动态(真实路径由 <c>Activated</c> 事件驱动)。</summary>
    internal void SimulateWindowActivatedForAcceptance()
    {
        _windowActive = true;
        RefreshTitleBarVisibility();
    }

    private void HandleWindowDeactivated()
    {
        if (_closed)
        {
            return;
        }

        _windowActive = false;
        _pointerInside = false;
        _pointerY = double.NaN;
        _nonClientHover = false;
        _moveSizeActive = false;
        RefreshTitleBarVisibility();
        _analysis.ClearPreviewHighlight();
    }

    /// <summary>指针在内容区移动:进入顶部热区显示标题栏,移出热区收起。</summary>
    /// <param name="sender">根元素</param>
    /// <param name="e">指针事件参数</param>
    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(_root).Position;
        _pointerY = position.Y;
        _pointerInside = position.X >= 0 && position.Y >= 0
            && position.X <= _root.ActualWidth && position.Y <= _root.ActualHeight;
        // 内容区收到了该位置的移动 ⇒ 指针不在（高度只有一条标题栏的）caption 带里。
        if (_pointerY > WindowsLayout.TitleBarHeight)
        {
            _nonClientHover = false;
        }

        RefreshTitleBarVisibility();
    }

    /// <summary>
    /// 指针离开根元素:去往本窗口 caption 非客户区(位置仍在内容区内且顶层命中仍为本窗口)不算离开窗口,
    /// 真正移出窗口或滑入上方遮挡窗口才收起标题栏;位置落在热区内时保持显示。
    /// </summary>
    /// <param name="sender">根元素</param>
    /// <param name="e">指针事件参数</param>
    private void OnRootPointerExited(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(_root).Position;
        var inBounds = position.X >= 0 && position.Y >= 0
            && position.X <= _root.ActualWidth && position.Y <= _root.ActualHeight;
        _pointerInside = inBounds && IsCursorOverThisWindow();
        if (_pointerInside)
        {
            _pointerY = position.Y;
        }
        else
        {
            _nonClientHover = false;
        }

        RefreshTitleBarVisibility();
    }

    /// <summary>
    /// 主窗口的非客户区输入源:登记 caption 拖动区,并收非客户区的指针/拖动事件。
    /// </summary>
    private InputNonClientPointerSource? NonClientSource
    {
        get
        {
            if (_nonClientSource != null)
            {
                return _nonClientSource;
            }

            try
            {
                _nonClientSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            }
            catch (Exception ex)
            {
                NativeStartupLog.Fail("取得非客户区输入源失败", ex);
                return null;
            }

            AttachNonClientPointerSource(_nonClientSource);
            return _nonClientSource;
        }
    }

    /// <summary>
    /// 非客户区指针事件:<paramref name="source"/> 上的进入/离开/移动在 caption 区域上替代 XAML 指针事件,
    /// 拖动或缩放循环期间也维持标题栏可见。
    /// </summary>
    /// <param name="source">非客户区输入源</param>
    private void AttachNonClientPointerSource(InputNonClientPointerSource source)
    {
        source.PointerEntered += OnNonClientPointerEntered;
        source.PointerMoved += OnNonClientPointerMoved;
        source.PointerExited += OnNonClientPointerExited;
        source.EnteredMoveSize += OnEnteredMoveSize;
        source.ExitedMoveSize += OnExitedMoveSize;
    }

    /// <summary>脱离非客户区输入源的事件订阅(关窗时调用)。</summary>
    private void DetachNonClientPointerSource()
    {
        if (_nonClientSource == null)
        {
            return;
        }

        _nonClientSource.PointerEntered -= OnNonClientPointerEntered;
        _nonClientSource.PointerMoved -= OnNonClientPointerMoved;
        _nonClientSource.PointerExited -= OnNonClientPointerExited;
        _nonClientSource.EnteredMoveSize -= OnEnteredMoveSize;
        _nonClientSource.ExitedMoveSize -= OnExitedMoveSize;
        _nonClientSource = null;
    }

    /// <summary>指针进入 caption 区域:继续显示标题栏(此时 XAML 可能已经报 PointerExited)。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">非客户区指针参数</param>
    private void OnNonClientPointerEntered(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        if (args.RegionKind != NonClientRegionKind.Caption)
        {
            return;
        }

        _nonClientHover = true;
        _pointerInside = true;
        RefreshTitleBarVisibility();
    }

    /// <summary>指针在 caption 区域内移动:只在还没记成"在拖动区上"时补一次状态。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">非客户区指针参数</param>
    private void OnNonClientPointerMoved(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        if (args.RegionKind != NonClientRegionKind.Caption || _nonClientHover)
        {
            return;
        }

        _nonClientHover = true;
        _pointerInside = true;
        RefreshTitleBarVisibility();
    }

    /// <summary>指针离开 caption 区域:按真实光标位置判定仍在窗口内还是已经移出。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">非客户区指针参数</param>
    private void OnNonClientPointerExited(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        if (args.RegionKind != NonClientRegionKind.Caption)
        {
            return;
        }

        _nonClientHover = false;
        SyncPointerFromCursor();
        RefreshTitleBarVisibility();
    }

    /// <summary>进入系统拖动/缩放循环:整个循环期间标题栏保持可见。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">拖动循环参数</param>
    private void OnEnteredMoveSize(InputNonClientPointerSource sender, EnteredMoveSizeEventArgs args)
    {
        _moveSizeActive = true;
        RefreshTitleBarVisibility();
    }

    /// <summary>拖动/缩放循环结束:按真实光标位置重算显隐,并按新窗口几何重登记拖动区。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">拖动循环参数</param>
    private void OnExitedMoveSize(InputNonClientPointerSource sender, ExitedMoveSizeEventArgs args)
    {
        _moveSizeActive = false;
        SyncPointerFromCursor();
        RefreshTitleBarVisibility();
        UpdateTitleBarChrome();
    }

    /// <summary>
    /// 用系统光标位置补正指针状态:指针在非客户区时 XAML 不再报移动,
    /// 结合顶层窗口命中与客户区坐标判定"仍在窗口内 / 已移出窗口或被其他窗口遮挡"。
    /// </summary>
    private void SyncPointerFromCursor()
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var point)
            || !IsPointOverThisWindow(hwnd, point)
            || !ScreenToClient(hwnd, ref point))
        {
            _pointerInside = false;
            return;
        }

        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var x = point.X / scale;
        _pointerY = point.Y / scale;
        _pointerInside = x >= 0 && _pointerY >= 0 && x <= _root.ActualWidth && _pointerY <= _root.ActualHeight;
    }

    private bool IsCursorOverThisWindow()
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        return hwnd != IntPtr.Zero && GetCursorPos(out var point) && IsPointOverThisWindow(hwnd, point);
    }

    private static bool IsPointOverThisWindow(IntPtr hwnd, NativePoint screenPoint)
    {
        var hit = WindowFromPoint(screenPoint);
        if (hit == IntPtr.Zero)
        {
            return false;
        }

        var root = GetAncestor(hit, GaRoot);
        return root == hwnd || hit == hwnd;
    }

    /// <summary>
    /// 标题栏显隐(SHELL-02):窄宽度常驻栏始终可见;其余形态由顶边热区、非客户区悬停与拖动循环驱动,
    /// 失焦不冻结该判定(失焦瞬间由 <see cref="HandleWindowDeactivated"/> 清空悬停态收起标题栏),
    /// 不播放过渡动画。显隐不变时只做一次比较(指针移动是热路径)。
    /// </summary>
    private void RefreshTitleBarVisibility()
    {
        if (_closed)
        {
            return;
        }

        var visible = (_isTitleBarPersistent && !IsFullScreen)
            || _moveSizeActive || (!IsFullScreen && _nonClientHover)
            || (_pointerInside && _pointerY <= WindowsLayout.TitleBarHotZoneHeight);
        if (_titleBar.IsVisible == visible)
        {
            return;
        }

        _titleBar.SetVisible(visible);
        // 先收起静态层再刷新背板:取样树捕获内容时必须已经看不到它,不能把重影糊进标题栏。
        UpdateFileHeaderVisibility();
        UpdateTitleBarChrome();
    }

    /// <summary>验收:按指针位置驱动同一条显隐判定。</summary>
    /// <param name="inside">指针是否在窗口内</param>
    /// <param name="y">指针在内容坐标内的 Y</param>
    internal void SimulateTitleBarPointerForAcceptance(bool inside, double y)
    {
        _windowActive = true;
        _moveSizeActive = false;
        _nonClientHover = false;
        _pointerInside = inside;
        _pointerY = y;
        RefreshTitleBarVisibility();
    }

    /// <summary>验收:失焦态下按指针位置驱动显隐,保持 <see cref="_windowActive"/> 为 false。</summary>
    /// <param name="inside">指针是否在窗口内</param>
    /// <param name="y">指针在内容坐标内的 Y</param>
    internal void SimulateTitleBarPointerWhileInactiveForAcceptance(bool inside, double y)
    {
        _windowActive = false;
        _moveSizeActive = false;
        _nonClientHover = false;
        _pointerInside = inside;
        _pointerY = y;
        RefreshTitleBarVisibility();
    }

    /// <summary>
    /// 标题栏跨度、背景与标题可用宽(SHELL-02):常驻与否由 <see cref="LayoutShell"/> 按共享判定得出;
    /// 跨度恒为整个窗口宽——列布局也整宽盖住文件栏(筛选条已按 shell.filter.leadingInset 让开 caption),铺深色亚克力;
    /// 行布局悬停形态整宽无背景并挖空筛选控件,窄宽度常驻栏与文件栏隐藏时整宽带亚克力。
    /// 全屏悬停标题栏另设透明命中拦截段(SHELL-03):可见区域不让指针穿透,行布局文件栏可见时让出筛选控件。
    /// 主图视图铺满窗口；标题栏背景优先在内容之上单独合成。
    /// </summary>
    private void UpdateTitleBarChrome()
    {
        if (_closed)
        {
            return;
        }

        _titleBar.SetTitle(_windowTitle);
        if (_root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            return;
        }

        UpdateFileHeaderVisibility();
        var fileBarVisible = _main.IsThumbnailViewVisible;
        var persistent = _isTitleBarPersistent;
        var left = 0.0;
        var width = Math.Max(0, _root.ActualWidth - left);
        var showBackground = TitleBarLayout.HasBackdrop(_isRowLayout, fileBarVisible, persistent);
        var drawsBackdrop = _titleBar.IsVisible && showBackground && _titleBar.HasBackdropRecipe && width > 0;
        _titleBarBackdrop = drawsBackdrop
            ? new Rect(left, 0, width, Math.Min(WindowsLayout.TitleBarHeight, _root.ActualHeight))
            : null;
        _titleBar.SetSpan(left, showBackground,
            drawsBackdrop ? new Rect(0, 0, width, WindowsLayout.TitleBarHeight) : null, width);
        UpdateBackdropRegions();

        // 标题文字止于按钮组前(留出与前导间距同值的尾部间距);行布局悬停覆盖层再让出筛选条可点控件。
        var titleRightEdge = _titleBar.GetButtonsLeft(_root);
        if (TitleBarLayout.HasCutout(_isRowLayout, fileBarVisible, persistent))
        {
            titleRightEdge = _filterBar.GetInteractiveBounds(_root).X;
        }

        _titleBar.SetLeadingAvailableWidth(titleRightEdge - left);

        // 全屏悬停标题栏没有系统 caption(SHELL-03):可见区域内用透明拦截段吃掉点击、双击、右键与滚轮,
        // 不穿透到底层主图或栏位;行布局文件栏可见时让出筛选控件,窗口按钮在更上层照常可点。
        if (!IsFullScreen || !_titleBar.IsVisible || width <= 0)
        {
            _titleBar.SetHitBlockSegments(0, 0, 0, 0);
        }
        else if (TitleBarLayout.HasCutout(_isRowLayout, fileBarVisible, persistent))
        {
            var bounds = _filterBar.GetInteractiveBounds(_root);
            var cutLeft = Math.Clamp(bounds.X - left, 0, width);
            var cutRight = Math.Clamp(bounds.X + bounds.Width - left, cutLeft, width);
            _titleBar.SetHitBlockSegments(0, cutLeft, cutRight, width - cutRight);
        }
        else
        {
            _titleBar.SetHitBlockSegments(0, width, 0, 0);
        }

        UpdateCaptionRegions();
    }

    /// <summary>
    /// 交换链内亚克力区段与栏底玻璃桥接（SHELL-02、SHELL-12）：文件栏（含分隔线）与工具区背景
    /// 严格贴齐栏缘，桥接到 <c>_glassPhotoBridgeHost</c> 供栏上控件取样。
    /// 标题栏合成路径不可用时，把其背景加为最后一个区段。
    /// </summary>
    private void UpdateBackdropRegions()
    {
        if (_closed)
        {
            return;
        }

        var regions = new List<BackdropRegion>(8);
        var physicalRects = new List<RectInt32>(6);
        double scale = Math.Max(0.5, _root.XamlRoot?.RasterizationScale ?? 1);

        if (_fileBackdrop.Width > 0 && _fileBackdrop.Height > 0)
        {
            regions.Add(new BackdropRegion(
                new Rect(_fileBackdrop.X, _fileBackdrop.Y, _fileBackdrop.Width, _fileBackdrop.Height), 0));
            if (_main.IsThumbnailViewVisible)
            {
                // 覆盖整个文件栏：栏底与胶片带下方都有玻璃控件，桥接取的是同一帧的主图。
                AddPhysicalRect(new Rect(_fileBackdrop.X, _fileBackdrop.Y, _fileBackdrop.Width, _fileBackdrop.Height));
            }
        }

        if (_toolBackdrop.Width > 0 && _toolBackdrop.Height > 0)
        {
            regions.Add(new BackdropRegion(
                new Rect(_toolBackdrop.X, _toolBackdrop.Y, _toolBackdrop.Width, _toolBackdrop.Height), 0));
            AddPhysicalRect(new Rect(_toolBackdrop.X, _toolBackdrop.Y, _toolBackdrop.Width, _toolBackdrop.Height));
        }

        bool slotsChanged = false;
        IReadOnlyList<(ICompositionSurface Surface, RectInt32 SourceRect)> barSurfaces;
        if (physicalRects.Count > 0 && EnsureGlassBridgeCompositor() is { } bridgeCompositor)
        {
            barSurfaces = _photo.PrepareGlassBridgeSurfaces(bridgeCompositor, physicalRects, out slotsChanged);
        }
        else
        {
            barSurfaces = Array.Empty<(ICompositionSurface, RectInt32)>();
            ClearGlassPhotoBridge();
            _photo.ReleaseGlassBridgeSurfaces();
        }

        bool visualsChanged = false;
        if (barSurfaces.Count == 0)
        {
            ClearGlassPhotoBridge();
        }
        else
        {
            try
            {
                visualsChanged = ApplyGlassPhotoBridgeVisuals(barSurfaces, scale);
                if (_glassPhotoBridgeContainer is null || _glassPhotoBridgeVisuals.Count != barSurfaces.Count)
                {
                    visualsChanged = false;
                    ClearGlassPhotoBridge();
                }
            }
            catch (Exception ex)
            {
                // 合成对象建立失败时继续由交换链绘制栏底。
                NativeStartupLog.Fail("glass photo bridge visuals", ex);
                visualsChanged = false;
                ClearGlassPhotoBridge();
                _photo.ReleaseGlassBridgeSurfaces();
            }
        }

        var composed = TryUpdateTitleBarMaterial(out bool refreshSource);
        if (!composed && _titleBarBackdrop is { } band)
        {
            regions.Add(new BackdropRegion(band, 0, IsTitleBar: true));
        }

        _photo.SetBackdropRegions(regions, _titleBar.BackdropRecipe, refreshSource || slotsChanged || visualsChanged);

        void AddPhysicalRect(Rect dip)
        {
            int left = (int)Math.Round(dip.X * scale);
            int top = (int)Math.Round(dip.Y * scale);
            int right = (int)Math.Round((dip.X + dip.Width) * scale);
            int bottom = (int)Math.Round((dip.Y + dip.Height) * scale);
            physicalRects.Add(new RectInt32(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top)));
        }
    }

    /// <summary>取（或建立）桥接视觉所在的合成器；元素视觉不可用时返回 null。</summary>
    /// <returns>合成器。</returns>
    private Compositor? EnsureGlassBridgeCompositor()
    {
        if (_glassPhotoBridgeCompositor is not null)
        {
            return _glassPhotoBridgeCompositor;
        }

        try
        {
            _glassPhotoBridgeCompositor = ElementCompositionPreview.GetElementVisual(_glassPhotoBridgeHost).Compositor;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("glass photo bridge compositor", ex);
        }

        return _glassPhotoBridgeCompositor;
    }

    /// <summary>把桥接表面挂到 SpriteVisual 上（一块表面对应一个矩形，<c>Stretch = Fill</c> 拉伸到控件位置）。</summary>
    /// <param name="surfaces">桥接表面与源矩形（物理像素）。</param>
    /// <param name="scale">栅格化比例。</param>
    /// <returns>是否换了新表面（需要立刻提交一帧）。</returns>
    private bool ApplyGlassPhotoBridgeVisuals(
        IReadOnlyList<(ICompositionSurface Surface, RectInt32 SourceRect)> surfaces, double scale)
    {
        if (EnsureGlassBridgeCompositor() is not { } compositor || EnsureGlassBridgeContainer(compositor) is not { } container)
        {
            return false;
        }

        bool changed = false;
        while (_glassPhotoBridgeVisuals.Count > surfaces.Count)
        {
            int last = _glassPhotoBridgeVisuals.Count - 1;
            var stale = _glassPhotoBridgeVisuals[last];
            var staleBrush = _glassPhotoBridgeBrushes[last];
            _glassPhotoBridgeVisuals.RemoveAt(last);
            _glassPhotoBridgeBrushes.RemoveAt(last);
            container.Children.Remove(stale);
            stale.Dispose();
            staleBrush.Dispose();
        }

        while (_glassPhotoBridgeVisuals.Count < surfaces.Count)
        {
            var brush = compositor.CreateSurfaceBrush();
            brush.Stretch = CompositionStretch.Fill;
            brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;
            var visual = compositor.CreateSpriteVisual();
            visual.Brush = brush;
            container.Children.InsertAtTop(visual);
            _glassPhotoBridgeVisuals.Add(visual);
            _glassPhotoBridgeBrushes.Add(brush);
        }

        for (var index = 0; index < surfaces.Count; index++)
        {
            var (surface, rect) = surfaces[index];
            var brush = _glassPhotoBridgeBrushes[index];
            if (!ReferenceEquals(brush.Surface, surface))
            {
                brush.Surface = surface;
                changed = true;
            }

            var visual = _glassPhotoBridgeVisuals[index];
            var offset = new Vector3((float)(rect.X / scale), (float)(rect.Y / scale), 0);
            if (visual.Offset != offset)
            {
                visual.Offset = offset;
                changed = true;
            }

            var size = new Vector2((float)(rect.Width / scale), (float)(rect.Height / scale));
            if (visual.Size != size)
            {
                visual.Size = size;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>建立承载桥接 SpriteVisual 的容器视觉（只建一次）。</summary>
    /// <param name="compositor">合成器。</param>
    /// <returns>容器视觉；建立失败时为 null。</returns>
    private ContainerVisual? EnsureGlassBridgeContainer(Compositor compositor)
    {
        if (_glassPhotoBridgeContainer is not null)
        {
            return _glassPhotoBridgeContainer;
        }

        try
        {
            _glassPhotoBridgeContainer = compositor.CreateContainerVisual();
            ElementCompositionPreview.SetElementChildVisual(_glassPhotoBridgeHost, _glassPhotoBridgeContainer);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("glass photo bridge container", ex);
            _glassPhotoBridgeContainer = null;
        }

        return _glassPhotoBridgeContainer;
    }

    /// <summary>清空桥接 SpriteVisual 与画刷（不释放主图侧的表面，那里由主图视图统一管理）。</summary>
    private void ClearGlassPhotoBridge()
    {
        if (_glassPhotoBridgeContainer is { } container)
        {
            foreach (var visual in _glassPhotoBridgeVisuals)
            {
                container.Children.Remove(visual);
            }
        }

        foreach (var visual in _glassPhotoBridgeVisuals)
        {
            visual.Dispose();
        }

        foreach (var brush in _glassPhotoBridgeBrushes)
        {
            brush.Dispose();
        }

        _glassPhotoBridgeVisuals.Clear();
        _glassPhotoBridgeBrushes.Clear();
    }

    /// <summary>窗口关闭时释放桥接视觉与主图侧表面。</summary>
    private void ReleaseGlassPhotoBridge()
    {
        ClearGlassPhotoBridge();
        if (_glassPhotoBridgeContainer is { } container)
        {
            ElementCompositionPreview.SetElementChildVisual(_glassPhotoBridgeHost, null);
            _glassPhotoBridgeContainer = null;
            container.Dispose();
        }

        _glassPhotoBridgeCompositor = null;
        _photo.ReleaseGlassBridgeSurfaces();
    }

    private bool TryUpdateTitleBarMaterial(out bool refreshSource)
    {
        refreshSource = false;
        if (_titleBarBackdrop is not { } band || _titleBarMaterialFailed || _photo.TitleBarSourceFailed)
        {
            if (_titleBarMaterial is { IsVisible: true }) _titleBarMaterial.Hide();
            _photo.ReleaseTitleBarSource();
            return false;
        }

        try
        {
            _titleBarMaterial ??= new WindowsTitleBarBackdrop(_titleBarCaptureContent, _titleBarPhotoSource,
                _titleBarMaterialHost, _titleBar.BackdropRecipe);
            var scale = _root.XamlRoot?.RasterizationScale ?? 1;
            var captureHeight = Math.Min(_root.ActualHeight, band.Height + 3 * WindowsLayout.TitleBarBackdropBlurAmount);
            var source = _photo.PrepareTitleBarSource(_titleBarMaterial.Compositor, (int)Math.Ceiling(captureHeight * scale));
            if (source is null)
            {
                if (_titleBarMaterial.IsVisible) _titleBarMaterial.Hide();
                return false;
            }

            refreshSource = _titleBarMaterial.SetSource(source, (float)band.Width, (float)captureHeight, (float)band.Height);
            return true;
        }
        catch (Exception ex)
        {
            _titleBarMaterialFailed = true;
            _titleBarMaterial?.Hide();
            _photo.ReleaseTitleBarSource();
            NativeStartupLog.Fail("title bar composition", ex);
            return false;
        }
    }

    /// <summary>
    /// 拖动区(SHELL-02):普通窗口标题栏可见时按布局登记 caption 非客户区,排除窗口按钮与
    /// 行布局的筛选挖空;标题栏隐藏时与全屏态(含悬停标题栏显示时)登记零面积区域,
    /// 顶部不出现系统 caption 拖动带,全屏悬停标题栏的指针拦截由覆盖层内的透明段承担。
    /// </summary>
    private void UpdateCaptionRegions()
    {
        if (_closed)
        {
            return;
        }

        var source = NonClientSource;
        if (source == null)
        {
            return;
        }

        var rects = BuildCaptionRects(_root.XamlRoot?.RasterizationScale ?? 1.0);
        var key = CaptionKey(rects);
        if (key == _captionKey)
        {
            return;
        }

        _captionKey = key;
        source.SetRegionRects(NonClientRegionKind.Caption, rects);
    }

    /// <summary>
    /// 无拖动区时登记的零面积矩形:WinAppSDK 清空 caption 区域后会退回系统默认的整幅宽 caption 带
    /// (顶部又变成可拖动),因此标题栏隐藏时显式登记一条零面积 caption —— 命中面积为零,点击落回内容。
    /// </summary>
    private static readonly RectInt32[] NoCaptionRects = { new(0, 0, 0, 0) };

    /// <summary>按当前布局算出 caption 区域的物理像素矩形;全屏态与标题栏隐藏时为零面积矩形。</summary>
    /// <param name="scale">物理倍率</param>
    /// <returns>矩形集合;全屏态或标题栏隐藏时为零面积矩形</returns>
    private RectInt32[] BuildCaptionRects(double scale)
    {
        if (IsFullScreen || !_titleBar.IsVisible || _root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            return NoCaptionRects;
        }

        var width = (int)Math.Round(_root.ActualWidth * scale);
        var height = (int)Math.Round(Math.Min(WindowsLayout.TitleBarHeight, _root.ActualHeight) * scale);
        if (width <= 0 || height <= 0)
        {
            return NoCaptionRects;
        }

        var leftEdge = (int)Math.Clamp(Math.Round(_titleBar.Left * scale), 0, width);
        var buttonLeft = (int)Math.Clamp(Math.Round(_titleBar.GetButtonsLeft(_root) * scale), 0, width);
        if (buttonLeft <= leftEdge)
        {
            return NoCaptionRects;
        }

        if (_main.IsThumbnailViewVisible && _isRowLayout && !_isTitleBarPersistent)
        {
            var bounds = _filterBar.GetInteractiveBounds(_root);
            var cutLeft = (int)Math.Clamp(Math.Floor(bounds.X * scale), leftEdge, buttonLeft);
            var cutRight = (int)Math.Clamp(Math.Ceiling((bounds.X + bounds.Width) * scale), cutLeft, buttonLeft);
            var segments = new List<RectInt32>(2);
            if (cutLeft > leftEdge)
            {
                segments.Add(new RectInt32(leftEdge, 0, cutLeft - leftEdge, height));
            }

            if (buttonLeft > cutRight)
            {
                segments.Add(new RectInt32(cutRight, 0, buttonLeft - cutRight, height));
            }

            return segments.ToArray();
        }

        return new[] { new RectInt32(leftEdge, 0, buttonLeft - leftEdge, height) };
    }

    /// <summary>拖动区的比较键(指针移动热路径上避免重复登记)。</summary>
    /// <param name="rects">矩形集合</param>
    /// <returns>可比较的字符串</returns>
    private static string CaptionKey(RectInt32[] rects)
    {
        var builder = new System.Text.StringBuilder(rects.Length * 20);
        foreach (var rect in rects)
        {
            builder.Append(rect.X).Append(',').Append(rect.Y).Append(',')
                .Append(rect.Width).Append(',').Append(rect.Height).Append(';');
        }

        return builder.ToString();
    }

    /// <summary>窗口按钮字形与提示跟随窗口态(最大化/还原、全屏/退出全屏)。</summary>
    private void SyncTitleBarState()
    {
        if (_closed)
        {
            return;
        }

        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        _titleBar.SetWindowState(IsFullScreen, maximized);
    }

    /// <summary>光标位置(屏幕物理像素)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        /// <summary>屏幕 X。</summary>
        public int X;

        /// <summary>屏幕 Y。</summary>
        public int Y;
    }

    /// <summary>取系统光标位置。</summary>
    /// <param name="point">屏幕物理像素坐标</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    /// <summary>屏幕坐标 → 客户区坐标(Per-Monitor-V2 下为物理像素)。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="point">待换算的点</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    /// <summary>取包含指定屏幕坐标的窗口句柄(用于排除被其他窗口遮挡的情况)。</summary>
    /// <param name="point">屏幕物理像素坐标</param>
    /// <returns>命中的窗口句柄</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    /// <summary>取窗口祖先(GA_ROOT = 2)。</summary>
    private const uint GaRoot = 2;

    /// <summary>取指定窗口的祖先窗口句柄。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="gaFlags">祖先类型</param>
    /// <returns>祖先窗口句柄</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    /// <summary>DWMWA_TRANSITIONS_FORCEDISABLED:切换窗口呈现器时关闭系统过渡动画。</summary>
    private const int DwmwaTransitionsForceDisabled = 3;

    /// <summary>设置窗口的 DWM 属性。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="attribute">属性编号</param>
    /// <param name="value">属性值</param>
    /// <param name="size">属性值字节数</param>
    /// <returns>HRESULT</returns>
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>SW_MINIMIZE:最小化窗口。</summary>
    private const int SwMinimize = 6;

    /// <summary>SW_RESTORE:还原最小化窗口。</summary>
    private const int SwRestore = 9;

    /// <summary>设置窗口显示状态(全屏呈现器没有 Minimize/Restore 方法)。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="command">SW_* 命令</param>
    /// <returns>此前是否可见</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    /// <summary>窗口是否处于最小化。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <returns>最小化返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    /// <summary>当前照片或布局变化:换图、换向、刷新提示与窗口标题。</summary>
    private void OnMainChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.CurrentFile):
                _lastFullError = string.Empty;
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

    /// <summary>
    /// 窗口标题(SHELL-02):<c>文件夹名 - 文件名 - PhotoViewer</c>。标题栏文字与系统窗口标题
    /// (任务栏/窗口菜单/调度中心读它)始终是同一个字符串。
    /// 无当前文件时只显示应用名;文件夹段与文件段同名时只出现一次,
    /// 应用名始终保留为最后一段(文件夹恰好叫 PhotoViewer 时标题是
    /// <c>PhotoViewer - 文件名 - PhotoViewer</c>)。
    /// </summary>
    private void UpdateWindowTitle()
    {
        _windowTitle = BuildWindowTitle();
        if (!_closed)
        {
            Title = _windowTitle;
        }

        _titleBar.SetTitle(_windowTitle);
        _fileHeaderTitle.Text = BuildFileHeaderTitle();
    }

    /// <summary>按当前目录与当前文件拼窗口标题。</summary>
    /// <returns>标题文案。</returns>
    private string BuildWindowTitle()
    {
        var file = _main.CurrentFile;
        if (file == null)
        {
            return AppTitle;
        }

        var parts = new List<string>(3);
        var folder = _main.FolderVM.FolderName?.Trim();
        if (!string.IsNullOrEmpty(folder))
        {
            parts.Add(folder);
        }

        // 只去重文件夹段与文件段(单图/同名情况);应用名不参与去重,必须留在最后。
        var name = file.Name?.Trim();
        if (!string.IsNullOrEmpty(name)
            && !string.Equals(name, folder, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(name);
        }

        parts.Add(AppTitle);
        return string.Join(" - ", parts);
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

    /// <summary>切换增强预览(增强态由共享 PhotoLoadSession 持有,模式跨切图持续;开关状态由菜单勾选表达)。</summary>
    private void ToggleEnhance()
    {
        _session.ToggleEnhanced();
        _enhanceMenuToggle.IsChecked = _session.IsEnhanced;
    }

    /// <summary>TOOLBAR-12：控制栏命令启用态的真实来源；无已显示图像时缩放倍率不参与判定。</summary>
    /// <returns>共享命令状态。</returns>
    private ToolbarCommandState CommandState() => ToolbarCommandState.From(
        _session.Image == null ? null : _photo.PhysicalScale,
        _main.IsAnalysisViewVisible,
        _session.IsEnhanced);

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

    /// <summary>把细节预览的 uv 矩形换算成主图上的绿框(无矩形则隐藏)。</summary>
    private void UpdateDetailHighlight()
    {
        if (_detailHighlightUv is not { } uv || !_main.IsAnalysisViewVisible || !_photo.TryGetImageRect(uv, out var rect))
        {
            _detailHighlight.Visibility = Visibility.Collapsed;
            return;
        }

        _detailHighlight.Width = Math.Max(0, rect.Width);
        _detailHighlight.Height = Math.Max(0, rect.Height);
        Canvas.SetLeft(_detailHighlight, rect.X);
        Canvas.SetTop(_detailHighlight, rect.Y);
        _detailHighlight.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 刷新缩放指示器(导航图):仅在设置开启、非适应态且有照片时显示;
    /// 换图(含代理→Full 热替换)才重建缩略图,缩放/平移只移动可见框与百分比。
    /// </summary>
    private void UpdateNavigator()
    {
        bool show = _main.Settings.ShowZoomIndicator && !_photo.IsFit && _photo.HasImage && _session.Image != null;
        if (!show)
        {
            _navigator.Reset();
            return;
        }

        _navigator.Visibility = Visibility.Visible;
        _navigator.Update(_session.Image, _photo.NavigationSize, _photo.NavigationViewport, _photo.PhysicalScale);
    }

    /// <summary>星级写回失败:窗口内给可见提示,不保留看似成功的星色(FILM-06)。</summary>
    /// <param name="failure">本次失败的结果、对象与原因。</param>
    private void OnRatingWriteFailed(RatingWriteFailure failure)
        => ShowStatus(StatusMessages.RatingWriteFailed(
            failure.File.Name, failure.Reason, failure.IsPartial));

    /// <summary>STATE-02：共享层上报的打开失败统一用提示条呈现，不弹模态。</summary>
    /// <param name="message">失败提示正文</param>
    private void OnOpenFailed(string message) => ShowStatus(message);

    /// <summary>STATE-05：共享层判定当前目录不可用后，切换持续状态并把访问冻结同步给加载会话。</summary>
    private void OnFolderAvailabilityChanged() => ApplyFolderAvailability(_main.FolderVM.IsFolderUnavailable);

    /// <summary>
    /// 应用当前目录可用性：显示/收起持续状态，暂停需要访问该目录的解码，
    /// 并收起属于上一状态且不可写的评分来源浮窗；不抢焦点、不弹模态。
    /// </summary>
    /// <param name="unavailable">目录是否不可用。</param>
    private void ApplyFolderAvailability(bool unavailable)
    {
        _session.SetStorageUnavailable(unavailable);
        _folderStatus.Visibility = unavailable ? Visibility.Visible : Visibility.Collapsed;
        // 持续状态可见时短提示让出 stackGap，收起后回到贴近底部。
        _statusToast.Margin = new Thickness(0, 0, 0,
            unavailable ? WindowsLayout.StatusToastStackGap : 0);
        if (unavailable)
        {
            _ratingSources.Close();
        }

        _controlBar.RefreshRatingAvailability();
        UpdateStatusToastWidth();
    }

    /// <summary>STATE-03：药丸可见时提示组整体上移到药丸上方，药丸收起后回到常规底边距。</summary>
    private void UpdateStatusToastBottomMargin()
        => _toastStack.Margin = new Thickness(0, 0, 0,
            _busyPill.Visibility == Visibility.Visible
                ? WindowsLayout.StatusToastStackMargin
                : WindowsLayout.StatusToastBottomMargin);

    /// <summary>在主图区底部显示一条短提示,数秒后自动消失。</summary>
    /// <param name="message">提示内容</param>
    private void ShowStatus(string message)
    {
        _statusText.Text = message;
        UpdateStatusToastWidth();
        _statusToast.Visibility = Visibility.Visible;

        _statusTimer ??= DispatcherQueue.CreateTimer();
        _statusTimer.Stop();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(WindowsLayout.StatusToastMilliseconds);
        _statusTimer.IsRepeating = false;
        _statusTimer.Tick -= OnStatusTimerTick;
        _statusTimer.Tick += OnStatusTimerTick;
        _statusTimer.Start();
    }

    /// <summary>STATE-03：提示条宽取 min(500, 适应区宽),不超出观片区；持续状态同一上限。</summary>
    private void UpdateStatusToastWidth()
    {
        double available = _fitArea.Width;
        double maxWidth = available > 0
            ? Math.Min(WindowsLayout.StatusToastMaxWidth, available)
            : WindowsLayout.StatusToastMaxWidth;
        _statusToast.MaxWidth = maxWidth;
        _folderStatus.MaxWidth = maxWidth;
    }

    /// <summary>状态提示到期后收起。</summary>
    /// <param name="sender">计时器</param>
    /// <param name="args">事件参数</param>
    private void OnStatusTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        _statusToast.Visibility = Visibility.Collapsed;
    }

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
        _session.UpdateViewport(viewport.Width, viewport.Height, _stressFull || _photo.NeedsFull || _main.IsAnalysisViewVisible);
    }

    /// <summary>
    /// 刷新空首屏提示与命中层;解码失败时给出可见原因(FILM-06 同口径)。
    /// 首屏空态的两行提示取各自行高与行盒间距(STATE-01),加载/失败提示保持原样式;
    /// 空态命中层只在首屏空态且没有失败时接住主图点按(OPEN-01)。
    /// </summary>
    private void UpdateHint()
    {
        var startScreen = _main.FolderVM.IsStartScreen;
        var (title, detail) = PhotoHintText.Resolve(
            _main.CurrentFile != null, _session.Error, _session.IsLoadingVisible,
            touch: false, showEmpty: startScreen);
        bool startRows = startScreen
            && _main.CurrentFile == null
            && string.IsNullOrWhiteSpace(_session.Error)
            && !_session.IsLoadingVisible;
        _hintTitle.Text = title;
        if (startRows)
        {
            var parts = PhotoHintText.EmptyDetailParts(touch: false);
            _hintTitle.LineHeight = WindowsLayout.HintTitleLineHeight;
            _hintTitle.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            _hintStartPrefix.Text = parts.Prefix;
            _hintStartSeparator.Text = parts.Separator;
            _hintStartSuffix.Text = parts.Suffix;
            _hintStartDetail.Visibility = Visibility.Visible;
            _hintDetail.Visibility = Visibility.Collapsed;
        }
        else
        {
            _hintTitle.LineHeight = 0;
            _hintTitle.LineStackingStrategy = LineStackingStrategy.MaxHeight;
            _hintDetail.Text = detail;
            _hintStartDetail.Visibility = Visibility.Collapsed;
            _hintDetail.Visibility = Visibility.Visible;
        }

        var visible = title.Length > 0 || detail.Length > 0;
        _hintPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _emptyHitArea.Visibility = startRows ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>创建首屏副标题的一段:固定字号与行高,颜色由调用方给出。</summary>
    /// <param name="color">该段文字色。</param>
    /// <returns>提示行文本块。</returns>
    private static TextBlock HintRow(Color color) => new()
    {
        FontSize = WindowsLayout.HintDetailFontSize,
        LineHeight = WindowsLayout.HintDetailLineHeight,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Foreground = new SolidColorBrush(color),
    };

    /// <summary>
    /// 主窗快捷键入口:根元素 PreviewKeyDown 与实际键盘共用,返回是否消费按键(INPUT-01)。
    /// 未映射或未绑定的按键放行;焦点在文本编辑控件内时整体放行;命令执行前先过重复设闸。
    /// </summary>
    /// <param name="key">虚拟键</param>
    /// <param name="wasKeyDown">是否为按住产生的重复按键</param>
    /// <returns>消费返回 true,放行返回 false</returns>
    internal bool HandleShortcutKey(VirtualKey key, bool wasKeyDown)
    {
        var route = WindowsKeyDispatch.Resolve(
            WindowsInput.FromKey(key, _main.Settings.AppleMapping),
            _main.Settings,
            IsTextEditingFocus(),
            wasKeyDown);
        if (!route.Consume)
        {
            return false;
        }

        if (route.Command is { } command)
        {
            Execute(command);
        }

        return true;
    }

    /// <summary>根元素 PreviewKeyDown:在焦点控件之前处置快捷键。</summary>
    /// <param name="sender">根元素</param>
    /// <param name="e">按键参数</param>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (HandleShortcutKey(e.Key, e.KeyStatus.WasKeyDown))
        {
            e.Handled = true;
        }
    }

    /// <summary>焦点是否落在文本编辑控件内(主窗后续出现输入框时必须先放行)。</summary>
    /// <returns>文本编辑焦点返回 true</returns>
    private bool IsTextEditingFocus()
        => _root.XamlRoot is { } xamlRoot
            && WindowsKeyDispatch.IsTextEditingElement(FocusManager.GetFocusedElement(xamlRoot) as DependencyObject);

    /// <summary>
    /// 主图区滚轮(INPUT-04):精确滚动(触控板/高精度滚轮)平移照片;离散滚轮按格查共享手势表。
    /// 带用户绑定的修饰键手势优先，仍由同一张绑定表决定。
    /// </summary>
    private void OnPhotoWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_photoHost);
        var properties = point.Properties;
        var delta = properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        var gesture = WindowsInput.FromWheel(delta, _main.Settings.AppleMapping);
        var command = _main.Settings.GetCommandByGesture(gesture);
        bool commandAvailable = command != null && InputCommandMap.IsCommandKnown(command);
        // INPUT-04：带修饰键的用户绑定优先于精确/离散分流（如 Ctrl+滚轮缩放）。
        if (commandAvailable && gesture.Mouse is { Modifiers: not GestureModifiers.None })
        {
            e.Handled = true;
            Execute(command!);
            return;
        }

        if (IsPreciseWheel(delta))
        {
            e.Handled = true;
            if (_photo.IsFit)
            {
                return;
            }

            double step = delta / 120.0 * 50;
            if (properties.IsHorizontalMouseWheel)
            {
                _photo.PanBy(step, 0);
            }
            else
            {
                _photo.PanBy(0, step);
            }

            return;
        }

        if (!commandAvailable)
        {
            return;
        }

        e.Handled = true;
        int notches = Math.Clamp(Math.Abs(delta) / 120, 1, 3);
        if (!InputCommandMap.IsRepeatable(command))
        {
            notches = 1;
        }

        for (var index = 0; index < notches; index++)
        {
            Execute(command!);
        }
    }

    /// <summary>精确滚动判据:Win32 精度触控板签名,或小于一格的增量(高精度滚轮)。</summary>
    /// <param name="delta">滚轮增量。</param>
    /// <returns>精确滚动返回 true。</returns>
    private static bool IsPreciseWheel(int delta)
    {
        long extra = GetMessageExtraInfo().ToInt64();
        bool precisionTouchpad = (extra & 0xFFFFFF00L) == PrecisionTouchpadSignature;
        return precisionTouchpad || Math.Abs(delta) < 120;
    }

    /// <summary>精度触控板滚轮消息的 extra-info 签名。</summary>
    private const long PrecisionTouchpadSignature = 0xFF515700L;

    /// <summary>读取当前窗口消息的 extra-info(Win32);用于区分精度触控板。</summary>
    /// <returns>消息 extra-info。</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    /// <summary>拖放进入窗口:接受复制。</summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
    }

    /// <summary>拖放落下:与命令行同一条协调器入口,来源记为拖放。</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(item => item.Path).Where(path => !string.IsNullOrEmpty(path)).ToList();
            if (paths.Count == 0)
            {
                return;
            }

            await OpenPathsAsync(paths, OpenRequestSource.DragDrop);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("拖放打开失败", ex);
        }
    }

    /// <summary>选中胶片条卡片(FILM-01:不主动居中)。</summary>
    private void SelectFile(ImageFile file) => _main.FileVM.ThumbnailList.SelectImageCommand(file);

    /// <summary>
    /// 首屏空态按下(OPEN-01):只在没有已打开文件源、没有在途打开、没有照片与失败时打开选择器;
    /// 鼠标只响应左键,右键交给窗口的右键菜单(与主图交互一致:
    /// <c>IsRightButtonPressed</c> 先弹菜单、<c>IsLeftButtonPressed</c> 才打开文件);触摸/笔直接打开。
    /// </summary>
    private void OnEmptyAreaPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_main.FolderVM.IsStartScreen
            || !string.IsNullOrWhiteSpace(_session.Error)
            || _main.CurrentFile != null)
        {
            return;
        }

        var point = e.GetCurrentPoint(_emptyHitArea);
        if (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        OpenFilePicker();
    }

    /// <summary>打开文件选择器;失败必须留痕,不能静默无响应。</summary>
    private async void OpenFilePicker(bool? pickFolder = null)
    {
        try
        {
            await _main.FolderVM.OpenFilePickerAsync(pickFolder);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("打开文件选择器失败", ex);
            _main.ReportOpenFailure(StatusMessages.OpenFailed(null, StatusMessages.ReasonFor(ex)));
        }
    }

    /// <summary>胶片条卡片评分。</summary>
    private Task RateFile(ImageFile file, int rating) => _main.SetRatingAsync(file, rating);

    /// <summary>按预设档位缩放(相对当前物理缩放取上/下一档)。</summary>
    private void ZoomPreset(int direction)
    {
        var current = _photo.ZoomRatio;
        var target = ZoomPresets.Next(
            _main.Settings.ScalePresets.Select(preset => preset.Value), current, direction);
        if (target is not double preset)
        {
            return;
        }

        _photo.ZoomBy(preset / current);
    }
}
