using System.Collections.ObjectModel;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Settings;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel
{
    //////////////
    /// 布局
    //////////////
    
    // 布局模式
    private LayoutMode _layoutMode = LayoutMode.Auto;
    public LayoutMode LayoutMode
    {
        get => _layoutMode;
        set => this.RaiseAndSetIfChanged(ref _layoutMode, value);
    }

    private bool _showNavigationButtons = true;
    /// <summary>手机形态底部行是否显示上一张/下一张合体按钮。</summary>
    public bool ShowNavigationButtons
    {
        get => _showNavigationButtons;
        set => this.RaiseAndSetIfChanged(ref _showNavigationButtons, value);
    }

    private bool _showZoomIndicator = true;
    /// <summary>放大态是否显示导航图（SETTINGS-08 / IMAGE-06）。</summary>
    public bool ShowZoomIndicator
    {
        get => _showZoomIndicator;
        set => this.RaiseAndSetIfChanged(ref _showZoomIndicator, value);
    }

    // 布局模式选项
    public ObservableCollection<LayoutModeItem> LayoutModes { get; } = new();

    private void InitializeLayoutModes()
    {
        LayoutModes.Add(new LayoutModeItem(LayoutMode.Row, Strings.Settings.LayoutRowName, Strings.Settings.LayoutRowDesc));
        LayoutModes.Add(new LayoutModeItem(LayoutMode.Col, Strings.Settings.LayoutColName, Strings.Settings.LayoutColDesc));
        LayoutModes.Add(new LayoutModeItem(LayoutMode.Auto, Strings.Settings.LayoutAutoName, Strings.Settings.LayoutAutoDesc));
        if (LayoutCapabilities.PhoneLayoutSupported)
            LayoutModes.Add(new LayoutModeItem(LayoutMode.Phone, Strings.Settings.LayoutPhoneName, Strings.Settings.LayoutPhoneDesc));
    }

    public class LayoutModeItem
    {
        public LayoutMode Value { get; }
        public string DisplayName { get; }
        public string Description { get; }

        public LayoutModeItem(LayoutMode value, string displayName, string description)
        {
            Value = value;
            DisplayName = displayName;
            Description = description;
        }
    }
}

