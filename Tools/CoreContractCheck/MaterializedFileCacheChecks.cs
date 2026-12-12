using System.Text;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// MaterializedFileCache：内容键（StorageId + Revision）、完整落地后原子命中、同键在途去重、
/// 取消不产生可命中半成品、可寻址源断点续传、跨实例命中、LRU 容量回收与只读返回。
/// </summary>
internal static class MaterializedFileCacheChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("MaterializedFileCache");

        var directory = Path.Combine(root, "materialized");
        var cacheDirectory = Path.Combine(directory, "cache");
        var content = Encoding.UTF8.GetBytes("materialized file content 0123456789");
        var modified = new DateTimeOffset(2024, 6, 1, 1, 2, 3, TimeSpan.Zero);

        using var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 4096);
        var file = FastFile("file-a", content, modified);

        string firstPath;
        using (var materialized = await cache.MaterializeAsync(file))
        {
            firstPath = materialized.LocalPath;
            c.Equal("落地大小", (long)content.Length, materialized.Size);
            c.True("落地文件存在", File.Exists(firstPath), firstPath);
            c.Bytes("落地内容与源一致", content, File.ReadAllBytes(firstPath));
            c.Equal("落地后不残留临时文件", 0, Directory.GetFiles(cacheDirectory, "*.partial").Length);

            await using var stream = await materialized.OpenReadAsync();
            c.True("落地流只读", !stream.CanWrite);
            c.ThrowsExact<NotSupportedException>("落地流拒绝写入", () => stream.Write([0], 0, 1));
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            c.Bytes("落地流内容", content, copy.ToArray());
        }

        c.Equal("首次落地下载一次", 1, file.OpenCount);

        using (var again = await cache.MaterializeAsync(file))
        {
            c.Equal("同键命中同一缓存文件", firstPath, again.LocalPath);
            c.Equal("同键命中不再打开源流", 1, file.OpenCount);
        }

        var revised = FastFile("file-a", content, modified.AddSeconds(1));
        using (var changed = await cache.MaterializeAsync(revised))
        {
            c.True("修订变化形成新的内容键", changed.LocalPath != firstPath,
                $"两者都是 {changed.LocalPath}");
        }

        await VerifyDedupeAsync(c, Path.Combine(directory, "cache-dedupe"), modified);
        await VerifyCancellationAsync(c, Path.Combine(directory, "cache-cancel"), modified);
        await VerifyLruAsync(c, Path.Combine(directory, "cache-lru"), modified);
        await VerifyPersistentHitAsync(c, Path.Combine(directory, "cache-persistent"), content, modified);
        await VerifyMissingHitAsync(c, Path.Combine(directory, "cache-missing"), content, modified);
        await VerifyPersistentLruAsync(c, Path.Combine(directory, "cache-persistent-lru"), modified);
    }

    private static async Task VerifyDedupeAsync(Checks c, string cacheDirectory, DateTimeOffset modified)
    {
        var content = Encoding.UTF8.GetBytes("dedupe-content");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = new FakeFileRef("dedupe", content.Length, modified, async cancellationToken =>
        {
            await gate.Task.WaitAsync(cancellationToken);
            return new MemoryStream(content, writable: false);
        });

        using var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 4096);
        var first = cache.MaterializeAsync(file);
        c.True("在途请求已开始", await WaitUntilAsync(() => file.OpenCount == 1));

        var second = cache.MaterializeAsync(file);
        await Task.Delay(50);
        c.Equal("同键在途合并为一次源打开", 1, file.OpenCount);
        c.Equal("下载完成前不产生可命中文件", 0,
            Directory.GetFileSystemEntries(cacheDirectory).Length);

        gate.SetResult();
        using var left = await first;
        using var right = await second;
        c.Equal("在途同键返回同一路径", left.LocalPath, right.LocalPath);
        c.Bytes("合并下载内容", content, File.ReadAllBytes(left.LocalPath));
    }

    private static async Task VerifyCancellationAsync(Checks c, string cacheDirectory, DateTimeOffset modified)
    {
        var content = new byte[4096];
        for (var index = 0; index < content.Length; index++) content[index] = (byte)(index * 13 + 5);
        var file = new FakeFileRef("cancel", content.Length, modified,
            _ => Task.FromResult<Stream>(new SlowStream(content, delayMilliseconds: 20)));

        using var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 1 << 20);
        using var cancellation = new CancellationTokenSource();
        var pending = cache.MaterializeAsync(file, cancellation.Token);
        c.True("取消用例已开始下载", await WaitUntilAsync(() => file.OpenCount == 1));

        c.True("取消用例已建立断点临时文件", await WaitUntilAsync(
            () => Directory.GetFiles(cacheDirectory, "*.partial").Length == 1));
        await Task.Delay(100);
        cancellation.Cancel();
        await c.ThrowsAssignableAsync<OperationCanceledException>("取消后调用方收到取消",
            () => pending);
        c.Equal("取消后没有可命中的完整文件", 0, Directory.GetFiles(cacheDirectory, "*.jpg").Length);
        c.Equal("取消后保留断点临时文件", 1, Directory.GetFiles(cacheDirectory, "*.partial").Length);

        var retryStream = new SeekTrackingMemoryStream(content);
        var retry = new FakeFileRef("cancel", content.Length, modified,
            _ => Task.FromResult<Stream>(retryStream));
        using (var materialized = await cache.MaterializeAsync(retry))
        {
            c.Bytes("取消后同键重试内容", content, File.ReadAllBytes(materialized.LocalPath));
        }

        c.Equal("取消后重试只打开一次源流", 1, retry.OpenCount);
        c.True("可寻址源流从已有断点继续", retryStream.LastSeekPosition > 0,
            $"实际偏移 {retryStream.LastSeekPosition}");
    }

    private static async Task VerifyPersistentHitAsync(
        Checks c,
        string cacheDirectory,
        byte[] content,
        DateTimeOffset modified)
    {
        var file = FastFile("persistent", content, modified);
        string path;
        using (var firstCache = new MaterializedFileCache(cacheDirectory, capacityBytes: 4096))
        using (var materialized = await firstCache.MaterializeAsync(file))
        {
            path = materialized.LocalPath;
        }

        c.True("释放缓存实例保留完整落地文件", File.Exists(path));
        using var secondCache = new MaterializedFileCache(cacheDirectory, capacityBytes: 4096);
        using var restored = await secondCache.MaterializeAsync(file);
        c.Equal("新实例按同一内容键恢复原文件", path, restored.LocalPath);
        c.Equal("跨实例命中不重新打开源流", 1, file.OpenCount);
    }

    private static async Task VerifyMissingHitAsync(
        Checks c,
        string cacheDirectory,
        byte[] content,
        DateTimeOffset modified)
    {
        using var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 4096);
        var file = FastFile("missing", content, modified);
        string path;
        using (var materialized = await cache.MaterializeAsync(file)) path = materialized.LocalPath;
        File.Delete(path);

        using var restored = await cache.MaterializeAsync(file);
        c.Equal("命中文件被外部清理后重新打开源", 2, file.OpenCount);
        c.Bytes("外部清理后重新落地内容", content, File.ReadAllBytes(restored.LocalPath));
    }

    private static async Task VerifyPersistentLruAsync(Checks c, string cacheDirectory, DateTimeOffset modified)
    {
        var first = FastFile("persistent-lru-a", new byte[400], modified);
        var second = FastFile("persistent-lru-b", new byte[400], modified);
        string firstPath;
        string secondPath;
        using (var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 800))
        {
            using (var materialized = await cache.MaterializeAsync(first)) firstPath = materialized.LocalPath;
            using (var materialized = await cache.MaterializeAsync(second)) secondPath = materialized.LocalPath;
        }

        File.SetLastWriteTimeUtc(firstPath, modified.AddMinutes(-2).UtcDateTime);
        File.SetLastWriteTimeUtc(secondPath, modified.AddMinutes(-1).UtcDateTime);
        var third = FastFile("persistent-lru-c", new byte[400], modified);
        string thirdPath;
        using (var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 800))
        using (var materialized = await cache.MaterializeAsync(third)) thirdPath = materialized.LocalPath;

        c.True("跨实例容量账回收最旧文件", !File.Exists(firstPath), firstPath + " 仍存在");
        c.True("跨实例容量账保留较新文件", File.Exists(secondPath) && File.Exists(thirdPath),
            $"{secondPath} / {thirdPath}");
    }

    private static async Task VerifyLruAsync(Checks c, string cacheDirectory, DateTimeOffset modified)
    {
        using var cache = new MaterializedFileCache(cacheDirectory, capacityBytes: 800);
        var first = FastFile("lru-a", new byte[400], modified);
        var second = FastFile("lru-b", new byte[400], modified);
        var third = FastFile("lru-c", new byte[400], modified);

        string firstPath;
        using (var materialized = await cache.MaterializeAsync(first)) firstPath = materialized.LocalPath;
        string secondPath;
        using (var materialized = await cache.MaterializeAsync(second)) secondPath = materialized.LocalPath;
        string thirdPath;
        using (var materialized = await cache.MaterializeAsync(third)) thirdPath = materialized.LocalPath;

        c.True("超出容量后回收最久未用文件", !File.Exists(firstPath), firstPath + " 仍存在");
        c.True("较新文件保留", File.Exists(secondPath) && File.Exists(thirdPath),
            $"{secondPath} / {thirdPath}");

        using (var hit = await cache.MaterializeAsync(second))
        {
            c.Equal("容量回收后仍可命中保留项", secondPath, hit.LocalPath);
        }
    }

    private static FakeFileRef FastFile(string id, byte[] content, DateTimeOffset modified)
        => new(id, content.Length, modified,
            _ => Task.FromResult<Stream>(new MemoryStream(content, writable: false)));

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(10);
        }

        return true;
    }

    private sealed class FakeFileRef : IFileRef
    {
        private readonly Func<CancellationToken, Task<Stream>> _open;
        private readonly long _size;
        private readonly DateTimeOffset _modified;
        private int _openCount;

        public FakeFileRef(
            string id,
            long size,
            DateTimeOffset modified,
            Func<CancellationToken, Task<Stream>> open)
        {
            StorageId = StorageItemId.FromProvider("fake", id);
            _size = size;
            _modified = modified;
            _open = open;
        }

        public string Name => "fake.jpg";

        public Uri Path => new($"fake://{StorageId.Value}");

        public StorageItemId StorageId { get; }

        public StorageCapabilities Capabilities => default;

        public StorageProfile Profile => StorageProfile.RemoteProtocol;

        public string? TryGetLocalPath() => null;

        public int OpenCount => Volatile.Read(ref _openCount);

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openCount);
            return _open(cancellationToken);
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new StorageItemBasicProperties((ulong)_size, _modified));
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }

    private sealed class SeekTrackingMemoryStream(byte[] content) : MemoryStream(content, writable: false)
    {
        public long LastSeekPosition { get; private set; } = -1;

        public override long Position
        {
            get => base.Position;
            set
            {
                LastSeekPosition = value;
                base.Position = value;
            }
        }
    }

    /// <summary>每读取一个字节等待一小段：用于在临时文件已建立后触发取消。</summary>
    private sealed class SlowStream : Stream
    {
        private readonly byte[] _content;
        private readonly int _delayMilliseconds;
        private int _position;

        public SlowStream(byte[] content, int delayMilliseconds)
        {
            _content = content;
            _delayMilliseconds = delayMilliseconds;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _content.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None)
                .AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position >= _content.Length || buffer.IsEmpty) return 0;
            await Task.Delay(_delayMilliseconds, cancellationToken).ConfigureAwait(false);
            var count = Math.Min(1, buffer.Length);
            _content.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
