using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating.Sync;

/// <summary>矩阵同步的作用域类型：本地星级库或一个已载入的目录。</summary>
public enum RatingSyncScopeKind
{
    Database,
    Folder,
}

/// <summary>
/// 矩阵同步作用域：<see cref="RatingSyncScopeKind.Database"/> 恒为第一项；
/// 目录作用域以 <see cref="StorageItemId"/> 去重，<see cref="DisambiguatedName"/> 用于多目录重名时的表头区分。
/// </summary>
public sealed record RatingSyncScope(
    string Id,
    RatingSyncScopeKind Kind,
    string Name,
    string DisambiguatedName,
    IFolderRef? Folder,
    bool IsCurrentMainFolder,
    bool CanRemove,
    StorageProfile Profile)
{
    public const string DatabaseScopeId = "db";
    public const string DatabaseColumnId = "db";
}

/// <summary>矩阵列来源：本地星级库、文件内嵌格式、已存在或可新建的 sidecar、只读协议源。</summary>
public enum RatingSyncColumnKind
{
    Database,
    EmbeddedFormat,
    SidecarXmp,
    Protocol,
}

/// <summary>矩阵列：同一作用域按实际存在的扩展名与 sidecar 拆分；<see cref="HeaderTitle"/> 是列头显示名。</summary>
public sealed record RatingSyncColumn(
    string Id,
    string ScopeId,
    string ScopeName,
    RatingSyncColumnKind Kind,
    string? FormatTag,
    string HeaderTitle,
    bool IsWritable,
    bool HasExistingItems);

/// <summary>逻辑照片行的身份归并形态；歧义与不可识别都不得参与自动写入。</summary>
public enum RatingSyncRowMatchKind
{
    UniqueMatched,
    RenamedMatched,
    Ambiguous,
    Unidentifiable,
}

/// <summary>冲突处理策略：仅补缺、标准覆盖目标、取较高星级。</summary>
public enum RatingSyncConflictPolicy
{
    FillMissingOnly,
    OverwriteTarget,
    KeepHigherRating,
}

/// <summary>矩阵行过滤：全部、仅差异、仅冲突、异常。</summary>
public enum RatingSyncRowFilter
{
    All,
    DifferencesOnly,
    ConflictsOnly,
    AnomaliesOnly,
}

/// <summary>
/// 单元格：一个作用域对该逻辑照片的真实来源状态。
/// <see cref="NoEmbeddedXmpPacket"/> 只在内嵌文件列上为 true，表示预检确认没有 canonical XMP 包。
/// <see cref="Revision"/> 记录扫描时的文件修订（照片/已存在 sidecar），<see cref="DatabaseRevision"/> 记录扫描时的库记录修订号；
/// 执行写入前据此复核来源是否在预览后被外部修改。
/// </summary>
public sealed record RatingSyncCell(
    string ColumnId,
    string ScopeId,
    RatingSyncColumnKind Kind,
    bool Exists,
    IFileRef? File,
    IFolderRef? Folder,
    string? PreferredSidecarStem,
    XmpRatingSnapshot Snapshot,
    bool HasCanonicalXmpPacket,
    bool NoEmbeddedXmpPacket,
    bool IsWritable,
    string? DiagnosticDetail,
    StorageRevision? Revision = null,
    int? DatabaseRevision = null);

/// <summary>
/// 逻辑照片行：跨目录/跨格式按确定性身份归并。
/// <see cref="ScopeStems"/> 记录该行在每个目录作用域下的主文件名 stem，供新建 sidecar 与 XMP 列使用。
/// </summary>
public sealed record RatingSyncRow(
    string RowId,
    string? AssetId,
    PhotoIdentityProbe Identity,
    RatingSyncRowMatchKind MatchKind,
    string PrimaryName,
    DateTime? CaptureWallTime,
    IReadOnlyDictionary<string, RatingSyncCell> Cells,
    IReadOnlyDictionary<string, string> ScopeStems);

