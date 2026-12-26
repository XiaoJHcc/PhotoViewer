using System;
using Android.App;
using Android.Widget;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.ViewModels.Tools;

namespace PhotoViewer.Android.Core;

/// <summary>
/// 原生窗口门面：设置走原生 BottomSheet、工具走原生工具页；展示失败时给可见反馈并记录日志，
/// 避免共享 VM 的命令静默失败。
/// </summary>
public sealed class AndroidNativeWindowPresenter : INativeWindowPresenter
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidNativeWindowPresenter));

    private readonly Activity _activity;
    private readonly Native.AndroidNativeSettingsPresenter _settings;
    private readonly Native.AndroidToolsPresenter _tools;
    private readonly ToolsViewModel _toolsModel;

    /// <summary>绑定当前原生 Activity、设置/工具展示器与工作区工具壳。</summary>
    /// <param name="activity">宿主 Activity。</param>
    /// <param name="settings">原生设置半屏展示器。</param>
    /// <param name="tools">原生工具页展示器。</param>
    /// <param name="toolsModel">当前工作区的工具壳 ViewModel。</param>
    public AndroidNativeWindowPresenter(
        Activity activity,
        Native.AndroidNativeSettingsPresenter settings,
        Native.AndroidToolsPresenter tools,
        ToolsViewModel toolsModel)
    {
        _activity = activity;
        _settings = settings;
        _tools = tools;
        _toolsModel = toolsModel;
    }

    /// <summary>展示设置窗口。</summary>
    /// <param name="settings">共享设置 ViewModel。</param>
    public void ShowSettingsWindow(SettingsViewModel settings)
    {
        if (_settings.TryPresent(settings)) return;
        Logger.LogWarning("[Native] 原生设置页未能展示 (activity={Activity})", _activity.GetType().Name);
        Toast.MakeText(_activity, "无法打开设置", ToastLength.Short)?.Show();
    }

    /// <summary>展示工具页。</summary>
    public void ShowOrActivateToolsWindow() => _tools.ShowOrActivate(_toolsModel);

    /// <summary>展示工具页并进入 EXIF 详情（控制栏 EXIF 整组入口）。</summary>
    public void ShowExifToolsWindow() => _tools.ShowOrActivateExif(_toolsModel);
}
