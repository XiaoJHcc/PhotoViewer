using System.Reactive.Concurrency;
using System.Runtime.CompilerServices;
using System.Text;
using PhotoViewer.Core;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;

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
            await VerifyThumbnailSingleOpenAsync(c, root);
            await VerifyEstimateDecodedSizeReusesProxyCacheAsync(c, root);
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
        using var main = new MainViewModel();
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
            var image = new ImageFile(imageCounting);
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
        var pixels = DecodedImage.RentPixels(stride * height);
        for (int i = 0; i < stride * height; i++) pixels[i] = (byte)(i * 7 + 11);
        return DecodedImage.CreatePooled(pixels, width, height, stride, PixelEncoding.Bgra32,
            ImageColorSpace.Legacy, sourceWidth, sourceHeight);
    }

    /// <summary>反射注入统一缓存的 Proxy 档条目；缓存键与产品解码路径完全一致。</summary>
    private static void InjectCacheItem(IFileRef file, DecodedImage image, ImageSizeClass sizeClass)
    {
        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var cacheField = typeof(BitmapLoader).GetField("_cache", Flags)!;
        var cache = cacheField.GetValue(null)!;
        var keyType = cacheField.FieldType.GetGenericArguments()[0];
        var key = Activator.CreateInstance(keyType, new object[] { file.StorageId.Value, sizeClass })!;
        var indexer = cacheField.FieldType.GetProperty("Item", new[] { keyType })!;
        indexer.SetValue(cache, new BitmapCacheItem(image, file.StorageId.Value, sizeClass), new[] { key });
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

        using var main = new MainViewModel();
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

        using var main = new MainViewModel();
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

        using var main = new MainViewModel();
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
