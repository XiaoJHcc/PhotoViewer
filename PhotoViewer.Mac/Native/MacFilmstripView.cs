using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;

namespace PhotoViewer.Mac.Native;

/// <summary>单轴胶片栏布局；宽形态固定大档，几何全部取自共享 <see cref="FilmCardGeometry"/>。</summary>
internal sealed class MacFilmstripLayout : NSCollectionViewFlowLayout
{
    private int Count => (int)(CollectionView?.GetNumberOfItems(0) ?? 0);

    /// <summary>宽形态固定大档，不因窗口缩小或相似面板出现而降档。</summary>
    internal FilmCardTier Tier { get; set; } = FilmCardTier.Large;

    /// <summary>主轴前导内容留白：列布局为首卡停在筛选带下方的让位，行布局为 0。</summary>
    internal double EdgePadding { get; set; }

    /// <summary>上下布局使用横向胶片栏，左右布局使用纵向胶片栏。</summary>
    internal bool Horizontal
    {
        get => ScrollDirection == NSCollectionViewScrollDirection.Horizontal;
        set => ScrollDirection = value ? NSCollectionViewScrollDirection.Horizontal : NSCollectionViewScrollDirection.Vertical;
    }

    /// <summary>内容区只在主轴延伸，空列表与短列表仍至少覆盖原生裁剪视口。</summary>
    public override CGSize CollectionViewContentSize
    {
        get
        {
            var viewport = CollectionView?.EnclosingScrollView?.ContentView.Bounds.Size ?? CGSize.Empty;
            var content = FilmCardGeometry.ContentSize(Tier, Horizontal,
                (double)viewport.Width, (double)viewport.Height, Count);
            double viewportMain = Horizontal ? (double)viewport.Width : (double)viewport.Height;
            double main = Math.Max(viewportMain, (Horizontal ? content.Width : content.Height) + (Count > 0 ? EdgePadding : 0));
            return Horizontal
                ? new CGSize(main, content.Height)
                : new CGSize(content.Width, main);
        }
    }

    /// <summary>无需流式换行计算；保留 FlowLayout 的滚动方向契约供 AppKit 配置原生滚动轴。</summary>
    public override void PrepareLayout() { }

    /// <summary>为单一项目提供固定卡片的几何，索引顺序就是屏幕顺序。</summary>
    public override NSCollectionViewLayoutAttributes? GetLayoutAttributesForItem(NSIndexPath indexPath)
    {
        if (indexPath.Section != 0 || indexPath.Item < 0 || indexPath.Item >= Count) return null;
        var attributes = NSCollectionViewLayoutAttributes.CreateForItem(indexPath);
        var card = FilmCardGeometry.ItemFrame(Tier, Horizontal, (int)indexPath.Item, Count, (double)CollectionViewContentSize.Width);
        attributes.Frame = Horizontal
            ? new CGRect(card.X + EdgePadding, card.Y, card.Width, card.Height)
            : new CGRect(card.X, card.Y + EdgePadding, card.Width, card.Height);
        return attributes;
    }

    /// <summary>仅创建与可见矩形相交的布局属性，保留 NSCollectionView 的原生虚拟化。</summary>
    public override NSCollectionViewLayoutAttributes[] GetLayoutAttributesForElements(CGRect rect)
    {
        if (Count <= 0) return [];
        double contentWidth = (double)CollectionViewContentSize.Width;
        var range = FilmstripGeometry.VisibleRange(Count,
            EdgePadding + FilmCardGeometry.ItemStart(Tier, Horizontal, contentWidth, Count),
            FilmCardGeometry.Step(Tier, Horizontal), Horizontal ? (double)rect.X : (double)rect.Y,
            Horizontal ? (double)rect.Width : (double)rect.Height);
        if (range.Last < range.First) return [];
        var attributes = new List<NSCollectionViewLayoutAttributes>(range.Last - range.First + 1);
        for (int index = range.First; index <= range.Last; index++)
        {
            var item = GetLayoutAttributesForItem(NSIndexPath.FromItemSection(index, 0));
            if (item != null) attributes.Add(item);
        }
        return attributes.ToArray();
    }

    /// <summary>视口尺寸变化时重新计算跨轴居中，滚动位置改变不重复布局。</summary>
    public override bool ShouldInvalidateLayout(CGRect newBounds)
        => CollectionView != null && newBounds.Size != CollectionView.Bounds.Size;
}

/// <summary>胶片栏原生滚动容器，横向模式也接受普通鼠标的纵向滚轮。</summary>
internal sealed class MacFilmstripScrollView : NSScrollView
{
    private NSTimer? _animation;
    /// <summary>真实动画是否仍在执行，供交互验收区分自动滚动和系统滚轮缓动。</summary>
    internal bool IsAnimating => _animation != null;

    /// <summary>是否只沿横轴滚动。</summary>
    internal bool Horizontal { get; set; }
    /// <summary>用户滚动开始时撤销窗口队列中的自动定位请求。</summary>
    internal Action? UserScrollStarted { get; set; }

