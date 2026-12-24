using AppKit;
using CoreGraphics;
using CoreText;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using System.ComponentModel;

namespace PhotoViewer.Mac.Native;

/// <summary>虚拟化胶片栏卡片，正方形缩略图区与独立星级按钮保持原有几何和语义。</summary>
[Register("PVNativeThumbnailItem")]
public sealed class MacThumbnailItem : NSCollectionViewItem
{
    private NSImageView _thumbnail = null!;
    private NSImageView _placeholder = null!;
    private NSProgressIndicator _progress = null!;
    private CardNameField _name = null!;
    private NSTextField _date = null!;
    private NSView _secondLineBar = null!;
    private NSView _secondLineFill = null!;
    private ShakeBadgeView _shake = null!;
    private static readonly HashSet<MacThumbnailItem> LiveItems = [];
    private static readonly NSImageSymbolConfiguration ClearGlyphConfiguration =
        NSImageSymbolConfiguration.Create((nfloat)DesignTokens.FilmCardClearGlyphSize, (double)NSFontWeight.Regular);
    private static readonly NSImageSymbolConfiguration ConflictGlyphConfiguration =
        NSImageSymbolConfiguration.Create((nfloat)DesignTokens.FilmCardStarFontSize, (double)NSFontWeight.Regular);
    private NSButton[] _stars = null!;
    private NSShadow _selectedStarShadow = null!;
    private CardView? _card;
    private ImageFile? _file;
    private DecodedImage? _lastThumbnail;
    private NSImage? _nativeThumbnail;
    private Action<ImageFile>? _select;
    private Action<ImageFile, int>? _rate;
    private Action<ImageFile, NSView>? _showSources;
    private Action<ImageFile, NSView>? _showShake;
    private Action<ImageFile, NSView>? _showCardRatingPopup;
    private string? _secondLineText;
    private double? _secondLineProgress;
    /// <summary>选中态取主图身份（相似聚类）还是列表锚点（胶片栏）。</summary>
    private bool _selectByDisplayedImage;
    /// <summary>当前绑定身份供原生复用回归核对，避免视图索引与文件顺序错位。</summary>
    internal ImageFile? BoundFile => _file;

    /// <summary>卡片是否处于选中底色状态（胶片栏取列表锚点，相似面板取主图身份），供回归核对高亮语义。</summary>
    internal bool IsHighlighted { get; private set; }

    /// <summary>0 号槽位按钮：非冲突为清零叉，冲突为警示三角，供回归核对字形、颜色与命中。</summary>
    internal NSButton ClearSlot => _stars[0];

    /// <summary>原生 CollectionView 通过注册类构造可复用卡片。</summary>
    [Export("init")]
    public MacThumbnailItem() => InitializeView();

    /// <summary>AppKit NSViewController 指定构造入口，确保 makeItem 内部即完成视图装载。</summary>
    [Export("initWithNibName:bundle:")]
    public MacThumbnailItem(NSString? nibNameOrNil, NSBundle? nibBundleOrNil) : base(nibNameOrNil, nibBundleOrNil) => InitializeView();

    /// <summary>平台 makeItem 创建原生实例后，由运行时通过句柄构造托管包装。</summary>
    public MacThumbnailItem(ObjCRuntime.NativeHandle handle) : base(handle) => InitializeView();

    /// <summary>原生视图懒加载入口，保证 AppKit 访问 item.view 时已完成子视图初始化。</summary>
    public override void LoadView() => InitializeView();

