using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.ViewModels.Main;

namespace CoreContractCheck;

/// <summary>
/// 预取生命周期与压力响应契约：默认活跃、暂停幂等、暂停只走预取自己的活跃闸（不改内存压力级别、
/// 不进恢复观察期）、后台不排新工作、回前台换新代际令牌并按存活实例重新计划、旧代际令牌永久已取消；
/// 压力下 Caution 只收窄预载至 ±3、Warning/Critical 停止预载，仅从高压退回 Normal 才进入 5s 恢复观察期。
/// 全程只操作静态状态与隔离主 VM，不读照片、不做真实解码，结束时恢复活跃状态与观察期。
/// </summary>
internal static class PrefetchLifecycleChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        RunApplicationGateChecks(c);
        await RunPressureChecksAsync(c, root).ConfigureAwait(false);
    }

    private static void RunApplicationGateChecks(Checks c)
    {
        c.Section("预取后台活跃闸");
        try
        {
            RunChecks(c);
        }
        finally
        {
            // 不把暂停态留给后续用例
            ApplicationActivityGate.SetActive(true);
        }
    }

    private static void RunChecks(Checks c)
    {
        c.True("默认活跃，未上报生命周期的宿主行为不变", BitmapPrefetcher.IsApplicationActive);
        c.True("默认代际令牌未取消", !BitmapPrefetcher.ApplicationLifetimeToken.IsCancellationRequested);

        var baselineToken = BitmapPrefetcher.ApplicationLifetimeToken;
        var baselineBatchToken = BatchAnalysisContext.ApplicationToken;
        int pauses = BitmapPrefetcher.BackgroundPauseCount;
        int resumes = BitmapPrefetcher.ForegroundResumeCount;
        var levelBefore = MemoryGovernor.CurrentLevel;
        bool holdBefore = MemoryGovernor.InRecoveryHold;

        // 活跃 → 后台
        c.True("首次进入后台报告状态变化", ApplicationActivityGate.SetActive(false));
        c.True("后台状态生效", !BitmapPrefetcher.IsApplicationActive);
        c.Equal("暂停计数 +1", pauses + 1, BitmapPrefetcher.BackgroundPauseCount);
        c.True("后台时代际令牌已取消", baselineToken.IsCancellationRequested);
        c.True("统一闸同时驱动批量分析失活",
            !BatchAnalysisContext.IsApplicationActive && baselineBatchToken.IsCancellationRequested);
        c.True("后台期间没有可用代际令牌", BitmapPrefetcher.ApplicationLifetimeToken.IsCancellationRequested);
        c.Equal("暂停不改内存压力级别（不谎报系统压力）", levelBefore, MemoryGovernor.CurrentLevel);
        c.Equal("暂停不进恢复观察期（回前台不会多等）", holdBefore, MemoryGovernor.InRecoveryHold);

        // 幂等
        c.True("重复进入后台返回 false（幂等）", !ApplicationActivityGate.SetActive(false));
        c.Equal("重复上报不重复计数", pauses + 1, BitmapPrefetcher.BackgroundPauseCount);
        c.Equal("重复上报不再改压力级别", levelBefore, MemoryGovernor.CurrentLevel);

        PrefetchHarness.EnsureUi();
        using (var main = TestPlatform.CreateMainViewModel())
        {
            // 后台：真实实例的公开入口不排新工作（拦下并记账），而不是靠内存压力去挡
            int suspendedBefore = BitmapPrefetcher.SuspendedScheduleCount;
            main.FileVM.ThumbnailList.TriggerPrefetchAroundCurrent();
            c.Equal("后台时邻居预取轮次被拦下", suspendedBefore + 1, BitmapPrefetcher.SuspendedScheduleCount);

            // 回到前台：换新代际令牌并按存活实例重新计划邻居预取
            int replanBefore = BitmapPrefetcher.ForegroundReplanCount;
            c.True("回到前台报告状态变化", ApplicationActivityGate.SetActive(true));
            c.True("回前台后状态活跃", BitmapPrefetcher.IsApplicationActive);
            c.Equal("恢复计数 +1", resumes + 1, BitmapPrefetcher.ForegroundResumeCount);
            c.True("回前台按存活实例重新计划邻居预取",
                BitmapPrefetcher.ForegroundReplanCount >= replanBefore + 1,
                $"期望至少 +1，实际 {BitmapPrefetcher.ForegroundReplanCount - replanBefore}");
            c.True("旧代际令牌保持已取消，迟到的旧轮次不复活", baselineToken.IsCancellationRequested);
            c.True("回前台批量分析不隐式重启旧代际",
                baselineBatchToken.IsCancellationRequested
                && BatchAnalysisContext.IsApplicationActive
                && !BatchAnalysisContext.ApplicationToken.IsCancellationRequested);
            using (var resumedScope = BatchAnalysisContext.Enter())
                c.True("回前台新批量作用域令牌可用",
                    !BatchAnalysisContext.CancellationToken().IsCancellationRequested);
            c.True("新代际令牌可用", !BitmapPrefetcher.ApplicationLifetimeToken.IsCancellationRequested);

            // 恢复后同一入口不再被活跃闸拦下
            int suspendedAfter = BitmapPrefetcher.SuspendedScheduleCount;
            main.FileVM.ThumbnailList.TriggerPrefetchAroundCurrent();
            c.Equal("恢复后正常排轮次不再计入拦下", suspendedAfter, BitmapPrefetcher.SuspendedScheduleCount);
        }

        c.Equal("整轮暂停/恢复不改内存压力级别", levelBefore, MemoryGovernor.CurrentLevel);
        c.True("回前台后仍活跃", BitmapPrefetcher.IsApplicationActive);
    }

    private static async Task RunPressureChecksAsync(Checks c, string root)
    {
        c.Section("预取压力响应与恢复观察期");
        c.Equal("默认恢复观察期为 5s", TimeSpan.FromSeconds(5), MemoryGovernor.RecoveryHold);

        using var harness = PrefetchHarness.Create(c, root, "预取压力响应");
        if (harness == null) return;

        try
        {
            int forward = harness.ForwardLimit;
            int backward = harness.BackwardLimit;
            int normalExpected = Math.Min(forward, PrefetchHarness.FileCount - 1 - PrefetchHarness.CurrentIndex)
                + Math.Min(backward, PrefetchHarness.CurrentIndex);
            if (normalExpected <= 0)
            {
                c.Skip("预取压力响应", "预载份数为 0，无邻居可观察");
                return;
            }

            // Normal：完整预载前后窗口，且只解代理。
            harness.Drive(PressureLevel.Normal);
            harness.SelectCurrent(PrefetchHarness.CurrentIndex);
            harness.SetProxyTarget(PrefetchHarness.ProxyLongEdge);
            c.True("Normal 按设置份数预载邻居",
                await harness.WaitRequestsAsync(normalExpected).ConfigureAwait(false),
                $"等待 8s 只完成 {harness.Decoder.Count}/{normalExpected} 次解码请求");
            c.True("Normal 预取只解代理",
                AllProxyRequests(harness),
                DescribeRequests(harness));
            int afterNormal = harness.Decoder.Count;
            await Task.Delay(800).ConfigureAwait(false);
            c.Equal("规划完成后解码请求数保持稳定", afterNormal, harness.Decoder.Count);

            // Caution：只把窗口收窄到 ±3，仍预载；不停止后台预取。
            await harness.ResetAsync().ConfigureAwait(false);
            c.Equal("Caution 起跑前缓存已清空", 0, harness.CachedEntries);
            c.Equal("Caution 起跑前无在途预取", 0, harness.ActiveSchedulerKeys);
            harness.Drive(PressureLevel.Caution);
            harness.Prefetch();
            string submitted = harness.SchedulerKeysDiagnostics() + "；" + harness.RoundDiagnostics();
            int cautionForward = Math.Min(3, Math.Min(forward, PrefetchHarness.FileCount - 1 - PrefetchHarness.CurrentIndex));
            int cautionBackward = Math.Min(3, Math.Min(backward, PrefetchHarness.CurrentIndex));
            int cautionExpected = cautionForward + cautionBackward;
            c.True("Caution 仍预载邻居",
                await harness.WaitRequestsAsync(cautionExpected).ConfigureAwait(false),
                $"等待 8s 只完成 {harness.Decoder.Count}/{cautionExpected} 次解码请求");
            var cautionOffsets = RequestOffsets(harness);
            var missing = new[] { 1, 2, 3, -1, -2, -3 }
                .Where(offset => !cautionOffsets.Contains(offset))
                .Select(offset => offset + ":" + (harness.IsProxyCached(PrefetchHarness.CurrentIndex + offset) ? "cached" : "miss"))
                .ToArray();
            c.True("Caution 只预载 ±3 核心窗口",
                cautionOffsets.Count == cautionExpected && cautionOffsets.All(offset => Math.Abs(offset) <= 3),
                "实际偏移 " + string.Join(",", cautionOffsets)
                + $"，缺失 {string.Join(",", missing)}，缓存 {harness.CachedEntries} 条"
                + $"，份数 {harness.ForwardLimit}/{harness.BackwardLimit}"
                + $"，方向 {harness.FlipDirection}，{submitted}；等待后 {harness.RoundDiagnostics()}");
            c.True("Caution 预取只解代理", AllProxyRequests(harness), DescribeRequests(harness));

            // Warning / Critical：停止预取。
            await harness.ResetAsync().ConfigureAwait(false);
            harness.Drive(PressureLevel.Warning);
            harness.Prefetch();
            await Task.Delay(300).ConfigureAwait(false);
            c.Equal("Warning 停止预取", 0, harness.Decoder.Count);

            harness.Drive(PressureLevel.Critical);
            harness.Prefetch();
            await Task.Delay(300).ConfigureAwait(false);
            c.Equal("Critical 停止预取", 0, harness.Decoder.Count);

            // 恢复观察期：Caution → Normal 不进观察期；Warning/Critical → Normal 进 5s 观察期。
            var originalHold = MemoryGovernor.RecoveryHold;
            // Probed 提示的 500ms 节流会让 Drive 返回时刚过观察期；用例观察期取 2s。
            MemoryGovernor.RecoveryHold = TimeSpan.FromSeconds(2);
            try
            {
                await harness.ResetAsync().ConfigureAwait(false);
                // 先退回 Normal 并清掉高压历史，再单独观察 Caution → Normal 不进入观察期。
                harness.Drive(PressureLevel.Normal);
                PrefetchHarness.ResetRecoveryHold();
                harness.Drive(PressureLevel.Caution);
                harness.Drive(PressureLevel.Normal);
                c.True("Caution 退回 Normal 不进恢复观察期", !MemoryGovernor.InRecoveryHold,
                    PrefetchHarness.RecoveryHoldDiagnostics());

                harness.Drive(PressureLevel.Warning);
                await harness.ResetAsync().ConfigureAwait(false);
                harness.Drive(PressureLevel.Normal);
                c.True("Warning 退回 Normal 进入恢复观察期", MemoryGovernor.InRecoveryHold, PrefetchHarness.RecoveryHoldDiagnostics());

                await Task.Delay(150).ConfigureAwait(false);
                c.True("恢复观察期内不恢复预取", harness.Decoder.Count == 0,
                    $"已记录 {harness.Decoder.Count} 次；" + PrefetchHarness.RecoveryHoldDiagnostics());
                c.True("观察期结束后自动恢复预取",
                    await harness.WaitRequestsAsync(normalExpected, 4000).ConfigureAwait(false),
                    $"等待 4s 只完成 {harness.Decoder.Count}/{normalExpected} 次解码请求"
                    + $"，份数 {harness.ForwardLimit}/{harness.BackwardLimit}，{harness.SchedulerKeysDiagnostics()}");
                c.True("观察期结束后仍只解代理", AllProxyRequests(harness), DescribeRequests(harness));
            }
            finally
            {
                MemoryGovernor.RecoveryHold = originalHold;
                PrefetchHarness.ResetRecoveryHold();
            }
        }
        finally
        {
            await harness.ResetAsync().ConfigureAwait(false);
        }
    }

    private static bool AllProxyRequests(PrefetchHarness harness)
    {
        var requests = harness.Decoder.Requests;
        return requests.Count > 0 && requests.All(request => request.MaxLongEdge == PrefetchHarness.ProxyLongEdge);
    }

    private static string DescribeRequests(PrefetchHarness harness)
        => "请求长边 " + string.Join(",",
            harness.Decoder.Requests.Select(request => request.MaxLongEdge?.ToString() ?? "Full"));

    private static List<int> RequestOffsets(PrefetchHarness harness)
    {
        var offsets = new List<int>();
        foreach (var request in harness.Decoder.Requests)
        {
            var name = Path.GetFileNameWithoutExtension(request.Name);
            if (int.TryParse(name, out int fileIndex))
                offsets.Add(fileIndex - PrefetchHarness.CurrentIndex);
        }

        return offsets;
    }
}
