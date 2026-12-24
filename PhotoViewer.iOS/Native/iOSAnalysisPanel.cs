using System.ComponentModel;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Settings;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 原生分析栏（UIKit 版）：常驻侧栏，按共享 <see cref="AnalysisPresenter"/> 的瓦片顺序渲染
/// 细节预览（中心 / 对焦点）、直方图与诊断瓦片（AI 版含 DINO PCA / Cosine，标准版只有 CV 锐度 / 抖动）。
/// 几何与分析栏设计（ANALYSIS-01）/Mac 原生分析栏同口径：瓦片边长、间距、内边距与交叉轴取共享
/// <see cref="AnalysisPanelGeometry"/>；行布局排在主图下方、列布局排在主图右侧；
/// 手机竖屏交叉轴只留两份行内间距，手机横屏在控制栏相邻侧零内边距
/// （瓦片到控制栏元素只留一份行内间距）。
/// 背景由宿主栏位背景承担（系统深色模糊材质），面板本身透明，朝主图一侧保留共享分隔线色与厚度；
/// 空白处点击清空准星。
/// 细节裁剪从展示会话取源图：F16 代理与 8 位 P3 Full 都经共享 <see cref="DisplayCrop"/> 转成显示朝向 sRGB8。
/// </summary>
internal sealed class iOSAnalysisPanel : UIView
{
    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session;
    private readonly iOSAnalysisHost _host;
    private readonly AnalysisPresenter _presenter;
    private readonly UIView _divider = new();
    private readonly UITapGestureRecognizer _blankTap;
    private readonly Dictionary<AnalysisTile, UIView> _views = [];
    private readonly List<AnalysisTile> _order = [];
    private readonly Dictionary<AnalysisTile, DecodedImage?> _imageKeys = [];
    private readonly Dictionary<AnalysisTile, UIImage?> _images = [];
    private readonly Dictionary<AnalysisTile, DecodedImage?> _backgroundImageKeys = [];
    private readonly Dictionary<AnalysisTile, UIImage?> _backgroundImages = [];
    private readonly Dictionary<AnalysisTile, (DecodedImage? Source, double U, double V, int Pixels)> _cropKeys = [];
    private bool _disposed;
    private double _tileSize;
    private bool _horizontal = true;

    /// <summary>细节预览高亮变化：是否高亮、归一化中心、对焦框归一化宽高（无对焦框为 null）。</summary>
    internal Action<bool, double, double, double?, double?>? DetailHighlight { get; set; }

    /// <summary>细节预览双击/点按：请求主图定位到该归一化点并放大。</summary>
    internal Action<double, double>? DetailFocusRequested { get; set; }

    /// <summary>当前瓦片数（决定边长分配的 n）。</summary>
    internal int TileCount => _order.Count;

    /// <summary>细节预览的裁剪窗口边长（源像素，等于瓦片边长）。</summary>
    internal int CropPixels => Math.Max(1, (int)Math.Round(_tileSize));

    /// <summary>共享分析状态机，供验收读取瓦片数据与准星。</summary>
    internal AnalysisPresenter Presenter => _presenter;

    /// <summary>按 presenter 顺序排列的原生瓦片视图，供几何验收读取。</summary>
    internal IReadOnlyList<UIView> TileViews => _order.Select(tile => _views[tile]).ToArray();

    /// <summary>细节预览瓦片（供验收核对活动目标/高亮与内容）。</summary>
    internal IReadOnlyList<iOSDetailPreview> DetailPreviews
        => _order.Where(tile => tile.Kind == AnalysisTileKind.Detail).Select(tile => (iOSDetailPreview)_views[tile]).ToArray();

    /// <summary>构造：建立宿主、presenter 与全部状态订阅。</summary>
    /// <param name="main">共享主 VM。</param>
    /// <param name="session">原生展示加载会话。</param>
    internal iOSAnalysisPanel(MainViewModel main, PhotoLoadSession session) : base(CGRect.Empty)
    {
        _main = main;
        _session = session;
        BackgroundColor = UIColor.Clear;
        _divider.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorDivider);
        AddSubview(_divider);

        _host = new iOSAnalysisHost(main, session);
        _presenter = new AnalysisPresenter(_host);

