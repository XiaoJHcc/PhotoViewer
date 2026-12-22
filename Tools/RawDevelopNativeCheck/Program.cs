using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using PhotoViewer.Apple;

namespace RawDevelopNativeCheck;

internal sealed class CheckAccumulator(string name)
{
    public string Name { get; } = name;
    public List<string> Failures { get; } = new();
    public Dictionary<string, object?> Metrics { get; } = new();
    public bool Passed => Failures.Count == 0;

    public void Assert(bool condition, string failureMessage)
    {
        if (!condition) Failures.Add(failureMessage);
    }

    public void Fail(string message) => Failures.Add(message);
}

internal static class Program
{
    private const float HotSliderMedianLimitMs = 50.0f;
    private const double PixelMeanAbsLimit = 1e-3;
    private const double PixelMaxAbsLimit = 1e-3;
    private const long MemoryDeltaLimitBytes = 50L * 1024 * 1024;
    private const int HotSliderSamples = 7;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == ManagedEngineCheck.ExternalResolverProbeArgument)
        {
            return ManagedEngineCheck.RunExternalResolverProbe(args[1]);
        }

        if (args.Length != 3)
        {
            Console.Error.WriteLine(
                "Usage: dotnet run --project Tools/RawDevelopNativeCheck -c Release -- <dylib> <ARW> <output-dir>");
            return 2;
        }

        var libraryPath = Path.GetFullPath(args[0]);
        var arwPath = Path.GetFullPath(args[1]);
        var outputRoot = Path.GetFullPath(args[2]);

        string? sourceHashBefore;
        string workDir;
        string jpegPath;
        string tiffPath;
        string jsonPath;
        try
        {
            if (!File.Exists(arwPath))
            {
                throw new FileNotFoundException("ARW fixture was not found.", arwPath);
            }

            jpegPath = Path.GetFullPath(Path.Combine(outputRoot, "export-512.jpg"));
            tiffPath = Path.GetFullPath(Path.Combine(outputRoot, "export-512.tif"));
            jsonPath = Path.GetFullPath(Path.Combine(outputRoot, "summary.json"));

            if (SamePath(arwPath, jpegPath) || SamePath(arwPath, tiffPath) || SamePath(arwPath, jsonPath))
            {
                throw new InvalidOperationException("Source ARW path must not equal an export or summary target.");
            }

            var legacyWorkDir = Path.Combine(outputRoot, "work");
            if (IsUnderDirectory(arwPath, legacyWorkDir))
            {
                throw new InvalidOperationException("Source ARW must not be located in a tool work directory.");
            }

            workDir = Path.Combine(outputRoot, "work-" + Guid.NewGuid().ToString("N"));
            if (IsUnderDirectory(arwPath, workDir))
            {
                throw new InvalidOperationException("Source ARW is inside the session work directory; refusing to run.");
            }

            sourceHashBefore = Sha256Hex(arwPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] preflight_refused: {ex.Message}");
            return 1;
        }

        Directory.CreateDirectory(outputRoot);
        Directory.CreateDirectory(workDir);

        var results = new List<CheckAccumulator>();
        string? sourceHashAfter = null;
        string? fatalError = null;

        try
        {
            NativeMethods.LoadLibrary(libraryPath);
            if (!NativeMethods.HasTestPanicExport())
            {
                throw new InvalidOperationException(
                    "Loaded library does not export pv_test_panic; build with --features test-panic.");
            }

            results.Add(RunSafely("1_panic_and_handles", () => CheckPanicAndHandles()));
            results.Add(RunSafely("2_gpu_decode_and_linear_render", () => CheckGpuRender(arwPath)));
            results.Add(RunSafely("3_cpu_gpu_pixel_parity", () => CheckCpuGpuParity(arwPath)));
            results.Add(RunSafely("4_hot_slider_latency", () => CheckHotSlider(arwPath)));
            results.Add(RunSafely("5_export_jpeg_and_tiff", () => CheckExports(arwPath, jpegPath, tiffPath)));
            results.Add(RunSafely("6_teardown_order_and_double_destroy", () => CheckTeardownOrder(arwPath, workDir)));
            results.Add(RunSafely("7_memory_footprint", () => CheckMemoryFootprint(arwPath)));
            results.Add(await RunSafelyAsync("8_xmp_sidecar_closed_loop", () => XmpClosedLoopCheck.RunAsync(arwPath, outputRoot)).ConfigureAwait(false));
            results.Add(RunSafely("9_managed_engine_closed_loop", () => ManagedEngineCheck.Run(arwPath, libraryPath, outputRoot)));
            results.Add(await RunSafelyAsync("10_managed_session_closed_loop", () => ManagedSessionCheck.RunAsync(arwPath, libraryPath, outputRoot)).ConfigureAwait(false));

            sourceHashAfter = Sha256Hex(arwPath);
        }
        catch (Exception ex)
        {
            fatalError = ex.ToString();
            var fatal = new CheckAccumulator("fatal_exception");
            fatal.Fail(ex.Message);
            results.Add(fatal);
            if (File.Exists(arwPath))
            {
                sourceHashAfter = Sha256Hex(arwPath);
            }
        }

        var sourceUnchanged = sourceHashBefore is not null && sourceHashBefore == sourceHashAfter;
        if (!sourceUnchanged)
        {
            var integrity = new CheckAccumulator("source_arw_integrity");
            integrity.Fail($"Source ARW changed (before={sourceHashBefore ?? "n/a"}, after={sourceHashAfter ?? "n/a"}).");
            results.Add(integrity);
        }

        var allPassed = results.All(r => r.Passed) && fatalError is null;
        var summary = new Dictionary<string, object?>
        {
            ["passed"] = allPassed,
            ["libraryPath"] = libraryPath,
            ["arwPath"] = arwPath,
            ["outputDirectory"] = outputRoot,
            ["sourceSha256Before"] = sourceHashBefore,
            ["sourceSha256After"] = sourceHashAfter,
            ["sourceUnchanged"] = sourceUnchanged,
            ["fatalError"] = fatalError,
            ["hotSliderLatency"] = FindMetric(results, "4_hot_slider_latency", "hotSlider"),
            ["pixelError"] = FindMetric(results, "3_cpu_gpu_pixel_parity", "pixelError"),
            ["memory"] = FindMetric(results, "7_memory_footprint", "memory"),
            ["exports"] = FindMetric(results, "5_export_jpeg_and_tiff", "exports"),
            ["xmpClosedLoop"] = FindMetric(results, "8_xmp_sidecar_closed_loop", "closedLoop"),
            ["managedEngine"] = FindMetric(results, "9_managed_engine_closed_loop", "managedEngine"),
            ["managedSession"] = FindMetric(results, "10_managed_session_closed_loop", "managedSession"),
            ["checks"] = results.Select(r => new Dictionary<string, object?>
            {
                ["name"] = r.Name,
                ["passed"] = r.Passed,
                ["failures"] = r.Failures,
                ["metrics"] = r.Metrics,
            }).ToList(),
        };

        if (!SamePath(jsonPath, arwPath))
        {
            var json = JsonSerializer.Serialize(summary, JsonOptions);
            File.WriteAllText(jsonPath, json);
        }

        try
        {
            if (Directory.Exists(workDir) && !Directory.EnumerateFileSystemEntries(workDir).Any())
            {
                Directory.Delete(workDir);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: could not remove session work directory {workDir}: {ex.Message}");
        }

        foreach (var result in results)
        {
            if (result.Passed)
            {
                Console.WriteLine($"[PASS] {result.Name}");
            }
            else
            {
                Console.WriteLine($"[FAIL] {result.Name}: {string.Join(" | ", result.Failures)}");
            }
        }

        Console.WriteLine($"Summary JSON: {jsonPath}");
        return allPassed ? 0 : 1;
    }

    private static CheckAccumulator RunSafely(string name, Func<CheckAccumulator> body)
    {
        try
        {
            return body();
        }
        catch (Exception ex)
        {
            var failed = new CheckAccumulator(name);
            failed.Fail($"{ex.GetType().Name}: {ex.Message}");
            return failed;
        }
    }

    private static async Task<CheckAccumulator> RunSafelyAsync(string name, Func<Task<CheckAccumulator>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var failed = new CheckAccumulator(name);
            failed.Fail($"{ex.GetType().Name}: {ex.Message}");
            return failed;
        }
    }

    private static CheckAccumulator CheckPanicAndHandles()
    {
        var r = new CheckAccumulator("1_panic_and_handles");
        var frameSize = Marshal.SizeOf<PvFrame>();
        var frameOffsets = new
        {
            data = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Data)),
            width = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Width)),
            height = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Height)),
            channels = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Channels)),
            sampleFormat = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.SampleFormat)),
            len = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Len)),
            capacity = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Capacity)),
            flags = (long)Marshal.OffsetOf<PvFrame>(nameof(PvFrame.Flags)),
        };
        r.Metrics["pvFrameSize"] = frameSize;
        r.Metrics["pvFrameOffsets"] = frameOffsets;
        r.Assert(frameSize == 48, $"sizeof(pv_frame) = {frameSize}, expected 48 on 64-bit targets with flags.");
        r.Assert(frameOffsets.data == 0 && frameOffsets.width == 8 && frameOffsets.height == 12 &&
                 frameOffsets.channels == 16 && frameOffsets.sampleFormat == 20 &&
                 frameOffsets.len == 24 && frameOffsets.capacity == 32 && frameOffsets.flags == 40,
                 "pv_frame field offsets do not match #[repr(C)] contract (flags at 40).");

        var textSize = Marshal.SizeOf<PvText>();
        var textDataOffset = (long)Marshal.OffsetOf<PvText>(nameof(PvText.Data));
        var textLenOffset = (long)Marshal.OffsetOf<PvText>(nameof(PvText.Len));
        r.Metrics["pvTextSize"] = textSize;
        r.Metrics["pvTextDataOffset"] = textDataOffset;
        r.Metrics["pvTextLenOffset"] = textLenOffset;
        r.Assert(textSize == 16 && textDataOffset == 0 && textLenOffset == 8,
                 $"pv_text layout mismatch: size={textSize}, data={textDataOffset}, len={textLenOffset}; expected 16/0/8.");

        var panicStatus = NativeMethods.pv_test_panic();
        var lastStatus = NativeMethods.pv_last_error_status();
        var lastKind = NativeMethods.pv_last_error_kind();
        var lastMessage = NativeMethods.LastErrorMessage();
        r.Metrics["panicStatus"] = panicStatus;
        r.Metrics["lastErrorStatus"] = lastStatus;
        r.Metrics["lastErrorKind"] = lastKind;
        r.Metrics["lastErrorMessage"] = lastMessage;
        r.Assert(panicStatus == PvAbi.StatusPanic, $"pv_test_panic returned {panicStatus}, expected {PvAbi.StatusPanic}.");
        r.Assert(lastStatus == PvAbi.StatusPanic, $"pv_last_error_status returned {lastStatus}, expected {PvAbi.StatusPanic}.");
        r.Assert(lastKind == PvAbi.ErrorKindPanic, $"pv_last_error_kind returned {lastKind}, expected {PvAbi.ErrorKindPanic}.");

        var versionAfterPanic = NativeMethods.pv_version();
        r.Metrics["versionAfterPanic"] = versionAfterPanic;
        r.Assert(versionAfterPanic == PvAbi.VersionExpected,
                 $"pv_version after panic returned {versionAfterPanic}, expected {PvAbi.VersionExpected}.");

        var forged = new IntPtr(0x12345);
        var forgedDestroyStatus = NativeMethods.pv_context_destroy(forged);
        var forgedPhotoStatus = NativeMethods.pv_photo_destroy(forged);
        var forgedCallStatus = NativeMethods.pv_photo_get_parameter(forged, "exposure", out _);
        var nullDestroyStatus = NativeMethods.pv_renderer_destroy(IntPtr.Zero);
        r.Metrics["forgedContextDestroyStatus"] = forgedDestroyStatus;
        r.Metrics["forgedPhotoDestroyStatus"] = forgedPhotoStatus;
        r.Metrics["forgedPhotoGetStatus"] = forgedCallStatus;
        r.Metrics["nullRendererDestroyStatus"] = nullDestroyStatus;
        r.Assert(forgedDestroyStatus == PvAbi.StatusInvalidHandle, $"Forged context destroy returned {forgedDestroyStatus}, expected 3.");
        r.Assert(forgedPhotoStatus == PvAbi.StatusInvalidHandle, $"Forged photo destroy returned {forgedPhotoStatus}, expected 3.");
        r.Assert(forgedCallStatus == PvAbi.StatusInvalidHandle, $"Forged photo get returned {forgedCallStatus}, expected 3.");
        r.Assert(nullDestroyStatus == PvAbi.StatusInvalidHandle, $"NULL renderer destroy returned {nullDestroyStatus}, expected 3.");
        return r;
    }

    private static CheckAccumulator CheckGpuRender(string arwPath)
    {
        var r = new CheckAccumulator("2_gpu_decode_and_linear_render");
        var session = NativeSession.Open(null, PvAbi.GpuDefault);
        try
        {
            session.OpenPhoto(arwPath, decodeFull: true, createRenderer: true);
            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_get_parameter(session.Photo, "exposure", out var initialExposure),
                "pv_photo_get_parameter(exposure)");
            r.Metrics["initialExposure"] = initialExposure;

            var baseFrame = session.RenderOutput(2048, PvAbi.RenderOutputLinearScRgbRgba16Float);
            var baseStats = AnalyzeHalfFrame(baseFrame, 2048);
            r.Metrics["baseRender"] = baseStats;
            r.Metrics["baseMeanRgbLinear"] = baseStats.MeanRgb;
            session.FreeActiveFrame();

            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_set_parameter(session.Photo, "exposure", 2.0f),
                "pv_photo_set_parameter(exposure, 2)");
            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_get_parameter(session.Photo, "exposure", out var exposureAfter),
                "pv_photo_get_parameter(exposure)");
            r.Metrics["exposureAfterSet"] = exposureAfter;
            r.Assert(MathF.Abs(exposureAfter - 2.0f) < 1e-4f, $"Exposure after set is {exposureAfter}, expected 2.0.");

            var brightFrame = session.RenderOutput(2048, PvAbi.RenderOutputLinearScRgbRgba16Float);
            var brightStats = AnalyzeHalfFrame(brightFrame, 2048);
            r.Metrics["exposure2Render"] = brightStats;
            r.Metrics["maxLinearSample"] = brightStats.MaxRgb;
            r.Metrics["brightMeanRgbLinear"] = brightStats.MeanRgb;
            session.FreeActiveFrame();

            r.Assert(baseStats.NonFiniteCount == 0, $"Base render has {baseStats.NonFiniteCount} non-finite samples.");
            r.Assert(brightStats.NonFiniteCount == 0, $"Exposure +2 render has {brightStats.NonFiniteCount} non-finite samples.");
            r.Assert(brightStats.MaxRgb > 1.0f,
                     $"No linear sample > 1 after setting exposure to +2; max linear RGB sample = {brightStats.MaxRgb}.");
            r.Assert(brightStats.MeanRgb > baseStats.MeanRgb,
                     $"Exposure +2 mean RGB linear value {brightStats.MeanRgb} did not exceed base {baseStats.MeanRgb}.");
        }
        catch (Exception ex)
        {
            r.Fail(ex.Message);
        }
        finally
        {
            CollectSessionTeardown(session, r);
        }
        return r;
    }

    private static CheckAccumulator CheckCpuGpuParity(string arwPath)
    {
        var r = new CheckAccumulator("3_cpu_gpu_pixel_parity");
        NativeSession? cpu = null;
        NativeSession? gpu = null;
        try
        {
            cpu = NativeSession.Open(null, PvAbi.GpuOff);
            gpu = NativeSession.Open(null, PvAbi.GpuDefault);
            cpu.OpenPhoto(arwPath, decodeFull: true, createRenderer: true);
            gpu.OpenPhoto(arwPath, decodeFull: true, createRenderer: true);

            var specs = new (string Key, int Spec, uint Channels, uint SampleFormat, bool IsHalf)[]
            {
                ("linearScRgbRgba16Float", PvAbi.RenderOutputLinearScRgbRgba16Float, 4, PvAbi.SampleF16Bits, true),
                ("displayP3Rgba16Float", PvAbi.RenderOutputDisplayP3Rgba16Float, 4, PvAbi.SampleF16Bits, true),
                ("displayP3Rgb16", PvAbi.RenderOutputDisplayP3Rgb16, 3, PvAbi.SampleU16, false),
            };

            var bySpec = new Dictionary<string, object?>();
            foreach (var definition in specs)
            {
                var specMetrics = new Dictionary<string, object?>();
                bySpec[definition.Key] = specMetrics;
                specMetrics["outputSpec"] = definition.Spec;
                specMetrics["meanAbsLimit"] = PixelMeanAbsLimit;
                specMetrics["maxAbsLimit"] = PixelMaxAbsLimit;

                try
                {
                    var cpuFrame = cpu.RenderOutput(512, definition.Spec);
                    PvFrame gpuFrame;
                    try
                    {
                        gpuFrame = gpu.RenderOutput(512, definition.Spec);
                    }
                    catch
                    {
                        cpu.FreeActiveFrame();
                        throw;
                    }

                    try
                    {
                        ValidateFrameGeometry(cpuFrame, 512, definition.Channels, definition.SampleFormat);
                        ValidateFrameGeometry(gpuFrame, 512, definition.Channels, definition.SampleFormat);
                        var comparison = CompareFrames(cpuFrame, gpuFrame, definition.Channels, definition.IsHalf);

                        specMetrics["width"] = cpuFrame.Width;
                        specMetrics["height"] = cpuFrame.Height;
                        specMetrics["channels"] = cpuFrame.Channels;
                        specMetrics["sampleFormat"] = cpuFrame.SampleFormat;
                        specMetrics["sampleCount"] = (long)cpuFrame.Len;
                        specMetrics["cpuFlags"] = cpuFrame.Flags;
                        specMetrics["gpuFlags"] = gpuFrame.Flags;
                        specMetrics["cpuOnGpu"] = comparison.CpuOnGpu;
                        specMetrics["gpuOnGpu"] = comparison.GpuOnGpu;
                        specMetrics["nonFiniteCpu"] = comparison.NonFiniteCpu;
                        specMetrics["nonFiniteGpu"] = comparison.NonFiniteGpu;
                        specMetrics["alphaOneChecked"] = definition.IsHalf;
                        specMetrics["cpuAlphaNotOneCount"] = comparison.CpuAlphaNotOneCount;
                        specMetrics["gpuAlphaNotOneCount"] = comparison.GpuAlphaNotOneCount;
                        specMetrics["minNormalizedSampleCpu"] = comparison.MinSampleCpu;
                        specMetrics["maxNormalizedSampleCpu"] = comparison.MaxSampleCpu;
                        specMetrics["maxNormalizedSampleGpu"] = comparison.MaxSampleGpu;
                        specMetrics["meanAbs"] = comparison.MeanAbs;
                        specMetrics["meanAbsRgb"] = comparison.MeanAbsRgb;
                        specMetrics["maxAbs"] = comparison.MaxAbs;

                        var specPassed = comparison.Failures.Count == 0 &&
                                         comparison.GpuOnGpu && !comparison.CpuOnGpu &&
                                         comparison.NonFiniteCpu == 0 && comparison.NonFiniteGpu == 0 &&
                                         comparison.MeanAbsRgb <= PixelMeanAbsLimit &&
                                         comparison.MaxAbs <= PixelMaxAbsLimit &&
                                         (!definition.IsHalf ||
                                          (comparison.CpuAlphaNotOneCount == 0 && comparison.GpuAlphaNotOneCount == 0)) &&
                                         (definition.IsHalf || (comparison.MaxSampleCpu > 0 && comparison.MaxSampleGpu > 0));
                        specMetrics["passed"] = specPassed;
                        specMetrics["failures"] = comparison.Failures;

                        r.Assert(comparison.GpuOnGpu,
                                 $"{definition.Key}: GPU frame flags=0x{gpuFrame.Flags:X} lacks ON_GPU.");
                        r.Assert(!comparison.CpuOnGpu, $"{definition.Key}: CPU frame has ON_GPU flag (flags=0x{cpuFrame.Flags:X}).");
                        r.Assert(comparison.NonFiniteCpu == 0 && comparison.NonFiniteGpu == 0,
                                 $"{definition.Key}: non-finite samples CPU={comparison.NonFiniteCpu}, GPU={comparison.NonFiniteGpu}.");
                        r.Assert(comparison.MeanAbsRgb <= PixelMeanAbsLimit,
                                 $"{definition.Key}: meanAbsRgb {comparison.MeanAbsRgb} exceeds {PixelMeanAbsLimit}.");
                        r.Assert(comparison.MaxAbs <= PixelMaxAbsLimit,
                                 $"{definition.Key}: maxAbs {comparison.MaxAbs} exceeds {PixelMaxAbsLimit}.");
                        if (definition.IsHalf)
                        {
                            r.Assert(comparison.CpuAlphaNotOneCount == 0 && comparison.GpuAlphaNotOneCount == 0,
                                     $"{definition.Key}: half RGBA alpha must be 1.0 (CPU bad={comparison.CpuAlphaNotOneCount}, GPU bad={comparison.GpuAlphaNotOneCount}).");
                        }
                        else
                        {
                            r.Assert(comparison.MaxSampleCpu > 0 && comparison.MaxSampleGpu > 0,
                                     $"{definition.Key}: RGB16 output is unexpectedly all zero.");
                        }
                    }
                    finally
                    {
                        gpu.FreeActiveFrame();
                        cpu.FreeActiveFrame();
                    }
                }
                catch (Exception ex)
                {
                    specMetrics["passed"] = false;
                    specMetrics["error"] = ex.Message;
                    r.Fail($"{definition.Key}: {ex.Message}");
                }
            }

            r.Metrics["pixelError"] = bySpec;
        }
        catch (Exception ex)
        {
            r.Fail(ex.Message);
        }
        finally
        {
            if (cpu is not null) CollectSessionTeardown(cpu, r, "cpu ");
            if (gpu is not null) CollectSessionTeardown(gpu, r, "gpu ");
        }

        r.Metrics["gpuContextMode"] = "PV_GPU_DEFAULT (ON_GPU asserted from pv_frame.flags)";
        r.Metrics["cpuContextMode"] = "PV_GPU_OFF";
        return r;
    }

    private static CheckAccumulator CheckHotSlider(string arwPath)
    {
        var r = new CheckAccumulator("4_hot_slider_latency");
        var session = NativeSession.Open(null, PvAbi.GpuDefault);
        try
        {
            session.OpenPhoto(arwPath, decodeFull: true, createRenderer: true);
            NativeMethods.EnsureOk(
                NativeMethods.pv_photo_get_parameter(session.Photo, "exposure", out var baseExposure),
                "pv_photo_get_parameter(exposure)");

            var warmFrame = session.RenderOutput(2048, PvAbi.RenderOutputLinearScRgbRgba16Float);
            var warmupFlags = warmFrame.Flags;
            session.FreeActiveFrame();
            GC.KeepAlive(warmFrame);

            var renderMs = new List<double>();
            var sliderMs = new List<double>();
            var frameFlags = new List<uint>();
            var cpuFallbackIndices = new List<int>();
            for (var i = 0; i < HotSliderSamples; i++)
            {
                var value = baseExposure + 0.05f * (i + 1);
                var outerStart = Stopwatch.GetTimestamp();
                NativeMethods.EnsureOk(
                    NativeMethods.pv_photo_set_parameter(session.Photo, "exposure", value),
                    "pv_photo_set_parameter(exposure)");
                var innerStart = Stopwatch.GetTimestamp();
                var frame = session.RenderOutput(2048, PvAbi.RenderOutputLinearScRgbRgba16Float);
                var renderElapsedMs = Stopwatch.GetElapsedTime(innerStart).TotalMilliseconds;
                var sliderElapsedMs = Stopwatch.GetElapsedTime(outerStart).TotalMilliseconds;
                var flags = frame.Flags;
                session.FreeActiveFrame();
                GC.KeepAlive(frame);

                frameFlags.Add(flags);
                if ((flags & PvAbi.FrameFlagOnGpu) == 0)
                {
                    cpuFallbackIndices.Add(i);
                }
                renderMs.Add(renderElapsedMs);
                sliderMs.Add(sliderElapsedMs);
            }

            var medianRenderMs = Median(renderMs);
            var medianSliderMs = Median(sliderMs);
            r.Metrics["hotSlider"] = new Dictionary<string, object?>
            {
                ["widthLongEdge"] = 2048,
                ["warmupCount"] = 1,
                ["warmupFlags"] = warmupFlags,
                ["samplesCount"] = HotSliderSamples,
                ["frameFlags"] = frameFlags,
                ["cpuFallbackIndices"] = cpuFallbackIndices,
                ["allFramesOnGpu"] = cpuFallbackIndices.Count == 0 &&
                                     (warmupFlags & PvAbi.FrameFlagOnGpu) != 0,
                ["renderMsSamples"] = renderMs,
                ["setAndRenderMsSamples"] = sliderMs,
                ["medianRenderMs"] = medianRenderMs,
                ["medianSetAndRenderMs"] = medianSliderMs,
                ["thresholdMedianMs"] = HotSliderMedianLimitMs,
            };
            r.Assert((warmupFlags & PvAbi.FrameFlagOnGpu) != 0,
                     $"Warmup frame ran on CPU fallback (flags=0x{warmupFlags:X}).");
            r.Assert(cpuFallbackIndices.Count == 0,
                     $"Hot slider CPU fallback detected on sample indices [{string.Join(",", cpuFallbackIndices)}]; every frame must have ON_GPU=1.");
            r.Assert(medianRenderMs <= HotSliderMedianLimitMs,
                     $"Median hot render latency {medianRenderMs:F3} ms exceeds {HotSliderMedianLimitMs} ms.");
            r.Assert(medianSliderMs <= HotSliderMedianLimitMs,
                     $"Median hot slider (set+render) latency {medianSliderMs:F3} ms exceeds {HotSliderMedianLimitMs} ms.");
        }
        catch (Exception ex)
        {
            r.Fail(ex.Message);
        }
        finally
        {
            CollectSessionTeardown(session, r);
        }
        return r;
    }

    private static CheckAccumulator CheckExports(string arwPath, string jpegPath, string tiffPath)
    {
        var r = new CheckAccumulator("5_export_jpeg_and_tiff");
        if (SamePath(jpegPath, arwPath) || SamePath(tiffPath, arwPath))
        {
            throw new InvalidOperationException("Export target equals source ARW; refusing to overwrite source.");
        }
        if (File.Exists(jpegPath)) File.Delete(jpegPath);
        if (File.Exists(tiffPath)) File.Delete(tiffPath);

        var session = NativeSession.Open(null, PvAbi.GpuDefault);
        try
        {
            session.OpenPhoto(arwPath, decodeFull: true, createRenderer: false);

            var jpegOptions = new PvExportOptions
            {
                Format = PvAbi.ExportJpeg,
                Quality = 95,
                LongEdge = 512,
                Replace = 1,
                Capture = 1,
                Develop = 1,
            };
            var jpegExport = session.CreateExport(jpegPath, jpegOptions);
            NativeMethods.EnsureOk(
                NativeMethods.pv_export_run(jpegExport, session.Photo, session.Image, session.Cancel, out var jpegWidth, out var jpegHeight),
                "pv_export_run(JPEG via Photo::export_image)");

            var tiffOptions = new PvExportOptions
            {
                Format = PvAbi.ExportTiff,
                Quality = 95,
                LongEdge = 512,
                Replace = 1,
                Capture = 1,
                Develop = 1,
            };
            var tiffExport = session.CreateExport(tiffPath, tiffOptions);
            NativeMethods.EnsureOk(
                NativeMethods.pv_export_run(tiffExport, session.Photo, session.Image, session.Cancel, out var tiffWidth, out var tiffHeight),
                "pv_export_run(TIFF via Photo::export_image)");

            var jpegBytes = File.ReadAllBytes(jpegPath);
            var tiffBytes = File.ReadAllBytes(tiffPath);
            var jpegInfo = ExportInspector.InspectJpeg(jpegBytes);
            var tiffInfo = ExportInspector.InspectTiff(tiffBytes);

            var bitsOk = tiffInfo.BitsPerSample is { Length: 3 } bits &&
                         bits[0] == 16 && bits[1] == 16 && bits[2] == 16;
            r.Metrics["exports"] = new Dictionary<string, object?>
            {
                ["jpegPath"] = jpegPath,
                ["jpegBytes"] = jpegBytes.Length,
                ["jpegReportedWidth"] = jpegWidth,
                ["jpegReportedHeight"] = jpegHeight,
                ["jpegHasSoi"] = jpegInfo.HasSoi,
                ["jpegHasExifApp1"] = jpegInfo.HasExifApp1,
                ["jpegHasIccProfileApp2"] = jpegInfo.HasIccProfileApp2,
                ["jpegMarkers"] = jpegInfo.MarkersBeforeScan,
                ["tiffPath"] = tiffPath,
                ["tiffBytes"] = tiffBytes.Length,
                ["tiffReportedWidth"] = tiffWidth,
                ["tiffReportedHeight"] = tiffHeight,
                ["tiffByteOrder"] = tiffInfo.ByteOrder,
                ["tiffMagic"] = tiffInfo.Magic,
                ["tiffIfdWidth"] = tiffInfo.ImageWidth,
                ["tiffIfdHeight"] = tiffInfo.ImageLength,
                ["tiffBitsPerSample"] = tiffInfo.BitsPerSample,
                ["tiffHasIccTag34675"] = tiffInfo.HasIccProfileTag,
                ["tiffHasExifIfdTag34665"] = tiffInfo.HasExifIfdTag,
            };

            r.Assert(jpegInfo.HasSoi, "JPEG is missing SOI marker (FF D8).");
            r.Assert(jpegInfo.HasExifApp1, "JPEG is missing EXIF APP1 segment.");
            r.Assert(jpegInfo.HasIccProfileApp2, "JPEG is missing ICC_PROFILE APP2 segment.");
            r.Assert(jpegWidth > 0 && jpegHeight > 0 && Math.Max(jpegWidth, jpegHeight) <= 512,
                     $"JPEG exported dimensions {jpegWidth}x{jpegHeight} do not satisfy long_edge=512.");
            r.Assert(tiffInfo.Magic == 42, $"TIFF magic is {tiffInfo.Magic}, expected 42.");
            r.Assert(tiffInfo.ImageWidth > 0 && tiffInfo.ImageLength > 0 && tiffWidth > 0 && tiffHeight > 0,
                     $"TIFF dimensions must be positive: IFD={tiffInfo.ImageWidth}x{tiffInfo.ImageLength}, reported={tiffWidth}x{tiffHeight}.");
            r.Assert(Math.Max(tiffInfo.ImageWidth, tiffInfo.ImageLength) <= 512,
                     $"TIFF IFD dimensions {tiffInfo.ImageWidth}x{tiffInfo.ImageLength} exceed long_edge=512.");
            r.Assert(bitsOk, $"TIFF BitsPerSample must be [16,16,16], got [{string.Join(",", tiffInfo.BitsPerSample ?? Array.Empty<ushort>())}].");
            r.Assert(tiffInfo.HasIccProfileTag, "TIFF primary IFD is missing ICC profile tag 34675.");
            r.Assert(tiffInfo.HasExifIfdTag, "TIFF primary IFD is missing EXIF IFD tag 34665.");
        }
        catch (Exception ex)
        {
            r.Fail(ex.Message);
        }
        finally
        {
            CollectSessionTeardown(session, r);
        }
        return r;
    }

    private static CheckAccumulator CheckTeardownOrder(string arwPath, string workDir)
    {
        var r = new CheckAccumulator("6_teardown_order_and_double_destroy");

        try
        {
            var session = NativeSession.Open(null, PvAbi.GpuDefault);
            TeardownReport report;
            try
            {
                session.OpenPhoto(arwPath, decodeFull: true, createRenderer: true);
                var unusedExportPath = Path.Combine(workDir, "teardown-handle-only.jpg");
                if (!SamePath(unusedExportPath, arwPath))
                {
                    session.CreateExport(unusedExportPath, new PvExportOptions
                    {
                        Format = PvAbi.ExportJpeg,
                        Quality = 90,
                        LongEdge = 256,
                        Replace = 1,
                        Capture = 1,
                        Develop = 1,
                    });
                }
                _ = session.RenderOutput(256, PvAbi.RenderOutputLinearScRgbRgba16Float);
            }
            finally
            {
                report = session.Teardown();
            }

            var expectedSteps = new[]
            {
                "cancel_request", "renderer", "image", "frame", "export", "photo", "context", "cancel",
            };
            r.Metrics["teardownSteps"] = report.Steps;
            r.Metrics["handleDestroyRecords"] = report.DestroyedHandles.Select(d => new
            {
                d.Kind,
                d.FirstStatus,
                d.RepeatStatus,
            }).ToList();
            r.Metrics["teardownIssues"] = report.Issues;
            r.Assert(report.Steps.SequenceEqual(expectedSteps),
                     $"Teardown order was [{string.Join(", ", report.Steps)}], expected [{string.Join(", ", expectedSteps)}].");
            r.Assert(report.Issues.Count == 0, $"Teardown issues: {string.Join("; ", report.Issues)}");
            r.Assert(report.DestroyedHandles.Count > 0 &&
                     report.DestroyedHandles.All(d => d.FirstStatus == PvAbi.StatusOk && d.RepeatStatus == PvAbi.StatusInvalidHandle),
                     "Every handle must destroy with OK once and INVALID_HANDLE(3) on repeat destroy.");
        }
        catch (Exception ex)
        {
            r.Fail(ex.Message);
        }

        return r;
    }

    private static CheckAccumulator CheckMemoryFootprint(string arwPath)
    {
        var r = new CheckAccumulator("7_memory_footprint");
        try
        {
            if (!OperatingSystem.IsMacOS())
            {
                r.Fail("phys_footprint memory check requires macOS; refusing to skip silently.");
            }
            else
            {
                RunFullMemorySession(arwPath);
                RelieveAllocatorAndCollect();

                var baseline = AppleMemoryFootprint.GetPhysFootprintBytes();
                r.Assert(baseline > 0, "Initial phys_footprint baseline read returned 0.");

                RunFullMemorySession(arwPath);
                RelieveAllocatorAndCollect();

                var after = AppleMemoryFootprint.GetPhysFootprintBytes();
                r.Assert(after > 0, "Second-session phys_footprint read returned 0.");
                var delta = after - baseline;
                r.Metrics["memory"] = new Dictionary<string, object?>
                {
                    ["platform"] = "macOS",
                    ["metric"] = "phys_footprint",
                    ["baselineBytes"] = baseline,
                    ["afterSecondSessionBytes"] = after,
                    ["deltaBytes"] = delta,
                    ["deltaMiB"] = delta / 1024.0 / 1024.0,
                    ["thresholdBytes"] = MemoryDeltaLimitBytes,
                    ["thresholdMiB"] = 50.0,
                    ["allocatorPressureReliefApplied"] = true,
                };
                r.Assert(delta <= MemoryDeltaLimitBytes,
                         $"phys_footprint delta after session release is {delta / 1024.0 / 1024.0:F2} MiB ({delta} bytes), exceeding 50 MiB.");
            }
        }
        catch (Exception ex)
        {
            r.Fail($"Memory measurement failed: {ex.Message}");
        }

        return r;
    }

    private static void RunFullMemorySession(string arwPath)
    {
        var session = NativeSession.Open(null, PvAbi.GpuDefault);
        try
        {
            session.OpenPhoto(arwPath, decodeFull: true, createRenderer: true);
            var frame = session.RenderOutput(2048, PvAbi.RenderOutputLinearScRgbRgba16Float);
            var stats = AnalyzeHalfFrame(frame, 2048);
            session.FreeActiveFrame();
            if (stats.NonFiniteCount > 0)
            {
                throw new InvalidOperationException("Warm/session render produced non-finite samples.");
            }
        }
        finally
        {
            session.Teardown();
        }
    }

    internal static void RelieveAllocatorAndCollect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        if (OperatingSystem.IsMacOS())
        {
            FlushMacOsLargeBlockCache();
        }
        Thread.Sleep(200);
    }

    private static unsafe void FlushMacOsLargeBlockCache()
    {
        // Matches the platform allocator contract: macOS retains the most recent large freed blocks
        // (64 blocks, 2 MiB or smaller excluded). Untouched reservations evict retained blocks without
        // adding their own pages to phys_footprint, then return every reservation to the allocator.
        const int blockCount = 128;
        const nuint blockBytes = 4U * 1024U * 1024U;
        var blocks = new IntPtr[blockCount];
        try
        {
            for (var i = 0; i < blocks.Length; i++)
            {
                blocks[i] = (IntPtr)NativeMemory.Alloc(blockBytes);
            }
        }
        finally
        {
            foreach (var block in blocks)
            {
                if (block != IntPtr.Zero) NativeMemory.Free((void*)block);
            }
        }
    }

    private static void ValidateFrameGeometry(
        in PvFrame frame,
        uint expectedLongEdge,
        uint expectedChannels,
        uint expectedSampleFormat)
    {
        if (frame.Data == IntPtr.Zero || frame.Width == 0 || frame.Height == 0)
        {
            throw new InvalidOperationException($"Frame has null data or zero size: {frame.Width}x{frame.Height}, data={frame.Data}.");
        }
        if (frame.Channels != expectedChannels || frame.SampleFormat != expectedSampleFormat)
        {
            throw new InvalidOperationException(
                $"Expected channels={expectedChannels}, sampleFormat={expectedSampleFormat}; got channels={frame.Channels}, sampleFormat={frame.SampleFormat}.");
        }

        var expectedLength = (ulong)frame.Width * frame.Height * frame.Channels;
        if (frame.Len != expectedLength || frame.Capacity < frame.Len)
        {
            throw new InvalidOperationException(
                $"Frame length/capacity mismatch: len={frame.Len}, capacity={frame.Capacity}, expected len={expectedLength}.");
        }
        if (Math.Max(frame.Width, frame.Height) != expectedLongEdge)
        {
            throw new InvalidOperationException($"Fit({expectedLongEdge}) frame is {frame.Width}x{frame.Height}, long edge mismatch.");
        }
    }

    private static unsafe FrameStats AnalyzeHalfFrame(in PvFrame frame, uint expectedLongEdge)
    {
        ValidateFrameGeometry(frame, expectedLongEdge, 4, PvAbi.SampleF16Bits);
        ushort* samples = (ushort*)frame.Data.ToPointer();
        var nonFinite = 0;
        double sumRgb = 0;
        long rgbCount = 0;
        float minRgb = float.MaxValue;
        float maxRgb = float.MinValue;
        float minAll = float.MaxValue;
        float maxAll = float.MinValue;
        for (ulong i = 0; i < frame.Len; i++)
        {
            var value = (float)BitConverter.UInt16BitsToHalf(samples[i]);
            if (!float.IsFinite(value))
            {
                nonFinite++;
                continue;
            }
            minAll = MathF.Min(minAll, value);
            maxAll = MathF.Max(maxAll, value);
            if (i % 4 != 3)
            {
                sumRgb += value;
                rgbCount++;
                minRgb = MathF.Min(minRgb, value);
                maxRgb = MathF.Max(maxRgb, value);
            }
        }

        var allNonFinite = nonFinite == (long)frame.Len;
        return new FrameStats(
            frame.Width,
            frame.Height,
            frame.Channels,
            frame.SampleFormat,
            frame.Flags,
            (long)frame.Len,
            nonFinite,
            allNonFinite ? 0 : minRgb,
            allNonFinite ? 0 : maxRgb,
            rgbCount > 0 ? sumRgb / rgbCount : 0,
            minAll,
            maxAll);
    }

    private static unsafe PixelComparison CompareFrames(
        in PvFrame cpu,
        in PvFrame gpu,
        uint channels,
        bool isHalf)
    {
        var failures = new List<string>();
        var cpuOnGpu = (cpu.Flags & PvAbi.FrameFlagOnGpu) != 0;
        var gpuOnGpu = (gpu.Flags & PvAbi.FrameFlagOnGpu) != 0;
        if (!gpuOnGpu) failures.Add($"GPU frame flags 0x{gpu.Flags:X} do not have ON_GPU.");
        if (cpuOnGpu) failures.Add($"CPU frame flags 0x{cpu.Flags:X} unexpectedly have ON_GPU.");

        if (cpu.Width != gpu.Width || cpu.Height != gpu.Height || cpu.Len != gpu.Len)
        {
            failures.Add($"Shape mismatch CPU {cpu.Width}x{cpu.Height} ({cpu.Len}) vs GPU {gpu.Width}x{gpu.Height} ({gpu.Len}).");
            return new PixelComparison(cpuOnGpu, gpuOnGpu, 1, 1, 1, 1, double.MaxValue, double.MaxValue, double.MaxValue, 0, 0, 0, failures);
        }

        ushort* cpuSamples = (ushort*)cpu.Data.ToPointer();
        ushort* gpuSamples = (ushort*)gpu.Data.ToPointer();
        long len = (long)cpu.Len;
        double sumAbs = 0, sumRgb = 0, maxAbs = 0;
        long rgbCount = 0, nonFiniteCpu = 0, nonFiniteGpu = 0;
        long cpuAlphaBad = 0, gpuAlphaBad = 0;
        double minCpu = double.MaxValue, maxCpu = double.MinValue, maxGpu = double.MinValue;

        for (long i = 0; i < len; i++)
        {
            double a;
            double b;
            if (isHalf)
            {
                a = (float)BitConverter.UInt16BitsToHalf(cpuSamples[i]);
                b = (float)BitConverter.UInt16BitsToHalf(gpuSamples[i]);
                if (!double.IsFinite(a)) nonFiniteCpu++;
                if (!double.IsFinite(b)) nonFiniteGpu++;
                if (i % 4 == 3)
                {
                    if (a != 1.0) cpuAlphaBad++;
                    if (b != 1.0) gpuAlphaBad++;
                }
            }
            else
            {
                a = cpuSamples[i] / 65535.0;
                b = gpuSamples[i] / 65535.0;
            }

            if (!double.IsFinite(a) || !double.IsFinite(b)) continue;
            var diff = Math.Abs(a - b);
            sumAbs += diff;
            if (diff > maxAbs) maxAbs = diff;
            if (i % channels != channels - 1)
            {
                sumRgb += diff;
                rgbCount++;
            }
            if (a < minCpu) minCpu = a;
            if (a > maxCpu) maxCpu = a;
            if (b > maxGpu) maxGpu = b;
        }

        var finiteCount = len - Math.Max(nonFiniteCpu, nonFiniteGpu);
        var meanAbs = finiteCount > 0 ? sumAbs / finiteCount : double.MaxValue;
        var meanRgb = rgbCount > 0 ? sumRgb / rgbCount : double.MaxValue;
        if (minCpu == double.MaxValue) minCpu = 0;

        return new PixelComparison(
            cpuOnGpu,
            gpuOnGpu,
            nonFiniteCpu,
            nonFiniteGpu,
            cpuAlphaBad,
            gpuAlphaBad,
            meanAbs,
            meanRgb,
            maxAbs,
            minCpu,
            maxCpu,
            maxGpu,
            failures);
    }

    private static void CollectSessionTeardown(NativeSession session, CheckAccumulator r, string prefix = "")
    {
        try
        {
            session.FreeActiveFrame();
        }
        catch (Exception ex)
        {
            r.Fail($"{prefix}final frame free failed: {ex.Message}");
        }

        var report = session.Teardown();
        if (report.Issues.Count > 0)
        {
            r.Fail($"{prefix}teardown issues: {string.Join("; ", report.Issues)}");
        }
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return double.MaxValue;
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) * 0.5;
    }

    private static object? FindMetric(IEnumerable<CheckAccumulator> results, string checkName, string metricKey)
    {
        var check = results.FirstOrDefault(r => r.Name == checkName);
        return check is not null && check.Metrics.TryGetValue(metricKey, out var value) ? value : null;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparison);

    private static bool IsUnderDirectory(string path, string directory)
    {
        var dirFull = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(dirFull, PathComparison);
    }

    private static string Sha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record FrameStats(
        uint Width,
        uint Height,
        uint Channels,
        uint SampleFormat,
        uint Flags,
        long SampleCount,
        long NonFiniteCount,
        float MinRgb,
        float MaxRgb,
        double MeanRgb,
        float MinAll,
        float MaxAll);

    private sealed record PixelComparison(
        bool CpuOnGpu,
        bool GpuOnGpu,
        long NonFiniteCpu,
        long NonFiniteGpu,
        long CpuAlphaNotOneCount,
        long GpuAlphaNotOneCount,
        double MeanAbs,
        double MeanAbsRgb,
        double MaxAbs,
        double MinSampleCpu,
        double MaxSampleCpu,
        double MaxSampleGpu,
        IReadOnlyList<string> Failures);
}
