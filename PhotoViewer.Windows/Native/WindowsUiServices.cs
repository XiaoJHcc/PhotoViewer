using System;
using System.IO;
using System.Reactive.Concurrency;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using Windows.Storage.Pickers;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Windows.Native;

/// <summary>
/// 把 .NET 的 async/await 续体排到 WinUI 的 DispatcherQueue 上。
/// WinUI 3 没有 .NET 调度器,因此必须自己安装这个上下文,否则 await 之后的代码会跑到线程池上。
/// </summary>
internal sealed class WindowsSynchronizationContext : SynchronizationContext
{
    private readonly DispatcherQueue _queue;

    /// <summary>
    /// 创建同步上下文。
    /// </summary>
    /// <param name="queue">UI 线程的 DispatcherQueue</param>
    public WindowsSynchronizationContext(DispatcherQueue queue) => _queue = queue;

    /// <inheritdoc/>
    public override void Post(SendOrPostCallback d, object? state)
    {
        if (!_queue.TryEnqueue(() => d(state)))
        {
            throw new InvalidOperationException("DispatcherQueue 已关闭,无法投递续体。");
        }
    }

    /// <inheritdoc/>
    public override void Send(SendOrPostCallback d, object? state)
    {
        if (_queue.HasThreadAccess)
        {
            d(state);
            return;
        }

        using var completed = new ManualResetEventSlim(false);
        Exception? failure = null;
        if (!_queue.TryEnqueue(() =>
            {
                try
                {
                    d(state);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    completed.Set();
                }
            }))
        {
            throw new InvalidOperationException("DispatcherQueue 已关闭,无法同步调用。");
        }

        completed.Wait();
        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <inheritdoc/>
    public override SynchronizationContext CreateCopy() => new WindowsSynchronizationContext(_queue);
}

/// <summary>
/// <see cref="IUiDispatcher"/> 的 Windows 实现:唯一跨线程入口。
/// </summary>
internal sealed class WindowsUiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue;

    /// <summary>
    /// 创建调度器。
    /// </summary>
    /// <param name="queue">UI 线程的 DispatcherQueue</param>
    public WindowsUiDispatcher(DispatcherQueue queue)
    {
        _queue = queue;
        MainThreadScheduler = new SynchronizationContextScheduler(new WindowsSynchronizationContext(queue));
    }

    /// <inheritdoc/>
    public IScheduler MainThreadScheduler { get; }

    /// <inheritdoc/>
    public bool CheckAccess() => _queue.HasThreadAccess;

    /// <inheritdoc/>
    public void Post(Action action, UiPriority priority = UiPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!_queue.TryEnqueue(ToQueuePriority(priority), () => action()))
        {
            throw new InvalidOperationException("DispatcherQueue 已关闭,无法投递工作项。");
        }
    }

    /// <inheritdoc/>
    public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(() =>
        {
            action();
            return true;
        }, priority);
    }

    /// <inheritdoc/>
    public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (_queue.HasThreadAccess && priority == UiPriority.Normal)
        {
            return Task.FromResult(func());
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(ToQueuePriority(priority), () =>
            {
                try
                {
                    completion.SetResult(func());
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }))
        {
            completion.SetException(new InvalidOperationException("DispatcherQueue 已关闭,无法投递工作项。"));
        }

        return completion.Task;
    }

    /// <summary>将共享调度优先级转换为 WinUI 队列优先级，未知值显式报错。</summary>
    /// <param name="priority">共享调度优先级。</param>
    /// <returns>WinUI 队列优先级。</returns>
    private static DispatcherQueuePriority ToQueuePriority(UiPriority priority) => priority switch
    {
        UiPriority.Normal => DispatcherQueuePriority.Normal,
        UiPriority.Background => DispatcherQueuePriority.Low,
        _ => throw new ArgumentOutOfRangeException(nameof(priority)),
    };
}

/// <summary>
/// 原生文件/文件夹选择器:WinRT 选择器在非打包应用里必须先绑定窗口句柄。
/// </summary>
internal sealed class WindowsFilePicker : IFilePickerService
{
    /// <summary>通用图片项展开用的扩展名(Windows 选择器只接受显式扩展名)。</summary>
    private static readonly string[] GenericImageExtensions =
    {
        ".jpg", ".jpeg", ".png", ".heic", ".heif", ".hif", ".avif",
        ".tif", ".tiff", ".webp", ".bmp", ".gif", ".arw", ".cr2", ".cr3",
        ".nef", ".nrw", ".raf", ".rw2", ".orf", ".dng", ".pef", ".srw",
    };

