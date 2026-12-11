using System.Threading.Tasks;
using System.Threading;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Library;

/// <summary>
/// 列表缩略图端口：缩略图缓存的查询、写入、移出与异步解码由 B2 <c>Core.Image</c> 实现，
/// 在构造列表项时注入。领域实体只经该端口访问缓存与解码能力，不直接引用它们，
/// 因此 <c>Core.Image</c> → <c>Core.Library</c> 保持单向。
/// 未注入时列表项没有缩略图能力（缩略图缓存与解码不参与领域实体自身的状态）。
/// </summary>
public interface IListThumbnailAccess
{
    /// <summary>查询列表缩略图缓存；未命中返回 null，不触发解码。</summary>
    /// <param name="storageId">文件的存储身份。</param>
    DecodedImage? TryGet(StorageItemId storageId);

    /// <summary>把已解码的列表缩略图写入缓存（淘汰与释放归缓存所有）。</summary>
    /// <param name="storageId">文件的存储身份。</param>
    /// <param name="image">已解码的缩略图，所有权移交缓存。</param>
    void Store(StorageItemId storageId, DecodedImage image);

    /// <summary>移除缓存中的列表缩略图（不存在时空操作）。</summary>
    /// <param name="storageId">文件的存储身份。</param>
    void Remove(StorageItemId storageId);

    /// <summary>解码列表缩略图；取消时抛 <see cref="System.OperationCanceledException"/>。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="shortSide">目标短边像素。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<DecodedImage?> LoadAsync(IFileRef file, int shortSide, CancellationToken cancellationToken);
}
