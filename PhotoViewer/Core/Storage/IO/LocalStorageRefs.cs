using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Storage.IO;

public sealed class LocalFileRef : IFileRef
{
    private readonly string _localPath;
    private readonly StorageItemId _storageId;
    private readonly StorageProfile _profile;
    private readonly StorageItemBasicProperties? _enumeratedProperties;

    public LocalFileRef(string localPath)
        : this(localPath, LocalStorageIdentity.FromLocalPath(localPath), LocalStorageProfile.Detect(System.IO.Path.GetFullPath(localPath)), null)
    {
    }

    internal LocalFileRef(
        string localPath,
        StorageItemId storageId,
        StorageProfile profile,
        StorageItemBasicProperties? enumeratedProperties)
    {
        _localPath = System.IO.Path.GetFullPath(localPath);
        _storageId = storageId;
        _profile = profile;
        _enumeratedProperties = enumeratedProperties;
    }

    /// <summary>平台在安全作用域内已解析身份时使用，画像按路径探测一次。</summary>
    internal LocalFileRef(string localPath, StorageItemId storageId)
        : this(localPath, storageId, LocalStorageProfile.Detect(System.IO.Path.GetFullPath(localPath)), null)
    {
    }

    public string Name => System.IO.Path.GetFileName(_localPath);

    public Uri Path => new(_localPath);

    public StorageItemId StorageId => _storageId;

    public StorageCapabilities Capabilities => StorageCapabilities.Local;

    public StorageProfile Profile => _profile;

    public string? TryGetLocalPath() => _localPath;

