using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 预取规划契约：预取只解代理、视口未就绪不排工作、核心窗口按方向 +1/+2 → 反向 −1 → ±3 优先，
/// 列表滚动预载份数为 0 时完全不调度，以及 RAW 提前窗口 <see cref="BitmapPrefetcher.SelectRawAlongsideIndex"/> 的边界。
/// 规划顺序用真实主 VM + 记录型展示解码器观察（P0 在途时后台池让位，只放行沿 P0 并行的前两张，顺序确定）。
/// </summary>
internal static class PrefetchPlanningChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("邻居预取规划");
        await RunPlanningChecksAsync(c, root).ConfigureAwait(false);

        c.Section("列表滚动预取");
        await RunVisibleCenterChecksAsync(c, root).ConfigureAwait(false);

        c.Section("RAW 提前窗口选择");
        RunRawAlongsideChecks(c, root);
    }

    private static async Task RunPlanningChecksAsync(Checks c, string root)
    {
        using var harness = PrefetchHarness.Create(c, root, "邻居预取规划");
        if (harness == null) return;

        try
        {
            // 视口未上报代理目标时预取直接空跑：切图与显式补触发都不得产生解码请求。
            harness.SelectCurrent(PrefetchHarness.CurrentIndex);
            harness.Prefetch();
            await Task.Delay(200).ConfigureAwait(false);
            c.Equal("视口未就绪时不预取", 0, harness.Decoder.Count);

            // 让后台池让位 P0，只保留「沿 P0 并行」通道逐个开跑前两张，观察到的顺序即规划顺序。
            DecodeScheduler.MaxBackgroundParallelism = 1;
            DecodeScheduler.MaxAlongsideParallelism = 1;
            using (DecodeScheduler.TrackP0())
            {
                harness.SetProxyTarget(PrefetchHarness.ProxyLongEdge);

                c.True("视口就绪后代理目标补排预取", await harness.WaitRequestsAsync(1).ConfigureAwait(false),
                    $"等待 8s 仍无解码请求（已记录 {harness.Decoder.Count} 次）");
                c.True("方向 +1 最先预取", RequestOffset(harness, 0) == 1,
                    $"首个请求偏移 {Describe(harness, 0)}");

                c.True("方向 +2 在反向邻居之前", await harness.WaitRequestsAsync(2).ConfigureAwait(false),
                    $"等待 8s 仍只有 {harness.Decoder.Count} 次解码请求");
                c.True("方向 +2 第二个预取", RequestOffset(harness, 1) == 2,
                    $"第二个请求偏移 {Describe(harness, 1)}");
            }

            // 释放 P0 后后台池继续按规划顺序：反向 −1 → 方向 +3 → 反向 −2/−3 → 更远邻居。
            c.True("释放 P0 后继续预取", await harness.WaitRequestsAsync(3).ConfigureAwait(false),
                $"等待 8s 仍只有 {harness.Decoder.Count} 次解码请求");
            c.True("反向 −1 排在核心窗口首轮", RequestOffset(harness, 2) == -1,
                $"第三个请求偏移 {Describe(harness, 2)}");

            if (harness.ForwardLimit < 3 || harness.BackwardLimit < 3)
            {
                c.Skip("核心窗口预取顺序", $"预载份数不足 ±3（前 {harness.ForwardLimit} / 后 {harness.BackwardLimit}）");
                return;
            }

            var core = new[] { 1, 2, -1, 3, -2, -3 };
            c.True("核心窗口按规划铺满",
                await harness.WaitRequestsAsync(core.Length).ConfigureAwait(false),
                $"等待 8s 只完成 {harness.Decoder.Count}/{core.Length} 次解码请求");

            var offsets = Enumerable.Range(0, Math.Min(core.Length, harness.Decoder.Count))
                .Select(index => RequestOffset(harness, index))
                .ToArray();
            c.True("规划顺序为 +1/+2 → −1 → +3 → −2/−3",
                offsets.SequenceEqual(core),
                "实际偏移 " + string.Join(",", offsets));

            int expectedCount = Math.Min(harness.ForwardLimit, PrefetchHarness.FileCount - 1 - PrefetchHarness.CurrentIndex)
                + Math.Min(harness.BackwardLimit, PrefetchHarness.CurrentIndex);
            c.True("按设置份数铺满前后窗口",
                await harness.WaitRequestsAsync(expectedCount).ConfigureAwait(false),
                $"等待 8s 只完成 {harness.Decoder.Count}/{expectedCount} 次解码请求");

            var requests = harness.Decoder.Requests;
            if (expectedCount > core.Length)
            {
                int farOffset = RequestOffset(harness, core.Length);
                c.True("外围邻居排核心窗口之后",
                    farOffset != int.MinValue && Math.Abs(farOffset) > 3,
                    $"第 {core.Length + 1} 个请求偏移 {Describe(harness, core.Length)}");
            }

            c.True("预取只解代理（不请求 Full）",
                requests.Count > 0 && requests.All(request => request.MaxLongEdge == PrefetchHarness.ProxyLongEdge),
                "请求长边 " + string.Join(",", requests.Select(request => request.MaxLongEdge?.ToString() ?? "Full")));
            c.True("预取不重复请求同一文件", requests.Select(request => request.Name).Distinct().Count() == requests.Count);
            c.Equal("预取覆盖前后可见窗口", expectedCount, requests.Count);

            // 等过一个 Full 预热窗口：规划完成后不应再出现额外解码请求。
            int beforeWarmDelay = harness.Decoder.Count;
            await Task.Delay(800).ConfigureAwait(false);
            c.Equal("预取完成后解码请求数保持稳定", beforeWarmDelay, harness.Decoder.Count);
        }
        finally
        {
            await harness.ResetAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 列表滚动预取：平衡/高性能档按档位份数预取可见区中心；节能档关闭列表滚动预载（0 份），
    /// 滚动停止后完全不调度任务（SETTINGS-06）。当前图保持为空，避免切换图触发的邻居预取污染观察。
    /// </summary>
    private static async Task RunVisibleCenterChecksAsync(Checks c, string root)
    {
        using var harness = PrefetchHarness.Create(c, root, "列表滚动预取");
        if (harness == null) return;

        try
        {
            harness.SetPerformanceMode(PerformanceMode.Balanced);
            int expected = Math.Min(harness.VisibleCenterLimit, PrefetchHarness.FileCount);
            c.True("平衡档列表滚动预载份数为正", expected > 0, $"actual={expected}");
            harness.SetProxyTarget(PrefetchHarness.ProxyLongEdge);
            c.Equal("滚动预取起跑前无解码请求", 0, harness.Decoder.Count);

            harness.ReportVisibleRange(0, PrefetchHarness.FileCount - 1);
            c.True("平衡档按份数预取可见区中心",
                await harness.WaitRequestsAsync(expected).ConfigureAwait(false),
                $"等待 8s 只完成 {harness.Decoder.Count}/{expected} 次解码请求");
            c.Equal("列表滚动预取数量与档位份数一致", expected, harness.Decoder.Count);
            c.True("列表滚动预取只解代理",
                harness.Decoder.Requests.All(request => request.MaxLongEdge == PrefetchHarness.ProxyLongEdge),
                "请求长边 " + string.Join(",",
                    harness.Decoder.Requests.Select(request => request.MaxLongEdge?.ToString() ?? "Full")));

            await harness.ResetAsync().ConfigureAwait(false);
            harness.SetPerformanceMode(PerformanceMode.PowerSaver);
            c.Equal("节能档关闭列表滚动预载", 0, harness.VisibleCenterLimit);
            harness.ReportVisibleRange(0, PrefetchHarness.FileCount - 1);
            await Task.Delay(harness.VisibleCenterDelayMs + 300).ConfigureAwait(false);
            c.Equal("节能档滚动停止后不调度任何预取", 0, harness.Decoder.Count);
            c.Equal("节能档滚动停止后无在队/在途工作", 0, harness.ActiveSchedulerKeys);
        }
        finally
        {
            await harness.ResetAsync().ConfigureAwait(false);
        }
    }

    private static void RunRawAlongsideChecks(Checks c, string root)
    {
        var window = Files(root, "a.jpg", "b.jpg", "c.arw", "d.jpg", "e.arw");
        c.Equal("两张 RAW 只选最近一个", 2, BitmapPrefetcher.SelectRawAlongsideIndex(window, 0, 1, 6, 6, 6));
        c.Equal("方向 +2 的 RAW", 2, BitmapPrefetcher.SelectRawAlongsideIndex(window, 0, 1, 6, 6, 2));

        var boundary = Files(root, "0.jpg", "1.jpg", "2.jpg", "3.jpg", "4.jpg", "5.jpg", "6.arw", "7.jpg");
        c.Equal("窗口边界 +6 入选", 6, BitmapPrefetcher.SelectRawAlongsideIndex(boundary, 0, 1, 10, 6, 6));
        c.Equal("窗口外 +6 不入选", -1, BitmapPrefetcher.SelectRawAlongsideIndex(boundary, 0, 1, 10, 6, 5));
        c.Equal("默认窗口 2 不含 +3",
            -1, BitmapPrefetcher.SelectRawAlongsideIndex(Files(root, "a.jpg", "b.jpg", "c.jpg", "d.arw"), 0, 1, 6, 6, 2));
        c.Equal("窗口 0 不放行",
            -1, BitmapPrefetcher.SelectRawAlongsideIndex(Files(root, "a.jpg", "b.arw"), 0, 1, 6, 6, 0));

        var capped = Files(root, "a.jpg", "b.jpg", "c.jpg", "d.jpg", "e.arw");
        c.Equal("超出配置前向份数不入选", -1, BitmapPrefetcher.SelectRawAlongsideIndex(capped, 0, 1, 3, 6, 6));
        c.Equal("前向份数边界入选", 3,
            BitmapPrefetcher.SelectRawAlongsideIndex(Files(root, "a.jpg", "b.jpg", "c.jpg", "d.arw"), 0, 1, 3, 6, 6));

        var backward = Files(root, "0.jpg", "1.jpg", "2.jpg", "3.arw", "4.jpg", "5.jpg", "6.jpg");
        c.Equal("超出配置后向份数不入选", -1, BitmapPrefetcher.SelectRawAlongsideIndex(backward, 6, -1, 6, 2, 6));
        c.Equal("后向份数边界入选", 3, BitmapPrefetcher.SelectRawAlongsideIndex(backward, 6, -1, 6, 3, 6));
        c.Equal("负方向沿实际方向选最近", 5,
            BitmapPrefetcher.SelectRawAlongsideIndex(
                Files(root, "0.jpg", "1.jpg", "2.jpg", "3.jpg", "4.jpg", "5.arw", "6.jpg"), 6, -1, 1, 6, 6));

        var forward = Files(root, "0.jpg", "1.jpg", "2.jpg", "3.arw", "4.jpg", "5.jpg", "6.jpg");
        c.Equal("方向 2 只按符号前进一格", 3, BitmapPrefetcher.SelectRawAlongsideIndex(forward, 0, 2, 6, 6, 6));
        c.Equal("方向 -2 只按符号后退一格", 3, BitmapPrefetcher.SelectRawAlongsideIndex(forward, 6, -2, 6, 6, 6));
        c.Equal("方向 0 不选中", -1, BitmapPrefetcher.SelectRawAlongsideIndex(forward, 0, 0, 6, 6, 6));
        c.Equal("末图向后越界", -1, BitmapPrefetcher.SelectRawAlongsideIndex(forward, 6, 1, 6, 6, 6));
        c.Equal("首图向前越界", -1, BitmapPrefetcher.SelectRawAlongsideIndex(forward, 0, -1, 6, 6, 6));
        c.Equal("无 RAW 不选中", -1,
            BitmapPrefetcher.SelectRawAlongsideIndex(Files(root, "a.jpg", "b.jpg", "c.jpg"), 1, 1, 6, 6, 6));
    }

    /// <summary>第 <paramref name="index"/> 次请求相对当前图的下标偏移；越界返回 int.MinValue。</summary>
    private static int RequestOffset(PrefetchHarness harness, int index)
    {
        var requests = harness.Decoder.Requests;
        if (index < 0 || index >= requests.Count) return int.MinValue;
        var name = Path.GetFileNameWithoutExtension(requests[index].Name);
        return int.TryParse(name, out int fileIndex) ? fileIndex - PrefetchHarness.CurrentIndex : int.MinValue;
    }

    private static string Describe(PrefetchHarness harness, int index)
    {
        var offset = RequestOffset(harness, index);
        return offset == int.MinValue ? "无请求" : offset.ToString();
    }

    private static List<ImageFile> Files(string root, params string[] names)
        => names.Select(name => new ImageFile(new LocalFileRef(Path.Combine(root, name)))).ToList();
}
