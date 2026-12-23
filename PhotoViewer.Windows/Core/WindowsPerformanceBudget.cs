using System;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// Windows 预算源：设备能力沿用 <see cref="DefaultPerformanceBudget"/>（物理内存与 CPU 核数），
/// 缓存内存上限默认按物理内存 ÷ 4 折算为整 GB（1–8 GB，与桌面端统一口径一致）。
/// </summary>
internal sealed class WindowsPerformanceBudget : IPerformanceBudget
{
    private readonly DefaultPerformanceBudget _platform = new();

    /// <inheritdoc/>
    public int GetAppMemoryLimitMB() => _platform.GetAppMemoryLimitMB();

    /// <inheritdoc/>
    public int GetCpuCoreCount() => _platform.GetCpuCoreCount();
}
