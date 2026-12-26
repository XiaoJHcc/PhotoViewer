using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Microsoft.Extensions.Logging;
#if PHOTOVIEWER_DINO
using Microsoft.ML.OnnxRuntime;
#endif
using PhotoViewer.Android.Core;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Main;
using ReactiveUI.Builder;
using PhotoViewer.Core.Storage.IO;
#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;
#endif

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 原生壳启动路径：直接构建原生根视图。
/// 顺序对齐 iOS <c>iOSNativeShell</c>：主线程调度 → ReactiveUI → 平台门面 →
/// 共享 <see cref="MainViewModel"/> → 根视图。
/// </summary>
public static class AndroidNativeShell
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidNativeShell));

    private static bool _initialized;
    private static MainViewModel? _main;
    private static OpenRequestChannel? _openRequests;
    private static PhotoLoadSession? _session;
    private static AndroidNativeRootView? _root;
    private static AndroidNativeSettingsPresenter? _settingsPresenter;
    private static AndroidToolsPresenter? _toolsPresenter;
    private static IPresentationImageDecoder? _presentationDecoder;
    private static AndroidFilePicker? _filePicker;

    /// <summary>当前 SAF 选择器实例（Activity 转发结果与销毁取消用）。</summary>
    internal static AndroidFilePicker? FilePickerForResults => _filePicker;

    /// <summary>当前原生壳的共享主 VM；未启动时为 null。</summary>
    public static MainViewModel? Main => _main;

    /// <summary>关闭主图长按菜单；返回键优先消费（二级展开时先收二级）。</summary>
    /// <returns>关闭或收起了菜单返回 true。</returns>
    public static bool DismissPhotoMenu() => _root?.DismissPhotoMenuBackStep() == true;

    /// <summary>Activity 恢复（SAF 选择器返回）后强制刷新栏位与主图。</summary>
    public static void RefreshAfterResume() => _root?.RefreshAfterResume();

    /// <summary>
    /// 应用活跃状态（Activity OnStart/OnStop 调用）：进后台停邻居与当前图 Full 预取、取消尚未开跑与在途的后台工作；
    /// 回前台重新计划邻居与该图 Full 预热。幂等，不借用内存压力通道（不改压力级别、不进恢复观察期）。
    /// 同一入口把系统前后台状态同步给批量分析上下文：进后台取消当前代际（显式提取随之终止，已入库部分保留），
    /// 回前台换新代际但**不**自动续跑提取；因此即便预取状态没变也要每次都同步。
    /// </summary>
    /// <param name="active">true 回前台，false 进后台。</param>
    /// <returns>状态真的发生变化返回 true；重复上报同一状态返回 false。</returns>
    public static bool SetApplicationActive(bool active)
    {
        bool changed = ApplicationActivityGate.SetActive(active);
        if (changed)
            Logger.LogInformation("[Native] 应用活跃状态 (active={Active}, replan={Replan}, suspended={Suspended})",
                active, BitmapPrefetcher.ForegroundReplanCount, BitmapPrefetcher.SuspendedScheduleCount);
        return changed;
    }

    /// <summary>关闭筛选下拉；返回键优先消费。</summary>
    /// <returns>关闭了返回 true。</returns>
    public static bool DismissFilterDropdown() => _root?.DismissFilterDropdown() == true;

    /// <summary>关闭星级弹窗；返回键优先消费（RATING-04）。</summary>
    /// <returns>关闭了弹窗返回 true。</returns>
    public static bool DismissRatingPopup() => _root?.DismissRatingPopup() == true;

    /// <summary>当前原生壳的展示加载会话。</summary>
    public static PhotoLoadSession? Session => _session;

    /// <summary>
    /// 硬件键盘派发：设置 sheet/文本输入期间不抢键；命中用户绑定且命令登记在共享设置目录时执行并消费。
    /// 系统重复只对共享命令表标记为可重复的命令执行（INPUT-05）；重复标记必须来自真实的
    /// <see cref="KeyEventActions.Down"/> + <see cref="KeyEvent.RepeatCount"/>。
    /// </summary>
    /// <param name="keyCode">原生键码。</param>
    /// <param name="metaState">原生修饰键状态。</param>
    /// <param name="repeated">是否为按住产生的系统重复事件。</param>
    /// <returns>是否消费该按键。</returns>
    public static bool HandleHardwareKey(Keycode keyCode, int metaState, bool repeated = false)
    {
        if (_main == null || _root == null) return false;
        if (AndroidNativeSettingsPresenter.IsOpen) return false;
        var activity = _root.Context as Activity;
        if (activity?.CurrentFocus is global::Android.Widget.EditText) return false;
        var gesture = AndroidInputMapping.FromKeyEvent(keyCode, metaState);
        string? command = InputCommandMap.CommandForGesture(gesture, _main.Settings);
        if (command == null || !InputCommandMap.IsCommandKnown(command)) return false;
        // INPUT-05：不可重复的命令按住只执行一次；已消费的重复事件不再交回系统。
        if (repeated && !InputCommandMap.IsRepeatable(command)) return true;
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("[Native] 键盘命令 (key={KeyCode}, command={Command}, repeated={Repeated})",
                keyCode, command, repeated);
        _root.Execute(command);
        return true;
    }

    /// <summary>
    /// 初始化原生壳并返回根视图；重复调用返回同一 VM 的新视图。
    /// </summary>
    /// <param name="activity">宿主 Activity（提供 ContentResolver/Toast 上下文）。</param>
    /// <param name="intent">启动 Intent（外部打开、验收参数与诊断开关）。</param>
    /// <returns>可直接交给 <c>SetContentView</c> 的根视图。</returns>
    public static View CreateRootView(Activity activity, Intent? intent)
    {
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        AndroidDisplayCapabilities.ForceSrgb = intent?.GetBooleanExtra("pv-srgb", false) == true
            || intent?.GetBooleanExtra("pv-p3", true) == false;
#endif
        string? rootOverride = null;
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        string? checkMode = null;
        string? stressFolder = null;
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        checkMode = intent?.GetStringExtra("pv-check");
#endif
#if DEBUG || PHOTOVIEWER_BENCHMARK
        stressFolder = intent?.GetStringExtra("pv-stress");
#endif
        bool perfProbe = false;
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        perfProbe = intent?.HasExtra("pv-perf-probe") == true;
#endif
        bool automated = !string.IsNullOrWhiteSpace(checkMode)
            || !string.IsNullOrWhiteSpace(stressFolder)
            || perfProbe;
        if (automated)
        {
            string profile = !string.IsNullOrWhiteSpace(checkMode) ? checkMode!
                : !string.IsNullOrWhiteSpace(stressFolder) ? "stress"
                : "perf";
            var sanitized = new System.Text.StringBuilder(profile.Length);
            foreach (char c in profile)
                sanitized.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
            profile = sanitized.Length == 0 ? "check" : sanitized.ToString();
            rootOverride = Path.Combine(activity.FilesDir!.AbsolutePath, "Pikro", "acceptance", profile);
        }
#endif

        AppDataRoot.Initialize(
            AndroidAppCapabilities.HasDino ? AppDataRootProductKeys.Ai : AppDataRootProductKeys.Standard,
            activity.FilesDir!.AbsolutePath,
            AppDataRootProfile.Mobile,
            rootOverride);
        // ARCH-07：数据根就绪后立即装配 Logcat 与私有滚动日志文件。
        // 进程级一次性装配：进程存活期间日志门面不关闭（Activity 重建/退出后重进都沿用同一输出端）。
        if (!AppLog.IsInitialized) AppLog.InitializePlatform(AppDataRoot.LogsDirectory, new AndroidLogProvider());
        if (rootOverride != null)
        {
            // 验收/压测是隔离运行：允许装配自检后按需替换端口（APP-07），产品路径不打开该窗口。
            if (!AppBootstrap.IsAcceptanceIsolationActive) _ = AppBootstrap.BeginAcceptanceIsolation("Android 隔离运行");
        }
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        string? isolatedCheck = null;
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        isolatedCheck = intent?.GetStringExtra("pv-check");
#endif
        bool isolatedStress = false;
#if DEBUG || PHOTOVIEWER_BENCHMARK
        isolatedStress = !string.IsNullOrWhiteSpace(intent?.GetStringExtra("pv-stress"));
#endif
        if (string.Equals(isolatedCheck, "color", StringComparison.OrdinalIgnoreCase))
            AndroidSettingsStorage.UseIsolatedProfile("color");
        else if (isolatedStress)
            AndroidSettingsStorage.UseIsolatedProfile("stress");
        else if (isolatedCheck is "zoom" or "input" or "perf" or "background" or "gesture-perf")
        {
            AndroidSettingsStorage.UseIsolatedProfile("input-checks");
            // 手势性能的 normal 场景要固定为「栏位全部可见」的主屏，重复运行不受用户栏位显隐影响。
            if (string.Equals(isolatedCheck, "gesture-perf", StringComparison.Ordinal))
                AndroidShellPreferences.UseIsolatedProfile("gesture-perf");
        }
        else if (string.Equals(isolatedCheck, "rating-perf", StringComparison.OrdinalIgnoreCase))
            AndroidSettingsStorage.UseIsolatedProfile("rating-perf");
        // 液态玻璃验收要核对真实存在的栏底与 EXIF 块：独立档从默认栏位显隐起跑，用户设置不参与。
        else if (string.Equals(isolatedCheck, "glass", StringComparison.OrdinalIgnoreCase))
        {
            AndroidSettingsStorage.UseIsolatedProfile("glass");
            AndroidShellPreferences.UseIsolatedProfile("glass");
        }
#endif
        InitializePlatform(activity);

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        // 内存上限探针（验收）：只读系统退出原因，或接管界面做逐步分配；都不建主界面。
        if (AndroidMemoryCeilingProbe.MaybeReportExitReasons(activity, intent))
        {
            ExitShell(activity, "退出原因报告完成");
            return new View(activity);
        }
        if (AndroidMemoryCeilingProbe.MaybeStart(activity, intent) is { } ceilingView)
            return ceilingView;

        // 性能探针独占一轮：不建共享 VM 与主界面，测完写报告并结束进程（与 Windows/Mac 同流程）。
        var perfProbeFolder = ResolveLaunchPath(intent?.GetStringExtra("pv-perf-probe"));
        if (!string.IsNullOrWhiteSpace(perfProbeFolder))
            return RunPerfProbe(activity, perfProbeFolder, intent?.GetIntExtra("pv-perf-probe-target", 0) ?? 0);
#endif

        EnsureMainViewModel(activity);
        var main = _main ?? throw new InvalidOperationException("共享 MainViewModel 未就绪");
        _session ??= new PhotoLoadSession();
        var session = _session;
        _toolsPresenter = new AndroidToolsPresenter(activity, main);
        NativeWindowPresenter.Initialize(new AndroidNativeWindowPresenter(activity, _settingsPresenter!, _toolsPresenter, main.Tools));

        Logger.LogInformation("[Native] Android 原生壳就绪 (action={Action})", intent?.Action);
        _root?.Dispose();
        _root = new AndroidNativeRootView(activity, main, session);

        // APP-05 外部打开与单实例桥接：启动 Intent/SAF 打开统一投递到本进程通道。
        if (_openRequests is { } externalInbox)
        {
            AppBootstrap.RegisterExternalOpenBridge(
                new ExternalOpenBridge("Android", "AndroidBootstrapActivity→AndroidNativeShell", externalInbox));
        }

        // APP-04：五段装配结束，执行一次注入完整性自检并冻结全局平台策略注册槽。
        AppBootstrap.VerifyAssemblyComplete("Android");
        HandleIntent(intent);
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        AndroidNativeChecks.MaybeStart(activity, main, session, _root, intent?.GetStringExtra("pv-check"));
#endif
#if DEBUG || PHOTOVIEWER_BENCHMARK
        if (intent != null) MaybeStartStress(activity, intent, main, session);
#endif
        return _root;
    }

