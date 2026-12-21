using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Foundation;
using PhotoViewer.Core.Decoding;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.iOS.Core;

[Preserve(AllMembers = true)]
public sealed class iOSHeifDecoder : IHeifDecoder
{
    public bool IsSupported => OperatingSystem.IsIOS();

    /// <summary>ImageIO 路径全部预旋转(全尺寸走 CTM、代理走 WithTransform),BitmapLoader 不再二次旋转。</summary>
    public bool OutputPreRotated => true;

    /// <summary>
    /// 解码 HEIF。maxSize = null 全分辨率;非空走编解码器级子采样(thumbnail API,省解码成本与瞬时峰值)。
    /// 路径不可用时回退内存字节源(iOS 沙盒/书签场景)。
    /// </summary>
    public async Task<DecodedImage?> DecodeAsync(IFileRef file, int? maxSize)
    {
        var (path, data) = await PreparePathOrDataAsync(file);
        if (maxSize.HasValue)
            return DecodeSubsampledWithImageIO(path, maxSize.Value, data,
                preferEmbedded: PreferEmbedded(file, maxSize.Value));
        return DecodeWithImageIO(path, null, data);
    }

    private const int EmbeddedThumbnailMaxSize = 512;
    private const int MaxDecodeDimension = 32768;
    private const long MaxDecodePixels = 200_000_000L;

    // SONY .HIF 内嵌小图无收益且画质有损,保持既有缩略图策略
    private static bool PreferEmbedded(IFileRef file, int maxSize)
        => maxSize <= EmbeddedThumbnailMaxSize && !file.Name.EndsWith(".hif", StringComparison.OrdinalIgnoreCase);

    /// <summary>代理图子采样解码:长边 ≤ maxSize,WithTransform=true 输出即显示朝向;preferEmbedded 时先试容器内嵌小图。</summary>
    internal static DecodedImage? DecodeSubsampledWithImageIO(string? path, int maxSize, byte[]? fileBytes = null, bool preferEmbedded = false)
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
                    Console.WriteLine($"ImageIO embedded thumbnail rejected: {ex.Message}");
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
            Console.WriteLine($"ImageIO subsampled decode failed: {ex.Message}");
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
        IntPtr colorSpace = IntPtr.Zero;
        IntPtr ctx = IntPtr.Zero;
        byte[]? buffer = null;

