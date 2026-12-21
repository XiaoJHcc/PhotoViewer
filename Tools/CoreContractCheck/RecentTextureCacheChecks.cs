using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// CACHE-08：平台中立 GPU 最近纹理缓存状态机的契约自检。
/// 覆盖默认窗口容量、当前/最近命中与 MRU 查找、LRU 淘汰与空池退役、
/// 弱引用死条目清理、压力不保留、两种字节预算模式、换图前钩子、清理入口与双泛型字节委托。
/// </summary>
internal static class RecentTextureCacheChecks
{
    public static void Run(Checks c)
    {
        RunDefaultCapacity(c);
        RunHitsAndMru(c);
        RunSwapLruAndSparePool(c);
        RunTryTakeSpare(c);
        RunDeadEntryPruning(c);
        RunRetainFalse(c);
        RunByteLimitWithoutSpare(c);
        RunByteLimitWithSpare(c);
        RunBeforeRetireHook(c);
        RunTrimAndClearAll(c);
        RunDualGenericDistinctBytes(c);
    }

    private static void RunDefaultCapacity(Checks c)
    {
        c.Section("CACHE-08 默认最近纹理窗口容量");
        c.Equal("纹理窗口半径 3", 3, TextureCacheGeometry.WindowRadius);
        c.Equal("最近纹理默认容量为 7", 7, TextureCacheGeometry.RecentCapacity);

        var alive = new HashSet<string>(StringComparer.Ordinal);
        var released = new List<string>();
        var cache = new RecentTextureCache<FakeEntry>(
            entryBytes: entry => entry.Bytes,
            isEntryAlive: entry => alive.Contains(entry.Id),
            releaseEntry: entry => released.Add(entry.Id));

        var entries = new List<FakeEntry>();
        for (int i = 0; i <= 8; i++)
        {
            var entry = new FakeEntry("e" + i, 100);
            alive.Add(entry.Id);
            entries.Add(entry);
            cache.SwapCurrent(entry, true, long.MaxValue);
        }

        c.Equal("默认容量保留 7 份非当前纹理", 7, cache.RecentCount);
        c.Equal("默认空池容量为 1", 1, cache.SpareCount);
        c.True("当前纹理为最后切换的一张", ReferenceEquals(entries[8], cache.Current));
        c.True("最旧纹理被移出最近缓存", !cache.Contains(entry => entry.Id == "e0"));
        c.True("较新纹理仍留在最近缓存", cache.Contains(entry => entry.Id == "e1")
            && cache.Contains(entry => entry.Id == "e7"));
        c.Equal("窗口满载时溢出不触发释放", 0, released.Count);

        var extra = new FakeEntry("e9", 100);
        alive.Add(extra.Id);
        cache.SwapCurrent(extra, true, long.MaxValue);
        c.Equal("超出默认容量后继续淘汰最旧纹理", 7, cache.RecentCount);
        c.True("空池已满时被淘汰纹理直接释放",
            released.Count == 1 && released[0] == "e1",
            "释放项=" + string.Join(",", released));
    }

    private static void RunHitsAndMru(Checks c)
    {
        c.Section("CACHE-08 当前/最近命中与 MRU 优先查找");
        var r = new Recorder();
        var cache = r.NewCache(recentCapacity: 7, spareCapacity: 0);

        var e0 = r.Entry("e0");
        var e1 = r.Entry("e1");
        var e2 = r.Entry("e2");
        var e3 = r.Entry("e3");
        cache.SwapCurrent(e0, true, long.MaxValue);
        cache.SwapCurrent(e1, true, long.MaxValue);
        cache.SwapCurrent(e2, true, long.MaxValue);
        cache.SwapCurrent(e3, true, long.MaxValue);

        c.True("Contains 命中当前纹理", cache.Contains(entry => entry.Id == "e3"));
        c.True("Contains 命中最近纹理", cache.Contains(entry => entry.Id == "e0"));
        c.True("Contains 未命中缺失纹理", !cache.Contains(entry => entry.Id == "missing"));
        c.Equal("Contains 不改变最近缓存计数", 3, cache.RecentCount);

        var currentHit = cache.TryTakeRecent(entry => entry.Id == "e3");
        c.True("TryTakeRecent 不检查当前纹理", currentHit is null);
        c.True("TryTakeRecent 不改变当前纹理", ReferenceEquals(e3, cache.Current));
        c.Equal("TryTakeRecent 未命中最近纹理不改变计数", 3, cache.RecentCount);

        var taken = cache.TryTakeRecent(entry => entry.Id == "e0");
        c.True("TryTakeRecent 摘取匹配的最近纹理", ReferenceEquals(e0, taken));
        c.Equal("TryTakeRecent 命中后最近计数减一", 2, cache.RecentCount);
        c.True("TryTakeRecent 摘取后不再命中", !cache.Contains(entry => entry.Id == "e0"));

        var dupA = new FakeEntry("dup-a", 100, "dup");
        var dupB = new FakeEntry("dup-b", 100, "dup");
        r.Alive.Add(dupA.Id);
        r.Alive.Add(dupB.Id);
        cache.Remember(dupA, true, long.MaxValue);
        cache.Remember(dupB, true, long.MaxValue);
        var firstMru = cache.TryTakeRecent(entry => entry.Tag == "dup");
        var secondMru = cache.TryTakeRecent(entry => entry.Tag == "dup");
        c.True("TryTakeRecent 从最近使用端优先摘取最新条目", ReferenceEquals(dupB, firstMru));
        c.True("TryTakeRecent 继续摘取同条件下一条", ReferenceEquals(dupA, secondMru));
        c.True("同条件条目全部摘取后不再命中", !cache.Contains(entry => entry.Tag == "dup"));
    }

