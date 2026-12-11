using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.ViewModels.Tools;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Main;

public class MainViewModel : ViewModelBase, IDisposable
{
    public FolderViewModel FolderVM { get; }
    public FileViewModel FileVM { get; }
    public ControlViewModel ControlVM { get; }
    public SettingsViewModel Settings { get; }
    public ToolsViewModel Tools { get; }
    public RatingSourcesViewModel RatingSources { get; }
    public OpenRequestChannel OpenRequests { get; }
    /// <summary>外部打开协调器：唯一消费者顺序处理 <see cref="OpenRequests"/>，重复激活当前目标只前置窗口。</summary>
    public OpenCoordinator OpenCoordinator { get; }
    public IStorageAccessSessionFactory StorageAccess { get; }
    public RatingService Rating { get; } = new();

    private bool _disposed;
    private readonly object _shakeEvaluateLock = new();
    private CancellationTokenSource? _shakeEvaluateCts;
    private int _shakeEvaluationPending;
    private int _shakeEvaluationRunning;
    private readonly object _ratingRefreshLock = new();
    private readonly Dictionary<StorageItemId, long> _ratingRefreshVersions = new();
    private long _ratingRefreshSequence;
    private readonly object _databaseRatingGate = new();
    private readonly HashSet<StorageItemId> _databaseRatingQueried = new();
    private readonly Dictionary<StorageItemId, Task<bool>> _databaseRatingInFlight = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _databaseWriteGates = new(StringComparer.Ordinal);
    private CancellationTokenSource? _databaseRatingBackfillCts;
    private IDisposable? _ratingDatabaseSubscription;
    private long _databaseRatingGeneration;
    private bool _ratingDatabaseEnabled;

    public SettingsRepository SettingsRepository => Settings.Repository
        ?? throw new InvalidOperationException("当前设置未绑定持久化仓库");

    /// <summary>
    /// 星级写回文件失败时触发(UI 线程);界面据此给出可见提示,不呈现虚假成功(FILM-06)。
    /// 参数为原照片与本次请求的星级。
    /// </summary>
    public event Action<ImageFile, int>? RatingWriteFailed;

    /// <summary>
    /// 星级写回失败的详细事件（UI 线程）：携带本次结果、原因与是否 Partial，
    /// 不依赖可被后发请求清空的 <see cref="LastRatingWriteError"/>。
    /// 旧 <see cref="RatingWriteFailed"/> 保留兼容，新界面应优先订阅本事件。
    /// </summary>
    public event Action<RatingWriteFailure>? RatingWriteFailedDetailed;

    /// <summary>
    /// 星级写入成功但未改动原文件（只写星级数据库），或文件写入成功却未能同步数据库时触发的非阻塞提示；
    /// 由四端按 STATE-03 展示，不影响写入结果，也不替代 <see cref="RatingWriteFailedDetailed"/>。
    /// </summary>
    public event Action<string>? RatingNotice;

    /// <summary>
    /// 显式打开失败时触发(UI 线程);文案由共享层统一给出,界面据此显示 STATE-03 提示条(STATE-02)。
    /// 参数为完整的失败提示正文。
    /// </summary>
    public event Action<string>? OpenFailed;

    /// <summary>
    /// 显式打开（文件/文件夹/外部打开/拖入）开始时触发：主图回到适应态，不沿用上一批照片的倍率与对焦跟随（OPEN-05）。
    /// </summary>
    public event Action? FitToViewRequested;

    // 当前状态
    public ImageFile? LastFile;
    private ImageFile? _currentFile;

    /// <summary>
    /// 主缩略图列表的当前锚点(持有 <see cref="ImageFile.IsCurrent"/> 高亮的那一项)。
    /// 与 <see cref="CurrentFile"/> 通常一致;但 <see cref="SetCurrentImageKeepAnchor"/> 会让二者解耦,
    /// 这里独立记录,确保下一次正常切换能正确清掉旧锚点的高亮。
    /// </summary>
    private ImageFile? _currentAnchor;

    /// <summary>
    /// setter 内部抑制位:为 true 时,本次 <see cref="CurrentFile"/> 赋值仅更新主图状态(<see cref="ImageFile.IsCurrentImage"/>),
    /// 不更新主缩略图列表的锚点高亮(<see cref="ImageFile.IsCurrent"/>)。
    /// 由 <see cref="SetCurrentImageKeepAnchor"/> 一次性置位,用于相似聚类面板等"切主图但保留原锚点"的场景。
    /// </summary>
    private bool _suppressAnchorUpdate;

    public ImageFile? CurrentFile
    {
        get => _currentFile;
        set
        {
            if (value != _currentFile && FolderVM.IsFolderUnavailable)
            {
                if (value == null || !FolderVM.AllFiles.Contains(value)) return;
                var cached = BitmapLoader.TryAcquireOfflineImage(value.File);
                if (cached == null) return;
                cached.Release();
            }
            // 切图取证(常驻,一行):与展示会话的加载日志对表可还原错位/丢显事故
            Console.WriteLine($"CurrentFile => {(value?.Name ?? "null")}");
            if (_currentFile != null) _currentFile.IsCurrentImage = false;
            if (_currentFile != value) LastFile = _currentFile;
            this.RaiseAndSetIfChanged(ref _currentFile, value);

            if (!_suppressAnchorUpdate)
            {
                if (_currentAnchor != null && !ReferenceEquals(_currentAnchor, value))
                {
                    _currentAnchor.IsCurrent = false;
                }
                if (value != null) value.IsCurrent = true;
                _currentAnchor = value;
            }

            if (value != null)
            {
                value.IsCurrentImage = true;
                FileVM.ThumbnailList.PreloadNearbyFiles();
            }
        }
    }

    /// <summary>
    /// 切换主图但保留主缩略图列表的锚点高亮不变。
    /// 用于相似聚类面板的点击:用户从相似列表选一张时只想看新图,不希望主列表里原锚点跟着漂。
    /// </summary>
    /// <param name="file">要切换到的图片</param>
    public void SetCurrentImageKeepAnchor(ImageFile? file)
    {
        _suppressAnchorUpdate = true;
        try { CurrentFile = file; }
        finally { _suppressAnchorUpdate = false; }
    }

