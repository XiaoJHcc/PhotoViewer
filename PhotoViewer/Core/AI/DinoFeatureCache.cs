using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.AI;

/// <summary>
/// DINOv3 [CLS] 特征向量缓存门面:按 <see cref="PhotoFingerprint"/> 命中 <see cref="PhotoDatabase"/>,
/// 缓存未命中时解码缩略图 → 走 <see cref="DinoFeatureExtractor"/> 推理 → 写回数据库。
/// 同次曝光的 RAW/JPG/HEIF 共享同一指纹,只会算一次。
///
/// 写入侧只负责 CLS:patch token 的入库由 <see cref="FolderFeatureIndexer"/> 主路径独占,
/// 避免诊断页 / 单图查询触发 patch 回写造成事务交错。
/// </summary>
public static class DinoFeatureCache
{
    private static readonly ILogger Log = AppLog.For(typeof(DinoFeatureCache));

    /// <summary>喂给 DINO 的图片短边像素(大于模型输入边长即可,留余量给中心裁剪/缩放)。</summary>
    private const int FeaturingShortSide = 560;

    /// <summary>
    /// 进程内指纹 → 向量缓存,避免同一会话内重复查数据库。
    /// 值为长度 <see cref="DinoModelResources.FeatureDim"/> 的只读向量引用。
    /// </summary>
    private static readonly ConcurrentDictionary<string, float[]> _memoryCache = new();

    /// <summary>内存缓存写入锁：代际检查与写入在同一把锁内完成，避免清库瞬间回填旧结果。</summary>
    private static readonly object _cacheLock = new();

    /// <summary>缓存代际，每次全量失效递增；回填方携带捕获值，锁内不一致即丢弃。</summary>
    private static long _cacheEpoch;

    /// <summary>
    /// 按指纹单飞:底层任务使用独立聚合取消源,不捕获首个调用方的令牌;
    /// 每个调用方只取消自己的等待,最后一个等待者退出时才取消共享任务。
    /// </summary>
    private static readonly Dictionary<string, InflightEntry> _inflight = new(StringComparer.Ordinal);
    private static readonly object _inflightLock = new();

    private sealed class InflightEntry
    {
        public InflightEntry(CancellationTokenSource cts, Task<float[]?> task)
        {
            Cts = cts;
            Task = task;
        }

        public CancellationTokenSource Cts { get; }
        public Task<float[]?> Task { get; }
        public int Waiters;
    }

    /// <summary>
    /// 取得 <paramref name="file"/> 的 [CLS] 特征向量(L2 归一化)。
    /// 流程:EXIF → 指纹 → 进程缓存 → 数据库缓存 → 推理并写回。
    /// 任一阶段失败(缺 EXIF、缩略图失败、模型缺失)返回 null。
    /// </summary>
    public static async Task<float[]?> GetOrComputeAsync(ImageFile file, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        var fingerprint = await ComputeFingerprintAsync(file, ct).ConfigureAwait(false);
        if (fingerprint == null) return null;

        if (_memoryCache.TryGetValue(fingerprint, out var cached)) return cached;

        return await SingleFlightAsync(
            fingerprint,
            token => ComputeAndStoreAsync(fingerprint, file, token),
            ct).ConfigureAwait(false);
    }

    /// <summary>契约自检入口：用同一单飞协调器运行受控计算，验证等待者取消隔离。</summary>
    internal static Task<float[]?> ComputeSingleFlightForTestAsync(
        string fingerprint,
        Func<CancellationToken, Task<float[]?>> compute,
        CancellationToken ct)
        => SingleFlightAsync(fingerprint, compute, ct);

