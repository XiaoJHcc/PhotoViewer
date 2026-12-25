using CoreGraphics;
using Foundation;
using PhotoViewer.Apple;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Settings;
using UIKit;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// 控制栏命令表行的主/次快捷键按钮组（与 Mac 的 <c>HotkeyRow</c> 同一行布局）：
/// 两个 108×28 的灰底按钮显示当前手势文本，空槽「未设置」，录制态「按下按键…」，
/// 冲突槽位橙色并在读屏值追加「冲突」。长按/辅助点按弹出「清空」菜单，不增加可见控件。
/// </summary>
internal sealed class iOSHotkeyBindingButtons : UIView
{
    /// <summary>单个按钮宽度（与 Mac 的录制按钮一致）。</summary>
    internal const double ButtonWidthValue = 108;

    /// <summary>按钮高度。</summary>
    internal const double ButtonHeightValue = 28;

    /// <summary>两个按钮之间的间距。</summary>
    internal const double ButtonSpacingValue = 8;

    /// <summary>并排两个绑定按钮的固定总宽度。</summary>
    internal const double TotalWidth = ButtonWidthValue * 2 + ButtonSpacingValue;

    private static nfloat ButtonWidth => (nfloat)ButtonWidthValue;
    private static nfloat ButtonHeight => (nfloat)ButtonHeightValue;
    private static nfloat ButtonSpacing => (nfloat)ButtonSpacingValue;

    private readonly SettingsViewModel.HotkeyItem _item;
    private readonly iOSHotkeyRecorder _recorder;
    private readonly UIButton _primary;
    private readonly UIButton _secondary;
    private readonly bool[] _tinted = new bool[2];

