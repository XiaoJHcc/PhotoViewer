using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Settings;
using Windows.Foundation;
using Windows.System;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 原生分析栏:细节预览(中心 / 对焦点)+ 直方图 + 锐度 + 抖动矢量场;AI 版另有 DINO PCA 与 Cosine。
/// 瓦片集合由共享 presenter 决定(标准版 4/5 张、AI 版 6/7 张),本类按实际集合排序,不建空框(EDITION-02)。
///
/// 数据编排全部交给平台中立的 <see cref="AnalysisPresenter"/>(Windows/macOS/iPad 原生分析栏同一份):
/// 只读库快路径、增强联动实时重算、未提取回退、租约、直方图与 cosine 参考点都在 presenter;
/// 本类只做 Windows 侧的瓦片渲染、布局、准星与指针联动。细节预览用共享 <see cref="DisplayCrop"/>
/// 从容器朝向的展示帧裁出显示朝向的 1:1 方块；方向表由共享代码提供。
/// </summary>
internal sealed class WindowsAnalysisPanel : Grid, IAnalysisHost
{
    private static readonly SolidColorBrush AnalysisLabelForegroundBrush =
        new(WindowsLayout.Token(DesignTokens.ColorAnalysisBadgeForeground));
    private static readonly SolidColorBrush AnalysisLabelBackgroundBrush =
        new(WindowsLayout.Token(DesignTokens.ColorAnalysisBadgeBackground));
    private static readonly SolidColorBrush AnalysisTileBackgroundBrush =
        new(WindowsLayout.Token(DesignTokens.ColorAnalysisTileBackground));
    private static readonly SolidColorBrush AnalysisTileBorderBrush =
        new(WindowsLayout.Token(DesignTokens.ColorAnalysisTileBorder));
    private static readonly SolidColorBrush AnalysisHighlightBrush =
        new(WindowsLayout.Token(DesignTokens.ColorAnalysisHighlight));

    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session;
    private readonly Action<Rect?> _setHighlight;
    private readonly Border _frame;
    private readonly WindowsAnalysisTilePanel _tiles;
    private bool _isRowLayout = true;
    private bool _joinedToControls;
    private readonly AnalysisPresenter _presenter;

    private readonly AnalysisPreviewTile _focusTile;
    private readonly AnalysisPreviewTile _centerTile;
    private readonly WindowsDiagnosticTile _histogramTile;
#if PHOTOVIEWER_DINO
    private readonly WindowsDiagnosticTile _pcaTile;
    private readonly WindowsDiagnosticTile _cosineTile;
#endif
    private readonly WindowsDiagnosticTile _sharpnessTile;
    private readonly WindowsDiagnosticTile _shakeTile;
    private readonly WindowsShakeFieldView _shakeOverlay;
    private readonly PreviewHighlightTracker _previewTracker;
    private AnalysisPreviewTile? _capturedPreview;
    private XamlRoot? _subscribedXamlRoot;
    private double _lastRasterization = 1;

    private DecodedImage? _lastHistogramSource;
#if PHOTOVIEWER_DINO
    private DecodedImage? _lastPcaSource;
    private DecodedImage? _lastCosineSource;
#endif
    private DecodedImage? _lastSharpnessSource;
    private DecodedImage? _lastShakeBackground;
    private double _lastDiagnosticAspect = double.NaN;

    /// <summary>
    /// 创建分析栏。宿主状态(可见性/当前图/展示帧/即时计算)由本类直接上报给共享 presenter。
    /// </summary>
    /// <param name="main">主视图模型。</param>
    /// <param name="session">主图加载会话(展示帧与增强状态)。</param>
    /// <param name="focusImagePoint">双击细节预览时把主图对准该显示朝向图像点(uv)。</param>
    /// <param name="setHighlight">细节预览活动目标联动主图绿框(显示朝向 uv;null 清除)。</param>
    public WindowsAnalysisPanel(MainViewModel main, PhotoLoadSession session,
        Action<double, double> focusImagePoint, Action<Rect?> setHighlight)
    {
        _main = main;
        _session = session;
        _setHighlight = setHighlight;
        _previewTracker = new PreviewHighlightTracker(ApplyPreviewTarget);

        var focusTile = new AnalysisPreviewTile(Strings.Analysis.TileFocus, focusImagePoint, Highlight);
        focusTile.PinToggleRequested = () => _previewTracker.TogglePinned(focusTile);
        focusTile.PinClearRequested = () => _previewTracker.ClearPinned();
        _focusTile = focusTile;

        var centerTile = new AnalysisPreviewTile(Strings.Analysis.TileCenter, focusImagePoint, Highlight);
        centerTile.PinToggleRequested = () => _previewTracker.TogglePinned(centerTile);
        centerTile.PinClearRequested = () => _previewTracker.ClearPinned();
        _centerTile = centerTile;
        _histogramTile = new WindowsDiagnosticTile();
#if PHOTOVIEWER_DINO
        _pcaTile = new WindowsDiagnosticTile { TileClicked = OnTileClicked, BackgroundClicked = ClearCrosshair };
        _cosineTile = new WindowsDiagnosticTile { TileClicked = OnTileClicked, BackgroundClicked = ClearCrosshair };
#endif
        _sharpnessTile = new WindowsDiagnosticTile { TileClicked = OnTileClicked, BackgroundClicked = ClearCrosshair };
        _shakeTile = new WindowsDiagnosticTile { TileClicked = OnTileClicked, BackgroundClicked = ClearCrosshair };
        _shakeOverlay = new WindowsShakeFieldView();
        _shakeTile.SetOverlay(_shakeOverlay);

        _tiles = new WindowsAnalysisTilePanel
        {
            Orientation = Orientation.Horizontal,
        };
        // 边长由布局系统给出;变化后只重建细节预览裁剪图,绝不在布局回调里碰位图。
        _tiles.SideChanged = _ => UpdatePreviewTiles();

        // SHELL-12：栏背景与唯一外边界由主窗口工具区承担（交换链内亚克力 + 一条分隔线），面板本身透明。
        _frame = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Padding = new Thickness(AnalysisPanelGeometry.Padding),
            Child = _tiles,
        };
        Children.Add(_frame);

