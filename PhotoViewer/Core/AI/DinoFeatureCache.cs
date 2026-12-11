using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Image;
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
    /// <summary>喂给 DINO 的图片短边像素(大于模型输入边长即可,留余量给中心裁剪/缩放)。</summary>
    private const int FeaturingShortSide = 560;

    /// <summary>
    /// 进程内指纹 → 向量缓存,避免同一会话内重复查数据库。
    /// 值为长度 <see cref="DinoModelResources.FeatureDim"/> 的只读向量引用。
    /// </summary>
    private static readonly ConcurrentDictionary<string, float[]> _memoryCache = new();

    /// <summary>
    /// 按指纹互斥的计算闸门:同一指纹并发进来时,只跑一次推理,其余等结果。
    /// </summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<float[]?>>> _inflight = new();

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

        // 用 Lazy 实现同一指纹的"只跑一次"语义;共用同一 Task 的 awaiter 自然并发等待。
        var lazy = _inflight.GetOrAdd(fingerprint, fp => new Lazy<Task<float[]?>>(
            () => ComputeAndStoreAsync(fp, file, ct),
            LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        finally
        {
            _inflight.TryRemove(fingerprint, out _);
        }
    }

    /// <summary>
    /// 将外部计算好的向量写入进程内存缓存(不写数据库)。
    /// 供 <see cref="FolderFeatureIndexer"/> 在批量写库后同步内存缓存,避免下次查询再走数据库。
    /// </summary>
    public static void PutMemoryCache(string fingerprint, float[] vector)
    {
        _memoryCache[fingerprint] = vector;
    }

    /// <summary>
    /// 清空进程内存缓存与计算闸门。由特征库重置事件调用，
    /// 避免库被清空后仍从内存里命中老向量。
    /// </summary>
    public static void InvalidateAll()
    {
        _memoryCache.Clear();
        _inflight.Clear();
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
            if (level >= PressureLevel.Warning) _memoryCache.Clear();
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
        var vector = await ReadFromDatabaseAsync(fingerprint).ConfigureAwait(false);
        if (vector != null && PhotoDatabase.IsWriteGenerationCurrent(writeGeneration))
            _memoryCache[fingerprint] = vector;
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
        var input = PhotoFingerprint.BuildInput(file.Name, exif, fallback);
        if (!input.CaptureTime.HasValue) return null;

        return PhotoFingerprint.Compute(input);
    }

    /// <summary>
    /// 核心计算路径:先查数据库,miss 则解码 + 推理 + 写回(只写 CLS)。
    /// </summary>
    private static async Task<float[]?> ComputeAndStoreAsync(string fingerprint, ImageFile file, CancellationToken ct)
    {
        // 计算开始前捕获写入代际：清库后本次结果既不能落盘，也不能回填进程缓存。
        long writeGeneration = PhotoDatabase.CaptureWriteGeneration();

        var dbVector = await ReadFromDatabaseAsync(fingerprint).ConfigureAwait(false);
        if (dbVector != null)
        {
            if (PhotoDatabase.IsWriteGenerationCurrent(writeGeneration))
                _memoryCache[fingerprint] = dbVector;
            return dbVector;
        }

        DecodedImage? bitmap = null;
        try
        {
            bitmap = await ThumbnailService.GetThumbnailAsync(file.File, FeaturingShortSide).ConfigureAwait(false);
            if (bitmap == null)
            {
                Console.WriteLine($"[DinoFeatureCache] no thumbnail for {file.Name}, skip");
                return null;
            }

            var vector = await DinoFeatureExtractor.ExtractAsync(bitmap, ct).ConfigureAwait(false);

            // 先落库、后进内存缓存：写入被代际门控丢弃或失败时不留旧向量。
            var input = PhotoFingerprint.BuildInput(file.Name, file.ExifData, file.ModifiedDate?.UtcDateTime);
            bool persisted = false;
            try
            {
                persisted = await PhotoDatabase
                    .WriteFeatureAsync(input, fingerprint, DinoModelResources.ModelId, EncodeVector(vector), writeGeneration)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DinoFeatureCache] persist failed for {file.Name}: {ex.Message}");
            }

            if (persisted && PhotoDatabase.IsWriteGenerationCurrent(writeGeneration))
                _memoryCache[fingerprint] = vector;

            return vector;
        }
        catch (FileNotFoundException fnf)
        {
            Console.WriteLine($"[DinoFeatureCache] model missing: {fnf.Message}");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DinoFeatureCache] extract failed for {file.Name}: {ex.Message}");
            return null;
        }
        finally
        {
            bitmap?.Dispose();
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
            Console.WriteLine($"[DinoFeatureCache] db read failed ({fingerprint}): {ex.Message}");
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
