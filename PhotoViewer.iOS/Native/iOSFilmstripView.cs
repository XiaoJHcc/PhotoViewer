using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Main;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 单轴胶片栏布局（UICollectionViewLayout）：几何全部取自共享 <see cref="FilmCardGeometry"/>——
/// 按档位取卡片底板尺寸、显式卡片间距、主轴与交叉轴内边距、横向首项居中、文档主轴长度与可见项范围；
/// 索引顺序就是屏幕顺序。宿主只决定主轴方向、档位、视口与两端的主轴内容留白，本类不重复任何尺寸常量。
/// <para>主轴内容留白（<see cref="MainLead"/>/<see cref="MainTrail"/>）把共享几何整体内缩到「内视口」上：
/// 文档主轴长度 = 共享文档长度（按视口减去两端留白算）+ 两端留白，每张卡片再沿主轴后移前导留白，
/// 因此短列表仍不滚动、横向短列表在内视口里居中。默认 0 时与不带留白逐位一致。</para>
/// </summary>
internal sealed class iOSFilmstripLayout : UICollectionViewLayout
{
    /// <summary>行布局为横向单行，列布局为纵向单列。</summary>
    internal bool Horizontal { get; set; } = true;

    /// <summary>卡片档位：大档（含文件名、拍摄时间与六格星级）或小档（含星级角标与抖动点）。</summary>
    internal FilmCardTier Tier { get; set; } = FilmCardTier.Large;

    /// <summary>主轴前导内容留白：卡片停靠线到视口前导边的距离（宽形态与相似面板保持 0）。</summary>
    internal double MainLead { get; set; }

    /// <summary>主轴末端内容留白。</summary>
    internal double MainTrail { get; set; }
    internal double? CrossInset { get; set; }

    /// <summary>
    /// 项目数来源（宿主显示快照）。必须由宿主提供：UICollectionView 在 reloadData 之后、
    /// 下一次布局之前会返回过期的条目数（实测为 0），用它算文档长度会把文档压成视口大小，
    /// 随后的偏移约束就把刚发起的显式定位清零。宿主给出的是与数据源同一份显示快照，
    /// 不是随时会被筛选替换的 live 列表。
    /// </summary>
    internal Func<int>? CountProvider { get; set; }

    /// <summary>当前项目数（数据源与布局同源，保证一致）。</summary>
    internal int Count => CountProvider?.Invoke() ?? (int)(CollectionView?.NumberOfItemsInSection(0) ?? 0);
    /// <summary>滚动视口尺寸（iOS 上集合视图本身就是滚动视图）。</summary>
    private CGSize Viewport => CollectionView?.Bounds.Size ?? CGSize.Empty;

    /// <summary>主轴内视口长度：视口减去两端内容留白，共享几何的居中与文档延伸都按这段长度计算。</summary>
    private double InnerMain => Math.Max(1, (Horizontal ? (double)Viewport.Width : (double)Viewport.Height) - MainLead - MainTrail);

    /// <summary>共享几何使用的文档宽（横向为内视口上的文档主轴长度，纵向只用于跨轴居中）。</summary>
    private double SharedContentWidth
        => Horizontal ? (double)CollectionViewContentSize.Width - MainLead - MainTrail : (double)Viewport.Width;

    /// <summary>
    /// 文档尺寸：主轴按项目数延伸（共享文档长度 + 两端留白），空列表与短列表至少覆盖视口，避免多余空白与无法滚动。
    /// </summary>
    public override CGSize CollectionViewContentSize
    {
        get
        {
            var viewport = Viewport;
            var inner = FilmCardGeometry.ContentSize(
                Tier,
                Horizontal,
                Horizontal ? InnerMain : (double)viewport.Width,
                Horizontal ? (double)viewport.Height : InnerMain,
                Count,
                phone: CrossInset.HasValue);
            return Horizontal
                ? new CGSize((double)inner.Width + MainLead + MainTrail, inner.Height)
                : new CGSize(inner.Width, (double)inner.Height + MainLead + MainTrail);
        }
    }

    /// <summary>无流式换行计算；几何完全由共享函数给出。</summary>
    public override void PrepareLayout() { }

