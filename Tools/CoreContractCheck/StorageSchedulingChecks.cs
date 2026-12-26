using System.Diagnostics;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 介质画像调度的纯规划契约：预取范围/沿 P0 深度收口、后台并发取较小者、
/// 探活周期与网络卷退避阈值，以及 revision 复核的大小精确与时间容差。
/// 协议源命中枚举元数据时不得为排序/评分开流，但禁止扫流的画像才走该快路径。
/// </summary>
internal static class StorageSchedulingChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("介质画像调度");

        PrefetchPlanChecks(c);
        BackgroundParallelismChecks(c);
        HealthCheckChecks(c);
        RevisionToleranceChecks(c);
        await PrefetchedMetadataChecksAsync(c).ConfigureAwait(false);
        await DecodeSchedulerCaseSensitivityChecksAsync(c).ConfigureAwait(false);
    }

    private static void PrefetchPlanChecks(Checks c)
    {
        var local = BitmapPrefetcher.ResolvePrefetchPlan(StorageProfile.LocalFast, 4, 3, 2);
        c.Equal("本机高速卷沿用性能模式预取份数", (4, 3), (local.Forward, local.Backward));
        c.Equal("本机高速卷沿 P0 深度跟随平衡档", 2, local.AlongsideDepth);
        c.True("本机高速卷仍允许邻居预取", local.CanPrefetch);
        c.True("本机高速卷允许长 RAW 前瞻", local.AllowLongRawLookahead);

        var localHigh = BitmapPrefetcher.ResolvePrefetchPlan(StorageProfile.LocalFast, 20, 10, 3);
        c.Equal("本机高速卷高性能沿 P0 深度为 3", 3, localHigh.AlongsideDepth);
        c.Equal("本机高速卷高性能 RAW 沿 P0 仍限 1", 1, localHigh.RawAlongsideDepth);

        var localPowerSaver = BitmapPrefetcher.ResolvePrefetchPlan(StorageProfile.LocalFast, 4, 2, 1);
        c.Equal("本机高速卷节能档沿 P0 深度为 1", 1, localPowerSaver.AlongsideDepth);
        c.True("节能档沿 P0 深度为 1 时禁用长 RAW 前瞻", !localPowerSaver.AllowLongRawLookahead);

        // 自动容量收口：前 + 后 <= max(3, 可缓存适屏张数 × 50%)
        c.Equal("容量充足时保留档位窗口", (12, 6), BitmapPrefetcher.ClampWindowToCapacity(12, 6, 100));
        c.Equal("容量未知时保留档位窗口", (12, 6), BitmapPrefetcher.ClampWindowToCapacity(12, 6, null));
        c.Equal("容量偏小时按 50% 按比例收口", (7, 3), BitmapPrefetcher.ClampWindowToCapacity(20, 10, 20));
        c.Equal("极小容量至少保底 3 张窗口", (2, 1), BitmapPrefetcher.ClampWindowToCapacity(12, 6, 2));

        var usb = BitmapPrefetcher.ResolvePrefetchPlan(StorageProfile.RemovableUsb, 5, 2, 3);
        c.Equal("USB 预取半径收口到 3", (3, 2), (usb.Forward, usb.Backward));
        c.Equal("USB 沿 P0 深度收口到 1", 1, usb.AlongsideDepth);
        c.Equal("USB RAW 沿 P0 不超介质上限", 1, usb.RawAlongsideDepth);
        c.True("USB 禁用长 RAW 前瞻以避免突破深度 1", !usb.AllowLongRawLookahead);

        var network = BitmapPrefetcher.ResolvePrefetchPlan(StorageProfile.NetworkFile, 2, 5, 3);
        c.Equal("网络盘预取半径收口到 3", (2, 3), (network.Forward, network.Backward));
        c.Equal("网络盘沿 P0 深度为 1", 1, network.AlongsideDepth);

        var remote = BitmapPrefetcher.ResolvePrefetchPlan(StorageProfile.RemoteProtocol, 5, 5, 3);
        c.Equal("协议源不允许邻居预取", (0, 0), (remote.Forward, remote.Backward));
        c.Equal("协议源沿 P0 深度为 0", 0, remote.AlongsideDepth);
        c.Equal("协议源 RAW 沿 P0 深度也为 0", 0, remote.RawAlongsideDepth);
        c.True("协议源整轮不排预取", !remote.CanPrefetch);
    }

    private static void BackgroundParallelismChecks(Checks c)
    {
        c.Equal("介质上限与设置取较小者", 2,
            BitmapPrefetcher.ResolveBackgroundParallelism(4, 2, pressureWarning: false));
        c.Equal("介质不限时沿用设置", 4,
            BitmapPrefetcher.ResolveBackgroundParallelism(4, null, pressureWarning: false));
        c.Equal("压力 Warning 固定为 1", 1,
            BitmapPrefetcher.ResolveBackgroundParallelism(8, null, pressureWarning: true));
        c.Equal("非法设置值至少保留 1 路", 1,
            BitmapPrefetcher.ResolveBackgroundParallelism(0, null, pressureWarning: false));
    }

    private static void HealthCheckChecks(Checks c)
    {
        c.Equal("本机卷探活周期取画像 3s", TimeSpan.FromSeconds(3),
            FolderAvailabilityMonitor.ResolveHealthCheckInterval(StorageProfile.LocalFast));
        c.Equal("网络卷探活周期取画像 12s", TimeSpan.FromSeconds(12),
            FolderAvailabilityMonitor.ResolveHealthCheckInterval(StorageProfile.NetworkFile));
        c.True("协议源无固定周期时不建定时探活",
            FolderAvailabilityMonitor.ResolveHealthCheckInterval(StorageProfile.RemoteProtocol) is null);
        c.True("负间隔视为关闭探活",
            FolderAvailabilityMonitor.ResolveHealthCheckInterval(StorageProfile.LocalFast with
            {
                HealthCheckInterval = TimeSpan.FromMilliseconds(-1),
            }) is null);

        c.Equal("网络卷连续 2 次失败才不可用", 2,
            FolderAvailabilityMonitor.ResolveHealthFailureThreshold(StorageProfile.NetworkFile));
        c.Equal("本地卷首次失败即不可用", 1,
            FolderAvailabilityMonitor.ResolveHealthFailureThreshold(StorageProfile.LocalFast));
        c.Equal("USB 首次失败即不可用", 1,
            FolderAvailabilityMonitor.ResolveHealthFailureThreshold(StorageProfile.RemovableUsb));
    }

    private static void RevisionToleranceChecks(Checks c)
    {
        var baseline = DateTimeOffset.Parse("2024-05-06T07:08:09Z");
        var expected = new StorageRevision(1024, baseline, "v1");

        c.True("同一修订不算修改", !StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, baseline, "v1"), TimeSpan.FromSeconds(2)));
        c.True("大小必须精确一致", StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1025, baseline, "v1"), TimeSpan.FromSeconds(2)));
        c.True("容差内的时间差异不算修改", !StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, baseline.AddSeconds(1.5), "v1"), TimeSpan.FromSeconds(2)));
        c.True("容差边界按闭区间处理", !StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, baseline.AddSeconds(2), "v1"), TimeSpan.FromSeconds(2)));
        c.True("超出容差的时间差异算修改", StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, baseline.AddSeconds(2.1), "v1"), TimeSpan.FromSeconds(2)));
        c.True("版本号不做容差比较", StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, baseline, "v2"), TimeSpan.FromSeconds(2)));
        c.True("当前修订缺失时间戳视为修改", StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, null, "v1"), TimeSpan.FromSeconds(2)));
        c.True("零容差严格比对时间", StorageRevisionTolerance.IsChanged(
            expected, new StorageRevision(1024, baseline.AddMilliseconds(1), "v1"), TimeSpan.Zero));
        c.True("预期没有任何字段时不构成约束", !StorageRevisionTolerance.IsChanged(
            new StorageRevision(null, null, null), new StorageRevision(10, baseline, "v9"), TimeSpan.Zero));
        c.True("当前修订整体缺失视为修改", StorageRevisionTolerance.IsChanged(
            expected, null, TimeSpan.FromSeconds(2)));
    }

    private static async Task PrefetchedMetadataChecksAsync(Checks c)
    {
        var capture = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Unspecified);
        var metadata = new PrefetchedPhotoMetadata(
            capture,
            CaptureSubSec: "450",
            PixelSize: new PhotoPixelSize(6000, 4000),
            CameraMake: "SONY",
            CameraModel: "ILCE-7CM2",
            ProtocolRating: new PrefetchedRating(5));

        var remote = new PrefetchedFileRef(StorageProfile.RemoteProtocol, metadata);
        var summary = await ExifLoader.LoadSortAndRatingAsync(
            remote, sidecarIndex: null, throwOnStorageFailure: true, CancellationToken.None).ConfigureAwait(false);
        c.Equal("协议评分直接进入排序摘要", 5, summary.Embedded.NumericValue);
        c.Equal("协议拍摄时间直接进入排序键", (DateTime?)capture, summary.CaptureDate);
        c.Equal("命中枚举元数据时排序/评分零开流", 0, remote.OpenCount);

        var exif = await ExifLoader.LoadExifDataAsync(
            remote, sidecarIndex: null, throwOnStorageFailure: true, CancellationToken.None).ConfigureAwait(false);
        c.Equal("协议源完整 EXIF 视图仍零开流", 0, remote.OpenCount);
        c.Equal("协议字段只填已确认的机型", "ILCE-7CM2", exif?.CameraModel);
        c.Equal("协议字段只填已确认的尺寸", (int?)6000, exif?.ImageWidth);

        var local = new PrefetchedFileRef(StorageProfile.LocalFast, metadata);
        var unreadable = await ExifLoader.LoadSortAndRatingAsync(
            local, sidecarIndex: null, throwOnStorageFailure: false, CancellationToken.None).ConfigureAwait(false);
        c.Equal("允许扫流的介质仍走文件头读取", 1, local.OpenCount);
        c.Equal("开流失败保持来源不可读而不是伪造评分", XmpRatingState.Unreadable, unreadable.Embedded.State);

        var emptyRemote = new PrefetchedFileRef(StorageProfile.RemoteProtocol, null);
        var emptySummary = await ExifLoader.LoadSortAndRatingAsync(
            emptyRemote, sidecarIndex: null, throwOnStorageFailure: true, CancellationToken.None);
        c.Equal("协议枚举缺少可选字段时仍零开流", 0, emptyRemote.OpenCount);
        c.Equal("协议缺少拍摄时间保持未知", (DateTime?)null, emptySummary.CaptureDate);
        c.Equal("协议缺少评分保持缺失", XmpRatingState.Missing, emptySummary.Embedded.State);
        var emptyExif = await ExifLoader.LoadExifDataAsync(
            emptyRemote, sidecarIndex: null, throwOnStorageFailure: true, CancellationToken.None);
        c.Equal("协议空 EXIF 视图仍零开流", 0, emptyRemote.OpenCount);
        c.Equal("协议空 EXIF 不伪造拍摄时间", (DateTime?)null, emptyExif?.DateTimeOriginal);
    }

    private static async Task DecodeSchedulerCaseSensitivityChecksAsync(Checks c)
    {
        c.Section("CACHE-05 调度去重键按序数比较");
        c.True("前置：调度器无前台遗留工作",
            await WaitUntilAsync(() => !DecodeScheduler.HasForegroundWork, 5000).ConfigureAwait(false));

        // 精确同键在途去重：第二次提交被并回原任务，只执行一次。
        var sameStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sameRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sameCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var duplicateCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sameRuns = 0;
        DecodeScheduler.Submit("provider:File.jpg#thumb", DecodePriority.P1_HighValue, async _ =>
        {
            Interlocked.Increment(ref sameRuns);
            sameStarted.TrySetResult();
            await sameRelease.Task.ConfigureAwait(false);
            sameCompleted.TrySetResult();
        });
        c.True("精确同键任务已开跑",
            await WaitUntilAsync(() => sameStarted.Task.IsCompleted, 5000).ConfigureAwait(false));
        DecodeScheduler.Submit("provider:File.jpg#thumb", DecodePriority.P1_HighValue, _ =>
        {
            duplicateCompleted.TrySetResult();
            return Task.CompletedTask;
        });
        sameRelease.TrySetResult();
        c.True("精确同键在途只执行一次",
            await WaitUntilAsync(() => sameCompleted.Task.IsCompleted, 5000).ConfigureAwait(false));
        c.True("精确同键完成后无前台遗留工作",
            await WaitUntilAsync(() => !DecodeScheduler.HasForegroundWork, 5000).ConfigureAwait(false));
        await Task.Delay(100).ConfigureAwait(false);
        c.Equal("精确同键重复提交不增加执行次数", 1, Volatile.Read(ref sameRuns));
        c.True("精确同键重复提交不触发替换工作", !duplicateCompleted.Task.IsCompleted);

        // 仅大小写不同的键是不同存储身份：各自独立排队并执行，不折叠大小写。
        var upperStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upperRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lowerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lowerRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int upperRuns = 0;
        int lowerRuns = 0;
        DecodeScheduler.Submit("provider:File.jpg#thumb", DecodePriority.P1_HighValue, async _ =>
        {
            Interlocked.Increment(ref upperRuns);
            upperStarted.TrySetResult();
            await upperRelease.Task.ConfigureAwait(false);
        });
        c.True("大小写敏感首个键已开跑",
            await WaitUntilAsync(() => upperStarted.Task.IsCompleted, 5000).ConfigureAwait(false));
        DecodeScheduler.Submit("provider:file.jpg#thumb", DecodePriority.P1_HighValue, async _ =>
        {
            Interlocked.Increment(ref lowerRuns);
            lowerStarted.TrySetResult();
            await lowerRelease.Task.ConfigureAwait(false);
        });
        upperRelease.TrySetResult();
        c.True("仅大小写不同的第二个键独立开跑",
            await WaitUntilAsync(() => lowerStarted.Task.IsCompleted, 5000).ConfigureAwait(false));
        lowerRelease.TrySetResult();
        c.True("大小写不同的两键均执行完成",
            await WaitUntilAsync(() => !DecodeScheduler.HasForegroundWork, 5000).ConfigureAwait(false));
        c.Equal("大写键执行一次", 1, Volatile.Read(ref upperRuns));
        c.Equal("小写键独立执行一次", 1, Volatile.Read(ref lowerRuns));
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(10).ConfigureAwait(false);
        }

        return condition();
    }

    private sealed class PrefetchedFileRef : IFileRef, IPrefetchedMetadataProvider
    {
        private readonly PrefetchedPhotoMetadata? _metadata;

        public PrefetchedFileRef(StorageProfile profile, PrefetchedPhotoMetadata? metadata)
        {
            Profile = profile;
            _metadata = metadata;
        }

        public string Name => "DSC0001.JPG";

        public Uri Path { get; } = new("file:///virtual/DSC0001.JPG");

        public StorageItemId StorageId => LocalStorageIdentity.FromLocalPath(Path.LocalPath);

        public StorageProfile Profile { get; }

        public int OpenCount { get; private set; }

        public string? TryGetLocalPath() => null;

        public PrefetchedPhotoMetadata? TryGetPrefetchedMetadata() => _metadata;

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
        {
            OpenCount++;
            throw new InvalidOperationException("该画像不应打开文件流");
        }

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(new StorageItemBasicProperties(
                4096, new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero)));

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(null);
    }
}
