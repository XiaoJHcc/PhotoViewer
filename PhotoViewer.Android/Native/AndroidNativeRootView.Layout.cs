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
using PhotoViewer.Android.Backdrop;
using PhotoViewer.Android.Core;
using PhotoViewer.Core.Design;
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

internal sealed partial class AndroidNativeRootView : FrameLayout, ICardRatingPopupHost
{
    /// <summary>按形态分发布局：宽形态走共享分区，手机形态走共享槽位；旋转/尺寸变化只重排不重建会话。</summary>
    /// <param name="changed">布局是否变化。</param>
    /// <param name="l">左。</param>
    /// <param name="t">上。</param>
    /// <param name="r">右。</param>
    /// <param name="b">下。</param>
    protected override void OnLayout(bool changed, int l, int t, int r, int b)
    {
        if (_layingOut || Width < 1 || Height < 1) return;
        long statsStart = AndroidFrameStats.Mark();
        _layingOut = true;
        try
        {
            var activity = Context as Activity;
            double density = AndroidUiTheme.Density(Context!);
            double widthDp = Width / density, heightDp = Height / density;
            // 窗口尺寸变化（旋转、分屏、折叠）后旧锚点已失效：三处弹层一并收起，不在新窗口里残留。
            if (Width != _layoutWidth || Height != _layoutHeight)
            {
                _layoutWidth = Width;
                _layoutHeight = Height;
                DismissPhotoMenu();
                _filterBar.DismissDropdown();
                CloseRatingPopup();
            }
            _main.UpdateScreenOrientation(widthDp, heightDp);
            // 旋转/分屏后按真实窗口方向重新派生安全区，不沿用上一方向的底部读数。
            DeriveSafeInsets(widthDp > heightDp);
            var previous = _form;
            if (activity != null)
            {
                // 窗口尺寸没变时复用尺寸类别；只有真实 resize/旋转才重新查询 WindowMetrics。
                double densityNow = AndroidUiTheme.Density(activity);
                if (Width != _formMetricsWidth || Height != _formMetricsHeight
                    || Math.Abs(densityNow - _formMetricsDensity) > .001 || _formMetricsWidth < 0)
                {
                    _formMetrics = AndroidScreenForm.Read(activity);
                    _formMetricsWidth = Width;
                    _formMetricsHeight = Height;
                    _formMetricsDensity = densityNow;
                }
                _form = ScreenFormResolver.Resolve(_formMetrics.HorizontalCompact, _formMetrics.VerticalCompact,
                    widthDp, heightDp, _formMetrics.PhoneDevice,
                    _main.Settings.LayoutMode, LayoutCapabilities.PhoneLayoutSupported);
            }
            else
            {
                _form = ScreenForm.Wide;
            }
            if (_form != previous)
            {
                // 形态切换只重排：收起临时浮层，主图/列表/缩放保持。
                DismissPhotoMenu();
                _filterBar.DismissDropdown();
                CloseRatingPopup();
                _phoneMoreButton.Visibility = ViewStates.Gone;
            }
            // IMAGE-06：导航图长边随主屏形态切换（宽/紧凑两套共享规格），
            // 在本轮布局读取导航尺寸前写入，宿主与缩略图都按新形态落位。
            _photo.Viewport.NavigationLongEdge = NavigationIndicatorGeometry.LongEdgeFor(_form != ScreenForm.Wide);
            // 三层录制容器与玻璃控件层都铺满窗口；场景内容与照片仍按原有根坐标落位。
            var fullRect = new LayoutRect(0, 0, widthDp, heightDp);
            LayoutChild(_screenLayer, fullRect, density);
            LayoutChild(_sceneLayer, fullRect, density);
            LayoutChild(_glassLayer, fullRect, density);
            if (_form == ScreenForm.Wide) LayoutWide(widthDp, heightDp, density);
            else LayoutPhone(widthDp, heightDp, density);

            // 最终几何落定后再核对下拉锚点：窄屏一次 OnLayout 的两次 Arrange 都不会收起菜单。
            _filterBar.CommitLayout();
            LayoutOverlays(density);
            UpdateDetailHighlight();
            UpdateNavigationIndicator();
            // 弹层宿主始终铺满窗口，菜单在其中使用当前安全区。
            _popupLayer.MenuSafeInsets = _insets;
            LayoutChild(_popupLayer, fullRect, density);
            // 玻璃控件层与筛选条的 BringToFront 可能把它们移到弹层之上；弹层仍须是最后一个子视图（绘制与命中最上层）。
            if (ChildCount > 0 && !ReferenceEquals(GetChildAt(ChildCount - 1), _popupLayer))
                _popupLayer.BringToFront();
            // 锚点几何与状态可能在本轮布局中变化；玻璃层与场景层分开绘制，显式重绘一次。
            _glassLayer.Invalidate();
        }
        finally
        {
            _layingOut = false;
            AndroidFrameStats.Span(FrameStatsKind.Layout, statsStart, AndroidFrameStats.Mark());
        }
    }