    private static void RunSwapLruAndSparePool(Checks c)
    {
        c.Section("CACHE-08 SwapCurrent 入最近缓存、LRU 淘汰与空池退役");
        var r = new Recorder();
        var cache = r.NewCache(recentCapacity: 3, spareCapacity: 2);

        for (int i = 0; i <= 6; i++)
        {
            var entry = r.Entry("e" + i, 100);
            cache.SwapCurrent(entry, true, long.MaxValue);
        }

        c.Equal("SwapCurrent 超容量后最近缓存封顶 3", 3, cache.RecentCount);
        c.Equal("被淘汰的旧纹理填满空池至 spareCapacity", 2, cache.SpareCount);
        c.True("最近缓存保留最近三份",
            cache.Contains(entry => entry.Id == "e3")
            && cache.Contains(entry => entry.Id == "e4")
            && cache.Contains(entry => entry.Id == "e5"));
        c.True("当前纹理不计入最近缓存",
            cache.Current?.Id == "e6"
            && cache.TryTakeRecent(entry => entry.Id == "e6") is null
            && cache.RecentCount == 3,
            $"Current={cache.Current?.Id}；RecentCount={cache.RecentCount}");
        c.True("最早淘汰的两份转入空池",
            r.ExtractedEntries.Count == 2
            && r.ExtractedEntries[0] == "e0"
            && r.ExtractedEntries[1] == "e1"
            && r.ExtractedSpares[0].Id == "e0-spare"
            && r.ExtractedSpares[1].Id == "e1-spare",
            "提取项=" + string.Join(",", r.ExtractedEntries));
        c.True("空池已满后继续淘汰最久最近纹理直接释放",
            r.ReleasedEntries.Count == 1 && r.ReleasedEntries[0] == "e2",
            "释放项=" + string.Join(",", r.ReleasedEntries));

        // 单张字节超限：不入空池，直接释放。
        var oversizedRecorder = new Recorder();
        var oversizeCache = oversizedRecorder.NewCache(
            recentCapacity: 1,
            spareCapacity: 2,
            maxSpareEntryBytes: 1000);
        var small1 = oversizedRecorder.Entry("small1", 900);
        var small2 = oversizedRecorder.Entry("small2", 900);
        var large1 = oversizedRecorder.Entry("large1", 1001);
        var large2 = oversizedRecorder.Entry("large2", 1500);
        oversizeCache.Remember(small1, true, long.MaxValue);
        oversizeCache.Remember(small2, true, long.MaxValue);
        oversizeCache.Remember(large1, true, long.MaxValue);
        c.Equal("不超过 maxSpareEntryBytes 的淘汰项进入空池", 2, oversizeCache.SpareCount);
        c.True("不超过上限项均已提取为空纹理",
            oversizedRecorder.ExtractedEntries.SequenceEqual(["small1", "small2"]),
            "提取项=" + string.Join(",", oversizedRecorder.ExtractedEntries));

        oversizeCache.Remember(large2, true, long.MaxValue);
        c.True("超过 maxSpareEntryBytes 的淘汰项未进入空池",
            !oversizedRecorder.ExtractedEntries.Contains("large1"));
        c.True("超过 maxSpareEntryBytes 的淘汰项直接释放",
            oversizedRecorder.ReleasedEntries.Contains("large1"),
            "释放项=" + string.Join(",", oversizedRecorder.ReleasedEntries));
        c.Equal("单张字节上限不改变空池容量", 2, oversizeCache.SpareCount);
        c.Equal("最近缓存仍按容量保留最新条目", 1, oversizeCache.RecentCount);
        c.True("最新条目仍在最近缓存", oversizeCache.Contains(entry => entry.Id == "large2"));

        // spareCapacity=0 时禁用空池：退役直接释放。
        var noSpareRecorder = new Recorder();
        var noSpareCache = noSpareRecorder.NewCache(recentCapacity: 1, spareCapacity: 0);
        var a = noSpareRecorder.Entry("a", 100);
        var b = noSpareRecorder.Entry("b", 100);
        noSpareCache.Remember(a, true, long.MaxValue);
        noSpareCache.Remember(b, true, long.MaxValue);
        c.Equal("spareCapacity=0 不保留空纹理", 0, noSpareCache.SpareCount);
        c.True("spareCapacity=0 时淘汰项直接释放",
            noSpareRecorder.ReleasedEntries.SequenceEqual(["a"])
            && noSpareRecorder.ExtractedEntries.Count == 0,
            "释放项=" + string.Join(",", noSpareRecorder.ReleasedEntries));
    }

