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

        var groups = PhotoGroupMap.Build(
            allFiles,
            settings.SameNameAsOnePhoto,
            BuildFormatRules(settings),
            new SettingsRatingPolicySource(settings));

        var items = groups.Representatives
            .Where(file => ReferenceEquals(file, retainedFile) || MatchesAnyRating(file, ratingKeys))
            .ToList();

        return new PhotoListProjectionResult(groups, SortItems(items, sortMode, sortOrder))
        {
            RatingCounts = CountRatings(groups.Representatives),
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
        var counts = new Dictionary<string, int>(RatingCountKeys.Length, StringComparer.Ordinal);
        foreach (var key in RatingCountKeys) counts[key] = 0;

        foreach (var file in representatives)
        {
            counts[AllRatings]++;

            var state = file.RatingState;
            var rating = file.Rating;
            if (HasNumericValue(state))
            {
                switch (rating)
                {
                    case 0: counts["None"]++; break;
                    case 1: counts["Eq1"]++; break;
                    case 2: counts["Eq2"]++; break;
                    case 3: counts["Eq3"]++; break;
                    case 4: counts["Eq4"]++; break;
                    case 5: counts["Eq5"]++; break;
                }
            }
            else if (state == XmpRatingState.Rejected)
            {
                counts["Rejected"]++;
            }

            if (file.HasRatingConflict) counts["Conflict"]++;
        }

        return counts;
    }

    internal static bool MatchesAnyRating(ImageFile file, IReadOnlyCollection<string>? ratingKeys)
        => ratingKeys is not { Count: > 0 } || ratingKeys.Any(key => MatchesRating(file, key));

    private static bool MatchesRating(ImageFile file, string ratingKey)
    {
        var rating = file.Rating;
        var state = file.RatingState;
        // 数字档只按代表文件的内嵌值命中；代表为 Invalid/Unreadable/Conflict 时不命中任何数字档。
        // 冲突是独立维度：数字命中不消除冲突，冲突也不改写数字结果。
        return ratingKey switch
        {
            "None" => HasNumericValue(state) && rating == 0,
            "Rejected" => state == XmpRatingState.Rejected,
            "Eq1" => HasNumericValue(state) && rating == 1,
            "Eq2" => HasNumericValue(state) && rating == 2,
            "Eq3" => HasNumericValue(state) && rating == 3,
            "Eq4" => HasNumericValue(state) && rating == 4,
            "Eq5" => HasNumericValue(state) && rating == 5,
            "Conflict" => file.HasRatingConflict,
            AllRatings => true,
            _ => false
        };
    }

    private static bool HasNumericValue(XmpRatingState state) =>
        state is XmpRatingState.Missing or XmpRatingState.Rated;

    private static PhotoFormatRule[] BuildFormatRules(SettingsViewModel settings) =>
        settings.FileFormats
            .Select(item => new PhotoFormatRule(item.Id, item.DisplayName, item.Extensions, item.IsEnabled))
            .ToArray();
}

/// <summary>生产策略来源：每次读取当前设置，组对象不固化构造期快照（EXIF-04）。</summary>
public sealed class SettingsRatingPolicySource(SettingsViewModel settings) : IRatingPolicySource
{
    public bool EnableRatingDatabase => settings.EnableRatingDatabase;

    public RatingDatabaseWriteMode RatingDatabaseWriteMode => settings.RatingDatabaseWriteMode;
}
