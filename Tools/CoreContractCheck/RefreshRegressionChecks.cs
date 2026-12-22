using System.Reactive.Concurrency;
using System.Reflection;
using System.Text;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.RawDevelopSession;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

internal static class RefreshRegressionChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("独立照片刷新与来源重新发现");
        var directory = Path.Combine(root, "refresh-regression");
        Directory.CreateDirectory(directory);
        var aPath = Path.Combine(directory, "a.jpg");
        var bPath = Path.Combine(directory, "b.jpg");
        await File.WriteAllBytesAsync(aPath, Jpeg(1));
        await File.WriteAllBytesAsync(bPath, Jpeg(2));
        var a = new ImageFile(new LocalFileRef(aPath));
        var b = new ImageFile(new LocalFileRef(bPath));
        a.UpdateCachedRating(5);
        b.UpdateCachedRating(5);
        PhotoGroupMap.Build([a, b], false, [new PhotoFormatRule("jpg", "JPG", [".jpg"])]);
        using var main = TestPlatform.CreateMainViewModel();
        var dispatcher = new DelayedDispatcher();
        UiDispatcher.Initialize(dispatcher);
        try
        {
            var first = main.SetRatingWithResultAsync(a, 1);
            await dispatcher.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await main.SetRatingWithResultAsync(b, 2);
            dispatcher.Release.TrySetResult();
            await first;
            c.Equal("另一照片刷新不作废本照片结果", 1, a.Rating);
            c.Equal("后发独立照片刷新生效", 2, b.Rating);
        }
        finally
        {
            dispatcher.Release.TrySetResult();
            UiDispatcher.Initialize(new InlineDispatcher());
        }

        a.RatingSidecarIndex = RatingSidecarIndex.Empty;
        var sidecarPath = Path.ChangeExtension(aPath, ".xmp");
        await File.WriteAllBytesAsync(sidecarPath, Packet(4));
        await main.SetRatingWithResultAsync(a, 1);
        c.Equal("评分回读发现旧索引之外的 sidecar", 2, a.RatingSources.Count);
        c.True("新发现的 sidecar 参与统一写入", !a.HasRatingConflict
            && a.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar && source.Value == 1));
        File.Delete(sidecarPath);
        await main.SetRatingWithResultAsync(a, 1);
        c.Equal("评分回读不复活已删除 sidecar", 1, a.RatingSources.Count);

        var badPath = Path.Combine(directory, "unsupported.jpg");
        await File.WriteAllTextAsync(badPath, "readable bytes without metadata");
        var bad = new ImageFile(new LocalFileRef(badPath));
        c.True("文件可读但无 EXIF 的刷新不冒充打开失败", await bad.RefreshMetadataAsync());
        c.True("元数据不可解析时完成加载态", bad.IsExifLoaded && !bad.IsExifLoading);
        c.True("元数据不可解析仍保留来源错误", bad.RatingSources.Single().Error != null);

        var messages = new List<string>();
        main.OpenFailed += messages.Add;
        var parentless = new ParentlessFileRef(a.File);
        await main.FolderVM.OpenImageAsync(parentless, resetView: false);
        await main.FolderVM.OpenImageAsync(parentless, resetView: false);
        c.True("单图重复刷新明确父目录访问边界", messages.Contains(StatusMessages.SinglePhotoRefreshed));
        c.Equal("单图刷新保留列表身份", 1, main.FolderVM.AllFiles.Count);

        using var settings = new SettingsViewModel();
        settings.BitmapCacheMaxCount = int.MaxValue;
        settings.BitmapCacheMaxMemory = int.MaxValue;
        c.Equal("工作副本缓存张数输入上界", 400, settings.BitmapCacheMaxCount);
        c.Equal("工作副本缓存内存输入上界", 32768, settings.BitmapCacheMaxMemory);

        await VerifyDisconnectedFolderAsync(c, root);
        await VerifyFilterSessionAsync(c, root);
    }

    public static async Task VerifyRawDevelopSidecarRefreshAsync(Checks c, string root)
    {
        c.Section("RAW 调色 sidecar 写后主屏来源/索引/缓存刷新与代际守卫");
        var directory = Path.Combine(root, "rawdevelop-sidecar-refresh");
        Directory.CreateDirectory(directory);
        var photoPath = Path.Combine(directory, "shot.jpg");
        var sidecarPath = Path.Combine(directory, "shot.xmp");
        await File.WriteAllBytesAsync(photoPath, Jpeg(2));
        await File.WriteAllBytesAsync(sidecarPath, Packet(3));

        var previous = UiDispatcher.CurrentOrNull;
        UiDispatcher.Initialize(new InlineDispatcher());
        try
        {
            using var main = TestPlatform.CreateMainViewModel();
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            var photo = main.FolderVM.AllFiles.Single();
            c.True("sidecar 刷新基线元数据可读", await photo.RefreshMetadataAsync());
            c.True("基线为内嵌 2 与 sidecar 3 两个来源",
                photo.RatingSources.Count == 2 &&
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Embedded).Value == 2 &&
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Sidecar).Value == 3);

            var refA = new LocalFileRef(sidecarPath);
            var refB = new LocalFileRef(sidecarPath);
            var directIndex = new RatingSidecarIndex();
            directIndex.Register(refA);
            long directVersion = directIndex.Version;
            directIndex.Register(refB);
            c.True("同 StorageId 的 Register 保持去重不推进版本",
                directIndex.Version == directVersion && ReferenceEquals(directIndex.Find("shot.jpg"), refA));
            directIndex.Replace(refB);
            c.True("同 StorageId 的 Replace 替换引用并推进 Version",
                directIndex.Version == directVersion + 1 && ReferenceEquals(directIndex.Find("shot.jpg"), refB));
            long emptyVersion = RatingSidecarIndex.Empty.Version;
            c.True("Empty 索引拒绝 Replace", !RatingSidecarIndex.Empty.Replace(refB) && RatingSidecarIndex.Empty.Version == emptyVersion);

            var index = photo.RatingSidecarIndex;
            c.True("目录会话 sidecar 索引就绪", index != null);
            index!.Replace(refA);
            long sessionIndexVersion = index.Version;

            // 改写 sidecar 后先铺入当前磁盘指纹的会话缓存，验证刷新主动失效缓存而非等指纹自然过期。
            await File.WriteAllBytesAsync(sidecarPath, Packet(4));
            var photoProps = await photo.File.GetBasicPropertiesAsync();
            var sidecarRef = new LocalFileRef(sidecarPath);
            var sidecarProps = await sidecarRef.GetBasicPropertiesAsync();
            var cache = main.FolderVM.MetadataCache;
            var summary = new PhotoSummaryMetadata(null, photo.RatingSources[0].Snapshot, photo.RatingSources);
            cache.Store(photo.File, photoProps.Size!.Value, photoProps.DateModified!.Value, summary,
                new CachedSidecar(sidecarRef.StorageId, sidecarProps.Size!.Value, sidecarProps.DateModified));
            c.True("刷新前会话元数据缓存可命中",
                await cache.TryGetAsync(photo.File, photoProps.Size.Value, photoProps.DateModified.Value, index, default) != null);

            await IoMetadataCacheDatabase.WriteAsync(photo.File.StorageId.Value, (long)photoProps.Size.Value,
                photoProps.DateModified.Value.ToUnixTimeMilliseconds(), new byte[] { 1 });
            await IoMetadataCacheDatabase.WriteAsync(sidecarRef.StorageId.Value, (long)sidecarProps.Size.Value,
                sidecarProps.DateModified!.Value.ToUnixTimeMilliseconds(), new byte[] { 2 });

            int projectionRefreshes = 0;
            main.ControlVM.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(main.ControlVM.CurrentExifData)) projectionRefreshes++;
            };

            IRawDevelopMetadataRefreshSink sink = main;
            var storageIds = new[] { photo.File.StorageId, sidecarRef.StorageId };
            await sink.RefreshAfterSidecarWriteAsync(storageIds);

            c.Equal("sidecar 写后不经旧索引重读到新值 4", 4,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Sidecar).Value);
            c.Equal("sidecar 写后保留内嵌来源独立真值 2", 2,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Embedded).Value);
            c.True("刷新经 Replace 用同 StorageId 新引用更新索引并推进 Version",
                index.Version > sessionIndexVersion && index.Find(photo.Name)?.StorageId == refA.StorageId &&
                !ReferenceEquals(index.Find(photo.Name), refA));
            c.True("刷新触发整组投影刷新回调", projectionRefreshes > 0);
            c.True("刷新后会话元数据缓存已失效",
                await cache.TryGetAsync(photo.File, photoProps.Size.Value, photoProps.DateModified.Value, index, default) == null);
            c.True("刷新后 RAW 与 sidecar 的 io_cache 均已失效",
                await IoMetadataCacheDatabase.ReadAsync(photo.File.StorageId.Value, (long)photoProps.Size.Value,
                    photoProps.DateModified.Value.ToUnixTimeMilliseconds()) == null &&
                await IoMetadataCacheDatabase.ReadAsync(sidecarRef.StorageId.Value, (long)sidecarProps.Size.Value,
                    sidecarProps.DateModified.Value.ToUnixTimeMilliseconds()) == null);

            var gated = new FlowGatedUiDispatcher();
            UiDispatcher.Initialize(gated);
            await File.WriteAllBytesAsync(sidecarPath, Packet(4));
            gated.EnterFlow();
            var staleRefresh = sink.RefreshAfterSidecarWriteAsync(storageIds);
            gated.ExitFlow();
            await gated.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await File.WriteAllBytesAsync(sidecarPath, Packet(5));
            await sink.RefreshAfterSidecarWriteAsync(storageIds);
            c.Equal("后发刷新在新代际立即落位 5", 5,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Sidecar).Value);

            gated.Release.TrySetResult();
            await staleRefresh.WaitAsync(TimeSpan.FromSeconds(5));
            c.Equal("先发旧代际恢复后被代际守卫拦截不覆盖新值", 5,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Sidecar).Value);

            c.Equal("各代际 finally 只清理自身且版本表无残留", 0, SnapshotRatingVersions(main.RatingCoordinator).Count);
        }
        finally
        {
            if (previous != null) UiDispatcher.Initialize(previous);
        }

        await VerifySidecarRefreshConcurrencyWithRatingWriteAsync(c, root);
    }

    private static async Task VerifySidecarRefreshConcurrencyWithRatingWriteAsync(Checks c, string root)
    {
        c.Section("sidecar 写后刷新不抢占评分写且新评分可取代刷新");
        var directory = Path.Combine(root, "rawdevelop-rating-concurrency");
        Directory.CreateDirectory(directory);
        var rawPath = Path.Combine(directory, "concurrent.ARW");
        File.Copy("Fixtures/raw/A7C01489.ARW", rawPath);

        var previous = UiDispatcher.CurrentOrNull;
        UiDispatcher.Initialize(new InlineDispatcher());
        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);
        try
        {
            using var main = TestPlatform.CreateMainViewModel();
            main.Settings.EnableRatingDatabase = true;
            c.True("测试环境星级数据库能力已开启", main.RatingCoordinator.IsDatabaseRatingAvailable);
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            var photo = main.FolderVM.AllFiles.Single();
            await photo.RefreshMetadataAsync();
            c.Equal("预置评分写建立基线 2 成功", RatingWriteOutcome.Applied, await main.SetRatingWithResultAsync(photo, 2));
            c.Equal("基线数据库来源快照为 2", 2, photo.DatabaseRating?.Value);

            IRawDevelopMetadataRefreshSink sink = main;
            var ids = new[] { photo.File.StorageId };

            // 场景 A：SetRatingAsync 在 PublishRatingsAsync 的 UI 投递处挂起，刷新必须等待而不覆盖其 sequence。
            var gateA = new FlowGatedUiDispatcher();
            UiDispatcher.Initialize(gateA);
            gateA.EnterFlow();
            var ratingTask = main.SetRatingWithResultAsync(photo, 5);
            gateA.ExitFlow();
            await gateA.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var versionsInFlight = SnapshotRatingVersions(main.RatingCoordinator);
            c.True("评分写在途版本已登记", versionsInFlight.TryGetValue(photo.File.StorageId, out long ratingSequence));
            var refreshTask = sink.RefreshAfterSidecarWriteAsync(ids);
            await Task.Delay(150);
            var versionsDuringWait = SnapshotRatingVersions(main.RatingCoordinator);
            c.True("评分写在途时刷新退避等待且不抢占 _ratingRefreshVersions",
                !refreshTask.IsCompleted &&
                versionsDuringWait.TryGetValue(photo.File.StorageId, out long sequenceDuringWait) &&
                sequenceDuringWait == ratingSequence);
            c.Equal("刷新等待期间未改写评分投影数据库快照", 2, photo.DatabaseRating?.Value);

            gateA.Release.TrySetResult();
            c.Equal("在途评分写完成返回 Applied", RatingWriteOutcome.Applied,
                await ratingTask.WaitAsync(TimeSpan.FromSeconds(15)));
            c.Equal("在途评分写正常完成来源发布（内嵌 5）", 5,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Embedded).Value);
            c.Equal("在途评分写正常落位数据库快照 5（未被刷新吞掉发布/DB 同步）", 5, photo.DatabaseRating?.Value);
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(15));
            c.Equal("评分写后接续的刷新完成且来源仍为 5", 5,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Embedded).Value);
            c.Equal("并发结束后评分版本表无残留", 0, SnapshotRatingVersions(main.RatingCoordinator).Count);

            // 场景 B：刷新已分配代际并阻塞在 UI 发布前，新用户评分覆盖其代际并令刷新结果失效。
            var gateB = new FlowGatedUiDispatcher();
            UiDispatcher.Initialize(gateB);
            gateB.EnterFlow();
            var inflightRefresh = sink.RefreshAfterSidecarWriteAsync(ids);
            gateB.ExitFlow();
            await gateB.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            c.Equal("刷新在途时用户新评分仍可写入 4", RatingWriteOutcome.Applied,
                await main.SetRatingWithResultAsync(photo, 4).WaitAsync(TimeSpan.FromSeconds(15)));
            gateB.Release.TrySetResult();
            await inflightRefresh.WaitAsync(TimeSpan.FromSeconds(10));
            c.Equal("被新评分取代的刷新发布后不得把来源回退到旧值", 4,
                photo.RatingSources.Single(source => source.Source == XmpRatingSource.Embedded).Value);
            c.Equal("被新评分取代的刷新不覆盖用户评分的数据库快照", 4, photo.DatabaseRating?.Value);
            c.Equal("取代流程结束后评分版本表无残留", 0, SnapshotRatingVersions(main.RatingCoordinator).Count);
        }
        finally
        {
            if (previous != null) UiDispatcher.Initialize(previous);
        }
    }

    private static Dictionary<StorageItemId, long> SnapshotRatingVersions(PhotoRatingCoordinator coordinator)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = typeof(PhotoRatingCoordinator).GetField("_ratingRefreshLock", flags)!.GetValue(coordinator)!;
        var versions = (Dictionary<StorageItemId, long>)typeof(PhotoRatingCoordinator)
            .GetField("_ratingRefreshVersions", flags)!.GetValue(coordinator)!;
        lock (gate) return new Dictionary<StorageItemId, long>(versions);
    }

    private sealed class FlowGatedUiDispatcher : IUiDispatcher
    {
        private readonly AsyncLocal<bool> _gated = new();
        private int _gatedInvokeSeen;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public void EnterFlow() => _gated.Value = true;
        public void ExitFlow() => _gated.Value = false;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();

        public async Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            if (_gated.Value && Interlocked.Exchange(ref _gatedInvokeSeen, 1) == 0)
            {
                Started.TrySetResult();
                await Release.Task.ConfigureAwait(false);
            }
            action();
        }

        public Task<T> InvokeAsync<T>(Func<T> action, UiPriority priority = UiPriority.Normal) => Task.FromResult(action());
    }

    private static async Task VerifyDisconnectedFolderAsync(Checks c, string root)
    {
        c.Section("当前目录失联：评分快照与恢复");
        var directory = Path.Combine(root, "disconnect-regression");
        Directory.CreateDirectory(directory);
        var photoPath = Path.Combine(directory, "shot.jpg");
        var sidecarPath = Path.Combine(directory, "shot.xmp");
        var offlinePath = directory + "-offline";
        await File.WriteAllBytesAsync(photoPath, Jpeg(3));
        await File.WriteAllBytesAsync(sidecarPath, Packet(3));

        using var main = TestPlatform.CreateMainViewModel();
        var folder = new LocalFolderRef(directory);
        await main.FolderVM.OpenFolderAsync(folder);
        var photo = main.FolderVM.AllFiles.Single();
        c.True("基线读取成功", await photo.RefreshMetadataAsync());
        c.True("断开前双来源一致", photo.Rating == 3 && photo.RatingSources.Count == 2 && !photo.HasRatingConflict);

        File.Move(sidecarPath, sidecarPath + "-offline");
        await c.StorageFailsAsync("已枚举的 sidecar 在刷新前失联", StorageError.ObjectGone,
            () => photo.RefreshMetadataAsync());
        c.True("sidecar 重读失败不覆盖既有来源", photo.RatingSources.Count == 2 && !photo.HasRatingConflict);
        File.Move(sidecarPath + "-offline", sidecarPath);

        Directory.Move(directory, offlinePath);
        var failures = new List<RatingWriteFailure>();
        var openFailures = new List<string>();
        main.RatingWriteFailedDetailed += failures.Add;
        main.OpenFailed += openFailures.Add;
        var outcome = await main.SetRatingWithResultAsync(photo, 5);
        c.Equal("失联时评分写入沿用事务失败结果", RatingWriteOutcome.RolledBack, outcome);
        c.True("失联时评分操作只报一次，保留真实失败原因", failures.Count == 1 &&
            failures[0].Outcome == RatingWriteOutcome.RolledBack && !string.IsNullOrWhiteSpace(failures[0].Reason));
        c.True("失败后的读盘不造成假冲突", photo.Rating == 3 && photo.RatingSources.Count == 2 && !photo.HasRatingConflict);
        c.True("STATE-05 写入失败核对到目录失联", main.FolderVM.IsFolderUnavailable);
        c.Equal("STATE-05 失联后的写入入口拒绝下一次修改", RatingWriteOutcome.Canceled,
            await main.SetRatingWithResultAsync(photo, 1));
        await main.FolderVM.OpenFolderAsync(folder);
        c.True("失联重开给出既有提示并保留照片列表", openFailures.Count == 1 &&
            main.FolderVM.IsFolderUnavailable && ReferenceEquals(main.CurrentFile, photo) && main.FolderVM.AllFiles.Count == 1);

        Directory.Move(offlinePath, directory);
        await File.WriteAllBytesAsync(sidecarPath, Packet(4));
        c.True("STATE-05 设备路径可用后不自动恢复写入", main.FolderVM.IsFolderUnavailable);
        var picker = new ReopenPicker();
        FilePicker.Initialize(picker);
        await main.FolderVM.ReopenFolderAsync();
        c.True("STATE-05 取消重新打开保留快照", main.FolderVM.IsFolderUnavailable && ReferenceEquals(main.CurrentFile, photo));
        picker.Folder = folder;
        await main.FolderVM.ReopenFolderAsync();
        var recovered = main.FolderVM.AllFiles.Single();
        c.True("STATE-05 重开成功才恢复操作", !main.FolderVM.IsFolderUnavailable && ReferenceEquals(main.CurrentFile, recovered));
        await recovered.RefreshMetadataAsync();
        c.True("重新打开可读目录显示真实的评分差异", recovered.Rating == 3 && recovered.HasRatingConflict &&
            recovered.RatingSources.Any(source => source.Source == XmpRatingSource.Sidecar && source.Value == 4));
        c.Equal("重新打开后可以正常写入", RatingWriteOutcome.Applied, await main.SetRatingWithResultAsync(recovered, 5));
        c.True("重连写入后来源已核实一致", !recovered.HasRatingConflict && recovered.RatingSources.All(source => source.Value == 5));
    }

    private static async Task VerifyFilterSessionAsync(Checks c, string root)
    {
        c.Section("FILTER-02 / FILTER-03：默认拍摄时间与星级多选");
        using var main = TestPlatform.CreateMainViewModel();
        var filter = main.FileVM.FilterBar;
        c.Equal("新会话默认拍摄时间", SortMode.Date, filter.SortMode);
        c.Equal("新会话默认升序", SortOrder.Ascending, filter.SortOrder);
        c.Equal("名称选项使用文件名", "文件名", filter.SortModes[0].DisplayName);
        c.Equal("只有九个星级筛选选项", 9, filter.RatingFilters.Count);

        var directory = Path.Combine(root, "filter-session");
        Directory.CreateDirectory(directory);
        string anchorPath = Path.Combine(directory, "a.jpg");
        string rawPath = Path.Combine(directory, "z.arw");
        await File.WriteAllBytesAsync(anchorPath, Jpeg(1));
        File.Copy("Fixtures/raw/A7C01489.ARW", rawPath);
        var fallback = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        File.SetLastWriteTimeUtc(anchorPath, fallback.UtcDateTime);
        File.SetLastWriteTimeUtc(rawPath, fallback.AddYears(1).UtcDateTime);
        await main.FolderVM.OpenImageAsync(new LocalFileRef(anchorPath), resetView: false);
        var list = main.FileVM.ThumbnailList;
        var anchor = main.CurrentFile;
        var raw = main.FolderVM.AllFiles.Single(file => file.Name == "z.arw");
        for (int i = 0; i < 250 && (list.FilteredFiles.FirstOrDefault() != raw || raw.PhotoDate >= fallback
            || main.FolderVM.AllFiles.Any(file => file.ModifiedDate == null || file.RatingSources.Count == 0)); i++)
            await Task.Delay(20);
        c.True("未浏览的 RAW 按 EXIF 排在靠修改时间排序的 JPG 之前",
            raw.PhotoDate is { } date && date < fallback && list.FilteredFiles.FirstOrDefault() == raw);
        c.Equal("无 EXIF 时回退文件修改时间", fallback, anchor?.PhotoDate);
        c.True("后台重排不切换显式目标", anchor != null && ReferenceEquals(main.CurrentFile, anchor));
        c.True("新会话只有‘全部’勾选", filter.IsRatingFilterSelected("All"));
        filter.ToggleRatingFilter("Eq1");
        filter.ToggleRatingFilter("Conflict");
        c.True("星级条件可独立勾选", filter.SelectedRatingFilters.SetEquals(["Eq1", "Conflict"]));
        c.Equal("分段显示多选", "多选", filter.RatingFilterLabel);
        c.True("并集保留一星目标", anchor != null && list.FilteredFiles.Contains(anchor));
        filter.ToggleRatingFilter("Eq1");
        filter.ToggleRatingFilter("Conflict");
        c.True("取消最后一项恢复全部", filter.IsRatingFilterSelected("All"));
        filter.ToggleRatingFilter("None");
        filter.ToggleRatingFilter("Eq2");
        filter.ToggleRatingFilter("All");
        c.True("点击全部清空条件且恢复全部卡片", filter.IsRatingFilterSelected("All") && list.FilteredFiles.Count == 2);

        // FILTER-03：桌面快捷选择区互斥、语义覆盖多选区与逆向联动
        filter.ApplyRatingQuickFilter("Gte3");
        c.True("点选三星以上覆盖多选区为 3..5 星",
            filter.SelectedRatingFilters.SetEquals(["Eq3", "Eq4", "Eq5"])
            && filter.IsRatingFilterSelected("Gte3")
            && !filter.IsRatingFilterSelected("All")
            && !filter.IsRatingFilterSelected("Gte4"));
        c.Equal("匹配快捷项时入口显示快捷名", "三星以上", filter.RatingFilterLabel);
        c.Equal("快捷项一星以上命中张数等于 1..5 星之和",
            filter.GetRatingFilterCount("Eq1") + filter.GetRatingFilterCount("Eq2")
            + filter.GetRatingFilterCount("Eq3") + filter.GetRatingFilterCount("Eq4")
            + filter.GetRatingFilterCount("Eq5"),
            filter.GetRatingFilterCount("Gte1"));
        filter.ToggleRatingFilter("Eq5");
        c.True("多选区取消五星后不再符合快捷语义，取消快捷区勾选",
            filter.SelectedRatingFilters.SetEquals(["Eq3", "Eq4"])
            && filter.ActiveQuickRatingFilter == null
            && !filter.IsRatingFilterSelected("Gte3"));
        c.Equal("非快捷多选组合显示多选", "多选", filter.RatingFilterLabel);
        filter.ApplyRatingQuickFilter("Gte4");
        c.True("点选四星以上覆盖为 4..5 星并互斥切换快捷区",
            filter.SelectedRatingFilters.SetEquals(["Eq4", "Eq5"])
            && filter.IsRatingFilterSelected("Gte4")
            && !filter.IsRatingFilterSelected("Gte3"));
        filter.ToggleRatingFilter("Conflict");
        c.True("在快捷语义上叠加星级冲突取消快捷区勾选",
            filter.ActiveQuickRatingFilter == null && !filter.IsRatingFilterSelected("Gte4"));
        filter.ToggleRatingFilter("Conflict");
        c.True("移除冲突后回到 4..5 星自动恢复四星以上勾选",
            filter.IsRatingFilterSelected("Gte4") && filter.RatingFilterLabel == "四星以上");
        filter.ApplyRatingQuickFilter("All");
        c.True("快捷项全部清空所有条件", filter.IsRatingFilterSelected("All") && filter.SelectedRatingFilters.Count == 0);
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

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> action, UiPriority priority = UiPriority.Normal) => Task.FromResult(action());
    }

    private sealed class DelayedDispatcher : IUiDispatcher
    {
        private int _used;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public async Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            if (Interlocked.Exchange(ref _used, 1) == 0)
            {
                Started.TrySetResult();
                await Release.Task;
            }
            action();
        }
        public Task<T> InvokeAsync<T>(Func<T> action, UiPriority priority = UiPriority.Normal) => Task.FromResult(action());
    }

    private sealed class ReopenPicker : IFilePickerService
    {
        public IFolderRef? Folder { get; set; }
        public Task<IFolderRef?> PickFolderAsync(string title) => Task.FromResult(Folder);
        public Task<IFileRef?> PickFileAsync(string title, IReadOnlyList<FilePickFilter> filters) => Task.FromResult<IFileRef?>(null);
    }

    private sealed class ParentlessFileRef(IFileRef inner) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public StorageCapabilities Capabilities => inner.Capabilities;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => inner.OpenReadAsync(cancellationToken);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) => inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) => Task.FromResult<IFolderRef?>(null);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default) => inner.OpenRandomAccessAsync(mode, cancellationToken);
    }
}
