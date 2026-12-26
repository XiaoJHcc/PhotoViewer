using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;

namespace PhotoViewer.Windows.Native;

/// <summary>正式版异常走共享双输出端。诊断构建另存 WinUI 启动里程碑与跨 COM 的首次异常。</summary>
internal static class NativeStartupLog
{
    private static readonly ILogger Logger = AppLog.For(typeof(NativeStartupLog));

    public static void BeginSession(string[] args, string logPath)
    {
        Logger.LogInformation("WinUI 启动 (arguments={Count})", args.Length);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] native shell start (arguments={args.Length}){Environment.NewLine}", Encoding.UTF8);
            _logPath = logPath;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "启动诊断文件不可用 (hr={HResult})", ex.HResult);
        }
#endif
    }

    public static void InstallHooks()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Logger.LogCritical(args.ExceptionObject as Exception, "WinUI 未处理异常 (terminating={Terminating})", args.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Logger.LogError(args.Exception, "WinUI 未观察的任务异常 (hr={HResult})", args.Exception.HResult);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        AppDomain.CurrentDomain.FirstChanceException += (_, args) => LogFirstChance(args.Exception);
#endif
    }

    /// <summary>阶段可能含文件名，按字段脱敏。调用方成员名由编译器提供，保留可定位的错误来源。</summary>
    public static void Fail(string stage, Exception ex, [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        AppLog.For("PhotoViewer.Windows." + member).LogError(ex,
            "WinUI 失败 (line={Line}, stage={Stage})", line, stage);
        Write($"{stage}: {ex}");
    }

    [Conditional("DEBUG"), Conditional("PHOTOVIEWER_ACCEPTANCE"), Conditional("PHOTOVIEWER_BENCHMARK")]
    public static void Write(string message)
    {
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        if (_logPath == null || _writing) return;
        lock (Gate)
        {
            _writing = true;
            try
            {
                File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception)
            {
                // 诊断文件不可用不影响业务流程。
            }
            finally
            {
                _writing = false;
            }
        }
#endif
    }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
    private static readonly object Gate = new();
    private static string? _logPath;
    [ThreadStatic] private static bool _writing;
    private static int _firstChanceLogged;
    private const int MaxFirstChanceEntries = 200;

    // 跨 COM 的异常可能直接终止进程，来不及触发 Application.UnhandledException。
    private static void LogFirstChance(Exception ex)
    {
        if (_writing || ex is OperationCanceledException || Volatile.Read(ref _firstChanceLogged) >= MaxFirstChanceEntries) return;
        if (ex is ArgumentException && ex.Message.Contains("encoding name", StringComparison.Ordinal)) return;
        if (Interlocked.Increment(ref _firstChanceLogged) > MaxFirstChanceEntries) return;
        Write($"FIRSTCHANCE {ex}");
    }
#endif
}
