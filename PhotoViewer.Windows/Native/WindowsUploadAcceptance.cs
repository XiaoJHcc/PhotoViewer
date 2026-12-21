using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Windows.Core;
using SkiaSharp;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Windows.Native;

internal sealed partial class WindowsPhotoView
{
    internal (int Recent, long Spare, long Staging, long Total) TextureMemoryForChecks
        => (_textureCache.RecentCount, _textureCache.SpareBytes, _stagedUpload?.Bytes ?? 0,
            System.Threading.Interlocked.Read(ref _gpuBytes));

    /// <summary>
    /// 按 <c>RenderScene</c> 的同一套公式算出本帧照片的绘制矩形(物理像素)与是否吸附到物理整像素,供验收直接核对。
    /// 已释放、无纹理或尚未布局时返回全零且未吸附。
    /// </summary>
    /// <returns>绘制矩形(左、上、宽、高)与是否发生整像素吸附。</returns>
    internal (double Left, double Top, double Width, double Height, bool Snapped) ComputeRenderSnapForChecks()
    {
        if (_disposed || _textureCache.Current is not { } current || !_laidOut)
        {
            return (0, 0, 0, 0, false);
        }

        double raster = PhysicalPixelsPerDip;
        double drawWidth = DisplayWidth * _viewport.Scale * raster;
        double drawHeight = DisplayHeight * _viewport.Scale * raster;
        double centerX = _pixelWidth * 0.5 + _viewport.PanX * raster;
        double centerY = _pixelHeight * 0.5 + _viewport.PanY * raster;
        return PhotoRenderSnap.ComputeDrawRectPixels(_pixelWidth, _pixelHeight, drawWidth, drawHeight,
            centerX, centerY, _viewport.IsFit, current.Width, current.Height, _viewport.Orientation);
    }

    /// <summary>当前是否处于适应态;吸附只在适应态静止时生效,验收据此断言离开/回到适应态的吸附状态。</summary>
    internal bool IsFitForChecks => _viewport.IsFit;
}

internal sealed partial class WindowsMainWindow
{
    internal async Task RunUploadAcceptanceAsync()
    {
        var checks = new List<string>();
        try
        {
            await WaitForSmokeAsync(() => _photo.PhysicalViewport.Width > 1, "上传专项视口");
            await RunUploadChecksAsync(checks);
            Environment.ExitCode = 0;
        }
        catch (Exception ex)
        {
            checks.Add("FAIL " + ex);
            NativeStartupLog.Fail("upload acceptance", ex);
            Environment.ExitCode = 1;
        }
        finally
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(SmokeOutputDirectory, "upload-checks.json"),
                System.Text.Json.JsonSerializer.Serialize(checks, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Close();
        }
    }

