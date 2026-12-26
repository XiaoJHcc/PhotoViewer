using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Apple;

/// <summary>HEIF 与 RAW 共用的 ImageIO 解码。输出为已旋转的 sRGB BGRA8，展示链路另行保留广色域。</summary>
internal static class AppleImageIoDecoder
{
    private static readonly ILogger Logger = AppLog.For(typeof(AppleImageIoDecoder));
    private const int EmbeddedThumbnailMaxSize = 512;
    private const int MaxDecodeDimension = 32768;
    private const long MaxDecodePixels = 200_000_000L;

    // SONY .HIF 内嵌小图无收益且画质有损,保持既有缩略图策略
    internal static bool PreferEmbedded(IFileRef file, int maxSize)
        => maxSize <= EmbeddedThumbnailMaxSize && !file.Name.EndsWith(".hif", StringComparison.OrdinalIgnoreCase);

    /// <summary>代理图子采样解码:长边 ≤ maxSize,WithTransform=true 输出即显示朝向;preferEmbedded 时先试容器内嵌小图。</summary>
    internal static DecodedImage? DecodeSubsampled(string? path, int maxSize, byte[]? fileBytes = null, bool preferEmbedded = false)
    {
        if (maxSize <= 0) return null;
        if (string.IsNullOrEmpty(path) && (fileBytes == null || fileBytes.Length == 0)) return null;

        IntPtr url = IntPtr.Zero;
        IntPtr dataRef = IntPtr.Zero;
        IntPtr src = IntPtr.Zero;

        try
        {
            if (!string.IsNullOrEmpty(path))
            {
                var pathUtf8 = Encoding.UTF8.GetBytes(path);
                url = CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, pathUtf8, (nint)pathUtf8.Length, false);
                if (url == IntPtr.Zero) return null;
                src = CGImageSourceCreateWithURL(url, IntPtr.Zero);
                if (src == IntPtr.Zero) return null;
            }
            else
            {
                dataRef = CFDataCreate(IntPtr.Zero, fileBytes!, (nint)fileBytes!.Length);
                if (dataRef == IntPtr.Zero) return null;
                src = CGImageSourceCreateWithData(dataRef, IntPtr.Zero);
                if (src == IntPtr.Zero) return null;
            }

            if (preferEmbedded)
            {
                DecodedImage? embedded = null;
                bool keep = false;
                try
                {
                    embedded = DecodeThumbnail(src, maxSize, fromImageIfAbsent: true);
                    keep = embedded != null && IsThumbnailSufficient(src, maxSize, embedded);
                    if (keep) return embedded;
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "ImageIO embedded thumbnail rejected (hr={HResult})", ex.HResult);
                }
                finally
                {
                    if (!keep) embedded?.Dispose();
                }
            }

