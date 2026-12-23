using AppKit;
using CoreGraphics;
using CoreImage;
using Foundation;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

/// <summary>命中完全透传的翻转视图基类。</summary>
internal class PassThroughView : NSView
{
    public override bool IsFlipped => true;
    public override NSView? HitTest(CGPoint aPoint) => null;
}

/// <summary>透明叠加层（细节预览绿框）：顶边为原点且不拦截鼠标，事件透传给下层主图。</summary>
internal sealed class PassThroughPane : PassThroughView
{
    public PassThroughPane()
    {
        WantsLayer = true;
        Layer!.BackgroundColor = NSColor.Clear.CGColor;
    }
}

/// <summary>只读展示标签，鼠标命中透传给下层视图。</summary>
internal sealed class PassThroughLabel : NSTextField
{
    public override NSView? HitTest(CGPoint aPoint) => null;
}

/// <summary>
/// 零水平内边距的只读单行文本单元格：消除 AppKit 默认 <see cref="NSTextFieldCell"/>
/// 在左/右对齐时吃掉 4pt、居中对齐时吃掉 8pt 的隐形内边距，使 <see cref="NSTextField.Frame"/>
/// 与实际字形可用区域逐像素对齐，并保留 CoreText 原生中英数自动光学间距与尾部/中间省略。
/// </summary>
internal sealed class MacFlushTextFieldCell : NSTextFieldCell
{
    internal MacFlushTextFieldCell(string text = "") : base(text) { }

    public MacFlushTextFieldCell(ObjCRuntime.NativeHandle handle) : base(handle) { }

    private const NSStringDrawingOptions DrawingOptions =
        NSStringDrawingOptions.UsesLineFragmentOrigin | NSStringDrawingOptions.TruncatesLastVisibleLine;

    public override CGSize CellSizeForBounds(CGRect bounds)
    {
        string text = StringValue;
        var font = Font ?? NSFont.SystemFontOfSize(NSFont.SystemFontSize)
            ?? throw new InvalidOperationException("系统字体不可用");
        if (string.IsNullOrEmpty(text))
            return new CGSize(0, Math.Ceiling((double)(font.Ascender - font.Descender + font.Leading)));
        using var style = CreateParagraphStyle();
        using var attributes = CreateAttributes(font, style);
        using var attributed = new NSAttributedString(text, attributes);
        var measured = attributed.BoundingRectWithSize(bounds.Size, DrawingOptions);
        return new CGSize(Math.Ceiling((double)measured.Width), Math.Ceiling((double)measured.Height));
    }

    public override void DrawInteriorWithFrame(CGRect cellFrame, NSView inView)
    {
        string text = StringValue;
        if (string.IsNullOrEmpty(text) || cellFrame.Width <= 0 || cellFrame.Height <= 0) return;
        var font = Font ?? NSFont.SystemFontOfSize(NSFont.SystemFontSize)
            ?? throw new InvalidOperationException("系统字体不可用");
        using var style = CreateParagraphStyle();
        using var attributes = CreateAttributes(font, style);
        using var attributed = new NSAttributedString(text, attributes);
        var measured = attributed.BoundingRectWithSize(cellFrame.Size, DrawingOptions);
        nfloat height = (nfloat)Math.Ceiling((double)measured.Height);
        nfloat y = cellFrame.Y + (cellFrame.Height - height) / 2;
        var drawRect = new CGRect(cellFrame.X, y, cellFrame.Width, height);
        attributed.DrawWithRect(drawRect, DrawingOptions, null!);
    }

    public override CGRect ExpansionFrame(CGRect cellFrame, NSView inView) => CGRect.Empty;

    private NSMutableParagraphStyle CreateParagraphStyle() => new()
    {
        Alignment = Alignment,
        LineBreakMode = LineBreakMode,
    };

    private NSDictionary CreateAttributes(NSFont font, NSParagraphStyle style) => new(
        NSStringAttributeKey.Font, font,
        NSStringAttributeKey.ForegroundColor, TextColor ?? NSColor.Label,
        NSStringAttributeKey.ParagraphStyle, style);
}

public sealed partial class MacMainWindow
{
    /// <summary>SHELL-12：AppKit 窗口内背景模糊与独立深灰色层。</summary>
    internal sealed class MacBarMaterial : NSView
    {
        private readonly bool _transparentToHits;

        internal MacBarMaterial(bool transparentToHits = false)
        {
            _transparentToHits = transparentToHits;
            WantsLayer = true;
            Layer!.MasksToBounds = true;
            // AppKit 的公开 NSView.backgroundFilters；当前 .NET 绑定未公开此属性。
            using var blur = new CIGaussianBlur { Radius = (float)DesignTokens.ShellBarBlurRadius };
            using var filters = NSArray.FromNSObjects(blur);
            using var key = new NSString("backgroundFilters");
            SetValueForKey(filters, key);
            Layer.BackgroundColor = OverlayColor.CGColor;
        }

        internal static NSColor OverlayColor =>
            MacDesignColors.Argb(DesignTokens.ColorBarOverlayMac, DesignTokens.ShellBarOverlayOpacity);

        public override bool IsFlipped => true;

        public override NSView? HitTest(CGPoint aPoint) => _transparentToHits ? null : base.HitTest(aPoint);
    }

