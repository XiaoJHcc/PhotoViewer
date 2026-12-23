using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 抖动判定服务:读 photos.cv_grid + cv_image_width/height,跑
/// <see cref="CvHeatmap.BuildShakeField"/> + <see cref="CvHeatmap.FitRigidMotion"/> + <see cref="ShakeClassifier.Classify"/>,
/// 把结果回填到 <see cref="ImageFile.IsShake"/>,驱动缩略图卡片的"抖"徽标。
///
/// 数据完全来自数据库 — 不再触发任何图像解码或 ONNX 推理。未入库的指纹组对应文件留 null(不挂徽标)。
/// 进程内按指纹缓存,避免同一文件夹反复扫描时重复读 DB。
/// </summary>
public static class ShakeFlagService
{
    private static readonly ILogger Log = AppLog.For(typeof(ShakeFlagService));

    /// <summary>指纹 → 判定结果。指纹相同的 RAW/HEIF/JPG 共享同一判定。</summary>
    private static readonly ConcurrentDictionary<string, ShakeVerdict> _cache = new();

    /// <summary>判定缓存写入锁：代际检查与写入在同一把锁内完成，避免清库瞬间回填旧判定。</summary>
    private static readonly object _cacheLock = new();

    /// <summary>缓存代际，每次全量失效递增；评估方携带捕获值，锁内不一致即丢弃。</summary>
    private static long _cacheEpoch;

    /// <summary>
    /// 通知订阅者(FolderViewModel)对当前 AllFiles 重新评估。
    /// 库被清空后触发,让"抖"徽标在不重开文件夹的情况下立即消失。
    /// </summary>
    public static event Action? RecheckRequested;

    /// <summary>特征写入后按受影响指纹通知重判；与批量索引解耦，Standard 版同样可用。</summary>
    public static event Action<string>? FingerprintRecheckRequested;

    /// <summary>
    /// 批量评估文件列表:按指纹分组、查 DB、回填 <see cref="ImageFile.IsShake"/>。
    /// 主要触发点:文件夹加载完成、批量索引结束。多次调用安全(幂等)。
    /// </summary>
    public static async Task EvaluateAsync(IReadOnlyList<ImageFile> files, CancellationToken ct = default)
    {
        if (files == null || files.Count == 0) return;

        // 竞态修复:调用方传入的是活动集合(如 FolderViewModel.AllFiles,文件夹加载期会被改写),
        // 本方法同步前导段在调用方线程执行——先做快照,后续枚举不再触碰活动集合。
        files = files.ToArray();

        ct.ThrowIfCancellationRequested();

        // 空库短路:没有任何 CV grid 时,所有文件直接归为未判定(库清空后内存里的旧徽标也必须清零),
        // 不做指纹分组、不打开任何照片文件。探测失败同样按未判定处理。
        bool hasAnyCvGrid;
        try
        {
            hasAnyCvGrid = await PhotoDatabase.HasAnyCvGridAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[ShakeFlagService] cv grid probe failed");
            hasAnyCvGrid = false;
        }
        if (!hasAnyCvGrid)
        {
            await ApplyVerdictAsync(files, null).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<FingerprintGroup> groups;
        try
        {
            groups = await FingerprintGrouping.GroupByFingerprintAsync(files, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 后发评估取代本次请求:静默退出,不写错误日志。
            return;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[ShakeFlagService] group failed");
            return;
        }

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(group.Fingerprint))
            {
                await ApplyVerdictAsync(group.Files, null).ConfigureAwait(false);
                continue;
            }

            try
            {
                // 查库前捕获缓存代际：清库期间算出的旧判定不得回填。
                long cacheEpoch = CaptureCacheEpoch();
                ShakeVerdict? verdict = null;
                if (TryGetCached(group.Fingerprint, out var cached))
                {
                    verdict = cached;
                }
                else
                {
                    var record = await PhotoDatabase.ReadCvGridAsync(group.Fingerprint).ConfigureAwait(false);
                    if (record is { } rec && rec.Spec == CvGridResult.CurrentVersion
                        && rec.ImageWidth > 0 && rec.ImageHeight > 0)
                    {
                        var cv = CvGridResult.Decode(rec.Blob, rec.Spec);
                        if (cv != null)
                        {
                            float diagonal = MathF.Sqrt(
                                (float)rec.ImageWidth * rec.ImageWidth
                                + (float)rec.ImageHeight * rec.ImageHeight);
                            var field = CvHeatmap.BuildShakeField(cv, diagonal);
                            var rigid = CvHeatmap.FitRigidMotion(field);
                            verdict = ShakeClassifier.Classify(rigid, diagonal);
                            TryPutCache(group.Fingerprint, verdict.Value, cacheEpoch);
                        }
                    }
                }

                await ApplyVerdictAsync(group.Files, verdict).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[ShakeFlagService] evaluate failed for {GroupRepresentativeName}", group.Representative.Name);
                await ApplyVerdictAsync(group.Files, null).ConfigureAwait(false);
            }
        }
    }

