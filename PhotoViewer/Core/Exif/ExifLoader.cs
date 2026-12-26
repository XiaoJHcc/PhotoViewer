using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage;
using MetadataExtractor.Formats.Exif.Makernotes;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.FileType;
using MetadataExtractor.Formats.Xmp;
using MetadataExtractor;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 列表后台一次读取的排序与评分摘要：拍摄时间与全部评分来源来自同一次文件读取，
/// 避免属性流水线与星级流水线各自开流造成两次解析和显示竞态。
/// </summary>
public readonly record struct PhotoSummaryMetadata(
    DateTime? CaptureDate,
    XmpRatingSnapshot Embedded,
    IReadOnlyList<RatingSourceState> Sources,
    PhotoIdentityProbe? Identity = null);

/// <summary>
/// 单次头部读取得到的拍摄墙钟、身份探针与内嵌评分。
/// 墙钟只来自 EXIF DateTimeOriginal 或枚举阶段的协议时间，缺失时为 null，
/// 不以文件修改时间顶替。
/// </summary>
public readonly record struct PhotoIdentityProbeResult(
    DateTime? CaptureWallTime,
    PhotoIdentityProbe Identity,
    XmpRatingSnapshot Embedded);

/// <summary>
/// EXIF 数据加载编排器：读取 MetadataExtractor 目录并拼装 <see cref="ExifData"/>。
/// 具体子任务委派给同目录下的 <see cref="ExifMetadataGrouper"/> 与 <see cref="SonyMakernoteParser"/>。
/// </summary>
public static class ExifLoader
{
    private static readonly ILogger Log = AppLog.For(typeof(ExifLoader));

    /// <summary>EXIF SubSecTimeOriginal (tag 37521)。</summary>
    private const int TagSubSecTimeOriginal = 37521;

    /// <summary>
    /// 异步加载文件的完整 EXIF 数据（仅解析元数据，不解码像素）。
    /// </summary>
    /// <param name="file">要读取的文件。</param>
    /// <param name="sidecarIndex">
    /// 文件夹枚举得到的 sidecar 索引；传入后不再为每个文件单独查找目录（SAF 上代价很高）。
    /// 为 null 时才按文件名查找同名 sidecar。
    /// </param>
    public static Task<ExifData?> LoadExifDataAsync(
        IFileRef file,
        RatingSidecarIndex? sidecarIndex = null)
        => LoadExifDataAsync(file, sidecarIndex, throwOnStorageFailure: false, CancellationToken.None);