    /// <summary>
    /// FILM-07@mac：列布局胶片栏顶部的窗口内可变半径模糊层。
    /// 使用公开的 <c>NSView.backgroundFilters</c> 与 Core Image 内置滤镜 <c>CIMaskedVariableBlur</c>：
    /// 交通灯与筛选组主体保持满半径纯模糊，底部过渡带经 smoothstep 平滑归零至首卡停靠线，避免清晰与模糊重影叠加。
    /// </summary>
    internal sealed class FilmstripTopEdgeBlur : NSView
    {
        /// <summary>顶部纯模糊区的目标半径（pt），取自 <c>film.topEdgeBlur.radius</c>。</summary>
        internal const double BlurRadius = DesignTokens.FilmTopEdgeBlurRadius;
        /// <summary>从模糊区底缘（滚动条顶端 / 首卡停靠线）向上平滑过渡到满半径模糊的过渡带高度（pt），取自 <c>film.topEdgeBlur.transitionHeight</c>。</summary>
        internal const double TransitionHeight = DesignTokens.FilmTopEdgeBlurTransitionHeight;

        private int _cachedWidth;
        private int _cachedHeight;
        private int _cachedSolidEnd;

        internal FilmstripTopEdgeBlur()
        {
            WantsLayer = true;
            Layer!.MasksToBounds = true;
        }

        public override bool IsFlipped => true;

        /// <summary>命中完全透传，不拦截滚动、卡片点选或标题栏拖动。</summary>
        public override NSView? HitTest(CGPoint aPoint) => null;

        /// <summary>按当前宽度、总高与纯模糊终点刷新可变模糊遮罩；几何未变时复用已有滤镜。</summary>
        internal void Configure(double width, double height, double solidEnd)
        {
            int widthPt = Math.Max(1, (int)Math.Ceiling(width));
            int heightPt = Math.Max(1, (int)Math.Ceiling(height));
            int solidEndPt = Math.Clamp((int)Math.Round(solidEnd), 0, heightPt);
            if (widthPt == _cachedWidth && heightPt == _cachedHeight && solidEndPt == _cachedSolidEnd)
                return;

            using var mask = CreateSmoothMask(widthPt, heightPt, solidEndPt);
            using var crop = CIFilter.FromName("CICrop");
            using var clamp = CIFilter.FromName("CIAffineClamp");
            using var filter = CIFilter.FromName("CIMaskedVariableBlur");
            if (crop == null || clamp == null || filter == null) return;

            using var rectKey = new NSString("inputRectangle");
            using var cropRect = CIVector.Create(0, 0, widthPt, heightPt);
            crop.SetValueForKey(cropRect, rectKey);

            using var transformKey = new NSString("inputTransform");
            using var identity = new NSAffineTransform();
            clamp.SetValueForKey(identity, transformKey);

            using var radiusKey = new NSString("inputRadius");
            using var maskKey = new NSString("inputMask");
            filter.SetValueForKey(NSNumber.FromDouble(BlurRadius), radiusKey);
            filter.SetValueForKey(mask, maskKey);

            // AppKit 的公开 NSView.backgroundFilters；前置 CICrop + CIAffineClamp 将采样严格限制在胶片栏内部，防止边缘串色。
            using var filters = NSArray.FromNSObjects(crop, clamp, filter);
            using var bgKey = new NSString("backgroundFilters");
            SetValueForKey(filters, bgKey);

            _cachedWidth = widthPt;
            _cachedHeight = heightPt;
            _cachedSolidEnd = solidEndPt;
        }

        /// <summary>
        /// 生成与翻转视图点坐标对齐的灰度遮罩 <see cref="CIImage"/>：
        /// 顶部 <c>[0, solidEnd]</c> 恒为 1（满半径纯模糊），<c>[solidEnd, height]</c> 按 smoothstep 平滑降至 0（完全清晰）。
        /// </summary>
        private static CIImage CreateSmoothMask(int widthPt, int heightPt, int solidEndPt)
        {
            byte[] pixels = new byte[widthPt * heightPt * 4];
            double span = Math.Max(1.0, heightPt - solidEndPt);
            // CGImage 第 0 行位于 CIImage 顶部（即翻转视图底边），因此按 (heightPt - 1 - y) 写入对应行。
            for (int y = 0; y < heightPt; y++)
            {
                double value;
                if (y <= solidEndPt)
                {
                    value = 1.0;
                }
                else
                {
                    double t = Math.Clamp((y - solidEndPt) / span, 0.0, 1.0);
                    value = 1.0 - t * t * (3.0 - 2.0 * t);
                }
                byte channel = (byte)Math.Clamp((int)Math.Round(value * 255.0), 0, 255);
                int row = heightPt - 1 - y;
                int rowOffset = row * widthPt * 4;
                for (int x = 0; x < widthPt; x++)
                {
                    int index = rowOffset + x * 4;
                    pixels[index] = channel;
                    pixels[index + 1] = channel;
                    pixels[index + 2] = channel;
                    pixels[index + 3] = 255;
                }
            }

            using var data = NSData.FromArray(pixels);
            using var provider = new CGDataProvider(data);
            using var colorSpace = CGColorSpace.CreateDeviceRGB();
            using var cgImage = new CGImage(
                widthPt, heightPt, 8, 32, widthPt * 4, colorSpace,
                CGBitmapFlags.PremultipliedLast, provider, null, true, CGColorRenderingIntent.Default);
            return CIImage.FromCGImage(cgImage);
        }
    }
}