    private async Task RunUploadChecksAsync(List<string> checks)
    {
        var original = _main.CurrentFile;
        var provider = WindowsNativeApplication.MemoryBudgetProvider;
        var submitted = new List<int>();
        void OnSubmitted(DecodedImage image, int generation) => submitted.Add(generation);
        _main.CurrentFile = null;
        _photo.SetDisplayTransformForChecks(WindowsDisplayTransform.SystemManaged);
        _photo.FrameSubmitted += OnSubmitted;
        using var small = SolidLinear(0.2f, 0.3f, 0.4f);
        using var first = UploadFixture(3000, 2000, 0.1f);
        using var second = UploadFixture(3000, 2000, 0.6f);
        try
        {
            _photo.SetImage(small, -100);
            RequireSmoke(submitted.SequenceEqual([-100]), "同步帧未在 Present 返回后通知");
            long before = _photo.TextureMemoryForChecks.Total;
            _photo.SetImage(first, -101);
            RequireSmoke(_photo.IsUploadPending && _photo.CurrentTextureSize == (320, 200),
                "后台上传未保持前帧或待提交状态提前结束");
            var inFlight = _photo.TextureMemoryForChecks;
            RequireSmoke(inFlight.Staging >= 3000L * 2000 * 8 && inFlight.Total >= before + inFlight.Staging,
                "在途 staging 未纳入纹理客户端账");
            RequireSmoke(!submitted.Contains(-101), "异步帧在纹理绑定前提前通知");
            _photo.SetImage(second, -102);
            RequireSmoke(_photo.IsUploadPending && !submitted.Contains(-102), "接力目标的待提交状态丢失");
            await WaitForSmokeAsync(() => submitted.Contains(-102), "后台上传最新代际提交");
            await WaitForUploadAsync("后台上传接力收尾");
            RequireSmoke(!submitted.Contains(-101) && _photo.CurrentTextureSize == (3000, 2000),
                "过期代际被上屏或最新帧未提交");
            _photo.SetDisplayTransformForChecks(WindowsDisplayTransform.SystemManaged);
            RequireSmoke(_photo.TryReadDisplayPixel(0.5, 0.5, out var pixel), "后台上传像素不可读");
            Near(pixel, (0.6f, 0.6f, 0.6f), 0.008f, "后台拷贝真实像素");
            RequireSmoke(_photo.TextureMemoryForChecks.Staging == 0, "后台上传完成后仍记在途 staging");
            checks.Add("PASS upload submission: async waits for target generation Present; old frame retained; superseded generation not signalled; staging accounted; GPU pixels exact");

            await RunFitSnapGpuChecksAsync(checks);
            await RunFitExactProxyChecksAsync(checks);
            await RunRgba8UploadChecksAsync(checks);

            WindowsNativeApplication.InitializeMemoryBudget(new UploadPressureBudget(provider.GetBudgetBytes(), 18));
            await Task.Delay(80);
            RequireSmoke(MemoryGovernor.CurrentLevel == PressureLevel.Caution, "压力替身未进入 Caution");
            _photo.SetImage(first, -103);
            await WaitForUploadAsync("压力下首帧提交");
            _photo.SetImage(second, -104);
            await WaitForUploadAsync("持续压力下第二帧提交");
            _photo.SetImage(small, -105);
            var caution = _photo.TextureMemoryForChecks;
            RequireSmoke(caution.Recent > 0 && caution.Staging == 0,
                "Caution 切图后最近窗口纹理未保留");
            checks.Add("PASS sustained Caution: repeated synchronous/asynchronous switches retain the recent window");

            WindowsNativeApplication.InitializeMemoryBudget(new UploadPressureBudget(provider.GetBudgetBytes(), 10));
            await WaitForSmokeAsync(() => _photo.TextureMemoryForChecks is { Recent: 0, Spare: 0 },
                "Warning 压力下最近窗口纹理未清空");
            checks.Add("PASS Warning: recent window and spare texture are cleared");
        }
        finally
        {
            _photo.FrameSubmitted -= OnSubmitted;
            WindowsNativeApplication.InitializeMemoryBudget(provider);
            for (int i = 0; i < 3; i++) MemoryGovernor.EvaluateNow();
            _photo.SetImage(null, -106);
            _photo.SetDisplayTransformForChecks(WindowsDisplayColor.Current);
            _main.CurrentFile = original;
            if (original != null)
            {
                await WaitForSmokeAsync(() => _session.Image != null, "上传检查后恢复原图");
                await WaitForUploadAsync("上传检查后恢复纹理");
            }
        }
    }

