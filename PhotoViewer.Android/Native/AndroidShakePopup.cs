using System;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;
using PhotoViewer.Shared;

namespace PhotoViewer.Android.Native;

/// <summary>
/// FILM-05：胶片卡片抖动图标点击后的轻量玻璃胶囊浮层，展示抖动判定标签（强旋转抖动 / 旋转抖动 / 平移抖动）。
/// 复用窗口级 <see cref="AndroidGlassPopupLayer"/>，不切换主图；点击外部或再次点击同一入口即关闭。
/// </summary>
internal sealed class AndroidShakePopup : IDisposable
{
    private const double PadXDp = 10;
    private const double PadYDp = 6;
    private const double GapDp = 6;
    private const double MinHeightDp = 28;
    private const double IconSizeDp = 13;

    private readonly View _host;
    private readonly AndroidGlassPopupLayer _popupLayer;
    private readonly Func<AndroidInsets> _safeInsets;
    private AndroidGlassPopupSession? _session;
    private ImageFile? _target;
    private ImageFile? _lastDismissedTarget;
    private long _lastDismissedAtMs;
    private bool _disposed;

    internal AndroidShakePopup(View host, AndroidGlassPopupLayer popupLayer, Func<AndroidInsets> safeInsets)
    {
        _host = host;
        _popupLayer = popupLayer;
        _safeInsets = safeInsets;
    }

    internal bool IsOpen => _session is { IsOpen: true };

    internal void Toggle(ImageFile file, Rect badgeScreenRect, RatingPopupDirection direction, View entry)
    {
        if (_disposed || file.IsShake != true) return;
        if (IsOpen && ReferenceEquals(_target, file))
        {
            Close();
            return;
        }
        // 点按同一入口若刚被弹层失焦关闭，不立即重开。
        if (ReferenceEquals(_lastDismissedTarget, file)
            && SystemClock.UptimeMillis() - _lastDismissedAtMs < 180)
        {
            _lastDismissedTarget = null;
            return;
        }
        Open(file, badgeScreenRect, direction, entry);
    }

    internal void Open(ImageFile file, Rect badgeScreenRect, RatingPopupDirection direction, View entry)
    {
        if (_disposed || file.IsShake != true || _host.Width < 1 || _host.Height < 1) return;
        Close();

        var context = _host.Context!;
        double density = AndroidUiTheme.Density(context);
        string text = string.IsNullOrWhiteSpace(file.ShakeLabel) ? Strings.Tools.DiagTileShake : file.ShakeLabel;

        var row = new LinearLayout(context)
        {
            Orientation = Orientation.Horizontal,
        };
        row.SetGravity(GravityFlags.CenterVertical);
        int padX = (int)Math.Round(PadXDp * density);
        int padY = (int)Math.Round(PadYDp * density);
        row.SetPadding(padX, padY, padX, padY);

        var iconView = new TextView(context)
        {
            Text = AndroidIcons.Shake,
        };
        iconView.SetIncludeFontPadding(false);
        iconView.SetTextSize(ComplexUnitType.Dip, (float)IconSizeDp);
        iconView.SetTextColor(AndroidUiTheme.ShakeBadge);
        if (AndroidUiTheme.IconTypeface(context) is { } iconTypeface) iconView.Typeface = iconTypeface;
        row.AddView(iconView, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        var label = new TextView(context)
        {
            Text = text,
        };
        label.SetIncludeFontPadding(false);
        label.SetSingleLine(true);
        label.SetTextSize(ComplexUnitType.Sp, (float)DesignTokens.PopupRatingSourcesNameFontSize);
        label.SetTextColor(AndroidUiTheme.TextPrimary);
        label.SetTypeface(Typeface.Default, TypefaceStyle.Bold);
        var labelParams = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = (int)Math.Round(GapDp * density),
        };
        row.AddView(label, labelParams);

        int maxWidthPx = Math.Max(1, _host.Width - (int)Math.Round(DesignTokens.PopupRatingSourcesEdgeMargin * 2 * density));
        row.Measure(
            View.MeasureSpec.MakeMeasureSpec(maxWidthPx, MeasureSpecMode.AtMost),
            View.MeasureSpec.MakeMeasureSpec(_host.Height, MeasureSpecMode.AtMost));
        double widthDp = Math.Ceiling(row.MeasuredWidth / density);
        double heightDp = Math.Max(MinHeightDp, Math.Ceiling(row.MeasuredHeight / density));

        using var anchorWin = _popupLayer.ToWindow(badgeScreenRect);
        var anchorDp = new LayoutRect(
            anchorWin.Left / density,
            anchorWin.Top / density,
            Math.Max(1, anchorWin.Width() / density),
            Math.Max(1, anchorWin.Height() / density));
        var safe = _safeInsets();
        double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
        double rootW = _popupLayer.Width / density;
        double rootH = _popupLayer.Height / density;
        var bounds = new LayoutRect(
            safe.Left + edge,
            safe.Top + edge,
            Math.Max(widthDp, rootW - safe.Left - safe.Right - edge * 2),
            Math.Max(heightDp, rootH - safe.Top - safe.Bottom - edge * 2));
        var placed = RatingControlGeometry.PlacePopup(
            anchorDp, bounds, widthDp, heightDp, direction, DesignTokens.RatingPopupGap);
        var framePx = new Rect(
            (int)Math.Round(placed.X * density),
            (int)Math.Round(placed.Y * density),
            (int)Math.Round(placed.MaxX * density),
            (int)Math.Round(placed.MaxY * density));

        _target = file;
        AndroidGlassPopupSession? opened = null;
        opened = _popupLayer.Show(new AndroidGlassPopupRequest(
            row, framePx, heightDp / 2.0,
            AndroidUiTheme.FromToken(DesignTokens.ColorPopupBackground),
            Color.Transparent!, 0, text, entry,
            () => OnClosed(opened)));
        if (opened == null)
        {
            _target = null;
            return;
        }
        _session = opened;
    }

    internal bool Close()
    {
        var session = _session;
        if (session == null) return false;
        _session = null;
        _target = null;
        return _popupLayer.Dismiss(session);
    }

    private void OnClosed(AndroidGlassPopupSession? session)
    {
        if (session != null && !ReferenceEquals(_session, session)) return;
        _lastDismissedTarget = _target;
        _lastDismissedAtMs = SystemClock.UptimeMillis();
        _session = null;
        _target = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }
}
