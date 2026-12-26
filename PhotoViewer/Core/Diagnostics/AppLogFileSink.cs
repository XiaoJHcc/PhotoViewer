using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PhotoViewer.Core.Diagnostics;

/// <summary>
/// 私有日志文件输出端（ARCH-07）：写入数据根 <c>logs/</c>，单文件有上限并滚动保留固定份数。
/// 写入失败只静默降级，不向调用方抛异常，也不阻断业务流程。
/// </summary>
public sealed class AppLogFileProvider : ILoggerProvider
{
    private readonly RollingLogFile _file;

    /// <summary>创建输出端。</summary>
    /// <param name="directory">日志目录（数据根 <c>logs/</c>）。</param>
    /// <param name="fileName">当前日志文件名。</param>
    /// <param name="maxFileBytes">单文件字节上限（2–5 MB 区间内的产品口径）。</param>
    /// <param name="retainedFiles">滚动保留的总份数（含当前文件）。</param>
    public AppLogFileProvider(
        string directory,
        string fileName = "app.log",
        long maxFileBytes = RollingLogFile.DefaultMaxFileBytes,
        int retainedFiles = RollingLogFile.DefaultRetainedFiles)
    {
        _file = new RollingLogFile(directory, fileName, maxFileBytes, retainedFiles);
    }

    /// <summary>当前滚动写入器。</summary>
    public RollingLogFile File => _file;

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _file);

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();

    private sealed class FileLogger : ILogger
    {
        private readonly string _category;
        private readonly RollingLogFile _file;

        public FileLogger(string category, RollingLogFile file)
        {
            _category = category;
            _file = file;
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

            var builder = new StringBuilder(message.Length + 64);
            builder.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append(" [").Append(LevelText(logLevel)).Append("] ")
                .Append(_category).Append(": ").Append(message);
            if (exception != null) builder.AppendLine().Append(exception);
            // ARCH-07：热路径信息级写入走缓冲，Warning 及以上立即刷盘保证故障证据不丢。
            _file.Write(builder.ToString(), logLevel >= LogLevel.Warning);
        }

        private static string LevelText(LogLevel level) => level switch
        {
            LogLevel.Trace => "Trace",
            LogLevel.Debug => "Debug",
            LogLevel.Information => "Info",
            LogLevel.Warning => "Warn",
            LogLevel.Error => "Error",
            LogLevel.Critical => "Critical",
            _ => level.ToString(),
        };
    }
}

/// <summary>
/// 单文件上限 + 固定份数滚动的追加写入器。文件为 <c>name</c>、<c>name.1</c> … <c>name.(N-1)</c>，
/// 新记录写满当前文件后整轮右移并删除最旧一份，目录内总字节受 <see cref="MaxFileBytes"/>×<see cref="RetainedFiles"/> 约束。
/// </summary>
public sealed class RollingLogFile : IDisposable
{
    /// <summary>单文件默认上限 4 MB。</summary>
    public const long DefaultMaxFileBytes = 4L << 20;

    /// <summary>默认保留 3 份（当前 + 2 份历史）。</summary>
    public const int DefaultRetainedFiles = 3;

    private const int MaxLineChars = 4096;

    /// <summary>写流用户态缓冲大小：信息级热路径按块落盘，避免逐行同步刷盘。</summary>
    private const int StreamBufferBytes = 16 * 1024;

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _fileName;
    private FileStream? _stream;
    private readonly bool _dropOversizedRecords;
    private long _currentBytes;
    private bool _disabled;
    private bool _disposed;

