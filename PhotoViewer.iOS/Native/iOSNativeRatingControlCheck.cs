using System.Diagnostics;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Main;
using UIKit;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.iOS.Native;

/// <summary>
/// 验收专用（非产品行为，测试钩子）：<c>--pv-native-rating-control-check &lt;目录&gt;</c> 程序化核对星级控件与星级弹窗——
/// [RATING-07] 展开/紧凑两态的形态阈值、点按与滑动预览（触感计数与每行生成器实例复用）、取消带与取消、紧凑态弹窗落位与同手势续接、
/// 紧凑态三区（按 SlideStep 相对步进、拖放绝对选星与圆形 hover/放大、取消区与跨区衔接）、
/// 星级胶囊尺寸与来源条目标签实测宽度排版、弹窗外点/ Esc / 切图 / 入口移动四种收起路径、减少动态效果、竖排紧凑弹窗、读屏增减与禁用态；
/// [RATING-04] 冲突三角打开来源弹窗、整组写回与冲突消解、卡片三角入口；iPhone 竖屏紧凑/展开、横屏两种刘海方向
/// （真实 <c>RequestGeometryUpdate</c> 旋转、控制列竖排次序与方向表、旋转收起弹窗）；iPad 宽形态行/列控制栏的
/// 星级分组、胶囊尺寸、命令圆按钮、[TOOLBAR-03]「显示评分」显隐（无需保留空槽），以及 [SHELL-12] 共同玻璃容器内容区里的平级效果元素、
/// 无衬底 EXIF 列与星级/命令同列等宽、真值刷新与同尺寸重排不拆控件不碰交互几何（星排按压缩放跨重排保持、取消回弹后几何一致）。
/// 输入只经接缝方法驱动（星排/控件的 Track*、读屏入口、卡片按钮动作），坐标一律由真实视图 frame 换算。
/// 素材先复制到 App 自建的可写工作副本 <c>Documents/rating-control-fixtures-work</c>，收尾删除；
/// 临时设置、方向、弹窗、减少动态效果提供器与临时视图全部还原。
/// 报告写 Documents/PhotoViewer/native-rating-control-checks.txt，打印 <c>[NativeSmoke] PASS rating-control (n checks)</c> / FAIL。
/// </summary>
internal static class iOSNativeRatingControlCheck
{
    /// <summary>验收开关。</summary>
    private const string Switch = "--pv-native-rating-control-check";
    /// <summary>截图检查点开关。</summary>
    private const string SnapshotsSwitch = "--pv-native-ui-snapshots";
    /// <summary>截图检查点停留时间（覆盖外部轮询与截图）。</summary>
    private static readonly TimeSpan StageHold = TimeSpan.FromMilliseconds(1500);

    /// <summary>解析验收开关；命中即以给定目录启动异步核对。</summary>
    /// <param name="args">进程启动参数。</param>
    /// <param name="root">原生根控制器。</param>
    /// <param name="session">原生展示会话。</param>
    public static void MaybeStart(string[] args, iOSNativeRootViewController root, PhotoLoadSession session)
    {
        string? directory = null;
        for (int index = 0; index + 1 < args.Length; index++)
        {
            if (string.Equals(args[index], Switch, StringComparison.Ordinal)) directory = args[index + 1];
        }
        if (directory == null) return;
        bool snapshots = args.Contains(SnapshotsSwitch, StringComparer.Ordinal);
        _ = RunAsync(root, session, ResolveDocumentsPath(directory), snapshots);
    }

