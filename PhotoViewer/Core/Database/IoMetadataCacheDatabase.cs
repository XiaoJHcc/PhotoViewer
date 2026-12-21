using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Database;

/// <summary>
/// 可重建的文件元数据 I/O 加速缓存 <c>io_cache.db</c>。
/// 条目以 <c>(storage_id, size, mtime_ticks)</c> 校验；schema 版本变化时允许整库删除重建，
/// 只允许触碰本库文件，不感知也无法访问 <c>library.db</c> 或特征库。
///
/// 连接纪律与其余库一致：<c>journal_mode=WAL</c> 只在首次建库连接上写一次；
/// 每条连接仅设 <c>PRAGMA synchronous=NORMAL; foreign_keys=ON; busy_timeout=5000;</c>。
///
/// 库文件在第一次真实写入时才惰性创建；无库时读取返回未命中、失效为空操作，
/// 不为探测或失效产生任何磁盘副作用。
/// </summary>
public static class IoMetadataCacheDatabase
{
    private static readonly ILogger Log = AppLog.For(typeof(IoMetadataCacheDatabase));

    /// <summary>当前 schema 版本；升级时整库重建即可，条目不承载用户数据。</summary>
    public const int CurrentSchemaVersion = 1;

    private static readonly object _initLock = new();
    private static string? _dbPath;
    private static bool _initialized;
    private static bool _schemaReady;
    private static bool _usesAppDataRoot;
    private static bool _readOnly;

    /// <summary>固定缓存库路径；不在此处创建库文件，首次写入时再建库建表。</summary>
    public static void Initialize(string? databasePath = null)
    {
        if (_initialized)
        {
            if (databasePath != null && Path.GetFullPath(databasePath) != _dbPath)
                throw new InvalidOperationException("io_cache.db 路径必须在首次读取前配置");
            return;
        }

        lock (_initLock)
        {
            if (_initialized)
            {
                if (databasePath != null && Path.GetFullPath(databasePath) != _dbPath)
                    throw new InvalidOperationException("io_cache.db 路径必须在首次读取前配置");
                return;
            }

            _usesAppDataRoot = databasePath == null;
            _dbPath = databasePath == null ? AppDataRoot.IoCacheDatabasePath : Path.GetFullPath(databasePath);
            _readOnly = _usesAppDataRoot && AppDataRoot.IsReadOnly;
            if (_readOnly)
            {
                _initialized = true;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);

            if (File.Exists(_dbPath) && ReadUserVersionOrDefault() != CurrentSchemaVersion)
            {
                SqliteConnection.ClearAllPools();
                DeleteDbFiles();
            }

            _initialized = true;
        }
    }

    /// <summary>数据库文件的绝对路径（初始化后可用；文件可能尚未创建）。</summary>
    public static string DatabasePath
    {
        get
        {
            Initialize();
            return _dbPath!;
        }
    }

    /// <summary>打开一个新连接；首次显式打开时按需建库建表。调用方负责释放。</summary>
    public static SqliteConnection OpenConnection()
    {
        Initialize();
        if (_readOnly) AppDataRoot.EnsureWritable();
        EnsureDatabase();
        return OpenConnectionInternal();
    }

    /// <summary>按文件修订键读取元数据 payload；库未创建或键不匹配返回 null。</summary>
    public static async Task<byte[]?> ReadAsync(
        string storageId,
        long size,
        long mtimeTicks,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(storageId);
        Initialize();
        if (_readOnly || !DatabaseExists) return null;
        EnsureDatabase();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT payload
            FROM io_metadata_cache
            WHERE storage_id = $storage AND size = $size AND mtime_ticks = $mtime
            LIMIT 1;";
        BindKey(cmd, storageId, size, mtimeTicks);
        object? value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is byte[] payload ? payload : null;
    }

