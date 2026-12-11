using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 不可取消写盘区间追踪：评分写回、星级同步单文件写入与特征库事务在物理提交期间登记，
/// 宿主退出或移动端退后台可在此有界等待在途提交完成。
/// 写盘本身不接收生命周期取消令牌；本类只计数与等待，不参与取消。
/// </summary>
public static class DiskWriteTracker
{
    private static readonly object Gate = new();
    private static int _active;
    private static TaskCompletionSource _idle = NewIdleSource();

    /// <summary>契约自检同步点：空闲信号唤醒后、复核活跃计数前触发；生产为 null。</summary>
    internal static Func<Task>? IdleSignalObservedForTest { get; set; }

    /// <summary>当前活跃的不可取消写盘区间数。</summary>
    public static int ActiveCount
    {
        get { lock (Gate) return _active; }
    }

    /// <summary>进入一个不可取消写盘区间；Dispose 时成对退出。</summary>
    public static IDisposable Begin()
    {
        lock (Gate) _active++;
        return new WriteScope();
    }

    /// <summary>
    /// 有界等待全部写盘区间结束。返回 true 表示已清空；false 表示超时（调用方记诊断后放行）。
    /// </summary>
    /// <param name="timeout">最长等待时间。</param>
    /// <param name="cancellationToken">等待本身的取消令牌，不影响写盘任务。</param>
    public static async Task<bool> WaitForIdleAsync(
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Task idle;
            lock (Gate)
            {
                if (_active == 0) return true;
                idle = _idle.Task;
            }

            TimeSpan remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            try
            {
                await idle.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }

            if (IdleSignalObservedForTest is { } observer)
                await observer().ConfigureAwait(false);

            // 空闲信号可能在归零瞬间被新写盘区间重新占住：必须在锁内复核后继续等下一轮。
        }
    }

    private static TaskCompletionSource NewIdleSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class WriteScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            TaskCompletionSource? idle = null;
            lock (Gate)
            {
                if (--_active == 0)
                {
                    idle = _idle;
                    _idle = NewIdleSource();
                }
            }

            idle?.TrySetResult();
        }
    }
}
