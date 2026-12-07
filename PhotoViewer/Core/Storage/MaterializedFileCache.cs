using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PhotoViewer.Core.Storage;

/// <summary>把远端只读文件落到本地可解码的缓存文件；返回的租约在释放前保证文件不被回收。</summary>
public interface IFileMaterializer
{
    Task<MaterializedFile> MaterializeAsync(IFileRef file, CancellationToken cancellationToken = default);
}

/// <summary>
/// 落地缓存租约：<see cref="LocalPath"/> 指向完整文件，<see cref="OpenRead"/> 只提供只读流。
/// 使用期间必须持有本对象，释放后缓存才可能按 LRU 回收对应文件。
/// </summary>
public sealed class MaterializedFile : IDisposable
{
    private readonly MaterializedFileCache _cache;
    private readonly MaterializedEntry _entry;
    private int _disposed;

    internal MaterializedFile(MaterializedFileCache cache, MaterializedEntry entry)
    {
        _cache = cache;
        _entry = entry;
        LocalPath = entry.Path;
    }

    public string LocalPath { get; }

    public long Size => _entry.Size;

    public Stream OpenRead() => MaterializedFileCache.OpenLocalRead(LocalPath);

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult(OpenRead());
        }
        catch (Exception exception)
        {
            throw StorageException.From(exception, $"打开缓存文件 {Path.GetFileName(LocalPath)}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _cache.Release(_entry);
    }
}

/// <summary>
/// 本地落地缓存：按 <c>StorageId + Revision</c> 形成稳定内容键，整文件下载到临时文件后原子改名，
/// 同键在途请求合并为一次下载；可寻址源流从保留的断点继续，按容量做 LRU 回收。
/// <para>只有原子改名完成的文件才进入索引，因此取消或失败不会留下可命中的半成品；
/// 完整文件在缓存实例释放后仍可供下一实例按内容键恢复。</para>
/// </summary>
public sealed class MaterializedFileCache : IFileMaterializer, IDisposable
{
    private const int CopyBufferSize = 81920;

    private readonly string _directory;
    private readonly long _capacityBytes;
    private readonly object _gate = new();
    private readonly Dictionary<string, MaterializedEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MaterializedEntry> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Download> _downloads = new(StringComparer.Ordinal);

    private long _totalSize;
    private bool _disposed;

    public MaterializedFileCache(string cacheDirectory, long capacityBytes = 1L * 1024 * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        _directory = Path.GetFullPath(cacheDirectory);
        _capacityBytes = capacityBytes;
        Directory.CreateDirectory(_directory);
        RestoreDirectoryEntries();
        TrimLocked();
    }

    public async Task<MaterializedFile> MaterializeAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        cancellationToken.ThrowIfCancellationRequested();

