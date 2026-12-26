using Microsoft.Extensions.Logging;
using AppKit;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Mac.Core;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.ViewModels.Tools;
using ReactiveUI.Builder;
using ReactiveUI;
using PhotoViewer.Core.Storage.IO;
#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;
#endif

namespace PhotoViewer.Mac.Native;

/// <summary>独立 AppKit 启动路径，生命周期、窗口与主图位图全部由原生壳承载。</summary>
public static class MacNativeApplication
{
    /// <summary>诊断日志工厂（私有滚动文件 + NSLog 桥）；退出第 7 步随门面一起释放。</summary>
    private static AppLogFactory? s_logFactory;

    /// <summary>初始化原生平台门面并运行 NSApplication；其余启动参数由本路径忽略。</summary>
    public static void Run(string[] args)
    {
        string workingDirectory = Environment.GetEnvironmentVariable("PWD") ?? Environment.CurrentDirectory;
        args = args.Select(argument => argument.StartsWith("--", StringComparison.Ordinal) ? argument : System.IO.Path.GetFullPath(argument, workingDirectory)).ToArray();
        NSApplication.Init();
        Directory.SetCurrentDirectory(workingDirectory);
        // 数据根必须早于设置、数据库、日志与验收文件：验收/探针/压测覆盖到固定 artifacts 目录。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        string? rootOverride = DecodeOptimizeDirectory(args) != null
            ? System.IO.Path.GetFullPath("artifacts/acceptance/apple-decode-optimization")
            : args.Contains("--pv-native-smoke")
                ? System.IO.Path.GetFullPath("artifacts/acceptance/native-p2-acceptance")
                : IsAutomatedValidation(args)
                    ? System.IO.Path.GetFullPath("artifacts/acceptance/native-mac-acceptance")
                    : null;
#else
        string? rootOverride = IsAutomatedValidation(args)
            ? System.IO.Path.GetFullPath("artifacts/acceptance/native-mac-acceptance")
            : null;
#endif
#if PHOTOVIEWER_DINO
        const string productKey = AppDataRootProductKeys.Ai;
#else
        const string productKey = AppDataRootProductKeys.Standard;
#endif
        AppDataRoot.Initialize(
            productKey,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppDataRootProfile.Desktop,
            rootOverride);
        // ARCH-07：数据根就绪后立即装配平台日志桥（stderr 由 launchd 汇入统一日志）与私有滚动日志文件。
        if (!AppLog.IsInitialized) s_logFactory = AppLog.InitializePlatform(AppDataRoot.LogsDirectory, new ApplePlatformLogProvider());
        if (rootOverride != null)
        {
            // 验收/探针/压测是隔离运行：允许装配自检后按需替换端口（APP-07），产品路径不打开该窗口。
            if (!AppBootstrap.IsAcceptanceIsolationActive) _ = AppBootstrap.BeginAcceptanceIsolation("macOS 隔离运行");
        }
        // 本地存储引用的卷画像必须早于任何引用建立：网络卷与外置盘按卷属性归类，子项继承。
        AppBootstrap.RegisterStorageProfileProbe(AppleStorageProfileProbe.Detect);
        ObjCRuntime.Runtime.MarshalManagedException += (_, args) =>
            AppLog.For(typeof(MacNativeApplication)).LogError(args.Exception, "托管异常跨越原生边界 (hr={HResult})", args.Exception.HResult);
        ObjCRuntime.Runtime.MarshalObjectiveCException += (_, args) =>
            AppLog.For(typeof(MacNativeApplication)).LogError("Objective-C 异常跨越托管边界 {Reason}", args.Exception.Reason);
        var application = NSApplication.SharedApplication;
        application.ActivationPolicy = NSApplicationActivationPolicy.Regular;
        var dispatcher = new MacUiDispatcher();
        dispatcher.InstallSynchronizationContext();
        AppBootstrap.RegisterUiDispatcher(dispatcher);
        var reactiveBuilder = RxAppBuilder.CreateReactiveUIBuilder();
        reactiveBuilder.WithCoreServices();
        reactiveBuilder.WithMainThreadScheduler(dispatcher.MainThreadScheduler);
        reactiveBuilder.BuildApp();
        AppBootstrap.RegisterFilePicker(new MacFilePicker());
        AppBootstrap.RegisterAppResources(new MacAppResources());
        AppBootstrap.RegisterHeifDecoder(new MacHeifDecoder());
        AppBootstrap.RegisterRawDecoder(new MacRawDecoder());
        AppBootstrap.RegisterPresentationDecoder(new ApplePresentationDecoder(), new MacPresentationEncodingPolicy());
        AppBootstrap.RegisterPerformanceBudget(new DefaultPerformanceBudget());
        AppBootstrap.RegisterMemoryBudgetProvider(new MacMemoryBudgetProvider());
        AppBootstrap.RegisterLayoutCapabilities(phoneLayout: false, automaticCacheLimit: false);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        bool decodeOptimize = DecodeOptimizeDirectory(args) != null;
#else
        const bool decodeOptimize = false;
#endif
        var settingsStore = CreateSettingsStore(args, decodeOptimize);
        AppBootstrap.RegisterSettingsStore(settingsStore);
        var settingsRepository = new SettingsRepository(
            settingsStore,
            new DefaultPerformanceBudget(),
            appleKeyboard: true,
            BitmapLoader.AutomaticCacheLimit);
        // 验收会话不读写用户偏好；版本往返使用独立偏好前缀验证跨进程恢复。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        bool editionRoundtrip = args.Any(argument => argument.StartsWith("--pv-native-edition-", StringComparison.Ordinal));
        IViewStateStore viewState = editionRoundtrip
            ? new AppleViewStateStore(NativeEditionAcceptance.ViewStatePrefix)
            : IsAutomatedValidation(args)
                ? new InMemorySettingsStore()
                : new AppleViewStateStore();
#else
        IViewStateStore viewState = IsAutomatedValidation(args)
            ? new InMemorySettingsStore()
            : new AppleViewStateStore();
#endif
        AppBootstrap.RegisterViewStateStore(viewState);
#if PHOTOVIEWER_DINO
        DinoFeatureExtractor.ConfigureSession(options => options.AppendExecutionProvider_CoreML());
        AppBootstrap.RegisterInferenceAccelerator(new InferenceAcceleration("CoreML"));
#endif
        using var appDelegate = new NativeDelegate(args, settingsRepository, viewState);
        application.Delegate = appDelegate;
        application.Run();
    }

