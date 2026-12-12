using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.ViewModels.Main;

/// <summary>
/// 目录可用性探活：按 <see cref="StorageProfile"/> 的探活间隔周期检查、单飞、网络卷失败容忍，
/// 且只在应用位于前台时运行；判定不可用后取消访问令牌并交给文件源收口（STATE-05）。
/// 协议源不建固定周期（其可用性由会话事件驱动）。
/// </summary>
internal sealed class FolderAvailabilityMonitor : IDisposable
{
    private static readonly ILogger Log = AppLog.For<FolderAvailabilityMonitor>();

    private readonly IFolderRef _folder;
    private readonly StorageProfile _profile;
    private readonly Action _onUnavailable;
    private readonly CancellationTokenSource _probeLifetime = new();
    private readonly CancellationToken _probeToken;
    private readonly CancellationTokenSource _access = new();

    private int _probeInFlight;
    private int _consecutiveFailures;
    private bool _unavailable;
    private bool _disposed;

    /// <param name="folder">被探活的目录。</param>
    /// <param name="onUnavailable">判定不可用后的收口动作（UI 线程）。</param>
    public FolderAvailabilityMonitor(IFolderRef folder, Action onUnavailable)
    {
        _folder = folder ?? throw new ArgumentNullException(nameof(folder));
        _profile = folder.Profile;
        _onUnavailable = onUnavailable ?? throw new ArgumentNullException(nameof(onUnavailable));
        // 构造期缓存令牌：Dispose 释放令牌源后，在途 CheckAsync 仍能安全读取取消状态而不是触碰已释放的源。
        _probeToken = _probeLifetime.Token;
    }

    /// <summary>目录访问令牌：照片对象与打开会话共享，目录判定不可用或文件源释放即取消。</summary>
    public CancellationToken AccessToken => _access.Token;

    /// <summary>
    /// 目录探活周期：协议源没有固定周期（会话事件驱动）时不建定时器；
    /// 非法或非正间隔同样视为关闭。
    /// </summary>
    internal static TimeSpan? ResolveHealthCheckInterval(StorageProfile profile)
    {
        var interval = profile.HealthCheckInterval;
        return interval > TimeSpan.Zero && interval != Timeout.InfiniteTimeSpan ? interval : null;
    }

    /// <summary>
    /// 连续可用性失败到第几次才判不可用：网络卷容忍一次 Wi-Fi 抖动，
    /// 本地/USB 仍按首次失败立即上报。
    /// </summary>
    internal static int ResolveHealthFailureThreshold(StorageProfile profile)
        => profile.Tier == StorageAccessTier.NetworkFile ? 2 : 1;

    /// <summary>按画像建立周期探活；无固定周期时立即返回，只保留按需单次探活。</summary>
    public void Start()
    {
        if (_disposed) return;
        if (ResolveHealthCheckInterval(_profile) is not { } interval) return;
        _ = MonitorAsync(interval);
    }

    private async Task MonitorAsync(TimeSpan interval)
    {
        var token = _probeToken;
        // 协议源不建固定周期探活：其可用性由会话事件驱动；3s 轮询只会和整图拉取抢通道。
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!BitmapPrefetcher.IsApplicationActive) continue;
                await CheckAsync().ConfigureAwait(false);
                if (_unavailable) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Log.LogWarning(error, "[Folder] 访问检查失败："); }
    }

    /// <summary>单次探活（单飞）：成功一次即复位退避，连续失败达到画像阈值才判不可用。</summary>
    public async Task CheckAsync()
    {
        if (_disposed || _unavailable) return;
        if (Interlocked.Exchange(ref _probeInFlight, 1) != 0) return;
        var token = _probeToken;
        try
        {
            await Task.Run(() => _folder.CheckAccessAsync(token), token).ConfigureAwait(false);
            // 成功一次即复位退避：网络抖动后的下一次探活从零重新计数。
            Interlocked.Exchange(ref _consecutiveFailures, 0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (StorageException.IsAvailabilityFailure(error))
        {
            int failures = Interlocked.Increment(ref _consecutiveFailures);
            if (failures < ResolveHealthFailureThreshold(_profile)) return;

            await MarkUnavailableAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) { Log.LogWarning(error, "[Folder] 访问检查失败："); }
        finally { Volatile.Write(ref _probeInFlight, 0); }
    }

    private async Task MarkUnavailableAsync(CancellationToken token)
    {
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || token.IsCancellationRequested || _unavailable) return;
            _unavailable = true;
            // 先取消共享访问令牌：在途会话与照片读取同时失效，再由文件源收口列表与依赖面板。
            _access.Cancel();
            _onUnavailable();
        }).ConfigureAwait(false);
    }

    /// <summary>立即取消共享访问令牌：目录判定不可用或文件源释放时调用。</summary>
    public void CancelAccess()
    {
        if (_disposed) return;
        _access.Cancel();
    }

    /// <summary>
    /// 停止探活并释放令牌源。共享访问令牌不在此取消：旧快照的文件可能仍持有它，
    /// 只有判定不可用与文件源释放才让它们失效。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _probeLifetime.Cancel();
        _probeLifetime.Dispose();
        _access.Dispose();
    }
}
