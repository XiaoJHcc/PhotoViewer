using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 评分写入的可空修订复核：大小与版本必须精确一致，修改时间只在介质容差内视为同一修订。
/// 安全模式仍以原始 XMP 包逐字节比对作真正防线。
/// </summary>
internal static class StorageRevisionTolerance
{
    internal static bool IsChanged(
        StorageRevision? expected,
        StorageRevision? current,
        TimeSpan tolerance)
    {
        if (expected is not { } wanted) return false;
        if (wanted.Size is null && wanted.LastModified is null && wanted.Version is null) return false;
        return current is not { } actual || !wanted.Matches(actual, tolerance);
    }
}
