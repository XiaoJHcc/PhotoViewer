using Logcat = Android.Util.Log;
using Microsoft.Extensions.Logging;

namespace PhotoViewer.Android.Core;

/// <summary>
/// Android Logcat 输出端（ARCH-07）：按级别写入 <c>Android.Util.Log</c>，tag 取共享日志类别。
/// </summary>
public sealed class AndroidLogProvider : ILoggerProvider
{
    /// <summary>Logcat tag 上限 23 字符（旧版本约束）。</summary>
    private const int MaxTagLength = 23;

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new LogcatLogger(Shorten(categoryName));

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private static string Shorten(string category)
    {
        if (category.Length <= MaxTagLength) return category;
        var cut = category.LastIndexOf('.');
        return cut > 0 && category.Length - cut - 1 <= MaxTagLength
            ? category[(cut + 1)..]
            : category[..MaxTagLength];
    }

    private sealed class LogcatLogger : ILogger
    {
        private readonly string _tag;

        public LogcatLogger(string tag) => _tag = tag;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.None) return;
            try
            {
                var message = formatter(state, exception);
                if (exception != null) message += Environment.NewLine + exception;
                switch (logLevel)
                {
                    case LogLevel.Trace:
                    case LogLevel.Debug:
                        Logcat.Debug(_tag, message);
                        break;
                    case LogLevel.Information:
                        Logcat.Info(_tag, message);
                        break;
                    case LogLevel.Warning:
                        Logcat.Warn(_tag, message);
                        break;
                    case LogLevel.Error:
                        Logcat.Error(_tag, message);
                        break;
                    default:
                        Logcat.Wtf(_tag, message);
                        break;
                }
            }
            catch (Exception)
            {
                // Logcat 写入失败不得影响主流程。
            }
        }
    }
}