    /// <summary>
    /// 单个卡片的固定几何，索引顺序即屏幕顺序：共享矩形按内视口算出后再沿主轴后移前导留白。
    /// UIKit 只在数据源合法范围内查询；越界（数据源刚替换、旧索引尚未失效的防御路径）返回零尺寸属性，
    /// 既不给 UIKit 空引用，也不让越界索引落进任何卡片位置。
    /// </summary>
    /// <param name="indexPath">项目索引路径。</param>
    /// <returns>布局属性。</returns>
    public override UICollectionViewLayoutAttributes LayoutAttributesForItem(NSIndexPath indexPath)
    {
        var attributes = UICollectionViewLayoutAttributes.CreateForCell(indexPath);
        if (indexPath.Section != 0 || indexPath.Item < 0 || indexPath.Item >= Count) return attributes;
        attributes.Frame = ItemFrame((int)indexPath.Item);
        return attributes;
    }

    /// <summary>卡片在文档坐标中的矩形（已含主轴前导留白）。</summary>
    /// <param name="index">项目索引。</param>
    /// <returns>卡片矩形。</returns>
    private CGRect ItemFrame(int index)
    {
        var card = FilmCardGeometry.ItemFrame(Tier, Horizontal, index, Count, SharedContentWidth, phone: CrossInset.HasValue);
        return Horizontal
            ? new CGRect(card.X + MainLead, CrossInset ?? card.Y, card.Width, card.Height)
            : new CGRect(card.X, card.Y + MainLead, card.Width, card.Height);
    }

    /// <summary>只创建与可见矩形相交的属性，保留 UICollectionView 的原生复用；查询矩形先扣掉前导留白再交给共享范围计算。</summary>
    /// <param name="rect">可见矩形（文档坐标）</param>
    /// <returns>相交项目的布局属性。</returns>
    public override UICollectionViewLayoutAttributes[] LayoutAttributesForElementsInRect(CGRect rect)
    {
        if (Count <= 0) return [];
        var range = FilmstripGeometry.VisibleRange(Count, FilmCardGeometry.ItemStart(Tier, Horizontal, SharedContentWidth, Count, phone: CrossInset.HasValue),
            FilmCardGeometry.Step(Tier, Horizontal),
            (Horizontal ? (double)rect.X : (double)rect.Y) - MainLead,
            Horizontal ? (double)rect.Width : (double)rect.Height);
        if (range.Last < range.First) return [];
        var attributes = new List<UICollectionViewLayoutAttributes>(range.Last - range.First + 1);
        for (int index = range.First; index <= range.Last; index++)
        {
            // NSIndexPath 由 Foundation/UIKit 规范化：同一 item/section 回同一个共享包装，不得 Dispose。
            attributes.Add(LayoutAttributesForItem(NSIndexPath.FromItemSection(index, 0)));
        }
        return attributes.ToArray();
    }

    /// <summary>视口尺寸变化时重算跨轴居中；纯滚动不重复布局。</summary>
    /// <param name="newBounds">新的边界。</param>
    /// <returns>是否需要重新布局。</returns>
    public override bool ShouldInvalidateLayoutForBoundsChange(CGRect newBounds)
        => CollectionView != null && newBounds.Size != CollectionView.Bounds.Size;
}

/// <summary>
/// 胶片栏（[FILM-01–05]）：UICollectionView + 共享几何布局、可中断的 350ms 三次缓出定位（CADisplayLink 驱动）、
/// 可见范围上报共享缩略图调度器。点选只改当前照片不居中；上一张/下一张、打开文件、方向变化与重新显示走显式定位。
/// <para>数据源、布局条数、文档尺寸、可见范围与定位索引都只读宿主在 <see cref="ReloadData"/> 时原子替换的
/// <b>显示快照</b>：共享筛选列表先替换、UIKit 重载是异步的，旧索引与 live 列表不能在同一次布局里混用，
/// 否则 UIKit 按旧索引取卡片会读到已缩短的 live 列表而越界。</para>
/// </summary>
internal sealed class iOSFilmstripView : UIView
{
    /// <summary>胶片栏诊断日志通道。</summary>
    private static readonly ILogger Logger = AppLog.For<iOSFilmstripView>();

