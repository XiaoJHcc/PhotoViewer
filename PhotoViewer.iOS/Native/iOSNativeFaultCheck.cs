using Foundation;
using System.Diagnostics.CodeAnalysis;
using PhotoViewer.Apple;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.iOS.Core;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 失败注入回归（测试钩子）：<c>--pv-native-faults-check &lt;目录&gt;</c> 用自有副本触发
/// 打开失败、评分写回失败、Full 升级失败、损坏设置与相似面板错误标签，只写 App 沙盒。
/// </summary>
internal static class iOSNativeFaultCheck
{
    private const string Switch = "--pv-native-faults-check";

    /// <summary>解析开关；命中即以给定目录启动异步核对。</summary>
    public static void MaybeStart(string[] args, iOSNativeRootViewController root, PhotoLoadSession session)
    {
        string? directory = null;
        for (int index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], Switch, StringComparison.Ordinal)) directory = args[index + 1];
        if (directory == null) return;
        _ = RunAsync(root, session, ResolveDocumentsPath(directory));
    }

    private static string ResolveDocumentsPath(string path)
        => Path.IsPathRooted(path) ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), path);

    private static async Task RunAsync(iOSNativeRootViewController root, PhotoLoadSession session, string directory)
    {
        var lines = new List<string>();
        string output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pikro");
        Directory.CreateDirectory(output);
        string report = Path.Combine(output, "native-fault-checks.txt");
        string work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "fault-fixtures");
        Directory.CreateDirectory(work);
        string small = Path.Combine(work, "fault-good.jpg");
        string large = Path.Combine(work, "fault-full-fail.jpg");
        File.Copy(Path.Combine(directory, "color-srgb.jpg"), small, true);
        File.Copy(Path.Combine(directory, "color-p3-large.jpg"), large, true);

        bool decoderInstalled = false;
        try
        {
            BitmapLoader.InitializePresentationDecoder(new FullFailingDecoder(new ApplePresentationDecoder()), new iOSPresentationEncodingPolicy());
            decoderInstalled = true;
        }
        catch (InvalidOperationException)
        {
            // 启动时已经载入照片时不换解码器，其余失败项仍可运行。
        }

        try
        {
            await WaitAsync(() => root.View!.Bounds.Width > 100 && root.Photo.Bounds.Width > 100, "主屏布局");
            var main = iOSNativeShell.Main ?? throw new InvalidOperationException("原生壳主 VM 未就绪");

            if (decoderInstalled) await VerifyFullFailureAsync(main, root, session, large, lines);
            else lines.Add("NOTE image03 skipped: presentation decoder already in use at startup");

            await VerifyOpenFailureAsync(main, root, small, lines);
            await VerifyFolderUnavailableAsync(main, root, work, small, lines);
            await VerifyRatingFailureAsync(main, root, small, lines);
            await VerifyCorruptSettingsAsync(work, lines);
#if PHOTOVIEWER_DINO
            await VerifySimilarityFailureAsync(main, root, work, lines);
            await VerifyAnalysisFailureAsync(main, root, session, work, lines);
#else
            await VerifyCvAnalysisAsync(main, root, session, work, lines);
#endif
            await VerifyRawCapabilityAsync(directory, work, lines);
            await VerifyEnhanceClosedByMemoryPressureAsync(main, root, session, small, lines);
        }
        catch (Exception ex)
        {
            lines.Add("FAIL " + ex);
            Console.WriteLine("[NativeSmoke] FAIL faults " + ex);
            await File.WriteAllLinesAsync(report, lines);
            return;
        }

        await File.WriteAllLinesAsync(report, lines);
        Console.WriteLine($"[NativeSmoke] PASS faults ({lines.Count})");
    }

    private static async Task VerifyFullFailureAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        PhotoLoadSession session,
        string path,
        List<string> lines)
    {
        await main.FolderVM.OpenImageAsync(new LocalFileRef(path));
        await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(path) && session.Image != null, "Full 失败素材代理上屏");
        if (!session.IsProxy) throw new InvalidOperationException("Full 失败素材没有先上代理");
        root.Photo.ZoomToPhysical(1);
        await WaitAsync(() => session.FullError.Length > 0, "Full 失败提示");
        if (session.Image == null || !session.IsProxy) throw new InvalidOperationException("Full 失败后代理被清空");
        if (!root.Toast.IsVisible || string.IsNullOrEmpty(root.Toast.Message) || !root.Toast.Message.Contains("全分辨率", StringComparison.Ordinal))
            throw new InvalidOperationException($"Full 失败未显示提示条：visible={root.Toast.IsVisible}, text={root.Toast.Message}");
        lines.Add("PASS image03：Full 解码失败保留代理并显示非阻塞提示");
    }

    private static async Task VerifyOpenFailureAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        string path,
        List<string> lines)
    {
        string? message = null;
        void OnOpenFailed(string text) => message = text;
        main.OpenFailed += OnOpenFailed;
        try
        {
            var target = new LocalFileRef(path);
            var failing = new FailingFolderRef("fault-folder", Path.Combine(Path.GetDirectoryName(path)!, "fault-folder"));
            await main.FolderVM.OpenImageAsync(new ParentFailingFileRef(target, failing));
            await WaitAsync(() => message != null, "打开失败事件");
            if (message == null || !message.Contains("fault-folder", StringComparison.Ordinal))
                throw new InvalidOperationException($"打开失败文案缺少对象：{message}");
            if (!root.Toast.IsVisible || root.Toast.Message != message)
                throw new InvalidOperationException($"打开失败未显示提示条：{root.Toast.Message}");
            if (main.CurrentFile?.File.StorageId != target.StorageId)
                throw new InvalidOperationException("枚举失败后没有回退到目标图片");
            if (main.FolderVM.AllFiles.Count != 1)
                throw new InvalidOperationException($"枚举失败后列表应为单图，实际 {main.FolderVM.AllFiles.Count}");
            lines.Add("PASS state02/open03：枚举失败显示提示并回退单图");
        }
        finally
        {
            main.OpenFailed -= OnOpenFailed;
        }
    }

    private static async Task VerifyRatingFailureAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        string path,
        List<string> lines)
    {
        var file = main.CurrentFile ?? throw new InvalidOperationException("评分失败回归缺少当前照片");
        if (file.File.StorageId != new LocalFileRef(path).StorageId) throw new InvalidOperationException("评分失败回归应使用自有副本");
        int before = file.Rating;
        int target = before == 3 ? 2 : 3;
        string directory = Path.GetDirectoryName(path)!;
        SetReadOnly(path, true);
        SetDirectoryReadOnly(directory, true);
        try
        {
            await root.RateAsync(file, target);
            await WaitAsync(() => root.Toast.IsVisible && (root.Toast.Message ?? "").Contains(file.Name, StringComparison.Ordinal), "评分失败提示");
            if (file.Rating != before) throw new InvalidOperationException($"评分失败后星级被改动：before={before}, after={file.Rating}");
            lines.Add($"PASS state03：只读副本保持 {before} 星并显示评分失败提示");
        }
        finally
        {
            SetReadOnly(path, false);
            SetDirectoryReadOnly(directory, false);
        }
    }

    private static async Task VerifyCorruptSettingsAsync(string work, List<string> lines)
    {
        string directory = Path.Combine(work, $"settings-corrupt-{DateTime.UtcNow.Ticks}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "settings.json");
        await File.WriteAllTextAsync(path, "{ this is not valid json");
        var repository = new SettingsRepository(
            new FileSettingsStore(path), new iOSPerformanceBudget(), appleKeyboard: true, BitmapLoader.AutomaticCacheLimit);
        await repository.InitializeAsync();
        using var viewModel = new SettingsViewModel(repository, new InMemorySettingsStore());
        try
        {
            await WaitAsync(() => viewModel.PersistenceStatus != null, "损坏设置诊断状态");
            if (repository.LoadOutcome != SettingsLoadOutcome.Recovered)
                throw new InvalidOperationException($"损坏设置未进入恢复态：{repository.LoadOutcome}");
            if (string.IsNullOrEmpty(repository.LastLoadError) || !repository.LastLoadError.Contains(".corrupt-", StringComparison.Ordinal))
                throw new InvalidOperationException($"损坏设置没有形成备份：{repository.LastLoadError}");
            if (string.IsNullOrEmpty(viewModel.PersistenceStatus) || !viewModel.PersistenceStatus.Contains("损坏", StringComparison.Ordinal))
                throw new InvalidOperationException($"诊断状态未记录损坏：{viewModel.PersistenceStatus}");
            if (repository.CorruptBackupPath is not { } backupPath || !File.Exists(backupPath))
                throw new InvalidOperationException($"备份文件不存在：{repository.CorruptBackupPath}");
            if (await File.ReadAllTextAsync(backupPath) != "{ this is not valid json")
                throw new InvalidOperationException("备份未保留损坏原文");
            lines.Add("PASS settings14：损坏 JSON 先备份为唯一文件，共享诊断状态含损坏（隔离文件，不读写用户偏好）");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

#if PHOTOVIEWER_DINO
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties, typeof(SimilarityPanelViewModel))]
    private static async Task VerifySimilarityFailureAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        string work,
        List<string> lines)
    {
        string folder = Path.Combine(work, $"similarity-fault-{DateTime.UtcNow.Ticks}");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "undecodable.jpg"), "not an image");
        bool wasOpen = main.FileVM.FilterBar.IsSimilarityPanelOpen;
        try
        {
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(folder));
            await WaitAsync(() => main.CurrentFile != null, "失败提取素材成为当前照片");
            main.FileVM.FilterBar.IsSimilarityPanelOpen = true;
            var panel = main.FileVM.SimilarityPanel;
            if (root.Form != ScreenForm.Wide)
            {
                // 手机形态没有相似聚类入口（本计划范围外）：面板保持隐藏且不占位，SIM-10 的列表态错误由
                // 共享 VM 状态承载，仍按同一注入文案核对（停靠区呈现只在宽形态出现）。
                await WaitAsync(() => panel.ShowActionArea, "相似面板动作区状态");
                if (!root.SimilarityPane.Hidden)
                    throw new InvalidOperationException("手机形态不应呈现相似面板");
                typeof(SimilarityPanelViewModel).GetProperty(nameof(panel.IndexError))!.SetValue(panel, "注入的提取失败");
                await WaitAsync(() => panel.ShowActionAreaError && panel.IndexError == "注入的提取失败", "列表态错误状态生效");
                lines.Add("PASS sim10（手机形态）：面板不呈现（无手机入口），共享列表态错误仍按注入文案进入动作区状态");
                return;
            }
            await WaitAsync(() => panel.ShowActionArea && !root.SimilarityPane.Hidden, "相似面板动作区出现");
            typeof(SimilarityPanelViewModel).GetProperty(nameof(panel.IndexError))!.SetValue(panel, "注入的提取失败");
            await WaitAsync(() => panel.ShowActionAreaError && !root.SimilarityPane.DockErrorLabel.Hidden, "列表态错误标签生效");
            if (root.SimilarityPane.DockErrorLabel.Text != panel.IndexError)
                throw new InvalidOperationException($"停靠区错误标签未绑定：{root.SimilarityPane.DockErrorLabel.Text}");
            lines.Add("PASS sim10：注入的提取失败文案显示在列表停靠区");
        }
        finally
        {
            main.FileVM.FilterBar.IsSimilarityPanelOpen = wasOpen;
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private static async Task VerifyAnalysisFailureAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        PhotoLoadSession session,
        string work,
        List<string> lines)
    {
        string path = Path.Combine(work, $"analysis-fail-{DateTime.UtcNow.Ticks}.jpg");
        File.Copy(Path.Combine(work, "fault-good.jpg"), path, true);
        byte[]? originalModel = DinoModelResources.TryLoadModelBytes();
        bool previousImmediate = main.Settings.AnalysisImmediateCompute;
        bool previousCv = main.Settings.AnalysisImmediateCvCompute;
        bool previousVisible = main.IsAnalysisViewVisible;
        try
        {
            DinoFeatureExtractor.ConfigureModelOverride([1, 2, 3]);
            main.Settings.AnalysisImmediateCompute = true;
            main.Settings.AnalysisImmediateCvCompute = true;
            main.IsAnalysisViewVisible = true;
            await main.FolderVM.OpenImageAsync(new LocalFileRef(path));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(path) && session.Image != null, "分析失败素材上屏");
            var presenter = root.AnalysisPane.Presenter;
            await WaitAsync(() => presenter.PcaTile.Placeholder == "分析失败"
                && presenter.CosineTile.Placeholder == "分析失败", "DINO 分析失败占位");
            if (presenter.PcaTile.Source != null || presenter.CosineTile.Source != null)
                throw new InvalidOperationException("DINO 分析失败后仍保留旧 DINO 诊断图");
            await WaitAsync(() => presenter.SharpnessTile.Source != null && presenter.ShakeTile.ShakeField != null,
                "DINO 失败不影响独立 CV 现算");
            lines.Add("PASS analysis10：注入 DINO 失败仅清空 DINO 诊断图并显示失败文案，独立 CV 仍真实出图");
        }
        finally
        {
            main.IsAnalysisViewVisible = previousVisible;
            main.Settings.AnalysisImmediateCompute = previousImmediate;
            main.Settings.AnalysisImmediateCvCompute = previousCv;
            if (originalModel != null) DinoFeatureExtractor.ConfigureModelOverride(originalModel);
        }
    }
