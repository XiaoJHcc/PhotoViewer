using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Design;
using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main.File;

namespace PhotoViewer.ViewModels.Main;

/// <summary>
/// 文件源视图模型:仅负责打开/加载文件夹与单文件,维护 <see cref="AllFiles"/> 原始集合。
/// 筛选、排序、缩略图队列、位图预取等由 <see cref="File.ThumbnailListViewModel"/> 订阅本 VM 的事件后完成。
/// 每次打开由一次 <see cref="FolderLoadSession"/> 承担：它持有访问租约、取消源与工作列表，
/// 后发打开取消先发，只有提交成功的快照才替换 <see cref="AllFiles"/>。
/// </summary>
public partial class FolderViewModel : ReactiveObject, IDisposable, IFolderSource
{
    private static readonly ILogger Log = AppLog.For<FolderViewModel>();

    private readonly IFolderHost _host;

    /// <summary>组合根端口：打开会话经此读取设置、存储工厂与数据库来源补齐。</summary>
    internal IFolderHost Host => _host;

    private List<ImageFile> _allFiles = new();
    /// <summary>原始文件集合(未筛选、未排序),写入星级后同步刷新</summary>
    public IReadOnlyList<ImageFile> AllFiles => _allFiles;

    private IFolderRef? _currentFolder;
    /// <summary>当前已提交的图片目录;单图模式为 null。</summary>
    public IFolderRef? CurrentFolder => _currentFolder;

    // ── IFolderSource 端口：文件栏子视图模型只经这些成员读取本 VM ──

    IObservable<string> IFolderSource.FolderNameChanged => _loadState.WhenAnyValue(x => x.FolderName);

    IObservable<bool> IFolderSource.RatingsLoadedChanged => _loadState.WhenAnyValue(x => x.AreRatingsLoaded);

    string IFolderSource.FolderName => FolderName;

    bool IFolderSource.AreRatingsLoaded => AreRatingsLoaded;

    bool IFolderSource.IsFolderUnavailable => IsFolderUnavailable;

    IReadOnlyList<ImageFile> IFolderSource.AllFiles => _allFiles;

    IFolderRef? IFolderSource.CurrentFolder => _currentFolder;

    CancellationToken IFolderSource.FolderAccessToken => FolderAccessToken;

    void IFolderSource.PrioritizeBackgroundMetadata(ImageFile? current, IReadOnlyList<ImageFile> visibleWindow)
        => PrioritizeBackgroundMetadata(current, visibleWindow);

    /// <summary>原始文件集合发生变化时触发(新增/清空/重载),由 ThumbnailListViewModel 订阅以重算筛选</summary>
    public event Action? AllFilesChanged;

    /// <summary>请求 View 滚动到当前文件(事件转发给 ThumbnailListView)</summary>
    public event Action? ScrollToCurrentRequested;

    /// <summary>请求优先加载某张图的缩略图(由 ThumbnailListViewModel 订阅)</summary>
    public event Action<ImageFile>? PriorityThumbnailRequested;

    private bool _disposed;
    private int _openOperations;

    /// <summary>OPEN-01：只有尚未打开文件源且没有在途打开的首屏可通过主图点按调用选择器。</summary>
    public bool IsStartScreen => !_disposed && _openOperations == 0 && _currentFolder == null && _host.CurrentFile == null;

    /// <summary>选择器或文件源打开操作开始/结束；当前照片变化另由主 VM 通知。</summary>
    public event Action? OpenStateChanged;

    private IDisposable BeginOpen()
    {
        if (++_openOperations == 1) OpenStateChanged?.Invoke();
        return System.Reactive.Disposables.Disposable.Create(() =>
        {
            if (--_openOperations == 0 && !_disposed) OpenStateChanged?.Invoke();
        });
    }

    /// <summary>
    /// 构造文件源视图模型。
    /// </summary>
    /// <param name="host">组合根端口</param>
    internal FolderViewModel(IFolderHost host)
    {
        _host = host;
        // 状态投影是唯一持有者：转发对象自身的变更通知，外部绑定与 WhenAnyValue 仍观察本 VM。
        _loadState.PropertyChanged += (_, args) => this.RaisePropertyChanged(args.PropertyName);
    }

    /// <summary>
    /// 触发滚动到当前文件事件。
    /// </summary>
    public void ScrollToCurrent() => ScrollToCurrentRequested?.Invoke();

