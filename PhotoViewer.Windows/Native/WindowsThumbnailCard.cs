using System;
using System.ComponentModel;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private readonly TextBlock _name;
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
    private readonly Action<ImageFile> _select;
    private readonly Func<ImageFile, int, Task> _rate;
    private readonly Action<ImageFile, Button> _showSources;

    private ImageFile? _file;
    private bool _showRating = true;
    private bool _highlightMainImage;
    private string? _secondLineText;
    private double? _secondLineProgress;
    private DecodedImage? _lastThumbnail;
    private bool _thumbnailBound;
    private bool _refreshPending;

    /// <summary>
    /// 创建卡片。
    /// </summary>
    /// <param name="select">选中回调</param>
    /// <param name="rate">评分回调</param>
    /// <param name="showSources">冲突三角的来源浮窗入口，锚点为 0 号按钮</param>
    public WindowsThumbnailCard(Action<ImageFile> select, Func<ImageFile, int, Task> rate,
        Action<ImageFile, Button> showSources)
    {
        _select = select;
        _rate = rate;
        _showSources = showSources;

        // 星级、卡片底色与文字色只在这几种颜色间切换;画刷在 UI 线程建一次,Refresh 只换引用,不再逐次分配。
        _starClearBrush = new SolidColorBrush(WindowsLayout.StarClear);
        _starConflictBrush = new SolidColorBrush(WindowsLayout.StarConflict);
        _starOnBrush = new SolidColorBrush(WindowsLayout.StarOn);
        _starOffBrush = new SolidColorBrush(WindowsLayout.StarOff);
        _cardBackgroundBrush = new SolidColorBrush(WindowsLayout.BlockBackground);
        _cardSelectedBackgroundBrush = new SolidColorBrush(WindowsLayout.CardSelectedBackground);
        _thumbnailWellBrush = new SolidColorBrush(WindowsLayout.ThumbnailWell);
        _thumbnailSelectedWellBrush = new SolidColorBrush(WindowsLayout.ThumbnailSelectedWell);
        _nameBrush = new SolidColorBrush(WindowsLayout.CardNameForeground);
        _selectedNameBrush = new SolidColorBrush(WindowsLayout.CardSelectedNameForeground);

        // FILM-05:卡片即实际可见的 90×135 单层底板,相邻卡片的 6 点间距由列表的 StackLayout.Spacing 给出。
        Width = WindowsLayout.CardWidth;
        Height = WindowsLayout.CardHeight;

        // 纵向节奏取卡片坐标:照片 5..85、文件名 89(高 12)、第二行 103(高 11)、星级 116(高 14),底部留 5。
        var content = new StackPanel
        {
            Margin = new Thickness(0, WindowsLayout.CardThumbInset, 0, 0),
            Spacing = 0,
        };
        double nameGap = WindowsLayout.CardNameY - WindowsLayout.CardThumbInset - WindowsLayout.ThumbnailSize;
        double secondLineGap =
            WindowsLayout.CardSecondLineY - WindowsLayout.CardNameY - WindowsLayout.CardNameHeight;
        double starGap =
            WindowsLayout.CardStarY - WindowsLayout.CardSecondLineY - WindowsLayout.CardSecondLineHeight;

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
            FontFamily = new FontFamily(WindowsIcons.RegularFontFamily),
            FontSize = DesignTokens.FilmCardPlaceholderGlyphFontSize,
            Foreground = new SolidColorBrush(secondaryColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _shakeBadge = new Border
        {
            Width = WindowsLayout.ShakeBadgeSize,
            Height = WindowsLayout.ShakeBadgeSize,
            Background = new SolidColorBrush(WindowsLayout.ShakeBadgeBackground),
            CornerRadius = new CornerRadius(WindowsLayout.ShakeBadgeCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, WindowsLayout.ShakeBadgeInset,
                WindowsLayout.ShakeBadgeInset, 0),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = Strings.Rating.CardShake,
                FontSize = WindowsLayout.ShakeBadgeFontSize,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                // FILM-05：收紧行盒上下留白，避免微软雅黑/Segoe 行距不对称把单字推离徽标中心。
                TextLineBounds = TextLineBounds.Tight,
            },
        };

        // 缩略图槽的尺寸就是照片的可见边界:Image 不设尺寸时会按位图自然大小铺开(实测 83×58 DIP),
        // 撑出 80×80 的槽位。给容器定死尺寸,Image 与槽、抖动徽标共用同一坐标系。
        var photoHost = new Grid
        {
            Width = WindowsLayout.ThumbnailSize,
            Height = WindowsLayout.ThumbnailSize,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _photoWell = new Border
        {
            Background = _thumbnailWellBrush,
            CornerRadius = new CornerRadius(WindowsLayout.ThumbnailCornerRadius),
        };
        photoHost.Children.Add(_photoWell);
        photoHost.Children.Add(_photo);
        photoHost.Children.Add(_loading);
        photoHost.Children.Add(_placeholder);
        photoHost.Children.Add(_shakeBadge);
        content.Children.Add(photoHost);

        _name = new TextBlock
        {
            Width = WindowsLayout.CardNameWidth,
            FontSize = WindowsLayout.CardNameFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = _nameBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            LineHeight = WindowsLayout.CardNameHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            // 照片底边 85 → 文件名顶 89。
            Margin = new Thickness(0, nameGap, 0, 0),
        };
        content.Children.Add(_name);

        _secondLine = new TextBlock
        {
            Width = WindowsLayout.CardSecondLineWidth,
            FontSize = WindowsLayout.CardSecondLineFontSize,
            FontWeight = FontWeights.Bold,
            Foreground = _nameBrush,
            LineHeight = WindowsLayout.CardSecondLineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 相似聚类用:第二行文本叠在 80 宽的柱状进度条上(Excel 风格);主缩略图列表不显示条。
        _secondLineTrack = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.SecondLineTrack),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardSecondLineBarCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };
        _secondLineFill = new Border
        {
            Background = new SolidColorBrush(WindowsLayout.SecondLineFill),
            CornerRadius = new CornerRadius(DesignTokens.FilmCardSecondLineBarCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Width = 0,
            Visibility = Visibility.Collapsed,
        };
        var secondLineHost = new Grid
        {
            Width = WindowsLayout.CardSecondLineWidth,
            Height = WindowsLayout.CardSecondLineHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            // 文件名行(高 12)之后落到 103。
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
            Height = WindowsLayout.CardStarSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            // 第二行(高 11)之后落到星级 116;底部余 5,不压 13 点圆角。
            Margin = new Thickness(0, starGap, 0, 0),
        };
        for (var star = 0; star <= 5; star++)
        {
            var value = star;
            // 字形每张卡片只建一次;Refresh 只改文本、字号与前景色。
            var glyph = new TextBlock
            {
                FontFamily = new FontFamily(WindowsIcons.RegularFontFamily),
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
            dropShadow.Color = WindowsLayout.CardSelectedStarShadow;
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
                Width = WindowsLayout.CardStarSize,
                Height = WindowsLayout.CardStarSize,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Content = glyphHost,
            };
            WindowsControlStyles.ApplyHoverlessTransparentButton(button);
            // 星级点击只改评分,不冒泡成"切换主图"(FILM-05)
            button.PointerPressed += (_, e) => e.Handled = true;
            button.Click += (_, _) => OnRatingSlotClicked(value);
            _starGlyphs[star] = glyph;
            _starShadows[star] = dropShadow;
            _starButtons[star] = button;
            _stars.Children.Add(button);
        }

        content.Children.Add(_stars);

        _surface = new Border
        {
            Width = WindowsLayout.CardWidth,
            Height = WindowsLayout.CardHeight,
            Background = _cardBackgroundBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(WindowsLayout.CardCornerRadius),
            Child = content,
        };

        Children.Add(_surface);
        PointerPressed += OnCardPressed;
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
        _name.Text = file.DisplayName;
        ToolTipService.SetToolTip(_name, file.DisplayName);
        var secondLine = _secondLineText ?? file.PhotoDate?.ToString("MM-dd HH:mm") ?? string.Empty;
        _secondLine.Text = secondLine;
        ToolTipService.SetToolTip(_secondLine, _secondLineText == null ? ShotTimeText.FormatShotTime(file.PhotoDate) : null);
        bool hasProgress = _secondLineProgress.HasValue;
        _secondLineTrack.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        _secondLineFill.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        _secondLineFill.Width = hasProgress
            ? Math.Clamp(_secondLineProgress!.Value, 0, 1) * WindowsLayout.CardSecondLineWidth
            : 0;

        var isCurrent = _highlightMainImage ? file.IsCurrentImage : file.IsCurrent;
        _surface.Background = isCurrent ? _cardSelectedBackgroundBrush : _cardBackgroundBrush;
        _photoWell.Background = isCurrent ? _thumbnailSelectedWellBrush : _thumbnailWellBrush;
        var nameBrush = isCurrent ? _selectedNameBrush : _nameBrush;
        _name.Foreground = nameBrush;
        _secondLine.Foreground = nameBrush;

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
            glyph.FontFamily = new FontFamily(WindowsIcons.FontFamilyForGlyph(glyph.Text));
            glyph.FontSize = star == 0
                ? hasConflict ? WindowsLayout.CardStarFontSize : DesignTokens.FilmCardClearGlyphSize
                : WindowsLayout.CardStarFontSize;
            glyph.Foreground = star == 0
                ? hasConflict ? _starConflictBrush : isCurrent ? _selectedNameBrush : _starClearBrush
                : on ? _starOnBrush : isCurrent ? _selectedNameBrush : _starOffBrush;
            _starShadows[star].Opacity = isCurrent && (star == 0 ? hasConflict : on) ? 1f : 0f;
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

    /// <summary>点击卡片切换主图(星级点击已在按钮上标记 Handled)。</summary>
    private void OnCardPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_file != null)
        {
            _select(_file);
        }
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
