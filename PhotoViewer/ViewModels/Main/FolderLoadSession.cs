using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.ViewModels.Main;

/// <summary>
/// 一次打开会话：持有本次打开的存储访问租约、取消源与工作列表。
/// 工作列表只在调用方确认提交后成为 <see cref="FolderViewModel.AllFiles"/>；
/// 后发会话经 <see cref="Cancel"/> 取代先发的枚举、属性与星级任务，旧结果不再发布。
/// </summary>
internal sealed class FolderLoadSession : IDisposable
{
    private static readonly ILogger Log = AppLog.For<FolderLoadSession>();

    private readonly FolderViewModel _owner;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<Task> _backgroundTasks = new();
    private readonly List<ImageFile> _workFiles = new();
    private readonly RatingSidecarIndex _sidecarIndex = new();
    private readonly IStorageAccessSession? _lease;
    private readonly object _queueGate = new();
    private IReadOnlyList<ImageFile> _snapshot = Array.Empty<ImageFile>();
    private HashSet<StorageItemId> _snapshotIds = new();
    private int _snapshotCursor;
    private readonly HashSet<StorageItemId> _dispatched = new();
    private readonly Queue<ImageFile> _visibleQueue = new();
    private ImageFile? _priorityCurrent;
    private bool _hasBackgroundQueue;
    private ImageFile? _targetImage;
    private bool _disposed;
    private volatile bool _enumerationCompleted;

    /// <summary>列表项共用的缩略图缓存视图：由 Core.Image 实现，列表项只消费端口。</summary>
    private static readonly BitmapListThumbnails ListThumbnails = new();

    /// <summary>本次打开会话独占的元数据缓存；目录切换、会话销毁或显式刷新后随会话释放。</summary>
    internal SessionMetadataCache MetadataCache { get; } = new();

    /// <summary>
    /// 本次打开的 sidecar 索引：只有枚举<b>成功完成</b>后才暴露；枚举前/枚举中返回 null，
    /// 让读取回退到逐文件查找，避免把尚未建好的空索引当作“目录没有 sidecar”。
    /// 单图模式恒为 null。
    /// </summary>
    internal RatingSidecarIndex? SidecarIndex =>
        Folder != null && _enumerationCompleted ? _sidecarIndex : null;

    /// <summary>创建一次打开会话，并立即取得目标文件夹（或单图模式下的文件）的访问租约。</summary>
    /// <param name="owner">发起本次打开的文件源视图模型。</param>
    /// <param name="folder">要枚举的文件夹；单图模式为 null。</param>
    /// <param name="target">本次打开希望选中的图片；可为 null。</param>
    public FolderLoadSession(FolderViewModel owner, IFolderRef? folder, IFileRef? target)
    {
        _owner = owner;
        Folder = folder;
        TargetFile = target;
        _lease = AcquireLease(folder, target);
    }

    /// <summary>本次会话要枚举的文件夹；单图模式为 null。</summary>
    public IFolderRef? Folder { get; }

    /// <summary>本次打开希望选中的图片。</summary>
    public IFileRef? TargetFile { get; }

    /// <summary>本次会话的取消令牌，贯穿枚举、属性与星级读取。</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>本次会话是否已被取消（被后发打开取代或视图模型释放）。</summary>
    public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

    /// <summary>是否已经发布过快照；已发布的会话在取消后仍需保留访问租约。</summary>
    public bool HasCommitted { get; private set; }

    /// <summary>工作列表：枚举结果与指定目标都在这里，提交前不属于 <see cref="FolderViewModel.AllFiles"/>。</summary>
    public IReadOnlyList<ImageFile> WorkFiles => _workFiles;

    /// <summary>把指定目标（若有）建成列表对象并加入工作列表；重复调用返回同一对象。</summary>
    /// <returns>目标图片对象；没有指定目标时为 null。</returns>
    public ImageFile? EnsureTargetImage()
    {
        if (TargetFile == null || _targetImage != null) return _targetImage;
        if (!_owner.IsImageFile(TargetFile.Name)) return null;
        _targetImage = new ImageFile(TargetFile, ListThumbnails)
        {
            RatingSidecarIndex = SidecarIndex,
        };
        _workFiles.Add(_targetImage);
        return _targetImage;
    }

    /// <summary>读取指定目标的星级（首张上屏前需要，保证星级筛选下的合并组代表正确）。</summary>
    public Task LoadTargetRatingAsync()
    {
        var target = _targetImage;
        return target == null ? Task.CompletedTask : target.LoadRatingOnlyAsync(Token, SidecarIndex);
    }

