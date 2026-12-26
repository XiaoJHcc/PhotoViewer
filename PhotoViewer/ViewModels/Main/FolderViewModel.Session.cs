using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main.File;

namespace PhotoViewer.ViewModels.Main;

public partial class FolderViewModel
{
    private FolderLoadSession? _committedSession;
    private readonly SessionMetadataCache _emptyMetadataCache = new();

    /// <summary>
    /// 当前会话独占的元数据缓存（诊断与验收用）；无已提交会话时回退为空缓存。
    /// 每次显式打开/刷新创建新会话与新缓存，目录切换 A → B → A 不会复用旧会话的过期元数据。
    /// </summary>
    internal SessionMetadataCache MetadataCache => _committedSession?.MetadataCache ?? _emptyMetadataCache;

    /// <summary>当前已提交会话的 sidecar 索引；单图或枚举完成前为 null。</summary>
    internal RatingSidecarIndex? CurrentSidecarIndex => _committedSession?.SidecarIndex;

    /// <summary>在评分写回/刷新前失效指定照片的会话缓存，确保下一次读取看到磁盘真值。</summary>
    internal void InvalidateMetadataCache(IEnumerable<StorageItemId> ids)
    {
        var list = ids as IList<StorageItemId> ?? ids.ToList();
        foreach (var id in list)
        {
            _committedSession?.MetadataCache.Invalidate(id);
            _activeSession?.MetadataCache.Invalidate(id);
        }
    }

    /// <summary>显式刷新时同步失效照片与已知 sidecar 的 io_cache 条目；缓存不可用不影响刷新。</summary>
    private static async Task InvalidateIoMetadataCacheAsync(
        IEnumerable<ImageFile> files,
        RatingSidecarIndex? sidecarIndex)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            ids.Add(file.File.StorageId.Value);
            foreach (var source in file.RatingSources)
            {
                if (source.Source == XmpRatingSource.Sidecar)
                    ids.Add(source.File.StorageId.Value);
            }

