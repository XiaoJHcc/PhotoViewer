using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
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
    private readonly object _ratingRefreshLock = new();
    private readonly Dictionary<StorageItemId, long> _ratingRefreshVersions = new();
    private long _ratingRefreshSequence;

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

        // AI 设置页清空特征数据库后,触发对当前文件列表的重新评估,徽标即时消失。
        ShakeFlagService.RecheckRequested += TriggerShakeEvaluation;
    }

    /// <summary>
    /// 重新评估抖动徽标。后发请求取代在途评估:先取消并释放旧令牌源,再以新令牌启动,
    /// 旧评估静默退出,不会把过期结果写回正在展示的文件。
    /// </summary>
    private void TriggerShakeEvaluation()
    {
        CancellationToken token;
        lock (_shakeEvaluateLock)
        {
            _shakeEvaluateCts?.Cancel();
            _shakeEvaluateCts?.Dispose();
            _shakeEvaluateCts = new CancellationTokenSource();
            token = _shakeEvaluateCts.Token;
        }

        _ = EvaluateShakeFlagsAsync(token);
    }

    private async Task EvaluateShakeFlagsAsync(CancellationToken token)
    {
        try
        {
            await ShakeFlagService.EvaluateAsync(FolderVM.AllFiles, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 已被后发评估或视图模型释放取代。
        }
    }

    /// <summary>
    /// 结束主视图模型的生命周期：取消外部打开消费者、在途打开会话与后台补齐，归还存储访问租约并释放设置。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_ratingRefreshLock) _ratingRefreshVersions.Clear();
        lock (_shakeEvaluateLock)
        {
            _shakeEvaluateCts?.Cancel();
            _shakeEvaluateCts?.Dispose();
            _shakeEvaluateCts = null;
        }
        ShakeFlagService.RecheckRequested -= TriggerShakeEvaluation;
        FolderVM.AllFilesChanged -= TriggerShakeEvaluation;
        OpenCoordinator.Dispose();
#if PHOTOVIEWER_DINO
        // 相似面板先取消自己的在途统计/计算与提取,再让文件源释放会话;
        // 提取自己的存储访问租约由后台任务在收尾时归还,UI 线程不等它结束。
        FileVM.SimilarityPanel.Dispose();
#endif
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
        NativeWindowPresenter.ShowOrActivateToolsWindow(Tools);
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
        NativeWindowPresenter.ShowExifToolsWindow(Tools);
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
        return PhotoGroupMap.Build(FolderVM.AllFiles, Settings.SameNameAsOnePhoto, formats).GroupFor(file)
            ?? PhotoGroupMap.Build([file], false, formats).GroupFor(file)!;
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
            var result = await Rating.SetRatingAsync(group, rating, Settings.SafeSetRating,
                cancellationToken: storageToken);
            LastRatingWriteOutcome = result.Outcome;
            if (result.Outcome is RatingWriteOutcome.Superseded) return result.Outcome;

            if (result.IsApplied)
            {
                persisted = true;
                if (await PublishRatingsAsync(group, sequence, result.VerifiedSources!))
                    _ = SyncRatingToDatabaseAsync(group.Representative, rating);
                return result.Outcome;
            }

            LastRatingWriteError = result.FailureReason;
            if (result.Outcome is RatingWriteOutcome.Canceled) return result.Outcome;
            if (!storageToken.IsCancellationRequested)
            {
                await UiDispatcher.InvokeAsync(FolderVM.CheckCurrentFolderAccessAsync).Unwrap().ConfigureAwait(false);
                if (!storageToken.IsCancellationRequested)
                    await RefreshRatingsFromDiskAsync(group, sequence, storageToken);
            }
            var failure = new RatingWriteFailure(
                file,
                rating,
                result.Outcome,
                result.FailureReason,
                result.Outcome == RatingWriteOutcome.Partial);
            await UiDispatcher.InvokeAsync(() =>
            {
                RatingWriteFailed?.Invoke(file, rating);
                RatingWriteFailedDetailed?.Invoke(failure);
            });
            return result.Outcome;
        }
        catch (Exception ex)
        {
            LastRatingWriteError = StatusMessages.ReasonFor(ex);
            Console.WriteLine("Error setting rating for " + file.Name + ": " + ex);
            if (!persisted)
            {
                var failure = new RatingWriteFailure(file, rating, null, LastRatingWriteError, IsPartial: false);
                await UiDispatcher.InvokeAsync(() =>
                {
                    RatingWriteFailed?.Invoke(file, rating);
                    RatingWriteFailedDetailed?.Invoke(failure);
                });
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
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>> readings)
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
                    file.RatingSidecarIndex = null;
                    file.ApplyRatingSourcesSilently(readings[file.File.StorageId]);
                }
                published = true;
            }

            foreach (var file in group.Files) file.NotifyRatingSourcesChanged();
            // 写后真值已落地：失效组内全部文件的会话缓存，切回目录时不得命中写前摘要。
            FolderVM.InvalidateMetadataCache(group.Files.Select(member => member.File.StorageId));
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
    /// 用户写星级后顺手同步 photos.rating 副本(Plan-2-4)。
    /// 走代表文件的指纹,失败仅打日志,不影响主流程 — DB 缺写不影响产品体验,等下一次 indexer 跑也会补上。
    /// </summary>
    private static async Task SyncRatingToDatabaseAsync(ImageFile file, int rating)
    {
        try
        {
            var exif = await file.LoadExifDataAsync().ConfigureAwait(false);
            var input = PhotoFingerprint.BuildInput(file.Name, exif, file.ModifiedDate?.UtcDateTime);
            if (!input.CaptureTime.HasValue) return;
            var fp = PhotoFingerprint.Compute(input);
            await PhotoDatabase.UpdateRatingAsync(fp, rating).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Rating] DB sync failed for {file.Name}: {ex.Message}");
        }
    }

    #endregion
}