    private static void RunTryTakeSpare(Checks c)
    {
        c.Section("CACHE-08 TryTakeSpare 复用与字节记账");
        var r = new Recorder();
        var cache = r.NewCache(recentCapacity: 1, spareCapacity: 1);

        var e1 = r.Entry("e1", 400);
        var e2 = r.Entry("e2", 500);
        var e3 = r.Entry("e3", 600);
        cache.SwapCurrent(e1, true, long.MaxValue);
        cache.SwapCurrent(e2, true, long.MaxValue);
        cache.SwapCurrent(e3, true, long.MaxValue);

        c.Equal("记账：当前字节", 600L, cache.CurrentBytes);
        c.Equal("记账：最近字节", 500L, cache.RecentBytes);
        c.Equal("记账：空池字节", 400L, cache.SpareBytes);
        c.Equal("记账：总字节为三者之和", 1500L, cache.TotalBytes);
        c.Equal("空池恰有一份", 1, cache.SpareCount);

        var miss = cache.TryTakeSpare(spare => spare.Id == "missing-spare");
        c.True("TryTakeSpare 未命中返回 null", miss is null);
        c.Equal("TryTakeSpare 未命中不改变空池计数", 1, cache.SpareCount);
        c.Equal("TryTakeSpare 未命中不改变空池字节", 400L, cache.SpareBytes);
        c.Equal("TryTakeSpare 未命中不改变总字节", 1500L, cache.TotalBytes);

        var reused = cache.TryTakeSpare(spare => spare.Id == "e1-spare");
        c.True("TryTakeSpare 复用匹配空纹理", reused is not null
            && ReferenceEquals(reused, r.ExtractedSpares[0]));
        c.Equal("取走空纹理后 SpareCount 归零", 0, cache.SpareCount);
        c.Equal("取走空纹理后 SpareBytes 归零", 0L, cache.SpareBytes);
        c.Equal("取走空纹理后 TotalBytes 扣除空池字节", 1100L, cache.TotalBytes);
        c.Equal("取走空纹理不影响当前字节", 600L, cache.CurrentBytes);
        c.Equal("取走空纹理不影响最近字节", 500L, cache.RecentBytes);
    }

