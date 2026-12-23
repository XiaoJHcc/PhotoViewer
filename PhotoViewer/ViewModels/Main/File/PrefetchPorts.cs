using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.ViewModels.Settings;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 预取浏览端口：把主屏当前照片、筛选列表快照、翻页方向与分析栏可见性投影给
/// <see cref="BitmapPrefetcher"/>，共享预取器不持有任何视图模型类型（CACHE-06）。
/// </summary>
internal sealed class PrefetchBrowseSource : IPrefetchBrowseSource
{
    private readonly IFilePaneHost _host;
    private readonly ThumbnailListViewModel _list;

    public PrefetchBrowseSource(IFilePaneHost host, ThumbnailListViewModel list)
    {
        _host = host;
        _list = list;
    }

    public ImageFile? CurrentFile => _host.CurrentFile;

    public IReadOnlyList<ImageFile> GetVisibleFiles() => _list.FilteredFiles;

    public int FlipDirection => _list.FlipDirection;

    public bool IsAnalysisViewVisible => _host.IsAnalysisViewVisible;
}

/// <summary>
/// 预取设置端口：转发性能模式推导的后台并发、沿 P0 深度与预取参数，并把档位变化通知预取器。
/// 订阅由适配器自身持有，随 <see cref="Dispose"/> 与预取器一同释放。
/// </summary>
internal sealed class PrefetchSettingsSource : IPrefetchSettingsSource, IDisposable
{
    private readonly SettingsViewModel _settings;
    private readonly IDisposable _modeSubscription;

    public PrefetchSettingsSource(SettingsViewModel settings)
    {
        _settings = settings;
        _modeSubscription = _settings.WhenAnyValue(s => s.PerformanceMode)
            .Subscribe(_ => PerformanceSettingsChanged?.Invoke());
    }

    public int BackgroundParallelism => _settings.ResolvedBackgroundParallelism;

    public int AlongsideP0Depth => _settings.ResolvedAlongsideP0Depth;

    public int PreloadForwardCount => _settings.ResolvedPreloadForwardCount;

    public int PreloadBackwardCount => _settings.ResolvedPreloadBackwardCount;

    public int VisibleCenterPreloadCount => _settings.ResolvedVisibleCenterPreloadCount;

    public int VisibleCenterDelayMs => _settings.ResolvedVisibleCenterDelayMs;

    public event Action? PerformanceSettingsChanged;

    public void Dispose() => _modeSubscription.Dispose();
}

/// <summary>
/// 分析预热端口：命中即返回，miss 则读库 + 派生层现算 + 落缓存；任一阶段失败静默跳过。
/// PCA SVD 是切图卡顿的主因，邻居预取后提前算好，切图变成纯 UI 线程 swap。
/// </summary>
internal sealed class PrefetchAnalysisPrewarmer : IPrefetchAnalysisPrewarmer
{
    private static readonly ILogger Log = AppLog.For<PrefetchAnalysisPrewarmer>();

    public async Task PrewarmAsync(ImageFile file, CancellationToken cancellationToken)
    {
        try
        {
            var fingerprint = await AnalysisDataReader.ComputeFingerprintAsync(file, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrEmpty(fingerprint)) return;
            if (AnalysisResultCache.TryGet(fingerprint) != null) return;

            long epoch = AnalysisResultCache.CaptureEpoch();
            var data = await AnalysisDataReader.ReadByFingerprintAsync(fingerprint, cancellationToken)
                .ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return;

            var entry = AnalysisComputer.Compute(data);
            AnalysisResultCache.Put(fingerprint, entry, epoch);
        }
        catch (OperationCanceledException) { /* 取消正常 */ }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[PrefetchAnalysis] analysis prewarm failed for {FileName}", file.Name);
        }
    }
}
