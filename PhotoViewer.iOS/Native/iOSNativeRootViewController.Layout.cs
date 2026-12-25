using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Design;
using Microsoft.Extensions.Logging;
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

internal sealed partial class iOSNativeRootViewController : UIViewController
{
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
            // 横屏主屏（含行布局）不为底部 Home 指示条保留安全区；侧边垂直栏的非物理虚拟占位在进入基础安全区前剥离，
            // 真实角部硬件遮挡改由各栏按主轴方向就地避让（SHELL-10）。
            var rawSafe = StripVerticalBarInset(StageSafeInsets());
            _activeOcclusions = ActiveOcclusionRects();
            var layoutSafe = ShellPaneLayout.SafeInsets(RawEdges(rawSafe), width, height);
            var safe = new UIEdgeInsets((nfloat)layoutSafe.Top, (nfloat)layoutSafe.Left, (nfloat)layoutSafe.Bottom, (nfloat)layoutSafe.Right);
            _layoutSafe = safe;
            _main.UpdateScreenOrientation(width, height);
            _form = ScreenFormResolver.Resolve(
                TraitCollection.HorizontalSizeClass == UIUserInterfaceSizeClass.Compact,
                TraitCollection.VerticalSizeClass == UIUserInterfaceSizeClass.Compact,
                width, height,
                !SupportsWideLayout,
                _main.Settings.LayoutMode,
                LayoutCapabilities.PhoneLayoutSupported);
            _photo.NavigationLongEdge = iOSNavigationIndicator.LongEdgeFor(_form != ScreenForm.Wide);
            _photoPane.Frame = bounds;
            _photo.Frame = bounds;
            if (_form == ScreenForm.Wide) LayoutWide(width, height, safe);
            else LayoutPhone(width, height, safe);
            ApplyDetailHighlight();
            LayoutOverlays();
            UpdateCommandStates();
            _ratingPopup?.RevalidateAnchor();
            if (_shakePopup is { IsOpen: true } && !_main.IsThumbnailViewVisible) _shakePopup.Close();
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
    /// 舞台未触及的边（分屏右缘等）不保留该边内边距。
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
        // 列布局仍按入口带真实顶部遮挡 + 外边距起排；角部硬件遮挡沿栏主轴退让（SHELL-10）。
        double filmBandMain = FilmCardGeometry.BandThickness(tier, true);
        var (rowOccLeft, rowOccRight) = row
            ? OcclusionAvoidance.AlongHorizontalBand(0, filmBandMain, width, _activeOcclusions)
            : (0, 0);
        var (colOccTop, colOccBottom) = !row
            ? OcclusionAvoidance.AlongVerticalBand(0, FilmSide.Width, height, _activeOcclusions)
            : (0, 0);
        FilmEntryBandFrame = row
            ? new CGRect(0, 0, width, DesignTokens.ShellGlassButtonSize)
            : new CGRect(FilmSide.ContentTrailing - MobileFilterLayout.GroupWidth, 0, MobileFilterLayout.GroupWidth, height);
        double probeLeadTop = row
            ? 0
            : (double)(HasVerticalBarEdge
                ? ProbeCornerInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical).Top
                : ProbeInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical).Top);
        double leadingInset = row
            ? 0
            : Math.Max(probeLeadTop + MainScreenLayout.FilterMargin, colOccTop);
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
                    similarityPanel.HasItems && similarityPanel.ShowActionArea
                        ? SimilarityPanelGeometry.DockWidth(_similarityPane.DockMeasureContentWidth()) : 0)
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
            var cornerProbe = ProbeCornerInsets(frame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var safeProbe = HasVerticalBarEdge ? cornerProbe : ProbeInsets(frame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var (ctrlOccTop, ctrlOccBottom) = OcclusionAvoidance.AlongVerticalBand(
                width - (double)measure.Width, (double)measure.Width, height, _activeOcclusions);
            double top = Math.Max(Math.Max((double)safeProbe.Top, (double)cornerProbe.Top), ctrlOccTop);
            double bottom = Math.Max(
                width > height ? (double)cornerProbe.Bottom : Math.Max((double)safeProbe.Bottom, (double)cornerProbe.Bottom),
                ctrlOccBottom);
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
        ApplyPhotoFitInsets(OcclusionAvoidance.ApplyPhotoAvoidance(new EdgeInsets(
            Math.Max(0, photo.X),
            Math.Max(0, photo.Y),
            Math.Max(0, width - photo.MaxX),
            Math.Max(0, height - photo.MaxY)), width, height, _activeOcclusions));
        _analysisPane.Frame = ToFrame(_panes.Analysis);
        _analysisPane.Hidden = !analysisVisible;
        if (analysisVisible)
        {
            if (row)
            {
                var (anOccLeft, anOccRight) = OcclusionAvoidance.AlongHorizontalBand(
                    _panes.Analysis.Y, _panes.Analysis.Height, width, _activeOcclusions);
                double start = Math.Max((double)safe.Left, anOccLeft);
                double end = Math.Max((double)safe.Right, anOccRight);
                _analysisPane.Arrange(true, Math.Max(1, width - start - end), start);
            }
            else
            {
                var (anOccTop, anOccBottom) = OcclusionAvoidance.AlongVerticalBand(
                    _panes.Analysis.X, _panes.Analysis.Width, height, _activeOcclusions);
                _analysisPane.Arrange(false, Math.Max(1, height - anOccTop - anOccBottom), anOccTop);
            }
        }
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
                // 行布局：胶片栏贴窗口顶边，筛选/更多合体以共享尺寸与外边距浮叠在主胶片列表右上角，
                // 不占独立行，也不遮挡右侧展开的相似面板；若右上角存在硬件遮挡则顺横栏方向向左缩进。
                var overlay = new CGRect(content.X, 0, filmWidth, filmBandMain);
                if (_filmstrip.Frame != overlay) CloseCardPopup();
                _filmstrip.Frame = overlay;
                _filterBar.Frame = overlay;
                double rowRightOcc = Math.Max(0, rowOccRight - (width - (content.X + filmWidth)));
                double? rowTrailing = rowRightOcc > 0
                    ? Math.Min(filmWidth - MainScreenLayout.FilterMargin, filmWidth - rowRightOcc)
                    : null;
                _filterBar.Arrange(true, filmWidth, 0, rowTrailing);
            }
            else
            {
                // 列布局 header 铺满左栏，合体胶囊从入口带 + 外边距起排并靠内容末端对齐；胶片条纵贯窗口从 header 下方滚过。
                _filterBar.Frame = new CGRect(0, 0, FilmSide.Width, filterMain);
                _filterBar.Arrange(false, FilmSide.Width, leadingInset, FilmSide.ContentTrailing);
                var columnStrip = new CGRect(content.X, 0, contentWidth, height);
                if (_filmstrip.Frame != columnStrip) CloseCardPopup();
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
                if (_similarityPane.Frame != nextSimilarityFrame) CloseCardPopup();
                _similarityPane.Frame = nextSimilarityFrame;
                _similarityPane.LayoutIfNeeded();
            }
#endif
        }
        bool axisChanged = _filmstrip.Horizontal != row;
        _filmstrip.SetAxis(row);
        _filmstrip.SetTier(tier);
        // 行布局在主列表尾端留出合体与角部遮挡的滚动余量，末张卡片可完整滚出右上角按钮；列布局保留首/末卡停靠留白。
        double rowFilmLeftPad = row ? Math.Max(0, rowOccLeft - (double)safe.Left - FilmCardGeometry.MainLead(tier, true)) : 0;
        double rowFilmRightOcc = row ? Math.Max(0, rowOccRight - (double)safe.Right - similarityColumn) : 0;
        _filmstrip.SetEdgePadding(
            row ? rowFilmLeftPad : Math.Max(0, filterMain - FilmCardGeometry.MainLead(tier, false)),
            row ? MobileFilterLayout.RowTrailingEdgePadding(tier) + rowFilmRightOcc
                : Math.Max(0, colOccBottom - FilmCardGeometry.MainTrail(tier, false)));
        _filmstrip.SetVerticalScrollIndicatorInsets(row ? 0 : filmVisible ? filterMain : 0, row ? 0 : filmVisible ? colOccBottom : 0);
        SetFilmstripEdgeEffects(false, !row && filmVisible, false);
        if (filmVisible) _stage.BringSubviewToFront(_filterBar);
        // 方向变化属于显式定位条件（[FILM-04] 登记的原生增强），普通尺寸变化只约束偏移。
        if (axisChanged)
        {
            CloseCardPopup();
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
        // 手机形态的卡片交叉轴两侧各留一份共享行内间距，两档同值。
        double phoneFilmPad = rowInset;
        double filmBand = FilmCardGeometry.BandThickness(tier, portrait, phone: true)
            + (rowInset - DesignTokens.ShellPhoneRowInset) * 2;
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
            // 左右两半分别探测，按钮各自贴自己那一侧的圆角与显示区；若顶行与角部硬件遮挡相交则顺水平主轴缩进。
            double rowTop = PhoneScreenLayout.TopRowY(in provisional);
            var leftProbe = ProbeBand(new CGRect(0, rowTop, width / 2, button),
                UIViewLayoutRegionAdaptivityAxis.Horizontal);
            var rightProbe = ProbeBand(new CGRect(width / 2, rowTop, width / 2, button),
                UIViewLayoutRegionAdaptivityAxis.Horizontal);
            var (leadOccLeft, leadOccRight) = OcclusionAvoidance.AlongHorizontalBand(rowTop, button, width, _activeOcclusions);
            double edgeMargin = DesignTokens.ShellPhoneEdgeMargin;
            lead = new EdgeInsets(
                OcclusionAvoidance.BandInsetForOcclusion(leftProbe.Left, leadOccLeft, edgeMargin),
                plain.Top,
                OcclusionAvoidance.BandInsetForOcclusion(rightProbe.Right, leadOccRight, edgeMargin),
                0);
            // SHELL-08：按底行压入 Home 安全区的产品规则确定探测位置，并与共享槽位几何保持左右对称边界一致。
            double edgeGuard = Math.Min(plain.Left, plain.Right) + edgeMargin;
            double bottomGap = Math.Max(Math.Max(plain.Bottom - rowInset, edgeGuard), rowInset);
            double bottomTop = height - bottomGap - button;
            var controlFrame = new CGRect(0, bottomTop, width, button);
            var controlProbe = ProbeBand(controlFrame, UIViewLayoutRegionAdaptivityAxis.Horizontal);
            var (ctrlOccLeft, ctrlOccRight) = OcclusionAvoidance.AlongHorizontalBand(bottomTop, button, width, _activeOcclusions);
            double ctrlBandLeft = OcclusionAvoidance.BandInsetForOcclusion(controlProbe.Left, ctrlOccLeft, edgeMargin);
            double ctrlBandRight = OcclusionAvoidance.BandInsetForOcclusion(controlProbe.Right, ctrlOccRight, edgeMargin);
            double controlLeft = Math.Max(plain.Left, ctrlBandLeft) + edgeMargin;
            double controlRight = width - Math.Max(plain.Right, ctrlBandRight) - edgeMargin;
            double symmetricGap = Math.Max(
                Math.Max(plain.Bottom - rowInset, Math.Min(controlLeft, width - controlRight)), rowInset);
            double guardedTop = height - symmetricGap - button;
            if (Math.Abs(guardedTop - bottomTop) > 0.5)
            {
                bottomTop = guardedTop;
                controlProbe = ProbeBand(new CGRect(0, bottomTop, width, button),
                    UIViewLayoutRegionAdaptivityAxis.Horizontal);
                (ctrlOccLeft, ctrlOccRight) = OcclusionAvoidance.AlongHorizontalBand(bottomTop, button, width, _activeOcclusions);
                ctrlBandLeft = OcclusionAvoidance.BandInsetForOcclusion(controlProbe.Left, ctrlOccLeft, edgeMargin);
                ctrlBandRight = OcclusionAvoidance.BandInsetForOcclusion(controlProbe.Right, ctrlOccRight, edgeMargin);
            }
            control = new EdgeInsets(ctrlBandLeft, 0, ctrlBandRight, plain.Bottom);
            controlOrigin = "竖屏底行";
        }
        else
        {
            // 入口合体带：取合体的实际横向范围与窗口全高，上下分别读取安全区、独立圆角适应值与角部硬件遮挡。
            double leadingSafe = _notchOnLeft ? plain.Left : plain.Right;
            FilmSide = FilmSideGeometry.Measure(leadingSafe, filmBand, phoneFilmPad, phoneFilmPad, button * 2, rowInset);
            double filmColumnX = _notchOnLeft ? 0 : width - FilmSide.Width;
            FilmEntryBandFrame = new CGRect(_notchOnLeft ? FilmSide.ContentTrailing - button * 2 : width - FilmSide.ContentTrailing,
                0, button * 2, height);
            var leadCorner = ProbeCornerInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var leadSafe = HasVerticalBarEdge ? leadCorner : ProbeInsets(FilmEntryBandFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var (leadBaseTop, leadBaseBottom) = LandscapeBandEdges(leadSafe, leadCorner);
            var (leadOccTop, leadOccBottom) = OcclusionAvoidance.AlongVerticalBand(filmColumnX, FilmSide.Width, height, _activeOcclusions);
            double leadTop = OcclusionAvoidance.BandInsetForOcclusion(leadBaseTop, leadOccTop, rowInset);
            double leadBottom = OcclusionAvoidance.BandInsetForOcclusion(leadBaseBottom, leadOccBottom, rowInset);
            lead = new EdgeInsets(plain.Left, leadTop, plain.Right, leadBottom);
            // 横屏控制栏：下巴侧对称的安全内缩不是实物遮挡，控制栏不避让；在自身的列宽上取上下圆角与硬件遮挡适应值。
            double controlWidth = PhoneScreenLayout.ControlContentWidth(in provisional);
            var controlFrame = new CGRect(
                _notchOnLeft ? width - ToolRegionGeometry.PhonePadding - controlWidth : ToolRegionGeometry.PhonePadding,
                0, controlWidth, height);
            var controlCorner = ProbeCornerInsets(controlFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var controlSafe = HasVerticalBarEdge ? controlCorner : ProbeInsets(controlFrame, UIViewLayoutRegionAdaptivityAxis.Vertical);
            var (controlBaseTop, controlBaseBottom) = LandscapeBandEdges(controlSafe, controlCorner);
            var (ctrlOccTop, ctrlOccBottom) = OcclusionAvoidance.AlongVerticalBand(
                (double)controlFrame.X, (double)controlFrame.Width, height, _activeOcclusions);
            double controlTop = OcclusionAvoidance.BandInsetForOcclusion(controlBaseTop, ctrlOccTop, rowInset);
            double controlBottom = OcclusionAvoidance.BandInsetForOcclusion(controlBaseBottom, ctrlOccBottom, rowInset);
            control = new EdgeInsets(0, controlTop, 0, controlBottom);
            controlOrigin = "下巴侧控制栏列";
        }
        LogPhoneBands(plain, lead, control, controlOrigin);
        // 分析栏瓦片从安全区/角部遮挡后的前导边起排，主轴长度扣掉两端安全区与顺栏遮挡，防止末端瓦片被摄像头或屏缘截切。
        double analysisStart, analysisEnd;
        if (portrait)
        {
            double rowBottom = PhoneScreenLayout.TopRowY(in provisional) + button;
            double roughCross = _analysisPane.CrossSize(Math.Max(1, width - plain.Left - plain.Right));
            var (anOccLeft, anOccRight) = OcclusionAvoidance.AlongHorizontalBand(rowBottom, roughCross, width, _activeOcclusions);
            analysisStart = Math.Max(plain.Left, anOccLeft);
            analysisEnd = Math.Max(plain.Right, anOccRight);
        }
        else
        {
            double roughCross = _analysisPane.CrossSize(Math.Max(1, height - plain.Top - plain.Bottom));
            double controlEdge = _main.IsControlViewVisible
                ? PhoneScreenLayout.ControlStripWidth(in provisional)
                : 0;
            double analysisX = _notchOnLeft ? width - controlEdge - roughCross : controlEdge;
            var (anOccTop, anOccBottom) = OcclusionAvoidance.AlongVerticalBand(analysisX, roughCross, height, _activeOcclusions);
            analysisStart = Math.Max(plain.Top, anOccTop);
            analysisEnd = Math.Max(plain.Bottom, anOccBottom);
        }
        double analysisMain = portrait
            ? Math.Max(1, width - analysisStart - analysisEnd)
            : Math.Max(1, height - analysisStart - analysisEnd);
        bool filmVisible = _main.IsThumbnailViewVisible;
        bool analysisVisible = _main.IsAnalysisViewVisible;
        var input = Input(lead, control) with { AnalysisCross = _analysisPane.CrossSize(analysisMain) };
        _phoneSlotsInput = input;
        var slots = PhoneScreenLayout.Compute(in input);
        _phoneSlots = slots;

        ApplyPhotoFitInsets(OcclusionAvoidance.ApplyPhotoAvoidance(slots.PhotoAvoidance, width, height, _activeOcclusions));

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
        if (_filmstrip.Frame != filmFrame) CloseCardPopup();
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
        // 胶片条贯穿整个主轴，卡片停在栏位内缘：把「停靠线 − 手机形态主轴内边距（`shell.phone.rowInset`）」
        // 交给布局当额外的两端主轴留白。
        var padding = slots.FilmstripPadding;
        _filmstrip.SetEdgePadding(
            (portrait ? padding.Left : padding.Top) - FilmCardGeometry.MainLead(tier, portrait, phone: true),
            (portrait ? padding.Right : padding.Bottom) - FilmCardGeometry.MainTrail(tier, portrait, phone: true), rowInset);
        // 横屏胶片条从筛选/更多与上下张两组控件下方滚过，由系统滚动边缘效果压暗，不手调模糊；
        // 竖向指示器同步退让到首卡停靠线与可见上下张上缘，竖屏与无上下张时底端不额外退让。
        bool hasBottomNav = filmVisible && Has(slots.Navigation);
        _filmstrip.SetVerticalScrollIndicatorInsets(
            portrait ? 0 : filmVisible ? padding.Top : 0,
            portrait ? 0 : hasBottomNav ? padding.Bottom : 0);
        SetFilmstripEdgeEffects(!portrait && filmVisible, false, hasBottomNav);

        _analysisPane.Frame = ToFrame(slots.Analysis);
        _analysisPane.Hidden = !analysisVisible;
        if (analysisVisible) _analysisPane.Arrange(portrait, analysisMain, analysisStart);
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
        // EXIF：竖屏是顶行中间的横排块；横屏是控制栏顶端的无衬底列，只显示放得下的前几项。
        // 竖屏顶栏底仅在分析栏可见时出现：无栏底时复用栏底材质，位于栏底之上时只叠浅白半透层（SHELL-12、TOOLBAR-05）。
        _phoneExif.Horizontal = portrait;
        _phoneExif.Bare = !portrait;
        _phoneExif.UseBarMaterial = portrait && !analysisVisible;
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
        var insets = HasVerticalBarEdge
            ? ProbeCornerInsets(frameInStage, axis)
            : ProbeInsets(frameInStage, axis);
        var stage = _stage.Bounds;
        return new EdgeInsets(
            (double)frameInStage.X + (double)insets.Left,
            (double)frameInStage.Y + (double)insets.Top,
            (double)stage.Width - (double)frameInStage.GetMaxX() + (double)insets.Right,
            (double)stage.Height - (double)frameInStage.GetMaxY() + (double)insets.Bottom);
    }

    /// <summary>
    /// 剥离系统为垂直侧栏预留的非物理虚拟安全区（iOS 27.1+，如折叠屏外屏默认侧栏）；
    /// 真实硬件遮挡由 <see cref="ActiveOcclusionRects"/> 沿每条栏的主轴方向精确避让（SHELL-10）。
    /// </summary>
    private UIEdgeInsets StripVerticalBarInset(UIEdgeInsets safe)
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(27, 1) || View == null) return safe;
        var edge = TraitCollection.VerticalBarEdge;
        if (edge == UIVerticalBarEdge.Unspecified) return safe;
        bool rtl = View.EffectiveUserInterfaceLayoutDirection == UIUserInterfaceLayoutDirection.RightToLeft;
        bool stripRight = (edge == UIVerticalBarEdge.Trailing && !rtl) || (edge == UIVerticalBarEdge.Leading && rtl);
        return stripRight
            ? new UIEdgeInsets(safe.Top, safe.Left, safe.Bottom, 0)
            : new UIEdgeInsets(safe.Top, 0, safe.Bottom, safe.Right);
    }

    /// <summary>读取当前视图树中活跃的硬件遮挡区域（舞台坐标系），iOS 27.1 以下为空。</summary>
    private LayoutRect[] ActiveOcclusionRects()
    {
        if (!OperatingSystem.IsIOSVersionAtLeast(27, 1) || View == null) return [];
        var regions = View.GetReservedRegions(UIViewReservedRegionKind.CreateOcclusion());
        if (regions.Length == 0) return [];
        var list = new List<LayoutRect>(regions.Length);
        foreach (var region in regions)
        {
            if (!region.Active) continue;
            var rect = View.ConvertRectToView(region.Frame, _stage);
            if (rect.Width > 0 && rect.Height > 0)
                list.Add(new LayoutRect((double)rect.X, (double)rect.Y, (double)rect.Width, (double)rect.Height));
        }
        return [.. list];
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
        Logger.LogDebug("[Native] 手机形态安全区 {Summary}", summary);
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
    /// <summary>共享布局矩形 → UIKit frame。</summary>
    /// <param name="rect">共享布局矩形。</param>
    /// <returns>UIKit frame。</returns>
    private static CGRect ToFrame(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
}
