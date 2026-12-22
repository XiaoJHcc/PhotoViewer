using System.IO.Compression;
using System.Text.Json;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// 中立 Profile 备份包：仅打包目录索引中已导入的 Profile，manifest 引用纯文件名内容条目，
/// ZipArchive 写新副本不覆盖已有文件；导入前复核全部内容摘要与 DCP 语义指纹后再合并落盘。
/// </summary>
public static class ProfileBackupPackage
{
    public const int SchemaVersion = 1;
    public const string PackageKind = "photoviewer.raw-profile-backup";
    public const string ManifestEntryName = "manifest.json";

    /// <summary>manifest.json 解压后大小上限（1 MiB）。</summary>
    public const int MaxManifestBytes = 1024 * 1024;

    /// <summary>manifest 条目数上限（紧凑 JSON 下可独立于 1 MiB 字节上限触发）。</summary>
    public const int MaxManifestEntries = 2048;

    private static readonly DateTimeOffset DeterministicTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static async Task ExportAsync(
        ProfileCatalog catalog,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string destinationFull = Path.GetFullPath(destinationPath);
        if (string.Equals(destinationFull, catalog.IndexPath, StringComparison.Ordinal) || File.Exists(destinationFull))
            throw new ProfilePackageException($"备份目标已存在或属于目录文件，拒绝覆盖：{destinationPath}");

        string destinationDirectory = Path.GetDirectoryName(destinationFull)
            ?? throw new ProfilePackageException("备份目标路径无有效目录");
        Directory.CreateDirectory(destinationDirectory);
        string tempPath = Path.Combine(destinationDirectory, $".profile-backup-{Guid.NewGuid():N}.tmp");
        try
        {
            await catalog.WithLockAsync(async () =>
            {
                var entries = await catalog.LoadEntriesInternalAsync(cancellationToken).ConfigureAwait(false);
                entries.Sort(ProfileCatalog.CompareEntries);
                var dcpFingerprint = catalog.DcpFingerprint;
                if (entries.Any(e => e.Kind == RawProfileKind.Dcp) && dcpFingerprint is null)
                    throw new ProfilePackageException("导出包含 DCP 的备份包需要目录注入 IDcpProfileFingerprint 以复核语义指纹");

                await using var fileStream = new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 65536,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                });
                using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var manifestEntries = new List<ProfileBackupEntryDto>(entries.Count);
                    foreach (var entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string blobPath = catalog.GetContentPath(entry);
                        if (!File.Exists(blobPath))
                            throw new ProfilePackageException($"目录缺少 Profile 内容文件：{entry.FileName}");

                        var zipEntry = archive.CreateEntry(entry.FileName, CompressionLevel.Optimal);
                        zipEntry.LastWriteTime = DeterministicTimestamp;
                        if (entry.Kind == RawProfileKind.Lcp)
                        {
                            string hash;
                            using (var output = zipEntry.Open())
                            await using (var input = new FileStream(blobPath, new FileStreamOptions
                            {
                                Mode = FileMode.Open,
                                Access = FileAccess.Read,
                                Share = FileShare.ReadWrite | FileShare.Delete,
                                BufferSize = 65536,
                                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                            }))
                            {
                                hash = await LcpProfileDigest.CopyAndComputeAsync(input, output, cancellationToken)
                                    .ConfigureAwait(false);
                            }

                            if (!string.Equals(hash, entry.Digest, StringComparison.Ordinal))
                                throw new ProfilePackageException($"备份前内容摘要复核失败：{entry.FileName}");
                        }
                        else
                        {
                            byte[] bytes = await ReadBlobBytesForPackageAsync(blobPath, entry.FileName, cancellationToken)
                                .ConfigureAwait(false);
                            if (!string.Equals(LcpProfileDigest.ComputeBytes(bytes), entry.Digest, StringComparison.Ordinal))
                                throw new ProfilePackageException($"备份前内容摘要复核失败：{entry.FileName}");
                            using (var output = zipEntry.Open())
                            {
                                await output.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                            }

                            VerifyDcpSemanticMetadata(
                                dcpFingerprint!,
                                bytes,
                                entry.Name,
                                entry.Alias,
                                entry.UniqueCameraModel,
                                entry.CameraProfileDigest,
                                entry.RenderDataFingerprint,
                                entry.FileName,
                                cancellationToken);
                        }

                        manifestEntries.Add(new ProfileBackupEntryDto
                        {
                            Kind = ProfileCatalog.KindToWire(entry.Kind),
                            Name = entry.Name,
                            Digest = entry.Digest,
                            FileName = entry.FileName,
                            ContentFile = entry.FileName,
                            Alias = entry.Alias,
                            UniqueCameraModel = entry.UniqueCameraModel,
                            CameraProfileDigest = entry.CameraProfileDigest,
                            RenderDataFingerprint = entry.RenderDataFingerprint,
                        });
                    }

                    var manifest = new ProfileBackupManifestDto
                    {
                        SchemaVersion = SchemaVersion,
                        PackageKind = PackageKind,
                        Entries = manifestEntries,
                    };
                    byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
                        manifest,
                        ProfileCatalogJsonContext.Default.ProfileBackupManifestDto);
                    if (manifestBytes.Length > MaxManifestBytes)
                        throw new ProfilePackageException("导出 manifest 超过 1 MiB 大小上限，目录条目或字段长度异常");

                    var manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                    manifestEntry.LastWriteTime = DeterministicTimestamp;
                    using (var manifestStream = manifestEntry.Open())
                    {
                        await manifestStream.WriteAsync(manifestBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                fileStream.Flush(flushToDisk: true);
            }, cancellationToken).ConfigureAwait(false);

            File.Move(tempPath, destinationFull, overwrite: false);
        }
        finally
        {
            ProfileCatalog.TryDeleteFile(tempPath);
        }
    }

    public static async Task<ProfilePackageImportResult> ImportAsync(
        ProfileCatalog catalog,
        string packagePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        if (!File.Exists(packagePath))
            throw new ProfilePackageException($"备份包不存在：{packagePath}");

        await using var stream = new FileStream(packagePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = 65536,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        return await ImportAsync(catalog, stream, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ProfilePackageImportResult> ImportAsync(
        ProfileCatalog catalog,
        Stream packageStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(packageStream);
        if (!packageStream.CanRead)
            throw new ArgumentException("备份包流不可读", nameof(packageStream));

        cancellationToken.ThrowIfCancellationRequested();
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(packageStream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException exception)
        {
            throw new ProfilePackageException("备份包不是有效的 Zip 文件", exception);
        }

        using (archive)
        {
            var entriesByName = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var zipEntry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ProfileCatalog.IsPureFileName(zipEntry.FullName))
                    throw new ProfilePackageException($"备份包含非法或越界路径条目：{zipEntry.FullName}");
                if (!entriesByName.TryAdd(zipEntry.FullName, zipEntry))
                    throw new ProfilePackageException($"备份包含重复条目：{zipEntry.FullName}");
            }

            if (!entriesByName.TryGetValue(ManifestEntryName, out var manifestZipEntry))
                throw new ProfilePackageException("备份包缺少 manifest.json");
            if (manifestZipEntry.Length > MaxManifestBytes)
                throw new ProfilePackageException("备份 manifest 超过 1 MiB 大小上限");

            byte[] manifestBytes;
            using (var manifestStream = manifestZipEntry.Open())
            {
                try
                {
                    manifestBytes = await LcpProfileDigest.ReadAllBytesAsync(
                        manifestStream, MaxManifestBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException exception)
                {
                    throw new ProfilePackageException("备份 manifest 读取超过 1 MiB 上限或数据损坏", exception);
                }
            }

            ProfileBackupManifestDto? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(manifestBytes, ProfileCatalogJsonContext.Default.ProfileBackupManifestDto);
            }
            catch (JsonException exception)
            {
                throw new ProfilePackageException("备份 manifest 不是有效 JSON", exception);
            }

            if (manifest is null
                || manifest.SchemaVersion != SchemaVersion
                || !string.Equals(manifest.PackageKind, PackageKind, StringComparison.Ordinal)
                || manifest.Entries is null)
            {
                throw new ProfilePackageException("备份 manifest schema 或 packageKind 不受支持");
            }

            if (manifest.Entries.Count > MaxManifestEntries)
                throw new ProfilePackageException($"备份 manifest 条目数超过上限 {MaxManifestEntries}");

            var validatedItems = new List<ValidatedPackageItem>(manifest.Entries.Count);
            var referencedFiles = new HashSet<string>(StringComparer.Ordinal);
            var seenContent = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in manifest.Entries)
            {
                if (item is null || !ProfileCatalog.TryParseKind(item.Kind, out var kind))
                    throw new ProfilePackageException("备份 manifest 包含非法 kind");
                string expectedFileName = ProfileCatalog.BuildFileName(kind, item.Digest ?? string.Empty);
                if (!LcpProfileDigest.IsValidDigest(item.Digest)
                    || !string.Equals(item.FileName, expectedFileName, StringComparison.Ordinal)
                    || !ProfileCatalog.IsPureFileName(item.FileName)
                    || !ProfileCatalog.IsPureFileName(item.ContentFile)
                    || !string.Equals(item.ContentFile, item.FileName, StringComparison.Ordinal)
                    || !ProfileCatalog.IsPureFileName(item.Alias)
                    || !string.Equals(Path.GetExtension(item.Alias), "." + item.Kind, StringComparison.OrdinalIgnoreCase)
                    || item.Name is null
                    || !ProfileCatalog.HasValidSemanticFingerprints(kind, item.CameraProfileDigest, item.RenderDataFingerprint))
                {
                    throw new ProfilePackageException($"备份 manifest 条目非法或引用非纯文件名：{item.FileName}");
                }

                string contentKey = ((int)kind).ToString() + ":" + item.Digest;
                if (!referencedFiles.Add(item.ContentFile) || !seenContent.Add(contentKey))
                    throw new ProfilePackageException($"备份 manifest 包含重复内容引用：{item.ContentFile}");
                if (!entriesByName.ContainsKey(item.ContentFile))
                    throw new ProfilePackageException($"备份缺少 manifest 引用的内容文件：{item.ContentFile}");

                validatedItems.Add(new ValidatedPackageItem(
                    kind, item.Name, item.Digest, item.FileName, item.Alias, item.UniqueCameraModel,
                    item.CameraProfileDigest, item.RenderDataFingerprint, item.ContentFile));
            }

            foreach (string zipName in entriesByName.Keys)
            {
                if (!string.Equals(zipName, ManifestEntryName, StringComparison.Ordinal) && !referencedFiles.Contains(zipName))
                    throw new ProfilePackageException($"备份包含 manifest 未引用的内容条目：{zipName}");
            }

            bool hasDcp = validatedItems.Any(i => i.Kind == RawProfileKind.Dcp);
            IDcpProfileFingerprint? dcpFingerprint = catalog.DcpFingerprint;
            if (hasDcp && dcpFingerprint is null)
                throw new ProfilePackageException("备份包包含 DCP Profile，目录必须注入 IDcpProfileFingerprint 才能复核导入");

            if (hasDcp)
            {
                foreach (var item in validatedItems.Where(i => i.Kind == RawProfileKind.Dcp))
                {
                    if (entriesByName[item.ContentFile].Length > ProfileCatalog.MaxDcpContentBytes)
                        throw new ProfilePackageException($"备份内 DCP 内容超过 64 MiB 上限：{item.FileName}");
                }
            }

            _ = await catalog.GetEntriesAsync(cancellationToken).ConfigureAwait(false);

            Directory.CreateDirectory(catalog.RootDirectory);
            string stagingDirectory = Path.Combine(catalog.RootDirectory, $".pkg-stage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                foreach (var item in validatedItems)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string stagedPath = Path.Combine(stagingDirectory, item.FileName);
                    string hash;
                    await using (var input = entriesByName[item.ContentFile].Open())
                    await using (var output = new FileStream(stagedPath, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        BufferSize = 65536,
                        Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                    }))
                    {
                        hash = await LcpProfileDigest.CopyAndComputeAsync(input, output, cancellationToken).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }

                    if (!string.Equals(hash, item.Digest, StringComparison.Ordinal))
                        throw new ProfilePackageException($"备份内容摘要复核失败：{item.FileName}");
                }

                if (hasDcp)
                {
                    foreach (var item in validatedItems.Where(i => i.Kind == RawProfileKind.Dcp))
                    {
                        string stagedPath = Path.Combine(stagingDirectory, item.FileName);
                        byte[] stagedBytes = await ReadBlobBytesForPackageAsync(stagedPath, item.FileName, cancellationToken)
                            .ConfigureAwait(false);
                        if (!string.Equals(LcpProfileDigest.ComputeBytes(stagedBytes), item.Digest, StringComparison.Ordinal))
                            throw new ProfilePackageException($"备份内容摘要复核失败：{item.FileName}");

                        VerifyDcpSemanticMetadata(
                            dcpFingerprint!,
                            stagedBytes,
                            item.Name,
                            item.Alias,
                            item.UniqueCameraModel,
                            item.CameraProfileDigest,
                            item.RenderDataFingerprint,
                            item.FileName,
                            cancellationToken);
                    }
                }

                return await catalog.WithLockAsync(async () =>
                {
                    var current = await catalog.LoadEntriesInternalAsync(cancellationToken).ConfigureAwait(false);
                    var merged = new List<ProfileCatalogEntry>(current);
                    int added = 0;
                    int existing = 0;
                    foreach (var item in validatedItems)
                    {
                        string targetBlob = Path.Combine(catalog.RootDirectory, item.FileName);
                        if (File.Exists(targetBlob))
                        {
                            string localDigest = await ProfileCatalog.HashLocalFileAsync(targetBlob, cancellationToken)
                                .ConfigureAwait(false);
                            if (!string.Equals(localDigest, item.Digest, StringComparison.Ordinal))
                                throw new ProfileCatalogException($"本地内容寻址文件摘要损坏：{item.FileName}");
                        }
                        else
                        {
                            string stagedPath = Path.Combine(stagingDirectory, item.FileName);
                            File.Move(stagedPath, targetBlob, overwrite: false);
                        }

                        bool alreadyPresent = merged.Any(e => e.Kind == item.Kind && e.Digest == item.Digest);
                        if (alreadyPresent)
                        {
                            existing++;
                        }
                        else
                        {
                            merged.Add(new ProfileCatalogEntry(
                                item.Kind, item.Name, item.Digest, item.FileName, item.Alias, item.UniqueCameraModel,
                                item.CameraProfileDigest, item.RenderDataFingerprint));
                            added++;
                        }
                    }

                    merged.Sort(ProfileCatalog.CompareEntries);
                    await catalog.SaveIndexInternalAsync(merged, cancellationToken).ConfigureAwait(false);
                    return new ProfilePackageImportResult(added, existing);
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try { Directory.Delete(stagingDirectory, recursive: true); } catch { }
            }
        }
    }

    private static async Task<byte[]> ReadBlobBytesForPackageAsync(
        string path,
        string fileName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ProfileCatalog.ReadLocalBytesLimitedAsync(path, ProfileCatalog.MaxDcpContentBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            throw new ProfilePackageException($"DCP 内容超过 64 MiB 读取上限：{fileName}", exception);
        }
    }

    private static void VerifyDcpSemanticMetadata(
        IDcpProfileFingerprint fingerprint,
        byte[] content,
        string expectedName,
        string alias,
        string? expectedUniqueCameraModel,
        string? expectedCameraProfileDigest,
        string? expectedRenderDataFingerprint,
        string label,
        CancellationToken cancellationToken)
    {
        DcpProfileFingerprint actual;
        try
        {
            actual = fingerprint.Compute(content, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ProfilePackageException($"DCP 语义指纹重算失败：{label}", exception);
        }

        if (actual is null || !ProfileCatalog.TryResolveDcpSemanticDigests(actual, out string cameraDigest, out string renderDigest))
            throw new ProfilePackageException($"DCP 语义指纹重算返回非法摘要：{label}");

        string actualName = ProfileCatalog.ResolveEntryName(RawProfileKind.Dcp, actual.Name, alias);
        if (!string.Equals(actualName, expectedName, StringComparison.Ordinal)
            || !string.Equals(actual.UniqueCameraModel, expectedUniqueCameraModel, StringComparison.Ordinal)
            || !string.Equals(cameraDigest, expectedCameraProfileDigest, StringComparison.Ordinal)
            || !string.Equals(renderDigest, expectedRenderDataFingerprint, StringComparison.Ordinal))
        {
            throw new ProfilePackageException($"DCP 语义指纹复核不一致：{label}");
        }
    }

    private sealed record ValidatedPackageItem(
        RawProfileKind Kind,
        string Name,
        string Digest,
        string FileName,
        string Alias,
        string? UniqueCameraModel,
        string? CameraProfileDigest,
        string? RenderDataFingerprint,
        string ContentFile);
}