    /// <summary>
    /// 8 位 <see cref="PixelEncoding.Rgba8"/> 上传与着色器线性化专项:
    /// 大图按 4 B/px 走后台暂存,GPU 中心像素等于 Display P3 线性红;
    /// 同尺寸 Rgba8(sRGB) 与 RgbaF16(LinearSrgb) 交替上传,空纹理只按尺寸+格式复用。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    /// <returns>检查完成后的任务。</returns>
    private async Task RunRgba8UploadChecksAsync(List<string> checks)
    {
        var provider = WindowsNativeApplication.MemoryBudgetProvider;
        _photo.SetDisplayTransformForChecks(WindowsDisplayTransform.SystemManaged);
        _photo.SetImage(null, -119);
        await WaitForUploadAsync("8 位上传专项清空当前图");

        // 从确定的空纹理状态开始:Warning 会清空最近纹理与空纹理,随后恢复正常级别并等过恢复观察期。
        WindowsNativeApplication.InitializeMemoryBudget(new UploadPressureBudget(provider.GetBudgetBytes(), 10));
        try
        {
            await WaitForSmokeAsync(() => _photo.TextureMemoryForChecks is { Recent: 0, Spare: 0 },
                "8 位上传专项清空纹理缓存");
        }
        finally
        {
            WindowsNativeApplication.InitializeMemoryBudget(provider);
        }

        for (int i = 0; i < 3; i++) MemoryGovernor.EvaluateNow();
        await WaitForSmokeAsync(
            () => MemoryGovernor.CurrentLevel == PressureLevel.Normal && !MemoryGovernor.InRecoveryHold,
            "8 位上传专项恢复内存级别");

        // 4000×3000 Rgba8 Display P3 纯红 = 48 MB > 32 MB:必须走后台暂存,并按 4 B/px 而非 8 B/px 分配。
        using (var p3Red = SolidRgba8(4000, 3000, 255, 0, 0, ImageColorSpace.DisplayP3))
        {
            _photo.SetImage(p3Red, -120);
            RequireSmoke(_photo.IsUploadPending, "4000×3000 Rgba8 未走后台暂存上传");
            long staging = _photo.TextureMemoryForChecks.Staging;
            RequireSmoke(staging >= 4000L * 3000 * 4 && staging < 4000L * 3000 * 8,
                $"Rgba8 在途 staging 不是 4 B/px: {staging} bytes");
            await WaitForUploadAsync("Rgba8 大图暂存上传");
            RequireSmoke(_photo.CurrentTextureSize == (4000, 3000),
                $"Rgba8 大图未按 4000×3000 上屏: {_photo.CurrentTextureSize}");
            RequireSmoke(_photo.TextureMemoryForChecks.Staging == 0, "Rgba8 大图完成后仍记在途 staging");
            RequireSmoke(_photo.TryReadDisplayPixel(0.5, 0.5, out var center), "Display P3 Rgba8 中心像素不可读");
            Near(center, (1.224745f, -0.042058f, -0.019642f), 0.008f, "Display P3 8-bit shader linearization");
            checks.Add($"PASS 8-bit Rgba8 staged upload: 4000×3000 Display P3 red, staging={staging} bytes "
                + "(4 B/px, not 8), GPU center matches linear Display P3 red within 0.008");
        }

        // 同尺寸 320×200 交替上传 Rgba8(sRGB) 与 RgbaF16(LinearSrgb):空纹理必须按尺寸+格式隔离。
        var fixtures = new List<DecodedImage>();
        try
        {
            for (int i = 0; i < 9; i++)
            {
                var image = SolidRgba8(320, 200, (byte)(i * 20), 128, 192, ImageColorSpace.Srgb);
                fixtures.Add(image);
                _photo.SetImage(image, -130 - i);
                await WaitForUploadAsync($"Rgba8 空纹理准备 {i}");
            }

            long rgba8Spare = _photo.TextureMemoryForChecks.Spare;
            RequireSmoke(rgba8Spare >= 320L * 200 * 4 && rgba8Spare < 320L * 200 * 8,
                $"Rgba8 空纹理字节数不符: {rgba8Spare}");

            using var f16 = SolidLinear(0.25f, 0.5f, 0.75f);
            long reuseBeforeF16 = WindowsUploadStats.ReuseCount;
            _photo.SetImage(f16, -140);
            await WaitForUploadAsync("RgbaF16 交替上传");
            RequireSmoke(_photo.CurrentTextureSize == (320, 200),
                $"RgbaF16 交替上传未上屏: {_photo.CurrentTextureSize}");
            RequireSmoke(WindowsUploadStats.ReuseCount == reuseBeforeF16,
                "RgbaF16 复用了 Rgba8 空纹理(格式未隔离)");
            RequireSmoke(_photo.TextureMemoryForChecks.Spare == rgba8Spare,
                $"RgbaF16 上传改动了 Rgba8 空纹理: {_photo.TextureMemoryForChecks.Spare} vs {rgba8Spare}");
            RequireSmoke(_photo.TryReadDisplayPixel(0.5, 0.5, out var f16Pixel), "RgbaF16 交替上传像素不可读");
            Near(f16Pixel, (0.25f, 0.5f, 0.75f), 0.008f, "RgbaF16 交替上传像素");

            using var rgba8 = SolidRgba8(320, 200, 32, 96, 160, ImageColorSpace.Srgb);
            long reuseBefore8 = WindowsUploadStats.ReuseCount;
            _photo.SetImage(rgba8, -141);
            await WaitForUploadAsync("Rgba8 空纹理复用");
            RequireSmoke(WindowsUploadStats.ReuseCount == reuseBefore8 + 1,
                "Rgba8 未复用同格式空纹理");
            RequireSmoke(_photo.CurrentTextureSize == (320, 200),
                $"Rgba8 复用后未上屏: {_photo.CurrentTextureSize}");
            RequireSmoke(_photo.TryReadDisplayPixel(0.5, 0.5, out var rgba8Pixel), "Rgba8 复用像素不可读");
            var expected = (WindowsDisplayTransform.Decode(32 / 255f),
                WindowsDisplayTransform.Decode(96 / 255f), WindowsDisplayTransform.Decode(160 / 255f));
            Near(rgba8Pixel, expected, 0.008f, "Rgba8 空纹理复用像素");

            checks.Add("PASS 8-bit Rgba8 upload: 320×200 sRGB and linear F16 alternate without cross-format spare reuse; "
                + "Rgba8 reuses its own spare texture and the shader-linearized pixels stay exact");
        }
        finally
        {
            foreach (var image in fixtures) image.Dispose();
        }
    }

