using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reactive.Concurrency;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using PhotoViewer.Apple;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.RawDevelopSession;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.RawDevelop;
using SkiaSharp;

namespace RawDevelopNativeCheck;

/// <summary>
/// Headless closed loop over production <see cref="RawDevelopSession"/> and <see cref="RawDevelopWindowViewModel"/>
/// on a real <see cref="RawDevelopNativeEngine"/>: sidecar Update preservation, no-sidecar Create+Update,
/// real materialized non-local session, export queue, memory trim/dispose, and session footprint delta.
/// </summary>
internal static class ManagedSessionCheck
{
    private const string Crs = XmpDevelopNamespaces.CameraRaw;
    private const string Rdf = XmpDevelopNamespaces.Rdf;
    private const long SessionFootprintDeltaLimitBytes = 50L * 1024 * 1024;

    public static async Task<CheckAccumulator> RunAsync(string arwPath, string libraryPath, string outputRoot)
    {
        var r = new CheckAccumulator("10_managed_session_closed_loop");
        var metrics = new Dictionary<string, object?>();
        r.Metrics["managedSession"] = metrics;

        string? sidecarFixturePath = null;
        string? sidecarFixtureShaBefore = null;
        string? sourceArwShaBefore = null;
        try
        {
            sidecarFixturePath = ResolveRepoFile("Fixtures/xmp/acr19-develop-sidecar.xmp");
            sidecarFixtureShaBefore = Sha256Hex(sidecarFixturePath);
            sourceArwShaBefore = Sha256Hex(arwPath);
        }
        catch (Exception ex)
        {
            r.Fail($"Fixture preflight failed: {ex.Message}");
            return r;
        }

        try
        {
            UiDispatcher.Initialize(new InlineUiDispatcher());
            UiDispatcher.Post(() => { });
        }
        catch (Exception ex)
        {
            r.Fail($"UiDispatcher initialization failed: {ex.Message}");
            return r;
        }

        var engine = new RawDevelopNativeEngine(libraryPath);
        var sink = new RecordingRefreshSink();
        var session = new RawDevelopSession(engine, refreshSink: sink, useGpu: true);
        var vm = new RawDevelopWindowViewModel(session);
        var propertyChanges = new ConcurrentQueue<string>();
        vm.PropertyChanged += (_, e) => propertyChanges.Enqueue(e.PropertyName ?? "");

        await RunPartAsync("mainSession", async () =>
        {
            await RunMainSessionFlowAsync(
                arwPath, sidecarFixturePath, outputRoot, session, vm, sink, propertyChanges, metrics, r);
        }, r).ConfigureAwait(false);

        try
        {
            await vm.DisposeAsync().ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            r.Fail($"Main session final DisposeAsync failed: {ex.Message}");
        }

        await RunPartAsync("noSidecarCreate", () =>
            RunNoSidecarCreateAsync(engine, arwPath, outputRoot, metrics, r), r).ConfigureAwait(false);

        await RunPartAsync("materializedSession", () =>
            RunMaterializedSessionAsync(engine, arwPath, outputRoot, metrics, r), r).ConfigureAwait(false);

        await RunPartAsync("sessionMemoryFootprint", () =>
            RunSessionMemoryFootprintAsync(engine, arwPath, outputRoot, metrics, r), r).ConfigureAwait(false);

        var sourceArwUnchanged = File.Exists(arwPath) && Sha256Hex(arwPath) == sourceArwShaBefore;
        var sidecarFixtureUnchanged = File.Exists(sidecarFixturePath) &&
                                      Sha256Hex(sidecarFixturePath) == sidecarFixtureShaBefore;
        metrics["sourceArwSha256Unchanged"] = sourceArwUnchanged;
        metrics["sidecarFixtureSha256Unchanged"] = sidecarFixtureUnchanged;
        metrics["mainSessionDisposed"] = !session.IsOpen && session.CurrentFile == null;
        r.Assert(sourceArwUnchanged, "Source ARW SHA-256 changed during managed session check.");
        r.Assert(sidecarFixtureUnchanged, "Sidecar fixture SHA-256 changed during managed session check.");
        r.Assert(session.IsOpen == false && session.CurrentFile == null, "Main session remained open after DisposeAsync.");
        return r;
    }

    private static async Task RunMainSessionFlowAsync(
        string sourceArwPath,
        string sidecarFixturePath,
        string outputRoot,
        RawDevelopSession session,
        RawDevelopWindowViewModel vm,
        RecordingRefreshSink sink,
        ConcurrentQueue<string> propertyChanges,
        Dictionary<string, object?> metrics,
        CheckAccumulator r)
    {
        var workDir = Path.Combine(outputRoot, "managed-session");
        Directory.CreateDirectory(workDir);
        var workRawPath = Path.Combine(workDir, "ManagedLoop.ARW");
        var workSidecarPath = Path.Combine(workDir, "ManagedLoop.xmp");
        if (SamePath(workRawPath, sourceArwPath) || SamePath(workRawPath, sidecarFixturePath) ||
            SamePath(workSidecarPath, workRawPath))
        {
            throw new InvalidOperationException("Working copy paths overlap fixture or source paths.");
        }

        File.Copy(sourceArwPath, workRawPath, overwrite: true);
        File.Copy(sidecarFixturePath, workSidecarPath, overwrite: true);
        var workRawShaBefore = Sha256Hex(workRawPath);
        var rawRef = new LocalFileRef(workRawPath);
        var sidecarRef = new LocalFileRef(workSidecarPath);

        await vm.OpenAsync(rawRef).ConfigureAwait(false);
        await vm.WaitForIdle().ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);

        var beforeFrameAtOpen = session.BeforeFrame;
        r.Assert(session.IsOpen && session.HasSidecar && session.Support.CanWriteSidecar,
                 "Session did not open local RAW with writable sidecar support.");
        r.Assert(session.IsReadOnlyPreview && session.CanUnlockForEditing && !session.CanEdit,
                 "Expected lenient read-only preview after sidecar apply.");
        r.Assert(vm.IsReadOnlyPreview && vm.CanUnlockForEditing && !vm.CanEdit, "VM did not project read-only preview state.");

        session.UnlockForEditing();
        r.Assert(!session.IsReadOnlyPreview && session.CanEdit && !session.CanUnlockForEditing,
                 "UnlockForEditing did not transition session to editable.");
        r.Assert(vm.CanEdit && !vm.IsReadOnlyPreview, "VM did not project unlocked editable state.");
        r.Assert(beforeFrameAtOpen != null && session.BeforeRecipe != null && session.Frame != null && !session.IsDirty,
                 "BeforeFrame, BeforeRecipe or initial Frame missing after open.");

        double beforeMeanAtOpen = MeanLinearRgb(beforeFrameAtOpen!);
        double baseExposure = ReadExposureEdit(session.BeforeRecipe!);