    /// <summary>
    /// 在后台线程枚举文件夹到工作列表：只收当前启用格式、排除点号隐藏文件，
    /// 按 <see cref="StorageItemId"/> 去重（指定目标不重复入列）。
    /// 同一次枚举顺带建立 sidecar 索引，后续评分为每个文件读取时不再查找目录。
    /// </summary>
    public async Task EnumerateAsync()
    {
        if (Folder == null) return;

        _enumerationCompleted = false;
        var token = Token;
        var seen = new HashSet<StorageItemId>(_workFiles.Select(file => file.File.StorageId));
        var enumerated = new List<ImageFile>();

        await foreach (var item in Folder.GetItemsAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (item is not IFileRef file) continue;
            // sidecar 不是照片，但它是独立评分来源：一次枚举内建好索引。
            if (_sidecarIndex.Register(file)) continue;
            if (!_owner.IsImageFile(file.Name)) continue;
            if (!seen.Add(file.StorageId))
            {
                // 指定目标已先入工作列表：补上本次枚举的文件引用，不丢弃最新属性快照/SAF 投影。
                if (_targetImage != null && _targetImage.File.StorageId == file.StorageId)
                    _targetImage.UpdateFileReference(file);
                continue;
            }
            enumerated.Add(new ImageFile(file, ListThumbnails)
            {
                RatingSidecarIndex = SidecarIndex,
            });
        }

        _workFiles.AddRange(enumerated);

        // 只有完整枚举成功后才把索引视为权威（可能为空），并把真实索引交给所有工作文件；
        // 枚举前/枚举中的读取已经按 null 回退到逐文件查找，不会漏 sidecar。
        _enumerationCompleted = true;
        foreach (var file in _workFiles)
            file.RatingSidecarIndex = _sidecarIndex;
    }

    /// <summary>
    /// 启动第三阶段：后台补齐基本属性、拍摄时间与星级（同一次读取）。
    /// 顺序为当前图 → 可见胶片窗 → 其余；可见区滚动时经 <see cref="PrioritizeBackgroundMetadata"/>
    /// 只重排尚未开跑的文件，已开跑与完成回调语义不变。
    /// </summary>
    /// <param name="snapshot">本次提交的列表快照。</param>
    /// <param name="cache">文件源持有的跨目录会话缓存；为 null 时总是读盘。</param>
    /// <param name="onCompleted">全部文件处理完成后回到 UI 线程的回调（取消时不调用）。</param>
    /// <param name="current">当前照片，作为首读优先级。</param>
    /// <param name="initialVisibleWindow">初始可见胶片窗（已含 ±20 扩展）；为空时按快照顺序。</param>
    public Task LoadBackgroundMetadataAsync(
        IReadOnlyList<ImageFile> snapshot,
        SessionMetadataCache? cache,
        Func<Task> onCompleted,
        ImageFile? current = null,
        IReadOnlyList<ImageFile>? initialVisibleWindow = null)
    {
        if (snapshot.Count == 0) return Task.CompletedTask;
        lock (_queueGate)
        {
            _hasBackgroundQueue = true;
            _snapshot = snapshot;
            _snapshotIds = new HashSet<StorageItemId>(snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++) _snapshotIds.Add(snapshot[i].File.StorageId);
            _snapshotCursor = 0;
            _dispatched.Clear();
            _visibleQueue.Clear();
            _priorityCurrent = current != null && _snapshotIds.Contains(current.File.StorageId)
                ? current
                : null;
            RebuildVisibleQueueLocked(initialVisibleWindow);
        }

        var task = Task.Run(() => LoadBackgroundMetadataCoreAsync(snapshot, cache, onCompleted));
        Track(task);
        return task;
    }

    /// <summary>
    /// 可见胶片窗变化：当前图 → 窗内（按窗内顺序）→ 其余，只调整尚未开跑的文件。
    /// 已开跑文件不受影响，取消与完成回调仍按整批处理。
    /// </summary>
    /// <param name="current">当前照片；为 null 时保持既有当前图优先级。</param>
    /// <param name="visibleWindow">可见胶片窗（调用方已按 ±20 扩展）。</param>
    internal void PrioritizeBackgroundMetadata(
        ImageFile? current,
        IReadOnlyList<ImageFile>? visibleWindow)
    {
        lock (_queueGate)
        {
            if (!_hasBackgroundQueue) return;
            if (current != null)
            {
                _priorityCurrent = _snapshotIds.Contains(current.File.StorageId)
                    && !_dispatched.Contains(current.File.StorageId)
                    ? current
                    : null;
            }
            RebuildVisibleQueueLocked(visibleWindow);
        }
    }

    /// <summary>标记本次会话的快照已发布。</summary>
    public void MarkCommitted() => HasCommitted = true;

