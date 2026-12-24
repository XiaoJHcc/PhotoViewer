using ReactiveUI;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 文件栏顶部筛选/排序控件的视图模型。
/// 仅承载筛选、排序、计数等 UI 状态；实际的筛选执行由 <see cref="ThumbnailListViewModel"/> 订阅 <see cref="FilterChanged"/> 事件后完成。
/// </summary>
public class FilterBarViewModel : ReactiveObject
{
    private readonly IFilePaneHost _host;
    private readonly IFolderSource _folder;
    private Func<int> _filteredCountProvider = () => 0;

    public const SortMode DefaultSortMode = SortMode.Date;
    public const SortOrder DefaultSortOrder = SortOrder.Ascending;

    /// <summary>排序方式下拉选项</summary>
    public List<SortOption> SortModes { get; } =
    [
        new() { Value = SortMode.Name },
        new() { Value = SortMode.Date },
        new() { Value = SortMode.Size }
    ];

    /// <summary>排序方向下拉选项</summary>
    public List<SortOption> SortOrders { get; } =
    [
        new() { Value = SortOrder.Ascending },
        new() { Value = SortOrder.Descending }
    ];

    /// <summary>星级筛选基础选项（9 项）：首项「全部」表示不限条件，其余条件可多选并按并集命中。</summary>
    public List<RatingFilterOption> RatingFilters { get; } =
    [
        new() { Key = PhotoListProjection.AllRatings },
        new() { Key = "None" },
        new() { Key = "Eq1" },
        new() { Key = "Eq2" },
        new() { Key = "Eq3" },
        new() { Key = "Eq4" },
        new() { Key = "Eq5" },
        new() { Key = "Rejected" },
        new() { Key = "Conflict" },
    ];

    /// <summary>FILTER-03：桌面端星级筛选快捷区（组内互斥，语义联动覆盖下方多选区）。</summary>
    public IReadOnlyList<RatingQuickFilterOption> DesktopRatingQuickFilters { get; } =
    [
        new(PhotoListProjection.AllRatings, []),
        new("Gte1", ["Eq1", "Eq2", "Eq3", "Eq4", "Eq5"]),
        new("Gte2", ["Eq2", "Eq3", "Eq4", "Eq5"]),
        new("Gte3", ["Eq3", "Eq4", "Eq5"]),
        new("Gte4", ["Eq4", "Eq5"]),
    ];

    /// <summary>FILTER-03：桌面端星级筛选多选区（除「全部」外的 8 个独立条件）。</summary>
    public IReadOnlyList<RatingFilterOption> DesktopRatingMultiFilters => field ??= RatingFilters
        .Where(option => option.Key != PhotoListProjection.AllRatings)
        .ToArray();

    private SortMode _sortMode = DefaultSortMode;
    public SortMode SortMode
    {
        get => _sortMode;
        set => this.RaiseAndSetIfChanged(ref _sortMode, value);
    }

    private SortOrder _sortOrder = DefaultSortOrder;
    public SortOrder SortOrder
    {
        get => _sortOrder;
        set => this.RaiseAndSetIfChanged(ref _sortOrder, value);
    }

    private IReadOnlySet<string> _selectedRatingFilters = FrozenSet<string>.Empty;

