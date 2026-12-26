using Microsoft.Extensions.Logging;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 契约自检的显式平台替身：自检进程不跑产品壳，凡是 APP-05 必需端口都在这里一次性明确注入，
/// 不依赖任何共享层默认实现，也不依赖其它用例的副作用（APP-05、APP-07）。
/// </summary>
internal static class TestPlatform
{
    /// <summary>通用本地访问会话工厂（桌面口径）。</summary>
    internal static IStorageAccessSessionFactory StorageAccessFactory { get; } = new LocalStorageAccessSessionFactory();

    /// <summary>通用卷画像探测替身：稳定委托，供装配自检与重复登记复用。</summary>
    internal static Func<string, StorageProfile> LocalFastProbe { get; } = static _ => StorageProfile.LocalFast;

    /// <summary>构造共享主 VM：显式传入访问会话工厂，不使用隐藏默认值。</summary>
    /// <param name="settingsRepository">可选设置仓库。</param>
    /// <param name="viewState">可选界面状态存储。</param>
    /// <param name="openRequests">可选打开请求通道。</param>
    /// <returns>共享主 VM。</returns>
    internal static MainViewModel CreateMainViewModel(
        SettingsRepository? settingsRepository = null,
        IViewStateStore? viewState = null,
        OpenRequestChannel? openRequests = null)
        => new(settingsRepository, viewState, openRequests, new LocalStorageAccessSessionFactory());

    /// <summary>注入装配自检需要的平台替身；已由产品实现或其它用例注入的端口保持不变。</summary>
    internal static void RegisterAssemblyDoubles(string logsDirectory)
    {
        if (AppBootstrap.PerformanceBudget is null)
        {
            AppBootstrap.RegisterPerformanceBudget(new DefaultPerformanceBudget());
        }

        if (AppBootstrap.StorageProfileProbe is null) AppBootstrap.RegisterStorageProfileProbe(LocalFastProbe);
        if (AppBootstrap.FilePicker is null) AppBootstrap.RegisterFilePicker(new AssemblyDoublePicker());

        if (!AppLog.IsInitialized) InitializeTestLog(logsDirectory);
    }

    internal static void InitializeTestLog(string logsDirectory)
    {
        var factory = new AppLogFactory(LogLevel.Debug);
        factory.AddProvider(new AppLogFileProvider(logsDirectory));
        AppLog.Initialize(factory);
    }

    /// <summary>
    /// 装配门禁自包含：逐个补齐缺失的必需端口，全部显式注入替身，不依赖本进程此前跑过哪些用例。
    /// </summary>
    /// <param name="logsDirectory">日志目录（日志输出端未初始化时使用）。</param>
    internal static void EnsureAllRequiredSlots(string logsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        RegisterAssemblyDoubles(logsDirectory);

        if (AppBootstrap.StorageAccessSessionFactory is null)
            AppBootstrap.RegisterStorageAccessSessionFactory(StorageAccessFactory);
        if (AppBootstrap.PresentationDecoder is null || AppBootstrap.PresentationEncodingPolicy is null)
        {
            AppBootstrap.RegisterPresentationDecoder(
                new AssemblyDoublePresentationDecoder(),
                new AssemblyDoubleEncodingPolicy());
        }

        if (AppBootstrap.HeifDecoder is null) AppBootstrap.RegisterHeifDecoder(new AssemblyDoubleHeifDecoder());
        if (AppBootstrap.RawDecoder is null) AppBootstrap.RegisterRawDecoder(new AssemblyDoubleRawDecoder());
        if (AppBootstrap.MemoryBudgetProvider is null)
        {
            AppBootstrap.RegisterMemoryBudgetProvider(
                new AssemblyDoubleMemoryBudgetProvider(),
                Path.Combine(logsDirectory, "assembly-memory-events.jsonl"));
        }

        if (AppBootstrap.SettingsStore is null) AppBootstrap.RegisterSettingsStore(new InMemorySettingsDocumentStore());
        if (AppBootstrap.ViewStateStore is null) AppBootstrap.RegisterViewStateStore(new InMemorySettingsStore());
        if (AppBootstrap.LayoutCapabilities is null) AppBootstrap.RegisterLayoutCapabilities(false, false);
        if (AppBootstrap.UiDispatcher is null) AppBootstrap.RegisterUiDispatcher(new AssemblyDoubleDispatcher());
        if (AppBootstrap.AppResourceProvider is null)
            AppBootstrap.RegisterAppResources(new AssemblyDoubleResourceProvider());
        if (AppBootstrap.ExternalOpenBridge is null)
            AppBootstrap.RegisterExternalOpenBridge(
                new ExternalOpenBridge("CoreContractCheck", "TestPlatform", new object()));
    }

    /// <summary>装配门禁用的文件选择器替身：自检不弹任何系统选择器。</summary>
    internal sealed class AssemblyDoublePicker : IFilePickerService
    {
        public Task<IFolderRef?> PickFolderAsync(string title) => Task.FromResult<IFolderRef?>(null);

        public Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters)
            => Task.FromResult<IFileRef?>(null);
    }

    internal sealed class AssemblyDoubleDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public System.Reactive.Concurrency.IScheduler MainThreadScheduler =>
            System.Reactive.Concurrency.ImmediateScheduler.Instance;

        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(func());
    }

    internal sealed class AssemblyDoublePresentationDecoder : IPresentationImageDecoder
    {
        public Task<DecodedImage?> DecodeAsync(
            IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(null);

        public Task<DecodedImage?> DecodeThumbnailAsync(
            IFileRef file, int minShortEdge, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(null);
    }

    internal sealed class AssemblyDoubleEncodingPolicy : IPresentationEncodingPolicy
    {
        public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure) => PixelEncoding.Rgba8;
    }

    internal sealed class AssemblyDoubleHeifDecoder : IHeifDecoder
    {
        public bool IsSupported => false;

        public bool OutputPreRotated => false;

        public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
            => Task.FromResult<DecodedImage?>(null);
    }

    internal sealed class AssemblyDoubleRawDecoder : IRawDecoder
    {
        public bool IsSupported => false;

        public bool OutputPreRotated => false;

        public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
            => Task.FromResult<DecodedImage?>(null);
    }

    internal sealed class AssemblyDoubleMemoryBudgetProvider : IMemoryBudgetProvider
    {
        public long GetBudgetBytes() => 1L << 30;

        public long GetAvailableBytes() => 1L << 30;

        public long GetFootprintBytes() => 0;

        public SystemMemoryInfo GetSystemMemoryInfo() => new(2L << 30, 1L << 30);
    }

    internal sealed class AssemblyDoubleResourceProvider : IAppResourceProvider
    {
        public Stream? OpenAsset(string logicalPath) => null;
    }
}
