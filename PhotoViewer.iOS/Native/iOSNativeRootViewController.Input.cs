using CoreAnimation;
using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Design;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.iOS.Core;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.ViewModels.Settings;
using System.ComponentModel;
using ReactiveUI;
using UIKit;
using UniformTypeIdentifiers;
#if DEBUG || PHOTOVIEWER_BENCHMARK
using PhotoViewer.Benchmark;
#endif


namespace PhotoViewer.iOS.Native;

internal sealed partial class iOSNativeRootViewController : UIViewController
{
    /// <summary>
    /// 硬件键盘按下：HID usage → 共享手势 → 用户主/次绑定 → 共享命令表（与 Mac 同一张表）。
    /// 已按住的键再次到来视为系统按键重复，忽略之——重复由本类计时器统一驱动，避免双倍步进。
    /// </summary>
    /// <param name="presses">本次按下的按键集合。</param>
    /// <param name="evt">按键事件。</param>
    public override void PressesBegan(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        bool consumed = false;
        foreach (var press in presses)
        {
            if (press.Key is not { } key) continue;
            int usage = (int)key.KeyCode;
            if (usage == 41 && HandleEscapeKey())
            {
                consumed = true;
                continue;
            }
            if (_heldKeys.ContainsKey(usage))
            {
                // 系统按键重复：已消费过，重复节奏由本类计时器统一驱动。
                consumed = true;
                continue;
            }
            ulong modifiers = (ulong)key.ModifierFlags;
            if (!TryExecuteKey(usage, modifiers, out string? command)) continue;
            consumed = true;
            _heldKeys[usage] = modifiers;
            // INPUT-05：只有固定节奏有意义的命令（翻页/预设缩放）才进入按住重复。
            if (InputCommandMap.IsRepeatable(command)) StartKeyRepeat(usage, modifiers);
            else if (_repeatUsage == usage) StopKeyRepeat();
        }
        if (!consumed) base.PressesBegan(presses, evt);
    }

    /// <summary>
    /// Esc 收起星级弹窗（<see cref="PressesBegan"/> 与验收共用）：未打开时不处理，
    /// 打开时同时作废按住状态的重复目标。
    /// </summary>
    /// <returns>是否关闭了弹窗。</returns>
    internal bool HandleEscapeKey()
    {
        bool handled = false;
        if (_ratingPopup.IsOpen)
        {
            _ratingPopup.Close();
            handled = true;
        }
        if (_shakePopup is { IsOpen: true })
        {
            _shakePopup.Close();
            handled = true;
        }
        if (!handled) return false;
        ClearHeldKeys();
        return true;
    }

    /// <summary>硬件键盘抬起：停止该键的重复计时；未登记的按键交还系统。</summary>
    /// <param name="presses">本次抬起的按键集合。</param>
    /// <param name="evt">按键事件。</param>
    public override void PressesEnded(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        bool handled = false;
        foreach (var press in presses)
        {
            if (press.Key is not { } key) continue;
            int usage = (int)key.KeyCode;
            if (!_heldKeys.Remove(usage)) continue;
            if (_repeatUsage == usage) StopKeyRepeat();
            handled = true;
        }
        if (!handled) base.PressesEnded(presses, evt);
    }

    /// <summary>系统取消按键（来电、切后台）：清空按住状态，避免重复计时器空转。</summary>
    /// <param name="presses">被取消的按键集合。</param>
    /// <param name="evt">按键事件。</param>
    public override void PressesCancelled(NSSet<UIPress> presses, UIPressesEvent evt)
    {
        ClearHeldKeys();
        base.PressesCancelled(presses, evt);
    }

    /// <summary>
    /// 键盘派发入口（<see cref="PressesBegan"/> 与验收共用）：INPUT-01 守卫之后按共享映射查用户绑定，
    /// 只执行本壳已实现（且控制栏可见性同一口径）的命令。
    /// </summary>
    /// <param name="usage">HID usage。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    /// <returns>是否命中并执行了命令。</returns>
    internal bool TryExecuteKey(int usage, ulong modifierFlags) => TryExecuteKey(usage, modifierFlags, out _);

