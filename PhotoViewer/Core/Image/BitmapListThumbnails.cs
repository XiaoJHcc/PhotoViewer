using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 列表缩略图端口的缓存实现：缩略图落在 <see cref="BitmapLoader"/> 统一 LRU 的 Thumb 档，
/// 解码走 <see cref="ThumbnailService"/>。领域实体（<see cref="ImageFile"/>）经
/// <see cref="IListThumbnailAccess"/> 只读视图消费，不回指本命名空间。
/// </summary>
public sealed class BitmapListThumbnails : IListThumbnailAccess
{
    /// <summary>解码开始时捕获的存储身份、像素代际与跟踪句柄：写入时拒绝旧代际回填并在交接后释放跟踪。</summary>
    private sealed class DecodedEpoch
    {
        public required StorageItemId StorageId { get; init; }
        public required long Epoch { get; init; }
        public required StorageTrackingToken Tracking { get; init; }

        public void ReleaseTracking() => Tracking.ReleaseOnce();
    }

    /// <summary>跨异步交接保存的存储跟踪引用；仅释放一次，被丢弃的缩略图由终结器兜底释放。</summary>
    private sealed class StorageTrackingToken
    {
        private string? _filePath;

        public StorageTrackingToken(string filePath) => _filePath = filePath;

        public void ReleaseOnce()
        {
            var path = Interlocked.Exchange(ref _filePath, null);
            if (path != null) BitmapLoader.ReleaseStorageTracking(path);
        }

        ~StorageTrackingToken() => ReleaseOnce();
    }

    private static readonly ConditionalWeakTable<DecodedImage, DecodedEpoch> DecodedEpochs = new();
    private static readonly object DecodedEpochsGate = new();

    /// <inheritdoc />
    public DecodedImage? TryGet(StorageItemId storageId)
        => BitmapLoader.TryGetCached(storageId.Value, ImageSizeClass.Thumb);

    /// <inheritdoc />
    public void Store(StorageItemId storageId, DecodedImage image)
    {
        DecodedEpoch? decoded = null;
        lock (DecodedEpochsGate)
        {
            if (DecodedEpochs.TryGetValue(image, out var stamp))
            {
                decoded = stamp;
                DecodedEpochs.Remove(image);
            }
        }
        try
        {
            if (decoded != null && decoded.StorageId == storageId)
                BitmapLoader.StoreThumbnail(storageId.Value, image, decoded.Epoch);
            else
                BitmapLoader.StoreThumbnail(storageId.Value, image);
        }
        finally
        {
            decoded?.ReleaseTracking();
        }
    }

    /// <inheritdoc />
    public void Remove(StorageItemId storageId)
        => BitmapLoader.RemoveCached(storageId.Value, ImageSizeClass.Thumb);

    /// <inheritdoc />
    public async Task<DecodedImage?> LoadAsync(IFileRef file, int shortSide, CancellationToken cancellationToken)
    {
        var filePath = file.StorageId.Value;
        BitmapLoader.AcquireStorageTracking(filePath);
        bool handedOff = false;
        try
        {
            long epoch = BitmapLoader.GetStorageEpoch(filePath);
            var image = await ThumbnailService.GetThumbnailAsync(file, shortSide, ct: cancellationToken)
                .ConfigureAwait(false);
            if (image != null)
            {
                var tracking = new StorageTrackingToken(filePath);
                lock (DecodedEpochsGate)
                {
                    DecodedEpochs.Remove(image);
                    DecodedEpochs.Add(image, new DecodedEpoch
                    {
                        StorageId = file.StorageId,
                        Epoch = epoch,
                        Tracking = tracking,
                    });
                }
                handedOff = true;
            }
            return image;
        }
        finally
        {
            if (!handedOff) BitmapLoader.ReleaseStorageTracking(filePath);
        }
    }
}
