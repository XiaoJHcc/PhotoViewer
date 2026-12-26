using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace PhotoViewer.Core.Diagnostics;

/// <summary>
/// 共享层日志工厂：把 <see cref="ILoggerProvider"/> 组合成按类别过滤的 <see cref="ILoggerFactory"/>。
/// 只依赖 <c>Microsoft.Extensions.Logging.Abstractions</c> 的契约，输出端由 B4 注入。
/// </summary>
public sealed class AppLogFactory : ILoggerFactory
{
    private readonly List<ILoggerProvider> _providers = new();
    private readonly LogLevel _minimumLevel;
    private readonly bool _redactUserDetails;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>创建工厂。</summary>
    /// <param name="minimumLevel">低于该级别的记录不进入任何输出端。</param>
    /// <param name="redactUserDetails">
    /// 是否在共享派发边界脱敏用户细节（ARCH-07）；省略时取 <see cref="AppLog.DefaultRedactUserDetails"/>。
    /// </param>
    public AppLogFactory(LogLevel minimumLevel = LogLevel.Information, bool? redactUserDetails = null)
    {
        _minimumLevel = minimumLevel;
        _redactUserDetails = redactUserDetails ?? AppLog.DefaultRedactUserDetails;
    }

    /// <summary>最低输出级别。</summary>
    public LogLevel MinimumLevel => _minimumLevel;

    /// <summary>是否启用共享派发边界脱敏（文件与平台输出端统一生效）。</summary>
    public bool RedactUserDetails => _redactUserDetails;

    /// <summary>追加输出端；工厂释放时一并释放。</summary>
    /// <param name="provider">日志输出端。</param>
    public void AddProvider(ILoggerProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _providers.Add(provider);
        }
    }

    /// <summary>当前已登记的输出端数量。</summary>
    public int ProviderCount
    {
        get { lock (_gate) return _providers.Count; }
    }

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(categoryName);
        ILoggerProvider[] providers;
        lock (_gate) providers = _providers.ToArray();
        return new CompositeLogger(categoryName, providers, _minimumLevel, _redactUserDetails);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        ILoggerProvider[] providers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            providers = _providers.ToArray();
            _providers.Clear();
        }

        foreach (var provider in providers) provider.Dispose();
    }

    /// <summary>按级别广播到全部输出端；单个输出端失败不影响其它输出端与主流程。</summary>
    private sealed class CompositeLogger : ILogger
    {
        private readonly string _category;
        private readonly ILoggerProvider[] _providers;
        private readonly LogLevel _minimumLevel;
        private readonly bool _redactUserDetails;
        private readonly ILogger[] _loggers;

        public CompositeLogger(
            string category,
            ILoggerProvider[] providers,
            LogLevel minimumLevel,
            bool redactUserDetails)
        {
            _category = category;
            _providers = providers;
            _minimumLevel = minimumLevel;
            _redactUserDetails = redactUserDetails;
            _loggers = new ILogger[providers.Length];
            for (var i = 0; i < providers.Length; i++) _loggers[i] = providers[i].CreateLogger(category);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (_redactUserDetails) return null;
            var scopes = new List<IDisposable>(_loggers.Length);
            foreach (var logger in _loggers)
            {
                try
                {
                    var scope = logger.BeginScope(state);
                    if (scope != null) scopes.Add(scope);
                }
                catch (Exception)
                {
                    // 输出端异常不得中断业务流程。
                }
            }

            return new CompositeScope(scopes);
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _minimumLevel && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            // 原始作用域、事件名称与异常对象也可能携带用户数据。双输出端只接收同一份安全参数。
            (string Template, object?[] Arguments)? sanitized = null;
            if (_redactUserDetails)
            {
                eventId = new EventId(eventId.Id);
                try
                {
                    sanitized = AppLogRedactor.Sanitize(state, exception);
                }
                catch (Exception)
                {
                    sanitized = ("<redacted>", []);
                }
            }

            foreach (var logger in _loggers)
            {
                try
                {
                    if (sanitized is { } safe)
                        logger.Log(logLevel, eventId, safe.Template, safe.Arguments);
                    else
                        logger.Log(logLevel, eventId, state, exception, formatter);
                }
                catch (Exception)
                {
                    // 输出端异常不得中断业务流程。
                }
            }
        }

        private sealed class CompositeScope : IDisposable
        {
            private readonly List<IDisposable> _scopes;
            private bool _disposed;

            public CompositeScope(List<IDisposable> scopes) => _scopes = scopes;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var scope in _scopes)
                {
                    try { scope.Dispose(); }
                    catch (Exception) { /* 输出端异常不得中断业务流程 */ }
                }
            }
        }
    }
}