    /// <summary>取消居中动画并保留当前帧的位置，供用户操作与布局变化接管。</summary>
    internal void CancelAnimation()
    {
        _animation?.Invalidate();
        _animation?.Dispose();
        _animation = null;
    }

    /// <summary>从当前可见位置沿主轴执行 350ms 三次缓出，减少动态效果时直接定位。</summary>
    internal void AnimateTo(CGPoint target)
    {
        CancelAnimation();
        var start = ContentView.Bounds.Location;
        target = Horizontal ? new CGPoint(target.X, start.Y) : new CGPoint(start.X, target.Y);
        if (NSWorkspace.SharedWorkspace.AccessibilityDisplayShouldReduceMotion
            || FilmstripAnimation.IsNegligible((double)start.X, (double)start.Y, (double)target.X, (double)target.Y))
        {
            SetScrollPosition(target);
            return;
        }
        double started = NSProcessInfo.ProcessInfo.SystemUptime;
        _animation = NSTimer.CreateRepeatingTimer(1.0 / 60, _ =>
        {
            double progress = FilmstripAnimation.Progress(started, NSProcessInfo.ProcessInfo.SystemUptime);
            SetScrollPosition(new CGPoint(FilmstripAnimation.Interpolate((double)start.X, (double)target.X, progress),
                FilmstripAnimation.Interpolate((double)start.Y, (double)target.Y, progress)));
            if (progress >= 1) CancelAnimation();
        });
        NSRunLoop.Main.AddTimer(_animation, NSRunLoopMode.Common);
    }

    /// <summary>更新实际裁剪位置及系统滚动条，可见范围观察者随每帧同步加载。</summary>
    private void SetScrollPosition(CGPoint position)
    {
        ContentView.ScrollToPoint(position);
        ReflectScrolledClipView(ContentView);
    }

    /// <summary>原生滚动条开始跟踪前取消自动滚动，保留用户拖动的控制权。</summary>
    public override void MouseDown(NSEvent theEvent)
    {
        UserScrollStarted?.Invoke();
        CancelAnimation();
        base.MouseDown(theEvent);
    }

    /// <summary>触控板保留系统横向/惯性；纵向滚轮在横向胶片栏中映射到主轴。</summary>
    public override void ScrollWheel(NSEvent theEvent)
    {
        UserScrollStarted?.Invoke();
        CancelAnimation();
        if (!Horizontal || Math.Abs((double)theEvent.ScrollingDeltaX) >= Math.Abs((double)theEvent.ScrollingDeltaY))
        {
            base.ScrollWheel(theEvent);
            return;
        }
        double delta = (double)theEvent.ScrollingDeltaY * (theEvent.HasPreciseScrollingDeltas ? 1 : 16);
        double maximum = Math.Max(0, (double)(DocumentView?.Frame.Width ?? 0) - (double)ContentView.Bounds.Width);
        double position = Math.Clamp((double)ContentView.Bounds.X - delta, 0, maximum);
        ContentView.ScrollToPoint(new CGPoint(position, 0));
        ReflectScrolledClipView(ContentView);
    }

    /// <summary>
    /// FILM-05：接入鼠标时系统会把滚动条切回占位的 legacy 样式并挤窄裁剪区，卡片跨轴偏离居中；
    /// 每次重新排布前都锁回悬浮样式，裁剪区始终铺满文件栏。
    /// </summary>
    public override void Tile()
    {
        if (ScrollerStyle != NSScrollerStyle.Overlay) ScrollerStyle = NSScrollerStyle.Overlay;
        base.Tile();
    }

    /// <summary>释放滚动视图时终止计时器，避免已关闭窗口继续收到动画回调。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) CancelAnimation();
        base.Dispose(disposing);
    }
}

/// <summary>滚动宿主共用的滚动偏移夹取：把滚动位置限制在文档减去视口的合法范围内。</summary>
internal static class MacScroll
{
    /// <summary>把滚动偏移夹到文档可滚动范围内；位置变化时同步写入系统滚动条。</summary>
    /// <param name="scroll">目标滚动宿主。</param>
    /// <param name="origin">请求的滚动偏移。</param>
    /// <param name="documentSize">自定义文档尺寸；null 取当前文档视图 frame。</param>
    /// <returns>位置是否发生变化。</returns>
    internal static bool ClampOffset(NSScrollView scroll, CGPoint origin, CGSize? documentSize = null)
    {
        var document = documentSize ?? scroll.DocumentView?.Frame.Size ?? CGSize.Empty;
        var viewport = scroll.ContentView.Bounds.Size;
        var clamped = new CGPoint(
            Math.Clamp((double)origin.X, 0, Math.Max(0, (double)(document.Width - viewport.Width))),
            Math.Clamp((double)origin.Y, 0, Math.Max(0, (double)(document.Height - viewport.Height))));
        if (clamped == origin) return false;
        scroll.ContentView.ScrollToPoint(clamped);
        scroll.ReflectScrolledClipView(scroll.ContentView);
        return true;
    }
}
