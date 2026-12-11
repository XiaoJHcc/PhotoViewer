using System.Collections.Concurrent;
using System.Reflection;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;
using PhotoViewer.Shared;

namespace CoreContractCheck;

/// <summary>
/// FitExact 共享层契约：适应区像素框按单图显示朝向解析长边、±1px 平台取整容差、
/// 适应区目标原子发布与在途键、整像素吸附几何，以及设置页 3:2 适屏像素口径。
/// 只注入合成解码器，不读真实图像；结束时清缓存并复原注入状态与代理目标。
/// </summary>
internal static class ProxyFitExactChecks
{
    private static readonly byte[] IccProfile = [0x11, 0x22, 0x33, 0x44];

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("代理适应区与整像素吸附");
        CheckProxyFitBoxMath(c);
        CheckProxyDecodeTargetMath(c);

        UiDispatcher.Initialize(new InlineDispatcher());
        var injection = DecoderInjection.Capture();
        var previousFitTarget = BitmapLoader.ProxyFitTarget;
        var decoder = new FitDecoder();
        var policy = new FitEncodingPolicy();
        try
        {
            BitmapLoader.ClearCache();
            BitmapLoader.InitializePresentationDecoder(decoder, policy);
            CheckProxyTargetPublication(c);
            await CheckFitReuseAsync(c, root, decoder);
            await CheckRoundingToleranceAsync(c, root, decoder);
            await CheckInFlightFitKeyAsync(c, root, decoder);
            await CheckInFlightResultRecheckAsync(c, root, decoder);
            CheckSessionViewportPublishesFitBox(c);
        }
        finally
        {
            BitmapLoader.ClearCache();
            BitmapLoader.ProxyFitTarget = previousFitTarget;
            injection.Restore();
        }

