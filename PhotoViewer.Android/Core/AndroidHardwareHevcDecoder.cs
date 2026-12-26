using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Android.Media;
using Java.Nio;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Memory;

namespace PhotoViewer.Android.Core;

/// <summary>
/// Android SoC VPU 上的 HEVC 4:2:0 瓦片解码池：把容器解析出的单瓦片 Annex-B 码流送进
/// <see cref="MediaCodec"/>，把硬件输出的 YUV 平面拷进一块池化托管缓冲，交共享解码链完成色彩转换。
/// </summary>
/// <remarks>
/// 只作加速层：4:2:2/4:4:4、位深不受支持、尺寸超出硬件声明、任一驱动异常或超时都返回 false，
/// 由 <see cref="FastHeifDecoder"/> 无感回落到 CPU；容器色彩（含 ICC 与缺失 nclx）统一交给共享解码链解释。
/// 输出格式逐帧核对（8 位只认 <c>YUV_420_888</c>，10 位只认 <c>YCBCR_P010</c>），绝不按请求位深硬解释像素。
/// 硬件会话语义：同时最多两路解码；按 <c>(codecName, codedW, codedH, bitDepth, csdHash)</c> 常驻最多两个空闲实例，
/// 15 秒未用或内存压力达到 Caution 起释放。
/// </remarks>
internal sealed class AndroidHardwareHevcDecoder : IHeifHardwareTileDecoder, IMemoryClient, IDisposable
{
    private static readonly ILogger Logger = AppLog.For(typeof(AndroidHardwareHevcDecoder));

    private const string MimeType = "video/hevc";

    /// <summary>单张图像的解码总超时：个别厂商驱动会在坏码流上永久阻塞。</summary>
    private static readonly TimeSpan DecodeTimeout = TimeSpan.FromSeconds(4);

    /// <summary>空闲硬件会话的常驻时长。</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);

    /// <summary>空闲会话池上限（同时解码最多两路）。</summary>
    private const int MaxIdleSessions = 2;

    /// <summary>API 28 及以下的软件解码器名称前缀（API 29+ 改由系统声明的硬件标志判定）。</summary>
    private static readonly string[] SoftwareDecoderPrefixes =
    [
        "c2.android.",
        "c2.google.",
        "omx.google.",
        "omx.ffmpeg.",
    ];

    private readonly object _probeGate = new();
    private readonly object _sessionsGate = new();
    private readonly List<HardwareSession> _idleSessions = new(MaxIdleSessions);
    private readonly SemaphoreSlim _concurrency = new(2, 2);
    private ProbeResult? _probe;
    private bool _disposed;

    /// <summary>登记进统一内存管家；硬件会话随压力释放。</summary>
    public AndroidHardwareHevcDecoder()
    {
        MemoryGovernor.Register(this);
    }

    /// <inheritdoc/>
    public string Name => "android-hevc-vpu";

    /// <inheritdoc/>
    public long FootprintBytes
    {
        get
        {
            lock (_sessionsGate)
            {
                long bytes = 0;
                foreach (var session in _idleSessions) bytes += session.EstimatedBytes;
                return bytes;
            }
        }
    }

    /// <summary>
    /// 压力修剪：Caution 起释放全部空闲硬件实例；在解码中的会话由解码流程自然结束，不打断。
    /// </summary>
    /// <param name="level">当前压力级别（至少为 Caution）。</param>
    public void Trim(PressureLevel level)
    {
        if (level >= PressureLevel.Caution) ReleaseIdleSessions(TimeSpan.Zero);
    }

