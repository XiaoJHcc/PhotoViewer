using System;
using System.Collections.Generic;
using System.Threading;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class FastHeifDecoder
{
    /// <summary>等名额时的轮询粒度:通道由票面决定,票面可能被别的请求提升,所以不能只靠信号唤醒。</summary>
    private const int AdmissionPollMs = 15;

    private static readonly object s_admissionGate = new();
    private static readonly object s_poolGate = new();
    private static readonly Stack<IntPtr> s_idleContexts = new();

    // 名额账:图像与上下文按通道各记一份(P0 通道不参与常规上限)
    private static int s_currentImages;
    private static int s_backgroundImages;
    private static int s_currentContexts;
    private static int s_backgroundContexts;
    private static int s_waitingCurrent;
    private static int s_waitingAlongside;

    private static int s_lastFrameBytes;

    private static readonly IdleContextMemoryClient s_memoryClient = new();

    // ------------------------------------------------------------------
    // 排队通道:当前图 / 沿 P0 并行 / 普通后台
    // ------------------------------------------------------------------

    /// <summary>解码排队通道(数值越小越优先)。</summary>
    private enum DecodeLane
    {
        /// <summary>P0 当前照片:不等后台,可以用超出常规上限的上下文。</summary>
        Current = 0,
        /// <summary>翻页方向上即将上屏的预取:排普通后台之前,可在 P0 在解时继续跑(流水线要跑在前面)。</summary>
        Alongside = 1,
        /// <summary>其余后台解码。</summary>
        Background = 2,
    }

    /// <summary>
    /// 从当前异步上下文的解码票面定通道:没有票面(缩略图等)按普通后台。
    /// 票面可能被合并进同一条在途解码的 P0 请求提升,所以判票要现读,不能缓存在外层。
    /// </summary>
    private static DecodeLane LaneOf()
    {
        var ticket = DecodeContext.Current;
        if (ticket is null) return DecodeLane.Background;
        if (ticket.Priority == DecodePriority.P0_Current) return DecodeLane.Current;
        return ticket.Alongside ? DecodeLane.Alongside : DecodeLane.Background;
    }

    /// <summary>
    /// 一张图的瓦片并行度:瓦片各自单线程,并行度就是它同时抢几个核。
    /// P0 与沿 P0 并行全开;普通后台在 P0 在解时收窄(默认 2 路),把核让给当前图。
    /// </summary>
    /// <param name="tileCount">该图的瓦片数。</param>
    /// <param name="lane">入场所用通道。</param>
    /// <returns>并行度。</returns>
    private static int TileParallelism(int tileCount, DecodeLane lane)
    {
        var limit = Math.Min(tileCount, Environment.ProcessorCount);
        if (lane != DecodeLane.Background || s_settings.BackgroundTilesDuringCurrent <= 0) return limit;
        return Volatile.Read(ref s_currentImages) > 0
            ? Math.Min(limit, s_settings.BackgroundTilesDuringCurrent)
            : limit;
    }

    /// <summary>
    /// 解码入场:先取"同时在解的图像数"名额,再一次预留全部瓦片的解码上下文(全有或全无)。
    /// </summary>
    /// <remarks>
    /// P0 通道不等后台:图像名额直接放行,上下文用 <see cref="FastHeifOptions.MaxCurrentContextsExtra"/>(常规上限之外另算),
    /// 所以连翻时的整幅解码不会排在预取后面,也不会等后台释放上下文。
    /// 沿 P0 并行通道排在普通后台之前,且不受"P0 在解就让位"约束(它的意义就是在 P0 跑着的同时跑)。
    /// 普通后台在 P0 在解时让位(<see cref="FastHeifOptions.HoldBackgroundDuringCurrent"/>):只挡排队,不打断已开跑的图。
    /// 名额先图像后上下文,且上下文全有或全无,故不存在持有上下文等图像的反向等待,无死锁;
    /// 取消在任一步都归还已拿到的名额。
    /// </remarks>
    /// <param name="contextCount">本图要预留的上下文数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="gateMs">等图像名额耗时(ms)。</param>
    /// <param name="contextsMs">等上下文预留耗时(ms)。</param>
    /// <returns>释放即归还名额。</returns>
    private static Admission Admit(int contextCount, CancellationToken cancellationToken, out double gateMs, out double contextsMs)
    {
        var admission = new Admission { Lane = LaneOf() };
        var registered = admission.Lane;
        RegisterWaiter(registered);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            lock (s_admissionGate)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var lane = LaneOf();
                    if (lane != DecodeLane.Current && ImageSlotBusyLocked(lane))
                    {
                        Monitor.Wait(s_admissionGate, AdmissionPollMs);
                        continue;
                    }

                    if (lane == DecodeLane.Current) s_currentImages++;
                    else s_backgroundImages++;
                    admission.ImageAdmitted = true;
                    admission.ImageOnCurrentChannel = lane == DecodeLane.Current;
                    admission.Lane = lane;
                    break;
                }
            }

            gateMs = Ms(start, System.Diagnostics.Stopwatch.GetTimestamp());
            var contextsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (s_admissionGate)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var lane = LaneOf();
                    if (lane == DecodeLane.Current)
                    {
                        if (s_currentContexts + contextCount > s_settings.MaxCurrentContexts)
                        {
                            Monitor.Wait(s_admissionGate, AdmissionPollMs);
                            continue;
                        }

                        s_currentContexts += contextCount;
                        admission.ContextsOnCurrentChannel = true;
                    }
                    else
                    {
                        if (s_backgroundContexts + contextCount > s_settings.MaxConcurrentContexts
                            || s_waitingCurrent > 0
                            || (lane == DecodeLane.Background
                                && (s_waitingAlongside > 0 || (s_settings.HoldBackgroundDuringCurrent && s_currentImages > 0))))
                        {
                            Monitor.Wait(s_admissionGate, AdmissionPollMs);
                            continue;
                        }

                        s_backgroundContexts += contextCount;
                        admission.ContextsOnCurrentChannel = false;
                    }

                    admission.Contexts = contextCount;
                    admission.Lane = lane;
                    break;
                }
            }

            contextsMs = Ms(contextsStart, System.Diagnostics.Stopwatch.GetTimestamp());
            return admission;
        }
        catch
        {
            admission.Dispose();
            throw;
        }
        finally
        {
            UnregisterWaiter(registered);
        }
    }

    /// <summary>图像名额是否已满(按通道);调用方须持有 <see cref="s_admissionGate"/>。</summary>
    private static bool ImageSlotBusyLocked(DecodeLane lane)
        => s_backgroundImages >= s_settings.MaxConcurrentImages
            || s_waitingCurrent > 0
            || (lane == DecodeLane.Background
                && (s_waitingAlongside > 0 || (s_settings.HoldBackgroundDuringCurrent && s_currentImages > 0)));

    /// <summary>登记"有该通道的请求在等",让更低优先级的请求先让开。</summary>
    private static void RegisterWaiter(DecodeLane lane)
    {
        switch (lane)
        {
            case DecodeLane.Current:
                Interlocked.Increment(ref s_waitingCurrent);
                break;
            case DecodeLane.Alongside:
                Interlocked.Increment(ref s_waitingAlongside);
                break;
        }
    }

    /// <summary>注销等待登记。</summary>
    private static void UnregisterWaiter(DecodeLane lane)
    {
        switch (lane)
        {
            case DecodeLane.Current:
                Interlocked.Decrement(ref s_waitingCurrent);
                break;
            case DecodeLane.Alongside:
                Interlocked.Decrement(ref s_waitingAlongside);
                break;
        }
    }

    /// <summary>一次解码入场拿到的名额;释放时归还(先归还上下文,再释放本对象)。</summary>
    private sealed class Admission : IDisposable
    {
        private int _disposed;

        /// <summary>入场所用通道(决定瓦片并行度)。</summary>
        public DecodeLane Lane;

        /// <summary>图像名额是否已拿到。</summary>
        public bool ImageAdmitted;

        /// <summary>图像名额记在 P0 通道。</summary>
        public bool ImageOnCurrentChannel;

        /// <summary>上下文名额是否记在 P0 通道。</summary>
        public bool ContextsOnCurrentChannel;

        /// <summary>预留的上下文个数;0 = 尚未预留。</summary>
        public int Contexts;

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (s_admissionGate)
            {
                if (ImageAdmitted)
                {
                    if (ImageOnCurrentChannel) s_currentImages--;
                    else s_backgroundImages--;
                }

                if (Contexts > 0)
                {
                    if (ContextsOnCurrentChannel) s_currentContexts -= Contexts;
                    else s_backgroundContexts -= Contexts;
                }

                Monitor.PulseAll(s_admissionGate);
            }
        }
    }

    /// <summary>取一个上下文:优先复用池中空闲实例,池空时新建。</summary>
    private static bool TryRentContext(out IntPtr context)
    {
        lock (s_poolGate)
        {
            if (s_idleContexts.Count > 0)
            {
                context = s_idleContexts.Pop();
                return true;
            }
        }

        context = pv_hevc_open(1);
        return context != IntPtr.Zero;
    }

    /// <summary>归还一批瓦片持有的上下文(整幅解码结束后一次归还)。</summary>
    private static void ReturnContexts(Slot[] frames)
    {
        for (var index = 0; index < frames.Length; index++)
        {
            var context = frames[index].Context;
            if (context == IntPtr.Zero) continue;
            frames[index].Context = IntPtr.Zero;
            ReturnContext(context);
        }
    }

    /// <summary>归还一个上下文:池未满则入池复用,否则关闭。</summary>
    private static void ReturnContext(IntPtr context)
    {
        if (context == IntPtr.Zero) return;
        lock (s_poolGate)
        {
            if (s_idleContexts.Count < s_settings.MaxIdleContexts)
            {
                s_idleContexts.Push(context);
                return;
            }
        }

        pv_hevc_close(context);
    }

    /// <summary>关闭全部空闲上下文(压力修剪;不阻塞)。</summary>
    private static void TrimIdleContexts()
    {
        IntPtr[] idle;
        lock (s_poolGate)
        {
            if (s_idleContexts.Count == 0) return;
            idle = s_idleContexts.ToArray();
            s_idleContexts.Clear();
        }

        foreach (var context in idle) pv_hevc_close(context);
    }

    private static int IdleContextCount
    {
        get
        {
            lock (s_poolGate) return s_idleContexts.Count;
        }
    }

    /// <summary>
    /// 空闲解码上下文的内存记账:空闲上下文按其内部帧缓冲(最近一帧的平面字节数)估算占用,
    /// 压力 Caution 起全部关闭。
    /// </summary>
    private sealed class IdleContextMemoryClient : IMemoryClient
    {
        public string Name => "HevcContexts";

        public long FootprintBytes => (long)IdleContextCount * Volatile.Read(ref s_lastFrameBytes);

        public void Trim(PressureLevel level)
        {
            if (level < PressureLevel.Caution) return;
            TrimIdleContexts();
        }
    }
}