    /// <summary>
    /// 键盘派发入口（带命中的命令标识）：按住重复只对 <see cref="InputCommandMap.IsRepeatable"/> 的命令启动。
    /// </summary>
    /// <param name="usage">HID usage。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    /// <param name="command">命中的共享命令标识；未命中为 null。</param>
    /// <returns>是否命中并执行了命令。</returns>
    private bool TryExecuteKey(int usage, ulong modifierFlags, out string? command)
    {
        command = null;
        if (KeyboardInputBlocked) return false;
        var gesture = AppleInputMapping.FromHidUsage(usage, modifierFlags, _main.Settings);
        command = InputCommandMap.CommandForGesture(gesture, _main.Settings);
        if (!InputCommandMap.IsCommandKnown(command))
        {
            command = null;
            return false;
        }
        Execute(command!);
        return true;
    }

    /// <summary>
    /// INPUT-01：输入控件获焦、系统模态（设置页、文档选择器、上下文菜单提交页）展示期间，
    /// 或星级弹窗打开（主图与栏位命令隔离在背景）时，照片快捷键一律不派发。
    /// Esc 在 <see cref="PressesBegan"/> 里先于本守卫处理，因此弹窗仍可收起。
    /// </summary>
    internal bool KeyboardInputBlocked => PresentedViewController != null || _editingTextInputs.Count > 0
        || _ratingPopup is { IsOpen: true };

    /// <summary>OPEN-05：显式打开时主图回到适应态。</summary>
    private void OnFitToViewRequested() => _photo.FitToView();
    /// <summary>命令的读屏名称：取共享命令表名称与主/次绑定（与桌面悬停提示同一文案）。</summary>
    /// <param name="command">共享命令标识。</param>
    /// <returns>无障碍名称。</returns>
    private string CommandLabel(string command)
    {
        var hotkey = _main.Settings.Hotkeys.FirstOrDefault(item => string.Equals(item.Command, command, StringComparison.Ordinal));
        return hotkey == null
            ? command
            : CommandTooltipText.Format(hotkey.Name,
                hotkey.PrimaryHotkey == null ? null : hotkey.PrimaryHotkeyText,
                hotkey.SecondaryHotkey == null ? null : hotkey.SecondaryHotkeyText);
    }

    /// <summary>建立手机形态的操作控件：单圆筛选/更多、横屏合体、上下张、可选命令组、星级控件（同一玻璃容器内）与 EXIF 块。</summary>
    /// <param name="host">主屏舞台。</param>
    private void BuildPhoneControls(UIView host)
    {
        _phoneFilterGlass = new iOSGlassButtonGroup { SegmentLength = DesignTokens.ShellGlassButtonSize };
        _phoneFilter = _phoneFilterGlass.AddMenu(iOSSymbols.FilterEntry, Strings.Filter.TitleFilter, centersDismissalPreview: true);
        iOSFilterMenu.Attach(_phoneFilter, _main.FileVM.FilterBar);
        _phoneMore = iOSGlassButtons.RoundMenu(iOSSymbols.FilterMore, Strings.Filter.TitleMore);
        iOSMenuButton.Pair(_phoneFilter, _phoneMore);
        _phoneMore.Menu = BuildMoreMenu();

        _phoneFilterMore = new iOSGlassButtonGroup();
        _phoneFilterSegment = _phoneFilterMore.AddMenu(iOSSymbols.FilterEntry, Strings.Filter.TitleFilter);
        iOSFilterMenu.Attach(_phoneFilterSegment, _main.FileVM.FilterBar);
        _phoneMoreSegment = _phoneFilterMore.AddMenu(iOSSymbols.FilterMore, Strings.Filter.TitleMore);
        iOSMenuButton.Pair(_phoneFilterSegment, _phoneMoreSegment);
        _phoneMoreSegment.Menu = BuildMoreMenu();

        _phoneNavigation = new iOSGlassButtonGroup();
        _phoneNavigation.Add(AppleSymbolNames.ForCommand("Previous")!, CommandLabel("Previous"), () => Execute("Previous"));
        _phoneNavigation.Add(AppleSymbolNames.ForCommand("Next")!, CommandLabel("Next"), () => Execute("Next"));

        _phoneCommands = new iOSPhoneCommandGroup { SegmentLength = DesignTokens.ShellPhoneCommandSize };

        _phoneRating = new iOSRatingControl();
        _phoneExif = new iOSExifBlock(useBarMaterial: true, compact: true) { Tapped = ShowExifTools };

        // 全部玻璃控件放进同一个玻璃容器：同一取样区域渲染，按压放大时与相邻玻璃按系统液态效果融合。
        // EXIF 块是模糊材质，不进玻璃容器。
        _phoneGlass = new iOSGlassContainer(DesignTokens.ShellGlassContainerSpacing);
        foreach (var view in new UIView[] { _phoneFilterGlass, _phoneMore, _phoneFilterMore, _phoneNavigation, _phoneCommands, _phoneRating })
        {
            view.Hidden = true;
            _phoneGlass.ContentView.AddSubview(view);
        }
        _phoneExif.Hidden = true;
        host.AddSubview(_phoneGlass);
        host.AddSubview(_phoneExif);
        _phoneControlsBuilt = true;
        RefreshPhoneMenus();
        UpdatePhoneExif();
        UpdateCommandStates();
    }

