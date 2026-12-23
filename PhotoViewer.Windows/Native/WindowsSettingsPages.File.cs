using System;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Settings;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsSettingsPages
{
    /// <summary>文件页:同名合并(固定第一项,不带分组小标题)、支持格式、性能与缓存。</summary>
    /// <returns>页面</returns>
    private UIElement BuildFilePage()
    {
        var formats = new WindowsSettingsList(
            _settings.FileFormats,
            item => BuildFormatRow((SettingsViewModel.FileFormatItem)item),
            _settings.MoveFileFormat,
            WindowsWindowMetrics.SettingsListRowHeightTall);
        _detach.Add(formats.Detach);

        var sameName = NewToggle(_settings.SameNameAsOnePhoto, value => _settings.SameNameAsOnePhoto = value);
        OnSetting(nameof(SettingsViewModel.SameNameAsOnePhoto), () => sameName.IsOn = _settings.SameNameAsOnePhoto);

        var performanceCombo = new ComboBox { MinWidth = 140 };
        foreach (var mode in _settings.PerformanceModes)
        {
            performanceCombo.Items.Add(new ComboBoxItem { Content = mode.DisplayName, Tag = mode.Value });
        }

        var updatingPerformance = false;
        performanceCombo.SelectedIndex = IndexOfPerformanceMode(_settings.PerformanceMode);
        performanceCombo.SelectionChanged += (_, _) =>
        {
            if (updatingPerformance) return;
            if (performanceCombo.SelectedItem is ComboBoxItem { Tag: PerformanceMode mode })
            {
                _settings.PerformanceMode = mode;
            }
        };
        OnSetting(nameof(SettingsViewModel.PerformanceMode), () =>
        {
            var index = IndexOfPerformanceMode(_settings.PerformanceMode);
            if (performanceCombo.SelectedIndex == index) return;
            updatingPerformance = true;
            performanceCombo.SelectedIndex = index;
            updatingPerformance = false;
        });

        var memoryValue = WindowsSettingsCard.ValueText(Strings.Format.Gigabytes(_settings.BitmapCacheMaxMemoryGB));
        var memorySlider = NewSlider(
            SettingsDocumentCodec.MinimumCacheMemoryGB,
            SettingsDocumentCodec.MaximumCacheMemoryGB,
            1,
            _settings.BitmapCacheMaxMemoryGB,
            value => _settings.BitmapCacheMaxMemoryGB = (int)Math.Round(value));
        memorySlider.SnapsTo = SliderSnapsTo.StepValues;
        memorySlider.IsThumbToolTipEnabled = false;
        OnSetting(nameof(SettingsViewModel.BitmapCacheMaxMemory), () =>
        {
            memorySlider.Value = _settings.BitmapCacheMaxMemoryGB;
            memoryValue.Text = Strings.Format.Gigabytes(_settings.BitmapCacheMaxMemoryGB);
        });

        var budgetHint = WindowsSettingsCard.Hint(
            _settings.PerformanceBudgetInfo, _settings.PerformanceBudgetInfoLevel);
        void UpdateBudget()
        {
            budgetHint.Text = _settings.PerformanceBudgetInfo;
            budgetHint.Foreground = WindowsSettingsCard.LevelBrush(_settings.PerformanceBudgetInfoLevel);
        }

        OnSetting(nameof(SettingsViewModel.PerformanceBudgetInfo), UpdateBudget);
        OnSetting(nameof(SettingsViewModel.PerformanceBudgetInfoLevel), UpdateBudget);

        var countHint = WindowsSettingsCard.Hint(
            _settings.BitmapCacheCountInfo, _settings.BitmapCacheCountInfoLevel);
        void UpdateCountHint()
        {
            countHint.Text = _settings.BitmapCacheCountInfo;
            countHint.Foreground = WindowsSettingsCard.LevelBrush(_settings.BitmapCacheCountInfoLevel);
        }

        OnSetting(nameof(SettingsViewModel.BitmapCacheCountInfo), UpdateCountHint);
        OnSetting(nameof(SettingsViewModel.BitmapCacheCountInfoLevel), UpdateCountHint);

        var cacheCards = CardGroup();
        cacheCards.Children.Add(WindowsSettingsCard.Row(
            Strings.Settings.FilePerformanceMode, null, performanceCombo));
        cacheCards.Children.Add(WindowsSettingsCard.SliderRow(
            Strings.Settings.FileCacheMemory, memorySlider, memoryValue));

        var formatGroup = new StackPanel { Spacing = WindowsWindowMetrics.SettingsCardGap };
        formatGroup.Children.Add(WindowsSettingsCard.Card(formats, new Thickness(4)));

        var sameNameCard = WindowsSettingsCard.ToggleRow(
            Strings.Settings.FileSameNameTitle,
            Strings.Settings.FileSameNameSubtitle,
            sameName);

        return Page(
            Strings.Settings.CategoryFile,
            sameNameCard,
            WindowsSettingsCard.SectionHeader(Strings.Settings.FileFormatsHeader),
            formatGroup,
            WindowsSettingsCard.SectionHeader(Strings.Settings.FileCacheGroup),
            cacheCards,
            budgetHint,
            countHint);
    }

    private int IndexOfPerformanceMode(PerformanceMode mode)
    {
        for (var index = 0; index < _settings.PerformanceModes.Count; index++)
        {
            if (_settings.PerformanceModes[index].Value == mode) return index;
        }

        return 1;
    }

    /// <summary>文件格式行:勾选 + 格式名 + 扩展名 + 把手。</summary>
    /// <param name="format">格式项</param>
    /// <returns>行元素</returns>
    private WindowsSettingsRowElement BuildFormatRow(SettingsViewModel.FileFormatItem format)
    {
        var checkbox = new CheckBox
        {
            IsChecked = format.IsEnabled,
            MinWidth = 0,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        var updating = false;
        checkbox.Checked += (_, _) =>
        {
            if (!updating)
            {
                format.IsEnabled = true;
            }
        };
        checkbox.Unchecked += (_, _) =>
        {
            if (!updating)
            {
                format.IsEnabled = false;
            }
        };

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        text.Children.Add(WindowsSettingsCard.RowTitle(format.DisplayName));
        text.Children.Add(WindowsSettingsCard.RowDescription(format.ExtensionsText));

        var grid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(checkbox);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var handle = WindowsSettingsCard.DragHandle();
        Grid.SetColumn(handle, 2);
        grid.Children.Add(handle);

        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(SettingsViewModel.FileFormatItem.IsEnabled))
            {
                return;
            }

            updating = true;
            checkbox.IsChecked = format.IsEnabled;
            updating = false;
        };
        format.PropertyChanged += handler;

        var row = new WindowsSettingsRowElement(() => format.PropertyChanged -= handler);
        row.Children.Add(grid);
        return row;
    }
}
