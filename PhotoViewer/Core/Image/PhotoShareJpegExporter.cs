using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Image;

/// <summary>
/// MENU-09 移动端分享导出辅助：
/// 将不便传播的照片（HEIF / RAW 等）按全分辨率解码、经 <see cref="ColorEngine"/> 色彩管理转换至 sRGB8 并归正 EXIF 方向后
/// 编码为高质量临时 JPEG，或将无本地路径的原文件流式复制到隔离临时目录供系统分享表读取。
/// </summary>
public static class PhotoShareJpegExporter
{
    private const string ExportRootName = "share-export";
    private const int DefaultJpegQuality = 92;
    private static readonly TimeSpan StaleAge = TimeSpan.FromHours(1);

    /// <summary>
    /// 将指定照片转换为标准 sRGB JPEG 临时文件，保留原文件主名（如 <c>DSC0001.jpg</c>）。
    /// </summary>
    /// <param name="file">源照片引用。</param>
    /// <param name="cacheRootDir">应用专属缓存根目录（各端由平台 API 传入）。</param>
    /// <param name="quality">JPEG 质量（默认 92）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>临时 JPEG 文件的绝对路径。</returns>
    public static async Task<string> ExportToJpegAsync(
        IFileRef file,
        string cacheRootDir,
        int quality = DefaultJpegQuality,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (string.IsNullOrWhiteSpace(cacheRootDir))
            throw new ArgumentException("缓存根目录不能为空", nameof(cacheRootDir));

        string exportRoot = Path.Combine(cacheRootDir, ExportRootName);
        TryPruneStaleExports(exportRoot);

        // 命中缓存前复核文件修订：外部替换后绝不导出陈旧缓存像素。
        await BitmapLoader.ValidateCacheRevisionAsync(file, cancellationToken).ConfigureAwait(false);

        DecodedImage? decoded = await BitmapLoader.GetBitmapAsync(
            file, DecodeSizeHint.Full, DecodePriority.P0_Current, cancellationToken).ConfigureAwait(false);
        if (decoded == null)
            throw new InvalidOperationException($"无法解码照片：{file.Name}");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() => EncodeDecodedToJpeg(decoded, file.Name, exportRoot, quality, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            decoded.Release();
        }
    }

    /// <summary>
    /// 将已解码图像经色彩管理转 sRGB8、按 EXIF 方向归正后编码到临时 JPEG 文件。
    /// </summary>
    internal static string EncodeDecodedToJpeg(
        DecodedImage decoded,
        string sourceFileName,
        string exportRoot,
        int quality = DefaultJpegQuality,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var srgb = ColorEngine.ToAnalysisSrgb8(decoded);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string stem = SanitizeFileName(Path.GetFileNameWithoutExtension(sourceFileName));
            if (string.IsNullOrEmpty(stem)) stem = "photo";
            string targetDir = CreateExportSubdirectory(exportRoot);
            string targetPath = Path.Combine(targetDir, $"{stem}.jpg");

            using (var stream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                if (!SkiaImageCodec.SaveJpeg(srgb, stream, quality))
                {
                    TryDeleteDirectory(targetDir);
                    throw new InvalidOperationException($"无法编码 JPEG：{sourceFileName}");
                }
            }
            return targetPath;
        }
        finally
        {
            srgb.Release();
        }
    }

    /// <summary>
    /// 将任意 <see cref="IFileRef"/> 复制到应用缓存临时目录，保留原文件名（供 SAF 或受限作用域原文件分享）。
    /// </summary>
    /// <param name="file">源文件引用。</param>
    /// <param name="cacheRootDir">应用专属缓存根目录。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>临时副本绝对路径。</returns>
    public static async Task<string> CopyOriginalToCacheAsync(
        IFileRef file,
        string cacheRootDir,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (string.IsNullOrWhiteSpace(cacheRootDir))
            throw new ArgumentException("缓存根目录不能为空", nameof(cacheRootDir));

        string exportRoot = Path.Combine(cacheRootDir, ExportRootName);
        TryPruneStaleExports(exportRoot);

        string safeName = SanitizeFileName(file.Name);
        if (string.IsNullOrEmpty(safeName)) safeName = "photo";
        string targetDir = CreateExportSubdirectory(exportRoot);
        string targetPath = Path.Combine(targetDir, safeName);

        try
        {
            await using var source = await file.OpenReadAsync(cancellationToken).ConfigureAwait(false);
            await using var destination = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                bufferSize: 81920, useAsync: true);
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            return targetPath;
        }
        catch
        {
            TryDeleteDirectory(targetDir);
            throw;
        }
    }

    /// <summary>根据扩展名推断 MIME 类型（Android 分享与系统识别共用）。</summary>
    public static string MimeTypeForFileName(string fileName)
    {
        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            ".heic" => "image/heic",
            ".heif" or ".hif" => "image/heif",
            ".avif" => "image/avif",
            ".dng" => "image/x-adobe-dng",
            ".arw" => "image/x-sony-arw",
            ".cr2" => "image/x-canon-cr2",
            ".cr3" => "image/x-canon-cr3",
            ".nef" => "image/x-nikon-nef",
            ".raf" => "image/x-fuji-raf",
            ".orf" => "image/x-olympus-orf",
            ".rw2" => "image/x-panasonic-rw2",
            ".srw" => "image/x-samsung-srw",
            _ => "application/octet-stream",
        };
    }

    private static string CreateExportSubdirectory(string exportRoot)
    {
        string dir = Path.Combine(exportRoot, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryPruneStaleExports(string exportRoot)
    {
        try
        {
            if (!Directory.Exists(exportRoot)) return;
            var cutoff = DateTime.UtcNow - StaleAge;
            foreach (var dir in Directory.EnumerateDirectories(exportRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // 正在被外部应用读取的临时目录跳过即可。
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == '/' || chars[i] == '\\')
                chars[i] = '_';
        }
        return new string(chars);
    }
}
