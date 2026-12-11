using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DirectN;
using PhotoViewer.Core.Color;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Windows.Core;

/// <summary>
/// Windows 常驻 <c>D3D11VA</c> HEIF 硬件解码器:硬解出 <c>NV12</c>/<c>P010</c> 纹理瓦片后,
/// 在显存内完成网格拼接、YCbCr 反矩阵、传递函数线性化与原色转换,再用两遍可分离 Mitchell 缩放
/// 直达目标尺寸,最后单次回读到 <see cref="DecodedImage"/>。
/// </summary>
/// <remarks>
/// 只接受 4:2:0 的 8/10 位 HEVC:4:2:2、4:4:4、单色、12 位、超出 4096 的瓦片或驱动未声明支持的档位
/// 一律返回 false,由 <see cref="FastHeifDecoder"/> 无缝回退 CPU <c>pvhevc</c>。
/// 设备与视频解码能力在首次使用时探测一次;会话按 <c>(tileW, tileH, bitDepth)</c> 常驻最多两个,
/// 15 秒空闲或内存压力 <see cref="PressureLevel.Caution"/> 起释放。
/// 所有 D3D11 立即上下文访问由同一把锁串行化:解码在后台线程进行,不触碰 UI 线程的交换链设备。
/// </remarks>
internal sealed partial class WindowsHardwareHevcDecoder : IHeifHardwareImageDecoder, IMemoryClient, IDisposable
{
    private const string LibraryName = "pvhevc";

    /// <summary><c>D3D11_DECODER_PROFILE_HEVC_VLD_MAIN</c>。</summary>
    private static readonly Guid HevcVldMain = new("5b11d51b-2f4c-4452-bcc3-09f2a1160cc0");

    /// <summary><c>D3D11_DECODER_PROFILE_HEVC_VLD_MAIN10</c>。</summary>
    private static readonly Guid HevcVldMain10 = new("107af0e0-ef1a-4d19-aba8-67a163073d13");

    /// <summary>空闲会话与复用纹理的常驻时长。</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    /// <summary>常驻解码会话上限。</summary>
    private const int MaxIdleSessions = 2;

    /// <summary>单块瓦片的编码边上限;超出说明不是常见相机网格,交给 CPU 更稳。</summary>
    private const int MaxTileEdge = 4096;

    /// <summary>创建硬件设备时尝试的 Feature Level(<c>D3D_FEATURE_LEVEL</c> 数值,顺序即优先级)。</summary>
    private static readonly uint[] FeatureLevels = [0xB100, 0xB000, 0xA000];

    /// <summary><c>D3D_DRIVER_TYPE_HARDWARE</c>。</summary>
    private const int DriverTypeHardware = 1;

    /// <summary><c>D3D11_CREATE_DEVICE_BGRA_SUPPORT</c>。</summary>
    private const uint CreateBgraSupport = 0x20;

    /// <summary><c>D3D11_CREATE_DEVICE_VIDEO_SUPPORT</c>。</summary>
    private const uint CreateVideoSupport = 0x800;

    /// <summary><c>D3D11_SDK_VERSION</c>。</summary>
    private const uint D3d11SdkVersion = 7;

    private static readonly float[] ClearColor = [0f, 0f, 0f, 1f];

    // ===== 常量缓冲偏移(与着色器 cbuffer 的 float4 顺序一一对应) =====
    private const int ParamSize = 0;       // clipW, clipH, codedW, codedH
    private const int ParamChroma = 4;     // chromaW, chromaH, validChromaW, validChromaH
    private const int ParamLuma = 8;       // lumaScale, lumaOffset, chromaScale, chromaOffset
    private const int ParamYcc = 12;       // redFromCr, blueFromCb, greenFromCb, greenFromCr
    private const int ParamMeta = 16;      // rawScale, curve, icc, reserved
    private const int ParamMatrix = 20;    // 3×3 matrix rows
    private const int ParamSource = 32;    // srcW, srcH, reserved, reserved
    private const int ParamTarget = 36;    // dstW, dstH, axis, mode
    private const int ParamP3 = 40;        // sRGB → Display P3 matrix rows
    private const int ParamCount = 64;

    // ===== 着色器契约 =====
    private const int CurveLinear = 0;
    private const int CurveSrgb = 1;
    private const int CurveBt709 = 2;
    private const int CurveGamma22 = 3;
    private const int CurveGamma28 = 4;

    private const int ModeF16 = 0;
    private const int ModeRgba8Srgb = 1;
    private const int ModeBgra8 = 2;
    private const int ModeRgba8P3 = 3;

    /// <summary>源原色 → 线性 sRGB 矩阵(BT.2020 与 Display P3 由共享转换器的同一组常量得到)。</summary>
    private static readonly float[] Bt2020ToSrgb =
    [
        1.6604910f, -0.5876411f, -0.0728499f,
        -0.1245505f, 1.1328999f, -0.0083494f,
        -0.0181508f, -0.1005789f, 1.1187297f,
    ];

    private static readonly float[] P3ToSrgb =
    [
        1.2249401f, -0.2249404f, 0.0000000f,
        -0.0420569f, 1.0420569f, 0.0000000f,
        -0.0196376f, -0.0786361f, 1.0982735f,
    ];

    /// <summary>线性 sRGB → 线性 Display P3(与共享转换器同一组常量)。</summary>
    private static readonly float[] SrgbToP3 =
    [
        0.8224620f, 0.1775382f, 0.0000000f,
        0.0331942f, 0.9668059f, 0.0000000f,
        0.0170827f, 0.0723975f, 0.9105200f,
    ];

    private static readonly float[] IdentityMatrix =
    [
        1f, 0f, 0f,
        0f, 1f, 0f,
        0f, 0f, 1f,
    ];

    private static readonly string ShaderSource = """
        Texture2D<float4> Source2D : register(t0);
        Texture2DArray<float4> LumaPlane : register(t0);
        Texture2DArray<float4> ChromaPlane : register(t1);
        SamplerState LinearSampler : register(s0);

        cbuffer PvParams : register(b0)
        {
            float4 Size;     // clipW, clipH, codedW, codedH
            float4 Chroma;   // chromaW, chromaH, validChromaW, validChromaH
            float4 Luma;     // lumaScale, lumaOffset, chromaScale, chromaOffset
            float4 Ycc;      // redFromCr, blueFromCb, greenFromCb, greenFromCr
            float4 Meta;     // rawScale, curve, icc, reserved
            float4 Mat0;
            float4 Mat1;
            float4 Mat2;
            float4 Src;      // srcW, srcH, reserved, reserved
            float4 Dst;      // dstW, dstH, axis(0=horizontal,1=vertical), mode(0=F16,1=RGBA8,2=BGRA8,3=RGBA8 P3)
            float4 P3Row0;
            float4 P3Row1;
            float4 P3Row2;
            float4 Pad;
        };

        struct VSOutput
        {
            float4 position : SV_Position;
            float2 uv : TEXCOORD0;
        };

        VSOutput VSQuad(uint id : SV_VertexID)
        {
            VSOutput output;
            float2 uv = float2(id & 1, id >> 1);
            output.uv = uv;
            output.position = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
            return output;
        }

        float LinearizeChannel(float value)
        {
            value = saturate(value);
            int curve = (int)(Meta.y + 0.5);
            float result = pow(value, 2.8);
            if (curve == 0) result = value;
            else if (curve == 1) result = value <= 0.04045 ? value / 12.92 : pow((value + 0.055) / 1.055, 2.4);
            else if (curve == 2) result = value <= 0.081 ? value / 4.5 : pow((value + 0.099) / 1.099, 1.0 / 0.45);
            else if (curve == 3) result = pow(value, 2.2);
            return result;
        }

        float4 PSYuv(VSOutput input) : SV_Target
        {
            int2 local = int2(floor(input.uv * Size.xy));
            float lumaSample = LumaPlane.Load(int4(local.x, local.y, 0, 0)).r;

            float2 chromaUv = (float2(local) + 0.5) * 0.5 / Chroma.xy;
            float2 chromaMin = 0.5 / Chroma.xy;
            float2 chromaMax = (Chroma.zw - 0.5) / Chroma.xy;
            chromaUv = clamp(chromaUv, chromaMin, chromaMax);
            float2 chromaSample = ChromaPlane.SampleLevel(LinearSampler, float3(chromaUv, 0.0), 0.0).rg;

            float rawScale = Meta.x;
            float luma = lumaSample * rawScale * Luma.x + Luma.y;
            float blue = chromaSample.x * rawScale * Luma.z + Luma.w;
            float red = chromaSample.y * rawScale * Luma.z + Luma.w;

            float3 rgb;
            rgb.r = luma + red * Ycc.x;
            rgb.g = luma - blue * Ycc.z - red * Ycc.w;
            rgb.b = luma + blue * Ycc.y;

            if (Meta.z > 0.5) return float4(saturate(rgb), 1.0);

            float3 lin = float3(
                LinearizeChannel(rgb.r),
                LinearizeChannel(rgb.g),
                LinearizeChannel(rgb.b));
            float3 scrgb = float3(
                dot(Mat0.xyz, lin),
                dot(Mat1.xyz, lin),
                dot(Mat2.xyz, lin));
            return float4(scrgb, 1.0);
        }

        float Mitchell(float x)
        {
            float b = 1.0 / 3.0;
            float c = 1.0 / 3.0;
            x = abs(x);
            float result = 0.0;
            if (x < 1.0)
            {
                float p = (12.0 - 9.0 * b - 6.0 * c) * x + (-18.0 + 12.0 * b + 6.0 * c);
                result = (p * x * x + 6.0 - 2.0 * b) / 6.0;
            }
            else if (x < 2.0)
            {
                float p = (-b - 6.0 * c) * x;
                p = (p + 6.0 * b + 30.0 * c) * x;
                p = (p - 12.0 * b - 48.0 * c) * x;
                result = (p + 8.0 * b + 24.0 * c) / 6.0;
            }
            return result;
        }

        float3 EncodeSrgb(float3 lin)
        {
            lin = saturate(lin);
            float3 low = lin * 12.92;
            float3 high = 1.055 * pow(lin, 1.0 / 2.4) - 0.055;
            return float3(
                lin.r <= 0.0031308 ? low.r : high.r,
                lin.g <= 0.0031308 ? low.g : high.g,
                lin.b <= 0.0031308 ? low.b : high.b);
        }

        float3 FinishOutput(float3 lin)
        {
            int mode = (int)(Dst.w + 0.5);
            if (mode == 3)
            {
                lin = float3(
                    dot(P3Row0.xyz, lin),
                    dot(P3Row1.xyz, lin),
                    dot(P3Row2.xyz, lin));
            }
            if (mode == 0) return lin;
            return EncodeSrgb(lin);
        }

        float4 PackOutput(float3 lin)
        {
            float3 encoded = FinishOutput(lin);
            int mode = (int)(Dst.w + 0.5);
            if (mode == 2) return float4(encoded.b, encoded.g, encoded.r, 1.0);
            return float4(encoded, 1.0);
        }

        float4 PSEncode(VSOutput input) : SV_Target
        {
            int2 pixel = int2(floor(input.uv * Dst.xy));
            return PackOutput(Source2D.Load(int3(pixel, 0)).rgb);
        }

        float4 PSResample(VSOutput input) : SV_Target
        {
            int2 pixel = int2(floor(input.uv * Dst.xy));
            bool horizontal = Dst.z < 0.5;
            float ratio = horizontal ? Src.x / Dst.x : Src.y / Dst.y;
            float filterScale = max(1.0, ratio);
            float support = 2.0 * filterScale;
            float center = horizontal ? (pixel.x + 0.5) * ratio - 0.5 : (pixel.y + 0.5) * ratio - 0.5;
            int sourceLength = (int)(horizontal ? Src.x : Src.y);
            int first = (int)ceil(center - support);
            int last = (int)floor(center + support);

            float3 accumulator = float3(0.0, 0.0, 0.0);
            float total = 0.0;
            [loop] for (int tap = first; tap <= last; ++tap)
            {
                float weight = Mitchell((tap - center) / filterScale);
                int index = clamp(tap, 0, sourceLength - 1);
                float3 sampled = horizontal
                    ? Source2D.Load(int3(index, pixel.y, 0)).rgb
                    : Source2D.Load(int3(pixel.x, index, 0)).rgb;
                accumulator += sampled * weight;
                total += weight;
            }

            float3 lin = total != 0.0
                ? accumulator / total
                : Source2D.Load(int3(pixel.x, pixel.y, 0)).rgb;
            return PackOutput(lin);
        }
        """;

