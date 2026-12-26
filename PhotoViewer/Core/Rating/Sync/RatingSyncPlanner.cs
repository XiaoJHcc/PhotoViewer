using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating.Sync;

/// <summary>
/// 矩阵同步规划器：纯函数、零 I/O。按 TOOLS-07 与同步计划 §2.4 B 计算每行每目标格的
/// 冲突结果、sidecar 新建/原位更新语义与 Dry-Run 预览徽标。
/// </summary>
public static class RatingSyncPlanner
{
    public static RatingSyncPlan BuildPlan(RatingSyncWorkspace workspace, RatingSyncPlanOptions options)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(options);

        var visibleColumns = workspace.GetVisibleColumns(options.AllowCreateSidecar);
        var visibleById = new Dictionary<string, RatingSyncColumn>(StringComparer.Ordinal);
        foreach (var column in visibleColumns) visibleById[column.Id] = column;

        RatingSyncColumn? standardColumn = options.StandardColumnId != null
            && visibleById.TryGetValue(options.StandardColumnId, out var standard)
                ? standard
                : null;

        var targetColumns = new List<RatingSyncColumn>();
        foreach (var column in visibleColumns)
        {
            if (standardColumn != null && column.Id == standardColumn.Id) continue;
            if (options.TargetColumnIds.Contains(column.Id)) targetColumns.Add(column);
        }

        var planned = new Dictionary<(string RowId, string ColumnId), RatingSyncPlannedCell>();
        foreach (var row in workspace.Rows)
        {
            var standardCell = standardColumn is null ? null : FindCell(row, standardColumn.Id);
            int? standardValue = standardCell?.Snapshot.ValueOrNull;

            foreach (var column in targetColumns)
            {
                var cell = FindCell(row, column.Id);
                var plan = BuildCellPlan(
                    workspace, row, column, standardColumn, standardValue, cell, visibleById, options);
                planned[(row.RowId, column.Id)] = plan;
            }
        }

