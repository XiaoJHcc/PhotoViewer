using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace PhotoViewer.Core.Diagnostics;

/// <summary>
/// B0 日志门面：共享层统一经本类按类别取 <see cref="ILogger"/>，输出端由 B4 启动期注入。
/// <para>静态字段可在类型加载时调用 <see cref="For{T}"/>，通道随后在 <see cref="Initialize"/> 时绑定真实工厂，
/// 因此先于启动装配创建的日志器不会退化成空实现。</para>
/// <para>未注入输出端时（工具、单元场景）通道写入 <see cref="NullLogger"/>：诊断不阻塞业务流程，
/// 装配完整性由 <c>AppBootstrap</c> 的必需端口校验负责。</para>
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Channel> Channels = new(StringComparer.Ordinal);
    private static ILoggerFactory? _factory;
    private static bool _frozen;
    private static bool _closed;

    /// <summary>是否已注入日志工厂。</summary>
    public static bool IsInitialized
    {
        get { lock (Gate) return _factory != null; }
    }

    /// <summary>日志输出端是否已随装配自检冻结。</summary>
    public static bool IsFrozen
    {
        get { lock (Gate) return _frozen; }
    }

    /// <summary>当前工厂；未注入时为 null。</summary>
    public static ILoggerFactory? Factory
    {
        get { lock (Gate) return _factory; }
    }

    /// <summary>取类型类别日志器；类别名为类型全名。</summary>
    /// <typeparam name="T">类别类型。</typeparam>
    /// <returns>跟随工厂绑定的日志器。</returns>
    public static ILogger<T> For<T>() => new TypedChannel<T>(ChannelFor(typeof(T).FullName ?? typeof(T).Name));

    /// <summary>取类型类别日志器。</summary>
    /// <param name="category">类别类型。</param>
    /// <returns>跟随工厂绑定的日志器。</returns>
    public static ILogger For(Type category)
    {
        ArgumentNullException.ThrowIfNull(category);
        return ChannelFor(category.FullName ?? category.Name);
    }

    /// <summary>取显式类别日志器。</summary>
    /// <param name="category">类别名。</param>
    /// <returns>跟随工厂绑定的日志器。</returns>
    public static ILogger For(string category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        return ChannelFor(category);
    }

    /// <summary>
    /// 注入日志工厂：已创建的通道立即改绑，之后新建的通道直接绑定。
    /// 装配自检冻结后拒绝换工厂，关闭后拒绝重开；被拒绝的新工厂在这里释放，不泄漏输出端。
    /// </summary>
    /// <param name="factory">日志工厂。</param>
    public static void Initialize(ILoggerFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ILoggerFactory? previous = null;
        lock (Gate)
        {
            if (_closed)
            {
                factory.Dispose();
                throw new InvalidOperationException("日志门面已关闭：日志输出端不可重新打开。");
            }

            if (_frozen)
            {
                factory.Dispose();
                throw new InvalidOperationException(
                    "日志输出端已在启动装配自检后冻结，禁止在常规运行中替换（ARCH-02）。");
            }

            if (ReferenceEquals(_factory, factory)) return;
            previous = _factory;
            _factory = factory;
            foreach (var channel in Channels.Values) channel.Bind(factory.CreateLogger(channel.Category));
        }

        previous?.Dispose();
    }

    /// <summary>
    /// 默认最低输出级别：正式 Release 为 <see cref="LogLevel.Information"/>，
    /// Debug、端内验收与压测构型显式开放 <see cref="LogLevel.Debug"/> 明细。
    /// </summary>
    public static LogLevel DefaultMinimumLevel =>
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        LogLevel.Debug;
#else
        LogLevel.Information;
#endif

    /// <summary>
    /// 默认是否在共享派发边界脱敏用户细节（ARCH-07）：正式 Release 为 <c>true</c>，
    /// Debug、端内验收与压测构型为 <c>false</c>（保留完整路径、文件名与原始异常明细）。
    /// </summary>
    public static bool DefaultRedactUserDetails =>
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        false;
#else
        true;
#endif

    /// <summary>
    /// 装配平台诊断：私有滚动日志文件 + 平台原生日志桥，并立即绑定门面（APP-05 日志输出端）。
    /// </summary>
    /// <param name="logsDirectory">数据根 <c>logs/</c> 目录。</param>
    /// <param name="platformSink">平台原生日志输出端。</param>
    /// <param name="minimumLevel">最低输出级别；省略时取 <see cref="DefaultMinimumLevel"/> 或诊断模式的 <see cref="LogLevel.Debug"/>。</param>
    /// <param name="diagnosticMode">
    /// 诊断模式开关：为 true 时启用 <see cref="LogLevel.Debug"/> 且关闭脱敏；为 false 时强制启用脱敏；
    /// 省略时按构建构型取 <see cref="DefaultRedactUserDetails"/>。
    /// </param>
    /// <returns>已建立的工厂；宿主退出时释放。</returns>
    public static AppLogFactory InitializePlatform(
        string logsDirectory,
        ILoggerProvider platformSink,
        LogLevel? minimumLevel = null,
        bool? diagnosticMode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        ArgumentNullException.ThrowIfNull(platformSink);

        bool redactUserDetails = diagnosticMode.HasValue ? !diagnosticMode.Value : DefaultRedactUserDetails;
        LogLevel effectiveLevel = minimumLevel ?? (diagnosticMode == true ? LogLevel.Debug : DefaultMinimumLevel);
        var factory = new AppLogFactory(effectiveLevel, redactUserDetails);
        factory.AddProvider(new AppLogFileProvider(logsDirectory));
        factory.AddProvider(platformSink);
        Initialize(factory);
        return factory;
    }

    /// <summary>装配自检通过后冻结输出端；只由 <c>AppBootstrap</c> 在自检结束时调用。</summary>
    internal static void Freeze()
    {
        lock (Gate) _frozen = true;
    }

    /// <summary>退出第 7 步关闭日志门面：解绑通道、释放工厂，之后不可重开。</summary>
    public static void Shutdown()
    {
        ILoggerFactory? previous;
        lock (Gate)
        {
            if (_closed) return;
            _closed = true;
            previous = _factory;
            _factory = null;
            foreach (var channel in Channels.Values) channel.Bind(NullLogger.Instance);
        }

        previous?.Dispose();
    }

    private static Channel ChannelFor(string category)
    {
        lock (Gate)
        {
            if (Channels.TryGetValue(category, out var channel)) return channel;
            channel = new Channel(category);
            channel.Bind(_factory?.CreateLogger(category) ?? NullLogger.Instance);
            Channels[category] = channel;
            return channel;
        }
    }

    /// <summary>按类别跟随工厂的稳定通道；绑定变化时后续写入即刻生效。</summary>
    private sealed class Channel : ILogger
    {
        private volatile ILogger _inner = NullLogger.Instance;

        public Channel(string category) => Category = category;

        public string Category { get; }

        public void Bind(ILogger logger) => _inner = logger;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            try { return _inner.BeginScope(state); }
            catch (Exception) { return null; }
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && _inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try
            {
                _inner.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (Exception)
            {
                // 输出端异常不得中断业务流程。
            }
        }
    }

    /// <summary>泛型类别包装：共享同一类别通道，供 <see cref="For{T}"/> 返回强类型日志器。</summary>
    private sealed class TypedChannel<T> : ILogger<T>
    {
        private readonly ILogger _inner;

        public TypedChannel(ILogger inner) => _inner = inner;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