            if (sidecarIndex?.Find(file.Name) is { } indexedSidecar)
                ids.Add(indexedSidecar.StorageId.Value);
        }

        foreach (var id in ids)
        {
            try
            {
                await IoMetadataCacheDatabase.InvalidateStorageAsync(id, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[Folder] 失效 IO 元数据缓存失败（{Id}）：", id);
            }
        }
    }

    /// <summary>显式刷新后按磁盘真值更新 sidecar 索引，并把索引重新挂回文件对象。</summary>
    private static void ApplySidecarIndex(ImageFile file, RatingSidecarIndex? index)
    {
        if (index == null) return;
        var sidecar = file.RatingSources.FirstOrDefault(source => source.Source == XmpRatingSource.Sidecar)?.File;
        if (sidecar != null) index.Register(sidecar);
        else index.Invalidate(file.Name);
        file.RatingSidecarIndex = index;
    }

    /// <summary>
    /// 可见胶片窗变化：把尚未开跑的阶段 3 元数据读取重排为当前图 → 窗内 → 其余。
    /// 已提交会话不存在或目录已不可用时忽略。
    /// </summary>
    internal void PrioritizeBackgroundMetadata(ImageFile? current, IReadOnlyList<ImageFile> visibleWindow)
    {
        if (_disposed || IsFolderUnavailable) return;
        _committedSession?.PrioritizeBackgroundMetadata(current, visibleWindow);
    }

    /// <summary>最新一次打开会话（取消链的持有者）。</summary>
    private FolderLoadSession? _activeSession;

    /// <summary>
    /// 尚未归还访问租约的会话：在途会话 + 已发布过快照的会话。
    /// 新会话提交成功时统一归还其余会话，保证旧快照在新会话成功前不失去权限。
    /// </summary>
    private readonly List<FolderLoadSession> _liveSessions = new();

    /// <summary>
    /// 目标不在当前目录模型中时补入列表后选中；不重新枚举目录。
    /// </summary>
    private async Task<bool> AddFileToCurrentFolderAsync(IFolderRef folder, IFileRef file)
    {
        var session = BeginSession(folder, file);
        var imageFile = session.EnsureTargetImage();
        if (imageFile == null)
        {
            AbandonSession(session);
            return false;
        }

        try
        {
            await session.LoadTargetRatingAsync().ConfigureAwait(false);
            // 补入列表的文件同样要有大小/修改时间，避免排序与卡片属性空一帧。
            await Task.Run(() => imageFile.LoadBasicPropertiesAsync(session.Token), session.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AbandonSession(session);
            return false;
        }

        if (!IsSessionActive(session))
        {
            AbandonSession(session);
            return false;
        }

        await UiDispatcher.InvokeAsync(() =>
        {
            if (!IsSessionActive(session)) return;

            var files = new List<ImageFile>(_allFiles);
            if (!files.Any(candidate => candidate.File.StorageId == imageFile.File.StorageId))
            {
                files.Add(imageFile);
            }

            // 先发布补入后的快照，再对整份快照补齐元数据：前一会话的阶段 3 已被本次打开取消，
            // 不能让未读取的既有文件停在“加载中”。
            AreRatingsLoaded = false;
            PublishSnapshot(session, files, folder, folder.Name, clearThumbnails: false, retireSuperseded: true);
            _ = session.LoadBackgroundMetadataAsync(
                files,
                session.MetadataCache,
                CreateMetadataLoadedCallback(session, files));
            SetCurrentFile(ResolveTargetSelection(imageFile), session);
        });

        return IsSessionActive(session);
    }

    /// <summary>
    /// 加载文件夹内容，并可选定位到指定图片。
    /// 阶段 1 先让指定目标上屏（同目录刷新跳过），阶段 2 在后台枚举到工作列表后一次提交，
    /// 阶段 3 后台补齐属性与星级；任何阶段被后发打开取代都不发布结果。
    /// </summary>
    /// <param name="folder">要加载的文件夹</param>
    /// <param name="preferredFile">优先定位的图片;为空时打开第一张</param>
    /// <param name="targetIsExplicit">目标是调用方显式指定的文件（失败时按 OPEN-03 回退单图），而非同目录刷新沿用的当前图</param>
    /// <param name="refreshMode">
    /// 显式打开触发的刷新：跳过阶段 1 的临时单图快照；枚举失败时保留旧列表、
    /// 只刷新仍然可访问的文件并给出 STATE 提示，不把整个目录降级成单图。
    /// </param>
    /// <returns>本次打开是否已提交</returns>
    private async Task<bool> LoadFolderAsync(
        IFolderRef folder,
        IFileRef? preferredFile,
        bool targetIsExplicit,
        bool refreshMode = false)
    {
        bool recovering = IsFolderUnavailable;
        var isRefresh = HasSameStorageId(folder, _currentFolder) && _allFiles.Count > 0;
        var clearThumbnailsOnCommit = recovering || !HasSameStorageId(folder, _currentFolder);

        var session = BeginSession(folder, recovering && isRefresh ? null : preferredFile);
        var stopwatch = Stopwatch.StartNew();
        Log.LogDebug("[Folder] === BEGIN OpenFolder (tier={Tier}) ===", folder.Profile.Tier);

        // ── 阶段 1:优先显示目标图片（刷新不发布临时快照，但新目标仍先读好评分/来源） ──
        var targetFile = session.EnsureTargetImage();
        var publishTarget = targetFile != null && !isRefresh && !refreshMode && !recovering;
        var targetIsNew = preferredFile != null && FindLoadedFile(preferredFile) == null;
        if (targetFile != null && (publishTarget || targetIsNew))
        {
            try
            {
                await session.LoadTargetRatingAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AbandonSession(session);
                return false;
            }

            if (!IsSessionActive(session))
            {
                AbandonSession(session);
                return false;
            }

            if (publishTarget)
            {
                await UiDispatcher.InvokeAsync(() =>
                {
                    if (!IsSessionActive(session)) return;
                    // 目录尚未枚举，只有目标自己的评分可用：其余条件的张数不得按未读取文件推算。
                    AreRatingsLoaded = false;
                    PublishSnapshot(
                        session,
                        new List<ImageFile> { targetFile },
                        folder,
                        folder.Name,
                        clearThumbnails: false,
                        retireSuperseded: false);
                    SetCurrentFile(targetFile, session);
                });

                if (!IsSessionActive(session))
                {
                    AbandonSession(session);
                    return false;
                }

                Log.LogDebug($"[Folder] Phase1 (first image): {stopwatch.ElapsedMilliseconds}ms");
            }
        }

        // ── 阶段 2:后台枚举到工作列表 ──
        try
        {
            // 枚举的同步前导段（Provider 查询）也在后台线程，不占 UI 线程。
            await Task.Run(() => session.EnumerateAsync()).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
            AbandonSession(session);
            return false;
        }
        catch (Exception exception)
        {
            return await HandleEnumerateFailureAsync(
                session,
                folder,
                targetFile,
                targetIsExplicit,
                refreshMode,
                exception);
        }

        if (!IsSessionActive(session))
        {
            AbandonSession(session);
            return false;
        }

        Log.LogDebug($"[Folder] Phase2 (enumerate {session.WorkFiles.Count} files): {stopwatch.ElapsedMilliseconds}ms");

        var snapshot = session.WorkFiles.ToList();
        if (recovering)
        {
            try
            {
                await Task.Run(() => folder.CheckAccessAsync(session.Token), session.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                AbandonSession(session);
                return false;
            }
            catch (Exception exception)
            {
                return await HandleEnumerateFailureAsync(session, folder, targetFile, targetIsExplicit,
                    refreshMode, exception).ConfigureAwait(false);
            }
        }

        List<ImageFile>? reused = null;
        await UiDispatcher.InvokeAsync(() =>
        {
            if (!IsSessionActive(session)) return;

            // 同目录刷新：按 StorageId 复用仍存在的文件对象，保住缩略图、EXIF 与卡片身份；
            // 新出现的文件用本次枚举对象，已删除的文件自然退出列表。
            var files = snapshot;
            if (isRefresh && !recovering) files = MergeLoadedFiles(session, snapshot, out reused);

            // 显式打开/刷新/外部修订重载：按存储身份失效全部尺寸档像素并取消旧代际在途解码，
            // 必须早于当前图选择与预取启动；冷路径直接跳过，不写代际也不广播。
            BitmapLoader.InvalidateTrackedStorages(files.Select(file => file.File.StorageId.Value));

            // 复用对象重读完整磁盘元数据由本方法在返回前 await；新加入的文件仍走阶段 3 后台首读。
            var backgroundFiles = files;
            if (reused is { Count: > 0 })
            {
                var reusedSet = new HashSet<ImageFile>(reused);
                backgroundFiles = files.Where(file => !reusedSet.Contains(file)).ToList();
            }

            // 提交快照前先声明星级就绪态：未就绪时「全部」之外的条件张数不得按部分结果推算。
            AreRatingsLoaded = backgroundFiles.Count == 0;

            // 一次提交：枚举成功后才替换列表、目录名与当前照片，失败时旧快照原样保留。
            PublishSnapshot(
                session,
                files,
                folder,
                folder.Name,
                clearThumbnailsOnCommit,
                retireSuperseded: true);

            // 刷新（同目录或显式重开）以当前/目标照片为首选；目标已不在新列表时退回首项。
            var selection = recovering && isRefresh && preferredFile != null
                ? files.FirstOrDefault(file => file.File.StorageId == preferredFile.StorageId) is { } recovered
                    ? ResolveTargetSelection(recovered) : ResolveFirstFile(files)
                : ResolveCommittedSelection(files, targetFile, isRefresh || refreshMode);

            // 阶段 2 定下的当前照片不再被后续阶段改写（OPEN-02）。
            SetCurrentFile(selection, session);
            _host.PrefetchAroundCurrent();

            _ = session.LoadBackgroundMetadataAsync(
                backgroundFiles,
                session.MetadataCache,
                CreateMetadataLoadedCallback(session, backgroundFiles),
                _host.CurrentFile,
                _host.VisibleWindowAround(_host.CurrentFile));

            Log.LogDebug($"[Folder] Phase2 (UI updated): {stopwatch.ElapsedMilliseconds}ms");
        });

        // 返回前完成复用对象的属性/EXIF/评分/sidecar 重读：调用方 await 打开即可读到新值。
        if (reused is { Count: > 0 })
        {
            await ReloadRatingsAsync(session, reused).ConfigureAwait(false);
        }

        return IsSessionActive(session);
    }

    /// <summary>
    /// 阶段 3 完成后的提交回调：先置星级就绪，再批量通知星级与拍摄时间，最后重算筛选/排序/计数。
    /// 排序由同一次 <see cref="AllFilesChanged"/> 驱动的投影一起完成。
    /// </summary>
    private Func<Task> CreateMetadataLoadedCallback(FolderLoadSession session, IReadOnlyList<ImageFile> snapshot)
    {
        return async () =>
        {
            if (!IsSessionActive(session)) return;

            await UiDispatcher.InvokeAsync(() =>
            {
                if (!IsSessionActive(session)) return;

                AreRatingsLoaded = true;

                foreach (var file in snapshot)
                {
                    file.RaisePropertyChanged(nameof(file.Rating));
                    file.RaisePropertyChanged(nameof(file.PhotoDate));
                }

                AllFilesChanged?.Invoke();
            });
        };
    }

    /// <summary>
    /// 刷新被复用文件的磁盘元数据（基本属性 + 完整 EXIF + 内嵌评分 + 已存在的 sidecar）。
    /// 磁盘解析全部在后台线程完成（不能被 UI 调度器的同步前导段拖住前 8 个文件）；
    /// 后发打开接管后结果不再发布，刷新完成时统一重算筛选并刷新控制栏 EXIF。
    /// </summary>
    private Task ReloadRatingsAsync(FolderLoadSession session, IReadOnlyList<ImageFile> files)
        => ReloadMetadataAsync(files, session.Token, () => IsSessionActive(session),
            markRatingsLoaded: false, session.SidecarIndex);

    /// <summary>
    /// 没有会话的刷新（目录枚举失败后只刷新仍可访问的对象）：不取消，只受文件源释放约束。
    /// </summary>
    private Task ReloadRatingsAsync(IReadOnlyList<ImageFile> files)
        => ReloadMetadataAsync(files, CancellationToken.None, () => !_disposed,
            markRatingsLoaded: true, CurrentSidecarIndex);

    private async Task ReloadMetadataAsync(
        IReadOnlyList<ImageFile> files,
        CancellationToken token,
        Func<bool> isStillValid,
        bool markRatingsLoaded,
        RatingSidecarIndex? sidecarIndex)
    {
        // 显式刷新永远重新读盘：先失效这些文件的会话缓存与 IO 元数据缓存，避免刷新成功后又命中旧摘要。
        InvalidateMetadataCache(files.Select(file => file.File.StorageId));
        await InvalidateIoMetadataCacheAsync(files, sidecarIndex).ConfigureAwait(false);

        var profile = _currentFolder?.Profile ?? (files.Count > 0 ? files[0].File.Profile : StorageProfile.LocalFast);
        int parallelism = Math.Max(1, profile.MetadataParallelism);
        if (files.Count > 0)
        {
            // 有界工作池：按 parallel 拉取下标，避免大目录一次性创建 1000+ 个异步任务。
            int index = -1;
            async Task WorkerAsync()
            {
                while (true)
                {
                    int next = Interlocked.Increment(ref index);
                    if (next >= files.Count || !isStillValid() || token.IsCancellationRequested) return;
                    var file = files[next];
                    try
                    {
                        // Task.Run 包住整个读取：Task.Run 返回的任务在后台完成，UI 线程不做同步解析。
                        if (await Task.Run(() => file.RefreshMetadataAsync(token), token).ConfigureAwait(false))
                            ApplySidecarIndex(file, sidecarIndex);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // 后发打开已接管：旧会话的刷新结果不发布。
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception exception)
                    {
                        // 单个文件元数据不可读只记录；列表与当前照片保持刷新前状态。
                        Log.LogWarning(exception, "[Folder] 刷新元数据失败: {FileName} —", file.Name);
                    }
                }
            }

            int workerCount = Math.Min(parallelism, files.Count);
            var workers = new Task[workerCount];
            for (int i = 0; i < workers.Length; i++)
                workers[i] = Task.Run(WorkerAsync);
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (!isStillValid()) return;

        await UiDispatcher.InvokeAsync(() =>
        {
            if (!isStillValid()) return;

            // 当前照片的 EXIF 摘要与星级按钮随刷新后的数据重画。
            var current = _host.CurrentFile;
            if (current != null)
            {
                current.RaisePropertyChanged(nameof(ImageFile.PhotoDate));
                _host.RefreshCurrentFileMetadata();
            }

            // 没有并行的阶段 3 时，这次刷新本身就是全量元数据落地，可以恢复星级就绪态。
            if (markRatingsLoaded) AreRatingsLoaded = true;
            AllFilesChanged?.Invoke();
        }).ConfigureAwait(false);
    }

    /// <summary>开启新会话并把取消链指向它；已发布快照的旧会话保留访问租约。</summary>
    private FolderLoadSession BeginSession(IFolderRef? folder, IFileRef? target)
    {
        var session = new FolderLoadSession(this, folder, target);
        var previous = _activeSession;
        _activeSession = session;
        _liveSessions.Add(session);
        previous?.Cancel();
        return session;
    }

    /// <summary>新会话是否仍是当前打开且未被取消（旧结果一律不发布）。</summary>
    private bool IsSessionActive(FolderLoadSession session)
        => !_disposed && ReferenceEquals(_activeSession, session) && !session.IsCancellationRequested;

    /// <summary>
    /// 放弃一个尚未提交的会话：取消并归还租约。
    /// 已发布快照的会话保留到下一次提交，避免旧列表在其显示期间失去访问权限。
    /// </summary>
    private void AbandonSession(FolderLoadSession session)
    {
        if (!session.HasCommitted)
        {
            _liveSessions.Remove(session);
            session.Dispose();
        }

        if (ReferenceEquals(_activeSession, session))
        {
            _activeSession = null;
        }
    }

    /// <summary>新快照提交成功：归还其余会话（在途或旧快照）的访问租约。</summary>
    private void DisposeSupersededSessions(FolderLoadSession keep)
    {
        if (_liveSessions.Count <= 1) return;

        var superseded = _liveSessions.Where(session => !ReferenceEquals(session, keep)).ToList();
        foreach (var session in superseded)
        {
            _liveSessions.Remove(session);
            session.Dispose();
        }
    }
}
