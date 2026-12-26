using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.SwitchMaterial;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Android.Native;

/// <summary>
/// Android 原生设置展示器：Material 3 半屏 <see cref="BottomSheetDialog"/>，四个分类与 iOS/Windows
/// 同口径（文件 / 布局/控制 / EXIF/星级 / AI）。编辑走共享 <see cref="NativeSettingsSession"/> 工作副本，
/// 关闭（关闭按钮、下滑、返回）统一回写一次。
/// </summary>
public sealed class AndroidNativeSettingsPresenter : INativeSettingsPresenter
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidNativeSettingsPresenter));

    private Activity _activity;
    private BottomSheetDialog? _dialog;
    private static AndroidSettingsSheetView? _current;
    private static BottomSheetDialog? _currentDialog;

    /// <summary>绑定宿主 Activity。</summary>
    /// <param name="activity">原生壳 Activity。</param>
    public AndroidNativeSettingsPresenter(Activity activity) => _activity = activity;

    /// <summary>Activity 重建后把设置展示器重新绑定到新宿主。</summary>
    /// <param name="activity">新的原生壳 Activity。</param>
    internal void Rebind(Activity activity) => _activity = activity;

    /// <summary>当前是否已有打开中的设置 sheet。</summary>
    public static bool IsOpen => _current != null;

    /// <summary>当前设置 sheet（验收读取页面与绑定控件状态）。</summary>
    internal static AndroidSettingsSheetView? CurrentSheet => _current;

    /// <summary>当前设置对话框（验收向真实窗口派发触摸并读取 sheet 行为）。</summary>
    internal static BottomSheetDialog? CurrentDialog => _currentDialog;

    /// <summary>返回键优先关闭设置 sheet；返回是否消费。</summary>
    /// <returns>设置页存在并已处理时 true。</returns>
    public static bool HandleBack()
    {
        var current = _current;
        if (current == null) return false;
        if (current.HandleBack()) return true;
        current.RequestDismiss();
        return true;
    }

    /// <summary>展示原生设置页；已展示时直接返回。</summary>
    /// <param name="settings">共享设置 ViewModel。</param>
    /// <returns>成功接管时 true。</returns>
    public bool TryPresent(SettingsViewModel settings)
    {
        if (_dialog?.IsShowing == true) return true;
        try
        {
            var session = new NativeSettingsSession(settings);
            var content = new AndroidSettingsSheetView(_activity, session, Dismiss);
            // 对话框窗口统一接收录制态键盘/滚轮/鼠标按键，避免控件抢走手势。
            var dialog = new SettingsBottomSheetDialog(_activity,
                Resource.Style.Theme_PhotoViewer_BottomSheet, content);
            var metrics = _activity.Resources?.DisplayMetrics;
            int screenHeight = metrics?.HeightPixels ?? 1920;
            dialog.SetContentView(content, new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, AndroidSheetPresentation.ContentHeight(screenHeight)));
            int applyStarted = 0;
            dialog.DismissEvent += async (_, _) =>
            {
                if (ReferenceEquals(_current, content)) _current = null;
                if (ReferenceEquals(_currentDialog, dialog)) _currentDialog = null;
                // 关闭按钮、下滑与返回可能重复触发 DismissEvent：只提交一次，并且等提交完成后再释放会话。
                if (Interlocked.Exchange(ref applyStarted, 1) != 0) return;
                try
                {
                    if (!await session.ApplyAsync())
                        Logger.LogWarning("[Native] 设置提交未成功，仓库不可写或写入失败 (settings={Settings})",
                            settings.GetType().Name);
                }
                catch (Exception exception)
                {
                    Logger.LogError(exception, "[Native] 设置提交失败 (hr={HResult})", exception.HResult);
                }
                finally
                {
                    session.Dispose();
                    // 解除外设监听，避免已关闭的 sheet 被静态事件保活。
                    content.Dispose();
                }
            };
            // SETTINGS-04：Show 之前配置初始收起的半屏位置，避免先按内容高度展开再闪回收起。
            AndroidSheetPresentation.ConfigureInitialCollapsed(content, screenHeight);
            dialog.Show();
            _dialog = dialog;
            _current = content;
            _currentDialog = dialog;
            Logger.LogInformation("[Native] 设置 BottomSheet 已打开 (screenHeight={ScreenHeight})", screenHeight);
            return true;
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "[Native] 设置 BottomSheet 打开失败 (hr={HResult})", exception.HResult);
            return false;
        }
    }

    /// <summary>关闭设置页（关闭按钮与返回共用）。</summary>
    private void Dismiss()
    {
        var dialog = _dialog;
        _dialog = null;
        dialog?.Dismiss();
    }
}

/// <summary>
/// 设置 BottomSheet 窗口：录制态下先接收键盘、滚轮与鼠标中/侧键，再交回系统，
/// 保证 INPUT-08 的“录制期间吞掉滚轮与中键”不依赖具体控件。
/// </summary>
internal sealed class SettingsBottomSheetDialog : BottomSheetDialog
{
    private readonly AndroidSettingsSheetView _sheet;

    internal SettingsBottomSheetDialog(Context context, int theme, AndroidSettingsSheetView sheet)
        : base(context, theme) => _sheet = sheet;

    /// <summary>录制态消费按键；否则按对话框默认路径分发。</summary>
    /// <param name="e">按键事件。</param>
    /// <returns>是否消费。</returns>
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e != null && _sheet.HandleRecordingKey(e)) return true;
        return base.DispatchKeyEvent(e!);
    }

    /// <summary>录制态吞掉鼠标左/右/中/侧键的触摸事件，避免误触下面的按钮。</summary>
    /// <param name="e">触摸事件。</param>
    /// <returns>是否消费。</returns>
    public override bool DispatchTouchEvent(MotionEvent? e)
    {
        if (e != null && _sheet.HandleRecordingMouseTouch(e)) return true;
        return base.DispatchTouchEvent(e!);
    }

    /// <summary>录制态消费滚轮与鼠标中/侧键；否则按对话框默认路径分发。</summary>
    /// <param name="e">通用运动事件。</param>
    /// <returns>是否消费。</returns>
    public override bool DispatchGenericMotionEvent(MotionEvent? e)
    {
        if (e != null)
        {
            if (e.ActionMasked == MotionEventActions.Scroll
                && _sheet.HandleRecordingWheel(e.GetAxisValue(Axis.Vscroll), (int)e.MetaState))
                return true;
            if (e.ActionMasked == MotionEventActions.ButtonPress
                && _sheet.HandleRecordingButton(e.ActionButton, (int)e.MetaState))
                return true;
        }
        return base.DispatchGenericMotionEvent(e!);
    }
}

