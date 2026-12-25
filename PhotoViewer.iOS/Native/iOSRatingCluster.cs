using CoreGraphics;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 星级控件紧凑态内容视图（RATING-07）：按共享 <see cref="RatingControlGeometry.ResolveCompactStyle"/> 在两种呈现间切换：
/// 1) 星簇态：五颗星（冲突时最前加警示三角）沿胶囊主轴均匀分布，位置取共享 <see cref="RatingControlGeometry.CompactOffset"/>；
///    胶囊变短时字形互相叠压，叠压次序为警示三角在最上、1 号星其次、5 号星在最下，下层字形被上层实心轮廓盖住的部分
///    以 <see cref="CGBlendMode.DestinationOut"/> 降为半透明并向外羽化。
/// 2) 图标 + 数字态：当星簇相邻图标中心距低于 <see cref="RatingControlGeometry.CompactClusterMinStep"/> 时，
///    改为原生 <see cref="UIImageView"/> + 等宽半粗 <see cref="UILabel"/> 显示单枚图标（冲突警示三角或星形），
///    正星（1–5）配当前星级数字（横排左图右数、竖排上图下数），0 星或未评不显示数字、仅单图标居中，
///    按共享 <see cref="RatingControlGeometry.CompactBadgeLayout"/> 在胶囊内双轴视觉居中。
/// 由所在玻璃胶囊的内容区承载，按压时随交互式玻璃一起缩放。
/// </summary>
internal sealed class iOSRatingCluster : UIView
{
    private static readonly UIFont BadgeDigitFont =
        UIFont.MonospacedDigitSystemFontOfSize((nfloat)RatingControlGeometry.CompactBadgeFontSize, UIFontWeight.Semibold)
        ?? throw new InvalidOperationException("系统字体不可用");

    private readonly UIImageView _badgeIcon;
    private readonly UILabel _badgeDigit;
    private int _value;
    private bool _conflict;
    private bool _horizontal = true;
    private RatingCompactStyle? _renderedStyle;
    private string _badgeSymbol = "";

    /// <summary>建立透明、不拦截触摸、尺寸变化即重画的紧凑内容视图。</summary>
    internal iOSRatingCluster() : base(CGRect.Empty)
    {
        BackgroundColor = UIColor.Clear;
        Opaque = false;
        UserInteractionEnabled = false;
        IsAccessibilityElement = false;
        AccessibilityElementsHidden = true;
        ContentMode = UIViewContentMode.Redraw;

        _badgeIcon = new UIImageView(CGRect.Empty)
        {
            ContentMode = UIViewContentMode.Center,
            BackgroundColor = UIColor.Clear,
            UserInteractionEnabled = false,
            Hidden = true,
        };
        _badgeDigit = new UILabel(CGRect.Empty)
        {
            Font = BadgeDigitFont,
            TextAlignment = UITextAlignment.Center,
            BackgroundColor = UIColor.Clear,
            UserInteractionEnabled = false,
            Hidden = true,
        };
        AddSubview(_badgeIcon);
        AddSubview(_badgeDigit);
    }

    /// <summary>当前显示星级（负值按无星级显示）。</summary>
    internal int Value => _value;

    /// <summary>是否显示冲突三角。</summary>
    internal bool Conflict => _conflict;

    /// <summary>主轴是否为水平方向。</summary>
    internal bool Horizontal => _horizontal;

    /// <summary>当前胶囊主轴长度与冲突状态对应的紧凑态视觉呈现。</summary>
    internal RatingCompactStyle Style => RatingControlGeometry.ResolveCompactStyle(
        _horizontal ? (double)Bounds.Width : (double)Bounds.Height, _conflict);

    /// <summary>图标 + 数字模式的图标视图（验收核对几何与可见性）。</summary>
    internal UIImageView BadgeIconView => _badgeIcon;

    /// <summary>图标 + 数字模式的数字标签（验收核对几何、文本与可见性）。</summary>
    internal UILabel BadgeDigitLabel => _badgeDigit;

    /// <summary>图标 + 数字模式当前使用的系统符号名（验收核对冲突/正星/零星图标语义）。</summary>
    internal string BadgeSymbolName => _badgeSymbol;

    /// <summary>刷新显示值、冲突与主轴方向；有变化或呈现模式切换时同步子视图并按需重画。</summary>
    /// <param name="value">当前星级。</param>
    /// <param name="conflict">是否冲突。</param>
    /// <param name="horizontal">主轴是否水平。</param>
    internal void Update(int value, bool conflict, bool horizontal)
    {
        bool changed = _value != value || _conflict != conflict || _horizontal != horizontal;
        _value = value;
        _conflict = conflict;
        _horizontal = horizontal;
        SyncBadge();
        if (changed && Style == RatingCompactStyle.Cluster) SetNeedsDisplay();
    }

    /// <summary>尺寸变化时重新判定星簇/图标加数字模式并按需落位图标与数字。</summary>
    public override void LayoutSubviews()
    {
        base.LayoutSubviews();
        SyncBadge();
    }

    /// <summary>条目中心（本视图坐标）：1–5 为星，0 为冲突三角。</summary>
    /// <param name="item">簇内条目。</param>
    /// <returns>字形中心点。</returns>
    internal CGPoint ItemCenter(int item)
    {
        double width = (double)Bounds.Width;
        double height = (double)Bounds.Height;
        double offset = RatingControlGeometry.CompactOffset(item, _conflict, _horizontal, _horizontal ? width : height);
        return _horizontal ? new CGPoint(width / 2 + offset, height / 2) : new CGPoint(width / 2, height / 2 + offset);
    }

