using System;
using Android.App;
using Android.Content;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Android.Core;

/// <summary>
/// Android 平台性能预算实现。
/// </summary>
public sealed class AndroidPerformanceBudget : IPerformanceBudget
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidPerformanceBudget));

    /// <summary>
    /// 获取应用可用的内存上限（MB）。
    /// </summary>
    /// <remarks>
    /// 取 <see cref="AndroidMemoryBudgetProvider"/> 的前台可见上限，与缓存推导、设置提示同一口径；
    /// 设备总内存（旧口径）会高估到被 lmkd 回收的程度，只在预算源读不到 <c>MemTotal</c> 时兜底。
    /// </remarks>
    public int GetAppMemoryLimitMB()
    {
        long budget = MemoryGovernor.BudgetBytes;
        if (budget <= 0) budget = new AndroidMemoryBudgetProvider().GetBudgetBytes();
        if (budget > 0) return (int)Math.Max(0, budget / (1024 * 1024));
        return GetTotalMemoryMB();
    }

    /// <summary>
    /// 获取当前平台可用于解码任务的 CPU 并行能力。
    /// </summary>
    public int GetCpuCoreCount()
        => Math.Max(1, Environment.ProcessorCount);

    /// <summary>设备物理内存（MB），仅作预算源不可用时的兜底。</summary>
    private static int GetTotalMemoryMB()
    {
        try
        {
            if (Application.Context.GetSystemService(Context.ActivityService) is ActivityManager activityManager)
            {
                var memoryInfo = new ActivityManager.MemoryInfo();
                activityManager.GetMemoryInfo(memoryInfo);
                return (int)Math.Max(0, memoryInfo.TotalMem / (1024 * 1024));
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[Native] Failed to get Android performance budget memory limit (hr={HResult})", ex.HResult);
        }

        return 0;
    }
}
