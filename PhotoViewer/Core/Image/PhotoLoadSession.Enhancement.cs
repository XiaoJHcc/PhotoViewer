using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

public sealed partial class PhotoLoadSession
{
    private DecodedImage? _enhanced;
    // 增强链路独立令牌：换文件、关闭增强、内存压力与释放时取消，只作用于在途增强，不动磁盘解码。
    private CancellationTokenSource _enhanceCts = new();
    private bool _enhanceRequested;
    private int _enhanceToken;
    private int _enhanceVisibleToken;
    // 缓存命中但增强未就绪时的待提交源图（仅 UI 线程读写）：屏上保留前一帧，增强算好后再一次性提交。
    private DecodedImage? _pendingSource;
    private bool _pendingProxy;
    private int _pendingGeneration;
    private long _pendingStorageEpoch;
    private StorageRevision? _pendingRevision;
    private ProxyFitBox _pendingProxyBox;

    // 最近两份"源展示产物实例 → 增强图":A/B 来回切或代理↔Full 同实例回来时直接复用,不重算也不闪"计算中"。
    // 源只持 WeakReference(不延长源像素租约),增强图归会话持有;正在上屏的那份永远留在缓存里。
    private const int EnhancedCacheCapacity = 2;
    private readonly List<EnhancedEntry> _enhancedCache = new();
    // 缓存读写都在 UI 线程,但内存管家探测线程会读 FootprintBytes,故用一把短锁保护列表
    private readonly object _enhancedCacheGate = new();

    private sealed class EnhancedEntry
    {
        public required WeakReference<DecodedImage> Source { get; init; }
        public required DecodedImage Enhanced { get; init; }
    }

    /// <summary>
    /// 缓存命中但增强未就绪：暂存新源图，屏上保持前一帧与旧代际，增强算好后一次原子提交。
    /// 待提交期间 <see cref="UpdateViewport"/> 不另起竞争加载，提交后再按最新视口补发升级。
    /// </summary>
    /// <param name="source">缓存命中的新源图（租约移交待提交槽）。</param>
    /// <param name="proxy">该产物是否为代理档。</param>
    /// <param name="storageEpoch">缓存命中时捕获的像素代际。</param>
    /// <param name="storageRevision">缓存命中时捕获/记录的内容修订。</param>
    private void BeginPendingSwitch(DecodedImage source, bool proxy, long storageEpoch, StorageRevision? storageRevision)
    {
        _pendingProxy = proxy;
        _pendingGeneration = _requestGeneration;
        _pendingProxyBox = _proxyFitBox;
        lock (_revisionGate)
        {
            _pendingSource = source;
            _pendingStorageEpoch = storageEpoch;
            _pendingRevision = storageRevision;
        }
        SetEnhancing(true);
        _ = EnhancePendingSwitchAsync(
            source, proxy, _requestGeneration, _enhanceToken, _enhanceCts.Token, storageEpoch, storageRevision);
    }

