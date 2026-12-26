using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.ViewModels.Main.File;

/// <summary>排序下拉选项(显示名 + 枚举值)</summary>
public class SortOption
{
    public string DisplayName => Value switch
    {
        SortMode.Name => Strings.Filter.SortName,
        SortMode.Date => Strings.Filter.SortDate,
        SortMode.Size => Strings.Filter.SortSize,
        SortOrder.Ascending => Strings.Filter.OrderAsc,
        SortOrder.Descending => Strings.Filter.OrderDesc,
        _ => string.Empty,
    };

    public object Value { get; set; } = null!;
}

/// <summary>排序方式</summary>
public enum SortMode { Name, Date, Rating, Size }

/// <summary>排序方向</summary>
public enum SortOrder { Ascending, Descending }

/// <summary>一次列表投影的结果：组信息与筛选排序后的代表文件列表。</summary>
/// <param name="Groups">按当前设置构建的同名合并组；每个参与分组的文件都回链到自己的组。</param>
/// <param name="Items">排序后的代表文件列表（已按格式与星级筛选）。</param>
public sealed record PhotoListProjectionResult(
    PhotoGroupMap Groups,
    IReadOnlyList<ImageFile> Items)
{
    /// <summary>
    /// 9 个星级筛选条件各自命中的卡片数（按 <see cref="PhotoGroupMap.Representatives"/> 统计，
    /// 合并组算一张，不含 FILM-06 的改星暂留项）。冲突与数字档独立计数，可重叠。
    /// </summary>
    public IReadOnlyDictionary<string, int> RatingCounts { get; init; } =
        PhotoListProjection.EmptyRatingCounts;
}

/// <summary>
/// 文件列表投影：格式过滤、同名合并、代表选择、星级筛选与排序的唯一实现。
/// 只读 <see cref="SettingsViewModel"/> 与文件对象，不持有列表状态，供
/// <see cref="ThumbnailListViewModel.ApplyFilter"/> 与打开文件求首图共用。
/// </summary>
public static class PhotoListProjection
{
    /// <summary>星级筛选键 "All"（不过滤）。</summary>
    public const string AllRatings = "All";

    private static readonly string[] RatingCountKeys =
    [
        AllRatings, "None", "Eq1", "Eq2", "Eq3", "Eq4", "Eq5", "Rejected", "Conflict",
    ];

    /// <summary>全 0 的 9 项条件计数，供筛选条初始化与空列表投影复用。</summary>
    public static IReadOnlyDictionary<string, int> EmptyRatingCounts { get; } =
        RatingCountKeys.ToFrozenDictionary(key => key, _ => 0, StringComparer.Ordinal);

    /// <summary>
    /// 计算筛选后的文件列表。除回填 <see cref="ImageFile.Group"/> 外不修改文件对象，
    /// 尤其不会写入旧的隐藏文件/隐藏星级缓存，也不会写显示名（显示名由组派生）。
    /// </summary>
    /// <param name="allFiles">全部文件（<see cref="FolderViewModel.AllFiles"/> 的快照）。</param>
    /// <param name="settings">设置来源：文件格式列表、同名合并开关。</param>
    /// <param name="ratingKeys">已选星级条件键；空或 null 即「全部」，多项按并集命中。</param>
    /// <param name="sortMode">排序方式。</param>
    /// <param name="sortOrder">排序方向。</param>
    /// <param name="retainedFile">即使被星级筛选排除也暂时保留的文件（评分后保持滚动位置）。</param>
    public static PhotoListProjectionResult Project(
        IReadOnlyList<ImageFile> allFiles,
        SettingsViewModel settings,
        IReadOnlyCollection<string>? ratingKeys = null,
        SortMode sortMode = FilterBarViewModel.DefaultSortMode,
        SortOrder sortOrder = FilterBarViewModel.DefaultSortOrder,
        ImageFile? retainedFile = null)
    {
        ArgumentNullException.ThrowIfNull(allFiles);
        ArgumentNullException.ThrowIfNull(settings);
        return Project(
            allFiles,
            settings,
            ratingKeys,
            sortMode,
            sortOrder,
            retainedFile,
            BuildFormatRules(settings));
    }

    internal static PhotoListProjectionResult Project(
        IReadOnlyList<ImageFile> allFiles,
        SettingsViewModel settings,
        IReadOnlyCollection<string>? ratingKeys,
        SortMode sortMode,
        SortOrder sortOrder,
        ImageFile? retainedFile,
        PhotoFormatRule[] formatRules)
    {
        ArgumentNullException.ThrowIfNull(allFiles);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(formatRules);

        var groups = PhotoGroupMap.Build(
            allFiles,
            settings.SameNameAsOnePhoto,
            formatRules,
            new SettingsRatingPolicySource(settings));

        return ProjectWithGroups(groups, ratingKeys, sortMode, sortOrder, retainedFile);
    }

