using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;
using PhotoViewer.ViewModels.Main;
using System.ComponentModel;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// RATING-04：纵向列出各来源真值，任一条目的评分都统一写入全部来源。
/// 浮窗宽度由星级控件（0 号清零叉 + 5 星）决定；三信息默认同行，文件名放不下时改为双行。
/// 浮窗自身不绘制背景或描边，毛玻璃材质由 <see cref="NSPopover"/> 提供。
/// 条目随共享 <see cref="RatingSourcesViewModel.Items"/> 的实时变化重建；popover/controller/content
/// 在主窗口生命周期内复用同一套实例，关闭后 AppKit 的迟后访问仍落到存活对象上。
/// </summary>
internal sealed class MacRatingSourcesPopover : IDisposable
{
    private static readonly NSFont NameFont =
        NSFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesNameFontSize)
        ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly NSFont MetaFont =
        NSFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesMetaFontSize)
        ?? throw new InvalidOperationException("系统字体不可用");
    private static readonly double NameFieldHeight = CellHeight(NameFont);
    private static readonly double MetaFieldHeight = CellHeight(MetaFont);

    private readonly MainViewModel _main;
    private Presentation? _presentation;
    private NSView? _positioningView;
    private ImageFile? _singleCardTarget;
    private bool _disposed;

    internal bool IsOpen => _presentation?.Popover.Shown == true;
    internal bool IsAnchoredToControlBar { get; private set; }
    internal NSView Content => _presentation?.Content ?? throw new InvalidOperationException("来源浮窗未展开");
    internal IReadOnlyList<EntryView> EntryViews => _presentation?.Entries ?? [];
    internal IReadOnlyList<NSBox> DividerViews => _presentation?.Dividers ?? [];
    internal NSRectEdge? LastPreferredEdge { get; private set; }
    /// <summary>本次锚点在主窗口根视图内的矩形；卡片入口只复制矩形，不持有虚拟化按钮。</summary>
    internal CGRect? AnchorRect { get; private set; }
    /// <summary>当前持有的原生浮窗数；创建后恒为 1，供反复开合验收。</summary>
    internal int PresentationCount => _presentation == null ? 0 : 1;
    internal IntPtr PopoverHandle => _presentation?.Popover.Handle ?? IntPtr.Zero;
    internal IntPtr ControllerHandle => _presentation?.Controller.Handle ?? IntPtr.Zero;
    internal CGSize ContentSize => _presentation?.Popover.ContentSize ?? CGSize.Empty;
    /// <summary>条目内可用的信息宽度，等于星级控件整体宽度。</summary>
    internal static double EntryContentWidth => RatingSourcesLayout.EntryContentWidth;

    internal bool OwnsWindow(NSWindow? window)
        => window != null && (ReferenceEquals(window, _presentation?.Content.Window)
            || ReferenceEquals(window, _positioningView?.Window));

    internal MacRatingSourcesPopover(MainViewModel main)
    {
        _main = main;
        _main.RatingSources.PropertyChanged += OnSourcesChanged;
    }

    private void OnSourcesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed) return;
        if (args.PropertyName == nameof(RatingSourcesViewModel.Items))
        {
            if (IsOpen) Refresh();
            return;
        }
        if (args.PropertyName == nameof(RatingSourcesViewModel.IsOpen) && !_main.RatingSources.IsOpen) Close();
    }

    internal void Show(NSView positioningView, CGRect positioningRect, NSRectEdge preferredEdge, bool controlBarAnchor)
    {
        if (_disposed) return;
        if (_main.RatingSources.Items.Count == 0)
        {
            _main.RatingSources.Close();
            return;
        }
        ClosePresentation();
        _positioningView = positioningView;
        IsAnchoredToControlBar = controlBarAnchor;
        AnchorRect = positioningRect;
        var presentation = GetOrCreatePresentation();
        Refresh();
        // RATING-04：横排卡片入口默认向下；底部卡片在屏幕下方放不下时改向上。
        var edge = ResolveEdge(preferredEdge, positioningRect, presentation.Content.Frame.Size, controlBarAnchor);
        LastPreferredEdge = edge;
        presentation.Popover.Show(positioningRect, positioningView, edge);
    }

    /// <summary>
    /// RATING-04 / RATING-07：非冲突卡片的单条目星级弹窗；复用同一浮窗与条目样式，
    /// 不依赖冲突来源订阅，点选任意星位后立即关闭并在后台写回。
    /// </summary>
    internal void ShowSingleCard(ImageFile target, NSView positioningView, CGRect positioningRect, NSRectEdge preferredEdge)
    {
        if (_disposed) return;
        _main.RatingSources.Close();
        ClosePresentation();
        _singleCardTarget = target;
        _positioningView = positioningView;
        IsAnchoredToControlBar = false;
        AnchorRect = positioningRect;
        var presentation = GetOrCreatePresentation();
        RefreshSingleCard(presentation, target);
        var edge = ResolveEdge(preferredEdge, positioningRect, presentation.Content.Frame.Size, false);
        LastPreferredEdge = edge;
        presentation.Popover.Show(positioningRect, positioningView, edge);
    }

    private Presentation GetOrCreatePresentation()
    {
        if (_presentation is { } existing) return existing;
        var presentation = new Presentation();
        presentation.CloseObserver = NSPopover.Notifications.ObserveDidClose(presentation.Popover, (_, _) =>
        {
            // 快速重开时，迟到的 DidClose 可以晚于新 Show 到达；此时它不属于当前展示。
            if (presentation.Popover.Shown || _disposed) return;
            ClosePresentation();
            if (_main.RatingSources.IsOpen) _main.RatingSources.Close();
        });
        _presentation = presentation;
        return presentation;
    }

    /// <summary>控制栏入口按令牌方向不变；卡片入口仅在屏幕下方放不下时改向上，两侧都不够时保留默认向下。</summary>
    private NSRectEdge ResolveEdge(NSRectEdge preferredEdge, CGRect positioningRect, CGSize contentSize, bool controlBarAnchor)
    {
        if (controlBarAnchor || preferredEdge != NSRectEdge.MaxYEdge || _positioningView is not { } view) return preferredEdge;
        var window = view.Window;
        var screen = window?.Screen ?? NSScreen.MainScreen;
        if (window == null || screen == null) return preferredEdge;
        var screenRect = window.ConvertRectToScreen(view.ConvertRectToView(positioningRect, null));
        var visible = screen.VisibleFrame;
        double below = (double)(screenRect.Y - visible.Y);
        double above = (double)(visible.Y + visible.Height - (screenRect.Y + screenRect.Height));
        return RatingSourcesLayout.ResolveDirection(RatingSourcesAnchorKind.Card, false, above, below,
                (double)contentSize.Height) == RatingSourcesDirection.Up
            ? NSRectEdge.MinYEdge
            : preferredEdge;
    }

    /// <summary>内容视图保持透明，让 NSPopover 自己的毛玻璃与圆角成为唯一一层外观。</summary>
    private static PopupContentView CreateContent() => new();

    internal void Refresh()
    {
        if (_presentation is not { } presentation) return;
        if (_singleCardTarget is { } single)
        {
            RefreshSingleCard(presentation, single);
            return;
        }
        ClearEntries(presentation);
        var items = _main.RatingSources.Items;
        var layouts = new List<RatingSourcesEntryLayout>(items.Count);
        var entries = new List<EntryView>(items.Count);
        foreach (var item in items)
        {
            var layout = MeasureLayout(item.Name, item.Kind, item.Status, out var sharedLayout);
            layouts.Add(sharedLayout);
            entries.Add(CreateEntry(item, layout));
        }
        double y = DesignTokens.PopupPadding;
        for (int index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var layout = layouts[index];
            entry.Container.Frame = new CGRect(DesignTokens.PopupPadding, y, RatingSourcesLayout.EntryWidth, layout.Height);
            presentation.Content.AddSubview(entry.Container);
            presentation.Entries.Add(entry);
            y += layout.Height;
            if (index < entries.Count - 1)
            {
                var divider = new NSBox
                {
                    Frame = new CGRect(
                        DesignTokens.PopupPadding,
                        y + (DesignTokens.PopupRatingSourcesEntrySpacing - DesignTokens.PopupRatingSourcesDividerHeight) / 2,
                        RatingSourcesLayout.EntryWidth,
                        DesignTokens.PopupRatingSourcesDividerHeight),
                    BoxType = NSBoxType.NSBoxSeparator,
                    Title = "",
                    TitlePosition = NSTitlePosition.NoTitle,
                };
                presentation.Content.AddSubview(divider);
                presentation.Dividers.Add(divider);
            }
            y += DesignTokens.PopupRatingSourcesEntrySpacing;
        }
        double height = RatingSourcesLayout.ContentHeight(layouts);
        var size = new CGSize(RatingSourcesLayout.ContentWidth, height);
        presentation.Popover.ContentSize = size;
        if (IsOpen) presentation.Content.LayoutSubtreeIfNeeded();
    }

    private void RefreshSingleCard(Presentation presentation, ImageFile target)
    {
        ClearEntries(presentation);
        string time = ShotTimeText.FormatShortShotTime(target.PhotoDate) ?? string.Empty;
        var layout = MeasureSingleLayout(target.DisplayName, time);
        var entry = CreateSingleCardEntry(target, time, layout);
        entry.Container.Frame = new CGRect(
            DesignTokens.PopupPadding, DesignTokens.PopupPadding, RatingSourcesLayout.EntryWidth, layout.Height);
        presentation.Content.AddSubview(entry.Container);
        presentation.Entries.Add(entry);
        var size = new CGSize(
            RatingSourcesLayout.ContentWidth,
            DesignTokens.PopupPadding * 2 + layout.Height);
        presentation.Popover.ContentSize = size;
        if (IsOpen) presentation.Content.LayoutSubtreeIfNeeded();
    }

    private static EntryLayout MeasureSingleLayout(string name, string time)
    {
        double padding = DesignTokens.PopupRatingSourcesEntryPadding;
        double nameWidth = Measure(name, NameFont);
        double timeWidth = string.IsNullOrEmpty(time) ? 0 : Measure(time, MetaFont);
        var shared = RatingPopupLayout.SingleRow(nameWidth, timeWidth, RatingSourcesLayout.SlotSize);
        double nameY = padding + (RatingSourcesLayout.InfoHeight - NameFieldHeight) / 2;
        double metaY = padding + (RatingSourcesLayout.InfoHeight - MetaFieldHeight) / 2;
        return new EntryLayout(
            shared.TwoLines,
            shared.Height,
            new CGRect(shared.Name.X, nameY, shared.Name.Width, NameFieldHeight),
            new CGRect(shared.Badge.X, shared.Badge.Y, shared.Badge.Width, RatingSourcesLayout.InfoHeight),
            new CGRect(shared.Time.X, metaY, shared.Time.Width, MetaFieldHeight),
            shared.Stars.Y);
    }

    /// <summary>条目布局：默认三信息同行；文件名放不下时文件名独占首行，来源与状态仍居右。</summary>
    /// <param name="name">来源文件名。</param>
    /// <param name="kind">来源类型标签（内嵌格式或 XMP）。</param>
    /// <param name="status">该来源的当前值/状态。</param>
    internal static EntryLayout MeasureEntryLayout(string name, string kind, string status)
        => MeasureLayout(name, kind, status, out _);

    private static EntryLayout MeasureLayout(string name, string kind, string status,
        out RatingSourcesEntryLayout sharedLayout)
    {
        double padding = DesignTokens.PopupRatingSourcesEntryPadding;
        double badgeWidth = Math.Ceiling(Measure(kind, MetaFont))
            + DesignTokens.PopupRatingSourcesBadgePaddingX * 2;
        double statusWidth = Math.Ceiling(Measure(status, MetaFont));
        var shared = RatingSourcesLayout.MeasureEntry(Measure(name, NameFont), badgeWidth, statusWidth);
        sharedLayout = shared;
        double nameY = padding + (RatingSourcesLayout.InfoHeight - NameFieldHeight) / 2;
        double metaY = shared.MetaY + (RatingSourcesLayout.InfoHeight - MetaFieldHeight) / 2;
        return new EntryLayout(
            shared.TwoLines,
            shared.Height,
            new CGRect(padding, nameY, shared.NameWidth, NameFieldHeight),
            new CGRect(shared.BadgeX, shared.MetaY, shared.BadgeWidth, RatingSourcesLayout.InfoHeight),
            new CGRect(shared.StatusX, metaY, shared.StatusWidth, MetaFieldHeight),
            shared.StarsY);
    }

    private EntryView CreateEntry(RatingSourceItem item, EntryLayout layout)
    {
        double badgePadding = DesignTokens.PopupRatingSourcesBadgePaddingX;
        var name = Label(item.Name, layout.NameFrame, NameFont, DesignTokens.ColorTextPrimary,
            NSLineBreakMode.TruncatingMiddle, NSTextAlignment.Left);
        var kind = Label(item.Kind, new CGRect(badgePadding, (RatingSourcesLayout.InfoHeight - MetaFieldHeight) / 2,
            Math.Max(0, layout.BadgeFrame.Width - badgePadding * 2), MetaFieldHeight), MetaFont,
            DesignTokens.ColorTextSecondary, NSLineBreakMode.TruncatingTail, NSTextAlignment.Left);
        var badge = new NSBox
        {
            Frame = layout.BadgeFrame,
            BoxType = NSBoxType.NSBoxCustom,
            Transparent = false,
            FillColor = NSColor.QuaternaryLabel,
            BorderWidth = 0,
            BorderColor = NSColor.Clear,
            CornerRadius = (nfloat)DesignTokens.PopupRatingSourcesBadgeCornerRadius,
            Title = "",
            TitlePosition = NSTitlePosition.NoTitle,
            ContentViewMargins = new CGSize(badgePadding, (RatingSourcesLayout.InfoHeight - MetaFieldHeight) / 2),
            ContentView = kind,
        };
        var status = Label(item.Status, layout.StatusFrame, MetaFont, DesignTokens.ColorTextSecondary,
            NSLineBreakMode.TruncatingTail, NSTextAlignment.Right);
        // 只有 Rated 才点亮星；Missing / Invalid / 不可读 / 冲突 / 已拒绝都不冒充 0 星。
        int? rated = item.State.State == XmpRatingState.Rated ? item.State.Value : null;
        var stars = CreateStars(rated, layout.StarsY, rating => _ = _main.RatingSources.SetRatingAsync(rating));

        var container = new PopupContentView { Frame = new CGRect(0, 0, RatingSourcesLayout.EntryWidth, layout.Height) };
        container.AddSubview(name);
        container.AddSubview(badge);
        container.AddSubview(status);
        foreach (var star in stars) container.AddSubview(star);
        return new EntryView(container, name, badge, kind, status, stars, layout.TwoLines);
    }

    private EntryView CreateSingleCardEntry(ImageFile target, string time, EntryLayout layout)
    {
        var name = Label(target.DisplayName, layout.NameFrame, NameFont, DesignTokens.ColorTextPrimary,
            NSLineBreakMode.TruncatingMiddle, NSTextAlignment.Left);
        var kind = Label(string.Empty, CGRect.Empty, MetaFont, DesignTokens.ColorTextSecondary,
            NSLineBreakMode.TruncatingTail, NSTextAlignment.Left);
        kind.Hidden = true;
        var badge = new NSBox
        {
            Frame = CGRect.Empty,
            BoxType = NSBoxType.NSBoxCustom,
            Transparent = false,
            FillColor = NSColor.QuaternaryLabel,
            BorderWidth = 0,
            BorderColor = NSColor.Clear,
            CornerRadius = (nfloat)DesignTokens.PopupRatingSourcesBadgeCornerRadius,
            Title = "",
            TitlePosition = NSTitlePosition.NoTitle,
            Hidden = true,
        };
        var status = Label(time, layout.StatusFrame, MetaFont, DesignTokens.ColorTextSecondary,
            NSLineBreakMode.TruncatingTail, NSTextAlignment.Right);
        var stars = CreateStars(target.Rating, layout.StarsY, rating =>
        {
            Close();
            _ = _main.SetRatingAsync(target, rating);
        });
        var container = new PopupContentView { Frame = new CGRect(0, 0, RatingSourcesLayout.EntryWidth, layout.Height) };
        container.AddSubview(name);
        container.AddSubview(badge);
        container.AddSubview(kind);
        container.AddSubview(status);
        foreach (var star in stars) container.AddSubview(star);
        return new EntryView(container, name, badge, kind, status, stars, layout.TwoLines);
    }

    private static List<NSButton> CreateStars(int? rated, double starsY, Action<int> onRating)
    {
        double padding = DesignTokens.PopupRatingSourcesEntryPadding;
        var stars = new List<NSButton>(RatingSourcesLayout.SlotCount);
        for (int rating = 0; rating < RatingSourcesLayout.SlotCount; rating++)
        {
            int target = rating;
            string symbol = rating == 0
                ? MacSymbols.RatingClear
                : rating <= (rated ?? 0) ? MacSymbols.RatingStarFilled : MacSymbols.RatingStar;
            var color = MacDesignColors.Argb(rating == 0 ? DesignTokens.ColorStarClear
                : rating <= (rated ?? 0) ? DesignTokens.ColorStarOn : DesignTokens.ColorStarOff);
            var button = MacControlBar.ToolbarButton.Create(symbol,
                rating == 0 ? Strings.Rating.StateMissing : Strings.Format.StarCount(rating),
                () => onRating(target), RatingSourcesLayout.SlotSize, false);
            button.Frame = new CGRect(
                padding + rating * (RatingSourcesLayout.SlotSize + RatingSourcesLayout.SlotSpacing),
                starsY, RatingSourcesLayout.SlotSize, RatingSourcesLayout.SlotSize);
            button.RefusesFirstResponder = true;
            button.ContentTintColor = color;
            button.Image = MacSymbols.Get(symbol, color);
            stars.Add(button);
        }
        return stars;
    }

    private static NSTextField Label(string text, CGRect frame, NSFont font, uint color,
        NSLineBreakMode breakMode, NSTextAlignment alignment)
        => new(frame)
        {
            Cell = new MacFlushTextFieldCell(),
            StringValue = text,
            Editable = false,
            Selectable = false,
            Bordered = false,
            DrawsBackground = false,
            Alignment = alignment,
            LineBreakMode = breakMode,
            MaximumNumberOfLines = 1,
            Font = font,
            TextColor = MacDesignColors.Argb(color),
        };

    private static double Measure(string text, NSFont font)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        using var attributes = new NSDictionary(NSStringAttributeKey.Font, font);
        using var attributed = new NSAttributedString(text, attributes);
        return (double)attributed.Size.Width;
    }

    /// <summary>标准文本控件的实际字高，用于在同一信息行内垂直居中。</summary>
    private static double CellHeight(NSFont font)
    {
        using var field = new NSTextField
        {
            Cell = new MacFlushTextFieldCell(),
            StringValue = "Ag",
            Font = font,
            Editable = false,
            Selectable = false,
            Bordered = false,
            DrawsBackground = false,
            MaximumNumberOfLines = 1,
        };
        return (double)field.Cell!.CellSize.Height;
    }

    private static void ClearEntries(Presentation presentation)
    {
        foreach (var entry in presentation.Entries)
        {
            entry.Container.RemoveFromSuperview();
            entry.Container.Dispose();
        }
        presentation.Entries.Clear();
        foreach (var divider in presentation.Dividers)
        {
            divider.RemoveFromSuperview();
            divider.Dispose();
        }
        presentation.Dividers.Clear();
    }

    private void ClosePresentation()
    {
        _positioningView = null;
        _singleCardTarget = null;
        IsAnchoredToControlBar = false;
        AnchorRect = null;
        if (_presentation is { } presentation && presentation.Popover.Shown) presentation.Popover.Close();
    }

    internal void Close()
    {
        ClosePresentation();
        if (_main.RatingSources.IsOpen) _main.RatingSources.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _main.RatingSources.PropertyChanged -= OnSourcesChanged;
        ClosePresentation();
        _presentation?.CloseObserver?.Dispose();
        _disposed = true;
    }

    /// <summary>条目布局结果：是否双行、条目高、三块文本与星排的 frame。</summary>
    internal readonly record struct EntryLayout(
        bool TwoLines,
        double Height,
        CGRect NameFrame,
        CGRect BadgeFrame,
        CGRect StatusFrame,
        double StarsY);

    /// <summary>单个来源条目：普通容器 + 标准文本/标签控件与 0–5 按钮。</summary>
    internal sealed record EntryView(
        NSView Container,
        NSTextField Name,
        NSBox Badge,
        NSTextField Kind,
        NSTextField Status,
        IReadOnlyList<NSButton> Stars,
        bool TwoLines)
    {
        internal CGRect Frame => Container.Frame;
    }

    private sealed class Presentation
    {
        internal PopupContentView Content { get; } = CreateContent();
        internal NSViewController Controller { get; }
        internal NSPopover Popover { get; }
        internal List<EntryView> Entries { get; } = [];
        internal List<NSBox> Dividers { get; } = [];
        internal NSObject? CloseObserver { get; set; }

        internal Presentation()
        {
            Controller = new NSViewController { View = Content };
            Popover = new NSPopover
            {
                Behavior = NSPopoverBehavior.Transient,
                Animates = false,
                Appearance = MacDesignColors.DarkAqua,
                ContentViewController = Controller,
            };
        }
    }

    private sealed class PopupContentView : NSView
    {
        public override bool IsFlipped => true;
        public override bool AcceptsFirstResponder() => false;
    }
}
