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
    private void CloseCardPopups()
    {
        _ratingSources.Close();
        _shakeFlyout.Close();
    }

    private void ShowRatingSources(ImageFile file, Button anchor)
    {
        _shakeFlyout.Close();
        bool controlBarAnchor = ReferenceEquals(anchor, _controlBar.RatingZeroButton);
        _ratingSources.Show(file, anchor, controlBarAnchor, _isRowLayout);
    }

    /// <summary>卡片触屏长按的星级弹窗入口：冲突卡片列出全部来源，非冲突卡片展示单条目星排。</summary>
    private void ShowCardRatingPopup(ImageFile file, FrameworkElement anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable) return;
        _shakeFlyout.Close();
        _ratingSources.ShowForCardTouch(file, anchor, _isRowLayout);
    }

    /// <summary>FILM-05：卡片抖动图标点击入口——只弹抖动判定浮层，不切换主图。</summary>
    private void ShowShakeInfo(ImageFile file, FrameworkElement anchor)
    {
        if (_main.FolderVM.IsFolderUnavailable || file.IsShake != true) return;
        _ratingSources.Close();
        _shakeFlyout.Toggle(file, anchor, _isRowLayout);
    }

    /// <summary>
    /// 构建右键菜单(工具/设置窗口入口)。MENU-06:每项带语义前置图标,
    /// 勾选项(ToggleMenuFlyoutItem)同样带图标 —— WinUI 1.8 的 ToggleMenuFlyoutItem 与本机模板
    /// 都支持 Icon(CheckedWithIcon/UncheckedWithIcon 状态),勾选列与图标列并存,勾选不只靠图标表达。
    /// </summary>
    private MenuFlyout BuildContextMenu()
    {
        var menu = new MenuFlyout();
        var state = new PhotoMenuState(
            _main.CurrentFile != null, _main.IsThumbnailViewVisible, _main.IsAnalysisViewVisible,
            _main.IsControlViewVisible, _session.IsEnhanced);
        int group = -1;
        foreach (var entry in PhotoMenuCatalog.Build(state, includeOpenFile: true))
        {
            if (entry.Group != group)
            {
                if (group >= 0) menu.Items.Add(new MenuFlyoutSeparator());
                group = entry.Group;
            }
            switch (entry.Id)
            {
                case PhotoMenuItemId.OpenFile:
                    var openFile = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.DocumentGlyph) };
                    openFile.Click += (_, _) => OpenFilePicker();
                    menu.Items.Add(openFile);
                    break;
                case PhotoMenuItemId.OpenFolder:
                    var openFolder = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.FolderGlyph) };
                    openFolder.Click += (_, _) => OpenFilePicker(pickFolder: true);
                    menu.Items.Add(openFolder);
                    break;
                case PhotoMenuItemId.Filmstrip:
                    _thumbnailMenuToggle = ToggleItem(entry, WindowsIcons.PhotosGlyph);
                    _thumbnailMenuToggle.Click += (_, _) => _main.ToggleThumbnailView();
                    menu.Items.Add(_thumbnailMenuToggle);
                    break;
                case PhotoMenuItemId.Analysis:
                    _analysisMenuToggle = ToggleItem(entry, WindowsIcons.AnalysisGridGlyph);
                    _analysisMenuToggle.Click += (_, _) => _main.ToggleAnalysisView();
                    menu.Items.Add(_analysisMenuToggle);
                    break;
                case PhotoMenuItemId.ControlBar:
                    _controlMenuToggle = ToggleItem(entry, WindowsIcons.SliderGlyph);
                    _controlMenuToggle.Click += (_, _) => _main.ToggleControlView();
                    menu.Items.Add(_controlMenuToggle);
                    break;
                case PhotoMenuItemId.Enhance:
                    _enhanceMenuToggle = ToggleItem(entry, WindowsIcons.EnhanceGlyph);
                    _enhanceMenuToggle.Click += (_, _) => ToggleEnhance();
                    menu.Items.Add(_enhanceMenuToggle);
                    break;
                case PhotoMenuItemId.Tools:
                    var tools = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.ToolsGlyph) };
                    tools.Click += (_, _) => _main.OpenToolsWindow();
                    menu.Items.Add(tools);
                    break;
                case PhotoMenuItemId.Settings:
                    var settings = new MenuFlyoutItem { Text = entry.Text, Icon = MenuGlyph(WindowsIcons.SettingsGlyph) };
                    settings.Click += (_, _) => _main.OpenSettingWindow();
                    menu.Items.Add(settings);
                    break;
            }
        }

        menu.Opening += (_, _) =>
        {
            _ratingSources.Close();
            _shakeFlyout.Close();
            _thumbnailMenuToggle.IsChecked = _main.IsThumbnailViewVisible;
            _analysisMenuToggle.IsChecked = _main.IsAnalysisViewVisible;
            _controlMenuToggle.IsChecked = _main.IsControlViewVisible;
            _enhanceMenuToggle.IsChecked = _session.IsEnhanced;
            // MENU-07：无当前照片时雾天增强置灰，其余项照常可用。
            _enhanceMenuToggle.IsEnabled = _main.CurrentFile != null;
        };
        return menu;
    }

    /// <summary>共享目录的勾选项落成 WinUI 开关项：文案、勾选与前置图标来自同一项（MENU-06）。</summary>
    private static ToggleMenuFlyoutItem ToggleItem(PhotoMenuItem entry, string glyph) => new()
    {
        Text = entry.Text,
        IsChecked = entry.Checked,
        IsEnabled = entry.Enabled,
        Icon = MenuGlyph(glyph),
    };

    /// <summary>MENU-06:菜单项的语义前置图标(系统 Fluent 字形,尺寸随原生菜单图标列)。</summary>
    /// <param name="glyph">字形码位。</param>
    /// <returns>可直接作为 <c>MenuFlyoutItem.Icon</c> 的图标元素。</returns>
    private static FontIcon MenuGlyph(string glyph) => new()
    {
        FontFamily = WindowsIcons.RegularFont,
        Glyph = glyph,
        FontSize = DesignTokens.MenuIconFontSize,
    };

    /// <summary>拖放进入窗口:接受复制。</summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
    }

    /// <summary>拖放落下:与命令行同一条协调器入口,来源记为拖放。</summary>
    private async void OnDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(item => item.Path).Where(path => !string.IsNullOrEmpty(path)).ToList();
            if (paths.Count == 0)
            {
                return;
            }

            await OpenPathsAsync(paths, OpenRequestSource.DragDrop);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("拖放打开失败", ex);
        }
    }

    /// <summary>
    /// 首屏空态按下(OPEN-01):只在没有已打开文件源、没有在途打开、没有照片与失败时打开选择器;
    /// 鼠标只响应左键,右键交给窗口的右键菜单(与主图交互一致:
    /// <c>IsRightButtonPressed</c> 先弹菜单、<c>IsLeftButtonPressed</c> 才打开文件);触摸/笔直接打开。
    /// </summary>
    private void OnEmptyAreaPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_emptyHitArea);
        // 直接触摸不在落指瞬间打开选择器，避免打断长按呼出上下文菜单。
        if (point.PointerDeviceType == PointerDeviceType.Touch)
        {
            return;
        }

        if (!_main.FolderVM.IsStartScreen
            || !string.IsNullOrWhiteSpace(_session.Error)
            || _main.CurrentFile != null)
        {
            return;
        }

        if (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        OpenFilePicker();
    }

    /// <summary>空首屏触屏点按抬手才打开选择器；长按已呼出上下文菜单时不触发。</summary>
    private void OnEmptyAreaTapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.PointerDeviceType != PointerDeviceType.Touch)
        {
            return;
        }

        if (!_main.FolderVM.IsStartScreen
            || !string.IsNullOrWhiteSpace(_session.Error)
            || _main.CurrentFile != null)
        {
            return;
        }

        e.Handled = true;
        OpenFilePicker();
    }

    /// <summary>打开文件选择器;失败必须留痕,不能静默无响应。</summary>
    private async void OpenFilePicker(bool? pickFolder = null)
    {
        try
        {
            await _main.FolderVM.OpenFilePickerAsync(pickFolder);
        }
        catch (Exception ex)
        {
            NativeStartupLog.Fail("打开文件选择器失败", ex);
            _main.ReportOpenFailure(StatusMessages.OpenFailed(null, StatusMessages.ReasonFor(ex)));
        }
    }
}