        // 空白点击清空准星：瓦片与细节预览自身的点按优先（委托按命中视图排除）。
        _blankTap = new UITapGestureRecognizer(_ => _presenter.ClearCrosshair());
        _blankTap.Delegate = new BlankTapDelegate();
        AddGestureRecognizer(_blankTap);
        _presenter.TilesChanged += Sync;
        _presenter.CrosshairChanged += Sync;

        _main.PropertyChanged += OnMainChanged;
        _main.Settings.PropertyChanged += OnSettingsChanged;
        _session.Changed += OnSessionChanged;
        _inactiveObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIApplication.WillResignActiveNotification, _ => ClearDetailHighlight());
        _sceneInactiveObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIScene.WillDeactivateNotification, notification =>
        {
            if (notification.Object?.Handle == Window?.WindowScene?.Handle) ClearDetailHighlight();
        });
        Sync();
    }

    /// <summary>是否手机竖屏：分析栏接在顶行之下，不画顶部分隔线，交叉轴只留一份行内间距。</summary>
    internal bool PhonePortrait { get; set; }

    internal bool PhoneLandscape { get; set; }

    private bool IsCompactLayout => PhonePortrait || PhoneLandscape;

    private double MainPadding => PhonePortrait || PhoneLandscape
        ? ToolRegionGeometry.PhonePadding : AnalysisPanelGeometry.Padding;

    /// <summary>与控制内容相邻时，共用工具区外边距，并在分析内容末端保留一份接缝间距。</summary>
    internal bool JoinedToControls { get; set; }

    /// <summary>相邻控制栏在面板右侧（刘海在左时控制栏在右）；为 false 时相邻侧是面板左边。</summary>
    internal bool ControlsOnRight { get; set; }

    /// <summary>朝主图一侧的分隔线当前是否可见（手机竖屏不画）。</summary>
    internal bool DividerVisible => !_divider.Hidden;

    /// <summary>分隔线在面板局部坐标中的左缘：始终在朝主图一侧（验收核对镜像方向）。</summary>
    internal double DividerX => (double)_divider.Frame.X;

    /// <summary>
    /// 交叉轴尺寸取共同工具区几何；手机竖屏保留顶栏的两侧行内间距。
    /// </summary>
    /// <param name="availableMain">主轴可用长度（不含安全区让位）。</param>
    /// <returns>需为面板分配的交叉轴长度。</returns>
    internal double CrossSize(double availableMain)
    {
        double tile = AnalysisPanelGeometry.TileSize(availableMain, _order.Count, MainPadding);
        if (PhonePortrait) return tile + DesignTokens.ShellPhoneRowInset * 2;
        return ToolRegionGeometry.AnalysisWidth(tile, JoinedToControls,
            PhoneLandscape ? ToolRegionGeometry.PhonePadding : null);
    }

    /// <summary>
    /// 按交叉轴可用长度摆放瓦片，并刷新朝主图一侧的分隔线。
    /// 行布局瓦片横排、分隔线在顶边；列布局瓦片纵排、分隔线在朝主图一侧；手机竖屏不画分隔线（顶行背景已给出边界），
    /// 交叉轴起点取一份行内间距；手机横屏控制栏可见时瓦片贴相邻侧、零内边距，分隔线仍在朝主图一侧。
    /// </summary>
    /// <param name="horizontal">行布局（瓦片横排）为 true。</param>
    /// <param name="availableMain">主轴可用长度（已扣除安全区）。</param>
    /// <param name="startInset">主轴起点让位（行布局为安全区左内边距，列布局为安全区顶内边距）。</param>
    internal void Arrange(bool horizontal, double availableMain, double startInset)
    {
        _horizontal = horizontal;
        SyncCompactBadge();
        double tile = AnalysisPanelGeometry.TileSize(availableMain, _order.Count, MainPadding);
        double availableCross = horizontal ? (double)Bounds.Height : (double)Bounds.Width;
        double insets = PhonePortrait
            ? DesignTokens.ShellPhoneRowInset * 2
            : ToolRegionGeometry.AnalysisWidth(0, JoinedToControls, PhoneLandscape ? ToolRegionGeometry.PhonePadding : null);
        tile = Math.Clamp(availableCross - insets, 0, tile);
        _tileSize = tile;
        double cross = CrossOffset();
        // 瓦片从主轴内边距处起排，剩余不足一枚的零头留在末端。
        for (int i = 0; i < _order.Count; i++)
        {
            double offset = startInset + AnalysisPanelGeometry.TileOffset(i, tile, MainPadding);
            _views[_order[i]].Frame = horizontal
                ? new CGRect(offset, cross, tile, tile)
                : new CGRect(cross, offset, tile, tile);
        }
        _divider.Hidden = PhonePortrait;
        // 分隔线始终在朝主图一侧：相邻控制栏在右时面板左边朝主图，镜像时面板右边朝主图。
        double dividerThickness = DesignTokens.ShellDividerThickness;
        double dividerX = !horizontal && !ControlsOnRight ? Math.Max(0, (double)Bounds.Width - dividerThickness) : 0;
        _divider.Frame = horizontal
            ? new CGRect(0, 0, Bounds.Width, dividerThickness)
            : new CGRect(dividerX, 0, dividerThickness, Bounds.Height);
        foreach (var detail in _order)
            if (detail.Kind == AnalysisTileKind.Detail) UpdateDetailCrop(detail);
    }

    /// <summary>
    /// 瓦片的交叉轴起点：外侧留工具区内边距，镜像后相邻侧留接缝间距。
    /// </summary>
    /// <returns>交叉轴起点。</returns>
    private double CrossOffset()
    {
        if (PhonePortrait) return DesignTokens.ShellPhoneRowInset;
        return !_horizontal && JoinedToControls && !ControlsOnRight
            ? ToolRegionGeometry.Spacing : PhoneLandscape ? ToolRegionGeometry.PhonePadding : ToolRegionGeometry.Padding;
    }

    /// <summary>清除全部细节预览的绿框（分析栏隐藏或切图时由宿主调用）。</summary>
    private iOSDetailPreview? _activeDetail;
    private long _activityOwner;
    private long? _touchOwner;
    private NSObject? _inactiveObserver;
    private NSObject? _sceneInactiveObserver;

    internal void ClearDetailHighlight()
    {
        _touchOwner = null;
        _activityOwner = 0;
        _activeDetail = null;
        foreach (var detail in DetailPreviews) detail.ClearHighlight();
    }

    internal void SetDetailActivity(iOSDetailPreview preview, bool active, long owner)
    {
        if (!active)
        {
            if (_activityOwner != owner || !ReferenceEquals(_activeDetail, preview)) return;
            _activeDetail = null;
            preview.SetHighlighted(false);
            return;
        }
        if (Hidden || _touchOwner is { } touchOwner && touchOwner != owner) return;
        if (!ReferenceEquals(_activeDetail, preview)) _activeDetail?.SetHighlighted(false);
        _activeDetail = preview;
        _activityOwner = owner;
        preview.SetHighlighted(true);
    }

    internal void RouteDetailTouch(long owner, CGPoint point, UITouchPhase phase)
    {
        if (phase == UITouchPhase.Began) _touchOwner = owner;
        if (_touchOwner != owner) return;
        if (phase is UITouchPhase.Ended or UITouchPhase.Cancelled)
        {
            ClearDetailHighlight();
            return;
        }
        var target = DetailPreviews.FirstOrDefault(preview => !preview.Hidden && preview.Frame.Contains(point));
        if (target == null)
        {
            _activeDetail?.SetHighlighted(false);
            _activeDetail = null;
        }
        else SetDetailActivity(target, true, owner);
    }

    /// <summary>把 presenter 的瓦片状态同步到原生视图（位图按引用比较，未变化不重编码）。</summary>
    private void Sync()
    {
        if (_disposed) return;
        var tiles = _presenter.Tiles;
        if (!_order.SequenceEqual(tiles)) RebuildViews(tiles);

        foreach (var tile in tiles)
        {
            if (tile.Kind == AnalysisTileKind.Detail)
            {
                var preview = (iOSDetailPreview)_views[tile];
                preview.CornerLabel = tile.ShortLabel;
                preview.SetCenter(tile.CenterU, tile.CenterV, tile.FocusFrameWidth, tile.FocusFrameHeight);
                UpdateDetailCrop(tile);
                continue;
            }

            bool histogram = tile.Kind == AnalysisTileKind.Histogram;
            var view = (iOSDiagnosticTile)_views[tile];
            view.AspectRatio = histogram ? 1.0 : _presenter.AspectRatio;
            view.CornerLabel = tile.ShortLabel;
            view.Label = tile.Caption;
            view.PlaceholderText = tile.Placeholder;
            view.Source = ImageFor(tile);
            view.BackgroundSource = BackgroundImageFor(tile);
            view.SetCrosshair(histogram ? null : _presenter.CrosshairU, histogram ? null : _presenter.CrosshairV);
            if (ReferenceEquals(tile, _presenter.ShakeTile) && view.Overlay is iOSShakeFieldView shake)
                shake.ShakeField = tile.ShakeField;
        }
    }

    /// <summary>瓦片集合顺序或数量变化（对焦点出现/消失）时重建原生视图。</summary>
    /// <param name="tiles">presenter 当前的瓦片顺序。</param>
    private void RebuildViews(IReadOnlyList<AnalysisTile> tiles)
    {
        ClearDetailHighlight();
        foreach (var view in _views.Values)
        {
            view.RemoveFromSuperview();
            view.Dispose();
        }
        _views.Clear();
        _order.Clear();
        DisposeCachedImages();
        _cropKeys.Clear();

        foreach (var tile in tiles)
        {
            UIView view;
            if (tile.Kind == AnalysisTileKind.Detail)
            {
                var preview = new iOSDetailPreview();
                preview.CompactBadge = IsCompactLayout;
                preview.HighlightChanged = (on, u, v, frameWidth, frameHeight) => DetailHighlight?.Invoke(on, u, v, frameWidth, frameHeight);
                preview.ActivityChanged = SetDetailActivity;
                preview.TouchChanged = RouteDetailTouch;
                preview.FocusRequested = (u, v) => DetailFocusRequested?.Invoke(u, v);
                view = preview;
            }
            else
            {
                var diagnostic = new iOSDiagnosticTile();
                diagnostic.CompactBadge = IsCompactLayout;
                if (tile.Kind == AnalysisTileKind.Diagnostic)
                {
                    diagnostic.TileClicked = (u, v) => _presenter.OnTileClicked(u, v);
                    diagnostic.BlankClicked = _presenter.ClearCrosshair;
                }
                if (ReferenceEquals(tile, _presenter.ShakeTile))
                    diagnostic.Overlay = new iOSShakeFieldView();
                view = diagnostic;
            }
            AddSubview(view);
            _views[tile] = view;
            _order.Add(tile);
        }
        // 尺寸可能还没分到；用当前面板尺寸先排一次，宿主布局会再次调用。
        Arrange(_horizontal, _horizontal ? (double)Bounds.Width : (double)Bounds.Height, 0);
    }

    /// <summary>把当前主屏形态的角标档位下发给全部瓦片（手机形态用紧凑档）。</summary>
    private void SyncCompactBadge()
    {
        bool compact = IsCompactLayout;
        foreach (var view in _views.Values)
        {
            switch (view)
            {
                case iOSDetailPreview preview: preview.CompactBadge = compact; break;
                case iOSDiagnosticTile diagnostic: diagnostic.CompactBadge = compact; break;
            }
        }
    }

    /// <summary>按瓦片位图引用取（并按需创建）原生位图；同一 <see cref="DecodedImage"/> 实例只编码一次，替换时释放旧图。</summary>
    /// <param name="tile">目标瓦片。</param>
    /// <returns>由本面板缓存持有的位图。</returns>
    private UIImage? ImageFor(AnalysisTile tile)
        => CachedImageFor(tile, tile.Source, _imageKeys, _images);

    /// <summary>按瓦片背景位图引用取（并按需创建）压暗底图，替换时释放旧图。</summary>
    /// <param name="tile">目标瓦片。</param>
    /// <returns>由本面板缓存持有的背景位图。</returns>
    private UIImage? BackgroundImageFor(AnalysisTile tile)
        => CachedImageFor(tile, tile.Background, _backgroundImageKeys, _backgroundImages);

    private static UIImage? CachedImageFor(AnalysisTile tile, DecodedImage? key,
        Dictionary<AnalysisTile, DecodedImage?> keys, Dictionary<AnalysisTile, UIImage?> images)
    {
        if (keys.TryGetValue(tile, out var cached) && ReferenceEquals(cached, key))
            return images[tile];
        if (images.TryGetValue(tile, out var previous))
            previous?.Dispose();
        var image = key == null ? null : iOSSymbols.CreateThumbnail(key);
        keys[tile] = key;
        images[tile] = image;
        return image;
    }

    private void DisposeCachedImages()
    {
        foreach (var image in _images.Values) image?.Dispose();
        foreach (var image in _backgroundImages.Values) image?.Dispose();
        _imageKeys.Clear();
        _images.Clear();
        _backgroundImageKeys.Clear();
        _backgroundImages.Clear();
    }

    /// <summary>细节预览的裁剪内容：从展示会话的全分辨率图按显示朝向裁 1:1 方块；代理期与当前文件未上屏时留空。</summary>
    /// <param name="tile">细节预览瓦片。</param>
    private void UpdateDetailCrop(AnalysisTile tile)
    {
        var preview = (iOSDetailPreview)_views[tile];
        var source = !_session.IsDisplaying(_main.CurrentFile?.File) || _session.IsProxy || _session.IsSubstitute
            ? null
            : _session.Image;
        int pixels = Math.Max(1, (int)Math.Round(_tileSize));
        var key = (source, tile.CenterU, tile.CenterV, pixels);
        if (_cropKeys.TryGetValue(tile, out var previous) && previous == key) return;
        _cropKeys[tile] = key;

        if (source == null || !source.TryAcquire())
        {
            preview.SetContent(null);
            return;
        }
        DecodedImage? crop = null;
        try { crop = DisplayCrop.CropSquare(source, source.Orientation, tile.CenterU, tile.CenterV, pixels); }
        finally { source.Release(); }

        if (crop == null)
        {
            preview.SetContent(null);
            return;
        }
        try { preview.SetContent(iOSSymbols.CreateThumbnail(crop)); }
        finally { crop.Dispose(); }
    }

    /// <summary>主 VM 状态变化：可见性 / 布局 / 当前图都会重新路由。</summary>
    /// <param name="sender">事件源（主 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnMainChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.CurrentFile)
            || args.PropertyName == nameof(MainViewModel.IsAnalysisViewVisible) && !_main.IsAnalysisViewVisible)
            ClearDetailHighlight();
        if (args.PropertyName is nameof(MainViewModel.CurrentFile) or nameof(MainViewModel.IsRowLayout)
            or nameof(MainViewModel.IsAnalysisViewVisible))
            _host.Raise();
    }

    /// <summary>「即时计算 DINO / CV」开关变化后重新路由（标准版只保留 CV 开关）。</summary>
    /// <param name="sender">事件源（设置 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SettingsViewModel.AnalysisImmediateCompute)
            or nameof(SettingsViewModel.AnalysisImmediateCvCompute)) _host.Raise();
    }

    /// <summary>展示图（代理 ↔ Full、增强切换）变化后刷新细节裁剪并重新路由。</summary>
    private void OnSessionChanged()
    {
        if (_disposed) return;
        foreach (var tile in _order)
            if (tile.Kind == AnalysisTileKind.Detail) UpdateDetailCrop(tile);
        _host.Raise();
    }

    /// <summary>语言切换后刷新共享分析瓦片角标与占位，并立即同步原生视图。</summary>
    internal void RefreshLocalization()
    {
        if (_disposed) return;
        _presenter.RefreshLocalization();
        Sync();
    }

    /// <summary>注销订阅并释放 presenter 持有的位图。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            ClearDetailHighlight();
            if (_inactiveObserver != null) NSNotificationCenter.DefaultCenter.RemoveObserver(_inactiveObserver);
            if (_sceneInactiveObserver != null) NSNotificationCenter.DefaultCenter.RemoveObserver(_sceneInactiveObserver);
            _main.PropertyChanged -= OnMainChanged;
            _main.Settings.PropertyChanged -= OnSettingsChanged;
            _session.Changed -= OnSessionChanged;
            _presenter.TilesChanged -= Sync;
            _presenter.CrosshairChanged -= Sync;
            DisposeCachedImages();
            _presenter.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>空白点击委托：命中诊断瓦片或细节预览时不接收，保证瓦片点按与预览活动目标优先。</summary>
    private sealed class BlankTapDelegate : UIGestureRecognizerDelegate
    {
        /// <summary>只在空白处接收触摸。</summary>
        /// <param name="gestureRecognizer">本识别器。</param>
        /// <param name="touch">触点。</param>
        /// <returns>不落在瓦片上时为 true。</returns>
        public override bool ShouldReceiveTouch(UIGestureRecognizer gestureRecognizer, UITouch touch)
        {
            for (var view = touch.View; view != null; view = view.Superview)
                if (view is iOSDiagnosticTile or iOSDetailPreview) return false;
            return true;
        }
    }
}
