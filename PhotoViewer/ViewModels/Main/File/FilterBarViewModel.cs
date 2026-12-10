using ReactiveUI;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>
/// 文件栏顶部筛选/排序控件的视图模型。
/// 仅承载筛选、排序、计数等 UI 状态；实际的筛选执行由 <see cref="ThumbnailListViewModel"/> 订阅 <see cref="FilterChanged"/> 事件后完成。
/// </summary>
public class FilterBarViewModel : ReactiveObject
{
    private readonly MainViewModel _main;
    private readonly FolderViewModel _folder;
    private Func<int> _filteredCountProvider = () => 0;

    public const SortMode DefaultSortMode = SortMode.Date;
    public const SortOrder DefaultSortOrder = SortOrder.Ascending;

    /// <summary>排序方式下拉选项</summary>
    public List<SortOption> SortModes { get; } =
    [
        new() { DisplayName = Strings.Filter.SortName, Value = SortMode.Name },
        new() { DisplayName = Strings.Filter.SortDate, Value = SortMode.Date },
        new() { DisplayName = Strings.Filter.SortSize, Value = SortMode.Size }
    ];

    /// <summary>排序方向下拉选项</summary>
    public List<SortOption> SortOrders { get; } =
    [
        new() { DisplayName = Strings.Filter.OrderAsc, Value = SortOrder.Ascending },
        new() { DisplayName = Strings.Filter.OrderDesc, Value = SortOrder.Descending }
    ];

    /// <summary>星级筛选基础选项（9 项）：首项「全部」表示不限条件，其余条件可多选并按并集命中。</summary>
    public List<RatingFilterOption> RatingFilters { get; } =
    [
        new() { DisplayName = Strings.Filter.RatingAll, Key = PhotoListProjection.AllRatings },
        new() { DisplayName = Strings.Filter.RatingNone, Key = "None" },
        new() { DisplayName = Strings.Filter.RatingOne, Key = "Eq1" },
        new() { DisplayName = Strings.Filter.RatingTwo, Key = "Eq2" },
        new() { DisplayName = Strings.Filter.RatingThree, Key = "Eq3" },
        new() { DisplayName = Strings.Filter.RatingFour, Key = "Eq4" },
        new() { DisplayName = Strings.Filter.RatingFive, Key = "Eq5" },
        new() { DisplayName = Strings.Filter.RatingRejected, Key = "Rejected" },
        new() { DisplayName = Strings.Filter.RatingConflict, Key = "Conflict" },
    ];

    /// <summary>FILTER-03：桌面端星级筛选快捷区（组内互斥，语义联动覆盖下方多选区）。</summary>
    public IReadOnlyList<RatingQuickFilterOption> DesktopRatingQuickFilters { get; } =
    [
        new(PhotoListProjection.AllRatings, Strings.Filter.RatingAll, []),
        new("Gte1", Strings.Filter.RatingGte1, ["Eq1", "Eq2", "Eq3", "Eq4", "Eq5"]),
        new("Gte2", Strings.Filter.RatingGte2, ["Eq2", "Eq3", "Eq4", "Eq5"]),
        new("Gte3", Strings.Filter.RatingGte3, ["Eq3", "Eq4", "Eq5"]),
        new("Gte4", Strings.Filter.RatingGte4, ["Eq4", "Eq5"]),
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
#if PHOTOVIEWER_DINO
        get => _main.Settings.SimilarityPanelExpanded;
#else
        get => false;
#endif
        set
        {
#if PHOTOVIEWER_DINO
            if (_main.Settings.SimilarityPanelExpanded == value) return;
            _main.Settings.SimilarityPanelExpanded = value;
            this.RaisePropertyChanged();
            SimilarityPanelToggled?.Invoke(value);
#endif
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
    public bool IsRowLayout => _main.IsRowLayout;

    /// <summary>设置引用，用于绑定显示星级开关</summary>
    public SettingsViewModel Settings => _main.Settings;

    /// <summary>排序模式或星级筛选发生变化时触发，由 ThumbnailListViewModel 订阅以重算筛选/排序</summary>
    public event Action? FilterChanged;

    /// <summary>仅排序变化时触发（可单独优化为不重算筛选）</summary>
    public event Action? SortChanged;

#if PHOTOVIEWER_DINO
    /// <summary>相似聚类面板展开/关闭时触发，参数为新的展开状态。</summary>
    public event Action<bool>? SimilarityPanelToggled;
#endif

    /// <summary>
    /// 构造筛选条视图模型。
    /// </summary>
    /// <param name="main">主视图模型，用于读取布局/设置</param>
    /// <param name="folder">文件源视图模型，用于读取文件夹名</param>
    public FilterBarViewModel(MainViewModel main, FolderViewModel folder)
    {
        _main = main;
        _folder = folder;

        _main.WhenAnyValue(x => x.IsRowLayout)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(IsRowLayout)));

        _folder.WhenAnyValue(x => x.FolderName)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(FolderName)));

        _folder.WhenAnyValue(x => x.AreRatingsLoaded)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(AreRatingsLoaded)));

        this.WhenAnyValue(x => x.SortMode, x => x.SortOrder)
            .Skip(1)
            .Subscribe(_ => SortChanged?.Invoke());

        this.WhenAnyValue(x => x.SelectedRatingFilters)
            .Skip(1)
            .Subscribe(_ => FilterChanged?.Invoke());

        // 当 Settings 里的值被外部（如 ApplyModel）改变时，同步通知 UI
        _main.Settings.WhenAnyValue(x => x.SimilarityPanelExpanded)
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
    public string DisplayName { get; set; } = "";
    public string Key { get; set; } = "";
}

/// <summary>
/// FILTER-03：桌面端星级筛选快捷预设，对应唯一的基础多选条件集合。
/// </summary>
public sealed record RatingQuickFilterOption(string Key, string DisplayName, IReadOnlyList<string> TargetKeys);
