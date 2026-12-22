using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// 本地 Profile 目录：按全文件 MD5 大写 hex 内容寻址保存 &lt;digest&gt;.dcp / &lt;digest&gt;.lcp，
/// 索引以 schemaVersion=1 JSON 原子替换持久化并在写后回读复核。生产根由调用方显式传入。
/// 同一根目录的全部实例共享进程级根锁串行化导入与备份合并。
/// </summary>
public sealed class ProfileCatalog
{
    public const int SchemaVersion = 1;
    public const string IndexFileName = "catalog.json";

    /// <summary>DCP 指纹计算所需内存读取上限（64 MiB）。</summary>
    public const int MaxDcpContentBytes = 64 * 1024 * 1024;

    private readonly IDcpProfileFingerprint? _dcpFingerprint;

    public ProfileCatalog(string rootDirectory, IDcpProfileFingerprint? dcpFingerprint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        _dcpFingerprint = dcpFingerprint;
    }

    public string RootDirectory { get; }

    public string IndexPath => Path.Combine(RootDirectory, IndexFileName);

    public IDcpProfileFingerprint? DcpFingerprint => _dcpFingerprint;

    public async Task<IReadOnlyList<ProfileCatalogEntry>> GetEntriesAsync(CancellationToken cancellationToken = default)
    {
        var entries = await LoadEntriesInternalAsync(cancellationToken).ConfigureAwait(false);
        return entries.ToArray();
    }

