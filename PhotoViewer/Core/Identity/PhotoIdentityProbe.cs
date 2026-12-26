namespace PhotoViewer.Core.Identity;

/// <summary>
/// 单张照片的确定性身份探针：只承载可直接比较的拍摄事实，
/// 不参与视觉相似度推断，也不使用文件修改时间补拍摄时间。
/// </summary>
/// <remarks>
/// 构造时统一规范化：拍摄墙钟截到秒并置为 <see cref="DateTimeKind.Unspecified"/>，
/// 亚秒固定 3 位毫秒，厂商/机型 trim + upper，已提取的主文件名 trim + lower，唯一标识小写。
/// 拍摄墙钟缺失时 <see cref="LegacyFingerprint"/> 为 null；存在时按 SHA1 口径计算。
/// </remarks>
public sealed record PhotoIdentityProbe
{
    /// <summary>原始文件名只剥离一次路径与最后一级扩展名并统一小写；空值返回 null。</summary>
    public static string? StemFromFileName(string? fileName)
        => PhotoIdentityText.ExtractStemFromFileName(fileName);

    public PhotoIdentityProbe(
        string? ptpUmid = null,
        string? imageUniqueId = null,
        long? shutterCount = null,
        DateTime? captureWallTime = null,
        string? captureTzOffset = null,
        string? captureSubSec = null,
        string? originalStem = null,
        string? cameraMake = null,
        string? cameraModel = null,
        string? cameraSerial = null,
        int? focalLengthX100 = null,
        int? apertureX100 = null,
        long? exposureUs = null,
        int? iso = null,
        string? legacyFingerprint = null)
    {
        PtpUmid = PhotoIdentityText.NormalizeUniqueId(ptpUmid);
        ImageUniqueId = PhotoIdentityText.NormalizeUniqueId(imageUniqueId);
        ShutterCount = shutterCount;
        CaptureWallTime = PhotoIdentityText.NormalizeWallTime(captureWallTime);
        CaptureTzOffset = PhotoIdentityText.NormalizeUtcOffset(captureTzOffset);
        CaptureSubSec = PhotoIdentityText.NormalizeSubSec(captureSubSec);
        OriginalStem = PhotoIdentityText.NormalizeStem(originalStem);
        CameraMake = PhotoIdentityText.NormalizeUpper(cameraMake);
        CameraModel = PhotoIdentityText.NormalizeUpper(cameraModel);
        CameraSerial = PhotoIdentityText.NormalizeTrim(cameraSerial);
        FocalLengthX100 = focalLengthX100;
        ApertureX100 = apertureX100;
        ExposureUs = exposureUs;
        Iso = iso;
        LegacyFingerprint = !string.IsNullOrWhiteSpace(legacyFingerprint)
            ? PhotoIdentityText.NormalizeUniqueId(legacyFingerprint)
            : CaptureWallTime is not null
                ? PhotoFingerprint.Compute(new PhotoFingerprintInput
                {
                    FilenameNoExt = OriginalStem ?? string.Empty,
                    CaptureTime = CaptureWallTime,
                    CaptureSubSec = CaptureSubSec,
                })
                : null;
    }

    /// <summary>协议侧唯一标识（如 Sony PTP UMID 十六进制，小写）。</summary>
    public string? PtpUmid { get; init; }

    /// <summary>EXIF 0xA420 ImageUniqueID（小写）。</summary>
    public string? ImageUniqueId { get; init; }

    /// <summary>机身快门计数。</summary>
    public long? ShutterCount { get; init; }

    /// <summary>EXIF DateTimeOriginal 墙钟（秒精度、Unspecified）；未知时为 null。</summary>
    public DateTime? CaptureWallTime { get; init; }

    /// <summary>EXIF OffsetTimeOriginal 规范化的时区偏移文本，如 <c>+08:00</c>；缺失时为 null。</summary>
    public string? CaptureTzOffset { get; init; }

