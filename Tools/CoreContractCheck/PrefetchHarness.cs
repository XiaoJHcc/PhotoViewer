using System.Reactive.Concurrency;
using System.Reflection;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.ViewModels.Main;
using PhotoViewer.ViewModels.Main.File;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// 预取规划与压力响应用例的共享夹具：真实主 VM + 注入的记录型展示解码器 + 可调预算源。
/// 只解代理、按真实展示列表顺序提交；缩略图预先入缓存，避免 P1 缩略图插队污染预取顺序观察。
/// 结束时清缓存、复原解码器/预算源/代理目标/调度并发度与恢复观察期，不把隔离状态留给后续用例。
/// </summary>
internal sealed class PrefetchHarness : IDisposable
{
    /// <summary>合成展示列表的文件数。</summary>
    public const int FileCount = 10;

    /// <summary>当前图在列表中的下标：两侧都留出 ±3 核心窗口与更远邻居。</summary>
    public const int CurrentIndex = 5;

    /// <summary>
    /// 视口上报的代理目标长边。取小值让准入估值远低于测试预算，避免并发预取因额度争抢被拒，
    /// 用例只关心规划顺序与代理档，不验证真实像素吞吐。
    /// </summary>
    public const int ProxyLongEdge = 64;

    private readonly MainViewModel _main;
    private readonly List<ImageFile> _files;
    private readonly RecordingDecoder _decoder;
    private readonly InjectionSnapshot _injection;
    private readonly FakeBudgetProvider _provider;
    private readonly object? _previousProvider;
    private readonly ProxyFitBox _previousProxyTarget;
    private readonly int _previousAlongsideParallelism;
    private readonly int _previousBackgroundParallelism;

    private static bool _uiReady;

