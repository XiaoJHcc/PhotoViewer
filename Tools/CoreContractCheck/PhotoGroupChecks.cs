using System.Diagnostics;
using System.Reactive.Concurrency;
using ReactiveUI.Builder;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

internal static class PhotoGroupChecks
{
    public static void Run(Checks c, string root)
    {
        c.Section("同名组与列表投影");
        UiDispatcher.Initialize(new InlineDispatcher());
        var reactiveBuilder = ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder();
        reactiveBuilder.WithCoreServices();
        reactiveBuilder.WithMainThreadScheduler(ImmediateScheduler.Instance);
        reactiveBuilder.BuildApp();
        var jpg = new ImageFile(new LocalFileRef(Path.Combine(root, "a.jpg")));
        var heif = new ImageFile(new LocalFileRef(Path.Combine(root, "a.hif")));
        var raw = new ImageFile(new LocalFileRef(Path.Combine(root, "a.arw")));
        var other = new ImageFile(new LocalFileRef(Path.Combine(root, "b.jpg")));
        var rules = new[]
        {
            new PhotoFormatRule("jpg", "JPG", [".jpg"]),
            new PhotoFormatRule("heif", "HEIF", [".heif", ".hif"]),
            new PhotoFormatRule("raw", "RAW", [".arw"]),
        };

        var map = PhotoGroupMap.Build([raw, jpg, heif, other], true, rules);
        c.Equal("同名文件形成两个组", 2, map.Groups.Count);
        var group = map.GroupFor(raw)!;
        c.Equal("JPG 优先成为代表", jpg, group.Representative);
        c.Equal("两个隐藏伴侣", 2, group.Companions.Count);
        c.True("组成员按格式优先级稳定排序", group.Files.SequenceEqual(new[] { jpg, heif, raw }));
        c.Equal("隐藏 RAW 回映射代表", jpg, map.RepresentativeFor(raw));
        c.True("显示名包含伴侣格式", group.DisplayName.Contains("HEIF", StringComparison.Ordinal)
            && group.DisplayName.Contains("RAW", StringComparison.Ordinal));
        c.True("组格式列表按优先级去重全大写", group.FormatNames.SequenceEqual(new[] { "JPG", "HEIF", "RAW" }));
        c.Equal("文件名主体去掉最后扩展名", "a", jpg.FileStem);
        c.True("文件 FormatNames 继承所属组", jpg.FormatNames.SequenceEqual(new[] { "JPG", "HEIF", "RAW" }));
        var standaloneWebp = new ImageFile(new LocalFileRef(Path.Combine(root, "solo.v2.webp")));
        c.Equal("多点号文件名仅去掉最后扩展名", "solo.v2", standaloneWebp.FileStem);
        c.True("未分组文件按目录格式解析全大写标题", standaloneWebp.FormatNames.SequenceEqual(new[] { "WEBP" }));
        var noExt = new ImageFile(new LocalFileRef(Path.Combine(root, "README")));
        c.Equal("无扩展名文件主体保持原名", "README", noExt.FileStem);
        c.Equal("无扩展名文件格式列表为空", 0, noExt.FormatNames.Count);

        jpg.UpdateCachedRating(4);
        raw.UpdateCachedRating(2);
        c.True("代表与伴侣评分冲突", group.HasRatingConflict);
        heif.UpdateCachedRating(4);
        c.True("任一伴侣不同即冲突", group.HasRatingConflict);

        var split = PhotoGroupMap.Build([raw, jpg, heif, other], false, rules);
        c.Equal("关闭同名合并后独立成组", 4, split.Groups.Count);
        c.True("独立组无伴侣", split.Groups.All(item => item.Companions.Count == 0));

        var disabledJpg = new[]
        {
            new PhotoFormatRule("jpg", "JPG", [".jpg"], false),
            rules[1], rules[2],
        };
        var withoutJpg = PhotoGroupMap.Build([raw, jpg, heif, other], true, disabledJpg);
        c.Equal("禁用 JPG 后 HEIF 成为代表", heif, withoutJpg.GroupFor(raw)!.Representative);
        c.Equal("被禁用格式不参与当前组", null, withoutJpg.GroupFor(jpg));
        c.Equal("被禁用文件无旧组背链", null, jpg.Group);

        using var settings = new SettingsViewModel();
        settings.SameNameAsOnePhoto = true;
        var projection = PhotoListProjection.Project([raw, jpg, heif, other], settings, "Eq4");
        c.Equal("星级筛选保留符合的代表", 1, projection.Items.Count);
        c.Equal("筛选结果同样使用组代表", jpg, projection.Items[0]);
        var conflict = PhotoListProjection.Project([raw, jpg, heif, other], settings, "Conflict");
        c.Equal("冲突筛选与组语义一致", jpg, conflict.Items.Single());

        VerifyLiveRatingPolicy(c, root);
        VerifyGroupingAndProjectionEquivalence(c, root);
        VerifySortStabilityEquivalence(c, root);
        VerifyRetainedFilterBehavior(c, root);
        VerifyThumbnailListGroupingReuseAsync(c, root).GetAwaiter().GetResult();
        VerifyProjectionScaleSanity(c, root);
    }

