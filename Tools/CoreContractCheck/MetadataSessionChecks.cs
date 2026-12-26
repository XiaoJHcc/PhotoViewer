using System.Reactive.Concurrency;
using System.Runtime.CompilerServices;
using System.Text;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 阶段 3 合并首读、会话级元数据缓存与筛选 9 项条件计数的契约用例。
/// 全部素材在临时目录内构造，结束时由 <see cref="Program"/> 清理。
/// </summary>
internal static class MetadataSessionChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        UiDispatcher.Initialize(new InlineDispatcher());
        try
        {
            await VerifyMergedReadAsync(c, root);
            await VerifyExplicitRefreshAsync(c, root);
            await VerifyWriteInvalidatesCacheAsync(c, root);
            VerifyRatingCounts(c, root);
            await VerifyRatingLoadingStateAsync(c, root);
            await VerifyEmptyDbShakeShortCircuitAsync(c, root);
            await VerifyForegroundYieldAndProviderScanAsync(c, root);
            await VerifyThumbnailSessionStopAsync(c, root);
            await VerifyThumbnailCancellationReleasesAsync(c, root);
            await VerifySidecarIndexRaceAsync(c, root);
            await VerifyContinuousIndexChangeAsync(c, root);
            await VerifyWriteBackIndexGuardAsync(c, root);
            await VerifyNoExifCompletionAsync(c, root);
            await VerifyExiflessRefreshReusesSidecarIndexAsync(c, root);
            await VerifyThumbnailSingleOpenAsync(c, root);
            await VerifyEstimateDecodedSizeReusesProxyCacheAsync(c, root);
            await VerifyFolderSwitchMetadataIsolationAsync(c, root);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }

    /// <summary>
    /// 空库时抖动判定必须短路：不按指纹分组、不打开任何照片，同时把内存里残留的旧抖动徽标清零。
    /// Program 已把数据库固定在空隔离库，且写入 cv_grid 的分析用例在之后才运行。
    /// </summary>
    private static async Task VerifyEmptyDbShakeShortCircuitAsync(Checks c, string root)
    {
        c.Section("空库抖动判定短路");
        c.True("隔离库内没有任何 cv_grid", !await PhotoDatabase.HasAnyCvGridAsync());

        var counting = new CountingFileRef(new LocalFileRef(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg")));
        var image = new ImageFile(counting) { IsShake = true };

        await ShakeFlagService.EvaluateAsync([image]);

        c.True("空库判定后 cv_grid 仍为空", !await PhotoDatabase.HasAnyCvGridAsync());
        c.Equal("空库短路完全不打开照片", 0, counting.OpenCount);
        c.True("空库时仍清理旧抖动徽标", image.IsShake == null);
    }

    /// <summary>
    /// 前台让路：P0/P1 在途时 <see cref="DecodeScheduler.WaitForForegroundIdleAsync"/> 保持挂起；
    /// Provider 目录的阶段 3 随后台元数据读取按 2 路并发，复用枚举属性快照，且在 P0 期间不打开文件。
    /// </summary>
    private static async Task VerifyForegroundYieldAndProviderScanAsync(Checks c, string root)
    {
        c.Section("DecodeScheduler 前台空闲等待");
        // 清掉前序用例可能遗留的排队缩略图；在途项完成后再开始，避免把别人的前台工作当成自己的。
        DecodeScheduler.ClearQueuedByKeySuffix("#thumb");
        c.True("前置：无遗留前台工作", await WaitForAsync(() => !DecodeScheduler.HasForegroundWork, 5000));

        Task p0Wait;
        using (DecodeScheduler.TrackP0())
        {
            c.True("P0 在途视为前台工作", DecodeScheduler.HasForegroundWork);
            p0Wait = DecodeScheduler.WaitForForegroundIdleAsync();
            await Task.Delay(30);
            c.True("P0 在途时前台空闲等待保持挂起", !p0Wait.IsCompleted);
        }
        c.True("P0 释放后 1s 内前台空闲", await WaitForAsync(() => p0Wait.IsCompleted, 1000));
        c.True("P0 释放后无前台工作", !DecodeScheduler.HasForegroundWork);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DecodeScheduler.Submit(
            "core-contract/foreground-gated-p1",
            DecodePriority.P1_HighValue,
            async ct => await gate.Task.WaitAsync(ct).ConfigureAwait(false));
        c.True("P1 在队视为前台工作", DecodeScheduler.HasForegroundWork);
        var p1Wait = DecodeScheduler.WaitForForegroundIdleAsync();
        await Task.Delay(30);
        c.True("P1 未完成时前台空闲等待保持挂起", !p1Wait.IsCompleted);
        gate.TrySetResult(true);
        c.True("P1 完成后 1s 内前台空闲", await WaitForAsync(() => p1Wait.IsCompleted, 1000));
        c.True("P1 完成后无前台工作", !DecodeScheduler.HasForegroundWork);

        c.Section("Provider 阶段 3 并发上限、枚举快照复用与 P0 让路");
        var directory = Path.Combine(root, "provider-scan");
        Directory.CreateDirectory(directory);
        var backing = Path.Combine(directory, "source.jpg");
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), backing);
        var openTracker = new OpenTracker();
        var providerFiles = Enumerable.Range(0, 6)
            .Select(index => new ProviderFileRef($"p{index}.jpg", backing, openTracker))
            .ToArray();
        var providerFolder = new ProviderFolderRef("provider-scan", new Uri("saf://provider/scan"), providerFiles);

        // 直接驱动阶段 3 会话：不经过阶段 2 的当前图上屏，避免当前图 EXIF/缩略图预取干扰并发观测。
        using var main = TestPlatform.CreateMainViewModel();
        var session = new FolderLoadSession(main.FolderVM, providerFolder, target: null);
        try
        {
            await session.EnumerateAsync();
            var snapshot = session.WorkFiles.ToList();
            c.Equal("Provider 目录枚举提交 6 张", 6, snapshot.Count);

            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task load;
            using (DecodeScheduler.TrackP0())
            {
                c.True("Provider 阶段 3 启动前 P0 在途", DecodeScheduler.HasForegroundWork);
                load = session.LoadBackgroundMetadataAsync(snapshot, null, () =>
                {
                    completed.TrySetResult(true);
                    return Task.CompletedTask;
                });
                await Task.Delay(100);
                c.Equal("P0 在途时阶段 3 不打开后续文件", 0,
                    providerFiles.Skip(1).Sum(file => file.OpenCount));
                c.True("P0 在途时阶段 3 未完成", !completed.Task.IsCompleted);
            }

            c.True("放开 P0 后 5s 内阶段 3 完成", await WaitForAsync(() => completed.Task.IsCompleted, 5000));
            try
            {
                await load.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                c.Fail("阶段 3 任务按时结束", "5s 内未结束");
            }

            c.Equal("非当前文件复用枚举快照，不再查询基本属性", 0,
                providerFiles.Skip(1).Sum(file => file.BasicPropertiesCalls));
            c.True("阶段 3 打开并发峰值不超过 RemovableUsb.MetadataParallelism=2",
                openTracker.Max <= 2, $"峰值 {openTracker.Max}");
            c.Equal("阶段 3 完成后没有残留的开流计数", 0, openTracker.Current);
            c.True("每个 Provider 文件只被阶段 3 打开一次",
                providerFiles.All(file => file.OpenCount == 1));
        }
        finally
        {
            session.Dispose();
        }
    }

    /// <summary>
    /// 列表停止只取消自身会话：不关停共享解码调度器，P1/P2 自身排队项被清理，停止后新任务照常完成。
    /// </summary>
    private static async Task VerifyThumbnailSessionStopAsync(Checks c, string root)
    {
        c.Section("ARCH-03 列表停止不关停共享解码调度器");
        using var main = TestPlatform.CreateMainViewModel();
        var list = main.FileVM.ThumbnailList;
        DecodeScheduler.ClearQueuedByKeySuffix("#thumb");
        c.True("前置：无遗留前台工作", await WaitForAsync(() => !DecodeScheduler.HasForegroundWork, 5000));

        int started = 0;
        var afterStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (DecodeScheduler.TrackP0())
        {
            DecodeScheduler.Submit("b2/stop-p1#thumb", DecodePriority.P1_HighValue,
                _ => { Interlocked.Increment(ref started); return Task.CompletedTask; });
            DecodeScheduler.Submit("b2/stop-p2#thumb", DecodePriority.P2_Prefetch,
                _ => { Interlocked.Increment(ref started); return Task.CompletedTask; });
            c.Equal("P1 缩略图排队项就绪", 1, DecodeScheduler.GetQueuedCount(DecodePriority.P1_HighValue));
            c.True("P2 缩略图排队项就绪", DecodeScheduler.GetQueuedCount(DecodePriority.P2_Prefetch) >= 1);

            list.StopThumbnailLoading();

            c.Equal("停止后 P1 自身排队项清空", 0, DecodeScheduler.GetQueuedCount(DecodePriority.P1_HighValue));
            c.Equal("停止后 P2 自身排队项清空", 0, DecodeScheduler.GetQueuedCount(DecodePriority.P2_Prefetch));
            c.Equal("被清理的排队项未开跑", 0, Volatile.Read(ref started));
        }

        DecodeScheduler.Submit("b2/after-stop", DecodePriority.P2_Prefetch,
            _ => { afterStop.TrySetResult(); return Task.CompletedTask; });
        bool completed;
        try
        {
            await afterStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
            completed = true;
        }
        catch (TimeoutException)
        {
            completed = false;
        }

        c.True("停止后新任务仍调度完成（共享 worker 未关停）", completed);
    }

    /// <summary>取消发生在解码完成、UI 回写之前：已解码租约必须释放且不得进入统一缓存。</summary>
    private static async Task VerifyThumbnailCancellationReleasesAsync(Checks c, string root)
    {
        c.Section("缩略图取消释放已解码租约");
        var directory = Path.Combine(root, "thumbnail-cancel");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "cancel.jpg");
        File.Copy("Fixtures/jpeg/color-srgb.jpg", path);
        var image = new ImageFile(new LocalFileRef(path), new BitmapListThumbnails());
        var dispatcher = new GatedDispatcher();
        UiDispatcher.Initialize(dispatcher);
        try
        {
            using var cts = new CancellationTokenSource();
            var loading = image.LoadThumbnailAsync(cts.Token);
            await dispatcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            dispatcher.Release.TrySetResult();
            await loading.WaitAsync(TimeSpan.FromSeconds(10));

            c.True("取消后不发布缩略图", image.Thumbnail == null && !image.IsThumbnailLoading);
            c.True("取消后缩略图未进入统一缓存",
                BitmapLoader.TryGetCached(image.File.StorageId.Value, ImageSizeClass.Thumb) == null);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
            BitmapLoader.RemoveCached(image.File.StorageId.Value, ImageSizeClass.Thumb);
        }
    }

    /// <summary>连续两次索引变化：第二次发生在重试读取期间，最终必须按磁盘真值收官且不写旧缓存。</summary>
    private static async Task VerifyContinuousIndexChangeAsync(Checks c, string root)
    {
        c.Section("连续索引变化不落旧来源");
        var directory = Path.Combine(root, "index-change-twice");
        Directory.CreateDirectory(directory);
        var photoPath = Path.Combine(directory, "continuous.jpg");
        var sidecarPath = Path.ChangeExtension(photoPath, ".xmp");
        await File.WriteAllBytesAsync(photoPath, Jpeg(0));
        await File.WriteAllBytesAsync(sidecarPath, Packet(5));

        // 合并首读：第一次变化在首读开流时注册“旧值”sidecar，第二次变化在重试开流时使索引失效。
        var index = new RatingSidecarIndex();
        var lying = new LyingSidecarRef(new LocalFileRef(sidecarPath), Packet(0));
        var photoRef = new HookFileRef(new LocalFileRef(photoPath), open =>
        {
            if (open == 1) index.Register(lying);
            else if (open == 2) index.Invalidate("continuous.jpg");
        });
        var image = new ImageFile(photoRef) { RatingSidecarIndex = index };
        var cache = new SessionMetadataCache();
        await image.LoadSortAndRatingAsync(CancellationToken.None, index, cache);
        var sidecar = image.RatingSources.SingleOrDefault(source => source.Source == XmpRatingSource.Sidecar);
        c.True("连续变化后合并首读按磁盘真值收官", sidecar is { Value: 5 });
        c.True("连续变化后不写旧缓存", !CacheHasEntry(cache, image.File.StorageId));

        // 仅星级读取：同样的两次变化必须回落到 sidecarIndex:null 的逐文件真值。
        var ratingIndex = new RatingSidecarIndex();
        var ratingLying = new LyingSidecarRef(new LocalFileRef(sidecarPath), Packet(0));
        var ratingPhotoRef = new HookFileRef(new LocalFileRef(photoPath), open =>
        {
            if (open == 1) ratingIndex.Register(ratingLying);
            else if (open == 2) ratingIndex.Invalidate("continuous.jpg");
        });
        var ratingImage = new ImageFile(ratingPhotoRef) { RatingSidecarIndex = ratingIndex };
        await ratingImage.LoadRatingOnlyAsync(CancellationToken.None, ratingIndex);
        var ratingSidecar = ratingImage.RatingSources
            .SingleOrDefault(source => source.Source == XmpRatingSource.Sidecar);
        c.True("连续变化后仅星级读取也按磁盘真值收官", ratingSidecar is { Value: 5 });
    }

    /// <summary>
    /// 读取结果定格后推进 sidecar 索引：写回临界区必须拒绝旧来源快照，保留已发布的新状态。
    /// </summary>
    private static async Task VerifyWriteBackIndexGuardAsync(Checks c, string root)
    {
        c.Section("读取完成到写回前的索引版本校验");
        var directory = Path.Combine(root, "rating-writeback-guard");
        Directory.CreateDirectory(directory);
        var photoPath = Path.Combine(directory, "guarded.jpg");
        var sidecarPath = Path.ChangeExtension(photoPath, ".xmp");
        await File.WriteAllBytesAsync(photoPath, Jpeg(5));
        await File.WriteAllBytesAsync(sidecarPath, Packet(2));

        var index = new RatingSidecarIndex();
        index.Register(new LocalFileRef(sidecarPath));
        var image = new ImageFile(new LocalFileRef(photoPath));
        image.UpdateCachedRating(4);
        long readVersion = index.Version;
        index.Invalidate("guarded.jpg");

        var stale = new XmpRatingSnapshot(XmpRatingState.Rated, 2, XmpRatingSource.Embedded);
        image.ApplyRatingSnapshotIfCurrent(
            stale,
            [new RatingSourceState(XmpRatingSource.Embedded, image.File, stale)],
            index,
            readVersion);

        c.True("读取返回后索引推进时不写回旧快照",
            image.Rating == 4 && image.RatingSources is [{ Value: 4 }]);
    }

    /// <summary>完整 EXIF 读取返回 null 时仍完成加载态，列表不永久停在加载中。</summary>
    private static async Task VerifyNoExifCompletionAsync(Checks c, string root)
    {
        c.Section("无 EXIF 的完整读取完成加载态");
        var directory = Path.Combine(root, "no-exif-completion");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "unreadable.jpg");
        await File.WriteAllBytesAsync(path, Jpeg(0));
        var image = new ImageFile(new FailingFileRef(new LocalFileRef(path)));
        var exif = await image.LoadExifDataAsync();
        c.True("读取失败返回空 EXIF", exif == null);
        c.True("读取失败仍完成加载态", image.IsExifLoaded && !image.IsExifLoading);
    }

    /// <summary>
    /// 无 EXIF 文件刷新走评分来源回退时复用已捕获的 sidecar 索引：
    /// 逐个刷新多个文件不得重扫父目录（GetItemsAsync / FindFileAsync 计数为 0），索引 sidecar 仍准确读取。
    /// </summary>
    private static async Task VerifyExiflessRefreshReusesSidecarIndexAsync(Checks c, string root)
    {
        c.Section("无 EXIF 刷新复用 sidecar 索引");
        var directory = Path.Combine(root, "exifless-sidecar-index");
        Directory.CreateDirectory(directory);
        var index = new RatingSidecarIndex();
        const int fileCount = 10;
        var paths = new string[fileCount];
        for (int i = 0; i < fileCount; i++)
        {
            string photoPath = Path.Combine(directory, $"noexif-{i}.jpg");
            await File.WriteAllTextAsync(photoPath, "readable bytes without metadata");
            paths[i] = photoPath;
            if (i % 2 == 0)
            {
                string sidecarPath = Path.ChangeExtension(photoPath, ".xmp");
                await File.WriteAllBytesAsync(sidecarPath, Packet(1 + (i % 5)));
                c.True($"sidecar 进入索引 {i}", index.Register(new LocalFileRef(sidecarPath)));
            }
        }

        var probeExif = await ExifLoader.LoadExifDataAsync(
            new LocalFileRef(paths[0]), index, throwOnStorageFailure: true, CancellationToken.None);
        c.True("前置：无 EXIF 图片完整读取返回 null", probeExif == null);

        var countingFolder = new CountingFolderRef(new LocalFolderRef(directory));
        for (int i = 0; i < fileCount; i++)
        {
            var fileRef = new FolderBoundFileRef(new LocalFileRef(paths[i]), countingFolder);
            var image = new ImageFile(fileRef) { RatingSidecarIndex = index };
            c.True($"无 EXIF 刷新成功 {i}", await image.RefreshMetadataAsync());
            c.True($"无 EXIF 刷新完成加载态 {i}", image.IsExifLoaded && !image.IsExifLoading);
            if (i % 2 == 0)
            {
                int expected = 1 + (i % 5);
                var sidecar = image.RatingSources.SingleOrDefault(source => source.Source == XmpRatingSource.Sidecar);
                c.True($"索引 sidecar 读取准确 {i}",
                    sidecar is { Value: { } value } && value == expected);
                c.Equal($"内嵌与 sidecar 各一来源 {i}", 2, image.RatingSources.Count);
            }
            else
            {
                c.Equal($"无 sidecar 文件仅内嵌来源 {i}", 1, image.RatingSources.Count);
            }
        }

        c.Equal("无 EXIF 刷新不枚举父目录", 0, countingFolder.GetItemsCalls);
        c.Equal("无 EXIF 刷新不逐文件查找 sidecar", 0, countingFolder.FindFileCalls);
    }

    /// <summary>
    /// sidecar 索引版本与并发来源变化：旧首读不得覆盖新建 sidecar，过期结果不写回会话缓存。
    /// </summary>
    private static async Task VerifySidecarIndexRaceAsync(Checks c, string root)
    {
        c.Section("EXIF-05 sidecar 索引版本与并发来源变化");
        var directory = Path.Combine(root, "sidecar-index-race");
        Directory.CreateDirectory(directory);
        var photoPath = Path.Combine(directory, "race.jpg");
        var sidecarPath = Path.ChangeExtension(photoPath, ".xmp");
        await File.WriteAllBytesAsync(photoPath, Jpeg(3));

        var index = new RatingSidecarIndex();
        var sidecarRef = new LocalFileRef(sidecarPath);
        var v0 = index.Version;
        c.True("sidecar 注册成功", index.Register(sidecarRef));
        c.True("注册推进版本", index.Version > v0);
        c.Equal("单条目可按照片名查询", sidecarRef.StorageId, index.Find("race.jpg")!.StorageId);
        var v1 = index.Version;
        c.True("重复注册同一身份不推进版本", index.Register(sidecarRef) && index.Version == v1);
        c.True("按照片名失效成功", index.Invalidate("race.jpg"));
        c.True("失效后查询为空", index.Find("race.jpg") == null);
        c.True("失效推进版本", index.Version > v1);
        c.Equal("共享空索引版本保持 0", 0L, RatingSidecarIndex.Empty.Version);
        c.True("共享空索引写入安全", !RatingSidecarIndex.Empty.Register(sidecarRef));

        // 新建 sidecar：完整 EXIF 已读完、UI 回写尚未执行时来源集合变化，旧快照不得覆盖新来源。
        var gated = new GatedDispatcher();
        UiDispatcher.Initialize(gated);
        try
        {
            var createIndex = new RatingSidecarIndex();
            var image = new ImageFile(new LocalFileRef(photoPath)) { RatingSidecarIndex = createIndex };
            var loading = image.LoadExifDataAsync();
            await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await File.WriteAllBytesAsync(sidecarPath, Packet(4));
            c.True("并发新建 sidecar 注册成功", createIndex.Register(new LocalFileRef(sidecarPath)));
            gated.Release.TrySetResult();
            await loading.WaitAsync(TimeSpan.FromSeconds(10));
            c.Equal("旧首读不覆盖新建 sidecar", 4, image.RatingSources
                .Single(source => source.Source == XmpRatingSource.Sidecar).Value);
            c.True("内嵌来源保持独立", image.RatingSources.Any(source =>
                source.Source == XmpRatingSource.Embedded && source.Value == 3));
            c.True("索引指向新建 sidecar", createIndex.Find("race.jpg") != null);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
            File.Delete(sidecarPath);
        }

        // 删除 sidecar：首读在 sidecar 开流时被挂起，期间来源集合变化；旧结果必须丢弃且不写缓存。
        await File.WriteAllBytesAsync(sidecarPath, Packet(4));
        var removeIndex = new RatingSidecarIndex();
        var gatedSidecar = new GatedOpenFileRef(new LocalFileRef(sidecarPath));
        c.True("移除竞态前置：sidecar 进入索引", removeIndex.Register(gatedSidecar));
        var raceImage = new ImageFile(new LocalFileRef(photoPath)) { RatingSidecarIndex = removeIndex };
        var cache = new SessionMetadataCache();
        var sortTask = raceImage.LoadSortAndRatingAsync(CancellationToken.None, removeIndex, cache);
        await gatedSidecar.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        File.Delete(sidecarPath);
        c.True("竞态中使 sidecar 索引失效", removeIndex.Invalidate("race.jpg"));
        gatedSidecar.Release.TrySetResult();
        await sortTask.WaitAsync(TimeSpan.FromSeconds(10));
        c.Equal("过期首读丢弃旧 sidecar 来源", 1, raceImage.RatingSources.Count);
        c.True("过期首读不写回旧会话缓存", !CacheHasEntry(cache, raceImage.File.StorageId));
        c.True("重新枚举后索引为空", removeIndex.Find("race.jpg") == null);
    }

    /// <summary>会话缓存是否仍持有指定照片的条目（用于断言过期读取未写回）。</summary>
    private static bool CacheHasEntry(SessionMetadataCache cache, StorageItemId id)
    {
        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var entries = typeof(SessionMetadataCache).GetField("_entries", Flags)?.GetValue(cache)
            ?? throw new InvalidOperationException("SessionMetadataCache._entries 字段不存在。");
        return ((System.Collections.IDictionary)entries).Contains(id);
    }

    /// <summary>
    /// 缩略图只打开一次文件：探针流在元数据、缩放与内嵌字节解码全程复用；
    /// 列表缩略图完成后不再自动附带完整 EXIF 读取。
    /// </summary>
    private static async Task VerifyThumbnailSingleOpenAsync(Checks c, string root)
    {
        c.Section("缩略图单次开流");
        var directory = Path.Combine(root, "thumbnail-single-open");
        Directory.CreateDirectory(directory);
        var probePath = Path.Combine(directory, "probe.ARW");
        var imagePath = Path.Combine(directory, "imagefile.ARW");
        File.Copy(Path.Combine("Fixtures", "raw", "A7C01489.ARW"), probePath);
        File.Copy(Path.Combine("Fixtures", "raw", "A7C01489.ARW"), imagePath);

        var probe = new CountingFileRef(new LocalFileRef(probePath));
        try
        {
            using var thumb = await ThumbnailService.GetThumbnailAsync(probe, 120);
            c.True("RAW 内嵌缩略图可解码", thumb != null);
            c.Equal("缩略图读取复用探针流，只打开一次", 1, probe.OpenCount);
        }
        finally
        {
            BitmapLoader.RemoveCached(probe.StorageId.Value, ImageSizeClass.Thumb);
        }

        var imageCounting = new CountingFileRef(new LocalFileRef(imagePath));
        try
        {
            var image = new ImageFile(imageCounting, new BitmapListThumbnails());
            await image.LoadThumbnailAsync();
            c.True("列表缩略图就绪", image.Thumbnail != null);
            await Task.Delay(50);
            c.True("缩略图完成后不自动加载完整 EXIF", !image.IsExifLoaded);
            c.Equal("列表缩略图只打开一次", 1, imageCounting.OpenCount);
        }
        finally
        {
            BitmapLoader.RemoveCached(imageCounting.StorageId.Value, ImageSizeClass.Thumb);
        }
    }

    /// <summary>
    /// 解码尺寸估算优先复用同文件的 Proxy/Full 缓存源尺寸：命中缓存时不再打开文件跑完整元数据扫描。
    /// </summary>
    private static async Task VerifyEstimateDecodedSizeReusesProxyCacheAsync(Checks c, string root)
    {
        c.Section("解码尺寸估算复用 Proxy 缓存");
        var directory = Path.Combine(root, "estimate-proxy");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "estimate.jpg");
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), path);

        var counting = new CountingFileRef(new LocalFileRef(path));
        const int sourceWidth = 1200;
        const int sourceHeight = 800;
        var proxy = CreateSyntheticImage(600, 400, sourceWidth, sourceHeight);
        InjectCacheItem(counting, proxy, ImageSizeClass.Proxy);
        try
        {
            long estimate = await BitmapLoader.EstimateDecodedSizeAsync(counting);
            c.Equal("估算命中 Proxy 缓存时不打开文件", 0, counting.OpenCount);
            c.Equal("估算采用缓存的源尺寸",
                (long)sourceWidth * sourceHeight * BitmapLoader.PresentationBytesPerPixel, estimate);
        }
        finally
        {
            BitmapLoader.RemoveCached(counting.StorageId.Value, ImageSizeClass.Proxy);
        }
    }

    /// <summary>确定性合成展示图：用于注入指定源尺寸的 Proxy 缓存项。</summary>
    private static DecodedImage CreateSyntheticImage(int width, int height, int sourceWidth, int sourceHeight)
    {
        int stride = width * DecodedImage.BytesPerPixel(PixelEncoding.Bgra32);
        var pixels = ImageBufferPool.Rent(stride * height);
        for (int i = 0; i < stride * height; i++) pixels[i] = (byte)(i * 7 + 11);
        return ImageBufferPool.CreateImage(pixels, width, height, stride, PixelEncoding.Bgra32,
            ImageColorSpace.Legacy, sourceWidth, sourceHeight);
    }

    /// <summary>注入统一缓存的 Proxy 档条目；缓存键与产品解码路径完全一致。</summary>
    private static void InjectCacheItem(IFileRef file, DecodedImage image, ImageSizeClass sizeClass)
        => BitmapLoader.InjectCacheEntryForTest(file.StorageId.Value, sizeClass, image);

    /// <summary>
    /// A → B → A 目录切换：A 内文件在离开期间被外部改写（保持精确大小与修改时间），
    /// 返回 A 时新会话独占缓存，全部文件读到新评分而非旧会话缓存。
    /// </summary>
    private static async Task VerifyFolderSwitchMetadataIsolationAsync(Checks c, string root)
    {
        c.Section("EXIF-01 A→B→A 目录切换不复用旧会话元数据");
        var directoryA = Path.Combine(root, "session-isolation-a");
        var directoryB = Path.Combine(root, "session-isolation-b");
        Directory.CreateDirectory(directoryA);
        Directory.CreateDirectory(directoryB);
        string[] names = ["a1.jpg", "a2.jpg", "a3.jpg"];
        var originalTimes = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var originalSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var path = Path.Combine(directoryA, name);
            await File.WriteAllBytesAsync(path, Jpeg(3));
            File.SetLastWriteTimeUtc(path, new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc));
            originalTimes[path] = File.GetLastWriteTimeUtc(path);
            originalSizes[path] = new FileInfo(path).Length;
        }
        await File.WriteAllBytesAsync(Path.Combine(directoryB, "b1.jpg"), Jpeg(1));

        using var main = TestPlatform.CreateMainViewModel();
        var filter = main.FileVM.FilterBar;
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directoryA));
        c.True("A 首次打开星级就绪",
            await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && main.FolderVM.AllFiles.Count == 3
                && main.FolderVM.AllFiles.All(file => file.Rating == 3)
                && filter.GetRatingFilterCount("Eq3") == 3, 5000));
        var firstSessionCache = main.FolderVM.MetadataCache;
        var firstIds = main.FolderVM.AllFiles.Select(file => file.File.StorageId).ToList();
        c.True("A 首次打开写入会话缓存", firstIds.All(id => CacheHasEntry(firstSessionCache, id)));
        c.Equal("A 首次打开三星计数", 3, filter.GetRatingFilterCount("Eq3"));

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directoryB));
        c.True("切换到 B 完成",
            await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && main.FolderVM.AllFiles.Count == 1, 5000));
        c.Equal("B 打开读取一星", 1, main.FolderVM.AllFiles.Single().Rating);
        var secondSessionCache = main.FolderVM.MetadataCache;
        c.True("目录切换后会话缓存隔离", !ReferenceEquals(firstSessionCache, secondSessionCache));
        c.True("旧会话缓存随会话销毁清空", !firstIds.Any(id => CacheHasEntry(firstSessionCache, id)));

        foreach (var name in names)
        {
            var path = Path.Combine(directoryA, name);
            await File.WriteAllBytesAsync(path, Jpeg(5));
            File.SetLastWriteTimeUtc(path, originalTimes[path]);
            c.True($"{name} 外部改写保持大小与修改时间",
                new FileInfo(path).Length == originalSizes[path]
                && File.GetLastWriteTimeUtc(path) == originalTimes[path]);
        }

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directoryA));
        c.True("返回 A 等待星级就绪并全部读到五星",
            await WaitForAsync(() => main.FolderVM.AreRatingsLoaded && main.FolderVM.AllFiles.Count == 3
                && main.FolderVM.AllFiles.All(file => file.Rating == 5)
                && filter.GetRatingFilterCount("Eq5") == 3 && filter.GetRatingFilterCount("Eq3") == 0, 5000));
        c.True("返回 A 后所有文件均为五星",
            main.FolderVM.AllFiles.Select(file => file.Rating).SequenceEqual(new[] { 5, 5, 5 }));
        c.Equal("返回 A 后五星筛选计数为 3", 3, filter.GetRatingFilterCount("Eq5"));
        c.Equal("返回 A 后三星筛选计数为 0", 0, filter.GetRatingFilterCount("Eq3"));
        var thirdSessionCache = main.FolderVM.MetadataCache;
        c.True("再次打开创建独立会话缓存",
            !ReferenceEquals(thirdSessionCache, secondSessionCache)
            && !ReferenceEquals(thirdSessionCache, firstSessionCache));
    }

    private static async Task VerifyMergedReadAsync(Checks c, string root)
    {
        c.Section("阶段 3 合并单次读取与跨目录元数据缓存");
        var directory = Path.Combine(root, "merged-metadata");
        Directory.CreateDirectory(directory);

        var rawPath = Path.Combine(directory, "shot.ARW");
        File.Copy("Fixtures/raw/A7C01489.ARW", rawPath);
        var sidecarPath = Path.ChangeExtension(rawPath, ".xmp");
        await File.WriteAllBytesAsync(sidecarPath, Packet(4));

        var index = new RatingSidecarIndex();
        c.True("sidecar 进入索引", index.Add(new LocalFileRef(sidecarPath)));

        var counting = new CountingFileRef(new LocalFileRef(rawPath));
        var image = new ImageFile(counting);
        var cache = new SessionMetadataCache();
        await image.LoadSortAndRatingAsync(CancellationToken.None, index, cache);

        c.Equal("合并首读只打开照片一次", 1, counting.OpenCount);
        c.Equal("内嵌星级仍为独立来源", 0, image.Rating);
        c.Equal("内嵌与 sidecar 各一个来源", 2, image.RatingSources.Count);
        c.True("sidecar 值参与来源展示", image.RatingSources.Any(source =>
            source.Source == XmpRatingSource.Sidecar && source.Value == 4));

        var expectedCapture = new DateTimeOffset(new DateTime(2026, 8, 3, 22, 42, 35));
        c.Equal("拍摄时间由同一批目录读出", expectedCapture, image.PhotoDate);
        c.True("评分占位 ExifData 不遮蔽合并读取的拍摄时间",
            image.ExifData != null && image.ExifData.DateTimeOriginal == null);
        c.True("合并首读不冒充完整 EXIF 已加载", !image.IsExifLoaded);

        var opensBeforeCaptureDate = counting.OpenCount;
        await image.LoadCaptureDateAsync(CancellationToken.None);
        c.Equal("已有拍摄时间时不再单独读盘", opensBeforeCaptureDate, counting.OpenCount);

        var secondCounting = new CountingFileRef(new LocalFileRef(rawPath));
        var second = new ImageFile(secondCounting);
        await second.LoadSortAndRatingAsync(CancellationToken.None, index, cache);
        c.Equal("会话缓存命中不再打开照片", 0, secondCounting.OpenCount);
        c.Equal("缓存命中恢复星级", 0, second.Rating);
        c.Equal("缓存命中恢复拍摄时间", expectedCapture, second.PhotoDate);

        var noSidecarCounting = new CountingFileRef(new LocalFileRef(rawPath));
        var noSidecar = new ImageFile(noSidecarCounting);
        await noSidecar.LoadSortAndRatingAsync(CancellationToken.None, RatingSidecarIndex.Empty, cache);
        c.Equal("索引中 sidecar 消失时缓存不命中", 1, noSidecarCounting.OpenCount);
        c.Equal("无 sidecar 时只加载内嵌来源", 1, noSidecar.RatingSources.Count);

        await File.WriteAllBytesAsync(sidecarPath, Packet(2));
        File.SetLastWriteTimeUtc(sidecarPath, DateTime.UtcNow.AddMinutes(2));
        var changedSidecarCounting = new CountingFileRef(new LocalFileRef(rawPath));
        var changedSidecar = new ImageFile(changedSidecarCounting);
        await changedSidecar.LoadSortAndRatingAsync(CancellationToken.None, index, cache);
        c.Equal("sidecar 内容/时间变化使缓存失效", 1, changedSidecarCounting.OpenCount);
        c.Equal("重新读盘得到新的 sidecar 值", 2,
            changedSidecar.RatingSources.Single(source => source.Source == XmpRatingSource.Sidecar).Value);

        var modified = File.GetLastWriteTimeUtc(rawPath).AddMinutes(3);
        File.SetLastWriteTimeUtc(rawPath, modified);
        var changedPhotoCounting = new CountingFileRef(new LocalFileRef(rawPath));
        var changedPhoto = new ImageFile(changedPhotoCounting);
        await changedPhoto.LoadSortAndRatingAsync(CancellationToken.None, index, cache);
        c.Equal("照片修改时间变化使缓存失效", 1, changedPhotoCounting.OpenCount);

        var brokenPath = Path.Combine(directory, "broken.jpg");
        await File.WriteAllBytesAsync(brokenPath, Jpeg(3));
        var brokenCache = new SessionMetadataCache();
        var failingFirst = new FailingFileRef(new LocalFileRef(brokenPath));
        var broken = new ImageFile(failingFirst);
        await broken.LoadSortAndRatingAsync(CancellationToken.None, RatingSidecarIndex.Empty, brokenCache);
        c.Equal("存储不可用来源标为不可读", XmpRatingState.Unreadable, broken.RatingState);

        var failingSecond = new FailingFileRef(new LocalFileRef(brokenPath));
        var brokenAgain = new ImageFile(failingSecond);
        await brokenAgain.LoadSortAndRatingAsync(CancellationToken.None, RatingSidecarIndex.Empty, brokenCache);
        c.Equal("不可读结果不写入缓存", 1, failingFirst.OpenCount);
        c.Equal("第二次仍重新读盘", 1, failingSecond.OpenCount);
    }

    private static async Task VerifyExplicitRefreshAsync(Checks c, string root)
    {
        c.Section("显式刷新绕过会话缓存");
        var directory = Path.Combine(root, "refresh-cache");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "photo.jpg");
        await File.WriteAllBytesAsync(path, Jpeg(3));

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        var photo = main.FolderVM.AllFiles.Single();
        c.True("首读完成", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded, 5000));
        c.Equal("首读星级", 3, photo.Rating);

        var cache = main.FolderVM.MetadataCache;
        var cachedProps = await photo.File.GetBasicPropertiesAsync();
        var cached = await cache.TryGetAsync(
            photo.File, cachedProps.Size!.Value, cachedProps.DateModified!.Value,
            photo.RatingSidecarIndex ?? RatingSidecarIndex.Empty, CancellationToken.None);
        c.True("首读结果写入会话缓存", cached.HasValue);

        await File.WriteAllBytesAsync(path, Jpeg(2));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        c.True("显式刷新成功", await photo.RefreshMetadataAsync());
        c.Equal("显式刷新不命中缓存", 2, photo.Rating);

        // 重新打开同目录走复用对象刷新：刷新前必须失效旧缓存。
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        c.True("同目录刷新完成", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded, 5000));
        c.Equal("同目录刷新重读磁盘星级", 2, main.FolderVM.AllFiles.Single().Rating);
        var stale = await cache.TryGetAsync(
            photo.File, cachedProps.Size!.Value, cachedProps.DateModified!.Value,
            photo.RatingSidecarIndex ?? RatingSidecarIndex.Empty, CancellationToken.None);
        c.True("同目录显式刷新前已失效旧缓存", !stale.HasValue);
    }

    private static async Task VerifyWriteInvalidatesCacheAsync(Checks c, string root)
    {
        c.Section("评分写回后失效会话缓存");
        var directory = Path.Combine(root, "write-cache");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "rated.jpg");
        await File.WriteAllBytesAsync(path, Jpeg(5));

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        var photo = main.FolderVM.AllFiles.Single();
        c.True("写回前星级就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded, 5000));

        var cache = main.FolderVM.MetadataCache;
        var oldProps = await photo.File.GetBasicPropertiesAsync();
        var index = photo.RatingSidecarIndex ?? RatingSidecarIndex.Empty;
        var before = await cache.TryGetAsync(
            photo.File, oldProps.Size!.Value, oldProps.DateModified!.Value, index, CancellationToken.None);
        c.True("写回前缓存命中", before.HasValue);

        c.True("默认全部筛选未激活", !main.FileVM.FilterBar.IsRatingFilterActive);
        c.Equal("写回前五星计数", 1, main.FileVM.FilterBar.GetRatingFilterCount("Eq5"));
        c.Equal("写回前二星计数", 0, main.FileVM.FilterBar.GetRatingFilterCount("Eq2"));

        var outcome = await main.SetRatingWithResultAsync(photo, 2);
        c.Equal("写回成功", RatingWriteOutcome.Applied, outcome);
        c.Equal("内存星级更新", 2, photo.Rating);
        c.Equal("默认全部时写回后二星计数即时刷新", 1, main.FileVM.FilterBar.GetRatingFilterCount("Eq2"));
        c.Equal("默认全部时写回后五星计数即时清零", 0, main.FileVM.FilterBar.GetRatingFilterCount("Eq5"));

        // 用写回前的属性复核：若缓存未被失效，这条仍会命中旧摘要。
        var after = await cache.TryGetAsync(
            photo.File, oldProps.Size!.Value, oldProps.DateModified!.Value, index, CancellationToken.None);
        c.True("评分写回后组内缓存已失效", !after.HasValue);
    }

    private static void VerifyRatingCounts(Checks c, string root)
    {
        c.Section("FILTER-04 九项条件计数");
        var directory = Path.Combine(root, "projection-counts");
        Directory.CreateDirectory(directory);
        using var settings = new SettingsViewModel();
        settings.SameNameAsOnePhoto = true;

        var conflict = new ImageFile(new LocalFileRef(Path.Combine(directory, "conflict.jpg")));
        var conflictSidecar = new LocalFileRef(Path.Combine(directory, "conflict.xmp"));
        conflict.ApplyRatingSources(
        [
            new(XmpRatingSource.Embedded, conflict.File,
                new XmpRatingSnapshot(XmpRatingState.Rated, 3, XmpRatingSource.Embedded)),
            new(XmpRatingSource.Sidecar, conflictSidecar,
                new XmpRatingSnapshot(XmpRatingState.Rated, 4, XmpRatingSource.Sidecar)),
        ]);

        var zero = new ImageFile(new LocalFileRef(Path.Combine(directory, "zero.jpg")));
        zero.UpdateCachedRating(0);
        var missing = new ImageFile(new LocalFileRef(Path.Combine(directory, "missing.jpg")));
        var rejected = new ImageFile(new LocalFileRef(Path.Combine(directory, "rejected.jpg")));
        rejected.UpdateCachedRating(-1);
        var mergedJpg = new ImageFile(new LocalFileRef(Path.Combine(directory, "same.jpg")));
        mergedJpg.UpdateCachedRating(5);
        var mergedRaw = new ImageFile(new LocalFileRef(Path.Combine(directory, "same.arw")));
        mergedRaw.UpdateCachedRating(5);

        ImageFile[] all = [conflict, zero, missing, rejected, mergedJpg, mergedRaw];
        var projection = PhotoListProjection.Project(all, settings);
        c.Equal("条件计数固定 9 项", 9, projection.RatingCounts.Count);
        c.Equal("全部按代表文件计数", 5, projection.RatingCounts[PhotoListProjection.AllRatings]);
        c.Equal("无星级包含缺失与 0 星", 2, projection.RatingCounts["None"]);
        c.Equal("一星只计代表文件", 0, projection.RatingCounts["Eq1"]);
        c.Equal("二星", 0, projection.RatingCounts["Eq2"]);
        c.Equal("三星", 1, projection.RatingCounts["Eq3"]);
        c.Equal("四星", 0, projection.RatingCounts["Eq4"]);
        c.Equal("五星", 1, projection.RatingCounts["Eq5"]);
        c.Equal("已拒绝", 1, projection.RatingCounts["Rejected"]);
        c.Equal("冲突独立计数", 1, projection.RatingCounts["Conflict"]);
        c.True("冲突与数字档允许重叠",
            projection.RatingCounts["Eq3"] == 1 && projection.RatingCounts["Conflict"] == 1);

        var retained = PhotoListProjection.Project(
            all, settings, ["Eq3"], retainedFile: zero);
        c.Equal("暂留项不改变条件计数", 1, retained.RatingCounts["Eq3"]);
        c.Equal("暂留项不增加全部计数", 5, retained.RatingCounts[PhotoListProjection.AllRatings]);
        c.True("暂留项仍进入显示列表", retained.Items.Contains(zero));

        var empty = PhotoListProjection.Project(Array.Empty<ImageFile>(), settings);
        c.Equal("空列表仍返回 9 项", 9, empty.RatingCounts.Count);
        c.True("空列表全部为 0", empty.RatingCounts.Values.All(count => count == 0));
    }

    private static async Task VerifyRatingLoadingStateAsync(Checks c, string root)
    {
        c.Section("FILTER-04 星级未就绪态");
        var directory = Path.Combine(root, "rating-loading");
        Directory.CreateDirectory(directory);
        var firstPath = Path.Combine(directory, "a.jpg");
        var middlePath = Path.Combine(directory, "c.jpg");
        var secondPath = Path.Combine(directory, "b.jpg");
        await File.WriteAllBytesAsync(firstPath, Jpeg(1));
        await File.WriteAllBytesAsync(middlePath, Jpeg(2));
        await File.WriteAllBytesAsync(secondPath, Jpeg(3));
        File.SetLastWriteTimeUtc(firstPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(middlePath, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(secondPath, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        using var main = TestPlatform.CreateMainViewModel();
        var filter = main.FileVM.FilterBar;
        c.Equal("未打开时条件计数为 9 项", 9, filter.RatingCounts.Count);
        c.True("未打开时星级视为就绪", filter.AreRatingsLoaded);

        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GatedFileRef(new LocalFileRef(secondPath), release.Task);
        // 当前图只预取相邻项；把受控文件放在第三位，避免缩略图触发的完整 EXIF 抢先接管该文件。
        var folder = new StubFolderRef(
            directory,
            new LocalFileRef(firstPath),
            new LocalFileRef(middlePath),
            gated);
        await main.FolderVM.OpenFolderAsync(folder);

        c.Equal("阶段 2 提交完整快照", 3, main.FolderVM.AllFiles.Count);
        c.True("阶段 3 未完成时星级未就绪", !main.FolderVM.AreRatingsLoaded);
        c.True("筛选条转发未就绪", !filter.AreRatingsLoaded);
        c.Equal("全部计数立即可用", 3, filter.GetRatingFilterCount(PhotoListProjection.AllRatings));
        c.Equal("全部始终显示数字", 3, filter.GetDisplayRatingFilterCount(PhotoListProjection.AllRatings));
        c.True("数字档未就绪时返回 null", filter.GetDisplayRatingFilterCount("Eq3") is null);
        c.True("数字档显示加载态", filter.IsRatingFilterCountLoading("Eq3"));
        c.True("全部不显示加载态", !filter.IsRatingFilterCountLoading(PhotoListProjection.AllRatings));

        release.TrySetResult(true);
        c.True("阶段 3 完成后星级就绪", await WaitForAsync(() => main.FolderVM.AreRatingsLoaded, 5000));
        c.True("筛选条同步就绪", filter.AreRatingsLoaded);
        c.Equal("就绪后一星计数", 1, filter.GetDisplayRatingFilterCount("Eq1"));
        c.Equal("就绪后二星计数", 1, filter.GetDisplayRatingFilterCount("Eq2"));
        c.Equal("就绪后三星计数", 1, filter.GetDisplayRatingFilterCount("Eq3"));
        c.Equal("就绪后无星级显示 0 而不是加载态", 0, filter.GetDisplayRatingFilterCount("None"));
        c.True("就绪后无加载态", !filter.IsRatingFilterCountLoading("Eq3"));
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20).ConfigureAwait(false);
        }
        return condition();
    }

    private static byte[] Packet(int value) => Encoding.UTF8.GetBytes(
        $"<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description rdf:about='' xmlns:xmp='http://ns.adobe.com/xap/1.0/' xmp:Rating='{value}'/></rdf:RDF></x:xmpmeta>");

    private static byte[] Jpeg(int value)
    {
        var packet = Packet(value);
        var identifier = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
        var length = packet.Length + identifier.Length + 2;
        return new byte[] { 255, 216, 255, 225, (byte)(length >> 8), (byte)length }
            .Concat(identifier).Concat(packet).Concat(new byte[] { 255, 217 }).ToArray();
    }

    private sealed class CountingFileRef(IFileRef inner) : IFileRef
    {
        private int _openCount;

        public int OpenCount => Volatile.Read(ref _openCount);
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openCount);
            return inner.OpenReadAsync(cancellationToken);
        }
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    private sealed class FailingFileRef(IFileRef inner) : IFileRef
    {
        private int _openCount;

        public int OpenCount => Volatile.Read(ref _openCount);
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openCount);
            throw new IOException("模拟存储不可用");
        }
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    private sealed class GatedFileRef(IFileRef inner, Task gate) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public async Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        }
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    /// <summary>跨文件共享的开流并发计数：同一阶段 3 批次内所有 <see cref="OpenReadAsync"/> 共用。</summary>
    private sealed class OpenTracker
    {
        private int _current;
        private int _max;

        public int Current => Volatile.Read(ref _current);
        public int Max => Volatile.Read(ref _max);

        public void Enter()
        {
            int current = Interlocked.Increment(ref _current);
            int observed;
            while (current > (observed = Volatile.Read(ref _max)))
            {
                if (Interlocked.CompareExchange(ref _max, current, observed) == observed)
                    break;
            }
        }

        public void Exit() => Interlocked.Decrement(ref _current);
    }

    /// <summary>
    /// 模拟 SAF Provider 文件：不暴露本地路径，目录枚举携带基本属性快照；
    /// 统计开流次数、基本属性查询次数与共享的开流并发峰值。
    /// 开流内短暂等待，让阶段 3 的并发上限可被稳定观测。
    /// </summary>
    private sealed class ProviderFileRef : IFileRef
    {
        private readonly string _backingPath;
        private readonly StorageItemBasicProperties _enumerated;
        private readonly OpenTracker _openTracker;
        private int _openCount;
        private int _basicPropertiesCalls;

        public ProviderFileRef(string name, string backingPath, OpenTracker openTracker)
        {
            Name = name;
            Path = new Uri("saf://provider/scan/" + name);
            _backingPath = backingPath;
            _openTracker = openTracker;
            var info = new FileInfo(backingPath);
            _enumerated = new StorageItemBasicProperties((ulong)info.Length, info.LastWriteTimeUtc);
        }

        public string Name { get; }
        public Uri Path { get; }
        public StorageItemId StorageId => StorageItemId.FromUri(Path);
        public int OpenCount => Volatile.Read(ref _openCount);
        public int BasicPropertiesCalls => Volatile.Read(ref _basicPropertiesCalls);

        public StorageProfile Profile => StorageProfile.RemovableUsb;

        public string? TryGetLocalPath() => null;

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => _enumerated;

        public async Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _openCount);
            _openTracker.Enter();
            try
            {
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
                return new FileStream(_backingPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            finally
            {
                _openTracker.Exit();
            }
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _basicPropertiesCalls);
            return Task.FromResult(_enumerated);
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }

    /// <summary>模拟 SAF Provider 目录：不暴露本地路径，按枚举顺序交出 Provider 文件。</summary>
    private sealed class ProviderFolderRef : IFolderRef
    {
        private readonly IReadOnlyList<IStorageItemRef> _items;

        public ProviderFolderRef(string name, Uri path, IReadOnlyList<IStorageItemRef> items)
        {
            Name = name;
            Path = path;
            _items = items;
        }

        public string Name { get; }
        public Uri Path { get; }
        public StorageItemId StorageId => StorageItemId.FromUri(Path);
        public StorageProfile Profile => StorageProfile.RemovableUsb;
        public string? TryGetLocalPath() => null;

        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var item in _items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }
    }

    private sealed class StubFolderRef(string path, params IStorageItemRef[] items) : IFolderRef
    {
        private readonly LocalFolderRef _inner = new(path);
        private readonly IStorageItemRef[] _items = items;

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();
        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var item in _items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }
        public Task CheckAccessAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
            => _inner.FindFileAsync(name, cancellationToken);
        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
            => _inner.CreateFileAsync(name, cancellationToken);
    }

    /// <summary>统计目录枚举与逐文件查找次数的父目录包装，用于断言无 EXIF 刷新不重扫目录。</summary>
    private sealed class CountingFolderRef(IFolderRef inner) : IFolderRef
    {
        private int _getItemsCalls;
        private int _findFileCalls;

        public int GetItemsCalls => Volatile.Read(ref _getItemsCalls);
        public int FindFileCalls => Volatile.Read(ref _findFileCalls);
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _getItemsCalls);
            return inner.GetItemsAsync(cancellationToken);
        }

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _findFileCalls);
            return inner.FindFileAsync(name, cancellationToken);
        }

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
            => inner.CreateFileAsync(name, cancellationToken);
    }

    /// <summary>把父目录查询定向到计数目录包装的文件引用，其余行为委托真实文件。</summary>
    private sealed class FolderBoundFileRef(IFileRef inner, IFolderRef parent) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => inner.TryGetEnumeratedBasicProperties();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
            => inner.OpenReadAsync(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(parent);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    /// <summary>每次开流前触发回调的引用，用于在读取中途推进 sidecar 索引版本。</summary>
    private sealed class HookFileRef(IFileRef inner, Action<int> onOpen) : IFileRef
    {
        private int _opens;

        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            onOpen(Interlocked.Increment(ref _opens));
            return inner.OpenReadAsync(cancellationToken);
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    /// <summary>属性取真实 sidecar，内容返回指定的旧快照；用于制造“索引已变化但重试读到旧值”。</summary>
    private sealed class LyingSidecarRef(IFileRef inner, byte[] bytes) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public StorageProfile Profile => inner.Profile;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    /// <summary>首个 UI 回写被挂起，用于在读取完成与结果落地之间制造真实的来源变化窗口。</summary>
    private sealed class GatedDispatcher : IUiDispatcher
    {
        private int _gated;
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            if (Interlocked.Exchange(ref _gated, 1) == 0)
            {
                Entered.TrySetResult();
                return RunAfterReleaseAsync();
            }

            action();
            return Task.CompletedTask;

            async Task RunAfterReleaseAsync()
            {
                await Release.Task.ConfigureAwait(false);
                action();
            }
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(func());
    }

    /// <summary>在 sidecar 开流时通知并挂起，供竞态用例在读取中途改变来源集合。</summary>
    private sealed class GatedOpenFileRef(IFileRef inner) : IFileRef
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public async Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
            => inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => inner.GetParentAsync(cancellationToken);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode, CancellationToken cancellationToken = default)
            => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }
        public Task<T> InvokeAsync<T>(Func<T> action, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(action());
    }
}
