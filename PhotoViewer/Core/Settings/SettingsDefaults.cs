using PhotoViewer.Core.Input;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Settings;

/// <summary>按平台性能预算生成首次运行的默认设置。</summary>
public static class SettingsDefaults
{
    /// <summary>
    /// 生成默认快照。性能模式固定默认 <see cref="PerformanceMode.Balanced"/>，
    /// 缓存内存上限取 <paramref name="budget"/> 的推荐值并按 1 GB（1024 MB）对齐（SETTINGS-06）。
    /// </summary>
    /// <param name="budget">平台性能预算源。</param>
    /// <param name="appleKeyboard">是否默认启用苹果键盘映射。</param>
    /// <param name="automaticCacheLimit">缓存容量是否由平台实测预算自动决定（移动端自动口径）。</param>
    /// <param name="mobileControls">是否使用移动端控制栏默认勾选。</param>
    public static AppSettings CreateDefault(
        IPerformanceBudget budget,
        bool appleKeyboard,
        bool automaticCacheLimit = false,
        bool mobileControls = false)
    {
        ArgumentNullException.ThrowIfNull(budget);
        _ = automaticCacheLimit;

        int cacheMemoryMB;
        try
        {
            cacheMemoryMB = SettingsDocumentCodec.NormalizeCacheMemoryMB(budget.GetRecommendedCacheMemoryMB());
        }
        catch (Exception)
        {
            cacheMemoryMB = 4096;
        }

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
            PerformanceMode = PerformanceMode.Balanced,
            BitmapCacheMaxMemory = cacheMemoryMB,
        };
    }
}
