using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Java.Nio.Channels;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Storage;
using AndroidUri = Android.Net.Uri;
using JavaFileDescriptor = Java.IO.FileDescriptor;
using JavaFileInputStream = Java.IO.FileInputStream;
using JavaFileOutputStream = Java.IO.FileOutputStream;
using ParcelFileDescriptor = Android.OS.ParcelFileDescriptor;

namespace PhotoViewer.Android.Core;

/// <summary>
/// SAF 文档的随机访问会话：<see cref="ContentProvider"/> 侧文件描述符 + <see cref="FileChannel"/> 定位，
/// 字节搬运走 <see cref="JavaFileInputStream"/>/<see cref="JavaFileOutputStream"/> 的托管 <c>byte[]</c> 重载
/// （<see cref="Java.Nio.ByteBuffer"/> 会把托管数组复制到 Java 侧，读回的数据留在副本里）。
/// 读写模式对同一描述符 <c>dup</c> 出独立的输入流，两个通道共享文件偏移；不支持原子替换。
/// 描述符必须可定位：管道类 fd 在打开时就以 <see cref="StorageError.NotSeekable"/> 拒绝，
/// 长度取描述符真实值（不用 fstat 的 0 或投影冒充）。
/// 所有阻塞 Java IO 都放在线程池，调用方（UI 线程）不会被文件系统或云 Provider 卡住。
/// </summary>
internal sealed class AndroidRandomAccessSession : IStorageRandomAccessSession
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidRandomAccessSession));

    private const int ReadCacheSize = 32768;
    private readonly object _gate = new();
    private readonly FileChannel? _readChannel;
    private readonly FileChannel? _writeChannel;
    private readonly JavaFileInputStream? _input;
    private readonly JavaFileOutputStream? _output;
    private readonly JavaFileDescriptor _fileDescriptor;
    private readonly StorageAccessMode _mode;
    private readonly string _name;
    private readonly long? _knownLength;
    private byte[]? _readCache;
    private long _cacheOffset;
    private int _cacheLength;
    private bool _disposed;

    private AndroidRandomAccessSession(
        FileChannel? readChannel,
        FileChannel? writeChannel,
        JavaFileInputStream? input,
        JavaFileOutputStream? output,
        JavaFileDescriptor fileDescriptor,
        StorageAccessMode mode,
        string name,
        long? knownLength,
        StorageRevision revision)
    {
        _readChannel = readChannel;
        _writeChannel = writeChannel;
        _input = input;
        _output = output;
        _fileDescriptor = fileDescriptor;
        _mode = mode;
        _name = name;
        _knownLength = knownLength;
        Revision = revision;
    }

    /// <summary>
    /// 打开 SAF 文档的随机访问会话；描述符不可用（例如云端 Provider 不提供文件、目标只读）或不可定位时
    /// 返回 <see cref="StorageException"/> 的明确错误，而不是吞掉异常。
    /// </summary>
    /// <param name="resolver">内容解析器。</param>
    /// <param name="uri">文档 Uri。</param>
    /// <param name="mode">只读或读写。</param>
    /// <param name="knownSize">打开瞬间查到的字节数（构成 Revision，并在描述符可定位但取不到长度时兜底）。</param>
    /// <param name="knownModified">打开瞬间查到的修改时间。</param>
    /// <param name="name">显示名（错误信息用）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>随机访问会话。</returns>
    public static async Task<IStorageRandomAccessSession> OpenAsync(
        ContentResolver resolver,
        AndroidUri uri,
        StorageAccessMode mode,
        ulong? knownSize,
        DateTimeOffset? knownModified,
        string name,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await Task.Run(
                () => OpenCore(resolver, uri, mode, knownSize, knownModified, name, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not StorageException and not OperationCanceledException)
        {
            throw AndroidStorageSupport.Wrap(exception, $"打开 {name}");
        }
    }

    private static IStorageRandomAccessSession OpenCore(
        ContentResolver resolver,
        AndroidUri uri,
        StorageAccessMode mode,
        ulong? knownSize,
        DateTimeOffset? knownModified,
        string name,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ParcelFileDescriptor? descriptor = null;
        ParcelFileDescriptor? readDescriptor = null;
        JavaFileInputStream? input = null;
        JavaFileOutputStream? output = null;
        try
        {
            string accessMode = mode == StorageAccessMode.Read ? "r" : "rw";
            descriptor = resolver.OpenFileDescriptor(uri, accessMode)
                ?? throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileOpenUnavailable);
            var fileDescriptor = descriptor.FileDescriptor;
            if (fileDescriptor == null)
            {
                Logger.LogError("[Storage] 缺少文件描述符 (name={Name})", name);
                throw new StorageException(StorageError.IoError, Strings.Reason.FileOpenUnavailable);
            }

            if (mode == StorageAccessMode.Read)
            {
                input = new ParcelFileDescriptor.AutoCloseInputStream(descriptor);
            }
            else
            {
                // 写入后需要回读校验：dup 出独立输入流，两个 fd 共享文件偏移，定位后各自搬运字节。
                readDescriptor = descriptor.Dup();
                if (readDescriptor == null)
                {
                    Logger.LogError("[Storage] 无法复制文件描述符 (name={Name})", name);
                    throw new StorageException(StorageError.IoError, Strings.Reason.FileOpenUnavailable);
                }
                input = new ParcelFileDescriptor.AutoCloseInputStream(readDescriptor);
                output = new ParcelFileDescriptor.AutoCloseOutputStream(descriptor);
            }

            var readChannel = input?.Channel;
            var writeChannel = output?.Channel;
            if (readChannel == null && writeChannel == null)
            {
                Logger.LogError("[Storage] 缺少文件通道 (name={Name})", name);
                throw new StorageException(StorageError.IoError, Strings.Reason.StorageNoDirectModify);
            }
            if (mode != StorageAccessMode.Read && (readChannel == null || writeChannel == null))
            {
                Logger.LogError("[Storage] 缺少读写通道 (name={Name})", name);
                throw new StorageException(StorageError.IoError, Strings.Reason.StorageNoDirectModify);
            }

            var lengthChannel = readChannel ?? writeChannel!;
            // 管道类描述符能打开但不能定位（lseek → ESPIPE）：随机会话必须在打开时就明确拒绝。
            // 也不能拿 fstat 的 0（管道）或列表投影冒充文件长度。
            try
            {
                lengthChannel.Position(0);
            }
            catch (Exception exception)
            {
                Logger.LogError(exception, "[Storage] 描述符不可定位 (name={Name}, hr={HResult})", name, exception.HResult);
                throw new StorageException(
                    StorageError.NotSeekable, Strings.Reason.StorageNoDirectModify, exception);
            }

            long? length = null;
            try
            {
                long size = lengthChannel.Size();
                if (size >= 0) length = size;
            }
            catch (Exception)
            {
                // 个别 Provider 的通道长度查询失败但定位可用，继续用 fstat 兜底。
            }
            if (length == null)
            {
                try
                {
                    long statSize = descriptor.StatSize;
                    if (statSize >= 0) length = statSize;
                }
                catch (Exception)
                {
                    // fstat 也不可用时接受新鲜投影。
                }
            }
            if (length == null && knownSize is { } projected)
                length = projected > long.MaxValue ? long.MaxValue : (long)projected;

            // AutoClose* 流接管描述符（含 dup 出的输入描述符）的关闭。
            descriptor = null;
            readDescriptor = null;
            cancellationToken.ThrowIfCancellationRequested();
            // Revision 是变更检测令牌，必须与 GetBasicPropertiesAsync 返回的同一组属性可比：
            // 尺寸取新鲜投影（缺失则 null），描述符真实长度只用于 Length，不用来伪造 revision。
            long? revisionSize = knownSize is { } freshSize
                ? (freshSize > long.MaxValue ? long.MaxValue : (long)freshSize)
                : null;
            return new AndroidRandomAccessSession(
                readChannel, writeChannel, input, output, fileDescriptor, mode, name, length,
                new StorageRevision(revisionSize, knownModified));
        }
        catch
        {
            try { output?.Dispose(); } catch (Exception) { }
            try { input?.Dispose(); } catch (Exception) { }
            try { readDescriptor?.Dispose(); } catch (Exception) { }
            try { descriptor?.Dispose(); } catch (Exception) { }
            throw;
        }
    }

    /// <summary>当前长度：优先取通道实际长度，其次用打开时查到的字节数，二者都没有则明确不支持。</summary>
    public long Length
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                Exception? failure = null;
                try
                {
                    long size = (_readChannel ?? _writeChannel!).Size();
                    if (size >= 0) return size;
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
                if (_knownLength is { } known) return known;
                if (failure != null)
                    throw AndroidStorageSupport.Wrap(failure, $"读取 {_name} 长度");
                throw StorageException.Unsupported("读取文件长度");
            }
        }
    }

    /// <summary>打开时的属性快照（尺寸取新鲜投影、时间取同一次查询；写入后不自动更新）。</summary>
    public StorageRevision? Revision { get; }

    /// <summary>从指定偏移读取；返回 0 表示已到文件末尾。命中会话读缓冲时同步返回，避免反复跨 JNI 与线程切换。</summary>
    public ValueTask<int> ReadAsync(
        long offset,
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (buffer.IsEmpty) return new ValueTask<int>(0);

        lock (_gate)
        {
            ThrowIfDisposed();
            if (_readCache is { } cache && _cacheLength > 0
                && offset >= _cacheOffset && offset < _cacheOffset + _cacheLength)
            {
                int start = (int)(offset - _cacheOffset);
                int available = _cacheLength - start;
                if (available >= buffer.Length || _cacheLength < ReadCacheSize)
                {
                    int copied = Math.Min(available, buffer.Length);
                    cache.AsSpan(start, copied).CopyTo(buffer.Span);
                    return new ValueTask<int>(copied);
                }
            }
        }

        return ReadAsyncSlow(offset, buffer, cancellationToken);
    }

    private async ValueTask<int> ReadAsyncSlow(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = await Task.Run(() => ReadCore(offset, buffer), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return read;
    }

    /// <summary>在指定偏移写入；只读会话写入映射为 <see cref="StorageError.ReadOnly"/>。</summary>
    public async ValueTask WriteAsync(
        long offset,
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (_mode == StorageAccessMode.Read)
            throw new StorageException(StorageError.ReadOnly, Strings.Reason.FileReadOnly);
        if (buffer.IsEmpty) return;

        await Task.Run(() => WriteCore(offset, buffer), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 调整文件长度（截断或扩展）。只读会话映射为 <see cref="StorageError.ReadOnly"/>；
    /// 长度为负或 Provider 不支持截断时给出 typed <see cref="StorageException"/>，成功后强制落盘。
    /// </summary>
    /// <param name="length">目标长度（字节）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async ValueTask SetLengthAsync(long length, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (length < 0)
            throw new StorageException(StorageError.IoError, Strings.Reason.IoError);
        if (_mode == StorageAccessMode.Read)
            throw new StorageException(StorageError.ReadOnly, Strings.Reason.FileReadOnly);

        await Task.Run(() => SetLengthCore(length), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>写入模式下强制落盘（通道 Force + 文件描述符 Sync）；只读会话无事可做。</summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_mode == StorageAccessMode.Read) return;
        await Task.Run(FlushCore, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>释放通道、流与描述符；重复释放安全。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return default;
            _disposed = true;
            try { _input?.Dispose(); } catch (Exception) { }
            try { _output?.Dispose(); } catch (Exception) { }
        }
        return default;
    }

    private int ReadCore(long offset, Memory<byte> buffer)
    {
        if (MemoryMarshal.TryGetArray<byte>(buffer, out var segment) && segment.Array is { } array)
            return ReadInto(offset, array, segment.Offset, segment.Count);

        byte[] temp = new byte[buffer.Length];
        int read = ReadInto(offset, temp, 0, temp.Length);
        temp.AsMemory(0, read).CopyTo(buffer);
        return read;
    }

    private int ReadInto(long offset, byte[] array, int arrayOffset, int count)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                var channel = _readChannel
                    ?? throw new StorageException(StorageError.NotSeekable, Strings.Reason.StorageNoDirectModify);
                // 容器头解析（HEIF/TIFF）连续发起大量小块读取：一次预读 32KB 到托管缓冲，后续小读零 JNI。
                if (count <= ReadCacheSize / 2)
                {
                    _readCache ??= new byte[ReadCacheSize];
                    channel.Position(offset);
                    int filled = _input!.Read(_readCache, 0, ReadCacheSize);
                    if (filled <= 0)
                    {
                        _cacheLength = 0;
                        return 0;
                    }
                    _cacheOffset = offset;
                    _cacheLength = filled;
                    int copied = Math.Min(filled, count);
                    Buffer.BlockCopy(_readCache, 0, array, arrayOffset, copied);
                    return copied;
                }

                channel.Position(offset);
                int read = _input!.Read(array, arrayOffset, count);
                return read < 0 ? 0 : read;
            }
            catch (Exception exception) when (exception is not StorageException)
            {
                throw AndroidStorageSupport.Wrap(exception, $"读取 {_name}");
            }
        }
    }

    private void WriteCore(long offset, ReadOnlyMemory<byte> buffer)
    {
        if (MemoryMarshal.TryGetArray(buffer, out var segment) && segment.Array is { } array)
        {
            WriteFrom(offset, array, segment.Offset, segment.Count);
            return;
        }

        byte[] temp = buffer.ToArray();
        WriteFrom(offset, temp, 0, temp.Length);
    }

    private void WriteFrom(long offset, byte[] array, int arrayOffset, int count)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                var channel = _writeChannel
                    ?? throw new StorageException(StorageError.NotSeekable, Strings.Reason.StorageNoDirectModify);
                _cacheLength = 0;
                channel.Position(offset);
                _output!.Write(array, arrayOffset, count);
            }
            catch (Exception exception) when (exception is not StorageException)
            {
                throw AndroidStorageSupport.Wrap(exception, $"写入 {_name}");
            }
        }
    }

    private void SetLengthCore(long length)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                var channel = _writeChannel
                    ?? throw new StorageException(StorageError.NotSeekable, Strings.Reason.StorageNoDirectModify);
                _cacheLength = 0;
                global::Android.Systems.Os.Ftruncate(_fileDescriptor, length);
                if (channel.Size() != length)
                    throw new StorageException(StorageError.Unsupported, Strings.Reason.StorageUnsupported);
                channel.Force(true);
            }
            catch (Exception exception) when (exception is not StorageException)
            {
                throw WrapSetLengthFailure(exception);
            }
        }
    }

    /// <summary>把 ftruncate 的 Provider 失败归类为 typed 异常：只读、不支持截断或一般 IO。</summary>
    private StorageException WrapSetLengthFailure(Exception exception)
    {
        if (exception is Java.Nio.Channels.NonWritableChannelException)
            return new StorageException(StorageError.ReadOnly, Strings.Reason.FileReadOnly, exception);

        string message = exception.Message ?? string.Empty;
        if (message.Contains("ENOTSUP", StringComparison.Ordinal)
            || message.Contains("EOPNOTSUPP", StringComparison.Ordinal)
            || message.Contains("Function not implemented", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Operation not supported", StringComparison.OrdinalIgnoreCase))
            return new StorageException(StorageError.Unsupported, Strings.Reason.StorageUnsupported, exception);

        Logger.LogError(exception, "[Storage] 修改大小失败 (name={Name}, hr={HResult})", _name, exception.HResult);
        return new StorageException(StorageError.IoError, Strings.Reason.IoError, exception);
    }

    private void FlushCore()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            try
            {
                // FileChannel.Force(true) 在 ART 上已执行完整 fsync（数据+元数据），不再叠加第二次 FileDescriptor.Sync()。
                _writeChannel!.Force(true);
            }
            catch (Exception exception)
            {
                throw AndroidStorageSupport.Wrap(exception, $"写入 {_name}");
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AndroidRandomAccessSession), $"{_name} 的存储会话已关闭");
    }
}
