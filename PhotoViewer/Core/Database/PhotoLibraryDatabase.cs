using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Database;

/// <summary>
/// 永久用户资产库 <c>library.db</c> 门面：照片身份、本地星级与同步审计。
/// 与可重建的 <see cref="PhotoDatabase"/> 特征缓存物理分离，只做 <c>PRAGMA user_version</c> 向前增量迁移，
/// 不存在删库重建路径。
///
/// 连接纪律与特征库一致：<c>journal_mode=WAL</c> 只在本类首次建库连接上写一次；
/// 每条连接设 <c>PRAGMA synchronous=FULL; foreign_keys=ON; busy_timeout=5000;</c>（永久资产优先保证落盘）。
/// </summary>
public static class PhotoLibraryDatabase
{
    /// <summary>当前 schema 版本；新增列/表时追加迁移步骤并递增，严禁回退或删库。</summary>
    public const int CurrentSchemaVersion = 1;

    private const string WallTimeFormat = "yyyy-MM-ddTHH:mm:ss";
    private const string UtcTimeFormat = "yyyy-MM-ddTHH:mm:ss";

    private static readonly object _initLock = new();
    private static string? _dbPath;
    private static bool _initialized;
    private static bool _usesAppDataRoot;
    private static bool _readOnly;

    /// <summary>初始化数据库与 schema；可在首次使用前指定隔离路径，后续调用保持同一路径。</summary>
    /// <param name="databasePath">可选数据库路径；为空时使用应用数据根下的 <c>library.db</c>。</param>
    public static void Initialize(string? databasePath = null)
    {
        if (_initialized)
        {
            if (databasePath != null && Path.GetFullPath(databasePath) != _dbPath)
                throw new InvalidOperationException("library.db 路径必须在首次读取前配置");
            return;
        }

        lock (_initLock)
        {
            if (_initialized)
            {
                if (databasePath != null && Path.GetFullPath(databasePath) != _dbPath)
                    throw new InvalidOperationException("library.db 路径必须在首次读取前配置");
                return;
            }

            _usesAppDataRoot = databasePath == null;
            _dbPath = databasePath == null ? AppDataRoot.LibraryDatabasePath : Path.GetFullPath(databasePath);
            _readOnly = _usesAppDataRoot && AppDataRoot.IsReadOnly;
            if (_readOnly)
            {
                // 只读数据根不创建、不打开 SQLite；读入口返回空结果，写入口经 EnsureWritable 报告失败。
                _initialized = true;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);

            using var conn = OpenConnectionInternal();
            // 先做版本判定与迁移：高版本库在切换 WAL 之前就以用户可见错误停止，不改写原库。
            MigrateSchema(conn);
            EnsureWalMode(conn);
            _initialized = true;
        }
    }

    /// <summary>数据库文件的绝对路径（初始化后可用）。</summary>
    public static string DatabasePath
    {
        get
        {
            Initialize();
            return _dbPath!;
        }
    }

    /// <summary>打开一个新连接。调用方负责释放。</summary>
    public static SqliteConnection OpenConnection()
    {
        Initialize();
        return OpenConnectionInternal();
    }

    /// <summary>
    /// 只读身份匹配：按索引查询候选并执行 <see cref="PhotoIdentityMatcher.Match"/>，
    /// 不开启写事务、不创建新资产也不补齐列；供浏览目录或同步扫描阶段无副作用查询。
    /// </summary>
    public static async Task<PhotoIdentityMatch> FindAssetAsync(
        PhotoIdentityProbe probe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var incoming = NormalizeProbe(probe);
        if (!incoming.HasValidCaptureIdentity)
            return new PhotoIdentityMatch(PhotoIdentityMatchKind.Unidentifiable, null);

        Initialize();
        if (_readOnly) return new PhotoIdentityMatch(PhotoIdentityMatchKind.Unidentifiable, null);
        await using var conn = OpenConnectionInternal();
        var candidates = await LoadCandidatesAsync(conn, null, incoming, cancellationToken).ConfigureAwait(false);
        return PhotoIdentityMatcher.Match(incoming, candidates);
    }

