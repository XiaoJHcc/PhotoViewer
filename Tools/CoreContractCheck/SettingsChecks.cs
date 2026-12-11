using System.Diagnostics;
using System.Reactive.Concurrency;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Settings;

namespace CoreContractCheck;

internal static class SettingsChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("设置仓储与损坏备份");
        var oversized = SettingsDocumentCodec.Normalize(new AppSettings
        {
            BitmapCacheMaxCount = int.MaxValue,
            BitmapCacheMaxMemory = int.MaxValue,
            PreloadForwardCount = int.MaxValue,
            VisibleCenterDelayMs = int.MaxValue,
        });
        c.Equal("缓存张数上界归一", 400, oversized.BitmapCacheMaxCount);
        c.Equal("缓存内存上界归一", 32768, oversized.BitmapCacheMaxMemory);
        c.Equal("预载按归一后缓存张数限制", 133, oversized.PreloadForwardCount);
        c.Equal("滚动预载延时上界归一", SettingsDocumentCodec.MaximumVisibleCenterDelayMs, oversized.VisibleCenterDelayMs);
        var offGridDelay = SettingsDocumentCodec.Normalize(new AppSettings { VisibleCenterDelayMs = 1549 });
        c.Equal("滚动预载延时按最近刻度归一", 1500, offGridDelay.VisibleCenterDelayMs);
        var halfDelay = SettingsDocumentCodec.Normalize(new AppSettings { VisibleCenterDelayMs = 1550 });
        c.Equal("滚动预载延时正中间向上取整", 1600, halfDelay.VisibleCenterDelayMs);
        var undersized = SettingsDocumentCodec.Normalize(new AppSettings
        {
            BitmapCacheMaxCount = int.MinValue,
            BitmapCacheMaxMemory = int.MinValue,
            VisibleCenterDelayMs = int.MinValue,
        });
        c.Equal("缓存张数下界归一", 1, undersized.BitmapCacheMaxCount);
        c.Equal("缓存内存下界归一", 512, undersized.BitmapCacheMaxMemory);
        c.Equal("滚动预载延时下界归一", SettingsDocumentCodec.MinimumVisibleCenterDelayMs, undersized.VisibleCenterDelayMs);

        var defaults = new AppSettings();
        var inherited = SettingsDocumentCodec.Read(
            "{\"schemaVersion\":2,\"analysisImmediateCompute\":true}", defaults).Settings!;
        c.True("旧组合开关继承到 CV", inherited.AnalysisImmediateCompute && inherited.AnalysisImmediateCvCompute);
        var independent = SettingsDocumentCodec.Read(
            "{\"schemaVersion\":2,\"analysisImmediateCompute\":true,\"analysisImmediateCvCompute\":false}", defaults).Settings!;
        c.True("独立 CV 字段优先于继承", independent.AnalysisImmediateCompute && !independent.AnalysisImmediateCvCompute);
        var independentJson = SettingsDocumentCodec.Serialize(independent);
        var independentRoundtrip = SettingsDocumentCodec.Read(independentJson, defaults).Settings!;
        c.True("DINO/CV 开关分别持久化", independentRoundtrip.AnalysisImmediateCompute
            && !independentRoundtrip.AnalysisImmediateCvCompute
            && independentJson.Contains("\"analysisImmediateCompute\": true", StringComparison.Ordinal)
            && independentJson.Contains("\"analysisImmediateCvCompute\": false", StringComparison.Ordinal));

        c.True("默认显示上下张按钮", defaults.ShowNavigationButtons);
        var navigationJson = SettingsDocumentCodec.Serialize(defaults with { ShowNavigationButtons = false });
        var navigationRoundtrip = SettingsDocumentCodec.Read(navigationJson, defaults).Settings!;
        c.True("显示上下张按钮往返", !navigationRoundtrip.ShowNavigationButtons
            && navigationJson.Contains("\"showNavigationButtons\": false", StringComparison.Ordinal));

        var phoneSettings = defaults with { LayoutMode = LayoutMode.Phone };
        var phoneRoundtrip = SettingsDocumentCodec.Read(SettingsDocumentCodec.Serialize(phoneSettings), defaults).Settings!;
        c.Equal("手机布局模式文档往返保留", LayoutMode.Phone, phoneRoundtrip.LayoutMode);
        c.Equal("平台未实现手机布局时保留原值", LayoutMode.Phone,
            SettingsDocumentCodec.Normalize(phoneSettings).LayoutMode);

        var path = Path.Combine(root, "settings.json");
        for (var index = 0; index < 5; index++)
        {
            await File.WriteAllTextAsync(path, "{ broken" + index);
            var store = new FileSettingsStore(path);
            var backup = await store.BackupCorruptAsync();
            var backupExists = backup != null && File.Exists(backup);
            var backupContent = backupExists ? await File.ReadAllTextAsync(backup!) : null;
            var backups = Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt-*");
            c.True($"损坏备份 {index + 1} 保留原文", backupExists && backupContent == "{ broken" + index,
                $"backup={backup ?? "null"} exists={backupExists} content={backupContent ?? "null"} remaining="
                + string.Join(" | ", backups.Select(candidate =>
                    $"{candidate} @ {new FileInfo(candidate).CreationTimeUtc:O}")));
            c.True($"损坏备份 {index + 1} 最多三份", backups.Length <= 3, $"实际 {backups.Length}");
        }

        await File.WriteAllTextAsync(path, "{\"schemaVersion\":99}");
        var futureStore = new FileSettingsStore(path);
        var futureRepository = new SettingsRepository(futureStore, new DefaultPerformanceBudget(), false);
        await futureRepository.InitializeAsync();
        c.Equal("未来版本不可写", SettingsLoadOutcome.UnsupportedVersion, futureRepository.LoadOutcome);
        c.True("未来版本禁止提交", !futureRepository.CanCommit);
        c.True("未来版本提交失败", !await futureRepository.CommitAsync(futureRepository.Current));
        c.Equal("未来版本原字节不变", "{\"schemaVersion\":99}", await File.ReadAllTextAsync(path));

        var failing = new FailingStore();
        var failingRepository = new SettingsRepository(failing, new DefaultPerformanceBudget(), false);
        await failingRepository.InitializeAsync();
        c.Equal("普通读取失败不可写", SettingsLoadOutcome.Unreadable, failingRepository.LoadOutcome);
        c.True("普通读取失败不写原文", failing.SaveCalls == 0);
        c.True("不可写提交被拒绝", !await failingRepository.CommitAsync(failingRepository.Current));
        c.True("不可写提交仍未调用保存", failing.SaveCalls == 0);

        var saveFailure = new FailingStore { Content = null, LoadFailure = false, SaveFailure = true };
        var saveFailureRepository = new SettingsRepository(saveFailure, new DefaultPerformanceBudget(), false);
        await saveFailureRepository.InitializeAsync();
        var before = saveFailureRepository.Current;
        var changed = before with { SimilarityMaxResults = before.SimilarityMaxResults + 1 };
        c.True("保存失败返回 false", !await saveFailureRepository.CommitAsync(changed));
        c.True("保存失败保留 last good", before.ContentEquals(saveFailureRepository.Current));
        c.True("保存失败状态可见", saveFailureRepository.LastSaveError != null);

        // 写盘有界等待：普通写入等到完成；卡死写入在超时上限内放行。
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeTask = Task.Run(async () =>
        {
            using var scope = DiskWriteTracker.Begin();
            writeStarted.TrySetResult();
            await releaseWrite.Task.ConfigureAwait(false);
        });
        await writeStarted.Task.ConfigureAwait(false);
        c.Equal("写盘追踪并发计数 +1", 1, DiskWriteTracker.ActiveCount);
        var idleWait = DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50).ConfigureAwait(false);
        c.True("普通写盘在途时退出等待保持等待", !idleWait.IsCompleted);
        releaseWrite.TrySetResult();
        c.True("退出等待普通写盘完成", await idleWait.ConfigureAwait(false));
        await writeTask.ConfigureAwait(false);

        // 归零瞬间再进新写盘：等待方被空闲信号唤醒后必须进锁复核，不能把首次空闲当成全部完成。
        var requeuedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? requeuedScope = null;
        DiskWriteTracker.IdleSignalObservedForTest = () =>
        {
            DiskWriteTracker.IdleSignalObservedForTest = null;
            requeuedScope = DiskWriteTracker.Begin();
            requeuedStarted.TrySetResult();
            return Task.CompletedTask;
        };
        try
        {
            var firstScope = DiskWriteTracker.Begin();
            var requeuedWait = DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(5));
            firstScope.Dispose();
            await requeuedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            c.True("归零瞬间再进新写盘时退出等待继续等待", !requeuedWait.IsCompleted);
            requeuedScope!.Dispose();
            c.True("新写盘结束后退出等待返回空闲", await requeuedWait.ConfigureAwait(false));
        }
        finally
        {
            DiskWriteTracker.IdleSignalObservedForTest = null;
            requeuedScope?.Dispose();
        }

        using (DiskWriteTracker.Begin())
        {
            var watch = Stopwatch.StartNew();
            bool idle = await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromMilliseconds(150))
                .ConfigureAwait(false);
            c.True("卡死写盘在超时上限内放行",
                !idle && watch.ElapsedMilliseconds < 2000,
                $"idle={idle} elapsed={watch.ElapsedMilliseconds}ms");
        }

        // 设置文档忠实往返启用值，产品开放策略独立关闭。
        var ratingDefaults = new AppSettings();
        var enabledRating = ratingDefaults with
        {
            EnableRatingDatabase = true,
            RatingDatabaseWriteMode = RatingDatabaseWriteMode.DatabaseOnly,
        };
        var ratingJson = SettingsDocumentCodec.Serialize(enabledRating);
        var ratingRoundtrip = SettingsDocumentCodec.Read(ratingJson, ratingDefaults).Settings!;
        c.True("enableRatingDatabase=true 序列化往返仍为 true",
            ratingRoundtrip.EnableRatingDatabase
            && ratingRoundtrip.RatingDatabaseWriteMode == RatingDatabaseWriteMode.DatabaseOnly
            && SettingsDocumentCodec.Serialize(ratingRoundtrip)
                .Contains("\"enableRatingDatabase\": true", StringComparison.Ordinal));
        c.True("产品开放策略关闭星级数据库入口",
            !FeatureExposurePolicy.IsRatingDatabaseExposed && !FeatureExposurePolicy.IsRatingDatabaseAvailable);

        // B3 线程封送：仓库在后台线程触发 StateChanged，SettingsViewModel 只经 UI 调度器更新。
        var threadingStore = new MemorySettingsStore(SettingsDocumentCodec.Serialize(ratingDefaults));
        var threadingRepository = new SettingsRepository(
            threadingStore, new DefaultPerformanceBudget(), appleKeyboard: false);
        await threadingRepository.InitializeAsync().ConfigureAwait(false);
        var dispatcher = new QueuedDispatcher();
        UiDispatcher.Initialize(dispatcher);
        try
        {
            using var viewModel = new SettingsViewModel(threadingRepository);
            await Task.Delay(50).ConfigureAwait(false);
            dispatcher.Pump();
            int beforeSimilarity = viewModel.SimilarityMaxResults;
            int targetSimilarity = beforeSimilarity == SettingsViewModel.SimilarityMaxResultsMax
                ? SettingsViewModel.SimilarityMaxResultsMin
                : beforeSimilarity + 1;
            await Task.Run(() => threadingRepository.CommitAsync(
                threadingRepository.Current with { SimilarityMaxResults = targetSimilarity }))
                .ConfigureAwait(false);
            c.Equal("非 UI 线程 StateChanged 不直接改可绑定属性",
                beforeSimilarity, viewModel.SimilarityMaxResults);
            c.True("StateChanged 回调已封送到 UI 调度器", dispatcher.PendingCount > 0);
            dispatcher.Pump();
            c.Equal("封送后 SettingsViewModel 更新可绑定属性",
                targetSimilarity, viewModel.SimilarityMaxResults);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }

    private sealed class MemorySettingsStore(string? content) : ISettingsStore
    {
        public Task<SettingsStoreLoadResult> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(content == null
                ? SettingsStoreLoadResult.Absent
                : SettingsStoreLoadResult.FromContent(content));

        public Task SaveAsync(string json, CancellationToken cancellationToken = default)
        {
            content = json;
            return Task.CompletedTask;
        }

        public Task<string?> BackupCorruptAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("memory-backup");
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public bool CheckAccess() => true;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(func());
    }

    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _pending = new();

        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;

        public bool CheckAccess() => false;

        public int PendingCount
        {
            get { lock (_pending) return _pending.Count; }
        }

        public void Post(Action action, UiPriority priority = UiPriority.Normal)
        {
            lock (_pending) _pending.Enqueue(action);
        }

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try
                {
                    action();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }, priority);
            return completion.Task;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try
                {
                    completion.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }, priority);
            return completion.Task;
        }

        public void Pump()
        {
            while (true)
            {
                Action? action;
                lock (_pending)
                {
                    if (_pending.Count == 0) return;
                    action = _pending.Dequeue();
                }
                action();
            }
        }
    }

    private sealed class FailingStore : ISettingsStore
    {
        public string? Content { get; init; }
        public bool LoadFailure { get; init; } = true;
        public bool SaveFailure { get; init; }
        public int SaveCalls;

        public Task<SettingsStoreLoadResult> LoadAsync(CancellationToken cancellationToken = default)
        {
            if (LoadFailure) throw new IOException("injected read failure");
            return Task.FromResult(Content == null
                ? SettingsStoreLoadResult.Absent
                : SettingsStoreLoadResult.FromContent(Content));
        }

        public Task SaveAsync(string json, CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            if (SaveFailure) throw new IOException("injected save failure");
            return Task.CompletedTask;
        }

        public Task<string?> BackupCorruptAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("memory-backup");
    }
}