            return DecodeThumbnail(src, maxSize, fromImageIfAbsent: false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ImageIO subsampled decode failed (hr={HResult})", ex.HResult);
            return null;
        }
        finally
        {
            if (src != IntPtr.Zero) CFRelease(src);
            if (dataRef != IntPtr.Zero) CFRelease(dataRef);
            if (url != IntPtr.Zero) CFRelease(url);
        }
    }

    private static DecodedImage? DecodeThumbnail(IntPtr src, int maxSize, bool fromImageIfAbsent)
    {
        IntPtr img = IntPtr.Zero;
        IntPtr options = IntPtr.Zero;
        try
        {
            options = CreateThumbnailOptions(maxSize, fromImageIfAbsent);
            if (options == IntPtr.Zero) return null;

            img = CGImageSourceCreateThumbnailAtIndex(src, 0, options);
            if (img == IntPtr.Zero) return null;

            var w = (int)CGImageGetWidth(img);
            var h = (int)CGImageGetHeight(img);
            // ImageIO 已按 WithTransform 完成方向处理。
            return DrawSrgb(img, w, h, 1);
        }
        finally
        {
            if (options != IntPtr.Zero) CFRelease(options);
            if (img != IntPtr.Zero) CFRelease(img);
        }
    }

    private static bool IsThumbnailSufficient(IntPtr src, int maxSize, DecodedImage embedded)
    {
        IntPtr dict = IntPtr.Zero;
        try
        {
            dict = CGImageSourceCopyPropertiesAtIndex(src, 0, IntPtr.Zero);
            if (dict == IntPtr.Zero) return false;

            int pixelWidth = GetIntProperty(dict, "PixelWidth", 0);
            int pixelHeight = GetIntProperty(dict, "PixelHeight", 0);
            int orientation = GetIntProperty(dict, "Orientation", 1);
            if (pixelWidth <= 0 || pixelHeight <= 0 || orientation is < 1 or > 8) return false;

            // 小源按源分辨率,不放大
            int required = Math.Min(maxSize, Math.Max(pixelWidth, pixelHeight));
            if (Math.Max(embedded.Width, embedded.Height) < required) return false;

            // PixelWidth/Height 未含方向;换算出显示宽高后与已是显示朝向的内嵌产物比横竖
            bool swaps = ImageOrientationMapping.SwapsAxes(orientation);
            int displayWidth = swaps ? pixelHeight : pixelWidth;
            int displayHeight = swaps ? pixelWidth : pixelHeight;
            if (displayWidth != displayHeight && (embedded.Width > embedded.Height) != (displayWidth > displayHeight)) return false;

            double sourceRatio = (double)Math.Max(pixelWidth, pixelHeight) / Math.Min(pixelWidth, pixelHeight);
            double embeddedRatio = (double)Math.Max(embedded.Width, embedded.Height) / Math.Min(embedded.Width, embedded.Height);
            return Math.Abs(embeddedRatio - sourceRatio) <= sourceRatio * 0.02;
        }
        finally
        {
            if (dict != IntPtr.Zero) CFRelease(dict);
        }
    }

    /// <summary>构建 thumbnail API 选项:FromImageAlways(或 IfAbsent) + MaxPixelSize + WithTransform。</summary>
    private static IntPtr CreateThumbnailOptions(int maxSize, bool fromImageIfAbsent)
    {
        IntPtr num = IntPtr.Zero;
        try
        {
            var kFromImage = fromImageIfAbsent ? Symbols.FromImageIfAbsent : Symbols.FromImageAlways;
            if (kFromImage == IntPtr.Zero || Symbols.MaxPixelSize == IntPtr.Zero ||
                Symbols.WithTransform == IntPtr.Zero || Symbols.True == IntPtr.Zero ||
                Symbols.KeyCallbacks == IntPtr.Zero || Symbols.ValueCallbacks == IntPtr.Zero)
                return IntPtr.Zero;

            // P/Invoke 全部显式指针化:mono 解释器对 ref/out 封送存在已证实的间歇崩溃风险(2026-10-13 真机 SIGSEGV)
            unsafe
            {
                num = CFNumberCreate(IntPtr.Zero, /*kCFNumberSInt32Type*/ 3, (IntPtr)(&maxSize));
            }
            if (num == IntPtr.Zero) return IntPtr.Zero;

            // 使用 CoreFoundation 标准回调:字典自动 retain/release 键与值,局部 num 释放后字典仍持有有效引用
            var keys = new[] { kFromImage, Symbols.MaxPixelSize, Symbols.WithTransform };
            var values = new[] { Symbols.True, num, Symbols.True };
            return CFDictionaryCreate(IntPtr.Zero, keys, values, 3, Symbols.KeyCallbacks, Symbols.ValueCallbacks);
        }
        finally
        {
            if (num != IntPtr.Zero) CFRelease(num);
        }
    }

    // 常量指向框架的静态存储。每个框架只加载一次，句柄与这些指针同寿命。
    private static class Symbols
    {
        private static readonly IntPtr Foundation = Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        private static readonly IntPtr ImageIo = Load("/System/Library/Frameworks/ImageIO.framework/ImageIO");
        private static readonly IntPtr Graphics = Load("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics");

        internal static readonly IntPtr KeyCallbacks = Address(Foundation, "kCFTypeDictionaryKeyCallBacks");
        internal static readonly IntPtr ValueCallbacks = Address(Foundation, "kCFTypeDictionaryValueCallBacks");
        internal static readonly IntPtr True = Constant(Foundation, "kCFBooleanTrue");
        internal static readonly IntPtr FromImageIfAbsent = Constant(ImageIo, "kCGImageSourceCreateThumbnailFromImageIfAbsent");
        internal static readonly IntPtr FromImageAlways = Constant(ImageIo, "kCGImageSourceCreateThumbnailFromImageAlways");
        internal static readonly IntPtr MaxPixelSize = Constant(ImageIo, "kCGImageSourceThumbnailMaxPixelSize");
        internal static readonly IntPtr WithTransform = Constant(ImageIo, "kCGImageSourceCreateThumbnailWithTransform");
        internal static readonly IntPtr Srgb = Constant(Graphics, "kCGColorSpaceSRGB");

        private static IntPtr Load(string path)
            => NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;

        private static IntPtr Address(IntPtr library, string name)
            => library != IntPtr.Zero && NativeLibrary.TryGetExport(library, name, out var address) ? address : IntPtr.Zero;

        private static IntPtr Constant(IntPtr library, string name)
        {
            var address = Address(library, name);
            return address == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(address);
        }
    }

    internal static DecodedImage? DecodeFull(string? path, int? maxSize, byte[]? fileBytes = null)
    {
        if (string.IsNullOrEmpty(path) && (fileBytes == null || fileBytes.Length == 0))
            return null;

        IntPtr url = IntPtr.Zero;
        IntPtr dataRef = IntPtr.Zero;
        IntPtr src = IntPtr.Zero;
        IntPtr img = IntPtr.Zero;

        try
        {
            if (!string.IsNullOrEmpty(path))
            {
                var pathUtf8 = Encoding.UTF8.GetBytes(path);
                url = CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, pathUtf8, (nint)pathUtf8.Length, false);
                if (url == IntPtr.Zero) return null;

                src = CGImageSourceCreateWithURL(url, IntPtr.Zero);
                if (src == IntPtr.Zero) return null;
            }
            else
            {
                // 内存方式
                dataRef = CFDataCreate(IntPtr.Zero, fileBytes!, (nint)fileBytes!.Length);
                if (dataRef == IntPtr.Zero) return null;
                src = CGImageSourceCreateWithData(dataRef, IntPtr.Zero);
                if (src == IntPtr.Zero) return null;
            }

            int chosenIndex = 0;
            if (maxSize.HasValue)
            {
                var best = FindBestThumbnailIndex(src, maxSize.Value);
                if (best.HasValue) chosenIndex = best.Value;
            }

            img = CGImageSourceCreateImageAtIndex(src, chosenIndex, IntPtr.Zero);
            if (img == IntPtr.Zero) return null;

            var w = (int)CGImageGetWidth(img);
            var h = (int)CGImageGetHeight(img);
            if (w <= 0 || h <= 0) return null;

            // 读取 EXIF Orientation（1..8），影响旋转/镜像与目标尺寸
            int orientation = GetOrientationAtIndex(src, chosenIndex);
            bool swapWH = ImageOrientationMapping.SwapsAxes(orientation);

            // 按应用旋转后的自然宽高决定目标尺寸
            int baseW = swapWH ? h : w;
            int baseH = swapWH ? w : h;

            int targetW = baseW, targetH = baseH;
            if (maxSize.HasValue)
            {
                var m = maxSize.Value;
                var scale = Math.Min((double)m / baseW, (double)m / baseH);
                if (scale < 1.0)
                {
                    targetW = Math.Max(1, (int)Math.Round(baseW * scale));
                    targetH = Math.Max(1, (int)Math.Round(baseH * scale));
                }
            }

            return DrawSrgb(img, targetW, targetH, orientation);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ImageIO decode failed (hr={HResult})", ex.HResult);
            return null;
        }
        finally
        {
            if (img != IntPtr.Zero) CFRelease(img);
            if (src != IntPtr.Zero) CFRelease(src);
            if (dataRef != IntPtr.Zero) CFRelease(dataRef);
            if (url != IntPtr.Zero) CFRelease(url);
        }
    }

    /// <summary>校验 BGRA 缓冲尺寸并计算行跨度与总字节数,防止整数溢出与超大尺寸分配。</summary>
    private static bool TryGetBgraBufferSize(int width, int height, out int bytesPerRow, out int totalBytes)
    {
        bytesPerRow = 0;
        totalBytes = 0;
        if (width < 1 || width > MaxDecodeDimension || height < 1 || height > MaxDecodeDimension) return false;
        if ((long)width * height > MaxDecodePixels) return false;
        try
        {
            bytesPerRow = checked(width * 4);
            totalBytes = checked(height * bytesPerRow);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    // Quartz 的 Y 轴向上，顺时针用负角度。围绕画布中心旋转，在源坐标系中先做水平镜像。
    private static void ApplyOrientationTransform(IntPtr ctx, int orientation, int canvasW, int canvasH)
    {
        var (rotation, mirror) = ImageOrientationMapping.ToDisplay(orientation);
        if (rotation == 0 && !mirror) return;
        bool swap = ImageOrientationMapping.SwapsAxes(orientation);
        CGContextTranslateCTM(ctx, canvasW / 2.0, canvasH / 2.0);
        if (rotation != 0) CGContextRotateCTM(ctx, -rotation * Math.PI / 180.0);
        if (mirror) CGContextScaleCTM(ctx, -1, 1);
        CGContextTranslateCTM(ctx, -(swap ? canvasH : canvasW) / 2.0, -(swap ? canvasW : canvasH) / 2.0);
    }

    // 读取指定 index 的 Orientation（没有则返回 1）
    private static int GetOrientationAtIndex(IntPtr src, int index)
    {
        IntPtr dict = IntPtr.Zero;
        try
        {
            dict = CGImageSourceCopyPropertiesAtIndex(src, (nint)index, IntPtr.Zero);
            if (dict == IntPtr.Zero) return 1;
            return GetIntProperty(dict, "Orientation", 1);
        }
        finally
        {
            if (dict != IntPtr.Zero) CFRelease(dict);
        }
    }

    // 在缩略图中选择最优索引
    private static int? FindBestThumbnailIndex(IntPtr src, int maxSize)
    {
        try
        {
            int count = (int)CGImageSourceGetCount(src);
            int? bestGreaterIdx = null;
            int bestGreaterLong = int.MaxValue;

            int? bestElseIdx = null;
            int bestElseLong = -1;

            for (int i = 0; i < count; i++)
            {
                IntPtr dict = IntPtr.Zero;
                try
                {
                    dict = CGImageSourceCopyPropertiesAtIndex(src, (nint)i, IntPtr.Zero);
                    if (dict == IntPtr.Zero) continue;

                    bool isThumb = GetBoolProperty(dict, "IsThumbnail", false);
                    if (!isThumb) continue;

                    int pw = GetIntProperty(dict, "PixelWidth", 0);
                    int ph = GetIntProperty(dict, "PixelHeight", 0);
                    if (pw <= 0 || ph <= 0) continue;

                    int longEdge = Math.Max(pw, ph);

                    if (longEdge > maxSize)
                    {
                        if (longEdge < bestGreaterLong)
                        {
                            bestGreaterLong = longEdge;
                            bestGreaterIdx = i;
                        }
                    }
                    else
                    {
                        if (longEdge > bestElseLong)
                        {
                            bestElseLong = longEdge;
                            bestElseIdx = i;
                        }
                    }
                }
                finally
                {
                    if (dict != IntPtr.Zero) CFRelease(dict);
                }
            }

            if (bestGreaterIdx.HasValue) return bestGreaterIdx.Value;
            if (bestElseIdx.HasValue) return bestElseIdx.Value;
            return null;
        }
        catch
        {
            return null;
        }
    }

    // 读取 int 属性
    private static int GetIntProperty(IntPtr dict, string key, int defaultValue)
    {
        IntPtr keyStr = IntPtr.Zero;
        try
        {
            keyStr = CFStringCreateWithCString(IntPtr.Zero, key, kCFStringEncodingUTF8);
            if (keyStr == IntPtr.Zero) return defaultValue;

            var val = CFDictionaryGetValue(dict, keyStr);
            if (val == IntPtr.Zero) return defaultValue;

            // P/Invoke 全部显式指针化:mono 解释器对 ref/out 封送存在已证实的间歇崩溃风险(2026-10-13 真机 SIGSEGV)
            unsafe
            {
                int v;
                if (CFNumberGetValue(val, /*kCFNumberSInt32Type*/ 3, (IntPtr)(&v)))
                    return v;
            }

            return defaultValue;
        }
        finally
        {
            if (keyStr != IntPtr.Zero) CFRelease(keyStr);
        }
    }

    // 读取 bool 属性
    private static bool GetBoolProperty(IntPtr dict, string key, bool defaultValue)
    {
        IntPtr keyStr = IntPtr.Zero;
        try
        {
            keyStr = CFStringCreateWithCString(IntPtr.Zero, key, kCFStringEncodingUTF8);
            if (keyStr == IntPtr.Zero) return defaultValue;

            var val = CFDictionaryGetValue(dict, keyStr);
            if (val == IntPtr.Zero) return defaultValue;

            return CFBooleanGetValue(val);
        }
        finally
        {
            if (keyStr != IntPtr.Zero) CFRelease(keyStr);
        }
    }

    private static unsafe DecodedImage? DrawSrgb(IntPtr image, int width, int height, int orientation)
    {
        if (!TryGetBgraBufferSize(width, height, out int stride, out int bytes)) return null;
        if (Symbols.Srgb == IntPtr.Zero) return null;
        var space = CGColorSpaceCreateWithName(Symbols.Srgb);
        if (space == IntPtr.Zero) return null;
        byte[]? pixels = null;
        try
        {
            pixels = ImageBufferPool.Rent(bytes);
            fixed (byte* address = pixels)
            {
                const uint bgraPremultiplied = (2u << 12) | 2u; // 32Little | PremultipliedFirst
                var context = CGBitmapContextCreate((IntPtr)address, (nuint)width, (nuint)height, 8,
                    (nuint)stride, space, bgraPremultiplied);
                if (context == IntPtr.Zero) return null;
                try
                {
                    // 池化内存可能仍有旧内容，透明像素也要整体覆盖。
                    const int kCGBlendModeCopy = 17;
                    CGContextSetBlendMode(context, kCGBlendModeCopy);
                    ApplyOrientationTransform(context, orientation, width, height);
                    bool swap = ImageOrientationMapping.SwapsAxes(orientation);
                    CGContextDrawImage(context, new CGRect(0, 0, swap ? height : width, swap ? width : height), image);
                }
                finally
                {
                    // CGContext 持有租用数组的指针，解除固定前必须释放。
                    CFRelease(context);
                }
            }

            var result = ImageBufferPool.CreateImage(pixels, width, height, stride, PixelEncoding.Bgra32, ImageColorSpace.Srgb);
            pixels = null;
            return result;
        }
        finally
        {
            ImageBufferPool.Return(pixels);
            CFRelease(space);
        }
    }

    // ==== Native interop (CoreFoundation / ImageIO / CoreGraphics) ====

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] buffer, nint bufLen, bool isDirectory);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cfTypeRef);

    // CFString / CFDictionary / CFNumber / CFBoolean
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, string str, uint encoding);
    private const uint kCFStringEncodingUTF8 = 0x08000100;

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDictionaryGetValue(IntPtr theDict, IntPtr key);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern bool CFNumberGetValue(IntPtr number, int theType, IntPtr valuePtr);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern bool CFBooleanGetValue(IntPtr boolean);

    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCreateWithURL(IntPtr url, IntPtr options);

    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCreateImageAtIndex(IntPtr isrc, nint index, IntPtr options);

    // 子采样缩略图
    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCreateThumbnailAtIndex(IntPtr isrc, nint index, IntPtr options);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFNumberCreate(IntPtr allocator, int theType, IntPtr valuePtr);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);

    // CFDataCreate / CGImageSourceCreateWithData
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCreateWithData(IntPtr data, IntPtr options);

    // 读取属性与计数
    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCopyPropertiesAtIndex(IntPtr isrc, nint index, IntPtr options);

    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern nint CGImageSourceGetCount(IntPtr isrc);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGImageGetWidth(IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGImageGetHeight(IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGColorSpaceCreateWithName(IntPtr name);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGBitmapContextCreate(
        IntPtr data,
        nuint width,
        nuint height,
        nuint bitsPerComponent,
        nuint bytesPerRow,
        IntPtr colorSpace,
        uint bitmapInfo);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextDrawImage(IntPtr c, CGRect rect, IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextSetBlendMode(IntPtr c, int blendMode);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextTranslateCTM(IntPtr c, double tx, double ty);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextRotateCTM(IntPtr c, double angle);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextScaleCTM(IntPtr c, double sx, double sy);

    // 基础结构体
    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint
    {
        public double X;
        public double Y;
        public CGPoint(double x, double y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGSize
    {
        public double Width;
        public double Height;
        public CGSize(double w, double h) { Width = w; Height = h; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public CGPoint Origin;
        public CGSize Size;
        public CGRect(double x, double y, double w, double h)
        {
            Origin = new CGPoint(x, y);
            Size = new CGSize(w, h);
        }
    }
}
