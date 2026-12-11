using System;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// 主图加载完成信号源。PhotoLoadSession 表示正式像素就绪；异步上传的壳应提供
/// 目标代际纹理提交显示后的实现。完成提交不等同于物理屏幕扫描完成。
/// </summary>
public interface IDisplayLoadSignal
{
    /// <summary>当前上屏图是否代理档。</summary>
    bool CurrentIsProxy { get; }

    /// <summary>最近一次切图是否同步命中内存缓存（零黑屏直接替换）。</summary>
    bool CurrentWasCacheHit => false;

    string CompletionStage => "pixels-ready";

    /// <summary>当前上屏产物的像素编码（无图时为 null）；压测据此把编码协商结果写进逐张记录。</summary>
    PixelEncoding? CurrentEncoding { get; }

    /// <summary>
    /// 订阅一次上屏完成（回调参数为该次上屏的文件引用），返回退订句柄。
    /// 回调在 UI 线程触发；句柄 Dispose 后退订，可安全重复 Dispose。
    /// </summary>
    /// <param name="handler">上屏完成回调。</param>
    /// <returns>退订句柄。</returns>
    IDisposable Subscribe(Action<IFileRef> handler);

    IDisposable SubscribePixelsReady(Action<IFileRef> handler) => Subscribe(handler);
}

/// <summary>把退订动作包成句柄（订阅方标准写法：<c>using var subscription = signal.Subscribe(...)</c>）。</summary>
internal sealed class DelegateSubscription : IDisposable
{
    private readonly Action _unsubscribe;
    private bool _disposed;

    /// <summary>绑定退订动作。</summary>
    /// <param name="unsubscribe">退订动作，仅在首次 Dispose 时执行。</param>
    public DelegateSubscription(Action unsubscribe) => _unsubscribe = unsubscribe;

    /// <summary>退订（幂等）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _unsubscribe();
    }
}
