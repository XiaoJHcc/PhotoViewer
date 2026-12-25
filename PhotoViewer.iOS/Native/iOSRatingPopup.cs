using System.ComponentModel;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 星级弹窗（RATING-07）：窗口内的玻璃面板，不用系统浮窗——紧凑态与卡片入口要把同一次触摸
/// 从入口延续到面板星排上。无冲突控制栏入口显示星级胶囊；卡片和冲突入口显示横排条目（RATING-04）。
/// 排版取共享 <see cref="RatingPopupLayout"/>，落位取
/// <see cref="RatingControlGeometry.PlacePopup"/>。面板下方铺一层全窗透明拦截层，点按外部即关闭并吞掉该次触摸。
/// 数据由共享 <see cref="RatingSourcesViewModel"/> 驱动：打开即 Show，写入走来源整组写回，
/// 成功且冲突解除时该 VM 关闭、弹窗随之收起。
/// </summary>
internal sealed class iOSRatingPopup : IDisposable
{
    /// <summary>星级弹窗诊断日志通道。</summary>
    private static readonly ILogger Logger = AppLog.For<iOSRatingPopup>();

    private readonly MainViewModel _main;
    private readonly UIView _host;
    private readonly Func<ImageFile, int, Task> _commit;
    private readonly List<iOSRatingRow> _rows = [];
    private readonly List<UILabel> _names = [];
    private readonly List<UILabel> _times = [];
    private readonly List<UIView> _badges = [];
    private readonly List<UILabel> _statuses = [];
    private readonly List<UIView> _dividers = [];
    private readonly UIFont _nameFont = UIFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesNameFontSize,
        UIFontWeight.Semibold) ?? throw new InvalidOperationException("系统字体不可用");
    private readonly UIFont _metaFont = UIFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesMetaFontSize)
        ?? throw new InvalidOperationException("系统字体不可用");
    private readonly UIVisualEffect _glassEffect = new UIGlassEffect();
    private UIView? _catcher;
    private CompactRatingDragGesture? _compactGesture;
    private ClosingPanel? _closing;
    private UIView? _focusView;
    private bool _horizontalRow = true;
    private bool _busy;
    private bool _refreshing;
    private bool _disposed;

    /// <summary>建立弹窗控制器；面板与拦截层在 <see cref="Open"/> 时才进入视图树。</summary>
    /// <param name="main">共享主 VM（来源条目与整组写回都走它）。</param>
    /// <param name="host">承载面板的宿主视图（主屏根视图，面板浮在所有主屏内容之上）。</param>
    /// <param name="commit">实际执行写回的入口（由根控制器提供，成功后由共享真值驱动收起）。</param>
    internal iOSRatingPopup(MainViewModel main, UIView host, Func<ImageFile, int, Task> commit)
    {
        _main = main;
        _host = host;
        _commit = commit;
    }

    /// <summary>弹窗是否打开。</summary>
    internal bool IsOpen { get; private set; }

    /// <summary>当前内容形态。</summary>
    internal RatingPopupMode Mode { get; private set; }

    /// <summary>展开方向（朝主图内侧）。</summary>
    internal RatingPopupDirection Direction { get; private set; }

    /// <summary>入口类型：控件入口与卡片入口的方向表相反。</summary>
    internal RatingPopupAnchor AnchorKind { get; private set; }

    /// <summary>入口视图（控件胶囊或胶片卡片）。</summary>
    internal UIView? AnchorView { get; private set; }

    /// <summary>打开时入口在宿主坐标中的矩形（闭环复检与重排后关闭的判据）。</summary>
    internal LayoutRect AnchorRect { get; private set; }

    /// <summary>目标照片。</summary>
    internal ImageFile? Target { get; private set; }

    /// <summary>玻璃面板；关闭后为 null。</summary>
    internal UIVisualEffectView? Panel { get; private set; }

    /// <summary>面板在宿主坐标中的矩形（紧凑态取消带按它与胶囊求并集）。</summary>
    internal LayoutRect PanelFrame { get; private set; }

    /// <summary>面板承载的宿主视图（坐标换算用）。</summary>
    internal UIView Host => _host;

    /// <summary>当前内容的星排，顺序与条目一致。</summary>
    internal IReadOnlyList<iOSRatingRow> Rows => _rows;

    /// <summary>可继续承接手势的星排，适用于选择器和无冲突卡片。</summary>
    internal iOSRatingRow? TrackingRow
        => Mode != RatingPopupMode.Sources && _rows.Count > 0 ? _rows[0] : null;

    /// <summary>条目文件名标签。</summary>
    internal IReadOnlyList<UILabel> NameLabels => _names;

    /// <summary>条目拍摄时间标签（仅单条目模式）。</summary>
    internal IReadOnlyList<UILabel> TimeLabels => _times;

    /// <summary>来源标签底衬。</summary>
    internal IReadOnlyList<UIView> BadgeViews => _badges;

    /// <summary>来源状态文本。</summary>
    internal IReadOnlyList<UILabel> StatusLabels => _statuses;

    /// <summary>来源条目之间的分隔线。</summary>
    internal IReadOnlyList<UIView> DividerViews => _dividers;

    /// <summary>全窗透明拦截层（点按外部关闭）。</summary>
    internal UIView? Catcher => _catcher;

    /// <summary>关闭后读屏应落回的入口：打开时由调用方明确给出（星级控件或卡片选择按钮），仍需在窗口内且祖先可见。</summary>
    internal UIView? FocusTargetForEntry => ResolveFocusTarget();

    /// <summary>验收缝：减少动态效果时只淡入淡出。</summary>
    internal Func<bool> ReduceMotionProvider { get; set; } = () => UIAccessibility.IsReduceMotionEnabled;

    /// <summary>
    /// 打开弹窗：关掉可能还在的旧面板，登记入口与目标，让来源 VM 进入打开态，按当前真值建内容并落位，
    /// 最后铺拦截层并做入场动效。
    /// </summary>
    /// <param name="file">目标照片。</param>
    /// <param name="anchor">入口视图（控件胶囊或胶片卡片）。</param>
    /// <param name="anchorKind">入口类型。</param>
    /// <param name="direction">展开方向。</param>
    /// <param name="horizontalRow">星排是否横排（竖排控件入口为 false）。</param>
    /// <param name="focusTarget">关闭后读屏应落回的可访问入口（星级控件或卡片选择按钮）；
    /// 未给时取锚点自身（仅当它是读屏元素）。</param>
    internal void Open(ImageFile file, UIView anchor, RatingPopupAnchor anchorKind, RatingPopupDirection direction,
        bool horizontalRow, UIView? focusTarget = null)
    {
        if (_disposed) return;
        CloseImmediately();
        Target = file;
        AnchorView = anchor;
        AnchorKind = anchorKind;
        Direction = direction;
        _horizontalRow = horizontalRow;
        _focusView = focusTarget ?? (anchor.IsAccessibilityElement ? anchor : null);
        AnchorRect = RectOf(anchor);
        _main.ShowRatingSources(file);
        _main.RatingSources.PropertyChanged += OnSourcesChanged;
        file.PropertyChanged += OnTargetChanged;
        IsOpen = true;
        Build();
        if (Panel is not { } panel) return;
        _catcher = new DismissCatcher(this)
        {
            Frame = _host.Bounds,
            BackgroundColor = UIColor.Clear,
            AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
            IsAccessibilityElement = false,
            AccessibilityElementsHidden = true,
        };
        _host.AddSubview(_catcher);
        _host.AddSubview(panel);
        AnimateIn(panel);
        FocusOnOpen(panel);
    }

    /// <summary>当前弹窗对应的紧凑态星级控件入口（仅无冲突选择器模式同步实时预览）。</summary>
    private iOSRatingControl? ControlEntry
        => AnchorKind == RatingPopupAnchor.Control && Mode == RatingPopupMode.Selector
            ? _focusView as iOSRatingControl
            : null;

    /// <summary>
    /// 关闭弹窗（幂等）：立即标记收起、退订、移走拦截层并清空条目列表，再让面板淡出。
    /// 面板与其中的星排在退场动画结束后才显式释放，避免在同手势 <c>TrackEnded</c> 回调栈内释放正在调用的星排。
    /// </summary>
    internal void Close() => Close(preservePreview: false);

    private void Close(bool preservePreview)
    {
        if (!IsOpen && Panel == null) return;
        if (!preservePreview) ControlEntry?.SetPreview(null);
        _compactGesture = null;
        IsOpen = false;
        Unsubscribe();
        if (_main.RatingSources.IsOpen) _main.RatingSources.Close();
        RemoveCatcher();
        ClearLists();
        if (Panel is not { } panel) return;
        Panel = null;
        panel.UserInteractionEnabled = false;
        var closing = new ClosingPanel(panel);
        _closing = closing;
        AnimateOut(closing);
    }

    /// <summary>立即关闭：移走面板并同步释放其中的子视图与星排（切图、重开前与销毁时使用）。</summary>
    internal void CloseImmediately()
    {
        ControlEntry?.SetPreview(null);
        _compactGesture = null;
        IsOpen = false;
        Unsubscribe();
        if (_main.RatingSources.IsOpen) _main.RatingSources.Close();
        RemoveCatcher();
        ClearLists();
        if (_closing is { } closing) FinishClose(closing);
        if (Panel is not { } panel) return;
        Panel = null;
        RetirePanel(panel);
    }

    /// <summary>
    /// 入口把同一次手势交给弹窗（紧凑胶囊与卡片长按共用）：无冲突时把触摸延续到面板星排上。
    /// 紧凑态纯星级入口走共享 <see cref="CompactRatingDragGesture"/> 三区；卡片长按仍按延迟预览处理
    /// （越过点按阈值前不点亮）。返回是否真的开始转发。
    /// </summary>
    /// <param name="source">发起入口（控件胶囊或胶片卡片）。</param>
    /// <param name="pointInSource">入口坐标中的触点。</param>
    /// <returns>已在弹窗星排上起手返回 true；弹窗未打开或为来源条目不转发。</returns>
    internal bool BeginExternal(UIView source, CGPoint pointInSource)
    {
        if (!IsOpen || TrackingRow is not { } row) return false;
        if (AnchorKind == RatingPopupAnchor.Control && Mode == RatingPopupMode.Selector)
        {
            var hostPoint = _host.ConvertPointFromView(pointInSource, source);
            var rowRect = row.ConvertRectToView(row.Bounds, _host);
            _compactGesture = new CompactRatingDragGesture(Math.Max(0, Target?.Rating ?? 0), row.Horizontal,
                AnchorRect, PanelFrame, new LayoutRect(rowRect.X, rowRect.Y, rowRect.Width, rowRect.Height),
                Direction);
            row.PrepareHaptic();
            _compactGesture.Begin((double)hostPoint.X, (double)hostPoint.Y);
            ApplyCompactState(_compactGesture);
            return true;
        }
        row.TrackBegan(row.ConvertPointFromView(pointInSource, source), deferPreview: true);
        return true;
    }

    /// <summary>入口手势移动：按弹窗宿主坐标里的取消带取星，手指不必移进面板。</summary>
    /// <param name="source">发起入口。</param>
    /// <param name="pointInSource">入口坐标中的触点。</param>
    internal void MoveExternal(UIView source, CGPoint pointInSource)
    {
        if (TrackingRow is not { } row) return;
        if (_compactGesture is { IsActive: true } compact)
        {
            var hostPoint = _host.ConvertPointFromView(pointInSource, source);
            int previousDisplay = compact.DisplayValue;
            compact.Move((double)hostPoint.X, (double)hostPoint.Y);
            ApplyCompactState(compact);
            if (RatingGestureFeedback.SelectionChanged(previousDisplay, compact.Preview)) row.SelectionHaptic();
            return;
        }
        var point = row.ConvertPointFromView(pointInSource, source);
        row.TrackMoved(point, IsInBand(row, _host.ConvertPointFromView(pointInSource, source)));
    }

    /// <summary>
    /// 入口手势抬手：按共享手势状态机提交或保持弹窗；越界离开（不写回）即收起弹窗。
    /// </summary>
    /// <param name="source">发起入口。</param>
    /// <param name="pointInSource">入口坐标中的触点。</param>
    /// <returns>结束语义与对应值。</returns>
    internal RatingGestureResult EndExternal(UIView source, CGPoint pointInSource)
    {
        if (TrackingRow is not { } row)
        {
            _compactGesture = null;
            Close();
            return new RatingGestureResult(RatingGestureOutcome.None, 0);
        }
        if (_compactGesture is { } compact)
        {
            _compactGesture = null;
            var hostPoint = _host.ConvertPointFromView(pointInSource, source);
            var result = compact.End((double)hostPoint.X, (double)hostPoint.Y);
            if (result.Outcome == RatingGestureOutcome.Commit)
            {
                row.ApplyCompactState(result.Value, null, null);
                row.Pending = true;
                row.CommitHaptic();
                CommitAsync(result.Value);
            }
            else
            {
                row.ApplyCompactState(null, null, null);
            }
            if (result.Outcome == RatingGestureOutcome.None) Close();
            return result;
        }
        var point = row.ConvertPointFromView(pointInSource, source);
        var ended = row.TrackEnded(point, IsInBand(row, _host.ConvertPointFromView(pointInSource, source)));
        if (ended.Outcome == RatingGestureOutcome.None) Close();
        return ended;
    }

    /// <summary>入口手势被系统打断：清掉预览并收起弹窗。</summary>
    internal void CancelExternal()
    {
        if (_compactGesture is not null)
        {
            _compactGesture.Cancel();
            _compactGesture = null;
            TrackingRow?.ApplyCompactState(null, null, null);
            Close();
            return;
        }
        TrackingRow?.TrackCancelled();
        Close();
    }

    /// <summary>把紧凑态三区手势的预览、放大槽与 hover 槽同步到弹窗星排。</summary>
    /// <param name="gesture">紧凑态手势。</param>
    private void ApplyCompactState(CompactRatingDragGesture gesture)
        => TrackingRow?.ApplyCompactState(gesture.Preview, gesture.ScaledSlot, gesture.DropHoverSlot);

    /// <summary>
    /// 入口手势的取消带：入口与弹窗交叉轴范围的并集两侧外扩取消阈值，主轴再限制在星排两端半格内。
    /// 坐标在弹窗宿主空间里计算，这样手指不必移进弹窗也能判断是否越界。
    /// </summary>
    /// <param name="row">弹窗内正在跟踪的星排。</param>
    /// <param name="pointInHost">宿主坐标中的触点。</param>
    /// <returns>是否仍可预览。</returns>
    private bool IsInBand(iOSRatingRow row, CGPoint pointInHost)
    {
        var rect = row.ConvertRectToView(row.Bounds, _host);
        return RatingControlGeometry.ExternalInBand((double)pointInHost.X, (double)pointInHost.Y, AnchorRect, PanelFrame,
            new LayoutRect(rect.X, rect.Y, rect.Width, rect.Height), row.Horizontal);
    }

    /// <summary>
    /// 重排后复检入口：入口离开窗口、自身或祖先隐藏、或矩形相对打开时移动超过半点即关闭，
    /// 避免面板停在一个已经消失的入口旁边。
    /// </summary>
    internal void RevalidateAnchor()
    {
        if (!IsOpen) return;
        if (AnchorView is not { } anchor || anchor.Window == null || _host.Window == null)
        {
            Close();
            return;
        }
        for (UIView? view = anchor; view != null && !ReferenceEquals(view, _host); view = view.Superview)
        {
            if (!view.Hidden) continue;
            Close();
            return;
        }
        var rect = RectOf(anchor);
        if (Math.Abs(rect.X - AnchorRect.X) > .5 || Math.Abs(rect.Y - AnchorRect.Y) > .5
            || Math.Abs(rect.Width - AnchorRect.Width) > .5 || Math.Abs(rect.Height - AnchorRect.Height) > .5)
            Close();
    }

    /// <summary>只在入口正是指定类型时关闭（列表滚动关卡片入口、控制栏滚动关控件入口）。</summary>
    /// <param name="kind">入口类型。</param>
    internal void CloseIfAnchoredTo(RatingPopupAnchor kind)
    {
        if (IsOpen && AnchorKind == kind) Close();
    }

    /// <summary>销毁：关闭并退订。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseImmediately();
    }

    /// <summary>
    /// 写回一次星级：写回期间忽略后续请求，完成后若弹窗还在就按模型真值重画
    /// （清掉待确认态）。成功且冲突解除时来源 VM 会自行关闭，弹窗随之收起。
    /// </summary>
    /// <param name="value">星级。</param>
    private async void CommitAsync(int value)
    {
        if (_busy || !IsOpen || Target is not { } target) return;
        bool closeNow = Mode != RatingPopupMode.Sources;
        if (closeNow)
        {
            // RATING-07：非冲突弹窗提交后立即收起，后台继续完成落盘，不阻挡用户继续切图或操作。
            var control = ControlEntry;
            control?.SetPreview(value);
            Close(preservePreview: true);
            try
            {
                await _commit(target, value);
            }
            catch (Exception exception)
            {
                control?.SetPreview(null);
                Logger.LogError(exception, "星级弹窗写回失败");
            }
            return;
        }
        _busy = true;
        try
        {
            await _commit(target, value);
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "星级弹窗写回失败");
        }
        finally
        {
            _busy = false;
        }
        if (IsOpen) Refresh();
    }

    /// <summary>来源条目变化：条目重建；来源 VM 收起（写入成功且冲突解除）即关闭弹窗。</summary>
    /// <param name="sender">事件源（来源 VM）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnSourcesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsOpen) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => OnSourcesChanged(sender, args));
            return;
        }
        if (args.PropertyName == nameof(RatingSourcesViewModel.Items))
        {
            Refresh();
            return;
        }
        if (args.PropertyName == nameof(RatingSourcesViewModel.IsOpen) && !_main.RatingSources.IsOpen) Close();
    }

    /// <summary>目标照片的评分/冲突/文件名/拍摄时间变化后按真值重画（封送到主线程）。</summary>
    /// <param name="sender">事件源（目标照片）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnTargetChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsOpen || !ReferenceEquals(sender, Target)) return;
        if (args.PropertyName is not (nameof(ImageFile.Rating) or nameof(ImageFile.HasRatingConflict)
            or nameof(ImageFile.RatingSources) or nameof(ImageFile.DisplayName) or nameof(ImageFile.PhotoDate))) return;
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => OnTargetChanged(sender, args));
            return;
        }
        Refresh();
    }

    /// <summary>按共享真值重建内容；星排正在手势中时跳过，避免把手指下的格子换掉。</summary>
    private void Refresh()
    {
        if (!IsOpen || _refreshing) return;
        if (_compactGesture != null || _rows.Any(row => row.IsTracking)) return;
        _refreshing = true;
        try
        {
            Build();
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>按当前形态与真值重建面板内容并重新落位。</summary>
    private void Build()
    {
        if (Target is not { } file) return;
        ClearContent();
        Panel ??= CreatePanel();
        if (Panel is not { } panel) return;
        var content = panel.ContentView;
        var bounds = EdgeBounds();
        Mode = RatingPopupLayout.ResolveMode(AnchorKind, file.HasRatingConflict);
        bool selector = Mode == RatingPopupMode.Selector;
        bool horizontal = !selector || _horizontalRow;
        var items = Mode == RatingPopupMode.Sources ? _main.RatingSources.Items : [];
        bool sources = items.Count > 0;
        string? time = sources || selector ? null : ShotTimeText.FormatShortShotTime(file.PhotoDate);
        double availableMain = horizontal ? bounds.Width : bounds.Height;
        double pitch = RatingPopupLayout.Pitch(availableMain, RatingPopupLayout.MainAxisInsets);

        panel.CornerConfiguration = selector
            ? UICornerConfiguration.CreateCapsule()
            : UICornerConfiguration.CreateUniformCorners(
                UICornerRadius.CreateFixed((nfloat)DesignTokens.RatingPopupCornerRadius));

        var entries = new List<RatingPopupEntryLayout>();
        if (selector)
        {
            entries.Add(RatingPopupLayout.Selector(pitch, horizontal));
        }
        else if (sources)
        {
            foreach (var item in items)
            {
                entries.Add(RatingPopupLayout.Source(Measure(item.Name, _nameFont), BadgeWidth(item.Kind),
                    Measure(item.Status, _metaFont), pitch));
            }
        }
        else
        {
            double timeWidth = time == null ? 0 : Measure(time, _metaFont);
            entries.Add(RatingPopupLayout.SingleRow(Measure(file.DisplayName, _nameFont), timeWidth, pitch));
        }

        for (int index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            double top = RatingPopupLayout.EntryTop(entries, index);
            double x = RatingPopupLayout.Padding;
            if (sources)
            {
                var item = items[index];
                AddName(content, item.Name, x + entry.Name.X, top + entry.Name.Y, entry.Name.Width);
                AddBadge(content, item.Kind, x + entry.Badge.X, top + entry.Badge.Y, entry.Badge.Width);
                AddStatus(content, item.Status, x + entry.Status.X, top + entry.Status.Y, entry.Status.Width);
                AddRow(content, entry, top, pitch, item.State.State == XmpRatingState.Rated ? item.State.Value ?? 0 : 0, true);
            }
            else
            {
                if (!selector) AddName(content, file.DisplayName, x + entry.Name.X, top + entry.Name.Y, entry.Name.Width);
                if (time != null && entry.Time.Width > 0) AddTime(content, time, x + entry.Time.X, top + entry.Time.Y, entry.Time.Width);
                AddRow(content, entry, top, pitch, Math.Max(0, file.Rating), false);
            }
            if (index < entries.Count - 1)
            {
                var divider = new UIView(new CGRect(x, RatingPopupLayout.DividerY(entries, index),
                    entry.Width, RatingPopupLayout.DividerHeight))
                {
                    BackgroundColor = UIColor.Separator,
                    UserInteractionEnabled = false,
                };
                content.AddSubview(divider);
                _dividers.Add(divider);
            }
        }

        var size = RatingPopupLayout.PanelSize(entries);
        PanelFrame = RatingControlGeometry.PlacePopup(AnchorRect, bounds, size.Width, size.Height, Direction,
            DesignTokens.RatingPopupGap);
        iOSViewGeometry.SetRectIfNeeded(panel, new CGRect(PanelFrame.X, PanelFrame.Y, PanelFrame.Width, PanelFrame.Height));
    }

    /// <summary>新建玻璃面板：系统玻璃材质与固定深色外观；材质由入场动效从无到有过渡。</summary>
    /// <returns>面板视图。</returns>
    private static UIVisualEffectView CreatePanel() => new((UIVisualEffect?)null)
    {
        OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark,
        ClipsToBounds = true,
        AccessibilityViewIsModal = true,
    };

    /// <summary>可放置边界：宿主安全区再内缩来源弹窗的贴边余量。</summary>
    /// <returns>边界矩形（宿主坐标）。</returns>
    private LayoutRect EdgeBounds()
    {
        var safe = _host.SafeAreaInsets;
        double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
        double width = Math.Max(1, (double)_host.Bounds.Width - (double)safe.Left - (double)safe.Right - edge * 2);
        double height = Math.Max(1, (double)_host.Bounds.Height - (double)safe.Top - (double)safe.Bottom - edge * 2);
        return new LayoutRect((double)safe.Left + edge, (double)safe.Top + edge, width, height);
    }

    /// <summary>入口在宿主坐标中的矩形（用完整 bounds，入口内部子视图位置不影响锚定）。</summary>
    /// <param name="view">入口视图。</param>
    /// <returns>宿主坐标矩形。</returns>
    private LayoutRect RectOf(UIView view)
    {
        var rect = view.ConvertRectToView(view.Bounds, _host);
        return new LayoutRect(rect.X, rect.Y, rect.Width, rect.Height);
    }

    /// <summary>文件名标签：中间省略、宽度已让出同行的时间或来源信息、在信息行带内垂直居中。</summary>
    private void AddName(UIView content, string text, double x, double y, double width)
    {
        var label = Label(text, _nameFont, UIColor.Label, UILineBreakMode.MiddleTruncation, UITextAlignment.Left);
        label.Frame = new CGRect(x, y + Vertically(_nameFont), Math.Max(0, width), _nameFont.LineHeight);
        _names.Add(label);
        content.AddSubview(label);
    }

    /// <summary>拍摄时间标签：尾部截断、在其矩形内右对齐。</summary>
    private void AddTime(UIView content, string text, double x, double y, double width)
    {
        var label = Label(text, _metaFont, UIColor.SecondaryLabel, UILineBreakMode.TailTruncation, UITextAlignment.Right);
        label.Frame = new CGRect(x, y + Vertically(_metaFont), width, _metaFont.LineHeight);
        _times.Add(label);
        content.AddSubview(label);
    }

    /// <summary>来源标签：系统四级填充底衬 + 圆角，内文尾部截断。</summary>
    private void AddBadge(UIView content, string kind, double x, double y, double width)
    {
        var badge = new UIView(new CGRect(x, y, width, RatingPopupLayout.InfoHeight))
        {
            BackgroundColor = UIColor.QuaternarySystemFill,
            UserInteractionEnabled = false,
        };
        badge.Layer.CornerRadius = (nfloat)DesignTokens.PopupRatingSourcesBadgeCornerRadius;
        double padding = DesignTokens.PopupRatingSourcesBadgePaddingX;
        var label = Label(kind, _metaFont, UIColor.SecondaryLabel, UILineBreakMode.TailTruncation, UITextAlignment.Left);
        label.Frame = new CGRect(padding, Vertically(_metaFont), Math.Max(0, width - padding * 2), _metaFont.LineHeight);
        badge.AddSubview(label);
        _badges.Add(badge);
        content.AddSubview(badge);
    }

    /// <summary>来源状态文本：尾部截断、右对齐。</summary>
    private void AddStatus(UIView content, string status, double x, double y, double width)
    {
        var label = Label(status, _metaFont, UIColor.SecondaryLabel, UILineBreakMode.TailTruncation, UITextAlignment.Right);
        label.Frame = new CGRect(x, y + Vertically(_metaFont), width, _metaFont.LineHeight);
        _statuses.Add(label);
        content.AddSubview(label);
    }

    /// <summary>条目星排：几何取共享排版结果，点值即整组写回。</summary>
    private void AddRow(UIView content, RatingPopupEntryLayout entry, double top, double pitch, int value, bool forceCommit)
    {
        var row = new iOSRatingRow(pitch, DesignTokens.RatingPopupGlyphFontSize, DesignTokens.RatingPopupClearGlyphFontSize)
        {
            Horizontal = entry.StarsHorizontal,
            Value = value,
            Conflict = false,
            ZeroOpensPopup = false,
            ForceCommit = forceCommit,
            Frame = new CGRect(RatingPopupLayout.Padding + entry.Stars.X, top + entry.Stars.Y,
                entry.Stars.Width, entry.Stars.Height),
        };
        row.Committed += committed => CommitAsync(committed);
        if (Mode == RatingPopupMode.Selector && AnchorKind == RatingPopupAnchor.Control)
            row.PreviewChanged += preview => ControlEntry?.SetPreview(preview);
        _rows.Add(row);
        content.AddSubview(row);
    }

    /// <summary>标签在信息行带内的垂直居中偏移。</summary>
    /// <param name="font">标签字体。</param>
    /// <returns>相对行带顶边的偏移。</returns>
    private static double Vertically(UIFont font)
        => (RatingPopupLayout.InfoHeight - (double)font.LineHeight) / 2;

    /// <summary>系统字体下的单行文本宽度（向上取整到整点）。</summary>
    /// <param name="text">文本。</param>
    /// <param name="font">字体。</param>
    /// <returns>宽度。</returns>
    private static double Measure(string? text, UIFont font)
        => string.IsNullOrEmpty(text)
            ? 0
            : Math.Ceiling(new NSString(text).GetSizeUsingAttributes(new UIStringAttributes { Font = font }).Width);

    /// <summary>来源标签总宽：文本实测宽度（向上取整）加两侧明确的内边距。</summary>
    /// <param name="kind">来源标签文本。</param>
    /// <returns>底衬宽度。</returns>
    private double BadgeWidth(string? kind)
        => Measure(kind, _metaFont) + DesignTokens.PopupRatingSourcesBadgePaddingX * 2;

    /// <summary>单行只读标签。</summary>
    private static UILabel Label(string? text, UIFont font, UIColor color, UILineBreakMode breakMode,
        UITextAlignment alignment) => new(CGRect.Empty)
    {
        Text = text,
        Font = font,
        TextColor = color,
        LineBreakMode = breakMode,
        TextAlignment = alignment,
        BackgroundColor = UIColor.Clear,
        UserInteractionEnabled = false,
        Lines = 1,
    };

    /// <summary>移除上一轮内容；面板实例保留（刷新时只换内容与几何，不碰材质与内容淡变状态）。</summary>
    private void ClearContent()
    {
        if (Panel is { } panel) DisposeSubviews(panel.ContentView);
        ClearLists();
    }

    /// <summary>清空条目引用（不触碰视图；退场期间子视图由 <see cref="RetirePanel"/> 释放）。</summary>
    private void ClearLists()
    {
        _names.Clear();
        _times.Clear();
        _badges.Clear();
        _statuses.Clear();
        _dividers.Clear();
        _rows.Clear();
    }

    /// <summary>逐个摘除并显式释放内容子视图（星排的 <c>Dispose</c> 会摘掉触感交互）。</summary>
    /// <param name="content">面板内容视图。</param>
    private static void DisposeSubviews(UIView content)
    {
        foreach (var subview in content.Subviews)
        {
            subview.RemoveFromSuperview();
            subview.Dispose();
        }
    }

    /// <summary>退场结束（或立即关闭）时释放旧面板：摘离子视图、释放内容与面板本体。</summary>
    /// <param name="closing">本次关闭持有的面板。</param>
    private void FinishClose(ClosingPanel closing)
    {
        if (closing.Panel is not { } panel) return;
        closing.Panel = null;
        if (ReferenceEquals(_closing, closing)) _closing = null;
        RetirePanel(panel);
    }

    /// <summary>摘除并释放一个已结束展示的面板；内容子视图先逐个释放，面板随后解绑。</summary>
    /// <param name="panel">要释放的面板。</param>
    private static void RetirePanel(UIVisualEffectView panel)
    {
        panel.Layer.RemoveAllAnimations();
        panel.RemoveFromSuperview();
        DisposeSubviews(panel.ContentView);
        panel.Dispose();
    }

    /// <summary>退订来源 VM 与目标照片。</summary>
    private void Unsubscribe()
    {
        _main.RatingSources.PropertyChanged -= OnSourcesChanged;
        if (Target is { } target) target.PropertyChanged -= OnTargetChanged;
    }

    /// <summary>移走全窗拦截层。</summary>
    private void RemoveCatcher()
    {
        _catcher?.RemoveFromSuperview();
        _catcher = null;
    }

    /// <summary>
    /// 入场：面板 alpha 恒为 1，玻璃材质从无到有、内容在 <c>ContentView</c> 内淡入，
    /// 普通动态效果另叠加入口方向的弹簧位移与缩放；减少动态效果时只淡变、不做缩放。
    /// </summary>
    /// <param name="panel">面板视图。</param>
    private void AnimateIn(UIVisualEffectView panel)
    {
        // UIVisualEffectView 与任何祖先的 alpha 小于 1 都会让系统材质失效或错渲，材质视图 alpha 必须保持 1。
        panel.Alpha = 1;
        var content = panel.ContentView;
        content.Alpha = 0;
        if (ReduceMotionProvider())
        {
            panel.Transform = CGAffineTransform.MakeIdentity();
            UIView.AnimateNotify(FadeDuration, 0, (nfloat)1, 0, UIViewAnimationOptions.BeginFromCurrentState,
                () =>
                {
                    panel.Effect = _glassEffect;
                    content.Alpha = 1;
                }, null);
            return;
        }
        double dx = (double)(AnchorRect.X + AnchorRect.Width / 2) - (double)panel.Center.X;
        double dy = (double)(AnchorRect.Y + AnchorRect.Height / 2) - (double)panel.Center.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (length > .5)
        {
            double shift = Math.Min(24, length * .25);
            dx = dx / length * shift;
            dy = dy / length * shift;
        }
        else
        {
            dx = dy = 0;
        }
        var transform = CGAffineTransform.MakeTranslation((nfloat)dx, (nfloat)dy);
        transform.Scale((nfloat).85f, (nfloat).85f);
        panel.Transform = transform;
        UIView.AnimateNotify(DesignTokens.MotionRatingPopupOpen / 1000.0, 0, (nfloat).82, 0,
            UIViewAnimationOptions.BeginFromCurrentState,
            () =>
            {
                panel.Effect = _glassEffect;
                content.Alpha = 1;
                panel.Transform = CGAffineTransform.MakeIdentity();
            }, null);
    }

    /// <summary>
    /// 退场：与入场反向——内容淡出、玻璃材质退回无，面板 alpha 仍恒为 1；
    /// 动画结束后释放面板，并在没有新的打开会话时把读屏焦点交还入口。
    /// </summary>
    /// <param name="closing">本次关闭持有的面板。</param>
    private void AnimateOut(ClosingPanel closing)
    {
        if (closing.Panel is not { } panel) return;
        bool reduce = ReduceMotionProvider();
        double duration = reduce ? FadeDuration : DesignTokens.MotionRatingPopupClose / 1000.0;
        var content = panel.ContentView;
        UIView.AnimateNotify(duration, 0, (nfloat)1, 0, UIViewAnimationOptions.BeginFromCurrentState,
            () =>
            {
                content.Alpha = 0;
                panel.Effect = null;
            },
            _ =>
            {
                // 退场期间没有重开或立即关闭时，这次关闭仍持有面板会话；否则焦点已属于新的入口/会话。
                bool current = ReferenceEquals(_closing, closing);
                FinishClose(closing);
                if (current && !_disposed) RestoreFocus();
            });
    }

    /// <summary>减少动态效果与退场通用的淡变时长（秒）。</summary>
    private const double FadeDuration = .15;

    /// <summary>打开后把读屏焦点移入面板：优先第一条星排（可调节元素），没有星排时取面板内容。</summary>
    /// <param name="panel">刚上屏的面板。</param>
    private void FocusOnOpen(UIVisualEffectView panel)
    {
        UIView element = _rows.Count > 0 ? _rows[0] : panel.ContentView;
        UIAccessibility.PostNotification(UIAccessibilityPostNotification.ScreenChanged, element);
    }

    /// <summary>关闭后把读屏焦点交还入口；入口不可用时不移动焦点（不落到已消失的旧入口）。</summary>
    private void RestoreFocus()
    {
        if (IsOpen || ResolveFocusTarget() is not { } target) return;
        UIAccessibility.PostNotification(UIAccessibilityPostNotification.ScreenChanged, target);
    }

    /// <summary>关闭后读屏应落回的入口：打开时由调用方明确给出，且仍在窗口内、祖先链可见。</summary>
    /// <returns>可访问入口；入口已失效时为 null。</returns>
    private UIView? ResolveFocusTarget()
    {
        if (_focusView is not { IsAccessibilityElement: true } target) return null;
        if (_host.Window == null || target.Window == null) return null;
        return target.IsDescendantOfView(_host) && IsVisibleInHost(target) ? target : null;
    }

    /// <summary>入口到宿主之间的祖先链是否都可见（含入口自身）。</summary>
    /// <param name="view">入口视图。</param>
    /// <returns>全部可见时为 true。</returns>
    private bool IsVisibleInHost(UIView view)
    {
        for (UIView? current = view; current != null; current = current.Superview)
        {
            if (current.Hidden || current.Alpha < .01 || current.AccessibilityElementsHidden) return false;
            if (ReferenceEquals(current, _host)) return true;
        }
        return false;
    }

    /// <summary>一次关闭持有的面板（动画结束或立即关闭时置空，保证只释放一次）。</summary>
    private sealed class ClosingPanel(UIVisualEffectView panel)
    {
        internal UIVisualEffectView? Panel { get; set; } = panel;
    }

    /// <summary>触点是否落在当前弹窗自身触发入口内（用于避免同一次点击关完弹窗后立即重开）。</summary>
    private bool IsPointInAnchor(CGPoint point, UIView inView)
    {
        if (AnchorView is not { } anchor || anchor.Window == null) return false;
        var local = anchor.ConvertPointFromView(point, inView);
        return anchor.Bounds.Contains(local);
    }

    /// <summary>窗口内失焦监听层：点面板外（非自身入口）立即关闭并透传该次点击到底层控件；点自身入口只关闭不重开。</summary>
    private sealed class DismissCatcher(iOSRatingPopup owner) : UIView
    {
        public override UIView? HitTest(CGPoint point, UIEvent? uievent)
        {
            if (uievent?.Type != UIEventType.Touches || !owner.IsOpen) return null;
            if (owner.IsPointInAnchor(point, this)) return this;
            owner.Close();
            return null;
        }

        /// <summary>点按自身入口：关闭弹窗并消费本次触摸，防止立即重开。</summary>
        public override void TouchesBegan(NSSet touches, UIEvent? evt) => owner.Close();
    }
}