        CheckPhotoRenderSnap(c);
    }

    private static void CheckProxyFitBoxMath(Checks c)
    {
        c.Equal("无效框长边为 0", 0, ProxyFitBox.Empty.LongEdge);
        c.Equal("无效框按 3:2 估 0 像素", 0L, ProxyFitBox.Empty.Estimate3By2Pixels());
        c.Equal("无效框解析长边为 null", (int?)null, ProxyFitBox.Empty.ResolveMaxLongEdge(4000, 3000));

        var wide = new ProxyFitBox(2000, 1000);
        c.Equal("横图 3000×2000 适配 2000×1000 长边", (int?)1500, wide.ResolveMaxLongEdge(3000, 2000));
        c.Equal("竖图 2000×3000 适配 2000×1000 长边", (int?)1000, wide.ResolveMaxLongEdge(2000, 3000));
        c.Equal("EXIF 6 交换宽高后适配长边", (int?)1000, wide.ResolveMaxLongEdge(3000, 2000, orientation: 6));
        c.Equal("EXIF 8 交换宽高后适配长边", (int?)1000, wide.ResolveMaxLongEdge(3000, 2000, orientation: 8));
        c.Equal("源图小于适应区不缩小", (int?)null, wide.ResolveMaxLongEdge(800, 600));
        c.Equal("源尺寸未知返回 null", (int?)null, wide.ResolveMaxLongEdge(0, 600));

        c.Equal("2560×1239 按 3:2 取两种朝向较大者", 2_302_682L, new ProxyFitBox(2560, 1239).Estimate3By2Pixels());
        c.Equal("1206×2082 按竖图适配", 2_181_654L, new ProxyFitBox(1206, 2082).Estimate3By2Pixels());
        c.Equal("超大适应区封顶 3300 万", 33_000_000L, new ProxyFitBox(8000, 6000).Estimate3By2Pixels());
    }

    private static void CheckProxyDecodeTargetMath(Checks c)
    {
        c.True("默认目标为全分辨率", ProxyDecodeTarget.Full.IsFull);
        c.Equal("全分辨率无回退长边", (int?)null, ProxyDecodeTarget.Full.FallbackMaxLongEdge);
        c.Equal("旧长边口径解析：源图小于上限不缩小", (int?)null, ProxyDecodeTarget.LongEdge(4000).ResolveMaxLongEdge(1200, 800));
        c.Equal("旧长边口径解析：超上限截到长边", (int?)4000, ProxyDecodeTarget.LongEdge(4000).ResolveMaxLongEdge(5000, 3000));
        var fit = ProxyDecodeTarget.Fit(2000, 1000);
        c.True("适应区目标非全分辨率", !fit.IsFull && fit.HasFitBox);
        c.Equal("适应区目标回退长边为框长边", (int?)2000, fit.FallbackMaxLongEdge);
        c.Equal("适应区目标按显示朝向解析", (int?)1000, fit.ResolveMaxLongEdge(2000, 3000));

        c.Equal("ProxyTo 归一成长边目标", ProxyDecodeTarget.LongEdge(1500), DecodeSizeHint.ProxyTo(1500).ToDecodeTarget());
        c.Equal("ProxyFit 归一成适应区目标", ProxyDecodeTarget.Fit(1600, 900), DecodeSizeHint.ProxyFit(1600, 900).ToDecodeTarget());
        c.True("Full 提示归一成全分辨率", DecodeSizeHint.Full.ToDecodeTarget().IsFull);
        c.True("无代理目标的 Proxy 提示退化为全分辨率",
            new DecodeSizeHint(ImageSizeClass.Proxy, 0).ToDecodeTarget().IsFull);
    }

    private static void CheckProxyTargetPublication(Checks c)
    {
        int ready = 0;
        void OnReady() => Interlocked.Increment(ref ready);

        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ProxyTargetReady += OnReady;
        try
        {
            var box = new ProxyFitBox(1200, 800);
            BitmapLoader.ProxyFitTarget = box;
            c.Equal("首次有效框触发 ProxyTargetReady", 1, ready);
            c.Equal("按发布值读回完整宽高", box, BitmapLoader.ProxyFitTarget);
            c.Equal("打包字段宽在高 32 位", ((long)1200 << 32) | 800u, ReadPackedTarget());

            BitmapLoader.ProxyFitTarget = new ProxyFitBox(900, 700);
            c.Equal("已有效再发布不重复触发事件", 1, ready);
            c.Equal("有效框更新宽高", new ProxyFitBox(900, 700), BitmapLoader.ProxyFitTarget);

            BitmapLoader.ProxyTargetLongEdge = 3840;
            c.Equal("旧单值口径按正方形框发布", new ProxyFitBox(3840, 3840), BitmapLoader.ProxyFitTarget);
            c.Equal("旧单值口径读回长边", 3840, BitmapLoader.ProxyTargetLongEdge);

            BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
            BitmapLoader.ProxyFitTarget = new ProxyFitBox(640, 480);
            c.Equal("清空后重新有效再次触发事件", 2, ready);

            var first = new ProxyFitBox(1000, 500);
            var second = new ProxyFitBox(2000, 900);
            bool torn = false;
            var writer = Task.Run(() =>
            {
                for (int i = 0; i < 200_000; i++)
                    BitmapLoader.ProxyFitTarget = (i & 1) == 0 ? first : second;
            });
            var reader = Task.Run(() =>
            {
                for (int i = 0; i < 200_000; i++)
                {
                    var observed = BitmapLoader.ProxyFitTarget;
                    if (observed != first && observed != second)
                    {
                        torn = true;
                        break;
                    }
                }
            });
            Task.WaitAll(writer, reader);
            c.True("并发读写只看到完整框，不见宽高撕裂", !torn);
        }
        finally
        {
            BitmapLoader.ProxyTargetReady -= OnReady;
        }
    }

    private static long ReadPackedTarget()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var field = typeof(BitmapLoader).GetField("_proxyFitTargetPacked", flags)
            ?? throw new InvalidOperationException("BitmapLoader._proxyFitTargetPacked 字段不存在");
        return (long)field.GetValue(null)!;
    }

    private static async Task CheckFitReuseAsync(Checks c, string root, FitDecoder decoder)
    {
        const string name = "fit-reuse.jpg";
        decoder.Sources[name] = (4000, 3000);
        var file = new LocalFileRef(Path.Combine(root, name));
        var small = DecodeSizeHint.ProxyFit(new ProxyFitBox(1000, 800));

        var warm = await BitmapLoader.GetBitmapAsync(file, small, DecodePriority.P0_Current, CancellationToken.None);
        int calls = decoder.Calls;
        c.True("适应区首解产物按显示朝向适配 1000 长边", warm is { Width: 1000, Height: 750 });

        var same = await BitmapLoader.GetBitmapAsync(file, small, DecodePriority.P0_Current, CancellationToken.None);
        c.True("同适应区命中同一实例", ReferenceEquals(warm, same));
        c.Equal("同适应区不重复解码", calls, decoder.Calls);

        var shrink = DecodeSizeHint.ProxyFit(new ProxyFitBox(900, 720));
        var reused = await BitmapLoader.GetBitmapAsync(file, shrink, DecodePriority.P0_Current, CancellationToken.None);
        c.True("适应区变小复用已有更大代理", ReferenceEquals(warm, reused));
        c.Equal("适应区变小不重解", calls, decoder.Calls);

        var grow = DecodeSizeHint.ProxyFit(new ProxyFitBox(1500, 1200));
        var grown = await BitmapLoader.GetBitmapAsync(file, grow, DecodePriority.P0_Current, CancellationToken.None);
        c.True("适应区变大重解到 1500 长边", grown is { Width: 1500, Height: 1125 });
        c.Equal("适应区变大只重解一次", calls + 1, decoder.Calls);

        var shrinkAgain = DecodeSizeHint.ProxyFit(new ProxyFitBox(800, 640));
        var reusedAgain = await BitmapLoader.GetBitmapAsync(file, shrinkAgain, DecodePriority.P0_Current, CancellationToken.None);
        c.True("再切小适应区继续复用更大代理", ReferenceEquals(grown, reusedAgain));
        c.Equal("再切小适应区不重解", calls + 1, decoder.Calls);

        same?.Release();
        reused?.Release();
        grown?.Release();
        reusedAgain?.Release();
        warm?.Release();
    }

    private static async Task CheckRoundingToleranceAsync(Checks c, string root, FitDecoder decoder)
    {
        var hint = DecodeSizeHint.ProxyFit(new ProxyFitBox(1000, 800));

        const string toleranceName = "fit-rounding-1px.jpg";
        decoder.Sources[toleranceName] = (4000, 3000);
        decoder.LongEdgeAdjustment = -1;
        var toleranceFile = new LocalFileRef(Path.Combine(root, toleranceName));
        var tolerated = await BitmapLoader.GetBitmapAsync(toleranceFile, hint, DecodePriority.P0_Current, CancellationToken.None);
        int calls = decoder.Calls;
        c.True("平台取整少 1px 的代理仍按目标产出", tolerated is { Width: 999 });
        var toleratedAgain = await BitmapLoader.GetBitmapAsync(toleranceFile, hint, DecodePriority.P0_Current, CancellationToken.None);
        c.True("±1px 取整容差复用同一实例", ReferenceEquals(tolerated, toleratedAgain));
        c.Equal("±1px 取整容差不重复解码", calls, decoder.Calls);

        const string gapName = "fit-rounding-2px.jpg";
        decoder.Sources[gapName] = (4000, 3000);
        decoder.LongEdgeAdjustment = 0;
        decoder.FirstCallLongEdge = 998;
        var gapFile = new LocalFileRef(Path.Combine(root, gapName));
        var regrown = await BitmapLoader.GetBitmapAsync(gapFile, hint, DecodePriority.P0_Current, CancellationToken.None);
        c.True("少 2px 的代理不满足目标并按目标重解", regrown is { Width: 1000 });
        c.Equal("少 2px 时确实重解一次", calls + 2, decoder.Calls);

        tolerated?.Release();
        toleratedAgain?.Release();
        regrown?.Release();
    }

    private static async Task CheckInFlightFitKeyAsync(Checks c, string root, FitDecoder decoder)
    {
        const string name = "fit-inflight.jpg";
        decoder.Sources[name] = (4000, 3000);
        var file = new LocalFileRef(Path.Combine(root, name));
        var hint = DecodeSizeHint.ProxyFit(new ProxyFitBox(1000, 800));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        decoder.Gate = gate;
        decoder.Started = started;

        int before = decoder.Calls;
        var first = BitmapLoader.GetBitmapAsync(file, hint, DecodePriority.P0_Current, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var expectedKey = file.StorageId.Value + "#fit1000x800";
        c.True("适应区在途键为 #fit宽x高", InFlightKeys().Contains(expectedKey),
            "在途键：" + string.Join(",", InFlightKeys()));

        var second = BitmapLoader.GetBitmapAsync(file, hint, DecodePriority.P0_Current, CancellationToken.None);
        await Task.Delay(100);
        c.Equal("同适应区请求合并到同一条在途解码", before + 1, decoder.Calls);

        gate.SetResult();
        var imageA = await first;
        var imageB = await second;
        c.True("合并请求返回同一产物实例", ReferenceEquals(imageA, imageB));
        imageA?.Release();
        imageB?.Release();
        decoder.Gate = null;
        decoder.Started = null;
    }

    private static async Task CheckInFlightResultRecheckAsync(Checks c, string root, FitDecoder decoder)
    {
        const string name = "fit-recheck.jpg";
        decoder.Sources[name] = (4000, 3000);
        var file = new LocalFileRef(Path.Combine(root, name));
        var hint = DecodeSizeHint.ProxyFit(new ProxyFitBox(1000, 800));
        decoder.FirstCallLongEdge = 400;
        int before = decoder.Calls;

        var image = await BitmapLoader.GetBitmapAsync(file, hint, DecodePriority.P0_Current, CancellationToken.None);
        c.True("在途结果不满足目标时复核后按目标重解", image is { Width: 1000, Height: 750 });
        c.Equal("复核拒绝小产物并补解一次", before + 2, decoder.Calls);
        image?.Release();
    }

    private static void CheckSessionViewportPublishesFitBox(Checks c)
    {
        var previous = BitmapLoader.ProxyFitTarget;
        try
        {
            using var session = new PhotoLoadSession();
            session.UpdateViewport(1001.2, 700.4, needsFull: false);
            c.Equal("视口框按物理像素 ceil 发布", new ProxyFitBox(1002, 701), BitmapLoader.ProxyFitTarget);

            session.UpdateViewport(0, 700, needsFull: false);
            c.Equal("任一维 <1 时忽略视口上报", new ProxyFitBox(1002, 701), BitmapLoader.ProxyFitTarget);
        }
        finally
        {
            BitmapLoader.ProxyFitTarget = previous;
        }
    }

    private static void CheckPhotoRenderSnap(Checks c)
    {
        var exact = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 1000, 800, 500, 400, isFit: true, textureWidthPx: 1000, textureHeightPx: 800, orientation: 1);
        c.True("Fit 态 1:1 纹理吸附到目标原点",
            exact is { Left: 0, Top: 0, Width: 1000, Height: 800, Snapped: true });

        var oddCenter = PhotoRenderSnap.ComputeDrawRectPixels(
            2000, 1600, 999, 799, 1000, 800, isFit: true, textureWidthPx: 999, textureHeightPx: 799, orientation: 1);
        c.True("奇数中心半像素吸附到整像素",
            oddCenter is { Left: 500, Top: 400, Width: 999, Height: 799, Snapped: true });

        var rotated = PhotoRenderSnap.ComputeDrawRectPixels(
            800, 1000, 800, 1000, 400, 500, isFit: true, textureWidthPx: 1000, textureHeightPx: 800, orientation: 6);
        c.True("EXIF 6 按显示朝向吸附（纹理宽高互换）",
            rotated is { Left: 0, Top: 0, Width: 800, Height: 1000, Snapped: true });

        var fullTexture = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 1000, 750, 500, 400, isFit: true, textureWidthPx: 4000, textureHeightPx: 3000, orientation: 1);
        c.True("Full 纹理尺寸不符不吸附",
            fullTexture is { Snapped: false, Left: 0, Top: 25, Width: 1000, Height: 750 });

        var smallTexture = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 1000, 750, 500, 400, isFit: true, textureWidthPx: 400, textureHeightPx: 300, orientation: 1);
        c.True("小图被放大绘制时不吸附", smallTexture is { Snapped: false, Width: 1000, Height: 750 });

        var notFit = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 1000, 800, 500, 400, isFit: false, textureWidthPx: 1000, textureHeightPx: 800, orientation: 1);
        c.True("非 Fit 态不吸附", notFit is { Snapped: false, Left: 0, Top: 0, Width: 1000, Height: 800 });

        var sizeMismatch = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 997, 800, 500, 400, isFit: true, textureWidthPx: 1000, textureHeightPx: 800, orientation: 1);
        c.True("尺寸误差超过 2px 不吸附", sizeMismatch is { Snapped: false, Left: 1.5, Width: 997 });

        var noTexture = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 1000, 800, 500, 400, isFit: true, textureWidthPx: 0, textureHeightPx: 0, orientation: 1);
        c.True("无纹理不吸附", noTexture is { Snapped: false });

        var edge = PhotoRenderSnap.ComputeDrawRectPixels(
            1000, 800, 800, 600, 900, 700, isFit: true, textureWidthPx: 800, textureHeightPx: 600, orientation: 1);
        c.True("吸附后夹取到目标区域边缘",
            edge is { Left: 200, Top: 200, Width: 800, Height: 600, Snapped: true });
    }

    private static List<string> InFlightKeys()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var field = typeof(BitmapLoader).GetField("_inFlight", flags)
            ?? throw new InvalidOperationException("BitmapLoader._inFlight 字段不存在");
        var dictionary = field.GetValue(null)!;
        var keys = (System.Collections.IEnumerable)dictionary.GetType().GetProperty("Keys")!.GetValue(dictionary)!;
        var result = new List<string>();
        foreach (var key in keys)
            if (key is string text) result.Add(text);
        return result;
    }

    /// <summary>合成适应区解码器：按目标解析出的长边等比缩小源图，并保留完整源尺寸与方向元数据。</summary>
    private sealed class FitDecoder : IPresentationImageDecoder
    {
        private readonly ConcurrentDictionary<string, int> _callsByFile = new(StringComparer.Ordinal);
        private int _calls;

        public Dictionary<string, (int Width, int Height)> Sources { get; } = new(StringComparer.Ordinal);

        /// <summary>每次产物长边的统一偏移，用于模拟平台取整。</summary>
        public int LongEdgeAdjustment { get; set; }

        /// <summary>下一次解码强制产出的长边（消费一次），用于构造不合规产物。</summary>
        public int? FirstCallLongEdge { get; set; }

        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource? Started { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public Task<DecodedImage?> DecodeAsync(
            IFileRef file, int? maxLongEdge, PixelEncoding encoding, CancellationToken cancellationToken)
            => DecodeAsync(file,
                maxLongEdge is { } edge ? ProxyDecodeTarget.LongEdge(edge) : ProxyDecodeTarget.Full,
                encoding, cancellationToken);

        public async Task<DecodedImage?> DecodeAsync(
            IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            int fileCall = _callsByFile.AddOrUpdate(file.Name, 1, static (_, previous) => previous + 1);
            Started?.TrySetResult();
            if (Gate is { } gate) await gate.Task.ConfigureAwait(false);

            var (sourceWidth, sourceHeight) = Sources.TryGetValue(file.Name, out var source) ? source : (1200, 800);
            int sourceLongEdge = Math.Max(sourceWidth, sourceHeight);
            int longEdge = target.ResolveMaxLongEdge(sourceWidth, sourceHeight, orientation: 1) ?? sourceLongEdge;
            if (fileCall == 1 && FirstCallLongEdge is { } forced)
            {
                longEdge = forced;
                FirstCallLongEdge = null;
            }
            longEdge = Math.Clamp(longEdge + LongEdgeAdjustment, 1, sourceLongEdge);

            var (width, height) = ScaleToLongEdge(sourceWidth, sourceHeight, longEdge);
            return CreateImage(width, height, sourceWidth, sourceHeight, encoding);
        }

        public Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken)
            => Task.FromResult<DecodedImage?>(null);

        private static (int Width, int Height) ScaleToLongEdge(int sourceWidth, int sourceHeight, int longEdge)
        {
            int sourceLongEdge = Math.Max(sourceWidth, sourceHeight);
            if (sourceLongEdge <= longEdge) return (sourceWidth, sourceHeight);
            double scale = (double)longEdge / sourceLongEdge;
            return (Math.Max(1, (int)Math.Round(sourceWidth * scale)),
                Math.Max(1, (int)Math.Round(sourceHeight * scale)));
        }
    }

    private static DecodedImage CreateImage(
        int width, int height, int sourceWidth, int sourceHeight, PixelEncoding encoding)
    {
        int stride = width * DecodedImage.BytesPerPixel(encoding);
        var pixels = ImageBufferPool.Rent(stride * height);
        for (int i = 0; i < stride * height; i++) pixels[i] = (byte)(i * 5 + 3);
        return ImageBufferPool.CreateImage(pixels, width, height, stride, encoding,
            ImageColorSpace.DisplayP3, sourceWidth, sourceHeight, orientation: 1, iccProfile: IccProfile);
    }

    private sealed class FitEncodingPolicy : IPresentationEncodingPolicy
    {
        public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure) => PixelEncoding.Rgba8;
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public System.Reactive.Concurrency.IScheduler MainThreadScheduler { get; } =
            System.Reactive.Concurrency.ImmediateScheduler.Instance;

        public bool CheckAccess() => true;

        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) =>
            Task.FromResult(func());
    }

    /// <summary>BitmapLoader / ThumbnailService 注入状态快照，结束时按原样恢复。</summary>
    private sealed class DecoderInjection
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

        public static DecoderInjection Capture() => new();

        public void Restore()
        {
            PresentationDecoderField.SetValue(null, _presentationDecoder);
            EncodingPolicyField.SetValue(null, _encodingPolicy);
            MissingPreviewDecoderField.SetValue(null, _missingPreviewDecoder);
        }
    }
}
