using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Exif;

public sealed record XmpDevelopSidecarWriteResult(
    bool Created,
    IFileRef Sidecar,
    byte[] Packet,
    XmpRatingSnapshot Rating,
    StorageRevision? Revision);

/// <summary>
/// 本地专有 RAW 的 <c>&lt;stem&gt;.xmp</c> 调色事务写器（EXIF-06 / SCOPE-07）。
/// 与评分原位写共用 <see cref="StorageWriteLock"/> 物理锁，预检、提交、新句柄回读与补偿全部在锁内完成；
/// 进入物理写段后使用 <see cref="DiskWriteTracker"/> 与 <see cref="CancellationToken.None"/> 完成不可取消区间。
/// 新建同时锁定 RAW 与预期 sidecar 的物理 StorageId 并在锁内播种当前内嵌 Rating；只写 sidecar，绝不修改原始 RAW 字节。
/// </summary>
public sealed class XmpDevelopSidecarWriter
{
    private const int MaxPacketBytes = 64 << 20;

    // 与 Core RAW 集合（RawLoader.IsRawFile / 设置页 RAW 组）一致并排除 DNG：仅专有 RAW 进入 sidecar 写路径。
    private static readonly HashSet<string> ProprietaryRawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".arw", ".cr2", ".cr3", ".nef", ".raf", ".orf", ".rw2", ".srw",
    };

    public async Task<XmpDevelopSidecarWriteResult> UpdateAsync(
        IFileRef sidecar,
        IReadOnlyList<XmpDevelopScalarEdit> edits,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        ArgumentNullException.ThrowIfNull(edits);

        EnsureLocalFile(sidecar);
        if (!sidecar.Name.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(sidecar.Name)) ||
            !string.Equals(Path.GetFileName(sidecar.Name), sidecar.Name, StringComparison.Ordinal))
        {
            throw new StorageException(StorageError.InvalidName, $"{sidecar.Name} 不是有效的 .xmp sidecar 文件名");
        }
        if (sidecar.Capabilities.AtomicReplace != StorageCapability.Supported)
            throw StorageException.Unsupported("原子替换调色 sidecar");

        using var transactionLock = await StorageWriteLock
            .AcquireAsync(new[] { sidecar.StorageId }, cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var initialProperties = await ReadExistingPropertiesAsync(sidecar, cancellationToken).ConfigureAwait(false);
        var initialRevision = RequireRevision(initialProperties, sidecar.Name);
        byte[] originalBytes = await ReadFullPacketAsync(sidecar, cancellationToken).ConfigureAwait(false);

        var prepared = XmpDevelopEditor.ApplyEdits(originalBytes, edits);
        if (!prepared.Succeeded || prepared.Packet == null)
        {
            throw new StorageException(
                StorageError.Unsupported,
                prepared.Error ?? "调色 XMP 预检失败");
        }

        byte[] candidateBytes = prepared.Packet;
        cancellationToken.ThrowIfCancellationRequested();

        using (DiskWriteTracker.Begin())
        {
            bool writeAttempted = false;
            try
            {
                await AssertUnchangedAsync(sidecar, initialRevision, originalBytes, CancellationToken.None)
                    .ConfigureAwait(false);

                writeAttempted = true;
                await sidecar.AtomicWriteAsync(
                        async (stream, token) => await stream.WriteAsync(candidateBytes, token).ConfigureAwait(false),
                        initialRevision,
                        CancellationToken.None)
                    .ConfigureAwait(false);

                // 每次经 OpenMetadataReadAsync 新开文件句柄回读当前路径，不复用旧流或属性快照。
                var freshSidecar = sidecar;
                byte[] readBack = await ReadFullPacketAsync(freshSidecar, CancellationToken.None).ConfigureAwait(false);
                var afterProperties = await freshSidecar.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);

                if (!readBack.AsSpan().SequenceEqual(candidateBytes))
                {
                    throw new StorageException(StorageError.IoError, $"{sidecar.Name} 写后回读字节与本次写出不一致");
                }

                var verified = XmpDevelopEditor.VerifyEditedPacket(originalBytes, readBack, edits);
                if (!verified.Succeeded)
                {
                    throw new StorageException(
                        StorageError.IoError,
                        $"{sidecar.Name} 写后语义自检失败：{verified.Error}");
                }

                return new XmpDevelopSidecarWriteResult(
                    false,
                    freshSidecar,
                    readBack,
                    XmpDevelopEditor.ReadSidecarRating(readBack),
                    afterProperties.Revision);
            }
            catch (Exception exception) when (writeAttempted && exception is not OperationCanceledException)
            {
                var compensation = await TryRestoreOriginalAsync(sidecar, candidateBytes, originalBytes)
                    .ConfigureAwait(false);
                if (!compensation.Restored)
                {
                    throw new StorageException(
                        compensation.ChangedExternally ? StorageError.ChangedExternally : StorageError.IoError,
                        compensation.ChangedExternally
                            ? $"{sidecar.Name} 写后校验失败且磁盘已被外部修改，已保留外部真值未覆盖恢复"
                            : $"{sidecar.Name} 写后校验失败且恢复原内容未成功：{exception.Message}",
                        exception);
                }

                throw exception is StorageException storageFailure
                    ? new StorageException(storageFailure.Error, $"{sidecar.Name} 提交或写后校验未完成，磁盘保持或已恢复原内容：{exception.Message}", exception)
                    : new StorageException(StorageError.IoError, $"{sidecar.Name} 提交或写后校验未完成，磁盘保持或已恢复原内容：{exception.Message}", exception);
            }
            catch (Exception exception) when (exception is not StorageException and not OperationCanceledException)
            {
                throw StorageException.From(exception, $"写入 {sidecar.Name}");
            }
        }
    }

    public async Task<XmpDevelopSidecarWriteResult> CreateAsync(
        IFileRef rawFile,
        XmpDevelopBaseline baseline,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawFile);
        ArgumentNullException.ThrowIfNull(baseline);

        if (string.IsNullOrEmpty(rawFile.TryGetLocalPath()))
            throw StorageException.Unsupported("非本地 RAW 的调色 sidecar 新建");
        string rawExtension = Path.GetExtension(rawFile.Name);
        if (!ProprietaryRawExtensions.Contains(rawExtension))
        {
            throw new StorageException(
                StorageError.Unsupported,
                $"{rawFile.Name} 不是受支持的专有 RAW 扩展名（DNG/JPEG 等不进入该路径）");
        }

        var parent = await rawFile.GetParentAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new StorageException(StorageError.Unsupported, "RAW 所在目录不可用");
        if (string.IsNullOrEmpty(parent.TryGetLocalPath()))
            throw StorageException.Unsupported("非本地目录的调色 sidecar 新建");
        if (parent.Capabilities.CreateChild != StorageCapability.Supported)
            throw StorageException.Unsupported("目录新建调色 sidecar");

        string sidecarName = XmpRatingReader.SidecarName(rawFile.Name);
        var expectedSidecarId = StorageWriteLock.GetChildStorageId(parent, sidecarName);
        using var transactionLock = await StorageWriteLock
            .AcquireAsync(new[] { rawFile.StorageId, expectedSidecarId }, cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        int? seedRating;
        try
        {
            var embedded = await XmpRatingReader.ReadAsync(rawFile, cancellationToken).ConfigureAwait(false);
            seedRating = embedded.ValueOrNull;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw exception is StorageException storageFailure
                ? storageFailure
                : StorageException.From(exception, $"读取 {rawFile.Name} 内嵌星级");
        }

        byte[] candidateBytes;
        try
        {
            candidateBytes = XmpDevelopBaselineBuilder.BuildPacket(rawFile.Name, seedRating, baseline);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            throw new StorageException(StorageError.Unsupported, $"调色基线构建失败：{exception.Message}", exception);
        }

        var existing = await parent.FindFileAsync(sidecarName, cancellationToken).ConfigureAwait(false);
        if (existing != null)
            throw StorageException.ChangedExternally(sidecarName);

        cancellationToken.ThrowIfCancellationRequested();

        using (DiskWriteTracker.Begin())
        {
            IFileRef createdRef;
            try
            {
                createdRef = await parent.CreateFileWithContentAsync(
                        sidecarName,
                        async (stream, token) => await stream.WriteAsync(candidateBytes, token).ConfigureAwait(false),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not StorageException and not OperationCanceledException)
            {
                throw StorageException.From(exception, $"新建 {sidecarName}");
            }

            try
            {
                var freshSidecar = await parent.FindFileAsync(sidecarName, CancellationToken.None).ConfigureAwait(false)
                    ?? createdRef;
                byte[] readBack = await ReadFullPacketAsync(freshSidecar, CancellationToken.None).ConfigureAwait(false);
                var afterProperties = await freshSidecar.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);

                if (!readBack.AsSpan().SequenceEqual(candidateBytes))
                {
                    throw new StorageException(StorageError.IoError, $"{sidecarName} 新建后回读字节与本次写出不一致");
                }

                var verified = XmpDevelopBaselineBuilder.VerifyPacket(readBack, rawFile.Name, seedRating, baseline);
                if (!verified.Succeeded)
                {
                    throw new StorageException(
                        StorageError.IoError,
                        $"{sidecarName} 新建后语义自检失败：{verified.Error}");
                }

                return new XmpDevelopSidecarWriteResult(
                    true,
                    freshSidecar,
                    readBack,
                    XmpDevelopEditor.ReadSidecarRating(readBack),
                    afterProperties.Revision);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                bool cleaned = await TryDeleteOwnCreatedAsync(parent, sidecarName, candidateBytes).ConfigureAwait(false);
                if (!cleaned)
                {
                    throw new StorageException(
                        StorageError.IoError,
                        $"{sidecarName} 新建后校验失败且未能确认清理本次新建文件：{exception.Message}",
                        exception);
                }

                throw exception is StorageException storage
                    ? new StorageException(storage.Error, $"{sidecarName} 新建后校验失败，已清理本次新建文件：{exception.Message}", exception)
                    : new StorageException(StorageError.IoError, $"{sidecarName} 新建后校验失败，已清理本次新建文件：{exception.Message}", exception);
            }
        }
    }

    private static void EnsureLocalFile(IFileRef file)
    {
        if (string.IsNullOrEmpty(file.TryGetLocalPath()))
            throw StorageException.Unsupported("非本地 sidecar 的调色写入");
    }

    private static async Task<StorageItemBasicProperties> ReadExistingPropertiesAsync(
        IFileRef file,
        CancellationToken cancellationToken)
    {
        var properties = await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, $"{file.Name} 不存在");
        if (properties.Size is 0)
            throw new StorageException(StorageError.Unsupported, $"{file.Name} 为空文件，不是有效 XMP sidecar");
        if (properties.Size > MaxPacketBytes)
            throw new StorageException(StorageError.Unsupported, $"{file.Name} 超过 {MaxPacketBytes / (1024 * 1024)}MB 上限");
        return properties;
    }

    private static StorageRevision RequireRevision(StorageItemBasicProperties properties, string name) =>
        properties.Revision ?? throw new StorageException(StorageError.Unsupported, $"{name} 不支持修订号复核");

    private static async Task<byte[]> ReadFullPacketAsync(IFileRef file, CancellationToken cancellationToken)
    {
        var properties = await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists || properties.Size is not { } size || size == 0)
            throw new StorageException(StorageError.ObjectGone, $"{file.Name} 不存在或为空");
        if (size > MaxPacketBytes)
            throw new StorageException(StorageError.Unsupported, $"{file.Name} 超过 {MaxPacketBytes / (1024 * 1024)}MB 上限");

        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream((int)Math.Min(size, (ulong)MaxPacketBytes));
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var data = buffer.ToArray();
        if (data.Length == 0 || data.Length > MaxPacketBytes)
            throw new StorageException(StorageError.IoError, $"{file.Name} 读取长度无效");
        return data;
    }

    private static async Task AssertUnchangedAsync(
        IFileRef file,
        StorageRevision expectedRevision,
        byte[] expectedBytes,
        CancellationToken cancellationToken)
    {
        var current = await file.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Exists || current.Revision is not { } currentRevision ||
            !expectedRevision.Matches(currentRevision, file.Profile.RevisionTimeTolerance))
        {
            throw StorageException.ChangedExternally(file.Name);
        }

        var currentBytes = await ReadFullPacketAsync(file, cancellationToken).ConfigureAwait(false);
        if (!currentBytes.AsSpan().SequenceEqual(expectedBytes))
            throw StorageException.ChangedExternally(file.Name);
    }

    private static async Task<(bool Restored, bool ChangedExternally)> TryRestoreOriginalAsync(
        IFileRef sidecar,
        byte[] writtenBytes,
        byte[] originalBytes)
    {
        try
        {
            if (writtenBytes.AsSpan().SequenceEqual(originalBytes)) return (true, false);
            var currentProps = await sidecar.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
            var currentBytes = await ReadFullPacketAsync(sidecar, CancellationToken.None).ConfigureAwait(false);
            if (currentBytes.AsSpan().SequenceEqual(originalBytes)) return (true, false);
            if (!currentBytes.AsSpan().SequenceEqual(writtenBytes))
                return (false, true);

            await sidecar.AtomicWriteAsync(
                    async (stream, token) => await stream.WriteAsync(originalBytes, token).ConfigureAwait(false),
                    currentProps.Revision,
                    CancellationToken.None)
                .ConfigureAwait(false);

            var restoredBytes = await ReadFullPacketAsync(sidecar, CancellationToken.None).ConfigureAwait(false);
            return (restoredBytes.AsSpan().SequenceEqual(originalBytes), false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, false);
        }
    }

    private static async Task<bool> TryDeleteOwnCreatedAsync(
        IFolderRef folder,
        string sidecarName,
        byte[] writtenBytes)
    {
        try
        {
            var current = await folder.FindFileAsync(sidecarName, CancellationToken.None).ConfigureAwait(false);
            if (current == null) return true;
            var currentBytes = await ReadFullPacketAsync(current, CancellationToken.None).ConfigureAwait(false);
            if (!currentBytes.AsSpan().SequenceEqual(writtenBytes)) return false;
            await current.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            return await folder.FindFileAsync(sidecarName, CancellationToken.None).ConfigureAwait(false) == null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }
}