    private static void VerifyGroupingAndProjectionEquivalence(Checks c, string root)
    {
        c.Section("分组与投影等价性");
        var directory = Path.Combine(root, "grouping-equivalence");
        Directory.CreateDirectory(directory);
        using var settings = new SettingsViewModel { SameNameAsOnePhoto = true };

        ImageFile Create(string name, int? rating = null)
        {
            var file = new ImageFile(new LocalFileRef(Path.Combine(directory, name)));
            if (rating.HasValue) file.UpdateCachedRating(rating.Value);
            return file;
        }

        var raw = Create("IMG_100.arw", 2);
        var jpg = Create("IMG_100.jpg", 4);
        var heif = Create("IMG_100.hif", 4);
        var soloJpg = Create("solo.JPG", 0);
        var soloHeif = Create("solo.heic");
        var rejected = Create("reject.jpg", -1);
        var conflict = Create("conflict.jpg");
        var conflictSidecar = new LocalFileRef(Path.Combine(directory, "conflict.xmp"));
        conflict.ApplyRatingSources(
        [
            new(XmpRatingSource.Embedded, conflict.File,
                new XmpRatingSnapshot(XmpRatingState.Rated, 3, XmpRatingSource.Embedded)),
            new(XmpRatingSource.Sidecar, conflictSidecar,
                new XmpRatingSnapshot(XmpRatingState.Rated, 4, XmpRatingSource.Sidecar)),
        ]);
        var disabledGif = Create("extra.gif", 5);
        ImageFile[] all = [raw, jpg, heif, soloJpg, soloHeif, rejected, conflict, disabledGif];

        var filters = new IReadOnlyCollection<string>?[]
        {
            null,
            Array.Empty<string>(),
            new[] { "None" },
            new[] { "Eq1" },
            new[] { "Eq2" },
            new[] { "Eq3" },
            new[] { "Eq4" },
            new[] { "Eq5" },
            new[] { "Rejected" },
            new[] { "Conflict" },
            new[] { "Eq4", "Conflict" },
            new[] { "None", "Rejected" },
            new[] { "Eq1", "Eq2", "Eq3", "Eq4", "Eq5" },
            new[] { "All" },
            new[] { "Unknown" },
        };

        bool filtersOk = true;
        string failure = "";
        foreach (var filter in filters)
        {
            var (ok, detail) = CheckProjectionEquivalent(
                all, settings, filter, SortMode.Name, SortOrder.Ascending, retainedFile: null);
            if (!ok)
            {
                filtersOk = false;
                failure = $"filter={DescribeFilters(filter)} {detail}";
                break;
            }
        }
        c.True("同名合并开启：全部星级筛选组合与参考一致", filtersOk, failure);

        bool sortsOk = true;
        failure = "";
        foreach (var mode in new[] { SortMode.Name, SortMode.Date, SortMode.Size })
        {
            foreach (var order in new[] { SortOrder.Ascending, SortOrder.Descending })
            {
                var (ok, detail) = CheckProjectionEquivalent(
                    all, settings, new[] { "Eq4", "Conflict" }, mode, order, retainedFile: null);
                if (!ok)
                {
                    sortsOk = false;
                    failure = $"{mode}/{order} {detail}";
                    break;
                }
            }
            if (!sortsOk) break;
        }
        c.True("同名合并开启：全部排序模式与方向与参考一致", sortsOk, failure);

        var baseProjection = PhotoListProjection.Project(all, settings);
        c.Equal("默认格式与同名合并下全部计数", 4, baseProjection.RatingCounts[PhotoListProjection.AllRatings]);
        c.Equal("默认格式与同名合并下 None 计数", 1, baseProjection.RatingCounts["None"]);
        c.Equal("默认格式与同名合并下 Eq1 计数", 0, baseProjection.RatingCounts["Eq1"]);
        c.Equal("默认格式与同名合并下 Eq2 计数", 0, baseProjection.RatingCounts["Eq2"]);
        c.Equal("默认格式与同名合并下 Eq3 计数", 1, baseProjection.RatingCounts["Eq3"]);
        c.Equal("默认格式与同名合并下 Eq4 计数", 1, baseProjection.RatingCounts["Eq4"]);
        c.Equal("默认格式与同名合并下 Eq5 计数", 0, baseProjection.RatingCounts["Eq5"]);
        c.Equal("默认格式与同名合并下 Rejected 计数", 1, baseProjection.RatingCounts["Rejected"]);
        c.Equal("默认格式与同名合并下 Conflict 计数", 2, baseProjection.RatingCounts["Conflict"]);
        c.Equal("默认禁用格式文件未参与分组", null, disabledGif.Group);

        settings.SameNameAsOnePhoto = false;
        bool splitOk = true;
        failure = "";
        foreach (var mode in new[] { SortMode.Name, SortMode.Date, SortMode.Size })
        {
            foreach (var order in new[] { SortOrder.Ascending, SortOrder.Descending })
            {
                var (ok, detail) = CheckProjectionEquivalent(
                    all, settings, new[] { "Eq4", "Conflict" }, mode, order, retainedFile: null);
                if (!ok)
                {
                    splitOk = false;
                    failure = $"{mode}/{order} {detail}";
                    break;
                }
            }
            if (!splitOk) break;
        }
        c.True("同名合并关闭：全部排序模式与方向与参考一致", splitOk, failure);
        var splitProjection = PhotoListProjection.Project(all, settings);
        c.Equal("同名合并关闭：匹配格式的文件独立成组", 7, splitProjection.Groups.Groups.Count);

        settings.SameNameAsOnePhoto = true;
        var rawIndex = IndexOfFormat(settings, "raw");
        settings.MoveFileFormat(rawIndex, 0);
        bool priorityOk = true;
        failure = "";
        foreach (var filter in new IReadOnlyCollection<string>?[]
        {
            null, new[] { "Eq2" }, new[] { "Eq2", "Conflict" }, new[] { "Eq4" },
        })
        {
            foreach (var (mode, order) in new[]
            {
                (SortMode.Name, SortOrder.Ascending),
                (SortMode.Size, SortOrder.Descending),
            })
            {
                var (ok, detail) = CheckProjectionEquivalent(
                    all, settings, filter, mode, order, retainedFile: null);
                if (!ok)
                {
                    priorityOk = false;
                    failure = $"filter={DescribeFilters(filter)} {mode}/{order} {detail}";
                    break;
                }
            }
            if (!priorityOk) break;
        }
        c.True("格式优先级调整后分组与投影与参考一致", priorityOk, failure);
        c.Equal("RAW 置顶后成为同名组代表", raw,
            PhotoListProjection.Project(all, settings).Groups.RepresentativeFor(jpg));

        using var disabledSettings = new SettingsViewModel { SameNameAsOnePhoto = true };
        disabledSettings.FileFormats.First(item => item.Id == "jpg").IsEnabled = false;
        bool disabledOk = true;
        failure = "";
        foreach (var filter in new IReadOnlyCollection<string>?[]
        {
            null, new[] { "Eq4" }, new[] { "Conflict" },
        })
        {
            var (ok, detail) = CheckProjectionEquivalent(
                all, disabledSettings, filter, SortMode.Name, SortOrder.Descending, retainedFile: null);
            if (!ok)
            {
                disabledOk = false;
                failure = $"filter={DescribeFilters(filter)} {detail}";
                break;
            }
        }
        c.True("禁用 JPG 后分组与投影与参考一致", disabledOk, failure);
        c.Equal("禁用 JPG 后文件无旧组背链", null, jpg.Group);
        c.Equal("禁用 JPG 后 HEIF 成为同名组代表", heif,
            PhotoListProjection.Project(all, disabledSettings).Groups.RepresentativeFor(raw));
    }