        return new RatingSyncPlan(
            workspace,
            options,
            visibleColumns,
            planned,
            BuildSummary(planned.Values));
    }

    private static RatingSyncPlannedCell BuildCellPlan(
        RatingSyncWorkspace workspace,
        RatingSyncRow row,
        RatingSyncColumn column,
        RatingSyncColumn? standardColumn,
        int? standardValue,
        RatingSyncCell? cell,
        IReadOnlyDictionary<string, RatingSyncColumn> visibleById,
        RatingSyncPlanOptions options)
    {
        var before = cell?.Snapshot;
        if (standardColumn is null || standardValue is not { } standard)
        {
            return Skip(
                row, column, RatingSyncCellActionKind.SkipNoStandard, null, before,
                Strings.Sync.BadgeNoStandard, Strings.Sync.DetailNoStandard);
        }

        if (row.MatchKind == RatingSyncRowMatchKind.Ambiguous)
        {
            return Skip(
                row, column, RatingSyncCellActionKind.SkipAmbiguous, standard, before,
                Strings.Sync.BadgeAmbiguous, Strings.Sync.DetailAmbiguous);
        }

        if (row.MatchKind == RatingSyncRowMatchKind.Unidentifiable)
        {
            if (column.Kind == RatingSyncColumnKind.Database)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedUnidentifiable, standard, before,
                    Strings.Reason.DatabaseMissingPhotoInfo);
            }

            if (!row.ScopeStems.ContainsKey(column.ScopeId))
            {
                return Skip(
                    row, column, RatingSyncCellActionKind.SkipMissingFile, standard, before,
                    Strings.Sync.BadgeNoFile, Strings.Sync.DetailNoPhotoInScope);
            }
        }

        if (cell is null)
        {
            return Skip(
                row, column, RatingSyncCellActionKind.SkipMissingFile, standard, before,
                Strings.Sync.BadgeNoFile, Strings.Sync.DetailNoPhotoInScope);
        }

        if (!column.IsWritable || !cell.IsWritable)
        {
            var action = column.Kind switch
            {
                RatingSyncColumnKind.Protocol => RatingSyncCellActionKind.UnsupportedReadOnly,
                RatingSyncColumnKind.SidecarXmp => RatingSyncCellActionKind.UnsupportedReadOnly,
                RatingSyncColumnKind.EmbeddedFormat
                    when cell.File != null
                        && !XmpRatingStoreFactory.HasEmbeddedAdapter(cell.File.Name)
                    => RatingSyncCellActionKind.UnsupportedFormat,
                _ => RatingSyncCellActionKind.UnsupportedReadOnly,
            };
            return Unsupported(
                row, column, action, standard, before,
                action == RatingSyncCellActionKind.UnsupportedFormat
                    ? Strings.Sync.DetailEmbeddedUnsupported
                    : Strings.Sync.DetailReadOnlyTarget);
        }

        if (column.Kind == RatingSyncColumnKind.Database)
            return PlanDatabaseCell(row, column, standard, before, options.ConflictPolicy);

        if (column.Kind == RatingSyncColumnKind.SidecarXmp)
            return PlanSidecarCell(row, column, standard, before, cell, options);

        if (column.Kind == RatingSyncColumnKind.EmbeddedFormat)
            return PlanEmbeddedCell(workspace, row, column, standard, before, cell, visibleById, options);

        return Unsupported(
            row, column, RatingSyncCellActionKind.UnsupportedReadOnly, standard, before,
            Strings.Sync.DetailTargetNotWritable);
    }

    private static RatingSyncPlannedCell PlanDatabaseCell(
        RatingSyncRow row,
        RatingSyncColumn column,
        int standard,
        XmpRatingSnapshot? before,
        RatingSyncConflictPolicy policy)
    {
        var decision = Decide(standard, before?.ValueOrNull, policy);
        return FromDecision(
            row,
            column,
            decision,
            standard,
            before,
            RatingSyncCellActionKind.WriteDatabase,
            $"{FormatBefore(before)} → {FormatRating(standard)}",
            detail: null);
    }

    private static RatingSyncPlannedCell PlanEmbeddedCell(
        RatingSyncWorkspace workspace,
        RatingSyncRow row,
        RatingSyncColumn column,
        int standard,
        XmpRatingSnapshot? before,
        RatingSyncCell cell,
        IReadOnlyDictionary<string, RatingSyncColumn> visibleById,
        RatingSyncPlanOptions options)
    {
        if (cell.NoEmbeddedXmpPacket)
        {
            var sidecarColumn = FindSidecarColumn(workspace, column.ScopeId);
            var sidecarCell = sidecarColumn is null ? null : FindCell(row, sidecarColumn.Id);
            // 通过内嵌列间接新建/更新 .xmp 必须先获得对应 XMP 目标列的显式授权：
            // 该列必须可见且可写、被显式勾选为目标，且不能是标准列。
            bool sidecarAuthorized = options.AllowCreateSidecar
                && sidecarColumn is not null
                && visibleById.ContainsKey(sidecarColumn.Id)
                && options.TargetColumnIds.Contains(sidecarColumn.Id)
                && !string.Equals(sidecarColumn.Id, options.StandardColumnId, StringComparison.Ordinal)
                && sidecarColumn.IsWritable;
            if (!sidecarAuthorized)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedNoXmpPacket, standard, before,
                    Strings.Reason.XmpMissingArea);
            }

            if (sidecarCell is not { Exists: true })
            {
                if (cell.Folder?.Capabilities.AtomicCreate != StorageCapability.Supported)
                {
                    return Unsupported(
                        row, column, RatingSyncCellActionKind.UnsupportedReadOnly,
                        standard, sidecarCell?.Snapshot,
                        Strings.Sync.DetailNoCreateSidecarInDir);
                }

                var createDecision = Decide(standard, target: null, options.ConflictPolicy);
                return FromDecision(
                    row,
                    column,
                    createDecision,
                    standard,
                    sidecarCell?.Snapshot,
                    RatingSyncCellActionKind.CreateSidecarFallback,
                    $"+XMP → {FormatRating(standard)}",
                    detail: Strings.Sync.DetailCreateSidecar);
            }

            if (sidecarCell.Snapshot.State is
                XmpRatingState.Invalid or XmpRatingState.Conflict or XmpRatingState.Unreadable)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedCorrupt, standard, sidecarCell.Snapshot,
                    Strings.Sync.DetailSidecarUnreadable);
            }

            if (!sidecarCell.IsWritable
                || (sidecarCell.File?.Capabilities.RandomAccessWrite ?? StorageCapability.Unsupported)
                    == StorageCapability.Unsupported)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedReadOnly,
                    standard, sidecarCell.Snapshot,
                    Strings.Sync.DetailSidecarNotWritable);
            }

            var fallbackDecision = Decide(standard, sidecarCell.Snapshot.ValueOrNull, options.ConflictPolicy);
            return FromDecision(
                row,
                column,
                fallbackDecision,
                standard,
                sidecarCell.Snapshot,
                RatingSyncCellActionKind.UpdateExistingSidecarFallback,
                $"XMP → {FormatRating(standard)}",
                detail: Strings.Sync.DetailUpdateSidecar);
        }

        if (cell.DiagnosticDetail != null
            || cell.Snapshot.State is
                XmpRatingState.Invalid or XmpRatingState.Conflict or XmpRatingState.Unreadable)
        {
            return Unsupported(
                row, column, RatingSyncCellActionKind.UnsupportedCorrupt, standard, before,
                Strings.Sync.DetailEmbeddedUnreadable);
        }

        var decision = Decide(standard, before?.ValueOrNull, options.ConflictPolicy);
        return FromDecision(
            row,
            column,
            decision,
            standard,
            before,
            RatingSyncCellActionKind.WriteEmbedded,
            $"{FormatBefore(before)} → {FormatRating(standard)}",
            detail: null);
    }

    private static RatingSyncPlannedCell PlanSidecarCell(
        RatingSyncRow row,
        RatingSyncColumn column,
        int standard,
        XmpRatingSnapshot? before,
        RatingSyncCell cell,
        RatingSyncPlanOptions options)
    {
        if (cell.Exists)
        {
            if ((cell.File?.Capabilities.RandomAccessWrite ?? StorageCapability.Unsupported)
                == StorageCapability.Unsupported)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedReadOnly, standard, before,
                    Strings.Sync.DetailSidecarNotWritable);
            }

            if (cell.Snapshot.State is
                XmpRatingState.Invalid or XmpRatingState.Conflict or XmpRatingState.Unreadable)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedCorrupt, standard, before,
                    Strings.Sync.DetailSidecarUnreadable);
            }

            var decision = Decide(standard, before?.ValueOrNull, options.ConflictPolicy);
            return FromDecision(
                row,
                column,
                decision,
                standard,
                before,
                RatingSyncCellActionKind.WriteSidecar,
                $"{FormatBefore(before)} → {FormatRating(standard)}",
                detail: null);
        }

        if (options.AllowCreateSidecar)
        {
            if (cell.Folder?.Capabilities.AtomicCreate != StorageCapability.Supported)
            {
                return Unsupported(
                    row, column, RatingSyncCellActionKind.UnsupportedReadOnly, standard, before,
                    Strings.Sync.DetailNoCreateSidecarInDir);
            }

            var createDecision = Decide(standard, target: null, options.ConflictPolicy);
            return FromDecision(
                row,
                column,
                createDecision,
                standard,
                before,
                RatingSyncCellActionKind.CreateSidecar,
                $"+XMP → {FormatRating(standard)}",
                detail: Strings.Sync.DetailCreateSidecar);
        }

        return Skip(
            row, column, RatingSyncCellActionKind.SkipMissingSidecar, standard, before,
            Strings.Sync.BadgeNoXmp, Strings.Sync.DetailSidecarCreationDisabled);
    }

    private enum ConflictDecision
    {
        Write,
        Same,
        Conflict,
        LowerOrEqual,
    }

    private static ConflictDecision Decide(
        int standard,
        int? target,
        RatingSyncConflictPolicy policy)
    {
        if (target is { } current)
        {
            if (current == standard) return ConflictDecision.Same;
            return policy switch
            {
                RatingSyncConflictPolicy.OverwriteTarget => ConflictDecision.Write,
                RatingSyncConflictPolicy.FillMissingOnly =>
                    current == 0 && standard != 0
                        ? ConflictDecision.Write
                        : ConflictDecision.Conflict,
                RatingSyncConflictPolicy.KeepHigherRating =>
                    standard > current
                        ? ConflictDecision.Write
                        : ConflictDecision.LowerOrEqual,
                _ => ConflictDecision.Conflict,
            };
        }

        return policy switch
        {
            RatingSyncConflictPolicy.OverwriteTarget => ConflictDecision.Write,
            RatingSyncConflictPolicy.FillMissingOnly =>
                standard != 0 ? ConflictDecision.Write : ConflictDecision.Same,
            RatingSyncConflictPolicy.KeepHigherRating =>
                standard > 0 ? ConflictDecision.Write : ConflictDecision.Same,
            _ => ConflictDecision.Same,
        };
    }

    private static RatingSyncPlannedCell FromDecision(
        RatingSyncRow row,
        RatingSyncColumn column,
        ConflictDecision decision,
        int standard,
        XmpRatingSnapshot? before,
        RatingSyncCellActionKind writeAction,
        string writePreview,
        string? detail)
    {
        return decision switch
        {
            ConflictDecision.Write => new RatingSyncPlannedCell(
                row.RowId, column.Id, writeAction, standard, before, writePreview, detail, IsExecutable: true),
            ConflictDecision.Same => new RatingSyncPlannedCell(
                row.RowId, column.Id, RatingSyncCellActionKind.AlreadySynced, standard, before,
                Strings.Sync.BadgeSynced, detail, IsExecutable: false),
            ConflictDecision.Conflict => new RatingSyncPlannedCell(
                row.RowId, column.Id, RatingSyncCellActionKind.SkipConflict, standard, before,
                Strings.Sync.BadgeConflict, Strings.Sync.DetailTargetConflict, IsExecutable: false),
            _ => new RatingSyncPlannedCell(
                row.RowId, column.Id, RatingSyncCellActionKind.SkipLowerOrEqual, standard, before,
                Strings.Sync.BadgeSkip, Strings.Sync.DetailTargetHigherOrEqual, IsExecutable: false),
        };
    }

    private static RatingSyncCell? FindCell(RatingSyncRow row, string columnId) =>
        row.Cells.TryGetValue(columnId, out var cell) ? cell : null;

    private static RatingSyncColumn? FindSidecarColumn(
        RatingSyncWorkspace workspace,
        string scopeId)
    {
        foreach (var column in workspace.AllColumns)
        {
            if (column.Kind == RatingSyncColumnKind.SidecarXmp
                && string.Equals(column.ScopeId, scopeId, StringComparison.Ordinal))
            {
                return column;
            }
        }

        return null;
    }

    private static RatingSyncPlannedCell Skip(
        RatingSyncRow row,
        RatingSyncColumn column,
        RatingSyncCellActionKind action,
        int? target,
        XmpRatingSnapshot? before,
        string badge,
        string? detail) =>
        new(row.RowId, column.Id, action, target, before, badge, detail, IsExecutable: false);

    private static RatingSyncPlannedCell Unsupported(
        RatingSyncRow row,
        RatingSyncColumn column,
        RatingSyncCellActionKind action,
        int? target,
        XmpRatingSnapshot? before,
        string detail) =>
        new(row.RowId, column.Id, action, target, before, Strings.Sync.BadgeUnsupported, detail,
            IsExecutable: false);

    private static string FormatBefore(XmpRatingSnapshot? before) =>
        before?.ValueOrNull is { } value ? FormatRating(value) : Strings.Rating.StateMissing;

    private static string FormatRating(int rating) =>
        rating < 0 ? "-1" : "★" + rating.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static RatingSyncPlanSummary BuildSummary(IEnumerable<RatingSyncPlannedCell> cells)
    {
        int inPlaceWriteCount = 0;
        int createSidecarCount = 0;
        int databaseWriteCount = 0;
        int skippedCount = 0;
        int conflictSkippedCount = 0;
        int unsupportedOrAmbiguousCount = 0;

        foreach (var cell in cells)
        {
            switch (cell.Action)
            {
                case RatingSyncCellActionKind.WriteEmbedded:
                case RatingSyncCellActionKind.WriteSidecar:
                case RatingSyncCellActionKind.UpdateExistingSidecarFallback:
                    inPlaceWriteCount++;
                    break;
                case RatingSyncCellActionKind.CreateSidecar:
                case RatingSyncCellActionKind.CreateSidecarFallback:
                    createSidecarCount++;
                    break;
                case RatingSyncCellActionKind.WriteDatabase:
                    databaseWriteCount++;
                    break;
                case RatingSyncCellActionKind.AlreadySynced:
                case RatingSyncCellActionKind.SkipNoStandard:
                case RatingSyncCellActionKind.SkipMissingFile:
                case RatingSyncCellActionKind.SkipMissingSidecar:
                    skippedCount++;
                    break;
                case RatingSyncCellActionKind.SkipConflict:
                case RatingSyncCellActionKind.SkipLowerOrEqual:
                    conflictSkippedCount++;
                    break;
                case RatingSyncCellActionKind.SkipAmbiguous:
                case RatingSyncCellActionKind.UnsupportedNoXmpPacket:
                case RatingSyncCellActionKind.UnsupportedFormat:
                case RatingSyncCellActionKind.UnsupportedReadOnly:
                case RatingSyncCellActionKind.UnsupportedUnidentifiable:
                case RatingSyncCellActionKind.UnsupportedCorrupt:
                    unsupportedOrAmbiguousCount++;
                    break;
            }
        }

        return new RatingSyncPlanSummary(
            inPlaceWriteCount,
            createSidecarCount,
            databaseWriteCount,
            skippedCount,
            conflictSkippedCount,
            unsupportedOrAmbiguousCount,
            inPlaceWriteCount + createSidecarCount + databaseWriteCount);
    }
}