    internal static async Task<ExifData?> LoadExifDataAsync(
        IFileRef file,
        RatingSidecarIndex? sidecarIndex,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        var filePath = file.StorageId.Value;

        try
        {
            // 协议源等禁止全目录扫流的介质：命中枚举元数据就不再打开文件流，
            // 只用协议已确认的字段回答；不把缺失的标签补成看似完整的 EXIF。
            if (TryBuildPrefetchedSummary(file, out var metadata) is { } prefetched)
                return BuildPrefetchedExifData(filePath, metadata, prefetched);

            var exifData = new ExifData { FilePath = filePath };

            using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
            var directories = ImageMetadataReader.ReadMetadata(stream);

            // RAW 文件（如 Sony ARW）可能有多个 SubIFD，选择包含拍摄参数的那一个
            var exifSubIfd = FindShootingExifSubIfd(directories);
            var exifIfd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();

            if (exifSubIfd != null)
                PopulateFromExifSubIfd(exifSubIfd, exifData);

            if (exifIfd0 != null)
                PopulateFromIfd0(exifIfd0, exifData);

            var fileTypeDir = directories.OfType<FileTypeDirectory>().FirstOrDefault();
            if (fileTypeDir != null)
            {
                exifData.FileTypeName = fileTypeDir.GetDescription(FileTypeDirectory.TagDetectedFileTypeName);
                exifData.MimeType = fileTypeDir.GetDescription(FileTypeDirectory.TagDetectedFileMimeType);
            }

            // 内嵌是独立来源：sidecar 存在也不会遮蔽这里；XMP 异常只影响评分状态，不丢其余 EXIF。
            var embedded = ReadEmbeddedSnapshot(directories);
            var sources = new List<RatingSourceState>(2)
            {
                new(XmpRatingSource.Embedded, file, embedded),
            };
            var sidecar = await RatingSourceReader
                .ResolveSidecarAsync(file, sidecarIndex, cancellationToken)
                .ConfigureAwait(false);
            if (sidecar != null)
                sources.Add(await RatingSourceReader.ReadSidecarAsync(sidecar, throwOnStorageFailure, cancellationToken)
                    .ConfigureAwait(false));

            exifData.EmbeddedRating = embedded;
            exifData.RatingState = embedded.State;
            exifData.Rating = embedded.ValueOrNull;
            exifData.RatingSources = sources;

            exifData.AllMetadata = ExifMetadataGrouper.ExtractAll(directories);

            var sonyMakernote = directories.OfType<SonyType1MakernoteDirectory>().FirstOrDefault();
            if (sonyMakernote != null)
            {
                exifData.SonyFocusPosition = SonyMakernoteParser.ParseFocusPosition(sonyMakernote);
                exifData.SonyFocusFrameSize = SonyMakernoteParser.ParseFocusFrameSize(sonyMakernote);
            }

            try
            {
                exifData.Identity = BuildIdentityProbe(file.Name, exifSubIfd, exifIfd0);
            }
            catch
            {
                exifData.Identity = new PhotoIdentityProbe(
                    captureWallTime: exifData.DateTimeOriginal,
                    originalStem: PhotoIdentityProbe.StemFromFileName(file.Name));
            }

            return exifData;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   (!throwOnStorageFailure || !StorageException.IsAvailabilityFailure(ex)))
        {
            Log.LogWarning(ex, "Failed to read EXIF data ({FilePath})", filePath);
            return null;
        }
    }

    /// <summary>
    /// 读取一个文件的全部评分来源（内嵌 + 已存在的 sidecar），不解析其余 EXIF。
    /// </summary>
    public static Task<(XmpRatingSnapshot Embedded, IReadOnlyList<RatingSourceState> Sources)> LoadRatingSourcesAsync(
        IFileRef file,
        RatingSidecarIndex? sidecarIndex,
        CancellationToken cancellationToken = default)
        => LoadRatingSourcesAsync(file, sidecarIndex, throwOnStorageFailure: false, cancellationToken);

    internal static Task<(XmpRatingSnapshot Embedded, IReadOnlyList<RatingSourceState> Sources)> LoadRatingSourcesAsync(
        IFileRef file,
        RatingSidecarIndex? sidecarIndex,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        if (TryBuildPrefetchedSummary(file) is { } prefetched)
            return Task.FromResult((prefetched.Embedded, prefetched.Sources));
        return RatingSourceReader.ReadAsync(file, sidecarIndex, throwOnStorageFailure, cancellationToken);
    }

    /// <summary>
    /// 轻量读取身份探针：单次 <see cref="StorageMetadataStream.OpenMetadataReadAsync"/> 与
    /// <see cref="ImageMetadataReader.ReadMetadata(Stream)"/> 同时返回拍摄墙钟、完整身份探针与内嵌评分。
    /// 拍摄时间只认 EXIF DateTimeOriginal（或枚举阶段的协议时间），缺失时保持 null，绝不以修改时间顶替。
    /// </summary>
    public static Task<PhotoIdentityProbeResult?> LoadIdentityProbeAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
        => LoadIdentityProbeAsync(file, throwOnStorageFailure: false, cancellationToken);