    private static void RunDeadEntryPruning(Checks c)
    {
        c.Section("CACHE-08 弱引用死条目清理");
        var r = new Recorder();
        var cache = r.NewCache(recentCapacity: 4, spareCapacity: 1);
        var e1 = r.Entry("e1", 100);
        var e2 = r.Entry("e2", 100);
        var e3 = r.Entry("e3", 100);
        cache.Remember(e1, true, long.MaxValue);
        cache.Remember(e2, true, long.MaxValue);

        r.Kill(e1.Id);
        cache.Remember(e3, true, long.MaxValue);
        c.Equal("Remember 在入新条目前清理死条目", 2, cache.RecentCount);
        c.True("死条目从最近缓存移除且不在当前", !cache.Contains(entry => entry.Id == "e1"));
        c.True("死条目经空池路径干净退役",
            r.ExtractedEntries.SequenceEqual(["e1"]) && cache.SpareCount == 1,
            "提取项=" + string.Join(",", r.ExtractedEntries));

        var swapRecorder = new Recorder();
        var swapCache = swapRecorder.NewCache(recentCapacity: 3, spareCapacity: 0);
        var alive1 = swapRecorder.Entry("alive1", 100);
        var alive2 = swapRecorder.Entry("alive2", 100);
        var current = swapRecorder.Entry("current", 100);
        var next = swapRecorder.Entry("next", 100);
        swapCache.Remember(alive1, true, long.MaxValue);
        swapCache.Remember(alive2, true, long.MaxValue);
        swapCache.SwapCurrent(current, true, long.MaxValue);
        swapRecorder.Kill(alive1.Id);
        swapCache.SwapCurrent(next, true, long.MaxValue);
        c.True("SwapCurrent 同步清理最近缓存中的死条目",
            !swapCache.Contains(entry => entry.Id == "alive1")
            && swapCache.Contains(entry => entry.Id == "alive2")
            && swapCache.Contains(entry => entry.Id == "current"));
        c.True("SwapCurrent 清理出的死条目直接释放",
            swapRecorder.ReleasedEntries.SequenceEqual(["alive1"]),
            "释放项=" + string.Join(",", swapRecorder.ReleasedEntries));

        var deadRecorder = new Recorder();
        var deadCache = deadRecorder.NewCache(recentCapacity: 4, spareCapacity: 0);
        var live = deadRecorder.Entry("live", 100);
        deadCache.Remember(live, true, long.MaxValue);
        var dead = new FakeEntry("dead", 100);
        deadCache.Remember(dead, true, long.MaxValue);
        c.Equal("压入死条目不会存入最近缓存", 1, deadCache.RecentCount);
        c.True("压入死条目后最近缓存不含该条目",
            !deadCache.Contains(entry => entry.Id == "dead")
            && deadCache.TryTakeRecent(entry => entry.Id == "dead") is null);
        c.Equal("压入死条目后最近字节只计存活条目", 100L, deadCache.RecentBytes);
        c.True("压入死条目直接释放且不占空池",
            deadRecorder.ReleasedEntries.SequenceEqual(["dead"]) && deadCache.SpareCount == 0,
            "释放项=" + string.Join(",", deadRecorder.ReleasedEntries));
    }

    private static void RunRetainFalse(Checks c)
    {
        c.Section("CACHE-08 retain=false 立即丢弃非当前纹理");
        var r = new Recorder();
        var cache = r.NewCache(recentCapacity: 2, spareCapacity: 1);
        for (int i = 0; i <= 3; i++)
        {
            var entry = r.Entry("e" + i, 100);
            cache.SwapCurrent(entry, true, long.MaxValue);
        }

        c.Equal("准备态：当前 + 2 最近 + 1 空池",
            (2, 1, 0), (cache.RecentCount, cache.SpareCount, r.ReleasedEntries.Count));
        var extractedBefore = r.ExtractedEntries.Count;
        var next = r.Entry("next", 200);
        cache.SwapCurrent(next, false, long.MaxValue);

        c.True("retain=false 后 Current 换为新纹理", ReferenceEquals(next, cache.Current));
        c.Equal("retain=false 清空最近缓存", 0, cache.RecentCount);
        c.Equal("retain=false 清空空池", 0, cache.SpareCount);
        c.Equal("retain=false 清空最近字节", 0L, cache.RecentBytes);
        c.Equal("retain=false 清空空池字节", 0L, cache.SpareBytes);
        c.Equal("retain=false 后 TotalBytes 只余当前纹理", 200L, cache.TotalBytes);
        c.True("retain=false 立即释放被换下纹理且不进入空池",
            r.ReleasedEntries.Contains("e3")
            && r.ReleasedEntries.Contains("e1")
            && r.ReleasedEntries.Contains("e2")
            && r.ExtractedEntries.Count == extractedBefore,
            "释放项=" + string.Join(",", r.ReleasedEntries)
            + "；提取项=" + string.Join(",", r.ExtractedEntries));
        c.True("retain=false 释放最近纹理与空池内容",
            r.ReleasedSpares.Contains("e0-spare")
            && !r.ReleasedEntries.Contains("next")
            && r.ReleasedEntries.Contains("e1")
            && r.ReleasedEntries.Contains("e2"),
            "释放空池=" + string.Join(",", r.ReleasedSpares)
            + "；释放条目=" + string.Join(",", r.ReleasedEntries));
    }

