using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 枚举阶段元数据到身份探针的转换。
/// </summary>
public static class PrefetchedMetadataExtensions
{
    /// <summary>
    /// 转成身份探针；协议未提供的字段保持 null，不以文件修改时间补拍摄时间。
    /// </summary>
    /// <param name="metadata">枚举阶段已知的元数据。</param>
    /// <param name="fileName">文件名，用作原始文件名主干。</param>
    /// <returns>身份探针。</returns>
    public static PhotoIdentityProbe ToIdentityProbe(this PrefetchedPhotoMetadata metadata, string fileName)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return new PhotoIdentityProbe(
            ptpUmid: metadata.ProtocolUniqueId,
            captureWallTime: metadata.CaptureWallTime,
            captureTzOffset: PhotoIdentityText.FormatUtcOffset(metadata.CaptureTzOffset),
            captureSubSec: metadata.CaptureSubSec,
            originalStem: fileName,
            cameraMake: metadata.CameraMake,
            cameraModel: metadata.CameraModel,
            cameraSerial: metadata.CameraSerial);
    }
}
