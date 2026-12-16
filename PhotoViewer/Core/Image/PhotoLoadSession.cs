using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>原生展示加载会话；只管理代际、代理/Full、增强态与租约，不保存任何 UI 缩放/平移状态。</summary>
public sealed class PhotoLoadSession : IDisposable, IMemoryClient, IDisplayLoadSignal
{
    private static readonly ILogger Log = AppLog.For<PhotoLoadSession>();

    private IFileRef? _file;
    // 已提交上屏的文件引用：只在 Replace(...) 真正换屏时同步，用于区分"新图已上屏"与"仍显示上一张"。
    private IFileRef? _displayedFile;
    private DecodedImage? _image;
    private DecodedImage? _enhanced;
    private CancellationTokenSource _cancellation = new();
    // 增强链路独立令牌：换文件、关闭增强、内存压力与释放时取消，只作用于在途增强，不动磁盘解码。
    private CancellationTokenSource _enhanceCts = new();
    // 内部请求代际：每次真正换文件或刷新时递增，作废旧代际的异步加载与增强任务；对外只暴露已提交的代际。
    private int _requestGeneration;
    private int _generation;
    private ProxyFitBox _proxyFitBox;
    private bool _needsFull;
    private bool _fullLoading;
    // 首次真解码在途：期间不接受视口变化发起的升级/换代理请求，避免同一张 RAW 并发解两遍。
    private bool _initialLoading;
    private bool _fullFailed;
    private bool _enhanceRequested;
    private int _enhanceToken;
    private int _enhanceVisibleToken;
    private bool _currentWasCacheHit;
    private bool _disposed;
    // 缓存命中但增强未就绪时的待提交源图（仅 UI 线程读写）：屏上保留前一帧，增强算好后再一次性提交。
    private DecodedImage? _pendingSource;
    private bool _pendingProxy;
    private int _pendingGeneration;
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

    /// <summary>增强预览开关是否处于开启状态（与增强图是否已就绪无关）。</summary>
    public bool IsEnhanced => _enhanceRequested;
    /// <summary>增强图是否正在计算（已开启但尚未上屏）；宿主可据此显示"计算中"反馈，失败/取消后归 false。</summary>
    public bool IsEnhancing { get; private set; }
    /// <summary>
    /// 增强计算是否已持续超过 <see cref="DesignTokens.ImageBusyDelay"/>；宿主据此显示 IMAGE-07 的"计算中"药丸，
    /// 不足门槛或计算结束立即归 false（<see cref="IsEnhancing"/> 语义不变）。
    /// </summary>
    public bool IsEnhancingVisible { get; private set; }
    /// <summary>当前展示图是否已是增强图。</summary>
    public bool EnhancedDisplay => _enhanced != null;
    /// <summary>当前会话持有的展示图像（增强开启且就绪时为增强图），仅 UI 线程借用，外部不能归还其租约。</summary>
    public DecodedImage? Image => _enhanced ?? _image;
    /// <summary>当前产物是否代理。</summary>
    public bool IsProxy { get; private set; }
    /// <summary>
    /// 当前上屏图是否为低分辨率顶替预览（STATE-01）。为真时 <see cref="IsProxy"/> 恒为真，
    /// 细节预览等以代理为闸的消费方据此排除它；真产物到达后原地替换。
    /// </summary>
    public bool IsSubstitute { get; private set; }
    /// <summary>压测口径的代理标记（与本会话的 <see cref="IsProxy"/> 同源）。</summary>
    bool IDisplayLoadSignal.CurrentIsProxy => IsProxy;
    /// <summary>压测口径的缓存命中标记：本次切图是否由 <see cref="SetFile"/> 同步命中内存缓存。</summary>
    bool IDisplayLoadSignal.CurrentWasCacheHit => _currentWasCacheHit;
    /// <summary>压测口径的编码（当前展示产物，无图时为 null）。</summary>
    PixelEncoding? IDisplayLoadSignal.CurrentEncoding => Image?.Encoding;
    /// <summary>图像、代理状态、加载/增强可见态或错误变化后在 UI 线程触发。</summary>
    public event Action? Changed;
    /// <summary>需要以 STATE-03 提示条呈现的一次性非阻塞提示（如内存压力自动关闭增强），在 UI 线程触发。</summary>
    public event Action<string>? Notice;
    /// <summary>屏上无可用图时的解码错误，无错误时为空；屏上已有代理时的 Full 升级失败记录在 <see cref="FullError"/>。</summary>
    public string Error { get; private set; } = string.Empty;
    /// <summary>Full 升级失败的非阻塞提示；屏上代理保持显示，等待下一次触发重试，成功上屏或换文件后清空。</summary>
    public string FullError { get; private set; } = string.Empty;
    /// <summary>
    /// 切图后超过 <see cref="DesignTokens.StatusLoadingDelay"/> 仍无展示图且无错误时为 true；
    /// 图一到、出错或换文件立即归 false。宿主据此显示 STATE-01 的加载提示。
    /// </summary>
    public bool IsLoadingVisible { get; private set; }