#else
    /// <summary>
    /// 标准版分析失败路径：只有 CV 能力，开启「即时计算 CV」后诊断瓦片必须真实出图，
    /// 且不出现 DINO 瓦片或「缺少模型」状态（EDITION-01/EDITION-03）。
    /// </summary>
    private static async Task VerifyCvAnalysisAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        PhotoLoadSession session,
        string work,
        List<string> lines)
    {
        string path = Path.Combine(work, $"cv-analysis-{DateTime.UtcNow.Ticks}.jpg");
        File.Copy(Path.Combine(work, "fault-good.jpg"), path, true);
        bool previousCv = main.Settings.AnalysisImmediateCvCompute;
        bool previousVisible = main.IsAnalysisViewVisible;
        try
        {
            main.Settings.AnalysisImmediateCvCompute = false;
            main.IsAnalysisViewVisible = true;
            await main.FolderVM.OpenImageAsync(new LocalFileRef(path));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(path) &&
                session.IsDisplaying(main.CurrentFile.File), "CV 分析素材上屏");
            var diagnostics = root.AnalysisPane.Presenter.Tiles
                .Where(tile => tile.Kind == AnalysisTileKind.Diagnostic).ToArray();
            if (diagnostics.Length != 2)
                throw new InvalidOperationException($"标准版诊断瓦片应为锐度/抖动两张，实际 {diagnostics.Length}");
            await UiDispatcher.InvokeAsync(() => root.Photo.ZoomToPhysical(1));
            await WaitAsync(() => !session.IsProxy && !session.IsSubstitute && session.Image != null, "CV 全分辨率原图");
            string fingerprint = await AnalysisDataReader.ComputeFingerprintAsync(main.CurrentFile!, CancellationToken.None)
                ?? throw new InvalidOperationException("CV 探针缺少指纹");
            if (await PhotoViewer.Core.Database.PhotoDatabase.ReadCvGridAsync(fingerprint) != null)
                throw new InvalidOperationException("首次探测前已存在同指纹 CV");
            await WaitAsync(() => diagnostics.All(tile => tile.Source == null && tile.ShakeField == null &&
                tile.Placeholder == Strings.Analysis.StateNotExtracted), "只读库未命中时显示未提取");

            await UiDispatcher.InvokeAsync(() => main.Settings.AnalysisImmediateCvCompute = true);
            await WaitAsync(() => diagnostics.All(tile => tile.Source != null || tile.ShakeField != null), "CV 诊断出图");
            if (await PhotoViewer.Core.Database.PhotoDatabase.ReadCvGridAsync(fingerprint) == null)
                throw new InvalidOperationException("全分辨率原图即时 CV 未写入特征库");

            // 关闭即时计算只切回读库。切走后重开，避免沿用切换前的当前瓦片造成假阳性。
            await UiDispatcher.InvokeAsync(() => main.Settings.AnalysisImmediateCvCompute = false);
            await main.FolderVM.OpenImageAsync(new LocalFileRef(Path.Combine(work, "fault-good.jpg")));
            await WaitAsync(() => main.CurrentFile?.Name == "fault-good.jpg" && session.IsDisplaying(main.CurrentFile.File), "切走 CV 探针");
            await main.FolderVM.OpenImageAsync(new LocalFileRef(path));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(path) && session.IsDisplaying(main.CurrentFile.File) &&
                diagnostics.All(tile => tile.Source != null || tile.ShakeField != null), "关闭即时计算后重开读取已入库 CV");
            lines.Add("PASS standard CV：只读库缺失时未提取，全图即时 CV 写库，关闭后重开仍显示锐度与抖动，无 DINO 瓦片");
        }
        finally
        {
            main.IsAnalysisViewVisible = previousVisible;
            main.Settings.AnalysisImmediateCvCompute = previousCv;
            try { File.Delete(path); } catch { }
        }
    }