    /// <summary>清空进程缓存,并广播重新评估请求(订阅者通常是 FolderViewModel,会带上当前 AllFiles 调回 <see cref="EvaluateAsync"/>)。
    /// 由特征库重置事件调用 — 库被清空后,所有 IsShake 会被重置为 null,"抖"徽标即时消失。</summary>
    public static void InvalidateAll()
    {
        lock (_cacheLock)
        {
            Interlocked.Increment(ref _cacheEpoch);
            _cache.Clear();
        }
        RecheckRequested?.Invoke();
    }

    /// <summary>取得当前缓存代际；评估任务在查库前捕获，回填时校验。</summary>
    internal static long CaptureCacheEpoch()
    {
        lock (_cacheLock) return _cacheEpoch;
    }

    /// <summary>锁内校验代际后回填判定；清库后旧代际结果返回 false 且不写入。</summary>
    internal static bool TryPutCache(string fingerprint, ShakeVerdict verdict, long capturedEpoch)
    {
        lock (_cacheLock)
        {
            if (_cacheEpoch != capturedEpoch) return false;
            _cache[fingerprint] = verdict;
            return true;
        }
    }

    /// <summary>契约自检：检查指定指纹是否仍在判定缓存中。</summary>
    internal static bool ContainsCacheForTest(string fingerprint)
        => _cache.ContainsKey(fingerprint);

    private static bool TryGetCached(string fingerprint, out ShakeVerdict verdict)
    {
        lock (_cacheLock) return _cache.TryGetValue(fingerprint, out verdict);
    }

    // ---- 统一内存管控 ----

    static ShakeFlagService()
    {
        PhotoDatabase.DatabaseReset += InvalidateAll;
        PhotoDatabase.FeatureWritten += OnFeatureWritten;
        MemoryGovernor.Register(new CacheMemoryClient());
    }

    /// <summary>特征写入后只作废该指纹判定，并通知编排方重判对应文件。</summary>
    private static void OnFeatureWritten(PhotoFeatureWriteNotice notice)
    {
        if (string.IsNullOrEmpty(notice.Fingerprint)) return;
        lock (_cacheLock)
        {
            _cache.TryRemove(notice.Fingerprint, out _);
            // 推进代际：在途评估持有的旧代际结果不得在作废后回填。
            Interlocked.Increment(ref _cacheEpoch);
        }
        try
        {
            FingerprintRecheckRequested?.Invoke(notice.Fingerprint);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[ShakeFlagService] fingerprint recheck handler failed");
        }
    }

    /// <summary>内存客户端:判定缓存(条数 × ~512B 估算);Warning 起清缓存(判定可随时从 DB 重算,不触发 RecheckRequested)。</summary>
    private sealed class CacheMemoryClient : IMemoryClient
    {
        public string Name => "ShakeFlagService";
        public long FootprintBytes => _cache.Count * 512L;
        public void Trim(PressureLevel level)
        {
            if (level < PressureLevel.Warning) return;
            lock (_cacheLock)
            {
                _cache.Clear();
                Interlocked.Increment(ref _cacheEpoch);
            }
        }
    }

    /// <summary>把同一指纹组内所有文件的 IsShake 与判定标签设为同一值。null 表示"未判定"(无 cv_grid 或解码失败)。</summary>
    private static async Task ApplyVerdictAsync(IReadOnlyList<ImageFile> files, ShakeVerdict? verdict)
    {
        bool? isShake = verdict.HasValue ? ShakeClassifier.IsShake(verdict.Value) : (bool?)null;
        string? shakeLabel = isShake == true ? ShakeClassifier.FormatLabel(verdict!.Value) : null;
        if (UiDispatcher.CurrentOrNull is { } dispatcher && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(() => ApplyVerdictCore(files, isShake, shakeLabel)).ConfigureAwait(false);
            return;
        }
        ApplyVerdictCore(files, isShake, shakeLabel);
    }

    private static void ApplyVerdictCore(IReadOnlyList<ImageFile> files, bool? isShake, string? shakeLabel)
    {
        foreach (var file in files)
        {
            file.ShakeLabel = shakeLabel;
            file.IsShake = isShake;
        }
    }
}