    /// <summary>建立主/次两个真实按钮并把「清空」挂成菜单。</summary>
    /// <param name="item">当前命令。</param>
    /// <param name="recorder">快捷键录制器。</param>
    /// <param name="beginRecording">点击按钮开始录制（命令、是否次槽位）。</param>
    internal iOSHotkeyBindingButtons(SettingsViewModel.HotkeyItem item, iOSHotkeyRecorder recorder,
        Action<SettingsViewModel.HotkeyItem, bool> beginRecording)
    {
        _item = item;
        _recorder = recorder;
        TranslatesAutoresizingMaskIntoConstraints = false;
        IsAccessibilityElement = false;

        _primary = CreateButton(false, beginRecording);
        _secondary = CreateButton(true, beginRecording);

        var stack = new UIStackView([_primary, _secondary])
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Alignment = UIStackViewAlignment.Center,
            Spacing = ButtonSpacing,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            WidthAnchor.ConstraintEqualTo(ButtonWidth * 2 + ButtonSpacing),
            HeightAnchor.ConstraintEqualTo(ButtonHeight),
            stack.TopAnchor.ConstraintEqualTo(TopAnchor),
            stack.LeadingAnchor.ConstraintEqualTo(LeadingAnchor),
            stack.TrailingAnchor.ConstraintEqualTo(TrailingAnchor),
            stack.BottomAnchor.ConstraintEqualTo(BottomAnchor),
            _primary.WidthAnchor.ConstraintEqualTo(ButtonWidth),
            _secondary.WidthAnchor.ConstraintEqualTo(ButtonWidth),
            _primary.HeightAnchor.ConstraintEqualTo(ButtonHeight),
            _secondary.HeightAnchor.ConstraintEqualTo(ButtonHeight),
        ]);
        Update();
    }

    /// <summary>主槽位按钮（验收读取）。</summary>
    internal UIButton PrimaryButton => _primary;

    /// <summary>次槽位按钮（验收读取）。</summary>
    internal UIButton SecondaryButton => _secondary;

    /// <summary>菜单「清空」的同一处理入口（验收触发与菜单动作共用）。</summary>
    internal Action<bool> ClearAction => Clear;

    /// <summary>指定槽位当前是否使用录制配色（验收读取）。</summary>
    internal bool IsTinted(bool secondary) => _tinted[secondary ? 1 : 0];

    /// <summary>按录制态与冲突状态刷新两个按钮的标题、配色与读屏值。</summary>
    internal void Update()
    {
        Apply(_primary, false);
        Apply(_secondary, true);
    }

    /// <summary>外设是否连接：纯触控时整组隐藏并移出无障碍树。</summary>
    /// <param name="external">是否存在键鼠/触控板。</param>
    internal void SetExternal(bool external)
    {
        Hidden = !external;
        AccessibilityElementsHidden = !external;
        _primary.IsAccessibilityElement = external;
        _secondary.IsAccessibilityElement = external;
    }

    private UIButton CreateButton(bool secondary, Action<SettingsViewModel.HotkeyItem, bool> beginRecording)
    {
        var button = new UIButton(UIButtonType.System)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
            AccessibilityLabel = secondary ? "次快捷键" : "主快捷键",
        };
        button.TouchUpInside += (_, _) => beginRecording(_item, secondary);
        return button;
    }

    private void Clear(bool secondary) => _recorder.Clear(_item, secondary);

    private void Apply(UIButton button, bool secondary)
    {
        var gesture = secondary ? _item.SecondaryHotkey : _item.PrimaryHotkey;
        bool conflict = gesture != null && (secondary ? _item.HasSecondaryConflict : _item.HasPrimaryConflict);
        bool recording = _recorder.IsRecordingSlot(_item, secondary);
        string title = recording ? Strings.Settings.HotkeyRecording : _recorder.Display(gesture);

        var configuration = recording
            ? UIButtonConfiguration.TintedButtonConfiguration
            : UIButtonConfiguration.GrayButtonConfiguration;
        configuration.ButtonSize = UIButtonConfigurationSize.Small;
        configuration.ContentInsets = new NSDirectionalEdgeInsets(2, 6, 2, 6);
        configuration.TitleLineBreakMode = UILineBreakMode.TailTruncation;
        var scaledFont = UIFontMetrics.DefaultMetrics.GetScaledFont(UIFont.SystemFontOfSize((nfloat)12.5)!);
        var attributes = new UIStringAttributes { Font = scaledFont };
        if (conflict) attributes.ForegroundColor = UIColor.SystemOrange;
        configuration.AttributedTitle = new NSAttributedString(title, attributes);
        if (conflict) configuration.BaseForegroundColor = UIColor.SystemOrange;
        button.Configuration = configuration;
        if (button.TitleLabel != null)
        {
            button.TitleLabel.AdjustsFontForContentSizeCategory = true;
        }

        // 仅在已有绑定时挂「清空」破坏性菜单；空槽不弹无意义的清空项。
        if (gesture != null)
        {
            var clear = UIAction.Create(Strings.Settings.HotkeyClear, UIImage.GetSystemImage("trash"), null, _ => Clear(secondary));
            clear.Attributes = UIMenuElementAttributes.Destructive;
            button.Menu = UIMenu.Create([(UIMenuElement)clear]);
        }
        else
        {
            button.Menu = null;
        }

        _tinted[secondary ? 1 : 0] = recording;
        button.AccessibilityValue = conflict ? title + Strings.Settings.HotkeyConflictSuffix : title;
    }
}

/// <summary>
/// 窄宽度下的控制栏命令行尾快捷键入口（SETTINGS-01@ios）：
/// 遵循 Apple HIG 次要行操作规范，使用省略号按钮与行勾选区分离；
/// 冲突时着橙色并在读屏值给出主/次绑定与冲突摘要，点击锚定弹出 <see cref="iOSHotkeyPopoverViewController"/>。
/// </summary>
internal sealed class iOSHotkeyCompactButton : UIButton
{
    internal const double ButtonSize = 36;

    private readonly SettingsViewModel.HotkeyItem _item;
    private readonly iOSHotkeyRecorder _recorder;

    internal bool HasConflict { get; private set; }

    internal iOSHotkeyCompactButton(
        SettingsViewModel.HotkeyItem item,
        iOSHotkeyRecorder recorder,
        Action<SettingsViewModel.HotkeyItem, UIButton> openPopover)
        : base(UIButtonType.System)
    {
        _item = item;
        _recorder = recorder;
        TranslatesAutoresizingMaskIntoConstraints = false;
        PointerInteractionEnabled = true;
        NSLayoutConstraint.ActivateConstraints(
        [
            WidthAnchor.ConstraintEqualTo((nfloat)ButtonSize),
            HeightAnchor.ConstraintEqualTo((nfloat)ButtonSize),
        ]);
        TouchUpInside += (_, _) => openPopover(_item, this);
        Update();
    }

