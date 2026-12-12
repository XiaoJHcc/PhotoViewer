using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using ReactiveUI;
using System.Reactive;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel
{
    //////////////
    /// 快捷键设置
    //////////////
    
    private ObservableCollection<HotkeyItem> _hotkeys = new();
    private readonly HashSet<HotkeyItem> _subscribedHotkeyItems = new();
    public ObservableCollection<HotkeyItem> Hotkeys
    {
        get => _hotkeys;
        set
        {
            if (ReferenceEquals(_hotkeys, value)) return;

            // 整体替换也换订阅：新集合与其中的子项立即生效，旧集合不再发布。
            DetachHotkeyItems(_hotkeys);
            this.RaiseAndSetIfChanged(ref _hotkeys, value);
            AttachHotkeyItems(_hotkeys);
        }
    }

    private void InitializeHotkeys()
    {
        MoveHotkeyCommand = ReactiveCommand.Create<MoveCommandParameter>(OnMoveHotkey);
        
        Hotkeys = new ObservableCollection<HotkeyItem>(BuildDefaultHotkeys(() => AppleMapping));

        SubscribeHotkeyItems();
    }

    /// <summary>
    /// 构建出厂默认热键列表。
    /// 名称、图标与提示按 <see cref="SettingsCatalog.Commands"/> 派生，手势取目录里的默认主/次绑定。
    /// </summary>
    /// <param name="appleMapping">快捷键显示所用的苹果键盘映射快照；缺省按无映射配置显示。</param>
    public static System.Collections.Generic.List<HotkeyItem> BuildDefaultHotkeys(
        Func<AppleMappingConfig>? appleMapping = null) =>
        SettingsCatalog.Commands
            .Select(definition => new HotkeyItem(
                definition.Name,
                definition.Id,
                definition.Icon,
                definition.Tooltip,
                definition.IsVisibleByDefault,
                appleMapping ?? (() => AppleMappingConfig.Default),
                definition.PrimaryGesture,
                definition.SecondaryGesture))
            .ToList();

    /// <summary>
    /// 订阅热键集合 / 各项变化。
    /// </summary>
    private void SubscribeHotkeyItems()
    {
        // 集合与子项订阅走同一挂接点，重复调用不会叠加订阅。
        AttachHotkeyItems(Hotkeys);
    }

    private void AttachHotkeyItems(ObservableCollection<HotkeyItem> collection)
    {
        collection.CollectionChanged -= OnHotkeysChanged;
        collection.CollectionChanged += OnHotkeysChanged;
        ReconcileHotkeyItemSubscriptions();
    }

    private void DetachHotkeyItems(ObservableCollection<HotkeyItem> collection)
    {
        collection.CollectionChanged -= OnHotkeysChanged;
        foreach (var item in collection)
        {
            DetachHotkeyItem(item);
        }
    }

    private void AttachHotkeyItem(HotkeyItem item)
    {
        item.PropertyChanged -= OnHotkeyItemChanged;
        item.PropertyChanged += OnHotkeyItemChanged;
        _subscribedHotkeyItems.Add(item);
    }

    private void DetachHotkeyItem(HotkeyItem item)
    {
        item.PropertyChanged -= OnHotkeyItemChanged;
        _subscribedHotkeyItems.Remove(item);
    }

    /// <summary>Clear 的 Reset 通知不带 OldItems：按跟踪集合对照当前集合补退订。</summary>
    private void ReconcileHotkeyItemSubscriptions()
    {
        foreach (var item in _subscribedHotkeyItems.ToArray())
        {
            if (!Hotkeys.Contains(item)) DetachHotkeyItem(item);
        }

        foreach (var item in Hotkeys)
        {
            AttachHotkeyItem(item);
        }
    }

    private void DisposeHotkeySubscriptions()
    {
        foreach (var item in _subscribedHotkeyItems.ToArray())
        {
            item.PropertyChanged -= OnHotkeyItemChanged;
        }

        _subscribedHotkeyItems.Clear();
        Hotkeys.CollectionChanged -= OnHotkeysChanged;
    }

    private void OnHotkeysChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case System.Collections.Specialized.NotifyCollectionChangedAction.Reset:
                ReconcileHotkeyItemSubscriptions();
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Add:
                if (e.NewItems != null)
                {
                    foreach (HotkeyItem item in e.NewItems) AttachHotkeyItem(item);
                }
                break;
            case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
                if (e.OldItems != null)
                {
                    foreach (HotkeyItem item in e.OldItems) DetachHotkeyItem(item);
                }
                break;
            default:
                if (e.OldItems != null)
                {
                    foreach (HotkeyItem item in e.OldItems) DetachHotkeyItem(item);
                }

                if (e.NewItems != null)
                {
                    foreach (HotkeyItem item in e.NewItems) AttachHotkeyItem(item);
                }
                break;
        }

        // 集合增删/排序改变控制栏命令集合与输入绑定，必须显式发布（不经过 VM 属性通知）。
        PublishPresentationImpact(
            SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings);
        RequestSave();
    }

    private void OnHotkeyItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 已移除但仍被外部引用的子项不再影响展示。
        if (sender is HotkeyItem item && !_subscribedHotkeyItems.Contains(item)) return;

        // 当快捷键变化时检测冲突
        if (e.PropertyName == nameof(HotkeyItem.PrimaryHotkey) || 
            e.PropertyName == nameof(HotkeyItem.SecondaryHotkey))
        {
            CheckHotkeyConflicts();
        }

        if (e.PropertyName is nameof(HotkeyItem.Command)
            or nameof(HotkeyItem.IsDisplay)
            or nameof(HotkeyItem.PrimaryHotkey)
            or nameof(HotkeyItem.SecondaryHotkey))
        {
            // 冲突标记与展示文本是派生通知，不进入展示刷新通道。
            PublishPresentationImpact(
                SettingsChangeImpact.Commands | SettingsChangeImpact.InputBindings);
            RequestSave();
        }
    }

    public void CheckHotkeyConflicts()
    {
        // 清除所有冲突标记
        foreach (var item in Hotkeys)
        {
            item.HasPrimaryConflict = false;
            item.HasSecondaryConflict = false;
        }

        // 检查冲突（键盘/鼠标类型各自匹配）
        for (int i = 0; i < Hotkeys.Count; i++)
        {
            var current = Hotkeys[i];
             
            for (int j = i + 1; j < Hotkeys.Count; j++)
            {
                var other = Hotkeys[j];
                
                if (AreGesturesEqual(current.PrimaryHotkey, other.PrimaryHotkey))
                {
                    current.HasPrimaryConflict = true;
                    other.HasPrimaryConflict = true;
                }
                if (AreGesturesEqual(current.PrimaryHotkey, other.SecondaryHotkey))
                {
                    current.HasPrimaryConflict = true;
                    other.HasSecondaryConflict = true;
                }
                if (AreGesturesEqual(current.SecondaryHotkey, other.PrimaryHotkey))
                {
                    current.HasSecondaryConflict = true;
                    other.HasPrimaryConflict = true;
                }
                if (AreGesturesEqual(current.SecondaryHotkey, other.SecondaryHotkey))
                {
                    current.HasSecondaryConflict = true;
                    other.HasSecondaryConflict = true;
                }
            }
        }
    }

    // 统一手势比较（同类型才有可比性）
    private static bool AreGesturesEqual(AppGesture? g1, AppGesture? g2)
    {
        if (g1 == null || g2 == null) return false;

        // 键盘
        if (g1.Key != null && g2.Key != null)
        {
            var k1 = NormalizeKeyForCompare(g1.Key.Key);
            var k2 = NormalizeKeyForCompare(g2.Key.Key);
            return k1 == k2 && g1.Key.Modifiers == g2.Key.Modifiers;
        }

        // 鼠标
        if (g1.Mouse != null && g2.Mouse != null)
        {
            return g1.Mouse.Action == g2.Mouse.Action &&
                   g1.Mouse.Modifiers == g2.Mouse.Modifiers;
        }

        return false;
    }

    // 数字键盘 ± 与主行 =/− 是同一手势：历史设置可能已持久化 Add/Subtract（旧录制产物），
    // 而四端运行时统一产出 OemPlus/OemMinus。冲突检测与命令查询都按等价处理（双向一致），不改设置 JSON。
    private static GestureKey NormalizeKeyForCompare(GestureKey key) => key switch
    {
        GestureKey.Add => GestureKey.OemPlus,
        GestureKey.Subtract => GestureKey.OemMinus,
        _ => key,
    };

    // 新增：根据通用手势查找命令（用于执行）
    public string? GetCommandByGesture(AppGesture targetGesture)
    {
        foreach (var hotkeyItem in Hotkeys)
        {
            if (AreGesturesEqual(hotkeyItem.PrimaryHotkey, targetGesture) ||
                AreGesturesEqual(hotkeyItem.SecondaryHotkey, targetGesture))
                return hotkeyItem.Command;
        }
        return null;
    }

    // 添加移动命令
    public ReactiveCommand<MoveCommandParameter, Unit> MoveHotkeyCommand { get; private set; } = null!;
    private void OnMoveHotkey(MoveCommandParameter parameter) => MoveHotkey(parameter.FromIndex, parameter.ToIndex);
    public void MoveHotkey(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= Hotkeys.Count || 
            toIndex < 0 || toIndex >= Hotkeys.Count || 
            fromIndex == toIndex)
            return;

        // 移除 + 插入是两次集合变更，排序按一次展示刷新发布。
        RunInPresentationBatch(() =>
        {
            var item = Hotkeys[fromIndex];
            Hotkeys.RemoveAt(fromIndex);
            Hotkeys.Insert(toIndex, item);
        });
        RequestSave();
    }

    public class HotkeyItem : ReactiveObject
    {
        private string _name;
        private string _command;
        private string _displaySymbol;
        private string _tooltip;
        private bool _isDisplay;
        private AppGesture? _primaryHotkey;
        private AppGesture? _secondaryHotkey;

        public string Name
        {
            get => _name;
            set => this.RaiseAndSetIfChanged(ref _name, value);
        }

        public string Command
        {
            get => _command;
            set => this.RaiseAndSetIfChanged(ref _command, value);
        }

        public string DisplaySymbol
        {
            get => _displaySymbol;
            set => this.RaiseAndSetIfChanged(ref _displaySymbol, value);
        }

        public string Tooltip
        {
            get => _tooltip;
            set => this.RaiseAndSetIfChanged(ref _tooltip, value);
        }

        public bool IsDisplay
        {
            get => _isDisplay;
            set => this.RaiseAndSetIfChanged(ref _isDisplay, value);
        }

        public AppGesture? PrimaryHotkey
        {
            get => _primaryHotkey;
            set => this.RaiseAndSetIfChanged(ref _primaryHotkey, value);
        }

        public AppGesture? SecondaryHotkey
        {
            get => _secondaryHotkey;
            set => this.RaiseAndSetIfChanged(ref _secondaryHotkey, value);
        }

        private readonly Func<AppleMappingConfig> _appleMapping;

        public string PrimaryHotkeyText => PrimaryHotkey?.ToDisplayString(_appleMapping()) ?? Strings.Settings.HotkeyUnset;
        public string SecondaryHotkeyText => SecondaryHotkey?.ToDisplayString(_appleMapping()) ?? Strings.Settings.HotkeyUnset;

        /// <summary>苹果键盘映射变化后重发主/次绑定显示文本通知。</summary>
        public void RefreshMappingDisplay()
        {
            this.RaisePropertyChanged(nameof(PrimaryHotkeyText));
            this.RaisePropertyChanged(nameof(SecondaryHotkeyText));
        }

        private bool _hasPrimaryConflict;
        public bool HasPrimaryConflict
        {
            get => _hasPrimaryConflict;
            set => this.RaiseAndSetIfChanged(ref _hasPrimaryConflict, value);
        }

        private bool _hasSecondaryConflict;
        public bool HasSecondaryConflict
        {
            get => _hasSecondaryConflict;
            set => this.RaiseAndSetIfChanged(ref _hasSecondaryConflict, value);
        }

        public HotkeyItem(
            string name,
            string command,
            string displaySymbol,
            string tooltip,
            bool isDisplay,
            Func<AppleMappingConfig> appleMapping,
            AppGesture? primaryHotkey = null,
            AppGesture? secondaryHotkey = null)
        {
            _name = name;
            _command = command;
            _displaySymbol = displaySymbol;
            _tooltip = tooltip;
            _isDisplay = isDisplay;
            _appleMapping = appleMapping;
            _primaryHotkey = primaryHotkey;
            _secondaryHotkey = secondaryHotkey;
        }
    }

    /// <summary>当前设置的苹果键盘映射快照，供输入解码与显示格式化按显式配置取值。</summary>
    public AppleMappingConfig AppleMapping => new(UseAppleKeyboard, MapCommandTarget, MapOptionTarget, MapControlTarget);

    public AppleMappingTarget[] AppleMappingTargets { get; } = Enum.GetValues<AppleMappingTarget>();

    private bool _useAppleKeyboard;
    public bool UseAppleKeyboard
    {
        get => _useAppleKeyboard;
        set
        {
            if (_useAppleKeyboard == value) return;
            this.RaiseAndSetIfChanged(ref _useAppleKeyboard, value);
            OnAppleMappingChanged();
        }
    }

    private AppleMappingTarget _mapCommandTarget = AppleMappingTarget.Ctrl;
    public AppleMappingTarget MapCommandTarget
    {
        get => _mapCommandTarget;
        set
        {
            if (_mapCommandTarget == value) return;
            this.RaiseAndSetIfChanged(ref _mapCommandTarget, value);
            OnAppleMappingChanged();
        }
    }

    private AppleMappingTarget _mapOptionTarget = AppleMappingTarget.Alt;
    public AppleMappingTarget MapOptionTarget
    {
        get => _mapOptionTarget;
        set
        {
            if (_mapOptionTarget == value) return;
            this.RaiseAndSetIfChanged(ref _mapOptionTarget, value);
            OnAppleMappingChanged();
        }
    }

    private AppleMappingTarget _mapControlTarget = AppleMappingTarget.Ctrl;
    public AppleMappingTarget MapControlTarget
    {
        get => _mapControlTarget;
        set
        {
            if (_mapControlTarget == value) return;
            this.RaiseAndSetIfChanged(ref _mapControlTarget, value);
            OnAppleMappingChanged();
        }
    }

    /// <summary>映射快照变化后刷新派生的映射通知与全部快捷键显示文本。</summary>
    private void OnAppleMappingChanged()
    {
        this.RaisePropertyChanged(nameof(AppleMapping));
        foreach (var item in Hotkeys)
        {
            item.RefreshMappingDisplay();
        }
    }
}

