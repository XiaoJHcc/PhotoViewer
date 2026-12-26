using System.Collections.Concurrent;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Rating.Sync;

/// <summary>
/// 星级同步工作区扫描器：枚举目录、读取身份/内嵌星级/canonical XMP 包，并按
/// <see cref="PhotoIdentityMatcher"/> 的确定性身份归并为逻辑照片行。
/// 全程只读；单个文件读取失败降级为单元格诊断，不中断整个扫描。
/// </summary>
public static class RatingSyncWorkspaceBuilder
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".hif", ".heic", ".heif", ".avif", ".png",
        ".webp", ".tif", ".tiff", ".bmp", ".arw", ".dng", ".cr2", ".cr3", ".nef",
        ".orf", ".rw2", ".srw",
    };

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".arw", ".dng", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".srw",
    };

    /// <summary>
    /// 扫描目录并生成矩阵工作区。没有目录时只查询 <c>library.db</c> 的资产与星级，
    /// 生成一张只含 <c>DB</c> 列的矩阵。
    /// </summary>
    public static async Task<RatingSyncWorkspace> BuildAsync(
        IReadOnlyList<IFolderRef> folders,
        IFolderRef? currentMainFolder = null,
        IProgress<RatingSyncScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var scopes = BuildScopes(folders, currentMainFolder);
        var folderScopes = scopes
            .Where(scope => scope.Kind == RatingSyncScopeKind.Folder)
            .ToArray();
        if (folderScopes.Length == 0)
            return await BuildDatabaseOnlyAsync(scopes[0], cancellationToken).ConfigureAwait(false);

        var scans = new List<FolderScan>(folderScopes.Length);
        foreach (var scope in folderScopes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scans.Add(await EnumerateFolderAsync(scope, cancellationToken).ConfigureAwait(false));
        }

        int totalFiles = scans.Sum(scan => scan.Photos.Count);
        int completedFiles = 0;
        var sidecarSnapshots = new ConcurrentDictionary<string, SidecarScanResult>(StringComparer.Ordinal);
        foreach (var scan in scans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int parallelism = Math.Max(1, scan.Scope.Profile.MetadataParallelism);

            var sidecarFiles = scan.SidecarFiles
                .GroupBy(file => file.StorageId.Value, StringComparer.Ordinal)
                .Select(group => group.First())
                .Where(file => !sidecarSnapshots.ContainsKey(file.StorageId.Value))
                .ToArray();
            await Parallel.ForEachAsync(
                    sidecarFiles,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = cancellationToken,
                    },
                    async (sidecar, token) =>
                    {
                        var revision = await TryReadRevisionAsync(sidecar, token).ConfigureAwait(false);
                        var state = await RatingSourceReader.ReadSidecarAsync(sidecar, token).ConfigureAwait(false);
                        sidecarSnapshots[sidecar.StorageId.Value] = new SidecarScanResult(state.Snapshot, revision);
                    })
                .ConfigureAwait(false);

            var probes = new ConcurrentBag<FileProbe>();
            await Parallel.ForEachAsync(
                    scan.Photos,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = cancellationToken,
                    },
                    async (file, token) =>
                    {
                        var probe = await ProbeFileAsync(scan.Scope, file, token).ConfigureAwait(false);
                        probes.Add(probe);
                        int completed = Interlocked.Increment(ref completedFiles);
                        progress?.Report(new RatingSyncScanProgress(completed, totalFiles, scan.Scope.Name));
                    })
                .ConfigureAwait(false);

            scan.Probes.AddRange(probes
                .OrderBy(probe => probe.File.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(probe => probe.File.Name, StringComparer.Ordinal));
        }

        var buckets = BuildBuckets(scans);
        var assetIds = buckets
            .Select(bucket => bucket.AssetId)
            .Where(assetId => !string.IsNullOrEmpty(assetId))
            .Select(assetId => assetId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        IReadOnlyDictionary<string, PhotoRatingRecord> ratings = assetIds.Length == 0
            ? new Dictionary<string, PhotoRatingRecord>(StringComparer.Ordinal)
            : await PhotoLibraryDatabase.GetRatingsAsync(assetIds, cancellationToken).ConfigureAwait(false);

        var columns = BuildColumns(scans);
        var columnsById = columns.ToDictionary(column => column.Id, StringComparer.Ordinal);
        var rows = BuildRows(buckets, scans, columns, columnsById, ratings, sidecarSnapshots);
        return new RatingSyncWorkspace(scopes, columns, SortRows(rows), DateTime.UtcNow);
    }

    private static async Task<RatingSyncWorkspace> BuildDatabaseOnlyAsync(
        RatingSyncScope databaseScope,
        CancellationToken cancellationToken)
    {
        var entries = await PhotoLibraryDatabase.ListAssetRatingsAsync(cancellationToken).ConfigureAwait(false);
        var column = new RatingSyncColumn(
            RatingSyncScope.DatabaseColumnId,
            databaseScope.Id,
            databaseScope.DisambiguatedName,
            RatingSyncColumnKind.Database,
            FormatTag: null,
            HeaderTitle: "DB",
            IsWritable: true,
            HasExistingItems: true);

        var rows = new List<RatingSyncRow>(entries.Count);
        foreach (var entry in entries)
        {
            var asset = entry.Asset;
            var snapshot = ToDatabaseSnapshot(entry.Rating);
            var cells = new Dictionary<string, RatingSyncCell>(StringComparer.Ordinal)
            {
                [column.Id] = new RatingSyncCell(
                    column.Id,
                    databaseScope.Id,
                    RatingSyncColumnKind.Database,
                    Exists: entry.Rating != null,
                    File: null,
                    Folder: null,
                    PreferredSidecarStem: null,
                    Snapshot: snapshot,
                    HasCanonicalXmpPacket: false,
                    NoEmbeddedXmpPacket: false,
                    IsWritable: true,
                    DiagnosticDetail: null,
                    DatabaseRevision: entry.Rating?.Revision),
            };
            rows.Add(new RatingSyncRow(
                "asset:" + asset.AssetId,
                asset.AssetId,
                asset.Identity,
                RatingSyncRowMatchKind.UniqueMatched,
                DatabasePrimaryName(asset),
                asset.Identity.CaptureWallTime,
                cells,
                new Dictionary<string, string>(StringComparer.Ordinal)));
        }

        return new RatingSyncWorkspace(
            new[] { databaseScope },
            new[] { column },
            SortRows(rows),
            DateTime.UtcNow);
    }

    private static IReadOnlyList<RatingSyncScope> BuildScopes(
        IReadOnlyList<IFolderRef> folders,
        IFolderRef? currentMainFolder)
    {
        var scopes = new List<RatingSyncScope>
        {
            new(
                RatingSyncScope.DatabaseScopeId,
                RatingSyncScopeKind.Database,
                Strings.Rating.SourceDatabase,
                "DB",
                Folder: null,
                IsCurrentMainFolder: false,
                CanRemove: false,
                StorageProfile.LocalFast),
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<IFolderRef>();
        foreach (var folder in folders)
        {
            if (folder is null) continue;
            if (seen.Add(folder.StorageId.Value)) unique.Add(folder);
        }

        var duplicateNames = new HashSet<string>(
            unique
                .GroupBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key),
            StringComparer.OrdinalIgnoreCase);
        var usedNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in unique)
        {
            bool isCurrentMain = currentMainFolder != null
                && currentMainFolder.StorageId == folder.StorageId;
            string baseName = duplicateNames.Contains(folder.Name)
                ? ParentDisplayName(folder) + "/" + folder.Name
                : folder.Name;
            string name = baseName;
            if (usedNames.TryGetValue(baseName, out int count))
            {
                count++;
                usedNames[baseName] = count;
                name = $"{baseName} ({count})";
            }
            else
            {
                usedNames[baseName] = 1;
            }

            scopes.Add(new RatingSyncScope(
                folder.StorageId.Value,
                RatingSyncScopeKind.Folder,
                folder.Name,
                name,
                folder,
                isCurrentMain,
                CanRemove: true,
                folder.Profile));
        }

        return scopes;
    }

    private static string ParentDisplayName(IFolderRef folder)
    {
        string? localPath = folder.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            string trimmed = localPath.TrimEnd(
                System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar);
            string? parent = System.IO.Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                string name = System.IO.Path.GetFileName(parent);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
        }

        var segments = folder.Path.Segments;
        if (segments.Length >= 2)
        {
            string parentSegment = segments[^2].TrimEnd('/');
            if (parentSegment.Length > 0) return Uri.UnescapeDataString(parentSegment);
        }

        return folder.Name;
    }

    private static async Task<FolderScan> EnumerateFolderAsync(
        RatingSyncScope scope,
        CancellationToken cancellationToken)
    {
        var folder = scope.Folder
            ?? throw new InvalidOperationException("目录作用域缺少目录引用");
        var scan = new FolderScan(scope, folder);
        await foreach (var item in folder.GetItemsAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not IFileRef file) continue;
            if (file.Name.StartsWith('.')) continue;
            if (scan.Sidecars.Add(file))
            {
                scan.SidecarFiles.Add(file);
                continue;
            }

            if (!SupportedImageExtensions.Contains(System.IO.Path.GetExtension(file.Name))) continue;
            scan.Photos.Add(file);
        }

        scan.Photos.Sort((left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return scan;
    }

    private static async Task<FileProbe> ProbeFileAsync(
        RatingSyncScope scope,
        IFileRef file,
        CancellationToken cancellationToken)
    {
        var revision = await TryReadRevisionAsync(file, cancellationToken).ConfigureAwait(false);
        PhotoIdentityProbe identity;
        XmpRatingSnapshot embedded;
        var result = await ExifLoader.LoadIdentityProbeAsync(file, cancellationToken).ConfigureAwait(false);
        if (result is { } value)
        {
            identity = value.Identity;
            embedded = value.Embedded;
        }
        else
        {
            identity = new PhotoIdentityProbe(originalStem: PhotoIdentityProbe.StemFromFileName(file.Name));
            embedded = XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, Strings.Reason.DatabaseMetadataReadFailed);
        }

        bool hasCanonicalPacket = false;
        bool noEmbeddedXmpPacket = false;
        string? diagnostic = null;
        var adapter = XmpRatingStoreFactory.TryCreateEmbeddedAdapter(file.Name);
        if (adapter != null && file.Profile.Tier != StorageAccessTier.RemoteProtocol)
        {
            try
            {
                var packet = await adapter.ReadCanonicalPacketAsync(file, cancellationToken).ConfigureAwait(false);
                hasCanonicalPacket = packet != null;
                noEmbeddedXmpPacket = packet is null;
            }
            catch (Exception exception) when (exception is StorageException or IOException)
            {
                diagnostic = Strings.Reason.XmpUnreadable;
                if (embedded.State == XmpRatingState.Missing)
                    embedded = XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, diagnostic);
            }
        }

        var dbMatch = identity.HasValidCaptureIdentity
            ? await PhotoLibraryDatabase.FindAssetAsync(identity, cancellationToken).ConfigureAwait(false)
            : new PhotoIdentityMatch(PhotoIdentityMatchKind.Unidentifiable, null);

        return new FileProbe(
            scope,
            file,
            System.IO.Path.GetFileNameWithoutExtension(file.Name),
            System.IO.Path.GetExtension(file.Name).ToLowerInvariant(),
            identity,
            embedded,
            hasCanonicalPacket,
            noEmbeddedXmpPacket,
            diagnostic,
            dbMatch,
            revision);
    }

    /// <summary>
    /// 扫描期修订快照：优先消费目录枚举携带的属性快照，否则只读查询一次基本属性；
    /// 读取失败按无修订记录（不阻断扫描，执行前仍会复核实际磁盘真值）。
    /// </summary>
    private static async Task<StorageRevision?> TryReadRevisionAsync(
        IFileRef file,
        CancellationToken cancellationToken)
    {
        try
        {
            var properties = file.TryGetEnumeratedBasicProperties()
                ?? await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            return properties.Exists ? properties.Revision : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IReadOnlyList<RowBucket> BuildBuckets(IReadOnlyList<FolderScan> scans)
    {
        var buckets = new Dictionary<string, RowBucket>(StringComparer.Ordinal);
        var index = new BucketIndex();
        var deferred = new List<FileProbe>();

        foreach (var scan in scans)
        {
            foreach (var probe in scan.Probes)
            {
                if (!probe.Identity.HasValidCaptureIdentity
                    || probe.DbMatch.Kind == PhotoIdentityMatchKind.Unidentifiable)
                {
                    var bucket = new RowBucket(LooseBucketKey(probe));
                    bucket.AddInitialProbe(probe);
                    buckets[bucket.Key] = bucket;
                    index.IndexBucket(bucket, bucket.MergedIdentity ?? probe.Identity);
                    continue;
                }

                if (probe.DbMatch.Kind == PhotoIdentityMatchKind.Ambiguous)
                {
                    MarkMatchingBucketsAmbiguous(
                        probe,
                        index.CollectCandidates(probe.Identity, buckets));
                    var bucket = new RowBucket(LooseBucketKey(probe)) { IsAmbiguous = true };
                    bucket.AddInitialProbe(probe);
                    buckets[bucket.Key] = bucket;
                    index.IndexBucket(bucket, bucket.MergedIdentity ?? probe.Identity);
                    continue;
                }

                if (probe.DbMatch.Candidate?.AssetId is { } assetId)
                {
                    if (!buckets.TryGetValue(assetId, out var bucket))
                    {
                        bucket = new RowBucket(assetId)
                        {
                            AssetId = assetId,
                            StoredStem = probe.DbMatch.Candidate.Probe.OriginalStem,
                            MergedIdentity = probe.DbMatch.Candidate.Probe,
                        };
                        foreach (var alias in probe.DbMatch.Candidate.NameAliases ?? Array.Empty<string>())
                            bucket.AddAlias(alias);
                        buckets[assetId] = bucket;
                        index.IndexBucket(bucket, bucket.MergedIdentity ?? probe.Identity);
                    }

                    AddProbe(bucket, probe, buckets, index, probe.DbMatch.Kind);
                    continue;
                }

                deferred.Add(probe);
            }
        }

        foreach (var probe in deferred)
        {
            var candidateBuckets = index.CollectCandidates(probe.Identity, buckets);
            var candidates = new List<PhotoIdentityCandidate>(candidateBuckets.Count);
            foreach (var bucket in candidateBuckets)
            {
                candidates.Add(new PhotoIdentityCandidate(
                    bucket.Key,
                    bucket.MergedIdentity ?? bucket.Files[0].Identity,
                    bucket.Aliases));
            }

            var match = PhotoIdentityMatcher.Match(probe.Identity, candidates);
            if (match.Kind is PhotoIdentityMatchKind.ExactUnique
                    or PhotoIdentityMatchKind.FullSignature
                    or PhotoIdentityMatchKind.RenamedExact
                && match.Candidate != null
                && buckets.TryGetValue(match.Candidate.AssetId, out var target))
            {
                AddProbe(target, probe, buckets, index, match.Kind);
                continue;
            }

            if (match.Kind == PhotoIdentityMatchKind.Ambiguous)
                MarkMatchingBucketsAmbiguous(probe, candidateBuckets);

            var fresh = new RowBucket(LooseBucketKey(probe))
            {
                IsAmbiguous = match.Kind == PhotoIdentityMatchKind.Ambiguous,
            };
            fresh.AddInitialProbe(probe);
            buckets[fresh.Key] = fresh;
            index.IndexBucket(fresh, fresh.MergedIdentity ?? probe.Identity);
        }

        foreach (var bucket in buckets.Values)
        {
            bucket.Files.Sort((left, right) =>
            {
                int byScope = StringComparer.Ordinal.Compare(left.Scope.Id, right.Scope.Id);
                return byScope != 0
                    ? byScope
                    : StringComparer.OrdinalIgnoreCase.Compare(left.File.Name, right.File.Name);
            });
        }

        return buckets.Values.ToArray();
    }

    private static void AddProbe(
        RowBucket bucket,
        FileProbe probe,
        IDictionary<string, RowBucket> buckets,
        BucketIndex index,
        PhotoIdentityMatchKind matchKind)
    {
        if (matchKind == PhotoIdentityMatchKind.RenamedExact && StemDiffers(bucket, probe))
            bucket.IsRenamed = true;

        if (bucket.Files.Any(existing => SameColumnSlot(existing, probe)))
        {
            bucket.IsAmbiguous = true;
            var duplicate = new RowBucket(LooseBucketKey(probe)) { IsAmbiguous = true };
            duplicate.AddInitialProbe(probe);
            buckets[duplicate.Key] = duplicate;
            index.IndexBucket(duplicate, duplicate.MergedIdentity ?? probe.Identity);
            return;
        }

        bucket.Files.Add(probe);
        bucket.MergeProbe(probe);
        index.IndexBucket(bucket, bucket.MergedIdentity ?? probe.Identity);
        if (probe.DbMatch.Kind == PhotoIdentityMatchKind.Ambiguous) bucket.IsAmbiguous = true;
    }

    /// <summary>L3 改名匹配只在主文件名确实不同（含数据库已存 stem）时标示双名对照。</summary>
    private static bool StemDiffers(RowBucket bucket, FileProbe probe)
    {
        if (bucket.StoredStem is { Length: > 0 } storedStem
            && !string.Equals(storedStem, probe.Stem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return bucket.Files.Count > 0
            && bucket.Files.All(file =>
                !string.Equals(file.Stem, probe.Stem, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>身份匹配到多个候选时，所有能单独命中的行都锁定为歧义，阻止自动写入。</summary>
    private static void MarkMatchingBucketsAmbiguous(FileProbe probe, IEnumerable<RowBucket> buckets)
    {
        foreach (var bucket in buckets)
        {
            var single = PhotoIdentityMatcher.Match(
                probe.Identity,
                new[]
                {
                    new PhotoIdentityCandidate(
                        bucket.Key,
                        bucket.MergedIdentity ?? bucket.Files[0].Identity,
                        bucket.Aliases),
                });
            if (single.Kind is not (PhotoIdentityMatchKind.NoMatch
                or PhotoIdentityMatchKind.Ambiguous
                or PhotoIdentityMatchKind.Unidentifiable))
            {
                bucket.IsAmbiguous = true;
            }
        }
    }

    private static bool SameColumnSlot(FileProbe left, FileProbe right) =>
        string.Equals(left.Scope.Id, right.Scope.Id, StringComparison.Ordinal)
        && string.Equals(left.Extension, right.Extension, StringComparison.OrdinalIgnoreCase);

    private static string LooseBucketKey(FileProbe probe) => "file:" + probe.File.StorageId.Value;

    private static IReadOnlyList<RatingSyncColumn> BuildColumns(IReadOnlyList<FolderScan> scans)
    {
        var columns = new List<RatingSyncColumn>
        {
            new(
                RatingSyncScope.DatabaseColumnId,
                RatingSyncScope.DatabaseScopeId,
                "DB",
                RatingSyncColumnKind.Database,
                FormatTag: null,
                HeaderTitle: "DB",
                IsWritable: true,
                HasExistingItems: true),
        };

        bool multipleFolders = scans.Count > 1;
        foreach (var scan in scans)
        {
            bool protocolSource = scan.Scope.Profile.Tier == StorageAccessTier.RemoteProtocol;
            var extensionGroups = scan.Photos
                .GroupBy(file => System.IO.Path.GetExtension(file.Name).ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => RawExtensions.Contains(group.Key) ? 0 : 1)
                .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var group in extensionGroups)
            {
                string extension = group.Key;
                string formatTag = extension.TrimStart('.').ToUpperInvariant();
                bool writable = !protocolSource
                    && group.All(file =>
                        XmpRatingStoreFactory.TryCreateEmbeddedAdapter(file.Name) != null
                        && file.Capabilities.RandomAccessWrite != StorageCapability.Unsupported);
                columns.Add(new RatingSyncColumn(
                    FormatColumnId(scan.Scope.Id, extension),
                    scan.Scope.Id,
                    scan.Scope.DisambiguatedName,
                    protocolSource ? RatingSyncColumnKind.Protocol : RatingSyncColumnKind.EmbeddedFormat,
                    formatTag,
                    multipleFolders ? $"{scan.Scope.DisambiguatedName}/{formatTag}" : formatTag,
                    writable,
                    HasExistingItems: true));
            }

            bool sidecarWritable = !protocolSource
                && (scan.Folder.Capabilities.AtomicCreate == StorageCapability.Supported
                    || scan.SidecarFiles.Any(file =>
                        file.Capabilities.RandomAccessWrite != StorageCapability.Unsupported));
            columns.Add(new RatingSyncColumn(
                SidecarColumnId(scan.Scope.Id),
                scan.Scope.Id,
                scan.Scope.DisambiguatedName,
                RatingSyncColumnKind.SidecarXmp,
                "XMP",
                multipleFolders ? $"{scan.Scope.DisambiguatedName}/XMP" : "XMP",
                sidecarWritable,
                HasExistingItems: scan.SidecarFiles.Count > 0));
        }

        return columns;
    }

    private static List<RatingSyncRow> BuildRows(
        IReadOnlyList<RowBucket> buckets,
        IReadOnlyList<FolderScan> scans,
        IReadOnlyList<RatingSyncColumn> columns,
        IReadOnlyDictionary<string, RatingSyncColumn> columnsById,
        IReadOnlyDictionary<string, PhotoRatingRecord> ratings,
        IReadOnlyDictionary<string, SidecarScanResult> sidecarSnapshots)
    {
        var scansByScope = scans.ToDictionary(scan => scan.Scope.Id, StringComparer.Ordinal);
        var databaseColumn = columns[0];
        var rows = new List<RatingSyncRow>(buckets.Count);

        foreach (var bucket in buckets)
        {
            var cells = new Dictionary<string, RatingSyncCell>(StringComparer.Ordinal);
            var scopeStems = new Dictionary<string, string>(StringComparer.Ordinal);

            PhotoRatingRecord? rating = null;
            if (bucket.AssetId != null) ratings.TryGetValue(bucket.AssetId, out rating);
            cells[databaseColumn.Id] = new RatingSyncCell(
                databaseColumn.Id,
                databaseColumn.ScopeId,
                RatingSyncColumnKind.Database,
                Exists: rating != null,
                File: null,
                Folder: null,
                PreferredSidecarStem: null,
                Snapshot: ToDatabaseSnapshot(rating),
                HasCanonicalXmpPacket: false,
                NoEmbeddedXmpPacket: false,
                IsWritable: true,
                DiagnosticDetail: null,
                DatabaseRevision: rating?.Revision);

            foreach (var group in bucket.Files.GroupBy(file => file.Scope.Id, StringComparer.Ordinal))
            {
                var first = group.First();
                var scan = scansByScope[group.Key];
                scopeStems[group.Key] = first.Stem;

                foreach (var probe in group)
                {
                    string columnId = FormatColumnId(group.Key, probe.Extension);
                    if (!columnsById.TryGetValue(columnId, out var column)) continue;
                    if (cells.ContainsKey(columnId)) continue;
                    cells[columnId] = new RatingSyncCell(
                        columnId,
                        group.Key,
                        column.Kind,
                        Exists: true,
                        File: probe.File,
                        Folder: scan.Scope.Folder,
                        PreferredSidecarStem: probe.Stem,
                        Snapshot: probe.Embedded,
                        HasCanonicalXmpPacket: probe.HasCanonicalXmpPacket,
                        NoEmbeddedXmpPacket: probe.NoEmbeddedXmpPacket,
                        IsWritable: column.IsWritable,
                        DiagnosticDetail: probe.Diagnostic,
                        Revision: probe.Revision);
                }

                string sidecarColumnId = SidecarColumnId(group.Key);
                if (!columnsById.TryGetValue(sidecarColumnId, out var sidecarColumn)) continue;
                var sidecarCandidates = scan.Sidecars.FindAll(first.File.Name);
                if (sidecarCandidates.Count > 1)
                {
                    // 同一主文件名存在多个无法唯一归属的 sidecar（如 .xmp 与 .XMP）：
                    // 整格标记冲突且不可写，规划器与执行器都不能猜测挑选其中一个写入。
                    cells[sidecarColumn.Id] = new RatingSyncCell(
                        sidecarColumn.Id,
                        group.Key,
                        RatingSyncColumnKind.SidecarXmp,
                        Exists: true,
                        File: null,
                        Folder: scan.Scope.Folder,
                        PreferredSidecarStem: first.Stem,
                        Snapshot: new XmpRatingSnapshot(
                            XmpRatingState.Conflict,
                            null,
                            XmpRatingSource.Sidecar,
                            XmpSidecarDiscovery.AmbiguousSidecarReason),
                        HasCanonicalXmpPacket: true,
                        NoEmbeddedXmpPacket: false,
                        IsWritable: false,
                        DiagnosticDetail: XmpSidecarDiscovery.AmbiguousSidecarReason);
                    continue;
                }

                var sidecarFile = sidecarCandidates.Count == 1 ? sidecarCandidates[0] : null;
                XmpRatingSnapshot sidecarSnapshot;
                StorageRevision? sidecarRevision = null;
                if (sidecarFile != null
                    && sidecarSnapshots.TryGetValue(sidecarFile.StorageId.Value, out var snapshot))
                {
                    sidecarSnapshot = snapshot.Snapshot;
                    sidecarRevision = snapshot.Revision;
                }
                else
                {
                    sidecarSnapshot = new XmpRatingSnapshot(
                        XmpRatingState.Missing,
                        null,
                        XmpRatingSource.Sidecar,
                        Strings.Rating.SidecarMissing);
                }

                cells[sidecarColumn.Id] = new RatingSyncCell(
                    sidecarColumn.Id,
                    group.Key,
                    RatingSyncColumnKind.SidecarXmp,
                    Exists: sidecarFile != null,
                    File: sidecarFile,
                    Folder: scan.Scope.Folder,
                    PreferredSidecarStem: first.Stem,
                    Snapshot: sidecarSnapshot,
                    HasCanonicalXmpPacket: sidecarFile != null,
                    NoEmbeddedXmpPacket: false,
                    IsWritable: sidecarColumn.IsWritable,
                    DiagnosticDetail: sidecarSnapshot.Error,
                    Revision: sidecarRevision);
            }

            rows.Add(new RatingSyncRow(
                RowIdFor(bucket),
                bucket.AssetId,
                bucket.MergedIdentity ?? bucket.Files[0].Identity,
                ResolveMatchKind(bucket),
                PrimaryNameFor(bucket),
                CaptureWallTimeFor(bucket),
                cells,
                scopeStems));
        }

        return rows;
    }

    private static RatingSyncRowMatchKind ResolveMatchKind(RowBucket bucket)
    {
        if (bucket.IsAmbiguous) return RatingSyncRowMatchKind.Ambiguous;
        if (bucket.Files.All(file => !file.Identity.HasValidCaptureIdentity))
            return RatingSyncRowMatchKind.Unidentifiable;
        return bucket.IsRenamed
            ? RatingSyncRowMatchKind.RenamedMatched
            : RatingSyncRowMatchKind.UniqueMatched;
    }

    private static string PrimaryNameFor(RowBucket bucket)
    {
        var stems = bucket.Files
            .Select(file => System.IO.Path.GetFileNameWithoutExtension(file.File.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (bucket.IsRenamed
            && bucket.StoredStem is { Length: > 0 } storedStem
            && !stems.Contains(storedStem, StringComparer.OrdinalIgnoreCase))
        {
            stems.Add(storedStem);
        }

        return stems.Count <= 1 ? stems[0] : string.Join(" ↔ ", stems.Take(2));
    }

    private static DateTime? CaptureWallTimeFor(RowBucket bucket)
    {
        foreach (var file in bucket.Files)
        {
            if (file.Identity.CaptureWallTime is { } wallTime) return wallTime;
        }

        return null;
    }

    private static string RowIdFor(RowBucket bucket) =>
        bucket.AssetId is { } assetId
            ? "asset:" + assetId
            : "file:" + bucket.Files[0].File.StorageId.Value;

    private static string DatabasePrimaryName(PhotoAssetRecord asset) =>
        string.IsNullOrWhiteSpace(asset.Identity.OriginalStem)
            ? asset.AssetId
            : asset.Identity.OriginalStem;

    private static XmpRatingSnapshot ToDatabaseSnapshot(PhotoRatingRecord? rating)
    {
        if (rating is null)
            return new XmpRatingSnapshot(XmpRatingState.Missing, null, XmpRatingSource.Database);

        return rating.State switch
        {
            PhotoRatingState.Rated => new XmpRatingSnapshot(
                XmpRatingState.Rated, rating.Value, XmpRatingSource.Database),
            PhotoRatingState.Rejected => new XmpRatingSnapshot(
                XmpRatingState.Rejected, -1, XmpRatingSource.Database),
            _ => new XmpRatingSnapshot(XmpRatingState.Missing, null, XmpRatingSource.Database),
        };
    }

    private static IReadOnlyList<RatingSyncRow> SortRows(IEnumerable<RatingSyncRow> rows) =>
        rows
            .OrderBy(row => row.CaptureWallTime.HasValue ? 0 : 1)
            .ThenBy(row => row.CaptureWallTime ?? DateTime.MinValue)
            .ThenBy(row => row.PrimaryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.RowId, StringComparer.Ordinal)
            .ToArray();

    private static string FormatColumnId(string scopeId, string extension) => scopeId + ":" + extension;

    private static string SidecarColumnId(string scopeId) => scopeId + ":xmp";

    private sealed record FileProbe(
        RatingSyncScope Scope,
        IFileRef File,
        string Stem,
        string Extension,
        PhotoIdentityProbe Identity,
        XmpRatingSnapshot Embedded,
        bool HasCanonicalXmpPacket,
        bool NoEmbeddedXmpPacket,
        string? Diagnostic,
        PhotoIdentityMatch DbMatch,
        StorageRevision? Revision = null);

    private readonly record struct SidecarScanResult(XmpRatingSnapshot Snapshot, StorageRevision? Revision);

    /// <summary>
    /// 身份候选倒排索引：按 <see cref="PhotoIdentityMatcher"/> 的 L1/L2/L3 必要条件登记，
    /// 查询得到候选的超集后仍由匹配器做最终判定。
    /// </summary>
    private sealed class BucketIndex
    {
        private readonly Dictionary<string, List<RowBucket>> _byUmid = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Serial, string UniqueId), List<RowBucket>> _bySerialUniqueId = new();
        private readonly Dictionary<(string Serial, long ShutterCount), List<RowBucket>> _bySerialShutter = new();
        private readonly Dictionary<DateTime, List<RowBucket>> _byWallTime = new();

        public void IndexBucket(RowBucket bucket, PhotoIdentityProbe probe)
        {
            string? umid = PhotoIdentityText.HasNonZeroIdentifier(probe.PtpUmid) ? probe.PtpUmid : null;
            if (umid != null && !string.Equals(bucket.IndexedUmid, umid, StringComparison.Ordinal))
            {
                Add(_byUmid, umid, bucket);
                bucket.IndexedUmid = umid;
            }

            bool hasSerial = PhotoIdentityText.HasNonZeroIdentifier(probe.CameraSerial);
            (string Serial, string UniqueId)? serialUnique = hasSerial
                && PhotoIdentityText.HasNonZeroIdentifier(probe.ImageUniqueId)
                ? (probe.CameraSerial!, probe.ImageUniqueId!)
                : null;
            if (serialUnique is { } serialUniqueKey
                && bucket.IndexedSerialUniqueId != serialUniqueKey)
            {
                Add(_bySerialUniqueId, serialUniqueKey, bucket);
                bucket.IndexedSerialUniqueId = serialUniqueKey;
            }

            (string Serial, long ShutterCount)? serialShutter = hasSerial
                && probe.ShutterCount is > 0
                ? (probe.CameraSerial!, probe.ShutterCount.Value)
                : null;
            if (serialShutter is { } serialShutterKey
                && bucket.IndexedSerialShutter != serialShutterKey)
            {
                Add(_bySerialShutter, serialShutterKey, bucket);
                bucket.IndexedSerialShutter = serialShutterKey;
            }

            if (PhotoIdentityText.NormalizeWallTime(probe.CaptureWallTime) is { } wallTime
                && bucket.IndexedWallTime != wallTime)
            {
                Add(_byWallTime, wallTime, bucket);
                bucket.IndexedWallTime = wallTime;
            }
        }

        public List<RowBucket> CollectCandidates(
            PhotoIdentityProbe probe,
            IDictionary<string, RowBucket> buckets)
        {
            var candidates = new List<RowBucket>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);

            void Append<TKey>(Dictionary<TKey, List<RowBucket>> map, TKey key)
                where TKey : notnull
            {
                if (!map.TryGetValue(key, out var indexed)) return;
                foreach (var bucket in indexed)
                {
                    if (!buckets.TryGetValue(bucket.Key, out var current)
                        || !ReferenceEquals(current, bucket))
                    {
                        continue;
                    }

                    if (seenKeys.Add(bucket.Key)) candidates.Add(bucket);
                }
            }

            if (PhotoIdentityText.HasNonZeroIdentifier(probe.PtpUmid))
                Append(_byUmid, probe.PtpUmid!);

            bool hasSerial = PhotoIdentityText.HasNonZeroIdentifier(probe.CameraSerial);
            if (hasSerial && PhotoIdentityText.HasNonZeroIdentifier(probe.ImageUniqueId))
                Append(_bySerialUniqueId, (probe.CameraSerial!, probe.ImageUniqueId!));
            if (hasSerial && probe.ShutterCount is > 0)
                Append(_bySerialShutter, (probe.CameraSerial!, probe.ShutterCount.Value));

            if (PhotoIdentityText.NormalizeWallTime(probe.CaptureWallTime) is { } wallTime)
                Append(_byWallTime, wallTime);

            return candidates;
        }

        private static void Add<TKey>(
            Dictionary<TKey, List<RowBucket>> map,
            TKey key,
            RowBucket bucket) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<RowBucket>();
                map[key] = list;
            }

            list.Add(bucket);
        }
    }

    private sealed class RowBucket
    {
        private IReadOnlyList<string>? _aliases;

        public RowBucket(string key) => Key = key;

        public string Key { get; }

        public List<FileProbe> Files { get; } = [];

        public string? AssetId { get; init; }

        public string? StoredStem { get; init; }

        /// <summary>入桶文件的合并身份：后到文件只补空列，不覆盖已存非空真值。</summary>
        public PhotoIdentityProbe? MergedIdentity { get; set; }

        /// <summary>已存别名与所有入桶文件主文件名 stem 的并集，供 L2/L3 匹配。</summary>
        public HashSet<string> AliasSet { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Aliases => _aliases ??= AliasSet.ToArray();

        public bool IsAmbiguous { get; set; }

        public bool IsRenamed { get; set; }

        public string? IndexedUmid { get; set; }

        public (string Serial, string UniqueId)? IndexedSerialUniqueId { get; set; }

        public (string Serial, long ShutterCount)? IndexedSerialShutter { get; set; }

        public DateTime? IndexedWallTime { get; set; }

        public void AddInitialProbe(FileProbe probe)
        {
            Files.Add(probe);
            MergeProbe(probe);
        }

        public void MergeProbe(FileProbe probe)
        {
            MergedIdentity = MergedIdentity is { } current
                ? PhotoIdentityMatcher.Enrich(current, probe.Identity)
                : probe.Identity;
            AddAlias(probe.Stem);
        }

        public void AddAlias(string? alias)
        {
            if (string.IsNullOrEmpty(alias)) return;
            if (AliasSet.Add(alias)) _aliases = null;
        }
    }

    private sealed class FolderScan
    {
        public FolderScan(RatingSyncScope scope, IFolderRef folder)
        {
            Scope = scope;
            Folder = folder;
        }

        public RatingSyncScope Scope { get; }

        public IFolderRef Folder { get; }

        public RatingSidecarIndex Sidecars { get; } = new();

        public List<IFileRef> SidecarFiles { get; } = [];

        public List<IFileRef> Photos { get; } = [];

        public List<FileProbe> Probes { get; } = [];
    }
}
