using System.Reactive.Concurrency;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 星级数据库主屏集成契约自检：四来源星级模型、<c>library.db</c> 主屏读写接线、只读源与不可写容器回退、
/// 仅写库模式串行 latest-wins、筛选与来源浮窗联动，以及开关关闭时零数据库访问。
/// </summary>
internal static class RatingDatabaseIntegrationChecks
{
    private static readonly byte[] PlainPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAFUlEQVR42mNsaGhgwAaYGHCAwSkBADAXAZDUexXGAAAAAElFTkSuQmCC");

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("星级数据库主屏集成与四来源模型");
        var dir = Path.Combine(root, "rating-db-integration");
        Directory.CreateDirectory(dir);

        UiDispatcher.Initialize(new InlineDispatcher());

        await CheckDisabledZeroDatabaseTouchAsync(c, dir);
        await CheckPolicyClosedEvenWhenSettingEnabledAsync(c, dir);
        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);
        await CheckEnabledUnrecordedNoSpuriousConflictAsync(c, dir);
        await CheckWritableFileAndDatabaseModeAsync(c, dir);
        await CheckWritableDatabaseOnlyModeAsync(c, dir);
        await CheckUnsupportedContainerFallbackAsync(c, dir);
        await CheckReadOnlyProtocolSourceAsync(c, dir);
        await CheckToggleOffClearsAndModeSwitchUpdatesAsync(c, dir);
        await CheckMissingIdentityDatabaseOnlyFailsCleanlyAsync(c, dir);
    }

    /// <summary>
    /// 开关关闭时：即使 library.db 里已有该照片记录，主屏不读库、不呈现 DB 来源、不冲突，写星级也不写库。
    /// </summary>
    private static async Task CheckDisabledZeroDatabaseTouchAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "disabled-zero-touch");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", workDir, "off-test.ARW");

        // 预先在 library.db 写入一条 5 星记录（与 ARW 内嵌不一致）。
        var probeResult = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        c.True("ARW 具备有效拍摄身份", probeResult?.Identity.HasValidCaptureIdentity == true);
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probeResult!.Value.Identity);
        c.True("预置资产成功", resolved.HasAsset);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 5, RatingOriginKind.Manual);

        using var main = TestPlatform.CreateMainViewModel();
        c.True("默认关闭星级数据库", !main.Settings.EnableRatingDatabase);

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
        main.FileVM.ThumbnailList.ApplyFilter();

        c.Equal("开关关闭时 DatabaseRating 保持 null", null, file.DatabaseRating);
        c.True("开关关闭时不含 Database 来源",
            file.Group!.RatingSources.All(s => s.Source != XmpRatingSource.Database));
        c.True("开关关闭时不因库内旧值冲突", !file.HasRatingConflict);

        // 写入 2 星：改磁盘文件，不改动 library.db 里预置的 5 星。
        var outcome = await main.SetRatingWithResultAsync(file, 2);
        c.Equal("开关关闭写入磁盘成功", RatingWriteOutcome.Applied, outcome);
        var dbAfter = await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!);
        c.Equal("开关关闭写入不触碰 library.db", 5, dbAfter?.Value);
    }

    /// <summary>
    /// 产品开放策略关闭时：即使设置文档/界面把开关置为开启，主屏仍走纯文件路径，
    /// 不读也不写 <c>library.db</c>。
    /// </summary>
    private static async Task CheckPolicyClosedEvenWhenSettingEnabledAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "policy-closed-enabled");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", workDir, "policy-closed.ARW");

        var probeResult = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probeResult!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 5, RatingOriginKind.Manual);

        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.EnableRatingDatabase = true;
        c.True("策略关闭时设置界面仍可持有启用值", main.Settings.EnableRatingDatabase);

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
        main.FileVM.ThumbnailList.ApplyFilter();

        c.Equal("策略关闭时不读取库内星级", null, file.DatabaseRating);
        c.True("策略关闭时不出现 Database 来源",
            file.Group!.RatingSources.All(s => s.Source != XmpRatingSource.Database));

        var outcome = await main.SetRatingWithResultAsync(file, 2);
        c.Equal("策略关闭时写星级走磁盘成功", RatingWriteOutcome.Applied, outcome);
        var dbAfter = await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!);
        c.Equal("策略关闭时写入不触碰 library.db", 5, dbAfter?.Value);
    }

    /// <summary>
    /// 开关开启但照片未入库：不凭空制造 Database 来源，不误报冲突。
    /// </summary>
    private static async Task CheckEnabledUnrecordedNoSpuriousConflictAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "enabled-unrecorded");
        var rawPath = CopyFixture("Fixtures/raw/A7C01495.ARW", workDir, "unrecorded.ARW");

        // 确保未入库（A7C01495 与 A7C01489 拍摄时间/文件名均不同）。
        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.EnableRatingDatabase = true;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
        main.FileVM.ThumbnailList.ApplyFilter();

        c.Equal("未入库照片 DatabaseRating 为 null", null, file.DatabaseRating);
        c.True("未入库照片不出现 DB 来源",
            file.Group!.RatingSources.All(s => s.Source != XmpRatingSource.Database));
        c.True("未入库照片不产生误报冲突", !file.HasRatingConflict);
    }

    /// <summary>
    /// 可写文件 + 同时写入文件与数据库：
    /// 1) 库内旧值与内嵌不同时触发冲突、来源浮窗展示 DB 标签、展示口径维持内嵌；
    /// 2) 写新星级同时收敛磁盘与 library.db、解除冲突、无多余提示。
    /// </summary>
    private static async Task CheckWritableFileAndDatabaseModeAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "writable-file-and-db");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", workDir, "sync-both.ARW");

        var probeResult = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probeResult!.Value.Identity);
        // 预先把磁盘设为 1 星，数据库设为 4 星。
        var initialImage = new ImageFile(new LocalFileRef(rawPath));
        var initialGroup = PhotoGroupMap.Build([initialImage], false,
            [new PhotoFormatRule("raw", "RAW", [".arw"], true)]).GroupFor(initialImage)!;
        var prep = await new RatingService().SetRatingAsync(initialGroup, 1, safeMode: true);
        c.True("预置磁盘 1 星成功", prep.IsApplied);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 4, RatingOriginKind.Manual);

        using var main = TestPlatform.CreateMainViewModel();
        var notices = new List<string>();
        main.RatingNotice += notices.Add;
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
        main.FileVM.ThumbnailList.ApplyFilter();

        c.Equal("FileAndDatabase 展示口径取内嵌 1 星", 1, file.Rating);
        c.Equal("DatabaseRating 读取为 4 星", 4, file.DatabaseRating?.Value);
        c.True("可写文件与库值不同触发冲突", file.HasRatingConflict);

        // 来源浮窗展示 DB 来源条目。
        main.ShowRatingSources(file);
        var dbItem = main.RatingSources.Items.FirstOrDefault(item => item.State.Source == XmpRatingSource.Database);
        c.True("来源浮窗包含星级数据库条目",
            dbItem is { Name: "星级数据库", Kind: "DB", Status: "4星" },
            dbItem?.ToString() ?? "缺失");

        // 通过浮窗写入 5 星：磁盘与库一起收敛为 5 星，冲突解除并关闭浮窗，无异常提示。
        await main.RatingSources.SetRatingAsync(5);
        var diskAfter = await new ContainerRatingStore(new LocalFileRef(rawPath), new TiffXmpContainerAdapter()).ReadAsync();
        var dbAfter = await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!);
        c.Equal("FileAndDatabase 写后磁盘为 5 星", 5, diskAfter.Value);
        c.Equal("FileAndDatabase 写后数据库为 5 星", 5, dbAfter?.Value);
        c.Equal("写后展示星级为 5", 5, file.Rating);
        c.True("写后冲突解除", !file.HasRatingConflict);
        c.True("冲突解除后浮窗自动关闭", !main.RatingSources.IsOpen);
        c.Equal("双写均成功不弹异常提示", 0, notices.Count);
    }

    /// <summary>
    /// 可写文件 + 仅写入星级数据库：不改磁盘字节、展示与筛选优先取 DB、与内嵌不同时标记冲突、弹出提示；
    /// 并发快速连按遵循 latest-wins，不把旧值覆盖到 SQLite。
    /// </summary>
    private static async Task CheckWritableDatabaseOnlyModeAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "writable-db-only");
        var rawPath = CopyFixture("Fixtures/raw/A7C01495.ARW", workDir, "db-only.ARW");

        // 预置磁盘为 2 星并记录原字节。
        var initImg = new ImageFile(new LocalFileRef(rawPath));
        var initGroup = PhotoGroupMap.Build([initImg], false,
            [new PhotoFormatRule("raw", "RAW", [".arw"], true)]).GroupFor(initImg)!;
        await new RatingService().SetRatingAsync(initGroup, 2, safeMode: true);
        var originalBytes = await File.ReadAllBytesAsync(rawPath);

        using var main = TestPlatform.CreateMainViewModel();
        var notices = new List<string>();
        main.RatingNotice += notices.Add;
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.DatabaseOnly;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        main.FileVM.ThumbnailList.ApplyFilter();

        var outcome = await main.SetRatingWithResultAsync(file, 4);
        c.Equal("DatabaseOnly 写入成功", RatingWriteOutcome.Applied, outcome);
        c.Bytes("DatabaseOnly 绝不修改磁盘原文件字节", originalBytes, await File.ReadAllBytesAsync(rawPath));
        c.Equal("DatabaseOnly 展示口径优先取数据库 4 星", 4, file.Rating);
        c.True("DatabaseOnly 与磁盘 2 星不同构成冲突", file.HasRatingConflict);
        c.True("DatabaseOnly 触发非阻塞提示", notices.Any(n => n.Contains("仅写入星级数据库", StringComparison.Ordinal)));

        // FILTER-03 按当前展示星级（4 星）命中，而非磁盘旧值（2 星）。
        var eq4 = PhotoListProjection.Project([file], main.Settings, "Eq4");
        var eq2 = PhotoListProjection.Project([file], main.Settings, "Eq2");
        var conflict = PhotoListProjection.Project([file], main.Settings, "Conflict");
        c.Equal("DatabaseOnly 筛选 Eq4 命中", 1, eq4.Items.Count);
        c.Equal("DatabaseOnly 筛选 Eq2 不命中", 0, eq2.Items.Count);
        c.Equal("DatabaseOnly 冲突筛选命中", 1, conflict.Items.Count);

        // 并发快速连按：3 -> 5，最终内存与 SQLite 一致落为 5。
        var t1 = main.SetRatingWithResultAsync(file, 3);
        var t2 = main.SetRatingWithResultAsync(file, 5);
        await Task.WhenAll(t1, t2);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        var found = await PhotoLibraryDatabase.FindAssetAsync(probe!.Value.Identity);
        var dbFinal = await PhotoLibraryDatabase.GetRatingAsync(found.Candidate!.AssetId);
        c.Equal("快速连按后内存展示为 5", 5, file.Rating);
        c.Equal("快速连按后 library.db 为 5", 5, dbFinal?.Value);
    }

    /// <summary>
    /// FileAndDatabase 模式下遇到不支持内嵌写入的容器（PNG）：不写磁盘、不建 sidecar、回退仅写 library.db 并提示。
    /// </summary>
    private static async Task CheckUnsupportedContainerFallbackAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "unsupported-fallback");
        var pngPath = Path.Combine(workDir, "shot.png");
        await File.WriteAllBytesAsync(pngPath, PlainPng);
        var originalBytes = await File.ReadAllBytesAsync(pngPath);

        using var main = TestPlatform.CreateMainViewModel();
        var notices = new List<string>();
        var failures = new List<RatingWriteFailure>();
        main.RatingNotice += notices.Add;
        main.RatingWriteFailedDetailed += failures.Add;
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        await file.LoadExifDataAsync();
        // 为 PNG 注入确定性拍摄身份（最小测试 PNG 无 EXIF，真实场景下 PNG 可带 eXIf/拍摄身份）。
        var identity = new PhotoIdentityProbe(
            captureWallTime: new DateTime(2026, 5, 1, 10, 20, 30, DateTimeKind.Unspecified),
            originalStem: "shot",
            cameraModel: "TestCam",
            imageUniqueId: "png-fallback-uid-001");
        file.ApplyIdentityProbe(identity);
        main.FileVM.ThumbnailList.ApplyFilter();

        var outcome = await main.SetRatingWithResultAsync(file, 3);
        c.Equal("PNG 不可写容器回退写库返回 Applied", RatingWriteOutcome.Applied, outcome);
        c.Bytes("PNG 原文件字节零修改", originalBytes, await File.ReadAllBytesAsync(pngPath));
        c.True("回退写库不新建 .xmp sidecar", !File.Exists(Path.Combine(workDir, "shot.xmp")));
        c.Equal("回退写库不触发失败弹窗通道", 0, failures.Count);
        c.True("回退写库触发非阻塞提示",
            notices.Any(n => n.Contains("仅写入星级数据库", StringComparison.Ordinal)));

        var found = await PhotoLibraryDatabase.FindAssetAsync(identity);
        var dbRating = found.Candidate is { } cand
            ? await PhotoLibraryDatabase.GetRatingAsync(cand.AssetId)
            : null;
        c.Equal("PNG 回退结果已落入 library.db", 3, dbRating?.Value);
    }

    /// <summary>
    /// 只读协议源（PTP 模拟）：
    /// 1) 展示/筛选优先取 Database，未入库回退 Protocol；
    /// 2) Database 与 Protocol 取值不同不构成组级冲突；
    /// 3) 在 FileAndDatabase 模式下写星级仍走仅写库，不触碰只读源且触发提示。
    /// </summary>
    private static async Task CheckReadOnlyProtocolSourceAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "readonly-protocol");
        var backingPath = CopyFixture("Fixtures/jpeg/color-srgb.jpg", workDir, "ptp-shot.jpg");
        var captureTime = new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Unspecified);
        var prefetched = new PrefetchedPhotoMetadata(
            CaptureWallTime: captureTime,
            CameraMake: "Sony",
            CameraModel: "ILCE-7CM2",
            ProtocolUniqueId: "ptp-umid-readonly-001",
            ProtocolRating: new PrefetchedRating(2));

        var ptpFileRef = new FakeProtocolFileRef(new LocalFileRef(backingPath), "PTP0001.JPG", prefetched);
        var ptpImage = new ImageFile(ptpFileRef);
        await ptpImage.LoadSortAndRatingAsync(CancellationToken.None, null, null);

        c.Equal("协议源内嵌快照来源标记为 Protocol",
            XmpRatingSource.Protocol,
            ptpImage.RatingSources.Single().Source);
        c.Equal("未入库时展示回退协议星级 2", 2, ptpImage.Rating);

        using var main = TestPlatform.CreateMainViewModel();
        var notices = new List<string>();
        main.RatingNotice += notices.Add;
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase;

        var rules = new[] { new PhotoFormatRule("jpg", "JPG", [".jpg"], true) };
        var group = PhotoGroupMap.Build([ptpImage], false, rules,
            enableRatingDatabase: true,
            ratingDatabaseWriteMode: RatingDatabaseWriteMode.FileAndDatabase).GroupFor(ptpImage)!;
        c.True("协议源识别为只读来源组", group.IsReadOnlySourceGroup);

        // 直接写 5 星（主屏设置 FileAndDatabase 但来源只读 -> 仅写库，不触碰只读源）。
        var outcome = await main.SetRatingWithResultAsync(ptpImage, 5);
        c.Equal("只读协议源写星级成功落库", RatingWriteOutcome.Applied, outcome);
        c.Equal("只读源写后展示优先取 Database 5 星", 5, ptpImage.Rating);
        c.True("只读源 Database(5) 与 Protocol(2) 不同不构成组级冲突", !ptpImage.HasRatingConflict);
        c.True("只读源写库触发非阻塞提示",
            notices.Any(n => n.Contains("仅写入星级数据库", StringComparison.Ordinal)));

        // 来源浮窗标签：相机 + DB 独立共存。
        main.ShowRatingSources(ptpImage);
        c.True("来源浮窗展示协议来源标签「相机」",
            main.RatingSources.Items.Any(i => i.Kind == "相机" && i.Status == "2星"));
        c.True("来源浮窗展示数据库来源标签「DB」",
            main.RatingSources.Items.Any(i => i.Kind == "DB" && i.Status == "5星"));
        main.RatingSources.Close();

        // FILTER-03：按展示星级 5 命中，不命中 Conflict。
        var eq5 = PhotoListProjection.Project([ptpImage], main.Settings, "Eq5");
        var conflict = PhotoListProjection.Project([ptpImage], main.Settings, "Conflict");
        c.Equal("只读源筛选 Eq5 命中", 1, eq5.Items.Count);
        c.Equal("只读源不命中冲突筛选", 0, conflict.Items.Count);
    }

    /// <summary>
    /// 实时切换写入方式与关闭开关：PhotoGroup 与列表投影即时同步，关闭时清除内存数据库快照。
    /// </summary>
    private static async Task CheckToggleOffClearsAndModeSwitchUpdatesAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "live-toggle");
        var rawPath = CopyFixture("Fixtures/raw/A7C01489.ARW", workDir, "live-toggle.ARW");

        // 预置磁盘 1 星、库 5 星。
        var initImg = new ImageFile(new LocalFileRef(rawPath));
        var initGroup = PhotoGroupMap.Build([initImg], false,
            [new PhotoFormatRule("raw", "RAW", [".arw"], true)]).GroupFor(initImg)!;
        await new RatingService().SetRatingAsync(initGroup, 1, safeMode: true);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(rawPath));
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(resolved.AssetId!, 5, RatingOriginKind.Manual);

        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
        await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
        main.FileVM.ThumbnailList.ApplyFilter();

        c.Equal("初始 FileAndDatabase 展示内嵌 1 星", 1, file.Rating);

        // 实时切换写入方式为 DatabaseOnly：ThumbnailList 自动重算分组，展示立刻变为 5 星。
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.DatabaseOnly;
        c.Equal("切换为 DatabaseOnly 后展示立刻变为 5 星", 5, file.Rating);

        // 实时关闭星级数据库：清除内存快照，恢复内嵌 1 星并消除冲突。
        main.Settings.EnableRatingDatabase = false;
        c.Equal("关闭数据库后恢复内嵌 1 星", 1, file.Rating);
        c.Equal("关闭数据库后内存 DatabaseRating 清空", null, file.DatabaseRating);
        c.True("关闭数据库后不再冲突", !file.HasRatingConflict);
    }

    /// <summary>
    /// 缺少可识别拍摄身份时，DatabaseOnly 不误写 0 星或孤儿记录，经既有失败通道报错。
    /// </summary>
    private static async Task CheckMissingIdentityDatabaseOnlyFailsCleanlyAsync(Checks c, string root)
    {
        var workDir = CreateSubDir(root, "missing-identity");
        var pngPath = Path.Combine(workDir, "no-exif.png");
        await File.WriteAllBytesAsync(pngPath, PlainPng);

        using var main = TestPlatform.CreateMainViewModel();
        var failures = new List<RatingWriteFailure>();
        main.RatingWriteFailedDetailed += failures.Add;
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.DatabaseOnly;

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        var file = main.FolderVM.AllFiles.Single();
        main.FileVM.ThumbnailList.ApplyFilter();

        var outcome = await main.SetRatingWithResultAsync(file, 4);
        c.Equal("缺身份在 DatabaseOnly 下返回 RolledBack", RatingWriteOutcome.RolledBack, outcome);
        c.Equal("缺身份触发详细失败通知", 1, failures.Count);
        c.Equal("缺身份不伪造 DatabaseRating", null, file.DatabaseRating);
    }

    private static string CreateSubDir(string root, string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyFixture(string fixture, string dir, string fileName)
    {
        var destination = Path.Combine(dir, fileName);
        File.Copy(fixture, destination, overwrite: true);
        return destination;
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) => Task.FromResult(func());
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
    }

    private sealed class FakeProtocolFileRef : IFileRef, IPrefetchedMetadataProvider
    {
        private readonly IFileRef _inner;
        private readonly PrefetchedPhotoMetadata _metadata;

        public FakeProtocolFileRef(IFileRef inner, string name, PrefetchedPhotoMetadata metadata)
        {
            _inner = inner;
            Name = name;
            _metadata = metadata;
            StorageId = StorageItemId.FromProvider("ptp-test", name);
            Capabilities = new StorageCapabilities
            {
                RandomAccessWrite = StorageCapability.Unsupported,
                AtomicReplace = StorageCapability.Unsupported,
                CreateChild = StorageCapability.Unsupported,
                Delete = StorageCapability.Unsupported,
            };
        }

        public string Name { get; }
        public Uri Path => _inner.Path;
        public StorageItemId StorageId { get; }
        public StorageCapabilities Capabilities { get; }
        public StorageProfile Profile => StorageProfile.RemoteProtocol;
        public string? TryGetLocalPath() => null;

        public PrefetchedPhotoMetadata? TryGetPrefetchedMetadata() => _metadata;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IFolderRef?>(null);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode,
            CancellationToken cancellationToken = default) =>
            throw StorageException.NotSeekable();

        public Task AtomicWriteAsync(
            Func<Stream, CancellationToken, Task> writeAsync,
            StorageRevision? expectedRevision = null,
            CancellationToken cancellationToken = default) =>
            throw new StorageException(StorageError.Unsupported, "只读协议源不支持写入");

        public Task DeleteAsync(CancellationToken cancellationToken = default) =>
            throw new StorageException(StorageError.Unsupported, "只读协议源不支持删除");
    }
}
