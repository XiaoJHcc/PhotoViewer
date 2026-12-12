using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Storage.IO;

/// <summary>
/// 元数据读取入口：慢速介质按 <see cref="StorageProfile.PreferBufferedHeaderRead"/> 包装
/// <see cref="BufferedHeaderStream"/>，其余直接返回底层流。
/// <para>底层流不可 Seek（部分 provider 流）时保持原流，避免为了缓存牺牲可读性。</para>
/// </summary>
public static class StorageMetadataStream
{
    public static async Task<Stream> OpenMetadataReadAsync(
        this IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var stream = await file.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        if (!file.Profile.PreferBufferedHeaderRead || !stream.CanSeek) return stream;

        try
        {
            return new BufferedHeaderStream(stream);
        }
        catch (Exception)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
