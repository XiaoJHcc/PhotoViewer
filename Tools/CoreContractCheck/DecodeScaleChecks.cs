using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using SkiaSharp;

namespace CoreContractCheck;

/// <summary>
/// 8 位缩放的级联盒式预滤波契约：大倍率缩小必须先做等效预滤波再精修，
/// 奇数尺寸与各向异性缩放保持目标几何与像素口径，ScaleToExact 在 ≥2× 时同样先预滤波，
/// 色彩标签/ICC/源尺寸/方向/alpha 随产物保留；行带并行与单线程逐像素一致。
/// 全部断言都读真实像素，不看对象是否存在。
/// </summary>
internal static class DecodeScaleChecks
{
    private static readonly byte[] IccBytes = [0x00, 0x00, 0x02, 0x30, 0x41, 0x44, 0x42, 0x45];

    public static void Run(Checks c)
    {
        c.Section("解码缩放：级联盒式预滤波");
        CheckStripeAliasing(c);
        CheckOddStripeAliasing(c);
        CheckOddSize(c);
        CheckSemiTransparentOddSize(c);
        CheckAnisotropic(c);
        CheckScaleToExactPrefilter(c);
        CheckMetadataAndAlpha(c);
        CheckIccProfilePath(c);
        CheckBandConsistency(c);
    }