    private readonly MainViewModel _main;
    private readonly iOSFilmstripLayout _layout = new();
    private readonly UICollectionView _collection;
    private readonly Source _source;
    /// <summary>
    /// 当前显示快照：只在 <see cref="ReloadData"/> 里整份替换，UIKit 重载后数据源/布局/可见范围/定位同读这一份。
    /// 引用不可变，滚动与布局期间不会看到半更新的列表。
    /// </summary>
    private ImageFile[] _displaySnapshot = [];
    /// <summary>上一次上报的首尾可见索引；未变化时跳过上报，避免反复重置滚动预载防抖计时器。</summary>
    private int _lastReportedFirst = -1;
    private int _lastReportedLast = -1;
    /// <summary>显示链接回调目标必须由本类强引用：CADisplayLink 不 retain 自己的 target，被回收后动画静默停止。</summary>
    private readonly DisplayLinkTarget _animationTarget;
    private CADisplayLink? _animation;
    private double _animationStartedAt;
    private CGPoint _animationFrom;
    private CGPoint _animationTo;
    private int _scrollRequestVersion;
    private bool _axisInitialized;
    private bool _centerPending;
    private double _indicatorTop;
    private double _indicatorBottom;

    /// <summary>竖向滚动指示器至少保留的轨道长度（FILM-07）。</summary>
    private const double MinimumScrollIndicatorTrack = 24;

    /// <summary>星级点击回调（写回交给宿主统一走共享评分与错误提示）。</summary>
    internal event Action<ImageFile, int>? RateRequested;
    /// <summary>卡片冲突三角/指针辅助点按入口：目标照片与整张卡片（弹窗锚点）。</summary>
    internal event Action<ImageFile, UIView>? RatingPopupRequested;
    /// <summary>卡片抖动图标点击入口：目标照片与抖动徽标视图。</summary>
    internal event Action<ImageFile, UIView>? ShakePopupRequested;
    /// <summary>卡片长按：卡片、手势状态与卡片坐标中的触点（宿主把同一次触摸延续到弹窗星排上）。</summary>
    internal event Action<iOSThumbnailCard, UIGestureRecognizerState, CGPoint>? CardLongPress;
    internal event Action? RatingAnchorMoved;

    /// <summary>真实集合视图（验收读取可见卡片与偏移）。</summary>
    internal UICollectionView Collection => _collection;
    /// <summary>当前主轴是否为横向单行。</summary>
    internal bool Horizontal => _layout.Horizontal;
    /// <summary>当前卡片档位。</summary>
    internal FilmCardTier Tier => _layout.Tier;
    /// <summary>定位动画是否仍在播放（验收区分自动定位与用户滚动）。</summary>
    internal bool IsAnimating => _animation != null;
    /// <summary>系统减少动态效果；测试缝允许注入固定值（验收核对直接到终点路径）。</summary>
    internal Func<bool> ReduceMotionProvider { get; set; } = () => UIAccessibility.IsReduceMotionEnabled;
    /// <summary>当前滚动偏移（主轴分量由调用方按方向取用）。</summary>
    internal CGPoint ContentOffset => _collection.ContentOffset;
    /// <summary>文档尺寸（帧检查与边界断言用）。</summary>
    internal CGSize DocumentSize => _layout.CollectionViewContentSize;
    /// <summary>当前显示快照（只读视图；验收核对数据源与列表是否对齐时使用）。</summary>
    internal IReadOnlyList<ImageFile> DisplayFiles => _displaySnapshot;
    /// <summary>当前显示快照条数（数据源、布局与定位共用同一口径）。</summary>
    internal int DisplayCount => _displaySnapshot.Length;
    /// <summary>当前实际写入集合视图的竖向滚动指示器上下退让（验收读取）。</summary>
    internal UIEdgeInsets VerticalScrollIndicatorInsets => _collection.VerticalScrollIndicatorInsets;

