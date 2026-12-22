using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// Core 存储契约自检入口：全部用例只操作 <c>Path.GetTempPath()/PhotoViewer.CoreContractCheck/&lt;guid&gt;</c>，
/// 结束时清理；任何失败逐项输出并非零退出。
/// </summary>
internal static class Program
{
    /// <summary>契约自检依赖的仓库夹具；缺失时直接失败，不在半套素材上跑出误导性的部分结果。</summary>
    private static readonly (string Path, string Purpose)[] RequiredFixtures =
    [
        ("Fixtures/jpeg/color-srgb.jpg", "1200×800 sRGB 色卡，内嵌 Rating=3 与 ICC"),
        ("Fixtures/heif/color-srgb.heic", "同色卡 HEVC HEIF，容器内 canonical XMP，内嵌 Rating=3"),
        ("Fixtures/raw/A7C01489.ARW", "真实 ILCE-7CM2 RAW，IFD0 tag 700 canonical XMP 与固定 DocumentID"),
        ("Fixtures/raw/A7C01495.ARW", "第二张真实 RAW，用于 0..5/-1 往返"),
        ("Fixtures/xmp/acr19-develop-sidecar.xmp", "脱敏 ACR 19 调色 sidecar，含 Table_/FilterList/Look 与初始 Rating=3"),
    ];

    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--app-data-root-readonly-probe")
            return AppDataRootChecks.RunReadOnlyProbe(args[1]);

        Console.WriteLine("Core 存储契约自检");
        if (!CheckRequiredFixtures()) return 1;

        var checks = new Checks();
        var assemblyGateRan = false;
        var root = Path.Combine(
            Path.GetTempPath(),
            "PhotoViewer.CoreContractCheck",
            Guid.NewGuid().ToString("N"));

        Console.WriteLine("临时根目录：" + root);
        Directory.CreateDirectory(root);
        // 数据根必须先于任何数据库、压测与内存日志类型：进程只初始化一次，全部验收文件落临时根。
#if PHOTOVIEWER_DINO
        const string productKey = PhotoViewer.Core.Platform.AppDataRootProductKeys.Ai;
#else
        const string productKey = PhotoViewer.Core.Platform.AppDataRootProductKeys.Standard;
#endif
        try
        {
            PhotoViewer.Core.Platform.AppDataRoot.Initialize(
                productKey,
                root,
                PhotoViewer.Core.Platform.AppDataRootProfile.Desktop,
                Path.Combine(root, "app-data"));

            // 先固定隔离数据库路径：评级写回等用例会经 MainViewModel 同步特征库，
            // 若等到分析用例才初始化，默认路径已落到用户目录。
            // 三个库分别落在临时根目录：library.db 为永久资产，features 库删除用例只作用于特征库。
            PhotoViewer.Core.Database.PhotoDatabase.Initialize(PhotoViewer.Core.Platform.AppDataRoot.FeatureDatabasePath);
            PhotoViewer.Core.Database.PhotoLibraryDatabase.Initialize(PhotoViewer.Core.Platform.AppDataRoot.LibraryDatabasePath);
            PhotoViewer.Core.Database.IoMetadataCacheDatabase.Initialize(PhotoViewer.Core.Platform.AppDataRoot.IoCacheDatabasePath);

            // APP-05：自检进程的平台端口一律显式注入测试替身，不依赖共享层默认回退。
            TestPlatform.RegisterAssemblyDoubles(PhotoViewer.Core.Platform.AppDataRoot.LogsDirectory);
        }
        catch (Exception exception)
        {
            Console.WriteLine("隔离数据根或数据库初始化失败：" + exception);
            return 1;
        }