    /// <summary>宽形态：共享分区 + 大档胶片 + 流式控制栏；手机形态专属槽位全部隐藏。</summary>
    private void LayoutWide(double widthDp, double heightDp, double density)
    {
        // SHELL-11：主图视图在所有形态下铺满窗口，照片落在适应区内；照片层同样显式铺满窗口。
        LayoutChild(_photoLayer, new LayoutRect(0, 0, widthDp, heightDp), density);
        HidePhoneLayers();
        bool row = _main.IsRowLayout;
        bool filmVisible = _main.IsThumbnailViewVisible;
        // FILM-07：横滚行布局与隐藏胶片时不保留窗口上下缘渐糊；列布局的顶边在胶片栏落位后启用。
        if (!filmVisible || row) HideFilmstripEdgeBlur(_filmstripTopEdgeBlur);
        HideFilmstripEdgeBlur(_filmstripBottomEdgeBlur);
        bool controlVisible = _main.IsControlViewVisible;
        bool analysisVisible = _main.IsAnalysisViewVisible;
        _analysisPane.Visibility = analysisVisible ? ViewStates.Visible : ViewStates.Gone;
        var tier = FilmCardTier.Large;
        double bandCross = FilmCardGeometry.BandThickness(tier, false, phone: false);
        var filmSide = FilmSideGeometry.Measure(_insets.Left, bandCross,
            FilmCardGeometry.CrossLead(tier, false, phone: false),
            FilmCardGeometry.CrossTrail(tier, false, phone: false), FilmCardGeometry.Width(tier));
        // FILTER-07：列布局的首控件让出该列位置上的顶部遮挡（此处为系统栏/状态栏）再留一份外边距；
        // 行布局的内容区已从安全区顶边开始，只留一份外边距。
        double leadingInset = (row ? 0 : _insets.Top) + MainScreenLayout.FilterMargin;
        double filterMain = _filterBar.MainLengthForLayout(row, leadingInset);
        double availableMain = row
            ? Math.Max(1, widthDp - _insets.Left - _insets.Right)
            : Math.Max(1, heightDp - _insets.Top - _insets.Bottom);
#if PHOTOVIEWER_DINO
        bool similarityOpen = filmVisible && _main.FileVM.FilterBar.IsSimilarityPanelOpen;
        if (similarityOpen) _similarityPane.SetLayout(row);
        var similarityPanel = _main.FileVM.SimilarityPanel;
        double similarityDock = similarityPanel.HasItems && similarityPanel.ShowActionArea
            ? _similarityPane.DockMeasureWidth()
            : 0;
        double similarityColumn = similarityOpen
            ? (row
                ? SimilarityPanelGeometry.RowWidth(similarityPanel.HasItems,
                    similarityPanel.SimilarItems.Count, availableMain, similarityDock)
                : _similarityPane.CrossSize + SimilarityPanelGeometry.Margin)
            : 0;
#else
        const double similarityColumn = 0;
#endif
        double fileMain = filmVisible
            ? (row
                ? filterMain + FilmCardGeometry.BandThickness(tier, true, phone: false) + MainScreenLayout.Divider
                : filmSide.Width + MainScreenLayout.Divider + similarityColumn)
            : 0;
        _controlBar.SetJoinedToAnalysis(analysisVisible);
        var controlMeasure = controlVisible
            ? _controlBar.MeasureDocument(row, availableMain)
            : (Main: 0.0, Cross: 0.0);
        // ToolbarFlowLayout 的 Main 是文档沿主轴长度、Cross 是交叉轴厚度；分区只要厚度。
        double controlMain = controlVisible
            ? MainScreenLayout.ControlBarMainLength(controlMeasure.Cross)
            : 0;
        double tileSize = AnalysisPanelGeometry.TileSize(availableMain, Math.Max(1, _analysisPane.TileCount));
        double analysisSize = analysisVisible
            ? ToolRegionGeometry.AnalysisWidth(tileSize, controlVisible)
            : 0;
        analysisSize = ToolRegionGeometry.FitAnalysis(analysisSize,
            row ? heightDp - _insets.Top - _insets.Bottom : widthDp, fileMain, controlMain);
        if (analysisVisible && controlVisible && analysisSize == 0)
        {
            _controlBar.SetJoinedToAnalysis(false);
            controlMain = MainScreenLayout.ControlBarMainLength(_controlBar.MeasureDocument(row, availableMain).Cross);
        }
        analysisVisible = analysisSize > 0;
        _analysisHost.SetVisible(analysisVisible);
        _analysisPane.Visibility = analysisVisible ? ViewStates.Visible : ViewStates.Gone;
        _panes = AndroidMainScreenLayout.Compute(row, widthDp, heightDp, _insets, fileMain, controlMain, analysisSize,
            row ? null : filmSide.FilmstripX, row ? null : filmSide.Width - filmSide.FilmstripX);

        ApplyFitInsets(new EdgeInsets(
            Math.Max(0, _panes.Photo.X), Math.Max(0, _panes.Photo.Y),
            Math.Max(0, widthDp - _panes.Photo.MaxX), Math.Max(0, heightDp - _panes.Photo.MaxY)));

        LayoutChild(_fileBar, _panes.FileBar, density);
        _fileBar.Visibility = filmVisible ? ViewStates.Visible : ViewStates.Gone;
        LayoutChild(_fileDivider, _panes.FileDivider, density);
        _fileDivider.Visibility = filmVisible ? ViewStates.Visible : ViewStates.Gone;
        if (analysisVisible)
        {
            LayoutChild(_analysisPane, _panes.Analysis, density);
            _analysisPane.Arrange(row, availableMain, row ? _insets.Left : _insets.Top,
                maxTileSize: analysisSize - ToolRegionGeometry.AnalysisWidth(0, controlVisible), compact: false);
        }
        bool showsToolBackground = analysisVisible || controlVisible;
        LayoutChild(_controlBackground, showsToolBackground ? _panes.ControlBackground : default, density);
        _controlBackground.Visibility = showsToolBackground ? ViewStates.Visible : ViewStates.Gone;
        // SHELL-12：工具区只有一条朝主图的外边界；分析栏存在时它就是分析栏贴主图的一侧。
        var toolDivider = _panes.ControlDivider;
        if (analysisVisible)
            toolDivider = row
                ? new LayoutRect(0, _panes.Analysis.Y, widthDp, MainScreenLayout.Divider)
                : new LayoutRect(_panes.Analysis.X, 0, MainScreenLayout.Divider, heightDp);
        bool dividerVisible = analysisVisible || (controlVisible && Has(toolDivider));
        LayoutChild(_controlDivider, toolDivider, density);
        _controlDivider.Visibility = dividerVisible ? ViewStates.Visible : ViewStates.Gone;

        _filterBar.Visibility = filmVisible ? ViewStates.Visible : ViewStates.Gone;
        _filmstrip.Visibility = filmVisible ? ViewStates.Visible : ViewStates.Gone;
#if PHOTOVIEWER_DINO
        _similarityPane.Visibility = similarityOpen ? ViewStates.Visible : ViewStates.Gone;
#endif
        if (filmVisible)
        {
            var content = _panes.FileContent;
            // FILTER-07：行布局的合体浮叠在主胶片列表右上角，展开相似面板时仍留在主列表一侧。
            double filmWidth = row ? Math.Max(1, content.Width - similarityColumn) : Math.Max(1, content.Width);
            double filterBarWidth = row
                ? filmWidth
                : Math.Max(1, Math.Min(MainScreenLayout.FileBarContentWidth, content.Width));
            _filterBar.Arrange(row, filterBarWidth, leadingInset, row ? null : filmSide.ContentTrailing - content.X);
            // FILTER-07：行布局不设独立筛选行，合体直接叠在主胶片列表右上角，
            // 按钮外区域不消费触摸，手势继续落到下方胶片栏。
            LayoutChild(_filterBar, row
                ? new LayoutRect(content.X, content.Y, filmWidth, MobileFilterLayout.Segment + MobileFilterLayout.Margin * 2)
                : new LayoutRect(content.X, content.Y, Math.Max(1, content.Width), filterMain), density);
            if (!ReferenceEquals(_sceneLayer.GetChildAt(_sceneLayer.ChildCount - 1), _filterBar))
                _filterBar.BringToFront();
            // FILM-07：宽形态胶片条纵贯文件栏内容区；行布局直抵内容顶边，合体浮在列表右上角。
            LayoutChild(_filmstrip,
                new LayoutRect(content.X, content.Y, filmWidth, Math.Max(1, content.Height)), density);
            // FILM-07：列布局的顶边渐糊覆盖胶片栏顶部至首卡停靠线（筛选带），行布局不启用。
            ApplyFilmstripEdgeBlur(_filmstripTopEdgeBlur, !row,
                new LayoutRect(content.X, content.Y, filmWidth, Math.Max(1, Math.Min(filterMain, content.Height))), density);
            bool axisChanged = _filmstrip.IsHorizontal != row;
            _filmstrip.SetAxis(row);
            _filmstrip.SetPhone(false);
            _filmstrip.SetTier(tier);
            _filmstrip.SetEdgePadding(
                row ? 0 : Math.Max(0, filterMain - FilmCardGeometry.MainLead(tier, false, phone: false)),
                row ? MobileFilterLayout.RowTrailingEdgePadding(tier) : 0);
            if (axisChanged) _filmstrip.ScrollToCurrent();
#if PHOTOVIEWER_DINO
            if (similarityOpen)
            {
                var similarityRect = row
                    ? new LayoutRect(content.X + content.Width - similarityColumn, content.Y,
                        Math.Max(1, similarityColumn - SimilarityPanelGeometry.Margin), _similarityPane.CrossSize)
                    : new LayoutRect(content.X + filmSide.Width, content.Y + filterMain,
                        _similarityPane.CrossSize, Math.Max(1, content.Height - filterMain));
                LayoutChild(_similarityPane, similarityRect, density);
            }
#endif
        }

        _controlScrollHost.Visibility = controlVisible ? ViewStates.Visible : ViewStates.Gone;
        if (controlVisible)
        {
            var content = _panes.ControlContent;
            double viewportLength = row ? content.Width : content.Height;
            // 量测与排布共用同一可用主轴；滚动范围取排布后的最终文档尺寸，避免紧凑/展开二次切换。
            var arranged = _controlBar.Arrange(row, Math.Max(1, viewportLength));
            _controlScrollHost.Configure(row, (int)Math.Round(viewportLength * density),
                (int)Math.Round(arranged.Main * density));
            LayoutChild(_controlScrollHost, content, density);
        }
    }