    private static void RunByteLimitWithoutSpare(Checks c)
    {
        c.Section("CACHE-08 字节上限：Apple/Windows 模式（空池不计入预算）");
        var r = new Recorder();
        var cache = r.NewCache(
            recentCapacity: 5,
            spareCapacity: 1,
            includeSpareInRecentBudget: false);

        var e1 = r.Entry("e1", 100);
        var e2 = r.Entry("e2", 100);
        var e3 = r.Entry("e3", 100);
        cache.Remember(e1, true, recentByteCap: 250);
        cache.Remember(e2, true, recentByteCap: 250);
        cache.Remember(e3, true, recentByteCap: 250);

        c.True("超预算后最近字节不超过上限",
            cache.RecentBytes <= 250 && cache.RecentBytes == 200,
            $"RecentBytes={cache.RecentBytes}");
        c.True("按最旧优先淘汰到空池",
            !cache.Contains(entry => entry.Id == "e1")
            && cache.Contains(entry => entry.Id == "e2")
            && cache.Contains(entry => entry.Id == "e3")
            && r.ExtractedEntries.SequenceEqual(["e1"])
            && cache.SpareCount == 1,
            "提取项=" + string.Join(",", r.ExtractedEntries));
        c.Equal("空池不计入最近预算上限判定", 100L, cache.SpareBytes);

        var oversized = r.Entry("oversized", 500);
        cache.Remember(oversized, true, recentByteCap: 250);
        c.True("单张超预算条目不得留在最近缓存",
            !cache.Contains(entry => entry.Id == "oversized")
            && cache.RecentCount == 0
            && cache.RecentBytes == 0,
            $"RecentCount={cache.RecentCount}；RecentBytes={cache.RecentBytes}");
        c.True("超预算淘汰仍按最旧顺序继续释放",
            r.ReleasedEntries.SequenceEqual(["e2", "e3", "oversized"]),
            "释放项=" + string.Join(",", r.ReleasedEntries));
        c.True("最近字节清零后空池仍保留", cache.SpareCount == 1 && cache.SpareBytes == 100);
    }

    private static void RunByteLimitWithSpare(Checks c)
    {
        c.Section("CACHE-08 字节上限：Android 模式（空池计入预算）");
        var r = new Recorder();
        var cache = r.NewCache(
            recentCapacity: 2,
            spareCapacity: 2,
            includeSpareInRecentBudget: true);

        for (int i = 1; i <= 4; i++)
        {
            var entry = r.Entry("e" + i, 100);
            cache.Remember(entry, true, long.MaxValue);
        }

        c.True("准备态：2 最近 + 2 空池，共 400 字节",
            cache.RecentCount == 2 && cache.SpareCount == 2
            && cache.RecentBytes == 200 && cache.SpareBytes == 200,
            $"recent={cache.RecentBytes} spare={cache.SpareBytes}");

        // 预算 300：先丢弃最旧空池 s1（100），剩余 300 达标，不再动最近缓存。
        cache.EnforceByteLimit(300);
        c.True("计入预算模式先丢最旧空池",
            cache.SpareCount == 1
            && r.ReleasedSpares.SequenceEqual(["e1-spare"])
            && r.ExtractedSpares[1].Id == "e2-spare",
            "释放空池=" + string.Join(",", r.ReleasedSpares));
        c.True("仅丢空池即达标时最近缓存不变",
            cache.RecentCount == 2
            && cache.Contains(entry => entry.Id == "e3")
            && cache.Contains(entry => entry.Id == "e4")
            && r.ReleasedEntries.Count == 0);
        c.True("计入预算模式预算满足 RecentBytes + SpareBytes <= cap",
            cache.RecentBytes + cache.SpareBytes <= 300
            && cache.RecentBytes + cache.SpareBytes == 300,
            $"合计={cache.RecentBytes + cache.SpareBytes}");

        // 预算 150：空池全部丢弃后仍超限，再释放最旧最近纹理，合计回到 100。
        cache.EnforceByteLimit(150);
        c.True("空池清空后继续释放最旧最近纹理",
            r.ReleasedSpares.SequenceEqual(["e1-spare", "e2-spare"]),
            "释放空池=" + string.Join(",", r.ReleasedSpares));
        c.True("计入预算模式淘汰最近纹理直接释放而不转入空池",
            r.ReleasedEntries.SequenceEqual(["e3"])
            && r.ExtractedEntries.Count == 2
            && cache.SpareCount == 0,
            "释放条目=" + string.Join(",", r.ReleasedEntries)
            + "；提取项=" + string.Join(",", r.ExtractedEntries));
        c.True("计入预算模式释放最近纹理后保留最新一条且合计达标",
            cache.RecentCount == 1
            && cache.Contains(entry => entry.Id == "e4")
            && cache.RecentBytes == 100
            && cache.RecentBytes + cache.SpareBytes <= 150);

        cache.EnforceByteLimit(0);
        c.True("计入预算模式零预算清空全部非当前纹理",
            cache.RecentCount == 0
            && cache.SpareCount == 0
            && cache.RecentBytes == 0
            && cache.SpareBytes == 0
            && r.ReleasedEntries.SequenceEqual(["e3", "e4"]),
            "释放条目=" + string.Join(",", r.ReleasedEntries));
    }