#if DEBUG || PHOTOVIEWER_BENCHMARK
    /// <summary>
    /// 压测入口：Intent extras（<c>pv-stress</c> / <c>pv-stress-count</c> / <c>pv-stress-mode</c> /
    /// <c>pv-stress-seed</c> / <c>pv-stress-think-ms</c>）映射到共享 <see cref="StressFlipDriver"/> 参数；
    /// 压测日志写数据根私有 <c>logs/stress-flip.jsonl</c>（验收时在独立覆盖根下），
    /// 汇总行补上传统计、<c>/proc/self/status</c> 内存读数与 GC 次数。素材只读，不写回照片文件夹。
    /// </summary>
    /// <param name="activity">宿主 Activity（收尾用）。</param>
    /// <param name="intent">启动 Intent。</param>
    /// <param name="main">共享主 VM。</param>
    /// <param name="session">展示会话。</param>
    private static void MaybeStartStress(Activity activity, Intent intent, MainViewModel main, PhotoLoadSession session)
    {
        var folder = intent.GetStringExtra("pv-stress");
        if (string.IsNullOrWhiteSpace(folder)) return;

        var args = new List<string> { "--pv-stress=" + folder };
        if (intent.HasExtra("pv-stress-count"))
            args.Add("--pv-stress-count=" + intent.GetIntExtra("pv-stress-count", 0));
        var mode = intent.GetStringExtra("pv-stress-mode");
        if (!string.IsNullOrWhiteSpace(mode)) args.Add("--pv-stress-mode=" + mode);
        if (intent.HasExtra("pv-stress-seed"))
            args.Add("--pv-stress-seed=" + intent.GetIntExtra("pv-stress-seed", 0));
        if (intent.HasExtra("pv-stress-think-ms"))
            args.Add("--pv-stress-think-ms=" + intent.GetIntExtra("pv-stress-think-ms", 0));
        if (!StressFlipDriver.TryParseArgs(args, path => ResolveLaunchPath(path) ?? path)) return;

        StressFlipDriver.LogDirectory = AppDataRoot.LogsDirectory;
        AndroidUploadStats.Reset();
        // 压测期间不跑后台特征索引：索引会解 560 缩略图并抢占解码与 CPU，把翻页延迟混成"索引延迟"。
        main.Settings.SimilarityPanelExpanded = false;
        var gc0AtStart = GC.CollectionCount(0);
        var gc2AtStart = GC.CollectionCount(2);
        StressFlipDriver.ExtraSummary = () => AndroidUploadStats.Summary()
            + " " + AndroidProcessMemory.Summary()
            + " gc0Delta=" + (GC.CollectionCount(0) - gc0AtStart)
            + " gc2Delta=" + (GC.CollectionCount(2) - gc2AtStart)
            + " managedMB=" + (GC.GetTotalMemory(false) >> 20);
        // 纹理命中按翻前/翻后计数差判定；与上传统计共用同一份命中累计。
        StressFlipDriver.TextureHitCountProvider = static () => AndroidUploadStats.HitCount;
        // 自动化压测：一轮翻完就结束进程，否则 Activity/隔离库留在前台，下一轮无法从干净进程起跑。
        StressFlipDriver.Completed = () => ExitShell(activity, "压测完成");
        Logger.LogInformation("[Native] 压测启动 (folder={Folder}, flips={Flips}, mode={Mode}, seed={Seed}, thinkMs={ThinkMs})",
            StressFlipDriver.PendingFolderPath, StressFlipDriver.MaxFlips, StressFlipDriver.Mode,
            StressFlipDriver.Seed, StressFlipDriver.ThinkMs);
        StressFlipDriver.MaybeStart(main, session);
    }
