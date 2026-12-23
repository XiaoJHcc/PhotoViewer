using AppKit;
using CoreGraphics;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// 原生诊断瓦片:正方形外框跟随父容器宽度定高,内容按 <see cref="AspectRatio"/> letterbox 居中铺开
/// (横图取满宽、竖图取满高,不裁切不变形),说明文字排在正方形下方、仍属瓦片自身范围。
/// 绘制层自下而上:内层圆角底色与内容裁剪 → 压暗背景图(<see cref="BackgroundSource"/>,透明度取 <see cref="DesignTokens.AnalysisBackgroundAlpha"/>)→ 主图(<see cref="Source"/>,不做插值)
/// → 外框描边 → 叠加视图 <see cref="Overlay"/> → 装饰层(占位文本、十字准星、左上角圆角矩形标签)。
/// 瓦片吞掉自身范围内的所有左键按下,内容矩形内交给 <see cref="TileClicked"/>,其余位置（letterbox/说明区/角标）交给 <see cref="BlankClicked"/>。
/// 收到的 <see cref="NSImage"/> 由调用方持有,本类只引用、从不释放。
/// </summary>
public sealed class MacDiagnosticTile : NSView
{
    /// <summary>外框圆角半径（analysis.tile.cornerRadius）。</summary>
    private const double OuterCornerRadius = AnalysisPanelGeometry.TileCornerRadius;
    /// <summary>内层内容裁剪圆角半径（analysis.tile.innerCornerRadius）。</summary>
    private const double InnerCornerRadius = AnalysisPanelGeometry.TileInnerCornerRadius;
    /// <summary>外框描边宽度（analysis.tile.border.width）。</summary>
    private const double BorderWidth = AnalysisPanelGeometry.TileBorderWidth;
    /// <summary>十字准星单臂长度上限(点);主线总长为 2 × 此值（analysis.crosshair.arm）。</summary>
    private const double CrosshairArmLength = DesignTokens.AnalysisCrosshairArm;
    private const double CaptionMarginLeft = 4;
    private const double CaptionMarginTop = 6;
    private const double CaptionMarginRight = 4;
    private const double CaptionMarginBottom = 4;
    /// <summary>背景缩略图压暗后的不透明度（analysis.background.alpha）。</summary>
    private const double BackgroundAlpha = DesignTokens.AnalysisBackgroundAlpha;
    /// <summary>占位文本左右各留的空白,避免长文本顶到边框。</summary>
    private const double PlaceholderInset = 8;
    /// <summary>说明文字量高时给出的高度上限,仅用于取换行后的实际高度。</summary>
    private const double CaptionMeasureLimit = 10000;

    /// <summary>大布局（宽形态与工具窗口诊断页）角标与占位文字样式。</summary>
    private static readonly AnalysisBadgeStyle BadgeStyle = AnalysisPanelGeometry.WideBadge;
    /// <summary>内层内容区填色（同时是 letterbox 底色，color.analysis.tile.background）。</summary>
    private static readonly NSColor FrameFill = MacDesignColors.Argb(DesignTokens.ColorAnalysisTileBackground);
    /// <summary>外框描边（color.analysis.tile.border）。</summary>
    private static readonly NSColor FrameStroke = MacDesignColors.Argb(DesignTokens.ColorAnalysisTileBorder);
    /// <summary>占位文本颜色（color.analysis.placeholder）。</summary>
    private static readonly NSColor PlaceholderColor = MacDesignColors.Argb(DesignTokens.ColorAnalysisPlaceholder);
    /// <summary>说明文字颜色（color.analysis.caption）。</summary>
    private static readonly NSColor CaptionColor = MacDesignColors.Argb(DesignTokens.ColorAnalysisCaption);
    /// <summary>角标药丸底色（color.analysis.badge.background）。</summary>
    private static readonly NSColor CornerPillFill = MacDesignColors.Argb(DesignTokens.ColorAnalysisBadgeBackground);
    /// <summary>角标药丸文字颜色（color.analysis.badge.foreground）。</summary>
    private static readonly NSColor CornerPillTextColor = MacDesignColors.Argb(DesignTokens.ColorAnalysisBadgeForeground);
    /// <summary>十字准星颜色(color.analysis.crosshair)。</summary>
    private static readonly NSColor CrosshairColor = MacDesignColors.Argb(DesignTokens.ColorAnalysisCrosshair);
    /// <summary>角标与占位文字字体（analysis.badge.fontSize）。</summary>
    private static readonly NSFont BadgeFont = NSFont.SystemFontOfSize((nfloat)BadgeStyle.FontSize) ?? throw new InvalidOperationException("系统字体不可用");
    /// <summary>底部说明文字字体（analysis.caption.fontSize）。</summary>
    private static readonly NSFont CaptionFont = NSFont.SystemFontOfSize((nfloat)DesignTokens.AnalysisCaptionFontSize) ?? throw new InvalidOperationException("系统字体不可用");

