using AppKit;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Settings;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Mac.Native;

/// <summary>真实原生窗口的程序化冒烟，仅显式 --pv-native-smoke 激活，不更改用户照片。</summary>
public static class NativeAcceptanceRunner
{
    /// <summary>检查首图、代理升级、真实翻页、设置分类与持久化契约，输出可复核报告。</summary>
    public static async Task RunAsync(MacMainWindow window, MacNativeSettingsPresenter settings, string[] args)
    {
        var results = new List<NativeCheck>();
        string output = System.IO.Path.GetFullPath("artifacts/acceptance/native-p2-acceptance");
        Directory.CreateDirectory(output);
        // 各套件会为几何对拍反复改窗口尺寸，而主窗口开了 FrameAutosaveName，程序化 SetFrame 同样会写回
        // 用户偏好。这里记住进入时的窗口帧，收尾还原，避免跑一轮验收就把作者的窗口尺寸改掉。
        var originalFrame = window.Window.Frame;
        try
        {
            // 冒烟会话从中性布局状态开始：栏位显隐与面板开合由各套件自行设定，
            // 否则上一轮落盘的设置（如相似聚类面板展开）会改变文件栏几何，污染几何对拍。
#if PHOTOVIEWER_DINO
            if (window.SimilarityToggleIsOn != window.Main.FileVM.FilterBar.IsSimilarityPanelOpen)
                throw new InvalidOperationException("启动时相似开关没有同步持久化状态");
#endif
            window.Main.IsAnalysisViewVisible = false;
            bool editionRoundtrip = args.Any(argument => argument.StartsWith("--pv-native-edition-", StringComparison.Ordinal));
            if (!editionRoundtrip) window.Main.FileVM.FilterBar.IsSimilarityPanelOpen = false;
            await Task.Delay(120);
            if (args.Contains("--pv-native-texture-cache"))
            {
                string textureReport = AppleTextureCacheChecks.Run();
                await File.WriteAllTextAsync(System.IO.Path.Combine(output, "native-texture-cache-checks.txt"), textureReport);
                bool passed = !textureReport.Contains("FAIL", StringComparison.Ordinal);
                Console.WriteLine($"[NativeSmoke] {(passed ? "PASS" : "FAIL")} texture-cache");
                Environment.ExitCode = passed ? 0 : 1;
                return;
            }
            if (args.Contains("--pv-native-input"))
            {
                await NativeInputAcceptance.RunAsync(window, settings, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-faults"))
            {
                await NativeFaultAcceptance.RunAsync(window, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-localization"))
            {
                await NativeLocalizationAcceptance.RunAsync(window, settings, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Console.WriteLine("[NativeSmoke] PASS localization");
                Environment.ExitCode = 0;
                return;
            }
            await WaitAsync(() => window.Main.CurrentFile != null && window.Session.Image != null, "首图加载");
            if (args.Contains("--pv-native-rating"))
            {
                await VerifyRatingCopyAsync(window, window.Main.CurrentFile!, output, results);
                string json = JsonSerializer.Serialize(results, NativeSmokeJsonContext.Default.ListNativeCheck);
                await File.WriteAllTextAsync(System.IO.Path.Combine(output, "native-rating.json"), json);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Console.WriteLine("[NativeSmoke] PASS rating");
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-batch"))
            {
#if PHOTOVIEWER_DINO
                await AppleBatchThroughputChecks.RunAsync(
                    window.Main.CurrentFile!.File.RequireLocalPath(), output, new Mac.Core.MacMemoryBudgetProvider());
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Console.WriteLine("[NativeSmoke] PASS batch-throughput");
                Environment.ExitCode = 0;
                return;
#else
                throw new InvalidOperationException("标准版不包含批量 DINO 吞吐验收");
#endif
            }
            if (args.Any(argument => argument.StartsWith("--pv-native-edition-", StringComparison.Ordinal)))
            {
                await NativeEditionAcceptance.RunAsync(window, args);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-toolbar"))
            {
                await NativeToolbarAcceptance.RunAsync(window, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Console.WriteLine("[NativeSmoke] PASS toolbar");
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-layout"))
            {
                await NativeMainLayoutAcceptance.RunAsync(window, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Console.WriteLine("[NativeSmoke] PASS layout");
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-analysis"))
            {
                await NativeAnalysisAcceptance.RunAsync(window, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-similarity"))
            {
#if PHOTOVIEWER_DINO
                await NativeSimilarityAcceptance.RunAsync(window, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Environment.ExitCode = 0;
                return;
#else
                throw new InvalidOperationException("标准版不包含相似聚类验收套件");
#endif
            }
            if (args.Contains("--pv-native-tools"))
            {
                await NativeToolsAcceptance.RunAsync(window, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-settings"))
            {
                await NativeSettingsAcceptance.RunAsync(window, settings, output);
                File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
                Console.WriteLine("[NativeSmoke] PASS settings");
                Environment.ExitCode = 0;
                return;
            }
            if (args.Contains("--pv-native-filmstrip"))
            {
                await NativeFilmstripAcceptance.RunAsync(window, output);
                Console.WriteLine("[NativeSmoke] PASS filmstrip");
                Environment.ExitCode = 0;
                return;
            }
            var first = window.Main.CurrentFile!;
            results.Add(new NativeCheck { Check = "startup", File = first.Name, Encoding = window.Session.Image!.Encoding.ToString(), ColorSpace = window.Session.Image.ColorSpace.ToString(), Width = window.Session.Image.Width, Height = window.Session.Image.Height, SourceWidth = window.Session.Image.SourceWidth, SourceHeight = window.Session.Image.SourceHeight, Proxy = window.Session.IsProxy });
            window.Photo.ZoomToPhysical(1);
            await WaitAsync(() => window.Session.Image != null && !window.Session.IsProxy, "物理 100% Full");
            if (Math.Abs(window.Photo.PhysicalScale - 1) > .001) throw new InvalidOperationException("100% 物理倍率错误");
            results.Add(new NativeCheck { Check = "full-upgrade", Width = window.Session.Image!.Width, Height = window.Session.Image.Height, PhysicalScale = window.Photo.PhysicalScale });
            window.Photo.FitToView();
            var files = window.Main.FileVM.ThumbnailList.FilteredFiles.ToArray();
            foreach (var file in files.Take(12))
            {
                var stopwatch = Stopwatch.StartNew();
                window.Main.CurrentFile = file;
                await WaitAsync(() => window.Session.Image != null, "切图 " + file.Name);
                results.Add(new NativeCheck { Check = "flip", File = file.Name, Milliseconds = stopwatch.Elapsed.TotalMilliseconds, Proxy = window.Session.IsProxy });
                if (file.Name.StartsWith("color-", StringComparison.Ordinal))
                {
                    AppleAcceptanceChecks.VerifyColor(window.Session.Image!, file.Name, 10.0 / window.Session.Image!.Width, 10.0 / window.Session.Image!.Height);
                    results.Add(new NativeCheck { Check = "imageio-color", File = file.Name });
                }
                if (file.Name.StartsWith("orientation-", StringComparison.Ordinal))
                {
                    AppleAcceptanceChecks.VerifyOrientation(window.Photo.CaptureLinearFrame, window.Session.Image!.Orientation);
                    VerifyAnalysisOrientation(window.Photo, window.Session.Image!);
                    results.Add(new NativeCheck { Check = "gpu-orientation", File = file.Name });
                }
            }
            window.Main.CurrentFile = null;
            // 外部打开走与 Finder/命令行同一个协调器入口；等待本批处理完成后再断言（不靠固定延时）。
            await window.Main.OpenCoordinator.PublishAndWaitAsync(
                [new LocalFileRef(first.File.RequireLocalPath())],
                OpenRequestSource.Automation);
            await WaitAsync(() => window.Main.CurrentFile?.File.StorageId == first.File.StorageId && window.Session.Image != null, "外部文件队列打开");
            results.Add(new NativeCheck { Check = "external-open-request", File = first.Name });
            await WaitAsync(() => window.Main.FileVM.ThumbnailList.FilteredFiles.Count == files.Length, "外部打开后文件列表");
            foreach (var mode in new[] { LayoutMode.Row, LayoutMode.Col, LayoutMode.Auto })
            {
                window.Main.Settings.LayoutMode = mode;
                await Task.Delay(100);
                results.Add(new NativeCheck { Check = "layout", Mode = mode.ToString() });
                NativeSnapshots.SaveMain(window, System.IO.Path.Combine(output, "main-" + mode.ToString().ToLowerInvariant() + ".png"));
            }
            window.Main.Settings.LayoutMode = LayoutMode.Col;
            settings.TryPresent(window.Main.Settings);
            for (int category = 0; category < 4; category++)
            {
                settings.ShowCategory(category); await Task.Delay(50);
                settings.RenderTo(System.IO.Path.Combine(output, "settings-" + category + ".png"));
            }
            int memoryBefore = window.Main.Settings.BitmapCacheMaxMemory;
            int memoryTarget = memoryBefore >= SettingsDocumentCodec.MaximumCacheMemoryMB
                ? memoryBefore - SettingsDocumentCodec.CacheMemoryStepMB
                : memoryBefore + SettingsDocumentCodec.CacheMemoryStepMB;
            bool keyboardBefore = window.Main.Settings.UseAppleKeyboard;
            var mappingBefore = window.Main.Settings.AppleMapping;
            var liveHotkey = window.Main.Settings.Hotkeys.FirstOrDefault(item => item.PrimaryHotkey != null)
                ?? throw new InvalidOperationException("验收需要至少一条主快捷键绑定");
            string liveHotkeyTextBefore = liveHotkey.PrimaryHotkeyText;
            var workingHotkey = settings.WorkingSettings.Hotkeys.FirstOrDefault(
                item => item.Command == liveHotkey.Command && item.PrimaryHotkey != null)
                ?? throw new InvalidOperationException("工作副本缺少对应主快捷键绑定");
            settings.WorkingSettings.BitmapCacheMaxMemory = memoryTarget;
            settings.WorkingSettings.MapCommandTarget = AppleMappingTarget.Ctrl;
            var workingMapping = new AppleMappingConfig(
                !keyboardBefore,
                AppleMappingTarget.Ctrl,
                settings.WorkingSettings.MapOptionTarget,
                settings.WorkingSettings.MapControlTarget);
            int mappingNotifications = 0;
            void OnWorkingHotkeyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(SettingsViewModel.HotkeyItem.PrimaryHotkeyText)) mappingNotifications++;
            }

            workingHotkey.PropertyChanged += OnWorkingHotkeyChanged;
            try
            {
                settings.WorkingSettings.UseAppleKeyboard = !keyboardBefore;
            }
            finally
            {
                workingHotkey.PropertyChanged -= OnWorkingHotkeyChanged;
            }

            if (window.Main.Settings.BitmapCacheMaxMemory != memoryBefore
                || BitmapLoader.MaxCacheSize != memoryBefore * 1024L * 1024L
                || window.Main.Settings.UseAppleKeyboard != keyboardBefore
                || window.Main.Settings.AppleMapping != mappingBefore
                || liveHotkey.PrimaryHotkeyText != liveHotkeyTextBefore
                || mappingNotifications == 0
                || workingHotkey.PrimaryHotkey is not { } workingGesture
                || workingHotkey.PrimaryHotkeyText != GestureDisplayText.Format(workingGesture, workingMapping))
                throw new InvalidOperationException("设置工作副本提前影响运行时配置或派生显示");
            await settings.CloseWindowAsync();
            await WaitAsync(
                () => window.Main.Settings.BitmapCacheMaxMemory == memoryTarget
                    && BitmapLoader.MaxCacheSize == memoryTarget * 1024L * 1024L
                    && window.Main.Settings.UseAppleKeyboard != keyboardBefore
                    && window.Main.Settings.AppleMapping.UseAppleKeyboard != keyboardBefore
                    && window.Main.Settings.AppleMapping.MapCommandTarget == AppleMappingTarget.Ctrl,
                "设置关闭回写未应用运行时配置");
            var liveHotkeyAfter = window.Main.Settings.Hotkeys.FirstOrDefault(item => item.Command == liveHotkey.Command);
            if (liveHotkeyAfter?.PrimaryHotkey is not { } liveGestureAfter
                || liveHotkeyAfter.PrimaryHotkeyText != GestureDisplayText.Format(liveGestureAfter, window.Main.Settings.AppleMapping))
                throw new InvalidOperationException("关闭回写后快捷键显示未按设置快照刷新");
            results.Add(new NativeCheck { Check = "settings-working-copy-isolation", JsonRoundTrip = true });
            var snapshot = window.Main.Settings.CreateSnapshot();
            string serialized = SettingsDocumentCodec.Serialize(snapshot, BitmapLoader.AutomaticCacheLimit);
            var decoded = SettingsDocumentCodec.Read(serialized, snapshot, BitmapLoader.AutomaticCacheLimit);
            if (decoded.Status != SettingsDocumentReadStatus.Loaded || !decoded.Settings!.ContentEquals(snapshot))
                throw new InvalidOperationException("设置序列化失败");
            await Task.Delay(800);
            string persisted = await File.ReadAllTextAsync(AppDataRoot.SettingsFilePath);
            var restored = SettingsDocumentCodec.Read(persisted, snapshot, BitmapLoader.AutomaticCacheLimit);
            if (restored.Status != SettingsDocumentReadStatus.Loaded || !restored.Settings!.ContentEquals(snapshot))
                throw new InvalidOperationException("设置落盘与关闭回写不一致");
            results.Add(new NativeCheck { Check = "settings", Categories = 4, JsonRoundTrip = true });
            string firstPath = first.File.RequireLocalPath();
            // 默认冒烟只对指定夹具额外执行评分与分析；评分始终使用独立副本。
            bool generatedFixture = FixturePaths.LocatedIn(firstPath, "jpeg");
            bool rawCopy = firstPath.Replace('\\', '/').Contains("/native-p2-raw/", StringComparison.Ordinal);
            if (generatedFixture || rawCopy)
            {
                await VerifyRatingCopyAsync(window, first, output, results);
                using var analysis = ColorEngine.ToAnalysisSrgb8(window.Session.Image!);
                var cv = await CvGridExtractor.ExtractAsync(analysis);
                if (cv.Encode().Length == 0) throw new InvalidOperationException("CV 输出为空");
                results.Add(new NativeCheck { Check = "cv-native-adapter", Width = analysis.Width, Height = analysis.Height });
#if PHOTOVIEWER_DINO
                using var thumbnail = await ThumbnailService.GetThumbnailAsync(first.File, 560, DecodePriority.P3_Background) ?? throw new InvalidOperationException("DINO 缩略图无法取得");
                var features = await DinoFeatureExtractor.ExtractDualAsync(thumbnail, includePatches: true);
                if (features.Cls.Length == 0 || features.Patches == null || !features.Cls.All(float.IsFinite)) throw new InvalidOperationException("DINO 双输出推理失败");
                results.Add(new NativeCheck { Check = "dino-native-resources", Width = features.Cls.Length, Height = features.Patches.Length });
                var indexer = new FolderFeatureIndexer();
                await indexer.RunAsync([first]);
                if (indexer.LastError != null) throw new InvalidOperationException("索引写库失败：" + indexer.LastError);
                var groups = await FolderFeatureIndexer.GroupByFingerprintAsync([first]);
                if (groups.Count != 1 || string.IsNullOrEmpty(groups[0].Fingerprint) || (await FolderFeatureIndexer.EvaluateMissingPartsAsync(groups[0].Fingerprint)).AnyMissing)
                    throw new InvalidOperationException("指纹索引三路持久化不完整");
                results.Add(new NativeCheck { Check = "index-fingerprint-persistence", JsonRoundTrip = true });
#endif
            }
            PhotoDatabase.Initialize();
            using (var database = PhotoDatabase.OpenConnection())
            using (var query = database.CreateCommand())
            {
                query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('photos','photo_features','photo_patches')";
                if (Convert.ToInt64(query.ExecuteScalar()) != 3) throw new InvalidOperationException("指纹缓存 schema 不完整");
                results.Add(new NativeCheck { Check = "database-schema", JsonRoundTrip = true });
            }
            results.Add(new NativeCheck { Check = "native-boundary", GpuBytes = window.Photo.FootprintBytes });
            if (files.Length > 1) await VerifyLaunchServicesOpenAsync(window, files[^1], results);
            string report = JsonSerializer.Serialize(results, NativeSmokeJsonContext.Default.ListNativeCheck);
            await File.WriteAllTextAsync(System.IO.Path.Combine(output, "native-smoke.json"), report);
            string reportName = rawCopy ? "native-smoke-raw.json" : first.Name.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) ? "native-smoke-heif.json" : "native-smoke-fixtures.json";
            await File.WriteAllTextAsync(System.IO.Path.Combine(output, reportName), report);
            File.Delete(System.IO.Path.Combine(output, "native-smoke-error.txt"));
            Console.WriteLine("[NativeSmoke] PASS " + results.Count + " checks");
            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            await File.WriteAllTextAsync(System.IO.Path.Combine(output, "native-smoke-error.txt"), exception.ToString());
            Console.Error.WriteLine("[NativeSmoke] FAIL " + exception);
            Environment.ExitCode = 1;
        }
        finally
        {
            // 还原作者原窗口帧（触发 FrameAutosaveName 写回原值），再退出。
            window.Window.SetFrame(originalFrame, true);
            await Task.Delay(600);
            Environment.Exit(Environment.ExitCode);
        }
    }
    /// <summary>在私有副本上验证原生评分闭环；调用者给出的路径只用于读取。</summary>
    private static async Task VerifyRatingCopyAsync(MacMainWindow window, ImageFile source, string output, List<NativeCheck> results)
    {
        var directory = Directory.CreateTempSubdirectory("PikroRating-");
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, source.Name);
            File.Copy(source.File.RequireLocalPath(), path);
            var copy = new LocalFileRef(path);
            await window.Main.OpenCoordinator.PublishAndWaitAsync([copy], OpenRequestSource.Automation);
            await WaitAsync(() => window.Main.CurrentFile?.File.StorageId == copy.StorageId &&
                window.Session.IsDisplaying(copy), "评分副本上屏");
            var original = await ExifLoader.LoadExifDataAsync(copy);
            int rating = original?.Rating == 3 ? 4 : 3;
            await window.RateAsync(window.Main.CurrentFile!, rating);
            var exif = await ExifLoader.LoadExifDataAsync(new LocalFileRef(path));
            if (exif?.Rating != rating) throw new InvalidOperationException("原生评分写回读环失败");
            bool raw = PhotoViewer.Core.Decoding.RawLoader.IsRawFile(path);
            results.Add(new NativeCheck { Check = raw ? "rating-raw-in-place" : "rating-in-place", File = source.Name, JsonRoundTrip = true });
        }
        finally
        {
            try
            {
                await window.Main.OpenCoordinator.PublishAndWaitAsync([source.File], OpenRequestSource.Automation);
                await WaitAsync(() => window.Session.IsDisplaying(source.File), "回到原素材");
            }
            finally { directory.Delete(recursive: true); }
        }
        string sidecarPath = System.IO.Path.Combine(output, "rating-service.xmp");
        await File.WriteAllTextAsync(sidecarPath, "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"0\"/></rdf:RDF></x:xmpmeta>");
        // 只断言语义：独立 .xmp 经评分存储读→写→再读得到新星级，不依赖写入器的字符串形式。
        var sidecarStore = XmpRatingStoreFactory.Create(new LocalFileRef(sidecarPath));
        var beforeSidecar = await sidecarStore.ReadAsync();
        if (beforeSidecar.State != XmpRatingState.Rated || beforeSidecar.Value != 0 || beforeSidecar.Source != XmpRatingSource.Sidecar)
            throw new InvalidOperationException($"独立 XMP 文件初始评分读取异常：{beforeSidecar.State}/{beforeSidecar.Value}");
        await sidecarStore.WriteAsync(4, safeMode: true);
        var afterSidecar = await sidecarStore.ReadAsync();
        if (afterSidecar.State != XmpRatingState.Rated || afterSidecar.Value != 4 || afterSidecar.Source != XmpRatingSource.Sidecar)
            throw new InvalidOperationException($"独立 XMP 文件评分写回后读取异常：{afterSidecar.State}/{afterSidecar.Value}");
        results.Add(new NativeCheck { Check = "rating-existing-xmp-store", JsonRoundTrip = true });
    }

    /// <summary>
    /// OPEN-06：Finder/Dock 双击经 Launch Services 投递打开事件（odoc），必须与命令行、拖入
    /// 共享同一打开协调器，最终定位到目标照片而不是只前置窗口。
    /// </summary>
    private static async Task VerifyLaunchServicesOpenAsync(MacMainWindow window, ImageFile target, List<NativeCheck> results)
    {
        string path = target.File.RequireLocalPath();
        string bundle = NSBundle.MainBundle.BundlePath;
        var startInfo = new ProcessStartInfo("/usr/bin/open", ["-a", bundle, path])
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 Launch Services 投递");
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Launch Services 投递失败：{stderr.Trim()}");
        await WaitAsync(
            () => window.Main.CurrentFile?.File.StorageId == target.File.StorageId && window.Session.Image != null,
            "Launch Services 文件事件定位");
        results.Add(new NativeCheck { Check = "launch-services-open", File = target.Name });
    }

    /// <summary>对拍分析输入与 GPU 的显示朝向，防止镜像转置使 CV/DINO 坐标与主图相反。</summary>
    private static void VerifyAnalysisOrientation(MetalPhotoView photo, DecodedImage source)
    {
        using var analysis = ColorEngine.ToAnalysisSrgb8(source);
        using var gpu = photo.CaptureLinearFrame(navigation: true);
        using var rendered = ColorEngine.ToSrgb8(gpu);
        foreach (var point in new[] { (.05, .05), (.95, .05), (.05, .95), (.95, .95) })
        {
            int sourceOffset = (int)(analysis.Height * point.Item2) * analysis.Stride + (int)(analysis.Width * point.Item1) * 4;
            int targetOffset = (int)(rendered.Height * point.Item2) * rendered.Stride + (int)(rendered.Width * point.Item1) * 4;
            for (int channel = 0; channel < 3; channel++)
                if (Math.Abs(analysis.Pixels[sourceOffset + channel] - rendered.Pixels[targetOffset + channel]) > 20)
                    throw new InvalidOperationException($"分析输入与 GPU 朝向不同：EXIF {source.Orientation}");
        }
    }
    /// <summary>轮询真实状态并设定有限超时，失败不输出虚假的通过报告。</summary>
    private static async Task WaitAsync(Func<bool> condition, string name)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException(name);
            await Task.Delay(15);
        }
    }
}

/// <summary>可静态分析的原生验收记录，避免剪裁模式下反射序列化。</summary>
public sealed class NativeCheck
{
    public string Check { get; set; } = "";
    public string? File { get; set; }
    public string? Encoding { get; set; }
    public string? ColorSpace { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public double PhysicalScale { get; set; }
    public double Milliseconds { get; set; }
    public bool Proxy { get; set; }
    public string? Mode { get; set; }
    public int Categories { get; set; }
    public bool JsonRoundTrip { get; set; }
    public long GpuBytes { get; set; }
}

/// <summary>原生验收记录的 source-generated JSON 契约。</summary>
[JsonSerializable(typeof(List<NativeCheck>))]
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
internal partial class NativeSmokeJsonContext : JsonSerializerContext;