    /// <summary>构建集合视图、卡片复用注册与滚动/拖拽接管。</summary>
    /// <param name="main">共享主 VM（筛选结果与缩略图调度都在共享层）。</param>
    public iOSFilmstripView(MainViewModel main) : base(CGRect.Empty)
    {
        _main = main;
        _displaySnapshot = main.FileVM.ThumbnailList.FilteredFiles.ToArray();
        _layout.CountProvider = () => _displaySnapshot.Length;
        _animationTarget = new DisplayLinkTarget(StepAnimation);
        BackgroundColor = UIColor.Clear;
        _collection = new UICollectionView(CGRect.Empty, _layout)
        {
            BackgroundColor = UIColor.Clear,
            AllowsSelection = false,
            ShowsHorizontalScrollIndicator = true,
            ShowsVerticalScrollIndicator = false,
            AlwaysBounceHorizontal = false,
            AlwaysBounceVertical = false,
            ContentInsetAdjustmentBehavior = UIScrollViewContentInsetAdjustmentBehavior.Never,
            // FILM-07：竖向指示器的上下端由宿主按卡片停靠线显式写入，关闭系统自动内边距调整，避免再叠加安全区。
            AutomaticallyAdjustsScrollIndicatorInsets = false,
        };
        _collection.RegisterClassForCell(typeof(iOSThumbnailCard), Source.CellId);
        _source = new Source(this);
        _collection.DataSource = _source;
        _collection.Delegate = new ScrollObserver(this);
        AddSubview(_collection);
    }

    /// <summary>设置主轴方向（行布局横向单行、列布局纵向单列）并让几何立即生效。</summary>
    /// <param name="horizontal">是否横向单行。</param>
    internal void SetAxis(bool horizontal)
    {
        if (_axisInitialized && _layout.Horizontal == horizontal) return;
        _axisInitialized = true;
        _layout.Horizontal = horizontal;
        _collection.ShowsHorizontalScrollIndicator = horizontal;
        _collection.ShowsVerticalScrollIndicator = !horizontal;
        _layout.InvalidateLayout();
        SetNeedsLayout();
    }

    /// <summary>
    /// 设置竖向滚动指示器上下端的退让（FILM-07）：顶端让到首卡停靠线以下，手机横屏上下张可见时底端再让到其上方。
    /// 目标值按当前高度安全夹取，保留至少 <see cref="MinimumScrollIndicatorTrack"/> 点轨道；横向胶片栏回到系统默认位置。
    /// </summary>
    /// <param name="top">顶端退让（点，负值按 0 处理）。</param>
    /// <param name="bottom">底端退让（点，负值按 0 处理）。</param>
    internal void SetVerticalScrollIndicatorInsets(double top, double bottom)
    {
        _indicatorTop = Math.Max(0, top);
        _indicatorBottom = Math.Max(0, bottom);
        ApplyVerticalScrollIndicatorInsets();
    }

    /// <summary>
    /// 显式配置纵向胶片栏的原生滚动边缘效果（FILM-07）：启用边用 <see cref="UIScrollEdgeEffectStyle.SoftStyle"/> 且可见，
    /// 非启用边回到自动样式并隐藏。交互对象由宿主挂到对应浮动控件上，这里只负责效果本身，不自绘模糊。
    /// </summary>
    /// <param name="topSoft">顶端是否有浮动控件覆盖（iPad 列布局与手机横屏）。</param>
    /// <param name="bottomSoft">底端是否有浮动控件覆盖（手机横屏且上下张可见）。</param>
    internal void ConfigureScrollEdgeEffects(bool topSoft, bool bottomSoft)
    {
        _collection.TopEdgeEffect.Style = topSoft ? UIScrollEdgeEffectStyle.SoftStyle : UIScrollEdgeEffectStyle.AutomaticStyle;
        _collection.TopEdgeEffect.Hidden = !topSoft;
        _collection.BottomEdgeEffect.Style = bottomSoft ? UIScrollEdgeEffectStyle.SoftStyle : UIScrollEdgeEffectStyle.AutomaticStyle;
        _collection.BottomEdgeEffect.Hidden = !bottomSoft;
    }

