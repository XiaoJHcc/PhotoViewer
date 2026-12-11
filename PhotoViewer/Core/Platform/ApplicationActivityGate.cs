using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Threading;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 进程唯一的应用活跃闸：宿主前后台切换只更新这一处。
/// 失活时取消当前代际令牌；回前台重建新代际，旧令牌保持已取消。
/// 桌面端窗口失焦不改变活跃状态，只有移动端真正的前后台转换才上报。
/// </summary>
public static class ApplicationActivityGate
{
    private static readonly ILogger Log = AppLog.For(typeof(ApplicationActivityGate));

    private static readonly object Gate = new();
    private static bool _isActive = true;
    private static long _generation;
    private static CancellationTokenSource _lifetime = new();
    private static Action<bool>? _changed;

    /// <summary>当前是否处于活跃（前台）状态；未上报生命周期的宿主默认活跃。</summary>
    public static bool IsActive
    {
        get { lock (Gate) return _isActive; }
    }

    /// <summary>单调递增的活跃代际；每次回前台推进一次。</summary>
    public static long Generation
    {
        get { lock (Gate) return _generation; }
    }

    /// <summary>当前代际的取消令牌；失活时取消，回前台换成新代际。</summary>
    public static CancellationToken Token
    {
        get { lock (Gate) return _lifetime.Token; }
    }

    /// <summary>
    /// 活跃状态变化事件。订阅方自行负责注销；预取器等进程级静态订阅不持有工作区对象。
    /// 事件在锁外逐个触发，单个订阅方异常不影响其他订阅方。
    /// </summary>
    public static event Action<bool>? Changed
    {
        add { lock (Gate) _changed += value; }
        remove { lock (Gate) _changed -= value; }
    }

    /// <summary>
    /// 上报应用前后台切换。状态未变化时返回 false 且不产生副作用。
    /// 回前台推进代际并重建令牌；失活取消当前代际。
    /// </summary>
    /// <param name="active">true 回前台，false 进后台。</param>
    /// <returns>状态真的发生变化返回 true。</returns>
    public static bool SetActive(bool active)
    {
        CancellationTokenSource? cancel = null;
        Action<bool>? changed;
        lock (Gate)
        {
            if (_isActive == active) return false;
            _isActive = active;
            if (active)
            {
                _generation++;
                _lifetime = new CancellationTokenSource();
            }
            else
            {
                cancel = _lifetime;
            }
            changed = _changed;
        }

        // 锁外取消与通知：取消回调与订阅方都不在闸门锁内执行。
        if (cancel != null)
        {
            try
            {
                cancel.Cancel();
            }
            catch (AggregateException ex)
            {
                Log.LogWarning(ex, "[ApplicationActivityGate] cancel callback failed");
            }
        }

        if (changed == null) return true;
        foreach (Action<bool> handler in changed.GetInvocationList())
        {
            try
            {
                handler(active);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[ApplicationActivityGate] changed handler failed");
            }
        }

        return true;
    }
}
