using System.Reflection;
using System.Runtime.InteropServices;

namespace PhotoViewer.Core.Platform;

/// <summary>
/// 共享程序集原生库导入解析器：在所在程序集上只安装一次 <see cref="NativeLibrary.SetDllImportResolver"/>，
/// 按库名（<see cref="StringComparer.OrdinalIgnoreCase"/>）把多个原生模块的路径或加载器汇入同一回调。
/// </summary>
/// <remarks>
/// <para><see cref="RegisterPath(string, string)"/> 以 <see cref="NativeLibrary.Load(string)"/> 返回的模块句柄判定同一库：同句柄（含符号链接别名、大小写不同路径指向同一库）幂等复用；不同句柄或路径 vs 加载器跨类型登记明确抛 <see cref="InvalidOperationException"/>。</para>
/// <para>加载器方式按委托相等幂等，同名不同委托抛 <see cref="InvalidOperationException"/>。解析器只处理已登记的库名；未知名称或加载器返回 <see cref="IntPtr.Zero"/> 时返回 <see cref="IntPtr.Zero"/>，交回运行时默认 DllImport 探测。</para>
/// <para><see cref="RegisterPath(string, string)"/> 首次登记的模块句柄随进程常驻持有，不在会话释放时卸载。</para>
/// </remarks>
public static class NativeLibraryResolver
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LibraryRegistration> Registrations = new(StringComparer.OrdinalIgnoreCase);
    private static bool s_resolverInstalled;

    public static void RegisterPath(string name, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Native library file was not found.", fullPath);

        lock (Gate)
        {
            LibraryRegistration? existing = null;
            if (Registrations.TryGetValue(name, out existing) &&
                existing.FullPath is not null &&
                string.Equals(existing.FullPath, fullPath, StringComparison.Ordinal))
            {
                return;
            }

            IntPtr handle = NativeLibrary.Load(fullPath);
            bool keepHandle = false;
            try
            {
                if (existing is not null)
                {
                    if (existing.Loader is null && existing.Handle != IntPtr.Zero && existing.Handle == handle)
                        return;

                    throw new InvalidOperationException(
                        $"Native library '{name}' is already registered with a different module handle or loader; refusing path '{fullPath}'.");
                }

                EnsureResolverInstalled();
                Registrations.Add(name, new LibraryRegistration(fullPath, null, handle));
                keepHandle = true;
            }
            finally
            {
                if (!keepHandle) NativeLibrary.Free(handle);
            }
        }
    }

    public static void RegisterLoader(string name, Func<IntPtr> loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(loader);

        lock (Gate)
        {
            if (Registrations.TryGetValue(name, out LibraryRegistration? existing))
            {
                if (existing.Loader is not null && existing.Loader == loader)
                    return;

                throw new InvalidOperationException(
                    $"Native library '{name}' is already registered with a different path or loader.");
            }

            EnsureResolverInstalled();
            Registrations.Add(name, new LibraryRegistration(null, loader, IntPtr.Zero));
        }
    }

    private static void EnsureResolverInstalled()
    {
        if (s_resolverInstalled) return;
        NativeLibrary.SetDllImportResolver(typeof(NativeLibraryResolver).Assembly, ResolveLibrary);
        s_resolverInstalled = true;
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        _ = assembly;
        _ = searchPath;

        LibraryRegistration? registration;
        lock (Gate)
        {
            _ = Registrations.TryGetValue(libraryName, out registration);
        }

        if (registration is null) return IntPtr.Zero;
        return registration.Loader is not null ? registration.Loader() : registration.Handle;
    }

    private sealed record LibraryRegistration(string? FullPath, Func<IntPtr>? Loader, IntPtr Handle);
}
