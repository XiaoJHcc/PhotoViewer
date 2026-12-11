using System.Collections.Concurrent;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 照片在打开会话内一次读取得到的评分来源身份。大小或修改时间不可得时不建立缓存条目，
/// 避免用无法复核的 sidecar 状态命中旧结果。
/// </summary>
internal readonly record struct CachedSidecar(
    StorageItemId StorageId,
    ulong Size,
    DateTimeOffset? Modified);

/// <summary>
/// 会话级跨目录的拍摄时间与评分内存缓存：按照片存储身份索引，
/// 命中前必须复核照片大小/修改时间与当前 sidecar 的存储身份、大小/修改时间。
/// 任一来源处于 <see cref="XmpRatingState.Unreadable"/> 的结果不缓存。
/// </summary>
/// <remarks>
/// 缓存只服务列表后台的合并首读；显式刷新与评分写回由文件源主动失效，
/// 因此同一照片在磁盘被外部修改后仍会在下一次读取时因大小/修改时间不符而自动失效。
/// </remarks>
internal sealed class SessionMetadataCache
{
    /// <summary>条目上限；超过后整体清空，避免长期打开大量目录时无界增长。</summary>
    private const int MaxEntries = 20000;

    private readonly ConcurrentDictionary<StorageItemId, Entry> _entries = new();

    /// <summary>按照片身份与当前 sidecar 状态查找可复用的摘要；不满足任一复核条件返回 null。</summary>
    internal async Task<PhotoSummaryMetadata?> TryGetAsync(
        IFileRef photo,
        ulong photoSize,
        DateTimeOffset photoModified,
        RatingSidecarIndex sidecarIndex,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(photo.StorageId, out var entry)) return null;
        if (entry.PhotoSize != photoSize || entry.PhotoModified != photoModified) return null;

        var sidecar = sidecarIndex.Find(photo.Name);
        if (sidecar == null)
            return entry.HasSidecar ? null : entry.Summary;

        if (!entry.HasSidecar || entry.SidecarId != sidecar.StorageId)
            return null;

        StorageItemBasicProperties properties;
        try
        {
            properties = await sidecar.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // sidecar 当前读不到：不能证明缓存仍然对应当前磁盘状态。
            return null;
        }

        if (!properties.Exists ||
            properties.Size != entry.SidecarSize ||
            properties.DateModified != entry.SidecarModified)
        {
            return null;
        }

        return entry.Summary;
    }

    /// <summary>
    /// 写入一次首读结果。<paramref name="sidecar"/> 必须来自读取之前的同一 sidecar 身份；
    /// 有 sidecar 但无法取得其大小/修改时间时放弃缓存，宁可不命中也不缓存不可复核的结果。
    /// </summary>
    internal void Store(
        IFileRef photo,
        ulong photoSize,
        DateTimeOffset photoModified,
        PhotoSummaryMetadata summary,
        CachedSidecar? sidecar)
    {
        if (summary.Embedded.State == XmpRatingState.Unreadable ||
            summary.Sources.Any(source => source.State == XmpRatingState.Unreadable))
        {
            return;
        }

        var entry = new Entry(
            photoSize,
            photoModified,
            sidecar.HasValue,
            sidecar?.StorageId,
            sidecar?.Size ?? 0,
            sidecar?.Modified,
            summary);
        _entries[photo.StorageId] = entry;
        if (_entries.Count > MaxEntries) _entries.Clear();
    }

    /// <summary>删除一张照片的缓存条目。</summary>
    internal void Invalidate(StorageItemId id) => _entries.TryRemove(id, out _);

    /// <summary>清空全部条目。</summary>
    internal void Clear() => _entries.Clear();

    private sealed record Entry(
        ulong PhotoSize,
        DateTimeOffset PhotoModified,
        bool HasSidecar,
        StorageItemId? SidecarId,
        ulong SidecarSize,
        DateTimeOffset? SidecarModified,
        PhotoSummaryMetadata Summary);
}
