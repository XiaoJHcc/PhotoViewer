using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Tools;

/// <summary>
/// 「星级同步」工具页 ViewModel：维护目录作用域、后台扫描矩阵、纯内存 Dry-Run 计划、
/// 过滤与显式执行，并在执行后刷新主屏与重扫真实状态。仅通过 <see cref="RatingSyncExecutor"/>
/// 写入用户勾选的目标列，不在 UI 线程做任何重计算。
/// </summary>
public sealed class RatingSyncViewModel : ViewModelBase, IDisposable
{
    private readonly IToolsHost _host;
    private readonly object _initGate = new();
    private readonly object _folderGate = new();
    private readonly object _scanGate = new();
    private readonly object _executeGate = new();
    private readonly List<IFolderRef> _folders = [];
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _executeCts;
    private bool _initialized;
    private bool _disposed;

    private IReadOnlyList<RatingSyncScope> _scopes = Array.Empty<RatingSyncScope>();
    private RatingSyncWorkspace? _workspace;
    private RatingSyncPlan? _plan;
    private IReadOnlyList<RatingSyncColumn> _visibleColumns = Array.Empty<RatingSyncColumn>();
    private IReadOnlyList<RatingSyncRow> _filteredRows = Array.Empty<RatingSyncRow>();
    private string? _standardColumnId;
    private IReadOnlySet<string> _targetColumnIds = new HashSet<string>(StringComparer.Ordinal);
    private RatingSyncConflictPolicy _conflictPolicy = RatingSyncConflictPolicy.FillMissingOnly;
    private bool _allowCreateSidecar;
    private RatingSyncRowFilter _rowFilter = RatingSyncRowFilter.All;
    private bool _isScanning;
    private bool _isExecuting;
    private double _progressFraction;
    private string _progressText = string.Empty;
    private string _summaryText = string.Empty;
    private string? _lastResultText;
    private string? _errorMessage;

    /// <summary>整体状态（矩阵、计划、过滤、进度或结果）完成一次重算后触发，供原生视图单次刷新。</summary>
    public event Action? StateChanged;

