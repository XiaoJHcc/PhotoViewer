#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;

namespace CoreContractCheck;

/// <summary>
/// 压测驱动器契约：启动参数解析（模式大小写与未知回退、种子、思考间隔钳制）与纯函数翻页计划
/// （Sequential / Ab / Ab 单张回退 / Browse 确定性、相邻不重复、跳转窗口与锚点推进、边界）。
/// 只操作静态参数并逐项复原，不启动窗口、不读照片。
/// </summary>
internal static class StressFlipDriverChecks
{
    public static void Run(Checks c)
    {
        RunParseChecks(c);
        RunPlanChecks(c);
    }

    // ---- 参数解析 ----

    private static void RunParseChecks(Checks c)
    {
        c.Section("压测启动参数解析");

        var savedFolder = StressFlipDriver.PendingFolderPath;
        var savedFlips = StressFlipDriver.MaxFlips;
        var savedWarn = StressFlipDriver.WarnAtSeq;
        var savedMode = StressFlipDriver.Mode;
        var savedSeed = StressFlipDriver.Seed;
        var savedThink = StressFlipDriver.ThinkMs;
        try
        {
            ResetParseState();
            c.True("无 --pv-stress 时不激活", !StressFlipDriver.TryParseArgs(Array.Empty<string>(), Resolve));

            ResetParseState();
            c.True("顺序模式参数激活压测", StressFlipDriver.TryParseArgs(["--pv-stress=photos/run", "--pv-stress-mode=sequential"], Resolve));
            c.Equal("顺序模式", StressFlipMode.Sequential, StressFlipDriver.Mode);
            c.Equal("相对路径交给平台解析", "/resolved/photos/run", StressFlipDriver.PendingFolderPath);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-mode=AB"], Resolve);
            c.Equal("模式大小写不敏感（AB）", StressFlipMode.Ab, StressFlipDriver.Mode);
            c.Equal("绝对路径原样保留", "/tmp/pv", StressFlipDriver.PendingFolderPath);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-mode=Browse"], Resolve);
            c.Equal("浏览模式（Browse）", StressFlipMode.Browse, StressFlipDriver.Mode);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-mode=bRoWsE"], Resolve);
            c.Equal("浏览模式大小写不敏感", StressFlipMode.Browse, StressFlipDriver.Mode);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-mode=random"], Resolve);
            c.Equal("未知模式回退顺序模式", StressFlipMode.Sequential, StressFlipDriver.Mode);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv"], Resolve);
            c.Equal("缺省模式为顺序模式", StressFlipMode.Sequential, StressFlipDriver.Mode);

            ResetParseState();
            StressFlipDriver.Mode = StressFlipMode.Browse;
            c.True("Browse 不映射为 AbMode", !StressFlipDriver.AbMode);
            StressFlipDriver.AbMode = true;
            c.Equal("AbMode 置位切到 Ab", StressFlipMode.Ab, StressFlipDriver.Mode);
            StressFlipDriver.AbMode = false;
            c.Equal("AbMode 清零退回顺序模式", StressFlipMode.Sequential, StressFlipDriver.Mode);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-seed=2024"], Resolve);
            c.Equal("种子参数生效", 2024, StressFlipDriver.Seed);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-seed=-7"], Resolve);
            c.Equal("种子可为负数", -7, StressFlipDriver.Seed);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-think-ms=250"], Resolve);
            c.Equal("思考间隔生效", 250, StressFlipDriver.ThinkMs);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-think-ms=-50"], Resolve);
            c.Equal("思考间隔下限钳制为 0", 0, StressFlipDriver.ThinkMs);

            ResetParseState();
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-think-ms=20000"], Resolve);
            c.Equal("思考间隔上限钳制为 10000", 10000, StressFlipDriver.ThinkMs);

            ResetParseState();
            StressFlipDriver.ThinkMs = 123;
            StressFlipDriver.TryParseArgs(["--pv-stress=/tmp/pv", "--pv-stress-think-ms=abc"], Resolve);
            c.Equal("非法思考间隔保持原值", 123, StressFlipDriver.ThinkMs);

            ResetParseState();
            StressFlipDriver.TryParseArgs(
                ["--pv-stress=/tmp/pv", "--pv-stress-count=7", "--pv-stress-warn=3"], Resolve);
            c.Equal("翻页上限参数生效", 7, StressFlipDriver.MaxFlips);
            c.Equal("告警注入序号生效", 3, StressFlipDriver.WarnAtSeq);
        }
        finally
        {
            StressFlipDriver.PendingFolderPath = savedFolder;
            StressFlipDriver.MaxFlips = savedFlips;
            StressFlipDriver.WarnAtSeq = savedWarn;
            StressFlipDriver.Mode = savedMode;
            StressFlipDriver.Seed = savedSeed;
            StressFlipDriver.ThinkMs = savedThink;
        }
    }

    private static void ResetParseState()
    {
        StressFlipDriver.PendingFolderPath = null;
        StressFlipDriver.MaxFlips = 0;
        StressFlipDriver.WarnAtSeq = -1;
        StressFlipDriver.Mode = StressFlipMode.Sequential;
        StressFlipDriver.Seed = 42;
        StressFlipDriver.ThinkMs = 0;
    }

    private static string Resolve(string relative) => "/resolved/" + relative;

    // ---- 翻页计划 ----