    /// <summary>8× 1px 黑白条纹：预滤波后每个目标像素都是多列（多行）平均，不再是非黑即白。</summary>
    private static void CheckStripeAliasing(Checks c)
    {
        using (var vertical = CreateStripes(64, 64, horizontal: false))
        using (var scaled = SkiaImageCodec.ScaleToLongEdge(vertical, 8))
        {
            c.True("8× 竖条纹缩小到 8×8", scaled is { Width: 8, Height: 8 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null)
            {
                var stats = RedStats(scaled);
                c.True($"8× 竖条纹均值约 127（实际 {stats.Mean:0.0}）", stats.Mean is > 120 and < 135);
                c.True($"8× 竖条纹无极端像素（实际 {stats.Min}–{stats.Max}）",
                    stats is { Min: >= 110, Max: <= 145 });
            }
        }

        using (var horizontal = CreateStripes(64, 64, horizontal: true))
        using (var scaled = SkiaImageCodec.ScaleToLongEdge(horizontal, 8))
        {
            c.True("8× 横条纹缩小到 8×8", scaled is { Width: 8, Height: 8 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null)
            {
                var stats = RedStats(scaled);
                c.True($"8× 横条纹均值约 127（实际 {stats.Mean:0.0}）", stats.Mean is > 120 and < 135);
                c.True($"8× 横条纹无极端像素（实际 {stats.Min}–{stats.Max}）",
                    stats is { Min: >= 110, Max: <= 145 });
            }
        }
    }

    /// <summary>
    /// 奇数尺寸的 8× 条纹：37×23 → 5×3。阶段长度向下取整后，严格 2:1 的级走线性快路径，
    /// 非整数倍率的级走面积平均，结果不允许残留 0/255 的黑白拍频。
    /// </summary>
    private static void CheckOddStripeAliasing(Checks c)
    {
        using (var vertical = CreateStripes(37, 23, horizontal: false))
        using (var scaled = SkiaImageCodec.ScaleToLongEdge(vertical, 5))
        {
            c.True("37×23 竖条纹缩小到 5×3", scaled is { Width: 5, Height: 3 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null) CheckStripeAveraged(c, "37×23 竖条纹", scaled);
        }

        using (var horizontal = CreateStripes(37, 23, horizontal: true))
        using (var scaled = SkiaImageCodec.ScaleToLongEdge(horizontal, 5))
        {
            c.True("37×23 横条纹缩小到 5×3", scaled is { Width: 5, Height: 3 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null) CheckStripeAveraged(c, "37×23 横条纹", scaled);
        }
    }

    /// <summary>条纹缩小后必须接近面积平均亮度，且不出现接近黑/白的拍频像素。</summary>
    private static void CheckStripeAveraged(Checks c, string label, DecodedImage image)
    {
        var stats = RedStats(image);
        c.True($"{label} 均值约 127（实际 {stats.Mean:0.0}）", stats.Mean is > 120 and < 140);
        c.True($"{label} 无 0/255 拍频（实际 {stats.Min}–{stats.Max}）",
            stats is { Min: > 100, Max: < 155 });
    }

    /// <summary>奇数源尺寸逐级减半：阶段长度 cur/2 收敛到目标，斜坡亮度按面积中心落位。</summary>
    private static void CheckOddSize(Checks c)
    {
        using var source = CreateRamp(37, 23);
        using var scaled = SkiaImageCodec.ScaleToLongEdge(source, 5);
        c.True("37×23 长边 5 产出 5×3", scaled is { Width: 5, Height: 3 },
            $"实际 {scaled?.Width}×{scaled?.Height}");
        if (scaled == null) return;

        // 水平斜坡按面积平均缩放后，第 k 列的期望值就是该列面积中心的亮度。
        var columns = ColumnMeans(scaled);
        bool matches = true;
        for (int k = 0; k < columns.Count; k++)
        {
            double expected = 255.0 * (k + 0.5) / columns.Count;
            if (Math.Abs(columns[k] - expected) > 5) matches = false;
        }

        c.True($"奇数尺寸缩放的列亮度落在面积中心（实际 {string.Join("/", columns.Select(v => v.ToString("0.0")))}）",
            matches);
    }

    /// <summary>
    /// 奇数尺寸 + 半透明预乘 + 非严格面积平均：37×23 → 5×3，第一级 37→18 不是严格 2:1，必须面积平均。
    /// 源是水平 alpha 斜坡（颜色 = alpha 的预乘灰）：面积平均对线性函数等于取面积中心值，
    /// 因此每列的期望值有独立解析解，不依赖与自身并行结果互比。
    /// </summary>
    private static void CheckSemiTransparentOddSize(Checks c)
    {
        using var source = CreateAlphaRamp(37, 23);
        using var scaled = SkiaImageCodec.ScaleToLongEdge(source, 5);
        c.True("37×23 半透明斜坡缩小到 5×3", scaled is { Width: 5, Height: 3 },
            $"实际 {scaled?.Width}×{scaled?.Height}");
        if (scaled == null) return;

        var columns = ColumnMeans(scaled, channel: 3);
        bool matches = true;
        for (int k = 0; k < columns.Count; k++)
        {
            double expected = 255.0 * (k + 0.5) / columns.Count;
            if (Math.Abs(columns[k] - expected) > 4) matches = false;
        }

        c.True($"半透明斜坡各列 alpha 落在面积中心（实际 {string.Join("/", columns.Select(v => v.ToString("0.0")))}）",
            matches);

        bool premultiplied = true;
        for (int y = 0; y < scaled.Height; y++)
        {
            for (int x = 0; x < scaled.Width; x++)
            {
                int at = y * scaled.Stride + x * 4;
                byte alpha = scaled.Pixels[at + 3];
                if (scaled.Pixels[at] != alpha || scaled.Pixels[at + 1] != alpha
                    || scaled.Pixels[at + 2] != alpha)
                {
                    premultiplied = false;
                }
            }
        }

        c.True("半透明斜坡保持预乘灰（三通道等于 alpha）", premultiplied);
    }

    /// <summary>
    /// 真实 ICC：用夹具里可解析的非 sRGB profile 走 <see cref="ImageColorSpace.Icc"/> 路径，
    /// 验证标签、profile 原字节与像素都不被预滤波改动。
    /// </summary>
    private static void CheckIccProfilePath(Checks c)
    {
        string fixture = Path.GetFullPath(Path.Combine("Fixtures", "jpeg", "color-p3.jpg"));
        byte[]? profile = null;
        var resolved = ImageColorSpace.Legacy;
        if (File.Exists(fixture))
        {
            using var stream = File.OpenRead(fixture);
            var metadata = JpegColorMetadata.Read(stream);
            profile = metadata.IccProfile;
            resolved = metadata.ResolveColorSpace();
        }

        if (profile is not { Length: >= 128 })
        {
            c.Fail("ICC 夹具提供可解析 profile", $"未取到 ≥128 字节的 ICC：{fixture}");
            return;
        }

        c.Equal("ICC 夹具解析为 Icc 标签", ImageColorSpace.Icc, resolved);
        c.True($"ICC 夹具 profile 长度 ≥128（实际 {profile.Length}）", profile.Length >= 128);
        using (var parsed = SKColorSpace.CreateIcc(profile))
        {
            c.True("ICC 夹具 profile 可被 Skia 解析", parsed != null);
            c.True("ICC 夹具 profile 数值上不是 sRGB", parsed is not { IsSrgb: true });
        }

        using var source = CreateUniform(40, 40, red: 90, green: 160, blue: 200, alpha: 255,
            ImageColorSpace.Icc, PixelEncoding.Bgra32, profile);
        using var scaled = SkiaImageCodec.ScaleToLongEdge(source, 8);
        c.True("ICC 路径预滤波产物为 8×8 Bgra32",
            scaled is { Width: 8, Height: 8, Encoding: PixelEncoding.Bgra32 },
            $"实际 {scaled?.Width}×{scaled?.Height} {scaled?.Encoding}");
        if (scaled == null) return;

        c.Equal("ICC 路径保留 Icc 标签", ImageColorSpace.Icc, scaled.ColorSpace);
        c.Bytes("ICC 路径保留 profile 原字节", profile, scaled.IccProfile.ToArray());
        var pixel = PixelStats(scaled);
        c.True($"ICC 路径保留像素（实际 R {pixel.Red:0.0} G {pixel.Green:0.0} B {pixel.Blue:0.0}）",
            pixel is { Red: > 88 and < 92, Green: > 158 and < 162, Blue: > 198 and < 202 });
    }

    /// <summary>各向异性：只对 ≥2× 的轴预滤波，另一轴保持 1:1，产物几何不被拉伸。</summary>
    private static void CheckAnisotropic(Checks c)
    {
        using (var wide = CreateStripes(64, 16, horizontal: false))
        using (var scaled = SkiaImageCodec.ScaleToExact(wide, 8, 16))
        {
            c.True("64×16 精确缩放到 8×16 保持高", scaled is { Width: 8, Height: 16 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null)
            {
                var stats = RedStats(scaled);
                c.True($"仅横向 8× 预滤波后每像素都不是条纹极值（实际 {stats.Min}–{stats.Max}）",
                    stats is { Min: >= 110, Max: <= 145 });
            }
        }

        using (var tall = CreateStripes(16, 64, horizontal: true))
        using (var scaled = SkiaImageCodec.ScaleToExact(tall, 16, 8))
        {
            c.True("16×64 精确缩放到 16×8 保持宽", scaled is { Width: 16, Height: 8 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null)
            {
                var stats = RedStats(scaled);
                c.True($"仅纵向 8× 预滤波后每像素都不是条纹极值（实际 {stats.Min}–{stats.Max}）",
                    stats is { Min: >= 110, Max: <= 145 });
            }
        }
    }

    /// <summary>ScaleToExact 在 ≥2× 时同样先预滤波；低于 2× 的档位保持既有线性采样。</summary>
    private static void CheckScaleToExactPrefilter(Checks c)
    {
        using (var source = CreateStripes(40, 40, horizontal: false))
        using (var scaled = SkiaImageCodec.ScaleToExact(source, 5, 5))
        {
            c.True("40×40 精确缩放到 5×5", scaled is { Width: 5, Height: 5 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null)
            {
                var stats = RedStats(scaled);
                c.True($"ScaleToExact 8× 缩小均值约 127（实际 {stats.Mean:0.0}）",
                    stats.Mean is > 120 and < 135);
                c.True($"ScaleToExact 8× 缩小无极端像素（实际 {stats.Min}–{stats.Max}）",
                    stats is { Min: >= 110, Max: <= 145 });
            }
        }

        using (var source = CreateRamp(40, 40))
        using (var scaled = SkiaImageCodec.ScaleToExact(source, 32, 32))
        {
            c.True("低于 2× 的精确缩放保持 32×32 几何", scaled is { Width: 32, Height: 32 },
                $"实际 {scaled?.Width}×{scaled?.Height}");
            if (scaled != null)
            {
                var first = scaled.Pixels[2];
                var last = scaled.Pixels[(scaled.Width - 1) * 4 + 2];
                c.True($"低于 2× 的精确缩放保持斜坡方向（实际 {first}→{last}）", first < last);
                c.True($"低于 2× 的精确缩放保持两端亮度（实际 {first}→{last}）", first < 20 && last > 235);
            }
        }
    }

    /// <summary>预滤波的阶段位图沿用目标格式：色彩标签、ICC、源尺寸、方向与 alpha 原样带到产物。</summary>
    private static void CheckMetadataAndAlpha(Checks c)
    {
        using (var source = CreateUniform(40, 40, red: 90, green: 160, blue: 200, alpha: 255,
                   ImageColorSpace.DisplayP3, PixelEncoding.Bgra32))
        using (var scaled = SkiaImageCodec.ScaleToLongEdge(source, 8))
        {
            c.True("预滤波产物保留 Bgra32 编码", scaled is { Width: 8, Height: 8, Encoding: PixelEncoding.Bgra32 },
                $"实际 {scaled?.Width}×{scaled?.Height} {scaled?.Encoding}");
            if (scaled != null)
            {
                c.Equal("预滤波保留色彩标签", ImageColorSpace.DisplayP3, scaled.ColorSpace);
                c.Equal("预滤波保留源宽", 4000, scaled.SourceWidth);
                c.Equal("预滤波保留源高", 3000, scaled.SourceHeight);
                c.Equal("预滤波保留待应用方向", 6, scaled.Orientation);
                c.Bytes("预滤波保留 ICC", IccBytes, scaled.IccProfile.ToArray());

                var pixel = PixelStats(scaled);
                c.True($"预滤波保留通道值（实际 R {pixel.Red:0.0} G {pixel.Green:0.0} B {pixel.Blue:0.0}）",
                    pixel is { Red: > 88 and < 92, Green: > 158 and < 162, Blue: > 198 and < 202 });
            }
        }

        using (var source = CreateUniform(32, 32, red: 100, green: 100, blue: 100, alpha: 128,
                   ImageColorSpace.Srgb, PixelEncoding.Rgba8))
        using (var scaled = SkiaImageCodec.ScaleToLongEdge(source, 4))
        {
            c.True("预滤波产物保留 Rgba8 编码", scaled is { Width: 4, Height: 4, Encoding: PixelEncoding.Rgba8 },
                $"实际 {scaled?.Width}×{scaled?.Height} {scaled?.Encoding}");
            if (scaled != null)
            {
                c.Equal("Rgba8 预滤波保留源宽", 4000, scaled.SourceWidth);
                c.Equal("Rgba8 预滤波保留待应用方向", 6, scaled.Orientation);
                var pixel = PixelStats(scaled);
                c.True($"预滤波保留半透明 alpha（实际 {pixel.Alpha:0.0}）", pixel.Alpha is > 126 and < 130);
                c.True($"预滤波保留预乘颜色（实际 {pixel.Red:0.0}）", pixel.Red is > 98 and < 102);
            }
        }
    }

    /// <summary>预滤波在行带并行前只执行一次：默认并行、2 带与单线程产物逐像素一致。</summary>
    private static void CheckBandConsistency(Checks c)
    {
        CheckBands(c, sourceWidth: 1400, sourceHeight: 1100, width: 1200, height: 1000,
            "无预滤波（<2×）");
        CheckBands(c, sourceWidth: 2800, sourceHeight: 2200, width: 1200, height: 1000,
            "预滤波（≥2× 快路径）");
        CheckBands(c, sourceWidth: 2801, sourceHeight: 2201, width: 1200, height: 1000,
            "预滤波（≥2× 面积平均）");
    }

    private static void CheckBands(Checks c, int sourceWidth, int sourceHeight, int width, int height,
        string label)
    {
        using var source = CreatePattern(sourceWidth, sourceHeight);
        using var defaultBands = SkiaImageCodec.ScaleMitchellForTest(source, width, height, maxBands: null);
        using var twoBands = SkiaImageCodec.ScaleMitchellForTest(source, width, height, maxBands: 2);
        using var singleBand = SkiaImageCodec.ScaleMitchellForTest(source, width, height, maxBands: 1);
        if (defaultBands == null || twoBands == null || singleBand == null)
        {
            c.Fail($"{label} 行带一致性产物", "缩放返回 null");
            return;
        }

        var reference = Snapshot(singleBand);
        c.Bytes($"{label}：默认行带与单线程逐像素一致", reference, Snapshot(defaultBands));
        c.Bytes($"{label}：2 行带与单线程逐像素一致", reference, Snapshot(twoBands));
    }

    private static DecodedImage CreateStripes(int width, int height, bool horizontal)
    {
        int stride = width * 4;
        var pixels = new byte[checked(stride * height)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool white = ((horizontal ? y : x) & 1) == 0;
                byte value = white ? (byte)255 : (byte)0;
                int at = y * stride + x * 4;
                pixels[at] = value;
                pixels[at + 1] = value;
                pixels[at + 2] = value;
                pixels[at + 3] = 255;
            }
        }

        return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }

    /// <summary>水平单向斜坡：缩小后每列应落在该列面积中心的亮度上。</summary>
    private static DecodedImage CreateRamp(int width, int height)
    {
        int stride = width * 4;
        var pixels = new byte[checked(stride * height)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte value = (byte)Math.Round(255.0 * (x + 0.5) / width);
                int at = y * stride + x * 4;
                pixels[at] = value;
                pixels[at + 1] = value;
                pixels[at + 2] = value;
                pixels[at + 3] = 255;
            }
        }

        return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }

    /// <summary>水平 alpha 斜坡的预乘灰：颜色三通道同样取 alpha，用于验证半透明面积平均。</summary>
    private static DecodedImage CreateAlphaRamp(int width, int height)
    {
        int stride = width * 4;
        var pixels = new byte[checked(stride * height)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte value = (byte)Math.Round(255.0 * (x + 0.5) / width);
                int at = y * stride + x * 4;
                pixels[at] = value;
                pixels[at + 1] = value;
                pixels[at + 2] = value;
                pixels[at + 3] = value;
            }
        }

        return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }

    private static DecodedImage CreateUniform(int width, int height, byte red, byte green, byte blue, byte alpha,
        ImageColorSpace colorSpace, PixelEncoding encoding, byte[]? iccProfile = null)
    {
        int stride = width * DecodedImage.BytesPerPixel(encoding);
        var pixels = new byte[checked(stride * height)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = y * stride + x * 4;
                pixels[at] = blue;
                pixels[at + 1] = green;
                pixels[at + 2] = red;
                pixels[at + 3] = alpha;
            }
        }

        return new DecodedImage(pixels, width, height, stride, encoding, colorSpace,
            sourceWidth: 4000, sourceHeight: 3000, orientation: 6, iccProfile: iccProfile ?? IccBytes);
    }

    /// <summary>确定性纹理（逐像素可复现、含半透明预乘像素），用于行带一致性比对。</summary>
    private static DecodedImage CreatePattern(int width, int height)
    {
        int stride = width * 4;
        var pixels = new byte[checked(stride * height)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = y * stride + x * 4;
                byte alpha = (byte)(100 + (x + y) % 156);
                pixels[at] = Premultiply((byte)((x * 7 + y * 13) & 0xFF), alpha);
                pixels[at + 1] = Premultiply((byte)((x * 3 + y * 29) & 0xFF), alpha);
                pixels[at + 2] = Premultiply((byte)((x * 17 + y * 5) & 0xFF), alpha);
                pixels[at + 3] = alpha;
            }
        }

        return new DecodedImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
    }

    private static byte Premultiply(byte value, byte alpha) => (byte)(value * alpha / 255);

    private static (double Mean, int Min, int Max) RedStats(DecodedImage image)
    {
        long sum = 0;
        int min = 255;
        int max = 0;
        int count = 0;
        for (int y = 0; y < image.Height; y++)
        {
            int row = y * image.Stride;
            for (int x = 0; x < image.Width; x++)
            {
                int value = image.Pixels[row + x * 4 + 2];
                sum += value;
                if (value < min) min = value;
                if (value > max) max = value;
                count++;
            }
        }

        return ((double)sum / count, min, max);
    }

    private static List<double> ColumnMeans(DecodedImage image, int channel = 2)
    {
        var means = new List<double>(image.Width);
        for (int x = 0; x < image.Width; x++)
        {
            double sum = 0;
            for (int y = 0; y < image.Height; y++) sum += image.Pixels[y * image.Stride + x * 4 + channel];
            means.Add(sum / image.Height);
        }

        return means;
    }

    private static (double Red, double Green, double Blue, double Alpha) PixelStats(DecodedImage image)
    {
        double red = 0, green = 0, blue = 0, alpha = 0;
        int count = image.Width * image.Height;
        for (int y = 0; y < image.Height; y++)
        {
            int row = y * image.Stride;
            for (int x = 0; x < image.Width; x++)
            {
                int at = row + x * 4;
                blue += image.Pixels[at];
                green += image.Pixels[at + 1];
                red += image.Pixels[at + 2];
                alpha += image.Pixels[at + 3];
            }
        }

        return (red / count, green / count, blue / count, alpha / count);
    }

    private static byte[] Snapshot(DecodedImage image)
    {
        var copy = new byte[checked(image.Stride * image.Height)];
        Array.Copy(image.Pixels, copy, copy.Length);
        return copy;
    }
}
