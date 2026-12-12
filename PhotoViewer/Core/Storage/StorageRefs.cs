using System.Runtime.CompilerServices;

namespace PhotoViewer.Core.Storage;

public interface IStorageItemRef
{
    string Name { get; }

    Uri Path { get; }

    /// <summary>唯一身份；由引用建立时缓存，读取不再访问存储。平台实现必须显式给出。</summary>
    StorageItemId StorageId { get; }

    string? TryGetLocalPath();

    StorageCapabilities Capabilities => default;

    /// <summary>介质访问画像；平台引用可按卷探测覆盖，默认按本机高速卷。</summary>
    StorageProfile Profile => StorageProfile.LocalFast;
}

public interface IFileRef : IStorageItemRef
{
    Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default);

    Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 若本引用携带本次目录枚举时的属性快照，直接返回而不触发额外存储查询；
    /// 未携带快照时返回 null，调用方回退到 <see cref="GetBasicPropertiesAsync"/>。
    /// </summary>
    StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => null;

    Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default);

    Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
        StorageAccessMode mode,
        CancellationToken cancellationToken = default)
        => throw StorageException.Unsupported("随机访问");

    Task AtomicWriteAsync(
        Func<Stream, CancellationToken, Task> writeAsync,
        StorageRevision? expectedRevision = null,
        CancellationToken cancellationToken = default)
        => throw StorageException.Unsupported("原子替换");

    Task DeleteAsync(CancellationToken cancellationToken = default)
        => throw StorageException.Unsupported("删除");
}

public interface IFolderRef : IStorageItemRef
{
    IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default);

    async Task CheckAccessAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var entries = GetItemsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        await entries.MoveNextAsync().ConfigureAwait(false);
    }

    /// <summary>找不到子文件时返回 null；父目录无法访问时报告存储错误。</summary>
    Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        => throw StorageException.Unsupported("查找子文件");

    Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
        => throw StorageException.Unsupported("新建子文件");

    /// <summary>
    /// 原子新建子文件并写入内容：目标已存在时抛 <see cref="StorageError.ChangedExternally"/>，
    /// 绝不覆盖已有文件；写入失败时尽力删除半成品后上抛。
    /// </summary>
    async Task<IFileRef> CreateFileWithContentAsync(
        string name,
        Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(writeAsync);
        if (await FindFileAsync(name, cancellationToken).ConfigureAwait(false) is not null)
            throw StorageException.ChangedExternally(name);

        var file = await CreateFileAsync(name, cancellationToken).ConfigureAwait(false);
        try
        {
            await file.AtomicWriteAsync(writeAsync, expectedRevision: null, cancellationToken).ConfigureAwait(false);
            return file;
        }
        catch
        {
            try
            {
                await file.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 半成品清理属于收尾；删除失败不遮蔽原始写入错误。
            }

            throw;
        }
    }
}

public sealed class StorageItemBasicProperties
{
    public StorageItemBasicProperties(
        ulong? size,
        DateTimeOffset? dateModified,
        StorageRevision? revision = null,
        bool exists = true)
    {
        Size = size;
        DateModified = dateModified;
        Revision = revision ?? new StorageRevision(
            size.HasValue ? (long?)checked((long)size.Value) : null,
            dateModified);
        Exists = exists;
    }

    public ulong? Size { get; }

    public DateTimeOffset? DateModified { get; }

    public StorageRevision? Revision { get; }

    public bool Exists { get; }
}