        try
        {
            ArchitectureDependencyChecks.Run(checks);
            BuildHygieneChecks.Run(checks);
            BackendSpecParameterChecks.Run(checks);
            AppDataRootChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            PresentationCacheChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            ProxyFitExactChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            DecodeScaleChecks.Run(checks);
            PrefetchPlanningChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            PrefetchLifecycleChecks.RunAsync(checks, root).GetAwaiter().GetResult();
#if DEBUG || PHOTOVIEWER_BENCHMARK
            StressFlipDriverChecks.Run(checks);
#endif
            StorageItemIdChecks.Run(checks, root);
            StorageProfileChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            StorageSchedulingChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            StorageIdentityRegressionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            LocalFileRefChecks.Run(checks, root);
            LocalFolderChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            BufferedHeaderStreamChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            MaterializedFileCacheChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RandomAccessChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            AtomicWriteChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            DeleteChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            XmpChecks.Run(checks, root);
            OpenRequestChannelChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            XmpContainerChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            ContainerSafetyRegressionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            PhotoGroupChecks.Run(checks, root);
            FilmstripPositioningChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RatingChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RatingTransactionRegressionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            SettingsChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RefreshRegressionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            MetadataSessionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            StatusMessageChecks.Run(checks);
            StringCatalogChecks.Run(checks);
            TooltipTextChecks.Run(checks);
            SettingsPresentationChecks.Run(checks);
            PhotoMenuCatalogChecks.Run(checks);
            PhotoHintTextChecks.Run(checks);
            RatingSourcesLayoutChecks.Run(checks);
            RatingControlChecks.Run(checks);
            ToolbarFlowLayoutChecks.Run(checks);
            FilmCardGeometryChecks.Run(checks);
            AnalysisPanelGeometryChecks.Run(checks);
            ExifBlockGeometryChecks.Run(checks);
            WideFilterLayoutChecks.Run(checks);
            MobileFilterLayoutChecks.Run(checks);
            TitleBarLayoutChecks.Run(checks);
            ScreenFormChecks.Run(checks);
            PhoneScreenLayoutChecks.Run(checks);
            ShellPaneLayoutChecks.Run(checks);
            PhotoViewportChecks.Run(checks);
            MemoryAdmissionChecks.Run(checks);
            RecentTextureCacheChecks.Run(checks);
            HeifHardwareChecks.Run(checks);
            AnalysisEditionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            PhotoIdentityChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            PhotoLibraryChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RatingDatabaseIntegrationChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RatingSyncChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            StorageWriteLockChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            XmpDevelopSidecarChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            XmpDevelopScalarReaderChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RawDevelopProfileCatalogChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RawDevelopProfileDigestChecks.Run(checks);
            RawDevelopSessionChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RawDevelopViewModelChecks.RunAsync(checks, root).GetAwaiter().GetResult();
            RefreshRegressionChecks.VerifyRawDevelopSidecarRefreshAsync(checks, root).GetAwaiter().GetResult();
            BootstrapAssemblyChecks.Run(checks, root);
            assemblyGateRan = true;
        }
        catch (Exception exception)
        {
            checks.Fail("测试执行", "未处理的异常：" + exception);
        }
        finally
        {
            // 装配与日志门禁不依赖其它用例的结论：即使前面的用例抛异常，门禁仍要在本轮执行。
            if (!assemblyGateRan)
            {
                try
                {
                    BootstrapAssemblyChecks.Run(checks, root);
                }
                catch (Exception gateFailure)
                {
                    checks.Fail("装配门禁执行", gateFailure.ToString());
                }
            }

            // 连接池可能仍持有临时库文件句柄，先清池再删临时目录。
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
            catch (Exception poolFailure) { Console.WriteLine("清理数据库连接池失败：" + poolFailure.Message); }
            Cleanup(root);
        }

        Console.WriteLine();
        Console.WriteLine($"合计 {checks.Passed} PASS / {checks.Skipped} SKIP / {checks.Failures} FAIL");
        Console.WriteLine(checks.Failures == 0 ? "ALL PASS" : $"{checks.Failures} FAIL");
        return checks.Failures == 0 ? 0 : 1;
    }

    private static bool CheckRequiredFixtures()
    {
        var missing = RequiredFixtures.Where(item => !File.Exists(item.Path)).ToArray();
        Console.WriteLine($"验收素材：{RequiredFixtures.Length - missing.Length}/{RequiredFixtures.Length} 就绪");
        if (missing.Length == 0) return true;

        foreach (var (path, purpose) in missing)
            Console.WriteLine($"  缺少夹具 {path}（{purpose}）");
        Console.WriteLine("验收素材不全，未运行用例；请检出仓库内对应文件后再跑。");
        return false;
    }

    private static void Cleanup(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
            Console.WriteLine("已清理临时目录");
            return;
        }
        catch (Exception first)
        {
            Console.WriteLine("临时目录首次清理失败：" + first.Message);
        }

        // 只读权限文件（权限用例会临时设置）重置后再删一次。
        try
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
            }
            else
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            Directory.Delete(root, recursive: true);
            Console.WriteLine("已清理临时目录（重置只读后）");
        }
        catch (Exception exception)
        {
            Console.WriteLine("警告：临时目录清理失败，需手动删除 " + root + "：" + exception.Message);
        }
    }
}
