using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
#if PHOTOVIEWER_DINO
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.OnnxRuntime;
#endif
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using FocusManager = Microsoft.UI.Xaml.Input.FocusManager;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Analysis;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using ReactiveUI;
using SkiaSharp;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Windows.Native;

/// <summary>仅显式 --pv-native-smoke 启用的真实窗口定向回归，不写入用户设置、数据库或照片。</summary>
internal sealed partial class WindowsMainWindow
{
    /// <summary>验证真实队列、内嵌模型、D3D 窗口和代理升级，保存报告并关闭验收窗口。</summary>
    /// <returns>所有验证及窗口关闭完成后结束的任务；失败退出码为 1。</returns>
    internal async Task RunSmokeAsync()
    {
        Directory.CreateDirectory(SmokeOutputDirectory);
        File.WriteAllText(Path.Combine(SmokeOutputDirectory, "checks.json"), "[\"RUNNING\"]");
        var checks = new List<string>();
        try
        {
            // RATING-04 的间距与夹取断言按窗口在桌面上的实际位置判断：先把验收窗口放到工作区内的固定起点，
            // 系统新窗口级联才不会让同一份代码的几何每轮不同（只有检查模式移动主窗口）。
            PlaceSmokeWindowInWorkArea();
            await Task.Delay(150);
            _root.UpdateLayout();

            await CheckDispatchAsync();
            checks.Add("PASS dispatcher: Normal precedes queued Background; worker returns to UI thread");
            await CheckIconInkAlignmentAsync(checks);

            // WinRT 的 NumberPad* 与共享 GestureKey.NumPad* 名称不同;默认次级评分热键依赖这张显式映射。
            var numpadGesture = WindowsInput.FromKey(VirtualKey.NumberPad3, _main.Settings.AppleMapping);
            RequireSmoke(numpadGesture != null && _main.Settings.GetCommandByGesture(numpadGesture) == "SetRating3",
                "小键盘评分热键未映射到 SetRating3");
            checks.Add("PASS input: NumberPad3 maps through the shared gesture table to SetRating3");

            var (modelHash, editionFailure) = await Task.Run(CheckModel);
            if (editionFailure != null)
            {
                // 打包缺口必须报出来,但不阻断后续功能回归:标准版其余验收照跑,退出码仍为 1。
                checks.Add("FAIL standard edition assets: " + editionFailure);
            }
            else if (modelHash != null)
            {
                checks.Add("PASS embedded model: SHA256=" + modelHash + "; DirectML dual-output inference");
            }
            else
            {
                checks.Add("PASS standard edition: no embedded model, no ONNX Runtime / DirectML inference assembly, no DINO types in the product assemblies");
            }

            // SHELL-02：空态标题只有应用名，窗口态保留系统边框、去掉系统标题栏。
            RequireSmoke(_main.CurrentFile == null, "空态检查前已存在当前照片");
            RequireSmoke(_main.FolderVM.IsStartScreen, "启动空态未判定为首屏空态");
            RequireSmoke(Title == WindowsProductInfo.DisplayName, $"空态窗口标题不符: {Title}");
            RequireSmoke(_hintTitle.Text == WindowsProductInfo.DisplayName, $"空态主标题不符: {_hintTitle.Text}");
            RequireSmoke(_hintTitle.LineHeight == DesignTokens.ImageHintTitleLineHeight,
                $"空态主标题行高不符: {_hintTitle.LineHeight}");
            // STATE-01：首屏副标题是居中的两行，分隔字两侧留白由布局给出。
            RequireSmoke(_hintDetail.Visibility == Visibility.Collapsed
                && _hintStartDetail.Visibility == Visibility.Visible, "空态副标题未使用首屏两行布局");
            RequireSmoke(_hintStartPrefix.Text + _hintStartSeparator.Text + _hintStartSuffix.Text
                == PhotoHintText.EmptyDesktopDetail,
                $"空态副标题不符: {_hintStartPrefix.Text}{_hintStartSeparator.Text}{_hintStartSuffix.Text}");
            RequireSmoke(_hintStartPrefix.LineHeight == DesignTokens.ImageHintDetailLineHeight
                && _hintStartSuffix.LineHeight == DesignTokens.ImageHintDetailLineHeight, "空态副标题行高不符");
            RequireSmoke(_hintStartDetail.Margin.Top == DesignTokens.ImageHintRowGap, "空态两行行盒间距不符");
            RequireSmoke(_hintStartSeparator.Margin.Left == DesignTokens.ImageHintSeparatorGap
                && _hintStartSeparator.Margin.Right == DesignTokens.ImageHintSeparatorGap, "空态分隔字两侧留白不符");
            RequireSmoke(_hintPanel.MaxWidth == DesignTokens.ImageHintMaxWidth
                && _hintPanel.Margin.Left == DesignTokens.ImageHintInset
                && _hintPanel.Margin.Right == DesignTokens.ImageHintInset, "空态提示宽度或左右留白不符");
            var separatorBrush = _hintStartSeparator.Foreground as SolidColorBrush;
            RequireSmoke(separatorBrush?.Color == WindowsLayout.Token(DesignTokens.ColorTextTertiary),
                "空态副标题分隔字未使用三级文字色");
            RequireSmoke(_emptyHitArea.Visibility == Visibility.Visible, "首屏空态未接住主图点按");
            CheckWindowChrome();
            checks.Add($"PASS SHELL-02: content extends to the window top edge with system border kept and system title bar removed; empty state title {WindowsProductInfo.DisplayName}");
            checks.Add("PASS STATE-01: start screen product title, two centered operation rows with token line heights and tertiary separator color");
            await RunBarLuminanceChecksAsync(checks);

            await RunDeploymentChecksAsync(checks);

            // 单图素材放在独立目录：显式打开文件会刷新整个父目录（OPEN-08），与其他 harness
            // 共用 fixtures/ 根目录时，上一轮留下的图片会让"只有一张照片"的断言失效。
            var fixture = Path.Combine(SmokeOutputDirectory, "fixtures", "single", "checker.jpg");
            await Task.Run(() => CreateFixture(fixture));
            await OpenPathsAsync(new[] { fixture });
            await WaitForSmokeAsync(() => _session.Image is { SourceWidth: 3600, SourceHeight: 2400 }, "首次照片解码");
            RequireSmoke(_session.Image!.SourceWidth == 3600 && _session.Image.SourceHeight == 2400, "无 EXIF 尺寸时丢失真实源尺寸");
            await WaitForUploadAsync("首次主图上传");
            // OPEN-01：打开照片后离开首屏，提示与空态命中层都不得残留。
            RequireSmoke(!_main.FolderVM.IsStartScreen
                && _emptyHitArea.Visibility == Visibility.Collapsed
                && _hintPanel.Visibility == Visibility.Collapsed, "打开照片后仍保留首屏提示或空态命中层");
            // 大图在适应态首次上屏必须走代理档。这条断言只能放在 resize/缩放循环之前:循环里的
            // ZoomBy 会短暂把 NeedsFull 抬高,会话据此解出 Full,而 Full 一旦满足代理请求就不降级
            // 回代理(用已解出的全分辨率显示是更精确的正确行为)。循环之后再断言 IsProxy 只会测到
            // "不降级",测不到"首屏走代理"这个意图。
            RequireSmoke(_session.IsProxy, "大图在适应态首次显示未使用代理档");
            // 代理档必须真的上屏:纹理比源图小,而不是停在上一张(后台/同步上传失败时这里能立刻发现)。
            RequireSmoke(_photo.CurrentTextureSize.Width < 3600,
                $"代理档未上屏,主图纹理仍是 {_photo.CurrentTextureSize.Width}x{_photo.CurrentTextureSize.Height}");

            await RunKeyboardEntryChecksAsync(checks);

            foreach (var mode in new[] { LayoutMode.Col, LayoutMode.Row })
            {
                _main.Settings.LayoutMode = mode;
                foreach (var size in new[]
                {
                    new SizeInt32((int)DesignTokens.ShellWindowDefaultWidth, (int)DesignTokens.ShellWindowDefaultHeight),
                    new SizeInt32(830, 650),
                    new SizeInt32(700, (int)DesignTokens.ShellWindowMinHeight),
                    new SizeInt32((int)DesignTokens.ShellWindowDefaultWidth, (int)DesignTokens.ShellWindowDefaultHeight),
                })
                {
                    var scale = _root.XamlRoot.RasterizationScale;
                    AppWindow.Resize(new SizeInt32((int)Math.Round(size.Width * scale), (int)Math.Round(size.Height * scale)));
                    await Task.Delay(200);
                    _root.UpdateLayout();
                    await WaitForSmokeAsync(() => _photo.PhysicalViewport.Width > 1 && _photo.PhysicalViewport.Height > 1, "窗口物理视口");
                    RequireSmoke(_session.Error.Length == 0, "主图解码报错：" + _session.Error);
                    RequireSmoke(_photo.PhysicalViewport.Width == Math.Round(_photo.ActualWidth * scale)
                        && _photo.PhysicalViewport.Height == Math.Round(_photo.ActualHeight * scale), "resize 后交换链尺寸未更新");

                    _photo.FitToView();
                    _photo.ZoomBy(1.1);
                    _photo.FitToView();
                    CheckHoverTitleBar();
                    // TOOLBAR-08：空间不足先按组换行/换列；只有单组超长才允许沿主轴滚动。
                    if (size.Width == 700)
                    {
                        RequireSmoke(_controlBar.GroupLineCount >= 2, $"{mode} 700 宽下控制栏未按组换行");
                        RequireSmoke(_controlBar.ScrollableMain <= 0.5,
                            $"{mode} 700 宽下控制栏仍以滚动代替换行: {_controlBar.ScrollableMain}");
                    }

                    checks.Add($"PASS resize/present/titlebar: {mode} {size.Width}x{size.Height} scale={scale}");
                }
            }

            await RunShellLayoutChecksAsync(checks);

            RequireSmoke(_session.Image != null, "resize/缩放循环后主图帧丢失");
            _photo.ToggleFit();
            await WaitForSmokeAsync(() => _session.Image != null && !_session.IsProxy, "100% Full 升级");
            await WaitForUploadAsync("Full 主图上传");
            RequireSmoke(Math.Abs(_photo.PhysicalScale - 1) < 1e-6, "Full 热替换后物理 100% 发生跳变");
            RequireSmoke(_session.Image!.Width == 3600 && _session.Image.Height == 2400, "Full 未取得完整源像素");
            // Full 必须真的换到主图纹理上(大图走后台上传,失败时会静默停在代理帧)。
            RequireSmoke(_photo.CurrentTextureSize == (3600, 2400),
                $"Full 未真正上传到主图纹理: {_photo.CurrentTextureSize.Width}x{_photo.CurrentTextureSize.Height}");
            checks.Add("PASS no-EXIF proxy to Full: 3600x2400 source retained; physical scale remains 1.0");

            await RunNavigatorChecksAsync(checks);
            await RunExifOrientationChecksAsync(checks);
            await RunFilmstripTakeoverChecksAsync(checks);
            await RunAnalysisChecksAsync(checks);
            await RunAnalysisTileClearChecksAsync(checks);
            await RunEnhancementChecksAsync(checks);
            await RunSimilarityPanelChecksAsync(checks);
            await RunRatingFailureChecksAsync(checks);
            await RunUploadChecksAsync(checks);
            await RunRatingConflictChecksAsync(checks);
            await RunSettingsDiagnosticChecksAsync(checks);
            await RunFilterBarChecksAsync(checks);
            RunGlassSurfaceChecks(checks);
            await RunAnalysisPreviewPointerChecksAsync(checks);
            await RunWindowStateChecksAsync(checks);
            await RunTitleBarChromeChecksAsync(checks);

            _main.ToggleThumbnailView();
            _root.UpdateLayout();
            CheckHoverTitleBar();
            checks.Add("PASS SHELL-02 caption with filmstrip hidden: full-width title bar, acrylic background, caption across the window down to the window buttons");
            _main.ToggleThumbnailView();
            _photo.FitToView();
            Close();
            checks.Add("PASS window close: swap chain detached and D3D resources released");
            Environment.ExitCode = editionFailure == null ? 0 : 1;
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 1;
            checks.Add("FAIL " + exception);
            NativeStartupLog.Fail("native smoke", exception);
            Close();
        }
        finally
        {
            File.WriteAllText(Path.Combine(SmokeOutputDirectory, "checks.json"), JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    /// <summary>
    /// OPEN-06 二次激活:本进程持单实例键，真实拉起第二个进程（同一 EXE + 目标路径），
    /// 核对激活参数经 <c>RedirectActivationToAsync</c> 转发回主实例、主实例切到目标、二次进程自行退出。
    /// 这条路径没有其它 harness 覆盖：单实例键只有在非隔离运行时才注册。
    /// </summary>
    /// <returns>检查完成后的任务；失败退出码为 1。</returns>
    internal async Task RunActivationCheckAsync()
    {
        Directory.CreateDirectory(SmokeOutputDirectory);
        File.WriteAllText(Path.Combine(SmokeOutputDirectory, "activation-checks.json"), "[\"RUNNING\"]");
        var checks = new List<string>();
        try
        {
            var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "activation");
            Directory.CreateDirectory(folder);
            var first = Path.Combine(folder, "first.jpg");
            var second = Path.Combine(folder, "second.jpg");
            await Task.Run(() =>
            {
                CreateFixture(first);
                CreateFixture(second);
            });

            // 同版二次激活必须转发到同版主实例；键按产品包 ID 派生，另一产品的键不会命中本实例。
            RequireSmoke(
                WindowsSingleInstance.InstanceKey == WindowsProductInfo.PackageId + WindowsSingleInstance.InstanceKeySuffix,
                $"单实例键未按产品身份派生：{WindowsSingleInstance.InstanceKey}");
            RequireSmoke(
                WindowsSingleInstance.InstanceKey != WindowsSingleInstance.SiblingInstanceKey,
                $"标准版与 AI 版共用单实例键：{WindowsSingleInstance.InstanceKey}");
            checks.Add(
                $"PASS single instance key: {WindowsSingleInstance.InstanceKey}"
                + $" (product-scoped; {WindowsSingleInstance.SiblingInstanceKey} is a different product and never forwarded)");

            await OpenPathsAsync(new[] { folder });
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "first.jpg", "主实例载入目录首张");
            checks.Add("PASS primary: activation folder opened, current=first.jpg");

            var exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("无法取得当前进程可执行文件路径");
            using var child = Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Environment.CurrentDirectory,
                ArgumentList = { second },
            }) ?? throw new InvalidOperationException("二次进程未能启动");

            try
            {
                await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "second.jpg", "二次激活未把目标交给主实例", 20);
            }
            catch (TimeoutException exception)
            {
                throw new InvalidOperationException(
                    $"二次激活未切到 second.jpg（当前 {_main.CurrentFile?.Name ?? "null"}）", exception);
            }

            checks.Add("PASS second instance: activation forwarded, primary switched to second.jpg");

