using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 胶片条卡片:照片 + 文件名 + 第二行 + 0-5 星 + 抖动徽标(契约 FILM-05)。
/// 照片区保持正方形,图片等比适应留边,容器不被拉成矩形。
/// </summary>
internal sealed class WindowsThumbnailCard : Grid
{
    private readonly Border _surface;
    private readonly Border _photoWell;
    private readonly Image _photo;
    private readonly Border _loading;
    private readonly TextBlock _placeholder;
    private readonly Border _shakeBadge;
    private readonly Grid _nameHost;
    private readonly TextBlock _name;
    private readonly List<Image> _tagImages = [];
    private readonly TextBlock _secondLine;
    private readonly Border _secondLineTrack;
    private readonly Border _secondLineFill;
    private readonly StackPanel _stars;
    private readonly TextBlock[] _starGlyphs = new TextBlock[6];
    private readonly DropShadow[] _starShadows = new DropShadow[6];
    private readonly Button[] _starButtons = new Button[6];
    private readonly SolidColorBrush _starClearBrush;
    private readonly SolidColorBrush _starConflictBrush;
    private readonly SolidColorBrush _starOnBrush;
    private readonly SolidColorBrush _starOffBrush;
    private readonly SolidColorBrush _cardBackgroundBrush;
    private readonly SolidColorBrush _cardSelectedBackgroundBrush;
    private readonly SolidColorBrush _thumbnailWellBrush;
    private readonly SolidColorBrush _thumbnailSelectedWellBrush;
    private readonly SolidColorBrush _nameBrush;
    private readonly SolidColorBrush _selectedNameBrush;
    private readonly SolidColorBrush _secondLineBrush;
    private readonly SolidColorBrush _selectedSecondLineBrush;
    private readonly Action<ImageFile> _select;
    private readonly Func<ImageFile, int, Task> _rate;
    private readonly Action<ImageFile, Button> _showSources;
    private readonly Action<ImageFile, FrameworkElement>? _showShake;
    private readonly Action<ImageFile, FrameworkElement>? _showCardRatingPopup;

    private ImageFile? _file;
    private bool _showRating = true;
    private bool _highlightMainImage;
    private string? _secondLineText;
    private double? _secondLineProgress;
    private DecodedImage? _lastThumbnail;
    private bool _thumbnailBound;
    private bool _refreshPending;
    private bool _ignoreNextStarClick;
    private bool _ignoreNextCardTap;
    private double _lastNameScale;