    /// <summary>
    /// 设备与容器是否都满足硬件解码条件。无硬件 HEVC 解码器时零开销返回 false，直接走 pvhevc。
    /// </summary>
    /// <param name="container">已解析的 HEIF 容器。</param>
    /// <returns>可交给 <see cref="TryDecodeTiles"/> 时为 true。</returns>
    public bool CanDecode(HeifContainer container)
    {
        try
        {
            var probe = EnsureProbed();
            if (probe.Candidates.Length == 0) return false;
            if (container.Tiles.Count == 0) return false;
            // 4:2:2（索尼 .hif 等）与单色不在此通道；硬件只接手机/相机常见的 4:2:0。
            if (container.ChromaFormat != 1) return false;
            int bitDepth = ResolveBitDepth(container);
            if (bitDepth is not (8 or 10)) return false;
            int tileWidth = container.Tiles[0].Width;
            int tileHeight = container.Tiles[0].Height;
            if (tileWidth <= 0 || tileHeight <= 0) return false;
            foreach (var tile in container.Tiles)
            {
                if (tile.Width != tileWidth || tile.Height != tileHeight) return false;
            }
            return FindCandidate(probe, bitDepth, tileWidth, tileHeight) != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 解出全部瓦片的 YUV 平面。成功后 <paramref name="lease"/> 持有池化 staging 缓冲与固定句柄，
    /// 调用方完成色彩转换后必须释放；失败时不留任何租约或硬件会话。
    /// </summary>
    /// <param name="container">已解析的 HEIF 容器。</param>
    /// <param name="tiles">按 <see cref="HeifContainer.Tiles"/> 顺序的 YUV 瓦片。</param>
    /// <param name="frameInfo">帧级色彩与位深描述。</param>
    /// <param name="lease">staging 缓冲租约；失败为 null。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <param name="reason">失败原因（诊断用）。</param>
    /// <returns>成功为 true。</returns>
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
        reason = null;

        if (!CanDecode(container))
        {
            reason = "设备或容器不满足硬件 HEVC 解码条件";
            return false;
        }

        int tileWidth = container.Tiles[0].Width;
        int tileHeight = container.Tiles[0].Height;
        int bitDepth = ResolveBitDepth(container);
        int codedWidth = AlignUp(tileWidth, 16);
        int codedHeight = AlignUp(tileHeight, 16);
        var probe = EnsureProbed();
        var candidate = FindCandidate(probe, bitDepth, tileWidth, tileHeight)!;
        string codecName = candidate.Name;
        int colorFormat = candidate.ColorFormatFor(bitDepth);

        if (!TryBuildPayloads(container, out byte[] csd, out byte[][] payloads, out reason)) return false;
        long csdHash = HashBytes(csd);
        var key = new SessionKey(codecName, codedWidth, codedHeight, bitDepth, csdHash);
        int maxPayload = 0;
        foreach (var payload in payloads) maxPayload = Math.Max(maxPayload, payload.Length);

        bool entered = false;
        HardwareSession? session = null;
        bool reusable = false;
        byte[]? staging = null;
        GCHandle pin = default;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _concurrency.Wait(cancellationToken);
            entered = true;

            // staging 先按能容纳 planar 与 semi-planar 两种布局的最大字节数分配，再交给流水线写入。
            int perTileBytes = StagingBytesPerTile(tileWidth, tileHeight, bitDepth);
            staging = ImageBufferPool.Rent(checked(perTileBytes * payloads.Length));

            session = RentSession(key, colorFormat, maxPayload, csd);
            if (session == null)
            {
                reason = "无法创建硬件 HEVC 解码会话";
                return false;
            }

            if (!TryDecodePipeline(session, staging, tileWidth, tileHeight, payloads, bitDepth,
                    cancellationToken, out bool semiPlanar, out reason)) return false;
            reusable = true;

            var layout = TileLayoutFor(tileWidth, tileHeight, bitDepth, semiPlanar);
            pin = GCHandle.Alloc(staging, GCHandleType.Pinned);
            IntPtr baseAddress = pin.AddrOfPinnedObject();
            var result = new YuvTile[payloads.Length];
            for (int index = 0; index < payloads.Length; index++)
            {
                var containerTile = container.Tiles[index];
                int tileOffset = index * perTileBytes;
                result[index] = new YuvTile
                {
                    Y = IntPtr.Add(baseAddress, tileOffset),
                    Cb = IntPtr.Add(baseAddress, tileOffset + layout.ChromaBOffset),
                    Cr = IntPtr.Add(baseAddress, tileOffset + layout.ChromaCOffset),
                    StrideY = layout.YStride,
                    StrideCb = layout.ChromaStride,
                    StrideCr = layout.ChromaStride,
                    ChromaPixelStride = layout.ChromaPixelStride,
                    SampleShift = layout.SampleShift,
                    Column = containerTile.PixelX,
                    Row = containerTile.PixelY,
                    Width = containerTile.Width,
                    Height = containerTile.Height,
                };
            }

            bool hasNclx = container.Color.HasNclx;
            tiles = result;
            frameInfo = new HeifHardwareFrameInfo
            {
                Width = container.Width,
                Height = container.Height,
                BitDepth = bitDepth,
                ChromaFormat = container.ChromaFormat,
                // 无 nclx 时保持未指定码点，由共享转换链沿用默认口径；ICC 优先由 Encode 处理。
                FullRange = hasNclx && container.Color.FullRange,
                Matrix = hasNclx ? container.Color.Matrix : 0,
                Primaries = hasNclx ? container.Color.Primaries : 0,
                Transfer = hasNclx ? container.Color.Transfer : 0,
            };
            lease = new StagingLease(pin, staging);
            pin = default;
            staging = null;
            return true;
        }
        catch (OperationCanceledException)
        {
            reason = "硬件 HEVC 解码已取消";
            throw;
        }
        catch (Exception exception)
        {
            reason = "硬件 HEVC 解码失败：" + exception.GetType().Name + "：" + exception.Message;
            return false;
        }
        finally
        {
            if (staging != null)
            {
                if (pin.IsAllocated) pin.Free();
                ImageBufferPool.Return(staging);
            }
            if (session != null)
            {
                if (reusable) ReturnSession(session);
                else DisposeSession(session);
            }
            if (entered) _concurrency.Release();
        }
    }

