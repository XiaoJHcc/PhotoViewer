namespace PhotoViewer.Core.Storage;

public enum StorageAccessMode
{
    Read,
    ReadWrite,
}

public interface IStorageRandomAccessSession : IAsyncDisposable
{
    long Length { get; }

    StorageRevision? Revision { get; }

    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask SetLengthAsync(long length, CancellationToken cancellationToken = default)
        => throw StorageException.Unsupported("调整文件长度");

    ValueTask FlushAsync(CancellationToken cancellationToken = default);
}
