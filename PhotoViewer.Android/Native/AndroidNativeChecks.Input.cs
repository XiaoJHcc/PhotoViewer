using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Android.Graphics;
using Android.OS;
using Android.Views;
using PhotoViewer.Android.Core;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;
using PhotoViewer.Shared;
using PhotoViewer.ViewModels.Settings;
using IOPath = System.IO.Path;

namespace PhotoViewer.Android.Native;

/// <summary>
/// <c>--es pv-check input</c>（验收专用）：合成滚动事件核对 INPUT-04 精确/离散滚轮分流与修饰键绑定优先（INPUT-03），
/// 并经 <c>Activity.DispatchKeyEvent</c> 构造带 <c>RepeatCount</c> 的真实按键事件核对 INPUT-05 首下/重复设闸与键位别名，
/// 再通过控制栏虚拟节点快照与硬件键盘派发核对 TOOLBAR-11 焦点顺序与命令触发，最后向主图产品入口
/// <c>AndroidPhotoView.OnTouchEvent</c> 派发真实 Down/Move/Up/Cancel（DownTime 起于第一下）核对触摸语义：
/// 放大态拖动跨长按超时、历史批次越容差、双指与 Cancel 后的长按抑制、静止长按与真实双击（INPUT-03/06/07），
/// 时间戳积压的 Down/移动与主线程阻塞恢复后的积压批次、候选过期后的长按、动画途中触摸接管（IMAGE-05）。
/// 事件与按键都走产品自己的入口，不直接调用内部派发方法，也不另开测试分支。
/// </summary>
internal static partial class AndroidNativeChecks
{
    /// <summary>输入模式入口：先打开固定素材，再按 INPUT-03 → INPUT-04 → INPUT-05 → TOOLBAR-11 → 触摸语义顺序核对。</summary>
    private static async Task RunInputChecksAsync()
    {
        var activity = _activity!;
        var main = _main!;
        var session = _session!;
        await WaitForScreenAsync();
        // 素材每次重写：星级断言要从 0 起跑，重复运行结论一致。
        string folder = EnsureLayoutFolder(activity, refresh: true);
        await main.FolderVM.OpenFolderAsync(new AndroidFolderRef(folder));
        await WaitAsync(() => main.CurrentFile != null && session.Image != null, "输入素材上屏", 20000);
        await Task.Delay(400);

        await RunStepAsync("INPUT-04 精确滚动", CheckPreciseScrollAsync);
        await RunStepAsync("IMAGE-06 导航图几何", CheckNavigationIndicatorAsync);
        await RunStepAsync("INPUT-04 离散滚轮", CheckDiscreteWheelAsync);
        await RunStepAsync("INPUT-03 修饰键滚轮优先", CheckModifierWheelAsync);
        await RunStepAsync("INPUT-03/04/06 外接触控板精确滚动", CheckTrackpadPreciseScrollAsync);
        await RunStepAsync("INPUT-05 按键重复", CheckKeyRepeatAsync);
        await RunStepAsync("INPUT-05 键位别名", CheckKeyAliasesAsync);
        await RunStepAsync("TOOLBAR-11 焦点顺序", CheckFocusOrderAsync);
        await RunStepAsync("TOOLBAR-11 键盘触发", CheckKeyboardCommandsAsync);
        // 触摸语义换用手势专用素材（切到另一文件夹，排在最后不影响上面的列表索引断言）。
        await RunStepAsync("INPUT-03 拖动跨长按", CheckDragPastLongPressAsync);
        await RunStepAsync("INPUT-07 历史批次越容差", CheckHistoryBatchAsync);
        await RunStepAsync("INPUT-07 双指取消", CheckTwoFingerAsync);
        await RunStepAsync("INPUT-07 静止长按", CheckLongPressAsync);
        await RunStepAsync("INPUT-07 积压 Down", CheckBackloggedDownAsync);
        await RunStepAsync("INPUT-07 阻塞恢复积压移动", CheckBlockedQueueAsync);
        await RunStepAsync("INPUT-07 候选过期后长按", CheckExpiredCandidateAsync);
        await RunStepAsync("IMAGE-05 动画中断停当前帧", CheckAnimationTakeoverAsync);
        await RunStepAsync("IMAGE-05 放大态拖动惯性", CheckPanFlingInertiaAsync);
        await RunStepAsync("INPUT-06 横竖轻扫统一", CheckSwipeDirectionsAsync);
        await RunStepAsync("INPUT-03 真实双击", CheckRealDoubleTapAsync);
    }

    /// <summary>INPUT-04：触控板精确滚动只平移照片，不派发滚轮命令。</summary>
    private static async Task CheckPreciseScrollAsync()
    {
        var root = _root!;
        root.Photo.ZoomToPhysical(2);
        await WaitAsync(() => !root.Photo.IsFit && Math.Abs(root.Photo.PhysicalScale - 2) < .05, "放大到物理 200%", 10000);
        await Task.Delay(350);

        var viewport = root.Photo.Viewport;
        double scale = viewport.Scale, panX = viewport.PanX, panY = viewport.PanY;
        int wheel = 0;
        var previousWheel = root.Photo.WheelCommand;
        root.Photo.WheelCommand = (up, metaState) =>
        {
            bool handled = previousWheel?.Invoke(up, metaState) ?? false;
            if (handled) wheel++;
            return handled;
        };
        try
        {
            // 横图在竖屏适应区里纵向已完全可见，精确滚动改用横向轴验证平移。
            bool consumed = root.Photo.OnGenericMotionEvent(ScrollEvent(0f, InputSourceType.Touchpad, horizontal: .4f));
            await Task.Delay(250);
            bool scaleKept = Math.Abs(viewport.Scale - scale) < 1e-6;
            bool moved = Math.Abs(viewport.PanX - panX) > .5 || Math.Abs(viewport.PanY - panY) > .5;
            Check("INPUT-04 精确滚动平移", consumed && scaleKept && moved && wheel == 0,
                $"consumed={consumed} scale={scale:0.###}->{viewport.Scale:0.###} "
                + $"pan=({panX:0.#},{panY:0.#})->({viewport.PanX:0.#},{viewport.PanY:0.#}) wheel={wheel}");
        }
        finally
        {
            root.Photo.WheelCommand = previousWheel;
        }
    }

    /// <summary>
    /// IMAGE-06：导航图宿主直接等于缩略图（无边框内边距与外挂文字高度），贴主图适应区右下角距边
    /// <c>nav.margin</c>；长边随主屏形态取 150/100，可见框与百分比取共享视口与当前倍率。
    /// </summary>
    private static async Task CheckNavigationIndicatorAsync()
    {
        var root = _root!;
        var main = _main!;
        var session = _session!;
        await SelectFirstFileAsync();
        bool saved = main.Settings.ShowZoomIndicator;
        main.Settings.ShowZoomIndicator = true;
        try
        {
            if (root.Photo.IsFit) root.Photo.ZoomToPhysical(2);
            await WaitAsync(() => !root.Photo.IsFit && session.Image != null, "导航图放大态", 10000);
            await Task.Delay(400);

            double density = root.Photo.Density;
            bool compact = root.Form != ScreenForm.Wide;
            var navSize = root.Photo.NavigationSize;
            var (hostWidth, hostHeight) = AndroidNavigationOverlay.HostSizeFor(navSize.Width, navSize.Height);
            var overlaySize = root.Navigation.NavSize;
            var pane = root.FitArea;
            var frame = FrameOf(root.Navigation, root, density);

            Check("IMAGE-06 导航图宿主即缩略图",
                root.Navigation.Visibility == ViewStates.Visible
                    && Near(hostWidth, navSize.Width) && Near(hostHeight, navSize.Height)
                    && Near(frame.Width, hostWidth) && Near(frame.Height, hostHeight)
                    && Near(overlaySize.Width, navSize.Width) && Near(overlaySize.Height, navSize.Height),
                $"visible={root.Navigation.Visibility} host={hostWidth:0.#}x{hostHeight:0.#} "
                + $"frame={frame.Width:0.#}x{frame.Height:0.#} nav={navSize.Width:0.#}x{navSize.Height:0.#}");
            Check("IMAGE-06 导航图贴适应区右下角",
                Near(frame.X, pane.MaxX - hostWidth - DesignTokens.NavMargin)
                    && Near(frame.Y, pane.MaxY - hostHeight - DesignTokens.NavMargin),
                $"frame=({frame.X:0.#},{frame.Y:0.#}) pane=({pane.MaxX:0.#},{pane.MaxY:0.#}) "
                + $"size={hostWidth:0.#}x{hostHeight:0.#} margin={DesignTokens.NavMargin}");
            Check("IMAGE-06 导航图长边随形态",
                Near(Math.Max(navSize.Width, navSize.Height), NavigationIndicatorGeometry.LongEdgeFor(compact)),
                $"longEdge={Math.Max(navSize.Width, navSize.Height):0.#} "
                + $"expected={NavigationIndicatorGeometry.LongEdgeFor(compact):0.#} compact={compact} form={root.Form}");

            var viewport = root.Photo.NavigationViewport;
            var shown = root.Navigation.ViewportRect;
            string zoom = $"{root.Photo.PhysicalScale * 100:0.#}%";
            Check("IMAGE-06 导航图可见框与百分比",
                Near(shown.X, viewport.X) && Near(shown.Y, viewport.Y)
                    && Near(shown.Width, viewport.Width) && Near(shown.Height, viewport.Height)
                    && string.Equals(root.Navigation.ZoomText, zoom, StringComparison.Ordinal),
                $"frame={shown} viewport={viewport} text={root.Navigation.ZoomText} expected={zoom}");
        }
        finally
        {
            main.Settings.ShowZoomIndicator = saved;
            if (!root.Photo.IsFit) root.Photo.FitToView();
        }
    }

