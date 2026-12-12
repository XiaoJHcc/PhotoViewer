using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Tools;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 星级同步引擎与工具页 ViewModel 的端到端契约自检：精准列写回、跨目录 L3 改名归并、
/// 无 XMP 包的安全 sidecar 新建/原位更新、三档冲突策略、行过滤、歧义/不可识别锁定、
/// 中途取消与主屏刷新接线。全部用例只操作 <c>root/rating-sync</c> 下的隔离副本。
/// </summary>
internal static class RatingSyncChecks
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("星级同步引擎与工具页 ViewModel");
        var dir = Path.Combine(root, "rating-sync");
        Directory.CreateDirectory(dir);
        UiDispatcher.Initialize(new InlineDispatcher());

        int startPassed = c.Passed;

        // 先跑不改动 library.db 资产的改名场景，再跑需要预置资产星级的场景，
        // 避免同一张真实 RAW 的既有身份别名干扰 L3 改名归并断言。
        await CheckRenamedCrossFolderAsync(c, dir);
        await CheckSidecarCreationAndSafeUpdateAsync(c, dir);
        await CheckConflictPoliciesAsync(c, dir);
        await CheckRowFiltersAsync(c, dir);
        await CheckAmbiguousAndUnidentifiableAsync(c, dir);
        await CheckPreciseColumnWriteAsync(c, dir);
        await CheckCancellationAsync(c, dir);
        await CheckViewModelIntegrationAsync(c, dir);
        await CheckExplicitRefreshInvalidatesIoCacheAsync(c, dir);

        Console.WriteLine();
        Console.WriteLine($"  星级同步新增 {c.Passed - startPassed} 项断言");
    }

    // ------------------------------------------------------------------ 场景 2：跨目录 L3 改名

    private static async Task CheckRenamedCrossFolderAsync(Checks c, string root)
    {
        c.Section("场景 2：跨目录 L3 改名匹配精准写回");
        var workDir = CreateSubDir(root, "renamed-cross-folder");
        var folderA = CreateSubDir(workDir, "A");
        var folderB = CreateSubDir(workDir, "B");

        var renamed = CopyFixture("Fixtures/raw/A7C01489.ARW", folderA, "西湖_001.ARW");
        var original = CopyFixture("Fixtures/raw/A7C01489.ARW", folderB, "A7C01489.ARW");
        await WriteEmbeddedAsync(renamed, 4);
        await WriteEmbeddedAsync(original, 2);
        c.Equal("目录 A 改名副本预置内嵌 4 星", 4, (await ReadEmbeddedAsync(renamed)).Value);
        c.Equal("目录 B 原名副本预置内嵌 2 星", 2, (await ReadEmbeddedAsync(original)).Value);

        var aRef = new LocalFolderRef(folderA);
        var bRef = new LocalFolderRef(folderB);
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([aRef, bRef]);
        var row = workspace.Rows.Single();
        c.Equal("跨目录同拍摄身份归并为单行", RatingSyncRowMatchKind.RenamedMatched, row.MatchKind);
        c.True("改名行展示双名对照", row.PrimaryName.Contains('↔'), row.PrimaryName);
        c.True("双名对照包含西湖_001",
            row.PrimaryName.Contains("西湖_001", StringComparison.OrdinalIgnoreCase), row.PrimaryName);
        c.True("双名对照包含 A7C01489",
            row.PrimaryName.Contains("A7C01489", StringComparison.OrdinalIgnoreCase), row.PrimaryName);

        var standardColumn = FindFormatColumn(workspace, aRef, "ARW");
        var targetColumn = FindFormatColumn(workspace, bRef, "ARW");
        var plan = BuildPlan(workspace, standardColumn, [targetColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
        var cellPlan = plan.GetCellPlan(row.RowId, targetColumn.Id);
        c.Equal("改名目标列规划为标准覆盖写入", RatingSyncCellActionKind.WriteEmbedded, cellPlan?.Action);
        c.Equal("改名目标列目标星级 4", 4, cellPlan?.TargetRating);

        var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.True("改名匹配同步未取消", !result.WasCanceled);
        c.Equal("改名匹配同步成功 1 项", 1, result.SucceededCount);
        c.Equal("目录 B 原名副本磁盘回读 4 星", 4, (await ReadEmbeddedAsync(original)).Value);
        c.Equal("目录 A 改名副本保持 4 星", 4, (await ReadEmbeddedAsync(renamed)).Value);
        c.True("改名匹配返回受影响文件", result.AffectedFileIds.Count > 0);
    }

    // ------------------------------------------------------------------ 场景 3：无 XMP 包 sidecar

    private static async Task CheckSidecarCreationAndSafeUpdateAsync(Checks c, string root)
    {
        c.Section("场景 3：无内嵌 XMP 包的 .xmp 新建与安全原位更新");
        var workDir = CreateSubDir(root, "sidecar-create-update");
        var tiff = Path.Combine(workDir, "no-xmp.tif");
        var source = await File.ReadAllBytesAsync("Fixtures/raw/A7C01495.ARW");
        var stripped = RemoveIfdTag(source, tag: 700);
        await File.WriteAllBytesAsync(tiff, stripped);
        var originalHash = await Sha256Async(tiff);

        var adapter = new TiffXmpContainerAdapter();
        c.True("剥离 tag 700 后不再有 canonical XMP 包",
            await adapter.ReadCanonicalPacketAsync(new LocalFileRef(tiff)) is null);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(tiff));
        c.True("剥离 XMP 包后仍保留有效拍摄身份",
            probe?.Identity.HasValidCaptureIdentity == true, "身份缺失");
        var resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
        c.True("无 XMP 包照片可入库", resolved.HasAsset);
        var assetId = resolved.AssetId!;

        var folder = new LocalFolderRef(workDir);
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        var visibleColumn = FindFormatColumn(workspace, folder, "TIF");

        // 1) 未允许新建 sidecar：规划为 UnsupportedNoXmpPacket，执行零写。
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 4, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        var row = workspace.Rows.Single();
        var standard = FindDatabaseColumn(workspace);
        var plan = BuildPlan(workspace, standard, [visibleColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
        var cellPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        c.Equal("未允许新建 sidecar 时规划为不支持", RatingSyncCellActionKind.UnsupportedNoXmpPacket, cellPlan?.Action);
        c.True("未允许新建 sidecar 时不可执行", cellPlan?.IsExecutable == false);
        var blocked = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("未允许新建 sidecar 时不执行任何写入", 0, blocked.SucceededCount);
        c.Bytes("未允许新建 sidecar 时原文件字节不变", stripped, await File.ReadAllBytesAsync(tiff));
        c.True("未允许新建 sidecar 时不生成 .xmp", !File.Exists(Path.Combine(workDir, "no-xmp.xmp")));

        // 2) 允许新建 + FillMissingOnly + 标准 0：不创建无意义的 0 星 .xmp。
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 0, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        plan = BuildPlan(workspace, standard, [visibleColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
        cellPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        c.True("标准 0 星时不创建 0 星 .xmp", cellPlan?.IsExecutable == false);
        c.Equal("标准 0 星规划为已同步", RatingSyncCellActionKind.AlreadySynced, cellPlan?.Action);
        var noop = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("标准 0 星不执行写入", 0, noop.SucceededCount);
        c.True("标准 0 星仍不生成 .xmp", !File.Exists(Path.Combine(workDir, "no-xmp.xmp")));
        c.Bytes("标准 0 星原文件字节不变", stripped, await File.ReadAllBytesAsync(tiff));

        // 3) 标准 4 星：预览 +XMP → ★4，原子新建最小 sidecar，原文件字节完全不变。
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 4, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        plan = BuildPlan(workspace, standard, [visibleColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
        cellPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        c.Equal("标准 4 星规划为新建 sidecar", RatingSyncCellActionKind.CreateSidecarFallback, cellPlan?.Action);
        c.True("标准 4 星预览含 +XMP", cellPlan?.PreviewBadge.Contains("+XMP", StringComparison.Ordinal) == true,
            cellPlan?.PreviewBadge ?? "缺失");
        c.True("标准 4 星预览含目标星级", cellPlan?.PreviewBadge.Contains("★4", StringComparison.Ordinal) == true,
            cellPlan?.PreviewBadge ?? "缺失");
        var created = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("新建 sidecar 成功 1 项", 1, created.SucceededCount);
        c.Equal("新建 sidecar 计数为 1", 1, created.CreatedSidecarCount);
        c.Equal("新建 sidecar 后原文件 SHA-256 不变", originalHash, await Sha256Async(tiff));

        var sidecarPath = Path.Combine(workDir, "no-xmp.xmp");
        c.True("同目录生成 <stem>.xmp", File.Exists(sidecarPath));
        var sidecarBytes = await File.ReadAllBytesAsync(sidecarPath);
        c.Bytes("新建 .xmp 为最小 canonical 包", MinimalXmpSidecarBuilder.BuildBytes(4), sidecarBytes);
        c.True("新建 .xmp 无 UTF-8 BOM",
            sidecarBytes.Length >= 3 && !(sidecarBytes[0] == 0xEF && sidecarBytes[1] == 0xBB && sidecarBytes[2] == 0xBF));
        c.True("新建 .xmp 为 LF 换行", Array.IndexOf(sidecarBytes, (byte)'\r') < 0);
        c.Equal("新建 .xmp 以 LF 结尾", (byte)'\n', sidecarBytes[^1]);
        try
        {
            StrictUtf8.GetString(sidecarBytes);
            c.Pass("新建 .xmp 为合法 UTF-8");
        }
        catch (Exception exception)
        {
            c.Fail("新建 .xmp 为合法 UTF-8", exception.Message);
        }
        c.Equal("新建 .xmp 回读 4 星", 4,
            XmpRatingReader.ReadPacket(sidecarBytes, XmpRatingSource.Sidecar).Value);

        // 4) 附加 dc:title 后标准 5 星覆盖：安全原位更新星级，额外元数据原样保留。
        const string title = "西湖晨雾";
        var titled = AddDcTitle(sidecarBytes, title);
        await File.WriteAllBytesAsync(sidecarPath, titled);
        c.True("原位更新前 .xmp 含 dc:title", Encoding.UTF8.GetString(titled).Contains(title, StringComparison.Ordinal));
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 5, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        plan = BuildPlan(workspace, standard, [visibleColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: true);
        cellPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        c.Equal("已有 .xmp 走安全原位更新", RatingSyncCellActionKind.UpdateExistingSidecarFallback, cellPlan?.Action);
        var updated = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("原位更新成功 1 项", 1, updated.SucceededCount);
        c.Equal("原位更新未新建 sidecar", 0, updated.CreatedSidecarCount);
        var updatedBytes = await File.ReadAllBytesAsync(sidecarPath);
        c.Equal("原位更新后 .xmp 回读 5 星", 5,
            XmpRatingReader.ReadPacket(updatedBytes, XmpRatingSource.Sidecar).Value);
        c.True("原位更新保留 dc:title",
            Encoding.UTF8.GetString(updatedBytes).Contains(title, StringComparison.Ordinal));
        c.Equal("原位更新后原文件 SHA-256 不变", originalHash, await Sha256Async(tiff));
    }

    // ------------------------------------------------------------------ 场景 4a：三档冲突策略

    private static async Task CheckConflictPoliciesAsync(Checks c, string root)
    {
        c.Section("场景 4：三档冲突策略");
        var baseDir = CreateSubDir(root, "conflict-policies");

        await AssertPolicyAsync(c, baseDir, "fill-missing-write", 5, 0,
            RatingSyncConflictPolicy.FillMissingOnly, RatingSyncCellActionKind.WriteEmbedded, expected: 5);
        await AssertPolicyAsync(c, baseDir, "fill-missing-skip", 5, 3,
            RatingSyncConflictPolicy.FillMissingOnly, RatingSyncCellActionKind.SkipConflict, expected: 3);
        await AssertPolicyAsync(c, baseDir, "overwrite-clear", 0, 3,
            RatingSyncConflictPolicy.OverwriteTarget, RatingSyncCellActionKind.WriteEmbedded, expected: 0);
        await AssertPolicyAsync(c, baseDir, "overwrite-nonzero", 2, 5,
            RatingSyncConflictPolicy.OverwriteTarget, RatingSyncCellActionKind.WriteEmbedded, expected: 2);
        await AssertPolicyAsync(c, baseDir, "keep-higher-write", 4, 2,
            RatingSyncConflictPolicy.KeepHigherRating, RatingSyncCellActionKind.WriteEmbedded, expected: 4);
        await AssertPolicyAsync(c, baseDir, "keep-higher-skip", 2, 5,
            RatingSyncConflictPolicy.KeepHigherRating, RatingSyncCellActionKind.SkipLowerOrEqual, expected: 5);
        await AssertMissingDatabaseTargetAsync(c, baseDir);
    }

    /// <summary>FillMissingOnly 对「目标缺失」的 DB 单元格写库，而不是按非零冲突跳过。</summary>
    private static async Task AssertMissingDatabaseTargetAsync(Checks c, string baseDir)
    {
        var (folderA, folderB, pathA, _) = await CreateTwoFolderHeicAsync(
            c, baseDir, "fill-missing-db", 5, 3, HeicTimeFor("fill-missing-db"), "540");
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
        var row = workspace.Rows.Single();
        var standard = FindFormatColumn(workspace, folderA, "HEIC");
        var database = FindDatabaseColumn(workspace);
        var plan = BuildPlan(workspace, standard, [database],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        var cellPlan = plan.GetCellPlan(row.RowId, database.Id);
        c.Equal("FillMissingOnly 目标缺失时规划写库", RatingSyncCellActionKind.WriteDatabase, cellPlan?.Action);
        c.Equal("FillMissingOnly 目标缺失时目标 5 星", 5, cellPlan?.TargetRating);
        var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("FillMissingOnly 目标缺失时写库成功 1 项", 1, result.SucceededCount);
        c.True("FillMissingOnly 目标缺失时标记数据库已修改", result.DatabaseModified);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(pathA));
        var match = await PhotoLibraryDatabase.FindAssetAsync(probe!.Value.Identity);
        var stored = match.Candidate is { } candidate
            ? await PhotoLibraryDatabase.GetRatingAsync(candidate.AssetId)
            : null;
        c.Equal("FillMissingOnly 目标缺失时 library.db 回读 5 星", 5, stored?.Value);
    }

    private static async Task AssertPolicyAsync(
        Checks c,
        string baseDir,
        string name,
        int standardRating,
        int targetRating,
        RatingSyncConflictPolicy policy,
        RatingSyncCellActionKind expectedAction,
        int expected)
    {
        var (folderA, folderB, _, pathB) = await CreateTwoFolderHeicAsync(
            c, baseDir, name, standardRating, targetRating, HeicTimeFor(name), "500");
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
        var row = workspace.Rows.Single();
        var standard = FindFormatColumn(workspace, folderA, "HEIC");
        var target = FindFormatColumn(workspace, folderB, "HEIC");
        var plan = BuildPlan(workspace, standard, [target], policy, allowCreateSidecar: false);
        var cellPlan = plan.GetCellPlan(row.RowId, target.Id);
        c.Equal($"{name} 规划动作", expectedAction, cellPlan?.Action);
        int plannedTarget = expectedAction == RatingSyncCellActionKind.WriteEmbedded
            ? expected
            : standardRating;
        c.Equal($"{name} 规划目标值", plannedTarget, cellPlan?.TargetRating);

        var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal($"{name} 磁盘回读", expected, (await ReadEmbeddedAsync(pathB)).Value);
        c.Equal($"{name} 成功项数", expectedAction == RatingSyncCellActionKind.WriteEmbedded ? 1 : 0,
            result.SucceededCount);
    }

    // ------------------------------------------------------------------ 场景 4b：行过滤口径

    private static async Task CheckRowFiltersAsync(Checks c, string root)
    {
        c.Section("场景 4：行过滤口径（差异 / 冲突 / 异常）");
        var baseDir = CreateSubDir(root, "row-filters");

        // 未入库 DB：标准列取 DB（无值）时不误判差异。
        var (fa, fb, _, _) = await CreateTwoFolderHeicAsync(
            c, baseDir, "unrecorded", 3, 3, HeicTimeFor("unrecorded"), "510");
        var ws = await RatingSyncWorkspaceBuilder.BuildAsync([fa, fb]);
        var row = ws.Rows.Single();
        var dbColumn = FindDatabaseColumn(ws);
        var aColumn = FindFormatColumn(ws, fa, "HEIC");
        var planDbStandard = BuildPlan(ws, dbColumn, [aColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        c.True("未入库 DB 不误判差异", !planDbStandard.MatchesFilter(row, RatingSyncRowFilter.DifferencesOnly));
        c.True("未入库 DB 不误判冲突", !planDbStandard.MatchesFilter(row, RatingSyncRowFilter.ConflictsOnly));

        // 同一行以目录内嵌为标准、DB 为目标：目标缺失构成可执行差异。
        var planFolderStandard = BuildPlan(ws, aColumn, [dbColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        c.Equal("缺失 DB 目标规划为写库", RatingSyncCellActionKind.WriteDatabase,
            planFolderStandard.GetCellPlan(row.RowId, dbColumn.Id)?.Action);
        c.True("缺失 DB 目标判为差异", planFolderStandard.MatchesFilter(row, RatingSyncRowFilter.DifferencesOnly));
        c.True("缺失 DB 目标不判为冲突", !planFolderStandard.MatchesFilter(row, RatingSyncRowFilter.ConflictsOnly));

        // DB 5 星 vs 目录 3 星：既有单元格差异与冲突。
        var (fa2, fb2, pathA2, _) = await CreateTwoFolderHeicAsync(
            c, baseDir, "existing-diff", 3, 3, HeicTimeFor("existing-diff"), "520");
        var probe2 = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(pathA2));
        var asset2 = await PhotoLibraryDatabase.ResolveAssetAsync(probe2!.Value.Identity);
        c.True("既有差异样例可入库", asset2.HasAsset);
        await PhotoLibraryDatabase.SetRatingAsync(asset2.AssetId!, 5, RatingOriginKind.Manual);
        var ws2 = await RatingSyncWorkspaceBuilder.BuildAsync([fa2, fb2]);
        row = ws2.Rows.Single();
        dbColumn = FindDatabaseColumn(ws2);
        aColumn = FindFormatColumn(ws2, fa2, "HEIC");
        var planConflict = BuildPlan(ws2, dbColumn, [aColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        c.Equal("既有非零不同值规划为冲突", RatingSyncCellActionKind.SkipConflict,
            planConflict.GetCellPlan(row.RowId, aColumn.Id)?.Action);
        c.True("既有单元格值差异判为差异", planConflict.MatchesFilter(row, RatingSyncRowFilter.DifferencesOnly));
        c.True("既有单元格值差异判为冲突", planConflict.MatchesFilter(row, RatingSyncRowFilter.ConflictsOnly));

        // DB -1（Rejected）vs 目录 3 星：拒绝态也进入冲突口径。
        await PhotoLibraryDatabase.SetRatingAsync(asset2.AssetId!, -1, RatingOriginKind.Manual);
        ws2 = await RatingSyncWorkspaceBuilder.BuildAsync([fa2, fb2]);
        row = ws2.Rows.Single();
        dbColumn = FindDatabaseColumn(ws2);
        aColumn = FindFormatColumn(ws2, fa2, "HEIC");
        planConflict = BuildPlan(ws2, dbColumn, [aColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        c.Equal("-1 拒绝态规划为冲突", RatingSyncCellActionKind.SkipConflict,
            planConflict.GetCellPlan(row.RowId, aColumn.Id)?.Action);
        c.True("-1 拒绝态进入冲突过滤", planConflict.MatchesFilter(row, RatingSyncRowFilter.ConflictsOnly));

        // 完全一致：既不是差异也不是冲突。
        var (fa3, fb3, pathA3, _) = await CreateTwoFolderHeicAsync(
            c, baseDir, "equal", 3, 3, HeicTimeFor("equal"), "530");
        var probe3 = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(pathA3));
        var asset3 = await PhotoLibraryDatabase.ResolveAssetAsync(probe3!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(asset3.AssetId!, 3, RatingOriginKind.Manual);
        var ws3 = await RatingSyncWorkspaceBuilder.BuildAsync([fa3, fb3]);
        row = ws3.Rows.Single();
        dbColumn = FindDatabaseColumn(ws3);
        aColumn = FindFormatColumn(ws3, fa3, "HEIC");
        var planEqual = BuildPlan(ws3, dbColumn, [aColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        c.Equal("标准与目标一致规划为已同步", RatingSyncCellActionKind.AlreadySynced,
            planEqual.GetCellPlan(row.RowId, aColumn.Id)?.Action);
        c.True("一致行不判为差异", !planEqual.MatchesFilter(row, RatingSyncRowFilter.DifferencesOnly));
        c.True("一致行不判为冲突", !planEqual.MatchesFilter(row, RatingSyncRowFilter.ConflictsOnly));
        c.True("一致行不判为异常", !planEqual.MatchesFilter(row, RatingSyncRowFilter.AnomaliesOnly));

        // 无 canonical XMP 包：异常口径命中；内嵌缺失相对 DB 值构成差异。
        var noXmpDir = CreateSubDir(baseDir, "no-xmp-anomaly");
        var noXmp = Path.Combine(noXmpDir, "filter-no-xmp.tif");
        await File.WriteAllBytesAsync(noXmp, RemoveIfdTag(
            await File.ReadAllBytesAsync("Fixtures/raw/A7C01495.ARW"), tag: 700));
        var noXmpFolder = new LocalFolderRef(noXmpDir);
        var noXmpWs = await RatingSyncWorkspaceBuilder.BuildAsync([noXmpFolder]);
        row = noXmpWs.Rows.Single();
        dbColumn = FindDatabaseColumn(noXmpWs);
        var noXmpColumn = FindFormatColumn(noXmpWs, noXmpFolder, "TIF");
        var noXmpPlan = BuildPlan(noXmpWs, dbColumn, [noXmpColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
        c.True("无 XMP 包单元格标记 NoEmbeddedXmpPacket", row.Cells[noXmpColumn.Id].NoEmbeddedXmpPacket);
        c.True("无 XMP 包行进入异常过滤",
            noXmpPlan.MatchesFilter(row, RatingSyncRowFilter.AnomaliesOnly));
        c.True("无 XMP 包缺失内嵌单元格判为差异",
            noXmpPlan.MatchesFilter(row, RatingSyncRowFilter.DifferencesOnly));
    }

    // ------------------------------------------------------------------ 场景 4c：歧义与不可识别

    private static async Task CheckAmbiguousAndUnidentifiableAsync(Checks c, string root)
    {
        c.Section("场景 4：歧义锁定与无拍摄时间隔离");
        var baseDir = CreateSubDir(root, "ambiguity-and-unidentifiable");

        // 同秒、无亚秒的两份 DB 候选共享别名；真实副本按该秒扫描时必须锁定为歧义。
        var ambiguousDir = CreateSubDir(baseDir, "ambiguous");
        var shotPath = Path.Combine(ambiguousDir, "shot.tif");
        var source = await File.ReadAllBytesAsync("Fixtures/raw/A7C01489.ARW");
        var noSubSec = RemoveIfdTags(source, 37520, 37521, 37522);
        await File.WriteAllBytesAsync(shotPath, noSubSec);
        await WriteEmbeddedAsync(shotPath, 4);
        var shotBytes = await File.ReadAllBytesAsync(shotPath);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(shotPath));
        c.True("歧义样例无亚秒", probe?.Identity.CaptureSubSec is null);
        c.True("歧义样例有拍摄墙钟", probe?.Identity.CaptureWallTime is not null);
        await SeedAmbiguousCandidatesAsync(probe!.Value.Identity.CaptureWallTime!.Value);
        var dbMatch = await PhotoLibraryDatabase.FindAssetAsync(probe.Value.Identity);
        c.Equal("同秒无亚秒多候选返回 Ambiguous", PhotoIdentityMatchKind.Ambiguous, dbMatch.Kind);

        var ambiguousFolder = new LocalFolderRef(ambiguousDir);
        var ambiguousWs = await RatingSyncWorkspaceBuilder.BuildAsync([ambiguousFolder]);
        var ambiguousRow = ambiguousWs.Rows.Single();
        c.Equal("歧义行锁定", RatingSyncRowMatchKind.Ambiguous, ambiguousRow.MatchKind);
        var ambiguousColumn = FindFormatColumn(ambiguousWs, ambiguousFolder, "TIF");
        var dbColumn = FindDatabaseColumn(ambiguousWs);
        var ambiguousPlan = BuildPlan(ambiguousWs, ambiguousColumn, [dbColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        var ambiguousCell = ambiguousPlan.GetCellPlan(ambiguousRow.RowId, dbColumn.Id);
        c.Equal("歧义行目标格规划为 SkipAmbiguous", RatingSyncCellActionKind.SkipAmbiguous, ambiguousCell?.Action);
        c.True("歧义行不可执行", ambiguousCell?.IsExecutable == false);
        c.True("歧义行进入异常过滤", ambiguousPlan.MatchesFilter(ambiguousRow, RatingSyncRowFilter.AnomaliesOnly));
        var ambiguousResult = await RatingSyncExecutor.ExecuteAsync(ambiguousPlan, safeMode: true);
        c.Equal("歧义锁定不执行任何写入", 0, ambiguousResult.SucceededCount);
        c.Bytes("歧义锁定不修改原文件", shotBytes, await File.ReadAllBytesAsync(shotPath));

        // 无 EXIF 拍摄时间的 JPEG 副本：不跨目录归并，写库明确 UnsupportedUnidentifiable。
        var unidentifiableDir = CreateSubDir(baseDir, "unidentifiable");
        var jpegA = CreateSubDir(unidentifiableDir, "A");
        var jpegB = CreateSubDir(unidentifiableDir, "B");
        var jpegPathA = CopyFixture("Fixtures/jpeg/color-srgb.jpg", jpegA, "color-srgb.jpg");
        var jpegPathB = CopyFixture("Fixtures/jpeg/color-srgb.jpg", jpegB, "color-srgb.jpg");
        var jpegProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(jpegPathA));
        c.True("JPEG 样例无拍摄墙钟", jpegProbe?.Identity.CaptureWallTime is null);
        c.True("JPEG 样例不可识别", jpegProbe?.Identity.HasValidCaptureIdentity == false);

        var jpegRefA = new LocalFolderRef(jpegA);
        var jpegRefB = new LocalFolderRef(jpegB);
        var jpegWs = await RatingSyncWorkspaceBuilder.BuildAsync([jpegRefA, jpegRefB]);
        c.Equal("无拍摄时间文件不跨目录归并", 2, jpegWs.Rows.Count);
        c.True("两份无拍摄时间行均为 Unidentifiable",
            jpegWs.Rows.All(item => item.MatchKind == RatingSyncRowMatchKind.Unidentifiable));
        c.True("两份无拍摄时间行不共享作用域单元格",
            jpegWs.Rows.All(item =>
                item.Cells.ContainsKey(jpegRefA.StorageId.Value + ":.jpg")
                ^ item.Cells.ContainsKey(jpegRefB.StorageId.Value + ":.jpg")));

        var jpegRowA = jpegWs.Rows.Single(item =>
            item.Cells.ContainsKey(jpegRefA.StorageId.Value + ":.jpg"));
        var jpegColumnA = FindFormatColumn(jpegWs, jpegRefA, "JPG");
        var jpegDbColumn = FindDatabaseColumn(jpegWs);
        var jpegPlan = BuildPlan(jpegWs, jpegColumnA, [jpegDbColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
        var jpegCell = jpegPlan.GetCellPlan(jpegRowA.RowId, jpegDbColumn.Id);
        c.Equal("无拍摄时间写库报告 UnsupportedUnidentifiable",
            RatingSyncCellActionKind.UnsupportedUnidentifiable, jpegCell?.Action);
        c.True("无拍摄时间行进入异常过滤",
            jpegPlan.MatchesFilter(jpegRowA, RatingSyncRowFilter.AnomaliesOnly));
        c.Equal("无拍摄时间样例内嵌评分仍为 3", 3, (await ReadEmbeddedAsync(jpegPathB)).Value);
    }

    // ------------------------------------------------------------------ 场景 1：精准列写回

    private static async Task CheckPreciseColumnWriteAsync(Checks c, string root)
    {
        c.Section("场景 1：精准列写回，未勾选 XMP 列字节零修改");
        var workDir = CreateSubDir(root, "precise-column");
        var arwPath = CopyFixture("Fixtures/raw/A7C01489.ARW", workDir, "A7C01489.ARW");
        var heicPath = Path.Combine(workDir, "color-srgb.heic");
        await CreateIdentifiableHeicAsync(
            c, "Fixtures/heif/color-srgb.heic", heicPath, HeicTimeFor("precise"), "610");

        var sidecarPath = Path.Combine(workDir, "A7C01489.xmp");
        await File.WriteAllBytesAsync(sidecarPath, AddDcTitle(MinimalXmpSidecarBuilder.BuildBytes(1), "场景一侧车"));
        var sidecarBefore = await File.ReadAllBytesAsync(sidecarPath);
        var sidecarHash = Convert.ToHexString(SHA256.HashData(sidecarBefore));
        c.Equal("预置 .xmp 原星级 1", 1,
            XmpRatingReader.ReadPacket(sidecarBefore, XmpRatingSource.Sidecar).Value);

        var arwProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(arwPath));
        var heicProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(heicPath));
        c.True("ARW 资产具备有效身份", arwProbe?.Identity.HasValidCaptureIdentity == true);
        c.True("HEIC 资产具备有效身份", heicProbe?.Identity.HasValidCaptureIdentity == true);
        var arwAsset = await PhotoLibraryDatabase.ResolveAssetAsync(arwProbe!.Value.Identity);
        var heicAsset = await PhotoLibraryDatabase.ResolveAssetAsync(heicProbe!.Value.Identity);
        c.True("ARW 资产入库", arwAsset.HasAsset);
        c.True("HEIC 资产入库", heicAsset.HasAsset);
        await PhotoLibraryDatabase.SetRatingAsync(arwAsset.AssetId!, 5, RatingOriginKind.Manual);
        await PhotoLibraryDatabase.SetRatingAsync(heicAsset.AssetId!, 5, RatingOriginKind.Manual);

        var folder = new LocalFolderRef(workDir);
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        c.Equal("ARW 与 HEIC 为两个逻辑行", 2, workspace.Rows.Count);
        var arwColumn = FindFormatColumn(workspace, folder, "ARW");
        var heicColumn = FindFormatColumn(workspace, folder, "HEIC");
        var xmpColumn = workspace.AllColumns.Single(column => column.Kind == RatingSyncColumnKind.SidecarXmp);
        c.True("XMP 列因已存在 sidecar 可见", workspace.GetVisibleColumns(false)
            .Any(column => column.Id == xmpColumn.Id));
        c.True("ARW 与 HEIC 列可写", arwColumn.IsWritable && heicColumn.IsWritable);

        var plan = BuildPlan(workspace, FindDatabaseColumn(workspace), [arwColumn, heicColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
        c.True("未勾选 XMP 列不产生该列计划",
            plan.PlannedCells.Keys.All(key => key.ColumnId != xmpColumn.Id));
        c.True("未勾选 XMP 列不在目标集合", !plan.Options.TargetColumnIds.Contains(xmpColumn.Id));
        c.True("ARW 与 HEIC 目标均规划为写入",
            workspace.Rows.All(row =>
                plan.GetCellPlan(row.RowId, row.Cells.ContainsKey(arwColumn.Id) ? arwColumn.Id : heicColumn.Id)
                    is { Action: RatingSyncCellActionKind.WriteEmbedded }));

        var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.True("精准列同步未取消", !result.WasCanceled);
        c.Equal("精准列同步成功 2 项", 2, result.SucceededCount);
        c.Equal("ARW 磁盘回读 5 星", 5, (await ReadEmbeddedAsync(arwPath)).Value);
        c.Equal("HEIC 磁盘回读 5 星", 5, (await ReadEmbeddedAsync(heicPath)).Value);
        c.Equal("未勾选 .xmp 的 SHA-256 完全一致", sidecarHash, await Sha256Async(sidecarPath));
        c.Bytes("未勾选 .xmp 的字节完全一致", sidecarBefore, await File.ReadAllBytesAsync(sidecarPath));

        var logs = await PhotoLibraryDatabase.GetSyncLogByBatchAsync(result.BatchId);
        c.Equal("批次审计记录覆盖两个目标", 2, logs.Count);
        c.True("审计记录包含 ARW 目标标签", logs.Any(log => log.TargetLabel.Contains("ARW", StringComparison.Ordinal)));
        c.True("审计记录包含 HEIC 目标标签", logs.Any(log => log.TargetLabel.Contains("HEIC", StringComparison.Ordinal)));
        c.True("审计记录批次号一致", logs.All(log => log.BatchId == result.BatchId));
    }

    // ------------------------------------------------------------------ 场景 5：中途取消

    private static async Task CheckCancellationAsync(Checks c, string root)
    {
        c.Section("场景 5：执行前取消的零修改安全");
        var baseDir = CreateSubDir(root, "cancellation");
        var (folderA, folderB, _, pathB) = await CreateTwoFolderHeicAsync(
            c, baseDir, "cancel", 5, 0, HeicTimeFor("cancel"), "700");
        var before = await File.ReadAllBytesAsync(pathB);
        var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
        var row = workspace.Rows.Single();
        var standard = FindFormatColumn(workspace, folderA, "HEIC");
        var target = FindFormatColumn(workspace, folderB, "HEIC");
        var plan = BuildPlan(workspace, standard, [target],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
        c.Equal("取消用例存在可执行项", 1, plan.Summary.TotalExecutableCount);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true, progress: null, canceled.Token);
        c.True("预取消执行标记 WasCanceled", result.WasCanceled);
        c.Equal("预取消执行取消项数等于总数", plan.Summary.TotalExecutableCount, result.CanceledCount);
        c.Equal("预取消执行无成功项", 0, result.SucceededCount);
        c.Equal("预取消执行无失败项", 0, result.FailedCount);
        c.True("预取消执行全部项标记取消", result.Outcomes.All(outcome => outcome.Canceled));
        c.Bytes("预取消执行磁盘零修改", before, await File.ReadAllBytesAsync(pathB));
        c.True("预取消执行不生成 .xmp", !File.Exists(Path.Combine(baseDir, "cancel", "B", "color-srgb.xmp")));
        c.True("预取消执行不报告受影响文件", result.AffectedFileIds.Count == 0);
    }

    // ------------------------------------------------------------------ 场景 6：ViewModel 集成

    private static async Task CheckViewModelIntegrationAsync(Checks c, string root)
    {
        c.Section("场景 6：RatingSyncViewModel + 主屏刷新");
        // 产品开放策略默认关闭；该场景显式覆盖以验证底层 library.db 集成仍可测。
        using var exposure = FeatureExposurePolicy.OverrideRatingDatabaseExposureForTest(true);
        var workDir = CreateSubDir(root, "viewmodel-integration");
        var arwPath = CopyFixture("Fixtures/raw/A7C01489.ARW", workDir, "A7C01489.ARW");
        var arwBPath = CopyFixture("Fixtures/raw/A7C01495.ARW", workDir, "A7C01495.ARW");
        await WriteEmbeddedAsync(arwPath, 0);
        await WriteEmbeddedAsync(arwBPath, 1);

        var arwProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(arwPath));
        var arwBProbe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(arwBPath));
        var arwAsset = await PhotoLibraryDatabase.ResolveAssetAsync(arwProbe!.Value.Identity);
        var arwBAsset = await PhotoLibraryDatabase.ResolveAssetAsync(arwBProbe!.Value.Identity);
        await PhotoLibraryDatabase.SetRatingAsync(arwAsset.AssetId!, 5, RatingOriginKind.Manual);
        await PhotoLibraryDatabase.SetRatingAsync(arwBAsset.AssetId!, 4, RatingOriginKind.Manual);

        using var main = TestPlatform.CreateMainViewModel();
        main.Settings.EnableRatingDatabase = true;
        main.Settings.RatingDatabaseWriteMode = RatingDatabaseWriteMode.FileAndDatabase;
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(workDir));
        c.Equal("主屏载入两张 ARW", 2, main.FolderVM.AllFiles.Count);

        foreach (var file in main.FolderVM.AllFiles)
        {
            await file.LoadSortAndRatingAsync(CancellationToken.None, null, null);
            await main.EnsureDatabaseRatingAsync(file, CancellationToken.None, notify: true);
        }

        main.FileVM.ThumbnailList.ApplyFilter();
        var first = main.FolderVM.AllFiles.Single(file => file.Name == "A7C01489.ARW");
        var second = main.FolderVM.AllFiles.Single(file => file.Name == "A7C01495.ARW");
        main.CurrentFile = first;
        c.Equal("初始主屏展示内嵌 0 星", 0, first.Rating);
        c.Equal("初始主屏读取 DB 5 星", 5, first.DatabaseRating?.Value);
        c.True("初始主屏标记冲突", first.HasRatingConflict);

        using var ratingSync = new RatingSyncViewModel(main);
        _ = ratingSync.EnsureInitializedAsync();
        var scanned = await WaitUntilAsync(
            () => ratingSync.Workspace != null && !ratingSync.IsScanning,
            TimeSpan.FromSeconds(30));
        c.True("星级同步首次扫描完成", scanned, "扫描超时");
        var workspaceBefore = ratingSync.Workspace;
        c.True("默认带入主屏当前目录",
            ratingSync.Scopes.Any(scope => scope.Kind == RatingSyncScopeKind.Folder
                && scope.IsCurrentMainFolder
                && scope.Folder?.StorageId == main.FolderVM.CurrentFolder?.StorageId),
            string.Join(", ", ratingSync.Scopes.Select(scope => scope.DisambiguatedName)));
        c.Equal("DB 始终为第一作用域", RatingSyncScopeKind.Database, ratingSync.Scopes[0].Kind);

        // 主屏切图：同步工作区与目录作用域不重置。
        main.CurrentFile = second;
        c.True("切图后工作区未重置", ReferenceEquals(workspaceBefore, ratingSync.Workspace));
        c.True("切图后目录作用域未重置",
            ratingSync.Scopes.Any(scope => scope.Kind == RatingSyncScopeKind.Folder && scope.IsCurrentMainFolder));

        // 选择 DB 为标准列、勾选当前目录 ARW 列并执行。
        ratingSync.SelectStandardColumn(RatingSyncScope.DatabaseColumnId);
        var arwColumn = ratingSync.VisibleColumns.Single(column =>
            column.ScopeId == main.FolderVM.CurrentFolder!.StorageId.Value && column.FormatTag == "ARW");
        ratingSync.SetTargetColumn(arwColumn.Id, true);
        c.True("勾选 ARW 目标列后计划可执行", ratingSync.CanExecute,
            ratingSync.SummaryText);
        var planRow = ratingSync.Workspace!.Rows.Single(row =>
            row.PrimaryName.Contains("A7C01489", StringComparison.OrdinalIgnoreCase));
        c.Equal("执行前 ARW 目标规划为写入", RatingSyncCellActionKind.WriteEmbedded,
            ratingSync.Plan!.GetCellPlan(planRow.RowId, arwColumn.Id)?.Action);

        await ratingSync.ExecuteAsync();
        c.True("执行结果文本报告成功", ratingSync.LastResultText?.Contains("已完成", StringComparison.Ordinal) == true,
            ratingSync.LastResultText ?? "缺失");
        c.Equal("主屏对应 ImageFile 星级立即变为 5", 5, first.Rating);
        c.True("主屏 RatingSources 含内嵌 5 星",
            first.RatingSources.Any(source => source.Source == XmpRatingSource.Embedded && source.Value == 5));
        c.Equal("主屏 DatabaseRating 保持 5 星", 5, first.DatabaseRating?.Value);
        c.True("主屏冲突标记立即解除", !first.HasRatingConflict);
        c.Equal("未勾选文件保持内嵌 1 星", 1, second.Rating);
        c.True("未勾选文件仍与 DB 4 星冲突", second.HasRatingConflict);

        var rescanned = await WaitUntilAsync(
            () => !ratingSync.IsScanning
                && ratingSync.Workspace != null
                && !ReferenceEquals(ratingSync.Workspace, workspaceBefore),
            TimeSpan.FromSeconds(30));
        c.True("同步后工作区完成重扫", rescanned, "重扫超时");
        c.Equal("同步后 ARW 目标进入已同步态", RatingSyncCellActionKind.AlreadySynced,
            ratingSync.Plan!.GetCellPlan(planRow.RowId, arwColumn.Id)?.Action);
        c.Equal("同步后计划无待写项", 0, ratingSync.Plan.Summary.TotalExecutableCount);
    }

    // ------------------------------------------------------------------ 场景公共辅助

    private static RatingSyncPlan BuildPlan(
        RatingSyncWorkspace workspace,
        RatingSyncColumn standard,
        IReadOnlyList<RatingSyncColumn> targets,
        RatingSyncConflictPolicy policy,
        bool allowCreateSidecar) =>
        RatingSyncPlanner.BuildPlan(workspace, new RatingSyncPlanOptions(
            standard.Id,
            new HashSet<string>(targets.Select(column => column.Id), StringComparer.Ordinal),
            policy,
            allowCreateSidecar));

    private static RatingSyncColumn FindDatabaseColumn(RatingSyncWorkspace workspace) =>
        workspace.AllColumns.Single(column => column.Id == RatingSyncScope.DatabaseColumnId);

    private static RatingSyncColumn FindFormatColumn(
        RatingSyncWorkspace workspace,
        IFolderRef folder,
        string formatTag) =>
        workspace.AllColumns.Single(column =>
            column.ScopeId == folder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.EmbeddedFormat
            && string.Equals(column.FormatTag, formatTag, StringComparison.OrdinalIgnoreCase));

    private static async Task<(IFolderRef FolderA, IFolderRef FolderB, string PathA, string PathB)> CreateTwoFolderHeicAsync(
        Checks c,
        string baseDir,
        string name,
        int ratingA,
        int ratingB,
        DateTime wallTime,
        string subSec)
    {
        var caseDir = CreateSubDir(baseDir, name);
        var dirA = CreateSubDir(caseDir, "A");
        var dirB = CreateSubDir(caseDir, "B");
        var pathA = Path.Combine(dirA, "color-srgb.heic");
        var pathB = Path.Combine(dirB, "color-srgb.heic");
        await CreateIdentifiableHeicAsync(
            c, "Fixtures/heif/color-srgb.heic", pathA, wallTime, subSec);
        await CreateIdentifiableHeicAsync(
            c, "Fixtures/heif/color-srgb.heic", pathB, wallTime, subSec);
        await WriteEmbeddedAsync(pathA, ratingA);
        await WriteEmbeddedAsync(pathB, ratingB);
        return (new LocalFolderRef(dirA), new LocalFolderRef(dirB), pathA, pathB);
    }

    private static int _heicTimeSequence;

    private static DateTime HeicTimeFor(string seed)
    {
        // 每个场景用不同的拍摄秒，避免共享 library.db 时被其它场景的资产命中。
        int sequence = Interlocked.Increment(ref _heicTimeSequence);
        return new DateTime(2027, 1, 1, 3, sequence / 60, sequence % 60, DateTimeKind.Unspecified);
    }

    private static async Task<XmpRatingSnapshot> ReadEmbeddedAsync(string path)
    {
        var store = XmpRatingStoreFactory.Create(new LocalFileRef(path));
        return await store.ReadAsync();
    }

    private static async Task WriteEmbeddedAsync(string path, int rating)
    {
        var store = XmpRatingStoreFactory.Create(new LocalFileRef(path));
        var receipt = await store.WriteAsync(rating, safeMode: true);
        if (receipt.Failure != null)
            throw new InvalidOperationException("预置内嵌星级失败：" + receipt.Failure);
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

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(20).ConfigureAwait(false);
        }

        return true;
    }

    // ------------------------------------------------------------------ 无 XMP 包副本

    /// <summary>从 TIFF IFD0 删除一个标签，保留其余数据偏移与文件长度。</summary>
    private static byte[] RemoveIfdTag(byte[] source, ushort tag)
    {
        var copy = (byte[])source.Clone();
        int ifd0 = (int)ReadTiffU32(copy, 4);
        RemoveIfdEntry(copy, ifd0, tag);
        return copy;
    }

    /// <summary>从 TIFF 的 Exif 子 IFD 删除指定标签（如亚秒），保留 IFD0 与 XMP。</summary>
    private static byte[] RemoveIfdTags(byte[] source, params ushort[] tags)
    {
        var copy = (byte[])source.Clone();
        int ifd0 = (int)ReadTiffU32(copy, 4);
        int exifIfd = FindTiffEntryValue(copy, ifd0, 34665);
        if (exifIfd <= 0) throw new InvalidOperationException("ARW 缺少 Exif 子 IFD");
        foreach (ushort tag in tags) RemoveIfdEntry(copy, exifIfd, tag);
        return copy;
    }

    private static int FindTiffEntryValue(byte[] source, int ifdOffset, ushort tag)
    {
        int count = ReadTiffU16(source, ifdOffset);
        for (int index = 0; index < count; index++)
        {
            int entry = ifdOffset + 2 + index * 12;
            if (ReadTiffU16(source, entry) == tag) return (int)ReadTiffU32(source, entry + 8);
        }

        return 0;
    }

    private static void RemoveIfdEntry(byte[] source, int ifdOffset, ushort tag)
    {
        int count = ReadTiffU16(source, ifdOffset);
        int index = -1;
        for (int i = 0; i < count; i++)
        {
            if (ReadTiffU16(source, ifdOffset + 2 + i * 12) == tag)
            {
                index = i;
                break;
            }
        }

        if (index < 0) return;

        int entriesStart = ifdOffset + 2;
        int entryPos = entriesStart + index * 12;
        int oldNextPos = entriesStart + count * 12;
        uint next = ReadTiffU32(source, oldNextPos);
        Buffer.BlockCopy(source, entryPos + 12, source, entryPos, (count - index - 1) * 12);
        WriteTiffU16(source, ifdOffset, (ushort)(count - 1));
        int newNextPos = oldNextPos - 12;
        WriteTiffU32(source, newNextPos, next);
        Array.Clear(source, newNextPos + 4, 12);
    }

    private static ushort ReadTiffU16(byte[] source, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(offset));

    private static uint ReadTiffU32(byte[] source, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(offset));

    private static void WriteTiffU16(byte[] source, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(source.AsSpan(offset), value);

    private static void WriteTiffU32(byte[] source, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(source.AsSpan(offset), value);

    // ------------------------------------------------------------------ 可识别 HEIC 副本

    /// <summary>
    /// 真实 HEIC 夹具本身没有 EXIF 拍摄身份；在真实容器内注入最小 Exif item，
    /// 才能让「HEIC 目标列」参与身份归并与库星级对照。图像与 XMP 项保持原字节。
    /// </summary>
    private static async Task CreateIdentifiableHeicAsync(
        Checks c,
        string fixture,
        string destination,
        DateTime wallTime,
        string subSec)
    {
        var original = await File.ReadAllBytesAsync(fixture);
        var tiff = BuildExifTiff(wallTime, subSec);
        var rebuilt = InjectExifItem(original, tiff);
        await File.WriteAllBytesAsync(destination, rebuilt);

        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(destination));
        c.True($"HEIC 注入身份后仍可识别（{Path.GetFileName(destination)}）",
            probe?.Identity.HasValidCaptureIdentity == true, "身份缺失");
        c.Equal($"HEIC 注入墙钟一致（{Path.GetFileName(destination)}）",
            wallTime, probe?.Identity.CaptureWallTime);
        c.Equal($"HEIC 注入亚秒一致（{Path.GetFileName(destination)}）",
            subSec, probe?.Identity.CaptureSubSec);
        c.Equal($"HEIC 原内嵌 3 星保留（{Path.GetFileName(destination)}）",
            3, probe?.Embedded.Value);
    }

    private static byte[] BuildExifTiff(DateTime wallTime, string subSec)
    {
        var ifd0 = new List<IfdEntry>
        {
            new(271, 2, "SONY"),
            new(272, 2, "ILCE-7CM2"),
            new(34665, 4, 0u),
        };
        var exif = new List<IfdEntry>
        {
            new(33434, 5, new Rational(1, 400)),
            new(33437, 5, new Rational(28, 10)),
            new(34855, 3, (object)(ushort)3200),
            new(36867, 2, wallTime.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture)),
            new(36880, 2, "+08:00"),
            new(37386, 5, new Rational(350, 10)),
            new(37521, 2, subSec),
            new(40962, 4, 1200u),
            new(40963, 4, 800u),
        };

        var (table0, data0, dataOffset0) = BuildIfd(ifd0, dataStart: 8);
        int exifOffset = dataOffset0 + data0.Length;
        ifd0[2] = new IfdEntry(34665, 4, (uint)exifOffset);
        (table0, data0, dataOffset0) = BuildIfd(ifd0, dataStart: 8);
        exifOffset = dataOffset0 + data0.Length;
        var (tableExif, dataExif, _) = BuildIfd(exif, exifOffset);

        var result = new byte[8 + table0.Length + data0.Length + tableExif.Length + dataExif.Length];
        result[0] = (byte)'I';
        result[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), 8);
        int offset = 8;
        table0.CopyTo(result, offset);
        offset += table0.Length;
        data0.CopyTo(result, offset);
        offset += data0.Length;
        tableExif.CopyTo(result, offset);
        offset += tableExif.Length;
        dataExif.CopyTo(result, offset);
        return result;
    }

    private static (byte[] Table, byte[] Data, int DataOffset) BuildIfd(
        IReadOnlyList<IfdEntry> entries,
        int dataStart)
    {
        int dataOffset = dataStart + 2 + entries.Count * 12 + 4;
        var table = new byte[2 + entries.Count * 12 + 4];
        var data = new List<byte>();
        BinaryPrimitives.WriteUInt16LittleEndian(table, (ushort)entries.Count);

        for (int index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            int at = 2 + index * 12;
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at), entry.Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at + 2), entry.Type);

            switch (entry.Type)
            {
                case 2:
                {
                    var text = Encoding.ASCII.GetBytes((string)entry.Value);
                    var bytes = new byte[text.Length + 1];
                    text.CopyTo(bytes, 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 4), (uint)bytes.Length);
                    if (bytes.Length <= 4)
                    {
                        // TIFF 规范：值不超过 4 字节必须左对齐内联在值字段，不能写成偏移。
                        bytes.CopyTo(table.AsSpan(at + 8));
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(
                            table.AsSpan(at + 8), (uint)(dataOffset + data.Count));
                        data.AddRange(bytes);
                        if (data.Count % 2 != 0) data.Add(0);
                    }

                    break;
                }
                case 3:
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 4), 1);
                    BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(at + 8), (ushort)entry.Value);
                    break;
                }
                case 4:
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 4), 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 8), (uint)entry.Value);
                    break;
                }
                case 5:
                {
                    var rational = (Rational)entry.Value;
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 4), 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(at + 8), (uint)(dataOffset + data.Count));
                    data.AddRange(BitConverter.GetBytes(rational.Numerator));
                    data.AddRange(BitConverter.GetBytes(rational.Denominator));
                    break;
                }
                default:
                    throw new InvalidOperationException("不支持的 EXIF 类型 " + entry.Type);
            }
        }

        var dataBytes = data.ToArray();
        return (table, dataBytes, dataOffset);
    }

    /// <summary>
    /// 在真实 HEIC 的 meta 中追加 Exif item：iinf 增加 infe、iref 增加 cdsc、
    /// iloc 增加一个文件偏移 extent，并把原 mdat 载荷整体后移。
    /// </summary>
    private static byte[] InjectExifItem(byte[] original, byte[] tiff)
    {
        var boxes = ReadTopLevelBoxes(original);
        if (boxes.Count != 3) throw new InvalidOperationException("HEIC 顶层盒结构超出预期");
        var ftyp = boxes.Single(box => box.Type == "ftyp");
        var metaBox = boxes.Single(box => box.Type == "meta");
        var mdatBox = boxes.Single(box => box.Type == "mdat");

        var ftypBytes = original.AsSpan(ftyp.Offset, ftyp.Size).ToArray();
        var metaPayload = original.AsSpan(metaBox.Offset + 8, metaBox.Size - 8).ToArray();
        var mdatPayload = original.AsSpan(mdatBox.Offset + mdatBox.HeaderSize, mdatBox.Size - mdatBox.HeaderSize).ToArray();
        var exifPayload = new byte[4 + tiff.Length];
        BinaryPrimitives.WriteUInt32BigEndian(exifPayload, 0);
        tiff.CopyTo(exifPayload, 4);

        int primaryItem = ReadPrimaryItem(metaPayload);
        var children = ReadMetaChildren(metaPayload);
        int oldPayloadStart = mdatBox.Offset + mdatBox.HeaderSize;

        var newIinf = AppendIinfExifItem(children.Single(child => child.Type == "iinf").Payload);
        var newIref = AppendIrefExifReference(children.Single(child => child.Type == "iref").Payload, primaryItem);
        int oldIlocSize = children.Single(child => child.Type == "iloc").Payload.Length;
        int estimatedMetaPayloadSize = 4 + children.Count * 8 + children.Sum(child =>
            child.Type switch
            {
                "iinf" => newIinf.Length,
                "iref" => newIref.Length,
                "iloc" => oldIlocSize + 16,
                _ => child.Payload.Length,
            });
        int estimatedMetaSize = 8 + estimatedMetaPayloadSize;
        int newPayloadStart = ftypBytes.Length + estimatedMetaSize + 8;
        int shift = newPayloadStart - oldPayloadStart;
        int exifOffset = newPayloadStart + mdatPayload.Length;
        var newIloc = AppendIlocExifItem(
            children.Single(child => child.Type == "iloc").Payload, shift, exifOffset, exifPayload.Length);
        if (newIloc.Length != oldIlocSize + 16)
            throw new InvalidOperationException("HEIC iloc 追加项长度异常");

        var metaBuilder = new List<byte>(estimatedMetaSize);
        metaBuilder.AddRange(metaPayload.AsSpan(0, 4)); // version + flags
        foreach (var child in children)
        {
            var payload = child.Type switch
            {
                "iinf" => newIinf,
                "iref" => newIref,
                "iloc" => newIloc,
                _ => child.Payload,
            };
            metaBuilder.AddRange(Box(child.Type, payload));
        }

        if (metaBuilder.Count != estimatedMetaPayloadSize)
            throw new InvalidOperationException(
                $"HEIC meta 重建长度不一致：期望 {estimatedMetaPayloadSize}，实际 {metaBuilder.Count}；"
                + string.Join(",", children.Select(child => child.Type + "=" + child.Payload.Length))
                + $"；newIinf={newIinf.Length},newIref={newIref.Length},newIloc={newIloc.Length}");

        var newMdatPayload = new byte[mdatPayload.Length + exifPayload.Length];
        mdatPayload.CopyTo(newMdatPayload, 0);
        exifPayload.CopyTo(newMdatPayload, mdatPayload.Length);

        var result = new List<byte>(ftypBytes.Length + metaBuilder.Count + 8 + newMdatPayload.Length);
        result.AddRange(ftypBytes);
        result.AddRange(Box("meta", metaBuilder.ToArray()));
        result.AddRange(Box("mdat", newMdatPayload));
        return result.ToArray();
    }

    private static int ReadPrimaryItem(byte[] metaPayload)
    {
        var box = ReadMetaChildren(metaPayload).Single(child => child.Type == "pitm");
        return BinaryPrimitives.ReadUInt16BigEndian(box.Payload.AsSpan(4));
    }

    private static List<(string Type, byte[] Payload)> ReadMetaChildren(byte[] metaPayload)
    {
        var children = new List<(string Type, byte[] Payload)>();
        int offset = 4;
        while (offset + 8 <= metaPayload.Length)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(metaPayload.AsSpan(offset));
            string type = Encoding.ASCII.GetString(metaPayload, offset + 4, 4);
            if (size < 8 || offset + size > metaPayload.Length)
                throw new InvalidOperationException("HEIC meta 子盒长度异常");
            children.Add((type, metaPayload.AsSpan(offset + 8, size - 8).ToArray()));
            offset += size;
        }

        return children;
    }

    private static byte[] AppendIinfExifItem(byte[] iinf)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(iinf.AsSpan(4));
        var infe = Box("infe", BuildInfePayload(itemId: 9, itemType: "Exif"));
        var result = new byte[iinf.Length + infe.Length];
        iinf.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)(count + 1));
        infe.CopyTo(result, iinf.Length);
        return result;
    }

    private static byte[] BuildInfePayload(ushort itemId, string itemType)
    {
        var payload = new byte[4 + 2 + 2 + 4 + 1];
        BinaryPrimitives.WriteUInt32BigEndian(payload, 0x02000001);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), itemId);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(6), 0);
        Encoding.ASCII.GetBytes(itemType).CopyTo(payload, 8);
        return payload;
    }

    private static byte[] AppendIrefExifReference(byte[] iref, int primaryItem)
    {
        var cdsc = Box("cdsc", BuildReferencePayload(fromItem: 9, primaryItem));
        var result = new byte[iref.Length + cdsc.Length];
        iref.CopyTo(result, 0);
        cdsc.CopyTo(result, iref.Length);
        return result;
    }

    private static byte[] BuildReferencePayload(ushort fromItem, int toItem)
    {
        var payload = new byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(payload, fromItem);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), (ushort)toItem);
        return payload;
    }

    private static byte[] AppendIlocExifItem(byte[] iloc, int shift, int exifOffset, int exifLength)
    {
        int version = iloc[0];
        if (version is not (0 or 1 or 2))
            throw new InvalidOperationException("HEIC iloc 版本超出预期");
        int offsetSize = iloc[4] >> 4;
        int lengthSize = iloc[4] & 0x0F;
        int baseSize = iloc[5] >> 4;
        int indexSize = version is 1 or 2 ? iloc[5] & 0x0F : 0;
        if (offsetSize != 4 || lengthSize != 4 || baseSize != 0 || indexSize != 0)
            throw new InvalidOperationException("HEIC iloc 尺寸字段超出预期");

        int count = BinaryPrimitives.ReadUInt16BigEndian(iloc.AsSpan(6));
        int entryStart = 8;
        var body = new List<byte>();
        body.AddRange(iloc.AsSpan(0, 6)); // version + flags + offset/length/base/index sizes
        body.AddRange(BigEndian((ushort)(count + 1)));

        int position = entryStart;
        for (int index = 0; index < count; index++)
        {
            ushort itemId = BinaryPrimitives.ReadUInt16BigEndian(iloc.AsSpan(position));
            ushort constructionMethod = version is 1 or 2
                ? BinaryPrimitives.ReadUInt16BigEndian(iloc.AsSpan(position + 2))
                : (ushort)0;
            ushort dataReference = BinaryPrimitives.ReadUInt16BigEndian(
                iloc.AsSpan(position + (version is 1 or 2 ? 4 : 2)));
            position += version switch { 2 => 6, 1 => 6, _ => 4 };
            position += baseSize;
            int extentCount = BinaryPrimitives.ReadUInt16BigEndian(iloc.AsSpan(position));
            position += 2;

            body.AddRange(BigEndian(itemId));
            if (version is 1 or 2) body.AddRange(BigEndian(constructionMethod));
            body.AddRange(BigEndian(dataReference));
            body.AddRange(BigEndian((ushort)extentCount));
            for (int extent = 0; extent < extentCount; extent++)
            {
                if (indexSize > 0) position += indexSize;
                int extentOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(iloc.AsSpan(position));
                int extentLength = (int)BinaryPrimitives.ReadUInt32BigEndian(iloc.AsSpan(position + 4));
                position += 8;
                int shifted = constructionMethod == 0 ? extentOffset + shift : extentOffset;
                body.AddRange(BigEndian((uint)shifted));
                body.AddRange(BigEndian((uint)extentLength));
            }
        }

        body.AddRange(BigEndian((ushort)9));
        body.AddRange(BigEndian((ushort)0));
        body.AddRange(BigEndian((ushort)0));
        body.AddRange(BigEndian((ushort)1));
        body.AddRange(BigEndian((uint)exifOffset));
        body.AddRange(BigEndian((uint)exifLength));

        return body.ToArray();
    }

    private static IEnumerable<byte> BigEndian(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    private static IEnumerable<byte> BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Box(string type, byte[] payload)
    {
        var result = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
        payload.CopyTo(result, 8);
        return result;
    }

    private static List<TopLevelBox> ReadTopLevelBoxes(byte[] source)
    {
        var boxes = new List<TopLevelBox>();
        int offset = 0;
        while (offset + 8 <= source.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(offset));
            string type = Encoding.ASCII.GetString(source, offset + 4, 4);
            int header = 8;
            long actual = size;
            if (size == 1)
            {
                actual = (long)BinaryPrimitives.ReadUInt64BigEndian(source.AsSpan(offset + 8));
                header = 16;
            }
            else if (size == 0)
            {
                actual = source.Length - offset;
            }

            if (actual < header || offset + actual > source.Length)
                throw new InvalidOperationException("HEIC 顶层盒长度异常");
            boxes.Add(new TopLevelBox(type, offset, (int)actual, header));
            offset += (int)actual;
        }

        return boxes;
    }

    private readonly record struct TopLevelBox(string Type, int Offset, int Size, int HeaderSize);

    private readonly record struct IfdEntry(ushort Tag, ushort Type, object Value);

    private readonly record struct Rational(uint Numerator, uint Denominator);

    // ------------------------------------------------------------------ 歧义候选

    private static async Task SeedAmbiguousCandidatesAsync(DateTime wallTime)
    {
        // 公开 ResolveAssetAsync 会在第二条同秒同别名候选写入时按 L2 归并到第一条，
        // 无法表达“同一秒内两条候选”的歧义夹具；这里按身份表布局直接写入两条确定性候选。
        string wall = wallTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        await using var connection = PhotoLibraryDatabase.OpenConnection();
        using var transaction = connection.BeginTransaction();
        for (int index = 0; index < 2; index++)
        {
            string assetId = Guid.CreateVersion7().ToString("D");
            string stem = "cand-" + (char)('a' + index);
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText =
                    "INSERT INTO photo_assets (asset_id, created_at_utc, updated_at_utc) VALUES ($id, $now, $now);"
                    + "INSERT INTO photo_identities (asset_id, capture_wall_time, original_stem, camera_model) "
                    + "VALUES ($id, $wall, $stem, $model);"
                    + "INSERT INTO photo_name_aliases (asset_id, stem_lower) VALUES ($id, $alias);";
                cmd.Parameters.AddWithValue("$id", assetId);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$wall", wall);
                cmd.Parameters.AddWithValue("$stem", stem);
                cmd.Parameters.AddWithValue("$model", "ILCE-7CM2");
                cmd.Parameters.AddWithValue("$alias", "shot");
                await cmd.ExecuteNonQueryAsync();
            }
        }

        transaction.Commit();
    }

    // ------------------------------------------------------------------ EXIF-05 显式刷新 io_cache 扇出

    /// <summary>显式刷新同时失效照片与已存在 sidecar 的 io_cache 条目；无库时为空操作。</summary>
    private static async Task CheckExplicitRefreshInvalidatesIoCacheAsync(Checks c, string root)
    {
        c.Section("EXIF-05 显式刷新失效 io_cache");
        string dir = CreateSubDir(root, "refresh-io-cache");
        string photoPath = Path.Combine(dir, "refresh-cache.jpg");
        string sidecarPath = Path.ChangeExtension(photoPath, ".xmp");
        CopyFixture("Fixtures/jpeg/color-srgb.jpg", dir, "refresh-cache.jpg");
        await File.WriteAllBytesAsync(sidecarPath, Packet(4));

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));
        var photo = main.FolderVM.AllFiles.Single();
        for (int i = 0; i < 250 && !main.FolderVM.AreRatingsLoaded; i++)
            await Task.Delay(20);

        var sidecar = new LocalFileRef(sidecarPath);
        await IoMetadataCacheDatabase.WriteAsync(photo.File.StorageId.Value, 1, 1, [1]);
        await IoMetadataCacheDatabase.WriteAsync(sidecar.StorageId.Value, 1, 1, [2]);

        // 同目录重开走复用对象的显式刷新路径：读完即失效会话缓存并重建 sidecar 索引。
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(dir));

        c.True("显式刷新失效照片与 sidecar 的 io_cache 条目",
            await IoMetadataCacheDatabase.ReadAsync(photo.File.StorageId.Value, 1, 1) == null
            && await IoMetadataCacheDatabase.ReadAsync(sidecar.StorageId.Value, 1, 1) == null);
    }

    // ------------------------------------------------------------------ sidecar 文本

    private static byte[] Packet(int value) => Encoding.UTF8.GetBytes(
        $"<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description rdf:about='' xmlns:xmp='http://ns.adobe.com/xap/1.0/' xmp:Rating='{value}'/></rdf:RDF></x:xmpmeta>");

    private static byte[] AddDcTitle(byte[] minimalSidecar, string title)
    {
        const string ratingPrefix = "xmp:Rating=\"";
        string text = Encoding.UTF8.GetString(minimalSidecar);
        int prefix = text.IndexOf(ratingPrefix, StringComparison.Ordinal);
        if (prefix < 0) throw new InvalidOperationException("最小 sidecar 缺少 xmp:Rating");
        int valueStart = prefix + ratingPrefix.Length;
        int valueEnd = text.IndexOf('"', valueStart);
        if (valueEnd < 0) throw new InvalidOperationException("最小 sidecar 的 xmp:Rating 未闭合");
        string ratingAttribute = text[prefix..(valueEnd + 1)];
        string marker = ratingAttribute + "  />";
        string replacement = ratingAttribute
            + " xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title><rdf:Alt>"
            + "<rdf:li xml:lang=\"x-default\">" + title + "</rdf:li></rdf:Alt></dc:title></rdf:Description>";
        if (!text.Contains(marker, StringComparison.Ordinal))
            throw new InvalidOperationException("最小 sidecar 结构超出预期");
        text = text.Replace(marker, replacement, StringComparison.Ordinal);
        return new UTF8Encoding(false).GetBytes(text);
    }

    // ------------------------------------------------------------------ 平台注入

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) =>
            Task.FromResult(func());

        public System.Reactive.Concurrency.IScheduler MainThreadScheduler =>
            System.Reactive.Concurrency.ImmediateScheduler.Instance;
    }
}
