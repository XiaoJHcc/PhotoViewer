using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.Core.Library;

public class ImageFile : ReactiveObject
{
    private static readonly ILogger Log = AppLog.For<ImageFile>();

    /// <summary>列表用缩略图的目标短边像素值。</summary>
    private const int ListThumbnailShortSide = 120;

    private bool _isCurrent;
    private bool _isCurrentImage;
    private ExifData? _exifData;
    private Task<ExifData?>? _exifLoadTask;
    private readonly object _exifLoadLock = new();
    private bool _isExifLoading;
    private bool _isExifLoaded;
    private bool _isThumbnailLoading;
    private PhotoGroup? _group;
    private DateTimeOffset? _modifiedDate;
    private long _captureDateBinary;
    private ulong? _fileSize;
    private bool _basicPropsLoaded;
    private bool? _isShake;
    private XmpRatingSnapshot _rating = XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
    private XmpRatingSnapshot? _databaseRating;
    private IReadOnlyList<RatingSourceState> _ratingSources = Array.Empty<RatingSourceState>();

    /// <summary>
    /// 元数据世代：刷新开始、外部评分写入与清除 EXIF 时递增。
    /// 在途读取开始时记下世代，回写前校验；不一致说明结果已被更新的一次刷新/写入取代，整批丢弃。
    /// </summary>
    private int _metadataVersion;

    /// <summary>在途元数据读取数（EXIF 首读 + 显式刷新），用于正确收起 <see cref="IsExifLoading"/>。</summary>
    private int _activeMetadataReads;

    private readonly IListThumbnailAccess? _listThumbnails;

    public IFileRef File { get; }

    internal CancellationToken FolderAccessToken { get; set; }
    public string Name => File.Name;

    /// <summary>
    /// 文件修改日期（异步初始化后可用，初始化前返回 null）。
    /// </summary>
    public DateTimeOffset? ModifiedDate
    {
        get => _modifiedDate;
        private set => this.RaiseAndSetIfChanged(ref _modifiedDate, value);
    }

    /// <summary>
    /// 文件大小（异步初始化后可用，初始化前返回 null）。
    /// </summary>
    public ulong? FileSize
    {
        get => _fileSize;
        private set => this.RaiseAndSetIfChanged(ref _fileSize, value);
    }
    
    /// <summary>
    /// 拍摄日期（优先使用EXIF中的拍摄时间，否则使用修改时间）
    /// </summary>
    public DateTimeOffset? PhotoDate
    {
        get
        {
            // 完整 EXIF 有拍摄时间才采用；评分占位 ExifData 的 DateTimeOriginal 为 null，
            // 不能让它遮住后台合并读取写入的 _captureDateBinary。
            if (ExifData?.DateTimeOriginal is { } date)
                return new DateTimeOffset(date);
            long captureDate = Volatile.Read(ref _captureDateBinary);
            return captureDate == 0 ? ModifiedDate : new DateTimeOffset(DateTime.FromBinary(captureDate));
        }
    }

    /// <summary>
    /// 列表缩略图。存储于注入的列表缩略图缓存(Thumb 档,见 <see cref="IListThumbnailAccess"/>),本属性为查询视图:
    /// getter 直查缓存,setter 写入/移除缓存项(淘汰与释放归缓存所有)。
    /// 缓存淘汰该档时经 <see cref="NotifyThumbnailChanged"/> 驱动 UI 回到占位符。
    /// 未注入缩略图视图时为 null(领域实体本身不承担缩略图缓存与解码)。
    /// </summary>
    public DecodedImage? Thumbnail
    {
        get => _listThumbnails?.TryGet(File.StorageId);
        private set
        {
            if (value != null)
                _listThumbnails?.Store(File.StorageId, value);
            else
                _listThumbnails?.Remove(File.StorageId);
            this.RaisePropertyChanged(nameof(Thumbnail));
            this.RaisePropertyChanged(nameof(ShowThumbnailPlaceholder));
        }
    }

    /// <summary>缓存侧缩略图就绪/被淘汰时,驱动绑定重新读取 <see cref="Thumbnail"/> 视图。</summary>
    public void NotifyThumbnailChanged()
    {
        this.RaisePropertyChanged(nameof(Thumbnail));
        this.RaisePropertyChanged(nameof(ShowThumbnailPlaceholder));
    }
        
    public bool IsCurrent
    {
        get => _isCurrent;
        set => this.RaiseAndSetIfChanged(ref _isCurrent, value);
    }

    /// <summary>
    /// 是否为主图视图当前显示的图片(独立于主缩略图列表的锚点高亮)。
    /// 由 <see cref="ViewModels.MainViewModel.CurrentFile"/> setter 维护;相似聚类面板的边框高亮绑定此属性,
    /// 这样点击相似项切换主图时,主缩略图列表的 <see cref="IsCurrent"/> 锚点保持不变。
    /// </summary>
    public bool IsCurrentImage
    {
        get => _isCurrentImage;
        set => this.RaiseAndSetIfChanged(ref _isCurrentImage, value);
    }