    /// <summary>建立共享业务 VM；生产壳在调用前完成设置仓库初始化。</summary>
    public MainViewModel(
        SettingsRepository? settingsRepository = null,
        IViewStateStore? viewState = null,
        OpenRequestChannel? openRequests = null,
        IStorageAccessSessionFactory? storageAccess = null)
    {
        Settings = new SettingsViewModel(
            settingsRepository ?? new SettingsRepository(
                new InMemorySettingsDocumentStore(),
                new DefaultPerformanceBudget(),
                OperatingSystem.IsMacOS() || OperatingSystem.IsIOS(),
                BitmapLoader.AutomaticCacheLimit),
            viewState);
        OpenRequests = openRequests ?? new OpenRequestChannel();
        StorageAccess = storageAccess ?? new LocalStorageAccessSessionFactory();
        Tools = new ToolsViewModel(this);
        // 创建子 ViewModel
        FolderVM = new FolderViewModel(this);
        ControlVM = new ControlViewModel(this);
        // 文件栏容器(必须在 FolderVM 之后,因为 FileVM 内部会订阅 FolderVM 事件)
        FileVM = new FileViewModel(this);
        RatingSources = new RatingSourcesViewModel(this);

        // 外部打开：界面就绪前的请求已在通道内排队，消费者从这里开始顺序处理。
        OpenCoordinator = new OpenCoordinator(this);

        // 监听布局模式变化
        Settings.WhenAnyValue(s => s.LayoutMode)
            .Subscribe(_ => UpdateLayoutFromSettings());

        // 当前图片切换、或 ExifData / EXIF 加载完成时，同步刷新工具状态。
        // 无 EXIF 的照片加载完成时 ExifData 仍为 null（值未变化），必须同时监听 IsExifLoaded 才能区分“加载中”和“无 EXIF”。
        this.WhenAnyValue(m => m.CurrentFile)
            .Select(file => file == null
                ? Observable.Return<ImageFile?>(null)
                : file.WhenAnyValue(f => f.ExifData, f => f.IsExifLoaded).Select(_ => file))
            .Switch()
            .Subscribe(_ => Tools.SyncCurrentFile(CurrentFile));

        // 文件夹加载完成后,按指纹批量评估抖动判定 — 数据来自 features.db 已有的 cv_grid + 尺寸,
        // 不触发任何图像解码或 ONNX 推理。未入库的文件 IsShake 保持 null(不挂徽标)。
        FolderVM.AllFilesChanged += TriggerShakeEvaluation;

        // 星级数据库开启时补齐数据库来源；关闭时绝不访问 library.db，并清掉内存中的旧快照。
        _ratingDatabaseEnabled = RatingDatabaseAvailable;
        _ratingDatabaseSubscription = Settings.WhenAnyValue(s => s.EnableRatingDatabase)
            .DistinctUntilChanged()
            .Subscribe(OnRatingDatabaseEnabledChanged);
        FolderVM.AllFilesChanged += OnAllFilesChangedForRatingDatabase;

        // AI 设置页清空特征数据库后,触发对当前文件列表的重新评估,徽标即时消失。
        ShakeFlagService.RecheckRequested += TriggerShakeEvaluation;
        // 批量入库与单图 CV 回写共用的特征写入通知：只作废受影响指纹并合并重判。
        ShakeFlagService.FingerprintRecheckRequested += OnFingerprintRecheckRequested;
    }

    private void OnFingerprintRecheckRequested(string fingerprint) => TriggerShakeEvaluation();

    /// <summary>
    /// 重新评估抖动徽标。写入事件可能密集到达：用 pending 标记合并为一次在途评估，
    /// 评估期间再次到达的通知只保证结束后再跑一轮，不堆积任务。
    /// </summary>
    private void TriggerShakeEvaluation()
    {
        // 特征写入事件来自后台线程；文件列表与 UI 状态只在 UI 线程读取。
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(TriggerShakeEvaluation);
            return;
        }