    private static void VerifySortStabilityEquivalence(Checks c, string root)
    {
        c.Section("排序稳定性等价性");
        var nameRoot = Path.Combine(root, "sort-stability-names");
        var nameA = new ImageFile(new LocalFileRef(Path.Combine(nameRoot, "photo.jpg")));
        var nameB = new ImageFile(new LocalFileRef(Path.Combine(nameRoot, "sub", "PHOTO.JPG")));
        var nameC = new ImageFile(new LocalFileRef(Path.Combine(nameRoot, "other", "Photo.Jpg")));
        nameA.UpdateCachedRating(1);
        nameB.UpdateCachedRating(1);
        nameC.UpdateCachedRating(1);
        ImageFile[] nameFiles = [nameA, nameB, nameC];
        using var nameSettings = new SettingsViewModel { SameNameAsOnePhoto = false };
        foreach (var order in new[] { SortOrder.Ascending, SortOrder.Descending })
        {
            var projection = PhotoListProjection.Project(
                nameFiles, nameSettings, ratingKeys: null, sortMode: SortMode.Name, sortOrder: order);
            c.True($"Name 排序 {order} 保持同键源顺序", projection.Items.SequenceEqual(nameFiles));
            var (ok, detail) = CheckProjectionEquivalent(
                nameFiles, nameSettings, null, SortMode.Name, order, retainedFile: null);
            c.True($"Name 排序 {order} 与参考一致", ok, detail);
        }

        var directory = Path.Combine(root, "sort-stability-fields");
        Directory.CreateDirectory(directory);
        var names = new[] { "a.jpg", "b.jpg", "c.jpg", "d.jpg" };
        var sizes = new[] { 3, 1, 3, 2 };
        var dates = new[]
        {
            new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2020, 1, 3, 0, 0, 0, DateTimeKind.Utc),
        };
        var fields = new ImageFile[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            var path = Path.Combine(directory, names[i]);
            File.WriteAllBytes(path, new byte[sizes[i]]);
            File.SetLastWriteTimeUtc(path, dates[i]);
            var file = new ImageFile(new LocalFileRef(path));
            file.UpdateCachedRating(2);
            file.LoadBasicPropertiesAsync().GetAwaiter().GetResult();
            fields[i] = file;
        }