    /// <summary>星簇态自下而上逐个画字形：先按本字形实心轮廓减淡已画的下层，再画本字形；图标加数字态由子视图承担。</summary>
    /// <param name="rect">重画区域。</param>
    public override void Draw(CGRect rect)
    {
        if (Style != RatingCompactStyle.Cluster) return;
        double size = RatingControlGeometry.CompactGlyph;
        var silhouette = iOSSymbols.Symbol(iOSSymbols.RatingStarFilled, size);
        bool bottom = true;
        for (int item = RatingControlGeometry.SlotCount - 1; item >= (_conflict ? 0 : 1); item--)
        {
            bool triangle = item == 0;
            bool lit = !triangle && item <= Math.Max(0, _value);
            var glyph = triangle ? iOSSymbols.Symbol(iOSSymbols.RatingWarning, size) : lit ? silhouette : iOSSymbols.Symbol(iOSSymbols.RatingStar, size);
            var color = triangle
                ? iOSColors.FromToken(DesignTokens.ColorStarConflict)
                : lit ? iOSColors.FromToken(DesignTokens.ColorStarOn) : UIColor.TertiaryLabel;
            var center = ItemCenter(item);
            if (!bottom)
            {
                var mask = triangle ? glyph : silhouette;
                foreach (var (grow, alpha) in RatingControlGeometry.CompactOcclusionPasses)
                    mask.Draw(GlyphRect(mask, center, grow), CGBlendMode.DestinationOut, (nfloat)alpha);
            }
            glyph.ApplyTintColor(color).Draw(GlyphRect(glyph, center, 1));
            bottom = false;
        }
    }

    /// <summary>
    /// 按当前胶囊尺寸与冲突状态同步星簇 / 图标加数字呈现：
    /// 图标加数字态取大写字高参与共享视觉居中排版，避免字体上下行距留白导致竖排间距失衡或横排偏心。
    /// </summary>
    private void SyncBadge()
    {
        var style = Style;
        bool badge = style == RatingCompactStyle.Badge;
        if (_renderedStyle != style)
        {
            _renderedStyle = style;
            _badgeIcon.Hidden = !badge;
            _badgeDigit.Hidden = !badge;
            SetNeedsDisplay();
        }
        if (!badge) return;

        int display = Math.Clamp(_value, 0, RatingControlGeometry.SlotCount - 1);
        bool showDigit = display > 0;
        string symbol = _conflict
            ? iOSSymbols.RatingWarning
            : showDigit ? iOSSymbols.RatingStarFilled : iOSSymbols.RatingStar;
        if (!string.Equals(_badgeSymbol, symbol, StringComparison.Ordinal))
        {
            _badgeSymbol = symbol;
            _badgeIcon.Image = iOSSymbols.Symbol(symbol, RatingControlGeometry.CompactGlyph);
        }
        _badgeIcon.TintColor = _conflict
            ? iOSColors.FromToken(DesignTokens.ColorStarConflict)
            : showDigit ? iOSColors.FromToken(DesignTokens.ColorStarOn) : UIColor.SecondaryLabel;
        _badgeDigit.Hidden = !showDigit;
        if (showDigit)
        {
            _badgeDigit.Text = display.ToString();
            _badgeDigit.TextColor = UIColor.Label;
        }

        double width = (double)Bounds.Width;
        double height = (double)Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var iconSize = _badgeIcon.Image?.Size
            ?? new CGSize(RatingControlGeometry.CompactGlyph, RatingControlGeometry.CompactGlyph);
        double iconWidth = (double)iconSize.Width;
        double iconHeight = (double)iconSize.Height;
        double lineHeight = (double)BadgeDigitFont.LineHeight;
        double capHeight = (double)BadgeDigitFont.CapHeight;
        double capTop = (double)(BadgeDigitFont.Ascender - BadgeDigitFont.CapHeight);
        double digitWidth = showDigit
            ? Math.Ceiling((double)_badgeDigit.SizeThatFits(new CGSize(64, lineHeight)).Width)
            : 0;
        var rects = RatingControlGeometry.CompactBadgeLayout(
            width, height, _horizontal, iconWidth, iconHeight, digitWidth, capHeight, showDigit);
        iOSViewGeometry.SetRectIfNeeded(_badgeIcon,
            new CGRect(rects.Icon.X, rects.Icon.Y, rects.Icon.Width, rects.Icon.Height));
        if (showDigit)
        {
            iOSViewGeometry.SetRectIfNeeded(_badgeDigit,
                new CGRect(rects.Digit.X, rects.Digit.Y - capTop, rects.Digit.Width, lineHeight));
        }
    }

    /// <summary>以中心点与放大倍数求字形绘制矩形（保持符号自身尺寸比例）。</summary>
    /// <param name="image">符号图。</param>
    /// <param name="center">中心点。</param>
    /// <param name="grow">相对符号自身尺寸的放大倍数。</param>
    /// <returns>绘制矩形。</returns>
    private static CGRect GlyphRect(UIImage image, CGPoint center, double grow)
    {
        double width = (double)image.Size.Width * grow;
        double height = (double)image.Size.Height * grow;
        return new CGRect((double)center.X - width / 2, (double)center.Y - height / 2, width, height);
    }
}
