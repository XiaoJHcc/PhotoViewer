using System.Reactive.Concurrency;
using Foundation;
using PhotoViewer.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.iOS.Core;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.ViewModels.Tools;
using UIKit;
using UniformTypeIdentifiers;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// UIKit 主线程调度器，供共享 Core/ReactiveUI 使用。
/// </summary>
public sealed class iOSUiDispatcher : IUiDispatcher
{
    private readonly SynchronizationContext _context = new iOSSynchronizationContext();

    /// <summary>建立可供 Rx 使用的主线程调度器。</summary>
    public iOSUiDispatcher() { MainThreadScheduler = new SynchronizationContextScheduler(_context); }

    /// <summary>主线程 Rx 调度器。</summary>
    public IScheduler MainThreadScheduler { get; }

    /// <summary>判断 UIKit 主线程。</summary>
    public bool CheckAccess() => NSThread.IsMain;

    /// <summary>投递主线程操作；后台回调同样异步进入队列，不阻塞调用线程。</summary>
    /// <param name="action">要执行的操作。</param>
    /// <param name="priority">调度优先级（与 Mac 原生壳同口径：均投递到主队列，不做优先级分层）。</param>
    public void Post(Action action, UiPriority priority = UiPriority.Normal) => NSRunLoop.Main.BeginInvokeOnMainThread(action);

    /// <summary>等待主线程操作完成并传播异常。</summary>
    /// <param name="action">要执行的操作。</param>
    /// <param name="priority">调度优先级。</param>
    public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) => InvokeAsync(() => { action(); return true; }, priority);

    /// <summary>等待主线程函数并返回结果。</summary>
    /// <typeparam name="T">返回值类型。</typeparam>
    /// <param name="func">要执行的函数。</param>
    /// <param name="priority">调度优先级。</param>
    public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
    {
        if (CheckAccess()) return Task.FromResult(func());
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => { try { completion.SetResult(func()); } catch (Exception exception) { completion.SetException(exception); } }, priority);
        return completion.Task;
    }

    /// <summary>在创建 VM 前安装 .NET 原生主线程上下文。</summary>
    public void InstallSynchronizationContext() => SynchronizationContext.SetSynchronizationContext(_context);

    /// <summary>将 .NET 异步续体封送到 UIKit 主队列。</summary>
    private sealed class iOSSynchronizationContext : SynchronizationContext
    {
        /// <summary>异步投递 .NET 回调。</summary>
        /// <param name="callback">回调委托。</param>
        /// <param name="state">回调状态。</param>
        public override void Post(SendOrPostCallback callback, object? state) => NSRunLoop.Main.BeginInvokeOnMainThread(() => callback(state));

        /// <summary>同步封送回调，主线程直接执行，避免主队列同步等待自锁。</summary>
        /// <param name="callback">回调委托。</param>
        /// <param name="state">回调状态。</param>
        public override void Send(SendOrPostCallback callback, object? state)
        {
            if (NSThread.IsMain) callback(state);
            else CoreFoundation.DispatchQueue.MainQueue.DispatchSync(() => callback(state));
        }

        /// <summary>创建同一平台语义的上下文副本。</summary>
        public override SynchronizationContext CreateCopy() => new iOSSynchronizationContext();
    }
}

/// <summary>
/// 原生文件/目录选择器。
/// 移动端主路径是选文件夹（<c>FolderViewModel.OpenFilePickerAsync</c>），
/// 单文件选择保留同一实现口径供共享接口使用。
/// </summary>
public sealed class iOSFilePicker : IFilePickerService
{
    /// <summary>文件选择器诊断日志通道。</summary>
    private static readonly ILogger Logger = AppLog.For<iOSFilePicker>();

    /// <summary>选择器的委托必须由本类持有：UIKit 的 delegate 是弱引用，只挂在选择器上会被回收。</summary>
    private PickerDelegate? _activeDelegate;

    /// <summary>触屏端主入口是选文件夹（与 Mac 的桌面选择器区分，不按操作系统判断）。</summary>
    public bool PreferFolderPicker => true;

    /// <summary>弹出文档选择器选择一个目录；系统交回的原 URL 随引用保留，安全作用域由打开会话的存储租约按次获取。</summary>
    /// <param name="title">标题（iOS 文档选择器不展示自定义标题）。</param>
    /// <returns>用户选择的文件夹；取消或宿主不可用时返回 null。</returns>
    public async Task<IFolderRef?> PickFolderAsync(string title)
    {
        var url = await PickUrlAsync([UTTypes.Folder]);
        return iOSStorageRefs.CreateFolderRef(url);
    }

