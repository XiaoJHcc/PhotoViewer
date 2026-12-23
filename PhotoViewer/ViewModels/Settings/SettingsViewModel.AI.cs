using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Reactive;
using System.Threading.Tasks;
using ReactiveUI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel
{
    //////////////
    /// AI / 相似聚类
    //////////////

    /// <summary>相似聚类阈值滑块的下限（75%）。</summary>
    public const double SimilarityThresholdMin = 0.75;

    /// <summary>相似聚类阈值滑块的上限（95%）。</summary>
    public const double SimilarityThresholdMax = 0.95;

    /// <summary>相似聚类最多返回项数滑块的下限。</summary>
    public const int SimilarityMaxResultsMin = 1;

    /// <summary>相似聚类最多返回项数滑块的上限。</summary>
    public const int SimilarityMaxResultsMax = 32;

    private double _similarityThreshold = 0.85;
    /// <summary>
    /// 相似聚类列表中显示的最低相似度（cosine 归一化分数，0~1）。
    /// </summary>
    public double SimilarityThreshold
    {
        get => _similarityThreshold;
        set
        {
            var clamped = Math.Clamp(value, SimilarityThresholdMin, SimilarityThresholdMax);
            this.RaiseAndSetIfChanged(ref _similarityThreshold, clamped);
        }
    }

    private int _similarityMaxResults = 8;
    /// <summary>
    /// 相似聚类一次最多返回的项数（1~32）。
    /// </summary>
    public int SimilarityMaxResults
    {
        get => _similarityMaxResults;
        set
        {
            var clamped = Math.Clamp(value, SimilarityMaxResultsMin, SimilarityMaxResultsMax);
            this.RaiseAndSetIfChanged(ref _similarityMaxResults, clamped);
            this.RaisePropertyChanged(nameof(SimilarityMaxResultsExp));
        }
    }

    /// <summary>
    /// 1~32 的指数映射（0~1）；让滑条在低值区间分辨率更高，匹配 1/2/4/8/16/32 的直觉。
    /// </summary>
    public double SimilarityMaxResultsExp
    {
        get => ToExp(SimilarityMaxResults, SimilarityMaxResultsMin, SimilarityMaxResultsMax);
        set => SimilarityMaxResults = FromExp(value, SimilarityMaxResultsMin, SimilarityMaxResultsMax);
    }

    private static double ToExp(double value, double min, double max)
    {
        if (max <= 0) return 0;
        if (min <= 0) min = 1;
        value = Math.Clamp(value, min, max);
        var denom = Math.Log(max / min, 2);
        if (denom == 0) return 0;
        var t = Math.Log(value / min, 2) / denom;
        if (double.IsNaN(t) || double.IsInfinity(t)) return 0;
        return Math.Clamp(t, 0, 1);
    }

    private static int FromExp(double t, double min, double max)
    {
        t = Math.Clamp(t, 0, 1);
        if (min <= 0) min = 1;
        if (max < min) max = min;
        return (int)Math.Round(min * Math.Pow(max / min, t));
    }

    // ── 分析诊断 ─────────────────────────────────────────────────────────────

    private bool _analysisImmediateCompute = false;
    /// <summary>分析栏即时计算 DINO 诊断；缺失时只计算 PCA 与 Cosine 所需数据。</summary>
    public bool AnalysisImmediateCompute
    {
        get => _analysisImmediateCompute;
        set => this.RaiseAndSetIfChanged(ref _analysisImmediateCompute, value);
    }

    private bool _analysisImmediateCvCompute = false;
    /// <summary>分析栏即时计算 CV 诊断；缺失时只计算锐度与抖动拖影所需数据。</summary>
    public bool AnalysisImmediateCvCompute
    {
        get => _analysisImmediateCvCompute;
        set => this.RaiseAndSetIfChanged(ref _analysisImmediateCvCompute, value);
    }

    // ── 清除特征数据库(仅 AI 版)────────────────────────────────────────────
#if PHOTOVIEWER_DINO

    private bool _clearDbConfirming;
    /// <summary>
    /// 二次确认状态:首次点击进入确认态,3 秒内再次点击才真正清库。
    /// 用 IsVisible 切换两段文案,避免引入弹窗依赖。
    /// </summary>
    public bool ClearDbConfirming
    {
        get => _clearDbConfirming;
        private set
        {
            this.RaiseAndSetIfChanged(ref _clearDbConfirming, value);
            this.RaisePropertyChanged(nameof(ClearDbButtonText));
        }
    }

    /// <summary>清除按钮当前文案:首次取 dialog.clearDatabase.title,确认态取 settings.ai.clearConfirmAgain。</summary>
    public string ClearDbButtonText => _clearDbConfirming
        ? Strings.Settings.AiClearConfirmAgain
        : Strings.Dialog.ClearDatabaseTitle;

    private string _clearDbStatus = "";
    /// <summary>清除完成后的状态文本(成功 / 失败 / 操作进行中);空字符串表示无状态。</summary>
    public string ClearDbStatus
    {
        get => _clearDbStatus;
        private set => this.RaiseAndSetIfChanged(ref _clearDbStatus, value);
    }

    private bool _clearDbBusy;
    /// <summary>清除任务正在执行,按钮置灰避免重入。</summary>
    public bool ClearDbBusy
    {
        get => _clearDbBusy;
        private set => this.RaiseAndSetIfChanged(ref _clearDbBusy, value);
    }

    /// <summary>
    /// AI 设置页"清除特征数据库"按钮命令。
    /// 首次点击进入确认态(3 秒内有效);确认态再次点击才真正执行 — 关闭连接、删 features.db / -wal / -shm、
    /// 清空 DINO（AI 版）、抖动判定与分析派生进程缓存,然后重建空库。
    /// 没有系统确认控件的壳使用本命令；有系统确认控件的壳改用
    /// <see cref="ClearFeatureDatabaseConfirmedAsync"/>，不进入对用户不可见的 arm 态。
    /// 不重启应用;相似聚类面板会在下次 OnPanelOpened 时自动统计未提取数。
    /// 用 lazy-init 避免触碰主 ctor — partial 类同义。
    /// </summary>
    public ReactiveCommand<Unit, Unit> ClearDatabaseCommand =>
        _clearDatabaseCommand ??= ReactiveCommand.CreateFromTask(ExecuteClearDatabaseAsync);
    private ReactiveCommand<Unit, Unit>? _clearDatabaseCommand;

    private async Task ExecuteClearDatabaseAsync()
    {
        if (_clearDbBusy) return;

        if (!_clearDbConfirming)
        {
            ClearDbConfirming = true;
            ClearDbStatus = "";
            // 3 秒后若用户没再点,自动复位
            _ = Task.Delay(3000).ContinueWith(_ =>
            {
                if (_clearDbConfirming) ClearDbConfirming = false;
            });
            return;
        }

        await ExecuteClearDatabaseCoreAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 已确认的“清除特征数据库”入口：调用方负责系统确认，直接执行，不经过 3 秒 arm 态。
    /// 执行期间 <see cref="ClearDbBusy"/> 为 true，状态文本沿用 <see cref="ClearDbStatus"/>。
    /// </summary>
    /// <returns>清库任务。</returns>
    public Task ClearFeatureDatabaseConfirmedAsync() => ExecuteClearDatabaseCoreAsync();

    private async Task ExecuteClearDatabaseCoreAsync()
    {
        if (_clearDbBusy) return;

        ClearDbConfirming = false;
        ClearDbBusy = true;
        ClearDbStatus = Strings.Settings.AiClearing;
        try
        {
            // 门面推进代际并发布重置事件；DINO / 抖动 / 分析缓存各自订阅失效。
            await PhotoDatabase.DeleteDatabaseAsync().ConfigureAwait(true);
            ClearDbStatus = Strings.Settings.AiCleared;
        }
        catch (Exception ex)
        {
            ClearDbStatus = Strings.Settings.AiClearFailed(StatusMessages.ReasonFor(ex));
            Log.LogError(ex, "[Settings] clear database failed");
        }
        finally
        {
            ClearDbBusy = false;
        }
    }
#endif
}
