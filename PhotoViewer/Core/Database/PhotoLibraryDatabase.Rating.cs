using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Database;

public static partial class PhotoLibraryDatabase
{
    private const string ClosingRejectedMessage = "应用正在关闭，已拒绝新的星级库写入";

    /// <summary>契约自检同步点：批量同步事务已进入写盘区间、提交前触发；生产为 null。</summary>
    internal static Func<Task>? SyncBatchWriteEnteredForTest { get; set; }

    /// <summary>
    /// 读取本地星级记录；返回 null 表示该资产从未入库星级（未入库态），
    /// <see cref="PhotoRatingState.Missing"/> 表示用户显式清除过。
    /// </summary>
    public static async Task<PhotoRatingRecord?> GetRatingAsync(
        string assetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(assetId);
        Initialize();
        if (_readOnly) return null;

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT rating_state, rating_value, updated_at_utc, origin_kind, origin_device, revision
            FROM asset_ratings
            WHERE asset_id = $id
            LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

        return new PhotoRatingRecord(
            assetId,
            ParseState(reader.GetInt32(0)),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            ParseUtc(reader.GetString(2)),
            ParseOrigin(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5));
    }

    /// <summary>
    /// 写入本地星级并递增 revision；首次写入 revision=1，之后每次更新加一。
    /// </summary>
    /// <returns>写入后的 revision。</returns>
    public static Task<int> SetRatingAsync(
        string assetId,
        PhotoRatingState state,
        int? value,
        RatingOriginKind origin,
        string? originDevice = null,
        CancellationToken cancellationToken = default)
    {
        ValidateRating(state, value);
        EnsureWritableForWrite();
        return SetRatingCoreAsync(assetId, state, value, origin, originDevice, cancellationToken);
    }

    /// <summary>以 0..5 / -1 写入星级；-1 映射为 <see cref="PhotoRatingState.Rejected"/>。</summary>
    public static Task<int> SetRatingAsync(
        string assetId,
        int rating,
        RatingOriginKind origin,
        string? originDevice = null,
        CancellationToken cancellationToken = default)
    {
        if (rating is < -1 or > 5)
            throw new ArgumentOutOfRangeException(nameof(rating), rating, "星级必须位于 -1..5");
        return rating < 0
            ? SetRatingAsync(assetId, PhotoRatingState.Rejected, -1, origin, originDevice, cancellationToken)
            : SetRatingAsync(assetId, PhotoRatingState.Rated, rating, origin, originDevice, cancellationToken);
    }

    /// <summary>显式清除星级：写入 Missing 态并递增 revision。</summary>
    public static Task<int> ClearRatingAsync(
        string assetId,
        RatingOriginKind origin,
        string? originDevice = null,
        CancellationToken cancellationToken = default)
        => SetRatingAsync(assetId, PhotoRatingState.Missing, null, origin, originDevice, cancellationToken);

