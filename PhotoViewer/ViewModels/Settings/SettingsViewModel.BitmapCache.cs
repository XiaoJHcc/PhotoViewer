using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Settings;

/// <summary>
/// 设置页提示信息的语义级别，由 View 层决定具体颜色。
/// </summary>
public enum PerfInfoLevel
{
    /// <summary>常规提示。</summary>
    Normal,
    /// <summary>警告（接近或达到建议阈值）。</summary>
    Warning,
    /// <summary>错误/超限。</summary>
    Error,
}

public partial class SettingsViewModel
{
    /// <summary>性能模式候选项（供四端设置 UI 绑定展示）。</summary>
    public sealed record PerformanceModeItem(PerformanceMode Value, string DisplayName);

    /// <summary>性能模式三档列表（顺序固定：节能 / 平衡 / 高性能）。</summary>
    public IReadOnlyList<PerformanceModeItem> PerformanceModes { get; } =
    [
        new(PerformanceMode.PowerSaver, Strings.Settings.FilePerformanceModePowerSaver),
        new(PerformanceMode.Balanced, Strings.Settings.FilePerformanceModeBalanced),
        new(PerformanceMode.HighPerformance, Strings.Settings.FilePerformanceModeHighPerformance),
    ];

    /// <summary>返回性能模式对应的本地化显示名。</summary>
    public static string GetPerformanceModeDisplayName(PerformanceMode mode) => mode switch
    {
        PerformanceMode.PowerSaver => Strings.Settings.FilePerformanceModePowerSaver,
        PerformanceMode.HighPerformance => Strings.Settings.FilePerformanceModeHighPerformance,
        _ => Strings.Settings.FilePerformanceModeBalanced,
    };

    private int _cpuCoreCount = Math.Max(1, Environment.ProcessorCount);

    /// <summary>最近一次读取的设备能力估算与判定阈值（超限只看设备阈值，用户上限只决定可编辑平台的两档张数）。</summary>
    private DeviceCacheEstimate _deviceCacheEstimate = new(0, -1, 0, null, null);

    private long _deviceCacheBudgetBytes;

    private long? _deviceSafeCapacityBytes;

    /// <summary>
    /// 是否显示并允许编辑「缓存内存上限」及底部内存提示。
    /// 缓存容量由实测预算自动管理的平台（iOS / Android）隐藏这些项，用户字段仍保留。
    /// </summary>
    public bool ShowsCacheLimits => !BitmapLoader.AutomaticCacheLimit;

    /// <summary>
    /// 初始化性能与缓存设置，并订阅内存上限与性能模式变更及周期探测事件。
    /// </summary>
    private void InitializeBitMapCache()
    {
        try
        {
            _cpuCoreCount = Math.Max(1, PerformanceBudget.CpuCoreCount);
            BitmapCacheMaxMemory = SettingsDocumentCodec.NormalizeCacheMemoryMB(
                PerformanceBudget.RecommendedCacheMemoryMB);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to initialize performance budget");
            _cpuCoreCount = Math.Max(1, Environment.ProcessorCount);
            BitmapCacheMaxMemory = 4096;
        }

        PerformanceMode = PerformanceMode.Balanced;

        if (_applyRuntimeSettings)
        {
            BitmapLoader.MaxCacheSize = BitmapCacheMaxMemory * 1024L * 1024L;
            HeifLoader.SetCpuDecodeParallelism(ResolvedPerformanceProfile.HeifFallbackParallelism);
        }

        RefreshDeviceCacheCapability();

        // 监听内存上限变化同步到 BitmapLoader；可编辑平台的两档张数与警告都按用户上限立即重算。
        this.WhenAnyValue(v => v.BitmapCacheMaxMemory)
            .Subscribe(v =>
            {
                if (_applyRuntimeSettings) BitmapLoader.MaxCacheSize = v * 1024L * 1024L;
                RefreshDeviceCacheCapability();
            });

        // 性能模式变化时同步罕见 libheif 回落并发；调度器与预取窗口由 PrefetchSettingsSource 订阅响应。
        this.WhenAnyValue(v => v.PerformanceMode)
            .Subscribe(_ =>
            {
                if (_applyRuntimeSettings)
                    HeifLoader.SetCpuDecodeParallelism(ResolvedPerformanceProfile.HeifFallbackParallelism);
            });

        // 设备内存读数与视口代理尺寸随周期探测变化，探测本身 2s 一轮，这里再限流一次避免提示行抖动。
        _runtimeSubscriptions.Add(Observable
            .FromEvent(h => MemoryGovernor.Probed += h, h => MemoryGovernor.Probed -= h)
            .Throttle(TimeSpan.FromMilliseconds(500), UiDispatcher.MainThreadScheduler)
            .ObserveOn(UiDispatcher.MainThreadScheduler)
            .Subscribe(_ => RefreshDeviceCacheCapability()));
    }

