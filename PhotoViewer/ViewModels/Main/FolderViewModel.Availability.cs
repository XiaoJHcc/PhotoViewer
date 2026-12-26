using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.ViewModels.Main;

public partial class FolderViewModel
{
    private readonly FolderLoadStateProjection _loadState = new();
    private FolderAvailabilityMonitor? _availability;
    private bool _reopeningFolder;

    /// <summary>STATE-05：当前已提交目录不可访问；选择新来源成功后才恢复。</summary>
    public bool IsFolderUnavailable => _loadState.IsFolderUnavailable;

    /// <summary>目录可用性变化（状态落定、依赖面板收口后触发）。</summary>
    public event Action? FolderAvailabilityChanged
    {
        add => _loadState.AvailabilityChanged += value;
        remove => _loadState.AvailabilityChanged -= value;
    }

    internal CancellationToken FolderAccessToken { get; private set; }

    /// <summary>当前文件夹名称(若为单图模式则为文件名)</summary>
    public string FolderName
    {
        get => _loadState.FolderName;
        set => _loadState.FolderName = value;
    }

    /// <summary>
    /// 当前快照的全部卡片评分是否已就绪。阶段 1 的临时单图快照与阶段 3 后台加载期间为 false，
    /// 首屏、空目录、单图模式与后台加载完成后为 true；筛选条据此隐藏未就绪的 8 个条件计数。
    /// </summary>
    public bool AreRatingsLoaded
    {
        get => _loadState.AreRatingsLoaded;
        private set => _loadState.SetRatingsLoaded(value);
    }

    public async Task ReopenFolderAsync()
    {
        if (_disposed || !IsFolderUnavailable || _reopeningFolder) return;
        _reopeningFolder = true;
        try { await OpenFilePickerAsync(pickFolder: true); }
        finally { _reopeningFolder = false; }
    }

    internal async Task CheckCurrentFolderAccessAsync()
    {
        var availability = _availability;
        if (_disposed || availability == null || IsFolderUnavailable) return;
        await availability.CheckAsync().ConfigureAwait(false);
    }

    private void SetAvailabilityMonitor(FolderLoadSession session, IFolderRef? folder)
    {
        _availability?.Dispose();
        _availability = null;
        _committedSession = session;
        if (folder == null)
        {
            FolderAccessToken = default;
            return;
        }

        _availability = new FolderAvailabilityMonitor(folder, OnFolderUnavailable);
        FolderAccessToken = _availability.AccessToken;
        _availability.Start();
    }

    /// <summary>探活判定不可用（UI 线程）：取消在途会话并让依赖面板与工具页离页。</summary>
    private void OnFolderUnavailable()
    {
        if (_disposed) return;
        _committedSession?.Cancel();
        SetFolderUnavailable(true);
    }

    private void SetFolderUnavailable(bool unavailable)
    {
        if (!_loadState.SetUnavailable(unavailable)) return;
        if (unavailable) _host.OnFolderBecameUnavailable();
        _loadState.NotifyAvailabilityChanged();
    }

    /// <summary>
    /// 优先尝试以"文件夹上下文"打开图片;父目录不可得时回退为单图模式（OPEN-03）。
    /// </summary>
    /// <param name="file">要打开的图片文件</param>
    /// <returns>本次打开是否已提交（被后发打开取代时为 false）</returns>
    private async Task<bool> OpenImageInFolderContextAsync(IFileRef file, bool refresh)
    {
        IFolderRef? folder = null;
        try
        {
            // Provider 查询在后台线程完成，不在 UI 线程做 I/O。
            folder = await Task.Run(async () => await file.GetParentAsync()).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.LogError(exception, "[Open] 获取父目录失败：{FileName} —", file.Name);
        }

        return await UiDispatcher
            .InvokeAsync(() => OpenImageInFolderContextOnUiAsync(file, folder, refresh))
            .Unwrap()
            .ConfigureAwait(false);
    }

