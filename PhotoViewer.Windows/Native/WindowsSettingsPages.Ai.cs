using System;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoViewer.Core.Design;
using PhotoViewer.ViewModels.Settings;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsSettingsPages
{
    /// <summary>
    /// 分析/AI 页。AI 版是相似聚类参数、两个独立的即时计算开关与特征数据库清理；
    /// 标准版只有「分析诊断」组的「即时计算 CV」一个开关,没有相似聚类参数与清库入口(EDITION-02)。
    /// 标准版不可见的 DINO/相似参数仍原样保留在设置文档里(EDITION-06),本页不读也不写它们。
    /// </summary>
    /// <returns>页面</returns>
    private UIElement BuildAiPage()
    {
        var diagnosisGroup = new StackPanel { Spacing = WindowsWindowMetrics.SettingsCardGap };
#if PHOTOVIEWER_DINO
        var dinoImmediate = NewToggle(_settings.AnalysisImmediateCompute,
            value => _settings.AnalysisImmediateCompute = value);
        OnSetting(nameof(SettingsViewModel.AnalysisImmediateCompute),
            () => dinoImmediate.IsOn = _settings.AnalysisImmediateCompute);
        diagnosisGroup.Children.Add(WindowsSettingsCard.ToggleRow(Strings.Settings.AiImmediateDino, null, dinoImmediate));
#endif
        var cvImmediate = NewToggle(_settings.AnalysisImmediateCvCompute,
            value => _settings.AnalysisImmediateCvCompute = value);
        OnSetting(nameof(SettingsViewModel.AnalysisImmediateCvCompute),
            () => cvImmediate.IsOn = _settings.AnalysisImmediateCvCompute);
        diagnosisGroup.Children.Add(WindowsSettingsCard.ToggleRow(Strings.Settings.AiImmediateCv, null, cvImmediate));

#if PHOTOVIEWER_DINO
        var thresholdValue = WindowsSettingsCard.ValueText(
            (_settings.SimilarityThreshold * 100).ToString("0") + "%");
        var threshold = NewSlider(75, 95, 1, _settings.SimilarityThreshold * 100,
            value => _settings.SimilarityThreshold = value / 100.0);
        void RefreshThreshold()
        {
            var percent = _settings.SimilarityThreshold * 100;
            threshold.Value = percent;
            thresholdValue.Text = percent.ToString("0") + "%";
        }

        OnSetting(nameof(SettingsViewModel.SimilarityThreshold), RefreshThreshold);

        var maxResults = NewNumberBox(_settings.SimilarityMaxResults,
            SettingsViewModel.SimilarityMaxResultsMin,
            SettingsViewModel.SimilarityMaxResultsMax,
            1,
            value => _settings.SimilarityMaxResults = (int)Math.Round(value));
        OnSetting(nameof(SettingsViewModel.SimilarityMaxResults),
            () => maxResults.Value = _settings.SimilarityMaxResults);

        var clearButton = NewButton(Strings.Dialog.ClearDatabaseTitle, () => _ = ClearDatabaseAsync());
        clearButton.IsEnabled = !_settings.ClearDbBusy;
        OnSetting(nameof(SettingsViewModel.ClearDbBusy),
            () => clearButton.IsEnabled = !_settings.ClearDbBusy);

        var statusBar = new InfoBar
        {
            IsOpen = !string.IsNullOrEmpty(_settings.ClearDbStatus),
            Message = _settings.ClearDbStatus,
            Severity = InfoBarSeverity.Informational,
            IsClosable = false,
        };
        OnSetting(nameof(SettingsViewModel.ClearDbStatus), () =>
        {
            statusBar.Message = _settings.ClearDbStatus;
            statusBar.IsOpen = !string.IsNullOrEmpty(_settings.ClearDbStatus);
        });

        var clearRow = WindowsSettingsCard.Row(
            Strings.Dialog.ClearDatabaseCardTitle,
            null,
            clearButton);

        var similarityGroup = new StackPanel { Spacing = WindowsWindowMetrics.SettingsCardGap };
        similarityGroup.Children.Add(WindowsSettingsCard.SliderRow(Strings.Settings.AiThreshold, threshold, thresholdValue));
        similarityGroup.Children.Add(WindowsSettingsCard.Row(
            Strings.Settings.AiMaxResults, null, NumberBoxWithUnit(maxResults, PhotoUnit)));

        var databaseGroup = new StackPanel { Spacing = WindowsWindowMetrics.SettingsCardGap };
        databaseGroup.Children.Add(clearRow);
        databaseGroup.Children.Add(statusBar);

        return Page(
            Strings.Settings.CategoryAi,
            WindowsSettingsCard.SectionHeader(Strings.Settings.AiSimilarityGroup),
            similarityGroup,
            WindowsSettingsCard.SectionHeader(Strings.Settings.AiDiagnosisGroup),
            diagnosisGroup,
            WindowsSettingsCard.SectionHeader(Strings.Settings.AiDatabaseGroup),
            databaseGroup);
#else
        return Page(
            Strings.Settings.CategoryAi,
            WindowsSettingsCard.SectionHeader(Strings.Settings.AiDiagnosisGroup),
            diagnosisGroup);
#endif
    }

#if PHOTOVIEWER_DINO
    /// <summary>清库:ContentDialog 确认后走共享两段确认命令。</summary>
    /// <returns>任务</returns>
    private async Task ClearDatabaseAsync()
    {
        if (_settings.ClearDbBusy)
        {
            return;
        }

        var root = Root;
        if (root == null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = Strings.Dialog.ClearDatabaseTitle,
            Content = Strings.Dialog.ClearDatabaseBody,
            PrimaryButtonText = Strings.Dialog.ClearDatabaseConfirm,
            CloseButtonText = Strings.Dialog.Cancel,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        // SETTINGS-10：已有系统确认对话框，直接调用共享“已确认”入口，不进入不可见的 arm 态。
        await _settings.ClearFeatureDatabaseConfirmedAsync();
    }
#endif
}
