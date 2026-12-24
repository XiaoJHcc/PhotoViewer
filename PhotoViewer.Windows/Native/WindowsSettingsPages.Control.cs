using System;
using System.ComponentModel;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Input;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsSettingsPages
{
    /// <summary>命令行图标尺寸(与主屏命令图标同源字体)。</summary>
    internal const double HotkeyIconSize = 20;

    /// <summary>勾选 → 图标 → 命令名的视觉间距(SETTINGS-01)。</summary>
    internal const double HotkeyIconGap = 8;

    /// <summary>控制页:布局模式、缩放指示器、控制栏功能/快捷键。</summary>
    /// <returns>页面</returns>
    private UIElement BuildControlPage()
    {
        var languageCombo = new ComboBox
        {
            Width = 240,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var option in _settings.LanguageOptions)
        {
            languageCombo.Items.Add(new ComboBoxItem { Content = option.DisplayName, Tag = option.Value });
        }
        languageCombo.SelectedIndex = LanguageIndex();
        languageCombo.SelectionChanged += (_, _) =>
        {
            if (languageCombo.SelectedItem is ComboBoxItem { Tag: string language })
                _settings.Language = language;
        };
        var languageCard = new SettingsCard
        {
            Header = Strings.Settings.LanguageTitle,
            Content = languageCombo,
        };

        var combo = new ComboBox
        {
            Width = 240,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var mode in _settings.LayoutModes)
        {
            combo.Items.Add(new ComboBoxItem { Content = mode.DisplayName, Tag = mode.Value });
        }

        var initial = DisplayLayoutIndex();
        var description = WindowsSettingsCard.RowDescription(
            initial >= 0 ? _settings.LayoutModes[initial].Description : string.Empty);

        var syncing = true;
        combo.SelectionChanged += (_, _) =>
        {
            if (syncing) return;
            if (combo.SelectedItem is ComboBoxItem item && item.Tag is LayoutMode mode
                && combo.SelectedIndex >= 0)
            {
                _settings.LayoutMode = mode;
                description.Text = _settings.LayoutModes[combo.SelectedIndex].Description;
            }
        };
        combo.SelectedIndex = initial;
        syncing = false;
        OnSetting(nameof(SettingsViewModel.LayoutMode), () =>
        {
            var index = DisplayLayoutIndex();
            syncing = true;
            combo.SelectedIndex = index;
            syncing = false;
            if (index >= 0)
            {
                description.Text = _settings.LayoutModes[index].Description;
            }
        });

        var layoutCard = new SettingsCard
        {
            Header = Strings.Settings.LayoutGroupTitle,
            Description = description,
            Content = combo,
        };

        var showZoom = NewToggle(_settings.ShowZoomIndicator, value => _settings.ShowZoomIndicator = value);
        OnSetting(nameof(SettingsViewModel.ShowZoomIndicator), () => showZoom.IsOn = _settings.ShowZoomIndicator);

        var hotkeys = new WindowsSettingsList(
            _settings.Hotkeys,
            row => BuildHotkeyRow((SettingsViewModel.HotkeyItem)row),
            _settings.MoveHotkey,
            WindowsWindowMetrics.SettingsListRowHeight);
        _detach.Add(hotkeys.Detach);

        var topGroup = CardGroup();
        topGroup.Children.Add(languageCard);
        topGroup.Children.Add(layoutCard);
        topGroup.Children.Add(WindowsSettingsCard.ToggleRow(Strings.Settings.ControlZoomIndicator, null, showZoom));

        return Page(
            Strings.Settings.CategoryControl,
            topGroup,
            WindowsSettingsCard.SectionHeader(Strings.Settings.ControlCommandsGroup),
            WindowsSettingsCard.Card(hotkeys, new Thickness(4)));
    }

    private int LanguageIndex()
    {
        for (var index = 0; index < _settings.LanguageOptions.Count; index++)
        {
            if (_settings.LanguageOptions[index].Value == _settings.Language) return index;
        }
        return 0;
    }

    /// <summary>当前布局模式用于显示的索引；当前值不在选项里（例如未实现手机形态的平台读到）回落到「自动」项，不改写设置值。</summary>
    /// <returns>索引;列表为空返回 -1</returns>
    private int DisplayLayoutIndex()
    {
        var index = FindLayoutIndex();
        if (index >= 0) return index;

        for (var candidate = 0; candidate < _settings.LayoutModes.Count; candidate++)
        {
            if (_settings.LayoutModes[candidate].Value == LayoutMode.Auto)
            {
                return candidate;
            }
        }

        return _settings.LayoutModes.Count > 0 ? 0 : -1;
    }

    /// <summary>当前布局模式在选项里的索引。</summary>
    /// <returns>索引;未找到返回 -1</returns>
    private int FindLayoutIndex()
    {
        for (var index = 0; index < _settings.LayoutModes.Count; index++)
        {
            if (_settings.LayoutModes[index].Value == _settings.LayoutMode)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>快捷键行:显隐 + 命令图标 + 名称 + 主/次录制按钮 + 把手。</summary>
    /// <param name="hotkey">快捷键项</param>
    /// <returns>行元素</returns>
    private WindowsSettingsRowElement BuildHotkeyRow(SettingsViewModel.HotkeyItem hotkey)
    {
        var checkbox = new CheckBox
        {
            IsChecked = hotkey.IsDisplay,
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, HotkeyIconGap, 0),
        };
        var updating = false;
        checkbox.Checked += (_, _) =>
        {
            if (!updating)
            {
                hotkey.IsDisplay = true;
            }
        };
        checkbox.Unchecked += (_, _) =>
        {
            if (!updating)
            {
                hotkey.IsDisplay = false;
            }
        };

        var primary = BuildHotkeyButton();
        var secondary = BuildHotkeyButton();
        primary.Click += (_, _) => ToggleRecording(hotkey, true);
        secondary.Click += (_, _) => ToggleRecording(hotkey, false);
        var primaryText = (TextBlock)primary.Content;
        var secondaryText = (TextBlock)secondary.Content;

        void Refresh()
        {
            RefreshHotkeyButton(primary, primaryText, hotkey, true, _recorder);
            RefreshHotkeyButton(secondary, secondaryText, hotkey, false, _recorder);
        }

        Refresh();

        var name = WindowsSettingsCard.RowTitle(hotkey.Name);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.HorizontalAlignment = HorizontalAlignment.Left;
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.MaxWidth = 160;

        var glyph = WindowsIcons.ForCommand(hotkey.Command) ?? string.Empty;
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontFamily = WindowsIcons.FontForGlyph(glyph),
            FontSize = 16,
            Foreground = WindowsSettingsCard.ThemeBrush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Width = HotkeyIconSize,
            Margin = new Thickness(0, 0, HotkeyIconGap, 0),
            IsHitTestVisible = false,
        };

        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(checkbox);
        Grid.SetColumn(icon, 1);
        grid.Children.Add(icon);
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);
        Grid.SetColumn(primary, 3);
        grid.Children.Add(primary);
        Grid.SetColumn(secondary, 4);
        grid.Children.Add(secondary);
        var handle = WindowsSettingsCard.DragHandle();
        Grid.SetColumn(handle, 5);
        grid.Children.Add(handle);

        PropertyChangedEventHandler propertyHandler = (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(SettingsViewModel.HotkeyItem.PrimaryHotkey):
                case nameof(SettingsViewModel.HotkeyItem.SecondaryHotkey):
                case nameof(SettingsViewModel.HotkeyItem.HasPrimaryConflict):
                case nameof(SettingsViewModel.HotkeyItem.HasSecondaryConflict):
                    Refresh();
                    break;
                case nameof(SettingsViewModel.HotkeyItem.IsDisplay):
                    updating = true;
                    checkbox.IsChecked = hotkey.IsDisplay;
                    updating = false;
                    break;
            }
        };
        hotkey.PropertyChanged += propertyHandler;
        _recorder.StateChanged += Refresh;

        var row = new WindowsSettingsRowElement(() =>
        {
            hotkey.PropertyChanged -= propertyHandler;
            _recorder.StateChanged -= Refresh;
        });
        row.Children.Add(grid);
        return row;
    }

    /// <summary>起始/结束录制;点击正在录制的那一侧视为取消。</summary>
    /// <param name="hotkey">快捷键项</param>
    /// <param name="primary">是否主绑定</param>
    private void ToggleRecording(SettingsViewModel.HotkeyItem hotkey, bool primary)
    {
        if (_recorder.IsRecordingBinding(hotkey, primary))
        {
            _recorder.Cancel();
        }
        else
        {
            _recorder.Begin(hotkey, primary);
        }
    }

    /// <summary>未绑定显示文本。</summary>
    /// <param name="gesture">手势</param>
    /// <returns>文本</returns>
    private static string GestureText(AppGesture? gesture) => WindowsInput.FormatGesture(gesture);

    /// <summary>创建行内录制按钮。</summary>
    /// <returns>按钮</returns>
    private static Button BuildHotkeyButton()
    {
        var text = new TextBlock
        {
            FontSize = 12,
            Foreground = WindowsSettingsCard.ThemeBrush("TextFillColorPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var button = new Button
        {
            Content = text,
            Width = WindowsWindowMetrics.SettingsHotkeyButtonWidth,
            Height = WindowsWindowMetrics.SettingsHotkeyButtonHeight,
            Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(0, 0, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(WindowsWindowMetrics.SettingsCardCornerRadius),
            Foreground = WindowsSettingsCard.ThemeBrush("TextFillColorPrimaryBrush"),
        };
        ToolTipService.SetToolTip(button, Strings.Settings.HotkeyRecordHint);
        ApplyHotkeyButtonColors(
            button,
            WindowsSettingsCard.ThemeBrush("ControlStrokeColorDefaultBrush"),
            WindowsSettingsCard.ThemeBrush("TextFillColorPrimaryBrush"));
        return button;
    }

    /// <summary>刷新按钮文本/描边(录制态、冲突、未设置)。</summary>
    /// <param name="button">按钮</param>
    /// <param name="text">文本控件</param>
    /// <param name="hotkey">快捷键项</param>
    /// <param name="primary">是否主绑定</param>
    /// <param name="recorder">录制器</param>
    private static void RefreshHotkeyButton(Button button, TextBlock text,
        SettingsViewModel.HotkeyItem hotkey, bool primary, WindowsHotkeyRecorder recorder)
    {
        var recording = recorder.IsRecordingBinding(hotkey, primary);
        var conflict = primary ? hotkey.HasPrimaryConflict : hotkey.HasSecondaryConflict;
        var gesture = primary ? hotkey.PrimaryHotkey : hotkey.SecondaryHotkey;
        text.Text = recording ? Strings.Settings.HotkeyRecording : GestureText(gesture);

        if (recording)
        {
            var accent = WindowsSettingsCard.ThemeBrush("AccentTextFillColorPrimaryBrush");
            text.Foreground = accent;
            ApplyHotkeyButtonColors(button, WindowsSettingsCard.ThemeBrush("AccentFillColorDefaultBrush"), accent);
            return;
        }

        if (conflict)
        {
            var caution = WindowsSettingsCard.ThemeBrush("SystemFillColorCautionBrush");
            text.Foreground = caution;
            ApplyHotkeyButtonColors(button, caution, caution);
            return;
        }

        var foreground = WindowsSettingsCard.ThemeBrush("TextFillColorPrimaryBrush");
        text.Foreground = foreground;
        ApplyHotkeyButtonColors(button, WindowsSettingsCard.ThemeBrush("ControlStrokeColorDefaultBrush"), foreground);
    }

    /// <summary>按钮模板用主题画刷覆盖背景/描边,必须同时改写资源键。</summary>
    /// <param name="button">按钮</param>
    /// <param name="border">描边画刷</param>
    /// <param name="foreground">前景画刷</param>
    private static void ApplyHotkeyButtonColors(Button button, Brush border, Brush foreground)
    {
        button.Resources["ButtonBackground"] = WindowsSettingsCard.ThemeBrush("ControlFillColorDefaultBrush");
        button.Resources["ButtonBackgroundPointerOver"] = WindowsSettingsCard.ThemeBrush("ControlFillColorSecondaryBrush");
        button.Resources["ButtonBackgroundPressed"] = WindowsSettingsCard.ThemeBrush("ControlFillColorTertiaryBrush");
        button.Resources["ButtonBorderBrush"] = border;
        button.Resources["ButtonBorderBrushPointerOver"] = border;
        button.Resources["ButtonBorderBrushPressed"] = border;
        button.Resources["ButtonForeground"] = foreground;
        button.Resources["ButtonForegroundPointerOver"] = foreground;
        button.Resources["ButtonForegroundPressed"] = foreground;
    }
}