    /// <summary>
    /// 手机形态：槽位全部取 <see cref="PhoneScreenLayout"/>；贴角带按公开 Insets（系统安全区、显示挖孔、
    /// RoundedCorner 半径）在本带实际位置派生，主图适应区取槽位给出的 <see cref="PhoneLayout.PhotoAvoidance"/>。
    /// </summary>
    private void LayoutPhone(double widthDp, double heightDp, double density)
    {
        LayoutChild(_photoLayer, new LayoutRect(0, 0, widthDp, heightDp), density);
        bool portrait = _form == ScreenForm.PhonePortrait;
        double button = DesignTokens.ShellGlassButtonSize;
        double rowInset = DesignTokens.ShellPhoneRowInset;
        var plain = new EdgeInsets(_insets.Left, _insets.Top, _insets.Right, _insets.Bottom);
        _notchOnLeft = ResolveNotchOnLeft(widthDp);
        var tier = FilmCardGeometry.ResolveTier(portrait ? widthDp : heightDp, portrait);
        // 手机形态的卡片交叉轴两侧各留一份行内间距（8），两档同值：带厚 = 卡片交叉轴长度 + 2 × 8。
        double phoneFilmPad = rowInset;
        double filmBand = FilmCardGeometry.BandThickness(tier, portrait, phone: true);
        var enabledExif = _main.ControlVM.EnabledExifItems;
        var (exifWidth, exifHeight) = portrait
            ? ExifBlockGeometry.Size(enabledExif.Count, horizontal: true)
            : ExifBlockGeometry.Size(enabledExif.Count, horizontal: false, bare: true);
        var corners = _windowInsets.Corners;
        // SETTINGS-08 / TOOLBAR-04：手机可选命令组按用户勾选顺序跳过上下张后取前三，尺寸取同栏按钮令牌。
        var commandSegments = BuildPhoneCommandSegments(CommandState());
        PhoneLayoutInput Input(EdgeInsets lead, EdgeInsets control) => new(
            Landscape: !portrait,
            NotchOnLeft: _notchOnLeft,
            Width: widthDp,
            Height: heightDp,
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
            CommandCount: commandSegments.Count,
            CommandButtonSize: DesignTokens.ShellPhoneCommandSize);

        // SHELL-10：系统安全区与屏幕圆角是两种独立避让。先只按安全区排出各贴角元素的实际位置，
        // 再按元素外形（胶囊高度与圆按钮的半圆端）在该位置求圆角避让线，与安全区取较大者交回共享几何。
        var provisional = Input(plain, plain);
        var placed = PhoneScreenLayout.Compute(in provisional);
        double shape = button / 2;
        EdgeInsets lead, control;
        if (portrait)
        {
            double rowTop = Math.Max(0, placed.Filter.Y);
            lead = new EdgeInsets(
                Math.Max(plain.Left, AndroidWindowInsets.CornerInset(corners.TopLeft, rowTop, shape)),
                plain.Top,
                Math.Max(plain.Right, AndroidWindowInsets.CornerInset(corners.TopRight, rowTop, shape)), 0);
            var bottomRow = Has(placed.Commands) ? placed.Commands : placed.Rating;
            double rowBottom = Has(bottomRow)
                ? Math.Max(0, heightDp - bottomRow.MaxY)
                : Math.Max(plain.Bottom - rowInset, rowInset);
            control = new EdgeInsets(
                Math.Max(plain.Left, AndroidWindowInsets.CornerInset(corners.BottomLeft, rowBottom, shape)),
                0,
                Math.Max(plain.Right, AndroidWindowInsets.CornerInset(corners.BottomRight, rowBottom, shape)),
                plain.Bottom);
        }
        else
        {
            // 刘海侧列：按入口合体（上下张与它同一末端锚点、同宽）离刘海侧窗口缘的实际距离求上下缘。
            var group = placed.FilterMoreGroup;
            double leadEdge = Has(group)
                ? Math.Max(0, _notchOnLeft ? group.X : widthDp - group.MaxX)
                : 0;
            lead = new EdgeInsets(plain.Left,
                Math.Max(plain.Top, AndroidWindowInsets.CornerInset(
                    _notchOnLeft ? corners.TopLeft : corners.TopRight, leadEdge, shape)),
                plain.Right,
                Math.Max(plain.Bottom, AndroidWindowInsets.CornerInset(
                    _notchOnLeft ? corners.BottomLeft : corners.BottomRight, leadEdge, shape)));
            // 控制列：下巴侧系统对称内缩不参与落位；控制内容列与按钮同宽，距下巴侧窗口缘恒为一份工具区内边距。
            control = new EdgeInsets(0,
                Math.Max(plain.Top, AndroidWindowInsets.CornerInset(
                    _notchOnLeft ? corners.TopRight : corners.TopLeft, rowInset, shape)),
                0,
                Math.Max(plain.Bottom, AndroidWindowInsets.CornerInset(
                    _notchOnLeft ? corners.BottomRight : corners.BottomLeft, rowInset, shape)));
        }

        double analysisMain = portrait
            ? Math.Max(1, widthDp - plain.Left - plain.Right)
            : Math.Max(1, heightDp - plain.Top - plain.Bottom);
        double tile = AnalysisPanelGeometry.TileSize(analysisMain, Math.Max(1, _analysisPane.TileCount), rowInset);
        double analysisCross = portrait
            ? tile + 2 * rowInset
            : ToolRegionGeometry.AnalysisWidth(tile, _main.IsControlViewVisible, rowInset);
        var input = Input(lead, control) with { AnalysisCross = analysisCross };
        _phoneSlotsInput = input;
        var slots = PhoneScreenLayout.Compute(in input);
        slots = AndroidScreenForm.ApplyStatusBarTopRowShift(slots, input);
        _phoneSlots = slots;
        ApplyFitInsets(slots.PhotoAvoidance);

        // 宽形态专属层全部隐藏。
        _fileBar.Visibility = ViewStates.Gone;
        _fileDivider.Visibility = ViewStates.Gone;
        _controlBackground.Visibility = ViewStates.Gone;
        _controlDivider.Visibility = ViewStates.Gone;
        _controlScrollHost.Visibility = ViewStates.Gone;
#if PHOTOVIEWER_DINO
        _similarityPane.Visibility = ViewStates.Gone;
#endif

        ApplyBar(_phoneTopBar, slots.TopBar, density);
        ApplyBar(_phoneBottomBar, slots.BottomBar, density);
        ApplyBar(_phoneLeadingBar, slots.LeadingBar, density);
        ApplyBar(_phoneTrailingBar, slots.TrailingBar, density);

        bool filmVisible = _main.IsThumbnailViewVisible;
        _filmstrip.Visibility = filmVisible ? ViewStates.Visible : ViewStates.Gone;
        // FILM-07：横屏顶/底渐糊分别覆盖入口合体下缘与上下张上缘以外的窗口边缘；
        // 竖屏为横向胶片条，不启用窗口上下缘渐糊。
        if (filmVisible && !portrait)
        {
            var edgePadding = slots.FilmstripPadding;
            ApplyFilmstripEdgeBlur(_filmstripTopEdgeBlur, true,
                new LayoutRect(slots.Filmstrip.X, 0, slots.Filmstrip.Width, edgePadding.Top), density);
            ApplyFilmstripEdgeBlur(_filmstripBottomEdgeBlur, Has(slots.Navigation),
                new LayoutRect(slots.Filmstrip.X, Math.Max(0, heightDp - edgePadding.Bottom),
                    slots.Filmstrip.Width, edgePadding.Bottom), density);
        }
        else
        {
            HideFilmstripEdgeBlur(_filmstripTopEdgeBlur);
            HideFilmstripEdgeBlur(_filmstripBottomEdgeBlur);
        }
        if (filmVisible)
        {
            LayoutChild(_filmstrip, slots.Filmstrip, density);
            bool axisChanged = _filmstrip.IsHorizontal != portrait;
            _filmstrip.SetAxis(portrait);
            _filmstrip.SetPhone(true);
            _filmstrip.SetTier(tier);
            var padding = slots.FilmstripPadding;
            _filmstrip.SetEdgePadding(
                (portrait ? padding.Left : padding.Top) - FilmCardGeometry.MainLead(tier, portrait, phone: true),
                (portrait ? padding.Right : padding.Bottom) - FilmCardGeometry.MainTrail(tier, portrait, phone: true),
                rowInset);
            if (axisChanged) _filmstrip.ScrollToCurrent();
        }

        bool analysisVisible = _main.IsAnalysisViewVisible;
        _analysisHost.SetVisible(analysisVisible);
        _analysisPane.Visibility = analysisVisible ? ViewStates.Visible : ViewStates.Gone;
        if (analysisVisible)
        {
            LayoutChild(_analysisPane, slots.Analysis, density);
            double crossPadding = !portrait && !_notchOnLeft && _main.IsControlViewVisible
                ? ToolRegionGeometry.Spacing : rowInset;
            _analysisPane.Arrange(portrait, analysisMain, portrait ? plain.Left : plain.Top, crossPadding,
                mainPadding: rowInset, compact: true);
        }

        // 筛选：竖屏圆按钮由筛选控件自绘，更多为独立按钮；横屏 88 合体两段都由筛选控件绘制。
        _filterBar.Visibility = Has(slots.Filter) ? ViewStates.Visible : ViewStates.Gone;
        if (Has(slots.Filter))
        {
            if (portrait)
            {
                _filterBar.ArrangePhone(true, new LayoutRect(0, 0, slots.Filter.Width, slots.Filter.Height), default);
                LayoutChild(_filterBar, slots.Filter, density);
            }
            else
            {
                var group = slots.FilterMoreGroup;
                _filterBar.ArrangePhone(false,
                    new LayoutRect(slots.Filter.X - group.X, slots.Filter.Y - group.Y, slots.Filter.Width, slots.Filter.Height),
                    new LayoutRect(slots.More.X - group.X, slots.More.Y - group.Y, slots.More.Width, slots.More.Height));
                LayoutChild(_filterBar, group, density);
            }
            // 横屏入口合体压在纵向胶片条上（SHELL-09）：列表从合体下方滚过，合体不能落在列表之下。
            if (!ReferenceEquals(_sceneLayer.GetChildAt(_sceneLayer.ChildCount - 1), _filterBar))
                _filterBar.BringToFront();
        }

        ApplyButton(_phoneMoreButton, portrait ? slots.More : default, density);

        _phoneNavigation.Visibility = Has(slots.Navigation) ? ViewStates.Visible : ViewStates.Gone;
        if (Has(slots.Navigation)) LayoutChild(_phoneNavigation, slots.Navigation, density);

        _phoneCommands.SetVertical(!portrait);
        _phoneCommands.SetSegments(commandSegments);
        _phoneCommands.Visibility = Has(slots.Commands) ? ViewStates.Visible : ViewStates.Gone;
        if (Has(slots.Commands)) LayoutChild(_phoneCommands, slots.Commands, density);

        bool ratingShown = Has(slots.Rating) && _main.Settings.ShowRating;
        _phoneRating.Visibility = ratingShown ? ViewStates.Visible : ViewStates.Gone;
        if (ratingShown)
        {
            _phoneRating.SetOrientation(portrait);
            UpdateRatingControls();
            LayoutChild(_phoneRating, slots.Rating, density);
        }

        bool exifShown = Has(slots.Exif) && slots.ExifItems > 0;
        // 独立态只在手机竖屏且没有顶部栏底时复用栏底材质；分析栏开启后落在栏底之内，只叠浅白半透色。
        _phoneExif.UseBarMaterial = portrait && !analysisVisible;
        _phoneExif.Visibility = exifShown ? ViewStates.Visible : ViewStates.Gone;
        if (exifShown)
        {
            _phoneExif.SetContent(enabledExif, portrait, !portrait, slots.ExifItems);
            LayoutChild(_phoneExif, slots.Exif, density);
        }

        // 手机形态没有宽形态分区：把适应区与可见槽位放进同一结构，供浮层与验收读取。
        _panes = new AndroidPaneFrames(default, default, default,
            new LayoutRect(_fitInsets.Left, _fitInsets.Top,
                Math.Max(1, widthDp - _fitInsets.Left - _fitInsets.Right),
                Math.Max(1, heightDp - _fitInsets.Top - _fitInsets.Bottom)),
            slots.Analysis, default, default, default);
    }

