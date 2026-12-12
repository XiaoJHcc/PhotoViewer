using System.Runtime.InteropServices;
using System.Text;
using Foundation;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Apple;

/// <summary>
/// 按卷属性把本地绝对路径归类为存储画像：网络卷（SMB/AFP/NFS/WebDAV 等）→ 网络文件，
/// 可移除外置卷 → USB 档，其余本机卷 → 本地高速档。Mac 与 iOS 共用同一套卷探测，
/// 启动期由各自壳注入 <see cref="PhotoViewer.Core.Storage.IO.LocalStorageProfile.Configure"/>，每个存储引用只探测一次。
/// </summary>
internal static class AppleStorageProfileProbe
{
    /// <summary><c>sys/mount.h</c> 的 <c>MNT_LOCAL</c>。</summary>
    private const uint MntLocal = 0x0000_1000;

    private static readonly HashSet<string> NetworkFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "smbfs",
        "afpfs",
        "nfs",
        "webdav",
        "cifs",
    };

    /// <summary>按本地路径探测存储画像；路径无效或卷信息不可读时按本地高速处理。</summary>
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

        NSUrl? url = null;
        try
        {
            url = NSUrl.FromFilename(fullPath);
        }
        catch (Exception)
        {
            // 卷属性查询失败时仍可依据 statfs 判断网络卷。
        }

        try
        {
            return Classify(url, fullPath);
        }
        finally
        {
            url?.Dispose();
        }
    }

    /// <summary>
    /// 用系统交回的原 URL 探测画像：安全作用域内解析外部目标时优先用这个重载，
    /// 因为离开作用域后路径上的 <see cref="NSUrl"/> 卷属性查询可能被系统拒绝。
    /// </summary>
    public static StorageProfile Detect(NSUrl url, string path) => Classify(url, path);

    private static StorageProfile Classify(NSUrl? url, string path)
    {
        if (TryStatFs(path, out uint flags, out string fileSystemName) &&
            (NetworkFileSystems.Contains(fileSystemName) || (flags & MntLocal) == 0))
        {
            return StorageProfile.NetworkFile;
        }

        if (TryGetBoolean(url, NSUrl.VolumeIsLocalKey) == false) return StorageProfile.NetworkFile;
        if (TryGetBoolean(url, NSUrl.VolumeIsRemovableKey) == true) return StorageProfile.RemovableUsb;
        if (TryGetBoolean(url, NSUrl.VolumeIsInternalKey) == false) return StorageProfile.RemovableUsb;
        return StorageProfile.LocalFast;
    }

    private static bool? TryGetBoolean(NSUrl? url, NSString key)
    {
        if (url == null) return null;
        try
        {
            return url.TryGetResource(key, out var value) && value is NSNumber number
                ? number.BoolValue
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryStatFs(string path, out uint flags, out string fileSystemName)
    {
        flags = 0;
        fileSystemName = string.Empty;
        StatFsBuffer buffer;
        var candidate = path;
        while (true)
        {
            if (StatFs(candidate, out buffer) == 0) break;
            var parent = Path.GetDirectoryName(candidate);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, candidate, StringComparison.Ordinal)) return false;
            candidate = parent;
        }

        flags = buffer.Flags;
        unsafe
        {
            byte* name = buffer.FileSystemName;
            var span = new ReadOnlySpan<byte>(name, 16);
            int length = span.IndexOf((byte)0);
            if (length < 0) length = span.Length;
            fileSystemName = Encoding.UTF8.GetString(span[..length]);
        }

        return true;
    }

    /// <summary>Darwin <c>statfs</c> 缓冲；字段顺序与 <c>sys/mount.h</c> 一致（2168 字节）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct StatFsBuffer
    {
        public uint BlockSize;
        public int IoSize;
        public ulong Blocks;
        public ulong FreeBlocks;
        public ulong AvailableBlocks;
        public ulong Files;
        public ulong FreeFiles;
        public int FileSystemId0;
        public int FileSystemId1;
        public uint Owner;
        public uint FileSystemType;
        public uint Flags;
        public uint SubType;
        public unsafe fixed byte FileSystemName[16];
        public unsafe fixed byte MountPoint[1024];
        public unsafe fixed byte MountFrom[1024];
        public uint FlagsExtended;
        public unsafe fixed uint Reserved[7];
    }

    private static int StatFs(string path, out StatFsBuffer buffer)
        => RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? statfs64(path, out buffer)
            : statfs(path, out buffer);

    [DllImport("libc", SetLastError = true, EntryPoint = "statfs")]
    private static extern int statfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out StatFsBuffer buffer);

    [DllImport("libc", SetLastError = true, EntryPoint = "statfs$INODE64")]
    private static extern int statfs64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out StatFsBuffer buffer);
}
