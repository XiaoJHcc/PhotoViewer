using System;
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
            global::Android.Util.Log.Error("PhotoViewerCrash", $"Unhandled terminating={args.IsTerminating}: {args.ExceptionObject}");
        AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
            global::Android.Util.Log.Error("PhotoViewerCrash", $"Android unhandled: {args.Exception}");
    }
}
