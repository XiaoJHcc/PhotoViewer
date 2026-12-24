using System;
using System.Collections.Generic;
using System.ComponentModel;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View.Accessibility;
using AndroidX.Core.View;
using AndroidX.CustomView.Widget;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;

namespace PhotoViewer.Android.Native;

/// <summary>卡片长按的手势阶段：起手同时打开星级弹窗，并把同一次触摸继续交给它跟踪。</summary>
internal enum CardRatingPopupPhase
{
    /// <summary>长按起手：打开弹窗并在弹窗星排上起手。</summary>
    Began,

    /// <summary>按住移动：按弹窗星排投影预览。</summary>
    Moved,

    /// <summary>抬手：提交一次或保持弹窗。</summary>
    Ended,

    /// <summary>系统打断或越出取消区：清预览、不写回。</summary>
    Cancelled,
}

/// <summary>
/// 卡片星级弹窗入口（FILM-05、RATING-04）：冲突三角只需打开弹窗，卡片长按还要把后续触摸一并转发，
/// 卡片自身不持有弹窗也不做评分菜单。
/// </summary>
internal interface ICardRatingPopupHost
{
    /// <summary>打开该卡片的星级弹窗（照片有组级冲突时自动为来源条目形态）。</summary>
    /// <param name="card">被点的卡片。</param>
    void OpenCardRatingPopup(AndroidThumbnailCard card);

    /// <summary>打开该卡片的抖动判定浮层，不切换主图（FILM-05）。</summary>
    /// <param name="card">被点的卡片。</param>
    /// <param name="badgeScreenRect">抖动徽标在屏幕中的矩形。</param>
    void OpenCardShakePopup(AndroidThumbnailCard card, Rect badgeScreenRect);

    /// <summary>把卡片上的长按手势阶段转发给星级弹窗。</summary>
    /// <param name="card">发起长按的卡片。</param>
    /// <param name="e">卡片收到的触摸事件。</param>
    /// <param name="phase">手势阶段。</param>
    void TrackCardRatingPopup(AndroidThumbnailCard card, MotionEvent e, CardRatingPopupPhase phase);
}

/// <summary>
/// 胶片栏卡片（[FILM-05]）：单层圆角底板、无描边；
/// 大档含方形照片区、右上「抖」标、文件名、第二行与六格星级，小档含方形照片区、
/// 右下星级胶囊、右上抖动圆与一行文件名。整卡自绘，尺寸取共享 <see cref="FilmCardGeometry"/>。
/// 星级命中优先于整卡选择（点星不切图）；组级冲突时 0 号换警示三角，点击只打开星级弹窗（RATING-04）。
/// 长按同样打开星级弹窗（卡片没有独立评分菜单），不切图、不改变布局。
/// </summary>
internal sealed class AndroidThumbnailCard : View
{
    private const double StarSize = DesignTokens.FilmCardStarSize;
    /// <summary>小档星级胶囊的左右内边距与字形间距：总宽随星标与数字收缩，不撑满照片区。</summary>
    private const double SmallBadgePadding = 2, SmallBadgeGap = 1;
    /// <summary>星级行的绘制/命中左边缘。</summary>
    private static readonly double StarRowLeft = (CardWidthDp - StarSize * 6) / 2;
    /// <summary>星级行的绘制/命中上边缘；绘制与触摸共用同一几何，锚点即真实三角位置。</summary>
    private static readonly double StarRowTop = DesignTokens.FilmCardStarY;
    private readonly Paint _surfacePaint;
    private readonly Paint _thumbnailBackground;
    private readonly Paint _textPaint;
    private readonly Paint _datePaint;
    private readonly Paint _starOutline;
    private readonly Paint _starFilled;
    private readonly Paint _badgePaint;
    private readonly Paint _badgeTextPaint;
    private readonly Paint _secondLineTrackPaint;
    private readonly Paint _clearPaint;
    private readonly Paint _conflictPaint;
    private readonly GestureDetector _gestures;
    private readonly CardExploreByTouchHelper _accessibility;
    private ImageFile? _file;
    private Bitmap? _thumbnail;
    private DecodedImage? _thumbnailSource;
    private Action<ImageFile>? _select;
    private Action<ImageFile, int>? _rate;
    private ICardRatingPopupHost? _popupHost;
    private bool _showRating = true;
    private FilmCardTier _tier = FilmCardTier.Large;
    private readonly Paint _smallNamePaint;
    private readonly Paint _tagBgPaint;
    private readonly Paint _tagTextPaint;
    private readonly Paint _smallBadgePaint;
    private readonly Paint _smallBadgeCapsulePaint;
    private readonly Paint _smallStarPaint;
    private readonly Paint _smallConflictPaint;
    private readonly Paint _smallShakePaint;
    private string? _secondLineText;
    private double? _secondLineProgress;
    private bool _selectByDisplayedImage;
    private bool _popupGestureActive;
    private ImageFile? _touchFile;
    private bool _disposed;

    /// <summary>当前绑定的业务身份（验收核对复用不错位）。</summary>
    internal ImageFile? BoundFile => _file;
    /// <summary>大档卡片实际宽度（dp）。</summary>
    internal static double CardWidthDp => FilmCardGeometry.Width(FilmCardTier.Large);
    /// <summary>大档卡片实际高度（dp）。</summary>
    internal static double CardHeightDp => FilmCardGeometry.Height(FilmCardTier.Large);
    /// <summary>当前卡片档位（验收读取）。</summary>
    internal FilmCardTier Tier => _tier;

    /// <summary>
    /// 设置卡片档位（FILM-05），尺寸由胶片栏的布局参数给出，
    /// 这里只切换绘制内容与命中口径（小档不设逐星命中）。
    /// </summary>
    /// <param name="tier">档位。</param>
    internal void SetTier(FilmCardTier tier)
    {
        if (_tier == tier) return;
        _tier = tier;
        _accessibility.InvalidateRoot();
        Invalidate();
    }
    /// <summary>第二行文字（相似聚类为百分比；null 表示拍摄时间）。</summary>
    internal string? SecondLineText => _secondLineText;
    /// <summary>大档冲突三角字号（验收：小档绘制不得污染）。</summary>
    internal float LargeConflictGlyphSizeForChecks => _conflictPaint.TextSize;
    /// <summary>小档冲突三角字号（验收）。</summary>
    internal float SmallConflictGlyphSizeForChecks => _smallConflictPaint.TextSize;

    /// <summary>0 号槽位是否为星级冲突警示三角（验收用）。</summary>
    internal bool ShowsRatingConflict => _file?.HasRatingConflict == true;

