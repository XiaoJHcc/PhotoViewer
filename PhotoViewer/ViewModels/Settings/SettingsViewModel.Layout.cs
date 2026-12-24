using System.Collections.ObjectModel;
using System.Linq;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Settings;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Settings;

public partial class SettingsViewModel
{
    private string _language = StringCatalog.SystemLocalePreference;

    /// <summary>界面语言偏好：system 或受支持的 BCP-47 语言标签。</summary>
    public string Language
    {
        get => _language;
        set => this.RaiseAndSetIfChanged(
            ref _language,
            StringCatalog.NormalizeLocalePreference(value));
    }

    public IReadOnlyList<LanguageOptionItem> LanguageOptions { get; } =
        new[] { StringCatalog.SystemLocalePreference }
            .Concat(StringCatalog.SupportedLocales)
            .Select(locale => new LanguageOptionItem(locale))
            .ToArray();

    public sealed class LanguageOptionItem
    {
        public LanguageOptionItem(string value) => Value = value;

        public string Value { get; }

        public string DisplayName => Value switch
        {
            "zh-CN" => Strings.Settings.LanguageZhCN,
            "en-US" => Strings.Settings.LanguageEnUS,
            _ => Strings.Settings.LanguageSystem,
        };
    }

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
        LayoutModes.Add(new LayoutModeItem(LayoutMode.Row));
        LayoutModes.Add(new LayoutModeItem(LayoutMode.Col));
        LayoutModes.Add(new LayoutModeItem(LayoutMode.Auto));
        if (LayoutCapabilities.PhoneLayoutSupported)
            LayoutModes.Add(new LayoutModeItem(LayoutMode.Phone));
    }

    public class LayoutModeItem
    {
        public LayoutMode Value { get; }

        public string DisplayName => Value switch
        {
            LayoutMode.Row => Strings.Settings.LayoutRowName,
            LayoutMode.Col => Strings.Settings.LayoutColName,
            LayoutMode.Phone => Strings.Settings.LayoutPhoneName,
            _ => Strings.Settings.LayoutAutoName,
        };

        public string Description => Value switch
        {
            LayoutMode.Row => Strings.Settings.LayoutRowDesc,
            LayoutMode.Col => Strings.Settings.LayoutColDesc,
            LayoutMode.Phone => Strings.Settings.LayoutPhoneDesc,
            _ => Strings.Settings.LayoutAutoDesc,
        };

        public LayoutModeItem(LayoutMode value)
        {
            Value = value;
        }
    }
}

