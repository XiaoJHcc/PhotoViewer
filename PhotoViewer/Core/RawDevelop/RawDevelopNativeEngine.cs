using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// 基于 <c>libpvrawdevelop</c> 窄 C ABI 的生产引擎实现。库路径经 B0 <see cref="NativeLibraryResolver.RegisterPath"/>
/// 统一登记到共享程序集解析器；按 <c>NativeLibrary.Load</c> 返回句柄判同库（同句柄幂等，不同句柄抛 <see cref="InvalidOperationException"/>），与 <c>pvhevc</c> 等其它原生库登记共存。
/// </summary>
/// <remarks>
/// <para>所有方法同步执行底层原生调用，调用方必须在自己的后台 worker 线程调用 <see cref="OpenPhoto"/> 及返回会话的全部方法。</para>
/// <para>原生库模块句柄由 <see cref="NativeLibraryResolver"/> 进程级常驻持有（native 会话句柄销毁由各 <see cref="IRawDevelopEnginePhoto.Dispose"/> 负责）。</para>
/// </remarks>
public sealed class RawDevelopNativeEngine : IRawDevelopEngine
{
    public RawDevelopNativeEngine(string libraryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        string fullPath = Path.GetFullPath(libraryPath);
        NativeLibraryResolver.RegisterPath(PvNative.LibraryName, fullPath);
        LibraryPath = fullPath;
    }

    public string LibraryPath { get; }

    public IRawDevelopEnginePhoto OpenPhoto(
        string engineLocalPath,
        string? dataDirectory,
        bool useGpu,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineLocalPath);
        NativeLibraryResolver.RegisterPath(PvNative.LibraryName, LibraryPath);
        return RawDevelopNativePhoto.Open(engineLocalPath, dataDirectory, useGpu, cancellationToken);
    }
}
