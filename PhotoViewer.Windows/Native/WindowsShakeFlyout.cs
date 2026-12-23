using System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// FILM-05：Windows 原生轻量抖动判定浮层（<see cref="Flyout"/> + DesktopAcrylicBackdrop），
/// 紧邻抖动图标朝主图内侧弹出，显示 <c>film.shake</c> 橙黄图标与判定标签，不切换主图。
/// </summary>
internal sealed class WindowsShakeFlyout : IDisposable
{
    private readonly Flyout _flyout;
    private readonly TextBlock _label;
    private ImageFile? _target;
    private bool _disposed;

    internal WindowsShakeFlyout()
    {
        var icon = new TextBlock
        {
            Text = WindowsIcons.ShakeGlyph,
            FontFamily = WindowsIcons.RegularFont,
            FontSize = 13,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorFilmShakeBadge)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _label = new TextBlock
        {
            FontSize = DesignTokens.PopupRatingSourcesNameFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(WindowsLayout.Token(DesignTokens.ColorTextPrimary)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        row.Children.Add(icon);
        row.Children.Add(_label);

        var presenterStyle = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = (Style)Application.Current.Resources["DefaultFlyoutPresenterStyle"],
        };
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty,
            Application.Current.Resources["DesktopAcrylicTransparentBrush"]));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(10, 6, 10, 6)));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.MinWidthProperty, 0.0));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.MinHeightProperty, 0.0));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.CornerRadiusProperty,
            new CornerRadius(DesignTokens.PopupRatingSourcesCornerRadius)));

        _flyout = new Flyout
        {
            Content = row,
            FlyoutPresenterStyle = presenterStyle,
            SystemBackdrop = (SystemBackdrop)Application.Current.Resources["AcrylicBackgroundFillColorDefaultBackdrop"],
            ShouldConstrainToRootBounds = false,
        };
        _flyout.Closed += (_, _) => _target = null;
    }

    internal bool IsOpen => _flyout.IsOpen;

    internal void Toggle(ImageFile file, FrameworkElement anchor, bool rowLayout)
    {
        if (_disposed || file.IsShake != true) return;
        if (_flyout.IsOpen && ReferenceEquals(_target, file))
        {
            Close();
            return;
        }
        Close();
        _label.Text = string.IsNullOrWhiteSpace(file.ShakeLabel) ? Strings.Tools.DiagTileShake : file.ShakeLabel;
        _target = file;
        _flyout.ShowAt(anchor, new FlyoutShowOptions
        {
            Placement = rowLayout ? FlyoutPlacementMode.Bottom : FlyoutPlacementMode.Right,
            ShowMode = FlyoutShowMode.Transient,
        });
    }

    internal void Close()
    {
        _target = null;
        if (_flyout.IsOpen) _flyout.Hide();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }
}