        // 命中在面板层统一做;起点在细节预览的触控由该瓦片显式 CapturePointer,
        // 否则手指滑出瓦片/窗口后可能收不到 Up,绿框会残留。
        PointerPressed += OnPanelBackgroundPressed;
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPreviewPointerPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnPreviewPointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPreviewPointerReleased), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler(OnPreviewPointerCanceled), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnPreviewPointerCaptureLost), true);
        AddHandler(PointerEnteredEvent, new PointerEventHandler(OnPreviewPointerEntered), true);
        AddHandler(PointerExitedEvent, new PointerEventHandler(OnPreviewPointerExited), true);

        _presenter = new AnalysisPresenter(this);
        _presenter.TilesChanged += SyncTiles;
        _presenter.CrosshairChanged += SyncCrosshair;

        _main.PropertyChanged += OnMainChanged;
        _main.Settings.PresentationChanged += OnSettingsPresentationChanged;
        _session.Changed += OnSessionChanged;
        Loaded += OnLoaded;

        SetOrientation(_main.IsRowLayout);
        SyncTiles();
        UpdatePreviewTiles();
        _presenter.Refresh();
    }

    /// <inheritdoc/>
    public bool AnalysisVisible => _main.IsAnalysisViewVisible;

    /// <inheritdoc/>
    public bool ImmediateCompute => WindowsProductInfo.HasDino && _main.Settings.AnalysisImmediateCompute;

    /// <inheritdoc/>
    public bool ImmediateCvCompute => _main.Settings.AnalysisImmediateCvCompute;

    /// <inheritdoc/>
    public ImageFile? CurrentFile => _main.CurrentFile;

    /// <inheritdoc/>
    public DecodedImage? DisplayImage => _session.ImageFor(_main.CurrentFile?.File);

    /// <inheritdoc/>
    public bool EnhancedDisplay => _session.IsDisplaying(_main.CurrentFile?.File) && _session.EnhancedDisplay;

    /// <inheritdoc/>
    public bool DisplayIsSubstituteOrProxy => _session.IsDisplaying(_main.CurrentFile?.File)
        && (_session.IsProxy || _session.IsSubstitute);

    /// <inheritdoc/>
    public bool ThumbnailsBusy => _main.FileVM.ThumbnailList.IsThumbnailLoadingBusy();

    /// <inheritdoc/>
    public event Action? HostChanged;

    /// <summary>验收专用:细节预览是否已贴上裁剪图。</summary>
    internal bool HasPreviewImage => _centerTile.HasImage;

    /// <summary>验收专用:直方图瓦片是否已出图。</summary>
    internal bool HasHistogram => _histogramTile.HasBitmap;

    /// <summary>验收专用:直方图是否绘制了准星(应为 false,ANALYSIS-08)。</summary>
    internal bool HistogramCrosshairVisible => _histogramTile.CrosshairVisible;

    /// <summary>验收专用:诊断瓦片是否绘制了准星(标准版取锐度瓦片,EDITION-03)。</summary>
    internal bool DiagnosticCrosshairVisible => DiagnosticTileForAcceptance.CrosshairVisible;

    /// <summary>验收专用:全部诊断瓦片是否都已出图(AI 版四张,标准版两张)。</summary>
    internal bool HasDiagnostics => DiagnosticTileForAcceptance.HasBitmap && _shakeOverlay.HasField
        && HasDinoDiagnostics;

    /// <summary>验收专用:CV 两张诊断瓦片是否都已出图(锐度 + 抖动拖影)。</summary>
    internal bool CvDiagnosticsReady => _sharpnessTile.HasContent && _shakeTile.HasContent;

    /// <summary>验收专用:CV 诊断瓦片是否仍处于未提取占位。</summary>
    internal bool CvDiagnosticsPlaceholder => _sharpnessTile.PlaceholderVisible;

    /// <summary>验收专用:分析栏当前实际瓦片数(含对焦点/中心/直方图/诊断)。</summary>
    internal int TileCount => _presenter.Tiles.Count;

    /// <summary>验收专用:当前瓦片标签,按显示顺序。</summary>
    internal string[] TileLabels => _presenter.Tiles.Select(tile => tile.ShortLabel).ToArray();

    /// <summary>验收专用:诊断瓦片数量(AI 版 4、标准版 2)。</summary>
    internal int DiagnosticTileCount => _presenter.Tiles.Count(tile => tile.Kind == AnalysisTileKind.Diagnostic);

    /// <summary>验收专用:诊断瓦片是否仍处于占位状态。</summary>
    internal bool DiagnosticsPlaceholderVisible => DiagnosticTileForAcceptance.PlaceholderVisible;

    /// <summary>验收专用:presenter 侧锐度瓦片的占位文字(判断"未提取"状态用)。</summary>
    internal string? SharpnessPlaceholder => _presenter.SharpnessTile.Placeholder;

    /// <summary>验收专用:锐度瓦片视图是否还挂着位图。</summary>
    internal bool SharpnessTileHasBitmap => _sharpnessTile.HasBitmap;

    /// <summary>验收专用:抖动拖影瓦片视图是否还挂着矢量场。</summary>
    internal bool ShakeTileHasField => _shakeOverlay.HasField;

    /// <summary>验收专用:诊断瓦片视图是否都已清空旧内容并显示占位;余留项见 <see cref="DiagnosticViewStaleContent"/>。</summary>
    internal bool DiagnosticViewsCleared => DiagnosticViewStaleContent.Length == 0;

    /// <summary>
    /// 验收专用:诊断瓦片在视图层残留的内容(旧位图/旧矢量场/占位未显示)。
    /// 直接读原生控件状态,不以 presenter 状态代替渲染结果。
    /// </summary>
    internal string DiagnosticViewStaleContent
    {
        get
        {
            var stale = new List<string>();
            if (_sharpnessTile.HasBitmap) stale.Add("sharpness-bitmap");
            if (_shakeOverlay.HasField || _shakeTile.HasBitmap) stale.Add("shake-field");
            if (!_sharpnessTile.PlaceholderVisible) stale.Add("sharpness-placeholder-hidden");
            if (!_shakeTile.PlaceholderVisible) stale.Add("shake-placeholder-hidden");
#if PHOTOVIEWER_DINO
            if (_pcaTile.HasBitmap) stale.Add("pca-bitmap");
            if (_cosineTile.HasBitmap) stale.Add("cosine-bitmap");
            if (!_pcaTile.PlaceholderVisible) stale.Add("pca-placeholder-hidden");
            if (!_cosineTile.PlaceholderVisible) stale.Add("cosine-placeholder-hidden");
#endif
            return string.Join("+", stale);
        }
    }