    /// <summary>同步手机筛选入口的读屏值。</summary>
    private void RefreshPhoneMenus()
    {
        if (!_phoneControlsBuilt) return;
        var filter = _main.FileVM.FilterBar;
        iOSFilterMenu.Refresh(_phoneFilter, filter);
        iOSFilterMenu.Refresh(_phoneFilterSegment, filter);
    }

    /// <summary>把控制栏当前的 EXIF 显示项同步到手机形态的 EXIF 块（项数不变只改文本）。</summary>
    private void UpdatePhoneExif()
    {
        if (!_phoneControlsBuilt) return;
        _phoneExif.SetEntries(_main.ControlVM.EnabledExifItems);
    }

    /// <summary>更多菜单：每次弹出时现建主图菜单内容，勾选态为当时状态。</summary>
    /// <returns>只含一个延迟元素的菜单。</returns>
    private UIMenu BuildMoreMenu() => UIMenu.Create(new UIMenuElement[]
    {
        UIDeferredMenuElement.CreateUncached(completion => completion(PhotoMenuItems())),
    });

    /// <summary>TOOLBAR-12：宽形态与手机横竖屏命令图标共用同一启用态；无已显示图像时缩放倍率不参与判定。</summary>
    private void UpdateCommandStates()
    {
        var state = ToolbarCommandState.From(
            _session.Image == null ? null : _photo.PhysicalScale,
            _main.IsAnalysisViewVisible,
            _session.IsEnhanced);
        var accent = iOSColors.FromToken(DesignTokens.ColorToolbarCommandActiveForeground);
        if (_controlsBuilt) _controlBar.ApplyCommandState(state, accent);
        if (_phoneControlsBuilt) _phoneCommands.ApplyCommandState(state, accent);
    }

    /// <summary>手机形态生效命令：勾选顺序经共享 <c>PhoneControlCommands</c> 解析（跳过未勾选项，组合开关开启时跳过独立上下张，最多三项）。</summary>
    /// <returns>生效命令标识，顺序即排布顺序。</returns>
    private string[] ResolvePhoneCommands()
        => PhoneControlCommands.Resolve(
            _main.ControlVM.EnabledControls.Select(hotkey => hotkey.Command),
            _main.Settings.ShowNavigationButtons);

    /// <summary>同步手机可选命令组：按钮按命令复用，读屏名称含实际绑定，无照片时除打开文件外禁用。</summary>
    /// <param name="commands">生效命令标识。</param>
    private void SyncPhoneCommands(IReadOnlyList<string> commands)
    {
        if (!_phoneControlsBuilt) return;
        _phoneCommands.Sync(commands, CommandLabel,
            command => string.Equals(command, "Open", StringComparison.Ordinal) || _main.CurrentFile != null,
            Execute);
        // 新建或换回的命令按钮没有上一轮的前景色：按当前状态补一次（只改内容，不碰几何）。
        UpdateCommandStates();
    }
    /// <summary>执行共享命令。</summary>
    /// <param name="command">共享命令标识。</param>
    private void Execute(string command)
    {
        switch (command)
        {
            case "Open": _ = OpenFolderPickerAsync(); break;
            case "Previous": Move(-1); break;
            case "Next": Move(1); break;
            case "Exchange": if (_main.LastFile != null) _main.CurrentFile = _main.LastFile; break;
            case "Fit": _photo.ToggleFit(); break;
            case "ZoomInScale": _photo.ZoomBy(DesignTokens.ImageZoomStepIn); break;
            case "ZoomOutScale": _photo.ZoomBy(DesignTokens.ImageZoomStepOut); break;
            case "ZoomInPreset": ZoomPreset(1); break;
            case "ZoomOutPreset": ZoomPreset(-1); break;
            case "ToggleAnalysisView": _main.ToggleAnalysisView(); break;
            case "ToggleEnhance": _session.ToggleEnhanced(); break;
            default:
                if (iOSRatingCommands.TryParse(command, out int rating) && _main.CurrentFile != null)
                    _ = RateAsync(_main.CurrentFile, rating);
                break;
        }
    }

