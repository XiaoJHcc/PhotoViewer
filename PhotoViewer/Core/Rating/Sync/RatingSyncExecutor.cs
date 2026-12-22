using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Collections.Concurrent;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Rating.Sync;

/// <summary>
/// 矩阵同步执行器：只执行用户勾选的目标列，复用安全原位写底座，按目标目录介质画像限流。
/// 取消只拦截尚未进入物理写入的下一项；已开始的单文件写入传入 <see cref="CancellationToken.None"/>，
/// 完成提交/校验/恢复后再退出。预检、提交与回读由 STOR-09 物理写事务锁覆盖。
/// </summary>
public static class RatingSyncExecutor
{
    private static readonly ILogger LogChannel = AppLog.For(typeof(RatingSyncExecutor));

    public static async Task<RatingSyncExecutionResult> ExecuteAsync(
        RatingSyncPlan plan,
        bool safeMode,
        IProgress<RatingSyncExecutionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        string batchId = Guid.CreateVersion7().ToString("D");
        var items = CollectExecutableItems(plan);
        int totalItems = items.Count;
        int completedItems = 0;
        object progressLock = new();

        var outcomes = new ConcurrentBag<RatingSyncItemOutcome>();
        var additionalLogs = new ConcurrentBag<RatingSyncLogWrite>();
        var affectedFileIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var affectedFolderIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        bool databaseModified = false;

        var fileItems = items
            .Where(item => item.Column.Kind != RatingSyncColumnKind.Database)
            .ToArray();
        var databaseItems = items
            .Where(item => item.Column.Kind == RatingSyncColumnKind.Database)
            .ToArray();

        var groups = fileItems
            .GroupBy(item => item.TargetKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(item => item.Order).ToArray())
            .ToArray();

        var semaphores = plan.Workspace.Scopes
            .Where(scope => scope.Kind == RatingSyncScopeKind.Folder && scope.Folder != null)
            .ToDictionary(
                scope => scope.Id,
                scope => new SemaphoreSlim(ConcurrencyFor(scope.Profile)),
                StringComparer.Ordinal);

        string sourceLabel = plan.VisibleColumns
            .FirstOrDefault(column => column.Id == plan.Options.StandardColumnId)
            ?.HeaderTitle ?? "DB";

        void ReportProgress(ExecutableItem item)
        {
            int completed = Interlocked.Increment(ref completedItems);
            lock (progressLock)
            {
                progress?.Report(new RatingSyncExecutionProgress(
                    completed,
                    totalItems,
                    item.Column.HeaderTitle + " · " + item.Row.PrimaryName));
            }
        }

        await Parallel.ForEachAsync(
                groups,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(groups.Length, 16)) },
                async (group, _) =>
                {
                    if (!semaphores.TryGetValue(group[0].Column.ScopeId, out var semaphore))
                    {
                        foreach (var item in group)
                        {
                            outcomes.Add(CanceledOutcome(item));
                            ReportProgress(item);
                        }

                        return;
                    }

                    try
                    {
                        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        foreach (var item in group)
                        {
                            outcomes.Add(CanceledOutcome(item));
                            ReportProgress(item);
                        }

                        return;
                    }

                    try
                    {
                        foreach (var item in group)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                outcomes.Add(CanceledOutcome(item));
                                ReportProgress(item);
                                continue;
                            }

                            var result = await ExecuteFileItemAsync(
                                    plan, item, safeMode, sourceLabel, cancellationToken)
                                .ConfigureAwait(false);
                            outcomes.Add(result.Outcome);
                            if (result.Log != null) additionalLogs.Add(result.Log);
                            foreach (string fileId in result.AffectedFileIds)
                                affectedFileIds.TryAdd(fileId, 0);
                            if (result.AffectedFolderId != null)
                                affectedFolderIds.TryAdd(result.AffectedFolderId, 0);
                            ReportProgress(item);
                        }
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                })
            .ConfigureAwait(false);

        bool hasAuditLogs = !additionalLogs.IsEmpty;
        bool databaseCanceled = databaseItems.Length > 0 && cancellationToken.IsCancellationRequested;
        if (databaseCanceled)
        {
            foreach (var item in databaseItems)
            {
                outcomes.Add(CanceledOutcome(item));
                ReportProgress(item);
            }
        }

        var writes = new List<RatingSyncDatabaseWrite>(databaseCanceled ? 0 : databaseItems.Length);
        if (!databaseCanceled)
        {
            foreach (var item in databaseItems)
            {
                int target = item.TargetRating;
                writes.Add(new RatingSyncDatabaseWrite(
                    item.Row.AssetId,
                    item.Row.Identity,
                    sourceLabel,
                    item.Column.HeaderTitle,
                    target < 0 ? PhotoRatingState.Rejected : PhotoRatingState.Rated,
                    target));
            }
        }

        if (writes.Count > 0 || hasAuditLogs)
        {
            try
            {
                var results = await PhotoLibraryDatabase.ApplySyncBatchAsync(
                        batchId, writes, additionalLogs.ToArray(), CancellationToken.None)
                    .ConfigureAwait(false);

                for (int i = 0; i < writes.Count; i++)
                {
                    var item = databaseItems[i];
                    var result = i < results.Count ? results[i] : null;
                    var outcome = CreateDatabaseOutcome(item, result);
                    outcomes.Add(outcome);
                    if (outcome.Succeeded) databaseModified = true;
                    ReportProgress(item);
                }
            }
            catch (Exception exception)
            {
                if (!databaseCanceled)
                {
                    foreach (var item in databaseItems)
                    {
                        outcomes.Add(FailedOutcome(item, exception));
                        ReportProgress(item);
                    }
                }
            }
        }

        var finalOutcomes = outcomes
            .OrderBy(outcome => outcome.RowId, StringComparer.Ordinal)
            .ThenBy(outcome => outcome.ColumnId, StringComparer.Ordinal)
            .ToArray();
        return new RatingSyncExecutionResult(
            batchId,
            finalOutcomes.Count(outcome => outcome.Succeeded),
            finalOutcomes.Count(outcome => outcome.CreatedSidecar),
            finalOutcomes.Count(outcome => !outcome.Succeeded && !outcome.Canceled),
            finalOutcomes.Count(outcome => outcome.Canceled),
            WasCanceled: cancellationToken.IsCancellationRequested,
            finalOutcomes,
            affectedFileIds.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            affectedFolderIds.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            databaseModified);
    }

    private static List<ExecutableItem> CollectExecutableItems(RatingSyncPlan plan)
    {
        var items = new List<ExecutableItem>();
        int order = 0;
        foreach (var row in plan.Workspace.Rows)
        {
            foreach (var column in plan.VisibleColumns)
            {
                var cellPlan = plan.GetCellPlan(row.RowId, column.Id);
                if (cellPlan is not { IsExecutable: true } || cellPlan.TargetRating is not { } target)
                    continue;

                items.Add(new ExecutableItem(
                    row,
                    column,
                    cellPlan,
                    target,
                    TargetKeyFor(row, column, cellPlan),
                    order++));
            }
        }

        return items;
    }

    private static string TargetKeyFor(
        RatingSyncRow row,
        RatingSyncColumn column,
        RatingSyncPlannedCell plan)
    {
        switch (plan.Action)
        {
            case RatingSyncCellActionKind.WriteEmbedded:
                return "file:" + (FindCell(row, column.Id)?.File?.StorageId.Value
                    ?? column.ScopeId + ":" + row.RowId);

            case RatingSyncCellActionKind.WriteSidecar:
            case RatingSyncCellActionKind.UpdateExistingSidecarFallback:
            {
                var sidecar = FindSidecarCell(row, column.ScopeId);
                return sidecar?.File != null
                    ? "file:" + sidecar.File.StorageId.Value
                    : "file:" + column.ScopeId + ":xmp";
            }

            case RatingSyncCellActionKind.CreateSidecar:
            case RatingSyncCellActionKind.CreateSidecarFallback:
                return "create:" + column.ScopeId + ":" + ResolveStem(row, column).ToLowerInvariant() + ".xmp";

            default:
                return "item:" + row.RowId + ":" + column.Id;
        }
    }

    private static async Task<FileItemResult> ExecuteFileItemAsync(
        RatingSyncPlan plan,
        ExecutableItem item,
        bool safeMode,
        string sourceLabel,
        CancellationToken cancellationToken)
    {
        int target = item.TargetRating;
        var before = item.Plan.BeforeSnapshot ?? FindCell(item.Row, item.Column.Id)?.Snapshot;
        if (cancellationToken.IsCancellationRequested)
            return FileItemResult.Canceled(item);

        try
        {
            XmpRatingSnapshot after;
            bool createdSidecar = false;
            IFileRef writtenFile;
            var affectedFiles = new HashSet<string>(StringComparer.Ordinal);

            switch (item.Plan.Action)
            {
                case RatingSyncCellActionKind.WriteEmbedded:
                {
                    var file = FindCell(item.Row, item.Column.Id)?.File
                        ?? throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
                    using var physicalLock = await StorageWriteLock
                        .AcquireAsync([file.StorageId], cancellationToken)
                        .ConfigureAwait(false);
                    var probe = await XmpRatingReader
                        .ProbeEmbeddedAsync(file, cancellationToken)
                        .ConfigureAwait(false);
                    if (probe.XmpDirectoryCount > 1 || probe.HasExtendedXmp || probe.HasNullMeta)
                    {
                        throw new StorageException(
                            StorageError.Unsupported,
                            Strings.Reason.XmpMultiplePackets);
                    }

                    var store = XmpRatingStoreFactory.Create(file);
                    var preparation = await store
                        .PrepareAsync(target, safeMode, cancellationToken)
                        .ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                        return FileItemResult.Canceled(item);

                    using var writeScope = DiskWriteTracker.Begin();
                    var receipt = await store
                        .CommitAsync(preparation, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (receipt.Failure != null)
                    {
                        LogChannel.LogError($"[RatingSync] {file.Name} 写入失败：{receipt.Failure}");
                        throw new StorageException(StorageError.IoError, receipt.Failure);
                    }

                    after = receipt.After;
                    writtenFile = file;
                    break;
                }

                case RatingSyncCellActionKind.WriteSidecar:
                case RatingSyncCellActionKind.UpdateExistingSidecarFallback:
                {
                    var sidecar = FindSidecarCell(item.Row, item.Column.ScopeId)?.File
                        ?? throw new StorageException(StorageError.ObjectGone, Strings.Rating.SidecarTargetMissing);
                    using var physicalLock = await StorageWriteLock
                        .AcquireAsync([sidecar.StorageId], cancellationToken)
                        .ConfigureAwait(false);
                    var writeResult = await WriteSidecarInPlaceAsync(sidecar, target, safeMode, cancellationToken)
                        .ConfigureAwait(false);
                    if (writeResult.Canceled) return FileItemResult.Canceled(item);

                    after = writeResult.After;
                    writtenFile = sidecar;
                    break;
                }

                case RatingSyncCellActionKind.CreateSidecar:
                case RatingSyncCellActionKind.CreateSidecarFallback:
                {
                    var scope = ResolveScope(plan, item.Column.ScopeId);
                    var folder = scope.Folder
                        ?? throw new StorageException(StorageError.ObjectGone, Strings.Reason.FolderNotFound);
                    string sidecarName = ResolveStem(item.Row, item.Column) + ".xmp";

                    var expectedId = StorageWriteLock.GetChildStorageId(folder, sidecarName);
                    using var physicalLock = await StorageWriteLock
                        .AcquireAsync([expectedId], cancellationToken)
                        .ConfigureAwait(false);

                    var existing = await folder
                        .FindFileAsync(sidecarName, cancellationToken)
                        .ConfigureAwait(false);
                    if (existing != null)
                    {
                        var existingState = await RatingSourceReader
                            .ReadSidecarAsync(existing, CancellationToken.None)
                            .ConfigureAwait(false);
                        var current = existingState.Snapshot.ValueOrNull;
                        if (current == target)
                        {
                            after = existingState.Snapshot;
                            writtenFile = existing;
                            break;
                        }

                        if (!ShouldUpdateExistingSidecar(target, current, plan.Options.ConflictPolicy))
                            throw StorageException.ChangedExternally(sidecarName);

                        // 本地预期子文件身份与现有 sidecar.StorageId 相同，与 WriteSidecar 锁键一致。
                        var update = await WriteSidecarInPlaceAsync(existing, target, safeMode, cancellationToken)
                            .ConfigureAwait(false);
                        if (update.Canceled) return FileItemResult.Canceled(item);

                        after = update.After;
                        writtenFile = existing;
                        break;
                    }

                    if (cancellationToken.IsCancellationRequested)
                        return FileItemResult.Canceled(item);

                    byte[] bytes = MinimalXmpSidecarBuilder.BuildBytes(target);
                    using (var writeScope = DiskWriteTracker.Begin())
                    {
                        var created = await folder
                            .CreateFileWithContentAsync(
                                sidecarName,
                                (stream, token) => stream.WriteAsync(bytes, token).AsTask(),
                                CancellationToken.None)
                            .ConfigureAwait(false);

                        StorageRevision? createdRevision = null;
                        try
                        {
                            createdRevision = (await created
                                .GetBasicPropertiesAsync(CancellationToken.None)
                                .ConfigureAwait(false)).Revision;
                            var readBack = await RatingSourceReader
                                .ReadSidecarAsync(created, CancellationToken.None)
                                .ConfigureAwait(false);
                            if (readBack.Snapshot.ValueOrNull != target)
                            {
                                throw new StorageException(
                                    StorageError.IoError,
                                    Strings.Rating.SidecarVerifyFailed(sidecarName));
                            }

                            after = readBack.Snapshot;
                        }
                        catch
                        {
                            await TryDeleteCreatedSidecarAsync(folder, sidecarName, createdRevision, bytes)
                                .ConfigureAwait(false);
                            throw;
                        }

                        writtenFile = created;
                    }
                    createdSidecar = true;
                    break;
                }

                default:
                    throw new InvalidOperationException(Strings.Reason.StorageUnsupported);
            }

            foreach (var cell in item.Row.Cells.Values)
            {
                if (!string.Equals(cell.ScopeId, item.Column.ScopeId, StringComparison.Ordinal)) continue;
                if (cell.File != null) affectedFiles.Add(cell.File.StorageId.Value);
            }

            affectedFiles.Add(writtenFile.StorageId.Value);

            // 先收齐本行受影响的文件（含同作用域其它来源与新建 sidecar），再统一失效缓存。
            foreach (var fileId in affectedFiles)
            {
                try
                {
                    await IoMetadataCacheDatabase
                        .InvalidateStorageAsync(fileId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 缓存失效属于刷新提示；写盘成功不因缓存数据库不可用而回退。
                }
            }
            var outcome = new RatingSyncItemOutcome(
                item.Row.RowId,
                item.Column.Id,
                item.Column.HeaderTitle,
                item.Plan.Action,
                Succeeded: true,
                CreatedSidecar: createdSidecar,
                Canceled: false,
                Error: null,
                BeforeSnapshot: before,
                AfterSnapshot: after);
            return new FileItemResult(
                outcome,
                BuildLog(
                    item,
                    sourceLabel,
                    before,
                    after,
                    createdSidecar
                        ? RatingSyncOutcome.CreatedSidecar
                        : RatingSyncOutcome.Applied),
                affectedFiles.ToArray(),
                ResolveScope(plan, item.Column.ScopeId).Folder?.StorageId.Value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return FileItemResult.Canceled(item);
        }
        catch (Exception exception)
        {
            var outcome = new RatingSyncItemOutcome(
                item.Row.RowId,
                item.Column.Id,
                item.Column.HeaderTitle,
                item.Plan.Action,
                Succeeded: false,
                CreatedSidecar: false,
                Canceled: false,
                Error: Platform.StatusMessages.ReasonFor(exception),
                BeforeSnapshot: before,
                AfterSnapshot: before);
            return new FileItemResult(
                outcome,
                BuildLog(item, sourceLabel, before, before, RatingSyncOutcome.Failed),
                Array.Empty<string>(),
                null);
        }
    }

    private static async Task<(XmpRatingSnapshot After, bool Canceled)> WriteSidecarInPlaceAsync(
        IFileRef sidecar,
        int target,
        bool safeMode,
        CancellationToken cancellationToken)
    {
        var store = XmpRatingStoreFactory.CreateSidecar(sidecar);
        var preparation = await store
            .PrepareAsync(target, safeMode, cancellationToken)
            .ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
            return (default, true);

        using var writeScope = DiskWriteTracker.Begin();
        var receipt = await store
            .CommitAsync(preparation, CancellationToken.None)
            .ConfigureAwait(false);
        if (receipt.Failure != null)
        {
            LogChannel.LogError($"[RatingSync] {sidecar.Name} 写入失败：{receipt.Failure}");
            throw new StorageException(StorageError.IoError, receipt.Failure);
        }

        return (receipt.After, false);
    }

    private static bool ShouldUpdateExistingSidecar(
        int target,
        int? current,
        RatingSyncConflictPolicy policy) => policy switch
    {
        RatingSyncConflictPolicy.OverwriteTarget => true,
        RatingSyncConflictPolicy.FillMissingOnly => (current is null or 0) && target != 0,
        RatingSyncConflictPolicy.KeepHigherRating => current is { } value ? target > value : target > 0,
        _ => false,
    };

    /// <summary>新建后回读/校验失败：经目录新句柄复核修订与完整字节均等于本次新建内容才删除，避免误删外部替代物。</summary>
    private static async Task TryDeleteCreatedSidecarAsync(
        IFolderRef folder,
        string sidecarName,
        StorageRevision? createdRevision,
        byte[] expectedBytes)
    {
        try
        {
            var current = await folder.FindFileAsync(sidecarName, CancellationToken.None).ConfigureAwait(false);
            if (current is null) return;

            var properties = await current.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!properties.Exists) return;
            if (createdRevision is { } revision
                && (properties.Revision is not { } currentRevision || !revision.Matches(currentRevision)))
            {
                return;
            }

            byte[] actualBytes;
            await using (var stream = await current.OpenReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                actualBytes = buffer.ToArray();
            }

            if (!actualBytes.AsSpan().SequenceEqual(expectedBytes)) return;

            await current.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 清理失败不遮蔽原始新建/回读失败原因。
        }
    }

    private static RatingSyncItemOutcome CreateDatabaseOutcome(
        ExecutableItem item,
        RatingSyncDatabaseWriteOutcome? result)
    {
        if (result is null) return FailedOutcome(item, Strings.Reason.DatabaseNoResult);

        var after = result.Succeeded
            ? new XmpRatingSnapshot(
                item.TargetRating < 0 ? XmpRatingState.Rejected : XmpRatingState.Rated,
                item.TargetRating,
                XmpRatingSource.Database)
            : item.Plan.BeforeSnapshot;
        return new RatingSyncItemOutcome(
            item.Row.RowId,
            item.Column.Id,
            item.Column.HeaderTitle,
            item.Plan.Action,
            result.Succeeded,
            CreatedSidecar: false,
            Canceled: false,
            result.Error,
            item.Plan.BeforeSnapshot,
            after);
    }

    private static RatingSyncLogWrite? BuildLog(
        ExecutableItem item,
        string sourceLabel,
        XmpRatingSnapshot? before,
        XmpRatingSnapshot? after,
        RatingSyncOutcome outcome)
    {
        if (string.IsNullOrEmpty(item.Row.AssetId)) return null;

        var (beforeState, beforeValue) = ToDatabaseRating(before);
        var (afterState, afterValue) = ToDatabaseRating(after);
        return new RatingSyncLogWrite(
            item.Row.AssetId,
            sourceLabel,
            item.Column.HeaderTitle,
            beforeState,
            beforeValue,
            afterState,
            afterValue,
            outcome);
    }

    private static (PhotoRatingState State, int? Value) ToDatabaseRating(XmpRatingSnapshot? snapshot)
    {
        if (snapshot is not { } value) return (PhotoRatingState.Missing, null);
        return value.State switch
        {
            XmpRatingState.Rated => (PhotoRatingState.Rated, value.Value ?? 0),
            XmpRatingState.Rejected => (PhotoRatingState.Rejected, -1),
            _ => (PhotoRatingState.Missing, null),
        };
    }

    private static RatingSyncItemOutcome CanceledOutcome(ExecutableItem item) =>
        new(
            item.Row.RowId,
            item.Column.Id,
            item.Column.HeaderTitle,
            item.Plan.Action,
            Succeeded: false,
            CreatedSidecar: false,
            Canceled: true,
            Error: null,
            BeforeSnapshot: item.Plan.BeforeSnapshot,
            AfterSnapshot: item.Plan.BeforeSnapshot);

    private static RatingSyncItemOutcome FailedOutcome(ExecutableItem item, Exception exception) =>
        FailedOutcome(item, Platform.StatusMessages.ReasonFor(exception));

    private static RatingSyncItemOutcome FailedOutcome(ExecutableItem item, string error) =>
        new(
            item.Row.RowId,
            item.Column.Id,
            item.Column.HeaderTitle,
            item.Plan.Action,
            Succeeded: false,
            CreatedSidecar: false,
            Canceled: false,
            Error: error,
            BeforeSnapshot: item.Plan.BeforeSnapshot,
            AfterSnapshot: item.Plan.BeforeSnapshot);

    private static RatingSyncCell? FindCell(RatingSyncRow row, string columnId) =>
        row.Cells.TryGetValue(columnId, out var cell) ? cell : null;

    private static RatingSyncCell? FindSidecarCell(RatingSyncRow row, string scopeId)
    {
        foreach (var cell in row.Cells.Values)
        {
            if (cell.Kind == RatingSyncColumnKind.SidecarXmp
                && string.Equals(cell.ScopeId, scopeId, StringComparison.Ordinal))
            {
                return cell;
            }
        }

        return null;
    }

    private static string ResolveStem(RatingSyncRow row, RatingSyncColumn column)
    {
        // 优先取本列目标文件自己的 stem：同目录内可能存在 L3 改名匹配的不同 stem 文件，
        // 回退新建 .xmp 必须精确对应当前目标文件，而不是目录作用域的首文件。
        var cell = FindCell(row, column.Id);
        if (cell?.PreferredSidecarStem is { Length: > 0 } preferredStem)
            return preferredStem;
        if (row.ScopeStems.TryGetValue(column.ScopeId, out var stem) && !string.IsNullOrEmpty(stem))
            return stem;
        if (cell?.File is { } file)
            return System.IO.Path.GetFileNameWithoutExtension(file.Name);
        return row.PrimaryName;
    }

    private static RatingSyncScope ResolveScope(RatingSyncPlan plan, string scopeId) =>
        plan.Workspace.Scopes.First(scope => string.Equals(scope.Id, scopeId, StringComparison.Ordinal));

    private static int ConcurrencyFor(StorageProfile profile) =>
        profile.Tier == StorageAccessTier.LocalFast
            ? Math.Min(4, Math.Max(1, profile.MetadataParallelism))
            : 1;

    private sealed record ExecutableItem(
        RatingSyncRow Row,
        RatingSyncColumn Column,
        RatingSyncPlannedCell Plan,
        int TargetRating,
        string TargetKey,
        int Order);

    private sealed record FileItemResult(
        RatingSyncItemOutcome Outcome,
        RatingSyncLogWrite? Log,
        IReadOnlyList<string> AffectedFileIds,
        string? AffectedFolderId)
    {
        public static FileItemResult Canceled(ExecutableItem item) =>
            new(CanceledOutcome(item), null, Array.Empty<string>(), null);
    }
}
