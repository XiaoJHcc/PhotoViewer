using System.Runtime.InteropServices;
using System.Text;

namespace PhotoViewer.Core.RawDevelop;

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

internal static class PvNative
{
    public const string LibraryName = "pvrawdevelop";

    public const int StatusOk = 0;
    public const int GpuDefault = 0;
    public const int GpuOff = 1;
    public const int GestureHeld = 0;
    public const int GestureReleased = 1;
    public const uint FrameFlagOnGpu = 1u;

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr pv_status_name(int status);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int pv_last_error_kind();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr pv_last_error_message();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint pv_last_error_message_len();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_context_create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dataDir,
        int gpuMode,
        out IntPtr outContext);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_context_destroy(IntPtr context);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_create(out IntPtr outCancel);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_request(IntPtr cancel);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_reset(IntPtr cancel);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_cancel_destroy(IntPtr cancel);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_open(
        IntPtr context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr cancel,
        out IntPtr outPhoto);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_destroy(IntPtr photo);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_get_parameter(
        IntPtr photo,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        out float outValue);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_set_parameter_gesture(
        IntPtr photo,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        float value,
        int gesture);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_release_gesture(IntPtr photo);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_undo(IntPtr photo, out int outChanged);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_redo(IntPtr photo, out int outChanged);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_can_undo(IntPtr photo, out int outValue);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_can_redo(IntPtr photo, out int outValue);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_uses_ai_denoise(IntPtr photo, out int outValue);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_image_decode_full(IntPtr photo, IntPtr cancel, out IntPtr outImage);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_image_destroy(IntPtr image);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_image_stats(IntPtr image, out uint outWidth, out uint outHeight);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_renderer_create(IntPtr context, out IntPtr outRenderer);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_renderer_destroy(IntPtr renderer);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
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

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_create(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string targetPath,
        ref PvExportOptions options,
        out IntPtr outExport);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_destroy(IntPtr export);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_run(
        IntPtr export,
        IntPtr photo,
        IntPtr image,
        IntPtr cancel,
        out uint outWidth,
        out uint outHeight);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_export_run_recipe_json(
        IntPtr export,
        IntPtr photo,
        IntPtr image,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string recipeJson,
        IntPtr cancel,
        out uint outWidth,
        out uint outHeight);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_apply_xmp(
        IntPtr photo,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text,
        int lenient,
        ref PvText outInfo);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_renderer_render_output_recipe_json(
        IntPtr renderer,
        IntPtr photo,
        IntPtr image,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string recipeJson,
        int viewKind,
        uint a0,
        uint a1,
        uint a2,
        uint a3,
        int outputSpec,
        IntPtr cancel,
        ref PvFrame outFrame);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_xmp_packet(IntPtr photo, ref PvText outText);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_photo_recipe_json(IntPtr photo, ref PvText outText);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int pv_text_free(ref PvText text);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int pv_frame_free(ref PvFrame frame);

    public static void EnsureOk(int status, string operation)
    {
        if (status != StatusOk) throw CreateException(status, operation);
    }

    public static RawDevelopEngineException CreateException(int status, string operation)
    {
        int kind = pv_last_error_kind();
        string detail = ReadLastErrorMessage();
        string statusName = StatusName(status);
        string message = string.IsNullOrEmpty(detail)
            ? $"{operation} failed with {statusName} ({status}), kind {kind}."
            : $"{operation} failed with {statusName} ({status}), kind {kind}: {detail}";
        return new RawDevelopEngineException(status, kind, statusName, message);
    }

    private static string StatusName(int status)
    {
        IntPtr ptr = pv_status_name(status);
        return ptr == IntPtr.Zero ? $"unknown({status})" : Marshal.PtrToStringUTF8(ptr) ?? $"unknown({status})";
    }

    private static string ReadLastErrorMessage()
    {
        nuint length = pv_last_error_message_len();
        IntPtr ptr = pv_last_error_message();
        if (ptr == IntPtr.Zero || length == 0) return string.Empty;
        if (length > 16 * 1024 * 1024) length = 16 * 1024 * 1024;
        var bytes = new byte[(int)length];
        Marshal.Copy(ptr, bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes);
    }

    public static byte[] ReadTextAndFree(ref PvText text)
    {
        try
        {
            if (text.Data == IntPtr.Zero || text.Len == 0) return Array.Empty<byte>();
            if (text.Len > int.MaxValue)
                throw new InvalidDataException($"Native pv_text length {text.Len} exceeds managed array limit.");
            var bytes = new byte[(int)text.Len];
            Marshal.Copy(text.Data, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            FreeTextNoThrow(ref text);
        }
    }

    public static void FreeTextNoThrow(ref PvText text)
    {
        if (text.Data != IntPtr.Zero) _ = pv_text_free(ref text);
    }

    public static void FreeFrameNoThrow(ref PvFrame frame)
    {
        if (frame.Data != IntPtr.Zero) _ = pv_frame_free(ref frame);
    }
}