    private static void RunBeforeRetireHook(Checks c)
    {
        c.Section("CACHE-08 beforeRetirePrevious 换图前钩子");
        var r = new Recorder();
        var cache = r.NewCache(recentCapacity: 0, spareCapacity: 1);
        var previous = r.Entry("previous", 100);
        var next = r.Entry("next", 100);
        cache.SwapCurrent(previous, true, long.MaxValue);
        c.Equal("首个当前纹理无旧图，不触发钩子", 0, r.Events.Count);

        FakeEntry? seen = null;
        cache.SwapCurrent(next, true, long.MaxValue, entry =>
        {
            seen = entry;
            r.Events.Add("before:" + entry.Id);
        });

        c.True("钩子收到被换下的旧当前纹理", ReferenceEquals(previous, seen));
        c.True("钩子在退役旧纹理之前执行",
            r.Events.SequenceEqual(["before:previous", "extract:previous"]),
            "事件顺序=" + string.Join(",", r.Events));
        c.Equal("钩子执行后旧纹理进入空池", 1, cache.SpareCount);

        var releaseRecorder = new Recorder();
        var releaseCache = releaseRecorder.NewCache(recentCapacity: 0, spareCapacity: 0);
        var releasePrevious = releaseRecorder.Entry("releasePrevious", 100);
        var releaseNext = releaseRecorder.Entry("releaseNext", 100);
        releaseCache.SwapCurrent(releasePrevious, true, long.MaxValue);
        releaseCache.SwapCurrent(releaseNext, true, long.MaxValue, entry =>
            releaseRecorder.Events.Add("before:" + entry.Id));
        c.True("钩子在直接释放旧纹理之前执行",
            releaseRecorder.Events.SequenceEqual(["before:releasePrevious", "release:releasePrevious"])
            && releaseRecorder.ReleasedEntries.SequenceEqual(["releasePrevious"]),
            "事件顺序=" + string.Join(",", releaseRecorder.Events));

        int hookCalls = 0;
        releaseCache.SwapCurrent(releaseNext, true, long.MaxValue, _ => hookCalls++);
        c.Equal("同一引用切换不触发钩子", 0, hookCalls);
        c.True("同一引用切换不改变当前纹理", ReferenceEquals(releaseNext, releaseCache.Current));
    }

    private static void RunTrimAndClearAll(Checks c)
    {
        c.Section("CACHE-08 TrimRecentAndSpares 与 ClearAll");
        foreach (bool releaseResources in new[] { true, false })
        {
            var r = new Recorder();
            var cache = r.NewCache(recentCapacity: 2, spareCapacity: 1);
            for (int i = 0; i <= 3; i++)
            {
                var entry = r.Entry("e" + i, 100);
                cache.SwapCurrent(entry, true, long.MaxValue);
            }

            var current = cache.Current;
            cache.TrimRecentAndSpares(releaseResources);
            c.True($"TrimRecentAndSpares(release={releaseResources}) 保留当前纹理",
                ReferenceEquals(current, cache.Current) && cache.CurrentBytes == 100);
            c.True($"TrimRecentAndSpares(release={releaseResources}) 清空最近与空池",
                cache.RecentCount == 0 && cache.SpareCount == 0
                && cache.RecentBytes == 0 && cache.SpareBytes == 0
                && cache.TotalBytes == 100);
            if (releaseResources)
            {
                c.True("TrimRecentAndSpares(release=true) 释放最近与空池资源",
                    r.ReleasedEntries.SequenceEqual(["e1", "e2"])
                    && r.ReleasedSpares.SequenceEqual(["e0-spare"]),
                    "释放条目=" + string.Join(",", r.ReleasedEntries)
                    + "；释放空池=" + string.Join(",", r.ReleasedSpares));
            }
            else
            {
                c.True("TrimRecentAndSpares(release=false) 不调用释放委托",
                    r.ReleasedEntries.Count == 0 && r.ReleasedSpares.Count == 0,
                    "释放条目=" + string.Join(",", r.ReleasedEntries)
                    + "；释放空池=" + string.Join(",", r.ReleasedSpares));
            }
        }

        foreach (bool releaseResources in new[] { true, false })
        {
            var r = new Recorder();
            var cache = r.NewCache(recentCapacity: 2, spareCapacity: 1);
            for (int i = 0; i <= 3; i++)
            {
                var entry = r.Entry("e" + i, 100);
                cache.SwapCurrent(entry, true, long.MaxValue);
            }

            cache.ClearAll(releaseResources);
            c.True($"ClearAll(release={releaseResources}) 清空全部含当前纹理",
                cache.Current is null && cache.CurrentBytes == 0
                && cache.RecentCount == 0 && cache.SpareCount == 0
                && cache.TotalBytes == 0);
            if (releaseResources)
            {
                c.True("ClearAll(release=true) 释放当前、最近与空池资源",
                    r.ReleasedEntries.SequenceEqual(["e3", "e1", "e2"])
                    && r.ReleasedSpares.SequenceEqual(["e0-spare"]),
                    "释放条目=" + string.Join(",", r.ReleasedEntries)
                    + "；释放空池=" + string.Join(",", r.ReleasedSpares));
            }
            else
            {
                c.True("ClearAll(release=false) 不调用释放委托",
                    r.ReleasedEntries.Count == 0 && r.ReleasedSpares.Count == 0,
                    "释放条目=" + string.Join(",", r.ReleasedEntries)
                    + "；释放空池=" + string.Join(",", r.ReleasedSpares));
            }
        }
    }

