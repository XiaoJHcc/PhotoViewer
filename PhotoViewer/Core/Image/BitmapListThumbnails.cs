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
    /// <inheritdoc />
    public DecodedImage? TryGet(StorageItemId storageId)
        => BitmapLoader.TryGetCached(storageId.Value, ImageSizeClass.Thumb);

    /// <inheritdoc />
    public void Store(StorageItemId storageId, DecodedImage image)
        => BitmapLoader.StoreThumbnail(storageId.Value, image);

    /// <inheritdoc />
    public void Remove(StorageItemId storageId)
        => BitmapLoader.RemoveCached(storageId.Value, ImageSizeClass.Thumb);

    /// <inheritdoc />
    public Task<DecodedImage?> LoadAsync(IFileRef file, int shortSide, CancellationToken cancellationToken)
        => ThumbnailService.GetThumbnailAsync(file, shortSide, ct: cancellationToken);
}
