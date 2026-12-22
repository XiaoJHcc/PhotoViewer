using PhotoViewer.Core.Platform;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.RawDevelopSession;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.ViewModels.RawDevelop;

/// <summary>
/// 独立 RAW 调色窗口视图模型（B3）：只包装 <see cref="RawDevelopSession"/> 的状态投影与命令转发。
/// 会话事件在后台线程触发，一律经 <see cref="UiDispatcher.Post(Action)"/> 封送到 UI 线程后发布属性通知。
/// </summary>
public sealed class RawDevelopWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly RawDevelopSession _session;
    private readonly SemaphoreSlim _disposeGate = new(1, 1);
    private volatile bool _disposeStarted;
    private volatile bool _disposed;
    private int _statePostPending;

    public RawDevelopWindowViewModel(RawDevelopSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _session.FrameReady += OnFrameReady;
        _session.StateChanged += OnStateChanged;
    }

    public IFileRef? CurrentFile => _session.CurrentFile;

    public string? CurrentFileName => _session.CurrentFile?.Name;

    public RawDevelopFrame? Frame => _session.Frame;

    public RawDevelopFrame? BeforeFrame => _session.BeforeFrame;

    public bool IsDirty => _session.IsDirty;

    public bool CanUndo => _session.CanUndo;

    public bool CanRedo => _session.CanRedo;

    public bool IsReadOnlyPreview => _session.IsReadOnlyPreview;

    public bool CanExport => _session.CanExport;

    public bool CanEdit => _session.CanEdit;

    public bool CanUnlockForEditing => _session.CanUnlockForEditing;

    public bool HasSidecar => _session.HasSidecar;

    public Task OpenAsync(IFileRef file, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.OpenAsync(file, cancellationToken);
    }

    public Task SetParameterAsync(string name, float value, bool held = false, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.SetParameterAsync(name, value, held, cancellationToken);
    }

    public Task<bool> Undo(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.UndoAsync(cancellationToken);
    }

    public Task<bool> Redo(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.RedoAsync(cancellationToken);
    }

    public Task Release(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.ReleaseGestureAsync(cancellationToken);
    }

    public Task Save(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.SaveAsync(cancellationToken);
    }

    public void Unlock()
    {
        ThrowIfDisposeStarted();
        _session.UnlockForEditing();
    }

    public Task<RawDevelopExportResult> EnqueueExport(
        string targetPath,
        RawDevelopExportOptions options,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.EnqueueExportAsync(targetPath, options, cancellationToken);
    }

    public Task WaitForIdle(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposeStarted();
        return _session.WaitForIdleAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            if (!_disposeStarted)
            {
                _disposeStarted = true;
                _session.FrameReady -= OnFrameReady;
                _session.StateChanged -= OnStateChanged;
            }

            await _session.DisposeAsync().ConfigureAwait(false);
            _disposed = true;
        }
        finally
        {
            _disposeGate.Release();
        }

        GC.SuppressFinalize(this);
    }

    private void OnFrameReady(RawDevelopFrame frame)
    {
        UiDispatcher.Post(() =>
        {
            if (_disposeStarted) return;
            this.RaisePropertyChanged(nameof(Frame));
        });
    }

    private void OnStateChanged()
    {
        if (Interlocked.CompareExchange(ref _statePostPending, 1, 0) != 0) return;
        try
        {
            UiDispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _statePostPending, 0);
                if (_disposeStarted) return;
                NotifyStateProperties();
            });
        }
        catch
        {
            Interlocked.Exchange(ref _statePostPending, 0);
            throw;
        }
    }

    private void ThrowIfDisposeStarted()
    {
        if (_disposeStarted) throw new ObjectDisposedException(nameof(RawDevelopWindowViewModel));
    }

    private void NotifyStateProperties()
    {
        this.RaisePropertyChanged(nameof(CurrentFile));
        this.RaisePropertyChanged(nameof(CurrentFileName));
        this.RaisePropertyChanged(nameof(Frame));
        this.RaisePropertyChanged(nameof(BeforeFrame));
        this.RaisePropertyChanged(nameof(IsDirty));
        this.RaisePropertyChanged(nameof(CanUndo));
        this.RaisePropertyChanged(nameof(CanRedo));
        this.RaisePropertyChanged(nameof(IsReadOnlyPreview));
        this.RaisePropertyChanged(nameof(CanExport));
        this.RaisePropertyChanged(nameof(CanEdit));
        this.RaisePropertyChanged(nameof(CanUnlockForEditing));
        this.RaisePropertyChanged(nameof(HasSidecar));
    }
}
