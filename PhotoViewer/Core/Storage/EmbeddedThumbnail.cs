namespace PhotoViewer.Core.Storage;

/// <summary>内嵌缩略图用途：胶片栏列表图与主图顶替屏幕图。</summary>
public enum EmbeddedThumbnailTier
{
    ListThumb,
    QuickPreview,
}

/// <summary>可选能力：协议源直接提供内嵌缩略图流，避免为缩略图整文件下载。</summary>
public interface IEmbeddedThumbnailProvider
{
    /// <summary>打开指定档位的缩略图流；该档位不可用时返回 null。</summary>
    Task<Stream?> OpenThumbnailStreamAsync(
        EmbeddedThumbnailTier tier,
        CancellationToken cancellationToken = default);
}