/// <summary>
/// 扫描结果矩阵：<see cref="AllColumns"/> 始终包含数据库列与每个目录的 sidecar 列；
/// <see cref="GetVisibleColumns"/> 按“是否允许新建 sidecar”决定 XMP 列是否可见。
/// </summary>
public sealed record RatingSyncWorkspace(
    IReadOnlyList<RatingSyncScope> Scopes,
    IReadOnlyList<RatingSyncColumn> AllColumns,
    IReadOnlyList<RatingSyncRow> Rows,
    DateTime ScannedAtUtc)
{
    public IReadOnlyList<RatingSyncColumn> GetVisibleColumns(bool allowCreateSidecar)
    {
        var result = new List<RatingSyncColumn>(AllColumns.Count);
        foreach (var column in AllColumns)
        {
            if (column.Kind == RatingSyncColumnKind.SidecarXmp
                && !column.HasExistingItems
                && !allowCreateSidecar)
            {
                continue;
            }

            result.Add(column);
        }

        return result;
    }
}

/// <summary>单个目标单元格的执行动作；Unsupported 系列与 SkipAmbiguous 都不可执行。</summary>
public enum RatingSyncCellActionKind
{
    None,
    AlreadySynced,
    WriteEmbedded,
    WriteSidecar,
    CreateSidecar,
    CreateSidecarFallback,
    UpdateExistingSidecarFallback,
    WriteDatabase,
    SkipNoStandard,
    SkipMissingFile,
    SkipMissingSidecar,
    SkipConflict,
    SkipLowerOrEqual,
    SkipAmbiguous,
    UnsupportedNoXmpPacket,
    UnsupportedFormat,
    UnsupportedReadOnly,
    UnsupportedUnidentifiable,
    UnsupportedCorrupt,
}

/// <summary>单个目标单元格的 Dry-Run 计划；<see cref="IsExecutable"/> 为 true 的动作才会在同步时执行。</summary>
public sealed record RatingSyncPlannedCell(
    string RowId,
    string ColumnId,
    RatingSyncCellActionKind Action,
    int? TargetRating,
    XmpRatingSnapshot? BeforeSnapshot,
    string PreviewBadge,
    string? Detail,
    bool IsExecutable);

/// <summary>规划选项：标准列、目标列、冲突策略与是否允许新建 sidecar。</summary>
public sealed record RatingSyncPlanOptions(
    string? StandardColumnId,
    IReadOnlySet<string> TargetColumnIds,
    RatingSyncConflictPolicy ConflictPolicy,
    bool AllowCreateSidecar);

/// <summary>同步计划的底部计数摘要。</summary>
public sealed record RatingSyncPlanSummary(
    int InPlaceWriteCount,
    int CreateSidecarCount,
    int DatabaseWriteCount,
    int SkippedCount,
    int ConflictSkippedCount,
    int UnsupportedOrAmbiguousCount,
    int TotalExecutableCount);