            RequireSmoke(child.WaitForExit(15000), "二次进程未在 15s 内退出（可能另开了窗口）");
            RequireSmoke(child.ExitCode == 0, $"二次进程退出码为 {child.ExitCode}");
            checks.Add("PASS second instance: exited with code 0 instead of opening a second window");
            _main.OpenCoordinator.Dispose();
            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 1;
            checks.Add("FAIL " + exception);
            NativeStartupLog.Fail("activation check", exception);
        }
        finally
        {
            File.WriteAllText(
                Path.Combine(SmokeOutputDirectory, "activation-checks.json"),
                JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    /// <summary>
    /// 主窗键盘入口:小键盘缩放映射、重复设闸、未绑定放行、文本编辑焦点放行与 Exchange 空态。
    /// 先建立真实前置条件(根元素焦点、无修饰键、非文本编辑焦点),再调用真实入口
    /// <see cref="HandleShortcutKey"/>;根元素 PreviewKeyDown 的事件派发仍未合成,留给 Windows 本机键盘验收。
    /// </summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunKeyboardEntryChecksAsync(List<string> checks)
    {
        var settings = _main.Settings;
        WindowsKeyDispatch.Route Resolve(GestureKey key, GestureModifiers modifiers, bool wasKeyDown, bool textEditingFocus = false)
            => WindowsKeyDispatch.Resolve(
                AppGesture.FromKey(new AppKeyGesture(key, modifiers)), settings, textEditingFocus, wasKeyDown);

        string FocusedElementName()
            => _root.XamlRoot is { } focusedRoot
                ? FocusManager.GetFocusedElement(focusedRoot)?.GetType().Name ?? "null"
                : "no-xamlroot";

        // 入口判定读的就是这些真实状态:焦点元素、实时修饰键、FromKey 译出的手势与解析结果。
        string DescribeEntry(VirtualKey key, bool wasKeyDown)
        {
            var textEditingFocus = IsTextEditingFocus();
            var gesture = WindowsInput.FromKey(key, settings.AppleMapping);
            var route = WindowsKeyDispatch.Resolve(gesture, settings, textEditingFocus, wasKeyDown);
            return $"key={key} wasKeyDown={wasKeyDown} focused={FocusedElementName()}"
                + $" textEditingFocus={textEditingFocus} modifiers={WindowsInput.CurrentModifiers()}"
                + $" gesture={gesture?.ToDisplayString(settings.AppleMapping) ?? "null"} gestureModifiers={gesture?.Key?.Modifiers.ToString() ?? "null"}"
                + $" route=(command={route.Command ?? "null"}, consume={route.Consume}, execute={route.ShouldExecute})";
        }

        bool EntryReady()
            => _root.XamlRoot is { } focusedRoot
                && ReferenceEquals(FocusManager.GetFocusedElement(focusedRoot), _root)
                && !IsTextEditingFocus()
                && WindowsInput.CurrentModifiers() == GestureModifiers.None;

        bool EnterShortcut(VirtualKey key, bool wasKeyDown, out string diagnosis)
        {
            diagnosis = DescribeEntry(key, wasKeyDown);
            NativeStartupLog.Write("keyboard entry: " + diagnosis);
            return HandleShortcutKey(key, wasKeyDown);
        }

        // 小键盘 +/- 必须并入主键盘 +/- 的手势,默认 Ctrl+/- 缩放才对小键盘生效;Enter 仍按共享名 Return 映射。
        var add = WindowsInput.FromKey(VirtualKey.Add, settings.AppleMapping)?.Key;
        var subtract = WindowsInput.FromKey(VirtualKey.Subtract, settings.AppleMapping)?.Key;
        RequireSmoke(add is { Key: GestureKey.OemPlus }, $"小键盘加号未映射为 OemPlus: {add?.Key}");
        RequireSmoke(subtract is { Key: GestureKey.OemMinus }, $"小键盘减号未映射为 OemMinus: {subtract?.Key}");
        RequireSmoke(WindowsInput.FromKey(VirtualKey.Enter, settings.AppleMapping)?.Key is { Key: GestureKey.Return }, "回车未映射为 Return");
        RequireSmoke(Resolve(GestureKey.OemPlus, GestureModifiers.Control, false).Command == "ZoomInPreset",
            "Ctrl+小键盘加号未解析到 ZoomInPreset");
        RequireSmoke(Resolve(GestureKey.OemMinus, GestureModifiers.Control, false).Command == "ZoomOutPreset",
            "Ctrl+小键盘减号未解析到 ZoomOutPreset");

        // INPUT-05:可重复命令按住继续执行,不可重复命令的重复按键只消费不执行。
        RequireSmoke(Resolve(GestureKey.Right, GestureModifiers.None, true) is { Command: "Next", Consume: true },
            "上一张/下一张的按住重复被设闸拦下");
        RequireSmoke(Resolve(GestureKey.D3, GestureModifiers.None, true) is { Consume: true, ShouldExecute: false },
            "评分命令的按住重复没有被吞掉");

        // 未绑定与文本编辑焦点都放行,预览入口不能无条件截获。
        RequireSmoke(Resolve(GestureKey.K, GestureModifiers.None, false) is { Consume: false },
            "未绑定按键被输入入口消费");
        RequireSmoke(Resolve(GestureKey.Right, GestureModifiers.None, false, textEditingFocus: true) is { Consume: false },
            "文本编辑焦点下的按键被快捷键截获");

        // 真实入口读真实焦点与真实修饰键:先把焦点落回根元素(IsTabStop),连续两次状态正常才调用。
        var focusRequested = _root.Focus(FocusState.Programmatic);
        NativeStartupLog.Write(
            $"keyboard entry: focus(FocusState.Programmatic)={focusRequested} focused={FocusedElementName()}"
            + $" textEditingFocus={IsTextEditingFocus()} modifiers={WindowsInput.CurrentModifiers()}");
        var focusTimer = Stopwatch.StartNew();
        var readyStreak = 0;
        while (readyStreak < 2)
        {
            readyStreak = EntryReady() ? readyStreak + 1 : 0;
            if (readyStreak >= 2)
            {
                break;
            }

            if (focusTimer.Elapsed > TimeSpan.FromSeconds(5))
            {
                var timeoutDiagnosis = DescribeEntry(VirtualKey.Right, false);
                NativeStartupLog.Write("keyboard entry: 前置条件超时 " + timeoutDiagnosis);
                throw new InvalidOperationException(
                    $"键盘入口前置条件未在 5s 内稳定(根元素焦点/非文本编辑焦点/无修饰键),"
                    + $" focus(FocusState.Programmatic)={focusRequested}; {timeoutDiagnosis}");
            }

            await Task.Delay(50);
        }

        // 真实入口:未绑定放行、绑定消费。
        RequireSmoke(!EnterShortcut(VirtualKey.K, false, out var unboundDiagnosis), "主窗入口消费了未绑定按键; " + unboundDiagnosis);
        var current = _main.CurrentFile;
        var rating = current?.Rating;
        RequireSmoke(EnterShortcut(VirtualKey.Right, false, out var nextDiagnosis), "主窗入口未消费已绑定按键; " + nextDiagnosis);
        RequireSmoke(ReferenceEquals(_main.CurrentFile, current), "只有一张照片时上一张/下一张不该换图");
        RequireSmoke(EnterShortcut(VirtualKey.Number3, true, out var repeatDiagnosis), "评分命令的重复按键未被入口消费; " + repeatDiagnosis);
        RequireSmoke(current?.Rating == rating, "评分命令的重复按键仍写入了星级");

        // Exchange 在 LastFile 为空时不动:共享实现会把 CurrentFile 置空(空态会因此回到空首屏)。
        var lastFile = _main.LastFile;
        try
        {
            _main.LastFile = null;
            Execute("Exchange");
            RequireSmoke(ReferenceEquals(_main.CurrentFile, current), "LastFile 为空时 Exchange 清空了当前照片");
        }
        finally
        {
            _main.LastFile = lastFile;
        }

        checks.Add("PASS keyboard entry: numpad +/- map to OemPlus/OemMinus (Ctrl+zoom), Enter→Return, repeat gate keeps Next and swallows rating repeat, unbound/text-edit keys pass through, Exchange no-ops without LastFile; real entry runs with root focus, no modifiers and no text-edit focus");
    }

    /// <summary>窗口态:最大化/还原/全屏与退出全屏的呈现器状态、窗口帧与标题栏按钮(SHELL-02、SHELL-03)。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunWindowStateChecksAsync(List<string> checks)
    {
        RequireSmoke(!IsFullScreen, "检查开始前窗口已处于全屏");
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored },
            $"初始窗口态应为还原: {(AppWindow.Presenter as OverlappedPresenter)?.State}");
        var normalWidth = _root.ActualWidth;

        ToggleMaximizeWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }, "最大化未生效");
        RequireSmoke(_root.ActualWidth > normalWidth, "最大化后窗口内容没有变大");
        CheckTitleBarButtons();

        ToggleMaximizeWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }, "从最大化还原未生效");
        CheckTitleBarButtons();

        // 从最大化进入全屏:系统的 FullScreenPresenter 真全屏,窗口帧与内容区都完整覆盖屏幕。
        ToggleMaximizeWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }, "全屏前的最大化未生效");

        ToggleFullScreenWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(IsFullScreen, $"最大化态进入全屏未生效: {AppWindow.Presenter.Kind}");
        var outer = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).OuterBounds;
        var fullScale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        RequireSmoke(AppWindow.Position == new PointInt32(outer.X, outer.Y),
            $"全屏窗口帧原点没有贴齐屏幕: {AppWindow.Position} != ({outer.X},{outer.Y})");
        RequireSmoke(AppWindow.Size == new SizeInt32(outer.Width, outer.Height),
            $"全屏窗口帧尺寸没有覆盖屏幕: {AppWindow.Size} != {outer.Width}x{outer.Height}");
        RequireSmoke((int)Math.Round(_root.ActualWidth * fullScale) == outer.Width
                && (int)Math.Round(_root.ActualHeight * fullScale) == outer.Height,
            $"全屏内容未覆盖整个屏幕: content={_root.ActualWidth * fullScale:0}x{_root.ActualHeight * fullScale:0} display={outer.Width}x{outer.Height}");
        CheckWindowChrome();
        CheckTitleBarButtons();
        CheckFullScreenHoverTitleBar();
        var taskbar = await CheckFullScreenTaskbarAsync(outer);

        // 全屏态最小化与还原经 ShowWindow,呈现器保持全屏并重新覆盖屏幕。
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        MinimizeWindow();
        await Task.Delay(250);
        RequireSmoke(IsIconic(hwnd), "全屏态最小化未生效");
        BringToFront();
        await Task.Delay(350);
        _root.UpdateLayout();
        RequireSmoke(IsFullScreen, "全屏态还原后丢失全屏");
        RequireSmoke(!IsIconic(hwnd), "全屏态还原后窗口仍最小化");
        RequireSmoke(AppWindow.Position == new PointInt32(outer.X, outer.Y)
                && AppWindow.Size == new SizeInt32(outer.Width, outer.Height),
            $"全屏态还原后未重新覆盖屏幕: {AppWindow.Position} {AppWindow.Size}");

        // 退出全屏:回到进入前的最大化态,恢复有边框、无系统标题栏的自绘窗口外观。
        ToggleFullScreenWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(!IsFullScreen, "退出全屏后仍处于全屏呈现器");
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized },
            $"退出全屏未回到进入前的最大化态: {(AppWindow.Presenter as OverlappedPresenter)?.State}");
        CheckWindowChrome();
        CheckTitleBarButtons();

        ToggleMaximizeWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored },
            "从最大化还原回普通窗口未生效");

        // 从普通窗口进入全屏,退出后必须回到原普通窗口帧,不落在最大化态。
        var restoredFrame = (Position: AppWindow.Position, Size: AppWindow.Size);
        ToggleFullScreenWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(IsFullScreen, "从还原态进入全屏未生效");
        CheckWindowChrome();
        CheckFullScreenHoverTitleBar();
        ToggleFullScreenWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(!IsFullScreen, "从还原态退出全屏后仍处于全屏呈现器");
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored },
            $"从还原态退出全屏未回到还原态: {(AppWindow.Presenter as OverlappedPresenter)?.State}");
        RequireSmoke(AppWindow.Position == restoredFrame.Position && AppWindow.Size == restoredFrame.Size,
            $"从还原态退出全屏未回到进入前的窗口帧: {AppWindow.Position} {AppWindow.Size} != {restoredFrame.Position} {restoredFrame.Size}");
        CheckWindowChrome();
        CheckTitleBarButtons();

        // 全屏态点「最大化」:退出全屏并最大化。
        ToggleFullScreenWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(IsFullScreen, "全屏态最大化检查前进入全屏未生效");
        ToggleMaximizeWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(!IsFullScreen, "全屏态点最大化后仍处于全屏呈现器");
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized },
            $"全屏态点最大化后未最大化: {(AppWindow.Presenter as OverlappedPresenter)?.State}");
        CheckWindowChrome();
        CheckTitleBarButtons();

        // 收尾回到干净的还原态。
        ToggleMaximizeWindow();
        await Task.Delay(300);
        _root.UpdateLayout();
        RequireSmoke(AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored },
            "窗口态检查收尾时未还原");
        _photo.FitToView();
        checks.Add("PASS window states: FullScreenPresenter true fullscreen covers the display frame and content; maximize/restore/fullscreen/exit keep the presenter chain consistent; fullscreen minimize/restore via ShowWindow keeps fullscreen and coverage; exit from maximized returns maximized and exit from restored returns the original window frame; the maximize button leaves fullscreen maximized; caption buttons flip 最大化/还原 and 全屏/退出全屏; fullscreen hover shows the bar with zero caption and transparent hit blockers that keep clicks, double-clicks, right-clicks and wheels off the content beneath while the filter control stays clickable and the window buttons stay on top, and the hidden bar passes the top edge through to the main image; " + taskbar);
    }

    /// <summary>
    /// 全屏任务栏降级(SHELL-03):主窗口在前台时,其所在显示器的任务栏取消置顶。
    /// 窗口被其他应用遮挡或无法前置时跳过,不把系统前台状态当成全屏失败。
    /// </summary>
    /// <param name="display">全屏所在显示器的外框</param>
    /// <returns>任务栏降级的检查结果(写进验收报告)</returns>
    private async Task<string> CheckFullScreenTaskbarAsync(RectInt32 display)
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        Activate();
        var foreground = false;
        for (var attempt = 0; attempt < 5 && !foreground; attempt++)
        {
            foreground = GetForegroundWindow() == hwnd;
            if (!foreground)
            {
                await Task.Delay(100);
            }
        }

        if (!foreground)
        {
            return "taskbar WS_EX_TOPMOST check skipped (window not foreground)";
        }

        var taskbars = new List<IntPtr>();
        EnumWindows((candidate, _) =>
        {
            var name = new StringBuilder(32);
            if (GetClassName(candidate, name, name.Capacity) > 0)
            {
                var className = name.ToString();
                if (className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                {
                    taskbars.Add(candidate);
                }
            }

            return true;
        }, IntPtr.Zero);

        var matched = 0;
        foreach (var taskbar in taskbars)
        {
            if (!GetWindowRect(taskbar, out var rect)
                || rect.Right <= display.X || rect.Left >= display.X + display.Width
                || rect.Bottom <= display.Y || rect.Top >= display.Y + display.Height)
            {
                continue;
            }

            matched++;
            var exStyle = GetWindowLongPtr(taskbar, GwlExStyle).ToInt64();
            RequireSmoke((exStyle & WsExTopmost) == 0,
                $"全屏态任务栏仍置顶: hwnd=0x{taskbar:X} exStyle=0x{exStyle:X} display={display}");
        }

        RequireSmoke(matched > 0, $"未找到全屏所在显示器的任务栏窗口: display={display}");
        return $"fullscreen taskbar dropped WS_EX_TOPMOST on {matched} matched taskbar window(s)";
    }

    /// <summary>
    /// 全屏悬停标题栏:显示时零面积 caption、顶边判成客户区,但可见标题栏由覆盖层内的透明拦截段接住指针;
    /// 行布局文件栏可见时让出筛选挖空;隐藏后拦截段一并收起,同一顶边位置不命中拦截层。
    /// </summary>
    private void CheckFullScreenHoverTitleBar()
    {
        SimulateTitleBarPointerForAcceptance(true, DesignTokens.ShellTitlebarHeight - 2);
        _root.UpdateLayout();
        RequireSmoke(_titleBar.IsVisible, "全屏态进入顶部热区后标题栏未显示");
        RequireNoCaptionRegions("全屏悬停态");
        var hit = HitTestClientPoint(_root.ActualWidth / 2, DesignTokens.ShellTitlebarHeight / 2);
        RequireSmoke(hit == HitClient, $"全屏悬停标题栏内未判成客户区: {hit}");

        var width = _root.ActualWidth;
        var barMid = DesignTokens.ShellTitlebarHeight / 2;
        var buttonLeft = _titleBar.GetButtonsLeft(_root);
        var fileBarVisible = _main.IsThumbnailViewVisible;
        var hasCutout = TitleBarLayout.HasCutout(_isRowLayout, fileBarVisible, _isTitleBarPersistent);
        var bounds = _filterBar.GetInteractiveBounds(_root);
        if (hasCutout)
        {
            var cutLeft = Math.Clamp(bounds.X, 0, width);
            var cutRight = Math.Clamp(bounds.X + bounds.Width, cutLeft, width);

            // 筛选挖空左侧:标题栏空处必须由拦截层接住,不能落到底层主图或文件栏。
            RequireSmoke(cutLeft > 1, $"全屏行布局筛选挖空没有给左段留下空间: cutLeft={cutLeft}");
            RequireTitleBarBlockerProbe(cutLeft / 2, barMid, true, "全屏悬停标题栏左段");

            // 筛选挖空中心:拦截层让开,筛选控件仍可点。
            var cutCenterX = Math.Clamp(bounds.X + bounds.Width / 2, 0, width);
            var cutCenterY = Math.Clamp(bounds.Y + bounds.Height / 2, 0, DesignTokens.ShellTitlebarHeight - 1);
            RequireTitleBarBlockerProbe(cutCenterX, cutCenterY, false, "全屏悬停筛选挖空");

            // 筛选挖空右侧到按钮组左缘之间:同样由拦截层接住。
            if (buttonLeft - cutRight > 1)
            {
                RequireTitleBarBlockerProbe((cutRight + buttonLeft) / 2, barMid, true, "全屏悬停标题栏右段");
            }
        }
        else
        {
            RequireTitleBarBlockerProbe(Math.Min(width / 2, Math.Max(1, buttonLeft - 1)), barMid, true, "全屏悬停标题栏");
        }

        SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
        _root.UpdateLayout();
        RequireSmoke(!_titleBar.IsVisible, "全屏态指针离开热区后标题栏仍显示");
        RequireNoCaptionRegions("全屏隐藏态");
        RequireTitleBarBlockerProbe(Math.Min(width / 2, Math.Max(1, buttonLeft - 1)), barMid, false, "全屏隐藏态顶边");
    }

    /// <summary>
    /// 真实 XAML 命中核对:标题栏位置的首个命中元素是否为透明拦截段。
    /// </summary>
    /// <param name="x">命中点 X(窗口内容坐标)</param>
    /// <param name="y">命中点 Y(窗口内容坐标)</param>
    /// <param name="expectBlocker">是否应命中拦截段</param>
    /// <param name="stage">失败时的阶段名</param>
    private void RequireTitleBarBlockerProbe(double x, double y, bool expectBlocker, string stage)
    {
        var first = VisualTreeHelper.FindElementsInHostCoordinates(new Point(x, y), _root).FirstOrDefault();
        var isBlocker = first != null && _titleBar.IsHitBlocker(first);
        RequireSmoke(isBlocker == expectBlocker,
            $"{stage}命中不符: 首命中元素={first?.GetType().Name ?? "无"}, blocker={isBlocker}, 期望={expectBlocker} at ({x:0.#},{y:0.#})");
    }

    /// <summary>SHELL-02 / MENU-06 / TOOLBAR-04：悬停与窄宽度常驻标题栏、动态标题、窗口图标、菜单图标与命令提示。</summary>
    private async Task RunTitleBarChromeChecksAsync(List<string> checks)
    {
        CheckWindowChrome();
        CheckHoverTitleBar();
        CheckTitleBarButtons();
        await CheckDynamicWindowTitleAsync();
        RequireSmoke(_titleBar.TitleText == Title && Title == BuildWindowTitle(),
            $"标题栏文字与系统窗口标题不同源: {_titleBar.TitleText} / {Title} / {BuildWindowTitle()}");
        await CheckTitleBarBackdropAsync();
        CheckWindowIcon();
        await CheckContextMenuIconsAsync();
        CheckCommandTooltips();
        checks.Add("PASS SHELL-02 backdrop" + _backdropSummary + ": the title bar acrylic is composed by the XAML compositor (VisualSurface capture of the content stacked over the GPU swap chain -> Gaussian blur with calibrated luminosity and theme tint layers), the swap chain carries no title-bar region, screen readback shows the band pixel differs from / keeps the hue of / is darker than the plain photo and returns when hidden, WinUI noise texture remains on the swap-chain bar layers, foreground probe (white XAML block over the swap-chain bar) darkened when composed and lifting its neighbour by Gaussian spread"
            + _probeSummary + ", whole-window band screenshot exported");
        checks.Add($"PASS SHELL-02/MENU-06/TOOLBAR-04: hover and persistent title bars with a DPI-matched token-sized icon, zero caption while hover-hidden, full-width acrylic and title-bar row offset at the narrow width, persistent visibility outside the hot zone and on deactivation, hover bar collapsing on deactivation yet waking from the top hot zone while inactive, restored hover overlay at the default window size, caption regions ending at the buttons and excluding filter controls only in hover mode, column file-bar header showing the same icon and folder name with identical start positions across title-bar visibility, caption text mirrored from folder - file - {AppTitle} title (single-image dedupe), window icon served from icon.ico via WM_GETICON, semantic menu icons including toggles, shared command tooltip format");
    }

    /// <summary>动态标题:<c>文件夹名 - 文件名 - 产品名</c>,无文件只有应用名,单图重复名去重(产品名按发行版)。</summary>
    /// <returns>检查完成后的任务</returns>
    private async Task CheckDynamicWindowTitleAsync()
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "title");
        Directory.CreateDirectory(folder);
        await Task.Run(() =>
        {
            CreateFixture(Path.Combine(folder, "title-a.jpg"));
            CreateFixture(Path.Combine(folder, "title-b.jpg"));
        });

        var folderName = Path.GetFileName(folder);
        await OpenPathsAsync(new[] { folder });
        await WaitForSmokeAsync(() => _main.CurrentFile != null && _main.FolderVM.FolderName == folderName,
            "标题素材载入");
        var expected = $"{folderName} - {_main.CurrentFile!.Name} - {AppTitle}";
        RequireSmoke(Title == expected, $"窗口标题不符: {Title} != {expected}");

        var first = _main.CurrentFile.Name;
        Execute("Next");
        await WaitForSmokeAsync(() => _main.CurrentFile?.Name != first, "标题随换图更新");
        expected = $"{folderName} - {_main.CurrentFile!.Name} - {AppTitle}";
        RequireSmoke(Title == expected, $"换图后窗口标题未更新: {Title} != {expected}");

        // 单图模式下共享 FolderViewModel 把目录名置成文件名:同名时标题只出现一次。
        var current = _main.CurrentFile!.Name;
        var originalFolderName = _main.FolderVM.FolderName;
        try
        {
            _main.FolderVM.FolderName = current;
            RequireSmoke(Title == $"{current} - {AppTitle}", $"单图模式标题未去重: {Title}");
        }
        finally
        {
            _main.FolderVM.FolderName = originalFolderName;
        }

        expected = $"{originalFolderName} - {current} - {AppTitle}";
        RequireSmoke(Title == expected, $"恢复目录名后标题未回到常规格式: {Title} != {expected}");

        // 文件夹恰好与应用同名:文件夹段必须保留,应用名仍作为最后一段。
        var sameNameFolder = Path.Combine(SmokeOutputDirectory, "fixtures", AppTitle);
        Directory.CreateDirectory(sameNameFolder);
        await Task.Run(() => CreateFixture(Path.Combine(sameNameFolder, "color-srgb.jpg")));
        await OpenPathsAsync(new[] { sameNameFolder });
        await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "color-srgb.jpg" && _main.FolderVM.FolderName == AppTitle,
            "同名文件夹标题");
        RequireSmoke(Title == $"{AppTitle} - color-srgb.jpg - {AppTitle}",
            $"文件夹与应用同名时标题少了一段: {Title}");
    }

    /// <summary>
    /// SHELL-02:标题栏背板由合成材质绘制 —— 取样树(<see cref="WindowsTitleBarBackdrop"/>)把主图交换链顶部
    /// 与压在其上的 XAML 内容一起经 VisualSurface 取走,模糊后叠亮度/颜色混合,标题栏背景不进交换链层。
    /// 因此这里直接读屏幕核对:显示时的带内像素与隐藏时不同、保留照片色相(非中性灰)、更暗,
    /// 隐藏后回到原始像素;交换链里没有标题栏区段,XAML 背景分段也不铺到主图区段上。
    /// </summary>
    /// <returns>检查完成后的任务</returns>
    private async Task CheckTitleBarBackdropAsync()
    {
        var mode = _main.Settings.LayoutMode;
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "backdrop");
        var path = Path.Combine(folder, "saturated.jpg");
        await Task.Run(() => CreateSaturatedFixture(path));
        try
        {
            _main.Settings.LayoutMode = LayoutMode.Col;
            _main.IsThumbnailViewVisible = true;
            AppWindow.Resize(new SizeInt32(
                (int)Math.Round(DesignTokens.ShellWindowDefaultWidth * _root.XamlRoot!.RasterizationScale),
                (int)Math.Round(DesignTokens.ShellWindowDefaultHeight * _root.XamlRoot!.RasterizationScale)));
            await Task.Delay(200);
            await OpenPathsAsync(new[] { path });
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "saturated.jpg" && _session.Image != null,
                "背板素材载入");
            await WaitForUploadAsync("背板素材代理上传");
            _root.UpdateLayout();
            _photo.FitToView();
            _photo.ToggleFit();
            await WaitForSmokeAsync(() => _session.Image != null && !_session.IsProxy, "背板素材全部位");
            await WaitForUploadAsync("背板素材上传");
            _root.UpdateLayout();
            await Task.Delay(80);
            RequireSmoke(_isRowLayout == false, "列布局未生效,背板检查需要列布局");

            var band = ExpectedTitleBarBand();
            RequireSmoke(band.Width > 8 && band.Height > 8,
                $"标题栏与窗口没有重叠区段: band={band}, root={_root.ActualWidth}x{_root.ActualHeight}");
            // 取样点落在标题栏空白处:标题文字贴左缘、窗口按钮占最右按钮组,取 65% 宽、栏高中线。
            var sample = new Rect((band.Width * 0.65) - (ScreenSampleSize / 2),
                (band.Height / 2) - (ScreenSampleSize / 2), ScreenSampleSize, ScreenSampleSize);

            // 1) 隐藏态:合成材质收起、交换链里也没有标题栏区段,取基准像素。
            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);
            RequireSmoke(_titleBarMaterial is not { IsVisible: true }, "标题栏隐藏后合成材质仍在显示");
            RequireSmoke(!HasTitleBarSwapChainRegion(), "标题栏隐藏时主图仍在画标题栏背板");
            RequireSmoke(TrySampleScreenAverage(sample, out var plain), $"隐藏态背板屏幕取样失败: {sample}");

            // 2) 显示态:合成材质盖住整条标题栏,同一点应变成亚克力(偏色仍带照片色相、更暗)。
            SimulateTitleBarPointerForAcceptance(true, 4);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);
            RequireSmoke(_titleBar.IsVisible, "标题栏未进入显示态");
            RequireSmoke(_titleBarMaterial is { IsVisible: true },
                "标题栏没有走合成材质路径(WindowsTitleBarBackdrop 不可见,只可能是回退路径)");
            RequireSmoke(!HasTitleBarSwapChainRegion(),
                $"标题栏背景仍画在主图交换链上: [{string.Join("; ", _photo.BackdropRegions)}]");
            RequireSmoke(_titleBarBackdrop is { } barSpan
                && Math.Abs(barSpan.X) < 0.5 && Math.Abs(barSpan.Width - _root.ActualWidth) < 0.5,
                $"标题栏亚克力没有铺满窗口宽: {_titleBarBackdrop} vs {_root.ActualWidth}");
            RequireSmoke(TrySampleScreenAverage(sample, out var banded), $"显示态背板屏幕取样失败: {sample}");
            var delta = Math.Max(Math.Abs(banded.R - plain.R), Math.Max(Math.Abs(banded.G - plain.G), Math.Abs(banded.B - plain.B)));
            RequireSmoke(delta > 0.02,
                $"背板没有改变带内像素: plain=({plain.R:0.000},{plain.G:0.000},{plain.B:0.000})"
                + $" banded=({banded.R:0.000},{banded.G:0.000},{banded.B:0.000})");
            var chroma = Math.Max(banded.R, Math.Max(banded.G, banded.B)) - Math.Min(banded.R, Math.Min(banded.G, banded.B));
            RequireSmoke(chroma > 0.02,
                $"背板把饱和照片压成了中性灰: chroma={chroma:0.000}"
                + $" banded=({banded.R:0.000},{banded.G:0.000},{banded.B:0.000})");
            var plainLuma = ScreenLuma(plain);
            var bandedLuma = ScreenLuma(banded);
            RequireSmoke(bandedLuma < plainLuma,
                $"背板没有压暗照片: plain={plainLuma:0.000} banded={bandedLuma:0.000}");

            // 3) 合成路径:整条标题栏都由取样树绘制,不铺 XAML 亚克力分段;交换链层的栏底仍带 WinUI 随包的噪点纹理,
            //    与 XAML 前景一起进入取样树。
            _backdropSummary = $" screen plain=({plain.R:0.000},{plain.G:0.000},{plain.B:0.000})"
                + $" band=({banded.R:0.000},{banded.G:0.000},{banded.B:0.000}) chroma={chroma:0.000}"
                + $" luma={plainLuma:0.000}->{bandedLuma:0.000} regions={_photo.BackdropRegions.Count}";
            RequireSmoke(_titleBar.BackgroundSegments.Count == 0,
                $"主图铺满窗口时标题栏仍铺了 XAML 亚克力分段: [{string.Join("; ", _titleBar.BackgroundSegments)}]");
            RequireSmoke(_photo.HasBackdropNoise, "交换链栏底没有载入 WinUI 亚克力噪点纹理");

            // 4) 导出整窗截图(屏幕取样,已含交换链与合成材质)供目视核对。
            SaveWindowScreenshot("titlebar-backdrop.png");

            // 5) 再隐藏:屏幕读数必须回到未加合成材质的原始像素。
            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);
            RequireSmoke(_titleBarMaterial is not { IsVisible: true }, "再次隐藏后合成材质仍在显示");
            RequireSmoke(!HasTitleBarSwapChainRegion(), "再次隐藏后主图仍在画标题栏背板");
            RequireSmoke(TrySampleScreenAverage(sample, out var restored), $"恢复态背板屏幕取样失败: {sample}");
            RequireSmoke(Math.Abs(restored.R - plain.R) < 0.012 && Math.Abs(restored.G - plain.G) < 0.012
                && Math.Abs(restored.B - plain.B) < 0.012,
                $"隐藏后带内像素没有回到原图: plain=({plain.R:0.000},{plain.G:0.000},{plain.B:0.000})"
                + $" restored=({restored.R:0.000},{restored.G:0.000},{restored.B:0.000})");

            // 6) 叠压回归:取样树要把压在交换链栏底之上的 XAML 前景一起模糊。
            await CheckTitleBarForegroundProbeAsync();
        }
        finally
        {
            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
            _main.Settings.LayoutMode = mode;
        }
    }

    /// <summary>背板实测数值(写进汇总行,便于对照)。</summary>
    private string _backdropSummary = string.Empty;

    /// <summary>线性分量 → sRGB 编码值(0–1)。</summary>
    /// <param name="linear">线性分量</param>
    /// <returns>编码值</returns>
    private static float SrgbEncode(float linear)
    {
        linear = Math.Clamp(linear, 0f, 1f);
        return linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    /// <summary>标题栏带(窗口内容坐标):合成材质按整窗宽铺 <c>shell.titlebar.height</c>。</summary>
    /// <returns>区段(DIP)。</returns>
    private Rect ExpectedTitleBarBand()
        => new(0, 0, _root.ActualWidth, Math.Min(DesignTokens.ShellTitlebarHeight, _root.ActualHeight));

    /// <summary>交换链区段里是否还留着标题栏那一段:合成路径下必须没有,只有回退路径才交给交换链。</summary>
    /// <returns>存在标题栏区段时为 true。</returns>
    private bool HasTitleBarSwapChainRegion() => _photo.BackdropRegions.Any(region => region.IsTitleBar);

    /// <summary>交换链区段里是否有一段与给定矩形一致(1 DIP 容差)。</summary>
    /// <param name="rect">期望矩形。</param>
    /// <returns>存在时为 true。</returns>
    private bool HasBackdropRegion(Rect rect) => _photo.BackdropRegions.Any(region => SameRect(region.Bounds, rect));

    /// <summary>两矩形四边是否在 1 DIP 内一致。</summary>
    /// <param name="a">矩形 a。</param>
    /// <param name="b">矩形 b。</param>
    /// <returns>一致时为 true。</returns>
    private static bool SameRect(Rect a, Rect b)
        => Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1
            && Math.Abs(a.Width - b.Width) <= 1 && Math.Abs(a.Height - b.Height) <= 1;

    /// <summary>
    /// SHELL-02 叠压回归:取样树必须把"压在交换链栏底之上的 XAML 前景"一起取走并模糊。
    /// 在文件栏顶部空白区(筛选控件上方、标题文字行之外)临时放一块白块作控件前景探针:
    /// 标题栏隐藏时屏幕直接读到白,显示时同一位置被合成亚克力压暗,右侧相邻区因为高斯扩散比不放白块时更亮一点。
    /// 探针的挂载与移除都在 try/finally 里,不留痕。
    /// </summary>
    /// <returns>检查完成后的任务</returns>
    private async Task CheckTitleBarForegroundProbeAsync()
    {
        var probe = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = ForegroundProbeRect.Width,
            Height = ForegroundProbeRect.Height,
            Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(ForegroundProbeRect.X, ForegroundProbeRect.Y, 0, 0),
            IsHitTestVisible = false,
        };
        // 取样窗口取探针下缘内侧与它右侧紧邻区:两者都在标题栏高内、都避开靠左缘居中排的标题文字。
        var center = new Rect(ForegroundProbeRect.X + (ForegroundProbeRect.Width / 2) - (ScreenSampleSize / 2),
            ForegroundProbeRect.Bottom - ScreenSampleSize - 3, ScreenSampleSize, ScreenSampleSize);
        var adjacent = new Rect(ForegroundProbeRect.Right + 2, center.Y, ScreenSampleSize, ScreenSampleSize);
        RequireSmoke(!_isRowLayout && _main.IsThumbnailViewVisible,
            $"前景探针检查需要列布局与可见的文件栏: row={_isRowLayout} film={_main.IsThumbnailViewVisible}");
        RequireSmoke(ForegroundProbeRect.Right < FileBarRight && adjacent.Right < FileBarRight,
            $"前景探针超出文件栏: probe={ForegroundProbeRect} adjacent={adjacent} fileBarRight={FileBarRight}");
        try
        {
            _titleBarCaptureContent.Children.Add(probe);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);

            // 1) 隐藏态:探针是普通 XAML 内容,屏幕上直接看到白色。
            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);
            RequireSmoke(TrySampleScreenAverage(center, out var bare), $"前景探针隐藏态屏幕取样失败: {center}");
            RequireSmoke(bare.R > 0.9 && bare.G > 0.9 && bare.B > 0.9,
                $"隐藏态没有采到探针白块: ({bare.R:0.000},{bare.G:0.000},{bare.B:0.000}) @ {center}"
                + $" probe={ForegroundProbeRect}");

            // 2) 显示态:合成材质盖住探针,中心被压暗;相邻区也分到一份扩散。
            SimulateTitleBarPointerForAcceptance(true, 4);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);
            RequireSmoke(_titleBarMaterial is { IsVisible: true }, "前景探针检查时标题栏合成材质未显示");
            RequireSmoke(!HasTitleBarSwapChainRegion(),
                $"前景探针检查时标题栏背景仍画在主图交换链上: [{string.Join("; ", _photo.BackdropRegions)}]");
            RequireSmoke(TrySampleScreenAverage(center, out var covered), $"前景探针显示态屏幕取样失败: {center}");
            RequireSmoke(TrySampleScreenAverage(adjacent, out var spread), $"前景探针相邻区屏幕取样失败: {adjacent}");
            var darkened = ScreenLuma(bare) - ScreenLuma(covered);
            RequireSmoke(darkened > 0.1,
                $"标题栏合成材质没有压暗探针: bare={ScreenLuma(bare):0.000} covered={ScreenLuma(covered):0.000}");

            // 3) 同一显示态撤掉探针:中心与相邻区的差就只剩白块本身和它的高斯扩散。
            _titleBarCaptureContent.Children.Remove(probe);
            _root.UpdateLayout();
            await Task.Delay(ScreenSampleSettleMs);
            RequireSmoke(TrySampleScreenAverage(center, out var blank), $"无探针显示态屏幕取样失败: {center}");
            RequireSmoke(TrySampleScreenAverage(adjacent, out var bareNeighbour), $"无探针相邻区屏幕取样失败: {adjacent}");
            var centerLift = ScreenLuma(covered) - ScreenLuma(blank);
            var neighbourLift = ScreenLuma(spread) - ScreenLuma(bareNeighbour);
            _probeSummary = $" probe white={ScreenLuma(bare):0.000} covered={ScreenLuma(covered):0.000}"
                + $" without={ScreenLuma(blank):0.000} neighbour={ScreenLuma(spread):0.000}->{ScreenLuma(bareNeighbour):0.000}"
                + $" lift={centerLift:0.000}/{neighbourLift:0.000}";
            RequireSmoke(centerLift > 0.008,
                $"取样树没有取到压在栏底之上的 XAML 前景: 带探针={ScreenLuma(covered):0.000}"
                + $" 无探针={ScreenLuma(blank):0.000} @ {center}");
            RequireSmoke(neighbourLift > 0.004,
                $"白块没有模糊扩散到相邻区: 带探针={ScreenLuma(spread):0.000}"
                + $" 无探针={ScreenLuma(bareNeighbour):0.000} @ {adjacent}");
        }
        finally
        {
            if (_titleBarCaptureContent.Children.Contains(probe))
            {
                _titleBarCaptureContent.Children.Remove(probe);
            }

            _root.UpdateLayout();
            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
        }
    }

    /// <summary>前景探针实测数值(写进汇总行,便于校准阈值)。</summary>
    private string _probeSummary = string.Empty;

    /// <summary>前景探针(白块)在文件栏顶部空白区的位置与大小(DIP):筛选控件上方,含右侧相邻取样窗仍落在文件栏内。</summary>
    private static readonly Rect ForegroundProbeRect = new(70, 5, 30, 29);

    /// <summary>屏幕取样前的合成等待(毫秒):显隐切换与取样树内容变化都要等合成器出一帧。</summary>
    private const int ScreenSampleSettleMs = 180;

    /// <summary>屏幕取样窗口边长(DIP):小块平均,压掉像素量化与亚克力噪点。</summary>
    private const double ScreenSampleSize = 6;

    /// <summary>sRGB 编码值的亮度(0–1)。</summary>
    /// <param name="color">颜色。</param>
    /// <returns>亮度。</returns>
    private static double ScreenLuma((double R, double G, double B) color)
        => (0.3 * color.R) + (0.59 * color.G) + (0.11 * color.B);

    /// <summary>
    /// 窗口客户区内一小块的平均屏幕读数(sRGB 编码值 0–1):合成材质只存在于 XAML 合成树里,
    /// 只有屏幕取样(交换链与合成结果合在一起)才看得到。只读,不改界面。
    /// </summary>
    /// <param name="rect">客户区矩形(DIP)。</param>
    /// <param name="color">平均颜色。</param>
    /// <returns>取样成功时为 true。</returns>
    private bool TrySampleScreenAverage(Rect rect, out (double R, double G, double B) color)
    {
        color = default;
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var origin = new NativePoint();
        if (!ClientToScreen(hwnd, ref origin))
        {
            return false;
        }

        int width = Math.Max(1, (int)Math.Round(rect.Width * scale));
        int height = Math.Max(1, (int)Math.Round(rect.Height * scale));
        var pixels = CaptureScreen(origin.X + (int)Math.Round(rect.X * scale),
            origin.Y + (int)Math.Round(rect.Y * scale), width, height);
        if (pixels is null)
        {
            return false;
        }

        double red = 0, green = 0, blue = 0;
        for (var index = 0; index < pixels.Length; index += 4)
        {
            blue += pixels[index];
            green += pixels[index + 1];
            red += pixels[index + 2];
        }

        var count = pixels.Length / 4.0;
        color = (red / count / 255, green / count / 255, blue / count / 255);
        return true;
    }

    /// <summary>
    /// 生成背板检查用的素材(3600×2400,100% 下铺满视口):两种高饱和度色相的竖条。
    /// 亚克力的亮度层会把明暗结构抹平(这正是它看起来"平"的原因),所以竖条要靠色相区分才能看出模糊;
    /// 取样点在亮橙条的中间,离边界 300 源像素,不受模糊影响。
    /// </summary>
    /// <param name="path">目标文件。</param>
    private static void CreateSaturatedFixture(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(3600, 2400);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        canvas.Clear(new SKColor(0xFF, 0x6A, 0x14));
        paint.Color = new SKColor(0x14, 0xA0, 0x3C);
        for (var x = 900; x < 3600; x += 1200)
        {
            canvas.DrawRect(x, 0, 300, 2400, paint);
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
    }

    /// <summary>窗口图标:icon.ico 随输出就位,并已通过 AppWindow.SetIcon 设到真实窗口(WM_GETICON)。</summary>
    private void CheckWindowIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.ico");
        RequireSmoke(File.Exists(iconPath), $"输出目录缺少窗口图标文件: {iconPath}");
        foreach (string filename in new[]
                 {
                     "FluentSystemIcons-Regular.ttf", "FluentSystemIcons-Filled.ttf", "FluentSystemIcons-LICENSE.txt",
                 })
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", filename);
            RequireSmoke(File.Exists(path), $"输出目录缺少随包图标资产: {path}");
        }
        RequireSmoke(_windowIconApplied, "窗口图标未在激活后设置");

        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        RequireSmoke(hwnd != IntPtr.Zero, "无法取得主窗口句柄");
        var big = SendMessage(hwnd, WmGetIcon, (IntPtr)IconBig, IntPtr.Zero);
        var small = SendMessage(hwnd, WmGetIcon, (IntPtr)IconSmall, IntPtr.Zero);
        RequireSmoke(big != IntPtr.Zero && small != IntPtr.Zero,
            $"WM_GETICON 未取到窗口图标(任务栏缩略浮窗会退回系统图标): big={big}, small={small}");
    }

    /// <summary>主图菜单的语义前置图标:八项各有字形,四个勾选项同样带图标,且在真实弹层里渲染出来。</summary>
    /// <param name="checks">报告行收集器(ICON-05 像素核对;为 null 时只做结构核对)。</param>
    /// <returns>检查完成后的任务</returns>
    private async Task CheckContextMenuIconsAsync(List<string>? checks = null)
    {
        var expected = new (string Text, string Glyph)[]
        {
            ("打开文件…", WindowsIcons.DocumentGlyph),
            ("打开文件夹…", WindowsIcons.FolderGlyph),
            ("胶片栏", WindowsIcons.PhotosGlyph),
            ("分析栏", WindowsIcons.AnalysisGridGlyph),
            ("控制栏", WindowsIcons.SliderGlyph),
            ("雾天增强", WindowsIcons.EnhanceGlyph),
            ("工具…", WindowsIcons.ToolsGlyph),
            ("设置…", WindowsIcons.SettingsGlyph),
        };

        foreach (var (text, glyph) in expected)
        {
            MenuFlyoutItem? match = null;
            foreach (var item in _contextMenu.Items)
            {
                // 勾选项(ToggleMenuFlyoutItem)派生自 MenuFlyoutItem,一条判断覆盖两类。
                if (item is MenuFlyoutItem candidate && candidate.Text == text)
                {
                    match = candidate;
                    break;
                }
            }

            RequireSmoke(match != null, $"主图菜单缺少「{text}」");
            RequireSmoke(match!.Icon is FontIcon icon && icon.Glyph == glyph,
                $"菜单项「{text}」的前置图标不符: {(match.Icon as FontIcon)?.Glyph ?? "null"} != {glyph}");
            RequireSmoke(((FontIcon)match.Icon).FontFamily.Source == WindowsIcons.RegularFontFamily,
                $"菜单项「{text}」未使用随包 Fluent Regular 字体");
        }

        // MENU-06：勾选不只靠图标,四个开关项必须仍是 ToggleMenuFlyoutItem(保留系统勾选列)。
        foreach (var toggle in new[] { _thumbnailMenuToggle, _analysisMenuToggle, _controlMenuToggle, _enhanceMenuToggle })
        {
            RequireSmoke(_contextMenu.Items.Contains(toggle), $"开关项「{toggle.Text}」不在菜单里");
            RequireSmoke(toggle.Icon is FontIcon, $"开关项「{toggle.Text}」没有前置图标");
        }

        // 真实弹层里核对图标确实渲染成可见字形,而不只是设了属性。
        _contextMenu.ShowAt(_root);
        try
        {
            // 弹层首帧与随包字体的就绪时间不固定：等到所有语义字形都实际渲染出来，不靠一次固定延时。
            var rendered = new HashSet<string>(StringComparer.Ordinal);
            for (var attempt = 0; attempt < 40 && rendered.Count < expected.Length; attempt++)
            {
                await Task.Delay(50);
                rendered.Clear();
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot))
                {
                    CollectRenderedGlyphs(popup.Child, rendered);
                }
            }

            RequireSmoke(rendered.Count > 0, "右键菜单弹层里没有任何可见图标");
            foreach (var (text, glyph) in expected)
            {
                RequireSmoke(rendered.Contains(glyph), $"菜单项「{text}」的图标没有渲染出来: 字形 {glyph}");
            }

            if (checks != null)
            {
                // ICON-05：原生菜单的图标槽是模板的 16 点 IconRoot(Viewbox)，字号仍是标称 13；
                // 回读真实弹层里这些图标的墨迹边界，确认系统模板没有静默缩图或裁掉边缘。
                await CheckNativeMenuIconHostsAsync(checks);
            }
        }
        finally
        {
            _contextMenu.Hide();
        }
    }

    /// <summary>
    /// 原生菜单图标像素核对：菜单项由系统模板承载（<c>MenuFlyoutItem</c> / <c>ToggleMenuFlyoutItem</c> 的
    /// 16 点 IconRoot），这里按 <c>menu.icon.fontSize</c> 的标称 13 核对槽、墨迹与设计锚点；
    /// 筛选菜单沿用同一模板与同一标称字号，另行核对字号没有漂移。
    /// </summary>
    /// <param name="checks">报告行收集器。</param>
    /// <returns>任务。</returns>
    private async Task CheckNativeMenuIconHostsAsync(List<string> checks)
    {
        var items = new (string Text, string Label, string Glyph)[]
        {
            ("打开文件…", "菜单 " + IconCatalog.MenuOpenFile, WindowsIcons.DocumentGlyph),
            ("胶片栏", "菜单 " + IconCatalog.MenuFilmstrip, WindowsIcons.PhotosGlyph),
            ("设置…", "菜单 " + IconCatalog.MenuSettings, WindowsIcons.SettingsGlyph),
        };

        foreach (var (text, label, glyph) in items)
        {
            var item = _contextMenu.Items.OfType<MenuFlyoutItem>().First(entry => entry.Text == text);
            RequireSmoke(item.Icon is FontIcon { ActualWidth: > 0 },
                $"菜单项「{text}」的图标在真实弹层里没有实现出来");
            var icon = (FontIcon)item.Icon;
            RequireSmoke(Math.Abs(icon.FontSize - DesignTokens.MenuIconFontSize) < 0.01,
                $"菜单项「{text}」字号不是标称 {DesignTokens.MenuIconFontSize:0.#}: {icon.FontSize:0.##}");
            await WindowsIconMetrics.CheckAsync(
                _root,
                new WindowsIconMetrics.IconSample(
                    label,
                    glyph,
                    DesignTokens.MenuIconFontSize,
                    DesignTokens.MenuIconSize,
                    false,
                    $"MenuFlyoutItem「{text}」IconRoot(Viewbox)",
                    icon),
                RequireSmoke,
                checks);
        }

        // 筛选菜单是同一套 MenuFlyoutItem 模板与同一标称字号，只核对字号没有漂移（原生菜单不被替换成自绘）。
        var filterIcons = new[] { _filterBar.SortMenu, _filterBar.RatingMenu }
            .SelectMany(menu => menu.Items.OfType<MenuFlyoutItem>())
            .Select(item => (Item: item, Icon: item.Icon as FontIcon))
            .ToArray();
        RequireSmoke(filterIcons.Length > 0 && filterIcons.All(entry => entry.Icon != null),
            "筛选菜单有分类项没有 Fluent 前置图标");
        foreach (var (item, icon) in filterIcons)
        {
            RequireSmoke(Math.Abs(icon!.FontSize - DesignTokens.MenuIconFontSize) < 0.01,
                $"筛选菜单项「{item.Text}」字号不是标称 {DesignTokens.MenuIconFontSize:0.#}: {icon.FontSize:0.##}");
        }

        checks.Add(
            $"PASS ICON-05 筛选菜单 {filterIcons.Length} 项沿用原生 MenuFlyoutItem 模板（16 点 IconRoot），"
            + $"图标字号统一 {DesignTokens.MenuIconFontSize:0.#} 点");
    }

    /// <summary>收集已渲染成可见字形的 FontIcon 码位。</summary>
    /// <param name="root">子树根。</param>
    /// <param name="glyphs">收集器。</param>
    private static void CollectRenderedGlyphs(DependencyObject? root, HashSet<string> glyphs)
    {
        if (root == null)
        {
            return;
        }

        if (root is FontIcon { Glyph.Length: > 0 } icon
            && icon.Visibility == Visibility.Visible
            && icon.ActualWidth > 0
            && icon.ActualHeight > 0)
        {
            glyphs.Add(icon.Glyph);
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            CollectRenderedGlyphs(VisualTreeHelper.GetChild(root, index), glyphs);
        }
    }

    /// <summary>控制栏提示与读屏名称同源,且为 <c>名称（主 / 次）</c> 格式(TOOLBAR-04)。</summary>
    private void CheckCommandTooltips()
    {
        var described = _controlBar.DescribeCommandButtons();
        RequireSmoke(described.Count > 0, "控制栏没有已生成的命令按钮,无法核对提示格式");
        var items = _main.ControlVM.EnabledControls;
        foreach (var (command, tooltip, automationName) in described)
        {
            var item = items.FirstOrDefault(candidate => candidate.Command == command);
            RequireSmoke(item != null, $"控制栏按钮「{command}」不在当前命令集合里");
            var expected = CommandTooltipText.Format(
                item!.Name,
                item.PrimaryHotkey != null ? WindowsInput.FormatGesture(item.PrimaryHotkey) : null,
                item.SecondaryHotkey != null ? WindowsInput.FormatGesture(item.SecondaryHotkey) : null);
            RequireSmoke(tooltip == expected, $"按钮「{item.Name}」提示格式不符: {tooltip} != {expected}");
            RequireSmoke(automationName == expected, $"按钮「{item.Name}」读屏名称与提示不同源: {automationName}");
            RequireSmoke(!tooltip.Contains(" · ", StringComparison.Ordinal) && !tooltip.Contains(Strings.Settings.HotkeyUnset, StringComparison.Ordinal),
                $"按钮「{item.Name}」提示仍是旧格式: {tooltip}");
        }

        RequireSmoke(described.Any(entry => entry.Tooltip.Contains('（', StringComparison.Ordinal)),
            "没有任何带绑定的提示,提示格式未被实际验证");

        // 共享格式契约:空槽省略、主次相同只出现一次、都为空只输出名称。
        RequireSmoke(CommandTooltipText.Format("下一张", "→", null) == "下一张（→）", "空次槽未省略");
        RequireSmoke(CommandTooltipText.Format("下一张", "→", "→") == "下一张（→）", "主次相同未去重");
        RequireSmoke(CommandTooltipText.Format("下一张", null, null) == "下一张", "双空槽仍拼了括号");
    }

    /// <summary>窗口图标查询消息(Win32)。</summary>
    private const int WmGetIcon = 0x007F;

    /// <summary>WM_GETICON 的小图标槽。</summary>
    private const int IconSmall = 0;

    /// <summary>WM_GETICON 的大图标槽。</summary>
    private const int IconBig = 1;

    /// <summary>发送窗口消息(Win32)。</summary>
    /// <param name="hWnd">窗口句柄。</param>
    /// <param name="msg">消息号。</param>
    /// <param name="wParam">消息参数。</param>
    /// <param name="lParam">消息参数。</param>
    /// <returns>消息返回值。</returns>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>八方向 EXIF 素材与控制栏 EXIF 取值:方向进入渲染链路,EXIF 块不显示 "--"(IMAGE-01/FILM-05)。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunExifOrientationChecksAsync(List<string> checks)
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "orientations");
        await Task.Run(() => CreateExifFixtures(folder));

        for (var orientation = 1; orientation <= 8; orientation++)
        {
            var path = Path.Combine(folder, $"orientation-{orientation}.jpg");
            await OpenPathsAsync(new[] { path });
            await WaitForSmokeAsync(() => _session.Image != null && _main.CurrentFile != null, $"方向 {orientation} 解码");
            await WaitForSmokeAsync(() => _main.CurrentFile!.ExifData != null, $"方向 {orientation} EXIF 读取");
            await Task.Delay(120);

            RequireSmoke(_session.Image!.Orientation == orientation, $"方向 {orientation} 未进入解码产物(实际 {_session.Image.Orientation})");
            RequireSmoke(_session.Image.SourceWidth == 400 && _session.Image.SourceHeight == 300, $"方向 {orientation} 源尺寸错误");
            var size = _photo.NavigationSize;
            RequireSmoke(Math.Abs(Math.Max(size.Width, size.Height) - DesignTokens.NavLongEdge) < 0.51,
                $"方向 {orientation} 导航图长边错误: {size.Width}x{size.Height}");
            RequireSmoke(orientation >= 5 ? size.Height > size.Width : size.Width > size.Height,
                $"方向 {orientation} 导航图比例未按显示朝向: {size.Width}x{size.Height}");

            _photo.FitToView();
            _photo.ZoomBy(1.6);
            await Task.Delay(120);
            RequireSmoke(_navigator.Visibility == Visibility.Visible, $"方向 {orientation} 导航图未显示");
            var pixels = _navigator.PixelSize;
            RequireSmoke(orientation >= 5 ? pixels.Height > pixels.Width : pixels.Width > pixels.Height,
                $"方向 {orientation} 导航图缩略图未按显示朝向渲染: {pixels.Width}x{pixels.Height}");
            CheckNavigatorQuadrants(orientation);
            CheckMainViewQuadrants(orientation);
            if (orientation == 6)
            {
                CheckDisplayCropOrientation();
                await CheckEnhancedOrientationAsync();
            }

            if (orientation == 1)
            {
                var values = _main.ControlVM.EnabledExifItems;
                RequireSmoke(values.Any(item => item.DisplayValue.Contains("2.8")), "EXIF 光圈未显示: " + DescribeExif(values));
                RequireSmoke(values.Any(item => item.DisplayValue.Contains("1/250")), "EXIF 快门未显示: " + DescribeExif(values));
                RequireSmoke(values.Any(item => item.DisplayValue.Contains("400")), "EXIF ISO 未显示: " + DescribeExif(values));
                RequireSmoke(values.Any(item => item.DisplayValue.Contains("75")), "EXIF 等效焦距未显示: " + DescribeExif(values));
            }

            _photo.FitToView();
        }

        await CheckLargeNavigatorFillAsync(checks);

        checks.Add("PASS EXIF/orientation fixtures: 1..8 orientation verified on the GPU surface and the navigator (4-corner readback); orientation-6 DisplayCrop preview quadrant; orientation-6 enhanced frame keeps GPU orientation; EXIF block shows f/2.8, 1/250, ISO 400, 75mm");
    }

    /// <summary>
    /// 导航图 8 位大图回归:1200×800、EXIF 6 的缩略图必须铺满整个目标(四边无黑带、四角按显示朝向着色),
    /// 覆盖预滤波目标按源朝向换算、方向矩阵按原始源图尺寸的绘制口径。
    /// </summary>
    /// <param name="checks">验收结果收集器</param>
    private async Task CheckLargeNavigatorFillAsync(List<string> checks)
    {
        var path = Path.Combine(SmokeOutputDirectory, "fixtures", "orientations", "orientation-6-large.jpg");
        await OpenPathsAsync(new[] { path });
        await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "orientation-6-large.jpg"
            && _session.Image is { SourceWidth: 1200, SourceHeight: 800, Orientation: 6 }, "大图方向 6 解码");
        await Task.Delay(120);

        _photo.FitToView();
        _photo.ZoomBy(1.6);
        await Task.Delay(120);
        RequireSmoke(_navigator.Visibility == Visibility.Visible, "大图方向 6 导航图未显示");
        var pixels = _navigator.ReadThumbnailPixels()
            ?? throw new InvalidOperationException("大图方向 6 导航图无像素");
        var width = _navigator.ThumbnailPixelWidth;
        var height = pixels.Length / 4 / Math.Max(1, width);
        RequireSmoke(height > width, $"大图方向 6 导航图缩略图未按显示朝向渲染: {width}x{height}");

        var darkest = 255;
        for (var x = 0; x < width; x++)
        {
            var top = x * 4;
            darkest = Math.Min(darkest, Math.Max(pixels[top + 2], Math.Max(pixels[top + 1], pixels[top])));
            var bottom = (((height - 1) * width) + x) * 4;
            darkest = Math.Min(darkest,
                Math.Max(pixels[bottom + 2], Math.Max(pixels[bottom + 1], pixels[bottom])));
        }

        for (var y = 0; y < height; y++)
        {
            var left = y * width * 4;
            darkest = Math.Min(darkest,
                Math.Max(pixels[left + 2], Math.Max(pixels[left + 1], pixels[left])));
            var right = ((y * width) + width - 1) * 4;
            darkest = Math.Min(darkest,
                Math.Max(pixels[right + 2], Math.Max(pixels[right + 1], pixels[right])));
        }

        // 0.5px 取整造成的半覆盖仍属内容色;真正的黑带会明显低于该阈值。
        RequireSmoke(darkest >= 32, $"大图方向 6 导航图出现黑带(四边最暗 {darkest})");

        // 缩略图已应用显示器输出转换,颜色分类按当前设备映射比对。
        string[] expected = ["蓝", "红", "黄", "绿"];
        (int X, int Y)[] corners = [(1, 1), (width - 2, 1), (1, height - 2), (width - 2, height - 2)];
        var cornerColors = new string[corners.Length];
        for (var index = 0; index < corners.Length; index++)
        {
            var offset = ((corners[index].Y * width) + corners[index].X) * 4;
            cornerColors[index] = ClassifyManagedColor(
                pixels[offset + 2] / 255f, pixels[offset + 1] / 255f, pixels[offset] / 255f, false);
        }

        for (var index = 0; index < corners.Length; index++)
        {
            RequireSmoke(cornerColors[index] == expected[index],
                $"大图方向 6 导航图第 {index + 1} 角应为{expected[index]},实际{cornerColors[index]}"
                + $"(size={width}x{height})");
        }

        checks.Add($"PASS navigator large image: 1200x800 EXIF 6 at {width}x{height}px fills all four edges (darkest {darkest}) with display-oriented corners");
        _photo.FitToView();
    }

    /// <summary>
    /// 方向 6 上开启增强:验证 <see cref="PhotoLoadSession"/> 的增强图保留容器方向/源尺寸,
    /// 上屏仍按显示朝向呈现(旧 ImageEnhancer 丢元数据时会在此回归)。
    /// </summary>
    private async Task CheckEnhancedOrientationAsync()
    {
        Execute("ToggleEnhance");
        await WaitForSmokeAsync(() => _session.EnhancedDisplay && _photo.HasImage, "方向 6 增强预览上屏", 60);
        CheckMainViewQuadrants(6);
        Execute("ToggleEnhance");
        await WaitForSmokeAsync(() => !_session.IsEnhanced && !_session.EnhancedDisplay, "方向 6 退出增强预览", 30);
        _photo.FitToView();
    }

    /// <summary>把控制栏 EXIF 项拼成诊断文本。</summary>
    /// <param name="values">EXIF 显示项</param>
    private static string DescribeExif(IReadOnlyList<PhotoViewer.ViewModels.Main.ExifDisplayEntry> values)
        => string.Join(", ", values.Select(item => item.DisplayName + "=" + item.DisplayValue));

    /// <summary>
    /// 核对导航图缩略图四个象限的颜色,验证 EXIF 方向在缩略图上真的按显示朝向摆放
    /// (素材源象限:左上红、右上绿、左下蓝、左下黄)。
    /// </summary>
    /// <param name="orientation">EXIF 方向 1-8</param>
    private void CheckNavigatorQuadrants(int orientation)
    {
        var pixels = _navigator.ReadThumbnailPixels() ?? throw new InvalidOperationException($"方向 {orientation} 导航图无像素");
        var width = _navigator.ThumbnailPixelWidth;
        var height = pixels.Length / 4 / Math.Max(1, width);
        string[] expected = orientation switch
        {
            1 => ["红", "绿", "蓝", "黄"],
            2 => ["绿", "红", "黄", "蓝"],
            3 => ["黄", "蓝", "绿", "红"],
            4 => ["蓝", "黄", "红", "绿"],
            5 => ["红", "蓝", "绿", "黄"],
            6 => ["蓝", "红", "黄", "绿"],
            7 => ["黄", "绿", "蓝", "红"],
            8 => ["绿", "黄", "红", "蓝"],
            _ => throw new ArgumentOutOfRangeException(nameof(orientation)),
        };
        (double X, double Y)[] points = [(0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75)];
        for (var index = 0; index < points.Length; index++)
        {
            var x = Math.Clamp((int)(points[index].X * width), 0, width - 1);
            var y = Math.Clamp((int)(points[index].Y * height), 0, height - 1);
            var offset = ((y * width) + x) * 4;
            var actual = ClassifyManagedColor(pixels[offset + 2] / 255f, pixels[offset + 1] / 255f, pixels[offset] / 255f, false);
            RequireSmoke(actual == expected[index],
                $"方向 {orientation} 导航图第 {index + 1} 象限应为{expected[index]}，实际{actual}");
        }
    }

    /// <summary>把像素归类为四象限标记色(容忍 JPEG 压缩与色彩转换误差)。</summary>
    /// <param name="r">红通道</param>
    /// <param name="g">绿通道</param>
    /// <param name="b">蓝通道</param>
    /// <returns>红/绿/蓝/黄之一</returns>
    private static string ClassifyColor(byte r, byte g, byte b)
    {
        if (r > 110 && g > 110) return "黄";
        if (r > 110) return "红";
        if (g > 110) return "绿";
        return "蓝";
    }

    /// <summary>
    /// 核对主图交换链上四个象限的实际颜色(线性 RGBA16F 回读),验证 EXIF 方向在顶点着色器里真的按显示朝向生效。
    /// </summary>
    /// <param name="orientation">EXIF 方向 1-8</param>
    private void CheckMainViewQuadrants(int orientation)
    {
        string[] expected = orientation switch
        {
            1 => ["红", "绿", "蓝", "黄"],
            2 => ["绿", "红", "黄", "蓝"],
            3 => ["黄", "蓝", "绿", "红"],
            4 => ["蓝", "黄", "红", "绿"],
            5 => ["红", "蓝", "绿", "黄"],
            6 => ["蓝", "红", "黄", "绿"],
            7 => ["黄", "绿", "蓝", "红"],
            8 => ["绿", "黄", "红", "蓝"],
            _ => throw new ArgumentOutOfRangeException(nameof(orientation)),
        };
        (double U, double V)[] points = [(0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75)];
        for (var index = 0; index < points.Length; index++)
        {
            _photo.FitToView();
            RequireSmoke(_photo.TryReadDisplayPixel(points[index].U, points[index].V, out var color),
                $"方向 {orientation} 主图第 {index + 1} 象限取样失败");
            var actual = ClassifyManagedColor(color.R, color.G, color.B, true);
            RequireSmoke(actual == expected[index],
                $"方向 {orientation} 主图第 {index + 1} 象限应为{expected[index]}，实际{actual}(r={color.R:0.00} g={color.G:0.00} b={color.B:0.00})");
        }
    }

    /// <summary>
    /// 核对分析栏细节预览使用的共享 <see cref="DisplayCrop"/>:方向 6 的显示左上象限应是源图左下(蓝)。
    /// 这条只验证裁剪坐标系,不依赖分析栏 UI;预览瓦片与实际渲染共用同一入口。
    /// </summary>
    private void CheckDisplayCropOrientation()
    {
        var source = _session.Image!;
        using var crop = DisplayCrop.CropSquare(source, source.Orientation, 0.25, 0.25, 120);
        RequireSmoke(crop != null, "方向 6 的 DisplayCrop 裁剪失败");
        int x = crop!.Width / 2, y = crop.Height / 2;
        int offset = ((y * crop.Width) + x) * 4;
        var actual = ClassifyColor(crop.Pixels[offset + 2], crop.Pixels[offset + 1], crop.Pixels[offset]);
        RequireSmoke(actual == "蓝", $"方向 6 的细节预览裁剪象限应为蓝，实际{actual}");
    }

    /// <summary>生成八个方向的 JPEG(带方向/光圈/快门/ISO/焦距的最小 EXIF APP1),另加一张方向 6 的大图。</summary>
    /// <param name="folder">目标文件夹</param>
    private static void CreateExifFixtures(string folder)
    {
        Directory.CreateDirectory(folder);
        for (var orientation = 1; orientation <= 8; orientation++)
        {
            CreateExifFixture(Path.Combine(folder, $"orientation-{orientation}.jpg"), orientation);
        }

        // 导航图 8 位大图回归:1200×800 方向 6 覆盖源/显示宽高互换与级联预滤波路径。
        CreateExifFixture(Path.Combine(folder, "orientation-6-large.jpg"), 6, 1200, 800);
    }

    /// <summary>写出一张四象限标记照片并拼上最小 EXIF APP1 段(便于肉眼核对朝向)。</summary>
    /// <param name="path">目标路径</param>
    /// <param name="orientation">EXIF 方向(1-8)</param>
    /// <param name="width">像素宽</param>
    /// <param name="height">像素高</param>
    internal static void CreateExifFixture(string path, int orientation, int width = 400, int height = 300)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            var halfWidth = width / 2;
            var halfHeight = height / 2;
            using var paint = new SKPaint();
            paint.Color = SKColors.Red;
            canvas.DrawRect(0, 0, halfWidth, halfHeight, paint);
            paint.Color = SKColors.Lime;
            canvas.DrawRect(halfWidth, 0, width - halfWidth, halfHeight, paint);
            paint.Color = SKColors.Blue;
            canvas.DrawRect(0, halfHeight, halfWidth, height - halfHeight, paint);
            paint.Color = SKColors.Yellow;
            canvas.DrawRect(halfWidth, halfHeight, width - halfWidth, height - halfHeight, paint);
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 92);
        var jpeg = encoded.ToArray();
        using var stream = File.Create(path);
        stream.Write(jpeg, 0, 2);
        stream.Write(BuildExifApp1(orientation));
        stream.Write(jpeg, 2, jpeg.Length - 2);
    }

    /// <summary>写出带 Sony 对焦数据的四象限照片,使分析栏同时出现「对焦点」与「中心」两枚细节预览。</summary>
    private static void CreateSonyFocusFixture(string path, int focusX, int focusY)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(400, 300);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint();
            paint.Color = SKColors.Red;
            canvas.DrawRect(0, 0, 200, 150, paint);
            paint.Color = SKColors.Lime;
            canvas.DrawRect(200, 0, 200, 150, paint);
            paint.Color = SKColors.Blue;
            canvas.DrawRect(0, 150, 200, 150, paint);
            paint.Color = SKColors.Yellow;
            canvas.DrawRect(200, 150, 200, 150, paint);
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 92);
        var jpeg = encoded.ToArray();
        using var stream = File.Create(path);
        stream.Write(jpeg, 0, 2);
        stream.Write(BuildSonyFocusApp1(400, 300, focusX, focusY, 80, 60));
        stream.Write(jpeg, 2, jpeg.Length - 2);
    }

    /// <summary>构造带 Sony Type1 MakerNote 的最小 EXIF APP1(0x2027 对焦位置 / 0x2037 对焦框)。</summary>
    private static byte[] BuildSonyFocusApp1(
        int width, int height, int focusX, int focusY, int frameWidth, int frameHeight)
    {
        using var tiff = new MemoryStream();
        using (var writer = new BinaryWriter(tiff, Encoding.ASCII, true))
        {
            writer.Write((byte)'I');
            writer.Write((byte)'I');
            writer.Write((ushort)42);
            writer.Write(8u);

            // IFD0: Orientation(SHORT) + ExifIFDPointer(LONG → 38)
            writer.Write((ushort)2);
            writer.Write((ushort)0x0112);
            writer.Write((ushort)3);
            writer.Write(1u);
            writer.Write((ushort)1);
            writer.Write((ushort)0);
            writer.Write((ushort)0x8769);
            writer.Write((ushort)4);
            writer.Write(1u);
            writer.Write(38u);
            writer.Write(0u);

            // ExifIFD: MakerNote(UNDEFINED → 56)
            writer.Write((ushort)1);
            writer.Write((ushort)0x927C);
            writer.Write((ushort)7);
            writer.Write(56u);
            writer.Write(56u);
            writer.Write(0u);

            // Sony MakerNote(56): 头 12 字节 + IFD(68) + 两个数组(98 / 106)
            writer.Write(Encoding.ASCII.GetBytes("SONY DSC "));
            writer.Write(new byte[3]);
            writer.Write((ushort)2);
            writer.Write((ushort)0x2027);
            writer.Write((ushort)3);
            writer.Write(4u);
            writer.Write(98u);
            writer.Write((ushort)0x2037);
            writer.Write((ushort)3);
            writer.Write(3u);
            writer.Write(106u);
            writer.Write(0u);
            writer.Write((ushort)width);
            writer.Write((ushort)height);
            writer.Write((ushort)focusX);
            writer.Write((ushort)focusY);
            writer.Write((ushort)frameWidth);
            writer.Write((ushort)frameHeight);
            writer.Write((ushort)1);
        }

        var tiffBytes = tiff.ToArray();
        var payload = new byte[6 + tiffBytes.Length];
        Encoding.ASCII.GetBytes("Exif").CopyTo(payload, 0);
        tiffBytes.CopyTo(payload, 6);
        return WrapExifApp1Segment(payload);
    }

    /// <summary>
    /// 把 Exif 载荷包成 APP1 段(<c>FF E1</c> + 长度 + 载荷)。缺了段头,JPEG 里紧随 SOI 的 TIFF 头
    /// 会被解码器当成图像数据,整张图无法打开。
    /// </summary>
    /// <param name="payload">"Exif\0\0" 起的载荷</param>
    /// <returns>完整 APP1 段</returns>
    private static byte[] WrapExifApp1Segment(byte[] payload)
    {
        using var segment = new MemoryStream();
        segment.WriteByte(0xFF);
        segment.WriteByte(0xE1);
        var length = payload.Length + 2;
        segment.WriteByte((byte)(length >> 8));
        segment.WriteByte((byte)(length & 0xFF));
        segment.Write(payload, 0, payload.Length);
        return segment.ToArray();
    }

    /// <summary>
    /// 构造最小 EXIF APP1:IFD0(Orientation + ExifIFD 指针)+ ExifIFD(FNumber/ExposureTime/ISO/FocalLength/35mm 等效焦距)。
    /// 所有偏移相对 TIFF 头,数值按小端写。
    /// </summary>
    /// <param name="orientation">EXIF 方向 1-8</param>
    private static byte[] BuildExifApp1(int orientation)
    {
        using var tiff = new MemoryStream();
        using (var writer = new BinaryWriter(tiff, System.Text.Encoding.ASCII, true))
        {
            writer.Write((byte)'I');
            writer.Write((byte)'I');
            writer.Write((ushort)42);
            writer.Write(8u);

            // IFD0: Orientation(SHORT) + ExifIFDPointer(LONG → 38)
            writer.Write((ushort)2);
            writer.Write((ushort)0x0112);
            writer.Write((ushort)3);
            writer.Write(1u);
            writer.Write((ushort)orientation);
            writer.Write((ushort)0);
            writer.Write((ushort)0x8769);
            writer.Write((ushort)4);
            writer.Write(1u);
            writer.Write(38u);
            writer.Write(0u);

            // ExifIFD: 5 项(rational 数据在 104 起)
            writer.Write((ushort)5);
            writer.Write((ushort)0x829D);
            writer.Write((ushort)5);
            writer.Write(1u);
            writer.Write(104u);
            writer.Write((ushort)0x829A);
            writer.Write((ushort)5);
            writer.Write(1u);
            writer.Write(112u);
            writer.Write((ushort)0x8827);
            writer.Write((ushort)3);
            writer.Write(1u);
            writer.Write((ushort)400);
            writer.Write((ushort)0);
            writer.Write((ushort)0x920A);
            writer.Write((ushort)5);
            writer.Write(1u);
            writer.Write(120u);
            writer.Write((ushort)0xA405);
            writer.Write((ushort)3);
            writer.Write(1u);
            writer.Write((ushort)75);
            writer.Write((ushort)0);
            writer.Write(0u);

            writer.Write(28u);
            writer.Write(10u);
            writer.Write(1u);
            writer.Write(250u);
            writer.Write(50u);
            writer.Write(1u);
        }

        var tiffBytes = tiff.ToArray();
        var payload = new byte[6 + tiffBytes.Length];
        payload[0] = (byte)'E';
        payload[1] = (byte)'x';
        payload[2] = (byte)'i';
        payload[3] = (byte)'f';
        payload[4] = 0;
        payload[5] = 0;
        Array.Copy(tiffBytes, 0, payload, 6, tiffBytes.Length);
        return WrapExifApp1Segment(payload);
    }

    /// <summary>导航图(缩放指示器):只显示在非适应态,白框在缩略图内,百分比与物理缩放同口径。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunNavigatorChecksAsync(List<string> checks)
    {
        _main.Settings.LayoutMode = LayoutMode.Row;
        // 较高视口确保两个方向都有可拖动范围。
        AppWindow.Resize(new SizeInt32((int)Math.Round(DesignTokens.ShellWindowDefaultWidth * _root.XamlRoot.RasterizationScale),
            (int)Math.Round(950 * _root.XamlRoot.RasterizationScale)));
        await Task.Delay(200);
        _root.UpdateLayout();
        _photo.FitToView();
        await Task.Delay(120);
        RequireSmoke(_navigator.Visibility == Visibility.Collapsed, "适应态不应显示导航图");

        _photo.ZoomBy(1.6);
        await Task.Delay(120);
        var scale = _root.XamlRoot.RasterizationScale;
        var size = _photo.NavigationSize;
        RequireSmoke(_navigator.Visibility == Visibility.Visible, "非适应态没有显示导航图");
        RequireSmoke(_navigator.Source != null && ReferenceEquals(_navigator.Source, _session.Image), "导航图缩略图未取自当前会话帧");
        RequireSmoke(Math.Abs(_navigator.PixelSize.Width - Math.Round(size.Width * scale)) <= 1
            && Math.Abs(_navigator.PixelSize.Height - Math.Round(size.Height * scale)) <= 1,
            $"导航图像素尺寸错误: {_navigator.PixelSize} vs {size.Width}x{size.Height}@{scale}");
        RequireSmoke(_navigator.HasRimHighlight, "导航图未启用液态玻璃边缘高光");
        RequireSmoke(_navigator.HighlightPixelSize == _navigator.PixelSize,
            $"导航图边缘高光像素尺寸未与缩略图对齐: {_navigator.HighlightPixelSize} vs {_navigator.PixelSize}");
        var percentage = $"{_photo.PhysicalScale * 100:0.##}%";
        RequireSmoke(_navigator.PercentageText == percentage, $"导航图百分比错误: {_navigator.PercentageText} vs {percentage}");

        var frame = _navigator.FrameBounds;
        RequireSmoke(frame.Width > 0 && frame.Height > 0, "导航图可见框尺寸为零");
        RequireSmoke(frame.X >= -0.5 && frame.Y >= -0.5
            && frame.X + frame.Width <= size.Width + 0.5 && frame.Y + frame.Height <= size.Height + 0.5,
            $"导航图可见框越界: {frame} vs {size.Width}x{size.Height}");
        var navViewport = _photo.NavigationViewport;
        var visual = NavigationIndicatorGeometry.ComputeVisualViewportRect(
            navViewport.X, navViewport.Y, navViewport.Width, navViewport.Height,
            size.Width, size.Height, NavigationIndicatorGeometry.Wide.FrameMinExtent);
        RequireSmoke(Math.Abs(frame.X - visual.X) <= 0.51 && Math.Abs(frame.Y - visual.Y) <= 0.51
            && Math.Abs(frame.Width - visual.Width) <= 0.51 && Math.Abs(frame.Height - visual.Height) <= 0.51,
            $"导航图可见框未取共享视觉框几何: {frame} vs {visual}");
        var radii = NavigationIndicatorGeometry.ComputeConcentricCornerRadii(
            visual, size.Width, size.Height,
            NavigationIndicatorGeometry.Wide.CornerRadius,
            NavigationIndicatorGeometry.Wide.FrameMinCornerRadius);
        var corners = _navigator.FrameCornerRadius;
        RequireSmoke(Math.Abs(corners.TopLeft - radii.TopLeft) <= 0.01
            && Math.Abs(corners.TopRight - radii.TopRight) <= 0.01
            && Math.Abs(corners.BottomRight - radii.BottomRight) <= 0.01
            && Math.Abs(corners.BottomLeft - radii.BottomLeft) <= 0.01,
            $"导航图白框未使用容器同心四角圆角: {corners} vs {radii}");

        // IMAGE-06：白框拖动定位——框内按下并拖动后，视口中心朝目标归一化点移动。
        var beforeCenter = _photo.ViewCenter;
        RequireSmoke(_navigator.PressAt(frame.X + frame.Width / 2, frame.Y + frame.Height / 2), "导航图白框按下未开始拖动");
        _navigator.DragTo(Math.Max(1, frame.X + frame.Width / 2 - size.Width * 0.18),
            Math.Max(1, frame.Y + frame.Height / 2 - size.Height * 0.18));
        _navigator.Release();
        await Task.Delay(150);
        var afterCenter = _photo.ViewCenter;
        RequireSmoke(!_navigator.IsDragging, "导航图拖动未结束");
        RequireSmoke(afterCenter.U < beforeCenter.U - 0.05 && afterCenter.V < beforeCenter.V - 0.05,
            $"导航图拖动未移动视口中心: {beforeCenter} → {afterCenter}");
        RequireSmoke(_navigator.FrameBounds.X < frame.X - 0.5 && _navigator.FrameBounds.Y < frame.Y - 0.5,
            "导航图白框未跟随拖动");

        _photo.ZoomBy(0.5);
        await Task.Delay(120);
        var smaller = $"{_photo.PhysicalScale * 100:0.##}%";
        RequireSmoke(_navigator.PercentageText == smaller && smaller != percentage, "缩放后导航图百分比未刷新");
        var smallerFrame = _navigator.FrameBounds;
        RequireSmoke(smallerFrame.Width > frame.Width && smallerFrame.Height > frame.Height, "缩小后可见框没有变大");

        _photo.FitToView();
        await Task.Delay(120);
        RequireSmoke(_navigator.Visibility == Visibility.Collapsed, "回到适应态后导航图未收起");
        RequireSmoke(!_navigator.HasRimHighlight, "回到适应态后导航图边缘高光未收起");

        _main.Settings.ShowZoomIndicator = false;
        _photo.ZoomBy(1.6);
        await Task.Delay(120);
        RequireSmoke(_navigator.Visibility == Visibility.Collapsed, "关闭缩放指示器设置后仍显示导航图");
        _main.Settings.ShowZoomIndicator = true;
        _photo.FitToView();
        await Task.Delay(120);
        checks.Add("PASS navigator: fit hides; zoom shows 150-long-edge thumbnail with glass rim highlight, in-bounds frame, live percentage; white frame drags the viewport center; setting respected");
    }

    /// <summary>胶片条用户接管与减少动态效果(FILM-03):动画中接管即停,减少动态效果直接到终点。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunFilmstripTakeoverChecksAsync(List<string> checks)
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "filmstrip");
        await Task.Run(() => CreateFilmstripFixtures(folder, 12));
        _main.Settings.LayoutMode = LayoutMode.Col;
        await OpenFolderForSmokeAsync(folder);
        await WaitForSmokeAsync(() => _main.FileVM.ThumbnailList.FilteredFiles.Count == 12, "胶片条测试文件夹");
        await Task.Delay(200);
        _root.UpdateLayout();

        var files = _main.FileVM.ThumbnailList.FilteredFiles;
        _main.FileVM.ThumbnailList.SelectImageCommand(files[^1]);
        await Task.Delay(120);
        _main.FileVM.ThumbnailList.ScrollToCurrent();
        // 动画的启动、推进与收尾都靠消息泵调度:机器繁忙时固定延时既可能等不到启动,也可能误判收尾。
        // 这里一律按可观察状态等待(超时仍然失败),不把调度延迟算成产品缺陷。
        await WaitForSmokeAsync(() => _filmstrip.IsLocateAnimating, "显式定位请求没有启动动画", 5);

        _filmstrip.CancelLocate();
        RequireSmoke(!_filmstrip.IsLocateAnimating, "用户接管后动画仍在播放");
        var offset = _filmstrip.MainAxisOffset;
        await Task.Delay(420);
        RequireSmoke(Math.Abs(_filmstrip.MainAxisOffset - offset) < 1, "用户接管后位置仍在推进");

        // 第二次定位跑到终点,作为"减少动态效果"的直接到终点基准;动画必须真的收尾(停止且偏移保持稳定),
        // 否则重负载下残留的动画会被误判成"减少动态效果下仍启动了动画"。
        _main.FileVM.ThumbnailList.ScrollToCurrent();
        await WaitForIdleLocateAsync("定位动画收尾");
        var animatedEnd = _filmstrip.MainAxisOffset;

        WindowsFilmstripView.ReduceMotionOverrideForAcceptance = true;
        try
        {
            _main.FileVM.ThumbnailList.ScrollToCurrent();
            RequireSmoke(!_filmstrip.IsLocateAnimating, "减少动态效果下仍启动了动画");
            // 直接到终点是无动画的一次 ChangeView,落到偏移上仍要等下一轮布局;按状态等待而不是定时等待。
            await WaitForSmokeAsync(() => !_filmstrip.IsLocateAnimating && Math.Abs(_filmstrip.MainAxisOffset - animatedEnd) < 1.5,
                $"减少动态效果未直接到终点: immediate={_filmstrip.MainAxisOffset} animated={animatedEnd}", 5);
            checks.Add("PASS filmstrip FILM-03: user takeover stops animation; reduce-motion jumps to the same endpoint");
        }
        finally
        {
            WindowsFilmstripView.ReduceMotionOverrideForAcceptance = null;
        }

        // FILM-01:外部打开非首张必须定位到目标,不能停在列表头部
        await OpenPathsAsync(new[] { Path.Combine(folder, "frame-10.jpg") });
        await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "frame-10.jpg"
            && _main.FileVM.ThumbnailList.FilteredFiles.Count == 12, "外部打开非首张");
        await Task.Delay(900);
        RequireSmoke(_filmstrip.MainAxisOffset > 100, $"外部打开非首张未定位到目标: offset={_filmstrip.MainAxisOffset}");
        checks.Add("PASS FILM-01/03: external open of a non-first photo locates to target; user takeover keeps the list put");

        // FILM-05:筛选结果为空时胶片条留空,不显示任何占位文字。
        // 可见性判定按"用户看得见"走;元素树里也不该残留上一批卡片 —— 虚拟化容器换数据源时不清卡片
        // 会越积越多,每张还握着缩略图位图与文件属性订阅。
        _main.FileVM.FilterBar.SelectedRatingFilter = "Eq5";
        await WaitForSmokeAsync(() => _main.FileVM.ThumbnailList.FilteredFiles.Count == 0, "五星筛选空列表");
        await Task.Delay(150);
        _root.UpdateLayout();
        string expectedEmptyCount = Strings.Format.PhotoCount(0);
        RequireSmoke(_filterBar.FilteredCountText == expectedEmptyCount && _filterBar.RatingLabel == "五星",
            $"空结果筛选没有同步显示 {expectedEmptyCount}: {_filterBar.RatingLabel}/{_filterBar.FilteredCountText}");
        RequireSmoke(_filmstrip.VisibleViewport.ActualWidth > 1 && _filmstrip.VisibleViewport.ActualHeight > 1,
            "空列表断言时胶片条视口无效");
        var visibleText = DescribeTextBlocks(_filmstrip, _filmstrip.VisibleViewport, out var visibleCount);
        var allText = DescribeTextBlocks(_filmstrip, null, out var realizedCount);
        RequireSmoke(visibleCount == 0 && realizedCount == 0,
            $"空胶片条仍显示卡片或占位文字: visible={visibleCount} realized={realizedCount} {visibleText}{allText}");
        checks.Add("PASS FILM-05: empty filter result leaves the filmstrip blank, no cards left in the tree");
        _main.FileVM.FilterBar.SelectedRatingFilter = "All";
        await WaitForSmokeAsync(() => _main.FileVM.ThumbnailList.FilteredFiles.Count == 12, "恢复全部筛选");
        await Task.Delay(150);

        // FILM-01:用户改变筛选条件后定位当前项,即使列表内容与顺序不变也只按条件变化发一次请求。
        _main.FileVM.ThumbnailList.ScrollToCurrent();
        await WaitForIdleLocateAsync("刷新前定位");
        var beforeRefresh = _filmstrip.MainAxisOffset;
        RequireSmoke(beforeRefresh > 100, $"刷新前未定位到列表中部: offset={beforeRefresh}");
        var listBeforeRefresh = _main.FileVM.ThumbnailList.FilteredFiles;
        _main.FileVM.ThumbnailList.SelectImageCommand(listBeforeRefresh[0]);
        await Task.Delay(80);
        RequireSmoke(Math.Abs(_filmstrip.MainAxisOffset - beforeRefresh) < 2, "点选首张本身触发了定位");
        // "未评分"筛选保留全部 12 张(素材均无星级),定位由条件变化而非列表差异触发。
        _main.FileVM.FilterBar.SelectedRatingFilter = "None";
        await WaitForSmokeAsync(() => !ReferenceEquals(_main.FileVM.ThumbnailList.FilteredFiles, listBeforeRefresh)
            && _main.FileVM.ThumbnailList.FilteredFiles.Count == 12, "同内容筛选刷新");
        await WaitForSmokeAsync(() => _filmstrip.MainAxisOffset < 2,
            $"筛选后未定位当前首项: before={beforeRefresh} after={_filmstrip.MainAxisOffset}", 5);
        checks.Add("PASS FILM-01: changing the rating filter centers the current card even when list content is unchanged");
        _main.FileVM.FilterBar.SelectedRatingFilter = "All";
        await WaitForSmokeAsync(() => _main.FileVM.ThumbnailList.FilteredFiles.Count == 12, "恢复全部筛选(第二次)");
        await Task.Delay(150);

        _main.Settings.LayoutMode = LayoutMode.Row;
        await Task.Delay(150);
    }

    /// <summary>
    /// 把胶片条元素树里的文本块拼成诊断文本,并统计其中"用户看得见"的数量(FILM-05)。
    /// 可见 = 元素自身到视口之间各层都可见、不透明、有实际尺寸,且与滚动视口相交。
    /// 虚拟化列表允许保留已回收但从未排列、或被裁到视口外的卡片;它们不是可见内容,
    /// 只有真正贴着列表区显示出来的文字才违反"列表区留空"。
    /// </summary>
    /// <param name="root">起始元素(胶片条)</param>
    /// <param name="viewport">滚动视口;<c>null</c> 表示不做可见性过滤,只列出内容</param>
    /// <param name="visibleCount">可见文本块数量</param>
    /// <returns>以竖线分隔的文本块内容</returns>
    private static string DescribeTextBlocks(DependencyObject root, FrameworkElement? viewport, out int visibleCount)
    {
        var texts = new List<string>();
        var visible = 0;
        Collect(root);
        visibleCount = visible;
        return string.Join(" | ", texts);

        void Collect(DependencyObject element)
        {
            if (element is TextBlock block)
            {
                var shown = viewport != null && IsVisibleInViewport(block, viewport);
                if (shown)
                {
                    visible++;
                }

                texts.Add("[" + block.Text + ":" + block.Visibility + (shown ? "@visible" : string.Empty) + "]");
            }

            int children = VisualTreeHelper.GetChildrenCount(element);
            for (int index = 0; index < children; index++)
            {
                Collect(VisualTreeHelper.GetChild(element, index));
            }
        }
    }

    /// <summary>元素是否真的显示在滚动视口里:祖先可见性与不透明度成立,且与视口相交。</summary>
    /// <param name="element">待判定元素</param>
    /// <param name="viewport">滚动视口</param>
    /// <returns>是否可见</returns>
    private static bool IsVisibleInViewport(FrameworkElement element, FrameworkElement viewport)
    {
        if (element.ActualWidth <= 0.5 || element.ActualHeight <= 0.5)
        {
            return false;
        }

        // 顺带确认元素确实挂在视口下:已脱离视觉树的旧元素不能参与坐标换算。
        var attached = false;
        for (var current = (DependencyObject?)element; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement frame && (frame.Visibility != Visibility.Visible || frame.Opacity <= 0.01))
            {
                return false;
            }

            if (ReferenceEquals(current, viewport))
            {
                attached = true;
                break;
            }
        }

        if (!attached)
        {
            return false;
        }

        var bounds = element.TransformToVisual(viewport).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bounds.Intersect(new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
        return !bounds.IsEmpty && bounds.Width > 0.5 && bounds.Height > 0.5;
    }

    /// <summary>等胶片条真正停稳:定位动画已停止,且主轴偏移连续两次采样保持不变。</summary>
    /// <param name="stage">超时诊断阶段。</param>
    /// <returns>停稳后的任务。</returns>
    private async Task WaitForIdleLocateAsync(string stage)
    {
        var previous = double.NaN;
        await WaitForSmokeAsync(() =>
        {
            var current = _filmstrip.MainAxisOffset;
            var idle = !_filmstrip.IsLocateAnimating && Math.Abs(current - previous) < 0.5;
            previous = current;
            return idle;
        }, stage, 10);
    }

    /// <summary>
    /// 相似聚类面板验收。AI 版:开关→占位/提取→列表出分数柱条→点选切主图但保留锚点;
    /// 标准版没有这个入口,改为核对筛选条实际三项、没有 toggle 空槽,且存储的展开态不被读取(EDITION-02/EDITION-06)。
    /// </summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunSimilarityPanelChecksAsync(List<string> checks)
    {
#if PHOTOVIEWER_DINO
        _main.Settings.LayoutMode = LayoutMode.Col;
        await Task.Delay(200);
        _root.UpdateLayout();

        var panel = _main.FileVM.SimilarityPanel;
        var batchFolder = Path.Combine(SmokeOutputDirectory, "fixtures", "similarity-batch");
        var midrunFolder = Path.Combine(SmokeOutputDirectory, "fixtures", "similarity-midrun");
        const int batchCount = 3;
        const int midrunCount = 8;
        // 两轮使用不同文件名的自有素材，短边均满足 DINO 的 560 像素输入要求。
        await Task.Run(() =>
        {
            CreateSimilarityFixtures(batchFolder, "sim-batch", batchCount);
            Directory.CreateDirectory(midrunFolder);
            var p3Large = WindowsAcceptanceFixtures.GetFile("jpeg-large/color-p3-large.jpg");
            for (var index = 0; index < midrunCount; index++)
                File.Copy(p3Large,
                    Path.Combine(midrunFolder, $"sim-midrun-{index + 1:00}.jpg"), overwrite: true);
        });

        // 真实预算源只包一层:预算/占用/系统内存如实委托,可用量裁到预算的固定比例,让真实状态机进入目标级别。
        var realProvider = WindowsNativeApplication.MemoryBudgetProvider;
        var pressure = new SuiteBudgetProvider(realProvider);
        var prefetchActive = ApplicationActivityGate.IsActive;
        ApplicationActivityGate.SetActive(false);
        try
        {
            _main.FileVM.FilterBar.IsSimilarityPanelOpen = true;
            await WaitForSmokeAsync(() => _similarity.Visibility == Visibility.Visible, "打开相似聚类开关后面板未显示");

            // 首轮:未提取统计必须自己稳定下来,再按真实可见文本块核对空态(SIM-02)。
            await OpenFolderForSmokeAsync(batchFolder);
            await WaitForSmokeAsync(() => _main.FolderVM.AllFiles.Count == batchCount, "相似素材载入", 30);
            await WaitForStableUnindexedCountAsync(batchCount, "初始未提取统计");
            await WaitForSmokeAsync(() => _similarity.Visibility == Visibility.Visible, "相似素材载入后面板仍可见");
            await WaitForSmokeAsync(() => _similarity.EmptyVisible && !_similarity.ListVisible, "未提取素材的空态占位", 20);
            RequireSmoke(_similarity.ActionButtonText == "提取全部",
                $"空态按钮文案不是提取全部: {_similarity.ActionButtonText}");
            await Task.Delay(250);
            _root.UpdateLayout();
            var emptyTexts = VisibleTexts(_similarity, _similarity);
            RequireSmoke(emptyTexts.Count(text => text == "尚未提取特征") == 1,
                $"空态「尚未提取特征」不是恰好一处: {string.Join(" | ", emptyTexts)}");
            RequireSmoke(emptyTexts.All(text => !text.Contains("张未提取")),
                $"空态重复显示了未提取张数: {string.Join(" | ", emptyTexts)}");
            RequireSmoke(emptyTexts.Count(text => text == "提取全部") == 1,
                $"空态提取按钮不是恰好一处: {string.Join(" | ", emptyTexts)}");

            // APP-06 统一应用活跃闸后，后台态同时禁止批量提取；本场景验证前台 Caution 下的提取，先恢复活跃。
            ApplicationActivityGate.SetActive(true);

            // 从 Caution 起跑真实的「提取全部」:可用量裁到预算 18%(不改系统、不实际分配这些字节)。
            pressure.AvailablePermille = 180;
            MemoryGovernor.Initialize(pressure, BatchPressureLogPath);
            var pressureStart = PressureText(pressure);
            RequireSmoke(MemoryGovernor.CurrentLevel is PressureLevel.Caution or PressureLevel.Warning,
                $"pressureStart 不在 Caution/Warning,真机余量不足安全边界时不伪造内存状态: {pressureStart}");

            var fullsBefore = FullCacheEntries(_main.FolderVM.AllFiles);
            var startPump = PumpUiHeartbeatUntilAsync(
                () => !panel.IsStateIndexing && panel.IndexProgress > 0, "Caution 下批量特征提取完成", 240);
            panel.StartIndexingCommand();
            var startHeartbeat = await startPump;
            await Task.Delay(200);
            _root.UpdateLayout();

            RequireSmoke(string.IsNullOrEmpty(panel.IndexError), $"Caution 下提取报错: {panel.IndexError}");
            RequireSmoke(panel.UnindexedCount == 0, $"提取完成后仍有 {panel.UnindexedCount} 组未提取");
            RequireSmoke(panel.IndexTotal == batchCount && panel.IndexProgress == batchCount,
                $"提取进度不是真实组数: {panel.IndexProgress}/{panel.IndexTotal}, 期望 {batchCount} 组");
            RequireSmoke(MemoryGovernor.CurrentLevel is PressureLevel.Caution or PressureLevel.Warning,
                $"提取期间压力级别偏离 Caution/Warning: {PressureText(pressure)}");
            RequireHeartbeat("Caution 提取", startHeartbeat);

            // 每个指纹组都必须真的三路齐备:真查库,不看进度字段。
            var batchGroups = await FolderFeatureIndexer.GroupByFingerprintAsync(_main.FolderVM.AllFiles);
            RequireSmoke(batchGroups.Count == batchCount, $"套件素材分组 {batchGroups.Count} 与素材数 {batchCount} 不符");
            foreach (var group in batchGroups)
            {
                RequireSmoke(!string.IsNullOrEmpty(group.Fingerprint), $"套件素材没有指纹: {group.Representative.Name}");
                var missing = await FolderFeatureIndexer.EvaluateMissingPartsAsync(group.Fingerprint);
                RequireSmoke(!missing.AnyMissing,
                    $"组 {group.Representative.Name} 三路不齐: cls={missing.NeedCls} patches={missing.NeedPatches} cv={missing.NeedCv}");
            }

            // 分析取图不得把整批全图灌进浏览 LRU(只允许本来就为展示而驻留的那些)。
            var fullsAfter = FullCacheEntries(_main.FolderVM.AllFiles);
            var leaked = fullsAfter.Except(fullsBefore, StringComparer.OrdinalIgnoreCase).ToList();
            RequireSmoke(leaked.Count == 0, $"批量提取把 {leaked.Count} 张全图灌进了浏览 LRU: {string.Join(",", leaked)}");
            checks.Add($"PASS similarity panel pressure start: pressureStart={pressureStart}; unextracted stats settled at {batchCount} groups; empty state shows 尚未提取特征 once with no repeated 张未提取 ({string.Join("/", emptyTexts)}); extract-all finished without error at {panel.IndexProgress}/{panel.IndexTotal}; {DescribeHeartbeat(startHeartbeat)}; every fingerprint group re-verified through real EvaluateMissingParts (CLS+patch+CV); browse LRU full kept {fullsBefore.Count}→{fullsAfter.Count}");

            // 提取完成后,当前照片应能算出相似项(同构图棋盘彼此相似)
            await WaitForSmokeAsync(() => panel.SimilarItems.Count > 0, "相似聚类结果", 60);
            RequireSmoke(_similarity.ListVisible && _similarity.ItemCount > 0, "相似列表未显示");

            // 点选第一个相似项:切主图但保留锚点(相似列表不重排)
            var first = panel.SimilarItems.FirstOrDefault(item => !ReferenceEquals(item.File, _main.CurrentFile));
            RequireSmoke(first != null, "没有可点选的相似项");
            var listBefore = panel.SimilarItems;
            panel.SelectItemCommand(first!);
            await Task.Delay(300);
            RequireSmoke(ReferenceEquals(_main.CurrentFile, first!.File), "点选相似项未切主图");
            RequireSmoke(ReferenceEquals(listBefore, panel.SimilarItems), "点选相似项触发了相似列表重排");

            // 中途加压使用 8 份 6000×4000 P3 夹具副本，覆盖全幅分析工作集与短命解码。
            // 从真实余量(Normal)起跑,首个组完成时把可用量压到预算 10%(Warning),流水线必须继续推进到完成。
            pressure.AvailablePermille = -1;
            MemoryGovernor.EvaluateNow();
            var midrunStart = PressureText(pressure);
            RequireSmoke(MemoryGovernor.CurrentLevel < PressureLevel.Warning,
                $"中途加压的起跑级别已不低于 Warning,真机余量不足: {midrunStart}");

            await OpenFolderForSmokeAsync(midrunFolder);
            await WaitForSmokeAsync(() => _main.FolderVM.AllFiles.Count == midrunCount, "中途加压素材载入", 30);
            await WaitForStableUnindexedCountAsync(midrunCount, "中途加压素材未提取统计");
            var midrunFiles = _main.FolderVM.AllFiles.ToArray();
            var midrunGroups = await FolderFeatureIndexer.GroupByFingerprintAsync(midrunFiles);
            RequireSmoke(midrunGroups.Count == midrunCount, $"中途加压素材分组 {midrunGroups.Count} 与素材数 {midrunCount} 不符");
            var midrunFullsBefore = FullCacheEntries(midrunFiles);

            var indexer = new FolderFeatureIndexer();
            var progressGate = new object();
            var completedSequence = new List<int>();
            var reportedTotals = new List<int>();
            var reportedFailures = new List<int>();
            var switchedAtFirstGroup = false;
            var switchCompleted = 0;
            var levelAfterSwitch = MemoryGovernor.CurrentLevel;
            void OnProgress(IndexProgress progress)
            {
                var switchNow = false;
                lock (progressGate)
                {
                    reportedTotals.Add(progress.Total);
                    reportedFailures.Add(progress.Failed);
                    if (progress.Completed > 0) completedSequence.Add(progress.Completed);
                    if (!switchedAtFirstGroup && progress.Completed > 0)
                    {
                        switchedAtFirstGroup = true;
                        switchCompleted = progress.Completed;
                        switchNow = true;
                    }
                }

                if (!switchNow) return;
                pressure.AvailablePermille = 100;
                MemoryGovernor.EvaluateNow();
                levelAfterSwitch = MemoryGovernor.CurrentLevel;
            }

            indexer.ProgressChanged += OnProgress;
            try
            {
                var midrun = indexer.RunAsync(midrunFiles);
                var midrunHeartbeat = await PumpUiHeartbeatUntilAsync(
                    () => midrun.IsCompleted, "中途加压批量提取完成", 240);
                await midrun;

                RequireSmoke(switchedAtFirstGroup, "中途加压没有在首个组完成时触发");
                RequireSmoke(levelAfterSwitch == PressureLevel.Warning,
                    $"首个组完成时把可用量压到预算 10% 后级别不是 Warning: level={levelAfterSwitch}, {PressureText(pressure)}");
                RequireSmoke(MemoryGovernor.CurrentLevel == PressureLevel.Warning,
                    $"中途加压后级别没有保持 Warning: {PressureText(pressure)}");
                RequireSmoke(indexer.LastError == null, $"中途加压提取失败: {indexer.LastError}");
                RequireHeartbeat("中途加压提取", midrunHeartbeat);
                lock (progressGate)
                {
                    RequireSmoke(completedSequence.SequenceEqual(Enumerable.Range(1, midrunCount)),
                        $"每组完成事件不是恰好一次: {string.Join(",", completedSequence)}");
                    RequireSmoke(reportedTotals.Count > 0 && reportedTotals.All(total => total == midrunCount),
                        $"进度总量不是真实组数: {string.Join(",", reportedTotals.Distinct())}");
                    RequireSmoke(reportedFailures.All(failed => failed == 0),
                        $"存在失败组: max={reportedFailures.Max()}");
                }

                foreach (var group in midrunGroups)
                {
                    RequireSmoke(!string.IsNullOrEmpty(group.Fingerprint), $"中途加压素材没有指纹: {group.Representative.Name}");
                    var missing = await FolderFeatureIndexer.EvaluateMissingPartsAsync(group.Fingerprint);
                    RequireSmoke(!missing.AnyMissing,
                        $"组 {group.Representative.Name} 三路不齐: cls={missing.NeedCls} patches={missing.NeedPatches} cv={missing.NeedCv}");
                    var cv = await PhotoDatabase.ReadCvGridAsync(group.Fingerprint);
                    RequireSmoke(cv is { ImageWidth: 6000, ImageHeight: 4000 },
                        $"组 {group.Representative.Name} 的 CV 并非原始 6000×4000: {cv?.ImageWidth}×{cv?.ImageHeight}");
                }

                var midrunFullsAfter = FullCacheEntries(midrunFiles);
                var midrunLeaked = midrunFullsAfter.Except(midrunFullsBefore, StringComparer.OrdinalIgnoreCase).ToList();
                RequireSmoke(midrunLeaked.Count == 0,
                    $"中途加压提取把 {midrunLeaked.Count} 张全图灌进了浏览 LRU: {string.Join(",", midrunLeaked)}");
                checks.Add($"PASS similarity extraction mid-run pressure: {midrunStart} → Warning after group {switchCompleted}/{midrunCount} (level={levelAfterSwitch}) and the pipeline still finished; per-group progress exactly once with real totals ({midrunCount}); LastError empty; all {midrunCount} fingerprints re-verified CLS+patch+CV in the isolated DB; {DescribeHeartbeat(midrunHeartbeat)}; browse LRU full {midrunFullsBefore.Count}→{midrunFullsAfter.Count} with no batch full added");
            }
            finally
            {
                indexer.ProgressChanged -= OnProgress;
            }

            _main.FileVM.FilterBar.IsSimilarityPanelOpen = false;
            await Task.Delay(150);
            RequireSmoke(_similarity.Visibility == Visibility.Collapsed, "关闭相似聚类开关后面板仍在");
            checks.Add("PASS similarity panel: toggle → empty state → extract all → scored list → select switches main image without re-anchoring");
        }
        finally
        {
            // 无论成败都恢复真实预算源(显式隔离日志路径,不写用户目录)、应用活跃闸与套件自有的缓存。
            pressure.AvailablePermille = -1;
            MemoryGovernor.Initialize(realProvider, AppDataRoot.MemoryEventsPath);
            ApplicationActivityGate.SetActive(prefetchActive);
            AnalysisResultCache.InvalidateAll();
            DinoFeatureCache.InvalidateAll();
            _main.FileVM.FilterBar.IsSimilarityPanelOpen = false;
            await Task.Delay(150);
        }
#else
        _main.Settings.LayoutMode = LayoutMode.Col;
        await Task.Delay(200);
        _root.UpdateLayout();
        RequireSmoke(FilterItemCount() == 3, $"标准版筛选条不是三项: {FilterItemCount()}");
        RequireSmoke(!WindowsFilterBar.ShowsSimilarityToggle, "标准版筛选条仍声明相似聚类开关");
        RequireSmoke(!_main.FileVM.IsSimilarityPanelOpen, "标准版仍然读取了相似面板展开态");
        _main.FileVM.FilterBar.IsSimilarityPanelOpen = true;
        await Task.Delay(150);
        _root.UpdateLayout();
        UIElement[] standardPaneChildren = { _filmstrip, _filmstripTopEdgeBlurHost, _filterBar, _fileHeader };
        RequireSmoke(!_main.FileVM.IsSimilarityPanelOpen
                && _filePane.Children.Count == standardPaneChildren.Length
                && standardPaneChildren.All(child => _filePane.Children.Contains(child)),
            $"标准版写展开态后仍出现了相似面板或空槽: children={_filePane.Children.Count}");
        _main.FileVM.FilterBar.IsSimilarityPanelOpen = false;
        await Task.Delay(150);
        _root.UpdateLayout();
        RequireSmoke(!_filterBar.Children.OfType<ToggleButton>().Any(), "标准版筛选条仍有 toggle 控件");
        checks.Add("PASS standard filter bar: 3 actual items (sort/order/rating), count stays inside the rating entry, no similarity toggle slot, stored expanded state ignored and not written");
#endif

        await RunAnalysisDbPathCheckAsync(checks);
    }

