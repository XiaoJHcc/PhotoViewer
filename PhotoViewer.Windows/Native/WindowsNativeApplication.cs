using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.Windows.Core;
using ReactiveUI.Builder;
using ReactiveUI;
using PhotoViewer.Core.Storage.IO;
#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;
#endif

namespace PhotoViewer.Windows.Native;

/// <summary>
/// Windows 原生壳启动器。
/// 生命周期、窗口与调度器全部由 WinUI 3 承载,平台门面在这里注入。
/// </summary>
internal static class WindowsNativeApplication
{
    /// <summary>主窗口句柄;文件选择器与设置窗口尺寸在窗口创建后读取。</summary>
    internal static IntPtr WindowHandle { get; set; }

    /// <summary>
    /// 启动期外部打开通道:命令行、系统激活与拖放都投到这里,由共享 <c>OpenCoordinator</c> 唯一消费者
    /// 顺序处理,界面就绪前不丢请求。WinUI 应用对象只创建一次,通道随进程存活。
    /// </summary>
    internal static OpenRequestChannel OpenRequests { get; } = new();

    /// <summary>本轮是否为隔离运行(验收 / 压测 / 性能探针):设置、数据库与日志都落到隔离目录。</summary>
    internal static bool IsolatedMode { get; private set; }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>
    /// 本轮是否是二次激活验收(<c>--pv-native-activation-check</c>)：数据仍走隔离目录，
    /// 但必须注册单实例键并拉第二个进程，否则测不到 OPEN-06 的转发。
    /// </summary>
    internal static bool ActivationCheckRequested { get; private set; }
#endif

    /// <summary>本轮是否要求压测翻页(<c>--pv-stress=...</c>;解析在 <see cref="Run"/> 里完成)。</summary>
    internal static bool StressRequested { get; private set; }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>性能探针素材目录(<c>--pv-perf-probe</c>);null 表示不跑探针。</summary>
    internal static string? PerfProbeFolder { get; private set; }

    /// <summary>发行版专项(<c>--pv-native-edition</c>):按当前实际构建变体核对入口与构成(EDITION-07)。</summary>
    internal static bool EditionCheckRequested { get; private set; }

    /// <summary>
    /// 双版本往返阶段(<c>--pv-native-edition-roundtrip=prepare|standard|ai|all</c>);
    /// null 表示不跑往返。各阶段是独立真实进程,共用同一隔离输出目录里的设置、界面状态与数据库。
    /// </summary>
    internal static string? EditionRoundtripStage { get; private set; }

    /// <summary>往返编排(<c>all</c>)用的标准版 EXE(<c>--pv-edition-standard-exe</c>)。</summary>
    internal static string? EditionStandardExe { get; private set; }

    /// <summary>往返编排(<c>all</c>)用的 AI 版 EXE(<c>--pv-edition-ai-exe</c>)。</summary>
    internal static string? EditionAiExe { get; private set; }

    /// <summary>
    /// 本轮是否保留隔离目录里既有的设置、界面状态与数据库。
    /// 往返验收逐阶段读取上一版落盘的状态,默认的每轮重置会把被验收的东西删掉。
    /// </summary>
    internal static bool PreserveIsolatedState => EditionRoundtripStage != null;
#endif

    /// <summary>
    /// 压测用的后台预取并发覆盖(<c>--pv-stress-native-threads=N</c>);null = 用设置里的值。
    /// 只为并行度扫描服务:隔离设置每轮会被重置,无法靠改设置文件做对照实验。
    /// </summary>
    internal static int? StressNativeThreads { get; private set; }
    internal static string? OutputDirectory { get; private set; }
    internal static long? StressBudgetBytes { get; private set; }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>隔离产物目录(设置、数据库、日志、报告都在这里)。</summary>
    internal static string IsolatedOutputDirectory => WindowsMainWindow.SmokeOutputDirectory;
#endif

    /// <summary>
    /// 本进程的设置文档路径：由启动期注入的数据根派生，隔离运行落在本轮验收输出目录。
    /// Windows 桌面标准版为 <c>%LOCALAPPDATA%\PhotoViewer</c>，AI 版为 <c>%LOCALAPPDATA%\PhotoViewer AI</c>。
    /// </summary>
    internal static string SettingsFilePath => AppDataRoot.SettingsFilePath;

