namespace PhotoViewer.Core.Settings;

/// <summary>
/// 后台解码与预载的性能档位（SETTINGS-06）：
/// 统一控制后台并发、沿 P0 并行深度、前后邻居基准窗口、列表滚动预载与罕见 libheif 回落并发。
/// </summary>
public enum PerformanceMode
{
    /// <summary>节能：低并发与极简预载，关闭列表滚动预载，省电防热优先。</summary>
    PowerSaver,

    /// <summary>平衡（四端默认）：充裕后台并发与自动窗口，兼顾流畅与功耗。</summary>
    Balanced,

    /// <summary>高性能：放开并发、沿 P0 并行深度与更大自动窗口，高速连翻优先。</summary>
    HighPerformance,
}

/// <summary>由 <see cref="PerformanceMode"/>、CPU 核数与平台形态推导出的后台运行参数快照。</summary>
/// <param name="BackgroundParallelism">后台解码调度器并发上限。</param>
/// <param name="AlongsideP0Depth">翻页方向上允许与当前图 P0 并行的邻图深度。</param>
/// <param name="PreloadForwardCount">翻页方向邻居预载基准份数（运行时还会受当前可缓存适屏张数收口）。</param>
/// <param name="PreloadBackwardCount">反方向邻居预载基准份数（运行时还会受当前可缓存适屏张数收口）。</param>
/// <param name="VisibleCenterPreloadCount">胶片栏停止滚动后的中心预载份数；0 表示关闭。</param>
/// <param name="VisibleCenterDelayMs">胶片栏滚动停止防抖延时（毫秒）。</param>
/// <param name="HeifFallbackParallelism">罕见 libheif 软件回落路径的并发上限。</param>
public readonly record struct PerformanceModeProfile(
    int BackgroundParallelism,
    int AlongsideP0Depth,
    int PreloadForwardCount,
    int PreloadBackwardCount,
    int VisibleCenterPreloadCount,
    int VisibleCenterDelayMs,
    int HeifFallbackParallelism);

/// <summary>性能模式到后台调度与预载参数的唯一推导出口（SETTINGS-06）。</summary>
public static class PerformanceModePolicy
{
    /// <summary>
    /// 按性能模式、设备核数与平台形态推导后台运行参数。
    /// 实际调度时还会叠加当前有效缓存容量上限、存储介质画像（STOR-03）与内存压力矩阵（MEM-05）。
    /// </summary>
    /// <param name="mode">用户选择的性能模式；非法枚举值回落为 <see cref="PerformanceMode.Balanced"/>。</param>
    /// <param name="cpuCoreCount">设备可用 CPU 逻辑核心数。</param>
    /// <param name="isMobile">是否为移动端（自动缓存上限平台）。</param>
    /// <returns>对应的后台参数快照。</returns>
    public static PerformanceModeProfile Resolve(PerformanceMode mode, int cpuCoreCount, bool isMobile)
    {
        var cores = Math.Max(1, cpuCoreCount);
        return mode switch
        {
            PerformanceMode.PowerSaver => new PerformanceModeProfile(
                BackgroundParallelism: isMobile ? 1 : Math.Clamp(cores / 4, 1, 2),
                AlongsideP0Depth: 1,
                PreloadForwardCount: isMobile ? 3 : 4,
                PreloadBackwardCount: isMobile ? 1 : 2,
                VisibleCenterPreloadCount: 0,
                VisibleCenterDelayMs: 600,
                HeifFallbackParallelism: 1),

            PerformanceMode.HighPerformance => CreateHighPerformance(cores, isMobile),

            _ => new PerformanceModeProfile(
                BackgroundParallelism: isMobile
                    ? Math.Clamp(cores / 2, 2, 4)
                    : Math.Clamp(cores / 2, 2, 6),
                AlongsideP0Depth: 2,
                PreloadForwardCount: isMobile ? 8 : 12,
                PreloadBackwardCount: isMobile ? 4 : 6,
                VisibleCenterPreloadCount: isMobile ? 4 : 5,
                VisibleCenterDelayMs: isMobile ? 600 : 500,
                HeifFallbackParallelism: isMobile ? 1 : 2),
        };
    }

    private static PerformanceModeProfile CreateHighPerformance(int cores, bool isMobile)
    {
        var background = isMobile
            ? Math.Clamp(cores, 2, 6)
            : Math.Clamp(cores, 4, 12);
        return new PerformanceModeProfile(
            BackgroundParallelism: background,
            AlongsideP0Depth: 3,
            PreloadForwardCount: isMobile ? 14 : 20,
            PreloadBackwardCount: isMobile ? 6 : 10,
            VisibleCenterPreloadCount: isMobile ? 6 : 8,
            VisibleCenterDelayMs: isMobile ? 400 : 300,
            HeifFallbackParallelism: isMobile ? 2 : Math.Min(4, background));
    }
}