    /// <summary>
    /// 创建卡片。
    /// </summary>
    /// <param name="select">选中回调</param>
    /// <param name="rate">评分回调</param>
    /// <param name="showSources">冲突三角的来源浮窗入口，锚点为 0 号按钮</param>
    public WindowsThumbnailCard(Action<ImageFile> select, Func<ImageFile, int, Task> rate,
        Action<ImageFile, Button> showSources, Action<ImageFile, FrameworkElement>? showShake = null,
        Action<ImageFile, FrameworkElement>? showCardRatingPopup = null)
    {
        _select = select;
        _rate = rate;
        _showSources = showSources;
        _showShake = showShake;
        _showCardRatingPopup = showCardRatingPopup;

        // 星级、卡片底色与文字色只在这几种颜色间切换;画刷在 UI 线程建一次,Refresh 只换引用。
        _starClearBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStarClear));
        _starConflictBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStarConflict));
        _starOnBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStarOn));
        _starOffBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorStarOff));
        _cardBackgroundBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardBackground));
        _cardSelectedBackgroundBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSelectedBackground));
        _thumbnailWellBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmThumbnailWell));
        _thumbnailSelectedWellBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmThumbnailSelectedWell));
        _nameBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardName));
        _selectedNameBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSelectedName));
        _secondLineBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSecondLineText));
        _selectedSecondLineBrush = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSelectedSecondLineText));

        // FILM-05:卡片即实际可见的单层底板,相邻卡片的间距由列表的 StackLayout.Spacing 给出。
        Width = DesignTokens.FilmCardWidth;
        Height = DesignTokens.FilmCardHeight;

        // 纵向节奏取卡片坐标令牌:缩略图、文件名、第二行与星级自上而下贴合。
        var content = new StackPanel
        {
            Margin = new Thickness(0, DesignTokens.FilmCardThumbInset, 0, 0),
            Spacing = 0,
        };
        double nameGap = DesignTokens.FilmCardNameY - DesignTokens.FilmCardThumbInset - DesignTokens.FilmThumbSize;
        double secondLineGap =
            DesignTokens.FilmCardSecondLineY - DesignTokens.FilmCardNameY - DesignTokens.FilmCardNameHeight;
        double starGap =
            DesignTokens.FilmCardStarY - DesignTokens.FilmCardSecondLineY - DesignTokens.FilmCardSecondLineHeight;

        _photo = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 加载态用静态轻量圆环（film.card.loading.*）而不是 ProgressBar：WinUI 的 ProgressBar 放进虚拟化卡片
        // 会让布局测量抛 E_FAIL(0x80004005) 整窗崩溃，且每张卡片一份动画对上百张缩略图也是纯开销。
        var secondaryColor = WindowsLayout.Token(DesignTokens.ColorTextSecondary);
        _loading = new Border
        {
            Width = DesignTokens.FilmCardLoadingSize,
            Height = DesignTokens.FilmCardLoadingSize,
            BorderBrush = new SolidColorBrush(secondaryColor),
            BorderThickness = new Thickness(DesignTokens.FilmCardLoadingThickness),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardLoadingSize / 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _placeholder = new TextBlock
        {
            Text = WindowsIcons.PhotoPlaceholderGlyph,
            FontFamily = WindowsIcons.RegularFont,
            FontSize = DesignTokens.FilmCardPlaceholderGlyphFontSize,
            Foreground = new SolidColorBrush(secondaryColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // FILM-05：大档右上角抖动图标徽标，半透黑同心圆角矩形内居中承载星级同尺橙黄 film.shake 图标（无投影）。
        _shakeBadge = new Border
        {
            Width = DesignTokens.FilmCardBadgeSize,
            Height = DesignTokens.FilmCardBadgeSize,
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSmallBadgeBackground)),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardBadgeCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, DesignTokens.FilmCardBadgeInset,
                DesignTokens.FilmCardBadgeInset, 0),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = WindowsIcons.ShakeGlyph,
                FontFamily = WindowsIcons.RegularFont,
                FontSize = DesignTokens.FilmCardBadgeFontSize,
                Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmShakeBadge)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_shakeBadge, Strings.Rating.CardShake);
        // FILM-05：点击抖动图标只弹抖动浮层，消费事件不冒泡切图。
        _shakeBadge.PointerPressed += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
                && !e.GetCurrentPoint(_shakeBadge).Properties.IsLeftButtonPressed)
                return;
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
            {
                _ignoreNextCardTap = true;
            }
            e.Handled = true;
            if (_file is { IsShake: true }) _showShake?.Invoke(_file, _shakeBadge);
        };

        // 缩略图槽的尺寸就是照片的可见边界:Image 不设尺寸时会按位图自然大小铺开,
        // 撑出槽位。给槽位定死尺寸,Image 与槽、抖动徽标共用同一坐标系。
        var photoContent = new Grid();
        photoContent.Children.Add(_photo);
        photoContent.Children.Add(_loading);
        photoContent.Children.Add(_placeholder);
        photoContent.Children.Add(_shakeBadge);
        // 外层 Border 定死正方形槽位并作为圆角裁剪容器:非空背景配合 CornerRadius 将子内容
        // 精确裁成 8pt 圆角,照片四角不越过圆角侵入卡片边距。
        _photoWell = new Border
        {
            Width = DesignTokens.FilmThumbSize,
            Height = DesignTokens.FilmThumbSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = _thumbnailWellBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(DesignTokens.FilmThumbCornerRadius),
            Child = photoContent,
        };
        content.Children.Add(_photoWell);

        _nameHost = new Grid
        {
            Width = DesignTokens.FilmCardNameWidth,
            Height = DesignTokens.FilmCardNameHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            // 照片底边之后落到文件名顶。
            Margin = new Thickness(0, nameGap, 0, 0),
        };
        _name = new TextBlock
        {
            Width = DesignTokens.FilmCardNameWidth,
            FontSize = DesignTokens.FilmCardNameFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = _nameBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            LineHeight = DesignTokens.FilmCardNameHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _nameHost.Children.Add(_name);
        content.Children.Add(_nameHost);

        _secondLine = new TextBlock
        {
            Width = DesignTokens.FilmCardSecondLineWidth,
            FontSize = DesignTokens.FilmCardSecondLineFontSize,
            FontWeight = FontWeights.Bold,
            Foreground = _nameBrush,
            LineHeight = DesignTokens.FilmCardSecondLineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 相似聚类用:第二行文本叠在第二行宽度的柱状进度条上(Excel 风格);主缩略图列表不显示条。
        _secondLineTrack = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSecondLineTrack)),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardSecondLineBarCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };
        _secondLineFill = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmCardSecondLineFill)),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardSecondLineBarCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Width = 0,
            Visibility = Visibility.Collapsed,
        };
        var secondLineHost = new Grid
        {
            Width = DesignTokens.FilmCardSecondLineWidth,
            Height = DesignTokens.FilmCardSecondLineHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            // 文件名行之后落到第二行。
            Margin = new Thickness(0, secondLineGap, 0, 0),
        };
        secondLineHost.Children.Add(_secondLineTrack);
        secondLineHost.Children.Add(_secondLineFill);
        secondLineHost.Children.Add(_secondLine);
        content.Children.Add(secondLineHost);

        _stars = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            Height = DesignTokens.FilmCardStarSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            // 第二行之后落到星级;底部余量不压卡片圆角。
            Margin = new Thickness(0, starGap, 0, 0),
        };
        for (var star = 0; star <= 5; star++)
        {
            var value = star;
            // 字形每张卡片只建一次;Refresh 只改文本、字号与前景色。
            var glyph = new TextBlock
            {
                FontFamily = WindowsIcons.RegularFont,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // FILM-05：大档选中卡片的点亮星与冲突三角使用字形 Alpha 投影，按状态切换 Opacity 不重分配。
            var shadowHost = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
            };
            var compositor = ElementCompositionPreview.GetElementVisual(shadowHost).Compositor;
            var dropShadow = compositor.CreateDropShadow();
            dropShadow.Color = WindowsLayout.Token(DesignTokens.ColorFilmCardSelectedStarShadow);
            dropShadow.BlurRadius = (float)DesignTokens.FilmCardStarShadowBlur;
            dropShadow.Offset = new Vector3(0f, (float)DesignTokens.FilmCardStarShadowOffsetY, 0f);
            dropShadow.Opacity = 0f;
            dropShadow.Mask = glyph.GetAlphaMask();
            var shadowVisual = compositor.CreateSpriteVisual();
            shadowVisual.Shadow = dropShadow;
            ElementCompositionPreview.SetElementChildVisual(shadowHost, shadowVisual);
            glyph.SizeChanged += (_, e) => shadowVisual.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
            var glyphHost = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            glyphHost.Children.Add(shadowHost);
            glyphHost.Children.Add(glyph);
            var button = new Button
            {
                Width = DesignTokens.FilmCardStarSize,
                Height = DesignTokens.FilmCardStarSize,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Content = glyphHost,
            };
            WindowsControlStyles.ApplyHoverlessTransparentButton(button);
            // FILM-05:Button 自身会提前处理 PointerPressed,必须用 handledEventsToo 才能看到真实指针类型。
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
            {
                if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
                {
                    if (value == 0 && _file is { HasRatingConflict: true })
                    {
                        // 冲突三角是来源浮窗入口:照常打开浮窗,不切主图。
                        _ignoreNextStarClick = false;
                        _ignoreNextCardTap = true;
                        e.Handled = true;
                        return;
                    }

                    // 直接触摸普通星槽等同点卡片:由 Button.Click（滚动时会被取消）选中,不写值且不触发重复 Tapped。
                    _ignoreNextStarClick = true;
                    _ignoreNextCardTap = true;
                    return;
                }

                // 间接指针点星写值,不冒泡成"切换主图"。
                _ignoreNextStarClick = false;
                e.Handled = true;
            }), true);
            button.Click += (_, _) =>
            {
                if (_ignoreNextStarClick)
                {
                    _ignoreNextStarClick = false;
                    if (_file != null)
                    {
                        _select(_file);
                    }
                    return;
                }

                OnRatingSlotClicked(value);
            };
            _starGlyphs[star] = glyph;
            _starShadows[star] = dropShadow;
            _starButtons[star] = button;
            _stars.Children.Add(button);
        }

        content.Children.Add(_stars);

        _surface = new Border
        {
            Width = DesignTokens.FilmCardWidth,
            Height = DesignTokens.FilmCardHeight,
            Background = _cardBackgroundBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardCornerRadius),
            Child = content,
        };

        Children.Add(_surface);
        PointerPressed += OnCardPressed;
        Tapped += OnCardTapped;
        IsHoldingEnabled = true;
        Holding += OnCardHolding;
        Loaded += OnCardLoaded;
    }

    private void OnCardLoaded(object sender, RoutedEventArgs e)
    {
        if (_file == null) return;
        double scale = XamlRoot?.RasterizationScale > 0 ? XamlRoot.RasterizationScale : 1.0;
        if (Math.Abs(scale - _lastNameScale) > 0.01)
        {
            var isCurrent = _highlightMainImage ? _file.IsCurrentImage : _file.IsCurrent;
            UpdateNameRow(_file, isCurrent);
        }
    }

    /// <summary>
    /// 绑定数据并刷新。
    /// </summary>
    /// <param name="file">文件</param>
    /// <param name="showRating">是否显示星级</param>
    /// <param name="secondLineText">第二行文本(默认显示拍摄时间;相似聚类传分数)</param>
    /// <param name="secondLineProgress">第二行柱状进度 0-1;null 不显示柱条</param>
    /// <param name="highlightMainImage">选中态是否按"当前主图"而不是"主列表锚点"</param>
    public void Bind(ImageFile file, bool showRating, string? secondLineText = null, double? secondLineProgress = null,
        bool highlightMainImage = false)
    {
        if (!ReferenceEquals(_file, file))
        {
            if (_file != null)
            {
                _file.PropertyChanged -= OnFileChanged;
            }

            _file = file;
            _file.PropertyChanged += OnFileChanged;
            _lastThumbnail = null;
            // 换绑后必须重新判定一次缩略图:新文件没有缩略图时也要清掉上一张的 Image.Source。
            _thumbnailBound = false;
            // 旧文件的待办回调无法撤销;清掉标志,让新文件后续的属性变化仍能再排一次。
            _refreshPending = false;
        }

        _showRating = showRating;
        _secondLineText = secondLineText;
        _secondLineProgress = secondLineProgress;
        _highlightMainImage = highlightMainImage;
        Refresh();
    }

    /// <summary>
    /// 解绑(回收时调用)。
    /// </summary>
    public void Unbind()
    {
        if (_file != null)
        {
            _file.PropertyChanged -= OnFileChanged;
            _file = null;
        }

        _photo.Source = null;
        _lastThumbnail = null;
        _thumbnailBound = false;
        _ignoreNextStarClick = false;
        _ignoreNextCardTap = false;
        _lastNameScale = 0;
        foreach (var tagImage in _tagImages)
        {
            tagImage.Source = null;
            tagImage.Visibility = Visibility.Collapsed;
        }
        foreach (var shadow in _starShadows)
        {
            shadow.Opacity = 0f;
        }
    }

    /// <summary>刷新卡片全部状态。</summary>
    private void Refresh()
    {
        if (_file == null)
        {
            return;
        }

        var file = _file;
        var isCurrent = _highlightMainImage ? file.IsCurrentImage : file.IsCurrent;
        ToolTipService.SetToolTip(_nameHost, file.DisplayName);
        UpdateNameRow(file, isCurrent);
        var secondLine = _secondLineText ?? ShotTimeText.FormatShortShotTime(file.PhotoDate) ?? string.Empty;
        _secondLine.Text = secondLine;
        ToolTipService.SetToolTip(_secondLine, _secondLineText == null ? ShotTimeText.FormatShotTime(file.PhotoDate) : null);
        bool hasProgress = _secondLineProgress.HasValue;
        _secondLineTrack.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        _secondLineFill.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        _secondLineFill.Width = hasProgress
            ? Math.Clamp(_secondLineProgress!.Value, 0, 1) * DesignTokens.FilmCardSecondLineWidth
            : 0;

        _surface.Background = isCurrent ? _cardSelectedBackgroundBrush : _cardBackgroundBrush;
        _photoWell.Background = isCurrent ? _thumbnailSelectedWellBrush : _thumbnailWellBrush;
        var nameBrush = isCurrent ? _selectedNameBrush : _nameBrush;
        var dateBrush = isCurrent ? _selectedSecondLineBrush : _secondLineBrush;
        _name.Foreground = nameBrush;
        // 相似面板带进度条时第二行文字压在深蓝柱条上,保持浅色;其余情况随选中态取 60% 拍摄时间色。
        _secondLine.Foreground = hasProgress ? _nameBrush : dateBrush;

        _shakeBadge.Visibility = file.IsShake == true ? Visibility.Visible : Visibility.Collapsed;
        _loading.Visibility = file.IsThumbnailLoading && file.Thumbnail == null
            ? Visibility.Visible
            : Visibility.Collapsed;

        var thumbnail = file.Thumbnail;
        // _thumbnailBound 区分"从未绑定"与"已绑定但当前文件没有缩略图":后者也必须清掉旧图。
        if (!_thumbnailBound || !ReferenceEquals(thumbnail, _lastThumbnail))
        {
            _thumbnailBound = true;
            _lastThumbnail = thumbnail;
            _photo.Source = ConvertThumbnail(thumbnail);
        }

        _placeholder.Visibility = file.Thumbnail == null && !file.IsThumbnailLoading
            ? Visibility.Visible
            : Visibility.Collapsed;

        _stars.Visibility = _showRating ? Visibility.Visible : Visibility.Collapsed;
        var rating = file.Rating;
        var hasConflict = file.HasRatingConflict;
        for (var star = 0; star <= 5; star++)
        {
            var on = star > 0 && rating >= star;
            var glyph = _starGlyphs[star];
            glyph.Text = star == 0
                ? hasConflict ? WindowsIcons.WarningGlyph : WindowsIcons.ClearGlyph
                : on ? WindowsIcons.StarGlyph : WindowsIcons.StarOutlineGlyph;
            glyph.FontFamily = WindowsIcons.FontForGlyph(glyph.Text);
            glyph.FontSize = star == 0
                ? hasConflict ? DesignTokens.FilmCardStarFontSize : DesignTokens.FilmCardClearGlyphSize
                : DesignTokens.FilmCardStarFontSize;
            glyph.Foreground = star == 0
                ? hasConflict ? _starConflictBrush : isCurrent ? _selectedNameBrush : _starClearBrush
                : on ? _starOnBrush : isCurrent ? _selectedNameBrush : _starOffBrush;
            _starShadows[star].Opacity = isCurrent && (star == 0 ? hasConflict : on) ? 1f : 0f;
        }
    }

    /// <summary>
    /// FILM-05：按共享 <see cref="FilmCardNameLayout"/> 更新文件名主体与行内真镂空格式标签。
    /// </summary>
    private void UpdateNameRow(ImageFile file, bool isCurrent)
    {
        double scale = XamlRoot?.RasterizationScale > 0 ? XamlRoot.RasterizationScale : 1.0;
        _lastNameScale = scale;
        var resolved = FilmCardNameLayout.Resolve(
            FilmCardTier.Large,
            file.FileStem,
            file.FormatNames,
            text => WindowsFormatTagCache.MeasureText(text, (float)DesignTokens.FilmCardNameFontSize, FontWeights.SemiBold),
            text => WindowsFormatTagCache.MeasureText(text, (float)DesignTokens.FilmCardFormatTagFontSize, FontWeights.Bold));

        _name.Text = resolved.Stem;
        if (resolved.TruncateStem)
        {
            _name.Width = DesignTokens.FilmCardNameWidth;
            _name.Margin = new Thickness(0);
            _name.TextAlignment = TextAlignment.Center;
            _name.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        else
        {
            // 非截断态采用自然宽避免 DirectWrite 与 XAML TextBlock 字体宽度微小差异触发意外截断。
            _name.Width = double.NaN;
            _name.Margin = new Thickness(resolved.StemX, 0, 0, 0);
            _name.TextAlignment = TextAlignment.Left;
            _name.TextTrimming = TextTrimming.None;
        }

        for (int i = 0; i < resolved.Tags.Count; i++)
        {
            if (i >= _tagImages.Count)
            {
                var image = new Image
                {
                    Stretch = Stretch.Fill,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    IsHitTestVisible = false,
                };
                _tagImages.Add(image);
                _nameHost.Children.Add(image);
            }

            var tag = resolved.Tags[i];
            var tagImage = _tagImages[i];
            tagImage.Width = tag.Width;
            tagImage.Height = tag.Height;
            tagImage.Margin = new Thickness(tag.X, tag.Y, 0, 0);
            tagImage.Source = WindowsFormatTagCache.GetTagBitmap(
                tag.Text, isCurrent, tag.Width, tag.Height,
                (float)DesignTokens.FilmCardFormatTagFontSize, (float)tag.CornerRadius, scale);
            tagImage.Visibility = Visibility.Visible;
        }

        for (int i = resolved.Tags.Count; i < _tagImages.Count; i++)
        {
            _tagImages[i].Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Win2D DirectWrite 文本测量与真 Alpha 镂空格式标签位图缓存（FILM-05）：
    /// 支持的格式与常用组合标签总量极小，按 (文本, 选中态, 尺寸, DPI) 缓存为紧凑 WriteableBitmap，
    /// 虚拟化滚动期间零重复渲染开销。
    /// </summary>
    private static class WindowsFormatTagCache
    {
        private readonly record struct TagKey(
            string Text,
            bool Selected,
            int WidthHalfDip,
            int HeightHalfDip,
            int DpiRounded);

        private static readonly Dictionary<TagKey, WriteableBitmap> Cache = [];
        private static readonly Dictionary<(string Text, int FontSizeDeci, ushort Weight), double> WidthCache = [];

        public static double MeasureText(string text, float fontSize, global::Windows.UI.Text.FontWeight weight)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var key = (text, (int)Math.Round(fontSize * 10f), weight.Weight);
            if (WidthCache.TryGetValue(key, out double cached)) return cached;
            if (WidthCache.Count > 2048) WidthCache.Clear();

            double width;
            try
            {
                var device = CanvasDevice.GetSharedDevice();
                using var format = CreateTextFormat(fontSize, weight);
                using var layout = new CanvasTextLayout(device, text, format, 4096f, 256f);
                width = layout.LayoutBounds.Width;
            }
            catch
            {
                width = ApproximateWidth(text, fontSize);
            }

            WidthCache[key] = width;
            return width;
        }

        public static WriteableBitmap? GetTagBitmap(
            string text,
            bool selected,
            double widthDip,
            double heightDip,
            float fontSize,
            float cornerRadius,
            double rasterizationScale)
        {
            float dpi = (float)Math.Clamp(rasterizationScale * 96.0, 96.0, 480.0);
            var key = new TagKey(
                text,
                selected,
                (int)Math.Round(widthDip * 2.0),
                (int)Math.Round(heightDip * 2.0),
                (int)Math.Round(dpi));
            if (Cache.TryGetValue(key, out var existing)) return existing;
            if (Cache.Count > 256) Cache.Clear();

            try
            {
                var device = CanvasDevice.GetSharedDevice();
                var bgColor = WindowsLayout.Token(selected
                    ? DesignTokens.ColorFilmCardSelectedFormatTagBackground
                    : DesignTokens.ColorFilmCardFormatTagBackground);
                using var bgList = new CanvasCommandList(device);
                using (var bgDs = bgList.CreateDrawingSession())
                {
                    bgDs.FillRoundedRectangle(0f, 0f, (float)widthDip, (float)heightDip, cornerRadius, cornerRadius, bgColor);
                }

                using var textList = new CanvasCommandList(device);
                using (var textDs = textList.CreateDrawingSession())
                {
                    using var format = CreateTextFormat(fontSize, FontWeights.Bold);
                    using var layout = new CanvasTextLayout(device, text, format, (float)widthDip * 2f, (float)heightDip * 2f);
                    var bounds = layout.DrawBounds;
                    float drawX = (float)((widthDip - bounds.Width) / 2.0 - bounds.X);
                    float drawY = (float)((heightDip - bounds.Height) / 2.0 - bounds.Y);
                    textDs.DrawTextLayout(layout, drawX, drawY, Color.FromArgb(255, 0, 0, 0));
                }

                // FILM-05：使用 Win2D CompositeEffect(CanvasComposite.DestinationOut) 将粗体标签文字从半透底中真镂空。
                using var knockout = new CompositeEffect
                {
                    Mode = CanvasComposite.DestinationOut,
                    Sources = { bgList, textList },
                };
                using var target = new CanvasRenderTarget(device, (float)widthDip, (float)heightDip, dpi);
                using (var ds = target.CreateDrawingSession())
                {
                    ds.Clear(Color.FromArgb(0, 0, 0, 0));
                    ds.DrawImage(knockout);
                }

                int pxW = (int)target.SizeInPixels.Width;
                int pxH = (int)target.SizeInPixels.Height;
                if (pxW <= 0 || pxH <= 0) return null;
                byte[] pixels = target.GetPixelBytes();
                var bitmap = new WriteableBitmap(pxW, pxH);
                using var stream = bitmap.PixelBuffer.AsStream();
                stream.Write(pixels, 0, pixels.Length);
                bitmap.Invalidate();
                Cache[key] = bitmap;
                return bitmap;
            }
            catch (Exception ex)
            {
                NativeStartupLog.Fail($"格式标签渲染失败({text})", ex);
                return null;
            }
        }

        private static CanvasTextFormat CreateTextFormat(float fontSize, global::Windows.UI.Text.FontWeight weight) => new()
        {
            FontFamily = "Segoe UI",
            FontSize = fontSize,
            FontWeight = weight,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };

        private static double ApproximateWidth(string text, float fontSize)
        {
            double total = 0;
            foreach (char ch in text)
                total += ch > 0xFF ? fontSize : fontSize * 0.58;
            return total;
        }
    }

    /// <summary>验收专用:卡片当前绑定的文件。</summary>
    internal ImageFile? BoundFile => _file;

    /// <summary>验收专用:0 号槽位按钮。</summary>
    internal Button RatingZeroButton => _starButtons[0];

    /// <summary>验收专用:0 号槽位当前字形。</summary>
    internal string RatingZeroGlyph => _starGlyphs[0].Text;

    /// <summary>验收专用:0 号槽位当前颜色。</summary>
    internal Color RatingZeroColor => (_starGlyphs[0].Foreground as SolidColorBrush)?.Color ?? default;

    /// <summary>验收专用:星级区是否可见。</summary>
    internal bool StarsVisible => _stars.Visibility == Visibility.Visible;

    /// <summary>
    /// 设置变化:切换星级显隐并立即刷新已绑定卡片。
    /// </summary>
    /// <param name="showRating">是否显示星级</param>
    internal void SetShowRating(bool showRating)
    {
        if (_showRating == showRating)
        {
            return;
        }

        _showRating = showRating;
        if (_file != null)
        {
            Refresh();
        }
        else
        {
            _stars.Visibility = showRating ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>语言切换后刷新卡片抖动角标等静态读屏文案。</summary>
    internal void RefreshLocalization()
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_shakeBadge, Strings.Rating.CardShake);
    }

    /// <summary>把缩略图转成 XAML 位图(读取期间持租约,避免与缓存淘汰竞态)。</summary>
    private static ImageSource? ConvertThumbnail(DecodedImage? thumbnail)
    {
        if (thumbnail == null)
        {
            return null;
        }

        if (!thumbnail.TryAcquire())
        {
            return null;
        }

        try
        {
            return WindowsImageAdapter.ToSource(thumbnail);
        }
        finally
        {
            thumbnail.Release();
        }
    }

    /// <summary>点击卡片切换主图(星级点击已在按钮上标记 Handled;鼠标右键等非左键按下不切图)。</summary>
    private void OnCardPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            _ignoreNextCardTap = false;
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
            && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (_file != null)
        {
            _select(_file);
        }
    }

    /// <summary>触屏抬手点按卡片时选中；从星行起手滚动不会产生 Tapped，冲突三角不触发选卡。</summary>
    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Touch)
        {
            return;
        }

        if (_ignoreNextCardTap)
        {
            _ignoreNextCardTap = false;
            return;
        }

        if (_file != null)
        {
            _select(_file);
        }
    }

    /// <summary>仅直接触控长按卡片打开星级弹窗；鼠标长按与右键不触发。</summary>
    private void OnCardHolding(object sender, HoldingRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Touch || e.HoldingState != HoldingState.Started)
        {
            return;
        }

        if (_file == null || _showCardRatingPopup == null)
        {
            return;
        }

        _ignoreNextCardTap = true;
        _ignoreNextStarClick = true;
        _showCardRatingPopup(_file, this);
        e.Handled = true;
    }

    /// <summary>RATING-04：冲突三角只打开来源浮窗，不切主图、不写值；其余槽位整组写回。</summary>
    private void OnRatingSlotClicked(int rating)
    {
        if (rating == 0 && _file is { HasRatingConflict: true })
        {
            _showSources(_file, _starButtons[0]);
            return;
        }

        RateAsync(rating);
    }

    /// <summary>评分并刷新。</summary>
    private async void RateAsync(int rating)
    {
        if (_file == null)
        {
            return;
        }

        try
        {
            await _rate(_file, rating);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail($"胶片条评分失败({_file.Name})", ex);
        }
    }

    /// <summary>文件属性变化:一轮内合并刷新。</summary>
    private void OnFileChanged(object? sender, PropertyChangedEventArgs e)
    {
        var changed = sender as ImageFile;
        if (changed == null || !ReferenceEquals(changed, _file))
        {
            return;
        }

        ScheduleRefresh();
    }

    /// <summary>合并刷新:同一张卡片一轮内多次属性变化只投递一次回调,避免刷屏 UI 队列。</summary>
    private void ScheduleRefresh()
    {
        if (_refreshPending)
        {
            return;
        }

        _refreshPending = true;
        // 捕获投递时的绑定对象;回调执行前若卡片已换绑,这次刷新直接作废。
        var file = _file;
        UiDispatcher.Post(() =>
        {
            _refreshPending = false;
            if (ReferenceEquals(file, _file))
            {
                Refresh();
            }
        }, UiPriority.Background);
    }
}
