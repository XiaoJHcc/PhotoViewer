using AppKit;
using CoreAnimation;
using CoreGraphics;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 放大指示器（导航图，IMAGE-06）：由挂在主窗口上的非激活子 <see cref="NSPanel"/> 承载，
/// 直接复用 macOS 原生 <c>NSThemeFrame</c> 叠加在内容之上的 <c>CUIWindowBorderLayer</c> 浮窗边缘高光与系统窗口投影；
/// 缩略图 0pt 满铺无多余模糊外圈，底部渐暗保护层衬出等宽数字的缩放百分比，
/// 白色可见框按共享 <see cref="NavigationIndicatorGeometry"/> 与圆角令牌（15pt，与系统 <c>Utility</c> 浮窗圆角一致）计算四角容器同心圆角，
/// 描边内缩半个线宽后完整落在视觉框内。按下可见框内保留相对框心的抓取偏移，按在框外先把框心移到触点；滚轮与捏合透传给主图。
/// </summary>
internal sealed class MacNavigationIndicator : NSView
{
    private readonly NavigationIndicatorStyle _style;
    private readonly float _shadowAlpha;
    private readonly FloatingNavigatorPanel _panel;
    private readonly PanelContentView _contentView;
    private readonly NSImageView _imageView = new() { ImageScaling = NSImageScale.ProportionallyUpOrDown };
    private readonly GradientHostView _scrimHost = new();
    private readonly CAGradientLayer _bottomScrim;
    private readonly ShapeHostView _viewportHost = new();
    private readonly CAShapeLayer _viewportLayer;
    private readonly NSTextField _zoomLabel;
    private NSWindow? _attachedParent;
    private CGRect _realViewport;
    private CGRect _viewportRect;
    private CGSize _contentSize;
    private bool _dragging;
    private double _grabOffsetX;
    private double _grabOffsetY;

    /// <summary>白框拖动请求（归一化图像坐标）。</summary>
    internal Action<double, double>? CenterRequested { get; set; }

    /// <summary>滚轮与捏合的归属主图，导航图不消费这两类事件。</summary>
    internal MetalPhotoView? GestureTarget { get; set; }

    /// <summary>建立非激活子浮窗宿主、底部渐暗层、同心圆角白框与等宽倍率标签。</summary>
    internal MacNavigationIndicator()
    {
        _style = NavigationIndicatorGeometry.Wide;
        _shadowAlpha = ((DesignTokens.ColorNavShadow >> 24) & 0xFF) / 255f;
        base.Hidden = true;

        _bottomScrim = _scrimHost.Gradient;
        // 渐暗层宿主同为 flipped，渐变 y=0 在缩略图顶边：透明起于顶部，到贴底处为最深。
        _bottomScrim.Colors = [NSColor.Clear.CGColor, MacDesignColors.Argb(DesignTokens.ColorNavScrim).CGColor];
        _bottomScrim.StartPoint = new CGPoint(0.5, 0);
        _bottomScrim.EndPoint = new CGPoint(0.5, 1);

        _viewportLayer = _viewportHost.Shape;
        _viewportLayer.FillColor = NSColor.Clear.CGColor;
        _viewportLayer.StrokeColor = MacDesignColors.Argb(DesignTokens.ColorNavFrame).CGColor;
        _viewportLayer.ShadowColor = NSColor.Black.CGColor;
        _viewportLayer.ShadowOpacity = _shadowAlpha;
        _viewportLayer.ShadowRadius = 2;
        _viewportLayer.ShadowOffset = CGSize.Empty;

        _zoomLabel = new PassThroughLabel
        {
            Editable = false,
            Selectable = false,
            Bordered = false,
            DrawsBackground = false,
            Alignment = NSTextAlignment.Center,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
            MaximumNumberOfLines = 1,
            TextColor = MacDesignColors.Argb(DesignTokens.ColorNavFrame),
            WantsLayer = true,
        };
        // 文字投影加在标签图层上：只围绕字形，柔和而不影响缩略图主体。
        _zoomLabel.Layer!.ShadowColor = NSColor.Black.CGColor;
        _zoomLabel.Layer.ShadowOpacity = 0.65f;
        _zoomLabel.Layer.ShadowRadius = 2.5f;
        _zoomLabel.Layer.ShadowOffset = CGSize.Empty;

        _contentView = new PanelContentView(this) { WantsLayer = true };
        _contentView.AddSubview(_imageView);
        _contentView.AddSubview(_scrimHost);
        _contentView.AddSubview(_viewportHost);
        _contentView.AddSubview(_zoomLabel);

        _panel = new FloatingNavigatorPanel(_contentView);
        ApplyStyle();
    }