    /// <summary>隐藏全部手机形态层（宽形态路径）。</summary>
    private void HidePhoneLayers()
    {
        _phoneTopBar.Visibility = ViewStates.Gone;
        _phoneBottomBar.Visibility = ViewStates.Gone;
        _phoneLeadingBar.Visibility = ViewStates.Gone;
        _phoneTrailingBar.Visibility = ViewStates.Gone;
        _phoneMoreButton.Visibility = ViewStates.Gone;
        _phoneNavigation.Visibility = ViewStates.Gone;
        _phoneCommands.Visibility = ViewStates.Gone;
        _phoneRating.Visibility = ViewStates.Gone;
        _phoneExif.Visibility = ViewStates.Gone;
    }

    /// <summary>收起一层窗口内边缘渐糊（FILM-07）；已隐藏时不重复触发释放。</summary>
    /// <param name="view">渐糊视图。</param>
    private static void HideFilmstripEdgeBlur(AndroidFilmstripEdgeBlur view)
    {
        if (view.Visibility != ViewStates.Gone) view.Visibility = ViewStates.Gone;
    }

    /// <summary>按矩形显示一层窗口内边缘渐糊；低版本或无有效矩形时收起。</summary>
    /// <param name="view">渐糊视图。</param>
    /// <param name="visible">是否启用。</param>
    /// <param name="rect">窗口坐标矩形（dp）。</param>
    /// <param name="density">屏幕密度。</param>
    private static void ApplyFilmstripEdgeBlur(AndroidFilmstripEdgeBlur view, bool visible, LayoutRect rect, double density)
    {
        if (!visible || BackdropCapabilities.Tier < BackdropTier.Blur || !Has(rect))
        {
            HideFilmstripEdgeBlur(view);
            return;
        }

        view.Visibility = ViewStates.Visible;
        LayoutChild(view, rect, density);
        view.Invalidate();
    }

