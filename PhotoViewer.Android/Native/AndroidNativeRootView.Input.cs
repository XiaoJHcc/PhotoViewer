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
    private void OnPresentationFrameRendered()
    {
        if (_disposed || !_photoMaterial.IsRealMaterial) return;

        // 在遍历前一次性标脏；照片层仍先于所有栏底取样。录制完成时再失效会要求窗口补一帧。
        _photoLayer.Invalidate();
        InvalidateVisible(_fileBar);
        InvalidateVisible(_controlBackground);
        InvalidateVisible(_phoneTopBar);
        InvalidateVisible(_phoneBottomBar);
        InvalidateVisible(_phoneLeadingBar);
        InvalidateVisible(_phoneTrailingBar);
        InvalidateVisible(_phoneExif);
        InvalidateVisible(_controlBar.ExifBlock);
    }

    private static void InvalidateVisible(View view)
    {
        if (view.IsShown) view.Invalidate();
    }

    private void OnSceneInvalidated()
    {
        if (_disposed) return;
        _glassLayer.Invalidate();
        // FILM-07：场景层内容（胶片栏滚动、卡片状态）变化时同步刷新窗口内边缘渐糊。
        InvalidateVisible(_filmstripTopEdgeBlur);
        InvalidateVisible(_filmstripBottomEdgeBlur);
    }

    /// <summary>胶片栏滚动后重绘可见的边缘渐糊，保证卡片滚过时模糊实时更新（FILM-07）。</summary>
    private void OnFilmstripScrolled()
    {
        if (_disposed) return;
        InvalidateVisible(_filmstripTopEdgeBlur);
        InvalidateVisible(_filmstripBottomEdgeBlur);
    }

    private void OnScreenInvalidated()
    {
        if (!_disposed) _popupLayer.InvalidateSurface();
    }

    private void OnPhotoViewportChanged()
    {
        long statsStart = AndroidFrameStats.Mark();
        try
        {
            if (_photo.Width < 1 || _photo.Height < 1) return;
            // 代理目标 = 主图适应区（扣除栏位内边距）的物理像素框；视图还没适应区时忽略，避免把目标钳成 1 像素。
            double fitWidth = _photo.Viewport.FitWidth, fitHeight = _photo.Viewport.FitHeight;
            if (fitWidth < 1 || fitHeight < 1) return;
            double density = _photo.Density;
            _session.UpdateViewport(fitWidth * density, fitHeight * density,
                _photo.NeedsFull || _main.IsAnalysisViewVisible);
            if (_main.Settings.ShowZoomIndicator) UpdateNavigationIndicator();
            UpdateDetailHighlight();
            // TOOLBAR-12：缩放/平移只按当前物理倍率改已有图标色，不重建按钮、不触发布局。
            ApplyCommandStates();
        }
        finally
        {
            AndroidFrameStats.Span(FrameStatsKind.Viewport, statsStart, AndroidFrameStats.Mark());
        }
    }

    /// <summary>主图单击：先清细节预览；只有首屏空态适应区内的点按才打开选择器（OPEN-01 / INPUT-10）。</summary>
    /// <param name="x">触点在本视图内的像素横坐标。</param>
    /// <param name="y">触点在本视图内的像素纵坐标。</param>
    private void OnPhotoTapped(float x, float y)
    {
        if (_analysisPane.DetailActive)
        {
            _analysisPane.ClearDetail();
            return;
        }
        if (_session.Image != null || _session.IsLoadingVisible || !string.IsNullOrWhiteSpace(_session.Error)) return;
        if (!_main.FolderVM.IsStartScreen || !IsInsideFitArea(x, y)) return;
        _ = _main.FolderVM.OpenFilePickerAsync();
    }

    /// <summary>触点是否落在实际主图适应区内（栏位与贴边控件都已在适应区外）。</summary>
    /// <param name="x">触点像素横坐标。</param>
    /// <param name="y">触点像素纵坐标。</param>
    private bool IsInsideFitArea(float x, float y)
    {
        var pane = FitArea;
        double density = AndroidUiTheme.Density(Context!);
        double pointX = x / density, pointY = y / density;
        return pointX >= pane.X && pointX <= pane.MaxX && pointY >= pane.Y && pointY <= pane.MaxY;
    }

    private void OnPhotoLongPressed(float x, float y) => ShowPhotoMenu(x, y);

    /// <summary>解析滚轮/触控板精确滚动在修饰键状态下的共享命令名（未绑定返回 null）。</summary>
    /// <param name="up">是否向上滚动。</param>
    /// <param name="metaState">原生修饰键状态。</param>
    /// <returns>共享命令标识或 null。</returns>
    private string? OnResolveWheelCommand(bool up, int metaState)
    {
        var gesture = AppGesture.FromMouse(new MouseGestureEx(up ? MouseAction.WheelUp : MouseAction.WheelDown,
            AndroidInputMapping.ModifiersOf(metaState)));
        return InputCommandMap.CommandForGesture(gesture, _main.Settings);
    }

    private bool OnWheelCommand(bool up, int metaState)
    {
        string? command = OnResolveWheelCommand(up, metaState);
        if (command == null || !InputCommandMap.IsCommandKnown(command)) return false;
        Execute(command);
        return true;
    }
    /// <summary>TOOLBAR-12：控制栏命令启用态的真实来源；无已显示图像时缩放倍率不参与判定。</summary>
    /// <returns>共享命令状态。</returns>
    private ToolbarCommandState CommandState() => ToolbarCommandState.From(
        _session.Image == null ? null : _photo.PhysicalScale,
        _main.IsAnalysisViewVisible,
        _session.IsEnhanced);

    /// <summary>TOOLBAR-12：宽形态命令与手机竖屏/横屏命令段共用同一启用态，只更新现有按钮的呈现。</summary>
    private void ApplyCommandStates()
    {
        var state = CommandState();
        _controlBar.ApplyCommandState(state);
        _phoneCommands.ApplyCommandState(state);
    }

    /// <summary>
    /// SETTINGS-08 / TOOLBAR-04：手机可选命令组按实际勾选顺序跳过上下张后取前三；
    /// 字形、读屏名称、可用性与启用态沿用控制栏同一命令语义，点按直接执行原命令。
    /// </summary>
    /// <param name="state">当前共享命令状态。</param>
    /// <returns>按生效顺序排列的胶囊段。</returns>
    private List<GlassComboSegment> BuildPhoneCommandSegments(ToolbarCommandState state)
    {
        var enabled = _main.ControlVM.EnabledControls.ToList();
        var commands = PhoneControlCommands.Resolve(
            enabled.Select(item => item.Command), _main.Settings.ShowNavigationButtons);
        var segments = new List<GlassComboSegment>(commands.Length);
        foreach (var command in commands)
        {
            var hotkey = enabled.Find(item => item.Command == command);
            if (hotkey != null) segments.Add(AndroidControlBar.CommandSegment(_main, hotkey, state));
        }
        return segments;
    }

    /// <summary>执行共享命令：主图相关走原生视口，其余走共享命令 VM。</summary>
    /// <param name="command">共享命令标识。</param>
    internal void Execute(string command)
    {
        switch (command)
        {
            case "Open": _ = _main.FolderVM.OpenFilePickerAsync(); break;
            case "Previous": Move(-1); break;
            case "Next": Move(1); break;
            case "Exchange": if (_main.LastFile != null) _main.CurrentFile = _main.LastFile; break;
            // IMAGE-02：Fit 命令在 EXIF 异步到达后也使用最新对焦点（无对焦点回退视口中心）。
            case "Fit": UpdateFocusPoint(); _photo.ToggleFit(); break;
            case "ZoomInScale": _photo.ZoomBy(DesignTokens.ImageZoomStepIn); break;
            case "ZoomOutScale": _photo.ZoomBy(DesignTokens.ImageZoomStepOut); break;
            case "ZoomInPreset": ZoomPreset(1); break;
            case "ZoomOutPreset": ZoomPreset(-1); break;
            case "ToggleAnalysisView": _main.ToggleAnalysisView(); break;
            case "ToggleEnhance": _session.ToggleEnhanced(); break;
            default:
                if (command.StartsWith("SetRating", StringComparison.Ordinal)
                    && int.TryParse(command[9..], out int rating) && _main.CurrentFile != null)
                    _ = RateAsync(_main.CurrentFile, rating);
                break;
        }
    }

    /// <summary>在已筛选列表中翻页，列表端点不环绕（FILTER-05：当前照片被筛掉时按重算前索引定位）。</summary>
    private void Move(int offset) => _main.FileVM.ThumbnailList.MoveCurrent(offset);

    /// <summary>按内置固定档位选择邻近倍率（IMAGE-04：端点或未命中时不动作）。</summary>
    private void ZoomPreset(int direction)
    {
        double? target = ZoomPresets.Next(_photo.PhysicalScale, direction);
        if (target is double value) _photo.ZoomToPhysical(value);
    }

    /// <summary>评分写回经共享 XMP/同步逻辑；失败保留原星级并给出可见错误。</summary>
    /// <param name="file">目标照片。</param>
    /// <param name="rating">星级。</param>
    internal async System.Threading.Tasks.Task RateAsync(ImageFile file, int rating)
    {
        await _main.SetRatingAsync(file, rating);
        _controlBar.MarkDirty();
        UpdateRatingControls();
        RequestLayout();
    }

    /// <summary>当前照片的星级与冲突态；STATE-05 不可用期间评分输入禁用（写入由共享层拦截）。</summary>
    private void UpdateRatingControls()
        => _phoneRating.SetState(_main.CurrentFile?.Rating ?? 0,
            _main.CurrentFile?.HasRatingConflict == true, _main.CurrentFile != null && !_folderUnavailable);

    private void OnRateRequested(ImageFile file, int rating) => _ = RateAsync(file, rating);
    /// <summary>把当前照片的 EXIF 对焦点换算成显示朝向归一化坐标交给共享视口；无数据时清空。</summary>
    private void UpdateFocusPoint()
    {
        var focus = _main.CurrentFile?.ExifData?.SonyFocusPosition;
        if (focus is { ImageWidth: > 0, ImageHeight: > 0 } position)
            _photo.SetFocus(position.FocusX / (double)position.ImageWidth, position.FocusY / (double)position.ImageHeight);
        else
            _photo.SetFocus(null, null);
    }
    /// <summary>OPEN-05：显式打开时主图回到适应态。</summary>
    private void OnFitToViewRequested() => _photo.FitToView();
}
