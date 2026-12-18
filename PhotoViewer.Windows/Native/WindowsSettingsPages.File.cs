using System;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsSettingsPages
{
    /// <summary>文件页:同名合并(固定第一项,不带分组小标题)、支持格式、缓存与预加载。</summary>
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

        var nativeThreads = NewNumberBox(_settings.NativePreloadParallelism,
            1, _settings.NativePreloadParallelismMaximum, 1,
            value => _settings.NativePreloadParallelism = (int)Math.Round(value));
        nativeThreads.Value = _settings.NativePreloadParallelism;
        OnSetting(nameof(SettingsViewModel.NativePreloadParallelism),
            () => nativeThreads.Value = _settings.NativePreloadParallelism);

        var memoryValue = WindowsSettingsCard.ValueText(Strings.Format.Megabytes(_settings.BitmapCacheMaxMemory));
        var memorySlider = NewSlider(0, 1, 0.01, _settings.BitmapCacheMaxMemoryExp,
            value => _settings.BitmapCacheMaxMemoryExp = value);
        OnSetting(nameof(SettingsViewModel.BitmapCacheMaxMemory),
            () => memoryValue.Text = Strings.Format.Megabytes(_settings.BitmapCacheMaxMemory));

        var countValue = WindowsSettingsCard.ValueText(Strings.Format.PhotoCount(_settings.BitmapCacheMaxCount));
        var countSlider = NewSlider(0, 1, 0.01, _settings.BitmapCacheMaxCountExp,
            value => _settings.BitmapCacheMaxCountExp = value);
        OnSetting(nameof(SettingsViewModel.BitmapCacheMaxCount),
            () => countValue.Text = Strings.Format.PhotoCount(_settings.BitmapCacheMaxCount));

        var forward = NewNumberBox(_settings.PreloadForwardCount, 0, _settings.PreloadMaximum, 1,
            value => _settings.PreloadForwardCount = (int)Math.Round(value));
        var backward = NewNumberBox(_settings.PreloadBackwardCount, 0, _settings.PreloadMaximum, 1,
            value => _settings.PreloadBackwardCount = (int)Math.Round(value));
        var center = NewNumberBox(_settings.VisibleCenterPreloadCount, 0, _settings.PreloadMaximum, 1,
            value => _settings.VisibleCenterPreloadCount = (int)Math.Round(value));
        OnSetting(nameof(SettingsViewModel.PreloadForwardCount),
            () => forward.Value = _settings.PreloadForwardCount);
        OnSetting(nameof(SettingsViewModel.PreloadBackwardCount),
            () => backward.Value = _settings.PreloadBackwardCount);
        OnSetting(nameof(SettingsViewModel.VisibleCenterPreloadCount),
            () => center.Value = _settings.VisibleCenterPreloadCount);
        OnSetting(nameof(SettingsViewModel.PreloadMaximum), () =>
        {
            forward.Maximum = _settings.PreloadMaximum;
            backward.Maximum = _settings.PreloadMaximum;
            center.Maximum = _settings.PreloadMaximum;
        });

        var delayValue = WindowsSettingsCard.ValueText(Strings.Format.Milliseconds(_settings.VisibleCenterDelayMs));
        var delaySlider = NewSlider(
            PhotoViewer.Core.Settings.SettingsDocumentCodec.MinimumVisibleCenterDelayMs,
            PhotoViewer.Core.Settings.SettingsDocumentCodec.MaximumVisibleCenterDelayMs,
            PhotoViewer.Core.Settings.SettingsDocumentCodec.VisibleCenterDelayStepMs,
            _settings.VisibleCenterDelayMs,
            value => _settings.VisibleCenterDelayMs = (int)Math.Round(value));
        memorySlider.IsThumbToolTipEnabled = false;
        countSlider.IsThumbToolTipEnabled = false;
        delaySlider.IsThumbToolTipEnabled = false;
        OnSetting(nameof(SettingsViewModel.VisibleCenterDelayMs), () =>
        {
            delaySlider.Value = _settings.VisibleCenterDelayMs;
            delayValue.Text = Strings.Format.Milliseconds(_settings.VisibleCenterDelayMs);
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
            Strings.Settings.FileDecodeThreads, null, NumberBoxWithUnit(nativeThreads, ThreadUnit)));
        cacheCards.Children.Add(WindowsSettingsCard.SliderRow(Strings.Settings.FileCacheMemory, memorySlider, memoryValue));
        cacheCards.Children.Add(WindowsSettingsCard.SliderRow(Strings.Settings.FileCacheCount, countSlider, countValue));
        cacheCards.Children.Add(WindowsSettingsCard.Row(
            Strings.Settings.FilePreloadForward, null, NumberBoxWithUnit(forward, PhotoUnit)));
        cacheCards.Children.Add(WindowsSettingsCard.Row(
            Strings.Settings.FilePreloadBackward, null, NumberBoxWithUnit(backward, PhotoUnit)));
        cacheCards.Children.Add(WindowsSettingsCard.Row(
            Strings.Settings.FilePreloadCenter, null, NumberBoxWithUnit(center, PhotoUnit)));
        cacheCards.Children.Add(WindowsSettingsCard.SliderRow(Strings.Settings.FilePreloadDelay, delaySlider, delayValue));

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
