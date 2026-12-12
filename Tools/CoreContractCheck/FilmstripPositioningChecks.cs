using System.Reactive.Concurrency;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using ReactiveUI;
using ReactiveUI.Builder;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

internal static class FilmstripPositioningChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("FILM-01：用户列表投影定位");
        UiDispatcher.Initialize(new InlineDispatcher());
        var reactiveBuilder = RxAppBuilder.CreateReactiveUIBuilder();
        reactiveBuilder.WithCoreServices();
        reactiveBuilder.WithMainThreadScheduler(ImmediateScheduler.Instance);
        reactiveBuilder.BuildApp();

        try
        {
            var directory = Path.Combine(root, "filmstrip-positioning");
            Directory.CreateDirectory(directory);
            foreach (var name in new[] { "c.jpg", "a.jpg", "b.jpg" })
                File.Copy("Fixtures/jpeg/color-srgb.jpg", Path.Combine(directory, name));

            using var main = TestPlatform.CreateMainViewModel();
            await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
            var list = main.FileVM.ThumbnailList;
            var filter = main.FileVM.FilterBar;
            var requests = 0;
            list.ScrollToCurrentRequested += () => requests++;

            c.Equal("打开后列表已提交", 3, list.FilteredFiles.Count);

            filter.SortMode = SortMode.Name;
            c.Equal("排序键变化定位一次", 1, requests);
            filter.SortMode = SortMode.Name;
            c.Equal("重复排序键不定位", 1, requests);
            filter.SortOrder = SortOrder.Descending;
            c.Equal("排序方向变化定位一次", 2, requests);

            filter.SelectOnlyRatingFilter("Eq3");
            c.Equal("星级筛选变化定位一次", 3, requests);
            filter.SelectOnlyRatingFilter("Eq3");
            c.Equal("重复星级条件不定位", 3, requests);
            filter.SelectOnlyRatingFilter("All");
            c.Equal("恢复全部定位一次", 4, requests);

            list.RefreshFilters(main.CurrentFile);
            list.ApplyFilter();
            c.Equal("评分与后台重算不定位", 4, requests);

            main.Settings.SameNameAsOnePhoto = !main.Settings.SameNameAsOnePhoto;
            c.Equal("同名合并设置定位一次", 5, requests);
            main.Settings.MoveFileFormat(0, 1);
            c.Equal("格式优先级变化定位一次", 6, requests);

            var snapshot = main.Settings.CreateSnapshot();
            main.Settings.ApplySnapshot(snapshot with
            {
                SameNameAsOnePhoto = !snapshot.SameNameAsOnePhoto,
                FileFormats = snapshot.FileFormats.SetItem(
                    0, snapshot.FileFormats[0] with { IsEnabled = !snapshot.FileFormats[0].IsEnabled }),
            });
            c.Equal("同批格式与同名变化只定位一次", 7, requests);
            main.Settings.ApplySnapshot(main.Settings.CreateSnapshot());
            c.Equal("相同设置快照不定位", 7, requests);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public IScheduler MainThreadScheduler { get; } = ImmediateScheduler.Instance;
        public bool CheckAccess() => true;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(func());
    }
}
