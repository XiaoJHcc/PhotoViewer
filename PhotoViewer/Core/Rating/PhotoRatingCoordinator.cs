using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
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
public sealed partial class PhotoRatingCoordinator : IDisposable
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
    private readonly object _groupGatesLock = new();
    private readonly Dictionary<string, GroupWriteGate> _groupGates = new(StringComparer.Ordinal);
    internal int ActiveWriteGroupCount
    {
        get { lock (_groupGatesLock) return _groupGates.Count; }
    }
    private readonly object _databaseRatingGate = new();
    private readonly HashSet<StorageItemId> _databaseRatingQueried = new();
    private readonly Dictionary<StorageItemId, Task<bool>> _databaseRatingInFlight = new();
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
        => (FeatureExposurePolicy.IsRatingDatabaseAvailable || ForceDatabaseRatingAvailableForTest)
            && _settings.DatabaseEnabled;

    internal bool ForceDatabaseRatingAvailableForTest { get; set; }

    internal RatingService RatingServiceForTest => _ratingService;

    /// <summary>契约自检同步点：进入组级写闸等待之前触发；生产为 null。</summary>
    internal Func<PhotoGroup, int, Task>? BeforeAcquireGroupGateForTest { get; set; }

    /// <summary>契约自检同步点：文件写入成功、释放组级写闸之前触发；生产为 null。</summary>
    internal Func<PhotoGroup, int, RatingWriteResult, Task>? AfterFileWriteBeforeReleaseGateForTest { get; set; }

    /// <summary>契约自检同步点：写入星级数据库之前触发；生产为 null。</summary>
    internal Func<PhotoGroup, int, Task>? BeforeDatabaseSyncForTest { get; set; }

    /// <summary>契约自检同步点：同步 features.db 评分快照前触发；生产为 null。</summary>
    internal Func<PhotoGroup, int, Task>? BeforeFeaturesDbSyncForTest { get; set; }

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
        var persisted = false;
        PhotoGroup? group = null;
        GroupWriteGate? groupGate = null;
        long sequence = 0;
        var gateHeld = false;
        void ReleaseGate()
        {
            if (!gateHeld || groupGate is null) return;
            gateHeld = false;
            groupGate.Semaphore.Release();
        }

        try
        {
            // 同组请求顺序必须在任何异步等待前同步确定：先解析组、失效会话缓存并登记组级写闸与版本。
            group = ResolveGroup(file);
            _sources.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
            lock (_ratingRefreshLock)
            {
                if (_disposed) return null;
                sequence = ++_ratingRefreshSequence;
                foreach (var member in group.Files) _ratingRefreshVersions[member.File.StorageId] = sequence;
                lock (_groupGatesLock)
                {
                    if (!_groupGates.TryGetValue(group.Id, out var existingGate))
                    {
                        existingGate = new GroupWriteGate();
                        _groupGates[group.Id] = existingGate;
                    }

                    existingGate.References++;
                    Volatile.Write(ref existingGate.LatestSequence, sequence);
                    groupGate = existingGate;
                }
            }

            var storageToken = file.FolderAccessToken;
            var origin = ResolveRatingOrigin(group);
            var writeGate = groupGate!;

            if (BeforeAcquireGroupGateForTest is { } beforeAcquire)
                await beforeAcquire(group, rating).ConfigureAwait(false);

            try
            {
                await writeGate.Semaphore.WaitAsync(storageToken).ConfigureAwait(false);
                gateHeld = true;
            }
            catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
            {
                LastRatingWriteOutcome = RatingWriteOutcome.Canceled;
                return RatingWriteOutcome.Canceled;
            }

            // 组锁入闸后、任何写盘前确认 latest-wins：被取代时不修改结果状态，保留更新请求的结论。
            if (IsGroupSuperseded(writeGate, sequence))
                return RatingWriteOutcome.Superseded;

            LastRatingWriteError = null;
            LastRatingWriteOutcome = null;

            // 仅写数据库，或组内文件来源全部只读：绝不触碰磁盘原文件。
            if (IsDatabaseRatingAvailable &&
                (_settings.DatabaseWriteMode == RatingDatabaseWriteMode.DatabaseOnly ||
                 group.IsReadOnlySourceGroup))
            {
                XmpRatingSnapshot? databaseSnapshot = null;
                string? databaseReason = null;
                try
                {
                    if (BeforeDatabaseSyncForTest is { } beforeDatabase)
                        await beforeDatabase(group, rating).ConfigureAwait(false);
                    (databaseSnapshot, databaseReason) = await WriteDatabaseRatingAsync(
                        group, rating, origin, storageToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Canceled;
                    return RatingWriteOutcome.Canceled;
                }

                if (databaseSnapshot is not { } appliedSnapshot)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.RolledBack;
                    LastRatingWriteError = databaseReason;
                    ReleaseGate();
                    await ReportRatingFailureAsync(
                        file, rating, RatingWriteOutcome.RolledBack, databaseReason, isPartial: false)
                        .ConfigureAwait(false);
                    return RatingWriteOutcome.RolledBack;
                }

                persisted = true;
                Volatile.Write(ref writeGate.LatestAppliedSequence, sequence);
                ReleaseGate();
                await PublishDatabaseRatingAsync(group, appliedSnapshot, sequence).ConfigureAwait(false);
                LastRatingWriteOutcome = RatingWriteOutcome.Applied;
                _ = SyncRatingToDatabaseAsync(group, writeGate, sequence, rating);
                await RaiseRatingNoticeAsync(Strings.Status.RatingSavedToDatabaseOnly).ConfigureAwait(false);
                return RatingWriteOutcome.Applied;
            }

            // 组锁内采集展示/已观察/缓存记录的修订快照；RatingService 在预检与 PrepareAsync 之间零间隙复核。
            var expectedRevisions = new Dictionary<StorageItemId, IReadOnlyList<StorageRevision>>();
            foreach (var member in group.Files)
            {
                var revisions = CollectExpectedRevisions(member);
                if (revisions.Count > 0) expectedRevisions[member.File.StorageId] = revisions;
            }

            var result = await _ratingService.SetRatingAsync(
                group,
                rating,
                _settings.SafeSetRating,
                sidecarIndex: null,
                expectedFileRevisions: expectedRevisions,
                cancellationToken: storageToken).ConfigureAwait(false);

            if (result.Outcome is RatingWriteOutcome.Superseded) return result.Outcome;
            LastRatingWriteOutcome = result.Outcome;

            if (result.IsApplied)
            {
                persisted = true;
                // EXIF-05：只应用有写入回执或 NoChange 预检证据的修订，不推进像素代际。
                if (result.ConfirmedRevisions is { } confirmedRevisions)
                {
                    foreach (var member in group.Files)
                    {
                        if (confirmedRevisions.TryGetValue(member.File.StorageId, out var revision) &&
                            revision is { } confirmed)
                        {
                            member.SetObservedContentRevision(confirmed);
                            BitmapLoader.RecordSelfMetadataWrite(member.File.StorageId.Value, confirmed);
                        }
                    }
                }

                var databaseSynced = !IsDatabaseRatingAvailable;
                XmpRatingSnapshot? databaseSnapshot = null;
                string? databaseReason = null;
                if (IsDatabaseRatingAvailable)
                {
                    try
                    {
                        if (BeforeDatabaseSyncForTest is { } beforeDatabase)
                            await beforeDatabase(group, rating).ConfigureAwait(false);
                        (databaseSnapshot, databaseReason) = await WriteDatabaseRatingAsync(
                            group, rating, origin, storageToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
                    {
                    }

                    databaseSynced = databaseSnapshot is not null;
                }

                Volatile.Write(ref writeGate.LatestAppliedSequence, sequence);

                if (AfterFileWriteBeforeReleaseGateForTest is { } afterFileWrite)
                    await afterFileWrite(group, rating, result).ConfigureAwait(false);

                ReleaseGate();

                await PublishRatingsAsync(
                    group,
                    sequence,
                    result.VerifiedSources!,
                    databaseSnapshot,
                    IsDatabaseRatingAvailable && databaseSynced).ConfigureAwait(false);
                _ = SyncRatingToDatabaseAsync(group, writeGate, sequence, rating);

                if (IsDatabaseRatingAvailable && !databaseSynced)
                {
                    await RaiseRatingNoticeAsync(
                        StatusMessages.RatingDatabaseSyncFailed(group.Representative.Name, databaseReason))
                        .ConfigureAwait(false);
                }

                return result.Outcome;
            }

            LastRatingWriteError = result.FailureReason;
            if (result.Outcome is RatingWriteOutcome.Canceled)
            {
                ReleaseGate();
                return result.Outcome;
            }

            if (result.ExternalRevisionMismatch)
            {
                // 先失效旧像素/缩略图与会话缓存，再从磁盘重载每个成员的元数据与修订。
                foreach (var member in group.Files)
                    BitmapLoader.InvalidateStorage(member.File.StorageId.Value);
                _sources.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
                if (!storageToken.IsCancellationRequested)
                {
                    await UiDispatcher.InvokeAsync(_sources.CheckCurrentFolderAccessAsync).Unwrap().ConfigureAwait(false);
                    if (!storageToken.IsCancellationRequested)
                        await RefreshGroupAfterExternalRevisionAsync(group, sequence, storageToken).ConfigureAwait(false);
                }

                ReleaseGate();
                var externalReason = result.FailureReason;
                if (string.IsNullOrEmpty(externalReason))
                {
                    externalReason = StatusMessages.ReasonFor(
                        StorageException.ChangedExternally(group.Representative.Name));
                    LastRatingWriteError = externalReason;
                }

                await ReportRatingFailureAsync(
                    file, rating, result.Outcome, externalReason,
                    isPartial: result.Outcome == RatingWriteOutcome.Partial).ConfigureAwait(false);
                return result.Outcome;
            }

            // 文件格式不支持或无 canonical XMP 包：回退为仅写入星级数据库。
            var failureReason = result.FailureReason;
            if (IsDatabaseRatingAvailable && result.IsUnsupportedOnlyFailure)
            {
                if (IsGroupSuperseded(writeGate, sequence))
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Superseded;
                    ReleaseGate();
                    return RatingWriteOutcome.Superseded;
                }

                XmpRatingSnapshot? fallbackSnapshot = null;
                string? fallbackReason = null;
                try
                {
                    if (BeforeDatabaseSyncForTest is { } beforeDatabase)
                        await beforeDatabase(group, rating).ConfigureAwait(false);
                    (fallbackSnapshot, fallbackReason) = await WriteDatabaseRatingAsync(
                        group, rating, origin, storageToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Canceled;
                    ReleaseGate();
                    return RatingWriteOutcome.Canceled;
                }

                if (fallbackSnapshot is { } appliedSnapshot)
                {
                    persisted = true;
                    Volatile.Write(ref writeGate.LatestAppliedSequence, sequence);
                    ReleaseGate();
                    await PublishDatabaseRatingAsync(group, appliedSnapshot, sequence).ConfigureAwait(false);
                    LastRatingWriteOutcome = RatingWriteOutcome.Applied;
                    _ = SyncRatingToDatabaseAsync(group, writeGate, sequence, rating);
                    await RaiseRatingNoticeAsync(Strings.Status.RatingFallbackToDatabaseOnly)
                        .ConfigureAwait(false);
                    return RatingWriteOutcome.Applied;
                }

                failureReason = CombineFailure(failureReason, fallbackReason ?? Strings.Reason.Unknown);
            }

            LastRatingWriteError = failureReason;
            ReleaseGate();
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
            ReleaseGate();
            if (groupGate is not null && group is not null)
                UnregisterGroupGate(group.Id, groupGate);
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

    private static IReadOnlyList<StorageRevision> CollectExpectedRevisions(ImageFile member)
    {
        var revisions = new List<StorageRevision>();
        void Add(StorageRevision? revision)
        {
            if (revision is { } value && !revisions.Contains(value)) revisions.Add(value);
        }

        foreach (var revision in BitmapLoader.GetActiveDisplayedRevisions(member.File.StorageId.Value))
            Add(revision);
        Add(member.ObservedContentRevision);
        foreach (var revision in BitmapLoader.GetRecordedContentRevisions(member.File.StorageId.Value))
            Add(revision);
        return revisions;
    }

    private async Task RefreshGroupAfterExternalRevisionAsync(
        PhotoGroup group,
        long sequence,
        CancellationToken storageToken)
    {
        _ = sequence;
        foreach (var member in group.Files)
        {
            if (storageToken.IsCancellationRequested) return;
            try
            {
                await member.RefreshMetadataAsync(storageToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
            {
                return;
            }
            catch (StorageException exception) when (exception.Error == StorageError.ObjectGone)
            {
                Log.LogDebug(exception, "[Rating] 外部修订刷新时文件已不存在: {FileName}", member.Name);
            }
            catch (Exception exception)
            {
                Log.LogWarning(exception, "[Rating] 外部修订刷新元数据失败: {FileName}", member.Name);
            }
        }

        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            foreach (var member in group.Files)
            {
                UpdateSidecarIndex(member, member.RatingSources);
                member.NotifyRatingSourcesChanged();
            }
            _projection.RefreshRatingProjection();
        }).ConfigureAwait(false);

        var readings = new Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>>();
        foreach (var member in group.Files) readings[member.File.StorageId] = member.RatingSources;
        await InvalidateIoMetadataCacheAsync(group.Files, readings).ConfigureAwait(false);
    }

    private bool IsGroupSuperseded(GroupWriteGate gate, long sequence)
        => _disposed || sequence != Volatile.Read(ref gate.LatestSequence);

    private void UnregisterGroupGate(string groupId, GroupWriteGate gate)
    {
        lock (_groupGatesLock)
        {
            gate.References--;
            if (gate.References <= 0 &&
                _groupGates.TryGetValue(groupId, out var current) &&
                ReferenceEquals(current, gate))
            {
                _groupGates.Remove(groupId);
            }
        }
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

    /// <summary>同组评分写入的引用计数写闸：LatestSequence 用于入闸后 latest-wins 取代判定。</summary>
    private sealed class GroupWriteGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public SemaphoreSlim FeatureSync { get; } = new(1, 1);

        public long LatestSequence;
        public long LatestAppliedSequence;

        public int References;
    }
}