    /// <summary>在已筛选列表中翻页；选图后显式定位（[FILM-01] 上一张/下一张），列表端点不环绕。</summary>
    /// <param name="offset">±1 的方向偏移。</param>
    private void Move(int offset) => _main.FileVM.ThumbnailList.MoveCurrent(offset);

    /// <summary>按内置固定档位选择邻近倍率（IMAGE-04：端点或未命中时不动作）。</summary>
    /// <param name="direction">正数放大、负数缩小。</param>
    private void ZoomPreset(int direction)
    {
        double? target = ZoomPresets.Next(_photo.PhysicalScale, direction);
        if (target is double value) _photo.ZoomToPhysical(value);
    }
    /// <summary>
    /// 主图上下文菜单（长按 / 辅助点按）：每次弹出时现读共享状态，勾选态与栏位显隐/增强/相似聚类/EXIF 开关一致；
    /// 分享项按当前照片组动态决定直接触发或原生二级菜单。相似聚类只在宽形态 AI 版出现（紧随胶片栏），
    /// EXIF 开关只在手机形态出现（MENU-01）。
    /// </summary>
    /// <returns>菜单构建产物。</returns>
    internal iOSContextMenus.MenuResult BuildPhotoMenu() => iOSContextMenus.Photo(
        _main.IsThumbnailViewVisible, _main.IsControlViewVisible, _main.IsAnalysisViewVisible, _session.IsEnhanced,
        _main.CurrentFile != null,
        () => _ = OpenFolderPickerAsync(), _main.ToggleThumbnailView, _main.ToggleControlView, _main.ToggleAnalysisView,
        () => _session.ToggleEnhanced(), ShowTools, _main.OpenSettingWindow,
        exifVisible: _main.IsExifViewVisible,
        includeExif: _form != ScreenForm.Wide,
        toggleExif: _main.ToggleExifView,
        shareOptions: PhotoShareMenuCatalog.Build(_main.CurrentFile),
        shareAction: SharePhotoOption,
        includeSimilarity: iOSAppCapabilities.HasDino && _form == ScreenForm.Wide,
        similarityVisible: _main.FileVM.FilterBar.IsSimilarityPanelOpen,
        toggleSimilarity: () => _main.FileVM.FilterBar.IsSimilarityPanelOpen = !_main.FileVM.FilterBar.IsSimilarityPanelOpen);

    private CancellationTokenSource? _shareCts;

    private void SharePhotoOption(PhotoShareOption option)
    {
        var previous = _shareCts;
        _shareCts = null;
        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
        var cts = new CancellationTokenSource();
        _shareCts = cts;
        UIView? anchor = _form != ScreenForm.Wide
            ? (_phoneControlsBuilt && !_phoneMore.Hidden ? _phoneMore
                : _phoneControlsBuilt && !_phoneFilterMore.Hidden ? _phoneMoreSegment : _photoPane)
            : _filterBar.MoreButton;
        _ = iOSShareService.ShareAsync(this, anchor, option,
            ShowToast, cts.Token);
    }

    /// <summary>
    /// 打开/前置原生工具页（主图菜单入口）。
    /// 经共享 <c>OpenToolsWindow</c>：未展示时回到列表首页，已展示时保留当前页（TOOLS-01）。
    /// </summary>
    internal void ShowTools() => _main.OpenToolsWindow();

    /// <summary>
    /// 控制栏 EXIF 信息块入口（[TOOLBAR-06]）：无论工具页是否已展示都明确进入 EXIF 详情，
    /// 无可用 EXIF 时按 [TOOLS-02] 回退工具列表；与主图菜单共用同一个 <see cref="iOSNativeToolsPresenter"/> 实例。
    /// </summary>
    internal void ShowExifTools() => _main.OpenExifToolsWindow();

    /// <summary>适应态横向轻扫翻页：走共享命令表（上一张/下一张），由共享 Move 完成显式定位（[FILM-01]）。</summary>
    /// <param name="direction">-1 上一张、+1 下一张。</param>
    private void OnSwipeRequested(int direction) => Execute(direction < 0 ? "Previous" : "Next");

