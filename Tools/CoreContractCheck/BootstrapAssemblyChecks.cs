using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhotoViewer.Bootstrap;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// APP-04/APP-05/ARCH-02/ARCH-07 门禁：装配缺项 fail-fast、装配完成冻结与重复覆盖拒绝、
/// 冻结后真实门面保持旧实例、布局口径的冻结语义、私有日志滚动上限、
/// 结构化事件流滚动与关闭，以及共享程序集 <c>Console.Write*</c> 零残留。
/// </summary>
internal static class BootstrapAssemblyChecks
{
    /// <summary>滚动日志单文件上限（与产品口径同为 4 MB，这里刻意收紧到 8 KB 让滚动在测试内必然发生）。</summary>
    private const long RollTestFileBytes = 8 * 1024;

    /// <summary>滚动保留份数。</summary>
    private const int RollTestRetainedFiles = 3;

    public static void Run(Checks c, string root)
    {
        // 子 section 会切换布局/自动缓存口径；无论哪个 section 抛错，结束前都还原到进入时的值，
        // 避免冻结态下被改写的口径污染后续检查或同进程再次执行的装配门禁。
        bool phoneLayout = LayoutCapabilities.PhoneLayoutSupported;
        bool automaticCacheLimit = BitmapLoader.AutomaticCacheLimit;
        try
        {
            c.Section("APP-04/APP-05/ARCH-02 启动装配自检与冻结");
            RunValidationChecks(c);

            // 门禁自包含：不依赖此前用例跑过哪些，缺失的必需端口在这里显式补齐替身。
            TestPlatform.EnsureAllRequiredSlots(AppDataRoot.LogsDirectory);

            var budget = new FixedPerformanceBudget(4242);
            AppBootstrap.RegisterPerformanceBudget(budget);
            var dispatcher = new MarkerDispatcher();
            AppBootstrap.RegisterUiDispatcher(dispatcher);
            var resources = new MarkerResourceProvider("first");
            AppBootstrap.RegisterAppResources(resources);
            var picker = new MarkerPicker("first");
            AppBootstrap.RegisterFilePicker(picker);
            AppBootstrap.RegisterHeifDecoder(new SupportedHeifDecoder());
            AppBootstrap.RegisterRawDecoder(new SupportedRawDecoder());
            var budgetProvider = new FixedBudgetProvider(777);
            AppBootstrap.RegisterMemoryBudgetProvider(budgetProvider, Path.Combine(root, "memory-events.jsonl"));

            RunFreezeChecks(c, budget, dispatcher, resources, picker, budgetProvider);
            RunReentryIdempotencyChecks(c);
            RunAndroidReentryGuardChecks(c);
            RunAcceptanceWindowChecks(c);
            SectionLayoutMutation(c);
            SectionLogRolling(c, root);
            SectionLogRedaction(c, root);
            SectionJsonlSink(c, root);
            RunDecodeSchedulerRestartChecks(c);
            SectionMemoryEvents(c, root);
            SectionConsoleGate(c);
            SectionLogFreeze(c, root);
        }
        catch (Exception exception)
        {
            // 子 section 的意外异常收口为本轮失败，不再向 Program 抛出：避免 Program 的兜底逻辑
            // 在已冻结的装配上重跑整套门禁（重注入必需端口必然被冻结拒绝，反而掩盖真实失败）。
            c.Fail("装配门禁执行", exception.ToString());
        }
        finally
        {
            RestoreLayoutState(phoneLayout, automaticCacheLimit);
        }
    }

    /// <summary>把布局口径还原到进入门禁时的值；冻结态下经验收隔离窗口写入。</summary>
    private static void RestoreLayoutState(bool phoneLayout, bool automaticCacheLimit)
    {
        try
        {
            if (LayoutCapabilities.PhoneLayoutSupported == phoneLayout
                && BitmapLoader.AutomaticCacheLimit == automaticCacheLimit)
            {
                return;
            }

            using var window = AppBootstrap.IsFrozen && !AppBootstrap.IsAcceptanceIsolationActive
                ? AppBootstrap.BeginAcceptanceIsolation("CoreContractCheck 布局口径还原")
                : null;
            LayoutCapabilities.PhoneLayoutSupported = phoneLayout;
            BitmapLoader.AutomaticCacheLimit = automaticCacheLimit;
        }
        catch (Exception exception)
        {
            Console.WriteLine("[BootstrapAssemblyChecks] 还原布局口径失败：" + exception.Message);
        }
    }