    internal static async Task<PhotoIdentityProbeResult?> LoadIdentityProbeAsync(
        IFileRef file,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        // 协议源等禁止全目录扫流的介质：枚举阶段已携带可信元数据，零开流直接组探针。
        if (TryBuildPrefetchedSummary(file, out var metadata) is { } prefetched)
        {
            var stem = PhotoIdentityProbe.StemFromFileName(file.Name);
            var identity = metadata?.ToIdentityProbe(stem ?? string.Empty)
                ?? new PhotoIdentityProbe(originalStem: stem);
            return new PhotoIdentityProbeResult(identity.CaptureWallTime, identity, prefetched.Embedded);
        }

        var filePath = file.StorageId.Value;
        try
        {
            await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var directories = ImageMetadataReader.ReadMetadata(stream);

            var identity = BuildIdentityProbe(
                file.Name,
                FindShootingExifSubIfd(directories),
                directories.OfType<ExifIfd0Directory>().FirstOrDefault());
            return new PhotoIdentityProbeResult(
                identity.CaptureWallTime,
                identity,
                ReadEmbeddedSnapshot(directories));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   (!throwOnStorageFailure || !StorageException.IsAvailabilityFailure(ex)))
        {
            Log.LogWarning(ex, "Failed to read identity probe ({FilePath})", filePath);
            return null;
        }
    }

    /// <summary>
    /// 仅加载文件的星级评分（用于快速筛选，避免读取完整 EXIF）。
    /// 返回值是内嵌来源的数值（Rejected 为 -1；缺失/无效/冲突为 0），sidecar 不再遮蔽内嵌。
    /// </summary>
    /// <param name="file">要读取的文件。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="sidecarIndex">文件夹枚举得到的 sidecar 索引（可选）。</param>
    public static async Task<int> LoadRatingOnlyAsync(
        IFileRef file,
        CancellationToken cancellationToken = default,
        RatingSidecarIndex? sidecarIndex = null)
    {
        var filePath = file.StorageId.Value;

        try
        {
            var (embedded, _) = await LoadRatingSourcesAsync(file, sidecarIndex, cancellationToken)
                .ConfigureAwait(false);
            return embedded.NumericValue;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Failed to read rating data ({FilePath})", filePath);
            return 0;
        }
    }

