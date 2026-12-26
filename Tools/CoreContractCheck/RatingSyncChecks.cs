using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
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
        c.True("星级数据库产品入口保持关闭", !FeatureExposurePolicy.IsRatingDatabaseAvailable);

        int startPassed = c.Passed;

        // 先跑不改动 library.db 资产的改名场景，再跑需要预置资产星级的场景，
        // 避免同一张真实 RAW 的既有身份别名干扰 L3 改名归并断言。
        await CheckRenamedCrossFolderAsync(c, dir);
        await CheckSidecarCreationAndSafeUpdateAsync(c, dir);
        await CheckAtomicCreateExecutorRejectionAsync(c, dir);
        await CheckConflictPoliciesAsync(c, dir);
        await CheckRowFiltersAsync(c, dir);
        await CheckAmbiguousAndUnidentifiableAsync(c, dir);
        await CheckPreciseColumnWriteAsync(c, dir);
        await CheckCancellationAsync(c, dir);
        await CheckViewModelIntegrationAsync(c, dir);
        await CheckExplicitRefreshInvalidatesIoCacheAsync(c, dir);
        await CheckStalePlanAndConflictValidationAsync(c, dir);
        await CheckFailureTruthAndInvalidationAsync(c, dir);
        await CheckDiskWriteTrackerCoverageAsync(c, dir);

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
        c.Section("场景 3：无内嵌 XMP 包的 .xmp 新建、显式授权与安全原位更新");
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
        var sidecarPath = Path.Combine(workDir, "no-xmp.xmp");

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
        c.True("未允许新建 sidecar 时不生成 .xmp", !File.Exists(sidecarPath));

        // 2) 只勾选内嵌 TIF 列、未勾选 XMP 列：即使允许新建也不得经内嵌列间接创建 .xmp。
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        plan = BuildPlan(workspace, standard, [visibleColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
        cellPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        c.Equal("未勾选 XMP 列时内嵌列规划为 UnsupportedNoXmpPacket",
            RatingSyncCellActionKind.UnsupportedNoXmpPacket, cellPlan?.Action);
        c.True("未勾选 XMP 列时不生成 CreateSidecarFallback",
            cellPlan?.Action != RatingSyncCellActionKind.CreateSidecarFallback);
        var unauthorizedCreate = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("未勾选 XMP 列时不执行创建", 0, unauthorizedCreate.SucceededCount);
        c.True("未勾选 XMP 列时不生成 .xmp", !File.Exists(sidecarPath));
        c.Bytes("未勾选 XMP 列时原文件字节不变", stripped, await File.ReadAllBytesAsync(tiff));

        // 3) 已有 .xmp 但只勾选 TIF 列：禁止经内嵌列间接更新 sidecar，已有 .xmp 字节完全不变。
        const string title = "西湖晨雾";
        var titledSidecar = AddDcTitle(MinimalXmpSidecarBuilder.BuildBytes(2), title);
        await File.WriteAllBytesAsync(sidecarPath, titledSidecar);
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 5, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        plan = BuildPlan(workspace, standard, [visibleColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: true);
        cellPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        c.Equal("已有 .xmp 且未勾选 XMP 列时规划为 UnsupportedNoXmpPacket",
            RatingSyncCellActionKind.UnsupportedNoXmpPacket, cellPlan?.Action);
        c.True("已有 .xmp 且未勾选 XMP 列时不生成 UpdateExistingSidecarFallback",
            cellPlan?.Action != RatingSyncCellActionKind.UpdateExistingSidecarFallback);
        var unauthorizedUpdate = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("未勾选 XMP 列时原位更新执行 0 项", 0, unauthorizedUpdate.SucceededCount);
        c.Bytes("未勾选 XMP 列时已有 .xmp 字节完全不变", titledSidecar, await File.ReadAllBytesAsync(sidecarPath));
        c.Bytes("未勾选 XMP 列时原文件字节仍不变", stripped, await File.ReadAllBytesAsync(tiff));

        // 4) 同时显式勾选 TIF 与 XMP 列：允许新建 + FillMissingOnly + 标准 0 不创建无意义的 0 星 .xmp。
        File.Delete(sidecarPath);
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 0, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        visibleColumn = FindFormatColumn(workspace, folder, "TIF");
        var sidecarColumn = FindSidecarColumn(workspace, folder);
        plan = BuildPlan(workspace, standard, [visibleColumn, sidecarColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
        var tifPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        var xmpPlan = plan.GetCellPlan(row.RowId, sidecarColumn.Id);
        c.Equal("标准 0 星 TIF 回退规划为已同步", RatingSyncCellActionKind.AlreadySynced, tifPlan?.Action);
        c.Equal("标准 0 星 XMP 列规划为已同步", RatingSyncCellActionKind.AlreadySynced, xmpPlan?.Action);
        var noop = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("标准 0 星不执行写入", 0, noop.SucceededCount);
        c.True("标准 0 星仍不生成 .xmp", !File.Exists(sidecarPath));
        c.Bytes("标准 0 星原文件字节不变", stripped, await File.ReadAllBytesAsync(tiff));

        // 5) 标准 4 星 + 两列均勾选：去重后物理 .xmp 只创建一次，原文件字节完全不变。
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 4, RatingOriginKind.Manual);
        var countingFolder = new WrappedFolderRef(new LocalFolderRef(workDir));
        c.Equal("WrappedFolderRef 转发本地 AtomicCreate 能力",
            StorageCapability.Supported, countingFolder.Capabilities.AtomicCreate);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([countingFolder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        visibleColumn = FindFormatColumn(workspace, countingFolder, "TIF");
        sidecarColumn = FindSidecarColumn(workspace, countingFolder);
        plan = BuildPlan(workspace, standard, [visibleColumn, sidecarColumn],
            RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
        tifPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        xmpPlan = plan.GetCellPlan(row.RowId, sidecarColumn.Id);
        c.Equal("标准 4 星 TIF 回退规划为新建 sidecar", RatingSyncCellActionKind.CreateSidecarFallback, tifPlan?.Action);
        c.Equal("标准 4 星 XMP 列规划为新建 sidecar", RatingSyncCellActionKind.CreateSidecar, xmpPlan?.Action);
        c.True("标准 4 星预览含 +XMP", tifPlan?.PreviewBadge.Contains("+XMP", StringComparison.Ordinal) == true,
            tifPlan?.PreviewBadge ?? "缺失");
        c.True("标准 4 星预览含目标星级", tifPlan?.PreviewBadge.Contains("★4", StringComparison.Ordinal) == true,
            tifPlan?.PreviewBadge ?? "缺失");
        var created = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("两列均勾选时去重只执行 1 项", 1, created.SucceededCount);
        c.Equal("新建 sidecar 计数为 1", 1, created.CreatedSidecarCount);
        c.Equal("物理 .xmp 只创建一次", 1, countingFolder.CreateWithContentCalls);
        c.Equal("新建 sidecar 后原文件 SHA-256 不变", originalHash, await Sha256Async(tiff));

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

        // 6) 附加 dc:title 后标准 5 星覆盖 + 两列均勾选：安全原位更新一次，额外元数据原样保留。
        var titled = AddDcTitle(sidecarBytes, title);
        await File.WriteAllBytesAsync(sidecarPath, titled);
        c.True("原位更新前 .xmp 含 dc:title", Encoding.UTF8.GetString(titled).Contains(title, StringComparison.Ordinal));
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 5, RatingOriginKind.Manual);
        workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
        row = workspace.Rows.Single();
        standard = FindDatabaseColumn(workspace);
        visibleColumn = FindFormatColumn(workspace, folder, "TIF");
        sidecarColumn = FindSidecarColumn(workspace, folder);
        plan = BuildPlan(workspace, standard, [visibleColumn, sidecarColumn],
            RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: true);
        tifPlan = plan.GetCellPlan(row.RowId, visibleColumn.Id);
        xmpPlan = plan.GetCellPlan(row.RowId, sidecarColumn.Id);
        c.Equal("已有 .xmp TIF 回退规划为安全原位更新",
            RatingSyncCellActionKind.UpdateExistingSidecarFallback, tifPlan?.Action);
        c.Equal("已有 .xmp XMP 列规划为原位写入", RatingSyncCellActionKind.WriteSidecar, xmpPlan?.Action);
        var updated = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
        c.Equal("两列均勾选时原位更新去重只执行 1 项", 1, updated.SucceededCount);
        c.Equal("原位更新未新建 sidecar", 0, updated.CreatedSidecarCount);
        var updateLogs = await PhotoLibraryDatabase.GetSyncLogByBatchAsync(updated.BatchId);
        c.Equal("原位更新物理 .xmp 只写一次（审计仅 1 条）", 1, updateLogs.Count);
        var updatedBytes = await File.ReadAllBytesAsync(sidecarPath);
        c.Equal("原位更新后 .xmp 回读 5 星", 5,
            XmpRatingReader.ReadPacket(updatedBytes, XmpRatingSource.Sidecar).Value);
        c.True("原位更新保留 dc:title",
            Encoding.UTF8.GetString(updatedBytes).Contains(title, StringComparison.Ordinal));
        c.Equal("原位更新后原文件 SHA-256 不变", originalHash, await Sha256Async(tiff));
    }

    // ------------------------------------------------------------------ 场景 3b：AtomicCreate 执行前拒绝

    private static async Task CheckAtomicCreateExecutorRejectionAsync(Checks c, string root)
    {
        c.Section("场景 3b：AtomicCreate 为 Unknown/Unsupported 时执行器拒绝新建 sidecar");
        var baseDir = CreateSubDir(root, "atomic-create-guard");

        foreach (var (name, capability, subSec) in new (string, StorageCapability, string)[]
        {
            ("unknown", StorageCapability.Unknown, "840"),
            ("unsupported", StorageCapability.Unsupported, "841"),
        })
        {
            var (dir, photoPath) = await PrepareCreateSidecarTargetAsync(
                c, baseDir, "guard-" + name, subSec);
            var folder = new CapabilityToggleFolderRef(new LocalFolderRef(dir));
            c.Equal($"执行器拒绝 {name} 能力目录初始转发本地 AtomicCreate",
                StorageCapability.Supported, folder.Capabilities.AtomicCreate);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindDatabaseColumn(workspace);
            var xmpColumn = FindSidecarColumn(workspace, folder);
            var plan = BuildPlan(workspace, standard, [xmpColumn],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
            c.Equal($"{name} 能力目录执行前规划为新建 sidecar",
                RatingSyncCellActionKind.CreateSidecar, plan.GetCellPlan(row.RowId, xmpColumn.Id)?.Action);

            folder.AtomicCreateOverride = capability;
            c.Equal($"{name} 能力目录执行前 AtomicCreate 为 {capability}",
                capability, folder.Capabilities.AtomicCreate);

            var sidecarPath = Path.Combine(dir, "color-srgb.xmp");
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal($"{name} 能力目录执行拒绝新建 sidecar 成功项为 0", 0, result.SucceededCount);
            c.Equal($"{name} 能力目录执行拒绝新建 sidecar 失败 1 项", 1, result.FailedCount);
            c.True($"{name} 能力目录执行报告失败原因",
                result.Outcomes.Any(outcome => !outcome.Succeeded
                    && !outcome.Canceled
                    && !string.IsNullOrEmpty(outcome.Error)));
            c.Equal($"{name} 能力目录未调用 CreateFileWithContentAsync", 0, folder.CreateWithContentCalls);
            c.Equal($"{name} 能力目录未调用 CreateFileAsync", 0, folder.CreateFileCalls);
            c.True($"{name} 能力目录未产生任何可见新文件",
                Directory.GetFiles(dir).Length == 1 && File.Exists(photoPath));
            c.True($"{name} 能力目录未生成 sidecar", !File.Exists(sidecarPath), "出现 " + sidecarPath);
            c.NoTempArtifacts($"{name} 能力目录无 .tmp/.bak 残留", dir);
        }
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

    private static RatingSyncColumn FindSidecarColumn(
        RatingSyncWorkspace workspace,
        IFolderRef folder) =>
        workspace.AllColumns.Single(column =>
            column.ScopeId == folder.StorageId.Value
            && column.Kind == RatingSyncColumnKind.SidecarXmp);

    private static async Task<(LocalFolderRef Folder, string Path)> CreateSingleHeicAsync(
        Checks c,
        string baseDir,
        string name,
        DateTime wallTime,
        string subSec,
        int rating)
    {
        var dir = CreateSubDir(baseDir, name);
        var path = Path.Combine(dir, "color-srgb.heic");
        await CreateIdentifiableHeicAsync(c, "Fixtures/heif/color-srgb.heic", path, wallTime, subSec);
        await WriteEmbeddedAsync(path, rating);
        return (new LocalFolderRef(dir), path);
    }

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

    // ------------------------------------------------------------------ 过期计划与冲突复核

    private static async Task CheckStalePlanAndConflictValidationAsync(Checks c, string root)
    {
        c.Section("场景 7：过期计划与冲突策略写入前复核");
        var baseDir = CreateSubDir(root, "stale-plan-validation");

        // 1) FillMissingOnly：标准 4★、目标 0★，规划后外部把目标改成 5★，旧计划不得覆盖。
        {
            var (folderA, folderB, _, pathB) = await CreateTwoFolderHeicAsync(
                c, baseDir, "fill-missing-stale", 4, 0, HeicTimeFor("fill-missing-stale"), "801");
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folderA, "HEIC");
            var target = FindFormatColumn(workspace, folderB, "HEIC");
            var plan = BuildPlan(workspace, standard, [target],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
            c.Equal("FillMissingOnly 旧计划待写", RatingSyncCellActionKind.WriteEmbedded,
                plan.GetCellPlan(row.RowId, target.Id)?.Action);
            await WriteEmbeddedAsync(pathB, 5);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("FillMissingOnly 目标外部变化后磁盘保持 5★", 5, (await ReadEmbeddedAsync(pathB)).Value);
            c.Equal("FillMissingOnly 过期计划成功项为 0", 0, result.SucceededCount);
            c.True("FillMissingOnly 过期计划报告失败",
                result.FailedCount == 1
                && result.Outcomes.Any(outcome => !outcome.Succeeded && !string.IsNullOrEmpty(outcome.Error)));
        }

        // 2) KeepHigherRating：标准 4★、目标 2★，规划后外部把目标改成 5★，旧计划不得覆盖。
        {
            var (folderA, folderB, _, pathB) = await CreateTwoFolderHeicAsync(
                c, baseDir, "keep-higher-stale", 4, 2, HeicTimeFor("keep-higher-stale"), "802");
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folderA, "HEIC");
            var target = FindFormatColumn(workspace, folderB, "HEIC");
            var plan = BuildPlan(workspace, standard, [target],
                RatingSyncConflictPolicy.KeepHigherRating, allowCreateSidecar: false);
            c.Equal("KeepHigherRating 旧计划待写", RatingSyncCellActionKind.WriteEmbedded,
                plan.GetCellPlan(row.RowId, target.Id)?.Action);
            await WriteEmbeddedAsync(pathB, 5);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("KeepHigherRating 目标外部变化后磁盘保持 5★", 5, (await ReadEmbeddedAsync(pathB)).Value);
            c.Equal("KeepHigherRating 过期计划成功项为 0", 0, result.SucceededCount);
            c.Equal("KeepHigherRating 过期计划失败 1 项", 1, result.FailedCount);
        }

        // 3) 标准来源 4★ -> 1★：旧计划按过期中止，不写目标。
        {
            var (folderA, folderB, pathA, pathB) = await CreateTwoFolderHeicAsync(
                c, baseDir, "standard-changed", 4, 2, HeicTimeFor("standard-changed"), "803");
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folderA, "HEIC");
            var target = FindFormatColumn(workspace, folderB, "HEIC");
            var plan = BuildPlan(workspace, standard, [target],
                RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
            c.Equal("标准来源变化前规划为写入", RatingSyncCellActionKind.WriteEmbedded,
                plan.GetCellPlan(row.RowId, target.Id)?.Action);
            await WriteEmbeddedAsync(pathA, 1);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("标准来源外部变化后目标保持 2★", 2, (await ReadEmbeddedAsync(pathB)).Value);
            c.Equal("标准来源外部变化后成功项为 0", 0, result.SucceededCount);
            c.Equal("标准来源外部变化后失败 1 项", 1, result.FailedCount);
        }

        // 4) 同路径目标照片被替换：旧计划按过期中止，新文件字节保持原样。
        {
            var (folderA, folderB, _, pathB) = await CreateTwoFolderHeicAsync(
                c, baseDir, "target-replaced", 4, 0, HeicTimeFor("target-replaced"), "804");
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folderA, "HEIC");
            var target = FindFormatColumn(workspace, folderB, "HEIC");
            var plan = BuildPlan(workspace, standard, [target],
                RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
            await CreateIdentifiableHeicAsync(
                c, "Fixtures/heif/color-srgb.heic", pathB, HeicTimeFor("target-replacement"), "805");
            var replacedBytes = await File.ReadAllBytesAsync(pathB);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Bytes("同路径目标替换后旧计划不覆盖新文件", replacedBytes, await File.ReadAllBytesAsync(pathB));
            c.Equal("同路径目标替换后成功项为 0", 0, result.SucceededCount);
            c.Equal("同路径目标替换后失败 1 项", 1, result.FailedCount);
        }

        // 5) 同路径标准来源被替换为另一张照片且星级仍为 4★：身份变化同样中止旧计划。
        {
            var (folderA, folderB, pathA, pathB) = await CreateTwoFolderHeicAsync(
                c, baseDir, "standard-replaced", 4, 0, HeicTimeFor("standard-replaced"), "806");
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folderA, folderB]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folderA, "HEIC");
            var target = FindFormatColumn(workspace, folderB, "HEIC");
            var plan = BuildPlan(workspace, standard, [target],
                RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
            await CreateIdentifiableHeicAsync(
                c, "Fixtures/heif/color-srgb.heic", pathA, HeicTimeFor("standard-replacement"), "807");
            await WriteEmbeddedAsync(pathA, 4);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("标准来源同路径换片后目标保持 0★", 0, (await ReadEmbeddedAsync(pathB)).Value);
            c.Equal("标准来源同路径换片后成功项为 0", 0, result.SucceededCount);
            c.Equal("标准来源同路径换片后失败 1 项", 1, result.FailedCount);
        }

        // 6) DB 修订冲突：预览时库中 2★，预览后外部写入 5★，旧计划不得覆盖。
        {
            var (folder, path) = await CreateSingleHeicAsync(
                c, baseDir, "db-revision-existing", HeicTimeFor("db-revision-existing"), "810", 3);
            var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(path));
            var asset = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
            c.True("DB 修订冲突样例可入库", asset.HasAsset);
            await PhotoLibraryDatabase.SetRatingAsync(asset.AssetId!, 2, RatingOriginKind.Manual);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folder, "HEIC");
            var database = FindDatabaseColumn(workspace);
            var plan = BuildPlan(workspace, standard, [database],
                RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: false);
            c.Equal("DB 既有记录规划为写库", RatingSyncCellActionKind.WriteDatabase,
                plan.GetCellPlan(row.RowId, database.Id)?.Action);
            await PhotoLibraryDatabase.SetRatingAsync(asset.AssetId!, 5, RatingOriginKind.Manual);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            var stored = await PhotoLibraryDatabase.GetRatingAsync(asset.AssetId!);
            c.Equal("DB 修订变化后库中保持 5★", 5, stored?.Value);
            c.Equal("DB 修订冲突成功项为 0", 0, result.SucceededCount);
            c.Equal("DB 修订冲突失败 1 项", 1, result.FailedCount);
            c.True("DB 修订冲突报告外部修改原因",
                result.Outcomes.Any(outcome => !outcome.Succeeded
                    && outcome.Error?.Contains("预览后已被外部修改", StringComparison.Ordinal) == true),
                result.Outcomes.FirstOrDefault()?.Error ?? "缺失");
        }

        // 7) DB 缺失冲突：预览时资产尚无星级记录，预览后外部建档，旧计划拒绝写入。
        {
            var (folder, path) = await CreateSingleHeicAsync(
                c, baseDir, "db-revision-missing", HeicTimeFor("db-revision-missing"), "811", 4);
            var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(path));
            var asset = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
            c.True("DB 缺失冲突样例可入库", asset.HasAsset);
            c.True("新资产初始无星级记录", await PhotoLibraryDatabase.GetRatingAsync(asset.AssetId!) is null);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindFormatColumn(workspace, folder, "HEIC");
            var database = FindDatabaseColumn(workspace);
            var plan = BuildPlan(workspace, standard, [database],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: false);
            c.Equal("DB 缺失时规划为写库", RatingSyncCellActionKind.WriteDatabase,
                plan.GetCellPlan(row.RowId, database.Id)?.Action);
            await PhotoLibraryDatabase.SetRatingAsync(asset.AssetId!, 5, RatingOriginKind.Manual);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            var stored = await PhotoLibraryDatabase.GetRatingAsync(asset.AssetId!);
            c.Equal("DB 外部建档后保持 5★", 5, stored?.Value);
            c.Equal("DB 缺失冲突成功项为 0", 0, result.SucceededCount);
            c.Equal("DB 缺失冲突失败 1 项", 1, result.FailedCount);
            c.True("DB 缺失冲突报告外部修改原因",
                result.Outcomes.Any(outcome => !outcome.Succeeded
                    && outcome.Error?.Contains("预览后已被外部修改", StringComparison.Ordinal) == true),
                result.Outcomes.FirstOrDefault()?.Error ?? "缺失");
        }

        // 8) 新建 sidecar 前磁盘上外部出现同名大小写变体：旧新建计划中止且不产生重复文件。
        {
            var (folder, path) = await CreateSingleHeicAsync(
                c, baseDir, "create-sidecar-external", HeicTimeFor("create-sidecar-external"), "812", 4);
            var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(path));
            var asset = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
            await PhotoLibraryDatabase.SetRatingAsync(asset.AssetId!, 4, RatingOriginKind.Manual);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindDatabaseColumn(workspace);
            var xmpColumn = FindSidecarColumn(workspace, folder);
            var plan = BuildPlan(workspace, standard, [xmpColumn],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
            c.Equal("外部出现 sidecar 前规划为新建", RatingSyncCellActionKind.CreateSidecar,
                plan.GetCellPlan(row.RowId, xmpColumn.Id)?.Action);
            var dir = Path.GetDirectoryName(path)!;
            var upperSidecar = Path.Combine(dir, "color-srgb.XMP");
            var upperBytes = MinimalXmpSidecarBuilder.BuildBytes(3);
            await File.WriteAllBytesAsync(upperSidecar, upperBytes);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("外部出现 .XMP 后旧新建计划成功项为 0", 0, result.SucceededCount);
            c.Equal("外部出现 .XMP 后旧新建计划失败 1 项", 1, result.FailedCount);
            c.Equal("外部出现 .XMP 后不存在大小写重复 sidecar", 1,
                Directory.GetFiles(dir).Count(file => file.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase)));
            c.Bytes("外部 .XMP 字节保持不变", upperBytes, await File.ReadAllBytesAsync(upperSidecar));
        }

        // 9) 同目录同名大小写变体双 sidecar：扫描标记冲突且不可写，规划/执行零写入。
        {
            var dir = CreateSubDir(baseDir, "ambiguous-sidecar");
            var photoPath = Path.Combine(dir, "color-srgb.heic");
            await CreateIdentifiableHeicAsync(
                c, "Fixtures/heif/color-srgb.heic", photoPath, HeicTimeFor("ambiguous-sidecar"), "813");
            var lowerSource = Path.Combine(dir, "sidecar-lower.xmp");
            var upperSource = Path.Combine(dir, "sidecar-upper.xmp");
            var lowerBytes = MinimalXmpSidecarBuilder.BuildBytes(2);
            var upperBytes = MinimalXmpSidecarBuilder.BuildBytes(3);
            await File.WriteAllBytesAsync(lowerSource, lowerBytes);
            await File.WriteAllBytesAsync(upperSource, upperBytes);
            var virtualFolder = new VirtualItemsFolderRef(
                new LocalFolderRef(dir),
                [
                    new LocalFileRef(photoPath),
                    new NamedFileRef(new LocalFileRef(lowerSource), "color-srgb.xmp",
                        StorageItemId.FromProvider("virtual", "sidecar-lower")),
                    new NamedFileRef(new LocalFileRef(upperSource), "color-srgb.XMP",
                        StorageItemId.FromProvider("virtual", "sidecar-upper")),
                ]);
            c.Equal("VirtualItemsFolderRef 转发本地 AtomicCreate 能力",
                StorageCapability.Supported, virtualFolder.Capabilities.AtomicCreate);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([virtualFolder]);
            var row = workspace.Rows.Single();
            var formatColumn = FindFormatColumn(workspace, virtualFolder, "HEIC");
            var xmpColumn = FindSidecarColumn(workspace, virtualFolder);
            var sidecarCell = row.Cells[xmpColumn.Id];
            c.Equal("多候选 sidecar 扫描标记 Conflict", XmpRatingState.Conflict, sidecarCell.Snapshot.State);
            c.True("多候选 sidecar 扫描标记不可写", !sidecarCell.IsWritable);
            c.True("多候选 sidecar 扫描诊断非空", !string.IsNullOrEmpty(sidecarCell.DiagnosticDetail));
            var plan = BuildPlan(workspace, formatColumn, [xmpColumn],
                RatingSyncConflictPolicy.OverwriteTarget, allowCreateSidecar: true);
            c.Equal("多候选 sidecar 目标规划为不可写", RatingSyncCellActionKind.UnsupportedReadOnly,
                plan.GetCellPlan(row.RowId, xmpColumn.Id)?.Action);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("多候选 sidecar 执行零写", 0, result.SucceededCount);
            c.Bytes("多候选 sidecar 小写候选字节不变", lowerBytes, await File.ReadAllBytesAsync(lowerSource));
            c.Bytes("多候选 sidecar 大写候选字节不变", upperBytes, await File.ReadAllBytesAsync(upperSource));
        }
    }

    // ------------------------------------------------------------------ 失败真值与失效扇出

    private static async Task CheckFailureTruthAndInvalidationAsync(Checks c, string root)
    {
        c.Section("场景 8：写入失败后的磁盘真值与失效集合");
        var baseDir = CreateSubDir(root, "failure-truth");

        // 1) 新建后回读不一致但磁盘已落位 2★：AfterSnapshot 必须是实际 2★，不能冒充写入前 Missing。
        {
            var (dir, _) = await PrepareCreateSidecarTargetAsync(
                c, baseDir, "readback-mismatch", "820");
            var folder = new WrappedFolderRef(new LocalFolderRef(dir), overrideCreatedRating: 2);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindDatabaseColumn(workspace);
            var xmpColumn = FindSidecarColumn(workspace, folder);
            var plan = BuildPlan(workspace, standard, [xmpColumn],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
            c.Equal("回读不一致样例规划为新建 sidecar", RatingSyncCellActionKind.CreateSidecar,
                plan.GetCellPlan(row.RowId, xmpColumn.Id)?.Action);

            var photoId = row.Cells.Values
                .First(cell => cell.ScopeId == folder.StorageId.Value && cell.File is not null)
                .File!.StorageId.Value;
            var sidecarPath = Path.Combine(dir, "color-srgb.xmp");
            var sidecarId = new LocalFileRef(sidecarPath).StorageId.Value;
            await IoMetadataCacheDatabase.WriteAsync(photoId, 1, 1, [1]);
            await IoMetadataCacheDatabase.WriteAsync(sidecarId, 1, 1, [2]);

            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            var outcome = result.Outcomes.Single();
            c.True("回读不一致标记失败且未取消", !outcome.Succeeded && !outcome.Canceled);
            c.True("回读不一致保留写入前快照", outcome.BeforeSnapshot?.State == XmpRatingState.Missing);
            c.Equal("回读不一致 AfterSnapshot 反映实际磁盘 2★", 2, outcome.AfterSnapshot?.Value);
            c.Equal("回读不一致 AfterSnapshot 状态为 Rated", XmpRatingState.Rated, outcome.AfterSnapshot?.State);
            c.True("回读不一致返回受影响照片", result.AffectedFileIds.Contains(photoId));
            c.True("回读不一致返回受影响 sidecar", result.AffectedFileIds.Contains(sidecarId));
            c.True("回读不一致返回受影响目录", result.AffectedFolderIds.Contains(folder.StorageId.Value));
            c.True("回读不一致失效照片 io_cache 条目",
                await IoMetadataCacheDatabase.ReadAsync(photoId, 1, 1) == null);
            c.True("回读不一致失效 sidecar io_cache 条目",
                await IoMetadataCacheDatabase.ReadAsync(sidecarId, 1, 1) == null);
            var log = (await PhotoLibraryDatabase.GetSyncLogByBatchAsync(result.BatchId)).SingleOrDefault();
            c.True("回读不一致审计记录写入实际真值 2★",
                log is { Outcome: RatingSyncOutcome.Failed } && log.AfterValue == 2);
        }

        // 2) 新建后回读持续失败：AfterSnapshot 记 Unreadable，绝不回填写入前 Missing。
        {
            var (dir, _) = await PrepareCreateSidecarTargetAsync(
                c, baseDir, "readback-unreadable", "821");
            var folder = new WrappedFolderRef(new LocalFolderRef(dir), throwOnSidecarRead: true);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindDatabaseColumn(workspace);
            var xmpColumn = FindSidecarColumn(workspace, folder);
            var plan = BuildPlan(workspace, standard, [xmpColumn],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);

            var photoId = row.Cells.Values
                .First(cell => cell.ScopeId == folder.StorageId.Value && cell.File is not null)
                .File!.StorageId.Value;
            var sidecarPath = Path.Combine(dir, "color-srgb.xmp");
            var sidecarId = new LocalFileRef(sidecarPath).StorageId.Value;
            await IoMetadataCacheDatabase.WriteAsync(photoId, 1, 1, [1]);
            await IoMetadataCacheDatabase.WriteAsync(sidecarId, 1, 1, [2]);

            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            var outcome = result.Outcomes.Single();
            c.True("回读不可用标记失败", !outcome.Succeeded && !outcome.Canceled);
            c.Equal("回读不可用 AfterSnapshot 为 Unreadable",
                XmpRatingState.Unreadable, outcome.AfterSnapshot?.State);
            c.True("回读不可用 AfterSnapshot 带错误原因",
                !string.IsNullOrEmpty(outcome.AfterSnapshot?.Error));
            c.True("回读不可用返回受影响照片", result.AffectedFileIds.Contains(photoId));
            c.True("回读不可用返回受影响 sidecar", result.AffectedFileIds.Contains(sidecarId));
            c.True("回读不可用返回受影响目录", result.AffectedFolderIds.Contains(folder.StorageId.Value));
            c.True("回读不可用失效照片 io_cache 条目",
                await IoMetadataCacheDatabase.ReadAsync(photoId, 1, 1) == null);
            c.True("回读不可用失效 sidecar io_cache 条目",
                await IoMetadataCacheDatabase.ReadAsync(sidecarId, 1, 1) == null);
        }
    }

    private static async Task<(string Dir, string PhotoPath)> PrepareCreateSidecarTargetAsync(
        Checks c,
        string baseDir,
        string name,
        string subSec)
    {
        var (folder, photoPath) = await CreateSingleHeicAsync(
            c, baseDir, name, HeicTimeFor(name), subSec, 4);
        var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(photoPath));
        var asset = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
        c.True($"失败真值样例可入库（{name}）", asset.HasAsset);
        await PhotoLibraryDatabase.SetRatingAsync(asset.AssetId!, 4, RatingOriginKind.Manual);
        return (folder.TryGetLocalPath() ?? Path.GetDirectoryName(photoPath)!, photoPath);
    }

    // ------------------------------------------------------------------ 写盘追踪覆盖

    private static async Task CheckDiskWriteTrackerCoverageAsync(Checks c, string root)
    {
        c.Section("场景 9：RatingSyncExecutor 与星级库批写纳入写盘追踪");
        var baseDir = CreateSubDir(root, "disk-write-tracker");

        // 1) CreateSidecar 期间处于写盘区间，结束后计数归零。
        DiskWriteTracker.ResumeAccepting();
        try
        {
            var (dir, photoPath) = await PrepareCreateSidecarTargetAsync(
                c, baseDir, "create-sidecar-tracked", "830");
            var folder = new WrappedFolderRef(new LocalFolderRef(dir), observeWriteScope: true);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindDatabaseColumn(workspace);
            var xmpColumn = FindSidecarColumn(workspace, folder);
            var plan = BuildPlan(workspace, standard, [xmpColumn],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
            var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
            c.Equal("新建 sidecar 追踪样例成功 1 项", 1, result.SucceededCount);
            c.True("新建 sidecar 时已登记写盘区间", folder.ActiveWriteScopeObserved);
            c.True("新建 sidecar 期间等待空闲不提前完成", folder.IdleWaitBlockedDuringWrite);
            c.Equal("新建 sidecar 结束后写盘活跃计数归零", 0, DiskWriteTracker.ActiveCount);
            c.True("新建 sidecar 结束后等待空闲立即成功",
                await DiskWriteTracker.WaitForIdleAsync(TimeSpan.FromSeconds(1)));
            c.True("新建 sidecar 追踪样例照片存在", File.Exists(photoPath));
        }
        finally
        {
            DiskWriteTracker.ResumeAccepting();
        }

        // 2) 准入闸关闭后 CreateSidecar 零修改取消。
        {
            var (dir, _) = await PrepareCreateSidecarTargetAsync(
                c, baseDir, "create-sidecar-gate-closed", "831");
            var folder = new LocalFolderRef(dir);
            var workspace = await RatingSyncWorkspaceBuilder.BuildAsync([folder]);
            var row = workspace.Rows.Single();
            var standard = FindDatabaseColumn(workspace);
            var xmpColumn = FindSidecarColumn(workspace, folder);
            var plan = BuildPlan(workspace, standard, [xmpColumn],
                RatingSyncConflictPolicy.FillMissingOnly, allowCreateSidecar: true);
            try
            {
                DiskWriteTracker.StopAcceptingNew();
                var result = await RatingSyncExecutor.ExecuteAsync(plan, safeMode: true);
                c.Equal("关闭准入闸后新建 sidecar 成功项为 0", 0, result.SucceededCount);
                c.Equal("关闭准入闸后新建 sidecar 取消 1 项", 1, result.CanceledCount);
                c.Equal("关闭准入闸后新建 sidecar 失败项为 0", 0, result.FailedCount);
                c.True("关闭准入闸后不创建 sidecar",
                    !File.Exists(Path.Combine(dir, "color-srgb.xmp")));
                c.Equal("关闭准入闸后写盘活跃计数为 0", 0, DiskWriteTracker.ActiveCount);
            }
            finally
            {
                DiskWriteTracker.ResumeAccepting();
            }
        }

        // 3) ApplySyncBatchAsync 事务进入写盘区间并尊重关闭准入闸。
        {
            var (_, photoPath) = await CreateSingleHeicAsync(
                c, baseDir, "db-batch-tracked", HeicTimeFor("db-batch-tracked"), "832", 4);
            var probe = await ExifLoader.LoadIdentityProbeAsync(new LocalFileRef(photoPath));
            var asset = await PhotoLibraryDatabase.ResolveAssetAsync(probe!.Value.Identity);
            c.True("批写追踪样例可入库", asset.HasAsset);
            string assetId = asset.AssetId!;

            bool activeObserved = false;
            bool idleBlocked = false;
            PhotoLibraryDatabase.SyncBatchWriteEnteredForTest = async () =>
            {
                activeObserved = DiskWriteTracker.ActiveCount > 0;
                idleBlocked = !await DiskWriteTracker
                    .WaitForIdleAsync(TimeSpan.FromMilliseconds(20))
                    .ConfigureAwait(false);
            };
            try
            {
                DiskWriteTracker.ResumeAccepting();
                var outcomes = await PhotoLibraryDatabase.ApplySyncBatchAsync(
                    Guid.CreateVersion7().ToString("D"),
                    [
                        new RatingSyncDatabaseWrite(
                            assetId,
                            null,
                            "测试来源",
                            "DB",
                            PhotoRatingState.Rated,
                            3),
                    ]);
                c.True("批写追踪样例成功", outcomes.Count == 1 && outcomes[0].Succeeded);
                c.True("ApplySyncBatchAsync 已登记写盘区间", activeObserved);
                c.True("ApplySyncBatchAsync 期间等待空闲不提前完成", idleBlocked);
                c.Equal("ApplySyncBatchAsync 结束后写盘活跃计数归零", 0, DiskWriteTracker.ActiveCount);
            }
            finally
            {
                PhotoLibraryDatabase.SyncBatchWriteEnteredForTest = null;
                DiskWriteTracker.ResumeAccepting();
            }

            await PhotoLibraryDatabase.SetRatingAsync(assetId, 2, RatingOriginKind.Manual);
            try
            {
                DiskWriteTracker.StopAcceptingNew();
                await c.ThrowsAssignableAsync<OperationCanceledException>(
                    "关闭准入闸后 ApplySyncBatchAsync 拒绝新写入",
                    () => PhotoLibraryDatabase.ApplySyncBatchAsync(
                        Guid.CreateVersion7().ToString("D"),
                        [
                            new RatingSyncDatabaseWrite(
                                assetId,
                                null,
                                "测试来源",
                                "DB",
                                PhotoRatingState.Rated,
                                5),
                        ]));
                var stored = await PhotoLibraryDatabase.GetRatingAsync(assetId);
                c.Equal("关闭准入闸后星级库保持原值 2★", 2, stored?.Value);
                await c.ThrowsAssignableAsync<OperationCanceledException>(
                    "关闭准入闸后 SetRatingAsync 拒绝新写入",
                    () => PhotoLibraryDatabase.SetRatingAsync(assetId, 4, RatingOriginKind.Manual));
                await c.ThrowsAssignableAsync<OperationCanceledException>(
                    "关闭准入闸后 AppendSyncLogAsync 拒绝新写入",
                    () => PhotoLibraryDatabase.AppendSyncLogAsync(
                        Guid.CreateVersion7().ToString("D"),
                        assetId,
                        "测试来源",
                        "DB",
                        PhotoRatingState.Rated,
                        2,
                        PhotoRatingState.Rated,
                        4,
                        RatingSyncOutcome.Applied));
                c.Equal("关闭准入闸拒绝写入后星级库仍为 2★", 2,
                    (await PhotoLibraryDatabase.GetRatingAsync(assetId))?.Value);
            }
            finally
            {
                DiskWriteTracker.ResumeAccepting();
            }
        }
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

    // ------------------------------------------------------------------ 同步测试替身

    /// <summary>可切换 AtomicCreate 声明的本地目录替身：委托真实目录并统计建文件调用。</summary>
    private sealed class CapabilityToggleFolderRef : IFolderRef
    {
        private readonly IFolderRef _inner;

        public CapabilityToggleFolderRef(IFolderRef inner) => _inner = inner;

        public StorageCapability? AtomicCreateOverride { get; set; }
        public int CreateWithContentCalls { get; private set; }
        public int CreateFileCalls { get; private set; }

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => AtomicCreateOverride is { } atomicCreate
            ? _inner.Capabilities with { AtomicCreate = atomicCreate }
            : _inner.Capabilities;
        public StorageProfile Profile => _inner.Profile;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();

        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default) =>
            _inner.GetItemsAsync(cancellationToken);

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default) =>
            _inner.FindFileAsync(name, cancellationToken);

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
        {
            CreateFileCalls++;
            return _inner.CreateFileAsync(name, cancellationToken);
        }

        public Task<IFileRef> CreateFileWithContentAsync(
            string name,
            Func<Stream, CancellationToken, Task> writeAsync,
            CancellationToken cancellationToken = default)
        {
            CreateWithContentCalls++;
            return _inner.CreateFileWithContentAsync(name, writeAsync, cancellationToken);
        }
    }

    /// <summary>包装真实目录：可统计新建次数、注入回读失败/落位星级，或观察写盘区间。</summary>
    private sealed class WrappedFolderRef : IFolderRef
    {
        private readonly IFolderRef _inner;
        private readonly int? _overrideCreatedRating;
        private readonly bool _throwOnSidecarRead;
        private readonly bool _observeWriteScope;

        public WrappedFolderRef(
            IFolderRef inner,
            int? overrideCreatedRating = null,
            bool throwOnSidecarRead = false,
            bool observeWriteScope = false)
        {
            _inner = inner;
            _overrideCreatedRating = overrideCreatedRating;
            _throwOnSidecarRead = throwOnSidecarRead;
            _observeWriteScope = observeWriteScope;
        }

        public int CreateWithContentCalls { get; private set; }
        public bool ActiveWriteScopeObserved { get; private set; }
        public bool IdleWaitBlockedDuringWrite { get; private set; }

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public StorageProfile Profile => _inner.Profile;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();

        public IAsyncEnumerable<IStorageItemRef> GetItemsAsync(CancellationToken cancellationToken = default) =>
            _inner.GetItemsAsync(cancellationToken);

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default) =>
            _inner.FindFileAsync(name, cancellationToken);

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default) =>
            _inner.CreateFileAsync(name, cancellationToken);

        public async Task<IFileRef> CreateFileWithContentAsync(
            string name,
            Func<Stream, CancellationToken, Task> writeAsync,
            CancellationToken cancellationToken = default)
        {
            CreateWithContentCalls++;
            if (_observeWriteScope)
            {
                ActiveWriteScopeObserved = DiskWriteTracker.ActiveCount > 0;
                IdleWaitBlockedDuringWrite = !await DiskWriteTracker
                    .WaitForIdleAsync(TimeSpan.FromMilliseconds(20))
                    .ConfigureAwait(false);
            }

            if (_throwOnSidecarRead)
            {
                var created = await _inner
                    .CreateFileWithContentAsync(name, writeAsync, cancellationToken)
                    .ConfigureAwait(false);
                return new UnreadableFileRef(created);
            }

            if (_overrideCreatedRating is { } rating)
            {
                byte[] bytes = MinimalXmpSidecarBuilder.BuildBytes(rating);
                return await _inner
                    .CreateFileWithContentAsync(
                        name,
                        (stream, token) => stream.WriteAsync(bytes, token).AsTask(),
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return await _inner
                .CreateFileWithContentAsync(name, writeAsync, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>落位后读取失败的 sidecar 引用：用于验证失败真值回读记 Unreadable。</summary>
    private sealed class UnreadableFileRef : IFileRef
    {
        private readonly IFileRef _inner;

        public UnreadableFileRef(IFileRef inner) => _inner = inner;

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public StorageProfile Profile => _inner.Profile;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() =>
            _inner.TryGetEnumeratedBasicProperties();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<Stream>(new IOException("模拟后回读失败"));

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            _inner.GetParentAsync(cancellationToken);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode,
            CancellationToken cancellationToken = default) =>
            _inner.OpenRandomAccessAsync(mode, cancellationToken);

        public Task AtomicWriteAsync(
            Func<Stream, CancellationToken, Task> writeAsync,
            StorageRevision? expectedRevision = null,
            CancellationToken cancellationToken = default) =>
            _inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);

        public Task DeleteAsync(CancellationToken cancellationToken = default) =>
            _inner.DeleteAsync(cancellationToken);
    }

    /// <summary>虚拟目录项视图：承载大小写敏感目录的双 sidecar 候选场景。</summary>
    private sealed class VirtualItemsFolderRef : IFolderRef
    {
        private readonly IFolderRef _inner;
        private readonly IReadOnlyList<IStorageItemRef> _items;

        public VirtualItemsFolderRef(IFolderRef inner, IReadOnlyList<IStorageItemRef> items)
        {
            _inner = inner;
            _items = items;
        }

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public StorageProfile Profile => _inner.Profile;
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

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<IFileRef?>(_items.OfType<IFileRef>().FirstOrDefault(file =>
                string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase)));

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default) =>
            _inner.CreateFileAsync(name, cancellationToken);

        public Task<IFileRef> CreateFileWithContentAsync(
            string name,
            Func<Stream, CancellationToken, Task> writeAsync,
            CancellationToken cancellationToken = default) =>
            _inner.CreateFileWithContentAsync(name, writeAsync, cancellationToken);
    }

    /// <summary>以真实物理文件承载但暴露虚拟名称与独立 StorageId 的文件替身。</summary>
    private sealed class NamedFileRef : IFileRef
    {
        private readonly IFileRef _inner;

        public NamedFileRef(IFileRef inner, string name, StorageItemId storageId)
        {
            _inner = inner;
            Name = name;
            StorageId = storageId;
        }

        public string Name { get; }
        public Uri Path => _inner.Path;
        public StorageItemId StorageId { get; }
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public StorageProfile Profile => _inner.Profile;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();

        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() =>
            _inner.TryGetEnumeratedBasicProperties();

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(cancellationToken);

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            _inner.GetParentAsync(cancellationToken);

        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(
            StorageAccessMode mode,
            CancellationToken cancellationToken = default) =>
            _inner.OpenRandomAccessAsync(mode, cancellationToken);

        public Task AtomicWriteAsync(
            Func<Stream, CancellationToken, Task> writeAsync,
            StorageRevision? expectedRevision = null,
            CancellationToken cancellationToken = default) =>
            _inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);

        public Task DeleteAsync(CancellationToken cancellationToken = default) =>
            _inner.DeleteAsync(cancellationToken);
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