    /// <summary>
    /// 适应态整像素吸附的 GPU 像素回读：把照片中心放到半像素上(适应区内边距左右、上下各差 1 DIP),
    /// 未吸附时中心必然跨相邻纹素而出现双线性灰边,吸附后每个屏幕像素正好取一个纹素。
    /// 方向 1 用 1 像素棋盘格同时验证两个轴;EXIF 方向 6 用未旋转的 1 像素竖条纹验证旋转后变成屏幕横条纹
    /// (同行相邻相同、同列相邻相反),同时核验方向码在着色器里的应用。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    /// <returns>检查完成后的任务。</returns>
    private async Task RunFitSnapGpuChecksAsync(List<string> checks)
    {
        var insets = _photo.FitInsets;
        _photo.SetDisplayTransformForChecks(WindowsDisplayTransform.SystemManaged);
        try
        {
            _photo.SetFitInsets(new EdgeInsets(101, 51, 100, 50));
            _photo.FitToView();
            var (fitWidth, fitHeight) = _photo.PhysicalFitViewport;
            RequireSmoke(fitWidth >= 64 && fitHeight >= 64, $"吸附检查的适应区过小: {fitWidth}x{fitHeight}");

            // 方向 1:逻辑源 3000×2000,代理纹理长边按适应区解析,棋盘格在未旋转坐标里按 x+y 奇偶生成。
            int longEdge = new ProxyFitBox(fitWidth, fitHeight).ResolveMaxLongEdge(3000, 2000, 1) ?? 3000;
            int texWidth = longEdge;
            int texHeight = Math.Max(1, (int)Math.Round(longEdge * 2000.0 / 3000.0));
            using (var checker = SnapPatternFixture(texWidth, texHeight, 3000, 2000, 1, verticalStripes: false))
            {
                _photo.SetImage(checker, -110);
                _photo.FitToView();
                await WaitForSmokeAsync(() => !_photo.IsUploadPending && _photo.CurrentTextureSize == (texWidth, texHeight),
                    "棋盘格吸附素材上屏");
                var snap = _photo.ComputeRenderSnapForChecks();
                RequireSmoke(snap.Snapped, $"适应态未吸附到物理整像素: {snap}");
                RequireSmoke(Math.Abs(snap.Width - texWidth) < 0.01 && Math.Abs(snap.Height - texHeight) < 0.01,
                    $"吸附矩形未取代理纹理尺寸: {snap.Width:0.##}x{snap.Height:0.##} vs {texWidth}x{texHeight}");
                RequireSmoke(_photo.TryReadBackBufferSrgb((int)snap.Left + (int)(snap.Width / 2) - 8,
                        (int)snap.Top + (int)(snap.Height / 2) - 8, 16, 16, out var checkerPixels, out var checkerRowBytes),
                    "棋盘格中心像素回读失败");
                CheckSnapReadback(checkerPixels, checkerRowBytes, horizontalNeighborsDiffer: true, stage: "方向 1 棋盘格");

                _photo.ZoomBy(1.37);
                RequireSmoke(!_photo.IsFitForChecks && !_photo.ComputeRenderSnapForChecks().Snapped,
                    "离开适应态后仍在吸附");
                _photo.FitToView();
                RequireSmoke(_photo.IsFitForChecks && _photo.ComputeRenderSnapForChecks().Snapped,
                    "回到适应态后未重新吸附");
            }

            // 方向 6:未旋转纹理 2000 宽 × 3000 高显示朝向的竖图,屏幕显示宽高互换;
            // 未旋转坐标里的竖条纹经顺时针 90° 后必须变成屏幕横条纹。
            int rawWidth = new ProxyFitBox(fitWidth, fitHeight).ResolveMaxLongEdge(3000, 2000, 6) ?? 3000;
            int rawHeight = Math.Max(1, (int)Math.Round(rawWidth * 2000.0 / 3000.0));
            using (var rotated = SnapPatternFixture(rawWidth, rawHeight, 3000, 2000, 6, verticalStripes: true))
            {
                _photo.SetImage(rotated, -111);
                _photo.FitToView();
                await WaitForSmokeAsync(() => !_photo.IsUploadPending && _photo.CurrentTextureSize == (rawWidth, rawHeight),
                    "方向 6 条纹素材上屏");
                var snap = _photo.ComputeRenderSnapForChecks();
                RequireSmoke(snap.Snapped, $"方向 6 适应态未吸附到物理整像素: {snap}");
                RequireSmoke(Math.Abs(snap.Width - rawHeight) < 0.01 && Math.Abs(snap.Height - rawWidth) < 0.01,
                    $"方向 6 吸附矩形未按显示朝向取尺寸: {snap.Width:0.##}x{snap.Height:0.##} vs {rawHeight}x{rawWidth}");
                RequireSmoke(_photo.TryReadBackBufferSrgb((int)snap.Left + (int)(snap.Width / 2) - 8,
                        (int)snap.Top + (int)(snap.Height / 2) - 8, 16, 16, out var rotatedPixels, out var rotatedRowBytes),
                    "方向 6 中心像素回读失败");
                CheckSnapReadback(rotatedPixels, rotatedRowBytes, horizontalNeighborsDiffer: false, stage: "方向 6 条纹");
            }

            checks.Add("PASS Fit render snap GPU readback: orientation=1 1px checkerboard and orientation=6 1px stripes exact 1:1 physical pixels without bilinear blur; ZoomBy exits snap and FitToView restores");
        }
        finally
        {
            _photo.SetFitInsets(insets);
            _photo.FitToView();
        }
    }