        using var fieldSettings = new SettingsViewModel { SameNameAsOnePhoto = true };
        var dateAsc = PhotoListProjection.Project(
            fields, fieldSettings, ratingKeys: null, sortMode: SortMode.Date, sortOrder: SortOrder.Ascending);
        c.True("Date 升序同键保持源顺序",
            dateAsc.Items.SequenceEqual(new[] { fields[1], fields[0], fields[2], fields[3] }));
        var dateDesc = PhotoListProjection.Project(
            fields, fieldSettings, ratingKeys: null, sortMode: SortMode.Date, sortOrder: SortOrder.Descending);
        c.True("Date 降序同键保持源顺序",
            dateDesc.Items.SequenceEqual(new[] { fields[3], fields[0], fields[2], fields[1] }));
        var sizeAsc = PhotoListProjection.Project(
            fields, fieldSettings, ratingKeys: null, sortMode: SortMode.Size, sortOrder: SortOrder.Ascending);
        c.True("Size 升序同键保持源顺序",
            sizeAsc.Items.SequenceEqual(new[] { fields[1], fields[3], fields[0], fields[2] }));
        var sizeDesc = PhotoListProjection.Project(
            fields, fieldSettings, ratingKeys: null, sortMode: SortMode.Size, sortOrder: SortOrder.Descending);
        c.True("Size 降序同键保持源顺序",
            sizeDesc.Items.SequenceEqual(new[] { fields[0], fields[2], fields[3], fields[1] }));