    /// <summary>
    /// 展示代际：每次真正换屏（提交了新文件的图像或清空）时递增，同一张照片的代理 ↔ Full 热替换、
    /// 同一身份的引用刷新都不变。缓存命中但增强尚未就绪期间屏上仍是上一张，代际也保持不变。
    /// 缓存命中切图不经过空图，宿主须用它区分"切图"与"热替换"，不能只比较源尺寸与方向（同机型连拍尺寸相同）。
    /// </summary>
    public int Generation => _generation;

    /// <summary>
    /// 当前文件是否已真正上屏（缓存命中等待增强期间为 false，消费方不得把上一张当成本次结果）。
    /// </summary>
    public bool IsCurrentFileDisplayed => _file != null && _displayedFile != null
        && _displayedFile.StorageId == _file.StorageId && _image != null;

    /// <summary>指定文件是否已真正上屏。</summary>
    /// <param name="file">待检查的文件引用。</param>
    public bool IsDisplaying(IFileRef? file) => file != null && _displayedFile != null
        && _displayedFile.StorageId == file.StorageId && _image != null;

    /// <summary>指定文件已上屏时的展示图；尚未上屏返回 null（租约仍归会话，外部不能归还）。</summary>
    /// <param name="file">待检查的文件引用。</param>
    public DecodedImage? ImageFor(IFileRef? file) => IsDisplaying(file) ? Image : null;

    /// <summary>订阅"本会话已把某文件上屏"（压测驱动器计时用），退订句柄可重复释放。</summary>
    /// <param name="handler">上屏完成回调，参数为该次上屏的文件引用。</param>
    /// <returns>退订句柄。</returns>
    public IDisposable Subscribe(Action<IFileRef> handler)
    {
        void OnChanged()
        {
            // 只有已提交的当前文件才算一次上屏：缓存命中等待增强、仍在显示上一张或顶替预览时都不报。
            if (IsCurrentFileDisplayed && !IsSubstitute && _file is { } file) handler(file);
        }

        Changed += OnChanged;
        return new DelegateSubscription(() => Changed -= OnChanged);
    }

    /// <summary>构造并登记为内存客户端：压力到 Warning 时自动关闭增强并释放增强图。</summary>
    public PhotoLoadSession() => MemoryGovernor.Register(this);

    private bool _storageUnavailable;
    private bool _refreshAfterReopen;

    public void SetStorageUnavailable(bool unavailable)
    {
        if (_disposed || _storageUnavailable == unavailable) return;
        _storageUnavailable = unavailable;
        if (!unavailable)
        {
            _refreshAfterReopen = true;
            return;
        }

        // STATE-05：取消磁盘加载，不释放屏上已持有的像素；若正在后台升级同图增强，一并收起计算态避免药丸滞留。
        _cancellation.Cancel();
        _cancellation.Dispose();
        _cancellation = new CancellationTokenSource();
        _initialLoading = _fullLoading = _fullFailed = IsLoadingVisible = false;
        if (_pendingSource == null && _enhanced != null) SetEnhancing(false);
        Error = FullError = string.Empty;
        Changed?.Invoke();
    }