    /// <summary>本进程的预算源(含低内存监视线程);重复注入只创建一次。</summary>
    private static WindowsMemoryBudgetProvider? s_memoryBudgetProvider;

    /// <summary>诊断日志工厂(私有滚动文件 + 调试输出);进程退出时随托管资源一并回收。</summary>
    internal static AppLogFactory? LogFactory { get; private set; }

    /// <summary>退出第 7 步：释放日志工厂并关闭日志门面（关闭后不可重开）。</summary>
    internal static void ShutdownLogging()
    {
        LogFactory?.Dispose();
        LogFactory = null;
        AppLog.Shutdown();
    }

    /// <summary>验收隔离窗口:隔离运行在装配自检后仍可替换端口,常规运行没有该窗口。</summary>
    internal static IDisposable? AcceptanceIsolation { get; private set; }
    internal static IMemoryBudgetProvider MemoryBudgetProvider => s_memoryBudgetProvider
        ?? throw new InvalidOperationException("内存预算尚未初始化");

    /// <summary>
    /// 启动原生壳。
    /// </summary>
    /// <param name="args">命令行参数(非 -- 开头者按外部打开路径处理)</param>
    public static void Run(string[] args)
    {
        // 本地存储引用的卷画像必须早于任何引用建立：UNC/映射盘与可移动盘按卷属性归类，子项继承。
        AppBootstrap.RegisterStorageProfileProbe(WindowsStorageProfileProbe.Detect);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        var smoke = args.Contains("--pv-native-smoke");
        var settingsCheck = args.Contains("--pv-native-settings");
        var settingsHold = args.Contains("--pv-native-settings-hold");
        var toolsCheck = args.Contains("--pv-native-tools");
        var toolsHold = args.Contains("--pv-native-tools-hold");
#endif

        // 压测与性能探针同样是验收类入口:参数在创建任何窗口/VM 之前解析,
        // 让设置、数据库、启动日志与报告都落在隔离目录,不碰用户的真实设置与照片文件夹。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        PerfProbeFolder = WindowsPerfProbe.ParseFolder(args);
        if (PerfProbeFolder != null) PerfProbeFolder = Path.GetFullPath(PerfProbeFolder);
#endif
#if DEBUG || PHOTOVIEWER_BENCHMARK
        StressRequested = StressFlipDriver.TryParseArgs(args, relative => Path.GetFullPath(relative));
#endif
        StressNativeThreads = ParseNativeThreads(args);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        var thumbProbe = WindowsHeifThumbProbe.ParsePaths(args).Length > 0;
        ActivationCheckRequested = args.Contains("--pv-native-activation-check");
        EditionCheckRequested = args.Contains("--pv-native-edition");
        EditionRoundtripStage = ParseEditionRoundtrip(args);
        EditionStandardExe = ParsePathArgument(args, "--pv-edition-standard-exe=");
        EditionAiExe = ParsePathArgument(args, "--pv-edition-ai-exe=");
        IsolatedMode = smoke || settingsCheck || settingsHold || toolsCheck || toolsHold
            || StressRequested || PerfProbeFolder != null || thumbProbe || ActivationCheckRequested
            || EditionCheckRequested || EditionRoundtripStage != null
            || args.Contains("--pv-native-color") || args.Contains("--pv-native-upload")
            || args.Contains("--pv-native-rating") || args.Contains("--pv-native-icons");
#else
        IsolatedMode = StressRequested;
#endif

        // 验收素材只认显式 --pv-acceptance-fixtures=<Fixtures 绝对路径>:参数与本轮必需素材都在创建
        // 任何窗口、视图模型或设置库之前定下来,缺件不跳过、也不从祖先目录或工作目录兜底。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        string? fixtureFailure;
        try
        {
            WindowsAcceptanceFixtures.Initialize(args);
            fixtureFailure = WindowsAcceptanceFixtures.Validate();
        }
        catch (Exception exception)
        {
            // 素材参数错误一律在 WinUI 启动前转成退出码 1:不留未处理异常,也不弹框。
            fixtureFailure = exception.Message;
        }
#endif

        if (IsolatedMode)
        {
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
            var output = args.FirstOrDefault(a => a.StartsWith("--pv-acceptance-output=", StringComparison.Ordinal));
            if (output != null) OutputDirectory = Path.GetFullPath(output["--pv-acceptance-output=".Length..]);
            // 发行版专项与往返各自落独立目录:默认 smoke 每轮会重置目录里的设置与数据库,
            // 与被验收的往返状态同目录会把它删掉(EDITION-07)。
            else if (EditionRoundtripStage != null)
                OutputDirectory = Path.GetFullPath(Path.Combine("artifacts", "acceptance", "native-win-editions", "roundtrip"));
            else if (EditionCheckRequested)
                OutputDirectory = Path.GetFullPath(Path.Combine("artifacts", "acceptance", "native-win-editions", WindowsProductInfo.EditionName));
#endif
            var budget = args.FirstOrDefault(a => a.StartsWith("--pv-stress-budget-mb=", StringComparison.Ordinal));
            if (StressRequested && budget != null && int.TryParse(budget["--pv-stress-budget-mb=".Length..], out int mb)
                && mb >= 1024) StressBudgetBytes = (long)mb << 20;
        }

        string logName;
        if (StressRequested)
        {
            logName = "native-startup-stress.log";
        }
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        else if (PerfProbeFolder != null)
        {
            logName = "native-startup-probe.log";
        }
        else if (thumbProbe)
        {
            logName = "native-startup-thumb-probe.log";
        }
#endif
        else
        {
            logName = "native-startup.log";
        }

        // 覆盖根与素材根重叠时必须在创建数据根之前拒绝：否则 logs/、cache/ 会落进只读素材目录。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        if (IsolatedMode && WindowsAcceptanceFixtures.IsInsideRoot(WindowsMainWindow.SmokeOutputDirectory))
        {
            Environment.ExitCode = 1;
            Console.Error.WriteLine($"验收输出目录 {WindowsMainWindow.SmokeOutputDirectory} 与输入素材根 "
                + $"{WindowsAcceptanceFixtures.RootDirectory} 重叠;素材根只读,不向其写日志与报告,"
                + "请把 --pv-acceptance-output 指到素材根之外");
            return;
        }
#endif

        // 数据根必须早于设置、数据库、日志与验收文件：隔离模式覆盖到本轮输出目录，普通运行按产品键派生。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        var isolatedRoot = WindowsMainWindow.SmokeOutputDirectory;
#elif PHOTOVIEWER_BENCHMARK
        var isolatedRoot = WindowsMainWindow.SmokeOutputDirectory;
#else
        string? isolatedRoot = null;
#endif
        AppDataRoot.Initialize(
            WindowsProductInfo.ProductId,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppDataRootProfile.Desktop,
            IsolatedMode ? isolatedRoot : null);

        // ARCH-07：数据根就绪后立即装配日志输出端，后续装配与运行期诊断统一走结构化日志门面。
        LogFactory = AppLog.InitializePlatform(AppDataRoot.LogsDirectory, new WindowsDebugLogProvider());
        if (AppDataRoot.IsOverridden)
        {
            // 验收/压测/探针是隔离运行：允许装配自检后按需替换端口（APP-07），产品路径不打开该窗口。
            AcceptanceIsolation = AppBootstrap.BeginAcceptanceIsolation("Windows 隔离运行");
        }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        if (fixtureFailure != null)
        {
            // 预检失败在 WinUI 启动之前结束进程:没有窗口、没有视图模型,也不会弹框或抛未处理异常。
            Environment.ExitCode = 1;
            NativeStartupLog.BeginSession(args, Path.Combine(AppDataRoot.LogsDirectory, logName));

            NativeStartupLog.InstallHooks();
            NativeStartupLog.Write("fixture preflight FAIL: " + fixtureFailure);
            Console.Error.WriteLine(fixtureFailure);
            if (IsolatedMode)
            {
                WindowsAcceptanceFixtures.WriteReport(WindowsMainWindow.SmokeOutputDirectory, fixtureFailure);
            }

            return;
        }
#endif

        NativeStartupLog.BeginSession(args, Path.Combine(AppDataRoot.LogsDirectory, logName));
        NativeStartupLog.InstallHooks();
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        var roundtripSuffix = EditionRoundtripStage != null ? $" roundtrip={EditionRoundtripStage}" : string.Empty;
#else
        var roundtripSuffix = string.Empty;
#endif
        NativeStartupLog.Write(
            $"edition: {WindowsProductInfo.EditionName} hasDino={WindowsProductInfo.HasDino}"
            + $" product={WindowsProductInfo.DisplayName}"
            + $" packageId={WindowsProductInfo.PackageId} productId={WindowsProductInfo.ProductId}"
            + $" instanceKey={WindowsSingleInstance.InstanceKey}"
            + roundtripSuffix);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        if (IsolatedMode)
        {
            // 预检通过:隔离日志记素材根与必需素材数量,报告留下 PASS 供后续核对输入契约。
            NativeStartupLog.Write(WindowsAcceptanceFixtures.DescribePreflight());
            WindowsAcceptanceFixtures.WriteReport(WindowsMainWindow.SmokeOutputDirectory, null);
        }
#endif

        WinRT.ComWrappersSupport.InitializeComWrappers();
        NativeStartupLog.Write("com wrappers ready");

        // 单实例在 Application.Start 之前决定:二次启动只把激活转给主实例后退出,
        // 不创建窗口/视图模型,也不重复投递本进程的命令行参数。
        // 验收/压测/探针是隔离运行,可能和用户正在用的实例并行,不参与单实例键,
        // 免得把测试进程的启动参数转发进用户窗口、或让测试被静默转发掉。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        if (IsolatedMode && !ActivationCheckRequested)
#else
        if (IsolatedMode)
#endif
        {
            NativeStartupLog.Write("single instance skipped: isolated run");
        }
        else if (!WindowsSingleInstance.TryBecomePrimary(OpenRequests))
        {
            NativeStartupLog.Write("second instance: activation redirected to primary, exiting");
            return;
        }

        Application.Start(p =>
        {
            try
            {
                // WinUI 在 UI 线程上先建立 DispatcherQueue。这里安装 .NET 的 SynchronizationContext
                // 让 async/await 续体回到 UI 线程,并把同一个队列交给共享的 UiDispatcher 门面。
                var queue = DispatcherQueue.GetForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(new WindowsSynchronizationContext(queue));
                var dispatcher = new WindowsUiDispatcher(queue);
                AppBootstrap.RegisterUiDispatcher(dispatcher);
                NativeStartupLog.Write("dispatcher installed");

                RxAppBuilder.CreateReactiveUIBuilder()
                    .WithMainThreadScheduler(dispatcher.MainThreadScheduler)
                    .WithCoreServices()
                    .BuildApp();
                NativeStartupLog.Write("reactiveui ready");

                _ = new App(args, OpenRequests);
                NativeStartupLog.Write("application created");
            }
            catch (Exception ex)
            {
                NativeStartupLog.Fail("Application.Start callback", ex);
                throw;
            }
        });
    }

