using System.Runtime.InteropServices;
using System.Text;

namespace RawDevelopNativeCheck;

internal static class PvAbi
{
    public const string LibraryName = "pvrawdevelop";

    public const int StatusOk = 0;
    public const int StatusCancelled = 1;
    public const int StatusInvalidArgument = 2;
    public const int StatusInvalidHandle = 3;
    public const int StatusPanic = 10;

    public const int ErrorKindPanic = 15;

    public const int GpuDefault = 0;
    public const int GpuOff = 1;

    public const int ExportJpeg = 0;
    public const int ExportTiff = 1;

    public const int RenderOutputLinearScRgbRgba16Float = 0;
    public const int RenderOutputDisplayP3Rgba16Float = 1;
    public const int RenderOutputDisplayP3Rgb16 = 2;
    public const int ViewFit = 0;
    public const int SampleU16 = 1;
    public const int SampleF16Bits = 2;

    public const uint FrameFlagOnGpu = 1u;

    public const uint VersionExpected = 1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PvFrame
{
    public IntPtr Data;
    public uint Width;
    public uint Height;
    public uint Channels;
    public uint SampleFormat;
    public ulong Len;
    public ulong Capacity;
    public uint Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PvText
{
    public IntPtr Data;
    public nuint Len;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PvExportOptions
{
    public int Format;
    public uint Quality;
    public uint LongEdge;
    public int Replace;
    public int Capture;
    public int Develop;
}

internal static unsafe class NativeMethods
{
    private static IntPtr s_libraryHandle;
    private static int s_resolverInstalled;

    public static IntPtr LibraryHandle => s_libraryHandle;

    public static void LoadLibrary(string libraryPath)
    {
        var fullPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("pvrawdevelop dynamic library was not found.", fullPath);
        }

        s_libraryHandle = NativeLibrary.Load(fullPath);
        if (Interlocked.Exchange(ref s_resolverInstalled, 1) == 0)
        {
            NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, static (name, _, _) =>
                name == PvAbi.LibraryName && s_libraryHandle != IntPtr.Zero
                    ? s_libraryHandle
                    : IntPtr.Zero);
        }
    }

    public static bool HasTestPanicExport() =>
        s_libraryHandle != IntPtr.Zero &&
        NativeLibrary.TryGetExport(s_libraryHandle, "pv_test_panic", out _);

    public static string StatusName(int status)
    {
        var ptr = pv_status_name(status);
        return ptr == IntPtr.Zero ? $"unknown({status})" : Marshal.PtrToStringUTF8(ptr) ?? $"unknown({status})";
    }

    public static string LastErrorMessage()
    {
        var length = pv_last_error_message_len();
        var ptr = pv_last_error_message();
        if (ptr == IntPtr.Zero || length == 0) return string.Empty;
        if (length > 1024 * 1024) length = 1024 * 1024;
        var bytes = new byte[(int)length];
        Marshal.Copy(ptr, bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes);
    }

    public static string DescribeStatus(int status) =>
        $"{status} ({StatusName(status)}): {LastErrorMessage()}";

    public static void EnsureOk(int status, string operation)
    {
        if (status != PvAbi.StatusOk)
        {
            throw new InvalidOperationException($"{operation} failed with {DescribeStatus(status)}");
        }
    }

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint pv_version();

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr pv_status_name(int status);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_last_error_status();

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_last_error_kind();

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr pv_last_error_message();

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint pv_last_error_message_len();

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_test_panic();

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_context_create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dataDir,
        int gpuMode,
        out IntPtr outContext);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_context_destroy(IntPtr context);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_create(out IntPtr outCancel);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_request(IntPtr cancel);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_is_cancelled(IntPtr cancel, out int outValue);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_destroy(IntPtr cancel);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_open(
        IntPtr context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr cancel,
        out IntPtr outPhoto);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_destroy(IntPtr photo);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_get_parameter(
        IntPtr photo,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        out float outValue);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_set_parameter(
        IntPtr photo,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        float value);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_image_decode_full(IntPtr photo, IntPtr cancel, out IntPtr outImage);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_image_destroy(IntPtr image);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_renderer_create(IntPtr context, out IntPtr outRenderer);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_renderer_destroy(IntPtr renderer);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_renderer_render_output(
        IntPtr renderer,
        IntPtr photo,
        IntPtr image,
        int viewKind,
        uint a0,
        uint a1,
        uint a2,
        uint a3,
        int outputSpec,
        IntPtr cancel,
        ref PvFrame outFrame);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string targetPath,
        ref PvExportOptions options,
        out IntPtr outExport);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_destroy(IntPtr export);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_run(
        IntPtr export,
        IntPtr photo,
        IntPtr image,
        IntPtr cancel,
        out uint outWidth,
        out uint outHeight);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_apply_xmp(
        IntPtr photo,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text,
        int lenient,
        ref PvText outInfo);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_xmp_packet(IntPtr photo, ref PvText outText);

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_text_free(ref PvText text);

    public static byte[] ReadTextBytes(in PvText text)
    {
        if (text.Data == IntPtr.Zero || text.Len == 0) return Array.Empty<byte>();
        var bytes = new byte[(int)text.Len];
        Marshal.Copy(text.Data, bytes, 0, bytes.Length);
        return bytes;
    }

    public static void FreeText(ref PvText text)
    {
        if (text.Data == IntPtr.Zero) return;
        EnsureOk(pv_text_free(ref text), "pv_text_free");
        if (text.Data != IntPtr.Zero || text.Len != 0)
        {
            throw new InvalidOperationException("pv_text_free did not zero the caller pv_text struct.");
        }
    }

    [DllImport(PvAbi.LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_frame_free(ref PvFrame frame);
}