    /// <summary>多个原生构造入口共用幂等卡片视图与按钮接线，常驻托管引用防止复用池内被 GC 回收重建 View。</summary>
    private void InitializeView()
    {
        LiveItems.Add(this);
        if (_card != null) return;
        // FILM-05：单层大档底板，缩略图、文字与星级直接落在卡片根视图上。
        double cardWidth = FilmCardGeometry.Width(FilmCardTier.Large);
        double cardHeight = FilmCardGeometry.Height(FilmCardTier.Large);
        double thumbInset = DesignTokens.FilmCardThumbInset;
        double thumbSize = DesignTokens.FilmThumbSize;
        double badgeSize = DesignTokens.FilmCardBadgeSize;
        _card = new CardView(new CGRect(0, 0, cardWidth, cardHeight)) { WantsLayer = true };
        var card = _card!;
        card.DirectTouchLongPress = () => { if (_file != null) _showCardRatingPopup?.Invoke(_file, card); };
        View = _card;
        _card.Layer!.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardBackground).CGColor;
        _card.Layer.BorderWidth = 0;
        _card.Layer.CornerRadius = (nfloat)DesignTokens.FilmCardCornerRadius;
        _card.Layer.MasksToBounds = true;
        _thumbnail = new NSImageView(new CGRect(thumbInset, thumbInset, thumbSize, thumbSize))
        {
            ImageScaling = NSImageScale.ProportionallyUpOrDown,
            WantsLayer = true,
        };
        _thumbnail.Layer!.CornerRadius = (nfloat)DesignTokens.FilmThumbCornerRadius;
        _thumbnail.Layer.MasksToBounds = true;
        _thumbnail.Layer.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorFilmThumbnailWell).CGColor;
        // FILM-05：占位字形取 film.card.placeholderGlyph.fontSize（与 Windows/Android 同值），并按字形自身
        // 尺寸居中落在胶片缩略图区——等比缩放不拉伸变形，照片区与卡片外框都不变。
        var placeholder = MacSymbols.Get(MacSymbols.PhotoPlaceholder, DesignTokens.FilmCardPlaceholderGlyphFontSize);
        _placeholder = new NSImageView(new CGRect(
            thumbInset + (thumbSize - (double)placeholder.Size.Width) / 2,
            thumbInset + (thumbSize - (double)placeholder.Size.Height) / 2,
            placeholder.Size.Width, placeholder.Size.Height))
        {
            Image = placeholder,
            ImageScaling = NSImageScale.ProportionallyUpOrDown,
            ContentTintColor = NSColor.TertiaryLabel,
        };
        double loadingSize = DesignTokens.FilmCardLoadingSize;
        _progress = new NSProgressIndicator(new CGRect(
            thumbInset + (thumbSize - loadingSize) / 2,
            thumbInset + (thumbSize - loadingSize) / 2,
            loadingSize, loadingSize))
        { Style = NSProgressIndicatorStyle.Spinning, Indeterminate = true };
        var nameFont = NSFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardNameFontSize, NSFontWeight.Semibold)
            ?? throw new InvalidOperationException("系统字体不可用");
        var tagFont = NSFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardFormatTagFontSize, NSFontWeight.Bold)
            ?? throw new InvalidOperationException("系统字体不可用");
        _name = new CardNameField(new CGRect(thumbInset, DesignTokens.FilmCardNameY,
            DesignTokens.FilmCardNameWidth, DesignTokens.FilmCardNameHeight), nameFont, tagFont);
        _date = Label(new CGRect(thumbInset, DesignTokens.FilmCardSecondLineY,
            DesignTokens.FilmCardSecondLineWidth, DesignTokens.FilmCardSecondLineHeight), DesignTokens.FilmCardSecondLineFontSize);
        _date.Font = NSFont.SystemFontOfSize((nfloat)DesignTokens.FilmCardSecondLineFontSize, NSFontWeight.Bold)
            ?? throw new InvalidOperationException("系统字体不可用");
        _secondLineBar = new FlippedView(new CGRect(thumbInset, DesignTokens.FilmCardSecondLineY,
            DesignTokens.FilmCardSecondLineWidth, DesignTokens.FilmCardSecondLineHeight)) { WantsLayer = true };
        _secondLineBar.Layer!.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardSecondLineTrack).CGColor;
        _secondLineBar.Layer.CornerRadius = (nfloat)DesignTokens.FilmCardSecondLineBarCornerRadius;
        _secondLineBar.Layer.MasksToBounds = true;
        _secondLineFill = new FlippedView(new CGRect(0, 0, 0, DesignTokens.FilmCardSecondLineHeight)) { WantsLayer = true };
        _secondLineFill.Layer!.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardSecondLineFill).CGColor;
        _secondLineBar.AddSubview(_secondLineFill);
        _secondLineBar.Hidden = true;
        // FILM-05：大档抖动图标徽标贴缩略图右上角，半透黑同心圆角矩形内居中承载星级同尺橙黄 film.shake 图标。
        _shake = new ShakeBadgeView(new CGRect(
            thumbInset + thumbSize - badgeSize - DesignTokens.FilmCardBadgeInset,
            thumbInset + DesignTokens.FilmCardBadgeInset,
            badgeSize, badgeSize),
            Strings.Rating.CardShake,
            MacSymbols.Get(MacSymbols.FilmShake, DesignTokens.FilmCardBadgeFontSize),
            MacDesignColors.Argb(DesignTokens.ColorFilmShakeBadge),
            MacDesignColors.Argb(DesignTokens.ColorFilmCardSmallBadgeBackground),
            DesignTokens.FilmCardBadgeCornerRadius);
        _shake.Clicked = () =>
        {
            if (_file is { IsShake: true }) _showShake?.Invoke(_file, _shake);
        };
        _stars = new NSButton[6];
        _selectedStarShadow = new NSShadow
        {
            ShadowColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardSelectedStarShadow),
            ShadowBlurRadius = (nfloat)DesignTokens.FilmCardStarShadowBlur,
            // CardView 为 flipped 视图，父图层坐标 +Y 向下。
            ShadowOffset = new CGSize(0, (nfloat)DesignTokens.FilmCardStarShadowOffsetY),
        };
        double starSize = DesignTokens.FilmCardStarSize;
        double starX = (cardWidth - _stars.Length * starSize) / 2;
        for (int rating = 0; rating < 6; rating++)
        {
            int value = rating;
            NSButton? button = null;
            button = MacSymbols.Button(rating == 0 ? MacSymbols.RatingClear : MacSymbols.RatingStar,
                rating == 0 ? Strings.Rating.StateMissing : Strings.Format.StarCount(rating), () =>
            {
                if (_file == null) return;
                // RATING-04：冲突时 0 号槽位是来源浮窗入口，不当作清零写入。
                if (value == 0 && _file.HasRatingConflict && _showSources != null) _showSources(_file, button!);
                else _rate?.Invoke(_file, value);
            }, DesignTokens.FilmCardStarSize,
                rating == 0 ? DesignTokens.FilmCardClearGlyphSize : DesignTokens.FilmCardStarFontSize, false);
            button.Frame = new CGRect(starX + rating * starSize, DesignTokens.FilmCardStarY, starSize, starSize);
            button.WantsLayer = true;
            button.Layer!.MasksToBounds = false;
            // FILM-05：清零叉固定中性色 color.star.clear，不取系统次级色。
            button.ContentTintColor = rating == 0
                ? MacDesignColors.Argb(DesignTokens.ColorStarClear)
                : NSColor.SecondaryLabel;
            _stars[rating] = button;
            _card.AddSubview(button);
        }
        _card.AddSubview(_thumbnail); _card.AddSubview(_placeholder); _card.AddSubview(_progress);
        _card.AddSubview(_name); _card.AddSubview(_secondLineBar); _card.AddSubview(_date); _card.AddSubview(_shake);
        _card.SelectedByUser = () => { if (_file != null) _select?.Invoke(_file); };
    }

    /// <summary>用零内边距原生标签显示卡片文字，保留完整 80pt 槽宽，超宽文件名通过 tooltip 查看。</summary>
    private static NSTextField Label(CGRect frame, double fontSize)
        => new(frame) { Cell = new MacFlushTextFieldCell(), Editable = false, Selectable = false, Bordered = false, DrawsBackground = false,
            Alignment = NSTextAlignment.Center, Font = NSFont.SystemFontOfSize((nfloat)fontSize) ?? throw new InvalidOperationException("系统字体不可用"),
            TextColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardName), LineBreakMode = NSLineBreakMode.TruncatingTail,
            MaximumNumberOfLines = 1 };

    /// <summary>绑定新文件，取消旧模型订阅，防止虚拟化复用时评分/缩略图串位；第二行文字与柱状条占比可覆盖拍摄时间。</summary>
    /// <param name="file">卡片对应的照片。</param>
    /// <param name="showRating">是否显示星级按钮。</param>
    /// <param name="select">卡片点击回调。</param>
    /// <param name="rate">星级点击回调。</param>
    /// <param name="secondLineText">第二行文字；null 显示拍摄时间。</param>
    /// <param name="secondLineProgress">第二行柱状条占比(0~1)；null 只显示文字。</param>
    /// <param name="selectByDisplayedImage">选中态取 <see cref="ImageFile.IsCurrentImage"/>(相似聚类面板)而非列表锚点 <see cref="ImageFile.IsCurrent"/>(胶片栏)。</param>
    /// <param name="showSources">冲突时 0 号槽位的来源浮窗入口，锚点即该槽位按钮。</param>
    /// <param name="showCardRatingPopup">直接触控长按打开的卡片星级弹窗入口。</param>
    public void Bind(ImageFile file, bool showRating, Action<ImageFile> select, Action<ImageFile, int> rate,
        string? secondLineText = null, double? secondLineProgress = null, bool selectByDisplayedImage = false,
        Action<ImageFile, NSView>? showSources = null,
        Action<ImageFile, NSView>? showShake = null,
        Action<ImageFile, NSView>? showCardRatingPopup = null)
    {
        _card?.CancelDirectTouchLongPress();
        if (_file != null) _file.PropertyChanged -= OnFileChanged;
        _file = file; _select = select; _rate = rate; _showSources = showSources; _showShake = showShake;
        _showCardRatingPopup = showCardRatingPopup;
        _secondLineText = secondLineText; _secondLineProgress = secondLineProgress;
        _selectByDisplayedImage = selectByDisplayedImage;
        _lastThumbnail = null;
        file.PropertyChanged += OnFileChanged;
        foreach (var star in _stars) star.Hidden = !showRating;
        Refresh();
    }

    /// <summary>模型事件封送到 AppKit，消费前再次检查复用后的绑定。</summary>
    private void OnFileChanged(object? sender, PropertyChangedEventArgs args)
        => PhotoViewer.Core.Platform.UiDispatcher.Post(() => { if (ReferenceEquals(sender, _file)) Refresh(); });

    /// <summary>更新当前选中底色、文字、评级和已有抖动结果，不触发任何推理。</summary>
    private void Refresh()
    {
        if (_file == null) return;
        bool selected = _selectByDisplayedImage ? _file.IsCurrentImage : _file.IsCurrent;
        IsHighlighted = selected;
        _card!.Layer!.BackgroundColor = MacDesignColors.Argb(selected
            ? DesignTokens.ColorFilmCardSelectedBackground
            : DesignTokens.ColorFilmCardBackground).CGColor;
        _thumbnail.Layer!.BackgroundColor = MacDesignColors.Argb(selected
            ? DesignTokens.ColorFilmThumbnailSelectedWell
            : DesignTokens.ColorFilmThumbnailWell).CGColor;
        var nameColor = MacDesignColors.Argb(selected
            ? DesignTokens.ColorFilmCardSelectedName
            : DesignTokens.ColorFilmCardName);
        var tagColor = MacDesignColors.Argb(selected
            ? DesignTokens.ColorFilmCardSelectedFormatTagBackground
            : DesignTokens.ColorFilmCardFormatTagBackground);
        _name.Update(_file.DisplayName, _file.FileStem, _file.FormatNames, nameColor, tagColor);
        _name.ToolTip = _file.DisplayName;
        _date.StringValue = _secondLineText ?? ShotTimeText.FormatShortShotTime(_file.PhotoDate) ?? "";
        _date.ToolTip = ShotTimeText.FormatShotTime(_file.PhotoDate);
        _secondLineBar.Hidden = _secondLineProgress == null;
        if (_secondLineProgress is { } fraction)
            _secondLineFill.Frame = new CGRect(0, 0,
                (nfloat)(Math.Clamp(fraction, 0.0, 1.0) * DesignTokens.FilmCardSecondLineWidth), _secondLineBar.Bounds.Height);
        var dateColor = MacDesignColors.Argb(selected
            ? DesignTokens.ColorFilmCardSelectedSecondLineText
            : DesignTokens.ColorFilmCardSecondLineText);
        _date.TextColor = _secondLineProgress == null ? dateColor : MacDesignColors.Argb(DesignTokens.ColorFilmCardName);
        _placeholder.Hidden = !_file.ShowThumbnailPlaceholder;
        bool loading = _file.IsThumbnailLoading && _file.Thumbnail == null;
        _progress.Hidden = !loading;
        if (loading) _progress.StartAnimation(null);
        else _progress.StopAnimation(null);
        _shake.Hidden = _file.IsShake != true;
        _shake.AccessibilityLabel = Strings.Rating.CardShake;
        bool conflict = _file.HasRatingConflict;
        var clearSlot = _stars[0];
        clearSlot.Image = MacSymbols.Get(conflict ? MacSymbols.RatingConflict : MacSymbols.RatingClear);
        clearSlot.ContentTintColor = MacDesignColors.Argb(conflict
            ? DesignTokens.ColorStarConflict
            : selected ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarClear);
        clearSlot.Shadow = selected && conflict ? _selectedStarShadow : null;
        clearSlot.ToolTip = conflict ? Strings.Filter.RatingConflict : Strings.Rating.StateMissing;
        ((NSView)clearSlot).AccessibilityLabel = clearSlot.ToolTip;
        clearSlot.SymbolConfiguration = conflict ? ConflictGlyphConfiguration : ClearGlyphConfiguration;
        for (int index = 1; index < _stars.Length; index++)
        {
            bool on = index <= _file.Rating;
            string tooltip = Strings.Format.StarCount(index);
            _stars[index].ToolTip = tooltip;
            ((NSView)_stars[index]).AccessibilityLabel = tooltip;
            _stars[index].Image = MacSymbols.Get(on ? MacSymbols.RatingStarFilled : MacSymbols.RatingStar);
            _stars[index].ContentTintColor = MacDesignColors.Argb(on
                ? DesignTokens.ColorStarOn
                : selected ? DesignTokens.ColorFilmCardSelectedName : DesignTokens.ColorStarOff);
            _stars[index].Shadow = selected && on ? _selectedStarShadow : null;
        }
        var thumbnail = _file.Thumbnail;
        if (!ReferenceEquals(thumbnail, _lastThumbnail))
        {
            var previous = _nativeThumbnail;
            _nativeThumbnail = null;
            if (thumbnail != null && thumbnail.TryAcquire())
            {
                try { _nativeThumbnail = MacSymbols.CreateThumbnail(thumbnail); }
                finally { thumbnail.Release(); }
            }
            _thumbnail.Image = _nativeThumbnail;
            _lastThumbnail = thumbnail;
            previous?.Dispose();
        }
    }

    /// <summary>卡片回收时取消模型订阅与独立 NSImage。</summary>
    [Export("prepareForReuse")]
    public void PrepareForReuse()
    {
        _card?.CancelDirectTouchLongPress();
        if (_file != null) _file.PropertyChanged -= OnFileChanged;
        _file = null; _thumbnail.Image = null; _nativeThumbnail?.Dispose(); _nativeThumbnail = null; _lastThumbnail = null;
        IsHighlighted = false;
        _card!.Layer!.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardBackground).CGColor;
        _thumbnail.Layer!.BackgroundColor = MacDesignColors.Argb(DesignTokens.ColorFilmThumbnailWell).CGColor;
        foreach (var star in _stars) star.Shadow = null;
        _showSources = null;
        _showShake = null;
        _showCardRatingPopup = null;
        _secondLineText = null; _secondLineProgress = null; _secondLineBar.Hidden = true;
        _name.Clear();
        _progress.StopAnimation(null);
        _progress.Hidden = true;
    }

    /// <summary>销毁卡片时解除模型订阅并从常驻集合移除。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            LiveItems.Remove(this);
            _card?.CancelDirectTouchLongPress();
            if (_file != null) _file.PropertyChanged -= OnFileChanged;
            _file = null;
            _showCardRatingPopup = null;
            _nativeThumbnail?.Dispose();
            _nativeThumbnail = null;
            _lastThumbnail = null;
        }
        base.Dispose(disposing);
    }

    /// <summary>验收辅助：直接触发当前卡片的直触长按回调，不依赖合成 NSTouch 事件。</summary>
    internal void TriggerDirectTouchLongPressForTesting()
    {
        if (_file != null && _card != null) _showCardRatingPopup?.Invoke(_file, _card);
    }

    private sealed class FlippedView(CGRect frame) : NSView(frame) { public override bool IsFlipped => true; }

    /// <summary>
    /// FILM-05：胶片卡片文件名主体与行内格式标签自绘控件（保留 NSTextField 身份与完整 DisplayName 供读屏与验收核对）。
    /// 标签底色随文字色半透，文字使用 CoreGraphics TransparencyLayer + DestinationOut 实现真 Alpha 镂空。
    /// </summary>
    internal sealed class CardNameField : NSTextField
    {
        private readonly NSFont _nameFont;
        private readonly NSFont _tagFont;
        private NSColor _tagBackground = MacDesignColors.Argb(DesignTokens.ColorFilmCardFormatTagBackground);
        private FilmCardNameResult _layout;

        public CardNameField(CGRect frame, NSFont nameFont, NSFont tagFont) : base(frame)
        {
            _nameFont = nameFont;
            _tagFont = tagFont;
            Editable = false;
            Selectable = false;
            Bordered = false;
            DrawsBackground = false;
            Alignment = NSTextAlignment.Center;
            Font = nameFont;
            TextColor = MacDesignColors.Argb(DesignTokens.ColorFilmCardName);
            LineBreakMode = NSLineBreakMode.TruncatingTail;
            MaximumNumberOfLines = 1;
        }

        internal FilmCardNameResult LayoutResult => _layout;

        public void Clear()
        {
            StringValue = "";
            AccessibilityLabel = "";
            _layout = default;
            NeedsDisplay = true;
        }

        public void Update(string displayName, string stem, IReadOnlyList<string> formatNames,
            NSColor textColor, NSColor tagBackground)
        {
            StringValue = displayName;
            AccessibilityLabel = displayName;
            TextColor = textColor;
            _tagBackground = tagBackground;
            _layout = FilmCardNameLayout.Resolve(
                FilmCardTier.Large,
                stem,
                formatNames,
                text => MeasureWidth(text, _nameFont),
                text => MeasureWidth(text, _tagFont));
            NeedsDisplay = true;
        }

        public override void DrawRect(CGRect dirtyRect)
        {
            var ctx = NSGraphicsContext.CurrentContext?.CGContext;
            if (ctx == null) return;
            ctx.SaveState();
            // NSTextField 默认 IsFlipped == true（Y 向下），统一翻回 Y 向上再由 CoreText 正向绘制。
            if (IsFlipped)
            {
                ctx.TranslateCTM(0, Bounds.Height);
                ctx.ScaleCTM(1, -1);
            }
            var nameColor = TextColor ?? MacDesignColors.Argb(DesignTokens.ColorFilmCardName);
            var nameAttrs = new NSStringAttributes { Font = _nameFont, ForegroundColor = nameColor };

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
                var tagAttrs = new NSStringAttributes { Font = _tagFont, ForegroundColor = NSColor.Black };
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

        private static double MeasureWidth(string text, NSFont font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            using var attr = new NSAttributedString(text, new NSStringAttributes { Font = font });
            using var line = new CTLine(attr);
            return line.GetTypographicBounds(out _, out _, out _);
        }
    }

    /// <summary>大档抖动图标徽标：半透黑同心圆角矩形内按原尺寸居中承载橙黄 SF Symbol（无投影）。</summary>
    internal sealed class ShakeBadgeView : NSView
    {
        public ShakeBadgeView(CGRect frame, string accessibilityLabel, NSImage icon, NSColor tintColor,
            NSColor background, double cornerRadius)
            : base(frame)
        {
            WantsLayer = true;
            Layer!.BackgroundColor = background.CGColor;
            Layer.CornerRadius = (nfloat)cornerRadius;
            Layer.MasksToBounds = true;
            AccessibilityLabel = accessibilityLabel;
            IconView = new NSImageView(new CGRect(
                (Bounds.Width - icon.Size.Width) / 2,
                (Bounds.Height - icon.Size.Height) / 2,
                icon.Size.Width,
                icon.Size.Height))
            {
                Image = icon,
                ImageScaling = NSImageScale.None,
                ContentTintColor = tintColor,
            };
            AddSubview(IconView);
        }

        /// <summary>徽标内居中承载的图标视图（供验收核对居中与尺寸）。</summary>
        internal NSImageView IconView { get; }

        /// <summary>点击抖动图标回调（不切换主图，FILM-05）。</summary>
        internal Action? Clicked { get; set; }

        public override void MouseDown(NSEvent theEvent) => Clicked?.Invoke();
    }

    /// <summary>卡片背景与选择命中；原生按钮与抖动徽标自行消费点击，改星/查看抖动不会冒泡切图。</summary>
    private sealed class CardView : NSView
    {
        private NSTimer? _longPressTimer;
        private CGPoint _touchDownPoint;
        private bool _directTouchActive;
        private bool _suppressNextMouseSelection;
        public Action? SelectedByUser { get; set; }
        public Action? DirectTouchLongPress { get; set; }
        public override bool IsFlipped => true;
        /// <summary>建立卡片背景。</summary>
        public CardView(CGRect frame) : base(frame)
        {
            NSView_NSTouchBar.SetAllowedTouchTypes(this, NSTouchTypeMask.Direct);
        }
        /// <summary>长按触发弹窗后的同一次触摸抬手可能补发鼠标点击，抑制一次避免误切图。</summary>
        public override void MouseDown(NSEvent theEvent)
        {
            if (_suppressNextMouseSelection)
            {
                _suppressNextMouseSelection = false;
                return;
            }
            SelectedByUser?.Invoke();
        }
        /// <summary>只响应直接触控：单指按住达到长按阈值触发星级弹窗，移动/第二指/抬手/取消即作废。</summary>
        public override void TouchesBeganWithEvent(NSEvent theEvent)
        {
            CancelLongPressTimer();
            var touches = DirectTouches(theEvent, this);
            if (touches.Count == 1)
            {
                _touchDownPoint = NSTouch_NSTouchBar.GetLocation(touches[0], this);
                _directTouchActive = true;
                var timer = NSTimer.CreateTimer(DesignTokens.InputLongPressDelay / 1000.0, _ => OnLongPressTimeout());
                _longPressTimer = timer;
                NSRunLoop.Main.AddTimer(timer, NSRunLoopMode.Common);
            }
            base.TouchesBeganWithEvent(theEvent);
        }
        /// <summary>移动超过长按容差或出现第二根手指即作废计时器。</summary>
        public override void TouchesMovedWithEvent(NSEvent theEvent)
        {
            if (_directTouchActive)
            {
                var touches = DirectTouches(theEvent, this);
                if (touches.Count != 1)
                {
                    CancelLongPressTimer();
                }
                else
                {
                    var location = NSTouch_NSTouchBar.GetLocation(touches[0], this);
                    double dx = (double)location.X - (double)_touchDownPoint.X;
                    double dy = (double)location.Y - (double)_touchDownPoint.Y;
                    if (dx * dx + dy * dy > DesignTokens.InputLongPressSlop * DesignTokens.InputLongPressSlop)
                        CancelLongPressTimer();
                }
            }
            base.TouchesMovedWithEvent(theEvent);
        }
        /// <summary>抬手或取消立即作废在途长按计时器。</summary>
        public override void TouchesEndedWithEvent(NSEvent theEvent)
        {
            CancelLongPressTimer();
            base.TouchesEndedWithEvent(theEvent);
        }
        public override void TouchesCancelledWithEvent(NSEvent theEvent)
        {
            CancelLongPressTimer();
            base.TouchesCancelledWithEvent(theEvent);
        }
        internal void CancelDirectTouchLongPress()
        {
            CancelLongPressTimer();
            _suppressNextMouseSelection = false;
        }
        private void CancelLongPressTimer()
        {
            _directTouchActive = false;
            var timer = _longPressTimer;
            _longPressTimer = null;
            timer?.Invalidate();
            timer?.Dispose();
        }
        private void OnLongPressTimeout()
        {
            if (!_directTouchActive) return;
            _directTouchActive = false;
            var timer = _longPressTimer;
            _longPressTimer = null;
            timer?.Invalidate();
            timer?.Dispose();
            _suppressNextMouseSelection = true;
            DirectTouchLongPress?.Invoke();
        }
        private static List<NSTouch> DirectTouches(NSEvent theEvent, NSView view)
        {
            var result = new List<NSTouch>();
            var set = theEvent.TouchesMatchingPhase(NSTouchPhase.Touching, view);
            if (set == null) return result;
            foreach (var item in set)
                if (item is NSTouch touch) result.Add(touch);
            return result;
        }
        /// <summary>图片/静态标签点击归卡片选择，星级按钮与抖动图标保持独立命中，避免误切照片。</summary>
        public override NSView? HitTest(CGPoint point)
        {
            var hit = base.HitTest(point);
            if (hit == null || hit is NSButton) return hit;
            for (var current = hit; current != null && !ReferenceEquals(current, this); current = current.Superview)
            {
                if (current is ShakeBadgeView) return current;
            }
            return this;
        }
    }
}