    /// <summary>相对路径按沙盒 Documents 解析（与壳层 --pv-open 同一口径）。</summary>
    /// <param name="path">绝对或相对路径。</param>
    /// <returns>绝对路径。</returns>
    private static string ResolveDocumentsPath(string path)
        => Path.IsPathRooted(path) ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), path);

    /// <summary>核对主流程：建工作副本 → 逐项断言 → 收尾还原 → 落盘并打印结论。</summary>
    /// <param name="root">原生根控制器。</param>
    /// <param name="session">原生展示会话。</param>
    /// <param name="directory">自有夹具目录（绝对路径）。</param>
    /// <param name="snapshots">是否写截图检查点并停留。</param>
    private static async Task RunAsync(iOSNativeRootViewController root, PhotoLoadSession session, string directory,
        bool snapshots)
    {
        var lines = new List<string>();
        string output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pikro");
        Directory.CreateDirectory(output);
        string report = Path.Combine(output, "native-rating-control-checks.txt");
        var probe = new RatingControlProbe(root, session, directory, snapshots, lines);
        try
        {
            await probe.ExecuteAsync();
            await probe.RestoreAsync();
            lines.Add("PASS 收尾还原：方向、设置快照、栏位显隐、筛选、当前照片、弹窗、减少动态效果提供器与临时视图回到进入本检查时的状态，" +
                "工作副本已删除");
            if (snapshots) await WriteStageAsync("done");
            await File.WriteAllLinesAsync(report, lines);
            Console.WriteLine($"[NativeSmoke] PASS rating-control ({lines.Count} checks)");
        }
        catch (Exception exception)
        {
            lines.Add($"FAIL {exception}");
            if (snapshots) await WriteStageAsync("done");
            await File.WriteAllLinesAsync(report, lines);
            Console.Error.WriteLine("[NativeSmoke] FAIL rating-control " + exception);
            try
            {
                await probe.RestoreAsync();
            }
            catch (Exception restoreFailure)
            {
                Console.Error.WriteLine("[NativeSmoke] rating-control 还原失败 " + restoreFailure.Message);
            }
        }
    }

    /// <summary>写入当前截图阶段名（外部脚本据此截图）。</summary>
    /// <param name="stage">阶段名；<c>done</c> 表示验收结束。</param>
    /// <returns>写入任务。</returns>
    private static Task WriteStageAsync(string stage)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pikro",
            "native-ui-snapshot-stage.txt");
        return File.WriteAllTextAsync(path, stage);
    }

    /// <summary>冲突夹具：两个同 stem 的 jpg（内嵌不同星级）加一份真实 sidecar。</summary>
    /// <param name="Photo">代表文件（当前照片）。</param>
    /// <param name="Group">同名合并组。</param>
    /// <param name="First"><c>.jpg</c> 成员路径。</param>
    /// <param name="Second">按 <c>.jpeg</c> 成员路径。</param>
    /// <param name="Sidecar"><c>.xmp</c> 来源路径。</param>
    private sealed record ConflictFixture(ImageFile Photo, PhotoGroup Group, string First, string Second, string Sidecar);

    /// <summary>一次验收运行的完整状态：单独持有，收尾可重入地还原全部临时改动。</summary>
    private sealed class RatingControlProbe
    {
        /// <summary>几何比较允许误差（点）。</summary>
        private const double Tolerance = .5;
        private readonly iOSNativeRootViewController _root;
        private readonly PhotoLoadSession _session;
        private readonly string _source;
        private readonly bool _snapshots;
        private readonly List<string> _lines;
        private readonly List<(ImageFile File, int Value)> _commits = [];
        private readonly List<UIView> _temporaryViews = [];
        private MainViewModel _main = null!;
        private AppSettings? _entrySettings;
        private UIInterfaceOrientation _entryOrientation;
        private string? _entryFile;
        private string _entryFilter = "All";
        private bool _entryFilm = true, _entryControl = true, _entryAnalysis;
        private Func<bool>? _popupReduceMotion;
        private string _workspace = "";
        private ConflictFixture? _conflict;
        private Action<ImageFile, int>? _onCommitted;
        private ImageFile _representative = null!;
        private bool _entryExifVisible = true;
        private bool _restored;

        /// <summary>建立一次验收运行。</summary>
        /// <param name="root">原生根控制器。</param>
        /// <param name="session">原生展示会话。</param>
        /// <param name="source">操作者提供的夹具目录（沙盒内，只读）。</param>
        /// <param name="snapshots">是否写截图检查点并停留。</param>
        /// <param name="lines">报告行。</param>
        internal RatingControlProbe(iOSNativeRootViewController root, PhotoLoadSession session, string source,
            bool snapshots, List<string> lines)
        {
            _root = root;
            _session = session;
            _source = source;
            _snapshots = snapshots;
            _lines = lines;
        }

        /// <summary>当前窗口是否走手机形态验收（常规单屏 iPhone，或折叠屏外屏等紧凑形态）。</summary>
        private bool PhoneDevice => !_root.SupportsWideLayout || _root.Form != ScreenForm.Wide;

        /// <summary>执行全部断言；异常直接上抛给入口落 FAIL。</summary>
        /// <returns>任务。</returns>
        internal async Task ExecuteAsync()
        {
            _main = iOSNativeShell.Main ?? throw new InvalidOperationException("原生壳主 VM 未就绪");
            await WaitAsync(() => _root.ViewIfLoaded?.Window != null && _root.Stage.Bounds.Width > 100
                && _root.Photo.Bounds.Width > 100, "主屏布局");
            string[] fixtures = Directory.GetFiles(_source, "*.jpg");
            if (fixtures.Length < 4)
                throw new InvalidOperationException($"星级验收需要至少 4 张自有 jpg 夹具，实际 {fixtures.Length}（{_source}）");
            _entrySettings = _main.Settings.CreateSnapshot();
            _entryOrientation = CurrentOrientation();
            _entryFile = _main.CurrentFile?.File.StorageId.Value;
            _entryFilter = _main.FileVM.FilterBar.SelectedRatingFilter;
            _entryFilm = _main.IsThumbnailViewVisible;
            _entryControl = _main.IsControlViewVisible;
            _entryAnalysis = _main.IsAnalysisViewVisible;
            _entryExifVisible = _main.IsExifViewVisible;
            _popupReduceMotion = _root.RatingPopup.ReduceMotionProvider;

            _onCommitted = (file, value) => _commits.Add((file, value));
            _root.RatingCommitted += _onCommitted;
            _workspace = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "rating-control-fixtures-work");
            if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
            Directory.CreateDirectory(_workspace);
            foreach (string fixture in fixtures) File.Copy(fixture, Path.Combine(_workspace, Path.GetFileName(fixture)), true);

            await UiDispatcher.InvokeAsync(() =>
            {
                _main.Settings.ShowRating = true;
                _main.Settings.SameNameAsOnePhoto = true;
                _main.Settings.LayoutMode = PhoneDevice ? LayoutMode.Auto : LayoutMode.Row;
                _main.IsThumbnailViewVisible = true;
                _main.IsControlViewVisible = true;
                _main.IsAnalysisViewVisible = false;
                // 默认以手机 EXIF 开关打开为核对态（横屏控制栏带 EXIF 列），收尾还原进入时的值。
                _main.IsExifViewVisible = true;
                _main.FileVM.FilterBar.SelectedRatingFilter = "All";
                foreach (var format in _main.Settings.FileFormats)
                    if (format.DisplayName == "JPG") format.IsEnabled = true;
                _root.BuildControls();
            });
            await _main.FolderVM.OpenFolderAsync(new LocalFolderRef(_workspace));
            await WaitAsync(() => _main.CurrentFile != null && _session.Image != null, "工作副本首图");
            await SettleAsync();
            _representative = _main.CurrentFile ?? throw new InvalidOperationException("工作副本没有当前照片");
            _lines.Add($"PASS 素材：{fixtures.Length} 张自有夹具（{_source}）→ 可写工作副本 {_workspace}，" +
                $"代表文件 {_representative.Name}，设备={(PhoneDevice ? "iPhone" : "iPad")}，" +
                $"窗口 {Size(_root.View!.Bounds.Size)}，安全区 {Insets(_root.View!.SafeAreaInsets)}");

            VerifyThresholds();
            await VerifyExpandedTapAsync();
            await VerifyHapticsLifetimeAsync();
            await VerifyExpandedSlideAsync();
            await VerifyExpandedCancelAsync();
            await VerifyCompactTapAsync();
            await VerifyCompactSlideAsync();
            await VerifyCompactDropAsync();
            await VerifyCompactCancelAsync();
            await VerifyCompactCrossZoneAsync();
            await VerifyPopupClosingAsync();
            await VerifyReduceMotionAsync();
            await VerifyPopupMaterialAsync();
            await VerifyConflictAsync();
            await VerifyVerticalCompactAsync();
            await VerifyAccessibilityAsync();
            await VerifyDisabledAsync();
            if (PhoneDevice) await VerifyPhoneAsync();
            else await VerifyPadAsync();
            await VerifyCardTriangleAsync();
            await VerifyPopupInputIsolationAsync();
        }

        /// <summary>收尾还原（幂等）：弹窗、临时视图、减少动态效果、设置、方向、栏位、筛选、当前照片与工作副本。</summary>
        /// <returns>任务。</returns>
        internal async Task RestoreAsync()
        {
            if (_restored || _entrySettings == null) return;
            _restored = true;
            if (_onCommitted != null)
            {
                _root.RatingCommitted -= _onCommitted;
                _onCommitted = null;
            }
            foreach (var view in _temporaryViews.ToArray())
            {
                view.RemoveFromSuperview();
                view.Dispose();
            }
            _temporaryViews.Clear();
            _root.RatingPopup.ReduceMotionProvider = _popupReduceMotion ?? (() => UIAccessibility.IsReduceMotionEnabled);
            _root.RatingPopup.CloseImmediately();
            await UiDispatcher.InvokeAsync(() =>
            {
                _main.Settings.ApplySnapshot(_entrySettings);
                _main.IsThumbnailViewVisible = _entryFilm;
                _main.IsControlViewVisible = _entryControl;
                _main.IsAnalysisViewVisible = _entryAnalysis;
                _main.IsExifViewVisible = _entryExifVisible;
                _main.FileVM.FilterBar.SelectedRatingFilter = _entryFilter;
                _root.SupportedOrientationsOverride = null;
                _root.SetNeedsUpdateOfSupportedInterfaceOrientations();
            });
            await SettleAsync();
            if (CurrentOrientation() != _entryOrientation)
            {
                var mask = _entryOrientation switch
                {
                    UIInterfaceOrientation.Portrait => UIInterfaceOrientationMask.Portrait,
                    UIInterfaceOrientation.PortraitUpsideDown => UIInterfaceOrientationMask.PortraitUpsideDown,
                    UIInterfaceOrientation.LandscapeLeft => UIInterfaceOrientationMask.LandscapeLeft,
                    UIInterfaceOrientation.LandscapeRight => UIInterfaceOrientationMask.LandscapeRight,
                    _ => UIInterfaceOrientationMask.Portrait,
                };
                try
                {
                    await RequestOrientationAsync(mask);
                }
                catch (InvalidOperationException exception)
                {
                    Console.WriteLine("[NativeSmoke] rating-control 收尾旋转未生效：" + exception.Message);
                }
            }
            // 先回到操作者的源目录再删工作副本：当前照片不能停在一个即将消失的目录里。
            if (Directory.Exists(_source))
            {
                await _main.FolderVM.OpenFolderAsync(new LocalFolderRef(_source));
                await WaitAsync(() => _main.CurrentFile != null, "回到源目录");
                if (_entryFile is { Length: > 0 })
                {
                    var target = _main.FolderVM.AllFiles.FirstOrDefault(file => file.File.StorageId.Value == _entryFile);
                    if (target != null) await _main.FolderVM.OpenImageAsync(target.File);
                }
            }
            await UiDispatcher.InvokeAsync(_root.BuildControls);
            await SettleAsync();
            if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
        }

        /// <summary>记录一个截图检查点并停留，供外部脚本截图。</summary>
        /// <param name="stage">检查点名（与截图文件名一致）。</param>
        /// <returns>任务。</returns>
        private async Task HoldAsync(string stage)
        {
            if (!_snapshots) return;
            _lines.Add($"STAGE {stage}");
            await WriteStageAsync(stage);
            await Task.Delay(StageHold);
        }

        #region 临时控件与坐标换算

        /// <summary>控件入口的默认展开方向（与根控制器同一张共享方向表）。</summary>
        /// <returns>弹窗方向。</returns>
        private RatingPopupDirection DefaultDirection() => RatingControlGeometry.PopupDirection(
            _root.Form, _main.IsRowLayout, _root.NotchOnLeft, RatingPopupAnchor.Control);

        /// <summary>
        /// 建一个临时星级控件：接线与根控制器一致（同一个写回入口、同一个弹窗实例、同一个开弹窗回调），
        /// 挂到舞台上供几何与手势核对，收尾统一摘除。
        /// </summary>
        /// <param name="frame">舞台坐标中的槽位矩形。</param>
        /// <param name="horizontal">槽位主轴是否水平。</param>
        /// <param name="direction">弹窗展开方向。</param>
        /// <returns>已接线的控件。</returns>
        private iOSRatingControl CreateStandalone(CGRect frame, bool horizontal, Func<RatingPopupDirection> direction)
        {
            var control = new iOSRatingControl { Frame = frame, Horizontal = horizontal };
            control.CommitRequested = value =>
            {
                if (_main.CurrentFile is { } file) _ = CommitAsync(control, file, value);
            };
            control.PopupRequested = () =>
            {
                if (_main.CurrentFile is not { } file) return false;
                _root.RatingPopup.Open(file, control.Capsule, RatingPopupAnchor.Control, direction(),
                    horizontalRow: control.Horizontal, focusTarget: control);
                return true;
            };
            control.Popup = _root.RatingPopup;
            _root.Stage.AddSubview(control);
            _temporaryViews.Add(control);
            LayoutControl(control);
            return control;
        }

        /// <summary>写回后按磁盘真值刷新临时控件（与根控制器 <c>UpdateRatingControls</c> 同一口径）。</summary>
        /// <param name="control">发起提交的控件。</param>
        /// <param name="file">目标照片。</param>
        /// <param name="value">写入值。</param>
        /// <returns>任务。</returns>
        private async Task CommitAsync(iOSRatingControl control, ImageFile file, int value)
        {
            await _root.RateAsync(file, value);
            RefreshControl(control);
        }

        /// <summary>把当前照片的真值同步到临时控件（值、冲突、可用）。</summary>
        /// <param name="control">临时控件。</param>
        private void RefreshControl(iOSRatingControl control)
        {
            var file = _main.CurrentFile;
            control.SetState(Math.Max(0, file?.Rating ?? 0), file?.HasRatingConflict ?? false, file != null);
            LayoutControl(control);
        }

        /// <summary>设置槽位 frame 并强制布局（形态与胶囊都在 LayoutSubviews 里判定）。</summary>
        /// <param name="control">目标控件。</param>
        /// <param name="width">槽位宽。</param>
        /// <param name="height">槽位高。</param>
        /// <param name="horizontal">槽位主轴是否水平。</param>
        private static void ApplySlot(iOSRatingControl control, double width, double height, bool horizontal)
        {
            control.Horizontal = horizontal;
            control.Frame = new CGRect(control.Frame.X, control.Frame.Y, width, height);
            LayoutControl(control);
        }

        /// <summary>控件与其星排各强制一轮布局（星排格子只在自身 LayoutSubviews 里落位）。</summary>
        /// <param name="control">目标控件。</param>
        private static void LayoutControl(iOSRatingControl control)
        {
            control.SetNeedsLayout();
            control.LayoutIfNeeded();
            control.Row.SetNeedsLayout();
            control.Row.LayoutIfNeeded();
        }

        /// <summary>摘除临时视图并释放托管句柄。</summary>
        /// <param name="view">临时视图。</param>
        private void RemoveView(UIView view)
        {
            _temporaryViews.Remove(view);
            view.RemoveFromSuperview();
            view.Dispose();
        }

        /// <summary>舞台中部的一个槽位矩形（横向居中）。</summary>
        /// <param name="width">槽位宽。</param>
        /// <param name="height">槽位高。</param>
        /// <param name="fraction">纵向位置比例（0–1，取矩形中心）。</param>
        /// <returns>舞台坐标矩形。</returns>
        private CGRect Centered(double width, double height, double fraction)
        {
            var stage = _root.Stage.Bounds;
            return new CGRect(((double)stage.Width - width) / 2, (double)stage.Height * fraction - height / 2, width, height);
        }

        /// <summary>星排格子的中心点（星排自身坐标）。</summary>
        /// <param name="row">星排。</param>
        /// <param name="value">星级值（0–5）。</param>
        /// <returns>格子中心。</returns>
        private static CGPoint SlotCenter(iOSRatingRow row, int value)
        {
            // 星排格子只在自身 LayoutSubviews 里落位：读数前强制一轮，避免读到全零 frame。
            row.SetNeedsLayout();
            row.LayoutIfNeeded();
            var frame = row.SlotViews[value].Frame;
            return new CGPoint(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
        }

        /// <summary>控件胶囊中心（控件自身坐标）。</summary>
        /// <param name="control">星级控件。</param>
        /// <returns>中心点。</returns>
        private CGPoint CapsuleCenter(iOSRatingControl control)
        {
            var capsule = control.Capsule.Frame;
            return new CGPoint(capsule.X + capsule.Width / 2, capsule.Y + capsule.Height / 2);
        }

        /// <summary>视图在宿主（星级弹窗的父视图）坐标中的矩形。</summary>
        /// <param name="view">目标视图。</param>
        /// <returns>宿主坐标矩形。</returns>
        private CGRect FrameInHost(UIView view) => view.ConvertRectToView(view.Bounds, _root.View!);

        /// <summary>视图在舞台坐标中的矩形。</summary>
        /// <param name="view">目标视图。</param>
        /// <returns>舞台坐标矩形。</returns>
        private CGRect FrameInStage(UIView view) => view.ConvertRectToView(view.Bounds, _root.Stage);

        /// <summary>视图在控制栏文档坐标中的矩形（玻璃容器内容区与文档同坐标）。</summary>
        /// <param name="view">目标视图。</param>
        /// <returns>文档坐标矩形。</returns>
        private CGRect FrameInBar(UIView view) => view.ConvertRectToView(view.Bounds, _root.ControlBar);

        /// <summary>视图在星排坐标中的矩形（格子/星排相对关系）。</summary>
        /// <param name="view">目标视图。</param>
        /// <returns>星排坐标矩形。</returns>
        private CGRect FrameInRow(UIView view) => view.ConvertRectToView(view.Bounds, _root.ControlBar.RatingControl.Row);

        #endregion

        #region 写回与等待

        /// <summary>触感计数器快照。</summary>
        /// <returns>选择触感与提交触感次数。</returns>
        private static (int Selection, int Commit) Haptics()
            => (iOSRatingHaptics.SelectionCount, iOSRatingHaptics.CommitCount);

        /// <summary>关闭星级弹窗并等退场动画结束（避免下一轮重新打开时新旧面板重叠）。</summary>
        /// <returns>任务。</returns>
        private async Task EnsurePopupClosedAsync()
        {
            _root.RatingPopup.CloseImmediately();
            await Task.Delay(60);
        }

        /// <summary>按共享写回路径设置一个已知星级（不经根控制器的提交事件，不影响写回计数）。</summary>
        /// <param name="file">目标照片。</param>
        /// <param name="value">星级。</param>
        /// <returns>任务。</returns>
        private async Task SetRatingAsync(ImageFile file, int value)
        {
            await _main.SetRatingAsync(file, value);
            await WaitAsync(() => file.Rating == value, $"写回 {value} 星（{file.Name}）");
            await WaitForDiskAsync(file, value, "已知星级落盘");
        }

        /// <summary>把指定照片变成当前照片并等主图就绪。</summary>
        /// <param name="file">目标照片。</param>
        /// <returns>任务。</returns>
        private async Task OpenFileAsync(ImageFile file)
        {
            if (!ReferenceEquals(_main.CurrentFile, file)) await _main.FolderVM.OpenImageAsync(file.File);
            await WaitAsync(() => ReferenceEquals(_main.CurrentFile, file), $"当前照片切到 {file.Name}");
            await SettleAsync();
        }

        /// <summary>等待文件内存星级与磁盘真值都到指定值（评分写回是异步事务）。</summary>
        /// <param name="file">目标照片。</param>
        /// <param name="value">期望值。</param>
        /// <param name="label">失败标签。</param>
        /// <returns>任务。</returns>
        private async Task WaitForFileRatingAsync(ImageFile file, int value, string label)
        {
            await WaitAsync(() => file.Rating == value, $"{label}：内存星级 {value}（实际 {file.Rating}）", 30);
            await WaitForDiskAsync(file, value, label);
        }

        /// <summary>轮询磁盘真值（内嵌 XMP）。</summary>
        /// <param name="file">目标照片。</param>
        /// <param name="value">期望值。</param>
        /// <param name="label">失败标签。</param>
        /// <returns>任务。</returns>
        private static async Task WaitForDiskAsync(ImageFile file, int value, string label)
        {
            int last = int.MinValue;
            for (int attempt = 0; attempt < 300; attempt++)
            {
                last = await ReadDiskRatingAsync(file);
                if (last == value) return;
                await Task.Delay(40);
            }
            throw new InvalidOperationException($"{label}：磁盘真值 {last} ≠ 期望 {value}（{file.Name}）");
        }

        /// <summary>读文件的内嵌 XMP 星级（磁盘真值）。</summary>
        /// <param name="file">目标照片。</param>
        /// <returns>星级（非 Rated 按 0）。</returns>
        private static async Task<int> ReadDiskRatingAsync(ImageFile file)
        {
            string path = file.File.TryGetLocalPath()
                ?? throw new InvalidOperationException($"无法读取本地路径：{file.Name}");
            var snapshot = await XmpRatingStoreFactory.Create(new LocalFileRef(path)).ReadAsync();
            return snapshot.State == XmpRatingState.Rated ? snapshot.Value ?? 0 : 0;
        }

        /// <summary>读一个来源自身在磁盘上的星级。</summary>
        /// <param name="source">评分来源。</param>
        /// <returns>星级（非 Rated 按 0）。</returns>
        private static async Task<int> ReadSourceRatingAsync(RatingSourceState source)
        {
            var snapshot = await XmpRatingStoreFactory.Create(source.File).ReadAsync();
            return snapshot.State == XmpRatingState.Rated ? snapshot.Value ?? 0 : 0;
        }

        #endregion

        #region 冲突夹具

        /// <summary>
        /// 在可写工作副本里建立 <c>rating-conflict</c> 组：<c>.jpg</c> 内嵌 4、<c>.jpeg</c> 内嵌 2、
        /// 同名 sidecar 写 1，重开目录后作为当前照片（RATING-04 的冲突前提）。
        /// </summary>
        /// <returns>冲突夹具。</returns>
        private async Task<ConflictFixture> CreateConflictAsync()
        {
            string first = Path.Combine(_workspace, "rating-conflict.jpg");
            string second = Path.Combine(_workspace, "rating-conflict.jpeg");
            string sidecar = Path.Combine(_workspace, "rating-conflict.xmp");
            string[] seeds = Directory.GetFiles(_workspace, "*.jpg")
                .Where(path => !Path.GetFileName(path).StartsWith("rating-conflict", StringComparison.Ordinal))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            if (seeds.Length < 2) throw new InvalidOperationException("工作副本里没有两张可用于冲突夹具的 jpg");
            File.Copy(seeds[0], first, true);
            File.Copy(seeds[1], second, true);
            await XmpRatingStoreFactory.Create(new LocalFileRef(first)).WriteAsync(4, true);
            await XmpRatingStoreFactory.Create(new LocalFileRef(second)).WriteAsync(2, true);
            await File.WriteAllTextAsync(sidecar,
                "<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description rdf:about='' xmlns:xmp='http://ns.adobe.com/xap/1.0/' xmp:Rating='1'/></rdf:RDF></x:xmpmeta>");
            await UiDispatcher.InvokeAsync(() => _main.FileVM.FilterBar.SelectedRatingFilter = "All");
            await _main.FolderVM.OpenFolderAsync(new LocalFolderRef(_workspace));
            await WaitAsync(() => _main.FolderVM.AllFiles.Any(file => file.Name == "rating-conflict.jpg"), "冲突夹具枚举");
            var member = _main.FolderVM.AllFiles.First(file => file.Name == "rating-conflict.jpg");
            var group = member.Group ?? throw new InvalidOperationException("冲突夹具未按同名合并成组");
            if (group.Files.Count != 2)
                throw new InvalidOperationException($"冲突夹具组应含 2 个文件，实际 {group.Files.Count}");
            foreach (var file in group.Files) await file.LoadExifDataAsync();
            var photo = group.Representative;
            await _main.FolderVM.OpenImageAsync(photo.File);
            await WaitAsync(() => ReferenceEquals(_main.CurrentFile, photo) && photo.HasRatingConflict, "冲突状态就绪");
            await SettleAsync();
            return new ConflictFixture(photo, group, first, second, sidecar);
        }

        /// <summary>把已存在的冲突夹具重新写成冲突态（组内取值不同）并刷新内存真值。</summary>
        /// <param name="fixture">冲突夹具。</param>
        /// <returns>任务。</returns>
        private async Task RebuildConflictAsync(ConflictFixture fixture)
        {
            await XmpRatingStoreFactory.Create(new LocalFileRef(fixture.First)).WriteAsync(4, true);
            await XmpRatingStoreFactory.Create(new LocalFileRef(fixture.Second)).WriteAsync(2, true);
            await XmpRatingStoreFactory.Create(new LocalFileRef(fixture.Sidecar)).WriteAsync(1, true);
            foreach (var member in fixture.Group.Files) await member.RefreshMetadataAsync();
            await OpenFileAsync(fixture.Photo);
            await WaitAsync(() => fixture.Photo.HasRatingConflict, "冲突状态重建");
            await SettleAsync();
        }

        /// <summary>按真实写回路径把整组写成一个值（冲突随之解除）。</summary>
        /// <param name="fixture">冲突夹具。</param>
        /// <param name="value">星级。</param>
        /// <returns>任务。</returns>
        private async Task ResolveConflictAsync(ConflictFixture fixture, int value)
        {
            await _main.SetRatingAsync(fixture.Photo, value);
            await WaitAsync(() => !fixture.Photo.HasRatingConflict, $"冲突消解为 {value} 星");
            await WaitForFileRatingAsync(fixture.Photo, value, "冲突消解落盘");
            await SettleAsync();
        }

        #endregion

        #region 断言 1–4：展开态

        /// <summary>RATING-07 形态阈值：槽位主轴达到固有长度即展开，否则紧凑；胶囊长度与居中取共享几何。</summary>
        private void VerifyThresholds()
        {
            var control = CreateStandalone(new CGRect(0, 0, 260, RatingControlGeometry.Thickness), true, DefaultDirection);
            try
            {
                double expandedLength = RatingControlGeometry.ExpandedLength;
                double thickness = RatingControlGeometry.Thickness;
                var cases = new (double Main, double Cross, bool Horizontal, RatingControlForm Form)[]
                {
                    (expandedLength - 1, thickness, true, RatingControlForm.Compact),
                    (expandedLength, thickness, true, RatingControlForm.Expanded),
                    (expandedLength - 1, thickness, false, RatingControlForm.Compact),
                    (expandedLength, thickness, false, RatingControlForm.Expanded),
                };
                foreach (var item in cases)
                {
                    double width = item.Horizontal ? item.Main : item.Cross;
                    double height = item.Horizontal ? item.Cross : item.Main;
                    ApplySlot(control, width, height, item.Horizontal);
                    string context = $"{width:0.#}×{height:0.#}（{(item.Horizontal ? "横" : "竖")}）";
                    if (control.Form != item.Form)
                        throw new InvalidOperationException($"{context} 槽位判定为 {control.Form}，期望 {item.Form}");
                    if (control.Form != RatingControlGeometry.ResolveForm(item.Main))
                        throw new InvalidOperationException($"{context} 形态与 ResolveForm({item.Main:0.#}) 不一致");
                }

                ApplySlot(control, 260, thickness, true);
                var expanded = control.CapsuleFrame;
                if (Math.Abs(expanded.Width - expandedLength) > Tolerance
                    || Math.Abs(expanded.X - (260 - expandedLength) / 2) > Tolerance
                    || Math.Abs(expanded.Height - thickness) > Tolerance)
                    throw new InvalidOperationException($"260 槽位里的展开胶囊 {Rect(expanded)} 不是 {expandedLength:0.#} 长居中");

                ApplySlot(control, 150, thickness, true);
                var compact = control.CapsuleFrame;
                if (Math.Abs(compact.X) > Tolerance || Math.Abs(compact.Width - 150) > Tolerance
                    || Math.Abs(compact.Height - thickness) > Tolerance)
                    throw new InvalidOperationException($"150 槽位里的紧凑胶囊 {Rect(compact)} 未铺满槽位主轴");

                // 紧凑态星簇 / 图标加数字阈值与横竖排排版核对（RATING-07）。
                double minStep = RatingControlGeometry.CompactClusterMinStep;
                double threshold5 = thickness + (RatingControlGeometry.CompactItemCount(false) - 1) * minStep;
                double threshold6 = thickness + (RatingControlGeometry.CompactItemCount(true) - 1) * minStep;

                control.SetState(3, conflict: false, enabled: true);
                ApplySlot(control, threshold5, thickness, true);
                if (control.CompactStyle != RatingCompactStyle.Cluster || !control.Cluster.BadgeIconView.Hidden)
                    throw new InvalidOperationException($"无冲突 {threshold5:0.#} 槽位应为星簇，实际 {control.CompactStyle}");

                control.SetState(3, conflict: true, enabled: true);
                if (control.CompactStyle != RatingCompactStyle.Badge
                    || control.Cluster.BadgeIconView.Hidden || control.Cluster.BadgeDigitLabel.Hidden
                    || control.Cluster.BadgeSymbolName != iOSSymbols.RatingWarning
                    || control.Cluster.BadgeDigitLabel.Text != "3")
                    throw new InvalidOperationException(
                        $"冲突态在 {threshold5:0.#} 槽位应切为警示图标加数字 3，实际 {control.CompactStyle}/{control.Cluster.BadgeSymbolName}/{control.Cluster.BadgeDigitLabel.Text}");

                ApplySlot(control, threshold6, thickness, true);
                if (control.CompactStyle != RatingCompactStyle.Cluster || !control.Cluster.BadgeIconView.Hidden)
                    throw new InvalidOperationException($"冲突态 {threshold6:0.#} 槽位应保持星簇，实际 {control.CompactStyle}");

                // 横排图标在左、数字在右（0 星与正星）。
                control.SetState(4, conflict: false, enabled: true);
                ApplySlot(control, 86, thickness, true);
                if (control.CompactStyle != RatingCompactStyle.Badge
                    || control.Cluster.BadgeSymbolName != iOSSymbols.RatingStarFilled
                    || control.Cluster.BadgeDigitLabel.Text != "4")
                    throw new InvalidOperationException($"横排 86 槽位正星应为实心星加数字 4，实际 {control.CompactStyle}/{control.Cluster.BadgeSymbolName}/{control.Cluster.BadgeDigitLabel.Text}");
                var hIcon = control.Cluster.BadgeIconView.Frame;
                var hDigit = control.Cluster.BadgeDigitLabel.Frame;
                if (hIcon.GetMaxX() >= hDigit.X)
                    throw new InvalidOperationException($"横排图标加数字未呈左图右数：icon={Rect(hIcon)} digit={Rect(hDigit)}");

                control.SetState(0, conflict: false, enabled: true);
                if (control.Cluster.BadgeSymbolName != iOSSymbols.RatingStar
                    || control.Cluster.BadgeIconView.Hidden
                    || !control.Cluster.BadgeDigitLabel.Hidden
                    || Math.Abs((double)control.Cluster.BadgeIconView.Center.X - 43) > Tolerance)
                    throw new InvalidOperationException(
                        $"横排 0 星应仅居中显示描边星并隐藏数字，实际 {control.Cluster.BadgeSymbolName}/digitHidden={control.Cluster.BadgeDigitLabel.Hidden}");

                control.SetState(0, conflict: true, enabled: true);
                if (control.Cluster.BadgeSymbolName != iOSSymbols.RatingWarning
                    || control.Cluster.BadgeIconView.Hidden
                    || !control.Cluster.BadgeDigitLabel.Hidden)
                    throw new InvalidOperationException(
                        $"横排 0 星冲突应仅居中显示警示三角并隐藏数字，实际 {control.Cluster.BadgeSymbolName}/digitHidden={control.Cluster.BadgeDigitLabel.Hidden}");

                // 竖排图标在上、数字在下（横屏控制栏典型高度 86）。
                control.SetState(3, conflict: true, enabled: true);
                ApplySlot(control, thickness, 86, false);
                if (control.CompactStyle != RatingCompactStyle.Badge
                    || control.Cluster.BadgeSymbolName != iOSSymbols.RatingWarning
                    || control.Cluster.BadgeDigitLabel.Text != "3")
                    throw new InvalidOperationException($"竖排 86 槽位冲突应为警示图标加数字 3，实际 {control.CompactStyle}/{control.Cluster.BadgeSymbolName}/{control.Cluster.BadgeDigitLabel.Text}");
                var vIcon = control.Cluster.BadgeIconView.Frame;
                var vDigit = control.Cluster.BadgeDigitLabel.Frame;
                double vCapTop = (double)(control.Cluster.BadgeDigitLabel.Font.Ascender - control.Cluster.BadgeDigitLabel.Font.CapHeight);
                if (vIcon.GetMidY() >= vDigit.GetMidY() || vIcon.GetMaxY() >= vDigit.Y + vCapTop)
                    throw new InvalidOperationException($"竖排图标加数字未呈上图下数：icon={Rect(vIcon)} digit={Rect(vDigit)}");

                _lines.Add($"PASS RATING-07 形态与紧凑阈值：{expandedLength - 1:0.#}×{thickness:0.#} 紧凑、{expandedLength:0.#}×{thickness:0.#} 展开、" +
                    $"{thickness:0.#}×{expandedLength - 1:0.#} 紧凑、{thickness:0.#}×{expandedLength:0.#} 展开；" +
                    $"星簇最小步长 {minStep:0.#}（无冲突 {threshold5:0.#} / 冲突 {threshold6:0.#}），低于阈值切图标加数字（横排左图右数、竖排上图下数）");
            }
            finally
            {
                RemoveView(control);
            }
        }

        /// <summary>RATING-07 展开态点按：一次手势一次写回，纯点按不产生选择触感。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyExpandedTapAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                var row = control.Row;
                var baseline = Haptics();
                int before = _commits.Count;
                var point = SlotCenter(row, 4);
                row.TrackBegan(point);
                row.TrackEnded(point);
                await WaitAsync(() => _commits.Count == before + 1, "展开态点按写回一次");
                var commit = _commits[before];
                if (commit.Value != 4)
                    throw new InvalidOperationException($"展开态点按写回 {commit.Value} ≠ 4");
                if (!ReferenceEquals(commit.File, file))
                    throw new InvalidOperationException($"展开态点按写回的不是当前照片：{commit.File.Name}");
                var after = Haptics();
                if (after.Selection != baseline.Selection)
                    throw new InvalidOperationException($"纯点按产生了 {after.Selection - baseline.Selection} 次选择触感");
                if (after.Commit != baseline.Commit + 1)
                    throw new InvalidOperationException($"提交触感增量 {after.Commit - baseline.Commit} ≠ 1");
                await WaitForFileRatingAsync(file, 4, "展开态点按");
                RefreshControl(control);
                if (control.Value != 4)
                    throw new InvalidOperationException($"写回后控件显示 {control.Value} ≠ 4");
                _lines.Add($"PASS RATING-07 展开态点按：4 号格按下—抬起写回 1 次（值 4），选择触感 " +
                    $"{after.Selection - baseline.Selection} 次、提交触感 1 次，内存与磁盘真值均为 4");
            }
            finally
            {
                RemoveView(control);
            }
        }

        /// <summary>
        /// RATING-07 触感复用：同一星排三次真实 Track* 提交复用同一对生成器，交互数不增，
        /// 触感计数与磁盘真值逐次到位。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyHapticsLifetimeAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 0);
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                var row = control.Row;
                var selection = row.Interactions.OfType<UISelectionFeedbackGenerator>().Single();
                var impact = row.Interactions.OfType<UIImpactFeedbackGenerator>().Single();
                int interactions = row.Interactions.Length;
                var baseline = Haptics();
                foreach (int value in new[] { 2, 4, 5 })
                {
                    int before = _commits.Count;
                    var point = SlotCenter(row, value);
                    row.TrackBegan(point);
                    row.TrackEnded(point);
                    await WaitAsync(() => _commits.Count == before + 1, $"触感复用写入 {value} 星");
                    if (_commits[before].Value != value)
                        throw new InvalidOperationException($"触感复用写回 {_commits[before].Value} ≠ {value}");
                    await WaitForFileRatingAsync(file, value, $"触感复用写入 {value} 星");
                    RefreshControl(control);
                    if (row.Interactions.Length != interactions
                        || row.Interactions.OfType<UISelectionFeedbackGenerator>().Single().Handle != selection.Handle
                        || row.Interactions.OfType<UIImpactFeedbackGenerator>().Single().Handle != impact.Handle)
                        throw new InvalidOperationException("重复提交后星排的触感生成器或交互数发生变化");
                }
                var after = Haptics();
                if (selection.View is not { } selectionView || selectionView.Handle != row.Handle
                    || impact.View is not { } impactView || impactView.Handle != row.Handle)
                    throw new InvalidOperationException("触感生成器未以该星排为归属（不应使用无参生成器）");
                if (after.Selection != baseline.Selection || after.Commit != baseline.Commit + 3)
                    throw new InvalidOperationException(
                        $"触感增量 selection={after.Selection - baseline.Selection}、commit={after.Commit - baseline.Commit}（期望 0/3）");
                _lines.Add($"PASS RATING-07 触感复用：同一星排三次真实点按提交复用同一对生成器，" +
                    $"交互数恒为 {interactions}（选择/轻冲击各 1），提交触感 +3、选择触感 0，磁盘真值逐次到位");
            }
            finally
            {
                RemoveView(control);
            }
        }

        /// <summary>RATING-07 展开态滑动：预览逐档跟随、每跨一档一次选择触感，抬手前不写盘。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyExpandedSlideAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                var row = control.Row;
                var baseline = Haptics();
                int before = _commits.Count;
                row.TrackBegan(SlotCenter(row, 1));
                if (row.Preview != 1)
                    throw new InvalidOperationException($"起手预览 {row.Preview} ≠ 1");
                var previews = new List<int> { 1 };
                foreach (int value in new[] { 2, 3, 4 })
                {
                    row.TrackMoved(SlotCenter(row, value));
                    if (row.Preview != value)
                        throw new InvalidOperationException($"滑动到 {value} 时预览 {row.Preview} ≠ {value}");
                    previews.Add(value);
                }
                var afterMoves = Haptics();
                if (afterMoves.Selection != baseline.Selection + 3)
                    throw new InvalidOperationException($"三次跨档的选择触感增量 {afterMoves.Selection - baseline.Selection} ≠ 3");
                if (_commits.Count != before)
                    throw new InvalidOperationException($"滑动过程中写回了 {_commits.Count - before} 次");
                int midDisk = await ReadDiskRatingAsync(file);
                if (midDisk != 2)
                    throw new InvalidOperationException($"滑动过程中磁盘被改写为 {midDisk} 星");
                row.TrackEnded(SlotCenter(row, 4));
                await WaitAsync(() => _commits.Count == before + 1, "滑动抬手写回一次");
                if (_commits[before].Value != 4)
                    throw new InvalidOperationException($"滑动抬手写回 {_commits[before].Value} ≠ 4");
                await WaitForFileRatingAsync(file, 4, "滑动抬手");
                RefreshControl(control);
                if (control.Value != 4)
                    throw new InvalidOperationException($"写回后控件显示 {control.Value} ≠ 4");
                _lines.Add($"PASS RATING-07 展开态滑动：1→2→3→4 预览序列 {string.Join(",", previews)}、选择触感 3 次、" +
                    "抬手 1 次写回（值 4）；抬手前 0 次写回且磁盘保持 2 星");
            }
            finally
            {
                RemoveView(control);
            }
        }

        /// <summary>RATING-07 取消语义：滑回原值不写、交叉轴越出取消带预览清空且不写、系统打断不写。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyExpandedCancelAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 4);
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                var row = control.Row;
                int before = _commits.Count;
                row.TrackBegan(SlotCenter(row, 3));
                row.TrackMoved(SlotCenter(row, 4));
                row.TrackEnded(SlotCenter(row, 4));
                if (_commits.Count != before)
                    throw new InvalidOperationException("滑回原值仍写回了星级");
                if (row.Preview != null)
                    throw new InvalidOperationException("滑回原值抬手后预览未清空");

                row.TrackBegan(SlotCenter(row, 4));
                var center = SlotCenter(row, 4);
                var outside = new CGPoint(center.X, row.Bounds.Height + RatingControlGeometry.CancelSlop + 2);
                row.TrackMoved(outside);
                if (row.Preview != null)
                    throw new InvalidOperationException($"越出取消带（交叉轴 {outside.Y:0.#}）后预览仍为 {row.Preview}");
                row.TrackEnded(outside);
                if (_commits.Count != before)
                    throw new InvalidOperationException("在取消带外抬手仍写回了星级");

                row.TrackBegan(SlotCenter(row, 2));
                row.TrackMoved(SlotCenter(row, 3));
                row.TrackCancelled();
                if (row.Preview != null)
                    throw new InvalidOperationException("TrackCancelled 后预览未清空");
                if (_commits.Count != before)
                    throw new InvalidOperationException("TrackCancelled 仍写回了星级");

                int disk = await ReadDiskRatingAsync(file);
                if (disk != 4)
                    throw new InvalidOperationException($"取消路径改写了磁盘（{disk} 星）");
                _lines.Add("PASS RATING-07 手势取消：滑回原值 0 次写回；交叉轴越出取消带时预览清空、抬手 0 次写回；" +
                    "TrackCancelled 0 次写回，磁盘保持 4 星");
            }
            finally
            {
                RemoveView(control);
            }
        }

        #endregion

        #region 断言 5–9：紧凑态与弹窗

        /// <summary>RATING-07 紧凑态点按：打开星级胶囊、微小位移保持弹窗、点弹窗星排一次写回。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyCompactTapAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 4);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var capsule = CapsuleCenter(control);
                control.TrackBegan(capsule);
                if (!popup.IsOpen)
                    throw new InvalidOperationException("紧凑态起手没有打开星级弹窗");
                if (popup.Mode != RatingPopupMode.Selector)
                    throw new InvalidOperationException($"非冲突弹窗形态为 {popup.Mode}");
                if (popup.Direction != RatingPopupDirection.Up)
                    throw new InvalidOperationException($"竖屏/行布局弹窗方向为 {popup.Direction} ≠ Up");
                var capsuleHost = FrameInHost(control.Capsule);
                double gap = DesignTokens.RatingPopupGap;
                if (popup.PanelFrame.MaxY > (double)capsuleHost.Y - gap + Tolerance)
                    throw new InvalidOperationException(
                        $"弹窗底边 {popup.PanelFrame.MaxY:0.#} 未停在胶囊顶 {capsuleHost.Y:0.#} 上方 {gap:0.#} 点");
                RequirePanelInsideSafeArea("紧凑态弹窗");

                var nudged = new CGPoint(capsule.X + RatingControlGeometry.TapSlop / 2, capsule.Y);
                control.TrackMoved(nudged);
                if (!popup.IsOpen)
                    throw new InvalidOperationException("小于点按阈值的移动关闭了弹窗");
                if (popup.TrackingRow is not { } tracking)
                    throw new InvalidOperationException("星级胶囊没有可续接的星排");
                if (tracking.Preview != null)
                    throw new InvalidOperationException($"小于点按阈值的移动出现了预览 {tracking.Preview}");
                RequireSelectorGeometry(popup, tracking, horizontal: true);
                control.TrackEnded(nudged);
                if (!popup.IsOpen)
                    throw new InvalidOperationException("点按抬手关闭了弹窗");
                if (_commits.Count != before)
                    throw new InvalidOperationException("点按抬手写回了星级");

                var point = SlotCenter(tracking, 2);
                tracking.TrackBegan(point);
                tracking.TrackEnded(point);
                await WaitAsync(() => _commits.Count == before + 1, "弹窗星排点选写回一次");
                if (_commits[before].Value != 2)
                    throw new InvalidOperationException($"弹窗星排点选写回 {_commits[before].Value} ≠ 2");
                await WaitForFileRatingAsync(file, 2, "紧凑态弹窗写回");
                await WaitAsync(() => !popup.IsOpen, "写回成功后弹窗收起");
                RefreshControl(control);
                if (control.Value != 2)
                    throw new InvalidOperationException($"写回后控件显示 {control.Value} ≠ 2");
                _lines.Add($"PASS RATING-07 紧凑态点按：起手打开星级胶囊（方向 Up，底边在胶囊顶上方 ≥{gap:0.#} 点、面板在安全区内），" +
                    $"小于点按阈值的移动不预览、抬手 0 次写回并保持弹窗；点弹窗 2 号星写回 1 次（值 2）后弹窗收起、控件显示 2");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>
        /// RATING-07 紧凑态滑动区：越过点按阈值后仍按原值等待第一个步距，
        /// 之后相对增减；到 5 后继续外拉锚点跟手，反向一个步距立即降档且无回拉死区。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyCompactSlideAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var haptics = Haptics();
                var capsule = CapsuleCenter(control);
                double step = RatingControlGeometry.SlideStep;
                double subStep = (RatingControlGeometry.TapSlop + step) / 2;
                control.TrackBegan(capsule);
                if (popup.TrackingRow is not { } tracking)
                    throw new InvalidOperationException("紧凑态滑动没有可续接的星排");
                control.TrackMoved(new CGPoint(capsule.X + subStep, capsule.Y));
                if (tracking.Preview != 2)
                    throw new InvalidOperationException($"越过阈值但不足一步的预览 {tracking.Preview} ≠ 2");
                var afterFirstPreview = Haptics();
                if (afterFirstPreview.Selection != haptics.Selection)
                    throw new InvalidOperationException("以原值建立首次预览时产生了选择触感");
                if (tracking.DropHoveredSlot != null)
                    throw new InvalidOperationException("滑动区出现了拖放区 hover");
                if (_commits.Count != before)
                    throw new InvalidOperationException("滑动预览阶段写回了星级");
                control.TrackMoved(new CGPoint(capsule.X + step, capsule.Y));
                if (tracking.Preview != 3 || control.Preview != 3 || control.Cluster.Value != 3)
                    throw new InvalidOperationException(
                        $"相对 1 步（{step:0.#} 点）后预览 row={tracking.Preview} control={control.Preview} cluster={control.Cluster.Value} ≠ 3");
                control.TrackMoved(new CGPoint(capsule.X + step * 2, capsule.Y));
                if (tracking.Preview != 4 || control.Preview != 4 || control.Cluster.Value != 4)
                    throw new InvalidOperationException(
                        $"相对 2 步后预览 row={tracking.Preview} control={control.Preview} cluster={control.Cluster.Value} ≠ 4");
                control.TrackMoved(new CGPoint(capsule.X + step * 4, capsule.Y));
                if (tracking.Preview != 5)
                    throw new InvalidOperationException($"相对 4 步后预览 {tracking.Preview} ≠ 5");
                control.TrackMoved(new CGPoint(capsule.X + step * 5, capsule.Y));
                if (tracking.Preview != 5)
                    throw new InvalidOperationException($"5 星继续外拉后预览 {tracking.Preview} ≠ 5");
                control.TrackMoved(new CGPoint(capsule.X + step * 4, capsule.Y));
                if (tracking.Preview != 4)
                    throw new InvalidOperationException($"从 5 星反向 {step:0.#} 点未立即降为 4（预览 {tracking.Preview}）");
                control.TrackEnded(new CGPoint(capsule.X + step * 4, capsule.Y));
                await WaitAsync(() => _commits.Count == before + 1, "紧凑态相对滑动写回一次");
                if (_commits[before].Value != 4)
                    throw new InvalidOperationException($"紧凑态相对滑动写回 {_commits[before].Value} ≠ 4");
                await WaitForFileRatingAsync(file, 4, "紧凑态相对滑动");
                await WaitAsync(() => !popup.IsOpen, "相对滑动写回成功后弹窗收起");
                var after = Haptics();
                if (after.Selection != haptics.Selection + 4 || after.Commit != haptics.Commit + 1)
                    throw new InvalidOperationException(
                        $"紧凑滑动触感增量 selection={after.Selection - haptics.Selection}、commit={after.Commit - haptics.Commit}（期望 4/1）");
                _lines.Add($"PASS RATING-07 紧凑态滑动区：越过阈值但不足一步以原值 2 建立预览且不振动，按 {step:0.#} 点步距依次预览 3/4/5，" +
                    $"5 星继续外拉后反向 {step:0.#} 点立即回到 4；四次真实跨档各 1 次选择触感、抬手 1 次轻冲击并只写回一次（4）");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>
        /// RATING-07 紧凑态拖放区：按星排绝对位置选星，越出两端夹到 0/5；
        /// 命中格同时出现圆形 hover 底衬与 motion.rating.press.scale 放大，抬手提交一次。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyCompactDropAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var capsule = CapsuleCenter(control);
                control.TrackBegan(capsule);
                if (popup.TrackingRow is not { } tracking)
                    throw new InvalidOperationException("紧凑态拖放没有可续接的星排");
                var slot4 = tracking.ConvertPointToView(SlotCenter(tracking, 4), control);
                control.TrackMoved(slot4);
                if (tracking.Preview != 4 || tracking.DropHoveredSlot != 4 || tracking.ScaledSlotForChecks != 4)
                    throw new InvalidOperationException(
                        $"拖放预览 {tracking.Preview}、hover {tracking.DropHoveredSlot}、放大 {tracking.ScaledSlotForChecks}（期望 4/4/4）");
                await Task.Delay(350);
                double scale = (double)tracking.SlotViews[4].Transform.A;
                if (Math.Abs(scale - DesignTokens.MotionRatingPressScale) > .05)
                    throw new InvalidOperationException($"拖放命中格放大 {scale:0.###}× ≠ {DesignTokens.MotionRatingPressScale:0.##}×");
                var farLeft = tracking.ConvertPointToView(new CGPoint(0, SlotCenter(tracking, 4).Y), control);
                control.TrackMoved(farLeft);
                if (tracking.Preview != 0)
                    throw new InvalidOperationException($"拖放越出星排左端预览 {tracking.Preview} ≠ 0");
                var farRight = tracking.ConvertPointToView(
                    new CGPoint((double)tracking.Bounds.Width + 40, SlotCenter(tracking, 4).Y), control);
                control.TrackMoved(farRight);
                if (tracking.Preview != 5)
                    throw new InvalidOperationException($"拖放越出星排右端预览 {tracking.Preview} ≠ 5");
                control.TrackEnded(farRight);
                await WaitAsync(() => _commits.Count == before + 1, "紧凑态拖放写回一次");
                if (_commits[before].Value != 5)
                    throw new InvalidOperationException($"紧凑态拖放写回 {_commits[before].Value} ≠ 5");
                await WaitForFileRatingAsync(file, 5, "紧凑态拖放");
                await WaitAsync(() => !popup.IsOpen, "拖放写回成功后弹窗收起");
                if (tracking.DropHoveredSlot != null)
                    throw new InvalidOperationException("抬手后 hover 未清除");
                _lines.Add("PASS RATING-07 紧凑态拖放区：命中 4 号格预览 4、圆形 hover 与 1.25× 放大同时出现，" +
                    "越出星排两端分别夹到 0/5，抬手 1 次写回（5）并收起弹窗");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>
        /// RATING-07 紧凑态取消区：手指越过浮窗远端边缘即清空预览、hover 与放大，
        /// 抬手不写并收起弹窗；取消区沿用共享交叉轴取消距离。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyCompactCancelAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 5);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var capsule = CapsuleCenter(control);
                control.TrackBegan(capsule);
                if (popup.TrackingRow is not { } tracking)
                    throw new InvalidOperationException("紧凑态取消没有可续接的星排");
                var capsuleHost = FrameInHost(control.Capsule);
                var cancelHost = new CGPoint((double)capsuleHost.X + 10, (double)popup.PanelFrame.Y - 10);
                var target = control.ConvertPointFromView(cancelHost, _root.View!);
                control.TrackMoved(target);
                if (tracking.Preview != null || tracking.DropHoveredSlot != null
                    || tracking.ScaledSlotForChecks != null)
                    throw new InvalidOperationException(
                        $"进入取消区后预览 {tracking.Preview}、hover {tracking.DropHoveredSlot}、放大 {tracking.ScaledSlotForChecks}");
                control.TrackEnded(target);
                if (_commits.Count != before)
                    throw new InvalidOperationException("取消区抬手仍写回了星级");
                await WaitAsync(() => !popup.IsOpen, "取消后弹窗收起");
                int disk = await ReadDiskRatingAsync(file);
                if (disk != 5)
                    throw new InvalidOperationException($"取消路径改写了磁盘（{disk} 星）");
                _lines.Add("PASS RATING-07 紧凑态取消区：越过浮窗远端边缘后预览、hover 与放大全部清空，" +
                    "抬手 0 次写回并收起弹窗，磁盘保持 5 星");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>
        /// RATING-07 紧凑态跨区衔接：下区→中区立即绝对选星，中区→下区以当前预览为新锚点续滑；
        /// 取消区→中区恢复绝对选星，取消区→下区以原星级恢复相对滑动。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyCompactCrossZoneAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var capsule = CapsuleCenter(control);
                double step = RatingControlGeometry.SlideStep;
                control.TrackBegan(capsule);
                if (popup.TrackingRow is not { } tracking)
                    throw new InvalidOperationException("紧凑态跨区没有可续接的星排");
                control.TrackMoved(new CGPoint(capsule.X + step, capsule.Y));
                if (tracking.Preview != 3)
                    throw new InvalidOperationException($"跨区前滑动预览 {tracking.Preview} ≠ 3");
                var slot5 = tracking.ConvertPointToView(SlotCenter(tracking, 5), control);
                control.TrackMoved(slot5);
                if (tracking.Preview != 5 || tracking.DropHoveredSlot != 5)
                    throw new InvalidOperationException(
                        $"下区→中区后预览 {tracking.Preview}、hover {tracking.DropHoveredSlot}（期望 5/5）");
                var back = new CGPoint((double)slot5.X, capsule.Y);
                control.TrackMoved(back);
                if (tracking.Preview != 5 || tracking.DropHoveredSlot != null)
                    throw new InvalidOperationException(
                        $"中区→下区以当前预览为基值失败（预览 {tracking.Preview}、hover {tracking.DropHoveredSlot}）");
                control.TrackMoved(new CGPoint(back.X - step, back.Y));
                if (tracking.Preview != 4)
                    throw new InvalidOperationException($"中区→下区续滑 {step:0.#} 点后预览 {tracking.Preview} ≠ 4");
                control.TrackEnded(new CGPoint(back.X - step, back.Y));
                await WaitAsync(() => _commits.Count == before + 1, "跨区续滑写回一次");
                if (_commits[before].Value != 4)
                    throw new InvalidOperationException($"跨区续滑写回 {_commits[before].Value} ≠ 4");
                await WaitForFileRatingAsync(file, 4, "跨区续滑");
                await WaitAsync(() => !popup.IsOpen, "跨区续滑写回后弹窗收起");

                await SetRatingAsync(file, 2);
                await EnsurePopupClosedAsync();
                int second = _commits.Count;
                control.TrackBegan(capsule);
                if (popup.TrackingRow is not { } secondRow)
                    throw new InvalidOperationException("取消区重入没有可续接的星排");
                var capsuleHost = FrameInHost(control.Capsule);
                var cancel = control.ConvertPointFromView(
                    new CGPoint((double)capsuleHost.X, (double)popup.PanelFrame.Y - 10), _root.View!);
                control.TrackMoved(cancel);
                var slot3 = secondRow.ConvertPointToView(SlotCenter(secondRow, 3), control);
                control.TrackMoved(slot3);
                if (secondRow.Preview != 3 || secondRow.DropHoveredSlot != 3)
                    throw new InvalidOperationException(
                        $"上区→中区恢复失败（预览 {secondRow.Preview}、hover {secondRow.DropHoveredSlot}）");
                control.TrackEnded(slot3);
                await WaitAsync(() => _commits.Count == second + 1, "取消区重入中区写回一次");
                if (_commits[second].Value != 3)
                    throw new InvalidOperationException($"取消区重入中区写回 {_commits[second].Value} ≠ 3");
                await WaitForFileRatingAsync(file, 3, "取消区重入中区");
                await WaitAsync(() => !popup.IsOpen, "取消区重入中区写回后弹窗收起");
                _lines.Add($"PASS RATING-07 紧凑态跨区衔接：下区滑动 3 → 中区绝对 5，中区回下区以 5 为基值反向 {step:0.#} 点得 4；" +
                    "取消区经中区选 3 正常写回，一次手势最多提交一次");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>RATING-07 弹窗收起路径：外部拦截层与 Close、Esc、切图、入口移动复检。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyPopupClosingAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 3);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                var popup = _root.RatingPopup;
                var host = _root.View!;
                var capsule = CapsuleCenter(control);

                await EnsurePopupClosedAsync();
                control.TrackBegan(capsule);
                control.TrackEnded(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("外部点按检查：弹窗未打开");
                var catcher = popup.Catcher ?? throw new InvalidOperationException("弹窗没有全窗拦截层");
                if (!SameRect(catcher.Frame, host.Bounds))
                    throw new InvalidOperationException($"拦截层 {Rect(catcher.Frame)} 未覆盖宿主 {Rect(host.Bounds)}");
                var subviews = host.Subviews;
                int catcherIndex = Array.IndexOf(subviews, catcher);
                int panelIndex = popup.Panel is { } panel ? Array.IndexOf(subviews, panel) : -2;
                if (catcherIndex < 0 || panelIndex != catcherIndex + 1)
                    throw new InvalidOperationException($"拦截层未紧贴面板下方（拦截层 {catcherIndex}，面板 {panelIndex}）");

                // 刷新重建内容只重新落位，不重置入场/外部写入的 transform 与内容淡变状态。
                await Task.Delay(500); // 等入场动效结束，避免它把测试写入的变换动画回单位矩阵
                var effectPanel = popup.Panel ?? throw new InvalidOperationException("弹窗面板不存在");
                var content = effectPanel.ContentView;
                effectPanel.Transform = CGAffineTransform.MakeTranslation((nfloat)7, (nfloat)3);
                content.Alpha = .7f;
                var oldRow = popup.Rows[0];
                await SetRatingAsync(file, 5);
                await WaitAsync(() => popup.Rows.Count == 1 && !ReferenceEquals(popup.Rows[0], oldRow) && popup.Rows[0].Value == 5,
                    "星级真值变化触发弹窗内容重建");
                if (Math.Abs((double)effectPanel.Transform.Tx - 7) > .01
                    || Math.Abs((double)effectPanel.Transform.Ty - 3) > .01
                    || Math.Abs((double)content.Alpha - .7) > .01)
                    throw new InvalidOperationException(
                        $"刷新重建重置了面板 transform/内容淡变（{effectPanel.Transform} / {content.Alpha:0.##}）");
                effectPanel.Transform = CGAffineTransform.MakeIdentity();
                content.Alpha = 1;
                _lines.Add("PASS RATING-07 弹窗刷新：评分真值通知触发内容重建时不重置面板 transform/内容淡变（布局只经 SetRectIfNeeded）");

                popup.Close();
                await WaitAsync(() => !popup.IsOpen, "Close() 收起弹窗");

                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("Esc 检查：弹窗未打开");
                if (!_root.HandleEscapeKey())
                    throw new InvalidOperationException("Esc 入口未处理已打开的弹窗");
                await WaitAsync(() => !popup.IsOpen, "Esc 收起弹窗");

                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("切图检查：弹窗未打开");
                // 代表照片可能在筛选顺序的任一端：向有邻居的一侧切图，再按相反方向切回。
                var files = _main.FileVM.ThumbnailList.FilteredFiles;
                int currentIndex = files.IndexOf(file);
                if (currentIndex < 0 || files.Count < 2)
                    throw new InvalidOperationException($"切图检查需要至少两张照片（索引 {currentIndex}，共 {files.Count}）");
                int step = currentIndex + 1 < files.Count ? 1 : -1;
                _main.FileVM.ThumbnailList.MoveCurrent(step);
                await WaitAsync(() => !popup.IsOpen, "切图收起弹窗");
                var moved = _main.CurrentFile;
                if (moved != null && ReferenceEquals(moved, file))
                    throw new InvalidOperationException($"MoveCurrent({step}) 没有切换当前照片");
                _main.FileVM.ThumbnailList.MoveCurrent(-step);
                await WaitAsync(() => ReferenceEquals(_main.CurrentFile, file), "切回原照片");
                await SettleAsync();

                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("入口移动检查：弹窗未打开");
                var movedFrame = new CGRect(control.Frame.X + 18, control.Frame.Y, control.Frame.Width, control.Frame.Height);
                control.Frame = movedFrame;
                LayoutControl(control);
                popup.RevalidateAnchor();
                await WaitAsync(() => !popup.IsOpen, "入口移动后收起弹窗");
                control.Frame = new CGRect(movedFrame.X - 18, movedFrame.Y, movedFrame.Width, movedFrame.Height);
                LayoutControl(control);
                _lines.Add("PASS RATING-07 弹窗收起：全窗拦截层覆盖宿主且紧贴面板下方、Close() 收起；Esc 入口收起；" +
                    "切图收起；入口 frame 移动后 RevalidateAnchor 收起");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>RATING-07 减少动态效果：打开弹窗不做缩放位移入场，材质视图 alpha 仍恒为 1，只淡变玻璃与内容。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyReduceMotionAsync()
        {
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                popup.ReduceMotionProvider = () => true;
                var capsule = CapsuleCenter(control);
                control.TrackBegan(capsule);
                var panel = popup.Panel ?? throw new InvalidOperationException("减少动态效果检查：弹窗未打开");
                if (!IsIdentity(panel.Transform))
                    throw new InvalidOperationException($"减少动态效果时面板仍有入场变换 {panel.Transform}");
                if (panel.Alpha != 1)
                    throw new InvalidOperationException($"减少动态效果时材质视图 alpha 为 {panel.Alpha} ≠ 1");
                if (panel.Effect is not UIGlassEffect)
                    throw new InvalidOperationException($"减少动态效果入场没有从无到有改用玻璃材质：{panel.Effect?.GetType().Name ?? "null"}");
                await WaitAsync(() => panel.ContentView.Alpha == 1, "减少动态效果内容淡入完成");
                if (!IsIdentity(panel.Transform))
                    throw new InvalidOperationException($"减少动态效果淡入结束时出现缩放 {panel.Transform}");
                control.TrackCancelled();
                await EnsurePopupClosedAsync();
                _lines.Add("PASS RATING-07 减少动态效果：提供器返回 true 时打开弹窗不做缩放/位移入场（面板 transform 为单位矩阵），" +
                    "材质视图 alpha 保持 1、玻璃经 Effect 过渡、内容在 ContentView 内淡入");
            }
            finally
            {
                _root.RatingPopup.ReduceMotionProvider =
                    _popupReduceMotion ?? (() => UIAccessibility.IsReduceMotionEnabled);
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>
        /// RATING-07 弹窗材质与生命周期：材质视图 alpha 恒为 1（入场/退场模型态与中间帧）、玻璃经 <c>Effect</c> 过渡、
        /// 内容在 <c>ContentView</c> 内淡变、模态读屏隔离（面板 modal、拦截层不是读屏元素）、
        /// 普通关闭/立即关闭/关闭后立即重开互不干扰，且星排在关闭完成时被显式释放。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyPopupMaterialAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 3);
            var control = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                var host = _root.View!;
                int baseline = iOSRatingRow.LiveCount;
                var capsule = CapsuleCenter(control);

                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("材质检查：弹窗未打开");
                var panel = popup.Panel ?? throw new InvalidOperationException("材质检查：弹窗没有面板");
                if (panel.Alpha != 1)
                    throw new InvalidOperationException($"入场时材质视图 alpha 为 {panel.Alpha} ≠ 1（系统玻璃会失效）");
                if (!panel.AccessibilityViewIsModal)
                    throw new InvalidOperationException("弹窗面板没有声明 AccessibilityViewIsModal");
                if (popup.Catcher is not { } catcher)
                    throw new InvalidOperationException("材质检查：弹窗没有全窗拦截层");
                if (catcher.IsAccessibilityElement || !catcher.AccessibilityElementsHidden)
                    throw new InvalidOperationException(
                        $"拦截层暴露为读屏元素（IsAccessibilityElement={catcher.IsAccessibilityElement}，" +
                        $"AccessibilityElementsHidden={catcher.AccessibilityElementsHidden}）");
                if (panel.Effect is not UIGlassEffect)
                    throw new InvalidOperationException($"入场没有把玻璃材质交给 Effect：{panel.Effect?.GetType().Name ?? "null"}");
                if (popup.Rows.Count != 1)
                    throw new InvalidOperationException($"单条目弹窗应有 1 条星排，实际 {popup.Rows.Count}");
                var row = popup.Rows[0];
                if (row.Interactions.Length != 2
                    || row.Interactions.OfType<UISelectionFeedbackGenerator>().SingleOrDefault() == null
                    || row.Interactions.OfType<UIImpactFeedbackGenerator>().SingleOrDefault() == null)
                    throw new InvalidOperationException(
                        $"星排交互不足（{row.Interactions.Length}）：应含两种触感生成器");
                if (row.SlotViews.Any(slot => slot.HoverStyle?.Effect == null
                    || slot.HoverStyle.Shape == null || !slot.UserInteractionEnabled))
                    throw new InvalidOperationException("星排格子未使用系统自动指针悬停效果与形状");
                if (iOSRatingRow.LiveCount != baseline + 1)
                    throw new InvalidOperationException(
                        $"弹窗打开后星排实例数 {iOSRatingRow.LiveCount} ≠ 基线 {baseline} + 1");
                if (!ReferenceEquals(popup.FocusTargetForEntry, control))
                    throw new InvalidOperationException(
                        $"控件胶囊不是读屏元素时焦点目标应为星级控件，实际 {popup.FocusTargetForEntry?.GetType().Name ?? "null"}");

                // 入场中间帧：材质视图 alpha 恒为 1，内容在动画过程中仍处于半透明（系统提供展示层读数时才核对）。
                bool sawPresentation = false;
                bool sawContentFade = false;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    await Task.Delay(30);
                    if (panel.ContentView.Layer.PresentationLayer is { } entering)
                    {
                        sawPresentation = true;
                        if (entering.Opacity < .999f) sawContentFade = true;
                    }
                    if (panel.Layer.PresentationLayer is { } chrome && chrome.Opacity < .999f)
                        throw new InvalidOperationException($"入场中间帧材质视图自身被淡到 {chrome.Opacity:0.###}，系统玻璃会失效");
                }
                if (sawPresentation && !sawContentFade)
                    throw new InvalidOperationException("入场中间帧内容已完全不透明，没有淡入过程");
                await Task.Delay(260);
                if (panel.Alpha != 1 || panel.ContentView.Alpha != 1 || !IsIdentity(panel.Transform)
                    || panel.Effect is not UIGlassEffect)
                    throw new InvalidOperationException(
                        $"入场完成后材质状态不符（alpha={panel.Alpha}，内容 alpha={panel.ContentView.Alpha}，" +
                        $"transform={panel.Transform}，effect={panel.Effect?.GetType().Name ?? "null"}）");

                // 普通关闭：模型态立即反转入场，材质视图 alpha 仍为 1，星排等退场动画结束才释放。
                popup.Close();
                if (popup.IsOpen || popup.Panel != null || popup.Rows.Count != 0)
                    throw new InvalidOperationException("Close() 后弹窗状态未收起（IsOpen/Panel/Rows 仍有残留）");
                if (panel.Alpha != 1)
                    throw new InvalidOperationException($"退场时材质视图 alpha 为 {panel.Alpha} ≠ 1");
                if (panel.Effect != null)
                    throw new InvalidOperationException("退场没有把玻璃材质退回无");
                if (panel.ContentView.Alpha != 0)
                    throw new InvalidOperationException($"退场内容没有淡出（alpha={panel.ContentView.Alpha}）");
                if (panel.UserInteractionEnabled)
                    throw new InvalidOperationException("退场中的旧面板仍接收触摸");
                if (!host.Subviews.Contains(panel))
                    throw new InvalidOperationException("退场动画还没有结束，旧面板已提前摘除");
                await Task.Delay(30);
                if (panel.ContentView.Layer.PresentationLayer is { } leaving && leaving.Opacity > .999f)
                    throw new InvalidOperationException($"退场中间帧内容仍完全不透明（{leaving.Opacity:0.###}），没有淡出过程");
                await WaitAsync(() => !host.Subviews.Contains(panel), "退场结束后摘除旧面板", 5);
                if (iOSRatingRow.LiveCount != baseline)
                    throw new InvalidOperationException(
                        $"退场结束后星排未释放：实例数 {iOSRatingRow.LiveCount} ≠ 基线 {baseline}");
                if (!ReferenceEquals(popup.FocusTargetForEntry, control))
                    throw new InvalidOperationException("关闭后焦点目标不是有效入口（星级控件）");

                // 立即关闭：同步摘除面板并释放星排。
                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("立即关闭检查：弹窗未打开");
                var quickPanel = popup.Panel ?? throw new InvalidOperationException("立即关闭检查：弹窗没有面板");
                popup.CloseImmediately();
                if (popup.IsOpen || popup.Panel != null || popup.Rows.Count != 0)
                    throw new InvalidOperationException("CloseImmediately() 后弹窗状态未清空");
                if (host.Subviews.Contains(quickPanel))
                    throw new InvalidOperationException("CloseImmediately() 后旧面板仍在宿主视图里");
                if (iOSRatingRow.LiveCount != baseline)
                    throw new InvalidOperationException(
                        $"CloseImmediately() 后星排未同步释放：实例数 {iOSRatingRow.LiveCount} ≠ 基线 {baseline}");

                // 关闭后立即重开：旧面板的退场不碰新会话的星排，也不把读屏焦点拉回旧入口。
                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("重开检查：弹窗未打开");
                var first = popup.Panel ?? throw new InvalidOperationException("重开检查：弹窗没有面板");
                if (popup.Rows.Count != 1) throw new InvalidOperationException("重开检查：星排数不为 1");
                var firstRow = popup.Rows[0];
                popup.Close();
                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("关闭后立即重开失败：弹窗未打开");
                var second = popup.Panel ?? throw new InvalidOperationException("重开检查：新弹窗没有面板");
                if (ReferenceEquals(first, second))
                    throw new InvalidOperationException("关闭后立即重开复用了正在退场的旧面板");
                if (popup.Rows.Count != 1 || ReferenceEquals(popup.Rows[0], firstRow))
                    throw new InvalidOperationException("关闭后立即重开没有换成新的星排实例");
                await Task.Delay(320);
                if (host.Subviews.Contains(first))
                    throw new InvalidOperationException("重开后旧面板没有被退场清理");
                if (iOSRatingRow.LiveCount != baseline + 1)
                    throw new InvalidOperationException(
                        $"重开后星排实例数 {iOSRatingRow.LiveCount} ≠ 基线 {baseline} + 1（旧面板误清新弹窗或漏释放）");
                if (second.Alpha != 1 || second.Effect is not UIGlassEffect || second.ContentView.Alpha != 1)
                    throw new InvalidOperationException(
                        $"重开后新面板材质状态不符（alpha={second.Alpha}，内容 alpha={second.ContentView.Alpha}，" +
                        $"effect={second.Effect?.GetType().Name ?? "null"}）");
                if (!ReferenceEquals(popup.FocusTargetForEntry, control))
                    throw new InvalidOperationException("重开后焦点目标不是新会话的入口");

                // Esc 关闭，入口仍有效；入口隐藏后不设焦点目标（不落到已消失的入口）。
                if (!_root.HandleEscapeKey())
                    throw new InvalidOperationException("Esc 未关闭重开的弹窗");
                await WaitAsync(() => !popup.IsOpen, "Esc 收起重开后的弹窗");
                await WaitAsync(() => !host.Subviews.Contains(second), "Esc 关闭后旧面板退场清理", 5);
                if (iOSRatingRow.LiveCount != baseline)
                    throw new InvalidOperationException($"Esc 关闭后星排未释放：{iOSRatingRow.LiveCount} ≠ {baseline}");
                control.Hidden = true;
                if (popup.FocusTargetForEntry != null)
                    throw new InvalidOperationException("入口隐藏后仍返回焦点目标");
                control.Hidden = false;
                if (!ReferenceEquals(popup.FocusTargetForEntry, control))
                    throw new InvalidOperationException("入口恢复后焦点目标未回到星级控件");
                _lines.Add("PASS RATING-07 弹窗材质与生命周期：材质视图 alpha 恒为 1（入场/退场模型态与中间帧）、玻璃经 Effect " +
                    "从无到有/退回无、内容在 ContentView 内淡入淡出；面板 AccessibilityViewIsModal、拦截层不暴露读屏；" +
                    "普通关闭在退场结束后显式释放星排（Dispose → RemoveInteraction），CloseImmediately 同步释放，" +
                    "关闭后立即重开换用新面板与新星排且旧面板不误清新会话，焦点目标始终指向有效入口");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>
        /// RATING-07 弹窗打开期间的背景命令隔离：卡片 A 的弹窗打开、主图为 B 时，
        /// 评分快捷键不写任何一张照片；Esc 收起后键盘恢复可用。
        /// </summary>
        /// <returns>任务。</returns>
        private async Task VerifyPopupInputIsolationAsync()
        {
            var current = _representative;
            await OpenFileAsync(current);
            await SetRatingAsync(current, 3);
            if (!_main.IsThumbnailViewVisible)
                await UiDispatcher.InvokeAsync(() => _main.IsThumbnailViewVisible = true);
            await SettleAsync();
            var other = _main.FileVM.ThumbnailList.FilteredFiles.FirstOrDefault(file => !ReferenceEquals(file, current))
                ?? throw new InvalidOperationException("输入隔离检查需要另一张照片");
            await SetRatingAsync(other, 4);
            int otherIndex = _main.FileVM.ThumbnailList.FilteredFiles.IndexOf(other);
            var card = await WaitForCardAsync(otherIndex, "输入隔离检查");
            var popup = _root.RatingPopup;
            await EnsurePopupClosedAsync();
            int before = _commits.Count;
            try
            {
                var direction = RatingControlGeometry.PopupDirection(_root.Form, _main.IsRowLayout, _root.NotchOnLeft,
                    RatingPopupAnchor.Card);
                popup.Open(other, card, RatingPopupAnchor.Card, direction, horizontalRow: true,
                    focusTarget: card.SelectButton);
                if (!popup.IsOpen || !ReferenceEquals(popup.Target, other))
                    throw new InvalidOperationException("输入隔离检查：卡片弹窗没有打开到卡片照片");
                if (!ReferenceEquals(_main.CurrentFile, current))
                    throw new InvalidOperationException("输入隔离检查：主图在打开弹窗前已切换");
                if (!_root.KeyboardInputBlocked)
                    throw new InvalidOperationException("弹窗打开时 KeyboardInputBlocked 仍为 false");
                var focus = popup.FocusTargetForEntry
                    ?? throw new InvalidOperationException("卡片入口没有可访问的焦点目标");
                if (!focus.IsAccessibilityElement || !focus.IsDescendantOfView(card) || ReferenceEquals(focus, card))
                    throw new InvalidOperationException(
                        $"卡片焦点目标不是卡片内的可访问控件：{focus.GetType().Name}（卡片刻意不是读屏元素）");
                bool handled = _root.TryExecuteKey(30, 0);
                await Task.Delay(250);
                if (handled)
                    throw new InvalidOperationException("弹窗打开时 1 星快捷键仍被派发");
                if (_commits.Count != before)
                    throw new InvalidOperationException("弹窗打开时快捷键触发了评分写回事件");
                if (await ReadDiskRatingAsync(other) != 4)
                    throw new InvalidOperationException("弹窗打开时快捷键改写了卡片照片 A");
                if (await ReadDiskRatingAsync(current) != 3)
                    throw new InvalidOperationException("弹窗打开时快捷键改写了主图 B");
                if (!popup.IsOpen)
                    throw new InvalidOperationException("弹窗在快捷键被拦截后自行关闭");
                if (!_root.HandleEscapeKey())
                    throw new InvalidOperationException("Esc 没有关闭卡片弹窗");
                await WaitAsync(() => !popup.IsOpen, "Esc 收起卡片弹窗");
                if (_root.KeyboardInputBlocked)
                    throw new InvalidOperationException("弹窗关闭后 KeyboardInputBlocked 仍为 true");
                bool restored = _root.TryExecuteKey(30, 0);
                if (!restored)
                    throw new InvalidOperationException("弹窗关闭后评分快捷键仍不可用");
                await WaitForFileRatingAsync(current, 1, "关闭后快捷键写回主图");
                await SetRatingAsync(current, 3);
                _lines.Add("PASS RATING-07 弹窗输入隔离：卡片 A 的弹窗打开、主图为 B 时 KeyboardInputBlocked=true，" +
                    "1 星快捷键不派发、A 与 B 的磁盘真值都不变且弹窗保持；Esc 收起后快捷键恢复并写回主图");
            }
            finally
            {
                await EnsurePopupClosedAsync();
                if (await ReadDiskRatingAsync(other) != 4) await SetRatingAsync(other, 4);
            }
        }

        #endregion

        #region 断言 10–14：冲突、竖排弹窗、读屏与禁用

        /// <summary>RATING-04 冲突：三角只开来源弹窗不写值，任一行点值整组写回并消解冲突。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyConflictAsync()
        {
            var fixture = await CreateConflictAsync();
            _conflict = fixture;
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                var row = control.Row;
                if (!control.Conflict)
                    throw new InvalidOperationException("冲突组作为当前照片时控件未标记 Conflict");
                if (row.ClearSymbol != "exclamationmark.triangle.fill")
                    throw new InvalidOperationException($"冲突时 0 号槽位字形为 {row.ClearSymbol}");
                RequireColor(row.SlotViews[0].TintColor, DesignTokens.ColorStarConflict, "冲突三角颜色");

                int commits = _commits.Count;
                var point = SlotCenter(row, 0);
                row.TrackBegan(point);
                row.TrackEnded(point);
                if (_commits.Count != commits)
                    throw new InvalidOperationException("落在冲突三角上不应写回星级");
                var popup = _root.RatingPopup;
                if (!popup.IsOpen) throw new InvalidOperationException("冲突三角没有打开来源弹窗");
                if (popup.Mode != RatingPopupMode.Sources)
                    throw new InvalidOperationException($"冲突弹窗形态为 {popup.Mode} ≠ Sources");
                int sourceCount = fixture.Group.RatingSources.Count;
                if (popup.Rows.Count != sourceCount)
                    throw new InvalidOperationException($"来源弹窗条目 {popup.Rows.Count} ≠ 组来源 {sourceCount}");
                if (popup.DividerViews.Count != sourceCount - 1)
                    throw new InvalidOperationException($"来源弹窗分隔线 {popup.DividerViews.Count} ≠ 来源数 − 1（{sourceCount - 1}）");

                // 来源徽标/状态框宽 = UILabel 实测宽（向上取整）+ 明确内边距，不补虚构的控件内边距。
                var metaFont = UIFont.SystemFontOfSize((nfloat)DesignTokens.PopupRatingSourcesMetaFontSize)
                    ?? throw new InvalidOperationException("系统字体不可用");
                double badgePadding = DesignTokens.PopupRatingSourcesBadgePaddingX;
                for (int index = 0; index < popup.BadgeViews.Count; index++)
                {
                    var badgeLabel = popup.BadgeViews[index].Subviews.OfType<UILabel>().Single();
                    double measuredBadge = Math.Ceiling(new NSString(badgeLabel.Text ?? string.Empty)
                        .GetSizeUsingAttributes(new UIStringAttributes { Font = metaFont }).Width);
                    double measuredStatus = Math.Ceiling(new NSString(popup.StatusLabels[index].Text ?? string.Empty)
                        .GetSizeUsingAttributes(new UIStringAttributes { Font = metaFont }).Width);
                    if (Math.Abs((double)popup.BadgeViews[index].Frame.Width - (measuredBadge + badgePadding * 2)) > Tolerance)
                        throw new InvalidOperationException(
                            $"来源徽标宽 {popup.BadgeViews[index].Frame.Width:0.#} ≠ 实测 {measuredBadge:0.#} + 两侧 {badgePadding:0.#}");
                    if (Math.Abs((double)popup.StatusLabels[index].Frame.Width - measuredStatus) > Tolerance)
                        throw new InvalidOperationException(
                            $"来源状态框宽 {popup.StatusLabels[index].Frame.Width:0.#} ≠ 实测 {measuredStatus:0.#}");
                }

                var entry = popup.Rows[0];
                entry.SetNeedsLayout();
                entry.LayoutIfNeeded();
                var star = SlotCenter(entry, 3);
                entry.TrackBegan(star);
                entry.TrackEnded(star);
                await WaitAsync(() => _commits.Count == commits + 1, "来源星排写回一次");
                if (_commits[commits].Value != 3)
                    throw new InvalidOperationException($"来源星排写回 {_commits[commits].Value} ≠ 3");
                await WaitForFileRatingAsync(fixture.Photo, 3, "整组写回");
                await WaitAsync(() => !popup.IsOpen, "冲突消解后弹窗收起");
                if (fixture.Photo.HasRatingConflict)
                    throw new InvalidOperationException("整组写回同一值后仍有评分冲突");
                foreach (var source in fixture.Group.RatingSources)
                {
                    int disk = await ReadSourceRatingAsync(source);
                    if (disk != 3)
                        throw new InvalidOperationException($"来源 {source.DisplayName} 磁盘真值 {disk} ≠ 3");
                }
                RefreshControl(control);
                if (control.Conflict)
                    throw new InvalidOperationException("冲突消解后控件仍标记 Conflict");
                if (control.Row.ClearSymbol != "xmark")
                    throw new InvalidOperationException($"冲突消解后 0 号槽位仍为 {control.Row.ClearSymbol}");
                _lines.Add($"PASS RATING-04 冲突来源弹窗：0 号槽位为 exclamationmark.triangle.fill（color.star.conflict），" +
                    $"落三角 0 次写回即打开来源弹窗（{sourceCount} 条、分隔线 {sourceCount - 1} 条，徽标/状态框宽 = " +
                    "UILabel 实测宽 + 明确内边距）；点任一行 3 号星整组写回 3 星，全部来源磁盘真值 3、冲突解除、弹窗收起、0 号回到 xmark");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }

            await RebuildConflictAsync(fixture);
            var compact = CreateStandalone(Centered(150, RatingControlGeometry.Thickness, .55), true, DefaultDirection);
            try
            {
                RefreshControl(compact);
                if (!compact.Conflict)
                    throw new InvalidOperationException("重建冲突后紧凑控件未标记 Conflict");
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var capsule = CapsuleCenter(compact);
                compact.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("紧凑冲突点按没有打开来源弹窗");
                if (popup.Mode != RatingPopupMode.Sources)
                    throw new InvalidOperationException($"紧凑冲突弹窗形态为 {popup.Mode} ≠ Sources");
                var moved = new CGPoint(capsule.X + 60, capsule.Y);
                compact.TrackMoved(moved);
                foreach (var row in popup.Rows)
                {
                    if (row.Preview != null)
                        throw new InvalidOperationException($"来源弹窗不应产生预览，实际出现 {row.Preview}");
                }
                if (_commits.Count != before)
                    throw new InvalidOperationException("紧凑冲突滑动写回了星级");
                compact.TrackEnded(moved);
                if (!popup.IsOpen)
                    throw new InvalidOperationException("紧凑冲突抬手不应关闭来源弹窗");
                _lines.Add("PASS RATING-04 紧凑冲突：胶囊点按打开 Sources 弹窗，沿主轴移动不产生任何行的预览、0 次写回，抬手保持弹窗");
            }
            finally
            {
                RemoveView(compact);
                await EnsurePopupClosedAsync();
            }
        }

        /// <summary>RATING-04 卡片冲突三角：按卡片槽位打开来源弹窗并锚定整卡，滚动胶片条收起。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyCardTriangleAsync()
        {
            var popup = _root.RatingPopup;
            await EnsurePopupClosedAsync();
            var fixture = _conflict ?? throw new InvalidOperationException("缺少冲突夹具");
            await RebuildConflictAsync(fixture);
            var file = fixture.Photo;
            if (!_main.IsThumbnailViewVisible)
                await UiDispatcher.InvokeAsync(() => _main.IsThumbnailViewVisible = true);
            var files = _main.FileVM.ThumbnailList.FilteredFiles;
            int index = files.IndexOf(file);
            if (index < 0) throw new InvalidOperationException($"当前照片 {file.Name} 不在胶片栏列表里");
            var card = await WaitForCardAsync(index, "卡片冲突三角");
            if (card.ClearRatingSymbol != "exclamationmark.triangle.fill")
                throw new InvalidOperationException($"卡片 0 号槽位未换成警示三角：{card.ClearRatingSymbol}");
            await UiDispatcher.InvokeAsync(() => card.HandleStarTap(0, indirectPointer: true));
            await WaitAsync(() => popup.IsOpen, "卡片三角打开弹窗");
            if (popup.AnchorKind != RatingPopupAnchor.Card)
                throw new InvalidOperationException($"卡片三角入口类型为 {popup.AnchorKind} ≠ Card");
            if (!ReferenceEquals(popup.AnchorView, card))
                throw new InvalidOperationException("卡片三角弹窗没有锚定整张卡片");
            if (popup.Mode != RatingPopupMode.Sources)
                throw new InvalidOperationException($"卡片冲突弹窗形态为 {popup.Mode} ≠ Sources");
            var focus = popup.FocusTargetForEntry;
            if (focus == null)
            {
                var chain = new List<string>();
                for (UIView? node = card.SelectButton; node != null; node = node.Superview)
                    chain.Add($"{node.GetType().Name}(a11y={node.IsAccessibilityElement}, hidden={node.Hidden}, alpha={node.Alpha}, subtreeHidden={node.AccessibilityElementsHidden}, attached={node.Window != null})");
                throw new InvalidOperationException("卡片入口没有可访问的焦点目标：" + string.Join(" → ", chain));
            }
            if (!focus.IsAccessibilityElement || ReferenceEquals(focus, card) || !focus.IsDescendantOfView(card))
                throw new InvalidOperationException(
                    $"卡片焦点目标应是卡片内的可访问控件（卡片自身不是读屏元素），实际 {focus.GetType().Name}");
            var expected = RatingControlGeometry.PopupDirection(_root.Form, _main.IsRowLayout, _root.NotchOnLeft,
                RatingPopupAnchor.Card);
            if (popup.Direction != expected)
                throw new InvalidOperationException($"卡片入口方向 {popup.Direction} ≠ 期望 {expected}");
            var cardHost = FrameInHost(card);
            RequirePanelOnSide(new LayoutRect(cardHost.X, cardHost.Y, cardHost.Width, cardHost.Height), expected, "卡片冲突三角");

            var collection = _root.Filmstrip.Collection;
            collection.LayoutIfNeeded();
            var offset = collection.ContentOffset;
            var document = collection.ContentSize;
            var viewport = collection.Bounds.Size;
            double maxX = Math.Max(0, (double)document.Width - (double)viewport.Width);
            double maxY = Math.Max(0, (double)document.Height - (double)viewport.Height);
            double dx = Math.Min(24, maxX - (double)offset.X);
            double dy = Math.Min(24, maxY - (double)offset.Y);
            if (Math.Abs(dx) < .01 && Math.Abs(dy) < .01) dx = -Math.Min(24, (double)offset.X);
            if (Math.Abs(dx) < .01 && Math.Abs(dy) < .01) dy = -Math.Min(24, (double)offset.Y);
            if (Math.Abs(dx) < .01 && Math.Abs(dy) < .01)
                throw new InvalidOperationException(
                    $"胶片条没有可滚动余量（文档 {Size(document)} 视口 {Size(viewport)} 偏移 {Rect(offset)} " +
                    $"条数 {_root.Filmstrip.DisplayCount} 可见 {collection.IndexPathsForVisibleItems.Length} " +
                    $"隐藏 {_root.Filmstrip.Hidden} 版面 {Size(_root.Filmstrip.DocumentSize)}），无法用滚动核对卡片弹窗收起");
            collection.SetContentOffset(new CGPoint((double)offset.X + dx, (double)offset.Y + dy), false);
            await WaitAsync(() => !popup.IsOpen, "滚动胶片条收起卡片弹窗");
            collection.SetContentOffset(offset, false);
            _lines.Add($"PASS RATING-04 卡片冲突三角：卡片槽位 0 打开 Sources 弹窗并锚定整卡（方向 {expected}，" +
                "面板落在该侧，放不下时贴住放置边界），滚动胶片条后自动收起");
        }

        /// <summary>RATING-07 竖排紧凑弹窗：胶囊尺寸、竖排星列次序、左侧展开与竖排滑动写回。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyVerticalCompactAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 3);
            var stage = _root.Stage.Bounds;
            var frame = new CGRect((double)stage.Width - DesignTokens.ShellGlassButtonSize - 16,
                ((double)stage.Height - 150) / 2, DesignTokens.ShellGlassButtonSize, 150);
            var control = CreateStandalone(frame, false, () => RatingPopupDirection.Left);
            try
            {
                RefreshControl(control);
                if (control.Form != RatingControlForm.Compact)
                    throw new InvalidOperationException($"44×150 竖排槽位判定为 {control.Form} ≠ Compact");
                await EnsurePopupClosedAsync();
                var popup = _root.RatingPopup;
                int before = _commits.Count;
                var capsule = CapsuleCenter(control);
                control.TrackBegan(capsule);
                if (!popup.IsOpen) throw new InvalidOperationException("竖排紧凑控件没有打开弹窗");
                if (popup.Direction != RatingPopupDirection.Left)
                    throw new InvalidOperationException($"竖排弹窗方向为 {popup.Direction} ≠ Left");
                if (popup.TrackingRow is not { } tracking)
                    throw new InvalidOperationException("竖排星级胶囊没有可续接的星排");
                tracking.SetNeedsLayout();
                tracking.LayoutIfNeeded();
                if (tracking.Horizontal)
                    throw new InvalidOperationException("竖排控件的弹窗星排是横排");
                if (tracking.SlotViews[5].Frame.Y >= tracking.SlotViews[0].Frame.Y)
                    throw new InvalidOperationException("竖排星列 5 号未排在 0 号上方");
                RequireSelectorGeometry(popup, tracking, horizontal: false);
                var capsuleHost = FrameInHost(control.Capsule);
                if (popup.PanelFrame.MaxX > (double)capsuleHost.X - DesignTokens.RatingPopupGap + Tolerance)
                    throw new InvalidOperationException(
                        $"弹窗右缘 {popup.PanelFrame.MaxX:0.#} 未停在胶囊左缘 {capsuleHost.X:0.#} 左侧 {DesignTokens.RatingPopupGap:0.#} 点");
                RequirePanelInsideSafeArea("竖排紧凑弹窗");
                double step = RatingControlGeometry.SlideStep;
                control.TrackMoved(new CGPoint(capsule.X, capsule.Y - step));
                if (tracking.Preview != 4)
                    throw new InvalidOperationException($"竖排向上滑动 {step:0.#} 点后预览 {tracking.Preview} ≠ 4");
                control.TrackMoved(new CGPoint(capsule.X, capsule.Y));
                if (tracking.Preview != 3)
                    throw new InvalidOperationException($"竖排向下滑动 {step:0.#} 点后预览 {tracking.Preview} ≠ 3");
                var slot1 = tracking.ConvertPointToView(SlotCenter(tracking, 1), control);
                control.TrackMoved(slot1);
                if (tracking.Preview != 1 || tracking.DropHoveredSlot != 1)
                    throw new InvalidOperationException(
                        $"竖排拖放预览 {tracking.Preview}、hover {tracking.DropHoveredSlot}（期望 1/1）");
                control.TrackEnded(slot1);
                await WaitAsync(() => _commits.Count == before + 1, "竖排滑动写回一次");
                if (_commits[before].Value != 1)
                    throw new InvalidOperationException($"竖排滑动写回 {_commits[before].Value} ≠ 1");
                await WaitForFileRatingAsync(file, 1, "竖排滑动");
                await WaitAsync(() => !popup.IsOpen, "竖排滑动写回后弹窗收起");
                _lines.Add($"PASS RATING-07 竖排紧凑弹窗：44×150 竖排控件为紧凑态、弹窗星排竖排（5 号在 0 号上方）、" +
                    $"面板右缘停在胶囊左侧，竖排向上 {step:0.#} 点加星、向下 {step:0.#} 点减星，拖放 1 号格预览 1 并写回（值 1）");
            }
            finally
            {
                RemoveView(control);
                await EnsurePopupClosedAsync();
            }
        }

        private static void RequireSelectorGeometry(iOSRatingPopup popup, iOSRatingRow row, bool horizontal)
        {
            double inset = RatingPopupLayout.MainAxisInsets;
            if (popup.Mode != RatingPopupMode.Selector || popup.Rows.Count != 1 || row.Horizontal != horizontal
                || popup.NameLabels.Count != 0 || popup.TimeLabels.Count != 0
                || popup.BadgeViews.Count != 0 || popup.StatusLabels.Count != 0 || popup.DividerViews.Count != 0
                || Math.Abs(popup.PanelFrame.Width - ((double)row.Bounds.Width + inset)) > Tolerance
                || Math.Abs(popup.PanelFrame.Height - ((double)row.Bounds.Height + inset)) > Tolerance)
                throw new InvalidOperationException("星级胶囊应只包含沿入口主轴排列的六格及四周等量内边距");
        }

        /// <summary>RATING-07 读屏：可调节语义，增减各写回一次，读屏值与星级一致。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyAccessibilityAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                RefreshControl(control);
                if ((control.AccessibilityTraits & UIAccessibilityTrait.Adjustable) == 0)
                    throw new InvalidOperationException($"控件 traits 缺少 Adjustable：{control.AccessibilityTraits}");
                string expected2 = Strings.Format.StarCount(2);
                string expected3 = Strings.Format.StarCount(3);
                if (control.AccessibilityValue != expected2)
                    throw new InvalidOperationException($"初始读屏值 {control.AccessibilityValue} ≠ 「{expected2}」");
                int before = _commits.Count;
                control.AccessibilityIncrement();
                await WaitAsync(() => _commits.Count == before + 1, "读屏增量写回一次");
                if (_commits[before].Value != 3)
                    throw new InvalidOperationException($"读屏增量写回 {_commits[before].Value} ≠ 3");
                await WaitForFileRatingAsync(file, 3, "读屏增量");
                RefreshControl(control);
                if (control.AccessibilityValue != expected3)
                    throw new InvalidOperationException($"写回后读屏值 {control.AccessibilityValue} ≠ 「{expected3}」");
                if (control.Row.AccessibilityValue != expected3)
                    throw new InvalidOperationException($"星排读屏值 {control.Row.AccessibilityValue} ≠ 「{expected3}」");
                _lines.Add($"PASS RATING-07 读屏：控件 traits 含 Adjustable，从 2 星增量写回 1 次（值 3），控件与星排读屏值均为「{expected3}」");
            }
            finally
            {
                RemoveView(control);
            }
        }

        /// <summary>RATING-07 禁用态：几何与命中区不变，手势不产生写回。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyDisabledAsync()
        {
            var file = _representative;
            await OpenFileAsync(file);
            await SetRatingAsync(file, 2);
            var control = CreateStandalone(Centered(260, RatingControlGeometry.Thickness, .40), true, DefaultDirection);
            try
            {
                control.SetState(2, false, enabled: false);
                LayoutControl(control);
                var frame = control.Frame;
                var capsule = control.Capsule.Frame;
                var slots = control.Row.SlotViews.Select(view => view.Frame).ToArray();
                int before = _commits.Count;
                var point = SlotCenter(control.Row, 4);
                control.Row.TrackBegan(point);
                control.Row.TrackEnded(point);
                if (_commits.Count != before)
                    throw new InvalidOperationException("禁用态按下—抬起仍写回了星级");
                if (control.Frame != frame)
                    throw new InvalidOperationException($"禁用态控件 frame 变化：{Rect(control.Frame)} vs {Rect(frame)}");
                if (!SameRect(control.Capsule.Frame, capsule))
                    throw new InvalidOperationException($"禁用态胶囊 frame 变化：{Rect(control.Capsule.Frame)} vs {Rect(capsule)}");
                for (int value = 0; value < slots.Length; value++)
                {
                    if (!SameRect(control.Row.SlotViews[value].Frame, slots[value]))
                        throw new InvalidOperationException(
                            $"禁用态 {value} 号格 frame 变化：{Rect(control.Row.SlotViews[value].Frame)} vs {Rect(slots[value])}");
                }
                _lines.Add("PASS RATING-07 禁用态：SetState(enabled:false) 后按下—抬起 0 次写回，控件/胶囊/六格 frame 全部不变");
            }
            finally
            {
                RefreshControl(control);
                RemoveView(control);
            }
        }

        #endregion

        #region iPhone：手机槽位与真实旋转

        /// <summary>
        /// TOOLBAR-04／SETTINGS-08：手机可选命令组显示共享解析出的生效命令（默认勾选多于三项时也按顺序取前三），
        /// 每段为独立系统按钮、边长取 <c>shell.phone.command.size</c>、读屏名称含命令与实际绑定。
        /// </summary>
        /// <param name="scope">报告范围名。</param>
        private void VerifyPhoneCommandGroup(string scope)
        {
            var input = _root.PhoneSlotsInput;
            var expected = PhoneControlCommands.Resolve(
                _main.ControlVM.EnabledControls.Select(hotkey => hotkey.Command), input.ShowNavigation);
            if (!input.ControlVisible)
                throw new InvalidOperationException($"{scope} 控制栏应可见");
            var bar = _root.PhoneCommandsGroup;
            if (bar.Hidden || bar.Buttons.Count != expected.Length)
                throw new InvalidOperationException(
                    $"{scope} 可选命令按钮 {bar.Buttons.Count} 段（Hidden={bar.Hidden}）≠ 共享生效命令 {expected.Length} 项");
            double size = DesignTokens.ShellPhoneCommandSize;
            for (int index = 0; index < expected.Length; index++)
            {
                if (!bar.Commands.TryGetValue(expected[index], out var button)
                    || !ReferenceEquals(button, bar.Buttons[index]))
                    throw new InvalidOperationException($"{scope} 第 {index + 1} 段不是共享生效命令 {expected[index]}");
                if (button.Hidden || string.IsNullOrEmpty(button.AccessibilityLabel))
                    throw new InvalidOperationException($"{scope} 命令 {expected[index]} 不可见或缺少读屏名称");
                if (Math.Abs((double)button.Bounds.Width - size) > Tolerance
                    || Math.Abs((double)button.Bounds.Height - size) > Tolerance)
                    throw new InvalidOperationException(
                        $"{scope} 命令 {expected[index]} 尺寸 {Rect(button.Bounds)} ≠ {size:0.#} 点见方");
            }
            _lines.Add($"PASS TOOLBAR-04 {scope}：手机可选命令组显示共享生效命令 [{string.Join(",", expected)}]" +
                $"（{expected.Length} 段、每段 {size:0.#} 点见方、读屏名称含命令与绑定）");
        }

        /// <summary>iPhone：竖屏紧凑/展开两态在真实底行控件上跑 5–7 / 2–4，横屏两种刘海方向核对控制列与弹窗方向。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyPhoneAsync()
        {
            await UiDispatcher.InvokeAsync(() => _main.Settings.LayoutMode = LayoutMode.Auto);
            await EnsurePortraitAsync();
            await SettleAsync();
            var phone = _root.PhoneRatingControl;
            var file = _representative;
            await OpenFileAsync(file);
            VerifyPhoneCommandGroup("竖屏默认命令");
            var popup = _root.RatingPopup;

            // 竖屏 · 上下张开启 → 槽位放不下 → 紧凑
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowNavigationButtons = true);
            await SettleAsync();
            // SHELL-09「显示评分」关闭：竖屏只移除评分槽，导航组与可选命令组位置不另重排（横屏释放长度给 EXIF 另行核对）。
            var navigationBefore = _root.PhoneSlots.Navigation;
            var commandsBefore = _root.PhoneSlots.Commands;
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowRating = false);
            await SettleAsync();
            await WaitAsync(() => !Has(_root.PhoneSlots.Rating) && phone.Hidden, "显示评分关闭移除竖屏评分槽");
            if (Has(_root.PhoneSlots.Rating) || !phone.Hidden)
                throw new InvalidOperationException("显示评分关闭后竖屏仍保留评分槽或控件");
            if (_root.PhoneSlotsInput.ShowRating)
                throw new InvalidOperationException("显示评分关闭后槽位输入 ShowRating 仍为 true");
            if (_root.PhoneSlots.Navigation != navigationBefore || _root.PhoneSlots.Commands != commandsBefore)
                throw new InvalidOperationException(
                    $"显示评分关闭改变了竖屏左右组位置：导航 {Rect(_root.PhoneSlots.Navigation)} / 命令 {Rect(_root.PhoneSlots.Commands)}");
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowRating = true);
            await SettleAsync();
            await WaitAsync(() => Has(_root.PhoneSlots.Rating) && !phone.Hidden, "显示评分恢复竖屏评分槽");
            if (!Has(_root.PhoneSlots.Rating) || phone.Hidden)
                throw new InvalidOperationException("显示评分恢复后竖屏评分槽未还原");
            _lines.Add("PASS SHELL-09 显示评分关闭（竖屏）：评分槽为空、控件隐藏，导航组与可选命令组位置不变，恢复后槽位还原");
            var slot = _root.PhoneSlots.Rating;
            if (slot.Width >= RatingControlGeometry.ExpandedLength)
                throw new InvalidOperationException($"竖屏开启上下张后星级槽位 {slot.Width:0.#} 仍放得下展开长度 {RatingControlGeometry.ExpandedLength:0.#}");
            if (phone.Form != RatingControlGeometry.ResolveForm(slot.Width))
                throw new InvalidOperationException(
                    $"竖屏紧凑槽位 {slot.Width:0.#} 的形态 {phone.Form} 与 ResolveForm 不一致");
            if (phone.Form != RatingControlForm.Compact)
                throw new InvalidOperationException($"竖屏开启上下张时控件形态为 {phone.Form} ≠ Compact");
            if (Math.Abs((double)phone.Bounds.Width - slot.Width) > Tolerance)
                throw new InvalidOperationException($"控件 bounds 宽 {phone.Bounds.Width:0.#} ≠ 槽位 {slot.Width:0.#}");
            await HoldAsync("rating-portrait-compact");

            await SetRatingAsync(file, 3);
            await EnsurePopupClosedAsync();
            int before = _commits.Count;
            var capsule = CapsuleCenter(phone);
            phone.TrackBegan(capsule);
            if (!popup.IsOpen) throw new InvalidOperationException("手机竖屏紧凑控件没有打开弹窗");
            if (popup.Mode != RatingPopupMode.Selector)
                throw new InvalidOperationException($"手机竖屏紧凑弹窗形态为 {popup.Mode} ≠ Selector");
            if (popup.Direction != RatingPopupDirection.Up)
                throw new InvalidOperationException($"手机竖屏弹窗方向为 {popup.Direction} ≠ Up");
            var capsuleHost = FrameInHost(phone.Capsule);
            if (popup.PanelFrame.MaxY > (double)capsuleHost.Y - DesignTokens.RatingPopupGap + Tolerance)
                throw new InvalidOperationException(
                    $"手机竖屏弹窗底边 {popup.PanelFrame.MaxY:0.#} 未停在胶囊顶 {capsuleHost.Y:0.#} 上方");
            RequirePanelInsideSafeArea("手机竖屏紧凑弹窗");
            await HoldAsync("rating-portrait-popup-single");
            phone.TrackEnded(capsule);
            if (!popup.IsOpen) throw new InvalidOperationException("手机竖屏紧凑点按抬手关闭了弹窗");
            if (_commits.Count != before) throw new InvalidOperationException("手机竖屏紧凑点按写回了星级");

            if (popup.TrackingRow is not { } tapRow) throw new InvalidOperationException("手机竖屏弹窗没有可续接的星排");
            tapRow.SetNeedsLayout();
            tapRow.LayoutIfNeeded();
            var tapPoint = SlotCenter(tapRow, 2);
            tapRow.TrackBegan(tapPoint);
            tapRow.TrackEnded(tapPoint);
            await WaitAsync(() => _commits.Count == before + 1, "手机竖屏弹窗点选写回一次");
            if (_commits[before].Value != 2)
                throw new InvalidOperationException($"手机竖屏弹窗点选写回 {_commits[before].Value} ≠ 2");
            await WaitForFileRatingAsync(file, 2, "手机竖屏弹窗写回");
            await WaitAsync(() => !popup.IsOpen && phone.Value == 2, "弹窗收起且控件显示 2");

            int slide = _commits.Count;
            phone.TrackBegan(capsule);
            if (popup.TrackingRow is not { } slideRow) throw new InvalidOperationException("手机竖屏滑动没有可续接的星排");
            double slideDistance = RatingControlGeometry.CompactMinLength + RatingControlGeometry.SlideStep;
            phone.TrackMoved(new CGPoint(capsule.X + slideDistance, capsule.Y));
            if (slideRow.Preview != 5)
                throw new InvalidOperationException($"手机竖屏紧凑相对滑动预览 {slideRow.Preview} ≠ 5");
            phone.TrackEnded(new CGPoint(capsule.X + slideDistance, capsule.Y));
            await WaitAsync(() => _commits.Count == slide + 1, "手机竖屏滑动写回一次");
            if (_commits[slide].Value != 5)
                throw new InvalidOperationException($"手机竖屏滑动写回 {_commits[slide].Value} ≠ 5");
            await WaitForFileRatingAsync(file, 5, "手机竖屏滑动");
            await WaitAsync(() => !popup.IsOpen && phone.Value == 5, "滑动后弹窗收起且控件显示 5");

            await EnsurePopupClosedAsync();
            int cancel = _commits.Count;
            phone.TrackBegan(capsule);
            if (popup.TrackingRow is not { } cancelRow) throw new InvalidOperationException("手机竖屏取消没有可续接的星排");
            var phoneCapsuleHost = FrameInHost(phone.Capsule);
            var above = phone.ConvertPointFromView(
                new CGPoint((double)phoneCapsuleHost.X, (double)popup.PanelFrame.Y - 10), _root.View!);
            phone.TrackMoved(above);
            if (cancelRow.Preview != null || cancelRow.DropHoveredSlot != null
                || cancelRow.ScaledSlotForChecks != null)
                throw new InvalidOperationException(
                    $"手机竖屏紧凑取消后预览 {cancelRow.Preview}、hover {cancelRow.DropHoveredSlot}");
            phone.TrackEnded(above);
            if (_commits.Count != cancel) throw new InvalidOperationException("手机竖屏取消区抬手写回了星级");
            await WaitAsync(() => !popup.IsOpen, "手机竖屏紧凑取消后弹窗收起");
            _lines.Add($"PASS RATING-07 手机竖屏紧凑：上下张开启时槽位 {slot.Width:0.#} → 紧凑态；起手打开星级胶囊（Up、" +
                $"面板在胶囊上方且安全区内），点弹窗 2 号星写回 2、相对滑动 {slideDistance:0.#} 点预览 5 并写回 5、越出浮窗远端 0 次写回并收起弹窗");

            // 竖屏 · 上下张关闭：默认勾选命令多于三项时，独立上一张/下一张补位进入可选命令组，
            // 先扣除可选命令组的占宽，再按剩余槽位判定星级形态。
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowNavigationButtons = false);
            await SettleAsync();
            VerifyPhoneCommandGroup("竖屏关闭上下张");
            slot = _root.PhoneSlots.Rating;
            int defaultCommands = PhoneControlCommands.Resolve(
                _main.ControlVM.EnabledControls.Select(hotkey => hotkey.Command), showNavigationButtons: false).Length;
            if (phone.Form != RatingControlGeometry.ResolveForm(slot.Width))
                throw new InvalidOperationException(
                    $"竖屏关闭上下张后槽位 {slot.Width:0.#} 的形态 {phone.Form} 与 ResolveForm 不一致");
            _lines.Add($"PASS SHELL-08 竖屏关闭上下张：共享生效命令 {defaultCommands} 项占宽后星级槽位 {slot.Width:0.#} → {phone.Form}");

            // 覆盖展开态：临时只保留一项命令，让星级槽位放得下展开长度；本段结束后恢复原勾选。
            var commandDisplay = _main.Settings.Hotkeys
                .ToDictionary(hotkey => hotkey.Command, hotkey => hotkey.IsDisplay, StringComparer.Ordinal);
            await UiDispatcher.InvokeAsync(() =>
            {
                foreach (var hotkey in _main.Settings.Hotkeys.ToArray()) hotkey.IsDisplay = hotkey.Command == "Exchange";
            });
            await SettleAsync();
            slot = _root.PhoneSlots.Rating;
            if (slot.Width < RatingControlGeometry.ExpandedLength)
                throw new InvalidOperationException($"竖屏只保留一项命令后星级槽位 {slot.Width:0.#} 仍放不下展开长度 {RatingControlGeometry.ExpandedLength:0.#}");
            if (phone.Form != RatingControlGeometry.ResolveForm(slot.Width))
                throw new InvalidOperationException(
                    $"竖屏展开槽位 {slot.Width:0.#} 的形态 {phone.Form} 与 ResolveForm 不一致");
            if (phone.Form != RatingControlForm.Expanded)
                throw new InvalidOperationException($"竖屏只保留一项命令时控件形态为 {phone.Form} ≠ Expanded");
            var capsuleFrame = phone.CapsuleFrame;
            if (Math.Abs(capsuleFrame.Width - RatingControlGeometry.ExpandedLength) > Tolerance
                || Math.Abs(capsuleFrame.X - (slot.Width - RatingControlGeometry.ExpandedLength) / 2) > Tolerance)
                throw new InvalidOperationException($"展开胶囊 {Rect(capsuleFrame)} 未在槽位 {RatingControlGeometry.ExpandedLength:0.#} 长居中");
            await HoldAsync("rating-portrait-expanded");

            await SetRatingAsync(file, 2);
            int tap = _commits.Count;
            var row = phone.Row;
            row.SetNeedsLayout();
            row.LayoutIfNeeded();
            var tapCenter = SlotCenter(row, 4);
            row.TrackBegan(tapCenter);
            row.TrackEnded(tapCenter);
            await WaitAsync(() => _commits.Count == tap + 1, "手机竖屏展开点按写回一次");
            if (_commits[tap].Value != 4)
                throw new InvalidOperationException($"手机竖屏展开点按写回 {_commits[tap].Value} ≠ 4");
            await WaitForFileRatingAsync(file, 4, "手机竖屏展开点按");
            await WaitAsync(() => phone.Value == 4, "控件显示 4");

            await SetRatingAsync(file, 2);
            int drag = _commits.Count;
            row.TrackBegan(SlotCenter(row, 1));
            var previews = new List<int>();
            foreach (int value in new[] { 2, 3, 4 })
            {
                row.TrackMoved(SlotCenter(row, value));
                if (row.Preview != value)
                    throw new InvalidOperationException($"手机竖屏竖排滑动到 {value} 时预览 {row.Preview} ≠ {value}");
                previews.Add(value);
            }
            if (_commits.Count != drag)
                throw new InvalidOperationException($"手机竖屏展开滑动过程中写回了 {_commits.Count - drag} 次");
            row.TrackEnded(SlotCenter(row, 4));
            await WaitAsync(() => _commits.Count == drag + 1, "手机竖屏展开滑动写回一次");
            if (_commits[drag].Value != 4)
                throw new InvalidOperationException($"手机竖屏展开滑动写回 {_commits[drag].Value} ≠ 4");
            await WaitForFileRatingAsync(file, 4, "手机竖屏展开滑动");

            int expandedCancel = _commits.Count;
            row.TrackBegan(SlotCenter(row, 4));
            var outPoint = new CGPoint(SlotCenter(row, 4).X,
                (double)row.Bounds.Height + RatingControlGeometry.CancelSlop + 2);
            row.TrackMoved(outPoint);
            if (row.Preview != null)
                throw new InvalidOperationException($"手机竖屏展开越出取消带后预览仍为 {row.Preview}");
            row.TrackEnded(outPoint);
            if (_commits.Count != expandedCancel)
                throw new InvalidOperationException("手机竖屏展开越出取消带后仍写回星级");
            _lines.Add($"PASS RATING-07 手机竖屏展开：只保留一项命令时槽位 {slot.Width:0.#} → 展开态、胶囊 {RatingControlGeometry.ExpandedLength:0.#} 居中；" +
                $"点 4 号写回 4、滑 1→{string.Join("→", previews)} 后抬手写回 4、越出取消带 0 次写回");
            // 冲突来源弹窗（竖屏展开态快照）
            var fixture = _conflict ?? throw new InvalidOperationException("缺少冲突夹具");
            await RebuildConflictAsync(fixture);
            await EnsurePopupClosedAsync();
            int conflictCommits = _commits.Count;
            row.SetNeedsLayout();
            row.LayoutIfNeeded();
            var zero = SlotCenter(row, 0);
            row.TrackBegan(zero);
            row.TrackEnded(zero);
            if (!popup.IsOpen || popup.Mode != RatingPopupMode.Sources)
                throw new InvalidOperationException("手机竖屏冲突三角没有打开来源弹窗");
            if (_commits.Count != conflictCommits)
                throw new InvalidOperationException("手机竖屏冲突三角写回了星级");
            await HoldAsync("rating-portrait-popup-sources");
            popup.Close();
            await WaitAsync(() => !popup.IsOpen, "竖屏来源弹窗收起");

            // 恢复真实默认手机命令配置（上下张 + 3 项默认命令）后再旋转到横屏（刘海在左），
            // 覆盖横屏控制栏 EXIF 挤压星级到紧凑图标加数字态的真实默认场景。
            await UiDispatcher.InvokeAsync(() =>
            {
                foreach (var hotkey in _main.Settings.Hotkeys.ToArray())
                    if (commandDisplay.TryGetValue(hotkey.Command, out bool display)) hotkey.IsDisplay = display;
                _main.Settings.ShowNavigationButtons = true;
                _root.BuildControls();
                _root.SupportedOrientationsOverride = UIInterfaceOrientationMask.LandscapeRight;
                _root.SetNeedsUpdateOfSupportedInterfaceOrientations();
            });
            await RequestOrientationAsync(UIInterfaceOrientationMask.LandscapeRight);
            await SettleAsync();
            if (_root.Form != ScreenForm.PhoneLandscape || !_root.NotchOnLeft)
                throw new InvalidOperationException($"横屏（刘海在左）形态 {_root.Form}、刘海在左={_root.NotchOnLeft}");
            VerifyPhoneCommandGroup("横屏默认命令");
            await VerifyLandscapeControlAsync(fixture, RatingPopupDirection.Left, "rating-landscape-notch-left",
                "rating-landscape-popup", suite: "横屏刘海在左");

            // 弹窗打开状态下旋转到刘海在右：旋转收起弹窗，控件值仍等于文件真值。
            // 带 EXIF 时横屏星级是紧凑态，起手即打开弹窗（展开态星排此时隐藏，不接收手势）。
            var conflictFile = _main.CurrentFile ?? throw new InvalidOperationException("横屏旋转检查没有当前照片");
            await EnsurePopupClosedAsync();
            phone.TrackBegan(CapsuleCenter(phone));
            if (!popup.IsOpen) throw new InvalidOperationException("旋转收起检查：弹窗未打开");
            await UiDispatcher.InvokeAsync(() =>
            {
                _root.SupportedOrientationsOverride = UIInterfaceOrientationMask.LandscapeLeft;
                _root.SetNeedsUpdateOfSupportedInterfaceOrientations();
            });
            await RequestOrientationAsync(UIInterfaceOrientationMask.LandscapeLeft);
            await WaitAsync(() => !popup.IsOpen, "旋转收起弹窗");
            await SettleAsync();
            if (_root.NotchOnLeft)
                throw new InvalidOperationException("横屏（刘海在右）仍未切换刘海方向");
            if (phone.Value != Math.Max(0, conflictFile.Rating))
                throw new InvalidOperationException(
                    $"旋转后控件显示 {phone.Value} ≠ 文件真值 {Math.Max(0, conflictFile.Rating)}");

            // 横屏（刘海在右）：同一份几何与方向表
            await VerifyLandscapeControlAsync(fixture, RatingPopupDirection.Right, snapshot: null,
                popupStage: null, suite: "横屏刘海在右");

            await UiDispatcher.InvokeAsync(() =>
            {
                _root.SupportedOrientationsOverride = UIInterfaceOrientationMask.Portrait;
                _root.SetNeedsUpdateOfSupportedInterfaceOrientations();
            });
            await RequestOrientationAsync(UIInterfaceOrientationMask.Portrait);
            await SettleAsync();
        }

        /// <summary>
        /// 手机横屏一个刘海方向：控制栏先保住星级紧凑长度、剩下才给 EXIF 列（EXIF 开 → 紧凑竖排胶囊），
        /// 起手打开星级胶囊（方向朝主图内侧）、点弹窗星排写回、冲突三角弹窗；EXIF 关闭后星级槽位取剩余长度
        /// 并封顶展开态固有长度、整组在可用纵向区间居中 → 展开竖排（5 号在 0 号上方）并沿星列滑动 5→2。
        /// </summary>
        /// <param name="fixture">冲突夹具。</param>
        /// <param name="expected">该方向期望的弹窗方向。</param>
        /// <param name="snapshot">控制栏截图检查点（null 不截图）。</param>
        /// <param name="popupStage">弹窗截图检查点（null 不截图）。</param>
        /// <param name="suite">报告范围名。</param>
        /// <returns>任务。</returns>
        private async Task VerifyLandscapeControlAsync(ConflictFixture fixture, RatingPopupDirection expected,
            string? snapshot, string? popupStage, string suite)
        {
            var phone = _root.PhoneRatingControl;
            await EnsurePopupClosedAsync();
            await UiDispatcher.InvokeAsync(() => _main.IsExifViewVisible = true);
            await SettleAsync();
            var slot = _root.PhoneSlots.Rating;
            if (phone.Horizontal)
                throw new InvalidOperationException($"{suite} 星级控件不是竖排");
            if (Math.Abs((double)phone.Bounds.Width - RatingControlGeometry.Thickness) > Tolerance)
                throw new InvalidOperationException($"{suite} 竖排控件宽 {phone.Bounds.Width:0.#} ≠ {RatingControlGeometry.Thickness:0.#}");
            var stageFrame = FrameInStage(phone);
            if (!SameRect(stageFrame, new CGRect(slot.X, slot.Y, slot.Width, slot.Height)))
                throw new InvalidOperationException($"{suite} 控件 frame {Rect(stageFrame)} 与槽位 {Rect(slot)} 不一致");
            if (phone.Form != RatingControlGeometry.ResolveForm(slot.Height))
                throw new InvalidOperationException(
                    $"{suite} 槽位高 {slot.Height:0.#} 的形态 {phone.Form} 与 ResolveForm 不一致");
            bool exifShown = Has(_root.PhoneSlots.Exif);
            if (!exifShown)
                throw new InvalidOperationException($"{suite} 横屏控制栏缺少 EXIF 列（EXIF 开关打开且 AC 有显示项）");
            // 控制栏先保住紧凑态最短长度，剩余长度才给 EXIF，因此带 EXIF 时星级是紧凑态。
            if (phone.Form != RatingControlForm.Compact)
                throw new InvalidOperationException(
                    $"{suite} 带 EXIF 时星级槽位高 {slot.Height:0.#} 为 {phone.Form} ≠ Compact");
            var capsuleFrame = phone.CapsuleFrame;
            if (Math.Abs(capsuleFrame.Height - slot.Height) > Tolerance)
                throw new InvalidOperationException($"{suite} 紧凑胶囊高 {capsuleFrame.Height:0.#} 未铺满槽位 {slot.Height:0.#}");
            var expectedStyle = RatingControlGeometry.ResolveCompactStyle(slot.Height, phone.Conflict);
            if (phone.CompactStyle != expectedStyle)
                throw new InvalidOperationException(
                    $"{suite} 横屏紧凑槽位高 {slot.Height:0.#}（conflict={phone.Conflict}）呈现 {phone.CompactStyle} ≠ 期望 {expectedStyle}");
            if (expectedStyle == RatingCompactStyle.Badge)
            {
                var badgeIcon = phone.Cluster.BadgeIconView.Frame;
                var badgeDigit = phone.Cluster.BadgeDigitLabel.Frame;
                double badgeCapTop = (double)(phone.Cluster.BadgeDigitLabel.Font.Ascender - phone.Cluster.BadgeDigitLabel.Font.CapHeight);
                if (phone.Cluster.BadgeIconView.Hidden || phone.Cluster.BadgeDigitLabel.Hidden
                    || badgeIcon.GetMidY() >= badgeDigit.GetMidY()
                    || badgeIcon.GetMaxY() >= badgeDigit.Y + badgeCapTop)
                    throw new InvalidOperationException(
                        $"{suite} 横屏紧凑图标加数字排版异常：icon={Rect(badgeIcon)} digit={Rect(badgeDigit)}");
            }
            if (snapshot != null) await HoldAsync(snapshot);

            await ResolveConflictAsync(fixture, 3);
            await SetRatingAsync(fixture.Photo, 3);
            if (snapshot != null) await HoldAsync(snapshot + "-rated");
            await SetRatingAsync(fixture.Photo, 0);
            if (snapshot != null) await HoldAsync(snapshot + "-zero");
            await SetRatingAsync(fixture.Photo, 3);
            int before = _commits.Count;
            var capsule = CapsuleCenter(phone);
            var popup = _root.RatingPopup;
            phone.TrackBegan(capsule);
            if (!popup.IsOpen) throw new InvalidOperationException($"{suite} 横屏紧凑控件没有打开弹窗");
            if (popup.Mode != RatingPopupMode.Selector)
                throw new InvalidOperationException($"{suite} 紧凑弹窗形态为 {popup.Mode} ≠ Selector");
            if (popup.Direction != expected)
                throw new InvalidOperationException($"{suite} 控件弹窗方向 {popup.Direction} ≠ 期望 {expected}");
            var capsuleHost = FrameInHost(phone.Capsule);
            RequirePanelOnSide(new LayoutRect(capsuleHost.X, capsuleHost.Y, capsuleHost.Width, capsuleHost.Height),
                expected, suite);
            if (popupStage != null) await HoldAsync(popupStage);
            if (popup.TrackingRow is not { } tapRow)
                throw new InvalidOperationException($"{suite} 紧凑弹窗没有可续接的星排");
            var tap = SlotCenter(tapRow, 2);
            tapRow.TrackBegan(tap);
            tapRow.TrackEnded(tap);
            phone.TrackCancelled();
            await WaitAsync(() => _commits.Count == before + 1, $"{suite} 紧凑弹窗点选写回一次");
            if (_commits[before].Value != 2)
                throw new InvalidOperationException($"{suite} 紧凑弹窗点选写回 {_commits[before].Value} ≠ 2");
            await WaitForFileRatingAsync(fixture.Photo, 2, $"{suite} 紧凑弹窗写回");
            await WaitAsync(() => !popup.IsOpen && phone.Value == 2, $"{suite} 紧凑弹窗收起且控件显示 2");

            // 冲突三角（0 号）：紧凑态只打开来源弹窗、不写值。
            await RebuildConflictAsync(fixture);
            await EnsurePopupClosedAsync();
            int conflict = _commits.Count;
            phone.TrackBegan(capsule);
            if (!popup.IsOpen) throw new InvalidOperationException($"{suite} 冲突三角没有打开弹窗");
            if (popup.Mode != RatingPopupMode.Sources)
                throw new InvalidOperationException($"{suite} 冲突弹窗形态为 {popup.Mode} ≠ Sources");
            if (popup.Direction != expected)
                throw new InvalidOperationException($"{suite} 冲突弹窗方向 {popup.Direction} ≠ 期望 {expected}");
            RequirePanelOnSide(new LayoutRect(capsuleHost.X, capsuleHost.Y, capsuleHost.Width, capsuleHost.Height),
                expected, suite);
            phone.TrackCancelled();
            if (_commits.Count != conflict) throw new InvalidOperationException($"{suite} 冲突三角写回了星级");
            popup.Close();
            await WaitAsync(() => !popup.IsOpen, $"{suite} 冲突弹窗收起");
            _lines.Add($"PASS RATING-07/04 {suite}：EXIF 列在控制栏顶端，星级槽位高 {slot.Height:0.#} → 紧凑竖排胶囊（宽 {RatingControlGeometry.Thickness:0.#}、铺满槽位）；" +
                $"起手打开星级胶囊（方向 {expected}、面板落在该侧），点弹窗 2 号星写回 2，冲突三角打开来源弹窗且 0 次写回");

            // SHELL-09「显示评分」关闭：评分槽与一道组间距移出测量，EXIF 列直接接命令组并重新居中。
            int baselineExifItems = _root.PhoneSlots.ExifItems;
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowRating = false);
            await SettleAsync();
            await WaitAsync(() => !Has(_root.PhoneSlots.Rating) && phone.Hidden, $"{suite} 显示评分关闭移除竖排评分槽");
            var hiddenSlots = _root.PhoneSlots;
            var hiddenInput = _root.PhoneSlotsInput;
            if (Has(hiddenSlots.Rating) || !phone.Hidden || hiddenInput.ShowRating)
                throw new InvalidOperationException($"{suite} 显示评分关闭后竖排控件仍保留评分槽/可见/输入未关闭");
            if (!Has(hiddenSlots.Exif) || hiddenSlots.ExifItems < baselineExifItems)
                throw new InvalidOperationException(
                    $"{suite} 显示评分关闭未把长度释放给 EXIF：{hiddenSlots.ExifItems}/{baselineExifItems} 项");
            LayoutRect hiddenNext = Has(hiddenSlots.Commands) ? hiddenSlots.Commands : default;
            if (Has(hiddenNext)
                && Math.Abs(hiddenNext.Y - (hiddenSlots.Exif.MaxY + ToolRegionGeometry.GroupSpacing)) > Tolerance)
                throw new InvalidOperationException(
                    $"{suite} 显示评分关闭后 EXIF 未直接接命令组：命令 Y {hiddenNext.Y:0.#}，EXIF 末端 {hiddenSlots.Exif.MaxY:0.#}");
            double hiddenTop = Math.Max(hiddenInput.Safe.Top, hiddenInput.ControlBand.Top) + ToolRegionGeometry.Padding;
            double hiddenBottom = (double)_root.Stage.Bounds.Height
                - Math.Max(hiddenInput.Safe.Bottom, hiddenInput.ControlBand.Bottom) - ToolRegionGeometry.Padding;
            double hiddenLastBottom = Has(hiddenNext) ? hiddenNext.MaxY : hiddenSlots.Exif.MaxY;
            if (Math.Abs((hiddenSlots.Exif.Y - hiddenTop) - (hiddenBottom - hiddenLastBottom)) > Tolerance)
                throw new InvalidOperationException(
                    $"{suite} 显示评分关闭后整组未重新居中：上余量 {hiddenSlots.Exif.Y - hiddenTop:0.#}，"
                    + $"下余量 {hiddenBottom - hiddenLastBottom:0.#}");
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowRating = true);
            await SettleAsync();
            await WaitAsync(() => Has(_root.PhoneSlots.Rating) && !phone.Hidden, $"{suite} 显示评分恢复竖排评分槽");
            if (!Has(_root.PhoneSlots.Rating) || phone.Hidden)
                throw new InvalidOperationException($"{suite} 显示评分恢复后竖排评分槽未还原");
            _lines.Add($"PASS SHELL-09 {suite}：显示评分关闭后评分槽为空、EXIF 项 {baselineExifItems}→{hiddenSlots.ExifItems} 并直接接命令组，" +
                $"整组在工具区内边距 10 的可用区间内重新居中；恢复后评分槽还原");

            // EXIF 关闭：星级槽位取剩余长度并封顶展开态固有长度，整组在可用纵向区间居中（末端按钮不贴底），
            // 保留展开态星列滑动覆盖。
            await UiDispatcher.InvokeAsync(() => _main.IsExifViewVisible = false);
            await SettleAsync();
            if (Has(_root.PhoneSlots.Exif))
                throw new InvalidOperationException($"{suite} EXIF 关闭后仍显示 EXIF 列");
            slot = _root.PhoneSlots.Rating;
            var controlInput = _root.PhoneSlotsInput;
            double columnTop = Math.Max(controlInput.Safe.Top, controlInput.ControlBand.Top) + ToolRegionGeometry.Padding;
            double columnBottom = (double)_root.Stage.Bounds.Height
                - Math.Max(controlInput.Safe.Bottom, controlInput.ControlBand.Bottom) - ToolRegionGeometry.Padding;
            double columnLength = Math.Max(0, columnBottom - columnTop);
            double commandLength = controlInput.CommandCount * controlInput.CommandButtonSize;
            double expectedSlot = Math.Min(RatingControlGeometry.ExpandedLength,
                Math.Max(0, columnLength - (commandLength > 0 ? ToolRegionGeometry.GroupSpacing : 0) - commandLength));
            if (Math.Abs(slot.Height - expectedSlot) > Tolerance)
                throw new InvalidOperationException(
                    $"{suite} EXIF 关闭后星级槽位高 {slot.Height:0.#} ≠ 剩余长度封顶 {expectedSlot:0.#}"
                    + $"（可用纵向区间 {columnLength:0.#}，命令组 {commandLength:0.#}）");
            var commands = _root.PhoneSlots.Commands;
            var columnOwner = Has(commands) ? commands : slot;
            if (Math.Abs(slot.X - columnOwner.X) > Tolerance)
                throw new InvalidOperationException(
                    $"{suite} EXIF 关闭后星级与命令组不在同一列：{slot.X:0.#} vs {columnOwner.X:0.#}");
            double topMargin = slot.Y - columnTop;
            double bottomMargin = columnBottom - columnOwner.MaxY;
            if (Math.Abs(topMargin - bottomMargin) > Tolerance || topMargin < -Tolerance)
                throw new InvalidOperationException(
                    $"{suite} EXIF 关闭后整组未在可用纵向区间居中：上余量 {topMargin:0.#}，下余量 {bottomMargin:0.#}");
            if (expectedSlot >= RatingControlGeometry.ExpandedLength - Tolerance && bottomMargin < Tolerance)
                throw new InvalidOperationException(
                    $"{suite} 星级封顶后末端按钮仍贴列底（下余量 {bottomMargin:0.#}）");
            if (phone.Form != RatingControlGeometry.ResolveForm(slot.Height))
                throw new InvalidOperationException(
                    $"{suite} EXIF 关闭后槽位高 {slot.Height:0.#} 的形态 {phone.Form} 与 ResolveForm 不一致");
            if (phone.Form != RatingControlForm.Expanded)
            {
                _lines.Add($"NOTE RATING-07 {suite}：EXIF 关闭后槽位高 {slot.Height:0.#} < "
                    + $"{RatingControlGeometry.ExpandedLength:0.#}，该窗口仍为紧凑态，跳过展开态星列滑动");
                await UiDispatcher.InvokeAsync(() => _main.IsExifViewVisible = true);
                await SettleAsync();
                return;
            }
            var row = phone.Row;
            row.SetNeedsLayout();
            row.LayoutIfNeeded();
            if (row.SlotViews[5].Frame.Y >= row.SlotViews[0].Frame.Y)
                throw new InvalidOperationException($"{suite} 竖排星列 5 号未排在 0 号上方");

            await ResolveConflictAsync(fixture, 3);
            await SetRatingAsync(fixture.Photo, 3);
            int slide = _commits.Count;
            row.TrackBegan(SlotCenter(row, 5));
            if (row.Preview != 5) throw new InvalidOperationException($"{suite} 竖排起手预览 {row.Preview} ≠ 5");
            var previews = new List<int> { 5 };
            foreach (int value in new[] { 4, 3, 2 })
            {
                row.TrackMoved(SlotCenter(row, value));
                if (row.Preview != value)
                    throw new InvalidOperationException($"{suite} 竖排滑动到 {value} 时预览 {row.Preview} ≠ {value}");
                previews.Add(value);
            }
            if (_commits.Count != slide)
                throw new InvalidOperationException($"{suite} 竖排滑动过程中写回了 {_commits.Count - slide} 次");
            row.TrackEnded(SlotCenter(row, 2));
            await WaitAsync(() => _commits.Count == slide + 1, $"{suite} 竖排滑动写回一次");
            if (_commits[slide].Value != 2)
                throw new InvalidOperationException($"{suite} 竖排滑动写回 {_commits[slide].Value} ≠ 2");
            await WaitForFileRatingAsync(fixture.Photo, 2, $"{suite} 竖排滑动");
            _lines.Add($"PASS RATING-07 {suite}：EXIF 关闭后槽位高 {slot.Height:0.#}（封顶 {RatingControlGeometry.ExpandedLength:0.#}、"
                + $"整组上下余量 {topMargin:0.#}/{bottomMargin:0.#}）→ 展开竖排、星列 5 号在 0 号上方，" +
                $"竖排滑动预览 {string.Join("→", previews)} 后抬手写回 2");
            await UiDispatcher.InvokeAsync(() => _main.IsExifViewVisible = true);
            await SettleAsync();
        }

        #endregion

        #region iPad：宽形态控制栏

        /// <summary>iPad：行/列两向的星级分组、胶囊与命令按钮几何、冲突三角弹窗方向，以及显示评分显隐。</summary>
        /// <returns>任务。</returns>
        private async Task VerifyPadAsync()
        {
            var fixture = _conflict ?? throw new InvalidOperationException("缺少冲突夹具");
            await UiDispatcher.InvokeAsync(() =>
            {
                _main.Settings.LayoutMode = LayoutMode.Row;
                _main.Settings.ShowRating = true;
                _root.BuildControls();
            });
            await WaitAsync(() => _root.Form == ScreenForm.Wide && _main.IsRowLayout, "宽形态行布局");
            await SettleAsync();
            var control = _root.ControlBar.RatingControl;
            if (!_root.ControlBar.HasRatingGroup)
                throw new InvalidOperationException("宽形态行布局缺少星级分组");
            if (control.Form != RatingControlForm.Expanded)
                throw new InvalidOperationException($"行布局星级控件形态为 {control.Form} ≠ Expanded");
            RequireCapsule(control, RatingControlGeometry.ExpandedLength, RatingControlGeometry.Thickness, "行布局");
            RequireCommandButtons(DesignTokens.ShellGlassButtonSize, "行布局");
            RequireWideGlassHierarchy("行布局");
            await HoldAsync("rating-wide-row");

            await RebuildConflictAsync(fixture);
            await EnsurePopupClosedAsync();
            var popup = _root.RatingPopup;
            int before = _commits.Count;
            var row = control.Row;
            row.SetNeedsLayout();
            row.LayoutIfNeeded();
            var zero = SlotCenter(row, 0);
            row.TrackBegan(zero);
            row.TrackEnded(zero);
            if (!popup.IsOpen) throw new InvalidOperationException("行布局冲突三角没有打开弹窗");
            if (popup.Mode != RatingPopupMode.Sources)
                throw new InvalidOperationException($"行布局冲突弹窗形态为 {popup.Mode} ≠ Sources");
            if (popup.Direction != RatingPopupDirection.Up)
                throw new InvalidOperationException($"行布局控件弹窗方向 {popup.Direction} ≠ Up");
            var capsuleHost = FrameInHost(control.Capsule);
            RequirePanelOnSide(new LayoutRect(capsuleHost.X, capsuleHost.Y, capsuleHost.Width, capsuleHost.Height),
                RatingPopupDirection.Up, "行布局");
            if (_commits.Count != before) throw new InvalidOperationException("行布局冲突三角写回了星级");
            await HoldAsync("rating-wide-row-popup-sources");
            popup.Close();
            await WaitAsync(() => !popup.IsOpen, "行布局来源弹窗收起");
            _lines.Add($"PASS RATING-07 宽形态行布局：星级分组在场、控件展开、胶囊 {RatingControlGeometry.ExpandedLength:0.#}×{RatingControlGeometry.Thickness:0.#}、" +
                $"命令按钮 {DesignTokens.ShellGlassButtonSize:0.#}×{DesignTokens.ShellGlassButtonSize:0.#}；" +
                "冲突三角打开 Sources 弹窗（方向 Up、面板在上方或贴住放置边界）且 0 次写回");

            await UiDispatcher.InvokeAsync(() => _main.Settings.LayoutMode = LayoutMode.Col);
            await WaitAsync(() => !_main.IsRowLayout, "宽形态列布局");
            await SettleAsync();
            control = _root.ControlBar.RatingControl;
            if (control.Form != RatingControlForm.Expanded)
                throw new InvalidOperationException($"列布局星级控件形态为 {control.Form} ≠ Expanded");
            RequireCapsule(control, RatingControlGeometry.Thickness, RatingControlGeometry.ExpandedLength, "列布局");
            RequireCommandButtons(DesignTokens.ShellGlassButtonSize, "列布局");
            RequireWideGlassHierarchy("列布局");
            RequireWideColumnEqualWidth("列布局");
            await HoldAsync("rating-wide-col");
            await VerifyWideControlStabilityAsync("列布局");
            await VerifyRatingPressGeometryAsync("列布局");

            await EnsurePopupClosedAsync();
            row = control.Row;
            row.SetNeedsLayout();
            row.LayoutIfNeeded();
            zero = SlotCenter(row, 0);
            row.TrackBegan(zero);
            row.TrackEnded(zero);
            if (!popup.IsOpen) throw new InvalidOperationException("列布局冲突三角没有打开弹窗");
            if (popup.Direction != RatingPopupDirection.Left)
                throw new InvalidOperationException($"列布局控件弹窗方向 {popup.Direction} ≠ Left");
            capsuleHost = FrameInHost(control.Capsule);
            RequirePanelOnSide(new LayoutRect(capsuleHost.X, capsuleHost.Y, capsuleHost.Width, capsuleHost.Height),
                RatingPopupDirection.Left, "列布局");
            await HoldAsync("rating-wide-col-popup");
            popup.Close();
            await WaitAsync(() => !popup.IsOpen, "列布局来源弹窗收起");
            _lines.Add($"PASS RATING-07 宽形态列布局：控件展开、胶囊 {RatingControlGeometry.Thickness:0.#}×{RatingControlGeometry.ExpandedLength:0.#}、" +
                $"命令按钮 {DesignTokens.ShellGlassButtonSize:0.#}×{DesignTokens.ShellGlassButtonSize:0.#}；" +
                "冲突三角弹窗方向 Left 且面板落在控件左侧（放不下时贴住放置边界）");

            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowRating = false);
            await WaitAsync(() => !_root.ControlBar.HasRatingGroup, "显示评分关闭移除星级组");
            await SettleAsync();
            if (!_root.ControlBar.RatingControl.Hidden)
                throw new InvalidOperationException("显示评分关闭后星级控件仍可见");
            await UiDispatcher.InvokeAsync(() => _main.Settings.ShowRating = true);
            await WaitAsync(() => _root.ControlBar.HasRatingGroup, "显示评分开启恢复星级组");
            await SettleAsync();
            if (_root.ControlBar.RatingControl.Hidden)
                throw new InvalidOperationException("显示评分开启后星级控件仍隐藏");
            if (_root.ControlBar.RatingControl.Form != RatingControlForm.Expanded)
                throw new InvalidOperationException($"恢复后星级控件形态为 {_root.ControlBar.RatingControl.Form} ≠ Expanded");
            _lines.Add("PASS TOOLBAR-03 显示评分：关闭后宽形态控制栏移除星级分组（HasRatingGroup=false、控件隐藏），" +
                "开启后星级分组恢复为展开态");
        }

        /// <summary>核对星级控件胶囊尺寸（控件自身坐标）。</summary>
        /// <param name="control">星级控件。</param>
        /// <param name="width">期望宽。</param>
        /// <param name="height">期望高。</param>
        /// <param name="context">报告范围名。</param>
        private static void RequireCapsule(iOSRatingControl control, double width, double height, string context)
        {
            var frame = control.CapsuleFrame;
            if (Math.Abs(frame.Width - width) > Tolerance || Math.Abs(frame.Height - height) > Tolerance)
                throw new InvalidOperationException($"{context} 胶囊 {Rect(frame)} ≠ {width:0.#}×{height:0.#}");
        }

        /// <summary>核对控制栏命令按钮都是共享边长圆按钮。</summary>
        /// <param name="size">期望边长。</param>
        /// <param name="context">报告范围名。</param>
        private void RequireCommandButtons(double size, string context)
        {
            var commands = _root.ControlBar.Commands;
            if (commands.Count == 0) throw new InvalidOperationException($"{context} 控制栏没有命令按钮");
            foreach (var (command, button) in commands)
            {
                var frame = button.Frame;
                if (Math.Abs((double)frame.Width - size) > Tolerance || Math.Abs((double)frame.Height - size) > Tolerance)
                    throw new InvalidOperationException($"{context} 命令 {command} 按钮 {Rect(frame)} ≠ {size:0.#}×{size:0.#}");
            }
        }

        /// <summary>
        /// 宽形态玻璃层级（SHELL-12）：星级控件与命令圆按钮都是共同玻璃容器内容区的直接子视图（平级效果元素），
        /// 中间不夹整组命中视图；EXIF 块（含无衬底变体）留在文档上、不进玻璃容器。
        /// </summary>
        /// <param name="context">报告范围名。</param>
        private void RequireWideGlassHierarchy(string context)
        {
            var bar = _root.ControlBar;
            var glass = bar.GlassContainer.ContentView;
            if (!ReferenceEquals(bar.RatingControl.Superview, glass))
                throw new InvalidOperationException($"{context} 星级控件未与命令玻璃平级挂在共同玻璃容器内容区");
            if (bar.ExifGroup is { } exif)
            {
                if (ReferenceEquals(exif.Superview, glass))
                    throw new InvalidOperationException($"{context} EXIF 块不应进入玻璃容器");
                if (!ReferenceEquals(exif.Superview, bar))
                    throw new InvalidOperationException($"{context} EXIF 块未直接挂在透明文档上");
            }
            var buttons = bar.Commands.Values.ToArray();
            foreach (var (command, button) in bar.Commands)
            {
                if (!ReferenceEquals(button.Superview, glass))
                    throw new InvalidOperationException($"{context} 命令 {command} 的圆按钮未直接挂在共同玻璃容器内容区");
                if (!ReferenceEquals(button.Superview, bar.RatingControl.Superview))
                    throw new InvalidOperationException($"{context} 命令 {command} 的圆按钮与星级控件不在同一层玻璃容器内容区");
            }
            for (int first = 0; first < buttons.Length; first++)
                for (int second = first + 1; second < buttons.Length; second++)
                    if (SameRect(FrameInBar(buttons[first]), FrameInBar(buttons[second])))
                        throw new InvalidOperationException($"{context} 命令圆按钮重叠：{Rect(FrameInBar(buttons[first]))}");
            _lines.Add($"PASS SHELL-12 {context}：星级胶囊与 {buttons.Length} 个命令圆按钮平级挂在共同玻璃容器内容区（无整组命中视图夹层），" +
                "EXIF 块留在透明文档上");
        }

        /// <summary>
        /// 宽形态列布局的同轴规则（TOOLBAR-05）：无衬底 EXIF 列宽与星级、命令同为玻璃按钮边长；
        /// 单列文档时三者中轴一致（多列是整组换列后的合法结果，只核对各自宽度）。
        /// </summary>
        /// <param name="context">报告范围名。</param>
        private void RequireWideColumnEqualWidth(string context)
        {
            var bar = _root.ControlBar;
            double size = DesignTokens.ShellGlassButtonSize;
            var rating = FrameInBar(bar.RatingControl.Capsule);
            if (Math.Abs((double)rating.Width - size) > Tolerance)
                throw new InvalidOperationException($"{context} 星级控件列宽 {(double)rating.Width:0.#} ≠ {size:0.#}");
            var centers = new List<double> { (double)rating.GetMidX() };
            double contentCross = size;
            if (bar.ExifGroup is { } exif)
            {
                double exifWidth = ExifBlockGeometry.Size(exif.VisibleCount, false, bare: true).Width;
                contentCross = Math.Max(contentCross, exifWidth);
                var frame = FrameInBar(exif);
                if (Math.Abs((double)frame.Width - exifWidth) > Tolerance)
                    throw new InvalidOperationException(
                        $"{context} 无衬底 EXIF 列宽 {(double)frame.Width:0.#} ≠ 固有项宽 {exifWidth:0.#}");
                centers.Add((double)frame.GetMidX());
            }
            foreach (var (command, button) in bar.Commands)
            {
                var frame = FrameInBar(button);
                if (Math.Abs((double)frame.Width - size) > Tolerance || Math.Abs((double)frame.Height - size) > Tolerance)
                    throw new InvalidOperationException($"{context} 命令 {command} 按钮 {Rect(frame)} ≠ {size:0.#}×{size:0.#}");
                centers.Add((double)frame.GetMidX());
            }
            // 单列文档的交叉轴 = 两侧外边距 + 一列玻璃按钮；出现整组换列时文档变宽，这是 TOOLBAR-08 的合法结果，
            // 只保留「每列等宽」的裁定（同轴仅对单列断言）。
            double documentCross = bar.Groups.Select(FrameInBar).Max(frame => (double)frame.GetMaxX()) + ToolbarFlowLayout.Padding;
            bool singleColumn = Math.Abs(documentCross - (ToolbarFlowLayout.Padding * 2 + contentCross)) <= Tolerance;
            if (singleColumn && centers.Any(center => Math.Abs(center - centers[0]) > Tolerance))
                throw new InvalidOperationException(
                    $"{context} 单列文档里 EXIF / 星级 / 命令未同轴：中轴 {string.Join("、", centers.Select(center => $"{center:0.#}"))}");
            _lines.Add($"PASS TOOLBAR-05 {context}：无衬底 EXIF 使用固有项宽，星级与命令为 {size:0.#}，" +
                (singleColumn ? "同列中轴一致" : "整组换列后仍保持各自宽度"));
        }

        /// <summary>
        /// 状态刷新与同尺寸重排不拆控件、不碰几何（SHELL-12）：多次真值刷新（含冲突与禁用）、重建入口与强制布局
        /// 都不得换掉星级控件、胶囊、星排、格子、命令按钮或分组的实例，也不得改变任何几何与变换。
        /// </summary>
        /// <param name="context">报告范围名。</param>
        /// <returns>任务。</returns>
        private async Task VerifyWideControlStabilityAsync(string context)
        {
            var bar = _root.ControlBar;
            var control = bar.RatingControl;
            var capsule = control.Capsule;
            var row = control.Row;
            var slots = row.SlotViews.ToArray();
            var commands = bar.Commands.ToArray();
            var groups = bar.Groups.ToArray();
            var exif = bar.ExifGroup;
            var capsuleRect = FrameInBar(capsule);
            var rowRect = FrameInRow(row);
            var slotRects = slots.Select(FrameInRow).ToArray();
            var commandRects = commands.Select(pair => FrameInBar(pair.Value)).ToArray();
            var exifRect = exif == null ? CGRect.Empty : FrameInBar(exif);
            var groupRects = groups.Select(FrameInBar).ToArray();

            for (int round = 0; round < 3; round++)
            {
                int value = round == 1 ? 5 : 2;
                await UiDispatcher.InvokeAsync(() =>
                {
                    control.SetState(value, round == 2, round != 2);
                    _root.BuildControls();
                    bar.SetNeedsLayout();
                    bar.LayoutIfNeeded();
                    control.SetNeedsLayout();
                    control.LayoutIfNeeded();
                    row.SetNeedsLayout();
                    row.LayoutIfNeeded();
                });
                await SettleAsync();

                if (!ReferenceEquals(bar.RatingControl, control) || !ReferenceEquals(control.Capsule, capsule)
                    || !ReferenceEquals(control.Row, row))
                    throw new InvalidOperationException($"{context} 状态刷新替换了星级控件/胶囊/星排实例");
                var groupsNow = bar.Groups.ToArray();
                if (groupsNow.Length != groups.Length)
                    throw new InvalidOperationException($"{context} 状态刷新改变了分组数 {groupsNow.Length}/{groups.Length}");
                for (int index = 0; index < groups.Length; index++)
                    if (!ReferenceEquals(groupsNow[index], groups[index]))
                        throw new InvalidOperationException($"{context} 状态刷新替换了第 {index + 1} 个分组视图");
                if (bar.Commands.Count != commands.Length)
                    throw new InvalidOperationException($"{context} 状态刷新改变了命令数 {bar.Commands.Count}/{commands.Length}");
                foreach (var (command, button) in commands)
                {
                    if (!bar.Commands.TryGetValue(command, out var now) || !ReferenceEquals(now, button))
                        throw new InvalidOperationException($"{context} 状态刷新替换了命令 {command} 的按钮实例");
                }
                if (exif != null && !ReferenceEquals(bar.ExifGroup, exif))
                    throw new InvalidOperationException($"{context} 状态刷新替换了 EXIF 块实例");
                if (!SameRect(FrameInBar(capsule), capsuleRect) || !SameRect(FrameInRow(row), rowRect))
                    throw new InvalidOperationException($"{context} 状态刷新改写了胶囊/星排几何");
                for (int index = 0; index < slots.Length; index++)
                    if (!SameRect(FrameInRow(slots[index]), slotRects[index]))
                        throw new InvalidOperationException($"{context} 状态刷新改写了 {index} 号格几何");
                for (int index = 0; index < commands.Length; index++)
                    if (!SameRect(FrameInBar(commands[index].Value), commandRects[index]))
                        throw new InvalidOperationException($"{context} 状态刷新改写了命令 {commands[index].Key} 的位置");
                if (exif != null && !SameRect(FrameInBar(exif), exifRect))
                    throw new InvalidOperationException($"{context} 状态刷新改写了 EXIF 块几何");
                for (int index = 0; index < groups.Length; index++)
                    if (!SameRect(FrameInBar(groups[index]), groupRects[index]))
                        throw new InvalidOperationException($"{context} 状态刷新改写了第 {index + 1} 个分组几何");
                if (!IsIdentity(capsule.Transform) || !IsIdentity(row.Transform))
                    throw new InvalidOperationException($"{context} 状态刷新给胶囊/星排加了变换");
            }

            var file = _main.CurrentFile;
            await UiDispatcher.InvokeAsync(() => control.SetState(
                Math.Max(0, file?.Rating ?? 0), file?.HasRatingConflict ?? false, file != null));
            await SettleAsync();
            _lines.Add($"PASS SHELL-12 {context}：三轮真值刷新（含冲突与禁用）+ 重建入口 + 同尺寸强制布局后，" +
                "星级控件/胶囊/星排/六格/命令按钮/分组实例与全部几何、变换逐项不变（不拆控件、不重写交互几何）");
        }

        /// <summary>
        /// 星排按压与重排的几何稳定（RATING-07）：格子带按压缩放变换时，真值刷新与强制重排不得用 frame 反解 bounds
        /// 把缩放固化成永久尺寸变化；取消后回弹到单位变换且格子几何与按压前逐项一致。
        /// </summary>
        /// <param name="context">报告范围名。</param>
        /// <returns>任务。</returns>
        private async Task VerifyRatingPressGeometryAsync(string context)
        {
            var control = _root.ControlBar.RatingControl;
            if (control.Form != RatingControlForm.Expanded) return;
            var row = control.Row;
            var slot = row.SlotViews[3];
            var reduceMotion = row.ReduceMotionProvider;
            row.ReduceMotionProvider = () => false;
            try
            {
                row.SetNeedsLayout();
                row.LayoutIfNeeded();
                var before = FrameInRow(slot);
                row.TrackBegan(SlotCenter(row, 3));
                await Task.Delay(400);
                double scale = (double)slot.Transform.A;
                if (scale <= 1.01)
                    throw new InvalidOperationException($"{context} 星排按压放大未生效（scale {scale:0.###}）");
                var file = _main.CurrentFile;
                await UiDispatcher.InvokeAsync(() =>
                {
                    control.SetState(Math.Max(0, file?.Rating ?? 0), file?.HasRatingConflict ?? false, file != null);
                    row.SetNeedsLayout();
                    row.LayoutIfNeeded();
                });
                if (Math.Abs((double)slot.Transform.A - scale) > .05)
                    throw new InvalidOperationException(
                        $"{context} 重排把进行中的按压缩放 {scale:0.###} 改成 {(double)slot.Transform.A:0.###}");
                row.TrackCancelled();
                await Task.Delay(400);
                if (!IsIdentity(slot.Transform))
                    throw new InvalidOperationException($"{context} 取消后格子未回弹到单位变换：{slot.Transform}");
                if (!SameRect(FrameInRow(slot), before))
                    throw new InvalidOperationException(
                        $"{context} 取消后格子几何漂移：{Rect(FrameInRow(slot))} ≠ {Rect(before)}");
                _lines.Add($"PASS RATING-07 {context}：格子按压放大 {scale:0.##}× 期间真值刷新与强制重排不改变换，" +
                    "取消后回弹到单位变换且格子几何与按压前一致");
            }
            finally
            {
                row.ReduceMotionProvider = reduceMotion;
            }
        }

        #endregion

        #region 通用等待、旋转与几何判断

        /// <summary>轮询条件，超时抛错（不输出虚假通过）。</summary>
        /// <param name="condition">条件。</param>
        /// <param name="label">等待标签。</param>
        /// <param name="seconds">超时秒数。</param>
        /// <returns>任务。</returns>
        private static async Task WaitAsync(Func<bool> condition, string label, int seconds = 20)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(seconds))
                    throw new TimeoutException($"等待超时：{label}");
                await Task.Delay(25);
            }
        }

        /// <summary>等待一轮布局落地（UIKit 布局 + 共享 VM 通知）。</summary>
        /// <returns>任务。</returns>
        private async Task SettleAsync()
        {
            await Task.Delay(120);
            await UiDispatcher.InvokeAsync(() =>
            {
                _root.View!.LayoutIfNeeded();
                _root.Stage.LayoutIfNeeded();
                _root.ControlBar.LayoutIfNeeded();
            });
            await Task.Delay(80);
        }

        /// <summary>当前界面方向（以 window scene 的有效几何为准）。</summary>
        /// <returns>界面方向。</returns>
        private UIInterfaceOrientation CurrentOrientation()
            => _root.View?.Window?.WindowScene?.EffectiveGeometry?.InterfaceOrientation ?? UIInterfaceOrientation.Unknown;

        /// <summary>确保界面在竖屏（iPhone 竖屏段与收尾共用）。</summary>
        /// <returns>任务。</returns>
        private async Task EnsurePortraitAsync()
        {
            if (CurrentOrientation() == UIInterfaceOrientation.Portrait) return;
            await UiDispatcher.InvokeAsync(() =>
            {
                _root.SupportedOrientationsOverride = UIInterfaceOrientationMask.Portrait;
                _root.SetNeedsUpdateOfSupportedInterfaceOrientations();
            });
            await RequestOrientationAsync(UIInterfaceOrientationMask.Portrait);
        }

        /// <summary>请求系统旋转到指定方向并等待界面方向到位（与形态验收同一口径）。</summary>
        /// <param name="mask">目标方向掩码（单一方向）。</param>
        /// <returns>任务。</returns>
        private async Task RequestOrientationAsync(UIInterfaceOrientationMask mask)
        {
            var expected = mask switch
            {
                UIInterfaceOrientationMask.Portrait => UIInterfaceOrientation.Portrait,
                UIInterfaceOrientationMask.LandscapeRight => UIInterfaceOrientation.LandscapeRight,
                UIInterfaceOrientationMask.LandscapeLeft => UIInterfaceOrientation.LandscapeLeft,
                _ => throw new InvalidOperationException($"星级验收只支持单一方向请求：{mask}"),
            };
            var scene = _root.View!.Window?.WindowScene
                ?? throw new InvalidOperationException("主屏尚未连接到 window scene，无法请求旋转");
            bool accepted = false;
            string failure = "未收到回调";
            scene.RequestGeometryUpdate(new UIWindowSceneGeometryPreferencesIOS(mask), error =>
            {
                accepted = error == null;
                failure = error?.LocalizedDescription ?? string.Empty;
            });
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(100);
                if (CurrentOrientation() == expected) break;
            }
            var actual = CurrentOrientation();
            if (actual != expected)
            {
                throw new InvalidOperationException(
                    $"方向切换超时：请求 {mask}，实际 {actual}（accepted={accepted}，error={failure}，" +
                    $"窗口 {Size(_root.View!.Bounds.Size)}，形态 {_root.Form}）");
            }
            await SettleAsync();
        }

        /// <summary>取胶片栏某一项的卡片；不在可见范围时先程序化滚到该项。</summary>
        /// <param name="index">显示快照索引。</param>
        /// <param name="scope">报告范围名。</param>
        /// <returns>已绑定该索引的卡片。</returns>
        private async Task<iOSThumbnailCard> WaitForCardAsync(int index, string scope)
        {
            var files = _main.FileVM.ThumbnailList.FilteredFiles;
            if (index < 0 || index >= files.Count)
                throw new InvalidOperationException($"{scope} 目标索引越界：{index}/{files.Count}");
            var visible = _root.Filmstrip.Collection.IndexPathsForVisibleItems.Select(path => (int)path.Item).ToArray();
            if (!visible.Contains(index))
            {
                // 共享实例：UIKit 回调与验收可能同时持有同一包装，不得释放。
                var path = NSIndexPath.FromItemSection(index, 0);
                _root.Filmstrip.Collection.ScrollToItem(path, UICollectionViewScrollPosition.None, false);
                await SettleAsync();
            }
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                _root.Filmstrip.Collection.LayoutIfNeeded();
                if (_root.Filmstrip.CardAt(index) is { } card && ReferenceEquals(card.BoundFile, files[index])) return card;
                await Task.Delay(25);
            }
            throw new TimeoutException(
                $"{scope} 胶片栏卡片未创建（索引 {index}，偏移 {Rect(_root.Filmstrip.Collection.ContentOffset)}）");
        }

        /// <summary>面板必须完整落在宿主安全区内。</summary>
        /// <param name="context">报告范围名。</param>
        private void RequirePanelInsideSafeArea(string context)
        {
            var host = _root.View!;
            var safe = host.SafeAreaInsets;
            var allowed = new CGRect((double)safe.Left, (double)safe.Top,
                Math.Max(1, (double)host.Bounds.Width - (double)safe.Left - (double)safe.Right),
                Math.Max(1, (double)host.Bounds.Height - (double)safe.Top - (double)safe.Bottom));
            var frame = _root.RatingPopup.PanelFrame;
            var panel = new CGRect(frame.X, frame.Y, frame.Width, frame.Height);
            if (!Contains(allowed, panel))
                throw new InvalidOperationException($"{context} 面板 {Rect(panel)} 越出宿主安全区 {Rect(allowed)}");
        }

        /// <summary>面板必须落在入口的指定一侧；放不下时允许贴住该侧的放置边界（与共享落位夹取同义）。</summary>
        /// <param name="anchor">入口在宿主坐标中的矩形。</param>
        /// <param name="direction">展开方向。</param>
        /// <param name="context">报告范围名。</param>
        private void RequirePanelOnSide(LayoutRect anchor, RatingPopupDirection direction, string context)
        {
            var panel = _root.RatingPopup.PanelFrame;
            bool onSide = direction switch
            {
                RatingPopupDirection.Up => panel.MaxY <= anchor.Y + Tolerance,
                RatingPopupDirection.Down => panel.Y >= anchor.MaxY - Tolerance,
                RatingPopupDirection.Left => panel.MaxX <= anchor.X + Tolerance,
                _ => panel.X >= anchor.MaxX - Tolerance,
            };
            if (onSide) return;
            var host = _root.View!;
            var safe = host.SafeAreaInsets;
            double edge = DesignTokens.PopupRatingSourcesEdgeMargin;
            var bounds = new LayoutRect((double)safe.Left + edge, (double)safe.Top + edge,
                Math.Max(1, (double)host.Bounds.Width - (double)safe.Left - (double)safe.Right - edge * 2),
                Math.Max(1, (double)host.Bounds.Height - (double)safe.Top - (double)safe.Bottom - edge * 2));
            bool clamped = direction switch
            {
                RatingPopupDirection.Up => panel.Y <= bounds.Y + Tolerance,
                RatingPopupDirection.Down => panel.MaxY >= bounds.MaxY - Tolerance,
                RatingPopupDirection.Left => panel.X <= bounds.X + Tolerance,
                _ => panel.MaxX >= bounds.MaxX - Tolerance,
            };
            if (!clamped)
                throw new InvalidOperationException(
                    $"{context} 面板 {Rect(panel)} 既不在入口 {Rect(anchor)} 的 {direction} 侧，也没有贴住放置边界 {Rect(bounds)}");
        }

        /// <summary>比较颜色与令牌（分量逐项 ±0.01）。</summary>
        /// <param name="actual">实际颜色。</param>
        /// <param name="token">令牌 ARGB。</param>
        /// <param name="context">报告范围名。</param>
        private static void RequireColor(UIColor? actual, uint token, string context)
        {
            var expected = iOSColors.FromToken(token);
            var left = actual?.CGColor.Components ?? [];
            var right = expected.CGColor.Components ?? [];
            if (actual == null || left.Length != right.Length
                || left.Zip(right).Any(pair => Math.Abs((double)(pair.First - pair.Second)) > .01))
                throw new InvalidOperationException(
                    $"{context}：实际 {actual?.ToString() ?? "null"}，预期令牌 0x{token:X8}");
        }

        /// <summary>共享槽位矩形是否非空（空槽位宽高为 0）。</summary>
        /// <param name="rect">共享矩形。</param>
        /// <returns>宽高都大于 0 时为 true。</returns>
        private static bool Has(LayoutRect rect) => rect.Width > 0 && rect.Height > 0;

        /// <summary>两个原生矩形是否一致（±0.5）。</summary>
        /// <param name="left">矩形一。</param>
        /// <param name="right">矩形二。</param>
        /// <returns>一致时为 true。</returns>
        private static bool SameRect(CGRect left, CGRect right)
            => Math.Abs((double)left.X - (double)right.X) <= Tolerance
                && Math.Abs((double)left.Y - (double)right.Y) <= Tolerance
                && Math.Abs((double)left.Width - (double)right.Width) <= Tolerance
                && Math.Abs((double)left.Height - (double)right.Height) <= Tolerance;

        /// <summary>外矩形是否包含内矩形（±0.5）。</summary>
        /// <param name="outer">外矩形。</param>
        /// <param name="inner">内矩形。</param>
        /// <returns>包含时为 true。</returns>
        private static bool Contains(CGRect outer, CGRect inner)
            => (double)inner.X >= (double)outer.X - Tolerance && (double)inner.Y >= (double)outer.Y - Tolerance
                && (double)inner.GetMaxX() <= (double)outer.GetMaxX() + Tolerance
                && (double)inner.GetMaxY() <= (double)outer.GetMaxY() + Tolerance;

        /// <summary>仿射变换是否为单位矩阵。</summary>
        /// <param name="transform">变换。</param>
        /// <returns>为单位矩阵时为 true。</returns>
        private static bool IsIdentity(CGAffineTransform transform)
            => Math.Abs((double)transform.A - 1) < 1e-6 && Math.Abs((double)transform.B) < 1e-6
                && Math.Abs((double)transform.C) < 1e-6 && Math.Abs((double)transform.D - 1) < 1e-6
                && Math.Abs((double)transform.Tx) < .01 && Math.Abs((double)transform.Ty) < .01;

        /// <summary>尺寸格式化。</summary>
        /// <param name="size">尺寸。</param>
        /// <returns>文本。</returns>
        private static string Size(CGSize size) => FormattableString.Invariant($"{size.Width:0.#}×{size.Height:0.#}");

        /// <summary>内边距格式化。</summary>
        /// <param name="insets">内边距。</param>
        /// <returns>文本。</returns>
        private static string Insets(UIEdgeInsets insets)
            => FormattableString.Invariant($"T{insets.Top:0.#} L{insets.Left:0.#} B{insets.Bottom:0.#} R{insets.Right:0.#}");

        /// <summary>共享矩形格式化。</summary>
        /// <param name="rect">矩形。</param>
        /// <returns>文本。</returns>
        private static string Rect(LayoutRect rect)
            => FormattableString.Invariant($"{rect.X:0.#},{rect.Y:0.#} {rect.Width:0.#}×{rect.Height:0.#}");

        /// <summary>UIKit 矩形格式化。</summary>
        /// <param name="rect">矩形。</param>
        /// <returns>文本。</returns>
        private static string Rect(CGRect rect)
            => FormattableString.Invariant($"{rect.X:0.#},{rect.Y:0.#} {rect.Width:0.#}×{rect.Height:0.#}");

        /// <summary>UIKit 点格式化。</summary>
        /// <param name="point">点。</param>
        /// <returns>文本。</returns>
        private static string Rect(CGPoint point) => FormattableString.Invariant($"{point.X:0.#},{point.Y:0.#}");

        #endregion
    }
}