    /// <summary>
    /// 离散滚轮：按用户鼠标绑定执行命令（与 Mac 的非精确滚轮口径一致）；
    /// 无绑定时留在照片上不动作，触控板连续滚动仍由滚动视图平移。
    /// </summary>
    /// <param name="up">滚轮方向是否向上。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    private void OnWheelScrolled(bool up, ulong modifierFlags)
    {
        if (KeyboardInputBlocked) return;
        var gesture = AppleInputMapping.FromRaw(AppleInputMapping.ScrollWheel, 0, modifierFlags, 0, up ? 1 : -1, false, null, _main.Settings);
        string? command = InputCommandMap.CommandForGesture(gesture, _main.Settings);
        if (!InputCommandMap.IsCommandKnown(command)) return;
        Execute(command!);
    }

    /// <summary>
    /// 修饰键 + 精确滚动（INPUT-03/04）：按用户绑定执行——缩放命令输出连续倍率并锚定指针实时缩放，
    /// 其余命令按整格步长累积触发，避免触控板高频精确滚动逐帧连发。
    /// </summary>
    /// <param name="deltaY">纵向增量（点，向上为正）。</param>
    /// <param name="anchor">指针在主图视图坐标中的锚点（逻辑点）。</param>
    /// <param name="modifierFlags">原生修饰键掩码。</param>
    /// <returns>是否被修饰键绑定处理。</returns>
    private bool OnPreciseModifierWheel(double deltaY, CGPoint anchor, ulong modifierFlags)
    {
        if (KeyboardInputBlocked) return false;
        bool up = deltaY > 0;
        var gesture = AppleInputMapping.FromRaw(AppleInputMapping.ScrollWheel, 0, modifierFlags, 0, up ? 1 : -1, false, null, _main.Settings);
        string? command = InputCommandMap.CommandForGesture(gesture, _main.Settings);
        if (!InputCommandMap.IsCommandKnown(command)) return false;
        if (command is "ZoomInScale" or "ZoomOutScale")
        {
            _photo.ZoomByImmediate(ModifierWheelAccumulator.ContinuousZoomRatio(
                command == "ZoomInScale" ? Math.Abs(deltaY) : -Math.Abs(deltaY)), anchor);
            return true;
        }
        double now = CAAnimation.CurrentMediaTime();
        int steps = _modifierWheel.ConsumeSteps(command!, Math.Abs(deltaY), now, InputCommandMap.IsRepeatable(command));
        for (int index = 0; index < steps; index++) Execute(command!);
        return true;
    }

    /// <summary>订阅输入控件编辑通知，作为 INPUT-01 的"文本输入获焦"判据。</summary>
    private void SubscribeTextEditing()
    {
        var center = NSNotificationCenter.DefaultCenter;
        _textEditBeginField = center.AddObserver(UITextField.TextDidBeginEditingNotification,
            notification => { if (notification.Object is { } target) _editingTextInputs.Add(target); });
        _textEditBeginView = center.AddObserver(UITextView.TextDidBeginEditingNotification,
            notification => { if (notification.Object is { } target) _editingTextInputs.Add(target); });
        _textEditEndField = center.AddObserver(UITextField.TextDidEndEditingNotification,
            notification => OnTextEditingEnded(notification));
        _textEditEndView = center.AddObserver(UITextView.TextDidEndEditingNotification,
            notification => OnTextEditingEnded(notification));
    }

    /// <summary>文本输入结束：清焦点记录，并在没有模态展示时把键盘焦点还给主屏。</summary>
    /// <param name="notification">结束编辑通知。</param>
    private void OnTextEditingEnded(NSNotification notification)
    {
        if (notification.Object is { } target) _editingTextInputs.Remove(target);
        if (!KeyboardInputBlocked) BecomeFirstResponder();
    }

    /// <summary>按住键的首次延迟计时；到点后转入固定间隔的重复执行。</summary>
    /// <param name="usage">HID usage。</param>
    /// <param name="modifierFlags">按下时的修饰键掩码。</param>
    private void StartKeyRepeat(int usage, ulong modifierFlags)
    {
        StopKeyRepeat();
        _repeatUsage = usage;
        _repeatModifiers = modifierFlags;
        _repeatDelay = NSTimer.CreateScheduledTimer(KeyRepeatDelay, false, _ => StartRepeatTicks());
    }

