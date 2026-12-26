using System.Xml;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;
using XmpCore;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 一个实际存在的星级来源：某个文件的内嵌 XMP，或一个已存在的同名 sidecar。
/// <see cref="Snapshot"/> 保留 Missing / Rated / Rejected / Invalid / Conflict / Unreadable 原始语义，
/// 详情不得用 <see cref="NumericValue"/> 把“无星级”和“0 星”混同。
/// </summary>
public sealed record RatingSourceState(
    XmpRatingSource Source,
    Storage.IFileRef File,
    XmpRatingSnapshot Snapshot)
{
    public XmpRatingState State => Snapshot.State;

    public int? Value => Snapshot.Value;

    public int NumericValue => Snapshot.NumericValue;

    public string? Error => Snapshot.Error;

    /// <summary>来源显示名：内嵌为文件名，sidecar 为 <c>&lt;stem&gt;.xmp</c>，数据库为「星级数据库」。</summary>
    public string DisplayName => Source == XmpRatingSource.Database ? Strings.Rating.SourceDatabase : File.Name;
}

/// <summary>
/// 文件夹一次枚举得到的 <c>&lt;stem&gt;.xmp</c> 索引。传入该索引后，读取星级不再为每个文件
/// 单独做整目录查找（SAF 上代价很高）；索引为空也表示“该目录确实没有 sidecar”。
/// 索引只服务目录打开期的读取优化，不代表磁盘真值：写入或来源变化后由上层按单条目注册/失效。
/// 同一 stem 可收录多个真实候选（大小写扩展名变体或不同文档 ID 的同名项，按 StorageId 去重）；
/// 此时 <see cref="Find"/> 不猜测挑选而返回 null，调用方须经 <see cref="FindAll"/> 查看全部候选。
/// 所有成员线程安全；<see cref="Version"/> 在条目集合变化时单调递增，供在途读取复核。
/// </summary>
public sealed class RatingSidecarIndex
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Storage.IFileRef>> _byStem = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _readOnly;
    private long _version;

    public RatingSidecarIndex() : this(readOnly: false)
    {
    }

    private RatingSidecarIndex(bool readOnly) => _readOnly = readOnly;

    /// <summary>共享空索引：所有写入都是安全空操作，读取恒为空。</summary>
    public static RatingSidecarIndex Empty { get; } = new(readOnly: true);

    /// <summary>条目集合的单调版本；任何增删或替换都会推进。</summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>当前收录的 sidecar 候选文件总数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                foreach (var entries in _byStem.Values) count += entries.Count;
                return count;
            }
        }
    }

    /// <summary>枚举到一个文件；只有 <c>.xmp</c> 会进入索引。共享的 <see cref="Empty"/> 不可写入。</summary>
    /// <returns>确实作为 sidecar 收录时返回 true。</returns>
    public bool Add(Storage.IFileRef file) => Register(file);

    /// <summary>
    /// 注册一个已存在的 sidecar：同一 stem 保留全部真实候选并按 StorageId 去重；
    /// 条目集合变化时推进 <see cref="Version"/>。共享的 <see cref="Empty"/> 上为安全空操作。
    /// </summary>
    /// <returns>传入的是可收录的 <c>.xmp</c> 时返回 true。</returns>
    public bool Register(Storage.IFileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (_readOnly) return false;
        if (!XmpSidecarDiscovery.IsSidecarName(file.Name)) return false;
        var stem = Path.GetFileNameWithoutExtension(file.Name);
        if (string.IsNullOrEmpty(stem)) return false;

        lock (_gate)
        {
            if (!_byStem.TryGetValue(stem, out var entries))
            {
                entries = [];
                _byStem[stem] = entries;
            }
            else if (entries.Any(existing => existing.StorageId == file.StorageId))
            {
                return true;
            }

            entries.Add(file);
            Interlocked.Increment(ref _version);
            return true;
        }
    }

    /// <summary>按 sidecar 文件移除索引条目；当前条目不是该文件时不做任何修改。</summary>
    /// <returns>确实移除了该 sidecar 时返回 true。</returns>
    public bool Remove(Storage.IFileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (_readOnly) return false;
        var stem = Path.GetFileNameWithoutExtension(file.Name);
        if (string.IsNullOrEmpty(stem)) return false;
        lock (_gate)
        {
            if (!_byStem.TryGetValue(stem, out var entries)) return false;
            var index = entries.FindIndex(existing => existing.StorageId == file.StorageId);
            if (index < 0) return false;
            entries.RemoveAt(index);
            if (entries.Count == 0) _byStem.Remove(stem);
            Interlocked.Increment(ref _version);
            return true;
        }
    }

    /// <summary>照片名（或 sidecar 文件名）对应的条目失效；不存在时不做修改。</summary>
    /// <returns>确实移除了条目时返回 true。</returns>
    public bool Invalidate(string photoName)
    {
        if (_readOnly || string.IsNullOrEmpty(photoName)) return false;
        var stem = Path.GetFileNameWithoutExtension(photoName);
        if (string.IsNullOrEmpty(stem)) return false;
        lock (_gate)
        {
            if (!_byStem.Remove(stem)) return false;
            Interlocked.Increment(ref _version);
            return true;
        }
    }

    /// <summary>照片名对应的唯一已存在 sidecar；没有或存在多个无法唯一归属的候选时返回 null。</summary>
    public Storage.IFileRef? Find(string photoName)
    {
        if (string.IsNullOrEmpty(photoName)) return null;
        var stem = Path.GetFileNameWithoutExtension(photoName);
        if (stem.Length == 0) return null;
        lock (_gate)
        {
            return _byStem.TryGetValue(stem, out var entries) && entries.Count == 1
                ? entries[0]
                : null;
        }
    }

    /// <summary>照片名对应的全部已存在 sidecar 候选（按真实文件名与 StorageId 去重）。</summary>
    public IReadOnlyList<Storage.IFileRef> FindAll(string photoName)
    {
        if (string.IsNullOrEmpty(photoName)) return Array.Empty<Storage.IFileRef>();
        var stem = Path.GetFileNameWithoutExtension(photoName);
        if (stem.Length == 0) return Array.Empty<Storage.IFileRef>();
        lock (_gate)
        {
            return _byStem.TryGetValue(stem, out var entries) && entries.Count > 0
                ? entries.ToArray()
                : Array.Empty<Storage.IFileRef>();
        }
    }
}