#endif

    /// <summary>
    /// SCOPE-04：RAW 走平台全分辨率引擎；引擎不可用时回退 ImageIO，并如实报出容器实际像素尺寸。
    /// </summary>
    private static async Task VerifyRawCapabilityAsync(string directory, string work, List<string> lines)
    {
        var decoder = new ApplePresentationDecoder();
        string arw = Path.Combine(directory, "A7C01489.ARW");
        if (File.Exists(arw))
        {
            using var full = await decoder.DecodeAsync(new LocalFileRef(arw), ProxyDecodeTarget.Full, PixelEncoding.Rgba8, CancellationToken.None)
                ?? throw new InvalidOperationException("ARW 未能解码");
            int longEdge = Math.Max(full.SourceWidth, full.SourceHeight);
            if (longEdge < 6000)
                throw new InvalidOperationException($"ARW 未走全分辨率 RAW 引擎：{full.SourceWidth}x{full.SourceHeight}");
            lines.Add($"PASS scope04：RAW 引擎按传感器分辨率解出 ARW {full.SourceWidth}x{full.SourceHeight}");
        }
        else
        {
            lines.Add("NOTE scope04：素材目录缺少 A7C01489.ARW，未断言全分辨率尺寸");
        }

        // 伪造 .arw（JPEG 负载）让 RAW 引擎失败，核对回退路径报出容器真实尺寸而不是假装全分辨率。
        string jpeg = Path.Combine(work, "fault-good.jpg");
        string fallbackPath = Path.Combine(work, "fault-raw-fallback.arw");
        File.Copy(jpeg, fallbackPath, true);
        using var expected = await decoder.DecodeAsync(new LocalFileRef(jpeg), ProxyDecodeTarget.Full, PixelEncoding.Rgba8, CancellationToken.None)
            ?? throw new InvalidOperationException("RAW 回退对拍基准未能解码");
        using var fallback = await decoder.DecodeAsync(new LocalFileRef(fallbackPath), ProxyDecodeTarget.Full, PixelEncoding.Rgba8, CancellationToken.None)
            ?? throw new InvalidOperationException("RAW 引擎失败后没有回退结果");
        if (fallback.SourceWidth != expected.SourceWidth || fallback.SourceHeight != expected.SourceHeight)
            throw new InvalidOperationException(
                $"RAW 回退尺寸不实：{fallback.SourceWidth}x{fallback.SourceHeight}，容器实际 {expected.SourceWidth}x{expected.SourceHeight}");
        lines.Add("PASS scope04：RAW 引擎失败回退 ImageIO，报出容器实际尺寸");
    }

    /// <summary>SCOPE-02 / STATE-03：OS 内存告警关闭增强并发出一次性提示条。</summary>
    private static async Task VerifyEnhanceClosedByMemoryPressureAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        PhotoLoadSession session,
        string path,
        List<string> lines)
    {
        await main.FolderVM.OpenImageAsync(new LocalFileRef(path));
        await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(path) && session.Image != null, "内存告警素材上屏");
        if (!session.IsEnhanced) session.ToggleEnhanced();
        await WaitAsync(() => session.IsEnhanced && session.EnhancedDisplay, "增强图就绪", 4000);

        int notices = 0;
        void OnNotice(string _) => notices++;
        session.Notice += OnNotice;
        try
        {
            MemoryGovernor.ReportOsEvent(PressureLevel.Warning);
            await WaitAsync(() => !session.IsEnhanced && !session.EnhancedDisplay, "内存告警关闭增强");
            await WaitAsync(
                () => root.Toast.IsVisible && root.Toast.Message == StatusMessages.EnhanceClosedForMemory,
                "内存告警提示条");
            if (notices != 1)
                throw new InvalidOperationException($"内存关闭增强应只发一次提示，实际 {notices}");
            lines.Add("PASS scope02：OS 内存告警关闭增强并发出一次性 EnhanceClosedForMemory 提示");
        }
        finally
        {
            session.Notice -= OnNotice;
        }
    }

    /// <summary>
    /// STATE-05：已打开目录自身的访问检查失败时，保留主图与列表并显示持续的「文件夹不可用」状态条，
    /// 短时提示叠放在状态之上，星级入口与弹窗禁用；重新打开同一目录恢复后状态条收起。
    /// </summary>
    private static async Task VerifyFolderUnavailableAsync(
        PhotoViewer.ViewModels.Main.MainViewModel main,
        iOSNativeRootViewController root,
        string work,
        string small,
        List<string> lines)
    {
        string folder = Path.Combine(work, $"folder-unavailable-{DateTime.UtcNow.Ticks}");
        Directory.CreateDirectory(folder);
        File.Copy(small, Path.Combine(folder, "availability-a.jpg"), true);
        var real = new LocalFolderRef(folder);
        var monitored = new AccessRevokingFolderRef(real);
        try
        {
            await main.FolderVM.OpenFolderAsync(monitored);
            await WaitAsync(() => main.FolderVM.AllFiles.Count == 1 && main.CurrentFile != null, "文件夹不可用素材就绪");
            if (root.FolderUnavailableBar.IsVisible)
                throw new InvalidOperationException("可用文件夹不应显示不可用状态条");

            monitored.Revoked = true;
            // 同目录刷新枚举失败会走共享访问检查；失败即进入不可用状态，同时保留已显示的快照。
            await main.FolderVM.OpenFolderAsync(monitored);
            await WaitAsync(() => main.FolderVM.IsFolderUnavailable, "文件夹不可用状态");
            await WaitAsync(() => root.FolderUnavailableBar.IsVisible, "不可用状态条出现");

            var bar = root.FolderUnavailableBar;
            if (bar.Text != StatusMessages.FolderUnavailable)
                throw new InvalidOperationException($"状态条文案不符：{bar.Text}");
            if (bar.ActionButton.Title(UIControlState.Normal) != StatusMessages.ReopenFolder)
                throw new InvalidOperationException($"文字按钮文案不符：{bar.ActionButton.Title(UIControlState.Normal)}");
            if (main.CurrentFile == null || main.FileVM.ThumbnailList.FilteredFiles.Count != 1)
                throw new InvalidOperationException("不可用状态改变了已显示的照片或列表");
            if ((double)bar.Frame.Height < DesignTokens.StatusToastFontSize + DesignTokens.StatusToastPaddingY * 2
                || (double)bar.ActionButton.Bounds.Width <= 0)
                throw new InvalidOperationException($"状态条尺寸异常：{bar.Frame.Size}, button={bar.ActionButton.Bounds.Size}");
            // 适应区由主图视图尺寸与四边避让给出（与 LayoutOverlays 同一口径），UIKit 以左上为原点。
            var bounds = root.Photo.Bounds;
            var insets = root.Photo.FitInsets;
            double fitY = (double)insets.Top;
            double fitHeight = (double)bounds.Height - (double)insets.Top - (double)insets.Bottom;
            double expectedY = fitY + fitHeight - DesignTokens.StatusToastBottomMargin - (double)bar.Frame.Height;
            if (Math.Abs((double)bar.Frame.Y - expectedY) > 0.5)
                throw new InvalidOperationException($"状态条未落在适应区底部距底 24：y={bar.Frame.Y}, expected={expectedY}");
            if (!root.Toast.IsVisible)
                throw new InvalidOperationException("打开失败提示应与状态条同时可见");
            double toastBottom = (double)(root.Toast.Frame.Y + root.Toast.Frame.Height);
            if (Math.Abs(toastBottom - ((double)bar.Frame.Y - DesignTokens.StatusToastStackGap)) > 0.5)
                throw new InvalidOperationException(
                    $"提示条未叠放在状态条之上：toastBottom={toastBottom}, barTop={bar.Frame.Y}");
            if (root.ControlBar.RatingControl.Enabled)
                throw new InvalidOperationException("文件夹不可用时星级控件仍可用");
            // 状态条只有文字按钮接收触摸，空白处与主图照常。
            if (bar.HitTest(new CGPoint(2, 2), null) != null)
                throw new InvalidOperationException("状态条空白处拦截了触摸");
            var buttonCenter = new CGPoint((double)bar.ActionButton.Frame.GetMidX(), (double)bar.ActionButton.Frame.GetMidY());
            if (bar.HitTest(buttonCenter, null) is not UIButton hit || !ReferenceEquals(hit, bar.ActionButton))
                throw new InvalidOperationException("「重新打开…」没有接收触摸");
            if (root.RatingPopup.IsOpen)
                throw new InvalidOperationException("文件夹不可用时星级弹窗仍然打开");

            await main.FolderVM.OpenFolderAsync(real);
            await WaitAsync(() => !main.FolderVM.IsFolderUnavailable, "文件夹可用性恢复");
            await WaitAsync(() => !bar.IsVisible, "不可用状态条收起");
            if (!root.ControlBar.RatingControl.Enabled)
                throw new InvalidOperationException("恢复后星级控件没有回到可用态");

            // 收尾回到套件原素材，临时目录随后删除时不留下指向它的当前照片。
            await main.FolderVM.OpenImageAsync(new LocalFileRef(small));
            await WaitAsync(() => main.CurrentFile?.Name == Path.GetFileName(small), "文件夹不可用回归收尾");
            lines.Add("PASS state05：目录访问失效保留快照、持续状态叠放提示并禁用星级，重开后恢复");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private static void SetReadOnly(string path, bool readOnly)
        => File.SetUnixFileMode(path, readOnly
            ? UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead
            : UnixFileMode.UserRead | UnixFileMode.UserWrite);

    private static void SetDirectoryReadOnly(string path, bool readOnly)
        => File.SetUnixFileMode(path, readOnly
            ? UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

    private static async Task WaitAsync(Func<bool> condition, string label, int attempts = 2400)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new InvalidOperationException($"等待超时：{label}");
    }

    private sealed class FullFailingDecoder(IPresentationImageDecoder inner) : IPresentationImageDecoder
    {
        public Task<DecodedImage?> DecodeAsync(IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
            => target.IsFull && file.Name.Contains("fault-full-fail", StringComparison.Ordinal)
                ? Task.FromException<DecodedImage?>(new InvalidOperationException("injected full decode failure"))
                : inner.DecodeAsync(file, target, encoding, cancellationToken);

        public Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken)
            => inner.DecodeThumbnailAsync(file, minShortEdge, cancellationToken);
    }

    private sealed class ParentFailingFileRef(IFileRef inner, IFolderRef parent) : IFileRef
    {
        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => inner.OpenReadAsync(cancellationToken);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) => inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) => Task.FromResult<IFolderRef?>(parent);
    }

    private sealed class FailingFolderRef(string name, string path) : IFolderRef
    {
        public string Name => name;
        public Uri Path { get; } = new(path);
        public StorageItemId StorageId => LocalStorageIdentity.FromLocalPath(path);
        public string? TryGetLocalPath() => path;

        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new UnauthorizedAccessException("injected folder enumeration failure");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    /// <summary>可撤销访问的目录引用：撤销后枚举与目录自身访问检查都按授权失效失败，其余委托真实目录。</summary>
    private sealed class AccessRevokingFolderRef(IFolderRef inner) : IFolderRef
    {
        /// <summary>是否已撤销目录访问。</summary>
        internal bool Revoked { get; set; }

        public string Name => inner.Name;
        public Uri Path => inner.Path;
        public StorageItemId StorageId => inner.StorageId;
        public string? TryGetLocalPath() => inner.TryGetLocalPath();

        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Revoked) throw new UnauthorizedAccessException("injected folder access loss");
            await foreach (var item in inner.GetItemsAsync(cancellationToken).ConfigureAwait(false)) yield return item;
        }

        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
            => inner.FindFileAsync(name, cancellationToken);

        public Task<IFileRef> CreateFileAsync(string name, CancellationToken cancellationToken = default)
            => inner.CreateFileAsync(name, cancellationToken);

        public Task CheckAccessAsync(CancellationToken cancellationToken = default)
            => Revoked
                ? Task.FromException(new UnauthorizedAccessException("injected folder access loss"))
                : inner.CheckAccessAsync(cancellationToken);
    }
}