/// <summary>
/// 设置 BottomSheet 的视图树：顶部把手 + 标题栏 + 可滚动内容；根页为四分类入口，子页在同一 sheet 内切换。
/// 所有控件颜色/圆角显式写出，不依赖 OEM 主题派生属性。
/// </summary>
internal sealed class AndroidSettingsSheetView : FrameLayout
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidSettingsSheetView));

    private readonly Activity _activity;
    private readonly NativeSettingsSession _session;
    private readonly Action _dismiss;
    private readonly LinearLayout _content;
    private readonly AndroidSheetScrollView _scroll;
    private readonly AndroidSheetViewport _viewport;
    private readonly TextView _title;
    private readonly TextView _back;
    private readonly LinearLayout _header;
    private readonly List<(TextView Label, Func<string> Text, Func<PerfInfoLevel>? Level)> _dynamicTexts = [];
    private readonly List<TextView> _fileInfoLabels = [];
    private bool _refreshingDynamicTexts;
    private string _page = "root";
    private bool _closed;
    private AndroidSettingsReorderList? _navigationList;
    private AndroidSettingsReorderList? _hotkeyList;
    private AndroidSettingsReorderList? _formatList;
    private AndroidSettingsReorderList? _exifList;
    private SettingsViewModel.HotkeyItem? _recordingItem;
    private bool _recordingPrimary;
    private View? _layoutSection;
    private View? _zoomIndicatorSection;
    private View? _navigationSection;
    private View? _commandSection;
    private View? _exifRatingSection;
    private View? _exifDisplaySection;

    /// <summary>当前工作设置副本（验收读取关闭回写后的值）。</summary>
    internal SettingsViewModel Settings => _session.WorkingSettings;
    /// <summary>当前页面标识（root/files/control/exif/ai）。</summary>
    internal string Page => _page;
    /// <summary>当前是否处于快捷键录制态。</summary>
    internal bool IsRecording => _recordingItem != null;
    /// <summary>键鼠录制控件是否可见（外设能力）。</summary>
    internal bool BindingControlsAvailable => AndroidInputDevices.HasBindingDevice;

    /// <summary>建立 sheet 视图树。</summary>
    /// <param name="activity">宿主 Activity。</param>
    /// <param name="session">设置工作副本会话。</param>
    /// <param name="dismiss">关闭回调。</param>
    public AndroidSettingsSheetView(Activity activity, NativeSettingsSession session, Action dismiss) : base(activity)
    {
        _activity = activity;
        _session = session;
        _dismiss = dismiss;
        double density = AndroidUiTheme.Density(activity);
        var background = new GradientDrawable();
        background.SetColor(AndroidUiTheme.SheetBackground);
        background.SetCornerRadii([24 * (float)density, 24 * (float)density, 24 * (float)density, 24 * (float)density, 0, 0, 0, 0]);
        Background = background;

        var root = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        AddView(root, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));

        var handle = new View(activity);
        var handleBackground = new GradientDrawable();
        handleBackground.SetColor(AndroidUiTheme.SheetHandle);
        handleBackground.SetCornerRadius(2 * (float)density);
        handle.Background = handleBackground;
        // 把手与标题栏是 sheet 的拖动关闭载体：消费按下，让 BottomSheetBehavior 走标准拦截路径；
        // 内容区由 AndroidSheetScrollView 隔断，两者互不影响。
        handle.Clickable = true;
        handle.ImportantForAccessibility = ImportantForAccessibility.No;
        var handleParams = new LinearLayout.LayoutParams((int)(36 * density), (int)(4 * density))
        {
            Gravity = GravityFlags.CenterHorizontal,
            TopMargin = (int)(8 * density),
            BottomMargin = (int)(4 * density),
        };
        root.AddView(handle, handleParams);

        var header = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding((int)(12 * density), 0, (int)(12 * density), 0);
        header.Clickable = true;
        header.ImportantForAccessibility = ImportantForAccessibility.No;
        _header = header;
        _back = IconButton(IconCatalog.NavigationBack, 22, () => { if (!GoBack()) Dismiss(); });
        _back.SetTextSize(global::Android.Util.ComplexUnitType.Dip, 26);
        _back.SetPadding((int)(8 * density), 0, (int)(8 * density), 0);
        _back.Visibility = ViewStates.Invisible;
        _title = Text(Strings.Settings.Title, 17, AndroidUiTheme.TextPrimary, bold: true);
        _title.Gravity = GravityFlags.Center;
        var close = IconButton(IconCatalog.NavigationClose, 18, Dismiss);
        header.AddView(_back, new LinearLayout.LayoutParams((int)(44 * density), (int)(48 * density)));
        header.AddView(_title, new LinearLayout.LayoutParams(0, (int)(48 * density), 1));
        header.AddView(close, new LinearLayout.LayoutParams((int)(44 * density), (int)(48 * density)));
        root.AddView(header, new LinearLayout.LayoutParams(LayoutParams.MatchParent, (int)(48 * density)));

        // SETTINGS-04：内容区手势只滚动内容，不能把 sheet 拖下或收起；拖动关闭只由把手/标题承担。
        var scroll = new AndroidSheetScrollView(activity);
        scroll.SetBackgroundColor(Color.Transparent);
        _scroll = scroll;
        _content = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        _content.SetPadding((int)(16 * density), (int)(4 * density), (int)(16 * density), (int)(24 * density));
        _content.Clickable = true;
        scroll.Clickable = true;
        scroll.AddView(_content, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));

        // INPUT-13：外设连接只增删录制控件，不重置工作副本、不关闭页面、不弹软键盘。
        AndroidInputDevices.Changed += OnInputDevicesChanged;
        // SETTINGS-06/12：内存读数与能力提示随周期探测更新，只刷提示行。
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        BuildPage("root");
        _viewport = AndroidSheetViewport.Create(this, root);
    }

    /// <summary>窗口挂载后开始同步内容可见高度。</summary>
    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        _viewport.Attach();
    }

    /// <summary>视图分离时解除绘制前回调。</summary>
    protected override void OnDetachedFromWindow()
    {
        _viewport.Detach();
        base.OnDetachedFromWindow();
    }

    /// <summary>返回上一页；已在根页时返回 false（由调用方关闭 sheet）。</summary>
    /// <returns>是否消费返回。</returns>
    internal bool HandleBack() => GoBack();

    /// <summary>请求关闭 sheet（返回键在根页时使用）。</summary>
    internal void RequestDismiss() => Dismiss();

    /// <summary>返回根页；已在根页时返回 false。</summary>
    private bool GoBack()
    {
        if (_page == "root") return false;
        BuildPage("root");
        return true;
    }

    /// <summary>关闭并避免重复关闭；提交由 Dialog 的 DismissEvent 统一 await 完成。</summary>
    private void Dismiss()
    {
        if (_closed) return;
        _closed = true;
        CancelRecording();
        _dismiss();
    }

    /// <summary>内存读数与能力提示随周期探测更新（SETTINGS-06）：只刷提示行，不重建页面结构、不动设置值。</summary>
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(SettingsViewModel.PerformanceBudgetInfo)
            or nameof(SettingsViewModel.BitmapCacheCountInfo)
            or nameof(SettingsViewModel.PerformanceBudgetInfoLevel)
            or nameof(SettingsViewModel.BitmapCacheCountInfoLevel))) return;
        // 其他页面没有提示行，不必排队刷新；回调可能来自探测线程，统一回 UI 线程刷新。
        if (_dynamicTexts.Count == 0) return;
        Post(() =>
        {
            if (!_closed) RefreshDynamicTexts();
        });
    }

    /// <summary>外设连接/断开：取消不再可用的录制，刷新控制页行，不触碰工作副本或草稿。</summary>
    private void OnInputDevicesChanged()
    {
        Post(() =>
        {
            if (_closed) return;
            if (!AndroidInputDevices.HasBindingDevice) CancelRecording();
            if (_page == "control") _hotkeyList?.NotifyAllRowsChanged();
        });
    }

    /// <summary>释放时解除外设与设置监听。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed = true;
            _recordingItem = null;
            _viewport.Detach();
            AndroidInputDevices.Changed -= OnInputDevicesChanged;
            Settings.PropertyChanged -= OnSettingsPropertyChanged;
        }
        base.Dispose(disposing);
    }

    /// <summary>重建页面内容。</summary>
    /// <param name="page">页面标识。</param>
    private void BuildPage(string page)
    {
        if (page != "control") CancelRecording();
        _page = page;
        _navigationList = null;
        _hotkeyList = null;
        _formatList = null;
        _exifList = null;
        _layoutSection = null;
        _zoomIndicatorSection = null;
        _navigationSection = null;
        _commandSection = null;
        _exifRatingSection = null;
        _exifDisplaySection = null;
        _content.RemoveAllViews();
        _dynamicTexts.Clear();
        _fileInfoLabels.Clear();
        _back.Visibility = page == "root" ? ViewStates.Invisible : ViewStates.Visible;
        _title.Text = page switch
        {
            "files" => Strings.Settings.CategoryFile,
            "control" => Strings.Settings.CategoryControl,
            "exif" => Strings.Settings.CategoryExif,
            "ai" => Strings.Settings.CategoryAi,
            _ => Strings.Settings.Title,
        };
        switch (page)
        {
            case "files": BuildFilePage(); break;
            case "control": BuildControlPage(); break;
            case "exif": BuildExifPage(); break;
            case "ai": BuildAiPage(); break;
            default: BuildRootPage(); break;
        }
    }

    /// <summary>根页：四个分类入口（与工具页同一分组列表导航外观，Tonal 圆形图标 + 分类标题，无副标题）。</summary>
    private void BuildRootPage()
    {
        Add(_content, Card(new List<View>
        {
            CategoryRow(Strings.Settings.CategoryFile, AndroidIcons.SettingsFile, AndroidUiTheme.CategoryBadgeBlue, "files"),
            CategoryRow(Strings.Settings.CategoryControl, AndroidIcons.SettingsControl, AndroidUiTheme.CategoryBadgeGray, "control"),
            CategoryRow(Strings.Settings.CategoryExif, AndroidIcons.SettingsExif, AndroidUiTheme.CategoryBadgeOrange, "exif"),
            CategoryRow(Strings.Settings.CategoryAi, AndroidIcons.SettingsAi, AndroidUiTheme.CategoryBadgePink, "ai"),
        }));
    }

    /// <summary>文件页：同名合并、文件格式勾选/排序、缓存与预加载。</summary>
    private void BuildFilePage()
    {
        Add(_content, Section(null, SwitchRow(Strings.Settings.FileSameNameTitle,
            Strings.Settings.FileSameNameSubtitle,
            () => Settings.SameNameAsOnePhoto, value => Settings.SameNameAsOnePhoto = value)));
        var formats = new AndroidSettingsReorderList(_activity,
            () => Settings.FileFormats.Count,
            index =>
            {
                var item = Settings.FileFormats[index];
                return new AndroidSettingsReorderList.SettingsReorderItem(
                    item.DisplayName, item.ExtensionsText,
                    () => item.IsEnabled, value => item.IsEnabled = value);
            },
            (from, to) => Settings.MoveFileFormat(from, to));
        _formatList = formats;
        Add(_content, SectionView(Strings.Settings.FileFormatsHeader, formats));
        var cacheRows = new List<View>
        {
            NavigationRow(Strings.Settings.FilePerformanceMode, null, CurrentPerformanceModeName(), ShowPerformanceModePicker),
        };
        // SETTINGS-06@android：缓存容量由实测预算自动推导，隐藏缓存内存上限与底部两行内存提示（模型字段保留）。
        if (Settings.ShowsCacheLimits)
        {
            cacheRows.Add(StepperRow(Strings.Settings.FileCacheMemory, null, () => Settings.BitmapCacheMaxMemoryGB,
                value => Settings.BitmapCacheMaxMemoryGB = value,
                SettingsDocumentCodec.MinimumCacheMemoryGB,
                () => SettingsDocumentCodec.MaximumCacheMemoryGB,
                1,
                value => Strings.Format.Gigabytes(value)));
        }
        Add(_content, Section(Strings.Settings.FileCacheGroup, cacheRows.ToArray()));
        if (Settings.ShowsCacheLimits)
        {
            var performance = InfoLabel(() => Settings.PerformanceBudgetInfo, () => Settings.PerformanceBudgetInfoLevel);
            var cache = InfoLabel(() => Settings.BitmapCacheCountInfo, () => Settings.BitmapCacheCountInfoLevel);
            _fileInfoLabels.Add(performance);
            _fileInfoLabels.Add(cache);
            Add(_content, performance);
            Add(_content, cache);
        }
        RefreshDynamicTexts();
    }

    /// <summary>性能模式选择对话框。</summary>
    private void ShowPerformanceModePicker()
    {
        var names = Settings.PerformanceModes.Select(item => item.DisplayName).ToArray();
        var values = Settings.PerformanceModes.Select(item => item.Value).ToArray();
        var builder = new AlertDialog.Builder(_activity);
        builder.SetTitle(Strings.Settings.FilePerformanceMode);
        builder.SetItems(names, (_, args) =>
        {
            int which = args.Which;
            if (which >= 0 && which < values.Length)
            {
                Settings.PerformanceMode = values[which];
                BuildPage("files");
            }
        });
        builder.SetNegativeButton(Strings.Dialog.Cancel, (_, _) => { });
        builder.Show();
    }

    private string CurrentPerformanceModeName()
        => SettingsViewModel.GetPerformanceModeDisplayName(Settings.PerformanceMode);

    /// <summary>
    /// 控制页：顶部两张独立无标题卡片依次放布局模式与缩放指示器（SETTINGS-08），后沿用唯一标题「控制栏功能」：标题下第一张卡片只放
    /// 「上一张/下一张」组合开关，紧接一张无标题卡片放完整可排序命令表（沿用标准分组间距）。
    /// 两者是各自独立的列表，组合开关不参与命令排序，也不显示拖拽把手。
    /// 手机形态不裁减命令表，只把已勾选但未进入可选命令组的勾号淡化并由读屏区分（SETTINGS-08）。
    /// </summary>
    private void BuildControlPage()
    {
        _layoutSection = Section(null,
            NavigationRow(Strings.Settings.LanguageTitle, null, CurrentLanguageName(), ShowLanguagePicker),
            NavigationRow(Strings.Settings.LayoutGroupTitle, CurrentLayoutModeDescription(), CurrentLayoutModeName(), ShowLayoutModePicker));
        Add(_content, _layoutSection);
        _zoomIndicatorSection = Section(null,
            SwitchRow(Strings.Settings.ControlZoomIndicator, null, () => Settings.ShowZoomIndicator,
                value => Settings.ShowZoomIndicator = value));
        Add(_content, _zoomIndicatorSection);
        // SETTINGS-08 / INPUT-13：快捷键编辑只在宽形态按外设能力显示；手机形态保留已持久化绑定但不提供编辑。
        bool phoneForm = AndroidScreenForm.IsPhoneForm(_activity, Settings.LayoutMode);
        // SETTINGS-17：组合开关独自一张卡片，沿用同一 Material 勾选行，无排序把手、不可拖动。
        var navigation = new AndroidSettingsReorderList(_activity,
            () => 1,
            _ => new AndroidSettingsReorderList.SettingsReorderItem(
                Strings.Toolbar.PreviousNext, null, () => Settings.ShowNavigationButtons,
                value =>
                {
                    Settings.ShowNavigationButtons = value;
                    RefreshControlRows();
                }, showHandle: false),
            (_, _) => { });
        _navigationList = navigation;
        _navigationSection = SectionView(Strings.Settings.ControlCommandsGroup, navigation);
        Add(_content, _navigationSection);
        // SETTINGS-08：完整命令表紧接同一标题下的第二张无标题卡片，排序只作用于命令行，不可能越过组合开关。
        var hotkeys = new AndroidSettingsReorderList(_activity,
            () => Settings.Hotkeys.Count,
            index =>
            {
                var item = Settings.Hotkeys[index];
                var captured = item;
                // SETTINGS-01 / INPUT-13：有键盘/鼠标/触控板时提供完整主/次绑定、录制与清空；
                // 仅直接触控时由行退回只读摘要，命令显隐与排序不变。
                return new AndroidSettingsReorderList.SettingsReorderItem(
                    item.Name, null,
                    () => item.IsDisplay,
                    value =>
                    {
                        item.IsDisplay = value;
                        RefreshControlRows();
                    },
                    hotkey: item,
                    recordingEnabled: () => !phoneForm && AndroidInputDevices.HasBindingDevice,
                    beginRecording: primary => BeginRecording(captured, primary),
                    clearBinding: primary => ClearBinding(captured, primary),
                    isRecording: primary => ReferenceEquals(_recordingItem, captured) && _recordingPrimary == primary,
                    inactiveCheck: () => IsIneffectivePhoneCommand(captured.Command));
            },
            (from, to) => Settings.MoveHotkey(from, to));
        _hotkeyList = hotkeys;
        _commandSection = SectionView(null, hotkeys);
        Add(_content, _commandSection);
    }

    /// <summary>
    /// SETTINGS-08：手机形态下已勾选但未进入可选命令组的命令（组合开关开启时的上一张/下一张与第四项起）；
    /// 只用于淡化勾号与读屏区分，不改勾选值，行、把手与勾选操作照常可用。
    /// </summary>
    /// <param name="command">共享命令标识。</param>
    /// <returns>当前形态下不生效返回 true。</returns>
    private bool IsIneffectivePhoneCommand(string command)
    {
        if (!AndroidScreenForm.IsPhoneForm(_activity, Settings.LayoutMode)) return false;
        var resolved = PhoneControlCommands.Resolve(
            Settings.Hotkeys.Where(item => item.IsDisplay).Select(item => item.Command),
            Settings.ShowNavigationButtons);
        return !resolved.Contains(command, StringComparer.Ordinal);
    }

    /// <summary>勾选、排序或组合开关变化后按新顺序重算手机形态的未生效勾号（宽形态无淡化态，不重绑）。</summary>
    private void RefreshControlRows()
    {
        if (!AndroidScreenForm.IsPhoneForm(_activity, Settings.LayoutMode)) return;
        _hotkeyList?.Post(() => _hotkeyList?.NotifyAllRowsChanged());
    }

    /// <summary>进入主/次绑定录制态；同一时间只有一行在录制。</summary>
    /// <param name="item">目标快捷键行。</param>
    /// <param name="primary">是否录制主绑定。</param>
    internal void BeginRecording(SettingsViewModel.HotkeyItem item, bool primary)
    {
        if (!AndroidInputDevices.HasBindingDevice) return;
        _recordingItem = item;
        _recordingPrimary = primary;
        _hotkeyList?.NotifyAllRowsChanged();
    }

    /// <summary>取消录制并保留原绑定。</summary>
    internal void CancelRecording()
    {
        if (_recordingItem == null) return;
        _recordingItem = null;
        _recordingPrimary = false;
        _hotkeyList?.NotifyAllRowsChanged();
    }

    /// <summary>清空主/次绑定并重新检测冲突。</summary>
    /// <param name="item">目标快捷键行。</param>
    /// <param name="primary">是否清空主绑定。</param>
    internal void ClearBinding(SettingsViewModel.HotkeyItem item, bool primary)
    {
        if (primary) item.PrimaryHotkey = null;
        else item.SecondaryHotkey = null;
        Settings.CheckHotkeyConflicts();
        if (ReferenceEquals(_recordingItem, item) && _recordingPrimary == primary) CancelRecording();
        else _hotkeyList?.NotifyAllRowsChanged();
    }

    /// <summary>
    /// 录制态键盘：Esc 与系统返回键取消并保留原绑定，Delete/Backspace 清空，其余完整手势写入槽位。
    /// 只有真实按下（<see cref="KeyEventActions.Down"/>）参与录制：抬起与输入法的多字符提交（Multiple）
    /// 只被吞掉，不写绑定；系统返回键不参与映射，取消语义保证它永远不会被录成无法派发的死绑定。
    /// </summary>
    /// <param name="e">按键事件。</param>
    /// <returns>录制态是否消费该事件。</returns>
    internal bool HandleRecordingKey(KeyEvent? e)
    {
        if (_recordingItem == null || e == null) return false;
        if (e.Action != KeyEventActions.Down) return true;
        if (e.KeyCode is Keycode.Escape or Keycode.Back)
        {
            CancelRecording();
            return true;
        }
        if (e.KeyCode is Keycode.Del or Keycode.ForwardDel)
        {
            AssignRecordedGesture(null);
            return true;
        }
        // 只按修饰键不产出手势，也不结束录制。
        if (e.KeyCode is Keycode.ShiftLeft or Keycode.ShiftRight or Keycode.CtrlLeft or Keycode.CtrlRight
            or Keycode.AltLeft or Keycode.AltRight or Keycode.MetaLeft or Keycode.MetaRight)
            return true;
        var gesture = AndroidInputMapping.FromKeyEvent(e.KeyCode, (int)e.MetaState);
        if (gesture != null) AssignRecordedGesture(gesture);
        return true;
    }

    /// <summary>录制态滚轮：上/下滚各成一档，带修饰键时一并记录。</summary>
    /// <param name="vertical">纵向滚动量，正数为向上。</param>
    /// <param name="metaState">原生修饰键状态。</param>
    /// <returns>录制态是否消费。</returns>
    internal bool HandleRecordingWheel(float vertical, int metaState)
    {
        if (_recordingItem == null || Math.Abs(vertical) < .01f) return false;
        var action = vertical > 0 ? MouseAction.WheelUp : MouseAction.WheelDown;
        AssignRecordedGesture(AppGesture.FromMouse(
            new MouseGestureEx(action, AndroidInputMapping.ModifiersOf(metaState))));
        return true;
    }

    /// <summary>录制态吞掉来自鼠标/触控板的触摸事件（含左右键），防止触发下层按钮。</summary>
    /// <param name="e">触摸事件。</param>
    /// <returns>是否消费。</returns>
    internal bool HandleRecordingMouseTouch(MotionEvent? e)
    {
        if (_recordingItem == null || e == null) return false;
        var source = e.Source;
        return (source & InputSourceType.Mouse) == InputSourceType.Mouse
            || (source & InputSourceType.Touchpad) == InputSourceType.Touchpad;
    }

    /// <summary>录制态鼠标按键：中键与侧键可录制，左右键不产生绑定。</summary>
    /// <param name="button">原生按键。</param>
    /// <param name="metaState">原生修饰键状态。</param>
    /// <returns>录制态是否消费。</returns>
    internal bool HandleRecordingButton(MotionEventButtonState button, int metaState)
    {
        if (_recordingItem == null) return false;
        MouseAction? action = button switch
        {
            MotionEventButtonState.Tertiary => MouseAction.MiddleClick,
            MotionEventButtonState.Back => MouseAction.XButton1Click,
            MotionEventButtonState.Forward => MouseAction.XButton2Click,
            _ => null,
        };
        if (action == null) return false;
        AssignRecordedGesture(AppGesture.FromMouse(
            new MouseGestureEx(action.Value, AndroidInputMapping.ModifiersOf(metaState))));
        return true;
    }

    /// <summary>把录制结果写入当前槽位、结束录制并刷新行内冲突。</summary>
    private void AssignRecordedGesture(AppGesture? gesture)
    {
        var item = _recordingItem;
        if (item == null) return;
        if (_recordingPrimary) item.PrimaryHotkey = gesture;
        else item.SecondaryHotkey = gesture;
        _recordingItem = null;
        _recordingPrimary = false;
        Settings.CheckHotkeyConflicts();
        _hotkeyList?.NotifyAllRowsChanged();
        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("[Native] 快捷键录制 (item={Item}, gesture={Gesture})",
                item.Name, gesture == null ? "已清空" : gesture.ToDisplayString(Settings.AppleMapping));
    }

    /// <summary>EXIF 页：星级与写回在前，EXIF 显示项勾选/排序在后。</summary>
    private void BuildExifPage()
    {
        var items = new AndroidSettingsReorderList(_activity,
            () => Settings.ExifDisplayItems.Count,
            index =>
            {
                var item = Settings.ExifDisplayItems[index];
                return new AndroidSettingsReorderList.SettingsReorderItem(
                    item.DisplayName, null,
                    () => item.IsEnabled, value => item.IsEnabled = value);
            },
            (from, to) => Settings.MoveExifDisplay(from, to));
        _exifList = items;
        _exifRatingSection = Section(null,
            SwitchRow(Strings.Settings.ExifShowRating, null, () => Settings.ShowRating, value => Settings.ShowRating = value),
            SwitchRow(Strings.Settings.ExifSafeRating, Strings.Settings.ExifSafeRatingSubtitle,
                () => Settings.SafeSetRating, value => Settings.SafeSetRating = value));
        Add(_content, _exifRatingSection);
        _exifDisplaySection = SectionView(Strings.Settings.ExifGroupTitle, items);
        Add(_content, _exifDisplaySection);
    }

    /// <summary>AI 页：按版本提供相似聚类参数及相互独立的 DINO/CV 即时计算开关。</summary>
    private void BuildAiPage()
    {
#if PHOTOVIEWER_DINO
        Add(_content, Section(null,
            StepperRow(Strings.Settings.AiThreshold, null, () => (int)Math.Round(Settings.SimilarityThreshold * 100),
                value => Settings.SimilarityThreshold = value / 100.0,
                (int)Math.Round(SettingsViewModel.SimilarityThresholdMin * 100),
                () => (int)Math.Round(SettingsViewModel.SimilarityThresholdMax * 100), 1, value => $"{value}%"),
            StepperRow(Strings.Settings.AiMaxResults, null, () => Settings.SimilarityMaxResults,
                value => Settings.SimilarityMaxResults = value,
                SettingsViewModel.SimilarityMaxResultsMin, () => SettingsViewModel.SimilarityMaxResultsMax,
                1, value => Strings.Format.PhotoCount(value))));
        Add(_content, Section(Strings.Settings.AiDiagnosisGroup,
            SwitchRow(Strings.Settings.AiImmediateDino, null, () => Settings.AnalysisImmediateCompute,
                value => Settings.AnalysisImmediateCompute = value),
            SwitchRow(Strings.Settings.AiImmediateCv, null, () => Settings.AnalysisImmediateCvCompute,
                value => Settings.AnalysisImmediateCvCompute = value)));
#else
        Add(_content, Section(null,
            SwitchRow(Strings.Settings.AiImmediateCv, null, () => Settings.AnalysisImmediateCvCompute,
                value => Settings.AnalysisImmediateCvCompute = value)));
#endif
    }

    private void ShowLanguagePicker()
    {
        var options = Settings.LanguageOptions;
        var names = options.Select(option => option.DisplayName).ToArray();
        var builder = new AlertDialog.Builder(_activity);
        builder.SetTitle(Strings.Settings.LanguageTitle);
        builder.SetItems(names, (_, args) =>
        {
            if (args.Which >= 0 && args.Which < options.Count)
            {
                Settings.Language = options[args.Which].Value;
                BuildPage("control");
            }
        });
        builder.SetNegativeButton(Strings.Dialog.Cancel, (_, _) => { });
        builder.Show();
    }

    private string CurrentLanguageName()
        => Settings.LanguageOptions.FirstOrDefault(option => option.Value == Settings.Language)?.DisplayName
            ?? Strings.Settings.LanguageSystem;

    /// <summary>布局模式选择对话框。</summary>
    private void ShowLayoutModePicker()
    {
        var modes = new List<string>();
        var values = new List<LayoutMode>();
        bool phoneDevice = AndroidScreenForm.IsPhoneDevice(_activity);
        foreach (var item in Settings.LayoutModes)
        {
            // SETTINGS-08：设备本身是手机时只有「手机」一项；保存值不改写，能力变化后直接生效。
            if (phoneDevice && item.Value != PhotoViewer.Core.Settings.LayoutMode.Phone) continue;
            modes.Add(item.DisplayName);
            values.Add(item.Value);
        }
        var builder = new AlertDialog.Builder(_activity);
        builder.SetTitle(Strings.Settings.LayoutGroupTitle);
        builder.SetItems(modes.ToArray(), (_, args) =>
        {
            int which = args.Which;
            if (which >= 0 && which < values.Count)
            {
                Settings.LayoutMode = values[which];
                BuildPage("control");
            }
        });
        builder.SetNegativeButton(Strings.Dialog.Cancel, (_, _) => { });
        builder.Show();
    }

    private string CurrentLayoutModeName()
    {
        if (AndroidScreenForm.IsPhoneDevice(_activity))
        {
            foreach (var item in Settings.LayoutModes)
                if (item.Value == PhotoViewer.Core.Settings.LayoutMode.Phone) return item.DisplayName;
        }
        foreach (var item in Settings.LayoutModes)
            if (item.Value == Settings.LayoutMode) return item.DisplayName;
        foreach (var item in Settings.LayoutModes)
            if (item.Value == PhotoViewer.Core.Settings.LayoutMode.Auto) return item.DisplayName;
        return Settings.LayoutMode.ToString();
    }

    private string CurrentLayoutModeDescription()
    {
        if (AndroidScreenForm.IsPhoneDevice(_activity))
        {
            foreach (var item in Settings.LayoutModes)
                if (item.Value == PhotoViewer.Core.Settings.LayoutMode.Phone) return item.Description;
        }
        foreach (var item in Settings.LayoutModes)
            if (item.Value == Settings.LayoutMode) return item.Description;
        foreach (var item in Settings.LayoutModes)
            if (item.Value == PhotoViewer.Core.Settings.LayoutMode.Auto) return item.Description;
        return string.Empty;
    }

    /// <summary>验收：切换设置子页。</summary>
    internal void ShowPageForChecks(string page) => BuildPage(page);

    /// <summary>验收：当前布局模式说明。</summary>
    internal string LayoutModeDescriptionForChecks() => CurrentLayoutModeDescription();

    /// <summary>验收：当前布局模式显示名（手机设备恒为「手机」）。</summary>
    internal string LayoutModeNameForChecks() => CurrentLayoutModeName();

    /// <summary>验收：控制页命令表（第二张无标题卡片）的可见行数。</summary>
    internal int OptionalCommandRowCountForChecks => _hotkeyList?.RowCount ?? 0;

    /// <summary>验收：控制页「控制栏功能」组合开关卡片的可见行数（固定 1 行）。</summary>
    internal int NavigationRowCountForChecks => _navigationList?.RowCount ?? 0;

    /// <summary>验收：「控制栏功能」组合开关卡片（标题与位置断言用）。</summary>
    internal View? NavigationSectionForChecks => _navigationSection;

    /// <summary>验收：第二张无标题命令表卡片（子视图与位置断言用）。</summary>
    internal View? CommandSectionForChecks => _commandSection;

    /// <summary>验收：「控制栏功能」卡片标题。</summary>
    internal string NavigationSectionTitleForChecks() => SectionTitleText(_navigationSection);

    /// <summary>验收：第二张卡片的标题文本（无标题模式应为空串）。</summary>
    internal string CommandSectionTitleForChecks() => SectionTitleText(_commandSection);

    /// <summary>验收：控制页布局分组的可见标题（分组不带标题时为空串）。</summary>
    internal string LayoutSectionTitleForChecks() => SectionTitleText(_layoutSection);

    /// <summary>验收：控制页顶部布局模式卡片（无小标题）。</summary>
    internal View? LayoutSectionForChecks => _layoutSection;

    /// <summary>验收：控制页独立缩放指示器卡片（无小标题）。</summary>
    internal View? ZoomIndicatorSectionForChecks => _zoomIndicatorSection;

    /// <summary>验收：缩放指示器分组的可见标题（应为空串）。</summary>
    internal string ZoomIndicatorSectionTitleForChecks() => SectionTitleText(_zoomIndicatorSection);

    /// <summary>验收：EXIF/星级页顶部星级区块（无小标题）。</summary>
    internal View? ExifRatingSectionForChecks => _exifRatingSection;

    /// <summary>验收：EXIF/星级页顶部星级区块标题（应为空串）。</summary>
    internal string ExifRatingSectionTitleForChecks() => SectionTitleText(_exifRatingSection);

    /// <summary>验收：EXIF/星级页「EXIF显示」分组。</summary>
    internal View? ExifDisplaySectionForChecks => _exifDisplaySection;

    /// <summary>分组标题文本：分组视图的第一个子视图是标题文本时取它，否则视为不带标题。</summary>
    /// <param name="section">分组视图。</param>
    /// <returns>标题文本或空串。</returns>
    private static string SectionTitleText(View? section)
        => section is LinearLayout stack && stack.ChildCount > 0 && stack.GetChildAt(0) is TextView text
            ? text.Text ?? string.Empty
            : string.Empty;

    /// <summary>验收：读取命令表指定行的真实视图状态（索引即工作副本命令顺序）。</summary>
    internal AndroidSettingsReorderList.RowSnapshot? HotkeyRowSnapshotForChecks(int index)
        => _hotkeyList?.SnapshotForChecks(index);

    /// <summary>验收：命令行的布局快照（行高、勾选对齐、图标语义；索引即工作副本命令顺序）。</summary>
    internal AndroidSettingsReorderList.RowLayoutSnapshot? HotkeyRowLayoutForChecks(int index)
        => _hotkeyList?.LayoutForChecks(index);

    /// <summary>验收：按新工作副本重绑定控制页各行（勾选/排序/组合开关的实时刷新路径）。</summary>
    internal void RefreshControlRowsForChecks() => RefreshControlRows();

    /// <summary>验收：点按组合开关行的真实勾选框，走与用户相同的工作副本写回与可选列表刷新路径。</summary>
    internal bool ToggleNavigationCheckForChecks()
        => _navigationList?.ToggleCheckForChecks(0) ?? false;

    /// <summary>验收：上一张/下一张组合开关行的布局快照（独立卡片，第 0 行）。</summary>
    internal AndroidSettingsReorderList.RowLayoutSnapshot? NavigationRowLayoutForChecks()
        => _navigationList?.LayoutForChecks(0);

    /// <summary>验收：上一张/下一张组合开关行的快照。</summary>
    internal AndroidSettingsReorderList.RowSnapshot? NavigationRowSnapshotForChecks()
        => _navigationList?.SnapshotForChecks(0);

    /// <summary>验收：支持的文件格式行的布局快照。</summary>
    internal AndroidSettingsReorderList.RowLayoutSnapshot? FormatRowLayoutForChecks(int index)
        => _formatList?.LayoutForChecks(index);

    /// <summary>验收：EXIF 显示行的布局快照。</summary>
    internal AndroidSettingsReorderList.RowLayoutSnapshot? ExifRowLayoutForChecks(int index)
        => _exifList?.LayoutForChecks(index);

    /// <summary>验收：半屏内容滚动宿主（手势断言用）。</summary>
    internal AndroidSheetScrollView ScrollHostForChecks => _scroll;

    /// <summary>验收：文件页内存/缓存提示行（多行显示与语义色断言用）。</summary>
    internal IReadOnlyList<TextView> FileInfoLabelsForChecks => _fileInfoLabels;

    /// <summary>验收：提示语义级别对应的文字颜色（常规次要 / 警示 / 错误）。</summary>
    /// <param name="level">语义级别。</param>
    /// <returns>文字颜色。</returns>
    internal static Color LevelColorForChecks(PerfInfoLevel level) => LevelColor(() => level);

    /// <summary>验收：顶部标题栏（拖动关闭断言用）。</summary>
    internal View HeaderForChecks => _header;

    /// <summary>验收：进入指定行主/次绑定录制。</summary>
    internal void BeginRecordingForChecks(int index, bool primary)
    {
        if (index >= 0 && index < Settings.Hotkeys.Count) BeginRecording(Settings.Hotkeys[index], primary);
    }

    /// <summary>验收：注入一次按键到录制态。</summary>
    internal bool FeedRecordingKeyForChecks(Keycode key, KeyEventActions action = KeyEventActions.Down)
        => HandleRecordingKey(new KeyEvent(action, key));

    /// <summary>验收：注入一次滚轮到录制态。</summary>
    internal bool FeedRecordingWheelForChecks(float vertical) => HandleRecordingWheel(vertical, 0);

    /// <summary>验收：注入一次鼠标按键到录制态。</summary>
    internal bool FeedRecordingButtonForChecks(MotionEventButtonState button) => HandleRecordingButton(button, 0);

    /// <summary>分类入口行（SETTINGS-02 / SETTINGS-03@android：Tonal 圆形底板图标 + 分类标题，不显示副标题）。</summary>
    private View CategoryRow(string title, string iconGlyph, (Color Background, Color Foreground) badgePalette, string page)
    {
        var row = Row();
        row.Clickable = true;
        var badge = AndroidUiTheme.CreateCategoryBadge(_activity, iconGlyph, badgePalette);
        var label = Text(title, 16, AndroidUiTheme.TextPrimary, bold: true);
        var chevron = IconText(IconCatalog.NavigationForward, 20, AndroidUiTheme.TextSecondary);
        chevron.Gravity = GravityFlags.Center;
        row.AddView(badge, AndroidUiTheme.CategoryBadgeLayoutParams(_activity));
        row.AddView(label, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));
        row.AddView(chevron, new LinearLayout.LayoutParams(ChevronWidth(), LayoutParams.WrapContent));
        row.Click += (_, _) => BuildPage(page);
        return row;
    }

    /// <summary>开关行。</summary>
    private View SwitchRow(string title, string? subtitle, Func<bool> getter, Action<bool> setter)
    {
        var row = Row();
        var column = TextColumn(title, subtitle);
        var toggle = new SwitchMaterial(_activity)
        {
            Checked = getter(),
        };
        toggle.CheckedChange += (_, args) => setter(args.IsChecked);
        row.AddView(column, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));
        row.AddView(toggle, new LinearLayout.LayoutParams(LayoutParams.WrapContent, LayoutParams.WrapContent));
        return row;
    }

    /// <summary>数值步进行（Material 风格 +/-，显式步长与范围）。</summary>
    private View StepperRow(string title, string? subtitle, Func<int> getter, Action<int> setter,
        int minimum, Func<int> maximum, int step, Func<int, string>? formatter = null)
    {
        var row = Row();
        var column = TextColumn(title, subtitle);
        int current = Math.Clamp(getter(), minimum, Math.Max(minimum, maximum()));
        var valueLabel = Text(formatter?.Invoke(current) ?? current.ToString(CultureInfo.InvariantCulture), 13,
            AndroidUiTheme.TextSecondary);
        valueLabel.Gravity = GravityFlags.Center;
        var minus = IconButton(IconCatalog.SettingsRemove, 18, () =>
        {
            int next = Math.Clamp(getter() - step, minimum, Math.Max(minimum, maximum()));
            setter(next);
            current = next;
            valueLabel.Text = formatter?.Invoke(next) ?? next.ToString(CultureInfo.InvariantCulture);
            RefreshDynamicTexts();
        });
        var plus = IconButton(IconCatalog.SettingsAdd, 18, () =>
        {
            int next = Math.Clamp(getter() + step, minimum, Math.Max(minimum, maximum()));
            setter(next);
            current = next;
            valueLabel.Text = formatter?.Invoke(next) ?? next.ToString(CultureInfo.InvariantCulture);
            RefreshDynamicTexts();
        });
        row.AddView(column, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));
        row.AddView(minus, new LinearLayout.LayoutParams(ButtonSize(), ButtonSize()));
        row.AddView(valueLabel, new LinearLayout.LayoutParams((int)AndroidUiTheme.Dp(_activity, 64), ButtonSize()));
        row.AddView(plus, new LinearLayout.LayoutParams(ButtonSize(), ButtonSize()));
        return row;
    }

    /// <summary>导航行（点击弹选择）。</summary>
    private View NavigationRow(string title, string? subtitle, string value, Action action)
    {
        var row = Row();
        row.Clickable = true;
        var column = TextColumn(title, subtitle);
        var current = Text(value, 13, AndroidUiTheme.TextSecondary);
        current.Gravity = GravityFlags.CenterVertical;
        var chevron = IconText(IconCatalog.NavigationForward, 20, AndroidUiTheme.TextSecondary);
        chevron.Gravity = GravityFlags.Center;
        row.AddView(column, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));
        row.AddView(current, new LinearLayout.LayoutParams(LayoutParams.WrapContent, ButtonSize()));
        row.AddView(chevron, new LinearLayout.LayoutParams(ChevronWidth(), ButtonSize()));
        row.Click += (_, _) => action();
        return row;
    }

    /// <summary>分区：可选标题 + 卡片。</summary>
    private View Section(string? title, params View[] rows) => SectionView(title, Card(rows));

    /// <summary>分区：标题 + 现成卡片（可排序表自带圆角卡片）。</summary>
    private View SectionView(string? title, View card)
    {
        var section = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        section.SetPadding(0, (int)AndroidUiTheme.Dp(_activity, 10), 0, 0);
        if (!string.IsNullOrWhiteSpace(title))
        {
            var header = Text(title, 13, AndroidUiTheme.TextSecondary, bold: true);
            header.SetPadding((int)AndroidUiTheme.Dp(_activity, 4), 0, 0, (int)AndroidUiTheme.Dp(_activity, 6));
            section.AddView(header);
        }
        section.AddView(card);
        return section;
    }

    /// <summary>把若干行装进圆角卡片，并在行间插入 1dp 分隔线。</summary>
    private LinearLayout Card(params View[] rows) => Card(new List<View>(rows));

    private LinearLayout Card(List<View> rows)
    {
        var card = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        var background = new GradientDrawable();
        background.SetColor(AndroidUiTheme.ControlFill);
        background.SetCornerRadius((float)AndroidUiTheme.Dp(_activity, 10));
        card.Background = background;
        card.ClipToOutline = true;
        for (int index = 0; index < rows.Count; index++)
        {
            if (index > 0)
            {
                var divider = new View(_activity);
                divider.SetBackgroundColor(AndroidUiTheme.Divider);
                card.AddView(divider, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 1));
            }
            card.AddView(rows[index], new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        }
        return card;
    }

    /// <summary>
    /// 动态文本（内存/缓存提示）包装：按内容换行显示，颜色取语义级别（SETTINGS-06 / SETTINGS-12）。
    /// </summary>
    /// <param name="text">文本取值。</param>
    /// <param name="level">语义级别取值；为空时按常规级。</param>
    private TextView InfoLabel(Func<string> text, Func<PerfInfoLevel>? level = null)
    {
        var label = Text(text(), 12, LevelColor(level));
        // 系统总内存/当前可用与超限原因可能一行放不下：按内容换行，不省略、不截断。
        label.SetSingleLine(false);
        label.SetPadding((int)AndroidUiTheme.Dp(_activity, 4), (int)AndroidUiTheme.Dp(_activity, 6), 0, 0);
        _dynamicTexts.Add((label, text, level));
        return label;
    }

    /// <summary>提示语义级别取色：常规用次要文字，警示与错误用语义色（状态同时由文本表达）。</summary>
    /// <param name="level">语义级别取值。</param>
    /// <returns>文字颜色。</returns>
    private static Color LevelColor(Func<PerfInfoLevel>? level) => (level?.Invoke() ?? PerfInfoLevel.Normal) switch
    {
        PerfInfoLevel.Warning => AndroidUiTheme.WarningText,
        PerfInfoLevel.Error => AndroidUiTheme.ErrorText,
        _ => AndroidUiTheme.TextSecondary,
    };

    /// <summary>刷新所有动态文本与其语义色（只改提示行，不触发页面重建）。</summary>
    private void RefreshDynamicTexts()
    {
        if (_refreshingDynamicTexts) return;
        _refreshingDynamicTexts = true;
        try
        {
            foreach (var item in _dynamicTexts)
            {
                item.Label.Text = item.Text();
                item.Label.SetTextColor(LevelColor(item.Level));
            }
        }
        finally
        {
            _refreshingDynamicTexts = false;
        }
    }

    /// <summary>
    /// 通用行容器：水平、内容左右 16dp / 12dp、上下 12dp，最小行高取标准行令牌（52dp）；
    /// 大字体或多行内容时按内容增高。
    /// </summary>
    private LinearLayout Row()
    {
        var row = new LinearLayout(_activity) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        int paddingLeft = (int)AndroidUiTheme.Dp(_activity, DesignTokens.SettingsAndroidCardPaddingX);
        int paddingRight = (int)AndroidUiTheme.Dp(_activity, DesignTokens.SettingsAndroidRowPaddingRight);
        int paddingY = (int)AndroidUiTheme.Dp(_activity, DesignTokens.SettingsAndroidRowPaddingY);
        int minimumHeight = (int)AndroidUiTheme.Dp(_activity, DesignTokens.SettingsAndroidRowMinHeight);
        row.SetPadding(paddingLeft, paddingY, paddingRight, paddingY);
        row.SetMinimumHeight(minimumHeight);
        return row;
    }

    /// <summary>标题/副标题竖列。</summary>
    private LinearLayout TextColumn(string title, string? subtitle)
    {
        var column = new LinearLayout(_activity) { Orientation = Orientation.Vertical };
        column.AddView(Text(title, 15, AndroidUiTheme.TextPrimary));
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = Text(subtitle, 12, AndroidUiTheme.TextSecondary);
            sub.SetPadding(0, (int)AndroidUiTheme.Dp(_activity, 2), 0, 0);
            column.AddView(sub);
        }
        return column;
    }

    /// <summary>普通文本。</summary>
    private TextView Text(string? value, double sizeSp, Color color, bool bold = false)
        => new TextView(_activity)
        {
            Text = value,
            TextSize = (float)sizeSp,
            Typeface = bold ? Typeface.Create(Typeface.Default, TypefaceStyle.Bold) : Typeface.Default,
        }.WithTextColor(color);

    private TextView IconText(string id, double sizeDp, Color color)
    {
        var text = Text(AndroidIcons.Glyph(id), sizeDp, color);
        text.SetTextSize(global::Android.Util.ComplexUnitType.Dip, (float)sizeDp);
        text.SetTypeface(AndroidUiTheme.IconTypeface(_activity), TypefaceStyle.Normal);
        return text;
    }

    private TextView IconButton(string id, double sizeDp, Action action)
    {
        var text = IconText(id, sizeDp, AndroidUiTheme.TextPrimary);
        text.Gravity = GravityFlags.Center;
        text.Clickable = true;
        text.Click += (_, _) => action();
        return text;
    }

    private int ButtonSize() => (int)AndroidUiTheme.Dp(_activity, 44);

    /// <summary>分类行/导航行行尾箭头的视觉容器宽度（SETTINGS-03：20dp，居中绘制）。</summary>
    private int ChevronWidth() => (int)AndroidUiTheme.Dp(_activity, DesignTokens.SettingsAndroidNavigationChevronWidth);

    private void Add(LinearLayout parent, View child)
    {
        var parameters = new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
        parameters.TopMargin = 0;
        parent.AddView(child, parameters);
    }

}

/// <summary>TextView 颜色设置的链式辅助。</summary>
internal static class AndroidTextViewExtensions
{
    /// <summary>设置文本颜色并返回自身。</summary>
    /// <param name="view">文本视图。</param>
    /// <param name="color">颜色。</param>
    /// <returns>同一个视图。</returns>
    internal static TextView WithTextColor(this TextView view, Color color)
    {
        view.SetTextColor(color);
        return view;
    }
}
