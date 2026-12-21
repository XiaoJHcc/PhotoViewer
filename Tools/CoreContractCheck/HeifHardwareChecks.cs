using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

/// <summary>
/// HEIF 硬件解码与 YUV 布局契约：半平面交错色度与高位对齐样本必须与平面参考逐字节一致，
/// 注入的硬件瓦片解码器成功时产物有效且租约释放、失败时无缝回退，展示编码的几何元数据直接透传。
/// </summary>
internal static class HeifHardwareChecks
{
    private const string FixturePath = "Fixtures/heif/color-srgb.heic";

    private const int SourceWidth = 64;
    private const int SourceHeight = 48;
    private const int ScaledWidth = 23;
    private const int ScaledHeight = 17;

    private static readonly (string Name, PixelEncoding Encoding, ImageColorSpace ColorSpace)[] WideOutputs =
    [
        ("Rgba8 sRGB", PixelEncoding.Rgba8, ImageColorSpace.Srgb),
        ("Rgba8 Display P3", PixelEncoding.Rgba8, ImageColorSpace.DisplayP3),
        ("Bgra32", PixelEncoding.Bgra32, ImageColorSpace.Srgb),
        ("RgbaF16", PixelEncoding.RgbaF16, ImageColorSpace.LinearSrgb),
    ];

    private static readonly (string Name, PixelEncoding Encoding, ImageColorSpace ColorSpace)[] TenBitOutputs =
    [
        ("Rgba8 sRGB", PixelEncoding.Rgba8, ImageColorSpace.Srgb),
        ("Rgba8 Display P3", PixelEncoding.Rgba8, ImageColorSpace.DisplayP3),
        ("RgbaF16", PixelEncoding.RgbaF16, ImageColorSpace.LinearSrgb),
    ];

    public static void Run(Checks c)
    {
        c.Section("HEIF 硬件解码与 YUV 布局契约");
        RunInterleaved8Checks(c);
        RunInterleaved10Checks(c);
        RunHardwareDecoderChecks(c);
        RunGeometryChecks(c);
        RunRawDiagnosticsChecks(c);
    }

    /// <summary>NV12（8 位半平面 4:2:0）与平面 I420 的每个出口、每种尺寸都逐字节一致。</summary>
    private static void RunInterleaved8Checks(Checks c)
    {
        using var planar = Build420(bitDepth: 8, interleaved: false, primaries: 1);
        using var semiPlanar = Build420(bitDepth: 8, interleaved: true, primaries: 1);
        foreach (var (name, encoding, colorSpace) in WideOutputs)
        {
            foreach (var (sizeName, width, height) in Sizes())
            {
                var item = "NV12/I420 " + name + " " + sizeName;
                var expected = ConvertTo(planar.Image, encoding, colorSpace, width, height, out var expectedReason);
                var actual = ConvertTo(semiPlanar.Image, encoding, colorSpace, width, height, out var actualReason);
                if (expected is null || actual is null)
                {
                    c.Fail(item, "参考 " + (expectedReason ?? "ok") + "，交错 " + (actualReason ?? "ok"));
                    continue;
                }

                c.Bytes(item + " 逐字节一致", expected, actual);
            }
        }
    }

    /// <summary>P010（10 位高对齐半平面 4:2:0）与平面 YUV420P10LE 的每个出口、每种尺寸都逐字节一致。</summary>
    private static void RunInterleaved10Checks(Checks c)
    {
        using var planar = Build420(bitDepth: 10, interleaved: false, primaries: 1);
        using var semiPlanar = Build420(bitDepth: 10, interleaved: true, primaries: 1);
        foreach (var (name, encoding, colorSpace) in TenBitOutputs)
        {
            foreach (var (sizeName, width, height) in Sizes())
            {
                var item = "P010/YUV420P10LE " + name + " " + sizeName;
                var expected = ConvertTo(planar.Image, encoding, colorSpace, width, height, out var expectedReason);
                var actual = ConvertTo(semiPlanar.Image, encoding, colorSpace, width, height, out var actualReason);
                if (expected is null || actual is null)
                {
                    c.Fail(item, "参考 " + (expectedReason ?? "ok") + "，交错 " + (actualReason ?? "ok"));
                    continue;
                }

                c.Bytes(item + " 逐字节一致", expected, actual);
            }
        }
    }

    /// <summary>注入 mock 硬件解码器：成功路径产物有效且租约必释放，失败路径无异常回退。</summary>
    private static void RunHardwareDecoderChecks(Checks c)
    {
        if (!File.Exists(FixturePath))
        {
            c.Skip("硬件解码注入", "缺少夹具 " + FixturePath);
            return;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FixturePath);
        }
        catch (Exception exception)
        {
            c.Fail("硬件解码注入", "读取夹具失败：" + exception.Message);
            return;
        }