    /// <summary>
    /// 给定槽位在卡片视图内的矩形（px，含列布局的水平居中偏移）；锚点与实际绘制/命中同一几何。
    /// </summary>
    /// <param name="index">0–5。</param>
    /// <returns>矩形；卡片尚未测量或索引越界返回 null。</returns>
    internal Rect? StarSlotRectPx(int index)
    {
        if (Width < 1 || index < 0 || index > 5) return null;
        float density = (float)AndroidUiTheme.Density(Context!);
        float scale = Math.Min(Width / (float)(CardWidthDp * density), 1f);
        float originX = (Width - (float)(CardWidthDp * density)) / 2;
        float left = originX + (float)((StarRowLeft + index * StarSize) * density) * scale;
        float top = (float)(StarRowTop * density) * scale;
        float side = (float)(StarSize * density) * scale;
        return new Rect((int)Math.Round(left), (int)Math.Round(top),
            (int)Math.Round(left + side), (int)Math.Round(top + side));
    }

    /// <summary>创建卡片并建好画笔/手势识别。</summary>
    /// <param name="context">宿主上下文。</param>
    public AndroidThumbnailCard(Context context) : base(context)
    {
        _surfacePaint = AndroidUiTheme.Paint(AndroidUiTheme.CardBackground);
        _thumbnailBackground = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorFilmThumbnailWell));
        _textPaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardNameFontSize, AndroidUiTheme.TextPrimary, bold: true);
        _datePaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardSecondLineFontSize, AndroidUiTheme.TextPrimary, bold: true);
        _starOutline = AndroidUiTheme.Paint(AndroidUiTheme.StarInactive);
        _starFilled = AndroidUiTheme.Paint(AndroidUiTheme.StarActive);
        if (AndroidUiTheme.IconTypeface(context) is { } outlineTypeface) _starOutline.SetTypeface(outlineTypeface);
        if (AndroidUiTheme.IconSolidTypeface(context) is { } solidTypeface) _starFilled.SetTypeface(solidTypeface);
        _starOutline.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardStarFontSize);
        _starFilled.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardStarFontSize);
        _badgePaint = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorFilmCardSmallBadgeBackground));
        // FILM-05：大档抖动图标字号与星级一致，橙黄无投影，采用随包 Fluent Regular 字体。
        _badgeTextPaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardBadgeFontSize, AndroidUiTheme.ShakeBadge);
        _badgeTextPaint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardBadgeFontSize);
        if (AndroidUiTheme.IconTypeface(context) is { } badgeIconTypeface) _badgeTextPaint.SetTypeface(badgeIconTypeface);
        _secondLineTrackPaint = AndroidUiTheme.Paint(
            AndroidUiTheme.FromToken(DesignTokens.ColorFilmCardSecondLineTrack));
        // FILM-05：清零叉使用中性图形色，不随评分点亮。
        _clearPaint = AndroidUiTheme.Paint(AndroidUiTheme.StarClear);
        if (AndroidUiTheme.IconTypeface(context) is { } clearTypeface) _clearPaint.SetTypeface(clearTypeface);
        _clearPaint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardClearGlyphSize);
        _conflictPaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardStarFontSize, AndroidUiTheme.StarConflict);
        _conflictPaint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardStarFontSize);
        if (AndroidUiTheme.IconTypeface(context) is { } iconTypeface) _conflictPaint.SetTypeface(iconTypeface);
        _smallNamePaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardSmallNameFontSize, AndroidUiTheme.TextPrimary, bold: true);
        _tagBgPaint = AndroidUiTheme.Paint(AndroidUiTheme.FromToken(DesignTokens.ColorFilmCardFormatTagBackground));
        _tagTextPaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardFormatTagFontSize, Color.Black, bold: true);
        _tagTextPaint.SetXfermode(new PorterDuffXfermode(PorterDuff.Mode.DstOut));
        _smallBadgePaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardSmallBadgeFontSize, Color.White, bold: true);
        _smallBadgeCapsulePaint = AndroidUiTheme.Paint(
            AndroidUiTheme.FromToken(DesignTokens.ColorFilmCardSmallBadgeBackground));
        _smallStarPaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardSmallBadgeFontSize, AndroidUiTheme.StarActive);
        _smallStarPaint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardSmallBadgeFontSize);
        if (AndroidUiTheme.IconSolidTypeface(context) is { } smallSolid) _smallStarPaint.SetTypeface(smallSolid);
        _smallConflictPaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardSmallBadgeFontSize, AndroidUiTheme.StarConflict);
        _smallConflictPaint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardSmallBadgeFontSize);
        if (AndroidUiTheme.IconTypeface(context) is { } smallIcon) _smallConflictPaint.SetTypeface(smallIcon);
        // FILM-05：小档抖动胶囊内图标（与右下星级图标同字号，无投影）。
        _smallShakePaint = AndroidUiTheme.TextPaint(context, DesignTokens.FilmCardSmallBadgeFontSize, AndroidUiTheme.ShakeBadge);
        _smallShakePaint.TextSize = AndroidUiTheme.Dp(context, DesignTokens.FilmCardSmallBadgeFontSize);
        if (AndroidUiTheme.IconTypeface(context) is { } shakeIcon) _smallShakePaint.SetTypeface(shakeIcon);
        var listener = new CardGestureListener(this);
        _gestures = new GestureDetector(context, listener);
        Focusable = true;
        Clickable = true;
        _gestures.SetContextClickListener(listener);
        Click += (_, _) => { if (_file != null) _select?.Invoke(_file); };
        _accessibility = new CardExploreByTouchHelper(this);
        ViewCompat.SetAccessibilityDelegate(this, _accessibility);
    }

    /// <summary>
    /// 绑定照片身份与回调；重挂模型订阅并立即刷新一次。
    /// </summary>
    /// <param name="file">卡片对应照片。</param>
    /// <param name="showRating">是否显示星级。</param>
    /// <param name="select">整卡点选。</param>
    /// <param name="rate">星级点击（0–5）。</param>
    /// <param name="secondLineText">第二行文字；null 显示拍摄时间。</param>
    /// <param name="secondLineProgress">第二行进度条占比；null 不显示。</param>
    /// <param name="selectByDisplayedImage">选中态取 <see cref="ImageFile.IsCurrentImage"/>（相似聚类）。</param>
    /// <param name="popupHost">星级弹窗入口：冲突三角与长按都用它打开同一个弹窗。</param>
    internal void Bind(ImageFile file, bool showRating, Action<ImageFile> select, Action<ImageFile, int> rate,
        string? secondLineText = null, double? secondLineProgress = null, bool selectByDisplayedImage = false,
        ICardRatingPopupHost? popupHost = null)
    {
        if (_file != null) _file.PropertyChanged -= OnFileChanged;
        _file = file;
        _select = select;
        _rate = rate;
        _popupHost = popupHost;
        _showRating = showRating;
        _secondLineText = secondLineText;
        _secondLineProgress = secondLineProgress;
        _selectByDisplayedImage = selectByDisplayedImage;
        _popupGestureActive = false;
        _thumbnail = null;
        _thumbnailSource = null;
        file.PropertyChanged += OnFileChanged;
        UpdateAccessibilityName();
        Invalidate();
    }

    /// <summary>复用/回收前解除订阅与位图引用。</summary>
    internal void Recycle()
    {
        if (_file != null) _file.PropertyChanged -= OnFileChanged;
        _file = null;
        _select = null;
        _rate = null;
        _popupHost = null;
        _popupGestureActive = false;
        _thumbnail = null;
        _thumbnailSource = null;
        ContentDescription = null;
    }

    /// <summary>模型事件封送主线程，消费前核对复用后的绑定。</summary>
    /// <param name="sender">事件源。</param>
    /// <param name="args">变化参数。</param>
    private void OnFileChanged(object? sender, PropertyChangedEventArgs args)
        => Post(() =>
        {
            if (!ReferenceEquals(sender, _file)) return;
            UpdateAccessibilityName();
            Invalidate();
        });

    /// <summary>刷新卡片读屏名称并重绘。</summary>
    internal void RefreshState()
    {
        UpdateAccessibilityName();
        Invalidate();
    }

    /// <summary>整卡读屏名称：文件名 + 当前星级（组级冲突如实朗读）。</summary>
    private void UpdateAccessibilityName()
    {
        if (_file == null)
        {
            ContentDescription = null;
            return;
        }
        string rating = _file.HasRatingConflict
            ? Strings.Filter.RatingConflict
            : _file.Rating > 0 ? Strings.Format.StarCount(_file.Rating) : Strings.Rating.StateMissing;
        string separator = StringCatalog.CurrentLocale.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "，" : ", ";
        ContentDescription = $"{_file.DisplayName}{separator}{rating}";
    }

    /// <summary>绘制整卡。</summary>
    /// <param name="canvas">画布。</param>
    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if ( _file == null) return;
        if (_tier == FilmCardTier.Small)
        {
            DrawSmall(canvas);
            return;
        }
        float density = (float)AndroidUiTheme.Density(Context!);
        float width = Width, height = Height;
        // 卡片内容按大档参考尺寸缩放：列布局里卡片视图比内容宽时仍居中。
        float scale = Math.Min(width / (float)(CardWidthDp * density), 1f);
        canvas.Save();
        canvas.Translate((width - (float)(CardWidthDp * density)) / 2, 0);
        canvas.Scale(scale, scale);
        float d = density;
        var surfaceRect = new RectF(0, 0, (float)(CardWidthDp * d), (float)(CardHeightDp * d));
        bool selected = _selectByDisplayedImage ? _file.IsCurrentImage : _file.IsCurrent;
        // 单层底板无描边：选中与否只用底色深浅区分（FILM-05）。
        _surfacePaint.Color = selected ? AndroidUiTheme.CardSelectedBackground : AndroidUiTheme.CardBackground;
        _thumbnailBackground.Color = AndroidUiTheme.FromToken(selected
            ? DesignTokens.ColorFilmThumbnailSelectedWell
            : DesignTokens.ColorFilmThumbnailWell);
        float cardRadius = (float)(DesignTokens.FilmCardCornerRadius * d);
        canvas.DrawRoundRect(surfaceRect, cardRadius, cardRadius, _surfacePaint);

        // 缩略图已由共享服务 letterbox 到方形照片区，与标题/星级同轴。
        double thumbInset = DesignTokens.FilmCardThumbInset;
        double thumbSize = DesignTokens.FilmThumbSize;
        float thumbOrigin = (float)(thumbInset * d);
        float thumbRight = (float)((thumbInset + thumbSize) * d);
        var imageRect = new RectF(thumbOrigin, thumbOrigin, thumbRight, thumbRight);
        canvas.Save();
        using var clip = new Path();
        float thumbRadius = (float)(DesignTokens.FilmThumbCornerRadius * d);
        clip.AddRoundRect(imageRect, thumbRadius, thumbRadius, Path.Direction.Cw!);
        canvas.ClipPath(clip);
        canvas.DrawRect(imageRect, _thumbnailBackground);
        var thumbnail = EnsureThumbnail();
        if (thumbnail != null)
        {
            // 位图可能不是方形（HIF/RAW 内嵌预览、非方形缩略图）：等比装入照片区，不拉伸。
            var src = new Rect(0, 0, thumbnail.Width, thumbnail.Height);
            float fit = Math.Min(imageRect.Width() / thumbnail.Width, imageRect.Height() / thumbnail.Height);
            float drawWidth = thumbnail.Width * fit, drawHeight = thumbnail.Height * fit;
            var dst = new RectF(imageRect.CenterX() - drawWidth / 2, imageRect.CenterY() - drawHeight / 2,
                imageRect.CenterX() + drawWidth / 2, imageRect.CenterY() + drawHeight / 2);
            using var paint = new Paint(PaintFlags.FilterBitmap) { FilterBitmap = true };
            canvas.DrawBitmap(thumbnail, src, dst, paint);
        }
        else
        {
            DrawEmptyThumbnail(canvas, imageRect, d, _file.IsThumbnailLoading);
        }
        canvas.Restore();

        // 文件名 / 第二行：与照片区同宽并水平居中，文字色随选中态切换；扩展名拆为行内真镂空标签（FILM-05）。
        var nameColor = selected ? AndroidUiTheme.CardSelectedName : AndroidUiTheme.CardName;
        var dateColor = selected ? AndroidUiTheme.CardSelectedSecondLineText : AndroidUiTheme.CardSecondLineText;
        _textPaint.Color = nameColor;
        _datePaint.Color = _secondLineProgress.HasValue ? AndroidUiTheme.CardName : dateColor;
        double contentLeft = DesignTokens.FilmCardThumbInset;
        double contentCenterX = contentLeft + DesignTokens.FilmCardNameWidth / 2;
        var nameFrame = new LayoutRect(contentLeft, DesignTokens.FilmCardNameY,
            DesignTokens.FilmCardNameWidth, DesignTokens.FilmCardNameHeight);
        DrawNameWithFormatTags(canvas, FilmCardTier.Large, _file, selected, _textPaint, nameFrame, d);
        var secondLineRect = new RectF((float)(contentLeft * d), (float)(DesignTokens.FilmCardSecondLineY * d),
            (float)((contentLeft + DesignTokens.FilmCardSecondLineWidth) * d),
            (float)((DesignTokens.FilmCardSecondLineY + DesignTokens.FilmCardSecondLineHeight) * d));
        if (_secondLineProgress is { } fraction)
        {
            float barRadius = (float)(DesignTokens.FilmCardSecondLineBarCornerRadius * d);
            canvas.DrawRoundRect(secondLineRect, barRadius, barRadius, _secondLineTrackPaint);
            var fill = new RectF(secondLineRect.Left, secondLineRect.Top,
                (float)((contentLeft + Math.Clamp(fraction, 0, 1) * DesignTokens.FilmCardSecondLineWidth) * d),
                secondLineRect.Bottom);
            using var fillPaint = AndroidUiTheme.Paint(
                AndroidUiTheme.FromToken(DesignTokens.ColorFilmCardSecondLineFill));
            canvas.DrawRoundRect(fill, barRadius, barRadius, fillPaint);
            AndroidUiTheme.DrawCentered(canvas, _secondLineText, _datePaint, (float)(contentCenterX * d),
                BaselineInBox(_datePaint, DesignTokens.FilmCardSecondLineY,
                    DesignTokens.FilmCardSecondLineHeight, d),
                (float)(DesignTokens.FilmCardSecondLineWidth * d));
        }
        else
        {
            string date = _secondLineText ?? ShotTimeText.FormatShortShotTime(_file.PhotoDate) ?? "";
            AndroidUiTheme.DrawCentered(canvas, date, _datePaint, (float)(contentCenterX * d),
                BaselineInBox(_datePaint, DesignTokens.FilmCardSecondLineY,
                    DesignTokens.FilmCardSecondLineHeight, d),
                (float)(DesignTokens.FilmCardSecondLineWidth * d));
        }

        // FILM-05：大档抖动图标徽标：照片区右上角同心圆角矩形半透黑底衬 + 星级同尺橙黄 film.shake 图标（无投影）。
        if (_file.IsShake == true)
        {
            float badgeSize = (float)(DesignTokens.FilmCardBadgeSize * d);
            float badgeInset = (float)(DesignTokens.FilmCardBadgeInset * d);
            var badge = new RectF(thumbRight - badgeSize - badgeInset, thumbOrigin + badgeInset,
                thumbRight - badgeInset, thumbOrigin + badgeInset + badgeSize);
            float badgeRadius = (float)(DesignTokens.FilmCardBadgeCornerRadius * d);
            canvas.DrawRoundRect(badge, badgeRadius, badgeRadius, _badgePaint);
            AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Shake, _badgeTextPaint,
                badge.CenterX(), badge.CenterY());
        }

        // 星级：0 号为清除（组级冲突时为红色警示三角），1–5 号实心/空心星，按当前评分点亮。
        if (_showRating)
        {
            _clearPaint.Color = selected ? AndroidUiTheme.CardSelectedName : AndroidUiTheme.StarClear;
            _starOutline.Color = selected ? AndroidUiTheme.CardSelectedName : AndroidUiTheme.StarInactive;
            if (selected)
            {
                float shadowBlur = (float)(DesignTokens.FilmCardStarShadowBlur * d);
                float shadowOffsetY = (float)(DesignTokens.FilmCardStarShadowOffsetY * d);
                _starFilled.SetShadowLayer(shadowBlur, 0f, shadowOffsetY, AndroidUiTheme.CardSelectedStarShadow);
                _conflictPaint.SetShadowLayer(shadowBlur, 0f, shadowOffsetY, AndroidUiTheme.CardSelectedStarShadow);
            }
            else
            {
                _starFilled.ClearShadowLayer();
                _conflictPaint.ClearShadowLayer();
            }
            bool conflict = _file.HasRatingConflict;
            for (int rating = 0; rating < 6; rating++)
            {
                float cx = (float)((StarRowLeft + rating * StarSize + StarSize / 2) * d);
                float cy = (float)((StarRowTop + StarSize / 2) * d);
                if (rating == 0)
                {
                    if (conflict)
                    {
                        AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Warning, _conflictPaint, cx, cy);
                        continue;
                    }
                    AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Clear, _clearPaint, cx, cy);
                    continue;
                }
                bool active = rating <= _file.Rating;
                AndroidUiTheme.DrawGlyphCentered(canvas,
                    active ? AndroidIcons.StarFilled : AndroidIcons.Star,
                    active ? _starFilled : _starOutline, cx, cy);
            }
        }
        canvas.Restore();
    }

    /// <summary>小档内部节点（卡片根坐标，dp）：占位面、照片区、文件名框与抖动点。</summary>
    internal (LayoutRect Surface, LayoutRect Image, LayoutRect Name, LayoutRect ShakeDot) SmallFramesForChecks()
        => SmallFrames();

    /// <summary>按 token 求小档内部节点，绘制与验收共用同一份几何。</summary>
    private static (LayoutRect Surface, LayoutRect Image, LayoutRect Name, LayoutRect ShakeDot) SmallFrames()
    {
        double thumbInset = DesignTokens.FilmCardSmallThumbInset;
        double thumb = DesignTokens.FilmCardSmallThumbSize;
        double dotInset = DesignTokens.FilmCardSmallShakeDotInset;
        double dot = DesignTokens.FilmCardSmallShakeDotSize;
        // 单层底板即整卡：照片区只相对卡片左上内缩，文件名与照片区同宽同轴。
        var surface = new LayoutRect(0, 0, DesignTokens.FilmCardSmallWidth, DesignTokens.FilmCardSmallHeight);
        var image = new LayoutRect(thumbInset, thumbInset, thumb, thumb);
        var name = new LayoutRect(thumbInset, DesignTokens.FilmCardSmallNameY,
            DesignTokens.FilmCardSmallNameWidth, DesignTokens.FilmCardSmallNameHeight);
        // 抖动圆与照片区右上圆角同心：圆心距右边与上边各一份内缩 + 半径。
        var shake = new LayoutRect(image.MaxX - dotInset - dot, image.Y + dotInset, dot, dot);
        return (surface, image, name, shake);
    }

    /// <summary>
    /// 小档星级胶囊矩形（dp）：贴照片区右下角等距内缩，高固定、圆角为高的一半，
    /// 宽随星标与数字收缩且不小于高（0 星冲突只余警示三角时即正圆）。
    /// </summary>
    private LayoutRect SmallBadgeFrame(LayoutRect image, bool conflict, int rating, float density)
    {
        _smallBadgePaint.TextSize = AndroidUiTheme.Sp(Context!, DesignTokens.FilmCardSmallBadgeFontSize);
        double height = DesignTokens.FilmCardSmallBadgeHeight;
        double inset = DesignTokens.FilmCardSmallBadgeInset;
        double glyph = DesignTokens.FilmCardSmallBadgeFontSize;
        double digit = Math.Max(glyph, _smallBadgePaint.MeasureText(rating.ToString()) / density);
        // FILM-05：左内边距 + 单枚图标（冲突为警示三角，否则正星为金星）+（正星时的间距与数字）+ 右内边距。
        bool hasIcon = conflict || rating > 0;
        double width = SmallBadgePadding * 2
            + (hasIcon ? glyph : 0)
            + (rating > 0 ? SmallBadgeGap + digit : 0);
        width = Math.Max(width, height);
        return new LayoutRect(image.MaxX - inset - width, image.MaxY - inset - height, width, height);
    }

    /// <summary>小档星级胶囊矩形（验收：冲突 0 星为正圆，正星按内容收窄）。</summary>
    /// <param name="conflict">是否组级冲突。</param>
    /// <param name="rating">星级（0–5）。</param>
    /// <returns>相对卡片底板的矩形（dp）。</returns>
    internal LayoutRect SmallBadgeFrameForChecks(bool conflict, int rating)
        => SmallBadgeFrame(SmallFrames().Image, conflict, Math.Clamp(rating, 0, 5),
            (float)AndroidUiTheme.Density(Context!));

    /// <summary>
    /// 小档卡片（FILM-05）：单层圆角底板、方形照片区、一行文件名、贴照片区右下角的星级胶囊
    /// （0 星无冲突不显示、冲突时由警示三角直接替换金星）与右上角圆形抖动点；节点位置全部取 <c>film.card.small.*</c> 令牌。
    /// </summary>
    /// <param name="canvas">画布。</param>
    private void DrawSmall(Canvas canvas)
    {
        var file = _file!;
        float d = (float)AndroidUiTheme.Density(Context!);
        float width = Width, height = Height;
        float scale = Math.Min(width / (float)(DesignTokens.FilmCardSmallWidth * d),
            height / (float)(DesignTokens.FilmCardSmallHeight * d));
        canvas.Save();
        canvas.Translate((width - (float)(DesignTokens.FilmCardSmallWidth * d) * scale) / 2,
            (height - (float)(DesignTokens.FilmCardSmallHeight * d) * scale) / 2);
        canvas.Scale(scale, scale);
        var (surfaceFrame, imageFrame, nameFrame, shakeFrame) = SmallFrames();
        var surface = ToRectF(surfaceFrame, d);
        bool selected = _selectByDisplayedImage ? file.IsCurrentImage : file.IsCurrent;
        _surfacePaint.Color = selected ? AndroidUiTheme.CardSelectedBackground : AndroidUiTheme.CardBackground;
        _thumbnailBackground.Color = AndroidUiTheme.FromToken(selected
            ? DesignTokens.ColorFilmThumbnailSelectedWell
            : DesignTokens.ColorFilmThumbnailWell);
        float cardRadius = (float)(DesignTokens.FilmCardSmallCornerRadius * d);
        canvas.DrawRoundRect(surface, cardRadius, cardRadius, _surfacePaint);

        var imageRect = ToRectF(imageFrame, d);
        canvas.Save();
        using var clip = new Path();
        float thumbRadius = (float)(DesignTokens.FilmCardSmallThumbCornerRadius * d);
        clip.AddRoundRect(imageRect, thumbRadius, thumbRadius, Path.Direction.Cw!);
        canvas.ClipPath(clip);
        canvas.DrawRect(imageRect, _thumbnailBackground);
        var thumbnail = EnsureThumbnail();
        if (thumbnail != null)
        {
            var src = new Rect(0, 0, thumbnail.Width, thumbnail.Height);
            float fit = Math.Min(imageRect.Width() / thumbnail.Width, imageRect.Height() / thumbnail.Height);
            float drawWidth = thumbnail.Width * fit, drawHeight = thumbnail.Height * fit;
            var dst = new RectF(imageRect.CenterX() - drawWidth / 2, imageRect.CenterY() - drawHeight / 2,
                imageRect.CenterX() + drawWidth / 2, imageRect.CenterY() + drawHeight / 2);
            using var paint = new Paint(PaintFlags.FilterBitmap) { FilterBitmap = true };
            canvas.DrawBitmap(thumbnail, src, dst, paint);
        }
        else
        {
            DrawEmptyThumbnail(canvas, imageRect, d, file.IsThumbnailLoading);
        }
        canvas.Restore();

        // FILM-05：星级胶囊贴照片区右下角；冲突时由红色警示三角直接替换金星位置，0 星无冲突不显示。
        if (_showRating)
        {
            bool conflict = file.HasRatingConflict;
            int rating = Math.Clamp(file.Rating, 0, 5);
            if (conflict || rating > 0)
            {
                var badgeFrame = SmallBadgeFrame(imageFrame, conflict, rating, d);
                var capsule = ToRectF(badgeFrame, d);
                float capsuleRadius = capsule.Height() / 2f;
                canvas.DrawRoundRect(capsule, capsuleRadius, capsuleRadius, _smallBadgeCapsulePaint);
                double glyph = DesignTokens.FilmCardSmallBadgeFontSize;
                double cursor = badgeFrame.X + SmallBadgePadding;
                float centerY = capsule.CenterY();
                if (conflict)
                {
                    AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Warning, _smallConflictPaint,
                        (float)((cursor + glyph / 2) * d), centerY);
                }
                else
                {
                    AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.StarFilled, _smallStarPaint,
                        (float)((cursor + glyph / 2) * d), centerY);
                }
                if (rating > 0)
                {
                    cursor += glyph + SmallBadgeGap;
                    double digitWidth = Math.Max(glyph, _smallBadgePaint.MeasureText(rating.ToString()) / d);
                    AndroidUiTheme.DrawTextInkCentered(canvas, rating.ToString(), _smallBadgePaint,
                        (float)((cursor + digitWidth / 2) * d), centerY);
                }
            }
        }

        // FILM-05：小档抖动胶囊（与星级胶囊同款半透黑底衬、同高同心），内含无投影橙黄 film.shake 图标。
        if (file.IsShake == true)
        {
            var shakeCapsule = ToRectF(shakeFrame, d);
            float shakeRadius = shakeCapsule.Height() / 2f;
            canvas.DrawRoundRect(shakeCapsule, shakeRadius, shakeRadius, _smallBadgeCapsulePaint);
            AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Shake, _smallShakePaint,
                shakeCapsule.CenterX(), shakeCapsule.CenterY());
        }

        // 文件名：单行、半粗、尾部截断，与照片区同宽并水平居中；空间足够时附加行内真镂空格式标签（FILM-05）。
        _smallNamePaint.TextSize = AndroidUiTheme.Sp(Context!, DesignTokens.FilmCardSmallNameFontSize);
        _smallNamePaint.Color = selected ? AndroidUiTheme.CardSelectedName : AndroidUiTheme.CardName;
        DrawNameWithFormatTags(canvas, FilmCardTier.Small, file, selected, _smallNamePaint, nameFrame, d);
        canvas.Restore();
    }

    /// <summary>
    /// FILM-05：按共享 <see cref="FilmCardNameLayout"/> 绘制文件名主体与行内真镂空格式标签（PorterDuff DstOut）。
    /// </summary>
    private void DrawNameWithFormatTags(Canvas canvas, FilmCardTier tier, ImageFile file, bool selected,
        Paint namePaint, LayoutRect nameFrame, float density)
    {
        var metrics = FilmCardNameMetrics.ForTier(tier);
        _tagBgPaint.Color = AndroidUiTheme.FromToken(selected
            ? DesignTokens.ColorFilmCardSelectedFormatTagBackground
            : DesignTokens.ColorFilmCardFormatTagBackground);
        _tagTextPaint.TextSize = AndroidUiTheme.Sp(Context!, metrics.TagFontSize);
        var resolved = FilmCardNameLayout.Resolve(
            metrics,
            file.FileStem,
            file.FormatNames,
            text => string.IsNullOrEmpty(text) ? 0 : namePaint.MeasureText(text) / density,
            text => string.IsNullOrEmpty(text) ? 0 : _tagTextPaint.MeasureText(text) / density);

        float baseline = BaselineInBox(namePaint, nameFrame.Y, nameFrame.Height, density);
        if (resolved.TruncateStem)
        {
            AndroidUiTheme.DrawCentered(canvas, resolved.Stem, namePaint,
                (float)((nameFrame.X + nameFrame.Width / 2) * density),
                baseline,
                (float)(nameFrame.Width * density));
        }
        else if (!string.IsNullOrEmpty(resolved.Stem))
        {
            var prevAlign = namePaint.TextAlign;
            namePaint.TextAlign = Paint.Align.Left;
            canvas.DrawText(resolved.Stem, (float)((nameFrame.X + resolved.StemX) * density), baseline, namePaint);
            namePaint.TextAlign = prevAlign;
        }

        if (resolved.Tags.Count == 0) return;
        foreach (var tag in resolved.Tags)
        {
            var rect = new RectF(
                (float)((nameFrame.X + tag.X) * density),
                (float)((nameFrame.Y + tag.Y) * density),
                (float)((nameFrame.X + tag.X + tag.Width) * density),
                (float)((nameFrame.Y + tag.Y + tag.Height) * density));
            var layerBounds = new RectF(rect.Left - 1f, rect.Top - 1f, rect.Right + 1f, rect.Bottom + 1f);
            float radius = (float)(tag.CornerRadius * density);
            int save = canvas.SaveLayer(layerBounds, null);
            canvas.DrawRoundRect(rect, radius, radius, _tagBgPaint);
            AndroidUiTheme.DrawTextInkCentered(canvas, tag.Text, _tagTextPaint, rect.CenterX(), rect.CenterY());
            canvas.RestoreToCount(save);
        }
    }

    /// <summary>dp 矩形转像素矩形（小档绘制共用）。</summary>
    private static RectF ToRectF(LayoutRect rect, float density) => new(
        (float)(rect.X * density), (float)(rect.Y * density),
        (float)(rect.MaxX * density), (float)(rect.MaxY * density));

    /// <summary>文本在给定行高内垂直居中时的基线（画布坐标已按 dp 缩放，取未缩放的字体度量）。</summary>
    /// <param name="paint">已设好字号与字体的画笔。</param>
    /// <param name="topDp">行框顶边（dp）。</param>
    /// <param name="heightDp">行框高（dp）。</param>
    /// <param name="density">dp → px。</param>
    /// <returns>基线纵坐标（画布坐标）。</returns>
    private static float BaselineInBox(Paint paint, double topDp, double heightDp, float density)
    {
        float top = (float)(topDp * density);
        float height = (float)(heightDp * density);
        if (paint.GetFontMetrics() is not { } metrics) return top + height / 2;
        return top + (height - (metrics.Descent - metrics.Ascent)) / 2 - metrics.Ascent;
    }

    /// <summary>取得缩略图位图（引用变了才重转）。</summary>
    /// <returns>位图或 null。</returns>
    private Bitmap? EnsureThumbnail()
    {
        if (_file == null) return null;
        var image = _file.Thumbnail;
        if (image == null)
        {
            _thumbnail = null;
            _thumbnailSource = null;
            return null;
        }
        if (ReferenceEquals(image, _thumbnailSource) && _thumbnail != null) return _thumbnail;
        if (!image.TryAcquire()) return _thumbnail;
        try
        {
            _thumbnail = AndroidBitmapConverter.FromDecodedImage(_file.File.StorageId.Value, image);
            _thumbnailSource = image;
            return _thumbnail;
        }
        finally { image.Release(); }
    }

    /// <summary>
    /// 触摸：单击命中星级或整卡；长按打开星级弹窗，此后同一次触摸的移动/抬手/取消都转发给弹窗，
    /// 不再切图、不再命中星级。
    /// </summary>
    /// <param name="e">事件。</param>
    /// <returns>消费。</returns>
    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null || _file == null) return false;
        if (e.ActionMasked == MotionEventActions.Down)
        {
            _popupGestureActive = false;
            _touchFile = _file;
        }
        if (_popupGestureActive)
        {
            switch (e.ActionMasked)
            {
                case MotionEventActions.Move:
                    _popupHost?.TrackCardRatingPopup(this, e, CardRatingPopupPhase.Moved);
                    return true;
                case MotionEventActions.Up:
                    _popupGestureActive = false;
                    _popupHost?.TrackCardRatingPopup(this, e, CardRatingPopupPhase.Ended);
                    return true;
                case MotionEventActions.Cancel:
                    _popupGestureActive = false;
                    _popupHost?.TrackCardRatingPopup(this, e, CardRatingPopupPhase.Cancelled);
                    return true;
                default:
                    return true;
            }
        }
        _gestures.OnTouchEvent(e);
        if (e.ActionMasked == MotionEventActions.Up && ReferenceEquals(_touchFile, _file))
        {
            if (_file.IsShake == true && IsShakeHitPx(e.GetX(), e.GetY())
                && ShakeBadgeScreenRectPx() is { } badgeRect)
            {
                _popupHost?.OpenCardShakePopup(this, badgeRect);
                return true;
            }
            int slot = SlotAtPx(e.GetX(), e.GetY());
            if (slot == 0 && _file.HasRatingConflict)
            {
                ActivateSlot(slot);
                return true;
            }
            if (e.GetToolType(0) == MotionEventToolType.Mouse && slot >= 0)
            {
                ActivateSlot(slot);
                return true;
            }
            PerformClick();
        }
        return true;
    }

    public override bool OnGenericMotionEvent(MotionEvent? e)
        => (e != null && _gestures.OnGenericMotionEvent(e)) || base.OnGenericMotionEvent(e);

    /// <summary>触点是否命中抖动图标热区（FILM-05：小档右上角扩展 24dp 触控区，大档 26dp）。</summary>
    internal bool IsShakeHitPx(float x, float y)
    {
        if (_file?.IsShake != true || Width < 1 || Height < 1) return false;
        var rect = ShakeHitLocalRectPx();
        return rect.Contains((int)Math.Round(x), (int)Math.Round(y));
    }

    /// <summary>抖动徽标视觉矩形在屏幕中的坐标，作为浮层锚点。</summary>
    internal Rect? ShakeBadgeScreenRectPx()
    {
        if (!IsAttachedToWindow || !IsShown || Width < 1 || Height < 1) return null;
        var local = ShakeBadgeLocalRectPx();
        var location = new int[2];
        GetLocationOnScreen(location);
        return new Rect(location[0] + local.Left, location[1] + local.Top,
            location[0] + local.Right, location[1] + local.Bottom);
    }

    private Rect ShakeBadgeLocalRectPx()
    {
        float d = (float)AndroidUiTheme.Density(Context!);
        if (_tier == FilmCardTier.Small)
        {
            float scale = Math.Min(Width / (float)(DesignTokens.FilmCardSmallWidth * d),
                Height / (float)(DesignTokens.FilmCardSmallHeight * d));
            float ox = (Width - (float)(DesignTokens.FilmCardSmallWidth * d) * scale) / 2;
            float oy = (Height - (float)(DesignTokens.FilmCardSmallHeight * d) * scale) / 2;
            var shake = SmallFrames().ShakeDot;
            return new Rect(
                (int)Math.Round(ox + shake.X * d * scale),
                (int)Math.Round(oy + shake.Y * d * scale),
                (int)Math.Round(ox + shake.MaxX * d * scale),
                (int)Math.Round(oy + shake.MaxY * d * scale));
        }
        float largeScale = Math.Min(Width / (float)(CardWidthDp * d), 1f);
        float largeOx = (Width - (float)(CardWidthDp * d)) / 2;
        double thumbRight = DesignTokens.FilmCardThumbInset + DesignTokens.FilmThumbSize;
        double left = thumbRight - DesignTokens.FilmCardBadgeSize - DesignTokens.FilmCardBadgeInset;
        double top = DesignTokens.FilmCardThumbInset + DesignTokens.FilmCardBadgeInset;
        return new Rect(
            (int)Math.Round(largeOx + left * d * largeScale),
            (int)Math.Round(top * d * largeScale),
            (int)Math.Round(largeOx + (left + DesignTokens.FilmCardBadgeSize) * d * largeScale),
            (int)Math.Round((top + DesignTokens.FilmCardBadgeSize) * d * largeScale));
    }

    private Rect ShakeHitLocalRectPx()
    {
        float d = (float)AndroidUiTheme.Density(Context!);
        if (_tier == FilmCardTier.Small)
        {
            float scale = Math.Min(Width / (float)(DesignTokens.FilmCardSmallWidth * d),
                Height / (float)(DesignTokens.FilmCardSmallHeight * d));
            float ox = (Width - (float)(DesignTokens.FilmCardSmallWidth * d) * scale) / 2;
            float oy = (Height - (float)(DesignTokens.FilmCardSmallHeight * d) * scale) / 2;
            var img = SmallFrames().Image;
            const double hit = 24;
            return new Rect(
                (int)Math.Round(ox + (img.MaxX - hit) * d * scale),
                (int)Math.Round(oy + img.Y * d * scale),
                (int)Math.Round(ox + img.MaxX * d * scale),
                (int)Math.Round(oy + (img.Y + hit) * d * scale));
        }
        float largeScale = Math.Min(Width / (float)(CardWidthDp * d), 1f);
        float largeOx = (Width - (float)(CardWidthDp * d)) / 2;
        double thumbRight = DesignTokens.FilmCardThumbInset + DesignTokens.FilmThumbSize;
        const double largeHit = 26;
        return new Rect(
            (int)Math.Round(largeOx + (thumbRight - largeHit) * d * largeScale),
            (int)Math.Round(DesignTokens.FilmCardThumbInset * d * largeScale),
            (int)Math.Round(largeOx + thumbRight * d * largeScale),
            (int)Math.Round((DesignTokens.FilmCardThumbInset + largeHit) * d * largeScale));
    }

    /// <summary>
    /// 触点命中的星级槽位（含列布局的水平居中偏移）；未命中返回 -1。
    /// 与绘制、<see cref="StarSlotRectPx"/> 共用 <see cref="StarRowLeft"/> / <see cref="StarRowTop"/>。
    /// </summary>
    /// <param name="x">触点横坐标（px）。</param>
    /// <param name="y">触点纵坐标（px）。</param>
    /// <returns>0–5 或 -1。</returns>
    internal int SlotAtPx(float x, float y)
    {
        if (!_showRating || Width < 1 || _tier != FilmCardTier.Large) return -1;
        float density = (float)AndroidUiTheme.Density(Context!);
        float scale = Math.Min(Width / (float)(CardWidthDp * density), 1f);
        if (scale <= 0) return -1;
        float originX = (Width - (float)(CardWidthDp * density)) / 2;
        float localX = (x - originX) / scale, localY = y / scale;
        float starLeft = (float)(StarRowLeft * density);
        float starTop = (float)(StarRowTop * density);
        float starBottom = (float)((StarRowTop + StarSize) * density);
        float starRight = starLeft + (float)(6 * StarSize * density);
        if (localY < starTop || localY > starBottom || localX < starLeft || localX > starRight) return -1;
        return Math.Clamp((int)((localX - starLeft) / (float)(StarSize * density)), 0, 5);
    }

    /// <summary>无位图时绘制加载圆环或占位图标（FILM-05，颜色取 <c>color.text.secondary</c>）。</summary>
    private void DrawEmptyThumbnail(Canvas canvas, RectF imageRect, double density, bool loading)
    {
        var secondary = AndroidUiTheme.FromToken(DesignTokens.ColorTextSecondary);
        if (loading)
        {
            float stroke = (float)(DesignTokens.FilmCardLoadingThickness * density);
            float radius = Math.Max(1f, (float)(DesignTokens.FilmCardLoadingSize * density) / 2f - stroke / 2f);
            using var ringPaint = new Paint(PaintFlags.AntiAlias)
            {
                Color = secondary,
                StrokeWidth = stroke,
            };
            ringPaint.SetStyle(Paint.Style.Stroke);
            canvas.DrawCircle(imageRect.CenterX(), imageRect.CenterY(), radius, ringPaint);
            return;
        }
        using var placeholderPaint = AndroidUiTheme.TextPaint(Context!, DesignTokens.FilmCardPlaceholderGlyphFontSize, secondary);
        placeholderPaint.TextSize = AndroidUiTheme.Dp(Context!, DesignTokens.FilmCardPlaceholderGlyphFontSize);
        placeholderPaint.SetTypeface(AndroidUiTheme.IconTypeface(Context!));
        AndroidUiTheme.DrawGlyphCentered(canvas, AndroidIcons.Glyph(IconCatalog.CommonPhotoPlaceholder),
            placeholderPaint, imageRect.CenterX(), imageRect.CenterY());
    }

    /// <summary>
    /// 槽位动作：普通槽位写回评分；冲突时的 0 号只打开星级弹窗的来源条目，不写值、不切图（RATING-04）。
    /// 触摸与读屏虚拟动作共用本入口。
    /// </summary>
    /// <param name="rating">0–5。</param>
    /// <returns>是否执行了动作。</returns>
    internal bool ActivateSlot(int rating)
    {
        if (_file == null || !_showRating || _tier != FilmCardTier.Large || rating < 0 || rating > 5) return false;
        if (rating == 0 && _file.HasRatingConflict)
        {
            _popupHost?.OpenCardRatingPopup(this);
            return true;
        }
        _rate?.Invoke(_file, rating);
        return true;
    }

    /// <summary>卡片外框在屏幕上的矩形（星级弹窗的真实入口）。</summary>
    internal Rect? ScreenRect
    {
        get
        {
            if (!IsAttachedToWindow || !IsShown || Width < 1 || Height < 1) return null;
            var location = new int[2];
            GetLocationOnScreen(location);
            return new Rect(location[0], location[1], location[0] + Width, location[1] + Height);
        }
    }

    /// <summary>释放订阅。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Recycle();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// 卡片槽位的读屏节点（RATING-04）：0 号冲突时名称为「星级冲突」，点按走与触摸相同的
    /// <see cref="ActivateSlot"/>，因此读屏也能打开星级弹窗而不写值。
    /// </summary>
    private sealed class CardExploreByTouchHelper : ExploreByTouchHelper
    {
        private readonly AndroidThumbnailCard _owner;

        /// <summary>绑定卡片。</summary>
        /// <param name="owner">卡片视图。</param>
        public CardExploreByTouchHelper(AndroidThumbnailCard owner) : base(owner) => _owner = owner;

        /// <summary>按本地像素坐标找槽位。</summary>
        protected override int GetVirtualViewAt(float x, float y) => _owner.SlotAtPx(x, y);

        /// <summary>大档卡片星级可见时列出 0–5 六个槽位；小档不暴露逐星节点（FILM-05）。</summary>
        protected override void GetVisibleVirtualViews(IList<Java.Lang.Integer>? virtualViewIds)
        {
            if (virtualViewIds == null || _owner._file == null || !_owner._showRating || _owner._tier != FilmCardTier.Large) return;
            for (int rating = 0; rating < 6; rating++) virtualViewIds.Add(Java.Lang.Integer.ValueOf(rating));
        }

        /// <summary>填充名称、选中态与屏幕边界。</summary>
        protected override void OnPopulateNodeForVirtualView(int virtualViewId, AccessibilityNodeInfoCompat? node)
        {
            if (node == null) return;
            var file = _owner._file;
            if (file == null || virtualViewId < 0 || virtualViewId > 5 || !_owner._showRating || _owner._tier != FilmCardTier.Large)
            {
                node.ContentDescription = "";
                node.SetBoundsInScreen(new Rect());
                return;
            }
            bool conflict = file.HasRatingConflict;
            node.ContentDescription = virtualViewId == 0
                ? (conflict ? Strings.Filter.RatingConflict : Strings.Rating.StateMissing)
                : Strings.Format.StarCount(virtualViewId);
            node.ClassName = "android.widget.Button";
            node.Focusable = true;
            node.Enabled = true;
            node.Clickable = true;
            node.VisibleToUser = true;
            node.Selected = virtualViewId > 0 && file.Rating == virtualViewId;
            node.AddAction((int)global::Android.Views.Accessibility.Action.Click);
            if (_owner.StarSlotRectPx(virtualViewId) is { } rect)
            {
                var location = new int[2];
                _owner.GetLocationOnScreen(location);
                node.SetBoundsInScreen(new Rect(location[0] + rect.Left, location[1] + rect.Top,
                    location[0] + rect.Right, location[1] + rect.Bottom));
            }
            else
            {
                node.SetBoundsInScreen(new Rect());
            }
        }

        /// <summary>读屏点按：与触摸同一槽位入口（冲突三角只开浮窗、不写值）。</summary>
        protected override bool OnPerformActionForVirtualView(int virtualViewId, int action, Bundle? arguments)
        {
            if (action != (int)global::Android.Views.Accessibility.Action.Click) return false;
            return _owner.ActivateSlot(virtualViewId);
        }
    }

    /// <summary>卡片手势回调。</summary>
    private sealed class CardGestureListener : GestureDetector.SimpleOnGestureListener
    {
        private readonly AndroidThumbnailCard _owner;

        /// <summary>绑定卡片。</summary>
        /// <param name="owner">卡片视图。</param>
        public CardGestureListener(AndroidThumbnailCard owner) => _owner = owner;

        /// <summary>单击：由卡片的触摸命中逻辑处理（这里只消费事件，避免系统再合成点击）。</summary>
        /// <param name="e">事件。</param>
        /// <returns>消费。</returns>
        public override bool OnDown(MotionEvent? e) => true;

        public override bool OnSingleTapUp(MotionEvent? e) => true;

        public override bool OnContextClick(MotionEvent? e)
        {
            if (_owner._file == null || _owner._popupHost == null) return false;
            _owner._popupHost.OpenCardRatingPopup(_owner);
            return true;
        }

        /// <summary>
        /// 长按：打开星级弹窗并把这次触摸继续交给它（卡片没有独立评分菜单）。
        /// 星级被关闭时没有入口，仍吃掉这次长按，不让抬手变成点选。
        /// </summary>
        /// <param name="e">长按确认时的触摸事件。</param>
        public override void OnLongPress(MotionEvent? e)
        {
            if (e == null || _owner._file == null || !ReferenceEquals(_owner._file, _owner._touchFile)) return;
            _owner._popupGestureActive = true;
            if (!_owner._showRating) return;
            // 长按已起手弹窗预览：胶片栏不再把随后的拖动当作滚动。
            _owner.Parent?.RequestDisallowInterceptTouchEvent(true);
            _owner._popupHost?.TrackCardRatingPopup(_owner, e, CardRatingPopupPhase.Began);
        }
    }
}
