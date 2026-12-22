using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PhotoViewer.Core.Exif;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// <see cref="IRawDevelopEngine"/> 返回的原生照片会话实现。
/// 句柄创建顺序为 cancel → context → photo → image → renderer；<see cref="Dispose"/> 顺序为
/// 取消请求 → renderer → image → photo → context → cancel。
/// </summary>
/// <remarks>
/// 本类不做内部锁串行化：除 <see cref="CancelOutstanding"/> 可跨线程并发调用外，同一实例的全部方法（含 <see cref="ResetCancellation"/>）必须由调用方串行放到单一后台 worker（或串行队列）执行。
/// 工作方法不自动 reset 取消标志；调用方在下一项工作前显式调用 <see cref="ResetCancellation"/>。
/// <see cref="Dispose"/> 只发起非阻塞取消并销毁句柄，不等待 worker 在途调用结束；调用方须先停 worker 再释放。
/// </remarks>
public sealed class RawDevelopNativePhoto : IRawDevelopEnginePhoto
{
    private readonly string _rawFileName;
    private IntPtr _cancel;
    private IntPtr _context;
    private IntPtr _photo;
    private IntPtr _image;
    private IntPtr _renderer;
    private bool _disposed;

    private RawDevelopNativePhoto(string rawFileName)
    {
        _rawFileName = rawFileName;
    }

    internal static RawDevelopNativePhoto Open(
        string engineLocalPath,
        string? dataDirectory,
        bool useGpu,
        CancellationToken cancellationToken)
    {
        var session = new RawDevelopNativePhoto(Path.GetFileName(engineLocalPath));
        try
        {
            PvNative.EnsureOk(PvNative.pv_cancel_create(out session._cancel), "pv_cancel_create");
            PvNative.EnsureOk(PvNative.pv_cancel_reset(session._cancel), "pv_cancel_reset(open)");
            using (cancellationToken.Register(
                static state =>
                {
                    IntPtr cancelHandle = (IntPtr)state!;
                    _ = PvNative.pv_cancel_request(cancelHandle);
                },
                session._cancel))
            {
                PvNative.EnsureOk(
                    PvNative.pv_context_create(
                        string.IsNullOrEmpty(dataDirectory) ? null : dataDirectory,
                        useGpu ? PvNative.GpuDefault : PvNative.GpuOff,
                        out session._context),
                    "pv_context_create");
                PvNative.EnsureOk(
                    PvNative.pv_photo_open(session._context, engineLocalPath, session._cancel, out session._photo),
                    "pv_photo_open");
                PvNative.EnsureOk(
                    PvNative.pv_image_decode_full(session._photo, session._cancel, out session._image),
                    "pv_image_decode_full");
                PvNative.EnsureOk(
                    PvNative.pv_renderer_create(session._context, out session._renderer),
                    "pv_renderer_create");
            }
            return session;
        }
        catch
        {
            session.DisposeCore();
            throw;
        }
    }

    public uint ImageWidth
    {
        get
        {
            EnsureNotDisposed();
            ReadImageStats(out uint width, out _);
            return width;
        }
    }

    public uint ImageHeight
    {
        get
        {
            EnsureNotDisposed();
            ReadImageStats(out _, out uint height);
            return height;
        }
    }

    public bool CanUndo
    {
        get
        {
            EnsureNotDisposed();
            PvNative.EnsureOk(PvNative.pv_photo_can_undo(_photo, out int value), "pv_photo_can_undo");
            return value != 0;
        }
    }

    public bool CanRedo
    {
        get
        {
            EnsureNotDisposed();
            PvNative.EnsureOk(PvNative.pv_photo_can_redo(_photo, out int value), "pv_photo_can_redo");
            return value != 0;
        }
    }

    public bool UsesAiDenoise
    {
        get
        {
            EnsureNotDisposed();
            PvNative.EnsureOk(PvNative.pv_photo_uses_ai_denoise(_photo, out int value), "pv_photo_uses_ai_denoise");
            return value != 0;
        }
    }