#if PHOTOVIEWER_DINO
    /// <summary>提取期间 UI dispatcher 心跳的最大允许间隔(毫秒);超过即视为界面在提取中被卡住。</summary>
    private const int UiHeartbeatMaxGapMs = 2000;

    /// <summary>套件自有的内存事件日志:批量提取的压力试验单独落一份,不写用户目录。</summary>
    private static string BatchPressureLogPath => Path.Combine(AppDataRoot.LogsDirectory, "memory-events-batch.jsonl");

    /// <summary>
    /// 验收专用预算源:预算/占用/系统内存如实委托真实 provider,只把可用量裁到「预算 × 千分比」。
    /// 只让 <see cref="MemoryGovernor"/> 按真实读数进入目标压力级别,不改系统内存、不实际分配这些字节。
    /// </summary>
    private sealed class SuiteBudgetProvider(IMemoryBudgetProvider inner) : IMemoryBudgetProvider
    {
        private int _availablePermille = -1;

        /// <summary>可用量相对预算的千分比(100 = 预算 10%);负值表示不裁剪、如实使用真机余量。整数读写,探测线程与提取线程之间不会读到撕裂值。</summary>
        internal int AvailablePermille
        {
            get => System.Threading.Volatile.Read(ref _availablePermille);
            set => System.Threading.Volatile.Write(ref _availablePermille, value);
        }

        public long GetBudgetBytes() => inner.GetBudgetBytes();

        public long GetFootprintBytes() => inner.GetFootprintBytes();

        public SystemMemoryInfo GetSystemMemoryInfo() => inner.GetSystemMemoryInfo();

        public long GetAvailableBytes()
        {
            long budget = inner.GetBudgetBytes();
            long real = inner.GetAvailableBytes();
            int permille = System.Threading.Volatile.Read(ref _availablePermille);
            if (permille < 0 || budget <= 0) return real;
            long cap = (long)((double)budget * permille / 1000.0);
            return real == long.MaxValue ? cap : Math.Min(real, cap);
        }

        /// <summary>真机余量(未裁剪),只用于验收读数,不送给状态机。</summary>
        internal long RealAvailableBytes => inner.GetAvailableBytes();
    }

    /// <summary>当前压力读数(预算/真机余量/送入状态机的可用量/级别),用于断言失败信息与检查记录。</summary>
    private static string PressureText(SuiteBudgetProvider provider)
    {
        long budget = provider.GetBudgetBytes();
        long effective = provider.GetAvailableBytes();
        long real = provider.RealAvailableBytes;
        double percent = budget > 0 && effective != long.MaxValue ? 100.0 * effective / budget : double.NaN;
        return $"level={MemoryGovernor.CurrentLevel} budget={budget >> 20}MB real={real >> 20}MB"
            + $" effective={effective >> 20}MB ({percent:0.#}% of budget)";
    }

    /// <summary>等未提取统计自己稳定下来:连续两次取样都等于期望组数(不靠固定延时,也不只看字段名)。</summary>
    /// <param name="expected">期望的未提取组数。</param>
    /// <param name="stage">超时诊断阶段。</param>
    /// <returns>统计稳定后的任务。</returns>
    private async Task WaitForStableUnindexedCountAsync(int expected, string stage)
    {
        var previous = int.MinValue;
        await WaitForSmokeAsync(() =>
        {
            var current = _main.FileVM.SimilarityPanel.UnindexedCount;
            var stable = current == expected && previous == expected;
            previous = current;
            return stable;
        }, $"{stage}(期望 {expected} 组)", 90);
    }

    /// <summary>只取 <see cref="DescribeTextBlocks"/> 判为 @visible 的文本块内容,即用户真正看得见的文字。</summary>
    /// <param name="root">起始元素。</param>
    /// <param name="viewport">可见性判定的视口。</param>
    /// <returns>可见文本块内容。</returns>
    private static List<string> VisibleTexts(DependencyObject root, FrameworkElement viewport)
    {
        var texts = new List<string>();
        foreach (var part in DescribeTextBlocks(root, viewport, out _).Split('|'))
        {
            var entry = part.Trim();
            if (!entry.StartsWith('[') || !entry.EndsWith("@visible]", StringComparison.Ordinal)) continue;
            var colon = entry.LastIndexOf(':');
            if (colon > 1) texts.Add(entry[1..colon]);
        }

        return texts;
    }

    /// <summary>
    /// 等待条件成立期间持续向真实 UI dispatcher 投递心跳,记录投递次数与相邻两次之间的最大间隔。
    /// 心跳与状态检查都在 UI 线程上跑:界面被同步工作卡住时心跳自然会迟,不用假 dispatcher 也能测出停顿。
    /// </summary>
    /// <param name="condition">就绪条件(在 UI 线程上求值)。</param>
    /// <param name="stage">超时诊断阶段。</param>
    /// <param name="timeoutSeconds">超时秒数。</param>
    /// <returns>心跳次数、最大间隔与总时长。</returns>
    private static async Task<(int Beats, double MaxGapMs, double ElapsedMs)> PumpUiHeartbeatUntilAsync(
        Func<bool> condition, string stage, int timeoutSeconds)
    {
        var clock = Stopwatch.StartNew();
        var gate = new object();
        var beats = 0;
        double lastMs = 0;
        double maxGapMs = 0;

        void Beat()
        {
            var now = clock.Elapsed.TotalMilliseconds;
            lock (gate)
            {
                if (beats > 0) maxGapMs = Math.Max(maxGapMs, now - lastMs);
                lastMs = now;
                beats++;
            }
        }

        while (true)
        {
            UiDispatcher.Post(Beat);
            if (condition())
            {
                // 让最后一次投递真正落到 dispatcher 上再读心跳值。
                await Task.Delay(120);
                lock (gate) return (beats, maxGapMs, clock.Elapsed.TotalMilliseconds);
            }

            if (clock.Elapsed > TimeSpan.FromSeconds(timeoutSeconds)) throw new TimeoutException(stage);
            await Task.Delay(100);
        }
    }

    /// <summary>断言心跳最大间隔在上界内,失败信息带上实值。</summary>
    /// <param name="stage">阶段名。</param>
    /// <param name="heartbeat">心跳读数。</param>
    private static void RequireHeartbeat(string stage, (int Beats, double MaxGapMs, double ElapsedMs) heartbeat)
        => RequireSmoke(heartbeat.Beats > 0 && heartbeat.MaxGapMs <= UiHeartbeatMaxGapMs,
            $"{stage}期间 UI dispatcher 心跳最大间隔 {heartbeat.MaxGapMs:0}ms 超过 {UiHeartbeatMaxGapMs}ms 上界({DescribeHeartbeat(heartbeat)})");

    /// <summary>心跳读数文字。</summary>
    /// <param name="heartbeat">心跳读数。</param>
    /// <returns>可记录到检查项的一行文字。</returns>
    private static string DescribeHeartbeat((int Beats, double MaxGapMs, double ElapsedMs) heartbeat)
        => $"heartbeat beats={heartbeat.Beats} maxgap={heartbeat.MaxGapMs:0}ms over {heartbeat.ElapsedMs / 1000:0.0}s";

    /// <summary>这批文件里当前留在浏览 LRU 主分区(Full 档)的那些:分析取图不得把整批全图灌进展示缓存。</summary>
    /// <param name="files">待检查的文件。</param>
    /// <returns>命中 Full 档的文件名集合。</returns>
    private HashSet<string> FullCacheEntries(IReadOnlyList<ImageFile> files)
        => files.Where(file => !ReferenceEquals(file, _main.CurrentFile)
                && BitmapLoader.IsInCache(file.File.StorageId.Value, ImageSizeClass.Full))
            .Select(file => file.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 相似聚类与批量提取的套件自有素材:1200×800(短边 800,达到 DINO 的 560 口径)的同构图棋盘 JPEG。
    /// 结构与取色只按序号轻微变化,同套素材彼此高度相似;文件名互不相同,各自独立成指纹组。
    /// </summary>
    /// <param name="folder">素材目录。</param>
    /// <param name="prefix">文件名前缀。</param>
    /// <param name="count">张数。</param>
    private static void CreateSimilarityFixtures(string folder, string prefix, int count)
    {
        Directory.CreateDirectory(folder);
        for (var index = 0; index < count; index++)
        {
            var path = Path.Combine(folder, $"{prefix}-{index + 1:00}.jpg");
            using var bitmap = new SKBitmap(1200, 800);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(60 + index * 6), (byte)(60 + index * 6), (byte)(72 + index * 6)));
            using var paint = new SKPaint();
            for (var row = 0; row < 8; row++)
            {
                for (var column = 0; column < 12; column++)
                {
                    paint.Color = (row + column) % 2 == 0
                        ? new SKColor((byte)(235 - index * 5), (byte)(225 - index * 5), (byte)(205 - index * 5))
                        : SKColors.DarkSlateBlue;
                    canvas.DrawRect(column * 100, row * 100, 100, 100, paint);
                }
            }

            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
            using var stream = File.Create(path);
            encoded.SaveTo(stream);
        }
    }