    private readonly ChromeView _chrome;
    private readonly NSTextField _placeholder;
    private readonly NSTextField _cornerText;
    private readonly NSTextField _caption;
    private NSImage? _source;
    private NSImage? _backgroundSource;
    private NSView? _overlay;
    private double _aspectRatio = 1.0;
    private string? _cornerLabel;
    private string? _label;
    private string? _placeholderText;
    private double? _crosshairU;
    private double? _crosshairV;
    /// <summary>letterbox 后的内容矩形(瓦片坐标,已扣除外框描边宽度)。</summary>
    private CGRect _contentRect = CGRect.Empty;

    /// <summary>建立外框、装饰层与底部说明文字;具体几何在宽度变化时由 <see cref="SyncLayout"/> 推出。</summary>
    public MacDiagnosticTile()
    {
        _chrome = new ChromeView(this);
        _placeholder = TextLabel(PlaceholderColor, NSLineBreakMode.TruncatingTail, BadgeFont);
        _cornerText = TextLabel(CornerPillTextColor, NSLineBreakMode.TruncatingTail, BadgeFont);
        _caption = TextLabel(CaptionColor, NSLineBreakMode.ByWordWrapping, CaptionFont);
        EnableWrapping(_caption);
        _chrome.AddSubview(_placeholder);
        _chrome.AddSubview(_cornerText);
        AddSubview(_chrome);
        AddSubview(_caption);
    }

    /// <summary>原生坐标使用从上到下的逻辑点,正方形自 (0,0) 起算。</summary>
    public override bool IsFlipped => true;

    /// <summary>主源位图(锐度图 / PCA-RGB / cosine 等);为 null 时显示占位文本或空底。</summary>
    public NSImage? Source
    {
        get => _source;
        set
        {
            if (ReferenceEquals(_source, value)) return;
            _source = value;
            SyncPlaceholder();
            NeedsDisplay = true;
        }
    }

    /// <summary>压暗的原图缩略图,作为主图背景层(透明度取 <see cref="DesignTokens.AnalysisBackgroundAlpha"/>,高质量插值)。</summary>
    public NSImage? BackgroundSource
    {
        get => _backgroundSource;
        set
        {
            if (ReferenceEquals(_backgroundSource, value)) return;
            _backgroundSource = value;
            NeedsDisplay = true;
        }
    }

    /// <summary>内容图宽高比(宽/高);&lt;= 0 视为 1(正方形)。变化时重算 letterbox。</summary>
    public double AspectRatio
    {
        get => _aspectRatio;
        set
        {
            if (value == _aspectRatio) return;
            _aspectRatio = value;
            SyncLayout();
            NeedsDisplay = true;
        }
    }

    /// <summary>左上角短标签(识别瓦片身份);null/空白 时隐藏整个药丸。</summary>
    public string? CornerLabel
    {
        get => _cornerLabel;
        set
        {
            if (string.Equals(_cornerLabel, value, StringComparison.Ordinal)) return;
            _cornerLabel = value;
            SyncCornerPill();
            _chrome.NeedsDisplay = true;
        }
    }

