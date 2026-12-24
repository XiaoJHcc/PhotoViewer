using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 原生细节预览瓦片（中心 / 对焦点）。外观完全复用 <see cref="MacDiagnosticTile"/> 的外框、内层圆角裁切、
/// 左上角药丸角标与 1:1 内容绘制，只额外加上：鼠标进入/离开切换绿色高亮描边并把绿框位置回报给主图、
/// 双击请求主图定位到裁剪中心并放大到 100%。
/// 缩放按物理 1:1 呈现（裁剪边长 = 瓦片逻辑边长 × 窗口物理倍率，见 ANALYSIS-06）。
/// 位图由调用方传入并持有，本视图只引用不释放。
/// </summary>
internal sealed class MacDetailPreview : NSView
{
    private readonly MacDiagnosticTile _tile = new();
    private readonly HighlightOverlay _overlay = new();
    private double _centerU = .5, _centerV = .5;
    private double? _frameWidth, _frameHeight;
    private bool _highlighted;
    private bool _hovered;
    private bool _pressed;
    private NSTrackingArea? _tracking;

    /// <summary>双击内容区：请求主图定位到裁剪中心并放大（参数为归一化中心）。</summary>
    public Action<double, double>? FocusRequested { get; set; }

    /// <summary>高亮状态变化：参数依次为是否高亮、归一化中心、对焦框归一化宽高（无对焦框时为 null）。</summary>
    public Action<bool, double, double, double?, double?>? HighlightChanged { get; set; }

    /// <summary>直接触控或鼠标按下开始：由分析栏接管跨瓦片按住滑切。</summary>
    internal Action<MacDetailPreview>? PressBegan;

    /// <summary>按住后拖动：分析栏据事件位置切换目标瓦片或清除。</summary>
    internal Action<NSEvent>? PressDragged;

    /// <summary>按下结束：分析栏释放当前按压瓦片。</summary>
    internal Action? PressEnded;

    /// <summary>顶边为原点的布局坐标。</summary>
    public override bool IsFlipped => true;

    /// <summary>构造：方形内容按 1:1 呈现，叠加层只画高亮描边。</summary>
    public MacDetailPreview()
    {
        _tile.AspectRatio = 1;
        _overlay.Hidden = true;
        AddSubview(_tile);
        AddSubview(_overlay);
    }

    /// <summary>左上角药丸角标；空则隐藏。</summary>
    public string? CornerLabel
    {
        get => _tile.CornerLabel;
        set => _tile.CornerLabel = value;
    }

    /// <summary>设置裁剪内容（已按显示朝向裁好的 1:1 方块）；null 清空。引用比较，相同实例不重绘。</summary>
    /// <param name="image">由调用方持有的位图。</param>
    public void SetContent(NSImage? image) => _tile.Source = image;

    /// <summary>当前是否已贴上裁剪内容（代理期不贴内容）。</summary>
    public bool HasContent => _tile.Source != null;

    /// <summary>已贴上的裁剪位图的源像素边长（供验收核对物理 1:1）；无内容时为 0。</summary>
    internal int ContentPixels => (int)(_tile.Source?.CGImage?.Width ?? 0);

    /// <summary>绿框是否使用裁剪窗口（该瓦片不是对焦点瓦片，没有独立对焦框）。</summary>
    internal bool UsesCropWindow => _frameWidth == null;

    /// <summary>设置裁剪中心与对焦框（归一化）；用于双击定位与主图绿框。</summary>
    /// <param name="u">归一化中心横坐标。</param>
    /// <param name="v">归一化中心纵坐标。</param>
    /// <param name="frameWidth">对焦框归一化宽；null 表示使用裁剪区。</param>
    /// <param name="frameHeight">对焦框归一化高。</param>
    public void SetCenter(double u, double v, double? frameWidth, double? frameHeight)
    {
        _centerU = u;
        _centerV = v;
        _frameWidth = frameWidth;
        _frameHeight = frameHeight;
        if (_highlighted) HighlightChanged?.Invoke(true, _centerU, _centerV, _frameWidth, _frameHeight);
    }

    /// <summary>分析栏隐藏时清除高亮（同时清掉主图绿框）。</summary>
    public void ClearHighlight()
    {
        _hovered = false;
        _pressed = false;
        if (!_highlighted) return;
        ApplyHighlight(false);
        HighlightChanged?.Invoke(false, _centerU, _centerV, _frameWidth, _frameHeight);
    }

    /// <summary>外部按压状态：跨瓦片滑切时由分析栏点亮或熄灭该瓦片的绿框。</summary>
    internal void SetExternalPressed(bool pressed)
    {
        _pressed = pressed;
        UpdateHighlight();
    }