    public RatingSyncViewModel(IToolsHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public IReadOnlyList<RatingSyncScope> Scopes
    {
        get => _scopes;
        private set => this.RaiseAndSetIfChanged(ref _scopes, value);
    }

    public RatingSyncWorkspace? Workspace
    {
        get => _workspace;
        private set => this.RaiseAndSetIfChanged(ref _workspace, value);
    }

    public RatingSyncPlan? Plan
    {
        get => _plan;
        private set => this.RaiseAndSetIfChanged(ref _plan, value);
    }

    public IReadOnlyList<RatingSyncColumn> VisibleColumns
    {
        get => _visibleColumns;
        private set => this.RaiseAndSetIfChanged(ref _visibleColumns, value);
    }

    public IReadOnlyList<RatingSyncRow> FilteredRows
    {
        get => _filteredRows;
        private set => this.RaiseAndSetIfChanged(ref _filteredRows, value);
    }

    /// <summary>标准列；空表示尚未选定或当前工作区已无该列。</summary>
    public string? StandardColumnId
    {
        get => _standardColumnId;
        private set => this.RaiseAndSetIfChanged(ref _standardColumnId, value);
    }

    /// <summary>已勾选的目标列（不含标准列与只读列）。</summary>
    public IReadOnlySet<string> TargetColumnIds
    {
        get => _targetColumnIds;
        private set => this.RaiseAndSetIfChanged(ref _targetColumnIds, value);
    }

    public RatingSyncConflictPolicy ConflictPolicy
    {
        get => _conflictPolicy;
        set
        {
            if (_conflictPolicy == value) return;
            this.RaiseAndSetIfChanged(ref _conflictPolicy, value);
            RebuildPlan();
        }
    }

    public bool AllowCreateSidecar
    {
        get => _allowCreateSidecar;
        set
        {
            if (_allowCreateSidecar == value) return;
            this.RaiseAndSetIfChanged(ref _allowCreateSidecar, value);
            if (_workspace is { } workspace)
            {
                var visible = workspace.GetVisibleColumns(value);
                if (StandardColumnId is null || !visible.Any(column => column.Id == StandardColumnId))
                    StandardColumnId = ResolveDefaultStandardColumn(workspace, visible);
                PruneTargetColumns(visible, StandardColumnId);
            }
            RebuildPlan();
        }
    }

    public RatingSyncRowFilter RowFilter
    {
        get => _rowFilter;
        set
        {
            if (_rowFilter == value) return;
            this.RaiseAndSetIfChanged(ref _rowFilter, value);
            ApplyRowFilter();
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set => SetBusyState(ref _isScanning, value, nameof(IsScanning));
    }

    public bool IsExecuting
    {
        get => _isExecuting;
        private set => SetBusyState(ref _isExecuting, value, nameof(IsExecuting));
    }

    public bool IsBusy => IsScanning || IsExecuting;

    /// <summary>扫描或执行进度，取值 0..1。</summary>
    public double ProgressFraction
    {
        get => _progressFraction;
        private set => this.RaiseAndSetIfChanged(ref _progressFraction, Math.Clamp(value, 0d, 1d));
    }

    public string ProgressText
    {
        get => _progressText;
        private set => this.RaiseAndSetIfChanged(ref _progressText, value);
    }

    /// <summary>底部计数摘要（待写 / 跳过 / 冲突 / 不可写），无计划时为空。</summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => this.RaiseAndSetIfChanged(ref _summaryText, value);
    }

    /// <summary>本次执行结果；扫描不会清空。</summary>
    public string? LastResultText
    {
        get => _lastResultText;
        private set => this.RaiseAndSetIfChanged(ref _lastResultText, value);
    }

    /// <summary>扫描或选择器失败原因；执行失败计入 <see cref="LastResultText"/>。</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    public bool CanExecute => !IsBusy && Plan is { Summary.TotalExecutableCount: > 0 };

    /// <summary>首次进入页：默认带入主屏当前目录并扫描；没有目录时只扫描数据库矩阵。</summary>
    public async Task EnsureInitializedAsync()
    {
        if (_disposed) return;
        lock (_initGate)
        {
            if (_initialized) return;
            _initialized = true;
        }

        if (_host.CurrentFolder is { } currentFolder)
        {
            lock (_folderGate)
            {
                if (!_folders.Any(folder => folder.StorageId == currentFolder.StorageId))
                    _folders.Add(currentFolder);
            }
        }

        await RefreshAsync();
    }

    /// <summary>通过系统目录选择器添加一个同步目录；取消静默返回。</summary>
    public async Task PickAndAddFolderAsync()
    {
        if (_disposed) return;
        try
        {
            var folder = await FilePicker.PickFolderAsync(Strings.Tools.SyncSelectFolder);
            if (folder is null) return;
            await AddFolderAsync(folder);
        }
        catch (Exception exception)
        {
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                ErrorMessage = Strings.Tools.SyncSelectFolderFailed(StatusMessages.ReasonFor(exception));
                PublishStateChanged();
            });
        }
    }

    /// <summary>按 <see cref="IStorageItemRef.StorageId"/> 去重追加目录并重扫。</summary>
    public async Task AddFolderAsync(IFolderRef folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (_disposed) return;

        bool added;
        lock (_folderGate)
        {
            added = !_folders.Any(existing => existing.StorageId == folder.StorageId);
            if (added) _folders.Add(folder);
        }

        if (added) await RefreshAsync();
    }

    /// <summary>移除一个目录作用域并重扫；未知或不可移除的作用域静默忽略。</summary>
    public async Task RemoveFolderAsync(string scopeId)
    {
        if (_disposed || string.IsNullOrEmpty(scopeId)) return;

        bool removed;
        lock (_folderGate)
        {
            removed = _folders.RemoveAll(
                folder => string.Equals(folder.StorageId.Value, scopeId, StringComparison.Ordinal)) > 0;
        }

        if (removed) await RefreshAsync();
    }

    /// <summary>取消在途扫描后后台重建工作区；不取消正在执行的写入。</summary>
    public async Task RefreshAsync()
    {
        if (_disposed) return;

        CancellationTokenSource cts;
        lock (_scanGate)
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            cts = new CancellationTokenSource();
            _scanCts = cts;
        }

        var token = cts.Token;
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            IsScanning = true;
            ErrorMessage = null;
            ProgressFraction = 0;
            ProgressText = string.Empty;
            PublishStateChanged();
        });

        IFolderRef[] folders;
        lock (_folderGate) folders = _folders.ToArray();
        var currentFolder = _host.CurrentFolder;

        try
        {
            var workspace = await Task.Run(
                () => RatingSyncWorkspaceBuilder.BuildAsync(
                    folders,
                    currentFolder,
                    new UiProgress<RatingSyncScanProgress>(OnScanProgress),
                    token),
                token);

            if (token.IsCancellationRequested || _disposed) return;

            await UiDispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _disposed) return;
                ApplyWorkspace(workspace);
                ProgressFraction = 1;
                ProgressText = string.Empty;
                PublishStateChanged();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_disposed) return;
            await UiDispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _disposed) return;
                ErrorMessage = Strings.Tools.SyncScanFailed(StatusMessages.ReasonFor(exception));
                PublishStateChanged();
            });
        }
        finally
        {
            await UiDispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_scanCts, cts)) return;
                IsScanning = false;
                PublishStateChanged();
            });
        }
    }

    /// <summary>选择标准列；标准列自动从目标列集合移除并立即重算计划。</summary>
    public void SelectStandardColumn(string columnId)
    {
        ArgumentException.ThrowIfNullOrEmpty(columnId);
        if (_workspace is not { } workspace) return;
        if (!workspace.GetVisibleColumns(AllowCreateSidecar).Any(column => column.Id == columnId)) return;

        StandardColumnId = columnId;
        if (_targetColumnIds.Contains(columnId))
        {
            TargetColumnIds = new HashSet<string>(
                _targetColumnIds.Where(id => !string.Equals(id, columnId, StringComparison.Ordinal)),
                StringComparer.Ordinal);
        }

        RebuildPlan();
    }

    /// <summary>勾选/取消一个目标列；标准列与只读列忽略。</summary>
    public void SetTargetColumn(string columnId, bool selected)
    {
        if (string.IsNullOrEmpty(columnId)) return;
        var column = VisibleColumns.FirstOrDefault(candidate => candidate.Id == columnId);
        if (column is not { IsWritable: true }) return;
        if (string.Equals(columnId, StandardColumnId, StringComparison.Ordinal)) return;

        bool changed = selected
            ? !_targetColumnIds.Contains(columnId)
            : _targetColumnIds.Contains(columnId);
        if (!changed) return;

        var targets = new HashSet<string>(_targetColumnIds, StringComparer.Ordinal);
        if (selected) targets.Add(columnId);
        else targets.Remove(columnId);
        TargetColumnIds = targets;
        RebuildPlan();
    }

    public void ToggleTargetColumn(string columnId) =>
        SetTargetColumn(columnId, !_targetColumnIds.Contains(columnId));

    /// <summary>执行当前 Dry-Run 计划；完成后刷新主屏并重扫真实状态。</summary>
    public async Task ExecuteAsync()
    {
        if (_disposed || !CanExecute) return;
        var plan = Plan;
        if (plan is null) return;

        CancellationTokenSource cts;
        lock (_executeGate)
        {
            _executeCts?.Cancel();
            _executeCts?.Dispose();
            cts = new CancellationTokenSource();
            _executeCts = cts;
        }

        var token = cts.Token;
        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            IsExecuting = true;
            ErrorMessage = null;
            LastResultText = null;
            ProgressFraction = 0;
            ProgressText = string.Empty;
            PublishStateChanged();
        });

        try
        {
            var progress = new UiProgress<RatingSyncExecutionProgress>(OnExecutionProgress);
            var result = await Task.Run(
                () => RatingSyncExecutor.ExecuteAsync(
                    plan,
                    _host.SafeSetRating,
                    progress,
                    token),
                token);

            if (_disposed) return;

            string resultText = FormatResult(result);
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                LastResultText = resultText;
                PublishStateChanged();
            });

            await _host.RefreshAfterRatingSyncAsync(result).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (_disposed) return;
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                LastResultText = Strings.Tools.SyncCanceled(0);
                PublishStateChanged();
            });
        }
        catch (Exception exception)
        {
            if (_disposed) return;
            await UiDispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                LastResultText = Strings.Tools.SyncFailed(StatusMessages.ReasonFor(exception));
                PublishStateChanged();
            });
        }
        finally
        {
            await UiDispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_executeCts, cts)) return;
                IsExecuting = false;
                PublishStateChanged();
            });
        }
    }

    /// <summary>取消当前扫描或执行；已开始的单文件写入仍会完整提交或恢复。</summary>
    public void Cancel()
    {
        CancellationTokenSource? scan;
        CancellationTokenSource? execute;
        lock (_scanGate) scan = _scanCts;
        lock (_executeGate) execute = _executeCts;
        scan?.Cancel();
        execute?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_scanGate)
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
        }

        lock (_executeGate)
        {
            _executeCts?.Cancel();
            _executeCts?.Dispose();
            _executeCts = null;
        }

        StateChanged = null;
    }

    private void ApplyWorkspace(RatingSyncWorkspace workspace)
    {
        Workspace = workspace;
        Scopes = workspace.Scopes;

        var visible = workspace.GetVisibleColumns(AllowCreateSidecar);
        string? standard = StandardColumnId;
        if (standard is null || !visible.Any(column => column.Id == standard))
            standard = ResolveDefaultStandardColumn(workspace, visible);
        StandardColumnId = standard;

        PruneTargetColumns(visible, standard);
        RebuildPlan();
    }

    /// <summary>
    /// 标准列默认：DB 中有实际记录，或没有其他列时选 DB；否则选第一个非 DB 可见列。
    /// 不自动勾选任何目标列。
    /// </summary>
    private static string? ResolveDefaultStandardColumn(
        RatingSyncWorkspace workspace,
        IReadOnlyList<RatingSyncColumn> visible)
    {
        var databaseColumn = visible.FirstOrDefault(
            column => column.Id == RatingSyncScope.DatabaseColumnId);
        bool databaseHasRecord = workspace.Rows.Any(row =>
            row.Cells.TryGetValue(RatingSyncScope.DatabaseColumnId, out var cell) && cell.Exists);

        if (databaseColumn is not null && (databaseHasRecord || visible.Count == 1))
            return databaseColumn.Id;

        foreach (var column in visible)
        {
            if (column.Id != RatingSyncScope.DatabaseColumnId) return column.Id;
        }

        return databaseColumn?.Id;
    }

    private void PruneTargetColumns(IReadOnlyList<RatingSyncColumn> visible, string? standard)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in visible)
        {
            if (column.Id == standard || !column.IsWritable) continue;
            allowed.Add(column.Id);
        }

        var pruned = new HashSet<string>(
            _targetColumnIds.Where(allowed.Contains), StringComparer.Ordinal);
        if (pruned.SetEquals(_targetColumnIds)) return;
        TargetColumnIds = pruned;
    }

    private void RebuildPlan()
    {
        if (_disposed) return;
        if (_workspace is not { } workspace)
        {
            Plan = null;
            VisibleColumns = Array.Empty<RatingSyncColumn>();
            FilteredRows = Array.Empty<RatingSyncRow>();
            SummaryText = string.Empty;
            this.RaisePropertyChanged(nameof(CanExecute));
            PublishStateChanged();
            return;
        }

        var visible = workspace.GetVisibleColumns(AllowCreateSidecar);
        VisibleColumns = visible;

        var options = new RatingSyncPlanOptions(
            StandardColumnId,
            new HashSet<string>(_targetColumnIds, StringComparer.Ordinal),
            ConflictPolicy,
            AllowCreateSidecar);
        var plan = RatingSyncPlanner.BuildPlan(workspace, options);
        Plan = plan;
        SummaryText = FormatSummary(plan.Summary);
        ApplyRowFilterCore();
        this.RaisePropertyChanged(nameof(CanExecute));
        PublishStateChanged();
    }

    private void ApplyRowFilter()
    {
        if (_disposed) return;
        ApplyRowFilterCore();
        PublishStateChanged();
    }

    private void ApplyRowFilterCore()
    {
        if (Plan is not { } plan)
        {
            FilteredRows = Array.Empty<RatingSyncRow>();
            return;
        }

        var rows = new List<RatingSyncRow>();
        foreach (var row in plan.Workspace.Rows)
        {
            if (plan.MatchesFilter(row, RowFilter)) rows.Add(row);
        }

        FilteredRows = rows;
    }

    private void SetBusyState(ref bool field, bool value, string propertyName)
    {
        if (field == value) return;
        this.RaiseAndSetIfChanged(ref field, value, propertyName);
        this.RaisePropertyChanged(nameof(IsBusy));
        this.RaisePropertyChanged(nameof(CanExecute));
    }

    private void OnScanProgress(RatingSyncScanProgress progress)
    {
        if (_disposed) return;

        void Apply()
        {
            if (_disposed) return;
            ProgressFraction = progress.TotalFiles > 0
                ? (double)progress.CompletedFiles / progress.TotalFiles
                : 0d;
            ProgressText = progress.CurrentScopeName;
        }

        if (UiDispatcher.CheckAccess()) Apply();
        else UiDispatcher.Post(Apply);
    }

    private void OnExecutionProgress(RatingSyncExecutionProgress progress)
    {
        if (_disposed) return;

        void Apply()
        {
            if (_disposed) return;
            ProgressFraction = progress.TotalItems > 0
                ? (double)progress.CompletedItems / progress.TotalItems
                : 0d;
            ProgressText = progress.CurrentLabel;
        }

        if (UiDispatcher.CheckAccess()) Apply();
        else UiDispatcher.Post(Apply);
    }

    private void PublishStateChanged()
    {
        if (_disposed) return;
        StateChanged?.Invoke();
    }

    private static string FormatSummary(RatingSyncPlanSummary summary)
    {
        string write = summary.TotalExecutableCount > 0
            ? summary.CreateSidecarCount > 0
                ? Strings.Tools.SyncSummaryWriteWithSidecars(summary.TotalExecutableCount, summary.CreateSidecarCount)
                : Strings.Tools.SyncSummaryWrite(summary.TotalExecutableCount)
            : Strings.Tools.SyncSummaryNone;
        return write + Strings.Tools.SyncSummarySuffix(
            summary.SkippedCount,
            summary.ConflictSkippedCount,
            summary.UnsupportedOrAmbiguousCount);
    }

    private static string FormatResult(RatingSyncExecutionResult result)
    {
        if (result.WasCanceled)
            return Strings.Tools.SyncCanceled(result.SucceededCount);

        string completed = result.CreatedSidecarCount > 0
            ? Strings.Tools.SyncResultCompletedWithSidecars(result.SucceededCount, result.CreatedSidecarCount)
            : Strings.Tools.SyncResultCompleted(result.SucceededCount);
        return result.FailedCount > 0
            ? completed + Strings.Tools.SyncResultFailedSuffix(result.FailedCount)
            : completed;
    }

    /// <summary>把后台线程的进度回调统一投递到 UI 线程。</summary>
    private sealed class UiProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
