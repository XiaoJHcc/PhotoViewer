using System.Reflection;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// 核对 <c>Design/backend/</c> 中决定跨端可观察行为的契约参数与代码常量一致：
/// 内存压力阈值/迟滞/观察期/探测间隔、准入比例、有效缓存下限与自动张数、
/// 四档存储画像、DINO 输入短边与分析缓存容量、GPU 最近纹理窗口。
/// 断言读取真实公开属性或真实常量（私有 const 经只读反射），不在检查器内另立一份口径。
/// </summary>
internal static class BackendSpecParameterChecks
{
    private const long Mib = 1024 * 1024;
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(Checks c)
    {
        c.Section("Design/backend 契约参数");

        CheckMemoryStateMachine(c);
        CheckAdmissionCaps(c);
        CheckCacheCapacity(c);
        CheckStorageProfiles(c);
        CheckAnalysisParameters(c);
        CheckTextureWindow(c);
    }

    // ---- MEM-01 ----

    private static void CheckMemoryStateMachine(Checks c)
    {
        c.Equal("MEM-01 Caution 进入阈值 20%", 20.0, MemoryGovernor.CautionEnterPercent);
        c.Equal("MEM-01 Warning 进入阈值 12%", 12.0, MemoryGovernor.WarningEnterPercent);
        c.Equal("MEM-01 Critical 进入阈值 6%", 6.0, MemoryGovernor.CriticalEnterPercent);
        c.Equal("MEM-01 退出迟滞余量 +5%", 5.0, PrivateConst<double>(typeof(MemoryGovernor), "HysteresisPercent"));
        c.Equal("MEM-01 恢复观察期 5s", TimeSpan.FromSeconds(5), MemoryGovernor.RecoveryHold);
        c.Equal("MEM-01 周期探测间隔 2s", TimeSpan.FromSeconds(2), MemoryGovernor.ProbeInterval);
    }

    // ---- MEM-03 ----

    private static void CheckAdmissionCaps(Checks c)
    {
        var method = typeof(MemoryGovernor).GetMethod("AdmissionCapRatio", PrivateStatic)
            ?? throw new InvalidOperationException("MemoryGovernor.AdmissionCapRatio 不存在，MEM-03 准入比例无法核对。");

        foreach (var (level, expected) in new[]
                 {
                     (PressureLevel.Normal, 0.50),
                     (PressureLevel.Caution, 0.35),
                     (PressureLevel.Warning, 0.20),
                     (PressureLevel.Critical, 0.10),
                 })
        {
            var actual = (double)method.Invoke(null, [level])!;
            c.Equal($"MEM-03 {level} 在途准入上限为预算 {expected:P0}", expected, actual);
        }
    }

    // ---- MEM-04 ----

    private static void CheckCacheCapacity(Checks c)
    {
        long previousMaxCache = BitmapLoader.MaxCacheSize;
        bool previousAutomatic = BitmapLoader.AutomaticCacheLimit;
        try
        {
            BitmapLoader.MaxCacheSize = 1;
            c.Equal("MEM-04 最低有效缓存容量 256MB", 256 * Mib, BitmapLoader.MaxCacheSize);

            BitmapLoader.AutomaticCacheLimit = true;
            c.Equal("MEM-04 移动端自动口径主分区张数上限 400", 400, BitmapLoader.EffectiveCacheCount);
        }
        finally
        {
            BitmapLoader.MaxCacheSize = previousMaxCache;
            BitmapLoader.AutomaticCacheLimit = previousAutomatic;
        }
    }

    // ---- STOR-03 ----

