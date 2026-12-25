using PhotoViewer.Core.Design;

namespace PhotoViewer.Shared;

/// <summary>胶片卡片档位（FILM-05）。</summary>
public enum FilmCardTier
{
    /// <summary>大档：单层卡片，含方形照片区、右上「抖」标、文件名、第二行与六格星级。</summary>
    Large,

    /// <summary>小档：单层卡片，含方形照片区、右下星级胶囊、右上抖动圆与一行文件名。</summary>
    Small,
}

/// <summary>
/// 胶片卡片两档的平台中立几何（FILM-02 / FILM-05）：卡片公式派生尺寸、同心圆角、显式卡片间距、
/// 步长、选档与可见容量，以及按形态分层的容器内边距与单轴列表文档/卡片矩形。
/// 卡片自身外边距与间距按卡片档位定，容器内边距按形态定。
/// </summary>
public static class FilmCardGeometry
{
    /// <summary>胶片条主轴至少要放下的卡片数；放不下 5 张大档即改用小档。</summary>
    public const int MinVisible = 5;

    /// <summary>卡片宽（缩略图边长 + 2 × 上左右边距）。</summary>
    public static double Width(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardWidth : DesignTokens.FilmCardSmallWidth;

    /// <summary>卡片高（上边距 + 缩略图边长 + 底部信息区高）。</summary>
    public static double Height(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardHeight : DesignTokens.FilmCardSmallHeight;

    /// <summary>卡片底部信息区高（<c>film.card.infoHeight</c> / <c>film.card.small.infoHeight</c>）。</summary>
    public static double InfoHeight(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardInfoHeight : DesignTokens.FilmCardSmallInfoHeight;

    /// <summary>核心缩略图正方形边长。</summary>
    public static double ThumbSize(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmThumbSize : DesignTokens.FilmCardSmallThumbSize;

    /// <summary>卡片上、左、右等宽边距。</summary>
    public static double ThumbInset(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardThumbInset : DesignTokens.FilmCardSmallThumbInset;

    /// <summary>缩略图区圆角（与叠压角标同心）。</summary>
    public static double ThumbCornerRadius(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmThumbCornerRadius : DesignTokens.FilmCardSmallThumbCornerRadius;

    /// <summary>卡片底板圆角（与缩略图区同心）。</summary>
    public static double CornerRadius(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardCornerRadius : DesignTokens.FilmCardSmallCornerRadius;

    /// <summary>文件名文本宽（与缩略图同宽）。</summary>
    public static double NameWidth(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardNameWidth : DesignTokens.FilmCardSmallNameWidth;

    /// <summary>相邻卡片沿主轴的显式间距。</summary>
    public static double Spacing(FilmCardTier tier)
        => tier == FilmCardTier.Large ? DesignTokens.FilmCardSpacing : DesignTokens.FilmCardSmallSpacing;

    /// <summary>主轴前导内边距，按屏幕形态取值。</summary>
    public static double MainLead(FilmCardTier tier, bool horizontal, bool? phone = null)
        => (phone ?? (tier == FilmCardTier.Small))
            ? DesignTokens.ShellPhoneRowInset
            : (horizontal ? DesignTokens.FilmListPadLeft : DesignTokens.FilmListPadTop);

    /// <summary>主轴尾随内边距，按屏幕形态取值。</summary>
    public static double MainTrail(FilmCardTier tier, bool horizontal, bool? phone = null)
        => (phone ?? (tier == FilmCardTier.Small))
            ? DesignTokens.ShellPhoneRowInset
            : (horizontal ? DesignTokens.FilmListPadRight : DesignTokens.FilmListPadBottom);

    /// <summary>交叉轴前导内边距，按屏幕形态取值。</summary>
    public static double CrossLead(FilmCardTier tier, bool horizontal, bool? phone = null)
        => (phone ?? (tier == FilmCardTier.Small))
            ? DesignTokens.ShellPhoneRowInset
            : (horizontal ? DesignTokens.FilmListPadTop : CenteredInset);

    /// <summary>交叉轴尾随内边距，按屏幕形态取值。</summary>
    public static double CrossTrail(FilmCardTier tier, bool horizontal, bool? phone = null)
        => (phone ?? (tier == FilmCardTier.Small))
            ? DesignTokens.ShellPhoneRowInset
            : (horizontal ? DesignTokens.FilmListPadBottom : CenteredInset);

    /// <summary>胶片条带厚（交叉轴总长 = 卡片对应轴尺寸 + 容器交叉轴两侧内边距）。</summary>
    public static double BandThickness(FilmCardTier tier, bool horizontal, bool? phone = null)
        => (horizontal ? Height(tier) : Width(tier)) + CrossLead(tier, horizontal, phone) + CrossTrail(tier, horizontal, phone);

    /// <summary>主轴步长：卡片长度 + 显式间距。</summary>
    public static double Step(FilmCardTier tier, bool horizontal)
        => (horizontal ? Width(tier) : Height(tier)) + Spacing(tier);

    /// <summary>
    /// 手机形态按胶片条主轴长度选档：扣掉手机形态主轴两端内边距（2 × <c>shell.phone.rowInset</c>）后
    /// 仍放得下 <see cref="MinVisible"/> 张大档卡片步长就用大档，否则用小档。
    /// </summary>
    public static FilmCardTier ResolveTier(double mainLength, bool horizontal)
    {
        double usable = mainLength - MainLead(FilmCardTier.Large, horizontal, phone: true)
            - MainTrail(FilmCardTier.Large, horizontal, phone: true);
        return usable >= MinVisible * Step(FilmCardTier.Large, horizontal) - 1e-6
            ? FilmCardTier.Large
            : FilmCardTier.Small;
    }

    /// <summary>
    /// 整条胶片条能同时容纳的卡片数：按整条主轴长度除以步长向下取整。手机胶片条贯穿屏幕、
    /// 卡片可滚到按钮下方，因此按整条长度计而不扣主轴内边距。
    /// </summary>
    /// <param name="mainLength">胶片条沿主轴的整条长度。</param>
    /// <param name="tier">卡片档位。</param>
    /// <param name="horizontal">胶片条是否横向。</param>
    /// <returns>可见卡片数（不为负）。</returns>
    public static int VisibleCapacity(double mainLength, FilmCardTier tier, bool horizontal)
    {
        double step = Step(tier, horizontal);
        return step <= 0 ? 0 : Math.Max(0, (int)Math.Floor(mainLength / step));
    }

    /// <summary>首项沿主轴的起点：横向在内容宽度内居中（至少保留前导内边距），纵向固定前导内边距。</summary>
    /// <param name="tier">卡片档位。</param>
    /// <param name="horizontal">列表是否横向。</param>
    /// <param name="contentMain">文档沿主轴的长度。</param>
    /// <param name="count">项目数。</param>
    /// <returns>第一项的主轴起点。</returns>
    public static double ItemStart(FilmCardTier tier, bool horizontal, double contentMain, int count, bool? phone = null)
        => horizontal
            ? Math.Max(MainLead(tier, true, phone), (contentMain - count * Step(tier, true) + Spacing(tier)) / 2)
            : MainLead(tier, false, phone);

    /// <summary>文档尺寸：只在主轴延伸，空列表与短列表仍至少覆盖原生裁剪视口。</summary>
    /// <param name="tier">卡片档位。</param>
    /// <param name="horizontal">列表是否横向。</param>
    /// <param name="viewportWidth">裁剪视口宽度。</param>
    /// <param name="viewportHeight">裁剪视口高度。</param>
    /// <param name="count">项目数。</param>
    /// <param name="phone">是否手机形态内边距（缺省按小档判定）。</param>
    /// <returns>文档尺寸。</returns>
    public static (double Width, double Height) ContentSize(FilmCardTier tier, bool horizontal,
        double viewportWidth, double viewportHeight, int count, bool? phone = null)
    {
        double length = count == 0 ? 0 : count * Step(tier, horizontal) - Spacing(tier)
            + MainLead(tier, horizontal, phone) + MainTrail(tier, horizontal, phone);
        return horizontal
            ? (Math.Max(viewportWidth, length), viewportHeight)
            : (viewportWidth, Math.Max(viewportHeight, length));
    }

    /// <summary>单个卡片在文档中的矩形。</summary>
    /// <param name="tier">卡片档位。</param>
    /// <param name="horizontal">列表是否横向。</param>
    /// <param name="index">项目索引。</param>
    /// <param name="count">项目数。</param>
    /// <param name="contentWidth">文档宽度（横向项起点与纵向跨轴居中都要用）。</param>
    /// <param name="phone">是否手机形态内边距（缺省按小档判定）。</param>
    /// <returns>卡片矩形。</returns>
    public static (double X, double Y, double Width, double Height) ItemFrame(FilmCardTier tier, bool horizontal,
        int index, int count, double contentWidth, bool? phone = null)
        => horizontal
            ? (ItemStart(tier, true, contentWidth, count, phone) + index * Step(tier, true),
                CrossLead(tier, true, phone), Width(tier), Height(tier))
            : (Math.Max(0, (contentWidth - Width(tier)) / 2),
                MainLead(tier, false, phone) + index * Step(tier, false), Width(tier), Height(tier));

    /// <summary>大档卡片在文件栏内纵向居中的两侧内边距。</summary>
    private static double CenteredInset => (MainScreenLayout.FileBarContentWidth - DesignTokens.FilmCardWidth) / 2;
}
