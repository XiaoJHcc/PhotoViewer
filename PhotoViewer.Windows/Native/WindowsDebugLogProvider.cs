using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// Windows 平台日志输出端（ARCH-07）：统一走 <see cref="Trace"/>，由默认侦听器转发到调试器输出
/// （Release 构建同样保留）；不再同时写 Debug 与 OutputDebugString，避免同一记录重复出现。
/// 私有滚动文件与统一门面由 <see cref="PhotoViewer.Core.Diagnostics.AppLog"/> 组合。
/// </summary>
internal sealed class WindowsDebugLogProvider : ILoggerProvider
{
    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new PlatformLogger(categoryName);

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private sealed class PlatformLogger : ILogger
    {
        private readonly string _category;

        public PlatformLogger(string category) => _category = category;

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
            string message;
            try
            {
                message = formatter(state, exception);
            }
            catch (Exception)
            {
                return;
            }

            var line = $"[{logLevel}] {_category}: {message}";
            if (exception != null) line += Environment.NewLine + exception;
            try
            {
                // TRACE 在 Debug/Release 默认均定义；DefaultTraceListener 在 Windows 上即 OutputDebugString。
                Trace.WriteLine(line);
            }
            catch (Exception)
            {
                // 平台日志失败不得影响主流程。
            }
        }
    }
}
