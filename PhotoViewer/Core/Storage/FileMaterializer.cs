namespace PhotoViewer.Core.Storage;

/// <summary>把远端只读文件落到本地可解码的缓存文件；返回的租约在释放前保证文件不被回收。</summary>
public interface IFileMaterializer
{
    Task<IMaterializedFile> MaterializeAsync(IFileRef file, CancellationToken cancellationToken = default);
}

/// <summary>
/// 落地缓存租约：<see cref="LocalPath"/> 指向完整文件，<see cref="OpenRead"/> 只提供只读流。
/// 使用期间必须持有本对象，释放后缓存才可能按 LRU 回收对应文件。
/// </summary>
public interface IMaterializedFile : IDisposable
{
    string LocalPath { get; }

    long Size { get; }

    Stream OpenRead();

    Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default);
}
