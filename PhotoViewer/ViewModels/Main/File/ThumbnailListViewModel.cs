using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Settings;
using RatingDbWriteMode = PhotoViewer.Core.Settings.RatingDatabaseWriteMode;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 主缩略图列表的视图模型。
/// 职责:筛选/排序文件源、提供 <see cref="FilteredFiles"/> 给 UI、调度可见区域的缩略图加载与位图预取。
/// </summary>
public class ThumbnailListViewModel : ReactiveObject, IDisposable
{
    private readonly IFilePaneHost _host;
    private readonly IFolderSource _folder;
    private readonly FilterBarViewModel _filter;
    private readonly Dictionary<string, ImageFile> _filesByStorageId = new(StringComparer.Ordinal);

    private List<ImageFile> _filteredFiles = new();
    /// <summary>
    /// 筛选后的文件列表,绑定到主缩略图列表的 ItemsSource。
    /// 每次重新赋值时通知 UI 整体刷新(原子替换,避免逐条 Add 的 N 次 CollectionChanged)。
    /// </summary>
    public List<ImageFile> FilteredFiles
    {
        get => _filteredFiles;
        private set => this.RaiseAndSetIfChanged(ref _filteredFiles, value);
    }

    /// <summary>最近一次筛选构建的组信息，用于把当前文件映射回代表文件。</summary>
    private PhotoGroupMap _groups = PhotoGroupMap.Empty;

    /// <summary>最近一次构建 <see cref="_groups"/> 时的分组输入快照，供筛选/排序变化时复用。</summary>
    private IReadOnlyList<ImageFile>? _groupedSource;
    private int _groupedSourceCount;
    private bool _groupedSameName;
    private bool _groupedEnableRatingDatabase;
    private RatingDbWriteMode _groupedWriteMode;
    private PhotoFormatRule[]? _groupedFormats;

    internal PhotoGroupMap Groups => _groups;

    /// <summary>当前布局是否为行布局（分栏位于上下，影响列表方向、滚动条朝向、对齐方式）</summary>
    public bool IsRowLayout => _host.IsRowLayout;

    /// <summary>设置引用,用于绑定 ShowRating 等</summary>
    public SettingsViewModel Settings => _host.Settings;

    /// <summary>滚动到当前图片的事件,由 View 订阅</summary>
    public event Action? ScrollToCurrentRequested;

    internal event Action? FilterProjectionChanged;

    private readonly BitmapPrefetcher _bitmapPrefetcher;
    private readonly PrefetchSettingsSource _prefetchSettingsSource;
    private bool _disposed;

    /// <summary>本列表的缩略图会话令牌；停止加载时取消并换新，只影响自身提交的工作。</summary>
    private CancellationTokenSource _thumbnailSession = new();
    private ImageFile? _metadataPriorityCurrent;
    private ImageFile[] _metadataVisibleFiles = [];
    private int _metadataVisibleFirst = -1;
    private int _metadataVisibleLast = -1;

    /// <summary>
    /// 最近浏览过的路径 LRU(新→旧),容量 = 预取前后窗口之和,用于淘汰保留排名的 ②/⑤/⑦。
    /// </summary>
    private readonly List<string> _recentViewedPaths = new();

    /// <summary>上一次 CurrentFile 在筛选列表中的索引(用于推导翻页方向;-1 = 无历史)。</summary>
    private int _lastCurrentIndex = -1;

    /// <summary>
    /// 被保留的文件:改星级导致不再符合筛选条件时,暂时保留在列表中,
    /// 待用户切走后再移除,避免丢失滚动进度。
    /// </summary>
    private ImageFile? _retainedFile;

    /// <summary>
    /// 当前照片仍在新筛选结果中时的旧列表快照与索引，供当前照片被筛掉后定位上一张/下一张。
    /// 连续改筛选时保留最近一次仍包含当前照片的列表，锚点语义始终指向它被排除前的位置。
    /// </summary>
    private List<ImageFile>? _anchorSnapshot;
    private int _anchorIndex = -1;