    /// <summary>
    /// EXIF 数据
    /// </summary>
    public ExifData? ExifData
    {
        get => _exifData;
        private set
        {
            var oldValue = _exifData;
            this.RaiseAndSetIfChanged(ref _exifData, value);
            if (!ReferenceEquals(oldValue, value))
            {
                Identity = value?.Identity;
                if (value != null) AdoptRating(value);
                this.RaisePropertyChanged(nameof(PhotoDate));
                this.RaisePropertyChanged(nameof(Rating));
                this.RaisePropertyChanged(nameof(RatingState));
                this.RaisePropertyChanged(nameof(RatingSources));
                this.RaisePropertyChanged(nameof(HasRatingConflict));
            }
        }
    }

    /// <summary>
    /// EXIF 是否正在加载
    /// </summary>
    public bool IsExifLoading
    {
        get => _isExifLoading;
        private set => this.RaiseAndSetIfChanged(ref _isExifLoading, value);
    }

    /// <summary>
    /// EXIF 是否已加载
    /// </summary>
    public bool IsExifLoaded
    {
        get => _isExifLoaded;
        private set => this.RaiseAndSetIfChanged(ref _isExifLoaded, value);
    }
    
    /// <summary>
    /// 缩略图是否正在加载
    /// </summary>
    public bool IsThumbnailLoading
    {
        get => _isThumbnailLoading;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isThumbnailLoading, value);
            this.RaisePropertyChanged(nameof(ShowThumbnailPlaceholder));
        }
    }

    /// <summary>
    /// 是否显示无缩略图占位符。
    /// </summary>
    public bool ShowThumbnailPlaceholder => Thumbnail == null && !IsThumbnailLoading;

    /// <summary>
    /// 所属同名合并组（<see cref="PhotoGroupMap"/> 构建时回填，未参与分组时为 null）。
    /// 组信息以该对象为唯一真源：显示名与星级冲突都从组计算。
    /// </summary>
    public PhotoGroup? Group
    {
        get => _group;
        internal set
        {
            if (ReferenceEquals(_group, value)) return;
            _group = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(DisplayName));
            this.RaisePropertyChanged(nameof(Rating));
            this.RaisePropertyChanged(nameof(RatingState));
            this.RaisePropertyChanged(nameof(HasRatingConflict));
        }
    }

    public string DisplayName => Group?.DisplayName ?? Name;

    /// <summary>
    /// 所属组的实际评分来源是否冲突，包含内嵌、已有 sidecar、协议源与已入库的数据库来源。
    /// </summary>
    public bool HasRatingConflict => Group?.HasRatingConflict ?? false;

    /// <summary>
    /// 列表项。缩略图缓存视图由 B2 <c>Core.Image</c> 的端口实现注入,领域实体只消费该视图。
    /// </summary>
    /// <param name="file">文件引用。</param>
    /// <param name="listThumbnails">列表缩略图端口;为 null 时本项不提供缩略图视图。</param>
    public ImageFile(IFileRef file, IListThumbnailAccess? listThumbnails = null)
    {
        File = file;
        _listThumbnails = listThumbnails;
    }

    /// <summary>
    /// 异步加载文件基本属性（大小、修改日期），避免在属性 getter 中同步阻塞。
    /// </summary>
    public Task LoadBasicPropertiesAsync(CancellationToken cancellationToken = default)
        => LoadBasicPropertiesAsync(cancellationToken, allowEnumeratedSnapshot: false);

    /// <summary>
    /// 加载基本属性；<paramref name="allowEnumeratedSnapshot"/> 为 true 时优先复用目录枚举携带的属性快照，
    /// 不再打开一次存储查询。显式刷新、评分写前校验等路径保持读盘。
    /// </summary>
    internal async Task LoadBasicPropertiesAsync(CancellationToken cancellationToken, bool allowEnumeratedSnapshot)
    {
        if (_basicPropsLoaded) return;
        var version = Volatile.Read(ref _metadataVersion);
        try
        {
            if (allowEnumeratedSnapshot && File.TryGetEnumeratedBasicProperties() is { } snapshot)
            {
                _modifiedDate = snapshot.DateModified;
                _fileSize = snapshot.Size;
                _basicPropsLoaded = true;
                return;
            }

            var props = await File.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // 期间已有刷新/评分写入接管：旧的属性读取不得覆盖新值。
            if (!IsCurrentMetadataVersion(version)) return;
            // 直接写入字段（不触发 RaisePropertyChanged），避免 1000+ 个 UiDispatcher.InvokeAsync。
            // 调用方在全部加载完成后统一在 UI 线程批量通知。
            _modifiedDate = props.DateModified;
            _fileSize = props.Size;
            _basicPropsLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load basic properties for {Name}", Name);
        }
    }

    internal async Task LoadCaptureDateAsync(CancellationToken cancellationToken)
    {
        if (IsExifLoaded || Volatile.Read(ref _captureDateBinary) != 0) return;
        int version = Volatile.Read(ref _metadataVersion);
        var date = await ExifLoader.LoadCaptureDateAsync(File, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsCurrentMetadataVersion(version))
            Volatile.Write(ref _captureDateBinary, date?.ToBinary() ?? 0);
    }

    /// <summary>
    /// 刷新磁盘元数据：基本属性、完整 EXIF、内嵌评分与已存在的 sidecar。
    /// 不依赖 <see cref="LoadBasicPropertiesAsync"/> 的 <c>_basicPropsLoaded</c> 与 <see cref="IsExifLoaded"/> 旧缓存短路；
    /// 读取期间旧 EXIF 继续展示，新数据就绪后一次替换，不会因刷新瞬时变成 0 星。
    /// 结果回写前校验元数据世代：期间被更新的一次刷新或评分写入取代时整批丢弃。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次结果已应用时为 true；被更新数据取代时为 false（不是失败）。</returns>
    /// <exception cref="StorageException">文件已不存在或元数据读取失败；旧数据保持不变。</exception>
    public async Task<bool> RefreshMetadataAsync(CancellationToken cancellationToken = default)
    {
        var version = Interlocked.Increment(ref _metadataVersion);
        BeginMetadataRead();
        try
        {
            var index = RatingSidecarIndex;
            long indexVersion = index?.Version ?? 0;
            var (properties, exifData) = await Task.Run(async () =>
            {
                var basic = await File.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!basic.Exists)
                    throw new StorageException(StorageError.ObjectGone, $"{Name} 已不存在");
                var exif = await ExifLoader.LoadExifDataAsync(
                    File, index, throwOnStorageFailure: true, cancellationToken).ConfigureAwait(false);
                if (exif == null)
                {
                    var (embedded, sources) = await RatingSourceReader.ReadAsync(
                        File, sidecarIndex: null, throwOnStorageFailure: true, cancellationToken).ConfigureAwait(false);
                    exif = new ExifData
                    {
                        FilePath = File.StorageId.Value,
                        EmbeddedRating = embedded,
                        RatingState = embedded.State,
                        Rating = embedded.ValueOrNull,
                        RatingSources = sources.ToList(),
                    };
                }
                return (basic, exif);
            }, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            void Apply()
            {
                _modifiedDate = properties.DateModified;
                _fileSize = properties.Size;
                _basicPropsLoaded = true;
                this.RaisePropertyChanged(nameof(ModifiedDate));
                this.RaisePropertyChanged(nameof(FileSize));
                this.RaisePropertyChanged(nameof(PhotoDate));
                ExifData = exifData;
                IsExifLoaded = true;
            }

            var applied = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool stale = false;
                await UiDispatcher.InvokeAsync(() =>
                {
                    if (!IsCurrentMetadataVersion(version)) return;
                    if (index != null && index.Version != indexVersion)
                    {
                        stale = true;
                        return;
                    }

                    applied = true;
                    Apply();
                });

                if (!stale) return applied;

                // 读取完成到回写之间来源集合又变化：只更新评分来源，保留其它 EXIF 字段。
                await RefreshExifRatingSourcesAsync(exifData, index, throwOnStorageFailure: true, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                indexVersion = index!.Version;
            }

            // 多次连续变化：以最后一次重读的磁盘真值完成唯一一次剩余回写。
            await UiDispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentMetadataVersion(version)) return;
                applied = true;
                Apply();
            });
            return applied;
        }
        finally
        {
            EndMetadataRead();
        }
    }

    /// <summary>记录一次元数据读取在途；多个读取重叠时最后结束的负责收起加载态。</summary>
    private void BeginMetadataRead()
    {
        Interlocked.Increment(ref _activeMetadataReads);
        IsExifLoading = true;
    }

    private void EndMetadataRead()
    {
        if (Interlocked.Decrement(ref _activeMetadataReads) <= 0) IsExifLoading = false;
    }

    private bool IsCurrentMetadataVersion(int version) => Volatile.Read(ref _metadataVersion) == version;

    /// <summary>
    /// 加载列表缩略图。列表停止时传入自己的会话令牌，与目录访问令牌一起协作取消在途读取，
    /// 不触碰共享解码调度器。
    /// </summary>
    /// <param name="cancellationToken">列表会话取消令牌；与 <see cref="FolderAccessToken"/> 链接。</param>
    public async Task LoadThumbnailAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, FolderAccessToken);
        var token = linked.Token;
        if (_listThumbnails == null || token.IsCancellationRequested || Thumbnail != null || IsThumbnailLoading) return;

        IsThumbnailLoading = true;
        try
        {
            // 在后台线程中生成缩略图：约 120 短边的列表用缩略图。
            var thumbnails = _listThumbnails;
            var bitmap = await Task.Run(() => thumbnails.LoadAsync(File, ListThumbnailShortSide, token), token);
            
            // 在UI线程中设置结果；取消后必须释放已解码的租约，不能直接跳过赋值。
            await UiDispatcher.InvokeAsync(() =>
            {
                if (bitmap == null) return;
                if (token.IsCancellationRequested) bitmap.Dispose();
                else Thumbnail = bitmap;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load thumbnail ({Name})", Name);
        }
        finally
        {
            IsThumbnailLoading = false;
        }
    }


    /// <summary>
    /// 异步加载 EXIF 数据。并发调用共享同一个加载 Task,避免后到的调用方拿到半成品的 null。
    /// </summary>
    public Task<ExifData?> LoadExifDataAsync()
    {
        if (IsExifLoaded || FolderAccessToken.IsCancellationRequested) return Task.FromResult(ExifData);

        lock (_exifLoadLock)
        {
            if (IsExifLoaded) return Task.FromResult(ExifData);
            if (_exifLoadTask != null) return _exifLoadTask;
            _exifLoadTask = LoadExifDataCoreAsync();
            return _exifLoadTask;
        }
    }

    private async Task<ExifData?> LoadExifDataCoreAsync()
    {
        var token = FolderAccessToken;
        var version = Volatile.Read(ref _metadataVersion);
        BeginMetadataRead();
        try
        {
            var index = RatingSidecarIndex;
            long indexVersion = index?.Version ?? 0;

            // 在后台线程中读取EXIF数据
            var exifData = await Task.Run(async () =>
            {
                try
                {
                    return await ExifLoader.LoadExifDataAsync(File, index,
                        throwOnStorageFailure: token.CanBeCanceled, token);
                }
                catch (Exception ex)
                {
                    Log.LogWarning(ex, "Failed to read EXIF data ({Name})", Name);
                    return null;
                }
            });

            bool applied = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // 读取期间来源集合变化：保留其它元数据，只按磁盘真值更新评分来源。
                if (exifData != null && index != null && index.Version != indexVersion)
                {
                    await RefreshExifRatingSourcesAsync(exifData, index, token.CanBeCanceled, token)
                        .ConfigureAwait(false);
                    indexVersion = index.Version;
                }

                bool stale = false;
                await UiDispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !IsCurrentMetadataVersion(version)) return;
                    if (exifData != null && index != null && index.Version != indexVersion)
                    {
                        stale = true;
                        return;
                    }

                    if (exifData != null) ExifData = exifData;
                    IsExifLoaded = true;
                    applied = true;
                });

                if (!stale) break;
            }

            if (!applied && !token.IsCancellationRequested && IsCurrentMetadataVersion(version))
            {
                if (exifData != null && index != null)
                {
                    await RefreshExifRatingSourcesAsync(exifData, index, token.CanBeCanceled, token)
                        .ConfigureAwait(false);
                }

                await UiDispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !IsCurrentMetadataVersion(version)) return;
                    if (exifData != null) ExifData = exifData;
                    IsExifLoaded = true;
                });
            }

            return IsCurrentMetadataVersion(version) ? ExifData : null;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load EXIF data ({Name})", Name);
            return null;
        }
        finally
        {
            EndMetadataRead();
            lock (_exifLoadLock)
            {
                _exifLoadTask = null;
            }
        }
    }

    /// <summary>
    /// 连续索引变化下的有界重试：每次读取前捕获版本，读取后版本变化则重试；
    /// 一旦发生过变化，重试结果也可能是失效后的残缺集合，最终改为逐文件读取磁盘真值。
    /// 返回值附带结果定格时观察到的索引版本，供调用方在写回前复核读取返回后的再次变化。
    /// </summary>
    private async Task<(XmpRatingSnapshot Embedded, IReadOnlyList<RatingSourceState> Sources, long IndexVersion)>
        ReadRatingSourcesWithIndexGuardAsync(
            RatingSidecarIndex? index,
            bool throwOnStorageFailure,
            CancellationToken cancellationToken)
    {
        bool sawChange = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            long version = index?.Version ?? 0;
            var result = await ExifLoader.LoadRatingSourcesAsync(
                File, index, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
            long finalVersion = index?.Version ?? 0;
            if (index == null || finalVersion == version)
            {
                // 索引从未变化时才可信；一旦变化过，重试结果也可能是失效/缺失后的残缺集合。
                if (!sawChange) return (result.Embedded, result.Sources, finalVersion);
                break;
            }

            sawChange = true;
            cancellationToken.ThrowIfCancellationRequested();
        }

        // 索引发生过变化，不再可信：逐文件核实来源真值。
        var fallback = await ExifLoader.LoadRatingSourcesAsync(
            File, sidecarIndex: null, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
        return (fallback.Embedded, fallback.Sources, index?.Version ?? 0);
    }

    /// <summary>保留完整 EXIF 的其余字段，只按当前磁盘真值覆盖评分来源。</summary>
    private async Task RefreshExifRatingSourcesAsync(
        ExifData exifData,
        RatingSidecarIndex? index,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        var (embedded, sources, _) = await ReadRatingSourcesWithIndexGuardAsync(
            index, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
        exifData.EmbeddedRating = embedded;
        exifData.RatingState = embedded.State;
        exifData.Rating = embedded.ValueOrNull;
        exifData.RatingSources = sources.ToList();
    }

    /// <summary>
    /// 仅加载星级信息（用于快速筛选，不加载其他 EXIF 数据）。
    /// 内嵌与已存在的 sidecar 各自作为独立来源读取；sidecar 不遮蔽内嵌。
    /// </summary>
    /// <param name="cancellationToken">取消令牌：打开被后发请求取代时停止读取，且不写入旧结果。</param>
    /// <param name="sidecarIndex">文件夹枚举得到的 sidecar 索引；避免逐个文件做目录查找。</param>
    public async Task LoadRatingOnlyAsync(
        CancellationToken cancellationToken = default,
        RatingSidecarIndex? sidecarIndex = null)
    {
        // 如果已经有完整的EXIF数据，直接返回
        if (IsExifLoaded && ExifData != null) return;

        // 如果正在加载完整EXIF数据，等待完成
        if (IsExifLoading) return;

        var version = Volatile.Read(ref _metadataVersion);
        var index = sidecarIndex ?? RatingSidecarIndex;
        try
        {
            var (embedded, sources, readIndexVersion) = await Task.Run(
                () => ReadRatingSourcesWithIndexGuardAsync(
                    index, FolderAccessToken.CanBeCanceled, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            // 读取期间已被取消：不写入本次会话的旧结果。
            cancellationToken.ThrowIfCancellationRequested();

            // 期间已有刷新或评分写入接管：旧的来源结果（含已删除的 sidecar）不得写回。
            if (!IsCurrentMetadataVersion(version)) return;

            // 写回临界区再复核 sidecar 索引版本：读取返回后又被外部推进时丢弃旧快照。
            // 只写字段而不触发 RaisePropertyChanged，调用方在全部加载完成后统一在 UI 线程批量通知。
            ApplyRatingSnapshotIfCurrent(embedded, sources, index, readIndexVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load rating ({Name})", Name);
        }
    }

    /// <summary>
    /// 列表后台首读：基本属性、拍摄时间与全部评分来源。一次打开即同时取得排序键与星级；
    /// 命中会话缓存时不再开流，未命中才在后台读取并回填缓存。
    /// </summary>
    /// <param name="cancellationToken">取消令牌：后发打开取代本次读取时停止并丢弃结果。</param>
    /// <param name="sidecarIndex">文件夹枚举得到的 sidecar 索引；为空时回退到对象上的索引或逐文件查找。</param>
    /// <param name="cache">会话级跨目录元数据缓存；为 null 时总是读盘。</param>
    internal async Task LoadSortAndRatingAsync(
        CancellationToken cancellationToken,
        RatingSidecarIndex? sidecarIndex,
        SessionMetadataCache? cache)
    {
        await LoadBasicPropertiesAsync(cancellationToken, allowEnumeratedSnapshot: true).ConfigureAwait(false);

        var index = sidecarIndex ?? RatingSidecarIndex;
        long indexVersion = index?.Version ?? 0;
        var version = Volatile.Read(ref _metadataVersion);

        // 完整 EXIF 已加载或正在加载时，评分与拍摄时间由那条流水线负责；正在加载则等它落地，
        // 以便本次批处理完成后能统一重排/重算计数，并且不重复开流。
        if (IsExifLoaded && ExifData != null)
        {
            await CacheLoadedExifSummaryAsync(index, cache, version, cancellationToken, waitForPending: false)
                .ConfigureAwait(false);
            return;
        }
        if (IsExifLoading)
        {
            await CacheLoadedExifSummaryAsync(index, cache, version, cancellationToken, waitForPending: true)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            if (cache != null && index != null &&
                FileSize is { } size && ModifiedDate is { } modified)
            {
                var cached = await cache.TryGetAsync(File, size, modified, index, cancellationToken)
                    .ConfigureAwait(false);
                if (cached is { } cachedSummary && index.Version == indexVersion)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentMetadataVersion(version)) return;
                    ApplySummary(cachedSummary);
                    return;
                }

                // 缓存查找期间索引变化：本次改为重新读盘，并从当前版本起算。
                if (index.Version != indexVersion) indexVersion = index.Version;
            }

            // sidecar 身份在读取前捕获：读取期间若被改写，旧大小/修改时间会让下一次复核自然失效。
            var sidecar = cache != null && index != null
                ? await CaptureSidecarAsync(index, cancellationToken).ConfigureAwait(false)
                : null;

            var summary = await ExifLoader.LoadSortAndRatingAsync(
                File,
                index,
                throwOnStorageFailure: FolderAccessToken.CanBeCanceled,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // 读取期间 sidecar 索引变化：有界重试并按磁盘真值更新来源；连续变化时兜底逐文件读取。
            // 过期摘要一律不写回会话缓存。
            bool sourcesStale = index != null && index.Version != indexVersion;
            if (sourcesStale)
            {
                var (embedded, sources, readVersion) = await ReadRatingSourcesWithIndexGuardAsync(
                    index, FolderAccessToken.CanBeCanceled, cancellationToken).ConfigureAwait(false);
                summary = summary with { Embedded = embedded, Sources = sources };
                indexVersion = readVersion;
                cancellationToken.ThrowIfCancellationRequested();
            }

            // 读取返回后、写回前索引再次推进：重读最新磁盘真值；连续变化时放弃旧快照。
            for (int attempt = 0; index != null && index.Version != indexVersion && attempt < 2; attempt++)
            {
                var (embedded, sources, readVersion) = await ReadRatingSourcesWithIndexGuardAsync(
                    index, FolderAccessToken.CanBeCanceled, cancellationToken).ConfigureAwait(false);
                summary = summary with { Embedded = embedded, Sources = sources };
                indexVersion = readVersion;
                sourcesStale = true;
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!IsRatingSnapshotCurrent(index, indexVersion)) return;

            if (!IsCurrentMetadataVersion(version)) return;

            ApplySummary(summary);

            if (!sourcesStale && cache != null && index != null &&
                FileSize is { } currentSize && ModifiedDate is { } currentModified)
            {
                // Store 前重新捕获 sidecar 并复核版本：读取期间新建/改写/删除来源时放弃缓存，
                // 避免把旧来源与新 sidecar revision 配对。
                var confirmedSidecar = await CaptureSidecarAsync(index, cancellationToken).ConfigureAwait(false);
                if (index.Version == indexVersion && confirmedSidecar == sidecar &&
                    (index.Find(Name) == null || confirmedSidecar != null))
                {
                    cache.Store(File, currentSize, currentModified, summary, confirmedSidecar);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load sort/rating metadata ({Name})", Name);
        }
    }

    /// <summary>
    /// 完整 EXIF 正在加载时等待其落地，并用已加载的摘要回填会话缓存（不再重复开流）。
    /// 只有完整 EXIF 成功加载且数据仍属于当前世代时才写入。
    /// </summary>
    private async Task CacheLoadedExifSummaryAsync(
        RatingSidecarIndex? index,
        SessionMetadataCache? cache,
        int version,
        CancellationToken cancellationToken,
        bool waitForPending)
    {
        // 索引版本在等待/读取前捕获；等待完整 EXIF 落地期间来源集合可能被新建 sidecar 改写。
        long indexVersion = index?.Version ?? 0;
        if (waitForPending)
        {
            Task<ExifData?>? pending;
            lock (_exifLoadLock) pending = _exifLoadTask;
            if (pending != null)
            {
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 完整 EXIF 读取失败：本文件保留既有状态，缓存也不写入不完整摘要。
                }
            }
        }

        if (cache == null || index == null || !IsExifLoaded || ExifData is not { } exif || Identity is null ||
            FileSize is not { } size || ModifiedDate is not { } modified ||
            !IsCurrentMetadataVersion(version))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var embedded = exif.EmbeddedRating ?? XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
        IReadOnlyList<RatingSourceState> sources = exif.RatingSources.Count > 0
            ? exif.RatingSources
            : [new RatingSourceState(XmpRatingSource.Embedded, File, embedded)];

        if (index.Version != indexVersion)
        {
            // 等待期间来源集合已变化：有界重试并按磁盘真值更新来源，旧来源集合不落地。
            var reread = await ReadRatingSourcesWithIndexGuardAsync(
                index, FolderAccessToken.CanBeCanceled, cancellationToken).ConfigureAwait(false);
            embedded = reread.Embedded;
            sources = reread.Sources;
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentMetadataVersion(version)) return;
            indexVersion = reread.IndexVersion;
        }

        var sidecar = await CaptureSidecarAsync(index, cancellationToken).ConfigureAwait(false);
        // CaptureSidecar 之后再次核对：期间第二次变化则放弃本次缓存写入。
        if (index.Version != indexVersion) return;
        if (index.Find(Name) != null && sidecar == null) return;

        cache.Store(
            File,
            size,
            modified,
            new PhotoSummaryMetadata(exif.DateTimeOriginal, embedded, sources, Identity),
            sidecar);
    }

    /// <summary>读取前捕获 sidecar 的大小与修改时间；不可得时返回 null（该结果不写缓存）。</summary>
    private async Task<CachedSidecar?> CaptureSidecarAsync(
        RatingSidecarIndex index,
        CancellationToken cancellationToken)
    {
        var sidecar = index.Find(Name);
        if (sidecar == null) return null;
        try
        {
            var properties = await sidecar.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            if (!properties.Exists) return null;
            return properties.Size is { } size
                ? new CachedSidecar(sidecar.StorageId, size, properties.DateModified)
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>静默写入合并读取结果；通知由调用方在批处理完成后统一触发。</summary>
    private void ApplySummary(PhotoSummaryMetadata summary)
    {
        Volatile.Write(ref _captureDateBinary, summary.CaptureDate?.ToBinary() ?? 0);
        if (summary.Identity is { } identity)
        {
            Identity = Identity is { HasValidCaptureIdentity: true } existing
                ? PhotoIdentityProbe.Enrich(existing, identity)
                : identity;
        }
        ApplyRatingCore(summary.Embedded, summary.Sources);
    }

    /// <summary>
    /// 强制重新加载 EXIF 数据
    /// </summary>
    public async Task ForceReloadExifDataAsync() => await RefreshMetadataAsync();

    /// <summary>
    /// 写入或补偿后用磁盘真值更新本文件的全部评分来源。
    /// 同时推进元数据世代：更早开始的在途 EXIF/来源读取完成后一律丢弃，不得覆盖或复活旧 sidecar。
    /// </summary>
    public void ApplyRatingSources(IReadOnlyList<RatingSourceState> sources)
    {
        ApplyRatingSourcesSilently(sources);
        NotifyRatingSourcesChanged();
    }

    internal void ApplyRatingSourcesSilently(IReadOnlyList<RatingSourceState> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        Interlocked.Increment(ref _metadataVersion);
        var embedded = sources.FirstOrDefault(source => source.Source == XmpRatingSource.Embedded)?.Snapshot
            ?? sources.FirstOrDefault(source => source.Source == XmpRatingSource.Protocol)?.Snapshot
            ?? XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
        ApplyRatingCore(embedded, sources);
    }

    /// <summary>
    /// 应用 <c>library.db</c> 的星级快照；null 表示该照片未入库或数据库关闭，绝不以 0 冒充。
    /// 只改数据库来源，不触碰磁盘/协议来源；调用方负责在成组更新后统一通知与刷新。
    /// </summary>
    /// <param name="snapshot">数据库来源快照；null 表示清除内存中的数据库来源。</param>
    /// <param name="notify">是否立即发布评分相关属性通知。</param>
    internal void ApplyDatabaseRating(XmpRatingSnapshot? snapshot, bool notify = true)
    {
        if (snapshot is { } value && value.Source != XmpRatingSource.Database)
            snapshot = value with { Source = XmpRatingSource.Database };

        if (_databaseRating == snapshot) return;
        _databaseRating = snapshot;
        if (!notify) return;

        this.RaisePropertyChanged(nameof(Rating));
        this.RaisePropertyChanged(nameof(RatingState));
        this.RaisePropertyChanged(nameof(RatingSources));
        this.RaisePropertyChanged(nameof(HasRatingConflict));
    }

    /// <summary>把写回/读取路径解析到的身份探针回填到对象，供后续数据库来源查询复用。</summary>
    internal void ApplyIdentityProbe(PhotoIdentityProbe identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Identity = identity;
        if (_exifData != null) _exifData.Identity = identity;
    }

    internal void NotifyRatingSourcesChanged()
    {
        this.RaisePropertyChanged(nameof(Rating));
        this.RaisePropertyChanged(nameof(RatingState));
        this.RaisePropertyChanged(nameof(RatingSources));
        this.RaisePropertyChanged(nameof(HasRatingConflict));
    }

    /// <summary>
    /// 仅更新当前对象的内存星级缓存（内嵌来源），避免在文件已写入后仍使用旧的运行期星级参与筛选。
    /// </summary>
    /// <param name="rating">新的星级：0~5；-1 表示拒绝。</param>
    public void UpdateCachedRating(int rating)
    {
        Interlocked.Increment(ref _metadataVersion);
        var snapshot = rating == -1
            ? new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Embedded)
            : new XmpRatingSnapshot(XmpRatingState.Rated, rating, XmpRatingSource.Embedded);
        ApplyRatingCore(snapshot, [new RatingSourceState(XmpRatingSource.Embedded, File, snapshot)]);
        this.RaisePropertyChanged(nameof(Rating));
        this.RaisePropertyChanged(nameof(RatingState));
        this.RaisePropertyChanged(nameof(RatingSources));
        this.RaisePropertyChanged(nameof(HasRatingConflict));
    }

    /// <summary>
    /// 清除 EXIF 数据；推进元数据世代，在途读取完成后不再写回。
    /// </summary>
    public void ClearExifData()
    {
        Interlocked.Increment(ref _metadataVersion);
        ExifData = null;
        IsExifLoaded = false;
        IsExifLoading = false;
        lock (_exifLoadLock)
        {
            _exifLoadTask = null;
        }
    }

    /// <summary>
    /// 星级（按 RATING-01 的展示口径：未分组时取本文件内嵌/协议值，分组时取组展示值；
    /// -1 表示已拒绝；缺失/无效/冲突按 0 呈现）。
    /// </summary>
    public int Rating => Group?.DisplayRatingSnapshot.NumericValue ?? _rating.NumericValue;

    /// <summary>内嵌/协议来源的完整状态；Missing 与 Rated 0 由此区分，不与数值混同。</summary>
    public XmpRatingState RatingState => Group?.DisplayRatingSnapshot.State ?? _rating.State;

    /// <summary>
    /// <c>library.db</c> 中按确定性拍摄身份关联的星级快照；未入库或数据库关闭时为 null。
    /// 与磁盘/协议来源相互独立，不覆盖 <see cref="RatingSources"/>。
    /// </summary>
    public XmpRatingSnapshot? DatabaseRating => _databaseRating;

    /// <summary>本文件内嵌或协议来源的快照（不含 sidecar 与数据库）。</summary>
    internal XmpRatingSnapshot EmbeddedRatingSnapshot => _rating;

    /// <summary>全部实际磁盘/协议评分来源（内嵌 + 已存在的 sidecar + 协议源），供详情按来源展示。</summary>
    public IReadOnlyList<RatingSourceState> RatingSources => _ratingSources;

    /// <summary>
    /// 拍摄身份探针：与排序/评分在同一批目录解析中得到；未读取时为 null。
    /// 拍摄墙钟只认 EXIF 或协议时间，缺失时仍可保留文件名与 L1 强键。
    /// </summary>
    public PhotoIdentityProbe? Identity { get; private set; }

    /// <summary>
    /// 文件夹枚举得到的 sidecar 索引；由 <see cref="ViewModels.Main.FolderLoadSession"/> 设置。
    /// 为 null 时读取才回退到逐文件查找同名 sidecar。
    /// </summary>
    public RatingSidecarIndex? RatingSidecarIndex { get; set; }

    /// <summary>
    /// 写回前复核评分来源快照：读取结果定格后 sidecar 索引又推进时，旧来源集合与当前状态不一致，直接丢弃。
    /// </summary>
    internal void ApplyRatingSnapshotIfCurrent(
        XmpRatingSnapshot embedded,
        IReadOnlyList<RatingSourceState> sources,
        RatingSidecarIndex? index,
        long readVersion)
    {
        if (!IsRatingSnapshotCurrent(index, readVersion)) return;
        ApplyRatingCore(embedded, sources);
    }

    private static bool IsRatingSnapshotCurrent(RatingSidecarIndex? index, long readVersion)
        => index is null || index.Version == readVersion;

    private void ApplyRatingCore(XmpRatingSnapshot embedded, IReadOnlyList<RatingSourceState> sources)
    {
        _rating = embedded;
        _ratingSources = sources;
        if (_exifData == null)
        {
            _exifData = new ExifData
            {
                FilePath = File.StorageId.Value,
            };
        }

        _exifData.EmbeddedRating = embedded;
        _exifData.RatingState = embedded.State;
        _exifData.Rating = embedded.ValueOrNull;
        _exifData.RatingSources = sources.ToList();
    }

    private void AdoptRating(ExifData data)
    {
        if (data.EmbeddedRating is { } embedded)
        {
            _rating = embedded;
            _ratingSources = data.RatingSources.Count > 0
                ? data.RatingSources
                : [new RatingSourceState(XmpRatingSource.Embedded, File, embedded)];
            return;
        }

        // 兼容只写了数值的旧路径：null 视为缺失，-1 视为拒绝。
        var snapshot = data.Rating switch
        {
            null => XmpRatingSnapshot.Missing(XmpRatingSource.Embedded),
            -1 => new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Embedded),
            var value => new XmpRatingSnapshot(XmpRatingState.Rated, value, XmpRatingSource.Embedded),
        };
        _rating = snapshot;
        _ratingSources = data.RatingSources.Count > 0
            ? data.RatingSources
            : [new RatingSourceState(XmpRatingSource.Embedded, File, snapshot)];
        data.EmbeddedRating = snapshot;
        data.RatingState = snapshot.State;
    }

    /// <summary>
    /// 抖动判定:null = 未判定(无 CV 缓存或解码失败,不挂徽标);true = 平移/旋转/强旋转抖动;false = 静止/纹理/混乱/弱信号。
    /// 由 <see cref="PhotoViewer.Core.AI.ShakeFlagService"/> 在文件夹加载完成与批量索引完成后回填。
    /// </summary>
    public bool? IsShake
    {
        get => _isShake;
        set => this.RaiseAndSetIfChanged(ref _isShake, value);
    }
}