    /// <summary>生产走 Apple 偏好单键；验收会话走覆盖数据根下的设置文件，绝不触碰用户真实设置。</summary>
    private static ISettingsStore CreateSettingsStore(string[] args, bool decodeOptimize)
        => decodeOptimize || IsAutomatedValidation(args)
            ? new FileSettingsStore(AppDataRoot.SettingsFilePath)
            : new AppleSettingsStore();

    /// <summary>是否程序化验收/压测会话：带 <c>--pv-*</c> 启动参数时使用覆盖数据根与隔离设置。</summary>
    private static bool IsAutomatedValidation(string[] args)
        => args.Any(argument => argument.StartsWith("--pv-", StringComparison.Ordinal));

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>验收专用性能探针目录（<c>--pv-perf-probe</c> 的值）；未指定时为 null。</summary>
    private static string? PerfProbeDirectory(string[] args)
    {
        for (int index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], "--pv-perf-probe", StringComparison.Ordinal)) return args[index + 1];
        return null;
    }

    /// <summary>验收专用解码优化探针目录（<c>--pv-decode-optimize</c> 的值）；未指定时为 null。</summary>
    private static string? DecodeOptimizeDirectory(string[] args)
    {
        for (int index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], "--pv-decode-optimize", StringComparison.Ordinal)) return args[index + 1];
        return null;
    }

    /// <summary>验收专用 RAW 对拍素材目录（<c>--pv-perf-raw-compare</c> 的值）；未指定时为 null。</summary>
    private static string? RawCompareDirectory(string[] args)
    {
        for (int index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], "--pv-perf-raw-compare", StringComparison.Ordinal)) return args[index + 1];
        return null;
    }
