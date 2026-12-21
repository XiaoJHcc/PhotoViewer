using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating;

public sealed partial class PhotoRatingCoordinator
{
    private static string CombineFailure(string? first, string? second)
    {
        if (string.IsNullOrEmpty(first)) return second ?? string.Empty;
        if (string.IsNullOrEmpty(second)) return first;
        return $"{first}；{second}";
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
}