#endif

    /// <summary>
    /// <summary>
    /// 诊断瓦片视图状态:先在当前照片上跑出成功结果,再切到一张无库基线的新图并关掉两侧现算,
    /// 瓦片必须清掉上一代的位图/矢量场并显示「未提取」——这是视图层断言,不以 presenter 状态代替。
    /// 覆盖锐度、抖动拖影(AI 版另含 PCA/Cosine)与分析栏直方图。
    /// </summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunAnalysisTileClearChecksAsync(List<string> checks)
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "tile-clear");
        var firstPath = Path.Combine(folder, "clear-a.jpg");
        var secondPath = Path.Combine(folder, "clear-b.jpg");
        await Task.Run(() =>
        {
            Directory.CreateDirectory(folder);
            CreateEditionFixture(firstPath, 7);
            CreateEditionFixture(secondPath, 8);
        });

        bool previousVisible = _main.IsAnalysisViewVisible;
        bool previousDino = _main.Settings.AnalysisImmediateCompute;
        bool previousCv = _main.Settings.AnalysisImmediateCvCompute;
        try
        {
            _main.IsAnalysisViewVisible = true;
            await WaitForSmokeAsync(() => _analysis.Visibility == Visibility.Visible, "瓦片清空检查:分析栏可见", 20);

            // 第一步:当前照片上真的算出一套诊断瓦片。
            SetDinoImmediateForSmoke(true);
            _main.Settings.AnalysisImmediateCvCompute = true;
            AnalysisResultCache.InvalidateAll();
            await OpenPathsAsync(new[] { firstPath });
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "clear-a.jpg" && _session.Image != null,
                "瓦片清空检查:首图上屏", 30);
            await WaitForSmokeAsync(() => _analysis.HasDiagnostics, "瓦片清空检查:首图诊断出图", 150);
            RequireSmoke(_analysis.SharpnessTileHasBitmap && _analysis.ShakeTileHasField,
                "瓦片清空检查:首图没有留下锐度位图/抖动矢量场");

            // 第二步:换到无库基线的新图并关掉现算 —— 视图必须清掉首图内容并显示未提取。
            SetDinoImmediateForSmoke(false);
            _main.Settings.AnalysisImmediateCvCompute = false;
            AnalysisResultCache.InvalidateAll();
            await OpenPathsAsync(new[] { secondPath });
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "clear-b.jpg" && _session.Image != null,
                "瓦片清空检查:次图上屏", 30);
            await WaitForSmokeAsync(() => _analysis.SharpnessPlaceholder == "未提取", "瓦片清空检查:次图未提取状态", 90);
            await Task.Delay(250);
            RequireSmoke(_analysis.DiagnosticViewsCleared,
                $"换图后诊断瓦片仍显示上一代内容: {_analysis.DiagnosticViewStaleContent}");
            checks.Add($"PASS tile clear: successful diagnostics on {Path.GetFileName(firstPath)} then a no-baseline photo with both toggles off leave every diagnostic tile empty"
                + $" (no bitmaps/field, 未提取 visible){(WindowsProductInfo.HasDino ? " incl. PCA/Cosine" : string.Empty)}");
        }
        finally
        {
            SetDinoImmediateForSmoke(previousDino);
            _main.Settings.AnalysisImmediateCvCompute = previousCv;
            _main.IsAnalysisViewVisible = previousVisible;
            await Task.Delay(150);
        }
    }

    /// <summary>
    /// 分析栏"开关全关"路径。AI 版:特征已入库时展开分析栏必须直接贴 DB 派生诊断(不走即时计算);
    /// 这条路径只有真机库命中才走得到 —— 第三轮进程级崩溃(旧分析适配层建位图)就藏在这里,
    /// 之前的冒烟序列在空库上跑的是即时计算,覆盖不到。
    /// 标准版:首次启动无数据库,两侧开关都关时诊断保持「未提取」且不起后台提取(EDITION-07)。
    /// </summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunAnalysisDbPathCheckAsync(List<string> checks)
    {
        bool immediateDino = _main.Settings.AnalysisImmediateCompute;
        bool immediateCv = _main.Settings.AnalysisImmediateCvCompute;
        SetDinoImmediateForSmoke(false);
        _main.Settings.AnalysisImmediateCvCompute = false;
        try
        {
            if (!_main.IsAnalysisViewVisible)
            {
                _main.ToggleAnalysisView();
            }

            RequireSmoke(_main.IsAnalysisViewVisible, "展开分析栏失败");
            await WaitForSmokeAsync(() => _analysis.Visibility == Visibility.Visible, "分析栏(已提取路径)可见");
#if PHOTOVIEWER_DINO
            await WaitForSmokeAsync(() => _analysis.HasDiagnostics, "分析栏 DB 派生诊断", 90);
            RequireSmoke(!_analysis.DiagnosticsPlaceholderVisible, "已提取照片仍显示未提取占位");
            RequireSmoke(_analysis.ShakeLabel.Length > 0, "抖动判定标签为空");
            checks.Add("PASS analysis panel DB path: extracted fixtures render diagnostics straight from features.db (no immediate compute)");
#else
            // 标准版首次启动无数据库(EDITION-07):两侧开关都关时诊断保持「未提取」,且不起任何后台提取。
            // 用一张从未打开过的素材走真实的首图路径,而不是复用上一段即时计算留下的瓦片状态。
            AnalysisResultCache.InvalidateAll();
            var emptyFolder = Path.Combine(SmokeOutputDirectory, "fixtures", "analysis-empty");
            var emptyPath = Path.Combine(emptyFolder, "empty-library.jpg");
            await Task.Run(() =>
            {
                Directory.CreateDirectory(emptyFolder);
                CreateEditionFixture(emptyPath, 6);
            });
            await OpenPathsAsync(new[] { emptyPath });
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "empty-library.jpg" && _session.Image != null,
                "标准版空库检查:空库素材上屏", 30);
            await WaitForSmokeAsync(() => _analysis.SharpnessPlaceholder == "未提取", "标准版空库未提取状态", 60);
            await Task.Delay(250);
            RequireSmoke(_analysis.DiagnosticViewsCleared,
                $"标准版空库诊断瓦片仍显示上一代内容: {_analysis.DiagnosticViewStaleContent}");
            RequireSmoke(!_analysis.CvDiagnosticsReady && !_analysis.HasDiagnostics,
                "标准版在开关关闭时仍产出了诊断结果");
            checks.Add("PASS standard analysis empty-library path: with both immediate toggles off every diagnostic tile view is cleared to 未提取 and no background extraction starts; AI-authored database reuse is covered by the edition roundtrip");
#endif
        }
        finally
        {
            SetDinoImmediateForSmoke(immediateDino);
            _main.Settings.AnalysisImmediateCvCompute = immediateCv;
            if (_main.IsAnalysisViewVisible)
            {
                _main.ToggleAnalysisView();
            }
        }
    }

    /// <summary>
    /// 设置「即时计算 DINO」。标准版没有这个开关,也不写它的存储值——AI 版留下的值必须原样保留(EDITION-06)。
    /// </summary>
    /// <param name="value">目标值。</param>
    private void SetDinoImmediateForSmoke(bool value)
    {
#if PHOTOVIEWER_DINO
        _main.Settings.AnalysisImmediateCompute = value;
#endif
    }

    /// <summary>
    /// 分析栏:可见即出细节预览/直方图,未提取素材在即时计算下跑出诊断瓦片(AI 版四张、标准版两张);
    /// AI 版瓦片点击重算 cosine,标准版点按只移准星。
    /// </summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunAnalysisChecksAsync(List<string> checks)
    {
        SetDinoImmediateForSmoke(true);
        _main.Settings.AnalysisImmediateCvCompute = true;
        await Task.Delay(200);
        _main.ToggleAnalysisView();
        await WaitForSmokeAsync(() => _analysis.Visibility == Visibility.Visible, "分析栏可见");
        _root.UpdateLayout();
        await WaitForSmokeAsync(() => _analysis.TileSide > 40, "分析栏瓦片尺寸", 20);
        await WaitForSmokeAsync(() => _analysis.TilesUniformlyArranged, "分析栏瓦片等边长", 20);
        await WaitForSmokeAsync(() => _analysis.HasPreviewImage, "分析栏细节预览", 20);
        // 重建裁剪图(展开/换图)不得点亮主图绿框:绿框只由细节预览的指针悬停推送(ANL-04)。
        RequireSmoke(_detailHighlight.Visibility == Visibility.Collapsed, "展开分析栏时主图绿框被自动点亮");

        await WaitForSmokeAsync(() => _analysis.HasHistogram, "分析栏直方图", 60);
        await WaitForSmokeAsync(() => _analysis.HasDiagnostics, "分析栏即时计算", 120);
        RequireSmoke(!_analysis.DiagnosticsPlaceholderVisible, "即时计算完成后仍显示占位");

        _analysis.TriggerTileClickForAcceptance(0.25, 0.25);
        await Task.Delay(120);
#if PHOTOVIEWER_DINO
        RequireSmoke(_analysis.CosineLabel == "Cosine 8,8", $"cosine 参考点未按点击重算: {_analysis.CosineLabel}");
#else
        RequireSmoke(_analysis.CosineReferenceForAcceptance == null, "标准版仍存在 cosine 参考点");
#endif
        RequireSmoke(_analysis.DiagnosticCrosshairVisible, "诊断瓦片未落准星");
        // ANALYSIS-08：直方图与细节预览不显示准星。
        RequireSmoke(!_analysis.HistogramCrosshairVisible, "直方图仍显示准星");
        RequireSmoke(_analysis.ShakeLabel.Length > 0, "抖动判定标签为空");

        // 换向:上下布局下分析栏横排,瓦片按宽度均分
        _main.Settings.LayoutMode = LayoutMode.Row;
        await Task.Delay(250);
        _root.UpdateLayout();
        await WaitForSmokeAsync(() => _analysis.TileSide > 40, "上下布局瓦片尺寸", 20);
        await WaitForSmokeAsync(() => _analysis.TilesUniformlyArranged, "上下布局瓦片等边长", 20);
        _main.Settings.LayoutMode = LayoutMode.Col;
        await Task.Delay(200);
        _main.ToggleAnalysisView();
        await Task.Delay(150);
        checks.Add(WindowsProductInfo.HasDino
            ? "PASS analysis panel: preview+histogram+4 diagnostic tiles, immediate compute, crosshair cosine recompute, both orientations"
            : "PASS analysis panel: preview+histogram+2 CV tiles, immediate CV compute, crosshair without cosine reference, both orientations");
    }

    /// <summary>细节预览指针/键盘联动:悬停、触控、混合指针、唯一目标与各清除时机(ANALYSIS-04/ANALYSIS-11)。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunAnalysisPreviewPointerChecksAsync(List<string> checks)
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "analysis-focus");
        var focusPath = Path.Combine(folder, "focus.jpg");
        var otherPath = Path.Combine(folder, "focus-alt.jpg");
        await Task.Run(() =>
        {
            CreateSonyFocusFixture(focusPath, 300, 75);
            CreateSonyFocusFixture(otherPath, 120, 220);
        });

        SetDinoImmediateForSmoke(false);
        _main.Settings.AnalysisImmediateCvCompute = false;
        await OpenPathsAsync(new[] { focusPath });
        try
        {
            await WaitForSmokeAsync(() => _main.CurrentFile != null && _photo.HasImage, "对焦素材载入");
        }
        catch (TimeoutException)
        {
            // 超时要能区分"没换成这一张"和"换了但没上屏",否则只能靠猜。
            throw new TimeoutException($"对焦素材载入: current={_main.CurrentFile?.Name ?? "null"}"
                + $" hasImage={_photo.HasImage} error={_session.Error}"
                + $" image={_session.Image?.SourceWidth}x{_session.Image?.SourceHeight}"
                + $" files={_main.FileVM.ThumbnailList.FilteredFiles.Count}");
        }
        await WaitForSmokeAsync(() => _main.CurrentFile!.ExifData?.SonyFocusPosition != null, "Sony 对焦 EXIF", 20);
        if (!_main.IsAnalysisViewVisible)
        {
            _main.ToggleAnalysisView();
        }

        await WaitForSmokeAsync(() => _analysis.Visibility == Visibility.Visible, "指针检查:分析栏可见");
        _root.UpdateLayout();
        await WaitForSmokeAsync(
            () => _analysis.HasFocusPreview && _analysis.HasPreviewImage && _analysis.HasFocusPreviewImage,
            "指针检查:对焦点/中心双细节预览",
            20);

        var center = _analysis.PreviewTileCenterForAcceptance(false);
        var focus = _analysis.PreviewTileCenterForAcceptance(true);
        var blank = new Point(4, 4);
        RequireSmoke(!double.IsNaN(center.X) && !double.IsNaN(focus.X), "细节预览瓦片没有布局坐标");
        RequireSmoke(Math.Abs(center.X - focus.X) > 1 || Math.Abs(center.Y - focus.Y) > 1, "两枚细节预览瓦片位置重叠");

        void RequireActive(string? expected, string message)
            => RequireSmoke(_analysis.ActivePreviewLabel == expected,
                $"{message}(active={_analysis.ActivePreviewLabel ?? "null"})");

        void RequireGreenFrame(bool visible, string message)
            => RequireSmoke((_detailHighlight.Visibility == Visibility.Visible) == visible, message);

        // 先落一次诊断准星,后续验证细节预览的绿框与它互不影响(ANALYSIS-11)。
        _analysis.TriggerTileClickForAcceptance(0.5, 0.5);
        await Task.Delay(60);
        RequireSmoke(_analysis.DiagnosticCrosshairVisible, "诊断瓦片准星未落点");

        // 键盘/辅助技术等价入口:Enter/空格切换、Esc 清除;与悬停共用唯一活动目标。
        RequireSmoke(_analysis.PreviewTileAutomationNameForAcceptance(false).Contains("细节预览"),
            "细节预览缺少无障碍名称");
        RequireSmoke(_analysis.PreviewTileItemStatusForAcceptance(false) == "绿框未显示",
            "细节预览未暴露初始绿框状态");
        RequireSmoke(_analysis.InvokePreviewAutomationForAcceptance(false),
            "细节预览未暴露 Invoke 无障碍动作");
        RequireActive("中心", "键盘/无障碍固定未点亮绿框");
        RequireGreenFrame(true, "键盘/无障碍固定后绿框未显示");
        RequireSmoke(_analysis.PreviewTileItemStatusForAcceptance(false) == "绿框已显示",
            "辅助技术未读到绿框显示状态");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, focus);
        RequireActive("对焦点", "悬停未接管键盘固定的活动目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Leave, 1, default);
        RequireActive("中心", "悬停离开后未恢复键盘固定的目标");
        RequireSmoke(_analysis.InvokePreviewAutomationForAcceptance(false),
            "细节预览未暴露清除绿框的 Invoke 动作");
        RequireActive(null, "再次触发键盘/无障碍动作未清除绿框");
        RequireGreenFrame(false, "清除键盘固定后绿框残留");
        RequireSmoke(_analysis.PreviewTileItemStatusForAcceptance(false) == "绿框未显示",
            "辅助技术未读到绿框清除状态");

        // 鼠标悬停:进入中心瓦片点亮,滑到对焦点瓦片切换,滑到空白清除(ANALYSIS-04)。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, center);
        await Task.Delay(40);
        RequireActive("中心", "悬停中心瓦片未点亮绿框");
        RequireGreenFrame(true, "悬停中心瓦片时主图绿框未显示");
        // ANALYSIS-11：绿框与诊断准星互相独立。
        RequireSmoke(_analysis.DiagnosticCrosshairVisible, "细节预览点亮/清除影响了诊断准星");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, focus);
        await Task.Delay(40);
        RequireActive("对焦点", "悬停另一细节瓦片未切换活动目标");
        RequireGreenFrame(true, "切换到对焦点瓦片后绿框消失");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, blank);
        await Task.Delay(40);
        RequireActive(null, "悬停到空白未清除活动目标");
        RequireGreenFrame(false, "悬停到空白后绿框残留");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, focus);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Leave, 1, default);
        await Task.Delay(40);
        RequireActive(null, "指针离开分析栏后活动目标未清除");
        RequireGreenFrame(false, "指针离开分析栏后绿框残留");

        // 起点在诊断瓦片/空白的触控不能滑入点亮细节预览。
        var diagnostic = _analysis.DiagnosticTileCenterForAcceptance();
        RequireSmoke(!double.IsNaN(diagnostic.X), "诊断瓦片没有布局坐标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 15, diagnostic);
        RequireActive(null, "诊断瓦片按下建立了细节预览目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Move, 15, center);
        RequireActive(null, "起点在诊断瓦片的触控滑入细节预览点亮了绿框");
        RequireGreenFrame(false, "诊断瓦片起点的触控滑入后绿框残留");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 15, default);

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 16, blank);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Move, 16, focus);
        RequireActive(null, "起点在面板空白的触控滑入细节预览点亮了绿框");
        RequireGreenFrame(false, "空白起点的触控滑入后绿框残留");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 16, default);

        // 直接触控:按下立即点亮,滑入另一细节瓦片切换,滑出清除(不依赖悬停)。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 11, center);
        await Task.Delay(20);
        RequireActive("中心", "触控按下未立即点亮落点瓦片");
        RequireGreenFrame(true, "触控按下后绿框未显示");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Move, 11, focus);
        await Task.Delay(20);
        RequireActive("对焦点", "触控滑入另一细节瓦片未切换活动目标");

        // 旧指针的结束事件不得清除后来建立的目标。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 10, default);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Cancel, 10, default);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.CaptureLost, 10, default);
        await Task.Delay(20);
        RequireActive("对焦点", "旧指针的结束事件清掉了当前活动目标");
        RequireGreenFrame(true, "旧指针结束后绿框被清除");

        // 同一时刻只允许一个活动目标:第二根手指不抢第一个指针的瓦片。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 12, center);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Move, 12, center);
        await Task.Delay(20);
        RequireActive("对焦点", "第二个触控指针抢走了活动目标");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Move, 11, blank);
        await Task.Delay(20);
        RequireActive(null, "触控滑出细节预览后活动目标未清除");
        RequireGreenFrame(false, "触控滑出细节预览后绿框残留");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 11, default);
        await Task.Delay(20);
        RequireActive(null, "触控抬起后活动目标未保持清除");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 12, focus);
        RequireActive("对焦点", "再次触控按下未点亮");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 12, default);
        await Task.Delay(20);
        RequireActive(null, "触控抬起后活动目标未清除");
        RequireGreenFrame(false, "触控抬起后绿框残留");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 13, center);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Cancel, 13, default);
        await Task.Delay(20);
        RequireActive(null, "触控取消后活动目标未清除");
        RequireGreenFrame(false, "触控取消后绿框残留");

        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 14, focus);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.CaptureLost, 14, default);
        await Task.Delay(20);
        RequireActive(null, "指针捕获丢失后活动目标未清除");
        RequireGreenFrame(false, "指针捕获丢失后绿框残留");

        // 鼠标悬停与触控混合:触控按住优先,抬起后回到悬停,旧指针结束不干扰。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, center);
        RequireActive("中心", "混合指针测试前无法建立悬停目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Press, 21, focus);
        RequireActive("对焦点", "触控按下未在鼠标悬停期间接管活动目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, center);
        RequireActive("对焦点", "触控按住时鼠标移动抢走了活动目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 21, default);
        RequireActive("中心", "触控抬起后未恢复鼠标悬停目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Release, 21, default);
        RequireActive("中心", "旧触控结束清掉了鼠标悬停目标");
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Leave, 1, default);
        RequireActive(null, "混合指针测试结束未清除悬停");

        // 双击定位保留:对准并放大到 100%,且不改变绿框的活动目标(ANALYSIS-04)。
        _photo.FitToView();
        await Task.Delay(120);
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, center);
        RequireActive("中心", "双击定位前无法建立悬停目标");

        // 诊断瓦片落准星只动准星,不改变细节预览活动目标与绿框。
        _analysis.TriggerTileClickForAcceptance(0.5, 0.5);
        await Task.Delay(60);
        RequireSmoke(_analysis.DiagnosticCrosshairVisible, "诊断瓦片准星未落点");
        RequireActive("中心", "诊断瓦片落准星改变了细节预览活动目标");
        RequireGreenFrame(true, "诊断瓦片落准星清除了绿框");

        _analysis.TriggerPreviewDoubleTapForAcceptance(true);
        await Task.Delay(160);
        RequireSmoke(Math.Abs(_photo.PhysicalScale - 1) < 1e-6,
            $"双击细节预览未定位到物理 100%: {_photo.PhysicalScale:0.###}");
        RequireActive("中心", "双击定位改变了绿框活动目标");
        RequireGreenFrame(true, "双击定位后绿框被清除");

        // 键盘固定状态也必须随换图清除。
        RequireSmoke(_analysis.InvokePreviewAutomationForAcceptance(false),
            "换图前无法通过无障碍动作建立固定目标");
        RequireActive("中心", "换图前无法建立键盘固定目标");

        // 换图立即清除活动目标与绿框。
        await OpenPathsAsync(new[] { otherPath });
        await WaitForSmokeAsync(() => _main.CurrentFile != null && _main.CurrentFile.Name == Path.GetFileName(otherPath),
            "换图(指针检查)");
        await Task.Delay(120);
        RequireActive(null, "换图后活动目标未清除");
        RequireGreenFrame(false, "换图后绿框残留");

        _root.UpdateLayout();
        await WaitForSmokeAsync(() => _analysis.HasPreviewImage && _analysis.HasFocusPreviewImage,
            "换图后细节预览", 20);
        var otherCenter = _analysis.PreviewTileCenterForAcceptance(false);

        // 窗口失活立即清除。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, otherCenter);
        RequireActive("中心", "失活检查前无法建立悬停目标");
        SimulateWindowDeactivatedForAcceptance();
        await Task.Delay(40);
        RequireActive(null, "窗口失活后活动目标未清除");
        RequireGreenFrame(false, "窗口失活后绿框残留");

        // 收起分析栏立即清除。
        _analysis.SimulatePreviewPointerForAcceptance(AnalysisPreviewPhase.Hover, 1, otherCenter);
        RequireActive("中心", "收起检查前无法建立悬停目标");
        _main.ToggleAnalysisView();
        await Task.Delay(120);
        RequireActive(null, "收起分析栏后活动目标未清除");
        RequireGreenFrame(false, "收起分析栏后绿框残留");
        RequireSmoke(_analysis.Visibility == Visibility.Collapsed, "收起分析栏后分析栏仍可见");

        checks.Add("PASS analysis preview pointer: hover enter/switch/leave, touch press/move-out/release/cancel/capture-lost clear, touch starting on diagnostics/blank cannot light by sliding in, single active target with stale pointer ids ignored, mouse+touch mixed priority, keyboard/automation pin toggle, double-tap 100% and diagnostic crosshair independent, photo change / window deactivate / panel hide clear");
    }

    /// <summary>增强预览:开→后台 CLHE 增强并上屏(分析栏随之对增强图重算),关→回原片。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunEnhancementChecksAsync(List<string> checks)
    {
        // 增强态 + 分析栏即时计算:验证共享 AnalysisPresenter 对增强图重算诊断(旧实现曾因这条路径崩溃而退回原片诊断)。
        SetDinoImmediateForSmoke(true);
        _main.Settings.AnalysisImmediateCvCompute = true;
        _main.ToggleAnalysisView();
        await WaitForSmokeAsync(() => _analysis.Visibility == Visibility.Visible, "增强检查:分析栏可见", 20);
        await WaitForSmokeAsync(() => _analysis.HasPreviewImage, "增强检查:分析栏预览", 20);

        Execute("ToggleEnhance");
        await WaitForSmokeAsync(() => _session.IsEnhanced && _session.EnhancedDisplay && _photo.HasImage, "增强预览上屏", 60);
        await WaitForSmokeAsync(() => _analysis.HasDiagnostics, "增强图分析诊断重算", 120);
        RequireSmoke(!_analysis.DiagnosticsPlaceholderVisible, "增强态诊断瓦片仍停留在占位");
        // MENU-06：右键菜单必须写“雾天增强”（不是泛称“增强”），勾选态跟随会话。
        RequireSmoke(_enhanceMenuToggle.Text == "雾天增强", $"菜单文案不是雾天增强：{_enhanceMenuToggle.Text}");
        RequireSmoke(_enhanceMenuToggle.IsChecked, "增强开启后菜单未勾选");

        Execute("ToggleEnhance");
        await WaitForSmokeAsync(() => !_session.IsEnhanced && !_session.EnhancedDisplay, "退出增强预览");
        RequireSmoke(!_enhanceMenuToggle.IsChecked, "退出增强后菜单仍勾选");
        RequireSmoke(_session.Image != null, "退出增强后展示图丢失");
        RequireSmoke(_photo.HasImage, "退出增强后主图消失");
        SetDinoImmediateForSmoke(false);
        _main.Settings.AnalysisImmediateCvCompute = false;
        _main.ToggleAnalysisView();
        await Task.Delay(200);
        checks.Add("PASS enhancement + MENU-06: CLHE frame via PhotoLoadSession; enhanced-frame diagnostics recompute; menu reads 雾天增强 and follows the session; toggle off restores original");
    }

    /// <summary>星级写回失败必须在窗口内可见(FILM-06),且不得呈现成功星色。</summary>
    /// <param name="checks">验收结果收集器</param>
    /// <returns>检查完成后的任务</returns>
    private async Task RunRatingFailureChecksAsync(List<string> checks)
    {
        // 只读素材同样独占目录，避免落在单图素材的父目录里改变列表长度。
        var path = Path.Combine(SmokeOutputDirectory, "fixtures", "readonly", "readonly.jpg");
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(Path.Combine(SmokeOutputDirectory, "fixtures", "single", "checker.jpg"), path, true);
            File.SetAttributes(path, FileAttributes.ReadOnly);
        });

        var failed = false;
        void OnFailed(ImageFile file, int rating) => failed = true;
        _main.RatingWriteFailed += OnFailed;
        try
        {
            await OpenPathsAsync(new[] { path });
            await WaitForSmokeAsync(() => _main.CurrentFile != null && _session.Image != null, "只读素材载入");
            await WaitForUploadAsync("只读素材主图上传");
            await Task.Delay(150);
            Execute("SetRating3");
            await WaitForSmokeAsync(() => failed, "只读素材星级写回失败事件");
            await Task.Delay(120);
            RequireSmoke(_statusToast.Visibility == Visibility.Visible, "星级写回失败没有可见提示");
            RequireSmoke(_statusText.Text.Contains("无法写入星级"), $"失败提示文案异常: {_statusText.Text}");
            RequireSmoke(_main.CurrentFile!.Rating != 3, "写回失败后仍呈现成功星色");
            checks.Add("PASS FILM-06 rating write failure: in-window toast, no false success");
        }
        finally
        {
            _main.RatingWriteFailed -= OnFailed;
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    /// <summary>一次 RATING-04 浮窗几何断言的观测结果。</summary>
    /// <param name="Body">实际浮窗主体矩形（根坐标）。</param>
    /// <param name="Bounds">本次展示使用的定位边界（窗口安全区，或它与工作区的可见交集）。</param>
    /// <param name="Ideal">未夹取的理想位置。</param>
    /// <param name="Expected">按可见约束夹取后的期望位置。</param>
    /// <param name="ClampedX">X 轴是否按可见约束夹取。</param>
    /// <param name="ClampedY">Y 轴是否按可见约束夹取。</param>
    private readonly record struct RatingSourcesGeometry(Rect Body, Rect Bounds, Rect Ideal, Rect Expected,
        bool ClampedX, bool ClampedY);

    /// <summary>
    /// RATING-04：浮窗主体落在窗口安全区与显示器工作区的可见交集内，位置等于按该约束夹取后的期望位置；
    /// 未被夹取的一侧仍与入口相距 arrowMargin 并居中对准入口。
    /// </summary>
    /// <param name="entry">断言条目名。</param>
    /// <returns>本次断言的观测结果（靠边用例据此确认夹取真的被执行）。</returns>
    private async Task<RatingSourcesGeometry> RequireRatingSourcesGeometryAsync(string entry)
    {
        Rect body = default;
        await WaitForSmokeAsync(() => _ratingSources.TryGetPresenterBounds(out body), $"{entry}来源浮窗未完成布局");
        var planned = _ratingSources.PlannedSizeForAcceptance;
        double scale = _root.XamlRoot?.RasterizationScale ?? 1;
        RequireSmoke(Math.Abs(planned.Width - body.Width) * scale <= .5
            && Math.Abs(planned.Height - body.Height) * scale <= .5,
            $"{entry}浮窗定位使用的尺寸 {planned} 与真实 Presenter {body.Width}x{body.Height} 不符，scale={scale}");
        var anchor = _ratingSources.AnchorRectForAcceptance;
        var placement = _ratingSources.LastPlacement
            ?? throw new InvalidOperationException($"{entry}来源浮窗没有记录展开方向");
        double gap = DesignTokens.PopupRatingSourcesArrowMargin;
        var bounds = RequireRatingSourcesPlacementBounds(entry, body.Width, body.Height);

        RequireSmoke(body.Left >= bounds.Left - .5 && body.Top >= bounds.Top - .5
            && body.Right <= bounds.Right + .5 && body.Bottom <= bounds.Bottom + .5,
            $"{entry}来源浮窗越出窗口安全区或显示器工作区: body={body}, bounds={bounds}, "
            + $"root={_root.ActualWidth}x{_root.ActualHeight}, 产品定位边界={_ratingSources.PlacementBoundsForAcceptance}");

        // 理想位置只由展开方向与 arrowMargin 决定；可见约束再逐轴夹取，断言与实际主体逐轴比对。
        double centerX = (anchor.Left + anchor.Right) / 2;
        double centerY = (anchor.Top + anchor.Bottom) / 2;
        var ideal = placement switch
        {
            FlyoutPlacementMode.Top => new Rect(centerX - body.Width / 2, anchor.Top - gap - body.Height,
                body.Width, body.Height),
            FlyoutPlacementMode.Left => new Rect(anchor.Left - gap - body.Width, centerY - body.Height / 2,
                body.Width, body.Height),
            _ => new Rect(centerX - body.Width / 2, anchor.Bottom + gap, body.Width, body.Height),
        };
        var expected = new Rect(
            Math.Max(bounds.Left, Math.Min(ideal.X, bounds.Right - body.Width)),
            Math.Max(bounds.Top, Math.Min(ideal.Y, bounds.Bottom - body.Height)),
            body.Width, body.Height);
        RequireSmoke(Math.Abs(body.X - expected.X) <= 1 && Math.Abs(body.Y - expected.Y) <= 1,
            $"{entry}来源浮窗位置 {body} 与可见约束下的期望位置 {expected} 不符(ideal={ideal}, bounds={bounds})");

        bool clampedX = Math.Abs(expected.X - ideal.X) > .5;
        bool clampedY = Math.Abs(expected.Y - ideal.Y) > .5;
        if (placement is FlyoutPlacementMode.Top or FlyoutPlacementMode.Bottom)
        {
            if (!clampedY)
            {
                double actualGap = placement == FlyoutPlacementMode.Bottom
                    ? body.Top - anchor.Bottom
                    : anchor.Top - body.Bottom;
                RequireSmoke(Math.Abs(actualGap - gap) <= 1, $"{entry}来源浮窗与入口间距 {actualGap}");
            }

            if (!clampedX)
            {
                RequireSmoke(Math.Abs((body.Left + body.Right) / 2 - centerX) <= 1, $"{entry}来源浮窗未居中对准入口");
            }
        }
        else
        {
            if (!clampedX)
            {
                RequireSmoke(Math.Abs(anchor.Left - body.Right - gap) <= 1, $"{entry}来源浮窗与入口间距 {anchor.Left - body.Right}");
            }

            if (!clampedY)
            {
                RequireSmoke(Math.Abs((body.Top + body.Bottom) / 2 - centerY) <= 1, $"{entry}来源浮窗未居中对准入口");
            }
        }

        return new RatingSourcesGeometry(body, bounds, ideal, expected, clampedX, clampedY);
    }

    /// <summary>窗口安全区与显示器工作区的可见交集（根坐标）；交集容不下浮窗时退回窗口安全区。</summary>
    /// <param name="entry">断言条目名。</param>
    /// <param name="width">浮窗主体实际宽。</param>
    /// <param name="height">浮窗主体实际高。</param>
    /// <returns>本次断言使用的定位边界。</returns>
    private Rect RequireRatingSourcesPlacementBounds(string entry, double width, double height)
    {
        double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
        var windowBounds = new Rect(edge, edge, _root.ActualWidth - edge * 2, _root.ActualHeight - edge * 2);
        var work = WorkAreaInRootForAcceptance();
        RequireSmoke(work != null, $"{entry}无法取得显示器工作区，来源浮窗可见范围无从核对");
        var visible = work!.Value;
        visible.Intersect(windowBounds);
        return visible.Width >= width && visible.Height >= height ? visible : windowBounds;
    }

    /// <summary>显示器工作区（屏幕 DIP）。</summary>
    /// <returns>工作区矩形。</returns>
    private Rect WorkAreaInScreenDips()
    {
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        return new Rect(work.X / scale, work.Y / scale, work.Width / scale, work.Height / scale);
    }

    /// <summary>客户区原点在屏幕上的位置（DIP）。</summary>
    /// <returns>屏幕坐标；取不到时返回 null。</returns>
    private Point? ClientOriginInScreenDips()
    {
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        if (!(scale > 0)) return null;
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (hwnd == IntPtr.Zero) return null;
        var origin = new NativePoint();
        if (!ClientToScreen(hwnd, ref origin)) return null;
        return new Point(origin.X / scale, origin.Y / scale);
    }

    /// <summary>工作区在根元素坐标系里的矩形（验收独立计算，不复用产品实现）。</summary>
    /// <returns>工作区矩形；查询失败时返回 null。</returns>
    private Rect? WorkAreaInRootForAcceptance()
    {
        if (_root.XamlRoot is not { } xamlRoot || !(xamlRoot.RasterizationScale > 0)) return null;
        if (ClientOriginInScreenDips() is not { } origin) return null;
        var work = WorkAreaInScreenDips();
        double offsetX = 0;
        double offsetY = 0;
        if (xamlRoot.Content is { } content && !ReferenceEquals(content, _root))
        {
            var offset = _root.TransformToVisual(content).TransformPoint(new Point(0, 0));
            offsetX = offset.X;
            offsetY = offset.Y;
        }

        return new Rect(work.X - origin.X - offsetX, work.Y - origin.Y - offsetY, work.Width, work.Height);
    }

    /// <summary>把验收窗口放到工作区内的固定起点（只有检查模式移动主窗口，产品运行不动窗口）。</summary>
    private void PlaceSmokeWindowInWorkArea()
    {
        // 起点默认距工作区左上角 24；PV_NATIVE_SMOKE_WINDOW_INSET 可指定另一个工作区内起点，用于
        // “换起点再跑一遍”的受控复验——断言与靠边用例照常执行，起点只决定常规情形的窗口位置。
        double inset = double.TryParse(Environment.GetEnvironmentVariable("PV_NATIVE_SMOKE_WINDOW_INSET"),
            out var requested) && requested >= 0 ? requested : 24;
        var work = WorkAreaInScreenDips();
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var size = AppWindow.Size;
        double width = size.Width / scale, height = size.Height / scale;
        RequireSmoke(width + inset * 2 <= work.Width && height + inset * 2 <= work.Height,
            $"显示器工作区 {work} 容不下验收窗口 {width}x{height}（起点内缩 {inset}），来源浮窗几何无法在工作区内验证");
        AppWindow.Move(new PointInt32(
            (int)Math.Round((work.X + inset) * scale), (int)Math.Round((work.Y + inset) * scale)));
    }

    /// <summary>把根元素坐标系里的点移到屏幕指定位置（靠边用例用它推窗口）。</summary>
    /// <param name="rootPoint">根坐标里的点。</param>
    /// <param name="screenPoint">目标屏幕位置（DIP）。</param>
    private void PlaceWindowForSmoke(Point rootPoint, Point screenPoint)
    {
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var origin = ClientOriginInScreenDips() ?? throw new InvalidOperationException("无法取得客户区屏幕原点");
        var position = AppWindow.Position;
        AppWindow.Move(new PointInt32(
            (int)Math.Round(position.X + (screenPoint.X - origin.X - rootPoint.X) * scale),
            (int)Math.Round(position.Y + (screenPoint.Y - origin.Y - rootPoint.Y) * scale)));
    }

    /// <summary>RATING-04 几何前提：主窗口完整位于显示器工作区内（靠边用例另行把它推出去）。</summary>
    /// <param name="stage">失败时的阶段名。</param>
    private void RequireWindowInsideWorkArea(string stage)
    {
        var work = WorkAreaInScreenDips();
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var size = AppWindow.Size;
        var position = AppWindow.Position;
        double left = position.X / scale, top = position.Y / scale;
        double right = left + size.Width / scale, bottom = top + size.Height / scale;
        RequireSmoke(left >= work.Left - .5 && top >= work.Top - .5
            && right <= work.Right + .5 && bottom <= work.Bottom + .5,
            $"{stage}:主窗口 {left:0},{top:0}-{right:0},{bottom:0} 未完整位于显示器工作区 {work}，"
            + "来源浮窗几何无法按规范验证");
    }

    /// <summary>控制栏 0 号评分槽位在根坐标系里的矩形（靠边用例据此推导窗口位置）。</summary>
    /// <returns>槽位矩形。</returns>
    private Rect ControlBarRatingAnchor()
    {
        var button = _controlBar.RatingZeroButton;
        return button.TransformToVisual(_root).TransformBounds(
            new Rect(0, 0, button.ActualWidth, button.ActualHeight));
    }

    /// <summary>
    /// RATING-04：主窗口部分越出显示器工作区时，来源浮窗仍完整可见并与可见约束边界对齐（防系统二次翻转）。
    /// 窗口位置由工作区、窗口尺寸与浮窗外形推导，不依赖具体分辨率；覆盖四边与双轴夹取，
    /// 每次关闭都核对共享状态，最后复位复验常规情形。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    private async Task RunRatingSourcesEdgeCasesAsync(List<string> checks)
    {
        double contentWidth = RatingSourcesLayout.ContentWidth;
        var longEntry = RatingSourcesLayout.MeasureEntry(1000, 30, 30);
        double contentHeight = RatingSourcesLayout.ContentHeight([longEntry, longEntry]);
        var flyoutBorder = (Thickness)Application.Current.Resources["FlyoutBorderThemeThickness"];
        RequireSmoke(flyoutBorder == new Thickness(1),
            $"来源浮窗原生描边不是 1 DIP 均一描边: {flyoutBorder}");
        foreach (var (scale, width, height) in new[]
        {
            (1d, contentWidth + 2d, contentHeight + 2d),
            (1.25, contentWidth + 1.6d, contentHeight + 1.6d),
            (1.5, contentWidth + 8d / 3, contentHeight + 8d / 3),
            (1.75, contentWidth + 16d / 7, contentHeight + 16d / 7),
            (2d, contentWidth + 2d, contentHeight + 2d),
            (2.5, contentWidth + 2.4d, contentHeight + 2.4d),
        })
        {
            var size = WindowsRatingSourcesFlyout.MeasurePresenterSize(
                contentWidth, contentHeight, flyoutBorder, scale);
            RequireSmoke(Math.Abs(size.Width - width) < .0001 && Math.Abs(size.Height - height) < .0001,
                $"DPI={scale} 原生浮窗逐边取整不符: {size}");
        }
        var work = WorkAreaInScreenDips();
        var restore = AppWindow.Position;
        _main.Settings.LayoutMode = LayoutMode.Row;
        await Task.Delay(200);
        _root.UpdateLayout();

        // 1) 下缘外：入口顶部落到工作区下缘以下，浮窗的理想位置必越过工作区，只能整体上移到可见交集内。
        var anchor = ControlBarRatingAnchor();
        var origin = ClientOriginInScreenDips() ?? throw new InvalidOperationException("无法取得客户区屏幕原点");
        double beyondBottom = Math.Max(DesignTokens.PopupRatingSourcesArrowMargin * 2, work.Height * .05);
        PlaceWindowForSmoke(new Point(anchor.X, anchor.Top),
            new Point(origin.X + anchor.X, work.Bottom + beyondBottom));
        await Task.Delay(250);
        _root.UpdateLayout();
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen && _main.RatingSources.IsOpen, "下缘外来源浮窗打开");
        RequireSmoke(_ratingSources.LastPlacement == FlyoutPlacementMode.Top, "下缘外横排控制栏来源浮窗未向上展开");
        var bottom = await RequireRatingSourcesGeometryAsync("下缘外");
        RequireSmoke(bottom.ClampedY && !bottom.ClampedX,
            $"下缘外来源浮窗没有被工作区上移: body={bottom.Body}, ideal={bottom.Ideal}, bounds={bottom.Bounds}");
        _ratingSources.DismissNativeForAcceptance();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen,
            "下缘外来源浮窗关闭未同步共享状态");

        // 2) 右缘外：入口完整留在工作区内，浮窗主体必须向左平移到工作区内。
        AppWindow.Move(restore);
        await Task.Delay(250);
        _root.UpdateLayout();
        var center = ControlBarRatingAnchor();
        origin = ClientOriginInScreenDips() ?? throw new InvalidOperationException("无法取得客户区屏幕原点");
        double insideEdge = center.Width / 2 + 8;
        PlaceWindowForSmoke(new Point((center.Left + center.Right) / 2, center.Top + center.Height / 2),
            new Point(work.Right - insideEdge, origin.Y + center.Top + center.Height / 2));
        await Task.Delay(250);
        _root.UpdateLayout();
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen && _main.RatingSources.IsOpen, "右缘外来源浮窗打开");
        RequireSmoke(_ratingSources.LastPlacement == FlyoutPlacementMode.Top, "右缘外横排控制栏来源浮窗未向上展开");
        var right = await RequireRatingSourcesGeometryAsync("右缘外");
        RequireSmoke(right.ClampedX && !right.ClampedY,
            $"右缘外来源浮窗没有按工作区左移: body={right.Body}, ideal={right.Ideal}, bounds={right.Bounds}");
        _ratingSources.DismissNativeForAcceptance();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen,
            "右缘外来源浮窗关闭未同步共享状态");

        AppWindow.Move(restore);
        await Task.Delay(250);
        _root.UpdateLayout();
        var card = _filmstrip.CardFor(_main.CurrentFile!)
            ?? throw new InvalidOperationException("边缘验收缺少当前照片卡片");
        var cardButton = card.RatingZeroButton;
        Rect CardAnchor() => cardButton.TransformToVisual(_root).TransformBounds(
            new Rect(0, 0, cardButton.ActualWidth, cardButton.ActualHeight));
        var cardAnchor = CardAnchor();
        origin = ClientOriginInScreenDips() ?? throw new InvalidOperationException("无法取得客户区屏幕原点");
        PlaceWindowForSmoke(new Point(cardAnchor.X + cardAnchor.Width / 2, cardAnchor.Y),
            new Point(work.Left + bottom.Body.Width / 4, origin.Y + cardAnchor.Y));
        await Task.Delay(250);
        _root.UpdateLayout();
        new ButtonAutomationPeer(cardButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen, "左缘来源浮窗打开");
        var left = await RequireRatingSourcesGeometryAsync("左缘卡片");
        RequireSmoke(left.ClampedX, "左缘来源浮窗未横向夹取");
        _ratingSources.DismissNativeForAcceptance();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen, "左缘来源浮窗关闭");

        AppWindow.Move(restore);
        await Task.Delay(250);
        _root.UpdateLayout();
        cardAnchor = CardAnchor();
        origin = ClientOriginInScreenDips() ?? throw new InvalidOperationException("无法取得客户区屏幕原点");
        PlaceWindowForSmoke(new Point(cardAnchor.X, cardAnchor.Bottom),
            new Point(origin.X + cardAnchor.X,
                work.Top - DesignTokens.PopupRatingSourcesArrowMargin - bottom.Body.Height / 4));
        await Task.Delay(250);
        _root.UpdateLayout();
        new ButtonAutomationPeer(cardButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen, "上缘来源浮窗打开");
        var top = await RequireRatingSourcesGeometryAsync("上缘卡片");
        RequireSmoke(top.ClampedY, "上缘来源浮窗未纵向夹取");
        _ratingSources.DismissNativeForAcceptance();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen, "上缘来源浮窗关闭");

        AppWindow.Move(restore);
        await Task.Delay(250);
        _root.UpdateLayout();
        var cornerAnchor = ControlBarRatingAnchor();
        PlaceWindowForSmoke(new Point(cornerAnchor.X + cornerAnchor.Width / 2, cornerAnchor.Top),
            new Point(work.Left + insideEdge, work.Bottom + beyondBottom));
        await Task.Delay(250);
        _root.UpdateLayout();
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen, "左下双轴来源浮窗打开");
        var corner = await RequireRatingSourcesGeometryAsync("左下双轴");
        RequireSmoke(corner.ClampedX && corner.ClampedY,
            $"左下来源浮窗未同时夹取两轴: body={corner.Body}, ideal={corner.Ideal}, bounds={corner.Bounds}, "
            + $"work={WorkAreaInScreenDips()}, position={AppWindow.Position}, scale={_root.XamlRoot?.RasterizationScale}");
        _ratingSources.DismissNativeForAcceptance();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen, "左下双轴来源浮窗关闭");

        AppWindow.Move(restore);
        await Task.Delay(250);
        _root.UpdateLayout();
        RequireWindowInsideWorkArea("靠边用例复位");
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen && _main.RatingSources.IsOpen, "复位后来源浮窗重开");
        RequireSmoke(_ratingSources.LastPlacement == FlyoutPlacementMode.Top, "复位后横排控制栏来源浮窗未向上展开");
        var restored = await RequireRatingSourcesGeometryAsync("复位后横排控制栏");
        RequireSmoke(!restored.ClampedX && !restored.ClampedY,
            $"复位后来源浮窗仍被夹取: body={restored.Body}, ideal={restored.Ideal}, bounds={restored.Bounds}");
        checks.Add("PASS RATING-04 edge clamping: DPI-rounded size matches native Presenter; bottom/right/left/top and simultaneous two-axis constraints preserve exact expected placement; reset restores arrowMargin/centering and native close stays in sync");
    }

    /// <summary>RATING-04：真实冲突入口、原生来源浮窗、整组写入与关闭条件。</summary>
    private async Task RunRatingConflictChecksAsync(List<string> checks)
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "rating-conflict");
        const string conflictName = "conflict-rating-source-with-a-deliberately-long-name.jpg";
        var conflictPath = Path.Combine(folder, conflictName);
        var plainPath = Path.Combine(folder, "plain.jpg");
        var sidecarPath = Path.ChangeExtension(conflictPath, ".xmp");
        var checkerPath = Path.Combine(SmokeOutputDirectory, "fixtures", "single", "checker.jpg");
        await Task.Run(() =>
        {
            Directory.CreateDirectory(folder);
            CreateJpegWithEmbeddedRating(conflictPath, 2);
            File.Copy(checkerPath, plainPath, true);
            File.WriteAllBytes(sidecarPath, RatingPacket(4));
            File.SetAttributes(sidecarPath, FileAttributes.Normal);
        });

        var embeddedStore = XmpRatingStoreFactory.Create(new LocalFileRef(conflictPath));
        var embeddedBefore = await embeddedStore.ReadAsync();
        RequireSmoke(embeddedBefore.State == XmpRatingState.Rated && embeddedBefore.Value == 2,
            $"测试素材内嵌 XMP 不可读或不是 2 星: {embeddedBefore.State}/{embeddedBefore.Value}");
        var sidecarStore = XmpRatingStoreFactory.Create(new LocalFileRef(sidecarPath));
        var sidecarBefore = await sidecarStore.ReadAsync();
        RequireSmoke(sidecarBefore.State == XmpRatingState.Rated && sidecarBefore.Value == 4,
            $"测试素材 sidecar 不可读或不是 4 星: {sidecarBefore.State}/{sidecarBefore.Value}");

        await OpenFolderForSmokeAsync(folder);
        _main.Settings.LayoutMode = LayoutMode.Row;
        _root.UpdateLayout();
        await WaitForSmokeAsync(() => _main.FileVM.ThumbnailList.FilteredFiles.Count == 2, "评分冲突素材载入");
        // 行布局短列表：首卡横向居中，起点与共享胶片卡片几何一致。
        await WaitForSmokeAsync(() => _filmstrip.CardFor(_main.FileVM.ThumbnailList.FilteredFiles[0]) != null,
            "短列表首卡未实现", 10);
        _root.UpdateLayout();
        var shortFiles = _main.FileVM.ThumbnailList.FilteredFiles;
        var shortFirstCard = _filmstrip.CardFor(shortFiles[0])!;
        var shortViewportWidth = _filmstrip.VisibleViewport.ActualWidth;
        var expectedFirstX = FilmCardGeometry.ItemStart(FilmCardTier.Large, true, shortViewportWidth, shortFiles.Count);
        var actualFirstX = shortFirstCard.TransformToVisual(_filmstrip).TransformPoint(new Point(0, 0)).X;
        RequireSmoke(Math.Abs(actualFirstX - expectedFirstX) <= 1.5,
            $"行布局短列表首卡未横向居中: x={actualFirstX:0.##} expected={expectedFirstX:0.##} viewport={shortViewportWidth:0.##} count={shortFiles.Count}");
        var conflictFile = _main.FileVM.ThumbnailList.FilteredFiles.First(file => file.Name == conflictName);
        var plainFile = _main.FileVM.ThumbnailList.FilteredFiles.First(file => file.Name == "plain.jpg");
        _main.FileVM.ThumbnailList.SelectImageCommand(conflictFile);
        await WaitForSmokeAsync(() => ReferenceEquals(_main.CurrentFile, conflictFile), "打开冲突素材");
        await WaitForSmokeAsync(() => conflictFile.HasRatingConflict, "评分来源冲突未识别", 30);
        await WaitForSmokeAsync(() => _controlBar.RatingZeroGlyph == WindowsIcons.WarningGlyph,
            $"控制栏 0 号槽位未换成警示三角: {_controlBar.RatingZeroGlyph}", 10);
        RequireSmoke(_controlBar.RatingZeroColor == WindowsLayout.Token(DesignTokens.ColorStarConflict),
            $"警示三角颜色不是 color.star.conflict: {_controlBar.RatingZeroColor}");
        // RATING-07：0 号槽位取共享星级控件几何(主轴 rating.control.slot × 交叉轴控件厚度),换三角不改几何与命中区。
        var zero = _controlBar.RatingZeroButton;
        double slotMain = _isRowLayout ? zero.ActualWidth : zero.ActualHeight;
        double slotCross = _isRowLayout ? zero.ActualHeight : zero.ActualWidth;
        RequireSmoke(Math.Abs(slotMain - RatingControlGeometry.Slot) < 0.5
            && Math.Abs(slotCross - RatingControlGeometry.Thickness) < 0.5,
            $"冲突三角改变了控制栏 0 号槽位几何: {zero.ActualWidth}x{zero.ActualHeight}");

        int originalRating = conflictFile.Rating;
        // 夹取断言以窗口完整位于工作区内为前提供；靠边用例会自行把窗口推出工作区，测完复位。
        RequireWindowInsideWorkArea("评分冲突来源浮窗");
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen && _main.RatingSources.IsOpen, "控制栏来源浮窗打开");
        RequireSmoke(ReferenceEquals(_main.CurrentFile, conflictFile), "点击控制栏冲突三角切换了主图");
        RequireSmoke(conflictFile.Rating == originalRating, "点击控制栏冲突三角写了 0 星");
        RequireSmoke(_ratingSources.LastPlacement == FlyoutPlacementMode.Top, "横排控制栏来源浮窗未向上展开");
        await RequireRatingSourcesGeometryAsync("横排控制栏");
        RequireSmoke(Math.Abs(WindowsRatingSourcesFlyout.ContentWidth
                - (RatingSourcesLayout.EntryWidth + DesignTokens.PopupPadding * 2)) < 0.001,
            "来源浮窗总宽不是条目宽加两侧 popup.padding");
        RequireSmoke(_ratingSources.UsesDesktopAcrylic, "来源浮窗未使用原生 Desktop Acrylic 材质");
        RequireSmoke(_ratingSources.EntryViews.Count == 2, "来源浮窗没有列出内嵌与 sidecar 两个来源");
        foreach (var entry in _ratingSources.EntryViews)
        {
            RequireSmoke(entry.TwoLines && entry.Name.Text.Contains('…'), "长文件名未双行并中间省略");
            RequireSmoke(entry.Stars.Count == RatingSourcesLayout.SlotCount && entry.Stars.All(button =>
                button.Width == DesignTokens.PopupRatingSourcesSlot && button.Height == DesignTokens.PopupRatingSourcesSlot),
                "来源星排槽位与 popup.ratingSources.slot 不一致");
            entry.Container.UpdateLayout();
            var nameRect = entry.Name.TransformToVisual(entry.Container).TransformBounds(
                new Rect(0, 0, entry.Name.ActualWidth, entry.Name.ActualHeight));
            var metaRect = entry.Badge.TransformToVisual(entry.Container).TransformBounds(
                new Rect(0, 0, entry.Badge.ActualWidth, entry.Badge.ActualHeight));
            var starsRect = entry.Stars[0].TransformToVisual(entry.Container).TransformBounds(
                new Rect(0, 0, entry.Stars[0].ActualWidth, entry.Stars[0].ActualHeight));
            RequireSmoke(nameRect.Bottom <= starsRect.Top && metaRect.Bottom <= starsRect.Top,
                $"来源信息行与星排重叠: name={nameRect}, meta={metaRect}, stars={starsRect}");
        }
        var shortLayout = WindowsRatingSourcesFlyout.MeasureEntryLayout(
            _main.RatingSources.Items[0] with { Name = "a.jpg" });
        RequireSmoke(!shortLayout.TwoLines, "短文件名被错误改为双行");
        double shortHeight = DesignTokens.PopupRatingSourcesEntryPadding * 2 + RatingSourcesLayout.InfoHeight
            + DesignTokens.PopupRatingSourcesLabelGap + DesignTokens.PopupRatingSourcesSlot;
        RequireSmoke(Math.Abs(shortLayout.Height - shortHeight) < .01, "单线条目高度不符合令牌推导");

        await CheckSettingsPresentationStabilityAsync(checks);

        _ratingSources.DismissNativeForAcceptance();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen,
            "原生关闭未同步共享来源状态");

        _main.FileVM.ThumbnailList.SelectImageCommand(plainFile);
        await WaitForSmokeAsync(() => ReferenceEquals(_main.CurrentFile, plainFile), "切到非冲突照片");
        await WaitForSmokeAsync(() => _filmstrip.CardFor(conflictFile) != null, "冲突素材卡片未实现", 10);
        var card = _filmstrip.CardFor(conflictFile)!;
        RequireSmoke(card.RatingZeroGlyph == WindowsIcons.WarningGlyph, "胶片栏卡片 0 号槽位未换成警示三角");
        RequireSmoke(card.RatingZeroColor == WindowsLayout.Token(DesignTokens.ColorStarConflict), "胶片栏冲突三角颜色错误");
        new ButtonAutomationPeer(card.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen, "卡片来源浮窗打开");
        RequireSmoke(ReferenceEquals(_main.CurrentFile, plainFile), "点击非当前卡片冲突三角切换了主图");
        RequireSmoke(conflictFile.Rating == originalRating, "点击卡片冲突三角写了 0 星");
        RequireSmoke(_ratingSources.LastPlacement == FlyoutPlacementMode.Bottom, "卡片来源浮窗未默认向下展开");
        await RequireRatingSourcesGeometryAsync("卡片");

        _main.Settings.LayoutMode = LayoutMode.Col;
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen,
            "布局重排未关闭来源浮窗");
        _main.FileVM.ThumbnailList.SelectImageCommand(conflictFile);
        await WaitForSmokeAsync(() => ReferenceEquals(_main.CurrentFile, conflictFile), "列布局打开冲突素材");
        await WaitForSmokeAsync(() => _controlBar.RatingZeroGlyph == WindowsIcons.WarningGlyph, "列布局冲突三角");
        _root.UpdateLayout();
        await Task.Delay(200);
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen, "竖排控制栏来源浮窗打开");
        RequireSmoke(_ratingSources.LastPlacement == FlyoutPlacementMode.Left, "竖排控制栏来源浮窗未向左展开");
        await RequireRatingSourcesGeometryAsync("竖排控制栏");

        // 靠边夹取：同一二进制内把窗口推出工作区下缘/右缘各验一次，再复位复验；结束时浮窗仍打开（横排控制栏），
        // 后续整组写入直接在这个浮窗上继续。
        await RunRatingSourcesEdgeCasesAsync(checks);

        File.SetAttributes(sidecarPath, FileAttributes.ReadOnly);
        try
        {
            new ButtonAutomationPeer(_ratingSources.EntryViews[0].Stars[3]).Invoke();
            await Task.Delay(800);
            RequireSmoke(_ratingSources.IsOpen && _main.RatingSources.IsOpen && conflictFile.HasRatingConflict,
                "整组写入失败后来源浮窗未保留");
        }
        finally
        {
            File.SetAttributes(sidecarPath, FileAttributes.Normal);
        }

        if (!_ratingSources.IsOpen)
        {
            new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
            await WaitForSmokeAsync(() => _ratingSources.IsOpen, "写入前重新打开来源浮窗");
        }
        new ButtonAutomationPeer(_ratingSources.EntryViews[0].Stars[3]).Invoke();
        await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen
            && !conflictFile.HasRatingConflict, "成功且冲突解除后来源浮窗关闭", 30);
        var embeddedAfter = await embeddedStore.ReadAsync();
        var sidecarAfter = await sidecarStore.ReadAsync();
        RequireSmoke(embeddedAfter.Value == 3 && sidecarAfter.Value == 3, "条目点星未统一写入全部来源");
        await WaitForSmokeAsync(() => _controlBar.RatingZeroGlyph == WindowsIcons.ClearGlyph,
            "冲突解除后未恢复清零叉");
        _main.Settings.LayoutMode = LayoutMode.Row;
        checks.Add("PASS RATING-04: windowed Desktop Acrylic flyout lists all sources with token geometry and middle truncation; card/control directions with arrowMargin gap inside the window edgeMargin, failure retention, whole-group write convergence, native close synchronization, and layout close");
    }

    /// <summary>
    /// SETTINGS-05：设置展示影响分流回归。真实来源浮窗打开期间跨两个 2 秒内存探测周期，
    /// 再经真实设置 VM 注入诊断属性通知，按钮身份、浮窗锚点与开放态必须保持不变；
    /// 随后真实修改评分显隐与快捷键绑定，核对控制栏按影响位响应而不是静默不刷新。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    private async Task CheckSettingsPresentationStabilityAsync(List<string> checks)
    {
        // 周期内存探测重发的是缓存预算文本；共享分流必须把它们判成“无影响”，
        // 否则各端会被 2 秒一轮的诊断通知带着重建界面。
        foreach (var diagnostic in DiagnosticSettingsProperties)
        {
            RequireSmoke(SettingsViewModel.GetPresentationImpact(diagnostic) == SettingsChangeImpact.None,
                $"诊断属性 {diagnostic} 被共享分流登记为展示影响");
        }

        RequireSmoke(SettingsViewModel.GetPresentationImpact(null) == SettingsChangeImpact.All,
            "null 属性名(全部属性已变)未按全部刷新处理");

        var button = _controlBar.RatingZeroButton;
        var anchor = _ratingSources.AnchorRectForAcceptance;
        var glyph = _controlBar.RatingZeroGlyph;
        var commandButtons = _controlBar.CommandButtons;
        RequireSmoke(_ratingSources.IsOpen && _main.RatingSources.IsOpen, "稳定性检查前来源浮窗未打开");
        RequireSmoke(commandButtons.Count > 0, "稳定性检查前控制栏没有命令按钮");

        var impacts = new List<SettingsChangeImpact>();
        void OnImpact(SettingsChangeImpact impact) => impacts.Add(impact);
        _main.Settings.PresentationChanged += OnImpact;
        try
        {
            // 内存探测 2 秒一轮，每轮都会重发缓存预算文本；至少覆盖两个周期。
            var notifications = await WaitForPeriodicSettingsNotificationsAsync(2, "来源浮窗周期诊断");
            RequireSmoke(notifications >= 2, $"4.6s 内只收到 {notifications} 次周期设置通知，未覆盖两个周期");
            RequireSmoke(impacts.Count == 0, $"周期诊断发出了展示影响: {string.Join(", ", impacts)}");
            RequireStableRatingSurface(button, glyph, anchor, commandButtons, "周期诊断");

            foreach (var diagnostic in DiagnosticSettingsProperties)
            {
                NotifySettingsProperty(diagnostic);
                _root.UpdateLayout();
                await Task.Delay(120);
            }

            RequireSmoke(impacts.Count == 0, $"显式诊断通知发出了展示影响: {string.Join(", ", impacts)}");
            RequireStableRatingSurface(button, glyph, anchor, commandButtons, "显式诊断");
        }
        finally
        {
            _main.Settings.PresentationChanged -= OnImpact;
        }

        // 真实评分显隐变化必须经 Rating 影响位刷新控制栏与已实现卡片，并因锚点隐藏关闭来源浮窗。
        var ratingCard = _filmstrip.CardFor(_main.CurrentFile!)
            ?? throw new InvalidOperationException("SETTINGS-05 缺少当前照片卡片");
        RequireSmoke(ratingCard.StarsVisible, "ShowRating=true 时已实现卡片星级未显示");
        _main.Settings.ShowRating = false;
        try
        {
            await WaitForSmokeAsync(() => !_controlBar.RatingGroupVisible, "评分显隐变化未刷新控制栏", 10);
            await WaitForSmokeAsync(() => !ratingCard.StarsVisible, "关闭 ShowRating 后已实现卡片星级未收起", 10);
            await WaitForSmokeAsync(() => !_ratingSources.IsOpen && !_main.RatingSources.IsOpen,
                "评分组隐藏后来源浮窗未关闭", 10);
        }
        finally
        {
            _main.Settings.ShowRating = true;
        }

        await WaitForSmokeAsync(() => _controlBar.RatingGroupVisible, "恢复评分显隐后控制栏未刷新", 10);
        await WaitForSmokeAsync(() => ratingCard.StarsVisible, "恢复 ShowRating 后已实现卡片星级未显示", 10);

        // 真实快捷键子项变化必须经 Commands/InputBindings 影响位刷新命令提示;同名命令按钮就地保留实例(TOOLBAR-07)。
        var next = _main.Settings.Hotkeys.First(item => item.Command == "Next" && item.IsDisplay);
        var originalBinding = next.PrimaryHotkey;
        var originalCommands = _controlBar.CommandButtons;
        next.PrimaryHotkey = AppGesture.FromKey(new AppKeyGesture(GestureKey.D9, GestureModifiers.Control));
        try
        {
            await WaitForSmokeAsync(() => TooltipForCommand("Next").Contains("Ctrl+9", StringComparison.Ordinal),
                $"快捷键子项变化未刷新控制栏命令提示: {TooltipForCommand("Next")}", 10);
            var refreshed = _controlBar.CommandButtons;
            RequireSmoke(refreshed.Count == originalCommands.Count
                && refreshed.Select((button, index) => ReferenceEquals(button, originalCommands[index])).All(same => same),
                "快捷键子项变化重建了命令按钮,未就地刷新提示");
        }
        finally
        {
            next.PrimaryHotkey = originalBinding;
        }

        // 复原后重开来源浮窗，后续整组写入仍在真实浮层里验证。
        new ButtonAutomationPeer(_controlBar.RatingZeroButton).Invoke();
        await WaitForSmokeAsync(() => _ratingSources.IsOpen && _main.RatingSources.IsOpen,
            "稳定性检查后重开来源浮窗", 10);
        checks.Add("PASS SETTINGS-05: two 2s memory-probe cycles plus explicit notifications for four derived cache/budget properties and an unregistered name keep the rating button identity, flyout anchor and open state; real ShowRating and hotkey-binding changes refresh through the shared impact channel (command buttons keep identity, tooltip refreshed in place)");
    }

    /// <summary>周期内存探测与派生文本会重发的设置属性名：共享分流必须判为无展示影响。</summary>
    private static readonly string[] DiagnosticSettingsProperties =
    [
        nameof(SettingsViewModel.BitmapCacheCountInfo),
        nameof(SettingsViewModel.BitmapCacheCountInfoLevel),
        nameof(SettingsViewModel.PerformanceBudgetInfo),
        nameof(SettingsViewModel.PerformanceBudgetInfoLevel),
        "FutureDiagnosticText",
    ];

    /// <summary>
    /// 等待至少两个内存探测周期（默认 2 秒一轮）的设置属性通知，同时保证观察窗不短于 4.6 秒。
    /// 周期诊断是“设置文本重发但展示结构不变”的真实来源，回归用它做时间基准。
    /// </summary>
    /// <param name="required">需要观察到的通知次数。</param>
    /// <param name="stage">超时诊断阶段。</param>
    /// <returns>观察到的通知次数。</returns>
    private async Task<int> WaitForPeriodicSettingsNotificationsAsync(int required, string stage)
    {
        var notifications = 0;
        void OnSettingsProperty(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SettingsViewModel.BitmapCacheCountInfo))
            {
                notifications++;
            }
        }

        _main.Settings.PropertyChanged += OnSettingsProperty;
        try
        {
            var idle = Stopwatch.StartNew();
            while (idle.Elapsed < TimeSpan.FromSeconds(4.6) || notifications < required)
            {
                if (idle.Elapsed > TimeSpan.FromSeconds(12))
                {
                    throw new TimeoutException($"{stage}: 12s 内只收到 {notifications} 次周期设置通知");
                }

                await Task.Delay(100);
            }

            return notifications;
        }
        finally
        {
            _main.Settings.PropertyChanged -= OnSettingsProperty;
        }
    }

    /// <summary>经真实设置 VM 的属性通知注入变化（含未登记诊断名），由共享影响分流决定刷新范围。</summary>
    /// <param name="propertyName">属性名或诊断名。</param>
    private void NotifySettingsProperty(string propertyName) => _main.Settings.RaisePropertyChanged(propertyName);

    /// <summary>取控制栏某命令按钮当前的悬停提示。</summary>
    /// <param name="command">命令 id。</param>
    /// <returns>提示文本；按钮不存在时返回空串。</returns>
    private string TooltipForCommand(string command)
    {
        foreach (var entry in _controlBar.DescribeCommandButtons())
        {
            if (entry.Command == command)
            {
                return entry.Tooltip;
            }
        }

        return string.Empty;
    }

    /// <summary>诊断通知前后必须保持的评分入口与来源浮窗状态。</summary>
    /// <param name="button">检查开始时抓取的 0 号评分按钮。</param>
    /// <param name="glyph">检查开始时的 0 号槽位字形。</param>
    /// <param name="anchor">检查开始时的浮窗锚点矩形。</param>
    /// <param name="commandButtons">检查开始时的命令按钮实例。</param>
    /// <param name="stage">失败时的阶段名。</param>
    private void RequireStableRatingSurface(Button button, string glyph, Rect anchor,
        IReadOnlyList<Button> commandButtons, string stage)
    {
        RequireSmoke(ReferenceEquals(_controlBar.RatingZeroButton, button), $"{stage}后评分 0 号按钮被重建");
        RequireSmoke(_controlBar.RatingZeroGlyph == glyph, $"{stage}后评分 0 号槽位字形变化");
        RequireSmoke(_ratingSources.IsOpen && _main.RatingSources.IsOpen, $"{stage}关闭了来源浮窗");
        RequireSmoke(_ratingSources.TryGetAnchorBoundsForAcceptance(out var current),
            $"{stage}后无法重新计算来源浮窗锚点");
        RequireSmoke(Math.Abs(current.X - anchor.X) <= .5 && Math.Abs(current.Y - anchor.Y) <= .5
            && Math.Abs(current.Width - anchor.Width) <= .5 && Math.Abs(current.Height - anchor.Height) <= .5,
            $"{stage}后浮窗锚点漂移: {current} != {anchor}");
        var refreshed = _controlBar.CommandButtons;
        RequireSmoke(refreshed.Count == commandButtons.Count,
            $"{stage}后命令按钮数量变化: {commandButtons.Count} -> {refreshed.Count}");
        for (var index = 0; index < refreshed.Count; index++)
        {
            RequireSmoke(ReferenceEquals(refreshed[index], commandButtons[index]), $"{stage}后重建了命令按钮");
        }
    }

    /// <summary>
    /// SETTINGS-05：真实筛选条下拉在周期诊断与显式诊断通知期间保持展开，下拉内容不被重建。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    private async Task RunSettingsDiagnosticChecksAsync(List<string> checks)
    {
        await Task.Delay(200);
        _root.UpdateLayout();
        var entry = _filterBar.SortEntry;
        var menu = _filterBar.SortMenu;
        var items = menu.Items.ToArray();
        string CheckedState() => string.Concat(items.Select(item => item is ToggleMenuFlyoutItem { IsChecked: true } ? '1' : '0'));
        var selected = CheckedState();
        RequireSmoke(entry.Focus(FocusState.Programmatic), "排序入口无法取得焦点");
        await Task.Delay(100);
        menu.ShowAt(entry);
        await WaitForSmokeAsync(() => menu.IsOpen, "排序菜单未展开", 10);
        try
        {
            var notifications = await WaitForPeriodicSettingsNotificationsAsync(2, "筛选菜单周期诊断");
            foreach (var diagnostic in DiagnosticSettingsProperties)
            {
                NotifySettingsProperty(diagnostic);
            }

            await Task.Delay(200);
            _root.UpdateLayout();
            RequireSmoke(notifications >= 2, $"菜单展开期间只收到 {notifications} 次周期设置通知，未覆盖两个周期");
            RequireSmoke(menu.IsOpen, "周期诊断关闭了筛选菜单");
            RequireSmoke(menu.Items.Count == items.Length && menu.Items.Select((item, index) => ReferenceEquals(item, items[index])).All(same => same)
                && CheckedState() == selected,
                "诊断通知重建了筛选菜单内容或改变选中项");
        }
        finally
        {
            menu.Hide();
        }

        await WaitForSmokeAsync(() => !menu.IsOpen, "排序菜单未收起", 10);
        checks.Add($"PASS SETTINGS-05 filter menu: real MenuFlyout ({_filterBar.Mode}) stays open with unchanged items and selection across two 2s memory-probe cycles and explicit diagnostic notifications");
    }

    /// <summary>
    /// FILTER-03/04/07/08：排序与方向以勾选表达组内互斥；星级菜单由快捷区、分隔线与多选区组成；
    /// 行布局三枚自然宽按钮均带下拉箭头，列布局单胶囊双行条件 / 张数并带下拉尖；
    /// 点选、共享状态变化与菜单重开都把勾选回填到全部既有菜单项。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    private async Task RunFilterBarChecksAsync(List<string> checks)
    {
        var filter = _main.FileVM.FilterBar;
        var previousFilters = filter.SelectedRatingFilters.ToArray();
        var previousSortMode = filter.SortMode;
        var previousSortOrder = filter.SortOrder;
        try
        {
            filter.SelectedRatingFilters = new HashSet<string>(StringComparer.Ordinal);
            await Task.Delay(80);
            _root.UpdateLayout();

            var quickOptions = filter.DesktopRatingQuickFilters;
            var multiOptions = filter.DesktopRatingMultiFilters;
            var quickKeys = quickOptions.Select(option => option.Key).ToArray();
            var multiKeys = multiOptions.Select(option => option.Key).ToArray();
            int QuickIndex(string key) => Array.IndexOf(quickKeys, key);
            int MultiIndex(string key) => Array.IndexOf(multiKeys, key);
            bool SameSet(IReadOnlySet<string> actual, IEnumerable<string> expected)
            {
                var wanted = expected.ToArray();
                return actual.Count == wanted.Length && wanted.All(actual.Contains);
            }

            var quick = _filterBar.RatingQuickItems;
            var multi = _filterBar.RatingMultiItems;
            RequireSmoke(quick.Count == quickOptions.Count && multi.Count == multiOptions.Count,
                $"星级菜单快捷区或多选区项数不符: {quick.Count}/{multi.Count}");
            CheckRatingMenuCounts(filter);
            RequireSmoke(quick.Concat(multi).All(item => item.Icon != null), "星级菜单项缺少语义图标");
            int allQuickIndex = QuickIndex(PhotoListProjection.AllRatings);
            int gte3QuickIndex = QuickIndex("Gte3");
            int gte4QuickIndex = QuickIndex("Gte4");
            RequireSmoke(allQuickIndex >= 0 && gte3QuickIndex >= 0 && gte4QuickIndex >= 0,
                "星级快捷区缺少全部或星级以上预设");
            RequireSmoke(quick[allQuickIndex].IsChecked
                && quick.Where((_, index) => index != allQuickIndex).All(item => !item.IsChecked)
                && multi.All(item => !item.IsChecked), "星级菜单初始未只勾选「全部」");

            var natural = _filterBar.SegmentNaturalWidths;
            double rowGap = WideFilterLayout.Gap;
            var rowFrames = _filterBar.ComputeFrames(true, 1000);
            RequireSmoke(rowFrames.Mode == FilterControlMode.Segmented
                && Math.Abs(rowFrames.Control.Height - WideFilterLayout.RowHeight) < 0.001
                && Math.Abs(rowFrames.Sort.Height - WideFilterLayout.RowHeight) < 0.001
                && Math.Abs(rowFrames.Sort.Width - natural.Sort) < 0.001
                && Math.Abs(rowFrames.Order.Width - natural.Order) < 0.001
                && Math.Abs(rowFrames.Rating.Width - natural.Rating) < 0.001
                && Math.Abs(rowFrames.Order.X - (natural.Sort + rowGap)) < 0.001
                && Math.Abs(rowFrames.Rating.X - (natural.Sort + rowGap + natural.Order + rowGap)) < 0.001
                && Math.Abs(rowFrames.Control.Width
                    - (natural.Sort + natural.Order + natural.Rating + rowGap * 2)) < 0.001
                && (Math.Abs(natural.Sort - natural.Order) > 0.001
                    || Math.Abs(natural.Order - natural.Rating) > 0.001),
                "顶栏筛选不是三枚自然宽按钮: "
                + $"{rowFrames.Sort.Width}/{rowFrames.Order.Width}/{rowFrames.Rating.Width} gap={rowGap}");
            bool showsSimilarityToggle = WindowsFilterBar.ShowsSimilarityToggle;
            if (showsSimilarityToggle)
            {
                RequireSmoke(Math.Abs(rowFrames.Toggle.Height - WideFilterLayout.RowHeight) < 0.001
                    && Math.Abs(rowFrames.Toggle.X - (rowFrames.Control.MaxX + rowGap)) < 0.001,
                    $"行布局相似聚类开关不是 {WideFilterLayout.RowHeight:0} 高紧随按钮组: {rowFrames.Toggle}");
            }

            var fallbackFrames = _filterBar.ComputeFrames(true, 120);
            RequireSmoke(fallbackFrames.Mode == FilterControlMode.Capsule
                && Math.Abs(fallbackFrames.Control.Height - WideFilterLayout.RowHeight) < 0.001
                && Math.Abs(fallbackFrames.Control.Width - natural.Rating) < 0.001
                && fallbackFrames.Sort.Width < 0.001 && fallbackFrames.Rating.Width < 0.001,
                $"行布局窄宽未回退为自然宽单行胶囊: {fallbackFrames.Mode} {fallbackFrames.Control}");

            var capsuleFrames = _filterBar.ComputeFrames(false, MainScreenLayout.FileBarContentWidth);
            RequireSmoke(capsuleFrames.Mode == FilterControlMode.Capsule
                && Math.Abs(capsuleFrames.Control.Width - FilmCardGeometry.Width(FilmCardTier.Large)) < 0.001
                && Math.Abs(capsuleFrames.Control.Height - WideFilterLayout.ColumnHeight) < 0.001,
                $"左栏筛选不是固定 {FilmCardGeometry.Width(FilmCardTier.Large):0}×{WideFilterLayout.ColumnHeight:0} 单胶囊: {capsuleFrames.Control.Width}×{capsuleFrames.Control.Height}");

            string expectedCount = Strings.Format.PhotoCount(filter.FilteredCount);
            RequireSmoke(_filterBar.FilteredCountText == expectedCount
                && _filterBar.RatingAutomationName.Contains(expectedCount, StringComparison.Ordinal),
                $"筛选结果张数未同步: {_filterBar.FilteredCountText}, expected={expectedCount}");
            RequireSmoke(_filterBar.FilteredCountLabel.FontSize == DesignTokens.FilterCountFontSize
                && ReferenceEquals(_filterBar.FilteredCountLabel.Foreground,
                    Application.Current.Resources["TextFillColorSecondaryBrush"]),
                "筛选张数未使用较小字号与次级文字色");

            // FILTER-04/08：单胶囊左侧条件 / 张数、右侧保留下拉尖；行布局为单行，列布局为双行。
            var capsuleGrid = (Grid)_filterBar.CapsuleEntry.Content;
            var capsuleBody = (Grid)capsuleGrid.Children[0];
            var capsuleLabel = capsuleBody.Children.OfType<TextBlock>().ElementAt(0);
            var capsuleCount = capsuleBody.Children.OfType<TextBlock>().ElementAt(1);
            var chevron = _filterBar.CapsuleChevron;
            var chevronSlot = _filterBar.CapsuleChevronSlot;
            double chevronColumnWidth = DesignTokens.FilterCapsuleChevronGap + DesignTokens.DropdownChevronSize;
            RequireSmoke(capsuleGrid.ColumnDefinitions.Count == 2
                && capsuleGrid.ColumnDefinitions[0].Width.IsStar
                && capsuleGrid.ColumnDefinitions[0].Width.Value == 1
                && capsuleGrid.ColumnDefinitions[1].Width.IsAbsolute
                && Math.Abs(capsuleGrid.ColumnDefinitions[1].Width.Value - chevronColumnWidth) < 0.001
                && capsuleGrid.Children.Count == 2
                && ReferenceEquals(capsuleGrid.Children[0], capsuleBody)
                && ReferenceEquals(capsuleGrid.Children[1], chevronSlot)
                && ReferenceEquals(chevronSlot.Children.OfType<FontIcon>().Single(), chevron),
                "单胶囊内容不是左侧正文 + 右侧合并下拉尖列两列布局");
            RequireSmoke(Math.Abs(capsuleGrid.Margin.Left - DesignTokens.DropdownPaddingLeft) < 0.001
                && Math.Abs(capsuleGrid.Margin.Right - DesignTokens.DropdownChevronRightInset) < 0.001
                && _filterBar.CapsuleEntry.Margin == new Thickness(0)
                && _filterBar.CapsuleEntry.BorderThickness == new Thickness(0),
                "单胶囊水平内边距未直接对齐下拉令牌或入口未清零透明描边");
            RequireSmoke(capsuleBody.Children.Count == 2
                && capsuleBody.VerticalAlignment == VerticalAlignment.Center
                && capsuleLabel.Text == filter.RatingFilterLabel
                && capsuleLabel.FontSize == DesignTokens.DropdownFontSize
                && capsuleLabel.TextAlignment == TextAlignment.Left
                && capsuleLabel.TextWrapping == TextWrapping.NoWrap
                && capsuleLabel.TextTrimming == TextTrimming.CharacterEllipsis
                && ReferenceEquals(capsuleLabel.Foreground,
                    Application.Current.Resources["TextFillColorPrimaryBrush"]),
                "单胶囊条件文字不是左对齐单行且可截断");
            if (_main.IsRowLayout)
            {
                RequireSmoke(capsuleBody.RowDefinitions.Count == 0
                    && capsuleBody.ColumnDefinitions.Count == 2
                    && Grid.GetRow(capsuleLabel) == 0 && Grid.GetColumn(capsuleLabel) == 0
                    && Grid.GetRow(capsuleCount) == 0 && Grid.GetColumn(capsuleCount) == 1
                    && capsuleCount.TextAlignment == TextAlignment.Right
                    && Math.Abs(capsuleCount.Margin.Left - DesignTokens.FilterCountSpacing) < 0.001,
                    "行布局窄宽回退胶囊不是单行左条件、右张数");
            }
            else
            {
                RequireSmoke(capsuleBody.RowDefinitions.Count == 2
                    && capsuleBody.ColumnDefinitions.Count == 1
                    && Math.Abs(capsuleBody.RowSpacing - DesignTokens.FilterCapsuleLineGap) < 0.001
                    && Grid.GetRow(capsuleLabel) == 0 && Grid.GetColumn(capsuleLabel) == 0
                    && Grid.GetRow(capsuleCount) == 1 && Grid.GetColumn(capsuleCount) == 0
                    && capsuleCount.TextAlignment == TextAlignment.Left
                    && Math.Abs(capsuleCount.Margin.Left) < 0.001,
                    "列布局单胶囊不是双行左对齐条件 / 张数");
            }
            RequireSmoke(capsuleCount.Text == expectedCount
                && capsuleCount.FontSize == DesignTokens.FilterCountFontSize
                && capsuleCount.TextTrimming == TextTrimming.None
                && ReferenceEquals(capsuleCount.Foreground,
                    Application.Current.Resources["TextFillColorSecondaryBrush"]),
                "单胶囊张数不是不截断的次级文字");
            RequireSmoke(chevron.Glyph == WindowsIcons.ChevronDownGlyph
                && chevron.Glyph == IconCatalog.FluentGlyph(IconCatalog.CommonChevronDown)
                && chevron.FontFamily.Source == WindowsIcons.FontFamilyForGlyph(chevron.Glyph)
                && chevron.FontSize == DesignTokens.DropdownChevronSize
                && chevron.HorizontalAlignment == HorizontalAlignment.Center
                && chevron.VerticalAlignment == VerticalAlignment.Center
                && Math.Abs(chevron.Margin.Left + 2) < 0.001
                && Math.Abs(chevronSlot.Width - DesignTokens.DropdownChevronSize) < 0.001
                && Math.Abs(chevronSlot.Height - DesignTokens.DropdownChevronSize) < 0.001
                && chevronSlot.HorizontalAlignment == HorizontalAlignment.Right
                && chevronSlot.VerticalAlignment == VerticalAlignment.Center
                && Grid.GetColumn(chevronSlot) == 1
                && chevronSlot.Margin == new Thickness(0),
                "单胶囊右侧不是 9×9 布局槽右对齐于合并箭头列的 common.chevronDown 下拉尖");
            RequireSmoke(chevron.Foreground is SolidColorBrush chevronBrush
                && chevronBrush.Color == WindowsLayout.Token(DesignTokens.ColorDropdownChevron),
                "下拉尖未使用 dropdown.chevron 色彩");
            RequireSmoke(_filterBar.CapsuleRatingLabel == filter.RatingFilterLabel,
                $"单按钮左侧不是当前筛选条件: {_filterBar.CapsuleRatingLabel}");

#if PHOTOVIEWER_DINO
            // FILTER-06 / TOOLBAR-10：相似聚类开关与玻璃胶囊同套外观，水平内边距取 filter.toggle.paddingX。
            var similarityToggle = _filterBar.SimilarityToggle;
            RequireSmoke(Math.Abs(similarityToggle.Padding.Left - DesignTokens.FilterTogglePaddingX) < 0.001
                && Math.Abs(similarityToggle.Padding.Right - DesignTokens.FilterTogglePaddingX) < 0.001
                && similarityToggle.BorderThickness == new Thickness(DesignTokens.ShellGlassBorderWidth)
                && similarityToggle.BackgroundSizing == BackgroundSizing.OuterBorderEdge,
                $"相似聚类开关水平内边距不是 filter.toggle.paddingX: {similarityToggle.Padding}");
            var toggleGlass = WindowsControlStyles.GlassBrushOf(similarityToggle);
            var toggleState = WindowsControlStyles.GlassToggleState(similarityToggle);
            bool checkedState = similarityToggle.IsChecked == true;
            var transparent = global::Windows.UI.Color.FromArgb(0, 0, 0, 0);
            var expectedToggleNormal = checkedState
                ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedBackground)
                : transparent;
            var expectedToggleHover = checkedState
                ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedHoverBackground)
                : WindowsLayout.Token(DesignTokens.ColorMenuItemHover);
            var expectedTogglePressed = checkedState
                ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedPressedBackground)
                : WindowsLayout.Token(DesignTokens.ColorMenuItemPressed);
            var expectedToggleFallback = checkedState
                ? WindowsLayout.Token(DesignTokens.ColorFilterToggleCheckedBackground)
                : WindowsLayout.Token(DesignTokens.ColorToolbarButtonTintWindows, DesignTokens.ShellGlassButtonTintOpacityWindows);
            RequireSmoke(toggleGlass is not null
                && ReferenceEquals(similarityToggle.Background, toggleGlass)
                && ToggleBackgroundsShareGlass(similarityToggle, toggleGlass)
                && similarityToggle.BorderBrush is SolidColorBrush toggleRing && toggleRing.Color.A == 0
                && toggleState is { } toggleSnapshot
                && ReferenceEquals(toggleSnapshot.Brush, toggleGlass)
                && toggleSnapshot.Variant == (checkedState
                    ? WindowsGlassHighlightVariant.AccentBlue
                    : WindowsGlassHighlightVariant.Neutral)
                && Math.Abs(toggleGlass.Saturation - (float)DesignTokens.ShellGlassButtonVibrancySaturation) < 0.001f
                && toggleGlass.FallbackColor == expectedToggleFallback
                && toggleSnapshot.Normal == expectedToggleNormal
                && toggleSnapshot.Hover == expectedToggleHover
                && toggleSnapshot.Pressed == expectedTogglePressed
                && GlassLuminance(toggleSnapshot.Normal) < GlassLuminance(toggleSnapshot.Hover)
                && GlassLuminance(toggleSnapshot.Hover) < GlassLuminance(toggleSnapshot.Pressed),
                "相似聚类开关未使用单一玻璃画刷、1 点透明描边与单 pass 矩阵底材，或未选中态透明叠加 color.menu.item.* / 选中态 color.filter.toggle.checked.* 状态色、高光变体与勾选态不符");
            checks.Add("PASS FILTER-06/TOOLBAR-10: the AI similarity toggle keeps filter.toggle.paddingX on both sides, one WindowsGlassBrush across all eight background keys, a transparent 1-DIP ring, a single-pass color-matrix base with color.toolbar.button.tint@windows × shell.glass.button.tint.opacity@windows and shell.glass.button.vibrancy.saturation, an unchecked transparent state overlay with color.menu.item.hover/pressed and checked tint from color.filter.toggle.checked.* with brightening hover and pressed states, and switches between Neutral and AccentBlue highlights with the checked state");
