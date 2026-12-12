using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 独立的 <c>.xmp</c> 文件（已存在的同名 sidecar 或用户直接打开的文件）作为评分来源。
/// 整个文件就是一个 XMP 包，偏移恒为 0；文件不存在或为空返回 null，绝不创建。
/// </summary>
public sealed class XmpFileContainerAdapter : IXmpContainerAdapter
{
    private const int MaxPacketBytes = 64 << 20;

    public async Task<XmpContainerPacket?> ReadCanonicalPacketAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var properties = await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists || properties.Size is null or 0) return null;
        if (properties.Size > MaxPacketBytes)
            throw new StorageException(
                StorageError.Unsupported,
                $"{file.Name} 的 .xmp 文件超过 {MaxPacketBytes / (1024 * 1024)}MB 上限，暂不支持写入");

        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream((int)properties.Size.Value);
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var data = buffer.ToArray();
        return data.Length == 0 ? null : new XmpContainerPacket(0, data.Length, data);
    }
}
