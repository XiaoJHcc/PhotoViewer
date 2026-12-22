using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PhotoViewer.Core.Decoding.Heif;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.RawDevelop;

namespace RawDevelopNativeCheck;

/// <summary>
/// Exercises the production B1 <see cref="IRawDevelopEngine"/> / <see cref="RawDevelopNativeEngine"/>
/// implementation end to end on a real ARW and ACR sidecar, on one serial background worker thread.
/// </summary>
internal static class ManagedEngineCheck
{
    public const string ExternalResolverProbeArgument = "--probe-fastheif-external-resolver";

    private const int StatusCancelled = 1;
    private const int ErrorKindCancelled = 1;
    private const int StatusExists = 8;
    private const int ErrorKindExists = 9;
    private const int StatusUnsupported = 5;
    private const int ErrorKindUnsupported = 2;

    public static CheckAccumulator Run(string arwPath, string libraryPath, string outputRoot)
    {
        var r = new CheckAccumulator("9_managed_engine_closed_loop");
        var metrics = new Dictionary<string, object?>();
        r.Metrics["managedEngine"] = metrics;

        string? sidecarPath = null;
        string? sidecarShaBefore = null;
        string? arwShaBefore = null;
        try
        {
            sidecarPath = ResolveRepoFile("Fixtures/xmp/acr19-develop-sidecar.xmp");
            sidecarShaBefore = Sha256Hex(sidecarPath);
            arwShaBefore = Sha256Hex(arwPath);

            Task.Run(() => RunOnWorker(arwPath, libraryPath, outputRoot, sidecarPath, r, metrics))
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            r.Fail($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (sidecarPath is not null && File.Exists(sidecarPath) && sidecarShaBefore is not null)
            {
                bool unchanged = Sha256Hex(sidecarPath) == sidecarShaBefore;
                metrics["sidecarSha256Unchanged"] = unchanged;
                r.Assert(unchanged, "Sidecar fixture SHA-256 changed.");
            }
            if (File.Exists(arwPath) && arwShaBefore is not null)
            {
                bool unchanged = Sha256Hex(arwPath) == arwShaBefore;
                metrics["sourceArwSha256Unchanged"] = unchanged;
                r.Assert(unchanged, "Source ARW SHA-256 changed.");
            }
        }

        return r;
    }

    private static void RunOnWorker(
        string arwPath,
        string libraryPath,
        string outputRoot,
        string sidecarPath,
        CheckAccumulator r,
        Dictionary<string, object?> metrics)
    {
        Func<IntPtr> preRegisteredHeifLoader = static () => IntPtr.Zero;
        NativeLibraryResolver.RegisterLoader("pvhevc", preRegisteredHeifLoader);
        Func<IntPtr> conflictingHeifLoader = static () => IntPtr.Zero;
        bool fastHeifConfigureThrew = false;
        try
        {
            FastHeifDecoder.Configure(new FastHeifOptions { LoadLibrary = conflictingHeifLoader });
        }
        catch (InvalidOperationException)
        {
            fastHeifConfigureThrew = true;
        }

        bool loaderKeptByFastHeifConfig = ReferenceEquals(FastHeifDecoder.LibraryLoader, conflictingHeifLoader);
        bool differentLoaderRejected = Throws<InvalidOperationException>(
            () => NativeLibraryResolver.RegisterLoader("pvhevc", conflictingHeifLoader));
        bool pathVsLoaderConflictRejected = Throws<InvalidOperationException>(
            () => NativeLibraryResolver.RegisterPath("pvhevc", libraryPath));

        int probeExitCode = RunExternalResolverChildProbe(libraryPath, metrics);

        var engine = new RawDevelopNativeEngine(libraryPath);
        _ = new RawDevelopNativeEngine(libraryPath);

        string aliasLibraryPath = Path.Combine(outputRoot, "libpvrawdevelop-alias.dylib");
        if (File.Exists(aliasLibraryPath)) File.Delete(aliasLibraryPath);
        File.CreateSymbolicLink(aliasLibraryPath, libraryPath);
        bool aliasPathSameHandleAccepted = !Throws<InvalidOperationException>(
            () => new RawDevelopNativeEngine(aliasLibraryPath)) &&
            !Throws<InvalidOperationException>(() => NativeLibraryResolver.RegisterPath("PVRAwDevelop", aliasLibraryPath));

        string otherNativeLibrary = ResolveOtherNativeLibrary();
        bool differentLibraryHandleRejected = Throws<InvalidOperationException>(
            () => new RawDevelopNativeEngine(otherNativeLibrary)) &&
            Throws<InvalidOperationException>(
                () => NativeLibraryResolver.RegisterPath("pvrawdevelop", otherNativeLibrary));

        metrics["libraryPath"] = engine.LibraryPath;
        metrics["nativeLibraryResolver"] = new Dictionary<string, object?>
        {
            ["fastHeifConflictFellBackWithoutConfigException"] = !fastHeifConfigureThrew && loaderKeptByFastHeifConfig,
            ["differentLoaderStillRejectedByResolver"] = differentLoaderRejected,
            ["pathVsLoaderConflictRejected"] = pathVsLoaderConflictRejected,
            ["externalResolverProbeExitCode"] = probeExitCode,
            ["aliasPathSameHandleAccepted"] = aliasPathSameHandleAccepted,
            ["differentLibraryHandleRejected"] = differentLibraryHandleRejected,
            ["fastHeifAndRawEngineCoexist"] = true,
        };
        r.Assert(!fastHeifConfigureThrew && loaderKeptByFastHeifConfig,
                 "FastHeifDecoder.Configure must swallow resolver/loader conflict and fall back without throwing a config exception.");
        r.Assert(differentLoaderRejected && pathVsLoaderConflictRejected,
                 "NativeLibraryResolver itself must still reject conflicting loaders or path-over-loader registrations.");
        r.Assert(probeExitCode == 0,
                 $"External SetDllImportResolver child probe failed with exit code {probeExitCode} (expected FastHeif fallback + RawDevelop explicit throw).");
        r.Assert(aliasPathSameHandleAccepted,
                 "NativeLibraryResolver.RegisterPath rejected a symlink/case alias path that resolves to the same loaded module handle.");
        r.Assert(differentLibraryHandleRejected,
                 "RawDevelopNativeEngine/RegisterPath did not throw InvalidOperationException for a different loaded module handle.");

        using var cancelledOpenCts = new CancellationTokenSource();
        cancelledOpenCts.Cancel();
        RawDevelopEngineException? cancelledOpenFailure = null;
        try
        {
            using IRawDevelopEnginePhoto cancelledPhoto = engine.OpenPhoto(arwPath, null, useGpu: true, cancelledOpenCts.Token);
        }
        catch (RawDevelopEngineException ex)
        {
            cancelledOpenFailure = ex;
        }

        metrics["cancelledOpen"] = new Dictionary<string, object?>
        {
            ["status"] = cancelledOpenFailure?.Status,
            ["kind"] = cancelledOpenFailure?.Kind,
            ["statusName"] = cancelledOpenFailure?.StatusName,
        };
        r.Assert(cancelledOpenFailure is not null &&
                 cancelledOpenFailure.Status == StatusCancelled &&
                 cancelledOpenFailure.Kind == ErrorKindCancelled,
                 $"Pre-cancelled OpenPhoto should fail with RawDevelopEngineException(status=1, kind=1), got status={cancelledOpenFailure?.Status}, kind={cancelledOpenFailure?.Kind}.");

        bool frameLengthRejected = Throws<ArgumentException>(
            () => new RawDevelopFrame(2, 2, 4, PvSampleFormat.F16Bits, true, new byte[31]));
        bool fitZeroRejected = Throws<ArgumentOutOfRangeException>(() => RawDevelopView.Fit(0));
        bool regionZeroRejected = Throws<ArgumentOutOfRangeException>(() => RawDevelopView.Region(0, 0, 0, 8));
        bool qualityOutOfRangeRejected = Throws<ArgumentOutOfRangeException>(
            () => new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 101));
        r.Assert(frameLengthRejected, "RawDevelopFrame accepted an incorrect byte buffer length.");
        r.Assert(fitZeroRejected && regionZeroRejected && qualityOutOfRangeRejected,
                 "Model argument validation did not reject invalid view or export values.");

        byte[] sidecarBytes = File.ReadAllBytes(sidecarPath);
        string sidecarXml = Encoding.UTF8.GetString(sidecarBytes);
        var sidecarExposureEdit = XmpDevelopScalarReader.ReadEdits(sidecarBytes)
            .FirstOrDefault(e => e.LocalName == "Exposure2012");
        r.Assert(sidecarExposureEdit is not null, "Fixture sidecar is missing crs:Exposure2012.");
        double sidecarExposure = double.Parse(sidecarExposureEdit!.Value, CultureInfo.InvariantCulture);

        using var postOpenTokenCts = new CancellationTokenSource();
        IRawDevelopEnginePhoto? photo = engine.OpenPhoto(arwPath, null, useGpu: true, postOpenTokenCts.Token);
        try
        {
            postOpenTokenCts.Cancel();
            uint imageWidth = photo.ImageWidth;
            uint imageHeight = photo.ImageHeight;
            metrics["imageWidth"] = imageWidth;
            metrics["imageHeight"] = imageHeight;
            r.Assert(imageWidth > 0 && imageHeight > 0,
                     $"Image stats dimensions must be positive, got {imageWidth}x{imageHeight}.");

            float defaultDenoiseAmount = photo.GetParameter("ai_denoise_amount");
            bool defaultUsesAiDenoise = photo.UsesAiDenoise;
            metrics["defaultAiDenoise"] = new Dictionary<string, object?>
            {
                ["amount"] = defaultDenoiseAmount,
                ["usesAiDenoise"] = defaultUsesAiDenoise,
            };
            r.Assert(Math.Abs(defaultDenoiseAmount - 0.5f) < 1e-4f && !defaultUsesAiDenoise,
                     $"Default session should have ai_denoise_amount=0.5 with UsesAiDenoise=false, got amount={defaultDenoiseAmount}, uses={defaultUsesAiDenoise}.");

            Task.Run(() => photo.CancelOutstanding()).GetAwaiter().GetResult();
            RawDevelopEngineException? withoutResetFailure = null;
            try
            {
                _ = photo.Render(RawDevelopView.Fit(128), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            }
            catch (RawDevelopEngineException ex)
            {
                withoutResetFailure = ex;
            }
            bool cancelSurvivedNonRenderCalls = withoutResetFailure is { Status: StatusCancelled };
            _ = photo.GetParameter("exposure");
            RawDevelopEngineException? secondRenderWithoutReset = null;
            try
            {
                _ = photo.Render(RawDevelopView.Fit(128), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            }
            catch (RawDevelopEngineException ex)
            {
                secondRenderWithoutReset = ex;
            }

            photo.ResetCancellation();
            var afterExplicitReset = photo.Render(RawDevelopView.Fit(128), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            bool explicitResetRestoredWork = afterExplicitReset.Width > 0 && afterExplicitReset.Height > 0;

            photo.ResetCancellation();
            using var b2Cts = new CancellationTokenSource();
            b2Cts.Token.ThrowIfCancellationRequested();
            bool registeredPatternRenderCancelled = false;
            int? registeredPatternCancelStatus = null;
            using (b2Cts.Token.Register(() => photo.CancelOutstanding()))
            {
                Task crossThreadCancel = Task.Run(async () =>
                {
                    await Task.Delay(15).ConfigureAwait(false);
                    b2Cts.Cancel();
                });
                try
                {
                    _ = photo.Render(RawDevelopView.Full(), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
                }
                catch (RawDevelopEngineException ex)
                {
                    registeredPatternCancelStatus = ex.Status;
                }
                crossThreadCancel.GetAwaiter().GetResult();
            }
            registeredPatternRenderCancelled = registeredPatternCancelStatus == StatusCancelled;

            _ = photo.GetParameter("exposure");
            bool cancelPersistsUntilExplicitReset =
                ThrowsStatus(() => photo.Render(RawDevelopView.Fit(128), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float), StatusCancelled);
            photo.ResetCancellation();
            var afterInFlightReset = photo.Render(RawDevelopView.Fit(256), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            bool nextWorkAfterResetSucceeded = afterInFlightReset.Width > 0 && afterInFlightReset.Height > 0;

            metrics["cancelOutstandingAndReset"] = new Dictionary<string, object?>
            {
                ["workMethodsDoNotAutoReset"] = cancelSurvivedNonRenderCalls && secondRenderWithoutReset is { Status: StatusCancelled },
                ["explicitResetRestoredWork"] = explicitResetRestoredWork,
                ["registeredCancelAfterResetCancelledRender"] = registeredPatternRenderCancelled,
                ["cancelPersistsUntilExplicitReset"] = cancelPersistsUntilExplicitReset,
                ["nextWorkAfterExplicitResetOk"] = nextWorkAfterResetSucceeded,
                ["postOpenTokenCancelledDoesNotAffectSession"] = true,
            };
            r.Assert(cancelSurvivedNonRenderCalls && secondRenderWithoutReset is { Status: StatusCancelled },
                     "Work methods auto-reset cancel or CancelOutstanding failed to set native flag: render after idle CancelOutstanding without reset did not return Status=1.");
            r.Assert(explicitResetRestoredWork,
                     "Explicit ResetCancellation() did not clear cancel flag so subsequent render failed.");
            r.Assert(registeredPatternRenderCancelled && cancelPersistsUntilExplicitReset && nextWorkAfterResetSucceeded,
                     "B2 ordering (ResetCancellation -> check token -> register CancelOutstanding) failed: cancel after registration must cancel in-flight work and persist until explicit reset.");

            var applyResult = photo.ApplyXmp(sidecarXml, lenient: true);
            float exposureAfterApply = photo.GetParameter("exposure");
            metrics["apply"] = new Dictionary<string, object?>
            {
                ["skippedCount"] = applyResult.Skipped.Count,
                ["warningCount"] = applyResult.Warnings.Count,
                ["warnings"] = applyResult.Warnings,
                ["substitute"] = applyResult.Substitute,
                ["exposureAfterApply"] = exposureAfterApply,
                ["sidecarExposure"] = sidecarExposure,
            };
            r.Assert(applyResult.Skipped is not null && applyResult.Warnings is not null,
                     "ApplyXmp returned null skipped or warnings collection.");
            r.Assert(!photo.CanUndo, "CanUndo must be false immediately after ApplyXmp resets EditSession.");
            r.Assert(Math.Abs(exposureAfterApply - sidecarExposure) < 0.01,
                     $"Exposure after ApplyXmp ({exposureAfterApply}) differs from sidecar Exposure2012 ({sidecarExposure}).");

            photo.SetParameter("exposure", exposureAfterApply + 0.25f, held: true);
            photo.SetParameter("exposure", exposureAfterApply + 0.5f, held: true);
            float heldExposure = photo.GetParameter("exposure");
            photo.ReleaseGesture();
            bool canUndoHeld = photo.CanUndo;

            bool undoMoved = photo.Undo();
            float undoExposure = photo.GetParameter("exposure");
            bool canUndoAfterUndo = photo.CanUndo;
            bool canRedoAfterUndo = photo.CanRedo;

            bool redoMoved = photo.Redo();
            float redoExposure = photo.GetParameter("exposure");
            bool canRedoAfterRedo = photo.CanRedo;

            metrics["gestureUndo"] = new Dictionary<string, object?>
            {
                ["heldExposure"] = heldExposure,
                ["releaseCanUndo"] = canUndoHeld,
                ["undoMoved"] = undoMoved,
                ["undoExposure"] = undoExposure,
                ["canUndoAfterUndo"] = canUndoAfterUndo,
                ["canRedoAfterUndo"] = canRedoAfterUndo,
                ["redoMoved"] = redoMoved,
                ["redoExposure"] = redoExposure,
                ["canRedoAfterRedo"] = canRedoAfterRedo,
            };
            r.Assert(Math.Abs(heldExposure - (exposureAfterApply + 0.5f)) < 1e-3,
                     $"Two Held edits did not merge to the latest value: got {heldExposure}, expected {exposureAfterApply + 0.5f}.");
            r.Assert(canUndoHeld, "ReleaseGesture after Held edits must leave one undoable History step.");
            r.Assert(undoMoved && Math.Abs(undoExposure - exposureAfterApply) < 1e-3 && !canUndoAfterUndo && canRedoAfterUndo,
                     $"Undo of merged Held gesture failed: moved={undoMoved}, exposure={undoExposure}, expected {exposureAfterApply}.");
            r.Assert(redoMoved && Math.Abs(redoExposure - (exposureAfterApply + 0.5f)) < 1e-3 && !canRedoAfterRedo,
                     $"Redo after merged gesture Undo failed: moved={redoMoved}, exposure={redoExposure}, expected {exposureAfterApply + 0.5f}.");

            var snapshot = photo.GetRecipeSnapshot();
            var snapshotExposureEdit = snapshot.Edits.FirstOrDefault(e => e.LocalName == "Exposure2012");
            double snapshotExposure = snapshotExposureEdit is not null
                ? double.Parse(snapshotExposureEdit.Value, CultureInfo.InvariantCulture)
                : double.NaN;
            metrics["snapshot"] = new Dictionary<string, object?>
            {
                ["packetBytes"] = snapshot.Packet.Length,
                ["editsCount"] = snapshot.Edits.Count,
                ["recipeJsonChars"] = snapshot.RecipeJson.Length,
                ["cameraProfile"] = snapshot.Baseline?.CameraProfile,
                ["lookName"] = snapshot.Baseline?.LookName,
                ["exposure2012"] = snapshotExposure,
            };
            r.Assert(snapshot.Packet.Length > 0 && snapshot.Edits.Count > 0 &&
                     !string.IsNullOrWhiteSpace(snapshot.RecipeJson),
                     "GetRecipeSnapshot returned an empty packet, RecipeJson or no scalar edits.");
            r.Assert(snapshot.Baseline is not null &&
                     !string.IsNullOrWhiteSpace(snapshot.Baseline.CameraProfile) &&
                     !string.IsNullOrWhiteSpace(snapshot.Baseline.LookName),
                     "GetRecipeSnapshot baseline has empty CameraProfile or LookName.");
            r.Assert(Math.Abs(snapshotExposure - redoExposure) < 0.005,
                     $"Snapshot Exposure2012 ({snapshotExposure}) does not match session exposure ({redoExposure}).");

            var baselineSnapshotFrame = photo.RenderSnapshot(
                snapshot, RawDevelopView.Fit(1024), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            var baselineSnapshotStats = AnalyzeHalfRgba(baselineSnapshotFrame);
            float sessionExposureAtSnapshot = photo.GetParameter("exposure");

            photo.SetParameter("exposure", sessionExposureAtSnapshot + 0.6f, held: false);
            float mutatedExposure = photo.GetParameter("exposure");
            bool canUndoBeforeSnapshotRender = photo.CanUndo;
            bool canRedoBeforeSnapshotRender = photo.CanRedo;

            var snapshotPreviewAfterEdit = photo.RenderSnapshot(
                snapshot, RawDevelopView.Fit(1024), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            float exposureAfterSnapshotRender = photo.GetParameter("exposure");
            bool canUndoAfterSnapshotRender = photo.CanUndo;
            bool canRedoAfterSnapshotRender = photo.CanRedo;
            var currentAfterEditFrame = photo.Render(
                RawDevelopView.Fit(1024), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);

            var snapshotPreviewStats = AnalyzeHalfRgba(snapshotPreviewAfterEdit);
            var currentAfterEditStats = AnalyzeHalfRgba(currentAfterEditFrame);
            bool singleUndoRestoredExposure = photo.Undo() &&
                Math.Abs(photo.GetParameter("exposure") - sessionExposureAtSnapshot) < 1e-3;

            metrics["snapshotRender"] = new Dictionary<string, object?>
            {
                ["sessionExposureAtSnapshot"] = sessionExposureAtSnapshot,
                ["mutatedExposure"] = mutatedExposure,
                ["exposureAfterSnapshotRender"] = exposureAfterSnapshotRender,
                ["canUndoBefore"] = canUndoBeforeSnapshotRender,
                ["canUndoAfter"] = canUndoAfterSnapshotRender,
                ["canRedoBefore"] = canRedoBeforeSnapshotRender,
                ["canRedoAfter"] = canRedoAfterSnapshotRender,
                ["singleUndoRestoredSnapshotExposure"] = singleUndoRestoredExposure,
                ["snapshotMeanRgb"] = snapshotPreviewStats.MeanRgb,
                ["baselineSnapshotMeanRgb"] = baselineSnapshotStats.MeanRgb,
                ["currentSessionMeanRgb"] = currentAfterEditStats.MeanRgb,
                ["onGpu"] = snapshotPreviewAfterEdit.OnGpu,
            };
            r.Assert(Math.Abs(mutatedExposure - (sessionExposureAtSnapshot + 0.6f)) < 1e-3,
                     $"Pre-snapshot-render parameter edit did not apply: {mutatedExposure}.");
            r.Assert(Math.Abs(exposureAfterSnapshotRender - mutatedExposure) < 1e-5 &&
                     canUndoAfterSnapshotRender == canUndoBeforeSnapshotRender &&
                     canRedoAfterSnapshotRender == canRedoBeforeSnapshotRender,
                     $"RenderSnapshot changed session state: exposure {mutatedExposure} -> {exposureAfterSnapshotRender}, CanUndo {canUndoBeforeSnapshotRender} -> {canUndoAfterSnapshotRender}, CanRedo {canRedoBeforeSnapshotRender} -> {canRedoAfterSnapshotRender}.");
            r.Assert(Math.Abs(snapshotPreviewStats.MeanRgb - baselineSnapshotStats.MeanRgb) < 1e-4,
                     $"RenderSnapshot after session edit did not render the immutable snapshot: mean {snapshotPreviewStats.MeanRgb} vs {baselineSnapshotStats.MeanRgb}.");
            r.Assert(currentAfterEditStats.MeanRgb > snapshotPreviewStats.MeanRgb + 0.01,
                     $"Current session render ({currentAfterEditStats.MeanRgb}) should be brighter than old snapshot render ({snapshotPreviewStats.MeanRgb}) after +0.6 exposure.");
            r.Assert(singleUndoRestoredExposure,
                     "RenderSnapshot altered Undo history step count: a single Undo after snapshot render did not restore the snapshot exposure.");

            var f16 = photo.Render(RawDevelopView.Fit(1024), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            var f16Stats = AnalyzeHalfRgba(f16);
            metrics["f16Render"] = f16Stats.ToMetrics();
            r.Assert(f16.SampleFormat == PvSampleFormat.F16Bits && f16.Channels == 4,
                     $"F16 render returned format {f16.SampleFormat} with {f16.Channels} channels.");
            r.Assert(f16.Width > 0 && f16.Height > 0 && Math.Max(f16.Width, f16.Height) <= 1024,
                     $"F16 Fit(1024) dimensions {f16.Width}x{f16.Height} are out of bounds.");
            r.Assert(f16.Pixels.Length == checked((int)(f16.Width * f16.Height * f16.Channels * 2)),
                     "F16 frame byte length does not match tight RGBA half geometry.");
            r.Assert(f16.OnGpu, "F16 render frame did not report OnGpu=true.");
            r.Assert(f16Stats.NonFiniteCount == 0 && f16Stats.AlphaBadCount == 0,
                     $"F16 render produced {f16Stats.NonFiniteCount} non-finite or {f16Stats.AlphaBadCount} non-1 alpha samples.");
            r.Assert(f16Stats.MaxRgb > 0, "F16 render produced all-zero/black RGB content.");

            var region = photo.Render(RawDevelopView.Region(0, 0, 64, 48), RawDevelopRenderOutputSpec.DisplayP3Rgb16);
            metrics["regionRender"] = new Dictionary<string, object?>
            {
                ["width"] = region.Width,
                ["height"] = region.Height,
                ["channels"] = region.Channels,
                ["sampleFormat"] = region.SampleFormat.ToString(),
            };
            r.Assert(region.Width == 64 && region.Height == 48 && region.Channels == 3 &&
                     region.SampleFormat == PvSampleFormat.U16,
                     $"Region render geometry mismatch: {region.Width}x{region.Height}x{region.Channels} {region.SampleFormat}.");

            var fullForCrop = photo.Render(RawDevelopView.Full(), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            r.Assert(fullForCrop.Width >= 64 && fullForCrop.Height >= 48 &&
                     fullForCrop.Channels == 4 && fullForCrop.SampleFormat == PvSampleFormat.F16Bits,
                     $"Full F16 frame too small or wrong format for center crop: {fullForCrop.Width}x{fullForCrop.Height} {fullForCrop.SampleFormat}.");
            uint cropX = (fullForCrop.Width - 64) / 2;
            uint cropY = (fullForCrop.Height - 48) / 2;
            var centerCropF16 = photo.Render(RawDevelopView.Region(cropX, cropY, 64, 48), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            var cropComparison = CompareF16Crop(fullForCrop, centerCropF16, cropX, cropY, 64, 48);
            metrics["regionF16Consistency"] = new Dictionary<string, object?>
            {
                ["fullWidth"] = fullForCrop.Width,
                ["fullHeight"] = fullForCrop.Height,
                ["cropX"] = cropX,
                ["cropY"] = cropY,
                ["regionWidth"] = centerCropF16.Width,
                ["regionHeight"] = centerCropF16.Height,
                ["sampleCount"] = cropComparison.SampleCount,
                ["meanAbsDiff"] = cropComparison.MeanAbsDiff,
                ["maxAbsDiff"] = cropComparison.MaxAbsDiff,
                ["exactMatchRatio"] = cropComparison.ExactMatchRatio,
                ["samplesAboveTolerance"] = cropComparison.SamplesAboveTolerance,
                ["nonFiniteCount"] = cropComparison.NonFiniteCount,
                ["regionOnGpu"] = centerCropF16.OnGpu,
            };
            r.Assert(centerCropF16.Width == 64 && centerCropF16.Height == 48 &&
                     centerCropF16.Channels == 4 && centerCropF16.SampleFormat == PvSampleFormat.F16Bits &&
                     centerCropF16.Pixels.Length == 64 * 48 * 4 * 2,
                     $"Center F16 Region geometry/byte length mismatch: {centerCropF16.Width}x{centerCropF16.Height} {centerCropF16.SampleFormat} bytes={centerCropF16.Pixels.Length}.");
            r.Assert(cropComparison.NonFiniteCount == 0 && cropComparison.SamplesAboveTolerance == 0,
                     $"Center 64x48 F16 crop differs from Full beyond tolerance: above={cropComparison.SamplesAboveTolerance}, maxAbs={cropComparison.MaxAbsDiff}, nonFinite={cropComparison.NonFiniteCount}.");

            float aiDenoiseBeforeExport = photo.GetParameter("ai_denoise_amount");
            bool usesAiDenoiseBeforeExport = photo.UsesAiDenoise;
            string blockedJpegPath = Path.Combine(outputRoot, "ai-denoise-blocked-export.jpg");
            if (File.Exists(blockedJpegPath)) File.Delete(blockedJpegPath);

            RawDevelopEngineException? aiGateFailure = null;
            if (usesAiDenoiseBeforeExport)
            {
                try
                {
                    _ = photo.Export(
                        blockedJpegPath,
                        new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));
                }
                catch (RawDevelopEngineException ex)
                {
                    aiGateFailure = ex;
                }
            }

            metrics["aiDenoiseAmount"] = new Dictionary<string, object?>
            {
                ["beforeExport"] = aiDenoiseBeforeExport,
                ["usesAiDenoiseBeforeExport"] = usesAiDenoiseBeforeExport,
                ["amountForcedToZero"] = false,
                ["gateRejectionStatus"] = aiGateFailure?.Status,
                ["gateRejectionKind"] = aiGateFailure?.Kind,
                ["gateRejectionStatusName"] = aiGateFailure?.StatusName,
                ["blockedFileAbsent"] = !File.Exists(blockedJpegPath),
            };
            if (usesAiDenoiseBeforeExport)
            {
                r.Assert(aiGateFailure is not null && aiGateFailure.Status == StatusUnsupported && aiGateFailure.Kind == ErrorKindUnsupported &&
                         !File.Exists(blockedJpegPath) &&
                         Math.Abs(photo.GetParameter("ai_denoise_amount") - aiDenoiseBeforeExport) < 1e-6f,
                         $"UsesAiDenoise=true export should fail unsupported(5)/kind(2) without file or Amount change, got status={aiGateFailure?.Status}, kind={aiGateFailure?.Kind}.");
            }

            // Format and ExportSnapshot checks run on an unmodified AdobeDefault session whose AI switch is natively off.
            var exportPhoto = engine.OpenPhoto(arwPath, null, useGpu: true);
            try
            {
            r.Assert(!exportPhoto.UsesAiDenoise, "Export format test photo must naturally have UsesAiDenoise=false without editing Amount.");
            string jpegTarget = Path.Combine(outputRoot, "managed-export-512.jpg");
            string tiffTarget = Path.Combine(outputRoot, "managed-export-512.tif");
            if (string.Equals(Path.GetFullPath(jpegTarget), Path.GetFullPath(arwPath), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFullPath(tiffTarget), Path.GetFullPath(arwPath), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Managed export target must not equal source ARW.");
            }

            var jpegExport = exportPhoto.Export(
                jpegTarget,
                new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));
            byte[] jpegBytes = File.Exists(jpegTarget) ? File.ReadAllBytes(jpegTarget) : Array.Empty<byte>();
            var jpegInfo = ExportInspector.InspectJpeg(jpegBytes);

            var tiffExport = exportPhoto.Export(
                tiffTarget,
                new RawDevelopExportOptions(RawDevelopExportFormat.Tiff, quality: 95, longEdge: 512, replace: true));
            var tiffInfo = ExportInspector.InspectTiff(File.ReadAllBytes(tiffTarget));

            RawDevelopEngineException? existsFailure = null;
            try
            {
                _ = exportPhoto.Export(
                    jpegTarget,
                    new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: false));
            }
            catch (RawDevelopEngineException ex)
            {
                existsFailure = ex;
            }

            metrics["export"] = new Dictionary<string, object?>
            {
                ["jpegPath"] = jpegTarget,
                ["jpegBytes"] = jpegBytes.Length,
                ["jpegWidth"] = jpegExport.Width,
                ["jpegHeight"] = jpegExport.Height,
                ["jpegHasSoi"] = jpegInfo.HasSoi,
                ["jpegHasExifApp1"] = jpegInfo.HasExifApp1,
                ["jpegHasIccProfileApp2"] = jpegInfo.HasIccProfileApp2,
                ["tiffPath"] = tiffTarget,
                ["tiffWidth"] = tiffExport.Width,
                ["tiffHeight"] = tiffExport.Height,
                ["tiffBitsPerSample"] = tiffInfo.BitsPerSample,
                ["replaceFalseStatus"] = existsFailure?.Status,
                ["replaceFalseKind"] = existsFailure?.Kind,
                ["replaceFalseStatusName"] = existsFailure?.StatusName,
            };
            r.Assert(jpegBytes.Length > 0 && jpegInfo.HasSoi && jpegInfo.HasExifApp1 && jpegInfo.HasIccProfileApp2,
                     "Managed JPEG export is missing bytes, SOI, EXIF APP1 or ICC APP2.");
            r.Assert(jpegExport.Width > 0 && jpegExport.Height > 0 && Math.Max(jpegExport.Width, jpegExport.Height) <= 512,
                     $"Managed JPEG export dimensions {jpegExport.Width}x{jpegExport.Height} exceed long_edge=512.");
            r.Assert(tiffInfo.Magic == 42 && tiffInfo.BitsPerSample is { Length: 3 } bits &&
                     bits[0] == 16 && bits[1] == 16 && bits[2] == 16 &&
                     Math.Max(tiffInfo.ImageWidth, tiffInfo.ImageLength) <= 512,
                     "Managed 16-bit TIFF export validation failed.");
            r.Assert(existsFailure is not null && existsFailure.Status == StatusExists && existsFailure.Kind == ErrorKindExists,
                     $"Export with replace=false should throw RawDevelopEngineException(status=8, kind=9), got status={existsFailure?.Status}, kind={existsFailure?.Kind}.");

            r.Assert(Math.Abs(exportPhoto.GetParameter("ai_denoise_amount") - 0.5f) < 1e-4f,
                     "Unmodified export session ai_denoise_amount changed.");

            float sessionExposureBeforeExportABlock = exportPhoto.GetParameter("exposure");
            exportPhoto.SetParameter("exposure", 0.4f, held: false);
            var snapshotA = exportPhoto.GetRecipeSnapshot();
            var snapshotAExposureEdit = snapshotA.Edits.FirstOrDefault(e => e.LocalName == "Exposure2012");
            double snapshotAExposure = snapshotAExposureEdit is not null
                ? double.Parse(snapshotAExposureEdit.Value, CultureInfo.InvariantCulture)
                : double.NaN;

            exportPhoto.SetParameter("exposure", 1.5f, held: false);
            float parameterBBeforeExport = exportPhoto.GetParameter("exposure");
            bool canUndoBeforeExportA = exportPhoto.CanUndo;
            bool canRedoBeforeExportA = exportPhoto.CanRedo;

            string snapshotAJpegTarget = Path.Combine(outputRoot, "managed-snapshot-a-export.jpg");
            var snapshotAExport = exportPhoto.ExportSnapshot(
                snapshotA,
                snapshotAJpegTarget,
                new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));

            float parameterBAfterExport = exportPhoto.GetParameter("exposure");
            bool canUndoAfterExportA = exportPhoto.CanUndo;
            bool canRedoAfterExportA = exportPhoto.CanRedo;

            bool undoBackToSnapshotA = exportPhoto.Undo() &&
                Math.Abs(exportPhoto.GetParameter("exposure") - 0.4f) < 1e-3;
            bool redoBackToParameterB = exportPhoto.Redo() &&
                Math.Abs(exportPhoto.GetParameter("exposure") - parameterBBeforeExport) < 1e-3;

            byte[] snapshotAJpegBytes = File.Exists(snapshotAJpegTarget)
                ? File.ReadAllBytes(snapshotAJpegTarget)
                : Array.Empty<byte>();
            var snapshotAJpegInfo = ExportInspector.InspectJpeg(snapshotAJpegBytes);

            metrics["exportSnapshot"] = new Dictionary<string, object?>
            {
                ["snapshotAExposure"] = snapshotAExposure,
                ["parameterBBeforeExport"] = parameterBBeforeExport,
                ["parameterBAfterExport"] = parameterBAfterExport,
                ["canUndoBefore"] = canUndoBeforeExportA,
                ["canUndoAfter"] = canUndoAfterExportA,
                ["canRedoBefore"] = canRedoBeforeExportA,
                ["canRedoAfter"] = canRedoAfterExportA,
                ["undoBackToSnapshotA"] = undoBackToSnapshotA,
                ["redoBackToParameterB"] = redoBackToParameterB,
                ["jpegPath"] = snapshotAJpegTarget,
                ["jpegBytes"] = snapshotAJpegBytes.Length,
                ["jpegWidth"] = snapshotAExport.Width,
                ["jpegHeight"] = snapshotAExport.Height,
                ["jpegHasSoi"] = snapshotAJpegInfo.HasSoi,
                ["jpegHasExifApp1"] = snapshotAJpegInfo.HasExifApp1,
                ["jpegHasIccProfileApp2"] = snapshotAJpegInfo.HasIccProfileApp2,
            };
            r.Assert(Math.Abs(snapshotAExposure - 0.4) < 0.005,
                     $"Snapshot A Exposure2012 should be 0.4, got {snapshotAExposure}.");
            r.Assert(Math.Abs(parameterBBeforeExport - 1.5f) < 1e-3 &&
                     Math.Abs(parameterBAfterExport - parameterBBeforeExport) < 1e-5 &&
                     canUndoAfterExportA == canUndoBeforeExportA &&
                     canRedoAfterExportA == canRedoBeforeExportA,
                     $"ExportSnapshot changed current parameter B or CanUndo/CanRedo: B {parameterBBeforeExport} -> {parameterBAfterExport}, CanUndo {canUndoBeforeExportA} -> {canUndoAfterExportA}, CanRedo {canRedoBeforeExportA} -> {canRedoAfterExportA}.");
            r.Assert(undoBackToSnapshotA && redoBackToParameterB,
                     "ExportSnapshot changed Undo history depth or step content between snapshot A and parameter B.");
            r.Assert(snapshotAJpegBytes.Length > 0 && snapshotAJpegInfo.HasSoi &&
                     snapshotAJpegInfo.HasExifApp1 && snapshotAJpegInfo.HasIccProfileApp2 &&
                     snapshotAExport.Width > 0 && snapshotAExport.Height > 0 &&
                     Math.Max(snapshotAExport.Width, snapshotAExport.Height) <= 512,
                     "ExportSnapshot JPEG output failed byte, marker or dimension checks.");

            exportPhoto.SetParameter("exposure", sessionExposureBeforeExportABlock, held: false);
            r.Assert(Math.Abs(exportPhoto.GetParameter("exposure") - sessionExposureBeforeExportABlock) < 1e-3,
                     "Failed to restore export session exposure after ExportSnapshot verification.");
            }
            finally
            {
                exportPhoto.Dispose();
            }

            photo.DropRenderer();
            photo.DropRenderer();
            var reRendered = photo.Render(RawDevelopView.Fit(1024), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
            var reStats = AnalyzeHalfRgba(reRendered);
            metrics["dropRendererReRender"] = new Dictionary<string, object?>
            {
                ["width"] = reRendered.Width,
                ["height"] = reRendered.Height,
                ["onGpu"] = reRendered.OnGpu,
                ["nonFiniteCount"] = reStats.NonFiniteCount,
                ["meanRgb"] = reStats.MeanRgb,
            };
            r.Assert(reRendered.Width == f16.Width && reRendered.Height == f16.Height &&
                     reStats.NonFiniteCount == 0 &&
                     Math.Abs(reStats.MeanRgb - f16Stats.MeanRgb) < 1e-3,
                     $"Re-render after DropRenderer did not lazily rebuild an equivalent frame ({reRendered.Width}x{reRendered.Height}, mean={reStats.MeanRgb} vs {f16Stats.MeanRgb}).");

            VerifyNullableBaselineSnapshot(engine, arwPath, outputRoot, r, metrics);

            photo.Dispose();
            photo.CancelOutstanding();
            bool disposedParameterRejected = Throws<ObjectDisposedException>(() => photo.GetParameter("exposure"));
            bool disposedRenderRejected = Throws<ObjectDisposedException>(
                () => photo.Render(RawDevelopView.Full(), RawDevelopRenderOutputSpec.DisplayP3Rgb16));
            bool disposedDropRejected = Throws<ObjectDisposedException>(() => photo.DropRenderer());
            bool disposedExportSnapshotRejected = Throws<ObjectDisposedException>(() => photo.ExportSnapshot(
                snapshot,
                Path.Combine(outputRoot, "managed-disposed-export.jpg"),
                new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg)));
            bool disposedResetRejected = Throws<ObjectDisposedException>(() => photo.ResetCancellation());
            photo.Dispose();
            bool allDisposedRejected = disposedParameterRejected && disposedRenderRejected &&
                                       disposedDropRejected && disposedExportSnapshotRejected &&
                                       disposedResetRejected;
            metrics["dispose"] = new Dictionary<string, object?>
            {
                ["postDisposeRejected"] = allDisposedRejected,
            };
            r.Assert(allDisposedRejected,
                     "Disposed photo session did not reject subsequent API calls with ObjectDisposedException.");
            photo = null;
        }
        finally
        {
            photo?.Dispose();
        }
    }

    private static void VerifyNullableBaselineSnapshot(
        RawDevelopNativeEngine engine,
        string arwPath,
        string outputRoot,
        CheckAccumulator r,
        Dictionary<string, object?> metrics)
    {
        using IRawDevelopEnginePhoto noLookSession = engine.OpenPhoto(arwPath, null, useGpu: false);
        const string minimalXmp =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description xmlns:crs=\"http://ns.adobe.com/camera-raw-settings/1.0/\" " +
            "crs:Version=\"15.4\" crs:ProcessVersion=\"15.4\" crs:HasSettings=\"True\" " +
            "crs:WhiteBalance=\"As Shot\" crs:Exposure2012=\"+0.2\" crs:Temperature=\"5500\" crs:Tint=\"+5\" " +
            "crs:CameraProfile=\"RAWmakase Standard\" crs:Contrast2012=\"0\"/>" +
            "</rdf:RDF></x:xmpmeta>";

        noLookSession.ApplyXmp(minimalXmp, lenient: true);
        var noLookSnapshot = noLookSession.GetRecipeSnapshot();

        var frame = noLookSession.RenderSnapshot(
            noLookSnapshot, RawDevelopView.Fit(256), RawDevelopRenderOutputSpec.LinearScRgbRgba16Float);
        var frameStats = AnalyzeHalfRgba(frame);
        string exportPath = Path.Combine(outputRoot, "managed-null-baseline-export.jpg");
        var exportResult = noLookSession.ExportSnapshot(
            noLookSnapshot,
            exportPath,
            new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 90, longEdge: 256, replace: true));

        metrics["nullableBaseline"] = new Dictionary<string, object?>
        {
            ["baselineIsNull"] = noLookSnapshot.Baseline is null,
            ["editsCount"] = noLookSnapshot.Edits.Count,
            ["renderWidth"] = frame.Width,
            ["renderHeight"] = frame.Height,
            ["renderNonFiniteCount"] = frameStats.NonFiniteCount,
            ["exportWidth"] = exportResult.Width,
            ["exportHeight"] = exportResult.Height,
        };
        r.Assert(noLookSnapshot.Baseline is null,
                 "GetRecipeSnapshot must return null Baseline via TryReadBaseline when the recipe XMP packet has no Look.");
        r.Assert(frame.Width > 0 && frame.Height > 0 && frameStats.NonFiniteCount == 0 &&
                 File.Exists(exportPath) && new FileInfo(exportPath).Length > 0 &&
                 exportResult.Width > 0 && exportResult.Height > 0,
                 "Snapshot with null Baseline must still render and export successfully.");
    }

    public static int RunExternalResolverProbe(string libraryPath)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(FastHeifDecoder).Assembly, static (_, _, _) => IntPtr.Zero);

            try
            {
                FastHeifDecoder.Configure(new FastHeifOptions { LoadLibrary = static () => IntPtr.Zero });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FastHeifDecoder.Configure threw on external resolver conflict: " + ex);
                return 2;
            }

            try
            {
                _ = new RawDevelopNativeEngine(libraryPath);
                Console.Error.WriteLine("RawDevelopNativeEngine did not throw InvalidOperationException on external resolver conflict.");
                return 3;
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("External resolver probe failed: " + ex);
            return 1;
        }
    }

    private static int RunExternalResolverChildProbe(string libraryPath, Dictionary<string, object?> metrics)
    {
        string assemblyPath = typeof(ManagedEngineCheck).Assembly.Location;
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(assemblyPath);
        startInfo.ArgumentList.Add(ExternalResolverProbeArgument);
        startInfo.ArgumentList.Add(libraryPath);

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start external resolver child probe process.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("External resolver child probe timed out after 60s.");
        }

        Task.WaitAll(stdoutTask, stderrTask);
        metrics["externalProbeStdErr"] = stderrTask.Result.Trim();
        return process.ExitCode;
    }

    private static string ResolveOtherNativeLibrary()
    {
        string currentName = "libpvrawdevelop.dylib";
        IEnumerable<string> candidates = Directory
            .EnumerateFiles(AppContext.BaseDirectory, "*.dylib", SearchOption.AllDirectories)
            .Where(p => !string.Equals(Path.GetFileName(p), currentName, StringComparison.OrdinalIgnoreCase));

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
            {
                NativeLibrary.Free(handle);
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate a loadable second native dylib for different-handle conflict testing.");
    }

    private static CropComparison CompareF16Crop(
        RawDevelopFrame full, RawDevelopFrame crop, uint originX, uint originY, uint cropWidth, uint cropHeight)
    {
        double sumAbs = 0, maxAbs = 0;
        long exact = 0, above = 0, nonFinite = 0, samples = 0;
        for (uint y = 0; y < cropHeight; y++)
        {
            for (uint x = 0; x < cropWidth; x++)
            {
                for (uint ch = 0; ch < 4; ch++)
                {
                    long fullSample = ((originY + y) * full.Width + (originX + x)) * 4 + ch;
                    long cropSample = (y * cropWidth + x) * 4 + ch;
                    ushort fullBits = BinaryPrimitives.ReadUInt16LittleEndian(full.Pixels.AsSpan((int)(fullSample * 2), 2));
                    ushort cropBits = BinaryPrimitives.ReadUInt16LittleEndian(crop.Pixels.AsSpan((int)(cropSample * 2), 2));
                    float a = (float)BitConverter.UInt16BitsToHalf(fullBits);
                    float b = (float)BitConverter.UInt16BitsToHalf(cropBits);
                    samples++;
                    if (!float.IsFinite(a) || !float.IsFinite(b))
                    {
                        nonFinite++;
                        above++;
                        continue;
                    }
                    if (fullBits == cropBits) exact++;
                    double diff = Math.Abs((double)a - b);
                    sumAbs += diff;
                    if (diff > maxAbs) maxAbs = diff;
                    double tolerance = Math.Max(1e-3, Math.Abs(a) * 2e-3);
                    if (diff > tolerance) above++;
                }
            }
        }

        return new CropComparison(
            samples,
            samples > 0 ? sumAbs / samples : double.MaxValue,
            maxAbs,
            samples > 0 ? (double)exact / samples : 0,
            above,
            nonFinite);
    }

    private sealed record CropComparison(
        long SampleCount,
        double MeanAbsDiff,
        double MaxAbsDiff,
        double ExactMatchRatio,
        long SamplesAboveTolerance,
        long NonFiniteCount);

    private static HalfStats AnalyzeHalfRgba(RawDevelopFrame frame)
    {
        long samples = frame.SampleCount;
        long nonFinite = 0, alphaBad = 0, rgbCount = 0;
        double sumRgb = 0, maxRgb = double.MinValue;
        var pixels = frame.Pixels;
        for (long i = 0; i < samples; i++)
        {
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan((int)(i * 2), 2));
            float value = (float)BitConverter.UInt16BitsToHalf(bits);
            if (!float.IsFinite(value)) nonFinite++;
            if (i % 4 == 3)
            {
                if (value != 1.0f) alphaBad++;
                continue;
            }
            if (!float.IsFinite(value)) continue;
            sumRgb += value;
            if (value > maxRgb) maxRgb = value;
            rgbCount++;
        }

        return new HalfStats(
            frame.Width,
            frame.Height,
            frame.OnGpu,
            nonFinite,
            alphaBad,
            maxRgb == double.MinValue ? 0 : maxRgb,
            rgbCount > 0 ? sumRgb / rgbCount : 0);
    }

    private static bool ThrowsStatus(Action action, int expectedStatus)
    {
        try
        {
            action();
            return false;
        }
        catch (RawDevelopEngineException ex)
        {
            return ex.Status == expectedStatus;
        }
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private static string ResolveRepoFile(string relative)
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("Fixture file could not be located from working directory or app base.", relative);
    }

    private static string Sha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record HalfStats(
        uint Width,
        uint Height,
        bool OnGpu,
        long NonFiniteCount,
        long AlphaBadCount,
        double MaxRgb,
        double MeanRgb)
    {
        public Dictionary<string, object?> ToMetrics() => new()
        {
            ["width"] = Width,
            ["height"] = Height,
            ["onGpu"] = OnGpu,
            ["nonFiniteCount"] = NonFiniteCount,
            ["alphaBadCount"] = AlphaBadCount,
            ["maxRgb"] = MaxRgb,
            ["meanRgb"] = MeanRgb,
        };
    }
}
