using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating;

/// <summary>
/// 评分协调器的分组来源：当前照片列表与同名合并/格式规则，组每次按当前设置重建（EXIF-04）。
/// 由 B3 组合根实现，B2 只消费。
/// </summary>
public interface IRatingGroupSource
{
    /// <summary>当前已提交目录的文件快照（单图模式为单张）。</summary>
    IReadOnlyList<ImageFile> Files { get; }

    /// <summary>同名（同组）合并开关。</summary>
    bool SameNameAsOnePhoto { get; }

    /// <summary>当前生效的格式规则。</summary>
    IReadOnlyList<PhotoFormatRule> Formats { get; }

    /// <summary>星级数据库策略来源：组对象每次读取当前值，不固化构造期快照。</summary>
    IRatingPolicySource Policy { get; }
}

/// <summary>
/// 评分协调器的文件源上下文：目录可用性、sidecar 索引与会话缓存失效。
/// 由 B3 组合根实现，B2 只消费。
/// </summary>
public interface IRatingSourceContext
{
    /// <summary>当前目录是否已判定不可访问（STATE-05）：不可访问时评分请求直接取消。</summary>
    bool IsSourceUnavailable { get; }

    /// <summary>当前已提交目录；单图模式为 null。</summary>
    IFolderRef? CurrentFolder { get; }

    /// <summary>当前已提交会话的 sidecar 索引；未枚举完成时为 null。</summary>
    RatingSidecarIndex? SidecarIndex { get; }

    /// <summary>失效给定照片的会话级元数据缓存，确保下一次读取看到磁盘真值。</summary>
    void InvalidateMetadataCache(IEnumerable<StorageItemId> ids);

    /// <summary>复核当前目录可访问性（评分失败后按磁盘真值刷新前的准入）。</summary>
    Task CheckCurrentFolderAccessAsync();
}

/// <summary>评分协调器读取的当前生效设置（每次事务读取，不用构造期快照）。</summary>
public interface IRatingSettings
{
    bool SafeSetRating { get; }

    bool DatabaseEnabled { get; }

    Settings.RatingDatabaseWriteMode DatabaseWriteMode { get; }
}

/// <summary>
/// 评分结果落地的界面投影：控制栏 EXIF 摘要与文件栏筛选刷新。
/// 由 B3 组合根实现，B2 只回调，不持有视图类型。
/// </summary>
public interface IRatingProjectionSink
{
    /// <summary>在 UI 线程刷新评分相关的展示投影（控制栏 EXIF 摘要与文件栏筛选）。</summary>
    void RefreshRatingProjection();
}