/// <summary>纯内存同步计划；<see cref="PlannedCells"/> 按 <c>(rowId, columnId)</c> 快速索引。</summary>
public sealed record RatingSyncPlan(
    RatingSyncWorkspace Workspace,
    RatingSyncPlanOptions Options,
    IReadOnlyList<RatingSyncColumn> VisibleColumns,
    IReadOnlyDictionary<(string RowId, string ColumnId), RatingSyncPlannedCell> PlannedCells,
    RatingSyncPlanSummary Summary)
{
    public RatingSyncPlannedCell? GetCellPlan(string rowId, string columnId) =>
        PlannedCells.TryGetValue((rowId, columnId), out var cell) ? cell : null;

    /// <summary>按 TOOLS-07 的过滤口径判断一行是否可见；只消费计划动作与单元格真实状态。</summary>
    public bool MatchesFilter(RatingSyncRow row, RatingSyncRowFilter filter)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (filter == RatingSyncRowFilter.All) return true;

        var rowPlans = new List<RatingSyncPlannedCell>();
        foreach (var column in VisibleColumns)
        {
            if (GetCellPlan(row.RowId, column.Id) is { } plan) rowPlans.Add(plan);
        }

        return filter switch
        {
            RatingSyncRowFilter.DifferencesOnly =>
                rowPlans.Exists(plan => plan.IsExecutable) || HasDistinctExistingStates(row, nonzeroOnly: false),
            RatingSyncRowFilter.ConflictsOnly =>
                rowPlans.Exists(plan => plan.Action == RatingSyncCellActionKind.SkipConflict)
                || HasDistinctExistingStates(row, nonzeroOnly: true)
                || row.Cells.Values.Any(cell => cell.Snapshot.State is
                    XmpRatingState.Invalid or XmpRatingState.Conflict or XmpRatingState.Unreadable),
            RatingSyncRowFilter.AnomaliesOnly =>
                row.MatchKind is RatingSyncRowMatchKind.Ambiguous or RatingSyncRowMatchKind.Unidentifiable
                || rowPlans.Exists(plan => IsUnsupported(plan.Action))
                || row.Cells.Values.Any(cell => cell.NoEmbeddedXmpPacket
                    || cell.Snapshot.State is
                        XmpRatingState.Invalid or XmpRatingState.Conflict or XmpRatingState.Unreadable),
            _ => true,
        };
    }

    private static bool IsUnsupported(RatingSyncCellActionKind action) => action is
        RatingSyncCellActionKind.UnsupportedNoXmpPacket
        or RatingSyncCellActionKind.UnsupportedFormat
        or RatingSyncCellActionKind.UnsupportedReadOnly
        or RatingSyncCellActionKind.UnsupportedUnidentifiable
        or RatingSyncCellActionKind.UnsupportedCorrupt;

    /// <summary>
    /// 只比较实际存在单元格（<see cref="RatingSyncCell.Exists"/>）的有效状态；
    /// 未入库的 DB 占位单元格不参与，避免把“库中尚无记录”误判为差异或冲突。
    /// </summary>
    private static bool HasDistinctExistingStates(RatingSyncRow row, bool nonzeroOnly)
    {
        var states = new HashSet<(XmpRatingState State, int? Value)>();
        foreach (var cell in row.Cells.Values)
        {
            if (!cell.Exists) continue;

            if (nonzeroOnly)
            {
                if (cell.Snapshot.ValueOrNull is not { } value) continue;
                if (value == 0) continue;
                states.Add((cell.Snapshot.State, value));
            }
            else
            {
                states.Add((cell.Snapshot.State, cell.Snapshot.ValueOrNull));
            }

            if (states.Count > 1) return true;
        }

        return false;
    }
}

/// <summary>扫描进度：已完成文件数、总文件数与当前目录名。</summary>
public readonly record struct RatingSyncScanProgress(
    int CompletedFiles,
    int TotalFiles,
    string CurrentScopeName);

/// <summary>执行进度：已完成项数、总项数与当前目标标签。</summary>
public readonly record struct RatingSyncExecutionProgress(
    int CompletedItems,
    int TotalItems,
    string CurrentLabel);

/// <summary>单个执行项的最终结果；<see cref="BeforeSnapshot"/> / <see cref="AfterSnapshot"/> 保留来源真实状态。</summary>
public sealed record RatingSyncItemOutcome(
    string RowId,
    string ColumnId,
    string TargetLabel,
    RatingSyncCellActionKind Action,
    bool Succeeded,
    bool CreatedSidecar,
    bool Canceled,
    string? Error,
    XmpRatingSnapshot? BeforeSnapshot,
    XmpRatingSnapshot? AfterSnapshot);

/// <summary>一次同步的完整结果；<see cref="AffectedFileIds"/> / <see cref="AffectedFolderIds"/> 供主屏刷新。</summary>
public sealed record RatingSyncExecutionResult(
    string BatchId,
    int SucceededCount,
    int CreatedSidecarCount,
    int FailedCount,
    int CanceledCount,
    bool WasCanceled,
    IReadOnlyList<RatingSyncItemOutcome> Outcomes,
    IReadOnlyList<string> AffectedFileIds,
    IReadOnlyList<string> AffectedFolderIds,
    bool DatabaseModified);