    private async Task<bool> OpenImageInFolderContextOnUiAsync(IFileRef file, IFolderRef? folder, bool refresh)
    {
        if (_disposed) return false;

        if (folder == null)
        {
            var opened = refresh && FindLoadedFile(file) is { } loaded
                ? await ReloadFileAsync(loaded)
                : await OpenSingleImageAsync(file);
            if (opened && refresh) _host.ReportOpenFailure(StatusMessages.SinglePhotoRefreshed);
            return opened;
        }

        if (refresh)
        {
            // 只有目标父目录就是当前目录时才按“同目录刷新”处理（无临时单图快照、失败保留列表）；
            // 跨目录是显式打开：目标先上屏，枚举失败按 OPEN-03 回退单图。
            var sameFolder = HasSameStorageId(folder, _currentFolder);
            if (sameFolder && _allFiles.Count > 0)
            {
                var target = FindLoadedFile(file)?.File ?? file;
                return await LoadFolderAsync(folder, target, targetIsExplicit: false, refreshMode: true);
            }

            return await LoadFolderAsync(folder, file, targetIsExplicit: true, refreshMode: false);
        }

        if (HasSameStorageId(folder, _currentFolder) && _allFiles.Count > 0)
        {
            // 纯选中：目标已在当前目录模型中只切换，不重建目录；伴侣文件经同名组合映射到代表文件。
            var existingFile = FindLoadedFile(file);
            if (existingFile != null)
            {
                SetCurrentFile(ResolveTargetSelection(existingFile), session: null);
                return true;
            }

            return await AddFileToCurrentFolderAsync(folder, file);
        }

        return await LoadFolderAsync(folder, file, targetIsExplicit: true);
    }

    /// <summary>
    /// 以单图模式打开图片：父目录不可访问、枚举被拒或只授予单文件权限时，至少让用户看到这一张（OPEN-03）。
    /// </summary>
    private async Task<bool> OpenSingleImageAsync(IFileRef file)
    {
        var session = BeginSession(folder: null, target: file);
        var imageFile = session.EnsureTargetImage();
        if (imageFile == null)
        {
            AbandonSession(session);
            return false;
        }

        try
        {
            await session.LoadTargetRatingAsync().ConfigureAwait(false);
            // 单图也要有大小/修改时间：排序、卡片与控制栏不能空着等后续补齐。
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
            // 单图模式在提交前已读完目标星级，没有后续后台首读。
            AreRatingsLoaded = true;
            // 显式打开：失效同身份旧像素，避免展示上次会话的缓存产物。
            BitmapLoader.InvalidateStorage(imageFile.File.StorageId.Value);
            PublishSnapshot(
                session,
                new List<ImageFile> { imageFile },
                folder: null,
                folderName: imageFile.Name,
                clearThumbnails: false,
                retireSuperseded: true);
            SetCurrentFile(imageFile, session);
        });