    /// <summary>
    /// 构造主缩略图列表视图模型。
    /// </summary>
    /// <param name="host">组合根端口，用于读取布局/设置与切换当前照片</param>
    /// <param name="folder">文件源端口</param>
    /// <param name="filter">筛选条视图模型</param>
    public ThumbnailListViewModel(IFilePaneHost host, IFolderSource folder, FilterBarViewModel filter)
    {
        _host = host;
        _folder = folder;
        _filter = filter;

        _filter.BindFilteredCountProvider(() => _filteredFiles.Count);

        _host.IsRowLayoutChanged
            .Subscribe(_ => this.RaisePropertyChanged(nameof(IsRowLayout)));

        _host.Settings.WhenAnyValue(s => s.SelectedFormats)
            .Subscribe(_ => ApplyFilter());
        _host.Settings.WhenAnyValue(s => s.SameNameAsOnePhoto)
            .Subscribe(_ => ApplyFilter());
        _host.Settings.WhenAnyValue(s => s.EnableRatingDatabase)
            .Skip(1)
            .Subscribe(_ => ApplyFilter());
        _host.Settings.WhenAnyValue(s => s.RatingDatabaseWriteMode)
            .Skip(1)
            .Subscribe(_ => ApplyFilter());
        _host.Settings.PresentationChanged += OnSettingsPresentationChanged;

        _filter.FilterChanged += OnFilterChanged;
        _filter.SortChanged += ApplySort;

        _folder.AllFilesChanged += () =>
        {
            ResetMetadataVisibleCache();
            InvalidateGroupingCache();
            ApplyFilter();
        };
        _folder.ScrollToCurrentRequested += () => ScrollToCurrentRequested?.Invoke();
        _folder.PriorityThumbnailRequested += file => QueueThumbnailLoad(file, priority: true);

        BitmapLoader.CacheStatusChanged += OnCacheStatusChanged;

        _prefetchSettingsSource = new PrefetchSettingsSource(_host.Settings);
        _bitmapPrefetcher = new BitmapPrefetcher(
            new PrefetchBrowseSource(_host, this),
            _prefetchSettingsSource,
            new PrefetchAnalysisPrewarmer());

        _host.CurrentFileChanged
            .Subscribe(file =>
            {
                // FILTER-05：切图后锚点失效，翻页重新以当前照片的列表索引为准。
                _anchorSnapshot = null;
                _anchorIndex = -1;

                // 排名先算:预取顺序与淘汰保护都取同一份排名(含翻页方向)
                UpdateRetentionRanking(file);
                _bitmapPrefetcher.PrefetchAroundCurrent();
                var metadataWindow = VisibleWindowAround(file);
                _folder.PrioritizeBackgroundMetadata(file, metadataWindow);
                _metadataPriorityCurrent = file;
                _metadataVisibleFiles = metadataWindow.ToArray();
                _metadataVisibleFirst = _metadataVisibleLast = -1;
                if (_retainedFile != null && !ReferenceEquals(file, _retainedFile))
                {
                    _retainedFile = null;
                    ApplyRatingFilterOnly();
                }
            });
    }

    /// <summary>
    /// 最近一次 CurrentFile 变化的列表索引差符号（+1 / −1）；无历史时为正向。
    /// 预取按"方向上前进的那一张优先"排序，方向上的 +1 邻居还能沿 P0 并行解码。
    /// </summary>
    public int FlipDirection { get; private set; } = 1;

