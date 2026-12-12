using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 平台端口装配冻结闸：启动装配自检通过后，常规运行不得替换已注入的端口实现。
/// <para>验收与压测的隔离运行（已注入覆盖数据根）可经 <see cref="BeginAcceptanceIsolation"/> 打开显式窗口，
/// 在产品装配完成后临时替换端口；窗口关闭后自动恢复冻结。</para>
/// <para>本类只负责冻结判定与替换计数，不持有任何端口实例：各门面以「先过闸、再写字段」的顺序保证
/// 被拒绝时不留下半替换状态。</para>
/// </summary>
public static class PlatformFreezeGate
{
    private static readonly object Gate = new();
    private static readonly List<IDisposable> AcceptanceWindows = new();
    private static bool _frozen;
    private static int _postFreezeReplacements;

    /// <summary>装配自检是否已通过并冻结。</summary>
    public static bool IsFrozen
    {
        get { lock (Gate) return _frozen; }
    }

    /// <summary>冻结后经验收隔离窗口完成的替换次数（诊断用）。</summary>
    public static int PostFreezeReplacementCount
    {
        get { lock (Gate) return _postFreezeReplacements; }
    }

    /// <summary>当前是否处于验收隔离窗口内。</summary>
    public static bool IsAcceptanceIsolationActive
    {
        get { lock (Gate) return AcceptanceWindows.Count > 0; }
    }

    /// <summary>装配自检通过后冻结端口替换；重复调用幂等。</summary>
    internal static void Freeze()
    {
        lock (Gate) _frozen = true;
    }

    /// <summary>
    /// 一次性替换判定：等值替换视为同一次注入直接放行且不写字段；
    /// 未冻结时放行；冻结后仅验收隔离窗口内放行并累计替换次数，否则抛精确异常且不改变任何端口。
    /// </summary>
    /// <param name="slotName">端口名（诊断与异常消息使用）。</param>
    /// <param name="existing">当前实现；未注入为 null。</param>
    /// <param name="incoming">待写入实现。</param>
    /// <returns>需要写入新实现时返回 true；等值幂等返回 false。</returns>
    public static bool GuardReplace(string slotName, object? existing, object incoming)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotName);
        ArgumentNullException.ThrowIfNull(incoming);
        if (IsSameValue(existing, incoming)) return false;

        lock (Gate)
        {
            if (!_frozen) return true;
            if (AcceptanceWindows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"平台装配槽 {slotName} 已在启动装配自检后冻结，禁止在常规运行中替换（ARCH-02）；"
                    + "验收与压测须在隔离运行中经 AppBootstrap.BeginAcceptanceIsolation 打开显式窗口。");
            }

            _postFreezeReplacements++;
        }

        AppLog.For(typeof(PlatformFreezeGate)).LogWarning(
            "平台装配槽 {Slot} 在验收隔离窗口内被替换为 {Implementation}",
            slotName,
            incoming.GetType().FullName);
        return true;
    }

    /// <summary>
    /// 多槽整体替换判定：先整体核对是否全部等值，再一次性校验冻结状态与写入计数，
    /// 任一槽被拒绝时调用方不得写入任何槽，避免只换了一半的装配口径。
    /// </summary>
    /// <param name="entries">端口名、当前实现与待写入实现。</param>
    /// <returns>需要写入新实现时返回 true；全部等值返回 false。</returns>
    public static bool GuardReplaceAll(params (string SlotName, object? Existing, object Incoming)[] entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.SlotName);
            ArgumentNullException.ThrowIfNull(entry.Incoming);
        }

        var changed = entries.Where(entry => !IsSameValue(entry.Existing, entry.Incoming)).ToArray();
        if (changed.Length == 0) return false;

        lock (Gate)
        {
            if (!_frozen) return true;
            if (AcceptanceWindows.Count == 0)
            {
                throw new InvalidOperationException(
                    "平台装配槽 " + string.Join("、", changed.Select(entry => entry.SlotName))
                    + " 已在启动装配自检后冻结，禁止在常规运行中替换（ARCH-02）。");
            }

            _postFreezeReplacements += changed.Length;
        }

        AppLog.For(typeof(PlatformFreezeGate)).LogWarning(
            "平台装配槽 {Slots} 在验收隔离窗口内被整体替换",
            string.Join(",", changed.Select(entry => entry.SlotName)));
        return true;
    }

    /// <summary>
    /// 打开验收/压测隔离窗口：仅允许已注入覆盖数据根的运行使用，窗口关闭后装配再次生效冻结。
    /// </summary>
    /// <param name="reason">用途（写入诊断日志）。</param>
    /// <returns>关闭窗口的句柄。</returns>
    public static IDisposable BeginAcceptanceIsolation(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (!AppDataRoot.IsInitialized || !AppDataRoot.IsOverridden)
        {
            throw new InvalidOperationException(
                "验收隔离窗口只允许在已注入覆盖数据根的隔离运行中打开（ARCH-06/ARCH-08）。");
        }

        var window = new AcceptanceWindow(reason);
        lock (Gate) AcceptanceWindows.Add(window);
        AppLog.For(typeof(PlatformFreezeGate)).LogInformation("验收隔离窗口已打开：{Reason}", reason);
        return window;
    }

    private sealed class AcceptanceWindow : IDisposable
    {
        private readonly string _reason;
        private bool _disposed;

        public AcceptanceWindow(string reason) => _reason = reason;

        public void Dispose()
        {
            lock (Gate)
            {
                if (_disposed) return;
                _disposed = true;
                AcceptanceWindows.Remove(this);
            }

            AppLog.For(typeof(PlatformFreezeGate)).LogInformation("验收隔离窗口已关闭：{Reason}", _reason);
        }
    }

    /// <summary>等值判定：同一实例或结构相等的记录都视为同一次注入。</summary>
    private static bool IsSameValue(object? existing, object incoming)
        => existing != null && (ReferenceEquals(existing, incoming) || existing.Equals(incoming));
}