    /// <summary>启动固定间隔重复：每次重新查共享绑定，设置变化或按键抬起即停。</summary>
    private void StartRepeatTicks()
    {
        _repeatDelay = null;
        if (_repeatUsage < 0) return;
        _repeatTimer = NSTimer.CreateScheduledTimer(KeyRepeatInterval, true, _ =>
        {
            if (_repeatUsage < 0 || !_heldKeys.ContainsKey(_repeatUsage) || KeyboardInputBlocked)
            {
                StopKeyRepeat();
                return;
            }
            // 绑定可能在按住期间被设置页改写：改到不可重复命令时立即停表。
            if (!TryExecuteKey(_repeatUsage, _repeatModifiers, out string? command) || !InputCommandMap.IsRepeatable(command))
                StopKeyRepeat();
        });
    }

    /// <summary>停止重复计时并清空重复目标。</summary>
    private void StopKeyRepeat()
    {
        _repeatDelay?.Invalidate();
        _repeatDelay?.Dispose();
        _repeatDelay = null;
        _repeatTimer?.Invalidate();
        _repeatTimer?.Dispose();
        _repeatTimer = null;
        _repeatUsage = -1;
    }

    /// <summary>清空按住状态与重复计时（系统取消按键、设置回写后绑定可能已变）。</summary>
    private void ClearHeldKeys()
    {
        _heldKeys.Clear();
        StopKeyRepeat();
    }
    /// <summary>原生文件夹选择器 → 共享文件源。</summary>
    internal Task OpenFolderPickerAsync() => _main.FolderVM.OpenFilePickerAsync(pickFolder: true);
    /// <summary>
    /// 拖入会话落地：逐项读取文件 URL（不可读项记录后跳过，属不可信外部输入），
    /// 再按一批交共享打开通道——与 openURL / scene 的多 context 同一条链路。
    /// </summary>
    /// <param name="session">系统拖入会话。</param>
    private async Task HandleDropSessionAsync(IUIDropSession session)
    {
        var urls = new List<NSUrl>();
        foreach (var item in session.Items)
        {
            try
            {
                if (await item.ItemProvider.LoadObjectAsync(new ObjCRuntime.Class(typeof(NSUrl))) is NSUrl url) urls.Add(url);
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "拖入项读取失败");
            }
        }
        await PublishDroppedUrlsAsync(urls);
    }

    /// <summary>
    /// 把拖入的原生 URL 按一批投递并等待处理完成（验收与 <see cref="HandleDropSessionAsync"/> 共用）。
    /// 一批只取首个可打开目标（OPEN-01），顺序即系统给出的顺序。
    /// </summary>
    /// <param name="urls">文件/文件夹 URL。</param>
    /// <returns>成功投递并处理完成时返回 true。</returns>
    internal Task<bool> PublishDroppedUrlsAsync(IReadOnlyList<NSUrl> urls)
        => _openBridge.PublishAndWaitAsync(urls, OpenRequestSource.DragDrop);

    /// <summary>拖放委托：只接受文件 URL，拖动中给"拷贝"指示，落地后交共享打开路径。</summary>
    private sealed class iOSDropDelegate(iOSNativeRootViewController owner) : UIDropInteractionDelegate
    {
        /// <summary>会话是否携带可读取的文件/文件夹 URL。</summary>
        /// <param name="interaction">拖放交互。</param>
        /// <param name="session">拖入会话。</param>
        /// <returns>可接收时为 true。</returns>
        public override bool CanHandleSession(UIDropInteraction interaction, IUIDropSession session)
            => session.Items.Length > 0 && session.Items.All(item =>
                item.ItemProvider.HasItemConformingTo(UTTypes.FileUrl.Identifier) ||
                item.ItemProvider.CanLoadObject(new ObjCRuntime.Class(typeof(NSUrl))));

        /// <summary>拖动经过主屏时显示拷贝指示，不接受时给禁止态。</summary>
        /// <param name="interaction">拖放交互。</param>
        /// <param name="session">拖入会话。</param>
        /// <returns>系统拖放提案。</returns>
        public override UIDropProposal SessionDidUpdate(UIDropInteraction interaction, IUIDropSession session)
            => new(CanHandleSession(interaction, session) ? UIDropOperation.Copy : UIDropOperation.Forbidden);

        /// <summary>松手落地：读取 URL 并发布到共享外部打开链路。</summary>
        /// <param name="interaction">拖放交互。</param>
        /// <param name="session">拖入会话。</param>
        public override void PerformDrop(UIDropInteraction interaction, IUIDropSession session) => _ = owner.HandleDropSessionAsync(session);
    }
}
