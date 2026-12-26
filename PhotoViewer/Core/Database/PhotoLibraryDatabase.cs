using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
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
public static partial class PhotoLibraryDatabase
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
            EnsureAuxiliaryIndexes(conn);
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
        pragma.CommandText = @"
            PRAGMA journal_mode=WAL;
            PRAGMA journal_size_limit=67108864;
            PRAGMA wal_autocheckpoint=1000;";
        pragma.ExecuteNonQuery();
    }

    private static SqliteConnection OpenConnectionInternal()
    {
        if (_readOnly) AppDataRoot.EnsureWritable();
        if (_dbPath == null) _dbPath = AppDataRoot.LibraryDatabasePath;
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = @"
            PRAGMA synchronous=FULL;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=5000;
            PRAGMA journal_size_limit=67108864;
            PRAGMA wal_autocheckpoint=1000;";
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
            );

            " + RatingSyncLogIndexSql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>幂等辅助索引 DDL：新库随建表创建，旧库在初始化时补齐，不改变 schema 版本。</summary>
    private const string RatingSyncLogIndexSql = @"
        CREATE INDEX IF NOT EXISTS idx_rating_sync_log_batch ON rating_sync_log(batch_id);
        CREATE INDEX IF NOT EXISTS idx_rating_sync_log_asset ON rating_sync_log(asset_id);";

    private static void EnsureAuxiliaryIndexes(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = RatingSyncLogIndexSql;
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
    string? OriginDevice = null,
    int? ExpectedRevision = null,
    PhotoRatingState? ExpectedState = null,
    int? ExpectedValue = null,
    bool CheckExpectedMissing = false);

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