    /// <summary>
    /// 注入平台门面。顺序要求:<see cref="AppBootstrap.RegisterUiDispatcher"/> 必须早于 MainViewModel 构造。
    /// </summary>
    /// <param name="isolated">是否使用验收专用设置和数据库(验收 / 压测 / 性能探针)。</param>
    internal static void InitializeFacades(bool isolated)
    {
        var filePicker = new WindowsFilePicker(() => WindowHandle != IntPtr.Zero
            ? WindowHandle
            : throw new InvalidOperationException("窗口句柄尚未就绪,无法弹出文件选择器。"));
        AppBootstrap.RegisterFilePicker(filePicker);
        AppBootstrap.RegisterAppResources(new WindowsAppResources());
        var budgetProvider = s_memoryBudgetProvider ??= new WindowsMemoryBudgetProvider(StressBudgetBytes);
        long budget = budgetProvider.GetBudgetBytes();
        if (budget > 0) ImageBufferPool.MaxIdleBytes = Math.Min(512L << 20, budget / 32);
        FastHeifDecoder.Configure(new FastHeifOptions
        {
            MaxConcurrentImages = Math.Max(1, Math.Min(Math.Max(2, Environment.ProcessorCount / 4),
                budget > 0 ? (int)Math.Max(1, budget / (2L << 30)) : 1)),
            MaxIdleContexts = budget is > 0 and < (4L << 30) ? 2 : 6,
            // 与 libheif 等同址:普通输出与单文件解包目录都是 AppContext.BaseDirectory。
            // 文件缺失时返回 0,交回 DllImport 默认探测(再失败由解码器按不可用处理)。
            LoadLibrary = static () =>
            {
                var path = Path.Combine(AppContext.BaseDirectory, "pvhevc.dll");
                return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
            },
        });
        // HEIF 主图优先走整图 D3D11VA 硬解:硬解瓦片在显存内拼接、色彩转换与缩放,失败自动回退 pvhevc CPU。
        FastHeifDecoder.ConfigureHardwareDecoder(WindowsHardwareHevcDecoder.Instance);
        AppBootstrap.RegisterHeifDecoder(new LibHeifDecoder());
        AppBootstrap.RegisterRawDecoder(new WindowsRawDecoderAdapter());
        AppBootstrap.RegisterPresentationDecoder(new WindowsPresentationDecoder(), new WindowsPresentationEncodingPolicy());
        AppBootstrap.RegisterPerformanceBudget(new WindowsPerformanceBudget());
        AppBootstrap.RegisterLayoutCapabilities(phoneLayout: false, automaticCacheLimit: false);
        InitializeMemoryBudget(budgetProvider);
        // 评分回写由共享 RatingService + XmpRatingStoreFactory 走强类型路径。
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        if (isolated)
        {
            // 设置仓库由 App 在创建视图模型前建立并初始化，这里只重置隔离目录里的设置与数据库。
            // 双版本往返逐阶段读取上一版落盘的内容，那一轮必须保留而不是重置。
            if (PreserveIsolatedState) WindowsMainWindow.EnsureSmokeStorage();
            else WindowsMainWindow.ConfigureSmokeStorage();
        }
#elif PHOTOVIEWER_BENCHMARK
        if (isolated)
        {
            WindowsMainWindow.ConfigureSmokeStorage();
        }
#endif
#if PHOTOVIEWER_DINO
        // 标准版不注册推理后端：产物里没有 ONNX Runtime / DirectML，也不配置会话(EDITION-01)。
        DinoFeatureExtractor.ConfigureSession(options => options.AppendExecutionProvider_DML());
        AppBootstrap.RegisterInferenceAccelerator(new InferenceAcceleration("DirectML"));
#endif
        NativeStartupLog.Write("facades ready");
    }