        return IsSessionActive(session);
    }

    /// <summary>
    /// 枚举失败：显式指定的新目标回退单图模式（OPEN-03）；刷新则保留打开前的快照，
    /// 只刷新仍然可访问的文件（OPEN-02/OPEN-08），绝不整体降级为单图。
    /// </summary>
    private async Task<bool> HandleEnumerateFailureAsync(
        FolderLoadSession session,
        IFolderRef folder,
        ImageFile? targetFile,
        bool targetIsExplicit,
        bool refreshMode,
        Exception exception)
    {
        if (!IsSessionActive(session))
        {
            AbandonSession(session);
            return false;
        }

        Log.LogError(exception, "[Folder] 枚举文件夹失败 (tier={Tier})", folder.Profile.Tier);
        // STATE-02：打开失败必须让用户看见对象与原因，不能只写日志。
        _host.ReportOpenFailure(StatusMessages.FolderOpenFailed(folder.Name, exception));

        if (!ReferenceEquals(_committedSession, session) && HasSameStorageId(folder, _currentFolder)
            && StorageException.IsAvailabilityFailure(exception))
            await UiDispatcher.InvokeAsync(CheckCurrentFolderAccessAsync).Unwrap().ConfigureAwait(false);

        if (refreshMode || targetFile == null || !targetIsExplicit || IsFolderUnavailable)
        {
            // 刷新失败：旧列表、当前图、目录名与缩略图缓存原样保留；
            // 目录读不到时仍刷新当前仍可访问的对象，而不是把整个目录变成单图。
            var accessible = _allFiles;
            AbandonSession(session);
            if (!IsFolderUnavailable && accessible.Count > 0 && (refreshMode || !AreRatingsLoaded))
            {
                // 枚举失败说明旧索引可能早于磁盘现状：清空后逐文件核实 sidecar，
                // 已删除的来源不复活，新出现的来源也不漏；未就绪的星级随本次刷新补齐。
                foreach (var file in accessible) file.RatingSidecarIndex = null;
                await ReloadRatingsAsync(accessible).ConfigureAwait(false);
            }
            return false;
        }

        await UiDispatcher.InvokeAsync(() =>
        {
            if (!IsSessionActive(session)) return;
            // 回退单图模式：目标星级已在阶段 1 读完。
            AreRatingsLoaded = true;
            PublishSnapshot(
                session,
                new List<ImageFile> { targetFile },
                folder: null,
                folderName: targetFile.Name,
                clearThumbnails: false,
                retireSuperseded: true);
            SetCurrentFile(targetFile, session);
        });

        return IsSessionActive(session);
    }

    /// <summary>
    /// 单图模式重复激活：对同一对象重读基本属性、完整 EXIF、评分与 sidecar 后回到 UI 线程刷新，
    /// 不换对象、不重新 fit、不改动列表与视口；读取失败按 STATE-02/STATE-03 上报。
    /// 刷新前丢弃 sidecar 索引，强制逐文件核实存在性（删除不复活、新增不漏）。
    /// </summary>
    /// <returns>刷新是否成功（被取消或读取失败为 false）。</returns>
    private async Task<bool> ReloadFileAsync(ImageFile imageFile)
    {
        imageFile.RatingSidecarIndex = null;
        BitmapLoader.InvalidateStorage(imageFile.File.StorageId.Value);
        InvalidateMetadataCache([imageFile.File.StorageId]);
        try
        {
            if (await Task.Run(() => imageFile.RefreshMetadataAsync()).ConfigureAwait(false))
                ApplySidecarIndex(imageFile, CurrentSidecarIndex);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception)
        {
            // STATE-02/STATE-03：单图刷新失败必须有可见原因，不能只写日志。
            ReportUnexpectedOpenFailure(imageFile.Name, exception);
            return false;
        }

        if (_disposed) return false;

        await UiDispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            AreRatingsLoaded = true;
            AllFilesChanged?.Invoke();
            SetCurrentFile(imageFile, session: null);
        }).ConfigureAwait(false);
        return true;
    }

    /// <summary>在已加载集合中按存储身份查找同一个文件（StorageId 是唯一身份）。</summary>
    private ImageFile? FindLoadedFile(IFileRef file)
    {
        return _allFiles.FirstOrDefault(imageFile => imageFile.File.StorageId == file.StorageId);
    }

    /// <summary>打开链路的意外异常统一出口：日志 + STATE-03 文案（STATE-02）。</summary>
    private void ReportUnexpectedOpenFailure(string? name, Exception exception)
    {
        Log.LogError(exception, "[Open] 打开失败：{Name} —", name);
        _host.ReportOpenFailure(StatusMessages.OpenFailed(name, exception));
    }

    /// <summary>两个存储项是否指向同一个底层对象（只比较 StorageId）。</summary>
    private static bool HasSameStorageId(IStorageItemRef? left, IStorageItemRef? right)
        => left != null && right != null && left.StorageId == right.StorageId;
}