    /// <summary>尺寸变化时让内部瓦片铺满本视图。</summary>
    public override void SetFrameSize(CGSize newSize)
    {
        base.SetFrameSize(newSize);
        _tile.Frame = new CGRect(0, 0, newSize.Width, newSize.Height);
        _overlay.Frame = new CGRect(0, 0, newSize.Width, newSize.Height);
    }

    /// <summary>本视图整体参与命中测试，内层瓦片不单独接收事件，保证 hover/双击判定一致。</summary>
    public override NSView? HitTest(CGPoint point) => Frame.Contains(point) ? this : null;

    /// <summary>新增/更新鼠标跟踪区，用于 hover 高亮。</summary>
    public override void UpdateTrackingAreas()
    {
        base.UpdateTrackingAreas();
        if (_tracking != null) RemoveTrackingArea(_tracking);
        _tracking = new NSTrackingArea(Bounds, NSTrackingAreaOptions.MouseEnteredAndExited | NSTrackingAreaOptions.ActiveInKeyWindow, this, null);
        AddTrackingArea(_tracking);
    }

    /// <summary>鼠标进入：绿色高亮描边 + 主图绿框。</summary>
    public override void MouseEntered(NSEvent theEvent)
    {
        _hovered = true;
        UpdateHighlight();
    }

    /// <summary>鼠标离开：无按压时恢复默认描边并清除主图绿框。</summary>
    public override void MouseExited(NSEvent theEvent)
    {
        _hovered = false;
        UpdateHighlight();
    }

    /// <summary>按下：保持绿框亮起，不依赖悬停跟踪；双击请求主图按裁剪中心放大到 100%。</summary>
    public override void MouseDown(NSEvent theEvent)
    {
        if (PressBegan != null) PressBegan(this);
        else
        {
            _pressed = true;
            UpdateHighlight();
        }
        if (theEvent.ClickCount >= 2) FocusRequested?.Invoke(_centerU, _centerV);
    }

    /// <summary>按住拖动：交给分析栏按窗口坐标命中目标瓦片。</summary>
    public override void MouseDragged(NSEvent theEvent) => PressDragged?.Invoke(theEvent);

    /// <summary>抬起：鼠标仍在瓦片内则保持悬停高亮，无悬停直触时清除绿框。</summary>
    public override void MouseUp(NSEvent theEvent)
    {
        if (PressEnded != null) PressEnded();
        else
        {
            _pressed = false;
            UpdateHighlight();
        }
    }

    /// <summary>按悬停或按压状态刷新高亮描边与主图绿框。</summary>
    private void UpdateHighlight()
    {
        bool highlighted = _hovered || _pressed;
        if (_highlighted == highlighted) return;
        ApplyHighlight(highlighted);
        HighlightChanged?.Invoke(highlighted, _centerU, _centerV, _frameWidth, _frameHeight);
    }

    /// <summary>切换高亮描边并重绘。</summary>
    private void ApplyHighlight(bool highlighted)
    {
        if (_highlighted == highlighted) return;
        _highlighted = highlighted;
        _overlay.Hidden = !highlighted;
    }

    /// <summary>高亮描边层：只画一条 <c>#00FF00</c> 圆角描边，不拦截鼠标。</summary>
    private sealed class HighlightOverlay : NSView
    {
        /// <summary>顶边为原点的布局坐标。</summary>
        public override bool IsFlipped => true;

        /// <summary>不参与命中测试，鼠标由外层细节预览处理。</summary>
        public override NSView? HitTest(CGPoint point) => null;

        /// <summary>按外框同样的圆角半径画绿色描边。</summary>
        public override void DrawRect(CGRect dirtyRect)
        {
            double side = Math.Min((double)Bounds.Width, (double)Bounds.Height);
            if (side <= 0) return;
            double border = DesignTokens.AnalysisTileBorderWidth;
            double radius = DesignTokens.AnalysisTileCornerRadius - border / 2;
            var square = Inset(new CGRect(0, 0, side, side), border / 2);
            using var path = NSBezierPath.FromRoundedRect(square, (nfloat)radius, (nfloat)radius);
            path.LineWidth = (nfloat)border;
            MacDesignColors.Argb(DesignTokens.ColorAnalysisHighlight).SetStroke();
            path.Stroke();
        }

        /// <summary>把矩形四周各内缩一段距离，避免出现负尺寸。</summary>
        private static CGRect Inset(CGRect rect, double amount)
            => new(rect.X + amount, rect.Y + amount,
                Math.Max(0, (double)rect.Width - amount * 2), Math.Max(0, (double)rect.Height - amount * 2));
    }
}
