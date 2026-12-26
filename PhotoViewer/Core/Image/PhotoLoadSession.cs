using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.IO;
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
public sealed partial class PhotoLoadSession : IDisposable, IMemoryClient, IDisplayLoadSignal
{
    private static readonly ILogger Log = AppLog.For<PhotoLoadSession>();

    // 修订快照轻量锁：后台评分协调器经 TryGetRevisionFor / RecordSelfMetadataWrite 读取修订，
    // 所有相关字段写入都在此锁内完成，避免后台看到半更新状态。
    private readonly object _revisionGate = new();
    private readonly HashSet<string> _trackedStoragePaths = new(StringComparer.Ordinal);
    private IFileRef? _file;
    // 已提交上屏的文件引用：只在 Replace(...) 真正换屏时同步，用于区分"新图已上屏"与"仍显示上一张"。
    private IFileRef? _displayedFile;
    private DecodedImage? _image;
    private CancellationTokenSource _cancellation = new();
    // 内部请求代际：每次真正换文件或刷新时递增，作废旧代际的异步加载与增强任务；对外只暴露已提交的代际。
    private int _requestGeneration;
    private int _generation;
    private int _switchSequence;
    private long _displayedStorageEpoch;
    private StorageRevision? _displayedRevision;
    private long _requestStorageEpoch;
    private StorageRevision? _requestRevision;
    private bool _preserveGenerationInRequest;
    private bool _applyingSetFile;
    private ProxyFitBox _proxyFitBox;
    private bool _needsFull;
    private bool _fullLoading;
    // 首次真解码在途：期间不接受视口变化发起的升级/换代理请求，避免同一张 RAW 并发解两遍。
    private bool _initialLoading;
    private bool _fullFailed;
    private bool _currentWasCacheHit;
    private bool _disposed;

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

    /// <summary>当前上屏内容对应的文件修订快照（未观察到或已清空为 null）。</summary>
    public StorageRevision? DisplayedRevision
    {
        get { lock (_revisionGate) return _displayedRevision; }
    }

    /// <summary>
    /// 当前文件是否已真正上屏（缓存命中等待增强期间为 false，消费方不得把上一张当成本次结果）。
    /// </summary>
    public bool IsCurrentFileDisplayed
    {
        get
        {
            lock (_revisionGate)
            {
                return _file != null && _displayedFile != null
                    && _displayedFile.StorageId == _file.StorageId && _image != null;
            }
        }
    }

