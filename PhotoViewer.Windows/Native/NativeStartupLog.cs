using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 原生壳启动期诊断：把启动/未处理异常落盘到数据根私有日志目录
/// <c>%LOCALAPPDATA%\{PhotoViewer|PhotoViewer AI}\logs\native-startup.log</c>。
/// WinUI 的原生启动失败会以 stowed exception(0xC000027B)结束进程且无控制台输出，
/// 没有这份日志就无法区分"起不来"与"起来后崩"。
/// </summary>
internal static class NativeStartupLog
{
    private static readonly object Gate = new();

    private static string? _logPath;

    /// <summary>当前日志文件路径；未开始会话或数据根未注入时为 null。</summary>
    public static string? LogPath => _logPath;

    /// <summary>写入一条带时间戳的阶段记录。</summary>
    /// <param name="message">记录内容</param>
    public static void Write(string message) => Append($"[{DateTime.Now:HH:mm:ss.fff}] {message}");

    /// <summary>清空上一轮日志并写入会话头。</summary>
    /// <param name="args">命令行参数</param>
    /// <param name="logPath">可选的隔离日志路径，仅验收入口指定。</param>
    public static void BeginSession(string[] args, string? logPath = null)
    {
        if (!AppDataRoot.IsInitialized)
        {
            _logPath = null;
            Console.Error.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] native shell start: {string.Join(' ', args)}");
            return;
        }

        string path = !string.IsNullOrWhiteSpace(logPath)
            ? Path.GetFullPath(logPath)
            : Path.Combine(AppDataRoot.LogsDirectory, "native-startup.log");
        _logPath = path;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] native shell start: {string.Join(' ', args)}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
            // 诊断不可用不能影响启动
        }
    }

    /// <summary>登记未处理异常钩子。</summary>
    public static void InstallHooks()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Append($"UNHANDLED {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
            Append($"UNOBSERVED {e.Exception}");
        AppDomain.CurrentDomain.FirstChanceException += (_, e) => LogFirstChance(e.Exception);
    }

    /// <summary>
    /// 首次异常留痕:WinUI 里从托管回调跨 COM 边界抛出的异常会变成 stowed exception(0xC000027B)
    /// 直接终止进程,<c>Application.UnhandledException</c> 根本不会触发。
    /// 这里在异常抛出的瞬间记一条(限流避免刷爆日志),让下次崩溃能定位到抛出点。
    /// </summary>
    /// <param name="ex">刚抛出的异常</param>
    private static void LogFirstChance(Exception ex)
    {
        // 取消是正常控制流,不记
        if (ex is OperationCanceledException or TaskCanceledException)
        {
            return;
        }

        // ExifTool 表的编码名探测会稳定抛一批 ArgumentException,属于噪音
        if (ex is ArgumentException && ex.Message.Contains("encoding name", StringComparison.Ordinal))
        {
            return;
        }

        var stack = ex.StackTrace;
        if (Interlocked.Increment(ref _firstChanceLogged) > MaxFirstChanceEntries)
        {
            return;
        }

        var text = $"FIRSTCHANCE {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{stack}";
        Append(text);
        Console.Error.WriteLine(text);
    }

    private static int _firstChanceLogged;
    private const int MaxFirstChanceEntries = 200;

    /// <summary>记录并吞掉异常，返回异常文本。</summary>
    /// <param name="stage">发生阶段</param>
    /// <param name="ex">异常</param>
    public static string Fail(string stage, Exception ex)
    {
        var text = $"{stage}: {ex}";
        Append(text);
        Console.Error.WriteLine(text);
        return text;
    }

    private static void Append(string message)
    {
        lock (Gate)
        {
            if (_logPath == null)
            {
                Console.Error.WriteLine(message);
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
                File.AppendAllText(_logPath, message + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 诊断不可用不能影响启动
            }
        }
    }
}