#endif

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>
    /// 性能探针：目标长边取屏幕物理长边 × 2（无主图视口可比），跑完写 <c>files/PhotoViewer/perf-probe.txt</c>
    /// 并结束进程；返回一个占位视图交给 <c>SetContentView</c>，不构建用户界面。
    /// </summary>
    /// <param name="activity">宿主 Activity。</param>
    /// <param name="folder">素材目录（只读）。</param>
    /// <returns>占位视图。</returns>
    private static View RunPerfProbe(Activity activity, string folder, int targetOverride)
    {
        var reportDirectory = Path.Combine(activity.FilesDir!.AbsolutePath, "Pikro");
        var reportPath = Path.Combine(reportDirectory, "perf-probe.txt");
        var metrics = activity.Resources?.DisplayMetrics;
        var displayLongEdge = metrics == null ? 1080 : Math.Max(metrics.WidthPixels, metrics.HeightPixels);
        // 默认视口长边 ×2；验收可用 --ei pv-perf-probe-target 指定别的代理目标
        var proxyLongEdge = targetOverride > 0 ? targetOverride : Math.Max(displayLongEdge * 2, 1);
        var decoder = _presentationDecoder ?? new AndroidPresentationDecoder();
        Logger.LogInformation("[PerfProbe] start (folder={Folder}, report={ReportPath}, target={TargetLongEdge}, display={Width}x{Height})",
            folder, reportPath, proxyLongEdge, metrics?.WidthPixels, metrics?.HeightPixels);
        AndroidPerfProbe.RunAsync(folder, reportPath, decoder, proxyLongEdge).ContinueWith(task =>
        {
            if (task.IsFaulted)
            {
                var failure = task.Exception?.GetBaseException();
                if (failure != null)
                    Logger.LogError(failure, "[PerfProbe] 失败 (hr={HResult})", failure.HResult);
                else
                    Logger.LogError("[PerfProbe] 失败");
            }
            else
            {
                Logger.LogInformation("[PerfProbe] done (report={ReportPath})", reportPath);
            }
            ExitShell(activity, "性能探针完成");
        }, TaskScheduler.Default);
        return new View(activity);
    }