    /// <summary>指定文件是否已真正上屏。</summary>
    /// <param name="file">待检查的文件引用。</param>
    public bool IsDisplaying(IFileRef? file)
    {
        if (file == null) return false;
        lock (_revisionGate)
        {
            return _displayedFile != null && _displayedFile.StorageId == file.StorageId && _image != null;
        }
    }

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
    public PhotoLoadSession()
    {
        MemoryGovernor.Register(this);
        BitmapLoader.StorageInvalidated += OnBitmapStorageInvalidated;
        BitmapLoader.RegisterDisplaySession(this);
    }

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
        long currentEpoch = file != null ? BitmapLoader.GetStorageEpoch(file.StorageId.Value) : 0;
        bool sameStorage;
        bool hasDisplayed;
        bool inPlaceReloadInFlight;
        bool canShortCircuit;
        bool clearEnhanced;
        lock (_revisionGate)
        {
            sameStorage = file != null && _file != null && _file.StorageId == file.StorageId;
            hasDisplayed = (_image != null || _pendingSource != null) && string.IsNullOrEmpty(Error);
            inPlaceReloadInFlight = sameStorage && _preserveGenerationInRequest
                && _requestStorageEpoch == currentEpoch && string.IsNullOrEmpty(Error);
            canShortCircuit = !refresh && sameStorage && string.IsNullOrEmpty(Error)
                && ((currentEpoch == _displayedStorageEpoch && (_image != null || _pendingSource != null))
                    || inPlaceReloadInFlight);
            clearEnhanced = sameStorage && currentEpoch != _displayedStorageEpoch;
        }
        if (canShortCircuit)
        {
            lock (_revisionGate) _file = file;
            UpdateTrackedSessionPaths();
            return;
        }
        // 同一存储身份的刷新/外部修订重载保留展示代际（视口不变）；错误/空态重试仍按原语义推进代际。
        bool preserveGeneration = sameStorage && (hasDisplayed || inPlaceReloadInFlight);
        ApplyFileSwitch(file, preserveGeneration, clearEnhanced);
    }

    /// <summary>
    /// 外部修订/显式刷新触发的同身份原地重载：推进内部请求代际作废旧解码与增强，但保留对外展示代际。
    /// </summary>
    private void ApplyFileSwitch(IFileRef? file, bool preserveGeneration, bool clearEnhancedCache)
    {
        _preserveGenerationInRequest = preserveGeneration;
        if (!preserveGeneration) _switchSequence++;
        _requestGeneration++;
        _cancellation.Cancel();
        _cancellation.Dispose();
        _cancellation = new CancellationTokenSource();
        // 换图先作废在途增强并归还待提交源图租约：旧代际的增强结果绝不能落到新图上。
        ResetEnhanceCancellation();
        ReleasePendingSource();
        ++_enhanceToken;
        if (clearEnhancedCache) ClearEnhancedCache();
        lock (_revisionGate) _file = file;
        UpdateTrackedSessionPaths();
        _fullLoading = false;
        _initialLoading = false;
        Error = string.Empty;
        FullError = string.Empty;
        _fullFailed = false;
        if (file == null)
        {
            _currentWasCacheHit = false;
            lock (_revisionGate)
            {
                _requestStorageEpoch = 0;
                _requestRevision = null;
            }
            Replace(null, false);
            return;
        }

        long storageEpoch = BitmapLoader.GetStorageEpoch(file.StorageId.Value);
        var requestRevision = ResolveEnumeratedRevision(file);
        lock (_revisionGate)
        {
            _requestStorageEpoch = storageEpoch;
            _requestRevision = requestRevision;
        }
        var hint = !_needsFull && _proxyFitBox.IsValid
            ? DecodeSizeHint.ProxyFit(_proxyFitBox)
            : DecodeSizeHint.Full;
        // STATE-01 保留前一张：缓存命中只剩上传耗时，旧画面留到新图上屏，不插入黑帧也不显示加载提示。
        DecodedImage? cached;
        _applyingSetFile = true;
        try
        {
            cached = _storageUnavailable
                ? BitmapLoader.TryAcquireOfflineImage(file)
                : BitmapLoader.TryAcquireCached(file, hint);
        }
        finally
        {
            _applyingSetFile = false;
        }
        if (cached != null)
        {
            long shownEpoch = BitmapLoader.GetStorageEpoch(file.StorageId.Value);
            var shownRevision = ResolveDisplayedRevision(file, cached);
            lock (_revisionGate)
            {
                _requestStorageEpoch = shownEpoch;
                _requestRevision = shownRevision;
            }
            _currentWasCacheHit = true;
            bool proxy = (_storageUnavailable || hint.Class == ImageSizeClass.Proxy)
                && (cached.Width < cached.SourceWidth || cached.Height < cached.SourceHeight);
            if (!_enhanceRequested)
            {
                Replace(cached, proxy, storageEpoch: shownEpoch, shownRevision: shownRevision);
                return;
            }
            // 增强开着：缓存命中也要一次交付增强图，绝不把未增强的新图先上屏（那会闪一帧原片）。
            if (TryReuseEnhancement(cached) is { } reused)
            {
                Replace(cached, proxy, precomputedEnhanced: reused, storageEpoch: shownEpoch,
                    shownRevision: shownRevision);
                return;
            }
            // 屏上已有图时保留前一帧（旧代际/旧文件继续显示）；空态或错误态先推进展示代际并保持黑底。
            if (_image == null) Replace(null, false);
            BeginPendingSwitch(cached, proxy, shownEpoch, shownRevision);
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
        // 缓存复核可能已推进像素代际；解码请求以最新代际为基线。
        long requestStorageEpoch = BitmapLoader.GetStorageEpoch(file.StorageId.Value);
        lock (_revisionGate) _requestStorageEpoch = requestStorageEpoch;
        // 真解码先发：顶替预览只补空窗，不占真解码的队位，也不拖慢它。
        _ = LoadAsync(file, _requestGeneration, hint, cancellationToken, initial: true);
        // STATE-01 低分辨率顶替：平台展示解码器实现 IQuickPreviewDecoder 且该格式可顶替时才上屏预览，
        // 未实现的平台与引入前完全一致（黑屏加载）。
        if (BitmapLoader.QuickPreviewDecoder is { } quickPreview && quickPreview.HasQuickPreview(file))
            _ = LoadQuickPreviewAsync(quickPreview, file, _requestGeneration, cancellationToken);
        // STATE-01：延迟暴露加载态，快速翻页在门槛内完成时不显示提示。
        _ = ShowLoadingAfterDelayAsync(_requestGeneration, cancellationToken);
    }

    private void OnBitmapStorageInvalidated(string invalidatedPath, long epoch)
    {
        if (_disposed) return;
        IFileRef? file;
        lock (_revisionGate) file = _file;
        if (file == null || !string.Equals(file.StorageId.Value, invalidatedPath, StringComparison.Ordinal)) return;
        UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            IFileRef? current;
            bool alreadyReloading;
            lock (_revisionGate)
            {
                current = _file;
                alreadyReloading = _preserveGenerationInRequest && _requestStorageEpoch == epoch;
            }
            if (current == null || !string.Equals(current.StorageId.Value, invalidatedPath, StringComparison.Ordinal))
                return;
            if (_applyingSetFile) return;
            // 同一代际已由本次失效触发过重载：不要重复启动第二轮解码。
            if (alreadyReloading) return;
            ReloadCurrentFilePreservingGeneration(current);
        });
    }

    private void ReloadCurrentFilePreservingGeneration(IFileRef file)
    {
        if (_disposed || _file == null || _file.StorageId != file.StorageId) return;
        // 重载不复用旧引用的目录枚举快照：读盘复核实际修订，避免把刷新后的新像素按旧修订入库。
        ApplyFileSwitch(new RevisionFreshFileRef(file), preserveGeneration: true, clearEnhancedCache: true);
    }

    /// <summary>旧代际解码/增强到达 UI 提交时发现代际已推进：丢弃并在新代际上重启当前图加载。</summary>
    private void RestartStaleEpochLoad(IFileRef file)
    {
        if (_disposed || _file == null || _file.StorageId != file.StorageId) return;
        ApplyFileSwitch(new RevisionFreshFileRef(file), preserveGeneration: true, clearEnhancedCache: true);
    }

    /// <summary>重载包装引用：隐藏旧目录枚举属性快照，迫使缓存入库读取当前实际修订。</summary>
    private sealed class RevisionFreshFileRef(IFileRef inner) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => null;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
            => inner.OpenReadAsync(cancellationToken);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
        public Task AtomicWriteAsync(
            Func<Stream, CancellationToken, Task> writeAsync,
            StorageRevision? expectedRevision = null,
            CancellationToken cancellationToken = default)
            => inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);
        public Task DeleteAsync(CancellationToken cancellationToken = default)
            => inner.DeleteAsync(cancellationToken);
    }

    private static StorageRevision? ResolveEnumeratedRevision(IFileRef file)
        => file.TryGetEnumeratedBasicProperties() is { Exists: true } properties ? properties.Revision : null;

    private static StorageRevision? ResolveDisplayedRevision(IFileRef file, DecodedImage? image)
    {
        if (image != null && BitmapLoader.GetCachedContentRevision(file.StorageId.Value, image) is { } cachedRevision)
            return cachedRevision;
        return ResolveEnumeratedRevision(file);
    }

    private static async Task<StorageRevision?> ResolveRevisionAsync(IFileRef file, CancellationToken ct)
    {
        try
        {
            var properties = await file.GetBasicPropertiesAsync(ct).ConfigureAwait(false);
            return properties.Exists ? properties.Revision : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ResolveEnumeratedRevision(file);
        }
    }

    /// <summary>查询本会话对指定存储身份当前展示/加载中的修订快照（后台评分写前保护用）。</summary>
    internal StorageRevision? TryGetRevisionFor(string storageId)
    {
        if (string.IsNullOrEmpty(storageId)) return null;
        lock (_revisionGate)
        {
            if (_displayedFile != null && _displayedFile.StorageId.Value == storageId && _image != null)
                return _displayedRevision;
            if (_file != null && _file.StorageId.Value == storageId && _pendingSource != null)
                return _pendingRevision;
            if (_file != null && _file.StorageId.Value == storageId)
                return _requestRevision;
            return null;
        }
    }

    /// <summary>本应用纯元数据自写后，仅在同代际更新本会话的修订快照；代际已变时不污染旧像素。</summary>
    internal void RecordSelfMetadataWrite(string storageId, long currentEpoch, StorageRevision? newRevision)
    {
        lock (_revisionGate)
        {
            if (_displayedFile != null && _displayedFile.StorageId.Value == storageId
                && _displayedStorageEpoch == currentEpoch)
                _displayedRevision = newRevision;
            if (_file != null && _file.StorageId.Value == storageId && _pendingSource != null
                && _pendingStorageEpoch == currentEpoch)
                _pendingRevision = newRevision;
            if (_file != null && _file.StorageId.Value == storageId && _requestStorageEpoch == currentEpoch)
                _requestRevision = newRevision;
        }
    }

    /// <summary>按当前 _file / _displayedFile 同步存储跟踪引用：新路径获取、脱离路径释放。</summary>
    private void UpdateTrackedSessionPaths()
    {
        lock (_revisionGate)
        {
            string? filePath = _file?.StorageId.Value;
            string? displayedPath = _displayedFile?.StorageId.Value;

            if (filePath != null && _trackedStoragePaths.Add(filePath))
                BitmapLoader.AcquireStorageTracking(filePath);
            if (displayedPath != null && displayedPath != filePath && _trackedStoragePaths.Add(displayedPath))
                BitmapLoader.AcquireStorageTracking(displayedPath);

            if (_trackedStoragePaths.Count == 0) return;
            List<string>? stale = null;
            foreach (var tracked in _trackedStoragePaths)
            {
                if (tracked == filePath || tracked == displayedPath) continue;
                (stale ??= new List<string>()).Add(tracked);
            }
            if (stale == null) return;
            foreach (var path in stale)
            {
                _trackedStoragePaths.Remove(path);
                BitmapLoader.ReleaseStorageTracking(path);
            }
        }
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
        DecodedImage? precomputedEnhanced = null, bool skipEnhance = false,
        long? storageEpoch = null, StorageRevision? shownRevision = null)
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
        DecodedImage? previous;
        lock (_revisionGate)
        {
            previous = _image;
            _image = image;
            // 只有真正提交了当前文件的图像（或清空）才同步展示代际与已提交文件：
            // 缓存命中等待增强期间屏上仍是上一张，消费方据此拒绝把上一张当成本次结果。
            _displayedFile = _file;
            if (!_preserveGenerationInRequest) _generation = _switchSequence;
            if (image != null)
            {
                _displayedStorageEpoch = storageEpoch ?? _requestStorageEpoch;
                _displayedRevision = shownRevision ?? _requestRevision;
            }
            else
            {
                _displayedRevision = null;
            }
        }
        UpdateTrackedSessionPaths();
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
        BitmapLoader.StorageInvalidated -= OnBitmapStorageInvalidated;
        BitmapLoader.UnregisterDisplaySession(this);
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
        DecodedImage? displayedImage;
        lock (_revisionGate)
        {
            displayedImage = _image;
            _image = null;
            _file = null;
            _displayedFile = null;
            _displayedRevision = null;
            _requestRevision = null;
            _pendingRevision = null;
            _displayedStorageEpoch = 0;
            _requestStorageEpoch = 0;
            _pendingStorageEpoch = 0;
        }
        UpdateTrackedSessionPaths();
        displayedImage?.Release();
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
            // 待提交的新图立即以原片上屏：内存压力下不把已解好的图卡在后台增强里。
            if (pending != null)
            {
                if (_file != null && BitmapLoader.GetStorageEpoch(_file.StorageId.Value) != pendingStorageEpoch)
                {
                    pending.Release();
                    RestartStaleEpochLoad(_file);
                }
                else
                {
                    Replace(pending, _pendingProxy, skipEnhance: true,
                        storageEpoch: pendingStorageEpoch, shownRevision: pendingRevision);
                    ResumeViewportUpgrade(_pendingGeneration);
                }
            }
            else if (wasEnhanced) Changed?.Invoke();
            if (!wasEnhanced) return;
            // SCOPE-02/STATE-03：自动关闭是一次性事件，由各壳显示提示条；每轮关闭只发一次。
            Notice?.Invoke(StatusMessages.EnhanceClosedForMemory);
        });
    }
}