    /// <summary>追加一条星级同步审计记录，返回自增主键。</summary>
    public static async Task<long> AppendSyncLogAsync(
        string batchId,
        string assetId,
        string sourceLabel,
        string targetLabel,
        PhotoRatingState beforeState,
        int? beforeValue,
        PhotoRatingState afterState,
        int? afterValue,
        RatingSyncOutcome outcome,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(batchId);
        ArgumentException.ThrowIfNullOrEmpty(assetId);
        ArgumentNullException.ThrowIfNull(sourceLabel);
        ArgumentNullException.ThrowIfNull(targetLabel);
        ValidateRating(beforeState, beforeValue);
        ValidateRating(afterState, afterValue);
        EnsureWritableForWrite();
        using var writeScope = DiskWriteTracker.TryBegin()
            ?? throw new OperationCanceledException(ClosingRejectedMessage);

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO rating_sync_log
                (batch_id, asset_id, source_label, target_label,
                 before_state, before_value, after_state, after_value, outcome, executed_at_utc)
            VALUES ($batch, $asset, $source, $target, $beforeState, $beforeValue,
                    $afterState, $afterValue, $outcome, $executedAt);
            SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$batch", batchId);
        cmd.Parameters.AddWithValue("$asset", assetId);
        cmd.Parameters.AddWithValue("$source", sourceLabel);
        cmd.Parameters.AddWithValue("$target", targetLabel);
        cmd.Parameters.AddWithValue("$beforeState", (int)beforeState);
        cmd.Parameters.AddWithValue("$beforeValue", (object?)beforeValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$afterState", (int)afterState);
        cmd.Parameters.AddWithValue("$afterValue", (object?)afterValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$outcome", FormatOutcome(outcome));
        cmd.Parameters.AddWithValue("$executedAt", FormatUtc(DateTime.UtcNow));
        object? value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long id ? id : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <summary>读取某资产的同步审计记录（按写入顺序）。</summary>
    public static async Task<IReadOnlyList<RatingSyncLogRecord>> GetSyncLogAsync(
        string assetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(assetId);
        Initialize();
        if (_readOnly) return Array.Empty<RatingSyncLogRecord>();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, batch_id, source_label, target_label, before_state, before_value,
                   after_state, after_value, outcome, executed_at_utc
            FROM rating_sync_log
            WHERE asset_id = $asset
            ORDER BY id;";
        cmd.Parameters.AddWithValue("$asset", assetId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var result = new List<RatingSyncLogRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new RatingSyncLogRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                assetId,
                reader.GetString(2),
                reader.GetString(3),
                ParseState(reader.GetInt32(4)),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                ParseState(reader.GetInt32(6)),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                ParseOutcome(reader.GetString(8)),
                ParseUtc(reader.GetString(9))));
        }

        return result;
    }

    /// <summary>
    /// 读取全部资产的拍摄身份与本地星级（左连接），按拍摄墙钟倒序、原始主文件名升序。
    /// 供无目录作用域的星级同步页直接查看星级库。
    /// </summary>
    public static async Task<IReadOnlyList<PhotoLibraryAssetRatingEntry>> ListAssetRatingsAsync(
        CancellationToken cancellationToken = default)
    {
        Initialize();
        if (_readOnly) return Array.Empty<PhotoLibraryAssetRatingEntry>();
        await using var conn = OpenConnectionInternal();

        var rows = new List<PhotoLibraryAssetRatingEntry>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT a.asset_id, a.created_at_utc, a.updated_at_utc, i.asset_id,
                       i.ptp_umid, i.image_unique_id, i.shutter_count, i.capture_wall_time,
                       i.capture_tz_offset, i.capture_subsec, i.original_stem, i.camera_make,
                       i.camera_model, i.camera_serial, i.focal_length_x100, i.aperture_x100,
                       i.exposure_us, i.iso, i.legacy_fingerprint,
                       r.rating_state, r.rating_value, r.updated_at_utc, r.origin_kind,
                       r.origin_device, r.revision
                FROM photo_assets a
                LEFT JOIN photo_identities i ON i.asset_id = a.asset_id
                LEFT JOIN asset_ratings r ON r.asset_id = a.asset_id
                ORDER BY i.capture_wall_time DESC, i.original_stem ASC;";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string assetId = reader.GetString(0);
                var identity = reader.IsDBNull(3)
                    ? new PhotoIdentityProbe()
                    : ReadProbe(reader, 4);
                var asset = new PhotoAssetRecord(
                    assetId,
                    ParseUtc(reader.GetString(1)),
                    ParseUtc(reader.GetString(2)),
                    identity,
                    Array.Empty<string>());
                PhotoRatingRecord? rating = reader.IsDBNull(19)
                    ? null
                    : new PhotoRatingRecord(
                        assetId,
                        ParseState(reader.GetInt32(19)),
                        reader.IsDBNull(20) ? null : reader.GetInt32(20),
                        ParseUtc(reader.GetString(21)),
                        ParseOrigin(reader.GetString(22)),
                        reader.IsDBNull(23) ? null : reader.GetString(23),
                        reader.GetInt32(24));
                rows.Add(new PhotoLibraryAssetRatingEntry(asset, rating));
            }
        }

