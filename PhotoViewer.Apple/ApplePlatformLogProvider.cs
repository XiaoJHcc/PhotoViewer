using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PhotoViewer.Apple;

/// <summary>
/// Apple 平台日志输出端（ARCH-07）：经 Foundation <c>NSLog</c> 进入系统统一日志与进程标准错误
/// （launchd 对 .app 的 stderr 同样归一化到统一日志），私有滚动文件由 <see cref="PhotoViewer.Core.Diagnostics.AppLog"/> 组合。
/// <para>调用形态固定为「单个 NSString 参数」：不传任何可变参数，避免 Apple arm64 可变参数 ABI 风险；
/// 消息中的 <c>%</c> 一律转义为 <c>%%</c>，杜绝把诊断文本当格式串解析。</para>
/// </summary>
public sealed class ApplePlatformLogProvider : ILoggerProvider
{
    private const string ObjCLibrary = "/usr/lib/libobjc.dylib";
    private const string FoundationLibrary = "/System/Library/Frameworks/Foundation.framework/Foundation";

    private readonly object _gate = new();
    private bool _handlesReady;
    private bool _disabled;
    private IntPtr _stringClass;
    private IntPtr _allocSelector;
    private IntPtr _initWithUtf8Selector;
    private IntPtr _releaseSelector;

    [DllImport(ObjCLibrary)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjCLibrary)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(FoundationLibrary)]
    private static extern void NSLog(IntPtr format);

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new PlatformLogger(categoryName, this);

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private void EnsureHandles()
    {
        if (_handlesReady) return;
        _stringClass = objc_getClass("NSString");
        _allocSelector = sel_registerName("alloc");
        _initWithUtf8Selector = sel_registerName("initWithUTF8String:");
        _releaseSelector = sel_registerName("release");
        _handlesReady = _stringClass != IntPtr.Zero
            && _allocSelector != IntPtr.Zero
            && _initWithUtf8Selector != IntPtr.Zero
            && _releaseSelector != IntPtr.Zero;
        if (!_handlesReady) _disabled = true;
    }

    private void Write(string line)
    {
        lock (_gate)
        {
            if (_disabled) return;
            try
            {
                EnsureHandles();
                if (_disabled) return;

                // NSLog 的第一个参数是格式串：消息里的 % 转义成 %% 后，任何内容都按字面量输出。
                var escaped = line.Replace("%", "%%", StringComparison.Ordinal);
                var bytes = Encoding.UTF8.GetBytes(escaped + "\0");
                var buffer = Marshal.AllocHGlobal(bytes.Length);
                try
                {
                    Marshal.Copy(bytes, 0, buffer, bytes.Length);
                    var instance = objc_msgSend(_stringClass, _allocSelector);
                    if (instance == IntPtr.Zero) return;
                    instance = objc_msgSend(instance, _initWithUtf8Selector, buffer);
                    if (instance == IntPtr.Zero) return;
                    NSLog(instance);
                    objc_msgSend(instance, _releaseSelector);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception)
            {
                // 系统日志桥不可用：停用该输出端，文件日志与业务流程不受影响。
                _disabled = true;
            }
        }
    }

    private sealed class PlatformLogger : ILogger
    {
        private readonly string _category;
        private readonly ApplePlatformLogProvider _provider;

        public PlatformLogger(string category, ApplePlatformLogProvider provider)
        {
            _category = category;
            _provider = provider;
        }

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
            _provider.Write(line);
        }
    }
}
