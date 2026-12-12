using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// BufferedHeaderStream：首次头部预读、窗口内零底层读取、窗口后 128 KB 块回退、
/// 跨窗口/跨块读取、同步与异步读、Seek/Position/Length、EOF、释放与不可 Seek 输入拒绝。
/// </summary>
internal static class BufferedHeaderStreamChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("BufferedHeaderStream");

        c.Equal("默认头部预读 192 KB", 192 * 1024, BufferedHeaderStream.DefaultHeaderBytes);
        c.Equal("默认回退块 128 KB", 128 * 1024, BufferedHeaderStream.DefaultChunkBytes);

        var content = CreateContent(5000);
        VerifySequentialRead(c, content);
        VerifyCrossBoundaryRead(c, content);
        VerifySeekAndEof(c, content);
        VerifyDefaults(c, content);
        await VerifyAsyncReadAsync(c, content);
        VerifyRejectionAndDispose(c, content);
        await VerifyMetadataFacadeAsync(c, root);
    }

    private static async Task VerifyMetadataFacadeAsync(Checks c, string root)
    {
        var directory = Path.Combine(root, "buffered-header");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "metadata.jpg");
        var content = CreateContent(512);
        File.WriteAllBytes(path, content);

        LocalStorageProfile.Configure(_ => StorageProfile.RemovableUsb);
        try
        {
            var slow = new LocalFileRef(path);
            await using var buffered = await slow.OpenMetadataReadAsync();
            c.True("慢速介质元数据打开包装头部预读", buffered is BufferedHeaderStream,
                buffered.GetType().Name);
            var head = new byte[16];
            await buffered.ReadExactlyAsync(head);
            c.Bytes("元数据门面读取内容", content[..16], head);
        }
        finally
        {
            LocalStorageProfile.Configure(null);
        }

        var fast = new LocalFileRef(path);
        await using var raw = await fast.OpenMetadataReadAsync();
        c.True("本机高速卷元数据打开保持原流", raw is not BufferedHeaderStream, raw.GetType().Name);
    }

    private static void VerifySequentialRead(Checks c, byte[] content)
    {
        var source = new TrackingStream(content);
        using var stream = new BufferedHeaderStream(source, headerBytes: 64, chunkBytes: 32, leaveOpen: true);

        c.Equal("Length 取自底层", (long)content.Length, stream.Length);
        c.Equal("初始 Position", 0L, stream.Position);
        c.True("预读流可读可 Seek", stream.CanRead && stream.CanSeek);
        c.True("预读流不可写", !stream.CanWrite);

        var first = new byte[10];
        c.Equal("首次读取长度", 10, stream.Read(first, 0, first.Length));
        c.Bytes("首次读取内容", content[..10], first);
        c.Equal("首次读取预读头部窗口", 64L, source.BytesRead);
        c.Equal("预读请求不越过窗口", 64, source.MaxRequest);
        c.Equal("读取后 Position 前进", 10L, stream.Position);

        var second = new byte[100];
        c.Equal("跨头部与块读取长度", 100, stream.Read(second, 0, second.Length));
        c.Bytes("跨头部与块读取内容", content[10..110], second);
        c.Equal("窗口内剩余读取不触碰底层，跨窗口才回退块",
            64 + 32 + 32, source.BytesRead);
        c.Equal("单次请求不超过头部窗口", 64, source.MaxRequest);

        var before = source.BytesRead;
        stream.Seek(5, SeekOrigin.Begin);
        var inside = new byte[8];
        c.Equal("窗口内 Seek 读取长度", 8, stream.Read(inside, 0, inside.Length));
        c.Bytes("窗口内 Seek 读取内容", content[5..13], inside);
        c.Equal("窗口内 Seek 不触碰底层流", before, source.BytesRead);
    }

    private static void VerifyCrossBoundaryRead(Checks c, byte[] content)
    {
        var source = new TrackingStream(content);
        using var stream = new BufferedHeaderStream(source, headerBytes: 64, chunkBytes: 32);

        stream.Seek(60, SeekOrigin.Begin);
        var cross = new byte[20];
        c.Equal("跨越头部边界的读取长度", 20, stream.Read(cross, 0, cross.Length));
        c.Bytes("跨越头部边界的读取内容", content[60..80], cross);
        c.Equal("首次越界才读取一个回退块", 64 + 32, source.BytesRead);

        stream.Seek(150, SeekOrigin.Begin);
        var acrossChunks = new byte[40];
        c.Equal("跨越多个回退块的读取长度", 40, stream.Read(acrossChunks, 0, acrossChunks.Length));
        c.Bytes("跨越多个回退块的读取内容", content[150..190], acrossChunks);
        c.Equal("跨块时按块补齐底层读取", 64 + 32 + 32 + 32, source.BytesRead);
    }

    private static void VerifySeekAndEof(Checks c, byte[] content)
    {
        var source = new TrackingStream(content);
        using var stream = new BufferedHeaderStream(source, headerBytes: 64, chunkBytes: 32, leaveOpen: true);

        c.Equal("Seek 从末尾倒推", (long)content.Length - 10, stream.Seek(-10, SeekOrigin.End));
        var tail = new byte[20];
        c.Equal("末尾读取只返回剩余字节", 10, stream.Read(tail, 0, tail.Length));
        c.Bytes("末尾读取内容", content[^10..], tail[..10]);
        c.Equal("EOF 后读取返回 0", 0, stream.Read(tail, 0, tail.Length));

        stream.Seek(100_000, SeekOrigin.Begin);
        c.Equal("Position 允许越过文件末尾", 100_000L, stream.Position);
        c.Equal("越过末尾读取返回 0", 0, stream.Read(tail, 0, tail.Length));

        c.Equal("Length 不随 Seek 改变", (long)content.Length, stream.Length);
    }

    private static void VerifyDefaults(Checks c, byte[] content)
    {
        var large = new byte[300_000];
        Array.Copy(content, large, content.Length);
        var source = new TrackingStream(large);
        using var stream = new BufferedHeaderStream(source, leaveOpen: true);

        var one = new byte[1];
        c.Equal("默认窗口首次读取", 1, stream.Read(one, 0, 1));
        c.Equal("默认头部只预读 192 KB", (long)BufferedHeaderStream.DefaultHeaderBytes, source.BytesRead);
        c.Equal("默认预读不越过窗口", BufferedHeaderStream.DefaultHeaderBytes, source.MaxRequest);

        stream.Seek(BufferedHeaderStream.DefaultHeaderBytes - 4, SeekOrigin.Begin);
        var boundary = new byte[8];
        c.Equal("默认窗口边界读取长度", 8, stream.Read(boundary, 0, boundary.Length));
        c.Bytes("默认窗口边界读取内容",
            large[(BufferedHeaderStream.DefaultHeaderBytes - 4)..(BufferedHeaderStream.DefaultHeaderBytes + 4)],
            boundary);
        c.Equal("默认窗口后读取一个块并按文件长度截断",
            (long)Math.Min(
                BufferedHeaderStream.DefaultHeaderBytes + BufferedHeaderStream.DefaultChunkBytes,
                large.Length),
            source.BytesRead);
        c.Equal("默认单次请求不超过头部窗口", BufferedHeaderStream.DefaultHeaderBytes, source.MaxRequest);
    }

    private static async Task VerifyAsyncReadAsync(Checks c, byte[] content)
    {
        var source = new TrackingStream(content);
        await using var stream = new BufferedHeaderStream(source, headerBytes: 64, chunkBytes: 32, leaveOpen: true);

        var buffer = new byte[100];
        await stream.ReadExactlyAsync(buffer.AsMemory(0, buffer.Length));
        c.Bytes("异步读取内容", content[..100], buffer);
        c.Equal("异步读取同样先预读头部再补块", 64 + 32 + 32, source.BytesRead);

        var cancelled = new CancellationToken(canceled: true);
        await c.ThrowsAssignableAsync<OperationCanceledException>("异步读取响应预取消令牌",
            async () => await stream.ReadExactlyAsync(new byte[1], cancelled));

        var afterCancel = source.BytesRead;
        var zero = await stream.ReadAsync(Memory<byte>.Empty);
        c.Equal("空缓冲区异步读取返回 0", 0, zero);
        c.Equal("空缓冲区读取不触碰底层", afterCancel, source.BytesRead);
    }

    private static void VerifyRejectionAndDispose(Checks c, byte[] content)
    {
        var nonSeekable = new TrackingStream(content, seekable: false);
        c.ThrowsExact<ArgumentException>("不可 Seek 的输入明确拒绝",
            () => new BufferedHeaderStream(nonSeekable));

        var source = new TrackingStream(content);
        var stream = new BufferedHeaderStream(source, headerBytes: 64, chunkBytes: 32);
        c.ThrowsExact<NotSupportedException>("预读流拒绝写入",
            () => stream.Write([1], 0, 1));
        c.ThrowsExact<NotSupportedException>("预读流拒绝扩容",
            () => stream.SetLength(0));

        stream.Dispose();
        c.True("Dispose 释放底层流", source.Disposed);
        c.ThrowsExact<ObjectDisposedException>("Dispose 后读取抛 ObjectDisposedException",
            () => stream.ReadExactly(new byte[1]));

        var keptSource = new TrackingStream(content);
        var kept = new BufferedHeaderStream(keptSource, headerBytes: 64, chunkBytes: 32, leaveOpen: true);
        kept.Dispose();
        c.True("leaveOpen 保留底层流", !keptSource.Disposed);
    }

    private static byte[] CreateContent(int length)
    {
        var content = new byte[length];
        for (var index = 0; index < length; index++) content[index] = (byte)(index * 37 + 11);
        return content;
    }

    /// <summary>记录底层读取量与最大单次请求，用来验证预读窗口与块回退。</summary>
    private sealed class TrackingStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly bool _seekable;

        public TrackingStream(byte[] content, bool seekable = true)
        {
            _inner = new MemoryStream(content, writable: false);
            _seekable = seekable;
        }

        public long BytesRead { get; private set; }

        public int MaxRequest { get; private set; }

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => _seekable;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            BytesRead += read;
            MaxRequest = Math.Max(MaxRequest, buffer.Length);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
