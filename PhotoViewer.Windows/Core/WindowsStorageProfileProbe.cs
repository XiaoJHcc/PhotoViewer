using System;
using System.IO;
using System.Runtime.InteropServices;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// Windows 卷画像探测：UNC 共享与映射网络盘归入网络文件档；
/// 可移动盘及 USB 总线外置固定盘归入可移除卷档，其余本地固定盘为本地高速档。
/// 启动期注入 <see cref="PhotoViewer.Core.Storage.IO.LocalStorageProfile.Configure"/>，每个存储引用只探测一次。
/// </summary>
internal static class WindowsStorageProfileProbe
{
    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;
    private const uint DriveRemote = 4;

    private const uint IoctlStorageQueryProperty = 0x002D_1400;
    private const uint StorageDeviceProperty = 0;
    private const uint PropertyStandardQuery = 0;
    private const uint BusTypeUsb = 7;

    private const uint FileShareRead = 0x0000_0001;
    private const uint FileShareWrite = 0x0000_0002;
    private const uint OpenExisting = 3;

    /// <summary>按本地路径探测存储画像；无法识别时按本地高速处理。</summary>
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

        string normalized = StripExtendedPrefix(fullPath);
        if (IsUncPath(normalized)) return StorageProfile.NetworkFile;

        string? root = Path.GetPathRoot(normalized);
        if (root == null || root.Length < 2 || root[1] != ':') return StorageProfile.LocalFast;

        uint driveType = GetDriveTypeW(root);
        return driveType switch
        {
            DriveRemote => StorageProfile.NetworkFile,
            DriveRemovable => StorageProfile.RemovableUsb,
            DriveFixed when IsUsbBus(root) => StorageProfile.RemovableUsb,
            _ => StorageProfile.LocalFast,
        };
    }

    private static string StripExtendedPrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[uncPrefix.Length..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal);

    private static bool IsUsbBus(string root)
    {
        IntPtr handle = CreateFileW(
            @"\\.\" + root[0] + ":",
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;

        try
        {
            var query = new byte[12];
            BitConverter.GetBytes(StorageDeviceProperty).CopyTo(query, 0);
            BitConverter.GetBytes(PropertyStandardQuery).CopyTo(query, 4);
            var descriptor = new byte[1024];
            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length,
                    descriptor, descriptor.Length, out int returned, IntPtr.Zero) ||
                returned < 32)
            {
                return false;
            }

            return BitConverter.ToUInt32(descriptor, 28) == BusTypeUsb;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDriveTypeW(string rootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr device,
        uint controlCode,
        byte[] inBuffer,
        int inBufferSize,
        byte[] outBuffer,
        int outBufferSize,
        out int bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