    /// <summary>
    /// 后台算待提交新图的增强版本并回 UI 线程一次提交（新图 + 新代际 + 收起计算态）。
    /// 取消由取消方收尾；普通失败落回新图原片且不自动重试（IMAGE-07）。
    /// </summary>
    /// <param name="source">待提交源图（本方法临时持有一份租约，租约仍归待提交槽）。</param>
    /// <param name="proxy">该产物是否为代理档。</param>
    /// <param name="requestGeneration">发起时的请求代际。</param>
    /// <param name="enhanceToken">发起时的增强竞态令牌。</param>
    /// <param name="enhanceCt">增强取消令牌。</param>
    private async Task EnhancePendingSwitchAsync(DecodedImage source, bool proxy, int requestGeneration,
        int enhanceToken, CancellationToken enhanceCt, long storageEpoch, StorageRevision? storageRevision)
    {
        DecodedImage? enhanced = null;
        bool acquired = source.TryAcquire();
        try
        {
            if (acquired)
                enhanced = await Task.Run(() => ImageEnhancer.EnhanceToDisplay(source, enhanceCt), enhanceCt)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 换图/关闭增强已由取消方接管待提交槽：这里直接放弃，不得再碰 _pendingSource。
            return;
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[PhotoLoadSession] 增强失败");
        }
        finally
        {
            if (acquired) source.Release();
        }

        var result = enhanced;
        await UiDispatcher.InvokeAsync(() =>
        {
            bool isPending;
            lock (_revisionGate) isPending = ReferenceEquals(_pendingSource, source);
            if (_disposed || requestGeneration != _requestGeneration || _pendingGeneration != requestGeneration
                || enhanceToken != _enhanceToken || !_enhanceRequested
                || !isPending)
            {
                result?.Dispose();
                return;
            }
            if (_file != null && BitmapLoader.GetStorageEpoch(_file.StorageId.Value) != storageEpoch)
            {
                result?.Dispose();
                ReleasePendingSource();
                SetEnhancing(false);
                RestartStaleEpochLoad(_file);
                return;
            }
            lock (_revisionGate) _pendingSource = null;
            if (result != null)
                Replace(source, proxy, precomputedEnhanced: result,
                    storageEpoch: storageEpoch, shownRevision: storageRevision);
            else
                Replace(source, proxy, skipEnhance: true,
                    storageEpoch: storageEpoch, shownRevision: storageRevision);
            ResumeViewportUpgrade(requestGeneration);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 在后台线程把已解好的图算成展示档增强图：磁盘令牌取消时向上抛（由调用方丢弃该图），
    /// 仅增强令牌取消时返回 <c>(null, Failed: false)</c>（回 UI 按最新开关决定展示原片或重算），
    /// 算法异常失败时返回 <c>(null, Failed: true)</c>（回 UI 提交原片且不自动重试，符合 IMAGE-07）。
    /// </summary>
    /// <param name="image">已解码的展示档产物（只读）。</param>
    /// <param name="enhanceCt">增强取消令牌（关闭增强/内存压力时取消）。</param>
    /// <param name="cancellationToken">本次加载的磁盘/解码取消令牌（换图或释放时取消）。</param>
    private static async Task<(DecodedImage? Enhanced, bool Failed)> EnhanceDetachedAsync(
        DecodedImage image, CancellationToken enhanceCt, CancellationToken cancellationToken)
    {
        if (enhanceCt.IsCancellationRequested) return (null, false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, enhanceCt);
        try
        {
            var enhanced = await Task.Run(() => ImageEnhancer.EnhanceToDisplay(image, linked.Token), linked.Token)
                .ConfigureAwait(false);
            return (enhanced, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, false);
        }
        catch (OperationCanceledException)
        {
            // 本轮加载本身被取消（换图/释放）：交给外层丢弃已解好的图，不在这里落回原片。
            throw;
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[PhotoLoadSession] 增强失败");
            return (null, true);
        }
    }

    /// <summary>
    /// 切换增强预览：开启后对当前展示图后台算增强版本并原地替换，关闭则还原原片；模式跨切图持续生效。
    /// 增强开关只作用于当前解码产物（代理或 Full）。
    /// </summary>
    public void ToggleEnhanced()
    {
        if (_disposed) return;
        _enhanceRequested = !_enhanceRequested;
        if (!_enhanceRequested)
        {
            // 关闭：作废在途增强；待提交的新图立即以原片上屏，不滞留在旧图。
            ResetEnhanceCancellation();
            DecodedImage? pending;
            long pendingStorageEpoch;
            StorageRevision? pendingRevision;
            lock (_revisionGate)
            {
                pending = _pendingSource;
                _pendingSource = null;
                pendingStorageEpoch = _pendingStorageEpoch;
                pendingRevision = _pendingRevision;
            }
            SetEnhancing(false);
            ReleaseEnhanced();
            if (pending != null)
            {
                if (_file != null && BitmapLoader.GetStorageEpoch(_file.StorageId.Value) != pendingStorageEpoch)
                {
                    pending.Release();
                    if (_file != null) RestartStaleEpochLoad(_file);
                }
                else
                {
                    Replace(pending, _pendingProxy, skipEnhance: true,
                        storageEpoch: pendingStorageEpoch, shownRevision: pendingRevision);
                    ResumeViewportUpgrade(_pendingGeneration);
                }
            }
            else Changed?.Invoke();
            return;
        }
        int token = ++_enhanceToken;
        if (_image != null)
        {
            var reused = TryReuseEnhancement(_image);
            if (reused != null)
            {
                var previous = _enhanced;
                _enhanced = reused;
                SetEnhancing(false);
                try { Changed?.Invoke(); }
                finally { if (previous != null && !ReferenceEquals(previous, reused) && !IsEnhancedCached(previous)) previous.Dispose(); }
                return;
            }
            SetEnhancing(true);
            Changed?.Invoke();
            _ = ApplyEnhancementAsync(_image, token);
        }
        else Changed?.Invoke();
    }

    /// <summary>后台算增强图；竞态闸或开关已关闭时丢弃结果。</summary>
    private async Task ApplyEnhancementAsync(DecodedImage source, int token)
    {
        var enhanceCt = _enhanceCts.Token;
        if (!source.TryAcquire())
        {
            await FinishEnhancementAsync(token).ConfigureAwait(false);
            return;
        }
        DecodedImage? enhanced = null;
        try
        {
            enhanced = await Task.Run(() => EnhanceForDisplay(source, enhanceCt), enhanceCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 关闭增强/换图已取消本轮计算：结果丢弃，计算态由发起方或新任务收尾。
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[PhotoLoadSession] 增强失败");
        }
        finally
        {
            source.Release();
        }
        if (enhanced == null)
        {
            await FinishEnhancementAsync(token).ConfigureAwait(false);
            return;
        }
        var result = enhanced;
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || token != _enhanceToken || !_enhanceRequested)
            {
                result.Dispose();
                return;
            }
            var previous = _enhanced;
            _enhanced = RememberEnhancement(source, result);
            SetEnhancing(false);
            try { Changed?.Invoke(); }
            finally
            {
                if (previous != null && !ReferenceEquals(previous, _enhanced) && !IsEnhancedCached(previous))
                    previous.Dispose();
            }
        }).ConfigureAwait(false);
    }

    /// <summary>取回同一源产物实例的增强图;命中即提到最近位(源用引用相等判定,源被回收后视为未命中)。</summary>
    private DecodedImage? TryReuseEnhancement(DecodedImage source)
    {
        lock (_enhancedCacheGate)
        {
            for (int i = 0; i < _enhancedCache.Count; i++)
            {
                var entry = _enhancedCache[i];
                if (!entry.Source.TryGetTarget(out var target) || !ReferenceEquals(target, source)) continue;
                if (i > 0)
                {
                    _enhancedCache.RemoveAt(i);
                    _enhancedCache.Insert(0, entry);
                }
                return entry.Enhanced;
            }
            return null;
        }
    }

    /// <summary>
    /// 记录"源 → 增强图"并保持最近 <see cref="EnhancedCacheCapacity"/> 份(同一源替换旧图)。
    /// 正在上屏的那份不参与淘汰,调用方释放缓存时须先摘掉 <see cref="_enhanced"/>。
    /// </summary>
    private DecodedImage RememberEnhancement(DecodedImage source, DecodedImage enhanced)
    {
        lock (_enhancedCacheGate)
        {
            for (int i = _enhancedCache.Count - 1; i >= 0; i--)
            {
                var entry = _enhancedCache[i];
                if (!entry.Source.TryGetTarget(out var target) || !ReferenceEquals(target, source)) continue;
                _enhancedCache.RemoveAt(i);
                if (!ReferenceEquals(entry.Enhanced, enhanced) && !ReferenceEquals(entry.Enhanced, _enhanced))
                    entry.Enhanced.Dispose();
            }
            _enhancedCache.Insert(0, new EnhancedEntry
            {
                Source = new WeakReference<DecodedImage>(source),
                Enhanced = enhanced,
            });
            for (int i = _enhancedCache.Count - 1; i >= 0 && _enhancedCache.Count > EnhancedCacheCapacity; i--)
            {
                if (ReferenceEquals(_enhancedCache[i].Enhanced, _enhanced)) continue;
                var evicted = _enhancedCache[i];
                _enhancedCache.RemoveAt(i);
                evicted.Enhanced.Dispose();
            }
            return enhanced;
        }
    }

    /// <summary>后台线程只读探测缓存中是否已有该源实例的增强图（不向外暴露缓存借用引用，避免与 UI 释放竞态）。</summary>
    private bool HasCachedEnhancementFor(DecodedImage source)
    {
        lock (_enhancedCacheGate)
        {
            foreach (var entry in _enhancedCache)
                if (entry.Source.TryGetTarget(out var target) && ReferenceEquals(target, source)) return true;
            return false;
        }
    }

    /// <summary>该增强图是否仍由会话缓存持有(持有者不重复释放)。</summary>
    private bool IsEnhancedCached(DecodedImage image)
    {
        lock (_enhancedCacheGate)
        {
            foreach (var entry in _enhancedCache)
                if (ReferenceEquals(entry.Enhanced, image)) return true;
            return false;
        }
    }

    /// <summary>
    /// 释放未被会话增强缓存持有的中间增强结果：缓存重用的那份租约归缓存，重复释放会把租约计数打穿。
    /// </summary>
    /// <param name="image">待释放的中间结果，可为空。</param>
    private void ReleaseEnhancedResult(DecodedImage? image)
    {
        if (image != null && !IsEnhancedCached(image)) image.Dispose();
    }

    /// <summary>增强任务未产出结果（异常/源已失效）时清除"计算中"状态并通知宿主，不静默停留。</summary>
    /// <param name="token">发起时的竞态令牌；已被后续请求取代时由新任务负责收尾。</param>
    private Task FinishEnhancementAsync(int token)
        => UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || token != _enhanceToken || !_enhanceRequested || !IsEnhancing) return;
            SetEnhancing(false);
            Changed?.Invoke();
        });

    /// <summary>更新增强计算态；变 false 立即收起可见态，变 true 后延迟 <see cref="DesignTokens.ImageBusyDelay"/> 才暴露。</summary>
    private void SetEnhancing(bool value)
    {
        if (IsEnhancing == value) return;
        IsEnhancing = value;
        int token = ++_enhanceVisibleToken;
        if (!value)
        {
            IsEnhancingVisible = false;
            return;
        }
        _ = ShowEnhancingAfterDelayAsync(token);
    }

    /// <summary>IMAGE-07：计算持续超过门槛才置可见，代际或状态已变时丢弃。</summary>
    private async Task ShowEnhancingAfterDelayAsync(int token)
    {
        await Task.Delay(DesignTokens.ImageBusyDelay).ConfigureAwait(false);
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || token != _enhanceVisibleToken || !IsEnhancing || IsEnhancingVisible) return;
            IsEnhancingVisible = true;
            Changed?.Invoke();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 增强算法只在 8 位 sRGB 口径上有定义（256 级直方图 + LUT），因此先转 sRGB8 副本、就地均衡，再回到源展示编码：
    /// 8 位展示档（iPad Full / 压力降级 / sRGB 表面）回到源编码与源色彩标签（Display P3 / sRGB / ICC），
    /// 不扩大成 F16（24MP 可省约 96MB 与一次整图转换）；F16 线性表面（Mac 全档、iPad 代理）仍回 F16 线性 scRGB。
    /// 编码与色彩都由源的展示口径决定，不再只按"是否 8 位"猜测色域。
    /// </summary>
    /// <param name="source">当前展示档的解码产物（会话持有，本方法只读）。</param>
    /// <param name="cancellationToken">增强取消令牌。</param>
    /// <returns>增强图（调用方负责释放）。</returns>
    private static DecodedImage EnhanceForDisplay(DecodedImage source, CancellationToken cancellationToken)
        => ImageEnhancer.EnhanceToDisplay(source, cancellationToken);

    /// <summary>
    /// 作废在途增强（取消并替换增强令牌），磁盘解码令牌不受影响。
    /// 无定时器的 <see cref="CancellationTokenSource"/> 不持有非托管句柄，取消后交给 GC 回收，
    /// 避免并发后台线程创建链接令牌时触发 <see cref="ObjectDisposedException"/>。
    /// </summary>
    private void ResetEnhanceCancellation()
    {
        var previous = Interlocked.Exchange(ref _enhanceCts, new CancellationTokenSource());
        previous.Cancel();
    }

    /// <summary>释放待提交源图租约（仅 UI 线程），避免切图、关闭增强与释放会话时泄漏租约。</summary>
    private void ReleasePendingSource()
    {
        DecodedImage? pending;
        lock (_revisionGate)
        {
            pending = _pendingSource;
            _pendingSource = null;
        }
        pending?.Release();
    }

    /// <summary>
    /// 待提交增强上屏后补发视口升级：待提交期间 <see cref="UpdateViewport"/> 不另起竞争加载，
    /// 提交后按最新需求补一次 Full 或等待期间增大的代理目标。
    /// </summary>
    /// <param name="requestGeneration">发起时的请求代际。</param>
    private void ResumeViewportUpgrade(int requestGeneration)
    {
        if (_disposed || requestGeneration != _requestGeneration || _file == null || _storageUnavailable
            || !string.IsNullOrEmpty(Error)) return;
        if (_needsFull && IsProxy && !_fullLoading && !_fullFailed)
        {
            _fullLoading = true;
            _ = LoadAsync(_file, requestGeneration, DecodeSizeHint.Full, _cancellation.Token);
        }
        else if (IsProxy && !_fullLoading && _proxyFitBox.IsValid
            && (_proxyFitBox.Width > _pendingProxyBox.Width || _proxyFitBox.Height > _pendingProxyBox.Height))
        {
            _ = LoadAsync(_file, requestGeneration, DecodeSizeHint.ProxyFit(_proxyFitBox), _cancellation.Token);
        }
    }

    /// <summary>释放增强图与"源 → 增强图"缓存，并作废在途增强任务（关闭增强时缓存一并清空）。</summary>
    private void ReleaseEnhanced()
    {
        ++_enhanceToken;
        var previous = _enhanced;
        _enhanced = null;
        lock (_enhancedCacheGate)
        {
            foreach (var entry in _enhancedCache)
            {
                if (ReferenceEquals(entry.Enhanced, previous)) continue;
                entry.Enhanced.Dispose();
            }
            _enhancedCache.Clear();
        }
        previous?.Dispose();
    }

    /// <summary>清空“源 → 增强图”对比缓存（同身份像素重载时旧增强帧不得复用）；正在上屏的那份保留到替换时释放。</summary>
    private void ClearEnhancedCache()
    {
        lock (_enhancedCacheGate)
        {
            foreach (var entry in _enhancedCache)
            {
                if (ReferenceEquals(entry.Enhanced, _enhanced)) continue;
                entry.Enhanced.Dispose();
            }
            _enhancedCache.Clear();
        }
    }

    /// <summary>对比缓存里是否还有未上屏的增强图。</summary>
    private bool HasCachedEnhancement()
    {
        lock (_enhancedCacheGate)
            return _enhancedCache.Count > 0;
    }
}