    /// <summary>已选星级条件键；空集表示「全部」，集合内容不变时不发通知。</summary>
    public IReadOnlySet<string> SelectedRatingFilters
    {
        get => _selectedRatingFilters;
        set
        {
            var next = new HashSet<string>(
                value.Where(key => key != PhotoListProjection.AllRatings
                    && RatingFilters.Exists(option => option.Key == key)),
                StringComparer.Ordinal);
            if (next.SetEquals(_selectedRatingFilters)) return;
            _selectedRatingFilters = next.ToFrozenSet(StringComparer.Ordinal);
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(SelectedRatingFilter));
            this.RaisePropertyChanged(nameof(IsRatingFilterActive));
        }
    }

    /// <summary>兼容旧平台单选入口；多选状态下返回「全部」或唯一条件。</summary>
    public string SelectedRatingFilter
    {
        get => _selectedRatingFilters.Count == 1 ? _selectedRatingFilters.Single() : PhotoListProjection.AllRatings;
        set => SelectOnlyRatingFilter(value);
    }

    /// <summary>是否有生效的星级条件。</summary>
    public bool IsRatingFilterActive => _selectedRatingFilters.Count > 0;

    public string RatingFilterSelectionText => string.Join(Strings.Filter.MultiSeparator, RatingFilters
        .Where(option => IsRatingFilterSelected(option.Key))
        .Select(option => option.DisplayName));

    /// <summary>当前已选条件恰好匹配的桌面快捷预设；不匹配任意预设时返回 null。</summary>
    public RatingQuickFilterOption? ActiveQuickRatingFilter
    {
        get
        {
            foreach (var quick in DesktopRatingQuickFilters)
            {
                if (_selectedRatingFilters.Count == quick.TargetKeys.Count
                    && quick.TargetKeys.All(_selectedRatingFilters.Contains))
                    return quick;
            }
            return null;
        }
    }

    public string RatingFilterLabel => ActiveQuickRatingFilter?.DisplayName
        ?? (_selectedRatingFilters.Count > 1 ? Strings.Filter.MultiSelect : RatingFilterSelectionText);

    /// <summary>按 key 查找桌面快捷预设；非快捷项返回 null。</summary>
    public RatingQuickFilterOption? FindQuickRatingFilter(string key)
    {
        for (int i = 0; i < DesktopRatingQuickFilters.Count; i++)
        {
            if (string.Equals(DesktopRatingQuickFilters[i].Key, key, StringComparison.Ordinal))
                return DesktopRatingQuickFilters[i];
        }
        return null;
    }

    /// <summary>读取某个星级条件或桌面快捷项的勾选态；快捷项按当前已选集合语义精确匹配。</summary>
    public bool IsRatingFilterSelected(string key)
    {
        if (FindQuickRatingFilter(key) is not null)
            return string.Equals(ActiveQuickRatingFilter?.Key, key, StringComparison.Ordinal);
        return _selectedRatingFilters.Contains(key);
    }

    /// <summary>FILTER-03：应用桌面快捷项，以对应条件集合语义覆盖下方多选区。</summary>
    public void ApplyRatingQuickFilter(string key)
    {
        var quick = FindQuickRatingFilter(key)
            ?? throw new ArgumentException($"未定义的星级快捷筛选：{key}", nameof(key));
        SelectedRatingFilters = new HashSet<string>(quick.TargetKeys, StringComparer.Ordinal);
    }

    /// <summary>切换星级条件；快捷项按语义覆盖多选区，基础多选项独立勾选/取消。</summary>
    public void ToggleRatingFilter(string key)
    {
        if (FindQuickRatingFilter(key) is not null)
        {
            ApplyRatingQuickFilter(key);
            return;
        }

        var next = new HashSet<string>(_selectedRatingFilters, StringComparer.Ordinal);
        if (!next.Remove(key)) next.Add(key);
        SelectedRatingFilters = next;
    }

    /// <summary>兼容旧的单选写回入口。</summary>
    public void SelectOnlyRatingFilter(string key)
        => SelectedRatingFilters = key == PhotoListProjection.AllRatings
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>([key], StringComparer.Ordinal);

    /// <summary>相似聚类面板是否展开；初值从 Settings 读取，变更时写回 Settings 并触发 <see cref="SimilarityPanelToggled"/>。</summary>
    public bool IsSimilarityPanelOpen
    {
        get => EditionCapabilities.HasDino && _host.Settings.SimilarityPanelExpanded;
        set
        {
            if (EditionCapabilities.HasDino && _host.Settings.SimilarityPanelExpanded != value)
            {
                _host.Settings.SimilarityPanelExpanded = value;
                this.RaisePropertyChanged();
                SimilarityPanelToggled?.Invoke(value);
            }
        }
    }

    /// <summary>当前文件夹名称（只读，从 FolderViewModel 透传）</summary>
    public string FolderName => _folder.FolderName;

    /// <summary>筛选后文件计数（由 ThumbnailListViewModel 提供）</summary>
    public int FilteredCount => _filteredCountProvider();

    /// <summary>当前快照的全部卡片评分是否已就绪；未就绪时数字档计数显示为加载态。</summary>
    public bool AreRatingsLoaded => _folder.AreRatingsLoaded;

    /// <summary>9 个星级条件的命中张数（当前投影的代表文件口径）。</summary>
    public IReadOnlyDictionary<string, int> RatingCounts { get; private set; } =
        PhotoListProjection.EmptyRatingCounts;

    /// <summary>读取某个条件或桌面快捷项的命中张数；快捷项取对应互斥数字档之和，字典缺失时返回 0。</summary>
    public int GetRatingFilterCount(string key)
    {
        if (RatingCounts.TryGetValue(key, out var count)) return count;
        if (FindQuickRatingFilter(key) is { TargetKeys.Count: > 0 } quick)
        {
            int total = 0;
            for (int i = 0; i < quick.TargetKeys.Count; i++)
                total += GetRatingFilterCount(quick.TargetKeys[i]);
            return total;
        }
        return 0;
    }

    /// <summary>
    /// 菜单显示用的命中张数：「全部」始终可用并显示数字；其余 8 项在星级未就绪时返回 null，
    /// 由各端显示加载态而不是把未读取的文件误计为 0。
    /// </summary>
    public int? GetDisplayRatingFilterCount(string key)
        => key == PhotoListProjection.AllRatings || AreRatingsLoaded
            ? GetRatingFilterCount(key)
            : null;

    /// <summary>该条件是否应显示加载态（「全部」不进入加载态）。</summary>
    public bool IsRatingFilterCountLoading(string key)
        => key != PhotoListProjection.AllRatings && !AreRatingsLoaded;

    /// <summary>由列表投影在提交筛选结果后同步写入 9 项计数；内容不变时不发通知。</summary>
    internal void UpdateRatingCounts(IReadOnlyDictionary<string, int> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var changed = counts.Count != RatingCounts.Count
            || counts.Any(pair => GetRatingFilterCount(pair.Key) != pair.Value)
            || RatingCounts.Keys.Any(key => !counts.ContainsKey(key));

        if (!changed) return;
        RatingCounts = counts;
        this.RaisePropertyChanged(nameof(RatingCounts));
    }

    /// <summary>当前布局是否为行布局（分栏位于上下，决定筛选条横排/纵排）</summary>
    public bool IsRowLayout => _host.IsRowLayout;

    /// <summary>设置引用，用于绑定显示星级开关</summary>
    public SettingsViewModel Settings => _host.Settings;

    /// <summary>排序模式或星级筛选发生变化时触发，由 ThumbnailListViewModel 订阅以重算筛选/排序</summary>
    public event Action? FilterChanged;

    /// <summary>仅排序变化时触发（可单独优化为不重算筛选）</summary>
    public event Action? SortChanged;

    /// <summary>相似聚类面板展开/关闭时触发，参数为新的展开状态。</summary>
    public event Action<bool>? SimilarityPanelToggled;

    /// <summary>
    /// 构造筛选条视图模型。
    /// </summary>
    /// <param name="host">组合根端口，用于读取布局/设置</param>
    /// <param name="folder">文件源端口，用于读取文件夹名与星级就绪态</param>
    public FilterBarViewModel(IFilePaneHost host, IFolderSource folder)
    {
        _host = host;
        _folder = folder;

        _host.IsRowLayoutChanged
            .Subscribe(_ => this.RaisePropertyChanged(nameof(IsRowLayout)));

        _folder.FolderNameChanged
            .Subscribe(_ => this.RaisePropertyChanged(nameof(FolderName)));

        _folder.RatingsLoadedChanged
            .Subscribe(_ => this.RaisePropertyChanged(nameof(AreRatingsLoaded)));

        this.WhenAnyValue(x => x.SortMode, x => x.SortOrder)
            .Skip(1)
            .Subscribe(_ => SortChanged?.Invoke());

        this.WhenAnyValue(x => x.SelectedRatingFilters)
            .Skip(1)
            .Subscribe(_ => FilterChanged?.Invoke());

        // 当 Settings 里的值被外部（如 ApplyModel）改变时，同步通知 UI
        _host.Settings.WhenAnyValue(x => x.SimilarityPanelExpanded)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(IsSimilarityPanelOpen)));
    }

    /// <summary>
    /// 由 ThumbnailListViewModel 在初始化阶段提供计数源。
    /// </summary>
    /// <param name="provider">返回当前已筛选文件数量的委托</param>
    public void BindFilteredCountProvider(Func<int> provider)
    {
        _filteredCountProvider = provider;
    }

    /// <summary>
    /// 通知筛选计数已变化，触发 UI 更新。
    /// </summary>
    public void RaiseFilteredCountChanged() => this.RaisePropertyChanged(nameof(FilteredCount));
}

