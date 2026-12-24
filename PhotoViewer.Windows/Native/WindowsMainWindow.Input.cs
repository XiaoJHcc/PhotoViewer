using System;
using System.Collections.Generic;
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
    /// <summary>
    /// 执行命令(可复用的命令交给共享 ControlViewModel,视口相关命令由壳实现)。
    /// </summary>
    /// <param name="command">命令标识</param>
    public void Execute(string command)
    {
        switch (command)
        {
            case "Open":
                OpenFilePicker();
                return;
            case "Fit":
                // EXIF 可能异步晚到：执行适应/100% 前刷新一次对焦点。
                UpdateFocusPoint();
                _photo.ToggleFit();
                return;
            case "ZoomInPreset":
                ZoomPreset(+1);
                return;
            case "ZoomOutPreset":
                ZoomPreset(-1);
                return;
            case "ZoomInScale":
                _photo.ZoomBy(DesignTokens.ImageZoomStepIn);
                return;
            case "ZoomOutScale":
                _photo.ZoomBy(DesignTokens.ImageZoomStepOut);
                return;
            case "ToggleEnhance":
                ToggleEnhance();
                return;
        }

        // Exchange 由共享命令直接写 CurrentFile:上一张为空时会把当前照片置空,
        // 与其他三端一样按键不动作,而不是落进共享实现。
        if (command == "Exchange" && _main.LastFile == null)
        {
            return;
        }

        // Open / Previous / Next / Exchange / SetRating0-5 与视口无关,直接复用共享命令实现
        var shared = _main.ControlVM.GetCommandByName(command);
        if (shared == null)
        {
            // 命令标识来自可编辑设置;未知命令记录后忽略,不能把异常抛过 COM 边界。
            NativeStartupLog.Write($"命令分发缺少「{command}」,已忽略。");
            return;
        }

        shared.Execute(Unit.Default);
    }

    /// <summary>切换增强预览(增强态由共享 PhotoLoadSession 持有,模式跨切图持续;开关状态由菜单勾选表达)。</summary>
    private void ToggleEnhance()
    {
        _session.ToggleEnhanced();
        _enhanceMenuToggle.IsChecked = _session.IsEnhanced;
    }

    /// <summary>TOOLBAR-12：控制栏命令启用态的真实来源；无已显示图像时缩放倍率不参与判定。</summary>
    /// <returns>共享命令状态。</returns>
    private ToolbarCommandState CommandState() => ToolbarCommandState.From(
        _session.Image == null ? null : _photo.PhysicalScale,
        _main.IsAnalysisViewVisible,
        _session.IsEnhanced);

    /// <summary>
    /// 主窗快捷键入口:根元素 PreviewKeyDown 与实际键盘共用,返回是否消费按键(INPUT-01)。
    /// 未映射或未绑定的按键放行;焦点在文本编辑控件内时整体放行;命令执行前先过重复设闸。
    /// </summary>
    /// <param name="key">虚拟键</param>
    /// <param name="wasKeyDown">是否为按住产生的重复按键</param>
    /// <returns>消费返回 true,放行返回 false</returns>
    internal bool HandleShortcutKey(VirtualKey key, bool wasKeyDown)
    {
        var route = WindowsKeyDispatch.Resolve(
            WindowsInput.FromKey(key, _main.Settings.AppleMapping),
            _main.Settings,
            IsTextEditingFocus(),
            wasKeyDown);
        if (!route.Consume)
        {
            return false;
        }

        if (route.Command is { } command)
        {
            Execute(command);
        }

        return true;
    }

    /// <summary>根元素 PreviewKeyDown:在焦点控件之前处置快捷键。</summary>
    /// <param name="sender">根元素</param>
    /// <param name="e">按键参数</param>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (HandleShortcutKey(e.Key, e.KeyStatus.WasKeyDown))
        {
            e.Handled = true;
        }
    }

    /// <summary>焦点是否落在文本编辑控件内(主窗后续出现输入框时必须先放行)。</summary>
    /// <returns>文本编辑焦点返回 true</returns>
    private bool IsTextEditingFocus()
        => _root.XamlRoot is { } xamlRoot
            && WindowsKeyDispatch.IsTextEditingElement(FocusManager.GetFocusedElement(xamlRoot) as DependencyObject);

    /// <summary>
    /// 主图区滚轮(INPUT-03/04/06):精确滚动带修饰键按绑定连续缩放或累积触发，无修饰键在放大态平移、
    /// 适应态走共享单次轻扫会话翻页；离散滚轮按格查共享手势表并执行绑定命令。
    /// </summary>
    private void OnPhotoWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_photoHost);
        var properties = point.Properties;
        var delta = properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        var photoPoint = e.GetCurrentPoint(_photo).Position;
        bool precise = IsPreciseWheel(delta);
        var gesture = WindowsInput.FromWheel(delta, _main.Settings.AppleMapping);
        var command = _main.Settings.GetCommandByGesture(gesture);
        bool commandAvailable = command != null && InputCommandMap.IsCommandKnown(command);
        var mouse = gesture.Mouse;
        if (precise)
        {
            if (mouse is { Modifiers: not GestureModifiers.None })
            {
                _trackpadSwipe.Cancel();
                if (commandAvailable && command is "ZoomInScale" or "ZoomOutScale")
                {
                    double step = Math.Abs(delta) / 120.0 * 28.0;
                    bool zoomIn = command == "ZoomInScale";
                    _photo.ZoomBy(
                        ModifierWheelAccumulator.ContinuousZoomRatio(zoomIn ? step : -step),
                        photoPoint.X,
                        photoPoint.Y);
                    e.Handled = true;
                    return;
                }

                if (commandAvailable)
                {
                    int steps = _modifierWheel.ConsumeSteps(
                        command!,
                        Math.Abs(delta),
                        NowSeconds(),
                        InputCommandMap.IsRepeatable(command));
                    for (var index = 0; index < steps; index++)
                    {
                        Execute(command!);
                    }

                    e.Handled = true;
                    return;
                }

                if (mouse.Modifiers == GestureModifiers.Control)
                {
                    _photo.ZoomBy(
                        ModifierWheelAccumulator.ContinuousZoomRatio(delta / 120.0 * 28.0),
                        photoPoint.X,
                        photoPoint.Y);
                    e.Handled = true;
                    return;
                }

                return;
            }

            e.Handled = true;
            double streamStep = delta / 120.0 * 50.0;
            double dx = properties.IsHorizontalMouseWheel ? streamStep : 0;
            double dy = properties.IsHorizontalMouseWheel ? 0 : streamStep;
            if (!_photo.IsFit)
            {
                _trackpadSwipe.FeedStream(dx, dy, NowSeconds(), isFit: false);
                _photo.PanBy(dx, dy);
                return;
            }

            int direction = _trackpadSwipe.FeedStream(dx, dy, NowSeconds(), isFit: true);
            if (direction != 0)
            {
                _main.FileVM.ThumbnailList.MoveCurrent(direction);
            }

            return;
        }

        // INPUT-04：带修饰键的用户绑定优先于默认离散语义（如 Ctrl+滚轮缩放）。
        if (commandAvailable && mouse is { Modifiers: not GestureModifiers.None })
        {
            e.Handled = true;
            Execute(command!);
            return;
        }

        if (!commandAvailable)
        {
            return;
        }

        e.Handled = true;
        int notches = Math.Clamp(Math.Abs(delta) / 120, 1, 3);
        if (!InputCommandMap.IsRepeatable(command))
        {
            notches = 1;
        }

        for (var index = 0; index < notches; index++)
        {
            Execute(command!);
        }
    }

    /// <summary>单调时钟秒数(精确滚动会话与累积器共用)。</summary>
    private static double NowSeconds()
        => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>精确滚动判据:Win32 精度触控板签名,或小于一格的增量(高精度滚轮)。</summary>
    /// <param name="delta">滚轮增量。</param>
    /// <returns>精确滚动返回 true。</returns>
    private static bool IsPreciseWheel(int delta)
    {
        long extra = GetMessageExtraInfo().ToInt64();
        bool precisionTouchpad = (extra & 0xFFFFFF00L) == PrecisionTouchpadSignature;
        return precisionTouchpad || Math.Abs(delta) < 120;
    }

    /// <summary>精度触控板滚轮消息的 extra-info 签名。</summary>
    private const long PrecisionTouchpadSignature = 0xFF515700L;

    /// <summary>读取当前窗口消息的 extra-info(Win32);用于区分精度触控板。</summary>
    /// <returns>消息 extra-info。</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    /// <summary>按内置缩放档位缩放(相对当前物理缩放取上/下一档)。</summary>
    private void ZoomPreset(int direction)
    {
        var current = _photo.ZoomRatio;
        var target = ZoomPresets.Next(current, direction);
        if (target is not double preset)
        {
            return;
        }

        _photo.ZoomBy(preset / current);
    }
}