    /// <summary>同步锚点与子浮窗的可见性；隐藏时立即摘除子浮窗，不留空窗。</summary>
    public override bool Hidden
    {
        get => base.Hidden;
        set
        {
            base.Hidden = value;
            if (value) DetachPanel();
        }
    }

    /// <summary>更换缩略图；null 表示当前没有可信的缩略图。</summary>
    /// <param name="image">已按显示朝向缩小的展示产物。</param>
    internal void SetThumbnail(NSImage? image) => _imageView.Image = image;

    /// <summary>
    /// 同步子浮窗在主图适应区右下角的屏幕位置、缩略图尺寸、可见框与倍率文本；几何写入期间关闭隐式动画。
    /// </summary>
    /// <param name="fitArea">主图适应区（主图坐标，顶边为原点）。</param>
    /// <param name="navSize">导航图逻辑尺寸。</param>
    /// <param name="viewport">真实视口在缩略图坐标系内的矩形（等比导航图，不含最小视觉边长扩展）。</param>
    /// <param name="percentText">缩放百分比文本。</param>
    internal void ApplyLayout(CGRect fitArea, CGSize navSize, CGRect viewport, string percentText)
    {
        double width = (double)navSize.Width;
        double height = (double)navSize.Height;
        if (width <= 0 || height <= 0) return;
        double margin = DesignTokens.NavMargin;
        var hostFrame = new CGRect(
            (double)fitArea.X + Math.Max(0, (double)fitArea.Width - width - margin),
            (double)fitArea.Y + Math.Max(0, (double)fitArea.Height - height - margin),
            width, height);

        var contentSize = new CGSize(width, height);
        bool resized = _contentSize != contentSize;
        _contentSize = contentSize;
        _realViewport = viewport;

        var visual = NavigationIndicatorGeometry.ComputeVisualViewportRect(
            (double)viewport.X, (double)viewport.Y, (double)viewport.Width, (double)viewport.Height,
            width, height, _style.FrameMinExtent);
        var radii = NavigationIndicatorGeometry.ComputeConcentricCornerRadii(
            visual, width, height, _style.CornerRadius, _style.FrameMinCornerRadius);

        CATransaction.Begin();
        CATransaction.DisableActions = true;
        try
        {
            if (Frame != hostFrame) Frame = hostFrame;
            if (resized)
            {
                var bounds = new CGRect(0, 0, width, height);
                _contentView.Frame = bounds;
                _imageView.Frame = bounds;
                double scrimHeight = Math.Min(_style.ScrimHeight, height);
                _scrimHost.Frame = new CGRect(0, height - scrimHeight, width, scrimHeight);
                double labelX = Math.Min(_style.PercentHorizontalInset, width / 4);
                double labelWidth = Math.Max(0, width - labelX * 2);
                double labelY = Math.Max(0, height - _style.LabelHeight - _style.PercentBottomInset);
                _zoomLabel.Frame = new CGRect(labelX, labelY, labelWidth, _style.LabelHeight);
            }

            if (_viewportRect != new CGRect(visual.X, visual.Y, visual.Width, visual.Height))
            {
                _viewportRect = new CGRect(visual.X, visual.Y, visual.Width, visual.Height);
                _viewportHost.Frame = _viewportRect;
            }
            if (visual.Width > 0 && visual.Height > 0)
            {
                // 描边以路径为中心：内缩半个线宽，并把每角半径同步减去该内缩量，使描边外缘正好落在视觉框轮廓上。
                using var path = CreateRoundedPath(visual.Width, visual.Height, radii, _style.FrameThickness / 2);
                _viewportLayer.Path = path;
            }
            else
            {
                _viewportLayer.Path = null;
            }
            if (!string.Equals(_zoomLabel.StringValue, percentText, StringComparison.Ordinal)) _zoomLabel.StringValue = percentText;
        }
        finally
        {
            CATransaction.Commit();
        }

        SyncPanelAttachment(hostFrame);
    }

    /// <inheritdoc/>
    public override bool IsFlipped => true;

    /// <summary>锚点视图自身透明不拦截命中；实际交互由浮窗内容视图承接。</summary>
    public override NSView? HitTest(CGPoint aPoint) => null;

