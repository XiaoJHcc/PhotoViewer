using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 相似聚类面板的视图模型。
/// 仅当面板展开且文件栏可见时,才在 <see cref="IFilePaneHost.CurrentFile"/> 切换后异步调用
/// <see cref="SimilarityService"/> 计算相似项(切图不隐式推理,SCOPE-01),并暴露给
/// <c>SimilarityListView</c>;同时通过 <see cref="ThumbnailListViewModel"/> 的加载队列,
/// 触发相似项的缩略图加载。面板关闭时取消在途计算,重新展开后按当前图重算。
/// 面板由两组正交开关驱动:<see cref="HasItems"/> 控制列表/占位,
/// <see cref="ShowActionArea"/>(= <see cref="HasUnindexed"/> 或 <see cref="IsStateIndexing"/>) 控制按钮/进度条区域。
/// 批量索引的目录租赁、退后台取消、代际进度汇总与覆盖率统计由
/// <see cref="FolderFeatureIndexSession"/> 承担;本 VM 只绑定其状态并触发命令。
/// </summary>
public class SimilarityPanelViewModel : ReactiveObject, IDisposable
{
    private static readonly ILogger Log = AppLog.For<SimilarityPanelViewModel>();

    private readonly IFilePaneHost _host;
    private readonly ThumbnailListViewModel _thumbnailList;
    private readonly IFolderSource _folder;
    private readonly FolderFeatureIndexSession _session;

    private CancellationTokenSource? _computeCts;
    private bool _disposed;

    /// <summary>
    /// 一次性抑制位:由 <see cref="SelectItemCommand"/> 置位,
    /// 目的是让"点击相似项切换主图"这一动作不反过来刷新相似面板本身(避免锚点漂移)。
    /// 只对"由自身触发的那一次 <see cref="IFilePaneHost.CurrentFile"/> 变更"生效,随即复位。
    /// </summary>
    private bool _suppressNextRecompute;

    /// <summary>
    /// 当前相似列表的锚点文件(即"以谁为中心找相似")。
    /// 点击相似项切主图时锚点不变,仅在主缩略图列表正常切图时更新。
    /// </summary>
    private ImageFile? _anchorFile;

    /// <summary>面板是否展开且文件栏可见（面板真正可见的唯一判据；不可见时不触发任何隐式推理）。</summary>
    private bool IsPanelVisible => _host.Settings.SimilarityPanelExpanded && _host.IsThumbnailViewVisible;

    private IReadOnlyList<SimilarityItem> _similarItems = Array.Empty<SimilarityItem>();
    /// <summary>当前相似项列表(已按分数降序),绑定到 SimilarityListView 的 ItemsSource。</summary>
    public IReadOnlyList<SimilarityItem> SimilarItems
    {
        get => _similarItems;
        private set
        {
            this.RaiseAndSetIfChanged(ref _similarItems, value);
            this.RaisePropertyChanged(nameof(HasItems));
            this.RaisePropertyChanged(nameof(ShowFullPlaceholder));
            this.RaisePropertyChanged(nameof(ShowUnindexedPlaceholder));
            this.RaisePropertyChanged(nameof(ActionButtonText));
        }
    }

    /// <summary>是否有相似项(便于直接绑定 IsVisible)。</summary>
    public bool HasItems => _similarItems.Count > 0;

    /// <summary>当前布局是否为行布局(分栏位于上下,决定列表方向、对齐)。</summary>
    public bool IsRowLayout => _host.IsRowLayout;

    /// <summary>设置引用,供模板绑定 ShowRating 等。</summary>
    public SettingsViewModel Settings => _host.Settings;

    // ── 进度与覆盖度 ───────────────────────────────────────────────────────

