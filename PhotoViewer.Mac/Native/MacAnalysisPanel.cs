using System.ComponentModel;
using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 原生分析栏：常驻侧栏，按共享 <see cref="AnalysisPresenter"/> 的瓦片顺序渲染
/// 细节预览（中心 / 对焦点）、直方图与版本对应的 DINO/CV 诊断图。
/// 几何（ANALYSIS-01）：正方形瓦片边长、间距、内边距与交叉轴尺寸全部由共享 <see cref="AnalysisPanelGeometry"/> 给出；
/// 行布局排在主图下方、列布局排在主图右侧。
/// 栏目背景与朝主图一侧的分隔线由主窗口的共同工具区材质宿主承担；空白处点击清空准星。
/// </summary>
internal sealed class MacAnalysisPanel : NSView
{
    /// <summary>瓦片几何（内边距、间距、边长与交叉轴）由共享 <see cref="AnalysisPanelGeometry"/> 提供。</summary>
    private readonly MainViewModel _main;
    private readonly PhotoLoadSession _session;
    private readonly MacAnalysisHost _host;
    private readonly AnalysisPresenter _presenter;
    private readonly Dictionary<AnalysisTile, NSView> _views = [];
    private readonly List<AnalysisTile> _order = [];
    private readonly Dictionary<AnalysisTile, DecodedImage?> _imageKeys = [];
    private readonly Dictionary<AnalysisTile, NSImage?> _images = [];
    private readonly Dictionary<AnalysisTile, DecodedImage?> _backgroundImageKeys = [];
    private readonly Dictionary<AnalysisTile, NSImage?> _backgroundImages = [];
    private readonly Dictionary<AnalysisTile, (DecodedImage? Source, double U, double V, int Pixels)> _cropKeys = [];
    private bool _disposed;
    private double _tileSize;
    private MacDetailPreview? _pressedPreview;

    /// <summary>细节预览高亮变化：是否高亮、归一化中心、对焦框归一化宽高（无对焦框为 null）。</summary>
    public Action<bool, double, double, double?, double?>? DetailHighlight { get; set; }

    /// <summary>细节预览双击：请求主图定位到该归一化点并放大。</summary>
    public Action<double, double>? DetailFocusRequested { get; set; }

    /// <summary>顶边为原点的布局坐标。</summary>
    public override bool IsFlipped => true;

    /// <summary>当前瓦片数（决定边长分配的 n）。</summary>
    public int TileCount => _order.Count;

    /// <summary>细节预览的裁剪窗口边长（源像素）：瓦片逻辑边长 × 窗口物理倍率，使细节预览为物理 1:1（ANALYSIS-06）。</summary>
    public int CropPixels => Math.Max(1, (int)Math.Round(_tileSize * BackingScale));

    /// <summary>当前窗口的物理倍率；未挂窗口时按 1 处理，挂上后由 <c>ViewDidMoveToWindow</c> 重算裁剪。</summary>
    private double BackingScale => (double)(Window?.BackingScaleFactor ?? 1);

    /// <summary>共享分析状态机，供验收读取瓦片数据与准星。</summary>
    internal AnalysisPresenter Presenter => _presenter;

    /// <summary>按 presenter 顺序排列的原生瓦片视图，供几何验收读取。</summary>
    internal IReadOnlyList<NSView> TileViews => _order.Select(tile => _views[tile]).ToArray();

    /// <summary>构造：建立宿主、presenter 与全部状态订阅。</summary>
    /// <param name="main">共享主 VM。</param>
    /// <param name="session">原生展示加载会话。</param>
    public MacAnalysisPanel(MainViewModel main, PhotoLoadSession session)
    {
        _main = main;
        _session = session;
        WantsLayer = true;
        Layer!.BackgroundColor = NSColor.Clear.CGColor;

        _host = new MacAnalysisHost(main, session);
        _presenter = new AnalysisPresenter(_host);
        _presenter.TilesChanged += Sync;
        _presenter.CrosshairChanged += Sync;

        _main.PropertyChanged += OnMainChanged;
        _main.Settings.PropertyChanged += OnSettingsChanged;
        _session.Changed += OnSessionChanged;
        Sync();
    }

    /// <summary>交叉轴尺寸取共同工具区几何：朝主图一侧留工具区内边距，与控制栏相邻时接缝留在分析侧。</summary>
    /// <param name="availableMain">主轴可用长度。</param>
    /// <param name="joinedToControls">是否与控制栏相邻。</param>
    /// <returns>需为面板分配的交叉轴长度。</returns>
    public double CrossSize(double availableMain, bool joinedToControls)
    {
        double tile = AnalysisPanelGeometry.TileSize(availableMain, _order.Count);
        return ToolRegionGeometry.AnalysisWidth(tile, joinedToControls);
    }