    private static void RunPlanChecks(Checks c)
    {
        c.Section("压测翻页计划");

        var sequential = StressFlipDriver.BuildPlan(StressFlipMode.Sequential, 5, 7);
        c.Equal("Sequential 步数", 7, sequential.Count);
        c.Equal("Sequential 目标循环推进", "0,1,2,3,4,0,1",
            string.Join(",", sequential.Select(step => step.TargetIndex)));
        c.True("Sequential 动作名为 seq", sequential.All(step => step.Action == "seq"));
        c.Equal("Sequential 首步差为 0", 0, sequential[0].DeltaFromPrevious);
        c.Equal("Sequential 循环处差为 -4", -4, sequential[5].DeltaFromPrevious);
        c.True("Sequential 锚点跟随目标", sequential.All(step => step.AnchorIndex == step.TargetIndex));

        var ab = StressFlipDriver.BuildPlan(StressFlipMode.Ab, 4, 5);
        c.Equal("Ab 在最近两张之间切换", "0,1,0,1,0",
            string.Join(",", ab.Select(step => step.TargetIndex)));
        c.True("Ab 动作名为 ab", ab.All(step => step.Action == "ab"));
        c.Equal("Ab 往返差", "-1,1", string.Join(",", ab.Skip(2).Take(2).Select(step => step.DeltaFromPrevious)));

        var singleAb = StressFlipDriver.BuildPlan(StressFlipMode.Ab, 1, 3);
        c.Equal("Ab 单张回退顺序模式步数", 3, singleAb.Count);
        c.Equal("Ab 单张回退目标全为 0", "0,0,0",
            string.Join(",", singleAb.Select(step => step.TargetIndex)));
        c.True("Ab 单张回退动作名改为 seq", singleAb.All(step => step.Action == "seq"));

        var browse = StressFlipDriver.BuildPlan(StressFlipMode.Browse, 12, 60, 2024);
        var browseAgain = StressFlipDriver.BuildPlan(StressFlipMode.Browse, 12, 60, 2024);
        c.Equal("Browse 步数", 60, browse.Count);
        c.True("Browse 同种子生成同一序列", browse.SequenceEqual(browseAgain));
        c.Equal("Browse 从首图开始", 0, browse[0].TargetIndex);
        c.Equal("Browse 首图动作为 next", "next", browse[0].Action);

        var adjacentRepeat = Enumerable.Range(1, browse.Count - 1)
            .Any(index => browse[index].TargetIndex == browse[index - 1].TargetIndex);
        c.True("Browse 相邻翻转不重复同一索引", !adjacentRepeat);

        bool jumpInWindow = true;
        bool jumpKeepsAnchor = true;
        bool nextAdvancesAnchor = true;
        for (int i = 1; i < browse.Count; i++)
        {
            var step = browse[i];
            var previous = browse[i - 1];
            switch (step.Action)
            {
                case "jump":
                    if (step.TargetIndex < step.AnchorIndex - 3 || step.TargetIndex > step.AnchorIndex + 3)
                        jumpInWindow = false;
                    if (step.AnchorIndex != previous.AnchorIndex)
                        jumpKeepsAnchor = false;
                    break;
                case "next":
                    if (step.TargetIndex != step.AnchorIndex)
                        nextAdvancesAnchor = false;
                    int first = (previous.AnchorIndex + 1) % 12;
                    int second = (previous.AnchorIndex + 2) % 12;
                    if (step.AnchorIndex != first && step.AnchorIndex != second)
                        nextAdvancesAnchor = false;
                    break;
            }
        }

        c.True("Browse jump 严格落在锚点 ±3 窗口", jumpInWindow);
        c.True("Browse jump 不推进锚点", jumpKeepsAnchor);
        c.True("Browse next 推进锚点并切到锚点", nextAdvancesAnchor);

        var pair = StressFlipDriver.BuildPlan(StressFlipMode.Browse, 2, 40, 9);
        var pairRepeat = Enumerable.Range(1, pair.Count - 1)
            .Any(index => pair[index].TargetIndex == pair[index - 1].TargetIndex);
        c.True("Browse 两张列表也不相邻重复", !pairRepeat);
        c.True("Browse 两张列表跳转仍在 ±3 窗口",
            pair.All(step => step.Action != "jump"
                || (step.TargetIndex >= step.AnchorIndex - 3 && step.TargetIndex <= step.AnchorIndex + 3)));

        c.Equal("fileCount 为 0 时无计划", 0, StressFlipDriver.BuildPlan(StressFlipMode.Browse, 0, 5).Count);
        c.Equal("fileCount 为负时无计划", 0, StressFlipDriver.BuildPlan(StressFlipMode.Sequential, -3, 5).Count);
        c.Equal("flips 为 0 时无计划", 0, StressFlipDriver.BuildPlan(StressFlipMode.Browse, 8, 0).Count);
        c.Equal("flips 为负时无计划", 0, StressFlipDriver.BuildPlan(StressFlipMode.Ab, 8, -2).Count);

        var single = StressFlipDriver.BuildPlan(StressFlipMode.Browse, 1, 4);
        c.Equal("Browse 单张步数", 4, single.Count);
        c.True("Browse 单张目标恒为 0", single.All(step => step.TargetIndex == 0));
        c.True("Browse 单张动作恒为 next", single.All(step => step.Action == "next" && step.AnchorIndex == 0));
        c.True("Browse 单张不产生位移",
            single.All(step => step.DeltaFromPrevious == 0));
    }
}
#endif
