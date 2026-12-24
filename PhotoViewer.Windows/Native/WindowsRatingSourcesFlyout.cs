using System;
using System.Collections.Generic;
using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Main;
using Windows.Foundation;

namespace PhotoViewer.Windows.Native;

/// <summary>RATING-04 来源浮窗：WinUI 原生轻量弹层，条目与整组写入状态来自共享 VM。</summary>
internal sealed class WindowsRatingSourcesFlyout : IDisposable
{
    private const int StarCount = RatingSourcesLayout.SlotCount;
    private const double InfoHeight = RatingSourcesLayout.InfoHeight;
    private static readonly double StarSize = RatingSourcesLayout.SlotSize;
    private static readonly double EntryWidth = RatingSourcesLayout.EntryWidth;
    internal static double ContentWidth => RatingSourcesLayout.ContentWidth;

    private readonly MainViewModel _main;
    private readonly FrameworkElement _root;
    private readonly Func<Rect?> _visibleWorkArea;
    private readonly Flyout _flyout;
    private readonly StackPanel _body;
    private readonly List<EntryView> _entries = [];
    private FrameworkElement? _anchor;
    private ImageFile? _target;
    private ImageFile? _displayedWhenOpened;
    private Rect _anchorRect;
    private Rect _placementBounds;
    private bool _presenting;
    private bool _disposed;
    private bool _requireConflict = true;
    private bool _singleCardMode;

