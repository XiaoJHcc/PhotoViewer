using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;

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
    /// <summary>指纹 → 判定结果。指纹相同的 RAW/HEIF/JPG 共享同一判定。</summary>
    private static readonly ConcurrentDictionary<string, ShakeVerdict> _cache = new();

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
            Console.WriteLine($"[ShakeFlagService] cv grid probe failed: {ex.Message}");
            hasAnyCvGrid = false;
        }
        if (!hasAnyCvGrid)
        {
            ApplyVerdict(files, null);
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
            Console.WriteLine($"[ShakeFlagService] group failed: {ex.Message}");
            return;
        }

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(group.Fingerprint))
            {
                ApplyVerdict(group.Files, null);
                continue;
            }

            try
            {
                ShakeVerdict? verdict = null;
                if (_cache.TryGetValue(group.Fingerprint, out var cached))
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
                            _cache[group.Fingerprint] = verdict.Value;
                        }
                    }
                }

                ApplyVerdict(group.Files, verdict);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ShakeFlagService] evaluate failed for {group.Representative.Name}: {ex.Message}");
                ApplyVerdict(group.Files, null);
            }
        }
    }

    /// <summary>清空进程缓存,并广播重新评估请求(订阅者通常是 FolderViewModel,会带上当前 AllFiles 调回 <see cref="EvaluateAsync"/>)。
    /// 由特征库重置事件调用 — 库被清空后,所有 IsShake 会被重置为 null,"抖"徽标即时消失。</summary>
    public static void InvalidateAll()
    {
        _cache.Clear();
        RecheckRequested?.Invoke();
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
        _cache.TryRemove(notice.Fingerprint, out _);
        try
        {
            FingerprintRecheckRequested?.Invoke(notice.Fingerprint);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ShakeFlagService] fingerprint recheck handler failed: {ex}");
        }
    }

    /// <summary>内存客户端:判定缓存(条数 × ~512B 估算);Warning 起清缓存(判定可随时从 DB 重算,不触发 RecheckRequested)。</summary>
    private sealed class CacheMemoryClient : IMemoryClient
    {
        public string Name => "ShakeFlagService";
        public long FootprintBytes => _cache.Count * 512L;
        public void Trim(PressureLevel level)
        {
            if (level >= PressureLevel.Warning) _cache.Clear();
        }
    }

    /// <summary>把同一指纹组内所有文件的 IsShake 设为同一值。null 表示"未判定"(无 cv_grid 或解码失败)。</summary>
    private static void ApplyVerdict(IReadOnlyList<ImageFile> files, ShakeVerdict? verdict)
    {
        bool? isShake = verdict.HasValue ? ShakeClassifier.IsShake(verdict.Value) : (bool?)null;
        foreach (var file in files)
        {
            file.IsShake = isShake;
        }
    }
}