    /// <summary>
    /// 1.0× 适应区代理目标:横图与 EXIF 方向 6 竖图各自按显示朝向把适应区解析成长边,代理长边与之一致;
    /// 收起栏位只扩大适应区(窗口尺寸不变)时按需重解更大的代理,再展开栏位缩回原适应区时
    /// 直接复用既有更大代理,不降级、不重解。素材在本轮隔离输出目录内自生成,不依赖 Fixtures/。
    /// </summary>
    /// <param name="checks">通过项收集器。</param>
    /// <returns>检查完成后的任务。</returns>
    private async Task RunFitExactProxyChecksAsync(List<string> checks)
    {
        var folder = Path.Combine(SmokeOutputDirectory, "fixtures", "fit-exact");
        var landscapePath = Path.Combine(folder, "landscape.jpg");
        var portraitPath = Path.Combine(folder, "portrait-o6.jpg");
        var layout = _main.Settings.LayoutMode;
        bool filmVisible = _main.IsThumbnailViewVisible;
        bool controlVisible = _main.IsControlViewVisible;
        try
        {
            await Task.Run(() =>
            {
                CreateFitExactFixture(landscapePath, 1);
                CreateFitExactFixture(portraitPath, 6);
            });
            _main.Settings.LayoutMode = LayoutMode.Col;
            _main.IsThumbnailViewVisible = true;
            _main.IsControlViewVisible = true;
            _root.UpdateLayout();
            await WaitForSmokeAsync(() =>
            {
                var fit = _photo.PhysicalFitViewport;
                return fit.Width >= 64 && fit.Height >= 64
                    && BitmapLoader.ProxyFitTarget == new ProxyFitBox(fit.Width, fit.Height);
            }, "适应区与代理目标就绪");

            await OpenPathsAsync([landscapePath]);
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "landscape.jpg" && !_session.IsSubstitute
                && _session.Image is { SourceWidth: 3600, SourceHeight: 2400 }, "横图代理素材载入");
            await WaitForUploadAsync("横图代理上传");
            RequireSmoke(_session.IsProxy, "横图在适应态未使用代理档");
            var fitSmall = _photo.PhysicalFitViewport;
            RequireSmoke(BitmapLoader.ProxyFitTarget == new ProxyFitBox(fitSmall.Width, fitSmall.Height),
                $"代理目标与适应区不一致: {BitmapLoader.ProxyFitTarget} vs {fitSmall.Width}x{fitSmall.Height}");
            int expectedLandscape = new ProxyFitBox(fitSmall.Width, fitSmall.Height).ResolveMaxLongEdge(3600, 2400, 1)
                ?? throw new InvalidOperationException("横图素材已在适应区内,无法核对代理长边");
            var landscape = _session.Image!;
            RequireSmoke(Math.Abs(Math.Max(landscape.Width, landscape.Height) - expectedLandscape) <= 1,
                $"横图代理长边不符: {Math.Max(landscape.Width, landscape.Height)} vs {expectedLandscape}");

            await OpenPathsAsync([portraitPath]);
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "portrait-o6.jpg" && !_session.IsSubstitute
                && _session.Image is { SourceWidth: 3600, SourceHeight: 2400, Orientation: 6 }, "方向 6 竖图代理素材载入");
            await WaitForUploadAsync("方向 6 竖图代理上传");
            RequireSmoke(_session.IsProxy, "方向 6 竖图在适应态未使用代理档");
            int expectedPortrait = new ProxyFitBox(fitSmall.Width, fitSmall.Height).ResolveMaxLongEdge(3600, 2400, 6)
                ?? throw new InvalidOperationException("方向 6 竖图素材已在适应区内,无法核对代理长边");
            var portrait = _session.Image!;
            RequireSmoke(Math.Abs(Math.Max(portrait.Width, portrait.Height) - expectedPortrait) <= 1,
                $"方向 6 竖图代理长边不符: {Math.Max(portrait.Width, portrait.Height)} vs {expectedPortrait}");
            if (fitSmall.Width > fitSmall.Height)
            {
                RequireSmoke(expectedPortrait < expectedLandscape,
                    $"横框适应区下竖图代理未取更小长边: {expectedPortrait} vs {expectedLandscape}");
            }

