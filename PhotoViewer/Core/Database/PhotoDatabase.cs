using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Database;

/// <summary>
/// 可重建的照片特征缓存库（生产默认 <c>features.db</c>，兼容旧名 <c>photos.db</c>）静态门面。
/// 默认路径只从 <see cref="AppDataRoot"/> 取得；显式 <see cref="Initialize(string?)"/> 仅供验收与工具注入隔离路径。
/// 主键为 <see cref="PhotoFingerprint"/> 计算出的哈希，跨 RAW/JPG/HEIF 同次曝光共享同一指纹。
/// 用户永久的照片身份与星级在 <see cref="PhotoLibraryDatabase"/> 的 <c>library.db</c>，
/// 本库只承载可随时清除或重建的 AI/CV 派生数据。
///
/// Schema 由三张表组成(Plan-2-3):
/// 1. <c>photos</c> — 身份字段 + CV grid 单列(覆盖式,版本 bump 即作废)
/// 2. <c>photo_features</c> — DINO CLS 纵表,(fingerprint, model_id) 主键,多模型并存
/// 3. <c>photo_patches</c> — DINO patch token 纵表,同上主键结构
///
/// 启动时若检测到旧 schema(`feature_vector` 或 `heatmap` 列残留),直接删库重建 — 软件尚未对外发布,
/// 测试设备上的提取数据可丢弃。
/// </summary>
public static class PhotoDatabase
{
    private static readonly ILogger Log = AppLog.For(typeof(PhotoDatabase));

    private static readonly object _initLock = new();
    private static readonly SemaphoreSlim _writeGate = new(1, 1);
    private static string? _dbPath;
    private static bool _initialized;
    private static bool _usesAppDataRoot;
    private static bool _readOnly;
    private static long _writeGeneration;

    private static Action? _databaseResetHandlers;
    private static Action<PhotoFeatureWriteNotice>? _featureWrittenHandlers;

    /// <summary>特征库删除并重建后发布（在初始化锁与写入闸释放之后）；派生缓存订阅后自行全量失效。</summary>
    public static event Action DatabaseReset
    {
        add => _databaseResetHandlers += value;
        remove => _databaseResetHandlers -= value;
    }

    /// <summary>
    /// 特征写入成功后在写闸外发布（批量索引与单图 CV 回写）；两版共有，订阅方按指纹更新派生状态。
    /// </summary>
    public static event Action<PhotoFeatureWriteNotice> FeatureWritten
    {
        add => _featureWrittenHandlers += value;
        remove => _featureWrittenHandlers -= value;
    }

    /// <summary>取得当前写入代际。写入任务在计算开始前捕获，提交时由门面复核。</summary>
    public static long CaptureWriteGeneration()
    {
        Initialize();
        return Interlocked.Read(ref _writeGeneration);
    }

    /// <summary>判断捕获的代际是否仍为当前代际；库已重置则返回 false。</summary>
    public static bool IsWriteGenerationCurrent(long generation)
        => Interlocked.Read(ref _writeGeneration) == generation;

    /// <summary>默认数据根只读时的写入守卫；显式注入路径不经过进程数据根。</summary>
    private static void EnsureDefaultRootWritable()
    {
        if (_usesAppDataRoot) AppDataRoot.EnsureWritable();
    }

    private static bool RejectMissingCaptureTime(PhotoFingerprintInput input)
        => input.CaptureTime is null;

    /// <summary>初始化数据库与 schema；可在启动期指定隔离目录，后续调用保持同一路径。</summary>
    /// <param name="databasePath">可选数据库路径；为空时使用应用标准数据目录。</param>
    public static void Initialize(string? databasePath = null)
    {
        if (_initialized)
        {
            if (databasePath != null && Path.GetFullPath(databasePath) != _dbPath) throw new InvalidOperationException("数据库路径必须在首次读取前配置");
            return;
        }
        lock (_initLock)
        {
            if (_initialized)
            {
                if (databasePath != null && Path.GetFullPath(databasePath) != _dbPath) throw new InvalidOperationException("数据库路径必须在首次读取前配置");
                return;
            }
            _usesAppDataRoot = databasePath == null;
            _dbPath = databasePath == null ? AppDataRoot.FeatureDatabasePath : Path.GetFullPath(databasePath);
            _readOnly = _usesAppDataRoot && AppDataRoot.IsReadOnly;
            if (_readOnly)
            {
                // 只读数据根不创建、不打开 SQLite；浏览仍可启动，写入口经 EnsureWritable 报告失败。
                _initialized = true;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);

            if (databasePath == null)
            {
                var directory = Path.GetDirectoryName(_dbPath)!;
                if (!MigrateLegacyDefaultDatabase(directory) &&
                    File.Exists(Path.Combine(directory, "photos.db")) &&
                    !File.Exists(_dbPath))
                {
                    throw new InvalidOperationException("旧特征库迁移失败，已保留 photos.db 并停止初始化");
                }
            }

            if (ShouldResetDueToLegacySchema())
            {
                DeleteDbFiles();
            }

            using var conn = OpenConnectionInternal();
            EnsureWalMode(conn);
            EnsureSchema(conn);
            Interlocked.Increment(ref _writeGeneration);
            _initialized = true;
        }
    }

