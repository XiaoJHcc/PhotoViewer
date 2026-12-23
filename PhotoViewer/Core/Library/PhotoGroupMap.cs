using System.Collections.Immutable;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using RatingDbWriteMode = PhotoViewer.Core.Settings.RatingDatabaseWriteMode;

namespace PhotoViewer.Core.Library;

public sealed record PhotoFormatRule(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Extensions,
    bool IsEnabled = true)
{
    public bool Contains(string extension) => Extensions.Any(
        item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// 星级数据库的当前生效策略来源。组对象只持有该只读来源，属性每次读取当前值，
/// 不做构造期快照；生产实现直接读取设置，测试可用显式快照来源。
/// </summary>
public interface IRatingPolicySource
{
    bool EnableRatingDatabase { get; }

    RatingDatabaseWriteMode RatingDatabaseWriteMode { get; }
}

/// <summary>固定策略快照：仅供测试与显式快照场景，生产不得用它固化构造期设置。</summary>
public sealed class FixedRatingPolicySource(
    bool enableRatingDatabase,
    RatingDatabaseWriteMode ratingDatabaseWriteMode) : IRatingPolicySource
{
    public bool EnableRatingDatabase { get; } = enableRatingDatabase;

    public RatingDatabaseWriteMode RatingDatabaseWriteMode { get; } = ratingDatabaseWriteMode;
}

public sealed class PhotoGroup
{
    private readonly IRatingPolicySource _ratingPolicy;
    private readonly (bool EnableRatingDatabase, RatingDbWriteMode RatingDatabaseWriteMode) _ratingPolicyKey;

    internal PhotoGroup(
        string id,
        ImageFile representative,
        IEnumerable<ImageFile> files,
        IEnumerable<string> formatNames,
        IEnumerable<string> companionFormatNames,
        IRatingPolicySource ratingPolicy)
    {
        Id = id;
        MemberKey = id;
        Representative = representative;
        Files = files.ToImmutableArray();
        Companions = Files.Where(file => !ReferenceEquals(file, representative)).ToImmutableArray();
        FormatNames = formatNames.ToImmutableArray();
        CompanionFormatNames = companionFormatNames.ToImmutableArray();
        _ratingPolicy = ratingPolicy;
        _ratingPolicyKey = (ratingPolicy.EnableRatingDatabase, ratingPolicy.RatingDatabaseWriteMode);
    }

    public string Id { get; }

    internal string MemberKey { get; }

    public ImageFile Representative { get; }

    public IReadOnlyList<ImageFile> Files { get; }

    public IReadOnlyList<ImageFile> Companions { get; }

    /// <summary>组内全部已启用文件的格式规范标题（全大写，按当前格式优先级排序并去重，供 FILM-05 卡片格式标签使用）。</summary>
    public IReadOnlyList<string> FormatNames { get; }

    public IReadOnlyList<string> CompanionFormatNames { get; }

    public string DisplayName => Companions.Count == 0
        ? Representative.Name
        : $"{Representative.Name}({string.Join('/', CompanionFormatNames)})";

    /// <summary>当前生效的星级数据库开放状态（SETTINGS-09），同时受功能开放策略门控。</summary>
    public bool EnableRatingDatabase =>
        FeatureExposurePolicy.IsRatingDatabaseAvailable && _ratingPolicy.EnableRatingDatabase;

    /// <summary>当前生效的数据库写入方式；数据库关闭时保留但不生效。</summary>
    public RatingDbWriteMode RatingDatabaseWriteMode => _ratingPolicy.RatingDatabaseWriteMode;

    internal bool MatchesRatingPolicy(IRatingPolicySource ratingPolicy) =>
        _ratingPolicyKey == (ratingPolicy.EnableRatingDatabase, ratingPolicy.RatingDatabaseWriteMode);

    /// <summary>
    /// 组内全部文件来源只读：随机写入能力不可用，或文件本身是协议只读源。
    /// 只读源优先展示数据库星级，数据库与只读来源的差异不构成组级错误冲突（RATING-01）。
    /// </summary>
    public bool IsReadOnlySourceGroup => Files.All(file =>
        file.File.Capabilities.RandomAccessWrite == StorageCapability.Unsupported
        || file.RatingSources.Any(source => source.Source == XmpRatingSource.Protocol));

    /// <summary>
    /// 数据库来源快照：仅数据库开启时取组内首个非 null 的 <see cref="ImageFile.DatabaseRating"/>（代表优先）；
    /// 未入库的照片保持 null，不因开启开关而凭空产生来源。
    /// </summary>
    public XmpRatingSnapshot? DatabaseRatingSnapshot
    {
        get
        {
            if (!EnableRatingDatabase) return null;
            if (Representative.DatabaseRating is { } representativeRating) return representativeRating;
            foreach (var file in Files)
            {
                if (!ReferenceEquals(file, Representative) && file.DatabaseRating is { } rating) return rating;
            }

            return null;
        }
    }

    /// <summary>
    /// 组内全部实际评分来源：先收磁盘/协议来源（按存储身份去重），数据库开启且有入库记录时再追加数据库来源。
    /// </summary>
    public IReadOnlyList<RatingSourceState> RatingSources
    {
        get
        {
            var seen = new HashSet<(XmpRatingSource Source, string Id)>();
            var sources = new List<RatingSourceState>();
            foreach (var file in Files)
            {
                foreach (var source in file.RatingSources)
                {
                    if (seen.Add((source.Source, source.File.StorageId.Value))) sources.Add(source);
                }
            }

            if (DatabaseRatingSnapshot is { } database)
                sources.Add(new RatingSourceState(XmpRatingSource.Database, Representative.File, database));
            return sources;
        }
    }

    /// <summary>
    /// 胶片栏、控制栏与星级筛选的展示快照（RATING-01）：
    /// 数据库关闭取代表内嵌；只读源或「仅写入星级数据库」优先取数据库值，未入库回退代表内嵌。
    /// </summary>
    public XmpRatingSnapshot DisplayRatingSnapshot
    {
        get
        {
            if (!EnableRatingDatabase) return Representative.EmbeddedRatingSnapshot;
            if (IsReadOnlySourceGroup || RatingDatabaseWriteMode == RatingDbWriteMode.DatabaseOnly)
                return DatabaseRatingSnapshot ?? Representative.EmbeddedRatingSnapshot;
            return Representative.EmbeddedRatingSnapshot;
        }
    }

    /// <summary>
    /// 是否存在评分冲突：组内实际来源不处于“全部可读、全部带值且取值相同”的状态。
    /// 任一来源 Invalid/Unreadable/Conflict，多来源中有 Missing，或带值来源取值不同都为冲突；
    /// 只有单个来源且该来源只是 Missing/带值时不算冲突（没有可比较的第二份事实）。
    /// 数据库开启且组内来源全部只读时，数据库与只读来源的取值差异不构成错误冲突。
    /// </summary>
    public bool HasRatingConflict
    {
        get
        {
            var sources = RatingSources;
            if (sources.Count == 0) return false;
            if (sources.Any(source => source.State is
                XmpRatingState.Invalid or XmpRatingState.Unreadable or XmpRatingState.Conflict))
            {
                return true;
            }

            IReadOnlyList<RatingSourceState> comparison = sources;
            if (EnableRatingDatabase && IsReadOnlySourceGroup)
            {
                comparison = sources
                    .Where(source => source.Source != XmpRatingSource.Database)
                    .ToArray();
            }

            if (comparison.Count <= 1) return false;
            if (comparison.Any(source => source.State == XmpRatingState.Missing)) return true;
            var first = comparison[0];
            return comparison.Any(source => source.Value != first.Value);
        }
    }
}

public sealed class PhotoGroupMap
{
    private readonly ImmutableDictionary<StorageItemId, PhotoGroup> _groupsByFile;

    private PhotoGroupMap(
        ImmutableArray<PhotoGroup> groups,
        ImmutableDictionary<StorageItemId, PhotoGroup> groupsByFile)
    {
        Groups = groups;
        _groupsByFile = groupsByFile;
    }

    public static PhotoGroupMap Empty { get; } = new(
        ImmutableArray<PhotoGroup>.Empty,
        ImmutableDictionary<StorageItemId, PhotoGroup>.Empty);

    public IReadOnlyList<PhotoGroup> Groups { get; }

    public IEnumerable<ImageFile> Representatives => Groups.Select(group => group.Representative);

    public static PhotoGroupMap Build(
        IEnumerable<ImageFile> source,
        bool mergeSameName,
        IEnumerable<PhotoFormatRule> formatRules,
        bool enableRatingDatabase = false,
        RatingDbWriteMode ratingDatabaseWriteMode = RatingDbWriteMode.FileAndDatabase)
        => Build(source, mergeSameName, formatRules,
            new FixedRatingPolicySource(enableRatingDatabase, ratingDatabaseWriteMode));

    /// <summary>
    /// 按当前生效策略源构建分组；组对象保留来源引用，切换写入方式或开放策略后属性立即生效。
    /// </summary>
    public static PhotoGroupMap Build(
        IEnumerable<ImageFile> source,
        bool mergeSameName,
        IEnumerable<PhotoFormatRule> formatRules,
        IRatingPolicySource ratingPolicy)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(formatRules);
        ArgumentNullException.ThrowIfNull(ratingPolicy);
        var formats = formatRules.Where(rule => rule.IsEnabled).ToArray();
        var formatNames = formats.Select(rule => rule.DisplayName.ToUpperInvariant()).ToArray();
        var extPriority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < formats.Length; i++)
        {
            foreach (var extension in formats[i].Extensions)
                extPriority.TryAdd(extension, i);
        }

        var allFiles = source.ToArray();
        var files = allFiles
            .Where(file => extPriority.ContainsKey(Path.GetExtension(file.Name)))
            .ToArray();
        if (files.Length == 0)
        {
            foreach (var file in allFiles) file.Group = null;
            return Empty;
        }

        var groups = new List<PhotoGroup>();
        if (mergeSameName)
        {
            foreach (var sameName in files.GroupBy(
                file => Path.GetFileNameWithoutExtension(file.Name),
                StringComparer.OrdinalIgnoreCase))
            {
                var members = sameName
                    .Select(file => (File: file, Priority: PriorityOf(file.Name, extPriority)))
                    .OrderBy(item => item.Priority)
                    .Select(item => item.File)
                    .ToArray();
                groups.Add(CreateGroup(members, members[0], formatNames, extPriority, ratingPolicy));
            }
        }
        else
        {
            groups.AddRange(files.Select(file =>
                CreateGroup([file], file, formatNames, extPriority, ratingPolicy)));
        }

        var byFile = groups
            .SelectMany(group => group.Files.Select(file => (file, group)))
            .ToImmutableDictionary(item => item.file.File.StorageId, item => item.group);

        // 先回填新组，再把本次参与但已不在任何组里的文件清空：原先"先全清再回填"期间，
        // 列表投影与后台刷新并发读取会看到 Group == null（重复激活判同组、显示名都会误判）。
        var grouped = new HashSet<ImageFile>(groups.SelectMany(group => group.Files));
        foreach (var group in groups)
        {
            foreach (var file in group.Files)
            {
                file.Group = group;
            }
        }

        foreach (var file in allFiles)
        {
            if (!grouped.Contains(file)) file.Group = null;
        }

        return new PhotoGroupMap(groups.ToImmutableArray(), byFile);
    }

    public PhotoGroup? GroupFor(ImageFile? file) =>
        file != null && _groupsByFile.TryGetValue(file.File.StorageId, out var group) ? group : null;

    public ImageFile? RepresentativeFor(ImageFile? file) => GroupFor(file)?.Representative;

    private static PhotoGroup CreateGroup(
        ImageFile[] orderedMembers,
        ImageFile representative,
        string[] formatNames,
        IReadOnlyDictionary<string, int> extPriority,
        IRatingPolicySource ratingPolicy)
    {
        var allFormatNames = orderedMembers
            .Select(file => FormatDisplayName(file.Name, formatNames, extPriority))
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        var companionNames = orderedMembers
            .Where(file => !ReferenceEquals(file, representative))
            .Select(file => FormatDisplayName(file.Name, formatNames, extPriority))
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        var memberKey = string.Join("\n", orderedMembers
            .Select(file => file.File.StorageId.Value)
            .OrderBy(value => value, StringComparer.Ordinal));
        var displayName = companionNames.Length == 0
            ? representative.Name
            : $"{representative.Name}({string.Join('/', companionNames)})";
        var existing = representative.Group;
        if (existing != null
            && ReferenceEquals(existing.Representative, representative)
            && existing.MemberKey == memberKey
            && existing.Files.Count == orderedMembers.Length
            && SameMembers(existing.Files, orderedMembers)
            && existing.DisplayName == displayName
            && existing.FormatNames.SequenceEqual(allFormatNames, StringComparer.Ordinal)
            && existing.CompanionFormatNames.SequenceEqual(companionNames, StringComparer.Ordinal)
            && existing.MatchesRatingPolicy(ratingPolicy))
        {
            return existing;
        }

        return new PhotoGroup(memberKey, representative, orderedMembers, allFormatNames, companionNames, ratingPolicy);
    }

    private static bool SameMembers(IReadOnlyList<ImageFile> existingFiles, ImageFile[] orderedMembers)
    {
        for (int i = 0; i < orderedMembers.Length; i++)
        {
            if (!ReferenceEquals(existingFiles[i], orderedMembers[i])) return false;
        }

        return true;
    }

    private static int PriorityOf(string name, IReadOnlyDictionary<string, int> extPriority)
        => extPriority.TryGetValue(Path.GetExtension(name), out var priority) ? priority : int.MaxValue;

    private static string? FormatDisplayName(
        string name,
        string[] formatNames,
        IReadOnlyDictionary<string, int> extPriority)
        => extPriority.TryGetValue(Path.GetExtension(name), out var priority) ? formatNames[priority] : null;
}