        try
        {
            options = CreateThumbnailOptions(maxSize, fromImageIfAbsent);
            if (options == IntPtr.Zero) return null;

            img = CGImageSourceCreateThumbnailAtIndex(src, 0, options);
            if (img == IntPtr.Zero) return null;

            var w = (int)CGImageGetWidth(img);
            var h = (int)CGImageGetHeight(img);
            if (!TryGetBgraBufferSize(w, h, out var bytesPerRow, out var totalBytes)) return null;

            // 输出即显示朝向(WithTransform 已由 ImageIO 应用):1:1 画入 BGRA 缓冲
            buffer = ImageBufferPool.Rent(totalBytes);
            if (buffer.Length < totalBytes) return null;

            unsafe
            {
                fixed (byte* p = buffer!)
                {
                    try
                    {
                        colorSpace = CGColorSpaceCreateDeviceRGB();
                        if (colorSpace == IntPtr.Zero) return null;

                        const int bitsPerComponent = 8;
                        const uint kCGBitmapByteOrder32Little = 2u << 12; // 0x2000
                        const uint kCGImageAlphaPremultipliedFirst = 2u;
                        uint bitmapInfo = kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst; // BGRA premultiplied

                        ctx = CGBitmapContextCreate((IntPtr)p, (nuint)w, (nuint)h, (nuint)bitsPerComponent,
                            (nuint)bytesPerRow, colorSpace, bitmapInfo);
                        if (ctx == IntPtr.Zero) return null;

                        CGContextSetBlendMode(ctx, (int)CoreGraphics.CGBlendMode.Copy);
                        CGContextDrawImage(ctx, new CGRect(0, 0, w, h), img);

                        var decoded = CreateBitmapFromBgraData(buffer!, w, h);
                        if (decoded != null) buffer = null; // 租约已移交
                        return decoded;
                    }
                    finally
                    {
                        // 上下文持有托管缓冲指针,必须在解除固定前释放
                        if (ctx != IntPtr.Zero)
                        {
                            CFRelease(ctx);
                            ctx = IntPtr.Zero;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ImageIO thumbnail decode failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (colorSpace != IntPtr.Zero) CFRelease(colorSpace);
            if (buffer != null) ImageBufferPool.Return(buffer);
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
            bool swaps = orientation is 5 or 6 or 7 or 8;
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
            IntPtr kFromImage = GetImageIOConstant(fromImageIfAbsent
                ? "kCGImageSourceCreateThumbnailFromImageIfAbsent"
                : "kCGImageSourceCreateThumbnailFromImageAlways");
            IntPtr kMaxPixelSize = GetImageIOConstant("kCGImageSourceThumbnailMaxPixelSize");
            IntPtr kWithTransform = GetImageIOConstant("kCGImageSourceCreateThumbnailWithTransform");
            IntPtr cfTrue = GetCFConstant("kCFBooleanTrue");
            if (kFromImage == IntPtr.Zero || kMaxPixelSize == IntPtr.Zero || kWithTransform == IntPtr.Zero || cfTrue == IntPtr.Zero)
                return IntPtr.Zero;

            // P/Invoke 全部显式指针化:mono 解释器对 ref/out 封送存在已证实的间歇崩溃风险(2026-10-13 真机 SIGSEGV)
            unsafe
            {
                num = CFNumberCreate(IntPtr.Zero, /*kCFNumberSInt32Type*/ 3, (IntPtr)(&maxSize));
            }
            if (num == IntPtr.Zero) return IntPtr.Zero;
            if (!TryGetCFTypeDictionaryCallBacks(out var keyCallBacks, out var valueCallBacks))
                return IntPtr.Zero;

            // 使用 CoreFoundation 标准回调:字典自动 retain/release 键与值,局部 num 释放后字典仍持有有效引用
            var keys = new[] { kFromImage, kMaxPixelSize, kWithTransform };
            var values = new[] { cfTrue, num, cfTrue };
            return CFDictionaryCreate(IntPtr.Zero, keys, values, 3, keyCallBacks, valueCallBacks);
        }
        finally
        {
            if (num != IntPtr.Zero) CFRelease(num);
        }
    }

    /// <summary>取 CoreFoundation 导出的 kCFTypeDictionaryKeyCallBacks / ValueCallBacks 结构体地址(直接导出符号,不做二次解引用)。</summary>
    private static bool TryGetCFTypeDictionaryCallBacks(out IntPtr keyCallBacks, out IntPtr valueCallBacks)
    {
        keyCallBacks = IntPtr.Zero;
        valueCallBacks = IntPtr.Zero;
        try
        {
            var lib = NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
            var keyAddr = NativeLibrary.GetExport(lib, "kCFTypeDictionaryKeyCallBacks");
            var valueAddr = NativeLibrary.GetExport(lib, "kCFTypeDictionaryValueCallBacks");
            if (keyAddr == IntPtr.Zero || valueAddr == IntPtr.Zero) return false;
            keyCallBacks = keyAddr;
            valueCallBacks = valueAddr;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetCFTypeDictionaryCallBacks failed: {ex.Message}");
            return false;
        }
    }

    private static IntPtr GetImageIOConstant(string name)
        => GetConstant("/System/Library/Frameworks/ImageIO.framework/ImageIO", name);

    private static IntPtr GetCFConstant(string name)
        => GetConstant("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", name);

    /// <summary>读框架导出的 CFStringRef/CFBooleanRef 常量(数据符号,需二次解引用)。</summary>
    private static IntPtr GetConstant(string libPath, string name)
    {
        try
        {
            var lib = NativeLibrary.Load(libPath);
            var addr = NativeLibrary.GetExport(lib, name);
            return Marshal.ReadIntPtr(addr);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetConstant({name}) failed: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    // 新增：获取可用路径或内存字节
    internal static async Task<(string? path, byte[]? data)> PreparePathOrDataAsync(IFileRef file)
    {
        try
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return (path, null);

            // 路径不可用 -> 内存读取
            await using var stream = await file.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            return (null, ms.ToArray());
        }
        catch
        {
            return (null, null);
        }
    }

    // 修改：支持 path 或 memory data
    internal static DecodedImage? DecodeWithImageIO(string? path, int? maxSize, byte[]? fileBytes = null)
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
            bool swapWH = OrientationSwapsWH(orientation);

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

            if (!TryGetBgraBufferSize(targetW, targetH, out var bytesPerRow, out var totalBytes)) return null;
            var buffer = ImageBufferPool.Rent(totalBytes);   // 缓冲池租用
            if (buffer.Length < totalBytes)
            {
                ImageBufferPool.Return(buffer);
                return null;
            }

            IntPtr colorSpace = IntPtr.Zero;
            IntPtr ctx = IntPtr.Zero;

            unsafe
            {
                fixed (byte* p = buffer)
                {
                    colorSpace = CGColorSpaceCreateDeviceRGB();
                    if (colorSpace == IntPtr.Zero)
                    {
                        ImageBufferPool.Return(buffer);
                        return null;
                    }

                    const int bitsPerComponent = 8;
                    const uint kCGBitmapByteOrder32Little = 2u << 12; // 0x2000
                    const uint kCGImageAlphaPremultipliedFirst = 2u;
                    uint bitmapInfo = kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst; // BGRA premultiplied

                    ctx = CGBitmapContextCreate((IntPtr)p, (nuint)targetW, (nuint)targetH, (nuint)bitsPerComponent,
                        (nuint)bytesPerRow, colorSpace, bitmapInfo);
                    if (ctx == IntPtr.Zero)
                    {
                        CFRelease(colorSpace);
                        ImageBufferPool.Return(buffer);
                        return null;
                    }

                    // 应用 EXIF 方向变换
                    CGContextSaveGState(ctx);
                    ApplyOrientationTransform(ctx, orientation, targetW, targetH);

                    // 90/270 度旋转后绘制矩形的宽高需要互换
                    var drawW = (swapWH ? targetH : targetW);
                    var drawH = (swapWH ? targetW : targetH);
                    var rect = new CGRect(0, 0, drawW, drawH);
                    CGContextDrawImage(ctx, rect, img);
                    CGContextRestoreGState(ctx);

                    // 释放与原生上下文/色彩空间的关联，避免 buffer 未固定情况下被访问
                    CFRelease(ctx);
                    CFRelease(colorSpace);
                    ctx = IntPtr.Zero;
                    colorSpace = IntPtr.Zero;
                }
            }

            return CreateBitmapFromBgraData(buffer, targetW, targetH);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ImageIO decode failed: {ex.Message}");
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

    // 根据 EXIF Orientation 判断是否交换宽高（90/270 度）
    private static bool OrientationSwapsWH(int orientation)
        => orientation == 5 || orientation == 6 || orientation == 7 || orientation == 8;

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

    // 对 CGContext 应用 EXIF Orientation 变换（1..8）
    private static void ApplyOrientationTransform(IntPtr ctx, int orientation, int canvasW, int canvasH)
    {
        const double PI = Math.PI;
        switch (orientation)
        {
            case 2: // 镜像水平
                CGContextTranslateCTM(ctx, canvasW, 0);
                CGContextScaleCTM(ctx, -1, 1);
                break;
            case 3: // 旋转 180
                CGContextTranslateCTM(ctx, canvasW, canvasH);
                CGContextRotateCTM(ctx, PI);
                break;
            case 4: // 镜像垂直
                CGContextTranslateCTM(ctx, 0, canvasH);
                CGContextScaleCTM(ctx, 1, -1);
                break;
            case 5: // 镜像水平 + 旋转 90 CW（transpose）
                // 先把坐标原点移到左上角（以宽为位移），再顺时针 90°，再镜像水平
                CGContextTranslateCTM(ctx, 0, canvasW);
                CGContextRotateCTM(ctx, -PI / 2);
                CGContextTranslateCTM(ctx, canvasW, 0);
                CGContextScaleCTM(ctx, -1, 1);
                break;
            case 6: // 旋转 90 CW
                // 注意顺时针应使用负角度，并按宽（canvasH 对应原图宽）在 Y 方向平移
                CGContextTranslateCTM(ctx, 0, canvasH);
                CGContextRotateCTM(ctx, -PI / 2);
                break;
            case 7: // 镜像水平 + 旋转 90 CCW（transverse）
                // 先沿 X 方向按高（canvasW 对应原图高）平移，再逆时针 90°，再镜像水平
                CGContextTranslateCTM(ctx, canvasW, 0);
                CGContextRotateCTM(ctx, PI / 2);
                CGContextTranslateCTM(ctx, canvasH, 0);
                CGContextScaleCTM(ctx, -1, 1);
                break;
            case 8: // 旋转 90 CCW
                // 逆时针用正角度，并按高（canvasW 对应原图高）在 X 方向平移
                CGContextTranslateCTM(ctx, canvasW, 0);
                CGContextRotateCTM(ctx, PI / 2);
                break;
            case 1:
            default:
                // 不变换
                break;
        }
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

    private static DecodedImage? CreateBitmapFromBgraData(byte[] bgraData, int width, int height)
    {
        try
        {
            var expected = (long)width * height * 4;
            if (bgraData.Length < expected) return null;
            // 缓冲为池化租用(调用方经 ImageBufferPool.Rent 取得),随图像租约归零经回调归还池
            return ImageBufferPool.CreateImage(bgraData, width, height, width * 4, PixelEncoding.Bgra32);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"CreateBitmapFromBgraData failed: {ex.Message}");
            return null;
        }
    }

    // ==== Native interop (CoreFoundation / ImageIO / CoreGraphics) ====

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] buffer, nint bufLen, bool isDirectory);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cfTypeRef);

    // 新增：CFString / CFDictionary / CFNumber / CFBoolean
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

    // 新增：CFDataCreate / CGImageSourceCreateWithData
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCreateWithData(IntPtr data, IntPtr options);

    // 新增：读取属性与计数
    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern IntPtr CGImageSourceCopyPropertiesAtIndex(IntPtr isrc, nint index, IntPtr options);

    [DllImport("/System/Library/Frameworks/ImageIO.framework/ImageIO")]
    private static extern nint CGImageSourceGetCount(IntPtr isrc);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGImageGetWidth(IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern nint CGImageGetHeight(IntPtr image);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern IntPtr CGColorSpaceCreateDeviceRGB();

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

    // 新增：CTM 变换
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextSaveGState(IntPtr c);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern void CGContextRestoreGState(IntPtr c);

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