    public void CancelOutstanding()
    {
        IntPtr cancel = _cancel;
        if (cancel != IntPtr.Zero) _ = PvNative.pv_cancel_request(cancel);
    }

    public RawDevelopApplyResult ApplyXmp(string packet, bool lenient)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(packet);

        var info = new PvText();
        int status = PvNative.pv_photo_apply_xmp(_photo, null, packet, lenient ? 1 : 0, ref info);
        if (status != PvNative.StatusOk)
        {
            var failure = PvNative.CreateException(status, "pv_photo_apply_xmp");
            PvNative.FreeTextNoThrow(ref info);
            throw failure;
        }

        byte[] infoBytes = PvNative.ReadTextAndFree(ref info);
        using var document = JsonDocument.Parse(infoBytes);
        JsonElement root = document.RootElement;
        return new RawDevelopApplyResult(
            ReadStringArray(root, "skipped"),
            ReadStringArray(root, "warnings"),
            root.TryGetProperty("substitute", out JsonElement substitute) &&
            substitute.ValueKind == JsonValueKind.String
                ? substitute.GetString()
                : null);
    }

    public RawDevelopRecipeSnapshot GetRecipeSnapshot()
    {
        EnsureNotDisposed();
        byte[] packetBytes = ReadTextFromNative(
            (IntPtr target, ref PvText text) => PvNative.pv_photo_xmp_packet(target, ref text),
            "pv_photo_xmp_packet");
        byte[] recipeJsonBytes = ReadTextFromNative(
            (IntPtr target, ref PvText text) => PvNative.pv_photo_recipe_json(target, ref text),
            "pv_photo_recipe_json");
        string recipeJson = Encoding.UTF8.GetString(recipeJsonBytes);
        if (string.IsNullOrWhiteSpace(recipeJson))
            throw new InvalidDataException("pv_photo_recipe_json returned an empty recipe JSON string.");

        var edits = XmpDevelopScalarReader.ReadEdits(packetBytes);
        _ = XmpDevelopScalarReader.TryReadBaseline(packetBytes, _rawFileName, out XmpDevelopBaseline? baseline);
        return new RawDevelopRecipeSnapshot(packetBytes, edits, baseline, recipeJson);
    }

    public float GetParameter(string name)
    {
        EnsureNotDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        PvNative.EnsureOk(PvNative.pv_photo_get_parameter(_photo, name, out float value), "pv_photo_get_parameter");
        return value;
    }

    public void SetParameter(string name, float value, bool held)
    {
        EnsureNotDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        PvNative.EnsureOk(
            PvNative.pv_photo_set_parameter_gesture(
                _photo,
                name,
                value,
                held ? PvNative.GestureHeld : PvNative.GestureReleased),
            "pv_photo_set_parameter_gesture");
    }

    public void ReleaseGesture()
    {
        EnsureNotDisposed();
        PvNative.EnsureOk(PvNative.pv_photo_release_gesture(_photo), "pv_photo_release_gesture");
    }

    public bool Undo()
    {
        EnsureNotDisposed();
        PvNative.EnsureOk(PvNative.pv_photo_undo(_photo, out int changed), "pv_photo_undo");
        return changed != 0;
    }

    public bool Redo()
    {
        EnsureNotDisposed();
        PvNative.EnsureOk(PvNative.pv_photo_redo(_photo, out int changed), "pv_photo_redo");
        return changed != 0;
    }

    public RawDevelopFrame Render(RawDevelopView view, RawDevelopRenderOutputSpec spec)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(view);
        ValidateSpec(spec);
        EnsureRenderer();
        var (viewKind, a0, a1, a2, a3) = view.ToNative();

        return RenderCore(
            "pv_renderer_render_output",
            (ref PvFrame frame) => PvNative.pv_renderer_render_output(
                _renderer, _photo, _image, viewKind, a0, a1, a2, a3, (int)spec, _cancel, ref frame));
    }

    public RawDevelopFrame RenderSnapshot(RawDevelopRecipeSnapshot snapshot, RawDevelopView view, RawDevelopRenderOutputSpec spec)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.RecipeJson);
        ArgumentNullException.ThrowIfNull(view);
        ValidateSpec(spec);
        EnsureRenderer();
        string recipeJson = snapshot.RecipeJson;
        var (viewKind, a0, a1, a2, a3) = view.ToNative();

        return RenderCore(
            "pv_renderer_render_output_recipe_json",
            (ref PvFrame frame) => PvNative.pv_renderer_render_output_recipe_json(
                _renderer, _photo, _image, recipeJson, viewKind, a0, a1, a2, a3, (int)spec, _cancel, ref frame));
    }

    public RawDevelopExportResult Export(string target, RawDevelopExportOptions options)
    {
        EnsureNotDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(options);

        return RunExport(
            target,
            options,
            (IntPtr export, out uint width, out uint height) =>
                PvNative.pv_export_run(export, _photo, _image, _cancel, out width, out height),
            "pv_export_run");
    }

    public RawDevelopExportResult ExportSnapshot(
        RawDevelopRecipeSnapshot snapshot,
        string target,
        RawDevelopExportOptions options)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.RecipeJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(options);

        string recipeJson = snapshot.RecipeJson;
        return RunExport(
            target,
            options,
            (IntPtr export, out uint width, out uint height) =>
                PvNative.pv_export_run_recipe_json(export, _photo, _image, recipeJson, _cancel, out width, out height),
            "pv_export_run_recipe_json");
    }

    public void DropRenderer()
    {
        EnsureNotDisposed();
        if (_renderer == IntPtr.Zero) return;
        IntPtr handle = _renderer;
        _renderer = IntPtr.Zero;
        PvNative.EnsureOk(PvNative.pv_renderer_destroy(handle), "pv_renderer_destroy(DropRenderer)");
    }

    public void Dispose()
    {
        if (_disposed) return;
        DisposeCore();
        GC.SuppressFinalize(this);
    }

    private void DisposeCore()
    {
        _disposed = true;

        if (_cancel != IntPtr.Zero) _ = PvNative.pv_cancel_request(_cancel);

        if (_renderer != IntPtr.Zero)
        {
            _ = PvNative.pv_renderer_destroy(_renderer);
            _renderer = IntPtr.Zero;
        }
        if (_image != IntPtr.Zero)
        {
            _ = PvNative.pv_image_destroy(_image);
            _image = IntPtr.Zero;
        }
        if (_photo != IntPtr.Zero)
        {
            _ = PvNative.pv_photo_destroy(_photo);
            _photo = IntPtr.Zero;
        }
        if (_context != IntPtr.Zero)
        {
            _ = PvNative.pv_context_destroy(_context);
            _context = IntPtr.Zero;
        }
        if (_cancel != IntPtr.Zero)
        {
            _ = PvNative.pv_cancel_destroy(_cancel);
            _cancel = IntPtr.Zero;
        }
    }

    private delegate int RenderNativeCall(ref PvFrame frame);

    private delegate int TextNativeCall(IntPtr photo, ref PvText text);

    private delegate int ExportNativeCall(IntPtr export, out uint width, out uint height);

    private RawDevelopExportResult RunExport(
        string target,
        RawDevelopExportOptions options,
        ExportNativeCall run,
        string operation)
    {
        var nativeOptions = new PvExportOptions
        {
            Format = (int)options.Format,
            Quality = (uint)options.Quality,
            LongEdge = options.LongEdge,
            Replace = options.Replace ? 1 : 0,
            Capture = options.CaptureMetadata ? 1 : 0,
            Develop = options.DevelopMetadata ? 1 : 0,
        };

        PvNative.EnsureOk(
            PvNative.pv_export_create(target, ref nativeOptions, out IntPtr export),
            "pv_export_create");
        try
        {
            PvNative.EnsureOk(run(export, out uint width, out uint height), operation);
            return new RawDevelopExportResult(width, height);
        }
        finally
        {
            if (export != IntPtr.Zero) _ = PvNative.pv_export_destroy(export);
        }
    }

    public void ResetCancellation()
    {
        EnsureNotDisposed();
        if (_cancel != IntPtr.Zero)
            PvNative.EnsureOk(PvNative.pv_cancel_reset(_cancel), "pv_cancel_reset");
    }

    private void ReadImageStats(out uint width, out uint height)
    {
        PvNative.EnsureOk(PvNative.pv_image_stats(_image, out width, out height), "pv_image_stats");
    }

    private static void ValidateSpec(RawDevelopRenderOutputSpec spec)
    {
        if (spec is not (RawDevelopRenderOutputSpec.LinearScRgbRgba16Float or
                        RawDevelopRenderOutputSpec.DisplayP3Rgba16Float or
                        RawDevelopRenderOutputSpec.DisplayP3Rgb16))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), spec, null);
        }
    }

    private void EnsureRenderer()
    {
        if (_renderer == IntPtr.Zero)
            PvNative.EnsureOk(PvNative.pv_renderer_create(_context, out _renderer), "pv_renderer_create(lazy)");
    }

    private byte[] ReadTextFromNative(TextNativeCall call, string operation)
    {
        var text = new PvText();
        int status = call(_photo, ref text);
        if (status != PvNative.StatusOk)
        {
            var failure = PvNative.CreateException(status, operation);
            PvNative.FreeTextNoThrow(ref text);
            throw failure;
        }

        return PvNative.ReadTextAndFree(ref text);
    }

    private static RawDevelopFrame RenderCore(string operation, RenderNativeCall call)
    {
        var frame = new PvFrame();
        int status = call(ref frame);
        if (status != PvNative.StatusOk)
        {
            var failure = PvNative.CreateException(status, operation);
            PvNative.FreeFrameNoThrow(ref frame);
            throw failure;
        }

        try
        {
            uint width = frame.Width;
            uint height = frame.Height;
            uint channels = frame.Channels;
            var sampleFormat = (PvSampleFormat)frame.SampleFormat;
            if (sampleFormat is not (PvSampleFormat.U8 or PvSampleFormat.U16 or PvSampleFormat.F16Bits))
                throw new InvalidDataException($"Native frame returned unsupported sample_format {frame.SampleFormat}.");

            long expectedSamples = checked((long)width * height * channels);
            if (frame.Len != (ulong)expectedSamples)
                throw new InvalidDataException($"Native frame sample count {frame.Len} differs from geometry {expectedSamples}.");

            int bytesPerSample = sampleFormat == PvSampleFormat.U8 ? 1 : 2;
            long byteLength = checked(expectedSamples * bytesPerSample);
            if (byteLength > int.MaxValue)
                throw new InvalidDataException($"Native frame byte length {byteLength} exceeds managed array limit.");

            var pixels = new byte[(int)byteLength];
            if (pixels.Length > 0)
            {
                if (frame.Data == IntPtr.Zero)
                    throw new InvalidDataException("Native frame succeeded with NULL data pointer.");
                Marshal.Copy(frame.Data, pixels, 0, pixels.Length);
            }

            bool onGpu = (frame.Flags & PvNative.FrameFlagOnGpu) != 0;
            var result = new RawDevelopFrame(width, height, channels, sampleFormat, onGpu, pixels);
            PvNative.EnsureOk(PvNative.pv_frame_free(ref frame), "pv_frame_free");
            return result;
        }
        finally
        {
            PvNative.FreeFrameNoThrow(ref frame);
        }
    }

    private void EnsureNotDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static string[] ReadStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement element) ||
            element.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var values = new List<string>();
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) values.Add(item.GetString() ?? string.Empty);
        }
        return values.ToArray();
    }
}
