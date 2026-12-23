namespace PhotoViewer.Core.Storage;

/// <summary>介质档位：描述访问代价的量级，与 <see cref="StorageCapabilities"/> 的「能不能做」正交。</summary>
public enum StorageAccessTier
{
    /// <summary>本机内置 SSD / 高速卷。</summary>
    LocalFast,

    /// <summary>USB MSC、SD 读卡器、Android SAF 外置存储。</summary>
    RemovableUsb,

    /// <summary>系统挂载的 SMB / NFS / NAS 共享。</summary>
    NetworkFile,

    /// <summary>PTP/IP、USB-PTP 等整文件拉取代价极高的协议源。</summary>
    RemoteProtocol,
}

/// <summary>
/// 存储访问画像：并发边界、预取深度、元数据读取方式与探活节奏。
/// <para><see cref="DecodeParallelism"/>、<see cref="AlongsideP0Depth"/> 与 <see cref="MaxPrefetchRadius"/>
/// 为 null 表示不额外限制（沿用当前性能模式推导值）。</para>
/// <para>画像在建立引用时由平台卷探测一次，枚举子项继承父目录画像。</para>
/// </summary>
public readonly record struct StorageProfile(
    StorageAccessTier Tier,
    int MetadataParallelism,
    int? DecodeParallelism,
    int? AlongsideP0Depth,
    int? MaxPrefetchRadius,
    bool PreferBufferedHeaderRead,
    bool AllowFullScanMetadata,
    TimeSpan HealthCheckInterval,
    TimeSpan RevisionTimeTolerance)
{
    /// <summary>本机高速卷：全并发扫描、按性能模式预取、精确时间戳比对。</summary>
    public static StorageProfile LocalFast { get; } = new(
        StorageAccessTier.LocalFast,
        MetadataParallelism: 8,
        DecodeParallelism: null,
        AlongsideP0Depth: null,
        MaxPrefetchRadius: null,
        PreferBufferedHeaderRead: false,
        AllowFullScanMetadata: true,
        HealthCheckInterval: TimeSpan.FromSeconds(3),
        RevisionTimeTolerance: TimeSpan.Zero);

    /// <summary>USB / SD：收口并发并放大时间戳容差，优先头部顺序预读。</summary>
    public static StorageProfile RemovableUsb { get; } = new(
        StorageAccessTier.RemovableUsb,
        MetadataParallelism: 2,
        DecodeParallelism: 1,
        AlongsideP0Depth: 1,
        MaxPrefetchRadius: 3,
        PreferBufferedHeaderRead: true,
        AllowFullScanMetadata: true,
        HealthCheckInterval: TimeSpan.FromSeconds(5),
        RevisionTimeTolerance: TimeSpan.FromSeconds(2));

    /// <summary>系统挂载网络盘：低并发、短预取半径、更慢的探活。</summary>
    public static StorageProfile NetworkFile { get; } = new(
        StorageAccessTier.NetworkFile,
        MetadataParallelism: 3,
        DecodeParallelism: 1,
        AlongsideP0Depth: 1,
        MaxPrefetchRadius: 3,
        PreferBufferedHeaderRead: true,
        AllowFullScanMetadata: true,
        HealthCheckInterval: TimeSpan.FromSeconds(12),
        RevisionTimeTolerance: TimeSpan.FromSeconds(2));

    /// <summary>协议源：只允许按需读取，禁止全目录扫流与沿 P0 预取。</summary>
    public static StorageProfile RemoteProtocol { get; } = new(
        StorageAccessTier.RemoteProtocol,
        MetadataParallelism: 1,
        DecodeParallelism: 1,
        AlongsideP0Depth: 0,
        MaxPrefetchRadius: 0,
        PreferBufferedHeaderRead: false,
        AllowFullScanMetadata: false,
        HealthCheckInterval: TimeSpan.Zero,
        RevisionTimeTolerance: TimeSpan.Zero);

    /// <summary>按档位取基线画像；未知档位按本机高速卷处理。</summary>
    public static StorageProfile DefaultFor(StorageAccessTier tier) => tier switch
    {
        StorageAccessTier.RemovableUsb => RemovableUsb,
        StorageAccessTier.NetworkFile => NetworkFile,
        StorageAccessTier.RemoteProtocol => RemoteProtocol,
        _ => LocalFast,
    };
}