        var container = HeifContainer.TryParse(bytes, out var parseReason);
        if (container is null)
        {
            c.Fail("硬件解码注入", "夹具容器不可解析：" + (parseReason ?? "无原因"));
            return;
        }

        var success = new MockHardwareDecoder(fail: false);
        DecodedImage? decoded = null;
        string? reason = null;
        Exception? failure = null;
        FastHeifDecoder.ConfigureHardwareDecoder(success);
        try
        {
            decoded = FastHeifDecoder.TryDecode(bytes, null, PixelEncoding.Rgba8, CancellationToken.None, out reason);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            FastHeifDecoder.ConfigureHardwareDecoder(null);
        }

        c.True("硬件解码器被调用", success.Calls == 1, "调用 " + success.Calls + " 次");
        c.True("硬件解码成功路径无异常", failure is null, failure?.ToString() ?? string.Empty);
        c.True("硬件解码成功后租约必释放", success.Disposed == 1, "Dispose " + success.Disposed + " 次");
        var image = decoded;
        c.True(
            "硬件解码产物有效",
            image is not null && image.Width == container.Width && image.Height == container.Height
                && image.Encoding == PixelEncoding.Rgba8 && image.Stride >= image.Width * 4,
            image is null ? reason ?? "产物为 null" : image.Width + "x" + image.Height + " " + image.Encoding);
        decoded?.Dispose();

        var failing = new MockHardwareDecoder(fail: true);
        DecodedImage? fallback = null;
        string? fallbackReason = null;
        failure = null;
        FastHeifDecoder.ConfigureHardwareDecoder(failing);
        try
        {
            fallback = FastHeifDecoder.TryDecode(bytes, null, PixelEncoding.Rgba8, CancellationToken.None, out fallbackReason);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            FastHeifDecoder.ConfigureHardwareDecoder(null);
        }

