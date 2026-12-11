using System;
using System.IO;
using PhotoViewer.Core.Identity;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 从 EXIF 元数据构建指纹输入（IDEN-05）：B1 的 EXIF 读取结果到 B0 指纹载荷的工厂。
/// EXIF 拍摄时间按原墙钟使用；无 EXIF 时把文件修改时间规范为 UTC（Utc 原值、Local 转 UTC、Unspecified 按 UTC 字面值）；两者皆无则不生成输入。
/// </summary>
public static class ExifFingerprintFactory
{
    /// <summary>
    /// 构建指纹输入；无法取得可靠时间时返回 null，调用方不得继续计算或落库。
    /// </summary>
    /// <param name="filename">原始文件名（可含扩展名）。</param>
    /// <param name="exif">EXIF 数据，可空。</param>
    /// <param name="fallbackTime">EXIF 无拍摄时间时的文件修改时间回退。</param>
    public static PhotoFingerprintInput? BuildInput(
        string filename,
        ExifData? exif,
        DateTime? fallbackTime = null)
        => TryBuildInput(filename, exif, fallbackTime, out var input) ? input : null;

    /// <summary>
    /// 尝试构建指纹输入；时间缺失时返回 false。
    /// </summary>
    /// <param name="filename">原始文件名（可含扩展名）。</param>
    /// <param name="exif">EXIF 数据，可空。</param>
    /// <param name="fallbackTime">EXIF 无拍摄时间时的文件修改时间回退。</param>
    /// <param name="input">成功时为规范化输入；失败时为 null。</param>
    public static bool TryBuildInput(
        string filename,
        ExifData? exif,
        DateTime? fallbackTime,
        out PhotoFingerprintInput? input)
    {
        DateTime? captureTime = exif?.DateTimeOriginal;
        if (captureTime is null && fallbackTime is { } fallback)
        {
            captureTime = fallback.Kind switch
            {
                DateTimeKind.Utc => fallback,
                DateTimeKind.Local => fallback.ToUniversalTime(),
                _ => DateTime.SpecifyKind(fallback, DateTimeKind.Utc),
            };
        }

        if (captureTime is null)
        {
            input = null;
            return false;
        }

        input = new PhotoFingerprintInput
        {
            FilenameNoExt = Path.GetFileNameWithoutExtension(filename ?? ""),
            CaptureTime = captureTime,
            CaptureSubSec = exif?.SubSecTimeOriginal,
        };
        return true;
    }
}
