using Microsoft.Data.Sqlite;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 永久资产库 <c>library.db</c>、可重建 I/O 缓存 <c>io_cache.db</c> 与特征库删除隔离的契约用例。
/// 全部路径位于 <see cref="Program"/> 创建的临时根目录内。
/// </summary>
internal static class PhotoLibraryChecks
{
    private static readonly DateTime WallTime = new(2026, 3, 8, 14, 30, 12, DateTimeKind.Unspecified);

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("照片身份库 / I/O 缓存 / 三库分离");
        string directory = Path.Combine(root, "library-checks");
        Directory.CreateDirectory(directory);
        try
        {
            await VerifySchemaAsync(c);
            await VerifyConnectionPragmasAsync(c);
            await VerifyResolveAsync(c);
            await VerifyConcurrentResolveAsync(c);
            await VerifyAmbiguityAsync(c);
            await VerifyUnidentifiableAsync(c);
            await VerifyRatingsAsync(c);
            await VerifyPersistenceAsync(c);
            await VerifyMultiDotIdentityPersistenceAsync(c);
            await VerifyMigrationBackupAsync(c, directory);
            await VerifyHighSchemaVersionAsync(c, directory);
            await VerifyIoCacheLazyCreationAsync(c);
            await VerifyIoCacheAsync(c);
            await VerifyLegacyMigrationAsync(c, directory);
            await VerifyLegacyWalMigrationAsync(c, directory);
            await VerifyConcurrentLegacyMigrationAsync(c, directory);
            await VerifyFeatureWriteGenerationAsync(c);
            await VerifyFeatureDeleteKeepsLibraryAsync(c);
            VerifyFeatureDatabasePathValidation(c);
            await VerifyConcurrentReadDeleteAsync(c);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static async Task VerifySchemaAsync(Checks c)
    {
        await using var conn = PhotoLibraryDatabase.OpenConnection();
        c.Equal("library.db user_version", (long)PhotoLibraryDatabase.CurrentSchemaVersion,
            await ScalarAsync<long>(conn, "PRAGMA user_version;"));

        string[] tables = await StringsAsync(conn,
            "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;");
        foreach (string table in new[]
                 {
                     "photo_assets", "photo_identities", "photo_name_aliases",
                     "asset_ratings", "rating_sync_log",
                 })
        {
            c.True("library.db 表 " + table, tables.Contains(table, StringComparer.Ordinal));
        }

        string[] indexes = await StringsAsync(conn,
            "SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'idx_%' ORDER BY name;");
        foreach (string index in new[]
                 {
                     "idx_id_ptp_umid", "idx_id_unique_id", "idx_id_serial_shutter",
                     "idx_id_time_stem", "idx_id_time_subsec", "idx_id_legacy_fp", "idx_alias_stem",
                 })
        {
            c.True("library.db 索引 " + index, indexes.Contains(index, StringComparer.Ordinal));
        }

        // 验证候选查询计划走索引，避免大库全表扫描。
        await VerifyCandidateQueryPlanUsesIndexesAsync(c, conn);

        bool captureTimeNotNull = await ColumnNotNullAsync(conn, "photo_identities", "capture_wall_time");
        c.True("capture_wall_time 允许 NULL（L1-only 资产）", !captureTimeNotNull);
    }

    private static async Task VerifyResolveAsync(Checks c)
    {
        var raw = new PhotoIdentityProbe(
            captureWallTime: WallTime,
            captureTzOffset: "+08:00",
            captureSubSec: "450",
            originalStem: "DSC01234",
            cameraMake: "Sony",
            cameraModel: "ILCE-7CM2",
            cameraSerial: "S01",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);

        PhotoAssetResolution created = await PhotoLibraryDatabase.ResolveAssetAsync(raw);
        c.True("L2 首次解析创建资产", created.Created && created.AssetId != null,
            $"kind={created.Kind}, created={created.Created}");
        c.Equal("资产标识使用 UUIDv7", '7', created.AssetId![14]);

        PhotoAssetResolution hit = await PhotoLibraryDatabase.ResolveAssetAsync(raw);
        c.Equal("L2 再次解析命中同一资产", created.AssetId, hit.AssetId);
        c.Equal("L2 命中层级", PhotoIdentityMatchKind.FullSignature, hit.Kind);

        var renamed = new PhotoIdentityProbe(
            captureWallTime: WallTime,
            captureTzOffset: "+08:00",
            captureSubSec: "450",
            originalStem: "westlake_001",
            cameraMake: "Sony",
            cameraModel: "ILCE-7CM2",
            cameraSerial: "S01",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);
        PhotoAssetResolution renamedHit = await PhotoLibraryDatabase.ResolveAssetAsync(renamed);
        c.Equal("L3 改名唯一命中同一资产", created.AssetId, renamedHit.AssetId);
        c.Equal("L3 命中层级", PhotoIdentityMatchKind.RenamedExact, renamedHit.Kind);

        PhotoAssetRecord? asset = await PhotoLibraryDatabase.GetAssetAsync(created.AssetId!);
        c.True("改名后的别名已登记", asset != null && asset.NameAliases.Contains("westlake_001"),
            asset == null ? "资产缺失" : string.Join(",", asset.NameAliases));

        // PTP 先入库（无亚秒），随后本地原图补齐亚秒与曝光签名。
        DateTime ptpTime = WallTime.AddMinutes(5);
        var ptp = new PhotoIdentityProbe(
            captureWallTime: ptpTime,
            captureTzOffset: "+08:00",
            originalStem: "DSC02000",
            cameraMake: "Sony",
            cameraModel: "ILCE-7CM2",
            cameraSerial: "S02");
        PhotoAssetResolution ptpCreated = await PhotoLibraryDatabase.ResolveAssetAsync(ptp);
        c.True("PTP 无亚秒探针创建资产", ptpCreated.Created && ptpCreated.AssetId != null,
            $"kind={ptpCreated.Kind}");

        var local = new PhotoIdentityProbe(
            captureWallTime: ptpTime,
            captureTzOffset: "+08:00",
            captureSubSec: "120",
            originalStem: "DSC02000",
            cameraMake: "Sony",
            cameraModel: "ILCE-7CM2",
            cameraSerial: "S02",
            focalLengthX100: 3500,
            apertureX100: 200,
            exposureUs: 2000,
            iso: 200);
        PhotoAssetResolution enriched = await PhotoLibraryDatabase.ResolveAssetAsync(local);
        c.Equal("PTP 无亚秒资产被本地探针唯一命中", ptpCreated.AssetId, enriched.AssetId);
        c.Equal("PTP 补齐走 L2 层级", PhotoIdentityMatchKind.FullSignature, enriched.Kind);

        PhotoAssetRecord? enrichedAsset = await PhotoLibraryDatabase.GetAssetAsync(ptpCreated.AssetId!);
        c.Equal("Enrich 补齐亚秒", "120", enrichedAsset?.Identity.CaptureSubSec);
        c.Equal("Enrich 补齐曝光时间", 2000L, enrichedAsset?.Identity.ExposureUs);
        c.Equal("Enrich 保留原序列号", "S02", enrichedAsset?.Identity.CameraSerial);
        c.Equal("Enrich 同步更新 LegacyFingerprint 为含亚秒 v2 指纹",
            local.LegacyFingerprint, enrichedAsset?.Identity.LegacyFingerprint);

        // 只读 FindAssetAsync：命中返回对应资产，未入库不建档。
        long beforeFind = await PhotoLibraryDatabase.CountAssetsAsync();
        PhotoIdentityMatch found = await PhotoLibraryDatabase.FindAssetAsync(local);
        c.Equal("FindAssetAsync 命中已存在资产", ptpCreated.AssetId, found.Candidate?.AssetId);
        c.Equal("FindAssetAsync 命中层级", PhotoIdentityMatchKind.FullSignature, found.Kind);

        var unseen = new PhotoIdentityProbe(
            captureWallTime: ptpTime.AddMinutes(9),
            captureSubSec: "999",
            originalStem: "DSC09990",
            cameraModel: "ILCE-7CM2");
        PhotoIdentityMatch missing = await PhotoLibraryDatabase.FindAssetAsync(unseen);
        c.Equal("FindAssetAsync 未入库返回 NoMatch", PhotoIdentityMatchKind.NoMatch, missing.Kind);
        c.Equal("FindAssetAsync 不创建资产", beforeFind, await PhotoLibraryDatabase.CountAssetsAsync());

        // 仅靠 UMID 的资产没有拍摄墙钟，capture_wall_time 落 NULL；补齐主名不重复写入别名表。
        var umidOnly = new PhotoIdentityProbe(
            ptpUmid: "0123456789abcdef",
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution umidCreated = await PhotoLibraryDatabase.ResolveAssetAsync(umidOnly);
        c.True("L1 无墙钟探针创建资产", umidCreated.Created && umidCreated.AssetId != null,
            $"kind={umidCreated.Kind}");
        PhotoAssetRecord? umidAsset = await PhotoLibraryDatabase.GetAssetAsync(umidCreated.AssetId!);
        c.True("L1-only 资产 capture_wall_time 为 NULL", umidAsset?.Identity.CaptureWallTime == null);

        var umidWithStem = new PhotoIdentityProbe(
            ptpUmid: "0123456789abcdef",
            originalStem: "DSC04000",
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution umidHit = await PhotoLibraryDatabase.ResolveAssetAsync(umidWithStem);
        c.Equal("L1 UMID 再次解析命中同一资产", umidCreated.AssetId, umidHit.AssetId);
        c.Equal("L1 命中层级", PhotoIdentityMatchKind.ExactUnique, umidHit.Kind);
        PhotoAssetRecord? umidAfter = await PhotoLibraryDatabase.GetAssetAsync(umidCreated.AssetId!);
        c.Equal("L1 补齐主名", "dsc04000", umidAfter?.Identity.OriginalStem);
        c.Equal("L1 补齐主名不重复写入别名表", 0, umidAfter?.NameAliases.Count ?? -1);
    }

    private static async Task VerifyConcurrentResolveAsync(Checks c)
    {
        long before = await PhotoLibraryDatabase.CountAssetsAsync();
        var probe = new PhotoIdentityProbe(
            captureWallTime: WallTime.AddMinutes(30),
            captureSubSec: "330",
            originalStem: "DSC0CONCURRENT",
            cameraModel: "ILCE-7CM2");
        var resolutions = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => PhotoLibraryDatabase.ResolveAssetAsync(probe)));

        c.Equal("并发身份解析只创建一个资产", 1, resolutions.Count(result => result.Created));
        c.Equal("并发身份解析返回同一 asset_id", 1,
            resolutions.Select(result => result.AssetId).Distinct(StringComparer.Ordinal).Count());
        c.Equal("并发身份解析后资产数只增加一项", before + 1,
            await PhotoLibraryDatabase.CountAssetsAsync());
    }

    private static async Task VerifyAmbiguityAsync(Checks c)
    {
        DateTime wall = WallTime.AddHours(1);
        long before = await PhotoLibraryDatabase.CountAssetsAsync();

        var first = new PhotoIdentityProbe(
            captureWallTime: wall,
            captureSubSec: "100",
            originalStem: "DSC03000",
            cameraModel: "ILCE-7CM2",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);
        var second = new PhotoIdentityProbe(
            captureWallTime: wall,
            captureSubSec: "200",
            originalStem: "DSC03000",
            cameraModel: "ILCE-7CM2",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);
        c.True("同秒不同亚秒分别建库",
            (await PhotoLibraryDatabase.ResolveAssetAsync(first)).Created
            && (await PhotoLibraryDatabase.ResolveAssetAsync(second)).Created);

        long afterSeed = await PhotoLibraryDatabase.CountAssetsAsync();
        c.Equal("歧义用例前置资产数", before + 2, afterSeed);

        var ambiguous = new PhotoIdentityProbe(
            captureWallTime: wall,
            originalStem: "DSC03000",
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution result = await PhotoLibraryDatabase.ResolveAssetAsync(ambiguous);
        c.Equal("无亚秒 PTP 探针命中多候选时为 Ambiguous",
            PhotoIdentityMatchKind.Ambiguous, result.Kind);
        c.True("Ambiguous 不创建资产", result.AssetId == null);
        c.Equal("Ambiguous 后资产数不变", afterSeed, await PhotoLibraryDatabase.CountAssetsAsync());
    }

    private static async Task VerifyUnidentifiableAsync(Checks c)
    {
        long before = await PhotoLibraryDatabase.CountAssetsAsync();
        var probe = new PhotoIdentityProbe(
            originalStem: "screenshot",
            cameraMake: "Apple",
            cameraModel: "IPHONE");
        PhotoAssetResolution result = await PhotoLibraryDatabase.ResolveAssetAsync(probe);
        c.Equal("无墙钟无强唯一键返回 Unidentifiable", PhotoIdentityMatchKind.Unidentifiable, result.Kind);
        c.True("Unidentifiable 不创建资产", result.AssetId == null);
        c.Equal("Unidentifiable 后资产数不变", before, await PhotoLibraryDatabase.CountAssetsAsync());
    }

    private static async Task VerifyRatingsAsync(Checks c)
    {
        var probe = new PhotoIdentityProbe(
            captureWallTime: WallTime.AddHours(2),
            captureSubSec: "700",
            originalStem: "DSC05000",
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution created = await PhotoLibraryDatabase.ResolveAssetAsync(probe);
        string ratedId = created.AssetId!;
        string unratedId = (await PhotoLibraryDatabase.ResolveAssetAsync(new PhotoIdentityProbe(
            captureWallTime: WallTime.AddHours(3),
            captureSubSec: "800",
            originalStem: "DSC06000",
            cameraModel: "ILCE-7CM2"))).AssetId!;

        c.True("未入库星级读取为 null", await PhotoLibraryDatabase.GetRatingAsync(unratedId) == null);

        int revision = await PhotoLibraryDatabase.SetRatingAsync(ratedId, 4, RatingOriginKind.Manual);
        c.Equal("首次写入 revision=1", 1, revision);
        PhotoRatingRecord? rating = await PhotoLibraryDatabase.GetRatingAsync(ratedId);
        c.Equal("星级状态 Rated", PhotoRatingState.Rated, rating?.State);
        c.Equal("星级值 4", 4, rating?.Value);
        c.Equal("星级来源 manual", RatingOriginKind.Manual, rating?.Origin);

        revision = await PhotoLibraryDatabase.SetRatingAsync(ratedId, -1, RatingOriginKind.PtpRate);
        c.Equal("再次写入 revision=2", 2, revision);
        rating = await PhotoLibraryDatabase.GetRatingAsync(ratedId);
        c.Equal("拒绝态 Rejected", PhotoRatingState.Rejected, rating?.State);
        c.Equal("拒绝值 -1", -1, rating?.Value);
        c.Equal("星级来源 ptp_rate", RatingOriginKind.PtpRate, rating?.Origin);

        revision = await PhotoLibraryDatabase.ClearRatingAsync(ratedId, RatingOriginKind.SyncImport);
        c.Equal("显式清除 revision=3", 3, revision);
        rating = await PhotoLibraryDatabase.GetRatingAsync(ratedId);
        c.Equal("显式清除为 Missing", PhotoRatingState.Missing, rating?.State);
        c.True("Missing 的 rating_value 为 NULL", rating?.Value == null);
        c.True("未入库资产仍为 null，与显式 Missing 可区分",
            await PhotoLibraryDatabase.GetRatingAsync(unratedId) == null);

        long logId = await PhotoLibraryDatabase.AppendSyncLogAsync(
            "batch-1", ratedId, "数据库", "DSC05000.ARW",
            PhotoRatingState.Rated, 4, PhotoRatingState.Missing, null, RatingSyncOutcome.Applied);
        IReadOnlyList<RatingSyncLogRecord> log = await PhotoLibraryDatabase.GetSyncLogAsync(ratedId);
        c.True("同步审计写入并读回", log.Count == 1 && log[0].Id == logId);
        c.Equal("同步审计结果 Applied", RatingSyncOutcome.Applied, log.Count == 1 ? log[0].Outcome : default);
    }

    private static async Task VerifyPersistenceAsync(Checks c)
    {
        SqliteConnection.ClearAllPools();
        PhotoAssetResolution again = await PhotoLibraryDatabase.ResolveAssetAsync(new PhotoIdentityProbe(
            captureWallTime: WallTime,
            captureTzOffset: "+08:00",
            captureSubSec: "450",
            originalStem: "DSC01234",
            cameraMake: "Sony",
            cameraModel: "ILCE-7CM2",
            cameraSerial: "S01",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100));
        c.True("重开连接后身份仍命中（未重复建库）",
            again.Kind == PhotoIdentityMatchKind.FullSignature && again.AssetId != null);

        var probe = new PhotoIdentityProbe(
            captureWallTime: WallTime.AddHours(2),
            captureSubSec: "700",
            originalStem: "DSC05000",
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution resolved = await PhotoLibraryDatabase.ResolveAssetAsync(probe);
        PhotoRatingRecord? rating = await PhotoLibraryDatabase.GetRatingAsync(resolved.AssetId!);
        c.True("重开连接后显式 Missing 仍保留", rating?.State == PhotoRatingState.Missing && rating.Revision == 3,
            rating == null ? "无记录" : $"state={rating.State}, revision={rating.Revision}");
    }

    private static async Task VerifyMultiDotIdentityPersistenceAsync(Checks c)
    {
        c.Section("IDEN-01/05 多点文件名持久化与无串星");
        DateTime wall = WallTime.AddDays(10);

        var probeA = new PhotoIdentityProbe(
            captureWallTime: wall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"),
            cameraModel: "ILCE-7CM2");
        c.Equal("DSC.001.jpg 主文件名", "dsc.001", probeA.OriginalStem);
        PhotoAssetResolution createdA = await PhotoLibraryDatabase.ResolveAssetAsync(probeA);
        c.True("多点文件名首次解析创建资产", createdA.Created && createdA.AssetId != null,
            $"kind={createdA.Kind}");

        var roundTripped = new PhotoIdentityProbe(
            captureWallTime: probeA.CaptureWallTime,
            originalStem: probeA.OriginalStem,
            cameraModel: probeA.CameraModel);
        PhotoAssetResolution hitA = await PhotoLibraryDatabase.ResolveAssetAsync(
            PhotoIdentityProbe.Enrich(probeA, roundTripped));
        c.Equal("多点文件名往返规范化仍唯一命中", createdA.AssetId, hitA.AssetId);
        c.Equal("多点文件名往返命中层级", PhotoIdentityMatchKind.FullSignature, hitA.Kind);
        PhotoAssetRecord? storedA = await PhotoLibraryDatabase.GetAssetAsync(createdA.AssetId!);
        c.Equal("library.db 保留完整多点主文件名 dsc.001", "dsc.001", storedA?.Identity.OriginalStem);

        c.Equal("写入 5★ 成功", 1,
            await PhotoLibraryDatabase.SetRatingAsync(createdA.AssetId!, 5, RatingOriginKind.Manual));

        var probeB = new PhotoIdentityProbe(
            captureWallTime: wall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.002.jpg"),
            cameraModel: "ILCE-7CM2");
        PhotoIdentityMatch lookupB = await PhotoLibraryDatabase.FindAssetAsync(probeB);
        c.Equal("同秒无亚秒 DSC.002.jpg 查询 DSC.001.jpg 返回 NoMatch",
            PhotoIdentityMatchKind.NoMatch, lookupB.Kind);
        PhotoAssetResolution resolvedB = await PhotoLibraryDatabase.ResolveAssetAsync(probeB);
        c.True("DSC.002.jpg 建立独立资产",
            resolvedB.Created && resolvedB.AssetId != null && resolvedB.AssetId != createdA.AssetId,
            $"kind={resolvedB.Kind}");
        c.True("DSC.002.jpg 不继承 DSC.001.jpg 的 5★",
            await PhotoLibraryDatabase.GetRatingAsync(resolvedB.AssetId!) == null);

        // 同名多点 RAW + JPEG 共享同一资产。
        DateTime pairWall = wall.AddMinutes(1);
        var pairRaw = new PhotoIdentityProbe(
            captureWallTime: pairWall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.010.ARW"),
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution pairCreated = await PhotoLibraryDatabase.ResolveAssetAsync(pairRaw);
        var pairJpeg = new PhotoIdentityProbe(
            captureWallTime: pairWall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.010.JPG"),
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution pairHit = await PhotoLibraryDatabase.ResolveAssetAsync(pairJpeg);
        c.Equal("同名多点 RAW+JPEG 命中同一资产", pairCreated.AssetId, pairHit.AssetId);
        c.Equal("同名多点 RAW+JPEG 命中层级", PhotoIdentityMatchKind.FullSignature, pairHit.Kind);
        PhotoAssetRecord? pairRecord = await PhotoLibraryDatabase.GetAssetAsync(pairCreated.AssetId!);
        c.Equal("同名多点 RAW+JPEG 主文件名保持 dsc.010", "dsc.010", pairRecord?.Identity.OriginalStem);

        // 多点改名别名：点号后缀在别名表与匹配中保持完整。
        DateTime aliasWall = wall.AddMinutes(3);
        var aliasOriginal = new PhotoIdentityProbe(
            captureWallTime: aliasWall,
            captureSubSec: "333",
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.020.ARW"),
            cameraModel: "ILCE-7CM2",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);
        PhotoAssetResolution aliasCreated = await PhotoLibraryDatabase.ResolveAssetAsync(aliasOriginal);
        var aliasRenamed = new PhotoIdentityProbe(
            captureWallTime: aliasWall,
            captureSubSec: "333",
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.021.JPG"),
            cameraModel: "ILCE-7CM2",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);
        PhotoAssetResolution aliasRenamedResult = await PhotoLibraryDatabase.ResolveAssetAsync(aliasRenamed);
        c.Equal("多点改名按 L3 命中同一资产", aliasCreated.AssetId, aliasRenamedResult.AssetId);
        c.Equal("多点改名命中层级", PhotoIdentityMatchKind.RenamedExact, aliasRenamedResult.Kind);
        PhotoAssetRecord? aliasRecord = await PhotoLibraryDatabase.GetAssetAsync(aliasCreated.AssetId!);
        c.True("多点改名别名保留完整点号后缀",
            aliasRecord != null && aliasRecord.NameAliases.Contains("dsc.021"),
            aliasRecord == null ? "资产缺失" : string.Join(",", aliasRecord.NameAliases));
        PhotoAssetResolution aliasLookup = await PhotoLibraryDatabase.ResolveAssetAsync(new PhotoIdentityProbe(
            captureWallTime: aliasWall,
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.021.JPG"),
            cameraModel: "ILCE-7CM2"));
        c.Equal("多点别名参与 L2 匹配命中同一资产", aliasCreated.AssetId, aliasLookup.AssetId);
        c.Equal("多点别名 L2 命中层级", PhotoIdentityMatchKind.FullSignature, aliasLookup.Kind);

        // 直接改库模拟历史上已截断为 'dsc' 的旧行：读取不改写，多候选碰撞返回 Ambiguous。
        DateTime legacyWall = wall.AddMinutes(2);
        var legacyFirst = new PhotoIdentityProbe(
            captureWallTime: legacyWall,
            captureSubSec: "111",
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.001.jpg"),
            cameraModel: "ILCE-7CM2");
        var legacySecond = new PhotoIdentityProbe(
            captureWallTime: legacyWall,
            captureSubSec: "222",
            originalStem: PhotoIdentityProbe.StemFromFileName("DSC.002.jpg"),
            cameraModel: "ILCE-7CM2");
        PhotoAssetResolution legacyCreatedFirst = await PhotoLibraryDatabase.ResolveAssetAsync(legacyFirst);
        PhotoAssetResolution legacyCreatedSecond = await PhotoLibraryDatabase.ResolveAssetAsync(legacySecond);
        c.True("历史截断样本两条资产分别建库",
            legacyCreatedFirst.Created && legacyCreatedSecond.Created
            && legacyCreatedFirst.AssetId != legacyCreatedSecond.AssetId);

        await using (var conn = PhotoLibraryDatabase.OpenConnection())
        {
            foreach (string assetId in new[] { legacyCreatedFirst.AssetId!, legacyCreatedSecond.AssetId! })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE photo_identities SET original_stem = 'dsc' WHERE asset_id = $id;";
                cmd.Parameters.AddWithValue("$id", assetId);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        PhotoAssetRecord? legacyRecord = await PhotoLibraryDatabase.GetAssetAsync(legacyCreatedFirst.AssetId!);
        c.Equal("历史已截断主文件名读取保持原样", "dsc", legacyRecord?.Identity.OriginalStem);
        c.Equal("历史已截断记录读取不崩溃且别名集合为空", 0, legacyRecord?.NameAliases.Count ?? -1);

        long beforeAmbiguous = await PhotoLibraryDatabase.CountAssetsAsync();
        var legacyIncoming = new PhotoIdentityProbe(
            captureWallTime: legacyWall,
            originalStem: "dsc",
            cameraModel: "ILCE-7CM2");
        PhotoIdentityMatch legacyFind = await PhotoLibraryDatabase.FindAssetAsync(legacyIncoming);
        c.Equal("历史截断行多候选碰撞返回 Ambiguous", PhotoIdentityMatchKind.Ambiguous, legacyFind.Kind);
        c.True("历史截断行 Ambiguous 不携带候选", legacyFind.Candidate is null);
        PhotoAssetResolution legacyResolve = await PhotoLibraryDatabase.ResolveAssetAsync(legacyIncoming);
        c.Equal("历史截断行 Resolve 同样报告 Ambiguous", PhotoIdentityMatchKind.Ambiguous, legacyResolve.Kind);
        c.Equal("历史截断行 Ambiguous 不创建资产", beforeAmbiguous, await PhotoLibraryDatabase.CountAssetsAsync());
        PhotoAssetRecord? legacyAfter = await PhotoLibraryDatabase.GetAssetAsync(legacyCreatedFirst.AssetId!);
        c.Equal("历史截断主文件名在歧义查询后仍未被改写", "dsc", legacyAfter?.Identity.OriginalStem);

        // 既有资产的改名别名保持完整。
        var existing = new PhotoIdentityProbe(
            captureWallTime: WallTime,
            captureTzOffset: "+08:00",
            captureSubSec: "450",
            originalStem: "DSC01234",
            cameraMake: "Sony",
            cameraModel: "ILCE-7CM2",
            cameraSerial: "S01",
            focalLengthX100: 5000,
            apertureX100: 280,
            exposureUs: 1000,
            iso: 100);
        PhotoAssetResolution existingResolution = await PhotoLibraryDatabase.ResolveAssetAsync(existing);
        PhotoAssetRecord? existingAsset = await PhotoLibraryDatabase.GetAssetAsync(existingResolution.AssetId!);
        c.True("多点文件名用例后既有资产仍命中且改名别名完整",
            existingResolution.Kind == PhotoIdentityMatchKind.FullSignature
            && existingAsset != null
            && existingAsset.NameAliases.Contains("westlake_001"),
            existingAsset == null ? "资产缺失" : string.Join(",", existingAsset.NameAliases));
    }

    private static async Task VerifyConnectionPragmasAsync(Checks c)
    {
        await using var conn = PhotoLibraryDatabase.OpenConnection();
        c.Equal("library.db synchronous=FULL", 2L, await ScalarAsync<long>(conn, "PRAGMA synchronous;"));
        c.Equal("library.db foreign_keys=ON", 1L, await ScalarAsync<long>(conn, "PRAGMA foreign_keys;"));
        c.Equal("library.db busy_timeout=5000", 5000L, await ScalarAsync<long>(conn, "PRAGMA busy_timeout;"));

        await using var featureConn = PhotoDatabase.OpenConnection();
        c.Equal("features.db busy_timeout=5000", 5000L, await ScalarAsync<long>(featureConn, "PRAGMA busy_timeout;"));
    }

    private static async Task VerifyMigrationBackupAsync(Checks c, string directory)
    {
        string backupDirectory = Path.Combine(directory, "migration-backup");
        Directory.CreateDirectory(backupDirectory);
        string databasePath = Path.Combine(backupDirectory, "library.db");
        SqliteConnection.ClearAllPools();

        await using (var seed = new SqliteConnection($"Data Source={databasePath};Pooling=false"))
        {
            await seed.OpenAsync();
            await using var cmd = seed.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode=DELETE;
                PRAGMA user_version=1;
                CREATE TABLE photo_assets (asset_id TEXT PRIMARY KEY);
                INSERT INTO photo_assets (asset_id) VALUES ('backup-row');";
            await cmd.ExecuteNonQueryAsync();
        }

        string backupPath;
        await using (var conn = new SqliteConnection($"Data Source={databasePath};Pooling=false"))
        {
            await conn.OpenAsync();
            backupPath = PhotoLibraryDatabase.BackupBeforeMigrationForTest(conn, 1);
        }

        string expectedPath = databasePath + ".v1.bak";
        c.SameId("迁移前备份落在同目录带源版本号",
            LocalStorageIdentity.FromLocalPath(expectedPath),
            LocalStorageIdentity.FromLocalPath(backupPath));
        c.True("迁移前备份文件存在", File.Exists(expectedPath));
        await using (var backup = new SqliteConnection($"Data Source={expectedPath};Pooling=false"))
        {
            await backup.OpenAsync();
            c.Equal("迁移前备份数据完整", "backup-row",
                await ScalarAsync<string>(backup, "SELECT asset_id FROM photo_assets;"));
        }
    }

    private static async Task VerifyHighSchemaVersionAsync(Checks c, string directory)
    {
        string highDirectory = Path.Combine(directory, "high-version");
        Directory.CreateDirectory(highDirectory);
        string databasePath = Path.Combine(highDirectory, "library.db");
        SqliteConnection.ClearAllPools();

        await using (var seed = new SqliteConnection($"Data Source={databasePath};Pooling=false"))
        {
            await seed.OpenAsync();
            await using var cmd = seed.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode=DELETE;
                PRAGMA user_version=99;
                CREATE TABLE photo_assets (asset_id TEXT PRIMARY KEY);
                INSERT INTO photo_assets (asset_id) VALUES ('high-version-row');";
            await cmd.ExecuteNonQueryAsync();
        }

        byte[] before = File.ReadAllBytes(databasePath);
        await c.ThrowsAssignableAsync<PhotoViewer.Core.Platform.UserFacingException>(
            "library.db 高版本迁移返回用户可见错误",
            async () =>
            {
                await using var conn = new SqliteConnection($"Data Source={databasePath};Pooling=false");
                await conn.OpenAsync();
                PhotoLibraryDatabase.MigrateSchemaForTest(conn);
            });

        SqliteConnection.ClearAllPools();
        byte[] after = File.ReadAllBytes(databasePath);
        c.Bytes("library.db 高版本不改写原库字节", before, after);
        await using (var conn = new SqliteConnection($"Data Source={databasePath};Pooling=false"))
        {
            await conn.OpenAsync();
            c.Equal("library.db 高版本数据保持原样", "high-version-row",
                await ScalarAsync<string>(conn, "SELECT asset_id FROM photo_assets;"));
            c.Equal("library.db 高版本号保持原样", 99L, await ScalarAsync<long>(conn, "PRAGMA user_version;"));
        }
    }

    private static async Task VerifyIoCacheLazyCreationAsync(Checks c)
    {
        string path = IoMetadataCacheDatabase.DatabasePath;
        c.True("io_cache 初始化不创建空库", !File.Exists(path), path);

        c.True("io_cache 无库读取为未命中",
            await IoMetadataCacheDatabase.ReadAsync("lazy-storage", 1, 1) == null);
        c.Equal("io_cache 无库按存储失效为空操作",
            0, await IoMetadataCacheDatabase.InvalidateStorageAsync("lazy-storage"));
        c.True("io_cache 无库按键失效为空操作",
            !await IoMetadataCacheDatabase.InvalidateAsync("lazy-storage", 1, 1));
        c.Equal("io_cache 无库清空为空操作", 0, await IoMetadataCacheDatabase.ClearAsync());
        c.Equal("io_cache 无库计数为零", 0L, await IoMetadataCacheDatabase.CountAsync());
        c.True("io_cache 读/失效后仍不生成库文件", !File.Exists(path), path);

        await IoMetadataCacheDatabase.WriteAsync("lazy-storage", 1, 1, [1]);
        c.True("io_cache 首次写入后生成库文件", File.Exists(path), path);
        c.Equal("io_cache 首次写入后可读", 1,
            (await IoMetadataCacheDatabase.ReadAsync("lazy-storage", 1, 1))?.Length ?? -1);
        c.True("io_cache 首次写入后可按键失效",
            await IoMetadataCacheDatabase.InvalidateAsync("lazy-storage", 1, 1));
    }

    private static async Task VerifyFeatureWriteGenerationAsync(Checks c)
    {
#if PHOTOVIEWER_DINO
        string fingerprint = "a1-generation-stale";
        var input = new PhotoFingerprintInput
        {
            FilenameNoExt = "a1-generation",
            CaptureTime = WallTime.AddHours(5),
            CaptureSubSec = "111",
        };

        long staleGeneration = PhotoDatabase.CaptureWriteGeneration();
        c.True("写入代际可捕获", staleGeneration > 0, staleGeneration.ToString());

        DinoFeatureCache.TryPutMemoryCache(
            fingerprint, [0.5f], staleGeneration, DinoFeatureCache.CaptureCacheEpoch());
        AnalysisResultCache.PutImmediate("a1-reset-cache", new AnalysisResultCache.Entry());
        int recheckRequests = 0;
        Action onRecheck = () => recheckRequests++;
        ShakeFlagService.RecheckRequested += onRecheck;
        try
        {
            await PhotoDatabase.DeleteDatabaseAsync();
        }
        finally
        {
            ShakeFlagService.RecheckRequested -= onRecheck;
        }

        c.True("清库推进写入代际", !PhotoDatabase.IsWriteGenerationCurrent(staleGeneration));
        bool applied = await PhotoDatabase.WriteIndexedAsync(
            input, fingerprint, "a1-test-model", [1, 2, 3], null, null, null,
            writeGeneration: staleGeneration);
        c.True("旧代际写入被静默丢弃", !applied);
        c.True("旧代际写入未回写磁盘", await PhotoDatabase.GetAsync(fingerprint) == null);
        c.Equal("清库后特征库保持干净", 0L, await PhotoDatabase.CountAsync());

        c.True("清库后 DINO 进程缓存失效", await DinoFeatureCache.ReadAsync(fingerprint) == null);
        c.True("清库后分析派生缓存失效", AnalysisResultCache.TryGetImmediate("a1-reset-cache") == null);
        c.True("清库后抖动判定请求重新评估", recheckRequests > 0, recheckRequests.ToString());

        long currentGeneration = PhotoDatabase.CaptureWriteGeneration();
        bool currentApplied = await PhotoDatabase.WriteIndexedAsync(
            input, fingerprint, "a1-test-model", [4, 5, 6], null, null, null,
            writeGeneration: currentGeneration);
        c.True("当前代际写入正常落库", currentApplied && await PhotoDatabase.GetAsync(fingerprint) != null);
#endif
    }

    private static async Task VerifyIoCacheAsync(Checks c)
    {
        byte[] payload = [1, 2, 3, 4, 5];
        await IoMetadataCacheDatabase.WriteAsync("storage-a", 12345, 1000, payload);
        byte[]? hit = await IoMetadataCacheDatabase.ReadAsync("storage-a", 12345, 1000);
        c.True("io_cache 同修订键命中", hit != null && hit.AsSpan().SequenceEqual(payload));

        c.True("io_cache 修订键不匹配视为未命中",
            await IoMetadataCacheDatabase.ReadAsync("storage-a", 12345, 2000) == null);
        c.True("io_cache 大小不匹配视为未命中",
            await IoMetadataCacheDatabase.ReadAsync("storage-a", 999, 1000) == null);

        c.True("io_cache 按键失效", await IoMetadataCacheDatabase.InvalidateAsync("storage-a", 12345, 1000));
        c.True("失效后读取为空", await IoMetadataCacheDatabase.ReadAsync("storage-a", 12345, 1000) == null);

        await IoMetadataCacheDatabase.WriteAsync("storage-b", 10, 20, [9, 8, 7]);
        await IoMetadataCacheDatabase.WriteAsync("storage-b", 11, 21, [6, 5, 4]);
        int removed = await IoMetadataCacheDatabase.ClearAsync();
        c.True("io_cache 清库删除全部条目", removed == 2);
        c.Equal("io_cache 清库后条目数归零", 0L, await IoMetadataCacheDatabase.CountAsync());

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await c.ThrowsAssignableAsync<OperationCanceledException>(
            "io_cache 操作接受取消令牌",
            () => IoMetadataCacheDatabase.ClearAsync(cancellation.Token));
        c.Equal("取消尝试后缓存库仍可正常读取", 0L, await IoMetadataCacheDatabase.CountAsync());

        PhotoAssetRecord? asset = await PhotoLibraryDatabase.GetAssetAsync(
            (await PhotoLibraryDatabase.ResolveAssetAsync(new PhotoIdentityProbe(
                captureWallTime: WallTime.AddHours(2),
                captureSubSec: "700",
                originalStem: "DSC05000",
                cameraModel: "ILCE-7CM2"))).AssetId!);
        c.True("io_cache 清库不影响 library 资产", asset != null);
    }

    private static async Task VerifyLegacyMigrationAsync(Checks c, string directory)
    {
        string legacyDirectory = Path.Combine(directory, "legacy-migration");
        Directory.CreateDirectory(legacyDirectory);
        string legacyPath = Path.Combine(legacyDirectory, "photos.db");
        string featuresPath = Path.Combine(legacyDirectory, "features.db");

        await using (var conn = new SqliteConnection($"Data Source={legacyPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode=WAL;
                CREATE TABLE photos (fingerprint TEXT PRIMARY KEY, payload TEXT NOT NULL);
                INSERT INTO photos (fingerprint, payload) VALUES ('legacy-row', 'kept');";
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        bool migrated = PhotoDatabase.MigrateLegacyDefaultDatabaseForTest(legacyDirectory);
        c.True("默认目录 photos.db 迁移为 features.db", migrated);
        c.True("迁移后旧 photos.db 不存在", !File.Exists(legacyPath));
        c.True("迁移后旧 -wal / -shm 不存在",
            !File.Exists(legacyPath + "-wal") && !File.Exists(legacyPath + "-shm"));
        c.True("迁移后 features.db 存在", File.Exists(featuresPath));

        await using (var conn = new SqliteConnection($"Data Source={featuresPath}"))
        {
            await conn.OpenAsync();
            c.Equal("迁移后数据完整", "kept",
                await ScalarAsync<string>(conn, "SELECT payload FROM photos WHERE fingerprint = 'legacy-row';"));
        }

        c.True("features.db 已存在时不重复迁移",
            !PhotoDatabase.MigrateLegacyDefaultDatabaseForTest(legacyDirectory));
    }

    private static async Task VerifyLegacyWalMigrationAsync(Checks c, string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            c.Skip("活动 WAL 在线备份迁移", "Windows 上活动连接会阻止删除旧库，覆盖保留旧库的降级路径而非删除路径");
            return;
        }

        string walDirectory = Path.Combine(directory, "legacy-wal-migration");
        Directory.CreateDirectory(walDirectory);
        string legacyPath = Path.Combine(walDirectory, "photos.db");
        string featuresPath = Path.Combine(walDirectory, "features.db");

        await using var seed = new SqliteConnection($"Data Source={legacyPath}");
        await seed.OpenAsync();
        await using (var cmd = seed.CreateCommand())
        {
            cmd.CommandText = @"
                PRAGMA journal_mode=WAL;
                CREATE TABLE photos (fingerprint TEXT PRIMARY KEY, payload TEXT NOT NULL);
                INSERT INTO photos (fingerprint, payload) VALUES ('wal-row', 'wal-kept');";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var reader = new SqliteConnection($"Data Source={legacyPath}");
        await reader.OpenAsync();
        using var readTransaction = reader.BeginTransaction();
        await using (var cmd = reader.CreateCommand())
        {
            cmd.Transaction = readTransaction;
            cmd.CommandText = "SELECT COUNT(*) FROM photos;";
            _ = await cmd.ExecuteScalarAsync();
        }

        c.True("迁移前存在未 checkpoint 的 WAL", File.Exists(legacyPath + "-wal"));
        c.True("活动 WAL 通过在线备份完成迁移",
            PhotoDatabase.MigrateLegacyDefaultDatabaseForTest(walDirectory));
        c.True("在线备份后旧库已清理", !File.Exists(legacyPath));

        await using (var conn = new SqliteConnection($"Data Source={featuresPath}"))
        {
            await conn.OpenAsync();
            c.Equal("活动 WAL 中的数据完整迁移", "wal-kept",
                await ScalarAsync<string>(conn, "SELECT payload FROM photos WHERE fingerprint = 'wal-row';"));
        }
    }

    private static async Task VerifyConcurrentLegacyMigrationAsync(Checks c, string directory)
    {
        string migrationDirectory = Path.Combine(directory, "legacy-concurrent-migration");
        Directory.CreateDirectory(migrationDirectory);
        string legacyPath = Path.Combine(migrationDirectory, "photos.db");
        string featuresPath = Path.Combine(migrationDirectory, "features.db");
        // 模拟上次迁移中途崩溃残留的 .migrating 临时文件，验证迁移仍能原子恢复并覆盖清理。
        File.WriteAllText(featuresPath + ".migrating", "corrupt-partial");
        await using (var conn = new SqliteConnection($"Data Source={legacyPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE photos (fingerprint TEXT PRIMARY KEY, payload TEXT NOT NULL);" +
                "INSERT INTO photos VALUES ('concurrent-row', 'concurrent-kept');";
            await cmd.ExecuteNonQueryAsync();
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => PhotoDatabase.MigrateLegacyDefaultDatabaseForTest(migrationDirectory))));
        c.Equal("并发旧库迁移只执行一次", 1, results.Count(result => result));
        c.True("并发迁移后旧库已清理", !File.Exists(legacyPath));
        await using (var conn = new SqliteConnection($"Data Source={featuresPath}"))
        {
            await conn.OpenAsync();
            c.Equal("并发迁移数据完整", "concurrent-kept",
                await ScalarAsync<string>(conn, "SELECT payload FROM photos WHERE fingerprint = 'concurrent-row';"));
        }
    }

    private static async Task VerifyFeatureDeleteKeepsLibraryAsync(Checks c)
    {
        string libraryPath = PhotoLibraryDatabase.DatabasePath;
        string ioCachePath = IoMetadataCacheDatabase.DatabasePath;

        var probe = new PhotoIdentityProbe(
            captureWallTime: WallTime.AddHours(4),
            captureSubSec: "900",
            originalStem: "DSC07000",
            cameraModel: "ILCE-7CM2");
        string assetId = (await PhotoLibraryDatabase.ResolveAssetAsync(probe)).AssetId!;
        await PhotoLibraryDatabase.SetRatingAsync(assetId, 5, RatingOriginKind.Manual);

        var featureInput = new PhotoFingerprintInput
        {
            FilenameNoExt = "a1-delete-guard",
            CaptureTime = WallTime.AddHours(6),
            CaptureSubSec = "222",
        };
        const string featureFingerprint = "a1-delete-guard";
        await PhotoDatabase.WriteIndexedAsync(
            featureInput, featureFingerprint, "a1-test-model", [7, 8, 9], null, null, null);

#if PHOTOVIEWER_DINO
        await PhotoDatabase.DeleteDatabaseAsync();
        c.Equal("清库后特征库为空", 0L, await PhotoDatabase.CountAsync());
#else
        long beforeCount = await PhotoDatabase.CountAsync();
        await c.ThrowsAssignableAsync<NotSupportedException>(
            "标准版清库入口显式拒绝", () => PhotoDatabase.DeleteDatabaseAsync());
        c.Equal("标准版清库被拒后特征库不变", beforeCount, await PhotoDatabase.CountAsync());
        c.True("标准版清库被拒后记录仍在",
            await PhotoDatabase.GetAsync(featureFingerprint) != null);
#endif

        c.True("删除特征库不会发现 library.db", File.Exists(libraryPath));
        c.True("删除特征库不会发现 io_cache.db", File.Exists(ioCachePath));

        PhotoAssetRecord? asset = await PhotoLibraryDatabase.GetAssetAsync(assetId);
        PhotoRatingRecord? rating = await PhotoLibraryDatabase.GetRatingAsync(assetId);
        c.True("删除特征库后 library 资产仍在", asset != null && asset.Identity.OriginalStem == "dsc07000");
        c.True("删除特征库后 library 星级仍在",
            rating is { State: PhotoRatingState.Rated, Value: 5, Revision: 1 });
    }

    private static void VerifyFeatureDatabasePathValidation(Checks c)
    {
        string directory = Path.GetDirectoryName(PhotoDatabase.DatabasePath)!;
        (string Label, string? Path)[] dangerousPaths =
        [
            ("library.db", PhotoLibraryDatabase.DatabasePath),
            ("io_cache.db", IoMetadataCacheDatabase.DatabasePath),
            ("features.db-wal", Path.Combine(directory, "features.db-wal")),
            ("features.db-shm", Path.Combine(directory, "features.db-shm")),
            ("features.db-journal", Path.Combine(directory, "features.db-journal")),
            ("空路径", ""),
            ("空白路径", "   "),
            ("null 路径", null),
            ("已存在目录", directory),
        ];

        foreach (var (label, path) in dangerousPaths)
        {
            c.ThrowsExact<InvalidOperationException>(
                "清除特征库拒绝危险路径：" + label,
                () => PhotoDatabase.ValidateFeatureDatabasePathForClear(path));
        }

        c.ThrowsExact<InvalidOperationException>(
            "清除特征库拒绝大小写变体资产库路径",
            () => PhotoDatabase.ValidateFeatureDatabasePathForClear(
                Path.Combine(directory, "LIBRARY.DB")));
    }

    private static async Task VerifyConcurrentReadDeleteAsync(Checks c)
    {
#if PHOTOVIEWER_DINO
        string libraryPath = PhotoLibraryDatabase.DatabasePath;
        string ioCachePath = IoMetadataCacheDatabase.DatabasePath;
        string databasePath = PhotoDatabase.DatabasePath;

        // 写入多组带大 payload 的三表种子数据，确保 WAL 中有真实帧。
        byte[] clsBlob = new byte[32 * 1024];
        byte[] patchBlob = new byte[256 * 1024];
        Array.Fill(clsBlob, (byte)7);
        Array.Fill(patchBlob, (byte)9);
        for (int i = 1; i <= 2; i++)
        {
            var seedInput = new PhotoFingerprintInput
            {
                FilenameNoExt = "a1-concurrent-read-" + i,
                CaptureTime = WallTime.AddHours(6 + i),
                CaptureSubSec = "33" + i,
            };
            bool seeded = await PhotoDatabase.WriteIndexedAsync(
                seedInput, "a1-concurrent-read-" + i, "a1-test-model",
                clsBlob, patchBlob, null, null);
            c.True($"并发读清库前置：写入第 {i} 组三表种子数据", seeded);
        }

        await using (var seedCheck = PhotoDatabase.OpenConnection())
        {
            c.Equal("并发读清库前置：photos 有种子行", 2L,
                await ScalarAsync<long>(seedCheck, "SELECT COUNT(*) FROM photos;"));
            c.Equal("并发读清库前置：photo_features 有种子行", 2L,
                await ScalarAsync<long>(seedCheck, "SELECT COUNT(*) FROM photo_features;"));
            c.Equal("并发读清库前置：photo_patches 有种子行", 2L,
                await ScalarAsync<long>(seedCheck, "SELECT COUNT(*) FROM photo_patches;"));

            // 最后一条 DELETE 被拒绝时，前两张表也必须回滚，原始错误保留给调用方。
            await using var command = seedCheck.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER block_clear BEFORE DELETE ON photos
                BEGIN SELECT RAISE(ABORT, 'test: reject feature clear'); END;
                """;
            await command.ExecuteNonQueryAsync();
            try
            {
                await c.ThrowsAssignableAsync<SqliteException>("清库保留非锁冲突的 SQLite 错误",
                    () => PhotoDatabase.DeleteDatabaseAsync());
                foreach (var table in new[] { "photos", "photo_features", "photo_patches" })
                    c.Equal($"清库中止后 {table} 保留全部记录", 2L,
                        await ScalarAsync<long>(seedCheck, $"SELECT COUNT(*) FROM {table};"));
            }
            finally
            {
                command.CommandText = "DROP TRIGGER block_clear;";
                await command.ExecuteNonQueryAsync();
            }
        }

        // 长读事务持有活跃 WAL read mark，跨 DeleteDatabaseAsync() 全程保持。
        await using (var readerConn = PhotoDatabase.OpenConnection())
        {
            await using var readTx = readerConn.BeginTransaction(
                System.Data.IsolationLevel.Serializable, deferred: true);
            var snapshotFingerprints = new List<string>();

            {
                await using var snapshotCmd = readerConn.CreateCommand();
                snapshotCmd.Transaction = readTx;
                snapshotCmd.CommandText = "SELECT fingerprint FROM photos ORDER BY fingerprint;";
                await using var snapshotReader = await snapshotCmd.ExecuteReaderAsync();
                bool hasFirstRow = await snapshotReader.ReadAsync();
                c.True("长读事务读取到快照首行", hasFirstRow);
                if (hasFirstRow) snapshotFingerprints.Add(snapshotReader.GetString(0));

                Exception? deleteFailure = null;
                try
                {
                    await PhotoDatabase.DeleteDatabaseAsync();
                }
                catch (Exception ex)
                {
                    deleteFailure = ex;
                }

                c.True("长读事务并发清库成功返回", deleteFailure == null,
                    deleteFailure?.ToString() ?? string.Empty);
                c.True("WAL 仍有活跃读者时清库检测到 checkpoint busy",
                    PhotoDatabase.LastDeleteCheckpointBusyForTest);
                c.True("checkpoint busy 时保留特征库主文件", File.Exists(databasePath));
                c.True("checkpoint busy 时保留 -wal 侧文件", File.Exists(databasePath + "-wal"));

                while (await snapshotReader.ReadAsync())
                {
                    snapshotFingerprints.Add(snapshotReader.GetString(0));
                }
            }

            c.Equal("长读事务快照仍完整读出全部行", 2, snapshotFingerprints.Count);
            c.True("长读事务快照内容未被清库破坏",
                snapshotFingerprints.Contains("a1-concurrent-read-1")
                && snapshotFingerprints.Contains("a1-concurrent-read-2"));

            async Task<long> SnapshotCountAsync(string table)
            {
                await using var cmd = readerConn.CreateCommand();
                cmd.Transaction = readTx;
                cmd.CommandText = $"SELECT COUNT(*) FROM {table};";
                return (long)(await cmd.ExecuteScalarAsync())!;
            }

            c.Equal("长读事务快照 photos 行数不变", 2L, await SnapshotCountAsync("photos"));
            c.Equal("长读事务快照 photo_features 行数不变", 2L, await SnapshotCountAsync("photo_features"));
            c.Equal("长读事务快照 photo_patches 行数不变", 2L, await SnapshotCountAsync("photo_patches"));

            c.Equal("新连接立即看到特征库已清空", 0L, await PhotoDatabase.CountAsync());
            await using (var freshConn = PhotoDatabase.OpenConnection())
            {
                c.Equal("新连接 photo_features 已清空", 0L,
                    await ScalarAsync<long>(freshConn, "SELECT COUNT(*) FROM photo_features;"));
                c.Equal("新连接 photo_patches 已清空", 0L,
                    await ScalarAsync<long>(freshConn, "SELECT COUNT(*) FROM photo_patches;"));
            }

            c.True("清库后 library.db 不受影响", File.Exists(libraryPath));
            c.True("清库后 io_cache.db 不受影响", File.Exists(ioCachePath));
        }

        // 长读事务已释放：再次清库应完成 checkpoint 与物理空间回收。
        long staleGeneration = PhotoDatabase.CaptureWriteGeneration();
        await PhotoDatabase.DeleteDatabaseAsync();
        c.True("读者关闭后清库 checkpoint 不再 busy",
            !PhotoDatabase.LastDeleteCheckpointBusyForTest);
        c.Equal("空闲清库后特征库为空", 0L, await PhotoDatabase.CountAsync());
        c.True("空闲清库后特征库主文件仍存在", File.Exists(databasePath));

        var postInput = new PhotoFingerprintInput
        {
            FilenameNoExt = "a1-post-idle-clear",
            CaptureTime = WallTime.AddHours(9),
            CaptureSubSec = "444",
        };
        c.True("空闲清库后旧代际写入被静默丢弃", !await PhotoDatabase.WriteIndexedAsync(
            postInput, "a1-post-idle-clear", "a1-test-model", [1, 2, 3], null, null, null,
            writeGeneration: staleGeneration));
        long currentGeneration = PhotoDatabase.CaptureWriteGeneration();
        c.True("空闲清库后当前代际写入正常落库", await PhotoDatabase.WriteIndexedAsync(
            postInput, "a1-post-idle-clear", "a1-test-model", [4, 5, 6], null, null, null,
            writeGeneration: currentGeneration));
        c.True("空闲清库后新写入可读取",
            await PhotoDatabase.GetAsync("a1-post-idle-clear") != null);
#endif
    }

    private static async Task<T> ScalarAsync<T>(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        object? value = await cmd.ExecuteScalarAsync();
        return (T)Convert.ChangeType(value!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string[]> StringsAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add(reader.GetString(0));
        return values.ToArray();
    }

    private static async Task<bool> ColumnNotNullAsync(SqliteConnection conn, string table, string column)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (!string.Equals(reader.GetString(1), column, StringComparison.Ordinal)) continue;
            return reader.GetInt32(3) != 0;
        }

        return false;
    }

    private static async Task VerifyCandidateQueryPlanUsesIndexesAsync(Checks c, SqliteConnection conn)
    {
        var probe = new PhotoIdentityProbe(
            ptpUmid: "0123456789abcdef",
            imageUniqueId: "fedcba9876543210",
            shutterCount: 1234,
            captureWallTime: WallTime,
            cameraSerial: "S01");

        await using var cmd = conn.CreateCommand();
        string? subquery = PhotoLibraryDatabase.BuildCandidateAssetIdQuery(cmd, probe);
        c.True("候选子查询已构造", !string.IsNullOrEmpty(subquery));
        cmd.CommandText = $"EXPLAIN QUERY PLAN SELECT asset_id FROM photo_identities WHERE asset_id IN ({subquery});";

        var planLines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) planLines.Add(reader.GetString(3));

        string plan = string.Join(" | ", planLines);
        c.True("候选查询计划不含全表扫描 SCAN photo_identities",
            !planLines.Any(line => line.Contains("SCAN photo_identities", StringComparison.Ordinal)),
            plan);
        c.True("候选查询命中 idx_id_time_stem", plan.Contains("idx_id_time_stem", StringComparison.Ordinal), plan);
        c.True("候选查询命中 idx_id_ptp_umid", plan.Contains("idx_id_ptp_umid", StringComparison.Ordinal), plan);
        c.True("候选查询命中 idx_id_unique_id", plan.Contains("idx_id_unique_id", StringComparison.Ordinal), plan);
        c.True("候选查询命中 idx_id_serial_shutter", plan.Contains("idx_id_serial_shutter", StringComparison.Ordinal), plan);

        // 全零占位键不进入 L1 查询分支。
        await using var zeroCmd = conn.CreateCommand();
        var zeroProbe = new PhotoIdentityProbe(
            ptpUmid: "0000000000000000",
            imageUniqueId: "0000000000000000",
            cameraSerial: "0000",
            shutterCount: 10);
        c.True("全零占位键不生成候选查询分支",
            PhotoLibraryDatabase.BuildCandidateAssetIdQuery(zeroCmd, zeroProbe) is null);
    }
}
