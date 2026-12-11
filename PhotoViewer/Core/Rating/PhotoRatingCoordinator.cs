using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating;

/// <summary>
/// 全来源评分协调器（B2）：主屏评分的持久化与事务状态机。
/// 承接请求序号与 latest-wins 取代、组级 <c>library.db</c> 写闸、错误聚合、写后按磁盘真值刷新、
/// <c>features.db</c> 评分快照同步与 <c>library.db</c> 只读来源补齐；磁盘写入经 <see cref="RatingService"/>，
/// 不可取消写盘区间与 <see cref="DiskWriteTracker"/> 语义保持不变。
/// 只向下依赖数据库/照片实体/EXIF/设置/存储，不引用 AI 与界面层；界面投影通过 <see cref="IRatingProjectionSink"/> 回调。
/// </summary>
public sealed class PhotoRatingCoordinator : IDisposable
{
    private static readonly ILogger Log = AppLog.For<PhotoRatingCoordinator>();

    private readonly IRatingGroupSource _groups;
    private readonly IRatingSourceContext _sources;
    private readonly IRatingSettings _settings;
    private readonly IRatingProjectionSink _projection;
    private readonly RatingService _ratingService = new();

    private readonly object _ratingRefreshLock = new();
    private readonly Dictionary<StorageItemId, long> _ratingRefreshVersions = new();
    private long _ratingRefreshSequence;
    private readonly object _databaseRatingGate = new();
    private readonly HashSet<StorageItemId> _databaseRatingQueried = new();
    private readonly Dictionary<StorageItemId, Task<bool>> _databaseRatingInFlight = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _databaseWriteGates = new(StringComparer.Ordinal);
    private CancellationTokenSource? _databaseRatingBackfillCts;
    private long _databaseRatingGeneration;
    private bool _databaseRatingEnabled;
    private bool _disposed;

    public PhotoRatingCoordinator(
        IRatingGroupSource groups,
        IRatingSourceContext sources,
        IRatingSettings settings,
        IRatingProjectionSink projection)
    {
        _groups = groups ?? throw new ArgumentNullException(nameof(groups));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _projection = projection ?? throw new ArgumentNullException(nameof(projection));
        _databaseRatingEnabled = IsDatabaseRatingAvailable;
    }

    /// <summary>最近一次评分写回的错误原因；新的请求开始时清空。</summary>
    public string? LastRatingWriteError { get; private set; }

    /// <summary>最近一次评分写回的结果；新的请求开始时清空。</summary>
    public RatingWriteOutcome? LastRatingWriteOutcome { get; private set; }

    /// <summary>产品运行入口实际可用的星级数据库能力；设置关闭或策略未开放时一律走纯文件路径。</summary>
    public bool IsDatabaseRatingAvailable
        => FeatureExposurePolicy.IsRatingDatabaseAvailable && _settings.DatabaseEnabled;

    /// <summary>星级写回文件失败时触发（UI 线程）；参数为原照片与本次请求的星级。</summary>
    public event Action<ImageFile, int>? RatingWriteFailed;

    /// <summary>星级写回失败的详细事件（UI 线程）：携带本次结果、原因与是否 Partial。</summary>
    public event Action<RatingWriteFailure>? RatingWriteFailedDetailed;

    /// <summary>星级写入成功但未改动原文件、或文件写入成功却未能同步数据库时的非阻塞提示。</summary>
    public event Action<string>? RatingNotice;

    /// <summary>按当前设置解析照片所属的评分组（同名合并在内）。</summary>
    public PhotoGroup ResolveGroup(ImageFile file)
    {
        if (file.Group != null) return file.Group;
        var formats = _groups.Formats.ToArray();
        var policy = _groups.Policy;
        return PhotoGroupMap.Build(
                _groups.Files,
                _groups.SameNameAsOnePhoto,
                formats,
                policy)
            .GroupFor(file)
            ?? PhotoGroupMap.Build(
                [file],
                false,
                formats,
                policy)
            .GroupFor(file)!;
    }