    /// <summary>刘海侧判定：优先用公开显示挖孔矩形；没有挖孔时按左右安全区比较，相等按在左。</summary>
    private bool ResolveNotchOnLeft(double widthDp)
    {
        if (_windowInsets.CutoutCenterX is { } center) return center < widthDp / 2;
        return _insets.Left >= _insets.Right;
    }

    /// <summary>把形态算出的适应区四边内边距交给主图视图。</summary>
    private void ApplyFitInsets(EdgeInsets insets)
    {
        var fit = new EdgeInsets(Math.Max(0, insets.Left), Math.Max(0, insets.Top),
            Math.Max(0, insets.Right), Math.Max(0, insets.Bottom));
        if (Math.Abs(fit.Left - _fitInsets.Left) < .01 && Math.Abs(fit.Top - _fitInsets.Top) < .01
            && Math.Abs(fit.Right - _fitInsets.Right) < .01 && Math.Abs(fit.Bottom - _fitInsets.Bottom) < .01)
            return;
        _fitInsets = fit;
        _photo.SetFitInsets(fit);
    }

    /// <summary>栏背景按槽位矩形落位；空矩形表示该栏不出现。</summary>
    private static void ApplyBar(View view, LayoutRect rect, double density)
    {
        bool visible = Has(rect);
        view.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        if (visible) LayoutChild(view, rect, density);
    }