    private static void RunValidationChecks(Checks c)
    {
        var required = AppBootstrap.RequiredSlotsView;
        try
        {
            AppBootstrap.ValidateAssembly(EmptySnapshot());
            c.Fail("必需端口全缺时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("必需端口全缺时一次性列出全部缺项", required.Count, exception.MissingSlots.Count);
            c.True("缺项异常是明确的启动失败类型", exception is InvalidOperationException);
        }

        try
        {
            AppBootstrap.ValidateAssembly(FullSnapshot() with { PresentationEncodingPolicy = null });
            c.Fail("缺编码策略时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("缺一项时只点名该端口", 1, exception.MissingSlots.Count);
            c.Equal("缺项消息点名具体端口", AppPlatformSlot.PresentationEncodingPolicy, exception.MissingSlots[0]);
        }

        try
        {
            AppBootstrap.ValidateAssembly(FullSnapshot() with { ExternalOpenBridge = null });
            c.Fail("缺外部打开桥接时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("外部打开桥接按必需项参与校验", AppPlatformSlot.ExternalOpenBridge, exception.MissingSlots[0]);
        }

        try
        {
            AppBootstrap.ValidateAssembly(FullSnapshot() with { LogSinkReady = false });
            c.Fail("日志输出端缺失时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("日志输出端按必需项参与校验", AppPlatformSlot.LogSink, exception.MissingSlots[0]);
        }

        var report = AppBootstrap.ValidateAssembly(FullSnapshot());
        c.Equal("必需端口齐全时校验通过", 0, report.MissingRequired.Count);
        c.Equal("推理加速缺失按可选回退登记", AppPlatformSlot.InferenceAccelerator, report.OptionalFallbacks[0]);
        c.Equal("逐槽结论覆盖全部注册端口", Enum.GetValues<AppPlatformSlot>().Length, report.Slots.Count);
        c.True("必需端口清单包含外部打开桥接", required.Contains(AppPlatformSlot.ExternalOpenBridge));
        c.True("必需端口清单是只读视图", required is not AppPlatformSlot[]);
    }

    private static void RunFreezeChecks(
        Checks c,
        FixedPerformanceBudget budget,
        MarkerDispatcher dispatcher,
        MarkerResourceProvider resources,
        MarkerPicker picker,
        FixedBudgetProvider budgetProvider)
    {
        var report = AppBootstrap.VerifyAssemblyComplete("CoreContractCheck");
        c.True("装配自检通过后冻结端口", report.Frozen);
        c.True("装配门面报告冻结状态", AppBootstrap.IsFrozen);
        c.True("日志输出端随装配一同冻结", AppLog.IsFrozen);
        c.Equal("产品装配无缺项", 0, report.MissingRequired.Count);

        try
        {
            AppBootstrap.RegisterUiDispatcher(new MarkerDispatcher());
            c.Fail("冻结后再次注入抛错", "冻结后仍允许替换全局策略端口");
        }
        catch (InvalidOperationException exception)
        {
            c.True("冻结后再次注入抛错", exception.GetType() == typeof(InvalidOperationException));
        }

        // 真实门面：抛错后旧实例仍生效，且不留下半替换状态。
        c.True("性能预算拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterPerformanceBudget(new FixedPerformanceBudget(9))));
        c.Equal("性能预算旧读数未被改写", 4242, PerformanceBudget.AppMemoryLimitMB);
        c.True("性能预算引用未变", ReferenceEquals(PerformanceBudget.Current, budget));

        c.True("UI 调度器拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterUiDispatcher(new MarkerDispatcher())));
        var dispatched = dispatcher.Calls;
        UiDispatcher.CheckAccess();
        c.Equal("UI 调度器仍是旧实现", dispatched + 1, dispatcher.Calls);

        c.True("资源提供器拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterAppResources(new MarkerResourceProvider("second"))));
        c.Equal("资源提供器仍是旧实现", "first", MarkerResourceProvider.ReadTag(AppResources.OpenAsset("models/probe")));

        c.True("文件选择器拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterFilePicker(new MarkerPicker("second"))));
        c.True("文件选择器门面直接替换被拒绝", ThrowsInvalidOperation(
            () => FilePicker.Initialize(new MarkerPicker("third"))));
        c.Equal("文件选择器门面仍是旧实现", "first",
            FilePicker.PickFolderAsync("probe").GetAwaiter().GetResult() is MarkerFolder folder ? folder.Tag : "missing");

        c.True("HEIF 后端拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterHeifDecoder(new TestPlatform.AssemblyDoubleHeifDecoder())));
        c.True("HEIF 旧后端仍可用", HeifLoader.IsSupported);

        c.True("RAW 后端拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterRawDecoder(new TestPlatform.AssemblyDoubleRawDecoder())));
        c.True("RAW 旧后端仍可用", RawLoader.IsSupported);

        c.True("内存预算拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterMemoryBudgetProvider(new FixedBudgetProvider(888))));
        c.Equal("内存预算旧读数未被改写", 777L, MemoryGovernor.BudgetBytes);
        c.True("内存管家持有旧预算源", ReferenceEquals(budgetProvider, AppBootstrap.MemoryBudgetProvider));

        var decoderBefore = AppBootstrap.PresentationDecoder;
        var policyBefore = AppBootstrap.PresentationEncodingPolicy;
        c.True("解码器与编码策略整体拒绝", ThrowsInvalidOperation(() => AppBootstrap.RegisterPresentationDecoder(
            new TestPlatform.AssemblyDoublePresentationDecoder(),
            new TestPlatform.AssemblyDoubleEncodingPolicy())));
        c.True("解码器端口未半替换", ReferenceEquals(decoderBefore, AppBootstrap.PresentationDecoder));
        c.True("编码策略端口未半替换", ReferenceEquals(policyBefore, AppBootstrap.PresentationEncodingPolicy));

        var bridge = AppBootstrap.ExternalOpenBridge;
        c.True("外部打开桥接已登记", bridge is { Inbox: not null });
        c.True("外部打开桥接描述可追溯", bridge is { Platform.Length: > 0, Wiring.Length: > 0 });
    }

    private static void RunReentryIdempotencyChecks(Checks c)
    {
        c.Section("APP-04 同进程二次进入（Activity/场景重建）的等值登记");
        var replacements = AppBootstrap.PostFreezeReplacementCount;
        var bridge = AppBootstrap.ExternalOpenBridge!;
        var sameBridge = new ExternalOpenBridge(bridge.Platform, bridge.Wiring, bridge.Inbox);
        c.True("重建重复登记等值外部桥接不抛错", !ThrowsAny(
            () => AppBootstrap.RegisterExternalOpenBridge(sameBridge)));
        c.Equal("等值登记不计入冻结后替换", replacements, AppBootstrap.PostFreezeReplacementCount);

        var layout = AppBootstrap.LayoutCapabilities!;
        c.True("重建重复登记等值布局口径不抛错", !ThrowsAny(
            () => AppBootstrap.RegisterLayoutCapabilities(layout.PhoneLayout, layout.AutomaticCacheLimit)));
        c.Equal("等值布局口径不改变实际值", layout, AppBootstrap.LayoutCapabilities);

        var store = AppBootstrap.SettingsStore!;
        c.True("重建复用同一设置存储不抛错", !ThrowsAny(() => AppBootstrap.RegisterSettingsStore(store)));
        var viewState = AppBootstrap.ViewStateStore!;
        c.True("重建复用同一界面状态存储不抛错", !ThrowsAny(() => AppBootstrap.RegisterViewStateStore(viewState)));
        var access = AppBootstrap.StorageAccessSessionFactory!;
        c.True("重建复用同一访问会话工厂不抛错", !ThrowsAny(
            () => AppBootstrap.RegisterStorageAccessSessionFactory(access)));

        c.True("换绑到新外部通道仍被拒绝", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterExternalOpenBridge(
                new ExternalOpenBridge(bridge.Platform, bridge.Wiring, new object()))));
    }

    private static void RunAndroidReentryGuardChecks(Checks c)
    {
        c.Section("APP-04 Android 同进程重进的进程级/Activity 级拆分");
        var repoRoot = FindRepoRoot();
        if (repoRoot == null)
        {
            c.Fail("定位仓库根目录", "未找到含 PhotoViewer/PhotoViewer.csproj 的祖先目录");
            return;
        }

        var path = Path.Combine(repoRoot, "PhotoViewer.Android", "Native", "AndroidNativeShell.cs");
        if (!File.Exists(path))
        {
            c.Fail("Android 原生壳源文件", "缺失 AndroidNativeShell.cs");
            return;
        }

        var text = File.ReadAllText(path);
        c.True("Activity 退出不关闭进程级日志门面", !text.Contains("AppLog.Shutdown", StringComparison.Ordinal));
        c.True("重建复用强类型访问会话工厂",
            text.Contains("AppBootstrap.StorageAccessSessionFactory", StringComparison.Ordinal));
        c.True("重建复用强类型设置存储",
            text.Contains("AppBootstrap.SettingsStore", StringComparison.Ordinal));
        c.True("重建复用强类型界面状态存储",
            text.Contains("AppBootstrap.ViewStateStore", StringComparison.Ordinal));
        c.True("重建路径复用同一进程级打开请求通道",
            text.Contains("_openRequests ??= new OpenRequestChannel(completeOnCoordinatorDispose: false)",
                StringComparison.Ordinal));
        c.True("Activity 退出关闭磁盘写入准入闸", text.Contains("DiskWriteTracker.StopAcceptingNew()", StringComparison.Ordinal));
        c.True("同进程重进恢复磁盘写入准入闸", text.Contains("DiskWriteTracker.ResumeAccepting()", StringComparison.Ordinal));
        c.True("文件选择器按当前 Activity 重绑", text.Contains("_filePicker?.Rebind(activity)", StringComparison.Ordinal));
    }

    private static void SectionJsonlSink(Checks c, string root)
    {
        c.Section("ARCH-07 结构化事件流的超限策略");
        var directory = Path.Combine(root, "jsonl-sink");
        using var sink = new RollingLogFile(
            directory, "events.jsonl", RollTestFileBytes, RollTestRetainedFiles, dropOversizedRecords: true);
        c.True("事件流标记为超限整条丢弃", sink.DropOversizedRecords);

        var padding = new string('a', 6000);
        sink.Write("{\"evt\":\"ok\",\"pad\":\"" + padding + "\"}");
        sink.Write(new string('x', (int)RollTestFileBytes * 2));
        sink.Flush();
        // 先关闭写入端再读当前文件：Windows 上写入句柄存活时，只请求 FileShare.Read 的默认读取会共享冲突。
        sink.Dispose();

        var text = File.ReadAllText(sink.CurrentPath);
        c.True("超长但仍可容纳的记录完整写入", text.Contains(padding, StringComparison.Ordinal));
        c.True("结构化事件流不使用省略号截断", !text.Contains("…", StringComparison.Ordinal));
        var lines = File.ReadAllLines(sink.CurrentPath).Where(line => line.Length > 0).ToArray();
        c.Equal("超限单条记录整条丢弃", 1, lines.Length);
        c.True("遗留记录仍是完整 JSON",
            lines.Length == 1 && lines[0].StartsWith("{\"evt\":\"ok\"", StringComparison.Ordinal) && lines[0].EndsWith("}", StringComparison.Ordinal));
    }

    private static void RunDecodeSchedulerRestartChecks(Checks c)
    {
        c.Section("DEC-01 调度器关闭后同进程重建");
        DecodeScheduler.Shutdown();
        DecodeScheduler.Restart();

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DecodeScheduler.Submit("bootstrap/scheduler-restart", DecodePriority.P1_HighValue, _ =>
        {
            completed.TrySetResult();
            return Task.CompletedTask;
        });
        c.True("关闭后 Restart 可重新调度并完成新任务", completed.Task.Wait(TimeSpan.FromSeconds(5)));

        // 运行态重复调用是幂等空操作，不得丢掉已在途/已排队的执行能力。
        DecodeScheduler.Restart();
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DecodeScheduler.Submit("bootstrap/scheduler-restart-idempotent", DecodePriority.P1_HighValue, _ =>
        {
            again.TrySetResult();
            return Task.CompletedTask;
        });
        c.True("运行态重复 Restart 不影响后续调度", again.Task.Wait(TimeSpan.FromSeconds(5)));
    }

    private static void RunAcceptanceWindowChecks(Checks c)
    {
        var before = AppBootstrap.PostFreezeReplacementCount;
        var current = AppBootstrap.LayoutCapabilities!;
        using (AppBootstrap.BeginAcceptanceIsolation("CoreContractCheck 装配门禁"))
        {
            c.True("隔离运行可打开验收窗口", AppBootstrap.IsAcceptanceIsolationActive);
            AppBootstrap.RegisterLayoutCapabilities(!current.PhoneLayout, !current.AutomaticCacheLimit);
            c.Equal("验收窗口内允许替换端口", before + 1, AppBootstrap.PostFreezeReplacementCount);
            // 还原到冻结时的口径，后续用例从一致状态起跑。
            AppBootstrap.RegisterLayoutCapabilities(current.PhoneLayout, current.AutomaticCacheLimit);
        }

        c.True("窗口关闭后仍是冻结状态", AppBootstrap.IsFrozen);
        c.True("窗口关闭后不再允许替换端口", ThrowsInvalidOperation(
            () => AppBootstrap.RegisterLayoutCapabilities(!current.PhoneLayout, !current.AutomaticCacheLimit)));
    }

    private static void SectionLayoutMutation(Checks c)
    {
        c.Section("APP-05 布局与自动缓存策略的冻结语义");
        var phone = LayoutCapabilities.PhoneLayoutSupported;
        c.True("冻结后手机布局开关不可写", ThrowsInvalidOperation(() => LayoutCapabilities.PhoneLayoutSupported = !phone));
        c.Equal("手机布局开关保持原值", phone, LayoutCapabilities.PhoneLayoutSupported);

        var automatic = BitmapLoader.AutomaticCacheLimit;
        c.True("冻结后自动缓存开关不可写", ThrowsInvalidOperation(() => BitmapLoader.AutomaticCacheLimit = !automatic));
        c.Equal("自动缓存开关保持原值", automatic, BitmapLoader.AutomaticCacheLimit);

        using (AppBootstrap.BeginAcceptanceIsolation("CoreContractCheck 布局口径"))
        {
            LayoutCapabilities.PhoneLayoutSupported = !phone;
            BitmapLoader.AutomaticCacheLimit = !automatic;
            var record = AppBootstrap.LayoutCapabilities!;
            c.Equal("验收窗口内手机布局开关可写", !phone, LayoutCapabilities.PhoneLayoutSupported);
            c.Equal("验收窗口内自动缓存开关可写", !automatic, BitmapLoader.AutomaticCacheLimit);
            c.True("装配口径与手机布局实际值一致", record.PhoneLayout == LayoutCapabilities.PhoneLayoutSupported);
            c.True("装配口径与自动缓存实际值一致", record.AutomaticCacheLimit == BitmapLoader.AutomaticCacheLimit);

            LayoutCapabilities.PhoneLayoutSupported = phone;
            BitmapLoader.AutomaticCacheLimit = automatic;
        }

        c.True("窗口关闭后手机布局开关再次不可写",
            ThrowsInvalidOperation(() => LayoutCapabilities.PhoneLayoutSupported = !phone));
        c.Equal("手机布局开关回到冻结前的值", phone, LayoutCapabilities.PhoneLayoutSupported);
        c.True("窗口关闭后自动缓存开关再次不可写",
            ThrowsInvalidOperation(() => BitmapLoader.AutomaticCacheLimit = !automatic));
        c.Equal("自动缓存开关回到冻结前的值", automatic, BitmapLoader.AutomaticCacheLimit);
    }

    private static void SectionLogRolling(Checks c, string root)
    {
        c.Section("ARCH-07 私有日志滚动与故障隔离");
        var directory = Path.Combine(root, "log-roll");
        using (var sink = new RollingLogFile(directory, "roll.log", RollTestFileBytes, RollTestRetainedFiles))
        {
            var line = new string('x', 200);
            for (var index = 0; index < 400; index++) sink.Write(index + " " + line);
            sink.Flush();

            var paths = sink.GetRetainedPaths();
            c.True("滚动后保留份数受控", paths.Count <= RollTestRetainedFiles, $"实际保留 {paths.Count} 份");
            var oversized = paths.Where(path => new FileInfo(path).Length > RollTestFileBytes).ToArray();
            c.Equal("每个日志文件都不超过单文件上限", 0, oversized.Length);
            var total = paths.Sum(path => new FileInfo(path).Length);
            c.True("日志目录总量受上限约束",
                total <= RollTestFileBytes * RollTestRetainedFiles,
                $"总量 {total} 字节超过 {RollTestFileBytes * RollTestRetainedFiles}");
            c.True("滚动后仍有当前文件", File.Exists(sink.CurrentPath));
        }

        // 只保留一份：滚动必须截断当前文件，而不是继续追加越界。
        var singleDirectory = Path.Combine(root, "log-roll-single");
        using (var single = new RollingLogFile(singleDirectory, "single.log", RollTestFileBytes, 1))
        {
            var line = new string('y', 300);
            for (var index = 0; index < 200; index++) single.Write(index + " " + line);
            single.Flush();
            c.Equal("单份保留时目录内只有一个文件", 1, single.GetRetainedPaths().Count);
            c.True("单份保留时当前文件不越界",
                new FileInfo(single.CurrentPath).Length <= RollTestFileBytes,
                $"实际 {new FileInfo(single.CurrentPath).Length} 字节");
        }

        // 单条记录本身超过单文件上限：按字节截断，文件仍受上限约束。
        var hugeDirectory = Path.Combine(root, "log-roll-huge");
        using (var huge = new RollingLogFile(hugeDirectory, "huge.log", RollTestFileBytes, RollTestRetainedFiles))
        {
            huge.Write(new string('z', (int)RollTestFileBytes * 4));
            huge.Flush();
            c.True("单条超限记录被截断到单文件上限内",
                new FileInfo(huge.CurrentPath).Length <= RollTestFileBytes,
                $"实际 {new FileInfo(huge.CurrentPath).Length} 字节");
        }

        // 热路径缓冲：信息级写入不逐行刷盘，警告级/显式刷盘/释放时立即落盘。
        var bufferDirectory = Path.Combine(root, "log-buffer");
        using (var buffered = new RollingLogFile(bufferDirectory, "buffer.log", RollTestFileBytes, RollTestRetainedFiles))
        {
            buffered.Write("info-buffered", flushImmediately: false);
            c.Equal("信息级写入不逐行刷盘", 0L, new FileInfo(buffered.CurrentPath).Length);
            c.True("缓冲字节计入逻辑大小", buffered.CurrentFileBytes > 0);
            buffered.Write("warn-immediate", flushImmediately: true);
            var flushedSize = new FileInfo(buffered.CurrentPath).Length;
            c.True("警告级写入立即落盘", flushedSize > 0);
            buffered.Write("info-tail", flushImmediately: false);
            c.Equal("后续信息级写入继续缓冲", flushedSize, new FileInfo(buffered.CurrentPath).Length);
            buffered.Flush();
            c.True("显式刷盘落盘缓冲内容", new FileInfo(buffered.CurrentPath).Length > flushedSize);
            var bufferedText = string.Join('\n', ReadSharedLines(buffered.CurrentPath));
            c.True("缓冲与刷盘内容完整",
                bufferedText.Contains("info-buffered", StringComparison.Ordinal)
                && bufferedText.Contains("warn-immediate", StringComparison.Ordinal)
                && bufferedText.Contains("info-tail", StringComparison.Ordinal));
        }

        var providerDirectory = Path.Combine(root, "log-buffer-provider");
        using (var provider = new AppLogFileProvider(providerDirectory, "provider.log", RollTestFileBytes, RollTestRetainedFiles))
        {
            var logger = provider.CreateLogger("CoreContractCheck.LogBuffer");
            logger.LogInformation("info-line");
            c.Equal("文件输出端信息级走缓冲", 0L, new FileInfo(provider.File.CurrentPath).Length);
            logger.LogWarning("warn-line");
            var afterWarning = new FileInfo(provider.File.CurrentPath).Length;
            c.True("文件输出端警告级立即落盘", afterWarning > 0);
            logger.LogError(new InvalidOperationException("probe"), "error-line");
            c.True("文件输出端错误级立即落盘", new FileInfo(provider.File.CurrentPath).Length > afterWarning);
        }

        // 释放时必须冲刷尚未落盘的信息级缓冲。
        var disposeDirectory = Path.Combine(root, "log-buffer-dispose");
        var pending = new RollingLogFile(disposeDirectory, "dispose.log", RollTestFileBytes, RollTestRetainedFiles);
        pending.Write("buffered-until-dispose", flushImmediately: false);
        c.Equal("释放前未刷盘的信息级写入仍在缓冲", 0L, new FileInfo(pending.CurrentPath).Length);
        pending.Dispose();
        c.True("释放时冲刷缓冲日志", new FileInfo(pending.CurrentPath).Length > 0);

        // 关闭后不得重开文件。
        var closedDirectory = Path.Combine(root, "log-roll-closed");
        var closed = new RollingLogFile(closedDirectory, "closed.log", RollTestFileBytes, RollTestRetainedFiles);
        closed.Write("before-close");
        closed.Dispose();
        c.True("关闭后状态可见", closed.IsDisposed);
        File.Delete(closed.CurrentPath);
        closed.Write("after-close");
        c.True("关闭后写入不重开文件", !File.Exists(closed.CurrentPath));

        // 不可写目录：写入端必须静默降级，绝不把异常抛回业务流程。
        var blockedRoot = Path.Combine(root, "log-blocked");
        Directory.CreateDirectory(blockedRoot);
        var blockedFile = Path.Combine(blockedRoot, "not-a-directory");
        File.WriteAllText(blockedFile, "x");
        using var brokenSink = new RollingLogFile(Path.Combine(blockedFile, "logs"));
        c.True("日志目录不可写时不抛异常", !ThrowsAny(() =>
        {
            brokenSink.Write("boom");
            brokenSink.Write(new string('y', 500));
        }));
    }

    // 在全局装配冻结前调用真实启动入口，验证私有目录、平台桥及编译期诊断开关。
    internal static void CheckNativeStartupLogs(Checks c, string root)
    {
        c.Section("ARCH-07 原生启动日志");
        var directory = Path.Combine(root, "native-logs");
        var platform = new CapturingLogProvider();
        var nativePath = Path.Combine(directory, "native-startup.log");
        const string marker = "Client-保密样片";
        string file = Path.Combine(root, marker + ".ARW");
        AppLog.InitializePlatform(directory, platform);
        try
        {
            int evaluations = 0;
            PhotoViewer.Windows.Native.NativeStartupLog.BeginSession([file], nativePath);
            PhotoViewer.Windows.Native.NativeStartupLog.Write($"{file} {++evaluations}");
            PhotoViewer.iOS.BootTrace.Mark($"{file} {++evaluations}");
            PhotoViewer.Windows.Native.NativeStartupLog.Fail("打开 " + file,
                new IOException("失败 " + file, new FileNotFoundException(marker, file)));
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
            c.Equal("诊断构建保留两端启动里程碑", 2, evaluations);
            c.True("WinUI 诊断文件可用于跨 COM 取证", File.ReadAllText(nativePath).Contains(marker));
            c.True("诊断平台桥保留明细", platform.Lines.Any(line => line.Contains(marker)));
#else
            c.Equal("正式版不求值启动诊断插值", 0, evaluations);
            c.True("正式版无独立 WinUI 原文日志", !File.Exists(nativePath));
            var fileText = string.Join('\n', ReadSharedLines(Path.Combine(directory, "app.log")));
            var platformText = string.Join('\n', platform.Lines);
            foreach (var (name, text) in new[] { ("私有文件", fileText), ("平台桥", platformText) })
            {
                c.True(name + "隐藏命令行、阶段与嵌套异常中的客户名", !text.Contains(marker) && !text.Contains(root));
                c.True(name + "保留启动参数计数和错误类型", text.Contains("arguments=1") &&
                    text.Contains("IOException") && text.Contains("FileNotFoundException"));
            }
#endif
        }
        finally
        {
            // 切回套件共用的日志目录并释放此用例的双输出端。
            TestPlatform.InitializeTestLog(AppDataRoot.LogsDirectory);
        }
    }

    private enum LogStage { MetadataLoad }

    private static void SectionLogRedaction(Checks c, string root)
    {
        c.Section("ARCH-07 共享派发边界脱敏（文件与平台双输出端）");
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        const bool expectedDefaultRedaction = false;
#else
        const bool expectedDefaultRedaction = true;
#endif
        c.Equal("默认脱敏开关随构建构型", expectedDefaultRedaction, AppLog.DefaultRedactUserDetails);

        // 正式 Release 口径：共享派发边界脱敏，文件与平台输出端都不得看到原始路径/文件名/异常明细。
        var directory = Path.Combine(root, "log-redaction");
        var fileProvider = new AppLogFileProvider(directory);
        var platformSink = new CapturingLogProvider();
        var factory = new AppLogFactory(LogLevel.Information, redactUserDetails: true);
        c.True("工厂暴露共享脱敏开关", factory.RedactUserDetails);
        factory.AddProvider(fileProvider);
        factory.AddProvider(platformSink);
        var logger = factory.CreateLogger("CoreContractCheck.LogRedaction");

        var innerMissing = new FileNotFoundException(
            "Missing D:\\Clients\\Bob\\DSC001.ARW", @"D:\Clients\Bob\DSC001.ARW");
        var outerIo = new IOException("Outer C:\\Users\\Alice\\Wedding\\secret.jpg", innerMissing);
        var storage = new StorageException(
            StorageError.ObjectGone, "目标不存在: /Users/carol/Clients/shoot.heic", outerIo);

        logger.LogWarning(
            storage,
            "加载失败 stage={Stage} file={FileName} path={Path} tier={Tier} count={Count} elapsedMs={ElapsedMs}",
            LogStage.MetadataLoad,
            "secret.jpg",
            @"C:\Users\Alice\Wedding\secret.jpg",
            StorageAccessTier.RemovableUsb,
            42,
            125);

        var rawWindows = @"D:\Clients\Alice\Portrait_01.jpg";
        var rawUnix = "/Users/alice/Photos/Client_02.ARW";
        var rawUri = "content://com.android.externalstorage.documents/document/primary:DCIM/Client_03.jpg";
        logger.LogError($"打开失败 path1={rawWindows} path2={rawUnix} uri={rawUri}");
        logger.LogError("打开失败 path1={Path1} path2={Path2} uri={Uri}", rawWindows, rawUnix, rawUri);
        var customer = "林先生 私人写真";
        logger.LogWarning($"读取失败 D:\\Photos\\{customer}\\样片 01.RWZ");
        logger.LogWarning("处理 {Stage} 失败，耗时 {Elapsed:F1}ms", customer, 12.5);
        var other = new IOException("sensitive");
        other.Data["pv.error_code"] = customer;
        logger.LogError(other, "任务失败，重试 {Retries} 次", 3);

        var filePath = fileProvider.File.CurrentPath;
        factory.Dispose();
        var fileText = string.Join('\n', ReadSharedLines(filePath));
        var platformText = string.Join('\n', platformSink.Lines);
        c.True("文件输出端确实写入记录", fileText.Length > 0);
        c.True("平台输出端确实收到记录", platformText.Length > 0);

        var forbidden = new[]
        {
            "Alice", "Bob", "carol", "Wedding", "Clients", "secret.jpg", "DSC001.ARW",
            "shoot.heic", "Portrait_01.jpg", "Client_02.ARW", "Client_03.jpg", "D:\\", "/Users/",
            "林先生", "私人写真", "样片", "01.RWZ",
        };
        foreach (var sinkName in new[] { "文件", "平台" })
        {
            var text = sinkName == "文件" ? fileText : platformText;
            foreach (var token in forbidden)
            {
                c.True($"{sinkName}输出端不泄露 {token}",
                    !text.Contains(token, StringComparison.Ordinal),
                    $"{sinkName}输出端泄露了 {token}");
            }
        }

        var preserved = new[]
        {
            "Warn", "Error", "CoreContractCheck.LogRedaction",
            "加载失败", "打开失败", "stage=MetadataLoad", "<redacted>",
            "tier=RemovableUsb", "count=42", "elapsedMs=125",
            "StorageException(ObjectGone)", "IOException", "FileNotFoundException",
            "path1=", "path2=", "uri=",
            "12.5ms", "重试 3 次",
        };
        foreach (var sinkName in new[] { "文件", "平台" })
        {
            var text = sinkName == "文件" ? fileText : platformText;
            foreach (var token in preserved)
            {
                c.True($"{sinkName}输出端保留安全诊断信息 {token}",
                    text.Contains(token, StringComparison.Ordinal),
                    $"{sinkName}输出端缺少 {token}");
            }
        }

        // 显式诊断模式：开放 Debug 并保留完整文件名、路径与原始异常链明细。
        var diagnosticDirectory = Path.Combine(root, "log-redaction-diagnostic");
        var diagnosticFileProvider = new AppLogFileProvider(diagnosticDirectory);
        var diagnosticPlatformSink = new CapturingLogProvider();
        var diagnosticFactory = new AppLogFactory(LogLevel.Debug, redactUserDetails: false);
        c.True("显式诊断模式关闭共享脱敏", !diagnosticFactory.RedactUserDetails);
        diagnosticFactory.AddProvider(diagnosticFileProvider);
        diagnosticFactory.AddProvider(diagnosticPlatformSink);
        var diagnosticLogger = diagnosticFactory.CreateLogger("CoreContractCheck.LogRedactionDiagnostic");

        var diagnosticInner = new FileNotFoundException(
            "Missing D:\\Clients\\Bob\\DSC001.ARW", @"D:\Clients\Bob\DSC001.ARW");
        var diagnosticOuter = new IOException("Outer C:\\Users\\Alice\\Wedding\\secret.jpg", diagnosticInner);
        diagnosticLogger.LogDebug(
            diagnosticOuter,
            "诊断模式 {FileName} {Path}",
            "secret.jpg",
            @"C:\Users\Alice\Wedding\secret.jpg");

        var diagnosticPath = diagnosticFileProvider.File.CurrentPath;
        diagnosticFactory.Dispose();
        var diagnosticFileText = string.Join('\n', ReadSharedLines(diagnosticPath));
        var diagnosticPlatformText = string.Join('\n', diagnosticPlatformSink.Lines);

        var diagnosticExpectations = new[]
        {
            "Debug", "CoreContractCheck.LogRedactionDiagnostic", "诊断模式",
            "secret.jpg", @"C:\Users\Alice\Wedding\secret.jpg",
            "Outer C:\\Users\\Alice\\Wedding\\secret.jpg",
            "Missing D:\\Clients\\Bob\\DSC001.ARW",
        };
        foreach (var sinkName in new[] { "文件", "平台" })
        {
            var text = sinkName == "文件" ? diagnosticFileText : diagnosticPlatformText;
            foreach (var token in diagnosticExpectations)
            {
                c.True($"诊断模式{sinkName}输出端保留完整明细 {token}",
                    text.Contains(token, StringComparison.Ordinal),
                    $"诊断模式{sinkName}输出端缺少 {token}");
            }
        }
    }

    private static void SectionMemoryEvents(Checks c, string root)
    {
        c.Section("MEM-06 / ARCH-07 内存事件流滚动与关闭");
        var path = Path.Combine(root, "memory-events.jsonl");
        c.True("内存事件流落在指定文件", File.Exists(path));
        var lines = ReadSharedLines(path);
        c.True("初始化即落一条快照", lines.Length >= 1);
        var first = lines.Length > 0 ? lines[0] : string.Empty;
        c.True("事件流保持 JSONL 结构",
            first.StartsWith("{\"ts\":\"", StringComparison.Ordinal)
            && first.Contains("\"evt\":\"init\"", StringComparison.Ordinal)
            && first.Contains("\"level\":", StringComparison.Ordinal)
            && first.Contains("\"reason\":", StringComparison.Ordinal));
        c.True("事件流单行以 JSON 结束", first.EndsWith("]}", StringComparison.Ordinal));

        var sizeBefore = new FileInfo(path).Length;
        MemoryGovernor.Shutdown();
        c.Equal("关闭后事件流不再增长", sizeBefore, new FileInfo(path).Length);

        // 事件流与日志文件同属滚动写入器：隔离窗口内再注入一次即可继续写（常规运行已冻结）。
        using (AppBootstrap.BeginAcceptanceIsolation("CoreContractCheck 内存事件流"))
        {
            AppBootstrap.RegisterMemoryBudgetProvider(new FixedBudgetProvider(777), path);
        }

        c.True("重新注入后可继续写事件流",
            new FileInfo(path).Length > sizeBefore);

        // 裸文件名（Android/iOS 历史调用口径）：登记前规范化到数据根 logs/，不得在登记后抛参数异常。
        using (AppBootstrap.BeginAcceptanceIsolation("CoreContractCheck 裸文件名事件流"))
        {
            c.True("裸文件名事件流不抛参数异常", !ThrowsAny(
                () => AppBootstrap.RegisterMemoryBudgetProvider(
                    new FixedBudgetProvider(777), "bare-memory-events.jsonl")));
        }

        c.True("裸文件名事件流落在数据根日志目录",
            File.Exists(Path.Combine(AppDataRoot.LogsDirectory, "bare-memory-events.jsonl")));
    }

    private static void SectionConsoleGate(Checks c)
    {
        c.Section("ARCH-07 共享层 Console.Write* 零残留");
        var repoRoot = FindRepoRoot();
        if (repoRoot == null)
        {
            c.Fail("定位仓库根目录", "未找到含 PhotoViewer/PhotoViewer.csproj 的祖先目录");
            return;
        }

        var sourceRoot = Path.Combine(repoRoot, "PhotoViewer");
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var lines = File.ReadAllLines(path);
            for (var index = 0; index < lines.Length; index++)
            {
                var code = StripLineComment(lines[index]);
                if (code.Contains("Console.", StringComparison.Ordinal))
                    offenders.Add($"{Path.GetRelativePath(repoRoot, path)}:{index + 1}");
            }
        }

        c.Equal("共享源码零 Console.Write*", 0, offenders.Count);
        if (offenders.Count > 0)
            c.Fail("Console 残留位置", string.Join("、", offenders.Take(8)));

        var assemblyPath = typeof(MainViewModel).Assembly.Location;
        c.Equal("扫描目标为共享生产程序集", "PhotoViewer.dll", Path.GetFileName(assemblyPath));
        var references = FindConsoleReferences(assemblyPath);
        c.Equal("PhotoViewer.dll 无 System.Console::Write* 引用", 0, references.Count);
        if (references.Count > 0) c.Fail("Console 元数据引用", string.Join("、", references.Take(8)));
    }

    private static void SectionLogFreeze(Checks c, string root)
    {
        c.Section("ARCH-02 日志输出端的冻结与关闭");
#if DEBUG || PHOTOVIEWER_ACCEPTANCE || PHOTOVIEWER_BENCHMARK
        const LogLevel expectedDefaultLevel = LogLevel.Debug;
#else
        const LogLevel expectedDefaultLevel = LogLevel.Information;
#endif
        c.Equal("默认最低日志级别随构建构型", expectedDefaultLevel, AppLog.DefaultMinimumLevel);

        var logPath = Path.Combine(AppDataRoot.LogsDirectory, "app.log");
        var sizeBefore = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
        var logger = AppLog.For(typeof(BootstrapAssemblyChecks));
        // ARCH-07：Warning 及以上立即刷盘，冻结后旧工厂仍在落盘由此可直接观测。
        logger.LogWarning("assembly gate probe");
        var sizeAfter = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
        c.True("冻结后旧工厂仍在落盘", sizeAfter > sizeBefore, $"{sizeBefore} → {sizeAfter}");

        // Information 走缓冲，关闭门面（释放工厂）时必须冲刷到磁盘。
        const string bufferedProbe = "assembly gate buffered probe";
        logger.LogInformation(bufferedProbe + " {Sequence}", 1);

        var rejected = new TrackingLoggerFactory();
        c.True("冻结后拒绝更换日志工厂", ThrowsInvalidOperation(() => AppLog.Initialize(rejected)));
        c.True("被拒绝的工厂立即释放", rejected.Disposed);
        c.True("日志门面仍可用", AppLog.IsInitialized);

        AppLog.Shutdown();
        c.True("关闭后门面处于关闭状态", !AppLog.IsInitialized);
        c.True("关闭时缓冲信息级日志落盘",
            ReadSharedLines(logPath).Any(line => line.Contains(bufferedProbe, StringComparison.Ordinal)),
            "关闭后未在 app.log 找到缓冲信息级日志");
        var reopen = new TrackingLoggerFactory();
        c.True("关闭后拒绝重开", ThrowsInvalidOperation(() => AppLog.Initialize(reopen)));
        c.True("重开被拒绝时工厂已释放", reopen.Disposed);
        c.True("重复关闭幂等", !ThrowsAny(AppLog.Shutdown));
    }

    /// <summary>
    /// 以共享只读方式读取仍在写入的日志/事件流：Windows 上写入端持有写句柄时，
    /// 默认 <c>File.ReadAllLines</c>（FileShare.Read）会共享冲突。
    /// </summary>
    private static string[] ReadSharedLines(string path)
    {
        if (!File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines.ToArray();
    }

    /// <summary>检查传入的正式构建 DLL，直接读元数据，无需安装目标平台运行时。</summary>
    internal static int CheckNativeLogAssemblies(string[] paths)
    {
        if (paths.Length == 0) return 1;
        bool ok = true;
        foreach (string path in paths)
        {
            var offenders = FindConsoleReferences(path, checkStartup: true);
            Console.WriteLine($"{(offenders.Count == 0 ? "PASS" : "FAIL")} {path} {string.Join(", ", offenders)}");
            ok &= offenders.Count == 0;
        }
        return ok ? 0 : 1;
    }

    private static List<string> FindConsoleReferences(string assemblyPath, bool checkStartup = false)
    {
        var found = new List<string>();
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        foreach (var handle in reader.MemberReferences)
        {
            var reference = reader.GetMemberReference(handle);
            var name = reader.GetString(reference.Name);
            if (reference.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)reference.Parent);
            string owner = reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
            if (owner == "System.Console" && (name.StartsWith("Write", StringComparison.Ordinal) ||
                name is "get_Out" or "get_Error" or "get_In" or "OpenStandardError" or "OpenStandardOutput"))
                found.Add(owner + "." + name);
            if (checkStartup && (owner == "System.AppDomain" && name == "add_FirstChanceException" ||
                owner == "System.IO.File" && name.StartsWith("AppendAllText", StringComparison.Ordinal)))
                found.Add(owner + "." + name);
        }

        return found;
    }

    private static string StripLineComment(string line)
    {
        var index = line.IndexOf("//", StringComparison.Ordinal);
        return index < 0 ? line : line[..index];
    }

    private static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory != null; depth++)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PhotoViewer", "PhotoViewer.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }

        return File.Exists(Path.Combine("PhotoViewer", "PhotoViewer.csproj"))
            ? Path.GetFullPath(".")
            : null;
    }

    /// <summary>全部端口缺失的空快照。</summary>
    private static AppPlatformSnapshot EmptySnapshot() => new(
        StorageProfileProbe: null,
        StorageAccessSessionFactory: null,
        PresentationDecoder: null,
        PresentationEncodingPolicy: null,
        HeifDecoder: null,
        RawDecoder: null,
        PerformanceBudget: null,
        MemoryBudgetProvider: null,
        SettingsStore: null,
        ViewStateStore: null,
        LogSinkReady: false,
        LayoutCapabilities: null,
        UiDispatcher: null,
        AppResourceProvider: null,
        FilePicker: null,
        ExternalOpenBridge: null,
        InferenceAccelerator: null);

    /// <summary>必需端口齐全、推理加速缺省的可选回退快照。</summary>
    private static AppPlatformSnapshot FullSnapshot() => new(
        StorageProfileProbe: TestPlatform.LocalFastProbe,
        StorageAccessSessionFactory: TestPlatform.StorageAccessFactory,
        PresentationDecoder: new TestPlatform.AssemblyDoublePresentationDecoder(),
        PresentationEncodingPolicy: new TestPlatform.AssemblyDoubleEncodingPolicy(),
        HeifDecoder: new TestPlatform.AssemblyDoubleHeifDecoder(),
        RawDecoder: new TestPlatform.AssemblyDoubleRawDecoder(),
        PerformanceBudget: new FixedPerformanceBudget(4242),
        MemoryBudgetProvider: new FixedBudgetProvider(777),
        SettingsStore: new InMemorySettingsDocumentStore(),
        ViewStateStore: new InMemorySettingsStore(),
        LogSinkReady: true,
        LayoutCapabilities: new PlatformLayoutCapabilities(false, false),
        UiDispatcher: new MarkerDispatcher(),
        AppResourceProvider: new MarkerResourceProvider("slots"),
        FilePicker: new MarkerPicker("slots"),
        ExternalOpenBridge: new ExternalOpenBridge("CoreContractCheck", "FullSnapshot", new object()),
        InferenceAccelerator: null);

    private static bool ThrowsInvalidOperation(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static bool ThrowsAny(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private sealed class FixedPerformanceBudget : IPerformanceBudget
    {
        private readonly int _memoryMB;

        public FixedPerformanceBudget(int memoryMB) => _memoryMB = memoryMB;

        public int GetAppMemoryLimitMB() => _memoryMB;

        public int GetCpuCoreCount() => 4;
    }

    private sealed class FixedBudgetProvider : IMemoryBudgetProvider
    {
        private readonly long _budget;

        public FixedBudgetProvider(long budget) => _budget = budget;

        public long GetBudgetBytes() => _budget;

        public long GetAvailableBytes() => _budget;

        public long GetFootprintBytes() => 0;
    }

    private sealed class MarkerDispatcher : IUiDispatcher
    {
        public int Calls { get; private set; }

        public bool CheckAccess()
        {
            Calls++;
            return true;
        }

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

    private sealed class MarkerResourceProvider : IAppResourceProvider
    {
        private readonly string _tag;

        public MarkerResourceProvider(string tag) => _tag = tag;

        public Stream? OpenAsset(string logicalPath) => new MarkerStream(_tag);

        public static string ReadTag(Stream? stream)
        {
            if (stream is not MarkerStream marker) return "missing";
            using (marker) return marker.Tag;
        }

        private sealed class MarkerStream : MemoryStream
        {
            public MarkerStream(string tag) => Tag = tag;

            public string Tag { get; }
        }
    }

    private sealed class MarkerPicker : IFilePickerService
    {
        private readonly string _tag;

        public MarkerPicker(string tag) => _tag = tag;

        public bool PreferFolderPicker => true;

        public Task<IFolderRef?> PickFolderAsync(string title)
            => Task.FromResult<IFolderRef?>(new MarkerFolder(_tag));

        public Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters)
            => Task.FromResult<IFileRef?>(null);
    }

    private sealed class MarkerFolder : IFolderRef
    {
        public MarkerFolder(string tag) => Tag = tag;

        public string Tag { get; }

        public string Name => Tag;

        public Uri Path => new("file:///marker/" + Tag);

        public StorageItemId StorageId => LocalStorageIdentity.FromLocalPath(Path.LocalPath);

        public string? TryGetLocalPath() => null;

        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    private sealed class SupportedHeifDecoder : IHeifDecoder
    {
        public bool IsSupported => true;

        public bool OutputPreRotated => false;

        public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
            => Task.FromResult<DecodedImage?>(null);
    }

    private sealed class SupportedRawDecoder : IRawDecoder
    {
        public bool IsSupported => true;

        public bool OutputPreRotated => false;

        public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
            => Task.FromResult<DecodedImage?>(null);
    }

    private sealed class TrackingLoggerFactory : ILoggerFactory
    {
        public bool Disposed { get; private set; }

        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// 模拟 Windows/Apple/Android 平台输出端：按 formatter 文本落行，并在 exception 非空时原样追加异常链。
    /// </summary>
    private sealed class CapturingLogProvider : ILoggerProvider
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = new();

        public string[] Lines
        {
            get { lock (_gate) return _lines.ToArray(); }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);

        public void Dispose()
        {
        }

        private void Add(string line)
        {
            lock (_gate) _lines.Add(line);
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly string _category;
            private readonly CapturingLogProvider _owner;

            public CapturingLogger(string category, CapturingLogProvider owner)
            {
                _category = category;
                _owner = owner;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var line = $"{logLevel} {_category}: {formatter(state, exception)}";
                if (exception != null) line += Environment.NewLine + exception;
                _owner.Add(line);
            }
        }
    }
}