        bool allOk = true;
        string failure = "";
        foreach (var mode in new[] { SortMode.Name, SortMode.Date, SortMode.Size })
        {
            foreach (var order in new[] { SortOrder.Ascending, SortOrder.Descending })
            {
                var (ok, detail) = CheckProjectionEquivalent(
                    fields, fieldSettings, null, mode, order, retainedFile: null);
                if (!ok)
                {
                    allOk = false;
                    failure = $"{mode}/{order} {detail}";
                    break;
                }
            }
            if (!allOk) break;
        }
        c.True("字段排序全部模式与方向与参考一致", allOk, failure);
    }

    private static void VerifyRetainedFilterBehavior(Checks c, string root)
    {
        c.Section("暂留文件行为");
        var directory = Path.Combine(root, "retained-filter");
        var a = new ImageFile(new LocalFileRef(Path.Combine(directory, "a.jpg")));
        var b = new ImageFile(new LocalFileRef(Path.Combine(directory, "b.jpg")));
        a.UpdateCachedRating(4);
        b.UpdateCachedRating(2);
        using var settings = new SettingsViewModel { SameNameAsOnePhoto = true };
        ImageFile[] files = [a, b];

        var initial = PhotoListProjection.Project(files, settings, new[] { "Eq4" }, retainedFile: b);
        c.True("不匹配的暂留文件仍进入列表", initial.Items.Contains(a) && initial.Items.Contains(b));
        c.Equal("暂留项不改变 Eq4 计数", 1, initial.RatingCounts["Eq4"]);
        c.Equal("暂留项仍计入全部计数", 2, initial.RatingCounts[PhotoListProjection.AllRatings]);

        var viaGroups = PhotoListProjection.ProjectWithGroups(
            initial.Groups,
            new[] { "Eq4" },
            FilterBarViewModel.DefaultSortMode,
            FilterBarViewModel.DefaultSortOrder,
            b);
        c.True("ProjectWithGroups 暂留行为一致",
            viaGroups.Items.SequenceEqual(initial.Items) && viaGroups.RatingCounts["Eq4"] == 1);

        b.UpdateCachedRating(5);
        b.UpdateCachedRating(2);
        var outOfFilter = PhotoListProjection.Project(files, settings, new[] { "Eq4" }, retainedFile: b);
        c.True("评分改出筛选后仍暂留该项", outOfFilter.Items.Contains(b) && outOfFilter.Items.Contains(a));

        var switchedAway = PhotoListProjection.Project(files, settings, new[] { "Eq4" }, retainedFile: null);
        c.True("切走后暂留项移出列表",
            switchedAway.Items.Count == 1 && ReferenceEquals(switchedAway.Items[0], a));
        var viaGroupsSwitched = PhotoListProjection.ProjectWithGroups(
            outOfFilter.Groups,
            new[] { "Eq4" },
            FilterBarViewModel.DefaultSortMode,
            FilterBarViewModel.DefaultSortOrder,
            null);
        c.True("ProjectWithGroups 切走后一致", viaGroupsSwitched.Items.SequenceEqual(switchedAway.Items));

        a.UpdateCachedRating(1);
        var retainedOnly = PhotoListProjection.Project(files, settings, new[] { "Eq4" }, retainedFile: a);
        c.True("唯一命中项改出筛选后按暂留保留",
            retainedOnly.Items.Count == 1 && ReferenceEquals(retainedOnly.Items[0], a));
        c.Equal("唯一命中项改出筛选后 Eq4 计数归零", 0, retainedOnly.RatingCounts["Eq4"]);
    }

    private static async Task VerifyThumbnailListGroupingReuseAsync(Checks c, string root)
    {
        c.Section("列表投影分组重用");
        var directory = Path.Combine(root, "thumbnail-grouping-reuse");
        Directory.CreateDirectory(directory);
        File.Copy("Fixtures/jpeg/color-srgb.jpg", Path.Combine(directory, "a.jpg"), overwrite: true);
        File.Copy("Fixtures/jpeg/color-srgb.jpg", Path.Combine(directory, "a.jpeg"), overwrite: true);
        File.Copy("Fixtures/jpeg/color-srgb.jpg", Path.Combine(directory, "b.jpg"), overwrite: true);

        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.SameNameAsOnePhoto = true;
        int allFilesEvents = 0;
        main.FolderVM.AllFilesChanged += () => Interlocked.Increment(ref allFilesEvents);
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        var deadline = Environment.TickCount64 + 5000;
        while (Volatile.Read(ref allFilesEvents) < 2 && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        c.True("打开后元数据阶段完成并提交分组",
            main.FolderVM.AreRatingsLoaded && Volatile.Read(ref allFilesEvents) >= 2);
        var list = main.FileVM.ThumbnailList;
        var filter = main.FileVM.FilterBar;
        c.Equal("打开后同名合并为 2 组", 2, list.Groups.Groups.Count);
        c.Equal("打开后列表显示 2 个代表", 2, list.FilteredFiles.Count);

        var groupsBeforeFilter = list.Groups;
        filter.SelectOnlyRatingFilter("Eq5");
        c.True("仅星级筛选变化复用原 PhotoGroupMap", ReferenceEquals(groupsBeforeFilter, list.Groups));
        filter.SelectOnlyRatingFilter(PhotoListProjection.AllRatings);
        c.True("星级筛选恢复全部仍复用原 PhotoGroupMap", ReferenceEquals(groupsBeforeFilter, list.Groups));

        main.Settings.MoveFileFormat(0, 1);
        var groupsAfterFormat = list.Groups;
        c.True("格式优先级变化重建 PhotoGroupMap", !ReferenceEquals(groupsBeforeFilter, groupsAfterFormat));

        main.Settings.SameNameAsOnePhoto = false;
        var groupsAfterSameName = list.Groups;
        c.True("同名合并开关变化重建 PhotoGroupMap", !ReferenceEquals(groupsAfterFormat, groupsAfterSameName));
        c.Equal("关闭同名合并后列表显示 3 个独立组", 3, groupsAfterSameName.Groups.Count);

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        var groupsAfterReopen = list.Groups;
        c.True("文件列表重新提交（AllFilesChanged）重建 PhotoGroupMap",
            !ReferenceEquals(groupsAfterSameName, groupsAfterReopen));

        var groupsBeforeToggle = list.Groups;
        filter.SelectOnlyRatingFilter("Eq3");
        c.True("重开后筛选切换仍复用未变 PhotoGroupMap", ReferenceEquals(groupsBeforeToggle, list.Groups));

        var groupsBeforePolicy = list.Groups;
        main.Settings.EnableRatingDatabase = true;
        c.True("星级策略设置变化重建 PhotoGroupMap", !ReferenceEquals(groupsBeforePolicy, list.Groups));
    }

    private static void VerifyProjectionScaleSanity(Checks c, string root)
    {
        c.Section("列表投影规模健全性");
        const int count = 10000;
        var directory = Path.Combine(root, "projection-scale");
        var files = new ImageFile[count];
        for (int i = 0; i < count; i++)
        {
            var file = new ImageFile(new LocalFileRef(Path.Combine(directory, $"img_{i:D5}.jpg")));
            int pattern = i % 8;
            if (pattern == 0) file.UpdateCachedRating(-1);
            else if (pattern <= 6) file.UpdateCachedRating(pattern - 1);
            files[i] = file;
        }

        using var settings = new SettingsViewModel { SameNameAsOnePhoto = true };
        var stopwatch = Stopwatch.StartNew();
        var projection = PhotoListProjection.Project(
            files, settings, new[] { "Eq1", "Rejected" }, SortMode.Name, SortOrder.Ascending);
        stopwatch.Stop();

        c.Equal("规模用例：全部计数", count, projection.RatingCounts[PhotoListProjection.AllRatings]);
        c.Equal("规模用例：None 计数（0 星与缺失）", 2500, projection.RatingCounts["None"]);
        c.Equal("规模用例：Eq1 计数", 1250, projection.RatingCounts["Eq1"]);
        c.Equal("规模用例：Eq5 计数", 1250, projection.RatingCounts["Eq5"]);
        c.Equal("规模用例：Rejected 计数", 1250, projection.RatingCounts["Rejected"]);
        c.Equal("规模用例：Conflict 计数", 0, projection.RatingCounts["Conflict"]);
        var expectedNames = new List<string>(2500);
        for (int i = 0; i < count; i++)
        {
            int pattern = i % 8;
            if (pattern == 0 || pattern == 2) expectedNames.Add($"img_{i:D5}.jpg");
        }
        c.True("规模用例：多选筛选数量与顺序准确",
            projection.Items.Count == expectedNames.Count
            && projection.Items.Select(file => file.Name).SequenceEqual(expectedNames));
        c.True("规模用例：完整投影耗时在健全上限内", stopwatch.ElapsedMilliseconds < 5000,
            $"耗时 {stopwatch.ElapsedMilliseconds}ms");

        var map = projection.Groups;
        var reuseWatch = Stopwatch.StartNew();
        var reuse = PhotoListProjection.ProjectWithGroups(
            map, new[] { "Conflict" }, SortMode.Name, SortOrder.Descending);
        reuseWatch.Stop();
        c.True("规模用例：复用组映射投影正确且快速",
            reuse.Items.Count == 0
            && reuse.RatingCounts[PhotoListProjection.AllRatings] == count
            && ReferenceEquals(reuse.Groups, map)
            && reuseWatch.ElapsedMilliseconds < 2000,
            $"耗时 {reuseWatch.ElapsedMilliseconds}ms");
    }

    private static (bool Ok, string Detail) CheckProjectionEquivalent(
        IReadOnlyList<ImageFile> files,
        SettingsViewModel settings,
        IReadOnlyCollection<string>? ratingKeys,
        SortMode sortMode,
        SortOrder sortOrder,
        ImageFile? retainedFile)
    {
        var rules = EnabledRules(settings);
        var referenceGroups = ReferenceBuild(files, settings.SameNameAsOnePhoto, rules);
        var actual = PhotoListProjection.Project(files, settings, ratingKeys, sortMode, sortOrder, retainedFile);
        if (!GroupsMatch(actual.Groups, referenceGroups, files, out var groupDetail))
            return (false, "分组不匹配：" + groupDetail);

        var referenceRepresentatives = referenceGroups.Select(group => group.Representative).ToList();
        var expectedItems = ReferenceSort(
            referenceRepresentatives.Where(file =>
                ReferenceEquals(file, retainedFile) || MatchesAnyRatingReference(file, ratingKeys)),
            sortMode,
            sortOrder);
        var expectedCounts = ReferenceCounts(referenceRepresentatives);

        if (!actual.Items.SequenceEqual(expectedItems))
            return (false, $"列表不匹配：期望 {ItemsText(expectedItems)} 实际 {ItemsText(actual.Items)}");
        if (!CountsMatch(actual.RatingCounts, expectedCounts))
            return (false, $"计数不匹配：期望 {CountsText(expectedCounts)} 实际 {CountsText(actual.RatingCounts)}");

        var viaGroups = PhotoListProjection.ProjectWithGroups(
            actual.Groups, ratingKeys, sortMode, sortOrder, retainedFile);
        if (!ReferenceEquals(viaGroups.Groups, actual.Groups))
            return (false, "ProjectWithGroups 未保留组映射引用");
        if (!viaGroups.Items.SequenceEqual(expectedItems))
            return (false, "ProjectWithGroups 列表不匹配");
        if (!CountsMatch(viaGroups.RatingCounts, expectedCounts))
            return (false, "ProjectWithGroups 计数不匹配");
        return (true, string.Empty);
    }

    private static PhotoFormatRule[] EnabledRules(SettingsViewModel settings)
    {
        var enabled = new List<PhotoFormatRule>();
        foreach (var item in settings.FileFormats)
        {
            if (!item.IsEnabled) continue;
            var extensions = item.Extensions;
            var copy = new string[extensions.Length];
            Array.Copy(extensions, copy, extensions.Length);
            enabled.Add(new PhotoFormatRule(item.Id, item.DisplayName, copy, true));
        }

        return enabled.ToArray();
    }

    private static List<ReferenceGroup> ReferenceBuild(
        IReadOnlyList<ImageFile> files,
        bool mergeSameName,
        IReadOnlyList<PhotoFormatRule> rules)
    {
        var formats = rules.Where(rule => rule.IsEnabled).ToArray();
        var formatNames = formats.Select(rule => rule.DisplayName.ToUpperInvariant()).ToArray();
        var extPriority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < formats.Length; i++)
        {
            foreach (var extension in formats[i].Extensions) extPriority.TryAdd(extension, i);
        }

        var matched = files.Where(file => extPriority.ContainsKey(Path.GetExtension(file.Name))).ToList();
        var result = new List<ReferenceGroup>();
        if (matched.Count == 0) return result;

        if (mergeSameName)
        {
            foreach (var grouping in matched.GroupBy(
                file => Path.GetFileNameWithoutExtension(file.Name),
                StringComparer.OrdinalIgnoreCase))
            {
                var members = grouping
                    .Select(file => (File: file, Priority: extPriority[Path.GetExtension(file.Name)]))
                    .OrderBy(item => item.Priority)
                    .Select(item => item.File)
                    .ToArray();
                result.Add(ReferenceGroupFor(members, formatNames, extPriority));
            }
        }
        else
        {
            foreach (var file in matched)
                result.Add(ReferenceGroupFor([file], formatNames, extPriority));
        }

        return result;
    }

    private static ReferenceGroup ReferenceGroupFor(
        ImageFile[] members,
        string[] formatNames,
        Dictionary<string, int> extPriority)
    {
        string? DisplayNameOf(ImageFile file) =>
            extPriority.TryGetValue(Path.GetExtension(file.Name), out var priority) ? formatNames[priority] : null;

        var allFormatNames = members
            .Select(DisplayNameOf)
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        var companionNames = members
            .Where(file => !ReferenceEquals(file, members[0]))
            .Select(DisplayNameOf)
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        var memberKey = string.Join("\n", members
            .Select(file => file.File.StorageId.Value)
            .OrderBy(value => value, StringComparer.Ordinal));
        var representative = members[0];
        var displayName = companionNames.Length == 0
            ? representative.Name
            : $"{representative.Name}({string.Join('/', companionNames)})";
        return new ReferenceGroup
        {
            Id = memberKey,
            Representative = representative,
            Files = members,
            Companions = members.Where(file => !ReferenceEquals(file, representative)).ToArray(),
            FormatNames = allFormatNames,
            CompanionFormatNames = companionNames,
            DisplayName = displayName,
        };
    }

    private static bool GroupsMatch(
        PhotoGroupMap map,
        List<ReferenceGroup> expected,
        IReadOnlyList<ImageFile> allFiles,
        out string detail)
    {
        if (map.Groups.Count != expected.Count)
        {
            detail = $"组数量期望 {expected.Count} 实际 {map.Groups.Count}";
            return false;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            var actual = map.Groups[i];
            var wanted = expected[i];
            if (!ReferenceEquals(actual.Representative, wanted.Representative))
            {
                detail = $"组 {i} 代表不一致";
                return false;
            }
            if (!actual.Files.SequenceEqual(wanted.Files))
            {
                detail = $"组 {i} 成员不一致";
                return false;
            }
            if (!actual.Companions.SequenceEqual(wanted.Companions))
            {
                detail = $"组 {i} 伴侣不一致";
                return false;
            }
            if (!actual.FormatNames.SequenceEqual(wanted.FormatNames, StringComparer.Ordinal))
            {
                detail = $"组 {i} 格式名不一致";
                return false;
            }
            if (!actual.CompanionFormatNames.SequenceEqual(wanted.CompanionFormatNames, StringComparer.Ordinal))
            {
                detail = $"组 {i} 伴侣格式名不一致";
                return false;
            }
            if (!string.Equals(actual.DisplayName, wanted.DisplayName, StringComparison.Ordinal))
            {
                detail = $"组 {i} 显示名期望 {wanted.DisplayName} 实际 {actual.DisplayName}";
                return false;
            }
            if (!string.Equals(actual.Id, wanted.Id, StringComparison.Ordinal))
            {
                detail = $"组 {i} Id 不一致";
                return false;
            }
            foreach (var file in wanted.Files)
            {
                if (!ReferenceEquals(map.GroupFor(file), actual) || !ReferenceEquals(file.Group, actual))
                {
                    detail = $"组 {i} 文件映射或 Group 背链不一致";
                    return false;
                }
            }
            if (!ReferenceEquals(map.RepresentativeFor(wanted.Representative), wanted.Representative))
            {
                detail = $"组 {i} RepresentativeFor 不一致";
                return false;
            }
        }

        foreach (var file in allFiles)
        {
            bool matched = false;
            foreach (var group in expected)
            {
                if (group.Files.Any(member => ReferenceEquals(member, file)))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched && file.Group != null)
            {
                detail = $"未分组文件 {file.Name} 仍保留旧组";
                return false;
            }
        }

        detail = string.Empty;
        return true;
    }

    private static List<ImageFile> ReferenceSort(
        IEnumerable<ImageFile> items,
        SortMode sortMode,
        SortOrder sortOrder)
    {
        IEnumerable<ImageFile> sorted = sortMode switch
        {
            SortMode.Name => sortOrder == SortOrder.Ascending
                ? items.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.Date => sortOrder == SortOrder.Ascending
                ? items.OrderBy(f => f.PhotoDate ?? f.ModifiedDate ?? DateTimeOffset.MinValue)
                : items.OrderByDescending(f => f.PhotoDate ?? f.ModifiedDate ?? DateTimeOffset.MinValue),
            SortMode.Size => sortOrder == SortOrder.Ascending
                ? items.OrderBy(f => f.FileSize)
                : items.OrderByDescending(f => f.FileSize),
            _ => items.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
        };
        return sorted.ToList();
    }

    private static Dictionary<string, int> ReferenceCounts(IEnumerable<ImageFile> representatives)
    {
        var counts = new Dictionary<string, int>(9, StringComparer.Ordinal)
        {
            [PhotoListProjection.AllRatings] = 0,
            ["None"] = 0,
            ["Eq1"] = 0,
            ["Eq2"] = 0,
            ["Eq3"] = 0,
            ["Eq4"] = 0,
            ["Eq5"] = 0,
            ["Rejected"] = 0,
            ["Conflict"] = 0,
        };
        foreach (var file in representatives)
        {
            counts[PhotoListProjection.AllRatings]++;
            var state = file.RatingState;
            var rating = file.Rating;
            if (IsNumericStateReference(state))
            {
                switch (rating)
                {
                    case 0: counts["None"]++; break;
                    case 1: counts["Eq1"]++; break;
                    case 2: counts["Eq2"]++; break;
                    case 3: counts["Eq3"]++; break;
                    case 4: counts["Eq4"]++; break;
                    case 5: counts["Eq5"]++; break;
                }
            }
            else if (state == XmpRatingState.Rejected)
            {
                counts["Rejected"]++;
            }

            if (file.HasRatingConflict) counts["Conflict"]++;
        }

        return counts;
    }

    private static bool CountsMatch(IReadOnlyDictionary<string, int> actual, Dictionary<string, int> expected)
    {
        if (actual.Count != expected.Count) return false;
        foreach (var pair in expected)
        {
            if (!actual.TryGetValue(pair.Key, out var value) || value != pair.Value) return false;
        }

        return true;
    }

    private static bool MatchesAnyRatingReference(ImageFile file, IReadOnlyCollection<string>? ratingKeys)
    {
        if (ratingKeys is not { Count: > 0 }) return true;
        foreach (var key in ratingKeys)
        {
            if (MatchesRatingReference(file, key)) return true;
        }

        return false;
    }

    private static bool MatchesRatingReference(ImageFile file, string key)
    {
        var rating = file.Rating;
        var state = file.RatingState;
        return key switch
        {
            "None" => IsNumericStateReference(state) && rating == 0,
            "Rejected" => state == XmpRatingState.Rejected,
            "Eq1" => IsNumericStateReference(state) && rating == 1,
            "Eq2" => IsNumericStateReference(state) && rating == 2,
            "Eq3" => IsNumericStateReference(state) && rating == 3,
            "Eq4" => IsNumericStateReference(state) && rating == 4,
            "Eq5" => IsNumericStateReference(state) && rating == 5,
            "Conflict" => file.HasRatingConflict,
            PhotoListProjection.AllRatings => true,
            _ => false,
        };
    }

    private static bool IsNumericStateReference(XmpRatingState state) =>
        state is XmpRatingState.Missing or XmpRatingState.Rated;

    private static int IndexOfFormat(SettingsViewModel settings, string id)
    {
        for (int i = 0; i < settings.FileFormats.Count; i++)
        {
            if (settings.FileFormats[i].Id == id) return i;
        }

        return -1;
    }

    private static string DescribeFilters(IReadOnlyCollection<string>? filters)
        => filters is null
            ? "null"
            : filters.Count == 0
                ? "[]"
                : "[" + string.Join(",", filters) + "]";

    private static string ItemsText(IEnumerable<ImageFile> items)
        => string.Join(",", items.Select(file => file.Name));

    private static string CountsText(IReadOnlyDictionary<string, int> counts)
        => string.Join(",", counts.Select(pair => $"{pair.Key}={pair.Value}"));

    private sealed class ReferenceGroup
    {
        public string Id { get; init; } = string.Empty;

        public ImageFile Representative { get; init; } = null!;

        public ImageFile[] Files { get; init; } = [];

        public ImageFile[] Companions { get; init; } = [];

        public string[] FormatNames { get; init; } = [];

        public string[] CompanionFormatNames { get; init; } = [];

        public string DisplayName { get; init; } = string.Empty;
    }

    /// <summary>
    /// 组对象不固化构造期策略：切换数据库写入方式或功能开放策略后，同一组立即读到最新值。
    /// </summary>
    private static void VerifyLiveRatingPolicy(Checks c, string root)
    {
        c.Section("EXIF-04 组策略实时读取");
        var jpg = new ImageFile(new LocalFileRef(Path.Combine(root, "policy.jpg")));
        var rules = new[] { new PhotoFormatRule("jpg", "JPG", [".jpg"]) };
        var policy = new MutableRatingPolicySource
        {
            EnableRatingDatabase = true,
            RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase,
        };
        var group = PhotoGroupMap.Build([jpg], false, rules, policy).GroupFor(jpg)!;

        using (FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true))
        {
            c.True("开放策略下组读取开启", group.EnableRatingDatabase);
            policy.RatingDatabaseWriteMode = RatingDatabaseWriteMode.DatabaseOnly;
            c.Equal("切换写模式后同一组立即生效", RatingDatabaseWriteMode.DatabaseOnly,
                group.RatingDatabaseWriteMode);
            policy.EnableRatingDatabase = false;
            c.True("关闭设置后同一组立即关闭", !group.EnableRatingDatabase);
        }

        using (FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(false))
        {
            policy.EnableRatingDatabase = true;
            c.True("功能未开放时设置开启也不生效", !group.EnableRatingDatabase);
        }

        using var settings = new SettingsViewModel
        {
            SameNameAsOnePhoto = false,
            EnableRatingDatabase = true,
            RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase,
        };
        var projected = PhotoListProjection.Project(
            [new ImageFile(new LocalFileRef(Path.Combine(root, "policy-projected.jpg")))], settings);
        var projectedGroup = projected.Groups.Groups.Single();
        using (FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true))
        {
            c.True("列表投影注入实时设置源", projectedGroup.EnableRatingDatabase);
            settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.DatabaseOnly;
            c.Equal("设置切换不重建组即生效", RatingDatabaseWriteMode.DatabaseOnly,
                projectedGroup.RatingDatabaseWriteMode);
        }
    }

    private sealed class MutableRatingPolicySource : IRatingPolicySource
    {
        public bool EnableRatingDatabase { get; set; }
        public RatingDatabaseWriteMode RatingDatabaseWriteMode { get; set; }
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public IScheduler MainThreadScheduler { get; } = ImmediateScheduler.Instance;
        public bool CheckAccess() => true;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }
        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) => Task.FromResult(func());
    }
}