    internal static void InitializeMemoryBudget(IMemoryBudgetProvider provider)
    {
        // 内存事件是诊断日志，统一落在数据根 logs/；隔离运行由覆盖根与用户档分离。
        AppBootstrap.RegisterMemoryBudgetProvider(provider, AppDataRoot.MemoryEventsPath);
    }

    /// <summary>解析 <c>--pv-stress-native-threads=N</c>(只用于压测并行度扫描)。</summary>
    /// <param name="args">进程启动参数。</param>
    /// <returns>覆盖值(1–32);未指定或非法返回 null。</returns>
    private static int? ParseNativeThreads(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith("--pv-stress-native-threads=", StringComparison.Ordinal)) continue;
            if (int.TryParse(arg["--pv-stress-native-threads=".Length..], out var threads) && threads > 0)
            {
                return Math.Clamp(threads, 1, 32);
            }
        }

        return null;
    }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>
    /// 解析 <c>--pv-native-edition-roundtrip=prepare|standard|ai|all</c>。
    /// 未指定返回 null；取值非法(含缺参)时按 <c>unknown</c> 落盘，由验收阶段报错退出，不悄悄跑一轮默认检查。
    /// </summary>
    /// <param name="args">进程启动参数。</param>
    /// <returns>阶段标识；未请求往返时为 null。</returns>
    private static string? ParseEditionRoundtrip(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith("--pv-native-edition-roundtrip", StringComparison.Ordinal)) continue;
            var value = arg.StartsWith("--pv-native-edition-roundtrip=", StringComparison.Ordinal)
                ? arg["--pv-native-edition-roundtrip=".Length..]
                : string.Empty;
            return value.Trim().ToLowerInvariant() switch
            {
                "prepare" => "prepare",
                "standard" => "standard",
                "ai" => "ai",
                "all" => "all",
                _ => "unknown",
            };
        }

        return null;
    }
#endif

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>解析 <c>--pv-edition-*-exe=&lt;路径&gt;</c> 形式的参数。</summary>
    /// <param name="args">进程启动参数。</param>
    /// <param name="prefix">完整参数前缀(含等号)。</param>
    /// <returns>绝对路径；未指定或为空时返回 null。</returns>
    private static string? ParsePathArgument(IEnumerable<string> args, string prefix)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var value = arg[prefix.Length..].Trim('"');
            return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
        }

        return null;
    }
#endif
}