        await session.SetParameterAsync("exposure", (float)(baseExposure + 0.5), held: true).ConfigureAwait(false);
        await session.SetParameterAsync("exposure", (float)(baseExposure + 1.0), held: true).ConfigureAwait(false);
        await session.ReleaseGestureAsync().ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);

        var afterFrame = session.Frame;
        double afterMean = afterFrame is not null ? MeanLinearRgb(afterFrame) : 0;
        r.Assert(afterFrame != null && afterFrame.OnGpu && session.CanUndo && !session.CanRedo && session.IsDirty,
                 "Held gesture + Release did not yield CanUndo/dirty GPU latest Frame.");
        r.Assert(ReferenceEquals(beforeFrameAtOpen, session.BeforeFrame) &&
                 Math.Abs(MeanLinearRgb(session.BeforeFrame!) - beforeMeanAtOpen) < 1e-4,
                 "BeforeFrame changed during unsaved edits.");
        r.Assert(Math.Abs(afterMean - beforeMeanAtOpen) > 0.01,
                 $"Before/After frames did not differ in brightness ({beforeMeanAtOpen} vs {afterMean}).");

        bool undoMoved = await session.UndoAsync().ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);
        double undoMean = session.Frame is not null ? MeanLinearRgb(session.Frame) : 0;
        bool undoStateOk = undoMoved && !session.IsDirty && session.CanRedo && Math.Abs(undoMean - beforeMeanAtOpen) < 0.01;

        bool redoMoved = await session.RedoAsync().ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);
        double redoMean = session.Frame is not null ? MeanLinearRgb(session.Frame) : 0;
        bool redoStateOk = redoMoved && session.IsDirty && session.CanUndo && Math.Abs(redoMean - afterMean) < 0.01;
        r.Assert(undoStateOk && redoStateOk, $"Undo/Redo checks failed (undoMean={undoMean}, redoMean={redoMean}).");

        bool canUndoBeforeSnapshot = session.CanUndo;
        bool canRedoBeforeSnapshot = session.CanRedo;
        bool dirtyBeforeSnapshot = session.IsDirty;
        double currentMeanBeforeSnapshotRender = MeanLinearRgb(session.Frame!);
        var beforePreview = await session.RenderSnapshotAsync(session.BeforeRecipe!).ConfigureAwait(false);
        double beforePreviewMean = MeanLinearRgb(beforePreview);
        r.Assert(session.CanUndo == canUndoBeforeSnapshot && session.CanRedo == canRedoBeforeSnapshot &&
                 session.IsDirty == dirtyBeforeSnapshot &&
                 Math.Abs(MeanLinearRgb(session.Frame!) - currentMeanBeforeSnapshotRender) < 1e-4 &&
                 Math.Abs(beforePreviewMean - beforeMeanAtOpen) < 0.01,
                 "RenderSnapshotAsync(BeforeRecipe) changed history/dirty state or current Frame.");

        metrics["openAndEdit"] = new Dictionary<string, object?>
        {
            ["beforeMeanRgb"] = beforeMeanAtOpen,
            ["afterMeanRgb"] = afterMean,
            ["undoMeanRgb"] = undoMean,
            ["redoMeanRgb"] = redoMean,
            ["beforePreviewMeanRgb"] = beforePreviewMean,
            ["applySubstitute"] = session.ApplyResult?.Substitute,
            ["vmCurrentFileName"] = vm.CurrentFileName,
            ["vmCanUndo"] = vm.CanUndo,
            ["vmIsDirty"] = vm.IsDirty,
        };

        // SaveAsync: diff-only sidecar merge must not touch CameraProfile/Highlights/other defaults or add defaults.
        var sidecarBeforeSaveBytes = await ReadAllBytesAsync(sidecarRef).ConfigureAwait(false);
        var beforeMap = ReadCrsScalarMap(sidecarBeforeSaveBytes);
        var beforeTables = SnapshotTablePayloads(sidecarBeforeSaveBytes);
        var beforeFilter = FilterListOf(sidecarBeforeSaveBytes);
        var beforeRating = XmpRatingReader.ReadPacket(sidecarBeforeSaveBytes, XmpRatingSource.Sidecar);
        var beforeRecipeBeforeSave = session.BeforeRecipe;
        double beforeMeanPreSave = MeanLinearRgb(session.BeforeFrame!);
        int sinkCallsBeforeSave = sink.SnapshotCalls().Count;
        double expectedSavedExposure = baseExposure + 1.0;

        r.Assert(beforeMap.TryGetValue("CameraProfile", out var fixtureProfile) && fixtureProfile == "Adobe Standard",
                 $"Fixture precondition expected original CameraProfile=Adobe Standard, got {fixtureProfile}.");

        await session.SaveAsync().ConfigureAwait(false);

        var savedSidecarBytes = await ReadAllBytesAsync(sidecarRef).ConfigureAwait(false);
        var afterMap = ReadCrsScalarMap(savedSidecarBytes);
        double diskExposure = ParseScalar(savedSidecarBytes, "Exposure2012");
        var afterTables = SnapshotTablePayloads(savedSidecarBytes);
        var savedFilter = FilterListOf(savedSidecarBytes);
        var savedRating = XmpRatingReader.ReadPacket(savedSidecarBytes, XmpRatingSource.Sidecar);

        var beforeKeys = new HashSet<string>(beforeMap.Keys, StringComparer.Ordinal);
        var afterKeys = new HashSet<string>(afterMap.Keys, StringComparer.Ordinal);
        var addedKeys = afterKeys.Except(beforeKeys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var removedKeys = beforeKeys.Except(afterKeys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var changedNonTargetFields = beforeMap.Keys
            .Where(k => !string.Equals(k, "Exposure2012", StringComparison.Ordinal))
            .Where(k => !afterMap.TryGetValue(k, out var afterVal) || !string.Equals(afterVal, beforeMap[k], StringComparison.Ordinal))
            .OrderBy(x => x, StringComparer.Ordinal).ToList();

        string? profileAfter = afterMap.GetValueOrDefault("CameraProfile");
        string? highlightsBefore = beforeMap.GetValueOrDefault("Highlights2012");
        string? highlightsAfter = afterMap.GetValueOrDefault("Highlights2012");
        double savedBeforeMean = session.BeforeFrame is not null ? MeanLinearRgb(session.BeforeFrame) : 0;
        double savedAfterMean = session.Frame is not null ? MeanLinearRgb(session.Frame) : 0;
        var sinkCalls = sink.SnapshotCalls();
        bool refreshOk = sinkCalls.Count == sinkCallsBeforeSave + 1 &&
                         sinkCalls[^1].Count == 2 &&
                         sinkCalls[^1].Contains(rawRef.StorageId) &&
                         session.Sidecar is not null &&
                         sinkCalls[^1].Contains(session.Sidecar.StorageId);

        metrics["save"] = new Dictionary<string, object?>
        {
            ["cameraProfileBefore"] = fixtureProfile,
            ["cameraProfileAfter"] = profileAfter,
            ["highlightsBefore"] = highlightsBefore,
            ["highlightsAfter"] = highlightsAfter,
            ["originalCrsScalarCount"] = beforeMap.Count,
            ["addedCrsScalarKeys"] = addedKeys,
            ["removedCrsScalarKeys"] = removedKeys,
            ["changedNonTargetFields"] = changedNonTargetFields,
            ["nonTargetFieldsChecked"] = beforeMap.Count - (beforeMap.ContainsKey("Exposure2012") ? 1 : 0),
            ["exposureOnDisk"] = diskExposure,
            ["expectedExposure"] = expectedSavedExposure,
            ["tablesPreserved"] = beforeTables.Count > 0 && beforeTables.SequenceEqual(afterTables),
            ["filterListPreserved"] = beforeFilter is not null && savedFilter is not null && XNode.DeepEquals(beforeFilter, savedFilter),
            ["ratingPreserved"] = beforeRating.State == savedRating.State && beforeRating.Value == savedRating.Value,
            ["beforeMeanBeforeSave"] = beforeMeanPreSave,
            ["beforeMeanAfterSave"] = savedBeforeMean,
            ["afterMeanAfterSave"] = savedAfterMean,
            ["isDirtyAfterSave"] = session.IsDirty,
            ["refreshCallCount"] = sinkCalls.Count,
        };

        r.Assert(profileAfter == "Adobe Standard", $"Save replaced CameraProfile: got '{profileAfter}', expected 'Adobe Standard'.");
        r.Assert(highlightsAfter is not null && highlightsAfter == highlightsBefore,
                 $"Save changed Highlights2012: {highlightsBefore} -> {highlightsAfter}.");
        r.Assert(addedKeys.Count == 0 && removedKeys.Count == 0,
                 $"Save added or removed crs scalar keys: added=[{string.Join(",", addedKeys)}], removed=[{string.Join(",", removedKeys)}].");
        r.Assert(changedNonTargetFields.Count == 0,
                 $"Save changed non-target default/unknown scalar fields: [{string.Join(",", changedNonTargetFields)}].");
        r.Assert(!session.IsDirty && session.HasSidecar && !vm.IsDirty, "Session dirty flag did not clear after SaveAsync.");
        r.Assert(Math.Abs(diskExposure - expectedSavedExposure) < 0.01,
                 $"Saved sidecar Exposure2012 is {diskExposure}, expected {expectedSavedExposure}.");
        r.Assert(!ReferenceEquals(beforeRecipeBeforeSave, session.BeforeRecipe) && session.BeforeFrame is not null &&
                 Math.Abs(savedBeforeMean - savedAfterMean) < 0.01 && Math.Abs(savedBeforeMean - beforeMeanPreSave) > 0.01,
                 "BeforeRecipe/BeforeFrame did not advance to saved recipe on SaveAsync.");
        r.Assert(beforeTables.Count > 0 && beforeTables.SequenceEqual(afterTables), "Table_* payloads changed on SaveAsync.");
        r.Assert(beforeFilter is not null && savedFilter is not null && XNode.DeepEquals(beforeFilter, savedFilter),
                 "FilterList changed on SaveAsync.");
        r.Assert(beforeRating.State == savedRating.State && beforeRating.Value == savedRating.Value,
                 "Rating changed on SaveAsync.");
        r.Assert(refreshOk, $"Refresh sink did not receive exactly RAW + sidecar StorageIds (calls={sinkCalls.Count}).");
        r.Assert(Sha256Hex(workRawPath) == workRawShaBefore, "Working RAW changed during SaveAsync.");

        // Export gating by real UsesAiDenoise switch (reflected in session CanExport for an open active session).
        float aiDenoiseAmountBeforeExportBlock = session.AiDenoiseAmount;
        bool usesAiDenoise = !session.CanExport;
        var exportMetrics = new Dictionary<string, object?>
        {
            ["usesAiDenoise"] = usesAiDenoise,
            ["aiDenoiseAmountBefore"] = aiDenoiseAmountBeforeExportBlock,
            ["aiDenoiseAmountForcedToZero"] = false,
        };
        metrics["export"] = exportMetrics;

        if (usesAiDenoise)
        {
            string blockedPath = Path.Combine(workDir, "ai-blocked.jpg");
            if (File.Exists(blockedPath)) File.Delete(blockedPath);
            var denied = await TryRunAsync(() => session.EnqueueExportAsync(
                blockedPath, new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true)))
                .ConfigureAwait(false);
            bool gateBlocked = denied is RawDevelopSessionException { Error: RawDevelopSessionError.ExportBlockedByAiDenoise } &&
                               !File.Exists(blockedPath) &&
                               session.AiDenoiseAmount == aiDenoiseAmountBeforeExportBlock &&
                               !session.CanExport;
            exportMetrics["gateVerified"] = gateBlocked;
            exportMetrics["fifoExportExecuted"] = false;
            r.Assert(!vm.CanExport && gateBlocked, "UsesAiDenoise=true gate was not enforced without modifying Amount.");
        }
        else
        {
            r.Assert(session.CanExport && vm.CanExport, "UsesAiDenoise=false but session/VM CanExport is false.");
            const float exportExposureA = 0.4f;
            const float exportExposureB = 1.4f;
            await session.SetParameterAsync("exposure", exportExposureA, held: false).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);

            string export1Path = Path.Combine(workDir, "fifo-1.jpg");
            string export2Path = Path.Combine(workDir, "fifo-2.jpg");
            if (File.Exists(export1Path)) File.Delete(export1Path);
            if (File.Exists(export2Path)) File.Delete(export2Path);

            var exportTask1 = session.EnqueueExportAsync(
                export1Path, new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));
            await session.SetParameterAsync("exposure", exportExposureB, held: false).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);
            double currentMeanBeforeExports = MeanLinearRgb(session.Frame!);
            var exportTask2 = session.EnqueueExportAsync(
                export2Path, new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));

            await session.WaitForExportIdleAsync().WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            var export1 = await exportTask1.ConfigureAwait(false);
            var export2 = await exportTask2.ConfigureAwait(false);

            byte[] export1Bytes = File.Exists(export1Path) ? await File.ReadAllBytesAsync(export1Path).ConfigureAwait(false) : Array.Empty<byte>();
            byte[] export2Bytes = File.Exists(export2Path) ? await File.ReadAllBytesAsync(export2Path).ConfigureAwait(false) : Array.Empty<byte>();
            double luma1 = JpegMeanLuma(export1Bytes);
            double luma2 = JpegMeanLuma(export2Bytes);
            double currentMeanAfterExports = session.Frame is not null ? MeanLinearRgb(session.Frame) : double.NaN;
            bool amountUnchanged = session.AiDenoiseAmount == aiDenoiseAmountBeforeExportBlock;

            exportMetrics["gateVerified"] = true;
            exportMetrics["fifoExportExecuted"] = true;
            exportMetrics["aiDenoiseAmountAfterExports"] = session.AiDenoiseAmount;
            exportMetrics["amountUnchanged"] = amountUnchanged;
            exportMetrics["export1Bytes"] = export1Bytes.Length;
            exportMetrics["export1MeanLuma"] = luma1;
            exportMetrics["export2Bytes"] = export2Bytes.Length;
            exportMetrics["export2MeanLuma"] = luma2;
            exportMetrics["fifoOrderMatchesSnapshots"] = luma2 > luma1 && !export1Bytes.AsSpan().SequenceEqual(export2Bytes);
            exportMetrics["sessionFrameUnchanged"] = Math.Abs(currentMeanAfterExports - currentMeanBeforeExports) < 1e-4;

            r.Assert(amountUnchanged, $"Export with UsesAiDenoise=false changed ai_denoise_amount ({aiDenoiseAmountBeforeExportBlock} -> {session.AiDenoiseAmount}).");
            r.Assert(export1Bytes.Length > 0 && export2Bytes.Length > 0 &&
                     Math.Max(export1.Width, export1.Height) <= 512 && Math.Max(export2.Width, export2.Height) <= 512,
                     "FIFO exports did not produce valid long-edge<=512 JPEG files.");
            r.Assert(!export1Bytes.AsSpan().SequenceEqual(export2Bytes) && luma2 > luma1,
                     $"FIFO snapshot exports did not reflect exposure A then B ({luma1} vs {luma2}).");
            r.Assert(session.IsDirty && session.CanEdit &&
                     Math.Abs(currentMeanAfterExports - currentMeanBeforeExports) < 1e-4 &&
                     session.AiDenoiseAmount == aiDenoiseAmountBeforeExportBlock,
                     "Queued snapshot exports altered current session frame or parameters.");
        }

        double currentExposureBeforeTrim = session.Frame is not null ? MeanLinearRgb(session.Frame) : double.NaN;
        long footprintBeforeTrim = session.MemoryFootprintBytes;
        var trimSw = Stopwatch.StartNew();
        session.MemoryClient.Trim(PressureLevel.Warning);
        session.MemoryClient.Trim(PressureLevel.Warning);
        trimSw.Stop();

        var trimDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < trimDeadline && session.MemoryFootprintBytes >= footprintBeforeTrim)
        {
            await Task.Delay(20).ConfigureAwait(false);
        }
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        long footprintAfterDrop = session.MemoryFootprintBytes;

        session.RequestRender();
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        await vm.WaitForIdle().ConfigureAwait(false);
        var reRenderedFrame = session.Frame;
        double reRenderedMean = reRenderedFrame is not null ? MeanLinearRgb(reRenderedFrame) : double.NaN;

        metrics["memoryTrim"] = new Dictionary<string, object?>
        {
            ["trimCallElapsedMs"] = trimSw.Elapsed.TotalMilliseconds,
            ["footprintBeforeTrim"] = footprintBeforeTrim,
            ["footprintAfterDrop"] = footprintAfterDrop,
            ["footprintAfterRender"] = session.MemoryFootprintBytes,
            ["reRenderOnGpu"] = reRenderedFrame?.OnGpu ?? false,
            ["reRenderMeanRgb"] = reRenderedMean,
            ["vmFrameMatchesSession"] = ReferenceEquals(vm.Frame, session.Frame),
        };
        r.Assert(trimSw.Elapsed.TotalMilliseconds < 200, $"Trim(Warning) blocked for {trimSw.Elapsed.TotalMilliseconds} ms.");
        r.Assert(footprintAfterDrop < footprintBeforeTrim, "MemoryClient.Trim(Warning) did not complete a renderer drop.");
        r.Assert(reRenderedFrame is not null && reRenderedFrame.OnGpu && reRenderedMean > 0 &&
                 Math.Abs(reRenderedMean - currentExposureBeforeTrim) < 0.01,
                 "Render after MemoryClient.Trim(Warning) failed or Frame.OnGpu is false.");

        var snapshotBeforeDispose = session.BeforeRecipe!;
        await vm.DisposeAsync().ConfigureAwait(false);
        metrics["vmPropertiesNotifiedSample"] = propertyChanges.Distinct().Take(30).ToList();
        r.Assert(propertyChanges.Contains("CurrentFileName") && propertyChanges.Contains("Frame") && propertyChanges.Contains("IsDirty"),
                 "RawDevelopWindowViewModel did not publish expected PropertyChanged notifications.");

        var disposedChecks = new Dictionary<string, bool>
        {
            ["sessionOpenAsync"] = await ThrowsObjectDisposedAsync(() => session.OpenAsync(rawRef)).ConfigureAwait(false),
            ["sessionSetParameterAsync"] = await ThrowsObjectDisposedAsync(() => session.SetParameterAsync("exposure", 0f)).ConfigureAwait(false),
            ["sessionRenderSnapshotAsync"] = await ThrowsObjectDisposedAsync(() => session.RenderSnapshotAsync(snapshotBeforeDispose)).ConfigureAwait(false),
            ["sessionSaveAsync"] = await ThrowsObjectDisposedAsync(() => session.SaveAsync()).ConfigureAwait(false),
            ["sessionEnqueueExportAsync"] = await ThrowsObjectDisposedAsync(() => session.EnqueueExportAsync(
                Path.Combine(workDir, "after-dispose.jpg"), new RawDevelopExportOptions())).ConfigureAwait(false),
            ["vmSetParameterAsync"] = await ThrowsObjectDisposedAsync(() => vm.SetParameterAsync("exposure", 0f)).ConfigureAwait(false),
            ["vmSave"] = await ThrowsObjectDisposedAsync(() => vm.Save()).ConfigureAwait(false),
            ["vmOpenAsync"] = await ThrowsObjectDisposedAsync(() => vm.OpenAsync(rawRef)).ConfigureAwait(false),
        };
        await vm.DisposeAsync().ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);

        metrics["dispose"] = new Dictionary<string, object?>
        {
            ["rejected"] = disposedChecks,
            ["allObjectDisposed"] = disposedChecks.All(kv => kv.Value),
            ["idempotentDispose"] = true,
        };
        r.Assert(disposedChecks.All(kv => kv.Value), "One or more post-DisposeAsync calls did not throw ObjectDisposedException.");
        r.Assert(Sha256Hex(workRawPath) == workRawShaBefore, "Working RAW SHA-256 changed across main session lifecycle.");
    }

    private static async Task RunNoSidecarCreateAsync(
        IRawDevelopEngine engine,
        string sourceArwPath,
        string outputRoot,
        Dictionary<string, object?> metrics,
        CheckAccumulator r)
    {
        var dir = Path.Combine(outputRoot, "managed-session", "create-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string rawPath = Path.Combine(dir, "FreshCreate.ARW");
        string sidecarPath = Path.Combine(dir, "FreshCreate.xmp");
        File.Copy(sourceArwPath, rawPath);
        r.Assert(!File.Exists(sidecarPath), "Fresh no-sidecar directory must not start with a sidecar.");

        var rawRef = new LocalFileRef(rawPath);
        var sink = new RecordingRefreshSink();
        var session = new RawDevelopSession(engine, refreshSink: sink, useGpu: true);
        try
        {
            string rawShaBefore = Sha256Hex(rawPath);
            var embeddedRatingBefore = await XmpRatingReader.ReadAsync(rawRef).ConfigureAwait(false);
            await session.OpenAsync(rawRef).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);

            r.Assert(!session.HasSidecar && !session.IsReadOnlyPreview && session.CanEdit &&
                     session.BeforeRecipe?.Baseline != null,
                     "No-sidecar open must start editable with AdobeDefault baseline and HasSidecar=false.");

            var baseline = session.BeforeRecipe!.Baseline!;
            double baseExposure = ReadExposureEdit(session.BeforeRecipe);
            double expectedExposure = baseExposure + 0.75;
            await session.SetParameterAsync("exposure", (float)expectedExposure, held: false).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);
            r.Assert(session.IsDirty, "Exposure edit without sidecar must mark session dirty.");

            await session.SaveAsync().ConfigureAwait(false);

            r.Assert(session.HasSidecar && !session.IsDirty && File.Exists(sidecarPath),
                 "SaveAsync on no-sidecar source did not create sidecar and clear dirty flag.");
            byte[] diskBytes = await ReadAllBytesAsync(new LocalFileRef(sidecarPath)).ConfigureAwait(false);
            double diskExposure = ParseScalar(diskBytes, "Exposure2012");
            var parsedBaseline = XmpDevelopScalarReader.ReadBaseline(diskBytes, "FreshCreate.ARW");
            var savedRating = XmpRatingReader.ReadPacket(diskBytes, XmpRatingSource.Sidecar);
            string rawShaAfter = Sha256Hex(rawPath);
            var sinkCalls = sink.SnapshotCalls();
            bool sinkOk = sinkCalls.Count == 1 && sinkCalls[0].Count == 2 &&
                          sinkCalls[0].Contains(rawRef.StorageId) && session.Sidecar is not null &&
                          sinkCalls[0].Contains(session.Sidecar.StorageId);

            metrics["noSidecarCreate"] = new Dictionary<string, object?>
            {
                ["createdSidecarPath"] = sidecarPath,
                ["sidecarBytes"] = diskBytes.Length,
                ["exposureOnDisk"] = diskExposure,
                ["expectedExposure"] = expectedExposure,
                ["expectedBaseline"] = new
                {
                    cameraProfile = baseline.CameraProfile,
                    lookName = baseline.LookName,
                    temperature = baseline.AsShotTemperature,
                    tint = baseline.AsShotTint,
                },
                ["diskBaseline"] = new
                {
                    parsedBaseline.CameraProfile,
                    parsedBaseline.LookName,
                    temperature = parsedBaseline.AsShotTemperature,
                    tint = parsedBaseline.AsShotTint,
                },
                ["embeddedRatingBefore"] = new { State = embeddedRatingBefore.State.ToString(), Value = embeddedRatingBefore.Value },
                ["sidecarRatingAfter"] = new { State = savedRating.State.ToString(), Value = savedRating.Value },
                ["rawSha256Unchanged"] = rawShaBefore == rawShaAfter,
                ["refreshSinkReceivedIds"] = sinkOk,
            };

            r.Assert(Math.Abs(diskExposure - expectedExposure) < 0.01,
                     $"Created sidecar Exposure2012 is {diskExposure}, expected {expectedExposure}.");
            r.Assert(parsedBaseline.CameraProfile == baseline.CameraProfile &&
                     !string.IsNullOrWhiteSpace(parsedBaseline.CameraProfile),
                     $"Created sidecar CameraProfile mismatch: {parsedBaseline.CameraProfile} vs {baseline.CameraProfile}.");
            r.Assert(parsedBaseline.LookName == baseline.LookName && !string.IsNullOrWhiteSpace(parsedBaseline.LookName),
                     $"Created sidecar LookName mismatch: {parsedBaseline.LookName} vs {baseline.LookName}.");
            r.Assert(parsedBaseline.AsShotTemperature == baseline.AsShotTemperature &&
                     parsedBaseline.AsShotTint == baseline.AsShotTint,
                     "Created sidecar Temperature/Tint do not match session baseline.");
            r.Assert(savedRating.State == embeddedRatingBefore.State && savedRating.Value == embeddedRatingBefore.Value,
                     $"Created sidecar Rating ({savedRating.State}/{savedRating.Value}) differs from embedded rating ({embeddedRatingBefore.State}/{embeddedRatingBefore.Value}).");
            r.Assert(rawShaBefore == rawShaAfter, "Working RAW SHA-256 changed during no-sidecar Create+Update.");
            r.Assert(sinkOk, "Refresh sink did not receive RAW and new sidecar IDs on no-sidecar create.");

            // UsesAiDenoise=false path: export directly without touching ai_denoise_amount.
            r.Assert(session.CanExport, "No-sidecar session should have CanExport=true with native AI switch off.");
            float amountBeforeFifo = session.AiDenoiseAmount;
            string fifo1Path = Path.Combine(dir, "fifo-a.jpg");
            string fifo2Path = Path.Combine(dir, "fifo-b.jpg");
            await session.SetParameterAsync("exposure", 0.4f, held: false).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);
            var task1 = session.EnqueueExportAsync(
                fifo1Path, new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));
            await session.SetParameterAsync("exposure", 1.4f, held: false).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);
            double frameMeanBeforeExports = MeanLinearRgb(session.Frame!);
            var task2 = session.EnqueueExportAsync(
                fifo2Path, new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 92, longEdge: 512, replace: true));

            await session.WaitForExportIdleAsync().WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            var result1 = await task1.ConfigureAwait(false);
            var result2 = await task2.ConfigureAwait(false);
            byte[] bytes1 = await File.ReadAllBytesAsync(fifo1Path).ConfigureAwait(false);
            byte[] bytes2 = await File.ReadAllBytesAsync(fifo2Path).ConfigureAwait(false);
            double luma1 = JpegMeanLuma(bytes1);
            double luma2 = JpegMeanLuma(bytes2);
            float amountAfterFifo = session.AiDenoiseAmount;

            metrics["fifoExportWithoutAi"] = new Dictionary<string, object?>
            {
                ["usesAiDenoise"] = false,
                ["amountBefore"] = amountBeforeFifo,
                ["amountAfter"] = amountAfterFifo,
                ["amountUnchanged"] = amountBeforeFifo == amountAfterFifo,
                ["export1Bytes"] = bytes1.Length,
                ["export1Dimensions"] = $"{result1.Width}x{result1.Height}",
                ["export1MeanLuma"] = luma1,
                ["export2Bytes"] = bytes2.Length,
                ["export2Dimensions"] = $"{result2.Width}x{result2.Height}",
                ["export2MeanLuma"] = luma2,
                ["fifoSnapshotsMatch"] = bytes1.Length > 0 && bytes2.Length > 0 && !bytes1.AsSpan().SequenceEqual(bytes2) && luma2 > luma1,
            };
            r.Assert(amountBeforeFifo == amountAfterFifo, "FIFO export changed ai_denoise_amount when UsesAiDenoise=false.");
            r.Assert(bytes1.Length > 0 && bytes2.Length > 0 &&
                     Math.Max(result1.Width, result1.Height) <= 512 && Math.Max(result2.Width, result2.Height) <= 512,
                     "FIFO export files missing or exceed long_edge=512.");
            r.Assert(!bytes1.AsSpan().SequenceEqual(bytes2) && luma2 > luma1,
                     $"FIFO exports do not match snapshot order ({luma1} vs {luma2}).");
            r.Assert(Math.Abs(MeanLinearRgb(session.Frame!) - frameMeanBeforeExports) < 1e-4,
                     "FIFO snapshot exports altered current session frame.");
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task RunMaterializedSessionAsync(
        IRawDevelopEngine realEngine,
        string sourceArwPath,
        string outputRoot,
        Dictionary<string, object?> metrics,
        CheckAccumulator r)
    {
        var rootDir = Path.Combine(outputRoot, "managed-session-materialized", Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(rootDir, "source");
        var cacheDir = Path.Combine(rootDir, "cache");
        Directory.CreateDirectory(srcDir);
        string rawPath = Path.Combine(srcDir, "NetworkCopy.ARW");
        string sidecarPath = Path.Combine(srcDir, "NetworkCopy.xmp");
        File.Copy(sourceArwPath, rawPath);
        r.Assert(!File.Exists(sidecarPath), "Materialized test source directory must not have a sidecar.");

        var events = new List<string>();
        var probe = new DisposalOrderProbe(events);
        var trackingEngine = new TrackingEngine(realEngine, probe);
        var wrappedRef = new NetworkProfileFileRef(new LocalFileRef(rawPath));

        using var cache = new MaterializedFileCache(cacheDir, capacityBytes: 1);
        var observingMaterializer = new ObservingMaterializer(cache, probe);
        var session = new RawDevelopSession(trackingEngine, materializer: observingMaterializer, useGpu: true);
        try
        {
            string rawShaBefore = Sha256Hex(rawPath);
            await session.OpenAsync(wrappedRef).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);

            var lease = observingMaterializer.LastLease;
            string? materializedPath = lease?.LocalPath;
            r.Assert(session.IsOpen && session.Frame is { OnGpu: true } && session.BeforeFrame is not null,
                     "Materialized session did not open engine and render GPU frame.");
            r.Assert(!session.Support.IsLocalSource && !session.Support.CanWriteSidecar && !session.IsReadOnlyPreview,
                     "NetworkFile wrapper should be non-local-source, non-writable sidecar support and not sidecar-read-only.");
            r.Assert(observingMaterializer.MaterializeCount == 1 && lease is not null &&
                     materializedPath is not null && !SamePath(materializedPath, rawPath) &&
                     File.Exists(materializedPath) && SamePath(trackingEngine.LastEngineLocalPath ?? "", materializedPath ?? ""),
                     "Engine did not open from MaterializedFileCache lease path.");
            r.Assert(materializedPath is not null && File.Exists(materializedPath),
                 "Active lease did not pin materialized cache file against capacity eviction.");

            string? saveErrorName = null;
            RawDevelopSessionError? saveError = null;
            try
            {
                await session.SaveAsync().ConfigureAwait(false);
            }
            catch (RawDevelopSessionException ex)
            {
                saveError = ex.Error;
                saveErrorName = ex.Error.ToString();
            }
            r.Assert(saveError == RawDevelopSessionError.RemoteWriteNotAllowed,
                 $"Materialized NetworkFile SaveAsync expected RemoteWriteNotAllowed, got {saveErrorName ?? "no error"}.");
            r.Assert(!File.Exists(sidecarPath) && Sha256Hex(rawPath) == rawShaBefore,
                 "Rejected materialized SaveAsync created a sidecar or modified source RAW.");

            await session.DisposeAsync().ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);

            var eventSnapshot = probe.SnapshotEvents();
            int photoIdx = eventSnapshot.IndexOf("photo.dispose");
            int leaseIdx = eventSnapshot.IndexOf("lease.dispose");
            bool cacheFileEvictedAfterRelease = materializedPath is not null && !File.Exists(materializedPath);
            metrics["materialized"] = new Dictionary<string, object?>
            {
                ["sourcePath"] = rawPath,
                ["materializedEnginePath"] = materializedPath,
                ["materializeCalls"] = observingMaterializer.MaterializeCount,
                ["engineOpenedMaterializedFile"] = materializedPath is not null && !SamePath(materializedPath, rawPath),
                ["saveError"] = saveErrorName,
                ["saveRejectedRemoteWriteNotAllowed"] = saveError == RawDevelopSessionError.RemoteWriteNotAllowed,
                ["disposeEvents"] = eventSnapshot,
                ["leaseDisposeCount"] = lease?.DisposeCount ?? 0,
                ["leaseReleasedAfterPhotoDispose"] = lease is not null && lease.DisposeCount == 1 &&
                                                     lease.PhotoDisposedAtLeaseDispose &&
                                                     photoIdx >= 0 && leaseIdx > photoIdx,
                ["cacheFileEvictedAfterLeaseRelease"] = cacheFileEvictedAfterRelease,
                ["sourceRawSha256Unchanged"] = Sha256Hex(rawPath) == rawShaBefore,
            };
            r.Assert(lease is not null && lease.DisposeCount == 1 && lease.PhotoDisposedAtLeaseDispose &&
                     photoIdx >= 0 && leaseIdx > photoIdx,
                 $"Lease must be disposed once after engine photo dispose (events=[{string.Join(",", eventSnapshot)}]).");
            r.Assert(cacheFileEvictedAfterRelease,
                     "Real MaterializedFileCache lease release did not release cache reference (over-capacity file should be trimmed).");
            r.Assert(Sha256Hex(rawPath) == rawShaBefore, "Materialized source RAW changed.");
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task RunSessionMemoryFootprintAsync(
        IRawDevelopEngine engine,
        string sourceArwPath,
        string outputRoot,
        Dictionary<string, object?> metrics,
        CheckAccumulator r)
    {
        if (!OperatingSystem.IsMacOS())
        {
            r.Assert(false, "ManagedSession phys_footprint check requires macOS; refusing to skip silently.");
            return;
        }

        var probeDir = Path.Combine(outputRoot, "managed-session", "mem-probe");
        Directory.CreateDirectory(probeDir);
        string probeRawPath = Path.Combine(probeDir, "SessionMemProbe.ARW");
        File.Copy(sourceArwPath, probeRawPath, overwrite: true);
        if (File.Exists(Path.Combine(probeDir, "SessionMemProbe.xmp")))
        {
            throw new InvalidOperationException("Memory probe RAW directory must not contain a sidecar.");
        }
        var probeRef = new LocalFileRef(probeRawPath);

        async Task LifecycleAsync()
        {
            var s = new RawDevelopSession(engine, useGpu: true);
            try
            {
                await s.OpenAsync(probeRef).ConfigureAwait(false);
                await s.WaitForIdleAsync().ConfigureAwait(false);
                await s.SetParameterAsync("exposure", 1.2f, held: false).ConfigureAwait(false);
                await s.WaitForIdleAsync().ConfigureAwait(false);
                if (s.Frame is not { OnGpu: true })
                    throw new InvalidOperationException("Memory probe session render did not produce an ON_GPU frame.");
            }
            finally
            {
                await s.DisposeAsync().ConfigureAwait(false);
            }
        }

        await LifecycleAsync().ConfigureAwait(false);
        Program.RelieveAllocatorAndCollect();
        long baseline = AppleMemoryFootprint.GetPhysFootprintBytes();

        await LifecycleAsync().ConfigureAwait(false);
        Program.RelieveAllocatorAndCollect();
        long after = AppleMemoryFootprint.GetPhysFootprintBytes();
        long delta = after - baseline;

        metrics["memory"] = new Dictionary<string, object?>
        {
            ["platform"] = "macOS",
            ["metric"] = "phys_footprint",
            ["scope"] = "RawDevelopSession full open/edit/render/DisposeAsync lifecycle after warmup",
            ["baselineBytes"] = baseline,
            ["afterBytes"] = after,
            ["deltaBytes"] = delta,
            ["deltaMiB"] = delta / 1024.0 / 1024.0,
            ["thresholdBytes"] = SessionFootprintDeltaLimitBytes,
            ["thresholdMiB"] = 50.0,
            ["warmupAndAllocatorReliefApplied"] = true,
        };
        r.Assert(baseline > 0 && after > 0, $"phys_footprint read failed ({baseline}, {after}).");
        r.Assert(delta <= SessionFootprintDeltaLimitBytes,
                 $"ManagedSession phys_footprint delta is {delta / 1024.0 / 1024.0:F2} MiB ({delta} bytes), exceeding 50 MiB.");
    }

    private static async Task RunPartAsync(string name, Func<Task> body, CheckAccumulator r)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            r.Fail($"{name} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static double MeanLinearRgb(RawDevelopFrame frame)
    {
        long samples = frame.SampleCount;
        long count = 0;
        double sum = 0;
        var pixels = frame.Pixels;
        for (long i = 0; i < samples; i++)
        {
            if (i % 4 == 3) continue;
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan((int)(i * 2), 2));
            float value = (float)BitConverter.UInt16BitsToHalf(bits);
            if (!float.IsFinite(value)) continue;
            sum += value;
            count++;
        }
        return count > 0 ? sum / count : 0;
    }

    private static double JpegMeanLuma(byte[] jpegBytes)
    {
        using var bitmap = SKBitmap.Decode(jpegBytes) ?? throw new InvalidDataException("Exported JPEG could not be decoded by SkiaSharp.");
        double sum = 0;
        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                sum += 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
                count++;
            }
        }
        return count > 0 ? sum / count : 0;
    }

    private static Dictionary<string, string> ReadCrsScalarMap(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet));
        var desc = doc.Descendants(XName.Get("RDF", Rdf)).Single().Elements(XName.Get("Description", Rdf)).Single();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attr in desc.Attributes())
        {
            if (!attr.IsNamespaceDeclaration && attr.Name.NamespaceName == Crs)
                map[attr.Name.LocalName] = attr.Value;
        }
        foreach (var el in desc.Elements())
        {
            if (el.Name.NamespaceName == Crs && !el.HasElements)
                map[el.Name.LocalName] = el.Value;
        }
        return map;
    }

    private static double ReadExposureEdit(RawDevelopRecipeSnapshot snapshot)
    {
        var edit = snapshot.Edits.FirstOrDefault(e => e.LocalName == "Exposure2012");
        if (edit is null) throw new InvalidDataException("Snapshot has no Exposure2012 edit.");
        return double.Parse(edit.Value, CultureInfo.InvariantCulture);
    }

    private static double ParseScalar(byte[] packet, string localName)
    {
        var map = ReadCrsScalarMap(packet);
        if (!map.TryGetValue(localName, out var value))
            throw new InvalidDataException($"Missing crs:{localName}.");
        return double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static List<string> SnapshotTablePayloads(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var list = new List<string>();
        foreach (var attr in doc.Descendants().SelectMany(e => e.Attributes())
                     .Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal)))
        {
            list.Add($"A|{attr.Name.NamespaceName}|{attr.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attr.Value)))}");
        }
        foreach (var el in doc.Descendants()
                     .Where(e => e.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal) && !e.HasElements))
        {
            list.Add($"E|{el.Name.NamespaceName}|{el.Name.LocalName}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(el.Value)))}");
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static XElement? FilterListOf(byte[] packet)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(packet), LoadOptions.PreserveWhitespace);
        var desc = doc.Descendants(XName.Get("RDF", Rdf)).Single().Elements(XName.Get("Description", Rdf)).Single();
        return desc.Elements(XName.Get("FilterList", Crs)).SingleOrDefault();
    }

    private static async Task<byte[]> ReadAllBytesAsync(IFileRef file)
    {
        using var stream = await file.OpenReadAsync().ConfigureAwait(false);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task<bool> ThrowsObjectDisposedAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static async Task<Exception?> TryRunAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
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
        throw new FileNotFoundException("Fixture file could not be located.", relative);
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Sha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class RecordingRefreshSink : IRawDevelopMetadataRefreshSink
    {
        private readonly List<IReadOnlyList<StorageItemId>> _calls = new();

        public List<IReadOnlyList<StorageItemId>> SnapshotCalls()
        {
            lock (_calls) return _calls.Select(c => (IReadOnlyList<StorageItemId>)c.ToList()).ToList();
        }

        public Task RefreshAfterSidecarWriteAsync(IReadOnlyList<StorageItemId> storageIds, CancellationToken cancellationToken = default)
        {
            lock (_calls) _calls.Add(storageIds.ToList());
            return Task.CompletedTask;
        }
    }

    private sealed class InlineUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;
        public void Post(Action action, UiPriority priority = UiPriority.Normal) => action();
        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }
        public Task<T> InvokeAsync<T>(Func<T> func, UiPriority priority = UiPriority.Normal) => Task.FromResult(func());
    }

    private sealed class DisposalOrderProbe
    {
        private readonly List<string> _events;
        public TrackingPhoto? LastPhoto;
        public int LeaseDisposeCount;

        public DisposalOrderProbe(List<string> events) => _events = events;

        public void Record(string name)
        {
            lock (_events) _events.Add(name);
        }

        public List<string> SnapshotEvents()
        {
            lock (_events) return _events.ToList();
        }
    }

    private sealed class TrackingEngine : IRawDevelopEngine
    {
        private readonly IRawDevelopEngine _inner;
        private readonly DisposalOrderProbe _probe;
        public string? LastEngineLocalPath;
        public int OpenCount;

        public TrackingEngine(IRawDevelopEngine inner, DisposalOrderProbe probe)
        {
            _inner = inner;
            _probe = probe;
        }

        public IRawDevelopEnginePhoto OpenPhoto(
            string engineLocalPath, string? dataDirectory, bool useGpu, CancellationToken cancellationToken = default)
        {
            LastEngineLocalPath = engineLocalPath;
            OpenCount++;
            var photo = new TrackingPhoto(_inner.OpenPhoto(engineLocalPath, dataDirectory, useGpu, cancellationToken), _probe);
            _probe.LastPhoto = photo;
            return photo;
        }
    }

    private sealed class TrackingPhoto : IRawDevelopEnginePhoto
    {
        private readonly IRawDevelopEnginePhoto _inner;
        private readonly DisposalOrderProbe _probe;
        private int _isDisposed;
        private int _disposeOnce;

        public bool IsDisposed => Volatile.Read(ref _isDisposed) == 1;

        public TrackingPhoto(IRawDevelopEnginePhoto inner, DisposalOrderProbe probe)
        {
            _inner = inner;
            _probe = probe;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeOnce, 1) != 0) return;
            _inner.Dispose();
            Volatile.Write(ref _isDisposed, 1);
            _probe.Record("photo.dispose");
        }

        public void CancelOutstanding() => _inner.CancelOutstanding();
        public void ResetCancellation() => _inner.ResetCancellation();
        public bool UsesAiDenoise => _inner.UsesAiDenoise;
        public RawDevelopApplyResult ApplyXmp(string packet, bool lenient) => _inner.ApplyXmp(packet, lenient);
        public RawDevelopRecipeSnapshot GetRecipeSnapshot() => _inner.GetRecipeSnapshot();
        public float GetParameter(string name) => _inner.GetParameter(name);
        public void SetParameter(string name, float value, bool held) => _inner.SetParameter(name, value, held);
        public void ReleaseGesture() => _inner.ReleaseGesture();
        public bool Undo() => _inner.Undo();
        public bool Redo() => _inner.Redo();
        public bool CanUndo => _inner.CanUndo;
        public bool CanRedo => _inner.CanRedo;
        public RawDevelopFrame Render(RawDevelopView view, RawDevelopRenderOutputSpec spec) => _inner.Render(view, spec);
        public RawDevelopFrame RenderSnapshot(RawDevelopRecipeSnapshot snapshot, RawDevelopView view, RawDevelopRenderOutputSpec spec) =>
            _inner.RenderSnapshot(snapshot, view, spec);
        public RawDevelopExportResult Export(string target, RawDevelopExportOptions options) => _inner.Export(target, options);
        public RawDevelopExportResult ExportSnapshot(RawDevelopRecipeSnapshot snapshot, string target, RawDevelopExportOptions options) =>
            _inner.ExportSnapshot(snapshot, target, options);
        public uint ImageWidth => _inner.ImageWidth;
        public uint ImageHeight => _inner.ImageHeight;
        public void DropRenderer() => _inner.DropRenderer();
    }

    private sealed class ObservingMaterializer : IFileMaterializer
    {
        private readonly MaterializedFileCache _cache;
        private readonly DisposalOrderProbe _probe;
        public TrackingLease? LastLease;
        public int MaterializeCount;

        public ObservingMaterializer(MaterializedFileCache cache, DisposalOrderProbe probe)
        {
            _cache = cache;
            _probe = probe;
        }

        public async Task<IMaterializedFile> MaterializeAsync(IFileRef file, CancellationToken cancellationToken = default)
        {
            MaterializeCount++;
            var lease = await _cache.MaterializeAsync(file, cancellationToken).ConfigureAwait(false);
            var tracking = new TrackingLease(lease, _probe);
            LastLease = tracking;
            return tracking;
        }
    }

    private sealed class TrackingLease : IMaterializedFile
    {
        private readonly IMaterializedFile _inner;
        private readonly DisposalOrderProbe _probe;
        private int _disposeCalled;

        public string LocalPath => _inner.LocalPath;
        public long Size => _inner.Size;
        public int DisposeCount { get; private set; }
        public bool PhotoDisposedAtLeaseDispose { get; private set; }

        public TrackingLease(IMaterializedFile inner, DisposalOrderProbe probe)
        {
            _inner = inner;
            _probe = probe;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeCalled, 1) != 0) return;
            DisposeCount++;
            _probe.LeaseDisposeCount++;
            PhotoDisposedAtLeaseDispose = _probe.LastPhoto?.IsDisposed == true;
            _probe.Record("lease.dispose");
            _inner.Dispose();
        }

        public Stream OpenRead() => _inner.OpenRead();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(cancellationToken);
    }

    private sealed class NetworkProfileFileRef : IFileRef
    {
        private readonly IFileRef _inner;
        public NetworkProfileFileRef(IFileRef inner) => _inner = inner;

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public StorageCapabilities Capabilities => _inner.Capabilities;
        public StorageProfile Profile => StorageProfile.NetworkFile;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
            _inner.OpenReadAsync(cancellationToken);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) =>
            _inner.GetBasicPropertiesAsync(cancellationToken);
        public StorageItemBasicProperties? TryGetEnumeratedBasicProperties() => _inner.TryGetEnumeratedBasicProperties();
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) =>
            _inner.GetParentAsync(cancellationToken);
        public Task<IStorageRandomAccessSession> OpenRandomAccessAsync(StorageAccessMode mode, CancellationToken cancellationToken = default) =>
            _inner.OpenRandomAccessAsync(mode, cancellationToken);
        public Task AtomicWriteAsync(Func<Stream, CancellationToken, Task> writeAsync, StorageRevision? expectedRevision = null, CancellationToken cancellationToken = default) =>
            _inner.AtomicWriteAsync(writeAsync, expectedRevision, cancellationToken);
        public Task DeleteAsync(CancellationToken cancellationToken = default) => _inner.DeleteAsync(cancellationToken);
    }
}
