using System;
using System.Collections.Generic;
using Android.Animation;
using Android.App;
using Android.Graphics;
using Android.Provider;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using PhotoViewer.Android.Backdrop;

namespace PhotoViewer.Android.Native;

/// <summary>
/// 主窗口内的弹层宿主（MENU-03@android / FILTER-08@android / RATING-04@android）：
/// 根视图最上层的全窗透明拦截层，内含一个按窗口像素矩形落位的面板。
/// </summary>
/// <remarks>
/// <para>
/// 拦截层铺满整个窗口并消费面板外的按下与抬起：点面板外只关闭弹层，该次触摸不穿透到照片、栏位或玻璃按钮。
/// 面板内容是既有真实行视图（菜单行、筛选行、弹窗星排），不复制业务、不改几何与滚动。
/// </para>
/// <para>
/// 打开时把根视图其余子视图对读屏隐藏（<c>NoHideDescendants</c>）并阻断其键盘焦点，
/// 焦点移入面板；关闭时恢复背景，键盘模式下把焦点还给仍然有效的入口。背景隔离与面板形状都由本宿主承担。
/// </para>
/// <para>
/// 出入场只做淡入淡出，时长取系统 <c>config_shortAnimTime</c>；<c>animator_duration_scale</c> 为 0 时直接到位。
/// 面板表面默认画正式色层；接入屏幕层玻璃配方时把 <see cref="Backdrop"/> 指向屏幕层取样源，
/// 并把 <see cref="Surface"/> 设为 <see cref="AndroidGlassPopupMaterial"/>（每个弹层面板各一份）。
/// </para>
/// </remarks>
internal sealed class AndroidGlassPopupLayer : FrameLayout
{
    private const float DimmedParentAlpha = 0.52f;

    private readonly PanelView _panel;
    private readonly PanelView _subPanel;
    private readonly List<HiddenChild> _hidden = [];
    private readonly int[] _location = new int[2];
    private AndroidGlassPopupSession? _session;
    private AndroidGlassPopupSession? _closing;
    private AndroidGlassPopupSession? _subSession;
    private AndroidGlassPopupSession? _subClosing;
    private ValueAnimator? _animator;
    private ValueAnimator? _subAnimator;
    private bool _swallowOwnEntryGesture;
    private bool _swallowSubDismissGesture;
    private bool _disposed;

