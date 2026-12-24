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
    private const double MinCapsuleHeight = 32.0;

    private readonly Flyout _flyout;
    private readonly StackPanel _row;
    private readonly TextBlock _label;
    private FlyoutPresenter? _presenter;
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
        _row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _row.Children.Add(icon);
        _row.Children.Add(_label);

        var presenterStyle = new Style(typeof(FlyoutPresenter))
        {
            BasedOn = (Style)Application.Current.Resources["DefaultFlyoutPresenterStyle"],
        };
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.BackgroundProperty,
            Application.Current.Resources["DesktopAcrylicTransparentBrush"]));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.PaddingProperty, new Thickness(12, 5, 12, 5)));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.MinWidthProperty, 0.0));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.MinHeightProperty, MinCapsuleHeight));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        // 胶囊圆角不得超过实际半高：DesktopAcrylicBackdrop 裁剪与 ThemeShadow 九宫格对超大圆角会失配并拉出梭形与底部错位投影。
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.CornerRadiusProperty,
            new CornerRadius(MinCapsuleHeight / 2)));

        _flyout = new Flyout
        {
            Content = _row,
            FlyoutPresenterStyle = presenterStyle,
            SystemBackdrop = (SystemBackdrop)Application.Current.Resources["AcrylicBackgroundFillColorDefaultBackdrop"],
            ShouldConstrainToRootBounds = false,
            // 窗口化 Flyout 开场位移动画只移动 Presenter 及其投影/描边，不会同步移动 DesktopAcrylicBackdrop，关闭后首帧即对齐。
            AreOpenCloseAnimationsEnabled = false,
        };
        _flyout.Opened += OnOpened;
        _flyout.Closed += OnClosed;
    }

    internal bool IsOpen => _flyout.IsOpen;

    internal static double CapsuleRadius(double actualHeight, double rasterizationScale)
    {
        if (actualHeight <= 0) return MinCapsuleHeight / 2;
        double scale = rasterizationScale > 0 ? rasterizationScale : 1.0;
        return Math.Floor(actualHeight * scale * 0.5) / scale;
    }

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

    private void OnOpened(object? sender, object e)
    {
        DetachPresenter();
        DependencyObject? current = _row;
        while (current != null && current is not FlyoutPresenter) current = VisualTreeHelper.GetParent(current);
        if (current is not FlyoutPresenter presenter) return;
        _presenter = presenter;
        _presenter.SizeChanged += OnPresenterSizeChanged;
        SyncCapsuleCornerRadius(presenter);
    }

    private void OnClosed(object? sender, object e)
    {
        DetachPresenter();
        _target = null;
    }

    private void OnPresenterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FlyoutPresenter presenter) SyncCapsuleCornerRadius(presenter);
    }

    private void DetachPresenter()
    {
        if (_presenter == null) return;
        _presenter.SizeChanged -= OnPresenterSizeChanged;
        _presenter = null;
    }

    private static void SyncCapsuleCornerRadius(FlyoutPresenter presenter)
    {
        if (presenter.ActualHeight <= 0) return;
        double radius = CapsuleRadius(presenter.ActualHeight, presenter.XamlRoot?.RasterizationScale ?? 1.0);
        if (Math.Abs(presenter.CornerRadius.TopLeft - radius) > 0.01)
        {
            presenter.CornerRadius = new CornerRadius(radius);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachPresenter();
        _flyout.Opened -= OnOpened;
        _flyout.Closed -= OnClosed;
        Close();
    }
}
