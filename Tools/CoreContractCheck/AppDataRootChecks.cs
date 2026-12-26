using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Platform;

namespace CoreContractCheck;

/// <summary>
/// ARCH-06/08 数据根布局与 IDEN-05 指纹口径：桌面双版目录隔离、覆盖根、不可写探针，
/// 以及 EXIF 墙钟/文件修改 UTC 回退/双缺拒绝的字节级断言。
/// </summary>
internal static class AppDataRootChecks
{
    private const string GoldenUnspecified = "a97e95b7519f5dee336dade7ce2123d20d85bcc7";
    private const string GoldenUtcFallback = "2357ffc9fdf86720900b27f8c0d094718bf304e9";
    private const string LegacyV1Unspecified = "f5d65f35248e49b0b3aaa833dc4ed3fa5c504b26";
    private const string LegacyV1UtcFallback = "dec161ac72fb8f360777e8c22a6fc6887a2faf54";

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("ARCH-06/08 应用数据根与 IDEN-05 指纹口径");

        string baseDirectory = Path.Combine(root, "layout-base");
        var standardDesktop = AppDataRootLayout.Resolve(
            AppDataRootProductKeys.Standard, baseDirectory, AppDataRootProfile.Desktop);
        var aiDesktop = AppDataRootLayout.Resolve(
            AppDataRootProductKeys.Ai, baseDirectory, AppDataRootProfile.Desktop);

        c.Equal("桌面标准版数据根", Path.Combine(baseDirectory, "Pikro"), standardDesktop.Root);
        c.Equal("桌面 AI 版数据根", Path.Combine(baseDirectory, "Pikro AI"), aiDesktop.Root);
        c.True("桌面双版数据根互不重叠", !IsUnder(aiDesktop.Root, standardDesktop.Root)
            && !IsUnder(standardDesktop.Root, aiDesktop.Root));
        c.Equal("桌面标准版设置文件", Path.Combine(standardDesktop.Root, "settings.json"), standardDesktop.SettingsFilePath);
        c.Equal("桌面标准版特征库", Path.Combine(standardDesktop.Root, "features.db"), standardDesktop.FeatureDatabasePath);
        c.Equal("桌面标准版日志目录", Path.Combine(standardDesktop.Root, "logs"), standardDesktop.LogsDirectory);
        c.Equal("桌面标准版内存事件", Path.Combine(standardDesktop.Root, "logs", "memory-events.jsonl"), standardDesktop.MemoryEventsPath);

        foreach (string relative in new[]
                 {
                     "settings.json", "native-ui.json", "library.db", "features.db", "io_cache.db",
                     "logs/memory-events.jsonl", "cache",
                 })
        {
            c.True($"双版路径不共享 {relative}",
                !string.Equals(
                    Path.GetFullPath(Path.Combine(standardDesktop.Root, relative)),
                    Path.GetFullPath(Path.Combine(aiDesktop.Root, relative)),
                    StringComparison.Ordinal));
        }

        var standardMobile = AppDataRootLayout.Resolve(
            AppDataRootProductKeys.Standard, baseDirectory, AppDataRootProfile.Mobile);
        var aiMobile = AppDataRootLayout.Resolve(
            AppDataRootProductKeys.Ai, baseDirectory, AppDataRootProfile.Mobile);
        c.Equal("移动端沙盒内统一目录", Path.Combine(baseDirectory, "Pikro"), standardMobile.Root);
        c.Equal("移动端 AI 版沙盒内目录", standardMobile.Root, aiMobile.Root);

        string overrideRoot = Path.Combine(root, "override-root");
        var overridden = AppDataRootLayout.Resolve(
            AppDataRootProductKeys.Ai, baseDirectory, AppDataRootProfile.Desktop, overrideRoot);
        c.Equal("覆盖根生效", overrideRoot, overridden.Root);
        c.Equal("覆盖根设置文件", Path.Combine(overrideRoot, "settings.json"), overridden.SettingsFilePath);
        c.True("覆盖根下三库与日志仍在根内",
            IsUnder(overridden.LibraryDatabasePath, overrideRoot)
            && IsUnder(overridden.FeatureDatabasePath, overrideRoot)
            && IsUnder(overridden.IoCacheDatabasePath, overrideRoot)
            && IsUnder(overridden.MemoryEventsPath, overrideRoot));

        c.Equal("进程数据根使用注入的覆盖根", Path.GetFullPath(Path.Combine(root, "app-data")), AppDataRoot.Root);
        c.True("进程数据根可写", !AppDataRoot.IsReadOnly, AppDataRoot.ReadOnlyReason ?? "");

