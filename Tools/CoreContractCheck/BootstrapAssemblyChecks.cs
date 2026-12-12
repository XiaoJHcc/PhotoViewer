using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
/// 冻结后真实门面保持旧实例、直接可写策略的冻结语义、私有日志滚动上限、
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

            // 门禁自包含：不依赖此前用例跑过哪些，缺失的必需槽在这里显式补齐替身。
            TestPlatform.EnsureAllRequiredSlots(AppDataRoot.LogsDirectory);

            var budget = new FixedPerformanceBudget(4242);
            PerformanceBudget.Initialize(budget);
            var dispatcher = new MarkerDispatcher();
            UiDispatcher.Initialize(dispatcher);
            var resources = new MarkerResourceProvider("first");
            AppResources.Initialize(resources);
            var picker = new MarkerPicker("first");
            AppPlatformRegistry.Register(AppPlatformSlot.FilePicker, picker);
            FilePicker.Initialize(picker);
            HeifLoader.Initialize(new SupportedHeifDecoder());
            RawLoader.Initialize(new SupportedRawDecoder());
            var budgetProvider = new FixedBudgetProvider(777);
            MemoryGovernor.Initialize(budgetProvider, Path.Combine(root, "memory-events.jsonl"));

            RunFreezeChecks(c, budget, dispatcher, resources, picker, budgetProvider);
            RunReentryIdempotencyChecks(c);
            RunAndroidReentryGuardChecks(c);
            RunAcceptanceWindowChecks(c);
            SectionLayoutMutation(c);
            SectionLogRolling(c, root);
            SectionJsonlSink(c, root);
            RunDecodeSchedulerRestartChecks(c);
            SectionMemoryEvents(c, root);
            SectionConsoleGate(c);
            SectionLogFreeze(c, root);
        }
        catch (Exception exception)
        {
            // 子 section 的意外异常收口为本轮失败，不再向 Program 抛出：避免 Program 的兜底逻辑
            // 在已冻结的注册表上重跑整套门禁（重注入必需端口必然被冻结拒绝，反而掩盖真实失败）。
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

            using var window = AppPlatformRegistry.IsFrozen && !AppPlatformRegistry.IsAcceptanceIsolationActive
                ? AppPlatformRegistry.BeginAcceptanceIsolation("CoreContractCheck 布局口径还原")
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
        var required = AppPlatformRegistry.RequiredSlotsView;
        var empty = new Dictionary<AppPlatformSlot, object>();
        try
        {
            AppPlatformRegistry.ValidateAssembly(empty, logSinkReady: false);
            c.Fail("必需槽全缺时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("必需槽全缺时一次性列出全部缺项", required.Count, exception.MissingSlots.Count);
            c.True("缺项异常是明确的启动失败类型", exception is InvalidOperationException);
        }

        var partial = FullSlots();
        partial.Remove(AppPlatformSlot.PresentationEncodingPolicy);
        try
        {
            AppPlatformRegistry.ValidateAssembly(partial, logSinkReady: true);
            c.Fail("缺编码策略时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("缺一项时只点名该槽", 1, exception.MissingSlots.Count);
            c.Equal("缺项消息点名具体端口", AppPlatformSlot.PresentationEncodingPolicy, exception.MissingSlots[0]);
        }

        var noBridge = FullSlots();
        noBridge.Remove(AppPlatformSlot.ExternalOpenBridge);
        try
        {
            AppPlatformRegistry.ValidateAssembly(noBridge, logSinkReady: true);
            c.Fail("缺外部打开桥接时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("外部打开桥接按必需项参与校验", AppPlatformSlot.ExternalOpenBridge, exception.MissingSlots[0]);
        }

        try
        {
            AppPlatformRegistry.ValidateAssembly(FullSlots(), logSinkReady: false);
            c.Fail("日志输出端缺失时校验失败", "校验意外通过");
        }
        catch (AppAssemblyIncompleteException exception)
        {
            c.Equal("日志输出端按必需项参与校验", AppPlatformSlot.LogSink, exception.MissingSlots[0]);
        }

        var report = AppPlatformRegistry.ValidateAssembly(FullSlots(), logSinkReady: true);
        c.Equal("必需槽齐全时校验通过", 0, report.MissingRequired.Count);
        c.Equal("推理加速缺失按可选回退登记", AppPlatformSlot.InferenceAccelerator, report.OptionalFallbacks[0]);
        c.Equal("逐槽结论覆盖全部注册槽", Enum.GetValues<AppPlatformSlot>().Length, report.Slots.Count);
        c.True("必需槽清单包含外部打开桥接", required.Contains(AppPlatformSlot.ExternalOpenBridge));
        c.True("必需槽清单是只读视图", required is not AppPlatformSlot[]);

        var wrongType = FullSlots();
        wrongType[AppPlatformSlot.RawDecoder] = new object();
        try
        {
            AppPlatformRegistry.ValidateAssembly(wrongType, logSinkReady: true);
            c.Fail("槽类型不符时校验失败", "校验意外通过");
        }
        catch (InvalidOperationException exception)
        {
            c.True("槽类型不符时校验失败并点名契约",
                exception is not AppAssemblyIncompleteException
                && exception.Message.Contains(nameof(AppPlatformSlot.RawDecoder), StringComparison.Ordinal));
        }

        c.True("注册槽拒绝不符合契约的实现", ThrowsInvalidOperation(
            () => AppPlatformRegistry.Register(AppPlatformSlot.RawDecoder, new object())));
    }

    private static void RunFreezeChecks(
        Checks c,
        FixedPerformanceBudget budget,
        MarkerDispatcher dispatcher,
        MarkerResourceProvider resources,
        MarkerPicker picker,
        FixedBudgetProvider budgetProvider)
    {
        var report = AppPlatformRegistry.VerifyAssemblyComplete("CoreContractCheck");
        c.True("装配自检通过后冻结注册槽", report.Frozen);
        c.True("注册表报告冻结状态", AppPlatformRegistry.IsFrozen);
        c.True("日志输出端随装配一同冻结", AppLog.IsFrozen);
        c.Equal("产品装配无缺项", 0, report.MissingRequired.Count);

        try
        {
            AppPlatformRegistry.Register(AppPlatformSlot.UiDispatcher, new MarkerDispatcher());
            c.Fail("冻结后再次注入抛错", "冻结后仍允许替换全局策略端口");
        }
        catch (InvalidOperationException exception)
        {
            c.True("冻结后再次注入抛错", exception.GetType() == typeof(InvalidOperationException));
        }

        // 真实门面：抛错后旧实例仍生效，且不留下半替换状态。
        c.True("性能预算拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => PerformanceBudget.Initialize(new FixedPerformanceBudget(9))));
        c.Equal("性能预算旧读数未被改写", 4242, PerformanceBudget.AppMemoryLimitMB);
        c.True("性能预算引用未变", ReferenceEquals(PerformanceBudget.Current, budget));

        c.True("UI 调度器拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => UiDispatcher.Initialize(new MarkerDispatcher())));
        var dispatched = dispatcher.Calls;
        UiDispatcher.CheckAccess();
        c.Equal("UI 调度器仍是旧实现", dispatched + 1, dispatcher.Calls);

        c.True("资源提供器拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppResources.Initialize(new MarkerResourceProvider("second"))));
        c.Equal("资源提供器仍是旧实现", "first", MarkerResourceProvider.ReadTag(AppResources.OpenAsset("models/probe")));

        c.True("文件选择器拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => AppPlatformRegistry.Register(AppPlatformSlot.FilePicker, new MarkerPicker("second"))));
        c.True("文件选择器门面直接替换被拒绝", ThrowsInvalidOperation(
            () => FilePicker.Initialize(new MarkerPicker("third"))));
        c.Equal("文件选择器门面仍是旧实现", "first",
            FilePicker.PickFolderAsync("probe").GetAwaiter().GetResult() is MarkerFolder folder ? folder.Tag : "missing");

        c.True("HEIF 后端拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => HeifLoader.Initialize(new TestPlatform.AssemblyDoubleHeifDecoder())));
        c.True("HEIF 旧后端仍可用", HeifLoader.IsSupported);

        c.True("RAW 后端拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => RawLoader.Initialize(new TestPlatform.AssemblyDoubleRawDecoder())));
        c.True("RAW 旧后端仍可用", RawLoader.IsSupported);

        c.True("内存预算拒绝后旧实例仍生效", ThrowsInvalidOperation(
            () => MemoryGovernor.Initialize(new FixedBudgetProvider(888))));
        c.Equal("内存预算旧读数未被改写", 777L, MemoryGovernor.BudgetBytes);
        c.True("内存管家持有旧预算源", ReferenceEquals(budgetProvider, AppPlatformRegistry.Get(AppPlatformSlot.MemoryBudgetProvider)));

        var decoderBefore = AppPlatformRegistry.Get(AppPlatformSlot.PresentationDecoder);
        var policyBefore = AppPlatformRegistry.Get(AppPlatformSlot.PresentationEncodingPolicy);
        c.True("解码器与编码策略整体拒绝", ThrowsInvalidOperation(() => AppPlatformRegistry.RegisterAll(
            (AppPlatformSlot.PresentationDecoder, new TestPlatform.AssemblyDoublePresentationDecoder()),
            (AppPlatformSlot.PresentationEncodingPolicy, new TestPlatform.AssemblyDoubleEncodingPolicy()))));
        c.True("解码器槽未半替换", ReferenceEquals(decoderBefore, AppPlatformRegistry.Get(AppPlatformSlot.PresentationDecoder)));
        c.True("编码策略槽未半替换", ReferenceEquals(policyBefore, AppPlatformRegistry.Get(AppPlatformSlot.PresentationEncodingPolicy)));

        var bridge = AppPlatformRegistry.Get(AppPlatformSlot.ExternalOpenBridge) as ExternalOpenBridge;
        c.True("外部打开桥接已登记", bridge is { Inbox: not null });
        c.True("外部打开桥接描述可追溯", bridge is { Platform.Length: > 0, Wiring.Length: > 0 });
    }

    private static void RunReentryIdempotencyChecks(Checks c)
    {
        c.Section("APP-04 同进程二次进入（Activity/场景重建）的等值登记");
        var replacements = AppPlatformRegistry.PostFreezeReplacementCount;
        var bridge = (ExternalOpenBridge)AppPlatformRegistry.Get(AppPlatformSlot.ExternalOpenBridge)!;
        var sameBridge = new ExternalOpenBridge(bridge.Platform, bridge.Wiring, bridge.Inbox);
        c.True("重建重复登记等值外部桥接不抛错", !ThrowsAny(
            () => AppPlatformRegistry.Register(AppPlatformSlot.ExternalOpenBridge, sameBridge)));
        c.Equal("等值登记不计入冻结后替换", replacements, AppPlatformRegistry.PostFreezeReplacementCount);

        var layout = (PlatformLayoutCapabilities)AppPlatformRegistry.Get(AppPlatformSlot.LayoutCapabilities)!;
        c.True("重建重复登记等值布局口径不抛错", !ThrowsAny(() => AppPlatformRegistry.RegisterAll(
            (AppPlatformSlot.LayoutCapabilities, new PlatformLayoutCapabilities(layout.PhoneLayout, layout.AutomaticCacheLimit)))));
        c.True("等值布局口径不改变注册内容",
            ReferenceEquals(layout, AppPlatformRegistry.Get(AppPlatformSlot.LayoutCapabilities)));

        var store = AppPlatformRegistry.Get(AppPlatformSlot.SettingsStore);
        c.True("重建复用同一设置存储不抛错", !ThrowsAny(
            () => AppPlatformRegistry.Register(AppPlatformSlot.SettingsStore, store!)));
        var viewState = AppPlatformRegistry.Get(AppPlatformSlot.ViewStateStore);
        c.True("重建复用同一界面状态存储不抛错", !ThrowsAny(
            () => AppPlatformRegistry.Register(AppPlatformSlot.ViewStateStore, viewState!)));
        var access = AppPlatformRegistry.Get(AppPlatformSlot.StorageAccessSessionFactory);
        c.True("重建复用同一访问会话工厂不抛错", !ThrowsAny(
            () => AppPlatformRegistry.Register(AppPlatformSlot.StorageAccessSessionFactory, access!)));

        c.True("换绑到新外部通道仍被拒绝", ThrowsInvalidOperation(
            () => AppPlatformRegistry.Register(AppPlatformSlot.ExternalOpenBridge,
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
        c.True("重建复用已登记的访问会话工厂",
            text.Contains("AppPlatformRegistry.Get(AppPlatformSlot.StorageAccessSessionFactory)", StringComparison.Ordinal));
        c.True("重建复用已登记的设置存储",
            text.Contains("AppPlatformRegistry.Get(AppPlatformSlot.SettingsStore)", StringComparison.Ordinal));
        c.True("重建复用已登记的界面状态存储",
            text.Contains("AppPlatformRegistry.Get(AppPlatformSlot.ViewStateStore)", StringComparison.Ordinal));
        c.True("重建路径复用同一打开请求通道", text.Contains("_openRequests ??= new OpenRequestChannel()", StringComparison.Ordinal));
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
        var before = AppPlatformRegistry.PostFreezeReplacementCount;
        var current = (PlatformLayoutCapabilities)AppPlatformRegistry.Get(AppPlatformSlot.LayoutCapabilities)!;
        var flipped = new PlatformLayoutCapabilities(!current.PhoneLayout, !current.AutomaticCacheLimit);
        using (AppPlatformRegistry.BeginAcceptanceIsolation("CoreContractCheck 装配门禁"))
        {
            c.True("隔离运行可打开验收窗口", AppPlatformRegistry.IsAcceptanceIsolationActive);
            AppPlatformRegistry.Register(AppPlatformSlot.LayoutCapabilities, flipped);
            c.Equal("验收窗口内允许替换端口", before + 1, AppPlatformRegistry.PostFreezeReplacementCount);
            // 还原到冻结时的口径，后续用例从一致状态起跑。
            AppPlatformRegistry.Register(AppPlatformSlot.LayoutCapabilities, current);
        }

        c.True("窗口关闭后仍是冻结状态", AppPlatformRegistry.IsFrozen);
        c.True("窗口关闭后不再允许替换端口", ThrowsInvalidOperation(
            () => AppPlatformRegistry.Register(AppPlatformSlot.LayoutCapabilities, flipped)));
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

        using (AppPlatformRegistry.BeginAcceptanceIsolation("CoreContractCheck 布局口径"))
        {
            LayoutCapabilities.PhoneLayoutSupported = !phone;
            BitmapLoader.AutomaticCacheLimit = !automatic;
            var record = (PlatformLayoutCapabilities)AppPlatformRegistry.Get(AppPlatformSlot.LayoutCapabilities)!;
            c.Equal("验收窗口内手机布局开关可写", !phone, LayoutCapabilities.PhoneLayoutSupported);
            c.Equal("验收窗口内自动缓存开关可写", !automatic, BitmapLoader.AutomaticCacheLimit);
            c.True("注册记录与手机布局实际值一致", record.PhoneLayout == LayoutCapabilities.PhoneLayoutSupported);
            c.True("注册记录与自动缓存实际值一致", record.AutomaticCacheLimit == BitmapLoader.AutomaticCacheLimit);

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
        using (AppPlatformRegistry.BeginAcceptanceIsolation("CoreContractCheck 内存事件流"))
        {
            MemoryGovernor.Initialize(new FixedBudgetProvider(777), path);
        }

        c.True("重新注入后可继续写事件流",
            new FileInfo(path).Length > sizeBefore);

        // 裸文件名（Android/iOS 历史调用口径）：登记前规范化到数据根 logs/，不得在登记后抛参数异常。
        using (AppPlatformRegistry.BeginAcceptanceIsolation("CoreContractCheck 裸文件名事件流"))
        {
            c.True("裸文件名事件流不抛参数异常", !ThrowsAny(
                () => MemoryGovernor.Initialize(new FixedBudgetProvider(777), "bare-memory-events.jsonl")));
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
        var logPath = Path.Combine(AppDataRoot.LogsDirectory, "app.log");
        var sizeBefore = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
        AppLog.For(typeof(BootstrapAssemblyChecks)).LogInformation("assembly gate probe");
        var sizeAfter = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
        c.True("冻结后旧工厂仍在落盘", sizeAfter > sizeBefore, $"{sizeBefore} → {sizeAfter}");

        var rejected = new TrackingLoggerFactory();
        c.True("冻结后拒绝更换日志工厂", ThrowsInvalidOperation(() => AppLog.Initialize(rejected)));
        c.True("被拒绝的工厂立即释放", rejected.Disposed);
        c.True("日志门面仍可用", AppLog.IsInitialized);

        AppLog.Shutdown();
        c.True("关闭后门面处于关闭状态", !AppLog.IsInitialized);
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

    private static List<string> FindConsoleReferences(string assemblyPath)
    {
        var found = new List<string>();
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        foreach (var handle in reader.MemberReferences)
        {
            var reference = reader.GetMemberReference(handle);
            var name = reader.GetString(reference.Name);
            if (!name.StartsWith("Write", StringComparison.Ordinal)
                && !name.StartsWith("get_Out", StringComparison.Ordinal)
                && !name.StartsWith("get_Error", StringComparison.Ordinal)
                && !name.StartsWith("get_In", StringComparison.Ordinal))
            {
                continue;
            }

            if (reference.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)reference.Parent);
            if (reader.GetString(type.Namespace) != "System" || reader.GetString(type.Name) != "Console") continue;
            found.Add(name);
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

    private static Dictionary<AppPlatformSlot, object> FullSlots()
    {
        var slots = new Dictionary<AppPlatformSlot, object>();
        foreach (var slot in Enum.GetValues<AppPlatformSlot>())
        {
            // 日志槽由 AppLog 注入状态判定，推理加速是唯一可选槽。
            if (slot is AppPlatformSlot.LogSink or AppPlatformSlot.InferenceAccelerator) continue;
            slots[slot] = CreateSlotDouble(slot);
        }

        return slots;
    }

    /// <summary>为每个必需槽构造满足其运行时类型契约的替身（装配校验会核对实际类型）。</summary>
    private static object CreateSlotDouble(AppPlatformSlot slot) => slot switch
    {
        AppPlatformSlot.StorageProfileProbe =>
            (Func<string, StorageProfile>)(static _ => StorageProfile.LocalFast),
        AppPlatformSlot.StorageAccessSessionFactory => TestPlatform.StorageAccessFactory,
        AppPlatformSlot.PresentationDecoder => new TestPlatform.AssemblyDoublePresentationDecoder(),
        AppPlatformSlot.PresentationEncodingPolicy => new TestPlatform.AssemblyDoubleEncodingPolicy(),
        AppPlatformSlot.HeifDecoder => new TestPlatform.AssemblyDoubleHeifDecoder(),
        AppPlatformSlot.RawDecoder => new TestPlatform.AssemblyDoubleRawDecoder(),
        AppPlatformSlot.PerformanceBudget => new FixedPerformanceBudget(4242),
        AppPlatformSlot.MemoryBudgetProvider => new FixedBudgetProvider(777),
        AppPlatformSlot.SettingsStore => new InMemorySettingsDocumentStore(),
        AppPlatformSlot.ViewStateStore => new InMemorySettingsStore(),
        AppPlatformSlot.LayoutCapabilities => new PlatformLayoutCapabilities(false, false),
        AppPlatformSlot.UiDispatcher => new MarkerDispatcher(),
        AppPlatformSlot.AppResourceProvider => new MarkerResourceProvider("slots"),
        AppPlatformSlot.FilePicker => new MarkerPicker("slots"),
        AppPlatformSlot.ExternalOpenBridge => new ExternalOpenBridge("CoreContractCheck", "FullSlots", new object()),
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "未登记替身的必需槽"),
    };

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

        public int GetNativePreloadThreadLimit() => 2;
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
}
