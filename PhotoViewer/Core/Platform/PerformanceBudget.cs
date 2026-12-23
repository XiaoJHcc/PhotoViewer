using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Runtime.InteropServices;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 提供当前平台的性能预算信息。
/// </summary>
public interface IPerformanceBudget
{
    /// <summary>
    /// 获取应用可用的内存上限（MB）。
    /// </summary>
    int GetAppMemoryLimitMB();

    /// <summary>
    /// 获取当前平台可用于解码任务的 CPU 并行能力。
    /// </summary>
    int GetCpuCoreCount();

    /// <summary>
    /// 缓存内存上限的默认推荐值（MB）：物理内存 GB 的 1/4 四舍五入后夹在 1–8 GB，
    /// 返回整 GB 对齐的 MB 值（1024–8192 MB）。
    /// </summary>
    /// <returns>推荐缓存内存上限（MB，1024 的整数倍）。</returns>
    int GetRecommendedCacheMemoryMB()
    {
        var ramGB = GetAppMemoryLimitMB() / 1024.0;
        var targetGB = Math.Clamp((int)Math.Round(ramGB / 4.0, MidpointRounding.AwayFromZero), 1, 8);
        return targetGB * 1024;
    }
}

/// <summary>
/// 跨平台性能预算入口。
/// </summary>
public static class PerformanceBudget
{
    private static IPerformanceBudget? _budget;

    /// <summary>当前注入的预算实现；未注入为 null（装配快照与自检查询口径）。</summary>
    internal static IPerformanceBudget? CurrentOrNull => _budget;

    /// <summary>
    /// 由各平台启动时注入具体实现；未注入前任何读取都抛错，禁止回退到跨平台默认实例。
    /// </summary>
    /// <param name="budget">平台性能预算实现。</param>
    public static void Initialize(IPerformanceBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        // 先过冻结闸再赋值：被拒绝时旧实现继续生效，不留半替换状态。
        if (!PlatformFreezeGate.GuardReplace("PerformanceBudget", _budget, budget)) return;
        _budget = budget;
    }

    /// <summary>当前注入的性能预算；未注入时抛错（暴露接线遗漏）。</summary>
    public static IPerformanceBudget Current
        => _budget ?? throw new InvalidOperationException(
            "PerformanceBudget 未初始化:请在应用启动装配阶段调用 PerformanceBudget.Initialize。");

    /// <summary>
    /// 获取应用可用的内存上限（MB）。
    /// </summary>
    public static int AppMemoryLimitMB => Current.GetAppMemoryLimitMB();

    /// <summary>
    /// 获取当前平台可用于解码任务的 CPU 并行能力。
    /// </summary>
    public static int CpuCoreCount => Current.GetCpuCoreCount();

    /// <summary>缓存内存上限的默认推荐值（MB，1024 的整数倍）。</summary>
    public static int RecommendedCacheMemoryMB => Current.GetRecommendedCacheMemoryMB();
}

/// <summary>
/// 默认性能预算实现（适用于 Windows, macOS 平台）。
/// </summary>
public sealed class DefaultPerformanceBudget : IPerformanceBudget
{
    private static readonly ILogger Log = AppLog.For<DefaultPerformanceBudget>();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    /// <summary>
    /// 获取应用可用的内存上限（MB）。
    /// </summary>
    public int GetAppMemoryLimitMB()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var memoryStatus = new MemoryStatusEx
                {
                    dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>()
                };

                if (GlobalMemoryStatusEx(ref memoryStatus))
                {
                    return (int)(memoryStatus.ullTotalPhys / (1024 * 1024));
                }
            }

            var memoryInfo = GC.GetGCMemoryInfo();
            var totalAvailableMemoryBytes = memoryInfo.TotalAvailableMemoryBytes;
            return (int)(totalAvailableMemoryBytes / (1024 * 1024));
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to get performance budget memory limit");
            return 0;
        }
    }

    /// <summary>
    /// 获取当前平台可用于解码任务的 CPU 并行能力。
    /// </summary>
    public int GetCpuCoreCount()
        => Math.Max(1, Environment.ProcessorCount);
}