        string blocker = Path.Combine(root, "readonly-blocker");
        File.WriteAllText(blocker, "blocked");
        string blockedRoot = Path.Combine(blocker, "nested");
        var blockedLayout = AppDataRootLayout.Resolve(
            AppDataRootProductKeys.Ai, baseDirectory, AppDataRootProfile.Desktop, blockedRoot);
        var probe = AppDataRoot.ProbeWritable(blockedLayout);
        c.True("不可写数据根探针失败", !probe.Writable, probe.Reason ?? "探针未失败");
        c.Equal("不可写数据根保持原路径", blockedRoot, blockedLayout.Root);
        c.True("不可写数据根不回退到产品目录",
            !Directory.Exists(Path.Combine(baseDirectory, "Pikro AI"))
            && !Directory.Exists(Path.Combine(baseDirectory, "Pikro")));

        VerifyReadOnlyWriteGuard(c, root);
        VerifyFingerprint(c);
        await VerifyMissingTimeDoesNotWriteAsync(c).ConfigureAwait(false);
    }

    /// <summary>
    /// 独立进程验证真正进入只读状态：数据根不可写时不抛在初始化，默认设置与特征库写入抛
    /// <see cref="UserFacingException"/>，且不回退到任何产品目录。
    /// </summary>
    private static void VerifyReadOnlyWriteGuard(Checks c, string root)
    {
        string probeRoot = Path.Combine(root, "readonly-guard");
        Directory.CreateDirectory(probeRoot);
        try
        {
            var startInfo = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = probeRoot,
            };
            startInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
            startInfo.ArgumentList.Add("--app-data-root-readonly-probe");
            startInfo.ArgumentList.Add(probeRoot);
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("无法启动只读探针子进程");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                c.Fail("不可写数据根写入守卫", "只读探针子进程超时");
                return;
            }

            c.True("不可写数据根写入守卫在独立进程生效",
                process.ExitCode == 0,
                $"exit={process.ExitCode} stdout={stdout.Trim()} stderr={stderr.Trim()}");
        }
        catch (Exception exception)
        {
            c.Fail("不可写数据根写入守卫", exception.ToString());
        }
    }

    /// <summary>只读探针子进程入口：真实初始化不可写覆盖根，再验证默认设置与特征库写入被拒绝。</summary>
    internal static int RunReadOnlyProbe(string baseDirectory)
    {
        string blocker = Path.Combine(baseDirectory, "blocker");
        File.WriteAllText(blocker, "blocked");
        string root = Path.Combine(blocker, "nested");
        AppDataRoot.Initialize(
            AppDataRootProductKeys.Standard,
            baseDirectory,
            AppDataRootProfile.Desktop,
            root);

        var failures = new List<string>();
        if (!AppDataRoot.IsReadOnly) failures.Add("初始化未进入只读状态");
        if (string.IsNullOrWhiteSpace(AppDataRoot.ReadOnlyReason)) failures.Add("只读原因为空");
        if (!string.Equals(AppDataRoot.Root, root, StringComparison.Ordinal)) failures.Add("只读根发生回退");

        try
        {
            new PhotoViewer.Core.Settings.FileSettingsStore(AppDataRoot.SettingsFilePath)
                .SaveAsync("{}").GetAwaiter().GetResult();
            failures.Add("默认设置写入未抛 UserFacingException");
        }
        catch (UserFacingException)
        {
        }
        catch (Exception exception)
        {
            failures.Add("默认设置写入异常类型不符：" + exception.GetType().Name);
        }

        // 只读数据根下仓库初始化即不可提交，提交被拒绝且不会落盘。
        try
        {
            var repository = new PhotoViewer.Core.Settings.SettingsRepository(
                new PhotoViewer.Core.Settings.FileSettingsStore(AppDataRoot.SettingsFilePath),
                new PhotoViewer.Core.Platform.DefaultPerformanceBudget(),
                appleKeyboard: false);
            repository.InitializeAsync().GetAwaiter().GetResult();
            if (repository.CanCommit) failures.Add("只读数据根初始化后 CanCommit 仍为 true");
            if (string.IsNullOrWhiteSpace(repository.LastLoadError))
                failures.Add("只读数据根初始化未记录只读错误");
            if (repository.CommitAsync(repository.Current).GetAwaiter().GetResult())
                failures.Add("只读数据根提交未被拒绝");
            if (repository.CanCommit) failures.Add("只读提交被拒后 CanCommit 仍为 true");
            if (string.IsNullOrWhiteSpace(repository.LastSaveError))
                failures.Add("只读数据根提交未记录保存错误");
            if (File.Exists(AppDataRoot.SettingsFilePath)) failures.Add("只读数据根落盘了设置文件");
        }
        catch (Exception exception)
        {
            failures.Add("只读数据根的设置仓库异常：" + exception);
        }

        PhotoViewer.Core.Database.PhotoDatabase.Initialize();
        try
        {
            PhotoViewer.Core.Database.PhotoDatabase.WriteIndexedAsync(
                new PhotoFingerprintInput
                {
                    FilenameNoExt = "readonly",
                    CaptureTime = new DateTime(2026, 3, 8, 14, 30, 12, DateTimeKind.Unspecified),
                },
                "readonly-probe",
                "readonly-model",
                null,
                null,
                null,
                null).GetAwaiter().GetResult();
            failures.Add("默认特征库写入未抛 UserFacingException");
        }
        catch (UserFacingException)
        {
        }
        catch (Exception exception)
        {
            failures.Add("默认特征库写入异常类型不符：" + exception.GetType().Name);
        }

        if (Directory.Exists(Path.Combine(baseDirectory, "Pikro"))
            || Directory.Exists(Path.Combine(baseDirectory, "Pikro AI")))
            failures.Add("只读根回退创建了产品目录");

        foreach (string failure in failures) Console.WriteLine("FAIL " + failure);
        if (failures.Count == 0)
        {
            Console.WriteLine("PASS read-only root guard");
            return 0;
        }

        return 1;
    }

    private static void VerifyFingerprint(Checks c)
    {
        var unspecified = new DateTime(2026, 3, 8, 14, 30, 12, DateTimeKind.Unspecified);
        var localWallClock = new DateTime(2026, 3, 8, 14, 30, 12, DateTimeKind.Local);
        var unspecifiedInput = new PhotoFingerprintInput
        {
            FilenameNoExt = "DSC01234",
            CaptureTime = unspecified,
            CaptureSubSec = "450",
        };
        var localInput = new PhotoFingerprintInput
        {
            FilenameNoExt = "DSC01234",
            CaptureTime = localWallClock,
            CaptureSubSec = "450",
        };

        c.Equal("EXIF Unspecified 墙钟 golden v2", GoldenUnspecified, PhotoFingerprint.Compute(unspecifiedInput));
        c.Equal("EXIF Local 墙钟不做时区换算", GoldenUnspecified, PhotoFingerprint.Compute(localInput));
        c.True("v2 指纹与历史 v1 指纹自然隔离",
            !string.Equals(GoldenUnspecified, LegacyV1Unspecified, StringComparison.Ordinal));
        c.Equal("指纹写入墙钟与格式化同口径", "2026-03-08T14:30:12",
            PhotoFingerprint.FormatWallClock(localWallClock));

        c.True("空拍摄时间不计算指纹", !PhotoFingerprint.TryCompute(
            new PhotoFingerprintInput { FilenameNoExt = "empty" }, out _));
        c.ThrowsExact<ArgumentException>("Compute 拒绝空拍摄时间", () =>
            PhotoFingerprint.Compute(new PhotoFingerprintInput { FilenameNoExt = "empty" }));

        var utcFallback = new DateTime(2026, 3, 8, 6, 30, 12, DateTimeKind.Utc);
        var fallbackInput = ExifFingerprintFactory.BuildInput("A6702747.ARW", null, utcFallback);
        c.True("文件修改时间回退生成指纹输入", fallbackInput is not null);
        c.Equal("文件修改时间回退先固定 UTC", DateTimeKind.Utc, fallbackInput!.CaptureTime!.Value.Kind);
        c.Equal("文件修改时间回退 UTC golden v2", GoldenUtcFallback, PhotoFingerprint.Compute(fallbackInput));
        c.True("回退指纹 v2 与历史 v1 指纹自然隔离",
            !string.Equals(GoldenUtcFallback, LegacyV1UtcFallback, StringComparison.Ordinal));

        var localFallback = new DateTime(2026, 3, 8, 14, 30, 12, DateTimeKind.Local);
        var converted = ExifFingerprintFactory.BuildInput("local-fallback", null, localFallback);
        c.Equal("本地修改时间回退先转 UTC",
            localFallback.ToUniversalTime(), converted!.CaptureTime!.Value);

        var unspecifiedFallback = new DateTime(2026, 3, 8, 6, 30, 12, DateTimeKind.Unspecified);
        var fixedUtc = ExifFingerprintFactory.BuildInput("A6702747.ARW", null, unspecifiedFallback);
        c.Equal("Unspecified 修改时间按 UTC 字面值固定",
            DateTime.SpecifyKind(unspecifiedFallback, DateTimeKind.Utc), fixedUtc!.CaptureTime!.Value);
        c.Equal("Unspecified 回退不随机器时区漂移", GoldenUtcFallback,
            PhotoFingerprint.Compute(fixedUtc));

        c.True("双缺时间不生成指纹输入",
            ExifFingerprintFactory.BuildInput("no-time", null, null) is null);
        c.True("TryBuildInput 双缺返回 false",
            !ExifFingerprintFactory.TryBuildInput("no-time", null, null, out _));

        // 多点文件名：入口只剥离一次扩展名，指纹计算不二次剥离点号后缀。
        var multiDotExif = new ExifData { DateTimeOriginal = unspecified };
        var multiDotA = ExifFingerprintFactory.BuildInput("DSC.001.jpg", multiDotExif);
        var multiDotB = ExifFingerprintFactory.BuildInput("DSC.002.jpg", multiDotExif);
        c.Equal("多点文件名指纹输入保留完整主名 A", "dsc.001", multiDotA?.FilenameNoExt);
        c.Equal("多点文件名指纹输入保留完整主名 B", "dsc.002", multiDotB?.FilenameNoExt);
        string multiDotHashA = PhotoFingerprint.Compute(multiDotA!);
        string multiDotHashB = PhotoFingerprint.Compute(multiDotB!);
        c.True("DSC.001.jpg 与 DSC.002.jpg 同刻指纹互不相同",
            !string.Equals(multiDotHashA, multiDotHashB, StringComparison.Ordinal));
        c.Equal("指纹计算不再二次剥离点号后缀", multiDotHashA, PhotoFingerprint.Compute(
            new PhotoFingerprintInput { FilenameNoExt = "dsc.001", CaptureTime = unspecified }));

        var rawInput = ExifFingerprintFactory.BuildInput("DSC.001.ARW", multiDotExif);
        var jpgInput = ExifFingerprintFactory.BuildInput("DSC.001.JPG", multiDotExif);
        c.Equal("同次曝光多点 RAW+JPEG 指纹输入主名一致", "dsc.001", rawInput?.FilenameNoExt);
        c.Equal("同次曝光多点 RAW+JPEG 指纹一致",
            PhotoFingerprint.Compute(rawInput!), PhotoFingerprint.Compute(jpgInput!));
    }

    private static async Task VerifyMissingTimeDoesNotWriteAsync(Checks c)
    {
        string fingerprint = "app-root-empty-time-" + Guid.NewGuid().ToString("N");
        long before = await PhotoDatabase.CountAsync().ConfigureAwait(false);
        bool written = await PhotoDatabase.WriteIndexedAsync(
            new PhotoFingerprintInput { FilenameNoExt = "empty-time" },
            fingerprint,
            modelId: "app-root-check",
            clsBlob: null,
            patchBlob: null,
            cvGridBlob: null,
            cvSpec: null).ConfigureAwait(false);
        c.True("特征库写入拒绝空拍摄时间", !written);
        c.True("空拍摄时间不写 features.db", await PhotoDatabase.GetAsync(fingerprint).ConfigureAwait(false) is null);
        c.Equal("空拍摄时间写入不改变特征库行数", before, await PhotoDatabase.CountAsync().ConfigureAwait(false));

        var wallClockInput = new PhotoFingerprintInput
        {
            FilenameNoExt = "DSC01234",
            CaptureTime = new DateTime(2026, 3, 8, 14, 30, 12, DateTimeKind.Local),
            CaptureSubSec = "450",
        };
        string wallClockFingerprint = "app-root-wall-clock-" + Guid.NewGuid().ToString("N");
        c.True("特征库写入墙钟样本", await PhotoDatabase.WriteIndexedAsync(
            wallClockInput,
            wallClockFingerprint,
            "app-root-check",
            null,
            null,
            null,
            null).ConfigureAwait(false));
        var stored = await PhotoDatabase.GetAsync(wallClockFingerprint).ConfigureAwait(false);
        c.Equal("特征库 capture_time 与指纹同口径",
            "2026-03-08T14:30:12", stored?.CaptureTime);
        c.Equal("特征库墙钟样本指纹 golden v2",
            GoldenUnspecified, PhotoFingerprint.Compute(wallClockInput));

        // 口径自检：golden 常量确实来自 v2 规范化串，避免断言与实现同时漂移。
        string expected = Convert.ToHexString(SHA1.HashData(
                Encoding.UTF8.GetBytes("v2\0dsc01234\0" + "2026-03-08T14:30:12" + "\0" + "450")))
            .ToLowerInvariant();
        c.Equal("golden v2 与 v2 规范化串一致", expected, GoldenUnspecified);
    }

    private static bool IsUnder(string path, string root)
    {
        string full = Path.GetFullPath(path);
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal);
    }
}