    /// <summary>底部说明文字;null/空白 时不显示,瓦片高度退回正方形。</summary>
    public string? Label
    {
        get => _label;
        set
        {
            if (string.Equals(_label, value, StringComparison.Ordinal)) return;
            _label = value;
            SyncLayout();
            NeedsDisplay = true;
        }
    }

    /// <summary>占位文本;仅当 <see cref="Source"/> 为 null 且本属性非空白时在正方形内居中显示。</summary>
    public string? PlaceholderText
    {
        get => _placeholderText;
        set
        {
            if (string.Equals(_placeholderText, value, StringComparison.Ordinal)) return;
            _placeholderText = value;
            SyncPlaceholder();
            NeedsDisplay = true;
        }
    }

    /// <summary>内容区叠加视图(如矢量场),随内容矩形同步尺寸;替换时把旧视图从父视图摘除。</summary>
    public NSView? Overlay
    {
        get => _overlay;
        set
        {
            if (ReferenceEquals(_overlay, value)) return;
            _overlay?.RemoveFromSuperview();
            _overlay = value;
            if (_overlay != null)
            {
                // 插到装饰层之下:叠加视图须在图像之上、准星与药丸之下。
                AddSubview(_overlay, NSWindowOrderingMode.Below, _chrome);
                _overlay.Frame = _contentRect;
                _overlay.NeedsDisplay = true;
            }
        }
    }

    /// <summary>内容矩形内点击回调,参数为归一化图像坐标(0 左/上,1 右/下)。</summary>
    public Action<double, double>? TileClicked { get; set; }
    /// <summary>点击内容矩形之外（letterbox、说明区或角标）时触发，等同面板空白（ANALYSIS-08）。</summary>
    public Action? BlankClicked { get; set; }

    /// <summary>设置归一化准星位置;任一坐标为 null 即隐藏,取值不变时不重绘。</summary>
    public void SetCrosshair(double? u, double? v)
    {
        if (Nullable.Equals(_crosshairU, u) && Nullable.Equals(_crosshairV, v)) return;
        _crosshairU = u;
        _crosshairV = v;
        _chrome.NeedsDisplay = true;
    }

    /// <summary>
    /// 给定外宽时瓦片所需总高:没有说明文字时就是正方形高度,有说明文字时再加上下边距与换行后的文字高度。
    /// </summary>
    public double RequiredHeight(double width)
    {
        if (string.IsNullOrWhiteSpace(_label)) return width;
        return width + CaptionMarginTop
            + MeasureCaption(width - CaptionMarginLeft - CaptionMarginRight)
            + CaptionMarginBottom;
    }

    /// <summary>宽度变化时重算正方形、letterbox 内容矩形与所有文字位置。</summary>
    public override void SetFrameSize(CGSize newSize)
    {
        base.SetFrameSize(newSize);
        SyncLayout();
    }

    /// <summary>
    /// 绘制内层圆角底色、内容圆角裁剪与两层图像，描边仅在令牌非全透明时绘制外框。
    /// 底色与裁剪共享按外框描边宽度内缩的同心矩形，保证底色不外溢进透明描边占位；
    /// 主图用不做插值的 CoreGraphics 绘制,让热力图保持像素级清晰。
    /// </summary>
    public override void DrawRect(CGRect dirtyRect)
    {
        double side = (double)Bounds.Width;
        if (side <= 0) return;
        var context = NSGraphicsContext.CurrentContext;
        if (context == null) return;

        var square = new CGRect(0, 0, side, side);
        var innerRect = Inset(square, BorderWidth);
        var innerRadius = (nfloat)InnerCornerRadius;
        using (var fill = NSBezierPath.FromRoundedRect(innerRect, innerRadius, innerRadius))
        {
            FrameFill.SetFill();
            fill.Fill();
        }

        // 内层同心圆角裁剪:内容铺满整个内方形时四角仍保持圆角。
        using var clip = NSBezierPath.FromRoundedRect(innerRect, innerRadius, innerRadius);
        context.SaveGraphicsState();
        try
        {
            clip.AddClip();
            DrawImage(_backgroundSource, _contentRect, BackgroundAlpha, NSImageInterpolation.High);
            DrawImage(_source, _contentRect, 1.0, NSImageInterpolation.None);
        }
        finally
        {
            context.RestoreGraphicsState();
        }

        if (FrameStroke.AlphaComponent > 0)
        {
            var frameRect = Inset(square, BorderWidth / 2);
            var frameRadius = (nfloat)(OuterCornerRadius - BorderWidth / 2);
            using var border = NSBezierPath.FromRoundedRect(frameRect, frameRadius, frameRadius);
            border.LineWidth = (nfloat)BorderWidth;
            FrameStroke.SetStroke();
            border.Stroke();
        }
    }

