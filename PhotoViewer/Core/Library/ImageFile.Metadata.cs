using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using ReactiveUI;

namespace PhotoViewer.Core.Library;

public partial class ImageFile
{
    private ExifData? _exifData;
    private Task<ExifData?>? _exifLoadTask;
    private readonly object _exifLoadLock = new();
    private bool _isExifLoading;
    private bool _isExifLoaded;

    private long _captureDateBinary;

    /// <summary>
    /// 元数据世代：刷新开始、外部评分写入与清除 EXIF 时递增。
    /// 在途读取开始时记下世代，回写前校验；不一致说明结果已被更新的一次刷新/写入取代，整批丢弃。
    /// </summary>
    private int _metadataVersion;

    /// <summary>在途元数据读取数（EXIF 首读 + 显式刷新），用于正确收起 <see cref="IsExifLoading"/>。</summary>
    private int _activeMetadataReads;

    internal async Task LoadCaptureDateAsync(CancellationToken cancellationToken)
    {
        if (IsExifLoaded || Volatile.Read(ref _captureDateBinary) != 0) return;
        int version = Volatile.Read(ref _metadataVersion);
        var date = await ExifLoader.LoadCaptureDateAsync(File, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsCurrentMetadataVersion(version))
            Volatile.Write(ref _captureDateBinary, date?.ToBinary() ?? 0);
    }

    /// <summary>
    /// 刷新磁盘元数据：基本属性、完整 EXIF、内嵌评分与已存在的 sidecar。
    /// 不依赖 <see cref="LoadBasicPropertiesAsync"/> 的 <c>_basicPropsLoaded</c> 与 <see cref="IsExifLoaded"/> 旧缓存短路；
    /// 读取期间旧 EXIF 继续展示，新数据就绪后一次替换，不会因刷新瞬时变成 0 星。
    /// 结果回写前校验元数据世代：期间被更新的一次刷新或评分写入取代时整批丢弃。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次结果已应用时为 true；被更新数据取代时为 false（不是失败）。</returns>
    /// <exception cref="StorageException">文件已不存在或元数据读取失败；旧数据保持不变。</exception>
    public async Task<bool> RefreshMetadataAsync(CancellationToken cancellationToken = default)
    {
        var version = Interlocked.Increment(ref _metadataVersion);
        BeginMetadataRead();
        try
        {
            var index = RatingSidecarIndex;
            long indexVersion = index?.Version ?? 0;
            var (properties, exifData) = await Task.Run(async () =>
            {
                var basic = await File.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!basic.Exists)
                    throw new StorageException(StorageError.ObjectGone, $"{Name} 已不存在");
                var exif = await ExifLoader.LoadExifDataAsync(
                    File, index, throwOnStorageFailure: true, cancellationToken).ConfigureAwait(false);
                if (exif == null)
                {
                    var (embedded, sources) = await RatingSourceReader.ReadAsync(
                        File, sidecarIndex: index, throwOnStorageFailure: true, cancellationToken).ConfigureAwait(false);
                    exif = new ExifData
                    {
                        FilePath = File.StorageId.Value,
                        EmbeddedRating = embedded,
                        RatingState = embedded.State,
                        Rating = embedded.ValueOrNull,
                        RatingSources = sources.ToList(),
                    };
                }
                return (basic, exif);
            }, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            void Apply()
            {
                _modifiedDate = properties.DateModified;
                _fileSize = properties.Size;
                SetObservedContentRevision(properties.Revision);
                _basicPropsLoaded = true;
                this.RaisePropertyChanged(nameof(ModifiedDate));
                this.RaisePropertyChanged(nameof(FileSize));
                this.RaisePropertyChanged(nameof(PhotoDate));
                ExifData = exifData;
                IsExifLoaded = true;
            }

            var applied = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool stale = false;
                await UiDispatcher.InvokeAsync(() =>
                {
                    if (!IsCurrentMetadataVersion(version)) return;
                    if (index != null && index.Version != indexVersion)
                    {
                        stale = true;
                        return;
                    }

                    applied = true;
                    Apply();
                });

                if (!stale) return applied;

                // 读取完成到回写之间来源集合又变化：只更新评分来源，保留其它 EXIF 字段。
                await RefreshExifRatingSourcesAsync(exifData, index, throwOnStorageFailure: true, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                indexVersion = index!.Version;
            }

            // 多次连续变化：以最后一次重读的磁盘真值完成唯一一次剩余回写。
            await UiDispatcher.InvokeAsync(() =>
            {
                if (!IsCurrentMetadataVersion(version)) return;
                applied = true;
                Apply();
            });
            return applied;
        }
        finally
        {
            EndMetadataRead();
        }
    }

