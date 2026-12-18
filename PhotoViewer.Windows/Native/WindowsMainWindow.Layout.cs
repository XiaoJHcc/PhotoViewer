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

internal sealed partial class WindowsMainWindow
{
    /// <summary>列布局文件栏右缘（含相似面板扩宽与分隔线），供文件栏亚克力区段与验收读取。</summary>
    internal double FileBarRight
        => _isRowLayout || !_main.IsThumbnailViewVisible ? 0 : _fileBackdrop.Width;

    /// <summary>
    /// 构建文件栏:筛选条 + 胶片条;AI 版另有相似聚类面板。子控件按 <see cref="LayoutShell"/> 算出的矩形绝对落位:
    /// 行布局筛选条横跨整行、相似面板从胶片栏右端切出;列布局筛选条与胶片栏占文件栏内容列,相似面板接在主列右侧。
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

    /// <summary>栏位分隔线(SHELL-01/SHELL-12):<c>color.divider</c> 分隔线,不参与命中。</summary>
    /// <returns>分隔线元素。</returns>
    private static Border CreateDivider() => new()
    {
        Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorDivider)),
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

    /// <summary>窗口尺寸变化:同步方向判定后按新尺寸重排外壳(含相似面板宽度、标题栏跨度与拖动区)。</summary>
    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _ratingSources.Close();
        ResetTitleBarMaterialFailure();
        _main.UpdateScreenOrientation(e.NewSize.Width, e.NewSize.Height);
        LayoutShell();
    }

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
    /// 行布局窄宽度常驻标题栏(SHELL-02)按安全区顶边让出标题栏高度,文件栏整体下移、主图适应区随之让位。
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

            var safe = new EdgeInsets(0, persistent ? DesignTokens.ShellTitlebarHeight : 0, 0, 0);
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

            // 文件栏:筛选条在内容区顶端,胶片带接在其下;列布局相似面板接在文件栏内容列右侧,行布局从胶片带右端切出。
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
            unavailable ? DesignTokens.StatusToastStackGap : 0);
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
                ? (DesignTokens.ImageBusyBottomOffset + DesignTokens.ImageBusyHeight + DesignTokens.StatusToastStackGap)
                : DesignTokens.StatusToastBottomMargin);

    /// <summary>在主图区底部显示一条短提示,数秒后自动消失。</summary>
    /// <param name="message">提示内容</param>
    private void ShowStatus(string message)
    {
        _statusText.Text = message;
        UpdateStatusToastWidth();
        _statusToast.Visibility = Visibility.Visible;

        _statusTimer ??= DispatcherQueue.CreateTimer();
        _statusTimer.Stop();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(DesignTokens.MotionStatusToastDuration);
        _statusTimer.IsRepeating = false;
        _statusTimer.Tick -= OnStatusTimerTick;
        _statusTimer.Tick += OnStatusTimerTick;
        _statusTimer.Start();
    }

    /// <summary>STATE-03：提示条宽取状态提示最大宽与适应区宽的较小值,不超出观片区；持续状态同一上限。</summary>
    private void UpdateStatusToastWidth()
    {
        double available = _fitArea.Width;
        double maxWidth = available > 0
            ? Math.Min(DesignTokens.StatusToastMaxWidth, available)
            : DesignTokens.StatusToastMaxWidth;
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
            _hintTitle.LineHeight = DesignTokens.ImageHintTitleLineHeight;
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
        FontSize = DesignTokens.ImageHintDetailFontSize,
        LineHeight = DesignTokens.ImageHintDetailLineHeight,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Foreground = new SolidColorBrush(color),
    };
}
