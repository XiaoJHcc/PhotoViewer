using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Imaging;

namespace PhotoViewer.Core.Decoding.Heif;

public static partial class FastHeifDecoder
{
    // ------------------------------------------------------------------
    // 解码与转换
    // ------------------------------------------------------------------

    private static DecodedImage? DecodeContainer(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out string? fallbackReason)
    {
        fallbackReason = null;
        var tiles = container.Tiles;
        if (tiles.Count == 0)
        {
            fallbackReason = "容器没有可解码的瓦片";
            return null;
        }

        var inFlight = HeifDecodeStats.Enter();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 原生平面临时内存准入(全瓦片估值,入闸门前;P0 豁免,非 P0 拒批抛 OOM 不回落)。
            // using 覆盖平面存活期:finally 先 ReturnContexts(平面指针失效),再由 using 归还预留。
            using var planePermit = AcquirePlaneBudget(container, maxLongEdge, encoding, rgba8ColorSpace);

            // 硬件只作加速层:先在支持面内尝试,未命中、失败或产物校验不符时无缝走 CPU pvhevc 路径。
            if (s_hardwareDecoder is { } hardware && hardware.CanDecode(container))
            {
                var hardwareResult = DecodeHardware(
                    container, maxLongEdge, encoding, rgba8ColorSpace, inFlight, cancellationToken, out var hardwareReason);
                if (hardwareResult is not null) return hardwareResult;
                cancellationToken.ThrowIfCancellationRequested();
                if (!EnsureInitialized())
                {
                    fallbackReason = hardwareReason ?? "pvhevc 不可用";
                    return null;
                }
            }
            else if (!EnsureInitialized())
            {
                fallbackReason = "pvhevc 不可用";
                return null;
            }

            var reserved = Math.Min(tiles.Count, s_settings.MaxConcurrentContexts);
            Admission? admission = null;
            var frames = new Slot[tiles.Count];
            try
            {
                admission = Admit(reserved, cancellationToken, out var gateMs, out var contextsMs);
                cancellationToken.ThrowIfCancellationRequested();
                var tilesStart = System.Diagnostics.Stopwatch.GetTimestamp();
                var failure = DecodeTiles(container, frames, admission.Lane, cancellationToken);
                var tilesDone = System.Diagnostics.Stopwatch.GetTimestamp();
                if (failure is not null)
                {
                    fallbackReason = failure;
                    return null;
                }

                var result = Convert(container, frames, maxLongEdge, encoding, rgba8ColorSpace, cancellationToken, out fallbackReason);
                HeifDecodeStats.Record(
                    inFlight,
                    admission.Lane == DecodeLane.Current,
                    gateMs,
                    contextsMs,
                    Ms(tilesStart, tilesDone),
                    Ms(tilesDone, System.Diagnostics.Stopwatch.GetTimestamp()));
                return result;
            }
            finally
            {
                // 先收回上下文(平面指针随之失效),using 随后归还预留
                ReturnContexts(frames);
                admission?.Dispose();
            }
        }
        finally
        {
            HeifDecodeStats.Leave();
        }
    }

    /// <summary>两个时间戳之间的毫秒数。</summary>
    private static double Ms(long from, long to)
        => (to - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>一块瓦片的解码结果:持有的上下文(平面指针在其上有效)与帧描述。</summary>
    private struct Slot
    {
        public IntPtr Context;
        public NativeFrame Frame;
        public int Index;
    }

    /// <summary>并行解码全部瓦片;成功返回 null,失败返回原因(已回收失败的上下文)。</summary>
    private static unsafe string? DecodeTiles(HeifContainer container, Slot[] frames, DecodeLane lane, CancellationToken cancellationToken)
    {
        string? failure = null;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = TileParallelism(container.Tiles.Count, lane),
            CancellationToken = cancellationToken,
        };

        try
        {
            Parallel.For(0, container.Tiles.Count, options, (index, state) =>
            {
                if (Volatile.Read(ref failure) is not null)
                {
                    state.Stop();
                    return;
                }

                var tile = container.Tiles[index];
                if (!TryRentContext(out var context))
                {
                    Interlocked.CompareExchange(ref failure, "pvhevc 无法创建解码上下文", null);
                    state.Stop();
                    return;
                }

                var frame = new NativeFrame();
                int status;
                fixed (byte* stream = tile.AnnexB)
                {
                    status = pv_hevc_decode(context, stream, tile.AnnexB.Length, &frame);
                }

                if (status != 0)
                {
                    var message = Marshal.PtrToStringUTF8(pv_hevc_last_error(context));
                    // 解码失败的上下文状态未知,直接关闭不再入池。
                    pv_hevc_close(context);
                    Interlocked.CompareExchange(
                        ref failure,
                        "pvhevc 解码瓦片失败(" + status + "):" + (string.IsNullOrEmpty(message) ? "无附加信息" : message),
                        null);
                    state.Stop();
                    return;
                }

                if (ValidateFrame(container, tile, frame) is { } mismatch)
                {
                    pv_hevc_close(context);
                    Interlocked.CompareExchange(ref failure, mismatch, null);
                    state.Stop();
                    return;
                }

                frames[index] = new Slot { Context = context, Frame = frame, Index = index };
            });
        }
        catch (OperationCanceledException)
        {
            // 取消是控制流:先把手上的上下文收回,再原样抛出。
            ReturnContexts(frames);
            throw;
        }

        return failure;
    }

    /// <summary>
    /// 校验解码帧与容器声明一致:有效区域覆盖瓦片 <c>ispe</c>、位深与色度采样格式一致。
    /// </summary>
    /// <returns>不一致时的原因;一致为 null。</returns>
    private static string? ValidateFrame(HeifContainer container, HeifTile tile, in NativeFrame frame)
    {
        if (frame.Width < tile.Width || frame.Height < tile.Height)
        {
            return "瓦片 " + tile.Column + "," + tile.Row + " 解码尺寸 " + frame.Width + "x" + frame.Height
                + " 小于声明的 " + tile.Width + "x" + tile.Height;
        }

        if (frame.BitDepth is not (8 or 10 or 12)) return "解码位深 " + frame.BitDepth + " 不受支持";

        var bytesPerSample = frame.BitDepth > 8 ? 2 : 1;
        if (frame.StrideY < (long)frame.Width * bytesPerSample) return "解码亮度跨距小于有效宽度";
        if (frame.ChromaFormat != 0)
        {
            var chromaMinimum = 4 * bytesPerSample;
            if (frame.StrideCb < chromaMinimum || frame.StrideCr < chromaMinimum) return "解码色度跨距过小";
        }

        if (frame.ChromaFormat != container.ChromaFormat)
        {
            return "解码色度格式 " + frame.ChromaFormat + " 与容器声明 " + container.ChromaFormat + " 不一致";
        }

        var declaredBits = container.PixelInfo.BitsPerChannel;
        if (declaredBits.Count > 0 && declaredBits[0] != frame.BitDepth)
        {
            return "解码位深 " + frame.BitDepth + " 与容器 pixi 声明 " + declaredBits[0] + " 不一致";
        }

        return null;
    }

    /// <summary>把已解码的 YUV 平面一次性转成目标编码的展示缓冲。</summary>
    private static DecodedImage? Convert(
        HeifContainer container,
        Slot[] frames,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out string? fallbackReason)
    {
        fallbackReason = null;
        var yuvTiles = new YuvTile[frames.Length];
        for (var index = 0; index < frames.Length; index++)
        {
            var slot = frames[index];
            if (slot.Context == IntPtr.Zero)
            {
                fallbackReason = "瓦片解码结果缺失";
                return null;
            }

            var tile = container.Tiles[slot.Index];
            yuvTiles[index] = new YuvTile
            {
                Y = slot.Frame.Y,
                Cb = slot.Frame.Cb,
                Cr = slot.Frame.Cr,
                StrideY = slot.Frame.StrideY,
                StrideCb = slot.Frame.StrideCb,
                StrideCr = slot.Frame.StrideCr,
                Column = tile.PixelX,
                Row = tile.PixelY,
                Width = tile.Width,
                Height = tile.Height,
            };
        }

        var first = frames[0].Frame;
        var source = BuildYuvImage(yuvTiles, container.Width, container.Height, container.Color, first);
        var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);

        // 帧缓冲字节数只用于上下文池的内存记账(空闲上下文按此估算占用)。
        Volatile.Write(ref s_lastFrameBytes, FrameBytes(first));

        return Encode(
            source,
            targetWidth,
            targetHeight,
            encoding,
            rgba8ColorSpace,
            container.ExifOrientation,
            container.Width,
            container.Height,
            cancellationToken,
            out fallbackReason);
    }

    /// <summary>
    /// 尝试平台硬件解码:成功且产物校验通过时直接编码返回,否则给出原因交由 CPU 路径继续。
    /// </summary>
    /// <remarks>
    /// 硬件平面由 <c>lease</c> 保活:编码与校验都在 <c>using</c> 作用域内完成,任何提前返回都会释放租约。
    /// 解码器抛出的非取消异常按"硬件不可用"处理,不打断调用方的 CPU 回退。
    /// </remarks>
    /// <returns>成功返回目标编码的图像;未命中、失败或编码失败返回 null。</returns>
    private static DecodedImage? DecodeHardware(
        HeifContainer container,
        int? maxLongEdge,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        int inFlight,
        CancellationToken cancellationToken,
        out string? reason)
    {
        reason = null;
        var hardware = s_hardwareDecoder;
        if (hardware is null) return null;

        // 整图硬解路径:硬解瓦片在显存内完成拼接/色彩/缩放,完全不落回 YUV 平面。
        // 未实现、未命中或失败时继续走原有瓦片路径;TryDecodeTiles 分支保持原样。
        if (hardware is IHeifHardwareImageDecoder imageDecoder)
        {
            var (imageWidth, imageHeight) = TargetSize(container, maxLongEdge);
            DecodedImage? gpuImage = null;
            var imageStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (imageDecoder.TryDecodeImage(
                        container,
                        imageWidth,
                        imageHeight,
                        encoding,
                        rgba8ColorSpace,
                        cancellationToken,
                        out gpuImage,
                        out reason))
                {
                    var imageDone = System.Diagnostics.Stopwatch.GetTimestamp();
                    HeifDecodeStats.Record(
                        inFlight,
                        LaneOf() == DecodeLane.Current,
                        0,
                        0,
                        Ms(imageStart, imageDone),
                        Ms(imageDone, System.Diagnostics.Stopwatch.GetTimestamp()));
                    return gpuImage;
                }
            }
            catch (OperationCanceledException)
            {
                gpuImage?.Release();
                throw;
            }
            catch (Exception exception)
            {
                gpuImage?.Release();
                gpuImage = null;
                reason = "硬件整图解码异常:" + exception.Message;
            }

            // 返回 false 时实现不应留下产物;防御性回收,避免失败路径泄漏租约。
            gpuImage?.Release();
            cancellationToken.ThrowIfCancellationRequested();
        }

        YuvTile[] hardwareTiles = Array.Empty<YuvTile>();
        var frameInfo = default(HeifHardwareFrameInfo);
        IDisposable? lease = null;
        var decoded = false;
        var tilesStart = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            decoded = hardware.TryDecodeTiles(
                container, out hardwareTiles, out frameInfo, out lease, cancellationToken, out reason);
        }
        catch (OperationCanceledException)
        {
            lease?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            lease?.Dispose();
            lease = null;
            decoded = false;
            reason = "硬件解码异常:" + exception.Message;
        }

        var tilesDone = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!decoded)
        {
            lease?.Dispose();
            return null;
        }

        using (lease)
        {
            if (ValidateHardwareFrame(container, hardwareTiles, frameInfo) is { } mismatch)
            {
                reason = mismatch;
                return null;
            }

            var source = BuildYuvImage(hardwareTiles, container.Width, container.Height, container.Color, frameInfo);
            var (targetWidth, targetHeight) = TargetSize(container, maxLongEdge);
            var result = Encode(
                source,
                targetWidth,
                targetHeight,
                encoding,
                rgba8ColorSpace,
                container.ExifOrientation,
                container.Width,
                container.Height,
                cancellationToken,
                out reason);
            if (result is null) return null;

            HeifDecodeStats.Record(
                inFlight,
                LaneOf() == DecodeLane.Current,
                0,
                0,
                Ms(tilesStart, tilesDone),
                Ms(tilesDone, System.Diagnostics.Stopwatch.GetTimestamp()));
            return result;
        }
    }

    /// <summary>
    /// 校验硬件产物与容器声明一致:瓦片数量与顺序、每块的有效尺寸与画布位置、位深与色度格式。
    /// </summary>
    /// <returns>不一致时的原因;一致为 null。</returns>
    private static string? ValidateHardwareFrame(
        HeifContainer container,
        YuvTile[] tiles,
        in HeifHardwareFrameInfo frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return "硬件解码帧尺寸非法";
        if (frame.BitDepth is not (8 or 10 or 12)) return "硬件解码位深 " + frame.BitDepth + " 不受支持";

        var declaredBits = container.PixelInfo.BitsPerChannel;
        if (declaredBits.Count > 0 && declaredBits[0] != frame.BitDepth)
        {
            return "硬件解码位深 " + frame.BitDepth + " 与容器 pixi 声明 " + declaredBits[0] + " 不一致";
        }

        if (frame.ChromaFormat != container.ChromaFormat)
        {
            return "硬件解码色度格式 " + frame.ChromaFormat + " 与容器声明 " + container.ChromaFormat + " 不一致";
        }

        if (tiles.Length != container.Tiles.Count)
        {
            return "硬件解码瓦片数 " + tiles.Length + " 与容器声明 " + container.Tiles.Count + " 不一致";
        }

        for (var index = 0; index < tiles.Length; index++)
        {
            var tile = tiles[index];
            var declared = container.Tiles[index];
            if (tile.Width != declared.Width || tile.Height != declared.Height)
            {
                return "硬件解码瓦片 " + index + " 有效尺寸 " + tile.Width + "x" + tile.Height
                    + " 与声明 " + declared.Width + "x" + declared.Height + " 不一致";
            }

            if (tile.Column != declared.PixelX || tile.Row != declared.PixelY)
            {
                return "硬件解码瓦片 " + index + " 位置 " + tile.Column + "," + tile.Row
                    + " 与声明 " + declared.PixelX + "," + declared.PixelY + " 不一致";
            }

            if (tile.Y == IntPtr.Zero) return "硬件解码瓦片 " + index + " 亮度平面为空";
            if (frame.ChromaFormat != 0 && (tile.Cb == IntPtr.Zero || tile.Cr == IntPtr.Zero))
            {
                return "硬件解码瓦片 " + index + " 色度平面为空";
            }
        }

        return null;
    }

    /// <summary>
    /// 解码一块 <c>thmb</c> 缩略图项并转成目标尺寸(目标尺寸由主图画布折算,与主图路径逐像素对齐)。
    /// </summary>
    /// <remarks>
    /// 相机把 1616×1080 项编码成 1664×1088 的码流(16 像素对齐),有效区域是 <c>ispe</c>:
    /// 与 libheif 一致,只取左上角 <c>ispe</c> 大小,多处的高度/宽度由 <see cref="YuvTile"/> 的有效尺寸声明。
    /// </remarks>
    private static unsafe DecodedImage? DecodeItem(
        HeifContainer container,
        HeifCodedImage item,
        int targetWidth,
        int targetHeight,
        PixelEncoding encoding,
        ImageColorSpace rgba8ColorSpace,
        CancellationToken cancellationToken,
        out string? reason)
    {
        reason = null;
        var admission = Admit(1, cancellationToken, out _, out _);
        var frames = new Slot[1];
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryRentContext(out var context))
            {
                reason = "pvhevc 无法创建解码上下文";
                return null;
            }

            var frame = new NativeFrame();
            int status;
            fixed (byte* stream = item.AnnexB)
            {
                status = pv_hevc_decode(context, stream, item.AnnexB.Length, &frame);
            }

            if (status != 0)
            {
                var message = Marshal.PtrToStringUTF8(pv_hevc_last_error(context));
                pv_hevc_close(context);
                reason = "缩略图项解码失败(" + status + "):" + (string.IsNullOrEmpty(message) ? "无附加信息" : message);
                return null;
            }

            if (ValidateItemFrame(item, frame) is { } mismatch)
            {
                pv_hevc_close(context);
                reason = mismatch;
                return null;
            }

            frames[0] = new Slot { Context = context, Frame = frame, Index = 0 };

            var tile = new YuvTile
            {
                Y = frame.Y,
                Cb = frame.Cb,
                Cr = frame.Cr,
                StrideY = frame.StrideY,
                StrideCb = frame.StrideCb,
                StrideCr = frame.StrideCr,
                Column = 0,
                Row = 0,
                Width = item.Width,
                Height = item.Height,
            };
            var source = BuildYuvImage(new[] { tile }, item.Width, item.Height, item.Color, frame);

            Volatile.Write(ref s_lastFrameBytes, FrameBytes(frame));

            return Encode(
                source,
                targetWidth,
                targetHeight,
                encoding,
                rgba8ColorSpace,
                item.ExifOrientation,
                container.Width,
                container.Height,
                cancellationToken,
                out reason);
        }
        finally
        {
            ReturnContexts(frames);
            admission.Dispose();
        }
    }

    /// <summary>校验缩略图项的解码帧与该项自身声明(<c>ispe</c>/<c>hvcC</c>/<c>pixi</c>)一致。</summary>
    /// <returns>不一致时的原因;一致为 null。</returns>
    private static string? ValidateItemFrame(HeifCodedImage item, in NativeFrame frame)
    {
        if (frame.Width < item.Width || frame.Height < item.Height)
        {
            return "缩略图项 " + item.ItemId + " 解码尺寸 " + frame.Width + "x" + frame.Height
                + " 小于声明的 " + item.Width + "x" + item.Height;
        }

        if (frame.BitDepth is not (8 or 10 or 12)) return "缩略图项解码位深 " + frame.BitDepth + " 不受支持";

        var bytesPerSample = frame.BitDepth > 8 ? 2 : 1;
        if (frame.StrideY < (long)frame.Width * bytesPerSample) return "缩略图项亮度跨距小于解码宽度";
        if (frame.ChromaFormat != 0)
        {
            var chromaMinimum = 4 * bytesPerSample;
            if (frame.StrideCb < chromaMinimum || frame.StrideCr < chromaMinimum) return "缩略图项色度跨距过小";
        }

        if (frame.ChromaFormat != item.ChromaFormat)
        {
            return "缩略图项解码色度 " + frame.ChromaFormat + " 与 hvcC 声明 " + item.ChromaFormat + " 不一致";
        }

        var declaredBits = item.PixelInfo.BitsPerChannel;
        if (declaredBits.Count > 0 && declaredBits[0] != frame.BitDepth)
        {
            return "缩略图项解码位深 " + frame.BitDepth + " 与 pixi 声明 " + declaredBits[0] + " 不一致";
        }

        return null;
    }
}