    /// <summary>
    /// 设置图片星级：统一写入组内全部实际来源（各文件内嵌 + 已存在的同名 sidecar）。
    /// 只有整组写入/验证成功（或同值无需写入）才同步数据库；成功后不清空 EXIF。
    /// </summary>
    public async Task<RatingWriteOutcome?> SetRatingAsync(ImageFile? file, int rating)
    {
        if (file == null) return null;
        if (_sources.IsSourceUnavailable || file.FolderAccessToken.IsCancellationRequested)
            return RatingWriteOutcome.Canceled;
        var ratingSw = Stopwatch.StartNew();
        Log.LogDebug($"[Rating] === BEGIN SetRating({file.Name}, {rating}) ===");
        LastRatingWriteError = null;
        LastRatingWriteOutcome = null;
        var persisted = false;
        PhotoGroup? group = null;
        long sequence = 0;
        try
        {
            group = ResolveGroup(file);
            // 写入期间可能切换目录并重新命中会话缓存：先失效，写后按真值再失效一次。
            _sources.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
            lock (_ratingRefreshLock)
            {
                if (_disposed) return null;
                sequence = ++_ratingRefreshSequence;
                foreach (var member in group.Files) _ratingRefreshVersions[member.File.StorageId] = sequence;
            }
            var storageToken = file.FolderAccessToken;
            var origin = ResolveRatingOrigin(group);

            // 仅写数据库，或组内文件来源全部只读：绝不触碰磁盘原文件。
            if (IsDatabaseRatingAvailable &&
                (_settings.DatabaseWriteMode == RatingDatabaseWriteMode.DatabaseOnly ||
                 group.IsReadOnlySourceGroup))
            {
                var databaseOnly = await SetRatingDatabaseOnlyAsync(
                    file, group, rating, sequence, origin, storageToken).ConfigureAwait(false);
                persisted = databaseOnly.Persisted;
                return databaseOnly.Outcome;
            }

            var result = await _ratingService.SetRatingAsync(group, rating, _settings.SafeSetRating,
                cancellationToken: storageToken);
            LastRatingWriteOutcome = result.Outcome;
            if (result.Outcome is RatingWriteOutcome.Superseded) return result.Outcome;

            if (result.IsApplied)
            {
                persisted = true;
                var databaseSynced = !IsDatabaseRatingAvailable;
                XmpRatingSnapshot? databaseSnapshot = null;
                string? databaseReason = null;
                if (IsDatabaseRatingAvailable)
                {
                    var (_, syncedSnapshot, syncedReason) = await WriteDatabaseRatingSerializedAsync(
                        group, rating, sequence, origin, storageToken, dropIfSuperseded: false).ConfigureAwait(false);
                    databaseSnapshot = syncedSnapshot;
                    databaseReason = syncedReason;
                    databaseSynced = databaseSnapshot is not null;
                }

                if (await PublishRatingsAsync(
                        group,
                        sequence,
                        result.VerifiedSources!,
                        databaseSnapshot,
                        IsDatabaseRatingAvailable && databaseSynced))
                {
                    _ = SyncRatingToDatabaseAsync(group.Representative, rating);
                }

                if (IsDatabaseRatingAvailable && !databaseSynced)
                {
                    await RaiseRatingNoticeAsync(
                        StatusMessages.RatingDatabaseSyncFailed(group.Representative.Name, databaseReason))
                        .ConfigureAwait(false);
                }

                return result.Outcome;
            }

            LastRatingWriteError = result.FailureReason;
            if (result.Outcome is RatingWriteOutcome.Canceled) return result.Outcome;

            // 文件格式不支持或无 canonical XMP 包：回退为仅写入星级数据库。
            var failureReason = result.FailureReason;
            if (IsDatabaseRatingAvailable && result.IsUnsupportedOnlyFailure)
            {
                var (fallbackOutcome, snapshot, reason) = await WriteDatabaseRatingSerializedAsync(
                    group, rating, sequence, origin, storageToken).ConfigureAwait(false);
                if (fallbackOutcome == RatingWriteOutcome.Superseded)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Superseded;
                    return RatingWriteOutcome.Superseded;
                }
                if (fallbackOutcome == RatingWriteOutcome.Canceled)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Canceled;
                    return RatingWriteOutcome.Canceled;
                }
                if (snapshot is { } appliedSnapshot)
                {
                    persisted = true;
                    await PublishDatabaseRatingAsync(group, appliedSnapshot, sequence).ConfigureAwait(false);
                    LastRatingWriteOutcome = RatingWriteOutcome.Applied;
                    _ = SyncRatingToDatabaseAsync(group.Representative, rating);
                    await RaiseRatingNoticeAsync(Strings.Status.RatingFallbackToDatabaseOnly)
                        .ConfigureAwait(false);
                    return RatingWriteOutcome.Applied;
                }

                failureReason = CombineFailure(failureReason, reason ?? Strings.Reason.Unknown);
            }

