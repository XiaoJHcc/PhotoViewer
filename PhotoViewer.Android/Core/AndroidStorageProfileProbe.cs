using System;
using System.IO;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS.Storage;
using Android.Provider;
using PhotoViewer.Core.Storage;
using AndroidUri = Android.Net.Uri;
using Environment = Android.OS.Environment;

namespace PhotoViewer.Android.Core;

/// <summary>
/// Android 存储画像探测：本地路径按应用私有目录、主外部存储与可移除卷归类；
/// SAF 文档按 authority 与卷特征归类，第三方网络/SMB DocumentsProvider 归入网络文件档，
/// 无法可靠识别的一律保守归入可移除卷档。画像在引用打开时固定，子项继承，不随每次读取重查。
/// </summary>
internal static class AndroidStorageProfileProbe
{
    private const string ExternalStorageAuthority = "com.android.externalstorage.documents";
    private const string DownloadsAuthority = "com.android.providers.downloads.documents";
    private const string MediaAuthority = "com.android.providers.media.documents";
    private const string MediaStoreAuthority = "media";
    private const string GooglePhotosAuthority = "com.google.android.apps.photos.content";
    private const string InternetPermission = "android.permission.INTERNET";

    /// <summary>本地绝对路径的存储画像；应用私有与主共享存储为本地高速档，外置 SD/USB 为可移除卷档。</summary>
    public static StorageProfile Detect(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return StorageProfile.LocalFast;
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return StorageProfile.LocalFast;
        }

        var context = Application.Context;
        if (context == null) return StorageProfile.LocalFast;

        if (IsUnderAny(fullPath,
                context.FilesDir?.AbsolutePath,
                context.CacheDir?.AbsolutePath,
                context.NoBackupFilesDir?.AbsolutePath,
                context.ApplicationInfo?.DataDir))
        {
            return StorageProfile.LocalFast;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(30)
            && context.GetSystemService(Context.StorageService) is StorageManager storageManager)
        {
            foreach (var volume in storageManager.StorageVolumes)
            {
                if (volume.Directory?.AbsolutePath is not { } volumeRoot || !IsUnder(fullPath, volumeRoot)) continue;
                return volume.IsPrimary || !volume.IsRemovable
                    ? StorageProfile.LocalFast
                    : StorageProfile.RemovableUsb;
            }
        }

        try
        {
            var file = new Java.IO.File(fullPath);
            if (Environment.InvokeIsExternalStorageRemovable(file)) return StorageProfile.RemovableUsb;
            if (Environment.InvokeIsExternalStorageEmulated(file)) return StorageProfile.LocalFast;
        }
        catch (Exception)
        {
            // 非外部存储路径的查询会抛异常，按主存储处理。
        }

        return StorageProfile.LocalFast;
    }

    /// <summary>
    /// SAF 文档的存储画像：系统外部存储 Provider 按卷 ID 匹配 <see cref="StorageManager"/> 的卷；
    /// 第三方 Provider 声明了网络权限的归入网络文件档，其余保守归入可移除卷档。
    /// </summary>
    public static StorageProfile DetectDocument(
        AndroidUri documentUri,
        AndroidUri? treeUri,
        string? documentId)
    {
        AndroidUri authorityUri = treeUri ?? documentUri;
        string authority = authorityUri.Authority ?? string.Empty;
        documentId ??= AndroidStorageSupport.GetDocumentId(documentUri);

        if (string.Equals(authority, ExternalStorageAuthority, StringComparison.Ordinal))
        {
            string? treeDocumentId = treeUri != null
                ? AndroidStorageSupport.GetTreeDocumentId(treeUri, requireTree: false)
                : documentId;
            return DetectExternalVolume(VolumeId(treeDocumentId ?? documentId));
        }

        if (string.Equals(authority, DownloadsAuthority, StringComparison.Ordinal) ||
            string.Equals(authority, MediaAuthority, StringComparison.Ordinal) ||
            string.Equals(authority, MediaStoreAuthority, StringComparison.Ordinal))
        {
            return StorageProfile.LocalFast;
        }

        if (string.Equals(authority, GooglePhotosAuthority, StringComparison.Ordinal))
            return StorageProfile.NetworkFile;

        return ProviderUsesNetwork(authority) ? StorageProfile.NetworkFile : StorageProfile.RemovableUsb;
    }

    private static StorageProfile DetectExternalVolume(string? volumeId)
    {
        if (string.IsNullOrEmpty(volumeId) ||
            string.Equals(volumeId, "primary", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(volumeId, "emulated", StringComparison.OrdinalIgnoreCase))
        {
            return StorageProfile.LocalFast;
        }

        var context = Application.Context;
        if (context?.GetSystemService(Context.StorageService) is StorageManager storageManager)
        {
            string wanted = NormalizeUuid(volumeId);
            foreach (var volume in storageManager.StorageVolumes)
            {
                if (volume.Uuid is not { } uuid || !string.Equals(NormalizeUuid(uuid), wanted, StringComparison.OrdinalIgnoreCase))
                    continue;
                return volume.IsPrimary || !volume.IsRemovable
                    ? StorageProfile.LocalFast
                    : StorageProfile.RemovableUsb;
            }
        }

        return StorageProfile.RemovableUsb;
    }

    private static string? VolumeId(string? documentId)
    {
        if (string.IsNullOrEmpty(documentId)) return null;
        int colon = documentId.IndexOf(':');
        return colon > 0 ? documentId[..colon] : documentId;
    }

    private static string NormalizeUuid(string value) => value.Replace("-", string.Empty, StringComparison.Ordinal);

    private static bool ProviderUsesNetwork(string authority)
    {
        if (string.IsNullOrEmpty(authority)) return false;
        try
        {
            var context = Application.Context;
            var packageManager = context?.PackageManager;
            if (packageManager == null) return false;
            var provider = packageManager.ResolveContentProvider(authority, PackageInfoFlags.MatchAll);
            string? packageName = provider?.PackageName;
            return !string.IsNullOrEmpty(packageName) &&
                   packageManager.CheckPermission(InternetPermission, packageName) == Permission.Granted;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsUnderAny(string path, params string?[] roots)
    {
        foreach (string? root in roots)
        {
            if (IsUnder(path, root)) return true;
        }

        return false;
    }

    private static bool IsUnder(string path, string? root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, StringComparison.Ordinal) ||
               string.Equals(path, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);
    }
}