    /// <summary>输出一行探测结论（启动诊断用）：是否找到硬件解码器与 8/10 位支持情况。</summary>
    internal string DescribeSupport()
    {
        var probe = EnsureProbed();
        if (probe.Candidates.Length == 0) return "不可用（未探测到硬件 HEVC 解码器）";
        bool eight = false, ten = false;
        foreach (var candidate in probe.Candidates)
        {
            eight |= candidate.Supports8Bit;
            ten |= candidate.Supports10Bit;
        }
        return $"ok({probe.Candidates.Length} 个候选，首选项 {probe.Candidates[0].Name}，8bit={eight} 10bit={ten})";
    }

    /// <summary>释放全部空闲会话；<see cref="Trim"/> 与 <see cref="Dispose"/> 共用。</summary>
    private void ReleaseIdleSessions(TimeSpan olderThan)
    {
        List<HardwareSession>? release = null;
        long now = Stopwatch.GetTimestamp();
        lock (_sessionsGate)
        {
            for (int index = _idleSessions.Count - 1; index >= 0; index--)
            {
                var session = _idleSessions[index];
                if (olderThan > TimeSpan.Zero && Stopwatch.GetElapsedTime(session.LastUsed) <= olderThan) continue;
                _idleSessions.RemoveAt(index);
                (release ??= new List<HardwareSession>()).Add(session);
            }
        }
        if (release == null) return;
        foreach (var session in release) DisposeSession(session);
    }

