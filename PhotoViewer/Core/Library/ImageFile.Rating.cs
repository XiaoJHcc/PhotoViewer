using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.Core.Library;

public partial class ImageFile
{
    private XmpRatingSnapshot _rating = XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
    private XmpRatingSnapshot? _databaseRating;
    private IReadOnlyList<RatingSourceState> _ratingSources = Array.Empty<RatingSourceState>();

    /// <summary>
    /// 连续索引变化下的有界重试：每次读取前捕获版本，读取后版本变化则重试；
    /// 一旦发生过变化，重试结果也可能是失效后的残缺集合，最终改为逐文件读取磁盘真值。
    /// 返回值附带结果定格时观察到的索引版本，供调用方在写回前复核读取返回后的再次变化。
    /// </summary>
    private async Task<(XmpRatingSnapshot Embedded, IReadOnlyList<RatingSourceState> Sources, long IndexVersion)>
        ReadRatingSourcesWithIndexGuardAsync(
            RatingSidecarIndex? index,
            bool throwOnStorageFailure,
            CancellationToken cancellationToken)
    {
        bool sawChange = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            long version = index?.Version ?? 0;
            var result = await ExifLoader.LoadRatingSourcesAsync(
                File, index, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
            long finalVersion = index?.Version ?? 0;
            if (index == null || finalVersion == version)
            {
                // 索引从未变化时才可信；一旦变化过，重试结果也可能是失效/缺失后的残缺集合。
                if (!sawChange) return (result.Embedded, result.Sources, finalVersion);
                break;
            }

            sawChange = true;
            cancellationToken.ThrowIfCancellationRequested();
        }

        // 索引发生过变化，不再可信：逐文件核实来源真值。
        var fallback = await ExifLoader.LoadRatingSourcesAsync(
            File, sidecarIndex: null, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
        return (fallback.Embedded, fallback.Sources, index?.Version ?? 0);
    }

    /// <summary>保留完整 EXIF 的其余字段，只按当前磁盘真值覆盖评分来源。</summary>
    private async Task RefreshExifRatingSourcesAsync(
        ExifData exifData,
        RatingSidecarIndex? index,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        var (embedded, sources, _) = await ReadRatingSourcesWithIndexGuardAsync(
            index, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
        exifData.EmbeddedRating = embedded;
        exifData.RatingState = embedded.State;
        exifData.Rating = embedded.ValueOrNull;
        exifData.RatingSources = sources.ToList();
    }

    /// <summary>
    /// 仅加载星级信息（用于快速筛选，不加载其他 EXIF 数据）。
    /// 内嵌与已存在的 sidecar 各自作为独立来源读取；sidecar 不遮蔽内嵌。
    /// </summary>
    /// <param name="cancellationToken">取消令牌：打开被后发请求取代时停止读取，且不写入旧结果。</param>
    /// <param name="sidecarIndex">文件夹枚举得到的 sidecar 索引；避免逐个文件做目录查找。</param>
    public async Task LoadRatingOnlyAsync(
        CancellationToken cancellationToken = default,
        RatingSidecarIndex? sidecarIndex = null)
    {
        // 如果已经有完整的EXIF数据，直接返回
        if (IsExifLoaded && ExifData != null) return;

        // 如果正在加载完整EXIF数据，等待完成
        if (IsExifLoading) return;

        var version = Volatile.Read(ref _metadataVersion);
        var index = sidecarIndex ?? RatingSidecarIndex;
        try
        {
            // 快速打开阶段一先补齐已观察修订：后续评分写前保护的基线不依赖阶段二/三完成。
            await EnsureObservedContentRevisionAsync(version, cancellationToken).ConfigureAwait(false);
            var (embedded, sources, readIndexVersion) = await Task.Run(
                () => ReadRatingSourcesWithIndexGuardAsync(
                    index, FolderAccessToken.CanBeCanceled, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            // 读取期间已被取消：不写入本次会话的旧结果。
            cancellationToken.ThrowIfCancellationRequested();

            // 期间已有刷新或评分写入接管：旧的来源结果（含已删除的 sidecar）不得写回。
            if (!IsCurrentMetadataVersion(version)) return;

            // 写回临界区再复核 sidecar 索引版本：读取返回后又被外部推进时丢弃旧快照。
            // 只写字段而不触发 RaisePropertyChanged，调用方在全部加载完成后统一在 UI 线程批量通知。
            ApplyRatingSnapshotIfCurrent(embedded, sources, index, readIndexVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load rating ({Name})", Name);
        }
    }

    /// <summary>
    /// 若尚未观察内容修订则读取基本属性并回填（优先复用枚举快照，避免额外 I/O）；
    /// 属性探测失败不影响评分读取，只记日志。
    /// </summary>
    private async Task EnsureObservedContentRevisionAsync(int version, CancellationToken cancellationToken)
    {
        if (ObservedContentRevision != null) return;
        try
        {
            StorageItemBasicProperties properties;
            if (File.TryGetEnumeratedBasicProperties() is { } enumerated)
                properties = enumerated;
            else
                properties = await File.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (properties.Exists && IsCurrentMetadataVersion(version))
                SetObservedContentRevision(properties.Revision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load basic properties for revision ({Name})", Name);
        }
    }

    /// <summary>静默写入合并读取结果；通知由调用方在批处理完成后统一触发。</summary>
    private void ApplySummary(PhotoSummaryMetadata summary)
    {
        Volatile.Write(ref _captureDateBinary, summary.CaptureDate?.ToBinary() ?? 0);
        if (summary.Identity is { } identity)
        {
            Identity = Identity is { HasValidCaptureIdentity: true } existing
                ? PhotoIdentityProbe.Enrich(existing, identity)
                : identity;
        }
        ApplyRatingCore(summary.Embedded, summary.Sources);
    }

    /// <summary>
    /// 写入或补偿后用磁盘真值更新本文件的全部评分来源。
    /// 同时推进元数据世代：更早开始的在途 EXIF/来源读取完成后一律丢弃，不得覆盖或复活旧 sidecar。
    /// </summary>
    public void ApplyRatingSources(IReadOnlyList<RatingSourceState> sources)
    {
        ApplyRatingSourcesSilently(sources);
        NotifyRatingSourcesChanged();
    }

    internal void ApplyRatingSourcesSilently(IReadOnlyList<RatingSourceState> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        Interlocked.Increment(ref _metadataVersion);
        var embedded = sources.FirstOrDefault(source => source.Source == XmpRatingSource.Embedded)?.Snapshot
            ?? sources.FirstOrDefault(source => source.Source == XmpRatingSource.Protocol)?.Snapshot
            ?? XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
        ApplyRatingCore(embedded, sources);
    }

    /// <summary>
    /// 应用 <c>library.db</c> 的星级快照；null 表示该照片未入库或数据库关闭，绝不以 0 冒充。
    /// 只改数据库来源，不触碰磁盘/协议来源；调用方负责在成组更新后统一通知与刷新。
    /// </summary>
    /// <param name="snapshot">数据库来源快照；null 表示清除内存中的数据库来源。</param>
    /// <param name="notify">是否立即发布评分相关属性通知。</param>
    internal void ApplyDatabaseRating(XmpRatingSnapshot? snapshot, bool notify = true)
    {
        if (snapshot is { } value && value.Source != XmpRatingSource.Database)
            snapshot = value with { Source = XmpRatingSource.Database };

        if (_databaseRating == snapshot) return;
        _databaseRating = snapshot;
        if (!notify) return;

        this.RaisePropertyChanged(nameof(Rating));
        this.RaisePropertyChanged(nameof(RatingState));
        this.RaisePropertyChanged(nameof(RatingSources));
        this.RaisePropertyChanged(nameof(HasRatingConflict));
    }

    /// <summary>把写回/读取路径解析到的身份探针回填到对象，供后续数据库来源查询复用。</summary>
    internal void ApplyIdentityProbe(PhotoIdentityProbe identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Identity = identity;
        if (_exifData != null) _exifData.Identity = identity;
    }

    internal void NotifyRatingSourcesChanged()
    {
        this.RaisePropertyChanged(nameof(Rating));
        this.RaisePropertyChanged(nameof(RatingState));
        this.RaisePropertyChanged(nameof(RatingSources));
        this.RaisePropertyChanged(nameof(HasRatingConflict));
    }

    /// <summary>
    /// 仅更新当前对象的内存星级缓存（内嵌来源），避免在文件已写入后仍使用旧的运行期星级参与筛选。
    /// </summary>
    /// <param name="rating">新的星级：0~5；-1 表示拒绝。</param>
    public void UpdateCachedRating(int rating)
    {
        Interlocked.Increment(ref _metadataVersion);
        var snapshot = rating == -1
            ? new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Embedded)
            : new XmpRatingSnapshot(XmpRatingState.Rated, rating, XmpRatingSource.Embedded);
        ApplyRatingCore(snapshot, [new RatingSourceState(XmpRatingSource.Embedded, File, snapshot)]);
        this.RaisePropertyChanged(nameof(Rating));
        this.RaisePropertyChanged(nameof(RatingState));
        this.RaisePropertyChanged(nameof(RatingSources));
        this.RaisePropertyChanged(nameof(HasRatingConflict));
    }

    /// <summary>
    /// 星级（按 RATING-01 的展示口径：未分组时取本文件内嵌/协议值，分组时取组展示值；
    /// -1 表示已拒绝；缺失/无效/冲突按 0 呈现）。
    /// </summary>
    public int Rating => Group?.DisplayRatingSnapshot.NumericValue ?? _rating.NumericValue;

    /// <summary>内嵌/协议来源的完整状态；Missing 与 Rated 0 由此区分，不与数值混同。</summary>
    public XmpRatingState RatingState => Group?.DisplayRatingSnapshot.State ?? _rating.State;

    /// <summary>
    /// <c>library.db</c> 中按确定性拍摄身份关联的星级快照；未入库或数据库关闭时为 null。
    /// 与磁盘/协议来源相互独立，不覆盖 <see cref="RatingSources"/>。
    /// </summary>
    public XmpRatingSnapshot? DatabaseRating => _databaseRating;

    /// <summary>本文件内嵌或协议来源的快照（不含 sidecar 与数据库）。</summary>
    internal XmpRatingSnapshot EmbeddedRatingSnapshot => _rating;

    /// <summary>全部实际磁盘/协议评分来源（内嵌 + 已存在的 sidecar + 协议源），供详情按来源展示。</summary>
    public IReadOnlyList<RatingSourceState> RatingSources => _ratingSources;

    /// <summary>
    /// 写回前复核评分来源快照：读取结果定格后 sidecar 索引又推进时，旧来源集合与当前状态不一致，直接丢弃。
    /// </summary>
    internal void ApplyRatingSnapshotIfCurrent(
        XmpRatingSnapshot embedded,
        IReadOnlyList<RatingSourceState> sources,
        RatingSidecarIndex? index,
        long readVersion)
    {
        if (!IsRatingSnapshotCurrent(index, readVersion)) return;
        ApplyRatingCore(embedded, sources);
    }

    private static bool IsRatingSnapshotCurrent(RatingSidecarIndex? index, long readVersion)
        => index is null || index.Version == readVersion;

    private void ApplyRatingCore(XmpRatingSnapshot embedded, IReadOnlyList<RatingSourceState> sources)
    {
        _rating = embedded;
        _ratingSources = sources;
        if (_exifData == null)
        {
            _exifData = new ExifData
            {
                FilePath = File.StorageId.Value,
            };
        }

        _exifData.EmbeddedRating = embedded;
        _exifData.RatingState = embedded.State;
        _exifData.Rating = embedded.ValueOrNull;
        _exifData.RatingSources = sources.ToList();
    }

    private void AdoptRating(ExifData data)
    {
        if (data.EmbeddedRating is { } embedded)
        {
            _rating = embedded;
            _ratingSources = data.RatingSources.Count > 0
                ? data.RatingSources
                : [new RatingSourceState(XmpRatingSource.Embedded, File, embedded)];
            return;
        }

        // 兼容只写了数值的旧路径：null 视为缺失，-1 视为拒绝。
        var snapshot = data.Rating switch
        {
            null => XmpRatingSnapshot.Missing(XmpRatingSource.Embedded),
            -1 => new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Embedded),
            var value => new XmpRatingSnapshot(XmpRatingState.Rated, value, XmpRatingSource.Embedded),
        };
        _rating = snapshot;
        _ratingSources = data.RatingSources.Count > 0
            ? data.RatingSources
            : [new RatingSourceState(XmpRatingSource.Embedded, File, snapshot)];
        data.EmbeddedRating = snapshot;
        data.RatingState = snapshot.State;
    }
}