    private static async Task<float[]?> SingleFlightAsync(
        string fingerprint,
        Func<CancellationToken, Task<float[]?>> compute,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        InflightEntry entry;
        lock (_inflightLock)
        {
            if (!_inflight.TryGetValue(fingerprint, out entry!))
            {
                var cts = new CancellationTokenSource();
                // 共享任务只使用聚合令牌；各等待者通过 WaitAsync(ct) 独立取消。
                var task = Task.Run(() => compute(cts.Token), CancellationToken.None);
                entry = new InflightEntry(cts, task);
                _inflight[fingerprint] = entry;
                _ = task.ContinueWith(
                    _ => cts.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            entry.Waiters++;
        }

        try
        {
            return await entry.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            LeaveSingleFlight(fingerprint, entry);
        }
    }

    private static void LeaveSingleFlight(string fingerprint, InflightEntry entry)
    {
        bool cancelShared = false;
        lock (_inflightLock)
        {
            if (--entry.Waiters > 0) return;
            if (_inflight.TryGetValue(fingerprint, out var current)
                && ReferenceEquals(current, entry))
            {
                _inflight.Remove(fingerprint);
            }
            cancelShared = true;
        }

        if (!cancelShared) return;
        try
        {
            entry.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 共享任务已经结束并释放了取消源。
        }
    }

    /// <summary>
    /// 将外部计算好的向量写入进程内存缓存(不写数据库)。
    /// 供 <see cref="FolderFeatureIndexer"/> 在批量写库后同步内存缓存,避免下次查询再走数据库。
    /// 写库代际或缓存代际在等待期间变化时不写入并返回 false。
    /// </summary>
    /// <param name="fingerprint">照片指纹</param>
    /// <param name="vector">L2 归一化向量</param>
    /// <param name="writeGeneration">组创建时捕获的写入代际</param>
    /// <param name="capturedEpoch">计算开始前捕获的缓存代际</param>
    /// <returns>是否真正写入</returns>
    internal static bool TryPutMemoryCache(
        string fingerprint, float[] vector, long writeGeneration, long capturedEpoch)
    {
        lock (_cacheLock)
        {
            if (_cacheEpoch != capturedEpoch) return false;
            if (!PhotoDatabase.IsWriteGenerationCurrent(writeGeneration)) return false;
            _memoryCache[fingerprint] = vector;
            return true;
        }
    }

    /// <summary>取得当前缓存代际；计算任务在开始前捕获，回填时校验。</summary>
    internal static long CaptureCacheEpoch()
    {
        lock (_cacheLock) return _cacheEpoch;
    }

    /// <summary>契约自检：检查指定指纹是否仍在进程缓存中。</summary>
    internal static bool ContainsMemoryCacheForTest(string fingerprint)
        => _memoryCache.ContainsKey(fingerprint);

    /// <summary>
    /// 清空进程内存缓存与计算闸门。由特征库重置事件调用，
    /// 避免库被清空后仍从内存里命中老向量。
    /// </summary>
    public static void InvalidateAll()
    {
        lock (_cacheLock)
        {
            _cacheEpoch++;
            _memoryCache.Clear();
        }

        InflightEntry[] entries;
        lock (_inflightLock)
        {
            entries = new InflightEntry[_inflight.Count];
            _inflight.Values.CopyTo(entries, 0);
            _inflight.Clear();
        }

        foreach (var entry in entries)
        {
            try
            {
                entry.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 该共享任务已经结束。
            }
        }
    }

    // ---- 统一内存管控 ----

    static DinoFeatureCache()
    {
        PhotoDatabase.DatabaseReset += InvalidateAll;
        MemoryGovernor.Register(new CacheMemoryClient());
    }

    /// <summary>内存客户端:CLS 向量占用(条数 × 维数 × 4B);Warning 起清进程缓存(特征可从 DB 重读)。</summary>
    private sealed class CacheMemoryClient : IMemoryClient
    {
        public string Name => "DinoFeatureCache";
        public long FootprintBytes => (long)_memoryCache.Count * DinoModelResources.FeatureDim * sizeof(float);
        public void Trim(PressureLevel level)
        {
            if (level < PressureLevel.Warning) return;
            lock (_cacheLock)
            {
                Interlocked.Increment(ref _cacheEpoch);
                _memoryCache.Clear();
            }
        }
    }

    /// <summary>
    /// 不触发推理,仅从进程缓存或数据库里读。用于"只用已有特征做聚类"的快速路径。
    /// </summary>
    public static async Task<float[]?> TryReadAsync(ImageFile file, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        var fingerprint = await GetFingerprintAsync(file, ct).ConfigureAwait(false);
        if (fingerprint == null) return null;

        return await ReadAsync(fingerprint, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 按指纹读已有特征(进程缓存 → 数据库),不触发推理;未命中返回 null。
    /// </summary>
    /// <param name="fingerprint">照片指纹</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>L2 归一化向量,未入库时为 null</returns>
    public static async Task<float[]?> ReadAsync(string fingerprint, CancellationToken ct = default)
    {
        if (_memoryCache.TryGetValue(fingerprint, out var cached)) return cached;

        ct.ThrowIfCancellationRequested();
        long writeGeneration = PhotoDatabase.CaptureWriteGeneration();
        long cacheEpoch = CaptureCacheEpoch();
        var vector = await ReadFromDatabaseAsync(fingerprint).ConfigureAwait(false);
        if (vector != null)
            TryPutMemoryCache(fingerprint, vector, writeGeneration, cacheEpoch);
        return vector;
    }

    /// <summary>
    /// 计算指纹(依赖 EXIF;为此确保 EXIF 已加载)。无法取到稳定时间戳时返回 null。
    /// 供相似聚类在读取向量前先做"同次曝光/伴侣文件"剔除。
    /// </summary>
    /// <param name="file">照片文件</param>
    /// <param name="ct">取消令牌</param>
    public static async Task<string?> GetFingerprintAsync(ImageFile file, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return await ComputeFingerprintAsync(file, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 计算指纹(依赖 EXIF;为此确保 EXIF 已加载)。无法取到稳定时间戳时返回 null。
    /// </summary>
    private static async Task<string?> ComputeFingerprintAsync(ImageFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // ImageFile.LoadExifDataAsync 内部做了"已加载/加载中"去抖,可安全重复调用。
        var exif = await file.LoadExifDataAsync().ConfigureAwait(false);
        if (!file.ModifiedDate.HasValue)
        {
            // 基础属性可能还没加载:补一次
            await file.LoadBasicPropertiesAsync().ConfigureAwait(false);
        }

        var fallback = file.ModifiedDate?.UtcDateTime;
        var input = ExifFingerprintFactory.BuildInput(file.Name, exif, fallback);
        return input is null ? null : PhotoFingerprint.Compute(input);
    }

    /// <summary>
    /// 核心计算路径:先查数据库,miss 则解码 + 推理 + 写回(只写 CLS)。
    /// </summary>
    private static async Task<float[]?> ComputeAndStoreAsync(string fingerprint, ImageFile file, CancellationToken ct)
    {
        // 计算开始前捕获写入代际与缓存代际：清库后本次结果既不能落盘，也不能回填进程缓存。
        long writeGeneration = PhotoDatabase.CaptureWriteGeneration();
        long cacheEpoch = CaptureCacheEpoch();

        var dbVector = await ReadFromDatabaseAsync(fingerprint).ConfigureAwait(false);
        if (dbVector != null)
        {
            if (!ct.IsCancellationRequested)
                TryPutMemoryCache(fingerprint, dbVector, writeGeneration, cacheEpoch);
            return dbVector;
        }

        DecodedImage? bitmap = null;
        AnalysisImageLease? lease = null;
        try
        {
            lease = await BitmapLoader
                .AcquireAnalysisThumbnailAsync(file.File, FeaturingShortSide, ct)
                .ConfigureAwait(false);
            bitmap = lease.Image;
            if (bitmap == null)
            {
                Log.LogDebug($"[DinoFeatureCache] no thumbnail for {file.Name}, skip");
                return null;
            }

            var vector = await DinoFeatureExtractor.ExtractAsync(bitmap, ct).ConfigureAwait(false);

            // 最后一个等待者已取消则不再落库；写库本身按不可取消的物理提交执行。
            ct.ThrowIfCancellationRequested();
            var input = ExifFingerprintFactory.BuildInput(file.Name, file.ExifData, file.ModifiedDate?.UtcDateTime);
            if (input is null) return vector;
            bool persisted = false;
            try
            {
                persisted = await PhotoDatabase
                    .WriteFeatureAsync(input, fingerprint, DinoModelResources.ModelId, EncodeVector(vector), writeGeneration)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[DinoFeatureCache] persist failed for {FileName}", file.Name);
            }

            if (persisted && !ct.IsCancellationRequested)
                TryPutMemoryCache(fingerprint, vector, writeGeneration, cacheEpoch);

            return vector;
        }
        catch (FileNotFoundException fnf)
        {
            Log.LogWarning(fnf, "[DinoFeatureCache] model missing");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[DinoFeatureCache] extract failed for {FileName}", file.Name);
            return null;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    /// <summary>
    /// 从 <see cref="PhotoDatabase"/> 读取并解码向量;`(fingerprint, model_id)` 不命中视为 miss。
    /// </summary>
    private static async Task<float[]?> ReadFromDatabaseAsync(string fingerprint)
    {
        try
        {
            var blob = await PhotoDatabase.ReadFeatureAsync(fingerprint, DinoModelResources.ModelId).ConfigureAwait(false);
            return blob == null ? null : DecodeVector(blob);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[DinoFeatureCache] db read failed ({Fingerprint})", fingerprint);
            return null;
        }
    }

    /// <summary>按小端 float32 连续编码为 BLOB。</summary>
    private static byte[] EncodeVector(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        for (int i = 0; i < vector.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float), sizeof(float)), vector[i]);
        }
        return bytes;
    }

    /// <summary>按小端 float32 解码;长度非整数倍或与期望维度不符时返回 null。</summary>
    private static float[]? DecodeVector(byte[] blob)
    {
        if (blob.Length == 0 || blob.Length % sizeof(float) != 0) return null;
        int len = blob.Length / sizeof(float);
        if (len != DinoModelResources.FeatureDim) return null;

        var vector = new float[len];
        for (int i = 0; i < len; i++)
        {
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(i * sizeof(float), sizeof(float)));
        }
        return vector;
    }
}