    /// <summary>按当前高度重新夹取并写入竖向指示器退让：两端口径超过可用长度时按比例收缩，横向恒为零。</summary>
    private void ApplyVerticalScrollIndicatorInsets()
    {
        if (_layout.Horizontal)
        {
            _collection.VerticalScrollIndicatorInsets = UIEdgeInsets.Zero;
            return;
        }
        double height = (double)Bounds.Height;
        if (height <= MinimumScrollIndicatorTrack)
        {
            _collection.VerticalScrollIndicatorInsets = UIEdgeInsets.Zero;
            return;
        }
        double allowed = height - MinimumScrollIndicatorTrack;
        double top = _indicatorTop;
        double bottom = _indicatorBottom;
        if (top + bottom > allowed)
        {
            double scale = allowed / (top + bottom);
            top *= scale;
            bottom *= scale;
        }
        _collection.VerticalScrollIndicatorInsets = new UIEdgeInsets((nfloat)top, 0, (nfloat)bottom, 0);
    }

    /// <summary>
    /// 设置卡片档位（[FILM-05] 选档结果由宿主给出）：换档即重排布局与已建卡片的内部几何，
    /// 并按换轴同口径显式定位当前项（[FILM-04]），避免卡片尺寸变化后当前项停在栏位外。
    /// </summary>
    /// <param name="tier">大档或小档。</param>
    internal void SetTier(FilmCardTier tier)
    {
        if (_layout.Tier == tier) return;
        _layout.Tier = tier;
        foreach (var card in _collection.VisibleCells.OfType<iOSThumbnailCard>()) card.Tier = tier;
        _layout.InvalidateLayout();
        SetNeedsLayout();
        _collection.LayoutIfNeeded();
        ClampOffset();
        ReportVisibleRange();
        ScrollToCurrent();
    }

    /// <summary>
    /// 设置主轴两端的内容留白：手机形态的胶片条贯穿整个主轴，卡片停在栏位内缘，两端留白因此由形态几何给出。
    /// 留白改变会重算文档长度与卡片位置，随后把滚动偏移夹到新的合法范围；宽形态与相似面板保持 0。
    /// </summary>
    /// <param name="lead">主轴前导留白（点）。</param>
    /// <param name="trail">主轴末端留白（点）。</param>
    internal void SetEdgePadding(double lead, double trail, double? crossInset = null)
    {
        if (Math.Abs(_layout.MainLead - lead) < .01 && Math.Abs(_layout.MainTrail - trail) < .01
            && _layout.CrossInset == crossInset) return;
        _layout.MainLead = lead;
        _layout.MainTrail = trail;
        _layout.CrossInset = crossInset;
        _layout.InvalidateLayout();
        _collection.LayoutIfNeeded();
        ClampOffset();
        ReportVisibleRange();
    }

    /// <summary>
    /// 共享筛选结果替换后重载列表（不主动居中，[FILM-01]）。必须由宿主在主线程调用：
    /// 先把 live 列表拷成新的显示快照，再让 UIKit 重载；此后的数据源、布局、可见范围与定位都只读这份快照，
    /// 重载完成前的旧索引不会落到已经变短的 live 列表上。
    /// </summary>
    internal void ReloadData()
    {
        _displaySnapshot = _main.FileVM.ThumbnailList.FilteredFiles.ToArray();
        _lastReportedFirst = -1;
        _lastReportedLast = -1;
        _collection.ReloadData();
        _layout.InvalidateLayout();
        SetNeedsLayout();
    }

    /// <summary>取消尚未执行的定位请求与正在播放的动画，保留当前可见位置（[FILM-03]）。</summary>
    internal void CancelScroll()
    {
        _scrollRequestVersion++;
        CancelAnimation();
    }

    /// <summary>
    /// 当前照片变化时的取消：只撤销"此刻之前"登记的请求与在途动画，不波及此后新登记的显式请求。
    /// **必须在切图的同步通知里调用**（内部会把取消动作投递到主队列）：上一张/下一张在切图返回后立刻发起定位
    /// （[FILM-01/02]），若等投递到主队列才捕获版本号，就会把紧随其后的显式定位一并作废，定位看起来像"没反应"。
    /// </summary>
    internal void CancelScrollUpToNow()
    {
        int version = _scrollRequestVersion;
        UiDispatcher.Post(() =>
        {
            if (_scrollRequestVersion == version) CancelScroll();
        });
    }