    /// <summary>手机入口按钮按槽位矩形落位；空矩形隐藏。</summary>
    private void ApplyButton(View view, LayoutRect rect, double density)
    {
        bool visible = Has(rect);
        view.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        if (visible) LayoutChild(view, rect, density);
    }

    private static bool Has(LayoutRect rect) => rect.Width > 0 && rect.Height > 0;

    /// <summary>按 dp 矩形给子视图精确测量并落位。</summary>
    private static void LayoutChild(View view, LayoutRect rect, double density)
    {
        int left = (int)Math.Round(rect.X * density), top = (int)Math.Round(rect.Y * density);
        int width = Math.Max(0, (int)Math.Round(rect.Width * density));
        int height = Math.Max(0, (int)Math.Round(rect.Height * density));
        view.Measure(MeasureSpec.MakeMeasureSpec(width, MeasureSpecMode.Exactly),
            MeasureSpec.MakeMeasureSpec(height, MeasureSpecMode.Exactly));
        view.Layout(left, top, left + width, top + height);
    }

    /// <summary>当前照片变化：先上报有效视口再 SetFile（零尺寸守卫要求）。</summary>
    /// <summary>细节预览有活动目标时在主图上画绿色方框：中心取瓦片中心，大小取对焦框或 1:1 裁剪方块在当前视口下的投影。</summary>
    private void UpdateDetailHighlight()
    {
        if (!_analysisPane.DetailActive || !_main.IsAnalysisViewVisible || _session.Image == null || _session.IsProxy)
        {
            HideDetailFrame();
            return;
        }
        // 小图在适应态已经大于物理 100%，没有可对应的 1:1 放大细节；不显示无意义的绿框。
        var fitViewport = _photo.Viewport;
        if (fitViewport.IsFit && fitViewport.FitScale > 1 / fitViewport.BackingScale + 1e-9)
        {
            HideDetailFrame();
            return;
        }
        var (u, v) = _analysisPane.DetailPoint;
        var viewport = _photo.Viewport;
        double scale = viewport.Scale;
        double boxWidth, boxHeight;
        if (_analysisPane.DetailFrameWidth is { } frameWidth && _analysisPane.DetailFrameHeight is { } frameHeight)
        {
            boxWidth = frameWidth * viewport.ImageWidth * scale;
            boxHeight = frameHeight * viewport.ImageHeight * scale;
        }
        else
        {
            boxWidth = boxHeight = _analysisPane.CropPixels * scale;
        }
        boxWidth = Math.Max(6, boxWidth);
        boxHeight = Math.Max(6, boxHeight);
        double density = AndroidUiTheme.Density(Context!);
        double viewWidth = _photo.Width / density, viewHeight = _photo.Height / density;
        var (centerX, centerY) = _photo.ViewPoint(u, v);
        if (centerX < -boxWidth / 2 || centerY < -boxHeight / 2
            || centerX > viewWidth + boxWidth / 2 || centerY > viewHeight + boxHeight / 2)
        {
            HideDetailFrame();
            return;
        }
        _detailRect = new LayoutRect(centerX - boxWidth / 2, centerY - boxHeight / 2, boxWidth, boxHeight);
        _detailVisible = true;
        _detailHighlight.Visibility = ViewStates.Visible;
        Invalidate();
    }

    private void HideDetailFrame()
    {
        if (!_detailVisible) return;
        _detailVisible = false;
        _detailHighlight.Visibility = ViewStates.Gone;
        Invalidate();
    }

    /// <summary>绿框画在根视图最上层：主图铺满窗口，坐标与主图视图一致。</summary>
    protected override void DispatchDraw(Canvas canvas)
    {
        base.DispatchDraw(canvas);
        if (!_detailVisible) return;
        float density = (float)AndroidUiTheme.Density(Context!);
        var rect = new RectF(
            (float)(_detailRect.X * density),
            (float)(_detailRect.Y * density),
            (float)(_detailRect.MaxX * density),
            (float)(_detailRect.MaxY * density));
        using var paint = AndroidUiTheme.Paint(
            AndroidUiTheme.FromToken(DesignTokens.ColorAnalysisHighlight),
            (float)AndroidUiTheme.Dp(Context!, DesignTokens.AnalysisHighlightThickness));
        paint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
        canvas.DrawRect(rect, paint);
    }