    /// <summary>
    /// 当前图变更时刷新淘汰保留排名（最重要在前）:① 当前图；② 上一张浏览过的图（A/B 对比）；
    /// ③ 方向 +1；④ 反向 −1；⑤ 方向 +2；⑥ 反向 −2；⑦ 方向 +3；⑧ 反向 −3；
    /// ⑨ 其余最近浏览；⑩ 其余更远邻居按"方向上距离 d 计 d、反方向距离 d 计 2d"升序。
    /// </summary>
    private void UpdateRetentionRanking(ImageFile? currentFile)
    {
        var settings = _host.Settings;
        int backward = Math.Max(0, settings.ResolvedPreloadBackwardCount);
        int forward = Math.Max(0, settings.ResolvedPreloadForwardCount);
        int window = backward + forward;

        var files = _filteredFiles;
        int idx = currentFile == null ? -1 : files.IndexOf(currentFile);

        // 翻页方向 = 最近一次 CurrentFile 变化的列表索引差符号；无历史时保持正向
        if (idx >= 0)
        {
            if (_lastCurrentIndex >= 0 && idx != _lastCurrentIndex)
                FlipDirection = Math.Sign(idx - _lastCurrentIndex);
            _lastCurrentIndex = idx;
        }
        else if (currentFile == null)
        {
            _lastCurrentIndex = -1;
        }

        var ranking = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddPath(string path)
        {
            if (!string.IsNullOrEmpty(path) && seen.Add(path)) ranking.Add(path);
        }
        void AddFile(ImageFile? file)
        {
            if (file != null) AddPath(file.File.StorageId.Value);
        }

        var recent = new List<string>();
        if (currentFile != null)
        {
            var currentPath = currentFile.File.StorageId.Value;
            // 最近浏览 LRU:新路径置顶,容量 = 前后窗口之和(至少 1)
            _recentViewedPaths.Remove(currentPath);
            _recentViewedPaths.Insert(0, currentPath);
            int capacity = Math.Max(1, window);
            if (_recentViewedPaths.Count > capacity)
                _recentViewedPaths.RemoveRange(capacity, _recentViewedPaths.Count - capacity);
            foreach (var path in _recentViewedPaths)
                if (!string.Equals(path, currentPath, StringComparison.Ordinal)) recent.Add(path);
        }

        AddFile(currentFile);                                 // ①
        if (recent.Count > 0) AddPath(recent[0]);             // ② 上一张浏览过的图
        int direction = FlipDirection >= 0 ? 1 : -1;
        if (idx >= 0)
        {
            // ③–⑧ 核心对比窗口：方向 +1、反向 −1、方向 +2、反向 −2、方向 +3、反向 −3
            foreach (int offset in new[] { direction, -direction, 2 * direction, -2 * direction, 3 * direction, -3 * direction })
            {
                int p = idx + offset;
                if (p >= 0 && p < files.Count) AddFile(files[p]);
            }
        }
        for (int i = 1; i < recent.Count; i++) AddPath(recent[i]); // ⑨ 其余最近浏览
        if (idx >= 0)
        {
            // ⑩ 其余更远邻居:方向上距离 d 计 d,反方向距离 d 计 2d
            var neighbors = new List<(int index, int cost)>();
            for (int i = 1; i <= forward; i++)
            {
                int p = idx + i;
                if (p >= files.Count) break;
                neighbors.Add((p, direction > 0 ? i : 2 * i));
            }
            for (int i = 1; i <= backward; i++)
            {
                int p = idx - i;
                if (p < 0) break;
                neighbors.Add((p, direction > 0 ? 2 * i : i));
            }
            foreach (var neighbor in neighbors.OrderBy(n => n.cost).ThenBy(n => n.index))
                AddFile(files[neighbor.index]);
        }

        BitmapLoader.SetRetentionRanking(ranking);
    }

    /// <summary>
    /// 选中点击的图片(命令绑定)。
    /// </summary>
    /// <param name="file">被点击的缩略图项</param>
    public void SelectImageCommand(ImageFile file)
    {
        _host.CurrentFile = file;
    }

    /// <summary>
    /// 显式补触发一次当前图邻图预取(由文件源在列表补全后经组合根端口调用,
    /// 避免打开单个文件时阶段1 列表仅 1 项导致预取空跑)。
    /// </summary>
    public void TriggerPrefetchAroundCurrent() => _bitmapPrefetcher.PrefetchAroundCurrent();

    /// <summary>
    /// 当 BitmapLoader 缓存状态变化时,在 UI 线程重读对应文件的缩略图视图(淘汰回占位符,就绪上屏)。
    /// </summary>
    private void OnCacheStatusChanged(string filePath, ImageSizeClass sizeClass, bool isInCache)
    {
        if (sizeClass != ImageSizeClass.Thumb) return;
        UiDispatcher.Post(() =>
        {
            if (!_filesByStorageId.TryGetValue(filePath, out var imageFile) && _filesByStorageId.Count == 0)
            {
                imageFile = _folder.AllFiles.FirstOrDefault(
                    f => string.Equals(f.File.StorageId.Value, filePath, StringComparison.Ordinal));
            }
            imageFile?.NotifyThumbnailChanged();
        });
    }

    private void OnSettingsPresentationChanged(SettingsChangeImpact impact)
    {
        // FILM-01：一次设置提交中的文件投影变化合并为一次定位请求。
        if ((impact & SettingsChangeImpact.FileProjection) != 0) ScrollToCurrent();
    }