#endif

    /// <summary>非开关参数即打开目标；探针目录只作为探针输入，不交给打开链路。</summary>
    private static IEnumerable<string> OpenTargets(string[] args)
    {
        for (int index = 0; index < args.Length; index++)
        {
            if (args[index].StartsWith("--", StringComparison.Ordinal)) continue;
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
            if (index > 0 && string.Equals(args[index - 1], "--pv-perf-probe", StringComparison.Ordinal)) continue;
            if (index > 0 && string.Equals(args[index - 1], "--pv-perf-raw-compare", StringComparison.Ordinal)) continue;
            if (index > 0 && string.Equals(args[index - 1], "--pv-decode-optimize", StringComparison.Ordinal)) continue;
#endif
            yield return args[index];
        }
    }

    /// <summary>AppKit 生命周期与外部打开，持有原生窗口避免托管 GC 回收平台 delegate。</summary>
    private sealed class NativeDelegate(
        string[] args,
        SettingsRepository settingsRepository,
        IViewStateStore viewState) : NSApplicationDelegate
    {
        private MacMainWindow? _mainWindow;
        private MacNativeSettingsPresenter? _settings;
        private WindowPresenter? _presenter;
        private MainViewModel? _main;

        /// <summary>外部打开请求通道：Finder 事件可早于界面就绪到达，由协调器在 VM 建立后顺序消费。</summary>
        private readonly OpenRequestChannel _openRequests = new();
        /// <summary>创建共享 VM 与原生窗口，处理命令行或提前到达的 Finder 请求。</summary>
        public override async void DidFinishLaunching(NSNotification notification)
        {
            try
            {
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
                // 解码优化探针只读素材，不建主窗口、不碰用户设置/数据库，也不触发其它验收套件。
                if (DecodeOptimizeDirectory(args) is { } optimizeDirectory)
                {
                    string reportPath = System.IO.Path.GetFullPath(
                        "artifacts/acceptance/apple-decode-optimization/probe.txt");
                    Console.WriteLine($"[DecodeOptimize] start {optimizeDirectory} -> {reportPath}");
                    bool passed;
                    if (args.Contains("--pv-heif-color-check", StringComparer.Ordinal))
                    {
                        reportPath = System.IO.Path.GetFullPath("artifacts/acceptance/apple-decode-optimization/heif-color-checks.txt");
                        passed = await AppleHeifThumbnailChecks.CheckColorsAsync(optimizeDirectory, reportPath, new MacHeifDecoder());
                    }
                    else if (args.Contains("--pv-heif-thumbnail-only", StringComparer.Ordinal))
                    {
                        reportPath = System.IO.Path.GetFullPath("artifacts/acceptance/apple-decode-optimization/heif-thumbnail-checks.txt");
                        var decoder = new MacHeifDecoder();
                        passed = await AppleHeifThumbnailChecks.RunAsync(optimizeDirectory, reportPath,
                            (file, size) => Task.Run(() => MacHeifDecoder.DecodeSubsampledWithImageIO(file.TryGetLocalPath()!, size ?? 0)),
                            decoder.DecodeAsync);
                    }
                    else if (args.Contains("--pv-perf-components-only", StringComparer.Ordinal))
                    {
                        reportPath = System.IO.Path.GetFullPath("artifacts/acceptance/apple-decode-optimization/perf-components.txt");
                        await ApplePerfProbe.RunAsync(optimizeDirectory, reportPath,
                            () => (AppleMemoryFootprint.GetPhysFootprintBytes(), -1L));
                        string report = await File.ReadAllTextAsync(reportPath);
                        passed = report.Contains("metalCachedSetTexture", StringComparison.Ordinal)
                            && !report.Contains("ERROR", StringComparison.Ordinal);
                    }
                    else passed = await AppleDecodeOptimizationProbe.RunAsync(optimizeDirectory, reportPath);
                    Console.WriteLine($"[DecodeOptimize] {(passed ? "PASS" : "FAIL")} {reportPath}");
                    Environment.Exit(passed ? 0 : 1);
                    return;
                }
#endif

                await settingsRepository.InitializeAsync();
                _main = new MainViewModel(
                    settingsRepository,
                    viewState,
                    _openRequests,
                    new LocalStorageAccessSessionFactory());
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
                _mainWindow = new MacMainWindow(_main, args.Contains("--pv-native-smoke"));
#else
                _mainWindow = new MacMainWindow(_main, false);
#endif
                _settings = new MacNativeSettingsPresenter();
                _mainWindow.SetSettingsPresenter(_settings);
                _presenter = new WindowPresenter(_settings, _mainWindow);
                NativeWindowPresenter.Initialize(_presenter);

                // APP-05 外部打开与单实例桥接：Finder/Dock/命令行统一投递到本进程通道。
                AppBootstrap.RegisterExternalOpenBridge(
                    new ExternalOpenBridge("macOS", nameof(MacOpenPaths), _openRequests));

                // APP-04：五段装配结束，执行一次注入完整性自检并冻结全局平台策略注册槽。
                AppBootstrap.VerifyAssemblyComplete("macOS");
                if (OperatingSystem.IsMacOSVersionAtLeast(14)) NSApplication.SharedApplication.Activate();
                else NSApplication.SharedApplication.ActivateIgnoringOtherApps(true);
                var openTargets = OpenTargets(args).ToArray();
                var openItems = MacOpenPaths.FromPaths(openTargets);
                if (openItems.Count > 0)
                {
                    await _main.OpenCoordinator.PublishAndWaitAsync(openItems, OpenRequestSource.CommandLine);
                }
                AppLog.For(typeof(MacNativeApplication)).LogInformation("AppKit 与 Metal 主窗口启动完成 (targets={Count})", openTargets.Length);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
                if (args.Contains("--pv-native-smoke")) _ = NativeAcceptanceRunner.RunAsync(_mainWindow, _settings, args);
#endif
#if DEBUG || PHOTOVIEWER_BENCHMARK
                if (StressFlipDriver.TryParseArgs(args, relative => System.IO.Path.GetFullPath(relative)))
                {
                    // 纹理字节与命中计数只在压测路径注入，普通运行不额外读渲染器状态。
                    StressFlipDriver.TextureBytesProvider = () => _mainWindow?.Photo.TextureBytes ?? 0;
                    StressFlipDriver.TextureHitCountProvider = () => _mainWindow?.Photo.TextureHitCount ?? 0;
                    StressFlipDriver.MaybeStart(_main, _mainWindow.Session);
                }
#endif
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
                if (PerfProbeDirectory(args) is { } probeDirectory)
                {
                    string reportPath = System.IO.Path.Combine(AppDataRoot.Root, "perf-probe.txt");
                    Console.WriteLine($"[PerfProbe] start {probeDirectory} -> {reportPath}");
                    await ApplePerfProbe.RunAsync(probeDirectory, reportPath, () => (Environment.WorkingSet, -1L));
                    Console.WriteLine($"[PerfProbe] done {reportPath}");
                    Environment.Exit(0);
                }

                if (RawCompareDirectory(args) is { } rawCompareDirectory)
                {
                    string reportPath = System.IO.Path.Combine(AppDataRoot.Root, "raw-acceptance.txt");
                    string workDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pv-raw-acceptance");
                    Console.WriteLine($"[RawAcceptance] start {rawCompareDirectory} -> {reportPath}");
                    bool passed = await ApplePerfProbe.RunRawAcceptanceAsync(rawCompareDirectory, workDirectory, reportPath);
                    Console.WriteLine($"[RawAcceptance] {(passed ? "PASS" : "FAIL")} {reportPath}");
                    Environment.Exit(passed ? 0 : 1);
                }
#endif
            }
            catch (Exception exception)
            {
                AppLog.For(typeof(MacNativeApplication)).LogError(exception, "原生窗口启动失败 (hr={HResult})", exception.HResult);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
                if (args.Contains("--pv-native-smoke") || DecodeOptimizeDirectory(args) != null) { Environment.Exit(1); return; }
#endif
                using var alert = new NSAlert { MessageText = Strings.Dialog.StartupErrorTitle, InformativeText = StatusMessages.ReasonFor(exception) };
                alert.RunModal(); NSApplication.SharedApplication.Terminate(null);
            }
        }
        /// <summary>Finder 文件事件：一批合成一个打开请求，目录与文件都转本地引用。</summary>
        public override void OpenFiles(NSApplication sender, string[] filenames)
        {
            PublishOpenItems(MacOpenPaths.FromPaths(filenames));
            sender.ReplyToOpenOrPrint(NSApplicationDelegateReply.Success);
        }
        /// <summary>文件 URL 打开事件：同样按一批投递，保留系统给出的顺序。</summary>
        public override void OpenUrls(NSApplication application, NSUrl[] urls)
            => PublishOpenItems(MacOpenPaths.FromUrls(urls));

        /// <summary>把系统打开项投进请求通道；界面就绪前排队，重复激活由协调器前置窗口并按 OPEN-08 原地刷新（保留视口）。</summary>
        private void PublishOpenItems(IReadOnlyList<IStorageItemRef> items)
        {
            if (items.Count == 0) return;
            if (!_openRequests.Publish(new OpenRequest(items, OpenRequestSource.SystemOpen)))
                AppLog.For(typeof(MacNativeApplication)).LogWarning("通道关闭，系统打开请求未入队 (items={Count})", items.Count);
        }
        /// <summary>关闭最后窗口后退出 app。</summary>
        public override bool ApplicationShouldTerminateAfterLastWindowClosed(NSApplication sender) => true;
        /// <summary>
        /// 退出按 APP-06 顺序回收：停止后台工作并等待不可取消写盘 → 释放原生展示会话 →
        /// 关闭设置/工具窗口并释放主视图模型 → 刷写设置仓库 → 停解码调度器 →
        /// 清空缓冲池与内存管家。
        /// </summary>
        public override void WillTerminate(NSNotification notification)
        {
            ApplicationActivityGate.SetActive(false);
            DiskWriteTracker.StopAcceptingNew();
            try
            {
                if (!DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
                    AppLog.For(typeof(MacNativeApplication)).LogWarning(
                        "退出等待写盘超时 (active={Active})", DiskWriteTracker.ActiveCount);

                // 原生窗口持有展示会话：先释放窗口/会话，再关闭设置/工具窗口与主 VM。
                _mainWindow?.Dispose();
                _settings?.CloseWindowAsync().GetAwaiter().GetResult();
                _presenter?.Dispose();
                _main?.Dispose();

                // 同一仓库：等所有在途写入真正完成。
                settingsRepository.FlushAsync().GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                AppLog.For(typeof(MacNativeApplication)).LogError(exception, "退出回收失败 (hr={HResult})", exception.HResult);
            }

            DecodeScheduler.Shutdown();
            ImageBufferPool.Shutdown();
            MemoryGovernor.Shutdown();
            // APP-06 第 7 步：释放日志输出端。
            s_logFactory?.Dispose();
            s_logFactory = null;
            AppLog.Shutdown();
        }
    }

    /// <summary>共享设置/工具窗口门面的 AppKit 实现；工具窗口为单例，未创建时按需创建。</summary>
    private sealed class WindowPresenter(MacNativeSettingsPresenter settings, MacMainWindow window) : INativeWindowPresenter, IDisposable
    {
        private MacToolsWindow? _tools;
        /// <summary>显示原生设置。</summary>
        public void ShowSettingsWindow(SettingsViewModel viewModel) => settings.TryPresent(viewModel);
        /// <summary>显示或前置唯一的原生工具窗口；打开前把当前照片同步给工具页。</summary>
        public void ShowOrActivateToolsWindow()
        {
            EnsureToolsWindow();
            _tools!.SyncCurrentFile();
            _tools.ShowOrActivate();
        }

        /// <summary>控制栏 EXIF 整组入口：同一窗口内明确进入 EXIF 详情（TOOLBAR-06）。</summary>
        public void ShowExifToolsWindow()
        {
            EnsureToolsWindow();
            _tools!.SyncCurrentFile();
            // 共享层已选定 EXIF（或回退列表）；窗口渲染按共享导航状态落页，
            // 已打开 DINO 时也切到 EXIF，无可用 EXIF 时保留/落平台默认页。
            _tools.ShowOrActivate();
        }

        private void EnsureToolsWindow()
        {
            if (_tools == null)
            {
                _tools = new MacToolsWindow(window.Main, window.IsAutomatedValidation);
                MacToolsWindowRegistry.Current = _tools;
            }
        }
        /// <summary>退出时释放工具窗口的订阅与视图。</summary>
        public void Dispose()
        {
            MacToolsWindowRegistry.Current = null;
            _tools?.Dispose();
            _tools = null;
        }
    }
}

/// <summary>原生工具窗口登记处：实例由展示器创建，验收据此断言单例、关闭与重开。</summary>
internal static class MacToolsWindowRegistry
{
    /// <summary>当前原生工具窗口；未创建时为 null。</summary>
    internal static MacToolsWindow? Current { get; set; }
}