    /// <summary>
    /// 显式定位当前项：沿主轴把卡片中心移到视口中心，用共享 350ms 三次缓出（[FILM-02]）。
    /// 视口尚未成形（尺寸 &lt; 1）时登记待办，等首次有效布局再执行 —— 打开文件可能早于主屏布局完成。
    /// </summary>
    internal void ScrollToCurrent()
    {
        int request = ++_scrollRequestVersion;
        UiDispatcher.Post(() =>
        {
            if (request != _scrollRequestVersion) return;
            if (_collection.Bounds.Width < 1 || _collection.Bounds.Height < 1)
            {
                _centerPending = true;
                return;
            }
            CenterOnCurrent();
        });
    }

    /// <summary>可见卡片交共享缩略图调度器按 P1 加载，并上报可见范围（预取/淘汰保护）。索引全部按显示快照解释。</summary>
    internal void ReportVisibleRange()
    {
        var files = _displaySnapshot;
        var indexes = _collection.IndexPathsForVisibleItems.Select(path => (int)path.Item).Order().ToArray();
        var visible = new List<ImageFile>(indexes.Length);
        int first = -1, last = -1;
        foreach (var index in indexes)
        {
            if ((uint)index >= (uint)files.Length) continue;
            visible.Add(files[index]);
            if (first < 0) first = index;
            last = index;
        }

        if (visible.Count > 0) _main.FileVM.ThumbnailList.LoadVisibleThumbnails(visible);
        if (first < 0 || (first == _lastReportedFirst && last == _lastReportedLast)) return;
        _lastReportedFirst = first;
        _lastReportedLast = last;
        _main.FileVM.ThumbnailList.ReportVisibleRange(first, last);
    }

    /// <summary>取某一项的卡片视图（未创建、超出可见区或不在显示快照内时为 null）。</summary>
    /// <param name="index">显示快照索引。</param>
    /// <returns>已创建的卡片；没有则返回 null。</returns>
    internal iOSThumbnailCard? CardAt(int index)
    {
        if ((uint)index >= (uint)_displaySnapshot.Length) return null;
        // 共享包装：UIKit 回调与验收可能同时持有同一包装，释放会作废它们。
        var path = NSIndexPath.FromItemSection(index, 0);
        return _collection.CellForItem(path) as iOSThumbnailCard;
    }

    /// <summary>取某一项的布局矩形（文档坐标）。</summary>
    /// <param name="index">显示快照索引。</param>
    /// <returns>卡片矩形；越界返回 null。</returns>
    internal CGRect? FrameAt(int index)
    {
        if ((uint)index >= (uint)_displaySnapshot.Length) return null;
        var path = NSIndexPath.FromItemSection(index, 0);
        var frame = _layout.LayoutAttributesForItem(path).Frame;
        return frame.Width > 0 && frame.Height > 0 ? frame : null;
    }

    /// <summary>用户触摸/拖动接管列表（[FILM-03]）：撤销定位请求与在途动画。</summary>
    internal void UserTookOver() => CancelScroll();

