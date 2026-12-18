using System.Reactive.Concurrency;
using PhotoViewer.Core.Design;
using PhotoViewer.Shared;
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
            RunGeometryChecks(c);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }


    private static void RunGeometryChecks(Checks c)
    {
        c.Section("FILM-01/02：胶片栏共享动画与几何单信源");
        c.Equal("动画时长取 motion.film.scroll.duration 令牌并换算为秒",
            DesignTokens.MotionFilmScrollDuration / 1000.0, FilmstripAnimation.DurationSeconds);
        c.Equal("可忽略位移阈值取 motion.film.scroll.negligibleThreshold 令牌",
            DesignTokens.MotionFilmScrollNegligibleThreshold, FilmstripAnimation.NegligibleThreshold);
        c.Equal("大档卡片宽取 film.card.width 令牌", DesignTokens.FilmCardWidth, FilmstripGeometry.CardWidth);
        c.Equal("大档卡片高取 film.card.height 令牌", DesignTokens.FilmCardHeight, FilmstripGeometry.CardHeight);
        c.Equal("相邻卡片间距取 film.card.spacing 令牌", DesignTokens.FilmCardSpacing, FilmstripGeometry.Spacing);
        c.Equal("横向列表前导内边距取 film.list.padLeft 令牌",
            DesignTokens.FilmListPadLeft, FilmstripGeometry.HorizontalPadding);
        c.Equal("列表顶部内边距取 film.list.padTop 令牌", DesignTokens.FilmListPadTop, FilmstripGeometry.TopPadding);
        c.Equal("列表底部内边距取 film.list.padBottom 令牌", DesignTokens.FilmListPadBottom,
            FilmstripGeometry.BottomPadding);
        c.True("大档步长等于卡片对应轴加显式间距",
            Near(FilmstripGeometry.Step(true), DesignTokens.FilmCardWidth + DesignTokens.FilmCardSpacing)
            && Near(FilmstripGeometry.Step(false), DesignTokens.FilmCardHeight + DesignTokens.FilmCardSpacing));
        double duration = FilmstripAnimation.DurationSeconds;
        double threshold = FilmstripAnimation.NegligibleThreshold;
        c.True("定位进度按时长归一并在区间内钳制",
            Near(FilmstripAnimation.Progress(10, 10), 0)
            && Near(FilmstripAnimation.Progress(10, 10 + duration / 2), 0.5)
            && Near(FilmstripAnimation.Progress(10, 10 + duration * 2), 1));
        c.True("位移小于阈值跳过动画，达到阈值仍需动画",
            FilmstripAnimation.IsNegligible(0, 0, threshold * 0.99, 0)
            && FilmstripAnimation.IsNegligible(0, 0, 0, threshold * 0.99)
            && !FilmstripAnimation.IsNegligible(0, 0, threshold, 0)
            && !FilmstripAnimation.IsNegligible(0, 0, 0, threshold));
        c.True("缓出曲线端点与中点单调",
            Near(FilmstripAnimation.EaseOutCubic(0), 0)
            && Near(FilmstripAnimation.EaseOutCubic(1), 1)
            && FilmstripAnimation.EaseOutCubic(0.5) > 0.5
            && Near(FilmstripAnimation.Interpolate(0, 100, 0.5), FilmstripAnimation.EaseOutCubic(0.5) * 100));
    }

    private static bool Near(double first, double second) => Math.Abs(first - second) <= 1e-6;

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