    /// <summary>
    /// 设置新文件并作废上一轮加载；所有权留在会话。
    /// 所需档位已在内存缓存时同步换上新图（一次 <see cref="Changed"/>，不经过空图），否则清空旧图后异步解码。
    /// 同一存储身份（<see cref="IFileRef.StorageId"/>）的文件引用只更新引用，不换代号也不重新解码：
    /// 刷新后重建的 <see cref="ImageFile"/> 不该让已上屏的同一张照片重置视口或闪一帧。
    /// 但屏上无有效图或处于错误态时不短路，允许重新设置同一文件重试解码。
    /// </summary>
    public void SetFile(IFileRef? file)
    {
        bool refresh = _refreshAfterReopen;
        _refreshAfterReopen = false;
        if (!refresh && file != null && _file != null && _file.StorageId == file.StorageId
            && (_image != null || _pendingSource != null) && string.IsNullOrEmpty(Error))
        {
            _file = file;
            return;
        }
        _requestGeneration++;
        _cancellation.Cancel();
        _cancellation.Dispose();
        _cancellation = new CancellationTokenSource();
        // 换图先作废在途增强并归还待提交源图租约：旧代际的增强结果绝不能落到新图上。
        ResetEnhanceCancellation();
        ReleasePendingSource();
        ++_enhanceToken;
        _file = file;
        _fullLoading = false;
        _initialLoading = false;
        Error = string.Empty;
        FullError = string.Empty;
        _fullFailed = false;
        if (file == null)
        {
            _currentWasCacheHit = false;
            Replace(null, false);
            return;
        }
        var hint = !_needsFull && _proxyFitBox.IsValid
            ? DecodeSizeHint.ProxyFit(_proxyFitBox)
            : DecodeSizeHint.Full;
        // STATE-01 保留前一张：缓存命中只剩上传耗时，旧画面留到新图上屏，不插入黑帧也不显示加载提示。
        var cached = _storageUnavailable
            ? BitmapLoader.TryAcquireOfflineImage(file)
            : BitmapLoader.TryAcquireCached(file, hint);
        if (cached != null)
        {
            _currentWasCacheHit = true;
            bool proxy = (_storageUnavailable || hint.Class == ImageSizeClass.Proxy)
                && (cached.Width < cached.SourceWidth || cached.Height < cached.SourceHeight);
            if (!_enhanceRequested)
            {
                Replace(cached, proxy);
                return;
            }
            // 增强开着：缓存命中也要一次交付增强图，绝不把未增强的新图先上屏（那会闪一帧原片）。
            if (TryReuseEnhancement(cached) is { } reused)
            {
                Replace(cached, proxy, precomputedEnhanced: reused);
                return;
            }
            // 屏上已有图时保留前一帧（旧代际/旧文件继续显示）；空态或错误态先推进展示代际并保持黑底。
            if (_image == null) Replace(null, false);
            BeginPendingSwitch(cached, proxy);
            return;
        }
        _currentWasCacheHit = false;
        if (_storageUnavailable)
        {
            Replace(null, false);
            return;
        }
        // STATE-01 黑屏加载：解码耗时不可控，切图即清旧图，不让上一张冒充当前照片。
        Replace(null, false);
        var cancellationToken = _cancellation.Token;
        bool proxyRequested = hint.Class == ImageSizeClass.Proxy;
        _fullLoading = !proxyRequested;
        _initialLoading = true;
        // 真解码先发：顶替预览只补空窗，不占真解码的队位，也不拖慢它。
        _ = LoadAsync(file, _requestGeneration, hint, cancellationToken, initial: true);
        // STATE-01 低分辨率顶替：平台展示解码器实现 IQuickPreviewDecoder 且该格式可顶替时才上屏预览，
        // 未实现的平台与引入前完全一致（黑屏加载）。
        if (BitmapLoader.QuickPreviewDecoder is { } quickPreview && quickPreview.HasQuickPreview(file))
            _ = LoadQuickPreviewAsync(quickPreview, file, _requestGeneration, cancellationToken);
        // STATE-01：延迟暴露加载态，快速翻页在门槛内完成时不显示提示。
        _ = ShowLoadingAfterDelayAsync(_requestGeneration, cancellationToken);
    }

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
                var preview = image;
                var enhanced = precomputedEnhanced;
                image = null;
                precomputedEnhanced = null;
                Replace(preview, proxy: true, substitute: true, precomputedEnhanced: enhanced,
                    skipEnhance: enhanceFailed);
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

