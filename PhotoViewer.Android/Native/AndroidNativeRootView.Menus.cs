using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics.Drawables;
using Android.Graphics;
using Android.OS;
using Android.Text.Style;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.Core.View;
using PhotoViewer.Android.Backdrop;
using PhotoViewer.Android.Core;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Android.Native;

internal sealed partial class AndroidNativeRootView : FrameLayout, ICardRatingPopupHost
{
    /// <summary>「更多」按钮与主图长按共用菜单（MENU-08）。</summary>
    private void ShowPhotoMenuAt(View entry)
    {
        if (!entry.IsShown) return;
        using var anchor = AndroidGlassMenu.WindowAnchor(_popupLayer, entry);
        PresentPhotoMenu(anchor, entry);
    }

    /// <summary>在主图手势给出的触点打开菜单。</summary>
    internal void ShowPhotoMenu(float localX, float localY)
    {
        var location = new int[2];
        _photo.GetLocationOnScreen(location);
        int x = location[0] + (int)localX, y = location[1] + (int)localY;
        using var screen = new Rect(x, y, x, y);
        using var anchor = _popupLayer.ToWindow(screen);
        PresentPhotoMenu(anchor, null);
    }

    private void PresentPhotoMenu(Rect anchor, View? entry)
    {
        DismissPhotoMenu();
        CloseRatingPopup();
        _filterBar.DismissDropdown();
        _photoMenuItems.Clear();
        var state = new PhotoMenuState(
            _main.CurrentFile != null, _main.IsThumbnailViewVisible, _main.IsAnalysisViewVisible,
            _main.IsControlViewVisible, _session.IsEnhanced, _main.IsExifViewVisible,
            _main.FileVM.FilterBar.IsSimilarityPanelOpen);
        var items = PhotoMenuCatalog.Build(state, includeOpenFile: false, includeExif: _form != ScreenForm.Wide,
            includeShare: true, includeSimilarity: AndroidAppCapabilities.HasDino && _form == ScreenForm.Wide);
        var shareOptions = PhotoShareMenuCatalog.Build(_main.CurrentFile);
        var menu = new AndroidGlassMenu(_popupLayer, anchor);
        var rows = new List<AndroidGlassMenu.Row>();
        int group = -1;
        foreach (var item in items)
        {
            if (item.Group != group)
            {
                menu.AddGroup(rows);
                rows.Clear();
                group = item.Group;
            }
            string glyph = AndroidIcons.ForMenu(item.Id);
            if (item.Id == PhotoMenuItemId.Share)
            {
                bool enabled = item.Enabled && shareOptions.Count > 0;
                bool submenu = enabled && PhotoShareMenuCatalog.RequiresSubmenu(shareOptions);
                _photoMenuItems.Add((item.Text, false, enabled, glyph));
                AndroidGlassMenu.Row? shareRow = null;
                shareRow = new AndroidGlassMenu.Row(Context!, item.Text, glyph, null,
                    () =>
                    {
                        if (!enabled) return;
                        if (submenu)
                        {
                            if (shareRow != null && _photoMenu is { IsOpen: true } parent)
                                ShowShareSubmenu(shareRow, parent.Frame, shareOptions);
                            return;
                        }
                        DismissPhotoMenu();
                        SharePhotoOption(shareOptions[0]);
                    },
                    enabled: enabled,
                    trailingGlyph: submenu ? AndroidIcons.Forward : null);
                rows.Add(shareRow);
                continue;
            }
            _photoMenuItems.Add((item.Text, item.Checked, item.Enabled, glyph));
            rows.Add(new AndroidGlassMenu.Row(Context!, item.Text, glyph, item.IsCheck ? item.Checked : null,
                () =>
                {
                    DismissPhotoMenu();
                    ExecutePhotoMenuItem(item.Id);
                }, item.Enabled));
        }
        menu.AddGroup(rows);
        _photoMenu = menu.Show(_popupLayer, anchor, Strings.Menu.PanelLabel, entry, () => _photoMenu = null,
            anchoredToButton: entry != null);
    }