    /// <summary>使用已构建的 <see cref="PhotoGroupMap"/> 重新投影筛选、排序与计数，不重建分组。</summary>
    internal static PhotoListProjectionResult ProjectWithGroups(
        PhotoGroupMap groups,
        IReadOnlyCollection<string>? ratingKeys,
        SortMode sortMode,
        SortOrder sortOrder,
        ImageFile? retainedFile = null)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var matcher = RatingFilterMatcher.Create(ratingKeys);
        var groupList = groups.Groups;
        var items = new List<ImageFile>(groupList.Count);
        var counter = new RatingCounter();
        for (int i = 0; i < groupList.Count; i++)
        {
            var representative = groupList[i].Representative;
            counter.Add(representative);
            if (ReferenceEquals(representative, retainedFile) || matcher.Matches(representative))
                items.Add(representative);
        }

        return new PhotoListProjectionResult(groups, SortItems(items, sortMode, sortOrder))
        {
            RatingCounts = counter.ToDictionary(),
        };
    }

    public static PhotoListProjectionResult Project(
        IReadOnlyList<ImageFile> allFiles,
        SettingsViewModel settings,
        string ratingKey,
        SortMode sortMode = FilterBarViewModel.DefaultSortMode,
        SortOrder sortOrder = FilterBarViewModel.DefaultSortOrder,
        ImageFile? retainedFile = null)
        => Project(
            allFiles,
            settings,
            ratingKey == AllRatings ? Array.Empty<string>() : [ratingKey],
            sortMode,
            sortOrder,
            retainedFile);

    /// <summary>
    /// 按筛选条口径排序（FILTER-02：名称固定用序数忽略大小写）。
    /// 供仅排序变化的路径复用，保持与 <see cref="Project"/> 同一语义。
    /// </summary>
    internal static List<ImageFile> SortItems(
        List<ImageFile> files,
        SortMode sortMode,
        SortOrder sortOrder)
    {
        IEnumerable<ImageFile> sorted = sortMode switch
        {
            SortMode.Name => sortOrder == SortOrder.Ascending
                ? files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase),

            SortMode.Date => sortOrder == SortOrder.Ascending
                ? files.OrderBy(f => f.PhotoDate ?? f.ModifiedDate ?? DateTimeOffset.MinValue)
                : files.OrderByDescending(f => f.PhotoDate ?? f.ModifiedDate ?? DateTimeOffset.MinValue),

            SortMode.Size => sortOrder == SortOrder.Ascending
                ? files.OrderBy(f => f.FileSize)
                : files.OrderByDescending(f => f.FileSize),

            _ => files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
        };
        return sorted.ToList();
    }

    /// <summary>
    /// 遍历代表文件一次，同时产出 9 个条件的命中数。数字档要求代表是 Missing 或 Rated 的数值；
    /// 冲突只看组级状态，与数字档独立统计（可重叠）。改星暂留项不参与统计。
    /// </summary>
    internal static IReadOnlyDictionary<string, int> CountRatings(IEnumerable<ImageFile> representatives)
    {
        var counter = new RatingCounter();
        foreach (var file in representatives) counter.Add(file);
        return counter.ToDictionary();
    }

    internal static IReadOnlyDictionary<string, int> CountRatings(IReadOnlyList<PhotoGroup> groups)
    {
        var counter = new RatingCounter();
        for (int i = 0; i < groups.Count; i++) counter.Add(groups[i].Representative);
        return counter.ToDictionary();
    }

    internal static bool MatchesAnyRating(ImageFile file, IReadOnlyCollection<string>? ratingKeys)
        => RatingFilterMatcher.Create(ratingKeys).Matches(file);

    internal static RatingFilterMatcher CreateRatingFilter(IReadOnlyCollection<string>? ratingKeys)
        => RatingFilterMatcher.Create(ratingKeys);

    private static bool HasNumericValue(XmpRatingState state) =>
        state is XmpRatingState.Missing or XmpRatingState.Rated;

    private struct RatingCounter
    {
        private int _all;
        private int _none;
        private int _eq1;
        private int _eq2;
        private int _eq3;
        private int _eq4;
        private int _eq5;
        private int _rejected;
        private int _conflict;

        public void Add(ImageFile file)
        {
            _all++;
            var state = file.RatingState;
            var rating = file.Rating;
            if (PhotoListProjection.HasNumericValue(state))
            {
                switch (rating)
                {
                    case 0: _none++; break;
                    case 1: _eq1++; break;
                    case 2: _eq2++; break;
                    case 3: _eq3++; break;
                    case 4: _eq4++; break;
                    case 5: _eq5++; break;
                }
            }
            else if (state == XmpRatingState.Rejected)
            {
                _rejected++;
            }

            if (file.HasRatingConflict) _conflict++;
        }

        public IReadOnlyDictionary<string, int> ToDictionary()
        {
            if (_all == 0) return PhotoListProjection.EmptyRatingCounts;
            return new Dictionary<string, int>(PhotoListProjection.RatingCountKeys.Length, StringComparer.Ordinal)
            {
                [PhotoListProjection.AllRatings] = _all,
                ["None"] = _none,
                ["Eq1"] = _eq1,
                ["Eq2"] = _eq2,
                ["Eq3"] = _eq3,
                ["Eq4"] = _eq4,
                ["Eq5"] = _eq5,
                ["Rejected"] = _rejected,
                ["Conflict"] = _conflict,
            };
        }
    }

    internal readonly struct RatingFilterMatcher
    {
        private const byte NoneBit = 1 << 0;
        private const byte Eq1Bit = 1 << 1;
        private const byte Eq2Bit = 1 << 2;
        private const byte Eq3Bit = 1 << 3;
        private const byte Eq4Bit = 1 << 4;
        private const byte Eq5Bit = 1 << 5;
        private const byte RejectedBit = 1 << 6;
        private const byte ConflictBit = 1 << 7;

        private readonly byte _bits;
        private readonly bool _all;

        private RatingFilterMatcher(bool all, byte bits)
        {
            _all = all;
            _bits = bits;
        }

        internal static RatingFilterMatcher Create(IReadOnlyCollection<string>? ratingKeys)
        {
            if (ratingKeys is not { Count: > 0 }) return new RatingFilterMatcher(all: true, bits: 0);
            bool all = false;
            byte bits = 0;
            foreach (var key in ratingKeys)
            {
                switch (key)
                {
                    case PhotoListProjection.AllRatings: all = true; break;
                    case "None": bits |= NoneBit; break;
                    case "Eq1": bits |= Eq1Bit; break;
                    case "Eq2": bits |= Eq2Bit; break;
                    case "Eq3": bits |= Eq3Bit; break;
                    case "Eq4": bits |= Eq4Bit; break;
                    case "Eq5": bits |= Eq5Bit; break;
                    case "Rejected": bits |= RejectedBit; break;
                    case "Conflict": bits |= ConflictBit; break;
                }
            }

            return new RatingFilterMatcher(all, bits);
        }

        public bool Matches(ImageFile file)
        {
            if (_all) return true;
            byte bits = _bits;
            if (bits == 0) return false;

            var state = file.RatingState;
            var rating = file.Rating;
            // 数字档只按代表文件的内嵌值命中；代表为 Invalid/Unreadable/Conflict 时不命中任何数字档。
            // 冲突是独立维度：数字命中不消除冲突，冲突也不改写数字结果。
            if (PhotoListProjection.HasNumericValue(state))
            {
                if (rating >= 0 && rating <= 5 && (bits & (1 << rating)) != 0) return true;
            }
            else if (state == XmpRatingState.Rejected && (bits & RejectedBit) != 0)
            {
                return true;
            }

            return (bits & ConflictBit) != 0 && file.HasRatingConflict;
        }
    }

    internal static PhotoFormatRule[] BuildFormatRules(SettingsViewModel settings)
    {
        var formats = settings.FileFormats;
        var rules = new PhotoFormatRule[formats.Count];
        for (int i = 0; i < formats.Count; i++)
        {
            var item = formats[i];
            var extensions = item.Extensions;
            var copied = new string[extensions.Length];
            Array.Copy(extensions, copied, extensions.Length);
            rules[i] = new PhotoFormatRule(item.Id, item.DisplayName, copied, item.IsEnabled);
        }

        return rules;
    }
}

/// <summary>生产策略来源：每次读取当前设置，组对象不固化构造期快照（EXIF-04）。</summary>
public sealed class SettingsRatingPolicySource(SettingsViewModel settings) : IRatingPolicySource
{
    public bool EnableRatingDatabase => settings.EnableRatingDatabase;

    public RatingDatabaseWriteMode RatingDatabaseWriteMode => settings.RatingDatabaseWriteMode;
}
