using PhotoViewer.Core.Input;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Settings;

/// <summary>按平台性能预算生成首次运行的默认设置。</summary>
public static class SettingsDefaults
{
    private const int AutomaticPreloadMaximum = 10;
    private const int DefaultPreloadBaselineCount = 30;
    private const int DefaultPreloadForwardCount = 10;
    private const int DefaultPreloadBackwardCount = 5;
    private const int DefaultPreloadCenterCount = 5;
    private const int AutomaticPreloadForwardCount = 5;
    private const int AutomaticPreloadBackwardCount = 3;
    private const int AutomaticPreloadCenterCount = 3;
    private const int MinimumCacheMemoryMB = 512;
    private const int MinimumParallelism = 1;
    private const int MaximumParallelism = 32;

    /// <summary>
    /// 生成默认快照。缓存内存/张数与后台解码线程取 <paramref name="budget"/> 的推荐值；
    /// 预载份数按推荐张数换算（基准 30 张时为下一张 10 / 上一张 5 / 列表滚动 5），
    /// 自动缓存口径默认收敛为下一张 5 / 上一张 3 / 列表滚动 3（SETTINGS-06）。
    /// </summary>
    /// <param name="budget">平台性能预算源。</param>
    /// <param name="appleKeyboard">是否默认启用苹果键盘映射。</param>
    /// <param name="automaticCacheLimit">缓存容量是否由平台实测预算自动决定（iPad / Android 自动口径）。</param>
    /// <param name="mobileControls">是否使用移动端控制栏默认勾选。</param>
    public static AppSettings CreateDefault(
        IPerformanceBudget budget,
        bool appleKeyboard,
        bool automaticCacheLimit = false,
        bool mobileControls = false)
    {
        ArgumentNullException.ThrowIfNull(budget);

        int cacheMemoryMB;
        int cacheCount;
        int nativeParallelism;
        try
        {
            cacheMemoryMB = Math.Max(MinimumCacheMemoryMB, budget.GetRecommendedCacheMemoryMB());
            cacheCount = Math.Max(1, budget.GetRecommendedCacheCount(cacheMemoryMB));
            nativeParallelism = budget.GetRecommendedNativePreloadParallelism(cacheMemoryMB);
        }
        catch (Exception)
        {
            cacheMemoryMB = 2048;
            cacheCount = 30;
            nativeParallelism = Math.Min(Math.Max(1, Environment.ProcessorCount), 8);
        }

        nativeParallelism = Math.Clamp(nativeParallelism, MinimumParallelism, MaximumParallelism);

        var preloadMaximum = automaticCacheLimit
            ? AutomaticPreloadMaximum
            : Math.Max(0, cacheCount / 3);

        int ScalePreload(int desktopBaseline, int automaticBaseline)
            => automaticCacheLimit
                ? Math.Min(automaticBaseline, preloadMaximum)
                : cacheCount >= DefaultPreloadBaselineCount
                    ? Math.Min(desktopBaseline, preloadMaximum)
                    : Math.Clamp(
                        (int)Math.Round(desktopBaseline * (double)cacheCount / DefaultPreloadBaselineCount),
                        0,
                        preloadMaximum);

        return new AppSettings
        {
            LayoutMode = LayoutMode.Auto,
            ShowNavigationButtons = true,
            ShowZoomIndicator = true,
            ScalePresets = SettingsCatalog.DefaultScalePresets,
            ShowRating = true,
            SafeSetRating = true,
            EnableRatingDatabase = false,
            RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase,
            SameNameAsOnePhoto = true,
            FileFormats = SettingsCatalog.DefaultFileFormats,
            ExifFields = SettingsCatalog.DefaultExifFields,
            Hotkeys = mobileControls ? SettingsCatalog.DefaultMobileHotkeys : SettingsCatalog.DefaultHotkeys,
            UseAppleKeyboard = appleKeyboard,
            MapCommandTarget = AppleMappingTarget.Ctrl,
            MapOptionTarget = AppleMappingTarget.Alt,
            MapControlTarget = AppleMappingTarget.Ctrl,
            SimilarityThreshold = 0.85,
            SimilarityMaxResults = 8,
            AnalysisImmediateCompute = false,
            AnalysisImmediateCvCompute = false,
            BitmapCacheMaxCount = cacheCount,
            BitmapCacheMaxMemory = cacheMemoryMB,
            PreloadForwardCount = ScalePreload(DefaultPreloadForwardCount, AutomaticPreloadForwardCount),
            PreloadBackwardCount = ScalePreload(DefaultPreloadBackwardCount, AutomaticPreloadBackwardCount),
            VisibleCenterPreloadCount = ScalePreload(DefaultPreloadCenterCount, AutomaticPreloadCenterCount),
            VisibleCenterDelayMs = 1000,
            NativePreloadParallelism = nativeParallelism,
        };
    }
}