            // 栏位显隐只移动适应区:Col 布局隐藏左右栏会扩大适应区宽度,在横图上校验适应区变大触发重解;
            // 若当前窗体刚好高更窄导致横图按高约束,则退到 Row 布局隐藏上下栏(稳定放大高)。
            await OpenPathsAsync([landscapePath]);
            await WaitForSmokeAsync(() => _main.CurrentFile?.Name == "landscape.jpg" && !_session.IsSubstitute
                && _session.Image is { SourceWidth: 3600, SourceHeight: 2400 }, "切回横图准备栏位显隐验收");
            await WaitForUploadAsync("横图切回上传");
            var beforeImage = _session.Image!;
            int beforeLongEdge = Math.Max(beforeImage.Width, beforeImage.Height);
            _main.IsThumbnailViewVisible = false;
            _main.IsControlViewVisible = false;
            _root.UpdateLayout();
            await WaitForSmokeAsync(() =>
            {
                var fit = _photo.PhysicalFitViewport;
                return (long)fit.Width * fit.Height > (long)fitSmall.Width * fitSmall.Height
                    && BitmapLoader.ProxyFitTarget == new ProxyFitBox(fit.Width, fit.Height);
            }, "隐藏栏位后适应区未扩大");
            var fitLarge = _photo.PhysicalFitViewport;
            int? expectedExpanded = new ProxyFitBox(fitLarge.Width, fitLarge.Height).ResolveMaxLongEdge(3600, 2400, 1);
            if (expectedExpanded is { } expanded && expanded > beforeLongEdge + 1)
            {
                // 适应区已要求更细的代理:等会话按新框重解到该长边并产新实例。
                await WaitForSmokeAsync(() => _session.Image is { } image
                    && !ReferenceEquals(image, beforeImage)
                    && Math.Abs(Math.Max(image.Width, image.Height) - expanded) <= 1, "适应区扩大后代理未重解");
            }
            else if (expectedExpanded is null)
            {
                // 适应区已能容纳整幅源图:会话升级到源分辨率,已是最大可用分辨率。
                await WaitForSmokeAsync(() => _session.Image is { } image
                    && image.Width >= image.SourceWidth && image.Height >= image.SourceHeight, "适应区扩大后未升级到源分辨率");
            }
            else
            {
                await Task.Delay(120);
            }

