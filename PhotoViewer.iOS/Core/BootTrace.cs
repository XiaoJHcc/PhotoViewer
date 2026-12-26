using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;

namespace PhotoViewer.iOS;

/// <summary>数据根与平台日志就绪后、启动 UIKit 前挂载。异常由共享派发边界处理。</summary>
internal static class BootTrace
{
    private static readonly ILogger Logger = AppLog.For(typeof(BootTrace));

    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Logger.LogCritical(args.ExceptionObject as Exception, "iOS 未处理异常 (terminating={Terminating})", args.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Logger.LogError(args.Exception, "iOS 未观察的任务异常 (hr={HResult})", args.Exception.HResult);
    }

    [Conditional("DEBUG"), Conditional("PHOTOVIEWER_ACCEPTANCE"), Conditional("PHOTOVIEWER_BENCHMARK")]
    public static void Mark(string mark) => Logger.LogDebug("iOS 启动 {Milestone}", mark);
}