    private bool _isStateIndexing;
    /// <summary>是否正在批量提取特征。</summary>
    public bool IsStateIndexing
    {
        get => _isStateIndexing;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isStateIndexing, value);
            this.RaisePropertyChanged(nameof(ShowActionArea));
            this.RaisePropertyChanged(nameof(ShowActionButton));
            this.RaisePropertyChanged(nameof(ShowActionAreaError));
        }
    }

    /// <summary>IndexTotal 为 0 时进度条显示不定态。</summary>
    public bool IsIndexTotalUnknown => _indexTotal == 0;

    private int _indexProgress;
    /// <summary>批量提取进度(已完成张数)。</summary>
    public int IndexProgress
    {
        get => _indexProgress;
        private set => this.RaiseAndSetIfChanged(ref _indexProgress, value);
    }

    private int _indexTotal;
    /// <summary>批量提取总张数。</summary>
    public int IndexTotal
    {
        get => _indexTotal;
        private set
        {
            this.RaiseAndSetIfChanged(ref _indexTotal, value);
            this.RaisePropertyChanged(nameof(IsIndexTotalUnknown));
        }
    }

    private int _unindexedCount;
    /// <summary>未计算特征的张数;= 0 表示当前文件夹全部已入库。</summary>
    public int UnindexedCount
    {
        get => _unindexedCount;
        private set
        {
            this.RaiseAndSetIfChanged(ref _unindexedCount, value);
            this.RaisePropertyChanged(nameof(HasUnindexed));
            this.RaisePropertyChanged(nameof(ShowActionArea));
            this.RaisePropertyChanged(nameof(ShowActionButton));
            this.RaisePropertyChanged(nameof(ShowActionAreaError));
            this.RaisePropertyChanged(nameof(ShowFullPlaceholder));
            this.RaisePropertyChanged(nameof(ShowUnindexedPlaceholder));
            this.RaisePropertyChanged(nameof(ActionButtonText));
        }
    }

    /// <summary>是否存在未提取特征的照片。</summary>
    public bool HasUnindexed => _unindexedCount > 0;

    /// <summary>是否显示底部按钮/进度条区域。</summary>
    public bool ShowActionArea => HasUnindexed || IsStateIndexing;

    /// <summary>按钮(非提取中时)是否可见。</summary>
    public bool ShowActionButton => HasUnindexed && !IsStateIndexing;

    /// <summary>按钮文案:已有列表则为"补齐全部",否则"提取全部"。</summary>
    public string ActionButtonText => HasItems ? Strings.Similarity.ActionFillAll : Strings.Similarity.ActionExtractAll;

    /// <summary>
    /// "无相似照片"占位:无列表项 且 无未提取(全部已入库的空结果)。
    /// 此时没有按钮区,占位文字居中显示。
    /// </summary>
    public bool ShowFullPlaceholder => !HasItems && !HasUnindexed;

    /// <summary>
    /// "尚未提取特征"占位:无列表项 且 存在未提取。
    /// 此时按钮区可见,占位文字与按钮共用 StackPanel 居中排布。
    /// </summary>
    public bool ShowUnindexedPlaceholder => !HasItems && HasUnindexed;

    private string? _indexError;
    /// <summary>
    /// 批量提取失败时的错误信息;空态与列表态共用同一份,不只在无相似项时赋值(SIM-10)。
    /// </summary>
    public string? IndexError
    {
        get => _indexError;
        private set
        {
            this.RaiseAndSetIfChanged(ref _indexError, value);
            this.RaisePropertyChanged(nameof(HasIndexError));
            this.RaisePropertyChanged(nameof(ShowActionAreaError));
        }
    }

    /// <summary>是否存在提取错误(便于绑定 IsVisible)。</summary>
    public bool HasIndexError => _indexError != null;

    /// <summary>
    /// 错误文案是否应显示在动作区:列表态(有相似项)与空态都可绑定,
    /// 让错误不再只挂在空态栈里(SIM-10)。
    /// </summary>
    public bool ShowActionAreaError => HasIndexError && ShowActionArea;

    // ── 构造 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 构造相似聚类面板视图模型。
    /// </summary>
    /// <param name="host">组合根端口：布局、设置、当前照片与存储访问工厂</param>
    /// <param name="thumbnailList">主缩略图列表 VM,候选池取自其 <see cref="ThumbnailListViewModel.FilteredFiles"/></param>
    /// <param name="folder">文件源端口,用于获取全文件夹列表与目录访问令牌</param>
    public SimilarityPanelViewModel(
        IFilePaneHost host,
        ThumbnailListViewModel thumbnailList,
        IFolderSource folder)
    {
        _host = host;
        _thumbnailList = thumbnailList;
        _folder = folder;
        _session = new FolderFeatureIndexSession(host.StorageAccess, () => _folder.AllFiles);
        _session.StateChanged += OnIndexStateChanged;
        _session.RunCompleted += OnIndexRunCompleted;

        _host.IsRowLayoutChanged
            .Subscribe(_ => this.RaisePropertyChanged(nameof(IsRowLayout)));

        // 切图只在面板展开且可见时重算;关闭状态下仅记住锚点,不触发任何解码或推理。
        _host.CurrentFileChanged
            .Subscribe(file =>
            {
                if (_suppressNextRecompute)
                {
                    _suppressNextRecompute = false;
                    return;
                }
                _anchorFile = file;
                if (IsPanelVisible) _ = RecomputeAsync(file);
            });

        // 候选池来自主缩略图列表的 FilteredFiles(已应用同名分组与筛选);
        // 列表整体替换时(开关分组、改筛选、切文件夹)同步重算,避免相似面板出现"被合并掉的伴侣文件"或"自身的另一格式"。
        // 使用 _anchorFile 而非 CurrentFile,避免用户从相似列表选中某项后改星级触发 FilteredFiles 重建时锚点漂移。
        _thumbnailList.FilterProjectionChanged += OnFilterProjectionChanged;

        // 设置变化（阈值 / 最多数量）即时重算当前列表。
        _host.Settings.WhenAnyValue(x => x.SimilarityThreshold, x => x.SimilarityMaxResults)
            .Skip(1)
            .Throttle(TimeSpan.FromMilliseconds(DesignTokens.MotionSimParamsThrottle))
            .ObserveOn(UiDispatcher.MainThreadScheduler)
            .Subscribe(tuple => { if (IsPanelVisible) _ = RecomputeAsync(_anchorFile); });

        // 面板展开/收起与文件栏显隐都由可见性变化统一处理(展开即按当前图重算并统计)。
        _host.Settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.SimilarityPanelExpanded))
                OnPanelVisibilityChanged();
        };

        _host.ThumbnailViewVisibilityChanged
            .Subscribe(_ => OnPanelVisibilityChanged());

        // 目录变化:先让在途统计失效(不得提交旧目录),面板可见时立刻重扫。
        _folder.AllFilesChanged += () =>
        {
            if (IsPanelVisible)
                _ = EvaluateUnindexedAsync(invalidate: true);
            else
                _session.InvalidateCoverage();
        };
    }

    private void OnFilterProjectionChanged()
    {
        if (IsPanelVisible) _ = RecomputeAsync(_anchorFile);
    }

    /// <summary>
    /// 释放:只取消在途相似度计算与批量提取,不阻塞 UI 线程等任务结束。
    /// 在途提取的收尾(归还存储租约、已入库部分保留)由批处理会话自己完成。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _thumbnailList.FilterProjectionChanged -= OnFilterProjectionChanged;

        _computeCts?.Cancel();
        _computeCts = null;
        _session.Dispose();
    }

    // ── 公共命令 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 选中相似项(命令绑定),切换主视图当前图片但保留主缩略图列表的锚点高亮。
    /// 同时抑制本次 <see cref="IFilePaneHost.CurrentFile"/> 变更对相似面板的反向刷新,
    /// 保持原锚点对应的相似列表不被重排,避免操作混乱。
    /// </summary>
    /// <param name="item">被点击的相似项</param>
    public void SelectItemCommand(SimilarityItem item)
    {
        if (item?.File == null) return;
        if (ReferenceEquals(item.File, _host.CurrentFile)) return;

        _suppressNextRecompute = true;
        _host.SetCurrentImageKeepAnchor(item.File);
    }

    /// <summary>面板展开时按当前图重算，并重新核对可能在面板关闭期间变化的特征覆盖度。</summary>
    public void OnPanelOpened()
    {
        if (_disposed || !IsPanelVisible) return;

        _anchorFile = _host.CurrentFile;
        _ = EvaluateUnindexedAsync(invalidate: true);
        _ = RecomputeAsync(_anchorFile);
    }

    /// <summary>
    /// 面板可见性变化:展开且文件栏可见时按当前图重算;否则取消在途计算,后续切图不再触发推理。
    /// </summary>
    private void OnPanelVisibilityChanged()
    {
        if (IsPanelVisible)
            OnPanelOpened();
        else
            CancelPendingCompute();
    }

    /// <summary>取消在途相似度计算(面板关闭或文件栏隐藏)。</summary>
    private void CancelPendingCompute()
    {
        _computeCts?.Cancel();
        _computeCts = null;
    }

    /// <summary>
    /// 触发全文件夹批量特征提取("提取全部" / "补齐全部" 按钮)。
    /// 目录租赁、退后台取消与进度汇总由批处理会话承担。
    /// </summary>
    public void StartIndexingCommand()
    {
        if (IsStateIndexing || _folder.IsFolderUnavailable) return;
        _session.TryStart(_folder.AllFiles, _folder.CurrentFolder, _folder.FolderAccessToken);
    }

    // ── 批处理会话投影 ──────────────────────────────────────────────────────

    /// <summary>批处理会话状态提交（UI 线程）：把运行态、进度、错误与覆盖率映射到绑定字段。</summary>
    private void OnIndexStateChanged()
    {
        if (_disposed) return;
        IsStateIndexing = _session.IsRunning;
        IndexProgress = _session.Completed;
        IndexTotal = _session.Total;
        UnindexedCount = _session.UnindexedCount;
        IndexError = _session.Error;
    }

    /// <summary>一轮提取收尾（UI 线程）：面板可见时按最新覆盖度重算展示。</summary>
    private void OnIndexRunCompleted()
    {
        if (_disposed) return;
        if (IsPanelVisible) _ = RecomputeAsync(_anchorFile);
    }

    private Task EvaluateUnindexedAsync(bool invalidate = false)
    {
        if (_disposed || _folder.IsFolderUnavailable) return Task.CompletedTask;
        return _session.RefreshCoverageAsync(_folder.FolderAccessToken, invalidate);
    }

    // ── 相似度计算 ──────────────────────────────────────────────────────────

    /// <summary>
    /// 重新计算当前图片的相似项(旧计算取消);只在面板可见、应用在前台且处于 UI 线程时发起(SCOPE-01/SIM-06)。
    /// </summary>
    private async Task RecomputeAsync(ImageFile? current)
    {
        if (_disposed) return;

        _computeCts?.Cancel();
        if (_folder.IsFolderUnavailable || !IsPanelVisible || !BatchAnalysisContext.IsApplicationActive) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_folder.FolderAccessToken);
        _computeCts = cts;
        var token = cts.Token;

        if (current == null)
        {
            UpdateOnUi(Array.Empty<SimilarityItem>(), token);
            return;
        }

        var pool = _thumbnailList.FilteredFiles;
        try
        {
            var results = await SimilarityService.FindSimilarAsync(
                    current,
                    pool,
                    threshold: _host.Settings.SimilarityThreshold,
                    maxResults: _host.Settings.SimilarityMaxResults,
                    ct: token)
                .ConfigureAwait(false);

            if (token.IsCancellationRequested) return;

            UpdateOnUi(results, token);
        }
        catch (OperationCanceledException)
        {
            // 已被新的计算覆盖,忽略
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "相似度计算失败");
        }
    }

    /// <summary>
    /// 在 UI 线程提交计算结果,并触发缩略图加载。
    /// </summary>
    private void UpdateOnUi(IReadOnlyList<SimilarityItem> results, CancellationToken token)
    {
        UiDispatcher.Post(() =>
        {
            if (_disposed || token.IsCancellationRequested) return;
            SimilarItems = results;

            foreach (var item in results)
            {
                _thumbnailList.QueueThumbnailLoad(item.File, priority: true);
            }
        });
    }
}
