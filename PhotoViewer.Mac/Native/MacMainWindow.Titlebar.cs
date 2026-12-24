using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

public sealed partial class MacMainWindow
{
    /// <summary>标题文字的可用宽度低于该值即隐藏（SHELL-02）。</summary>
    internal const double TitlebarTitleMinWidth = 24;
    /// <summary>系统“双击窗口标题栏”偏好键(NSUserDefaults 全局域，取值 Maximize / Minimize / None)。</summary>
    internal const string TitlebarDoubleClickPreference = "AppleActionOnDoubleClick";
    /// <summary>AppKit 全屏样式位 <c>NSWindowStyleMaskFullScreen</c>（.NET 绑定的 <see cref="NSWindowStyle"/> 未导出该成员，按位取值）。</summary>
    private const NSWindowStyle FullScreenStyleBit = (NSWindowStyle)(1 << 14);
    /// <summary>按系统“双击窗口标题栏”偏好执行双击动作：隐藏式标题栏(FullSizeContentView)的窗口
    /// 不会自带系统行为，须由顶边拖动区自己分派；取值缺省即系统默认“最大化”(缩放切换)。</summary>
    private static void PerformTitlebarDoubleClickAction(NSWindow? window)
    {
        if (window == null) return;
        switch (NSUserDefaults.StandardUserDefaults.StringForKey(TitlebarDoubleClickPreference))
        {
            case "Minimize": window.Miniaturize(null); break;
            case "None": break;
            default: window.Zoom(null); break;
        }
    }
    private bool HandlePhotoWindowInput(NSEvent nativeEvent)
    {
        if (nativeEvent.Type != NSEventType.LeftMouseDown || nativeEvent.Window != Window || Window.StyleMask.HasFlag(FullScreenStyleBit)) return false;
        var point = _root.ConvertPointFromView(nativeEvent.LocationInWindow, null);
        if (!_dragLeft.Frame.Contains(point) && !_dragRight.Frame.Contains(point)) return false;
        if (HandleTitlebarDoubleClick(nativeEvent)) return true;
        Window.PerformWindowDrag(nativeEvent);
        return true;
    }

    /// <summary>原生拖动区或主图收到的标题栏双击，按系统偏好执行；系统装饰与 resize 优先由 NSWindow 派发。</summary>
    /// <param name="nativeEvent">进入窗口派发链的原生事件。</param>
    internal bool HandleTitlebarDoubleClick(NSEvent nativeEvent)
    {
        if (nativeEvent.Type != NSEventType.LeftMouseDown || nativeEvent.ClickCount < 2 || nativeEvent.Window != Window) return false;
        // 全屏没有标题栏：不接管双击，把它留给主图自己的双击语义。
        if (Window.StyleMask.HasFlag(FullScreenStyleBit)) return false;
        var point = _root.ConvertPointFromView(nativeEvent.LocationInWindow, null);
        if (!_dragLeft.Frame.Contains(point) && !_dragRight.Frame.Contains(point)) return false;
        var frameView = _root.Superview;
        var hit = frameView?.HitTest(frameView.ConvertPointFromView(nativeEvent.LocationInWindow, null));
        if (hit is NSControl) return false;
        PerformTitlebarDoubleClickAction(Window);
        return true;
    }
    /// <summary>系统全屏态：全屏没有自绘标题栏，顶部交给系统（SHELL-02/03）。</summary>
    private bool IsFullScreen => Window.StyleMask.HasFlag(FullScreenStyleBit);

    /// <summary>SHELL-02：记录悬停意图；窄宽度常驻栏不依赖热区，系统全屏下自绘标题栏永不显示。</summary>
    /// <param name="visible">调用方判定的显隐意图。</param>
    private void SetTitlebarVisible(bool visible)
    {
        bool show = visible && !IsFullScreen;
        if (_titlebarShown == show) return;
        _titlebarShown = show;
        ApplyTitlebarVisibility();
    }

    /// <summary>拖动区、毛玻璃背景与标题文字同步显隐：背景只给有背景的模式，文字只在放得下时出现。</summary>
    private void ApplyTitlebarVisibility()
    {
        bool show = (_titlebarPersistent || _titlebarShown || _titlebarTouchRevealed) && !IsFullScreen;
        _dragLeft.Hidden = !show;
        _dragRight.Hidden = !show;
        _titlebarMaterial.Hidden = !show || !_titlebarBackdrop;
        _titleLabel.Hidden = !show || !_titlebarTitleFits;
    }

