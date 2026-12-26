using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Globalization;
using Android.App;
using Android.Runtime;
using PhotoViewer.Core.Design;

namespace PhotoViewer.Android;

/// <summary>
/// Android 进程级 Application。
/// 这里不初始化任何 UI 框架；原生壳由 <see cref="AndroidBootstrapActivity"/> /
/// <see cref="AndroidNativeActivity"/> 启动。
/// </summary>
[Application]
public sealed class AndroidApp : Application
{
    /// <summary>
    /// Java 侧构造入口（Android 运行时调用）。
    /// </summary>
    /// <param name="javaReference">Java 对象引用。</param>
    /// <param name="transfer">引用所有权。</param>
    public AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
        // COPY-04：Android Minikin 默认不插入中英数光学间隙，启用 U+2009 窄空格对齐 Apple 视觉密度。
        StringCatalog.CjkAutoSpacing = CjkAutoSpacingMode.ThinSpace;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogUnhandledCrash(args.IsTerminating ? CrashStage.UnhandledTerminating : CrashStage.UnhandledNonTerminating, args.ExceptionObject);
        AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
            LogUnhandledCrash(CrashStage.AndroidUnhandled, args.Exception);
    }

    private enum CrashStage { UnhandledTerminating, UnhandledNonTerminating, AndroidUnhandled }

    /// <summary>
    /// 启动早期日志门面尚未装配时的窄兜底：只写固定阶段、异常类型与 HResult，
    /// 不输出原始异常对象、消息或路径。
    /// </summary>
    private static void LogUnhandledCrash(CrashStage stage, object? error)
    {
        if (AppLog.IsInitialized)
        {
            AppLog.For(typeof(AndroidApp)).LogCritical(error as Exception,
                "Android 未处理异常 (stage={Stage})", stage);
            return;
        }

        if (error is not Exception exception)
        {
            global::Android.Util.Log.Error("PhotoViewerCrash", stage + " type=NonException");
            return;
        }

        global::Android.Util.Log.Error("PhotoViewerCrash",
            stage + " type=" + exception.GetType().Name + " hr=0x"
            + exception.HResult.ToString("X8", CultureInfo.InvariantCulture));
    }
}
