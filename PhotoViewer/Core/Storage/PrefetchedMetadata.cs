using PhotoViewer.Core.Identity;

namespace PhotoViewer.Core.Storage;

/// <summary>拍摄像素尺寸。</summary>
public readonly record struct PhotoPixelSize(int Width, int Height);

/// <summary>
/// 协议源在枚举阶段给出的星级读数：纯值载体（0–5），由元数据层转换为评分快照。
/// <see cref="Rejected"/> 为相机侧的拒绝标记，展示为 -1。
/// </summary>
public readonly record struct PrefetchedRating(int? Value, bool Rejected = false);

/// <summary>
/// 枚举阶段已确定的照片元数据：由协议源（如 PTP 相机）或目录枚举顺带给出，
/// 调用方命中后无需再 <see cref="IFileRef.OpenReadAsync"/> 扫流。
/// </summary>
public sealed record PrefetchedPhotoMetadata(
    DateTime? CaptureWallTime,
    TimeSpan? CaptureTzOffset = null,
    string? CaptureSubSec = null,
    PhotoPixelSize? PixelSize = null,
    string? CameraMake = null,
    string? CameraModel = null,
    string? CameraSerial = null,
    string? ProtocolUniqueId = null,
    PrefetchedRating? ProtocolRating = null)
{
    /// <summary>
    /// 转成身份探针；协议未提供的字段保持 null，不以文件修改时间补拍摄时间。
    /// </summary>
    public PhotoIdentityProbe ToIdentityProbe(string fileName)
        => new(
            ptpUmid: ProtocolUniqueId,
            captureWallTime: CaptureWallTime,
            captureTzOffset: PhotoIdentityText.FormatUtcOffset(CaptureTzOffset),
            captureSubSec: CaptureSubSec,
            originalStem: fileName,
            cameraMake: CameraMake,
            cameraModel: CameraModel,
            cameraSerial: CameraSerial);
}

/// <summary>可选能力：引用在枚举阶段已携带可信元数据时实现本接口。</summary>
public interface IPrefetchedMetadataProvider
{
    /// <summary>返回枚举阶段已知的元数据；没有时返回 null，调用方回退到读取文件头。</summary>
    PrefetchedPhotoMetadata? TryGetPrefetchedMetadata();
}