    private void UpdateHint()
    {
        bool hasImage = _session.Image != null;
        bool hasFile = _main.CurrentFile != null;
        // STATE-01 / OPEN-01：首屏空态只在文件源处于 OPEN-01 时显示；失败与延迟加载态照旧显示。
        var (title, detail) = PhotoHintText.Resolve(
            hasFile, _session.Error, _session.IsLoadingVisible, touch: true, showEmpty: _main.FolderVM.IsStartScreen);
        bool show = !hasImage && title.Length > 0;
        _hintLabel.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
        bool hasDetail = show && detail.Length > 0;
        _hintDetail.Visibility = hasDetail ? ViewStates.Visible : ViewStates.Gone;
        if (!show) return;
        _hintLabel.Text = title;
        // 只有首屏空态把副标题拆成三段并在「/」两侧留布局空白；失败/加载提示保持纯文本。
        bool empty = title == PhotoHintText.EmptyProductTitle;
        if (empty)
        {
            int gapPx = AndroidUiTheme.DpPx(this, DesignTokens.ImageHintSeparatorGap);
            _hintDetail.TextFormatted = EmptyDetailFormatted(gapPx);
        }
        else
        {
            _hintDetail.Text = detail;
        }
    }

    /// <summary>触屏空态副标题：分隔字取三级文字色，两侧各留一份布局空白（不在文案中插入空格）。</summary>
    /// <param name="gapPx">分隔字单侧空白（像素）。</param>
    private static SpannableStringBuilder EmptyDetailFormatted(int gapPx)
    {
        var parts = PhotoHintText.EmptyDetailParts(touch: true);
        var builder = new SpannableStringBuilder();
        builder.Append(parts.Prefix);
        AppendHintGap(builder, gapPx);
        int separatorStart = builder.Length();
        builder.Append(parts.Separator);
        builder.SetSpan(new ForegroundColorSpan(AndroidUiTheme.TextTertiary),
            separatorStart, builder.Length(), SpanTypes.ExclusiveExclusive);
        AppendHintGap(builder, gapPx);
        builder.Append(parts.Suffix);
        return builder;
    }

    /// <summary>以固定宽度占位符实现横向留白：字符本身不绘制，宽度由 <see cref="GapSpan"/> 给出。</summary>
    /// <param name="builder">目标文本。</param>
    /// <param name="gapPx">留白宽度（像素）。</param>
    private static void AppendHintGap(SpannableStringBuilder builder, int gapPx)
    {
        int start = builder.Length();
        builder.Append('\u200B');
        builder.SetSpan(new GapSpan(gapPx), start, start + 1, SpanTypes.ExclusiveExclusive);
    }

    /// <summary>
    /// 导航图缩略图取当前展示产物（含增强），只在产物引用或形态尺寸变化时按当前形态长边重出；
    /// 可见框与百分比每帧更新。
    /// </summary>
    private void UpdateNavigationIndicator()
    {
        bool compact = _form != ScreenForm.Wide;
        _photo.Viewport.NavigationLongEdge = NavigationIndicatorGeometry.LongEdgeFor(compact);
        bool show = _session.Image != null && _main.Settings.ShowZoomIndicator && !_photo.IsFit;
        if (_navigationShown != show)
        {
            _navigationShown = show;
            _navigation.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            RequestLayout();
        }
        if (!show) return;
        var (navWidth, navHeight) = _photo.NavigationSize;
        var image = _session.Image;
        if (!ReferenceEquals(_navigationSource, image) || _navigationSize != (navWidth, navHeight))
        {
            _navigationSource = image;
            _navigationSize = (navWidth, navHeight);
            var previous = _navigationBitmap;
            _navigationBitmap = null;
            previous?.Dispose();
            _navigation.Clear();
            int token = ++_navigationToken;
            if (image != null)
            {
                _ = AndroidNavigationDecoder.CreateFromDisplayAsync(image, AndroidUiTheme.Density(Context!),
                        compact, CancellationToken.None)
                    .ContinueWith(task =>
                    {
                        var bitmap = task.IsFaulted || task.IsCanceled ? null : task.Result;
                        UiDispatcher.Post(() =>
                        {
                            if (token != _navigationToken || !ReferenceEquals(_navigationSource, image))
                            {
                                bitmap?.Dispose();
                                return;
                            }
                            _navigationBitmap = bitmap;
                            var (width, height) = _photo.NavigationSize;
                            if (bitmap != null)
                                _navigation.SetState(bitmap, width, height, _photo.NavigationViewport,
                                    $"{_photo.PhysicalScale * 100:0.#}%", compact);
                            RequestLayout();
                        });
                    }, TaskScheduler.Default);
            }
        }
        _navigation.SetState(null, navWidth, navHeight, _photo.NavigationViewport,
            $"{_photo.PhysicalScale * 100:0.#}%", compact);
    }