        Interlocked.Exchange(ref _shakeEvaluationPending, 1);
        if (Interlocked.CompareExchange(ref _shakeEvaluationRunning, 1, 0) != 0) return;
        _ = RunShakeEvaluationLoopAsync();
    }

    private async Task RunShakeEvaluationLoopAsync()
    {
        try
        {
            while (!_disposed && Interlocked.Exchange(ref _shakeEvaluationPending, 0) == 1)
            {
                CancellationToken token;
                lock (_shakeEvaluateLock)
                {
                    _shakeEvaluateCts?.Cancel();
                    _shakeEvaluateCts?.Dispose();
                    _shakeEvaluateCts = new CancellationTokenSource();
                    token = _shakeEvaluateCts.Token;
                }

                try
                {
                    var files = await UiDispatcher
                        .InvokeAsync(() => FolderVM.AllFiles.ToArray()).ConfigureAwait(false);
                    await ShakeFlagService.EvaluateAsync(files, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // 已被后发评估或视图模型释放取代。
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[Shake] evaluate failed: " + ex.Message);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _shakeEvaluationRunning, 0);
            if (!_disposed && Interlocked.Exchange(ref _shakeEvaluationPending, 0) == 1)
                TriggerShakeEvaluation();
        }
    }

    ////////////////
    /// 星级数据库
    ////////////////

    /// <summary>产品运行入口实际可用的星级数据库能力；设置关闭或策略未开放时一律走纯文件路径。</summary>
    private bool RatingDatabaseAvailable
        => FeatureExposurePolicy.IsRatingDatabaseAvailable && Settings.EnableRatingDatabase;

    private void OnRatingDatabaseEnabledChanged(bool enabled)
    {
        bool available = FeatureExposurePolicy.IsRatingDatabaseAvailable && enabled;
        if (_disposed || available == _ratingDatabaseEnabled) return;
        _ratingDatabaseEnabled = available;
        if (!available)
        {
            StopDatabaseRatingBackfill();
            _ = ClearDatabaseRatingsAsync();
            return;
        }

        // 由关变开：重新查询当前列表，库内已有记录才能成为实际来源。
        lock (_databaseRatingGate)
        {
            _databaseRatingQueried.Clear();
            _databaseRatingInFlight.Clear();
        }
        StartDatabaseRatingBackfill(FolderVM.AllFiles);
    }

    private void OnAllFilesChangedForRatingDatabase()
    {
        if (!RatingDatabaseAvailable) return;
        StartDatabaseRatingBackfill(FolderVM.AllFiles);
    }

    /// <summary>
    /// 启动一次数据库来源补齐：只读查询 <c>library.db</c>，未入库保持 null，绝不新建资产。
    /// 后发请求取代在途请求，切目录/关闭开关后的旧结果按代际丢弃。
    /// </summary>
    private void StartDatabaseRatingBackfill(IReadOnlyList<ImageFile> files)
    {
        if (_disposed || !RatingDatabaseAvailable || files.Count == 0) return;

        long generation;
        CancellationToken token;
        lock (_databaseRatingGate)
        {
            _databaseRatingBackfillCts?.Cancel();
            _databaseRatingBackfillCts?.Dispose();
            _databaseRatingBackfillCts = new CancellationTokenSource();
            token = _databaseRatingBackfillCts.Token;
            generation = ++_databaseRatingGeneration;

            var current = new HashSet<StorageItemId>(files.Select(file => file.File.StorageId));
            _databaseRatingQueried.RemoveWhere(id => !current.Contains(id));
            _databaseRatingInFlight.Clear();
        }

        var snapshot = files.ToArray();
        _ = Task.Run(() => BackfillDatabaseRatingsAsync(snapshot, generation, token), token);
    }

    private async Task BackfillDatabaseRatingsAsync(
        IReadOnlyList<ImageFile> files,
        long generation,
        CancellationToken token)
    {
        var changed = new List<ImageFile>();
        try
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (!IsDatabaseRatingGenerationCurrent(generation) || !RatingDatabaseAvailable) return;
                if (await EnsureDatabaseRatingCoreAsync(file, generation, token).ConfigureAwait(false))
                    changed.Add(file);
            }

            if (changed.Count == 0 || !IsDatabaseRatingGenerationCurrent(generation)) return;

            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed || !IsDatabaseRatingGenerationCurrent(generation) ||
                    !RatingDatabaseAvailable) return;
                foreach (var file in changed) file.NotifyRatingSourcesChanged();
                RefreshRatingDependentState();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.WriteLine("[Rating] 星级数据库补齐失败：" + exception.Message);
        }
    }

    /// <summary>
    /// 文件读取完成并拥有身份后补齐数据库来源。数据库关闭时立即返回，绝不触碰 <c>library.db</c>。
    /// 默认静默写入字段，由批量回调统一通知；当前图读取路径可直接要求通知。
    /// </summary>
    internal async Task EnsureDatabaseRatingAsync(
        ImageFile file,
        CancellationToken cancellationToken,
        bool notify = false)
    {
        if (_disposed || !RatingDatabaseAvailable) return;

        long generation;
        lock (_databaseRatingGate) generation = _databaseRatingGeneration;
        var changed = await EnsureDatabaseRatingCoreAsync(file, generation, cancellationToken)
            .ConfigureAwait(false);
        if (!changed || !notify || !IsDatabaseRatingGenerationCurrent(generation)) return;

        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || !IsDatabaseRatingGenerationCurrent(generation) ||
                !RatingDatabaseAvailable) return;
            file.NotifyRatingSourcesChanged();
            RefreshRatingDependentState();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 单文件查询：只在有有效拍摄身份时读取资产与星级记录；返回是否改变了内存快照。
    /// 同一文件的并发请求合流到同一条在途任务，仅在结果落地后才记为已查询，
    /// 避免调用方在后台补齐尚未写回内存时提前返回并读到空快照。
    /// </summary>
    private async Task<bool> EnsureDatabaseRatingCoreAsync(
        ImageFile file,
        long generation,
        CancellationToken cancellationToken)
    {
        if (!IsDatabaseRatingGenerationCurrent(generation) || !RatingDatabaseAvailable) return false;
        if (file.Identity is not { HasValidCaptureIdentity: true } identity)
        {
            lock (_databaseRatingGate) _databaseRatingQueried.Remove(file.File.StorageId);
            return false;
        }

        Task<bool> inFlight;
        var isOwner = false;
        lock (_databaseRatingGate)
        {
            if (_databaseRatingQueried.Contains(file.File.StorageId)) return false;
            if (!_databaseRatingInFlight.TryGetValue(file.File.StorageId, out inFlight!))
            {
                inFlight = QueryAndApplyDatabaseRatingAsync(file, identity, generation, cancellationToken);
                _databaseRatingInFlight[file.File.StorageId] = inFlight;
                isOwner = true;
            }
        }

        if (isOwner)
        {
            try
            {
                return await inFlight.ConfigureAwait(false);
            }
            finally
            {
                lock (_databaseRatingGate)
                {
                    if (_databaseRatingInFlight.TryGetValue(file.File.StorageId, out var current) &&
                        ReferenceEquals(current, inFlight))
                    {
                        _databaseRatingInFlight.Remove(file.File.StorageId);
                    }
                }
            }
        }

        try
        {
            return await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // 先前在途请求因旧代际取消：不让当前调用方误抛取消，若仍属有效代际可回退空结果。
            return false;
        }
    }

    private async Task<bool> QueryAndApplyDatabaseRatingAsync(
        ImageFile file,
        PhotoIdentityProbe identity,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await QueryDatabaseRatingAsync(identity, cancellationToken).ConfigureAwait(false);
            if (!IsDatabaseRatingGenerationCurrent(generation) || !RatingDatabaseAvailable)
                return false;

            if (file.DatabaseRating == snapshot)
            {
                lock (_databaseRatingGate)
                {
                    if (generation == _databaseRatingGeneration)
                        _databaseRatingQueried.Add(file.File.StorageId);
                }
                return false;
            }

            var applied = false;
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed || !IsDatabaseRatingGenerationCurrent(generation) ||
                    !RatingDatabaseAvailable) return;
                file.ApplyDatabaseRating(snapshot, notify: false);
                applied = true;
            }).ConfigureAwait(false);

            if (applied)
            {
                lock (_databaseRatingGate)
                {
                    if (generation == _databaseRatingGeneration)
                        _databaseRatingQueried.Add(file.File.StorageId);
                }
            }

            return applied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"[Rating] 读取星级数据库失败（{file.Name}）：{exception.Message}");
            return false;
        }
    }

    private static async Task<XmpRatingSnapshot?> QueryDatabaseRatingAsync(
        PhotoIdentityProbe identity,
        CancellationToken cancellationToken)
    {
        var match = await PhotoLibraryDatabase.FindAssetAsync(identity, cancellationToken).ConfigureAwait(false);
        if (match.Candidate?.AssetId is not { } assetId) return null;
        var record = await PhotoLibraryDatabase.GetRatingAsync(assetId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToDatabaseSnapshot(record);
    }

    private static XmpRatingSnapshot ToDatabaseSnapshot(PhotoRatingRecord record) => record.State switch
    {
        PhotoRatingState.Rated => new XmpRatingSnapshot(
            XmpRatingState.Rated, record.Value, XmpRatingSource.Database),
        PhotoRatingState.Rejected => new XmpRatingSnapshot(
            XmpRatingState.Rejected, -1, XmpRatingSource.Database),
        _ => XmpRatingSnapshot.Missing(XmpRatingSource.Database),
    };

    private bool IsDatabaseRatingGenerationCurrent(long generation)
    {
        lock (_databaseRatingGate) return generation == _databaseRatingGeneration;
    }

    private void StopDatabaseRatingBackfill()
    {
        lock (_databaseRatingGate)
        {
            _databaseRatingBackfillCts?.Cancel();
            _databaseRatingBackfillCts?.Dispose();
            _databaseRatingBackfillCts = null;
            _databaseRatingQueried.Clear();
            _databaseRatingInFlight.Clear();
            _databaseRatingGeneration++;
        }
    }

    private async Task ClearDatabaseRatingsAsync()
    {
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed || RatingDatabaseAvailable) return;
            foreach (var file in FolderVM.AllFiles)
            {
                if (file.DatabaseRating is null) continue;
                file.ApplyDatabaseRating(null, notify: false);
                file.NotifyRatingSourcesChanged();
            }

            RefreshRatingDependentState();
        }).ConfigureAwait(false);
    }

    private async Task RaiseRatingNoticeAsync(string message)
    {
        if (_disposed) return;
        await UiDispatcher.InvokeAsync(() => RatingNotice?.Invoke(message)).ConfigureAwait(false);
    }

    /// <summary>
    /// 结束主视图模型的生命周期：取消外部打开消费者、在途打开会话与后台补齐，归还存储访问租约并释放设置。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_ratingRefreshLock) _ratingRefreshVersions.Clear();
        lock (_databaseRatingGate)
        {
            _databaseRatingBackfillCts?.Cancel();
            _databaseRatingBackfillCts?.Dispose();
            _databaseRatingBackfillCts = null;
            _databaseRatingQueried.Clear();
            _databaseRatingInFlight.Clear();
            _databaseRatingGeneration++;
        }
        lock (_shakeEvaluateLock)
        {
            _shakeEvaluateCts?.Cancel();
            _shakeEvaluateCts?.Dispose();
            _shakeEvaluateCts = null;
        }
        _ratingDatabaseSubscription?.Dispose();
        _ratingDatabaseSubscription = null;
        ShakeFlagService.RecheckRequested -= TriggerShakeEvaluation;
        ShakeFlagService.FingerprintRecheckRequested -= OnFingerprintRecheckRequested;
        FolderVM.AllFilesChanged -= TriggerShakeEvaluation;
        FolderVM.AllFilesChanged -= OnAllFilesChangedForRatingDatabase;
        OpenCoordinator.Dispose();