#endif

            // FILTER-04/08：行布局三枚按钮均为单行，右侧带下拉箭头；星级按钮左条件、右张数。
            foreach (var segmentEntry in new[]
            {
                _filterBar.SegmentSortEntry,
                _filterBar.SegmentOrderEntry,
                _filterBar.SegmentRatingEntry,
            })
            {
                var grid = (Grid)segmentEntry.Content;
                var entrySlot = grid.Children.OfType<Grid>().Single();
                var entryChevron = entrySlot.Children.OfType<FontIcon>().Single();
                RequireSmoke(Math.Abs(segmentEntry.CornerRadius.TopLeft - WideFilterLayout.RowHeight / 2) < 0.001
                    && segmentEntry.BorderThickness == new Thickness(0)
                    && entryChevron.Glyph == WindowsIcons.ChevronDownGlyph
                    && Grid.GetColumn(entrySlot) == grid.ColumnDefinitions.Count - 1
                    && grid.ColumnDefinitions[^1].Width.IsAbsolute
                    && Math.Abs(grid.ColumnDefinitions[^1].Width.Value - chevronColumnWidth) < 0.001
                    && Math.Abs(entrySlot.Width - DesignTokens.DropdownChevronSize) < 0.001
                    && Math.Abs(entrySlot.Height - DesignTokens.DropdownChevronSize) < 0.001
                    && entrySlot.HorizontalAlignment == HorizontalAlignment.Right
                    && entrySlot.Margin == new Thickness(0),
                    $"行布局按钮不是 {WideFilterLayout.RowHeight:0} 高胶囊且带 common.chevronDown 合并箭头列: {segmentEntry.Name}");
            }
            RequireSmoke(natural.Sort >= DesignTokens.FilterSegmentMinWidth - 0.001
                && natural.Order >= DesignTokens.FilterSegmentMinWidth - 0.001,
                $"排序与方向分段窄于 filter.segment.minWidth: {natural.Sort}/{natural.Order}");
            var ratingGrid = (Grid)_filterBar.SegmentRatingEntry.Content;
            var ratingLabel = ratingGrid.Children.OfType<TextBlock>().ElementAt(0);
            var ratingCount = ratingGrid.Children.OfType<TextBlock>().ElementAt(1);
            var ratingChevronSlot = ratingGrid.Children.OfType<Grid>().Single();
            var ratingChevron = ratingChevronSlot.Children.OfType<FontIcon>().Single();
            RequireSmoke(ratingGrid.ColumnDefinitions.Count == 3
                && ratingGrid.RowDefinitions.Count == 0
                && ratingGrid.Children.Count == 3
                && Grid.GetColumn(ratingLabel) == 0
                && Grid.GetColumn(ratingCount) == 1
                && Grid.GetColumn(ratingChevronSlot) == 2
                && Math.Abs(ratingChevronSlot.Width - DesignTokens.DropdownChevronSize) < 0.001
                && Math.Abs(ratingChevronSlot.Height - DesignTokens.DropdownChevronSize) < 0.001
                && ratingLabel.Text == filter.RatingFilterLabel
                && ratingLabel.TextAlignment == TextAlignment.Left
                && ratingCount.Text == expectedCount
                && ratingCount.FontSize == DesignTokens.FilterCountFontSize
                && ratingCount.TextAlignment == TextAlignment.Right
                && ratingCount.TextTrimming == TextTrimming.None
                && Math.Abs(ratingCount.Margin.Left - DesignTokens.FilterCountSpacing) < 0.001,
                "顶栏星级按钮不是单行左条件、右张数与下拉箭头布局槽");

            // 菜单结构：星级段为快捷区 + 分隔线 + 多选区；单胶囊依次内联排序、方向、星级两组。
            var segmentRatingMenu = _filterBar.SegmentRatingMenu;
            int ratingMenuItems = quickOptions.Count + 1 + multiOptions.Count;
            RequireSmoke(segmentRatingMenu.Items.Count == ratingMenuItems
                && segmentRatingMenu.Items[quickOptions.Count] is MenuFlyoutSeparator
                && segmentRatingMenu.Items.OfType<ToggleMenuFlyoutItem>().Count()
                    == quickOptions.Count + multiOptions.Count,
                $"星级菜单不是快捷区 + 分隔线 + 多选区: {segmentRatingMenu.Items.Count} 项");
            var capsuleMenu = _filterBar.CapsuleMenu;
            int capsuleToggles = filter.SortModes.Count + filter.SortOrders.Count
                + quickOptions.Count + multiOptions.Count;
            int separatorAfterSort = filter.SortModes.Count;
            int separatorAfterOrder = separatorAfterSort + 1 + filter.SortOrders.Count;
            int separatorAfterQuick = separatorAfterOrder + 1 + quickOptions.Count;
            RequireSmoke(capsuleMenu.Items.Count == capsuleToggles + 3
                && capsuleMenu.Items[separatorAfterSort] is MenuFlyoutSeparator
                && capsuleMenu.Items[separatorAfterOrder] is MenuFlyoutSeparator
                && capsuleMenu.Items[separatorAfterQuick] is MenuFlyoutSeparator
                && capsuleMenu.Items.OfType<ToggleMenuFlyoutItem>().Count() == capsuleToggles,
                $"单胶囊菜单不是四组三线: {capsuleMenu.Items.Count} 项");
            RequireSmoke(segmentRatingMenu.Items.Concat(capsuleMenu.Items).Concat(_filterBar.SortMenu.Items)
                    .All(item => item is not RadioMenuFlyoutItem),
                "筛选菜单仍出现圆点单选项");
            RequireSmoke(_filterBar.SegmentSortEntry.Flyout is MenuFlyout sortSegmentMenu
                && sortSegmentMenu.Placement == FlyoutPlacementMode.BottomEdgeAlignedLeft
                && _filterBar.SegmentOrderEntry.Flyout is MenuFlyout orderSegmentMenu
                && orderSegmentMenu.Placement == FlyoutPlacementMode.BottomEdgeAlignedLeft
                && segmentRatingMenu.Placement == FlyoutPlacementMode.BottomEdgeAlignedLeft
                && capsuleMenu.Placement == FlyoutPlacementMode.BottomEdgeAlignedLeft,
                "筛选下拉菜单未配置为沿入口左缘向下展开（BottomEdgeAlignedLeft）");

            // FILTER-03：快捷区组内互斥，并以对应集合覆盖多选区。
            ToggleFilterMenuItem(quick[gte3QuickIndex]);
            await WaitForSmokeAsync(() => SameSet(filter.SelectedRatingFilters, quickOptions[gte3QuickIndex].TargetKeys),
                "快捷项未应用三星以上集合");
            _root.UpdateLayout();
            RequireSmoke(quick[gte3QuickIndex].IsChecked && quick.Count(item => item.IsChecked) == 1,
                "快捷区未互斥勾选三星以上");
            for (var index = 0; index < multiOptions.Count; index++)
            {
                bool expected = quickOptions[gte3QuickIndex].TargetKeys.Contains(multiOptions[index].Key);
                RequireSmoke(multi[index].IsChecked == expected,
                    $"快捷项未同步多选区「{multiOptions[index].DisplayName}」: {multi[index].IsChecked} != {expected}");
            }

            RequireSmoke(_filterBar.RatingLabel == "三星以上" && _filterBar.CapsuleRatingLabel == "三星以上"
                && ratingLabel.Text == "三星以上" && capsuleLabel.Text == "三星以上",
                $"快捷项入口文案不符: {_filterBar.RatingLabel}/{_filterBar.CapsuleRatingLabel}");
            // FILTER-04：在列布局 90×44 单胶囊下核对 4 字快捷条件不被非整数 DPI 取整截断。
            var savedFilterLayout = _main.Settings.LayoutMode;
            if (_main.IsRowLayout)
            {
                _main.Settings.LayoutMode = LayoutMode.Col;
                await Task.Delay(80);
                _root.UpdateLayout();
            }
            try
            {
                RequireSmoke(!capsuleLabel.IsTextTrimmed && capsuleBody.ActualWidth >= 52 - 0.01,
                    $"列布局 90×44 单胶囊 4 字条件被截断或槽宽不足: trimmed={capsuleLabel.IsTextTrimmed}, bodyWidth={capsuleBody.ActualWidth:0.###}");
            }
            finally
            {
                if (_main.Settings.LayoutMode != savedFilterLayout)
                {
                    _main.Settings.LayoutMode = savedFilterLayout;
                    await Task.Delay(80);
                    _root.UpdateLayout();
                }
            }
            RequireSmoke(_filterBar.SegmentRatingQuickItems.Zip(_filterBar.CapsuleRatingQuickItems)
                    .All(pair => pair.First.IsChecked == pair.Second.IsChecked)
                && _filterBar.SegmentRatingMultiItems.Zip(_filterBar.CapsuleRatingMultiItems)
                    .All(pair => pair.First.IsChecked == pair.Second.IsChecked),
                "段菜单与单胶囊菜单的星级勾选不同步");

            // 重复点选当前快捷项：共享集合不变，勾选也必须保留。
            ToggleFilterMenuItem(quick[gte3QuickIndex]);
            await Task.Delay(80);
            RequireSmoke(quick[gte3QuickIndex].IsChecked
                && SameSet(filter.SelectedRatingFilters, quickOptions[gte3QuickIndex].TargetKeys),
                "重复点选当前快捷项取消了勾选或改变了条件");

            // 「全部」快捷项清空多选区。
            ToggleFilterMenuItem(quick[allQuickIndex]);
            await WaitForSmokeAsync(() => filter.SelectedRatingFilters.Count == 0, "快捷项全部清空条件");
            _root.UpdateLayout();
            RequireSmoke(quick[allQuickIndex].IsChecked && quick.Count(item => item.IsChecked) == 1
                && multi.All(item => !item.IsChecked) && _filterBar.RatingLabel == "全部",
                "「全部」快捷项未清空多选区");

            // 多选并集：先组成「多选」，匹配快捷语义后自动恢复对应勾选，再回到「全部」。
            int eq3Index = MultiIndex("Eq3");
            int eq4Index = MultiIndex("Eq4");
            int eq5Index = MultiIndex("Eq5");
            RequireSmoke(eq3Index >= 0 && eq4Index >= 0 && eq5Index >= 0, "多选区缺少数字档");
            ToggleFilterMenuItem(multi[eq3Index]);
            await WaitForSmokeAsync(() => SameSet(filter.SelectedRatingFilters, ["Eq3"]), "选择三星条件");
            RequireSmoke(quick.All(item => !item.IsChecked) && _filterBar.RatingLabel == "三星",
                $"单个数字档不应勾选快捷区: {_filterBar.RatingLabel}");
            ToggleFilterMenuItem(multi[eq4Index]);
            await WaitForSmokeAsync(() => SameSet(filter.SelectedRatingFilters, ["Eq3", "Eq4"]), "选择三星与四星");
            RequireSmoke(quick.All(item => !item.IsChecked) && _filterBar.RatingLabel == "多选",
                $"多选未显示多选摘要: {_filterBar.RatingLabel}");
            ToggleFilterMenuItem(multi[eq5Index]);
            await WaitForSmokeAsync(() => SameSet(filter.SelectedRatingFilters, ["Eq3", "Eq4", "Eq5"]),
                "三星至五星集合");
            _root.UpdateLayout();
            RequireSmoke(quick[gte3QuickIndex].IsChecked && quick.Count(item => item.IsChecked) == 1
                && _filterBar.RatingLabel == "三星以上" && _filterBar.CapsuleRatingLabel == "三星以上",
                "多选匹配快捷语义后未恢复三星以上勾选");
            ToggleFilterMenuItem(multi[eq3Index]);
            await WaitForSmokeAsync(() => SameSet(filter.SelectedRatingFilters, ["Eq4", "Eq5"]), "取消三星条件");
            _root.UpdateLayout();
            RequireSmoke(quick[gte4QuickIndex].IsChecked && quick.Count(item => item.IsChecked) == 1
                && _filterBar.RatingLabel == "四星以上",
                "取消三星后未切换到四星以上快捷项");
            ToggleFilterMenuItem(multi[eq4Index]);
            await WaitForSmokeAsync(() => SameSet(filter.SelectedRatingFilters, ["Eq5"]), "取消四星条件");
            RequireSmoke(quick.All(item => !item.IsChecked) && _filterBar.RatingLabel == "五星",
                "四星与五星不匹配快捷语义时应取消快捷勾选");
            ToggleFilterMenuItem(multi[eq5Index]);
            await WaitForSmokeAsync(() => filter.SelectedRatingFilters.Count == 0, "取消最后一个星级条件");
            _root.UpdateLayout();
            RequireSmoke(quick[allQuickIndex].IsChecked && multi.All(item => !item.IsChecked)
                && _filterBar.RatingLabel == "全部", "取消最后一个条件未回到「全部」");

            // 无星级 + 已拒绝：两个独立条件同时命中，不符合快捷语义时快捷区全部取消。
            ToggleFilterMenuItem(multi[MultiIndex("None")]);
            await WaitForSmokeAsync(() => filter.SelectedRatingFilters.Count == 1, "选择无星级条件");
            ToggleFilterMenuItem(multi[MultiIndex("Rejected")]);
            await WaitForSmokeAsync(() => filter.SelectedRatingFilters.Count == 2, "选择已拒绝条件");
            _root.UpdateLayout();
            string selectionText = filter.RatingFilterSelectionText;
            RequireSmoke(multi[MultiIndex("None")].IsChecked && multi[MultiIndex("Rejected")].IsChecked
                && quick.All(item => !item.IsChecked) && _filterBar.RatingLabel == "多选"
                && _filterBar.CapsuleRatingLabel == "多选"
                && selectionText == "无星级、已拒绝",
                $"多选条件文案或快捷区状态不符: {selectionText}/{_filterBar.RatingLabel}");
            RequireSmoke(_filterBar.RatingAutomationName.Contains(selectionText, StringComparison.Ordinal),
                "星级入口读屏名未包含完整条件");
            ToggleFilterMenuItem(quick[allQuickIndex]);
            await WaitForSmokeAsync(() => filter.SelectedRatingFilters.Count == 0, "全部快捷项清空多选条件");

            // 共享状态变化立即回填勾选；菜单重开时再校正一次（模拟系统翻转后的残留）。
            filter.SelectedRatingFilters = new HashSet<string>(StringComparer.Ordinal) { "Eq2" };
            await WaitForSmokeAsync(() => filter.SelectedRatingFilters.Count == 1, "直接写入星级条件");
            _root.UpdateLayout();
            int eq2Index = MultiIndex("Eq2");
            RequireSmoke(multi[eq2Index].IsChecked && quick.All(item => !item.IsChecked)
                && _filterBar.RatingLabel == "二星", "共享状态变化未回填星级勾选");
            RequireSmoke(_filterBar.FilteredCountText == Strings.Format.PhotoCount(filter.FilteredCount)
                && _filterBar.CapsuleRatingLabel == "二星",
                "共享状态变化后单按钮条件或张数未同步");
            var menu = _filterBar.RatingMenu;
            var entry = _filterBar.RatingEntry;
            quick[allQuickIndex].IsChecked = true;
            multi[eq2Index].IsChecked = false;
            menu.ShowAt(entry);
            await WaitForSmokeAsync(() => menu.IsOpen, "星级菜单未展开", 10);
            try
            {
                RequireSmoke(!quick[allQuickIndex].IsChecked && multi[eq2Index].IsChecked,
                    "菜单重开未按共享状态校正星级勾选");
                CheckRatingMenuCounts(filter);
                var expandedFill = WindowsLayout.Token(DesignTokens.ColorMenuItemPressed);
                RequireSmoke(entry.Background is WindowsGlassBrush
                    && WindowsControlStyles.CurrentGlassTintOf(entry) == expandedFill,
                    "筛选菜单展开期间入口未保持按下态");
            }
            finally
            {
                menu.Hide();
            }

            await WaitForSmokeAsync(() => !menu.IsOpen, "星级菜单未收起", 10);
            await WaitForSmokeAsync(
                () => entry.Background is WindowsGlassBrush
                    && WindowsControlStyles.CurrentGlassTintOf(entry) == global::Windows.UI.Color.FromArgb(0, 0, 0, 0),
                "筛选菜单关闭后入口未恢复常态");

            // 排序键/方向使用勾选表达组内互斥，段菜单与单胶囊菜单同步刷新。
            var segmentSort = _filterBar.SegmentSortItems;
            var capsuleSort = _filterBar.CapsuleSortItems;
            var segmentOrder = _filterBar.SegmentOrderItems;
            var capsuleOrder = _filterBar.CapsuleOrderItems;
            RequireSmoke(segmentSort.Count == filter.SortModes.Count && capsuleSort.Count == filter.SortModes.Count
                && segmentOrder.Count == filter.SortOrders.Count && capsuleOrder.Count == filter.SortOrders.Count
                && segmentSort.Concat(capsuleSort).Concat(segmentOrder).Concat(capsuleOrder)
                    .All(item => item.Icon != null),
                "排序菜单项数或语义图标不符");
            RequireSmoke(segmentSort.Count(item => item.IsChecked) == 1
                && capsuleSort.Count(item => item.IsChecked) == 1
                && segmentOrder.Count(item => item.IsChecked) == 1
                && capsuleOrder.Count(item => item.IsChecked) == 1,
                "排序键/方向勾选数不是各 1");
            RequireSmoke(segmentSort.Zip(capsuleSort).All(pair => pair.First.IsChecked == pair.Second.IsChecked)
                && segmentOrder.Zip(capsuleOrder).All(pair => pair.First.IsChecked == pair.Second.IsChecked),
                "段菜单与单胶囊菜单的排序勾选不同步");
            RequireSmoke(_filterBar.SortMenu.Items.All(item => item is not RadioMenuFlyoutItem)
                && _filterBar.CapsuleMenu.Items.All(item => item is not RadioMenuFlyoutItem),
                "排序菜单仍出现圆点单选项");

            int currentSort = filter.SortModes.FindIndex(option => (SortMode)option.Value == filter.SortMode);
            int nextSort = (currentSort + 1) % segmentSort.Count;
            var expectedSort = (SortMode)filter.SortModes[nextSort].Value;
            ToggleFilterMenuItem(segmentSort[nextSort]);
            await WaitForSmokeAsync(() => filter.SortMode == expectedSort, "切换排序方式");
            _root.UpdateLayout();
            RequireSmoke(segmentSort[nextSort].IsChecked && capsuleSort[nextSort].IsChecked
                && segmentSort.Count(item => item.IsChecked) == 1
                && capsuleSort.Count(item => item.IsChecked) == 1,
                "切换排序方式后勾选未互斥同步");
            ToggleFilterMenuItem(segmentSort[nextSort]);
            await Task.Delay(80);
            RequireSmoke(filter.SortMode == expectedSort && segmentSort[nextSort].IsChecked
                && capsuleSort[nextSort].IsChecked && segmentSort.Count(item => item.IsChecked) == 1,
                "重复点选当前排序项取消了勾选");

            int currentOrder = filter.SortOrders.FindIndex(option => (SortOrder)option.Value == filter.SortOrder);
            int nextOrder = (currentOrder + 1) % segmentOrder.Count;
            var expectedOrder = (SortOrder)filter.SortOrders[nextOrder].Value;
            ToggleFilterMenuItem(segmentOrder[nextOrder]);
            await WaitForSmokeAsync(() => filter.SortOrder == expectedOrder, "切换排序方向");
            _root.UpdateLayout();
            RequireSmoke(segmentOrder[nextOrder].IsChecked && capsuleOrder[nextOrder].IsChecked
                && segmentOrder.Count(item => item.IsChecked) == 1
                && capsuleOrder.Count(item => item.IsChecked) == 1,
                "切换排序方向后勾选未互斥同步");
            ToggleFilterMenuItem(segmentOrder[nextOrder]);
            await Task.Delay(80);
            RequireSmoke(filter.SortOrder == expectedOrder && segmentOrder[nextOrder].IsChecked
                && capsuleOrder[nextOrder].IsChecked && segmentOrder.Count(item => item.IsChecked) == 1,
                "重复点选当前排序方向取消了勾选");

            checks.Add($"PASS FILTER-03/04/07/08: row uses three independent natural-width buttons at the shared gap with a common.chevronDown each, falling back to a single-line capsule of the same height, while the column uses one card-width filter capsule with vertical two-line condition/count content and a common.chevronDown at the right inset; rating menus are 5 quick presets + separator + 8 multi-select conditions, quick presets overwrite multi selections, multi selections restore or clear the matching preset ({selectionText} → '多选'), entries show '三星以上' and '多选', quick items carry numeric counts; every filter menu item is a ToggleMenuFlyoutItem check mark with Fluent icon and no RadioMenuFlyoutItem remains; sort/order keep one checked item per group, repeated clicks never uncheck, and both row and capsule menus resync from shared state on change and reopen");
        }
        finally
        {
            filter.SortMode = previousSortMode;
            filter.SortOrder = previousSortOrder;
            filter.SelectedRatingFilters = new HashSet<string>(previousFilters, StringComparer.Ordinal);
            await Task.Delay(120);
        }
    }

    /// <summary>
    /// TOOLBAR-10 / FILTER-06：主屏交互玻璃控件共用单一 <see cref="WindowsGlassBrush"/> 与 1 点透明描边；
    /// 常态透明状态叠色，悬停、按下逐级提亮；命令按钮禁用只降内容不透明度，不改底材与高光。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    private void RunGlassSurfaceChecks(List<string> checks)
    {
        foreach (var entry in new[]
        {
            _filterBar.SegmentSortEntry,
            _filterBar.SegmentOrderEntry,
            _filterBar.SegmentRatingEntry,
            _filterBar.CapsuleEntry,
        })
        {
            // 筛选入口的高光环仍由 WindowsGlassBrush 按 OuterBorderEdge 绘制，清零透明占位描边以消除 150%/250% DPI 取整损失。
            RequireGlassButton(entry, "筛选入口", expectedBorder: 0);
        }

        foreach (var button in _controlBar.CommandButtons)
        {
            RequireGlassButton(button, $"命令按钮 {button.Tag}");
        }

        var chrome = _controlBar.RatingChrome;
        var chromeGlass = WindowsControlStyles.GlassBrushOf(chrome);
        var transparent = global::Windows.UI.Color.FromArgb(0, 0, 0, 0);
        RequireSmoke(chromeGlass is not null
            && ReferenceEquals(chrome.Background, chromeGlass)
            && chromeGlass.HighlightVariant == WindowsGlassHighlightVariant.Neutral
            && WindowsControlStyles.CurrentGlassTintOf(chrome) == transparent
            && Math.Abs(chromeGlass.Saturation - (float)DesignTokens.ShellGlassButtonVibrancySaturation) < 0.001f
            && chromeGlass.FallbackColor == WindowsLayout.Token(DesignTokens.ColorToolbarButtonTintWindows, DesignTokens.ShellGlassButtonTintOpacityWindows)
            && chrome.BorderBrush is SolidColorBrush chromeBorder && chromeBorder.Color.A == 0
            && chrome.BorderThickness == new Thickness(DesignTokens.ShellGlassBorderWidth)
            && chrome.BackgroundSizing == BackgroundSizing.OuterBorderEdge
            && Math.Abs(chrome.CornerRadius.TopLeft - RatingControlGeometry.Thickness / 2) < 0.01,
            "星级胶囊外框未使用单一玻璃画刷、单 pass 矩阵底材、1 点透明描边与 OuterBorderEdge");

        var zero = _controlBar.RatingZeroButton;
        RequireSmoke(_main.IsRowLayout
            ? zero.FocusVisualMargin == new Thickness(1, 4, 1, 4)
            : zero.FocusVisualMargin == new Thickness(4, 1, 4, 1),
            $"评分槽位焦点外框未按方向内缩: {zero.FocusVisualMargin}");

        var command = _controlBar.CommandButtons.FirstOrDefault();
        RequireSmoke(command is not null, "玻璃外观检查没有命令按钮");
        if (command is not null)
        {
            bool wasEnabled = command.IsEnabled;
            var normalTint = WindowsControlStyles.GlassButtonColors(command)?.Normal;
            WindowsControlStyles.SetContentEnabled(command, false);
            RequireSmoke(!command.IsEnabled
                && command.Background is WindowsGlassBrush
                && WindowsControlStyles.CurrentGlassTintOf(command) == normalTint
                && command.Content is UIElement { Opacity: var opacity }
                && Math.Abs(opacity - DesignTokens.ColorToolbarDisabledContentAlpha) < 0.001,
                "命令按钮禁用未保持常态状态叠色，或内容不透明度不是 disabled.content.alpha");
            WindowsControlStyles.SetContentEnabled(command, wasEnabled);
        }

        checks.Add("PASS TOOLBAR-10/FILTER-06: filter capsules, command circles and the rating capsule each own one WindowsGlassBrush with the shell glass border token transparent ring and OuterBorderEdge; the normal state overlay is transparent while the single-pass color matrix carries color.toolbar.button.tint@windows × shell.glass.button.tint.opacity@windows at shell.glass.button.vibrancy.saturation, hover and pressed overlays brighten in order, menu entries hold color.menu.item.pressed while open, and disabled commands keep the normal state while their content drops to the disabled content alpha token");
    }

    /// <summary>核对一枚交互玻璃按钮的单画刷覆盖、透明描边、单 pass 矩阵底材与悬停/按下状态叠色阶梯。</summary>
    /// <param name="button">玻璃按钮。</param>
    /// <param name="label">诊断标签。</param>
    /// <param name="expectedBorder">期望的占位描边厚度（默认 1 DIP；筛选入口为 0 以免非整数 DPI 拆分取整吃像素）。</param>
    private static void RequireGlassButton(Button button, string label, double expectedBorder = DesignTokens.ShellGlassBorderWidth)
    {
        var glass = WindowsControlStyles.GlassBrushOf(button);
        var palette = WindowsControlStyles.GlassButtonColors(button);
        bool sameBrush = glass is not null
            && ReferenceEquals(button.Background, glass)
            && button.Resources.TryGetValue("ButtonBackground", out var normalValue)
            && ReferenceEquals(normalValue, glass)
            && button.Resources.TryGetValue("ButtonBackgroundPointerOver", out var hoverValue)
            && ReferenceEquals(hoverValue, glass)
            && button.Resources.TryGetValue("ButtonBackgroundPressed", out var pressedValue)
            && ReferenceEquals(pressedValue, glass)
            && button.Resources.TryGetValue("ButtonBackgroundDisabled", out var disabledValue)
            && ReferenceEquals(disabledValue, glass);
        bool transparentRing = button.BorderBrush is SolidColorBrush body && body.Color.A == 0
            && button.Resources.TryGetValue("ButtonBorderBrush", out var borderValue)
            && borderValue is SolidColorBrush ring && ring.Color.A == 0;
        var transparent = global::Windows.UI.Color.FromArgb(0, 0, 0, 0);
        RequireSmoke(sameBrush
            && transparentRing
            && button.BackgroundSizing == BackgroundSizing.OuterBorderEdge
            && button.BorderThickness == new Thickness(expectedBorder)
            && glass is not null
            && glass.HighlightVariant == WindowsGlassHighlightVariant.Neutral
            && Math.Abs(glass.Saturation - (float)DesignTokens.ShellGlassButtonVibrancySaturation) < 0.001f
            && glass.FallbackColor == WindowsLayout.Token(DesignTokens.ColorToolbarButtonTintWindows, DesignTokens.ShellGlassButtonTintOpacityWindows)
            && palette is { } colors
            && colors.Normal == transparent
            && colors.Hover == WindowsLayout.Token(DesignTokens.ColorMenuItemHover)
            && colors.Pressed == WindowsLayout.Token(DesignTokens.ColorMenuItemPressed)
            && GlassLuminance(colors.Normal) < GlassLuminance(colors.Hover)
            && GlassLuminance(colors.Hover) < GlassLuminance(colors.Pressed),
            $"{label} 未使用单一玻璃画刷与预期透明描边（{expectedBorder}），或单 pass 矩阵底材 / 透明常态 + 悬停/按下状态叠色未逐级提亮");
    }

    /// <summary>核对玻璃开关八个背景模板键是否全部指向同一个玻璃画刷实例。</summary>
    /// <param name="toggle">玻璃开关。</param>
    /// <param name="glass">开关上的玻璃画刷。</param>
    /// <returns>八键同源时为 true。</returns>
    private static bool ToggleBackgroundsShareGlass(ToggleButton toggle, WindowsGlassBrush glass)
    {
        foreach (var key in new[]
        {
            "ToggleButtonBackground",
            "ToggleButtonBackgroundPointerOver",
            "ToggleButtonBackgroundPressed",
            "ToggleButtonBackgroundDisabled",
            "ToggleButtonBackgroundChecked",
            "ToggleButtonBackgroundCheckedPointerOver",
            "ToggleButtonBackgroundCheckedPressed",
            "ToggleButtonBackgroundCheckedDisabled",
        })
        {
            if (!toggle.Resources.TryGetValue(key, out var value) || !ReferenceEquals(value, glass))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>把半透明背景按黑底合成后的相对亮度，用于核对悬停/按下阶梯。</summary>
    /// <param name="color">背景色。</param>
    /// <returns>相对亮度。</returns>
    private static double GlassLuminance(global::Windows.UI.Color color)
    {
        double alpha = color.A / 255.0;
        return alpha * (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B);
    }

    /// <summary>
    /// FILTER-04：桌面星级菜单的快捷区与多选区都在末尾显示仅数字张数——「全部」任何时刻都是数字，
    /// 其余条件就绪后含 0 照常显示、未就绪留空；读屏名称随就绪态携带条件与张数；排序方式与方向项不带张数。
    /// </summary>
    /// <param name="filter">筛选视图模型。</param>
    private void CheckRatingMenuCounts(FilterBarViewModel filter)
    {
        var segmentQuick = _filterBar.SegmentRatingQuickItems;
        var capsuleQuick = _filterBar.CapsuleRatingQuickItems;
        var segmentMulti = _filterBar.SegmentRatingMultiItems;
        var capsuleMulti = _filterBar.CapsuleRatingMultiItems;
        RequireSmoke(segmentQuick.Count == filter.DesktopRatingQuickFilters.Count
            && capsuleQuick.Count == filter.DesktopRatingQuickFilters.Count
            && segmentMulti.Count == filter.DesktopRatingMultiFilters.Count
            && capsuleMulti.Count == filter.DesktopRatingMultiFilters.Count,
            $"星级菜单项数不符: 快捷 {segmentQuick.Count}/{capsuleQuick.Count}，"
            + $"多选 {segmentMulti.Count}/{capsuleMulti.Count}");

        void CheckItem(ToggleMenuFlyoutItem item, string displayName, int? count)
        {
            string expectedText = count?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            string expectedName = count is { } accessibleCount
                ? $"{displayName}，{accessibleCount}"
                : displayName;
            string text = item.KeyboardAcceleratorTextOverride ?? string.Empty;
            RequireSmoke(text == expectedText,
                $"星级菜单项「{displayName}」末尾张数不符: {text} != {expectedText}");
            RequireSmoke(text.All(char.IsAsciiDigit),
                $"星级菜单项「{displayName}」末尾不是仅数字: {text}");
            RequireSmoke(AutomationProperties.GetName(item) == expectedName,
                $"星级菜单项「{displayName}」读屏名不符: {AutomationProperties.GetName(item)} != {expectedName}");
        }

        for (var index = 0; index < filter.DesktopRatingQuickFilters.Count; index++)
        {
            var option = filter.DesktopRatingQuickFilters[index];
            int? count = filter.GetDisplayRatingFilterCount(option.Key);
            CheckItem(segmentQuick[index], option.DisplayName, count);
            CheckItem(capsuleQuick[index], option.DisplayName, count);
        }

        for (var index = 0; index < filter.DesktopRatingMultiFilters.Count; index++)
        {
            var option = filter.DesktopRatingMultiFilters[index];
            int? count = filter.GetDisplayRatingFilterCount(option.Key);
            CheckItem(segmentMulti[index], option.DisplayName, count);
            CheckItem(capsuleMulti[index], option.DisplayName, count);
        }

        // 「全部」只依赖目录枚举，不进入未就绪态；其余条件未就绪时两套菜单都必须留空。
        var all = filter.DesktopRatingQuickFilters[0];
        RequireSmoke(filter.GetDisplayRatingFilterCount(all.Key) is not null
            && !string.IsNullOrEmpty(segmentQuick[0].KeyboardAcceleratorTextOverride)
            && !string.IsNullOrEmpty(capsuleQuick[0].KeyboardAcceleratorTextOverride),
            "「全部」的菜单张数不是即时数字");
        if (!filter.AreRatingsLoaded)
        {
            RequireSmoke(segmentQuick.Skip(1).Concat(capsuleQuick.Skip(1))
                    .Concat(segmentMulti).Concat(capsuleMulti)
                    .All(item => string.IsNullOrEmpty(item.KeyboardAcceleratorTextOverride)),
                "星级未就绪时数字档菜单仍显示张数");
        }
        else
        {
            int expectedGte3 = filter.GetRatingFilterCount("Eq3")
                + filter.GetRatingFilterCount("Eq4")
                + filter.GetRatingFilterCount("Eq5");
            RequireSmoke(filter.GetRatingFilterCount("Gte3") == expectedGte3,
                "「三星以上」快捷项张数不是数字档并集");
        }

        RequireSmoke(WindowsFilterBar.FormatRatingCountText(null) == string.Empty
            && WindowsFilterBar.FormatRatingCountText(0) == "0"
            && WindowsFilterBar.FormatRatingCountText(12) == "12",
            "星级菜单张数格式不是未就绪留空、就绪仅数字");
        RequireSmoke(WindowsFilterBar.FormatRatingCountAutomationName(all, null) == all.DisplayName
            && WindowsFilterBar.FormatRatingCountAutomationName(all, 12) == $"{all.DisplayName}，12",
            "星级快捷项读屏名未随就绪态携带张数");
        var multiAll = filter.DesktopRatingMultiFilters[0];
        RequireSmoke(WindowsFilterBar.FormatRatingCountAutomationName(multiAll, null) == multiAll.DisplayName
            && WindowsFilterBar.FormatRatingCountAutomationName(multiAll, 12) == $"{multiAll.DisplayName}，12",
            "星级多选项读屏名未随就绪态携带张数");

        RequireSmoke(_filterBar.SegmentSortItems.Concat(_filterBar.CapsuleSortItems)
                .Concat(_filterBar.SegmentOrderItems).Concat(_filterBar.CapsuleOrderItems)
                .All(item => string.IsNullOrEmpty(item.KeyboardAcceleratorTextOverride)),
            "排序方式或方向菜单项错误显示了张数");
    }

    /// <summary>按真实自动化语义切换一个菜单项（等同于用户点选，触发切换与 Click）。</summary>
    /// <param name="item">筛选菜单的切换项。</param>
    private static void ToggleFilterMenuItem(ToggleMenuFlyoutItem item)
        => ((IToggleProvider)new ToggleMenuFlyoutItemAutomationPeer(item)).Toggle();

    private static byte[] RatingPacket(int rating) => Encoding.UTF8.GetBytes(
        $"<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description rdf:about='' xmlns:xmp='http://ns.adobe.com/xap/1.0/' xmp:Rating='{rating}'/></rdf:RDF></x:xmpmeta>");

    /// <summary>
    /// 生成一张带 Rating 的 canonical XMP APP1 段的小幅 JPEG。
    /// 评分核心要求来源已有 canonical XMP 才允许预检写入,夹具不能只有裸 EXIF、空内嵌或多份 XMP。
    /// </summary>
    /// <param name="targetPath">目标路径</param>
    /// <param name="rating">内嵌 Rating(0–5)</param>
    private static void CreateJpegWithEmbeddedRating(string targetPath, int rating)
    {
        using var bitmap = new SKBitmap(480, 320);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(0x33, 0x66, 0x99));
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        var jpeg = encoded.ToArray();
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new InvalidOperationException("JPEG 编码结果缺少 SOI");
        }

        var packet = RatingPacket(rating);
        ReadOnlySpan<byte> identifier = "http://ns.adobe.com/xap/1.0/\0"u8;
        int payloadLength = identifier.Length + packet.Length;
        if (payloadLength + 2 > 0xFFFF)
        {
            throw new InvalidOperationException($"测试 XMP 包 {packet.Length} 字节超过 JPEG APP1 段上限");
        }

        using var stream = File.Create(targetPath);
        stream.Write(jpeg, 0, 2);
        stream.WriteByte(0xFF);
        stream.WriteByte(0xE1);
        stream.WriteByte((byte)((payloadLength + 2) >> 8));
        stream.WriteByte((byte)(payloadLength + 2));
        stream.Write(identifier);
        stream.Write(packet);
        stream.Write(jpeg, 2, jpeg.Length - 2);
    }

    /// <summary>生成胶片条定位测试用的小幅 JPEG。</summary>
    /// <param name="folder">目标文件夹</param>
    /// <param name="count">文件数量</param>
    private static void CreateFilmstripFixtures(string folder, int count)
    {
        Directory.CreateDirectory(folder);
        for (var index = 0; index < count; index++)
        {
            var path = Path.Combine(folder, $"frame-{index:00}.jpg");
            if (File.Exists(path))
            {
                continue;
            }

            using var bitmap = new SKBitmap(480, 320);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(index * 20 % 256), (byte)(index * 40 % 256), (byte)(255 - (index * 15 % 200))));
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 85);
            using var stream = File.Create(path);
            encoded.SaveTo(stream);
        }
    }

    /// <summary>打开文件夹(验收自有素材)。</summary>
    /// <param name="path">文件夹路径</param>
    /// <returns>打开完成后的任务</returns>
    private Task OpenFolderForSmokeAsync(string path) => _main.FolderVM.OpenFolderAsync(new LocalFolderRef(path));

    /// <summary>实测 Background 投递及调用让出 UI 队列，并验证线程池调用回到 UI 线程。</summary>
    /// <returns>顺序和线程归属验证完成后的任务。</returns>
    private static async Task CheckDispatchAsync()
    {
        var order = new List<string>();
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UiDispatcher.Post(() => { order.Add("background-post"); posted.SetResult(); }, UiPriority.Background);
        var invoked = UiDispatcher.InvokeAsync(() => order.Add("background-invoke"), UiPriority.Background);
        RequireSmoke(!invoked.IsCompleted, "UI 线程 Background InvokeAsync 未让出队列");
        UiDispatcher.Post(() => order.Add("normal"));
        await Task.WhenAll(posted.Task, invoked).WaitAsync(TimeSpan.FromSeconds(5));
        RequireSmoke(order.SequenceEqual(new[] { "normal", "background-post", "background-invoke" }), "队列优先级或同优先级顺序错误");
        RequireSmoke(await Task.Run(() => UiDispatcher.InvokeAsync(UiDispatcher.CheckAccess)), "后台 InvokeAsync 未回到 UI 线程");
    }

    /// <summary>
    /// AI 版经生产资源门面加载完整模型，并用显式 DirectML 会话验证双输出推理；
    /// 标准版不加载模型，改为核对产物里确实没有 DINO 类型、托管/原生推理组件与模型资源(EDITION-07)。
    /// </summary>
    /// <returns>
    /// AI 版返回资源字节的 SHA256 供外部独立核对(发行版资产缺项为 null);
    /// 标准版返回 null 哈希,并在产物里仍有推理组件时给出缺项说明。
    /// </returns>
    private static (string? Hash, string? Failure) CheckModel()
    {
#if PHOTOVIEWER_DINO
        var bytes = DinoModelResources.TryLoadModelBytes() ?? throw new InvalidOperationException("DINO 模型资源缺失：按 DEV.md「DINOv3 ONNX 模型」导出 dinov3_vits16.onnx 后重跑");
        using var options = new SessionOptions { EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, IntraOpNumThreads = 1 };
        options.AppendExecutionProvider_DML();
        using var session = new InferenceSession(bytes, options);
        var input = new DenseTensor<float>(new[] { 1, 3, DinoModelResources.InputSize, DinoModelResources.InputSize });
        using var outputs = session.Run(new[] { NamedOnnxValue.CreateFromTensor(DinoModelResources.InputName, input) });
        var cls = outputs.Single(output => output.Name == DinoModelResources.ClsOutputName).AsTensor<float>();
        var patches = outputs.Single(output => output.Name == DinoModelResources.PatchOutputName).AsTensor<float>();
        RequireSmoke(cls.Length == DinoModelResources.FeatureDim && patches.Length == DinoModelResources.PatchTokenCount * DinoModelResources.FeatureDim,
            "DINO 输出维度错误");
        RequireSmoke(cls.All(float.IsFinite) && patches.All(float.IsFinite), "DINO 输出包含非有限值");
        return (Convert.ToHexString(SHA256.HashData(bytes)), null);
#else
        return (null, CheckStandardEditionHasNoDino());
#endif
    }