    internal static async Task<DateTime?> LoadCaptureDateAsync(IFileRef file, CancellationToken cancellationToken)
    {
        if (TryBuildPrefetchedSummary(file) is { } prefetched)
            return prefetched.CaptureDate;
        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!stream.CanSeek) return null;
        var directories = ImageMetadataReader.ReadMetadata(stream);
        return ReadCaptureDate(FindShootingExifSubIfd(directories));
    }

    /// <summary>
    /// 介质禁止全目录扫流（如协议源）且引用实现枚举元数据能力时，直接以协议值补排序与评分：
    /// 不打开文件流，也不把协议字段拼成完整 EXIF；协议未提供的字段保持未知。返回 null 表示回退到文件头读取。
    /// </summary>
    internal static PhotoSummaryMetadata? TryBuildPrefetchedSummary(IFileRef file)
        => TryBuildPrefetchedSummary(file, out _);

    private static PhotoSummaryMetadata? TryBuildPrefetchedSummary(
        IFileRef file,
        out PrefetchedPhotoMetadata? metadata)
    {
        metadata = null;
        if (file.Profile.AllowFullScanMetadata) return null;
        if (file is not IPrefetchedMetadataProvider provider) return null;
        metadata = provider.TryGetPrefetchedMetadata();

        var rating = ProtocolRatingSnapshot(metadata?.ProtocolRating);
        var stem = PhotoIdentityProbe.StemFromFileName(file.Name);
        return new PhotoSummaryMetadata(
            metadata?.CaptureWallTime,
            rating,
            [new RatingSourceState(XmpRatingSource.Protocol, file, rating)],
            metadata?.ToIdentityProbe(stem ?? string.Empty) ?? new PhotoIdentityProbe(originalStem: stem));
    }

    /// <summary>协议枚举读数 → 协议来源评分快照；缺失按 Missing，拒绝标记按 -1。</summary>
    private static XmpRatingSnapshot ProtocolRatingSnapshot(PrefetchedRating? rating) => rating switch
    {
        null => XmpRatingSnapshot.Missing(XmpRatingSource.Protocol),
        { Rejected: true } => new XmpRatingSnapshot(XmpRatingState.Rejected, -1, XmpRatingSource.Protocol),
        { Value: { } value } => new XmpRatingSnapshot(XmpRatingState.Rated, value, XmpRatingSource.Protocol),
        _ => XmpRatingSnapshot.Missing(XmpRatingSource.Protocol),
    };

    /// <summary>只用协议已确认的字段构造 EXIF 视图；未提供的标签保持缺失，不伪造完整元数据。</summary>
    private static ExifData BuildPrefetchedExifData(
        string filePath,
        PrefetchedPhotoMetadata? metadata,
        PhotoSummaryMetadata summary)
    {
        var exifData = new ExifData
        {
            FilePath = filePath,
            Identity = summary.Identity,
            DateTimeOriginal = metadata?.CaptureWallTime,
            SubSecTimeOriginal = metadata?.CaptureSubSec,
            CameraMake = metadata?.CameraMake,
            CameraModel = metadata?.CameraModel,
            BodySerialNumber = metadata?.CameraSerial,
            OffsetTimeOriginal = PhotoIdentityText.FormatUtcOffset(metadata?.CaptureTzOffset),
            EmbeddedRating = summary.Embedded,
            RatingState = summary.Embedded.State,
            Rating = summary.Embedded.ValueOrNull,
            RatingSources = summary.Sources.ToList(),
        };

        if (metadata?.PixelSize is { } size)
        {
            exifData.ImageWidth = size.Width;
            exifData.ImageHeight = size.Height;
        }

        return exifData;
    }

    /// <summary>
    /// 列表后台的单次合并读取：在同一次打开与 <see cref="ImageMetadataReader.ReadMetadata"/> 结果上
    /// 同时提取拍摄时间与内嵌评分，再补齐已存在的 sidecar 来源。
    /// 内嵌异常口径与 <see cref="RatingSourceReader"/> 完全一致：包内容损坏为 <see cref="XmpRatingState.Invalid"/>，
    /// 存储不可用且 <paramref name="throwOnStorageFailure"/> 时上抛，其余为 <see cref="XmpRatingState.Unreadable"/>；
    /// 拍摄时间解析失败只丢时间，不影响评分。
    /// </summary>
    internal static async Task<PhotoSummaryMetadata> LoadSortAndRatingAsync(
        IFileRef file,
        RatingSidecarIndex? sidecarIndex,
        bool throwOnStorageFailure,
        CancellationToken cancellationToken)
    {
        // 协议源等禁止全目录扫流的介质：枚举元数据已足够排序与评分，绝不为它们开流。
        if (TryBuildPrefetchedSummary(file) is { } prefetched)
            return prefetched;

        DateTime? captureDate = null;
        PhotoIdentityProbe? identity = null;
        XmpRatingSnapshot embedded;
        try
        {
            await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var directories = ImageMetadataReader.ReadMetadata(stream);

            try
            {
                // 同一次目录解析先取排序键，再补可选身份标签；标签异常不影响拍摄时间。
                captureDate = ReadCaptureDate(FindShootingExifSubIfd(directories));
                identity = BuildIdentityProbe(
                    file.Name,
                    FindShootingExifSubIfd(directories),
                    directories.OfType<ExifIfd0Directory>().FirstOrDefault());
                captureDate = identity.CaptureWallTime;
            }
            catch (Exception exception)
            {
                // 可选身份标签解析失败不覆盖已读到的拍摄时间，也不影响评分。
                Log.LogWarning(exception, "Failed to read capture identity ({FileStorageIdValue})", file.StorageId.Value);
                identity = new PhotoIdentityProbe(
                    captureWallTime: captureDate,
                    originalStem: PhotoIdentityProbe.StemFromFileName(file.Name));
            }

            embedded = XmpRatingReader.ReadDirectories(directories.OfType<XmpDirectory>());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (RatingSourceReader.IsContentCorruption(exception))
        {
            embedded = new XmpRatingSnapshot(
                XmpRatingState.Invalid,
                null,
                XmpRatingSource.Embedded,
                $"内嵌 XMP 无法解析：{Platform.StatusMessages.ReasonFor(exception)}");
        }
        catch (Exception exception) when (!throwOnStorageFailure || !StorageException.IsAvailabilityFailure(exception))
        {
            embedded = XmpRatingSnapshot.Unreadable(
                XmpRatingSource.Embedded,
                $"读取内嵌 XMP 失败：{Platform.StatusMessages.ReasonFor(exception)}");
            captureDate = null;
        }

        var sources = new List<RatingSourceState>(2)
        {
            new(XmpRatingSource.Embedded, file, embedded),
        };
        var sidecar = await RatingSourceReader
            .ResolveSidecarAsync(file, sidecarIndex, cancellationToken)
            .ConfigureAwait(false);
        if (sidecar != null)
            sources.Add(await RatingSourceReader.ReadSidecarAsync(sidecar, throwOnStorageFailure, cancellationToken)
                .ConfigureAwait(false));

        return new PhotoSummaryMetadata(captureDate, embedded, sources, identity);
    }

    /// <summary>
    /// 从已解析目录构造身份探针：只读取可直接比较的拍摄事实，任何缺失字段保持 null。
    /// </summary>
    private static PhotoIdentityProbe BuildIdentityProbe(
        string fileName,
        ExifSubIfdDirectory? subIfd,
        ExifIfd0Directory? ifd0)
    {
        string? cameraSerial = null;
        string? imageUniqueId = null;
        string? offsetTimeOriginal = null;
        string? subSec = null;
        int? focalLengthX100 = null;
        int? apertureX100 = null;
        long? exposureUs = null;
        int? iso = null;

        if (subIfd != null)
        {
            if (subIfd.HasTagName(ExifDirectoryBase.TagBodySerialNumber))
                cameraSerial = subIfd.GetString(ExifDirectoryBase.TagBodySerialNumber);

            if (subIfd.HasTagName(ExifDirectoryBase.TagImageUniqueId))
                imageUniqueId = subIfd.GetString(ExifDirectoryBase.TagImageUniqueId);

            if (subIfd.HasTagName(ExifDirectoryBase.TagTimeZoneOriginal))
                offsetTimeOriginal = subIfd.GetString(ExifDirectoryBase.TagTimeZoneOriginal);

            if (subIfd.HasTagName(TagSubSecTimeOriginal))
                subSec = subIfd.GetString(TagSubSecTimeOriginal);

            if (subIfd.TryGetRational(ExifDirectoryBase.TagFocalLength, out var focalLength))
                focalLengthX100 = ToHundredths(focalLength);

            if (subIfd.TryGetRational(ExifDirectoryBase.TagFNumber, out var aperture))
                apertureX100 = ToHundredths(aperture);

            if (subIfd.TryGetRational(ExifDirectoryBase.TagExposureTime, out var exposureTime))
                exposureUs = ToMicroseconds(exposureTime);

            if (subIfd.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var isoValue))
                iso = isoValue;
        }

        string? cameraMake = null;
        string? cameraModel = null;
        if (ifd0 != null)
        {
            if (ifd0.HasTagName(ExifDirectoryBase.TagMake))
                cameraMake = ifd0.GetDescription(ExifDirectoryBase.TagMake);
            if (ifd0.HasTagName(ExifDirectoryBase.TagModel))
                cameraModel = ifd0.GetDescription(ExifDirectoryBase.TagModel);
        }

        return new PhotoIdentityProbe(
            imageUniqueId: imageUniqueId,
            captureWallTime: ReadCaptureDate(subIfd),
            captureTzOffset: offsetTimeOriginal,
            captureSubSec: subSec,
            originalStem: PhotoIdentityProbe.StemFromFileName(fileName),
            cameraMake: cameraMake,
            cameraModel: cameraModel,
            cameraSerial: cameraSerial,
            focalLengthX100: focalLengthX100,
            apertureX100: apertureX100,
            exposureUs: exposureUs,
            iso: iso);
    }

    private static int? ToHundredths(Rational value)
    {
        if (value.Denominator == 0) return null;
        double scaled = (double)value.Numerator / value.Denominator * 100;
        if (!double.IsFinite(scaled) || scaled <= 0 || scaled > int.MaxValue) return null;
        return (int)Math.Round(scaled, MidpointRounding.AwayFromZero);
    }

    private static long? ToMicroseconds(Rational value)
    {
        if (value.Denominator == 0) return null;
        double scaled = (double)value.Numerator / value.Denominator * 1_000_000d;
        if (!double.IsFinite(scaled) || scaled <= 0 || scaled > long.MaxValue) return null;
        return (long)Math.Round(scaled, MidpointRounding.AwayFromZero);
    }

    private static DateTime? ReadCaptureDate(ExifSubIfdDirectory? subIfd)
        => subIfd != null && subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var dateTime)
            ? dateTime : null;

    private static XmpRatingSnapshot ReadEmbeddedSnapshot(IReadOnlyList<MetadataExtractor.Directory> directories)
    {
        try
        {
            return XmpRatingReader.ReadDirectories(directories.OfType<XmpDirectory>());
        }
        catch (Exception exception)
        {
            return new XmpRatingSnapshot(
                XmpRatingState.Unreadable,
                null,
                XmpRatingSource.Embedded,
                $"读取内嵌 XMP 失败：{Platform.StatusMessages.ReasonFor(exception)}");
        }
    }

    /// <summary>
    /// 仅尝试从 EXIF/IFD 读取图片尺寸，失败返回 null（不解码整图）。
    /// </summary>
    public static async Task<(int width, int height)?> TryGetDimensionsAsync(IFileRef file)
    {
        try
        {
            await using var stream = await file.OpenMetadataReadAsync();
            var directories = ImageMetadataReader.ReadMetadata(stream);

            var exifSubIfd = FindShootingExifSubIfd(directories);
            if (exifSubIfd != null &&
                exifSubIfd.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var w1) &&
                exifSubIfd.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var h1) &&
                w1 > 0 && h1 > 0)
            {
                return (w1, h1);
            }

            var exifIfd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (exifIfd0 != null &&
                exifIfd0.TryGetInt32(ExifDirectoryBase.TagImageWidth, out var w2) &&
                exifIfd0.TryGetInt32(ExifDirectoryBase.TagImageHeight, out var h2) &&
                w2 > 0 && h2 > 0)
            {
                return (w2, h2);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 在多个 ExifSubIfdDirectory 中找到包含拍摄参数的那一个。
    /// RAW 文件（如 Sony ARW）通常有两个 SubIFD：第一个描述 RAW 图像结构，
    /// 第二个包含拍摄参数（ExposureTime、FNumber、ISO 等）。
    /// </summary>
    private static ExifSubIfdDirectory? FindShootingExifSubIfd(IReadOnlyList<MetadataExtractor.Directory> directories)
    {
        var subIfds = directories.OfType<ExifSubIfdDirectory>().ToList();
        if (subIfds.Count == 0) return null;
        if (subIfds.Count == 1) return subIfds[0];

        foreach (var subIfd in subIfds)
        {
            if (subIfd.ContainsTag(ExifDirectoryBase.TagExposureTime) ||
                subIfd.ContainsTag(ExifDirectoryBase.TagFNumber) ||
                subIfd.ContainsTag(ExifDirectoryBase.TagIsoEquivalent))
            {
                return subIfd;
            }
        }

        // 回退：返回标签数最多的（通常是拍摄参数目录）
        return subIfds.OrderByDescending(d => d.Tags.Count).First();
    }

    /// <summary>
    /// 从 ExifSubIFD 读取拍摄参数字段。
    /// </summary>
    private static void PopulateFromExifSubIfd(ExifSubIfdDirectory subIfd, ExifData exifData)
    {
        if (subIfd.TryGetRational(ExifDirectoryBase.TagFNumber, out var fNumber))
            exifData.Aperture = fNumber;

        if (subIfd.TryGetRational(ExifDirectoryBase.TagExposureTime, out var exposureTime))
            exifData.ExposureTime = exposureTime;

        if (subIfd.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var iso))
            exifData.Iso = iso;

        if (subIfd.TryGetRational(ExifDirectoryBase.TagFocalLength, out var focalLength))
            exifData.FocalLength = focalLength;

        if (subIfd.TryGetInt32(ExifDirectoryBase.Tag35MMFilmEquivFocalLength, out var equivFocalLengthInt))
            exifData.EquivFocalLength = new Rational(equivFocalLengthInt, 1);
        else if (subIfd.TryGetRational(ExifDirectoryBase.Tag35MMFilmEquivFocalLength, out var equivFocalLengthRational))
            exifData.EquivFocalLength = equivFocalLengthRational;

        exifData.DateTimeOriginal = ReadCaptureDate(subIfd);

        if (subIfd.HasTagName(ExifDirectoryBase.TagLensModel))
            exifData.LensModel = subIfd.GetDescription(ExifDirectoryBase.TagLensModel);

        if (subIfd.TryGetRational(ExifDirectoryBase.TagExposureBias, out var exposureBias))
            exifData.ExposureBias = exposureBias;

        if (subIfd.HasTagName(ExifDirectoryBase.TagWhiteBalance))
        {
            var wb = subIfd.GetDescription(ExifDirectoryBase.TagWhiteBalance);
            // TagWhiteBalance (37384) 在部分相机上返回 "Unknown"，用 TagWhiteBalanceMode (41987) 补充
            if (string.Equals(wb, "Unknown", StringComparison.OrdinalIgnoreCase) &&
                subIfd.HasTagName(ExifDirectoryBase.TagWhiteBalanceMode))
            {
                wb = subIfd.GetDescription(ExifDirectoryBase.TagWhiteBalanceMode);
            }
            exifData.WhiteBalance = wb;
        }

        if (subIfd.HasTagName(ExifDirectoryBase.TagFlash))
            exifData.Flash = subIfd.GetDescription(ExifDirectoryBase.TagFlash);

        if (subIfd.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var width))
            exifData.ImageWidth = width;
        if (subIfd.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var height))
            exifData.ImageHeight = height;

        if (subIfd.HasTagName(ExifDirectoryBase.TagExposureProgram))
            exifData.ExposureProgram = subIfd.GetDescription(ExifDirectoryBase.TagExposureProgram);

        if (subIfd.HasTagName(ExifDirectoryBase.TagMeteringMode))
            exifData.MeteringMode = subIfd.GetDescription(ExifDirectoryBase.TagMeteringMode);

        if (subIfd.HasTagName(ExifDirectoryBase.TagColorSpace))
            exifData.ColorSpace = subIfd.GetDescription(ExifDirectoryBase.TagColorSpace);

        if (subIfd.TryGetRational(ExifDirectoryBase.TagMaxAperture, out var maxAperture))
            exifData.MaxAperture = maxAperture;

        if (subIfd.HasTagName(ExifDirectoryBase.TagLensSpecification))
            exifData.LensSpecification = subIfd.GetDescription(ExifDirectoryBase.TagLensSpecification);

        if (subIfd.HasTagName(ExifDirectoryBase.TagExposureMode))
            exifData.ExposureMode = subIfd.GetDescription(ExifDirectoryBase.TagExposureMode);

        if (subIfd.HasTagName(ExifDirectoryBase.TagWhiteBalanceMode))
            exifData.WhiteBalanceMode = subIfd.GetDescription(ExifDirectoryBase.TagWhiteBalanceMode);

        if (subIfd.HasTagName(ExifDirectoryBase.TagSceneCaptureType))
            exifData.SceneCaptureType = subIfd.GetDescription(ExifDirectoryBase.TagSceneCaptureType);

        if (subIfd.HasTagName(ExifDirectoryBase.TagContrast))
            exifData.Contrast = subIfd.GetDescription(ExifDirectoryBase.TagContrast);

        if (subIfd.HasTagName(ExifDirectoryBase.TagSaturation))
            exifData.Saturation = subIfd.GetDescription(ExifDirectoryBase.TagSaturation);

        if (subIfd.HasTagName(ExifDirectoryBase.TagSharpness))
            exifData.Sharpness = subIfd.GetDescription(ExifDirectoryBase.TagSharpness);

        if (subIfd.TryGetRational(ExifDirectoryBase.TagDigitalZoomRatio, out var digitalZoomRatio))
            exifData.DigitalZoomRatio = digitalZoomRatio;

        if (subIfd.HasTagName(ExifDirectoryBase.TagFileSource))
            exifData.FileSource = subIfd.GetDescription(ExifDirectoryBase.TagFileSource);

        if (subIfd.HasTagName(ExifDirectoryBase.TagSceneType))
            exifData.SceneType = subIfd.GetDescription(ExifDirectoryBase.TagSceneType);

        if (subIfd.HasTagName(ExifDirectoryBase.TagExifVersion))
            exifData.ExifVersion = subIfd.GetDescription(ExifDirectoryBase.TagExifVersion);

        if (subIfd.TryGetRational(ExifDirectoryBase.TagBrightnessValue, out var brightness))
            exifData.BrightnessValue = brightness;

        if (subIfd.TryGetRational(ExifDirectoryBase.TagCompressedAverageBitsPerPixel, out var compressedBpp))
            exifData.CompressedBitsPerPixel = compressedBpp;

        if (subIfd.HasTagName(ExifDirectoryBase.TagSensitivityType))
            exifData.SensitivityType = subIfd.GetDescription(ExifDirectoryBase.TagSensitivityType);

        if (subIfd.HasTagName(ExifDirectoryBase.TagTimeZone))
            exifData.TimeZone = subIfd.GetDescription(ExifDirectoryBase.TagTimeZone);

        if (subIfd.HasTagName(ExifDirectoryBase.TagBodySerialNumber))
            exifData.BodySerialNumber = subIfd.GetString(ExifDirectoryBase.TagBodySerialNumber);

        if (subIfd.HasTagName(ExifDirectoryBase.TagImageUniqueId))
            exifData.ImageUniqueId = subIfd.GetString(ExifDirectoryBase.TagImageUniqueId);

        if (subIfd.HasTagName(ExifDirectoryBase.TagTimeZoneOriginal))
            exifData.OffsetTimeOriginal = subIfd.GetString(ExifDirectoryBase.TagTimeZoneOriginal);

        // SubSecTimeOriginal (tag 37521)
        if (subIfd.HasTagName(TagSubSecTimeOriginal))
            exifData.SubSecTimeOriginal = subIfd.GetString(TagSubSecTimeOriginal);
    }

    /// <summary>
    /// 从 IFD0 读取相机/方向/软件等字段。
    /// </summary>
    private static void PopulateFromIfd0(ExifIfd0Directory ifd0, ExifData exifData)
    {
        if (ifd0.HasTagName(ExifDirectoryBase.TagMake))
            exifData.CameraMake = ifd0.GetDescription(ExifDirectoryBase.TagMake);

        if (ifd0.HasTagName(ExifDirectoryBase.TagModel))
            exifData.CameraModel = ifd0.GetDescription(ExifDirectoryBase.TagModel);

        if (ifd0.HasTagName(ExifDirectoryBase.TagOrientation))
        {
            exifData.Orientation = ifd0.GetDescription(ExifDirectoryBase.TagOrientation);
            if (ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var orientationValue))
                exifData.OrientationValue = orientationValue;
        }

        if (ifd0.HasTagName(ExifDirectoryBase.TagSoftware))
            exifData.Software = ifd0.GetDescription(ExifDirectoryBase.TagSoftware);
    }
}