    /// <summary>
    /// 在单事务内解析身份：读取候选 → <see cref="PhotoIdentityMatcher.Match"/> →
    /// 唯一命中时原地 <see cref="PhotoIdentityMatcher.Enrich"/> 补齐空列并登记改名别名；
    /// 无命中时创建新资产。<see cref="PhotoIdentityMatchKind.Ambiguous"/> 与
    /// <see cref="PhotoIdentityMatchKind.Unidentifiable"/> 只返回结果，不落库。
    /// </summary>
    public static async Task<PhotoAssetResolution> ResolveAssetAsync(
        PhotoIdentityProbe probe, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var incoming = NormalizeProbe(probe);
        // L4 不可识别直接短路，不占用写事务锁。
        if (!incoming.HasValidCaptureIdentity)
            return new PhotoAssetResolution(null, PhotoIdentityMatchKind.Unidentifiable, Created: false);

        Initialize();
        if (_readOnly)
            return new PhotoAssetResolution(null, PhotoIdentityMatchKind.Unidentifiable, Created: false);
        await using var conn = OpenConnectionInternal();
        using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
        try
        {
            var candidates = await LoadCandidatesAsync(conn, tx, incoming, cancellationToken).ConfigureAwait(false);
            var match = PhotoIdentityMatcher.Match(incoming, candidates);
            var now = FormatUtc(DateTime.UtcNow);

            switch (match.Kind)
            {
                case PhotoIdentityMatchKind.ExactUnique:
                case PhotoIdentityMatchKind.FullSignature:
                case PhotoIdentityMatchKind.RenamedExact:
                    if (match.Candidate != null)
                    {
                        var stored = match.Candidate.Probe;
                        var merged = PhotoIdentityMatcher.Enrich(stored, incoming);
                        bool identityChanged = merged != stored;
                        string? incomingStem = incoming.OriginalStem;
                        bool needAlias = !string.IsNullOrEmpty(incomingStem)
                            && !string.Equals(incomingStem, merged.OriginalStem, StringComparison.Ordinal)
                            && (match.Candidate.NameAliases is null
                                || !match.Candidate.NameAliases.Contains(incomingStem, StringComparer.Ordinal));

                        if (identityChanged)
                        {
                            await UpdateIdentityAsync(conn, tx, match.Candidate.AssetId, merged, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        if (needAlias)
                        {
                            await InsertAliasAsync(conn, tx, match.Candidate.AssetId, incomingStem!, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        if (identityChanged || needAlias)
                        {
                            await TouchAssetAsync(conn, tx, match.Candidate.AssetId, now, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        tx.Commit();
                        return new PhotoAssetResolution(match.Candidate.AssetId, match.Kind, Created: false);
                    }
                    break;

                case PhotoIdentityMatchKind.NoMatch:
                {
                    string assetId = Guid.CreateVersion7().ToString("D");
                    await InsertAssetAsync(conn, tx, assetId, incoming, now, cancellationToken).ConfigureAwait(false);
                    tx.Commit();
                    return new PhotoAssetResolution(assetId, PhotoIdentityMatchKind.NoMatch, Created: true);
                }
            }

            tx.Commit();
            return new PhotoAssetResolution(null, match.Kind, Created: false);
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    /// <summary>读取资产与身份证据；不存在返回 null。</summary>
    public static async Task<PhotoAssetRecord?> GetAssetAsync(
        string assetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(assetId);
        Initialize();
        if (_readOnly) return null;

        await using var conn = OpenConnectionInternal();
        PhotoIdentityProbe identity;
        DateTime createdAt;
        DateTime updatedAt;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT a.created_at_utc, a.updated_at_utc,
                       i.ptp_umid, i.image_unique_id, i.shutter_count, i.capture_wall_time,
                       i.capture_tz_offset, i.capture_subsec, i.original_stem, i.camera_make,
                       i.camera_model, i.camera_serial, i.focal_length_x100, i.aperture_x100,
                       i.exposure_us, i.iso, i.legacy_fingerprint
                FROM photo_assets a
                JOIN photo_identities i ON i.asset_id = a.asset_id
                WHERE a.asset_id = $id
                LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", assetId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

            createdAt = ParseUtc(reader.GetString(0));
            updatedAt = ParseUtc(reader.GetString(1));
            identity = ReadProbe(reader, 2);
        }

        var aliases = await LoadAliasesForAssetAsync(conn, assetId, cancellationToken).ConfigureAwait(false);
        return new PhotoAssetRecord(assetId, createdAt, updatedAt, identity, aliases);
    }

    /// <summary>资产总数，诊断与契约自检使用。</summary>
    public static async Task<long> CountAssetsAsync(CancellationToken cancellationToken = default)
    {
        Initialize();
        if (_readOnly) return 0;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photo_assets;";
        object? value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long count ? count : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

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
        await using var conn = OpenConnectionInternal();
        using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);
        try
        {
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

        var before = await ReadRatingStateAsync(conn, tx, assetId, cancellationToken).ConfigureAwait(false);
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

    /// <summary>唯一命中时补齐身份空列并登记改名别名，返回资产标识。</summary>
    private static async Task<string> ApplyIdentityMatchAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        PhotoIdentityMatch match,
        PhotoIdentityProbe incoming,
        string now,
        CancellationToken cancellationToken)
    {
        var candidate = match.Candidate
            ?? throw new InvalidOperationException("唯一身份匹配缺少候选");
        var stored = candidate.Probe;
        var merged = PhotoIdentityMatcher.Enrich(stored, incoming);
        bool identityChanged = merged != stored;
        string? incomingStem = incoming.OriginalStem;
        bool needAlias = !string.IsNullOrEmpty(incomingStem)
            && !string.Equals(incomingStem, merged.OriginalStem, StringComparison.Ordinal)
            && (candidate.NameAliases is null
                || !candidate.NameAliases.Contains(incomingStem, StringComparer.Ordinal));

        if (identityChanged)
        {
            await UpdateIdentityAsync(conn, tx, candidate.AssetId, merged, cancellationToken)
                .ConfigureAwait(false);
        }

        if (needAlias)
        {
            await InsertAliasAsync(conn, tx, candidate.AssetId, incomingStem!, cancellationToken)
                .ConfigureAwait(false);
        }

        if (identityChanged || needAlias)
        {
            await TouchAssetAsync(conn, tx, candidate.AssetId, now, cancellationToken).ConfigureAwait(false);
        }

        return candidate.AssetId;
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

    private static async Task<(PhotoRatingState State, int? Value)> ReadRatingStateAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT rating_state, rating_value FROM asset_ratings WHERE asset_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", assetId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return (PhotoRatingState.Missing, null);
        return (
            ParseState(reader.GetInt32(0)),
            reader.IsDBNull(1) ? null : reader.GetInt32(1));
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

    /// <summary>
    /// 按探针实际具备的非空有效键动态构造 UNION 子查询，确保每一路都命中对应 B-Tree / 部分索引，
    /// 避免参数化 OR 导致 SQLite 退化为全表扫描，同时过滤全零占位键。
    /// </summary>
    internal static string? BuildCandidateAssetIdQuery(SqliteCommand cmd, PhotoIdentityProbe probe)
    {
        var branches = new List<string>(4);

        if (probe.CaptureWallTime is { } wall)
        {
            branches.Add("SELECT asset_id FROM photo_identities WHERE capture_wall_time = $wall");
            cmd.Parameters.AddWithValue("$wall", FormatWallTime(wall));
        }

        if (PhotoIdentityText.HasNonZeroIdentifier(probe.PtpUmid))
        {
            branches.Add("SELECT asset_id FROM photo_identities WHERE ptp_umid = $umid AND ptp_umid IS NOT NULL");
            cmd.Parameters.AddWithValue("$umid", probe.PtpUmid!);
        }

        if (PhotoIdentityText.HasNonZeroIdentifier(probe.ImageUniqueId))
        {
            branches.Add("SELECT asset_id FROM photo_identities WHERE image_unique_id = $uid AND image_unique_id IS NOT NULL");
            cmd.Parameters.AddWithValue("$uid", probe.ImageUniqueId!);
        }

        if (PhotoIdentityText.HasNonZeroIdentifier(probe.CameraSerial) && probe.ShutterCount is > 0)
        {
            branches.Add(
                "SELECT asset_id FROM photo_identities " +
                "WHERE camera_serial = $serial AND shutter_count = $shutter " +
                "AND camera_serial IS NOT NULL AND shutter_count IS NOT NULL");
            cmd.Parameters.AddWithValue("$serial", probe.CameraSerial!);
            cmd.Parameters.AddWithValue("$shutter", probe.ShutterCount.Value);
        }

        return branches.Count == 0 ? null : string.Join("\nUNION\n", branches);
    }

    private static async Task<IReadOnlyList<PhotoIdentityCandidate>> LoadCandidatesAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        PhotoIdentityProbe probe,
        CancellationToken cancellationToken)
    {
        var rows = new List<(string AssetId, PhotoIdentityProbe Probe)>();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            string? idSubquery = BuildCandidateAssetIdQuery(cmd, probe);
            if (idSubquery is null) return Array.Empty<PhotoIdentityCandidate>();

            cmd.CommandText = $@"
                SELECT asset_id, ptp_umid, image_unique_id, shutter_count, capture_wall_time,
                       capture_tz_offset, capture_subsec, original_stem, camera_make, camera_model,
                       camera_serial, focal_length_x100, aperture_x100, exposure_us, iso,
                       legacy_fingerprint
                FROM photo_identities
                WHERE asset_id IN ({idSubquery});";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                rows.Add((reader.GetString(0), ReadProbe(reader, 1)));
        }

        if (rows.Count == 0) return Array.Empty<PhotoIdentityCandidate>();

        var assetIds = new string[rows.Count];
        for (int i = 0; i < rows.Count; i++) assetIds[i] = rows[i].AssetId;

        var aliases = await LoadCandidateAliasesAsync(conn, tx, assetIds, cancellationToken).ConfigureAwait(false);
        var candidates = new PhotoIdentityCandidate[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            candidates[i] = new PhotoIdentityCandidate(
                row.AssetId,
                row.Probe,
                aliases.TryGetValue(row.AssetId, out var names) ? names : null);
        }

        return candidates;
    }

    private static async Task<Dictionary<string, IReadOnlyList<string>>> LoadCandidateAliasesAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        IReadOnlyList<string> assetIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (assetIds.Count == 0)
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        const int batchSize = 500;
        for (int offset = 0; offset < assetIds.Count; offset += batchSize)
        {
            int count = Math.Min(batchSize, assetIds.Count - offset);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            var placeholders = new string[count];
            for (int i = 0; i < count; i++)
            {
                string paramName = "$a" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = paramName;
                cmd.Parameters.AddWithValue(paramName, assetIds[offset + i]);
            }

            cmd.CommandText =
                "SELECT asset_id, stem_lower FROM photo_name_aliases WHERE asset_id IN ("
                + string.Join(", ", placeholders) + ");";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string assetId = reader.GetString(0);
                if (!result.TryGetValue(assetId, out var list))
                {
                    list = new List<string>();
                    result.Add(assetId, list);
                }

                list.Add(reader.GetString(1));
            }
        }

        return result.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value,
            StringComparer.Ordinal);
    }

    private static async Task<IReadOnlyList<string>> LoadAliasesForAssetAsync(
        SqliteConnection conn, string assetId, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT stem_lower FROM photo_name_aliases WHERE asset_id = $id ORDER BY stem_lower;";
        cmd.Parameters.AddWithValue("$id", assetId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var aliases = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            aliases.Add(reader.GetString(0));
        return aliases;
    }

    private static async Task InsertAssetAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        PhotoIdentityProbe probe,
        string now,
        CancellationToken cancellationToken)
    {
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO photo_assets (asset_id, created_at_utc, updated_at_utc)
                VALUES ($id, $now, $now);";
            cmd.Parameters.AddWithValue("$id", assetId);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertIdentityAsync(conn, tx, assetId, probe, cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertIdentityAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        PhotoIdentityProbe probe,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO photo_identities
                (asset_id, ptp_umid, image_unique_id, shutter_count, capture_wall_time,
                 capture_tz_offset, capture_subsec, original_stem, camera_make, camera_model,
                 camera_serial, focal_length_x100, aperture_x100, exposure_us, iso,
                 legacy_fingerprint)
            VALUES ($id, $umid, $uid, $shutter, $wall, $tz, $subsec, $stem, $make, $model,
                    $serial, $focal, $aperture, $exposure, $iso, $legacy);";
        cmd.Parameters.AddWithValue("$id", assetId);
        BindProbe(cmd, probe);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpdateIdentityAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        PhotoIdentityProbe probe,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            UPDATE photo_identities SET
                ptp_umid           = $umid,
                image_unique_id    = $uid,
                shutter_count      = $shutter,
                capture_wall_time  = $wall,
                capture_tz_offset  = $tz,
                capture_subsec     = $subsec,
                original_stem      = $stem,
                camera_make        = $make,
                camera_model       = $model,
                camera_serial      = $serial,
                focal_length_x100  = $focal,
                aperture_x100      = $aperture,
                exposure_us        = $exposure,
                iso                = $iso,
                legacy_fingerprint = $legacy
            WHERE asset_id = $id;";
        cmd.Parameters.AddWithValue("$id", assetId);
        BindProbe(cmd, probe);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task TouchAssetAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        string now,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photo_assets SET updated_at_utc = $now WHERE asset_id = $id;";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$id", assetId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertAliasAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string assetId,
        string stem,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(stem)) return;

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO photo_name_aliases (asset_id, stem_lower)
            VALUES ($id, $stem)
            ON CONFLICT(asset_id, stem_lower) DO NOTHING;";
        cmd.Parameters.AddWithValue("$id", assetId);
        cmd.Parameters.AddWithValue("$stem", stem);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindProbe(SqliteCommand cmd, PhotoIdentityProbe probe)
    {
        cmd.Parameters.AddWithValue("$umid", (object?)probe.PtpUmid ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$uid", (object?)probe.ImageUniqueId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$shutter", (object?)probe.ShutterCount ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wall", probe.CaptureWallTime.HasValue
            ? FormatWallTime(probe.CaptureWallTime.Value)
            : DBNull.Value);
        cmd.Parameters.AddWithValue("$tz", (object?)probe.CaptureTzOffset ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$subsec", (object?)probe.CaptureSubSec ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$stem", probe.OriginalStem ?? "");
        cmd.Parameters.AddWithValue("$make", (object?)probe.CameraMake ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)probe.CameraModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$serial", (object?)probe.CameraSerial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$focal", (object?)probe.FocalLengthX100 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$aperture", (object?)probe.ApertureX100 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$exposure", (object?)probe.ExposureUs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$iso", (object?)probe.Iso ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$legacy", (object?)probe.LegacyFingerprint ?? DBNull.Value);
    }

    private static PhotoIdentityProbe ReadProbe(SqliteDataReader reader, int offset)
    {
        return new PhotoIdentityProbe(
            ptpUmid: reader.IsDBNull(offset) ? null : reader.GetString(offset),
            imageUniqueId: reader.IsDBNull(offset + 1) ? null : reader.GetString(offset + 1),
            shutterCount: reader.IsDBNull(offset + 2) ? null : reader.GetInt64(offset + 2),
            captureWallTime: reader.IsDBNull(offset + 3)
                ? null
                : ParseWallTime(reader.GetString(offset + 3)),
            captureTzOffset: reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
            captureSubSec: reader.IsDBNull(offset + 5) ? null : reader.GetString(offset + 5),
            originalStem: reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
            cameraMake: reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
            cameraModel: reader.IsDBNull(offset + 8) ? null : reader.GetString(offset + 8),
            cameraSerial: reader.IsDBNull(offset + 9) ? null : reader.GetString(offset + 9),
            focalLengthX100: reader.IsDBNull(offset + 10) ? null : reader.GetInt32(offset + 10),
            apertureX100: reader.IsDBNull(offset + 11) ? null : reader.GetInt32(offset + 11),
            exposureUs: reader.IsDBNull(offset + 12) ? null : reader.GetInt64(offset + 12),
            iso: reader.IsDBNull(offset + 13) ? null : reader.GetInt32(offset + 13),
            legacyFingerprint: reader.IsDBNull(offset + 14) ? null : reader.GetString(offset + 14));
    }

    /// <summary>复用探针构造口径做幂等规范化，保证写入与匹配看到同一组字段值。</summary>
    private static PhotoIdentityProbe NormalizeProbe(PhotoIdentityProbe probe)
    {
        return new PhotoIdentityProbe(
            ptpUmid: probe.PtpUmid,
            imageUniqueId: probe.ImageUniqueId,
            shutterCount: probe.ShutterCount,
            captureWallTime: probe.CaptureWallTime,
            captureTzOffset: probe.CaptureTzOffset,
            captureSubSec: probe.CaptureSubSec,
            originalStem: probe.OriginalStem,
            cameraMake: probe.CameraMake,
            cameraModel: probe.CameraModel,
            cameraSerial: probe.CameraSerial,
            focalLengthX100: probe.FocalLengthX100,
            apertureX100: probe.ApertureX100,
            exposureUs: probe.ExposureUs,
            iso: probe.Iso,
            legacyFingerprint: probe.LegacyFingerprint);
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

    private static string FormatWallTime(DateTime value)
        => value.ToString(WallTimeFormat, CultureInfo.InvariantCulture);

    private static DateTime ParseWallTime(string value)
        => DateTime.SpecifyKind(
            DateTime.ParseExact(value, WallTimeFormat, CultureInfo.InvariantCulture),
            DateTimeKind.Unspecified);

    private static string FormatUtc(DateTime value)
        => value.ToString(UtcTimeFormat, CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string value)
        => DateTime.SpecifyKind(
            DateTime.ParseExact(value, UtcTimeFormat, CultureInfo.InvariantCulture),
            DateTimeKind.Utc);

    private static void EnsureWalMode(SqliteConnection conn)
    {
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        pragma.ExecuteNonQuery();
    }

    private static SqliteConnection OpenConnectionInternal()
    {
        if (_readOnly) AppDataRoot.EnsureWritable();
        if (_dbPath == null) _dbPath = AppDataRoot.LibraryDatabasePath;
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void EnsureWritableForWrite()
    {
        Initialize();
        if (_usesAppDataRoot) AppDataRoot.EnsureWritable();
    }

    private static long ReadUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        object? value = cmd.ExecuteScalar();
        return value is long version ? version : Convert.ToInt64(value ?? 0L, CultureInfo.InvariantCulture);
    }

    private static void MigrateSchema(SqliteConnection conn)
    {
        long version = ReadUserVersion(conn);
        if (version > CurrentSchemaVersion)
        {
            throw new UserFacingException(
                $"星级数据库版本 {version} 高于当前支持的 {CurrentSchemaVersion}，已停止使用该库");
        }

        // 向前迁移前先在同目录留下带源版本号的完整在线备份；备份失败中止迁移，原库保持不变。
        if (version > 0 && version < CurrentSchemaVersion)
            BackupBeforeMigration(conn, version);

        while (version < CurrentSchemaVersion)
        {
            using var tx = conn.BeginTransaction();
            switch (version)
            {
                case 0:
                    CreateSchema(conn, tx);
                    break;
                default:
                    throw new InvalidOperationException($"缺少 library.db schema {version} → {version + 1} 的迁移步骤");
            }

            version++;
            SetUserVersion(conn, tx, version);
            tx.Commit();
        }
    }

    /// <summary>
    /// 迁移前在线备份：在同一目录生成 <c>library.db.v{源版本}.bak</c>。
    /// SQLite 在线备份包含 WAL 中已提交内容；备份失败抛出用户可见错误，调用方不得继续迁移。
    /// </summary>
    private static string BackupBeforeMigration(SqliteConnection conn, long version)
    {
        string sourcePath = conn.DataSource
            ?? throw new UserFacingException("星级数据库迁移前无法确定库文件路径，已停止迁移");
        string backupPath = sourcePath + ".v" + version.ToString(CultureInfo.InvariantCulture) + ".bak";
        try
        {
            using var destination = new SqliteConnection($"Data Source={backupPath};Pooling=false");
            destination.Open();
            conn.BackupDatabase(destination);
        }
        catch (Exception ex)
        {
            throw new UserFacingException("星级数据库迁移前备份失败，已停止迁移并保留原库", ex);
        }

        return backupPath;
    }

    /// <summary>契约自检入口：按生产路径执行 schema 迁移判定。</summary>
    internal static void MigrateSchemaForTest(SqliteConnection conn) => MigrateSchema(conn);

    /// <summary>契约自检入口：按生产路径生成迁移前在线备份，返回备份文件路径。</summary>
    internal static string BackupBeforeMigrationForTest(SqliteConnection conn, long version)
        => BackupBeforeMigration(conn, version);

    private static void SetUserVersion(SqliteConnection conn, SqliteTransaction tx, long version)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA user_version = " + version.ToString(CultureInfo.InvariantCulture) + ";";
        cmd.ExecuteNonQuery();
    }

    private static void CreateSchema(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS photo_assets (
                asset_id       TEXT PRIMARY KEY,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS photo_identities (
                asset_id           TEXT PRIMARY KEY REFERENCES photo_assets(asset_id) ON DELETE CASCADE,
                ptp_umid           TEXT,
                image_unique_id    TEXT,
                shutter_count      INTEGER,
                capture_wall_time  TEXT,
                capture_tz_offset  TEXT,
                capture_subsec     TEXT,
                original_stem      TEXT NOT NULL,
                camera_make        TEXT,
                camera_model       TEXT,
                camera_serial      TEXT,
                focal_length_x100  INTEGER,
                aperture_x100      INTEGER,
                exposure_us        INTEGER,
                iso                INTEGER,
                legacy_fingerprint TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_id_ptp_umid
                ON photo_identities(ptp_umid) WHERE ptp_umid IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_id_unique_id
                ON photo_identities(image_unique_id) WHERE image_unique_id IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_id_serial_shutter
                ON photo_identities(camera_serial, shutter_count)
                WHERE camera_serial IS NOT NULL AND shutter_count IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_id_time_stem
                ON photo_identities(capture_wall_time, original_stem);
            CREATE INDEX IF NOT EXISTS idx_id_time_subsec
                ON photo_identities(capture_wall_time, capture_subsec) WHERE capture_subsec IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_id_legacy_fp
                ON photo_identities(legacy_fingerprint) WHERE legacy_fingerprint IS NOT NULL;

            CREATE TABLE IF NOT EXISTS photo_name_aliases (
                asset_id   TEXT NOT NULL REFERENCES photo_assets(asset_id) ON DELETE CASCADE,
                stem_lower TEXT NOT NULL,
                PRIMARY KEY (asset_id, stem_lower)
            );
            CREATE INDEX IF NOT EXISTS idx_alias_stem ON photo_name_aliases(stem_lower);

            CREATE TABLE IF NOT EXISTS asset_ratings (
                asset_id       TEXT PRIMARY KEY REFERENCES photo_assets(asset_id) ON DELETE CASCADE,
                rating_state   INTEGER NOT NULL,
                rating_value   INTEGER,
                updated_at_utc TEXT NOT NULL,
                origin_kind    TEXT NOT NULL,
                origin_device  TEXT,
                revision       INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS rating_sync_log (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                batch_id        TEXT NOT NULL,
                asset_id        TEXT NOT NULL,
                source_label    TEXT NOT NULL,
                target_label    TEXT NOT NULL,
                before_state    INTEGER NOT NULL,
                before_value    INTEGER,
                after_state     INTEGER NOT NULL,
                after_value     INTEGER,
                outcome         TEXT NOT NULL,
                executed_at_utc TEXT NOT NULL
            );";
        cmd.ExecuteNonQuery();
    }
}

/// <summary>身份解析结果：唯一命中/新建时 <see cref="AssetId"/> 非空；歧义与不可识别不落库。</summary>
public readonly record struct PhotoAssetResolution(string? AssetId, PhotoIdentityMatchKind Kind, bool Created)
{
    /// <summary>是否得到可用的资产标识。</summary>
    public bool HasAsset => AssetId != null;
}

/// <summary>资产主表 + 身份证据 + 改名别名的读取结果。</summary>
public sealed record PhotoAssetRecord(
    string AssetId,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    PhotoIdentityProbe Identity,
    IReadOnlyList<string> NameAliases);

/// <summary>资产与本地星级记录；<see cref="Rating"/> 为 null 表示该资产从未入库星级。</summary>
public sealed record PhotoLibraryAssetRatingEntry(PhotoAssetRecord Asset, PhotoRatingRecord? Rating);

/// <summary>
/// 同步工具单事务中的一条星级写入：<see cref="AssetId"/> 为空时按 <see cref="Identity"/>
/// 在同一事务内解析或新建资产；非空时直接写该资产。
/// </summary>
public sealed record RatingSyncDatabaseWrite(
    string? AssetId,
    PhotoIdentityProbe? Identity,
    string SourceLabel,
    string TargetLabel,
    PhotoRatingState TargetState,
    int? TargetValue,
    RatingOriginKind Origin = RatingOriginKind.SyncImport,
    string? OriginDevice = null);

/// <summary>
/// 单条数据库写入结果。<see cref="MatchKind"/> 为身份解析路径；显式 <see cref="AssetId"/> 按唯一资产报告。
/// 解析歧义或不可识别只返回失败结果，不落库。
/// </summary>
public sealed record RatingSyncDatabaseWriteOutcome(
    string? AssetId,
    bool Succeeded,
    PhotoIdentityMatchKind MatchKind,
    PhotoRatingState? BeforeState,
    int? BeforeValue,
    string? Error = null);

/// <summary>同步工具在 <c>rating_sync_log</c> 追加的一条审计记录。</summary>
public sealed record RatingSyncLogWrite(
    string AssetId,
    string SourceLabel,
    string TargetLabel,
    PhotoRatingState BeforeState,
    int? BeforeValue,
    PhotoRatingState AfterState,
    int? AfterValue,
    RatingSyncOutcome Outcome);

/// <summary>本地星级状态。0=Missing（显式清除）、1=Rated、2=Rejected。</summary>
public enum PhotoRatingState
{
    Missing = 0,
    Rated = 1,
    Rejected = 2,
}

/// <summary>星级来源，落库为 <c>origin_kind</c>。</summary>
public enum RatingOriginKind
{
    Unknown = 0,
    Manual = 1,
    SyncImport = 2,
    PtpRate = 3,
}

/// <summary><c>asset_ratings</c> 一行；null 记录表示该资产从未入库星级。</summary>
public sealed record PhotoRatingRecord(
    string AssetId,
    PhotoRatingState State,
    int? Value,
    DateTime UpdatedAtUtc,
    RatingOriginKind Origin,
    string? OriginDevice,
    int Revision);

/// <summary>同步审计的逐项结果，落库为 <c>rating_sync_log.outcome</c>。</summary>
public enum RatingSyncOutcome
{
    Applied,
    CreatedSidecar,
    Failed,
    Skipped,
}

/// <summary><c>rating_sync_log</c> 一行。</summary>
public sealed record RatingSyncLogRecord(
    long Id,
    string BatchId,
    string AssetId,
    string SourceLabel,
    string TargetLabel,
    PhotoRatingState BeforeState,
    int? BeforeValue,
    PhotoRatingState AfterState,
    int? AfterValue,
    RatingSyncOutcome Outcome,
    DateTime ExecutedAtUtc);
