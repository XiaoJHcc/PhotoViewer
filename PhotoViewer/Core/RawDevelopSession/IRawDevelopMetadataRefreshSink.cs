using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.RawDevelopSession;

/// <summary>
/// sidecar 物理保存成功后的外部元数据刷新端口（由上层工作区/宿主实现）。
/// 传入本次写回涉及的 RAW 与其 sidecar 的 <see cref="StorageItemId"/>，用于推进来源索引与代际刷新。
/// </summary>
public interface IRawDevelopMetadataRefreshSink
{
    Task RefreshAfterSidecarWriteAsync(IReadOnlyList<StorageItemId> storageIds, CancellationToken cancellationToken = default);
}
