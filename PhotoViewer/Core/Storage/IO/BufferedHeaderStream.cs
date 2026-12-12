using System.Buffers;

namespace PhotoViewer.Core.Storage.IO;

/// <summary>
/// 元数据头部预读流：首次读取顺序预读 192 KB，窗口内的 Seek / 小读不再触碰底层流；
/// 窗口之后按 128 KB 块透明回退到底层流。
/// <para>只读且要求底层流可 Seek；不支持写入、扩容或不可 Seek 的流。
/// 底层流按绝对偏移定位读取，不依赖调用时的 Position。</para>
/// </summary>
public sealed class BufferedHeaderStream : Stream
{
    public const int DefaultHeaderBytes = 192 * 1024;
    public const int DefaultChunkBytes = 128 * 1024;

    private readonly Stream _source;
    private readonly bool _leaveOpen;
    private readonly long _length;
    private readonly int _headerBytes;
    private readonly int _chunkBytes;

    private byte[]? _header;
    private int _headerLength;
    private bool _headerLoaded;

    private byte[]? _chunk;
    private long _chunkStart = -1;
    private int _chunkLength;

    private long _position;
    private bool _disposed;

    public BufferedHeaderStream(
        Stream source,
        int headerBytes = DefaultHeaderBytes,
        int chunkBytes = DefaultChunkBytes,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("包装流必须可读", nameof(source));
        if (!source.CanSeek) throw new ArgumentException("包装流必须可 Seek", nameof(source));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(headerBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkBytes);

        _source = source;
        _leaveOpen = leaveOpen;
        _length = source.Length;
        _headerBytes = headerBytes;
        _chunkBytes = chunkBytes;
    }

    public override bool CanRead => !_disposed && _source.CanRead;

    public override bool CanSeek => !_disposed;

    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _position;
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ThrowIfDisposed();
        if (buffer.IsEmpty) return 0;

        EnsureHeader();
        var total = 0;
        while (!buffer.IsEmpty && _position < _length)
        {
            var copied = CopyFromLoaded(buffer);
            if (copied > 0)
            {
                buffer = buffer[copied..];
                total += copied;
                continue;
            }

            EnsureChunk(_position);
        }

        return total;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;

        await EnsureHeaderAsync(cancellationToken).ConfigureAwait(false);
        var total = 0;
        while (!buffer.IsEmpty && _position < _length)
        {
            var copied = CopyFromLoaded(buffer.Span);
            if (copied > 0)
            {
                buffer = buffer[copied..];
                total += copied;
                continue;
            }

            await EnsureChunkAsync(_position, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0) throw new IOException("不能将位置 Seek 到文件起点之前");
        _position = target;
        return target;
    }

    public override void Flush()
    {
        // 只读包装没有待提交内容。
    }

    public override void SetLength(long value) => throw new NotSupportedException("头部预读流只读");

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("头部预读流只读");

    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException("头部预读流只读");

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("头部预读流只读");

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBuffers();
        if (disposing && !_leaveOpen) _source.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBuffers();
        if (!_leaveOpen) await _source.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private void EnsureHeader()
    {
        if (_headerLoaded) return;

        try
        {
            var target = (int)Math.Min(_headerBytes, _length);
            if (target > 0)
            {
                _header = ArrayPool<byte>.Shared.Rent(target);
                _source.Position = 0;
                var read = 0;
                while (read < target)
                {
                    var count = _source.Read(_header.AsSpan(read, target - read));
                    if (count <= 0) break;
                    read += count;
                }

                if (read != target) throw new IOException("底层流在头部预读时提前结束");
                _headerLength = read;
            }

            _headerLoaded = true;
        }
        catch
        {
            ReleaseBuffers();
            throw;
        }
    }

    private async ValueTask EnsureHeaderAsync(CancellationToken cancellationToken)
    {
        if (_headerLoaded) return;

        try
        {
            var target = (int)Math.Min(_headerBytes, _length);
            if (target > 0)
            {
                _header = ArrayPool<byte>.Shared.Rent(target);
                _source.Position = 0;
                var read = 0;
                while (read < target)
                {
                    var count = await _source.ReadAsync(
                        _header.AsMemory(read, target - read),
                        cancellationToken).ConfigureAwait(false);
                    if (count <= 0) break;
                    read += count;
                }

                if (read != target) throw new IOException("底层流在头部预读时提前结束");
                _headerLength = read;
            }

            _headerLoaded = true;
        }
        catch
        {
            ReleaseBuffers();
            throw;
        }
    }

    private void EnsureChunk(long position)
    {
        var start = ChunkStart(position);
        if (_chunkStart == start) return;

        var length = (int)Math.Min(_chunkBytes, _length - start);
        // 覆写块缓冲前先失效旧块范围，防止中途失败或取消后把半写入缓冲当成旧块命中。
        _chunkStart = -1;
        _chunkLength = 0;
        _chunk ??= ArrayPool<byte>.Shared.Rent(_chunkBytes);
        _source.Position = start;
        var read = 0;
        while (read < length)
        {
            var count = _source.Read(_chunk.AsSpan(read, length - read));
            if (count <= 0) throw new IOException("底层流在块读取时提前结束");
            read += count;
        }

        _chunkStart = start;
        _chunkLength = read;
    }

    private async ValueTask EnsureChunkAsync(long position, CancellationToken cancellationToken)
    {
        var start = ChunkStart(position);
        if (_chunkStart == start) return;

        var length = (int)Math.Min(_chunkBytes, _length - start);
        _chunkStart = -1;
        _chunkLength = 0;
        _chunk ??= ArrayPool<byte>.Shared.Rent(_chunkBytes);
        _source.Position = start;
        var read = 0;
        while (read < length)
        {
            var count = await _source.ReadAsync(
                _chunk.AsMemory(read, length - read),
                cancellationToken).ConfigureAwait(false);
            if (count <= 0) throw new IOException("底层流在块读取时提前结束");
            read += count;
        }

        _chunkStart = start;
        _chunkLength = read;
    }

    private long ChunkStart(long position)
    {
        var relative = position - _headerBytes;
        return _headerBytes + relative / _chunkBytes * _chunkBytes;
    }

    private int CopyFromLoaded(Span<byte> destination)
    {
        if (_position < _headerLength)
        {
            var available = _headerLength - (int)_position;
            var count = Math.Min(destination.Length, available);
            _header!.AsSpan((int)_position, count).CopyTo(destination);
            _position += count;
            return count;
        }

        if (_chunkStart >= 0 && _position >= _chunkStart && _position < _chunkStart + _chunkLength)
        {
            var offset = (int)(_position - _chunkStart);
            var count = Math.Min(destination.Length, _chunkLength - offset);
            _chunk!.AsSpan(offset, count).CopyTo(destination);
            _position += count;
            return count;
        }

        return 0;
    }

    private void ReleaseBuffers()
    {
        if (_header is { } header)
        {
            ArrayPool<byte>.Shared.Return(header);
            _header = null;
        }

        if (_chunk is { } chunk)
        {
            ArrayPool<byte>.Shared.Return(chunk);
            _chunk = null;
        }

        _headerLength = 0;
        _headerLoaded = false;
        _chunkStart = -1;
        _chunkLength = 0;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