    internal void SetExternal(bool external)
    {
        Hidden = !external;
        AccessibilityElementsHidden = !external;
        IsAccessibilityElement = external;
    }

    internal void Update()
    {
        bool conflict = (_item.PrimaryHotkey != null && _item.HasPrimaryConflict)
            || (_item.SecondaryHotkey != null && _item.HasSecondaryConflict);
        HasConflict = conflict;

        var configuration = UIButtonConfiguration.PlainButtonConfiguration;
        configuration.ContentInsets = NSDirectionalEdgeInsets.Zero;
        var tint = conflict ? UIColor.SystemOrange : UIColor.SecondaryLabel;
        configuration.BaseForegroundColor = tint;
        configuration.Image = UIImage.GetSystemImage(
            PhotoViewer.iOS.Native.iOSSymbols.FilterMore,
            UIImageSymbolConfiguration.Create((nfloat)16, UIImageSymbolWeight.Medium));
        Configuration = configuration;

        AccessibilityLabel = Strings.Settings.HotkeyEditAria(_item.Name);
        string primary = Strings.Settings.HotkeyPrimaryLabel(_recorder.Display(_item.PrimaryHotkey));
        string secondary = Strings.Settings.HotkeySecondaryLabel(_recorder.Display(_item.SecondaryHotkey));
        string summary = primary + Strings.Pattern.ListSeparator + secondary;
        AccessibilityValue = conflict ? summary + Strings.Settings.HotkeyConflictSuffix : summary;
    }
}

/// <summary>
/// 窄宽度控制栏命令的快捷键编辑浮窗（SETTINGS-01@ios / SETTINGS-11）：
/// 以原生 <see cref="UIPopoverPresentationController"/> 锚定在行尾省略号按钮上，
/// 复用 <see cref="iOSHotkeyBindingButtons"/> 与同一 <see cref="iOSHotkeyRecorder"/> 完成录制、清空与冲突标记。
/// </summary>
internal sealed class iOSHotkeyPopoverViewController : UIViewController
{
    private readonly SettingsViewModel.HotkeyItem _item;
    private readonly iOSHotkeyRecorder _recorder;
    private readonly UIImage? _icon;
    private readonly PopoverDelegate _popoverDelegate;
    private readonly UIView _emptyInputView = new(CGRect.Empty) { UserInteractionEnabled = false };
    private UIStackView? _contentStack;
    private iOSHotkeyBindingButtons _buttons = null!;
    private bool _subscribed;

    internal SettingsViewModel.HotkeyItem Item => _item;
    internal iOSHotkeyBindingButtons Buttons => _buttons;

    internal iOSHotkeyPopoverViewController(
        SettingsViewModel.HotkeyItem item,
        iOSHotkeyRecorder recorder,
        UIImage? icon,
        Action onDismissed)
    {
        _item = item;
        _recorder = recorder;
        _icon = icon;
        _popoverDelegate = new PopoverDelegate(onDismissed);
        ModalPresentationStyle = UIModalPresentationStyle.Popover;
        OverrideUserInterfaceStyle = UIUserInterfaceStyle.Dark;
    }

    internal void ConfigureAnchor(UIView sourceView)
    {
        if (PopoverPresentationController is not { } popover) return;
        popover.Delegate = _popoverDelegate;
        popover.SourceView = sourceView;
        popover.SourceRect = sourceView.Bounds;
        popover.PermittedArrowDirections = UIPopoverArrowDirection.Up | UIPopoverArrowDirection.Down;
    }

    public override bool CanBecomeFirstResponder => _recorder.IsRecording;

    public override UIView InputView => _emptyInputView;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.Clear;
        InputAssistantItem.LeadingBarButtonGroups = [];
        InputAssistantItem.TrailingBarButtonGroups = [];

        var header = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Horizontal,
            Alignment = UIStackViewAlignment.Center,
            Spacing = 6,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        if (_icon != null)
        {
            var iconView = new UIImageView(_icon)
            {
                TintColor = UIColor.SecondaryLabel,
                ContentMode = UIViewContentMode.Center,
                TranslatesAutoresizingMaskIntoConstraints = false,
                IsAccessibilityElement = false,
                AccessibilityElementsHidden = true,
            };
            iconView.WidthAnchor.ConstraintEqualTo(20).Active = true;
            iconView.HeightAnchor.ConstraintEqualTo(20).Active = true;
            header.AddArrangedSubview(iconView);
        }

