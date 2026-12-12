using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;
using PhotoViewer.Windows.Core;
using SkiaSharp;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsMainWindow
{
    internal async Task RunColorChecksAsync()
    {
        var checks = new List<string>();
        Directory.CreateDirectory(SmokeOutputDirectory);
        string report = Path.Combine(SmokeOutputDirectory, "color-checks.json");
        File.WriteAllText(report, "[\"RUNNING\"]");
        try
        {
            await WaitForSmokeAsync(() => _photo.PhysicalViewport.Width > 1 && _displayColor?.IsReady == true, "显示器色彩探测");
            checks.Add("PASS actual display query: " + _displayColor!.Status);
            _photo.SetDisplayTransformForChecks(WindowsDisplayTransform.SystemManaged);
            var decoder = new WindowsPresentationDecoder();
            var directory = Path.Combine(SmokeOutputDirectory, "color-fixtures");
            Directory.CreateDirectory(directory);
            foreach (string name in new[] { "srgb", "p3", "adobe", "untagged-adobe" })
            {
                string original = WindowsAcceptanceFixtures.GetFile("jpeg/color-" + name + ".jpg");
                string folder = Path.Combine(directory, name);
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, "color-" + name + ".jpg");
                File.Copy(original, path, true);
                var file = new LocalFileRef(path);
                foreach (var target in new[] { ProxyDecodeTarget.LongEdge(600), ProxyDecodeTarget.Full })
                {
                    using var image = await decoder.DecodeAsync(file, target, PixelEncoding.RgbaF16, CancellationToken.None)
                        ?? throw new InvalidOperationException("JPEG 色卡解码失败: " + name);
                    var red = Pixel(image, 1.0 / 6, 0.175);
                    var expected = name switch
                    {
                        "p3" => (1.224745f, -0.042058f, -0.019642f),
                        "adobe" or "untagged-adobe" => (1.398283f, 0f, 0f),
                        _ => (1f, 0f, 0f),
                    };
                    Near(red, expected, 0.018f, name + " decoded red");
                    _photo.SetImage(image, name.GetHashCode());
                    _photo.FitToView();
                    RequireSmoke(_photo.TryReadDisplayPixel(1.0 / 6, 0.175, out var gpu), "无法读取 GPU 色块");
                    Near(gpu, red, 0.008f, name + " GPU preserves extended linear color");

                    // 同一夹具的 8 位源必须直传 GPU,由着色器完成 EOTF 与广色域矩阵,
                    // 颜色要与上面的 CPU F16 参考一致(ICC 夹具同样不能退回 CPU)。
                    using var image8 = await decoder.DecodeAsync(file, target, PixelEncoding.Rgba8, CancellationToken.None)
                        ?? throw new InvalidOperationException("JPEG 色卡 8 位解码失败: " + name);
                    RequireSmoke(image8.Encoding == PixelEncoding.Rgba8,
                        $"{name} 未走 8 位 GPU 线性化直传: {image8.Encoding}, cs={image8.ColorSpace}");
                    RequireSmoke(WindowsGpuColor.CanLinearizeOnGpu(image8.ColorSpace, image8.IccProfile),
                        $"{name} 8 位产物无法在 GPU 上线性化: cs={image8.ColorSpace}, icc={image8.IccProfile.Length}");
                    _photo.SetImage(image8, name.GetHashCode());
                    _photo.FitToView();
                    RequireSmoke(_photo.TryReadDisplayPixel(1.0 / 6, 0.175, out var gpu8), "无法读取 8 位 GPU 色块");
                    Near(gpu8, red, 0.003f, name + " 8-bit GPU linearization matches CPU F16");
                    checks.Add($"PASS JPEG {name} {(target.IsFull ? "Full" : "Proxy")}: F16 red={red}; GPU={gpu}; "
                        + $"8bit enc={image8.Encoding} cs={image8.ColorSpace} GPU={gpu8}");
                }
                using var thumbnail = await decoder.DecodeThumbnailAsync(file, 120, CancellationToken.None)
                    ?? throw new InvalidOperationException("JPEG 缩略图失败: " + name);
                RequireSmoke(thumbnail.Encoding == PixelEncoding.Bgra32 && thumbnail.ColorSpace == ImageColorSpace.Srgb,
                    "缩略图不是显式 sRGB: " + name);
            }

            var p3Profile = ReadProfile(WindowsAcceptanceFixtures.GetFile("jpeg/color-p3.jpg"));
            var srgbProfile = ReadProfile(WindowsAcceptanceFixtures.GetFile("jpeg/color-srgb.jpg"));
            var p3 = await Task.Run(() => WindowsDisplayTransform.FromProfile(p3Profile, "acceptance P3 monitor"));
            var srgb = await Task.Run(() => WindowsDisplayTransform.FromProfile(srgbProfile, "acceptance sRGB monitor"));
            Near(p3.MapLinear(1, 0, 0), (0.822593f, 0.0332f, 0.017085f), 0.009f, "sRGB red on P3 monitor");
            Near(p3.MapLinear(1.224745f, -0.042058f, -0.019642f), (1, 0, 0), 0.009f, "P3 red must not clip to sRGB first");
            Near(srgb.MapLinear(0.25f, 0.25f, 0.25f), (0.25f, 0.25f, 0.25f), 0.005f, "sRGB monitor gray");
            float last = -1;
            for (int i = 0; i <= 255; i++)
            {
                float value = WindowsDisplayTransform.Decode(i / 255f);
                var gray = srgb.MapLinear(value, value, value);
                RequireSmoke(gray.R + 0.0001 >= last, "显示器灰阶 LUT 非单调");
                Near(gray, (value, value, value), 0.006f, "16-bit ICC LUT gray ramp");
                last = gray.R;
            }
            checks.Add("PASS skcms matrix/TRC 65-cube LUT: sRGB/P3 monitor reference, extended red and 256-step neutral monotonic ramp");
            var wcs = await Task.Run(() => WindowsDisplayTransform.FromProfile(srgbProfile, "acceptance WCS", useWcs: true));
            Near(wcs.MapLinear(0.25f, 0.25f, 0.25f), (0.25f, 0.25f, 0.25f), 0.006f, "WCS 16-bit source/target range");
            Near(wcs.MapLinear(0, 0, 0), (0, 0, 0), 0.003f, "WCS black");
            Near(wcs.MapLinear(1, 1, 1), (1, 1, 1), 0.006f, "WCS white");
            checks.Add("PASS WCS fallback: native 16-bit COLOR stride/range and black/midgray/white reference");
            // 先确认本机 D3D11VA 是否真的支持 8 位 4:2:0,再按"默认硬件路径/显式 CPU 路径"对拍。
            // 能力探测会建立硬件设备:放到线程池初始化,与产品解码线程同为 MTA,避免设备被绑在 UI 线程。
            var hevcHardware = WindowsHardwareHevcDecoder.Instance;
            bool hevc8Bit420 = await Task.Run(() => hevcHardware.IsAvailable && hevcHardware.Supports8Bit420);
            foreach (string name in new[] { "srgb", "p3" })
            {
                var file = new LocalFileRef(WindowsAcceptanceFixtures.GetFile("heif/color-" + name + ".heic"));
                long hardwareBefore = hevc8Bit420 ? hevcHardware.HardwareDecodeCount : 0;
                using var fast = await decoder.DecodeAsync(file, ProxyDecodeTarget.LongEdge(600), PixelEncoding.RgbaF16, CancellationToken.None)
                    ?? throw new InvalidOperationException("HEIF 主图解码失败");

                // 默认注册的就是 D3D11VA 常驻硬解池:命中时必须真的走完整图硬解,而不是静默软解。
                if (hevc8Bit420)
                {
                    RequireSmoke(hevcHardware.HardwareDecodeCount > hardwareBefore && hevcHardware.LastUsedHardware,
                        $"HEIF {name} 未命中 D3D11VA 整图硬解: decodes={hevcHardware.HardwareDecodeCount}, "
                        + $"lastHardware={hevcHardware.LastUsedHardware}");
                }

                var fallbackResult = await LibHeifDecoder.DecodePresentationWithDiagnosticsAsync(
                    file, ProxyDecodeTarget.LongEdge(600), CancellationToken.None);
                using var fallback = fallbackResult.Image
                    ?? throw new InvalidOperationException("HEIF 强制回落失败: " + fallbackResult.FailureReason);
                foreach (var uv in new[] { (1.0 / 6, 0.175), (0.5, 0.175), (5.0 / 6, 0.175), (0.5, 0.8) })
                    Near(Pixel(fast, uv.Item1, uv.Item2), Pixel(fallback, uv.Item1, uv.Item2), 0.025f, "HEIF fast/fallback " + name);
                RequireSmoke(fallback.ColorSpace == ImageColorSpace.LinearSrgb && fallback.Encoding == PixelEncoding.RgbaF16,
                    "HEIF 回落丢失浮点工作空间");

                // 色彩对拍:临时停用硬件,用 CPU pvhevc 解同图同尺寸,整幅逐点比较线性 F16。
                double hardwareCpuDiff = double.NaN;
                if (hevc8Bit420)
                {
                    DecodedImage? cpuRef = null;
                    FastHeifDecoder.ConfigureHardwareDecoder(null);
                    try
                    {
                        cpuRef = await decoder.DecodeAsync(file, ProxyDecodeTarget.LongEdge(600), PixelEncoding.RgbaF16, CancellationToken.None)
                            ?? throw new InvalidOperationException("HEIF CPU pvhevc 参考解码失败: " + name);
                    }
                    finally
                    {
                        FastHeifDecoder.ConfigureHardwareDecoder(WindowsHardwareHevcDecoder.Instance);
                    }

                    using (cpuRef)
                    {
                        RequireSmoke(cpuRef.Width == fast.Width && cpuRef.Height == fast.Height,
                            $"HEIF 硬件/CPU 产物尺寸不一致: {fast.Width}x{fast.Height} vs {cpuRef.Width}x{cpuRef.Height}");
                        hardwareCpuDiff = AverageF16Difference(fast, cpuRef);
                        RequireSmoke(hardwareCpuDiff <= 0.003,
                            $"HEIF {name} 硬件/CPU 平均 F16 绝对误差超限: {hardwareCpuDiff:F6} > 0.003");
                    }
                }

                _photo.SetImage(fast, name.GetHashCode());
                _photo.FitToView();
                RequireSmoke(_photo.TryReadDisplayPixel(0.5, 0.175, out var gpu), "HEIF 上屏失败");
                Near(gpu, Pixel(fast, 0.5, 0.175), 0.008f, "HEIF actual GPU");
                checks.Add("PASS HEIF " + name + ": real fast/fallback F16 color agreement and GPU upload"
                    + (hevc8Bit420
                        ? $"; D3D11VA whole-image hardware decode hit, CPU pvhevc avg F16 diff={hardwareCpuDiff:F6}<=0.003"
                        : "; D3D11VA 8-bit 4:2:0 unavailable, CPU pvhevc path verified"));
            }
            if (!hevc8Bit420)
            {
                checks.Add("SKIP HEIF D3D11VA hardware comparison: GPU/decoder does not support 8-bit 4:2:0");
            }
            // 输入素材先于硬件能力校验:缺 RAW 也必须在预检就失败,只有缺 RAW codec 才 SKIP。
            string rawPath = WindowsAcceptanceFixtures.GetFile("raw/A7C01489.ARW");
            await CheckFitExactDecodersAsync(rawPath, decoder, checks);
            if (WindowsRawDecoder.IsAvailable(".arw"))
            {
                var declaration = WindowsRawDecoder.TryGetSourceColor(rawPath)
                    ?? throw new InvalidOperationException("WIC RAW 色彩上下文读取失败");
                using var raw = await Task.Run(() => WindowsRawDecoder.DecodeFull(rawPath, CancellationToken.None, out _))
                    ?? throw new InvalidOperationException("WIC RAW 实际解码失败");
                RequireSmoke(raw.ColorSpace == declaration.ColorSpace && raw.IccProfile.Length == declaration.IccLength
                    && raw.Encoding == PixelEncoding.Bgra32, "WIC RAW 标签与实际声明不一致或虚标精度");
                checks.Add($"PASS WIC RAW source declaration and actual Bgra32 decode: {declaration.ColorSpace}, ICC={declaration.IccLength}B");
                await CheckRawFullResolutionCacheAsync(rawPath, checks);
                await CheckRawSourceReuseAsync(rawPath, checks);
                await CheckRawQuickPreviewAsync(WindowsAcceptanceFixtures.GetFile("jpeg/color-srgb.jpg"), checks);
            }
            else checks.Add("SKIP WIC RAW source declaration: RAW codec not installed");

            using var patch = SolidLinear(1.224745f, -0.042058f, -0.019642f);
            _photo.SetImage(patch, int.MaxValue);
            _photo.FitToView();
            foreach (var transform in new[] { p3, srgb, WindowsDisplayTransform.SystemManaged, WindowsDisplayTransform.ForSystemManaged(2), p3 })
            {
                _photo.SetDisplayTransformForChecks(transform);
                RequireSmoke(_photo.TryReadDisplayPixel(0.5, 0.5, out var gpu), "显示器转换 GPU 回读失败");
                Near(gpu, transform.MapLinear(1.224745f, -0.042058f, -0.019642f), 0.008f, "GPU monitor transform");
                RequireSmoke(_photo.CurrentTextureSize == (320, 200), "换显示器不应重解源图");
            }
            checks.Add("PASS GPU output switching: P3 -> sRGB -> Advanced Color bypass -> P3; same source texture, no double ICC conversion");

            _photo.SetDisplayTransformForChecks(WindowsDisplayColor.Current);
            string scenario = Path.Combine(directory, "p3", "color-p3.jpg");
            await OpenPathsAsync([scenario]);
            await WaitForSmokeAsync(() => _session.Image != null && _main.CurrentFile?.Name == "color-p3.jpg", "真实文件打开上屏");
            await WaitForUploadAsync("色彩主图上传");
            var originalFrame = _session.Image;
            _photo.UpdateDisplayColor();
            RequireSmoke(ReferenceEquals(originalFrame, _session.Image), "输出更新改动了共享源缓存");
            checks.Add("PASS real open/session/upload and display refresh: source instance retained");
            checks.Add("BOUNDARY physical display gamut/calibration, HDR/ACM toggle, Win10 and real cross-monitor comparison require matching hardware; GPU readback is not a colorimeter");
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            checks.Add("FAIL " + ex);
            NativeStartupLog.Fail("color acceptance", ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            File.WriteAllText(report, JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
            Close();
        }
    }

    /// <summary>四通路按 <see cref="ProxyDecodeTarget.Fit(ProxyFitBox)"/> 精准解码的尺寸验收(<c>--pv-native-color</c>),只读夹具。</summary>
    /// <remarks>
    /// 800×400 适应区的高 400 是 3:2 横图的约束边,解析出的长边是 600 而非框长边的 800:
    /// 产物长边落在 600 才证明走的是 FitExact。RAW 通路仅在对应 WIC 解码器在位时执行。
    /// </remarks>
    private static async Task CheckFitExactDecodersAsync(string rawPath, WindowsPresentationDecoder decoder, List<string> checks)
    {
        var fitBox = new ProxyFitBox(800, 400);
        var target = ProxyDecodeTarget.Fit(fitBox);
        var paths = new List<string>();

        using (var jpeg = await decoder.DecodeAsync(
            new LocalFileRef(WindowsAcceptanceFixtures.GetFile("jpeg/color-p3.jpg")), target,
            PixelEncoding.RgbaF16, CancellationToken.None)
            ?? throw new InvalidOperationException("JPEG 适应区解码失败"))
        {
            paths.Add(RequireFitExact(jpeg, fitBox, "jpeg"));
        }

        using (var jpeg8 = await decoder.DecodeAsync(
            new LocalFileRef(WindowsAcceptanceFixtures.GetFile("jpeg/color-p3.jpg")), target,
            PixelEncoding.Rgba8, CancellationToken.None)
            ?? throw new InvalidOperationException("JPEG 适应区 8 位解码失败"))
        {
            paths.Add(RequireFitExact(jpeg8, fitBox, "jpeg-rgba8", eightBit: true));
        }

        using (var fast = await decoder.DecodeAsync(
            new LocalFileRef(WindowsAcceptanceFixtures.GetFile("heif/color-p3.heic")), target,
            PixelEncoding.RgbaF16, CancellationToken.None)
            ?? throw new InvalidOperationException("HEIF 快速路径适应区解码失败"))
        {
            paths.Add(RequireFitExact(fast, fitBox, "heif-fast"));
        }

        var fallbackResult = await LibHeifDecoder.DecodePresentationWithDiagnosticsAsync(
            new LocalFileRef(WindowsAcceptanceFixtures.GetFile("heif/color-p3.heic")), target, CancellationToken.None);
        using (var fallback = fallbackResult.Image
            ?? throw new InvalidOperationException("HEIF 回落适应区解码失败: " + fallbackResult.FailureReason))
        {
            paths.Add(RequireFitExact(fallback, fitBox, "heif-fallback"));
        }

        bool rawAvailable = WindowsRawDecoder.IsAvailable(".arw");
        if (rawAvailable)
        {
            using var raw = await decoder.DecodeAsync(new LocalFileRef(rawPath), target,
                PixelEncoding.RgbaF16, CancellationToken.None)
                ?? throw new InvalidOperationException("WIC RAW 适应区解码失败");
            paths.Add(RequireFitExact(raw, fitBox, "wic-raw"));
        }

        checks.Add("PASS ProxyDecodeTarget.Fit (800x400): " + string.Join(", ", paths)
            + " - 3:2 fit resolves to a 600px long edge from the 400px height constraint, not the 800px box edge");
        if (!rawAvailable) checks.Add("SKIP ProxyDecodeTarget.Fit WIC RAW: RAW codec not installed");
    }

    /// <summary>按适应区目标校验产物口径与实际长边,返回可读摘要;不符即失败。</summary>
    private static string RequireFitExact(DecodedImage image, ProxyFitBox box, string label, bool eightBit = false)
    {
        if (eightBit)
        {
            RequireSmoke(image.Encoding == PixelEncoding.Rgba8
                && WindowsGpuColor.CanLinearizeOnGpu(image.ColorSpace, image.IccProfile),
                label + " 适应区产物不是可 GPU 线性化的 8 位 RGBA");
        }
        else
        {
            RequireSmoke(image.Encoding == PixelEncoding.RgbaF16 && image.ColorSpace == ImageColorSpace.LinearSrgb,
                label + " 适应区产物不是线性 F16");
        }

        int expected = box.ResolveMaxLongEdge(image.SourceWidth, image.SourceHeight, image.Orientation)
            ?? throw new InvalidOperationException(label + " 适应区未按源图缩小");
        int actual = Math.Max(image.Width, image.Height);
        RequireSmoke(Math.Abs(actual - expected) <= 1,
            $"{label} 适应区长边不符: actual={image.Width}x{image.Height}, expectedLong={expected}");
        RequireSmoke(actual < box.LongEdge,
            $"{label} 适应区退化为长边口径: actualLong={actual}, boxLongEdge={box.LongEdge}");
        return $"{label}={image.Width}x{image.Height}";
    }

    /// <summary>RAW 内嵌预览作为 <see cref="IQuickPreviewDecoder"/> 的顶替验收(<c>--pv-native-color</c>),只读夹具。</summary>
    /// <remarks>
    /// 顶替预览必须与正式代理共用同一全分辨率源尺寸与方向,否则代理产物换入时会出现横竖翻转;
    /// 8 位源可由 GPU 线性化时直接交付 <see cref="PixelEncoding.Rgba8"/>,复杂 ICC 才回退线性 F16。
    /// 取消语义与"非 RAW 不提供"同样按接口契约断言。
    /// </remarks>
    private async Task CheckRawQuickPreviewAsync(string srgbJpegPath, List<string> checks)
    {
        var decoder = new WindowsPresentationDecoder();
        IQuickPreviewDecoder quick = decoder;
        RequireSmoke(!quick.HasQuickPreview(new LocalFileRef(srgbJpegPath)), "非 RAW 文件被误报为可提供顶替预览");

        var summaries = new List<string>();
        foreach (string relative in new[] { "raw/A7C01489.ARW", "raw/A7C01495.ARW" })
        {
            var rawFile = new LocalFileRef(WindowsAcceptanceFixtures.GetFile(relative));
            RequireSmoke(quick.HasQuickPreview(rawFile), "RAW 未声明可提供顶替预览: " + rawFile.Name);
            using (var preview = await quick.DecodeQuickPreviewAsync(rawFile, CancellationToken.None)
                ?? throw new InvalidOperationException("RAW 顶替预览解码失败: " + rawFile.Name))
            {
                bool gpuReady = preview.Encoding switch
                {
                    PixelEncoding.Rgba8 => WindowsGpuColor.CanLinearizeOnGpu(preview.ColorSpace, preview.IccProfile),
                    PixelEncoding.RgbaF16 => preview.ColorSpace == ImageColorSpace.LinearSrgb,
                    _ => false,
                };
                RequireSmoke(gpuReady, "RAW 顶替预览未落到可 GPU 线性化的展示编码: " + rawFile.Name
                    + $", enc={preview.Encoding}, cs={preview.ColorSpace}");
                RequireSmoke(preview.Width > 0 && preview.Height > 0 && Math.Max(preview.Width, preview.Height) <= 2048,
                    $"RAW 顶替预览尺寸越界: {preview.Width}x{preview.Height}");

                using (var reference = await decoder.DecodeAsync(rawFile,
                    ProxyDecodeTarget.Fit(new ProxyFitBox(800, 600)), PixelEncoding.RgbaF16, CancellationToken.None)
                    ?? throw new InvalidOperationException("RAW 正式代理参考解码失败: " + rawFile.Name))
                {
                    RequireSmoke(preview.SourceWidth == reference.SourceWidth
                        && preview.SourceHeight == reference.SourceHeight,
                        $"RAW 顶替预览与正式代理源尺寸不一致: {preview.SourceWidth}x{preview.SourceHeight} vs "
                        + $"{reference.SourceWidth}x{reference.SourceHeight}");
                    RequireSmoke(preview.Orientation == reference.Orientation,
                        $"RAW 顶替预览与正式代理方向不一致: {preview.Orientation} vs {reference.Orientation}");
                }

                RequireQuickPreviewContent(preview, rawFile.Name);

                // 渲染层实际接收:8 位源在 32 MB 以内同步上屏,纹理尺寸必须与产物一致。
                _photo.SetImage(preview, rawFile.Name.GetHashCode());
                _photo.FitToView();
                await WaitForUploadAsync("RAW 顶替预览上屏: " + rawFile.Name);
                RequireSmoke(_photo.CurrentTextureSize == (preview.Width, preview.Height),
                    $"RAW 顶替预览未按产物尺寸上屏: {_photo.CurrentTextureSize} vs {preview.Width}x{preview.Height}");

                summaries.Add($"{rawFile.Name}={preview.Width}x{preview.Height} {preview.Encoding}/{preview.ColorSpace} "
                    + $"src={preview.SourceWidth}x{preview.SourceHeight} orientation={preview.Orientation}");
            }

            bool cancelled = false;
            try
            {
                using var ignored = await quick.DecodeQuickPreviewAsync(rawFile, new CancellationToken(canceled: true));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            RequireSmoke(cancelled, "RAW 顶替预览未响应已取消的令牌: " + rawFile.Name);
        }

        checks.Add("PASS RAW IQuickPreviewDecoder (STATE-01): embedded JPEG gives a GPU-linearizable 8-bit RGBA "
            + "or linear F16 preview capped at 2048 long edge and accepted by the real upload path, "
            + "source geometry/orientation identical to the real proxy, non-RAW rejected and pre-canceled token throws; "
            + string.Join("; ", summaries));
    }

    /// <summary>顶替预览必须是真实内容:均匀采样不全为同一常量值,也不是纯黑空图。</summary>
    private static void RequireQuickPreviewContent(DecodedImage image, string label)
    {
        var first = Pixel(image, 0.1, 0.1);
        bool varied = false;
        bool lit = first.R != 0 || first.G != 0 || first.B != 0;
        foreach (var uv in new[] { (0.3, 0.75), (0.5, 0.5), (0.7, 0.25), (0.9, 0.9) })
        {
            var sample = Pixel(image, uv.Item1, uv.Item2);
            varied |= sample != first;
            lit |= sample.R != 0 || sample.G != 0 || sample.B != 0;
        }

        RequireSmoke(varied, label + " 顶替预览采样像素为同一常量值");
        RequireSmoke(lit, label + " 顶替预览采样像素全黑");
    }

    private static async Task CheckRawFullResolutionCacheAsync(string path, List<string> checks)
    {
        var file = new LocalFileRef(path);
        var key = file.StorageId.Value;
        BitmapLoader.RemoveCached(key, ImageSizeClass.Proxy);
        BitmapLoader.RemoveCached(key, ImageSizeClass.Full);
        try
        {
            {
                using var proxy = await BitmapLoader.GetBitmapAsync(file, DecodeSizeHint.ProxyTo(7680),
                    DecodePriority.P0_Current, CancellationToken.None)
                    ?? throw new InvalidOperationException("RAW 源分辨率代理未解码");
                RequireSmoke(proxy.Width == proxy.SourceWidth && proxy.Height == proxy.SourceHeight,
                    "RAW 验收请求未取得源分辨率像素");
                using var synchronous = BitmapLoader.TryAcquireCached(file, DecodeSizeHint.Full);
                RequireSmoke(ReferenceEquals(proxy, synchronous), "Full 同步缓存查询未复用源分辨率代理");
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                using var full = await BitmapLoader.GetBitmapAsync(file, DecodeSizeHint.Full,
                    DecodePriority.P0_Current, CancellationToken.None);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                RequireSmoke(ReferenceEquals(proxy, full), "Full 请求重复开发了已有源分辨率 RAW");
                RequireSmoke(!BitmapLoader.IsInCache(key, ImageSizeClass.Full), "复用时不应额外创建 Full 缓存条目");
                checks.Add($"PASS WIC RAW source-resolution proxy reused by synchronous/async Full request: "
                    + $"same instance, {proxy.Width}x{proxy.Height}, {proxy.Encoding}, no extra cache entry, request={elapsed:F2}ms");
            }

            // 生产策略:代理目标只决定是否值得解,8 位 RAW 源直接交付全分辨率像素;
            // 紧接的 Full 请求借同一实例,既不重复开发 WIC,也不额外建 Full 缓存项。
            BitmapLoader.RemoveCached(key, ImageSizeClass.Proxy);
            BitmapLoader.RemoveCached(key, ImageSizeClass.Full);
            WindowsRawSourceCache.ResetForChecks();
            int developments = WindowsRawSourceCache.DevelopmentCount;
            using (var proxy8 = await BitmapLoader.GetBitmapAsync(file, DecodeSizeHint.ProxyTo(2000),
                DecodePriority.P0_Current, CancellationToken.None)
                ?? throw new InvalidOperationException("RAW 8 位源分辨率代理未解码"))
            {
                RequireSmoke(proxy8.Encoding == PixelEncoding.Rgba8
                    && WindowsGpuColor.CanLinearizeOnGpu(proxy8.ColorSpace, proxy8.IccProfile),
                    "RAW 生产代理未直接交付可 GPU 线性化的 8 位 RGBA: " + proxy8.Encoding + "/" + proxy8.ColorSpace);
                RequireSmoke(proxy8.Width == 7008 && proxy8.Height == 4672
                    && proxy8.Width == proxy8.SourceWidth && proxy8.Height == proxy8.SourceHeight,
                    $"RAW 8 位代理未直达源分辨率: {proxy8.Width}x{proxy8.Height}, "
                    + $"src={proxy8.SourceWidth}x{proxy8.SourceHeight}");
                int afterProxy = WindowsRawSourceCache.DevelopmentCount;
                RequireSmoke(afterProxy == developments + 1,
                    $"RAW 8 位冷代理未完成一次 WIC 开发: {developments}->{afterProxy}");

                using var full = await BitmapLoader.GetBitmapAsync(file, DecodeSizeHint.Full,
                    DecodePriority.P0_Current, CancellationToken.None)
                    ?? throw new InvalidOperationException("RAW 8 位 Full 请求未复用代理");
                RequireSmoke(ReferenceEquals(proxy8, full), "RAW Full 请求未复用 8 位源分辨率代理");
                RequireSmoke(WindowsRawSourceCache.DevelopmentCount == afterProxy, "RAW Full 请求重复开发了 8 位源");
                RequireSmoke(!BitmapLoader.IsInCache(key, ImageSizeClass.Full), "8 位源复用不应额外创建 Full 缓存项");
                checks.Add($"PASS WIC RAW 8-bit production proxy: ProxyTo(2000) -> full-resolution "
                    + $"{proxy8.Width}x{proxy8.Height} {proxy8.Encoding}, Full reuses the same instance "
                    + "with 0 extra WIC development and 0 extra Full cache entries");
            }
        }
        finally
        {
            BitmapLoader.RemoveCached(key, ImageSizeClass.Proxy);
            BitmapLoader.RemoveCached(key, ImageSizeClass.Full);
            WindowsRawSourceCache.ResetForChecks();
        }
    }

    private static (float R, float G, float B) Pixel(DecodedImage image, double u, double v)
    {
        int x = Math.Clamp((int)(image.Width * u), 0, image.Width - 1), y = Math.Clamp((int)(image.Height * v), 0, image.Height - 1);
        if (image.Encoding == PixelEncoding.Rgba8)
        {
            var span = image.Pixels.AsSpan(y * image.Stride + x * 4, 3);
            return (span[0] / 255f, span[1] / 255f, span[2] / 255f);
        }

        if (image.Encoding == PixelEncoding.RgbaF16)
        {
            var values = MemoryMarshal.Cast<byte, Half>(image.Pixels.AsSpan(y * image.Stride + x * 8, 8));
            return ((float)values[0], (float)values[1], (float)values[2]);
        }

        throw new InvalidOperationException("Pixel 采样只支持 Rgba8/RgbaF16: " + image.Encoding);
    }

    /// <summary>整幅三通道平均绝对误差(两张同尺寸线性 F16);用于硬件/CPU 解码路径对拍。</summary>
    private static double AverageF16Difference(DecodedImage left, DecodedImage right)
    {
        RequireSmoke(left.Encoding == PixelEncoding.RgbaF16 && right.Encoding == PixelEncoding.RgbaF16,
            "平均 F16 误差比较要求两张产物都是线性 F16");
        RequireSmoke(left.Width == right.Width && left.Height == right.Height,
            $"平均 F16 误差比较尺寸不一致: {left.Width}x{left.Height} vs {right.Width}x{right.Height}");
        double sum = 0;
        long count = 0;
        for (int y = 0; y < left.Height; y++)
        {
            var a = MemoryMarshal.Cast<byte, Half>(left.Pixels.AsSpan(y * left.Stride, left.Width * 8));
            var b = MemoryMarshal.Cast<byte, Half>(right.Pixels.AsSpan(y * right.Stride, right.Width * 8));
            for (int x = 0; x < left.Width * 4; x += 4)
            {
                sum += Math.Abs((float)a[x] - (float)b[x]);
                sum += Math.Abs((float)a[x + 1] - (float)b[x + 1]);
                sum += Math.Abs((float)a[x + 2] - (float)b[x + 2]);
                count += 3;
            }
        }

        return count == 0 ? 0 : sum / count;
    }

    private static void Near((float R, float G, float B) actual, (float R, float G, float B) expected, float tolerance, string message)
    {
        RequireSmoke(Math.Abs(actual.R - expected.R) <= tolerance && Math.Abs(actual.G - expected.G) <= tolerance
            && Math.Abs(actual.B - expected.B) <= tolerance, $"{message}: actual={actual}; expected={expected}; tolerance={tolerance}");
    }

    private static byte[] ReadProfile(string path)
    {
        using var stream = File.OpenRead(path);
        return JpegColorMetadata.Read(stream).IccProfile
            ?? throw new InvalidOperationException("ICC 夹具缺 profile");
    }

    private static string ClassifyManagedColor(float r, float g, float b, bool linear)
    {
        (string Name, float R, float G, float B)[] palette = [("红", 1, 0, 0), ("绿", 0, 1, 0), ("蓝", 0, 0, 1), ("黄", 1, 1, 0)];
        string best = string.Empty;
        double distance = double.MaxValue;
        foreach (var entry in palette)
        {
            var expected = linear ? WindowsDisplayColor.Current.MapLinear(entry.R, entry.G, entry.B)
                : WindowsDisplayColor.Current.MapToDevice(entry.R, entry.G, entry.B);
            double d = Math.Pow(r - Math.Clamp(expected.R, 0, 1), 2) + Math.Pow(g - Math.Clamp(expected.G, 0, 1), 2)
                + Math.Pow(b - Math.Clamp(expected.B, 0, 1), 2);
            if (d < distance) { distance = d; best = entry.Name; }
        }
        return best;
    }

    private static DecodedImage SolidLinear(float r, float g, float b)
    {
        var pixels = new byte[320 * 200 * 8];
        var halves = MemoryMarshal.Cast<byte, Half>(pixels.AsSpan());
        for (int at = 0; at < halves.Length; at += 4)
        {
            halves[at] = (Half)r; halves[at + 1] = (Half)g; halves[at + 2] = (Half)b; halves[at + 3] = (Half)1;
        }
        return new DecodedImage(pixels, 320, 200, 320 * 8, PixelEncoding.RgbaF16, ImageColorSpace.LinearSrgb);
    }
}
