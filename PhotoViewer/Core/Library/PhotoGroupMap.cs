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

    internal PhotoGroup(
        string id,
        ImageFile representative,
        ImmutableArray<ImageFile> files,
        ImmutableArray<string> formatNames,
        ImmutableArray<string> companionFormatNames,
        IRatingPolicySource ratingPolicy)
    {
        Id = id;
        MemberKey = id;
        Representative = representative;
        Files = files;
        Companions = CreateCompanions(files, representative);
        FormatNames = formatNames;
        CompanionFormatNames = companionFormatNames;
        _ratingPolicy = ratingPolicy;
        _ratingPolicyKey = (ratingPolicy.EnableRatingDatabase, ratingPolicy.RatingDatabaseWriteMode);
    }

    private static ImmutableArray<ImageFile> CreateCompanions(
        ImmutableArray<ImageFile> files,
        ImageFile representative)
    {
        int length = files.Length;
        if (length == 0) return ImmutableArray<ImageFile>.Empty;
        if (length == 1)
            return ReferenceEquals(files[0], representative)
                ? ImmutableArray<ImageFile>.Empty
                : files;

        int count = 0;
        for (int i = 0; i < length; i++)
        {
            if (!ReferenceEquals(files[i], representative)) count++;
        }

        if (count == 0) return ImmutableArray<ImageFile>.Empty;
        if (count == length) return files;

        var builder = ImmutableArray.CreateBuilder<ImageFile>(count);
        for (int i = 0; i < length; i++)
        {
            var file = files[i];
            if (!ReferenceEquals(file, representative)) builder.Add(file);
        }

        return builder.MoveToImmutable();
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
    private readonly Dictionary<StorageItemId, PhotoGroup> _groupsByFile;

    private PhotoGroupMap(
        ImmutableArray<PhotoGroup> groups,
        Dictionary<StorageItemId, PhotoGroup> groupsByFile)
    {
        Groups = groups;
        _groupsByFile = groupsByFile;
    }

    public static PhotoGroupMap Empty { get; } = new(
        ImmutableArray<PhotoGroup>.Empty,
        new Dictionary<StorageItemId, PhotoGroup>());

    public IReadOnlyList<PhotoGroup> Groups { get; }

    internal int Count => Groups.Count;

    public IEnumerable<ImageFile> Representatives
    {
        get
        {
            for (int i = 0; i < Groups.Count; i++)
                yield return Groups[i].Representative;
        }
    }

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
        var enabledFormats = new List<PhotoFormatRule>();
        foreach (var rule in formatRules)
        {
            if (rule.IsEnabled) enabledFormats.Add(rule);
        }

        int formatCount = enabledFormats.Count;
        var formatNames = new string[formatCount];
        var singleFormatArrays = new ImmutableArray<string>[formatCount];
        var extPriority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < formatCount; i++)
        {
            var rule = enabledFormats[i];
            var displayName = rule.DisplayName.ToUpperInvariant();
            formatNames[i] = displayName;
            singleFormatArrays[i] = displayName.Length == 0
                ? ImmutableArray<string>.Empty
                : ImmutableArray.Create(displayName);
            foreach (var extension in rule.Extensions)
                extPriority.TryAdd(extension, i);
        }

        IReadOnlyList<ImageFile> allFiles;
        if (source is IReadOnlyList<ImageFile> sourceList)
        {
            allFiles = sourceList;
        }
        else
        {
            var collected = new List<ImageFile>();
            foreach (var file in source) collected.Add(file);
            allFiles = collected;
        }

        int allCount = allFiles.Count;
        var matchedFiles = new List<MatchedFile>(allCount);
        List<ImageFile>? ungrouped = null;
        var priorityLookup = extPriority.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < allCount; i++)
        {
            var file = allFiles[i];
            if (priorityLookup.TryGetValue(Path.GetExtension(file.Name.AsSpan()), out var priority))
            {
                matchedFiles.Add(new MatchedFile(file, priority));
            }
            else
            {
                (ungrouped ??= new List<ImageFile>()).Add(file);
            }
        }

        if (matchedFiles.Count == 0)
        {
            for (int i = 0; i < allCount; i++) allFiles[i].Group = null;
            return Empty;
        }

        List<PhotoGroup> groups;
        if (mergeSameName)
        {
            var byName = new Dictionary<string, int>(matchedFiles.Count, StringComparer.OrdinalIgnoreCase);
            var entries = new List<GroupEntry>(matchedFiles.Count);
            for (int i = 0; i < matchedFiles.Count; i++)
            {
                var matched = matchedFiles[i];
                var stem = Path.GetFileNameWithoutExtension(matched.File.Name);
                if (byName.TryGetValue(stem, out var entryIndex))
                {
                    var entry = entries[entryIndex];
                    if (entry.Members is null)
                    {
                        entry.Members = new List<MatchedFile>(4)
                        {
                            new(entry.First, entry.FirstPriority),
                            matched,
                        };
                    }
                    else
                    {
                        entry.Members.Add(matched);
                    }

                    entries[entryIndex] = entry;
                }
                else
                {
                    byName.Add(stem, entries.Count);
                    entries.Add(new GroupEntry
                    {
                        First = matched.File,
                        FirstPriority = matched.Priority,
                    });
                }
            }

            groups = new List<PhotoGroup>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Members is null)
                {
                    groups.Add(CreateSingleGroup(entry.First, entry.FirstPriority, singleFormatArrays, ratingPolicy));
                    continue;
                }

                var ordered = OrderMembersStable(entry.Members, formatCount);
                groups.Add(CreateGroup(ordered, formatNames, ratingPolicy));
            }
        }
        else
        {
            groups = new List<PhotoGroup>(matchedFiles.Count);
            for (int i = 0; i < matchedFiles.Count; i++)
            {
                var matched = matchedFiles[i];
                groups.Add(CreateSingleGroup(matched.File, matched.Priority, singleFormatArrays, ratingPolicy));
            }
        }

        var byFile = new Dictionary<StorageItemId, PhotoGroup>(matchedFiles.Count);
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var groupFiles = group.Files;
            for (int j = 0; j < groupFiles.Count; j++)
                byFile.Add(groupFiles[j].File.StorageId, group);
        }

        // 先回填新组，再把本次参与但已不在任何组里的文件清空：原先"先全清再回填"期间，
        // 列表投影与后台刷新并发读取会看到 Group == null（重复激活判同组、显示名都会误判）。
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var groupFiles = group.Files;
            for (int j = 0; j < groupFiles.Count; j++)
                groupFiles[j].Group = group;
        }

        if (ungrouped != null)
        {
            for (int i = 0; i < ungrouped.Count; i++)
                ungrouped[i].Group = null;
        }

        return new PhotoGroupMap(ImmutableArray.CreateRange(groups), byFile);
    }

    public PhotoGroup? GroupFor(ImageFile? file) =>
        file != null && _groupsByFile.TryGetValue(file.File.StorageId, out var group) ? group : null;

    public ImageFile? RepresentativeFor(ImageFile? file) => GroupFor(file)?.Representative;

    private static PhotoGroup CreateSingleGroup(
        ImageFile file,
        int formatIndex,
        ImmutableArray<string>[] singleFormatArrays,
        IRatingPolicySource ratingPolicy)
    {
        var formatNames = singleFormatArrays[formatIndex];
        var memberId = file.File.StorageId.Value ?? string.Empty;
        var existing = file.Group;
        if (existing != null
            && ReferenceEquals(existing.Representative, file)
            && existing.Files.Count == 1
            && existing.CompanionFormatNames.Count == 0
            && existing.MatchesRatingPolicy(ratingPolicy)
            && existing.FormatNames.Count == formatNames.Length
            && (formatNames.Length == 0
                || string.Equals(existing.FormatNames[0], formatNames[0], StringComparison.Ordinal))
            && string.Equals(existing.MemberKey, memberId, StringComparison.Ordinal))
        {
            return existing;
        }

        return new PhotoGroup(
            memberId,
            file,
            ImmutableArray.Create(file),
            formatNames,
            ImmutableArray<string>.Empty,
            ratingPolicy);
    }

    private static PhotoGroup CreateGroup(
        MatchedFile[] orderedMembers,
        string[] formatNames,
        IRatingPolicySource ratingPolicy)
    {
        int memberCount = orderedMembers.Length;
        var representative = orderedMembers[0].File;

        var allFormatNames = new List<string>(memberCount);
        for (int i = 0; i < memberCount; i++)
        {
            var name = formatNames[orderedMembers[i].Priority];
            if (string.IsNullOrEmpty(name) || ContainsName(allFormatNames, name)) continue;
            allFormatNames.Add(name);
        }

        var companionNames = new List<string>(memberCount);
        for (int i = 0; i < memberCount; i++)
        {
            var member = orderedMembers[i];
            if (ReferenceEquals(member.File, representative)) continue;
            var name = formatNames[member.Priority];
            if (string.IsNullOrEmpty(name) || ContainsName(companionNames, name)) continue;
            companionNames.Add(name);
        }

        var memberIds = new string[memberCount];
        for (int i = 0; i < memberCount; i++)
            memberIds[i] = orderedMembers[i].File.File.StorageId.Value;
        Array.Sort(memberIds, StringComparer.Ordinal);
        var memberKey = string.Join("\n", memberIds);
        var displayName = companionNames.Count == 0
            ? representative.Name
            : $"{representative.Name}({string.Join('/', companionNames)})";
        var existing = representative.Group;
        if (existing != null
            && ReferenceEquals(existing.Representative, representative)
            && existing.MemberKey == memberKey
            && existing.Files.Count == memberCount
            && SameMembers(existing.Files, orderedMembers)
            && existing.DisplayName == displayName
            && NamesEqual(existing.FormatNames, allFormatNames)
            && NamesEqual(existing.CompanionFormatNames, companionNames)
            && existing.MatchesRatingPolicy(ratingPolicy))
        {
            return existing;
        }

        var files = new ImageFile[memberCount];
        for (int i = 0; i < memberCount; i++) files[i] = orderedMembers[i].File;
        return new PhotoGroup(
            memberKey,
            representative,
            ImmutableArray.CreateRange(files),
            ImmutableArray.CreateRange(allFormatNames),
            ImmutableArray.CreateRange(companionNames),
            ratingPolicy);
    }

    private static MatchedFile[] OrderMembersStable(List<MatchedFile> members, int formatCount)
    {
        var ordered = new MatchedFile[members.Count];
        int index = 0;
        for (int priority = 0; priority < formatCount; priority++)
        {
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i].Priority != priority) continue;
                ordered[index++] = members[i];
            }
        }

        return ordered;
    }

    private static bool ContainsName(List<string> names, string candidate)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], candidate, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static bool NamesEqual(IReadOnlyList<string> existing, List<string> expected)
    {
        if (existing.Count != expected.Count) return false;
        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(existing[i], expected[i], StringComparison.Ordinal)) return false;
        }

        return true;
    }

    private static bool SameMembers(IReadOnlyList<ImageFile> existingFiles, MatchedFile[] orderedMembers)
    {
        for (int i = 0; i < orderedMembers.Length; i++)
        {
            if (!ReferenceEquals(existingFiles[i], orderedMembers[i].File)) return false;
        }

        return true;
    }

    private readonly struct MatchedFile
    {
        public MatchedFile(ImageFile file, int priority)
        {
            File = file;
            Priority = priority;
        }

        public ImageFile File { get; }

        public int Priority { get; }
    }

    private struct GroupEntry
    {
        public ImageFile First;
        public int FirstPriority;
        public List<MatchedFile>? Members;
    }
}