        var assetIds = new string[rows.Count];
        for (int i = 0; i < rows.Count; i++) assetIds[i] = rows[i].Asset.AssetId;
        var aliases = await LoadCandidateAliasesAsync(conn, null, assetIds, cancellationToken).ConfigureAwait(false);
        if (aliases.Count == 0) return rows;

        var result = new PhotoLibraryAssetRatingEntry[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            var entry = rows[i];
            result[i] = aliases.TryGetValue(entry.Asset.AssetId, out var names)
                ? entry with { Asset = entry.Asset with { NameAliases = names } }
                : entry;
        }

        return result;
    }

    /// <summary>
    /// 单连接批量读取指定资产的星级记录；空集合直接返回空字典，超过 500 个时分块参数化查询。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, PhotoRatingRecord>> GetRatingsAsync(
        IEnumerable<string> assetIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        var ids = assetIds
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var result = new Dictionary<string, PhotoRatingRecord>(StringComparer.Ordinal);
        if (ids.Length == 0) return result;

        Initialize();
        if (_readOnly) return new Dictionary<string, PhotoRatingRecord>(StringComparer.Ordinal);
        await using var conn = OpenConnectionInternal();
        const int batchSize = 500;
        for (int offset = 0; offset < ids.Length; offset += batchSize)
        {
            int count = Math.Min(batchSize, ids.Length - offset);
            await using var cmd = conn.CreateCommand();
            var placeholders = new string[count];
            for (int i = 0; i < count; i++)
            {
                string paramName = "$a" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = paramName;
                cmd.Parameters.AddWithValue(paramName, ids[offset + i]);
            }

            cmd.CommandText =
                "SELECT asset_id, rating_state, rating_value, updated_at_utc, origin_kind, origin_device, revision " +
                "FROM asset_ratings WHERE asset_id IN (" + string.Join(", ", placeholders) + ");";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string assetId = reader.GetString(0);
                result[assetId] = new PhotoRatingRecord(
                    assetId,
                    ParseState(reader.GetInt32(1)),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    ParseUtc(reader.GetString(3)),
                    ParseOrigin(reader.GetString(4)),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt32(6));
            }
        }

        return result;
    }

    /// <summary>读取某一同步批次的全部审计记录（按写入顺序）。</summary>
    public static async Task<IReadOnlyList<RatingSyncLogRecord>> GetSyncLogByBatchAsync(
        string batchId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(batchId);
        Initialize();
        if (_readOnly) return Array.Empty<RatingSyncLogRecord>();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, batch_id, asset_id, source_label, target_label, before_state, before_value,
                   after_state, after_value, outcome, executed_at_utc
            FROM rating_sync_log
            WHERE batch_id = $batch
            ORDER BY id;";
        cmd.Parameters.AddWithValue("$batch", batchId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var result = new List<RatingSyncLogRecord>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new RatingSyncLogRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                ParseState(reader.GetInt32(5)),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                ParseState(reader.GetInt32(7)),
                reader.IsDBNull(8) ? null : reader.GetInt32(8),
                ParseOutcome(reader.GetString(9)),
                ParseUtc(reader.GetString(10))));
        }

        return result;
    }

    /// <summary>
    /// 单事务批量写入同步目标与审计：<paramref name="databaseWrites"/> 按身份解析/新建资产后
    /// UPSERT 星级并记 <see cref="RatingSyncOutcome.Applied"/>，随后逐条写入
    /// <paramref name="additionalLogs"/>；任一条解析失败只记失败结果，不中断整批。
    /// </summary>
    public static async Task<IReadOnlyList<RatingSyncDatabaseWriteOutcome>> ApplySyncBatchAsync(
        string batchId,
        IReadOnlyList<RatingSyncDatabaseWrite> databaseWrites,
        IReadOnlyList<RatingSyncLogWrite>? additionalLogs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(batchId);
        ArgumentNullException.ThrowIfNull(databaseWrites);
        var outcomes = new List<RatingSyncDatabaseWriteOutcome>(databaseWrites.Count);
        if (databaseWrites.Count == 0 && additionalLogs is not { Count: > 0 }) return outcomes;

        EnsureWritableForWrite();
        using var writeScope = DiskWriteTracker.TryBegin()
            ?? throw new OperationCanceledException(ClosingRejectedMessage);
        await using var conn = OpenConnectionInternal();
        using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
        try
        {
            if (SyncBatchWriteEnteredForTest is { } enteredHook)
                await enteredHook().ConfigureAwait(false);

            string now = FormatUtc(DateTime.UtcNow);
            foreach (var write in databaseWrites)
            {
                outcomes.Add(await ApplyDatabaseWriteAsync(conn, tx, batchId, write, now, cancellationToken)
                    .ConfigureAwait(false));
            }

            if (additionalLogs != null)
            {
                foreach (var log in additionalLogs)
                {
                    await InsertSyncLogAsync(conn, tx, batchId, log, cancellationToken).ConfigureAwait(false);
                }
            }

            tx.Commit();
            return outcomes;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    private static async Task<RatingSyncDatabaseWriteOutcome> ApplyDatabaseWriteAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string batchId,
        RatingSyncDatabaseWrite write,
        string now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ValidateRating(write.TargetState, write.TargetValue);

        string? assetId = write.AssetId;
        PhotoIdentityMatchKind matchKind = PhotoIdentityMatchKind.ExactUnique;
        if (string.IsNullOrEmpty(assetId))
        {
            if (write.Identity is null)
                return FailedDatabaseWrite(null, PhotoIdentityMatchKind.Unidentifiable, Strings.Reason.DatabaseMissingPhotoInfo);

            var incoming = NormalizeProbe(write.Identity);
            if (!incoming.HasValidCaptureIdentity)
                return FailedDatabaseWrite(null, PhotoIdentityMatchKind.Unidentifiable, Strings.Reason.DatabaseMissingExifInfo);

            var candidates = await LoadCandidatesAsync(conn, tx, incoming, cancellationToken).ConfigureAwait(false);
            var match = PhotoIdentityMatcher.Match(incoming, candidates);
            switch (match.Kind)
            {
                case PhotoIdentityMatchKind.ExactUnique:
                case PhotoIdentityMatchKind.FullSignature:
                case PhotoIdentityMatchKind.RenamedExact:
                    if (match.Candidate is null)
                        return FailedDatabaseWrite(null, match.Kind, Strings.Reason.DatabaseAssetNotFound);
                    assetId = await ApplyIdentityMatchAsync(conn, tx, match, incoming, now, cancellationToken)
                        .ConfigureAwait(false);
                    matchKind = match.Kind;
                    break;

                case PhotoIdentityMatchKind.NoMatch:
                    assetId = Guid.CreateVersion7().ToString("D");
                    await InsertAssetAsync(conn, tx, assetId, incoming, now, cancellationToken).ConfigureAwait(false);
                    matchKind = PhotoIdentityMatchKind.NoMatch;
                    break;

                default:
                    return FailedDatabaseWrite(
                        null,
                        match.Kind,
                        match.Kind == PhotoIdentityMatchKind.Ambiguous
                            ? Strings.Reason.DatabaseAmbiguousMatch
                            : Strings.Reason.DatabaseMissingPhotoInfo);
            }
        }
        else if (!await AssetExistsAsync(conn, tx, assetId, cancellationToken).ConfigureAwait(false))
        {
            return FailedDatabaseWrite(assetId, PhotoIdentityMatchKind.NoMatch, Strings.Reason.DatabaseAssetNotFound);
        }

        var before = await ReadRatingRowAsync(conn, tx, assetId, cancellationToken).ConfigureAwait(false);
        if (!MatchesExpectedRating(write, before))
            return FailedDatabaseWrite(assetId, matchKind, "星级数据库记录在预览后已被外部修改");

        await UpsertRatingAsync(conn, tx, assetId, write, now, cancellationToken).ConfigureAwait(false);
        await InsertSyncLogAsync(
                conn,
                tx,
                batchId,
                new RatingSyncLogWrite(
                    assetId,
                    write.SourceLabel,
                    write.TargetLabel,
                    before.State,
                    before.Value,
                    write.TargetState,
                    write.TargetValue,
                    RatingSyncOutcome.Applied),
                cancellationToken)
            .ConfigureAwait(false);

        return new RatingSyncDatabaseWriteOutcome(
            assetId, Succeeded: true, matchKind, before.State, before.Value);
    }

    private static RatingSyncDatabaseWriteOutcome FailedDatabaseWrite(
        string? assetId, PhotoIdentityMatchKind matchKind, string error) =>
        new(assetId, Succeeded: false, matchKind, null, null, error);

    private static async Task<bool> AssetExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM photo_assets WHERE asset_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    private readonly record struct RatingRowState(
        bool Exists,
        PhotoRatingState State,
        int? Value,
        int Revision);

    private static async Task<RatingRowState> ReadRatingRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT rating_state, rating_value, revision FROM asset_ratings WHERE asset_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return new RatingRowState(false, PhotoRatingState.Missing, null, 0);
        return new RatingRowState(
            true,
            ParseState(reader.GetInt32(0)),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.GetInt32(2));
    }

    /// <summary>
    /// 乐观并发复核：预览时记录过修订号则要求当前库记录存在且修订号一致；
    /// 预览时缺失则要求提交时仍未入库；提供过扫描状态/取值时一并核对。
    /// </summary>
    private static bool MatchesExpectedRating(RatingSyncDatabaseWrite write, RatingRowState live)
    {
        if (write.ExpectedRevision is { } expectedRevision)
        {
            if (!live.Exists || live.Revision != expectedRevision) return false;
        }
        else if (write.CheckExpectedMissing && live.Exists)
        {
            return false;
        }

        if (write.ExpectedState is { } expectedState)
        {
            if (live.Exists)
            {
                if (live.State != expectedState || live.Value != write.ExpectedValue) return false;
            }
            else if (expectedState != PhotoRatingState.Missing || write.ExpectedValue is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task UpsertRatingAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        RatingSyncDatabaseWrite write,
        string now,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO asset_ratings
                (asset_id, rating_state, rating_value, updated_at_utc, origin_kind, origin_device, revision)
            VALUES ($id, $state, $value, $now, $origin, $device, 1)
            ON CONFLICT(asset_id) DO UPDATE SET
                rating_state   = excluded.rating_state,
                rating_value   = excluded.rating_value,
                updated_at_utc = excluded.updated_at_utc,
                origin_kind    = excluded.origin_kind,
                origin_device  = excluded.origin_device,
                revision       = asset_ratings.revision + 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        cmd.Parameters.AddWithValue("$state", (int)write.TargetState);
        cmd.Parameters.AddWithValue("$value", (object?)write.TargetValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$origin", FormatOrigin(write.Origin));
        cmd.Parameters.AddWithValue("$device", (object?)write.OriginDevice ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertSyncLogAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string batchId,
        RatingSyncLogWrite log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentException.ThrowIfNullOrEmpty(log.AssetId);
        ValidateRating(log.BeforeState, log.BeforeValue);
        ValidateRating(log.AfterState, log.AfterValue);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO rating_sync_log
                (batch_id, asset_id, source_label, target_label,
                 before_state, before_value, after_state, after_value, outcome, executed_at_utc)
            VALUES ($batch, $asset, $source, $target, $beforeState, $beforeValue,
                    $afterState, $afterValue, $outcome, $executedAt);";
        cmd.Parameters.AddWithValue("$batch", batchId);
        cmd.Parameters.AddWithValue("$asset", log.AssetId);
        cmd.Parameters.AddWithValue("$source", log.SourceLabel);
        cmd.Parameters.AddWithValue("$target", log.TargetLabel);
        cmd.Parameters.AddWithValue("$beforeState", (int)log.BeforeState);
        cmd.Parameters.AddWithValue("$beforeValue", (object?)log.BeforeValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$afterState", (int)log.AfterState);
        cmd.Parameters.AddWithValue("$afterValue", (object?)log.AfterValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$outcome", FormatOutcome(log.Outcome));
        cmd.Parameters.AddWithValue("$executedAt", FormatUtc(DateTime.UtcNow));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> SetRatingCoreAsync(
        string assetId,
        PhotoRatingState state,
        int? value,
        RatingOriginKind origin,
        string? originDevice,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(assetId);
        Initialize();
        using var writeScope = DiskWriteTracker.TryBegin()
            ?? throw new OperationCanceledException(ClosingRejectedMessage);

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO asset_ratings
                (asset_id, rating_state, rating_value, updated_at_utc, origin_kind, origin_device, revision)
            VALUES ($id, $state, $value, $now, $origin, $device, 1)
            ON CONFLICT(asset_id) DO UPDATE SET
                rating_state   = excluded.rating_state,
                rating_value   = excluded.rating_value,
                updated_at_utc = excluded.updated_at_utc,
                origin_kind    = excluded.origin_kind,
                origin_device  = excluded.origin_device,
                revision       = asset_ratings.revision + 1
            RETURNING revision;";
        cmd.Parameters.AddWithValue("$id", assetId);
        cmd.Parameters.AddWithValue("$state", (int)state);
        cmd.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", FormatUtc(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("$origin", FormatOrigin(origin));
        cmd.Parameters.AddWithValue("$device", (object?)originDevice ?? DBNull.Value);
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is long revision ? (int)revision : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static void ValidateRating(PhotoRatingState state, int? value)
    {
        switch (state)
        {
            case PhotoRatingState.Missing when value != null:
                throw new ArgumentException("Missing 态的 rating_value 必须为 null", nameof(value));
            case PhotoRatingState.Rated when value is null or < 0 or > 5:
                throw new ArgumentOutOfRangeException(nameof(value), value, "Rated 态星级必须位于 0..5");
            case PhotoRatingState.Rejected when value != -1:
                throw new ArgumentOutOfRangeException(nameof(value), value, "Rejected 态星级必须为 -1");
            case PhotoRatingState.Missing:
            case PhotoRatingState.Rated:
            case PhotoRatingState.Rejected:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "未知星级状态");
        }
    }

    private static string FormatOrigin(RatingOriginKind origin) => origin switch
    {
        RatingOriginKind.Manual => "manual",
        RatingOriginKind.SyncImport => "sync_import",
        RatingOriginKind.PtpRate => "ptp_rate",
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "未知星级来源"),
    };

    private static RatingOriginKind ParseOrigin(string value) => value switch
    {
        "manual" => RatingOriginKind.Manual,
        "sync_import" => RatingOriginKind.SyncImport,
        "ptp_rate" => RatingOriginKind.PtpRate,
        _ => RatingOriginKind.Unknown,
    };

    private static string FormatOutcome(RatingSyncOutcome outcome) => outcome switch
    {
        RatingSyncOutcome.Applied => "Applied",
        RatingSyncOutcome.CreatedSidecar => "CreatedSidecar",
        RatingSyncOutcome.Failed => "Failed",
        RatingSyncOutcome.Skipped => "Skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "未知同步结果"),
    };

    private static RatingSyncOutcome ParseOutcome(string value) => value switch
    {
        "Applied" => RatingSyncOutcome.Applied,
        "CreatedSidecar" => RatingSyncOutcome.CreatedSidecar,
        "Failed" => RatingSyncOutcome.Failed,
        "Skipped" => RatingSyncOutcome.Skipped,
        _ => RatingSyncOutcome.Failed,
    };

    private static PhotoRatingState ParseState(int value) => value switch
    {
        0 => PhotoRatingState.Missing,
        1 => PhotoRatingState.Rated,
        2 => PhotoRatingState.Rejected,
        _ => throw new InvalidDataException("asset_ratings.rating_state 越界：" + value),
    };
}