    /// <summary>创建写入器。</summary>
    /// <param name="directory">日志目录。</param>
    /// <param name="fileName">当前日志文件名。</param>
    /// <param name="maxFileBytes">单文件字节上限。</param>
    /// <param name="retainedFiles">滚动保留份数（含当前文件）。</param>
    /// <param name="dropOversizedRecords">
    /// 单条记录超过上限时的策略：false = 按字节截断（应用日志）；true = 整条丢弃（JSONL 等结构化事件流，
    /// 绝不输出半条或被省略号破坏的记录）。
    /// </param>
    public RollingLogFile(
        string directory,
        string fileName = "app.log",
        long maxFileBytes = DefaultMaxFileBytes,
        int retainedFiles = DefaultRetainedFiles,
        bool dropOversizedRecords = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (maxFileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        if (retainedFiles < 1) throw new ArgumentOutOfRangeException(nameof(retainedFiles));

        _directory = directory;
        _fileName = fileName;
        MaxFileBytes = maxFileBytes;
        RetainedFiles = retainedFiles;
        _dropOversizedRecords = dropOversizedRecords;
    }

    /// <summary>单文件字节上限。</summary>
    public long MaxFileBytes { get; }

    /// <summary>滚动保留份数（含当前文件）。</summary>
    public int RetainedFiles { get; }

    /// <summary>单条超限记录的策略：true = 整条丢弃（结构化事件流），false = 截断。</summary>
    public bool DropOversizedRecords => _dropOversizedRecords;

    /// <summary>写入器是否已关闭；关闭后不再重开文件。</summary>
    public bool IsDisposed
    {
        get { lock (_gate) return _disposed; }
    }

    /// <summary>当前文件字节数；未打开时为磁盘上的实际大小。</summary>
    public long CurrentFileBytes
    {
        get { lock (_gate) return _stream != null ? _currentBytes : ProbeCurrentSize(); }
    }

    /// <summary>当前日志文件路径。</summary>
    public string CurrentPath => Path.Combine(_directory, _fileName);

    /// <summary>目录内日志文件路径（当前 + 历史，最旧在后）。</summary>
    /// <returns>已存在的日志文件路径。</returns>
    public IReadOnlyList<string> GetRetainedPaths()
    {
        var paths = new List<string>(RetainedFiles);
        if (File.Exists(CurrentPath)) paths.Add(CurrentPath);
        for (var index = 1; index < RetainedFiles; index++)
        {
            var path = ArchivePath(index);
            if (File.Exists(path)) paths.Add(path);
        }

        return paths;
    }

    /// <summary>
    /// 追加一条记录并立即落盘；超限先滚动，单条记录本身超过上限时截断。任何 IO 失败都只关闭写入器，不抛异常。
    /// 结构化事件流等单参调用保持逐条落盘（崩溃取证不丢已接受事件）。
    /// </summary>
    /// <param name="line">记录文本。</param>
    public void Write(string line) => Write(line, flushImmediately: true);

    /// <summary>
    /// 追加一条记录；超限先滚动，单条记录本身超过上限时截断。任何 IO 失败都只关闭写入器，不抛异常。
    /// </summary>
    /// <param name="line">记录文本。</param>
    /// <param name="flushImmediately">
    /// 为 true 时立即把用户态缓冲刷到磁盘（Warning 及以上、轮转、显式刷盘与释放始终会落盘）；
    /// 为 false 时留在写流缓冲内，由缓冲写满、轮转、<see cref="Flush"/> 或 <see cref="Dispose"/> 刷出。
    /// </param>
    public void Write(string line, bool flushImmediately)
    {
        if (string.IsNullOrEmpty(line)) return;
        // 应用日志行按字符截断；结构化事件流不做省略号截断，否则会写出非法 JSON。
        if (!_dropOversizedRecords && line.Length > MaxLineChars) line = line[..MaxLineChars] + "…";

        lock (_gate)
        {
            if (_disposed || _disabled) return;
            var payload = PreparePayload(line);
            if (payload.Length == 0) return;

            try
            {
                if (_currentBytes + payload.Length > MaxFileBytes) Rotate();
                // 滚动失败可能已把输出端标记为停用：此时不再尝试重新打开文件写入。
                if (_disabled) return;
                var stream = _stream ??= OpenCurrent();
                stream.Write(payload, 0, payload.Length);
                if (flushImmediately) stream.Flush();
                _currentBytes += payload.Length;
            }
            catch (Exception)
            {
                // 诊断写入失败不得影响主流程：关闭流，后续记录直接丢弃。
                CloseStream();
                _disabled = true;
            }
        }
    }

    /// <summary>刷新并关闭当前文件；之后仍可继续写入（重新打开）。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { _stream?.Flush(); }
            catch (Exception) { CloseStream(); _disabled = true; }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseStream();
        }
    }

    private byte[] PreparePayload(string line)
    {
        var payload = Encoding.UTF8.GetBytes(line + Environment.NewLine);
        if (payload.Length <= MaxFileBytes) return payload;
        // 结构化事件流：整条丢弃，保证每行仍是完整 JSON。
        if (_dropOversizedRecords) return Array.Empty<byte>();
        // 单条记录超过单文件上限：按字节上限截断，保证文件不会因一条记录越界。
        var budget = MaxFileBytes - Environment.NewLine.Length;
        if (budget <= 0) return Array.Empty<byte>();
        return Encoding.UTF8.GetBytes(TruncateUtf8(line, (int)budget) + Environment.NewLine);
    }

    private static string TruncateUtf8(string text, int maxBytes)
    {
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, mid)) <= maxBytes) low = mid;
            else high = mid - 1;
        }

        return text[..low];
    }

    private FileStream OpenCurrent()
    {
        Directory.CreateDirectory(_directory);
        // 允许并发只读与删除：日志查看器/验收工具可在写入端存活期间读取当前文件。
        var stream = new FileStream(CurrentPath, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, StreamBufferBytes);
        _currentBytes = stream.Length;
        return stream;
    }

    private long ProbeCurrentSize()
    {
        try
        {
            var info = new FileInfo(CurrentPath);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private void Rotate()
    {
        CloseStream();
        try
        {
            if (RetainedFiles <= 1)
            {
                // 只保留当前文件：直接截断，否则下一次追加会继续越过单文件上限。
                using var truncate = new FileStream(CurrentPath, FileMode.Create, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                _currentBytes = 0;
                return;
            }

            // 删最旧一份，其余整体右移，当前文件成为 .1。
            var oldest = ArchivePath(RetainedFiles - 1);
            if (File.Exists(oldest)) File.Delete(oldest);
            for (var index = RetainedFiles - 2; index >= 1; index--)
            {
                var source = ArchivePath(index);
                if (File.Exists(source)) File.Move(source, ArchivePath(index + 1), overwrite: true);
            }

            if (File.Exists(CurrentPath)) File.Move(CurrentPath, ArchivePath(1), overwrite: true);
        }
        catch (Exception)
        {
            // 滚动失败时截断当前文件，保证单文件上限仍然成立。
            TryTruncateCurrent();
        }

        _currentBytes = 0;
    }

    private void TryTruncateCurrent()
    {
        try
        {
            using var stream = new FileStream(CurrentPath, FileMode.Create, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception)
        {
            _disabled = true;
        }
    }

    private string ArchivePath(int index) => Path.Combine(_directory, _fileName + "." + index);

    private void CloseStream()
    {
        try { _stream?.Dispose(); }
        catch (Exception) { /* 关闭失败不改变业务流程 */ }
        _stream = null;
    }
}