    private static void RunDualGenericDistinctBytes(Checks c)
    {
        c.Section("CACHE-08 双泛型条目/空纹理独立字节委托");
        var alive = new HashSet<string>(StringComparer.Ordinal);
        var releasedEntries = new List<string>();
        var releasedSpares = new List<string>();
        var extractedSpares = new List<MetalTextureHandle>();
        var cache = new RecentTextureCache<CachedTexture, MetalTextureHandle>(
            entryBytes: entry => entry.EntryBytes,
            spareBytes: spare => spare.Bytes,
            isEntryAlive: entry => alive.Contains(entry.Id),
            tryExtractSpare: entry =>
            {
                var handle = new MetalTextureHandle(entry.Id + ":mtl", entry.TextureBytes);
                extractedSpares.Add(handle);
                return handle;
            },
            releaseEntry: entry => releasedEntries.Add(entry.Id),
            releaseSpare: spare => releasedSpares.Add(spare.Id),
            recentCapacity: 1,
            spareCapacity: 1);

        var a = new CachedTexture("a", entryBytes: 400, textureBytes: 150);
        var b = new CachedTexture("b", entryBytes: 500, textureBytes: 250);
        var current = new CachedTexture("c", entryBytes: 600, textureBytes: 350);
        alive.UnionWith(["a", "b", "c"]);
        cache.SwapCurrent(a, true, long.MaxValue);
        cache.SwapCurrent(b, true, long.MaxValue);
        cache.SwapCurrent(current, true, long.MaxValue);

        c.True("双泛型当前纹理字节取 entryBytes 委托", cache.CurrentBytes == 600);
        c.True("双泛型最近纹理字节取 entryBytes 委托", cache.RecentBytes == 500);
        c.True("双泛型空纹理字节取 spareBytes 委托", cache.SpareBytes == 150 && cache.SpareBytes != a.EntryBytes,
            $"SpareBytes={cache.SpareBytes}");
        c.True("双泛型总字节为三类字节之和", cache.TotalBytes == 1250,
            $"TotalBytes={cache.TotalBytes}");
        c.True("双泛型提取的空纹理句柄由条目转换",
            extractedSpares.Count == 1
            && extractedSpares[0].Id == "a:mtl"
            && extractedSpares[0].Bytes == 150);

        var reused = cache.TryTakeSpare(spare => spare.Id == "a:mtl");
        c.True("双泛型 TryTakeSpare 复用匹配句柄",
            reused is not null && ReferenceEquals(reused, extractedSpares[0]));
        c.True("双泛型取走空纹理后记账更新",
            cache.SpareCount == 0 && cache.SpareBytes == 0
            && cache.RecentBytes == 500 && cache.CurrentBytes == 600
            && cache.TotalBytes == 1100);

        var taken = cache.TryTakeRecent(entry => entry.Id == "b");
        c.True("双泛型 TryTakeRecent 摘取匹配条目",
            ReferenceEquals(taken, b)
            && cache.RecentCount == 0 && cache.RecentBytes == 0
            && cache.TotalBytes == 600);

        var d = new CachedTexture("d", entryBytes: 700, textureBytes: 450);
        var e = new CachedTexture("e", entryBytes: 800, textureBytes: 550);
        alive.UnionWith(["d", "e"]);
        cache.SwapCurrent(d, true, long.MaxValue);
        cache.SwapCurrent(e, true, long.MaxValue);
        c.True("双泛型退役条目再次提取为独立空纹理句柄",
            extractedSpares.Count == 2
            && extractedSpares[1].Id == "c:mtl"
            && extractedSpares[1].Bytes == 350
            && cache.SpareCount == 1 && cache.RecentCount == 1);

        cache.TrimRecentAndSpares(releaseResources: true);
        c.True("双泛型释放委托分别承接条目与空纹理句柄",
            releasedEntries.SequenceEqual(["d"])
            && releasedSpares.SequenceEqual(["c:mtl"])
            && ReferenceEquals(e, cache.Current)
            && cache.CurrentBytes == 800 && cache.RecentCount == 0 && cache.SpareCount == 0,
            "释放条目=" + string.Join(",", releasedEntries)
            + "；释放空池=" + string.Join(",", releasedSpares));
    }

