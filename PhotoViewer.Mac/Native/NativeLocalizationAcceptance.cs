using PhotoViewer.Core.Design;

namespace PhotoViewer.Mac.Native;

internal static class NativeLocalizationAcceptance
{
    internal static async Task RunAsync(MacMainWindow main, MacNativeSettingsPresenter presenter, string output)
    {
        string originalLanguage = main.Main.Settings.Language;
        try
        {
            presenter.TryPresent(main.Main.Settings);
            presenter.ShowCategory(1);
            await Task.Delay(250);
            int englishIndex = LanguageIndex(presenter, "en-US");
            presenter.ApplyAction($"{{\"type\":\"setInt\",\"key\":\"control.language\",\"intValue\":{englishIndex}}}");
            Require(presenter.WorkingSettings.Language == "en-US", "语言动作未更新工作副本");
            Require(main.Main.Settings.Language == originalLanguage, "语言编辑提前影响源设置");

            await presenter.CloseWindowAsync();
            await Task.Delay(300);
            Require(main.Main.Settings.Language == "en-US", "关闭设置未提交英文");
            Require(StringCatalog.CurrentLocale == "en-US", "共享运行时未切到英文");
            Require(Strings.Settings.Title == "Settings", "设置标题未切到英文");
            Require(main.Main.Settings.Hotkeys[0].Name == "Open File", "主屏命令目录未切到英文");
            Require(main.Main.FileVM.FilterBar.SortModes[0].DisplayName == "Name", "筛选目录未切到英文");
            Require(MacSymbols.Get("textformat").Locale?.LocaleIdentifier == "en",
                "按文件名图标未固定拉丁变体（en）");
            var contextTitles = main.Photo.Menu?.Items
                .Where(item => !item.IsSeparatorItem)
                .Select(item => item.Title)
                .ToArray() ?? [];
            Require(contextTitles.SequenceEqual(
            [
                "Open File…",
                "Open Folder…",
                "Filmstrip",
                "Analysis",
                "Toolbar",
                "Dehaze",
                "Tools…",
                "Settings…",
            ]), $"右键菜单未即时切到英文：{string.Join(", ", contextTitles)}");

            presenter.TryPresent(main.Main.Settings);
            presenter.ShowCategory(1);
            await Task.Delay(250);
            var state = presenter.BuildState();
            Require(state.Title == "Layout & Controls", "重开设置未使用英文分类标题");
            Require(state.Control.LanguageOptions.Count == 3, "语言选项数量错误");
            Require(state.Control.LanguageIndex == englishIndex, "重开设置未恢复英文选择");

            await File.WriteAllLinesAsync(Path.Combine(output, "localization-checks.txt"),
            [
                "PASS language draft isolation",
                "PASS English commit on settings close",
                "PASS main commands and filters refresh in English",
                "PASS English selection restored on settings reopen",
            ]);
        }
        finally
        {
            if (!presenter.IsPresenting) presenter.TryPresent(main.Main.Settings);
            presenter.WorkingSettings.Language = originalLanguage;
            await presenter.CloseWindowAsync();
            await Task.Delay(200);
        }
    }

    private static int LanguageIndex(MacNativeSettingsPresenter presenter, string locale)
        => presenter.WorkingSettings.LanguageOptions
            .Select((option, index) => (option, index))
            .First(item => item.option.Value == locale).index;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
