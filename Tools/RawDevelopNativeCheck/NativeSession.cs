namespace RawDevelopNativeCheck;

internal sealed record HandleDestroyRecord(string Kind, int FirstStatus, int RepeatStatus);

internal sealed record TeardownReport(
    IReadOnlyList<string> Steps,
    IReadOnlyList<HandleDestroyRecord> DestroyedHandles,
    IReadOnlyList<string> Issues);

/// <summary>
/// Owns one native session. Handles are released in the ABI contract order:
/// cancel request, renderer, image, frame, export/photo, context, cancel.
/// </summary>
internal sealed class NativeSession : IDisposable
{
    private PvFrame _activeFrame;
    private bool _hasActiveFrame;
    private TeardownReport? _teardownReport;

    public IntPtr Cancel { get; private set; }
    public IntPtr Context { get; private set; }
    public IntPtr Photo { get; private set; }
    public IntPtr Image { get; private set; }
    public IntPtr Renderer { get; private set; }
    public List<IntPtr> Exports { get; } = new();

    private NativeSession()
    {
    }

    public static NativeSession Open(string? dataDir, int gpuMode)
    {
        var session = new NativeSession();
        try
        {
            NativeMethods.EnsureOk(NativeMethods.pv_cancel_create(out var cancel), "pv_cancel_create");
            session.Cancel = cancel;
            NativeMethods.EnsureOk(
                NativeMethods.pv_context_create(dataDir, gpuMode, out var context),
                "pv_context_create");
            session.Context = context;
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public void OpenPhoto(string arwPath, bool decodeFull, bool createRenderer)
    {
        EnsureAlive();
        NativeMethods.EnsureOk(
            NativeMethods.pv_photo_open(Context, arwPath, Cancel, out var photo),
            "pv_photo_open");
        Photo = photo;

        if (decodeFull)
        {
            NativeMethods.EnsureOk(
                NativeMethods.pv_image_decode_full(Photo, Cancel, out var image),
                "pv_image_decode_full");
            Image = image;
        }

        if (createRenderer)
        {
            NativeMethods.EnsureOk(
                NativeMethods.pv_renderer_create(Context, out var renderer),
                "pv_renderer_create");
            Renderer = renderer;
        }
    }

    public IntPtr CreateExport(string targetPath, in PvExportOptions options)
    {
        EnsureAlive();
        var mutableOptions = options;
        NativeMethods.EnsureOk(
            NativeMethods.pv_export_create(targetPath, ref mutableOptions, out var export),
            "pv_export_create");
        Exports.Add(export);
        return export;
    }

    public PvFrame RenderOutput(uint longEdge, int outputSpec)
    {
        EnsureAlive();
        FreeActiveFrame();
        var frame = new PvFrame();
        var status = NativeMethods.pv_renderer_render_output(
            Renderer,
            Photo,
            Image,
            PvAbi.ViewFit,
            longEdge,
            0,
            0,
            0,
            outputSpec,
            Cancel,
            ref frame);

        if (status != PvAbi.StatusOk)
        {
            throw new InvalidOperationException(
                $"pv_renderer_render_output(Fit {longEdge}, spec {outputSpec}) failed with {NativeMethods.DescribeStatus(status)}");
        }

        _activeFrame = frame;
        _hasActiveFrame = true;
        return frame;
    }

    public void FreeActiveFrame()
    {
        if (!_hasActiveFrame) return;
        var status = NativeMethods.pv_frame_free(ref _activeFrame);
        _activeFrame = default;
        _hasActiveFrame = false;
        NativeMethods.EnsureOk(status, "pv_frame_free");
    }

    public string ApplyXmp(string sidecarPath, string xmpXml, int lenient)
    {
        EnsureAlive();
        var info = new PvText();
        try
        {
            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_apply_xmp(Photo, sidecarPath, xmpXml, lenient, ref info),
                "pv_photo_apply_xmp");
            return System.Text.Encoding.UTF8.GetString(NativeMethods.ReadTextBytes(info));
        }
        finally
        {
            NativeMethods.FreeText(ref info);
        }
    }

    public byte[] GetXmpPacketBytes()
    {
        EnsureAlive();
        var text = new PvText();
        try
        {
            NativeMethods.EnsureOk(NativeMethods.pv_photo_xmp_packet(Photo, ref text), "pv_photo_xmp_packet");
            return NativeMethods.ReadTextBytes(text);
        }
        finally
        {
            NativeMethods.FreeText(ref text);
        }
    }

    public TeardownReport Teardown()
    {
        if (_teardownReport is not null) return _teardownReport;

        var steps = new List<string>();
        var destroyed = new List<HandleDestroyRecord>();
        var issues = new List<string>();

        if (Cancel != IntPtr.Zero)
        {
            var requestStatus = NativeMethods.pv_cancel_request(Cancel);
            steps.Add("cancel_request");
            if (requestStatus != PvAbi.StatusOk)
            {
                issues.Add($"pv_cancel_request returned {requestStatus}");
            }
        }

        var renderer = Renderer;
        Renderer = IntPtr.Zero;
        if (renderer != IntPtr.Zero)
        {
            var pointer = renderer;
            var first = NativeMethods.pv_renderer_destroy(pointer);
            var repeat = NativeMethods.pv_renderer_destroy(pointer);
            destroyed.Add(new HandleDestroyRecord("renderer", first, repeat));
            steps.Add("renderer");
            if (first != PvAbi.StatusOk) issues.Add($"renderer destroy returned {first}");
            if (repeat != PvAbi.StatusInvalidHandle) issues.Add($"renderer repeat destroy returned {repeat}");
        }

        var image = Image;
        Image = IntPtr.Zero;
        if (image != IntPtr.Zero)
        {
            var first = NativeMethods.pv_image_destroy(image);
            var repeat = NativeMethods.pv_image_destroy(image);
            destroyed.Add(new HandleDestroyRecord("image", first, repeat));
            steps.Add("image");
            if (first != PvAbi.StatusOk) issues.Add($"image destroy returned {first}");
            if (repeat != PvAbi.StatusInvalidHandle) issues.Add($"image repeat destroy returned {repeat}");
        }

        if (_hasActiveFrame)
        {
            var status = NativeMethods.pv_frame_free(ref _activeFrame);
            _activeFrame = default;
            _hasActiveFrame = false;
            steps.Add("frame");
            if (status != PvAbi.StatusOk) issues.Add($"pending pv_frame_free returned {status}");
        }

        foreach (var export in Exports)
        {
            var first = NativeMethods.pv_export_destroy(export);
            var repeat = NativeMethods.pv_export_destroy(export);
            destroyed.Add(new HandleDestroyRecord("export", first, repeat));
            steps.Add("export");
            if (first != PvAbi.StatusOk) issues.Add($"export destroy returned {first}");
            if (repeat != PvAbi.StatusInvalidHandle) issues.Add($"export repeat destroy returned {repeat}");
        }
        Exports.Clear();

        var photo = Photo;
        Photo = IntPtr.Zero;
        if (photo != IntPtr.Zero)
        {
            var first = NativeMethods.pv_photo_destroy(photo);
            var repeat = NativeMethods.pv_photo_destroy(photo);
            destroyed.Add(new HandleDestroyRecord("photo", first, repeat));
            steps.Add("photo");
            if (first != PvAbi.StatusOk) issues.Add($"photo destroy returned {first}");
            if (repeat != PvAbi.StatusInvalidHandle) issues.Add($"photo repeat destroy returned {repeat}");
        }

        var context = Context;
        Context = IntPtr.Zero;
        if (context != IntPtr.Zero)
        {
            var first = NativeMethods.pv_context_destroy(context);
            var repeat = NativeMethods.pv_context_destroy(context);
            destroyed.Add(new HandleDestroyRecord("context", first, repeat));
            steps.Add("context");
            if (first != PvAbi.StatusOk) issues.Add($"context destroy returned {first}");
            if (repeat != PvAbi.StatusInvalidHandle) issues.Add($"context repeat destroy returned {repeat}");
        }

        var cancel = Cancel;
        Cancel = IntPtr.Zero;
        if (cancel != IntPtr.Zero)
        {
            var first = NativeMethods.pv_cancel_destroy(cancel);
            var repeat = NativeMethods.pv_cancel_destroy(cancel);
            destroyed.Add(new HandleDestroyRecord("cancel", first, repeat));
            steps.Add("cancel");
            if (first != PvAbi.StatusOk) issues.Add($"cancel destroy returned {first}");
            if (repeat != PvAbi.StatusInvalidHandle) issues.Add($"cancel repeat destroy returned {repeat}");
        }

        _teardownReport = new TeardownReport(steps, destroyed, issues);
        return _teardownReport;
    }

    public void Dispose()
    {
        Teardown();
        GC.SuppressFinalize(this);
    }

    private void EnsureAlive()
    {
        if (_teardownReport is not null)
        {
            throw new ObjectDisposedException(nameof(NativeSession));
        }
    }
}