#if !PHOTOVIEWER_DINO
    /// <summary>
    /// 标准版产物核对：无 DINO 类型、无 ONNX Runtime/DirectML、无模型资源(按实际类型与文件判定)。
    /// 类型与模型缺失是硬失败(启动即抛)；包内仍带推理原生组件返回缺项说明,由冒烟报 FAIL 并留待打包修复。
    /// </summary>
    /// <returns>产物缺项说明;标准版产物干净时为 null。</returns>
    private static string? CheckStandardEditionHasNoDino()
    {
        var core = typeof(AnalysisPresenter).Assembly;
        string[] dinoTypes =
        [
            "PhotoViewer.ViewModels.Analysis.DinoDiagnosticPresenter",
            "PhotoViewer.Core.AI.DinoFeatureCache",
            "PhotoViewer.Core.AI.DinoFeatureExtractor",
            "PhotoViewer.Core.AI.DinoModelResources",
            "PhotoViewer.Core.AI.FolderFeatureIndexer",
            "PhotoViewer.Core.AI.PatchHeatmap",
            "PhotoViewer.Core.AI.SimilarityService",
            "PhotoViewer.ViewModels.Main.File.SimilarityPanelViewModel",
            "PhotoViewer.ViewModels.Tools.DinoDebugViewModel",
        ];
        var present = dinoTypes.Where(name => core.GetType(name) != null).ToList();
        RequireSmoke(present.Count == 0, $"标准版仍含 DINO/相似聚类类型: {string.Join(",", present)}");
        var shell = typeof(WindowsMainWindow).Assembly;
        RequireSmoke(shell.GetType("PhotoViewer.Windows.Native.WindowsSimilarityPanel") == null,
            "标准版仍含原生相似聚类面板类型");
        var shipped = new[] { "onnxruntime.dll", "onnxruntime_providers_shared.dll", "DirectML.dll" }
            .Where(name => File.Exists(Path.Combine(AppContext.BaseDirectory, name)))
            .ToArray();
        if (shipped.Length > 0)
        {
            return "标准版输出仍带推理原生组件: " + string.Join(",", shipped);
        }

        var model = Path.Combine(AppContext.BaseDirectory, "dinov3_vits16.onnx");
        RequireSmoke(!File.Exists(model), "标准版输出仍带 DINO 模型文件");
        RequireSmoke(core.GetManifestResourceNames().All(name => !name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)),
            "标准版程序集仍嵌入 ONNX 模型资源");
        return null;
    }