    private static readonly Lazy<WindowsHardwareHevcDecoder> s_instance = new(
        static () => new WindowsHardwareHevcDecoder(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>进程内唯一实例(由 <see cref="FastHeifDecoder"/> 持有,随进程退出释放)。</summary>
    internal static WindowsHardwareHevcDecoder Instance => s_instance.Value;

    private readonly object _initializationGate = new();
    private readonly object _deviceGate = new();
    private readonly List<DecodeSession> _idleSessions = new(MaxIdleSessions);
    private readonly float[] _parameters = new float[ParamCount];

    private IComObject<ID3D11Device>? _device;
    private IComObject<ID3D11DeviceContext>? _context;
    private IComObject<ID3D11VertexShader>? _vertexShader;
    private IComObject<ID3D11PixelShader>? _yuvShader;
    private IComObject<ID3D11PixelShader>? _resampleShader;
    private IComObject<ID3D11PixelShader>? _encodeShader;
    private IComObject<ID3D11SamplerState>? _linearSampler;
    private IComObject<ID3D11Buffer>? _parametersBuffer;
    private IntPtr _hardwareDevice;

    private RenderTexture? _canvas;
    private RenderTexture? _horizontal;
    private RenderTexture? _final;
    private StagingTexture? _staging;
    private PlaneCopyTexture? _planeCopy;

    private Timer? _idleTimer;
    private int _initialized;
    private int _available;
    private int _disposed;
    private int _trimRequested;
    private int _supportsRgba8Target;
    private long _hardwareDecodeCount;
    private long _lastUse;
    private long _idleSessionBytes;
    private long _activeSessionBytes;
    private long _textureBytes;
    private string? _unavailableReason;

    /// <summary>构造进程内唯一实例,并登记进程退出时释放原生设备。</summary>
    private WindowsHardwareHevcDecoder()
    {
        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            if (s_instance.IsValueCreated) s_instance.Value.Dispose();
        };
    }

    /// <inheritdoc/>
    public string Name => "windows-hevc-d3d11va";

    /// <summary>当前 GPU 是否实测支持 8 位 4:2:0 HEVC 硬解(<c>NV12</c>)。</summary>
    public bool Supports8Bit420 { get; private set; }

    /// <summary>当前 GPU 是否实测支持 10 位 4:2:0 HEVC 硬解(<c>P010</c>)。</summary>
    public bool Supports10Bit420 { get; private set; }

    /// <summary>成功走完整图硬解的次数(诊断用)。</summary>
    public long HardwareDecodeCount => Interlocked.Read(ref _hardwareDecodeCount);

    /// <summary>最近一次解码是否落在整图硬解路径上(诊断用)。</summary>
    public bool LastUsedHardware { get; private set; }

    /// <summary>是否已成功建立 D3D11VA 解码能力(初始化失败后恒为 false)。</summary>
    public bool IsAvailable
    {
        get
        {
            EnsureInitialized();
            return Volatile.Read(ref _available) != 0;
        }
    }

    /// <summary>能力诊断摘要(启动日志/验收探针用)。</summary>
    public string Description
    {
        get
        {
            EnsureInitialized();
            return Volatile.Read(ref _available) == 0
                ? "不可用(" + (_unavailableReason ?? "未知原因") + ")"
                : "ok(8bit=" + Supports8Bit420 + " 10bit=" + Supports10Bit420
                    + " decodes=" + HardwareDecodeCount + ")";
        }
    }

    /// <inheritdoc/>
    public long FootprintBytes => Volatile.Read(ref _idleSessionBytes)
        + Volatile.Read(ref _activeSessionBytes)
        + Volatile.Read(ref _textureBytes);

    /// <inheritdoc/>
    public bool CanDecode(HeifContainer container)
    {
        try
        {
            if (container is null || !EnsureInitialized()) return false;
            if (container.ChromaFormat != 1) return false;

            var tiles = container.Tiles;
            if (tiles.Count == 0) return false;

            int bitDepth = ResolveBitDepth(container);
            if (bitDepth is not (8 or 10)) return false;
            if (bitDepth == 8 && !Supports8Bit420) return false;
            if (bitDepth == 10 && !Supports10Bit420) return false;

            int tileWidth = tiles[0].Width;
            int tileHeight = tiles[0].Height;
            if (tileWidth <= 0 || tileHeight <= 0 || tileWidth > MaxTileEdge || tileHeight > MaxTileEdge) return false;
            for (int index = 0; index < tiles.Count; index++)
            {
                var tile = tiles[index];
                if (tile.Width != tileWidth || tile.Height != tileHeight
                    || tile.Width <= 0 || tile.Height <= 0) return false;
            }

            return IsColorSupported(container.Color);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public bool TryDecodeImage(
        HeifContainer container,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out DecodedImage? image,
        out string? reason)
    {
        image = null;
        reason = null;
        LastUsedHardware = false;

        if (container is null)
        {
            reason = "HEIF 容器为空";
            return false;
        }

        if (encoding is not (PixelEncoding.RgbaF16 or PixelEncoding.Bgra32 or PixelEncoding.Rgba8))
        {
            reason = "整图硬解不支持的展示编码 " + encoding;
            return false;
        }

        if (encoding == PixelEncoding.Rgba8
            && rgba8ColorSpace is not (ImageColorSpace.Srgb or ImageColorSpace.DisplayP3))
        {
            reason = "8 位 RGBA 只支持 sRGB 或 Display P3 目标色彩空间";
            return false;
        }

        if (targetWidth <= 0 || targetHeight <= 0
            || targetWidth > container.Width || targetHeight > container.Height)
        {
            reason = "目标尺寸 " + targetWidth + "x" + targetHeight + " 非法";
            return false;
        }

        if (!EnsureInitialized())
        {
            reason = _unavailableReason ?? "D3D11VA 硬件解码不可用";
            return false;
        }

        if (!CanDecode(container))
        {
            reason = "容器不在 D3D11VA 整图硬解能力面内";
            return false;
        }

        if (encoding != PixelEncoding.RgbaF16 && Volatile.Read(ref _supportsRgba8Target) == 0)
        {
            reason = "GPU 不支持 R8G8B8A8_UNORM 渲染目标,8 位出口回退 CPU";
            return false;
        }

        lock (_deviceGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                reason = "D3D11VA 解码器已释放";
                return false;
            }

            _lastUse = Stopwatch.GetTimestamp();
            try
            {
                var decoded = TryDecodeCore(
                    container,
                    targetWidth,
                    targetHeight,
                    encoding,
                    rgba8ColorSpace,
                    cancellationToken,
                    out image,
                    out reason);
                if (decoded)
                {
                    Interlocked.Increment(ref _hardwareDecodeCount);
                    LastUsedHardware = true;
                }

                return decoded;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                reason = "D3D11VA 整图解码异常:" + exception.GetType().Name + ":" + exception.Message;
                image = null;
                return false;
            }
            finally
            {
                _lastUse = Stopwatch.GetTimestamp();
                if (Volatile.Read(ref _trimRequested) != 0)
                {
                    ReleaseIdleLocked(TimeSpan.Zero, releaseTextures: true);
                    Interlocked.Exchange(ref _trimRequested, 0);
                }
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>整图硬解由 <see cref="TryDecodeImage"/> 承担;本类不提供瓦片平面出口。</remarks>
    public bool TryDecodeTiles(
        HeifContainer container,
        out YuvTile[] tiles,
        out HeifHardwareFrameInfo frameInfo,
        out IDisposable? lease,
        CancellationToken cancellationToken,
        out string? reason)
    {
        tiles = Array.Empty<YuvTile>();
        frameInfo = default;
        lease = null;
        reason = "整图硬解优先;本解码器不提供 YUV 瓦片平面出口";
        return false;
    }

    // ------------------------------------------------------------------
    // 能力探测与设备初始化
    // ------------------------------------------------------------------

    /// <summary>串行完成一次性的设备、能力与着色器初始化;失败后恒为不可用。</summary>
    private bool EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized) != 0)
        {
            bool available = Volatile.Read(ref _available) != 0;
            if (available && Volatile.Read(ref _trimRequested) != 0) ApplyPendingTrim();
            return available;
        }

        lock (_initializationGate)
        {
            if (Volatile.Read(ref _initialized) != 0) return Volatile.Read(ref _available) != 0;
            try
            {
                // DirectN 的 D3D11 COM 封装是经典 RCW,无 proxy/stub;在 UI 线程(STA)上创建设备会绑死到 STA,
                // 随后后台解码线程(MTA)跨套间访问会 E_NOINTERFACE。调用方在 STA 时强制切到线程池 MTA 创建。
                bool ok;
                string? reason;
                if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                {
                    (ok, reason) = System.Threading.Tasks.Task.Run(() =>
                    {
                        bool initialized = InitializeCore(out var initReason);
                        return (initialized, initReason);
                    }).GetAwaiter().GetResult();
                }
                else
                {
                    ok = InitializeCore(out reason);
                }

                if (ok)
                {
                    Volatile.Write(ref _available, 1);
                    _unavailableReason = null;
                }
                else
                {
                    _unavailableReason = reason ?? "未知原因";
                }
            }
            catch (Exception exception)
            {
                _unavailableReason = "D3D11VA 初始化失败:" + exception.GetType().Name + ":" + exception.Message;
            }
            finally
            {
                Volatile.Write(ref _initialized, 1);
            }

            return Volatile.Read(ref _available) != 0;
        }
    }

    /// <summary>建立后台 D3D11 设备、探测视频解码档位、编译着色器并绑定 FFmpeg D3D11VA 设备。</summary>
    private bool InitializeCore(out string? reason)
    {
        reason = null;
        EnsureNativeLibraryResolver();

        try
        {
            if (!TryCreateDevice(out var device, out var context, out reason)) return false;
            _device = device;
            _context = context;

            // D3D11 立即上下文本身是线程安全的受限对象;显式开启多线程保护,让 FFmpeg 与我们的绘制
            // 都能安全地复用同一个设备(访问仍由 _deviceGate 串行化)。
            try
            {
                if (device.Object is ID3D10Multithread multithread) multithread.SetMultithreadProtected(true);
            }
            catch (Exception)
            {
                // 驱动拒绝时仍可工作;失败只影响并发保护,不影响单线程闭环。
            }

            if (!TryProbeVideoDecode(device, out bool supports8, out bool supports10, out reason))
            {
                DisposeCore();
                return false;
            }

            Supports8Bit420 = supports8;
            Supports10Bit420 = supports10;
            if (!supports8 && !supports10)
            {
                reason = "GPU 未声明 HEVC 8/10 位 4:2:0 硬件解码档位";
                DisposeCore();
                return false;
            }

            if (!TryCreatePipeline(device, out reason))
            {
                DisposeCore();
                return false;
            }

            if (!TryCreateHardwareDevice(device, out reason))
            {
                DisposeCore();
                return false;
            }

            // 打开再关闭一个会话,确认 FFmpeg 确实能在此设备上驱动 D3D11VA;失败即视为不可用。
            var probeContext = pv_hevc_d3d11_open(_hardwareDevice);
            if (probeContext == IntPtr.Zero)
            {
                reason = "FFmpeg 无法在该 D3D11 设备上打开 D3D11VA HEVC 解码会话";
                DisposeCore();
                return false;
            }

            pv_hevc_d3d11_close(probeContext);

            _lastUse = Stopwatch.GetTimestamp();
            _idleTimer = new Timer(OnIdleTimer, null, IdleTimeout, IdleTimeout);
            MemoryGovernor.Register(this);
            return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            reason = "pvhevc.dll 缺少 D3D11VA 导出:" + exception.Message;
            DisposeCore();
            return false;
        }
        catch (Exception exception)
        {
            reason = "D3D11VA 初始化异常:" + exception.GetType().Name + ":" + exception.Message;
            DisposeCore();
            return false;
        }
    }

    /// <summary>创建专用硬件 D3D11 设备;优先带视频解码支持,失败时退回仅 BGRA 支持。</summary>
    /// <remarks>
    /// 直接调用系统 <c>d3d11.dll</c>:DirectN 1.17 的带 FeatureLevel 数组的六参数重载在本机返回
    /// <c>E_INVALIDARG</c>,而四参数重载又无法带 <c>VIDEO_SUPPORT</c>。原生指针创建后立即包装为
    /// DirectN 的 COM 对象,后续仍走统一的 DirectN 调用面。
    /// </remarks>
    private static unsafe bool TryCreateDevice(
        out IComObject<ID3D11Device> device,
        out IComObject<ID3D11DeviceContext> context,
        out string? reason)
    {
        device = null!;
        context = null!;
        reason = null;
        string? last = null;

        var attempts = new[] { CreateBgraSupport | CreateVideoSupport, CreateBgraSupport };
        fixed (uint* levels = FeatureLevels)
        {
            foreach (var flags in attempts)
            {
                int hresult = D3D11CreateDevice(
                    IntPtr.Zero,
                    DriverTypeHardware,
                    IntPtr.Zero,
                    flags,
                    levels,
                    (uint)FeatureLevels.Length,
                    D3d11SdkVersion,
                    out var devicePointer,
                    out _,
                    out var contextPointer);

                if (hresult >= 0 && devicePointer != IntPtr.Zero && contextPointer != IntPtr.Zero)
                {
                    try
                    {
                        var deviceObject = (ID3D11Device)Marshal.GetObjectForIUnknown(devicePointer);
                        device = new ComObject<ID3D11Device>(deviceObject, true);
                        var contextObject = (ID3D11DeviceContext)Marshal.GetObjectForIUnknown(contextPointer);
                        context = new ComObject<ID3D11DeviceContext>(contextObject, true);
                        return true;
                    }
                    catch (Exception exception)
                    {
                        device?.Dispose();
                        context?.Dispose();
                        device = null!;
                        context = null!;
                        last = exception.GetType().Name + ":" + exception.Message;
                    }
                    finally
                    {
                        Marshal.Release(devicePointer);
                        Marshal.Release(contextPointer);
                    }
                }

                if (devicePointer != IntPtr.Zero) Marshal.Release(devicePointer);
                if (contextPointer != IntPtr.Zero) Marshal.Release(contextPointer);
                last = "0x" + hresult.ToString("X8");
            }
        }

        reason = "无法创建后台 D3D11 硬件设备" + (last is null ? string.Empty : "(" + last + ")");
        return false;
    }

    /// <summary>枚举 <c>ID3D11VideoDevice</c> 的解码档位,实测当前 GPU 的 8/10 位 4:2:0 支持。</summary>
    private static bool TryProbeVideoDecode(
        IComObject<ID3D11Device> device,
        out bool supports8,
        out bool supports10,
        out string? reason)
    {
        supports8 = false;
        supports10 = false;
        reason = null;

        if (device.Object is not ID3D11VideoDevice videoDevice)
        {
            reason = "D3D11 设备不支持 ID3D11VideoDevice(缺少视频解码能力)";
            return false;
        }

        bool hasMain = false;
        bool hasMain10 = false;
        uint count = videoDevice.GetVideoDecoderProfileCount();
        for (uint index = 0; index < count; index++)
        {
            if (!videoDevice.GetVideoDecoderProfile(index, out var profile).IsSuccess) continue;
            if (profile == HevcVldMain) hasMain = true;
            else if (profile == HevcVldMain10) hasMain10 = true;
        }

        if (hasMain)
        {
            supports8 = videoDevice.CheckVideoDecoderFormat(
                HevcVldMain, DXGI_FORMAT.DXGI_FORMAT_NV12, out bool nv12).IsSuccess && nv12;
        }

        if (hasMain10)
        {
            supports10 = videoDevice.CheckVideoDecoderFormat(
                HevcVldMain10, DXGI_FORMAT.DXGI_FORMAT_P010, out bool p010).IsSuccess && p010;
        }

        return true;
    }

    /// <summary>编译着色器、创建线性采样器与常量缓冲,并核对渲染目标格式支持。</summary>
    private bool TryCreatePipeline(IComObject<ID3D11Device> device, out string? reason)
    {
        reason = null;

        if (!device.Object.CheckFormatSupport(DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, out uint f16Support).IsSuccess
            || (f16Support & (uint)D3D11_FORMAT_SUPPORT.D3D11_FORMAT_SUPPORT_RENDER_TARGET) == 0)
        {
            reason = "GPU 不支持 R16G16B16A16_FLOAT 渲染目标";
            return false;
        }

        if (device.Object.CheckFormatSupport(DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, out uint rgba8Support).IsSuccess
            && (rgba8Support & (uint)D3D11_FORMAT_SUPPORT.D3D11_FORMAT_SUPPORT_RENDER_TARGET) != 0)
        {
            Volatile.Write(ref _supportsRgba8Target, 1);
        }

        var source = Encoding.UTF8.GetBytes(ShaderSource);
        using var vertexBlob = D3D11Functions.D3DCompile(source, "heif-hardware.hlsl", "VSQuad", "vs_5_0", 0);
        using var yuvBlob = D3D11Functions.D3DCompile(source, "heif-hardware.hlsl", "PSYuv", "ps_5_0", 0);
        using var resampleBlob = D3D11Functions.D3DCompile(source, "heif-hardware.hlsl", "PSResample", "ps_5_0", 0);
        using var encodeBlob = D3D11Functions.D3DCompile(source, "heif-hardware.hlsl", "PSEncode", "ps_5_0", 0);
        if (vertexBlob is null || yuvBlob is null || resampleBlob is null || encodeBlob is null)
        {
            reason = "D3D11 着色器编译失败";
            return false;
        }

        _vertexShader = device.CreateVertexShader(vertexBlob);
        _yuvShader = device.CreatePixelShader(yuvBlob);
        _resampleShader = device.CreatePixelShader(resampleBlob);
        _encodeShader = device.CreatePixelShader(encodeBlob);

        _linearSampler = device.CreateSamplerState(new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            MipLODBias = 0,
            MaxAnisotropy = 1,
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
            BorderColor = new float[4],
            MinLOD = 0,
            MaxLOD = float.MaxValue,
        });

        _parametersBuffer = device.CreateBuffer(new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(_parameters.Length * sizeof(float)),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
        }, null);

        return true;
    }