    /// <summary>摆好空态提示、增强提示、状态提示与导航图；提示都落在主图适应区内。</summary>
    private void LayoutOverlays(double density)
    {
        var pane = FitArea;
        double bottomInset = 0;
        // STATE-01：两行提示左右至少留一份 inset，行盒高度与行间距取令牌，整块在适应区内垂直居中。
        int hintWidthPx = Math.Max(1, (int)Math.Round(
            Math.Max(1, Math.Min(DesignTokens.ImageHintMaxWidth, pane.Width - 2 * DesignTokens.ImageHintInset)) * density));
        int hintMaxHeightPx = Math.Max(1, (int)Math.Round(pane.Height * density));
        _hintLabel.Measure(MeasureSpec.MakeMeasureSpec(hintWidthPx, MeasureSpecMode.AtMost),
            MeasureSpec.MakeMeasureSpec(hintMaxHeightPx, MeasureSpecMode.AtMost));
        double hintWidth = hintWidthPx / density;
        double labelHeight = Math.Max(DesignTokens.ImageHintTitleLineHeight, _hintLabel.MeasuredHeight / density);
        bool hasDetail = _hintDetail.Visibility == ViewStates.Visible;
        double detailHeight = 0;
        if (hasDetail)
        {
            _hintDetail.Measure(MeasureSpec.MakeMeasureSpec(hintWidthPx, MeasureSpecMode.AtMost),
                MeasureSpec.MakeMeasureSpec(hintMaxHeightPx, MeasureSpecMode.AtMost));
            detailHeight = Math.Max(DesignTokens.ImageHintDetailLineHeight, _hintDetail.MeasuredHeight / density);
        }
        double blockHeight = hasDetail ? labelHeight + DesignTokens.ImageHintRowGap + detailHeight : labelHeight;
        double hintLeft = pane.X + (pane.Width - hintWidth) / 2;
        double hintTop = pane.Y + Math.Max(0, (pane.Height - blockHeight) / 2);
        LayoutChild(_hintLabel, new LayoutRect(hintLeft, hintTop, hintWidth, labelHeight), density);
        if (hasDetail)
        {
            LayoutChild(_hintDetail,
                new LayoutRect(hintLeft, hintTop + labelHeight + DesignTokens.ImageHintRowGap, hintWidth, detailHeight),
                density);
        }

        LayoutChild(_enhanceBusy, new LayoutRect(
            pane.X + (pane.Width - DesignTokens.ImageBusyWidth) / 2,
            pane.Y + pane.Height - DesignTokens.ImageBusyHeight - DesignTokens.ImageBusyBottomOffset - bottomInset,
            DesignTokens.ImageBusyWidth, DesignTokens.ImageBusyHeight), density);

        // STATE-03：单行或自动换行，最大宽 min(500, 宽−40)，高按实际文本量出。
        double statusMaxWidth = Math.Max(1, Math.Min(DesignTokens.StatusToastMaxWidth, pane.Width - 40));
        int statusMaxWidthPx = (int)Math.Round(statusMaxWidth * density);
        int paneHeightPx = Math.Max(1, (int)Math.Round(pane.Height * density));
        // STATE-03：药丸可见时提示条整体上移到药丸上方，药丸收起后回到常规底边距。
        double statusBottom = _enhanceBusy.Visibility == ViewStates.Visible
            ? DesignTokens.ImageBusyBottomOffset + DesignTokens.ImageBusyHeight + DesignTokens.StatusToastStackGap
            : DesignTokens.StatusToastBottomMargin;

        // STATE-05：持续状态占最底一层，短提示叠放在它之上；两者都不挡周围手势。
        double folderStatusHeight = 0;
        if (_folderStatus.Visibility == ViewStates.Visible)
        {
            _folderStatus.Measure(
                MeasureSpec.MakeMeasureSpec(statusMaxWidthPx, MeasureSpecMode.AtMost),
                MeasureSpec.MakeMeasureSpec(paneHeightPx, MeasureSpecMode.AtMost));
            double folderStatusWidth = _folderStatus.MeasuredWidth / density;
            folderStatusHeight = _folderStatus.MeasuredHeight / density;
            _folderStatusRect = new LayoutRect(
                pane.X + (pane.Width - folderStatusWidth) / 2,
                pane.Y + pane.Height - folderStatusHeight - statusBottom - bottomInset,
                folderStatusWidth, folderStatusHeight);
            LayoutChild(_folderStatus, _folderStatusRect, density);
            statusBottom += folderStatusHeight + DesignTokens.StatusToastStackGap;
        }
        else
        {
            _folderStatusRect = default;
        }

        _statusLabel.Measure(
            MeasureSpec.MakeMeasureSpec(statusMaxWidthPx, MeasureSpecMode.AtMost),
            MeasureSpec.MakeMeasureSpec(paneHeightPx, MeasureSpecMode.AtMost));
        double statusWidth = _statusLabel.MeasuredWidth / density;
        double statusHeight = _statusLabel.MeasuredHeight / density;
        _statusRect = new LayoutRect(
            pane.X + (pane.Width - statusWidth) / 2,
            pane.Y + pane.Height - statusHeight - statusBottom - bottomInset,
            statusWidth, statusHeight);
        LayoutChild(_statusLabel, _statusRect, density);

        bool show = _main.Settings.ShowZoomIndicator && !_photo.IsFit && _session.Image != null;
        _navigation.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
        if (show)
        {
            bool compact = _form != ScreenForm.Wide;
            var (navWidth, navHeight) = _photo.NavigationSize;
            var (hostWidth, hostHeight) = AndroidNavigationOverlay.HostSizeFor(navWidth, navHeight);
            var rect = new LayoutRect(
                pane.MaxX - hostWidth - DesignTokens.NavMargin,
                pane.MaxY - hostHeight - DesignTokens.NavMargin,
                hostWidth, hostHeight);
            LayoutChild(_navigation, rect, density);
            _navigation.SetState(null, navWidth, navHeight, _photo.NavigationViewport,
                $"{_photo.PhysicalScale * 100:0.#}%", compact);
        }
    }

    /// <summary>主图适应区（dp）：由主图当前尺寸与视口适应区内边距直接算出，早于视口就绪也可用。</summary>
    internal LayoutRect FitArea
    {
        get
        {
            double density = AndroidUiTheme.Density(Context!);
            double width = _photo.Width / density, height = _photo.Height / density;
            var insets = _photo.Viewport.FitInsets;
            return new LayoutRect(insets.Left, insets.Top,
                Math.Max(1, width - insets.Left - insets.Right),
                Math.Max(1, height - insets.Top - insets.Bottom));
        }
    }
    /// <summary>固定宽度的不可见占位：为「/」两侧提供布局留白，不写入空格字符，也不绘制任何内容。</summary>
    private sealed class GapSpan : ReplacementSpan
    {
        private readonly int _width;

        /// <summary>按给定像素宽度创建占位。</summary>
        /// <param name="width">占位宽度（像素）。</param>
        public GapSpan(int width) => _width = width;

        /// <summary>行内占位宽度。</summary>
        public override int GetSize(Paint paint, Java.Lang.ICharSequence? text, int start, int end,
            Paint.FontMetricsInt? fm) => _width;

        /// <summary>占位本身不绘制。</summary>
        public override void Draw(Canvas canvas, Java.Lang.ICharSequence? text, int start, int end, float x, int top,
            int y, int bottom, Paint paint)
        {
        }
    }
}