#endif


    /// <summary>创建自有大幅 JPEG 棋盘图，覆盖代理解码及 Full 升级。</summary>
    /// <param name="path">验收专用照片路径。</param>
    private static void CreateFixture(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(3600, 2400);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        for (var row = 0; row < 24; row++)
        {
            for (var column = 0; column < 36; column++)
            {
                paint.Color = (row + column) % 2 == 0 ? SKColors.White : SKColors.DarkSlateBlue;
                canvas.DrawRect(column * 100, row * 100, 100, 100, paint);
            }
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        using var stream = File.Create(path);
        encoded.SaveTo(stream);
    }

    /// <summary>
    /// SHELL-02/SHELL-03:普通窗口保留系统边框、缩放边缘与圆角并去掉系统标题栏;
    /// 全屏态由系统 FullScreenPresenter 承载,内容都不延伸到系统标题栏。
    /// </summary>
    private void CheckWindowChrome()
    {
        // 延伸内容到标题栏会给出一块 WinUI 自带拖动区，与自绘标题栏的 caption 登记互相打架。
        RequireSmoke(!ExtendsContentIntoTitleBar, "主窗口把内容延伸到了系统标题栏");
        if (IsFullScreen)
        {
            RequireSmoke(AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
                    && AppWindow.Presenter is FullScreenPresenter,
                $"全屏态未使用 FullScreenPresenter: {AppWindow.Presenter.Kind}");
            return;
        }

        if (AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            throw new InvalidOperationException($"普通窗口态要求 OverlappedPresenter: {AppWindow.Presenter.Kind}");
        }

        RequireSmoke(presenter.HasBorder && !presenter.HasTitleBar,
            $"普通窗口态未保留系统边框或无系统标题栏: hasBorder={presenter.HasBorder}, hasTitleBar={presenter.HasTitleBar}");
    }

    /// <summary>
    /// SHELL-02:悬停与窄宽度常驻标题栏的显隐、跨度、背景、应用图标与 caption 拖动区。
    /// 悬停隐藏态零命中；显示态左侧令牌尺寸图标与拖动区止于按钮组，行布局按宽度选择筛选挖空或标题栏高度常驻通栏，
    /// 文件栏隐藏时整宽带亚克力；常驻栏在热区外与失焦后仍保留；失焦瞬间收起且仍响应顶边热区；
    /// 列布局文件栏顶部静态层与标题栏的图标、文字起始位置一致。
    /// </summary>
    private void CheckHoverTitleBar()
    {
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        _root.UpdateLayout();
        var widthPx = (int)Math.Round(_root.ActualWidth * scale);
        var barHeightPx = (int)Math.Round(Math.Min(DesignTokens.ShellTitlebarHeight, _root.ActualHeight) * scale);

        // 1) 指针进入顶部热区：标题栏显示，拖动区落在标题栏高内并止于按钮组。
        SimulateTitleBarPointerForAcceptance(true, 4);
        _root.UpdateLayout();
        RequireSmoke(_titleBar.IsVisible, "指针进入顶部热区后标题栏未显示");
        // 普通窗口仍由系统 caption 承担拖动与点击,拦截段只在全屏悬停态启用。
        RequireTitleBarBlockerProbe(_root.ActualWidth / 2, DesignTokens.ShellTitlebarHeight / 2, false, "普通窗口悬停标题栏");
        var regions = CurrentCaptionRegions();
        RequireSmoke(regions.Length > 0, "标题栏显示后没有 caption 拖动区");
        var buttonLeftPx = (int)Math.Round(_titleBar.GetButtonsLeft(_root) * scale);
        foreach (var region in regions)
        {
            RequireSmoke(region.Y == 0 && region.Height == barHeightPx && region.Width > 0
                && region.X >= 0 && region.X + region.Width <= widthPx,
                $"caption 区域越界: {region.X},{region.Y},{region.Width},{region.Height}; 期望 {widthPx}x{barHeightPx}");
            RequireSmoke(region.X + region.Width <= buttonLeftPx,
                $"caption 拖动区压住窗口按钮: {region.X}+{region.Width} > {buttonLeftPx}");
        }

        // 2) 跨度与背景。标题栏背板由合成材质绘制(取样树取主图交换链顶部 + 压在上面的 XAML 内容),
        //    交换链里没有标题栏区段——回退路径才会有,合成路径正常时这里必须是空的。
        var fileBarVisible = _main.IsThumbnailViewVisible;
        var titleMaterial = _titleBarMaterial is { IsVisible: true };
        var titleBandInSwapChain = HasTitleBarSwapChainRegion();
        var hasBackdrop = _titleBar.IsBackgroundVisible || titleMaterial;
        RequireSmoke(!titleBandInSwapChain,
            $"标题栏背景仍画在主图交换链上: [{string.Join("; ", _photo.BackdropRegions)}]");
        if (hasBackdrop)
        {
            RequireSmoke(_titleBarBackdrop is { } band
                && Math.Abs(band.X) < 0.5 && Math.Abs(band.Width - _root.ActualWidth) < 0.5,
                $"标题栏亚克力没有铺满窗口宽: {_titleBarBackdrop} vs {_root.ActualWidth}");
        }

        if (!fileBarVisible)
        {
            RequireSmoke(regions.Length == 1 && regions[0].X == 0 && regions[0].X + regions[0].Width == buttonLeftPx,
                "文件栏隐藏时拖动区未覆盖窗口左缘到按钮之间");
            RequireSmoke(_titleBar.Left == 0, $"文件栏隐藏时标题栏未从窗口左缘开始: {_titleBar.Left}");
            RequireSmoke(titleMaterial,
                "文件栏隐藏时标题栏没有走合成材质路径(WindowsTitleBarBackdrop 不可见,只可能是回退路径)");
        }
        else if (!_isRowLayout)
        {
            RequireSmoke(_titleBar.Left == 0 && regions.Length == 1 && regions[0].X == 0
                && regions[0].X + regions[0].Width == buttonLeftPx,
                "列布局标题栏未跨过文件栏，或拖动区未从窗口左缘延伸到按钮组");
            var filterTop = _filterBar.GetInteractiveBounds(_root).Y;
            RequireSmoke(filterTop >= DesignTokens.ShellTitlebarHeight,
                $"列布局筛选控件未避开标题栏: {filterTop}");
            RequireSmoke(titleMaterial,
                "列布局标题栏没有走合成材质路径(WindowsTitleBarBackdrop 不可见,只可能是回退路径)");
        }
        else
        {
            var cut = _filterBar.GetInteractiveBounds(_root);
            RequireSmoke(_titleBar.Left == 0, $"行布局标题栏未从窗口左缘开始: {_titleBar.Left}");
            if (_isTitleBarPersistent)
            {
                RequireSmoke(cut.X + cut.Width > _titleBar.GetButtonsLeft(_root),
                    "常驻标题栏的触发条件不成立：筛选组与窗口按钮没有相交");
                RequireSmoke(Math.Abs(_filePane.Margin.Top - DesignTokens.ShellTitlebarHeight) < 0.01
                    && _photo.FitInsets.Top >= DesignTokens.ShellTitlebarHeight + _filePane.Height,
                    $"窄宽度常驻栏未占用标题栏布局高度: filePane={_filePane.Margin.Top} fitTop={_photo.FitInsets.Top}");
                RequireSmoke(cut.Y >= DesignTokens.ShellTitlebarHeight,
                    $"筛选组未整体下移到常驻标题栏下方: {cut.Y}");
                RequireSmoke(titleMaterial && _titleBar.BackgroundSegments.Count == 0,
                    "窄宽度常驻栏未由合成材质铺整通栏亚克力");
                RequireSmoke(regions.Length == 1 && regions[0].X == 0 && regions[0].X + regions[0].Width == buttonLeftPx,
                    "窄宽度常驻栏未提供窗口左缘到按钮组的完整拖动区");
                var title = _titleBar.TitleElement;
                RequireSmoke(title.Visibility != Visibility.Visible
                    || WindowsTitleBar.TitleLeftInset + title.MaxWidth <= _titleBar.GetButtonsLeft(_root) + 0.5,
                    "窄宽度常驻栏标题文字越过窗口按钮组");
            }
            else
            {
                var cutLeft = (int)Math.Floor(cut.X * scale);
                var cutRight = (int)Math.Ceiling((cut.X + cut.Width) * scale);
                RequireSmoke(Math.Abs(_filePane.Margin.Top) < 0.01,
                    $"行布局悬停覆盖层不应占用布局高度: {_filePane.Margin.Top}");
                RequireSmoke(!_titleBar.IsBackgroundVisible && !titleMaterial && _titleBarBackdrop is null,
                    "行布局悬停标题栏不应有背景");
                RequireSmoke(regions[0].X == 0, $"行布局拖动区未从窗口左缘开始: {regions[0].X}");
                foreach (var region in regions)
                {
                    RequireSmoke(region.X + region.Width <= cutLeft || region.X >= cutRight,
                        $"行布局拖动区压住筛选控件: region={region.X}+{region.Width}, 挖空={cutLeft}..{cutRight}");
                }

                var cutEnd = Math.Min(Math.Max(cutRight, cutLeft), buttonLeftPx);
                var draggable = Math.Max(cutLeft, 0) + (buttonLeftPx - cutEnd);
                RequireSmoke(regions.Sum(region => region.Width) == draggable,
                    $"行布局拖动区宽度不符: {regions.Sum(region => region.Width)} != {draggable}");
                var title = _titleBar.TitleElement;
                RequireSmoke(title.Visibility != Visibility.Visible
                    || _titleBar.Left + WindowsTitleBar.TitleLeftInset + title.MaxWidth <= cut.X + 0.5,
                    $"行布局标题文字越过筛选挖空: {_titleBar.Left}+{WindowsTitleBar.TitleLeftInset}+{title.MaxWidth} > {cut.X}");
            }
        }

        // 3) 拖动区真的生效：标题栏内的点由系统判成 HTCAPTION（拖动/双击走系统），标题栏下方仍是客户区。
        var probeRegion = regions[0];
        var captionHit = HitTestClientPoint(
            (probeRegion.X + Math.Min(probeRegion.Width, widthPx) / 2) / scale,
            probeRegion.Height / 2 / scale);
        RequireSmoke(captionHit == HitCaption, $"标题栏内未判成 HTCAPTION: {captionHit}");
        var clientHit = HitTestClientPoint(_root.ActualWidth / 2, DesignTokens.ShellTitlebarHeight + 40);
        RequireSmoke(clientHit == HitClient, $"标题栏下方被当成非客户区: {clientHit}");

        // 4) 标题文字：单行、不可命中、尾部截断、距标题栏左缘一个前导间距、样式取 WinUI 标题文字样式。
        var titleElement = _titleBar.TitleElement;
        RequireSmoke(!titleElement.IsHitTestVisible, "标题文字参与了命中");
        RequireSmoke(titleElement.TextWrapping == TextWrapping.NoWrap && titleElement.TextTrimming == TextTrimming.CharacterEllipsis,
            "标题文字不是单行尾部截断");
        RequireSmoke(Math.Abs(titleElement.Margin.Left - WindowsTitleBar.TitleLeftInset) < 0.01,
            $"标题文字前导间距不符: {titleElement.Margin.Left}");
        RequireSmoke(Application.Current.Resources.TryGetValue("CaptionTextBlockStyle", out var captionStyle)
            && ReferenceEquals(titleElement.Style, captionStyle),
            "标题文字未使用 WinUI CaptionTextBlockStyle");

        // 4.1) 标题栏左侧应用图标:令牌边长、距左缘 filter.margin、纯展示、显示态可见。
        var iconElement = _titleBar.IconElement;
        RequireSmoke(Math.Abs(iconElement.Width - WindowsTitleBar.IconSize) < 0.01
            && Math.Abs(iconElement.Height - WindowsTitleBar.IconSize) < 0.01,
            $"标题栏图标尺寸不符: {iconElement.Width}x{iconElement.Height}");
        RequireSmoke(Math.Abs(iconElement.Margin.Left - WindowsTitleBar.IconLeftInset) < 0.01,
            $"标题栏图标前导间距不符: {iconElement.Margin.Left}");
        RequireSmoke(!iconElement.IsHitTestVisible, "标题栏图标参与了命中");
        RequireSmoke(iconElement.Source != null, "标题栏图标未从 icon.ico 载入");
        RequireSmoke(iconElement.Visibility == Visibility.Visible, "标题栏显示态图标不可见");

        // 5) 悬停覆盖层在热区外收起、失焦瞬间收起；窄宽度常驻栏在热区外、离开窗口与失焦后都保留。
        SimulateTitleBarPointerForAcceptance(true, DesignTokens.ShellTitlebarHotzoneHeight + 1);
        if (_isTitleBarPersistent)
        {
            RequireSmoke(_titleBar.IsVisible, "指针低于热区后窄宽度常驻栏被收起");
            RequireSmoke(_fileHeader.Visibility == Visibility.Collapsed,
                "行布局常驻栏不应显示文件栏顶部图标与文件夹名");
            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
            RequireSmoke(_titleBar.IsVisible, "指针离开窗口后窄宽度常驻栏被收起");
            SimulateWindowDeactivatedForAcceptance();
            RequireSmoke(_titleBar.IsVisible, "窗口失焦后窄宽度常驻栏被收起");
            RequireSmoke(CurrentCaptionRegions().Any(region => region.Width > 0 && region.Height > 0),
                "窗口失焦后窄宽度常驻栏撤掉了拖动区");
            SimulateWindowActivatedForAcceptance();
            return;
        }

        RequireSmoke(!_titleBar.IsVisible, "指针低于热区后标题栏仍显示");
        RequireNoCaptionRegions("指针低于热区");
        SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
        RequireSmoke(!_titleBar.IsVisible, "指针离开窗口后标题栏仍显示");
        RequireNoCaptionRegions("指针离开窗口");

        // 5.1) 失焦瞬间收起,失焦态指针进入顶边热区仍能唤出并可拖动,移出后收起。
        SimulateTitleBarPointerForAcceptance(true, 4);
        RequireSmoke(_titleBar.IsVisible, "失焦检查前标题栏未显示");
        SimulateWindowDeactivatedForAcceptance();
        RequireSmoke(!IsWindowActiveForAcceptance, "窗口失焦后活动态标志未置为 false");
        RequireSmoke(!_titleBar.IsVisible, "窗口失焦后标题栏未收起");
        RequireNoCaptionRegions("窗口失焦");
        SimulateTitleBarPointerWhileInactiveForAcceptance(true, 4);
        RequireSmoke(_titleBar.IsVisible, "失焦态指针进入顶边热区后标题栏未显示");
        var inactiveRegions = CurrentCaptionRegions();
        RequireSmoke(inactiveRegions.Any(region => region.Width > 0 && region.Height > 0),
            "失焦态悬停标题栏没有登记正面积 caption 拖动区");
        var inactiveProbe = inactiveRegions.First(region => region.Width > 0 && region.Height > 0);
        var inactiveScale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        RequireSmoke(HitTestClientPoint((inactiveProbe.X + inactiveProbe.Width / 2.0) / inactiveScale,
                (inactiveProbe.Y + inactiveProbe.Height / 2.0) / inactiveScale) == HitCaption,
            "失焦态悬停标题栏内未判成 HTCAPTION");
        SimulateTitleBarPointerWhileInactiveForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
        RequireSmoke(!_titleBar.IsVisible, "失焦态指针离开热区后标题栏仍显示");
        RequireNoCaptionRegions("失焦态指针离开热区");
        SimulateWindowActivatedForAcceptance();
        RequireSmoke(IsWindowActiveForAcceptance, "窗口恢复激活后活动态标志未置为 true");

        // 6) 列布局文件栏顶部常态静态层:标题栏收起时显示应用图标与文件夹名,
        //    标题栏出现时隐藏,且两处图标与文字的起始位置在显隐切换时保持不变。
        if (!_isRowLayout && fileBarVisible)
        {
            RequireSmoke(!_titleBar.IsVisible, "列布局静态层检查前标题栏未收起");
            RequireSmoke(_fileHeader.Visibility == Visibility.Visible, "列布局标题栏收起时文件栏顶部静态层未显示");
            RequireSmoke(_fileHeaderIcon.Source != null, "文件栏顶部静态层没有应用图标");
            RequireSmoke(_fileHeaderTitle.Text == BuildFileHeaderTitle(),
                $"文件栏顶部静态层文案不符: {_fileHeaderTitle.Text} != {BuildFileHeaderTitle()}");
            var headerIconAt = _fileHeaderIcon.TransformToVisual(_root).TransformPoint(new Point(0, 0));
            var headerTitleAt = _fileHeaderTitle.TransformToVisual(_root).TransformPoint(new Point(0, 0));

            SimulateTitleBarPointerForAcceptance(true, 4);
            _root.UpdateLayout();
            RequireSmoke(_titleBar.IsVisible, "列布局显示标题栏失败");
            RequireSmoke(_fileHeader.Visibility == Visibility.Collapsed,
                "标题栏出现后文件栏顶部静态层未隐藏");
            var barIconAt = _titleBar.IconElement.TransformToVisual(_root).TransformPoint(new Point(0, 0));
            var barTitleAt = _titleBar.TitleElement.TransformToVisual(_root).TransformPoint(new Point(0, 0));
            RequireSmoke(Math.Abs(barIconAt.X - headerIconAt.X) < 0.5 && Math.Abs(barIconAt.Y - headerIconAt.Y) < 0.5,
                $"标题栏图标与文件栏静态层图标位置不一致: bar={barIconAt} header={headerIconAt}");
            RequireSmoke(Math.Abs(barTitleAt.X - headerTitleAt.X) < 0.5 && Math.Abs(barTitleAt.Y - headerTitleAt.Y) < 0.5,
                $"标题栏文字与文件栏静态层文字位置不一致: bar={barTitleAt} header={headerTitleAt}");

            SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
            _root.UpdateLayout();
        }
        else
        {
            RequireSmoke(_fileHeader.Visibility == Visibility.Collapsed,
                "行布局或文件栏隐藏时文件栏顶部静态层仍显示");
        }
    }

    /// <summary>隐藏态拖动区归零：没有任何正面积的 caption 区域，顶部最上两行判成客户区。</summary>
    /// <param name="stage">失败时的阶段名</param>
    private void RequireNoCaptionRegions(string stage)
    {
        var regions = CurrentCaptionRegions();
        RequireSmoke(regions.All(region => region.Width <= 0 || region.Height <= 0),
            $"{stage}后仍登记了 caption 拖动区: {Describe(regions)}, key={_captionKey}");
        RequireSmoke(HitTestClientPoint(_root.ActualWidth / 2, 8) == HitClient,
            $"{stage}后顶部标题栏带仍被当成非客户区(HTCAPTION)");
    }

    /// <summary>WM_NCHITTEST 的客户区结果。</summary>
    private const int HitClient = 1;

    /// <summary>WM_NCHITTEST 的标题栏结果。</summary>
    private const int HitCaption = 2;

    /// <summary>取前台窗口句柄(全屏任务栏降级只在主窗口位于前台时核对)。</summary>
    /// <returns>前台窗口句柄</returns>
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>枚举顶层窗口的回调。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="lParam">调用方参数</param>
    /// <returns>继续枚举返回 true</returns>
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    /// <summary>枚举顶层窗口(按显示器定位任务栏)。</summary>
    /// <param name="callback">回调</param>
    /// <param name="lParam">调用方参数</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    /// <summary>取窗口类名。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="name">类名缓冲</param>
    /// <param name="maxCount">缓冲字符数</param>
    /// <returns>类名字符数</returns>
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int maxCount);

    /// <summary>窗口外框的屏幕物理像素矩形。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        /// <summary>左。</summary>
        public int Left;

        /// <summary>上。</summary>
        public int Top;

        /// <summary>右。</summary>
        public int Right;

        /// <summary>下。</summary>
        public int Bottom;
    }

    /// <summary>取窗口外框的屏幕物理像素矩形。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="rect">外框矩形</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    /// <summary>取窗口扩展样式。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="index">样式下标</param>
    /// <returns>样式值</returns>
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    /// <summary>扩展样式在窗口数据中的下标(GWL_EXSTYLE)。</summary>
    private const int GwlExStyle = -20;

    /// <summary>WS_EX_TOPMOST:窗口置顶。</summary>
    private const long WsExTopmost = 0x00000008L;

    /// <summary>客户区坐标 → 屏幕坐标(Per-Monitor-V2 下为物理像素)。</summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <param name="point">待换算的点</param>
    /// <returns>成功返回 true</returns>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    /// <summary>问系统该客户区点在窗口命中测试里的结果(WM_NCHITTEST,按相机非客户区命中)。</summary>
    /// <param name="x">客户区 X(DIP)</param>
    /// <param name="y">客户区 Y(DIP)</param>
    /// <returns>HTCLIENT(1)/HTCAPTION(2) 等命中码</returns>
    private int HitTestClientPoint(double x, double y)
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var point = new NativePoint { X = (int)Math.Round(x * scale), Y = (int)Math.Round(y * scale) };
        ClientToScreen(hwnd, ref point);
        var lParam = (IntPtr)((point.Y << 16) | (point.X & 0xFFFF));
        return (int)SendMessage(hwnd, 0x0084, IntPtr.Zero, lParam);
    }

    /// <summary>把 caption 区域列表写成可读文本(诊断用)。</summary>
    /// <param name="rects">矩形集合</param>
    /// <returns>可读文本</returns>
    private static string Describe(RectInt32[] rects)
        => rects.Length + "[" + string.Join(";", rects.Select(r => $"{r.X},{r.Y},{r.Width},{r.Height}")) + "]";

    /// <summary>系统当前登记的 caption 区域(从未登记过时 WinRT 返回 null)。</summary>
    /// <returns>物理像素矩形</returns>
    private RectInt32[] CurrentCaptionRegions()
        => InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .GetRegionRects(NonClientRegionKind.Caption) ?? Array.Empty<RectInt32>();

    /// <summary>
    /// SHELL-02:右上角四个自绘按钮的次序、外框、字形、提示与状态底色；背景是 WinUI 应用内亚克力。
    /// </summary>
    private void CheckTitleBarButtons()
    {
        var buttons = _titleBar.Buttons;
        RequireSmoke(buttons.Count == 4, $"窗口按钮数量不符: {buttons.Count}");
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        var expected = new (string Glyph, string Text)[]
        {
            (IsFullScreen ? WindowsIcons.ExitFullScreenGlyph : WindowsIcons.FullScreenGlyph,
                IsFullScreen ? Strings.Window.ExitFullScreen : Strings.Window.FullScreen),
            (WindowsIcons.MinimizeGlyph, Strings.Window.Minimize),
            (!IsFullScreen && maximized ? WindowsIcons.RestoreGlyph : WindowsIcons.MaximizeGlyph,
                !IsFullScreen && maximized ? Strings.Window.Restore : Strings.Window.Maximize),
            (WindowsIcons.CloseGlyph, Strings.Window.Close),
        };

        // 按钮组的真实位置只在标题栏显示时才有布局(折叠元素不参与 arrange),这里按热区示意先显示。
        SimulateTitleBarPointerForAcceptance(true, 4);
        _root.UpdateLayout();
        for (var index = 0; index < buttons.Count; index++)
        {
            var button = buttons[index];
            var (glyph, text) = expected[index];
            RequireSmoke(WindowsTitleBar.GlyphOf(button) == glyph,
                $"第 {index + 1} 个窗口按钮字形不符: {WindowsTitleBar.GlyphOf(button)} != {glyph}");
            RequireSmoke(button.Content is FontIcon icon
                && icon.FontFamily.Source.StartsWith("Segoe Fluent Icons", StringComparison.Ordinal)
                && Math.Abs(icon.FontSize - DesignTokens.ShellTitlebarButtonGlyphSize) < 0.01,
                $"第 {index + 1} 个窗口按钮不是 Segoe Fluent Icons {DesignTokens.ShellTitlebarButtonGlyphSize} 点字形");
            RequireSmoke(Equals(ToolTipService.GetToolTip(button), text),
                $"第 {index + 1} 个窗口按钮提示不符: {ToolTipService.GetToolTip(button)} != {text}");
            RequireSmoke(AutomationProperties.GetName(button) == text,
                $"第 {index + 1} 个窗口按钮读屏名不符: {AutomationProperties.GetName(button)} != {text}");
            RequireSmoke(Math.Abs(button.Width - DesignTokens.ShellTitlebarButtonWidth) < 0.01
                && Math.Abs(button.Height - DesignTokens.ShellTitlebarHeight) < 0.01,
                $"第 {index + 1} 个窗口按钮外框不符: {button.Width}x{button.Height}");
            RequireSmoke(button.CornerRadius.TopLeft == 0 && button.CornerRadius.TopRight == 0
                && button.BorderThickness == default && button.Margin == default,
                $"窗口按钮「{text}」不是无圆角、无间距的外框");
            RequireSmoke(button.Resources.TryGetValue("ButtonBackgroundPointerOver", out var hover) && hover is Brush,
                $"窗口按钮「{text}」缺少悬停底色");
            RequireSmoke(button.Resources.TryGetValue("ButtonBackgroundPressed", out var pressed) && pressed is Brush,
                $"窗口按钮「{text}」缺少按下底色");
        }

        // 按钮组紧贴窗口顶边与右缘、彼此无间距。
        var first = buttons[0].TransformToVisual(_root).TransformPoint(new Point(0, 0));
        var last = buttons[3].TransformToVisual(_root).TransformPoint(new Point(DesignTokens.ShellTitlebarButtonWidth, 0));
        RequireSmoke(Math.Abs(first.Y) < 0.5, $"窗口按钮未紧贴窗口顶边: y={first.Y}");
        RequireSmoke(Math.Abs(last.X - _root.ActualWidth) < 0.5,
            $"窗口按钮未紧贴窗口右缘: {last.X} vs {_root.ActualWidth}");
        RequireSmoke(Math.Abs(_titleBar.GetButtonsLeft(_root)
                - (_root.ActualWidth - DesignTokens.ShellTitlebarButtonWidth * buttons.Count)) < 0.5,
            $"窗口按钮组宽与 {buttons.Count} 个标题栏按钮令牌宽不符");

        // 关闭按钮悬停/按下取令牌底色，其余按钮取 WinUI 半透明填充（SubtleFill）。
        var close = buttons[3];
        RequireSmoke(close.Resources["ButtonBackgroundPointerOver"] is SolidColorBrush closeHover
            && closeHover.Color == WindowsLayout.Token(DesignTokens.ColorTitlebarCloseHover),
            "关闭按钮悬停底色不是 color.titlebar.close.hover");
        RequireSmoke(close.Resources["ButtonBackgroundPressed"] is SolidColorBrush closePressed
            && closePressed.Color == WindowsLayout.Token(DesignTokens.ColorTitlebarClosePressed),
            "关闭按钮按下底色不是 color.titlebar.close.pressed");
        RequireSmoke(close.Content is FontIcon { Foreground: SolidColorBrush { Color.A: 0xFF } },
            "关闭按钮字形不是白色");
        var subtle = Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var subtleValue)
            ? subtleValue as Brush
            : null;
        RequireSmoke(subtle != null && ReferenceEquals(buttons[1].Resources["ButtonBackgroundPointerOver"], subtle),
            "普通窗口按钮悬停底色不是 WinUI SubtleFillColorSecondaryBrush");

        RequireSmoke(_titleBar.BackgroundBrush is AcrylicBrush,
            $"标题栏背景不是 WinUI 应用内亚克力画刷: {_titleBar.BackgroundBrush?.GetType().Name ?? "null"}");
        SimulateTitleBarPointerForAcceptance(false, DesignTokens.ShellTitlebarHotzoneHeight + 40);
    }

    /// <summary>等待大图的后台纹理上传完成(期间主图仍停在上一帧,纹理尺寸/物理缩放尚未更新)。</summary>
    /// <param name="stage">超时诊断阶段。</param>
    /// <returns>上传完成后的任务。</returns>
    private Task WaitForUploadAsync(string stage) => WaitForSmokeAsync(() => !_photo.IsUploadPending, stage);

    /// <summary>断言验收条件，失败时保留具体原因。</summary>
    /// <param name="condition">预期为真的条件。</param>
    /// <param name="message">失败原因。</param>
    private static void RequireSmoke(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
