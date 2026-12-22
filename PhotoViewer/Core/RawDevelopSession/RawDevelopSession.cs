using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.RawDevelopSession;

/// <summary>
/// RAW 调色单窗共享会话（B2）。负责 <see cref="IFileRef"/> 到本机引擎路径的物化与租约持有、
/// 串行编辑与事务保存、D4 只读预览保护、latest-wins 防抖渲染、独占 FIFO 快照导出与内存压力纳管。
/// 引擎只接收本机路径；sidecar 定位、读取与写回一律使用原始 <see cref="IFileRef"/>。
/// </summary>
/// <remarks>
/// <para>线程模型：所有 <see cref="IRawDevelopEnginePhoto"/> 调用经 <c>_engineGate</c> 串行并在后台任务执行，UI 调用不阻塞原生 API；
/// 编辑与保存共用 <c>_editGate</c>，生命周期切换与释放共用 <c>_lifecycleGate</c>。锁序固定为 <c>_lifecycleGate → _editGate → _engineGate</c>。</para>
/// <para>事件线程：事件可在后台 worker 线程触发，订阅方负责经 UI 调度器封送。</para>
/// </remarks>
public sealed class RawDevelopSession : IAsyncDisposable
{
    private const long DecodedBytesPerPixel = 12;
    private const long RendererBytesPerPixel = 12;
    public static readonly TimeSpan RenderDebounceInterval = TimeSpan.FromMilliseconds(50);

    private static readonly ILogger Log = AppLog.For(typeof(RawDevelopSession));