            LastRatingWriteError = failureReason;
            if (!storageToken.IsCancellationRequested)
            {
                await UiDispatcher.InvokeAsync(_sources.CheckCurrentFolderAccessAsync).Unwrap().ConfigureAwait(false);
                if (!storageToken.IsCancellationRequested)
                    await RefreshRatingsFromDiskAsync(group, sequence, storageToken);
            }
            await ReportRatingFailureAsync(
                file, rating, result.Outcome, failureReason,
                result.Outcome == RatingWriteOutcome.Partial).ConfigureAwait(false);
            return result.Outcome;
        }
        catch (Exception ex)
        {
            LastRatingWriteError = StatusMessages.ReasonFor(ex);
            Log.LogWarning(ex, "Error setting rating for {FileName}", file.Name);
            if (!persisted)
            {
                await ReportRatingFailureAsync(file, rating, null, LastRatingWriteError, isPartial: false)
                    .ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            if (group is not null && sequence != 0)
            {
                lock (_ratingRefreshLock)
                {
                    foreach (var member in group.Files)
                        if (_ratingRefreshVersions.TryGetValue(member.File.StorageId, out var current) && current == sequence)
                            _ratingRefreshVersions.Remove(member.File.StorageId);
                }
            }
            Log.LogDebug($"[Rating] === END SetRating({file.Name}): Total {ratingSw.ElapsedMilliseconds}ms ===");
        }
    }

    /// <summary>
    /// 仅写入星级数据库（仅写库模式，或组内文件来源全部只读）：不碰磁盘原文件。
    /// 同组写入串行并按请求代际执行 latest-wins，避免快速连按导致 SQLite 乱序覆盖；
    /// 身份不可识别/歧义时不写库，按原有失败通道报告具体原因。
    /// </summary>
    private async Task<(RatingWriteOutcome Outcome, bool Persisted)> SetRatingDatabaseOnlyAsync(
        ImageFile file,
        PhotoGroup group,
        int rating,
        long sequence,
        RatingOriginKind origin,
        CancellationToken storageToken)
    {
        var (outcome, snapshot, reason) = await WriteDatabaseRatingSerializedAsync(
            group, rating, sequence, origin, storageToken).ConfigureAwait(false);
        if (outcome is RatingWriteOutcome.Canceled or RatingWriteOutcome.Superseded)
        {
            LastRatingWriteOutcome = outcome;
            return (outcome, false);
        }

        if (snapshot is not { } appliedSnapshot)
        {
            LastRatingWriteOutcome = RatingWriteOutcome.RolledBack;
            LastRatingWriteError = reason;
            await ReportRatingFailureAsync(
                file, rating, RatingWriteOutcome.RolledBack, reason, isPartial: false).ConfigureAwait(false);
            return (RatingWriteOutcome.RolledBack, false);
        }

        await PublishDatabaseRatingAsync(group, appliedSnapshot, sequence).ConfigureAwait(false);
        LastRatingWriteOutcome = RatingWriteOutcome.Applied;
        _ = SyncRatingToDatabaseAsync(group.Representative, rating);
        await RaiseRatingNoticeAsync(Strings.Status.RatingSavedToDatabaseOnly).ConfigureAwait(false);
        return (RatingWriteOutcome.Applied, true);
    }

    /// <summary>同组串行写库：进入闸门后若已被更新的评分请求取代（且允许让位）则直接返回，绝不把旧值写进 library.db。</summary>
    private async Task<(RatingWriteOutcome Outcome, XmpRatingSnapshot? Snapshot, string? Reason)>
        WriteDatabaseRatingSerializedAsync(
            PhotoGroup group,
            int rating,
            long sequence,
            RatingOriginKind origin,
            CancellationToken storageToken,
            bool dropIfSuperseded = true)
    {
        var gate = _databaseWriteGates.GetOrAdd(group.Id, static _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(storageToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            return (RatingWriteOutcome.Canceled, null, null);
        }

        try
        {
            if (dropIfSuperseded && IsRatingRequestSuperseded(group, sequence))
                return (RatingWriteOutcome.Superseded, null, null);

            var (snapshot, reason) = await WriteDatabaseRatingAsync(group, rating, origin, storageToken)
                .ConfigureAwait(false);
            return (snapshot is not null ? RatingWriteOutcome.Applied : RatingWriteOutcome.RolledBack, snapshot, reason);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            return (RatingWriteOutcome.Canceled, null, null);
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsRatingRequestSuperseded(PhotoGroup group, long sequence)
    {
        lock (_ratingRefreshLock)
        {
            if (_disposed) return true;
            foreach (var member in group.Files)
            {
                if (!_ratingRefreshVersions.TryGetValue(member.File.StorageId, out var current) ||
                    current != sequence)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 解析组内有效身份并写入 <c>library.db</c>：无资产时创建，身份歧义/不可识别时不落库。
    /// 成功返回数据库来源快照；失败返回 null 与可读原因，绝不以 0 星冒充成功。
    /// </summary>
    private async Task<(XmpRatingSnapshot? Snapshot, string? Reason)> WriteDatabaseRatingAsync(
        PhotoGroup group,
        int rating,
        RatingOriginKind origin,
        CancellationToken storageToken)
    {
        var (probe, identityReason) = await ResolveGroupIdentityAsync(group, storageToken)
            .ConfigureAwait(false);
        if (probe is null) return (null, identityReason);

        PhotoAssetResolution resolution;
        try
        {
            resolution = await PhotoLibraryDatabase.ResolveAssetAsync(probe, storageToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (null, StatusMessages.ReasonFor(exception));
        }

        if (!resolution.HasAsset)
        {
            return (null, resolution.Kind == PhotoIdentityMatchKind.Ambiguous
                ? Strings.Reason.DatabaseAmbiguousMatch
                : Strings.Reason.DatabaseMissingPhotoInfo);
        }

        try
        {
            await PhotoLibraryDatabase
                .SetRatingAsync(resolution.AssetId!, rating, origin, cancellationToken: storageToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (null, StatusMessages.ReasonFor(exception));
        }

        lock (_databaseRatingGate)
        {
            foreach (var member in group.Files) _databaseRatingQueried.Add(member.File.StorageId);
        }

        var snapshot = rating < 0
            ? new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Database)
            : new XmpRatingSnapshot(XmpRatingState.Rated, rating, XmpRatingSource.Database);
        return (snapshot, null);
    }

    /// <summary>优先复用组内代表或伴侣已加载的身份；缺失时按代表优先顺序以单次头部读取补齐。</summary>
    private static async Task<(PhotoIdentityProbe? Probe, string? Reason)> ResolveGroupIdentityAsync(
        PhotoGroup group,
        CancellationToken storageToken)
    {
        if (group.Representative.Identity is { HasValidCaptureIdentity: true } representativeIdentity)
            return (representativeIdentity, null);

        foreach (var member in group.Files)
        {
            if (!ReferenceEquals(member, group.Representative) &&
                member.Identity is { HasValidCaptureIdentity: true } companionIdentity)
            {
                return (companionIdentity, null);
            }
        }

        string? lastError = null;
        var ordered = new List<ImageFile>(group.Files.Count) { group.Representative };
        foreach (var member in group.Files)
        {
            if (!ReferenceEquals(member, group.Representative)) ordered.Add(member);
        }

        foreach (var member in ordered)
        {
            try
            {
                var loaded = await ExifLoader
                    .LoadIdentityProbeAsync(member.File, storageToken)
                    .ConfigureAwait(false);
                if (loaded is { } value)
                {
                    member.ApplyIdentityProbe(value.Identity);
                    if (value.Identity.HasValidCaptureIdentity) return (value.Identity, null);
                }
            }
            catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                string reason = StatusMessages.ReasonFor(exception);
                if (reason == Strings.Reason.Unknown) reason = Strings.Reason.DatabaseMetadataReadFailed;
                lastError ??= reason;
            }
        }

        return (null, lastError ?? Strings.Reason.DatabaseMissingExifInfo);
    }

    private static RatingOriginKind ResolveRatingOrigin(PhotoGroup group) =>
        group.Files.Any(file => file.RatingSources.Any(source =>
            source.Source == XmpRatingSource.Protocol))
            ? RatingOriginKind.PtpRate
            : RatingOriginKind.Manual;

    private static string CombineFailure(string? first, string? second)
    {
        if (string.IsNullOrEmpty(first)) return second ?? string.Empty;
        if (string.IsNullOrEmpty(second)) return first;
        return $"{first}；{second}";
    }

    private async Task ReportRatingFailureAsync(
        ImageFile file,
        int rating,
        RatingWriteOutcome? outcome,
        string? reason,
        bool isPartial)
    {
        var failure = new RatingWriteFailure(file, rating, outcome, reason, isPartial);
        await UiDispatcher.InvokeAsync(() =>
        {
            RatingWriteFailed?.Invoke(file, rating);
            RatingWriteFailedDetailed?.Invoke(failure);
        }).ConfigureAwait(false);
    }

    private async Task RefreshRatingsFromDiskAsync(PhotoGroup group, long sequence, CancellationToken token)
    {
        Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings;
        try
        {
            readings = await Task.Run(async () =>
            {
                var values = new Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>>();
                foreach (var file in group.Files)
                {
                    var (_, sources) = await RatingSourceReader.ReadAsync(
                        file.File, sidecarIndex: null, throwOnStorageFailure: true, token).ConfigureAwait(false);
                    values.Add(file.File.StorageId, sources);
                }
                return values;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) when (StorageException.IsAvailabilityFailure(ex))
        {
            Log.LogWarning(ex, "[Rating] 无法核对整组评分，保留最近一次快照：");
            return;
        }
        await PublishRatingsAsync(group, sequence, readings);
    }

    private async Task<bool> PublishRatingsAsync(PhotoGroup group, long sequence,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings,
        XmpRatingSnapshot? databaseRating = null,
        bool applyDatabaseRating = false)
    {
        var published = false;
        await UiDispatcher.InvokeAsync(() =>
        {
            lock (_ratingRefreshLock)
            {
                if (_disposed || group.Files.Any(file => file.FolderAccessToken.IsCancellationRequested ||
                        !_ratingRefreshVersions.TryGetValue(file.File.StorageId, out var current) || current != sequence))
                    return;

                // Subscribers compute conflict from the whole group, so notify only after all members are staged.
                foreach (var file in group.Files)
                {
                    if (applyDatabaseRating) file.ApplyDatabaseRating(databaseRating, notify: false);
                    var sources = readings[file.File.StorageId];
                    file.ApplyRatingSourcesSilently(sources);
                    UpdateSidecarIndex(file, sources);
                }
                published = true;
            }

            if (applyDatabaseRating)
            {
                lock (_databaseRatingGate)
                {
                    foreach (var member in group.Files) _databaseRatingQueried.Add(member.File.StorageId);
                }
            }

            foreach (var file in group.Files) file.NotifyRatingSourcesChanged();
            // 写后真值已落地：失效组内全部文件的会话缓存，切回目录时不得命中写前摘要。
            _sources.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
            _projection.RefreshRatingProjection();
        });

        if (published)
        {
            await InvalidateIoMetadataCacheAsync(group.Files, readings).ConfigureAwait(false);
        }

        return published;
    }

    /// <summary>
    /// 用写后重读的来源集合更新目录 sidecar 索引：存在 sidecar 时按 StorageId 注册，缺失时使对应照片条目失效。
    /// 索引只是读取优化，真正来源仍以磁盘为准。
    /// </summary>
    private void UpdateSidecarIndex(ImageFile file, IReadOnlyList<RatingSourceState> sources)
    {
        var index = file.RatingSidecarIndex ?? _sources.SidecarIndex;
        if (index == null) return;
        var sidecar = sources.FirstOrDefault(source => source.Source == XmpRatingSource.Sidecar)?.File;
        if (sidecar != null) index.Register(sidecar);
        else index.Invalidate(file.Name);
    }

    /// <summary>写后失效组内照片与其 sidecar 的 IO 元数据缓存；缓存不可用不回退评分结果。</summary>
    private static async Task InvalidateIoMetadataCacheAsync(
        IEnumerable<ImageFile> photos,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var photo in photos) ids.Add(photo.File.StorageId.Value);
        foreach (var sources in readings.Values)
        {
            foreach (var source in sources)
            {
                if (source.Source == XmpRatingSource.Sidecar) ids.Add(source.File.StorageId.Value);
            }
        }

        foreach (var id in ids)
        {
            try
            {
                await IoMetadataCacheDatabase.InvalidateStorageAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[Rating] 失效 IO 元数据缓存失败（{Id}）：", id);
            }
        }
    }

    /// <summary>把数据库来源快照发布到组内全部成员（不改磁盘来源），并刷新筛选、控制栏与来源浮窗。</summary>
    private async Task<bool> PublishDatabaseRatingAsync(
        PhotoGroup group,
        XmpRatingSnapshot databaseRating,
        long sequence)
    {
        var published = false;
        await UiDispatcher.InvokeAsync(() =>
        {
            lock (_ratingRefreshLock)
            {
                if (_disposed || group.Files.Any(file => file.FolderAccessToken.IsCancellationRequested ||
                        !_ratingRefreshVersions.TryGetValue(file.File.StorageId, out var current) || current != sequence))
                    return;

                foreach (var file in group.Files) file.ApplyDatabaseRating(databaseRating, notify: false);
                published = true;
            }

            if (!published) return;
            lock (_databaseRatingGate)
            {
                foreach (var member in group.Files) _databaseRatingQueried.Add(member.File.StorageId);
            }

            foreach (var file in group.Files) file.NotifyRatingSourcesChanged();
            _projection.RefreshRatingProjection();
        });
        return published;
    }

    /// <summary>
    /// 星级同步工具写入后刷新主屏：受影响组先失效会话缓存并重读磁盘真实来源（能立刻发现新建的
    /// <c>.xmp</c>）；星级库被修改时重查 <c>library.db</c>。全部结果在 UI 线程一次落位并通知，
    /// 刷新卡片、控制栏、冲突三角、来源浮窗与筛选计数。
    /// </summary>
    public async Task RefreshAfterRatingSyncAsync(
        RatingSyncExecutionResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_disposed) return;

        var allFiles = _groups.Files;
        if (allFiles.Count == 0) return;

        var affectedFileIds = new HashSet<string>(result.AffectedFileIds, StringComparer.Ordinal);
        bool currentFolderSidecarCreated = result.CreatedSidecarCount > 0
            && _sources.CurrentFolder is { } currentFolder
            && result.AffectedFolderIds.Contains(currentFolder.StorageId.Value, StringComparer.Ordinal);
        bool databaseModified = result.DatabaseModified && IsDatabaseRatingAvailable;

        var groups = new List<PhotoGroup>();
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var databaseFiles = new List<ImageFile>();
        foreach (var file in allFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.FolderAccessToken.IsCancellationRequested) continue;
            bool diskAffected = affectedFileIds.Contains(file.File.StorageId.Value)
                || currentFolderSidecarCreated;
            if (diskAffected)
            {
                var group = ResolveGroup(file);
                if (groupIds.Add(group.Id)) groups.Add(group);

                if (IsDatabaseRatingAvailable) databaseFiles.Add(file);
            }
            else if (databaseModified && file.Identity is { HasValidCaptureIdentity: true })
            {
                databaseFiles.Add(file);
            }
        }

        var reloadFiles = new List<ImageFile>();
        var reloadIds = new HashSet<StorageItemId>();
        var databaseIds = new HashSet<StorageItemId>(databaseFiles.Select(file => file.File.StorageId));
        foreach (var group in groups)
        {
            foreach (var member in group.Files)
            {
                if (reloadIds.Add(member.File.StorageId)) reloadFiles.Add(member);
                if (IsDatabaseRatingAvailable && databaseIds.Add(member.File.StorageId))
                    databaseFiles.Add(member);
            }
        }

        var readings = new Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>>();
        if (reloadFiles.Count > 0)
        {
            _sources.InvalidateMetadataCache(reloadFiles.Select(file => file.File.StorageId));
            try
            {
                foreach (var file in reloadFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (_, sources) = await RatingSourceReader.ReadAsync(
                            file.File,
                            sidecarIndex: null,
                            throwOnStorageFailure: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    readings[file.File.StorageId] = sources;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (StorageException.IsAvailabilityFailure(exception))
            {
                Log.LogWarning(exception, "[Rating] 同步后重读评分来源失败，保留最近一次快照：");
                return;
            }
        }

        if (databaseFiles.Count > 0 && IsDatabaseRatingAvailable)
        {
            long generation;
            lock (_databaseRatingGate)
            {
                foreach (var file in databaseFiles) _databaseRatingQueried.Remove(file.File.StorageId);
                generation = _databaseRatingGeneration;
            }

            foreach (var file in databaseFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await EnsureDatabaseRatingCoreAsync(file, generation, cancellationToken).ConfigureAwait(false);
            }
        }

        var notifyFiles = new List<ImageFile>();
        var notifyIds = new HashSet<StorageItemId>();
        foreach (var file in reloadFiles)
        {
            if (notifyIds.Add(file.File.StorageId)) notifyFiles.Add(file);
        }

        foreach (var file in databaseFiles)
        {
            if (notifyIds.Add(file.File.StorageId)) notifyFiles.Add(file);
        }

        if (notifyFiles.Count == 0) return;

        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            foreach (var file in reloadFiles)
            {
                if (!readings.TryGetValue(file.File.StorageId, out var sources)) continue;
                file.ApplyRatingSourcesSilently(sources);
                // 新建/替换/删除过 .xmp 后按重读真值更新共享索引，旧枚举状态不再残留。
                UpdateSidecarIndex(file, sources);
            }

            foreach (var file in notifyFiles) file.NotifyRatingSourcesChanged();
            _projection.RefreshRatingProjection();
        }).ConfigureAwait(false);

        if (reloadFiles.Count > 0)
        {
            await InvalidateIoMetadataCacheAsync(reloadFiles, readings).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 用户写星级后顺手同步 photos.rating 副本。
    /// 走代表文件的指纹，失败仅打日志，不影响主流程 — DB 缺写不影响产品体验，等下一次 indexer 跑也会补上。
    /// </summary>
    private static async Task SyncRatingToDatabaseAsync(ImageFile file, int rating)
    {
        try
        {
            // 指纹计算前捕获代际：清库后完成的计算不得把评分写回新库。
            long writeGeneration = PhotoDatabase.CaptureWriteGeneration();
            var exif = await file.LoadExifDataAsync().ConfigureAwait(false);
            var input = ExifFingerprintFactory.BuildInput(file.Name, exif, file.ModifiedDate?.UtcDateTime);
            if (input is null) return;
            var fp = PhotoFingerprint.Compute(input);
            await PhotoDatabase.UpdateRatingAsync(fp, rating, writeGeneration).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[Rating] DB sync failed for {FileName}", file.Name);
        }
    }

    ////////////////
    /// 星级数据库来源
    ////////////////

    /// <summary>星级数据库开关变化：由关变开重查当前列表；由开变关停止补齐并清掉内存快照。</summary>
    public void SetDatabaseEnabled(bool enabled)
    {
        bool available = FeatureExposurePolicy.IsRatingDatabaseAvailable && enabled;
        if (_disposed || available == _databaseRatingEnabled) return;
        _databaseRatingEnabled = available;
        if (!available)
        {
            StopDatabaseRatingBackfill();
            _ = ClearDatabaseRatingsAsync();
            return;
        }

        // 由关变开：重新查询当前列表，库内已有记录才能成为实际来源。
        lock (_databaseRatingGate)
        {
            _databaseRatingQueried.Clear();
            _databaseRatingInFlight.Clear();
        }
        StartDatabaseRatingBackfill(_groups.Files);
    }

    /// <summary>文件列表替换后重排数据库来源补齐（后发请求取代在途请求）。</summary>
    public void OnFileListChanged()
    {
        if (!IsDatabaseRatingAvailable) return;
        StartDatabaseRatingBackfill(_groups.Files);
    }

    /// <summary>
    /// 启动一次数据库来源补齐：只读查询 <c>library.db</c>，未入库保持 null，绝不新建资产。
    /// 后发请求取代在途请求，切目录/关闭开关后的旧结果按代际丢弃。
    /// </summary>
    private void StartDatabaseRatingBackfill(IReadOnlyList<ImageFile> files)
    {
        if (_disposed || !IsDatabaseRatingAvailable || files.Count == 0) return;

        long generation;
        CancellationToken token;
        lock (_databaseRatingGate)
        {
            _databaseRatingBackfillCts?.Cancel();
            _databaseRatingBackfillCts?.Dispose();
            _databaseRatingBackfillCts = new CancellationTokenSource();
            token = _databaseRatingBackfillCts.Token;
            generation = ++_databaseRatingGeneration;

            var current = new HashSet<StorageItemId>(files.Select(file => file.File.StorageId));
            _databaseRatingQueried.RemoveWhere(id => !current.Contains(id));
            _databaseRatingInFlight.Clear();
        }

        var snapshot = files.ToArray();
        _ = Task.Run(() => BackfillDatabaseRatingsAsync(snapshot, generation, token), token);
    }

    private async Task BackfillDatabaseRatingsAsync(
        IReadOnlyList<ImageFile> files,
        long generation,
        CancellationToken token)
    {
        var changed = new List<ImageFile>();
        try
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (!IsDatabaseRatingGenerationCurrent(generation) || !IsDatabaseRatingAvailable) return;
                if (await EnsureDatabaseRatingCoreAsync(file, generation, token).ConfigureAwait(false))
                    changed.Add(file);
            }

            if (changed.Count == 0 || !IsDatabaseRatingGenerationCurrent(generation)) return;

            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed || !IsDatabaseRatingGenerationCurrent(generation) ||
                    !IsDatabaseRatingAvailable) return;
                foreach (var file in changed) file.NotifyRatingSourcesChanged();
                _projection.RefreshRatingProjection();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Rating] 星级数据库补齐失败：");
        }
    }

    /// <summary>
    /// 文件读取完成并拥有身份后补齐数据库来源。数据库关闭时立即返回，绝不触碰 <c>library.db</c>。
    /// 默认静默写入字段，由批量回调统一通知；当前图读取路径可直接要求通知。
    /// </summary>
    public async Task EnsureDatabaseRatingAsync(
        ImageFile file,
        CancellationToken cancellationToken,
        bool notify = false)
    {
        if (_disposed || !IsDatabaseRatingAvailable) return;

        long generation;
        lock (_databaseRatingGate) generation = _databaseRatingGeneration;
        var changed = await EnsureDatabaseRatingCoreAsync(file, generation, cancellationToken)
            .ConfigureAwait(false);
        if (!changed || !notify || !IsDatabaseRatingGenerationCurrent(generation)) return;

        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || !IsDatabaseRatingGenerationCurrent(generation) ||
                !IsDatabaseRatingAvailable) return;
            file.NotifyRatingSourcesChanged();
            _projection.RefreshRatingProjection();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 单文件查询：只在有有效拍摄身份时读取资产与星级记录；返回是否改变了内存快照。
    /// 同一文件的并发请求合流到同一条在途任务，仅在结果落地后才记为已查询，
    /// 避免调用方在后台补齐尚未写回内存时提前返回并读到空快照。
    /// </summary>
    private async Task<bool> EnsureDatabaseRatingCoreAsync(
        ImageFile file,
        long generation,
        CancellationToken cancellationToken)
    {
        if (!IsDatabaseRatingGenerationCurrent(generation) || !IsDatabaseRatingAvailable) return false;
        if (file.Identity is not { HasValidCaptureIdentity: true } identity)
        {
            lock (_databaseRatingGate) _databaseRatingQueried.Remove(file.File.StorageId);
            return false;
        }

        Task<bool> inFlight;
        var isOwner = false;
        lock (_databaseRatingGate)
        {
            if (_databaseRatingQueried.Contains(file.File.StorageId)) return false;
            if (!_databaseRatingInFlight.TryGetValue(file.File.StorageId, out inFlight!))
            {
                inFlight = QueryAndApplyDatabaseRatingAsync(file, identity, generation, cancellationToken);
                _databaseRatingInFlight[file.File.StorageId] = inFlight;
                isOwner = true;
            }
        }

        if (isOwner)
        {
            try
            {
                return await inFlight.ConfigureAwait(false);
            }
            finally
            {
                lock (_databaseRatingGate)
                {
                    if (_databaseRatingInFlight.TryGetValue(file.File.StorageId, out var current) &&
                        ReferenceEquals(current, inFlight))
                    {
                        _databaseRatingInFlight.Remove(file.File.StorageId);
                    }
                }
            }
        }

        try
        {
            return await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // 先前在途请求因旧代际取消：不让当前调用方误抛取消，若仍属有效代际可回退空结果。
            return false;
        }
    }

    private async Task<bool> QueryAndApplyDatabaseRatingAsync(
        ImageFile file,
        PhotoIdentityProbe identity,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await QueryDatabaseRatingAsync(identity, cancellationToken).ConfigureAwait(false);
            if (!IsDatabaseRatingGenerationCurrent(generation) || !IsDatabaseRatingAvailable)
                return false;

            if (file.DatabaseRating == snapshot)
            {
                lock (_databaseRatingGate)
                {
                    if (generation == _databaseRatingGeneration)
                        _databaseRatingQueried.Add(file.File.StorageId);
                }
                return false;
            }

            var applied = false;
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed || !IsDatabaseRatingGenerationCurrent(generation) ||
                    !IsDatabaseRatingAvailable) return;
                file.ApplyDatabaseRating(snapshot, notify: false);
                applied = true;
            }).ConfigureAwait(false);

            if (applied)
            {
                lock (_databaseRatingGate)
                {
                    if (generation == _databaseRatingGeneration)
                        _databaseRatingQueried.Add(file.File.StorageId);
                }
            }

            return applied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Rating] 读取星级数据库失败（{FileName}）：", file.Name);
            return false;
        }
    }

    private static async Task<XmpRatingSnapshot?> QueryDatabaseRatingAsync(
        PhotoIdentityProbe identity,
        CancellationToken cancellationToken)
    {
        var match = await PhotoLibraryDatabase.FindAssetAsync(identity, cancellationToken).ConfigureAwait(false);
        if (match.Candidate?.AssetId is not { } assetId) return null;
        var record = await PhotoLibraryDatabase.GetRatingAsync(assetId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToDatabaseSnapshot(record);
    }

    private static XmpRatingSnapshot ToDatabaseSnapshot(PhotoRatingRecord record) => record.State switch
    {
        PhotoRatingState.Rated => new XmpRatingSnapshot(
            XmpRatingState.Rated, record.Value, XmpRatingSource.Database),
        PhotoRatingState.Rejected => new XmpRatingSnapshot(
            XmpRatingState.Rejected, -1, XmpRatingSource.Database),
        _ => XmpRatingSnapshot.Missing(XmpRatingSource.Database),
    };

    private bool IsDatabaseRatingGenerationCurrent(long generation)
    {
        lock (_databaseRatingGate) return generation == _databaseRatingGeneration;
    }

    private void StopDatabaseRatingBackfill()
    {
        lock (_databaseRatingGate)
        {
            _databaseRatingBackfillCts?.Cancel();
            _databaseRatingBackfillCts?.Dispose();
            _databaseRatingBackfillCts = null;
            _databaseRatingQueried.Clear();
            _databaseRatingInFlight.Clear();
            _databaseRatingGeneration++;
        }
    }

    private async Task ClearDatabaseRatingsAsync()
    {
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || IsDatabaseRatingAvailable) return;
            foreach (var file in _groups.Files)
            {
                if (file.DatabaseRating is null) continue;
                file.ApplyDatabaseRating(null, notify: false);
                file.NotifyRatingSourcesChanged();
            }

            _projection.RefreshRatingProjection();
        }).ConfigureAwait(false);
    }

    private async Task RaiseRatingNoticeAsync(string message)
    {
        if (_disposed) return;
        await UiDispatcher.InvokeAsync(() => RatingNotice?.Invoke(message)).ConfigureAwait(false);
    }

    /// <summary>结束协调器：停止数据库来源补齐并丢弃请求代际，写盘区间由 <see cref="RatingService"/> 自身完成。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_ratingRefreshLock) _ratingRefreshVersions.Clear();
        StopDatabaseRatingBackfill();
    }
}