    /// <summary>把自有 <c>ID3D11Device</c> 交给 FFmpeg 建立 D3D11VA 设备上下文。</summary>
    private bool TryCreateHardwareDevice(IComObject<ID3D11Device> device, out string? reason)
    {
        reason = null;
        var iid = typeof(ID3D11Device).GUID;
        var unknown = Marshal.GetIUnknownForObject(device.Object);
        try
        {
            if (Marshal.QueryInterface(unknown, in iid, out var devicePointer) != 0)
            {
                reason = "无法取得 ID3D11Device 原生指针";
                return false;
            }

            try
            {
                _hardwareDevice = pv_hevc_d3d11_device_create(devicePointer, 1);
            }
            finally
            {
                Marshal.Release(devicePointer);
            }
        }
        finally
        {
            Marshal.Release(unknown);
        }

        if (_hardwareDevice == IntPtr.Zero)
        {
            reason = "FFmpeg 无法在该设备上建立 D3D11VA 设备上下文";
            return false;
        }

        return true;
    }

    /// <summary>安装本程序集的 pvhevc 解析器,复用共享解码器已配置的加载器(或应用目录默认探测)。</summary>
    private static void EnsureNativeLibraryResolver()
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(WindowsHardwareHevcDecoder).Assembly,
                static (name, _, _) =>
                {
                    if (!string.Equals(name, LibraryName, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;
                    if (FastHeifDecoder.LibraryLoader is { } loader)
                    {
                        var handle = loader();
                        if (handle != IntPtr.Zero) return handle;
                    }

                    var path = Path.Combine(AppContext.BaseDirectory, "pvhevc.dll");
                    return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
                });
        }
        catch (InvalidOperationException)
        {
            // 程序集已有解析器时保留它;默认探测仍能找到应用目录下的 pvhevc.dll。
        }
    }

    // ------------------------------------------------------------------
    // 显存内拼接、色彩转换与缩放
    // ------------------------------------------------------------------

    /// <summary>整图硬解主流程:逐瓦片解码并直接画入 F16 画布,再缩放/编码并单次回读。</summary>
    private unsafe bool TryDecodeCore(
        HeifContainer container,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out DecodedImage? image,
        out string? reason)
    {
        image = null;
        reason = null;

        var tiles = container.Tiles;
        int bitDepth = ResolveBitDepth(container);
        int tileWidth = tiles[0].Width;
        int tileHeight = tiles[0].Height;
        int canvasWidth = container.Width;
        int canvasHeight = container.Height;
        bool wantsIcc = container.Color.HasIccProfile;
        bool needsF16 = encoding == PixelEncoding.RgbaF16 || wantsIcc;

        var session = RentSession(tileWidth, tileHeight, bitDepth, out reason);
        if (session is null) return false;

        bool keepSession = false;
        byte[]? rented = null;
        DecodedImage? coded = null;
        DecodedImage? result = null;
        try
        {
            var canvas = EnsureRenderTexture(ref _canvas, canvasWidth, canvasHeight, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT);
            _context!.Object.ClearRenderTargetView(canvas.Target.Object, ClearColor);

            ColorPlan? color = null;
            for (int index = 0; index < tiles.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tile = tiles[index];
                int clipWidth = Math.Min(tile.Width, canvasWidth - tile.PixelX);
                int clipHeight = Math.Min(tile.Height, canvasHeight - tile.PixelY);
                if (clipWidth <= 0 || clipHeight <= 0)
                {
                    reason = "瓦片 " + index + " 的位置超出画布";
                    return false;
                }

                var frame = default(NativeD3d11Frame);
                int status;
                fixed (byte* stream = tile.AnnexB)
                {
                    status = pv_hevc_d3d11_decode(session.Context, stream, tile.AnnexB.Length, &frame);
                }

                if (status != 0)
                {
                    reason = "pvhevc D3D11VA 解码瓦片失败(" + status + "):" + LastError(session.Context);
                    return false;
                }

                if (!ValidateFrame(frame, tile, bitDepth, out reason)) return false;

                if (color is null)
                {
                    if (!TryBuildColorPlan(container, frame, out var plan, out reason)) return false;
                    color = plan;
                }

                if (!TryBindTileViews(frame, out var lumaView, out var chromaView, out reason)) return false;
                using (lumaView)
                using (chromaView)
                {
                    FillYuvParameters(color.Value, bitDepth, clipWidth, clipHeight, frame, tile);
                    UpdateParameters();
                    DrawTile(canvas.Target, lumaView, chromaView, clipWidth, clipHeight, tile.PixelX, tile.PixelY);
                }
            }

            if (color is null)
            {
                reason = "没有解码出任何瓦片";
                return false;
            }

            _context.Object.OMSetRenderTargets(0, null, null);

            RenderTexture finalTexture = SelectTarget(
                canvas,
                targetWidth,
                targetHeight,
                encoding,
                rgba8ColorSpace,
                needsF16);

            var staging = EnsureStaging(targetWidth, targetHeight, finalTexture.Format);
            _context.Object.CopySubresourceRegion(
                staging.Texture.Object, 0, 0, 0, 0,
                finalTexture.Texture.Object, 0, IntPtr.Zero);

            if (wantsIcc)
            {
                int stride = checked(targetWidth * 8);
                rented = ImageBufferPool.Rent(checked(stride * targetHeight));
                ReadBack(staging, rented, stride);
                coded = ImageBufferPool.CreateImage(
                    rented,
                    targetWidth,
                    targetHeight,
                    stride,
                    PixelEncoding.RgbaF16,
                    ImageColorSpace.Icc,
                    container.Width,
                    container.Height,
                    container.ExifOrientation,
                    container.Color.IccProfile);
                rented = null;

                result = ConvertIcc(
                    coded,
                    encoding,
                    rgba8ColorSpace,
                    container.Width,
                    container.Height,
                    container.ExifOrientation);
            }
            else
            {
                int bytesPerPixel = encoding == PixelEncoding.RgbaF16 ? 8 : 4;
                int stride = checked(targetWidth * bytesPerPixel);
                rented = ImageBufferPool.Rent(checked(stride * targetHeight));
                ReadBack(staging, rented, stride);
                result = ImageBufferPool.CreateImage(
                    rented,
                    targetWidth,
                    targetHeight,
                    stride,
                    encoding,
                    encoding switch
                    {
                        PixelEncoding.RgbaF16 => ImageColorSpace.LinearSrgb,
                        PixelEncoding.Rgba8 => rgba8ColorSpace,
                        _ => ImageColorSpace.Srgb,
                    },
                    container.Width,
                    container.Height,
                    container.ExifOrientation);
                rented = null;
            }

            image = result;
            result = null;
            keepSession = true;
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            reason = "D3D11VA 整图解码失败:" + exception.GetType().Name + ":" + exception.Message;
            return false;
        }
        finally
        {
            if (rented is not null) ImageBufferPool.Return(rented);
            coded?.Release();
            result?.Release();

            if (session is not null)
            {
                if (keepSession) ReturnSession(session);
                else
                {
                    Interlocked.Add(ref _activeSessionBytes, -session.EstimatedBytes);
                    CloseSession(session);
                }
            }
        }
    }

    /// <summary>按尺寸与编码选择最终纹理,按需执行一遍/两遍可分离缩放或纯编码。</summary>
    private RenderTexture SelectTarget(
        RenderTexture canvas,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        bool needsF16)
    {
        int canvasWidth = canvas.Width;
        int canvasHeight = canvas.Height;
        int mode = needsF16 ? ModeF16 : ModeFor(encoding, rgba8ColorSpace);
        var format = needsF16 ? DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT : DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;

        if (targetWidth == canvasWidth && targetHeight == canvasHeight)
        {
            if (needsF16) return canvas;
            var encoded = EnsureRenderTexture(ref _final, targetWidth, targetHeight, format);
            RenderEncode(canvas, encoded, mode);
            return encoded;
        }

        bool horizontal = targetWidth != canvasWidth;
        bool vertical = targetHeight != canvasHeight;

        if (horizontal && vertical)
        {
            var intermediate = EnsureRenderTexture(ref _horizontal, targetWidth, canvasHeight, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT);
            RenderResample(canvas, intermediate, horizontalAxis: true, mode: ModeF16, targetWidth, canvasHeight);
            var finalTexture = EnsureRenderTexture(ref _final, targetWidth, targetHeight, format);
            RenderResample(intermediate, finalTexture, horizontalAxis: false, mode, targetWidth, targetHeight);
            return finalTexture;
        }

        var single = EnsureRenderTexture(ref _final, targetWidth, targetHeight, format);
        if (horizontal)
        {
            // 高度已经是目标值,横向一遍直接落到最终纹理。
            RenderResample(canvas, single, horizontalAxis: true, mode, targetWidth, targetHeight);
        }
        else
        {
            RenderResample(canvas, single, horizontalAxis: false, mode, targetWidth, targetHeight);
        }

        return single;
    }

    /// <summary>逐瓦片 YUV→线性 scRGB(或 ICC 编码值)着色,视口裁掉画布右/下留白。</summary>
    private void DrawTile(
        IComObject<ID3D11RenderTargetView> target,
        IComObject<ID3D11ShaderResourceView> lumaView,
        IComObject<ID3D11ShaderResourceView> chromaView,
        int width,
        int height,
        int left,
        int top)
    {
        var context = _context!.Object;
        context.OMSetRenderTargets(1, [target.Object], null);
        context.RSSetViewports(1,
        [
            new D3D11_VIEWPORT
            {
                TopLeftX = left,
                TopLeftY = top,
                Width = width,
                Height = height,
                MinDepth = 0,
                MaxDepth = 1,
            },
        ]);
        context.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        context.VSSetShader(_vertexShader!.Object, null, 0);
        context.PSSetShader(_yuvShader!.Object, null, 0);
        context.PSSetConstantBuffers(0, 1, [_parametersBuffer!.Object]);
        context.PSSetShaderResources(0, 2, [lumaView.Object, chromaView.Object]);
        context.PSSetSamplers(0, 1, [_linearSampler!.Object]);
        context.Draw(4, 0);
        context.PSSetShaderResources(0, 2, [null!, null!]);
    }

    /// <summary>一遍可分离 Mitchell–Netravali 缩放;横向输出 F16,纵向或最终遍按需编码。</summary>
    private void RenderResample(
        RenderTexture source,
        RenderTexture target,
        bool horizontalAxis,
        int mode,
        int targetWidth,
        int targetHeight)
    {
        Array.Clear(_parameters, 0, _parameters.Length);
        _parameters[ParamSource] = source.Width;
        _parameters[ParamSource + 1] = source.Height;
        _parameters[ParamTarget] = targetWidth;
        _parameters[ParamTarget + 1] = targetHeight;
        _parameters[ParamTarget + 2] = horizontalAxis ? 0 : 1;
        _parameters[ParamTarget + 3] = mode;
        if (mode == ModeRgba8P3) WriteMatrix(_parameters, ParamP3, SrgbToP3);
        UpdateParameters();

        var context = _context!.Object;
        context.OMSetRenderTargets(1, [target.Target.Object], null);
        context.RSSetViewports(1,
        [
            new D3D11_VIEWPORT
            {
                TopLeftX = 0,
                TopLeftY = 0,
                Width = targetWidth,
                Height = targetHeight,
                MinDepth = 0,
                MaxDepth = 1,
            },
        ]);
        context.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        context.VSSetShader(_vertexShader!.Object, null, 0);
        context.PSSetShader(_resampleShader!.Object, null, 0);
        context.PSSetConstantBuffers(0, 1, [_parametersBuffer!.Object]);
        context.PSSetShaderResources(0, 1, [source.View.Object]);
        context.Draw(4, 0);
        context.PSSetShaderResources(0, 2, [null!, null!]);
    }

    /// <summary>尺寸不变时的纯编码遍:线性 scRGB → sRGB/P3 8 位或原样 F16。</summary>
    private void RenderEncode(RenderTexture source, RenderTexture target, int mode)
    {
        Array.Clear(_parameters, 0, _parameters.Length);
        _parameters[ParamTarget] = target.Width;
        _parameters[ParamTarget + 1] = target.Height;
        _parameters[ParamTarget + 3] = mode;
        if (mode == ModeRgba8P3) WriteMatrix(_parameters, ParamP3, SrgbToP3);
        UpdateParameters();

        var context = _context!.Object;
        context.OMSetRenderTargets(1, [target.Target.Object], null);
        context.RSSetViewports(1,
        [
            new D3D11_VIEWPORT
            {
                TopLeftX = 0,
                TopLeftY = 0,
                Width = target.Width,
                Height = target.Height,
                MinDepth = 0,
                MaxDepth = 1,
            },
        ]);
        context.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        context.VSSetShader(_vertexShader!.Object, null, 0);
        context.PSSetShader(_encodeShader!.Object, null, 0);
        context.PSSetConstantBuffers(0, 1, [_parametersBuffer!.Object]);
        context.PSSetShaderResources(0, 1, [source.View.Object]);
        context.Draw(4, 0);
        context.PSSetShaderResources(0, 2, [null!, null!]);
    }

    /// <summary>填充逐瓦片 YUV 着色常量(样本还原公式与共享 <see cref="YuvImageConverter"/> 一致)。</summary>
    private void FillYuvParameters(
        in ColorPlan color,
        int bitDepth,
        int clipWidth,
        int clipHeight,
        in NativeD3d11Frame frame,
        HeifTile tile)
    {
        Array.Clear(_parameters, 0, _parameters.Length);

        _parameters[ParamSize] = clipWidth;
        _parameters[ParamSize + 1] = clipHeight;
        _parameters[ParamSize + 2] = frame.CodedWidth;
        _parameters[ParamSize + 3] = frame.CodedHeight;

        _parameters[ParamChroma] = (frame.CodedWidth + 1) / 2;
        _parameters[ParamChroma + 1] = (frame.CodedHeight + 1) / 2;
        _parameters[ParamChroma + 2] = (tile.Width + 1) / 2;
        _parameters[ParamChroma + 3] = (tile.Height + 1) / 2;

        float scale = 1 << (bitDepth - 8);
        float maximum = (1 << bitDepth) - 1;
        if (color.FullRange)
        {
            _parameters[ParamLuma] = 1f / maximum;
            _parameters[ParamLuma + 1] = 0f;
            _parameters[ParamLuma + 2] = 1f / maximum;
            _parameters[ParamLuma + 3] = -(1 << (bitDepth - 1)) / maximum;
        }
        else
        {
            _parameters[ParamLuma] = 1f / (219f * scale);
            _parameters[ParamLuma + 1] = -16f / 219f;
            _parameters[ParamLuma + 2] = 1f / (224f * scale);
            _parameters[ParamLuma + 3] = -128f / 224f;
        }

        var (kr, kb) = color.Matrix switch
        {
            1 => (0.2126f, 0.0722f),
            9 => (0.2627f, 0.0593f),
            _ => (0.299f, 0.114f),
        };
        float kg = 1f - kr - kb;
        _parameters[ParamYcc] = 2f * (1f - kr);
        _parameters[ParamYcc + 1] = 2f * (1f - kb);
        _parameters[ParamYcc + 2] = 2f * kb * (1f - kb) / kg;
        _parameters[ParamYcc + 3] = 2f * kr * (1f - kr) / kg;

        _parameters[ParamMeta] = bitDepth == 8 ? 255f : 65535f / 64f;
        _parameters[ParamMeta + 1] = color.HasIcc ? CurveLinear : CurveFor(color.Transfer);
        _parameters[ParamMeta + 2] = color.HasIcc ? 1f : 0f;

        var matrix = color.HasIcc ? IdentityMatrix : MatrixFor(color.Primaries);
        WriteMatrix(_parameters, ParamMatrix, matrix);
    }

    private void UpdateParameters()
    {
        unsafe
        {
            fixed (float* pointer = _parameters)
            {
                _context!.Object.UpdateSubresource(
                    _parametersBuffer!.Object, 0, IntPtr.Zero, (IntPtr)pointer, 0, 0);
            }
        }
    }

    private static void WriteMatrix(float[] destination, int offset, float[] matrix)
    {
        // 常量缓冲里每个矩阵行占一个 float4(第 4 分量填 0),不能把 3×3 连续压进去。
        for (int row = 0; row < 3; row++)
        {
            int target = offset + (row * 4);
            int source = row * 3;
            destination[target] = matrix[source];
            destination[target + 1] = matrix[source + 1];
            destination[target + 2] = matrix[source + 2];
            destination[target + 3] = 0f;
        }
    }

    // ------------------------------------------------------------------
    // 瓦片纹理视图
    // ------------------------------------------------------------------

    /// <summary>
    /// 为解码纹理的 Y/UV 平面建立 SRV:优先直接对解码纹理取平面视图;
    /// 驱动拒绝时 GPU→GPU 拷进复用的可采样纹理再取视图。
    /// </summary>
    private bool TryBindTileViews(
        in NativeD3d11Frame frame,
        out IComObject<ID3D11ShaderResourceView> lumaView,
        out IComObject<ID3D11ShaderResourceView> chromaView,
        out string? reason)
    {
        lumaView = null!;
        chromaView = null!;
        reason = null;

        bool nv12 = frame.DxgiFormat == (int)DXGI_FORMAT.DXGI_FORMAT_NV12;
        var lumaFormat = nv12 ? DXGI_FORMAT.DXGI_FORMAT_R8_UNORM : DXGI_FORMAT.DXGI_FORMAT_R16_UNORM;
        var chromaFormat = nv12 ? DXGI_FORMAT.DXGI_FORMAT_R8G8_UNORM : DXGI_FORMAT.DXGI_FORMAT_R16G16_UNORM;

        object textureObject;
        try
        {
            textureObject = Marshal.GetObjectForIUnknown(frame.Texture);
        }
        catch (Exception exception)
        {
            reason = "解码纹理指针无效:" + exception.Message;
            return false;
        }

        try
        {
            var texture = (ID3D11Resource)textureObject;
            if (TryCreatePlaneView(texture, lumaFormat, frame.ArraySlice, 0, out lumaView)
                && TryCreatePlaneView(texture, chromaFormat, frame.ArraySlice, 1, out chromaView))
            {
                return true;
            }

            lumaView?.Dispose();
            chromaView?.Dispose();
            lumaView = null!;
            chromaView = null!;

            var copy = EnsurePlaneCopy(frame.CodedWidth, frame.CodedHeight, frame.DxgiFormat);
            _context!.Object.CopySubresourceRegion(
                copy.Texture.Object, 0, 0, 0, 0,
                texture, (uint)frame.ArraySlice, IntPtr.Zero);

            if (TryCreatePlaneView(copy.Texture.Object, lumaFormat, 0, 0, out lumaView)
                && TryCreatePlaneView(copy.Texture.Object, chromaFormat, 0, 1, out chromaView))
            {
                return true;
            }

            lumaView?.Dispose();
            chromaView?.Dispose();
            lumaView = null!;
            chromaView = null!;
            reason = "无法为解码纹理建立 Y/UV 平面着色资源视图";
            return false;
        }
        catch (Exception exception)
        {
            lumaView?.Dispose();
            chromaView?.Dispose();
            lumaView = null!;
            chromaView = null!;
            reason = "解码纹理视图创建失败:" + exception.GetType().Name + ":" + exception.Message;
            return false;
        }
        finally
        {
            try { Marshal.ReleaseComObject(textureObject); }
            catch (Exception) { }
        }
    }

    /// <summary>按平面与数组切片建立 <c>Texture2DArray</c> SRV(NV12/P010 的 R8/R16 与 R8G8/R16G16 视图)。</summary>
    private unsafe bool TryCreatePlaneView(
        ID3D11Resource resource,
        DXGI_FORMAT format,
        int arraySlice,
        int planeSlice,
        out IComObject<ID3D11ShaderResourceView> view)
    {
        var description = new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2DARRAY,
            Texture2DArray = new Tex2DArrayShaderResourceView
            {
                MostDetailedMip = 0,
                MipLevels = 1,
                FirstArraySlice = (uint)arraySlice,
                ArraySize = 1,
                PlaneSlice = (uint)planeSlice,
            },
        };

        var result = _device!.Object.CreateShaderResourceView(
            resource, (IntPtr)(&description), out var created);
        if (!result.IsSuccess || created is null)
        {
            view = null!;
            return false;
        }

        view = new ComObject<ID3D11ShaderResourceView>(created, true);
        return true;
    }

    // ------------------------------------------------------------------
    // 帧校验与色彩口径
    // ------------------------------------------------------------------

    /// <summary>校验解码帧与容器声明一致:有效尺寸、位深、4:2:0 与 NV12/P010 纹理格式。</summary>
    private static bool ValidateFrame(
        in NativeD3d11Frame frame,
        HeifTile tile,
        int bitDepth,
        out string? reason)
    {
        reason = null;
        if (frame.Texture == IntPtr.Zero)
        {
            reason = "D3D11VA 解码未返回纹理";
            return false;
        }

        if (frame.Width < tile.Width || frame.Height < tile.Height)
        {
            reason = "瓦片 " + tile.Column + "," + tile.Row + " 解码尺寸 " + frame.Width + "x" + frame.Height
                + " 小于声明的 " + tile.Width + "x" + tile.Height;
            return false;
        }

        if (frame.CodedWidth < frame.Width || frame.CodedHeight < frame.Height
            || frame.CodedWidth <= 0 || frame.CodedHeight <= 0)
        {
            reason = "解码纹理尺寸 " + frame.CodedWidth + "x" + frame.CodedHeight + " 与帧尺寸不一致";
            return false;
        }

        if (frame.BitDepth != bitDepth)
        {
            reason = "D3D11VA 解码位深 " + frame.BitDepth + " 与容器声明 " + bitDepth + " 不一致(不做静默截断)";
            return false;
        }

        if (frame.ChromaFormat != 1)
        {
            reason = "D3D11VA 解码色度格式 " + frame.ChromaFormat + " 不是 4:2:0";
            return false;
        }

        var expected = bitDepth == 8 ? DXGI_FORMAT.DXGI_FORMAT_NV12 : DXGI_FORMAT.DXGI_FORMAT_P010;
        if (frame.DxgiFormat != (int)expected)
        {
            reason = "D3D11VA 解码纹理格式 " + frame.DxgiFormat + " 与位深 " + bitDepth + " 不符";
            return false;
        }

        if (frame.ArraySlice < 0)
        {
            reason = "D3D11VA 解码纹理数组切片非法";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 组装最终色彩口径:容器 <c>nclx</c> 优先,缺失时取解码帧 VUI;无 <c>nclx</c> 时在此复核支持面。
    /// ICC 存在时只走编码值出口,但仍拒绝 PQ/HLG 与不支持的矩阵。
    /// </summary>
    private static bool TryBuildColorPlan(
        HeifContainer container,
        in NativeD3d11Frame frame,
        out ColorPlan color,
        out string? reason)
    {
        reason = null;
        color = default;
        bool hasNclx = container.Color.HasNclx;
        bool hasIcc = container.Color.HasIccProfile;
        int matrix = hasNclx ? container.Color.Matrix : frame.Matrix;
        int primaries = hasNclx ? container.Color.Primaries : frame.Primaries;
        int transfer = hasNclx ? container.Color.Transfer : frame.Transfer;
        bool fullRange = hasNclx ? container.Color.FullRange : frame.FullRange != 0;

        if (matrix is not (1 or 2 or 5 or 6 or 9))
        {
            reason = "HEIF 矩阵系数 " + matrix + " 不受支持";
            return false;
        }

        if (hasIcc)
        {
            if (!hasNclx && transfer is 16 or 18)
            {
                reason = "ICC 与 HDR 传输特性(" + transfer + ")同时声明,不做 tone map,回退平台 HEIF 解码";
                return false;
            }
        }
        else if (hasNclx)
        {
            if (primaries is not (1 or 2 or 9 or 12))
            {
                reason = "HEIF 原色 " + primaries + " 不受支持";
                return false;
            }

            if (transfer is not (1 or 2 or 4 or 5 or 6 or 8 or 13 or 14 or 15))
            {
                reason = transfer is 16 or 18
                    ? "HEIF 传输特性 " + transfer + "(PQ/HLG)是 HDR,不做 tone map"
                    : "HEIF 传输特性 " + transfer + " 不受支持";
                return false;
            }
        }
        else
        {
            if (primaries is not (1 or 2 or 9 or 12))
            {
                reason = "码流 VUI 原色 " + primaries + " 不受支持";
                return false;
            }

            if (transfer is not (1 or 2 or 4 or 5 or 6 or 8 or 13 or 14 or 15))
            {
                reason = transfer is 16 or 18
                    ? "码流 VUI 传输特性 " + transfer + "(PQ/HLG)是 HDR,不做 tone map"
                    : "码流 VUI 传输特性 " + transfer + " 不受支持";
                return false;
            }
        }

        color = new ColorPlan(hasIcc, matrix, primaries, transfer, fullRange);
        return true;
    }

    /// <summary>容器色彩描述是否落在整图硬解支持面内(无 nclx 时留给首帧 VUI 复核)。</summary>
    private static bool IsColorSupported(HeifColorInfo color)
    {
        if (color.HasIccProfile)
        {
            if (color.HasNclx && color.Transfer is 16 or 18) return false;
            return !color.HasNclx || color.Matrix is 1 or 2 or 5 or 6 or 9;
        }

        if (!color.HasNclx) return true;
        return color.Primaries is 1 or 2 or 9 or 12
            && color.Transfer is 1 or 2 or 4 or 5 or 6 or 8 or 13 or 14 or 15
            && color.Matrix is 1 or 2 or 5 or 6 or 9;
    }

    /// <summary>ICC 编码值中间图 → 目标展示编码(与 <see cref="FastHeifDecoder"/> 的 ICC 出口同口径)。</summary>
    private static DecodedImage ConvertIcc(
        DecodedImage coded,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        int sourceWidth,
        int sourceHeight,
        int orientation)
        => encoding switch
        {
            PixelEncoding.RgbaF16 => ColorEngine.ToScRgb16(coded, sourceWidth, sourceHeight, orientation),
            PixelEncoding.Rgba8 => ColorEngine.ToDisplayEncoding(
                coded,
                PixelEncoding.Rgba8,
                rgba8ColorSpace == ImageColorSpace.DisplayP3 ? ImageColorSpace.DisplayP3 : ImageColorSpace.Srgb,
                sourceWidth: sourceWidth,
                sourceHeight: sourceHeight,
                orientation: orientation),
            _ => ColorEngine.ToSrgb8(coded),
        };

    /// <summary>原色代码 → 线性源原色到线性 sRGB 的矩阵(与共享转换器同一组常量)。</summary>
    private static float[] MatrixFor(int primaries) => primaries switch
    {
        9 => Bt2020ToSrgb,
        12 => P3ToSrgb,
        _ => IdentityMatrix,
    };

    /// <summary>传输特性代码 → 着色器曲线编号。</summary>
    private static int CurveFor(int transfer) => transfer switch
    {
        1 or 6 or 14 or 15 => CurveBt709,
        2 or 13 => CurveSrgb,
        4 => CurveGamma22,
        5 => CurveGamma28,
        8 => CurveLinear,
        _ => CurveSrgb,
    };

    /// <summary>8 位目标的编码模式(字节序与目标色彩空间)。</summary>
    private static int ModeFor(PixelEncoding encoding, ImageColorSpace rgba8ColorSpace)
        => encoding switch
        {
            PixelEncoding.Bgra32 => ModeBgra8,
            PixelEncoding.Rgba8 => rgba8ColorSpace == ImageColorSpace.DisplayP3 ? ModeRgba8P3 : ModeRgba8Srgb,
            _ => ModeF16,
        };

    private static int ResolveBitDepth(HeifContainer container)
    {
        var pixelInfo = container.PixelInfo;
        if (pixelInfo.BitsPerChannel.Count > 0) return pixelInfo.BitsPerChannel[0];
        return pixelInfo.LumaBits > 0 ? pixelInfo.LumaBits : 8;
    }

    private static string LastError(IntPtr context)
    {
        var pointer = pv_hevc_d3d11_last_error(context);
        var message = pointer == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pointer);
        return string.IsNullOrEmpty(message) ? "无附加信息" : message;
    }

    // ------------------------------------------------------------------
    // 会话池、纹理缓存与内存压力
    // ------------------------------------------------------------------

    /// <summary>取一个同规格空闲会话;没有则新建。会话按最近使用时间淘汰,空闲上限两个。</summary>
    private DecodeSession? RentSession(int tileWidth, int tileHeight, int bitDepth, out string? reason)
    {
        reason = null;
        ReleaseIdleLocked(IdleTimeout, releaseTextures: false);

        var key = new SessionKey(tileWidth, tileHeight, bitDepth);
        for (int index = _idleSessions.Count - 1; index >= 0; index--)
        {
            var session = _idleSessions[index];
            if (!session.Key.Equals(key)) continue;
            _idleSessions.RemoveAt(index);
            Interlocked.Add(ref _idleSessionBytes, -session.EstimatedBytes);
            Interlocked.Add(ref _activeSessionBytes, session.EstimatedBytes);
            return session;
        }

        // 常驻上限按"空闲 + 当前"合计计算:需要新规格时先淘汰最久未用的空闲会话。
        if (_idleSessions.Count >= MaxIdleSessions)
        {
            int oldest = 0;
            for (int index = 1; index < _idleSessions.Count; index++)
            {
                if (_idleSessions[index].LastUsed < _idleSessions[oldest].LastUsed) oldest = index;
            }

            var evicted = _idleSessions[oldest];
            _idleSessions.RemoveAt(oldest);
            Interlocked.Add(ref _idleSessionBytes, -evicted.EstimatedBytes);
            CloseSession(evicted);
        }

        var context = pv_hevc_d3d11_open(_hardwareDevice);
        if (context == IntPtr.Zero)
        {
            reason = "pvhevc 无法创建 D3D11VA 解码会话";
            return null;
        }

        var created = new DecodeSession(key, context);
        Interlocked.Add(ref _activeSessionBytes, created.EstimatedBytes);
        return created;
    }

    /// <summary>归还会话:空闲池未满则常驻,否则关闭。</summary>
    private void ReturnSession(DecodeSession session)
    {
        session.LastUsed = Stopwatch.GetTimestamp();
        Interlocked.Add(ref _activeSessionBytes, -session.EstimatedBytes);

        if (Volatile.Read(ref _disposed) == 0 && _idleSessions.Count < MaxIdleSessions)
        {
            _idleSessions.Add(session);
            Interlocked.Add(ref _idleSessionBytes, session.EstimatedBytes);
            return;
        }

        CloseSession(session);
    }

    /// <summary>释放超过空闲时长的会话;可同时释放复用的画布/中间/回读纹理。</summary>
    private void ReleaseIdleLocked(TimeSpan olderThan, bool releaseTextures)
    {
        for (int index = _idleSessions.Count - 1; index >= 0; index--)
        {
            var session = _idleSessions[index];
            if (olderThan > TimeSpan.Zero
                && Stopwatch.GetElapsedTime(session.LastUsed) <= olderThan) continue;
            _idleSessions.RemoveAt(index);
            Interlocked.Add(ref _idleSessionBytes, -session.EstimatedBytes);
            CloseSession(session);
        }

        if (releaseTextures) ReleaseTexturesLocked();
    }

    private static void CloseSession(DecodeSession session)
    {
        if (session.Context == IntPtr.Zero) return;
        pv_hevc_d3d11_close(session.Context);
        session.Context = IntPtr.Zero;
    }

    /// <summary>释放复用的显存画布、缩放中间图、最终纹理与 staging。</summary>
    private void ReleaseTexturesLocked()
    {
        _canvas?.Dispose();
        _canvas = null;
        _horizontal?.Dispose();
        _horizontal = null;
        _final?.Dispose();
        _final = null;
        _staging?.Dispose();
        _staging = null;
        _planeCopy?.Dispose();
        _planeCopy = null;
        UpdateTextureBytes();
    }

    /// <summary>15 秒空闲定时器:释放过期会话与闲置复用纹理;不阻塞正在解码的线程。</summary>
    private void OnIdleTimer(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!System.Threading.Monitor.TryEnter(_deviceGate)) return;
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            bool idle = Stopwatch.GetElapsedTime(_lastUse) >= IdleTimeout;
            ReleaseIdleLocked(IdleTimeout, releaseTextures: idle);
            if (idle) Interlocked.Exchange(ref _trimRequested, 0);
        }
        finally
        {
            System.Threading.Monitor.Exit(_deviceGate);
        }
    }

    /// <summary>若此前压力修剪因解码占用而未能执行,在设备空闲时补做一次。</summary>
    private void ApplyPendingTrim()
    {
        if (!System.Threading.Monitor.TryEnter(_deviceGate)) return;
        try
        {
            if (Volatile.Read(ref _trimRequested) != 0)
            {
                ReleaseIdleLocked(TimeSpan.Zero, releaseTextures: true);
                Interlocked.Exchange(ref _trimRequested, 0);
            }
        }
        finally
        {
            System.Threading.Monitor.Exit(_deviceGate);
        }
    }

    /// <summary>Caution 及以上立即修剪;设备正忙时只置标志,由解码结束补做,不阻塞探测线程。</summary>
    public void Trim(PressureLevel level)
    {
        if (level < PressureLevel.Caution) return;
        Interlocked.Exchange(ref _trimRequested, 1);
        ApplyPendingTrim();
    }

    private void UpdateTextureBytes()
    {
        long bytes = 0;
        if (_canvas is not null) bytes += _canvas.Bytes;
        if (_horizontal is not null) bytes += _horizontal.Bytes;
        if (_final is not null) bytes += _final.Bytes;
        if (_staging is not null) bytes += _staging.Bytes;
        if (_planeCopy is not null) bytes += _planeCopy.Bytes;
        Volatile.Write(ref _textureBytes, bytes);
    }

    // ------------------------------------------------------------------
    // 纹理创建与回读
    // ------------------------------------------------------------------

    private RenderTexture EnsureRenderTexture(ref RenderTexture? texture, int width, int height, DXGI_FORMAT format)
    {
        if (texture is { } existing
            && existing.Width == width && existing.Height == height && existing.Format == format)
        {
            return existing;
        }

        texture?.Dispose();
        texture = null;
        UpdateTextureBytes();

        var created = CreateRenderTexture(width, height, format);
        texture = created;
        UpdateTextureBytes();
        return created;
    }

    private RenderTexture CreateRenderTexture(int width, int height, DXGI_FORMAT format)
    {
        var device = _device!;
        var texture = CreateTexture(
            width,
            height,
            format,
            (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET),
            D3D11_USAGE.D3D11_USAGE_DEFAULT,
            0);
        try
        {
            var target = device.CreateRenderTargetView(texture, null);
            try
            {
                var view = device.CreateShaderResourceView(texture, null);
                long bytes = (long)width * height * (format == DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT ? 8 : 4);
                return new RenderTexture(texture, target, view, width, height, format, bytes);
            }
            catch
            {
                target.Dispose();
                throw;
            }
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private StagingTexture EnsureStaging(int width, int height, DXGI_FORMAT format)
    {
        if (_staging is { } existing
            && existing.Width == width && existing.Height == height && existing.Format == format)
        {
            return existing;
        }

        _staging?.Dispose();
        _staging = null;
        UpdateTextureBytes();
        var texture = CreateTexture(
            width,
            height,
            format,
            0,
            D3D11_USAGE.D3D11_USAGE_STAGING,
            (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ);
        int bytesPerPixel = format == DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT ? 8 : 4;
        _staging = new StagingTexture(texture, width, height, format, (long)width * height * bytesPerPixel);
        UpdateTextureBytes();
        return _staging;
    }

    private PlaneCopyTexture EnsurePlaneCopy(int width, int height, int dxgiFormat)
    {
        if (_planeCopy is { } existing
            && existing.Width == width && existing.Height == height && existing.DxgiFormat == dxgiFormat)
        {
            return existing;
        }

        _planeCopy?.Dispose();
        _planeCopy = null;
        UpdateTextureBytes();
        var format = dxgiFormat == (int)DXGI_FORMAT.DXGI_FORMAT_NV12
            ? DXGI_FORMAT.DXGI_FORMAT_NV12
            : DXGI_FORMAT.DXGI_FORMAT_P010;
        var texture = CreateTexture(
            width,
            height,
            format,
            (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            D3D11_USAGE.D3D11_USAGE_DEFAULT,
            0);
        long bytes = (long)width * height * 3 / (format == DXGI_FORMAT.DXGI_FORMAT_NV12 ? 2 : 1);
        _planeCopy = new PlaneCopyTexture(texture, width, height, dxgiFormat, bytes);
        UpdateTextureBytes();
        return _planeCopy;
    }

    private IComObject<ID3D11Texture2D> CreateTexture(
        int width,
        int height,
        DXGI_FORMAT format,
        uint bindFlags,
        D3D11_USAGE usage,
        uint cpuAccessFlags)
        => _device!.CreateTexture2D(
            new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = usage,
                BindFlags = bindFlags,
                CPUAccessFlags = cpuAccessFlags,
                MiscFlags = 0,
            },
            (D3D11_SUBRESOURCE_DATA[]?)null);

    /// <summary>单次连续回读最终纹理到托管缓冲(Map 会等到 GPU 完成,仅发生在后台解码线程)。</summary>
    private unsafe void ReadBack(StagingTexture staging, byte[] destination, int stride)
    {
        var mapped = default(D3D11_MAPPED_SUBRESOURCE);
        _context!.Object.Map(
            staging.Texture.Object, 0, D3D11_MAP.D3D11_MAP_READ, 0, (IntPtr)(&mapped)).ThrowOnError();
        try
        {
            fixed (byte* target = destination)
            {
                int copyBytes = Math.Min(stride, (int)mapped.RowPitch);
                for (int row = 0; row < staging.Height; row++)
                {
                    byte* source = (byte*)mapped.pData + ((long)row * mapped.RowPitch);
                    Buffer.MemoryCopy(source, target + ((long)row * stride), stride, copyBytes);
                }
            }
        }
        finally
        {
            _context.Object.Unmap(staging.Texture.Object, 0);
        }
    }

    // ------------------------------------------------------------------
    // 释放
    // ------------------------------------------------------------------

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Volatile.Write(ref _available, 0);
        _idleTimer?.Dispose();
        _idleTimer = null;

        // 与一次性初始化串行:避免在设备/着色器创建途中释放半成品。
        lock (_initializationGate)
        {
            lock (_deviceGate)
            {
                foreach (var session in _idleSessions) CloseSession(session);
                _idleSessions.Clear();
                Interlocked.Exchange(ref _idleSessionBytes, 0);
                Interlocked.Exchange(ref _activeSessionBytes, 0);

                ReleaseTexturesLocked();
                DisposeCore();
            }
        }

        MemoryGovernor.Unregister(this);
    }

    /// <summary>释放着色器、常量缓冲与 D3D11 设备(初始化失败与最终释放共用)。</summary>
    private void DisposeCore()
    {
        _parametersBuffer?.Dispose();
        _parametersBuffer = null;
        _linearSampler?.Dispose();
        _linearSampler = null;
        _encodeShader?.Dispose();
        _encodeShader = null;
        _resampleShader?.Dispose();
        _resampleShader = null;
        _yuvShader?.Dispose();
        _yuvShader = null;
        _vertexShader?.Dispose();
        _vertexShader = null;

        if (_hardwareDevice != IntPtr.Zero)
        {
            pv_hevc_d3d11_device_free(_hardwareDevice);
            _hardwareDevice = IntPtr.Zero;
        }

        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;

        ReleaseTexturesLocked();
    }

    // ------------------------------------------------------------------
    // 原生互操作与内部类型
    // ------------------------------------------------------------------

    /// <summary><c>pv_hevc_d3d11_frame</c> 的托管投影。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeD3d11Frame
    {
        public IntPtr Texture;
        public int ArraySlice;
        public int DxgiFormat;
        public int Width;
        public int Height;
        public int CodedWidth;
        public int CodedHeight;
        public int BitDepth;
        public int ChromaFormat;
        public int FullRange;
        public int Matrix;
        public int Primaries;
        public int Transfer;
    }

    /// <summary>D3D11 <c>TEXTURE2D_ARRAY</c> 着色资源视图(含 NV12/P010 的 PlaneSlice)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Tex2DArrayShaderResourceView
    {
        public uint MostDetailedMip;
        public uint MipLevels;
        public uint FirstArraySlice;
        public uint ArraySize;
        public uint PlaneSlice;
    }

    /// <summary><c>D3D11_SHADER_RESOURCE_VIEW_DESC</c> 的原生布局;DirectN 1.17 的 <c>Texture2DArray</c> 缺 PlaneSlice,故自建。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ShaderResourceViewDescription
    {
        public DXGI_FORMAT Format;
        public D3D_SRV_DIMENSION ViewDimension;
        public Tex2DArrayShaderResourceView Texture2DArray;
    }

    [LibraryImport(LibraryName)]
    private static partial IntPtr pv_hevc_d3d11_device_create(IntPtr device, int bindSrv);

    [LibraryImport(LibraryName)]
    private static partial void pv_hevc_d3d11_device_free(IntPtr hardwareDevice);

    [LibraryImport(LibraryName)]
    private static partial IntPtr pv_hevc_d3d11_open(IntPtr hardwareDevice);

    [LibraryImport(LibraryName)]
    private static unsafe partial int pv_hevc_d3d11_decode(
        IntPtr context,
        byte* annexB,
        int length,
        NativeD3d11Frame* frame);

    [LibraryImport(LibraryName)]
    private static partial void pv_hevc_d3d11_close(IntPtr context);

    [LibraryImport(LibraryName)]
    private static partial IntPtr pv_hevc_d3d11_last_error(IntPtr context);

    [LibraryImport("d3d11.dll")]
    private static unsafe partial int D3D11CreateDevice(
        IntPtr adapter,
        int driverType,
        IntPtr software,
        uint flags,
        uint* featureLevels,
        uint featureLevelCount,
        uint sdkVersion,
        out IntPtr device,
        out uint featureLevel,
        out IntPtr context);

    /// <summary>最终色彩口径:矩阵与范围总是参与还原,ICC 只走编码值出口。</summary>
    private readonly struct ColorPlan(bool hasIcc, int matrix, int primaries, int transfer, bool fullRange)
    {
        public bool HasIcc { get; } = hasIcc;

        public int Matrix { get; } = matrix;

        public int Primaries { get; } = primaries;

        public int Transfer { get; } = transfer;

        public bool FullRange { get; } = fullRange;
    }

    /// <summary>会话池键:瓦片编码尺寸与位深共同决定可复用的 FFmpeg D3D11VA 解码器配置。</summary>
    private readonly struct SessionKey(int width, int height, int bitDepth) : IEquatable<SessionKey>
    {
        public int Width { get; } = width;

        public int Height { get; } = height;

        public int BitDepth { get; } = bitDepth;

        public bool Equals(SessionKey other)
            => Width == other.Width && Height == other.Height && BitDepth == other.BitDepth;

        public override bool Equals(object? obj) => obj is SessionKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Width, Height, BitDepth);
    }

    /// <summary>一个可常驻的 FFmpeg D3D11VA 解码会话。</summary>
    private sealed class DecodeSession(SessionKey key, IntPtr context)
    {
        public SessionKey Key { get; } = key;

        public IntPtr Context { get; set; } = context;

        public long LastUsed { get; set; } = Stopwatch.GetTimestamp();

        public long EstimatedBytes
        {
            get
            {
                long bytesPerSample = Key.BitDepth > 8 ? 2 : 1;
                long width = (Key.Width + 15) / 16 * 16;
                long height = (Key.Height + 15) / 16 * 16;
                // 解码帧 + 解码器表面池保留的若干份;保守估算,不含 DPB 的精确数量。
                return width * height * bytesPerSample * 3 / 2 * 3 + (2L << 20);
            }
        }
    }

    /// <summary>可渲染且可采样的复用纹理(画布 / 缩放中间图 / 最终图)。</summary>
    private sealed class RenderTexture(
        IComObject<ID3D11Texture2D> texture,
        IComObject<ID3D11RenderTargetView> target,
        IComObject<ID3D11ShaderResourceView> view,
        int width,
        int height,
        DXGI_FORMAT format,
        long bytes) : IDisposable
    {
        public IComObject<ID3D11Texture2D> Texture { get; } = texture;

        public IComObject<ID3D11RenderTargetView> Target { get; } = target;

        public IComObject<ID3D11ShaderResourceView> View { get; } = view;

        public int Width { get; } = width;

        public int Height { get; } = height;

        public DXGI_FORMAT Format { get; } = format;

        public long Bytes { get; } = bytes;

        public void Dispose()
        {
            View.Dispose();
            Target.Dispose();
            Texture.Dispose();
        }
    }

    /// <summary>CPU 可读的最终尺寸回读纹理。</summary>
    private sealed class StagingTexture(
        IComObject<ID3D11Texture2D> texture,
        int width,
        int height,
        DXGI_FORMAT format,
        long bytes) : IDisposable
    {
        public IComObject<ID3D11Texture2D> Texture { get; } = texture;

        public int Width { get; } = width;

        public int Height { get; } = height;

        public DXGI_FORMAT Format { get; } = format;

        public long Bytes { get; } = bytes;

        public void Dispose() => Texture.Dispose();
    }

    /// <summary>驱动拒绝直接采样解码纹理时的复用 GPU 拷贝纹理。</summary>
    private sealed class PlaneCopyTexture(
        IComObject<ID3D11Texture2D> texture,
        int width,
        int height,
        int dxgiFormat,
        long bytes) : IDisposable
    {
        public IComObject<ID3D11Texture2D> Texture { get; } = texture;

        public int Width { get; } = width;

        public int Height { get; } = height;

        public int DxgiFormat { get; } = dxgiFormat;

        public long Bytes { get; } = bytes;

        public void Dispose() => Texture.Dispose();
    }
}