/// <summary>
/// 星级筛选选项，序列化键值由 <see cref="ThumbnailListViewModel.ApplyFilter"/> 解析。
/// </summary>
public class RatingFilterOption
{
    private string? _displayName;

    public string DisplayName
    {
        get => _displayName ?? Key switch
        {
            PhotoListProjection.AllRatings => Strings.Filter.RatingAll,
            "None" => Strings.Filter.RatingNone,
            "Eq1" => Strings.Filter.RatingOne,
            "Eq2" => Strings.Filter.RatingTwo,
            "Eq3" => Strings.Filter.RatingThree,
            "Eq4" => Strings.Filter.RatingFour,
            "Eq5" => Strings.Filter.RatingFive,
            "Rejected" => Strings.Filter.RatingRejected,
            "Conflict" => Strings.Filter.RatingConflict,
            _ => Key,
        };
        set => _displayName = value;
    }

    public string Key { get; set; } = "";
}

/// <summary>
/// FILTER-03：桌面端星级筛选快捷预设，对应唯一的基础多选条件集合。
/// </summary>
public sealed record RatingQuickFilterOption(string Key, IReadOnlyList<string> TargetKeys)
{
    public string DisplayName => Key switch
    {
        PhotoListProjection.AllRatings => Strings.Filter.RatingAll,
        "Gte1" => Strings.Filter.RatingGte1,
        "Gte2" => Strings.Filter.RatingGte2,
        "Gte3" => Strings.Filter.RatingGte3,
        "Gte4" => Strings.Filter.RatingGte4,
        _ => Key,
    };
}