    private PerformanceMode _performanceMode = PerformanceMode.Balanced;
    /// <summary>用户选择的性能模式（节能 / 平衡 / 高性能）。</summary>
    public PerformanceMode PerformanceMode
    {
        get => _performanceMode;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : PerformanceMode.Balanced;
            if (_performanceMode == normalized) return;
            this.RaiseAndSetIfChanged(ref _performanceMode, normalized);
            this.RaisePropertyChanged(nameof(ResolvedPerformanceProfile));
            this.RaisePropertyChanged(nameof(ResolvedBackgroundParallelism));
            this.RaisePropertyChanged(nameof(ResolvedAlongsideP0Depth));
            this.RaisePropertyChanged(nameof(ResolvedPreloadForwardCount));
            this.RaisePropertyChanged(nameof(ResolvedPreloadBackwardCount));
            this.RaisePropertyChanged(nameof(ResolvedVisibleCenterPreloadCount));
            this.RaisePropertyChanged(nameof(ResolvedVisibleCenterDelayMs));
        }
    }

    /// <summary>当前性能模式、设备核数与平台形态对应的后台运行参数。</summary>
    public PerformanceModeProfile ResolvedPerformanceProfile
        => PerformanceModePolicy.Resolve(PerformanceMode, _cpuCoreCount, isMobile: !ShowsCacheLimits);

    /// <summary>性能模式推导的后台解码并发上限。</summary>
    public int ResolvedBackgroundParallelism => ResolvedPerformanceProfile.BackgroundParallelism;

    /// <summary>性能模式推导的沿 P0 并行深度。</summary>
    public int ResolvedAlongsideP0Depth => ResolvedPerformanceProfile.AlongsideP0Depth;

    /// <summary>性能模式推导的翻页方向邻居预载基准份数。</summary>
    public int ResolvedPreloadForwardCount => ResolvedPerformanceProfile.PreloadForwardCount;

    /// <summary>性能模式推导的反方向邻居预载基准份数。</summary>
    public int ResolvedPreloadBackwardCount => ResolvedPerformanceProfile.PreloadBackwardCount;

    /// <summary>性能模式推导的列表滚动中心预载份数（0 表示关闭）。</summary>
    public int ResolvedVisibleCenterPreloadCount => ResolvedPerformanceProfile.VisibleCenterPreloadCount;

    /// <summary>性能模式推导的列表滚动防抖延时（毫秒）。</summary>
    public int ResolvedVisibleCenterDelayMs => ResolvedPerformanceProfile.VisibleCenterDelayMs;

    private int _bitmapCacheMaxMemory = 4096;
    /// <summary>缓存内存上限（MB，按 1024 MB = 1 GB 对齐，范围 1024–32768 MB）。</summary>
    public int BitmapCacheMaxMemory
    {
        get => _bitmapCacheMaxMemory;
        set
        {
            var normalized = SettingsDocumentCodec.NormalizeCacheMemoryMB(value);
            if (_bitmapCacheMaxMemory == normalized) return;
            this.RaiseAndSetIfChanged(ref _bitmapCacheMaxMemory, normalized);
            this.RaisePropertyChanged(nameof(BitmapCacheMaxMemoryGB));
        }
    }

    /// <summary>桌面端设置页展示与编辑的缓存内存上限（整 GB，范围 1–32 GB）。</summary>
    public int BitmapCacheMaxMemoryGB
    {
        get => BitmapCacheMaxMemory / SettingsDocumentCodec.CacheMemoryStepMB;
        set => BitmapCacheMaxMemory = Math.Clamp(
            value,
            SettingsDocumentCodec.MinimumCacheMemoryGB,
            SettingsDocumentCodec.MaximumCacheMemoryGB) * SettingsDocumentCodec.CacheMemoryStepMB;
    }

    /// <summary>
    /// 重新读取设备能力（系统内存读数、平台预算、视口适应区框、两档 Normal 压力每像素字节数），
    /// 按当前工作副本的用户上限（自动平台按设备最大安全容量）重算两档张数，刷新两行文本与级别。
    /// 构造、周期探测与用户上限变化后调用；只发属性通知，不触发展示结构变更。
    /// </summary>
    private void RefreshDeviceCacheCapability()
    {
        _deviceCacheBudgetBytes = MemoryGovernor.BudgetBytes;
        _deviceSafeCapacityBytes = DeviceCacheCapability.DeviceSafeCapacity(
            _deviceCacheBudgetBytes, MemoryGovernor.CautionEnterPercent);

        var capacityBytes = ShowsCacheLimits
            ? BitmapCacheMaxMemory * 1024L * 1024L
            : _deviceSafeCapacityBytes;

        var fitBox = BitmapLoader.ProxyFitTarget;
        _deviceCacheEstimate = DeviceCacheCapability.Compute(
            MemoryGovernor.GetSystemMemoryInfo(),
            capacityBytes,
            fitBox,
            BitmapLoader.ProxyBytesPerPixel,
            BitmapLoader.NormalFullBytesPerPixel);

        RefreshCacheLimitWarning();
        this.RaisePropertyChanged(nameof(BitmapCacheCountInfo));
        this.RaisePropertyChanged(nameof(BitmapCacheCountInfoLevel));
    }

    private string _performanceBudgetInfo = string.Empty;
    /// <summary>第一行：系统总内存 / 当前可用内存；用户缓存上限超限时在同一行追加简短警告。</summary>
    public string PerformanceBudgetInfo
    {
        get => _performanceBudgetInfo;
        private set => this.RaiseAndSetIfChanged(ref _performanceBudgetInfo, value);
    }

    private CacheLimitWarning _cacheLimitWarning = CacheLimitWarning.Normal;
    /// <summary>第一行的语义级别：只有用户缓存上限超限时才抬级，读数为未知时不误判。</summary>
    public PerfInfoLevel PerformanceBudgetInfoLevel => ToPerfInfoLevel(_cacheLimitWarning.Level);

    /// <summary>
    /// 重算用户缓存上限的超限警告；阈值一律取设备最大安全缓存容量，与按用户上限算出的张数无关。
    /// 自动管理缓存的平台不显示内存上限，也就没有超限警告。
    /// </summary>
    private void RefreshCacheLimitWarning()
    {
        _cacheLimitWarning = ShowsCacheLimits
            ? DeviceCacheCapability.EvaluateLimit(
                BitmapCacheMaxMemory * 1024L * 1024L,
                _deviceCacheEstimate.TotalBytes,
                _deviceCacheEstimate.AvailableBytes,
                _deviceCacheBudgetBytes,
                _deviceSafeCapacityBytes ?? 0)
            : CacheLimitWarning.Normal;

        var systemMemory = DeviceCacheCapability.DescribeSystemMemory(_deviceCacheEstimate);
        PerformanceBudgetInfo = _cacheLimitWarning.Reason is { } reason ? systemMemory + reason : systemMemory;
        this.RaisePropertyChanged(nameof(PerformanceBudgetInfoLevel));
    }

    private static PerfInfoLevel ToPerfInfoLevel(CacheCapabilityLevel level) => level switch
    {
        CacheCapabilityLevel.Error => PerfInfoLevel.Error,
        CacheCapabilityLevel.Warning => PerfInfoLevel.Warning,
        _ => PerfInfoLevel.Normal,
    };

    /// <summary>第二行：可编辑平台按用户上限、自动平台按设备最大安全容量算出的两档可缓存张数。</summary>
    public string BitmapCacheCountInfo => DeviceCacheCapability.DescribeCapacity(_deviceCacheEstimate);

    /// <summary>第二行不再按张数定级，级别恒为常规（保留接口供四端接线）。</summary>
    public PerfInfoLevel BitmapCacheCountInfoLevel => PerfInfoLevel.Normal;
}