    /// <summary>弹出文档选择器选择单个图片文件；格式合法性仍由共享 FolderVM 按配置校验。</summary>
    /// <param name="title">标题（iOS 文档选择器不展示自定义标题）。</param>
    /// <param name="filters">类型过滤项。</param>
    /// <returns>用户选择的文件；取消或宿主不可用时返回 null。</returns>
    public async Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters)
    {
        var url = await PickUrlAsync(BuildContentTypes(filters));
        return iOSStorageRefs.CreateFileRef(url);
    }

    /// <summary>把共享过滤项换算成系统类型（无扩展名可换算时退回图片类型）。</summary>
    /// <param name="filters">共享层过滤项。</param>
    /// <returns>去重后的系统类型数组。</returns>
    private static UTType[] BuildContentTypes(IReadOnlyList<FilePickFilter> filters)
    {
        var types = new List<UTType>();
        foreach (var filter in filters)
        {
            if (filter.IsGenericImage)
            {
                types.Add(UTTypes.Image);
                continue;
            }

            foreach (var extension in filter.Extensions)
            {
                if (UTType.CreateFromExtension(extension.TrimStart('*', '.')) is { } type && !types.Contains(type))
                {
                    types.Add(type);
                }
            }
        }

        return types.Count > 0 ? types.ToArray() : [UTTypes.Image];
    }

    /// <summary>弹出文档选择器并等待选择结果。</summary>
    /// <param name="contentTypes">可选类型。</param>
    /// <returns>选中的 URL；取消或宿主不可用时返回 null。</returns>
    private Task<NSUrl?> PickUrlAsync(UTType[] contentTypes)
    {
        var completion = new TaskCompletionSource<NSUrl?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (iOSViewControllerLocator.GetTopMostViewController() is not { } host)
        {
            Logger.LogDebug("文档选择器无可展示宿主，已取消");
            completion.SetResult(null);
            return completion.Task;
        }

        var picker = new UIDocumentPickerViewController(contentTypes, asCopy: false);
        picker.AllowsMultipleSelection = false;
        var pickerDelegate = new PickerDelegate(url =>
        {
            _activeDelegate = null;
            completion.SetResult(url);
        });
        _activeDelegate = pickerDelegate;
        picker.Delegate = pickerDelegate;
        host.PresentViewController(picker, true, null);
        return completion.Task;
    }

    /// <summary>文档选择器回调；只把 URL 交回调用方，访问授权由打开会话的存储租约负责。</summary>
    private sealed class PickerDelegate(Action<NSUrl?> completed) : UIDocumentPickerDelegate
    {
        /// <summary>选择完成后回调（多选选择器返回首个 URL，本类只允许单选）。</summary>
        /// <param name="controller">选择器。</param>
        /// <param name="urls">选中的 URL 集合。</param>
        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls)
            => completed(urls.FirstOrDefault());

        /// <summary>用户取消选择。</summary>
        /// <param name="controller">选择器。</param>
        public override void WasCancelled(UIDocumentPickerViewController controller) => completed(null);
    }
}

/// <summary>
/// 原生壳打包资源读取：从 app bundle 读模型等资源。
/// 模型按 BundleResource 拷入 bundle（与 Mac 同口径）。
/// </summary>
public sealed class iOSAppResources : IAppResourceProvider
{
    /// <summary>模型资产在共享工程中的逻辑目录。</summary>
    private const string ModelLogicalDirectory = "models/";

    /// <summary>模型资产在 app bundle 内的相对路径：csproj 以 <c>Assets/Models/</c> 拷入 bundle。</summary>
    private const string ModelBundleDirectory = "Assets/Models/";

    /// <summary>读取 app bundle 内资源，缺失由共享模型资源服务报告。</summary>
    /// <param name="logicalPath">平台中立逻辑资源标识（如 <c>models/dinov3_vits16.onnx</c>）。</param>
    /// <returns>资源流；不存在返回 null。</returns>
    public Stream? OpenAsset(string logicalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(logicalPath);
        if (NSBundle.MainBundle.ResourcePath is not { } resourcePath) return null;
        if (!TryResolveBundlePath(logicalPath, out string relative)) return null;
        string path = System.IO.Path.Combine(resourcePath, relative);
        return File.Exists(path) ? File.OpenRead(path) : null;
    }

    /// <summary>把逻辑资源标识解析为 bundle 内相对路径；不支持的逻辑目录返回 false。</summary>
    private static bool TryResolveBundlePath(string logicalPath, out string relative)
    {
        relative = logicalPath.Replace('\\', '/').TrimStart('/');
        if (!relative.StartsWith(ModelLogicalDirectory, StringComparison.Ordinal)) return false;
        relative = ModelBundleDirectory + relative[ModelLogicalDirectory.Length..];
        return true;
    }
}

/// <summary>
/// 共享窗口门面在 iOS 原生壳的实现：设置页走原生半屏浮窗；工具页由
/// <see cref="iOSNativeToolsPresenter"/> 以 sheet + 导航控制器承载（EXIF 详情 / 当前发行版诊断页）。
/// </summary>
public sealed class iOSWindowPresenter : INativeWindowPresenter
{
    private readonly iOSNativeSettingsPresenter _settings;
    private readonly iOSNativeToolsPresenter _tools = new();
    private readonly Func<ToolsViewModel> _toolsModel;

    /// <summary>绑定原生设置展示器与当前工作区工具壳。</summary>
    /// <param name="settings">原生设置半屏浮窗展示器。</param>
    /// <param name="toolsModel">当前工作区的工具壳 ViewModel（界面就绪后才解析）。</param>
    public iOSWindowPresenter(iOSNativeSettingsPresenter settings, Func<ToolsViewModel> toolsModel)
    {
        _settings = settings;
        _toolsModel = toolsModel;
    }

    /// <summary>展示原生设置页。</summary>
    /// <param name="viewModel">共享设置 ViewModel。</param>
    public void ShowSettingsWindow(SettingsViewModel viewModel) => _settings.TryPresent(viewModel);

    /// <summary>展示或前置原生工具页（主图菜单入口：保留当前页）。</summary>
    public void ShowOrActivateToolsWindow() => _tools.ShowOrActivate(_toolsModel());

    /// <summary>展示或前置原生工具页并进入 EXIF 详情（控制栏 EXIF 整组入口）。</summary>
    public void ShowExifToolsWindow() => _tools.ShowOrActivate(_toolsModel(), openExif: true);
}