    /// <summary>
    /// 缓存命中但增强未就绪：暂存新源图，屏上保持前一帧与旧代际，增强算好后一次原子提交。
    /// 待提交期间 <see cref="UpdateViewport"/> 不另起竞争加载，提交后再按最新视口补发升级。
    /// </summary>
    /// <param name="source">缓存命中的新源图（租约移交待提交槽）。</param>
    /// <param name="proxy">该产物是否为代理档。</param>
    private void BeginPendingSwitch(DecodedImage source, bool proxy)
    {
        _pendingSource = source;
        _pendingProxy = proxy;
        _pendingGeneration = _requestGeneration;
        _pendingProxyBox = _proxyFitBox;
        SetEnhancing(true);
        _ = EnhancePendingSwitchAsync(source, proxy, _requestGeneration, _enhanceToken, _enhanceCts.Token);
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
        int enhanceToken, CancellationToken enhanceCt)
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
            if (_disposed || requestGeneration != _requestGeneration || _pendingGeneration != requestGeneration
                || enhanceToken != _enhanceToken || !_enhanceRequested
                || !ReferenceEquals(_pendingSource, source))
            {
                result?.Dispose();
                return;
            }
            _pendingSource = null;
            if (result != null) Replace(source, proxy, precomputedEnhanced: result);
            else Replace(source, proxy, skipEnhance: true);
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
            var pending = _pendingSource;
            _pendingSource = null;
            SetEnhancing(false);
            ReleaseEnhanced();
            if (pending != null)
            {
                Replace(pending, _pendingProxy, skipEnhance: true);
                ResumeViewportUpgrade(_pendingGeneration);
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
        var pending = _pendingSource;
        _pendingSource = null;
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

    /// <summary>原生视口以物理像素上报适应区尺寸与细节需求，超采样倍率与 Full 升级沿用画质红线。</summary>
    public void UpdateViewport(double widthPixels, double heightPixels, bool needsFull)
    {
        // 视口尚未成形（宿主未布局/尺寸为 0）时不得改写代理目标：否则目标会被钳成 1 像素，
        // 解码出一个 1×1 的"合格代理"并因已非代理前置条件而永不重载。
        if (widthPixels < 1 || heightPixels < 1) return;
        var box = new ProxyFitBox(
            Math.Max(1, checked((int)Math.Ceiling(widthPixels * DesignTokens.ImageProxyOverscan))),
            Math.Max(1, checked((int)Math.Ceiling(heightPixels * DesignTokens.ImageProxyOverscan))));

        // 屏上已是真实代理时按单图显示朝向精确判断新框是否已被覆盖；否则按框的两维增长判断。
        bool grow;
        if (_image is { } displayed && IsProxy && !IsSubstitute)
        {
            var expected = box.ResolveMaxLongEdge(displayed.SourceWidth, displayed.SourceHeight, displayed.Orientation);
            grow = expected is { } edge
                ? Math.Max(displayed.Width, displayed.Height) < edge - 1
                : !IsSourceResolution(displayed);
        }
        else
        {
            grow = box.Width > _proxyFitBox.Width || box.Height > _proxyFitBox.Height;
        }

        bool wasNeedsFull = _needsFull;
        _proxyFitBox = box;
        BitmapLoader.ProxyFitTarget = box;
        _needsFull = needsFull;
        if (_storageUnavailable || _file == null || !string.IsNullOrEmpty(Error)) return;
        // IMAGE-03：Full 失败后等待下一次触发（需求上升沿或代理目标增长）再重试，避免每次布局刷新都重试。
        if (_fullFailed && needsFull && (!wasNeedsFull || grow)) _fullFailed = false;
        // 首次真解码在途、或缓存命中待提交增强时都不另起升级/换代理：
        // 同一张 RAW 并发解两遍只会两边都更慢（顶替预览在屏时同样适用），待提交完成后再补发。
        if (_initialLoading || _pendingSource != null) return;
        if (needsFull && IsProxy && !_fullLoading && !_fullFailed)
        {
            _fullLoading = true;
            _ = LoadAsync(_file, _requestGeneration, DecodeSizeHint.Full, _cancellation.Token);
        }
        else if (grow && IsProxy && !_fullLoading)
            _ = LoadAsync(_file, _requestGeneration, DecodeSizeHint.ProxyFit(box), _cancellation.Token);
    }

    /// <summary>产物是否已达源分辨率（长短边分别不小于源尺寸；源尺寸未知时为 false）。</summary>
    private static bool IsSourceResolution(DecodedImage image)
        => image.SourceWidth > 0 && image.SourceHeight > 0
            && Math.Max(image.Width, image.Height) >= Math.Max(image.SourceWidth, image.SourceHeight)
            && Math.Min(image.Width, image.Height) >= Math.Min(image.SourceWidth, image.SourceHeight);

    /// <summary>按统一缓存/准入取得图像，检查代际后在 UI 线程交换；失效结果只归还租约。</summary>
    /// <param name="file">文件引用。</param>
    /// <param name="generation">发起时的代际。</param>
    /// <param name="hint">本次解码尺寸档（适应区代理或全分辨率）。</param>
    /// <param name="cancellationToken">本代际的取消令牌。</param>
    /// <param name="initial">是否为切图后的首次真解码（决定顶替预览的失败口径与延后升级）。</param>
    private async Task LoadAsync(IFileRef file, int generation, DecodeSizeHint hint, CancellationToken cancellationToken, bool initial = false)
    {
        bool proxyRequested = hint.Class == ImageSizeClass.Proxy;
        DecodedImage? image = null;
        DecodedImage? precomputedEnhanced = null;
        bool enhanceFailed = false;
        try
        {
            using (DecodeScheduler.TrackP0())
                image = proxyRequested
                    ? await BitmapLoader.GetBitmapAsync(file, hint, DecodePriority.P0_Current, cancellationToken).ConfigureAwait(false)
                    : await BitmapLoader.GetBitmapAsync(file, DecodePriority.P0_Current, cancellationToken).ConfigureAwait(false);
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
                    Replace(decoded, proxy, precomputedEnhanced: enhanced);
                }
                else
                {
                    // 增强已关闭/中途取消/失败：直接提交原片（不丢弃已解好的图），仅失败不自动重试（IMAGE-07）。
                    ReleaseEnhancedResult(precomputedEnhanced);
                    precomputedEnhanced = null;
                    Replace(decoded, proxy, skipEnhance: enhanceFailed);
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

    /// <summary>
    /// 交换会话持有者租约并作废旧增强图；通知后归还旧图，保证订阅者同步上传期间源缓冲有效。
    /// 这是唯一推进对外展示代际与已提交文件的位置；增强开着时优先用预计算结果，
    /// 其次查"源 → 增强图"缓存，都没有且未要求跳过才后台补算。
    /// </summary>
    /// <param name="image">新的展示产物（null 表示清空）。</param>
    /// <param name="proxy">该产物是否为代理档（含顶替预览）。</param>
    /// <param name="substitute">该产物是否为 STATE-01 低分辨率顶替预览。</param>
    /// <param name="precomputedEnhanced">已算好或已复用的增强图（本方法接管所有权）；不适用时为空。</param>
    /// <param name="skipEnhance">为 true 时不再后台补算（增强失败/取消后落回原片）。</param>
    private void Replace(DecodedImage? image, bool proxy, bool substitute = false,
        DecodedImage? precomputedEnhanced = null, bool skipEnhance = false)
    {
        int token = ++_enhanceToken;
        var previousEnhanced = _enhanced;
        DecodedImage? reused = null;
        if (_enhanceRequested && image != null)
        {
            // 淘汰/替换时 _enhanced 仍指向正在上屏的那份，缓存据此不释放它。
            reused = precomputedEnhanced != null
                ? RememberEnhancement(image, precomputedEnhanced)
                : TryReuseEnhancement(image);
            _enhanced = reused;
        }
        else
        {
            _enhanced = null;
            // 增强已关闭或没有新图：误传的增强图必须释放，不泄漏租约。
            ReleaseEnhancedResult(precomputedEnhanced);
        }
        // 增强开着时新展示档还要再算一次（缓存未命中时）：保持"计算中"直到新增强图就绪，避免反馈闪烁。
        bool willEnhance = _enhanceRequested && image != null && reused == null && !skipEnhance;
        SetEnhancing(willEnhance);
        var previous = _image;
        _image = image;
        // 只有真正提交了当前文件的图像（或清空）才同步展示代际与已提交文件：
        // 缓存命中等待增强期间屏上仍是上一张，消费方据此拒绝把上一张当成本次结果。
        _displayedFile = _file;
        _generation = _requestGeneration;
        IsProxy = proxy;
        // 每次换产物都重置顶替标记：顶替预览只在 SetFile 的空窗期成立，随真产物到达或清空失效。
        IsSubstitute = substitute;
        // STATE-01：图一到（或换图清空）即撤下加载提示。
        IsLoadingVisible = false;
        try { Changed?.Invoke(); }
        finally
        {
            previous?.Release();
            // 上一份增强图留在会话缓存里供 A/B 回切复用（缓存自有生命周期），只有未入缓存才在这里释放。
            if (previousEnhanced != null && !ReferenceEquals(previousEnhanced, reused) && !IsEnhancedCached(previousEnhanced))
                previousEnhanced.Dispose();
        }
        if (willEnhance) _ = ApplyEnhancementAsync(image!, token);
    }

    /// <summary>关闭会话并取消在途任务，归还当前图像与增强图。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MemoryGovernor.Unregister(this);
        _requestGeneration++;
        _cancellation.Cancel();
        _cancellation.Dispose();
        Volatile.Read(ref _enhanceCts).Cancel();
        ReleasePendingSource();
        var displayedEnhanced = _enhanced;
        _enhanced = null;
        lock (_enhancedCacheGate)
        {
            foreach (var entry in _enhancedCache)
                if (!ReferenceEquals(entry.Enhanced, displayedEnhanced)) entry.Enhanced.Dispose();
            _enhancedCache.Clear();
        }
        displayedEnhanced?.Dispose();
        ++_enhanceVisibleToken;
        IsEnhancing = false;
        IsEnhancingVisible = false;
        IsLoadingVisible = false;
        IsSubstitute = false;
        _initialLoading = false;
        _image?.Release();
        _image = null;
    }

    // ---- 统一内存管控：增强图登记为内存客户端 ----

    /// <summary>内存客户端名。</summary>
    public string Name => "EnhancedPreview.Native";

    /// <summary>增强图占用(含"源 → 增强图"缓存里未上屏的那份)的池化字节。</summary>
    public long FootprintBytes
    {
        get
        {
            var displayed = _enhanced;
            long total = displayed?.ByteCount ?? 0;
            lock (_enhancedCacheGate)
            {
                foreach (var entry in _enhancedCache)
                    if (!ReferenceEquals(entry.Enhanced, displayed)) total += entry.Enhanced.ByteCount;
            }
            return total;
        }
    }

    /// <summary>
    /// Warning 起在 UI 线程关闭增强并释放增强图与对比缓存（等同用户手动关 toggle 的还原路径）。
    /// 关闭本身也会清空"源 → 增强图"缓存；只有此前确实开着增强才发一次性提示。
    /// </summary>
    public void Trim(PressureLevel level)
    {
        if (level < PressureLevel.Warning) return;
        if (!_enhanceRequested && _enhanced == null && !HasCachedEnhancement()) return;
        UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            bool wasEnhanced = _enhanceRequested;
            _enhanceRequested = false;
            ResetEnhanceCancellation();
            var pending = _pendingSource;
            _pendingSource = null;
            SetEnhancing(false);
            ReleaseEnhanced();
            // 待提交的新图立即以原片上屏：内存压力下不把已解好的图卡在后台增强里。
            if (pending != null)
            {
                Replace(pending, _pendingProxy, skipEnhance: true);
                ResumeViewportUpgrade(_pendingGeneration);
            }
            else if (wasEnhanced) Changed?.Invoke();
            if (!wasEnhanced) return;
            // SCOPE-02/STATE-03：自动关闭是一次性事件，由各壳显示提示条；每轮关闭只发一次。
            Notice?.Invoke(StatusMessages.EnhanceClosedForMemory);
        });
    }

    /// <summary>对比缓存里是否还有未上屏的增强图。</summary>
    private bool HasCachedEnhancement()
    {
        lock (_enhancedCacheGate)
            return _enhancedCache.Count > 0;
    }
}