    internal WindowsRatingSourcesFlyout(MainViewModel main, FrameworkElement root, Func<Rect?> visibleWorkArea)
    {
        _main = main;
        _root = root;
        _visibleWorkArea = visibleWorkArea;
        _body = new StackPanel { Width = EntryWidth };
        var presenterStyle = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = (Style)Application.Current.Resources["DefaultFlyoutPresenterStyle"],
        };
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty,
            Application.Current.Resources["DesktopAcrylicTransparentBrush"]));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(DesignTokens.PopupPadding)));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.CornerRadiusProperty,
            new CornerRadius(DesignTokens.PopupRatingSourcesCornerRadius)));
        _flyout = new Flyout
        {
            Content = _body,
            FlyoutPresenterStyle = presenterStyle,
            SystemBackdrop = (SystemBackdrop)Application.Current.Resources["AcrylicBackgroundFillColorDefaultBackdrop"],
            ShouldConstrainToRootBounds = false,
            // 窗口化 Flyout 的默认开场位移动画不带走 DesktopAcrylicBackdrop，关闭后投影、描边与亚克力从首帧即对齐。
            AreOpenCloseAnimationsEnabled = false,
        };
        _flyout.Closed += OnClosed;
        _main.RatingSources.PropertyChanged += OnSourcesChanged;
    }

    internal bool IsOpen => _anchor != null && _flyout.IsOpen;
    internal bool UsesDesktopAcrylic => !_flyout.IsConstrainedToRootBounds && _flyout.SystemBackdrop is DesktopAcrylicBackdrop;
    internal FlyoutPlacementMode? LastPlacement { get; private set; }
    internal IReadOnlyList<EntryView> EntryViews => _entries;
    internal void DismissNativeForAcceptance() => HideNative();
    internal Rect AnchorRectForAcceptance => _anchorRect;

    /// <summary>验收观测：本次展示实际使用的定位边界（窗口安全区，或与工作区的可见交集）。</summary>
    internal Rect PlacementBoundsForAcceptance => _placementBounds;
    internal Size PlannedSizeForAcceptance { get; private set; }

    /// <summary>验收专用：按当前布局重新计算来源浮窗锚点，用于核对诊断通知没有让锚点漂移。</summary>
    /// <param name="bounds">锚点在窗口内的边界。</param>
    /// <returns>浮窗已锚定且锚点可计算时返回 true。</returns>
    internal bool TryGetAnchorBoundsForAcceptance(out Rect bounds)
    {
        bounds = default;
        return _anchor is { } anchor && TryGetAnchorRect(anchor, out bounds);
    }

    internal bool TryGetPresenterBounds(out Rect bounds)
    {
        bounds = default;
        DependencyObject? current = _body;
        while (current != null && current is not FlyoutPresenter) current = VisualTreeHelper.GetParent(current);
        if (current is not FlyoutPresenter presenter || presenter.ActualWidth <= 0) return false;
        bounds = presenter.TransformToVisual(_root).TransformBounds(
            new Rect(0, 0, presenter.ActualWidth, presenter.ActualHeight));
        return true;
    }

    internal void Show(ImageFile target, Button anchor, bool controlBarAnchor, bool controlHorizontal)
    {
        if (_disposed || target.HasRatingConflict != true) return;
        Close();
        if (!TryGetAnchorRect(anchor, out var anchorRect)) return;

        _requireConflict = true;
        _singleCardMode = false;
        _main.ShowRatingSources(target);
        if (_main.RatingSources.Items.Count == 0)
        {
            _main.RatingSources.Close();
            return;
        }

        Present(target, anchor, anchorRect, controlBarAnchor, controlHorizontal);
    }

    internal void ShowForCardTouch(ImageFile target, FrameworkElement anchor, bool controlHorizontal)
    {
        if (_disposed) return;
        Close();
        if (!TryGetAnchorRect(anchor, out var anchorRect)) return;

        if (target.HasRatingConflict == true)
        {
            _requireConflict = true;
            _singleCardMode = false;
            _main.ShowRatingSources(target);
            if (_main.RatingSources.Items.Count == 0)
            {
                _main.RatingSources.Close();
                return;
            }

            Present(target, anchor, anchorRect, controlBarAnchor: false, controlHorizontal);
            return;
        }

        _requireConflict = false;
        _singleCardMode = true;
        Present(target, anchor, anchorRect, controlBarAnchor: false, controlHorizontal);
    }

    private void Present(ImageFile target, FrameworkElement anchor, Rect anchorRect,
        bool controlBarAnchor, bool controlHorizontal)
    {
        _anchor = anchor;
        _target = target;
        _displayedWhenOpened = _main.CurrentFile;
        _anchorRect = anchorRect;
        var layouts = RefreshEntries();
        var border = (Thickness)Application.Current.Resources["FlyoutBorderThemeThickness"];
        var size = MeasurePresenterSize(ContentWidth, RatingSourcesLayout.ContentHeight(layouts), border,
            _root.XamlRoot?.RasterizationScale ?? 1);
        double width = size.Width;
        double height = size.Height;
        PlannedSizeForAcceptance = size;
        var direction = RatingSourcesLayout.ResolveDirection(
            controlBarAnchor ? RatingSourcesAnchorKind.Control : RatingSourcesAnchorKind.Card,
            controlHorizontal, anchorRect.Top, _root.ActualHeight - anchorRect.Bottom, height);
        var placement = direction switch
        {
            RatingSourcesDirection.Up => FlyoutPlacementMode.Top,
            RatingSourcesDirection.Left => FlyoutPlacementMode.Left,
            _ => FlyoutPlacementMode.Bottom,
        };

        // 窗口化弹层按显示器工作区自行夹取，越界时会把位置点当成底边/右边、整体平移一个自身尺寸。
        // RATING-04 要求主体留在窗口安全区内，故按令牌自行定位，并先夹进"窗口安全区 ∩ 工作区可见交集"。
        var bounds = WindowSafeBounds();
        if (_visibleWorkArea() is { } visible)
        {
            visible.Intersect(bounds);
            // 交集容不下浮窗时退回窗口安全区：不缩星排、不改展开方向，只把选择交给窗口内范围。
            if (visible.Width >= width && visible.Height >= height) bounds = visible;
        }

        var (x, y) = RatingSourcesLayout.Place(
            new LayoutRect(anchorRect.X, anchorRect.Y, anchorRect.Width, anchorRect.Height),
            new LayoutRect(bounds.X, bounds.Y, bounds.Width, bounds.Height),
            width, height, direction);
        _placementBounds = bounds;

        _presenting = true;
        try
        {
            _flyout.ShowAt(anchor, new FlyoutShowOptions
            {
                Position = new Point(x - anchorRect.X, y - anchorRect.Y),
                Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            });
            LastPlacement = placement;
            CompositionTarget.Rendering += OnRendering;
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("显示评分来源浮窗", ex);
            ResetPresentation();
            _main.RatingSources.Close();
        }
        finally
        {
            _presenting = false;
        }
    }

    internal void Close()
    {
        HideNative();
        ResetPresentation();
        if (_main.RatingSources.IsOpen) _main.RatingSources.Close();
    }

    private void HideNative()
    {
        if (_flyout.IsOpen) _flyout.Hide();
    }

    private void ResetPresentation()
    {
        CompositionTarget.Rendering -= OnRendering;
        _anchor = null;
        _target = null;
        _displayedWhenOpened = null;
        LastPlacement = null;
        _requireConflict = true;
        _singleCardMode = false;
    }

    private void OnClosed(object? sender, object e)
    {
        if (_disposed || _presenting || _flyout.IsOpen) return;
        ResetPresentation();
        if (_main.RatingSources.IsOpen) _main.RatingSources.Close();
    }

    private void OnSourcesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName == nameof(RatingSourcesViewModel.Items) && _anchor != null)
        {
            RefreshEntries();
        }
        else if (e.PropertyName == nameof(RatingSourcesViewModel.IsOpen) && !_main.RatingSources.IsOpen)
        {
            HideNative();
            ResetPresentation();
        }
    }

    private void OnRendering(object? sender, object e)
    {
        if (_anchor is not { } anchor || _target is not { } target)
        {
            CompositionTarget.Rendering -= OnRendering;
            return;
        }

        if (!ReferenceEquals(_main.CurrentFile, _displayedWhenOpened)
            || (_requireConflict && target.HasRatingConflict != true)
            || !IsAnchorUsable(anchor, target)
            || !TryGetAnchorRect(anchor, out var current)
            || !NearlyEqual(current, _anchorRect))
        {
            Close();
        }
    }

    internal static Size MeasurePresenterSize(double contentWidth, double contentHeight, Thickness border, double scale)
    {
        double Round(double value) => Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale;
        // 原生边框逐边取整；150% 下两条 1 DIP 边框实际共 4px，而不是 3px。
        return new Size(Round(contentWidth) + Round(border.Left) + Round(border.Right),
            Round(contentHeight) + Round(border.Top) + Round(border.Bottom));
    }

    /// <summary>窗口安全区：根元素范围按 edgeMargin 内缩（RATING-04 要求主体与窗口边缘保持该距离）。</summary>
    private Rect WindowSafeBounds()
    {
        double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
        return new Rect(edge, edge,
            Math.Max(0, _root.ActualWidth - edge * 2), Math.Max(0, _root.ActualHeight - edge * 2));
    }

    private static bool NearlyEqual(Rect left, Rect right)
        => Math.Abs(left.X - right.X) <= .5 && Math.Abs(left.Y - right.Y) <= .5
            && Math.Abs(left.Width - right.Width) <= .5 && Math.Abs(left.Height - right.Height) <= .5;

    private bool IsAnchorUsable(FrameworkElement anchor, ImageFile target)
    {
        if (!ReferenceEquals(anchor.XamlRoot, _root.XamlRoot) || anchor.XamlRoot == null) return false;
        DependencyObject? current = anchor;
        while (current != null)
        {
            if (current is WindowsThumbnailCard card && !ReferenceEquals(card.BoundFile, target)) return false;
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
            if (current is ScrollViewer scroll)
            {
                var bounds = anchor.TransformToVisual(scroll).TransformBounds(
                    new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
                var viewport = new Rect(0, 0, scroll.ViewportWidth, scroll.ViewportHeight);
                viewport.Intersect(bounds);
                if (viewport.IsEmpty) return false;
            }
            if (ReferenceEquals(current, _root)) break;
            current = VisualTreeHelper.GetParent(current);
        }
        return ReferenceEquals(current, _root);
    }

    private bool TryGetAnchorRect(FrameworkElement anchor, out Rect rect)
    {
        rect = default;
        if (anchor.ActualWidth <= 0 || anchor.ActualHeight <= 0
            || _root.ActualWidth <= 0 || _root.ActualHeight <= 0) return false;
        try
        {
            rect = anchor.TransformToVisual(_root).TransformBounds(
                new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
            var visible = new Rect(0, 0, _root.ActualWidth, _root.ActualHeight);
            visible.Intersect(rect);
            return !visible.IsEmpty;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private List<RatingSourcesEntryLayout> RefreshEntries()
    {
        _body.Children.Clear();
        _entries.Clear();
        var layouts = new List<RatingSourcesEntryLayout>();
        if (_singleCardMode && _target is { } cardTarget)
        {
            var entry = CreateSingleCardEntry(cardTarget);
            _entries.Add(entry);
            layouts.Add(entry.Layout);
            _body.Children.Add(entry.Container);
            return layouts;
        }

        var items = _main.RatingSources.Items;
        for (int index = 0; index < items.Count; index++)
        {
            if (index > 0)
            {
                // 分隔线放在固定高度的容器里:1 DIP 线在 3.5 DIP 上下边距下会被弹层按物理像素
                // 取整(150% 缩放时多出 1px),内容高度随之偏离令牌推导值,浮窗按计划尺寸定位就会偏。
                var divider = new Grid { Height = DesignTokens.PopupRatingSourcesEntrySpacing };
                divider.Children.Add(new Border
                {
                    Height = DesignTokens.PopupRatingSourcesDividerHeight,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorMenuSeparator)),
                });
                _body.Children.Add(divider);
            }

            var entry = CreateEntry(items[index]);
            _entries.Add(entry);
            layouts.Add(entry.Layout);
            _body.Children.Add(entry.Container);
        }
        return layouts;
    }

    private EntryView CreateEntry(RatingSourceItem item)
    {
        var shared = MeasureSharedEntry(item);
        var layout = ToEntryLayout(shared);
        var name = new TextBlock
        {
            Text = layout.TwoLines ? EllipsizeMiddle(item.Name, layout.AvailableNameWidth) : item.Name,
            Width = layout.AvailableNameWidth,
            Height = InfoHeight,
            Margin = new Thickness(DesignTokens.PopupRatingSourcesEntryPadding, layout.NameY, 0, 0),
            FontSize = DesignTokens.PopupRatingSourcesNameFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextPrimary)),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
        };
        ToolTipService.SetToolTip(name, item.Name);
        AutomationProperties.SetName(name, item.Name);

        var kind = new TextBlock
        {
            Text = item.Kind,
            FontSize = DesignTokens.PopupRatingSourcesMetaFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextSecondary)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var badge = new Border
        {
            Width = layout.BadgeWidth,
            Height = InfoHeight,
            Margin = new Thickness(layout.BadgeX, layout.MetaY, 0, 0),
            Padding = new Thickness(DesignTokens.PopupRatingSourcesBadgePaddingX, 0,
                DesignTokens.PopupRatingSourcesBadgePaddingX, 0),
            Background = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorPopupBadgeBackground)),
            CornerRadius = new CornerRadius(DesignTokens.PopupRatingSourcesBadgeCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = kind,
            IsHitTestVisible = false,
        };
        var status = new TextBlock
        {
            Text = item.Status,
            Width = layout.StatusWidth,
            Height = InfoHeight,
            Margin = new Thickness(layout.StatusX, layout.MetaY, 0, 0),
            FontSize = DesignTokens.PopupRatingSourcesMetaFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextSecondary)),
            TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        var (starsPanel, buttons) = CreateStars(
            item.State.State == XmpRatingState.Rated ? item.State.Value : null, layout.StarsY, SetRating);

        var container = new Grid
        {
            Width = EntryWidth,
            Height = layout.Height,
            Children = { name, badge, status, starsPanel },
        };
        AutomationProperties.SetName(container, item.Name);
        return new EntryView(container, name, badge, status, buttons, layout.TwoLines, shared);
    }

    private EntryView CreateSingleCardEntry(ImageFile target)
    {
        string title = target.DisplayName;
        string secondary = ShotTimeText.FormatShortShotTime(target.PhotoDate) ?? string.Empty;
        double nameWidth = MeasureText(title, DesignTokens.PopupRatingSourcesNameFontSize);
        double timeWidth = Math.Ceiling(MeasureText(secondary, DesignTokens.PopupRatingSourcesMetaFontSize));
        var popupLayout = RatingPopupLayout.SingleRow(nameWidth, timeWidth, StarSize);
        var shared = new RatingSourcesEntryLayout(
            popupLayout.TwoLines,
            popupLayout.Height,
            popupLayout.Name.Width,
            popupLayout.Name.Y,
            popupLayout.Badge.X,
            popupLayout.Badge.Width,
            popupLayout.Time.X,
            popupLayout.Time.Width,
            popupLayout.Stars.Y);

        var name = new TextBlock
        {
            Text = EllipsizeMiddle(title, shared.NameWidth),
            Width = shared.NameWidth,
            Height = InfoHeight,
            Margin = new Thickness(DesignTokens.PopupRatingSourcesEntryPadding, shared.MetaY, 0, 0),
            FontSize = DesignTokens.PopupRatingSourcesNameFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextPrimary)),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
        };
        ToolTipService.SetToolTip(name, title);
        AutomationProperties.SetName(name, title);

        var badge = new Border
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        var status = new TextBlock
        {
            Text = secondary,
            Width = shared.StatusWidth,
            Height = InfoHeight,
            Margin = new Thickness(shared.StatusX, shared.MetaY, 0, 0),
            FontSize = DesignTokens.PopupRatingSourcesMetaFontSize,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextSecondary)),
            TextAlignment = TextAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = shared.StatusWidth > 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        var (starsPanel, buttons) = CreateStars(
            target.Rating >= 0 ? target.Rating : null,
            shared.StarsY,
            rating =>
            {
                Close();
                _ = _main.SetRatingAsync(target, rating);
            });

        var container = new Grid
        {
            Width = EntryWidth,
            Height = shared.Height,
            Children = { name, badge, status, starsPanel },
        };
        AutomationProperties.SetName(container, title);
        return new EntryView(container, name, badge, status, buttons, shared.TwoLines, shared);
    }

    private (StackPanel Panel, List<Button> Buttons) CreateStars(int? rated, double starsY, Action<int> choose)
    {
        var stars = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = StarSize,
            Margin = new Thickness(DesignTokens.PopupRatingSourcesEntryPadding, starsY, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var buttons = new List<Button>(StarCount);
        for (int rating = 0; rating < StarCount; rating++)
        {
            int value = rating;
            bool on = rating > 0 && rating <= (rated ?? 0);
            string glyph = rating == 0 ? WindowsIcons.ClearGlyph : on ? WindowsIcons.StarGlyph : WindowsIcons.StarOutlineGlyph;
            double fontSize = rating == 0
                ? DesignTokens.ToolbarRatingClearGlyphFontSize
                : DesignTokens.ToolbarRatingGlyphFontSize;
            var text = new TextBlock
            {
                Text = glyph,
                FontFamily = WindowsIcons.FontForGlyph(glyph),
                FontSize = fontSize,
                Foreground = new SolidColorBrush(WindowsLayout.Token(rating == 0
                    ? DesignTokens.ColorStarClear
                    : on ? DesignTokens.ColorStarOn : DesignTokens.ColorStarOff)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            // TOOLBAR-03：星排槽位与控件一致——常态透明，悬停/按下只在槽位内画内切正圆。
            var halo = new Ellipse
            {
                Width = StarSize,
                Height = StarSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            var button = new Button
            {
                Width = StarSize,
                Height = StarSize,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(StarSize / 2),
                Content = new Grid { Children = { halo, text } },
            };
            WindowsControlStyles.ApplyRatingSlot(button, halo);
            string label = rating == 0 ? Strings.Rating.StateMissing : Strings.Format.StarCount(rating);
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => choose(value);
            stars.Children.Add(button);
            buttons.Add(button);
        }
        return (stars, buttons);
    }

    private async void SetRating(int rating)
    {
        try
        {
            await _main.RatingSources.SetRatingAsync(rating);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail($"来源浮窗评分失败(rating={rating})", ex);
        }
    }

    internal static EntryLayout MeasureEntryLayout(RatingSourceItem item) => ToEntryLayout(MeasureSharedEntry(item));

    /// <summary>条目三块信息的实测宽度交给共享几何；Windows 文本块无原生控件内边距。</summary>
    private static RatingSourcesEntryLayout MeasureSharedEntry(RatingSourceItem item)
        => RatingSourcesLayout.MeasureEntry(
            MeasureText(item.Name, DesignTokens.PopupRatingSourcesNameFontSize),
            Math.Ceiling(MeasureText(item.Kind, DesignTokens.PopupRatingSourcesMetaFontSize))
                + DesignTokens.PopupRatingSourcesBadgePaddingX * 2,
            Math.Ceiling(MeasureText(item.Status, DesignTokens.PopupRatingSourcesMetaFontSize)));

    /// <summary>共享结果落成 WinUI 落位用的 frame 值。</summary>
    private static EntryLayout ToEntryLayout(RatingSourcesEntryLayout shared) => new(
        shared.TwoLines, shared.Height, shared.NameWidth,
        DesignTokens.PopupRatingSourcesEntryPadding,
        shared.MetaY,
        shared.StatusX,
        shared.StatusWidth,
        shared.BadgeX,
        shared.BadgeWidth,
        shared.StarsY);

    private static string EllipsizeMiddle(string text, double maxWidth)
        => RatingSourcesLayout.EllipsizeMiddle(text, maxWidth,
            candidate => MeasureText(candidate, DesignTokens.PopupRatingSourcesNameFontSize));

    private static double MeasureText(string text, double fontSize)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var block = new TextBlock { Text = text, FontSize = fontSize };
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return block.DesiredSize.Width;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Close();
        _main.RatingSources.PropertyChanged -= OnSourcesChanged;
        _flyout.Closed -= OnClosed;
        _disposed = true;
    }

    internal readonly record struct EntryLayout(
        bool TwoLines,
        double Height,
        double AvailableNameWidth,
        double NameY,
        double MetaY,
        double StatusX,
        double StatusWidth,
        double BadgeX,
        double BadgeWidth,
        double StarsY);

    internal sealed record EntryView(
        Grid Container,
        TextBlock Name,
        Border Badge,
        TextBlock Status,
        IReadOnlyList<Button> Stars,
        bool TwoLines,
        RatingSourcesEntryLayout Layout);
}