            var expandedImage = _session.Image
                ?? throw new InvalidOperationException("适应区扩大后没有可用的展示图像");

            _main.IsThumbnailViewVisible = true;
            _main.IsControlViewVisible = true;
            _root.UpdateLayout();
            await WaitForSmokeAsync(() => BitmapLoader.ProxyFitTarget == new ProxyFitBox(fitSmall.Width, fitSmall.Height),
                "恢复栏位后代理目标未回到原适应区");
            await Task.Delay(120);
            RequireSmoke(ReferenceEquals(_session.Image, expandedImage),
                "适应区缩回后没有复用既有更大代理(发生了降级重解)");

            checks.Add($"PASS FitExact proxy 1.0x: landscape 3600x2400 in fit {fitSmall.Width}x{fitSmall.Height} "
                + $"long edge {Math.Max(landscape.Width, landscape.Height)}/{expectedLandscape}; "
                + $"EXIF 6 portrait long edge {Math.Max(portrait.Width, portrait.Height)}/{expectedPortrait}; "
                + $"bars hidden fit {fitLarge.Width}x{fitLarge.Height} re-decoded landscape long edge "
                + $"{beforeLongEdge}->{Math.Max(expandedImage.Width, expandedImage.Height)}; shrinking fit reuses the larger proxy without downgrade");
        }
        finally
        {
            // 回到本方法进入时的空会话状态,后续压力段继续按直传帧核对纹理账。
            _main.CurrentFile = null;
            _main.Settings.LayoutMode = layout;
            _main.IsThumbnailViewVisible = filmVisible;
            _main.IsControlViewVisible = controlVisible;
            _root.UpdateLayout();
            foreach (var path in new[] { landscapePath, portraitPath })
            {
                var key = new LocalFileRef(path).StorageId.Value;
                BitmapLoader.RemoveCached(key, ImageSizeClass.Proxy);
                BitmapLoader.RemoveCached(key, ImageSizeClass.Full);
            }
        }
    }

    /// <summary>写出一张 3600×2400 的 JPEG;方向大于 1 时在 SOI 之后插入最小 EXIF APP1。</summary>
    /// <param name="path">目标路径。</param>
    /// <param name="orientation">EXIF 方向 1-8;1 表示不写方向段。</param>
    private static void CreateFitExactFixture(string path, int orientation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var bitmap = new SKBitmap(3600, 2400);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(96, 128, 160));
            using var paint = new SKPaint();
            paint.Color = new SKColor(220, 180, 120);
            canvas.DrawRect(600, 400, 1200, 800, paint);
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        var jpeg = encoded.ToArray();
        using var stream = File.Create(path);
        stream.Write(jpeg, 0, 2);
        if (orientation > 1)
        {
            stream.Write(BuildExifApp1(orientation));
        }

        stream.Write(jpeg, 2, jpeg.Length - 2);
    }

    /// <summary>
    /// 构造 1 像素黑白验收图(线性 F16):<paramref name="verticalStripes"/> 为 true 时按未旋转 x 填竖条纹,
    /// 否则按 x+y 奇偶填棋盘格;源尺寸与方向码单独给出,供吸附检查按显示朝向核对纹理尺寸。
    /// </summary>
    /// <param name="width">纹理宽(未旋转)。</param>
    /// <param name="height">纹理高(未旋转)。</param>
    /// <param name="sourceWidth">全分辨率源宽。</param>
    /// <param name="sourceHeight">全分辨率源高。</param>
    /// <param name="orientation">EXIF 方向码。</param>
    /// <param name="verticalStripes">是否填竖条纹(否则为棋盘格)。</param>
    /// <returns>线性 RGBA16F 图像。</returns>
    private static DecodedImage SnapPatternFixture(int width, int height, int sourceWidth, int sourceHeight,
        int orientation, bool verticalStripes)
    {
        int stride = checked(width * 8);
        var bytes = ImageBufferPool.Rent(checked(stride * height));
        var values = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan(0, stride * height));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool white = verticalStripes ? (x & 1) == 0 : ((x + y) & 1) == 0;
                int at = ((y * width) + x) * 4;
                values[at] = values[at + 1] = values[at + 2] = (Half)(white ? 1f : 0f);
                values[at + 3] = (Half)1;
            }
        }

        return ImageBufferPool.CreateImage(bytes, width, height, stride, PixelEncoding.RgbaF16,
            ImageColorSpace.LinearSrgb, sourceWidth, sourceHeight, orientation);
    }

    /// <summary>
    /// 核对回读的 16×16 BGRA 块:每个像素的 R 通道必须是纯黑(≤5)或纯白(≥250);
    /// 水平相邻按 <paramref name="horizontalNeighborsDiffer"/> 要求相反(差≥245)或相同(差≤5),
    /// 垂直相邻一律要求相反。相邻差证明没有亚像素双线性软化。
    /// </summary>
    /// <param name="bgra">BGRA 字节(顶行在前)。</param>
    /// <param name="rowBytes">每行字节数。</param>
    /// <param name="horizontalNeighborsDiffer">水平相邻像素是否应相反。</param>
    /// <param name="stage">失败诊断阶段名。</param>
    private static void CheckSnapReadback(byte[] bgra, int rowBytes, bool horizontalNeighborsDiffer, string stage)
    {
        const int block = 16;
        RequireSmoke(rowBytes == block * 4 && bgra.Length == rowBytes * block,
            $"{stage} 回读区域被裁剪: {rowBytes} 字节/行, {bgra.Length} 字节");
        for (int y = 0; y < block; y++)
        {
            for (int x = 0; x < block; x++)
            {
                int offset = (y * rowBytes) + (x * 4);
                int red = bgra[offset + 2];
                RequireSmoke(red <= 5 || red >= 250, $"{stage} 像素不是纯黑/纯白: ({x},{y})={red}");
                if (x + 1 < block)
                {
                    int next = bgra[offset + 4 + 2];
                    int difference = Math.Abs(red - next);
                    RequireSmoke(horizontalNeighborsDiffer ? difference >= 245 : difference <= 5,
                        $"{stage} 水平相邻像素差 {difference} 不符(应为{(horizontalNeighborsDiffer ? "反相" : "同色")}): "
                        + $"({x},{y})={red}/{next}");
                }

                if (y + 1 < block)
                {
                    int next = bgra[offset + rowBytes + 2];
                    int difference = Math.Abs(red - next);
                    RequireSmoke(difference >= 245, $"{stage} 垂直相邻像素差 {difference} 不足 245: ({x},{y})={red}/{next}");
                }
            }
        }
    }

    private static DecodedImage UploadFixture(int width, int height, float value)
    {
        int stride = checked(width * 8);
        var bytes = ImageBufferPool.Rent(checked(stride * height));
        var values = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan(0, stride * height));
        for (int i = 0; i < values.Length; i += 4)
        {
            values[i] = values[i + 1] = values[i + 2] = (Half)value;
            values[i + 3] = (Half)1;
        }
        return ImageBufferPool.CreateImage(bytes, width, height, stride, PixelEncoding.RgbaF16,
            ImageColorSpace.LinearSrgb, width, height);
    }

    /// <summary>构造一张纯色 8 位 RGBA 图像(池化缓冲,色彩标签按需给出)。</summary>
    /// <param name="width">像素宽。</param>
    /// <param name="height">像素高。</param>
    /// <param name="r">红通道编码值。</param>
    /// <param name="g">绿通道编码值。</param>
    /// <param name="b">蓝通道编码值。</param>
    /// <param name="colorSpace">像素色彩标签。</param>
    /// <returns>RGBA8888 图像。</returns>
    private static DecodedImage SolidRgba8(int width, int height, byte r, byte g, byte b, ImageColorSpace colorSpace)
    {
        int stride = checked(width * 4);
        var bytes = ImageBufferPool.Rent(checked(stride * height));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = (y * stride) + (x * 4);
                bytes[at] = r;
                bytes[at + 1] = g;
                bytes[at + 2] = b;
                bytes[at + 3] = 255;
            }
        }

        return ImageBufferPool.CreateImage(bytes, width, height, stride, PixelEncoding.Rgba8,
            colorSpace, width, height);
    }

    private sealed class UploadPressureBudget(long budget, int availablePercent) : IMemoryBudgetProvider
    {
        public long GetBudgetBytes() => budget;
        public long GetAvailableBytes() => budget * availablePercent / 100;
        public long GetFootprintBytes() => budget * (100 - availablePercent) / 100;
    }
}