    /// <summary>INPUT-04：整格离散滚轮一格一次命令；非整格增量按精确滚动平移，不累积成命令。</summary>
    private static async Task CheckDiscreteWheelAsync()
    {
        var root = _root!;
        var main = _main!;
        await SelectFirstFileAsync();
        root.Photo.ZoomToPhysical(2);
        await WaitAsync(() => !root.Photo.IsFit && Math.Abs(root.Photo.PhysicalScale - 2) < .05, "放大到物理 200%", 10000);
        await Task.Delay(300);

        int wheel = 0;
        var previousWheel = root.Photo.WheelCommand;
        root.Photo.WheelCommand = (up, metaState) =>
        {
            bool handled = previousWheel?.Invoke(up, metaState) ?? false;
            if (handled) wheel++;
            return handled;
        };
        try
        {
            // 非整格增量属高分辨率滚动：只平移，不派发命令，也不累积。
            var viewport = root.Photo.Viewport;
            double panX = viewport.PanX, panY = viewport.PanY;
            int wheelBefore = wheel;
            bool first = root.Photo.OnGenericMotionEvent(ScrollEvent(.5f, InputSourceType.Mouse, horizontal: .5f));
            bool second = root.Photo.OnGenericMotionEvent(ScrollEvent(.5f, InputSourceType.Mouse, horizontal: .5f));
            await Task.Delay(300);
            bool moved = Math.Abs(viewport.PanX - panX) > .5 || Math.Abs(viewport.PanY - panY) > .5;
            Check("INPUT-04 非整格增量按精确滚动",
                first && second && moved && wheel == wheelBefore,
                $"consumed={first}/{second} wheel={wheelBefore}->{wheel} "
                + $"pan=({panX:0.#},{panY:0.#})->({viewport.PanX:0.#},{viewport.PanY:0.#})");

            // 整格离散滚轮：一格一次命令。
            await SelectFirstFileAsync();
            var before = main.CurrentFile;
            int wheelBeforeClick = wheel;
            // Android AXIS_VSCROLL 负值为向下滚一格：默认绑定向下滚为下一张。
            bool consumed = root.Photo.OnGenericMotionEvent(ScrollEvent(-1f, InputSourceType.Mouse));
            await Task.Delay(300);
            Check("INPUT-04 离散滚轮一格一次",
                consumed && wheel == wheelBeforeClick + 1 && !ReferenceEquals(main.CurrentFile, before),
                $"consumed={consumed} wheel={wheelBeforeClick}->{wheel} file={before?.Name}->{main.CurrentFile?.Name}");
        }
        finally
        {
            root.Photo.WheelCommand = previousWheel;
        }
    }

    /// <summary>
    /// INPUT-03：带修饰键的滚轮先查用户绑定（默认 Ctrl+滚轮上 = 放大比例），命中后不再落到精确滚动平移。
    /// 用触控板来源的精确事件制造回归：若修饰键判定晚于精确/离散分流，这里只会平移而不缩放。
    /// </summary>
    private static async Task CheckModifierWheelAsync()
    {
        var root = _root!;
        await SelectFirstFileAsync();
        root.Photo.FitToView();
        await WaitAsync(() => root.Photo.IsFit, "回到适应态", 10000);
        await Task.Delay(350);

        var viewport = root.Photo.Viewport;
        double scale = viewport.Scale, panX = viewport.PanX, panY = viewport.PanY;
        int resolved = 0;
        var previousResolve = root.Photo.ResolveWheelCommand;
        root.Photo.ResolveWheelCommand = (up, metaState) =>
        {
            resolved++;
            return previousResolve?.Invoke(up, metaState);
        };
        int wheel = 0;
        var previousWheel = root.Photo.WheelCommand;
        root.Photo.WheelCommand = (up, metaState) =>
        {
            bool handled = previousWheel?.Invoke(up, metaState) ?? false;
            if (handled) wheel++;
            return handled;
        };
        try
        {
            // 触控板精确事件 + Ctrl（Android AXIS_VSCROLL 正值为向上滚）：绑定命令优先于平移，连续锚点缩放。
            bool consumed = root.Photo.OnGenericMotionEvent(
                ScrollEvent(.6f, InputSourceType.Touchpad, 0, MetaKeyStates.CtrlOn));
            await Task.Delay(500);
            bool zoomed = viewport.Scale > scale + 1e-6;
            bool anchored = Math.Abs(viewport.PanX - panX) > .05 || Math.Abs(viewport.PanY - panY) > .05;
            Check("INPUT-03 Ctrl+精确滚动优先", consumed && resolved == 1 && wheel == 0 && zoomed && anchored,
                $"consumed={consumed} resolved={resolved} wheel={wheel} scale={scale:0.###}->{viewport.Scale:0.###} "
                + $"pan=({panX:0.#},{panY:0.#})->({viewport.PanX:0.#},{viewport.PanY:0.#})");
        }
        finally
        {
            root.Photo.ResolveWheelCommand = previousResolve;
            root.Photo.WheelCommand = previousWheel;
        }
    }

