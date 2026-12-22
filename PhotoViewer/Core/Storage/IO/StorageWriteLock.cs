using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Storage.IO;

/// <summary>
/// 进程级物理写事务锁（STOR-09）：以 <see cref="StorageItemId.Value"/> 序数比较去重排序后逐键互斥，
/// 释放顺序与获取相反；等待可取消，取消时释放本次已获取的全部锁。
/// </summary>
internal static class StorageWriteLock
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LockEntry> Entries = new(StringComparer.Ordinal);

    /// <summary>当前字典跟踪的键数（含持有者与等待者引用）；供契约自检确认空条目已回收。</summary>
    internal static int TrackedKeyCount
    {
        get { lock (Gate) return Entries.Count; }
    }

    public static async Task<IDisposable> AcquireAsync(
        IEnumerable<StorageItemId> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var keys = targets
            .Select(static target => target.Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();

        var acquired = new List<AcquiredLock>(keys.Length);
        try
        {
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = await AcquireEntryAsync(key, cancellationToken).ConfigureAwait(false);
                acquired.Add(new AcquiredLock(key, entry));
            }
        }
        catch
        {
            ReleaseAll(acquired);
            throw;
        }

        return new WriteLockLease(acquired);
    }

    /// <summary>
    /// 本地目录中尚不存在子文件的预期写锁身份：遵循 <see cref="LocalStorageIdentity.FromLocalPath"/>
    /// 缺失叶规则（只规范父目录、保留叶名拼写），创建后与 <see cref="IStorageItemRef.StorageId"/> 一致。
    /// 非本地目录明确抛 <see cref="StorageError.Unsupported"/>。
    /// </summary>
    public static StorageItemId GetChildStorageId(IFolderRef folder, string name)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var localPath = folder.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath))
            throw StorageException.Unsupported("非本地目录子项写锁身份");

        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or "..")
            throw new StorageException(StorageError.InvalidName, $"无效文件名：{name}");

        var fullPath = Path.Combine(Path.GetFullPath(localPath), name);
        return LocalStorageIdentity.FromLocalPath(fullPath);
    }

    private static async Task<LockEntry> AcquireEntryAsync(string key, CancellationToken cancellationToken)
    {
        LockEntry entry;
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                Entries[key] = entry;
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return entry;
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }
    }

    private static void ReleaseAll(List<AcquiredLock> acquired)
    {
        for (int index = acquired.Count - 1; index >= 0; index--)
        {
            var item = acquired[index];
            item.Entry.Semaphore.Release();
            ReleaseReference(item.Key, item.Entry);
        }
    }

    private static void ReleaseReference(string key, LockEntry entry)
    {
        lock (Gate)
        {
            entry.References--;
            if (entry.References == 0
                && Entries.TryGetValue(key, out var current)
                && ReferenceEquals(current, entry))
            {
                Entries.Remove(key);
            }
        }
    }

    private readonly record struct AcquiredLock(string Key, LockEntry Entry);

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References;
    }

    private sealed class WriteLockLease : IDisposable
    {
        private List<AcquiredLock>? _acquired;

        public WriteLockLease(List<AcquiredLock> acquired) => _acquired = acquired;

        public void Dispose()
        {
            var acquired = Interlocked.Exchange(ref _acquired, null);
            if (acquired is not null) ReleaseAll(acquired);
        }
    }
}