    /// <summary>记录一次元数据读取在途；多个读取重叠时最后结束的负责收起加载态。</summary>
    private void BeginMetadataRead()
    {
        Interlocked.Increment(ref _activeMetadataReads);
        IsExifLoading = true;
    }

    private void EndMetadataRead()
    {
        if (Interlocked.Decrement(ref _activeMetadataReads) <= 0) IsExifLoading = false;
    }

    private bool IsCurrentMetadataVersion(int version) => Volatile.Read(ref _metadataVersion) == version;

    /// <summary>
    /// 异步加载 EXIF 数据。并发调用共享同一个加载 Task,避免后到的调用方拿到半成品的 null。
    /// </summary>
    public Task<ExifData?> LoadExifDataAsync()
    {
        if (IsExifLoaded || FolderAccessToken.IsCancellationRequested) return Task.FromResult(ExifData);

        lock (_exifLoadLock)
        {
            if (IsExifLoaded) return Task.FromResult(ExifData);
            if (_exifLoadTask != null) return _exifLoadTask;
            _exifLoadTask = LoadExifDataCoreAsync();
            return _exifLoadTask;
        }
    }

    private async Task<ExifData?> LoadExifDataCoreAsync()
    {
        var token = FolderAccessToken;
        var version = Volatile.Read(ref _metadataVersion);
        BeginMetadataRead();
        try
        {
            var index = RatingSidecarIndex;
            long indexVersion = index?.Version ?? 0;

            // 在后台线程中读取EXIF数据
            var exifData = await Task.Run(async () =>
            {
                try
                {
                    return await ExifLoader.LoadExifDataAsync(File, index,
                        throwOnStorageFailure: token.CanBeCanceled, token);
                }
                catch (Exception ex)
                {
                    Log.LogWarning(ex, "Failed to read EXIF data ({Name})", Name);
                    return null;
                }
            });

            bool applied = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // 读取期间来源集合变化：保留其它元数据，只按磁盘真值更新评分来源。
                if (exifData != null && index != null && index.Version != indexVersion)
                {
                    await RefreshExifRatingSourcesAsync(exifData, index, token.CanBeCanceled, token)
                        .ConfigureAwait(false);
                    indexVersion = index.Version;
                }

                bool stale = false;
                await UiDispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !IsCurrentMetadataVersion(version)) return;
                    if (exifData != null && index != null && index.Version != indexVersion)
                    {
                        stale = true;
                        return;
                    }

                    if (exifData != null) ExifData = exifData;
                    IsExifLoaded = true;
                    applied = true;
                });

                if (!stale) break;
            }

            if (!applied && !token.IsCancellationRequested && IsCurrentMetadataVersion(version))
            {
                if (exifData != null && index != null)
                {
                    await RefreshExifRatingSourcesAsync(exifData, index, token.CanBeCanceled, token)
                        .ConfigureAwait(false);
                }

                await UiDispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !IsCurrentMetadataVersion(version)) return;
                    if (exifData != null) ExifData = exifData;
                    IsExifLoaded = true;
                });
            }

            return IsCurrentMetadataVersion(version) ? ExifData : null;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load EXIF data ({Name})", Name);
            return null;
        }
        finally
        {
            EndMetadataRead();
            lock (_exifLoadLock)
            {
                _exifLoadTask = null;
            }
        }
    }

    /// <summary>
    /// 列表后台首读：基本属性、拍摄时间与全部评分来源。一次打开即同时取得排序键与星级；
    /// 命中会话缓存时不再开流，未命中才在后台读取并回填缓存。
    /// </summary>
    /// <param name="cancellationToken">取消令牌：后发打开取代本次读取时停止并丢弃结果。</param>
    /// <param name="sidecarIndex">文件夹枚举得到的 sidecar 索引；为空时回退到对象上的索引或逐文件查找。</param>
    /// <param name="cache">会话级跨目录元数据缓存；为 null 时总是读盘。</param>
    internal async Task LoadSortAndRatingAsync(
        CancellationToken cancellationToken,
        RatingSidecarIndex? sidecarIndex,
        SessionMetadataCache? cache)
    {
        await LoadBasicPropertiesAsync(cancellationToken, allowEnumeratedSnapshot: true).ConfigureAwait(false);

        var index = sidecarIndex ?? RatingSidecarIndex;
        long indexVersion = index?.Version ?? 0;
        var version = Volatile.Read(ref _metadataVersion);

        // 完整 EXIF 已加载或正在加载时，评分与拍摄时间由那条流水线负责；正在加载则等它落地，
        // 以便本次批处理完成后能统一重排/重算计数，并且不重复开流。
        if (IsExifLoaded && ExifData != null)
        {
            await CacheLoadedExifSummaryAsync(index, cache, version, cancellationToken, waitForPending: false)
                .ConfigureAwait(false);
            return;
        }
        if (IsExifLoading)
        {
            await CacheLoadedExifSummaryAsync(index, cache, version, cancellationToken, waitForPending: true)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            if (cache != null && index != null &&
                FileSize is { } size && ModifiedDate is { } modified)
            {
                var cached = await cache.TryGetAsync(File, size, modified, index, cancellationToken)
                    .ConfigureAwait(false);
                if (cached is { } cachedSummary && index.Version == indexVersion)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentMetadataVersion(version)) return;
                    ApplySummary(cachedSummary);
                    return;
                }

                // 缓存查找期间索引变化：本次改为重新读盘，并从当前版本起算。
                if (index.Version != indexVersion) indexVersion = index.Version;
            }

            // sidecar 身份在读取前捕获：读取期间若被改写，旧大小/修改时间会让下一次复核自然失效。
            var sidecar = cache != null && index != null
                ? await CaptureSidecarAsync(index, cancellationToken).ConfigureAwait(false)
                : null;

            var summary = await ExifLoader.LoadSortAndRatingAsync(
                File,
                index,
                throwOnStorageFailure: FolderAccessToken.CanBeCanceled,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // 读取期间 sidecar 索引变化：有界重试并按磁盘真值更新来源；连续变化时兜底逐文件读取。
            // 过期摘要一律不写回会话缓存。
            bool sourcesStale = index != null && index.Version != indexVersion;
            if (sourcesStale)
            {
                var (embedded, sources, readVersion) = await ReadRatingSourcesWithIndexGuardAsync(
                    index, FolderAccessToken.CanBeCanceled, cancellationToken).ConfigureAwait(false);
                summary = summary with { Embedded = embedded, Sources = sources };
                indexVersion = readVersion;
                cancellationToken.ThrowIfCancellationRequested();
            }

            // 读取返回后、写回前索引再次推进：重读最新磁盘真值；连续变化时放弃旧快照。
            for (int attempt = 0; index != null && index.Version != indexVersion && attempt < 2; attempt++)
            {
                var (embedded, sources, readVersion) = await ReadRatingSourcesWithIndexGuardAsync(
                    index, FolderAccessToken.CanBeCanceled, cancellationToken).ConfigureAwait(false);
                summary = summary with { Embedded = embedded, Sources = sources };
                indexVersion = readVersion;
                sourcesStale = true;
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!IsRatingSnapshotCurrent(index, indexVersion)) return;

            if (!IsCurrentMetadataVersion(version)) return;

            ApplySummary(summary);

            if (!sourcesStale && cache != null && index != null &&
                FileSize is { } currentSize && ModifiedDate is { } currentModified)
            {
                // Store 前重新捕获 sidecar 并复核版本：读取期间新建/改写/删除来源时放弃缓存，
                // 避免把旧来源与新 sidecar revision 配对。
                var confirmedSidecar = await CaptureSidecarAsync(index, cancellationToken).ConfigureAwait(false);
                if (index.Version == indexVersion && confirmedSidecar == sidecar &&
                    (index.Find(Name) == null || confirmedSidecar != null))
                {
                    cache.Store(File, currentSize, currentModified, summary, confirmedSidecar);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to load sort/rating metadata ({Name})", Name);
        }
    }

    /// <summary>
    /// 完整 EXIF 正在加载时等待其落地，并用已加载的摘要回填会话缓存（不再重复开流）。
    /// 只有完整 EXIF 成功加载且数据仍属于当前世代时才写入。
    /// </summary>
    private async Task CacheLoadedExifSummaryAsync(
        RatingSidecarIndex? index,
        SessionMetadataCache? cache,
        int version,
        CancellationToken cancellationToken,
        bool waitForPending)
    {
        // 索引版本在等待/读取前捕获；等待完整 EXIF 落地期间来源集合可能被新建 sidecar 改写。
        long indexVersion = index?.Version ?? 0;
        if (waitForPending)
        {
            Task<ExifData?>? pending;
            lock (_exifLoadLock) pending = _exifLoadTask;
            if (pending != null)
            {
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 完整 EXIF 读取失败：本文件保留既有状态，缓存也不写入不完整摘要。
                }
            }
        }

        if (cache == null || index == null || !IsExifLoaded || ExifData is not { } exif || Identity is null ||
            FileSize is not { } size || ModifiedDate is not { } modified ||
            !IsCurrentMetadataVersion(version))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var embedded = exif.EmbeddedRating ?? XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
        IReadOnlyList<RatingSourceState> sources = exif.RatingSources.Count > 0
            ? exif.RatingSources
            : [new RatingSourceState(XmpRatingSource.Embedded, File, embedded)];

        if (index.Version != indexVersion)
        {
            // 等待期间来源集合已变化：有界重试并按磁盘真值更新来源，旧来源集合不落地。
            var reread = await ReadRatingSourcesWithIndexGuardAsync(
                index, FolderAccessToken.CanBeCanceled, cancellationToken).ConfigureAwait(false);
            embedded = reread.Embedded;
            sources = reread.Sources;
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentMetadataVersion(version)) return;
            indexVersion = reread.IndexVersion;
        }

        var sidecar = await CaptureSidecarAsync(index, cancellationToken).ConfigureAwait(false);
        // CaptureSidecar 之后再次核对：期间第二次变化则放弃本次缓存写入。
        if (index.Version != indexVersion) return;
        if (index.Find(Name) != null && sidecar == null) return;

        cache.Store(
            File,
            size,
            modified,
            new PhotoSummaryMetadata(exif.DateTimeOriginal, embedded, sources, Identity),
            sidecar);
    }

    /// <summary>读取前捕获 sidecar 的大小与修改时间；不可得时返回 null（该结果不写缓存）。</summary>
    private async Task<CachedSidecar?> CaptureSidecarAsync(
        RatingSidecarIndex index,
        CancellationToken cancellationToken)
    {
        var sidecar = index.Find(Name);
        if (sidecar == null) return null;
        try
        {
            var properties = await sidecar.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            if (!properties.Exists) return null;
            return properties.Size is { } size
                ? new CachedSidecar(sidecar.StorageId, size, properties.DateModified)
                : null;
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

    /// <summary>
    /// 强制重新加载 EXIF 数据
    /// </summary>
    public async Task ForceReloadExifDataAsync() => await RefreshMetadataAsync();

    /// <summary>
    /// 清除 EXIF 数据；推进元数据世代，在途读取完成后不再写回。
    /// </summary>
    public void ClearExifData()
    {
        Interlocked.Increment(ref _metadataVersion);
        ExifData = null;
        IsExifLoaded = false;
        IsExifLoading = false;
        lock (_exifLoadLock)
        {
            _exifLoadTask = null;
        }
    }

    /// <summary>
    /// 文件夹枚举得到的 sidecar 索引；由上层目录加载会话设置。
    /// 为 null 时读取才回退到逐文件查找同名 sidecar。
    /// </summary>
    public RatingSidecarIndex? RatingSidecarIndex { get; set; }
}
