using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using PhotoViewer.Core.Identity;

namespace PhotoViewer.Core.Database;

public static partial class PhotoLibraryDatabase
{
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
}