    /// <inheritdoc/>
    public override void ViewWillMoveToWindow(NSWindow? newWindow)
    {
        if (newWindow == null || newWindow != _attachedParent) DetachPanel();
        base.ViewWillMoveToWindow(newWindow);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DetachPanel();
            _panel.Close();
            _panel.Dispose();
        }
        base.Dispose(disposing);
    }

    private void SyncPanelAttachment(CGRect hostFrame)
    {
        if (base.Hidden || Window is not { IsVisible: true } parent || Superview is not { } superview)
        {
            DetachPanel();
            return;
        }

        var windowRect = superview.ConvertRectToView(hostFrame, null);
        var screenRect = parent.ConvertRectToScreen(windowRect);
        if (_panel.Frame != screenRect) _panel.SetFrame(screenRect, display: true);

        if (_attachedParent != parent)
        {
            DetachPanel();
            parent.AddChildWindow(_panel, NSWindowOrderingMode.Above);
            _attachedParent = parent;
        }
        if (!_panel.IsVisible) _panel.OrderFront(null);
    }

    private void DetachPanel()
    {
        if (_attachedParent is { } parent)
        {
            parent.RemoveChildWindow(_panel);
            _attachedParent = null;
        }
        if (_panel.IsVisible) _panel.OrderOut(null);
    }

    private void Begin(double x, double y)
    {
        double contentWidth = _contentSize.Width, contentHeight = _contentSize.Height;
        double realW = _realViewport.Width, realH = _realViewport.Height;
        if (contentWidth <= 0 || contentHeight <= 0 || realW <= 0 || realH <= 0) return;
        bool inside = _viewportRect.Contains(new CGPoint(x, y));
        _grabOffsetX = inside ? x - (_realViewport.X + realW / 2) : 0;
        _grabOffsetY = inside ? y - (_realViewport.Y + realH / 2) : 0;
        _dragging = true;
        if (!inside) Emit(x, y);
    }

    private void Emit(double x, double y)
    {
        double contentWidth = _contentSize.Width, contentHeight = _contentSize.Height;
        double realW = _realViewport.Width, realH = _realViewport.Height;
        if (contentWidth <= 0 || contentHeight <= 0 || realW <= 0 || realH <= 0) return;
        double centerX = x - _grabOffsetX;
        double centerY = y - _grabOffsetY;
        double left = Math.Clamp(centerX - realW / 2, 0, Math.Max(0, contentWidth - realW));
        double top = Math.Clamp(centerY - realH / 2, 0, Math.Max(0, contentHeight - realH));
        CenterRequested?.Invoke((left + realW / 2) / contentWidth, (top + realH / 2) / contentHeight);
    }

    private void EndDrag() => _dragging = false;

    private void ApplyStyle()
    {
        _viewportLayer.LineWidth = (nfloat)_style.FrameThickness;
        _zoomLabel.Font = NSFont.MonospacedDigitSystemFontOfSize((nfloat)_style.PercentFontSize, NSFontWeight.Semibold)
            ?? throw new InvalidOperationException("系统字体不可用");
    }

    /// <summary>
    /// 生成四角独立圆角的封闭路径：坐标为顶边原点，<paramref name="inset"/> 让路径整体向内收缩；
    /// 每角半径同步减去该内缩量，保证描边外缘与目标轮廓同心。
    /// </summary>
    /// <param name="width">目标轮廓宽。</param>
    /// <param name="height">目标轮廓高。</param>
    /// <param name="radii">目标轮廓四角半径（左上、右上、右下、左下）。</param>
    /// <param name="inset">路径相对目标轮廓的内缩量。</param>
    private static CGPath CreateRoundedPath(double width, double height, CornerRadii radii, double inset)
    {
        double left = inset;
        double top = inset;
        double right = Math.Max(left, width - inset);
        double bottom = Math.Max(top, height - inset);
        double area = Math.Max(0, Math.Min(right - left, bottom - top) / 2);
        double topLeft = Math.Clamp(radii.TopLeft - inset, 0, area);
        double topRight = Math.Clamp(radii.TopRight - inset, 0, area);
        double bottomRight = Math.Clamp(radii.BottomRight - inset, 0, area);
        double bottomLeft = Math.Clamp(radii.BottomLeft - inset, 0, area);

        using var path = new CGPath();
        path.MoveToPoint(new CGPoint(left + topLeft, top));
        path.AddLineToPoint(new CGPoint(right - topRight, top));
        path.AddArcToPoint((nfloat)right, (nfloat)top, (nfloat)right, (nfloat)(top + topRight), (nfloat)topRight);
        path.AddLineToPoint(new CGPoint(right, bottom - bottomRight));
        path.AddArcToPoint((nfloat)right, (nfloat)bottom, (nfloat)(right - bottomRight), (nfloat)bottom, (nfloat)bottomRight);
        path.AddLineToPoint(new CGPoint(left + bottomLeft, bottom));
        path.AddArcToPoint((nfloat)left, (nfloat)bottom, (nfloat)left, (nfloat)(bottom - bottomLeft), (nfloat)bottomLeft);
        path.AddLineToPoint(new CGPoint(left, top + topLeft));
        path.AddArcToPoint((nfloat)left, (nfloat)top, (nfloat)(left + topLeft), (nfloat)top, (nfloat)topLeft);
        path.CloseSubpath();
        return path.Copy();
    }

    /// <summary>非激活工具浮窗：自带 macOS 原生浮窗边框与投影，点击与拖动不抢占主窗口焦点。</summary>
    private sealed class FloatingNavigatorPanel : NSPanel
    {
        public FloatingNavigatorPanel(NSView content)
            : base(
                new CGRect(0, 0, 150, 100),
                NSWindowStyle.Titled | NSWindowStyle.FullSizeContentView | NSWindowStyle.Utility | NSWindowStyle.NonactivatingPanel,
                NSBackingStore.Buffered,
                deferCreation: false)
        {
            Appearance = NSAppearance.GetAppearance(NSAppearance.NameDarkAqua);
            TitleVisibility = NSWindowTitleVisibility.Hidden;
            TitlebarAppearsTransparent = true;
            IsMovable = false;
            MovableByWindowBackground = false;
            HidesOnDeactivate = false;
            ReleaseWhenClosed(false);
            BecomesKeyOnlyIfNeeded = true;
            HasShadow = true;
            BackgroundColor = NSColor.Clear;
            IsOpaque = false;
            if (StandardWindowButton(NSWindowButton.CloseButton) is { } close) close.Hidden = true;
            if (StandardWindowButton(NSWindowButton.MiniaturizeButton) is { } miniaturize) miniaturize.Hidden = true;
            if (StandardWindowButton(NSWindowButton.ZoomButton) is { } zoom) zoom.Hidden = true;
            ContentView = content;
        }

        /// <inheritdoc/>
        public override bool CanBecomeKeyWindow => false;

        /// <inheritdoc/>
        public override bool CanBecomeMainWindow => false;
    }

    /// <summary>浮窗内容宿主：顶边为原点，直接承接拖动并把滚轮与捏合透传给主图。</summary>
    private sealed class PanelContentView(MacNavigationIndicator owner) : NSView
    {
        /// <inheritdoc/>
        public override bool IsFlipped => true;

        /// <inheritdoc/>
        public override bool AcceptsFirstMouse(NSEvent? theEvent) => true;

        /// <inheritdoc/>
        public override void ScrollWheel(NSEvent theEvent)
        {
            if (owner.GestureTarget is { } target) target.ScrollWheel(theEvent);
            else base.ScrollWheel(theEvent);
        }

        /// <inheritdoc/>
        public override void MagnifyWithEvent(NSEvent theEvent)
        {
            if (owner.GestureTarget is { } target) target.MagnifyWithEvent(theEvent);
            else base.MagnifyWithEvent(theEvent);
        }

        /// <inheritdoc/>
        public override void MouseDown(NSEvent theEvent)
        {
            var point = ConvertPointFromView(theEvent.LocationInWindow, null);
            owner.Begin(point.X, point.Y);
        }

        /// <inheritdoc/>
        public override void MouseDragged(NSEvent theEvent)
        {
            if (!owner._dragging) return;
            var point = ConvertPointFromView(theEvent.LocationInWindow, null);
            owner.Emit(point.X, point.Y);
        }

        /// <inheritdoc/>
        public override void MouseUp(NSEvent theEvent) => owner.EndDrag();
    }

    /// <summary>顶边为原点的透明容器，命中测试交给浮窗内容宿主。</summary>
    private class PassThroughView : NSView
    {
        /// <inheritdoc/>
        public override bool IsFlipped => true;

        /// <inheritdoc/>
        public override NSView? HitTest(CGPoint aPoint) => null;
    }

    /// <summary>底部渐暗保护层宿主：backing layer 为渐变层，几何与缩略图同为顶边原点。</summary>
    private sealed class GradientHostView : PassThroughView
    {
        /// <summary>创建即启用图层。</summary>
        public GradientHostView() => WantsLayer = true;

        /// <summary>渐变层。</summary>
        public CAGradientLayer Gradient => (CAGradientLayer)Layer!;

        /// <inheritdoc/>
        public override CALayer MakeBackingLayer() => new CAGradientLayer();
    }

    /// <summary>白色可见框宿主：backing layer 为形状层，几何与缩略图同为顶边原点。</summary>
    private sealed class ShapeHostView : PassThroughView
    {
        /// <summary>创建即启用图层。</summary>
        public ShapeHostView() => WantsLayer = true;

        /// <summary>形状层。</summary>
        public CAShapeLayer Shape => (CAShapeLayer)Layer!;

        /// <inheritdoc/>
        public override CALayer MakeBackingLayer() => new CAShapeLayer();
    }

    /// <summary>只读标签不拦截鼠标，拖动可穿过文本继续定位。</summary>
    private sealed class PassThroughLabel : NSTextField
    {
        /// <inheritdoc/>
        public override NSView? HitTest(CGPoint aPoint) => null;
    }
}
