namespace PhotoViewer.Core.Storage;

/// <summary>拍摄像素尺寸。</summary>
public readonly record struct PhotoPixelSize(int Width, int Height);

/// <summary>
/// 枚举阶段已确定的照片元数据：由协议源（如 PTP 相机）或目录枚举顺带给出，
/// 调用方命中后无需再 <see cref="IFileRef.OpenReadAsync"/> 扫流。
/// </summary>
public sealed record PrefetchedPhotoMetadata(
    DateTime CaptureWallTime,
    TimeSpan? CaptureTzOffset = null,
    string? CaptureSubSec = null,
    PhotoPixelSize? PixelSize = null,
    string? CameraMake = null,
    string? CameraModel = null,
    string? CameraSerial = null,
    string? ProtocolUniqueId = null,
    XmpRatingSnapshot? ProtocolRating = null);

/// <summary>可选能力：引用在枚举阶段已携带可信元数据时实现本接口。</summary>
public interface IPrefetchedMetadataProvider
{
    /// <summary>返回枚举阶段已知的元数据；没有时返回 null，调用方回退到读取文件头。</summary>
    PrefetchedPhotoMetadata? TryGetPrefetchedMetadata();
}