#endif

    /// <summary>自动化收尾：关闭 Activity 后结束进程，下一轮从干净进程开始（对齐 Windows 的 Environment.Exit）。</summary>
    /// <param name="activity">宿主 Activity。</param>
    /// <param name="reason">日志用原因。</param>
    internal static void ExitShell(Activity activity, string reason)
    {
        Logger.LogInformation("[Native] 结束进程 (reason={Reason})", reason);
        var handler = new Handler(Looper.MainLooper!);
        handler.Post(() =>
        {
            try { activity.FinishAndRemoveTask(); }
            catch (Exception exception) { Logger.LogWarning(exception, "[Native] Activity 结束失败 (hr={HResult})", exception.HResult); }
            handler.PostDelayed(() => global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid()), 200);
        });
    }

    /// <summary>
    /// 主窗销毁（Activity 真正退出，非配置重建）：释放根视图、共享 VM 与展示会话；
    /// 请求通道与日志门面属进程级，保持开放供同进程重进沿用。
    /// 全部释放路径都幂等，重复调用安全；配置重建时保留 VM，避免丢当前文件夹。
    /// </summary>
    internal static void DisposeMain()
    {
        var root = _root;
        _root = null;
        var main = _main;
        _main = null;
        var session = _session;
        _session = null;

        ApplicationActivityGate.SetActive(false);
        DiskWriteTracker.StopAcceptingNew();
        if (!DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult())
            Logger.LogWarning("[Native] 退出等待写盘超时，放行 (active={Active})", DiskWriteTracker.ActiveCount);

        // APP-06：先释放展示会话，再释放根视图与主视图模型。
        session?.Dispose();
        root?.Dispose();
        main?.Dispose();

        try
        {
            main?.SettingsRepository.FlushAsync().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "[Native] 退出保存设置失败 (hr={HResult})", exception.HResult);
        }

        DecodeScheduler.Shutdown();
        ImageBufferPool.Shutdown();
        MemoryGovernor.Shutdown();
        // 日志门面与请求通道属进程级：Activity 退出后同进程再次进入仍要沿用，由 OS 在进程结束时回收。
    }

    /// <summary>
    /// 建立（或重建）共享 VM：进程级端口一律复用已登记实例，Activity 重建或退出重进都不会再注入新实现。
    /// </summary>
    /// <param name="activity">当前 Activity（提供 ContentResolver）。</param>
    private static void EnsureMainViewModel(Activity activity)
    {
        if (_main != null) return;

        // 上一次真正退出关闭过调度器：同进程重开时先恢复停止源与后台 worker，否则新任务永远排不到执行。
        DecodeScheduler.Restart();
        // 上一次真正退出时关闭过写盘准入闸：同进程重进恢复受理，否则新写盘事务会被零修改拒绝。
        DiskWriteTracker.ResumeAccepting();

        // SHELL-07：Android 实现手机形态；等值写入经装配冻结闸幂等，重建时不会触发冻结异常。
        LayoutCapabilities.PhoneLayoutSupported = true;

        var store = AppBootstrap.SettingsStore ?? new AndroidSettingsStorage();
        AppBootstrap.RegisterSettingsStore(store);
        var settingsRepository = CreateSettingsRepository(store);

        // 打开请求通道先于 VM 建立：外部打开在界面就绪前即可投递，由 OpenCoordinator 顺序消费；
        // 通道跨 Activity 生命周期保留，外部打开桥接登记因此保持等值；进程级通道不随单轮协调器关闭。
        _openRequests ??= new OpenRequestChannel(completeOnCoordinatorDispose: false);

        // 存储访问租约走 Android SAF 实现（校验/补取持久授权）；重建时复用已登记工厂，不再替换全局策略。
        var storageAccess = AppBootstrap.StorageAccessSessionFactory
            ?? new AndroidStorageAccessSessionFactory(
                new AndroidStorageAccessManager(activity.ContentResolver ?? Application.Context.ContentResolver!));

        var viewState = AppBootstrap.ViewStateStore ?? new AndroidViewStateStore();
        AppBootstrap.RegisterViewStateStore(viewState);

        // Activity 退出时内存管家按 APP-06 停探针；同进程重进时用已登记预算源重建，避免准入退化成全放行。
        if (AppBootstrap.MemoryBudgetProvider is { } budget && MemoryGovernor.BudgetBytes == 0)
        {
            AppBootstrap.RegisterMemoryBudgetProvider(budget, AppDataRoot.MemoryEventsPath);
        }

        _main = new MainViewModel(settingsRepository, viewState, _openRequests, storageAccess);
        Logger.LogInformation("[Native] 共享 MainViewModel 就绪");
    }

    /// <summary>
    /// 建立共享设置仓库并在主界面之前完成一次读取：后续 ViewModel、缓存与预算直接消费
    /// <see cref="SettingsRepository.Current"/>。读取本身在后台线程进行，这里只同步等待结果
    /// （SharedPreferences 读取不依赖 UI 线程，不会死锁）。
    /// </summary>
    /// <returns>已完成初始化的设置仓库。</returns>
    /// <param name="store">已登记的设置存储（重建时复用同一实例）。</param>
    private static SettingsRepository CreateSettingsRepository(ISettingsStore store)
    {
        var repository = new SettingsRepository(
            store,
            new AndroidPerformanceBudget(),
            appleKeyboard: false,
            automaticCacheLimit: true);
        try
        {
            repository.InitializeAsync().GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "[Native] 设置仓库初始化失败 (hr={HResult})", exception.HResult);
        }

        Logger.LogInformation("[Native] 设置仓库就绪 (outcome={LoadOutcome}, canCommit={CanCommit}, lastError={LastLoadError})",
            repository.LoadOutcome, repository.CanCommit, repository.LastLoadError);
        return repository;
    }

    /// <summary>
    /// 平台门面与 ONNX 执行提供程序注入。
    /// </summary>
    /// <param name="activity">宿主 Activity。</param>
    private static void InitializePlatform(Activity activity)
    {
        if (_initialized)
        {
            // Activity 重建（字体/语言等）后选择器与设置展示器要指向新实例；旧请求按取消收口。
            _filePicker?.Rebind(activity);
            _settingsPresenter?.Rebind(activity);
            return;
        }

        _initialized = true;
        // 本地存储引用的卷画像必须早于任何引用建立：主存储与外置 SD/USB 按卷特征归类，子项继承。
        AppBootstrap.RegisterStorageProfileProbe(AndroidStorageProfileProbe.Detect);
        AndroidDisplayCapabilities.Detect(activity);
        var dispatcher = new AndroidUiDispatcher();
        dispatcher.InstallSynchronizationContext();
        AppBootstrap.RegisterUiDispatcher(dispatcher);

        var reactiveBuilder = RxAppBuilder.CreateReactiveUIBuilder();
        reactiveBuilder.WithCoreServices();
        reactiveBuilder.WithMainThreadScheduler(dispatcher.MainThreadScheduler);
        reactiveBuilder.BuildApp();

        var filePicker = new AndroidFilePicker(activity);
        AppBootstrap.RegisterFilePicker(filePicker);
        _filePicker = filePicker;
        AppBootstrap.RegisterAppResources(new AndroidAppResourceProvider());
#if PHOTOVIEWER_DINO
        using (var model = AppResources.OpenAsset(PhotoViewer.Core.AI.DinoModelResources.ModelAssetPath))
        {
            Logger.LogInformation("[Native] DINO 模型资源 (available={Available})", model != null);
        }
#endif
        ConfigureHeifFastDecoder();
        AppBootstrap.RegisterHeifDecoder(new AndroidLibHeifDecoder());
        AppBootstrap.RegisterRawDecoder(new AndroidRawDecoderAdapter());
        _presentationDecoder = new AndroidPresentationDecoder();
        AppBootstrap.RegisterPresentationDecoder(_presentationDecoder, new AndroidPresentationEncodingPolicy());
        AppBootstrap.RegisterPerformanceBudget(new AndroidPerformanceBudget());
        AppBootstrap.RegisterMemoryBudgetProvider(new AndroidMemoryBudgetProvider());
        // Android 14+ 前台不再收到 RUNNING_* trim 回调，缓存容量由实测预算推导（忽略用户两项上限）；
        // SHELL-07：Android 实现手机形态，两项作为同一装配口径一次写入。
        AppBootstrap.RegisterLayoutCapabilities(phoneLayout: true, automaticCacheLimit: true);
        // 空闲像素缓冲按预算的 1/8 封顶（模拟器 ~1.1GB 预算 → ~140MB），大图缓冲不长期占着不还。
        long governorBudget = MemoryGovernor.BudgetBytes;
        ImageBufferPool.MaxIdleBytes = governorBudget > 0
            ? Math.Min(512L * 1024 * 1024, governorBudget / 8)
            : 512L * 1024 * 1024;
        AndroidInputDevices.Initialize(activity);
        _settingsPresenter = new AndroidNativeSettingsPresenter(activity);
#if PHOTOVIEWER_DINO
        DinoFeatureExtractor.ConfigureSession(options => options.AppendExecutionProvider_Nnapi());
        AppBootstrap.RegisterInferenceAccelerator(new InferenceAcceleration("NNAPI"));
#endif
        Logger.LogInformation("[Native] 平台门面就绪 (edition={Edition}, dino={Dino})",
            AndroidAppCapabilities.EditionName, AndroidAppCapabilities.HasDino);
    }

    /// <summary>
    /// 配置共享 HEIF 快速解码器：原生库取 APK 的 <c>libpvhevc.so</c>，并发与空闲上下文按移动端收敛。
    /// </summary>
    /// <remarks>
    /// 空闲上下文只留两个；同时解码图像数按内存与核数收窄，全部 YUV 转换共用扣除一核后的 CPU 预算。
    /// 原生库缺失时加载器返回 <see cref="IntPtr.Zero"/>，解码器按不可用处理，HEIF 回落共享 libheif。
    /// </remarks>
    private static void ConfigureHeifFastDecoder()
    {
        var handle = IntPtr.Zero;
        try
        {
            handle = NativeLibrary.Load("libpvhevc.so");
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] pvhevc 加载失败 (hr={HResult})", exception.HResult);
        }

        long budget = new AndroidMemoryBudgetProvider().GetBudgetBytes();
        int contexts = Math.Max(1, System.Environment.ProcessorCount);
        int maxImages = Math.Min(budget < 3L * 1024 * 1024 * 1024 ? 1 : 2, Math.Max(1, contexts - 1));
        int conversionThreads = Math.Max(1, contexts - 1);
        YuvImageConverter.MaxDegreeOfParallelism = conversionThreads;
        YuvImageConverter.ConversionTaskScheduler = new ConcurrentExclusiveSchedulerPair(
            TaskScheduler.Default, conversionThreads).ConcurrentScheduler;
        FastHeifDecoder.Configure(new FastHeifOptions
        {
            LoadLibrary = () => handle,
            MaxConcurrentContexts = contexts,
            MaxCurrentContextsExtra = 2,
            MaxConcurrentImages = maxImages,
            MaxIdleContexts = 2,
        });
        var hardwareHevc = new AndroidHardwareHevcDecoder();
        FastHeifDecoder.ConfigureHardwareDecoder(hardwareHevc);
        Logger.LogInformation("[Native] HEIF 快速解码 (pvhevc={Pvhevc}, hw={Hardware}, contexts={Contexts}, images={Images}, yuvThreads={YuvThreads}, budgetMb={BudgetMb})",
            handle != IntPtr.Zero, hardwareHevc.DescribeSupport(), contexts, maxImages,
            YuvImageConverter.MaxDegreeOfParallelism, budget >> 20);
    }

    /// <summary>
    /// 处理启动/新 Intent：<c>pv-open</c> 验收路径、ACTION_VIEW 与 ACTION_SEND(_MULTIPLE) 的 Uri
    /// 合并为一批投递到共享 <see cref="OpenRequestChannel"/>（OPEN-01），由 <see cref="OpenCoordinator"/> 顺序消费。
    /// </summary>
    /// <param name="intent">系统 Intent。</param>
    public static void HandleIntent(Intent? intent)
    {
        _ = HandleIntentAsync(intent).ContinueWith(
            completed =>
            {
                var failure = completed.Exception?.GetBaseException();
                if (failure != null)
                    Logger.LogError(failure, "[Native] 外部打开请求失败 (hr={HResult})", failure.HResult);
                else
                    Logger.LogError("[Native] 外部打开请求失败");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 解析 Intent 并等待本次请求处理完成（验收据此断言，不靠固定延时）。
    /// 来源映射：<c>pv-open</c>=<see cref="OpenRequestSource.Automation"/>、ACTION_VIEW=<see cref="OpenRequestSource.SystemOpen"/>、
    /// ACTION_SEND(_MULTIPLE)=<see cref="OpenRequestSource.Share"/>；Data/ClipData/EXTRA_STREAM 的 Uri 去重后合并。
    /// </summary>
    /// <param name="intent">系统 Intent。</param>
    internal static async Task HandleIntentAsync(Intent? intent)
    {
        var main = _main;
        if (intent == null || main == null) return;

        var items = new List<IStorageItemRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool automation = false;

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        string? openPath = ResolveLaunchPath(intent.GetStringExtra("pv-open"));
        if (!string.IsNullOrWhiteSpace(openPath))
        {
            try
            {
                IStorageItemRef root = System.IO.Directory.Exists(openPath)
                    ? new AndroidFolderRef(openPath)
                    : new AndroidFileRef(openPath);
                if (seen.Add(root.StorageId.Value)) items.Add(root);
                automation = true;
                Logger.LogInformation("[Native] pv-open (path={Path})", openPath);
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "[Native] pv-open 失败 (hr={HResult})", exception.HResult);
            }
        }
#endif
        if (intent.Action is Intent.ActionView or Intent.ActionSend or Intent.ActionSendMultiple)
        {
            foreach (var uri in CollectIntentUris(intent))
            {
                if (uri == null) continue;
                try
                {
                    var file = await CreateExternalFileAsync(uri).ConfigureAwait(false);
                    if (file != null && seen.Add(file.StorageId.Value)) items.Add(file);
                }
                catch (Exception exception)
                {
                    Logger.LogWarning(exception, "[Native] 外部打开 Uri 解析失败 (hr={HResult})", exception.HResult);
                }
            }
        }

        // 先投递打开请求再处理设置参数：设置 sheet 不被文件夹枚举阻塞（与原行为一致）。
        Task? opening = items.Count > 0
            ? main.OpenCoordinator.PublishAndWaitAsync(
                items, automation ? OpenRequestSource.Automation : SourceForAction(intent.Action))
            : null;
#if DEBUG || PHOTOVIEWER_ACCEPTANCE
        HandleSettingsIntent(intent, main);
#endif
        if (opening != null) await opening;
    }

    /// <summary>Intent Action → 打开来源（ACTION_VIEW 归系统打开，分享归 Share）。</summary>
    private static OpenRequestSource SourceForAction(string? action) => action switch
    {
        Intent.ActionSend or Intent.ActionSendMultiple => OpenRequestSource.Share,
        _ => OpenRequestSource.SystemOpen,
    };

    /// <summary>
    /// 外部打开 Uri → 存储引用。<c>file://</c> 直接回本地路径快路径；<c>content://</c> 在后台线程
    /// 查询真实显示名（DocumentsProvider 投影或通用 <c>_display_name</c>）：MediaStore 这类
    /// 只有数字 documentId 的 Uri 末段不是文件名，不查属性就无法按扩展名判定类型而整条请求被丢弃。
    /// </summary>
    /// <param name="uri">外部传入的 Uri。</param>
    /// <returns>存储引用；Uri 无法转为可读目标时返回 null。</returns>
    private static async Task<IFileRef?> CreateExternalFileAsync(global::Android.Net.Uri uri)
    {
        if (string.Equals(uri.Scheme, ContentResolver.SchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            string? local = uri.Path;
            if (string.IsNullOrEmpty(local)) return null;
            Logger.LogInformation("[Native] 外部打开本地路径 (path={Path})", local);
            return new AndroidFileRef(local);
        }

        var resolver = Application.Context.ContentResolver;
        if (resolver == null) return null;
        return await AndroidFileRef.CreateForContentUriAsync(resolver, uri).ConfigureAwait(false);
    }

#if DEBUG || PHOTOVIEWER_ACCEPTANCE
    /// <summary>验收参数 <c>pv-settings</c> / <c>pv-settings-page</c>：打开设置 sheet 并落到指定分类页。</summary>
    private static void HandleSettingsIntent(Intent intent, MainViewModel main)
    {
        if (intent.GetBooleanExtra("pv-settings", false))
        {
            Logger.LogInformation("[Native] pv-settings：启动后打开设置 sheet（验收）");
            UiDispatcher.Post(() => main.OpenSettingWindow());
        }
        // 验收：设置 sheet 直接落到指定分类页（真机禁用输入注入时用于核对提示行）。
        var settingsPage = intent.GetStringExtra("pv-settings-page");
        if (!string.IsNullOrWhiteSpace(settingsPage))
        {
            Logger.LogInformation("[Native] pv-settings-page (page={Page})", settingsPage);
            new Handler(Looper.MainLooper!).PostDelayed(
                () => AndroidNativeSettingsPresenter.CurrentSheet?.ShowPageForChecks(settingsPage), 700);
        }
    }
#endif

#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
    /// <summary>
    /// 验收路径占位符：<c>@external/…</c> 解析到 App 外部文件目录，<c>@files/…</c> 解析到内部文件目录；
    /// 其他情况按原路径处理。模拟器推送夹具只写入 App 自有目录，不触碰用户照片。
    /// </summary>
    /// <param name="path">原始路径或占位符。</param>
    /// <returns>可访问的绝对路径。</returns>
    private static string? ResolveLaunchPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        const string externalPrefix = "@external/";
        const string filesPrefix = "@files/";
        try
        {
            if (path.StartsWith(externalPrefix, StringComparison.Ordinal))
            {
                var root = Application.Context.GetExternalFilesDir(null)?.AbsolutePath;
                if (root == null) return null;
                return System.IO.Path.Combine(root, path[externalPrefix.Length..]);
            }
            if (path.StartsWith(filesPrefix, StringComparison.Ordinal))
            {
                var root = Application.Context.FilesDir?.AbsolutePath;
                if (root == null) return null;
                return System.IO.Path.Combine(root, path[filesPrefix.Length..]);
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] 启动路径解析失败 (hr={HResult})", exception.HResult);
            return null;
        }
        return path;
    }
#endif

    /// <summary>收集 ACTION_VIEW/SEND/SEND_MULTIPLE 中的文件 Uri。</summary>
    /// <param name="intent">系统 Intent。</param>
    /// <returns>去重后的 Uri。</returns>
    private static IEnumerable<global::Android.Net.Uri> CollectIntentUris(Intent intent)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (intent.Data is { } data && seen.Add(data.ToString()!)) yield return data;
        if (intent.ClipData is { } clip)
        {
            for (int index = 0; index < clip.ItemCount; index++)
            {
                var uri = clip.GetItemAt(index)?.Uri;
                if (uri != null && seen.Add(uri.ToString()!)) yield return uri;
            }
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(global::Android.Net.Uri))) is global::Android.Net.Uri single
                && seen.Add(single.ToString()!)) yield return single;
            if (intent.GetParcelableArrayListExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(global::Android.Net.Uri))) is { } many)
            {
                foreach (var item in many)
                    if (item is global::Android.Net.Uri uri && seen.Add(uri.ToString()!)) yield return uri;
            }
        }
    }
}