#if PHOTOVIEWER_DINO
        // 相似面板先取消自己的在途统计/计算与提取,再让文件源释放会话;
        // 提取自己的存储访问租约由后台任务在收尾时归还,UI 线程不等它结束。
        FileVM.SimilarityPanel.Dispose();
#endif
        FileVM.ThumbnailList.Dispose();
        FolderVM.Dispose();
        RatingSources.Dispose();
        Settings.Dispose();
    }
    
    ////////////////
    /// 窗口与主图
    ////////////////
    
    #region Windows

    /// <summary>
    /// 打开设置窗口（桌面端）。窗口构建由平台窗口展示器完成。
    /// </summary>
    public void OpenSettingWindow() => NativeWindowPresenter.ShowSettingsWindow(Settings);

    /// <summary>
    /// 打开工具窗口（桌面端单例）。未打开时回到工具首页；已打开时只前置并保留当前页（TOOLS-01）。
    /// </summary>
    public void OpenToolsWindow()
    {
        if (!Tools.IsPresented)
            Tools.ShowList();
        NativeWindowPresenter.ShowOrActivateToolsWindow();
    }

    /// <summary>
    /// 控制栏 EXIF 整组入口：同一单例内明确进入 EXIF 详情，已打开其他工具页也切到 EXIF（TOOLBAR-06）。
    /// EXIF 不可用时由平台按 TOOLS-02 回退：分组列表回列表，常驻侧栏落默认可用页。
    /// </summary>
    public void OpenExifToolsWindow()
    {
        if (Tools.IsExifDetailEnabled)
            Tools.OpenExifDetail();
        else if (!Tools.IsPresented)
            Tools.ShowList();
        NativeWindowPresenter.ShowExifToolsWindow();
    }

    /// <summary>
    /// 请求主图回到适应态（OPEN-05）。由平台壳订阅 <see cref="FitToViewRequested"/> 后执行。
    /// </summary>
    public void RequestFitToView() => FitToViewRequested?.Invoke();

    /// <summary>
    /// 上报显式打开失败（STATE-02），由平台壳订阅 <see cref="OpenFailed"/> 后以 STATE-03 提示条呈现。
    /// </summary>
    /// <param name="message">完整的失败提示正文。</param>
    public void ReportOpenFailure(string message)
    {
        if (UiDispatcher.CheckAccess()) OpenFailed?.Invoke(message);
        else UiDispatcher.Post(() => OpenFailed?.Invoke(message));
    }

    #endregion
    
    
    ////////////////
    /// 整体布局
    ////////////////

    #region Layout
    
    // 实际使用的布局方向（考虑智能模式）
    private bool _isRowLayout = true;
    public bool IsRowLayout
    {
        get => _isRowLayout;
        private set => this.RaiseAndSetIfChanged(ref _isRowLayout, value);
    }

    // 屏幕方向状态
    private bool _isScreenLandscape = true;
    public bool IsScreenLandscape
    {
        get => _isScreenLandscape;
        set
        {
            var oldValue = _isScreenLandscape;
            this.RaiseAndSetIfChanged(ref _isScreenLandscape, value);
            
            // 只有当值真正发生变化时才更新布局
            if (oldValue != value)
            {
                UpdateLayoutFromSettings();
            }
        }
    }
    
    /// <summary>
    /// 根据设置和屏幕方向更新布局
    /// </summary>
    private void UpdateLayoutFromSettings()
    {
        bool newLayout = Settings.LayoutMode switch
        {
            LayoutMode.Col => false,
            LayoutMode.Row => true,
            LayoutMode.Phone or LayoutMode.Auto => !IsScreenLandscape,
            _ => true
        };

        if (IsRowLayout != newLayout)
        {
            IsRowLayout = newLayout;

            // 通知相关视图模型布局已变化
            ControlVM?.RaisePropertyChanged(nameof(ControlVM.IsRowLayout));
        }
    }

    /// <summary>
    /// 更新屏幕方向（由视图调用）
    /// </summary>
    public void UpdateScreenOrientation(double width, double height)
    {
        bool newIsLandscape = width > height;
        
        // 直接比较值是否变化，而不是依赖 RaiseAndSetIfChanged 的返回值
        if (IsScreenLandscape != newIsLandscape)
        {
            IsScreenLandscape = newIsLandscape;
            
            // 智能模式与手机形态都跟随屏幕方向变化
            if (Settings.LayoutMode is LayoutMode.Auto or LayoutMode.Phone)
            {
                UpdateLayoutFromSettings();
            }
        }
    }
    
    private bool _isAnalysisViewVisible = false;
    /// <summary>分析栏(细节预览 + DINO/CV 诊断合并)是否可见。菜单/快捷键(显示为"分析栏")控制此项。</summary>
    public bool IsAnalysisViewVisible
    {
        get => _isAnalysisViewVisible;
        set => this.RaiseAndSetIfChanged(ref _isAnalysisViewVisible, value);
    }

    private bool _isThumbnailViewVisible = true;
    public bool IsThumbnailViewVisible
    {
        get => _isThumbnailViewVisible;
        set => this.RaiseAndSetIfChanged(ref _isThumbnailViewVisible, value);
    }

    private bool _isControlViewVisible = true;
    public bool IsControlViewVisible
    {
        get => _isControlViewVisible;
        set => this.RaiseAndSetIfChanged(ref _isControlViewVisible, value);
    }

    /// <summary>切换分析栏可见性。绑定到菜单项与快捷键。</summary>
    public void ToggleAnalysisView()
    {
        IsAnalysisViewVisible = !IsAnalysisViewVisible;
    }

    public void ToggleThumbnailView()
    {
        IsThumbnailViewVisible = !IsThumbnailViewVisible;
    }

    public void ToggleControlView()
    {
        IsControlViewVisible = !IsControlViewVisible;
    }

    private bool _isExifViewVisible = true;
    /// <summary>手机形态的 EXIF 显隐（竖屏单独决定顶行 EXIF 块，横屏还要控制栏可见）；宽形态不读取。</summary>
    public bool IsExifViewVisible
    {
        get => _isExifViewVisible;
        set => this.RaiseAndSetIfChanged(ref _isExifViewVisible, value);
    }

    /// <summary>切换手机形态的 EXIF 显隐。</summary>
    public void ToggleExifView()
    {
        IsExifViewVisible = !IsExifViewVisible;
    }
    
    #endregion

    
    ////////////////
    /// 星级管理
    ////////////////
    
    #region Rating
    
    public string? LastRatingWriteError { get; private set; }
    public RatingWriteOutcome? LastRatingWriteOutcome { get; private set; }

    internal PhotoGroup GetRatingGroup(ImageFile file)
    {
        if (file.Group != null) return file.Group;
        var formats = Settings.FileFormats
            .Select(item => new PhotoFormatRule(item.Id, item.DisplayName, item.Extensions, item.IsEnabled))
            .ToArray();
        var policy = new SettingsRatingPolicySource(Settings);
        return PhotoGroupMap.Build(
                FolderVM.AllFiles,
                Settings.SameNameAsOnePhoto,
                formats,
                policy)
            .GroupFor(file)
            ?? PhotoGroupMap.Build(
                [file],
                false,
                formats,
                policy)
            .GroupFor(file)!;
    }

    public void ShowRatingSources(ImageFile file)
    {
        if (!FolderVM.IsFolderUnavailable) RatingSources.Show(file, GetRatingGroup(file));
    }

    /// <summary>
    /// 设置图片星级（兼容旧签名）。统一写入组内全部实际来源（各文件内嵌 + 已存在的同名 sidecar）。
    /// 只有整组写入/验证成功（或同值无需写入）才同步数据库；成功后不清空 EXIF。
    /// </summary>
    public Task SetRatingAsync(ImageFile? file, int rating) => SetRatingCoreAsync(file, rating);

    /// <summary>
    /// 设置图片星级并返回本次结果（供来源浮窗等调用方决定关闭/保留，避免共享 LastOutcome 竞态）。
    /// </summary>
    public Task<RatingWriteOutcome?> SetRatingWithResultAsync(ImageFile? file, int rating) =>
        SetRatingCoreAsync(file, rating);

    private async Task<RatingWriteOutcome?> SetRatingCoreAsync(ImageFile? file, int rating)
    {
        if (file == null) return null;
        if (FolderVM.IsFolderUnavailable || file.FolderAccessToken.IsCancellationRequested)
            return RatingWriteOutcome.Canceled;
        var ratingSw = Stopwatch.StartNew();
        Console.WriteLine($"[Rating] === BEGIN SetRating({file.Name}, {rating}) ===");
        LastRatingWriteError = null;
        LastRatingWriteOutcome = null;
        var persisted = false;
        PhotoGroup? group = null;
        long sequence = 0;
        try
        {
            group = GetRatingGroup(file);
            // 写入期间可能切换目录并重新命中会话缓存：先失效，写后按真值再失效一次。
            FolderVM.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
            lock (_ratingRefreshLock)
            {
                if (_disposed) return null;
                sequence = ++_ratingRefreshSequence;
                foreach (var member in group.Files) _ratingRefreshVersions[member.File.StorageId] = sequence;
            }
            var storageToken = file.FolderAccessToken;
            var origin = ResolveRatingOrigin(group);

            // 仅写数据库，或组内文件来源全部只读：绝不触碰磁盘原文件。
            if (RatingDatabaseAvailable &&
                (Settings.RatingDatabaseWriteMode == RatingDatabaseWriteMode.DatabaseOnly ||
                 group.IsReadOnlySourceGroup))
            {
                var databaseOnly = await SetRatingDatabaseOnlyAsync(
                    file, group, rating, sequence, origin, storageToken).ConfigureAwait(false);
                persisted = databaseOnly.Persisted;
                return databaseOnly.Outcome;
            }

            var result = await Rating.SetRatingAsync(group, rating, Settings.SafeSetRating,
                cancellationToken: storageToken);
            LastRatingWriteOutcome = result.Outcome;
            if (result.Outcome is RatingWriteOutcome.Superseded) return result.Outcome;

            if (result.IsApplied)
            {
                persisted = true;
                var databaseSynced = !RatingDatabaseAvailable;
                XmpRatingSnapshot? databaseSnapshot = null;
                string? databaseReason = null;
                if (RatingDatabaseAvailable)
                {
                    var (_, syncedSnapshot, syncedReason) = await WriteDatabaseRatingSerializedAsync(
                        group, rating, sequence, origin, storageToken, dropIfSuperseded: false).ConfigureAwait(false);
                    databaseSnapshot = syncedSnapshot;
                    databaseReason = syncedReason;
                    databaseSynced = databaseSnapshot is not null;
                }

                if (await PublishRatingsAsync(
                        group,
                        sequence,
                        result.VerifiedSources!,
                        databaseSnapshot,
                        RatingDatabaseAvailable && databaseSynced))
                {
                    _ = SyncRatingToDatabaseAsync(group.Representative, rating);
                }

                if (RatingDatabaseAvailable && !databaseSynced)
                {
                    await RaiseRatingNoticeAsync(
                        StatusMessages.RatingDatabaseSyncFailed(group.Representative.Name, databaseReason))
                        .ConfigureAwait(false);
                }

                return result.Outcome;
            }

            LastRatingWriteError = result.FailureReason;
            if (result.Outcome is RatingWriteOutcome.Canceled) return result.Outcome;

            // 文件格式不支持或无 canonical XMP 包：回退为仅写入星级数据库。
            var failureReason = result.FailureReason;
            if (RatingDatabaseAvailable && result.IsUnsupportedOnlyFailure)
            {
                var (fallbackOutcome, snapshot, reason) = await WriteDatabaseRatingSerializedAsync(
                    group, rating, sequence, origin, storageToken).ConfigureAwait(false);
                if (fallbackOutcome == RatingWriteOutcome.Superseded)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Superseded;
                    return RatingWriteOutcome.Superseded;
                }
                if (fallbackOutcome == RatingWriteOutcome.Canceled)
                {
                    LastRatingWriteOutcome = RatingWriteOutcome.Canceled;
                    return RatingWriteOutcome.Canceled;
                }
                if (snapshot is { } appliedSnapshot)
                {
                    persisted = true;
                    await PublishDatabaseRatingAsync(group, appliedSnapshot, sequence).ConfigureAwait(false);
                    LastRatingWriteOutcome = RatingWriteOutcome.Applied;
                    _ = SyncRatingToDatabaseAsync(group.Representative, rating);
                    await RaiseRatingNoticeAsync(Strings.Status.RatingFallbackToDatabaseOnly)
                        .ConfigureAwait(false);
                    return RatingWriteOutcome.Applied;
                }

                failureReason = CombineFailure(failureReason, reason ?? Strings.Reason.Unknown);
            }

            LastRatingWriteError = failureReason;
            if (!storageToken.IsCancellationRequested)
            {
                await UiDispatcher.InvokeAsync(FolderVM.CheckCurrentFolderAccessAsync).Unwrap().ConfigureAwait(false);
                if (!storageToken.IsCancellationRequested)
                    await RefreshRatingsFromDiskAsync(group, sequence, storageToken);
            }
            await ReportRatingFailureAsync(
                file, rating, result.Outcome, failureReason,
                result.Outcome == RatingWriteOutcome.Partial).ConfigureAwait(false);
            return result.Outcome;
        }
        catch (Exception ex)
        {
            LastRatingWriteError = StatusMessages.ReasonFor(ex);
            Console.WriteLine("Error setting rating for " + file.Name + ": " + ex);
            if (!persisted)
            {
                await ReportRatingFailureAsync(file, rating, null, LastRatingWriteError, isPartial: false)
                    .ConfigureAwait(false);
            }

            return null;
        }
        finally
        {
            if (group is not null && sequence != 0)
            {
                lock (_ratingRefreshLock)
                {
                    foreach (var member in group.Files)
                        if (_ratingRefreshVersions.TryGetValue(member.File.StorageId, out var current) && current == sequence)
                            _ratingRefreshVersions.Remove(member.File.StorageId);
                }
            }
            Console.WriteLine($"[Rating] === END SetRating({file.Name}): Total {ratingSw.ElapsedMilliseconds}ms ===");
        }
    }

    /// <summary>
    /// 仅写入星级数据库（仅写库模式，或组内文件来源全部只读）：不碰磁盘原文件。
    /// 同组写入串行并按请求代际执行 latest-wins，避免快速连按导致 SQLite 乱序覆盖；
    /// 身份不可识别/歧义时不写库，按原有失败通道报告具体原因。
    /// </summary>
    private async Task<(RatingWriteOutcome Outcome, bool Persisted)> SetRatingDatabaseOnlyAsync(
        ImageFile file,
        PhotoGroup group,
        int rating,
        long sequence,
        RatingOriginKind origin,
        CancellationToken storageToken)
    {
        var (outcome, snapshot, reason) = await WriteDatabaseRatingSerializedAsync(
            group, rating, sequence, origin, storageToken).ConfigureAwait(false);
        if (outcome is RatingWriteOutcome.Canceled or RatingWriteOutcome.Superseded)
        {
            LastRatingWriteOutcome = outcome;
            return (outcome, false);
        }

        if (snapshot is not { } appliedSnapshot)
        {
            LastRatingWriteOutcome = RatingWriteOutcome.RolledBack;
            LastRatingWriteError = reason;
            await ReportRatingFailureAsync(
                file, rating, RatingWriteOutcome.RolledBack, reason, isPartial: false).ConfigureAwait(false);
            return (RatingWriteOutcome.RolledBack, false);
        }

        await PublishDatabaseRatingAsync(group, appliedSnapshot, sequence).ConfigureAwait(false);
        LastRatingWriteOutcome = RatingWriteOutcome.Applied;
        _ = SyncRatingToDatabaseAsync(group.Representative, rating);
        await RaiseRatingNoticeAsync(Strings.Status.RatingSavedToDatabaseOnly).ConfigureAwait(false);
        return (RatingWriteOutcome.Applied, true);
    }

    /// <summary>同组串行写库：进入闸门后若已被更新的评分请求取代（且允许让位）则直接返回，绝不把旧值写进 library.db。</summary>
    private async Task<(RatingWriteOutcome Outcome, XmpRatingSnapshot? Snapshot, string? Reason)>
        WriteDatabaseRatingSerializedAsync(
            PhotoGroup group,
            int rating,
            long sequence,
            RatingOriginKind origin,
            CancellationToken storageToken,
            bool dropIfSuperseded = true)
    {
        var gate = _databaseWriteGates.GetOrAdd(group.Id, static _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(storageToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            return (RatingWriteOutcome.Canceled, null, null);
        }

        try
        {
            if (dropIfSuperseded && IsRatingRequestSuperseded(group, sequence))
                return (RatingWriteOutcome.Superseded, null, null);

            var (snapshot, reason) = await WriteDatabaseRatingAsync(group, rating, origin, storageToken)
                .ConfigureAwait(false);
            return (snapshot is not null ? RatingWriteOutcome.Applied : RatingWriteOutcome.RolledBack, snapshot, reason);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            return (RatingWriteOutcome.Canceled, null, null);
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsRatingRequestSuperseded(PhotoGroup group, long sequence)
    {
        lock (_ratingRefreshLock)
        {
            if (_disposed) return true;
            foreach (var member in group.Files)
            {
                if (!_ratingRefreshVersions.TryGetValue(member.File.StorageId, out var current) ||
                    current != sequence)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 解析组内有效身份并写入 <c>library.db</c>：无资产时创建，身份歧义/不可识别时不落库。
    /// 成功返回数据库来源快照；失败返回 null 与可读原因，绝不以 0 星冒充成功。
    /// </summary>
    private async Task<(XmpRatingSnapshot? Snapshot, string? Reason)> WriteDatabaseRatingAsync(
        PhotoGroup group,
        int rating,
        RatingOriginKind origin,
        CancellationToken storageToken)
    {
        var (probe, identityReason) = await ResolveGroupIdentityAsync(group, storageToken)
            .ConfigureAwait(false);
        if (probe is null) return (null, identityReason);

        PhotoAssetResolution resolution;
        try
        {
            resolution = await PhotoLibraryDatabase.ResolveAssetAsync(probe, storageToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (null, StatusMessages.ReasonFor(exception));
        }

        if (!resolution.HasAsset)
        {
            return (null, resolution.Kind == PhotoIdentityMatchKind.Ambiguous
                ? Strings.Reason.DatabaseAmbiguousMatch
                : Strings.Reason.DatabaseMissingPhotoInfo);
        }

        try
        {
            await PhotoLibraryDatabase
                .SetRatingAsync(resolution.AssetId!, rating, origin, cancellationToken: storageToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (null, StatusMessages.ReasonFor(exception));
        }

        lock (_databaseRatingGate)
        {
            foreach (var member in group.Files) _databaseRatingQueried.Add(member.File.StorageId);
        }

        var snapshot = rating < 0
            ? new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Database)
            : new XmpRatingSnapshot(XmpRatingState.Rated, rating, XmpRatingSource.Database);
        return (snapshot, null);
    }

    /// <summary>优先复用组内代表或伴侣已加载的身份；缺失时按代表优先顺序以单次头部读取补齐。</summary>
    private static async Task<(PhotoIdentityProbe? Probe, string? Reason)> ResolveGroupIdentityAsync(
        PhotoGroup group,
        CancellationToken storageToken)
    {
        if (group.Representative.Identity is { HasValidCaptureIdentity: true } representativeIdentity)
            return (representativeIdentity, null);

        foreach (var member in group.Files)
        {
            if (!ReferenceEquals(member, group.Representative) &&
                member.Identity is { HasValidCaptureIdentity: true } companionIdentity)
            {
                return (companionIdentity, null);
            }
        }

        string? lastError = null;
        var ordered = new List<ImageFile>(group.Files.Count) { group.Representative };
        foreach (var member in group.Files)
        {
            if (!ReferenceEquals(member, group.Representative)) ordered.Add(member);
        }

        foreach (var member in ordered)
        {
            try
            {
                var loaded = await ExifLoader
                    .LoadIdentityProbeAsync(member.File, storageToken)
                    .ConfigureAwait(false);
                if (loaded is { } value)
                {
                    member.ApplyIdentityProbe(value.Identity);
                    if (value.Identity.HasValidCaptureIdentity) return (value.Identity, null);
                }
            }
            catch (OperationCanceledException) when (storageToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                string reason = StatusMessages.ReasonFor(exception);
                if (reason == Strings.Reason.Unknown) reason = Strings.Reason.DatabaseMetadataReadFailed;
                lastError ??= reason;
            }
        }

        return (null, lastError ?? Strings.Reason.DatabaseMissingExifInfo);
    }

    private static RatingOriginKind ResolveRatingOrigin(PhotoGroup group) =>
        group.Files.Any(file => file.RatingSources.Any(source =>
            source.Source == XmpRatingSource.Protocol))
            ? RatingOriginKind.PtpRate
            : RatingOriginKind.Manual;

    private static string CombineFailure(string? first, string? second)
    {
        if (string.IsNullOrEmpty(first)) return second ?? string.Empty;
        if (string.IsNullOrEmpty(second)) return first;
        return $"{first}；{second}";
    }

    private async Task ReportRatingFailureAsync(
        ImageFile file,
        int rating,
        RatingWriteOutcome? outcome,
        string? reason,
        bool isPartial)
    {
        var failure = new RatingWriteFailure(file, rating, outcome, reason, isPartial);
        await UiDispatcher.InvokeAsync(() =>
        {
            RatingWriteFailed?.Invoke(file, rating);
            RatingWriteFailedDetailed?.Invoke(failure);
        }).ConfigureAwait(false);
    }

    private async Task RefreshRatingsFromDiskAsync(PhotoGroup group, long sequence, CancellationToken token)
    {
        Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings;
        try
        {
            readings = await Task.Run(async () =>
            {
                var values = new Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>>();
                foreach (var file in group.Files)
                {
                    var (_, sources) = await RatingSourceReader.ReadAsync(
                        file.File, sidecarIndex: null, throwOnStorageFailure: true, token).ConfigureAwait(false);
                    values.Add(file.File.StorageId, sources);
                }
                return values;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) when (StorageException.IsAvailabilityFailure(ex))
        {
            Console.WriteLine($"[Rating] 无法核对整组评分，保留最近一次快照：{ex.Message}");
            return;
        }
        await PublishRatingsAsync(group, sequence, readings);
    }

    private async Task<bool> PublishRatingsAsync(PhotoGroup group, long sequence,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings,
        XmpRatingSnapshot? databaseRating = null,
        bool applyDatabaseRating = false)
    {
        var published = false;
        await UiDispatcher.InvokeAsync(() =>
        {
            lock (_ratingRefreshLock)
            {
                if (_disposed || group.Files.Any(file => file.FolderAccessToken.IsCancellationRequested ||
                        !_ratingRefreshVersions.TryGetValue(file.File.StorageId, out var current) || current != sequence))
                    return;

                // Subscribers compute conflict from the whole group, so notify only after all members are staged.
                foreach (var file in group.Files)
                {
                    if (applyDatabaseRating) file.ApplyDatabaseRating(databaseRating, notify: false);
                    var sources = readings[file.File.StorageId];
                    file.ApplyRatingSourcesSilently(sources);
                    UpdateSidecarIndex(file, sources);
                }
                published = true;
            }

            if (applyDatabaseRating)
            {
                lock (_databaseRatingGate)
                {
                    foreach (var member in group.Files) _databaseRatingQueried.Add(member.File.StorageId);
                }
            }

            foreach (var file in group.Files) file.NotifyRatingSourcesChanged();
            // 写后真值已落地：失效组内全部文件的会话缓存，切回目录时不得命中写前摘要。
            FolderVM.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
            RefreshRatingDependentState();
        });

        if (published)
        {
            await InvalidateIoMetadataCacheAsync(group.Files, readings).ConfigureAwait(false);
        }

        return published;
    }

    /// <summary>
    /// 用写后重读的来源集合更新目录 sidecar 索引：存在 sidecar 时按 StorageId 注册，缺失时使对应照片条目失效。
    /// 索引只是读取优化，真正来源仍以磁盘为准。
    /// </summary>
    private void UpdateSidecarIndex(ImageFile file, IReadOnlyList<RatingSourceState> sources)
    {
        var index = file.RatingSidecarIndex ?? FolderVM.CurrentSidecarIndex;
        if (index == null) return;
        var sidecar = sources.FirstOrDefault(source => source.Source == XmpRatingSource.Sidecar)?.File;
        if (sidecar != null) index.Register(sidecar);
        else index.Invalidate(file.Name);
    }

    /// <summary>写后失效组内照片与其 sidecar 的 IO 元数据缓存；缓存不可用不回退评分结果。</summary>
    private static async Task InvalidateIoMetadataCacheAsync(
        IEnumerable<ImageFile> photos,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var photo in photos) ids.Add(photo.File.StorageId.Value);
        foreach (var sources in readings.Values)
        {
            foreach (var source in sources)
            {
                if (source.Source == XmpRatingSource.Sidecar) ids.Add(source.File.StorageId.Value);
            }
        }

        foreach (var id in ids)
        {
            try
            {
                await IoMetadataCacheDatabase.InvalidateStorageAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Rating] 失效 IO 元数据缓存失败（{id}）：{ex.Message}");
            }
        }
    }

    /// <summary>把数据库来源快照发布到组内全部成员（不改磁盘来源），并刷新筛选、控制栏与来源浮窗。</summary>
    private async Task<bool> PublishDatabaseRatingAsync(
        PhotoGroup group,
        XmpRatingSnapshot databaseRating,
        long sequence)
    {
        var published = false;
        await UiDispatcher.InvokeAsync(() =>
        {
            lock (_ratingRefreshLock)
            {
                if (_disposed || group.Files.Any(file => file.FolderAccessToken.IsCancellationRequested ||
                        !_ratingRefreshVersions.TryGetValue(file.File.StorageId, out var current) || current != sequence))
                    return;

                foreach (var file in group.Files) file.ApplyDatabaseRating(databaseRating, notify: false);
                published = true;
            }

            if (!published) return;
            lock (_databaseRatingGate)
            {
                foreach (var member in group.Files) _databaseRatingQueried.Add(member.File.StorageId);
            }

            foreach (var file in group.Files) file.NotifyRatingSourcesChanged();
            RefreshRatingDependentState();
        });
        return published;
    }

    private void RefreshRatingDependentState()
    {
        ControlVM.RaisePropertyChanged(nameof(ControlVM.CurrentExifData));
        FileVM.ThumbnailList.RefreshFilters(retainFile: CurrentFile);
    }

    /// <summary>
    /// 星级同步工具写入后刷新主屏：受影响组先失效会话缓存并重读磁盘真实来源（能立刻发现新建的
    /// <c>.xmp</c>）；星级库被修改时重查 <c>library.db</c>。全部结果在 UI 线程一次落位并通知，
    /// 刷新卡片、控制栏、冲突三角、来源浮窗与筛选计数。
    /// </summary>
    internal async Task RefreshAfterRatingSyncAsync(
        RatingSyncExecutionResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_disposed) return;

        var allFiles = FolderVM.AllFiles;
        if (allFiles.Count == 0) return;

        var affectedFileIds = new HashSet<string>(result.AffectedFileIds, StringComparer.Ordinal);
        bool currentFolderSidecarCreated = result.CreatedSidecarCount > 0
            && FolderVM.CurrentFolder is { } currentFolder
            && result.AffectedFolderIds.Contains(currentFolder.StorageId.Value, StringComparer.Ordinal);
        bool databaseModified = result.DatabaseModified && RatingDatabaseAvailable;

        var groups = new List<PhotoGroup>();
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var databaseFiles = new List<ImageFile>();
        foreach (var file in allFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.FolderAccessToken.IsCancellationRequested) continue;
            bool diskAffected = affectedFileIds.Contains(file.File.StorageId.Value)
                || currentFolderSidecarCreated;
            if (diskAffected)
            {
                var group = GetRatingGroup(file);
                if (groupIds.Add(group.Id)) groups.Add(group);

                if (RatingDatabaseAvailable) databaseFiles.Add(file);
            }
            else if (databaseModified && file.Identity is { HasValidCaptureIdentity: true })
            {
                databaseFiles.Add(file);
            }
        }

        var reloadFiles = new List<ImageFile>();
        var reloadIds = new HashSet<StorageItemId>();
        var databaseIds = new HashSet<StorageItemId>(databaseFiles.Select(file => file.File.StorageId));
        foreach (var group in groups)
        {
            foreach (var member in group.Files)
            {
                if (reloadIds.Add(member.File.StorageId)) reloadFiles.Add(member);
                if (RatingDatabaseAvailable && databaseIds.Add(member.File.StorageId))
                    databaseFiles.Add(member);
            }
        }

        var readings = new Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>>();
        if (reloadFiles.Count > 0)
        {
            FolderVM.InvalidateMetadataCache(reloadFiles.Select(file => file.File.StorageId));
            try
            {
                foreach (var file in reloadFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (_, sources) = await RatingSourceReader.ReadAsync(
                            file.File,
                            sidecarIndex: null,
                            throwOnStorageFailure: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    readings[file.File.StorageId] = sources;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (StorageException.IsAvailabilityFailure(exception))
            {
                Console.WriteLine("[Rating] 同步后重读评分来源失败，保留最近一次快照：" + exception.Message);
                return;
            }
        }

        if (databaseFiles.Count > 0 && RatingDatabaseAvailable)
        {
            long generation;
            lock (_databaseRatingGate)
            {
                foreach (var file in databaseFiles) _databaseRatingQueried.Remove(file.File.StorageId);
                generation = _databaseRatingGeneration;
            }

            foreach (var file in databaseFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await EnsureDatabaseRatingCoreAsync(file, generation, cancellationToken).ConfigureAwait(false);
            }
        }

        var notifyFiles = new List<ImageFile>();
        var notifyIds = new HashSet<StorageItemId>();
        foreach (var file in reloadFiles)
        {
            if (notifyIds.Add(file.File.StorageId)) notifyFiles.Add(file);
        }

        foreach (var file in databaseFiles)
        {
            if (notifyIds.Add(file.File.StorageId)) notifyFiles.Add(file);
        }

        if (notifyFiles.Count == 0) return;

        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            foreach (var file in reloadFiles)
            {
                if (!readings.TryGetValue(file.File.StorageId, out var sources)) continue;
                file.ApplyRatingSourcesSilently(sources);
                // 新建/替换/删除过 .xmp 后按重读真值更新共享索引，旧枚举状态不再残留。
                UpdateSidecarIndex(file, sources);
            }

            foreach (var file in notifyFiles) file.NotifyRatingSourcesChanged();
            RefreshRatingDependentState();
        }).ConfigureAwait(false);

        if (reloadFiles.Count > 0)
        {
            await InvalidateIoMetadataCacheAsync(reloadFiles, readings).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 用户写星级后顺手同步 photos.rating 副本(Plan-2-4)。
    /// 走代表文件的指纹,失败仅打日志,不影响主流程 — DB 缺写不影响产品体验,等下一次 indexer 跑也会补上。
    /// </summary>
    private static async Task SyncRatingToDatabaseAsync(ImageFile file, int rating)
    {
        try
        {
            // 指纹计算前捕获代际：清库后完成的计算不得把评分写回新库。
            long writeGeneration = PhotoDatabase.CaptureWriteGeneration();
            var exif = await file.LoadExifDataAsync().ConfigureAwait(false);
            var input = ExifFingerprintFactory.BuildInput(file.Name, exif, file.ModifiedDate?.UtcDateTime);
            if (input is null) return;
            var fp = PhotoFingerprint.Compute(input);
            await PhotoDatabase.UpdateRatingAsync(fp, rating, writeGeneration).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Rating] DB sync failed for {file.Name}: {ex.Message}");
        }
    }

    #endregion
}