    /// <summary>
    /// MENU-09@android：原位叠加展开「分享」二级菜单，一级菜单保持不关闭并留在后层压暗；
    /// 顶行复现原入口「分享 ⌄」，点击顶行收起二级，点击子项关闭菜单并执行分享。
    /// </summary>
    private void ShowShareSubmenu(View anchorRow, Rect parentFrame, IReadOnlyList<PhotoShareOption> options)
    {
        var submenu = new AndroidGlassMenu(_popupLayer, parentFrame);
        var header = new List<AndroidGlassMenu.Row>
        {
            new(Context!, Strings.Menu.Share, AndroidIcons.Share, null, () => _popupLayer.DismissSubmenu(),
                enabled: true, trailingGlyph: AndroidIcons.ChevronDown, omitCheckSlot: true, boldLabel: true),
        };
        submenu.AddGroup(header);

        var fileRows = new List<AndroidGlassMenu.Row>();
        var convertRows = new List<AndroidGlassMenu.Row>();
        foreach (var option in options)
        {
            var captured = option;
            if (option.Kind == PhotoShareOptionKind.OriginalFile)
            {
                string icon = option.IsRaw ? AndroidIcons.ShareRaw : AndroidIcons.SharePhoto;
                fileRows.Add(new AndroidGlassMenu.Row(Context!, option.Title, icon, null,
                    () =>
                    {
                        DismissPhotoMenu();
                        SharePhotoOption(captured);
                    },
                    enabled: true, subtitle: option.Subtitle, omitCheckSlot: true));
            }
            else
            {
                convertRows.Add(new AndroidGlassMenu.Row(Context!, option.Title, AndroidIcons.ShareConvertJpg, null,
                    () =>
                    {
                        DismissPhotoMenu();
                        SharePhotoOption(captured);
                    },
                    enabled: true, subtitle: option.Subtitle, omitCheckSlot: true));
            }
        }
        submenu.AddGroup(fileRows);
        if (convertRows.Count > 0) submenu.AddGroup(convertRows);
        submenu.ShowAsSubmenu(_popupLayer, anchorRow, parentFrame, Strings.Menu.Share);
    }

    private void SharePhotoOption(PhotoShareOption option)
    {
        if (Context is not Activity activity) return;
        CancelPendingShare();
        var cts = new CancellationTokenSource();
        _shareCts = cts;
        _ = AndroidShareService.ShareAsync(activity, option,
            message => ShowStatus(message, DesignTokens.MotionStatusToastDuration), cts.Token);
    }

    private void CancelPendingShare()
    {
        var previous = _shareCts;
        _shareCts = null;
        if (previous == null) return;
        try { previous.Cancel(); } catch { }
        previous.Dispose();
    }

    private void ExecutePhotoMenuItem(PhotoMenuItemId id)
    {
        switch (id)
        {
            case PhotoMenuItemId.OpenFile:
            case PhotoMenuItemId.OpenFolder: _ = _main.FolderVM.OpenFilePickerAsync(); break;
            case PhotoMenuItemId.Filmstrip: _main.ToggleThumbnailView(); break;
            case PhotoMenuItemId.Similarity:
                _main.FileVM.FilterBar.IsSimilarityPanelOpen = !_main.FileVM.FilterBar.IsSimilarityPanelOpen;
                break;
            case PhotoMenuItemId.Analysis: _main.ToggleAnalysisView(); break;
            case PhotoMenuItemId.ControlBar: _main.ToggleControlView(); break;
            case PhotoMenuItemId.Exif: _main.ToggleExifView(); break;
            case PhotoMenuItemId.Enhance: _session.ToggleEnhanced(); break;
            case PhotoMenuItemId.Tools: ShowTools(); break;
            case PhotoMenuItemId.Settings: _main.OpenSettingWindow(); break;
        }
    }
    /// <summary>关闭星级弹窗或抖动浮层（返回键优先消费，RATING-04 / FILM-05）。</summary>
    /// <returns>关闭了弹窗返回 true。</returns>
    internal bool DismissRatingPopup()
    {
        bool closed = false;
        if (_ratingPopup.IsOpen)
        {
            _ratingPopup.Close();
            closed = true;
        }
        if (_shakePopup.IsOpen)
        {
            _shakePopup.Close();
            closed = true;
        }
        return closed;
    }

    /// <summary>验收用：按当前形态经真实评分入口打开星级弹窗（产品路径不调用）。</summary>
    internal void OpenRatingPopupForChecks()
    {
        if (_form == ScreenForm.Wide) OpenRatingPopupFromControlBar();
        else OpenRatingPopupFromPhone();
    }

    /// <summary>
    /// 控制栏星级控件：紧凑态起手即由控件请求打开弹窗（展开态只有冲突三角走这里），
    /// 展开方向由形态、行列与刘海侧决定，锚点取控件真实屏幕矩形。
    /// </summary>
    private void OpenRatingPopupFromControlBar()
        => OpenRatingPopup(_main.CurrentFile, RatingPopupAnchor.Control, _controlBar.RatingControl);