    /// <summary>数据库文件的绝对路径(初始化后可用)。主要用于诊断输出。</summary>
    public static string DatabasePath
    {
        get
        {
            Initialize();
            return _dbPath!;
        }
    }

    /// <summary>打开一个新连接。调用方负责释放。外部仅推荐用于罕见的自定义查询。</summary>
    public static SqliteConnection OpenConnection()
    {
        Initialize();
        return OpenConnectionInternal();
    }

    /// <summary>
    /// 清空特征缓存库(关闭连接 → 删当前 features.db / -wal / -shm → 重新建空库)。
    /// 只操作 <see cref="_dbPath"/> 指向的当前特征库，绝不发现或删除 <c>library.db</c> / <c>io_cache.db</c>。
    /// AI 设置页的"清除特征数据库"按钮接通此入口。
    ///
    /// 写入闸与初始化锁按「先写闸、后初始化锁」的固定顺序获取：推进代际后所有持有旧代际的写入在提交时被丢弃；
    /// 删库完成后释放两把锁再发布 <see cref="DatabaseReset"/>，订阅方不会在锁内回调。
    /// 标准版不提供该入口，显式抛出 <see cref="NotSupportedException"/>。
    /// </summary>
    public static Task DeleteDatabaseAsync()
    {
#if PHOTOVIEWER_DINO
        Initialize();
        EnsureDefaultRootWritable();
        return Task.Run(DeleteDatabaseCoreAsync);
#else
        throw new NotSupportedException("标准版不提供特征数据库清除入口");
#endif
    }

#if PHOTOVIEWER_DINO
    private static async Task DeleteDatabaseCoreAsync()
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_initLock)
            {
                Interlocked.Increment(ref _writeGeneration);
                _initialized = false;
                _dbPath ??= ResolvePath();

                // SQLite 连接池里可能仍持有文件句柄(macOS / Windows 都会因此拒绝删除)
                SqliteConnection.ClearAllPools();
                DeleteDbFiles();
                if (File.Exists(_dbPath) || File.Exists(_dbPath + "-wal") || File.Exists(_dbPath + "-shm"))
                    throw new IOException("特征库文件仍被占用，清除已中止并保留原库");

                using var conn = OpenConnectionInternal();
                EnsureWalMode(conn);
                EnsureSchema(conn);
                _initialized = true;
            }
        }
        finally
        {
            _writeGate.Release();
        }

        var handlers = _databaseResetHandlers;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[PhotoDatabase] reset handler failed");
            }
        }
    }