    /// <summary>
    /// 结束文件源生命周期：取消在途打开与后台补齐，归还全部访问租约（OPEN-08）。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _availability?.CancelAccess();
        _availability?.Dispose();
        _availability = null;
        _activeSession = null;
        foreach (var session in _liveSessions.ToList()) session.Dispose();
        _liveSessions.Clear();
    }

    ////////////////
    // 打开文件
    ////////////////

    #region OpenFile

    /// <summary>
    /// 打开文件选择器。平台通过 <see cref="IFilePickerService.PreferFolderPicker"/> 声明主入口是目录选择
    /// （触屏），否则为单文件选择；选择器自身失败经组合根以 STATE-03 提示条上报。
    /// </summary>
    /// <param name="pickFolder">显式指定文件或文件夹；为 null 时取平台默认入口。</param>
    public async Task OpenFilePickerAsync(bool? pickFolder = null)
    {
        if (_disposed) return;
        using var operation = BeginOpen();

        IFileRef? file = null;
        IFolderRef? folder = null;
        try
        {
            if (pickFolder ?? FilePicker.PreferFolderPicker)
            {
                folder = await FilePicker.PickFolderAsync(Strings.Picker.SelectFolderTitle);
            }
            else
            {
                file = await FilePicker.PickFileAsync(Strings.Picker.SelectFileTitle, GetFilePickFilters());
            }
        }
        catch (Exception exception)
        {
            // STATE-02/STATE-03：选择器失败要留下可见原因，不得静默无响应（OPEN-01）。
            Log.LogError(exception, "[Open] 选择器失败：");
            _host.ReportOpenFailure(StatusMessages.OpenFailed(null, exception));
            return;
        }

        if (folder != null)
        {
            await OpenFolderAsync(folder);
        }
        else if (file != null)
        {
            await OpenImageAsync(file);
        }
    }

    /// <summary>
    /// 打开外部传入的一组文件,优先使用首个可识别图片。
    /// </summary>
    /// <param name="files">外部传入的文件集合</param>
    /// <param name="scrollToCurrent">打开后是否滚动到当前图片</param>
    /// <param name="resetView">是否让主图回到适应态;重复外部激活同一目标时传 false</param>
    public async Task OpenExternalFilesAsync(
        IEnumerable<IFileRef> files,
        bool scrollToCurrent = true,
        bool resetView = true)
    {
        var targetFile = files.FirstOrDefault(file => IsImageFile(file.Name));
        if (targetFile == null)
        {
            return;
        }
        await OpenImageAsync(targetFile, scrollToCurrent, resetView);
    }

    /// <summary>
    /// 打开指定图片,并尽量进入其所在文件夹;若平台权限不支持,则回退为单图模式。
    /// 显式打开的图片一律重新枚举父目录（新增/删除、全部评分来源、属性与 EXIF），
    /// 当前目标只刷新不打断视口；新目标按 <paramref name="resetView"/> 回到适应态。
    /// </summary>
    /// <param name="file">要打开的图片文件</param>
    /// <param name="scrollToCurrent">打开后是否滚动到当前图片</param>
    /// <param name="resetView">是否让主图回到适应态（OPEN-05）;当前目标始终不 Fit</param>
    /// <param name="refresh">
    /// 是否重新枚举父目录并刷新元数据。显式打开默认为 true；只有确属纯选中（不重新读取磁盘）的
    /// 内部调用才显式传 false。
    /// </param>
    public async Task OpenImageAsync(IFileRef file, bool scrollToCurrent = true, bool resetView = true, bool refresh = true)
    {
        if (_disposed || !IsImageFile(file.Name))
        {
            return;
        }

        using var operation = BeginOpen();
        // OPEN-05：新目标回到适应态；当前目标（含同组伴侣）只刷新，保留当前视口。
        if (resetView && !IsCurrentTarget(file)) _host.RequestFitToView();

        try
        {
            var committed = await OpenImageInFolderContextAsync(file, refresh);
            if (committed && scrollToCurrent)
            {
                ScrollToCurrent();
            }
        }
        catch (Exception exception)
        {
            // 打开过程中的意外异常也要有可见出口，不能只写日志（STATE-02）。
            ReportUnexpectedOpenFailure(file.Name, exception);
        }
    }

    /// <summary>目标是否就是当前照片（或它的同组伴侣）：这类显式打开属于刷新，不重新 Fit。</summary>
    private bool IsCurrentTarget(IFileRef file)
    {
        var current = _host.CurrentFile;
        return current != null &&
               (HasSameStorageId(file, current.File) ||
                current.Group?.Files.Any(member => HasSameStorageId(file, member.File)) == true);
    }

    /// <summary>
    /// 打开指定文件夹,并定位到筛选后的第一张图片。
    /// </summary>
    /// <param name="folder">要打开的文件夹</param>
    /// <param name="scrollToCurrent">打开后是否滚动到当前图片</param>
    /// <param name="resetView">是否让主图回到适应态（OPEN-05）;重复外部激活同一目标时传 false</param>
    public async Task OpenFolderAsync(IFolderRef folder, bool scrollToCurrent = true, bool resetView = true)
    {
        if (_disposed) return;

        using var operation = BeginOpen();
        // 只有切到新目录才是新的观片（OPEN-05）；同目录入口重复打开属于刷新，保留视口。
        var isSameFolder = HasSameStorageId(folder, _currentFolder);
        if (resetView && !isSameFolder) _host.RequestFitToView();

        // OPEN-08：同目录重开视为刷新,以当前照片为首选目标,且保留缩略图缓存。
        var hasExistingList = isSameFolder && _allFiles.Count > 0;
        var preferredFile = hasExistingList && _host.CurrentFile != null && _allFiles.Contains(_host.CurrentFile)
            ? _host.CurrentFile.File
            : null;

        try
        {
            var committed = await LoadFolderAsync(folder, preferredFile, targetIsExplicit: false);
            if (committed && scrollToCurrent)
            {
                ScrollToCurrent();
            }
        }
        catch (Exception exception)
        {
            // 打开过程中的意外异常也要有可见出口，不能只写日志（STATE-02）。
            ReportUnexpectedOpenFailure(folder.Name, exception);
        }
    }

    /// <summary>
    /// 兼容旧调用路径:打开新图片所在文件夹。
    /// </summary>
    /// <param name="file">要打开的图片文件</param>
    public async Task LoadNewImageFolder(IFileRef file)
    {
        await OpenImageAsync(file, scrollToCurrent: false);
    }

    /// <summary>
    /// 构建文件选择器的类型过滤器(显示名 + 扩展名模式;UTI/MIME 推导在选择器实现内)。
    /// </summary>
    private List<FilePickFilter> GetFilePickFilters()
    {
        var filters = new List<FilePickFilter>
        {
            new(Strings.Picker.AllImages, _host.Settings.SelectedFormats.Select(format => $"*{format}").ToArray())
            {
                IsGenericImage = true
            }
        };

        foreach (var formatItem in _host.Settings.FileFormats.Where(f => f.IsEnabled))
        {
            filters.Add(new FilePickFilter(Strings.Picker.FormatFile(formatItem.DisplayName),
                formatItem.Extensions.Select(ext => $"*{ext}").ToArray()));
        }

        return filters;
    }

    #endregion

    /// <summary>
    /// 发布一次提交快照：替换列表、目录名与当前目录，再通知文件栏重算筛选。
    /// 调用方必须在 UI 线程且确认会话仍然有效。
    /// </summary>
    private void PublishSnapshot(
        FolderLoadSession session,
        List<ImageFile> files,
        IFolderRef? folder,
        string folderName,
        bool clearThumbnails,
        bool retireSuperseded)
    {
        _allFiles = files;
        _currentFolder = folder;
        FolderName = folderName;
        SetAvailabilityMonitor(session, retireSuperseded ? folder : null);
        foreach (var file in files) file.FolderAccessToken = FolderAccessToken;
        SetFolderUnavailable(false);

        if (clearThumbnails)
        {
            // 仅切换目录时整批释放旧缩略图（统一缓存 Thumb 档清空，不依赖淘汰）。
            BitmapLoader.ClearThumbnailClass();
        }

        session.MarkCommitted();
        AllFilesChanged?.Invoke();

        if (retireSuperseded) DisposeSupersededSessions(session);
    }

    /// <summary>
    /// 切换当前图片,并触发当前图的 EXIF 加载与缩略图优先加载。
    /// </summary>
    /// <param name="imageFile">要设为当前的图片</param>
    /// <param name="session">本次打开的会话;null 表示只是在本目录内切换</param>
    private void SetCurrentFile(ImageFile? imageFile, FolderLoadSession? session)
    {
        if (session != null && !IsSessionActive(session)) return;

        _host.CurrentFile = imageFile;
        if (imageFile == null) return;

        _ = LoadCurrentExifAsync(imageFile, session?.Token ?? CancellationToken.None);
        PriorityThumbnailRequested?.Invoke(imageFile);
    }

    /// <summary>后台读取当前图完整 EXIF，回到 UI 线程刷新控制栏；旧会话或被切走时丢弃结果。</summary>
    private async Task LoadCurrentExifAsync(ImageFile imageFile, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => imageFile.LoadExifDataAsync(), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Log.LogWarning(exception, "[Folder] 当前图 EXIF 加载失败: {ImageFileName} —", imageFile.Name);
            return;
        }

        if (cancellationToken.IsCancellationRequested) return;

        // 完整 EXIF 落地后身份才可用：补齐只读数据库来源，不改变磁盘/协议来源。
        await _host.EnsureDatabaseRatingAsync(imageFile, cancellationToken, notify: true).ConfigureAwait(false);

        await UiDispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested) return;
            if (!ReferenceEquals(_host.CurrentFile, imageFile)) return;

            imageFile.RaisePropertyChanged(nameof(imageFile.PhotoDate));
            _host.RefreshCurrentFileMetadata();
        });
    }

    /// <summary>
    /// 同目录刷新时按 StorageId 把枚举结果与已加载对象对齐：仍存在的文件复用旧对象
    /// （缩略图、EXIF、卡片身份与当前照片引用都不变），并保持旧顺序后追加新文件，
    /// 让同名合并组的代表选择（按枚举序号）在刷新前后稳定；复用对象换成本次枚举的 sidecar 索引。
    /// </summary>
    /// <param name="session">本次刷新会话（提供最新的 sidecar 索引）。</param>
    /// <param name="workFiles">本次枚举得到的文件。</param>
    /// <param name="reused">被复用的旧对象（刷新时需要重读完整元数据）。</param>
    private List<ImageFile> MergeLoadedFiles(
        FolderLoadSession session,
        IReadOnlyList<ImageFile> workFiles,
        out List<ImageFile> reused)
    {
        reused = new List<ImageFile>();
        if (_allFiles.Count == 0) return workFiles.ToList();

        var incoming = new Dictionary<StorageItemId, ImageFile>(workFiles.Count);
        foreach (var file in workFiles) incoming.TryAdd(file.File.StorageId, file);

        var merged = new List<ImageFile>(workFiles.Count);
        foreach (var file in _allFiles)
        {
            if (!incoming.Remove(file.File.StorageId, out var replacement)) continue;
            // 复用旧对象但换上本次枚举的引用：新修订快照/SAF 投影不能因复用而被丢弃。
            file.UpdateFileReference(replacement.File);
            file.RatingSidecarIndex = session.SidecarIndex;
            merged.Add(file);
            reused.Add(file);
        }

        foreach (var file in workFiles)
        {
            if (!incoming.Remove(file.File.StorageId, out _)) continue;
            merged.Add(file);
        }

        return merged;
    }

    /// <summary>
    /// 提交后的选中项：按 StorageId 映射到本次快照里的对象（刷新时即被复用的旧对象），
    /// 目标已不存在时退回枚举首项，绝不把已删除的文件留成当前照片。
    /// </summary>
    /// <param name="snapshot">本次提交的列表。</param>
    /// <param name="targetFile">首选目标。</param>
    /// <param name="fallbackWhenTargetMissing">刷新语义：目标不在快照时退回枚举首项，而不是保留悬空目标。</param>
    private ImageFile? ResolveCommittedSelection(
        IReadOnlyList<ImageFile> snapshot,
        ImageFile? targetFile,
        bool fallbackWhenTargetMissing)
    {
        var candidate = targetFile == null
            ? null
            : snapshot.FirstOrDefault(file => file.File.StorageId == targetFile.File.StorageId)
              ?? (fallbackWhenTargetMissing ? null : targetFile);
        return candidate == null ? ResolveFirstFile(snapshot) : ResolveTargetSelection(candidate);
    }

    /// <summary>
    /// 指定目标的首选选中项：同名合并时映射到列表中的代表文件；
    /// 代表文件不在当前筛选结果时仍选中目标本身（OPEN-04 目标优先）。
    /// </summary>
    private ImageFile ResolveTargetSelection(ImageFile target)
    {
        var projection = ProjectCurrent(_allFiles);
        var representative = projection.Groups.RepresentativeFor(target);
        if (representative == null) return target;
        return projection.Items.Contains(representative) ? representative : target;
    }

    /// <summary>
    /// 未指定目标时的首图：筛选后列表首项；筛选为空时回退枚举首项所属合并组的代表文件（OPEN-04）。
    /// </summary>
    private ImageFile? ResolveFirstFile(IReadOnlyList<ImageFile> files)
    {
        var projection = ProjectCurrent(files);
        var first = projection.Items.FirstOrDefault();
        if (first != null) return first;

        var enumerationFirst = files.FirstOrDefault();
        if (enumerationFirst == null) return null;
        return projection.Groups.RepresentativeFor(enumerationFirst) ?? enumerationFirst;
    }

    /// <summary>按当前筛选条与排序设置投影一组文件（与文件栏同一份实现）。</summary>
    private PhotoListProjectionResult ProjectCurrent(IReadOnlyList<ImageFile> files)
        => _host.ProjectFiles(files);

    /// <summary>
    /// 根据设置中已启用的格式判断给定文件名是否为图片。
    /// </summary>
    /// <param name="fileName">文件名(含扩展名)</param>
    public bool IsImageFile(string fileName)
    {
        if (IsHiddenFile(fileName)) return false;
        var extension = System.IO.Path.GetExtension(fileName)?.ToLowerInvariant();
        return extension != null && _host.Settings.SelectedFormats.Contains(extension);
    }

    /// <summary>
    /// 是否为隐藏文件(以点号开头)。
    /// </summary>
    public static bool IsHiddenFile(string fileName)
    {
        return fileName.StartsWith('.');
    }
}
