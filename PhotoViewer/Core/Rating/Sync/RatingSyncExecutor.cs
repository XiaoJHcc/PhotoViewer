using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Collections.Concurrent;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating.Sync;

/// <summary>
/// 矩阵同步执行器：只执行用户勾选的目标列，复用安全原位写底座，按目标目录介质画像限流。
/// 取消只拦截尚未进入物理写入的下一项；已开始的单文件写入传入 <see cref="CancellationToken.None"/>，
/// 完成提交/校验/恢复后再退出。写入前重新复核标准来源与目标来源未发生外部变化，
/// 物理写入与失败真值重读纳入 <see cref="DiskWriteTracker"/> 不可取消区间。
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
        var batchItems = new List<(ExecutableItem Item, RatingSyncDatabaseWrite Write)>();
        if (databaseCanceled)
        {
            foreach (var item in databaseItems)
            {
                outcomes.Add(CanceledOutcome(item));
                ReportProgress(item);
            }
        }
        else
        {
            foreach (var item in databaseItems)
            {
                try
                {
                    await VerifyStandardSourceAsync(plan, item, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    outcomes.Add(await FailedDatabaseOutcomeAsync(item, exception).ConfigureAwait(false));
                    ReportProgress(item);
                    continue;
                }

                int target = item.TargetRating;
                var dbCell = FindCell(item.Row, item.Column.Id);
                var write = new RatingSyncDatabaseWrite(
                    item.Row.AssetId,
                    item.Row.Identity,
                    sourceLabel,
                    item.Column.HeaderTitle,
                    target < 0 ? PhotoRatingState.Rejected : PhotoRatingState.Rated,
                    target)
                {
                    ExpectedRevision = dbCell?.DatabaseRevision,
                    ExpectedState = dbCell is { Exists: true } ? ToDatabaseState(dbCell.Snapshot.State) : null,
                    ExpectedValue = dbCell is { Exists: true } ? dbCell.Snapshot.ValueOrNull : null,
                    CheckExpectedMissing = dbCell is null || !dbCell.Exists,
                };
                batchItems.Add((item, write));
            }
        }

        if (batchItems.Count > 0 || hasAuditLogs)
        {
            var writes = batchItems.Select(entry => entry.Write).ToList();
            try
            {
                var results = await PhotoLibraryDatabase.ApplySyncBatchAsync(
                        batchId, writes, additionalLogs.ToArray(), CancellationToken.None)
                    .ConfigureAwait(false);

                for (int i = 0; i < batchItems.Count; i++)
                {
                    var item = batchItems[i].Item;
                    var result = i < results.Count ? results[i] : null;
                    var outcome = await CreateDatabaseOutcomeAsync(item, result).ConfigureAwait(false);
                    outcomes.Add(outcome);
                    if (outcome.Succeeded) databaseModified = true;
                    ReportProgress(item);
                }
            }
            catch (OperationCanceledException)
            {
                foreach (var entry in batchItems)
                {
                    outcomes.Add(CanceledOutcome(entry.Item));
                    ReportProgress(entry.Item);
                }
            }
            catch (Exception exception)
            {
                foreach (var entry in batchItems)
                {
                    outcomes.Add(await FailedDatabaseOutcomeAsync(entry.Item, exception).ConfigureAwait(false));
                    ReportProgress(entry.Item);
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

        if (items.Count <= 1) return items;

        // 同一行同一作用域内多个逻辑列可能指向同一物理目标（内嵌列回退与 XMP 列）：
        // 优先保留直接的 XMP 列动作并跳过冗余回退，保证物理文件每次同步只写一次。
        return items
            .GroupBy(DedupeKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderBy(item => IsFallbackAction(item.Plan.Action) ? 1 : 0)
                .ThenBy(item => item.Order)
                .First())
            .OrderBy(item => item.Order)
            .ToList();
    }

    private static string DedupeKey(ExecutableItem item) =>
        item.Row.RowId + "\u0001" + item.Column.ScopeId + "\u0001" + item.TargetKey;

    private static bool IsFallbackAction(RatingSyncCellActionKind action) => action is
        RatingSyncCellActionKind.CreateSidecarFallback
        or RatingSyncCellActionKind.UpdateExistingSidecarFallback;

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

        IDisposable? writeScope = null;
        bool touchedDisk = false;
        IFileRef? touchedFile = null;
        XmpRatingSource touchedSourceKind = XmpRatingSource.Embedded;
        string? pendingSidecarName = null;
        IFolderRef? pendingSidecarFolder = null;

        try
        {
            if (IsSidecarAction(item.Plan.Action)
                && !IsSidecarTargetAuthorized(plan, item.Column.ScopeId))
            {
                throw new StorageException(StorageError.Unsupported, Strings.Reason.AccessOrWriteDenied);
            }

            await VerifyStandardSourceAsync(plan, item, cancellationToken).ConfigureAwait(false);

            XmpRatingSnapshot after;
            bool createdSidecar = false;
            IFileRef writtenFile;

            switch (item.Plan.Action)
            {
                case RatingSyncCellActionKind.WriteEmbedded:
                {
                    var file = FindCell(item.Row, item.Column.Id)?.File
                        ?? throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
                    touchedFile = file;
                    touchedSourceKind = XmpRatingSource.Embedded;
                    await VerifyEmbeddedTargetAsync(item, file, cancellationToken).ConfigureAwait(false);

                    var store = XmpRatingStoreFactory.Create(file);
                    var preparation = await store
                        .PrepareAsync(target, safeMode, cancellationToken)
                        .ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                        return FileItemResult.Canceled(item);

                    writeScope = DiskWriteTracker.TryBegin();
                    if (writeScope is null)
                        return FileItemResult.Canceled(item);
                    touchedDisk = true;

                    var receipt = await store
                        .CommitAsync(preparation, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (receipt.Failure != null)
                    {
                        LogChannel.LogError(
                            "[RatingSync] rating write failed ({FileName}): {Reason}",
                            file.Name,
                            receipt.Failure);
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
                    touchedFile = sidecar;
                    touchedSourceKind = XmpRatingSource.Sidecar;
                    await VerifySidecarTargetAsync(item, sidecar, cancellationToken).ConfigureAwait(false);

                    var store = XmpRatingStoreFactory.CreateSidecar(sidecar);
                    var preparation = await store
                        .PrepareAsync(target, safeMode, cancellationToken)
                        .ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                        return FileItemResult.Canceled(item);

                    writeScope = DiskWriteTracker.TryBegin();
                    if (writeScope is null)
                        return FileItemResult.Canceled(item);
                    touchedDisk = true;

                    var receipt = await store
                        .CommitAsync(preparation, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (receipt.Failure != null)
                    {
                        LogChannel.LogError(
                            "[RatingSync] rating write failed ({FileName}): {Reason}",
                            sidecar.Name,
                            receipt.Failure);
                        throw new StorageException(StorageError.IoError, receipt.Failure);
                    }

                    after = receipt.After;
                    writtenFile = sidecar;
                    break;
                }

                case RatingSyncCellActionKind.CreateSidecar:
                case RatingSyncCellActionKind.CreateSidecarFallback:
                {
                    var scope = ResolveScope(plan, item.Column.ScopeId);
                    var folder = scope.Folder
                        ?? throw new StorageException(StorageError.ObjectGone, Strings.Reason.FolderNotFound);
                    if (folder.Capabilities.AtomicCreate != StorageCapability.Supported)
                        throw new StorageException(StorageError.Unsupported, Strings.Sync.DetailNoCreateSidecarInDir);

                    string sidecarName = ResolveStem(item.Row, item.Column) + ".xmp";
                    var existing = await XmpSidecarDiscovery
                        .FindInFolderForWriteAsync(folder, sidecarName, cancellationToken)
                        .ConfigureAwait(false);
                    if (existing.Count > 0)
                        throw StorageException.ChangedExternally(sidecarName);

                    if (cancellationToken.IsCancellationRequested)
                        return FileItemResult.Canceled(item);

                    byte[] bytes = MinimalXmpSidecarBuilder.BuildBytes(target);
                    pendingSidecarName = sidecarName;
                    pendingSidecarFolder = folder;
                    touchedSourceKind = XmpRatingSource.Sidecar;
                    writeScope = DiskWriteTracker.TryBegin();
                    if (writeScope is null)
                        return FileItemResult.Canceled(item);
                    touchedDisk = true;

                    var created = await folder
                        .CreateFileWithContentAsync(
                            sidecarName,
                            (stream, token) => stream.WriteAsync(bytes, token).AsTask(),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    touchedFile = created;
                    pendingSidecarName = null;
                    pendingSidecarFolder = null;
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
                    writtenFile = created;
                    createdSidecar = true;
                    break;
                }

                default:
                    throw new InvalidOperationException(Strings.Reason.StorageUnsupported);
            }

            var (affectedFileIds, affectedFolderId) = await CollectAffectedAndInvalidateAsync(
                    plan, item, writtenFile)
                .ConfigureAwait(false);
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
                affectedFileIds,
                affectedFolderId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return FileItemResult.Canceled(item);
        }
        catch (Exception exception)
        {
            // 失败后必须重读实际磁盘真值并失效受影响文件与目录，绝不以写入前快照冒充盘面。
            var failureFile = touchedFile;
            if (failureFile is null)
            {
                var (candidate, kind) = ResolveFailureTarget(item);
                failureFile = candidate;
                if (candidate is not null) touchedSourceKind = kind;
            }

            if (failureFile is null
                && pendingSidecarName is null
                && item.Plan.Action is
                    RatingSyncCellActionKind.CreateSidecar or RatingSyncCellActionKind.CreateSidecarFallback)
            {
                var scope = ResolveScope(plan, item.Column.ScopeId);
                if (scope.Folder is { } folder)
                {
                    pendingSidecarFolder = folder;
                    pendingSidecarName = ResolveStem(item.Row, item.Column) + ".xmp";
                    touchedSourceKind = XmpRatingSource.Sidecar;
                }
            }

            var truth = await CollectFailureTruthAsync(
                    plan,
                    item,
                    failureFile,
                    touchedSourceKind,
                    pendingSidecarName,
                    pendingSidecarFolder,
                    exception,
                    touchedDisk)
                .ConfigureAwait(false);
            var failedOutcome = new RatingSyncItemOutcome(
                item.Row.RowId,
                item.Column.Id,
                item.Column.HeaderTitle,
                item.Plan.Action,
                Succeeded: false,
                CreatedSidecar: false,
                Canceled: false,
                Error: Platform.StatusMessages.ReasonFor(exception),
                BeforeSnapshot: before,
                AfterSnapshot: truth.After);
            return new FileItemResult(
                failedOutcome,
                BuildLog(item, sourceLabel, before, truth.After, RatingSyncOutcome.Failed),
                truth.AffectedFileIds,
                truth.FolderId);
        }
        finally
        {
            writeScope?.Dispose();
        }
    }

    private static (IFileRef? File, XmpRatingSource Kind) ResolveFailureTarget(ExecutableItem item) =>
        item.Plan.Action switch
        {
            RatingSyncCellActionKind.WriteEmbedded => (
                FindCell(item.Row, item.Column.Id)?.File, XmpRatingSource.Embedded),
            RatingSyncCellActionKind.WriteSidecar or RatingSyncCellActionKind.UpdateExistingSidecarFallback => (
                FindSidecarCell(item.Row, item.Column.ScopeId)?.File, XmpRatingSource.Sidecar),
            _ => (null, XmpRatingSource.Sidecar),
        };

    /// <summary>
    /// 写入前复核标准来源未被外部替换或改写：数据库标准复核记录修订号与状态取值，
    /// 文件标准复核修订、当前星级与（修订变化时）照片身份。任何变化都使旧计划失效。
    /// </summary>
    private static async Task VerifyStandardSourceAsync(
        RatingSyncPlan plan,
        ExecutableItem item,
        CancellationToken cancellationToken)
    {
        string? standardColumnId = plan.Options.StandardColumnId;
        if (string.IsNullOrEmpty(standardColumnId))
            throw StorageException.ChangedExternally(item.Row.PrimaryName);

        RatingSyncColumn? standardColumn = null;
        foreach (var column in plan.Workspace.AllColumns)
        {
            if (!string.Equals(column.Id, standardColumnId, StringComparison.Ordinal)) continue;
            standardColumn = column;
            break;
        }

        if (standardColumn is null
            || !item.Row.Cells.TryGetValue(standardColumnId, out var standardCell))
        {
            throw StorageException.ChangedExternally(item.Row.PrimaryName);
        }

        string name = standardCell.File?.Name ?? item.Row.PrimaryName;
        if (standardCell.Snapshot.ValueOrNull is null)
            throw StorageException.ChangedExternally(name);

        switch (standardColumn.Kind)
        {
            case RatingSyncColumnKind.Database:
            {
                if (string.IsNullOrEmpty(item.Row.AssetId))
                    throw StorageException.ChangedExternally(name);
                var current = await PhotoLibraryDatabase
                    .GetRatingAsync(item.Row.AssetId!, cancellationToken)
                    .ConfigureAwait(false);
                if (!MatchesDatabaseCell(standardCell, current))
                    throw StorageException.ChangedExternally(name);
                break;
            }

            case RatingSyncColumnKind.EmbeddedFormat:
            {
                var file = standardCell.File ?? throw StorageException.ChangedExternally(name);
                var properties = await file
                    .GetBasicPropertiesAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!properties.Exists)
                    throw StorageException.ChangedExternally(file.Name);

                var current = await RatingSourceReader
                    .ReadEmbeddedAsync(file, cancellationToken)
                    .ConfigureAwait(false);
                if (!SameRatingSnapshot(current, standardCell.Snapshot))
                    throw StorageException.ChangedExternally(file.Name);

                if (standardCell.Revision is { } expectedRevision
                    && !RevisionMatches(expectedRevision, properties, file.Profile.RevisionTimeTolerance))
                {
                    var probe = await ExifLoader
                        .LoadIdentityProbeAsync(file, cancellationToken)
                        .ConfigureAwait(false);
                    if (probe is null || !IdentityMatchesRow(probe.Value.Identity, item.Row))
                        throw StorageException.ChangedExternally(file.Name);
                }

                break;
            }

            case RatingSyncColumnKind.Protocol:
            {
                var file = standardCell.File ?? throw StorageException.ChangedExternally(name);
                var properties = await file
                    .GetBasicPropertiesAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!properties.Exists)
                    throw StorageException.ChangedExternally(file.Name);

                var probe = await ExifLoader
                    .LoadIdentityProbeAsync(file, cancellationToken)
                    .ConfigureAwait(false);
                if (probe is null || !SameRatingSnapshot(probe.Value.Embedded, standardCell.Snapshot))
                    throw StorageException.ChangedExternally(file.Name);
                break;
            }

            case RatingSyncColumnKind.SidecarXmp:
            {
                var file = standardCell.File ?? throw StorageException.ChangedExternally(name);
                var properties = await file
                    .GetBasicPropertiesAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!properties.Exists)
                    throw StorageException.ChangedExternally(file.Name);

                var state = await RatingSourceReader
                    .ReadSidecarAsync(file, cancellationToken)
                    .ConfigureAwait(false);
                if (!SameRatingSnapshot(state.Snapshot, standardCell.Snapshot))
                    throw StorageException.ChangedExternally(file.Name);
                break;
            }
        }
    }

    /// <summary>
    /// 写入前复核内嵌目标：文件消失按 ObjectGone；修订变化或当前星级与扫描快照不同按外部修改中止，
    /// 即使策略为“标准覆盖”也不得用过期计划覆盖预览后的新值。
    /// </summary>
    private static async Task VerifyEmbeddedTargetAsync(
        ExecutableItem item,
        IFileRef file,
        CancellationToken cancellationToken)
    {
        var cell = FindCell(item.Row, item.Column.Id);
        var properties = await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
        if (cell?.Revision is { } expectedRevision
            && !RevisionMatches(expectedRevision, properties, file.Profile.RevisionTimeTolerance))
        {
            throw StorageException.ChangedExternally(file.Name);
        }

        var probe = await XmpRatingReader
            .ProbeEmbeddedAsync(file, cancellationToken)
            .ConfigureAwait(false);
        if (probe.XmpDirectoryCount > 1 || probe.HasExtendedXmp || probe.HasNullMeta)
        {
            throw new StorageException(
                StorageError.Unsupported,
                Strings.Reason.XmpMultiplePackets);
        }

        if (cell is { } scanned && !SameRatingSnapshot(probe.Snapshot, scanned.Snapshot))
            throw StorageException.ChangedExternally(file.Name);
    }

    /// <summary>写入前复核 sidecar 目标：消失、修订变化或当前星级与扫描快照不同均按外部修改中止。</summary>
    private static async Task VerifySidecarTargetAsync(
        ExecutableItem item,
        IFileRef sidecar,
        CancellationToken cancellationToken)
    {
        var cell = FindSidecarCell(item.Row, item.Column.ScopeId);
        var properties = await sidecar.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists)
            throw StorageException.ChangedExternally(sidecar.Name);
        if (cell?.Revision is { } expectedRevision
            && !RevisionMatches(expectedRevision, properties, sidecar.Profile.RevisionTimeTolerance))
        {
            throw StorageException.ChangedExternally(sidecar.Name);
        }

        var state = await RatingSourceReader
            .ReadSidecarAsync(sidecar, cancellationToken)
            .ConfigureAwait(false);
        if (cell is { } scanned && !SameRatingSnapshot(state.Snapshot, scanned.Snapshot))
            throw StorageException.ChangedExternally(sidecar.Name);
    }

    private static bool MatchesDatabaseCell(RatingSyncCell cell, PhotoRatingRecord? current)
    {
        if (cell.DatabaseRevision is { } expectedRevision)
        {
            if (current is null || current.Revision != expectedRevision) return false;
        }
        else if (current is not null)
        {
            return false;
        }

        return SameRatingSnapshot(ToDatabaseSnapshot(current), cell.Snapshot);
    }

    private static bool IdentityMatchesRow(PhotoIdentityProbe current, RatingSyncRow row)
    {
        if (!current.HasValidCaptureIdentity) return false;
        var aliases = new List<string>();
        foreach (var stem in row.ScopeStems.Values)
        {
            if (!string.IsNullOrEmpty(stem)) aliases.Add(stem);
        }

        foreach (var cell in row.Cells.Values)
        {
            if (cell.PreferredSidecarStem is { Length: > 0 } stem) aliases.Add(stem);
        }

        var match = PhotoIdentityMatcher.Match(
            current,
            new[] { new PhotoIdentityCandidate(row.RowId, row.Identity, aliases) });
        return match.Kind is PhotoIdentityMatchKind.ExactUnique
            or PhotoIdentityMatchKind.FullSignature
            or PhotoIdentityMatchKind.RenamedExact;
    }

    private static bool SameRatingSnapshot(XmpRatingSnapshot left, XmpRatingSnapshot right) =>
        left.State == right.State && left.Value == right.Value;

    private static bool RevisionMatches(
        StorageRevision expected,
        StorageItemBasicProperties properties,
        TimeSpan tolerance)
    {
        var current = properties.Revision;
        if (current is null)
        {
            long? size = properties.Size is { } raw ? checked((long)raw) : null;
            current = new StorageRevision(size, properties.DateModified);
        }

        return expected.Matches(current.Value, tolerance);
    }

    private static bool IsSidecarAction(RatingSyncCellActionKind action) => action is
        RatingSyncCellActionKind.WriteSidecar
        or RatingSyncCellActionKind.CreateSidecar
        or RatingSyncCellActionKind.CreateSidecarFallback
        or RatingSyncCellActionKind.UpdateExistingSidecarFallback;

    /// <summary>防御性授权校验：任何 sidecar 写入都必须对应可写、可见、被显式勾选且非标准的 XMP 目标列。</summary>
    private static bool IsSidecarTargetAuthorized(RatingSyncPlan plan, string scopeId)
    {
        RatingSyncColumn? sidecarColumn = null;
        foreach (var column in plan.Workspace.AllColumns)
        {
            if (column.Kind == RatingSyncColumnKind.SidecarXmp
                && string.Equals(column.ScopeId, scopeId, StringComparison.Ordinal))
            {
                sidecarColumn = column;
                break;
            }
        }

        if (sidecarColumn is null || !sidecarColumn.IsWritable) return false;
        if (!plan.Options.TargetColumnIds.Contains(sidecarColumn.Id)) return false;
        if (string.Equals(sidecarColumn.Id, plan.Options.StandardColumnId, StringComparison.Ordinal))
            return false;
        foreach (var column in plan.VisibleColumns)
        {
            if (string.Equals(column.Id, sidecarColumn.Id, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static async Task<(IReadOnlyList<string> FileIds, string? FolderId)> CollectAffectedAndInvalidateAsync(
        RatingSyncPlan plan,
        ExecutableItem item,
        IFileRef? extraFile)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cell in item.Row.Cells.Values)
        {
            if (!string.Equals(cell.ScopeId, item.Column.ScopeId, StringComparison.Ordinal)) continue;
            if (cell.File != null) files.Add(cell.File.StorageId.Value);
        }

        if (extraFile != null) files.Add(extraFile.StorageId.Value);

        foreach (var fileId in files)
        {
            try
            {
                await IoMetadataCacheDatabase
                    .InvalidateStorageAsync(fileId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 缓存失效属于刷新提示；写盘结果不因缓存数据库不可用而改变。
            }
        }

        return (files.ToArray(), ResolveScope(plan, item.Column.ScopeId).Folder?.StorageId.Value);
    }

    private static async Task<FailureTruth> CollectFailureTruthAsync(
        RatingSyncPlan plan,
        ExecutableItem item,
        IFileRef? touchedFile,
        XmpRatingSource touchedSourceKind,
        string? pendingSidecarName,
        IFolderRef? pendingSidecarFolder,
        Exception exception,
        bool touchedDisk)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<IFileRef>? pendingSidecars = null;
        bool discoveryFailed = false;
        if (touchedFile is null
            && pendingSidecarFolder is not null
            && !string.IsNullOrEmpty(pendingSidecarName))
        {
            try
            {
                pendingSidecars = await XmpSidecarDiscovery
                    .FindInFolderAsync(pendingSidecarFolder, pendingSidecarName, CancellationToken.None)
                    .ConfigureAwait(false);
                if (pendingSidecars.Count == 1) touchedFile = pendingSidecars[0];
            }
            catch (Exception)
            {
                discoveryFailed = true;
            }
        }

        foreach (var cell in item.Row.Cells.Values)
        {
            if (!string.Equals(cell.ScopeId, item.Column.ScopeId, StringComparison.Ordinal)) continue;
            if (cell.File != null) affected.Add(cell.File.StorageId.Value);
        }

        if (touchedFile != null) affected.Add(touchedFile.StorageId.Value);
        if (pendingSidecars is { Count: > 1 })
        {
            foreach (var sidecar in pendingSidecars) affected.Add(sidecar.StorageId.Value);
        }

        XmpRatingSnapshot after;
        if (touchedFile != null)
        {
            after = await ReadActualTruthAsync(touchedFile, touchedSourceKind).ConfigureAwait(false);
        }
        else if (pendingSidecars is { Count: > 1 })
        {
            after = new XmpRatingSnapshot(
                XmpRatingState.Conflict,
                null,
                XmpRatingSource.Sidecar,
                XmpSidecarDiscovery.AmbiguousSidecarReason);
        }
        else if (touchedSourceKind == XmpRatingSource.Sidecar
            && pendingSidecarName is not null
            && pendingSidecarFolder is not null
            && !discoveryFailed)
        {
            // 新建失败且磁盘上确实没有落位的同名 sidecar：真值为缺失。
            after = XmpRatingSnapshot.Missing(XmpRatingSource.Sidecar);
        }
        else if (touchedDisk)
        {
            after = XmpRatingSnapshot.Unreadable(
                touchedSourceKind,
                Platform.StatusMessages.ReasonFor(exception));
        }
        else
        {
            after = item.Plan.BeforeSnapshot
                ?? FindCell(item.Row, item.Column.Id)?.Snapshot
                ?? XmpRatingSnapshot.Missing(touchedSourceKind);
        }

        foreach (var fileId in affected)
        {
            try
            {
                await IoMetadataCacheDatabase
                    .InvalidateStorageAsync(fileId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 失败路径仍以实际磁盘真值报告，缓存失效异常不覆盖原始失败。
            }
        }

        return new FailureTruth(
            after,
            affected.ToArray(),
            ResolveScope(plan, item.Column.ScopeId).Folder?.StorageId.Value);
    }

    private static async Task<XmpRatingSnapshot> ReadActualTruthAsync(
        IFileRef file,
        XmpRatingSource kind)
    {
        try
        {
            if (kind == XmpRatingSource.Sidecar)
            {
                var state = await RatingSourceReader
                    .ReadSidecarAsync(file, CancellationToken.None)
                    .ConfigureAwait(false);
                return state.Snapshot;
            }

            return await RatingSourceReader
                .ReadEmbeddedAsync(file, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return XmpRatingSnapshot.Unreadable(
                kind,
                Platform.StatusMessages.ReasonFor(exception));
        }
    }

    private static async Task<RatingSyncItemOutcome> CreateDatabaseOutcomeAsync(
        ExecutableItem item,
        RatingSyncDatabaseWriteOutcome? result)
    {
        if (result is null) return FailedOutcome(item, Strings.Reason.DatabaseNoResult);

        XmpRatingSnapshot after;
        if (result.Succeeded)
        {
            after = new XmpRatingSnapshot(
                item.TargetRating < 0 ? XmpRatingState.Rejected : XmpRatingState.Rated,
                item.TargetRating,
                XmpRatingSource.Database);
        }
        else
        {
            after = await ReadDatabaseTruthAsync(item).ConfigureAwait(false);
        }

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

    private static async Task<RatingSyncItemOutcome> FailedDatabaseOutcomeAsync(
        ExecutableItem item,
        Exception exception)
    {
        var after = await ReadDatabaseTruthAsync(item).ConfigureAwait(false);
        return new RatingSyncItemOutcome(
            item.Row.RowId,
            item.Column.Id,
            item.Column.HeaderTitle,
            item.Plan.Action,
            Succeeded: false,
            CreatedSidecar: false,
            Canceled: false,
            Error: Platform.StatusMessages.ReasonFor(exception),
            BeforeSnapshot: item.Plan.BeforeSnapshot,
            AfterSnapshot: after);
    }

    private static async Task<XmpRatingSnapshot> ReadDatabaseTruthAsync(ExecutableItem item)
    {
        if (string.IsNullOrEmpty(item.Row.AssetId))
            return XmpRatingSnapshot.Missing(XmpRatingSource.Database);
        try
        {
            var record = await PhotoLibraryDatabase
                .GetRatingAsync(item.Row.AssetId!, CancellationToken.None)
                .ConfigureAwait(false);
            return ToDatabaseSnapshot(record);
        }
        catch (Exception exception)
        {
            return XmpRatingSnapshot.Unreadable(
                XmpRatingSource.Database,
                Platform.StatusMessages.ReasonFor(exception));
        }
    }

    private static PhotoRatingState ToDatabaseState(XmpRatingState state) => state switch
    {
        XmpRatingState.Rated => PhotoRatingState.Rated,
        XmpRatingState.Rejected => PhotoRatingState.Rejected,
        _ => PhotoRatingState.Missing,
    };

    private static XmpRatingSnapshot ToDatabaseSnapshot(PhotoRatingRecord? rating)
    {
        if (rating is null)
            return new XmpRatingSnapshot(XmpRatingState.Missing, null, XmpRatingSource.Database);

        return rating.State switch
        {
            PhotoRatingState.Rated => new XmpRatingSnapshot(
                XmpRatingState.Rated, rating.Value, XmpRatingSource.Database),
            PhotoRatingState.Rejected => new XmpRatingSnapshot(
                XmpRatingState.Rejected, -1, XmpRatingSource.Database),
            _ => new XmpRatingSnapshot(XmpRatingState.Missing, null, XmpRatingSource.Database),
        };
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

    private readonly record struct FailureTruth(
        XmpRatingSnapshot After,
        IReadOnlyList<string> AffectedFileIds,
        string? FolderId);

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