#endif

    /// <summary>
    /// 用户写星级时同步刷新 DB 副本(产品行为以文件为准,DB rating 仅给训练 pipeline 取快照)。
    /// 指纹未入库时静默跳过 — 不主动 INSERT 占位行,等用户跑过 indexer 才有 EXIF/CV 数据可用。
    /// <paramref name="writeGeneration"/> 为计算开始前捕获的代际；库已重置时丢弃本次写入并返回 false。
    /// </summary>
    public static async Task<bool> UpdateRatingAsync(
        string fingerprint, int rating, long? writeGeneration = null)
    {
        if (string.IsNullOrEmpty(fingerprint)) return false;
        Initialize();
        EnsureDefaultRootWritable();
        using var writeScope = DiskWriteTracker.Begin();
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsGenerationStale(writeGeneration)) return false;

            await using var conn = OpenConnectionInternal();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE photos
                SET rating = $r, updated_at = $t
                WHERE fingerprint = $fp;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$r", rating);
            cmd.Parameters.AddWithValue("$t", FormatTime(DateTime.UtcNow));
            await cmd.ExecuteNonQueryAsync();
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// 根据指纹读取身份记录;不存在时返回 null。
    /// 不再随手把 DINO CLS / patch / CV grid 都拉回来,各自走专用读取方法。
    /// </summary>
    public static async Task<PhotoCacheRecord?> GetAsync(string fingerprint)
    {
        Initialize();
        if (_readOnly) return null;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT fingerprint, filename_noext, capture_time, capture_subsec,
                   rating, cv_grid, cv_grid_spec, cv_computed_at,
                   cv_image_width, cv_image_height, updated_at
            FROM photos WHERE fingerprint = $fp LIMIT 1;";
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return ReadRecord(reader);
    }

    /// <summary>
    /// 写入 DINO CLS 向量(纵表)。会先 INSERT OR IGNORE 一行 photos 以满足外键。
    /// <paramref name="writeGeneration"/> 为计算前捕获的代际；库已重置时丢弃写入并返回 false。
    /// </summary>
    public static async Task<bool> WriteFeatureAsync(
        PhotoFingerprintInput input, string fingerprint, string modelId, byte[] clsBlob,
        long? writeGeneration = null)
    {
        Initialize();
        if (RejectMissingCaptureTime(input)) return false;
        EnsureDefaultRootWritable();
        using var writeScope = DiskWriteTracker.Begin();
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsGenerationStale(writeGeneration)) return false;

            await using var conn = OpenConnectionInternal();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            await EnsurePhotoRowAsync(conn, tx, fingerprint, input);

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO photo_features (fingerprint, model_id, cls_vector, computed_at)
                    VALUES ($fp, $m, $v, $t)
                    ON CONFLICT(fingerprint, model_id) DO UPDATE SET
                        cls_vector  = excluded.cls_vector,
                        computed_at = excluded.computed_at;";
                cmd.Parameters.AddWithValue("$fp", fingerprint);
                cmd.Parameters.AddWithValue("$m", modelId);
                cmd.Parameters.AddWithValue("$v", clsBlob);
                cmd.Parameters.AddWithValue("$t", FormatTime(DateTime.UtcNow));
                await cmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>读取 DINO CLS 向量(纵表),不命中返回 null。</summary>
    public static async Task<byte[]?> ReadFeatureAsync(string fingerprint, string modelId)
    {
        Initialize();
        if (_readOnly) return null;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT cls_vector FROM photo_features
            WHERE fingerprint = $fp AND model_id = $m LIMIT 1;";
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        cmd.Parameters.AddWithValue("$m", modelId);
        var result = await cmd.ExecuteScalarAsync();
        return result is byte[] b ? b : null;
    }

    /// <summary>读取 DINO patch token blob,不命中返回 null。</summary>
    public static async Task<byte[]?> ReadPatchesAsync(string fingerprint, string modelId)
    {
        Initialize();
        if (_readOnly) return null;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT patch_tokens FROM photo_patches
            WHERE fingerprint = $fp AND model_id = $m LIMIT 1;";
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        cmd.Parameters.AddWithValue("$m", modelId);
        var result = await cmd.ExecuteScalarAsync();
        return result is byte[] b ? b : null;
    }

    /// <summary>
    /// 分析栏单图 CV 回写：写入 cv_grid / spec 与实际解码尺寸，并补齐代表文件的基础身份列；
    /// 已有 EXIF 与 rating 经 WriteIndexed 的 COALESCE 路径保留。标准版与 AI 版均可用。
    /// </summary>
    public static Task<bool> WriteSingleCvAsync(
        PhotoFingerprintInput input, string fingerprint, byte[] cvGridBlob, string cvSpec,
        int imageWidth, int imageHeight, long? writeGeneration = null)
    {
        return WriteIndexedAsync(
            input, fingerprint, modelId: string.Empty,
            clsBlob: null, patchBlob: null, cvGridBlob: cvGridBlob, cvSpec: cvSpec,
            cvImageWidth: imageWidth, cvImageHeight: imageHeight,
            exif: null, writeGeneration: writeGeneration,
            source: FeatureWriteSource.SingleCv);
    }

    /// <summary>读取 CV grid blob、spec 与解码尺寸;blob 缺失或 spec 不一致由调用方判定 cache miss。
    /// 返回的 ImageWidth/Height 在旧记录尺寸列为空时为 0,调用方应据此走解码兜底路径。
    /// </summary>
    public static async Task<CvGridRecord?> ReadCvGridAsync(string fingerprint)
    {
        Initialize();
        if (_readOnly) return null;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT cv_grid, cv_grid_spec, cv_image_width, cv_image_height
            FROM photos
            WHERE fingerprint = $fp LIMIT 1;";
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        if (reader.IsDBNull(0) || reader.IsDBNull(1)) return null;
        int w = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
        int h = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
        return new CvGridRecord((byte[])reader.GetValue(0), reader.GetString(1), w, h);
    }

    /// <summary>
    /// indexer 一轮扫描的主写入入口:单事务同时落 photos / photo_features / photo_patches。
    /// 任一 blob 为 null 视为本次不更新该项(允许"只补 CV"或"只补 patch"的按需补齐路径)。
    /// 当 <paramref name="cvGridBlob"/> 非空时,<paramref name="cvImageWidth"/>/<paramref name="cvImageHeight"/>
    /// 必须给出 CV 实际解码用的原图分辨率;后续抖动判定不需再重新解码。
    /// <paramref name="exif"/> 非 null 时同时刷新 EXIF 拍摄参数与 rating 快照(Plan-2-4),
    /// 任一字段为 null 时 COALESCE 保留旧值;为 null 时整体不动 EXIF 列。
    /// <paramref name="writeGeneration"/> 为计算开始前捕获的代际；库已重置时丢弃写入并返回 false。
    /// </summary>
    public static async Task<bool> WriteIndexedAsync(
        PhotoFingerprintInput input,
        string fingerprint,
        string modelId,
        byte[]? clsBlob,
        byte[]? patchBlob,
        byte[]? cvGridBlob,
        string? cvSpec,
        int cvImageWidth = 0,
        int cvImageHeight = 0,
        ExifSnapshot? exif = null,
        long? writeGeneration = null,
        FeatureWriteSource source = FeatureWriteSource.None)
    {
        Initialize();
        if (RejectMissingCaptureTime(input)) return false;
        EnsureDefaultRootWritable();
        bool written;
        using var writeScope = DiskWriteTracker.Begin();
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            written = await WriteIndexedCoreAsync(
                input, fingerprint, modelId, clsBlob, patchBlob, cvGridBlob, cvSpec,
                cvImageWidth, cvImageHeight, exif, writeGeneration).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        if (written && source != FeatureWriteSource.None)
            PublishFeatureWritten(fingerprint, source);
        return written;
    }

    /// <summary>
    /// 批量索引的主写入入口：在单次写盘登记、写闸、连接与事务内逐条写入全部有效请求，
    /// 每条按自身代际复核，任一请求被拒绝或代际过期时对应结果为 false；
    /// 事务提交后对实际写入成功的指纹逐条在写闸外发布 <see cref="FeatureWritten"/>。
    /// </summary>
    public static async Task<bool[]> WriteIndexedBatchAsync(
        IReadOnlyList<IndexedWriteRequest> requests,
        FeatureWriteSource source = FeatureWriteSource.BatchIndex)
    {
        ArgumentNullException.ThrowIfNull(requests);
        Initialize();

        var results = new bool[requests.Count];
        bool hasValid = false;
        for (int i = 0; i < requests.Count; i++)
        {
            if (!RejectMissingCaptureTime(requests[i].Input))
            {
                hasValid = true;
                break;
            }
        }
        if (!hasValid) return results;

        EnsureDefaultRootWritable();
        using var writeScope = DiskWriteTracker.Begin();
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var conn = OpenConnectionInternal();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);

            var nowIso = FormatTime(DateTime.UtcNow);
            for (int i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                if (RejectMissingCaptureTime(request.Input)) continue;
                if (IsGenerationStale(request.WriteGeneration)) continue;

                await WriteIndexedRowAsync(
                    conn, tx,
                    request.Input, request.Fingerprint, request.ModelId,
                    request.ClsBlob, request.PatchBlob, request.CvGridBlob, request.CvSpec,
                    request.CvImageWidth, request.CvImageHeight, request.Exif, nowIso).ConfigureAwait(false);
                results[i] = true;
            }

            await tx.CommitAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        if (source != FeatureWriteSource.None)
        {
            for (int i = 0; i < requests.Count; i++)
            {
                if (results[i]) PublishFeatureWritten(requests[i].Fingerprint, source);
            }
        }

        return results;
    }

    private static async Task<bool> WriteIndexedCoreAsync(
        PhotoFingerprintInput input,
        string fingerprint,
        string modelId,
        byte[]? clsBlob,
        byte[]? patchBlob,
        byte[]? cvGridBlob,
        string? cvSpec,
        int cvImageWidth,
        int cvImageHeight,
        ExifSnapshot? exif,
        long? writeGeneration)
    {
        if (IsGenerationStale(writeGeneration)) return false;

        await using var conn = OpenConnectionInternal();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

        var nowIso = FormatTime(DateTime.UtcNow);
        await WriteIndexedRowAsync(
            conn, tx, input, fingerprint, modelId, clsBlob, patchBlob, cvGridBlob, cvSpec,
            cvImageWidth, cvImageHeight, exif, nowIso).ConfigureAwait(false);
        await tx.CommitAsync();
        return true;
    }

    private static async Task WriteIndexedRowAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        PhotoFingerprintInput input,
        string fingerprint,
        string modelId,
        byte[]? clsBlob,
        byte[]? patchBlob,
        byte[]? cvGridBlob,
        string? cvSpec,
        int cvImageWidth,
        int cvImageHeight,
        ExifSnapshot? exif,
        string nowIso)
    {
        await EnsurePhotoRowAsync(conn, tx, fingerprint, input, nowIso);

        if (cvGridBlob != null && cvSpec != null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                UPDATE photos
                SET cv_grid         = $cv,
                    cv_grid_spec    = $cs,
                    cv_computed_at  = $t,
                    cv_image_width  = $cw,
                    cv_image_height = $ch,
                    updated_at      = $t
                WHERE fingerprint = $fp;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$cv", cvGridBlob);
            cmd.Parameters.AddWithValue("$cs", cvSpec);
            cmd.Parameters.AddWithValue("$cw", cvImageWidth);
            cmd.Parameters.AddWithValue("$ch", cvImageHeight);
            cmd.Parameters.AddWithValue("$t", nowIso);
            await cmd.ExecuteNonQueryAsync();
        }

        if (exif.HasValue)
        {
            var snap = exif.Value;
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 任一字段为 null 时保留旧值,避免补齐路径误把已落库的 EXIF 抹掉
            cmd.CommandText = @"
                UPDATE photos
                SET focal_length  = COALESCE($fl, focal_length),
                    aperture      = COALESCE($ap, aperture),
                    shutter_speed = COALESCE($ss, shutter_speed),
                    crop_factor   = COALESCE($cf, crop_factor),
                    rating        = COALESCE($rt, rating),
                    updated_at    = $t
                WHERE fingerprint = $fp;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$fl", (object?)snap.FocalLength ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ap", (object?)snap.Aperture ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ss", (object?)snap.ShutterSpeed ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cf", (object?)snap.CropFactor ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rt", (object?)snap.Rating ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$t", nowIso);
            await cmd.ExecuteNonQueryAsync();
        }

        if (clsBlob != null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO photo_features (fingerprint, model_id, cls_vector, computed_at)
                VALUES ($fp, $m, $v, $t)
                ON CONFLICT(fingerprint, model_id) DO UPDATE SET
                    cls_vector  = excluded.cls_vector,
                    computed_at = excluded.computed_at;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$m", modelId);
            cmd.Parameters.AddWithValue("$v", clsBlob);
            cmd.Parameters.AddWithValue("$t", nowIso);
            await cmd.ExecuteNonQueryAsync();
        }

        if (patchBlob != null)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO photo_patches (fingerprint, model_id, patch_tokens, computed_at)
                VALUES ($fp, $m, $v, $t)
                ON CONFLICT(fingerprint, model_id) DO UPDATE SET
                    patch_tokens = excluded.patch_tokens,
                    computed_at  = excluded.computed_at;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$m", modelId);
            cmd.Parameters.AddWithValue("$v", patchBlob);
            cmd.Parameters.AddWithValue("$t", nowIso);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>捕获代际与当前代际不一致时视为库已重置；null 表示调用方未参与门控。</summary>
    private static bool IsGenerationStale(long? writeGeneration)
        => writeGeneration.HasValue && !IsWriteGenerationCurrent(writeGeneration.Value);

    /// <summary>在写闸外逐个调用订阅方，单个处理器失败不影响其余订阅与写入结果。</summary>
    private static void PublishFeatureWritten(string fingerprint, FeatureWriteSource source)
    {
        var handlers = _featureWrittenHandlers;
        if (handlers == null) return;

        var notice = new PhotoFeatureWriteNotice(fingerprint, source);
        foreach (Action<PhotoFeatureWriteNotice> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(notice);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[PhotoDatabase] feature-written handler failed");
            }
        }
    }

    /// <summary>
    /// 检查某指纹三路数据齐备程度,supply indexer 与相似聚类面板使用。
    /// 返回值各位表示该项缺失(true=缺失需要计算)。
    /// </summary>
    public static async Task<MissingParts> EvaluateMissingPartsAsync(string fingerprint, string modelId, string cvSpec)
    {
        Initialize();
        if (_readOnly) return new MissingParts(true, true, true);
        await using var conn = OpenConnectionInternal();

        bool needCv = true;
        bool needCls = true;
        bool needPatch = true;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT cv_grid_spec
                FROM photos WHERE fingerprint = $fp LIMIT 1;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            var spec = await cmd.ExecuteScalarAsync();
            if (spec is string s && s == cvSpec) needCv = false;
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT 1 FROM photo_features
                WHERE fingerprint = $fp AND model_id = $m LIMIT 1;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$m", modelId);
            if (await cmd.ExecuteScalarAsync() != null) needCls = false;
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT 1 FROM photo_patches
                WHERE fingerprint = $fp AND model_id = $m LIMIT 1;";
            cmd.Parameters.AddWithValue("$fp", fingerprint);
            cmd.Parameters.AddWithValue("$m", modelId);
            if (await cmd.ExecuteScalarAsync() != null) needPatch = false;
        }

        return new MissingParts(needCls, needPatch, needCv);
    }

    /// <summary>
    /// 判断库里是否已有任一 CV grid 记录。抖动判定在空库时据此短路，
    /// 不触发指纹分组与逐文件开流。库文件尚未创建时直接返回 false，不在探测中凭空建空库。
    /// </summary>
    public static async Task<bool> HasAnyCvGridAsync()
    {
        if (!_initialized)
        {
            var path = _dbPath ?? AppDataRoot.FeatureDatabasePath;
            if (string.IsNullOrEmpty(path)) return false;
            if (!File.Exists(path))
            {
                if (_dbPath != null) return false;
                var legacyPath = Path.Combine(Path.GetDirectoryName(path)!, "photos.db");
                if (!File.Exists(legacyPath)) return false;
                // 一次性迁移统一经 Initialize 的锁完成，大库备份不占用 UI 线程。
                await Task.Run(() => Initialize()).ConfigureAwait(false);
            }
            else
            {
                Initialize(path);
            }
        }

        if (_readOnly) return false;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM photos WHERE cv_grid IS NOT NULL LIMIT 1;";
        return await cmd.ExecuteScalarAsync() != null;
    }

    /// <summary>返回 photos 主表总行数,诊断用。</summary>
    public static async Task<long> CountAsync()
    {
        Initialize();
        if (_readOnly) return 0;
        await using var conn = OpenConnectionInternal();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos;";
        var n = await cmd.ExecuteScalarAsync();
        return n is long l ? l : Convert.ToInt64(n, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 在首次建库连接上写一次 WAL 日志模式。journal_mode 持久化在库文件里,
    /// 之后每条连接继承它,不需要(也不应该)在并发连接上重复设置。
    /// </summary>
    /// <param name="conn">已打开的建库连接</param>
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
        if (_dbPath == null) _dbPath = AppDataRoot.FeatureDatabasePath;
        var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        // journal_mode 是持久化到库文件的设置,只能在 Initialize 的单连接上设一次;
        // 每次开连接都设它会要求库级写锁 — 并发开几十上百个连接时互相 SQLITE_BUSY,
        // 表现为面板/索引整窗卡死。这里只留连接级(不需要库锁)的 pragma。
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = @"
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                PRAGMA busy_timeout=5000;
                PRAGMA journal_size_limit=67108864;
                PRAGMA wal_autocheckpoint=1000;";
            pragma.ExecuteNonQuery();
        }
        return conn;
    }

    private static string ResolvePath()
    {
        var path = AppDataRoot.FeatureDatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    /// <summary>
    /// 旧版本默认库名为 <c>photos.db</c>。仅在默认应用数据目录启用平滑迁移：
    /// 通过 SQLite 在线备份把主文件与 WAL 中的一致快照写入 <c>features.db</c>，
    /// 备份成功后才删除旧库。自定义初始化路径保持原样，不做探测或改名。
    /// </summary>
    private static bool MigrateLegacyDefaultDatabase(string directory)
        => TryMigrateLegacyDatabase(directory);

    /// <summary>契约自检专用迁移入口：对指定目录执行与生产默认路径相同的迁移。</summary>
    internal static bool MigrateLegacyDefaultDatabaseForTest(string directory)
        => TryMigrateLegacyDatabase(directory);

    private static bool TryMigrateLegacyDatabase(string directory)
    {
        lock (_initLock)
        {
            string featuresPath = Path.Combine(directory, "features.db");
            string legacyPath = Path.Combine(directory, "photos.db");
            if (File.Exists(featuresPath) || !File.Exists(legacyPath)) return false;

            // 先备份到临时文件再原子落位，防止迁移中途崩溃留下半成品 features.db 遮蔽旧库。
            string migratingPath = featuresPath + ".migrating";
            DeleteFailedBackupFiles(migratingPath);

            try
            {
                using (var source = new SqliteConnection($"Data Source={legacyPath};Mode=ReadOnly;Pooling=false"))
                {
                    source.Open();
                    using var destination = new SqliteConnection($"Data Source={migratingPath};Pooling=false");
                    destination.Open();
                    source.BackupDatabase(destination);
                }

                File.Move(migratingPath, featuresPath);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[PhotoDatabase] photos.db 在线备份到 features.db 失败，保留旧库");
                DeleteFailedBackupFiles(migratingPath);
                return false;
            }

            // 连接池可能仍持有旧库句柄（本进程历史上的默认连接池），先清池再删；
            // 删除失败必须保留旧库并清理不完整的新库，不能把迁移报告为成功。
            SqliteConnection.ClearAllPools();
            try
            {
                DeleteFileStrict(legacyPath);
                DeleteFileStrict(legacyPath + "-wal");
                DeleteFileStrict(legacyPath + "-shm");
            }
            catch (Exception ex)
            {
                if (File.Exists(legacyPath))
                {
                    Log.LogWarning(ex, "[PhotoDatabase] 删除旧特征库失败，回退到迁移前状态");
                    DeleteFailedBackupFiles(featuresPath);
                    return false;
                }

                Log.LogWarning(ex, "[PhotoDatabase] 旧特征库侧文件清理失败，已保留完整的新库");
            }

            return true;
        }
    }

    private static void DeleteFailedBackupFiles(string featuresPath)
    {
        try
        {
            if (File.Exists(featuresPath)) File.Delete(featuresPath);
            if (File.Exists(featuresPath + "-wal")) File.Delete(featuresPath + "-wal");
            if (File.Exists(featuresPath + "-shm")) File.Delete(featuresPath + "-shm");
        }
        catch (Exception cleanupFailure)
        {
            throw new InvalidOperationException(
                "旧特征库仍保留，但不完整的新特征库无法清理，已停止初始化", cleanupFailure);
        }
    }

    private static void DeleteFileStrict(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// 检测旧 schema:photos 表若仍持有 <c>feature_vector</c> 或 <c>heatmap</c> 列,视为 Plan-2-3 前的遗留库,
    /// 直接删除让 EnsureSchema 重建。也检测 <c>cv_image_width</c>/<c>cv_image_height</c> 列缺失(Plan-2-3)
    /// 与 <c>focal_length</c> 列缺失(Plan-2-4 EXIF 列预留),一并触发重建。
    /// 开发期用,不需要迁移用户数据。
    /// </summary>
    private static bool ShouldResetDueToLegacySchema()
    {
        if (!File.Exists(_dbPath)) return false;

        try
        {
            using var conn = OpenConnectionInternal();
            var cols = GetColumnNames(conn, "photos");
            if (cols.Count == 0) return false;
            if (cols.Contains("feature_vector") || cols.Contains("heatmap")) return true;
            if (!cols.Contains("cv_image_width") || !cols.Contains("cv_image_height")) return true;
            if (!cols.Contains("focal_length")) return true;
            return false;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[PhotoDatabase] legacy schema probe failed, will recreate");
            return true;
        }
    }

    private static HashSet<string> GetColumnNames(SqliteConnection conn, string table)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1)) result.Add(reader.GetString(1));
        }
        return result;
    }

    private static void DeleteDbFiles()
    {
        if (_dbPath == null) return;
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[PhotoDatabase] failed to delete {Path}", path);
            }
        }
    }

    private static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS photos (
                fingerprint     TEXT PRIMARY KEY,
                filename_noext  TEXT NOT NULL,
                capture_time    TEXT,
                capture_subsec  TEXT,
                rating          INTEGER,
                focal_length    REAL,
                aperture        REAL,
                shutter_speed   REAL,
                crop_factor     REAL,
                cv_grid         BLOB,
                cv_grid_spec    TEXT,
                cv_computed_at  TEXT,
                cv_image_width  INTEGER,
                cv_image_height INTEGER,
                updated_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_photos_capture_time ON photos(capture_time);
            CREATE INDEX IF NOT EXISTS idx_photos_filename     ON photos(filename_noext);
            CREATE INDEX IF NOT EXISTS idx_photos_has_cv       ON photos(fingerprint) WHERE cv_grid IS NOT NULL;

            CREATE TABLE IF NOT EXISTS photo_features (
                fingerprint TEXT NOT NULL,
                model_id    TEXT NOT NULL,
                cls_vector  BLOB NOT NULL,
                computed_at TEXT NOT NULL,
                PRIMARY KEY (fingerprint, model_id),
                FOREIGN KEY (fingerprint) REFERENCES photos(fingerprint) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_features_model ON photo_features(model_id);

            CREATE TABLE IF NOT EXISTS photo_patches (
                fingerprint  TEXT NOT NULL,
                model_id     TEXT NOT NULL,
                patch_tokens BLOB NOT NULL,
                computed_at  TEXT NOT NULL,
                PRIMARY KEY (fingerprint, model_id),
                FOREIGN KEY (fingerprint) REFERENCES photos(fingerprint) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_patches_model ON photo_patches(model_id);
        ";
        cmd.ExecuteNonQuery();
    }

    /// <summary>事务内确保 photos 主行存在:不存在则插入(填身份字段 + 时间戳),存在则不动。</summary>
    private static async Task EnsurePhotoRowAsync(
        SqliteConnection conn, SqliteTransaction tx, string fingerprint, PhotoFingerprintInput input, string? nowIso = null)
    {
        nowIso ??= FormatTime(DateTime.UtcNow);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO photos (fingerprint, filename_noext, capture_time, capture_subsec, updated_at)
            VALUES ($fp, $fn, $ct, $cs, $t)
            ON CONFLICT(fingerprint) DO UPDATE SET
                filename_noext = excluded.filename_noext,
                capture_time   = excluded.capture_time,
                capture_subsec = excluded.capture_subsec,
                updated_at     = excluded.updated_at;";
        BindIdentity(cmd, fingerprint, input);
        cmd.Parameters.AddWithValue("$t", nowIso);
        await cmd.ExecuteNonQueryAsync();
    }

    private static void BindIdentity(SqliteCommand cmd, string fingerprint, PhotoFingerprintInput input)
    {
        if (input.CaptureTime is null)
            throw new ArgumentException("特征库写入拒绝空拍摄时间", nameof(input));
        cmd.Parameters.AddWithValue("$fp", fingerprint);
        cmd.Parameters.AddWithValue("$fn", input.FilenameNoExt ?? "");
        cmd.Parameters.AddWithValue("$ct", FormatTime(input.CaptureTime));
        cmd.Parameters.AddWithValue("$cs", (object?)input.CaptureSubSec ?? DBNull.Value);
    }

    private static string FormatTime(DateTime? t)
    {
        if (!t.HasValue) throw new ArgumentException("特征库时间列拒绝空值", nameof(t));
        return PhotoFingerprint.FormatWallClock(t.Value);
    }

    private static PhotoCacheRecord ReadRecord(SqliteDataReader r)
    {
        return new PhotoCacheRecord
        {
            Fingerprint   = r.GetString(0),
            FilenameNoExt = r.GetString(1),
            CaptureTime   = r.IsDBNull(2) ? null : r.GetString(2),
            CaptureSubSec = r.IsDBNull(3) ? null : r.GetString(3),
            Rating        = r.IsDBNull(4) ? null : r.GetInt32(4),
            CvGrid        = r.IsDBNull(5) ? null : (byte[])r.GetValue(5),
            CvGridSpec    = r.IsDBNull(6) ? null : r.GetString(6),
            CvComputedAt  = r.IsDBNull(7) ? null : r.GetString(7),
            CvImageWidth  = r.IsDBNull(8) ? null : r.GetInt32(8),
            CvImageHeight = r.IsDBNull(9) ? null : r.GetInt32(9),
            UpdatedAt     = r.GetString(10),
        };
    }
}

/// <summary>photos 表的身份 + CV 列直出 POCO。DINO CLS / patch 不在此结构里,各自走纵表读取方法。</summary>
public sealed class PhotoCacheRecord
{
    public string Fingerprint { get; init; } = "";
    public string FilenameNoExt { get; init; } = "";
    public string? CaptureTime { get; init; }
    public string? CaptureSubSec { get; init; }
    public int? Rating { get; init; }
    public byte[]? CvGrid { get; init; }
    public string? CvGridSpec { get; init; }
    public string? CvComputedAt { get; init; }
    public int? CvImageWidth { get; init; }
    public int? CvImageHeight { get; init; }
    public string UpdatedAt { get; init; } = "";
}

/// <summary>CV grid 读取结果:blob + spec + 解码尺寸。尺寸为 0 表示旧记录无尺寸列(理论上 schema reset 后不应出现)。</summary>
public readonly record struct CvGridRecord(byte[] Blob, string Spec, int ImageWidth, int ImageHeight);

/// <summary>三路数据齐备评估结果。任一字段为 true 表示该项缺失,需要 indexer 补齐。</summary>
public readonly record struct MissingParts(bool NeedCls, bool NeedPatches, bool NeedCv)
{
    /// <summary>任一缺失即视为"需要处理该指纹"。</summary>
    public bool AnyMissing => NeedCls || NeedPatches || NeedCv;
}

/// <summary>
/// indexer 写库时携带的 EXIF 拍摄参数 + rating 快照(Plan-2-4)。
/// 任一字段为 null 表示该次不刷新该列(写库走 COALESCE,旧值保留)。
/// 等效焦距/光圈不入库,由训练脚本按 crop_factor 自行换算。
/// </summary>
public readonly struct ExifSnapshot
{
    /// <summary>实际焦距 mm。</summary>
    public double? FocalLength { get; init; }
    /// <summary>实际光圈 f-number。</summary>
    public double? Aperture { get; init; }
    /// <summary>快门速度,秒。</summary>
    public double? ShutterSpeed { get; init; }
    /// <summary>CMOS 倍率(等效焦距 / 实际焦距);拿不到 EquivFocalLength 时为 null。</summary>
    public double? CropFactor { get; init; }
    /// <summary>评分快照(0~5);indexer 路径从 ImageFile.Rating 直接取。</summary>
    public int? Rating { get; init; }
}

/// <summary>批量特征写入的一条请求，字段语义与 <see cref="PhotoDatabase.WriteIndexedAsync"/> 一致。</summary>
public sealed record IndexedWriteRequest(
    PhotoFingerprintInput Input,
    string Fingerprint,
    string ModelId,
    byte[]? ClsBlob,
    byte[]? PatchBlob,
    byte[]? CvGridBlob,
    string? CvSpec,
    int CvImageWidth = 0,
    int CvImageHeight = 0,
    ExifSnapshot? Exif = null,
    long? WriteGeneration = null);
