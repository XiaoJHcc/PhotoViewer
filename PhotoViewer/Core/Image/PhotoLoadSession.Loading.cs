using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

public sealed partial class PhotoLoadSession
{
    /// <summary>
    /// STATE-01 低分辨率顶替：解码平台给出的同源低分辨率预览，仅在真解码空窗期上屏。
    /// 预览不进入 <see cref="BitmapLoader"/> 缓存、不触发上屏信号；真图已上屏、已出错或已换文件时直接归还租约。
    /// </summary>
    /// <param name="decoder">提供顶替预览的展示解码器。</param>
    /// <param name="file">文件引用（所有权在会话之外）。</param>
    /// <param name="generation">发起时的代际。</param>
    /// <param name="cancellationToken">本代际的取消令牌。</param>
    private async Task LoadQuickPreviewAsync(IQuickPreviewDecoder decoder, IFileRef file, int generation, CancellationToken cancellationToken)
    {
        long storageEpoch = BitmapLoader.GetStorageEpoch(file.StorageId.Value);
        StorageRevision? shownRevision = ResolveEnumeratedRevision(file);
        DecodedImage? image = null;
        DecodedImage? precomputedEnhanced = null;
        bool enhanceFailed = false;
        try
        {
            image = await decoder.DecodeQuickPreviewAsync(file, cancellationToken).ConfigureAwait(false);
            if (image == null) return;
            if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _enhanceRequested)
                && !HasCachedEnhancementFor(image))
            {
                // 顶替预览同样一次原子交付增强图：低分辨率原片不得先占一帧再被替换。
                var enhanceCt = Volatile.Read(ref _enhanceCts).Token;
                (precomputedEnhanced, enhanceFailed) =
                    await EnhanceDetachedAsync(image, enhanceCt, cancellationToken).ConfigureAwait(false);
            }
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed || generation != _requestGeneration || cancellationToken.IsCancellationRequested
                    || _image != null || !string.IsNullOrEmpty(Error))
                {
                    return;
                }
                if (BitmapLoader.GetStorageEpoch(file.StorageId.Value) != storageEpoch)
                {
                    RestartStaleEpochLoad(file);
                    return;
                }
                var preview = image;
                var enhanced = precomputedEnhanced;
                image = null;
                precomputedEnhanced = null;
                Replace(preview, proxy: true, substitute: true, precomputedEnhanced: enhanced,
                    skipEnhance: enhanceFailed, storageEpoch: storageEpoch, shownRevision: shownRevision);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 换图或关闭会话：预览不再需要，按正常丢弃处理。
        }
        catch (Exception exception)
        {
            // 顶替预览是可选优化：失败只影响首帧，绝不升级为解码错误（STATE-02 的失败仍由真解码给出）。
            Log.LogWarning(exception, "[PhotoLoadSession] 顶替预览解码失败");
        }
        finally
        {
            image?.Release();
            ReleaseEnhancedResult(precomputedEnhanced);
        }
    }

    /// <summary>STATE-01：切图后延迟暴露加载态，旧代际或图已上屏/出错时丢弃。</summary>
    private async Task ShowLoadingAfterDelayAsync(int generation, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(DesignTokens.StatusLoadingDelay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || generation != _requestGeneration || _file == null || _image != null
                || !string.IsNullOrEmpty(Error) || IsLoadingVisible) return;
            IsLoadingVisible = true;
            Changed?.Invoke();
        }).ConfigureAwait(false);
    }

    /// <summary>按统一缓存/准入取得图像，检查代际后在 UI 线程交换；失效结果只归还租约。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="generation">发起时的代际。</param>
    /// <param name="hint">本次解码尺寸档（适应区代理或全分辨率）。</param>
    /// <param name="cancellationToken">本代际的取消令牌。</param>
    /// <param name="initial">是否为切图后的首次真解码（决定顶替预览的失败口径与延后升级）。</param>
    private async Task LoadAsync(IFileRef file, int generation, DecodeSizeHint hint, CancellationToken cancellationToken, bool initial = false)
    {
        bool proxyRequested = hint.Class == ImageSizeClass.Proxy;
        long startEpoch = BitmapLoader.GetStorageEpoch(file.StorageId.Value);
        long storageEpoch = startEpoch;
        StorageRevision? storageRevision = null;
        DecodedImage? image = null;
        DecodedImage? precomputedEnhanced = null;
        bool enhanceFailed = false;
        try
        {
            using (DecodeScheduler.TrackP0())
                image = proxyRequested
                    ? await BitmapLoader.GetBitmapAsync(file, hint, DecodePriority.P0_Current, cancellationToken).ConfigureAwait(false)
                    : await BitmapLoader.GetBitmapAsync(file, DecodePriority.P0_Current, cancellationToken).ConfigureAwait(false);
            if (image != null)
            {
                // 以实际返回产物所属代际为基线：GetBitmapAsync 命中缓存前可能先按新修订推进了代际。
                storageEpoch = BitmapLoader.GetStorageEpoch(file.StorageId.Value);
                // 像素与修订绑定在缓存条目上：解码完成后若发生外部替换，展示修订必须保持产物所属修订，
                // 不得回读已被替换的新磁盘修订盖到旧像素上；仅无缓存记录（合成条目）时才回退读取。
                storageRevision = BitmapLoader.GetCachedContentRevision(file.StorageId.Value, image)
                    ?? await ResolveRevisionAsync(file, cancellationToken).ConfigureAwait(false);
            }
            // 增强在同一个后台线程算完再回 UI 提交：缓存未命中的切图与代理→Full 热替换都不会先闪一帧原片。
            if (image != null && !cancellationToken.IsCancellationRequested && Volatile.Read(ref _enhanceRequested)
                && !HasCachedEnhancementFor(image))
            {
                bool shouldEnhance = true;
                if (!initial)
                {
                    // 同图热替换：先校验当前产物是否仍未被更高档位取代，再按 IMAGE-07 计时"计算中"药丸。
                    shouldEnhance = await UiDispatcher.InvokeAsync(() =>
                    {
                        if (_disposed || generation != _requestGeneration || cancellationToken.IsCancellationRequested) return false;
                        if (!_enhanceRequested || _image == null) return false;
                        if (proxyRequested && !IsSubstitute
                            && (!IsProxy || Math.Max(image.Width, image.Height) <= Math.Max(_image.Width, _image.Height)))
                            return false;
                        SetEnhancing(true);
                        return true;
                    }).ConfigureAwait(false);
                }
                if (shouldEnhance)
                {
                    var enhanceCt = Volatile.Read(ref _enhanceCts).Token;
                    (precomputedEnhanced, enhanceFailed) =
                        await EnhanceDetachedAsync(image, enhanceCt, cancellationToken).ConfigureAwait(false);
                }
            }
            await UiDispatcher.InvokeAsync(() =>
            {
                // 代际失效或已取消：所有权留在方法内，由 finally 归还已解好的图与中间增强结果。
                if (generation != _requestGeneration || cancellationToken.IsCancellationRequested) return;
                if (BitmapLoader.GetStorageEpoch(file.StorageId.Value) != storageEpoch)
                {
                    // 旧代际产物（含增强）不得上屏：丢弃并立即在新代际上重载当前图。
                    RestartStaleEpochLoad(file);
                    return;
                }
                if (initial) _initialLoading = false;
                if (!proxyRequested) _fullLoading = false;
                // 真产物永远替换顶替预览：顶替只补空窗，不代表本次解码已有结果，也不参与"小代理不得覆盖大代理"的比较。
                if (proxyRequested && _image != null && !IsSubstitute
                    && (!IsProxy || image != null && Math.Max(image.Width, image.Height) <= Math.Max(_image.Width, _image.Height)))
                    return;
                if (image == null)
                {
                    ReleaseEnhancedResult(precomputedEnhanced);
                    precomputedEnhanced = null;
                    // 真解码失败时顶替预览不得冒充成功：与屏上无图同口径撤下并报错（STATE-02）。
                    if (initial && IsSubstitute) Replace(null, false);
                    // 屏上已有可用图时不报"无法打开该图片"；仅 Full 升级失败给出非阻塞提示，代理刷新失败保持静默。
                    if (_image == null) Error = StatusMessages.DecodeFailedDetail(file.Name, Strings.Reason.UnsupportedOrCorrupted);
                    else if (!proxyRequested) { FullError = StatusMessages.FullLoadFailed(file.Name); _fullFailed = true; }
                    IsLoadingVisible = false;
                    Changed?.Invoke();
                    return;
                }
                if (!proxyRequested) FullError = string.Empty;
                bool proxy = proxyRequested && (image.Width < image.SourceWidth || image.Height < image.SourceHeight);
                var decoded = image;
                image = null;
                if (_enhanceRequested && precomputedEnhanced != null)
                {
                    var enhanced = precomputedEnhanced;
                    precomputedEnhanced = null;
                    Replace(decoded, proxy, precomputedEnhanced: enhanced,
                        storageEpoch: storageEpoch, shownRevision: storageRevision);
                }
                else
                {
                    // 增强已关闭/中途取消/失败：直接提交原片（不丢弃已解好的图），仅失败不自动重试（IMAGE-07）。
                    ReleaseEnhancedResult(precomputedEnhanced);
                    precomputedEnhanced = null;
                    Replace(decoded, proxy, skipEnhance: enhanceFailed,
                        storageEpoch: storageEpoch, shownRevision: storageRevision);
                }
                // 首次代理解码期间视口可能已要求 Full（放大/分析栏可见）；当时不并发解，等真代理上屏后补一次。
                if (initial && proxy && _needsFull && !_fullLoading && !_fullFailed)
                {
                    _fullLoading = true;
                    _ = LoadAsync(file, generation, DecodeSizeHint.Full, _cancellation.Token);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 本代际仍是当前请求却被取消(并入的在途任务被前一次请求的令牌取消):必须复位加载状态并给出可见原因，
            // 否则会停在"没有图且不会再加载"的黑屏(旧行为:静默吞掉、_fullLoading 永远为 true)。
            if (generation == _requestGeneration && !cancellationToken.IsCancellationRequested)
            {
                await UiDispatcher.InvokeAsync(() =>
                {
                    if (generation != _requestGeneration || cancellationToken.IsCancellationRequested) return;
                    if (BitmapLoader.GetStorageEpoch(file.StorageId.Value) != storageEpoch)
                    {
                        RestartStaleEpochLoad(file);
                        return;
                    }
                    _fullLoading = false;
                    if (initial) _initialLoading = false;
                    // 真解码被中断且屏上只有顶替预览时，顶替不得冒充成功（STATE-02）。
                    if (initial && IsSubstitute) Replace(null, false);
                    // IMAGE-03/IMAGE-10：屏上已有代理时升级失败只报非阻塞的 Full 提示，保留代理。
                    if (_image == null) Error = StatusMessages.DecodeFailedDetail(file.Name, Strings.Reason.LoadInterrupted, Strings.Advice.Reselect);
                    else if (!proxyRequested) { FullError = StatusMessages.FullLoadFailed(file.Name, Strings.Reason.LoadInterrupted); _fullFailed = true; }
                    IsLoadingVisible = false;
                    Changed?.Invoke();
                }).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[PhotoLoadSession] 加载失败");
            await UiDispatcher.InvokeAsync(() =>
            {
                if (generation != _requestGeneration || cancellationToken.IsCancellationRequested) return;
                if (BitmapLoader.GetStorageEpoch(file.StorageId.Value) != storageEpoch)
                {
                    RestartStaleEpochLoad(file);
                    return;
                }
                _fullLoading = false;
                if (initial) _initialLoading = false;
                if (initial && IsSubstitute) Replace(null, false);
                if (_image == null) Error = StatusMessages.DecodeFailedDetail(file.Name, StatusMessages.ReasonFor(exception));
                else if (!proxyRequested) { FullError = StatusMessages.FullLoadFailed(file.Name, StatusMessages.ReasonFor(exception)); _fullFailed = true; }
                IsLoadingVisible = false;
                Changed?.Invoke();
            }).ConfigureAwait(false);
        }
        finally
        {
            image?.Release();
            ReleaseEnhancedResult(precomputedEnhanced);
        }
    }
}