    /// <summary>
    /// INPUT-03/04/06：外接触控板精确滚动——适应态四向单次轻扫与惯性尾巴锁存、放大态只平移不翻页、
    /// Ctrl 精确滚动连续锚点缩放（含解绑 Ctrl+滚轮时的捏合兼容回退）。
    /// </summary>
    private static async Task CheckTrackpadPreciseScrollAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var directions = new List<int>();
        void OnSwipe(int direction) => directions.Add(direction);
        photo.SwipeRequested += OnSwipe;
        var previousResolve = photo.ResolveWheelCommand;
        try
        {
            await SelectFirstFileAsync();
            if (!photo.IsFit) photo.FitToView();
            await Task.Delay(320);

            // 适应态四向单次轻扫：横向左/右、纵向上/下各翻一次，方向与内容位移同号约定一致。
            var expected = new (string Label, float Vertical, float Horizontal, int Direction)[]
            {
                ("左滑", 0f, 4f, 1),
                ("右滑", 0f, -4f, -1),
                ("上滑", 4f, 0f, 1),
                ("下滑", -4f, 0f, -1),
            };
            var problems = new List<string>();
            foreach (var (label, vertical, horizontal, direction) in expected)
            {
                int before = directions.Count;
                bool consumed = photo.OnGenericMotionEvent(
                    ScrollEvent(vertical, InputSourceType.Touchpad, horizontal));
                await Task.Delay(320);
                bool firedOnce = directions.Count == before + 1 && directions[^1] == direction;
                if (!consumed || !firedOnce)
                    problems.Add($"{label}: consumed={consumed} count={directions.Count - before} last={(directions.Count > before ? directions[^1] : 0)}");
            }
            Check("INPUT-06 触控板适应态四向单次轻扫翻页", problems.Count == 0,
                problems.Count == 0 ? string.Join(',', directions) : string.Join("；", problems));

            // 惯性尾巴锁存：同一手势（首张右滑不换图，避免切图复位会话）后续同向事件不得再次翻页；
            // 空闲超过会话窗口后新手势可再次触发。
            await SelectFirstFileAsync();
            if (!photo.IsFit) photo.FitToView();
            await Task.Delay(320);
            int beforeTail = directions.Count;
            bool trigger = photo.OnGenericMotionEvent(
                ScrollEvent(0f, InputSourceType.Touchpad, horizontal: -4f));
            for (int index = 0; index < 3; index++)
                photo.OnGenericMotionEvent(ScrollEvent(0f, InputSourceType.Touchpad, horizontal: -4f));
            bool latched = directions.Count == beforeTail + 1 && directions[^1] == -1;
            await Task.Delay(320);
            bool nextGesture = photo.OnGenericMotionEvent(
                ScrollEvent(0f, InputSourceType.Touchpad, horizontal: -4f));
            bool reset = directions.Count == beforeTail + 2 && directions[^1] == -1;
            Check("INPUT-06 触控板惯性尾巴锁存不重复翻页", trigger && latched && nextGesture && reset,
                $"trigger={trigger} latched={latched} reset={reset} count={directions.Count - beforeTail}");

            // 放大态精确滚动只平移照片，不触发翻页。
            await SelectFirstFileAsync();
            photo.ZoomToPhysical(2);
            await WaitAsync(() => !photo.IsFit && Math.Abs(photo.PhysicalScale - 2) < .05, "放大到物理 200%", 10000);
            await Task.Delay(350);
            var viewport = photo.Viewport;
            double scale = viewport.Scale, panX = viewport.PanX, panY = viewport.PanY;
            int beforePan = directions.Count;
            bool pannedConsumed = photo.OnGenericMotionEvent(
                ScrollEvent(.4f, InputSourceType.Touchpad, horizontal: .4f));
            bool scaleKept = Math.Abs(viewport.Scale - scale) < 1e-6;
            bool moved = Math.Abs(viewport.PanX - panX) > .5 || Math.Abs(viewport.PanY - panY) > .5;
            Check("INPUT-04 放大态精确滚动只平移不翻页",
                pannedConsumed && scaleKept && moved && directions.Count == beforePan,
                $"consumed={pannedConsumed} scale={scale:0.###}->{viewport.Scale:0.###} "
                + $"pan=({panX:0.#},{panY:0.#})->({viewport.PanX:0.#},{viewport.PanY:0.#}) swipes={directions.Count - beforePan}");

            // Ctrl + 精确滚动（绑定 ZoomInScale）：连续锚点缩放，单次倍率远小于离散 1.25 档，并保持锚点处平移变化。
            photo.FitToView();
            await Task.Delay(120);
            double ctrlScale = viewport.Scale, ctrlPanX = viewport.PanX, ctrlPanY = viewport.PanY;
            int beforeCtrl = directions.Count;
            bool ctrlConsumed = photo.OnGenericMotionEvent(
                ScrollEvent(.1f, InputSourceType.Touchpad, 0, MetaKeyStates.CtrlOn));
            double ratio = viewport.Scale / Math.Max(1e-9, ctrlScale);
            bool continuous = ratio > 1.0001 && ratio < DesignTokens.ImageZoomStepIn - .01;
            bool anchorMoved = Math.Abs(viewport.PanX - ctrlPanX) > .01 || Math.Abs(viewport.PanY - ctrlPanY) > .01;
            Check("INPUT-03 Ctrl+精确滚动连续锚点缩放",
                ctrlConsumed && continuous && anchorMoved && directions.Count == beforeCtrl,
                $"consumed={ctrlConsumed} scale={ctrlScale:0.###}->{viewport.Scale:0.###} ratio={ratio:0.###} "
                + $"pan=({ctrlPanX:0.#},{ctrlPanY:0.#})->({viewport.PanX:0.#},{viewport.PanY:0.#}) swipes={directions.Count - beforeCtrl}");

            // 解绑 Ctrl+滚轮后，触控板捏合投递的带 Ctrl 精确滚动仍连续锚点缩放。
            photo.ResolveWheelCommand = static (_, _) => null;
            photo.FitToView();
            await Task.Delay(120);
            double fallbackScale = viewport.Scale;
            int beforeFallback = directions.Count;
            bool fallbackConsumed = photo.OnGenericMotionEvent(
                ScrollEvent(.1f, InputSourceType.Touchpad, 0, MetaKeyStates.CtrlOn));
            double fallbackRatio = viewport.Scale / Math.Max(1e-9, fallbackScale);
            Check("INPUT-03 Ctrl+精确滚动未绑定也连续缩放",
                fallbackConsumed && fallbackRatio > 1.0001 && fallbackRatio < DesignTokens.ImageZoomStepIn - .01
                && directions.Count == beforeFallback,
                $"consumed={fallbackConsumed} scale={fallbackScale:0.###}->{viewport.Scale:0.###} "
                + $"ratio={fallbackRatio:0.###} swipes={directions.Count - beforeFallback}");
        }
        finally
        {
            photo.ResolveWheelCommand = previousResolve;
            photo.SwipeRequested -= OnSwipe;
            photo.FitToView();
        }
    }

    /// <summary>INPUT-05：首下、系统重复与不可重复命令的设闸，全部经 Activity.DispatchKeyEvent 的真实按键事件。</summary>
    private static async Task CheckKeyRepeatAsync()
    {
        var main = _main!;
        var files = main.FileVM.ThumbnailList.FilteredFiles;
        if (files.Count < 3) throw new InvalidOperationException($"输入素材不足三张（{files.Count}）");
        await SelectFirstFileAsync();

        // 首下：Down + RepeatCount 0。
        bool consumedDown = DispatchHardwareKey(Keycode.DpadRight);
        await WaitAsync(() => ReferenceEquals(main.CurrentFile, files[1]), "首下翻页", 6000);
        Check("INPUT-05 首下派发",
            consumedDown && ReferenceEquals(main.CurrentFile, files[1]),
            $"consumed={consumedDown} file={main.CurrentFile?.Name} expect={files[1].Name} total={files.Count}");

        // 系统重复：Down + RepeatCount>0；可重复命令继续执行。
        bool consumedRepeat = DispatchHardwareKey(Keycode.DpadRight, repeat: 1);
        await WaitAsync(() => ReferenceEquals(main.CurrentFile, files[2]), "重复翻页", 6000);
        Check("INPUT-05 可重复命令执行",
            consumedRepeat && ReferenceEquals(main.CurrentFile, files[2]),
            $"consumed={consumedRepeat} file={main.CurrentFile?.Name} expect={files[2].Name} total={files.Count}");

        // 不可重复命令：重复事件被消费但不再执行，随后的首下才写入。
        var rated = main.CurrentFile!;
        await main.SetRatingAsync(rated, 0);
        await WaitAsync(() => rated.Rating == 0, "星级复位", 8000);
        bool consumedRepeatRating = DispatchHardwareKey(Keycode.Numpad3, repeat: 2);
        await Task.Delay(1200);
        int afterRepeat = rated.Rating;
        bool consumedKey = DispatchHardwareKey(Keycode.Numpad3);
        await WaitAsync(() => rated.Rating == 3, "评分键写入", 10000);
        Check("INPUT-05 不可重复命令设闸",
            consumedRepeatRating && afterRepeat == 0 && consumedKey && rated.Rating == 3,
            $"repeatedConsumed={consumedRepeatRating} rating 0->{afterRepeat}，首下后={rated.Rating} keyConsumed={consumedKey}");

        // KEYCODE_ACTION_MULTIPLE 是输入法的多字符提交，不得冒充长按/重复去执行命令。
        await SelectFirstFileAsync();
        var beforeMultiple = main.CurrentFile;
        Check("INPUT-05 Multiple 不冒充长按",
            !MultipleAdvancesFile(Keycode.DpadRight) && ReferenceEquals(main.CurrentFile, beforeMultiple),
            $"file={beforeMultiple?.Name}->{main.CurrentFile?.Name}");

        // 默认绑定把评分 1–5 挂在主行数字键（D1–D5）上；硬件键盘的主行数字键码是 Num0–Num9。
        var current = main.CurrentFile!;
        await main.SetRatingAsync(current, 0);
        await WaitAsync(() => current.Rating == 0, "星级复位", 8000);
        bool consumedDigit = DispatchHardwareKey(Keycode.Num3);
        await Task.Delay(1200);
        Check("INPUT-05 主行数字键映射",
            consumedDigit && current.Rating == 3,
            $"key=Num3(KEYCODE_3) consumed={consumedDigit} rating={current.Rating}（默认绑定为 D3）");
    }

    /// <summary>INPUT-05：Enter/Backspace/Delete 与小键盘运算符/回车的键位别名对齐共享枚举。</summary>
    private static Task CheckKeyAliasesAsync()
    {
        var mismatches = new List<string>();
        void Expect(Keycode code, GestureKey expected)
        {
            var actual = AndroidInputMapping.FromKeyEvent(code, 0)?.Key?.Key;
            if (actual != expected) mismatches.Add($"{code}→{actual?.ToString() ?? "null"}≠{expected}");
        }

        Expect(Keycode.Enter, GestureKey.Return);
        Expect(Keycode.NumpadEnter, GestureKey.Return);
        Expect(Keycode.Del, GestureKey.Back);
        Expect(Keycode.ForwardDel, GestureKey.Delete);
        Expect(Keycode.NumpadAdd, GestureKey.OemPlus);
        Expect(Keycode.NumpadSubtract, GestureKey.OemMinus);
        Expect(Keycode.NumpadDot, GestureKey.Decimal);
        Expect(Keycode.NumpadMultiply, GestureKey.Multiply);
        Expect(Keycode.NumpadDivide, GestureKey.Divide);
        Check("INPUT-05 键位别名", mismatches.Count == 0,
            mismatches.Count == 0
                ? "Enter/NumpadEnter→Return、Del→Back、ForwardDel→Delete、小键盘 + − . * / 全部对齐"
                : string.Join("，", mismatches));
        // 系统返回键不参与命令绑定，录制路径也就不会写出永远派发不到的死绑定。
        Check("INPUT-05 系统返回键不绑定", AndroidInputMapping.FromKeyEvent(Keycode.Back, 0) == null,
            $"KEYCODE_BACK→{AndroidInputMapping.FromKeyEvent(Keycode.Back, 0)?.ToDisplayString() ?? "null"}");
        return Task.CompletedTask;
    }

    /// <summary>TOOLBAR-11：虚拟节点按视觉顺序暴露名称、评分方向与命令入口。</summary>
    private static async Task CheckFocusOrderAsync()
    {
        var root = _root!;
        var main = _main!;
        await Task.Delay(200);
        await CheckRatingFeedbackAsync();
        if (root.Form != ScreenForm.Wide)
        {
            var nav = root.PhoneNavigation;
            var commandGroup = root.PhoneCommands;
            var rating = root.PhoneRating;
            var enabled = main.ControlVM.EnabledControls.ToList();
            var expectedIds = PhoneControlCommands.Resolve(
                enabled.Select(item => item.Command), main.Settings.ShowNavigationButtons);
            var segmentNames = enabled.Where(item => expectedIds.Contains(item.Command, StringComparer.Ordinal))
                .Select(ExpectedCommandName).ToList();
            bool slots = nav.Visibility == ViewStates.Visible
                && commandGroup.Visibility == (segmentNames.Count > 0 ? ViewStates.Visible : ViewStates.Gone)
                && rating.Visibility == (main.Settings.ShowRating ? ViewStates.Visible : ViewStates.Gone);
            bool names = nav.First.ContentDescription == "上一张" && nav.Second.ContentDescription == "下一张"
                && commandGroup.SegmentsForChecks.Count == segmentNames.Count
                && commandGroup.SegmentsForChecks.Select(button => button.ContentDescription ?? "")
                    .SequenceEqual(segmentNames);
            var ratingRects = new List<Rect>();
            for (int value = 1; value <= 5; value++) ratingRects.Add(rating.SlotRectPx(value));
            bool cluster = rating.Form == RatingControlForm.Compact
                && ratingRects.All(rect => rect.Width() > 0 && rect.Height() > 0
                    && rect.Left >= 0 && rect.Top >= 0 && rect.Right <= rating.Width && rect.Bottom <= rating.Height)
                && ratingRects.Select(rect => $"{rect.Left},{rect.Top}").Distinct().Count() == 5;
            bool noZero = main.CurrentFile?.HasRatingConflict == true || rating.SlotRectPx(0).Width() == 0;
            Check("TOOLBAR-11 手机槽位命令与紧凑星簇", slots && names && cluster && noZero,
                $"slots={slots} names={names} commandSegments={commandGroup.SegmentsForChecks.Count}/{segmentNames.Count} "
                + $"expected=[{string.Join(" | ", segmentNames)}] "
                + $"actual=[{string.Join(" | ", commandGroup.SegmentsForChecks.Select(button => button.ContentDescription))}] "
                + $"form={rating.Form} rects={string.Join("/", ratingRects.Select(r => $"{r.Left},{r.Top}"))} "
                + $"zero={rating.SlotRectPx(0)} conflict={main.CurrentFile?.HasRatingConflict}");

            // TOOLBAR-04：可选命令段是真实动作按钮，点按直接执行原命令。作用域内只勾选「缩放适应」，验证后恢复配置与视口。
            var hotkeys = main.Settings.Hotkeys;
            var savedDisplay = hotkeys.Select(item => item.IsDisplay).ToArray();
            bool savedNavigation = main.Settings.ShowNavigationButtons;
            bool savedFit = root.Photo.IsFit;
            try
            {
                main.Settings.ShowNavigationButtons = false;
                foreach (var item in hotkeys) item.IsDisplay = item.Command == "Fit";
                await WaitLayoutAsync(root);
                bool single = root.PhoneCommands.SegmentCount == 1
                    && root.PhoneCommands.SegmentsForChecks[0].ContentDescription is { } text
                    && text.StartsWith("缩放适应", StringComparison.Ordinal);
                if (single)
                {
                    root.PhoneCommands.SegmentsForChecks[0].PerformClick();
                    await Task.Delay(400);
                }
                Check("TOOLBAR-04 手机可选命令段点按执行原命令", single && root.Photo.IsFit != savedFit,
                    $"segments={root.PhoneCommands.SegmentCount} fit={savedFit}->{root.Photo.IsFit}");
            }
            finally
            {
                main.Settings.ShowNavigationButtons = savedNavigation;
                for (int index = 0; index < hotkeys.Count; index++)
                    hotkeys[index].IsDisplay = savedDisplay[index];
                await WaitLayoutAsync(root);
                if (root.Photo.IsFit != savedFit) root.Execute("Fit");
            }
            return;
        }
        var nodes = root.ControlBar.NodesForChecks();
        if (nodes.Count == 0)
        {
            Check("TOOLBAR-11 焦点顺序", false, "控制栏没有虚拟节点");
            return;
        }

        bool named = nodes.All(node => !string.IsNullOrWhiteSpace(node.Name));
        bool rectOk = nodes.All(node => node.Width > 0 && node.Height > 0);
        bool row = main.IsRowLayout;

        var ratingNodes = nodes.Where(node => node.Kind == nameof(ControlBarGroupKind.Rating)).ToList();
        // 行布局沿主轴（横）0→5，列布局反序 5→0；按视觉位置排序后再比名称。
        var ordered = row
            ? ratingNodes.OrderBy(node => node.Y).ThenBy(node => node.X).ToList()
            : ratingNodes.OrderBy(node => node.X).ThenBy(node => node.Y).ToList();
        var expected = row
            ? new[] { "无星级", "1星", "2星", "3星", "4星", "5星" }
            : new[] { "5星", "4星", "3星", "2星", "1星", "无星级" };
        bool ratingOrder = ordered.Count == expected.Length && ordered.Select(node => node.Name).SequenceEqual(expected);

        var commandNodes = nodes.Where(node => node.Kind == nameof(ControlBarGroupKind.Command)).ToList();
        var commands = root.ControlBar.Commands;
        // TOOLBAR-04：读屏名称必须是「名称（主 / 次）」。期望值按设计格式在本套件独立拼装，
        // 不复用共享格式化函数，共享实现写坏格式时这里照样失败。
        var expectedNames = main.ControlVM.EnabledControls.Select(ExpectedCommandName).ToList();
        bool commandsOk = commandNodes.Count == commands.Count
            && commandNodes.Select(node => node.Name).SequenceEqual(expectedNames);

        Check("TOOLBAR-11 焦点顺序", named && rectOk && ratingOrder && commandsOk,
            $"nodes={nodes.Count} named={named} rectPositive={rectOk} row={row} "
            + $"rating={string.Join("/", ordered.Select(node => node.Name))} "
            + $"commands={commandNodes.Count}/{commands.Count} "
            + $"names=[{string.Join(" | ", commandNodes.Select(node => node.Name))}] expected=[{string.Join(" | ", expectedNames)}]");

        // TOOLBAR-04 / TOOLBAR-10：命令是真实 Material 按钮，读屏名称与快照同源，且不设置长按浮层。
        var commandViews = root.ControlBar.CommandViewsForChecks;
        bool material = commandViews.Count == commands.Count
            && commandViews.Values.All(view => view is AndroidGlassButton && view.Focusable);
        bool noTooltip = true;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
#pragma warning disable CA1416
            noTooltip = commandViews.Values.All(view => string.IsNullOrEmpty(view.TooltipText));
#pragma warning restore CA1416
        }
        bool namesMatch = commandViews.Values.Select(view => (string?)view.ContentDescription ?? "").SequenceEqual(expectedNames);
        Check("TOOLBAR-04 命令为真实 Material 按钮且读屏名同源", material && noTooltip && namesMatch,
            $"views={commandViews.Count}/{commands.Count} material={material} tooltipFree={noTooltip} names={namesMatch} "
            + $"actual=[{string.Join(" | ", commandViews.Values.Select(view => view.ContentDescription))}]");

        // TOOLBAR-10：命令按钮的悬停/焦点由 Material 状态层承担（注入悬停事件读视图状态）。
        var hoverTarget = commandViews.Values.FirstOrDefault();
        if (hoverTarget != null)
        {
            long now = SystemClock.UptimeMillis();
            using (var enter = HoverEvent(MotionEventActions.HoverEnter,
                       hoverTarget.Width / 2f, hoverTarget.Height / 2f, now, InputSourceType.Mouse))
                hoverTarget.OnHoverEvent(enter);
            bool hovered = hoverTarget.Hovered;
            using (var exit = HoverEvent(MotionEventActions.HoverExit, 0, 0, now + 20, InputSourceType.Mouse))
                hoverTarget.OnHoverEvent(exit);
            bool exited = !hoverTarget.Hovered;
            bool focusable = hoverTarget.Focusable && hoverTarget.Clickable;
            Check("TOOLBAR-10 命令按钮悬停状态层", hovered && exited && focusable,
                $"hovered={hovered} exited={exited} focusable={focusable} cmd={hoverTarget.ContentDescription}");
        }
    }

    /// <summary>
    /// RATING-07 / TOOLBAR-10：展开态逐格悬停与按下在槽位内产生正圆反馈，点按仍按共享槽位映射写值；
    /// 胶囊外轮廓与槽位几何不随状态变化。
    /// </summary>
    private static async Task CheckRatingFeedbackAsync()
    {
        var activity = _activity!;
        double density = AndroidUiTheme.Density(activity);
        var rating = new AndroidRatingControl(activity) { Horizontal = true };
        try
        {
            int width = (int)Math.Round(RatingControlGeometry.ExpandedLength * density);
            int height = (int)Math.Round(RatingControlGeometry.Thickness * density);
            rating.Measure(global::Android.Views.View.MeasureSpec.MakeMeasureSpec(width, global::Android.Views.MeasureSpecMode.Exactly),
                global::Android.Views.View.MeasureSpec.MakeMeasureSpec(height, global::Android.Views.MeasureSpecMode.Exactly));
            rating.Layout(0, 0, width, height);
            rating.SetState(3, false, true);
            var hoverSlot = rating.SlotRectPx(2);
            long now = SystemClock.UptimeMillis();
            using (var hover = MotionEvent.Obtain(now, now, MotionEventActions.HoverMove,
                       hoverSlot.CenterX(), hoverSlot.CenterY(), 0))
                rating.OnHoverEvent(hover);
            bool hovered = rating.HoverSlotForChecks == 2;

            var pressSlot = rating.SlotRectPx(4);
            int? rated = null;
            rating.RateRequested += value => rated = value;
            using (var down = MotionEvent.Obtain(now, now, MotionEventActions.Down,
                       pressSlot.CenterX(), pressSlot.CenterY(), 0))
                rating.OnTouchEvent(down);
            bool pressed = rating.PressedSlotForChecks == 4;
            using (var up = MotionEvent.Obtain(now, now + 40, MotionEventActions.Up,
                       pressSlot.CenterX(), pressSlot.CenterY(), 0))
                rating.OnTouchEvent(up);
            bool cleared = rating.PressedSlotForChecks == -1;
            using (var exit = MotionEvent.Obtain(now, now + 60, MotionEventActions.HoverExit, 0, 0, 0))
                rating.OnHoverEvent(exit);
            bool exited = rating.HoverSlotForChecks == -1;
            // 正圆直径取槽位短边，不越出槽位；胶囊外轮廓仍是 44 厚；状态层与命令按钮同一色板。
            double circle = Math.Min(pressSlot.Width(), pressSlot.Height()) / density;
            var hoverCircle = rating.HoverCircleBoundsForChecks(2);
            var ripple = rating.SlotRippleForChecks(2);
            var stateLayer = AndroidX.Core.Content.ContextCompat.GetColorStateList(activity, Resource.Color.pv_glass_state_layer);
            var pressedLayer = stateLayer == null ? Color.Transparent
                : new(stateLayer.GetColorForState([global::Android.Resource.Attribute.StatePressed], Color.White));
            bool circleGeometry = Math.Abs(hoverCircle.Width() - Math.Min(hoverSlot.Width(), hoverSlot.Height())) <= 1
                && Math.Abs(hoverCircle.Height() - Math.Min(hoverSlot.Width(), hoverSlot.Height())) <= 1
                && Near(hoverCircle.CenterX(), hoverSlot.CenterX()) && Near(hoverCircle.CenterY(), hoverSlot.CenterY());
            bool rippleTheme = ripple != null && rating.HighlightColorForChecks == pressedLayer && rating.FillColorForChecks
                == ExpectedGlassButtonFill();
            Check("RATING-07 逐格悬停/按下正圆反馈", hovered && pressed && rated == 4 && cleared && exited
                    && Near(circle, RatingControlGeometry.Slot) && circleGeometry && rippleTheme
                    && Near(rating.Width / density, RatingControlGeometry.ExpandedLength)
                    && Near(rating.Height / density, RatingControlGeometry.Thickness),
                $"hover={rating.HoverSlotForChecks} pressed={pressed} rated={rated?.ToString() ?? "null"} "
                + $"circle={circle:0.#} geom={circleGeometry} stateLayer={pressedLayer}/{rating.HighlightColorForChecks} "
                + $"fill={rating.FillColorForChecks} view={rating.Width / density:0.#}x{rating.Height / density:0.#}");
        }
        finally
        {
            rating.Dispose();
        }

        await CaptureRatingHoverAsync();
    }

    /// <summary>
    /// 在真实控制栏星级上注入悬停并截取该控件区域，作为「原生主题涟漪在胶囊上可见」的目视证据。
    /// </summary>
    private static async Task CaptureRatingHoverAsync()
    {
        var root = _root!;
        if (root.Form != ScreenForm.Wide) return;
        var rating = root.ControlBar.RatingControl;
        if (rating.Visibility != ViewStates.Visible || rating.Width <= 0) return;
        var slot = rating.SlotRectPx(2);
        long now = SystemClock.UptimeMillis();
        using (var hover = HoverEvent(MotionEventActions.HoverMove, slot.CenterX(), slot.CenterY(), now, InputSourceType.Mouse))
            rating.OnHoverEvent(hover);
        await Task.Delay(400);
        try
        {
            using var full = Bitmap.CreateBitmap(root.Width, root.Height, Bitmap.Config.Argb8888!)!;
            using (var canvas = new Canvas(full)) root.Draw(canvas);
            var ratingLocation = new int[2];
            var rootLocation = new int[2];
            rating.GetLocationInWindow(ratingLocation);
            root.GetLocationInWindow(rootLocation);
            int left = Math.Max(0, ratingLocation[0] - rootLocation[0]);
            int top = Math.Max(0, ratingLocation[1] - rootLocation[1]);
            int width = Math.Min(rating.Width, full.Width - left);
            int height = Math.Min(rating.Height, full.Height - top);
            using var crop = Bitmap.CreateBitmap(full, left, top, width, height)!;
            var directory = IOPath.Combine(_activity!.FilesDir!.AbsolutePath, "PhotoViewer");
            Directory.CreateDirectory(directory);
            using var stream = File.Create(IOPath.Combine(directory,
                $"android-rating-hover-{AndroidAppCapabilities.EditionName}.png"));
            crop.Compress(Bitmap.CompressFormat.Png!, 100, stream);
        }
        catch (Exception exception)
        {
            Check("RATING-07 悬停截图", false, exception.GetType().Name + "：" + exception.Message);
        }
        using (var exit = HoverEvent(MotionEventActions.HoverExit, 0, 0, now + 500, InputSourceType.Mouse))
            rating.OnHoverEvent(exit);
    }

    /// <summary>TOOLBAR-04：命令读屏名称按设计格式在此独立拼装（空槽省略、主次相同只显示一次）。</summary>
    private static string ExpectedCommandName(SettingsViewModel.HotkeyItem hotkey)
    {
        var slots = new List<string>();
        if (hotkey.PrimaryHotkey != null) slots.Add(hotkey.PrimaryHotkeyText);
        if (hotkey.SecondaryHotkey != null && (slots.Count == 0 || slots[0] != hotkey.SecondaryHotkeyText))
            slots.Add(hotkey.SecondaryHotkeyText);
        return slots.Count == 0 ? hotkey.Name : $"{hotkey.Name}（{string.Join(" / ", slots)}）";
    }

    /// <summary>TOOLBAR-11：硬件键盘按键经共享命令表驱动主图 Fit 与翻页。</summary>
    private static async Task CheckKeyboardCommandsAsync()
    {
        var root = _root!;
        var main = _main!;
        _activity!.RequestedOrientation = global::Android.Content.PM.ScreenOrientation.Portrait;
        await WaitAsync(() => root.Height > root.Width, "键盘命令用例的竖屏布局", 10000);
        await Task.Delay(250);
        var files = main.FileVM.ThumbnailList.FilteredFiles;
        if (files.Count >= 2 && ReferenceEquals(main.CurrentFile, files[^1])) await SelectFirstFileAsync();

        bool beforeFit = root.Photo.IsFit;
        bool consumedFit = DispatchHardwareKey(Keycode.F);
        await WaitAsync(() => root.Photo.IsFit != beforeFit, "F 切换适应态", 6000);
        bool afterFit = root.Photo.IsFit;

        var beforeFile = main.CurrentFile;
        bool consumedNext = DispatchHardwareKey(Keycode.DpadRight);
        await WaitAsync(() => !ReferenceEquals(main.CurrentFile, beforeFile), "Right 下一张", 6000);
        Check("TOOLBAR-11 键盘触发命令",
            consumedFit && consumedNext && afterFit != beforeFit && !ReferenceEquals(main.CurrentFile, beforeFile),
            $"fit {beforeFit}->{afterFit} fitConsumed={consumedFit} "
            + $"file={beforeFile?.Name}->{main.CurrentFile?.Name} nextConsumed={consumedNext}");
    }

    /// <summary>构造真实按键事件并经 Activity 的键盘入口派发（与系统路径同一解码与派发代码）。</summary>
    /// <param name="key">原生键码。</param>
    /// <param name="repeat">系统重复次数；0 为首次按下。</param>
    /// <param name="action">按键动作。</param>
    /// <returns>是否被消费。</returns>
    private static bool DispatchHardwareKey(Keycode key, int repeat = 0, KeyEventActions action = KeyEventActions.Down)
    {
        long now = SystemClock.UptimeMillis();
        var e = new KeyEvent(now, now, action, key, repeat, MetaKeyStates.None);
        return _activity!.DispatchKeyEvent(e);
    }

    /// <summary>派发一次 <see cref="KeyEventActions.Multiple"/>，返回是否被当成命令执行（翻页）。</summary>
    /// <param name="key">原生键码。</param>
    /// <returns>派发后当前照片是否变化。</returns>
    private static bool MultipleAdvancesFile(Keycode key)
    {
        var main = _main!;
        var before = main.CurrentFile;
        DispatchHardwareKey(key, action: KeyEventActions.Multiple);
        return !ReferenceEquals(main.CurrentFile, before);
    }

    /// <summary>回到筛选列表首项（各步之间复位当前照片，避免上一步的翻页影响下一步结论）。</summary>
    private static async Task SelectFirstFileAsync()
    {
        var main = _main!;
        var session = _session!;
        var files = main.FileVM.ThumbnailList.FilteredFiles;
        if (files.Count == 0) throw new InvalidOperationException("筛选列表为空");
        if (!ReferenceEquals(main.CurrentFile, files[0])) main.FileVM.ThumbnailList.SelectImageCommand(files[0]);
        await WaitAsync(() => ReferenceEquals(main.CurrentFile, files[0]) && session.Image != null, "回到首张", 10000);
        await Task.Delay(150);
    }

    // ── 触摸语义（真实 MotionEvent 走产品入口）────────────────────────────────────

    /// <summary>手势素材文件名。</summary>
    private const string GesturePhotoName = "gesture-large.jpg";

    /// <summary>未收尾手势的按下时间（0 = 没有按着的手指），异常收尾据此补一条 Cancel。</summary>
    private static long _touchDownTime;

    /// <summary>系统径向触控容差（px）：与产品视图读同一份 <see cref="ViewConfiguration"/>，判定口径一致。</summary>
    private static int TouchSlopPx => Math.Max(1, ViewConfiguration.Get(_activity!)?.ScaledTouchSlop ?? 8);

    /// <summary>单个拖动采样点的位移（px）：远超系统径向容差，必然被判成拖动而不是点按。</summary>
    private static float DragStep() => Math.Max(24, TouchSlopPx * 2);

    /// <summary>系统长按 + 点按超时再加余量：静止按住这么久之后仍不得冒出长按/点按。</summary>
    private static int LongPressWaitMs =>
        (int)ViewConfiguration.LongPressTimeout + (int)ViewConfiguration.TapTimeout + 250;

    /// <summary>主图视图中心的触摸像素坐标（视图自身坐标系）。</summary>
    private static (float X, float Y) PhotoCenter()
    {
        var photo = _root!.Photo;
        return (photo.Width / 2f, photo.Height / 2f);
    }

    /// <summary>生成可放大到物理 100% 的手势素材；拖动检查另等待 Full 就绪。</summary>
    private static string EnsureGestureFolder()
    {
        var folder = IOPath.Combine(_activity!.FilesDir!.AbsolutePath, "pv-check-gestures");
        Directory.CreateDirectory(folder);
        var path = IOPath.Combine(folder, GesturePhotoName);
        if (!File.Exists(path) || new FileInfo(path).Length == 0) WriteCheckJpeg(path, 2600, 1800);
        return folder;
    }

    /// <summary>切到手势素材并等它上屏（各步骤独立起跑，前一步失败也能得到自己的结论）。</summary>
    private static async Task EnsureGesturePhotoAsync()
    {
        var main = _main!;
        var session = _session!;
        if (main.CurrentFile?.Name == GesturePhotoName && session.Image != null) return;
        await OpenFolderAndWaitAsync(EnsureGestureFolder());
        await WaitAsync(() => main.CurrentFile?.Name == GesturePhotoName && session.Image != null, "手势素材上屏");
        // EXIF/缩略图落定后再开始计数，避免它们的通知冒充手势引起的状态变化。
        await Task.Delay(800);
    }

    /// <summary>等到视口缩放稳定（动画结束），且放大态不再挂代理；返回稳定后的物理倍率。</summary>
    /// <param name="label">超时说明。</param>
    private static async Task<double> WaitStableViewportAsync(string label)
    {
        var photo = _root!.Photo;
        var session = _session!;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        double previous = double.NaN;
        while (DateTime.UtcNow < deadline)
        {
            double scale = photo.PhysicalScale;
            if (!double.IsNaN(previous) && Math.Abs(scale - previous) < 1e-3 && (photo.IsFit || !session.IsProxy))
            {
                // 收尾动画最后几个百分点也落在容差里：再等一帧以上，保证手势读到的是终点状态。
                await Task.Delay(250);
                return scale;
            }
            previous = scale;
            await Task.Delay(120);
        }
        throw new TimeoutException($"等待视口稳定超时：{label}"
            + $"（physical={photo.PhysicalScale:0.###} fit={photo.IsFit} proxy={session.IsProxy}）");
    }

    /// <summary>构造一条触摸事件：DownTime 由第一下给出（不拿当前时间冒充），源为触摸屏；调用方释放。</summary>
    private static MotionEvent PhotoTouch(long downTime, long eventTime, MotionEventActions action, float x, float y)
    {
        var e = MotionEvent.Obtain(downTime, eventTime, action, x, y, MetaKeyStates.None)!;
        e.SetSource(InputSourceType.Touchscreen);
        return e;
    }

    /// <summary>把一条单指触摸事件交给产品入口 <c>OnTouchEvent</c>；Down/Up 维护异常收尾用的按下时间。</summary>
    /// <param name="action">触摸动作。</param>
    /// <param name="downTime">本手势第一下的时间。</param>
    /// <param name="x">视图内横坐标（px）。</param>
    /// <param name="y">视图内纵坐标（px）。</param>
    /// <returns>是否被消费。</returns>
    private static bool SendPhotoTouch(MotionEventActions action, long downTime, float x, float y)
    {
        using var e = PhotoTouch(downTime, SystemClock.UptimeMillis(), action, x, y);
        if (action == MotionEventActions.Down) _touchDownTime = downTime;
        bool consumed = _root!.Photo.OnTouchEvent(e);
        if (action is MotionEventActions.Up or MotionEventActions.Cancel) _touchDownTime = 0;
        return consumed;
    }

    /// <summary>把一条多指触摸事件走同一产品入口（Source/Pressure/Size 由 <see cref="MultiTouchEvent"/> 构造）。</summary>
    /// <param name="action">触摸动作。</param>
    /// <param name="actionIndex">触发动作的指针下标。</param>
    /// <param name="downTime">本手势第一下的时间。</param>
    /// <param name="pointers">当前全部指针。</param>
    /// <returns>是否被消费。</returns>
    private static bool SendPhotoMultiTouch(MotionEventActions action, int actionIndex, long downTime,
        params (int Id, float X, float Y)[] pointers)
    {
        using var e = MultiTouchEvent(downTime, SystemClock.UptimeMillis(), action, actionIndex, pointers);
        if (action == MotionEventActions.Down) _touchDownTime = downTime;
        bool consumed = _root!.Photo.OnTouchEvent(e);
        if (action == MotionEventActions.Up) _touchDownTime = 0;
        return consumed;
    }

    /// <summary>
    /// 连事件时间一起给出的单指触摸：DownTime 与 EventTime 都取过去时刻，模拟主线程阻塞后积压的事件
    /// （<see cref="SendPhotoTouch"/> 的事件时间恒为当前时刻，造不出积压）。
    /// </summary>
    /// <param name="action">触摸动作。</param>
    /// <param name="downTime">本手势第一下的时间。</param>
    /// <param name="eventTime">事件发生时间。</param>
    /// <param name="x">视图内横坐标（px）。</param>
    /// <param name="y">视图内纵坐标（px）。</param>
    /// <returns>是否被消费。</returns>
    private static bool SendPhotoTouchAt(MotionEventActions action, long downTime, long eventTime, float x, float y)
    {
        using var e = PhotoTouch(downTime, eventTime, action, x, y);
        if (action == MotionEventActions.Down) _touchDownTime = downTime;
        bool consumed = _root!.Photo.OnTouchEvent(e);
        if (action is MotionEventActions.Up or MotionEventActions.Cancel) _touchDownTime = 0;
        return consumed;
    }

    /// <summary>异常收尾：仍按着的手指补一条 Cancel，下一步不继承按下状态。</summary>
    /// <param name="x">视图内横坐标（px）。</param>
    /// <param name="y">视图内纵坐标（px）。</param>
    private static void CancelActiveTouch(float x, float y)
    {
        long downTime = _touchDownTime;
        if (downTime == 0) return;
        SendPhotoTouch(MotionEventActions.Cancel, downTime, x, y);
    }

    /// <summary>
    /// 单指拖动一次并跨过系统长按超时：越容差后停住等到长按/点按超时，再继续拖到抬起。
    /// 返回拖动前后的视口平移差与事件是否都被消费。
    /// </summary>
    private static async Task<(double DeltaX, double DeltaY, bool Consumed)> DragAcrossLongPressAsync(
        float x, float y, float step)
    {
        var viewport = _root!.Photo.Viewport;
        double startX = viewport.PanX, startY = viewport.PanY;
        long downTime = SystemClock.UptimeMillis();
        bool consumed = SendPhotoTouch(MotionEventActions.Down, downTime, x, y);
        await Task.Delay(16);
        consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, x - step, y);
        consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, x - step * 2, y + step * .5f);
        await Task.Delay(LongPressWaitMs);
        consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, x - step * 3, y);
        consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, x - step * 4, y - step * .5f);
        consumed &= SendPhotoTouch(MotionEventActions.Up, downTime, x - step * 4, y - step * .5f);
        return (viewport.PanX - startX, viewport.PanY - startY, consumed);
    }

    /// <summary>
    /// 一组真实轻点两下（Down/Up + Down/Up）：两下间距落在系统双击窗口内且大于最小间隔，交给手势识别器自行判成双击，
    /// 不直接调 <c>DoubleTapAt</c>。返回第二下 Down 刚落地时的物理倍率——若同一下 Down 把刚起的动画取消，
    /// 这里已经在终点。
    /// </summary>
    private static async Task<(bool Consumed, double ImmediateScale)> DoubleTapAsync(float x, float y)
    {
        long first = SystemClock.UptimeMillis();
        bool consumed = SendPhotoTouch(MotionEventActions.Down, first, x, y);
        await Task.Delay(30);
        consumed &= SendPhotoTouch(MotionEventActions.Up, first, x, y);
        await Task.Delay(60);
        long second = SystemClock.UptimeMillis();
        consumed &= SendPhotoTouch(MotionEventActions.Down, second, x, y);
        double immediate = _root!.Photo.PhysicalScale;
        await Task.Delay(30);
        consumed &= SendPhotoTouch(MotionEventActions.Up, second, x, y);
        return (consumed, immediate);
    }

    /// <summary>放大到物理 200% 并把平移摆回中心，保证各方向都还有平移余量。</summary>
    private static async Task ZoomForGestureAsync(string label)
    {
        var photo = _root!.Photo;
        photo.ZoomToPhysical(2);
        await WaitStableViewportAsync(label);
        photo.CenterOnNormalizedPoint(.5, .5);
    }

    /// <summary>
    /// INPUT-03：放大态单指拖动跨过系统长按超时仍只平移——分析栏隐藏与显示两态各一次；
    /// 这一次手势里不得冒长按、点按、翻页，也不得让分析栏重算（<c>HostChanged</c> 恒零）。
    /// </summary>
    private static async Task CheckDragPastLongPressAsync()
    {
        var root = _root!;
        var main = _main!;
        var center = PhotoCenter();
        bool previousVisible = main.IsAnalysisViewVisible;
#if PHOTOVIEWER_DINO
        bool previousImmediate = main.Settings.AnalysisImmediateCompute;
#endif
        bool previousCv = main.Settings.AnalysisImmediateCvCompute;
        using var probe = new GestureProbe(root.Photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            // 即时推理默认关：拖动期间不让 DINO/CV 改写分析栏内容，把结论收在触摸语义上。
#if PHOTOVIEWER_DINO
            main.Settings.AnalysisImmediateCompute = false;
#endif
            main.Settings.AnalysisImmediateCvCompute = false;
            await Task.Delay(300);
            foreach (bool visible in new[] { false, true })
            {
                main.IsAnalysisViewVisible = visible;
                await Task.Delay(400);
                await ZoomForGestureAsync($"放大到物理 200%（分析栏{(visible ? "显示" : "隐藏")}）");
                probe.Reset();
                var (deltaX, deltaY, consumed) = await DragAcrossLongPressAsync(center.X, center.Y, DragStep());
                bool panned = Math.Abs(deltaX) > 1 || Math.Abs(deltaY) > 1;
                bool quiet = probe.LongPress == 0 && probe.Tap == 0 && probe.Swipe == 0 && probe.HostChanged == 0;
                Check($"INPUT-03 拖动跨长按（分析栏{(visible ? "显示" : "隐藏")}）",
                    consumed && panned && quiet && !root.Photo.IsFit,
                    $"consumed={consumed} pan=({deltaX:0.#},{deltaY:0.#}) fit={root.Photo.IsFit} "
                    + $"physical={root.Photo.PhysicalScale:0.##} {probe.Describe}");
            }
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
            main.IsAnalysisViewVisible = previousVisible;
#if PHOTOVIEWER_DINO
            main.Settings.AnalysisImmediateCompute = previousImmediate;
#endif
            main.Settings.AnalysisImmediateCvCompute = previousCv;
        }
    }

    /// <summary>
    /// INPUT-07：一个 <see cref="MotionEvent"/> 里的历史批次先离开容差再回到起点——判定必须看历史采样，
    /// 否则手指"没动"就长按弹菜单。历史越界即把点击识别器取消，随后按住跨过长按超时也不得有长按/点按。
    /// </summary>
    private static async Task CheckHistoryBatchAsync()
    {
        var root = _root!;
        var center = PhotoCenter();
        using var probe = new GestureProbe(root.Photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            await ZoomForGestureAsync("放大到物理 200%");
            probe.Reset();
            var viewport = root.Photo.Viewport;
            double panX = viewport.PanX, panY = viewport.PanY;
            long downTime = SystemClock.UptimeMillis();
            SendPhotoTouch(MotionEventActions.Down, downTime, center.X, center.Y);
            await Task.Delay(30);
            int history;
            // 历史：离开容差 → 回到起点；当前采样仍在起点，位移判定只能靠历史才看得见。
            using (var move = PhotoTouch(downTime, SystemClock.UptimeMillis(), MotionEventActions.Move, center.X, center.Y))
            {
                long time = move.EventTime;
                move.AddBatch(time + 1, center.X - DragStep() * 3, center.Y, 1, 1, MetaKeyStates.None);
                move.AddBatch(time + 2, center.X, center.Y, 1, 1, MetaKeyStates.None);
                history = move.HistorySize;
                root.Photo.OnTouchEvent(move);
            }
            await Task.Delay(LongPressWaitMs);
            SendPhotoTouch(MotionEventActions.Up, downTime, center.X, center.Y);
            double movedX = viewport.PanX - panX, movedY = viewport.PanY - panY;
            Check("INPUT-07 历史批次越容差不弹菜单",
                history >= 2 && Math.Abs(movedX) < 1 && Math.Abs(movedY) < 1
                && probe.LongPress == 0 && probe.Tap == 0,
                $"history={history} pan=({movedX:0.#},{movedY:0.#}) {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// INPUT-07：双指按住不动、未达捏合阈值就等过长按超时也不得弹菜单（第二指落指即取消点击识别器）；
    /// 抬起一指后剩下的手指不得沿用被抬手指的坐标，首个单指移动只能平移这一小段（无指针跳变）。
    /// </summary>
    private static async Task CheckTwoFingerAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            await ZoomForGestureAsync("放大到物理 200%");
            probe.Reset();
            var viewport = photo.Viewport;
            double scale = viewport.Scale, density = photo.Density;
            // 两指相距足够远：真出现指针跳变会明显超过一小段平移。
            float gap = DragStep() * 6;
            long downTime = SystemClock.UptimeMillis();
            bool consumed = SendPhotoMultiTouch(MotionEventActions.Down, 0, downTime, (0, center.X, center.Y));
            consumed &= SendPhotoMultiTouch(MotionEventActions.PointerDown, 1, downTime,
                (0, center.X, center.Y), (1, center.X + gap, center.Y));
            await Task.Delay(LongPressWaitMs);
            int duringHold = probe.LongPress;
            bool scaleKept = Math.Abs(viewport.Scale - scale) < 1e-6;
            Check("INPUT-07 双指按住不弹菜单",
                consumed && duringHold == 0 && probe.LongPress == 0 && scaleKept,
                $"consumed={consumed} longPressDuringHold={duringHold} scale={scale:0.###}->{viewport.Scale:0.###} "
                + probe.Describe);

            double panX = viewport.PanX, panY = viewport.PanY;
            SendPhotoMultiTouch(MotionEventActions.PointerUp, 0, downTime,
                (0, center.X, center.Y), (1, center.X + gap, center.Y));
            await Task.Delay(30);
            float step = DragStep();
            SendPhotoMultiTouch(MotionEventActions.Move, 0, downTime, (1, center.X + gap + step, center.Y));
            SendPhotoMultiTouch(MotionEventActions.Up, 0, downTime, (1, center.X + gap + step, center.Y));
            double movedX = viewport.PanX - panX, movedY = viewport.PanY - panY;
            double expected = step / density;
            bool jumped = Math.Abs(movedX - expected) > 4 || Math.Abs(movedY) > 4;
            Check("INPUT-03 抬指后无指针跳变",
                !jumped && Math.Abs(movedX) > .5 && probe.Tap == 0 && probe.Swipe == 0,
                $"pan=({movedX:0.#},{movedY:0.#}) expected≈({expected:0.#},0) gap={gap:0}px {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// INPUT-07：Cancel 之后不再弹菜单；随后静止按住真长按恰好一次、菜单真的弹出，
    /// 长按期间不拖动、抬起不翻页也不点按（适应态看翻页、放大态看平移）。
    /// </summary>
    private static async Task CheckLongPressAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            if (!photo.IsFit)
            {
                photo.ToggleFit();
                await WaitStableViewportAsync("回到适应态");
            }
            probe.Reset();
            long downTime = SystemClock.UptimeMillis();
            SendPhotoTouch(MotionEventActions.Down, downTime, center.X, center.Y);
            SendPhotoTouch(MotionEventActions.Move, downTime, center.X - DragStep(), center.Y);
            SendPhotoTouch(MotionEventActions.Cancel, downTime, center.X - DragStep(), center.Y);
            await Task.Delay(LongPressWaitMs);
            Check("INPUT-07 Cancel 后不长按", probe.LongPress == 0 && probe.Tap == 0, probe.Describe);

            foreach (bool fit in new[] { true, false })
            {
                if (fit != photo.IsFit)
                {
                    photo.ToggleFit();
                    await WaitStableViewportAsync(fit ? "回到适应态" : "放大到物理 100%");
                }
                probe.Reset();
                var viewport = photo.Viewport;
                double panX = viewport.PanX, panY = viewport.PanY;
                downTime = SystemClock.UptimeMillis();
                SendPhotoTouch(MotionEventActions.Down, downTime, center.X, center.Y);
                await Task.Delay(LongPressWaitMs);
                int afterHold = probe.LongPress;
                bool menuShown = root.DismissPhotoMenu();
                // 长按之后继续拖再抬起：不得平移、不得翻页、不得点按。
                SendPhotoTouch(MotionEventActions.Move, downTime, center.X + DragStep() * 8, center.Y);
                SendPhotoTouch(MotionEventActions.Up, downTime, center.X + DragStep() * 8, center.Y);
                await Task.Delay(120);
                bool noPan = Math.Abs(viewport.PanX - panX) < .5 && Math.Abs(viewport.PanY - panY) < .5;
                Check($"INPUT-07 静止长按恰好一次（{(fit ? "适应" : "放大")}）",
                    afterHold == 1 && menuShown && probe.LongPress == 1 && probe.Tap == 0 && probe.Swipe == 0
                    && noPan && photo.IsFit == fit,
                    $"longPress={afterHold} menu={menuShown} fit={photo.IsFit} "
                    + $"pan=({viewport.PanX - panX:0.#},{viewport.PanY - panY:0.#}) {probe.Describe}");
            }
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// INPUT-07：Down 因主线程阻塞积压约 1s 才送达——平台按 DownTime 计时会让长按候选在事件刚落地就触发。
    /// 按住时长须从真正送达起算：候选先得到一次调度，随后递送积压的移动/抬起仍要作废它——零长按、零点按，拖动照常平移。
    /// </summary>
    private static async Task CheckBackloggedDownAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            await ZoomForGestureAsync("放大到物理 200%");
            probe.Reset();
            var viewport = photo.Viewport;
            double panX = viewport.PanX, panY = viewport.PanY;
            float step = DragStep();
            long downTime = SystemClock.UptimeMillis() - 1000;
            int candidatesBefore = photo.LongPressCandidatesForChecks;
            bool consumed = SendPhotoTouchAt(MotionEventActions.Down, downTime, downTime, center.X, center.Y);
            // 让平台的长按处理器先跑一次（候选在这一刻登记），再递送同一批已经积压的移动与抬起。
            await Task.Delay(150);
            bool candidateScheduled = photo.LongPressCandidatesForChecks > candidatesBefore;
            int afterCandidate = probe.LongPress;
            consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, center.X - step, center.Y);
            consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, center.X - step * 2, center.Y + step * .5f);
            consumed &= SendPhotoTouch(MotionEventActions.Up, downTime, center.X - step * 2, center.Y + step * .5f);
            await Task.Delay(LongPressWaitMs);
            double movedX = viewport.PanX - panX, movedY = viewport.PanY - panY;
            Check("INPUT-07 积压 Down 不长按",
                consumed && candidateScheduled && afterCandidate == 0 && probe.LongPress == 0
                && probe.Tap == 0 && probe.Swipe == 0 && !photo.IsFit
                && (Math.Abs(movedX) > 1 || Math.Abs(movedY) > 1),
                $"consumed={consumed} candidate={candidateScheduled} afterCandidate={afterCandidate} "
                + $"pan=({movedX:0.#},{movedY:0.#}) fit={photo.IsFit} {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// INPUT-07：Down 及时送达后真实阻塞主线程超过长按超时，恢复时先处理平台候选、再递送积压移动；
    /// 最终确认必须让积压移动先落地，不弹菜单，位移照常平移。
    /// </summary>
    private static async Task CheckBlockedQueueAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            await ZoomForGestureAsync("放大到物理 200%");
            probe.Reset();
            var viewport = photo.Viewport;
            double panX = viewport.PanX, panY = viewport.PanY;
            float step = DragStep();
            long downTime = SystemClock.UptimeMillis();
            int timeout = (int)ViewConfiguration.LongPressTimeout;
            int candidatesBefore = photo.LongPressCandidatesForChecks;
            bool consumed = SendPhotoTouchAt(MotionEventActions.Down, downTime, downTime, center.X, center.Y);
            bool backlogged = false;
            photo.PostDelayed(() =>
            {
                backlogged = true;
                consumed &= SendPhotoTouchAt(MotionEventActions.Move, downTime, downTime + 30, center.X - step * 2, center.Y);
                consumed &= SendPhotoTouchAt(MotionEventActions.Up, downTime, downTime + 60, center.X - step * 2, center.Y);
            }, timeout + 20);
            System.Threading.Thread.Sleep(timeout + 100);
            await Task.Delay(LongPressWaitMs);
            bool candidateScheduled = photo.LongPressCandidatesForChecks > candidatesBefore;
            double movedX = viewport.PanX - panX, movedY = viewport.PanY - panY;
            Check("INPUT-07 阻塞恢复后积压移动不误判",
                consumed && backlogged && candidateScheduled && probe.LongPress == 0 && probe.Tap == 0
                && !photo.IsFit && (Math.Abs(movedX) > 1 || Math.Abs(movedY) > 1),
                $"consumed={consumed} backlogged={backlogged} candidate={candidateScheduled} "
                + $"pan=({movedX:0.#},{movedY:0.#}) fit={photo.IsFit} {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// INPUT-07：积压 Down 的候选尚未确认就被新一轮 Down 取代——旧候选不得补发，
    /// 新手势静止按住仍然恰好一次菜单，抬起后也不再补一次。
    /// </summary>
    private static async Task CheckExpiredCandidateAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            if (!photo.IsFit)
            {
                photo.ToggleFit();
                await WaitStableViewportAsync("回到适应态");
            }
            probe.Reset();
            long staleDown = SystemClock.UptimeMillis() - 1000;
            SendPhotoTouchAt(MotionEventActions.Down, staleDown, staleDown, center.X, center.Y);
            // 平台候选已登记、确认时间还没到：此刻来一轮新的 Down，旧候选必须作废。
            await Task.Delay(150);
            int afterStale = probe.LongPress;
            long downTime = SystemClock.UptimeMillis();
            SendPhotoTouch(MotionEventActions.Down, downTime, center.X, center.Y);
            await Task.Delay(LongPressWaitMs);
            int afterHold = probe.LongPress;
            bool menuShown = root.DismissPhotoMenu();
            SendPhotoTouch(MotionEventActions.Up, downTime, center.X, center.Y);
            await Task.Delay(150);
            Check("INPUT-07 候选过期后长按一次",
                afterStale == 0 && afterHold == 1 && menuShown && probe.LongPress == 1 && probe.Tap == 0,
                $"staleCandidate={afterStale} hold={afterHold} menu={menuShown} {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// IMAGE-05：放大动画途中按下即接管——停在当前帧，不跳到动画终点；随后的拖动与等待都不被迟到的旧结束回调覆盖。
    /// </summary>
    private static async Task CheckAnimationTakeoverAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            if (!photo.IsFit)
            {
                photo.ToggleFit();
                await WaitStableViewportAsync("回到适应态");
            }
            probe.Reset();
            photo.ZoomToPhysical(2);
            // 等动画走到中段再按下：若取消把视口拉到旧终点，倍率会在同一帧跳到 2。
            bool midAnimation = false;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                double scale = photo.PhysicalScale;
                if (scale > 1 && scale < 1.95)
                {
                    midAnimation = true;
                    break;
                }
                if (scale >= 1.99) break;
                await Task.Delay(8);
            }
            float step = DragStep();
            long downTime = SystemClock.UptimeMillis();
            double beforeDown = photo.PhysicalScale;
            bool consumed = SendPhotoTouch(MotionEventActions.Down, downTime, center.X, center.Y);
            // 与 Down 同一个同步调用链里读：中间没有帧插进来，差距只可能来自取消时把视口拉到旧终点。
            double afterDown = photo.PhysicalScale;
            var viewport = photo.Viewport;
            double panX = viewport.PanX, panY = viewport.PanY;
            consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, center.X - step * 2, center.Y - step * .5f);
            consumed &= SendPhotoTouch(MotionEventActions.Move, downTime, center.X - step * 3, center.Y);
            // 旧动画的结束回调早该在 250ms 到达：等过去，看它有没有覆盖接管后的状态。
            await Task.Delay(400);
            double later = photo.PhysicalScale;
            double movedX = viewport.PanX - panX, movedY = viewport.PanY - panY;
            SendPhotoTouch(MotionEventActions.Up, downTime, center.X - step * 3, center.Y);
            await Task.Delay(150);
            bool stopped = Math.Abs(afterDown - beforeDown) < .02;
            bool keptLater = Math.Abs(later - afterDown) < .02;
            bool panned = Math.Abs(movedX) > 1 || Math.Abs(movedY) > 1;
            Check("IMAGE-05 动画中断停当前帧",
                midAnimation && consumed && stopped && keptLater && panned && !photo.IsFit
                && probe.LongPress == 0 && probe.Tap == 0,
                $"mid={midAnimation} scale={beforeDown:0.###}->{afterDown:0.###}->{later:0.###} "
                + $"pan=({movedX:0.#},{movedY:0.#}) fit={photo.IsFit} {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// IMAGE-05：放大态单指快速拖动抬手后应保留惯性减速且受边界钳制，新一次 Down 立即中止并停在当前帧。
    /// </summary>
    private static async Task CheckPanFlingInertiaAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        try
        {
            await EnsureGesturePhotoAsync();
            await ZoomForGestureAsync("放大到物理 200%");
            photo.CenterOnNormalizedPoint(.5, .5);
            var viewport = photo.Viewport;
            float step = Math.Max(DragStep() * 2, (float)(40 * photo.Density));
            long downTime = SystemClock.UptimeMillis();
            using (var down = PhotoTouch(downTime, downTime, MotionEventActions.Down, center.X, center.Y))
                photo.OnTouchEvent(down);
            using (var move1 = PhotoTouch(downTime, downTime + 12, MotionEventActions.Move, center.X - step, center.Y))
                photo.OnTouchEvent(move1);
            using (var move2 = PhotoTouch(downTime, downTime + 24, MotionEventActions.Move, center.X - step * 2, center.Y))
                photo.OnTouchEvent(move2);
            using (var up = PhotoTouch(downTime, downTime + 32, MotionEventActions.Up, center.X - step * 2.5f, center.Y))
                photo.OnTouchEvent(up);

            double atUp = viewport.PanX;
            bool startedFling = photo.IsFlinging;
            await Task.Delay(120);
            double afterCoast = viewport.PanX;
            bool coasted = startedFling && Math.Abs(afterCoast - atUp) > 5;
            var (minX, maxX, minY, maxY) = viewport.PanBounds;
            bool clamped = viewport.PanX >= minX - .5 && viewport.PanX <= maxX + .5
                && viewport.PanY >= minY - .5 && viewport.PanY <= maxY + .5;

            // 新触摸立即打断惯性并停在当前帧。
            long stopTime = SystemClock.UptimeMillis();
            using (var stopDown = PhotoTouch(stopTime, stopTime, MotionEventActions.Down, center.X, center.Y))
                photo.OnTouchEvent(stopDown);
            double atStop = viewport.PanX;
            bool stopped = !photo.IsFlinging;
            using (var stopUp = PhotoTouch(stopTime, stopTime + 10, MotionEventActions.Up, center.X, center.Y))
                photo.OnTouchEvent(stopUp);
            await Task.Delay(80);
            bool stayed = Math.Abs(viewport.PanX - atStop) < .5;

            Check("IMAGE-05 放大态拖动惯性与触摸打断",
                coasted && clamped && stopped && stayed,
                $"started={startedFling} atUp={atUp:0.#} afterCoast={afterCoast:0.#} clamped={clamped} stopped={stopped} stayed={stayed}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// INPUT-06：适应态单指轻扫同时支持横向与纵向，位移不足、斜向拖动与反向折返均不触发翻页。
    /// </summary>
    private static async Task CheckSwipeDirectionsAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var directions = new List<int>();
        void OnSwipe(int dir) => directions.Add(dir);
        photo.SwipeRequested += OnSwipe;
        try
        {
            await EnsureGesturePhotoAsync();
            if (!photo.IsFit)
            {
                photo.FitToView();
                await Task.Delay(80);
            }
            bool left = photo.ApplySwipe(-40, 2, -600, 0);
            bool right = photo.ApplySwipe(40, -2, 600, 0);
            bool up = photo.ApplySwipe(2, -40, 0, -600);
            bool down = photo.ApplySwipe(-2, 40, 0, 600);
            bool shortSwipe = photo.ApplySwipe(-20, 0, -500, 0);
            bool diagonal = photo.ApplySwipe(-30, 25, -400, 300);
            bool reversed = photo.ApplySwipe(-60, 0, 200, 0);
            Check("INPUT-06 横竖轻扫同时支持且过滤斜向与折返",
                left && right && up && down && !shortSwipe && !diagonal && !reversed
                && directions.SequenceEqual([1, -1, 1, -1]),
                $"left={left} right={right} up={up} down={down} short={shortSwipe} diag={diagonal} rev={reversed} dirs=[{string.Join(',', directions)}]");
        }
        finally
        {
            photo.SwipeRequested -= OnSwipe;
        }
    }

    /// <summary>
    /// INPUT-03：两组真实 Down/Up 组成的双击（不经 <c>DoubleTapAt</c>）在适应与物理 100% 间往返；
    /// 第二下 Down 刚落地时的缩放仍须在动画途中——同一下 Down 若把刚起的动画取消，会直接跳到终点。
    /// </summary>
    private static async Task CheckRealDoubleTapAsync()
    {
        var root = _root!;
        var photo = root.Photo;
        var center = PhotoCenter();
        using var probe = new GestureProbe(photo, root.AnalysisHostForChecks);
        try
        {
            await EnsureGesturePhotoAsync();
            if (!photo.IsFit)
            {
                photo.ToggleFit();
                await WaitStableViewportAsync("回到适应态");
            }
            probe.Reset();
            double fitScale = photo.PhysicalScale;
            var (consumed, immediate) = await DoubleTapAsync(center.X, center.Y);
            await Task.Delay(600);
            Check("INPUT-03 真实双击到 100%",
                consumed && !photo.IsFit && Math.Abs(photo.PhysicalScale - 1) < .05
                && Math.Abs(immediate - fitScale) < .05 && probe.Swipe == 0,
                $"consumed={consumed} fit={fitScale:0.##} immediate={immediate:0.##} "
                + $"now={photo.PhysicalScale:0.##} isFit={photo.IsFit} {probe.Describe}");

            // 双击窗口（300ms）过后再点第二组，避免被当成连续双击的延续。
            await Task.Delay(400);
            probe.Reset();
            (consumed, immediate) = await DoubleTapAsync(center.X, center.Y);
            await Task.Delay(600);
            Check("INPUT-03 真实双击回适应",
                consumed && photo.IsFit && Math.Abs(immediate - 1) < .05 && probe.Swipe == 0,
                $"consumed={consumed} immediate={immediate:0.##} isFit={photo.IsFit} "
                + $"physical={photo.PhysicalScale:0.##} {probe.Describe}");
        }
        finally
        {
            CancelActiveTouch(center.X, center.Y);
            root.DismissPhotoMenu();
        }
    }

    /// <summary>
    /// 主图手势与分析宿主通知的计数订阅器（验收用）：长按/点按/翻页回调与 <c>HostChanged</c> 各记次数，
    /// <see cref="Reset"/> 后重新起算，Dispose 即退订，异常路径也不会留下订阅。
    /// </summary>
    private sealed class GestureProbe : IDisposable
    {
        private readonly AndroidPhotoView _photo;
        private readonly AndroidAnalysisHost _host;
        private readonly Action<float, float> _longPress;
        private readonly Action<float, float> _tap;
        private readonly Action<int> _swipe;
        private readonly Action _hostChanged;

        /// <summary>订阅三条手势回调与宿主状态变化。</summary>
        /// <param name="photo">主图视图。</param>
        /// <param name="host">分析宿主。</param>
        public GestureProbe(AndroidPhotoView photo, AndroidAnalysisHost host)
        {
            _photo = photo;
            _host = host;
            _longPress = (_, _) => LongPress++;
            _tap = (_, _) => Tap++;
            _swipe = _ => Swipe++;
            _hostChanged = () => HostChanged++;
            photo.LongPressRequested += _longPress;
            photo.TapRequested += _tap;
            photo.SwipeRequested += _swipe;
            host.HostChanged += _hostChanged;
        }

        /// <summary>长按回调次数。</summary>
        public int LongPress { get; private set; }
        /// <summary>点按回调次数。</summary>
        public int Tap { get; private set; }
        /// <summary>翻页回调次数。</summary>
        public int Swipe { get; private set; }
        /// <summary>分析宿主状态变化次数。</summary>
        public int HostChanged { get; private set; }

        /// <summary>清零计数（每次手势前复位）。</summary>
        public void Reset()
        {
            LongPress = 0;
            Tap = 0;
            Swipe = 0;
            HostChanged = 0;
        }

        /// <summary>报告用的一行读数。</summary>
        public string Describe => $"longPress={LongPress} tap={Tap} swipe={Swipe} host={HostChanged}";

        /// <summary>退订全部回调。</summary>
        public void Dispose()
        {
            _photo.LongPressRequested -= _longPress;
            _photo.TapRequested -= _tap;
            _photo.SwipeRequested -= _swipe;
            _host.HostChanged -= _hostChanged;
        }
    }
}