    /// <summary>按交叉轴可用长度摆放瓦片；背景与唯一外边界由主窗口工具区宿主承担。</summary>
    /// <param name="horizontal">行布局（瓦片横排）为 true。</param>
    /// <param name="availableMain">主轴可用长度。</param>
    /// <param name="joinedToControls">是否与控制栏相邻（相邻时接缝只在分析内容末端）。</param>
    public void Arrange(bool horizontal, double availableMain, bool joinedToControls = false)
    {
        double availableCross = horizontal ? (double)Bounds.Height : (double)Bounds.Width;
        double insets = ToolRegionGeometry.AnalysisWidth(0, joinedToControls);
        double tile = Math.Clamp(availableCross - insets, 0, AnalysisPanelGeometry.TileSize(availableMain, _order.Count));
        _tileSize = tile;
        double cross = ToolRegionGeometry.Padding;
        // 瓦片从主轴内边距处起排（左上对齐），剩余不足一枚的零头留在末端。
        for (int i = 0; i < _order.Count; i++)
        {
            double offset = AnalysisPanelGeometry.TileOffset(i, tile);
            _views[_order[i]].Frame = horizontal
                ? new CGRect(offset, cross, tile, tile)
                : new CGRect(cross, offset, tile, tile);
        }
        foreach (var detail in _order)
            if (detail.Kind == AnalysisTileKind.Detail) UpdateDetailCrop(detail);
    }

    internal void ClearDetailHighlight()
    {
        _pressedPreview = null;
        foreach (var preview in _views.Values.OfType<MacDetailPreview>()) preview.ClearHighlight();
    }

    /// <summary>语言切换后刷新共享分析瓦片角标与占位，并立即同步原生视图。</summary>
    internal void RefreshLocalization()
    {
        if (_disposed) return;
        _presenter.RefreshLocalization();
        Sync();
    }

    /// <summary>切换当前按压的细节预览瓦片：旧瓦片熄灭，新瓦片点亮；null 表示拖到空白并清除。</summary>
    private void SetPressedPreview(MacDetailPreview? preview)
    {
        if (_pressedPreview != null && !ReferenceEquals(_pressedPreview, preview))
            _pressedPreview.SetExternalPressed(false);
        _pressedPreview = preview;
        preview?.SetExternalPressed(true);
    }

    /// <summary>按分析栏坐标命中目标细节预览瓦片；未命中任何瓦片时清除按压高亮。</summary>
    private void UpdatePressedPreviewAt(CGPoint panelPoint)
    {
        MacDetailPreview? hit = null;
        foreach (var preview in _views.Values.OfType<MacDetailPreview>())
        {
            if (!preview.Frame.Contains(panelPoint)) continue;
            hit = preview;
            break;
        }
        SetPressedPreview(hit);
    }