        var properties = file.TryGetEnumeratedBasicProperties()
            ?? await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, $"{file.Name} 已不存在");

        var key = CreateKey(file.StorageId, properties.Size, properties.Revision);
        while (true)
        {
            Download? download;
            var start = false;
            lock (_gate)
            {
                ThrowIfDisposed();
                if (TryGetOrRestoreCompleted(key, file.Name, properties.Size, out var hit))
                {
                    hit.LastAccessTicks = DateTime.UtcNow.Ticks;
                    hit.Leases++;
                    return new MaterializedFile(this, hit);
                }

                if (_downloads.TryGetValue(key, out download!) && download.Completion.Task.IsCompleted)
                {
                    _downloads.Remove(key);
                    download = null;
                }

                if (download is null)
                {
                    download = new Download();
                    _downloads.Add(key, download);
                    start = true;
                }

                download.Waiters++;
            }

            if (start)
                _ = RunDownloadAsync(key, file, properties.Size, download);

            var canceledByOtherWaiter = false;
            MaterializedEntry? claimed = null;
            try
            {
                await download.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && download.Cancellation.IsCancellationRequested)
            {
                canceledByOtherWaiter = true;
            }
            finally
            {
                lock (_gate)
                {
                    download.Waiters--;
                    if (download.Waiters <= 0 && download.PublishedEntry is null && !download.Completion.Task.IsCompleted)
                        download.Cancellation.Cancel();
                    if (download.PublishedEntry is { } pending)
                    {
                        if (pending.PendingLeases > 0) pending.PendingLeases--;
                        if (!cancellationToken.IsCancellationRequested && !canceledByOtherWaiter && !_disposed)
                        {
                            pending.LastAccessTicks = DateTime.UtcNow.Ticks;
                            pending.Leases++;
                            claimed = pending;
                        }
                        else if (!_disposed)
                        {
                            TrimLocked();
                        }
                    }
                }
            }

            if (claimed != null) return new MaterializedFile(this, claimed);
            lock (_gate) ThrowIfDisposed();
        }
    }

    public void Dispose()
    {
        List<Download> downloads;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            downloads = [.. _downloads.Values];
            _entries.Clear();
            _byKey.Clear();
            _totalSize = 0;
        }

        foreach (var download in downloads)
            download.Cancellation.Cancel();
    }

    internal void Release(MaterializedEntry entry)
    {
        lock (_gate)
        {
            entry.Leases--;
            if (!_disposed) TrimLocked();
        }
    }

    internal static Stream OpenLocalRead(string path) => new FileStream(path, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.Read | FileShare.Delete,
        BufferSize = 65536,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
    });

    private void RestoreDirectoryEntries()
    {
        foreach (var path in Directory.EnumerateFiles(_directory))
        {
            if (path.EndsWith(".partial", StringComparison.Ordinal) ||
                path.EndsWith(".tmp", StringComparison.Ordinal)) continue;
            var info = new FileInfo(path);
            _entries[path] = new MaterializedEntry(path, info.Length, string.Empty)
            {
                LastAccessTicks = info.LastWriteTimeUtc.Ticks,
            };
            _totalSize += info.Length;
        }
    }

    private bool TryGetOrRestoreCompleted(
        string key,
        string name,
        ulong? expectedSize,
        out MaterializedEntry entry)
    {
        if (_byKey.TryGetValue(key, out entry!) && IsComplete(entry.Path, expectedSize)) return true;
        if (entry is not null) RemoveEntry(entry);

        var path = Path.Combine(_directory, FileNameFor(name, key));
        if (!IsComplete(path, expectedSize)) return false;
        var info = new FileInfo(path);
        if (!_entries.TryGetValue(path, out entry!))
        {
            entry = new MaterializedEntry(path, info.Length, key);
            _entries.Add(path, entry);
            _totalSize += info.Length;
        }

        entry.Key = key;
        entry.LastAccessTicks = DateTime.UtcNow.Ticks;
        _byKey[key] = entry;
        return true;
    }

    private static bool IsComplete(string path, ulong? expectedSize)
    {
        if (!File.Exists(path)) return false;
        return expectedSize is not { } size || new FileInfo(path).Length == (long)size;
    }

    private void RemoveEntry(MaterializedEntry entry)
    {
        _entries.Remove(entry.Path);
        if (entry.Key.Length > 0) _byKey.Remove(entry.Key);
        _totalSize -= entry.Size;
    }

    private async Task RunDownloadAsync(string key, IFileRef file, ulong? expectedSize, Download download)
    {
        string? tempPath = null;
        var completed = false;
        try
        {
            var finalPath = Path.Combine(_directory, FileNameFor(file.Name, key));
            tempPath = finalPath + ".partial";
            long size;
            await using (var source = await file.OpenReadAsync(download.Cancellation.Token).ConfigureAwait(false))
            {
                var partialLength = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;
                if (expectedSize is { } expected && partialLength > (long)expected) partialLength = 0;
                var resume = partialLength > 0 && source.CanSeek;
                if (resume) source.Position = partialLength;

                await using (var destination = new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = resume ? FileMode.Append : FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = CopyBufferSize,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                }))
                {
                    await source.CopyToAsync(destination, CopyBufferSize, download.Cancellation.Token).ConfigureAwait(false);
                    await destination.FlushAsync(download.Cancellation.Token).ConfigureAwait(false);
                    size = destination.Length;
                }
            }

            if (expectedSize is { } expectedLength && size != (long)expectedLength)
                throw new IOException($"落地长度 {size} 与源属性 {expectedLength} 不一致");

            download.Cancellation.Token.ThrowIfCancellationRequested();
            if (File.Exists(finalPath) && new FileInfo(finalPath).Length != size)
            {
                try { File.Delete(finalPath); } catch (IOException) { }
            }

            if (File.Exists(finalPath))
            {
                TryDelete(tempPath);
            }
            else
            {
                try
                {
                    File.Move(tempPath, finalPath);
                }
                catch (IOException) when (File.Exists(finalPath) && new FileInfo(finalPath).Length == size)
                {
                    TryDelete(tempPath);
                }
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(finalPath, out var existing)) RemoveEntry(existing);
                var entry = new MaterializedEntry(finalPath, size, key)
                {
                    LastAccessTicks = DateTime.UtcNow.Ticks,
                    PendingLeases = download.Waiters,
                };
                _byKey[key] = entry;
                _entries[finalPath] = entry;
                _totalSize += size;
                download.PublishedEntry = entry;
                if (entry.PendingLeases == 0) TrimLocked();
            }

            completed = true;
            download.Completion.TrySetResult(finalPath);
        }
        catch (OperationCanceledException exception) when (download.Cancellation.IsCancellationRequested)
        {
            download.Completion.TrySetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            download.Completion.TrySetException(exception);
        }
        finally
        {
            if (completed) TryDelete(tempPath);
            lock (_gate)
            {
                if (_downloads.TryGetValue(key, out var current) && ReferenceEquals(current, download))
                    _downloads.Remove(key);
            }
        }
    }

    private void TrimLocked()
    {
        while (_totalSize > _capacityBytes)
        {
            MaterializedEntry? victim = null;
            foreach (var entry in _entries.Values)
            {
                if (entry.Leases > 0 || entry.PendingLeases > 0) continue;
                if (victim is null || entry.LastAccessTicks < victim.LastAccessTicks)
                    victim = entry;
            }

            if (victim is null) return;
            RemoveEntry(victim);
            TryDelete(victim.Path);
        }
    }

    private static string CreateKey(StorageItemId id, ulong? size, StorageRevision? revision)
    {
        var builder = new StringBuilder(id.Value);
        AppendField(builder, size?.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, revision?.Size?.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, revision?.LastModified?.UtcTicks.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, revision?.Version);
        return builder.ToString();
    }

    private static void AppendField(StringBuilder builder, string? value)
        => builder.Append('\u001f').Append(value ?? "-");

    private static string FileNameFor(string name, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var extension = Path.GetExtension(name);
        if (extension.Length is > 2 and <= 16)
        {
            var valid = true;
            foreach (var character in extension.AsSpan(1))
            {
                if (!char.IsAsciiLetterOrDigit(character))
                {
                    valid = false;
                    break;
                }
            }

            if (valid) return hash + extension;
        }

        return hash;
    }

    private static void TryDelete(string? path)
    {
        if (path is null) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 回收失败留给下次启动或容量压力再处理，不影响已完成的读取。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class Download
    {
        public Download()
        {
            // 所有等待方都可能已取消：确保无人观察的下载失败不会成为未观察异常。
            _ = Completion.Task.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public TaskCompletionSource<string> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Cancellation { get; } = new();

        public int Waiters;

        public MaterializedEntry? PublishedEntry;
    }
}

internal sealed class MaterializedEntry
{
    public MaterializedEntry(string path, long size, string key)
    {
        Path = path;
        Size = size;
        Key = key;
    }

    public string Path { get; }

    public long Size { get; }

    public string Key { get; set; }

    public long LastAccessTicks { get; set; }

    public int Leases { get; set; }

    public int PendingLeases { get; set; }
}