    /// <summary>集合视图填满胶片栏分区，并在尺寸变化后重算文档、约束偏移与上报可见范围。</summary>
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        _collection.Frame = Bounds;
        // 尺寸变化后重新夹取竖向指示器退让，保留最小轨道长度。
        ApplyVerticalScrollIndicatorInsets();
        _layout.InvalidateLayout();
        _collection.LayoutIfNeeded();
        ClampOffset();
        // 首次有效视口前登记的定位请求在这里补执行（打开文件可能早于主屏布局完成）。
        if (_centerPending && _collection.Bounds.Width >= 1 && _collection.Bounds.Height >= 1)
        {
            _centerPending = false;
            CenterOnCurrent();
        }
        ReportVisibleRange();
    }

    /// <summary>释放显示链接与集合视图。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing) CancelAnimation();
        base.Dispose(disposing);
    }

    /// <summary>
    /// 把某一项居中（不含动画决策）：目标偏移由共享 <see cref="FilmstripGeometry.CenterOffset"/> 给出，
    /// 卡片起点取布局属性（已含主轴前导留白）、文档长度取含留白的实际文档尺寸。
    /// 索引按显示快照取：快照里找不到当前照片时宁可不居中，也不把 live 列表的索引用到旧布局上。
    /// </summary>
    private void CenterOnCurrent()
    {
        var files = _displaySnapshot;
        int index = _main.CurrentFile == null ? -1 : Array.IndexOf(files, _main.CurrentFile);
        if (index < 0) return;
        if (FrameAt(index) is not { } frame) return;
        var document = _layout.CollectionViewContentSize;
        var viewport = _collection.Bounds.Size;
        bool horizontal = _layout.Horizontal;
        double main = FilmstripGeometry.CenterOffset(
            horizontal ? (double)frame.X : (double)frame.Y,
            horizontal ? (double)frame.Width : (double)frame.Height,
            horizontal ? (double)viewport.Width : (double)viewport.Height,
            horizontal ? (double)document.Width : (double)document.Height);
        var start = _collection.ContentOffset;
        AnimateTo(horizontal ? new CGPoint(main, start.Y) : new CGPoint(start.X, main));
    }

    /// <summary>从当前显示位置沿主轴播 350ms 三次缓出；减少动态效果或位移不足 1 点时直接定位。</summary>
    /// <param name="target">目标偏移。</param>
    private void AnimateTo(CGPoint target)
    {
        CancelAnimation();
        var start = _collection.ContentOffset;
        target = _layout.Horizontal ? new CGPoint(target.X, start.Y) : new CGPoint(start.X, target.Y);
        if (ReduceMotionProvider() || FilmstripAnimation.IsNegligible((double)start.X, (double)start.Y, (double)target.X, (double)target.Y))
        {
            SetOffset(target);
            return;
        }
        _animationFrom = start;
        _animationTo = target;
        _animationStartedAt = NSProcessInfo.ProcessInfo.SystemUptime;
        _animation = CADisplayLink.Create(_animationTarget, new ObjCRuntime.Selector("handleDisplayLink:"));
        _animation.AddToRunLoop(NSRunLoop.Main, NSRunLoopMode.Common);
    }

    /// <summary>每帧按共享缓出曲线推进偏移。</summary>
    private void StepAnimation()
    {
        double progress = FilmstripAnimation.Progress(_animationStartedAt, NSProcessInfo.ProcessInfo.SystemUptime);
        SetOffset(new CGPoint(
            FilmstripAnimation.Interpolate((double)_animationFrom.X, (double)_animationTo.X, progress),
            FilmstripAnimation.Interpolate((double)_animationFrom.Y, (double)_animationTo.Y, progress)));
        if (progress >= 1) CancelAnimation();
    }

    /// <summary>终止动画并保留当前帧位置。</summary>
    private void CancelAnimation()
    {
        var animation = _animation;
        _animation = null;
        if (animation == null) return;
        animation.Invalidate();
        animation.Dispose();
    }

    /// <summary>写入滚动偏移（不触发系统缓动）。</summary>
    /// <param name="offset">目标偏移。</param>
    private void SetOffset(CGPoint offset)
    {
        _collection.SetContentOffset(offset, false);
    }

    /// <summary>把偏移约束到合法范围（列表变短或视口变化时只做边界限制）。</summary>
    private void ClampOffset()
    {
        var document = _layout.CollectionViewContentSize;
        var viewport = _collection.Bounds.Size;
        var current = _collection.ContentOffset;
        var clamped = new CGPoint(
            Math.Clamp((double)current.X, 0, Math.Max(0, (double)document.Width - (double)viewport.Width)),
            Math.Clamp((double)current.Y, 0, Math.Max(0, (double)document.Height - (double)viewport.Height)));
        if (clamped != current) SetOffset(clamped);
    }

    /// <summary>显示链接回调目标（CADisplayLink 需要 ObjC 选择器入口，且由宿主强引用保活）。</summary>
    private sealed class DisplayLinkTarget : NSObject
    {
        private readonly Action _tick;

        /// <summary>保存每帧回调。</summary>
        /// <param name="tick">每帧动作。</param>
        public DisplayLinkTarget(Action tick) => _tick = tick;

        /// <summary>CADisplayLink 每帧入口。</summary>
        /// <param name="link">显示链接。</param>
        [Export("handleDisplayLink:")]
        public void Tick(CADisplayLink link) => _tick();
    }

    /// <summary>数据源：按需建卡、安排缩略图加载（复用由 UICollectionView 原生负责）。</summary>
    private sealed class Source : UICollectionViewDataSource
    {
        /// <summary>卡片复用标识。</summary>
        internal const string CellId = "PhotoCard";
        private readonly iOSFilmstripView _owner;

        /// <summary>绑定宿主。</summary>
        /// <param name="owner">胶片栏视图。</param>
        public Source(iOSFilmstripView owner) => _owner = owner;

        /// <summary>胶片栏始终是单个分区。</summary>
        /// <param name="collectionView">集合视图。</param>
        /// <returns>分区数。</returns>
        public override nint NumberOfSections(UICollectionView collectionView) => 1;

        /// <summary>显示快照的项目数（与布局、可见范围和定位同源）。</summary>
        /// <param name="collectionView">集合视图。</param>
        /// <param name="section">分区索引。</param>
        /// <returns>项目数。</returns>
        public override nint GetItemsCount(UICollectionView collectionView, nint section) => _owner.DisplayCount;

        /// <summary>复用卡片并按业务身份绑定（含缩略图 P1 排队）。索引只按显示快照解释。</summary>
        /// <param name="collectionView">集合视图。</param>
        /// <param name="indexPath">项目索引路径。</param>
        /// <returns>已绑定的卡片。</returns>
        public override UICollectionViewCell GetCell(UICollectionView collectionView, NSIndexPath indexPath)
        {
            var card = (iOSThumbnailCard)collectionView.DequeueReusableCell(CellId, indexPath);
            var files = _owner.DisplayFiles;
            int index = (int)indexPath.Item;
            if ((uint)index >= (uint)files.Count)
            {
                // 数据源与布局同读显示快照后这里不可达；若 UIKit 仍持有重载前的索引，
                // 留空并记录，而不是把别的照片错绑到这个位置。
                Logger.LogWarning("胶片栏数据源索引越界：{Index}/{Count}（可能来自重载前的旧索引）", index, files.Count);
                card.Hidden = true;
                return card;
            }

            card.Hidden = false;
            var file = files[index];
            card.Tier = _owner.Tier;
            card.Bind(file, _owner._main.Settings.ShowRating,
                selected => _owner.OnCardSelected(selected),
                (selected, rating) => _owner.RateRequested?.Invoke(selected, rating),
                ratingPopup: (selected, _) => _owner.RatingPopupRequested?.Invoke(selected, card),
                longPress: (target, state, point) => _owner.CardLongPress?.Invoke(target, state, point),
                shakePopup: (selected, anchor) => _owner.ShakePopupRequested?.Invoke(selected, anchor));
            _owner._main.FileVM.ThumbnailList.QueueThumbnailLoad(file, true);
            return card;
        }
    }

    /// <summary>滚动委托：上报可见范围；用户触摸/拖动即接管列表（[FILM-03]）。</summary>
    private sealed class ScrollObserver : UICollectionViewDelegate
    {
        private readonly iOSFilmstripView _owner;

        /// <summary>绑定宿主。</summary>
        /// <param name="owner">胶片栏视图。</param>
        public ScrollObserver(iOSFilmstripView owner) => _owner = owner;

        /// <summary>滚动（拖动、惯性、程序化定位）后上报可见范围。</summary>
        /// <param name="scrollView">集合视图。</param>
        public override void Scrolled(UIScrollView scrollView)
        {
            _owner.RatingAnchorMoved?.Invoke();
            _owner.ReportVisibleRange();
        }

        /// <summary>用户按下手指准备拖动：撤销自动定位与在途动画（[FILM-03]）。</summary>
        /// <param name="scrollView">集合视图。</param>
        public override void DraggingStarted(UIScrollView scrollView) => _owner.UserTookOver();

        /// <summary>拖动结束后若进入惯性减速，继续保持接管（动画不回跳）。</summary>
        /// <param name="scrollView">集合视图。</param>
        public override void DecelerationStarted(UIScrollView scrollView) => _owner.UserTookOver();
    }

    /// <summary>卡片点选：走共享选择命令（只改当前照片，不主动居中，[FILM-01]）。</summary>
    /// <param name="file">被点选的照片。</param>
    private void OnCardSelected(ImageFile file)
    {
        CancelScroll();
        _main.FileVM.ThumbnailList.SelectImageCommand(file);
    }
}
