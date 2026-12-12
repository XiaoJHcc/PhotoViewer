using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PhotoViewer.Core.Storage;

[assembly: InternalsVisibleTo("PhotoViewer.iOS")]

namespace PhotoViewer.Core.Storage.IO;

/// <summary>
/// 本地路径的存储身份规范化：身份取文件系统认得的实际拼写，<see cref="IStorageItemRef.Path"/> 仍是调用方给的地址。
/// <para>Windows 只做大小写归一（NTFS 默认不区分大小写）；macOS 用 <c>realpath(3)</c> 取实际路径，
/// 所以在默认的不区分大小写卷上 <c>a.jpg</c> / <c>A.JPG</c> 指向同一身份，
/// 而在区分大小写卷上两个各自存在的文件仍是两个身份。</para>
/// <para>iOS 由平台引用工厂在安全作用域内调用同一解析入口并固化结果；普通词法构造不自行探测，
/// 因而外部目标不会因授权是否生效而得到不同身份。</para>
/// <para>探测只在建立引用时发生一次，<see cref="IStorageItemRef.StorageId"/> 读取不再访问文件系统。</para>
/// </summary>
public static class LocalStorageIdentity
{
    private const string FileScheme = "file";

    // macOS 的 PATH_MAX；realpath(3) 需要能容纳整条路径的输出缓冲。
    private const int MaxPathLength = 1024;

    private static bool s_pathProbeAvailable = true;

    /// <summary>
    /// 本地路径身份：绝对化后再取文件系统认得的拼写，
    /// macOS 上不区分大小写卷的 <c>a.jpg</c> / <c>A.JPG</c> 因此是同一身份。
    /// 路径不存在或最终项是符号链接时只规范父目录，最终项保留调用方拼写。
    /// </summary>
    /// <param name="path">本地路径。</param>
    /// <returns>本地存储身份。</returns>
    public static StorageItemId FromLocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ToId(NormalizeFullPath(Path.GetFullPath(path)));
    }

    /// <summary>使用调用方已在所需访问作用域内解析的绝对路径建立身份。</summary>
    /// <param name="path">已解析的绝对路径。</param>
    /// <returns>本地存储身份。</returns>
    public static StorageItemId FromResolvedLocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ToId(Path.GetFullPath(path));
    }

    /// <summary>目录枚举时由父目录规范前缀与磁盘名拼出子项身份，避免逐项路径探测。</summary>
    /// <param name="canonicalDirectory">父目录的规范身份路径。</param>
    /// <param name="name">枚举到的子项名称。</param>
    /// <returns>子项本地存储身份。</returns>
    public static StorageItemId FromLocalChildPath(string canonicalDirectory, string name)
        => ToId(CreateChildPath(canonicalDirectory, name));

    /// <summary>本地 <c>file:</c> URI 按本地身份规范化；其他协议保持 <see cref="StorageItemId.FromUri"/> 的绝对 URI 身份。</summary>
    /// <param name="uri">存储项地址。</param>
    /// <returns>存储身份。</returns>
    public static StorageItemId FromUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsFile ? FromLocalPath(uri.LocalPath) : StorageItemId.FromUri(uri);
    }

    private static StorageItemId ToId(string path) => StorageItemId.FromProvider(FileScheme, path);

    /// <summary>绝对路径的身份拼写：Windows 大写，macOS 取文件系统实际拼写，其余平台原样。</summary>
    private static string NormalizeFullPath(string fullPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return fullPath.ToUpperInvariant();
        }

        if (!OperatingSystem.IsMacOS())
        {
            return fullPath;
        }

        return ResolvePathForIdentity(fullPath);
    }

    /// <summary>
    /// 目录枚举用的身份前缀：macOS 取目录自身完全解析后的实际拼写（一次），
    /// 之后子项直接拼接，不再逐项 <c>realpath(3)</c>。其余平台返回绝对路径。
    /// </summary>
    internal static string ResolveDirectoryForIdentity(string fullPath)
    {
        if (!OperatingSystem.IsMacOS() || !s_pathProbeAvailable) return fullPath;

        try
        {
            return TryRealPath(fullPath, out var canonical) ? canonical : fullPath;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            s_pathProbeAvailable = false;
            return fullPath;
        }
        catch (Exception)
        {
            return fullPath;
        }
    }

    /// <summary>由父目录规范身份前缀与枚举到的磁盘名拼出子项身份路径。</summary>
    private static string CreateChildPath(string canonicalDirectory, string name)
    {
        var combined = Path.Combine(canonicalDirectory, name);
        return OperatingSystem.IsWindows() ? combined.ToUpperInvariant() : combined;
    }

    /// <summary>
    /// 取文件系统实际拼写的绝对路径；无法判定时退回给定路径，绝不让身份查询失败影响调用方。
    /// iOS 调用方必须在目标所需的安全作用域内调用，并缓存结果作为身份。
    /// </summary>
    /// <param name="fullPath">绝对路径。</param>
    /// <returns>文件系统认得的路径，或原路径。</returns>
    internal static string ResolvePathForIdentity(string fullPath)
    {
        if (!s_pathProbeAvailable)
        {
            return fullPath;
        }

        try
        {
            // realpath 会一并解出最终项的符号链接；链接本身要保持自身身份，所以最终项是链接时只规范父目录。
            if (!IsSymbolicLink(fullPath) && TryRealPath(fullPath, out var canonical))
            {
                return canonical;
            }

            // 最终项是符号链接或尚不存在：只规范父目录，最终项保留调用方拼写。
            // 这样既不把链接身份并到目标上，也不把尚未创建的文件当成同目录里另一个大小写写法不同的文件。
            if (Path.GetDirectoryName(fullPath) is not { } parent ||
                !TryRealPath(parent, out var canonicalParent))
            {
                return fullPath;
            }

            var name = Path.GetFileName(fullPath);
            return name.Length == 0 ? canonicalParent : Path.Combine(canonicalParent, name);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 平台没有可用的路径探测面时退回词法路径，身份仍然稳定。
            s_pathProbeAvailable = false;
            return fullPath;
        }
        catch (Exception)
        {
            // 身份只是比较用的键：任何探测异常都不该让引用构造失败。
            return fullPath;
        }
    }

    /// <summary>最终项本身是符号链接（含悬空链接）；父目录里的链接不在此判定。</summary>
    /// <param name="path">绝对路径。</param>
    /// <returns>最终项是符号链接时返回 true。</returns>
    private static bool IsSymbolicLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget != null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryRealPath(string path, out string canonical)
    {
        canonical = string.Empty;
        var buffer = Marshal.AllocHGlobal(MaxPathLength);
        try
        {
            Marshal.Copy(new byte[MaxPathLength], 0, buffer, MaxPathLength);
            if (RealPath(path, buffer) == IntPtr.Zero)
            {
                return false;
            }

            var resolved = Marshal.PtrToStringUTF8(buffer);
            if (string.IsNullOrEmpty(resolved) || !Path.IsPathFullyQualified(resolved))
            {
                return false;
            }

            canonical = resolved;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr resolvedPath);
}