    /// <summary>SHELL-02：直接触控顶部热区（避开筛选挖空）展开并保持标题栏；触控其他位置收起。</summary>
    /// <param name="rootPoint">根视图坐标（顶部为原点）中的触点。</param>
    internal void HandleTitlebarDirectTouch(CGPoint rootPoint)
    {
        if (IsFullScreen) return;
        double x = rootPoint.X, y = rootPoint.Y;
        if (y >= 0 && y <= DesignTokens.ShellTitlebarHotzoneHeight)
        {
            bool fileBarRow = _main.IsRowLayout && _main.IsThumbnailViewVisible && !_titlebarPersistent;
            bool inFilterCutout = x >= _filterUnion.X && x <= _filterUnion.X + _filterUnion.Width;
            if (fileBarRow && inFilterCutout) return;
            _titlebarTouchRevealed = true;
            ApplyTitlebarVisibility();
        }
        else if (y > DesignTokens.ShellTitlebarHeight && _titlebarTouchRevealed)
        {
            _titlebarTouchRevealed = false;
            ApplyTitlebarVisibility();
        }
    }

    /// <summary>
    /// SHELL-02：标题文字左缘距最右交通灯右缘 <see cref="DesignTokens.ShellTitlebarTitleLeftInset"/>，中线对齐交通灯中线；
    /// 右缘止于筛选挖空（行布局）或窗口右缘前同样留出前导内边距，可用宽度低于 <see cref="TitlebarTitleMinWidth"/> 即隐藏。交通灯不移动、不重绘。
    /// </summary>
    /// <param name="bandEnd">行布局通栏带的右端（筛选挖空左缘）；其余模式传窗口宽。</param>
    /// <param name="titlebarHeight">标题栏高。</param>
    private void ArrangeTitlebarTitle(double bandEnd, double titlebarHeight)
    {
        var font = _titleLabel.Font;
        double lineHeight = font == null ? titlebarHeight
            : Math.Ceiling((double)font.Ascender - (double)font.Descender + (double)font.Leading);
        double left = 0, centre = titlebarHeight / 2;
        var zoom = TrafficLightInRoot(NSWindowButton.ZoomButton);
        if (!zoom.IsEmpty)
        {
            left = (double)zoom.X + (double)zoom.Width;
            centre = (double)zoom.Y + (double)zoom.Height / 2;
        }
        left += DesignTokens.ShellTitlebarTitleLeftInset;
        double available = bandEnd - DesignTokens.ShellTitlebarTitleLeftInset - left;
        _titlebarTitleFits = available >= TitlebarTitleMinWidth;
        _titleLabel.Frame = new CGRect(left, centre - lineHeight / 2, Math.Max(0, available), lineHeight);
    }

    /// <summary>系统窗口按钮在根视图（顶部为原点）坐标系里的矩形；按钮缺失时返回空矩形，不改动其位置与样式。</summary>
    /// <param name="button">系统窗口按钮种类。</param>
    private CGRect TrafficLightInRoot(NSWindowButton button)
    {
        var view = Window.StandardWindowButton(button);
        if (view == null) return CGRect.Empty;
        // 交通灯 frame 在窗口 frame view 里：先换成窗口基坐标（目标视图为 null），再换成根视图坐标。
        return _root.ConvertRectFromView(view.ConvertRectToView(view.Bounds, null), null);
    }

    /// <summary>SHELL-02：标题文字同时写入系统窗口标题（任务栏、窗口菜单、调度中心读取）与自绘标题栏。</summary>
    /// <param name="title">窗口标题。</param>
    private void SetWindowTitle(string title)
    {
        Window.Title = title;
        _titleLabel.StringValue = title;
    }
    /// <summary>SHELL-02：标题栏毛玻璃背景（系统 Titlebar 材质、窗口内混合、深色外观），只作背景、不参与命中。</summary>
    private sealed class TitlebarBackdrop : NSVisualEffectView
    {
        /// <summary>固定深色外观，材质与混合方式取系统原生定义，不另调色值。</summary>
        public TitlebarBackdrop()
        {
            Material = NSVisualEffectMaterial.Titlebar;
            BlendingMode = NSVisualEffectBlendingMode.WithinWindow;
            State = NSVisualEffectState.Active;
            Appearance = MacDesignColors.DarkAqua;
            Hidden = true;
        }
        /// <summary>背景永不接管鼠标，命中一律落到下层拖动区。</summary>
        public override NSView? HitTest(CGPoint aPoint) => null;
    }

    /// <summary>标题栏透明拖动区：悬停形态在上下布局中间留空给筛选控件，窄宽度常驻栏使用完整通栏。</summary>
    private sealed class DragZone : NSView
    {
        /// <summary>默认收起，不占用布局高度，也不自绘底色。</summary>
        public DragZone() { Hidden = true; }
        internal Func<NSEvent, bool>? DoubleClick { get; set; }
        /// <summary>真实原生命中后处理拖动与标题栏双击，不在窗口事件监视器中抢占系统命中。</summary>
        public override void MouseDown(NSEvent theEvent)
        {
            if (DoubleClick?.Invoke(theEvent) != true) Window?.PerformWindowDrag(theEvent);
        }
    }
}
