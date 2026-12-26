using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.ViewModels.Tools;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Main;

public class MainViewModel : ViewModelBase, IDisposable,
    IFilePaneHost, IToolsHost, IFolderHost,
    IRatingGroupSource, IRatingSourceContext, IRatingSettings, IRatingProjectionSink
{
    private static readonly ILogger Log = AppLog.For<MainViewModel>();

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

    private bool _disposed;
    private const int ShakeEvaluationCoalesceMs = 250;
    private readonly object _shakeEvaluateLock = new();
    private CancellationTokenSource? _shakeEvaluateCts;
    private bool _shakeEvaluationPending;
    private bool _shakeEvaluationImmediate;
    private bool _shakeEvaluationRunning;
    private IDisposable? _ratingDatabaseSubscription;
    private readonly SettingsRatingPolicySource _ratingPolicy;

    public SettingsRepository SettingsRepository => Settings.Repository
        ?? throw new InvalidOperationException("当前设置未绑定持久化仓库");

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
            // 切图取证(常驻,一行):与展示会话的加载日志对表可还原错位/丢显事故；不记录可识别文件名
            Log.LogDebug("CurrentFile changed: hasFile={HasFile}", value != null);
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
                PerformanceBudget.Current,
                OperatingSystem.IsMacOS() || OperatingSystem.IsIOS(),
                BitmapLoader.AutomaticCacheLimit),
            viewState);
        OpenRequests = openRequests ?? new OpenRequestChannel();
        // APP-05：访问会话工厂由装配显式注入，缺项立即失败而不是静默换成通用本地实现。
        ArgumentNullException.ThrowIfNull(storageAccess);
        StorageAccess = storageAccess;
        AppBootstrap.RegisterStorageAccessSessionFactory(storageAccess);
        Tools = new ToolsViewModel(this);
        // 创建子 ViewModel
        FolderVM = new FolderViewModel(this);
        ControlVM = new ControlViewModel(this);
        // 文件栏容器(必须在 FolderVM 之后,因为 FileVM 内部会订阅 FolderVM 事件)
        FileVM = new FileViewModel(this, FolderVM);
        RatingSources = new RatingSourcesViewModel(this);
        _ratingPolicy = new SettingsRatingPolicySource(Settings);
        RatingCoordinator = new PhotoRatingCoordinator(this, this, this, this);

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
        _ratingDatabaseSubscription = Settings.WhenAnyValue(s => s.EnableRatingDatabase)
            .DistinctUntilChanged()
            .Subscribe(enabled => RatingCoordinator.SetDatabaseEnabled(enabled));
        FolderVM.AllFilesChanged += OnAllFilesChangedForRating;

        // AI 设置页清空特征数据库后,触发对当前文件列表的重新评估,徽标即时消失。
        ShakeFlagService.RecheckRequested += TriggerShakeEvaluation;
        // 批量入库与单图 CV 回写共用的特征写入通知：只作废受影响指纹并合并重判。
        ShakeFlagService.FingerprintRecheckRequested += OnFingerprintRecheckRequested;
        Settings.PresentationChanged += OnSettingsPresentationChanged;
    }

    private void OnFingerprintRecheckRequested(string fingerprint) => TriggerShakeEvaluation(coalesce: true);

    private void OnSettingsPresentationChanged(SettingsChangeImpact impact)
    {
        if ((impact & SettingsChangeImpact.Localization) != 0) TriggerShakeEvaluation();
    }

    /// <summary>文件列表替换后重排星级数据库来源补齐（后发请求取代在途请求）。</summary>
    private void OnAllFilesChangedForRating() => RatingCoordinator.OnFileListChanged();

    /// <summary>
    /// 重新评估抖动徽标。目录切换与清库通知立即评估；批量特征写入通知先进入短合并窗口，
    /// 把密集写入合并为每 250ms 最多一轮，评估期间到达的通知只保证结束后再跑一轮。
    /// </summary>
    private void TriggerShakeEvaluation() => TriggerShakeEvaluation(coalesce: false);

    private void TriggerShakeEvaluation(bool coalesce)
    {
        // 特征写入事件来自后台线程；文件列表与 UI 状态只在 UI 线程读取。
        if (!UiDispatcher.CheckAccess())
        {
            UiDispatcher.Post(() => TriggerShakeEvaluation(coalesce));
            return;
        }

        if (_disposed) return;

        lock (_shakeEvaluateLock)
        {
            if (_disposed) return;
            _shakeEvaluationPending = true;
            if (!coalesce) _shakeEvaluationImmediate = true;
            if (_shakeEvaluationRunning)
            {
                // 立即触发（切目录 / 清库）打断合并等待或在途评估，下一轮立刻开始。
                if (!coalesce) _shakeEvaluateCts?.Cancel();
                return;
            }
            _shakeEvaluationRunning = true;
        }
        _ = RunShakeEvaluationLoopAsync();
    }

    private async Task RunShakeEvaluationLoopAsync()
    {
        try
        {
            while (!_disposed)
            {
                CancellationToken token;
                bool immediate;
                lock (_shakeEvaluateLock)
                {
                    if (_disposed || !_shakeEvaluationPending) break;
                    _shakeEvaluationPending = false;
                    immediate = _shakeEvaluationImmediate;
                    _shakeEvaluationImmediate = false;
                    _shakeEvaluateCts?.Cancel();
                    _shakeEvaluateCts?.Dispose();
                    _shakeEvaluateCts = new CancellationTokenSource();
                    token = _shakeEvaluateCts.Token;
                }

                try
                {
                    if (!immediate)
                        await Task.Delay(ShakeEvaluationCoalesceMs, token).ConfigureAwait(false);
                    var files = await UiDispatcher
                        .InvokeAsync(() => FolderVM.AllFiles.ToArray()).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    await ShakeFlagService.EvaluateAsync(files, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // 已被后发评估或视图模型释放取代。
                }
                catch (Exception ex)
                {
                    Log.LogWarning(ex, "[Shake] evaluate failed");
                }
            }
        }
        finally
        {
            bool restart;
            lock (_shakeEvaluateLock)
            {
                _shakeEvaluationRunning = false;
                restart = !_disposed && _shakeEvaluationPending;
                if (restart) _shakeEvaluationRunning = true;
            }
            if (restart) _ = RunShakeEvaluationLoopAsync();
        }
    }

    /// <summary>
    /// 结束主视图模型的生命周期：取消外部打开消费者、在途打开会话与后台补齐，归还存储访问租约并释放设置。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
        Settings.PresentationChanged -= OnSettingsPresentationChanged;
        FolderVM.AllFilesChanged -= TriggerShakeEvaluation;
        FolderVM.AllFilesChanged -= OnAllFilesChangedForRating;
        RatingCoordinator.Dispose();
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

    /// <summary>全来源评分协调器（B2）：事务、请求取代、库写闸、来源补齐与写后刷新的唯一状态机。</summary>
    public PhotoRatingCoordinator RatingCoordinator { get; }

    /// <summary>最近一次评分写回的错误原因；新的请求开始时清空。</summary>
    public string? LastRatingWriteError => RatingCoordinator.LastRatingWriteError;

    /// <summary>最近一次评分写回的结果；新的请求开始时清空。</summary>
    public RatingWriteOutcome? LastRatingWriteOutcome => RatingCoordinator.LastRatingWriteOutcome;

    /// <summary>
    /// 星级写回文件失败时触发(UI 线程);界面据此给出可见提示,不呈现虚假成功(FILM-06)。
    /// 参数为原照片与本次请求的星级。
    /// </summary>
    public event Action<ImageFile, int>? RatingWriteFailed
    {
        add => RatingCoordinator.RatingWriteFailed += value;
        remove => RatingCoordinator.RatingWriteFailed -= value;
    }

    /// <summary>
    /// 星级写回失败的详细事件（UI 线程）：携带本次结果、原因与是否 Partial，
    /// 不依赖可被后发请求清空的 <see cref="LastRatingWriteError"/>。
    /// 旧 <see cref="RatingWriteFailed"/> 保留兼容，新界面应优先订阅本事件。
    /// </summary>
    public event Action<RatingWriteFailure>? RatingWriteFailedDetailed
    {
        add => RatingCoordinator.RatingWriteFailedDetailed += value;
        remove => RatingCoordinator.RatingWriteFailedDetailed -= value;
    }

    /// <summary>
    /// 星级写入成功但未改动原文件（只写星级数据库），或文件写入成功却未能同步数据库时触发的非阻塞提示；
    /// 由四端按 STATE-03 展示，不影响写入结果，也不替代 <see cref="RatingWriteFailedDetailed"/>。
    /// </summary>
    public event Action<string>? RatingNotice
    {
        add => RatingCoordinator.RatingNotice += value;
        remove => RatingCoordinator.RatingNotice -= value;
    }

    /// <summary>按当前设置解析照片所属的评分组（同名合并在内）。</summary>
    internal PhotoGroup GetRatingGroup(ImageFile file) => RatingCoordinator.ResolveGroup(file);

    public void ShowRatingSources(ImageFile file)
    {
        if (!FolderVM.IsFolderUnavailable) RatingSources.Show(file, GetRatingGroup(file));
    }

    /// <summary>
    /// 设置图片星级（兼容旧签名）。统一写入组内全部实际来源（各文件内嵌 + 已存在的同名 sidecar）。
    /// </summary>
    public Task SetRatingAsync(ImageFile? file, int rating) => RatingCoordinator.SetRatingAsync(file, rating);

    /// <summary>设置图片星级并返回本次结果（供来源浮窗等调用方决定关闭/保留）。</summary>
    public Task<RatingWriteOutcome?> SetRatingWithResultAsync(ImageFile? file, int rating) =>
        RatingCoordinator.SetRatingAsync(file, rating);

    /// <summary>文件读取完成并拥有身份后补齐数据库来源（数据库关闭时立即返回）。</summary>
    internal Task EnsureDatabaseRatingAsync(
        ImageFile file, CancellationToken cancellationToken, bool notify = false)
        => RatingCoordinator.EnsureDatabaseRatingAsync(file, cancellationToken, notify);

    #endregion

    ////////////////
    /// 组合根端口
    ////////////////

    #region CompositionPorts

    IObservable<bool> IFilePaneHost.IsRowLayoutChanged
        => this.WhenAnyValue(model => model.IsRowLayout);

    IObservable<ImageFile?> IFilePaneHost.CurrentFileChanged
        => this.WhenAnyValue(model => model.CurrentFile);

    IObservable<bool> IFilePaneHost.ThumbnailViewVisibilityChanged
        => this.WhenAnyValue(model => model.IsThumbnailViewVisible);

    bool IFilePaneHost.IsRowLayout => IsRowLayout;

    bool IFilePaneHost.IsThumbnailViewVisible => IsThumbnailViewVisible;

    bool IFilePaneHost.IsAnalysisViewVisible => IsAnalysisViewVisible;

    void IFilePaneHost.SetCurrentImageKeepAnchor(ImageFile? file) => SetCurrentImageKeepAnchor(file);

    IObservable<ImageFile?> IToolsHost.CurrentFileChanged
        => this.WhenAnyValue(model => model.CurrentFile);

    bool IToolsHost.SafeSetRating => Settings.SafeSetRating;

    IFolderRef? IToolsHost.CurrentFolder => FolderVM.CurrentFolder;

    Task IToolsHost.RefreshAfterRatingSyncAsync(RatingSyncExecutionResult result)
        => RatingCoordinator.RefreshAfterRatingSyncAsync(result);

    void IFolderHost.ReportOpenFailure(string message) => ReportOpenFailure(message);

    void IFolderHost.RequestFitToView() => RequestFitToView();

    Task IFolderHost.EnsureDatabaseRatingAsync(
        ImageFile file, CancellationToken cancellationToken, bool notify)
        => EnsureDatabaseRatingAsync(file, cancellationToken, notify);

    PhotoListProjectionResult IFolderHost.ProjectFiles(IReadOnlyList<ImageFile> files)
    {
        var filter = FileVM.FilterBar;
        return PhotoListProjection.Project(
            files,
            Settings,
            filter.SelectedRatingFilters,
            filter.SortMode,
            filter.SortOrder);
    }

    void IFolderHost.PrefetchAroundCurrent() => FileVM.ThumbnailList.TriggerPrefetchAroundCurrent();

    IReadOnlyList<ImageFile> IFolderHost.VisibleWindowAround(ImageFile? file)
        => FileVM.ThumbnailList.VisibleWindowAround(file);

    void IFolderHost.RefreshCurrentFileMetadata()
    {
        ControlVM.RaisePropertyChanged(nameof(ControlVM.CurrentExifData));
        ControlVM.RaisePropertyChanged(nameof(ControlVM.StarOpacity));
    }

    void IFolderHost.OnFolderBecameUnavailable()
    {
        RatingSources.Close();
        Tools.Deactivate();
    }

    IReadOnlyList<ImageFile> IRatingGroupSource.Files => FolderVM.AllFiles;

    bool IRatingGroupSource.SameNameAsOnePhoto => Settings.SameNameAsOnePhoto;

    IReadOnlyList<PhotoFormatRule> IRatingGroupSource.Formats
        => Settings.FileFormats
            .Select(item => new PhotoFormatRule(item.Id, item.DisplayName, item.Extensions, item.IsEnabled))
            .ToArray();

    IRatingPolicySource IRatingGroupSource.Policy => _ratingPolicy;

    bool IRatingSourceContext.IsSourceUnavailable => FolderVM.IsFolderUnavailable;

    IFolderRef? IRatingSourceContext.CurrentFolder => FolderVM.CurrentFolder;

    RatingSidecarIndex? IRatingSourceContext.SidecarIndex => FolderVM.CurrentSidecarIndex;

    void IRatingSourceContext.InvalidateMetadataCache(IEnumerable<StorageItemId> ids)
        => FolderVM.InvalidateMetadataCache(ids);

    Task IRatingSourceContext.CheckCurrentFolderAccessAsync()
        => FolderVM.CheckCurrentFolderAccessAsync();

    bool IRatingSettings.SafeSetRating => Settings.SafeSetRating;

    bool IRatingSettings.DatabaseEnabled => Settings.EnableRatingDatabase;

    RatingDatabaseWriteMode IRatingSettings.DatabaseWriteMode => Settings.RatingDatabaseWriteMode;

    void IRatingProjectionSink.RefreshRatingProjection()
    {
        ControlVM.RaisePropertyChanged(nameof(ControlVM.CurrentExifData));
        FileVM.ThumbnailList.RefreshFilters(retainFile: CurrentFile);
    }

    #endregion
}