    /// <summary>取一个同规格的空闲会话；没有则按探测到的硬件名称新建并配置。失败返回 null。</summary>
    private HardwareSession? RentSession(SessionKey key, int colorFormat, int maxPayload, byte[] csd)
    {
        ReleaseIdleSessions(IdleTimeout);
        lock (_sessionsGate)
        {
            for (int index = _idleSessions.Count - 1; index >= 0; index--)
            {
                if (!_idleSessions[index].Key.Equals(key)) continue;
                var reusable = _idleSessions[index];
                _idleSessions.RemoveAt(index);
                return reusable;
            }
        }

        MediaCodec? codec = null;
        try
        {
            var format = MediaFormat.CreateVideoFormat(MimeType, key.Width, key.Height);
            format.SetInteger(MediaFormat.KeyMaxInputSize, Math.Max(maxPayload, 64 * 1024));
            format.SetInteger(MediaFormat.KeyColorFormat, colorFormat);
            var csdBuffer = ByteBuffer.Wrap(csd) ?? throw new InvalidOperationException("csd 缓冲创建失败");
            format.SetByteBuffer("csd-0", csdBuffer);
            // 按探测名实例化，绝不落到系统可能存在的软件 HEVC 解码器。
            codec = MediaCodec.CreateByCodecName(key.CodecName)
                ?? throw new InvalidOperationException("CreateByCodecName 返回空");
            codec.Configure(format, null, null, MediaCodecConfigFlags.None);
            codec.Start();
            return new HardwareSession(key, codec);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] HEVC 硬件会话创建失败 (codec={Codec}, hr={HResult})",
                key.CodecName, exception.HResult);
            if (codec != null) DisposeCodec(codec);
            return null;
        }
    }

    /// <summary>把空闲会话放回池（最多两个）；超出上限或已释放时直接关闭。</summary>
    private void ReturnSession(HardwareSession session)
    {
        session.LastUsed = Stopwatch.GetTimestamp();
        bool flushed = false;
        try
        {
            session.Codec.Flush();
            flushed = true;
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] HEVC 硬件会话 Flush 失败 (hr={HResult})", exception.HResult);
        }
        if (!flushed)
        {
            DisposeSession(session);
            return;
        }

        bool keep = false;
        lock (_sessionsGate)
        {
            if (!_disposed && _idleSessions.Count < MaxIdleSessions)
            {
                _idleSessions.Add(session);
                keep = true;
            }
        }
        if (!keep) DisposeSession(session);
    }

    /// <summary>关闭一个硬件会话（Stop/Release/Dispose，失败也不抛出）。</summary>
    private static void DisposeSession(HardwareSession? session)
    {
        if (session == null) return;
        DisposeCodec(session.Codec);
        session.Codec = null!;
    }

    private static void DisposeCodec(MediaCodec codec)
    {
        try { codec.Stop(); }
        catch (Exception) { }
        try { codec.Release(); }
        catch (Exception) { }
        try { codec.Dispose(); }
        catch (Exception) { }
    }

    /// <summary>
    /// 流水线式复用同一个硬件实例：交替喂入各瓦片与取出解码帧，按 presentationTime 精确回填槽位。
    /// 任何输出格式不符、顺序异常或超时都会中止本次解码，由调用方回退 CPU。
    /// </summary>
    private bool TryDecodePipeline(HardwareSession session, byte[] staging, int tileWidth, int tileHeight,
        byte[][] payloads, int bitDepth, CancellationToken cancellationToken,
        out bool semiPlanar, out string? reason)
    {
        reason = null;
        semiPlanar = false;
        bool layoutKnown = false;
        int count = payloads.Length;
        var seen = new bool[count];
        var bufferInfo = new MediaCodec.BufferInfo();
        long deadline = Stopwatch.GetTimestamp();
        int nextInput = 0;
        int outputs = 0;
        try
        {
            while (outputs < count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(deadline) > DecodeTimeout)
                {
                    reason = "硬件解码超时";
                    return false;
                }

                if (nextInput < count)
                {
                    int inputIndex = session.Codec.DequeueInputBuffer(0);
                    if (inputIndex >= 0)
                    {
                        var payload = payloads[nextInput];
                        var input = session.Codec.GetInputBuffer(inputIndex);
                        if (input == null || input.Capacity() < payload.Length)
                        {
                            reason = "硬件解码输入缓冲不足";
                            return false;
                        }
                        input.Clear();
                        input.Put(payload, 0, payload.Length);
                        var flags = nextInput == count - 1
                            ? MediaCodecBufferFlags.EndOfStream
                            : MediaCodecBufferFlags.None;
                        session.Codec.QueueInputBuffer(inputIndex, 0, payload.Length, nextInput * 1000L, flags);
                        nextInput++;
                        continue;
                    }
                }

                int outputIndex = session.Codec.DequeueOutputBuffer(bufferInfo, 10_000);
                if (outputIndex >= 0)
                {
                    Image? image = null;
                    try
                    {
                        if ((bufferInfo.Flags & MediaCodecBufferFlags.CodecConfig) == 0 && bufferInfo.Size > 0)
                        {
                            int tileIndex = (int)(bufferInfo.PresentationTimeUs / 1000L);
                            if (tileIndex < 0 || tileIndex >= count || seen[tileIndex])
                            {
                                reason = $"硬件解码输出顺序异常：pts={bufferInfo.PresentationTimeUs}";
                                return false;
                            }
                            image = session.Codec.GetOutputImage(outputIndex);
                            if (image == null)
                            {
                                reason = "硬件解码输出图像为空";
                                return false;
                            }
                            if (!TryCopyImage(image, staging, tileIndex, tileWidth, tileHeight, bitDepth,
                                    ref layoutKnown, ref semiPlanar, out reason)) return false;
                            seen[tileIndex] = true;
                            outputs++;
                        }
                    }
                    finally
                    {
                        image?.Close();
                        image?.Dispose();
                        // 跳过的配置/空帧也要归还输出缓冲，避免 VPU 输出队列被占满。
                        session.Codec.ReleaseOutputBuffer(outputIndex, false);
                    }
                    if ((bufferInfo.Flags & MediaCodecBufferFlags.EndOfStream) != 0 && outputs < count)
                    {
                        reason = $"硬件解码提前结束：已输出 {outputs}/{count} 块瓦片";
                        return false;
                    }
                    continue;
                }

                if (outputIndex == (int)MediaCodecInfoState.OutputFormatChanged
                    || outputIndex == (int)MediaCodecInfoState.OutputBuffersChanged
                    || outputIndex == (int)MediaCodecInfoState.TryAgainLater)
                {
                    Thread.Sleep(0);
                    continue;
                }

                reason = $"硬件解码返回未知状态 {outputIndex}";
                return false;
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            reason = "硬件解码异常：" + exception.GetType().Name + "：" + exception.Message;
            return false;
        }
    }

    /// <summary>
    /// 把一帧硬件输出拷进 staging 的对应瓦片槽。只接受声明的像素格式；
    /// 平面布局（planar / semi-planar）由首帧确定，后续帧必须一致。
    /// </summary>
    private static bool TryCopyImage(Image image, byte[] staging, int tileIndex, int tileWidth, int tileHeight,
        int bitDepth, ref bool layoutKnown, ref bool semiPlanar, out string? reason)
    {
        reason = null;
        int bytesPerSample = bitDepth > 8 ? 2 : 1;
        // 8 位只接受 YUV_420_888；10 位只接受 P010（绝不把 10 位静默截断成 8 位）。
        if (bitDepth > 8)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(33)
                || image.Format != global::Android.Graphics.ImageFormatType.YcbcrP010)
            {
                reason = $"硬件解码输出格式 {image.Format} 与位深 {bitDepth} 不符";
                return false;
            }
        }
        else if (image.Format != global::Android.Graphics.ImageFormatType.Yuv420888)
        {
            reason = $"硬件解码输出格式 {image.Format} 与位深 {bitDepth} 不符";
            return false;
        }

        var crop = image.CropRect;
        // 用容器声明的有效宽高裁剪，而不是 16 对齐后的编码宽高。
        if (crop == null || crop.Width() < tileWidth || crop.Height() < tileHeight
            || (crop.Left & 1) != 0 || (crop.Top & 1) != 0)
        {
            reason = $"硬件解码裁剪区域 {crop} 与瓦片 {tileWidth}x{tileHeight} 不匹配";
            return false;
        }

        var planes = image.GetPlanes();
        if (planes == null || planes.Length < 3) { reason = "硬件解码输出缺少 YUV 平面"; return false; }
        var yPlane = planes[0];
        var cbPlane = planes[1];
        var crPlane = planes[2];
        if (yPlane.PixelStride != bytesPerSample)
        {
            reason = $"亮度平面像素步长 {yPlane.PixelStride} 与位深不符";
            return false;
        }
        int chromaPixelStride = cbPlane.PixelStride;
        bool frameSemiPlanar;
        if (chromaPixelStride == bytesPerSample) frameSemiPlanar = false;
        else if (chromaPixelStride == 2 * bytesPerSample) frameSemiPlanar = true;
        else
        {
            reason = $"色度平面像素步长 {chromaPixelStride} 无法识别";
            return false;
        }
        if (crPlane.PixelStride != chromaPixelStride || crPlane.RowStride != cbPlane.RowStride)
        {
            reason = "Cb/Cr 平面布局不一致";
            return false;
        }
        if (!layoutKnown)
        {
            layoutKnown = true;
            semiPlanar = frameSemiPlanar;
        }
        else if (semiPlanar != frameSemiPlanar)
        {
            reason = "色度平面布局在瓦片之间发生变化";
            return false;
        }

        var layout = TileLayoutFor(tileWidth, tileHeight, bitDepth, semiPlanar);
        int tileOffset = checked(tileIndex * layout.PerTileBytes);
        var yBuffer = yPlane.Buffer;
        var cbBuffer = cbPlane.Buffer;
        var crBuffer = crPlane.Buffer;
        if (yBuffer == null || cbBuffer == null || crBuffer == null)
        {
            reason = "硬件解码输出缺少有效平面缓冲";
            return false;
        }

        for (int y = 0; y < tileHeight; y++)
        {
            int source = (crop.Top + y) * yPlane.RowStride + crop.Left * yPlane.PixelStride;
            if (!TryCopyRow(yBuffer, source, staging, tileOffset + y * layout.YStride, layout.YStride,
                    "亮度", out reason)) return false;
        }

        int chromaTop = crop.Top / 2;
        int chromaLeft = crop.Left / 2;
        if (semiPlanar)
        {
            int rowBytes = (layout.ChromaWidth - 1) * chromaPixelStride + bytesPerSample;
            var rowCb = new byte[rowBytes];
            var rowCr = new byte[rowBytes];
            for (int y = 0; y < layout.ChromaHeight; y++)
            {
                int source = (chromaTop + y) * cbPlane.RowStride + chromaLeft * chromaPixelStride;
                if (!TryCopyRow(cbBuffer, source, rowCb, 0, rowBytes, "Cb", out reason)) return false;
                if (!TryCopyRow(crBuffer, source, rowCr, 0, rowBytes, "Cr", out reason)) return false;
                int destination = tileOffset + layout.ChromaBOffset + y * layout.ChromaStride;
                for (int x = 0; x < layout.ChromaWidth; x++)
                {
                    int from = x * chromaPixelStride;
                    int to = destination + x * 2 * bytesPerSample;
                    for (int b = 0; b < bytesPerSample; b++) staging[to + b] = rowCb[from + b];
                    for (int b = 0; b < bytesPerSample; b++) staging[to + bytesPerSample + b] = rowCr[from + b];
                }
            }
        }
        else
        {
            int rowBytes = layout.ChromaWidth * bytesPerSample;
            for (int y = 0; y < layout.ChromaHeight; y++)
            {
                int source = (chromaTop + y) * cbPlane.RowStride + chromaLeft * chromaPixelStride;
                if (!TryCopyRow(cbBuffer, source, staging,
                        tileOffset + layout.ChromaBOffset + y * layout.ChromaStride, rowBytes, "Cb", out reason))
                    return false;
                if (!TryCopyRow(crBuffer, source, staging,
                        tileOffset + layout.ChromaCOffset + y * layout.ChromaStride, rowBytes, "Cr", out reason))
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 从平面缓冲拷一行到 staging。绝对下标读取在全部 Android 版本可用；
    /// 先按 limit 校验，避免 <c>BufferUnderflowException</c>。
    /// </summary>
    private static bool TryCopyRow(ByteBuffer source, int sourceIndex, byte[] destination, int destinationIndex,
        int count, string plane, out string? reason)
    {
        if (sourceIndex < 0 || count < 0 || sourceIndex > source.Limit() - count)
        {
            reason = $"{plane} 平面读取越界：offset={sourceIndex} count={count} limit={source.Limit()}";
            return false;
        }
        source.Position(sourceIndex);
        source.Get(destination, destinationIndex, count);
        reason = null;
        return true;
    }

    /// <summary>单块瓦片在 staging 中占用的最大字节数（半平面交错与平面分离相同）。</summary>
    private static int StagingBytesPerTile(int tileWidth, int tileHeight, int bitDepth)
    {
        int bytesPerSample = bitDepth > 8 ? 2 : 1;
        int chromaWidth = (tileWidth + 1) / 2;
        int chromaHeight = (tileHeight + 1) / 2;
        int yBytes = tileWidth * bytesPerSample * tileHeight;
        return yBytes + chromaWidth * 2 * bytesPerSample * chromaHeight;
    }

    /// <summary>按瓦片有效宽高、位深与实际平面类型推导瓦片槽内的平面布局。</summary>
    private static TileLayout TileLayoutFor(int tileWidth, int tileHeight, int bitDepth, bool semiPlanar)
    {
        int bytesPerSample = bitDepth > 8 ? 2 : 1;
        int chromaWidth = (tileWidth + 1) / 2;
        int chromaHeight = (tileHeight + 1) / 2;
        int yStride = tileWidth * bytesPerSample;
        int yBytes = yStride * tileHeight;
        int chromaStride = semiPlanar ? chromaWidth * 2 * bytesPerSample : chromaWidth * bytesPerSample;
        int chromaCOffset = semiPlanar
            ? yBytes + bytesPerSample
            : yBytes + chromaStride * chromaHeight;
        return new TileLayout
        {
            YStride = yStride,
            ChromaWidth = chromaWidth,
            ChromaHeight = chromaHeight,
            ChromaStride = chromaStride,
            ChromaPixelStride = semiPlanar ? 2 : 1,
            ChromaBOffset = yBytes,
            ChromaCOffset = chromaCOffset,
            PerTileBytes = StagingBytesPerTile(tileWidth, tileHeight, bitDepth),
            SampleShift = bitDepth > 8 ? 6 : 0,
        };
    }

    /// <summary>拆分 Annex-B：汇总 VPS/SPS/PPS 为 csd-0，并取出每块瓦片的 VCL 负载。</summary>
    private static bool TryBuildPayloads(HeifContainer container, out byte[] csd, out byte[][] payloads,
        out string? reason)
    {
        csd = Array.Empty<byte>();
        payloads = Array.Empty<byte[]>();
        reason = null;
        var firstNals = ParseAnnexB(container.Tiles[0].AnnexB);
        var csdParts = new List<(int Start, int Length)>(3);
        foreach (var nal in firstNals)
        {
            if (nal.Type is 32 or 33 or 34) csdParts.Add((nal.Start, nal.Length));
        }
        if (csdParts.Count < 3)
        {
            reason = "HEVC 码流缺少 VPS/SPS/PPS";
            return false;
        }
        int csdLength = 0;
        foreach (var part in csdParts) csdLength += part.Length;
        csd = new byte[csdLength];
        int csdOffset = 0;
        foreach (var part in csdParts)
        {
            System.Buffer.BlockCopy(container.Tiles[0].AnnexB, part.Start, csd, csdOffset, part.Length);
            csdOffset += part.Length;
        }

        var result = new byte[container.Tiles.Count][];
        for (int index = 0; index < result.Length; index++)
        {
            var nals = ParseAnnexB(container.Tiles[index].AnnexB);
            var vcl = new List<(int Start, int Length)>(nals.Count);
            int length = 0;
            foreach (var nal in nals)
            {
                if (!IsVcl(nal.Type)) continue;
                vcl.Add((nal.Start, nal.Length));
                length += nal.Length;
            }
            if (length == 0)
            {
                reason = $"瓦片 {index} 未拆出有效 VCL";
                return false;
            }
            var payload = new byte[length];
            int offset = 0;
            foreach (var part in vcl)
            {
                System.Buffer.BlockCopy(container.Tiles[index].AnnexB, part.Start, payload, offset, part.Length);
                offset += part.Length;
            }
            result[index] = payload;
        }
        payloads = result;
        return true;
    }

    /// <summary>HEVC NAL 类型是否为 VCL（图像数据）。</summary>
    private static bool IsVcl(int type) => type <= 9 || type is >= 16 and <= 21;

    /// <summary>解析 Annex-B 起始码并列出各 NAL 单元（含起始码的完整切片）。</summary>
    private static List<NalUnit> ParseAnnexB(byte[] data)
    {
        var result = new List<NalUnit>();
        if (data == null || data.Length < 4) return result;
        int search = 0;
        int start = -1, prefix = 0;
        while (TryFindStartCode(data, search, out int index, out int length))
        {
            if (start >= 0)
            {
                int nalStart = start + prefix;
                if (nalStart < index)
                    result.Add(new NalUnit(start, index - start, (data[nalStart] >> 1) & 0x3F));
            }
            start = index;
            prefix = length;
            search = index + length;
        }
        if (start >= 0)
        {
            int nalStart = start + prefix;
            if (nalStart < data.Length)
                result.Add(new NalUnit(start, data.Length - start, (data[nalStart] >> 1) & 0x3F));
        }
        return result;
    }

    private static bool TryFindStartCode(byte[] data, int from, out int index, out int length)
    {
        for (int i = from; i + 3 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            if (data[i + 2] == 1)
            {
                index = i;
                length = 3;
                return true;
            }
            if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1)
            {
                index = i;
                length = 4;
                return true;
            }
        }
        index = -1;
        length = 0;
        return false;
    }

    /// <summary>容器声明的位深（优先 pixi，回落 hvcC）。</summary>
    private static int ResolveBitDepth(HeifContainer container)
    {
        var pixelInfo = container.PixelInfo;
        if (pixelInfo.BitsPerChannel.Count > 0) return pixelInfo.BitsPerChannel[0];
        return pixelInfo.LumaBits > 0 ? pixelInfo.LumaBits : 8;
    }

    private static int AlignUp(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    private static long HashBytes(byte[] data)
    {
        ulong hash = 14695981039346656037UL;
        foreach (byte value in data)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
        return unchecked((long)hash);
    }

    private ProbeResult EnsureProbed()
    {
        var probe = Volatile.Read(ref _probe);
        if (probe != null) return probe;
        lock (_probeGate)
        {
            probe = _probe;
            if (probe != null) return probe;
            probe = Probe();
            Volatile.Write(ref _probe, probe);
            return probe;
        }
    }

    /// <summary>
    /// 枚举 <c>video/hevc</c> 解码器并筛出真正的硬件实现。API 29+ 直接读系统声明的硬件标志；
    /// 旧版本按名称排除 Google/ffmpeg 等软件解码器。
    /// </summary>
    private static ProbeResult Probe()
    {
        var candidates = new List<CodecCandidate>();
        try
        {
            using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
            var infos = list.GetCodecInfos();
            if (infos == null) return new ProbeResult(Array.Empty<CodecCandidate>());
            foreach (var info in infos)
            {
                try
                {
                    if (info == null || info.IsEncoder) continue;
                    string name = info.Name ?? string.Empty;
                    if (name.Length == 0) continue;
                    if (!SupportsMimeType(info)) continue;
                    if (!IsHardwareCodec(info)) continue;
                    var capabilities = info.GetCapabilitiesForType(MimeType);
                    if (capabilities == null) continue;
                    bool eight = ContainsColorFormat(capabilities.ColorFormats,
                        (int)MediaCodecCapabilities.Formatyuv420flexible);
                    bool ten = OperatingSystem.IsAndroidVersionAtLeast(33)
                        && ContainsColorFormat(capabilities.ColorFormats,
                            (int)MediaCodecCapabilities.Formatyuvp010)
                        && ContainsMain10(capabilities.ProfileLevels);
                    if (!eight && !ten) continue;
                    candidates.Add(new CodecCandidate(name, eight, ten, capabilities.VideoCapabilities));
                }
                catch (Exception exception)
                {
                    Logger.LogWarning(exception, "[Native] HEVC 解码器能力读取失败 (codec={Codec}, hr={HResult})",
                        info?.Name, exception.HResult);
                }
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "[Native] HEVC 硬件解码器枚举失败 (hr={HResult})", exception.HResult);
        }

        // 同时支持 8/10 位者优先，其余保持枚举顺序。
        candidates.Sort((left, right) =>
        {
            int scoreLeft = (left.Supports8Bit ? 1 : 0) + (left.Supports10Bit ? 2 : 0);
            int scoreRight = (right.Supports8Bit ? 1 : 0) + (right.Supports10Bit ? 2 : 0);
            return scoreRight.CompareTo(scoreLeft);
        });
        return new ProbeResult(candidates.ToArray());
    }

    private static bool SupportsMimeType(MediaCodecInfo info)
    {
        var types = info.GetSupportedTypes();
        if (types == null) return false;
        foreach (var type in types)
        {
            if (string.Equals(type, MimeType, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsHardwareCodec(MediaCodecInfo info)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            return info.IsHardwareAccelerated && !info.IsSoftwareOnly;
        string name = (info.Name ?? string.Empty).ToLowerInvariant();
        foreach (var prefix in SoftwareDecoderPrefixes)
        {
            if (name.Contains(prefix, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool ContainsColorFormat(IList<int>? formats, int format)
    {
        if (formats == null) return false;
        foreach (int candidate in formats)
        {
            if (candidate == format) return true;
        }
        return false;
    }

    private static bool ContainsMain10(IList<MediaCodecInfo.CodecProfileLevel>? levels)
    {
        if (levels == null) return false;
        foreach (var level in levels)
        {
            if (level.Profile is MediaCodecProfileType.Hevcprofilemain10
                or MediaCodecProfileType.Hevcprofilemain10hdr10) return true;
            if (OperatingSystem.IsAndroidVersionAtLeast(29)
                && level.Profile == MediaCodecProfileType.Hevcprofilemain10hdr10plus) return true;
        }
        return false;
    }

    /// <summary>按位深与瓦片尺寸选一个能用的硬件候选；尺寸声明缺失时不作否决。</summary>
    private static CodecCandidate? FindCandidate(ProbeResult probe, int bitDepth, int tileWidth, int tileHeight)
    {
        int codedWidth = AlignUp(tileWidth, 16);
        int codedHeight = AlignUp(tileHeight, 16);
        foreach (var candidate in probe.Candidates)
        {
            if (bitDepth == 8 && !candidate.Supports8Bit) continue;
            if (bitDepth == 10 && !candidate.Supports10Bit) continue;
            var video = candidate.VideoCapabilities;
            if (video == null) return candidate;
            try
            {
                if (video.IsSizeSupported(codedWidth, codedHeight)
                    || video.IsSizeSupported(tileWidth, tileHeight)) return candidate;
            }
            catch (Exception) { }
        }
        return null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_sessionsGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        ReleaseIdleSessions(TimeSpan.Zero);
        MemoryGovernor.Unregister(this);
    }

    /// <summary>硬件解码会话：已配置并启动的 MediaCodec 及其规格键。</summary>
    private sealed class HardwareSession(SessionKey key, MediaCodec codec)
    {
        internal SessionKey Key { get; } = key;
        internal MediaCodec Codec { get; set; } = codec;
        internal long LastUsed { get; set; } = Stopwatch.GetTimestamp();
        internal long EstimatedBytes
        {
            get
            {
                long bytesPerSample = Key.BitDepth > 8 ? 2 : 1;
                return (long)Key.Width * Key.Height * bytesPerSample * 3 / 2 + (1L << 20);
            }
        }
    }

    /// <summary>会话池键：解码器、编码尺寸、位深与参数集共同决定可复用的解码配置。</summary>
    private readonly struct SessionKey(string codecName, int width, int height, int bitDepth, long csdHash)
        : IEquatable<SessionKey>
    {
        internal string CodecName { get; } = codecName;
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal int BitDepth { get; } = bitDepth;
        internal long CsdHash { get; } = csdHash;

        public bool Equals(SessionKey other)
            => Width == other.Width && Height == other.Height
               && BitDepth == other.BitDepth && CsdHash == other.CsdHash
               && string.Equals(CodecName, other.CodecName, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is SessionKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(CodecName, Width, Height, BitDepth, CsdHash);
    }

    /// <summary>一个可用的硬件解码器候选及其位深能力。</summary>
    private sealed class CodecCandidate(string name, bool supports8Bit, bool supports10Bit,
        MediaCodecInfo.VideoCapabilities? videoCapabilities)
    {
        internal string Name { get; } = name;
        internal bool Supports8Bit { get; } = supports8Bit;
        internal bool Supports10Bit { get; } = supports10Bit;
        internal MediaCodecInfo.VideoCapabilities? VideoCapabilities { get; } = videoCapabilities;

        internal int ColorFormatFor(int bitDepth)
            => bitDepth > 8 && OperatingSystem.IsAndroidVersionAtLeast(33)
                ? (int)MediaCodecCapabilities.Formatyuvp010
                : (int)MediaCodecCapabilities.Formatyuv420flexible;
    }

    private sealed class ProbeResult(CodecCandidate[] candidates)
    {
        internal CodecCandidate[] Candidates { get; } = candidates;
    }

    private readonly struct NalUnit(int start, int length, int type)
    {
        internal int Start { get; } = start;
        internal int Length { get; } = length;
        internal int Type { get; } = type;
    }

    /// <summary>单块瓦片在 staging 中的平面布局与实际平面类型。</summary>
    private struct TileLayout
    {
        internal int YStride;
        internal int ChromaWidth;
        internal int ChromaHeight;
        internal int ChromaStride;
        internal int ChromaPixelStride;
        internal int ChromaBOffset;
        internal int ChromaCOffset;
        internal int PerTileBytes;
        internal int SampleShift;
    }

    /// <summary>staging 缓冲租约：解锁固定句柄并归还池化缓冲（幂等）。</summary>
    private sealed class StagingLease(GCHandle pin, byte[] buffer) : IDisposable
    {
        private GCHandle _pin = pin;
        private byte[]? _buffer = buffer;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_pin.IsAllocated) _pin.Free();
            _pin = default;
            var buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer != null) ImageBufferPool.Return(buffer);
        }
    }
}
