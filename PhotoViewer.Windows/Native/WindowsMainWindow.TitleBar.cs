using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reactive;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsMainWindow
{
    /// <summary>窗口当前是否处于激活态。</summary>
    private bool _windowActive = true;
    /// <summary>直接触控顶部热区展开的标题栏；触摸其他位置或失焦收起。</summary>
    private bool _titleBarTouchRevealed;

    /// <summary>
    /// 列布局文件栏顶部的常态静态层(SHELL-02):筛选条上方标题栏高度带显示应用图标与当前文件夹名,
    /// 标题栏出现时隐藏并由标题栏在同一坐标绘制图标与完整标题;纯展示,不参与命中。
    /// </summary>
    /// <returns>静态层容器、图标与文件夹名文本。</returns>
    private static (Grid Header, Image Icon, TextBlock Title) BuildFileHeader()
    {
        var icon = new Image
        {
            Width = WindowsTitleBar.IconSize,
            Height = WindowsTitleBar.IconSize,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(WindowsTitleBar.IconLeftInset, 0, 0, 0),
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false,
        };
        var title = new TextBlock
        {
            Text = AppTitle,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(WindowsTitleBar.TitleLeftInset, 0, WindowsTitleBar.TrailingInset, 0),
            MaxWidth = MainScreenLayout.FileBarContentWidth
                - WindowsTitleBar.TitleLeftInset - WindowsTitleBar.TrailingInset,
            IsHitTestVisible = false,
        };
        if (Application.Current.Resources.TryGetValue("CaptionTextBlockStyle", out var value) && value is Style style)
        {
            title.Style = style;
        }

        var header = new Grid
        {
            Width = MainScreenLayout.FileBarContentWidth,
            Height = DesignTokens.ShellTitlebarHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        header.Children.Add(icon);
        header.Children.Add(title);
        return (header, icon, title);
    }

    /// <summary>列布局文件栏顶部静态层显隐:只在列布局、文件栏可见且标题栏收起时显示。</summary>
    private void UpdateFileHeaderVisibility()
    {
        bool show = !_isRowLayout && _main.IsThumbnailViewVisible && !_titleBar.IsVisible;
        _fileHeader.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>静态层文案:当前文件夹名,空时取当前文件名,再空取应用名;无当前文件时取应用名。</summary>
    /// <returns>文件夹名或应用名。</returns>
    private string BuildFileHeaderTitle()
    {
        if (_main.CurrentFile == null)
        {
            return AppTitle;
        }

        var folder = _main.FolderVM.FolderName?.Trim();
        if (!string.IsNullOrEmpty(folder))
        {
            return folder;
        }

        var name = _main.CurrentFile.Name?.Trim();
        return string.IsNullOrEmpty(name) ? AppTitle : name;
    }

    /// <summary>按当前 DPI 从 icon.ico 重载标题栏与文件栏顶部静态层的应用图标;比例未变时不重复加载。</summary>
    /// <param name="scale">目标栅格化比例;null 表示取当前 XamlRoot。</param>
    private void UpdateAppIconImages(double? scale = null)
    {
        var target = scale ?? _root.XamlRoot?.RasterizationScale ?? 1.0;
        if (!double.IsNaN(_appIconScale) && Math.Abs(_appIconScale - target) < 0.01)
        {
            return;
        }

        _appIconScale = target;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, WindowIconFileName);
        var source = WindowsTitleBar.LoadAppIcon(path, target);
        _titleBar.SetIconSource(source);
        _fileHeaderIcon.Source = source;
    }

    /// <summary>
    /// 去掉系统标题栏、保留系统边框与缩放边缘(SHELL-02):内容顶到窗口上边缘,
    /// 拖动区由登记的系统 caption 承担,窗口按钮自绘。全屏态由 <see cref="ToggleFullScreenWindow"/>
    /// 切到系统的 <see cref="FullScreenPresenter"/>。
    /// </summary>
    private void ConfigureTitleBar()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            throw new InvalidOperationException("原生壳要求 OverlappedPresenter,无法配置悬停标题栏。");
        }

        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        NativeStartupLog.Write("title bar: 系统标题栏已移除,使用悬停显示的自绘标题栏");
    }

    /// <summary>最小化窗口(自绘最小化按钮;全屏态用 Win32 最小化,呈现器保持全屏)。</summary>
    private void MinimizeWindow()
    {
        if (_closed)
        {
            return;
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
            return;
        }

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, SwMinimize);
        }
    }

    /// <summary>最大化 / 还原窗口(全屏态下先退出全屏并最大化)。</summary>
    private void ToggleMaximizeWindow()
    {
        if (_closed)
        {
            return;
        }

        if (IsFullScreen)
        {
            RunWithoutWindowTransitions(() =>
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                EnsureOverlappedChrome();
                if (AppWindow.Presenter is OverlappedPresenter overlapped
                    && overlapped.State != OverlappedPresenterState.Maximized)
                {
                    overlapped.Maximize();
                }
            });
            SyncTitleBarState();
            UpdateTitleBarChrome();
            return;
        }

        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        if (presenter.State == OverlappedPresenterState.Maximized)
        {
            presenter.Restore();
        }
        else
        {
            presenter.Maximize();
        }
    }

    /// <summary>全屏 / 退出全屏(SHELL-03):切系统全屏呈现器,退出时由系统回到进入前的窗口态。</summary>
    private void ToggleFullScreenWindow()
    {
        if (_closed)
        {
            return;
        }

        if (IsFullScreen)
        {
            ExitFullScreen();
            return;
        }

        RunWithoutWindowTransitions(() => AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen));
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>退出全屏:切回普通呈现器并恢复自绘标题栏外观。</summary>
    private void ExitFullScreen()
    {
        RunWithoutWindowTransitions(() =>
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            EnsureOverlappedChrome();
        });
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>系统还原全屏窗口时同步标题栏与窗口外观。</summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange) _displayColor?.Refresh();
        if (!args.DidPresenterChange && !args.DidSizeChange && !args.DidVisibilityChange)
        {
            return;
        }

        ResetTitleBarMaterialFailure();
        EnsureOverlappedChrome();
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>
    /// 在关闭窗口过渡动画的窗口上执行窗口态切换:切呈现器前把 <c>DWMWA_TRANSITIONS_FORCEDISABLED</c>
    /// 置 1,切完恢复,进全屏与退出全屏都不播系统缩放/淡出动画(SHELL-03)。
    /// </summary>
    /// <param name="action">窗口态切换</param>
    private void RunWithoutWindowTransitions(Action action)
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == IntPtr.Zero)
        {
            action();
            return;
        }

        var disabled = 1;
        DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int));
        try
        {
            action();
        }
        finally
        {
            disabled = 0;
            DwmSetWindowAttribute(hwnd, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int));
        }
    }

    /// <summary>
    /// 防御性恢复普通窗口外观(SHELL-02):呈现器回到 <see cref="OverlappedPresenter"/> 后
    /// 必须仍是有边框、无系统标题栏的自绘标题栏形态。
    /// </summary>
    private void EnsureOverlappedChrome()
    {
        if (!_closed && AppWindow.Presenter is OverlappedPresenter presenter && (!presenter.HasBorder || presenter.HasTitleBar))
        {
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        }
    }

    /// <summary>
    /// 设窗口图标(SHELL-02):Win11 任务栏悬停缩略浮窗读窗口图标,不走 EXE 资源,
    /// 因此用随输出复制的 icon.ico 显式设置一次;缺失时只记诊断,不阻塞启动。
    /// </summary>
    private void ApplyWindowIcon()
    {
        if (_windowIconApplied)
        {
            return;
        }

        _windowIconApplied = true;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, WindowIconFileName);
        if (!System.IO.File.Exists(path))
        {
            NativeStartupLog.Write($"window icon: 缺少 {path},任务栏缩略浮窗将回落到系统默认图标");
            return;
        }

        try
        {
            AppWindow.SetIcon(path);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("设置窗口图标失败", ex);
        }
    }

    /// <summary>窗口首次布局完成后设定初始尺寸并让根元素获得键盘焦点。</summary>
    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        InitializeDisplayColor();
        if (_xamlRoot == null)
        {
            // 跨屏/缩放变化时逻辑尺寸可能不变,只能从 XamlRoot.Changed 拿到新的物理倍率。
            _xamlRoot = _root.XamlRoot;
            if (_xamlRoot != null)
            {
                _xamlRoot.Changed += OnXamlRootChanged;
            }

            _filterBar.SizeChanged += OnFilterBarSizeChanged;
            _filterBar.InteractiveBoundsChanged += UpdateTitleBarChrome;
        }

        if (!_sized)
        {
            _sized = true;
            var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
            AppWindow.Resize(new SizeInt32(
                (int)Math.Round(DesignTokens.ShellWindowDefaultWidth * scale),
                (int)Math.Round(DesignTokens.ShellWindowDefaultHeight * scale)));
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = (int)Math.Round(DesignTokens.ShellWindowMinWidth * scale);
                presenter.PreferredMinimumHeight = (int)Math.Round(DesignTokens.ShellWindowMinHeight * scale);
            }
        }

        _root.Focus(FocusState.Programmatic);
        ApplyWindowIcon();
        UpdateAppIconImages();
        SyncTitleBarState();
        UpdateTitleBarChrome();
    }

    /// <summary>主图视图尺寸变化:重算标题栏与其重叠的背板区段。</summary>
    /// <param name="sender">主图视图</param>
    /// <param name="e">尺寸变化参数</param>
    private void OnPhotoSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarChrome();

    /// <summary>跨屏栅格化比例变化时重载图标并重算物理拖动区,即使逻辑窗口尺寸不变。</summary>
    /// <param name="sender">当前 XAML 根</param>
    /// <param name="args">根布局变化参数</param>
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        ResetTitleBarMaterialFailure();
        UpdateAppIconImages();
        UpdateTitleBarChrome();
    }

    /// <summary>筛选条完成换向布局后重算筛选挖空与标题可用宽,避免使用布局前的旧尺寸。</summary>
    /// <param name="sender">筛选条</param>
    /// <param name="args">布局尺寸变化参数</param>
    private void OnFilterBarSizeChanged(object sender, SizeChangedEventArgs args) => UpdateTitleBarChrome();

    /// <summary>窗口失焦收起标题栏并撤掉分析栏绿框;重新激活后设真实窗口图标。</summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (_closed)
        {
            return;
        }

        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            HandleWindowDeactivated();
            return;
        }

        _windowActive = true;
        RefreshTitleBarVisibility();
        ApplyWindowIcon();
    }

    /// <summary>窗口当前是否处于激活态(验收用)。</summary>
    internal bool IsWindowActiveForAcceptance => _windowActive;

    internal void SimulateWindowDeactivatedForAcceptance() => HandleWindowDeactivated();

    /// <summary>验收:恢复活动态(真实路径由 <c>Activated</c> 事件驱动)。</summary>
    internal void SimulateWindowActivatedForAcceptance()
    {
        _windowActive = true;
        RefreshTitleBarVisibility();
    }

    private void HandleWindowDeactivated()
    {
        if (_closed)
        {
            return;
        }

        _windowActive = false;
        _titleBarTouchRevealed = false;
        _pointerInside = false;
        _pointerY = double.NaN;
        _nonClientHover = false;
        _moveSizeActive = false;
        RefreshTitleBarVisibility();
        _analysis.ClearPreviewHighlight();
    }

    /// <summary>指针在内容区移动:进入顶部热区显示标题栏,移出热区收起。</summary>
    /// <param name="sender">根元素</param>
    /// <param name="e">指针事件参数</param>
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        var position = e.GetCurrentPoint(_root).Position;
        ApplyTitleBarTouch(position.X, position.Y);
    }

    private void ApplyTitleBarTouch(double x, double y)
    {
        if (y >= 0 && y <= DesignTokens.ShellTitlebarHotzoneHeight)
        {
            if (_isRowLayout && _main.IsThumbnailViewVisible && !_isTitleBarPersistent)
            {
                var cutout = _filterBar.GetInteractiveBounds(_root);
                if (x >= cutout.X && x <= cutout.X + cutout.Width) return;
            }

            _titleBarTouchRevealed = true;
            RefreshTitleBarVisibility();
        }
        else if (y > DesignTokens.ShellTitlebarHeight && _titleBarTouchRevealed)
        {
            _titleBarTouchRevealed = false;
            RefreshTitleBarVisibility();
        }
    }

    /// <summary>验收：直接触控顶部热区展开标题栏、触摸其他位置收起。</summary>
    internal void SimulateTitleBarTouchForAcceptance(double x, double y) => ApplyTitleBarTouch(x, y);

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        var position = e.GetCurrentPoint(_root).Position;
        _pointerY = position.Y;
        _pointerInside = position.X >= 0 && position.Y >= 0
            && position.X <= _root.ActualWidth && position.Y <= _root.ActualHeight;
        // 内容区收到了该位置的移动 ⇒ 指针不在（高度只有一条标题栏的）caption 带里。
        if (_pointerY > DesignTokens.ShellTitlebarHeight)
        {
            _nonClientHover = false;
        }

        RefreshTitleBarVisibility();
    }

    /// <summary>
    /// 指针离开根元素:去往本窗口 caption 非客户区(位置仍在内容区内且顶层命中仍为本窗口)不算离开窗口,
    /// 真正移出窗口或滑入上方遮挡窗口才收起标题栏;位置落在热区内时保持显示。
    /// </summary>
    /// <param name="sender">根元素</param>
    /// <param name="e">指针事件参数</param>
    private void OnRootPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        var position = e.GetCurrentPoint(_root).Position;
        var inBounds = position.X >= 0 && position.Y >= 0
            && position.X <= _root.ActualWidth && position.Y <= _root.ActualHeight;
        _pointerInside = inBounds && IsCursorOverThisWindow();
        if (_pointerInside)
        {
            _pointerY = position.Y;
        }
        else
        {
            _nonClientHover = false;
        }

        RefreshTitleBarVisibility();
    }

    /// <summary>
    /// 主窗口的非客户区输入源:登记 caption 拖动区,并收非客户区的指针/拖动事件。
    /// </summary>
    private InputNonClientPointerSource? NonClientSource
    {
        get
        {
            if (_nonClientSource != null)
            {
                return _nonClientSource;
            }

            try
            {
                _nonClientSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            }
            catch (Exception ex)
            {
                NativeStartupLog.Fail("取得非客户区输入源失败", ex);
                return null;
            }

            AttachNonClientPointerSource(_nonClientSource);
            return _nonClientSource;
        }
    }

    /// <summary>
    /// 非客户区指针事件:<paramref name="source"/> 上的进入/离开/移动在 caption 区域上替代 XAML 指针事件,
    /// 拖动或缩放循环期间也维持标题栏可见。
    /// </summary>
    /// <param name="source">非客户区输入源</param>
    private void AttachNonClientPointerSource(InputNonClientPointerSource source)
    {
        source.PointerEntered += OnNonClientPointerEntered;
        source.PointerMoved += OnNonClientPointerMoved;
        source.PointerExited += OnNonClientPointerExited;
        source.EnteredMoveSize += OnEnteredMoveSize;
        source.ExitedMoveSize += OnExitedMoveSize;
    }

    /// <summary>脱离非客户区输入源的事件订阅(关窗时调用)。</summary>
    private void DetachNonClientPointerSource()
    {
        if (_nonClientSource == null)
        {
            return;
        }

        _nonClientSource.PointerEntered -= OnNonClientPointerEntered;
        _nonClientSource.PointerMoved -= OnNonClientPointerMoved;
        _nonClientSource.PointerExited -= OnNonClientPointerExited;
        _nonClientSource.EnteredMoveSize -= OnEnteredMoveSize;
        _nonClientSource.ExitedMoveSize -= OnExitedMoveSize;
        _nonClientSource = null;
    }

    /// <summary>指针进入 caption 区域:继续显示标题栏(此时 XAML 可能已经报 PointerExited)。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">非客户区指针参数</param>
    private void OnNonClientPointerEntered(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        if (args.RegionKind != NonClientRegionKind.Caption)
        {
            return;
        }

        _nonClientHover = true;
        _pointerInside = true;
        RefreshTitleBarVisibility();
    }

    /// <summary>指针在 caption 区域内移动:只在还没记成"在拖动区上"时补一次状态。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">非客户区指针参数</param>
    private void OnNonClientPointerMoved(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        if (args.RegionKind != NonClientRegionKind.Caption || _nonClientHover)
        {
            return;
        }

        _nonClientHover = true;
        _pointerInside = true;
        RefreshTitleBarVisibility();
    }

    /// <summary>指针离开 caption 区域:按真实光标位置判定仍在窗口内还是已经移出。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">非客户区指针参数</param>
    private void OnNonClientPointerExited(InputNonClientPointerSource sender, NonClientPointerEventArgs args)
    {
        if (args.RegionKind != NonClientRegionKind.Caption)
        {
            return;
        }

        _nonClientHover = false;
        SyncPointerFromCursor();
        RefreshTitleBarVisibility();
    }

    /// <summary>进入系统拖动/缩放循环:整个循环期间标题栏保持可见。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">拖动循环参数</param>
    private void OnEnteredMoveSize(InputNonClientPointerSource sender, EnteredMoveSizeEventArgs args)
    {
        _moveSizeActive = true;
        RefreshTitleBarVisibility();
    }

    /// <summary>拖动/缩放循环结束:按真实光标位置重算显隐,并按新窗口几何重登记拖动区。</summary>
    /// <param name="sender">非客户区输入源</param>
    /// <param name="args">拖动循环参数</param>
    private void OnExitedMoveSize(InputNonClientPointerSource sender, ExitedMoveSizeEventArgs args)
    {
        _moveSizeActive = false;
        SyncPointerFromCursor();
        RefreshTitleBarVisibility();
        UpdateTitleBarChrome();
    }

    /// <summary>
    /// 用系统光标位置补正指针状态:指针在非客户区时 XAML 不报移动,
    /// 结合顶层窗口命中与客户区坐标判定"仍在窗口内 / 已移出窗口或被其他窗口遮挡"。
    /// </summary>
    private void SyncPointerFromCursor()
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var point)
            || !IsPointOverThisWindow(hwnd, point)
            || !ScreenToClient(hwnd, ref point))
        {
            _pointerInside = false;
            return;
        }

        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var x = point.X / scale;
        _pointerY = point.Y / scale;
        _pointerInside = x >= 0 && _pointerY >= 0 && x <= _root.ActualWidth && _pointerY <= _root.ActualHeight;
    }

    private bool IsCursorOverThisWindow()
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        return hwnd != IntPtr.Zero && GetCursorPos(out var point) && IsPointOverThisWindow(hwnd, point);
    }

    private static bool IsPointOverThisWindow(IntPtr hwnd, NativePoint screenPoint)
    {
        var hit = WindowFromPoint(screenPoint);
        if (hit == IntPtr.Zero)
        {
            return false;
        }

        var root = GetAncestor(hit, GaRoot);
        return root == hwnd || hit == hwnd;
    }

    /// <summary>
    /// 标题栏显隐(SHELL-02):窄宽度常驻栏始终可见;其余形态由顶边热区、非客户区悬停与拖动循环驱动,
    /// 失焦不冻结该判定(失焦瞬间由 <see cref="HandleWindowDeactivated"/> 清空悬停态收起标题栏),
    /// 不播放过渡动画。显隐不变时只做一次比较(指针移动是热路径)。
    /// </summary>
    private void RefreshTitleBarVisibility()
    {
        if (_closed)
        {
            return;
        }

        var visible = (_isTitleBarPersistent && !IsFullScreen)
            || _moveSizeActive || (!IsFullScreen && _nonClientHover)
            || (_pointerInside && _pointerY <= DesignTokens.ShellTitlebarHotzoneHeight)
            || (_titleBarTouchRevealed && _windowActive);
        if (_titleBar.IsVisible == visible)
        {
            return;
        }

        _titleBar.SetVisible(visible);
        // 先收起静态层再刷新背板:取样树捕获内容时必须已经看不到它,不能把重影糊进标题栏。
        UpdateFileHeaderVisibility();
        UpdateTitleBarChrome();
    }

    /// <summary>验收:按指针位置驱动同一条显隐判定。</summary>
    /// <param name="inside">指针是否在窗口内</param>
    /// <param name="y">指针在内容坐标内的 Y</param>
    internal void SimulateTitleBarPointerForAcceptance(bool inside, double y)
    {
        _moveSizeActive = false;
        _nonClientHover = false;
        _pointerInside = inside;
        _pointerY = y;
        RefreshTitleBarVisibility();
    }

    /// <summary>验收:失焦态下按指针位置驱动显隐。</summary>
    /// <param name="inside">指针是否在窗口内</param>
    /// <param name="y">指针在内容坐标内的 Y</param>
    internal void SimulateTitleBarPointerWhileInactiveForAcceptance(bool inside, double y)
    {
        if (_windowActive)
        {
            throw new InvalidOperationException("失焦验收路径没有保持失焦态");
        }

        SimulateTitleBarPointerForAcceptance(inside, y);
    }

    /// <summary>窗口尺寸、DPI 或呈现器变化后允许重新尝试标题栏合成材质。</summary>
    private void ResetTitleBarMaterialFailure()
    {
        _titleBarMaterialFailed = false;
        _photo.ResetTitleBarSourceFailure();
    }

    /// <summary>
    /// 标题栏跨度、背景与标题可用宽(SHELL-02):常驻与否由 <see cref="LayoutShell"/> 按共享判定得出;
    /// 跨度恒为整个窗口宽——列布局也整宽盖住文件栏(筛选条已按 shell.filter.leadingInset 让开 caption),铺深色亚克力;
    /// 行布局悬停形态整宽无背景并挖空筛选控件,窄宽度常驻栏与文件栏隐藏时整宽带亚克力。
    /// 全屏悬停标题栏另设透明命中拦截段(SHELL-03):可见区域不让指针穿透,行布局文件栏可见时让出筛选控件。
    /// 主图视图铺满窗口；标题栏背景优先在内容之上单独合成。
    /// </summary>
    private void UpdateTitleBarChrome()
    {
        if (_closed)
        {
            return;
        }

        _titleBar.SetTitle(_windowTitle);
        if (_root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            return;
        }

        UpdateFileHeaderVisibility();
        var fileBarVisible = _main.IsThumbnailViewVisible;
        var persistent = _isTitleBarPersistent;
        var left = 0.0;
        var width = Math.Max(0, _root.ActualWidth - left);
        var showBackground = TitleBarLayout.HasBackdrop(_isRowLayout, fileBarVisible, persistent);
        var drawsBackdrop = _titleBar.IsVisible && showBackground && _titleBar.HasBackdropRecipe && width > 0;
        _titleBarBackdrop = drawsBackdrop
            ? new Rect(left, 0, width, Math.Min(DesignTokens.ShellTitlebarHeight, _root.ActualHeight))
            : null;
        _titleBar.SetSpan(left, showBackground,
            drawsBackdrop ? new Rect(0, 0, width, DesignTokens.ShellTitlebarHeight) : null, width);
        UpdateBackdropRegions();

        // 标题文字止于按钮组前(留出与前导间距同值的尾部间距);行布局悬停覆盖层再让出筛选条可点控件。
        var titleRightEdge = _titleBar.GetButtonsLeft(_root);
        if (TitleBarLayout.HasCutout(_isRowLayout, fileBarVisible, persistent))
        {
            titleRightEdge = _filterBar.GetInteractiveBounds(_root).X;
        }

        _titleBar.SetLeadingAvailableWidth(titleRightEdge - left);

        // 全屏悬停标题栏没有系统 caption(SHELL-03):可见区域内用透明拦截段吃掉点击、双击、右键与滚轮,
        // 不穿透到底层主图或栏位;行布局文件栏可见时让出筛选控件,窗口按钮在更上层照常可点。
        if (!IsFullScreen || !_titleBar.IsVisible || width <= 0)
        {
            _titleBar.SetHitBlockSegments(0, 0, 0, 0);
        }
        else if (TitleBarLayout.HasCutout(_isRowLayout, fileBarVisible, persistent))
        {
            var bounds = _filterBar.GetInteractiveBounds(_root);
            var cutLeft = Math.Clamp(bounds.X - left, 0, width);
            var cutRight = Math.Clamp(bounds.X + bounds.Width - left, cutLeft, width);
            _titleBar.SetHitBlockSegments(0, cutLeft, cutRight, width - cutRight);
        }
        else
        {
            _titleBar.SetHitBlockSegments(0, width, 0, 0);
        }

        UpdateCaptionRegions();
    }

    private bool TryUpdateTitleBarMaterial(out bool refreshSource)
    {
        refreshSource = false;
        if (_titleBarBackdrop is not { } band || _titleBarMaterialFailed || _photo.TitleBarSourceFailed)
        {
            if (_titleBarMaterial is { IsVisible: true }) _titleBarMaterial.Hide();
            _photo.ReleaseTitleBarSource();
            return false;
        }

        try
        {
            _titleBarMaterial ??= new WindowsTitleBarBackdrop(_titleBarCaptureContent, _titleBarPhotoSource,
                _titleBarMaterialHost, _titleBar.BackdropRecipe);
            var scale = _root.XamlRoot?.RasterizationScale ?? 1;
            var captureHeight = Math.Min(_root.ActualHeight, band.Height + 3 * DesignTokens.ShellTitlebarBackdropBlurAmount);
            var source = _photo.PrepareTitleBarSource(_titleBarMaterial.Compositor, (int)Math.Ceiling(captureHeight * scale));
            if (source is null)
            {
                if (_titleBarMaterial.IsVisible) _titleBarMaterial.Hide();
                return false;
            }

            refreshSource = _titleBarMaterial.SetSource(source, (float)band.Width, (float)captureHeight, (float)band.Height);
            return true;
        }
        catch (Exception ex)
        {
            _titleBarMaterialFailed = true;
            _titleBarMaterial?.Dispose();
            _titleBarMaterial = null;
            _photo.ReleaseTitleBarSource();
            NativeStartupLog.Fail("title bar composition", ex);
            return false;
        }
    }

    /// <summary>
    /// 拖动区(SHELL-02):普通窗口标题栏可见时按布局登记 caption 非客户区,排除窗口按钮与
    /// 行布局的筛选挖空;标题栏隐藏时与全屏态(含悬停标题栏显示时)登记零面积区域,
    /// 顶部不出现系统 caption 拖动带,全屏悬停标题栏的指针拦截由覆盖层内的透明段承担。
    /// </summary>
    private void UpdateCaptionRegions()
    {
        if (_closed)
        {
            return;
        }

        var source = NonClientSource;
        if (source == null)
        {
            return;
        }

        var rects = BuildCaptionRects(_root.XamlRoot?.RasterizationScale ?? 1.0);
        var key = CaptionKey(rects);
        if (key == _captionKey)
        {
            return;
        }

        _captionKey = key;
        source.SetRegionRects(NonClientRegionKind.Caption, rects);
    }

    /// <summary>
    /// 无拖动区时登记的零面积矩形:WinAppSDK 清空 caption 区域后会退回系统默认的整幅宽 caption 带
    /// (顶部又变成可拖动),因此标题栏隐藏时显式登记一条零面积 caption —— 命中面积为零,点击落回内容。
    /// </summary>
    private static readonly RectInt32[] NoCaptionRects = { new(0, 0, 0, 0) };

    /// <summary>按当前布局算出 caption 区域的物理像素矩形;全屏态与标题栏隐藏时为零面积矩形。</summary>
    /// <param name="scale">物理倍率</param>
    /// <returns>矩形集合;全屏态或标题栏隐藏时为零面积矩形</returns>
    private RectInt32[] BuildCaptionRects(double scale)
    {
        if (IsFullScreen || !_titleBar.IsVisible || _root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            return NoCaptionRects;
        }

        var width = (int)Math.Round(_root.ActualWidth * scale);
        var height = (int)Math.Round(Math.Min(DesignTokens.ShellTitlebarHeight, _root.ActualHeight) * scale);
        if (width <= 0 || height <= 0)
        {
            return NoCaptionRects;
        }

        var leftEdge = (int)Math.Clamp(Math.Round(_titleBar.Left * scale), 0, width);
        var buttonLeft = (int)Math.Clamp(Math.Round(_titleBar.GetButtonsLeft(_root) * scale), 0, width);
        if (buttonLeft <= leftEdge)
        {
            return NoCaptionRects;
        }

        if (_main.IsThumbnailViewVisible && _isRowLayout && !_isTitleBarPersistent)
        {
            var bounds = _filterBar.GetInteractiveBounds(_root);
            var cutLeft = (int)Math.Clamp(Math.Floor(bounds.X * scale), leftEdge, buttonLeft);
            var cutRight = (int)Math.Clamp(Math.Ceiling((bounds.X + bounds.Width) * scale), cutLeft, buttonLeft);
            var segments = new List<RectInt32>(2);
            if (cutLeft > leftEdge)
            {
                segments.Add(new RectInt32(leftEdge, 0, cutLeft - leftEdge, height));
            }

            if (buttonLeft > cutRight)
            {
                segments.Add(new RectInt32(cutRight, 0, buttonLeft - cutRight, height));
            }

            return segments.ToArray();
        }

        return new[] { new RectInt32(leftEdge, 0, buttonLeft - leftEdge, height) };
    }

    /// <summary>拖动区的比较键(指针移动热路径上避免重复登记)。</summary>
    /// <param name="rects">矩形集合</param>
    /// <returns>可比较的字符串</returns>
    private static string CaptionKey(RectInt32[] rects)
    {
        var builder = new System.Text.StringBuilder(rects.Length * 20);
        foreach (var rect in rects)
        {
            builder.Append(rect.X).Append(',').Append(rect.Y).Append(',')
                .Append(rect.Width).Append(',').Append(rect.Height).Append(';');
        }

        return builder.ToString();
    }

    /// <summary>窗口按钮字形与提示跟随窗口态(最大化/还原、全屏/退出全屏)。</summary>
    private void SyncTitleBarState()
    {
        if (_closed)
        {
            return;
        }

        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        _titleBar.SetWindowState(IsFullScreen, maximized);
    }

    /// <summary>光标位置(屏幕物理像素)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        /// <summary>屏幕 X。</summary>
        public int X;

        /// <summary>屏幕 Y。</summary>
        public int Y;
    }

    /// <summary>取系统光标位置。</summary>
    /// <param name="point">屏幕物理像素坐标</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    /// <summary>屏幕坐标 → 客户区坐标(Per-Monitor-V2 下为物理像素)。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="point">待换算的点</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

    /// <summary>取包含指定屏幕坐标的窗口句柄(用于排除被其他窗口遮挡的情况)。</summary>
    /// <param name="point">屏幕物理像素坐标</param>
    /// <returns>命中的窗口句柄</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    /// <summary>取窗口祖先(GA_ROOT = 2)。</summary>
    private const uint GaRoot = 2;

    /// <summary>取指定窗口的祖先窗口句柄。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="gaFlags">祖先类型</param>
    /// <returns>祖先窗口句柄</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    /// <summary>DWMWA_TRANSITIONS_FORCEDISABLED:切换窗口呈现器时关闭系统过渡动画。</summary>
    private const int DwmwaTransitionsForceDisabled = 3;

    /// <summary>设置窗口的 DWM 属性。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="attribute">属性编号</param>
    /// <param name="value">属性值</param>
    /// <param name="size">属性值字节数</param>
    /// <returns>HRESULT</returns>
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>SW_MINIMIZE:最小化窗口。</summary>
    private const int SwMinimize = 6;

    /// <summary>SW_RESTORE:还原最小化窗口。</summary>
    private const int SwRestore = 9;

    /// <summary>设置窗口显示状态(全屏呈现器没有 Minimize/Restore 方法)。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="command">SW_* 命令</param>
    /// <returns>此前是否可见</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    /// <summary>窗口是否处于最小化。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <returns>最小化返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    /// <summary>
    /// 窗口标题(SHELL-02):<c>文件夹名 - 文件名 - PhotoViewer</c>。标题栏文字与系统窗口标题
    /// (任务栏/窗口菜单/调度中心读它)始终是同一个字符串。
    /// 无当前文件时只显示应用名;文件夹段与文件段同名时只出现一次,
    /// 应用名始终保留为最后一段(文件夹恰好叫 PhotoViewer 时标题是
    /// <c>PhotoViewer - 文件名 - PhotoViewer</c>)。
    /// </summary>
    private void UpdateWindowTitle()
    {
        _windowTitle = BuildWindowTitle();
        if (!_closed)
        {
            Title = _windowTitle;
        }

        _titleBar.SetTitle(_windowTitle);
        _fileHeaderTitle.Text = BuildFileHeaderTitle();
    }

    /// <summary>按当前目录与当前文件拼窗口标题。</summary>
    /// <returns>标题文案。</returns>
    private string BuildWindowTitle()
    {
        var file = _main.CurrentFile;
        if (file == null)
        {
            return AppTitle;
        }

        var parts = new List<string>(3);
        var folder = _main.FolderVM.FolderName?.Trim();
        if (!string.IsNullOrEmpty(folder))
        {
            parts.Add(folder);
        }

        // 只去重文件夹段与文件段(单图/同名情况);应用名不参与去重,必须留在最后。
        var name = file.Name?.Trim();
        if (!string.IsNullOrEmpty(name)
            && !string.Equals(name, folder, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(name);
        }

        parts.Add(AppTitle);
        return string.Join(" - ", parts);
    }
}