    /// <summary>空白处点击：清空诊断瓦片准星。</summary>
    public override void MouseDown(NSEvent theEvent) => _presenter.ClearCrosshair();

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
                var preview = (MacDetailPreview)_views[tile];
                preview.CornerLabel = tile.ShortLabel;
                preview.SetCenter(tile.CenterU, tile.CenterV, tile.FocusFrameWidth, tile.FocusFrameHeight);
                UpdateDetailCrop(tile);
                continue;
            }

            bool histogram = tile.Kind == AnalysisTileKind.Histogram;
            var view = (MacDiagnosticTile)_views[tile];
            view.AspectRatio = histogram ? 1.0 : _presenter.AspectRatio;
            view.CornerLabel = tile.ShortLabel;
            view.Label = tile.Caption;
            view.PlaceholderText = tile.Placeholder;
            view.Source = ImageFor(tile);
            view.BackgroundSource = BackgroundImageFor(tile);
            view.SetCrosshair(histogram ? null : _presenter.CrosshairU, histogram ? null : _presenter.CrosshairV);
            if (ReferenceEquals(tile, _presenter.ShakeTile) && view.Overlay is MacShakeFieldView shake)
                shake.ShakeField = tile.ShakeField;
        }
    }

    /// <summary>瓦片集合顺序或数量变化（对焦点出现/消失）时重建原生视图。</summary>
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
            NSView view;
            if (tile.Kind == AnalysisTileKind.Detail)
            {
                var preview = new MacDetailPreview();
                preview.HighlightChanged = (on, u, v, frameWidth, frameHeight) =>
                {
                    if (on)
                    {
                        foreach (var other in _views.Values.OfType<MacDetailPreview>())
                            if (!ReferenceEquals(other, preview)) other.ClearHighlight();
                    }
                    DetailHighlight?.Invoke(on, u, v, frameWidth, frameHeight);
                };
                preview.FocusRequested = (u, v) => DetailFocusRequested?.Invoke(u, v);
                preview.PressBegan = pressed => SetPressedPreview(pressed);
                preview.PressDragged = evt => UpdatePressedPreviewAt(ConvertPointFromView(evt.LocationInWindow, null));
                preview.PressEnded = () => SetPressedPreview(null);
                view = preview;
            }
            else
            {
                var diagnostic = new MacDiagnosticTile();
                if (tile.Kind == AnalysisTileKind.Diagnostic)
                {
                    diagnostic.TileClicked = (u, v) => _presenter.OnTileClicked(u, v);
                    // ANALYSIS-08：瓦片内 letterbox/角标点击等同面板空白，只清准星并保留 cosine 参考点。
                    diagnostic.BlankClicked = _presenter.ClearCrosshair;
                }
                if (ReferenceEquals(tile, _presenter.ShakeTile))
                    diagnostic.Overlay = new MacShakeFieldView();
                view = diagnostic;
            }
            AddSubview(view);
            _views[tile] = view;
            _order.Add(tile);
        }
        Arrange(_main.IsRowLayout, _main.IsRowLayout ? (double)Bounds.Width : (double)Bounds.Height, _main.IsControlViewVisible);
    }

    /// <summary>按瓦片位图引用取（并按需创建）原生位图；同一 <see cref="DecodedImage"/> 实例只编码一次，替换时释放旧图。</summary>
    /// <param name="tile">目标瓦片。</param>
    /// <returns>由本面板缓存持有的位图。</returns>
    private NSImage? ImageFor(AnalysisTile tile)
        => CachedImageFor(tile, tile.Source, _imageKeys, _images);

    /// <summary>按瓦片背景位图引用取（并按需创建）压暗底图，替换时释放旧图。</summary>
    /// <param name="tile">目标瓦片。</param>
    /// <returns>由本面板缓存持有的背景位图。</returns>
    private NSImage? BackgroundImageFor(AnalysisTile tile)
        => CachedImageFor(tile, tile.Background, _backgroundImageKeys, _backgroundImages);

    private static NSImage? CachedImageFor(AnalysisTile tile, DecodedImage? key,
        Dictionary<AnalysisTile, DecodedImage?> keys, Dictionary<AnalysisTile, NSImage?> images)
    {
        if (keys.TryGetValue(tile, out var cached) && ReferenceEquals(cached, key))
            return images[tile];
        if (images.TryGetValue(tile, out var previous))
            previous?.Dispose();
        var image = key == null ? null : MacSymbols.CreateThumbnail(key);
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

    /// <summary>细节预览的裁剪内容：从展示会话的全分辨率图按显示朝向裁物理 1:1 方块；代理期与当前文件未上屏时留空。</summary>
    private void UpdateDetailCrop(AnalysisTile tile)
    {
        var preview = (MacDetailPreview)_views[tile];
        var source = !_session.IsDisplaying(_main.CurrentFile?.File) || _session.IsProxy || _session.IsSubstitute
            ? null
            : _session.Image;
        int pixels = CropPixels;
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
        try { preview.SetContent(MacSymbols.CreateThumbnail(crop)); }
        finally { crop.Dispose(); }
    }

    /// <summary>主 VM 状态变化：可见性 / 布局 / 当前图都会重新路由。</summary>
    private void OnMainChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainViewModel.CurrentFile) or nameof(MainViewModel.IsRowLayout)
            or nameof(MainViewModel.IsAnalysisViewVisible))
            _host.Raise();
    }

    /// <summary>挂到窗口后按真实物理倍率重裁细节预览（瓦片边长在窗口挂载前只能按 1× 估计）。</summary>
    public override void ViewDidMoveToWindow()
    {
        base.ViewDidMoveToWindow();
        RefreshDetailCrops();
    }

    /// <summary>跨屏改变窗口物理倍率后由主窗口调用，按新倍率重裁细节预览（ANALYSIS-06，物理 1:1）。</summary>
    internal void RefreshDetailCrops()
    {
        if (_disposed) return;
        foreach (var tile in _order)
            if (tile.Kind == AnalysisTileKind.Detail) UpdateDetailCrop(tile);
    }

    /// <summary>「即时计算DINO/CV」开关变化后重新路由。</summary>
    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SettingsViewModel.AnalysisImmediateCompute)
            or nameof(SettingsViewModel.AnalysisImmediateCvCompute)) _host.Raise();
    }

    /// <summary>展示图（代理 ↔ Full、增强切换）变化后刷新细节裁剪并重新路由。</summary>
    private void OnSessionChanged()
    {
        if (_disposed) return;
        RefreshDetailCrops();
        _host.Raise();
    }

    /// <summary>注销订阅并释放 presenter 持有的位图。</summary>
    /// <param name="disposing">是否由显式释放触发。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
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
}