    private void OnFilterChanged()
    {
        // FILTER-05：改星暂留不豁免用户刚修改的筛选条件。
        _retainedFile = null;
        ApplyFilter();
        ScrollToCurrent();
        LoadVisibleThumbnailsAfterFilter();
    }

    /// <summary>
    /// 根据筛选条状态与设置重算筛选后的文件列表,并触发计数变更通知。
    /// </summary>
    public void ApplyFilter()
    {
        SyncFilesByStorageId();

        // FILTER-05：记录重算前当前照片在旧列表中的索引；只有它仍在旧列表中时才更新锚点，
        // 这样连续改筛选时锚点始终指向当前照片被排除前的位置。
        if (_host.CurrentFile is { } anchorFile)
        {
            var oldIndex = _filteredFiles.IndexOf(anchorFile);
            if (oldIndex >= 0)
            {
                _anchorSnapshot = _filteredFiles;
                _anchorIndex = oldIndex;
            }
        }

        PhotoListProjectionResult projection;
        if (CanReuseGrouping())
        {
            projection = PhotoListProjection.ProjectWithGroups(
                _groups,
                _filter.SelectedRatingFilters,
                _filter.SortMode,
                _filter.SortOrder,
                _retainedFile);
        }
        else
        {
            var settings = _host.Settings;
            var allFiles = _folder.AllFiles;
            var sameName = settings.SameNameAsOnePhoto;
            var enableRatingDatabase = settings.EnableRatingDatabase;
            var writeMode = settings.RatingDatabaseWriteMode;
            var formats = PhotoListProjection.BuildFormatRules(settings);
            projection = PhotoListProjection.Project(
                allFiles,
                settings,
                _filter.SelectedRatingFilters,
                _filter.SortMode,
                _filter.SortOrder,
                _retainedFile,
                formats);
            CaptureGroupingKey(allFiles, sameName, enableRatingDatabase, writeMode, formats);
        }

        _groups = projection.Groups;
        // FILTER-04：先提交列表与条件计数，再做后续通知，保证业务计数与列表来自同一次投影。
        FilteredFiles = projection.Items as List<ImageFile> ?? projection.Items.ToList();
        _filter.UpdateRatingCounts(projection.RatingCounts);
        FilterProjectionChanged?.Invoke();

        // 同名合并后，文件夹打开时可能把“被隐藏”的 ARW/HIF 设为 CurrentFile；
        // 主图与卡片会因此不是同一张。把当前文件映射回它所在组的代表文件。
        if (_host.CurrentFile is { } current && !_filteredFiles.Contains(current))
        {
            var representative = _groups.RepresentativeFor(current);
            if (representative != null && _filteredFiles.Contains(representative))
            {
                _host.CurrentFile = representative;
            }
        }

        _filter.RaiseFilteredCountChanged();
    }

    private bool CanReuseGrouping()
    {
        if (_groupedFormats is null) return false;
        var allFiles = _folder.AllFiles;
        if (!ReferenceEquals(_groupedSource, allFiles) || _groupedSourceCount != allFiles.Count) return false;
        var settings = _host.Settings;
        if (_groupedSameName != settings.SameNameAsOnePhoto
            || _groupedEnableRatingDatabase != settings.EnableRatingDatabase
            || _groupedWriteMode != settings.RatingDatabaseWriteMode)
        {
            return false;
        }

        return FormatsMatch(_groupedFormats, settings.FileFormats);
    }

    private void CaptureGroupingKey(
        IReadOnlyList<ImageFile> source,
        bool sameName,
        bool enableRatingDatabase,
        RatingDbWriteMode writeMode,
        PhotoFormatRule[] formats)
    {
        _groupedSource = source;
        _groupedSourceCount = source.Count;
        _groupedSameName = sameName;
        _groupedEnableRatingDatabase = enableRatingDatabase;
        _groupedWriteMode = writeMode;
        _groupedFormats = formats;
    }

    private void InvalidateGroupingCache()
    {
        _groupedSource = null;
        _groupedSourceCount = 0;
        _groupedFormats = null;
    }

