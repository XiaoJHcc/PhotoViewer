using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.Core.Library;

public partial class ImageFile : ReactiveObject
{
    private static readonly ILogger Log = AppLog.For<ImageFile>();

    /// <summary>列表用缩略图的目标短边像素值。</summary>
    private const int ListThumbnailShortSide = 120;

    private bool _isCurrent;
    private bool _isCurrentImage;

    private bool _isThumbnailLoading;
    private PhotoGroup? _group;
    private DateTimeOffset? _modifiedDate;
    private ulong? _fileSize;
    private bool _basicPropsLoaded;
    private bool? _isShake;
    private string? _shakeLabel;
    // 装箱后可空修订的读写整体原子，避免后台属性流水线与 UI 线程并发撕裂。
    private object? _observedContentRevisionBox;

    private readonly IListThumbnailAccess? _listThumbnails;

    public IFileRef File { get; private set; }

    /// <summary>最近一次读取/枚举基本属性时观察到的文件内容修订；未观察为 null。</summary>
    internal StorageRevision? ObservedContentRevision
        => Volatile.Read(ref _observedContentRevisionBox) is StorageRevision revision ? revision : null;

    internal void SetObservedContentRevision(StorageRevision? revision)
    {
        if (revision is { } value)
            Volatile.Write(ref _observedContentRevisionBox, value);
        else
            Volatile.Write(ref _observedContentRevisionBox, null);
    }

    /// <summary>
    /// 同目录刷新复用到新枚举的文件引用时更新底层引用（保持相同存储身份），
    /// 让本次枚举的修订快照与 SAF 投影不被丢弃。
    /// </summary>
    internal void UpdateFileReference(IFileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.StorageId != File.StorageId)
            throw new ArgumentException("文件引用必须保持相同存储身份。", nameof(file));
        File = file;
        if (file.TryGetEnumeratedBasicProperties() is { Exists: true } snapshot)
            SetObservedContentRevision(snapshot.Revision);
    }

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
            this.RaisePropertyChanged(nameof(FormatNames));
            this.RaisePropertyChanged(nameof(Rating));
            this.RaisePropertyChanged(nameof(RatingState));
            this.RaisePropertyChanged(nameof(HasRatingConflict));
        }
    }

    public string DisplayName => Group?.DisplayName ?? Name;

    /// <summary>去掉最后一个扩展名后的文件名主体（无扩展名或仅扩展名时回退原文件名，供 FILM-05 卡片展示）。</summary>
    public string FileStem
    {
        get
        {
            var stem = Path.GetFileNameWithoutExtension(Name);
            return string.IsNullOrEmpty(stem) ? Name : stem;
        }
    }

    /// <summary>
    /// 卡片格式标签所需的规范格式标题列表（全大写，按格式优先级排序并去重）。
    /// 有同名合并组时取组级格式集合；未参与分组时按自身扩展名从 <see cref="SettingsCatalog.FileFormats"/> 解析。
    /// </summary>
    public IReadOnlyList<string> FormatNames
    {
        get
        {
            if (Group != null) return Group.FormatNames;
            var ext = Path.GetExtension(Name);
            if (string.IsNullOrEmpty(ext)) return Array.Empty<string>();
            foreach (var format in SettingsCatalog.FileFormats)
            {
                if (format.Extensions.Any(item => string.Equals(item, ext, StringComparison.OrdinalIgnoreCase)))
                    return [format.DisplayName.ToUpperInvariant()];
            }
            return Array.Empty<string>();
        }
    }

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
        if (file.TryGetEnumeratedBasicProperties() is { Exists: true } snapshot)
            SetObservedContentRevision(snapshot.Revision);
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
                if (snapshot.Exists) SetObservedContentRevision(snapshot.Revision);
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
            if (props.Exists) SetObservedContentRevision(props.Revision);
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
    /// 拍摄身份探针：与排序/评分在同一批目录解析中得到；未读取时为 null。
    /// 拍摄墙钟只认 EXIF 或协议时间，缺失时仍可保留文件名与 L1 强键。
    /// </summary>
    public PhotoIdentityProbe? Identity { get; private set; }

    /// <summary>
    /// 抖动判定:null = 未判定(无 CV 缓存或解码失败,不挂徽标);true = 平移/旋转/强旋转抖动;false = 静止/纹理/混乱/弱信号。
    /// 由上层批量分析在文件夹加载完成与索引完成后回填。
    /// </summary>
    public bool? IsShake
    {
        get => _isShake;
        set => this.RaiseAndSetIfChanged(ref _isShake, value);
    }

    /// <summary>抖动判定标签（如「强旋转抖动」「旋转抖动」「平移抖动」）；仅 IsShake == true 时有值。</summary>
    public string? ShakeLabel
    {
        get => _shakeLabel;
        set => this.RaiseAndSetIfChanged(ref _shakeLabel, value);
    }
}
