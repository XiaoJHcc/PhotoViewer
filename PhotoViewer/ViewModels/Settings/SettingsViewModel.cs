using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading.Tasks;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel : ReactiveObject, IDisposable
{
    private static readonly ILogger Log = AppLog.For<SettingsViewModel>();

    private readonly bool _applyRuntimeSettings;
    private readonly IViewStateStore _viewState;
    private readonly SettingsRepository? _repository;
    private readonly SettingsSession? _session;
    private readonly CompositeDisposable _runtimeSubscriptions = new();
    private readonly object _saveGate = new();
    private AppSettings? _pendingSnapshot;
    private bool _saveRequested;
    private bool _saveLoopRunning;
    private bool _repositoryReady;
    private bool _hasLocalEdits;
    private bool _isRestoring;
    private bool _initialized;
    private bool _disposed;

    /// <summary>相似聚类面板是否展开（跨会话保留，走 <see cref="IViewStateStore"/>，不进入设置文档）。</summary>
    private bool _similarityPanelExpanded;
    public bool SimilarityPanelExpanded
    {
        get => _similarityPanelExpanded;
        set
        {
            // ReactiveUI 23 的 RaiseAndSetIfChanged 返回新值而非“是否变化”，不能当 bool 用；
            // 显式比较后写回，保证收起（false）也持久化，否则下次启动会按旧 true 重新展开。
            if (_similarityPanelExpanded == value) return;
            this.RaiseAndSetIfChanged(ref _similarityPanelExpanded, value);
            _viewState.SetBool(SettingsViewStateKeys.SimilarityPanelExpanded, value);
        }
    }

    /// <summary>live 模式下拥有的设置仓库；隔离构造与 draft 模式为 null。</summary>
    public SettingsRepository? Repository => _repository;

    /// <summary>draft 模式下的编辑会话；live 与隔离构造为 null。</summary>
    public SettingsSession? Session => _session;

    /// <summary>不读写文件的隔离构造，供工具与旧验收使用。</summary>
    public SettingsViewModel()
        : this(
            SettingsDefaults.CreateDefault(
                PerformanceBudget.Current,
                OperatingSystem.IsMacOS() || OperatingSystem.IsIOS(),
                BitmapLoader.AutomaticCacheLimit,
                mobileControls: OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()),
            new InMemorySettingsStore(),
            applyRuntimeSettings: false,
            repository: null,
            session: null)
    {
    }

    /// <summary>live 设置：绑定仓库当前快照，编辑后提交，仓库状态变化回填界面。</summary>
    public SettingsViewModel(SettingsRepository repository, IViewStateStore? viewState = null)
        : this(
            repository.Current,
            viewState ?? new InMemorySettingsStore(),
            applyRuntimeSettings: true,
            repository,
            session: null)
    {
        _ = InitializeRepositoryAsync();
    }

    /// <summary>draft 设置：独立工作副本，编辑只更新 <see cref="SettingsSession.Draft"/>，不写盘。</summary>
    public SettingsViewModel(SettingsSession session)
        : this(
            session.Draft,
            new InMemorySettingsStore(),
            applyRuntimeSettings: false,
            repository: null,
            session)
    {
    }

    private SettingsViewModel(
        AppSettings initial,
        IViewStateStore viewState,
        bool applyRuntimeSettings,
        SettingsRepository? repository,
        SettingsSession? session)
    {
        _applyRuntimeSettings = applyRuntimeSettings;
        _viewState = viewState;
        _repository = repository;
        _session = session;
        _similarityPanelExpanded = viewState.GetBool(SettingsViewStateKeys.SimilarityPanelExpanded) ?? false;

        SortScalePreset();
        InitializeLayoutModes();
        InitializeFileFormats();
        InitializeHotkeys();
        InitializeExifDisplay();
        InitializeBitMapCache();
        ApplySnapshot(initial);
        _initialized = true;
        if (_session is not null)
            _session.Draft = CreateSnapshot();

        if (_repository is not null)
        {
            var repositorySource = _repository;
            EventHandler<SettingsRepositoryStateChangedEventArgs> handler = OnRepositoryStateChanged;
            repositorySource.StateChanged += handler;
            _runtimeSubscriptions.Add(Disposable.Create(() => repositorySource.StateChanged -= handler));
        }

        _runtimeSubscriptions.Add(this.Changed
            .Where(args => args.PropertyName is null || PersistedPropertyNames.Contains(args.PropertyName))
            .Subscribe(_ => RequestSave()));

        // 展示刷新通道与持久化订阅分离：只转换白名单属性，诊断/文本通知不参与。
        // EnabledExifItems 每次都会换成新实例列表，其展示影响改由 UpdateEnabledExifItems 按内容摘要发布。
        _runtimeSubscriptions.Add(this.Changed.Subscribe(args =>
        {
            if (args.PropertyName == nameof(EnabledExifItems)) return;
            PublishPresentationImpact(GetPresentationImpact(args.PropertyName));
        }));
    }

    /// <summary>结束设置生命周期，释放订阅与全局内存通知；不等待在途保存。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtimeSubscriptions.Dispose();
        DisposeHotkeySubscriptions();
        lock (_presentationGate)
        {
            // 在途批次与订阅一并作废：Dispose 之后不再发布任何展示事件。
            _presentationBatchDepth = 0;
            _pendingPresentationImpact = SettingsChangeImpact.None;
            PresentationChanged = null;
        }

        lock (_saveGate)
        {
            _saveRequested = false;
            _pendingSnapshot = null;
        }
    }

    private async Task InitializeRepositoryAsync()
    {
        var repository = _repository;
        if (repository is null) return;

        try
        {
            await repository.InitializeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "[Settings] 读取设置失败");
            SetPersistenceStatus(StatusMessages.PlainFailed(Strings.Action.ReadSettings, StatusMessages.ReasonFor(ex)));
            return;
        }

        await InvokeOnUiAsync(() =>
        {
            if (_disposed) return;
            _repositoryReady = true;
            RefreshPersistenceStatus();
            if (_hasLocalEdits)
            {
                _hasLocalEdits = false;
                QueueRepositoryCommit();
            }
        }).ConfigureAwait(false);
    }

    private void OnRepositoryStateChanged(object? sender, SettingsRepositoryStateChangedEventArgs args)
    {
        if (_disposed) return;
        if (UiDispatcher.CheckAccess())
        {
            HandleRepositoryState(args);
            return;
        }

        UiDispatcher.Post(() => HandleRepositoryState(args));
    }

    private void HandleRepositoryState(SettingsRepositoryStateChangedEventArgs args)
    {
        if (_disposed) return;

        _repositoryReady = true;
        RefreshPersistenceStatus();

        if (_hasLocalEdits)
        {
            _hasLocalEdits = false;
            QueueRepositoryCommit();
            return;
        }

        // 本地还有更新的编辑未提交时，不能用较早的仓库快照覆盖界面。
        if (_saveRequested) return;

        if (!CreateSnapshot().ContentEquals(args.Settings))
            ApplySnapshot(args.Settings);
    }

    private static async Task InvokeOnUiAsync(Action action)
    {
        if (UiDispatcher.CheckAccess())
        {
            action();
            return;
        }

        await UiDispatcher.InvokeAsync(action).ConfigureAwait(false);
    }
}
