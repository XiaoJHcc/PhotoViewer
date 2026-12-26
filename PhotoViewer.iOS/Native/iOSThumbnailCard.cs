using CoreGraphics;
using CoreText;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Shared;
using System.ComponentModel;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 胶片栏卡片（[FILM-05]）两档共用单层圆角底板、无描边结构。
/// 大档含方形照片区、文件名、第二行（拍摄时间）、六格星级、右上角「抖」标；
/// 小档含方形照片区、一行文件名、照片区右下角星级胶囊与右上角抖动圆。
/// 几何全部取共享 <see cref="FilmCardGeometry"/> 的固定内部 frame 与 <see cref="DesignTokens"/>，便于程序化对拍。
/// <para>输入分流：大档星排只挂收间接指针、且只在星排矩形内接收的点按识别器——指针点星写值不选中卡片，
/// 手指落在星排上落到整卡选择按钮只选中不写值；小档没有逐星目标。</para>
/// <para>长按（两档）与指针辅助点按打开星级弹窗，同一次触摸可以继续滑到弹窗星排上取值；卡片无上下文菜单。</para>
/// 组级星级冲突（RATING-04）时大档 0 号槽位画 <c>exclamationmark.triangle.fill</c>（<c>color.star.conflict</c>），
/// 指针点按打开星级弹窗（按来源逐条写回）、不写值；小档由同一枚红色三角直接替换金星位置。
/// </summary>
[Register("PViOSThumbnailCard")]
internal sealed class iOSThumbnailCard : UICollectionViewCell
{
    /// <summary>大档内部尺寸令牌；六格星排与文件名同轴、在卡片内水平居中。</summary>
    private const double ImageSize = DesignTokens.FilmThumbSize, StarSize = DesignTokens.FilmCardStarSize;
    /// <summary>大档第二行柱状条宽度（与第二行文字同宽）。</summary>
    private const double SecondLineWidth = DesignTokens.FilmCardSecondLineWidth;
    /// <summary>
    /// 小档角标与抖动点的内容留白与字形间距；<see cref="BadgeGlyph"/> 是角标字形的设计槽位，
    /// 与角标字号同值——字形按自身点数居中放进槽位，不因方框小而缩图。
    /// </summary>
    private const double BadgePadding = 2, BadgeGlyph = 8, BadgeGap = 1;
    /// <summary>占位字形取不到图像时的兜底边长（与占位方框原口径一致）。</summary>
    private const double PlaceholderGlyphFallback = 24;
    /// <summary>大档与小档文件名、角标数字字体（系统字体不可用时直接报错）。</summary>
    private static readonly UIFont LargeNameFont =
        UIFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardNameFontSize, UIFontWeight.Semibold)
        ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly UIFont SmallNameFont =
        UIFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardSmallNameFontSize, UIFontWeight.Semibold)
        ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly UIFont LargeTagFont =
        UIFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardFormatTagFontSize, UIFontWeight.Bold)
        ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly UIFont SmallTagFont =
        UIFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardSmallFormatTagFontSize, UIFontWeight.Bold)
        ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly UIFont BadgeDigitFont =
        UIFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardSmallBadgeFontSize, UIFontWeight.Bold)
        ?? throw new InvalidOperationException("系统字体不可用");
    /// <summary>托管常驻集合：复用池里的卡片由 UIKit 原生持有，托管实例被回收会导致身份与订阅丢失。</summary>
    private static readonly HashSet<iOSThumbnailCard> LiveCells = [];
    private UIView _surface = null!;
    private UIImageView _thumbnail = null!;
    private UIImageView _placeholder = null!;
    private UIActivityIndicatorView _progress = null!;
    private CardNameLabel _name = null!;
    private UILabel _date = null!;
    private UIView _secondLineBar = null!;
    private UIView _secondLineFill = null!;
    private UIView _shake = null!;
    private UIImageView _shakeIcon = null!;
    private UIButton _select = null!;
    private UIImageView[] _stars = null!;
    private UIView _smallBadge = null!;
    private UIImageView _smallBadgeTriangle = null!;
    private UIImageView _smallBadgeStar = null!;
    private UILabel _smallBadgeDigit = null!;
    private UIView _shakeDot = null!;
    private UIImageView _shakeDotIcon = null!;
    private UIButton _shakeHit = null!;
    private UITapGestureRecognizer _starPointerTap = null!;
    private StarTapDelegate _starTapDelegate = null!;
    private UITapGestureRecognizer _secondaryTap = null!;
    private UILongPressGestureRecognizer _longPress = null!;
    private FilmCardTier _tier = FilmCardTier.Large;
    private ImageFile? _file;
    private DecodedImage? _lastThumbnail;
    private UIImage? _nativeThumbnail;
    private Action<ImageFile>? _selectFile;
    private Action<ImageFile, int>? _rate;
    private Action<ImageFile, UIView>? _ratingPopupRequested;
    private Action<ImageFile, UIView>? _shakePopupRequested;
    private Action<iOSThumbnailCard, UIGestureRecognizerState, CGPoint>? _longPressCallback;
    private string? _secondLineText;
    private double? _secondLineProgress;
    private bool _showRating = true;
    /// <summary>0 号槽位当前字形：冲突为警示三角，非冲突为清零叉。</summary>
    private string _clearSymbol = iOSSymbols.RatingClear;
    /// <summary>选中态取主图身份（相似聚类）还是列表锚点（胶片栏）。</summary>
    private bool _selectByDisplayedImage;

    /// <summary>卡片当前绑定的业务身份（验收核对视图与顺序不错位）。</summary>
    internal ImageFile? BoundFile => _file;
    /// <summary>是否处于当前项高亮态（身份来自共享 <see cref="ImageFile.IsCurrent"/>）。</summary>
    internal bool IsHighlighted { get; private set; }
    /// <summary>整卡选择按钮（点选只改当前照片，由调用方保证不主动居中）。</summary>
    internal UIButton SelectButton => _select;
    /// <summary>0–5 星级字形，索引即星级（大档纯显示，指针点按经识别器分流）。</summary>
    internal IReadOnlyList<UIImageView> StarViews => _stars;
    /// <summary>卡片内容面即整张底板。</summary>
    internal UIView Surface => _surface;
    /// <summary>方形照片区。</summary>
    internal UIView ThumbnailView => _thumbnail;
    /// <summary>小档照片区右下角的星级角标（大档隐藏）。</summary>
    internal UIView SmallRatingBadge => _smallBadge;
    /// <summary>小档角标里的冲突警示三角。</summary>
    internal UIImageView SmallRatingWarning => _smallBadgeTriangle;
    /// <summary>小档角标里的金色实心星。</summary>
    internal UIImageView SmallRatingStar => _smallBadgeStar;
    /// <summary>小档角标里的星级数字。</summary>
    internal UILabel SmallRatingDigit => _smallBadgeDigit;
    /// <summary>小档照片区右上角的抖动点（大档用「抖」字徽标，本视图隐藏）。</summary>
    internal UIView ShakeDot => _shakeDot;
    /// <summary>第二行覆盖文字（相似聚类为百分比；null 表示显示拍摄时间）。</summary>
    internal string? SecondLineText => _secondLineText;
    /// <summary>第二行柱状条占比（null 表示不显示柱状条）。</summary>
    internal double? SecondLineProgress => _secondLineProgress;
    /// <summary>第二行柱状条是否可见。</summary>
    internal bool IsSecondLineBarVisible => !_secondLineBar.Hidden;
    /// <summary>0 号槽位当前字形名称（RATING-04：冲突 <c>exclamationmark.triangle.fill</c>，否则 <c>xmark</c>）。</summary>
    internal string ClearRatingSymbol => _clearSymbol;

    /// <summary>卡片档位；换档立即重排内部几何并刷新一轮显隐（外框尺寸由胶片栏布局给出）。</summary>
    internal FilmCardTier Tier
    {
        get => _tier;
        set
        {
            if (_tier == value) return;
            _tier = value;
            if (_file != null) Refresh();
            else ApplyTierLayout();
        }
    }

    /// <summary>原生复用池按 frame 构造卡片。</summary>
    /// <param name="frame">卡片外框。</param>
    [Export("initWithFrame:")]
    public iOSThumbnailCard(CGRect frame) : base(frame) => InitializeView();

    /// <summary>平台创建原生实例后由运行时按句柄构造托管包装。</summary>
    /// <param name="handle">原生句柄。</param>
    public iOSThumbnailCard(ObjCRuntime.NativeHandle handle) : base(handle) => InitializeView();

    /// <summary>幂等建卡：多构造入口与托管包装重建都只建一次子视图。</summary>
    private void InitializeView()
    {
        if (_surface != null) return;
        LiveCells.Add(this);
        ContentView.BackgroundColor = UIColor.Clear;
        _surface = new UIView(new CGRect(0, 0, FilmCardGeometry.Width(FilmCardTier.Large),
            FilmCardGeometry.Height(FilmCardTier.Large)));
        _surface.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmCardBackground);
        _surface.Layer.BorderWidth = 0;
        _surface.Layer.MasksToBounds = true;
        ContentView.AddSubview(_surface);
        _thumbnail = new UIImageView(new CGRect(DesignTokens.FilmCardThumbInset, DesignTokens.FilmCardThumbInset, ImageSize, ImageSize));
        _thumbnail.ContentMode = UIViewContentMode.ScaleAspectFit;
        _thumbnail.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmThumbnailWell);
        _thumbnail.Layer.MasksToBounds = true;
        // FILM-05：占位字形取桌面同一字号（film.card.placeholderGlyph.fontSize），并按字形自身尺寸居中落在
        // 照片区：ScaleToFill 会把非方形字形拉伸变形，AspectFit 会因方框比字形窄而缩小；
        // 取原尺寸后照片区与卡片外框都不变。
        _placeholder = new UIImageView(CGRect.Empty)
        {
            Image = iOSSymbols.Symbol(iOSSymbols.PhotoPlaceholder, DesignTokens.FilmCardPlaceholderGlyphFontSize),
            ContentMode = UIViewContentMode.Center,
            TintColor = UIColor.TertiaryLabel,
        };
        _progress = new UIActivityIndicatorView(new CGRect(0, 0, DesignTokens.FilmCardLoadingSize, DesignTokens.FilmCardLoadingSize))
        {
            HidesWhenStopped = true,
        };
        _name = new CardNameLabel(new CGRect(DesignTokens.FilmCardThumbInset, DesignTokens.FilmCardNameY,
            DesignTokens.FilmCardNameWidth, DesignTokens.FilmCardNameHeight))
        {
            Font = LargeNameFont,
            TextColor = iOSColors.FromToken(DesignTokens.ColorFilmCardName),
            TextAlignment = UITextAlignment.Center,
            LineBreakMode = UILineBreakMode.TailTruncation,
            BackgroundColor = UIColor.Clear,
        };
        _date = Label(new CGRect(DesignTokens.FilmCardThumbInset, DesignTokens.FilmCardSecondLineY,
            SecondLineWidth, DesignTokens.FilmCardSecondLineHeight),
            DesignTokens.FilmCardSecondLineFontSize, UIFontWeight.Bold);
        _secondLineBar = new UIView(new CGRect(DesignTokens.FilmCardThumbInset, DesignTokens.FilmCardSecondLineY,
            SecondLineWidth, DesignTokens.FilmCardSecondLineHeight));
        _secondLineBar.BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmCardSecondLineTrack);
        _secondLineBar.Layer.CornerRadius = (nfloat)DesignTokens.FilmCardSecondLineBarCornerRadius;
        _secondLineBar.Layer.MasksToBounds = true;
        _secondLineFill = new UIView(new CGRect(0, 0, 0, DesignTokens.FilmCardSecondLineHeight))
        {
            BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmCardSecondLineFill),
        };
        _secondLineBar.AddSubview(_secondLineFill);
        _secondLineBar.Hidden = true;
        // FILM-05：大档右上角抖动图标徽标，半透黑同心圆角矩形内居中承载星级同尺橙黄 film.shake 图标（无投影）。
        _shake = new UIView(new CGRect(0, 0, DesignTokens.FilmCardBadgeSize, DesignTokens.FilmCardBadgeSize))
        {
            BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmCardSmallBadgeBackground),
            UserInteractionEnabled = false,
            AccessibilityLabel = Strings.Rating.CardShake,
        };
        _shake.Layer.CornerRadius = (nfloat)DesignTokens.FilmCardBadgeCornerRadius;
        _shake.Layer.MasksToBounds = true;
        _shakeIcon = new UIImageView(CGRect.Empty)
        {
            Image = iOSSymbols.Symbol(iOSSymbols.FilmShake, DesignTokens.FilmCardBadgeFontSize),
            ContentMode = UIViewContentMode.Center,
            BackgroundColor = UIColor.Clear,
            TintColor = iOSColors.FromToken(DesignTokens.ColorFilmShakeBadge),
            UserInteractionEnabled = false,
        };
        _shake.AddSubview(_shakeIcon);
        _select = new UIButton(new CGRect(0, 0, FilmCardGeometry.Width(FilmCardTier.Large),
            FilmCardGeometry.Height(FilmCardTier.Large)));
        _select.BackgroundColor = UIColor.Clear;
        _select.IsAccessibilityElement = true;
        _select.AccessibilityLabel = Strings.Rating.CardSelect;
        _stars = new UIImageView[RatingControlGeometry.SlotCount];
        var starShadowColor = iOSColors.FromToken(DesignTokens.ColorFilmCardSelectedStarShadow).CGColor;
        for (int rating = 0; rating < _stars.Length; rating++)
        {
            var glyph = new UIImageView(CGRect.Empty)
            {
                ContentMode = UIViewContentMode.Center,
                UserInteractionEnabled = false,
                BackgroundColor = UIColor.Clear,
            };
            glyph.Layer.ShadowColor = starShadowColor;
            glyph.Layer.ShadowRadius = (nfloat)DesignTokens.FilmCardStarShadowBlur;
            glyph.Layer.ShadowOffset = new CGSize(0, (nfloat)DesignTokens.FilmCardStarShadowOffsetY);
            glyph.Layer.ShadowOpacity = 0f;
            glyph.Layer.MasksToBounds = false;
            _stars[rating] = glyph;
        }
        // 小档角标：黑色半透明胶囊，内容为金星（冲突时由红色警示三角直接替换）+ 数字。
        _smallBadge = new UIView(CGRect.Empty)
        {
            BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmCardSmallBadgeBackground),
            UserInteractionEnabled = false,
        };
        _smallBadge.Layer.CornerRadius = (nfloat)(DesignTokens.FilmCardSmallBadgeHeight / 2);
        _smallBadgeTriangle = new UIImageView(CGRect.Empty)
        {
            ContentMode = UIViewContentMode.Center,
            UserInteractionEnabled = false,
            BackgroundColor = UIColor.Clear,
        };
        _smallBadgeStar = new UIImageView(CGRect.Empty)
        {
            ContentMode = UIViewContentMode.Center,
            UserInteractionEnabled = false,
            BackgroundColor = UIColor.Clear,
            Image = iOSSymbols.Symbol(iOSSymbols.RatingStarFilled, DesignTokens.FilmCardSmallBadgeFontSize),
            TintColor = iOSColors.FromToken(DesignTokens.ColorStarOn),
        };
        _smallBadgeDigit = new UILabel(CGRect.Empty)
        {
            Font = BadgeDigitFont,
            TextColor = UIColor.White,
            TextAlignment = UITextAlignment.Center,
            BackgroundColor = UIColor.Clear,
        };
        _smallBadge.AddSubview(_smallBadgeTriangle);
        _smallBadge.AddSubview(_smallBadgeStar);
        _smallBadge.AddSubview(_smallBadgeDigit);
        // FILM-05：小档右上角正圆抖动背景（与右下星级同款半透黑底衬、直径 12 与缩略图 8pt 圆角同心），
        // 内含无投影橙黄 film.shake 图标；横宽双圆符号按 7pt 居中落入正圆，避免贴边。
        _shakeDot = new UIView(CGRect.Empty)
        {
            BackgroundColor = iOSColors.FromToken(DesignTokens.ColorFilmCardSmallBadgeBackground),
            UserInteractionEnabled = false,
        };
        _shakeDot.Layer.CornerRadius = (nfloat)(DesignTokens.FilmCardSmallShakeDotSize / 2);
        _shakeDotIcon = new UIImageView(CGRect.Empty)
        {
            Image = iOSSymbols.Symbol(iOSSymbols.FilmShake, DesignTokens.FilmCardSmallBadgeFontSize - 1),
            ContentMode = UIViewContentMode.Center,
            BackgroundColor = UIColor.Clear,
            TintColor = iOSColors.FromToken(DesignTokens.ColorFilmShakeBadge),
            UserInteractionEnabled = false,
        };
        _shakeDot.AddSubview(_shakeDotIcon);
        _surface.AddSubview(_thumbnail);
        _surface.AddSubview(_placeholder);
        _surface.AddSubview(_progress);
        _surface.AddSubview(_name);
        _surface.AddSubview(_secondLineBar);
        _surface.AddSubview(_date);
        _surface.AddSubview(_shake);
        _surface.AddSubview(_smallBadge);
        _surface.AddSubview(_shakeDot);
        foreach (var glyph in _stars) _surface.AddSubview(glyph);
        // 选择按钮覆盖整卡占位区；大档星排由只收间接指针的点按识别器分流，手指仍落到整卡选择。
        _surface.AddSubview(_select);
        _select.TouchUpInside += (_, _) => { if (_file != null) _selectFile?.Invoke(_file); };
        // FILM-05：抖动图标独立命中按钮位于整卡选择之上，点击只弹抖动浮层、不切主图。
        _shakeHit = new UIButton(CGRect.Empty)
        {
            BackgroundColor = UIColor.Clear,
            AccessibilityLabel = Strings.Rating.CardShake,
            Hidden = true,
        };
        _shakeHit.TouchUpInside += (_, _) =>
        {
            if (_file is { IsShake: true })
                _shakePopupRequested?.Invoke(_file, _tier == FilmCardTier.Small ? _shakeDot : _shake);
        };
        _surface.AddSubview(_shakeHit);

        _starTapDelegate = new StarTapDelegate(this);
        _starPointerTap = new UITapGestureRecognizer(OnStarPointerTap)
        {
            AllowedTouchTypes = [NSNumber.FromInt64((long)UITouchType.IndirectPointer)],
            Delegate = _starTapDelegate,
        };
        _surface.AddGestureRecognizer(_starPointerTap);
        // 指针辅助点按（右键/两指点按）与长按同义：打开星级弹窗。
        _secondaryTap = new UITapGestureRecognizer(OnSecondaryClick)
        {
            ButtonMaskRequired = UIEventButtonMask.Secondary,
        };
        _surface.AddGestureRecognizer(_secondaryTap);
        _longPress = new UILongPressGestureRecognizer(OnLongPress)
        {
            MinimumPressDuration = DesignTokens.MotionRatingLongPress / 1000.0,
        };
        ContentView.AddGestureRecognizer(_longPress);
        ApplyTierLayout();
    }

    /// <summary>居中原生标签（尾部截断，超宽文件名先截断显示，完整名走星级弹窗入口）。</summary>
    /// <param name="frame">标签 frame。</param>
    /// <param name="fontSize">字号。</param>
    /// <param name="weight">字重。</param>
    /// <returns>配置完成的标签。</returns>
    private static UILabel Label(CGRect frame, double fontSize, UIFontWeight weight)
        => new(frame)
        {
            Font = UIFont.SystemFontOfSize((nfloat)fontSize, weight)!,
            TextColor = iOSColors.FromToken(DesignTokens.ColorFilmCardName),
            TextAlignment = UITextAlignment.Center,
            LineBreakMode = UILineBreakMode.TailTruncation,
            BackgroundColor = UIColor.Clear,
        };

    /// <summary>绑定业务身份：重挂模型订阅、设置星级显隐并立即刷新一次。</summary>
    /// <param name="file">卡片对应的照片。</param>
    /// <param name="showRating">是否显示星级（大档星排与小档角标都受它控制）。</param>
    /// <param name="select">整卡点选回调。</param>
    /// <param name="rate">星级写回回调（指针点星、长按滑动提交都走它）。</param>
    /// <param name="secondLineText">第二行文字；null 显示拍摄时间。</param>
    /// <param name="secondLineProgress">第二行柱状条占比（0~1）；null 只显示文字（相似聚类用 75% 起的占比）。</param>
    /// <param name="selectByDisplayedImage">选中态取 <see cref="ImageFile.IsCurrentImage"/>（相似聚类面板）而非列表锚点 <see cref="ImageFile.IsCurrent"/>（胶片栏）。</param>
    /// <param name="ratingPopup">打开星级弹窗（冲突三角、指针辅助点按），锚点为整张卡片。</param>
    /// <param name="longPress">长按手势（宿主把同一次触摸延续到弹窗星排上）。</param>
    public void Bind(ImageFile file, bool showRating, Action<ImageFile> select, Action<ImageFile, int> rate,
        string? secondLineText = null, double? secondLineProgress = null, bool selectByDisplayedImage = false,
        Action<ImageFile, UIView>? ratingPopup = null,
        Action<iOSThumbnailCard, UIGestureRecognizerState, CGPoint>? longPress = null,
        Action<ImageFile, UIView>? shakePopup = null)
    {
        if (_file != null) _file.PropertyChanged -= OnFileChanged;
        _file = file;
        _selectFile = select;
        _rate = rate;
        _ratingPopupRequested = ratingPopup;
        _shakePopupRequested = shakePopup;
        _longPressCallback = longPress;
        _secondLineText = secondLineText;
        _secondLineProgress = secondLineProgress;
        _selectByDisplayedImage = selectByDisplayedImage;
        _showRating = showRating;
        _lastThumbnail = null;
        file.PropertyChanged += OnFileChanged;
        Refresh();
    }

    /// <summary>模型事件封送到主线程，消费前再次核对复用后的绑定。</summary>
    /// <param name="sender">事件源（照片）。</param>
    /// <param name="args">属性变化参数。</param>
    private void OnFileChanged(object? sender, PropertyChangedEventArgs args)
        => UiDispatcher.Post(() => { if (ReferenceEquals(sender, _file)) Refresh(); });

    /// <summary>更新高亮底色、文字、星级与已有抖动结果，不触发任何推理。</summary>
    private void Refresh()
    {
        if (_file == null) return;
        bool small = _tier == FilmCardTier.Small;
        _date.Text = _secondLineText ?? ShotTimeText.FormatShortShotTime(_file.PhotoDate) ?? "";
        _secondLineBar.Hidden = small || _secondLineProgress == null;
        _date.Hidden = small;
        if (_secondLineProgress is { } fraction)
            _secondLineFill.Frame = new CGRect(0, 0, (nfloat)(Math.Clamp(fraction, 0.0, 1.0) * SecondLineWidth), DesignTokens.FilmCardSecondLineHeight);
        IsHighlighted = _selectByDisplayedImage ? _file.IsCurrentImage : _file.IsCurrent;
        _surface.BackgroundColor = iOSColors.FromToken(IsHighlighted
            ? DesignTokens.ColorFilmCardSelectedBackground
            : DesignTokens.ColorFilmCardBackground);
        _thumbnail.BackgroundColor = iOSColors.FromToken(IsHighlighted
            ? DesignTokens.ColorFilmThumbnailSelectedWell
            : DesignTokens.ColorFilmThumbnailWell);
        var textColor = iOSColors.FromToken(IsHighlighted
            ? DesignTokens.ColorFilmCardSelectedName
            : DesignTokens.ColorFilmCardName);
        var tagColor = iOSColors.FromToken(IsHighlighted
            ? DesignTokens.ColorFilmCardSelectedFormatTagBackground
            : DesignTokens.ColorFilmCardFormatTagBackground);
        _name.Update(_tier, _file.DisplayName, _file.FileStem, _file.FormatNames,
            small ? SmallNameFont : LargeNameFont,
            small ? SmallTagFont : LargeTagFont,
            textColor, tagColor);
        var dateColor = iOSColors.FromToken(IsHighlighted
            ? DesignTokens.ColorFilmCardSelectedSecondLineText
            : DesignTokens.ColorFilmCardSecondLineText);
        _date.TextColor = _secondLineProgress == null ? dateColor : iOSColors.FromToken(DesignTokens.ColorFilmCardName);
        _placeholder.Hidden = !_file.ShowThumbnailPlaceholder;
        bool loading = _file.IsThumbnailLoading && _file.Thumbnail == null;
        if (loading) _progress.StartAnimating();
        else _progress.StopAnimating();
        bool shaking = _file.IsShake == true;
        _shake.Hidden = small || !shaking;
        _shakeDot.Hidden = !small || !shaking;
        _shakeHit.Hidden = !shaking;
        foreach (var glyph in _stars) glyph.Hidden = small || !_showRating;
        // RATING-04：组级来源冲突时 0 号槽位换成红色警示三角；来源刷新（HasRatingConflict 变化）后立即回到清零叉。
        bool conflict = _file.HasRatingConflict;
        _clearSymbol = conflict ? iOSSymbols.RatingWarning : iOSSymbols.RatingClear;
        _stars[0].Image = iOSSymbols.Symbol(_clearSymbol,
            conflict ? DesignTokens.FilmCardStarFontSize : DesignTokens.FilmCardClearGlyphSize);
        _stars[0].TintColor = conflict
            ? iOSColors.FromToken(DesignTokens.ColorStarConflict)
            : iOSColors.FromToken(IsHighlighted ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarClear);
        _stars[0].Layer.ShadowOpacity = IsHighlighted && conflict ? 1f : 0f;
        for (int index = 1; index < _stars.Length; index++)
        {
            bool on = index <= _file.Rating;
            _stars[index].Image = iOSSymbols.Symbol(on ? iOSSymbols.RatingStarFilled : iOSSymbols.RatingStar, DesignTokens.FilmCardStarFontSize);
            _stars[index].TintColor = on
                ? iOSColors.FromToken(DesignTokens.ColorStarOn)
                : iOSColors.FromToken(IsHighlighted ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarOff);
            _stars[index].Layer.ShadowOpacity = IsHighlighted && on ? 1f : 0f;
        }
        // FILM-05：小档角标在 0 星且无冲突时不显示；冲突时红色警示三角直接替换金星位置（0 星冲突仅余警示三角正圆）。
        int rating = Math.Max(0, _file.Rating);
        bool badgeVisible = small && _showRating && (rating > 0 || conflict);
        _smallBadge.Hidden = !badgeVisible;
        _smallBadgeTriangle.Hidden = !conflict;
        _smallBadgeTriangle.Image = conflict
            ? iOSSymbols.Symbol(iOSSymbols.RatingWarning, DesignTokens.FilmCardSmallBadgeFontSize)
            : null;
        _smallBadgeTriangle.TintColor = iOSColors.FromToken(DesignTokens.ColorStarConflict);
        _smallBadgeDigit.Text = rating.ToString();
        _smallBadgeStar.Hidden = conflict || rating <= 0;
        _smallBadgeDigit.Hidden = rating <= 0;
        ApplyTierLayout();
        var thumbnail = _file.Thumbnail;
        if (ReferenceEquals(thumbnail, _lastThumbnail)) return;
        var previous = _nativeThumbnail;
        _nativeThumbnail = null;
        if (thumbnail != null && thumbnail.TryAcquire())
        {
            try { _nativeThumbnail = iOSSymbols.CreateThumbnail(thumbnail); }
            finally { thumbnail.Release(); }
        }
        _thumbnail.Image = _nativeThumbnail;
        _lastThumbnail = thumbnail;
        previous?.Dispose();
    }

    /// <summary>
    /// 按档位落位内部几何：外框即卡片底板，圆角半径与缩略图区同心。
    /// 大档文件名与第二行同宽居中，六格星排水平居中；
    /// 小档文件名与缩略图同宽，星级胶囊贴缩略图右下角、抖动圆贴右上角。
    /// </summary>
    private void ApplyTierLayout()
    {
        if (_surface == null) return;
        bool small = _tier == FilmCardTier.Small;
        double cardWidth = FilmCardGeometry.Width(_tier), cardHeight = FilmCardGeometry.Height(_tier);
        _surface.Frame = new CGRect(0, 0, cardWidth, cardHeight);
        _surface.Layer.CornerRadius = (nfloat)(small
            ? DesignTokens.FilmCardSmallCornerRadius
            : DesignTokens.FilmCardCornerRadius);
        _select.Frame = _surface.Bounds;
        double thumbInset = FilmCardGeometry.ThumbInset(_tier);
        double thumbSize = FilmCardGeometry.ThumbSize(_tier);
        _thumbnail.Frame = new CGRect(thumbInset, thumbInset, thumbSize, thumbSize);
        _thumbnail.Layer.CornerRadius = (nfloat)(small
            ? DesignTokens.FilmCardSmallThumbCornerRadius
            : DesignTokens.FilmThumbCornerRadius);
        // 占位字形按自身实测尺寸居中落在照片区，不做任何缩放。
        var placeholder = _placeholder.Image?.Size
            ?? new CGSize(PlaceholderGlyphFallback, PlaceholderGlyphFallback);
        _placeholder.Frame = new CGRect(
            thumbInset + (thumbSize - (double)placeholder.Width) / 2,
            thumbInset + (thumbSize - (double)placeholder.Height) / 2,
            placeholder.Width, placeholder.Height);
        double loadingSize = DesignTokens.FilmCardLoadingSize;
        _progress.Frame = new CGRect(thumbInset + (thumbSize - loadingSize) / 2,
            thumbInset + (thumbSize - loadingSize) / 2, loadingSize, loadingSize);
        if (small)
        {
            _name.Frame = new CGRect(DesignTokens.FilmCardSmallThumbInset, DesignTokens.FilmCardSmallNameY,
                DesignTokens.FilmCardSmallNameWidth, DesignTokens.FilmCardSmallNameHeight);
            _name.Font = SmallNameFont;
            LayoutSmallBadge(thumbInset + thumbSize, thumbInset + thumbSize);
            double shakeSize = DesignTokens.FilmCardSmallShakeDotSize;
            double shakeInset = DesignTokens.FilmCardSmallShakeDotInset;
            _shakeDot.Frame = new CGRect(
                thumbInset + thumbSize - shakeInset - shakeSize,
                thumbInset + shakeInset,
                shakeSize, shakeSize);
            _shakeDotIcon.Frame = _shakeDot.Bounds;
            // FILM-05：小档右上角扩展 24×24pt 透明命中区，便于触屏点击且不与右下星级角标重叠。
            _shakeHit.Frame = new CGRect(thumbInset + thumbSize - 24, thumbInset, 24, 24);
            return;
        }
        _name.Frame = new CGRect(DesignTokens.FilmCardThumbInset, DesignTokens.FilmCardNameY,
            DesignTokens.FilmCardNameWidth, DesignTokens.FilmCardNameHeight);
        _name.Font = LargeNameFont;
        _date.Frame = new CGRect(DesignTokens.FilmCardThumbInset, DesignTokens.FilmCardSecondLineY,
            SecondLineWidth, DesignTokens.FilmCardSecondLineHeight);
        _secondLineBar.Frame = _date.Frame;
        _secondLineFill.Frame = new CGRect(0, 0, _secondLineFill.Frame.Width, DesignTokens.FilmCardSecondLineHeight);
        // FILM-05：大档抖动图标徽标与缩略图区右上角同心。
        _shake.Frame = new CGRect(
            thumbInset + thumbSize - DesignTokens.FilmCardBadgeSize - DesignTokens.FilmCardBadgeInset,
            thumbInset + DesignTokens.FilmCardBadgeInset,
            DesignTokens.FilmCardBadgeSize, DesignTokens.FilmCardBadgeSize);
        _shakeIcon.Frame = _shake.Bounds;
        _shakeHit.Frame = new CGRect(thumbInset + thumbSize - 26, thumbInset, 26, 26);
        double starLead = StarLead;
        for (int rating = 0; rating < _stars.Length; rating++)
            _stars[rating].Frame = new CGRect(starLead + rating * StarSize, DesignTokens.FilmCardStarY, StarSize, StarSize);
    }

    /// <summary>
    /// 小档星级胶囊：贴在照片区右下角，高固定、圆角为高的一半，宽度按可见内容
    /// （单枚图标：冲突警示三角或金星 + 可选数字）量出且不小于高——0 星冲突只余三角时即为与缩略图圆角同心的正圆。
    /// </summary>
    /// <param name="thumbRight">照片区右缘（卡片坐标）。</param>
    /// <param name="thumbBottom">照片区下缘（卡片坐标）。</param>
    private void LayoutSmallBadge(double thumbRight, double thumbBottom)
    {
        double height = DesignTokens.FilmCardSmallBadgeHeight;
        double inset = DesignTokens.FilmCardSmallBadgeInset;
        double digitWidth = _smallBadgeDigit.Hidden
            ? 0
            : Math.Max(BadgeGlyph, Math.Ceiling((double)_smallBadgeDigit.SizeThatFits(new CGSize(64, height)).Width));
        int glyphs = (_smallBadgeTriangle.Hidden ? 0 : 1) + (_smallBadgeStar.Hidden ? 0 : 1);
        int gaps = Math.Max(0, glyphs + (_smallBadgeDigit.Hidden ? 0 : 1) - 1);
        double width = Math.Max(height,
            BadgePadding * 2 + glyphs * BadgeGlyph + digitWidth + gaps * BadgeGap);
        var frame = new CGRect(thumbRight - inset - width, thumbBottom - inset - height, width, height);
        _smallBadge.Frame = frame;
        double x = BadgePadding;
        double y = (height - BadgeGlyph) / 2;
        if (!_smallBadgeTriangle.Hidden)
        {
            _smallBadgeTriangle.Frame = BadgeGlyphRect(x, y, _smallBadgeTriangle.Image?.Size);
            x += BadgeGlyph + BadgeGap;
        }
        if (!_smallBadgeStar.Hidden)
        {
            _smallBadgeStar.Frame = BadgeGlyphRect(x, y, _smallBadgeStar.Image?.Size);
            x += BadgeGlyph + BadgeGap;
        }
        _smallBadgeDigit.Frame = _smallBadgeDigit.Hidden ? CGRect.Empty : new CGRect(x, 0, digitWidth, height);
    }

    /// <summary>
    /// 角标字形按自身点数居中放进设计槽位：槽位小于字形自然外框时，
    /// AspectFit 会把字形静默缩小，这里改用原尺寸并居中，保住 SF 点数与实际字形比例。
    /// 溢出量受角标内留白容纳（两侧 <see cref="BadgePadding"/>、行间 <see cref="BadgeGap"/>），仍在角标内。
    /// </summary>
    /// <param name="x">槽位左缘（角标坐标）。</param>
    /// <param name="y">槽位顶缘（角标坐标）。</param>
    /// <param name="size">字形实测尺寸；null 或空时退回槽位本身。</param>
    /// <returns>字形视图矩形。</returns>
    private static CGRect BadgeGlyphRect(double x, double y, CGSize? size)
    {
        var glyph = size ?? new CGSize(BadgeGlyph, BadgeGlyph);
        double width = (double)glyph.Width > 0 ? (double)glyph.Width : BadgeGlyph;
        double height = (double)glyph.Height > 0 ? (double)glyph.Height : BadgeGlyph;
        return new CGRect(x + (BadgeGlyph - width) / 2, y + (BadgeGlyph - height) / 2, width, height);
    }

    /// <summary>
    /// 星排点按：大档星排是纯显示视图，指针点按按 6 等分映射到星级后交给同一入口；
    /// 手指落在这里会落到整卡选择按钮，只选中、不写值。
    /// </summary>
    /// <param name="value">星级值（0 为清零/冲突槽）。</param>
    /// <param name="indirectPointer">是否来自间接指针（鼠标/触控板）点按。</param>
    internal void HandleStarTap(int value, bool indirectPointer)
    {
        if (_file == null) return;
        if (!indirectPointer)
        {
            _selectFile?.Invoke(_file);
            return;
        }
        if (value == 0 && _file.HasRatingConflict)
        {
            _ratingPopupRequested?.Invoke(_file, this);
            return;
        }
        _rate?.Invoke(_file, value);
    }

    /// <summary>长按接缝（识别器与验收共用）：把状态与卡片坐标中的触点交给宿主，由它延续到星级弹窗。</summary>
    /// <param name="state">手势状态。</param>
    /// <param name="pointInCard">卡片坐标中的触点。</param>
    internal void HandleLongPress(UIGestureRecognizerState state, CGPoint pointInCard)
    {
        if (_file == null) return;
        _longPressCallback?.Invoke(this, state, pointInCard);
    }

    /// <summary>指针辅助点按（右键/两指点按）：打开星级弹窗，不写值。</summary>
    internal void HandleSecondaryClick()
    {
        if (_file == null) return;
        _ratingPopupRequested?.Invoke(_file, this);
    }

    /// <summary>六格星排在卡片内水平居中的左缘。</summary>
    private double StarLead => (DesignTokens.FilmCardWidth - _stars.Length * StarSize) / 2;

    /// <summary>星排的显示矩形（卡片坐标）：0 号在最左，六格等宽。</summary>
    private CGRect StarRowRect()
        => new(StarLead, DesignTokens.FilmCardStarY, _stars.Length * StarSize, StarSize);

    /// <summary>识别器只在大档、显示评分且触点落在星排矩形内时接收触摸。</summary>
    /// <param name="recognizer">星排点按识别器。</param>
    /// <param name="touch">系统给出的触摸。</param>
    /// <returns>是否接收该触摸。</returns>
    private bool ShouldReceiveStarTap(UIGestureRecognizer recognizer, UITouch touch)
        => _tier == FilmCardTier.Large && _showRating && StarRowRect().Contains(touch.LocationInView(_surface));

    /// <summary>星排点按：按触点到星排起点的距离映射到 0–5，越界夹到两端。</summary>
    /// <param name="recognizer">星排点按识别器。</param>
    private void OnStarPointerTap(UITapGestureRecognizer recognizer)
    {
        if (recognizer.State != UIGestureRecognizerState.Ended) return;
        var point = recognizer.LocationInView(_surface);
        int value = Math.Clamp((int)Math.Floor(((double)point.X - StarLead) / StarSize), 0, _stars.Length - 1);
        HandleStarTap(value, indirectPointer: true);
    }

    /// <summary>指针辅助点按识别器入口：抬手时打开弹窗。</summary>
    /// <param name="recognizer">辅助点按识别器。</param>
    private void OnSecondaryClick(UITapGestureRecognizer recognizer)
    {
        if (recognizer.State != UIGestureRecognizerState.Ended) return;
        HandleSecondaryClick();
    }

    /// <summary>长按识别器入口：状态与触点原样交给宿主。</summary>
    /// <param name="recognizer">长按识别器。</param>
    private void OnLongPress(UILongPressGestureRecognizer recognizer)
        => HandleLongPress(recognizer.State, recognizer.LocationInView(this));

    /// <summary>复用前解除模型订阅与独立 UIImage（下一次绑定会重建）。</summary>
    public override void PrepareForReuse()
    {
        base.PrepareForReuse();
        if (_file != null) _file.PropertyChanged -= OnFileChanged;
        _file = null;
        _selectFile = null;
        _rate = null;
        _ratingPopupRequested = null;
        _shakePopupRequested = null;
        _longPressCallback = null;
        _shakeHit.Hidden = true;
        _thumbnail.Image = null;
        _nativeThumbnail?.Dispose();
        _nativeThumbnail = null;
        _lastThumbnail = null;
        _progress.StopAnimating();
        _secondLineBar.Hidden = true;
        _secondLineText = null;
        _secondLineProgress = null;
        _selectByDisplayedImage = false;
        _name.Clear();
        foreach (var glyph in _stars) glyph.Layer.ShadowOpacity = 0f;
    }

    /// <summary>销毁时解除订阅并从常驻集合移除。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            LiveCells.Remove(this);
            if (_file != null) _file.PropertyChanged -= OnFileChanged;
            _file = null;
            _nativeThumbnail?.Dispose();
            _nativeThumbnail = null;
            _lastThumbnail = null;
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// FILM-05：胶片卡片文件名主体与行内格式标签自绘标签（保留 UILabel 身份与完整 DisplayName 供读屏与布局验收核对）。
    /// 标签底色随文字色半透，文字使用 CoreGraphics TransparencyLayer + DestinationOut 实现真 Alpha 镂空。
    /// </summary>
    private sealed class CardNameLabel(CGRect frame) : UILabel(frame)
    {
        private UIFont _tagFont = LargeTagFont;
        private UIColor _tagBackground = iOSColors.FromToken(DesignTokens.ColorFilmCardFormatTagBackground);
        private FilmCardNameResult _layout;

        public void Clear()
        {
            Text = "";
            AccessibilityLabel = "";
            _layout = default;
            SetNeedsDisplay();
        }

        public void Update(FilmCardTier tier, string displayName, string stem, IReadOnlyList<string> formatNames,
            UIFont nameFont, UIFont tagFont, UIColor textColor, UIColor tagBackground)
        {
            Text = displayName;
            AccessibilityLabel = displayName;
            Font = nameFont;
            TextColor = textColor;
            _tagFont = tagFont;
            _tagBackground = tagBackground;
            _layout = FilmCardNameLayout.Resolve(
                tier,
                stem,
                formatNames,
                text => MeasureWidth(text, nameFont),
                text => MeasureWidth(text, tagFont));
            SetNeedsDisplay();
        }

        public override void DrawText(CGRect rect)
        {
            var ctx = UIGraphics.GetCurrentContext();
            if (ctx == null)
            {
                base.DrawText(rect);
                return;
            }
            ctx.SaveState();
            ctx.TranslateCTM(0, Bounds.Height);
            ctx.ScaleCTM(1, -1);

            var nameFont = Font ?? LargeNameFont;
            var nameColor = TextColor ?? iOSColors.FromToken(DesignTokens.ColorFilmCardName);
            var nameAttrs = new UIStringAttributes { Font = nameFont, ForegroundColor = nameColor };

            if (!string.IsNullOrEmpty(_layout.Stem))
            {
                using var attr = new NSAttributedString(_layout.Stem, nameAttrs);
                using var baseLine = new CTLine(attr);
                CTLine? truncated = null;
                try
                {
                    CTLine drawLine = baseLine;
                    double drawX = _layout.StemX;
                    if (_layout.TruncateStem)
                    {
                        using var ellipsisAttr = new NSAttributedString("…", nameAttrs);
                        using var ellipsisLine = new CTLine(ellipsisAttr);
                        truncated = baseLine.GetTruncatedLine((double)Bounds.Width, CTLineTruncation.End, ellipsisLine);
                        if (truncated != null) drawLine = truncated;
                        double w = drawLine.GetTypographicBounds(out _, out _, out _);
                        drawX = Math.Max(0, ((double)Bounds.Width - w) / 2);
                    }
                    drawLine.GetTypographicBounds(out var ascent, out var descent, out _);
                    double baselineY = ((double)Bounds.Height - (double)ascent + (double)descent) / 2;
                    ctx.SaveState();
                    ctx.TextMatrix = CGAffineTransform.MakeIdentity();
                    ctx.TextPosition = new CGPoint(drawX, baselineY);
                    drawLine.Draw(ctx);
                    ctx.RestoreState();
                }
                finally
                {
                    truncated?.Dispose();
                }
            }

            if (_layout.Tags.Count > 0)
            {
                var tagAttrs = new UIStringAttributes { Font = _tagFont, ForegroundColor = UIColor.Black };
                foreach (var tag in _layout.Tags)
                {
                    var tagRect = new CGRect(
                        tag.X,
                        (double)Bounds.Height - tag.Y - tag.Height,
                        tag.Width,
                        tag.Height);
                    ctx.SaveState();
                    ctx.ClipToRect(tagRect);
                    ctx.BeginTransparencyLayer();
                    using (var path = CGPath.FromRoundedRect(tagRect, (nfloat)tag.CornerRadius, (nfloat)tag.CornerRadius))
                    {
                        ctx.AddPath(path);
                        ctx.SetFillColor(_tagBackground.CGColor);
                        ctx.FillPath();
                    }
                    ctx.SetBlendMode(CGBlendMode.DestinationOut);
                    using var tagAttr = new NSAttributedString(tag.Text, tagAttrs);
                    using var tagLine = new CTLine(tagAttr);
                    var glyphBounds = tagLine.GetBounds(CTLineBoundsOptions.UseGlyphPathBounds);
                    ctx.TextMatrix = CGAffineTransform.MakeIdentity();
                    ctx.TextPosition = new CGPoint(
                        tagRect.X + (tagRect.Width - glyphBounds.Width) / 2 - glyphBounds.X,
                        tagRect.Y + (tagRect.Height - glyphBounds.Height) / 2 - glyphBounds.Y);
                    tagLine.Draw(ctx);
                    ctx.EndTransparencyLayer();
                    ctx.RestoreState();
                }
            }

            ctx.RestoreState();
        }

        private static double MeasureWidth(string text, UIFont font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            using var attr = new NSAttributedString(text, new UIStringAttributes { Font = font });
            using var line = new CTLine(attr);
            return line.GetTypographicBounds(out _, out _, out _);
        }
    }

    /// <summary>星排点按识别器的接收判定委托（识别器对委托是弱引用，必须由本卡强持有）。</summary>
    private sealed class StarTapDelegate(iOSThumbnailCard owner) : UIGestureRecognizerDelegate
    {
        /// <summary>只接收星排矩形内的触摸。</summary>
        /// <param name="recognizer">星排点按识别器。</param>
        /// <param name="touch">系统给出的触摸。</param>
        /// <returns>是否接收该触摸。</returns>
        public override bool ShouldReceiveTouch(UIGestureRecognizer recognizer, UITouch touch)
            => owner.ShouldReceiveStarTap(recognizer, touch);
    }
}