    private static readonly HashSet<string> ProprietaryRawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".arw", ".cr2", ".cr3", ".nef", ".raf", ".orf", ".rw2", ".srw",
    };

    private enum RenderLoopItem
    {
        RenderSignal,
        DropRenderer,
    }

    private sealed record ExportWorkItem(
        IRawDevelopEnginePhoto Photo,
        long OpenGeneration,
        RawDevelopRecipeSnapshot Snapshot,
        string TargetPath,
        RawDevelopExportOptions Options,
        CancellationToken CallerToken,
        CancellationToken PhotoToken,
        TaskCompletionSource<RawDevelopExportResult> Completion)
    {
        public int Started;
    }

    private readonly IRawDevelopEngine _engine;
    private readonly IFileMaterializer? _materializer;
    private readonly IRawDevelopMetadataRefreshSink? _refreshSink;
    private readonly string? _dataDirectory;
    private readonly bool _useGpu;
    private readonly XmpDevelopSidecarWriter _sidecarWriter = new();
    private readonly RawDevelopMemoryClient _memoryClient;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _editGate = new(1, 1);
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private readonly SemaphoreSlim _exportEnqueueGate = new(1, 1);
    private readonly object _stateLock = new();

    private readonly Channel<RenderLoopItem> _renderChannel = Channel.CreateUnbounded<RenderLoopItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Channel<ExportWorkItem> _exportChannel;
    private readonly CancellationTokenSource _closeCts = new();
    private CancellationTokenSource _photoCts = new();
    private readonly Task _renderLoopTask;
    private readonly Task _exportLoopTask;

    private bool _closing;
    private bool _disposed;
    private long _openGeneration;

    private IRawDevelopEnginePhoto? _enginePhoto;
    private IMaterializedFile? _materializedLease;
    private string? _materializedLocalPath;
    private IFileRef? _currentFile;
    private IFileRef? _sidecarRef;
    private bool _hasSidecar;
    private RawDevelopSupport _support = RawDevelopSupport.None;
    private bool _isReadOnlyPreview;
    private RawDevelopApplyResult? _applyResult;
    private RawDevelopFrame? _frame;
    private RawDevelopFrame? _beforeFrame;
    private RawDevelopRecipeSnapshot? _beforeRecipe;
    private RawDevelopRecipeSnapshot? _openedRecipe;
    private float _openedAiDenoiseAmount;
    private bool _unsupportedRecipeChanges;
    private readonly Dictionary<string, float> _nonScalarBaselineValues = new(StringComparer.Ordinal);
    private bool _isDirty;
    private bool _canUndo;
    private bool _canRedo;
    private float _aiDenoiseAmount;
    private bool _usesAiDenoise;
    private uint _imageWidth;
    private uint _imageHeight;
    private bool _rendererAlive;

    private RawDevelopView _view = RawDevelopView.Fit(2048);
    private RawDevelopRenderOutputSpec _spec = RawDevelopRenderOutputSpec.LinearScRgbRgba16Float;
    private long _latestRenderGeneration;
    private int _pendingRenderItems;
    private TaskCompletionSource _renderIdleTcs = CompletedIdleSource();
    private int _pendingExports;
    private TaskCompletionSource _exportIdleTcs = CompletedIdleSource();
    private int _rendererDropQueued;
    private readonly TaskCompletionSource _disposeCompletion = NewIdleSource();

    public RawDevelopSession(
        IRawDevelopEngine engine,
        IFileMaterializer? materializer = null,
        IRawDevelopMetadataRefreshSink? refreshSink = null,
        string? dataDirectory = null,
        bool useGpu = true,
        int exportQueueCapacity = 8)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentOutOfRangeException.ThrowIfLessThan(exportQueueCapacity, 1);

        _engine = engine;
        _materializer = materializer;
        _refreshSink = refreshSink;
        _dataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? null : dataDirectory;
        _useGpu = useGpu;
        _exportChannel = Channel.CreateBounded<ExportWorkItem>(
            new BoundedChannelOptions(exportQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        _memoryClient = new RawDevelopMemoryClient(GetMemoryFootprint, RequestRendererDrop);
        _renderLoopTask = Task.Run(RunRenderLoopAsync);
        _exportLoopTask = Task.Run(RunExportLoopAsync);
    }

    public IFileRef? CurrentFile { get { lock (_stateLock) return _currentFile; } }

    public IFileRef? Sidecar { get { lock (_stateLock) return _sidecarRef; } }

    public RawDevelopFrame? Frame { get { lock (_stateLock) return _frame; } }

    public RawDevelopFrame? BeforeFrame { get { lock (_stateLock) return _beforeFrame; } }

    public RawDevelopRecipeSnapshot? BeforeRecipe { get { lock (_stateLock) return _beforeRecipe; } }

    public bool IsDirty { get { lock (_stateLock) return _isDirty; } }

    public bool CanUndo { get { lock (_stateLock) return _canUndo; } }

    public bool CanRedo { get { lock (_stateLock) return _canRedo; } }

    public bool HasSidecar { get { lock (_stateLock) return _hasSidecar; } }

    public RawDevelopSupport Support { get { lock (_stateLock) return _support; } }

    public bool IsReadOnlyPreview { get { lock (_stateLock) return _isReadOnlyPreview; } }

    public RawDevelopApplyResult? ApplyResult { get { lock (_stateLock) return _applyResult; } }

    public bool IsOpen { get { lock (_stateLock) return _enginePhoto != null; } }

    public bool CanEdit { get { lock (_stateLock) return _enginePhoto != null && !_isReadOnlyPreview && !_closing; } }

    public bool CanUnlockForEditing { get { lock (_stateLock) return _enginePhoto != null && _isReadOnlyPreview && _support.CanWriteSidecar && !_closing; } }

    public float AiDenoiseAmount { get { lock (_stateLock) return _aiDenoiseAmount; } }

    public bool CanExport { get { lock (_stateLock) return _enginePhoto != null && !_usesAiDenoise && !_closing && !_disposed; } }

    public long MemoryFootprintBytes => GetMemoryFootprint();

    public RawDevelopMemoryClient MemoryClient => _memoryClient;

    public event Action<RawDevelopFrame>? FrameReady;

    public event Action? StateChanged;

    /// <summary>
    /// 打开或顺序切换照片。LocalFast 且有本机路径时直接交给引擎；其它介质必须物化并持有租约到引擎会话释放之后。
    /// 若已有 sidecar 则以 lenient 模式应用，否则保持 AdobeDefault 基底。任一步失败时清理本次新建的资源。
    /// </summary>
    public async Task OpenAsync(IFileRef file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ThrowIfDisposed();

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _editGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                long openGen;
                IRawDevelopEnginePhoto? oldPhoto;
                IMaterializedFile? oldLease;
                CancellationTokenSource oldPhotoCts;
                var newPhotoCts = new CancellationTokenSource();

                lock (_stateLock)
                {
                    oldPhoto = _enginePhoto;
                    oldLease = _materializedLease;
                    oldPhotoCts = _photoCts;
                    _enginePhoto = null;
                    _materializedLease = null;
                    _materializedLocalPath = null;
                    _photoCts = newPhotoCts;
                    openGen = ++_openGeneration;
                    ResetPhotoStateLocked();
                }

                try { oldPhotoCts.Cancel(); } catch (ObjectDisposedException) { }
                TryCancelOutstanding(oldPhoto, "切换照片");

                if (oldPhoto != null)
                    await RunOnEngineAsync(() => oldPhoto.Dispose(), CancellationToken.None, oldPhoto).ConfigureAwait(false);
                oldLease?.Dispose();
                try { oldPhotoCts.Dispose(); } catch (ObjectDisposedException) { }
                RaiseStateChanged();

                IMaterializedFile? newLease = null;
                IRawDevelopEnginePhoto? newPhoto = null;
                bool committed = false;
                using var openLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _closeCts.Token, newPhotoCts.Token);
                CancellationToken openToken = openLinkedCts.Token;
                try
                {
                    string? localPath = file.TryGetLocalPath();
                    string enginePath;
                    if (file.Profile.Tier == StorageAccessTier.LocalFast && !string.IsNullOrEmpty(localPath))
                    {
                        enginePath = localPath;
                    }
                    else
                    {
                        if (_materializer == null)
                        {
                            throw new RawDevelopSessionException(
                                RawDevelopSessionError.MaterializerRequired,
                                $"{file.Name} 所在介质需要本地物化后才能进入调色引擎，但未配置 IFileMaterializer。");
                        }

                        newLease = await _materializer.MaterializeAsync(file, openToken).ConfigureAwait(false);
                        enginePath = newLease.LocalPath;
                        if (string.IsNullOrWhiteSpace(enginePath))
                            throw new RawDevelopSessionException(
                                RawDevelopSessionError.MaterializerRequired,
                                $"{file.Name} 物化结果缺少本机路径。");
                    }

                    var (parent, sidecar) = await ResolveSidecarAsync(file, openToken).ConfigureAwait(false);
                    byte[]? sidecarBytes = sidecar == null ? null : await ReadPacketAsync(sidecar, openToken).ConfigureAwait(false);
                    var support = BuildSupport(file, parent, sidecar);

                    newPhoto = await RunOnEngineAsync(
                        () => _engine.OpenPhoto(enginePath, _dataDirectory, _useGpu, openToken),
                        openToken).ConfigureAwait(false);

                    IRawDevelopEnginePhoto openedPhoto = newPhoto;
                    var applied = await RunOnEngineAsync(() =>
                    {
                        RawDevelopApplyResult? applyResult = sidecarBytes != null
                            ? openedPhoto.ApplyXmp(System.Text.Encoding.UTF8.GetString(sidecarBytes), lenient: true)
                            : null;
                        var snapshot = openedPhoto.GetRecipeSnapshot();
                        float aiDenoise = openedPhoto.GetParameter("ai_denoise_amount");
                        bool usesAiDenoise = openedPhoto.UsesAiDenoise;
                        bool canUndo = openedPhoto.CanUndo;
                        bool canRedo = openedPhoto.CanRedo;
                        uint width = openedPhoto.ImageWidth;
                        uint height = openedPhoto.ImageHeight;
                        return (applyResult, snapshot, aiDenoise, usesAiDenoise, canUndo, canRedo, width, height);
                    }, openToken, openedPhoto).ConfigureAwait(false);

                    RawDevelopView view;
                    RawDevelopRenderOutputSpec spec;
                    lock (_stateLock) { view = _view; spec = _spec; }

                    var beforeFrame = await RunOnEngineAsync(
                        () => openedPhoto.RenderSnapshot(applied.snapshot, view, spec),
                        openToken, openedPhoto).ConfigureAwait(false);

                    openToken.ThrowIfCancellationRequested();
                    bool readOnlyPreview = applied.applyResult != null &&
                        (applied.applyResult.Warnings.Count > 0 || !string.IsNullOrEmpty(applied.applyResult.Substitute));

                    lock (_stateLock)
                    {
                        if (_closing || _disposed || openGen != _openGeneration)
                            throw new OperationCanceledException("会话已关闭或已切换到其它照片。", openToken);

                        _enginePhoto = openedPhoto;
                        _materializedLease = newLease;
                        _materializedLocalPath = newLease?.LocalPath;
                        _currentFile = file;
                        _sidecarRef = sidecar;
                        _hasSidecar = sidecar != null;
                        _support = support;
                        _applyResult = applied.applyResult;
                        _isReadOnlyPreview = readOnlyPreview;
                        _openedRecipe = applied.snapshot;
                        _unsupportedRecipeChanges = false;
                        _nonScalarBaselineValues.Clear();
                        _beforeRecipe = applied.snapshot;
                        _beforeFrame = beforeFrame;
                        _frame = null;
                        _isDirty = false;
                        _canUndo = applied.canUndo;
                        _canRedo = applied.canRedo;
                        _aiDenoiseAmount = applied.aiDenoise;
                        _openedAiDenoiseAmount = applied.aiDenoise;
                        _usesAiDenoise = applied.usesAiDenoise;
                        _imageWidth = applied.width;
                        _imageHeight = applied.height;
                        _rendererAlive = true;
                        committed = true;
                    }

                    RequestRender(view, spec);
                    RaiseStateChanged();
                }
                finally
                {
                    if (!committed)
                    {
                        TryCancelOutstanding(newPhoto, "打开失败收尾");
                        if (newPhoto != null)
                            await RunOnEngineAsync(() => newPhoto.Dispose(), CancellationToken.None, newPhoto).ConfigureAwait(false);
                        newLease?.Dispose();
                    }
                }
            }
            finally
            {
                _editGate.Release();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>仅在本地 sidecar 可写时显式解除 D4 只读预览锁；远端或不可写源抛 <see cref="RawDevelopSessionException"/>。</summary>
    public void UnlockForEditing()
    {
        bool changed = false;
        lock (_stateLock)
        {
            ThrowIfDisposedLocked();
            if (_enginePhoto == null)
                throw new RawDevelopSessionException(RawDevelopSessionError.NoOpenFile, "尚未打开调色照片。");
            if (!_isReadOnlyPreview) return;
            if (!_support.CanWriteSidecar)
            {
                throw new RawDevelopSessionException(
                    _support.IsLocalSource ? RawDevelopSessionError.SidecarWriteUnsupported : RawDevelopSessionError.RemoteWriteNotAllowed,
                    _support.IsLocalSource
                        ? "当前 sidecar 或目录不具备本地原子写能力，无法解锁编辑。"
                        : "远端/非本地源文件不允许解锁 sidecar 编辑。");
            }

            _isReadOnlyPreview = false;
            changed = true;
        }

        if (changed) RaiseStateChanged();
    }

    public async Task SetParameterAsync(string name, float value, bool held = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RunEditAsync(photo =>
        {
            photo.SetParameter(name, value, held);
            return true;
        }, requireEditable: true, requestRenderWhenUnchanged: true, cancellationToken, parameterName: name).ConfigureAwait(false);
    }

    public Task<bool> UndoAsync(CancellationToken cancellationToken = default) =>
        RunEditAsync(photo => photo.Undo(), requireEditable: true, requestRenderWhenUnchanged: false, cancellationToken);

    public Task<bool> RedoAsync(CancellationToken cancellationToken = default) =>
        RunEditAsync(photo => photo.Redo(), requireEditable: true, requestRenderWhenUnchanged: false, cancellationToken);

    public async Task ReleaseGestureAsync(CancellationToken cancellationToken = default)
    {
        await RunEditAsync(photo =>
        {
            photo.ReleaseGesture();
            return false;
        }, requireEditable: false, requestRenderWhenUnchanged: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 串行保存到原始本地 RAW 的 <c>&lt;stem&gt;.xmp</c>。只写 <c>DiffScalarEdits(_openedRecipe.Edits, current.Edits)</c>
    /// 的差异标量，避免 lenient 回退或 Substitute 默认字段覆盖原 sidecar；无差异直接 No-op。
    /// 若存在粘滞非标量变更标记、ai_denoise_amount 相对打开变化或打开时标量消失，抛 <see cref="RawDevelopSessionError.UnsupportedRecipeChanges"/> 并保持 dirty（与 diff 数量无关）。
    /// 已有 sidecar 走 <c>UpdateAsync(diff)</c>；无 sidecar 要求当前 Baseline 非空，先 <c>CreateAsync(baseline)</c> 再 <c>UpdateAsync(diff)</c>。
    /// 物理写成功立即提交 HasSidecar/BeforeRecipe/IsDirty/引用并清粘滞标记，再以 CancellationToken.None 完整扇出（不被调用方取消打断），最后尝试渲染 BeforeFrame（失败仅日志并置 null）。
    /// </summary>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _editGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IFileRef file;
            IRawDevelopEnginePhoto photo;
            bool hasSidecar;
            IFileRef? sidecarRef;
            IReadOnlyList<XmpDevelopScalarEdit>? openedEdits;
            bool stickyUnsupportedChanges;
            float openedAiDenoiseAmount;
            lock (_stateLock)
            {
                ThrowIfDisposedLocked();
                if (_enginePhoto == null || _currentFile == null)
                    throw new RawDevelopSessionException(RawDevelopSessionError.NoOpenFile, "尚未打开调色照片。");
                if (_isReadOnlyPreview)
                    throw new RawDevelopSessionException(RawDevelopSessionError.ReadOnlyPreview, "当前处于只读预览态，需先显式解锁编辑才能保存。");
                if (!_support.CanWriteSidecar)
                {
                    bool local = _support.IsLocalSource;
                    throw new RawDevelopSessionException(
                        local ? RawDevelopSessionError.SidecarWriteUnsupported : RawDevelopSessionError.RemoteWriteNotAllowed,
                        local ? "当前 RAW 不支持本地调色 sidecar 写回（仅限 LocalFast 本地专有 RAW）。" : "远端/USB/网络介质源禁止写回调色 sidecar。");
                }

                photo = _enginePhoto;
                file = _currentFile;
                hasSidecar = _hasSidecar && _sidecarRef != null;
                sidecarRef = _sidecarRef;
                openedEdits = _openedRecipe?.Edits;
                stickyUnsupportedChanges = _unsupportedRecipeChanges;
                openedAiDenoiseAmount = _openedAiDenoiseAmount;
            }

            var captured = await RunOnEngineAsync(() =>
                (snapshot: photo.GetRecipeSnapshot(), aiAmount: photo.GetParameter("ai_denoise_amount")),
                cancellationToken, photo).ConfigureAwait(false);
            var snapshot = captured.snapshot;
            var diff = XmpDevelopScalarReader.DiffScalarEdits(openedEdits ?? Array.Empty<XmpDevelopScalarEdit>(), snapshot.Edits);

            var currentNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edit in snapshot.Edits) currentNames.Add(edit.LocalName);
            bool missingOpenedScalar = openedEdits != null && openedEdits.Any(e => !currentNames.Contains(e.LocalName));
            bool aiDenoiseAmountChanged = captured.aiAmount != openedAiDenoiseAmount;

            if (stickyUnsupportedChanges || aiDenoiseAmountChanged || missingOpenedScalar)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_enginePhoto, photo)) _isDirty = true;
                }
                RaiseStateChanged();
                throw new RawDevelopSessionException(
                    RawDevelopSessionError.UnsupportedRecipeChanges,
                    "当前配方包含无法经 sidecar 标量差异表达的变更（AI 降噪参数变化、打开时标量消失或非标量配方变化），已保留 dirty 未写入部分字段。");
            }

            if (diff.Count == 0) return;

            XmpDevelopSidecarWriteResult written;
            if (hasSidecar)
            {
                written = await _sidecarWriter.UpdateAsync(sidecarRef!, diff, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (snapshot.Baseline == null)
                {
                    throw new RawDevelopSessionException(
                        RawDevelopSessionError.BaselineUnavailable,
                        "当前配方缺少完整调色基线（CameraProfile/Look/绝对白平衡），不能新建调色 sidecar。");
                }

                var created = await _sidecarWriter.CreateAsync(file, snapshot.Baseline, cancellationToken).ConfigureAwait(false);
                try
                {
                    written = await _sidecarWriter.UpdateAsync(created.Sidecar, diff, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_enginePhoto, photo) && !_hasSidecar)
                        {
                            _sidecarRef = created.Sidecar;
                            _hasSidecar = true;
                        }
                    }
                    RaiseStateChanged();
                    throw;
                }
            }

            var updatedSupport = BuildSupport(file, parent: null, sidecar: written.Sidecar);
            lock (_stateLock)
            {
                _latestRenderGeneration++;
                if (ReferenceEquals(_enginePhoto, photo))
                {
                    _sidecarRef = written.Sidecar;
                    _hasSidecar = true;
                    _support = updatedSupport;
                    _openedRecipe = snapshot;
                    _openedAiDenoiseAmount = captured.aiAmount;
                    _unsupportedRecipeChanges = false;
                    _nonScalarBaselineValues.Clear();
                    _beforeRecipe = snapshot;
                    _isDirty = false;
                }
            }
            RaiseStateChanged();

            var storageIds = new[] { file.StorageId, written.Sidecar.StorageId }
                .Distinct()
                .ToArray();
            try
            {
                foreach (var id in storageIds)
                    await IoMetadataCacheDatabase.InvalidateStorageAsync(id.Value, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Log.LogWarning(exception, "RAW 调色 sidecar 已物理保存，但失效 io_cache 元数据缓存失败。");
            }

            Exception? fanoutError = null;
            if (_refreshSink != null)
            {
                try
                {
                    await _refreshSink.RefreshAfterSidecarWriteAsync(storageIds, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    fanoutError = exception;
                    Log.LogError(exception, "RAW 调色 sidecar 已物理保存，但外部元数据刷新回调失败。");
                }
            }

            RawDevelopView view;
            RawDevelopRenderOutputSpec spec;
            bool closing;
            lock (_stateLock) { view = _view; spec = _spec; closing = _closing || _disposed; }

            RawDevelopFrame? updatedBeforeFrame = null;
            if (!closing)
            {
                try
                {
                    updatedBeforeFrame = await RunOnEngineAsync(
                        () => photo.RenderSnapshot(snapshot, view, spec),
                        CancellationToken.None,
                        photo).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    updatedBeforeFrame = null;
                    Log.LogWarning(exception, "RAW 调色 sidecar 已保存，但 BeforeFrame 重渲染失败。");
                }
            }

            lock (_stateLock)
            {
                if (ReferenceEquals(_enginePhoto, photo))
                    _beforeFrame = updatedBeforeFrame;
            }
            RaiseStateChanged();

            if (fanoutError != null)
                ExceptionDispatchInfo.Capture(fanoutError).Throw();
        }
        finally
        {
            _editGate.Release();
        }
    }

    /// <summary>非阻塞请求最新渲染：按 50ms 防抖合并请求，旧代际渲染完成后不发布帧也不触发 FrameReady。</summary>
    public void RequestRender(RawDevelopView? view = null, RawDevelopRenderOutputSpec? spec = null)
    {
        lock (_stateLock)
        {
            if (_closing || _disposed) return;
            if (view != null) _view = view;
            if (spec.HasValue) _spec = spec.Value;
            _latestRenderGeneration++;
            AddRenderWorkLocked(1);
            if (!_renderChannel.Writer.TryWrite(RenderLoopItem.RenderSignal))
                CompleteRenderItemsLocked(1);
        }
    }

    /// <summary>在指定引擎串行队列上渲染任意固定配方快照（Before/After 或预览对比），不修改当前会话与 Undo 历史。</summary>
    public async Task<RawDevelopFrame> RenderSnapshotAsync(
        RawDevelopRecipeSnapshot snapshot,
        RawDevelopView? view = null,
        RawDevelopRenderOutputSpec? spec = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ThrowIfDisposed();
        IRawDevelopEnginePhoto photo;
        long openGen;
        CancellationToken photoToken;
        RawDevelopView resolvedView;
        RawDevelopRenderOutputSpec resolvedSpec;
        lock (_stateLock)
        {
            if (_enginePhoto == null)
                throw new RawDevelopSessionException(RawDevelopSessionError.NoOpenFile, "尚未打开调色照片。");
            photo = _enginePhoto;
            openGen = _openGeneration;
            photoToken = _photoCts.Token;
            resolvedView = view ?? _view;
            resolvedSpec = spec ?? _spec;
        }

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _closeCts.Token, photoToken);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(RawDevelopSession));
        }

        using (linkedCts)
        {
            var frame = await RunOnEngineAsync<RawDevelopFrame?>(() =>
            {
                lock (_stateLock)
                {
                    if (_closing || _disposed || openGen != _openGeneration || !ReferenceEquals(_enginePhoto, photo))
                        return null;
                }
                linkedCts.Token.ThrowIfCancellationRequested();
                return photo.RenderSnapshot(snapshot, resolvedView, resolvedSpec);
            }, linkedCts.Token, photo).ConfigureAwait(false);

            if (frame == null)
                throw new OperationCanceledException("会话已关闭或已切换到其它照片。", linkedCts.Token);

            lock (_stateLock)
            {
                if (!_closing && !_disposed && ReferenceEquals(_enginePhoto, photo)) _rendererAlive = true;
            }
            return frame;
        }
    }

    /// <summary>等待当前已投递的渲染与 Renderer drop 工作完成（不含之后新提交的请求）。</summary>
    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task idle;
        lock (_stateLock) idle = _renderIdleTcs.Task;
        await idle.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 捕获当前配方快照并投递到独占有界导出队列（FIFO、单消费者），返回该导出项完成后的结果任务。
    /// 快照捕获与 <see cref="IRawDevelopEnginePhoto.UsesAiDenoise"/> 检查在同一 engine gate 内完成；UsesAiDenoise 为 true 时拒绝导出。
    /// 排队背压等待与快照捕获使用链接令牌（调用方令牌 + 会话关闭 + 当前照片），关闭或调用方取消均可立即解除背压。
    /// </summary>
    public async Task<RawDevelopExportResult> EnqueueExportAsync(
        string targetPath,
        RawDevelopExportOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(options);

        ExportWorkItem item;
        await _exportEnqueueGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IRawDevelopEnginePhoto photo;
            long openGen;
            CancellationToken photoToken;
            string fullTarget = Path.GetFullPath(targetPath);
            lock (_stateLock)
            {
                ThrowIfDisposedLocked();
                if (_enginePhoto == null || _currentFile == null)
                    throw new RawDevelopSessionException(RawDevelopSessionError.NoOpenFile, "尚未打开调色照片，无法导出。");
                if (_usesAiDenoise)
                    throw new RawDevelopSessionException(
                        RawDevelopSessionError.ExportBlockedByAiDenoise,
                        "当前配方启用了 AI 降噪（UsesAiDenoise=true），不支持导出。");

                string? sourceLocal = _currentFile.TryGetLocalPath();
                if ((!string.IsNullOrEmpty(sourceLocal) && string.Equals(fullTarget, Path.GetFullPath(sourceLocal), StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(_materializedLocalPath) && string.Equals(fullTarget, Path.GetFullPath(_materializedLocalPath), StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException("导出目标不得覆盖输入 RAW 或物化源文件。", nameof(targetPath));
                }

                photo = _enginePhoto;
                openGen = _openGeneration;
                photoToken = _photoCts.Token;
            }

            CancellationTokenSource enqueueLinkedCts;
            try
            {
                enqueueLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _closeCts.Token, photoToken);
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(nameof(RawDevelopSession));
            }

            using var enqueueScope = enqueueLinkedCts;
            CancellationToken enqueueToken = enqueueLinkedCts.Token;

            var capture = await RunOnEngineAsync(() =>
            {
                bool usesAi = photo.UsesAiDenoise;
                float amount = photo.GetParameter("ai_denoise_amount");
                var snapshot = photo.GetRecipeSnapshot();
                return (usesAi, amount, snapshot);
            }, enqueueToken, photo).ConfigureAwait(false);

            lock (_stateLock)
            {
                if (openGen == _openGeneration && ReferenceEquals(_enginePhoto, photo))
                {
                    _usesAiDenoise = capture.usesAi;
                    _aiDenoiseAmount = capture.amount;
                }
            }

            if (capture.usesAi)
                throw new RawDevelopSessionException(
                    RawDevelopSessionError.ExportBlockedByAiDenoise,
                    "当前配方启用了 AI 降噪（UsesAiDenoise=true），不支持导出。");

            cancellationToken.ThrowIfCancellationRequested();

            var completion = new TaskCompletionSource<RawDevelopExportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            item = new ExportWorkItem(photo, openGen, capture.snapshot, fullTarget, options, cancellationToken, photoToken, completion);

            bool enqueued = false;
            lock (_stateLock)
            {
                if (!_closing && !_disposed)
                {
                    AddExportWorkLocked(1);
                    enqueued = true;
                }
            }
            if (!enqueued)
                throw new ObjectDisposedException(nameof(RawDevelopSession));

            try
            {
                await _exportChannel.Writer.WriteAsync(item, enqueueToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_stateLock) CompleteExportWorkLocked(1);
                throw;
            }
        }
        finally
        {
            _exportEnqueueGate.Release();
        }

        using var callerCancelReg = cancellationToken.CanBeCanceled
            ? (IDisposable)cancellationToken.Register(() =>
            {
                if (Volatile.Read(ref item.Started) == 0)
                    item.Completion.TrySetCanceled(CancellationToken.None);
            })
            : null;

        return await item.Completion.Task.ConfigureAwait(false);
    }

    public async Task WaitForExportIdleAsync(CancellationToken cancellationToken = default)
    {
        Task idle;
        lock (_stateLock) idle = _exportIdleTcs.Task;
        await idle.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // 在等 _lifecycleGate 之前就置关闭标记并取消令牌/原生在途任务，打断可能正持锁执行的物化、OpenPhoto 解码或 BeforeRender。
        TaskCompletionSource completionSource;
        IRawDevelopEnginePhoto? photo = null;
        IMaterializedFile? lease = null;
        CancellationTokenSource? photoCts = null;
        bool firstDispose;

        lock (_stateLock)
        {
            completionSource = _disposeCompletion;
            firstDispose = !_disposed;
            if (firstDispose)
            {
                _closing = true;
                _disposed = true;
                photo = _enginePhoto;
                lease = _materializedLease;
                photoCts = _photoCts;
                _enginePhoto = null;
                _materializedLease = null;
                _materializedLocalPath = null;
                _currentFile = null;
                _sidecarRef = null;
                _frame = null;
                _beforeFrame = null;
                _hasSidecar = false;
                _support = RawDevelopSupport.None;
            }
        }

        if (!firstDispose)
        {
            await completionSource.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            _memoryClient.Dispose();
            try { _closeCts.Cancel(); } catch (ObjectDisposedException) { }
            if (photoCts != null) { try { photoCts.Cancel(); } catch (ObjectDisposedException) { } }
            TryCancelOutstanding(photo, "会话关闭");
            _renderChannel.Writer.TryComplete();
            _exportChannel.Writer.TryComplete();

            await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // 在途 Open 在其 finally 内自行释放未提交的 newPhoto/newLease 后才释放 _lifecycleGate；
                // 这里只处理预关闭时已提交的 photo/lease。先收敛闸门再等待 worker 退出。
                await _exportEnqueueGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                _exportEnqueueGate.Release();

                await _editGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    try { await Task.WhenAll(_renderLoopTask, _exportLoopTask).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }

                    if (photo != null)
                        await RunOnEngineAsync(() => photo.Dispose(), CancellationToken.None, photo).ConfigureAwait(false);
                    lease?.Dispose();

                    CancellationTokenSource? currentPhotoCts;
                    lock (_stateLock) currentPhotoCts = _photoCts;
                    if (photoCts != null) { try { photoCts.Dispose(); } catch (ObjectDisposedException) { } }
                    if (currentPhotoCts != null && !ReferenceEquals(currentPhotoCts, photoCts))
                    {
                        try { currentPhotoCts.Dispose(); } catch (ObjectDisposedException) { }
                    }
                }
                finally
                {
                    _editGate.Release();
                }
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }
        catch (Exception exception)
        {
            completionSource.TrySetException(exception);
            throw;
        }

        completionSource.TrySetResult();
        GC.SuppressFinalize(this);
    }

    // ---- 内部实现 ----

    private async Task<bool> RunEditAsync(
        Func<IRawDevelopEnginePhoto, bool> operation,
        bool requireEditable,
        bool requestRenderWhenUnchanged,
        CancellationToken ct,
        string? parameterName = null)
    {
        await _editGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IRawDevelopEnginePhoto photo;
            long openGen;
            lock (_stateLock)
            {
                ThrowIfDisposedLocked();
                if (_enginePhoto == null)
                    throw new RawDevelopSessionException(RawDevelopSessionError.NoOpenFile, "尚未打开调色照片。");
                if (requireEditable && _isReadOnlyPreview)
                    throw new RawDevelopSessionException(RawDevelopSessionError.ReadOnlyPreview, "只读预览态禁止编辑；本地可写源需先调用 UnlockForEditing。");
                photo = _enginePhoto;
                openGen = _openGeneration;
            }

            string[] trackedKeys;
            lock (_stateLock) trackedKeys = _nonScalarBaselineValues.Keys.ToArray();

            var outcome = await RunOnEngineAsync(() =>
            {
                float beforeAi = photo.GetParameter("ai_denoise_amount");
                var beforeEdit = photo.GetRecipeSnapshot();
                float? beforeParam = parameterName != null ? photo.GetParameter(parameterName) : null;

                bool moved = operation(photo);

                bool canUndo = photo.CanUndo;
                bool canRedo = photo.CanRedo;
                float ai = photo.GetParameter("ai_denoise_amount");
                bool usesAiDenoise = photo.UsesAiDenoise;
                var snapshot = photo.GetRecipeSnapshot();

                var currentTracked = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (var key in trackedKeys)
                    currentTracked[key] = photo.GetParameter(key);
                if (parameterName != null)
                    currentTracked[parameterName] = photo.GetParameter(parameterName);

                return (moved, canUndo, canRedo, ai, usesAiDenoise, beforeEdit, beforeAi, snapshot, beforeParam, currentTracked);
            }, ct, photo).ConfigureAwait(false);

            lock (_stateLock)
            {
                if (openGen == _openGeneration && ReferenceEquals(_enginePhoto, photo))
                {
                    _latestRenderGeneration++;
                    _canUndo = outcome.canUndo;
                    _canRedo = outcome.canRedo;
                    _aiDenoiseAmount = outcome.ai;
                    _usesAiDenoise = outcome.usesAiDenoise;
                    _isDirty = _beforeRecipe == null || !RecipeEquals(outcome.snapshot, _beforeRecipe);

                    var stepDiff = XmpDevelopScalarReader.DiffScalarEdits(outcome.beforeEdit.Edits, outcome.snapshot.Edits);
                    bool stepJsonChanged = !string.Equals(outcome.beforeEdit.RecipeJson, outcome.snapshot.RecipeJson, StringComparison.Ordinal);
                    bool nonScalarOnlyStep = stepJsonChanged && stepDiff.Count == 0 && outcome.beforeAi == outcome.ai;

                    if (_openedRecipe != null && string.Equals(outcome.snapshot.RecipeJson, _openedRecipe.RecipeJson, StringComparison.Ordinal))
                    {
                        _nonScalarBaselineValues.Clear();
                        _unsupportedRecipeChanges = false;
                    }
                    else
                    {
                        if (nonScalarOnlyStep && parameterName != null &&
                            !_nonScalarBaselineValues.ContainsKey(parameterName) && outcome.beforeParam.HasValue)
                        {
                            _nonScalarBaselineValues[parameterName] = outcome.beforeParam.Value;
                        }

                        if (_nonScalarBaselineValues.Count > 0)
                        {
                            bool anyTrackedDiffers = false;
                            foreach (var baselinePair in _nonScalarBaselineValues)
                            {
                                if (outcome.currentTracked.TryGetValue(baselinePair.Key, out float currentValue) &&
                                    Math.Abs(currentValue - baselinePair.Value) > 1e-6f)
                                {
                                    anyTrackedDiffers = true;
                                    break;
                                }
                            }
                            _unsupportedRecipeChanges = anyTrackedDiffers;
                        }
                        else if (nonScalarOnlyStep && parameterName == null)
                        {
                            _unsupportedRecipeChanges = true;
                        }
                    }
                }
            }

            if (outcome.moved || requestRenderWhenUnchanged) RequestRender();
            RaiseStateChanged();
            return outcome.moved;
        }
        finally
        {
            _editGate.Release();
        }
    }

    private async Task<(IFolderRef? Parent, IFileRef? Sidecar)> ResolveSidecarAsync(IFileRef file, CancellationToken ct)
    {
        var parent = await file.GetParentAsync(ct).ConfigureAwait(false);
        if (parent == null) return (null, null);
        var sidecar = await parent.FindFileAsync(XmpRatingReader.SidecarName(file.Name), ct).ConfigureAwait(false);
        return (parent, sidecar);
    }

    private static async Task<byte[]> ReadPacketAsync(IFileRef sidecar, CancellationToken ct)
    {
        await using var stream = await sidecar.OpenMetadataReadAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static RawDevelopSupport BuildSupport(IFileRef file, IFolderRef? parent, IFileRef? sidecar)
    {
        bool proprietary = ProprietaryRawExtensions.Contains(Path.GetExtension(file.Name));
        string? localPath = file.TryGetLocalPath();
        bool localSource = file.Profile.Tier == StorageAccessTier.LocalFast && !string.IsNullOrEmpty(localPath);

        bool writableCapability;
        if (sidecar != null)
        {
            writableCapability = !string.IsNullOrEmpty(sidecar.TryGetLocalPath()) &&
                sidecar.Capabilities.AtomicReplace == StorageCapability.Supported;
        }
        else
        {
            writableCapability = parent != null &&
                !string.IsNullOrEmpty(parent.TryGetLocalPath()) &&
                parent.Capabilities.CreateChild == StorageCapability.Supported;
        }

        return new RawDevelopSupport(proprietary, localSource, localSource && proprietary && writableCapability);
    }

    private static bool RecipeEquals(RawDevelopRecipeSnapshot current, RawDevelopRecipeSnapshot baseline)
    {
        if (!string.Equals(current.RecipeJson, baseline.RecipeJson, StringComparison.Ordinal)) return false;
        if (current.Edits.Count != baseline.Edits.Count || current.Baseline != baseline.Baseline) return false;
        for (int i = 0; i < current.Edits.Count; i++)
            if (current.Edits[i] != baseline.Edits[i]) return false;
        return true;
    }

    private async Task RunOnEngineAsync(Action action, CancellationToken ct, IRawDevelopEnginePhoto? cancelTarget = null)
        => await RunOnEngineAsync(() =>
        {
            action();
            return true;
        }, ct, cancelTarget).ConfigureAwait(false);

    private async Task<T> RunOnEngineAsync<T>(Func<T> action, CancellationToken ct, IRawDevelopEnginePhoto? cancelTarget = null)
    {
        await _engineGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IRawDevelopEnginePhoto? photo = cancelTarget;
            if (photo == null)
            {
                lock (_stateLock) photo = _enginePhoto;
            }

            if (photo != null)
            {
                try { photo.ResetCancellation(); }
                catch (ObjectDisposedException) { }
            }
            ct.ThrowIfCancellationRequested();

            using (ct.CanBeCanceled && photo != null
                ? (IDisposable)ct.Register(static state => TryCancelOutstanding((IRawDevelopEnginePhoto)state!, "令牌取消"), photo)
                : null)
            {
                return await Task.Run(action, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _engineGate.Release();
        }
    }

    private static void TryCancelOutstanding(IRawDevelopEnginePhoto? photo, string reason)
    {
        if (photo == null) return;
        try { photo.CancelOutstanding(); }
        catch (Exception exception) { Log.LogWarning(exception, "请求取消在途原生任务失败（{Reason}）。", reason); }
    }

    private async Task RunRenderLoopAsync()
    {
        var closeToken = _closeCts.Token;
        try
        {
            while (await _renderChannel.Reader.WaitToReadAsync(closeToken).ConfigureAwait(false))
            {
                int dropCount = 0;
                int renderCount = 0;
                DrainRenderChannel(ref dropCount, ref renderCount);

                if (renderCount > 0)
                {
                    await Task.Delay(RenderDebounceInterval, closeToken).ConfigureAwait(false);
                    DrainRenderChannel(ref dropCount, ref renderCount);
                }

                if (dropCount > 0)
                {
                    await ExecuteDropOnWorkerAsync().ConfigureAwait(false);
                    lock (_stateLock) CompleteRenderItemsLocked(dropCount);
                }

                if (renderCount > 0)
                    await ExecuteRenderBatchAsync(renderCount).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (closeToken.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally
        {
            while (_renderChannel.Reader.TryRead(out _)) { }
            lock (_stateLock)
            {
                _pendingRenderItems = 0;
                _renderIdleTcs.TrySetResult();
            }
        }
    }

    private void DrainRenderChannel(ref int dropCount, ref int renderCount)
    {
        while (_renderChannel.Reader.TryRead(out var item))
        {
            if (item == RenderLoopItem.DropRenderer) dropCount++;
            else renderCount++;
        }
    }

    private async Task ExecuteDropOnWorkerAsync()
    {
        try
        {
            await _engineGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                IRawDevelopEnginePhoto? photo;
                bool active;
                lock (_stateLock)
                {
                    photo = _enginePhoto;
                    active = !_closing && !_disposed;
                }

                if (photo != null && active)
                {
                    await Task.Run(() => photo.DropRenderer(), CancellationToken.None).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_enginePhoto, photo))
                            _rendererAlive = false;
                    }
                }
            }
            finally
            {
                _engineGate.Release();
            }
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "RAW 调色 Renderer drop 执行失败。");
        }
        finally
        {
            Volatile.Write(ref _rendererDropQueued, 0);
            RaiseStateChanged();
        }
    }

    private async Task ExecuteRenderBatchAsync(int renderCount)
    {
        RawDevelopFrame? published = null;
        try
        {
            IRawDevelopEnginePhoto? photo;
            RawDevelopView view;
            RawDevelopRenderOutputSpec spec;
            long batchGen;
            long openGen;
            lock (_stateLock)
            {
                batchGen = _latestRenderGeneration;
                openGen = _openGeneration;
                photo = _enginePhoto;
                view = _view;
                spec = _spec;
            }

            if (photo != null)
            {
                var frame = await RunOnEngineAsync(() =>
                {
                    lock (_stateLock)
                    {
                        if (_closing || _disposed || openGen != _openGeneration || !ReferenceEquals(_enginePhoto, photo))
                            return null;
                    }
                    return photo.Render(view, spec);
                }, CancellationToken.None).ConfigureAwait(false);

                if (frame != null)
                {
                    lock (_stateLock)
                    {
                        if (!_closing && !_disposed && openGen == _openGeneration &&
                            ReferenceEquals(_enginePhoto, photo) && batchGen == _latestRenderGeneration)
                        {
                            _frame = frame;
                            _rendererAlive = true;
                            published = frame;
                        }
                    }
                }
            }
        }
        catch (Exception exception)
        {
            if (!_closeCts.IsCancellationRequested)
                Log.LogWarning(exception, "RAW 调色渲染批次失败。");
        }
        finally
        {
            try
            {
                if (published != null)
                {
                    RaiseFrameReady(published);
                    RaiseStateChanged();
                }
            }
            finally
            {
                lock (_stateLock) CompleteRenderItemsLocked(renderCount);
            }
        }
    }

    private async Task RunExportLoopAsync()
    {
        var closeToken = _closeCts.Token;
        try
        {
            while (await _exportChannel.Reader.WaitToReadAsync(closeToken).ConfigureAwait(false))
            {
                while (_exportChannel.Reader.TryRead(out var item))
                    await ProcessExportItemAsync(item).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (closeToken.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally
        {
            while (_exportChannel.Reader.TryRead(out var leftover))
            {
                leftover.Completion.TrySetCanceled(CancellationToken.None);
                lock (_stateLock) CompleteExportWorkLocked(1);
            }
        }
    }

    private async Task ProcessExportItemAsync(ExportWorkItem item)
    {
        try
        {
            bool cancelledBefore = item.CallerToken.IsCancellationRequested ||
                item.PhotoToken.IsCancellationRequested ||
                _closeCts.IsCancellationRequested;
            if (cancelledBefore)
            {
                item.Completion.TrySetCanceled(CancellationToken.None);
                return;
            }

            Interlocked.CompareExchange(ref item.Started, 1, 0);
            if (item.CallerToken.IsCancellationRequested || item.PhotoToken.IsCancellationRequested || _closeCts.IsCancellationRequested)
            {
                item.Completion.TrySetCanceled(CancellationToken.None);
                return;
            }

            var result = await RunOnEngineAsync(() =>
            {
                lock (_stateLock)
                {
                    if (_closing || _disposed || item.OpenGeneration != _openGeneration || !ReferenceEquals(_enginePhoto, item.Photo))
                        return null;
                }
                if (item.CallerToken.IsCancellationRequested || item.PhotoToken.IsCancellationRequested || _closeCts.IsCancellationRequested)
                    return null;
                return item.Photo.ExportSnapshot(item.Snapshot, item.TargetPath, item.Options);
            }, item.CallerToken, item.Photo).ConfigureAwait(false);

            if (result != null)
                item.Completion.TrySetResult(result);
            else
                item.Completion.TrySetCanceled(CancellationToken.None);
        }
        catch (Exception exception)
        {
            if (item.CallerToken.IsCancellationRequested || item.PhotoToken.IsCancellationRequested || _closeCts.IsCancellationRequested)
                item.Completion.TrySetCanceled(CancellationToken.None);
            else
                item.Completion.TrySetException(exception);
        }
        finally
        {
            lock (_stateLock) CompleteExportWorkLocked(1);
        }
    }

    private void RequestRendererDrop()
    {
        if (Interlocked.CompareExchange(ref _rendererDropQueued, 1, 0) != 0) return;

        bool queued = false;
        lock (_stateLock)
        {
            if (!_closing && !_disposed && _enginePhoto != null)
            {
                AddRenderWorkLocked(1);
                queued = _renderChannel.Writer.TryWrite(RenderLoopItem.DropRenderer);
                if (!queued) CompleteRenderItemsLocked(1);
            }
        }

        if (!queued)
            Volatile.Write(ref _rendererDropQueued, 0);
    }

    private long GetMemoryFootprint()
    {
        lock (_stateLock)
        {
            if (_disposed || _enginePhoto == null) return 0;
            long decoded = checked((long)_imageWidth * _imageHeight * DecodedBytesPerPixel);
            long renderer = _rendererAlive ? checked((long)_imageWidth * _imageHeight * RendererBytesPerPixel) : 0;
            long frames = (_frame?.Pixels.LongLength ?? 0) + (_beforeFrame?.Pixels.LongLength ?? 0);
            return decoded + renderer + frames;
        }
    }

    private void AddRenderWorkLocked(int count)
    {
        if (_pendingRenderItems == 0)
            _renderIdleTcs = NewIdleSource();
        _pendingRenderItems += count;
    }

    private void CompleteRenderItemsLocked(int count)
    {
        _pendingRenderItems = Math.Max(0, _pendingRenderItems - count);
        if (_pendingRenderItems == 0)
            _renderIdleTcs.TrySetResult();
    }

    private void AddExportWorkLocked(int count)
    {
        if (_pendingExports == 0)
            _exportIdleTcs = NewIdleSource();
        _pendingExports += count;
    }

    private void CompleteExportWorkLocked(int count)
    {
        _pendingExports = Math.Max(0, _pendingExports - count);
        if (_pendingExports == 0)
            _exportIdleTcs.TrySetResult();
    }

    private void ResetPhotoStateLocked()
    {
        _currentFile = null;
        _sidecarRef = null;
        _hasSidecar = false;
        _support = RawDevelopSupport.None;
        _isReadOnlyPreview = false;
        _applyResult = null;
        _frame = null;
        _beforeFrame = null;
        _beforeRecipe = null;
        _openedRecipe = null;
        _openedAiDenoiseAmount = 0f;
        _unsupportedRecipeChanges = false;
        _nonScalarBaselineValues.Clear();
        _isDirty = false;
        _canUndo = false;
        _canRedo = false;
        _aiDenoiseAmount = 0f;
        _usesAiDenoise = false;
        _imageWidth = 0;
        _imageHeight = 0;
        _rendererAlive = false;
    }

    private static TaskCompletionSource NewIdleSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource CompletedIdleSource()
    {
        var tcs = NewIdleSource();
        tcs.TrySetResult();
        return tcs;
    }

    private void RaiseFrameReady(RawDevelopFrame frame)
    {
        var handlers = FrameReady?.GetInvocationList();
        if (handlers == null) return;
        foreach (var handler in handlers)
        {
            try { ((Action<RawDevelopFrame>)handler)(frame); }
            catch (Exception exception) { Log.LogWarning(exception, "FrameReady 订阅者抛出异常。"); }
        }
    }

    private void RaiseStateChanged()
    {
        var handlers = StateChanged?.GetInvocationList();
        if (handlers == null) return;
        foreach (var handler in handlers)
        {
            try { ((Action)handler)(); }
            catch (Exception exception) { Log.LogWarning(exception, "StateChanged 订阅者抛出异常。"); }
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_stateLock) ThrowIfDisposedLocked();
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed || _closing) throw new ObjectDisposedException(nameof(RawDevelopSession));
    }
}