    /// <summary>写入或覆盖同一文件修订键的元数据 payload；首次写入时惰性建库。</summary>
    public static async Task WriteAsync(
        string storageId,
        long size,
        long mtimeTicks,
        byte[] payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(storageId);
        ArgumentNullException.ThrowIfNull(payload);
        cancellationToken.ThrowIfCancellationRequested();
        Initialize();
        if (_usesAppDataRoot) AppDataRoot.EnsureWritable();
        EnsureDatabase();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO io_metadata_cache (storage_id, size, mtime_ticks, payload, updated_at_utc)
            VALUES ($storage, $size, $mtime, $payload, $now)
            ON CONFLICT(storage_id, size, mtime_ticks) DO UPDATE SET
                payload        = excluded.payload,
                updated_at_utc = excluded.updated_at_utc;";
        BindKey(cmd, storageId, size, mtimeTicks);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.Parameters.AddWithValue("$now", FormatUtc(DateTime.UtcNow));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>失效单个文件修订键（如显式刷新或无变更写入后主动失效）；库不存在时为空操作。</summary>
    public static async Task<bool> InvalidateAsync(
        string storageId,
        long size,
        long mtimeTicks,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(storageId);
        Initialize();
        if (_readOnly || !DatabaseExists) return false;
        EnsureDatabase();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            DELETE FROM io_metadata_cache
            WHERE storage_id = $storage AND size = $size AND mtime_ticks = $mtime;";
        BindKey(cmd, storageId, size, mtimeTicks);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>失效某存储引用下的全部修订键（文件被判定外部改变时使用）；库不存在时为空操作。</summary>
    public static async Task<int> InvalidateStorageAsync(
        string storageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(storageId);
        Initialize();
        if (_readOnly || !DatabaseExists) return 0;
        EnsureDatabase();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM io_metadata_cache WHERE storage_id = $storage;";
        cmd.Parameters.AddWithValue("$storage", storageId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>清空全部缓存条目，保留空表；库不存在时为空操作，不影响用户资产库。</summary>
    public static async Task<int> ClearAsync(CancellationToken cancellationToken = default)
    {
        Initialize();
        if (_readOnly || !DatabaseExists) return 0;
        EnsureDatabase();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM io_metadata_cache;";
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>缓存条目数，诊断与契约自检使用；库不存在时为 0。</summary>
    public static async Task<long> CountAsync(CancellationToken cancellationToken = default)
    {
        Initialize();
        if (_readOnly || !DatabaseExists) return 0L;
        EnsureDatabase();

        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM io_metadata_cache;";
        object? value = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long count ? count : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <summary>库文件是否已生成；初始化只固定路径，不产生文件。</summary>
    private static bool DatabaseExists => _dbPath != null && File.Exists(_dbPath);

    /// <summary>首次写入前在初始化锁内建库：WAL 与 schema 只写一次，并发首写不会重复建表。</summary>
    private static void EnsureDatabase()
    {
        if (_schemaReady) return;
        if (_readOnly) AppDataRoot.EnsureWritable();
        lock (_initLock)
        {
            if (_schemaReady) return;
            Initialize();
            using var conn = OpenConnectionInternal();
            EnsureWalMode(conn);
            EnsureSchema(conn);
            _schemaReady = true;
        }
    }

    private static void BindKey(SqliteCommand cmd, string storageId, long size, long mtimeTicks)
    {
        cmd.Parameters.AddWithValue("$storage", storageId);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$mtime", mtimeTicks);
    }

    private static string FormatUtc(DateTime value)
        => value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    private static long ReadUserVersionOrDefault()
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            object? value = cmd.ExecuteScalar();
            return value is long version ? version : Convert.ToInt64(value ?? 0L, CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[IoMetadataCacheDatabase] schema 探测失败，将重建缓存库");
            return -1;
        }
    }

    private static void DeleteDbFiles()
    {
        if (_dbPath == null) return;
        foreach (string path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[IoMetadataCacheDatabase] 删除缓存文件失败 {Path}", path);
            }
        }
    }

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
        if (_dbPath == null) _dbPath = AppDataRoot.IoCacheDatabasePath;
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = @"
            PRAGMA synchronous=NORMAL;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=5000;
            PRAGMA journal_size_limit=67108864;
            PRAGMA wal_autocheckpoint=1000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS io_metadata_cache (
                storage_id     TEXT NOT NULL,
                size           INTEGER NOT NULL,
                mtime_ticks    INTEGER NOT NULL,
                payload        BLOB NOT NULL,
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (storage_id, size, mtime_ticks)
            );
            CREATE INDEX IF NOT EXISTS idx_io_cache_storage ON io_metadata_cache(storage_id);
            PRAGMA user_version = " + CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture) + ";";
        cmd.ExecuteNonQuery();
    }
}