    /// <summary>瓦片吞掉自身范围内的所有命中,点击统一由 <see cref="MouseDown"/> 判定。</summary>
    public override NSView? HitTest(CGPoint point) => Frame.Contains(point) ? this : null;

    /// <summary>
    /// 左键按下时吞掉事件;只有落在内容矩形内（且不在角标药丸上）才换算成归一化坐标抛出 <see cref="TileClicked"/>,
    /// letterbox 黑边、说明文字区与角标按下按面板空白处理，抛出 <see cref="BlankClicked"/>（ANALYSIS-08）。
    /// </summary>
    public override void MouseDown(NSEvent theEvent)
    {
        var point = ConvertPointFromView(theEvent.LocationInWindow, null);
        var content = _contentRect;
        bool onPill = _chrome.PillRect.Width > 0 && _chrome.PillRect.Height > 0 && _chrome.PillRect.Contains(point);
        if (content.Width <= 0 || content.Height <= 0 || !content.Contains(point) || onPill)
        {
            BlankClicked?.Invoke();
            return;
        }
        double u = Math.Clamp(((double)point.X - (double)content.X) / (double)content.Width, 0, 1);
        double v = Math.Clamp(((double)point.Y - (double)content.Y) / (double)content.Height, 0, 1);
        TileClicked?.Invoke(u, v);
    }

    /// <summary>把正方形、内容矩形、装饰子视图、叠加视图与说明文字按当前尺寸和数据同步。</summary>
    private void SyncLayout()
    {
        double side = Math.Max(0, (double)Bounds.Width);
        _contentRect = ContentRect(side);
        _chrome.Frame = new CGRect(0, 0, side, side);
        if (_overlay != null) _overlay.Frame = _contentRect;
        SyncPlaceholder();
        SyncCornerPill();
        SyncCaption(side);
    }

    /// <summary>按宽高比算出内缩外框后的居中内容矩形，委托共享 <see cref="AnalysisPanelGeometry.FitAspect"/>。</summary>
    private CGRect ContentRect(double side)
    {
        double inner = Math.Max(0, side - BorderWidth * 2);
        var fit = AnalysisPanelGeometry.FitAspect(BorderWidth, BorderWidth, inner, inner, _aspectRatio);
        return new CGRect(fit.X, fit.Y, fit.Width, fit.Height);
    }

    /// <summary>占位文本在正方形内居中(不限于内容矩形);<see cref="Source"/> 一旦赋值即隐藏。</summary>
    private void SyncPlaceholder()
    {
        string? text = _placeholderText;
        if (_source != null || string.IsNullOrWhiteSpace(text))
        {
            _placeholder.Hidden = true;
            return;
        }

        _placeholder.Hidden = false;
        _placeholder.StringValue = text;
        double side = Math.Max(0, (double)Bounds.Width);
        var measured = _placeholder.Cell?.CellSize ?? CGSize.Empty;
        double width = Math.Min((double)measured.Width, Math.Max(1, side - PlaceholderInset * 2));
        double height = (double)measured.Height;
        _placeholder.Frame = new CGRect((side - width) / 2, (side - height) / 2, width, height);
    }