#if PHOTOVIEWER_DINO
    /// <summary>验收专用:current cosine 角标文本。</summary>
    internal string CosineLabel => _cosineTile.LabelText;

    /// <summary>验收专用:当前 cosine 参考点(共享网格坐标)。</summary>
    internal (int X, int Y)? CosineReferenceForAcceptance => (_presenter.RefGridX, _presenter.RefGridY);

    /// <summary>验收专用:DINO 两张诊断瓦片是否都已出图(PCA-RGB + Cosine)。</summary>
    internal bool DinoDiagnosticsReady => _pcaTile.HasContent && _cosineTile.HasContent;

    /// <summary>验收专用:DINO 诊断瓦片是否仍处于未提取占位。</summary>
    internal bool DinoDiagnosticsPlaceholder => _pcaTile.PlaceholderVisible;

    private bool HasDinoDiagnostics => _pcaTile.HasBitmap && _cosineTile.HasBitmap;

    private WindowsDiagnosticTile DiagnosticTileForAcceptance => _pcaTile;
#else
    /// <summary>验收专用:标准版没有 cosine 参考点(EDITION-03)。</summary>
    internal (int X, int Y)? CosineReferenceForAcceptance => null;

    private bool HasDinoDiagnostics => true;

    private WindowsDiagnosticTile DiagnosticTileForAcceptance => _sharpnessTile;