    /// <summary>建立铺满窗口的弹层宿主；未打开时不可见、不拦截触摸。</summary>
    /// <param name="activity">宿主 Activity。</param>
    public AndroidGlassPopupLayer(Activity activity) : base(activity)
    {
        SetWillNotDraw(true);
        Visibility = ViewStates.Gone;
        Clickable = true;
        Focusable = true;
        FocusableInTouchMode = true;
        DescendantFocusability = DescendantFocusability.AfterDescendants;
        _panel = CreatePanel(activity, isSubmenu: false);
        _subPanel = CreatePanel(activity, isSubmenu: true);
        AddView(_panel, new LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent));
        AddView(_subPanel, new LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent));
    }

    private static PanelView CreatePanel(Activity activity, bool isSubmenu)
    {
        var panel = new PanelView(activity, isSubmenu)
        {
            Visibility = ViewStates.Gone,
            Clickable = true,
            Focusable = true,
            FocusableInTouchMode = true,
        };
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) panel.DefaultFocusHighlightEnabled = false;
        panel.SetWillNotDraw(false);
        return panel;
    }

    private IBackdrop? _backdrop;
    private IGlassPopupSurface? _surface;
    private IGlassPopupSurface? _subSurface;

    /// <summary>
    /// 屏幕层取样源；为空表示只画正式色层，不取样（API 24–30 口径）。
    /// 弹层本身位于该取样层之外，满足「玻璃元素不得在自取样子树内」的取样规则；
    /// 取样源由调用方持有与释放，宿主只读取。
    /// </summary>
    internal IBackdrop? Backdrop
    {
        get => _backdrop;
        set
        {
            _backdrop = value;
            _panel.Invalidate();
            _subPanel.Invalidate();
        }
    }

    /// <summary>
    /// 面板表面材质；为空时宿主自画正式色层。宿主接管所有权：
    /// 替换时释放上一份 <see cref="IDisposable"/> 材质，宿主释放时释放当前材质。
    /// </summary>
    internal IGlassPopupSurface? Surface
    {
        get => _surface;
        set
        {
            if (ReferenceEquals(_surface, value)) return;
            if (_disposed)
            {
                if (value is IDisposable late) late.Dispose();
                return;
            }
            var previous = _surface;
            _surface = value;
            if (previous is IDisposable disposable) disposable.Dispose();
            _panel.Invalidate();
        }
    }

    /// <summary>二级叠加菜单面板的独立表面材质；宿主接管所有权。</summary>
    internal IGlassPopupSurface? SubSurface
    {
        get => _subSurface;
        set
        {
            if (ReferenceEquals(_subSurface, value)) return;
            if (_disposed)
            {
                if (value is IDisposable late) late.Dispose();
                return;
            }
            var previous = _subSurface;
            _subSurface = value;
            if (previous is IDisposable disposable) disposable.Dispose();
            _subPanel.Invalidate();
        }
    }

    /// <summary>
    /// 屏幕层子树失效时标记正在呈现的面板，按绘制顺序取样同一次遍历的屏幕层。
    /// </summary>
    internal void InvalidateSurface()
    {
        if (_disposed || (_session == null && _closing == null)) return;
        _panel.Invalidate();
        if (_subSession != null || _subClosing != null) _subPanel.Invalidate();
    }

    /// <summary>当前是否有逻辑上打开的弹层（淡出期间已算关闭）。</summary>
    internal bool IsOpen => _session is { IsOpen: true };

    /// <summary>当前是否有原位叠加的二级菜单处于打开态。</summary>
    internal bool IsSubmenuOpen => _subSession is { IsOpen: true };

    internal AndroidInsets MenuSafeInsets { get; set; }

    /// <summary>当前打开的弹层实例（验收读取；关闭后为空）。</summary>
    internal AndroidGlassPopupSession? SessionForChecks => _session;

    /// <summary>当前打开的二级叠加弹层实例（验收读取；关闭后为空）。</summary>
    internal AndroidGlassPopupSession? SubSessionForChecks => _subSession;

    /// <summary>本机是否开启减少动态效果（系统动画时长缩放为 0）。</summary>
    internal bool ReduceMotionForChecks => ReduceMotion(Context);

    /// <summary>系统 <c>config_shortAnimTime</c>（毫秒，验收读取）。</summary>
    internal int ShortAnimTimeForChecks => ShortAnimTime();

    /// <summary>把屏幕像素矩形换成弹层坐标（弹层铺满窗口且位于根视图原点）。</summary>
    /// <param name="screen">屏幕矩形。</param>
    /// <returns>窗口矩形。</returns>
    internal Rect ToWindow(Rect screen)
    {
        GetLocationOnScreen(_location);
        return new Rect(screen.Left - _location[0], screen.Top - _location[1],
            screen.Right - _location[0], screen.Bottom - _location[1]);
    }

    /// <summary>打开一个窗口内面板；已有弹层会立即收起后再显示新面板。</summary>
    /// <param name="request">内容、窗口矩形与色层参数。</param>
    /// <returns>打开的弹层实例；宿主尚未布局时返回空。</returns>
    internal AndroidGlassPopupSession? Show(AndroidGlassPopupRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || Width < 1 || Height < 1) return null;
        FinishClosing();
        if (_session != null) Close(_session, immediate: true);

        var session = new AndroidGlassPopupSession(request, _panel);
        _session = session;
        _swallowOwnEntryGesture = false;
        _swallowSubDismissGesture = false;
        _panel.Alpha = 1f;
        SetPanelContentAlpha(_panel, 1f);
        _panel.ImportantForAccessibility = ImportantForAccessibility.Auto;
        _panel.DescendantFocusability = DescendantFocusability.AfterDescendants;
        _panel.Clickable = true;
        _panel.Bind(request);
        Visibility = ViewStates.Visible;
        HideBackground();
        LayoutPanel(_panel, request.Frame);
        Alpha = ReduceMotion(Context) ? 1f : 0f;
        if (Alpha < 1f) Animate(1f, null);
        ViewCompat.SetAccessibilityPaneTitle(_panel, request.PaneTitle);
        FocusFirst(_panel);
        return session;
    }

    /// <summary>
    /// MENU-09@android：在保持一级菜单打开并轻微压暗的前提下，将二级菜单直接叠加在原入口处展开；
    /// 点击二级顶行或一级背景区域收起二级菜单回到一级，点击两层外部关闭整个菜单。
    /// </summary>
    internal AndroidGlassPopupSession? ShowSubmenu(AndroidGlassPopupRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || _session is not { IsOpen: true }) return null;
        FinishClosingSubmenu();
        if (_subSession != null) CloseSubmenu(_subSession, immediate: true);

        var sub = new AndroidGlassPopupSession(request, _subPanel);
        _subSession = sub;
        _swallowSubDismissGesture = false;
        _panel.ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
        _panel.DescendantFocusability = DescendantFocusability.BlockDescendants;
        _subPanel.Clickable = true;
        _subPanel.Bind(request);
        LayoutPanel(_subPanel, request.Frame);
        _subPanel.PivotX = request.Frame.Width() * 0.5f;
        _subPanel.PivotY = 0f;
        if (ReduceMotion(Context))
        {
            SetPanelContentAlpha(_panel, DimmedParentAlpha);
            _subPanel.Alpha = 1f;
            _subPanel.ScaleY = 1f;
        }
        else
        {
            _subPanel.Alpha = 0f;
            _subPanel.ScaleY = 0.92f;
            AnimateSubmenu(opening: true, null);
        }
        ViewCompat.SetAccessibilityPaneTitle(_subPanel, request.PaneTitle);
        FocusFirst(_subPanel);
        return sub;
    }

    /// <summary>收起二级叠加菜单并恢复一级菜单状态。</summary>
    internal bool DismissSubmenu(bool immediate = false)
    {
        var sub = _subSession;
        if (sub == null || !sub.IsOpen) return false;
        CloseSubmenu(sub, immediate);
        return true;
    }

    /// <summary>更新已打开面板的位置或尺寸（行状态与实例保持不变）。</summary>
    /// <param name="session">仍打开的弹层实例。</param>
    /// <param name="frame">新的窗口像素矩形。</param>
    /// <param name="cornerRadiusDp">面板形状变化时的新圆角（dp）。</param>
    /// <returns>更新生效返回 true。</returns>
    internal bool Update(AndroidGlassPopupSession session, Rect frame, double? cornerRadiusDp = null)
    {
        if (!ReferenceEquals(session, _session) || !session.IsOpen) return false;
        session.Frame = new Rect(frame);
        if (cornerRadiusDp is { } radius) _panel.SetCornerRadius((float)radius);
        LayoutPanel(_panel, frame);
        return true;
    }

    /// <summary>关闭指定弹层；逻辑关闭立即生效，视觉淡出随后结束。</summary>
    /// <param name="session">要关闭的实例；为空或已关闭返回 false。</param>
    /// <returns>确实关闭了返回 true。</returns>
    internal bool Dismiss(AndroidGlassPopupSession? session)
    {
        if (session == null || !ReferenceEquals(session, _session) || !session.IsOpen) return false;
        Close(session, immediate: false);
        return true;
    }

    /// <summary>关闭当前弹层（返回键与各入口统一调用）。</summary>
    /// <returns>确实关闭了返回 true。</returns>
    internal bool Dismiss()
    {
        var session = _session;
        return session != null && Dismiss(session);
    }

    /// <summary>立即结束淡出（根视图释放或打开新弹层前使用）。</summary>
    internal void FinishClosing()
    {
        CancelAnimation();
        FinishClosingSubmenu();
        if (_closing == null) return;
        _panel.RemoveAllViews();
        _panel.Visibility = ViewStates.Gone;
        _panel.Alpha = 1f;
        _closing = null;
        Visibility = ViewStates.Gone;
        Alpha = 1f;
        _surface?.OnHidden();
    }

    private void FinishClosingSubmenu()
    {
        CancelSubAnimation();
        if (_subClosing == null) return;
        _subPanel.RemoveAllViews();
        _subPanel.Visibility = ViewStates.Gone;
        _subPanel.Alpha = 1f;
        _subPanel.ScaleY = 1f;
        _subClosing = null;
        _subSurface?.OnHidden();
    }

    /// <summary>
    /// SHELL-12 / MENU-03 / MENU-09 / RATING-07：
    /// 二级叠加菜单打开时，点二级面板外但仍在一级面板内则只收起二级并消费该手势；
    /// 点两层面板外（非自身入口）立即关闭整个弹层并将该次点击透传给下方控件；
    /// 点当前弹层自身入口只关闭并消费本次手势，避免同一次点击关完后立即重开。淡出期间不拦任何触摸。
    /// </summary>
    /// <param name="e">触摸事件。</param>
    /// <returns>是否由弹层消费。</returns>
    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        if (_swallowOwnEntryGesture)
        {
            if (e.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
                _swallowOwnEntryGesture = false;
            return true;
        }
        if (_swallowSubDismissGesture)
        {
            if (e.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
                _swallowSubDismissGesture = false;
            return true;
        }
        if (_session is not { IsOpen: true } session) return false;
        if (_subSession is { IsOpen: true })
        {
            if (IsInside(_subPanel, e)) return base.DispatchTouchEvent(e);
            if (IsInside(_panel, e))
            {
                if (e.ActionMasked == MotionEventActions.Down)
                {
                    DismissSubmenu();
                    _swallowSubDismissGesture = true;
                }
                return true;
            }
        }
        else if (IsInside(_panel, e))
        {
            return base.DispatchTouchEvent(e);
        }
        if (e.ActionMasked == MotionEventActions.Down)
        {
            bool onOwnEntry = IsOnEntry(session.Entry, e);
            Dismiss();
            if (onOwnEntry)
            {
                _swallowOwnEntryGesture = true;
                return true;
            }
        }
        return false;
    }

    private static bool IsInside(View panel, MotionEvent e)
    {
        if (panel.Visibility != ViewStates.Visible) return false;
        float x = e.GetX(), y = e.GetY();
        return x >= panel.Left && x <= panel.Right && y >= panel.Top && y <= panel.Bottom;
    }

    private bool IsOnEntry(View? entry, MotionEvent e)
    {
        if (entry == null || !entry.IsAttachedToWindow || !entry.IsShown || entry.Width <= 0 || entry.Height <= 0)
            return false;
        var entryPos = new int[2];
        entry.GetLocationOnScreen(entryPos);
        GetLocationOnScreen(_location);
        float screenX = _location[0] + e.GetX();
        float screenY = _location[1] + e.GetY();
        return screenX >= entryPos[0] && screenX <= entryPos[0] + entry.Width
            && screenY >= entryPos[1] && screenY <= entryPos[1] + entry.Height;
    }

    /// <summary>面板外触摸已在 <see cref="DispatchTouchEvent"/> 透传，本层自身不再消费。</summary>
    public override bool OnTouchEvent(MotionEvent? e) => false;

    /// <summary>打开期间交由面板内容正常处理，关闭/淡出期间不拦触摸。</summary>
    public override bool OnInterceptTouchEvent(MotionEvent? e) => false;

    /// <summary>面板内焦点不越出面板：背景已阻断，键盘导航留在弹层内。</summary>
    /// <param name="focused">当前焦点视图。</param>
    /// <param name="direction">方向。</param>
    /// <returns>面板内的下一个焦点；无则 null。</returns>
    public override View? FocusSearch(View? focused, FocusSearchDirection direction)
    {
        var next = base.FocusSearch(focused, direction);
        if (next == null) return null;
        var active = IsSubmenuOpen ? _subPanel : _panel;
        return ReferenceEquals(next, active) || IsDescendant(active, next) ? next : null;
    }

    /// <summary>Esc 由弹层消费：二级叠加打开时先收二级，再关一级；其余按键照常交给面板内容。</summary>
    /// <param name="e">按键事件。</param>
    /// <returns>是否消费。</returns>
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e == null || e.KeyCode != Keycode.Escape) return base.DispatchKeyEvent(e);
        if (e.Action == KeyEventActions.Up)
        {
            if (IsSubmenuOpen) DismissSubmenu();
            else Dismiss();
        }
        return true;
    }

    /// <summary>弹层铺满窗口；面板按自身窗口矩形精确测量。</summary>
    /// <param name="widthMeasureSpec">宽约束。</param>
    /// <param name="heightMeasureSpec">高约束。</param>
    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        SetMeasuredDimension(MeasureSpec.GetSize(widthMeasureSpec), MeasureSpec.GetSize(heightMeasureSpec));
        var session = _session ?? _closing;
        if (session != null) MeasurePanel(_panel, session.Frame);
        var sub = _subSession ?? _subClosing;
        if (sub != null) MeasurePanel(_subPanel, sub.Frame);
    }

    /// <summary>把面板摆到窗口矩形上。</summary>
    /// <param name="changed">布局是否变化。</param>
    /// <param name="l">左。</param>
    /// <param name="t">上。</param>
    /// <param name="r">右。</param>
    /// <param name="b">下。</param>
    protected override void OnLayout(bool changed, int l, int t, int r, int b)
    {
        var session = _session ?? _closing;
        if (session != null)
        {
            var frame = session.Frame;
            _panel.Layout(frame.Left, frame.Top, frame.Left + Math.Max(0, frame.Width()),
                frame.Top + Math.Max(0, frame.Height()));
        }
        var sub = _subSession ?? _subClosing;
        if (sub != null)
        {
            var frame = sub.Frame;
            _subPanel.Layout(frame.Left, frame.Top, frame.Left + Math.Max(0, frame.Width()),
                frame.Top + Math.Max(0, frame.Height()));
        }
    }

    /// <summary>释放动画、弹层与读屏隐藏登记。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            CancelAnimation();
            CancelSubAnimation();
            var sub = _subSession;
            _subSession = null;
            if (sub != null)
            {
                sub.IsOpen = false;
                sub.OnClosed?.Invoke();
            }
            var session = _session;
            _session = null;
            if (session != null)
            {
                session.IsOpen = false;
                session.OnClosed?.Invoke();
            }
            RestoreBackground();
            FinishClosing();
            DisposeSurface();
        }
        base.Dispose(disposing);
    }

    private void Close(AndroidGlassPopupSession session, bool immediate)
    {
        if (_subSession != null) CloseSubmenu(_subSession, immediate: true);
        _session = null;
        session.IsOpen = false;
        _closing = session;
        _panel.Clickable = false;
        RestoreBackground();
        RestoreFocus(session.Entry);
        // 回调只清空调用方状态；放在恢复背景之后，重入打开新弹层也不会被旧面板的淡出牵连。
        session.OnClosed?.Invoke();
        if (!ReferenceEquals(_closing, session)) return;
        if (immediate || ReduceMotion(Context))
        {
            FinishClosing();
            return;
        }
        Animate(0f, FinishClosing);
    }

    private void CloseSubmenu(AndroidGlassPopupSession sub, bool immediate)
    {
        _subSession = null;
        sub.IsOpen = false;
        _subClosing = sub;
        _subPanel.Clickable = false;
        _panel.ImportantForAccessibility = ImportantForAccessibility.Auto;
        _panel.DescendantFocusability = DescendantFocusability.AfterDescendants;
        if (_session is { IsOpen: true }) RestoreFocus(sub.Entry);
        sub.OnClosed?.Invoke();
        if (!ReferenceEquals(_subClosing, sub)) return;
        if (immediate || ReduceMotion(Context))
        {
            SetPanelContentAlpha(_panel, 1f);
            FinishClosingSubmenu();
            return;
        }
        AnimateSubmenu(opening: false, FinishClosingSubmenu);
    }

    private void DisposeSurface()
    {
        var surface = _surface;
        _surface = null;
        if (surface is IDisposable disposable) disposable.Dispose();
        var subSurface = _subSurface;
        _subSurface = null;
        if (subSurface is IDisposable subDisposable) subDisposable.Dispose();
    }

    private void Animate(float target, Action? completed)
    {
        CancelAnimation();
        var animator = ValueAnimator.OfFloat(Alpha, target)!;
        animator.SetDuration(Math.Max(1, ShortAnimTime()));
        animator.Update += (_, args) => Alpha = (float)(args.Animation?.AnimatedValue ?? target);
        animator.AnimationEnd += (_, _) =>
        {
            if (!ReferenceEquals(_animator, animator)) return;
            _animator = null;
            completed?.Invoke();
        };
        _animator = animator;
        animator.Start();
    }

    private void AnimateSubmenu(bool opening, Action? completed)
    {
        CancelSubAnimation();
        float start = opening ? 0f : 1f;
        float end = opening ? 1f : 0f;
        var animator = ValueAnimator.OfFloat(start, end)!;
        animator.SetDuration(Math.Max(1, ShortAnimTime()));
        animator.Update += (_, args) =>
        {
            float t = (float)(args.Animation?.AnimatedValue ?? end);
            _subPanel.Alpha = t;
            _subPanel.ScaleY = 0.92f + 0.08f * t;
            if (_session is { IsOpen: true })
                SetPanelContentAlpha(_panel, 1f - (1f - DimmedParentAlpha) * t);
        };
        animator.AnimationEnd += (_, _) =>
        {
            if (!ReferenceEquals(_subAnimator, animator)) return;
            _subAnimator = null;
            if (_session is { IsOpen: true })
                SetPanelContentAlpha(_panel, opening ? DimmedParentAlpha : 1f);
            completed?.Invoke();
        };
        _subAnimator = animator;
        animator.Start();
    }

    private static void SetPanelContentAlpha(PanelView panel, float alpha)
    {
        for (int i = 0; i < panel.ChildCount; i++)
            if (panel.GetChildAt(i) is { } child) child.Alpha = alpha;
    }

    private void CancelAnimation()
    {
        var animator = _animator;
        _animator = null;
        animator?.Cancel();
        animator?.Dispose();
    }

    private void CancelSubAnimation()
    {
        var animator = _subAnimator;
        _subAnimator = null;
        animator?.Cancel();
        animator?.Dispose();
    }

    private void LayoutPanel(PanelView panel, Rect frame)
    {
        MeasurePanel(panel, frame);
        panel.Layout(frame.Left, frame.Top, frame.Left + Math.Max(0, frame.Width()),
            frame.Top + Math.Max(0, frame.Height()));
        RequestLayout();
    }

    private static void MeasurePanel(PanelView panel, Rect frame)
    {
        panel.Measure(MeasureSpec.MakeMeasureSpec(Math.Max(0, frame.Width()), MeasureSpecMode.Exactly),
            MeasureSpec.MakeMeasureSpec(Math.Max(0, frame.Height()), MeasureSpecMode.Exactly));
    }

    private void FocusFirst(PanelView panel)
    {
        // RequestFocusFromTouch exits touch mode. In touch mode only the panel holds input focus:
        // making clickable rows focusable in touch mode can consume their first tap to take focus.
        var first = IsInTouchMode ? null : FirstFocusable(panel);
        if (first?.RequestFocus() != true) panel.RequestFocus();
    }

    private static View? FirstFocusable(View view)
    {
        if (view.Visibility != ViewStates.Visible || !view.Enabled) return null;
        if (view is ViewGroup group)
        {
            for (int index = 0; index < group.ChildCount; index++)
            {
                if (group.GetChildAt(index) is not { } child) continue;
                if (FirstFocusable(child) is { } found) return found;
            }
        }
        return view.Focusable && view.Width > 0 && view.Height > 0 ? view : null;
    }

    private static bool IsDescendant(ViewGroup ancestor, View view)
    {
        for (var parent = view.Parent; parent != null; parent = parent.Parent)
            if (ReferenceEquals(parent, ancestor)) return true;
        return false;
    }

    private void HideBackground()
    {
        if (Parent is not ViewGroup root) return;
        for (int index = 0; index < root.ChildCount; index++)
        {
            if (root.GetChildAt(index) is not { } child || ReferenceEquals(child, this)) continue;
            var focus = child is ViewGroup group ? group.DescendantFocusability : (DescendantFocusability?)null;
            _hidden.Add(new HiddenChild(child, child.ImportantForAccessibility, focus,
                child.Focusable, child.FocusableInTouchMode));
            child.ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
            if (child is ViewGroup blockable) blockable.DescendantFocusability = DescendantFocusability.BlockDescendants;
            child.Focusable = false;
            child.FocusableInTouchMode = false;
        }
    }

    private void RestoreBackground()
    {
        foreach (var hidden in _hidden)
        {
            hidden.Child.ImportantForAccessibility = hidden.Accessibility;
            if (hidden.Focus is { } focus && hidden.Child is ViewGroup group) group.DescendantFocusability = focus;
            hidden.Child.Focusable = hidden.Focusable;
            hidden.Child.FocusableInTouchMode = hidden.FocusableInTouchMode;
        }
        _hidden.Clear();
    }

    private static void RestoreFocus(View? entry)
    {
        if (entry == null || !entry.IsAttachedToWindow || !entry.IsShown || entry.IsInTouchMode) return;
        entry.RequestFocus();
    }

    private int ShortAnimTime() => Resources?.GetInteger(global::Android.Resource.Integer.ConfigShortAnimTime) ?? 150;

    private static bool ReduceMotion(global::Android.Content.Context? context)
    {
        if (context?.ContentResolver == null) return false;
        try
        {
            return Settings.Global.GetFloat(context.ContentResolver, Settings.Global.AnimatorDurationScale, 1f) == 0f;
        }
        catch
        {
            return false;
        }
    }

    private readonly record struct HiddenChild(View Child, ImportantForAccessibility Accessibility,
        DescendantFocusability? Focus, bool Focusable, bool FocusableInTouchMode);

    /// <summary>
    /// 面板容器：按 G2 连续曲率裁切内容并画正式色层；接入 <see cref="IGlassPopupSurface"/> 后
    /// 表面改由材质绘制，裁切轮廓与材质轮廓仍取同一圆角与尺寸。
    /// </summary>
    private sealed class PanelView : FrameLayout
    {
        private readonly bool _isSubmenu;
        private readonly int[] _location = new int[2];
        private readonly Paint _paint = new(PaintFlags.AntiAlias);
        private readonly BackdropShapeOutline _outline;
        private readonly BackdropShapeOutlineProvider _outlineProvider;
        private BackdropRoundedRectangle _shape;
        private float _cornerRadiusDp = float.NaN;
        private GlassPopupAppearance _appearance;
        private Color _fill;
        private Color _border;
        private float _borderWidth;
        private float _density = 1f;
        private bool _disposed;

        public PanelView(global::Android.Content.Context context, bool isSubmenu) : base(context)
        {
            _isSubmenu = isSubmenu;
            _shape = new BackdropRoundedRectangle(0f, BackdropCornerStyle.Continuous);
            _outline = new BackdropShapeOutline(_shape);
            _outlineProvider = new BackdropShapeOutlineProvider(_shape);
            ClipToOutline = true;
            OutlineProvider = _outlineProvider;
        }

        private IGlassPopupSurface? ActiveSurface => _isSubmenu ? Layer?.SubSurface : Layer?.Surface;

        /// <summary>圆角半径（px）。</summary>
        internal float RadiusPx { get; private set; }

        internal void Bind(AndroidGlassPopupRequest request)
        {
            RemoveAllViews();
            if (request.Content.Parent is ViewGroup old) old.RemoveView(request.Content);
            AddView(request.Content, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
            _appearance = request.Appearance;
            _fill = request.Fill;
            _border = request.Border;
            _density = Resources?.DisplayMetrics?.Density ?? 1f;
            _borderWidth = (float)(request.BorderWidthDp * _density);
            SetCornerRadius((float)request.CornerRadiusDp);
            Visibility = ViewStates.Visible;
        }

        internal void SetCornerRadius(float cornerRadiusDp)
        {
            RadiusPx = cornerRadiusDp * _density;
            if (float.IsNaN(_cornerRadiusDp) || MathF.Abs(cornerRadiusDp - _cornerRadiusDp) > 0.001f)
            {
                _cornerRadiusDp = cornerRadiusDp;
                _shape = new BackdropRoundedRectangle(cornerRadiusDp, BackdropCornerStyle.Continuous);
                _outline.Shape = _shape;
                _outlineProvider.Shape = _shape;
            }
            _outline.Invalidate();
            InvalidateOutline();
            Invalidate();
        }

        protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged(w, h, oldw, oldh);
            InvalidateOutline();
        }

        public override bool DispatchTouchEvent(MotionEvent? e)
        {
            if (_appearance == GlassPopupAppearance.Menu)
                ActiveSurface?.OnTouchEvent(e);
            return base.DispatchTouchEvent(e);
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            if (Width < 1 || Height < 1) return;
            _outline.Update(Width, Height, _density);
            var surface = ActiveSurface;
            if (surface != null)
            {
                var context = new GlassPopupSurfaceContext(this, canvas, Layer?.Backdrop,
                    BackdropDrawContext.ForView(this, _location), Width, Height, _cornerRadiusDp, RadiusPx, _density,
                    _fill, _border, _borderWidth, _appearance);
                surface.Draw(context);
                return;
            }
            DrawColorLayer(canvas);
        }

        private AndroidGlassPopupLayer? Layer => Parent as AndroidGlassPopupLayer;

        private void DrawColorLayer(Canvas canvas)
        {
            int save = canvas.Save();
            try
            {
                canvas.ClipPath(_outline.Path);
                _paint.SetStyle(Paint.Style.Fill);
                _paint.Color = _fill;
                canvas.DrawPath(_outline.Path, _paint);
                if (_borderWidth <= 0 || _border.A == 0) return;
                // 轮廓裁切保证线宽只有内侧一半可见，按两倍线宽描边即得配方线宽。
                _paint.SetStyle(Paint.Style.Stroke);
                _paint.StrokeWidth = MathF.Max(1f, _borderWidth * 2f);
                _paint.Color = _border;
                canvas.DrawPath(_outline.Path, _paint);
            }
            finally
            {
                canvas.RestoreToCount(save);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _outline.Path.Dispose();
                _outlineProvider.Dispose();
                _paint.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>一次窗口内弹层的请求（窗口像素矩形 + 正式色层参数 + 入口）。</summary>
internal sealed class AndroidGlassPopupRequest
{
    /// <summary>建立请求。</summary>
    /// <param name="content">既有真实内容视图。</param>
    /// <param name="frame">窗口像素矩形。</param>
    /// <param name="cornerRadiusDp">圆角（dp）。</param>
    /// <param name="fill">正式色层填充。</param>
    /// <param name="border">正式色层描边。</param>
    /// <param name="borderWidthDp">描边线宽（dp）。</param>
    /// <param name="paneTitle">读屏面板标题。</param>
    /// <param name="entry">关闭后归还焦点的入口。</param>
    /// <param name="onClosed">逻辑关闭回调（清空调用方持有的弹层状态）。</param>
    public AndroidGlassPopupRequest(View content, Rect frame, double cornerRadiusDp,
        Color fill, Color border, double borderWidthDp, string paneTitle, View? entry, Action? onClosed,
        GlassPopupAppearance appearance = GlassPopupAppearance.Default)
    {
        Content = content;
        Frame = frame;
        CornerRadiusDp = cornerRadiusDp;
        Fill = fill;
        Border = border;
        BorderWidthDp = borderWidthDp;
        PaneTitle = paneTitle;
        Appearance = appearance;
        Entry = entry;
        OnClosed = onClosed;
    }

    internal View Content { get; }
    internal Rect Frame { get; }
    internal double CornerRadiusDp { get; }
    internal Color Fill { get; }
    internal Color Border { get; }
    internal double BorderWidthDp { get; }
    internal string PaneTitle { get; }
    internal GlassPopupAppearance Appearance { get; }
    internal View? Entry { get; }
    internal Action? OnClosed { get; }
}

/// <summary>已打开弹层的实例：内容视图与当前窗口矩形在存活期间保持不变。</summary>
internal sealed class AndroidGlassPopupSession
{
    internal AndroidGlassPopupSession(AndroidGlassPopupRequest request, View panel)
    {
        Content = request.Content;
        Panel = panel;
        Entry = request.Entry;
        OnClosed = request.OnClosed;
        Frame = new Rect(request.Frame);
    }

    internal View Content { get; }
    internal View Panel { get; }
    internal View? Entry { get; }
    internal Action? OnClosed { get; }
    internal Rect Frame { get; set; }
    internal bool IsOpen { get; set; } = true;
}

/// <summary>
/// 弹层面板表面材质钩子：接入屏幕层玻璃配方时由宿主注入，默认路径画正式色层。
/// </summary>
internal interface IGlassPopupSurface
{
    /// <summary>
    /// 画面板表面；画布已按面板圆角裁切，坐标以面板左上角为原点。
    /// 取样源更新后由实现调用 <c>context.Panel.Invalidate()</c> 请求重绘。
    /// </summary>
    /// <param name="context">面板、取样源与几何。</param>
    void Draw(in GlassPopupSurfaceContext context);

    /// <summary>接收面板及其子项的触摸事件；实现可据此驱动整块表面的交互玻璃反馈。</summary>
    void OnTouchEvent(MotionEvent? e);

    /// <summary>面板结束淡出并隐藏，释放本次呈现的效果层。</summary>
    void OnHidden();
}

internal enum GlassPopupAppearance { Default, Menu }

/// <summary>一次面板表面绘制所需的取样源与几何（供玻璃材质接入）。</summary>
internal readonly struct GlassPopupSurfaceContext
{
    internal GlassPopupSurfaceContext(View panel, Canvas canvas, IBackdrop? backdrop,
        BackdropDrawContext draw, int widthPx, int heightPx, float cornerRadiusDp, float cornerRadiusPx,
        float density, Color fill, Color border, float borderWidthPx, GlassPopupAppearance appearance)
    {
        Panel = panel;
        Canvas = canvas;
        Backdrop = backdrop;
        Draw = draw;
        WidthPx = widthPx;
        HeightPx = heightPx;
        CornerRadiusDp = cornerRadiusDp;
        CornerRadiusPx = cornerRadiusPx;
        Density = density;
        Fill = fill;
        Border = border;
        BorderWidthPx = borderWidthPx;
        Appearance = appearance;
    }

    /// <summary>正在绘制的面板视图（取样上下文与失效重绘的宿主）。</summary>
    internal View Panel { get; }
    /// <summary>面板画布（原点在面板左上角）。</summary>
    internal Canvas Canvas { get; }
    /// <summary>屏幕层取样源；为空时只能画正式色层。</summary>
    internal IBackdrop? Backdrop { get; }
    /// <summary>取样上下文（画布原点是面板在窗口中的位置）。</summary>
    internal BackdropDrawContext Draw { get; }
    internal int WidthPx { get; }
    internal int HeightPx { get; }
    /// <summary>面板圆角半径（dp，请求原值）。</summary>
    internal float CornerRadiusDp { get; }
    /// <summary>面板圆角半径（px）。</summary>
    internal float CornerRadiusPx { get; }
    internal float Density { get; }
    /// <summary>正式色层填充（材质接入前的外观）。</summary>
    internal Color Fill { get; }
    /// <summary>正式色层描边。</summary>
    internal Color Border { get; }
    internal float BorderWidthPx { get; }
    internal GlassPopupAppearance Appearance { get; }
}