    /// <summary>取消会话：停止枚举与后台补齐，已发布快照保留到下一次提交。</summary>
    public void Cancel()
    {
        if (_disposed) return;
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放的会话无需再取消。
        }
    }

    /// <summary>释放会话：取消在途工作并归还本次打开的访问租约。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Cancel();
        _disposed = true;
        _lease?.Dispose();
        _cancellation.Dispose();
        _backgroundTasks.Clear();
        MetadataCache.Clear();
    }

    private async Task LoadBackgroundMetadataCoreAsync(
        IReadOnlyList<ImageFile> snapshot,
        SessionMetadataCache? cache,
        Func<Task> onCompleted)
    {
        var token = Token;
        // 并发按介质画像：本地 SSD 8 路，USB/SMB 2–3 路，协议源 1 路；
        // 挂载路径只承担访问地址，介质档位由目录画像给出。
        int parallelism = ResolveMetadataParallelism(Folder?.Profile ?? snapshot[0].File.Profile);
        var workers = new Task[parallelism];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = Task.Run(() => LoadBackgroundMetadataWorkerAsync(cache));

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        if (token.IsCancellationRequested) return;

        try
        {
            await onCompleted().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "发布文件元数据失败");
        }
    }

    /// <summary>后台元数据扫描的并发上限：取当前介质的画像；非法值兜底 1。</summary>
    private static int ResolveMetadataParallelism(StorageProfile profile)
        => Math.Max(1, profile.MetadataParallelism);

    /// <summary>
    /// 后台元数据 worker：每轮取队首（当前图 → 可见窗 → 其余）。
    /// 前台有 P0 主图或 P1 可见缩略图在途/排队时暂停启动新的存储读取，
    /// 把带宽让给交互；返回后令牌可能已被后发打开取消。
    /// </summary>
    private async Task LoadBackgroundMetadataWorkerAsync(SessionMetadataCache? cache)
    {
        var token = Token;
        while (true)
        {
            try
            {
                await DecodeScheduler.WaitForForegroundIdleAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }

            ImageFile file;
            lock (_queueGate)
            {
                if (!TryDequeueLocked(out file)) return;
            }

            if (token.IsCancellationRequested) return;
            try
            {
                await file.LoadSortAndRatingAsync(token, SidecarIndex, cache).ConfigureAwait(false);
                // 身份读取完成后补齐只读数据库来源；数据库关闭时该方法立即返回，不触碰 library.db。
                await _owner.Host.EnsureDatabaseRatingAsync(file, token, notify: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "加载文件 {FileName} 元数据失败", file.Name);
            }
        }
    }

    /// <summary>
    /// 取出下一项：当前图 → 可见窗（保持窗内顺序）→ 其余（保持快照顺序）。
    /// 均摊 O(1)，每个快照内文件最多派发一次。调用方必须持有 <see cref="_queueGate"/>。
    /// </summary>
    private bool TryDequeueLocked(out ImageFile file)
    {
        if (_priorityCurrent is { } current)
        {
            _priorityCurrent = null;
            if (_dispatched.Add(current.File.StorageId))
            {
                file = current;
                return true;
            }
        }

        while (_visibleQueue.Count > 0)
        {
            var candidate = _visibleQueue.Dequeue();
            if (_dispatched.Add(candidate.File.StorageId))
            {
                file = candidate;
                return true;
            }
        }

        while (_snapshotCursor < _snapshot.Count)
        {
            var candidate = _snapshot[_snapshotCursor++];
            if (_dispatched.Add(candidate.File.StorageId))
            {
                file = candidate;
                return true;
            }
        }

        file = null!;
        return false;
    }

    /// <summary>
    /// 重建可见窗队列：只收录快照内且尚未派发的可见窗文件，保持窗内顺序。
    /// 调用方必须持有 <see cref="_queueGate"/>。
    /// </summary>
    private void RebuildVisibleQueueLocked(IReadOnlyList<ImageFile>? visibleWindow)
    {
        if (visibleWindow == null) return;
        _visibleQueue.Clear();
        for (int i = 0; i < visibleWindow.Count; i++)
        {
            var file = visibleWindow[i];
            var id = file.File.StorageId;
            if (!_snapshotIds.Contains(id) || _dispatched.Contains(id)) continue;
            _visibleQueue.Enqueue(file);
        }
    }

    private void Track(Task task)
    {
        _backgroundTasks.Add(task);
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 为本次打开建立存储访问租约。平台实现覆盖不到的存储项（如本地会话遇到 provider 项）
    /// 返回 null 而不阻断打开；其余失败交给打开流程按失败上报。
    /// </summary>
    private IStorageAccessSession? AcquireLease(IFolderRef? folder, IFileRef? target)
    {
        IStorageItemRef? root = folder != null ? folder : target;
        if (root == null) return null;

        IStorageAccessSession? lease = null;
        try
        {
            lease = _owner.Host.StorageAccess.Create(root);
            return lease;
        }
        catch (StorageException ex) when (ex.Error == StorageError.Unsupported)
        {
            lease?.Dispose();
            return null;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }
}
