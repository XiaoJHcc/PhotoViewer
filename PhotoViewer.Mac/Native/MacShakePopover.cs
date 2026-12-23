using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;
using PhotoViewer.Shared;

namespace PhotoViewer.Mac.Native;

/// <summary>
/// FILM-05：macOS 轻量抖动判定浮层，采用窗口内无箭头 Liquid Glass 胶囊（<see cref="NSGlassEffectView"/>），
/// 紧邻抖动图标朝主图内侧展示 <c>film.shake</c> 橙黄图标与判定标签（强旋转抖动 / 旋转抖动 / 平移抖动），
/// 不切换主图。
/// </summary>
internal sealed class MacShakePopover : IDisposable
{
    private const double PadX = 10;
    private const double PadY = 6;
    private const double Gap = 6;
    private const double MinHeight = 28;
    private const double IconSize = 13;

    private static readonly NSFont LabelFont =
        NSFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesNameFontSize, NSFontWeight.Semibold)
        ?? throw new InvalidOperationException("系统字体不可用");

    private NSView? _host;
    private NSView? _anchor;
    private ShakeGlassPill? _panel;
    private FlippedView? _content;
    private NSImageView? _iconView;
    private NSTextField? _label;
    private NSObject? _mouseMonitor;
    private ImageFile? _target;
    private bool _disposed;

    internal bool IsOpen => _panel is { Hidden: false };

    internal bool OwnsWindow(NSWindow? window)
        => window != null && ReferenceEquals(window, _host?.Window);

    internal void Toggle(ImageFile file, NSView host, NSView anchor, RatingPopupDirection direction)
    {
        if (_disposed || file.IsShake != true) return;
        if (IsOpen && ReferenceEquals(_target, file) && ReferenceEquals(_anchor, anchor))
        {
            Close();
            return;
        }
        Show(file, host, anchor, direction);
    }

    internal void Show(ImageFile file, NSView host, NSView anchor, RatingPopupDirection direction)
    {
        if (_disposed || file.IsShake != true || host.Window == null || anchor.Window == null) return;
        Close();
        EnsureViews();

        string text = string.IsNullOrWhiteSpace(file.ShakeLabel) ? Strings.Tools.DiagTileShake : file.ShakeLabel;
        var icon = MacSymbols.Get(MacSymbols.FilmShake, IconSize);
        _iconView!.Image = icon;
        _label!.StringValue = text;
        _label.SizeToFit();

        double width = Math.Ceiling(PadX * 2 + (double)icon.Size.Width + Gap + (double)_label.Frame.Width);
        double height = Math.Max(MinHeight, Math.Ceiling(PadY * 2 + Math.Max((double)icon.Size.Height, (double)_label.Frame.Height)));

        var anchorRect = anchor.ConvertRectToView(anchor.Bounds, host);
        double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
        var bounds = new LayoutRect(
            edge,
            edge,
            Math.Max(width, (double)host.Bounds.Width - edge * 2),
            Math.Max(height, (double)host.Bounds.Height - edge * 2));
        var placed = RatingControlGeometry.PlacePopup(
            new LayoutRect((double)anchorRect.X, (double)anchorRect.Y, (double)anchorRect.Width, (double)anchorRect.Height),
            bounds, width, height, direction, DesignTokens.RatingPopupGap);

        _content!.Frame = new CGRect(0, 0, width, height);
        _iconView.Frame = new CGRect(PadX, (height - (double)icon.Size.Height) / 2,
            icon.Size.Width, icon.Size.Height);
        _label.Frame = new CGRect(PadX + (double)icon.Size.Width + Gap, (height - (double)_label.Frame.Height) / 2,
            Math.Ceiling((double)_label.Frame.Width), Math.Ceiling((double)_label.Frame.Height));

        _panel!.CornerRadius = (nfloat)(height / 2);
        _panel.Frame = new CGRect(placed.X, placed.Y, placed.Width, placed.Height);
        _panel.AccessibilityLabel = text;
        _panel.Hidden = false;
        if (!ReferenceEquals(_panel.Superview, host))
        {
            _panel.RemoveFromSuperview();
            host.AddSubview(_panel);
        }
        else
        {
            host.AddSubview(_panel, NSWindowOrderingMode.Above, null);
        }

        _host = host;
        _anchor = anchor;
        _target = file;
        InstallMouseMonitor();
    }

    internal void Close()
    {
        RemoveMouseMonitor();
        _host = null;
        _anchor = null;
        _target = null;
        if (_panel != null)
        {
            _panel.Hidden = true;
        }
    }

    private void EnsureViews()
    {
        if (_panel != null) return;
        _content = new FlippedView(CGRect.Empty);
        _iconView = new NSImageView(CGRect.Empty)
        {
            ImageScaling = NSImageScale.None,
            ContentTintColor = MacDesignColors.Argb(DesignTokens.ColorFilmShakeBadge),
        };
        _label = new NSTextField
        {
            Font = LabelFont,
            TextColor = NSColor.Label,
            Editable = false,
            Selectable = false,
            Bordered = false,
            DrawsBackground = false,
            MaximumNumberOfLines = 1,
        };
        _content.AddSubview(_iconView);
        _content.AddSubview(_label);
        _panel = new ShakeGlassPill
        {
            Style = NSGlassEffectViewStyle.Regular,
            ContentView = _content,
            Hidden = true,
        };
    }

    private void InstallMouseMonitor()
    {
        RemoveMouseMonitor();
        const NSEventMask mask = NSEventMask.LeftMouseDown | NSEventMask.RightMouseDown | NSEventMask.OtherMouseDown;
        _mouseMonitor = NSEvent.AddLocalMonitorForEventsMatchingMask(mask, nativeEvent =>
        {
            if (_panel == null || _panel.Hidden || _host == null) return nativeEvent;
            if (nativeEvent.Window == _host.Window)
            {
                var pointInHost = _host.ConvertPointFromView(nativeEvent.LocationInWindow, null);
                if (_panel.Frame.Contains(pointInHost)) return nativeEvent;
                if (_anchor != null && _anchor.Window == nativeEvent.Window)
                {
                    var pointInAnchor = _anchor.ConvertPointFromView(nativeEvent.LocationInWindow, null);
                    if (_anchor.Bounds.Contains(pointInAnchor)) return nativeEvent;
                }
            }
            Close();
            return nativeEvent;
        });
    }

    private void RemoveMouseMonitor()
    {
        if (_mouseMonitor == null) return;
        NSEvent.RemoveMonitor(_mouseMonitor);
        _mouseMonitor.Dispose();
        _mouseMonitor = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        _panel?.RemoveFromSuperview();
        _panel?.Dispose();
        _panel = null;
        _content?.Dispose();
        _content = null;
        _iconView?.Dispose();
        _iconView = null;
        _label?.Dispose();
        _label = null;
    }

    private sealed class FlippedView(CGRect frame) : NSView(frame) { public override bool IsFlipped => true; }

    private sealed class ShakeGlassPill : MacGlassEffectView
    {
        public override NSView? HitTest(CGPoint point)
            => !Hidden && Frame.Contains(point) ? this : null;
    }
}