    private static readonly FieldInfo ProviderField =
        typeof(MemoryGovernor).GetField("_provider", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("MemoryGovernor._provider 字段不存在，预取压力用例无法注入预算源。");

    private static readonly FieldInfo FilteredFilesField =
        typeof(ThumbnailListViewModel).GetField("_filteredFiles", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("ThumbnailListViewModel._filteredFiles 字段不存在，预取规划用例无法注入展示列表。");

    private static readonly FieldInfo ReturnedToNormalField =
        typeof(MemoryGovernor).GetField("_returnedToNormalAt", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("MemoryGovernor._returnedToNormalAt 字段不存在，恢复观察期无法复位。");

    private static readonly FieldInfo WasHighPressureField =
        typeof(MemoryGovernor).GetField("_wasHighPressure", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("MemoryGovernor._wasHighPressure 字段不存在，恢复观察期无法复位。");

    private static readonly FieldInfo ActiveKeysField =
        typeof(DecodeScheduler).GetField("_activeKeys", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DecodeScheduler._activeKeys 字段不存在，预取空闲等待无法确认在途工作。");

    private static readonly PropertyInfo ActiveKeysCountProperty =
        ActiveKeysField.FieldType.GetProperty("Count")
        ?? throw new InvalidOperationException("DecodeScheduler._activeKeys 缺少 Count 属性。");

    private static readonly FieldInfo QueuedField =
        typeof(DecodeScheduler).GetField("_queued", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DecodeScheduler._queued 字段不存在，预取提交诊断不可用。");

    private static readonly FieldInfo PrefetcherField =
        typeof(ThumbnailListViewModel).GetField("_bitmapPrefetcher", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("ThumbnailListViewModel._bitmapPrefetcher 字段不存在，预取轮次诊断不可用。");

    private static readonly FieldInfo AroundCtsField =
        typeof(BitmapPrefetcher).GetField("_currentAroundCts", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("BitmapPrefetcher._currentAroundCts 字段不存在，预取轮次诊断不可用。");

    private static readonly FieldInfo SchedulerGateField =
        typeof(DecodeScheduler).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DecodeScheduler._gate 字段不存在，预取诊断无法安全取快照。");

    private PrefetchHarness(string root)
    {
        _previousProxyTarget = BitmapLoader.ProxyFitTarget;
        _previousAlongsideParallelism = DecodeScheduler.MaxAlongsideParallelism;
        _previousBackgroundParallelism = DecodeScheduler.MaxBackgroundParallelism;
        _previousProvider = ProviderField.GetValue(null);
        var injection = InjectionSnapshot.Capture();
        _injection = injection;
        try
        {
            BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
            // 注入展示解码器要求缓存与在途表干净；前面的展示缓存用例同步收尾后可直接接管。
            BitmapLoader.ClearCache();
            _decoder = new RecordingDecoder();
            BitmapLoader.InitializePresentationDecoder(_decoder, _decoder);

            _provider = new FakeBudgetProvider();
            ProviderField.SetValue(null, _provider);
            ResetRecoveryHold();
            Drive(PressureLevel.Normal);

            var directory = Path.Combine(root, "prefetch-harness");
            Directory.CreateDirectory(directory);
            var fixture = Path.Combine("Fixtures", "jpeg", "color-srgb.jpg");
            _files = new List<ImageFile>(FileCount);
            for (int i = 0; i < FileCount; i++)
            {
                var path = Path.Combine(directory, i + ".jpg");
                File.Copy(fixture, path, overwrite: true);
                _files.Add(new ImageFile(new LocalFileRef(path)));
            }

            EnsureUi();
            _main = TestPlatform.CreateMainViewModel();

            // 缩略图先入缓存：切当前图时 PreloadNearbyFiles 会短路，P1 缩略图不会插到 P2 预取之前。
            foreach (var file in _files)
                BitmapLoader.StoreThumbnail(file.File.StorageId.Value, RecordingDecoder.CreateImage(8, 8));

            FilteredFilesField.SetValue(_main.FileVM.ThumbnailList, _files);
            _main.CurrentFile = null;
        }
        catch
        {
            ProviderField.SetValue(null, _previousProvider);
            injection.Restore();
            BitmapLoader.ProxyFitTarget = _previousProxyTarget;
            DecodeScheduler.MaxAlongsideParallelism = _previousAlongsideParallelism;
            DecodeScheduler.MaxBackgroundParallelism = _previousBackgroundParallelism;
            throw;
        }
    }

    /// <summary>注入 UI 调度器与 ReactiveUI 主线程调度；同一进程内只建一次。</summary>
    public static void EnsureUi()
    {
        if (_uiReady) return;
        UiDispatcher.Initialize(new InlineDispatcher());
        var reactiveBuilder = ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder();
        reactiveBuilder.WithCoreServices();
        reactiveBuilder.WithMainThreadScheduler(ImmediateScheduler.Instance);
        reactiveBuilder.BuildApp();
        _uiReady = true;
    }

    /// <summary>创建夹具；初始化失败时记失败并跳过调用方的预取断言。</summary>
    public static PrefetchHarness? Create(Checks c, string root, string item)
    {
        try
        {
            EnsureUi();
            return new PrefetchHarness(root);
        }
        catch (Exception exception)
        {
            c.Fail(item, "预取夹具初始化失败：" + exception);
            c.Skip(item, "夹具不可用");
            return null;
        }
    }

    /// <summary>记录型展示解码器：逐次记录文件名与请求长边（null = Full），不读磁盘。</summary>
    public RecordingDecoder Decoder => _decoder;

    /// <summary>性能模式推导的向后预载基准份数（按真实设置读取，避免写死期望）。</summary>
    public int ForwardLimit => _main.Settings.ResolvedPreloadForwardCount;

    /// <summary>性能模式推导的向前预载基准份数。</summary>
    public int BackwardLimit => _main.Settings.ResolvedPreloadBackwardCount;

    /// <summary>性能模式推导的列表滚动中心预载份数。</summary>
    public int VisibleCenterLimit => _main.Settings.ResolvedVisibleCenterPreloadCount;

    /// <summary>性能模式推导的列表滚动防抖延时（ms）。</summary>
    public int VisibleCenterDelayMs => _main.Settings.ResolvedVisibleCenterDelayMs;

    /// <summary>当前翻页方向（+1 向后翻 / −1 向前翻）。</summary>
    public int FlipDirection => _main.FileVM.ThumbnailList.FlipDirection;

    /// <summary>当前图切换（会按真实订阅触发一次预取；视口未就绪时该轮空跑）。</summary>
    public void SelectCurrent(int index) => _main.CurrentFile = _files[index];

    /// <summary>模拟视口上报代理目标长边。</summary>
    public void SetProxyTarget(int longEdge) => BitmapLoader.ProxyFitTarget = longEdge > 0 ? new ProxyFitBox(longEdge, longEdge) : ProxyFitBox.Empty;

    /// <summary>显式补触发一次邻居预取。</summary>
    public void Prefetch() => _main.FileVM.ThumbnailList.TriggerPrefetchAroundCurrent();

    /// <summary>切换性能模式（模拟设置页切换节能 / 平衡 / 高性能）。</summary>
    public void SetPerformanceMode(PerformanceMode mode) => _main.Settings.PerformanceMode = mode;

    /// <summary>模拟缩略图滚动停止后上报可见范围。</summary>
    public void ReportVisibleRange(int firstIndex, int lastIndex)
        => _main.FileVM.ThumbnailList.ReportVisibleRange(firstIndex, lastIndex);

    /// <summary>把预算源驱动到指定压力级别（可用比例按新阈值取典型值），结束后把可用量放回未知哨兵。</summary>
    public void Drive(PressureLevel target)
    {
        double percent = target switch
        {
            PressureLevel.Normal => 60,
            PressureLevel.Caution => 18,
            PressureLevel.Warning => 11.5,
            _ => 3,
        };

        _provider.BudgetBytes = FakeBudgetProvider.DefaultBudget;
        _provider.AvailableBytes = (long)(FakeBudgetProvider.DefaultBudget * percent / 100.0);
        for (int i = 0; i < 8 && MemoryGovernor.CurrentLevel != target; i++)
            MemoryGovernor.EvaluateNow();
        _provider.AvailableBytes = long.MaxValue;
    }

    /// <summary>清空缓存与请求记录（先等在途解码收尾，避免清缓存与入缓存竞态）。</summary>
    public async Task ResetAsync()
    {
        await WaitIdleAsync().ConfigureAwait(false);
        _decoder.Reset();
        BitmapLoader.ClearCache();
    }

    /// <summary>等到至少 <paramref name="count"/> 次解码请求（真实异步工作，短超时）。</summary>
    public async Task<bool> WaitRequestsAsync(int count, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (_decoder.Count >= count) return true;
            await Task.Delay(20).ConfigureAwait(false);
        }

        return _decoder.Count >= count;
    }

    /// <summary>等在途预留归零且 P2 队列清空（短超时，宁可继续也不挂住工具）。</summary>
    public async Task WaitIdleAsync(int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (MemoryGovernor.ReservedBytes == 0
                && DecodeScheduler.GetQueuedCount(DecodePriority.P2_Prefetch) == 0
                && SchedulerActiveKeys() == 0)
            {
                await Task.Delay(30).ConfigureAwait(false);
                if (MemoryGovernor.ReservedBytes == 0
                    && DecodeScheduler.GetQueuedCount(DecodePriority.P2_Prefetch) == 0
                    && SchedulerActiveKeys() == 0)
                    return;
            }

            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    /// <summary>调度器在队 + 在途的键数量（在调度器锁内读取，确认预取工作真正结束）。</summary>
    private static int SchedulerActiveKeys()
    {
        lock (SchedulerGateField.GetValue(null)!)
            return (int)ActiveKeysCountProperty.GetValue(ActiveKeysField.GetValue(null))!;
    }

    /// <summary>恢复观察期现场（断言失败时给出级别/时间戳/高压标记证据）。</summary>
    public static string RecoveryHoldDiagnostics()
    {
        var since = (DateTimeOffset)ReturnedToNormalField.GetValue(null)!;
        bool wasHigh = (bool)WasHighPressureField.GetValue(null)!;
        var now = DateTimeOffset.UtcNow;
        return $"level={MemoryGovernor.CurrentLevel} hold={MemoryGovernor.InRecoveryHold} "
            + $"since={since:O} now={now:O} elapsed={(now - since).TotalMilliseconds:F0}ms "
            + $"wasHigh={wasHigh} span={MemoryGovernor.RecoveryHold}";
    }

    /// <summary>缓存条目数（确认清缓存后没有残留）。</summary>
    public int CachedEntries => BitmapLoader.CurrentCacheCount;

    /// <summary>调度器在队 + 在途的键数量。</summary>
    public int ActiveSchedulerKeys => SchedulerActiveKeys();

    /// <summary>指定下标文件的代理是否仍在缓存（失败时给出跳过解码的原因）。</summary>
    public bool IsProxyCached(int index)
        => BitmapLoader.IsInCache(_files[index].File.StorageId.Value, ImageSizeClass.Proxy);

    /// <summary>当前预取轮次与提交现场（失败时区分轮次被取消与规划本身少项）。</summary>
    public string RoundDiagnostics()
    {
        var prefetcher = PrefetcherField.GetValue(_main.FileVM.ThumbnailList);
        var cts = prefetcher == null ? null : (CancellationTokenSource?)AroundCtsField.GetValue(prefetcher);
        return $"roundCancelled={cts?.IsCancellationRequested} level={MemoryGovernor.CurrentLevel} "
            + $"active={IsActiveSelf()} files={_main.FileVM.ThumbnailList.FilteredFiles.Count} "
            + $"current={_main.CurrentFile?.Name ?? "null"} {SchedulerKeysDiagnostics()}";
    }

    private static bool IsActiveSelf() => BitmapPrefetcher.IsApplicationActive;

    /// <summary>调度器当前在队/在途的键文件名（失败时区分"未提交"与"提交后被跳过"）。</summary>
    public string SchedulerKeysDiagnostics()
    {
        var names = new List<string>();
        lock (SchedulerGateField.GetValue(null)!)
        {
            if (QueuedField.GetValue(null) is System.Collections.IDictionary queued)
                names.AddRange(queued.Keys.Cast<object>().Select(key => ShortName(key.ToString()!)));
            names.AddRange(((System.Collections.IEnumerable)ActiveKeysField.GetValue(null)!)
                .Cast<object>().Select(key => ShortName(key.ToString()!)));
        }

        return "在队/在途 " + string.Join(",", names.Distinct().OrderBy(name => name));
    }

    private static string ShortName(string key)
    {
        int hash = key.IndexOf('#');
        if (hash >= 0) key = key[..hash];
        return Path.GetFileNameWithoutExtension(key);
    }

    /// <summary>清掉恢复观察期的时间戳与高压标记（用例之间隔离，不等待真实 5s）。</summary>
    public static void ResetRecoveryHold()
    {
        ReturnedToNormalField.SetValue(null, DateTimeOffset.MinValue);
        WasHighPressureField.SetValue(null, false);
    }

    public void Dispose()
    {
        try
        {
            // 预取器经静态事件长期存活：先摘掉它的当前图与列表，避免后续用例的
            // 视口就绪/压力变化再驱动一个已释放的解码现场。
            _main.CurrentFile = null;
            FilteredFilesField.SetValue(_main.FileVM.ThumbnailList, new List<ImageFile>());
            Drive(PressureLevel.Normal);
            ResetRecoveryHold();
            _decoder.Reset();
            BitmapLoader.ClearCache();
            BitmapLoader.SetRetentionRanking(Array.Empty<string>());
            _main.Dispose();
        }
        finally
        {
            ProviderField.SetValue(null, _previousProvider);
            _injection.Restore();
            BitmapLoader.ProxyFitTarget = _previousProxyTarget;
            DecodeScheduler.MaxAlongsideParallelism = _previousAlongsideParallelism;
            DecodeScheduler.MaxBackgroundParallelism = _previousBackgroundParallelism;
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

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) => Task.FromResult(func());
    }

    /// <summary>解码请求（文件名 + 请求长边；null 表示 Full）。</summary>
    public readonly record struct DecodeRequest(string Name, int? MaxLongEdge);

    public sealed class RecordingDecoder : IPresentationImageDecoder, IPresentationEncodingPolicy
    {
        private readonly object _gate = new();
        private readonly List<DecodeRequest> _requests = new();

        public int Count
        {
            get { lock (_gate) return _requests.Count; }
        }

        public IReadOnlyList<DecodeRequest> Requests
        {
            get { lock (_gate) return _requests.ToArray(); }
        }

        public void Reset()
        {
            lock (_gate) _requests.Clear();
        }

        public Task<DecodedImage?> DecodeAsync(
            IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        {
            lock (_gate) _requests.Add(new DecodeRequest(file.Name, target.FallbackMaxLongEdge));
            return Task.FromResult<DecodedImage?>(CreateImage(64, 64, encoding));
        }

        public Task<DecodedImage?> DecodeThumbnailAsync(
            IFileRef file, int minShortEdge, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(null);

        public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure) => PixelEncoding.Rgba8;

        /// <summary>确定性合成图：小尺寸避免占用真实预算，编码与请求一致以便缓存复用规则通过。</summary>
        public static DecodedImage CreateImage(int width, int height, PixelEncoding encoding = PixelEncoding.Rgba8)
        {
            int stride = width * DecodedImage.BytesPerPixel(encoding);
            var pixels = ImageBufferPool.Rent(stride * height);
            for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 7 + 11);
            return ImageBufferPool.CreateImage(pixels, width, height, stride, encoding,
                ImageColorSpace.Srgb, width, height, orientation: 1);
        }
    }

    private sealed class FakeBudgetProvider : IMemoryBudgetProvider
    {
        public const long DefaultBudget = 64L * 1024 * 1024;

        private long _budget = DefaultBudget;
        private long _available = long.MaxValue;

        public long BudgetBytes
        {
            get => Interlocked.Read(ref _budget);
            set => Interlocked.Exchange(ref _budget, value);
        }

        public long AvailableBytes
        {
            get => Interlocked.Read(ref _available);
            set => Interlocked.Exchange(ref _available, value);
        }

        public long GetBudgetBytes() => BudgetBytes;

        public long GetAvailableBytes() => AvailableBytes;

        public long GetFootprintBytes() => 0;

        public SystemMemoryInfo GetSystemMemoryInfo() => new(16L * 1024 * DefaultBudget, AvailableBytes);
    }

    /// <summary>展示解码器/编码策略/缩略图缺失预览注入的现场快照，用后按原样恢复。</summary>
    private sealed class InjectionSnapshot
    {
        private static readonly FieldInfo PresentationDecoderField =
            typeof(BitmapLoader).GetField("_presentationDecoder", BindingFlags.NonPublic | BindingFlags.Static)!;

        private static readonly FieldInfo EncodingPolicyField =
            typeof(BitmapLoader).GetField("_encodingPolicy", BindingFlags.NonPublic | BindingFlags.Static)!;

        private static readonly FieldInfo MissingPreviewDecoderField =
            typeof(ThumbnailService).GetField("_missingPreviewDecoder", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly object? _presentationDecoder = PresentationDecoderField.GetValue(null);
        private readonly object? _encodingPolicy = EncodingPolicyField.GetValue(null);
        private readonly object? _missingPreviewDecoder = MissingPreviewDecoderField.GetValue(null);

        public static InjectionSnapshot Capture() => new();

        public void Restore()
        {
            PresentationDecoderField.SetValue(null, _presentationDecoder);
            EncodingPolicyField.SetValue(null, _encodingPolicy);
            MissingPreviewDecoderField.SetValue(null, _missingPreviewDecoder);
        }
    }
}