    private sealed class FakeEntry
    {
        public FakeEntry(string id, long bytes, string? tag = null)
        {
            Id = id;
            Bytes = bytes;
            Tag = tag ?? id;
        }

        public string Id { get; }

        public long Bytes { get; }

        public string Tag { get; }
    }

    private sealed class FakeSpare
    {
        public FakeSpare(string id, long bytes)
        {
            Id = id;
            Bytes = bytes;
        }

        public string Id { get; }

        public long Bytes { get; }
    }

    /// <summary>Apple 形状的已上传条目：同时记录条目估算字节与底层纹理字节。</summary>
    private sealed class CachedTexture
    {
        public CachedTexture(string id, long entryBytes, long textureBytes)
        {
            Id = id;
            EntryBytes = entryBytes;
            TextureBytes = textureBytes;
        }

        public string Id { get; }

        public long EntryBytes { get; }

        public long TextureBytes { get; }
    }

    /// <summary>Apple 形状的空纹理句柄：与条目类型不同，字节由 spareBytes 单独计算。</summary>
    private sealed class MetalTextureHandle
    {
        public MetalTextureHandle(string id, long bytes)
        {
            Id = id;
            Bytes = bytes;
        }

        public string Id { get; }

        public long Bytes { get; }
    }

    /// <summary>单用例追踪器：弱引用存活集、提取与释放委托记录、事件顺序。</summary>
    private sealed class Recorder
    {
        public HashSet<string> Alive { get; } = new(StringComparer.Ordinal);

        public List<string> ReleasedEntries { get; } = new();

        public List<string> ReleasedSpares { get; } = new();

        public List<string> ExtractedEntries { get; } = new();

        public List<FakeSpare> ExtractedSpares { get; } = new();

        public List<string> Events { get; } = new();

        public FakeEntry Entry(string id, long bytes = 100, string? tag = null)
        {
            Alive.Add(id);
            return new FakeEntry(id, bytes, tag);
        }

        public void Kill(string id) => Alive.Remove(id);

        public RecentTextureCache<FakeEntry, FakeSpare> NewCache(
            int recentCapacity = TextureCacheGeometry.RecentCapacity,
            int spareCapacity = 1,
            long maxSpareEntryBytes = long.MaxValue,
            bool includeSpareInRecentBudget = false)
        {
            return new RecentTextureCache<FakeEntry, FakeSpare>(
                entryBytes: entry => entry.Bytes,
                spareBytes: spare => spare.Bytes,
                isEntryAlive: entry => Alive.Contains(entry.Id),
                tryExtractSpare: entry =>
                {
                    ExtractedEntries.Add(entry.Id);
                    Events.Add("extract:" + entry.Id);
                    var spare = new FakeSpare(entry.Id + "-spare", entry.Bytes);
                    ExtractedSpares.Add(spare);
                    return spare;
                },
                releaseEntry: entry =>
                {
                    ReleasedEntries.Add(entry.Id);
                    Events.Add("release:" + entry.Id);
                },
                releaseSpare: spare =>
                {
                    ReleasedSpares.Add(spare.Id);
                    Events.Add("releaseSpare:" + spare.Id);
                },
                recentCapacity: recentCapacity,
                spareCapacity: spareCapacity,
                maxSpareEntryBytes: maxSpareEntryBytes,
                includeSpareInRecentBudget: includeSpareInRecentBudget);
        }
    }
}