    /// <summary>EXIF SubSecTimeOriginal 规范化为 3 位毫秒。</summary>
    public string? CaptureSubSec { get; init; }

    /// <summary>原始主文件名（原始文件名只去一次路径与最后一级扩展名后小写，多点后缀保留）。</summary>
    public string? OriginalStem { get; init; }

    /// <summary>厂商（trim + upper）。</summary>
    public string? CameraMake { get; init; }

    /// <summary>机型（trim + upper）。</summary>
    public string? CameraModel { get; init; }

    /// <summary>EXIF 0xA431 BodySerialNumber。</summary>
    public string? CameraSerial { get; init; }

    /// <summary>焦距 ×100 的整数化取值，避免浮点漂移。</summary>
    public int? FocalLengthX100 { get; init; }

    /// <summary>光圈 F 值 ×100 的整数化取值。</summary>
    public int? ApertureX100 { get; init; }

    /// <summary>快门曝光时间微秒数。</summary>
    public long? ExposureUs { get; init; }

    /// <summary>ISO 感光度。</summary>
    public int? Iso { get; init; }

    /// <summary>兼容检索用 SHA1 指纹；只有存在拍摄墙钟时才计算。</summary>
    public string? LegacyFingerprint { get; init; }

    /// <summary>具备 L1 强唯一键：UMID，或 serial + ImageUniqueID，或 serial + 快门计数。</summary>
    public bool HasStrongUniqueKey =>
        PhotoIdentityText.HasNonZeroIdentifier(PtpUmid)
        || (PhotoIdentityText.HasNonZeroIdentifier(CameraSerial)
            && PhotoIdentityText.HasNonZeroIdentifier(ImageUniqueId))
        || (PhotoIdentityText.HasNonZeroIdentifier(CameraSerial) && ShutterCount > 0);

    /// <summary>
    /// 可参与跨文件身份关联：有拍摄墙钟，或具备 L1 强唯一键。
    /// 两者都缺时只能作为单文件处理。
    /// </summary>
    public bool HasValidCaptureIdentity => CaptureWallTime is not null || HasStrongUniqueKey;

    /// <summary>
    /// 只补空列：已存身份的非空字段保持原值，缺失字段才从新读取的探针补齐。
    /// </summary>
    public static PhotoIdentityProbe Enrich(PhotoIdentityProbe stored, PhotoIdentityProbe incoming)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(incoming);

        bool fingerprintInputsEnriched =
            (stored.CaptureWallTime is null && incoming.CaptureWallTime is not null)
            || (stored.CaptureSubSec is null && incoming.CaptureSubSec is not null)
            || (stored.OriginalStem is null && incoming.OriginalStem is not null);

        return new PhotoIdentityProbe(
            ptpUmid: stored.PtpUmid ?? incoming.PtpUmid,
            imageUniqueId: stored.ImageUniqueId ?? incoming.ImageUniqueId,
            shutterCount: stored.ShutterCount ?? incoming.ShutterCount,
            captureWallTime: stored.CaptureWallTime ?? incoming.CaptureWallTime,
            captureTzOffset: stored.CaptureTzOffset ?? incoming.CaptureTzOffset,
            captureSubSec: stored.CaptureSubSec ?? incoming.CaptureSubSec,
            originalStem: stored.OriginalStem ?? incoming.OriginalStem,
            cameraMake: stored.CameraMake ?? incoming.CameraMake,
            cameraModel: stored.CameraModel ?? incoming.CameraModel,
            cameraSerial: stored.CameraSerial ?? incoming.CameraSerial,
            focalLengthX100: stored.FocalLengthX100 ?? incoming.FocalLengthX100,
            apertureX100: stored.ApertureX100 ?? incoming.ApertureX100,
            exposureUs: stored.ExposureUs ?? incoming.ExposureUs,
            iso: stored.Iso ?? incoming.Iso,
            legacyFingerprint: fingerprintInputsEnriched
                ? null
                : stored.LegacyFingerprint ?? incoming.LegacyFingerprint);
    }
}