    private readonly Func<IntPtr> _windowHandleProvider;

    /// <summary>
    /// 创建选择器。
    /// </summary>
    /// <param name="windowHandleProvider">返回主窗口句柄;选择器必须绑定它才能在前台弹出</param>
    public WindowsFilePicker(Func<IntPtr> windowHandleProvider) => _windowHandleProvider = windowHandleProvider;

    /// <inheritdoc/>
    public async Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (var filter in filters)
        {
            foreach (var extension in ResolveExtensions(filter))
            {
                picker.FileTypeFilter.Add(extension);
            }
        }

        if (picker.FileTypeFilter.Count == 0)
        {
            foreach (var extension in GenericImageExtensions)
            {
                picker.FileTypeFilter.Add(extension);
            }
        }

        WinRT.Interop.InitializeWithWindow.Initialize(picker, _windowHandleProvider());
        var file = await picker.PickSingleFileAsync();
        return file == null ? null : new LocalFileRef(file.Path);
    }

    /// <inheritdoc/>
    public async Task<IFolderRef?> PickFolderAsync(string title)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _windowHandleProvider());
        var folder = await picker.PickSingleFolderAsync();
        return folder == null ? null : new LocalFolderRef(folder.Path);
    }

    /// <summary>
    /// 把共享层的过滤器转成 Windows 选择器要求的显式扩展名(形如 ".jpg")。
    /// 共享层给的是 glob(`*.jpg`)或裸扩展名,WinRT 的 <c>FileTypeFilter</c> 只接受前导点的形式,
    /// 直接塞 `*.jpg` 会抛 <c>ArgumentException</c>(实测:文件选择器静默打不开)。
    /// </summary>
    /// <param name="filter">共享层过滤器</param>
    /// <returns>扩展名集合(形如 ".jpg")</returns>
    private static IEnumerable<string> ResolveExtensions(FilePickFilter filter)
    {
        if (filter.IsGenericImage)
        {
            return GenericImageExtensions;
        }

        var extensions = new List<string>(filter.Extensions.Count);
        foreach (var pattern in filter.Extensions)
        {
            extensions.Add(NormalizeExtension(pattern));
        }

        return extensions;
    }

    /// <summary>把单个过滤器模式规范化成 ".扩展名";非法模式直接抛异常,不静默丢项。</summary>
    /// <param name="pattern">过滤器模式(如 "*.jpg"、".jpg"、"jpg")</param>
    /// <returns>规范化后的扩展名</returns>
    private static string NormalizeExtension(string? pattern)
    {
        var value = pattern?.Trim() ?? string.Empty;
        var separator = value.LastIndexOf('.');
        if (separator < 0 || separator == value.Length - 1)
        {
            throw new InvalidOperationException($"文件选择器过滤器「{pattern}」缺少扩展名,无法转成 Windows 选择器形式。");
        }

        var extension = value[separator..];
        if (extension.Contains('*') || extension.Contains('?'))
        {
            throw new InvalidOperationException($"文件选择器过滤器「{pattern}」含通配符,Windows 选择器只接受具体扩展名。");
        }

        return extension;
    }
}

/// <summary>
/// 原生壳的资源读取：将共享逻辑资源标识映射到 Windows 头工程的清单资源。
/// 不依赖运行目录、松散文件或单文件发布的解压位置。
/// </summary>
internal sealed class WindowsAppResources : IAppResourceProvider
{
    /// <summary>模型资产在共享工程中的逻辑目录。</summary>
    private const string ModelLogicalDirectory = "models/";

    /// <summary>模型资产在本头工程的清单资源前缀：csproj 以 <c>Assets/Models/</c> 打包。</summary>
    private const string ModelResourcePrefix = "PhotoViewer.Windows.NativeAssets.Assets.Models.";

    /// <inheritdoc/>
    public Stream? OpenAsset(string logicalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(logicalPath);
        string relative = logicalPath.Replace('\\', '/').TrimStart('/');
        if (!relative.StartsWith(ModelLogicalDirectory, StringComparison.Ordinal))
        {
            NativeStartupLog.Write($"[资源] 不支持的应用资源标识:{logicalPath}");
            return null;
        }

        var resourceName = ModelResourcePrefix + relative[ModelLogicalDirectory.Length..].Replace('/', '.');
        var stream = typeof(WindowsAppResources).Assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            NativeStartupLog.Write($"[资源] 缺少清单资源 {resourceName}");
        }

        return stream;
    }
}