    public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => _enumeratedProperties;

    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // Windows 上只给 ReadWrite 会挡住其它进程删除/改名（含本应用的原子替换）：
            // 查看器读文件期间不应锁住文件，刷新语义本身就是"外部改动由下一次刷新接管"。
            return Task.FromResult<Stream>(new FileStream(_localPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan));
        }
        catch (Exception exception)
        {
            throw StorageException.From(exception, $"读取 {Name}");
        }
    }

    public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = ResolveTargetFileInfo();
        if (info is null)
            return Task.FromResult(new StorageItemBasicProperties(null, null, null, false));
        var modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        return Task.FromResult(new StorageItemBasicProperties(
            (ulong)info.Length, modified, new StorageRevision(info.Length, modified)));
    }

    public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = System.IO.Path.GetDirectoryName(_localPath);
        return Task.FromResult<IFolderRef?>(parent == null
            ? null
            : new LocalFolderRef(parent, LocalStorageIdentity.FromLocalPath(parent), _profile));
    }

    public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
        StorageAccessMode mode,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult<IStorageRandomAccessSession>(new LocalRandomAccessSession(_localPath, mode));
        }
        catch (Exception exception)
        {
            throw StorageException.From(exception, $"打开 {Name}");
        }
    }

    public async Task AtomicWriteAsync(
        Func<Stream, CancellationToken, Task> writeAsync,
        StorageRevision? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeAsync);
        var directory = System.IO.Path.GetDirectoryName(_localPath)
            ?? throw new StorageException(StorageError.ObjectGone, $"{Name} 所在目录不存在或不可写");
        var suffix = Guid.NewGuid().ToString("N");
        var tempPath = System.IO.Path.Combine(directory, $".{Name}.{suffix}.tmp");
        var backupPath = System.IO.Path.Combine(directory, $".{Name}.{suffix}.bak");
        var replaced = false;
        try
        {
            var originalAttributes = File.Exists(_localPath) ? File.GetAttributes(_localPath) : (FileAttributes?)null;
            if (originalAttributes?.HasFlag(FileAttributes.ReadOnly) == true)
                throw new StorageException(StorageError.AccessDenied, $"{Name} 为只读文件");
            var originalUnixMode = !OperatingSystem.IsWindows() && File.Exists(_localPath)
                ? File.GetUnixFileMode(_localPath)
                : (UnixFileMode?)null;
            if (originalUnixMode is { } mode &&
                (mode & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0)
                throw new StorageException(StorageError.AccessDenied, $"{Name} 为只读文件");

            AssertRevision(expectedRevision);
            await using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 65536,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            }))
            {
                await writeAsync(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            AssertRevision(expectedRevision);
            if (!OperatingSystem.IsWindows() && originalUnixMode is { } unixMode)
                File.SetUnixFileMode(tempPath, unixMode);
            if (originalAttributes is { } attributes) File.SetAttributes(tempPath, attributes);
            if (File.Exists(_localPath))
            {
                File.Replace(tempPath, _localPath, backupPath, true);
                replaced = true;
                // 替换已经生效：备份清理属于收尾，删不掉（目录在替换后被收紧权限等）不能把成功写回报成失败。
                try { File.Delete(backupPath); } catch { }
            }
            else
            {
                File.Move(tempPath, _localPath);
                replaced = true;
            }
        }
        catch (Exception exception)
        {
            if (!replaced && !File.Exists(_localPath) && File.Exists(backupPath))
            {
                try { File.Move(backupPath, _localPath); } catch { }
            }
            if (exception is OperationCanceledException) throw;
            throw StorageException.From(exception, $"写入 {Name}");
        }
        finally
        {
            if (!replaced && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            File.Delete(_localPath);
            return Task.CompletedTask;
        }
        catch (Exception exception)
        {
            throw StorageException.From(exception, $"删除 {Name}");
        }
    }

    internal string LocalPath => _localPath;

    private void AssertRevision(StorageRevision? expected)
    {
        if (expected is not { } revision) return;
        var info = ResolveTargetFileInfo();
        if (info is null) throw new StorageException(StorageError.ObjectGone, $"{Name} 已不存在");
        var actual = new StorageRevision(info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        if (!revision.Matches(actual, _profile.RevisionTimeTolerance))
            throw StorageException.ChangedExternally(Name);
    }

    /// <summary>解析普通文件或符号链接的最终目标元数据，避免 Unix 上 FileInfo.Length 误取链接路径长度。</summary>
    private FileInfo? ResolveTargetFileInfo()
    {
        var info = new FileInfo(_localPath);
        if (!info.Exists) return null;
        if (info.LinkTarget is null) return info;
        return info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target && target.Exists
            ? target
            : null;
    }
}

public sealed class LocalFolderRef : IFolderRef
{
    private readonly string _localPath;
    private readonly string _childIdentityDirectory;
    private readonly StorageItemId _storageId;
    private readonly StorageProfile _profile;

    public LocalFolderRef(string localPath)
        : this(localPath, LocalStorageIdentity.FromLocalPath(localPath), LocalStorageProfile.Detect(System.IO.Path.GetFullPath(localPath)))
    {
    }

    /// <summary>平台在安全作用域内已解析身份时使用，子项身份由该身份前缀拼接。</summary>
    internal LocalFolderRef(string localPath, StorageItemId storageId)
        : this(
            localPath,
            storageId,
            LocalStorageProfile.Detect(System.IO.Path.GetFullPath(localPath)),
            ResolveChildIdentityDirectory(localPath, storageId))
    {
    }

    internal LocalFolderRef(string localPath, StorageItemId storageId, StorageProfile profile)
        : this(
            localPath,
            storageId,
            profile,
            ResolveChildIdentityDirectory(localPath, storageId))
    {
    }

    internal LocalFolderRef(
        string localPath,
        StorageItemId storageId,
        StorageProfile profile,
        string childIdentityDirectory)
    {
        _localPath = System.IO.Path.GetFullPath(localPath);
        _childIdentityDirectory = childIdentityDirectory;
        _storageId = storageId;
        _profile = profile;
    }

    public string Name => new DirectoryInfo(_localPath).Name;

    public Uri Path => new(_localPath.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar);

    public StorageItemId StorageId => _storageId;

    public StorageCapabilities Capabilities => StorageCapabilities.Local;

    public StorageProfile Profile => _profile;

    public string? TryGetLocalPath() => _localPath;

    public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };
        var entries = new FileSystemEnumerable<EnumeratedEntry>(
            _localPath,
            static (ref FileSystemEntry entry) => new EnumeratedEntry(
                entry.FileName.ToString(),
                entry.IsDirectory,
                entry.Attributes,
                entry.Length,
                entry.LastWriteTimeUtc),
            options);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = System.IO.Path.Combine(_localPath, entry.Name);
            var storageId = LocalStorageIdentity.FromLocalChildPath(_childIdentityDirectory, entry.Name);
            if (entry.IsDirectory || IsDirectoryLink(entry, fullPath))
            {
                // 普通目录直接拼父规范前缀；符号链接目录沿用旧规则，子项身份按链接目标解析。
                var childIdentityDirectory = (entry.Attributes & FileAttributes.ReparsePoint) != 0
                    ? LocalStorageIdentity.ResolveDirectoryForIdentity(fullPath)
                    : System.IO.Path.Combine(_childIdentityDirectory, entry.Name);
                yield return new LocalFolderRef(fullPath, storageId, _profile, childIdentityDirectory);
                continue;
            }

            // 符号链接在 Unix 枚举下返回链接自身的长度与修改时间，不作属性快照，回退 GetBasicPropertiesAsync 跟随目标。
            StorageItemBasicProperties? snapshot = (entry.Attributes & FileAttributes.ReparsePoint) != 0
                ? null
                : new StorageItemBasicProperties((ulong)entry.Length, entry.LastWriteTimeUtc);
            yield return new LocalFileRef(fullPath, storageId, _profile, snapshot);
        }
    }

    public Task CheckAccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var entries = Directory.EnumerateFileSystemEntries(_localPath).GetEnumerator();
        entries.MoveNext();
        return Task.CompletedTask;
    }

    public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetChildPath(name);
        try
        {
            try
            {
                var attributes = File.GetAttributes(path);
                return Task.FromResult<IFileRef?>((attributes & FileAttributes.Directory) == 0
                    ? new LocalFileRef(path, LocalStorageIdentity.FromLocalPath(path), _profile, null) : null);
            }
            catch (FileNotFoundException)
            {
                // Some filesystems return the same error for a missing child and a missing parent.
                if ((File.GetAttributes(_localPath) & FileAttributes.Directory) == 0)
                    throw new DirectoryNotFoundException(_localPath);
                return Task.FromResult<IFileRef?>(null);
            }
        }
        catch (Exception exception) when (StorageException.IsAvailabilityFailure(exception))
        {
            throw StorageException.From(exception, $"在 {Name} 中查找 {name}");
        }
    }

    public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetChildPath(name);
        try
        {
            using (new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read)) { }
            return Task.FromResult<IFileRef>(new LocalFileRef(path, LocalStorageIdentity.FromLocalPath(path), _profile, null));
        }
        catch (Exception exception)
        {
            throw StorageException.From(exception, $"新建 {name}");
        }
    }

    /// <summary>
    /// 同目录临时文件 + 原子改名落位：目标已存在时绝不覆盖，写入失败时清理临时文件。
    /// </summary>
    public async Task<IFileRef> CreateFileWithContentAsync(
        string name,
        Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeAsync);
        var targetPath = GetChildPath(name);
        if (File.Exists(targetPath))
            throw StorageException.ChangedExternally(name);

        var tempPath = System.IO.Path.Combine(
            _localPath,
            $".{name}.{Guid.NewGuid():N}.tmp");
        bool moved = false;
        try
        {
            await using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 65536,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            }))
            {
                await writeAsync(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, targetPath, overwrite: false);
                moved = true;
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                throw StorageException.ChangedExternally(name);
            }

            return new LocalFileRef(targetPath, LocalStorageIdentity.FromLocalPath(targetPath), _profile, null);
        }
        catch (Exception exception)
        {
            if (exception is OperationCanceledException) throw;
            throw StorageException.From(exception, $"新建 {name}");
        }
        finally
        {
            if (!moved && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    internal string LocalPath => _localPath;

    /// <summary>符号链接指向目录时保持旧行为按目录项返回；只对带重解析标记的项额外探测。</summary>
    private static bool IsDirectoryLink(EnumeratedEntry entry, string fullPath)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && Directory.Exists(fullPath);

    /// <summary>平台已解析的目录身份可直接作为子项前缀；否则按路径做一次目录规范化。</summary>
    private static string ResolveChildIdentityDirectory(string localPath, StorageItemId storageId)
    {
        const string prefix = "file:";
        if (storageId.Value.StartsWith(prefix, StringComparison.Ordinal))
        {
            var identityPath = storageId.Value[prefix.Length..];
            if (System.IO.Path.IsPathFullyQualified(identityPath))
                return LocalStorageIdentity.ResolveDirectoryForIdentity(identityPath);
        }

        return LocalStorageIdentity.ResolveDirectoryForIdentity(System.IO.Path.GetFullPath(localPath));
    }

    private readonly record struct EnumeratedEntry(
        string Name,
        bool IsDirectory,
        FileAttributes Attributes,
        long Length,
        DateTimeOffset LastWriteTimeUtc);

    private string GetChildPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != System.IO.Path.GetFileName(name) ||
            name is "." or "..")
            throw new StorageException(StorageError.InvalidName, $"无效文件名：{name}");
        return System.IO.Path.Combine(_localPath, name);
    }
}
