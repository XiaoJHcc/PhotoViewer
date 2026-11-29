using System.Reactive.Concurrency;
using System.Runtime.CompilerServices;
using System.Text;
using PhotoViewer.Core;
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
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
        }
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