        var titleLabel = new UILabel
        {
            Text = _item.Name,
            Font = UIFontMetrics.DefaultMetrics.GetScaledFont(UIFont.SystemFontOfSize((nfloat)14, UIFontWeight.Semibold)!),
            AdjustsFontForContentSizeCategory = true,
            TextColor = UIColor.Label,
            Lines = 1,
            LineBreakMode = UILineBreakMode.TailTruncation,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        header.AddArrangedSubview(titleLabel);

        _buttons = new iOSHotkeyBindingButtons(_item, _recorder, BeginRecording);
        var stack = new UIStackView([header, _buttons])
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Alignment = UIStackViewAlignment.Leading,
            Spacing = 10,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        _contentStack = stack;

        View.AddSubview(stack);
        NSLayoutConstraint.ActivateConstraints(
        [
            stack.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor, 12),
            stack.LeadingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.LeadingAnchor, 14),
            stack.TrailingAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TrailingAnchor, -14),
            stack.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor, -12),
        ]);

        UpdatePreferredSize();
        _recorder.Changed += OnRecorderChanged;
        _subscribed = true;
    }

    public override void ViewDidLayoutSubviews()
    {
        base.ViewDidLayoutSubviews();
        UpdatePreferredSize();
    }

    public override void ViewWillDisappear(bool animated)
    {
        if (_recorder.IsRecordingSlot(_item, false) || _recorder.IsRecordingSlot(_item, true))
            _recorder.CancelRecording();
        base.ViewWillDisappear(animated);
    }

    public override void PressesBegan(NSSet<UIPress> presses, UIPressesEvent? evt)
    {
        if (_recorder.IsRecording)
        {
            foreach (var press in presses)
            {
                if (press.Key is { } key) _recorder.CaptureKey((int)key.KeyCode, (ulong)key.ModifierFlags);
            }
            return;
        }
        base.PressesBegan(presses, evt!);
    }

    public override void PressesEnded(NSSet<UIPress> presses, UIPressesEvent? evt)
    {
        foreach (var press in presses)
        {
            if (press.Key is { } key) _recorder.UpdateModifiers((ulong)key.ModifierFlags);
        }
        if (!_recorder.IsRecording) base.PressesEnded(presses, evt!);
    }

    internal void BeginRecording(SettingsViewModel.HotkeyItem item, bool secondary)
    {
        if (!_recorder.HasExternalInput) return;
        View?.EndEditing(true);
        _recorder.BeginRecording(item, secondary, View?.Window, () => BecomeFirstResponder());
    }

    internal void Refresh() => _buttons?.Update();

    private void OnRecorderChanged() => _buttons?.Update();

    private void UpdatePreferredSize()
    {
        if (!IsViewLoaded || _contentStack == null) return;
        var fitted = _contentStack.SystemLayoutSizeFittingSize(UIView.UILayoutFittingCompressedSize);
        var size = new CGSize(
            Math.Max(iOSHotkeyBindingButtons.TotalWidth + 28, (double)fitted.Width + 28),
            Math.Max(74, (double)fitted.Height + 24));
        if (Math.Abs((double)(PreferredContentSize.Width - size.Width)) > .5
            || Math.Abs((double)(PreferredContentSize.Height - size.Height)) > .5)
        {
            PreferredContentSize = size;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_subscribed)
            {
                _subscribed = false;
                _recorder.Changed -= OnRecorderChanged;
            }
            _emptyInputView.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class PopoverDelegate(Action onDismissed) : UIPopoverPresentationControllerDelegate
    {
        public override UIModalPresentationStyle GetAdaptivePresentationStyle(UIPresentationController forPresentationController)
            => UIModalPresentationStyle.None;

        public override UIModalPresentationStyle GetAdaptivePresentationStyle(
            UIPresentationController controller, UITraitCollection traitCollection)
            => UIModalPresentationStyle.None;

        public override void DidDismissPopover(UIPopoverPresentationController popoverPresentationController)
            => onDismissed();

        public override void DidDismiss(UIPresentationController presentationController)
            => onDismissed();
    }
}