    private static bool FormatsMatch(
        PhotoFormatRule[] snapshot,
        IReadOnlyList<SettingsViewModel.FileFormatItem> current)
    {
        if (snapshot.Length != current.Count) return false;
        for (int i = 0; i < snapshot.Length; i++)
        {
            var expected = snapshot[i];
            var item = current[i];
            if (expected.IsEnabled != item.IsEnabled
                || !string.Equals(expected.Id, item.Id, StringComparison.Ordinal)
                || !string.Equals(expected.DisplayName, item.DisplayName, StringComparison.Ordinal))
            {
                return false;
            }

            var expectedExtensions = expected.Extensions;
            var extensions = item.Extensions;
            if (expectedExtensions.Count != extensions.Length) return false;
            for (int j = 0; j < extensions.Length; j++)
            {
                if (!string.Equals(expectedExtensions[j], extensions[j], StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    /// <summary>与文件源当前快照同步 StorageId 索引，供缓存状态回调 O(1) 定位文件。</summary>
    private void SyncFilesByStorageId()
    {
        _filesByStorageId.Clear();
        var allFiles = _folder.AllFiles;
        for (int i = 0; i < allFiles.Count; i++)
        {
            var file = allFiles[i];
            _filesByStorageId[file.File.StorageId.Value] = file;
        }
    }

    /// <summary>
    /// 仅排序变化时调用,基于现有 FilteredFiles 重新排序。
    /// </summary>
    private void ApplySort()
    {
        // FILTER-02：遇到相同排序值时以文件源顺序为准，而非上一次选用的排序键。
        var displayed = new HashSet<ImageFile>(_filteredFiles);
        var groups = _groups.Groups;
        var sortable = new List<ImageFile>(displayed.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            var representative = groups[i].Representative;
            if (displayed.Contains(representative)) sortable.Add(representative);
        }

        var sorted = PhotoListProjection.SortItems(sortable, _filter.SortMode, _filter.SortOrder);
        if (!sorted.SequenceEqual(_filteredFiles)) FilteredFiles = sorted;
        ScrollToCurrent();
    }

    /// <summary>
    /// 对外刷新筛选(评分写入后调用)。
    /// <paramref name="retainFile"/> 非 null 时,即使该文件不再符合筛选条件也暂时保留,
    /// 待用户切走后再移除,避免丢失滚动进度。
    /// 评分不改变排序键（FILTER-02）；只按当前组集合重算条件计数与星级筛选成员，
    /// 避免在后台元数据尚未全部就绪时用半成品拍摄时间重排列表。
    /// </summary>
    public void RefreshFilters(ImageFile? retainFile = null)
    {
        _retainedFile = retainFile;
        ApplyRatingFilterOnly();
    }

    /// <summary>
    /// 仅由评分变化或暂留项移除触发的增量投影：始终更新条件张数（FILTER-04），
    /// 仅在星级筛选激活且成员集合确实变化时替换列表；不因评分触发全量重排。
    /// </summary>
    private void ApplyRatingFilterOnly()
    {
        var groups = _groups.Groups;
        int groupCount = groups.Count;
        if (groupCount == 0 && _folder.AllFiles.Count > 0)
        {
            ApplyFilter();
            return;
        }

        var counts = PhotoListProjection.CountRatings(groups);
        if (!_filter.IsRatingFilterActive && _filteredFiles.Count == groupCount)
        {
            _filter.UpdateRatingCounts(counts);
            FilterProjectionChanged?.Invoke();
            _filter.RaiseFilteredCountChanged();
            return;
        }

        var matcher = PhotoListProjection.CreateRatingFilter(_filter.SelectedRatingFilters);
        var matching = new HashSet<ImageFile>(groupCount);
        for (int i = 0; i < groupCount; i++)
        {
            var file = groups[i].Representative;
            if (ReferenceEquals(file, _retainedFile) || matcher.Matches(file))
                matching.Add(file);
        }

        if (matching.Count == _filteredFiles.Count)
        {
            bool allPresent = true;
            for (int i = 0; i < _filteredFiles.Count; i++)
            {
                if (!matching.Contains(_filteredFiles[i]))
                {
                    allPresent = false;
                    break;
                }
            }

            if (allPresent)
            {
                _filter.UpdateRatingCounts(counts);
                FilterProjectionChanged?.Invoke();
                _filter.RaiseFilteredCountChanged();
                return;
            }
        }

        if (_host.CurrentFile is { } anchorFile)
        {
            var oldIndex = _filteredFiles.IndexOf(anchorFile);
            if (oldIndex >= 0)
            {
                _anchorSnapshot = _filteredFiles;
                _anchorIndex = oldIndex;
            }
        }

        var kept = new List<ImageFile>(_filteredFiles.Count);
        for (int i = 0; i < _filteredFiles.Count; i++)
        {
            var file = _filteredFiles[i];
            if (matching.Contains(file)) kept.Add(file);
        }

        if (kept.Count == matching.Count)
        {
            FilteredFiles = kept;
        }
        else if (_folder.AreRatingsLoaded)
        {
            var sortable = new List<ImageFile>(matching.Count);
            for (int i = 0; i < groupCount; i++)
            {
                var file = groups[i].Representative;
                if (matching.Contains(file)) sortable.Add(file);
            }

            FilteredFiles = PhotoListProjection.SortItems(sortable, _filter.SortMode, _filter.SortOrder);
        }
        else
        {
            var keptSet = new HashSet<ImageFile>(kept);
            for (int i = 0; i < groupCount; i++)
            {
                var file = groups[i].Representative;
                if (matching.Contains(file) && keptSet.Add(file)) kept.Add(file);
            }

            FilteredFiles = kept;
        }

        _filter.UpdateRatingCounts(counts);
        FilterProjectionChanged?.Invoke();
        _filter.RaiseFilteredCountChanged();
    }

    /// <summary>
    /// 当前文件之前是否还存在可移动到的项。
    /// </summary>
    public bool HasPreviousFile() => ResolveMoveTarget(-1) != null;

    /// <summary>
    /// 当前文件之后是否还存在可移动到的项。
    /// </summary>
    public bool HasNextFile() => ResolveMoveTarget(1) != null;

    /// <summary>
    /// 在当前筛选结果中移动当前照片（上一张/下一张）。
    /// 当前照片已被筛选排除时，以它在重算前列表中的索引为参照，落到新列表中最近的前/后项，
    /// 不从列表首尾重新开始；端点不环绕。成功后设置 <see cref="IFilePaneHost.CurrentFile"/> 并滚动到该项。
    /// </summary>
    /// <param name="offset">方向偏移（-1 上一张，+1 下一张）。</param>
    /// <returns>是否发生了移动。</returns>
    public bool MoveCurrent(int offset)
    {
        var target = ResolveMoveTarget(offset);
        if (target == null) return false;

        _host.CurrentFile = target;
        if (!ReferenceEquals(_host.CurrentFile, target)) return false;
        ScrollToCurrent();
        return true;
    }

    /// <summary>
    /// 解析移动目标：当前照片仍在列表时取其相邻项；已不在列表时从锚点快照向 offset 方向
    /// 找第一个仍在新列表中的项。端点返回 null（不环绕）。
    /// </summary>
    private ImageFile? ResolveMoveTarget(int offset)
    {
        if (offset == 0) return null;

        var current = _host.CurrentFile;
        if (current == null || _filteredFiles.Count == 0) return null;

        int index = _filteredFiles.IndexOf(current);
        if (index >= 0)
        {
            int target = index + offset;
            if (!_folder.IsFolderUnavailable)
                return target >= 0 && target < _filteredFiles.Count ? _filteredFiles[target] : null;
            for (int i = target; i >= 0 && i < _filteredFiles.Count; i += Math.Sign(offset))
                if (HasCachedDisplay(_filteredFiles[i])) return _filteredFiles[i];
            return null;
        }

        // FILTER-05：锚点是当前照片被排除前的列表与索引；锚点自身已不在新列表，
        // 因此从相邻位置开始向目标方向查找。
        if (_anchorSnapshot == null || _anchorIndex < 0) return null;

        int step = Math.Sign(offset);
        for (int i = _anchorIndex + step; i >= 0 && i < _anchorSnapshot.Count; i += step)
        {
            var candidate = _anchorSnapshot[i];
            if (_filteredFiles.Contains(candidate) && (!_folder.IsFolderUnavailable || HasCachedDisplay(candidate)))
                return candidate;
        }

        return null;
    }

    private static bool HasCachedDisplay(ImageFile file) =>
        BitmapLoader.IsInCache(file.File.StorageId.Value, ImageSizeClass.Full) ||
        BitmapLoader.IsInCache(file.File.StorageId.Value, ImageSizeClass.Proxy);

    /// <summary>触发滚动到当前文件的事件。</summary>
    public void ScrollToCurrent() => ScrollToCurrentRequested?.Invoke();

    /// <summary>
    /// 当前图片切换后预载附近少量文件的缩略图。
    /// </summary>
    public void PreloadNearbyFiles()
    {
        if (_host.CurrentFile == null || _filteredFiles.Count == 0) return;

        var index = _filteredFiles.IndexOf(_host.CurrentFile);
        if (index < 0) return;

        var start = Math.Max(0, index - 1);
        var end = Math.Min(_filteredFiles.Count - 1, index + 1);

        for (int i = start; i <= end; i++)
        {
            var file = _filteredFiles[i];
            QueueThumbnailLoad(file, priority: i == index);
        }
    }

    /// <summary>
    /// 筛选变化后加载首屏可见缩略图。
    /// </summary>
    private void LoadVisibleThumbnailsAfterFilter()
    {
        ClearThumbnailQueue();

        var visibleRange = _filteredFiles.Take(20).ToList();
        foreach (var file in visibleRange)
        {
            if (file.Thumbnail == null && !file.IsThumbnailLoading)
            {
                QueueThumbnailLoad(file);
            }
        }
    }

    #region ThumbnailLoading

    /// <summary>
    /// 将图片的缩略图加载投递到 <see cref="DecodeScheduler"/>。
    /// 同 key 已在队/在途时由调度器去重;高优先级请求可提升队列中该项的优先级。
    /// </summary>
    /// <param name="imageFile">目标图片</param>
    /// <param name="priority">是否优先加载(P1 可见/当前;否则 P2 普通排队)</param>
    public void QueueThumbnailLoad(ImageFile imageFile, bool priority = false)
    {
        if (_folder.IsFolderUnavailable || imageFile.Thumbnail != null || imageFile.IsThumbnailLoading) return;

        var token = _thumbnailSession.Token;
        DecodeScheduler.Submit(
            imageFile.File.StorageId.Value + "#thumb",
            priority ? DecodePriority.P1_HighValue : DecodePriority.P2_Prefetch,
            _ => imageFile.LoadThumbnailAsync(token));
    }

    /// <summary>
    /// 批量加载可见区域的缩略图(全部按 P1 投递;滚走的普通排队项由调度器去重兜底,不再手动限流)。
    /// 同时把未开始的元数据首读重排到该可见窗。
    /// </summary>
    /// <param name="visibleFiles">View 上报的可见文件列表</param>
    public void LoadVisibleThumbnails(IEnumerable<ImageFile> visibleFiles)
    {
        var visible = visibleFiles as IReadOnlyList<ImageFile> ?? visibleFiles.ToList();
        foreach (var file in visible)
        {
            QueueThumbnailLoad(file, priority: true);
        }

        if (_host.CurrentFile is { } current &&
            (!ReferenceEquals(current, _metadataPriorityCurrent) || !visible.SequenceEqual(_metadataVisibleFiles)))
        {
            var window = ExpandVisibleWindow(visible);
            _folder.PrioritizeBackgroundMetadata(current, window);
            _metadataPriorityCurrent = current;
            _metadataVisibleFiles = visible.ToArray();
            _metadataVisibleFirst = _metadataVisibleLast = -1;
        }
    }

    private void ResetMetadataVisibleCache()
    {
        _metadataPriorityCurrent = null;
        _metadataVisibleFiles = [];
        _metadataVisibleFirst = _metadataVisibleLast = -1;
    }

    /// <summary>
    /// 围绕指定照片的 ±<paramref name="margin"/> 胶片窗（滚到哪就读到哪，未开始项动态前移）。
    /// </summary>
    internal IReadOnlyList<ImageFile> VisibleWindowAround(ImageFile? file, int margin = 20)
    {
        int index = file == null ? -1 : _filteredFiles.IndexOf(file);
        if (index < 0) return Array.Empty<ImageFile>();
        return ExpandVisibleWindow(index, index, margin);
    }

    /// <summary>按列表下标扩展可见窗（含 margin），返回连续切片。</summary>
    internal IReadOnlyList<ImageFile> ExpandVisibleWindow(int firstIndex, int lastIndex, int margin = 20)
    {
        if (_filteredFiles.Count == 0) return Array.Empty<ImageFile>();
        firstIndex = Math.Max(0, Math.Min(firstIndex, _filteredFiles.Count - 1) - margin);
        lastIndex = Math.Min(_filteredFiles.Count - 1, Math.Max(lastIndex, firstIndex) + margin);
        var window = new List<ImageFile>(lastIndex - firstIndex + 1);
        for (int i = firstIndex; i <= lastIndex; i++) window.Add(_filteredFiles[i]);
        return window;
    }

    private IReadOnlyList<ImageFile> ExpandVisibleWindow(IReadOnlyList<ImageFile> visibleFiles)
    {
        if (visibleFiles.Count == 0) return Array.Empty<ImageFile>();
        int first = int.MaxValue;
        int last = -1;
        foreach (var file in visibleFiles)
        {
            int index = _filteredFiles.IndexOf(file);
            if (index < 0) continue;
            if (index < first) first = index;
            if (index > last) last = index;
        }

        return last < 0 ? Array.Empty<ImageFile>() : ExpandVisibleWindow(first, last);
    }

    /// <summary>
    /// 清空调度器中本列表尚未开跑的 "#thumb" 排队项；在途项不受影响。
    /// </summary>
    public void ClearThumbnailQueue()
    {
        DecodeScheduler.PruneQueued(
            key => key.EndsWith("#thumb", StringComparison.Ordinal),
            DecodePriority.P1_HighValue);
    }

    /// <summary>
    /// 停止本列表的缩略图加载：取消并重置自身会话令牌，清理尚未开跑的 "#thumb" 排队项。
    /// 共享解码调度器与其它列表的工作保持运行；停止后新提交的缩略图任务照常调度。
    /// </summary>
    public void StopThumbnailLoading()
    {
        var previous = _thumbnailSession;
        _thumbnailSession = new CancellationTokenSource();
        previous.Cancel();
        ClearThumbnailQueue();
    }

    #endregion

    #region BitmapPrefetching

    /// <summary>
    /// View 滚动停止后上报可见范围,触发中心区域的位图预取。
    /// </summary>
    /// <param name="firstIndex">可见首项索引</param>
    /// <param name="lastIndex">可见末项索引</param>
    public void ReportVisibleRange(int firstIndex, int lastIndex)
    {
        if (firstIndex < 0 || lastIndex < firstIndex) return;
        if (_filteredFiles.Count == 0) return;
        if (firstIndex >= _filteredFiles.Count) return;
        if (lastIndex >= _filteredFiles.Count) lastIndex = _filteredFiles.Count - 1;
        if (_host.CurrentFile is { } current &&
            (!ReferenceEquals(current, _metadataPriorityCurrent) ||
             firstIndex != _metadataVisibleFirst || lastIndex != _metadataVisibleLast))
        {
            var window = ExpandVisibleWindow(firstIndex, lastIndex);
            _folder.PrioritizeBackgroundMetadata(current, window);
            _metadataPriorityCurrent = current;
            _metadataVisibleFiles = window.ToArray();
            _metadataVisibleFirst = firstIndex;
            _metadataVisibleLast = lastIndex;
        }
        _bitmapPrefetcher.PrefetchVisibleCenter(firstIndex, lastIndex);
    }

    /// <summary>
    /// 后台位图预取检查缩略图通道是否仍在繁忙,以让位于高优先级加载;原生分析栏的未提取回退同样需要它。
    /// </summary>
    public bool IsThumbnailLoadingBusy()
    {
        if (DecodeScheduler.GetQueuedCount(DecodePriority.P1_HighValue) > 0) return true;
        return _filteredFiles.Any(f => f.IsThumbnailLoading);
    }

    #endregion

    /// <summary>停止本列表的预取与缩略图会话，并释放设置端口订阅；由主视图模型关闭序列调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        BitmapLoader.CacheStatusChanged -= OnCacheStatusChanged;
        _bitmapPrefetcher.Dispose();
        _prefetchSettingsSource.Dispose();
        _thumbnailSession.Cancel();
        _thumbnailSession.Dispose();
    }
}