    /// <summary>左上角定高标签距瓦片外缘 <see cref="AnalysisBadgeStyle.OuterOffset"/> 点,文字垂直居中,右侧同样留出外边距截断。</summary>
    private void SyncCornerPill()
    {
        string? text = _cornerLabel;
        if (string.IsNullOrWhiteSpace(text))
        {
            _cornerText.Hidden = true;
            _chrome.PillRect = CGRect.Empty;
            return;
        }

        _cornerText.Hidden = false;
        _cornerText.StringValue = text;
        double side = Math.Max(0, (double)Bounds.Width);
        double offset = BadgeStyle.OuterOffset;
        var measured = _cornerText.Cell?.CellSize ?? CGSize.Empty;
        double maxWidth = Math.Max(0, side - offset * 2);
        double width = Math.Min((double)measured.Width + BadgeStyle.PaddingX * 2, maxWidth);
        double height = BadgeStyle.Height;
        double textHeight = (double)measured.Height;
        var pill = new CGRect(offset, offset, width, height);
        _chrome.PillRect = pill;
        _cornerText.Frame = new CGRect((double)pill.X + BadgeStyle.PaddingX, (double)pill.Y + (height - textHeight) / 2.0,
            Math.Max(0, (double)pill.Width - BadgeStyle.PaddingX * 2), textHeight);
    }

    /// <summary>说明文字排在正方形下方,按瓦片宽度与说明外边距换行居中。</summary>
    private void SyncCaption(double side)
    {
        string? text = _label;
        if (string.IsNullOrWhiteSpace(text))
        {
            _caption.Hidden = true;
            return;
        }

        _caption.Hidden = false;
        _caption.StringValue = text;
        double width = Math.Max(1, (double)Bounds.Width - CaptionMarginLeft - CaptionMarginRight);
        _caption.Frame = new CGRect(CaptionMarginLeft, side + CaptionMarginTop, width, MeasureCaption(width));
    }

    /// <summary>量出说明文字在给定宽度下换行后的高度;没有说明文字时返回 0。</summary>
    private double MeasureCaption(double width)
    {
        string? text = _label;
        if (string.IsNullOrWhiteSpace(text) || width <= 0) return 0;
        _caption.StringValue = text;
        var cell = _caption.Cell;
        if (cell == null) return 0;
        return (double)cell.CellSizeForBounds(new CGRect(0, 0, width, CaptionMeasureLimit)).Height;
    }

    /// <summary>生成指定字体的只读标签:透明背景、居中、不接收鼠标；单行标签使用零内边距单元格对齐药丸内边距令牌。</summary>
    private static NSTextField TextLabel(NSColor color, NSLineBreakMode lineBreakMode, NSFont font)
    {
        var field = new NSTextField(CGRect.Empty);
        if (lineBreakMode != NSLineBreakMode.ByWordWrapping)
        {
            field.Cell = new MacFlushTextFieldCell();
            field.MaximumNumberOfLines = 1;
        }
        field.Editable = false;
        field.Selectable = false;
        field.Bordered = false;
        field.DrawsBackground = false;
        field.Alignment = NSTextAlignment.Center;
        field.Font = font;
        field.TextColor = color;
        field.LineBreakMode = lineBreakMode;
        return field;
    }

    /// <summary>说明文字依赖单元格的换行标志才能量出多行高度。</summary>
    private static void EnableWrapping(NSTextField field)
    {
        var cell = field.Cell;
        if (cell != null) cell.Wraps = true;
    }

    /// <summary>把矩形四周各内缩一段距离,避免出现负尺寸。</summary>
    private static CGRect Inset(CGRect rect, double amount)
        => new(rect.X + amount, rect.Y + amount,
            Math.Max(0, (double)rect.Width - amount * 2), Math.Max(0, (double)rect.Height - amount * 2));

