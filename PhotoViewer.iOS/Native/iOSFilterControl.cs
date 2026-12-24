using CoreGraphics;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Main;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 宽形态筛选控件（FILTER-07）：一个交互式玻璃胶囊内并排两段——筛选段弹出与手机形态相同的三分组菜单
/// （点选保持展开、失焦关闭），更多段承接宿主传入的主图菜单（与手机「更多」同源，
/// 经 <see cref="SetMoreMenu"/> 一次性接入）。AI 版相似聚类开关已收入「更多」菜单，筛选条只保留这段 90 × 44 合体。
/// <para>几何取共享纯函数 <see cref="MobileFilterLayout"/>：行布局叠在主胶片列表右上角（距顶、距右各 10），
/// 列布局按卡片外框的内容末端对齐；本类只把结果落成 UIKit frame，并把筛选菜单交
/// <see cref="iOSFilterMenu"/> 按稳定业务标识更新选择状态。</para>
/// </summary>
internal sealed class iOSFilterControl : UIView
{
    private readonly MainViewModel _main;
    private readonly iOSGlassButtonGroup _group;
    private readonly iOSMenuButton _filter;
    private readonly iOSMenuButton _more;
    private MobileFilterFrames _frames;

    /// <summary>筛选/更多合体胶囊（宿主据此挂系统滚动边缘交互）。</summary>
    internal iOSGlassButtonGroup CombinedGroup => _group;

    /// <summary>筛选段按钮（弹出三分组筛选菜单）。</summary>
    internal iOSMenuButton FilterButton => _filter;

    /// <summary>更多段按钮（主图菜单，内容由宿主提供）。</summary>
    internal UIButton MoreButton => _more;

    /// <summary>最近一次排布算出的各矩形与主轴长度。</summary>
    internal MobileFilterFrames Frames => _frames;

    /// <summary>构建合体胶囊（筛选 / 更多两段），并接入当前筛选状态。</summary>
    /// <param name="main">共享主 VM。</param>
    public iOSFilterControl(MainViewModel main) : base(CGRect.Empty)
    {
        _main = main;
        BackgroundColor = UIColor.Clear;
        _group = new iOSGlassButtonGroup { SegmentLength = MobileFilterLayout.SegmentWidth };
        _filter = _group.AddMenu(iOSSymbols.FilterEntry, Strings.Filter.TitleFilter);
        iOSFilterMenu.Attach(_filter, _main.FileVM.FilterBar);
        _filter.AccessibilityHint = Strings.Filter.IosHint;
        _more = _group.AddMenu(iOSSymbols.FilterMore, Strings.Filter.TitleMore);
        iOSMenuButton.Pair(_filter, _more);
        AddSubview(_group);
        Refresh();
    }

    public override UIView? HitTest(CGPoint point, UIEvent? uievent)
    {
        var hit = base.HitTest(point, uievent);
        return ReferenceEquals(hit, this) ? null : hit;
    }

    /// <summary>接入更多段的菜单（与手机形态「更多」同源，内容不在此另建）。</summary>
    /// <param name="menu">更多段菜单。</param>
    internal void SetMoreMenu(UIMenu menu) => _more.Menu = menu;

    /// <summary>更新入口的读屏值与本地化标签。</summary>
    internal void Refresh()
    {
        _filter.AccessibilityLabel = Strings.Filter.TitleFilter;
        _filter.AccessibilityHint = Strings.Filter.IosHint;
        _more.AccessibilityLabel = Strings.Filter.TitleMore;
        iOSFilterMenu.Refresh(_filter, _main.FileVM.FilterBar);
    }

    /// <summary>
    /// 筛选控件自身的主轴长度：行布局叠放于胶片栏内为 0；列布局为前导让位、合体与尾部外边距之和。
    /// </summary>
    /// <param name="row">是否行布局。</param>
    /// <param name="leadingInset">列布局的前导让位。</param>
    /// <returns>主轴长度。</returns>
    internal double MainLength(bool row, double leadingInset)
        => MobileFilterLayout.MainLength(row, leadingInset);

    /// <summary>
    /// 按纯几何落位合体胶囊与两段。
    /// </summary>
    /// <param name="row">是否行布局。</param>
    /// <param name="contentWidth">行布局为主胶片列表宽度；列布局为文件栏内容区宽度。</param>
    /// <param name="leadingInset">列布局的前导让位（行布局传 0）。</param>
    /// <param name="contentTrailing">列布局内容末端锚点（未给时取内容宽减外边距）。</param>
    /// <returns>各矩形与主轴长度。</returns>
    internal MobileFilterFrames Arrange(bool row, double contentWidth, double leadingInset,
        double? contentTrailing = null)
    {
        var frames = MobileFilterLayout.Compute(row, contentWidth, leadingInset, contentTrailing);
        _frames = frames;
        _group.Vertical = false;
        iOSViewGeometry.SetRectIfNeeded(_group, ToCGRect(frames.Control));
        _group.LayoutIfNeeded();
        return frames;
    }

    /// <summary>共享布局矩形 → UIKit frame。</summary>
    /// <param name="rect">共享布局矩形。</param>
    /// <returns>UIKit frame。</returns>
    private static CGRect ToCGRect(LayoutRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
}
