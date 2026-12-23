using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;
using PhotoViewer.Shared;
using UIKit;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// FILM-05：胶片卡片抖动图标点击后的轻量浮层，朝主图内侧展示抖动判定标签（强旋转抖动 / 旋转抖动 / 平移抖动）。
/// 采用窗口内玻璃胶囊，不切换主图；点按外部关闭并透传触摸，再次点按同一入口只关闭不重开。
/// </summary>
internal sealed class iOSShakePopover : IDisposable
{
    private const double PadX = 10;
    private const double PadY = 6;
    private const double Gap = 6;
    private const double MinHeight = 28;
    private const double IconSize = 13;
    private const double FadeDuration = .14;

    private readonly UIView _host;
    private readonly UIVisualEffect _glassEffect = new UIGlassEffect();
    private readonly UIFont _font = UIFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesNameFontSize,
        UIFontWeight.Semibold) ?? throw new InvalidOperationException("系统字体不可用");
    private UIVisualEffectView? _panel;
    private DismissCatcher? _catcher;
    private UIView? _anchor;
    private ImageFile? _target;
    private bool _disposed;

    internal iOSShakePopover(UIView host) => _host = host;

    internal bool IsOpen => _panel != null;
    internal ImageFile? Target => _target;

    internal void Toggle(ImageFile file, UIView anchor, RatingPopupDirection direction)
    {
        if (_disposed || file.IsShake != true) return;
        if (IsOpen && ReferenceEquals(_target, file) && ReferenceEquals(_anchor, anchor))
        {
            Close();
            return;
        }
        Open(file, anchor, direction);
    }

    internal void Open(ImageFile file, UIView anchor, RatingPopupDirection direction)
    {
        if (_disposed || file.IsShake != true || _host.Window == null || anchor.Window == null) return;
        Close(immediate: true);

        string text = string.IsNullOrWhiteSpace(file.ShakeLabel) ? Strings.Tools.DiagTileShake : file.ShakeLabel;
        var iconImage = iOSSymbols.Symbol(iOSSymbols.FilmShake, IconSize);
        var iconView = new UIImageView(CGRect.Empty)
        {
            Image = iconImage,
            ContentMode = UIViewContentMode.Center,
            TintColor = iOSColors.FromToken(DesignTokens.ColorFilmShakeBadge),
            BackgroundColor = UIColor.Clear,
            UserInteractionEnabled = false,
        };
        var label = new UILabel(CGRect.Empty)
        {
            Text = text,
            Font = _font,
            TextColor = UIColor.Label,
            BackgroundColor = UIColor.Clear,
            Lines = 1,
        };
        var iconSize = iconImage.Size;
        var textSize = label.SizeThatFits(new CGSize(240, 40));
        double width = Math.Ceiling(PadX * 2 + (double)iconSize.Width + Gap + (double)textSize.Width);
        double height = Math.Max(MinHeight, Math.Ceiling(PadY * 2 + Math.Max((double)iconSize.Height, (double)textSize.Height)));

        var anchorFrame = anchor.ConvertRectToView(anchor.Bounds, _host);
        var safe = _host.SafeAreaInsets;
        double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
        var bounds = new LayoutRect(
            (double)safe.Left + edge,
            (double)safe.Top + edge,
            Math.Max(width, (double)_host.Bounds.Width - (double)safe.Left - (double)safe.Right - edge * 2),
            Math.Max(height, (double)_host.Bounds.Height - (double)safe.Top - (double)safe.Bottom - edge * 2));
        var placed = RatingControlGeometry.PlacePopup(
            new LayoutRect((double)anchorFrame.X, (double)anchorFrame.Y, (double)anchorFrame.Width, (double)anchorFrame.Height),
            bounds, width, height, direction, DesignTokens.RatingPopupGap);

        var catcher = new DismissCatcher(this)
        {
            Frame = _host.Bounds,
            BackgroundColor = UIColor.Clear,
        };
        var panel = new UIVisualEffectView(_glassEffect)
        {
            Frame = new CGRect(placed.X, placed.Y, placed.Width, placed.Height),
            ClipsToBounds = true,
            AccessibilityLabel = text,
        };
        panel.Layer.CornerRadius = (nfloat)(height / 2);
        iconView.Frame = new CGRect(PadX, (height - (double)iconSize.Height) / 2, iconSize.Width, iconSize.Height);
        label.Frame = new CGRect(PadX + (double)iconSize.Width + Gap, (height - (double)textSize.Height) / 2,
            Math.Ceiling((double)textSize.Width), Math.Ceiling((double)textSize.Height));
        panel.ContentView.AddSubview(iconView);
        panel.ContentView.AddSubview(label);

        _host.AddSubview(catcher);
        _host.AddSubview(panel);
        _catcher = catcher;
        _panel = panel;
        _anchor = anchor;
        _target = file;

        if (!UIAccessibility.IsReduceMotionEnabled)
        {
            panel.Alpha = 0;
            UIView.Animate(FadeDuration, () => panel.Alpha = 1);
        }
    }

    internal void Close(bool immediate = false)
    {
        var panel = _panel;
        var catcher = _catcher;
        _panel = null;
        _catcher = null;
        _anchor = null;
        _target = null;
        catcher?.RemoveFromSuperview();
        catcher?.Dispose();
        if (panel == null) return;
        if (immediate || UIAccessibility.IsReduceMotionEnabled)
        {
            panel.RemoveFromSuperview();
            panel.Dispose();
            return;
        }
        UIView.Animate(FadeDuration, () => panel.Alpha = 0, () =>
        {
            panel.RemoveFromSuperview();
            panel.Dispose();
        });
    }

    private bool IsPointInAnchor(CGPoint point, UIView inView)
    {
        if (_anchor is not { Window: not null } anchor) return false;
        var local = anchor.ConvertPointFromView(point, inView);
        return anchor.Bounds.Inset(-6, -6).Contains(local);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close(immediate: true);
        _glassEffect.Dispose();
    }

    private sealed class DismissCatcher(iOSShakePopover owner) : UIView
    {
        public override UIView? HitTest(CGPoint point, UIEvent? uievent)
        {
            if (uievent?.Type != UIEventType.Touches || !owner.IsOpen) return null;
            if (owner.IsPointInAnchor(point, this)) return this;
            owner.Close();
            return null;
        }

        public override void TouchesBegan(NSSet touches, UIEvent? evt) => owner.Close();
    }
}
