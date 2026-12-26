using PhotoViewer.Core.AI;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.Main;

namespace CoreContractCheck;

/// <summary>
/// 展示缓存跨档复用：Full 请求在 Full 档未命中时复用代理档"实际已达源分辨率"的产物，
/// 并覆盖小代理、单维不足、编码布局与保真度不符等边界。
/// 只在进程早期运行：注入自己的展示解码器/编码策略，结束时清缓存并恢复注入前的状态。
/// </summary>
internal static class PresentationCacheChecks
{
    private static readonly byte[] IccProfile = [0x01, 0x02, 0x03, 0x04];

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("展示缓存跨档复用");
        UiDispatcher.Initialize(new InlineDispatcher());
        var injection = PresentationInjection.Capture();
        var decoder = new SyntheticPresentationDecoder();
        var policy = new SwitchableEncodingPolicy(PixelEncoding.Rgba8, PixelEncoding.Rgba8);
        BitmapLoader.ClearCache();
        try
        {
            BitmapLoader.InitializePresentationDecoder(decoder, policy);
            await CheckAsyncFullReuseAsync(c, root, decoder);
            await CheckSyncFullReuseAsync(c, root, decoder);
            await CheckRejectionsAsync(c, root, decoder, policy);
            await CheckLoadSessionAsync(c, root, decoder);
            await CheckEnhancedSessionAsync(c, root, decoder);
            await CheckExternalRevisionAndEpochAsync(c, root, decoder);
            await CheckBoundedTrackingScaleAsync(c, root, decoder);
            await CheckSessionRevisionTrackingAsync(c, root, decoder);
            await CheckUninjectedCompatAsync(c, root, injection);
        }
        finally
        {
            BitmapLoader.ClearCache();
            injection.Restore();
        }
    }

    /// <summary>异步 Full 请求复用已达源分辨率的代理：实例同一、不再解码、不建 Full 条目、元数据与像素原样。</summary>
    private static async Task CheckAsyncFullReuseAsync(Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string name = "async-reuse.jpg";
        decoder.Sources[name] = (1200, 800);
        var file = new LocalFileRef(Path.Combine(root, name));

        var proxy = await BitmapLoader.GetBitmapAsync(
            file, DecodeSizeHint.ProxyTo(2000), DecodePriority.P0_Current, CancellationToken.None);
        var callsAfterProxy = decoder.Calls;
        c.True("代理请求按源尺寸产出（解码器不放大）", proxy is { Width: 1200, Height: 800 });
        c.True("代理产物已入 Proxy 档", BitmapLoader.IsInCache(file.StorageId.Value, ImageSizeClass.Proxy));
        if (proxy == null) return;

        var pixels = proxy.Pixels.ToArray();
        var full = await BitmapLoader.GetBitmapAsync(file, DecodePriority.P0_Current, CancellationToken.None);
        c.True("Full 请求复用同一代理实例", ReferenceEquals(proxy, full));
        c.Equal("Full 请求未再解码", callsAfterProxy, decoder.Calls);
        c.True("未额外创建 Full 档条目", !BitmapLoader.IsInCache(file.StorageId.Value, ImageSizeClass.Full));
        c.True("复用产物保留源尺寸", full is { SourceWidth: 1200, SourceHeight: 800 });
        c.True("复用产物保留色彩标签与 ICC",
            full != null && full.ColorSpace == ImageColorSpace.DisplayP3 && full.IccProfile.Span.SequenceEqual(IccProfile));
        if (full != null) c.Bytes("复用产物有效像素未被复制/改写", pixels, full.Pixels);

        var again = await BitmapLoader.GetBitmapAsync(file, DecodePriority.P0_Current, CancellationToken.None);
        c.True("后续 Full 请求继续复用同一实例", ReferenceEquals(proxy, again));
        c.Equal("后续 Full 请求仍不重解", callsAfterProxy, decoder.Calls);

        again?.Release();
        full?.Release();
        proxy.Release();
        c.True("归还调用方租约后缓存仍持有像素", proxy.Pixels.Length > 0);
        BitmapLoader.RemoveCached(file.StorageId.Value, ImageSizeClass.Proxy);
        c.True("代理条目淘汰后像素归还", proxy.Pixels.Length == 0);
    }

    /// <summary>同步只查缓存路径与异步同规则：命中同一实例，未命中不解码。</summary>
    private static async Task CheckSyncFullReuseAsync(Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string name = "sync-reuse.jpg";
        decoder.Sources[name] = (1600, 1000);
        var file = new LocalFileRef(Path.Combine(root, name));
        var proxy = await BitmapLoader.GetBitmapAsync(
            file, DecodeSizeHint.ProxyTo(4000), DecodePriority.P0_Current, CancellationToken.None);
        var calls = decoder.Calls;
        c.True("同步复用：代理已达源分辨率", proxy is { Width: 1600, Height: 1000 });

        var cached = BitmapLoader.TryAcquireCached(file, DecodeSizeHint.Full);
        c.True("同步 Full 查询复用代理实例", ReferenceEquals(proxy, cached));
        c.Equal("同步复用不触发解码", calls, decoder.Calls);
        cached?.Release();

        const string smallName = "sync-small.jpg";
        decoder.Sources[smallName] = (1600, 1000);
        var smallFile = new LocalFileRef(Path.Combine(root, smallName));
        var smallProxy = await BitmapLoader.GetBitmapAsync(
            smallFile, DecodeSizeHint.ProxyTo(400), DecodePriority.P0_Current, CancellationToken.None);
        var smallCalls = decoder.Calls;
        c.True("小代理不满足同步 Full 查询", BitmapLoader.TryAcquireCached(smallFile, DecodeSizeHint.Full) == null);
        c.Equal("同步未命中不触发解码", smallCalls, decoder.Calls);

        var emptyFile = new LocalFileRef(Path.Combine(root, "sync-empty.jpg"));
        c.True("无任何缓存条目时同步 Full 查询为 null", BitmapLoader.TryAcquireCached(emptyFile, DecodeSizeHint.Full) == null);

        smallProxy?.Release();
        proxy?.Release();
    }

    /// <summary>不满足的边界：小代理、单维不足、低保真度的代理都不许当 Full。</summary>
    private static async Task CheckRejectionsAsync(Checks c, string root, SyntheticPresentationDecoder decoder, SwitchableEncodingPolicy policy)
    {
        const string shortName = "short-side.jpg";
        decoder.Sources[shortName] = (1200, 800);
        // 长边与源相同、短边不足：只按长边判断会误当成源分辨率
        decoder.DisplayOverrides[shortName] = (1200, 700);
        var shortFile = new LocalFileRef(Path.Combine(root, shortName));
        var shortProxy = await BitmapLoader.GetBitmapAsync(
            shortFile, DecodeSizeHint.ProxyTo(4000), DecodePriority.P0_Current, CancellationToken.None);
        var shortCalls = decoder.Calls;
        decoder.DisplayOverrides.Remove(shortName);
        var shortFull = await BitmapLoader.GetBitmapAsync(shortFile, DecodePriority.P0_Current, CancellationToken.None);
        c.True("单维不足的代理不复用为 Full", shortFull != null && !ReferenceEquals(shortProxy, shortFull));
        c.Equal("单维不足时确实重新解码", shortCalls + 1, decoder.Calls);
        c.True("重解产物为源尺寸", shortFull is { Width: 1200, Height: 800 });

        policy.Proxy = PixelEncoding.RgbaF16;
        policy.Full = PixelEncoding.Rgba8;
        const string f16Name = "f16-proxy.jpg";
        decoder.Sources[f16Name] = (1200, 800);
        var f16File = new LocalFileRef(Path.Combine(root, f16Name));
        var f16Proxy = await BitmapLoader.GetBitmapAsync(
            f16File, DecodeSizeHint.ProxyTo(4000), DecodePriority.P0_Current, CancellationToken.None);
        var f16Calls = decoder.Calls;
        var f16Full = await BitmapLoader.GetBitmapAsync(f16File, DecodePriority.P0_Current, CancellationToken.None);
        c.True("F16 代理满足 8 位 Full 请求", ReferenceEquals(f16Proxy, f16Full));
        c.Equal("F16 满足时不重解", f16Calls, decoder.Calls);

        policy.Proxy = PixelEncoding.Rgba8;
        policy.Full = PixelEncoding.RgbaF16;
        const string rgba8Name = "rgba8-proxy.jpg";
        decoder.Sources[rgba8Name] = (1200, 800);
        var rgba8File = new LocalFileRef(Path.Combine(root, rgba8Name));
        var rgba8Proxy = await BitmapLoader.GetBitmapAsync(
            rgba8File, DecodeSizeHint.ProxyTo(4000), DecodePriority.P0_Current, CancellationToken.None);
        var rgba8Calls = decoder.Calls;
        var rgba8Full = await BitmapLoader.GetBitmapAsync(rgba8File, DecodePriority.P0_Current, CancellationToken.None);
        c.True("8 位代理不满足 F16 Full 请求", rgba8Full != null && !ReferenceEquals(rgba8Proxy, rgba8Full));
        c.Equal("低保真代理不挡 Full 重解", rgba8Calls + 1, decoder.Calls);
        c.Equal("重解产物按 Full 档编码", PixelEncoding.RgbaF16, rgba8Full?.Encoding);

        policy.Proxy = PixelEncoding.Rgba8;
        policy.Full = PixelEncoding.Rgba8;

        // 通道布局不符：缓存里的代理是 Bgra32，本次 Full 要求 Rgba8 展示编码 → 不复用，按 Rgba8 重解
        const string layoutName = "layout-bgra32.jpg";
        decoder.Sources[layoutName] = (1200, 800);
        var layoutFile = new LocalFileRef(Path.Combine(root, layoutName));
        var wrongLayout = CreateImage(1200, 800, 1200, 800, PixelEncoding.Bgra32);
        InjectCacheItem(layoutFile, wrongLayout, ImageSizeClass.Proxy);
        var layoutCalls = decoder.Calls;
        var layoutFull = await BitmapLoader.GetBitmapAsync(layoutFile, DecodePriority.P0_Current, CancellationToken.None);
        c.True("Bgra32 布局的代理不满足 Rgba8 Full",
            layoutFull != null && !ReferenceEquals(wrongLayout, layoutFull));
        c.Equal("布局不符时重新解码", layoutCalls + 1, decoder.Calls);
        c.Equal("重解产物为请求的 Rgba8", PixelEncoding.Rgba8, layoutFull?.Encoding);

        // 未知编码不默许：沿用 PresentationFidelity 的抛出契约
        const string unknownName = "unknown-encoding.jpg";
        decoder.Sources[unknownName] = (1200, 800);
        var unknownFile = new LocalFileRef(Path.Combine(root, unknownName));
        var unknownProxy = await BitmapLoader.GetBitmapAsync(
            unknownFile, DecodeSizeHint.ProxyTo(4000), DecodePriority.P0_Current, CancellationToken.None);
        policy.Full = (PixelEncoding)99;
        c.ThrowsExact<ArgumentOutOfRangeException>("未知 Full 编码不被默许", () =>
        {
            BitmapLoader.TryAcquireCached(unknownFile, DecodeSizeHint.Full);
        });
        policy.Full = PixelEncoding.Rgba8;

        shortProxy?.Release();
        shortFull?.Release();
        f16Proxy?.Release();
        f16Full?.Release();
        rgba8Proxy?.Release();
        rgba8Full?.Release();
        layoutFull?.Release();
        unknownProxy?.Release();
    }

    /// <summary>展示会话：屏幕代理未达源分辨率时放大仍要解码；已达源分辨率时 Full 直接复用且不再换代。</summary>
    private static async Task CheckLoadSessionAsync(Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string proxyName = "session-proxy.jpg";
        decoder.Sources[proxyName] = (1600, 1200);
        var proxyFile = new LocalFileRef(Path.Combine(root, proxyName));
        using (var session = new PhotoLoadSession())
        {
            session.UpdateViewport(300, 200, needsFull: false);   // 适应区框 300×200 → 1600×1200 源适配长边 267
            session.SetFile(proxyFile);
            var proxyShown = await WaitUntilAsync(() => session.Image != null, TimeSpan.FromSeconds(5));
            c.True("会话代理上屏", proxyShown && session.IsProxy, "5s 内未上屏代理");
            var calls = decoder.Calls;
            session.UpdateViewport(300, 200, needsFull: true);
            var fullShown = await WaitUntilAsync(
                () => session.Image != null && !session.IsProxy, TimeSpan.FromSeconds(5));
            c.True("放大后 Full 上屏", fullShown, "5s 内未升级到 Full");
            c.Equal("屏幕代理未达源分辨率时 Full 仍要解码", calls + 1, decoder.Calls);
            c.True("Full 产物为源尺寸", session.Image is { Width: 1600, Height: 1200 });
        }

        using (var offline = new PhotoLoadSession())
        {
            offline.UpdateViewport(300, 200, needsFull: false);
            offline.SetFile(proxyFile);
            var displayed = offline.Image;
            var calls = decoder.Calls;
            offline.SetStorageUnavailable(true);
            offline.UpdateViewport(300, 200, needsFull: true);
            c.True("STATE-05 失联保留已上屏图", displayed != null && ReferenceEquals(displayed, offline.Image));
            offline.SetFile(new LocalFileRef(Path.Combine(root, "offline-cache-miss.jpg")));
            c.True("STATE-05 无缓存不发起磁盘解码或加载提示", offline.Image == null && !offline.IsLoadingVisible);
            offline.SetFile(proxyFile);
            c.True("STATE-05 已缓存照片仍可显示且不重新解码", offline.Image != null && decoder.Calls == calls);
        }

        const string reuseName = "session-reuse.jpg";
        decoder.Sources[reuseName] = (1200, 800);
        var reuseFile = new LocalFileRef(Path.Combine(root, reuseName));
        var warmed = await BitmapLoader.GetBitmapAsync(
            reuseFile, DecodeSizeHint.ProxyTo(2000), DecodePriority.P0_Current, CancellationToken.None);
        warmed?.Release();
        var reuseCalls = decoder.Calls;
        using (var fullSession = new PhotoLoadSession())
        {
            fullSession.UpdateViewport(600, 400, needsFull: true);
            fullSession.SetFile(reuseFile);
            c.True("会话直接以代理产物当 Full",
                ReferenceEquals(warmed, fullSession.Image) && !fullSession.IsProxy && fullSession.Error.Length == 0);
            c.Equal("会话复用不再解码", reuseCalls, decoder.Calls);
            c.Equal("会话切图换代一次", 1, fullSession.Generation);
            fullSession.UpdateViewport(600, 400, needsFull: true);
            c.Equal("已在源分辨率时不发起 Full", reuseCalls, decoder.Calls);
        }
    }

    /// <summary>
    /// 未注入展示解码器时的默认路径：Full 所需编码按默认格式规则给出，不因缺少策略抛异常，
    /// 仍复用编码完全一致且已达源分辨率的代理产物。
    /// </summary>
    private static async Task CheckUninjectedCompatAsync(Checks c, string root, PresentationInjection injection)
    {
        const string name = "legacy-proxy.jpg";
        var file = new LocalFileRef(Path.Combine(root, name));
        var injected = CreateImage(1200, 800, 1200, 800, PixelEncoding.Bgra32);
        InjectCacheItem(file, injected, ImageSizeClass.Proxy);

        injection.Restore();
        DecodedImage? reused = null;
        string? failure = null;
        try
        {
            reused = BitmapLoader.TryAcquireCached(file, DecodeSizeHint.Full);
        }
        catch (Exception exception)
        {
            failure = exception.GetType().Name + "：" + exception.Message;
        }
        c.True("未注入策略时同步 Full 查询不抛异常", failure == null, failure ?? string.Empty);
        c.True("未注入策略时复用编码一致的源分辨率代理", ReferenceEquals(injected, reused));
        reused?.Release();

        var fixture = Path.Combine("Fixtures", "jpeg", "color-srgb.jpg");
        if (!File.Exists(fixture))
        {
            c.Skip("未注入解码器的 Full 解码沿用旧编码口径", "缺少夹具 " + fixture);
            return;
        }
        var legacy = await BitmapLoader.GetBitmapAsync(
            new LocalFileRef(fixture), DecodePriority.P0_Current, CancellationToken.None);
        c.True("未注入解码器时 Full 解码可用", legacy is not null, "返回 null");
        c.True("旧口径产物为源尺寸",
            legacy is { } image && Math.Max(image.Width, image.Height) == 1200 && Math.Min(image.Width, image.Height) == 800);
        c.Equal("旧口径产物编码为 Bgra32", PixelEncoding.Bgra32, legacy?.Encoding);
        legacy?.Release();
    }

    // ---- 外部修订、像素代际与评分自写豁免 ----

    /// <summary>
    /// 外部替换/显式刷新/元数据自写/在途旧代际四类回归：
    /// 缓存修订复核、全尺寸档失效、PhotoLoadSession 视口代际保持、旧代际不回填与评分写前外部修订拒绝。
    /// </summary>
    private static async Task CheckExternalRevisionAndEpochAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        c.Section("外部修订与像素代际失效");
        PrefetchHarness.EnsureUi();
        UiDispatcher.Initialize(new InlineDispatcher());
        var previousProxyTarget = BitmapLoader.ProxyFitTarget;
        try
        {
            BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
            await CheckLargeReplacementAfterReopenAsync(c, root, decoder);
            await CheckPreservedMetadataRefreshKeepsSessionAsync(c, root, decoder);
            await CheckOrientationReplacementStaleValidationAsync(c, root, decoder);
            await CheckLateEpochDecodeCannotBackfillAsync(c, root, decoder);
            await CheckSelfMetadataWriteKeepsPixelsAsync(c, root, decoder);
            await CheckExternalReplacementRejectsRatingAsync(c, root, decoder);
        }
        finally
        {
            decoder.Gate = null;
            decoder.Started = null;
            BitmapLoader.ProxyFitTarget = previousProxyTarget;
            BitmapLoader.ClearCache();
            ImageBufferPool.ReleaseIdle(long.MaxValue);
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }

    /// <summary>同路径替换为 6000×4000 P3 素材后重开目录：全部尺寸档、导出与分析均取到新像素且重新解码。</summary>
    private static async Task CheckLargeReplacementAfterReopenAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string name = "large-replace.jpg";
        var directory = Path.Combine(root, "external-replace-large");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), path, overwrite: true);
        decoder.Sources[name] = (1200, 800);
        decoder.Orientations.Remove(name);
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        c.True("外部替换前置：目录评分就绪",
            await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5)));
        var photo = main.FolderVM.AllFiles.Single();
        await StopAutoThumbnailsAsync(main, path);

        var oldFile = new LocalFileRef(path);
        var oldProxy = await BitmapLoader.GetBitmapAsync(
            oldFile, DecodeSizeHint.ProxyTo(2000), DecodePriority.P0_Current, CancellationToken.None);
        c.True("外部替换前置：旧代理按 1200×800 入缓存",
            oldProxy is { Width: 1200, Height: 800, SourceWidth: 1200, SourceHeight: 800 });
        if (oldProxy == null) return;
        var oldPixels = oldProxy.Pixels.ToArray();
        oldProxy.Release();

        var thumbs = new BitmapListThumbnails();
        var oldThumb = await thumbs.LoadAsync(oldFile, 120, CancellationToken.None);
        c.True("外部替换前置：旧缩略图可解码", oldThumb != null);
        if (oldThumb == null) return;
        var oldThumbPixels = oldThumb.Pixels.ToArray();
        thumbs.Store(photo.File.StorageId, oldThumb);

        // 同路径外部替换为大尺寸 Display P3 素材（大小与修改时间均变化）。
        var originalTime = File.GetLastWriteTimeUtc(path);
        File.Copy(Path.Combine("Fixtures", "jpeg-large", "color-p3-large.jpg"), path, overwrite: true);
        File.SetLastWriteTimeUtc(path, originalTime.AddMinutes(1));
        decoder.Sources[name] = (6000, 4000);
        decoder.Orientations.Remove(name);

        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        await StopAutoThumbnailsAsync(main, path);
        var cachedOldThumb = BitmapLoader.TryGetCached(path, ImageSizeClass.Thumb);
        c.True("重开目录后旧尺寸档失效",
            !BitmapLoader.IsInCache(path, ImageSizeClass.Proxy)
            && !BitmapLoader.IsInCache(path, ImageSizeClass.Full)
            && (cachedOldThumb == null || cachedOldThumb.SourceWidth == 6000));

        var refreshed = main.FolderVM.AllFiles.Single();
        var refreshedFile = refreshed.File;

        int calls = decoder.Calls;
        var newProxy = await BitmapLoader.GetBitmapAsync(
            refreshedFile, DecodeSizeHint.ProxyTo(2000), DecodePriority.P0_Current, CancellationToken.None);
        c.True("外部替换后代理返回新尺寸/新像素",
            newProxy != null && newProxy.SourceWidth == 6000 && newProxy.SourceHeight == 4000
            && newProxy.Width == 2000 && newProxy.Height == 1333
            && !oldPixels.AsSpan().SequenceEqual(newProxy.Pixels));
        c.Equal("外部替换后代理重新解码", calls + 1, decoder.Calls);
        newProxy?.Release();

        calls = decoder.Calls;
        var newFull = await BitmapLoader.GetBitmapAsync(
            refreshedFile, DecodePriority.P0_Current, CancellationToken.None);
        c.True("外部替换后 Full 返回新尺寸",
            newFull is { SourceWidth: 6000, SourceHeight: 4000, Width: 6000, Height: 4000 });
        c.Equal("外部替换后 Full 重新解码", calls + 1, decoder.Calls);
        newFull?.Release();

        var thumbnailCalls = decoder.ThumbnailCalls;
        var newThumb = await thumbs.LoadAsync(refreshedFile, 120, CancellationToken.None);
        c.True("外部替换后缩略图返回新源尺寸/新像素",
            newThumb != null && newThumb.SourceWidth == 6000 && newThumb.SourceHeight == 4000
            && newThumb.Width == 180 && newThumb.Height == 120
            && !oldThumbPixels.AsSpan().SequenceEqual(newThumb.Pixels));
        c.Equal("外部替换后缩略图重新解码", thumbnailCalls + 1, decoder.ThumbnailCalls);
        if (newThumb != null) thumbs.Store(refreshed.File.StorageId, newThumb);
        c.True("外部替换后缩略图缓存为新尺寸",
            BitmapLoader.TryGetCached(refreshed.File.StorageId.Value, ImageSizeClass.Thumb) is { SourceWidth: 6000, SourceHeight: 4000 });

        var exportRoot = Path.Combine(root, "external-replace-export");
        var exported = await PhotoShareJpegExporter.ExportToJpegAsync(refreshedFile, exportRoot);
        await using (var exportStream = File.OpenRead(exported))
        {
            var exportedDims = JpegDimensionReader.TryReadDimensionsFromStream(exportStream);
            c.Equal("外部替换后导出为新的 6000×4000 尺寸", (6000, 4000), exportedDims);
        }

        using (var lease = await BitmapLoader.AcquireAnalysisImageAsync(refreshedFile))
        {
            c.True("外部替换后分析取图为新的 6000×4000 尺寸",
                lease.Image is { Width: 6000, Height: 4000 });
            c.True("外部替换后分析像素不同于旧缓存",
                !oldPixels.AsSpan().SequenceEqual(lease.Image.Pixels));
        }
    }

    /// <summary>同大小同修改时间的外部替换 + 显式目录刷新：像素重新解码且展示代际/选中项保持。</summary>
    private static async Task CheckPreservedMetadataRefreshKeepsSessionAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string name = "preserved-refresh.jpg";
        var directory = Path.Combine(root, "external-refresh-preserved");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        var fixtureDir = Path.Combine("Fixtures", "jpeg");
        File.Copy(Path.Combine(fixtureDir, "orientation-1.jpg"), path, overwrite: true);
        var originalTime = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, originalTime);
        long originalSize = new FileInfo(path).Length;
        decoder.Sources[name] = (1200, 800);
        decoder.Orientations[name] = 1;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5));
        var photo = main.FolderVM.AllFiles.Single();
        await StopAutoThumbnailsAsync(main, path);

        using var session = new PhotoLoadSession();
        session.UpdateViewport(2000, 1500, needsFull: true);
        session.SetFile(photo.File);
        c.True("显式刷新前置：会话上屏旧像素",
            await WaitUntilAsync(() => session.IsDisplaying(photo.File) && session.Image != null,
                TimeSpan.FromSeconds(5)));
        if (session.Image == null) return;
        int generation = session.Generation;
        var oldImage = session.Image;
        var oldPixels = oldImage.Pixels.ToArray();
        int calls = decoder.Calls;

        // 同大小同修改时间的外部替换：只有显式刷新推进像素代际才能发现。
        await File.WriteAllBytesAsync(path, await File.ReadAllBytesAsync(Path.Combine(fixtureDir, "orientation-6.jpg")));
        File.SetLastWriteTimeUtc(path, originalTime);
        c.True("外部替换保持精确大小与修改时间",
            new FileInfo(path).Length == originalSize && File.GetLastWriteTimeUtc(path) == originalTime);
        decoder.Orientations[name] = 6;

        await main.FolderVM.OpenImageAsync(photo.File, scrollToCurrent: false, resetView: false, refresh: true);
        var current = main.CurrentFile;
        c.True("显式刷新保留当前选中项", ReferenceEquals(current, photo));
        if (current != null) session.SetFile(current.File);
        c.True("显式刷新后会话重新解码出新像素",
            await WaitUntilAsync(
                () => session.IsDisplaying(current?.File ?? photo.File) && session.Image != null
                    && !ReferenceEquals(session.Image, oldImage) && session.Image.Width == 800
                    && session.Image.Height == 1200,
                TimeSpan.FromSeconds(5)));
        c.Equal("同身份显式刷新保持展示代际（视口保持）", generation, session.Generation);
        c.True("显式刷新触发重新解码", decoder.Calls > calls);
        c.True("显式刷新后展示像素为替换后的新内容",
            session.Image != null && !oldPixels.AsSpan().SequenceEqual(session.Image.Pixels));
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
    }

    /// <summary>未重开目录时的方向 6 外部替换：分析/导出命中缓存前复核修订并重新解码。</summary>
    private static async Task CheckOrientationReplacementStaleValidationAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        var fixtureDir = Path.Combine("Fixtures", "jpeg");
        BitmapLoader.ClearCache();
        var analysisName = "orientation-analysis.jpg";
        var analysisDir = Path.Combine(root, "external-orientation-analysis");
        Directory.CreateDirectory(analysisDir);
        var analysisPath = Path.Combine(analysisDir, analysisName);
        File.Copy(Path.Combine(fixtureDir, "orientation-1.jpg"), analysisPath, overwrite: true);
        decoder.Sources[analysisName] = (1200, 800);
        decoder.Orientations[analysisName] = 1;
        try
        {
            var oldFull = await BitmapLoader.GetBitmapAsync(
                new LocalFileRef(analysisPath), DecodePriority.P0_Current, CancellationToken.None);
            c.True("方向替换前置：旧 Full 为 1200×800",
                oldFull is { Width: 1200, Height: 800, SourceWidth: 1200, SourceHeight: 800 });
            oldFull?.Release();
            if (oldFull == null) return;

            var analysisOriginalTime = File.GetLastWriteTimeUtc(analysisPath);
            await File.WriteAllBytesAsync(analysisPath, await File.ReadAllBytesAsync(Path.Combine(fixtureDir, "orientation-6.jpg")));
            File.SetLastWriteTimeUtc(analysisPath, analysisOriginalTime.AddMinutes(2));
            decoder.Orientations[analysisName] = 6;
            int calls = decoder.Calls;

            using (var lease = await BitmapLoader.AcquireAnalysisImageAsync(new LocalFileRef(analysisPath)))
            {
                c.True("方向 6 外部替换后分析取图重解为 800×1200 显示朝向",
                    lease.Image is { Width: 800, Height: 1200 });
                c.Equal("分析取图命中缓存前复核修订并重新解码", calls + 1, decoder.Calls);
            }
        }
        finally
        {
            BitmapLoader.ClearCache();
        }

        var exportName = "orientation-export.jpg";
        var exportDir = Path.Combine(root, "external-orientation-export");
        Directory.CreateDirectory(exportDir);
        var exportPath = Path.Combine(exportDir, exportName);
        File.Copy(Path.Combine(fixtureDir, "orientation-1.jpg"), exportPath, overwrite: true);
        decoder.Sources[exportName] = (1200, 800);
        decoder.Orientations[exportName] = 1;
        try
        {
            var oldFull = await BitmapLoader.GetBitmapAsync(
                new LocalFileRef(exportPath), DecodePriority.P0_Current, CancellationToken.None);
            c.True("导出前置：旧 Full 可解码", oldFull is { Width: 1200, Height: 800 });
            oldFull?.Release();
            if (oldFull == null) return;

            var exportOriginalTime = File.GetLastWriteTimeUtc(exportPath);
            await File.WriteAllBytesAsync(exportPath, await File.ReadAllBytesAsync(Path.Combine(fixtureDir, "orientation-6.jpg")));
            File.SetLastWriteTimeUtc(exportPath, exportOriginalTime.AddMinutes(2));
            decoder.Orientations[exportName] = 6;
            int calls = decoder.Calls;

            var exported = await PhotoShareJpegExporter.ExportToJpegAsync(
                new LocalFileRef(exportPath), Path.Combine(root, "external-orientation-export-root"));
            await using (var stream = File.OpenRead(exported))
            {
                c.Equal("方向 6 外部替换后导出为 800×1200 归正尺寸",
                    (800, 1200), JpegDimensionReader.TryReadDimensionsFromStream(stream));
            }
            c.Equal("导出命中缓存前复核修订并重新解码", calls + 1, decoder.Calls);
        }
        finally
        {
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>旧代际在途解码即使晚到也不得回填缓存或覆盖展示会话。</summary>
    private static async Task CheckLateEpochDecodeCannotBackfillAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string cacheName = "late-epoch-cache.jpg";
        var cacheDir = Path.Combine(root, "late-epoch-cache");
        Directory.CreateDirectory(cacheDir);
        var cachePath = Path.Combine(cacheDir, cacheName);
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), cachePath, overwrite: true);
        decoder.Sources[cacheName] = (1200, 800);
        decoder.Orientations[cacheName] = 1;
        BitmapLoader.ClearCache();
        try
        {
            var oldGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            decoder.Gate = oldGate;
            decoder.Started = oldStarted;
            var oldTask = BitmapLoader.GetBitmapAsync(
                new LocalFileRef(cachePath), DecodePriority.P0_Current, CancellationToken.None);
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            decoder.Sources[cacheName] = (1600, 1000);
            decoder.Orientations[cacheName] = 6;
            decoder.Gate = null;
            decoder.Started = null;
            BitmapLoader.InvalidateStorage(new LocalFileRef(cachePath).StorageId.Value);
            var fresh = await BitmapLoader.GetBitmapAsync(
                new LocalFileRef(cachePath), DecodePriority.P0_Current, CancellationToken.None);
            c.True("新代际请求得到新尺寸",
                fresh is { SourceWidth: 1000, SourceHeight: 1600, Width: 1000, Height: 1600 });
            var cached = BitmapLoader.TryAcquireCached(new LocalFileRef(cachePath), DecodeSizeHint.Full);
            c.True("新代际结果已入缓存",
                cached is { SourceWidth: 1000, SourceHeight: 1600, Width: 1000, Height: 1600 });
            cached?.Release();

            int callsBeforeRelease = decoder.Calls;
            oldGate.SetResult();
            var late = await oldTask.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("晚到旧代际任务不得返回或覆盖旧像素",
                late == null || (late.SourceWidth == 1000 && late.SourceHeight == 1600));
            var afterLate = BitmapLoader.TryAcquireCached(new LocalFileRef(cachePath), DecodeSizeHint.Full);
            c.True("晚到旧代际解码不回填缓存",
                afterLate is { SourceWidth: 1000, SourceHeight: 1600, Width: 1000, Height: 1600 });
            afterLate?.Release();
            c.Equal("旧代际任务不额外重解", callsBeforeRelease, decoder.Calls);
            var after = BitmapLoader.TryAcquireCached(new LocalFileRef(cachePath), DecodeSizeHint.Full);
            after?.Release();
            late?.Release();
            fresh?.Release();
        }
        finally
        {
            decoder.Gate = null;
            decoder.Started = null;
            BitmapLoader.ClearCache();
        }

        const string sessionName = "late-epoch-session.jpg";
        var sessionDir = Path.Combine(root, "late-epoch-session");
        Directory.CreateDirectory(sessionDir);
        var sessionPath = Path.Combine(sessionDir, sessionName);
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), sessionPath, overwrite: true);
        decoder.Sources[sessionName] = (1200, 800);
        decoder.Orientations[sessionName] = 1;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        try
        {
            var oldGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            decoder.Gate = oldGate;
            decoder.Started = oldStarted;
            using var session = new PhotoLoadSession();
            session.UpdateViewport(2000, 1500, needsFull: true);
            var file = new LocalFileRef(sessionPath);
            session.SetFile(file);
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int generation = session.Generation;

            decoder.Sources[sessionName] = (1600, 1000);
            decoder.Orientations[sessionName] = 6;
            decoder.Gate = null;
            decoder.Started = null;
            BitmapLoader.InvalidateStorage(file.StorageId.Value);
            c.True("失效后会话原地重载得到新尺寸",
                await WaitUntilAsync(
                    () => session.Image is { SourceWidth: 1000, SourceHeight: 1600, Width: 1000, Height: 1600 },
                    TimeSpan.FromSeconds(5)));
            var newImage = session.Image;
            c.Equal("同身份外部修订重载保持展示代际", generation, session.Generation);

            oldGate.SetResult();
            await Task.Delay(100);
            c.True("晚到旧代际解码不覆盖会话画面",
                newImage != null && ReferenceEquals(session.Image, newImage)
                && newImage.SourceWidth == 1000 && newImage.SourceHeight == 1600);
        }
        finally
        {
            decoder.Gate = null;
            decoder.Started = null;
            BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
            BitmapLoader.ClearCache();
        }
    }

    /// <summary>评分自写（3→4→5）不失效像素缓存、不推进像素代际，连续评分成功且缓存实例复用。</summary>
    private static async Task CheckSelfMetadataWriteKeepsPixelsAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string name = "self-write.jpg";
        var directory = Path.Combine(root, "self-write-pixels");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), path, overwrite: true);
        decoder.Sources[name] = (1200, 800);
        decoder.Orientations[name] = 1;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();

        using var main = TestPlatform.CreateMainViewModel();
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5));
        var photo = main.FolderVM.AllFiles.Single();
        await StopAutoThumbnailsAsync(main, path);
        c.Equal("自写前置：照片初始为三星", 3, photo.Rating);

        using var session = new PhotoLoadSession();
        session.UpdateViewport(2000, 1500, needsFull: true);
        session.SetFile(photo.File);
        c.True("自写前置：缓存并上屏",
            await WaitUntilAsync(() => session.IsDisplaying(photo.File) && session.Image != null,
                TimeSpan.FromSeconds(5)));
        var cachedImage = session.Image;
        if (cachedImage == null) return;
        int calls = decoder.Calls;

        c.Equal("连续自写第一笔成功", RatingWriteOutcome.Applied, await main.SetRatingWithResultAsync(photo, 4));
        c.Equal("连续自写第二笔成功", RatingWriteOutcome.Applied, await main.SetRatingWithResultAsync(photo, 5));
        c.Equal("自写后内存星级更新", 5, photo.Rating);
        c.Equal("自写不触发重新解码", calls, decoder.Calls);
        c.True("自写不失效展示像素实例",
            session.IsDisplaying(photo.File) && ReferenceEquals(session.Image, cachedImage));
        c.True("自写后缓存仍持有 Full 条目", BitmapLoader.IsInCache(photo.File.StorageId.Value, ImageSizeClass.Full));

        var byEnumeratedReference = BitmapLoader.TryAcquireCached(photo.File, DecodeSizeHint.Full);
        c.True("自写后沿用旧枚举快照仍复用同一缓存实例",
            ReferenceEquals(byEnumeratedReference, cachedImage));
        c.Equal("自写后同步缓存命中不再解码", calls, decoder.Calls);
        byEnumeratedReference?.Release();

        var byDiskReference = await BitmapLoader.GetBitmapAsync(
            new LocalFileRef(path), DecodePriority.P0_Current, CancellationToken.None);
        c.True("自写后按磁盘修订仍命中同一缓存实例",
            ReferenceEquals(byDiskReference, cachedImage));
        c.Equal("自写后磁盘修订复核不触发重新解码", calls, decoder.Calls);
        byDiskReference?.Release();
        c.True("自写后缓存修订复核通过",
            await BitmapLoader.ValidateCacheRevisionAsync(new LocalFileRef(path)));
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
    }

    /// <summary>展示/打开后文件被外部替换：评分写回按外部修改拒绝、留新文件磁盘星级不变并通知失败。</summary>
    private static async Task CheckExternalReplacementRejectsRatingAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        const string name = "external-rating.jpg";
        var directory = Path.Combine(root, "external-rating-reject");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.Copy(Path.Combine("Fixtures", "jpeg", "color-srgb.jpg"), path, overwrite: true);
        decoder.Sources[name] = (1200, 800);
        decoder.Orientations[name] = 1;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();

        using var main = TestPlatform.CreateMainViewModel();
        var failures = new List<RatingWriteFailure>();
        main.RatingWriteFailedDetailed += failures.Add;
        await main.FolderVM.OpenFolderAsync(new LocalFolderRef(directory));
        await WaitUntilAsync(() => main.FolderVM.AreRatingsLoaded, TimeSpan.FromSeconds(5));
        var photo = main.FolderVM.AllFiles.Single();
        await StopAutoThumbnailsAsync(main, path);
        c.Equal("外部替换评分前置：照片初始为三星", 3, photo.Rating);
        c.True("外部替换评分前置：已观察内容修订", photo.ObservedContentRevision != null);

        using var session = new PhotoLoadSession();
        session.UpdateViewport(2000, 1500, needsFull: true);
        session.SetFile(photo.File);
        await WaitUntilAsync(() => session.IsDisplaying(photo.File) && session.Image != null, TimeSpan.FromSeconds(5));

        await File.WriteAllBytesAsync(path, await File.ReadAllBytesAsync(Path.Combine("Fixtures", "jpeg", "orientation-6.jpg")));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        decoder.Orientations[name] = 6;
        var before = await RatingSourceReader.ReadAsync(new LocalFileRef(path), null);

        var outcome = await main.SetRatingWithResultAsync(photo, 4);
        c.True("外部替换后评分写回被拒绝", outcome != RatingWriteOutcome.Applied && outcome == RatingWriteOutcome.RolledBack);
        c.Equal("协调器记录回滚结果", RatingWriteOutcome.RolledBack, main.LastRatingWriteOutcome);
        c.True("外部修改拒绝附带可见原因", !string.IsNullOrWhiteSpace(main.LastRatingWriteError));
        c.True("外部修改拒绝触发一次失败通知",
            failures.Count == 1 && failures[0].Outcome == RatingWriteOutcome.RolledBack
            && !string.IsNullOrWhiteSpace(failures[0].Reason));

        var after = await RatingSourceReader.ReadAsync(new LocalFileRef(path), null);
        c.True("外部替换后的新文件磁盘评分未被改写",
            after.Embedded.State == before.Embedded.State
            && after.Embedded.Value == before.Embedded.Value
            && after.Embedded.Value != 4);
        c.True("拒绝写盘后刷新了新文件像素",
            await WaitUntilAsync(() => session.Image is { Width: 800, Height: 1200 },
                TimeSpan.FromSeconds(5)));
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
    }

    // ---- 有界存储代际跟踪与冷路径失效 ----

    /// <summary>
    /// CACHE-02 有界代际：数千冷路径失效不写代际不广播；热缓存、活动展示、在途解码与分析即时缓存
    /// 均被定向失效，旧代际在途解码不能回填，全部释放后跟踪与代际记录回到 0。
    /// </summary>
    private static async Task CheckBoundedTrackingScaleAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        c.Section("存储代际有界跟踪与冷路径失效");
        UiDispatcher.Initialize(new InlineDispatcher());
        var previousProxyTarget = BitmapLoader.ProxyFitTarget;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        AnalysisResultCache.InvalidateAll();
        if (BitmapLoader.ActiveStorageTrackingCountForTest != 0)
        {
            // 前序用例取消并丢弃的缩略图由跟踪令牌终结器兜底释放；先回收再断言冷启动基线。
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        var invalidations = new List<(string Path, long Epoch)>();
        Action<string, long> onInvalidated = (path, epoch) =>
        {
            lock (invalidations) invalidations.Add((path, epoch));
        };
        int CountInvalidations(string path)
        {
            lock (invalidations) return invalidations.Count(entry => entry.Path == path);
        }
        BitmapLoader.StorageInvalidated += onInvalidated;

        PhotoLoadSession? session = null;
        var inflightGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DecodedImage?>? inflightTask = null;
        try
        {
            // 1) 5 个文件夹 × 500 个从未缓存/展示/分析的冷路径：代际记录与失效广播必须保持 0。
            c.Equal("冷路径前置：无代际记录", 0, BitmapLoader.TrackedStorageEpochCountForTest);
            c.Equal("冷路径前置：无活动跟踪", 0, BitmapLoader.ActiveStorageTrackingCountForTest);
            int coldNonZeroEpochs = 0;
            for (int folder = 0; folder < 5; folder++)
            {
                var folderPath = Path.Combine(root, $"cold-track-scale-{folder}");
                for (int i = 0; i < 500; i++)
                {
                    var cold = new LocalFileRef(Path.Combine(folderPath, $"cold-{i}.jpg"));
                    if (BitmapLoader.InvalidateStorage(cold.StorageId.Value) != 0) coldNonZeroEpochs++;
                }
            }
            c.Equal("冷路径失效返回 0 代际", 0, coldNonZeroEpochs);
            c.Equal("冷路径失效不记录像素代际", 0, BitmapLoader.TrackedStorageEpochCountForTest);
            c.Equal("冷路径失效不残留活动跟踪", 0, BitmapLoader.ActiveStorageTrackingCountForTest);
            int coldEvents;
            lock (invalidations) coldEvents = invalidations.Count;
            c.Equal("冷路径失效不广播 StorageInvalidated", 0, coldEvents);

            // 2) 同时构造热缓存、活动展示会话、在途解码、分析即时缓存（含 '#' 文件名）四类目标。
            var (hotFile, _) = await WarmCachedAsync(root, decoder, "bounded-hot.jpg");
            string hotPath = hotFile.StorageId.Value;
            var (otherFile, _) = await WarmCachedAsync(root, decoder, "bounded-other-cache.jpg");
            string otherPath = otherFile.StorageId.Value;
            c.True("热缓存路径已入 Proxy 档", BitmapLoader.IsInCache(hotPath, ImageSizeClass.Proxy));

            const string sessionName = "bounded-session.jpg";
            decoder.Sources[sessionName] = (1200, 800);
            decoder.Orientations.Remove(sessionName);
            var sessionFile = new LocalFileRef(Path.Combine(root, sessionName));
            string sessionPath = sessionFile.StorageId.Value;
            var loadSession = new PhotoLoadSession();
            session = loadSession;
            loadSession.UpdateViewport(2000, 1500, needsFull: true);
            loadSession.SetFile(sessionFile);
            c.True("活动展示会话上屏",
                await WaitUntilAsync(
                    () => loadSession.IsDisplaying(sessionFile) && loadSession.Image != null,
                    TimeSpan.FromSeconds(5)));
            var oldSessionImage = loadSession.Image;

            string hashPath = new LocalFileRef(Path.Combine(root, "bounded-immediate#hash.jpg")).StorageId.Value;
            string immediateKey = AnalysisResultCache.ImmediateKey(hashPath, enhanced: true, dino: false, cv: true);
            AnalysisResultCache.PutImmediate(immediateKey, new AnalysisResultCache.Entry());
            c.True("分析即时缓存写入含 # 路径", AnalysisResultCache.TryGetImmediate(immediateKey) != null);
            c.Equal("分析即时缓存路径索引记录 1 条", 1, AnalysisResultCache.ImmediatePathIndexCountForTest);

            const string inflightName = "bounded-inflight.jpg";
            decoder.Sources[inflightName] = (1200, 800);
            decoder.Orientations.Remove(inflightName);
            var inflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            decoder.Gate = inflightGate;
            decoder.Started = inflightStarted;
            decoder.GatedSources = new HashSet<string>(StringComparer.Ordinal) { inflightName, sessionName };
            var inflightFile = new LocalFileRef(Path.Combine(root, inflightName));
            string inflightPath = inflightFile.StorageId.Value;
            inflightTask = BitmapLoader.GetBitmapAsync(inflightFile, DecodePriority.P0_Current, CancellationToken.None);
            c.True("在途解码已进入",
                await WaitsForTaskAsync(inflightStarted.Task, TimeSpan.FromSeconds(5)));

            c.Equal("活动跟踪：展示会话 + 在途解码 + 分析即时三条路径", 3,
                BitmapLoader.ActiveStorageTrackingCountForTest);
            c.Equal("失效前无残留像素代际", 0, BitmapLoader.TrackedStorageEpochCountForTest);
            int eventsBeforeInvalidation;
            lock (invalidations) eventsBeforeInvalidation = invalidations.Count;
            c.Equal("准备阶段无存储失效事件", 0, eventsBeforeInvalidation);

            long hotEpoch = BitmapLoader.InvalidateStorage(hotPath);
            c.True("热缓存路径失效推进代际号", hotEpoch > 0);
            c.Equal("热缓存路径失效广播一次", 1, CountInvalidations(hotPath));
            c.True("热缓存路径全部尺寸档已失效",
                !BitmapLoader.IsInCache(hotPath, ImageSizeClass.Proxy)
                && !BitmapLoader.IsInCache(hotPath, ImageSizeClass.Full));
            c.Equal("无活动跟踪的失效不保留代际记录", 0, BitmapLoader.TrackedStorageEpochCountForTest);

            long hashEpoch = BitmapLoader.InvalidateStorage(hashPath);
            c.True("分析即时路径失效推进代际号", hashEpoch > 0);
            c.Equal("分析即时路径失效广播一次", 1, CountInvalidations(hashPath));
            c.True("分析即时缓存项已移除", AnalysisResultCache.TryGetImmediate(immediateKey) == null);
            c.Equal("分析即时缓存路径索引已移除", 0, AnalysisResultCache.ImmediatePathIndexCountForTest);
            c.Equal("分析即时路径释放跟踪后无代际残留", 0, BitmapLoader.TrackedStorageEpochCountForTest);
            c.Equal("失效分析即时项后仍剩会话与在途两条跟踪", 2,
                BitmapLoader.ActiveStorageTrackingCountForTest);

            long sessionEpoch = BitmapLoader.InvalidateStorage(sessionPath);
            c.True("展示会话路径失效推进代际号", sessionEpoch > 0);
            c.Equal("展示会话路径失效广播一次", 1, CountInvalidations(sessionPath));
            c.True("展示会话路径缓存失效",
                !BitmapLoader.IsInCache(sessionPath, ImageSizeClass.Full)
                && !BitmapLoader.IsInCache(sessionPath, ImageSizeClass.Proxy));
            c.Equal("活动展示会话使代际记录有界保留", 1, BitmapLoader.TrackedStorageEpochCountForTest);

            long inflightEpoch = BitmapLoader.InvalidateStorage(inflightPath);
            c.True("在途解码路径失效推进代际号", inflightEpoch > 0);
            c.Equal("在途解码路径失效广播一次", 1, CountInvalidations(inflightPath));
            c.True("全局单调代际号严格递增不复用",
                hotEpoch < hashEpoch && hashEpoch < sessionEpoch && sessionEpoch < inflightEpoch);
            c.Equal("会话与在途活动跟踪共同保留代际记录", 2, BitmapLoader.TrackedStorageEpochCountForTest);

            // 其他缓存条目被淘汰、旧在途解码晚到：不得回填旧像素。
            decoder.Sources[inflightName] = (1600, 1000);
            BitmapLoader.ClearCache();
            c.True("其他缓存条目已淘汰", !BitmapLoader.IsInCache(otherPath, ImageSizeClass.Proxy));
            c.Equal("淘汰其他条目不清除活动跟踪路径的代际记录", 2,
                BitmapLoader.TrackedStorageEpochCountForTest);
            inflightGate.SetResult();
            var late = await inflightTask.WaitAsync(TimeSpan.FromSeconds(5));
            c.True("旧代际在途解码不改写新内容",
                late is { SourceWidth: 1600, Height: 1000 });
            late?.Release();
            var storedFresh = BitmapLoader.TryAcquireCached(inflightFile, DecodeSizeHint.Full);
            c.True("晚到旧代际解码未回填缓存，新代际产物落库",
                storedFresh is { SourceWidth: 1600, Height: 1000 });
            storedFresh?.Release();
            c.True("失效后会话原地重载新像素",
                await WaitUntilAsync(
                    () => loadSession.IsDisplaying(sessionFile) && loadSession.Image != null
                        && !ReferenceEquals(loadSession.Image, oldSessionImage),
                    TimeSpan.FromSeconds(5)));

            loadSession.Dispose();
            session = null;
            BitmapLoader.ClearCache();
            c.Equal("清理后活动跟踪归零", 0, BitmapLoader.ActiveStorageTrackingCountForTest);
            c.Equal("清理后代际记录归零", 0, BitmapLoader.TrackedStorageEpochCountForTest);
        }
        finally
        {
            inflightGate.TrySetResult();
            if (inflightTask != null)
            {
                try { await inflightTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch { }
            }
            session?.Dispose();
            decoder.Gate = null;
            decoder.Started = null;
            decoder.GatedSources = null;
            BitmapLoader.StorageInvalidated -= onInvalidated;
            BitmapLoader.ClearCache();
            AnalysisResultCache.InvalidateAll();
            BitmapLoader.ProxyFitTarget = previousProxyTarget;
        }
    }

    /// <summary>
    /// CACHE-02 展示修订：热缓存命中携带缓存记录的修订，同代际自写更新不丢修订；
    /// 解码完成后发生的外部替换不得把新磁盘修订盖到旧像素的展示会话上。
    /// </summary>
    private static async Task CheckSessionRevisionTrackingAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        c.Section("展示会话修订快照与自写更新");
        UiDispatcher.Initialize(new InlineDispatcher());
        var previousProxyTarget = BitmapLoader.ProxyFitTarget;
        BitmapLoader.ProxyFitTarget = ProxyFitBox.Empty;
        BitmapLoader.ClearCache();
        AnalysisResultCache.InvalidateAll();
        if (BitmapLoader.ActiveStorageTrackingCountForTest != 0)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        var directory = Path.Combine(root, "session-revision-tracking");
        Directory.CreateDirectory(directory);
        try
        {
            var fixedTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);

            const string hotName = "revision-hot.jpg";
            string hotPath = Path.Combine(directory, hotName);
            await File.WriteAllBytesAsync(hotPath, Enumerable.Repeat((byte)7, 64).ToArray());
            File.SetLastWriteTimeUtc(hotPath, fixedTime);
            decoder.Sources[hotName] = (1200, 800);
            decoder.Orientations.Remove(hotName);
            var hotFile = new LocalFileRef(hotPath);
            var hotDiskRevision = (await hotFile.GetBasicPropertiesAsync()).Revision;
            c.True("热缓存前提取到磁盘修订", hotDiskRevision != null);
            var warmed = await BitmapLoader.GetBitmapAsync(
                hotFile, DecodeSizeHint.ProxyTo(2000), DecodePriority.P0_Current, CancellationToken.None);
            c.True("热缓存预热成功", warmed != null);
            warmed?.Release();
            int calls = decoder.Calls;

            using (var session = new PhotoLoadSession())
            {
                session.UpdateViewport(300, 200, needsFull: false);
                session.SetFile(hotFile);
                c.True("热缓存命中同步上屏",
                    session.IsDisplaying(hotFile) && session.Image != null && decoder.Calls == calls);
                c.Equal("热缓存命中展示修订取缓存记录", hotDiskRevision, session.DisplayedRevision);
                var active = BitmapLoader.GetActiveDisplayedRevisions(hotFile.StorageId.Value);
                c.True("活动展示修订包含热缓存修订",
                    active.Count == 1 && active[0] == hotDiskRevision);

                var selfWriteRevision = new StorageRevision(128, fixedTime.AddMinutes(1));
                BitmapLoader.RecordSelfMetadataWrite(hotFile.StorageId.Value, selfWriteRevision);
                c.Equal("同代际自写更新展示修订", selfWriteRevision, session.DisplayedRevision);
                c.Equal("自写不推进像素代际", 0, BitmapLoader.GetStorageEpoch(hotFile.StorageId.Value));
                active = BitmapLoader.GetActiveDisplayedRevisions(hotFile.StorageId.Value);
                c.True("活动展示修订随自写更新",
                    active.Count == 1 && active[0] == selfWriteRevision);

                var secondWriteRevision = new StorageRevision(256, fixedTime.AddMinutes(2));
                BitmapLoader.RecordSelfMetadataWrite(hotFile.StorageId.Value, secondWriteRevision);
                c.Equal("连续自写仍保留最新展示修订", secondWriteRevision, session.DisplayedRevision);
                var displayed = session.Image;
                c.True("自写后缓存条目记录新修订",
                    displayed != null
                    && BitmapLoader.GetCachedContentRevision(hotFile.StorageId.Value, displayed)
                        == secondWriteRevision);
                var recorded = BitmapLoader.GetRecordedContentRevisions(hotFile.StorageId.Value);
                c.True("缓存记录修订集合包含自写新修订",
                    recorded.Count == 1 && recorded[0] == secondWriteRevision);
            }

            // 解码期间外部替换文件：解码产物仍是旧像素，展示修订必须保持解码前旧修订。
            const string replaceName = "revision-post-decode.jpg";
            string replacePath = Path.Combine(directory, replaceName);
            await File.WriteAllBytesAsync(replacePath, Enumerable.Repeat((byte)3, 48).ToArray());
            File.SetLastWriteTimeUtc(replacePath, fixedTime);
            decoder.Sources[replaceName] = (1200, 800);
            decoder.Orientations.Remove(replaceName);
            var replaceFile = new LocalFileRef(replacePath);
            var oldRevision = (await replaceFile.GetBasicPropertiesAsync()).Revision;
            c.True("解码前提取到旧修订", oldRevision != null);
            bool replaced = false;
            decoder.AfterDecode = file =>
            {
                if (!string.Equals(file.Name, replaceName, StringComparison.Ordinal) || replaced) return;
                replaced = true;
                File.WriteAllBytes(replacePath, Enumerable.Repeat((byte)9, 96).ToArray());
                File.SetLastWriteTimeUtc(replacePath, fixedTime.AddMinutes(5));
            };
            using (var replaceSession = new PhotoLoadSession())
            {
                replaceSession.UpdateViewport(2000, 1500, needsFull: true);
                replaceSession.SetFile(replaceFile);
                c.True("解码回调后外部替换发生",
                    await WaitUntilAsync(
                        () => replaceSession.IsDisplaying(replaceFile) && replaceSession.Image != null,
                        TimeSpan.FromSeconds(5)));
                decoder.AfterDecode = null;
                var newRevision = (await replaceFile.GetBasicPropertiesAsync()).Revision;
                c.True("外部替换产生不同修订",
                    oldRevision != null && newRevision != null && newRevision != oldRevision);
                c.Equal("解码后外部替换不改写旧像素的展示修订", oldRevision, replaceSession.DisplayedRevision);
                c.True("展示修订不是外部替换后的新修订",
                    replaceSession.DisplayedRevision == oldRevision && replaceSession.DisplayedRevision != newRevision);
                var replaceActive = BitmapLoader.GetActiveDisplayedRevisions(replaceFile.StorageId.Value);
                c.True("活动展示修订保持旧修订",
                    replaceActive.Count == 1 && replaceActive[0] == oldRevision);
            }
        }
        finally
        {
            decoder.AfterDecode = null;
            decoder.Gate = null;
            decoder.Started = null;
            decoder.GatedSources = null;
            BitmapLoader.ClearCache();
            AnalysisResultCache.InvalidateAll();
            BitmapLoader.ProxyFitTarget = previousProxyTarget;
        }
    }

    private static async Task<bool> WaitsForTaskAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>停止并清理测试主 VM 打开目录自动触发的列表缩略图，避免干扰手动缩略图代际断言。</summary>
    private static async Task StopAutoThumbnailsAsync(MainViewModel main, string path)
    {
        main.FileVM.ThumbnailList.StopThumbnailLoading();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline
            && main.FolderVM.AllFiles.Any(file => file.IsThumbnailLoading))
        {
            await Task.Delay(10);
        }
        await Task.Delay(10);
        BitmapLoader.RemoveCached(new LocalFileRef(path).StorageId.Value, ImageSizeClass.Thumb);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    // ---- 雾天增强加载会话契约 ----

    /// <summary>
    /// 雾天增强加载会话契约：增强开启时切图与代理→Full 热替换零原片闪帧、待提交增强可被关闭与内存压力取消、
    /// 手动开关增强的可见态与最终产物、快速连翻后只剩最后一张且无租约泄漏。
    /// 用例把"回到 UI 线程提交"挂在自己泵送的调度器上，等待增强的窗口因此完全确定。
    /// </summary>
    /// <param name="c">断言收集器。</param>
    /// <param name="root">临时根目录。</param>
    /// <param name="decoder">合成展示解码器。</param>
    private static async Task CheckEnhancedSessionAsync(Checks c, string root, SyntheticPresentationDecoder decoder)
    {
        c.Section("雾天增强展示会话");
        var pump = new PumpDispatcher();
        UiDispatcher.Initialize(pump);
        try
        {
            await CheckPendingSwitchNoFlashAsync(c, root, decoder, pump);
            await CheckCacheMissNoFlashAsync(c, root, decoder, pump);
            await CheckHotSwapKeepsEnhancedAsync(c, root, decoder, pump);
            await CheckPendingToggleOffAsync(c, root, decoder, pump);
            await CheckPendingTrimAsync(c, root, decoder, pump);
            await CheckRapidFlipAsync(c, root, decoder, pump);
            await CheckManualToggleAsync(c, root, decoder, pump);
        }
        finally
        {
            UiDispatcher.Initialize(new InlineDispatcher());
        }
    }

    /// <summary>
    /// 路径 A：切图命中缓存、增强已开但增强缓存未命中。等待增强期间屏上保留前一张且不推进展示代际，
    /// 新代际只提交一帧且直接是增强图。
    /// </summary>
    private static async Task CheckPendingSwitchNoFlashAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        var (file1, _) = await WarmCachedAsync(root, decoder, "enhance-hit-a.jpg");
        var (file2, _) = await WarmCachedAsync(root, decoder, "enhance-hit-b.jpg");
        using var session = new PhotoLoadSession();
        var frames = RecordFrames(session);
        session.UpdateViewport(2000, 1500, needsFull: false);
        session.SetFile(file1);
        c.True("缓存命中切图先上屏原片",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file1), TimeSpan.FromSeconds(5)),
            "5s 内未上屏第一张");
        session.ToggleEnhanced();
        c.True("第一张增强就绪",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file1) && session.EnhancedDisplay, TimeSpan.FromSeconds(5)),
            "5s 内未完成第一张增强");

        frames.Clear();
        var previous = session.Image;
        int generationBefore = session.Generation;
        session.SetFile(file2);
        c.True("等待增强期间屏上保留前一张且代际不变",
            ReferenceEquals(previous, session.Image) && session.Generation == generationBefore,
            "切图后画面或代际立即变化");
        c.True("等待增强期间不把新图当作已上屏",
            !session.IsDisplaying(file2) && !session.IsCurrentFileDisplayed && session.ImageFor(file2) == null,
            "新文件尚未提交却已报告上屏");

        c.True("缓存命中切图最终直接上屏增强图",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file2) && session.EnhancedDisplay, TimeSpan.FromSeconds(5)),
            "5s 内未提交新图增强帧");
        c.Equal("最终提交携带新代际", generationBefore + 1, session.Generation);
        var newGenerationFrames = frames.Where(frame => frame.Generation == generationBefore + 1).ToList();
        c.Equal("新代际只提交一帧", 1, newGenerationFrames.Count);
        c.True("新代际首帧即增强图", newGenerationFrames.All(frame => frame.Image != null && frame.Enhanced));
        c.True("全程没有发出新图未增强原片帧",
            frames.All(frame => frame.Generation <= generationBefore || frame.Enhanced),
            "出现了新代际的非增强帧");
    }

    /// <summary>路径 B：切图未命中缓存、增强已开。清空后只提交一帧带图结果，且直接是增强图。</summary>
    private static async Task CheckCacheMissNoFlashAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        const string name = "enhance-miss.jpg";
        decoder.Sources[name] = (400, 300);
        var file = new LocalFileRef(Path.Combine(root, name));
        using var session = new PhotoLoadSession();
        var frames = RecordFrames(session);
        session.UpdateViewport(2000, 1500, needsFull: false);
        session.ToggleEnhanced();
        session.SetFile(file);
        c.True("未命中缓存切图先清空屏幕", session.Image == null && !session.IsCurrentFileDisplayed);
        c.True("未命中缓存切图直接提交增强图",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file) && session.EnhancedDisplay, TimeSpan.FromSeconds(5)),
            "5s 内未提交增强帧");
        var imageFrames = frames.Where(frame => frame.Image != null).ToList();
        c.Equal("清空后只提交一帧带图结果", 1, imageFrames.Count);
        c.True("唯一带图帧即增强图", imageFrames.All(frame => frame.Enhanced));
        c.True("带图帧即当前文件已上屏", session.IsCurrentFileDisplayed && session.IsDisplaying(file));
    }

    /// <summary>路径 C：代理 → Full 热替换。升级期间屏上始终是增强图，展示代际不推进，最终为非代理增强图。</summary>
    private static async Task CheckHotSwapKeepsEnhancedAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        const string name = "enhance-hot-swap.jpg";
        decoder.Sources[name] = (400, 300);
        var file = new LocalFileRef(Path.Combine(root, name));
        using var session = new PhotoLoadSession();
        session.UpdateViewport(300, 200, needsFull: false);
        session.ToggleEnhanced();
        session.SetFile(file);
        c.True("代理档增强图上屏",
            await PumpUntilAsync(pump,
                () => session.IsDisplaying(file) && session.EnhancedDisplay && session.IsProxy,
                TimeSpan.FromSeconds(5)),
            "5s 内未上屏代理增强图");
        int generation = session.Generation;
        var frames = RecordFrames(session);
        session.UpdateViewport(300, 200, needsFull: true);
        c.True("代理→Full 热替换最终为非代理增强图",
            await PumpUntilAsync(pump,
                () => session.IsDisplaying(file) && !session.IsProxy && session.EnhancedDisplay,
                TimeSpan.FromSeconds(5)),
            "5s 内未升级到 Full 增强图");
        c.Equal("热替换不推进展示代际", generation, session.Generation);
        c.True("热替换期间屏上始终是增强图",
            frames.All(frame => frame.Image == null || frame.Enhanced),
            "出现了退回原片的帧");
        c.True("热替换产物为源尺寸增强图",
            session.Image is { Width: 400, Height: 300 } && session.EnhancedDisplay);
    }

    /// <summary>路径 A 等待期间手动关闭增强：立即取消并把新图原片上屏，不滞留在旧图。</summary>
    private static async Task CheckPendingToggleOffAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        var (file1, _) = await WarmCachedAsync(root, decoder, "enhance-toggle-a.jpg");
        var (file2, cached2) = await WarmCachedAsync(root, decoder, "enhance-toggle-b.jpg");
        using var session = new PhotoLoadSession();
        session.UpdateViewport(2000, 1500, needsFull: false);
        session.SetFile(file1);
        await PumpUntilAsync(pump, () => session.IsDisplaying(file1), TimeSpan.FromSeconds(5));
        session.ToggleEnhanced();
        c.True("关闭增强前置：第一张增强就绪",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file1) && session.EnhancedDisplay, TimeSpan.FromSeconds(5)),
            "5s 内未完成第一张增强");

        session.SetFile(file2);
        session.ToggleEnhanced();
        c.True("等待增强期间关闭增强立即上屏新图原片",
            session.IsDisplaying(file2) && !session.EnhancedDisplay,
            "关闭后未立即提交新图原片");
        c.True("关闭后屏上是新图原片实例", ReferenceEquals(cached2, session.Image));
        await Task.Delay(100);
        pump.Drain();
        c.True("取消后不再回补迟到的增强帧",
            session.IsDisplaying(file2) && !session.EnhancedDisplay && ReferenceEquals(cached2, session.Image),
            "迟到的增强结果覆盖了新图原片");
    }

    /// <summary>路径 A 等待期间触发内存压力：关闭增强、发一次 Notice，并立即把新图原片上屏。</summary>
    private static async Task CheckPendingTrimAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        var (file1, _) = await WarmCachedAsync(root, decoder, "enhance-trim-a.jpg");
        var (file2, cached2) = await WarmCachedAsync(root, decoder, "enhance-trim-b.jpg");
        using var session = new PhotoLoadSession();
        int notices = 0;
        session.Notice += _ => Interlocked.Increment(ref notices);
        session.UpdateViewport(2000, 1500, needsFull: false);
        session.SetFile(file1);
        await PumpUntilAsync(pump, () => session.IsDisplaying(file1), TimeSpan.FromSeconds(5));
        session.ToggleEnhanced();
        c.True("内存压力前置：第一张增强就绪",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file1) && session.EnhancedDisplay, TimeSpan.FromSeconds(5)),
            "5s 内未完成第一张增强");

        session.SetFile(file2);
        session.Trim(PressureLevel.Warning);
        pump.Drain();
        c.True("内存压力关闭增强并立即上屏新图原片",
            session.IsDisplaying(file2) && !session.EnhancedDisplay && !session.IsEnhanced,
            "内存压力后未立即提交新图原片");
        c.True("内存压力后屏上是新图原片实例", ReferenceEquals(cached2, session.Image));
        c.Equal("内存压力只发一次提示", 1, notices);
    }

    /// <summary>快速连翻：中间代际的待提交增强全部作废，最终只上屏最后一张的增强图且无租约泄漏。</summary>
    private static async Task CheckRapidFlipAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        var files = new List<(IFileRef File, DecodedImage? Cached)>();
        for (int i = 0; i < 4; i++)
            files.Add(await WarmCachedAsync(root, decoder, $"enhance-rapid-{i}.jpg"));

        PhotoLoadSession session = new();
        session.UpdateViewport(2000, 1500, needsFull: false);
        session.ToggleEnhanced();
        foreach (var (file, _) in files) session.SetFile(file);
        var last = files[^1];
        c.True("连翻后最终上屏最后一张的增强图",
            await PumpUntilAsync(pump, () => session.IsDisplaying(last.File) && session.EnhancedDisplay, TimeSpan.FromSeconds(5)),
            "5s 内未上屏最后一张增强图");
        c.Equal("连翻后展示代际只记录最后一次提交", files.Count, session.Generation);
        c.True("连翻后不再显示更早的文件",
            files.Take(files.Count - 1).All(entry => !session.IsDisplaying(entry.File)));
        var displayed = session.Image;
        c.True("最终展示图非空且为增强图", displayed != null && session.EnhancedDisplay && session.ImageFor(last.File) == displayed);
        await Task.Delay(100);
        pump.Drain();
        c.True("迟到的中间增强结果不上屏",
            session.IsDisplaying(last.File) && ReferenceEquals(displayed, session.Image) && session.EnhancedDisplay);

        session.Dispose();
        // 待提交槽与最终展示图都归还租约后，缓存条目淘汰应把像素真正交还池。
        foreach (var (file, cached) in files)
        {
            BitmapLoader.RemoveCached(file.StorageId.Value, ImageSizeClass.Proxy);
            c.True($"连翻无租约泄漏：{file.Name}", cached != null && cached.Pixels.Length == 0,
                "缓存条目淘汰后像素仍在租约中");
        }
    }

    /// <summary>当前图手动开关增强：开启瞬间保持原片并进入计算态，完成后原地替换，关闭立即还原原片。</summary>
    private static async Task CheckManualToggleAsync(
        Checks c, string root, SyntheticPresentationDecoder decoder, PumpDispatcher pump)
    {
        var (file, cached) = await WarmCachedAsync(root, decoder, "enhance-manual.jpg");
        using var session = new PhotoLoadSession();
        session.UpdateViewport(2000, 1500, needsFull: false);
        session.SetFile(file);
        c.True("手动开关前置：原片上屏",
            await PumpUntilAsync(pump, () => session.IsDisplaying(file), TimeSpan.FromSeconds(5)),
            "5s 内未上屏原片");
        int generation = session.Generation;

        session.ToggleEnhanced();
        c.True("开启瞬间保持原片", ReferenceEquals(cached, session.Image) && !session.EnhancedDisplay);
        c.True("开启瞬间进入计算态", session.IsEnhancing);
        c.True("计算门槛内不显示药丸", !session.IsEnhancingVisible);
        c.True("增强完成后原地替换",
            await PumpUntilAsync(pump, () => session.EnhancedDisplay && !session.IsEnhancing, TimeSpan.FromSeconds(5)),
            "5s 内未完成增强");
        c.Equal("原地替换不推进展示代际", generation, session.Generation);
        c.True("原地替换产物为新增强图", session.Image != null && !ReferenceEquals(cached, session.Image));

        session.ToggleEnhanced();
        c.True("关闭立即还原原片",
            ReferenceEquals(cached, session.Image) && !session.EnhancedDisplay && !session.IsEnhancing);
        c.Equal("关闭不推进展示代际", generation, session.Generation);
    }

    /// <summary>记录每次 Changed 时的对外快照（图、增强态、展示代际），用于断言零原片闪帧。</summary>
    private static List<(DecodedImage? Image, bool Enhanced, int Generation)> RecordFrames(PhotoLoadSession session)
    {
        var frames = new List<(DecodedImage? Image, bool Enhanced, int Generation)>();
        session.Changed += () => frames.Add((session.Image, session.EnhancedDisplay, session.Generation));
        return frames;
    }

    /// <summary>小尺寸合成源并预热代理缓存：增强只在 8 位 sRGB 上算，小图让用例快速且稳定。</summary>
    private static async Task<(IFileRef File, DecodedImage? Cached)> WarmCachedAsync(
        string root, SyntheticPresentationDecoder decoder, string name)
    {
        decoder.Sources[name] = (400, 300);
        var file = new LocalFileRef(Path.Combine(root, name));
        var cached = await BitmapLoader.GetBitmapAsync(
            file, DecodeSizeHint.ProxyTo(4000), DecodePriority.P0_Current, CancellationToken.None);
        cached?.Release();
        return (file, cached);
    }

    /// <summary>边泵送边等待条件成立：后台回 UI 线程的提交只在 <see cref="Drain"/> 时执行。</summary>
    private static async Task<bool> PumpUntilAsync(PumpDispatcher dispatcher, Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            dispatcher.Drain();
            if (condition()) return true;
            await Task.Delay(10);
        }
        dispatcher.Drain();
        return condition();
    }

    /// <summary>确定性合成展示图：源尺寸与显示尺寸可不同，用于构造布局与几何边界。</summary>
    private static DecodedImage CreateImage(
        int width, int height, int sourceWidth, int sourceHeight, PixelEncoding encoding,
        int orientation = 1, int seed = 0)
    {
        int stride = width * DecodedImage.BytesPerPixel(encoding);
        var pixels = ImageBufferPool.Rent(stride * height);
        for (int i = 0; i < stride * height; i++) pixels[i] = (byte)(i * 7 + 11 + seed);
        return ImageBufferPool.CreateImage(pixels, width, height, stride, encoding,
            ImageColorSpace.DisplayP3, sourceWidth, sourceHeight, orientation: orientation, iccProfile: IccProfile);
    }

    /// <summary>注入统一缓存：默认 Bgra32 产物无法经策略协商路径产出。</summary>
    private static void InjectCacheItem(IFileRef file, DecodedImage image, ImageSizeClass sizeClass)
        => BitmapLoader.InjectCacheEntryForTest(file.StorageId.Value, sizeClass, image);

    /// <summary>BitmapLoader / ThumbnailService 的注入状态快照：测试注入后按原样恢复，不给后续用例留残留。</summary>
    private sealed class PresentationInjection
    {
        private static readonly System.Reflection.FieldInfo PresentationDecoderField =
            typeof(BitmapLoader).GetField("_presentationDecoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly System.Reflection.FieldInfo EncodingPolicyField =
            typeof(BitmapLoader).GetField("_encodingPolicy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        private static readonly System.Reflection.FieldInfo MissingPreviewDecoderField =
            typeof(ThumbnailService).GetField("_missingPreviewDecoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        private readonly object? _presentationDecoder = PresentationDecoderField.GetValue(null);
        private readonly object? _encodingPolicy = EncodingPolicyField.GetValue(null);
        private readonly object? _missingPreviewDecoder = MissingPreviewDecoderField.GetValue(null);

        public static PresentationInjection Capture() => new();

        public void Restore()
        {
            PresentationDecoderField.SetValue(null, _presentationDecoder);
            EncodingPolicyField.SetValue(null, _encodingPolicy);
            MissingPreviewDecoderField.SetValue(null, _missingPreviewDecoder);
        }
    }

    /// <summary>按源几何产出合成展示图的解码器：代理请求按目标长边收小（不放大），并统计调用次数。</summary>
    private sealed class SyntheticPresentationDecoder : IPresentationImageDecoder
    {
        private int _calls;
        private int _thumbnailCalls;

        public Dictionary<string, (int Width, int Height)> Sources { get; } = new(StringComparer.Ordinal);

        /// <summary>强制产物显示尺寸（模拟单维不足等非等比产物）。</summary>
        public Dictionary<string, (int Width, int Height)> DisplayOverrides { get; } = new(StringComparer.Ordinal);

        /// <summary>强制产物方向码（缺省 1），用于外部替换为方向 6 素材的像素/元数据变化。</summary>
        public Dictionary<string, int> Orientations { get; } = new(StringComparer.Ordinal);

        /// <summary>可选在途闸门：首次进入解码后挂起，直到测试显式放行。</summary>
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>解码已进入并准备等待 <see cref="Gate"/> 时完成。</summary>
        public TaskCompletionSource? Started { get; set; }

        /// <summary>仅对这些文件名应用 <see cref="Gate"/>；为 null 时所有解码都受闸。</summary>
        public HashSet<string>? GatedSources { get; set; }

        /// <summary>可选解码后回调（在产物返回前触发），用于在解码与缓存入库窗口制造外部替换。</summary>
        public Action<IFileRef>? AfterDecode { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public int ThumbnailCalls => Volatile.Read(ref _thumbnailCalls);

        public async Task<DecodedImage?> DecodeAsync(
            IFileRef file, ProxyDecodeTarget target, PixelEncoding encoding, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var (sourceWidth, sourceHeight) = Sources.TryGetValue(file.Name, out var source) ? source : (1200, 800);
            int orientation = Orientations.TryGetValue(file.Name, out var value) ? value : 1;
            var gate = Gate;
            if (gate != null && (GatedSources == null || GatedSources.Contains(file.Name)))
            {
                Started?.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            // 旋转类方向按“解码器已按显示朝向产出”建模：源尺寸与像素尺寸都换成显示朝向，方向码归 1。
            bool preRotated = orientation is 5 or 6 or 7 or 8;
            int displaySourceWidth = preRotated ? sourceHeight : sourceWidth;
            int displaySourceHeight = preRotated ? sourceWidth : sourceHeight;
            int displayOrientation = preRotated ? 1 : orientation;
            var (width, height) = DisplayOverrides.TryGetValue(file.Name, out var display)
                ? display
                : ScaleToTarget(displaySourceWidth, displaySourceHeight, target);
            var image = CreateImage(width, height, displaySourceWidth, displaySourceHeight, encoding,
                displayOrientation, SeedFor(sourceWidth, sourceHeight, orientation));
            AfterDecode?.Invoke(file);
            return image;
        }

        public Task<DecodedImage?> DecodeThumbnailAsync(IFileRef file, int minShortEdge, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _thumbnailCalls);
            var (sourceWidth, sourceHeight) = Sources.TryGetValue(file.Name, out var source) ? source : (1200, 800);
            int orientation = Orientations.TryGetValue(file.Name, out var value) ? value : 1;
            int displayWidth = orientation is 5 or 6 or 7 or 8 ? sourceHeight : sourceWidth;
            int displayHeight = orientation is 5 or 6 or 7 or 8 ? sourceWidth : sourceHeight;
            int shortSide = Math.Min(displayWidth, displayHeight);
            double scale = (double)minShortEdge / Math.Max(1, shortSide);
            int width = Math.Max(1, (int)Math.Round(displayWidth * scale));
            int height = Math.Max(1, (int)Math.Round(displayHeight * scale));
            return Task.FromResult<DecodedImage?>(CreateImage(
                width, height, sourceWidth, sourceHeight, PixelEncoding.Bgra32, orientation: 1,
                SeedFor(sourceWidth, sourceHeight, orientation)));
        }

        private static int SeedFor(int sourceWidth, int sourceHeight, int orientation)
            => unchecked(sourceWidth * 73856093 ^ sourceHeight * 19349663 ^ orientation * 83492791);

        private static (int Width, int Height) ScaleToTarget(int sourceWidth, int sourceHeight, ProxyDecodeTarget target)
        {
            int sourceLongEdge = Math.Max(sourceWidth, sourceHeight);
            if (target.ResolveMaxLongEdge(sourceWidth, sourceHeight) is not { } edge) return (sourceWidth, sourceHeight);
            double scale = (double)edge / sourceLongEdge;
            return (Math.Max(1, (int)Math.Round(sourceWidth * scale)),
                Math.Max(1, (int)Math.Round(sourceHeight * scale)));
        }
    }

    private sealed class SwitchableEncodingPolicy(PixelEncoding proxy, PixelEncoding full) : IPresentationEncodingPolicy
    {
        public PixelEncoding Proxy { get; set; } = proxy;

        public PixelEncoding Full { get; set; } = full;

        public PixelEncoding Select(ImageSizeClass sizeClass, PressureLevel pressure)
            => sizeClass == ImageSizeClass.Full ? Full : Proxy;
    }

    /// <summary>
    /// 手动泵送的 UI 调度器：后台线程"回到 UI 线程提交"的回调进入队列，由用例显式执行，
    /// 从而把"增强尚未提交"的窗口变成确定状态（同步内联调度器会让该窗口无法观察）。
    /// </summary>
    private sealed class PumpDispatcher : IUiDispatcher
    {
        private readonly object _gate = new();
        private readonly Queue<Action> _queue = new();

        public System.Reactive.Concurrency.IScheduler MainThreadScheduler { get; } =
            System.Reactive.Concurrency.ImmediateScheduler.Instance;

        public bool CheckAccess() => true;

        public void Post(Action action, UiPriority priority = UiPriority.Normal) => Enqueue(action);

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(() =>
            {
                try
                {
                    action();
                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });
            return completion.Task;
        }

        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(() =>
            {
                try
                {
                    completion.TrySetResult(func());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });
            return completion.Task;
        }

        /// <summary>在当前线程执行队列中的回调；执行期间新入队的下一轮继续执行。</summary>
        public int Drain()
        {
            int executed = 0;
            for (int round = 0; round < 256; round++)
            {
                Action[] batch;
                lock (_gate)
                {
                    if (_queue.Count == 0) break;
                    batch = _queue.ToArray();
                    _queue.Clear();
                }
                foreach (var action in batch)
                {
                    action();
                    executed++;
                }
            }
            return executed;
        }

        private void Enqueue(Action action)
        {
            lock (_gate) _queue.Enqueue(action);
        }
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
}
