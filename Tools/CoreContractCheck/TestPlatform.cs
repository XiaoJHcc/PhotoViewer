using Microsoft.Extensions.Logging;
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
    internal static IStorageAccessSessionFactory StorageAccessFactory => new LocalStorageAccessSessionFactory();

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

    /// <summary>注入装配自检需要的平台替身；已由产品实现或其它用例注入的槽保持不变。</summary>
    internal static void RegisterAssemblyDoubles(string logsDirectory)
    {
        if (AppPlatformRegistry.Get(AppPlatformSlot.PerformanceBudget) == null)
        {
            PerformanceBudget.Initialize(new DefaultPerformanceBudget());
        }

        Func<string, StorageProfile> probe = static _ => StorageProfile.LocalFast;
        LocalStorageProfile.Configure(probe);
        RegisterIfAbsent(AppPlatformSlot.StorageProfileProbe, probe);
        RegisterIfAbsent(AppPlatformSlot.FilePicker, new AssemblyDoublePicker());

        if (!AppLog.IsInitialized)
        {
            var factory = new AppLogFactory(LogLevel.Debug);
            factory.AddProvider(new AppLogFileProvider(logsDirectory));
            AppLog.Initialize(factory);
        }
    }

    /// <summary>
    /// 装配门禁自包含：逐个补齐缺失的必需槽，全部显式注入替身，不依赖本进程此前跑过哪些用例。
    /// </summary>
    /// <param name="logsDirectory">日志目录（日志输出端未初始化时使用）。</param>
    internal static void EnsureAllRequiredSlots(string logsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        RegisterAssemblyDoubles(logsDirectory);

        if (AppPlatformRegistry.Get(AppPlatformSlot.StorageAccessSessionFactory) == null)
            AppPlatformRegistry.Register(AppPlatformSlot.StorageAccessSessionFactory, StorageAccessFactory);
        if (AppPlatformRegistry.Get(AppPlatformSlot.PresentationDecoder) == null
            || AppPlatformRegistry.Get(AppPlatformSlot.PresentationEncodingPolicy) == null)
        {
            AppPlatformRegistry.RegisterAll(
                (AppPlatformSlot.PresentationDecoder, new AssemblyDoublePresentationDecoder()),
                (AppPlatformSlot.PresentationEncodingPolicy, new AssemblyDoubleEncodingPolicy()));
        }

        RegisterIfAbsent(AppPlatformSlot.HeifDecoder, new AssemblyDoubleHeifDecoder());
        RegisterIfAbsent(AppPlatformSlot.RawDecoder, new AssemblyDoubleRawDecoder());
        RegisterIfAbsent(AppPlatformSlot.MemoryBudgetProvider, new AssemblyDoubleMemoryBudgetProvider());
        RegisterIfAbsent(AppPlatformSlot.SettingsStore, new InMemorySettingsDocumentStore());
        RegisterIfAbsent(AppPlatformSlot.ViewStateStore, new InMemorySettingsStore());
        RegisterIfAbsent(AppPlatformSlot.LayoutCapabilities, new PlatformLayoutCapabilities(false, false));
        RegisterIfAbsent(AppPlatformSlot.UiDispatcher, new AssemblyDoubleDispatcher());
        RegisterIfAbsent(AppPlatformSlot.AppResourceProvider, new AssemblyDoubleResourceProvider());
        RegisterIfAbsent(
            AppPlatformSlot.ExternalOpenBridge,
            new ExternalOpenBridge("CoreContractCheck", "TestPlatform", new object()));
    }

    private static void RegisterIfAbsent(AppPlatformSlot slot, object implementation)
    {
        if (AppPlatformRegistry.Get(slot) == null) AppPlatformRegistry.Register(slot, implementation);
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