#endif

    /// <summary>验收专用:抖动瓦片角标(判定文字)。</summary>
    internal string ShakeLabel => _shakeTile.LabelText;

    /// <summary>验收专用:瓦片边长(逻辑单位,由布局系统给出)。</summary>
    internal double TileSide => _tiles.Side;

    /// <summary>验收专用:全部瓦片是否等边长,且与布局算出的边长一致(防"挤成一坨/大小错位"回归)。</summary>
    internal bool TilesUniformlyArranged
    {
        get
        {
            double side = _tiles.Side;
            if (side <= 0 || _tiles.Children.Count == 0)
            {
                return false;
            }

            foreach (var child in _tiles.Children)
            {
                if (child is not FrameworkElement element)
                {
                    return false;
                }

                if (Math.Abs(element.ActualWidth - side) > 0.5 || Math.Abs(element.ActualHeight - side) > 0.5)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>验收专用:模拟诊断瓦片点击(与真实点击同一路径)。</summary>
    /// <param name="u">横向 0-1。</param>
    /// <param name="v">纵向 0-1。</param>
    internal void TriggerTileClickForAcceptance(double u, double v) => _presenter.OnTileClicked(u, v);

    internal bool HasFocusPreview => _presenter.Tiles.Contains(_presenter.FocusTile);

    internal bool HasFocusPreviewImage => _focusTile.HasImage;

    internal string? ActivePreviewLabel => _previewTracker.Active?.Label;

    internal Point PreviewTileCenterForAcceptance(bool focusTile)
        => CenterOf(focusTile ? _focusTile : _centerTile);

    internal Point DiagnosticTileCenterForAcceptance() => CenterOf(DiagnosticTileForAcceptance);

    // WinUI 的指针事件参数无法在进程内构造,验收从面板级状态机入口驱动。
    internal void SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase phase, uint pointerId, Point position)
        => TrackPreviewPointer(phase, pointerId, position);

    internal bool InvokePreviewAutomationForAcceptance(bool focusTile)
    {
        var tile = focusTile ? _focusTile : _centerTile;
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(tile)
            ?? tile.CreatePeerForAcceptance();
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
        {
            return false;
        }

        invoke.Invoke();
        return true;
    }

    internal string PreviewTileAutomationNameForAcceptance(bool focusTile)
        => AutomationProperties.GetName(focusTile ? _focusTile : _centerTile);

    internal string PreviewTileItemStatusForAcceptance(bool focusTile)
        => AutomationProperties.GetItemStatus(focusTile ? _focusTile : _centerTile);

    internal void TriggerPreviewDoubleTapForAcceptance(bool focusTile)
        => (focusTile ? _focusTile : _centerTile).TriggerFocusForAcceptance();

    internal void ClearPreviewHighlight() => ResetPreviewTracking();

    private Point CenterOf(FrameworkElement tile)
    {
        if (!_tiles.Children.Contains(tile) || tile.ActualWidth <= 0)
        {
            return new Point(double.NaN, double.NaN);
        }

        var origin = tile.TransformToVisual(this).TransformPoint(new Point(0, 0));
        return new Point(origin.X + (tile.ActualWidth / 2), origin.Y + (tile.ActualHeight / 2));
    }

    private void ResetPreviewTracking()
    {
        ReleasePreviewCapture();
        _previewTracker.Clear();
    }

    private void ReleasePreviewCapture()
    {
        _capturedPreview?.ReleasePointerCaptures();
        _capturedPreview = null;
    }

    /// <summary>切换上下/左右布局:上下布局瓦片横排,左右布局竖排。</summary>
    /// <param name="isRowLayout">是否为上下布局。</param>
    public void SetOrientation(bool isRowLayout)
    {
        _isRowLayout = isRowLayout;
        _tiles.Orientation = isRowLayout ? Orientation.Horizontal : Orientation.Vertical;
        ApplyRegionPadding();
    }

    /// <summary>
    /// SHELL-12：与控制栏相邻时并入同一工具区——朝主图一侧与主轴两端各留 <see cref="ToolRegionGeometry.Padding"/>,
    /// 靠控制栏一侧只留一份接缝 <see cref="ToolRegionGeometry.Spacing"/>，不叠加面板自身的内边距。
    /// </summary>
    /// <param name="joined">是否紧邻控制栏。</param>
    internal void SetJoinedToControls(bool joined)
    {
        if (_joinedToControls == joined)
        {
            return;
        }

        _joinedToControls = joined;
        ApplyRegionPadding();
    }

    /// <summary>按方向与相邻关系落内边距：交叉轴尾侧(行布局为下、列布局为右)在相邻时取接缝间距。</summary>
    private void ApplyRegionPadding()
    {
        double padding = ToolRegionGeometry.Padding;
        double trailing = _joinedToControls ? ToolRegionGeometry.Spacing : padding;
        _frame.Padding = _isRowLayout
            ? new Thickness(padding, padding, padding, trailing)
            : new Thickness(padding, padding, trailing, padding);
    }

    /// <summary>瓦片集合数量变化(进出对焦点等):主窗口据此重算分析栏交叉轴(ANALYSIS-03)。</summary>
    internal event Action? TileCountChanged;

    /// <summary>释放 presenter、订阅与自持位图。</summary>
    public void Detach()
    {
        _presenter.TilesChanged -= SyncTiles;
        _presenter.CrosshairChanged -= SyncCrosshair;
        _presenter.Dispose();
        _tiles.SideChanged = null;

        Loaded -= OnLoaded;
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= OnXamlRootChanged;
            _subscribedXamlRoot = null;
        }

        _main.PropertyChanged -= OnMainChanged;
        _main.Settings.PresentationChanged -= OnSettingsPresentationChanged;
        _session.Changed -= OnSessionChanged;

        ResetPreviewTracking();
        _focusTile.Dispose();
        _centerTile.Dispose();
#if PHOTOVIEWER_DINO
        _pcaTile.Dispose();
        _cosineTile.Dispose();
#endif
        _sharpnessTile.Dispose();
        _shakeTile.Dispose();
        _histogramTile.Dispose();
        _setHighlight(null);
    }

    /// <summary>主视图模型变化:切图/显隐交 presenter 重路由,换向只重排瓦片。</summary>
    private void OnMainChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsRowLayout):
                SetOrientation(_main.IsRowLayout);
                return;
            case nameof(MainViewModel.CurrentFile):
                // 换图即新代际:清掉上一张的位图缓存引用,否则同纵横比的换图会让同步误判"引用未变"。
                ResetDiagnosticSourceCache();
                ResetPreviewTracking();
                UpdatePreviewTiles();
                HostChanged?.Invoke();
                return;
            case nameof(MainViewModel.IsAnalysisViewVisible):
                ResetPreviewTracking();
                UpdatePreviewTiles();
                HostChanged?.Invoke();
                return;
        }
    }

    /// <summary>清掉诊断/直方图的"最近一次已上传源"引用与纵横比记忆,供换图代际使用。</summary>
    private void ResetDiagnosticSourceCache()
    {
        _lastHistogramSource = null;
        _lastSharpnessSource = null;
        _lastDiagnosticAspect = double.NaN;
#if PHOTOVIEWER_DINO
        _lastPcaSource = null;
        _lastCosineSource = null;
#endif
    }

    /// <summary>设置展示影响:分析栏开关切回 DB 只读路径或实时重算(共享分流为 <see cref="SettingsChangeImpact.Analysis"/>)。</summary>
    /// <param name="impact">本次设置变化影响的主屏区域。</param>
    private void OnSettingsPresentationChanged(SettingsChangeImpact impact)
    {
        if ((impact & SettingsChangeImpact.Localization) != 0)
        {
            _focusTile.SetLabel(Strings.Analysis.TileFocus);
            _centerTile.SetLabel(Strings.Analysis.TileCenter);
            _presenter.RefreshLocalization();
            SyncTiles();
        }

        if ((impact & SettingsChangeImpact.Analysis) != 0)
        {
            HostChanged?.Invoke();
        }
    }

    /// <summary>会话帧变化:细节预览与直方图跟随(换图、代理→Full、增强);诊断由 presenter 重路由。</summary>
    private void OnSessionChanged()
    {
        if (!_session.IsCurrentFileDisplayed)
        {
            ResetPreviewTracking();
        }

        UpdatePreviewTiles();
        HostChanged?.Invoke();
    }

    /// <summary>把 presenter 的瓦片状态同步到 Windows 控件,并在对焦点瓦片增删时重排容器。</summary>
    private void SyncTiles()
    {
        var views = _presenter.Tiles.Select(ViewFor).OfType<UIElement>().ToList();
        bool orderChanged = _tiles.Children.Count != views.Count
            || !views.SequenceEqual(_tiles.Children.Cast<UIElement>());
        if (orderChanged)
        {
            int previousCount = _tiles.Children.Count;
            _tiles.Children.Clear();
            foreach (var view in views)
            {
                _tiles.Children.Add(view);
            }

            if (previousCount != views.Count)
            {
                TileCountChanged?.Invoke();
            }
        }

        bool previewChanged = ApplyDetail(_centerTile, _presenter.CenterTile);
        if (_presenter.Tiles.Contains(_presenter.FocusTile))
        {
            previewChanged |= ApplyDetail(_focusTile, _presenter.FocusTile);
        }
        else
        {
            if (_previewTracker.Contains(_focusTile))
            {
                ResetPreviewTracking();
            }

            _focusTile.Clear();
        }

        var aspect = _presenter.AspectRatio;
        _histogramTile.SetAspect(1);
        _histogramTile.SetLabel(_presenter.HistogramTile.ShortLabel);
        if (_presenter.HistogramTile.Source == null)
        {
            // 直方图同样按"源为空即清图"处理,避免换图/失败后仍显示上一张的直方图。
            _lastHistogramSource = null;
            _histogramTile.ClearContent(_presenter.HistogramTile.Placeholder);
        }
        else if (!ReferenceEquals(_presenter.HistogramTile.Source, _lastHistogramSource))
        {
            _lastHistogramSource = _presenter.HistogramTile.Source;
            _histogramTile.SetBitmap(WindowsImageAdapter.ToSource(_presenter.HistogramTile.Source),
                _presenter.HistogramTile.Placeholder);
        }
        else
        {
            _histogramTile.SetPlaceholder(_presenter.HistogramTile.Placeholder);
        }

        SyncDiagnostic(_sharpnessTile, _presenter.SharpnessTile, ref _lastSharpnessSource, aspect);
#if PHOTOVIEWER_DINO
        SyncDiagnostic(_pcaTile, _presenter.PcaTile, ref _lastPcaSource, aspect);
        SyncDiagnostic(_cosineTile, _presenter.CosineTile, ref _lastCosineSource, aspect);
#endif

        _shakeTile.SetAspect(aspect);
        _shakeTile.SetLabel(_presenter.ShakeTile.ShortLabel);
        var shakeField = _presenter.ShakeTile.ShakeField;
        if (shakeField == null)
        {
            // 未提取/计算中/失败/换图:矢量场、压暗背景与旧主图一起清掉,只留占位文字。
            _lastShakeBackground = null;
            _shakeTile.ClearContent(_presenter.ShakeTile.Placeholder);
        }
        else
        {
            var background = _presenter.ShakeTile.Background;
            if (!ReferenceEquals(background, _lastShakeBackground))
            {
                _lastShakeBackground = background;
                _shakeTile.SetBackground(background == null ? null : WindowsImageAdapter.ToSource(background));
            }
            _shakeTile.SetPlaceholder(_presenter.ShakeTile.Placeholder);
        }

        _shakeOverlay.ShakeField = shakeField;

        SyncCrosshair();
        // presenter 的 ApplyEntry 会同步改 aspect/位图引用;细节中心/对焦点瓦片增删时才重裁,
        // 避免诊断刷新反复做 CPU 裁剪。
        if (previewChanged || orderChanged)
        {
            UpdatePreviewTiles();
        }
    }

    /// <summary>取 presenter 瓦片对应的 Windows 控件。</summary>
    private UIElement? ViewFor(AnalysisTile tile)
    {
        if (ReferenceEquals(tile, _presenter.CenterTile)) return _centerTile;
        if (ReferenceEquals(tile, _presenter.FocusTile)) return _focusTile;
        if (ReferenceEquals(tile, _presenter.HistogramTile)) return _histogramTile;
#if PHOTOVIEWER_DINO
        if (ReferenceEquals(tile, _presenter.PcaTile)) return _pcaTile;
        if (ReferenceEquals(tile, _presenter.CosineTile)) return _cosineTile;
#endif
        if (ReferenceEquals(tile, _presenter.SharpnessTile)) return _sharpnessTile;
        if (ReferenceEquals(tile, _presenter.ShakeTile)) return _shakeTile;
        return null;
    }

    /// <summary>把一个细节预览瓦片的中心/对焦框同步到控件;返回中心是否变化。</summary>
    private static bool ApplyDetail(AnalysisPreviewTile view, AnalysisTile tile)
    {
        Rect? frame = null;
        if (tile.FocusFrameWidth is { } width && tile.FocusFrameHeight is { } height)
        {
            frame = new Rect(
                Math.Clamp(tile.CenterU - (width / 2), 0, Math.Max(0, 1 - width)),
                Math.Clamp(tile.CenterV - (height / 2), 0, Math.Max(0, 1 - height)),
                width,
                height);
        }

        return view.SetCenter(tile.CenterU, tile.CenterV, frame);
    }

    /// <summary>
    /// 同步一张诊断瓦片。源为空(未提取/计算中/失败/换图)时无条件清掉旧图与缓存引用:
    /// 只靠位图引用比较会漏掉"缓存被代际重置、源与缓存都为 null"的情形 —— 旧位图会一直挂在瓦片上、
    /// 占位文字也因 <c>_image.Source</c> 非空而不显示。有源时才按引用比较,避免重复编码上传。
    /// </summary>
    private void SyncDiagnostic(WindowsDiagnosticTile view, AnalysisTile tile, ref DecodedImage? lastSource, double aspect)
    {
        if (aspect != _lastDiagnosticAspect)
        {
            _lastDiagnosticAspect = aspect;
#if PHOTOVIEWER_DINO
            _lastPcaSource = null;
            _lastCosineSource = null;
#endif
            _lastSharpnessSource = null;
        }

        view.SetAspect(aspect);
        view.SetLabel(tile.ShortLabel);
        if (tile.Source == null)
        {
            lastSource = null;
            view.ClearContent(tile.Placeholder);
            return;
        }

        if (!ReferenceEquals(tile.Source, lastSource))
        {
            lastSource = tile.Source;
            view.SetBitmap(WindowsDiagnosticBitmap.ToUpscaled(tile.Source, aspect), tile.Placeholder);
            return;
        }

        view.SetPlaceholder(tile.Placeholder);
    }

    /// <summary>
    /// 把 presenter 的准星同步到诊断瓦片;直方图与细节预览不显示准星(ANALYSIS-08)。
    /// 标准版只有锐度与抖动拖影两张瓦片共享准星,没有 cosine 参考点(EDITION-03)。
    /// </summary>
    private void SyncCrosshair()
    {
        double? u = _presenter.CrosshairU;
        double? v = _presenter.CrosshairV;
        _histogramTile.SetCrosshair(null, null);
#if PHOTOVIEWER_DINO
        foreach (var tile in new[] { _pcaTile, _cosineTile, _sharpnessTile, _shakeTile })
#else
        foreach (var tile in new[] { _sharpnessTile, _shakeTile })
#endif
        {
            tile.SetCrosshair(u, v);
        }
    }

    /// <summary>刷新细节预览:显示朝向的中心/对焦点裁剪,按瓦片物理尺寸输出。</summary>
    private void UpdatePreviewTiles()
    {
        if (!_main.IsAnalysisViewVisible
            || !_session.IsDisplaying(_main.CurrentFile?.File)
            || _session.IsProxy
            || _session.IsSubstitute)
        {
            _centerTile.Clear();
            _focusTile.Clear();
            return;
        }

        var image = _session.ImageFor(_main.CurrentFile?.File);
        double raster = XamlRoot?.RasterizationScale ?? 1;
        _lastRasterization = raster;
        int cropPixels = (int)Math.Round(_tiles.Side * raster);
        if (image == null || cropPixels <= 0)
        {
            _centerTile.Clear();
            _focusTile.Clear();
            return;
        }

        UpdatePreviewTile(_centerTile, _presenter.CenterTile, image, cropPixels);
        if (_presenter.Tiles.Contains(_presenter.FocusTile))
        {
            UpdatePreviewTile(_focusTile, _presenter.FocusTile, image, cropPixels);
        }
    }

    /// <summary>裁剪单张细节预览并转成 XAML 位图;裁剪源是容器朝向的展示帧。</summary>
    private void UpdatePreviewTile(AnalysisPreviewTile view, AnalysisTile tile, DecodedImage image, int cropPixels)
    {
        DecodedImage? crop = null;
        DecodedImage? scaled = null;
        try
        {
            crop = DisplayCrop.CropSquare(image, image.Orientation, tile.CenterU, tile.CenterV, cropPixels);
            if (crop == null)
            {
                view.Clear();
                return;
            }

            int output = cropPixels;
            var display = crop;
            if (crop.Width != output || crop.Height != output)
            {
                scaled = SkiaImageCodec.ScaleToExact(crop, output, output);
                if (scaled == null)
                {
                    view.Clear();
                    return;
                }

                display = scaled;
            }

            double displayWidth = image.Orientation >= 5 ? image.Height : image.Width;
            double displayHeight = image.Orientation >= 5 ? image.Width : image.Height;
            view.SetBitmap(WindowsImageAdapter.ToSource(display), cropPixels, displayWidth, displayHeight);
        }
        finally
        {
            scaled?.Release();
            crop?.Release();
        }
    }

    /// <summary>挂入可视化树后订阅 DPI 变化并按实际物理倍率重裁细节预览。</summary>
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

        double raster = XamlRoot?.RasterizationScale ?? 1;
        if (Math.Abs(raster - _lastRasterization) > 0.001)
        {
            _lastRasterization = raster;
            UpdatePreviewTiles();
        }
    }

    /// <summary>窗口跨屏或 DPI 变化后按新物理倍率重裁细节预览。</summary>
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        double raster = sender.RasterizationScale;
        if (raster <= 0 || double.IsNaN(raster) || Math.Abs(raster - _lastRasterization) <= 0.001)
        {
            return;
        }

        _lastRasterization = raster;
        UpdatePreviewTiles();
    }

    /// <summary>面板空白或瓦片间距点击:清空准星;细节预览与诊断瓦片自行处理各自命中。</summary>
    private void OnPanelBackgroundPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (PreviewTileAt(point.Position) != null)
        {
            return;
        }

        ClearCrosshair();
    }

    /// <summary>诊断瓦片点击:落准星;AI 版同时以点击点为 cosine 参考点重算,标准版只移准星(EDITION-03)。</summary>
    private void OnTileClicked(double u, double v) => _presenter.OnTileClicked(u, v);

    /// <summary>空白处点击:清空准星。</summary>
    private void ClearCrosshair() => _presenter.ClearCrosshair();

    private void Highlight(Rect? uv) => _setHighlight(_main.IsAnalysisViewVisible ? uv : null);

    private void ApplyPreviewTarget(AnalysisPreviewTile? tile)
    {
        foreach (var candidate in new[] { _focusTile, _centerTile })
        {
            if (!ReferenceEquals(candidate, tile))
            {
                candidate.SetHighlighted(false);
            }
        }

        if (tile == null)
        {
            Highlight(null);
            return;
        }

        tile.SetHighlighted(true);
        tile.PushHighlight();
    }

    private void OnPreviewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.PointerDeviceType == PointerDeviceType.Mouse)
        {
            return;
        }

        var tile = PreviewTileAt(point.Position);
        if (!_previewTracker.Press(e.Pointer.PointerId, tile))
        {
            return;
        }

        if (tile == null)
        {
            return;
        }

        if (_capturedPreview is { } previous && !ReferenceEquals(previous, tile))
        {
            previous.ReleasePointerCaptures();
            _capturedPreview = null;
        }

        if (tile.CapturePointer(e.Pointer))
        {
            _capturedPreview = tile;
        }
    }

    private void OnPreviewPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.PointerDeviceType == PointerDeviceType.Mouse
            || (point.PointerDeviceType == PointerDeviceType.Pen && !point.IsInContact))
        {
            TrackPreviewPointer(AnalysisPreviewPhase.Hover, e.Pointer.PointerId, point.Position);
            return;
        }

        TrackPreviewPointer(AnalysisPreviewPhase.Move, e.Pointer.PointerId, point.Position);
    }

    private void OnPreviewPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(this).PointerDeviceType == PointerDeviceType.Mouse)
        {
            return;
        }

        if (_previewTracker.End(e.Pointer.PointerId))
        {
            ReleasePreviewCapture();
        }
    }

    private void OnPreviewPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_previewTracker.End(e.Pointer.PointerId))
        {
            ReleasePreviewCapture();
        }
    }

    private void OnPreviewPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_previewTracker.End(e.Pointer.PointerId))
        {
            _capturedPreview = null;
        }
    }

    private void OnPreviewPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.PointerDeviceType == PointerDeviceType.Touch
            || (point.PointerDeviceType == PointerDeviceType.Pen && point.IsInContact))
        {
            return;
        }

        TrackPreviewPointer(AnalysisPreviewPhase.Hover, e.Pointer.PointerId, point.Position);
    }

    private void OnPreviewPointerExited(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (point.PointerDeviceType == PointerDeviceType.Touch)
        {
            return;
        }

        // 子元素之间切换也会冒泡出 PointerExited;真正离开面板才清除悬停。
        if (!ReferenceEquals(e.OriginalSource, this) && IsInsidePanel(point.Position))
        {
            return;
        }

        TrackPreviewPointer(AnalysisPreviewPhase.Leave, e.Pointer.PointerId, default);
    }

    private bool IsInsidePanel(Point position)
        => position.X >= 0 && position.Y >= 0
            && position.X <= ActualWidth && position.Y <= ActualHeight;

    private void TrackPreviewPointer(AnalysisPreviewPhase phase, uint pointerId, Point position)
    {
        switch (phase)
        {
            case AnalysisPreviewPhase.Hover:
                _previewTracker.Hover(PreviewTileAt(position));
                break;
            case AnalysisPreviewPhase.Leave:
                _previewTracker.Leave();
                break;
            case AnalysisPreviewPhase.Press:
                _previewTracker.Press(pointerId, PreviewTileAt(position));
                break;
            case AnalysisPreviewPhase.Move:
                _previewTracker.Move(pointerId, PreviewTileAt(position));
                break;
            default:
                _previewTracker.End(pointerId);
                break;
        }
    }

    private AnalysisPreviewTile? PreviewTileAt(Point position)
    {
        foreach (var child in _tiles.Children)
        {
            if (child is not AnalysisPreviewTile tile
                || tile.Visibility != Visibility.Visible
                || tile.ActualWidth <= 0
                || tile.ActualHeight <= 0)
            {
                continue;
            }

            var origin = tile.TransformToVisual(this).TransformPoint(new Point(0, 0));
            if (new Rect(origin.X, origin.Y, tile.ActualWidth, tile.ActualHeight).Contains(position))
            {
                return tile;
            }
        }

        return null;
    }

    // 优先级:按下指针 > 悬停 > 键盘固定,任何时刻只有一个活动目标;结束事件按指针 id 过滤。
    private sealed class PreviewHighlightTracker
    {
        private readonly Action<AnalysisPreviewTile?> _changed;
        private AnalysisPreviewTile? _hoverTile;
        private AnalysisPreviewTile? _pointerTile;
        private AnalysisPreviewTile? _pinnedTile;
        private AnalysisPreviewTile? _announced;
        private uint? _pointerId;
        private bool _pointerFromDetail;

        public PreviewHighlightTracker(Action<AnalysisPreviewTile?> changed) => _changed = changed;

        public AnalysisPreviewTile? Active
            => _pointerId != null ? _pointerTile : _hoverTile ?? _pinnedTile;

        public bool Contains(AnalysisPreviewTile tile)
            => ReferenceEquals(_pointerTile, tile)
                || ReferenceEquals(_hoverTile, tile)
                || ReferenceEquals(_pinnedTile, tile);

        public void Hover(AnalysisPreviewTile? tile)
        {
            _hoverTile = tile;
            if (_pointerId == null)
            {
                Announce();
            }
        }

        public void Leave() => Hover(null);

        public bool Press(uint pointerId, AnalysisPreviewTile? tile)
        {
            if (_pointerId is { } active && active != pointerId)
            {
                return false;
            }

            _pointerId = pointerId;
            _pointerTile = tile;
            _pointerFromDetail = tile != null;
            Announce();
            return true;
        }

        // 起点不在细节预览的触控不能滑入点亮,否则会抢走诊断瓦片的点按意图。
        public void Move(uint pointerId, AnalysisPreviewTile? tile)
        {
            if (_pointerId != pointerId || !_pointerFromDetail)
            {
                return;
            }

            _pointerTile = tile;
            Announce();
        }

        public bool End(uint pointerId)
        {
            if (_pointerId != pointerId)
            {
                return false;
            }

            _pointerId = null;
            _pointerTile = null;
            _pointerFromDetail = false;
            Announce();
            return true;
        }

        public void TogglePinned(AnalysisPreviewTile tile)
        {
            _pinnedTile = ReferenceEquals(_pinnedTile, tile) ? null : tile;
            if (_pointerId == null)
            {
                Announce();
            }
        }

        public void ClearPinned()
        {
            _pinnedTile = null;
            if (_pointerId == null)
            {
                Announce();
            }
        }

        public void Clear()
        {
            _pointerId = null;
            _pointerTile = null;
            _pointerFromDetail = false;
            _hoverTile = null;
            _pinnedTile = null;
            _announced = null;
            _changed(null);
        }

        private void Announce()
        {
            var active = Active;
            if (ReferenceEquals(active, _announced))
            {
                return;
            }

            _announced = active;
            _changed(active);
        }
    }

    /// <summary>
    /// 细节预览瓦片:源像素 1:1 方形裁剪、左上药丸标签、活动目标联动主图绿框、双击把主图对准预览中心。
    /// </summary>
    private sealed class AnalysisPreviewTile : Grid
    {
        private readonly Image _image;
        private readonly Grid _content;
        private readonly CompositionGeometricClip _contentClip;
        private readonly CompositionRoundedRectangleGeometry _contentClipGeometry;
        private readonly Border _outer;
        private readonly Action<double, double> _focus;
        private readonly Action<Rect?> _highlight;
        private readonly TextBlock _labelText;
        private string _label;
        private double _centerU = 0.5;
        private double _centerV = 0.5;
        private Rect? _frameRect;
        private int _cropPixels;
        private double _displayWidth;
        private double _displayHeight;
        private bool _isHighlighted;

        public AnalysisPreviewTile(string label, Action<double, double> focus, Action<Rect?> highlight)
        {
            _focus = focus;
            _highlight = highlight;
            _label = label;
            var labelText = new TextBlock
            {
                Text = label,
                FontSize = DesignTokens.AnalysisBadgeFontSize,
                Foreground = AnalysisLabelForegroundBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _labelText = labelText;
            var labelHost = new Border
            {
                Background = AnalysisLabelBackgroundBrush,
                CornerRadius = new CornerRadius(AnalysisPanelGeometry.BadgeCornerRadius),
                Height = AnalysisPanelGeometry.BadgeHeight,
                Padding = new Thickness(DesignTokens.AnalysisBadgePaddingX, 0, DesignTokens.AnalysisBadgePaddingX, 0),
                Margin = new Thickness(AnalysisPanelGeometry.BadgeInset),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = labelText,
                IsHitTestVisible = false,
            };
            _image = new Image
            {
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            var content = new Grid();
            content.Children.Add(_image);
            content.Children.Add(labelHost);
            _content = content;
            var contentVisual = ElementCompositionPreview.GetElementVisual(_content);
            var compositor = contentVisual.Compositor;
            _contentClipGeometry = compositor.CreateRoundedRectangleGeometry();
            _contentClipGeometry.CornerRadius = new Vector2((float)AnalysisPanelGeometry.TileInnerCornerRadius);
            _contentClipGeometry.Size = new Vector2((float)_content.ActualWidth, (float)_content.ActualHeight);
            _contentClip = compositor.CreateGeometricClip(_contentClipGeometry);
            contentVisual.Clip = _contentClip;
            _content.SizeChanged += (_, e) =>
            {
                _contentClipGeometry.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
            };
            _outer = new Border
            {
                Background = AnalysisTileBackgroundBrush,
                BackgroundSizing = BackgroundSizing.InnerBorderEdge,
                BorderBrush = AnalysisTileBorderBrush,
                BorderThickness = new Thickness(AnalysisPanelGeometry.TileBorderWidth),
                CornerRadius = new CornerRadius(AnalysisPanelGeometry.TileCornerRadius),
                Child = _content,
            };
            Children.Add(_outer);

            IsTabStop = true;
            UseSystemFocusVisuals = true;
            AutomationProperties.SetName(this, Strings.Analysis.PreviewLabel(label));
            AutomationProperties.SetHelpText(this, Strings.Analysis.GreenFrameHelpToggle);
            AutomationProperties.SetItemStatus(this, Strings.Analysis.GreenFrameHidden);
            KeyDown += (_, e) =>
            {
                if (e.Key is VirtualKey.Enter or VirtualKey.Space)
                {
                    PinToggleRequested?.Invoke();
                    e.Handled = true;
                }
                else if (e.Key == VirtualKey.Escape)
                {
                    PinClearRequested?.Invoke();
                    e.Handled = true;
                }
            };

            DoubleTapped += (_, e) =>
            {
                FocusCenter();
                e.Handled = true;
            };
        }

        public Action? PinToggleRequested { get; set; }

        public Action? PinClearRequested { get; set; }

        public void SetLabel(string label)
        {
            _label = label;
            _labelText.Text = label;
            AutomationProperties.SetName(this, Strings.Analysis.PreviewLabel(label));
            AutomationProperties.SetItemStatus(this,
                _isHighlighted ? Strings.Analysis.GreenFrameShown : Strings.Analysis.GreenFrameHidden);
            AutomationProperties.SetHelpText(this,
                _isHighlighted ? Strings.Analysis.GreenFrameHelpClear : Strings.Analysis.GreenFrameHelpToggle);
        }

        internal void TogglePinnedFromAutomation() => PinToggleRequested?.Invoke();

        internal AutomationPeer CreatePeerForAcceptance() => OnCreateAutomationPeer();

        protected override AutomationPeer OnCreateAutomationPeer()
            => new AnalysisPreviewTileAutomationPeer(this);

        private sealed class AnalysisPreviewTileAutomationPeer(AnalysisPreviewTile owner)
            : FrameworkElementAutomationPeer(owner), IInvokeProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore()
                => AutomationControlType.Button;

            protected override string GetClassNameCore() => nameof(AnalysisPreviewTile);

            protected override object GetPatternCore(PatternInterface patternInterface)
                => patternInterface == PatternInterface.Invoke
                    ? this
                    : base.GetPatternCore(patternInterface);

            public void Invoke()
            {
                if (Owner is not AnalysisPreviewTile tile)
                {
                    return;
                }

                if (tile.DispatcherQueue.HasThreadAccess)
                {
                    tile.TogglePinnedFromAutomation();
                }
                else
                {
                    tile.DispatcherQueue.TryEnqueue(tile.TogglePinnedFromAutomation);
                }
            }
        }

        public string Label => _label;

        public void TriggerFocusForAcceptance() => FocusCenter();

        /// <summary>是否已贴上裁剪图。</summary>
        public bool HasImage => _image.Source != null;

        /// <summary>设置中心与可选的对焦框(显示朝向 uv);返回中心/框是否变化。</summary>
        /// <param name="u">中心 u。</param>
        /// <param name="v">中心 v。</param>
        /// <param name="frame">对焦框 uv 矩形;null 表示联动裁剪区。</param>
        public bool SetCenter(double u, double v, Rect? frame)
        {
            bool changed = Math.Abs(_centerU - u) > 1e-9 || Math.Abs(_centerV - v) > 1e-9 || _frameRect != frame;
            _centerU = u;
            _centerV = v;
            _frameRect = frame;
            PushHighlight();
            return changed;
        }

        /// <summary>设置已裁好的显示朝向裁剪图与几何(裁剪边长、展示帧显示宽高)。</summary>
        /// <param name="bitmap">XAML 位图;null 清空。</param>
        /// <param name="cropPixels">裁剪边长(源/代理像素)。</param>
        /// <param name="displayWidth">展示帧显示朝向宽(代理像素)。</param>
        /// <param name="displayHeight">展示帧显示朝向高(代理像素)。</param>
        public void SetBitmap(WriteableBitmap? bitmap, int cropPixels, double displayWidth, double displayHeight)
        {
            _image.Source = bitmap;
            _cropPixels = cropPixels;
            _displayWidth = displayWidth;
            _displayHeight = displayHeight;
            PushHighlight();
        }

        /// <summary>清空显示(无帧时保留 #222 底色)。</summary>
        public void Clear()
        {
            _image.Source = null;
            _cropPixels = 0;
            _displayWidth = 0;
            _displayHeight = 0;
            // 没有可框选的源像素时撤掉绿框;活动目标本身由面板状态机清除。
            PushHighlight();
        }

        /// <summary>释放自持位图引用与合成裁切。</summary>
        public void Dispose()
        {
            ElementCompositionPreview.GetElementVisual(_content).Clip = null;
            _contentClip.Dispose();
            _contentClipGeometry.Dispose();
            _image.Source = null;
            _isHighlighted = false;
        }

        /// <summary>标记本瓦片是否为当前唯一活动目标;辅助技术读出相同状态。</summary>
        public void SetHighlighted(bool highlighted)
        {
            _isHighlighted = highlighted;
            _outer.BorderBrush = highlighted ? AnalysisHighlightBrush : AnalysisTileBorderBrush;
            AutomationProperties.SetItemStatus(this,
                highlighted ? Strings.Analysis.GreenFrameShown : Strings.Analysis.GreenFrameHidden);
            AutomationProperties.SetHelpText(this, highlighted
                ? Strings.Analysis.GreenFrameHelpClear
                : Strings.Analysis.GreenFrameHelpShow);
        }

        private void FocusCenter() => _focus(_centerU, _centerV);

        public void PushHighlight()
        {
            if (!_isHighlighted)
            {
                return;
            }

            if (_image.Source == null || _displayWidth <= 0 || _displayHeight <= 0)
            {
                _highlight(null);
                return;
            }

            if (_frameRect is { } frame)
            {
                _highlight(frame);
                return;
            }

            double widthUv = Math.Min(1, _cropPixels / _displayWidth);
            double heightUv = Math.Min(1, _cropPixels / _displayHeight);
            var rect = new Rect(
                Math.Clamp(_centerU - (widthUv / 2), 0, Math.Max(0, 1 - widthUv)),
                Math.Clamp(_centerV - (heightUv / 2), 0, Math.Max(0, 1 - heightUv)),
                widthUv,
                heightUv);
            _highlight(rect);
        }
    }

}

internal enum AnalysisPreviewPhase
{
    Hover,
    Leave,
    Press,
    Move,
    Release,
    Cancel,
    CaptureLost,
}