    /// <summary>
    /// 在指定矩形内铺满绘制位图(不裁切、不变形)。瓦片坐标自上而下,而 CoreGraphics 图像原点在左下,
    /// 故通过翻转 CTM 摆正图像,再按调用方要求设置插值与整体透明度。
    /// </summary>
    private static void DrawImage(NSImage? image, CGRect rect, double alpha, NSImageInterpolation interpolation)
    {
        var context = NSGraphicsContext.CurrentContext;
        if (context == null || image == null || rect.Width <= 0 || rect.Height <= 0) return;
        var cgImage = image.CGImage;
        if (cgImage == null) return;

        var previous = context.ImageInterpolation;
        context.ImageInterpolation = interpolation;
        var cg = context.CGContext;
        cg.SaveState();
        try
        {
            cg.SetAlpha((nfloat)alpha);
            cg.TranslateCTM(rect.X, rect.Y + rect.Height);
            cg.ScaleCTM(1, -1);
            cg.DrawImage(new CGRect(0, 0, rect.Width, rect.Height), cgImage);
        }
        finally
        {
            cg.RestoreState();
            context.ImageInterpolation = previous;
        }
    }

    /// <summary>
    /// 正方形范围内的装饰层:绘制左上角圆角矩形标签底与十字准星,并承载占位文本与标签文字两个只读标签。
    /// 作为瓦片的子视图,它始终叠在叠加视图之上;命中的判定在瓦片层完成。
    /// </summary>
    private sealed class ChromeView(MacDiagnosticTile owner) : NSView
    {
        /// <summary>标签矩形（瓦片坐标）;空矩形表示不显示。</summary>
        internal CGRect PillRect { get; set; } = CGRect.Empty;

        /// <summary>装饰层与瓦片共用自上而下的坐标。</summary>
        public override bool IsFlipped => true;

        /// <summary>先画准星再画药丸底,药丸标签压在准星之上。</summary>
        public override void DrawRect(CGRect dirtyRect)
        {
            DrawCrosshair();
            DrawCornerPill();
        }

        /// <summary>十字准星:两条白色细线,单臂长度取 <see cref="DesignTokens.AnalysisCrosshairArm"/>,并夹在内容矩形内不越界。</summary>
        private void DrawCrosshair()
        {
            if (owner._crosshairU is not { } u || owner._crosshairV is not { } v) return;
            var content = owner._contentRect;
            double width = (double)content.Width;
            double height = (double)content.Height;
            if (width <= 0 || height <= 0) return;

            double centerX = Math.Round(Math.Clamp(u, 0, 1) * width);
            double centerY = Math.Round(Math.Clamp(v, 0, 1) * height);
            double armV = Math.Min(CrosshairArmLength, height / 2);
            double armH = Math.Min(CrosshairArmLength, width / 2);
            double top = Math.Max(0, centerY - armV);
            double verticalLength = Math.Min(height - top, armV * 2);
            double left = Math.Max(0, centerX - armH);
            double horizontalLength = Math.Min(width - left, armH * 2);

            CrosshairColor.SetFill();
            using var vertical = NSBezierPath.FromRect(new CGRect(content.X + centerX, content.Y + top, 1, verticalLength));
            using var horizontal = NSBezierPath.FromRect(new CGRect(content.X + left, content.Y + centerY, horizontalLength, 1));
            vertical.Fill();
            horizontal.Fill();
        }

        /// <summary>左上角圆角矩形标签底：color.analysis.badge.background，四角等半径圆角（半径按短边收敛）。</summary>
        private void DrawCornerPill()
        {
            var pill = PillRect;
            if (pill.Width <= 0 || pill.Height <= 0) return;
            double radius = Math.Min(AnalysisPanelGeometry.BadgeCornerRadius,
                Math.Min((double)pill.Width, (double)pill.Height) / 2);
            using var path = NSBezierPath.FromRoundedRect(pill, (nfloat)radius, (nfloat)radius);
            CornerPillFill.SetFill();
            path.Fill();
        }
    }
}