    /// <summary>手机形态星级控件的弹窗入口（锚点同为控件真实屏幕矩形）。</summary>
    private void OpenRatingPopupFromPhone()
        => OpenRatingPopup(_main.CurrentFile, RatingPopupAnchor.Control, _phoneRating);

    private void OpenRatingPopup(ImageFile? file, RatingPopupAnchor anchorKind, AndroidRatingControl? control)
    {
        // STATE-05：目录不可用期间评分写入已冻结，不再打开只能失败的评分入口。
        if (file == null || control == null || _folderUnavailable) return;
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft, anchorKind);
        _ratingPopup.Show(file, anchorKind, direction, control.Horizontal, control, () => _main.Settings.ShowRating && ReferenceEquals(_main.CurrentFile, file));
    }

    /// <summary>卡片冲突三角：打开同一个弹窗，照片有冲突时自动为来源条目形态。</summary>
    /// <param name="card">被点的卡片。</param>
    void ICardRatingPopupHost.OpenCardRatingPopup(AndroidThumbnailCard card) => OpenRatingPopupForCard(card);

    /// <summary>FILM-05：卡片抖动图标点击——只弹抖动判定浮层，不切换主图。</summary>
    void ICardRatingPopupHost.OpenCardShakePopup(AndroidThumbnailCard card, Rect badgeScreenRect)
    {
        if (card.BoundFile is not { IsShake: true } file || _folderUnavailable) return;
        if (_ratingPopup.IsOpen) _ratingPopup.Close();
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft,
            RatingPopupAnchor.Card);
        _shakePopup.Toggle(file, badgeScreenRect, direction, card);
    }

    /// <summary>卡片长按：起手打开弹窗并把同一次触摸交给它继续跟踪。</summary>
    /// <param name="card">发起长按的卡片。</param>
    /// <param name="e">卡片收到的触摸事件。</param>
    /// <param name="phase">手势阶段。</param>
    void ICardRatingPopupHost.TrackCardRatingPopup(AndroidThumbnailCard card, MotionEvent e, CardRatingPopupPhase phase)
    {
        switch (phase)
        {
            case CardRatingPopupPhase.Began:
                OpenRatingPopupForCard(card);
                _ratingPopup.BeginExternal(card, e);
                break;
            case CardRatingPopupPhase.Moved:
                _ratingPopup.MoveExternal(card, e);
                break;
            case CardRatingPopupPhase.Ended:
                _ratingPopup.EndExternal(card, e);
                break;
            case CardRatingPopupPhase.Cancelled:
                _ratingPopup.CancelExternal(card, e);
                break;
        }
    }

    private void OpenRatingPopupForCard(AndroidThumbnailCard card)
    {
        if (card.BoundFile is not { } file || _folderUnavailable) return;
        var direction = RatingControlGeometry.PopupDirection(_form, _main.IsRowLayout, _notchOnLeft,
            RatingPopupAnchor.Card);
        _ratingPopup.Show(file, RatingPopupAnchor.Card, direction, true, card, () => _main.Settings.ShowRating && ReferenceEquals(card.BoundFile, file));
    }

    /// <summary>收起星级弹窗与抖动浮层（切图、栏位隐藏、菜单/下拉/设置工具打开、列表替换等入口统一调用）。</summary>
    private void CloseRatingPopup()
    {
        if (_ratingPopup.IsOpen) _ratingPopup.Close();
        if (_shakePopup.IsOpen) _shakePopup.Close();
    }

    /// <summary>返回键按层级收起：先收起二级叠加菜单，再关闭一级菜单。</summary>
    internal bool DismissPhotoMenuBackStep()
    {
        if (_popupLayer.IsSubmenuOpen) return _popupLayer.DismissSubmenu();
        return DismissPhotoMenu();
    }

    /// <summary>关闭主图长按菜单（返回键优先消费）。</summary>
    /// <returns>关闭了菜单返回 true；淡出中的旧面板不算打开。</returns>
    internal bool DismissPhotoMenu()
    {
        var session = _photoMenu;
        if (session == null) return false;
        _photoMenu = null;
        return _popupLayer.Dismiss(session);
    }

    /// <summary>打开/前置原生工具页（RATING-04：先收起星级弹窗）。</summary>
    internal void ShowTools()
    {
        CloseRatingPopup();
        _main.OpenToolsWindow();
    }

    /// <summary>控制栏 EXIF 整组入口：同一工具页内明确进入 EXIF 详情（TOOLBAR-06）。</summary>
    internal void ShowExifTools()
    {
        CloseRatingPopup();
        _main.OpenExifToolsWindow();
    }
}
