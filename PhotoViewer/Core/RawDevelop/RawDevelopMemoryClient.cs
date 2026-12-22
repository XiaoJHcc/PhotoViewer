using PhotoViewer.Core.Memory;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// RAW 调色会话的 <see cref="IMemoryClient"/> 适配（MEM-05）：把会话的解码/Renderer/帧占用回调暴露给
/// <see cref="MemoryGovernor"/>，并在 Warning/Critical 压力下非阻塞投递单飞 Renderer drop 请求。
/// 构造即对称注册，<see cref="Dispose"/> 幂等注销，注销后不再投递 drop。
/// </summary>
public sealed class RawDevelopMemoryClient : IMemoryClient, IDisposable
{
    public const string DefaultName = "RawDevelopRenderer";

    private readonly Func<long> _footprintBytes;
    private readonly Action _dropRequest;
    private readonly string _name;
    private int _dropPending;
    private int _disposed;

    public RawDevelopMemoryClient(Func<long> footprintBytes, Action dropRequest, string name = DefaultName)
    {
        ArgumentNullException.ThrowIfNull(footprintBytes);
        ArgumentNullException.ThrowIfNull(dropRequest);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        _footprintBytes = footprintBytes;
        _dropRequest = dropRequest;
        _name = name;
        MemoryGovernor.Register(this);
    }

    public string Name => _name;

    public long FootprintBytes
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0) return 0;
            return Math.Max(0, _footprintBytes());
        }
    }

    public void Trim(PressureLevel level)
    {
        if (level is not (PressureLevel.Warning or PressureLevel.Critical)) return;
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _dropPending, 1, 0) != 0) return;

        bool queued = ThreadPool.QueueUserWorkItem(static state =>
        {
            var self = (RawDevelopMemoryClient)state!;
            try
            {
                if (Volatile.Read(ref self._disposed) == 0)
                    self._dropRequest();
            }
            catch
            {
                // 内存回调绝不允许异常逃逸到线程池；在途单飞标记由 finally 复位后可重试。
            }
            finally
            {
                Volatile.Write(ref self._dropPending, 0);
            }
        }, this);

        if (!queued)
            Volatile.Write(ref _dropPending, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        MemoryGovernor.Unregister(this);
    }
}