    private static void CheckStorageProfiles(Checks c)
    {
        var rows = new[]
        {
            new ProfileRow(
                "LocalFast", StorageProfile.LocalFast,
                MetadataParallelism: 8, DecodeParallelism: null, AlongsideP0Depth: null, MaxPrefetchRadius: null,
                PreferBufferedHeaderRead: false, AllowFullScanMetadata: true,
                HealthCheckInterval: TimeSpan.FromSeconds(3), RevisionTimeTolerance: TimeSpan.Zero),
            new ProfileRow(
                "RemovableUsb", StorageProfile.RemovableUsb,
                MetadataParallelism: 2, DecodeParallelism: 1, AlongsideP0Depth: 1, MaxPrefetchRadius: 3,
                PreferBufferedHeaderRead: true, AllowFullScanMetadata: true,
                HealthCheckInterval: TimeSpan.FromSeconds(5), RevisionTimeTolerance: TimeSpan.FromSeconds(2)),
            new ProfileRow(
                "NetworkFile", StorageProfile.NetworkFile,
                MetadataParallelism: 3, DecodeParallelism: 1, AlongsideP0Depth: 1, MaxPrefetchRadius: 3,
                PreferBufferedHeaderRead: true, AllowFullScanMetadata: true,
                HealthCheckInterval: TimeSpan.FromSeconds(12), RevisionTimeTolerance: TimeSpan.FromSeconds(2)),
            new ProfileRow(
                "RemoteProtocol", StorageProfile.RemoteProtocol,
                MetadataParallelism: 1, DecodeParallelism: 1, AlongsideP0Depth: 0, MaxPrefetchRadius: 0,
                PreferBufferedHeaderRead: false, AllowFullScanMetadata: false,
                HealthCheckInterval: TimeSpan.Zero, RevisionTimeTolerance: TimeSpan.Zero),
        };

        foreach (var row in rows)
        {
            var profile = row.Profile;
            c.Equal($"STOR-03 {row.Name} 元数据并发 {row.MetadataParallelism}", row.MetadataParallelism, profile.MetadataParallelism);
            c.Equal($"STOR-03 {row.Name} 解码并发 {(row.DecodeParallelism?.ToString() ?? "不限")}", row.DecodeParallelism, profile.DecodeParallelism);
            c.Equal($"STOR-03 {row.Name} 沿 P0 并行深度 {(row.AlongsideP0Depth?.ToString() ?? "不限")}", row.AlongsideP0Depth, profile.AlongsideP0Depth);
            c.Equal($"STOR-03 {row.Name} 预取半径上限 {(row.MaxPrefetchRadius?.ToString() ?? "沿用设置")}", row.MaxPrefetchRadius, profile.MaxPrefetchRadius);
            c.Equal($"STOR-03 {row.Name} 头部预读 {row.PreferBufferedHeaderRead}", row.PreferBufferedHeaderRead, profile.PreferBufferedHeaderRead);
            c.Equal($"STOR-03 {row.Name} 允许整扫 {row.AllowFullScanMetadata}", row.AllowFullScanMetadata, profile.AllowFullScanMetadata);
            c.Equal($"STOR-03 {row.Name} 探活间隔 {row.HealthCheckInterval.TotalSeconds:0}s", row.HealthCheckInterval, profile.HealthCheckInterval);
            c.Equal($"STOR-03 {row.Name} 修订容差 {row.RevisionTimeTolerance.TotalSeconds:0}s", row.RevisionTimeTolerance, profile.RevisionTimeTolerance);
        }
    }

    private sealed record ProfileRow(
        string Name,
        StorageProfile Profile,
        int MetadataParallelism,
        int? DecodeParallelism,
        int? AlongsideP0Depth,
        int? MaxPrefetchRadius,
        bool PreferBufferedHeaderRead,
        bool AllowFullScanMetadata,
        TimeSpan HealthCheckInterval,
        TimeSpan RevisionTimeTolerance);

    // ---- AI-04 / AI-05 ----

    private static void CheckAnalysisParameters(Checks c)
    {
#if PHOTOVIEWER_DINO
        c.Equal("AI-04 单图 DINO 输入短边 560", 560, PrivateConst<int>(typeof(DinoFeatureCache), "FeaturingShortSide"));
        c.Equal("AI-04 批量 DINO 输入短边 560", 560, PrivateConst<int>(typeof(FolderFeatureIndexer), "FeaturingShortSide"));
#endif
        c.Equal("AI-05 分析指纹 LRU 容量 32", 32, PrivateConst<int>(typeof(AnalysisResultCache), "Capacity"));
    }

    // ---- CACHE-08 ----

    private static void CheckTextureWindow(Checks c)
    {
        c.Equal("CACHE-08 GPU 最近纹理覆盖半径 ±3", 3, TextureCacheGeometry.WindowRadius);
        c.Equal("CACHE-08 GPU 最近纹理共 7 份", 7, TextureCacheGeometry.RecentCapacity);
    }

    /// <summary>读取真实私有 const（只读，不做可变字段反射）；字段改名或不再是字面量时直接暴露。</summary>
    private static T PrivateConst<T>(Type type, string name) where T : struct
    {
        var field = type.GetField(name, PrivateStatic)
            ?? throw new InvalidOperationException($"{type.FullName}.{name} 不存在，契约参数无法核对。");
        if (!field.IsLiteral || field.IsInitOnly)
            throw new InvalidOperationException($"{type.FullName}.{name} 不是编译期常量，不能作为契约真源。");
        return (T)field.GetRawConstantValue()!;
    }
}