/// <summary>
/// 同一份 sidecar 来源发现口径：按真实目录项匹配扩展名为 <c>.xmp</c>（忽略大小写）的直接子文件，
/// 以大小写无关的 stem 归属照片并保留真实 <see cref="Storage.IFileRef"/> 与拼写，按 StorageId 去重。
/// 目录不支持枚举时读取路径回退到逐文件 <see cref="IFolderRef.FindFileAsync"/> 探测全部大小写变体，
/// 写入路径则保守拒绝；目录访问被拒或授权被撤销时原样上抛存储错误，绝不静默降级漏掉已知来源。
/// </summary>
internal static class XmpSidecarDiscovery
{
    /// <summary>同一照片存在多个无法唯一归属的 sidecar 候选时的拒写原因。</summary>
    internal static string AmbiguousSidecarReason => Strings.Reason.SidecarAmbiguous;

    internal static bool IsSidecarName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!string.Equals(Path.GetExtension(name), ".xmp", StringComparison.OrdinalIgnoreCase))
            return false;
        return !string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(name));
    }

    /// <summary>枚举照片所在目录发现其全部直接子 sidecar 候选。</summary>
    internal static async Task<IReadOnlyList<Storage.IFileRef>> FindSidecarsAsync(
        Storage.IFileRef photo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(photo);
        cancellationToken.ThrowIfCancellationRequested();
        var parent = await photo.GetParentAsync(cancellationToken).ConfigureAwait(false);
        if (parent is null) return Array.Empty<Storage.IFileRef>();
        return await FindInFolderAsync(parent, photo.Name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>在指定父目录发现某照片的全部直接子 sidecar 候选（读取路径：仅不支持枚举时回退逐文件探测）。</summary>
    internal static async Task<IReadOnlyList<Storage.IFileRef>> FindInFolderAsync(
        IFolderRef parent,
        string photoName,
        CancellationToken cancellationToken)
    {
        var all = await TryListSidecarsAsync(parent, cancellationToken).ConfigureAwait(false);
        if (all is not null) return MatchByStem(all, photoName);
        return await ProbeByFindFileAsync(parent, photoName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 写入路径的 sidecar 发现：必须枚举目录确认不存在混合大小写变体或不同文档 ID 的同名候选。
    /// 目录不支持枚举时无法证实来源集合唯一，保守以 Unsupported 拒绝；访问拒绝/撤权原样上抛。
    /// </summary>
    internal static async Task<IReadOnlyList<Storage.IFileRef>> FindInFolderForWriteAsync(
        IFolderRef parent,
        string photoName,
        CancellationToken cancellationToken)
    {
        var all = await TryListSidecarsAsync(parent, cancellationToken).ConfigureAwait(false);
        if (all is null)
            throw new StorageException(StorageError.Unsupported, Strings.Sync.DetailSidecarUnreadable);
        return MatchByStem(all, photoName);
    }

    /// <summary>
    /// 单次枚举目录并收集直接子 <c>.xmp</c> 文件（按 StorageId 去重）。
    /// 返回 null 仅表示该目录不支持枚举；访问拒绝或被撤销等存储错误原样上抛。
    /// </summary>
    internal static async Task<IReadOnlyList<Storage.IFileRef>?> TryListSidecarsAsync(
        IFolderRef parent,
        CancellationToken cancellationToken)
    {
        try
        {
            var sidecars = new List<Storage.IFileRef>();
            var ids = new HashSet<StorageItemId>();
            await foreach (var item in parent.GetItemsAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item is not Storage.IFileRef file) continue;
                if (!IsSidecarName(file.Name)) continue;
                if (ids.Add(file.StorageId)) sidecars.Add(file);
            }

            return sidecars;
        }
        catch (StorageException exception) when (exception.Error == StorageError.Unsupported)
        {
            return null;
        }
    }

    /// <summary>从目录直接子项中筛出与照片 stem 大小写无关匹配的全部候选，按 StorageId 去重并确定性排序。</summary>
    internal static IReadOnlyList<Storage.IFileRef> MatchByStem(
        IReadOnlyList<Storage.IFileRef> sidecars,
        string photoName)
    {
        var stem = Path.GetFileNameWithoutExtension(photoName);
        if (string.IsNullOrEmpty(stem)) return Array.Empty<Storage.IFileRef>();
        var matches = new List<Storage.IFileRef>(1);
        var ids = new HashSet<StorageItemId>();
        foreach (var sidecar in sidecars)
        {
            if (!IsSidecarName(sidecar.Name)) continue;
            if (!string.Equals(Path.GetFileNameWithoutExtension(sidecar.Name), stem, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ids.Add(sidecar.StorageId)) matches.Add(sidecar);
        }

        if (matches.Count > 1) SortCandidates(matches);
        return matches;
    }

    /// <summary>
    /// 读取路径在目录不支持枚举时的回退：探测 <c>.xmp</c> 扩展名的全部 8 种 ASCII 大小写拼写，
    /// 按 StorageId 去重；只忽略逐文件查找本身的 Unsupported，访问拒绝/撤权等错误原样上抛。
    /// </summary>
    internal static async Task<IReadOnlyList<Storage.IFileRef>> ProbeByFindFileAsync(
        IFolderRef parent,
        string photoName,
        CancellationToken cancellationToken)
    {
        var stem = Path.GetFileNameWithoutExtension(photoName);
        if (string.IsNullOrEmpty(stem)) return Array.Empty<Storage.IFileRef>();
        string[] names =
        [
            stem + ".xmp",
            stem + ".XMP",
            stem + ".Xmp",
            stem + ".xMp",
            stem + ".xmP",
            stem + ".XmP",
            stem + ".xMP",
            stem + ".XMp",
        ];
        var matches = new List<Storage.IFileRef>(8);
        var ids = new HashSet<StorageItemId>();
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Storage.IFileRef? found;
            try
            {
                found = await parent.FindFileAsync(name, cancellationToken).ConfigureAwait(false);
            }
            catch (StorageException exception) when (exception.Error == StorageError.Unsupported)
            {
                continue;
            }

            if (found is null) continue;
            if (!IsSidecarName(found.Name)) continue;
            if (!string.Equals(Path.GetFileNameWithoutExtension(found.Name), stem, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ids.Add(found.StorageId)) matches.Add(found);
        }

        if (matches.Count > 1) SortCandidates(matches);
        return matches;
    }

    private static void SortCandidates(List<Storage.IFileRef> candidates)
    {
        candidates.Sort(static (left, right) =>
        {
            var byName = StringComparer.Ordinal.Compare(left.Name, right.Name);
            return byName != 0 ? byName : StringComparer.Ordinal.Compare(left.StorageId.Value, right.StorageId.Value);
        });
    }
}

/// <summary>
/// 一次来源收集调用内的目录 sidecar 缓存：每个父目录最多枚举一次，
/// 组内多个文件共享同一份直接子项快照；读取路径在目录不支持枚举时回退逐文件探测，
/// 写入路径要求目录可枚举以确认来源集合唯一。
/// </summary>
internal sealed class SidecarFolderCatalog
{
    private readonly Dictionary<StorageItemId, IReadOnlyList<Storage.IFileRef>?> _byFolder = new();

    internal async Task<IReadOnlyList<Storage.IFileRef>> FindSidecarsAsync(
        IFolderRef parent,
        string photoName,
        CancellationToken cancellationToken)
    {
        if (!_byFolder.TryGetValue(parent.StorageId, out var sidecars))
        {
            sidecars = await XmpSidecarDiscovery.TryListSidecarsAsync(parent, cancellationToken).ConfigureAwait(false);
            _byFolder[parent.StorageId] = sidecars;
        }

        if (sidecars is not null) return XmpSidecarDiscovery.MatchByStem(sidecars, photoName);
        return await XmpSidecarDiscovery.ProbeByFindFileAsync(parent, photoName, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<Storage.IFileRef>> FindSidecarsForWriteAsync(
        IFolderRef parent,
        string photoName,
        CancellationToken cancellationToken)
    {
        if (!_byFolder.TryGetValue(parent.StorageId, out var sidecars))
        {
            sidecars = await XmpSidecarDiscovery.TryListSidecarsAsync(parent, cancellationToken).ConfigureAwait(false);
            _byFolder[parent.StorageId] = sidecars;
        }

        if (sidecars is null)
            throw new StorageException(StorageError.Unsupported, Strings.Sync.DetailSidecarUnreadable);
        return XmpSidecarDiscovery.MatchByStem(sidecars, photoName);
    }
}

/// <summary>
/// 读取一个照片的全部星级来源：内嵌 XMP（永不 sidecar 遮蔽）+ 已存在的同名 sidecar。
/// 每个来源独立保留状态；读不进来的来源（I/O、权限、超过解析上限、已消失）以
/// <see cref="XmpRatingState.Unreadable"/> 呈现，包可读但内容不可用的来源以
/// <see cref="XmpRatingState.Invalid"/> 呈现，都带原因，不静默归零。
/// </summary>
public static class RatingSourceReader
{
    private const int MaxSidecarBytes = 64 << 20;

    /// <summary>全部来源，第一项恒为内嵌来源。</summary>
    public static Task<(XmpRatingSnapshot Embedded, IReadOnlyList<RatingSourceState> Sources)> ReadAsync(
        IFileRef photo,
        RatingSidecarIndex? sidecarIndex,
        CancellationToken cancellationToken = default)
        => ReadAsync(photo, sidecarIndex, throwOnStorageFailure: false, cancellationToken);

    internal static async Task<(XmpRatingSnapshot Embedded, IReadOnlyList<RatingSourceState> Sources)> ReadAsync(
        IFileRef photo,
        RatingSidecarIndex? sidecarIndex,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(photo);
        cancellationToken.ThrowIfCancellationRequested();
        var embedded = await ReadEmbeddedAsync(photo, throwOnStorageFailure, cancellationToken).ConfigureAwait(false);
        var sources = new List<RatingSourceState>(2)
        {
            new(XmpRatingSource.Embedded, photo, embedded),
        };

        IReadOnlyList<Storage.IFileRef> sidecarCandidates;
        try
        {
            sidecarCandidates = await ResolveSidecarsAsync(photo, sidecarIndex, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StorageException exception)
        {
            if (throwOnStorageFailure) throw;
            // 目录发现失败（访问拒绝、授权撤销或可用性故障）不能被当成“没有 sidecar”静默消失。
            sources.Add(new RatingSourceState(
                XmpRatingSource.Sidecar,
                photo,
                XmpRatingSnapshot.Unreadable(
                    XmpRatingSource.Sidecar,
                    Strings.Reason.SidecarReadFailed(Platform.StatusMessages.ReasonFor(exception)))));
            return (embedded, sources);
        }

        foreach (var sidecar in sidecarCandidates)
        {
            sources.Add(await ReadSidecarAsync(sidecar, throwOnStorageFailure, cancellationToken)
                .ConfigureAwait(false));
        }

        return (embedded, sources);
    }

    /// <summary>只读内嵌来源；sidecar 是否更“权威”不影响这里。</summary>
    public static Task<XmpRatingSnapshot> ReadEmbeddedAsync(
        IFileRef photo,
        CancellationToken cancellationToken = default)
        => ReadEmbeddedAsync(photo, throwOnStorageFailure: false, cancellationToken);

    private static async Task<XmpRatingSnapshot> ReadEmbeddedAsync(
        IFileRef photo,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            return await XmpRatingReader.ReadEmbeddedAsync(photo, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsContentCorruption(exception))
        {
            // 包内容损坏（XML/XMP 解析失败）仍按 Invalid：来源读到了，但语义不可用。
            return new XmpRatingSnapshot(
                XmpRatingState.Invalid,
                null,
                XmpRatingSource.Embedded,
                Strings.Reason.EmbeddedXmpParseFailed(Platform.StatusMessages.ReasonFor(exception)));
        }
        catch (Exception exception) when (!throwOnStorageFailure || !StorageException.IsAvailabilityFailure(exception))
        {
            return XmpRatingSnapshot.Unreadable(
                XmpRatingSource.Embedded,
                Strings.Reason.EmbeddedXmpReadFailed(Platform.StatusMessages.ReasonFor(exception)));
        }
    }

    /// <summary>读取一个已存在的 sidecar 文件作为独立来源。</summary>
    public static Task<RatingSourceState> ReadSidecarAsync(
        IFileRef sidecar,
        CancellationToken cancellationToken = default)
        => ReadSidecarAsync(sidecar, throwOnStorageFailure: false, cancellationToken);

    internal static async Task<RatingSourceState> ReadSidecarAsync(
        IFileRef sidecar,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        try
        {
            var properties = await sidecar.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            if (!properties.Exists)
            {
                if (throwOnStorageFailure)
                    throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
                return new RatingSourceState(
                    XmpRatingSource.Sidecar,
                    sidecar,
                    XmpRatingSnapshot.Unreadable(
                        XmpRatingSource.Sidecar, Strings.Rating.SidecarMissing));
            }

            if (properties.Size is 0)
            {
                return new RatingSourceState(
                    XmpRatingSource.Sidecar,
                    sidecar,
                    new XmpRatingSnapshot(
                        XmpRatingState.Missing, null, XmpRatingSource.Sidecar, Strings.Reason.SidecarEmpty));
            }

            if (properties.Size is { } size && size > MaxSidecarBytes)
            {
                return new RatingSourceState(
                    XmpRatingSource.Sidecar,
                    sidecar,
                    XmpRatingSnapshot.Unreadable(
                        XmpRatingSource.Sidecar, Strings.Reason.SidecarTooLarge));
            }

            await using var stream = await sidecar.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream(properties.Size is { } length ? (int)length : 0);
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            var snapshot = XmpRatingReader.ReadPacket(buffer.ToArray(), XmpRatingSource.Sidecar);
            if (snapshot.State == XmpRatingState.Missing)
            {
                snapshot = snapshot with { Error = Strings.Reason.SidecarNoRating };
            }

            return new RatingSourceState(XmpRatingSource.Sidecar, sidecar, snapshot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsContentCorruption(exception))
        {
            // 包内容损坏（XML/XMP 解析失败）按 Invalid；读不进来（I/O、权限）才是 Unreadable。
            return new RatingSourceState(
                XmpRatingSource.Sidecar,
                sidecar,
                new XmpRatingSnapshot(
                    XmpRatingState.Invalid,
                    null,
                    XmpRatingSource.Sidecar,
                    Strings.Reason.SidecarParseFailed(Platform.StatusMessages.ReasonFor(exception))));
        }
        catch (Exception exception) when (!throwOnStorageFailure || !StorageException.IsAvailabilityFailure(exception))
        {
            return new RatingSourceState(
                XmpRatingSource.Sidecar,
                sidecar,
                XmpRatingSnapshot.Unreadable(
                    XmpRatingSource.Sidecar,
                    Strings.Reason.SidecarReadFailed(Platform.StatusMessages.ReasonFor(exception))));
        }
    }

    /// <summary>包内容本身无法解析（与“来源读不进来”区分）。</summary>
    internal static bool IsContentCorruption(Exception exception) =>
        exception is XmpException or XmlException;

    /// <summary>找出照片对应的全部已存在 sidecar 候选；有索引时不再触碰目录。</summary>
    public static async Task<IReadOnlyList<Storage.IFileRef>> ResolveSidecarsAsync(
        Storage.IFileRef photo,
        RatingSidecarIndex? sidecarIndex,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(photo);
        if (sidecarIndex != null) return sidecarIndex.FindAll(photo.Name);
        return await FindSidecarsAsync(photo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 不走索引，按统一目录发现口径枚举照片所在目录的全部已存在 sidecar 候选
    /// （扩展名忽略大小写、保留真实拼写、按 StorageId 去重）。
    /// </summary>
    public static Task<IReadOnlyList<Storage.IFileRef>> FindSidecarsAsync(
        Storage.IFileRef photo,
        CancellationToken cancellationToken = default)
        => XmpSidecarDiscovery.FindSidecarsAsync(photo, cancellationToken);

    /// <summary>找出照片对应的唯一已存在 sidecar；没有或存在多个无法唯一归属的候选时返回 null。</summary>
    public static async Task<Storage.IFileRef?> ResolveSidecarAsync(
        Storage.IFileRef photo,
        RatingSidecarIndex? sidecarIndex,
        CancellationToken cancellationToken = default)
    {
        var sidecars = await ResolveSidecarsAsync(photo, sidecarIndex, cancellationToken).ConfigureAwait(false);
        return sidecars.Count == 1 ? sidecars[0] : null;
    }
}