        c.True("硬件解码缺失时仍被调用", failing.Calls == 1, "调用 " + failing.Calls + " 次");
        c.True("硬件解码失败回退不抛异常", failure is null, failure?.ToString() ?? string.Empty);
        c.True(
            "硬件解码失败回退落到 CPU 路径",
            fallback is not null || !string.IsNullOrEmpty(fallbackReason),
            "既无产物也无原因");
        fallback?.Dispose();
    }

    /// <summary>展示编码接受几何覆盖参数时，产物直接带目标源尺寸与待应用方向。</summary>
    private static void RunGeometryChecks(Checks c)
    {
        var pixels = new byte[16 * 12 * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = 180;
            pixels[offset + 1] = 120;
            pixels[offset + 2] = 60;
            pixels[offset + 3] = 255;
        }

        using var source = new DecodedImage(pixels, 16, 12, 16 * 4, PixelEncoding.Rgba8, ImageColorSpace.Srgb);
        using var result = ColorEngine.ToDisplayEncoding(
            source,
            PixelEncoding.Rgba8,
            ImageColorSpace.Srgb,
            cancellationToken: CancellationToken.None,
            sourceWidth: 6000,
            sourceHeight: 4000,
            orientation: 6);
        c.Equal("展示编码透传源宽", 6000, result.SourceWidth);
        c.Equal("展示编码透传源高", 4000, result.SourceHeight);
        c.Equal("展示编码透传方向", 6, result.Orientation);
        c.Equal("展示编码目标尺寸不变", 16, result.Width);
    }

    /// <summary>RAW 失败原因随每次请求独立返回：门面无进程级错误成员，并发结果互不覆盖。</summary>
    private static void RunRawDiagnosticsChecks(Checks c)
    {
        c.Section("RAW 每请求诊断结果契约");
        const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Static | BindingFlags.Instance;
        var loaderType = typeof(RawLoader);
        c.True("RawLoader 无 LastDecodeError 成员",
            loaderType.GetMember("LastDecodeError", members).Length == 0);
        c.True("RawLoader 无 SetLastDecodeError 成员",
            loaderType.GetMember("SetLastDecodeError", members).Length == 0);

        if (RawLoader.CurrentOrNull is null)
        {
            var unavailable = RawLoader
                .DecodeWithDiagnosticsAsync(new LocalFileRef("unsupported.raw"), null)
                .GetAwaiter().GetResult();
            c.True("未注入解码器时按请求返回失败原因",
                !unavailable.Success && unavailable.Image is null
                    && !string.IsNullOrWhiteSpace(unavailable.FailureReason),
                "Success=" + unavailable.Success + " Reason=" + (unavailable.FailureReason ?? "<null>"));
        }

        var previous = RawLoader.CurrentOrNull;
        var decoder = new PerRequestDiagnosticRawDecoder();
        try
        {
            RawLoader.Initialize(decoder);
            var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            decoder.RegisterGate("request-a.raw", gateA);
            decoder.RegisterGate("request-b.raw", gateB);
            var requestA = RawLoader.DecodeWithDiagnosticsAsync(new LocalFileRef("request-a.raw"), null);
            var requestB = RawLoader.DecodeWithDiagnosticsAsync(new LocalFileRef("request-b.raw"), null);
            gateB.SetResult();
            var resultB = requestB.GetAwaiter().GetResult();
            gateA.SetResult();
            var resultA = requestA.GetAwaiter().GetResult();
            c.True("并发请求的失败原因互不覆盖",
                resultA.FailureReason == "失败:request-a.raw"
                    && resultB.FailureReason == "失败:request-b.raw",
                $"A={resultA.FailureReason ?? "<null>"} B={resultB.FailureReason ?? "<null>"}");
            c.True("失败结果不携带图像", !resultA.Success && resultA.Image is null);
        }
        finally
        {
            if (previous is not null) RawLoader.Initialize(previous);
        }
    }

    private sealed class PerRequestDiagnosticRawDecoder : IRawDecoder
    {
        private readonly Dictionary<string, TaskCompletionSource> _gates = new(StringComparer.Ordinal);

        public bool IsSupported => true;

        public bool OutputPreRotated => false;

        public Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
            => Task.FromResult<DecodedImage?>(null);

        public void RegisterGate(string name, TaskCompletionSource gate) => _gates[name] = gate;

        public async Task<RawDecodeResult> DecodeWithDiagnosticsAsync(IFileRef file, int? maxSize)
        {
            if (_gates.TryGetValue(file.Name, out var gate))
            {
                await gate.Task.ConfigureAwait(false);
            }

            return new RawDecodeResult(null, "失败:" + file.Name);
        }
    }

    private static (string Name, int Width, int Height)[] Sizes()
        =>
        [
            ("全幅", SourceWidth, SourceHeight),
            ("缩图", ScaledWidth, ScaledHeight),
        ];

    private static byte[]? ConvertTo(
        YuvImage image,
        PixelEncoding encoding,
        ImageColorSpace colorSpace,
        int width,
        int height,
        out string? reason)
    {
        var stride = checked(width * DecodedImage.BytesPerPixel(encoding));
        var buffer = new byte[checked(stride * height)];
        var converted = encoding switch
        {
            PixelEncoding.RgbaF16 => YuvImageConverter.TryConvertToRgbaLinearF16(image, width, height, buffer, stride, out reason),
            PixelEncoding.Bgra32 => YuvImageConverter.TryConvertToBgra32(image, width, height, buffer, stride, out reason),
            _ => YuvImageConverter.TryConvertToRgba8(image, width, height, buffer, stride, colorSpace, out reason),
        };
        return converted ? buffer : null;
    }

    /// <summary>建一张 4:2:0 合成图：平面布局按低位对齐，半平面交错按 P010 口径高对齐。</summary>
    private static PinnedYuvImage Build420(int bitDepth, bool interleaved, int primaries)
    {
        var bytesPerSample = bitDepth > 8 ? 2 : 1;
        var sampleShift = bitDepth > 8 ? 16 - bitDepth : 0;
        // 只有交错(P010)按高位对齐写;平面参考一律低位对齐,与 FFmpeg YUV420P10LE 一致。
        var writeShift = interleaved ? sampleShift : 0;
        var chromaWidth = (SourceWidth + 1) / 2;
        var chromaHeight = (SourceHeight + 1) / 2;

        var luma = new byte[Align(SourceWidth * bytesPerSample) * SourceHeight];
        for (var y = 0; y < SourceHeight; y++)
        {
            for (var x = 0; x < SourceWidth; x++)
            {
                WriteSample(luma, (y * Align(SourceWidth * bytesPerSample)) + (x * bytesPerSample),
                    SampleAt(x, y, seed: 3, bitDepth), bytesPerSample, writeShift);
            }
        }

        var lumaStride = Align(SourceWidth * bytesPerSample);
        var chromaStride = Align(chromaWidth * (interleaved ? 2 : 1) * bytesPerSample);
        var owned = new PinnedYuvImage();
        var lumaAddress = owned.Pin(luma);

        IntPtr cbAddress, crAddress;
        if (interleaved)
        {
            // NV12/P010: Cb 与 Cr 交错在同一平面,Cr 指向首个 Cr 样本。
            var chroma = new byte[chromaStride * chromaHeight];
            for (var y = 0; y < chromaHeight; y++)
            {
                for (var x = 0; x < chromaWidth; x++)
                {
                    var offset = (y * chromaStride) + (x * 2 * bytesPerSample);
                    WriteSample(chroma, offset, SampleAt(x, y, seed: 11, bitDepth), bytesPerSample, sampleShift);
                    WriteSample(chroma, offset + bytesPerSample, SampleAt(x, y, seed: 17, bitDepth), bytesPerSample, sampleShift);
                }
            }

            cbAddress = owned.Pin(chroma);
            crAddress = IntPtr.Add(cbAddress, bytesPerSample);
        }
        else
        {
            var cb = new byte[chromaStride * chromaHeight];
            var cr = new byte[chromaStride * chromaHeight];
            for (var y = 0; y < chromaHeight; y++)
            {
                for (var x = 0; x < chromaWidth; x++)
                {
                    var offset = (y * chromaStride) + (x * bytesPerSample);
                    WriteSample(cb, offset, SampleAt(x, y, seed: 11, bitDepth), bytesPerSample, 0);
                    WriteSample(cr, offset, SampleAt(x, y, seed: 17, bitDepth), bytesPerSample, 0);
                }
            }

            cbAddress = owned.Pin(cb);
            crAddress = owned.Pin(cr);
        }

        owned.Image = new YuvImage
        {
            Tiles =
            [
                new YuvTile
                {
                    Y = lumaAddress,
                    Cb = cbAddress,
                    Cr = crAddress,
                    StrideY = lumaStride,
                    StrideCb = chromaStride,
                    StrideCr = chromaStride,
                    Column = 0,
                    Row = 0,
                    Width = SourceWidth,
                    Height = SourceHeight,
                    ChromaPixelStride = interleaved ? 2 : 0,
                    SampleShift = interleaved ? sampleShift : 0,
                },
            ],
            CanvasWidth = SourceWidth,
            CanvasHeight = SourceHeight,
            BitDepth = bitDepth,
            Chroma = HeifChromaSampling.Yuv420,
            MatrixCode = 1,
            PrimariesCode = primaries,
            TransferCode = 13,
            FullRange = true,
        };
        return owned;
    }

    private static int SampleAt(int x, int y, int seed, int bitDepth)
    {
        var maximum = (1 << bitDepth) - 1;
        return (int)((((long)x * 73) + ((long)y * 151) + (seed * 911)) % maximum);
    }

    private static void WriteSample(byte[] plane, int offset, int value, int bytesPerSample, int shift)
    {
        var raw = shift > 0 ? value << shift : value;
        if (bytesPerSample == 2)
        {
            plane[offset] = (byte)raw;
            plane[offset + 1] = (byte)(raw >> 8);
            return;
        }

        plane[offset] = (byte)raw;
    }

    private static int Align(int value) => (value + 31) / 32 * 32;

    /// <summary>持有合成平面的固定句柄，避免转换期间被 GC 移动。</summary>
    private sealed class PinnedYuvImage : IDisposable
    {
        private readonly List<GCHandle> _handles = [];

        public YuvImage Image { get; set; } = null!;

        public IntPtr Pin(object value)
        {
            var handle = GCHandle.Alloc(value, GCHandleType.Pinned);
            _handles.Add(handle);
            return handle.AddrOfPinnedObject();
        }

        public void Dispose()
        {
            foreach (var handle in _handles) handle.Free();
            _handles.Clear();
        }
    }

    /// <summary>注入用的硬件解码器替身：成功时产出与容器声明一致的合成平面，失败时给出原因。</summary>
    private sealed class MockHardwareDecoder(bool fail) : IHeifHardwareTileDecoder
    {
        private readonly bool _fail = fail;

        public int Calls;

        public int Disposed;

        public bool CanDecode(HeifContainer container) => container.Tiles.Count > 0;

        public bool TryDecodeTiles(
            HeifContainer container,
            out YuvTile[] tiles,
            out HeifHardwareFrameInfo frameInfo,
            out IDisposable? lease,
            CancellationToken cancellationToken,
            out string? reason)
        {
            Interlocked.Increment(ref Calls);
            cancellationToken.ThrowIfCancellationRequested();
            if (_fail)
            {
                tiles = [];
                frameInfo = default;
                lease = null;
                reason = "模拟硬件解码不可用";
                return false;
            }

            var handles = new List<GCHandle>();
            try
            {
                tiles = BuildTiles(container, handles, out frameInfo);
                lease = new MockLease(handles, this);
                reason = null;
                return true;
            }
            catch
            {
                foreach (var handle in handles) handle.Free();
                throw;
            }
        }

        private static YuvTile[] BuildTiles(
            HeifContainer container,
            List<GCHandle> handles,
            out HeifHardwareFrameInfo frameInfo)
        {
            var bitDepth = ResolveBitDepth(container);
            var chromaFormat = container.ChromaFormat;
            var bytesPerSample = bitDepth > 8 ? 2 : 1;
            var sampleShift = bitDepth > 8 ? 16 - bitDepth : 0;
            var middle = 1 << (bitDepth - 1);
            var tiles = new YuvTile[container.Tiles.Count];
            for (var index = 0; index < tiles.Length; index++)
            {
                var declared = container.Tiles[index];
                var lumaStride = Align(declared.Width * bytesPerSample);
                var luma = new byte[lumaStride * declared.Height];
                for (var y = 0; y < declared.Height; y++)
                {
                    for (var x = 0; x < declared.Width; x++)
                    {
                        WriteSample(luma, (y * lumaStride) + (x * bytesPerSample), middle, bytesPerSample, sampleShift);
                    }
                }

                handles.Add(GCHandle.Alloc(luma, GCHandleType.Pinned));
                var lumaAddress = handles[^1].AddrOfPinnedObject();

                var chromaWidth = chromaFormat switch
                {
                    0 => 0,
                    2 => (declared.Width + 1) / 2,
                    3 => declared.Width,
                    _ => (declared.Width + 1) / 2,
                };
                var chromaHeight = chromaFormat switch
                {
                    0 => 0,
                    1 => (declared.Height + 1) / 2,
                    _ => declared.Height,
                };
                var chromaStride = Align(Math.Max(chromaWidth, 1) * 2 * bytesPerSample);
                var cbAddress = IntPtr.Zero;
                var crAddress = IntPtr.Zero;
                var chromaPixelStride = 0;
                var sampleShiftForTile = sampleShift;
                if (chromaFormat != 0)
                {
                    // 统一按半平面交错产出：覆盖 NV12/P010 与 4:2:2/4:4:4 的交错色度读取。
                    var chroma = new byte[chromaStride * chromaHeight];
                    for (var y = 0; y < chromaHeight; y++)
                    {
                        for (var x = 0; x < chromaWidth; x++)
                        {
                            var offset = (y * chromaStride) + (x * 2 * bytesPerSample);
                            WriteSample(chroma, offset, middle, bytesPerSample, sampleShift);
                            WriteSample(chroma, offset + bytesPerSample, middle, bytesPerSample, sampleShift);
                        }
                    }

                    handles.Add(GCHandle.Alloc(chroma, GCHandleType.Pinned));
                    cbAddress = handles[^1].AddrOfPinnedObject();
                    crAddress = IntPtr.Add(cbAddress, bytesPerSample);
                    chromaPixelStride = 2;
                }

                tiles[index] = new YuvTile
                {
                    Y = lumaAddress,
                    Cb = cbAddress,
                    Cr = crAddress,
                    StrideY = lumaStride,
                    StrideCb = chromaStride,
                    StrideCr = chromaStride,
                    Column = declared.PixelX,
                    Row = declared.PixelY,
                    Width = declared.Width,
                    Height = declared.Height,
                    ChromaPixelStride = chromaPixelStride,
                    SampleShift = sampleShiftForTile,
                };
            }

            frameInfo = new HeifHardwareFrameInfo
            {
                Width = container.Width,
                Height = container.Height,
                BitDepth = bitDepth,
                ChromaFormat = chromaFormat,
                FullRange = true,
                Matrix = 1,
                Primaries = 1,
                Transfer = 13,
            };
            return tiles;
        }

        private static int ResolveBitDepth(HeifContainer container)
        {
            var declared = container.PixelInfo.BitsPerChannel;
            if (declared.Count > 0 && declared[0] is 8 or 10 or 12) return declared[0];
            return container.PixelInfo.LumaBits is 8 or 10 or 12 ? container.PixelInfo.LumaBits : 8;
        }

        private sealed class MockLease(List<GCHandle> handles, MockHardwareDecoder owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                foreach (var handle in handles) handle.Free();
                Interlocked.Increment(ref owner.Disposed);
            }
        }
    }
}