    public string GetContentPath(ProfileCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!IsPureFileName(entry.FileName))
            throw new ArgumentException($"非法的 Profile 文件名：{entry.FileName}", nameof(entry));
        return Path.Combine(RootDirectory, entry.FileName);
    }

    public async Task<bool> VerifyContentAsync(ProfileCatalogEntry entry, CancellationToken cancellationToken = default)
    {
        string path = GetContentPath(entry);
        if (!File.Exists(path)) return false;
        string digest = await HashLocalFileAsync(path, cancellationToken).ConfigureAwait(false);
        return string.Equals(digest, entry.Digest, StringComparison.Ordinal);
    }

    public async Task<ProfileCatalogImportResult> ImportAsync(
        IFileRef source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        string alias = source.Name;
        if (!IsPureFileName(alias))
            throw new ProfileCatalogException($"源文件名不是纯文件名：{alias}");

        RawProfileKind kind = ResolveKindFromExtension(alias);
        if (kind == RawProfileKind.Dcp && _dcpFingerprint is null)
            throw new InvalidOperationException("导入 DCP Profile 需要注入 IDcpProfileFingerprint 摘要端口");

        Directory.CreateDirectory(RootDirectory);
        string stagePath = Path.Combine(RootDirectory, $".stage.{Guid.NewGuid():N}.tmp");
        string digest;
        string name;
        string? uniqueCameraModel;
        string? cameraProfileDigest = null;
        string? renderDataFingerprint = null;
        try
        {
            await using var input = await source.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
            await using (var stage = new FileStream(stagePath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 65536,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            }))
            {
                if (kind == RawProfileKind.Lcp)
                {
                    digest = await LcpProfileDigest.CopyAndComputeAsync(input, stage, cancellationToken).ConfigureAwait(false);
                    name = ResolveEntryName(kind, null, alias);
                    uniqueCameraModel = null;
                }
                else
                {
                    byte[] content;
                    try
                    {
                        content = await LcpProfileDigest.ReadAllBytesAsync(input, MaxDcpContentBytes, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (InvalidDataException exception)
                    {
                        throw new ProfileCatalogException($"DCP 文件超过 64 MiB 内存读取上限：{alias}", exception);
                    }

                    digest = LcpProfileDigest.ComputeBytes(content);
                    var fingerprint = _dcpFingerprint!.Compute(content, cancellationToken)
                        ?? throw new ProfileCatalogException("DCP 摘要端口返回了空结果");
                    if (!TryResolveDcpSemanticDigests(fingerprint, out cameraProfileDigest, out renderDataFingerprint))
                        throw new ProfileCatalogException("DCP 摘要端口的 Full/Render 必须是 32 位十六进制 MD5 摘要");
                    name = ResolveEntryName(kind, fingerprint.Name, alias);
                    uniqueCameraModel = fingerprint.UniqueCameraModel;
                    await stage.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
                }

                await stage.FlushAsync(cancellationToken).ConfigureAwait(false);
                stage.Flush(flushToDisk: true);
            }
        }
        catch
        {
            TryDeleteFile(stagePath);
            throw;
        }

        string stagedFile = stagePath;
        try
        {
            return await WithLockAsync(async () =>
            {
                var current = await LoadEntriesInternalAsync(cancellationToken).ConfigureAwait(false);
                string fileName = BuildFileName(kind, digest);
                string blobPath = Path.Combine(RootDirectory, fileName);
                if (File.Exists(blobPath))
                {
                    string existingDigest = await HashLocalFileAsync(blobPath, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(existingDigest, digest, StringComparison.Ordinal))
                        throw new ProfileCatalogException($"本地内容寻址文件摘要损坏：{fileName}");
                    TryDeleteFile(stagedFile);
                }
                else
                {
                    File.Move(stagedFile, blobPath, overwrite: false);
                }

                var entry = new ProfileCatalogEntry(
                    kind, name, digest, fileName, alias, uniqueCameraModel, cameraProfileDigest, renderDataFingerprint);
                var merged = new List<ProfileCatalogEntry>(current);
                int existingIndex = merged.FindIndex(e => e.Kind == kind && e.Digest == digest);
                bool added;
                if (existingIndex >= 0)
                {
                    merged[existingIndex] = entry;
                    added = false;
                }
                else
                {
                    merged.Add(entry);
                    added = true;
                }

                merged.Sort(CompareEntries);
                await SaveIndexInternalAsync(merged, cancellationToken).ConfigureAwait(false);
                return new ProfileCatalogImportResult(entry, added);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteFile(stagedFile);
            throw;
        }
    }

    internal Task WithLockAsync(Func<Task> action, CancellationToken cancellationToken)
        => WithLockAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, cancellationToken);

    internal Task<T> WithLockAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
        => ProfileCatalogLockTable.RunExclusiveAsync(RootDirectory, action, cancellationToken);

    internal async Task<List<ProfileCatalogEntry>> LoadEntriesInternalAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(IndexPath)) return new List<ProfileCatalogEntry>();
        byte[] bytes = await ReadSharedBytesAsync(IndexPath, cancellationToken).ConfigureAwait(false);
        return ParseIndexBytes(bytes);
    }

    internal async Task SaveIndexInternalAsync(
        IReadOnlyList<ProfileCatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(RootDirectory);
        var dto = new ProfileCatalogIndexDto
        {
            SchemaVersion = SchemaVersion,
            Entries = entries.Select(ToDto).ToList(),
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(dto, ProfileCatalogJsonContext.Default.ProfileCatalogIndexDto);
        string tempPath = Path.Combine(RootDirectory, $".{IndexFileName}.{Guid.NewGuid():N}.tmp");
        bool committed = false;
        try
        {
            await using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 65536,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            }))
            {
                await stream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, IndexPath, overwrite: true);
            committed = true;

            byte[] readBack = await ReadSharedBytesAsync(IndexPath, CancellationToken.None).ConfigureAwait(false);
            if (!readBack.AsSpan().SequenceEqual(bytes))
                throw new ProfileCatalogIndexException("Profile 目录索引写后回读字节不一致");
            var verified = ParseIndexBytes(readBack);
            if (!verified.SequenceEqual(entries))
                throw new ProfileCatalogIndexException("Profile 目录索引写后回读条目不一致");
        }
        catch (Exception exception) when (committed && exception is not ProfileCatalogIndexException and not OperationCanceledException)
        {
            throw new ProfileCatalogIndexException("Profile 目录索引写后回读失败", exception);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    internal static List<ProfileCatalogEntry> ParseIndexBytes(byte[] bytes)
    {
        ProfileCatalogIndexDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, ProfileCatalogJsonContext.Default.ProfileCatalogIndexDto);
        }
        catch (JsonException exception)
        {
            throw new ProfileCatalogIndexException("Profile 目录索引不是有效 JSON", exception);
        }

        if (dto is null || dto.SchemaVersion != SchemaVersion)
            throw new ProfileCatalogIndexException($"Profile 目录索引 schemaVersion 不受支持：{dto?.SchemaVersion}");
        if (dto.Entries is null)
            throw new ProfileCatalogIndexException("Profile 目录索引缺少 entries");

        var result = new List<ProfileCatalogEntry>(dto.Entries.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in dto.Entries)
        {
            if (item is null || !TryParseKind(item.Kind, out var kind))
                throw new ProfileCatalogIndexException("Profile 目录索引包含非法 kind");
            string expectedFileName = BuildFileName(kind, item.Digest ?? string.Empty);
            if (!LcpProfileDigest.IsValidDigest(item.Digest)
                || !string.Equals(item.FileName, expectedFileName, StringComparison.Ordinal)
                || !IsPureFileName(item.FileName)
                || !IsPureFileName(item.Alias)
                || item.Name is null
                || !HasValidSemanticFingerprints(kind, item.CameraProfileDigest, item.RenderDataFingerprint))
            {
                throw new ProfileCatalogIndexException($"Profile 目录索引条目字段非法：{item.FileName}");
            }

            string key = ((int)kind).ToString() + ":" + item.Digest;
            if (!seenKeys.Add(key))
                throw new ProfileCatalogIndexException($"Profile 目录索引包含重复内容条目：{item.FileName}");

            result.Add(new ProfileCatalogEntry(
                kind, item.Name, item.Digest!, item.FileName!, item.Alias!, item.UniqueCameraModel,
                item.CameraProfileDigest, item.RenderDataFingerprint));
        }

        return result;
    }

    internal static bool HasValidSemanticFingerprints(RawProfileKind kind, string? cameraDigest, string? renderDigest)
        => kind == RawProfileKind.Dcp
            ? LcpProfileDigest.IsValidDigest(cameraDigest) && LcpProfileDigest.IsValidDigest(renderDigest)
            : cameraDigest is null && renderDigest is null;

    internal static bool TryResolveDcpSemanticDigests(
        DcpProfileFingerprint fingerprint,
        out string cameraDigest,
        out string renderDigest)
        => LcpProfileDigest.TryCanonicalizeMd5(fingerprint.Full, out cameraDigest)
            & LcpProfileDigest.TryCanonicalizeMd5(fingerprint.Render, out renderDigest);

    internal static string ResolveEntryName(RawProfileKind kind, string? fingerprintName, string alias)
        => kind == RawProfileKind.Lcp
            ? Path.GetFileNameWithoutExtension(alias)
            : string.IsNullOrWhiteSpace(fingerprintName) ? Path.GetFileNameWithoutExtension(alias) : fingerprintName;

    internal static bool IsPureFileName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name is "." or "..") return false;
        if (name.IndexOfAny(['/', '\\', ':']) >= 0) return false;
        if (name.EndsWith('.') || name.EndsWith(' ')) return false;
        if (Path.IsPathRooted(name) || !string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal))
            return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        foreach (char c in name)
        {
            if (char.IsControl(c)) return false;
        }

        return true;
    }

    internal static string KindToWire(RawProfileKind kind) => kind switch
    {
        RawProfileKind.Dcp => "dcp",
        RawProfileKind.Lcp => "lcp",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    internal static bool TryParseKind(string? text, out RawProfileKind kind)
    {
        switch (text)
        {
            case "dcp":
                kind = RawProfileKind.Dcp;
                return true;
            case "lcp":
                kind = RawProfileKind.Lcp;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    internal static string BuildFileName(RawProfileKind kind, string digest)
        => $"{digest}.{KindToWire(kind)}";

    internal static int CompareEntries(ProfileCatalogEntry a, ProfileCatalogEntry b)
    {
        int kindOrder = a.Kind.CompareTo(b.Kind);
        return kindOrder != 0 ? kindOrder : string.CompareOrdinal(a.Digest, b.Digest);
    }

    internal static async Task<byte[]> ReadLocalBytesLimitedAsync(
        string path,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 65536,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        return await LcpProfileDigest.ReadAllBytesAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> HashLocalFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 65536,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        return await LcpProfileDigest.ComputeStreamAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    internal static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static async Task<byte[]> ReadSharedBytesAsync(string path, CancellationToken cancellationToken)
        => await ReadLocalBytesLimitedAsync(path, long.MaxValue, cancellationToken).ConfigureAwait(false);

    private static ProfileCatalogEntryDto ToDto(ProfileCatalogEntry entry) => new()
    {
        Kind = KindToWire(entry.Kind),
        Name = entry.Name,
        Digest = entry.Digest,
        FileName = entry.FileName,
        Alias = entry.Alias,
        UniqueCameraModel = entry.UniqueCameraModel,
        CameraProfileDigest = entry.CameraProfileDigest,
        RenderDataFingerprint = entry.RenderDataFingerprint,
    };

    private static RawProfileKind ResolveKindFromExtension(string fileName)
    {
        string extension = Path.GetExtension(fileName);
        if (string.Equals(extension, ".dcp", StringComparison.OrdinalIgnoreCase)) return RawProfileKind.Dcp;
        if (string.Equals(extension, ".lcp", StringComparison.OrdinalIgnoreCase)) return RawProfileKind.Lcp;
        throw new ProfileCatalogException($"不支持的 Profile 扩展名：{extension}");
    }

    private static class ProfileCatalogLockTable
    {
        private static readonly object TableGate = new();
        private static readonly Dictionary<string, Entry> LocksByRoot = new(StringComparer.Ordinal);

        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new(1, 1);
            public int RefCount;
        }

        public static async Task<T> RunExclusiveAsync<T>(
            string rootDirectory,
            Func<Task<T>> action,
            CancellationToken cancellationToken)
        {
            string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
            Entry entry;
            lock (TableGate)
            {
                if (!LocksByRoot.TryGetValue(key, out entry!))
                {
                    entry = new Entry();
                    LocksByRoot[key] = entry;
                }

                entry.RefCount++;
            }

            bool acquired = false;
            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
                return await action().ConfigureAwait(false);
            }
            finally
            {
                if (acquired) entry.Semaphore.Release();
                lock (TableGate)
                {
                    entry.RefCount--;
                    if (entry.RefCount == 0) LocksByRoot.Remove(key);
                }
            }
        }
    }
}
