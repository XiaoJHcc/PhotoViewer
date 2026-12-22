using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.RawDevelopSession;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace CoreContractCheck;

internal static class RawDevelopSessionChecks
{
    private const string RawFixtureRelative = "Fixtures/raw/A7C01489.ARW";
    private const string Crs = XmpDevelopNamespaces.CameraRaw;
    private static long _disposeOrderCounter;

    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("RAW 调色共享会话（B2）与内存客户端（B1）");
        string directory = Path.Combine(root, "raw-develop-session");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);

        try
        {
            await TestLocalOpenEditAndBeforeAfterAsync(c, directory).ConfigureAwait(false);
            await TestRemoteMaterializationAndSwitchOrderAsync(c, directory).ConfigureAwait(false);
            await TestUsbAndNetworkLocalPathReadOnlyAsync(c, directory).ConfigureAwait(false);
            await TestD4ProtectionAndUsesAiDenoiseAsync(c, directory).ConfigureAwait(false);
            await TestSaveFidelityAndTransactionsAsync(c, directory).ConfigureAwait(false);
            await TestLatestWinsRenderAndGenerationAsync(c, directory).ConfigureAwait(false);
            await TestExportQueueFifoSnapshotCancelAsync(c, directory).ConfigureAwait(false);
            await TestCancellationBackpressureAndCloseAsync(c, directory).ConfigureAwait(false);
            await TestInFlightExportCancelAndImmediateQueuedCancelAsync(c, directory).ConfigureAwait(false);
            await TestDisposeInterruptsOpenStagesAsync(c, directory).ConfigureAwait(false);
            await TestRenderSnapshotCloseRaceAsync(c, directory).ConfigureAwait(false);
            await TestUnsupportedRecipeSaveAndRefreshTokenAsync(c, directory).ConfigureAwait(false);
            await TestManualNonScalarRevertAndRedoAsync(c, directory).ConfigureAwait(false);
            await TestMemoryFootprintTrimAndDisposeAsync(c, directory).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task TestLocalOpenEditAndBeforeAfterAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "local-basic");
        string rawPath = CopyFixture(dir, "LocalEdit.ARW");
        byte[] rawHash = Sha256(rawPath);
        var rawRef = new LocalFileRef(rawPath);
        var materializer = new FakeMaterializer(root);
        var engine = new FakeRawDevelopEngine();
        await using var session = new RawDevelopSession(engine, materializer, useGpu: false);

        await session.OpenAsync(rawRef).ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);
        var openedPhoto = engine.LastOpenedPhoto!;

        c.True("LocalFast 本地路径直接交给引擎且不物化", materializer.RequestCount == 0 && engine.OpenCalls.Count == 1 &&
            engine.OpenCalls[0].Path == rawPath && engine.LastOpenTokenCanBeCanceled);
        c.True("无 sidecar 保持 AdobeDefault 不调用 ApplyXmp", session.HasSidecar == false && openedPhoto.ApplyXmpCount == 0);
        c.True("打开后 BeforeRecipe 快照与初始帧就绪", session.BeforeRecipe != null && session.BeforeFrame != null &&
            session.Frame != null && !session.IsDirty && !session.CanUndo);
        c.True("Support 画像识别本地专有 RAW 可写", session.Support.IsProprietaryRaw && session.Support.IsLocalSource && session.Support.CanWriteSidecar);

        float beforeExposure = ReadExposure(session.BeforeFrame!);
        await session.SetParameterAsync("exposure", 1.0f, held: true).ConfigureAwait(false);
        await session.SetParameterAsync("exposure", 2.0f, held: true).ConfigureAwait(false);
        await session.ReleaseGestureAsync().ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);

        c.True("Held 连续修改合并为一个可撤销步骤", session.CanUndo && !session.CanRedo && session.IsDirty &&
            Math.Abs(openedPhoto.CurrentExposure - 2.0f) < 1e-4);
        c.True("After 帧更新而 BeforeFrame 保持打开快照", Math.Abs(ReadExposure(session.Frame!) - 2.0f) < 1e-4 &&
            Math.Abs(ReadExposure(session.BeforeFrame!) - beforeExposure) < 1e-4);

        bool undoMoved = await session.UndoAsync().ConfigureAwait(false);
        c.True("Undo 恢复 Held 前参数并推进 CanRedo/IsDirty", undoMoved && !session.IsDirty && session.CanRedo &&
            Math.Abs(openedPhoto.CurrentExposure - beforeExposure) < 1e-4);

        bool redoMoved = await session.RedoAsync().ConfigureAwait(false);
        c.True("Redo 恢复撤销的编辑", redoMoved && session.IsDirty && Math.Abs(openedPhoto.CurrentExposure - 2.0f) < 1e-4);

        var beforeSnap = session.BeforeRecipe!;
        bool canUndoBeforeSnapshotRender = session.CanUndo;
        var previewFrame = await session.RenderSnapshotAsync(beforeSnap).ConfigureAwait(false);
        c.True("RenderSnapshot 回放 Before 快照且不改变会话参数/历史", Math.Abs(ReadExposure(previewFrame) - beforeExposure) < 1e-4 &&
            Math.Abs(openedPhoto.CurrentExposure - 2.0f) < 1e-4 && session.CanUndo == canUndoBeforeSnapshotRender);

        string secondRaw = CopyFixture(Path.Combine(dir, "second"), "LocalSecond.ARW");
        var secondRef = new LocalFileRef(secondRaw);
        await session.OpenAsync(secondRef).ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);
        var secondPhoto = engine.LastOpenedPhoto!;
        c.True("单窗顺序切图释放旧 photo 并绑定新 CurrentFile",
            openedPhoto.DisposeCount == 1 && ReferenceEquals(session.CurrentFile, secondRef) &&
            !ReferenceEquals(secondPhoto, openedPhoto) && secondPhoto.ApplyXmpCount == 0);
        c.True("编辑未落盘时原 RAW 字节不变", rawHash.AsSpan().SequenceEqual(Sha256(rawPath)));
    }

    private static async Task TestRemoteMaterializationAndSwitchOrderAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "remote-materialize");
        string remoteRawPath = CopyFixture(dir, "RemoteRaw.ARW");
        byte[] sidecarBytes = BuildSidecarPacket("RemoteRaw.ARW", 0.75);
        await File.WriteAllBytesAsync(Path.Combine(dir, "RemoteRaw.xmp"), sidecarBytes).ConfigureAwait(false);

        var remoteRef = new RemoteFileRef(remoteRawPath, StorageProfile.RemovableUsb);
        var materializer = new FakeMaterializer(root);
        var engine = new FakeRawDevelopEngine();

        await using (var session = new RawDevelopSession(engine, materializer))
        {
            await session.OpenAsync(remoteRef).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);

            c.True("远端非 LocalFast 介质经 IFileMaterializer 落地", materializer.RequestCount == 1 &&
                materializer.LastMaterialized != null);
            string materializedLocal = materializer.LastMaterialized!.LocalPath;
            c.True("引擎收到物化本机路径而非远端地址", engine.OpenCalls[0].Path == materializedLocal &&
                !string.Equals(materializedLocal, remoteRawPath, StringComparison.Ordinal));
            c.True("远端 sidecar 仍按原始引用定位并 lenient 应用", session.HasSidecar && session.Sidecar is RemoteFileRef &&
                engine.LastOpenedPhoto!.ApplyXmpCount == 1 && engine.LastOpenedPhoto.LastLenient == true &&
                Math.Abs(engine.LastOpenedPhoto.CurrentExposure - 0.75f) < 1e-4);
            c.True("物化远端源不可写 sidecar", !session.Support.IsLocalSource && !session.Support.CanWriteSidecar);

            await session.SetParameterAsync("exposure", 1.5f).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);
            bool remoteBlocked = false;
            try { await session.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { remoteBlocked = ex.Error == RawDevelopSessionError.RemoteWriteNotAllowed; }
            c.True("远端源 SaveAsync 拒绝为 RemoteWriteNotAllowed", remoteBlocked);

            string localRaw = CopyFixture(Path.Combine(dir, "local-after-remote"), "BackToLocal.ARW");
            var remotePhoto = engine.LastOpenedPhoto!;
            var remoteLease = materializer.LastMaterialized!;
            await session.OpenAsync(new LocalFileRef(localRaw)).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);
            c.True("切图释放旧 photo 先于释放物化租约且各释放一次",
                remotePhoto.DisposeOrder > 0 && remoteLease.DisposeOrder > remotePhoto.DisposeOrder &&
                remotePhoto.DisposeCount == 1 && remoteLease.DisposeCount == 1);

            await session.OpenAsync(remoteRef).ConfigureAwait(false);
            var closingPhoto = engine.LastOpenedPhoto!;
            var closingLease = materializer.LastMaterialized!;
            await session.DisposeAsync().ConfigureAwait(false);
            c.True("会话 DisposeAsync 等 worker 退出后先 photo.Dispose 再 lease.Dispose",
                closingPhoto.DisposeOrder > 0 && closingLease.DisposeOrder > closingPhoto.DisposeOrder &&
                closingPhoto.ActiveCallsAtDispose == 0 && closingPhoto.DisposeCount == 1 && closingLease.DisposeCount == 1);
        }
    }

    private static async Task TestUsbAndNetworkLocalPathReadOnlyAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "usb-network-readonly");
        string rawPath = CopyFixture(dir, "UsbLocalPath.ARW");

        foreach (var profile in new[] { StorageProfile.RemovableUsb, StorageProfile.NetworkFile })
        {
            // 故意返回非空 TryGetLocalPath 与 Local 能力，仅介质画像为 USB/NetworkFile：仍应判为不可写并走物化
            var refWithLocalPath = new TierWrappedFileRef(rawPath, profile);
            var materializer = new FakeMaterializer(root);
            await using var session = new RawDevelopSession(new FakeRawDevelopEngine(), materializer);
            await session.OpenAsync(refWithLocalPath).ConfigureAwait(false);

            c.True($"{profile.Tier} 即使带 local path 也物化且 Support 不可写",
                materializer.RequestCount == 1 && !session.Support.IsLocalSource && !session.Support.CanWriteSidecar);

            await session.SetParameterAsync("exposure", 0.6f).ConfigureAwait(false);
            bool rejected = false;
            try { await session.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { rejected = ex.Error == RawDevelopSessionError.RemoteWriteNotAllowed; }
            c.True($"{profile.Tier} SaveAsync 拒绝且原目录未生成 sidecar", rejected &&
                !File.Exists(Path.Combine(dir, "UsbLocalPath.xmp")));
        }
    }

    private static async Task TestD4ProtectionAndUsesAiDenoiseAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "d4-protection");
        string rawPath = CopyFixture(dir, "D4Local.ARW");
        await File.WriteAllBytesAsync(Path.Combine(dir, "D4Local.xmp"), BuildSidecarPacket("D4Local.ARW", 0.4)).ConfigureAwait(false);

        var engine = new FakeRawDevelopEngine();
        engine.PendingApplyResults.Enqueue(new RawDevelopApplyResult(Array.Empty<string>(), new[] { "AI mask unsupported" }, null));
        await using (var session = new RawDevelopSession(engine))
        {
            await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
            c.True("ApplyXmp warnings 进入 IsReadOnlyPreview 且可本地解锁", session.IsReadOnlyPreview &&
                !session.CanEdit && session.CanUnlockForEditing);

            bool editRejected = false;
            try { await session.SetParameterAsync("exposure", 2f).ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { editRejected = ex.Error == RawDevelopSessionError.ReadOnlyPreview; }
            bool saveRejected = false;
            try { await session.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { saveRejected = ex.Error == RawDevelopSessionError.ReadOnlyPreview; }
            bool undoRejected = false;
            try { await session.UndoAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { undoRejected = ex.Error == RawDevelopSessionError.ReadOnlyPreview; }
            c.True("只读预览拒绝编辑/保存/Undo", editRejected && saveRejected && undoRejected);

            c.True("只读预览下支持的导出仍允许", session.CanExport);
            string exportTarget = Path.Combine(dir, "readonly-export.jpg");
            var exported = await session.EnqueueExportAsync(exportTarget, new RawDevelopExportOptions()).ConfigureAwait(false);
            c.True("只读预览导出实际执行", exported.Width > 0 && File.Exists(exportTarget));

            session.UnlockForEditing();
            c.True("本地 UnlockForEditing 明确解除只读态", !session.IsReadOnlyPreview && session.CanEdit && !session.CanUnlockForEditing);
            await session.SetParameterAsync("exposure", 1.1f).ConfigureAwait(false);
            c.True("解锁后可正常编辑", Math.Abs(engine.LastOpenedPhoto!.CurrentExposure - 1.1f) < 1e-4);
        }

        var substituteEngine = new FakeRawDevelopEngine();
        substituteEngine.PendingApplyResults.Enqueue(new RawDevelopApplyResult(Array.Empty<string>(), Array.Empty<string>(), "Adobe Standard"));
        await using (var subSession = new RawDevelopSession(substituteEngine))
        {
            await subSession.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
            c.True("ApplyXmp Substitute 非空也进入只读预览", subSession.IsReadOnlyPreview);
        }

        string remoteDir = Path.Combine(dir, "remote-d4");
        string remoteRaw = CopyFixture(remoteDir, "RemoteD4.ARW");
        await File.WriteAllBytesAsync(Path.Combine(remoteDir, "RemoteD4.xmp"), BuildSidecarPacket("RemoteD4.ARW", 0.2)).ConfigureAwait(false);
        var remoteEngine = new FakeRawDevelopEngine();
        remoteEngine.PendingApplyResults.Enqueue(new RawDevelopApplyResult(Array.Empty<string>(), new[] { "unsupported blur" }, null));
        await using (var remoteSession = new RawDevelopSession(remoteEngine, new FakeMaterializer(root)))
        {
            await remoteSession.OpenAsync(new RemoteFileRef(remoteRaw, StorageProfile.NetworkFile)).ConfigureAwait(false);
            c.True("远端 D4 预览 CanUnlockForEditing=false", remoteSession.IsReadOnlyPreview && !remoteSession.CanUnlockForEditing);
            bool remoteUnlockRefused = false;
            try { remoteSession.UnlockForEditing(); }
            catch (RawDevelopSessionException ex) { remoteUnlockRefused = ex.Error == RawDevelopSessionError.RemoteWriteNotAllowed; }
            c.True("远端 UnlockForEditing 明确拒绝且保持只读", remoteUnlockRefused && remoteSession.IsReadOnlyPreview);
        }

        // UsesAiDenoise：默认 Amount=0.5 但 enabled=false 可导出，不能强迫调用方设 0
        string aiRaw = CopyFixture(Path.Combine(dir, "ai-denoise"), "AiDenoise.ARW");
        var aiEngine = new FakeRawDevelopEngine();
        await using (var aiSession = new RawDevelopSession(aiEngine))
        {
            await aiSession.OpenAsync(new LocalFileRef(aiRaw)).ConfigureAwait(false);
            c.True("默认 ai_denoise_amount=0.5 但 UsesAiDenoise=false 时 CanExport=true",
                Math.Abs(aiSession.AiDenoiseAmount - 0.5f) < 1e-4f && aiSession.CanExport);

            string defaultExportPath = Path.Combine(dir, "default-ai-off-export.jpg");
            await aiSession.EnqueueExportAsync(defaultExportPath, new RawDevelopExportOptions()).ConfigureAwait(false);
            c.True("默认 AI off 可直接导出成功且 Amount 保持 0.5 不被清零",
                File.Exists(defaultExportPath) && Math.Abs(aiEngine.LastOpenedPhoto!.GetParameter("ai_denoise_amount") - 0.5f) < 1e-4f &&
                aiSession.CanExport);

            await aiSession.SetParameterAsync("ai_denoise_amount", 35f).ConfigureAwait(false);
            c.True("UsesAiDenoise=true 时 CanExport=false", !aiSession.CanExport && aiSession.AiDenoiseAmount == 35f);
            bool blocked = false;
            try { await aiSession.EnqueueExportAsync(Path.Combine(dir, "blocked.jpg"), new RawDevelopExportOptions()).ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { blocked = ex.Error == RawDevelopSessionError.ExportBlockedByAiDenoise; }
            c.True("UsesAiDenoise=true 时 EnqueueExportAsync 拒绝且不修改配方参数", blocked &&
                Math.Abs(aiSession.AiDenoiseAmount - 35f) < 1e-5 && !File.Exists(Path.Combine(dir, "blocked.jpg")));

            await aiSession.SetParameterAsync("ai_denoise_amount", 0f).ConfigureAwait(false);
            c.True("显式关闭 AI（Amount=0）后恢复 CanExport", aiSession.CanExport && !aiEngine.LastOpenedPhoto!.UsesAiDenoise);
        }
    }

    private static async Task TestSaveFidelityAndTransactionsAsync(Checks c, string root)
    {
        // A. 编辑保真：lenient Substitute 改写 CameraProfile + 补齐默认标量，不写入原 sidecar
        string dir = Path.Combine(root, "save-fidelity");
        Directory.CreateDirectory(dir);
        string rawPath = CopyFixture(dir, "Fidelity.ARW");
        byte[] rawSha = Sha256(rawPath);
        string sidecarPath = Path.Combine(dir, "Fidelity.xmp");
        await File.WriteAllBytesAsync(sidecarPath, BuildPartialFidelitySidecar("Fidelity.ARW")).ConfigureAwait(false);

        var sink = new FakeRefreshSink();
        var engine = new FakeRawDevelopEngine();
        engine.PendingApplyResults.Enqueue(new RawDevelopApplyResult(
            new[] { "Profile" }, new[] { "Substitute profile used" }, "Adobe Standard"));
        await using (var session = new RawDevelopSession(engine, refreshSink: sink))
        {
            await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
            c.True("Substitute 进入只读预览且会话内基线已被替身改写",
                session.IsReadOnlyPreview && session.BeforeRecipe != null &&
                session.BeforeRecipe.Edits.First(e => e.LocalName == "CameraProfile").Value == "Adobe Standard");

            // 只读时即使无差异 Save 仍拒绝（领域规则优先）
            bool roRejected = false;
            try { await session.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { roRejected = ex.Error == RawDevelopSessionError.ReadOnlyPreview; }
            c.True("只读预览下 SaveAsync 仍拒绝", roRejected);

            session.UnlockForEditing();
            await session.SetParameterAsync("exposure", 1.25f).ConfigureAwait(false);
            await session.SaveAsync().ConfigureAwait(false);

            byte[] onDisk = await File.ReadAllBytesAsync(sidecarPath).ConfigureAwait(false);
            var doc = XDocument.Parse(Encoding.UTF8.GetString(onDisk), LoadOptions.PreserveWhitespace);
            var desc = doc.Descendants().First(e => e.Name.LocalName == "Description");
            string? profileOnDisk = desc.Attribute(XName.Get("CameraProfile", Crs))?.Value;
            string? contrastAttr = desc.Attribute(XName.Get("Contrast2012", Crs))?.Value;
            bool contrastElement = desc.Elements(XName.Get("Contrast2012", Crs)).Any();
            string? highlightsOnDisk = desc.Attribute(XName.Get("Highlights2012", Crs))?.Value;
            double exposureOnDisk = double.Parse(
                XmpDevelopScalarReader.ReadEdits(onDisk).First(e => e.LocalName == "Exposure2012").Value,
                CultureInfo.InvariantCulture);

            c.True("只改曝光时原 CameraProfile 不被 Substitute 覆盖", profileOnDisk == "Custom Profile P");
            c.True("原 Highlights2012 自定义默认值保持且 Exposure2012 更新",
                highlightsOnDisk == "-20" && Math.Abs(exposureOnDisk - 1.25) < 1e-6);
            c.True("lenient 补齐的默认标量不新增到原 sidecar", contrastAttr == null && !contrastElement);
            c.True("保存用写器 fresh Sidecar 更新状态与 HasSidecar/dirty",
                session.HasSidecar && !session.IsDirty && session.Sidecar != null &&
                session.Sidecar.StorageId == new LocalFileRef(sidecarPath).StorageId);
            c.True("原 RAW SHA 不变且 RefreshSink 收到 fresh Sidecar ID",
                rawSha.AsSpan().SequenceEqual(Sha256(rawPath)) && sink.Calls.Count == 1 &&
                sink.Calls[0].Contains(session.Sidecar!.StorageId));

            // 无差异 Save 直接 No-op：不改字节、不扇出
            int sinkCallsBeforeNoop = sink.Calls.Count;
            await session.SaveAsync().ConfigureAwait(false);
            byte[] afterNoop = await File.ReadAllBytesAsync(sidecarPath).ConfigureAwait(false);
            c.True("已保存后再无差异 Save 为纯 No-op（不重写 sidecar、不触发 sink）",
                onDisk.AsSpan().SequenceEqual(afterNoop) && sink.Calls.Count == sinkCallsBeforeNoop);

            // 保存后 BeforeFrame 渲染失败：物理保存仍成功且后续 Save 不自锁、不撞 Create
            await session.SetParameterAsync("exposure", 1.6f).ConfigureAwait(false);
            var currentPhoto = engine.LastOpenedPhoto!;
            currentPhoto.ArmFailNextSnapshotRender();
            await session.SaveAsync().ConfigureAwait(false);
            c.True("物理成功后 BeforeFrame 渲染失败仅置 null 而不让 SaveAsync 失败",
                session.HasSidecar && !session.IsDirty && session.BeforeFrame == null &&
                Math.Abs(double.Parse(XmpDevelopScalarReader.ReadEdits(File.ReadAllBytes(sidecarPath))
                    .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture) - 1.6) < 1e-6);

            await session.SetParameterAsync("exposure", 1.8f).ConfigureAwait(false);
            await session.SaveAsync().ConfigureAwait(false);
            c.True("BeforeFrame 失败后下次 Save 走 UpdateAsync 正常完成（无自锁/无 Create 冲突）",
                session.BeforeFrame != null && Math.Abs(ReadExposure(session.BeforeFrame) - 1.8f) < 1e-4 &&
                sink.Calls.Count == 3);
        }

        // B. 无 sidecar 新建路径：无差异不建文件；有差异 Create+Update；Baseline null 拒绝 Create
        string createDir = Path.Combine(root, "save-create");
        string createRaw = CopyFixture(createDir, "CreateFlow.ARW");
        byte[] createRawSha = Sha256(createRaw);
        string createSidecar = Path.Combine(createDir, "CreateFlow.xmp");
        var createSink = new FakeRefreshSink();
        await using (var createSession = new RawDevelopSession(new FakeRawDevelopEngine(), refreshSink: createSink))
        {
            await createSession.OpenAsync(new LocalFileRef(createRaw)).ConfigureAwait(false);
            await createSession.SaveAsync().ConfigureAwait(false);
            c.True("无 sidecar 且无差异时 SaveAsync 不新建文件", !File.Exists(createSidecar) && createSink.Calls.Count == 0);

            await createSession.SetParameterAsync("exposure", 0.85f).ConfigureAwait(false);
            var props = await createSession.CurrentFile!.GetBasicPropertiesAsync().ConfigureAwait(false);
            await IoMetadataCacheDatabase.WriteAsync(createSession.CurrentFile.StorageId.Value, (long)props.Size!.Value,
                props.DateModified!.Value.ToUnixTimeMilliseconds(), new byte[] { 1, 2, 3 }).ConfigureAwait(false);

            await createSession.SaveAsync().ConfigureAwait(false);
            byte[] written = await File.ReadAllBytesAsync(createSidecar).ConfigureAwait(false);
            double diskExposure = double.Parse(XmpDevelopScalarReader.ReadEdits(written)
                .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
            c.True("CreateAsync(baseline)+UpdateAsync(diff) 生成 sidecar 且值正确、RAW 不变",
                createSession.HasSidecar && !createSession.IsDirty && Math.Abs(diskExposure - 0.85) < 1e-6 &&
                createRawSha.AsSpan().SequenceEqual(Sha256(createRaw)));
            c.True("新建保存后 io_cache RAW 条目失效且 sink 触发", createSink.Calls.Count == 1 &&
                await IoMetadataCacheDatabase.ReadAsync(createSession.CurrentFile.StorageId.Value, (long)props.Size!.Value,
                    props.DateModified!.Value.ToUnixTimeMilliseconds()).ConfigureAwait(false) == null);
        }

        string nullBaseDir = Path.Combine(root, "save-null-baseline");
        string nullBaseRaw = CopyFixture(nullBaseDir, "NullBase.ARW");
        var nullBaseEngine = new FakeRawDevelopEngine { ForceNullBaseline = true };
        await using (var nullSession = new RawDevelopSession(nullBaseEngine))
        {
            await nullSession.OpenAsync(new LocalFileRef(nullBaseRaw)).ConfigureAwait(false);
            c.True("Baseline=null 不阻断打开、渲染与导出", nullSession.IsOpen && nullSession.BeforeFrame != null && nullSession.CanExport);
            await nullSession.SetParameterAsync("exposure", 0.75f).ConfigureAwait(false);

            bool baselineRefused = false;
            try { await nullSession.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { baselineRefused = ex.Error == RawDevelopSessionError.BaselineUnavailable; }
            c.True("Baseline=null 时无 sidecar SaveAsync 拒绝为 BaselineUnavailable 且不建文件",
                baselineRefused && !File.Exists(Path.Combine(nullBaseDir, "NullBase.xmp")));

            // 会话未被卡死，关闭前可继续编辑
            await nullSession.SetParameterAsync("exposure", 1.05f).ConfigureAwait(false);
            c.True("Baseline 拒绝后编辑 gate 正常释放可继续工作", nullSession.IsDirty);
        }

        // C. refresh sink 抛错时 BeforeFrame 仍更新、物理结果保留且异常如实上抛
        string sinkDir = Path.Combine(root, "save-sink-error");
        string sinkRaw = CopyFixture(sinkDir, "SinkFail.ARW");
        var failingSink = new FakeRefreshSink { ThrowOnRefresh = true };
        await using (var failSession = new RawDevelopSession(new FakeRawDevelopEngine(), refreshSink: failingSink))
        {
            await failSession.OpenAsync(new LocalFileRef(sinkRaw)).ConfigureAwait(false);
            await failSession.SetParameterAsync("exposure", 0.5f).ConfigureAwait(false);
            bool sinkThrew = false;
            try { await failSession.SaveAsync().ConfigureAwait(false); }
            catch (InvalidOperationException) { sinkThrew = true; }
            c.True("refresh sink 抛错仍完成 BeforeFrame 更新与保存状态提交",
                sinkThrew && failSession.HasSidecar && !failSession.IsDirty && failSession.BeforeFrame != null &&
                Math.Abs(ReadExposure(failSession.BeforeFrame) - 0.5f) < 1e-4);
        }
    }

    private static async Task TestLatestWinsRenderAndGenerationAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "render-latest");
        string rawPath = CopyFixture(dir, "RenderLatest.ARW");
        var engine = new FakeRawDevelopEngine();
        await using var session = new RawDevelopSession(engine);
        await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);

        var photo = engine.LastOpenedPhoto!;
        int readyCount = 0;
        session.FrameReady += _ => Interlocked.Increment(ref readyCount);

        int baselineRenders = photo.RenderCount;
        for (int i = 0; i < 12; i++)
            await session.SetParameterAsync("exposure", i * 0.25f, held: true).ConfigureAwait(false);
        await session.ReleaseGestureAsync().ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);

        int rendersUsed = photo.RenderCount - baselineRenders;
        c.True("连续滑块编辑经 50ms 防抖合并渲染且最终帧为最新参数", rendersUsed <= 4 &&
            Math.Abs(ReadExposure(session.Frame!) - 2.75f) < 1e-4);
        c.True("FrameReady 只发布未过期帧", readyCount >= 1 && readyCount <= rendersUsed);

        // 慢渲染在途时提交编辑：编辑提交 dirty 前先推进渲染代际，慢帧不得在 dirty 提交后发布
        int slowExpectedSeq = photo.RenderCount + 1;
        var frameReadySeqs = new List<int>();
        void OnFrame(RawDevelopFrame frame) { lock (frameReadySeqs) frameReadySeqs.Add(BitConverter.ToInt32(frame.Pixels, 4)); }
        session.FrameReady += OnFrame;
        photo.ArmSlowNextRender();
        session.RequestRender();
        c.True("测试替身慢渲染已进入在途状态", photo.SlowRenderEntered.Wait(TimeSpan.FromSeconds(5)));

        session.RequestRender();
        var editTask = session.SetParameterAsync("exposure", 4.5f, held: false);
        photo.SlowRenderRelease.Set();
        await editTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        session.FrameReady -= OnFrame;

        c.True("过期慢渲染帧未通过 FrameReady 或 Frame 发布",
            frameReadySeqs.Count >= 1 && !frameReadySeqs.Contains(slowExpectedSeq) &&
            BitConverter.ToInt32(session.Frame!.Pixels, 4) > slowExpectedSeq &&
            Math.Abs(ReadExposure(session.Frame) - 4.5f) < 1e-4);
    }

    private static async Task TestExportQueueFifoSnapshotCancelAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "export-queue");
        string rawPath = CopyFixture(dir, "ExportQueue.ARW");
        var engine = new FakeRawDevelopEngine();
        engine.LastExportDelayMs = 120;
        await using var session = new RawDevelopSession(engine, exportQueueCapacity: 2);
        await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);

        string p1 = Path.Combine(dir, "e1.jpg");
        string p2 = Path.Combine(dir, "e2.jpg");
        string p3 = Path.Combine(dir, "e3.jpg");

        await session.SetParameterAsync("exposure", 1.25f).ConfigureAwait(false);
        var e1 = session.EnqueueExportAsync(p1, new RawDevelopExportOptions(RawDevelopExportFormat.Jpeg, quality: 88));
        await session.SetParameterAsync("exposure", 2.50f).ConfigureAwait(false);
        var e2 = session.EnqueueExportAsync(p2, new RawDevelopExportOptions(RawDevelopExportFormat.Tiff, longEdge: 512));
        await session.SetParameterAsync("exposure", 3.75f).ConfigureAwait(false);
        var cts3 = new CancellationTokenSource();
        var e3 = session.EnqueueExportAsync(p3, new RawDevelopExportOptions(), cts3.Token);
        cts3.CancelAfter(30);

        await session.WaitForExportIdleAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);

        bool e3Cancelled = false;
        try { await e3.ConfigureAwait(false); }
        catch (OperationCanceledException) { e3Cancelled = true; }
        var r1 = await e1.ConfigureAwait(false);
        var r2 = await e2.ConfigureAwait(false);

        c.True("导出队列 FIFO 执行且取消项跳过", e3Cancelled && e1.IsCompletedSuccessfully && e2.IsCompletedSuccessfully &&
            r1.Width > 0 && r2.Width > 0 && !File.Exists(p3) && File.Exists(p1) && File.Exists(p2));
        c.True("每次导出按入队时捕获的快照导出且选项随项携带", engine.ExportRecords.Count == 2 &&
            Math.Abs(engine.ExportRecords[0].Exposure - 1.25) < 1e-4 && engine.ExportRecords[0].TargetPath == p1 &&
            engine.ExportRecords[0].Options.Quality == 88 &&
            Math.Abs(engine.ExportRecords[1].Exposure - 2.50) < 1e-4 && engine.ExportRecords[1].Options.Format == RawDevelopExportFormat.Tiff &&
            engine.ExportRecords[1].Options.LongEdge == 512);
        c.True("导出过程不修改当前会话参数", Math.Abs(engine.LastOpenedPhoto!.CurrentExposure - 3.75f) < 1e-4);
        c.True("原生 photo 串行方法全局无并发重入", engine.AllPhotos.All(p => p.MaxConcurrentCalls <= 1));

        bool overwriteRejected = false;
        try { await session.EnqueueExportAsync(rawPath, new RawDevelopExportOptions(replace: true)).ConfigureAwait(false); }
        catch (ArgumentException) { overwriteRejected = true; }
        c.True("导出目标等于输入 RAW 时显式拒绝", overwriteRejected);

        var closeTasks = new List<Task<RawDevelopExportResult>>();
        for (int i = 0; i < 4; i++)
            closeTasks.Add(session.EnqueueExportAsync(Path.Combine(dir, $"close-{i}.jpg"), new RawDevelopExportOptions(replace: true)));
        await session.DisposeAsync().ConfigureAwait(false);
        var closeExceptions = await CollectTaskExceptionsAsync(closeTasks).ConfigureAwait(false);
        c.True("关闭会话时所有导出任务终结（取消/释放）且无原生并发重入",
            closeTasks.All(t => t.IsCompleted) && closeExceptions.All(ex => ex is OperationCanceledException or ObjectDisposedException) &&
            engine.AllPhotos.All(p => p.MaxConcurrentCalls <= 1));
    }

    private static async Task TestCancellationBackpressureAndCloseAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "cancel-and-close");
        string raw1 = CopyFixture(dir, "OpenFirst.ARW");
        string raw2 = CopyFixture(dir, "OpenSecond.ARW");
        string raw3 = CopyFixture(dir, "OpenThird.ARW");

        // 1. OpenAsync 在 _lifecycleGate 之后、_editGate 等待时被取消：nested try/finally 必须释放 _lifecycleGate
        var engine = new FakeRawDevelopEngine();
        var session = new RawDevelopSession(engine);
        await session.OpenAsync(new LocalFileRef(raw1)).ConfigureAwait(false);
        var firstPhoto = engine.LastOpenedPhoto!;
        firstPhoto.ArmBlockingSetParameter();
        var editTask = session.SetParameterAsync("exposure", 0.9f);
        c.True("前置编辑占用 _editGate 进入阻塞", firstPhoto.SetParameterEntered.Wait(TimeSpan.FromSeconds(5)));

        using var openCts = new CancellationTokenSource();
        var contendedOpen = session.OpenAsync(new LocalFileRef(raw2), openCts.Token);
        await Task.Delay(150).ConfigureAwait(false);
        openCts.Cancel();

        bool secondWaitCancelled = false;
        try { await contendedOpen.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (OperationCanceledException) { secondWaitCancelled = true; }
        firstPhoto.SetParameterRelease.Set();
        await editTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("OpenAsync 第二次 WaitAsync 取消返回 OperationCanceledException", secondWaitCancelled);

        await session.OpenAsync(new LocalFileRef(raw2)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("取消后 _lifecycleGate 已释放，后续 OpenAsync 可正常执行",
            string.Equals(session.CurrentFile?.Name, "OpenSecond.ARW", StringComparison.Ordinal));

        // 2. OpenPhoto 链接 token 取消（Fake 仅在 token 触发时中止）并清理，后续可重新打开
        engine.BlockNextOpenUntilCancel = true;
        using var openCts2 = new CancellationTokenSource();
        var cancelledOpen = session.OpenAsync(new LocalFileRef(raw3), openCts2.Token);
        c.True("慢速 OpenPhoto 已进入并收到可取消链接 token", engine.OpenEntered.Wait(TimeSpan.FromSeconds(5)) &&
            engine.LastOpenTokenCanBeCanceled);
        openCts2.Cancel();

        bool openPhotoCancelled = false;
        try { await cancelledOpen.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (OperationCanceledException) { openPhotoCancelled = true; }
        catch (RawDevelopEngineException ex) { openPhotoCancelled = ex.Status == 1; }
        c.True("OpenPhoto 期间取消令牌触发并结束 OpenAsync", openPhotoCancelled && !session.IsOpen);

        await session.OpenAsync(new LocalFileRef(raw3)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("取消打开后后续 OpenAsync 可复用会话成功", session.IsOpen &&
            string.Equals(session.CurrentFile?.Name, "OpenThird.ARW", StringComparison.Ordinal));

        // 3. RunOnEngineAsync 对当前 photo 注册 token -> CancelOutstanding，中断慢快照渲染且后续 reset 可用
        var currentPhoto = engine.LastOpenedPhoto!;
        currentPhoto.ArmCancelableSnapshotRender();
        using var snapshotCts = new CancellationTokenSource();
        var snapshotTask = session.RenderSnapshotAsync(session.BeforeRecipe!, cancellationToken: snapshotCts.Token);
        c.True("可取消快照渲染已进入阻塞", currentPhoto.CancelSnapshotRenderEntered.Wait(TimeSpan.FromSeconds(5)));
        snapshotCts.Cancel();

        bool snapshotCancelled = false;
        try { await snapshotTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or RawDevelopEngineException) { snapshotCancelled = true; }
        c.True("调用方令牌取消经 CancelOutstanding 中断当前 photo 在途调用", snapshotCancelled && currentPhoto.CancelCount >= 1);

        await session.SetParameterAsync("exposure", 0.3f).ConfigureAwait(false);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("CancelOutstanding 后下一次工作 reset 并正常完成", Math.Abs(ReadExposure(session.Frame!) - 0.3f) < 1e-4);
        await session.DisposeAsync().ConfigureAwait(false);

        // 4. 慢渲染（Render）在途时关闭会话：先取消 CTS 并调用 CancelOutstanding，等待 worker 退出后再 Dispose photo
        var closeEngine = new FakeRawDevelopEngine();
        var closeSession = new RawDevelopSession(closeEngine);
        string closeRaw = CopyFixture(Path.Combine(dir, "slow-render-close"), "SlowClose.ARW");
        await closeSession.OpenAsync(new LocalFileRef(closeRaw)).ConfigureAwait(false);
        await closeSession.WaitForIdleAsync().ConfigureAwait(false);
        var slowPhoto = closeEngine.LastOpenedPhoto!;
        slowPhoto.ArmCancelableRender();
        closeSession.RequestRender();
        c.True("关闭前慢渲染已在后台在途", slowPhoto.CancelRenderEntered.Wait(TimeSpan.FromSeconds(5)));

        await closeSession.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("慢渲染在途时 DisposeAsync 经 CancelOutstanding 快速完成且 photo 释放前调用已退出",
            slowPhoto.CancelCount >= 1 && slowPhoto.ActiveCallsAtDispose == 0 && slowPhoto.DisposeCount == 1);

        // 5. 导出背压可被调用方取消；队列/闸门堵满时 DisposeAsync 仍可完成且所有导出任务终结
        string bpDir = Path.Combine(dir, "backpressure");
        Directory.CreateDirectory(bpDir);
        string bpRaw = CopyFixture(bpDir, "Backpressure.ARW");
        var bpEngine = new FakeRawDevelopEngine();
        var bpSession = new RawDevelopSession(bpEngine, exportQueueCapacity: 1);
        await bpSession.OpenAsync(new LocalFileRef(bpRaw)).ConfigureAwait(false);
        var bpPhoto = bpEngine.LastOpenedPhoto!;
        bpPhoto.ArmBlockingFirstExport();

        string b1 = Path.Combine(bpDir, "bp1.jpg");
        var e1 = bpSession.EnqueueExportAsync(b1, new RawDevelopExportOptions(replace: true));
        c.True("首项导出在原生调用内阻塞", bpPhoto.ExportBlockEntered.Wait(TimeSpan.FromSeconds(5)));

        var e2 = bpSession.EnqueueExportAsync(Path.Combine(bpDir, "bp2.jpg"), new RawDevelopExportOptions(replace: true));
        var e3 = bpSession.EnqueueExportAsync(Path.Combine(bpDir, "bp3.jpg"), new RawDevelopExportOptions(replace: true));
        using var e4Cts = new CancellationTokenSource();
        var e4 = bpSession.EnqueueExportAsync(Path.Combine(bpDir, "bp4.jpg"), new RawDevelopExportOptions(replace: true), e4Cts.Token);
        await Task.Delay(120).ConfigureAwait(false);

        e4Cts.Cancel();
        bool backpressureCancelled = false;
        try { await e4.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (OperationCanceledException) { backpressureCancelled = true; }
        c.True("背压中的 EnqueueExportAsync 可被调用方令牌立即取消且不影响在途项", backpressureCancelled && !e1.IsCompleted);

        var e5 = bpSession.EnqueueExportAsync(Path.Combine(bpDir, "bp5.jpg"), new RawDevelopExportOptions(replace: true));
        await Task.Delay(50).ConfigureAwait(false);
        await bpSession.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        var pendingExportTasks = new Task[] { e1, e2, e3, e5 };
        var bpExceptions = await CollectTaskExceptionsAsync(pendingExportTasks).ConfigureAwait(false);
        c.True("队列/闸门背压满时 DisposeAsync 先取消后收敛，全部导出任务终结",
            pendingExportTasks.All(t => t.IsCompleted) &&
            bpExceptions.All(ex => ex is OperationCanceledException or ObjectDisposedException) &&
            bpPhoto.ActiveCallsAtDispose == 0 && bpPhoto.DisposeCount == 1);
    }

    private static async Task TestInFlightExportCancelAndImmediateQueuedCancelAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "export-inflight-cancel");
        string rawPath = CopyFixture(dir, "InflightCancel.ARW");

        // A. 在途导出取消：token -> CancelOutstanding 被原生感知、半成品清理、任务以取消结束，后续导出经 Reset 可用
        var engine = new FakeRawDevelopEngine();
        await using var session = new RawDevelopSession(engine);
        await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
        var photo = engine.LastOpenedPhoto!;
        photo.ArmBlockingFirstExport();

        string target = Path.Combine(dir, "inflight-out.jpg");
        using var cts = new CancellationTokenSource();
        var exportTask = session.EnqueueExportAsync(target, new RawDevelopExportOptions(replace: true), cts.Token);
        c.True("在途导出已进入原生阻塞调用", photo.ExportBlockEntered.Wait(TimeSpan.FromSeconds(5)));
        var cancelSw = System.Diagnostics.Stopwatch.StartNew();
        cts.Cancel();

        bool cancelled = false;
        try { await exportTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (OperationCanceledException) { cancelled = true; }
        cancelSw.Stop();
        c.True("Started 后在途导出取消等原生清理完成后才返回，且文件不存在",
            cancelled && cancelSw.ElapsedMilliseconds >= 140 && cancelSw.ElapsedMilliseconds < 5000 &&
            photo.NativeCancelledExports == 1 && !File.Exists(target) && photo.CancelCount >= 1);

        string followupTarget = Path.Combine(dir, "after-cancel-out.jpg");
        var followup = await session.EnqueueExportAsync(followupTarget, new RawDevelopExportOptions(replace: true))
            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("在途取消后下次导出经显式 ResetCancellation 清除标志并正常完成",
            followup.Width > 0 && File.Exists(followupTarget) && photo.ResetCount > 0 && photo.WorkStartedWithCancelFlagCount == 0);

        // B. 排队/背压项取消立即返回：前序在途导出未完成也不阻塞取消返回，被取消项不执行原生导出
        string qRaw = CopyFixture(Path.Combine(dir, "queued"), "QueueCancel.ARW");
        var qEngine = new FakeRawDevelopEngine();
        await using var qSession = new RawDevelopSession(qEngine, exportQueueCapacity: 2);
        await qSession.OpenAsync(new LocalFileRef(qRaw)).ConfigureAwait(false);
        var qPhoto = qEngine.LastOpenedPhoto!;
        qPhoto.ArmManualBlockingExport();

        string q1 = Path.Combine(dir, "queued-q1.jpg");
        string q2 = Path.Combine(dir, "queued-q2.jpg");
        string q3 = Path.Combine(dir, "queued-q3.jpg");
        var e1 = qSession.EnqueueExportAsync(q1, new RawDevelopExportOptions(replace: true), CancellationToken.None);
        c.True("前序导出占住消费者并阻塞于手动闩锁", qPhoto.ExportManualEntered.Wait(TimeSpan.FromSeconds(5)));

        using var q2Cts = new CancellationTokenSource();
        using var q3Cts = new CancellationTokenSource();
        var e2 = qSession.EnqueueExportAsync(q2, new RawDevelopExportOptions(replace: true), q2Cts.Token);
        var e3 = qSession.EnqueueExportAsync(q3, new RawDevelopExportOptions(replace: true), q3Cts.Token);
        await Task.Delay(100).ConfigureAwait(false);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        q2Cts.Cancel();
        bool e2CancelledImmediately = false;
        try { await e2.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (OperationCanceledException) { e2CancelledImmediately = true; }
        sw.Stop();

        q3Cts.Cancel();
        bool e3Cancelled = false;
        try { await e3.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (OperationCanceledException) { e3Cancelled = true; }

        c.True("排队/背压导出取消立即返回而不等前序在途导出结束",
            e2CancelledImmediately && e3Cancelled && sw.ElapsedMilliseconds < 1500 && !e1.IsCompleted);

        qPhoto.ManualExportRelease.Set();
        var e1Result = await e1.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await qSession.WaitForExportIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("已完成的导出返回成功，取消的排队项从未进入原生导出",
            e1Result.Width > 0 && File.Exists(q1) && !File.Exists(q2) && !File.Exists(q3) &&
            qEngine.ExportRecords.Count == 1 && qPhoto.WorkStartedWithCancelFlagCount == 0);
    }

    private static async Task TestDisposeInterruptsOpenStagesAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "dispose-during-open");
        string localRaw = CopyFixture(dir, "LocalDuringOpen.ARW");
        string localRaw2 = CopyFixture(dir, "LocalBeforeRender.ARW");

        // 1. 远端物化阶段持锁阻塞时 DisposeAsync：先取消 _closeCts 使物化 token 取消，再拿 _lifecycleGate 收敛
        string remoteBacking = CopyFixture(Path.Combine(dir, "remote-mat"), "RemoteOpen.ARW");
        var mat = new FakeMaterializer(root) { BlockNextMaterializeUntilCancel = true };
        var s1 = new RawDevelopSession(new FakeRawDevelopEngine(), mat);
        var open1 = s1.OpenAsync(new RemoteFileRef(remoteBacking, StorageProfile.RemoteProtocol), CancellationToken.None);
        c.True("OpenAsync 持 _lifecycleGate 阻塞在物化阶段", mat.MaterializeEntered.Wait(TimeSpan.FromSeconds(5)) && !open1.IsCompleted);
        await s1.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var open1Errors = await CollectTaskExceptionsAsync(new Task[] { open1 }).ConfigureAwait(false);
        c.True("DisposeAsync 未等 _lifecycleGate 即取消物化令牌并完整收敛关闭",
            mat.MaterializeCancelledCount == 1 && open1.IsCompleted && open1Errors.All(ex => ex is OperationCanceledException));

        // 2. OpenPhoto 解码阶段阻塞（调用方传 None token）时 DisposeAsync 取消链接 token 打断原生打开
        var e2 = new FakeRawDevelopEngine { BlockNextOpenUntilCancel = true };
        var s2 = new RawDevelopSession(e2);
        var open2 = s2.OpenAsync(new LocalFileRef(localRaw), CancellationToken.None);
        c.True("OpenAsync 阻塞在 OpenPhoto 解码", e2.OpenEntered.Wait(TimeSpan.FromSeconds(5)));
        await s2.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var open2Errors = await CollectTaskExceptionsAsync(new Task[] { open2 }).ConfigureAwait(false);
        c.True("DisposeAsync 打断持锁中的 OpenPhoto 解码并收敛完成",
            open2.IsCompleted && open2Errors.All(ex => ex is OperationCanceledException || ex is RawDevelopEngineException { Status: 1 }));

        // 3. Open 的 BeforeRender 阶段阻塞（未提交 photo）时 DisposeAsync 取消触发 CancelOutstanding 并清理由 Open 收尾
        var e3 = new FakeRawDevelopEngine();
        e3.ArmOpenCancelableBeforeRender();
        var s3 = new RawDevelopSession(e3);
        var open3 = s3.OpenAsync(new LocalFileRef(localRaw2), CancellationToken.None);
        FakePhoto? openingPhoto = null;
        var waitStart = DateTime.UtcNow;
        while ((openingPhoto = e3.LastOpenedPhoto) == null && DateTime.UtcNow - waitStart < TimeSpan.FromSeconds(5))
            await Task.Delay(20).ConfigureAwait(false);
        c.True("Open 进入 BeforeRender 并在 RenderSnapshot 中阻塞",
            openingPhoto != null && openingPhoto.CancelSnapshotRenderEntered.Wait(TimeSpan.FromSeconds(5)));

        await s3.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var open3Errors = await CollectTaskExceptionsAsync(new Task[] { open3 }).ConfigureAwait(false);
        c.True("DisposeAsync 打断 BeforeRender 且未提交 photo 由 Open 清理释放一次",
            openingPhoto != null && openingPhoto.CancelCount >= 1 && openingPhoto.DisposeCount == 1 &&
            open3.IsCompleted && open3Errors.Count == 1);
    }

    private static async Task TestRenderSnapshotCloseRaceAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "render-snapshot-close");
        string rawPath = CopyFixture(dir, "SnapshotClose.ARW");
        var engine = new FakeRawDevelopEngine();
        var session = new RawDevelopSession(engine);
        await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
        await session.WaitForIdleAsync().ConfigureAwait(false);

        var photo = engine.LastOpenedPhoto!;
        photo.ArmSlowNextRender();
        session.RequestRender();
        c.True("前置慢渲染持有 engineGate", photo.SlowRenderEntered.Wait(TimeSpan.FromSeconds(5)));

        int snapshotRendersBefore = photo.SnapshotRenderCount;
        int resetsBefore = photo.ResetCount;
        var rsTask = session.RenderSnapshotAsync(session.BeforeRecipe!, cancellationToken: CancellationToken.None);
        await Task.Delay(80).ConfigureAwait(false);

        var disposeTask = session.DisposeAsync().AsTask();
        bool closeCancelledRs = false;
        try { await rsTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (OperationCanceledException) { closeCancelledRs = true; }

        // 慢渲染仍阻塞在 _engineGate 内，DisposeAsync 尚未进入 photo.Dispose（其内部 RunOnEngineAsync 也会 ResetCancellation）
        int resetsAfterRsExit = photo.ResetCount;
        int snapshotsAfterRsExit = photo.SnapshotRenderCount;
        photo.SlowRenderRelease.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        c.True("关闭后 RenderSnapshotAsync 以取消失败返回，未 ResetCancellation 也未渲染新快照帧",
            closeCancelledRs && snapshotsAfterRsExit == snapshotRendersBefore && resetsAfterRsExit == resetsBefore);
    }

    private static async Task TestUnsupportedRecipeSaveAndRefreshTokenAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "unsupported-recipe-save");
        string rawPath = CopyFixture(dir, "AiSave.ARW");
        string sidecarPath = Path.Combine(dir, "AiSave.xmp");
        await File.WriteAllBytesAsync(sidecarPath, BuildSidecarPacket("AiSave.ARW", 0.4)).ConfigureAwait(false);
        byte[] beforeBytes = await File.ReadAllBytesAsync(sidecarPath).ConfigureAwait(false);

        var sink = new FakeRefreshSink();
        await using var session = new RawDevelopSession(new FakeRawDevelopEngine(), refreshSink: sink);
        await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);

        await session.SetParameterAsync("ai_denoise_amount", 1.0f).ConfigureAwait(false);
        bool aiOnlyRejected = false;
        try { await session.SaveAsync().ConfigureAwait(false); }
        catch (RawDevelopSessionException ex) { aiOnlyRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }
        byte[] afterAiOnly = await File.ReadAllBytesAsync(sidecarPath).ConfigureAwait(false);
        c.True("仅改 ai_denoise_amount 保存拒绝为 UnsupportedRecipeChanges、保持 dirty 且不写盘",
            aiOnlyRejected && session.IsDirty && beforeBytes.AsSpan().SequenceEqual(afterAiOnly) && sink.Calls.Count == 0);

        await session.SetParameterAsync("exposure", 2.25f).ConfigureAwait(false);
        bool aiPlusExposureRejected = false;
        try { await session.SaveAsync().ConfigureAwait(false); }
        catch (RawDevelopSessionException ex) { aiPlusExposureRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }
        byte[] afterBoth = await File.ReadAllBytesAsync(sidecarPath).ConfigureAwait(false);
        double diskExposure = double.Parse(XmpDevelopScalarReader.ReadEdits(afterBoth)
            .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
        c.True("AI amount 与曝光同时改时同样拒绝且不部分写入曝光标量",
            aiPlusExposureRejected && session.IsDirty && beforeBytes.AsSpan().SequenceEqual(afterBoth) &&
            Math.Abs(diskExposure - 0.4) < 1e-6);

        // 非零标量 diff（曝光已改）后再做非标量变更：组合不得绕过，不能部分写
        string comboRaw = CopyFixture(Path.Combine(dir, "combo"), "ComboSave.ARW");
        string comboSidecar = Path.Combine(dir, "combo", "ComboSave.xmp");
        await File.WriteAllBytesAsync(comboSidecar, BuildSidecarPacket("ComboSave.ARW", 0.4)).ConfigureAwait(false);
        byte[] comboBefore = await File.ReadAllBytesAsync(comboSidecar).ConfigureAwait(false);
        var comboSink = new FakeRefreshSink();
        await using (var comboSession = new RawDevelopSession(new FakeRawDevelopEngine(), refreshSink: comboSink))
        {
            await comboSession.OpenAsync(new LocalFileRef(comboRaw)).ConfigureAwait(false);
            await comboSession.SetParameterAsync("exposure", 1.6f).ConfigureAwait(false);
            await comboSession.SetParameterAsync("midtone_nonscalar", 30f).ConfigureAwait(false);

            bool comboRejected = false;
            try { await comboSession.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { comboRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }
            byte[] comboAfter = await File.ReadAllBytesAsync(comboSidecar).ConfigureAwait(false);
            double comboDiskExp = double.Parse(XmpDevelopScalarReader.ReadEdits(comboAfter)
                .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
            c.True("曝光(diff非空)+非标量midtone组合保存拒绝且不部分写入曝光",
                comboRejected && comboSession.IsDirty && comboBefore.AsSpan().SequenceEqual(comboAfter) &&
                Math.Abs(comboDiskExp - 0.4) < 1e-6 && comboSink.Calls.Count == 0);

            // Undo 回 opened 重算清除粘滞标记，恢复可表达增量的正常保存
            await comboSession.UndoAsync().ConfigureAwait(false);
            await comboSession.UndoAsync().ConfigureAwait(false);
            c.True("Undo 两次回到打开配方后 IsDirty=false 且可正常 No-op 保存", !comboSession.IsDirty);
            await comboSession.SaveAsync().ConfigureAwait(false);

            await comboSession.SetParameterAsync("exposure", 1.2f).ConfigureAwait(false);
            await comboSession.SaveAsync().ConfigureAwait(false);
            c.True("Undo 清除粘滞标记后仅标量增量可正常保存", comboSession.HasSidecar && !comboSession.IsDirty &&
                Math.Abs(double.Parse(XmpDevelopScalarReader.ReadEdits(File.ReadAllBytes(comboSidecar))
                    .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture) - 1.2) < 1e-6);

            // 再次触发非标量粘滞后，单独 Undo 该非标量步骤回到 opened 也可清除
            await comboSession.SetParameterAsync("midtone_nonscalar", 12f).ConfigureAwait(false);
            bool secondStickyRejected = false;
            try { await comboSession.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { secondStickyRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }
            await comboSession.UndoAsync().ConfigureAwait(false);
            // 撤销回已保存配方（1.2 曝光 + 0 midtone）时 RecipeJson 等于 _openedRecipe，粘滞随之清除
            bool rejectedAfterUndo = false;
            try { await comboSession.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException) { rejectedAfterUndo = true; }
            c.True("二次粘滞后 Undo 回当前基线可重算清除并恢复保存",
                secondStickyRejected && !rejectedAfterUndo && !comboSession.IsDirty);
        }

        // refresh sink 固定收到 None token；物理保存后即使调用方取消 Save token，完整扇出仍不中断
        var probeSink = new FakeRefreshSink();
        string probeRaw = CopyFixture(Path.Combine(dir, "probe"), "ProbeSave.ARW");
        await using (var tokenSession = new RawDevelopSession(new FakeRawDevelopEngine(), refreshSink: probeSink))
        {
            await tokenSession.OpenAsync(new LocalFileRef(probeRaw)).ConfigureAwait(false);
            await tokenSession.SetParameterAsync("exposure", 1.1f).ConfigureAwait(false);
            using var saveCts = new CancellationTokenSource();
            await tokenSession.SaveAsync(saveCts.Token).ConfigureAwait(false);
            c.True("refresh sink 固定收到 CancellationToken.None", probeSink.LastToken == CancellationToken.None);
        }

        var fullFanoutSink = new FakeRefreshSink { FanoutDelayMs = 200 };
        string fanoutRaw = CopyFixture(Path.Combine(dir, "full-fanout"), "FanoutSave.ARW");
        await using (var fanoutSession = new RawDevelopSession(new FakeRawDevelopEngine(), refreshSink: fullFanoutSink))
        {
            await fanoutSession.OpenAsync(new LocalFileRef(fanoutRaw)).ConfigureAwait(false);
            await fanoutSession.SetParameterAsync("exposure", 0.95f).ConfigureAwait(false);
            using var fanoutCts = new CancellationTokenSource();
            var saveTask = fanoutSession.SaveAsync(fanoutCts.Token);
            c.True("refresh sink 已开始在延迟工作中模拟主屏索引/缓存刷新", fullFanoutSink.SinkEntered.Wait(TimeSpan.FromSeconds(5)));
            fanoutCts.Cancel(); // 物理写完成后取消调用方 token，不应打断扇出

            await saveTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            string fanoutSidecar = Path.Combine(dir, "full-fanout", "FanoutSave.xmp");
            double savedExposure = double.Parse(XmpDevelopScalarReader.ReadEdits(File.ReadAllBytes(fanoutSidecar))
                .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
            c.True("Save 调用方在扇出期取消不造成半扇出，refresh 完整完成后 Save 正常返回",
                fullFanoutSink.CompletedFanoutCount == 1 && fullFanoutSink.LastToken == CancellationToken.None &&
                Math.Abs(savedExposure - 0.95) < 1e-6 && fanoutSession.HasSidecar && !fanoutSession.IsDirty &&
                fanoutSession.BeforeFrame != null && Math.Abs(ReadExposure(fanoutSession.BeforeFrame) - 0.95f) < 1e-4);
        }
    }

    private static async Task TestManualNonScalarRevertAndRedoAsync(Checks c, string root)
    {
        string dir = Path.Combine(root, "manual-nonscalar-revert");
        Directory.CreateDirectory(dir);

        // 序列 1：midtone 1.0 -> 1.2 -> exposure 0.5 -> midtone 回 1.0 -> Save 成功且只写曝光
        string raw1 = CopyFixture(dir, "ManualRevert.ARW");
        string sidecar1 = Path.Combine(dir, "ManualRevert.xmp");
        await File.WriteAllBytesAsync(sidecar1, BuildSidecarPacket("ManualRevert.ARW", 0.4)).ConfigureAwait(false);
        var attrsBefore1 = ReadCrsAttributes(sidecar1);
        await using (var s1 = new RawDevelopSession(new FakeRawDevelopEngine()))
        {
            await s1.OpenAsync(new LocalFileRef(raw1)).ConfigureAwait(false);
            await s1.SetParameterAsync("midtone_nonscalar", 1.2f).ConfigureAwait(false);
            await s1.SetParameterAsync("exposure", 0.5f).ConfigureAwait(false);
            await s1.SetParameterAsync("midtone_nonscalar", 1.0f).ConfigureAwait(false);
            await s1.SaveAsync().ConfigureAwait(false);

            var attrsAfter1 = ReadCrsAttributes(sidecar1);
            var changed1 = attrsBefore1.Keys.Union(attrsAfter1.Keys, StringComparer.Ordinal)
                .Where(k => attrsBefore1.GetValueOrDefault(k) != attrsAfter1.GetValueOrDefault(k))
                .ToArray();
            c.True("midtone 1.0->1.2 后 exposure 0.5 再回改 midtone 1.0，Save 成功且只写曝光",
                !s1.IsDirty && changed1.Length == 1 && changed1[0] == "Exposure2012" && attrsAfter1["Exposure2012"] == "0.50");

            // 成功 Save 清空字典后新基线仍为 midtone=1.0：再次修改拒绝、再回改立即清除
            await s1.SetParameterAsync("midtone_nonscalar", 1.25f).ConfigureAwait(false);
            bool modifyAgainRejected = false;
            try { await s1.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { modifyAgainRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }
            await s1.SetParameterAsync("midtone_nonscalar", 1.0f).ConfigureAwait(false);
            await s1.SaveAsync().ConfigureAwait(false);
            c.True("Save 清字典后再次修改仍拒绝，回改基线立即恢复可保存", modifyAgainRejected && !s1.IsDirty);
        }

        // 序列 2（Undo 路径）：保留曝光差异使 JSON 不全等于 opened，走跟踪字典比较而非全等分支
        string raw2 = CopyFixture(dir, "UndoPath.ARW");
        string sidecar2 = Path.Combine(dir, "UndoPath.xmp");
        await File.WriteAllBytesAsync(sidecar2, BuildSidecarPacket("UndoPath.ARW", 0.3)).ConfigureAwait(false);
        await using (var s2 = new RawDevelopSession(new FakeRawDevelopEngine()))
        {
            await s2.OpenAsync(new LocalFileRef(raw2)).ConfigureAwait(false);
            await s2.SetParameterAsync("exposure", 0.6f).ConfigureAwait(false);
            await s2.SetParameterAsync("midtone_nonscalar", 1.4f).ConfigureAwait(false);
            bool comboRejected = false;
            try { await s2.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { comboRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }

            await s2.UndoAsync().ConfigureAwait(false); // Undo 回 midtone=1.0 基线（当前 JSON 因曝光仍 != opened）
            await s2.SaveAsync().ConfigureAwait(false); // 粘滞已清 -> 写入曝光的合法增量

            var diskEdits2 = XmpDevelopScalarReader.ReadEdits(File.ReadAllBytes(sidecar2));
            double exp2 = double.Parse(diskEdits2.First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
            c.True("Undo 回改非标量参数到基线即清除标记并允许曝光增量保存",
                comboRejected && !s2.IsDirty && Math.Abs(exp2 - 0.6) < 1e-6);
        }

        // 序列 3（Redo 路径）：Undo 回基线后不清字典，Redo 再改离基线重新置位且不写部分字段
        string raw3 = CopyFixture(dir, "RedoPath.ARW");
        string sidecar3 = Path.Combine(dir, "RedoPath.xmp");
        await File.WriteAllBytesAsync(sidecar3, BuildSidecarPacket("RedoPath.ARW", 0.35)).ConfigureAwait(false);
        await using (var s3 = new RawDevelopSession(new FakeRawDevelopEngine()))
        {
            await s3.OpenAsync(new LocalFileRef(raw3)).ConfigureAwait(false);
            await s3.SetParameterAsync("exposure", 0.7f).ConfigureAwait(false);
            await s3.SetParameterAsync("midtone_nonscalar", 1.5f).ConfigureAwait(false);
            await s3.UndoAsync().ConfigureAwait(false); // midtone 回 1.0，跟踪字典保留 [midtone:1.0]
            await s3.RedoAsync().ConfigureAwait(false); // Redo 把 midtone 重新改回 1.5（parameterName 为 null）

            bool redoRejected = false;
            try { await s3.SaveAsync().ConfigureAwait(false); }
            catch (RawDevelopSessionException ex) { redoRejected = ex.Error == RawDevelopSessionError.UnsupportedRecipeChanges; }
            double expOnDisk = double.Parse(XmpDevelopScalarReader.ReadEdits(File.ReadAllBytes(sidecar3))
                .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
            c.True("Redo 把非标量重新改离基线后重新置位拒绝，且曝光不部分写入",
                redoRejected && s3.IsDirty && Math.Abs(expOnDisk - 0.35) < 1e-6);

            await s3.SetParameterAsync("midtone_nonscalar", 1.0f).ConfigureAwait(false); // 手动回改回基线
            await s3.SaveAsync().ConfigureAwait(false);
            double expAfterRevert = double.Parse(XmpDevelopScalarReader.ReadEdits(File.ReadAllBytes(sidecar3))
                .First(e => e.LocalName == "Exposure2012").Value, CultureInfo.InvariantCulture);
            c.True("Redo 触发拒绝后再次手动回改仍清除并保存曝光", Math.Abs(expAfterRevert - 0.7) < 1e-6 && !s3.IsDirty);
        }
    }

    private static Dictionary<string, string> ReadCrsAttributes(string sidecarPath)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(File.ReadAllBytes(sidecarPath)), LoadOptions.PreserveWhitespace);
        var desc = doc.Descendants().First(e => e.Name.LocalName == "Description");
        return desc.Attributes()
            .Where(a => !a.IsNamespaceDeclaration && a.Name.NamespaceName == Crs)
            .ToDictionary(a => a.Name.LocalName, a => a.Value, StringComparer.Ordinal);
    }

    private static async Task TestMemoryFootprintTrimAndDisposeAsync(Checks c, string root)
    {
        int standaloneDrops = 0;
        long standaloneFootprint = 12345;
        var standaloneClient = new RawDevelopMemoryClient(() => standaloneFootprint, () => Interlocked.Increment(ref standaloneDrops));
        c.True("独立 RawDevelopMemoryClient 构造注册且 Footprint 走回调",
            CountMemoryClientInstances(standaloneClient) == 1 && standaloneClient.FootprintBytes == 12345);
        standaloneFootprint = 54321;
        standaloneClient.Trim(PressureLevel.Caution);
        standaloneClient.Trim(PressureLevel.Warning);
        standaloneClient.Trim(PressureLevel.Critical);
        await Task.Delay(100).ConfigureAwait(false);
        c.True("独立客户端 Caution 不投递、Warning/Critical 合并投递", standaloneDrops >= 1 && standaloneDrops <= 2 &&
            standaloneClient.FootprintBytes == 54321);
        standaloneClient.Dispose();
        standaloneClient.Dispose();
        int dropsAfterDispose = standaloneDrops;
        standaloneClient.Trim(PressureLevel.Critical);
        await Task.Delay(100).ConfigureAwait(false);
        c.True("独立客户端 Dispose 对称注销且幂等、注销后 Trim 不投递",
            CountMemoryClientInstances(standaloneClient) == 0 && standaloneDrops == dropsAfterDispose);

        string dir = Path.Combine(root, "memory-trim");
        string rawPath = CopyFixture(dir, "MemTrim.ARW");
        var engine = new FakeRawDevelopEngine();
        await using (var session = new RawDevelopSession(engine))
        {
            await session.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
            await session.WaitForIdleAsync().ConfigureAwait(false);

            var photo = engine.LastOpenedPhoto!;
            c.Equal("构造会话即注册 MemoryClient", CountMemoryClientInstances(session.MemoryClient), 1);
            long expectedRendererBytes = (long)photo.ImageWidth * photo.ImageHeight * 12;
            long expectedBase = (long)photo.ImageWidth * photo.ImageHeight * 12;
            long frameBytes = session.Frame!.Pixels.LongLength + session.BeforeFrame!.Pixels.LongLength;
            c.Equal("footprint = 解码 w*h*12 + Renderer + 常驻帧字节", expectedBase + expectedRendererBytes + frameBytes, session.MemoryClient.FootprintBytes);
            c.True("footprint 含当前帧缓存", session.MemoryFootprintBytes > expectedBase + expectedRendererBytes);

            session.MemoryClient.Trim(PressureLevel.Caution);
            await Task.Delay(120).ConfigureAwait(false);
            c.Equal("Caution 仅记账不 drop Renderer", 0, photo.DropRendererCount);

            photo.ArmBlockingDrop();
            int testThread = Environment.CurrentManagedThreadId;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 6; i++) session.MemoryClient.Trim(PressureLevel.Warning);
            session.MemoryClient.Trim(PressureLevel.Critical);
            sw.Stop();
            c.True("Warning/Critical Trim 非阻塞投递返回", sw.ElapsedMilliseconds < 500);

            c.True("worker 在后台开始执行 DropRenderer", photo.DropStarted.Wait(TimeSpan.FromSeconds(5)));
            for (int i = 0; i < 5; i++) session.MemoryClient.Trim(PressureLevel.Critical);
            photo.DropRelease.Set();
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await Task.Delay(80).ConfigureAwait(false);

            c.True("单飞 drop 只执行一次且在非 Trim 调用线程执行", photo.DropRendererCount == 1 &&
                photo.LastDropThreadId != 0 && photo.LastDropThreadId != testThread && !photo.RendererAlive);
            long footprintAfterDrop = session.MemoryClient.FootprintBytes;
            c.Equal("Drop 后 footprint 扣除 Renderer 估算", expectedBase + frameBytes, footprintAfterDrop);

            session.RequestRender();
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            c.True("Drop 后下次 Render 惰性重建 Renderer", photo.RendererAlive && photo.RenderCount >= 2 &&
                session.MemoryClient.FootprintBytes >= expectedBase + expectedRendererBytes);
        }

        c.True("会话释放后 MemoryClient 对称注销", engine.AllPhotos.All(p => p.DisposeCount == 1));

        var tempSession = new RawDevelopSession(new FakeRawDevelopEngine());
        string raw2 = CopyFixture(Path.Combine(dir, "disposed"), "Disposed.ARW");
        await tempSession.OpenAsync(new LocalFileRef(raw2)).ConfigureAwait(false);
        await tempSession.DisposeAsync().ConfigureAwait(false);
        bool objectDisposed = false;
        try { await tempSession.SetParameterAsync("exposure", 1f).ConfigureAwait(false); }
        catch (ObjectDisposedException) { objectDisposed = true; }
        bool exportDisposed = false;
        try { await tempSession.EnqueueExportAsync(Path.Combine(dir, "none.jpg"), new RawDevelopExportOptions()).ConfigureAwait(false); }
        catch (ObjectDisposedException) { exportDisposed = true; }
        c.True("DisposeAsync 后编辑与导出抛 ObjectDisposedException", objectDisposed && exportDisposed);
        await tempSession.DisposeAsync().ConfigureAwait(false);
    }

    // ---- 辅助 ----

    private static async Task<List<Exception>> CollectTaskExceptionsAsync(IEnumerable<Task> tasks)
    {
        var exceptions = new List<Exception>();
        foreach (var t in tasks)
        {
            try { await t.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception ex) { exceptions.Add(ex); }
        }
        return exceptions;
    }

    private static long NextDisposeOrder() => Interlocked.Increment(ref _disposeOrderCounter);

    private static int CountMemoryClientInstances(object target)
    {
        var field = typeof(MemoryGovernor).GetField("_clients", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("找不到 MemoryGovernor._clients");
        var list = (System.Collections.IList)field.GetValue(null)!;
        int count = 0;
        foreach (var item in list)
            if (ReferenceEquals(item, target)) count++;
        return count;
    }

    private static string CopyFixture(string targetDir, string fileName)
    {
        Directory.CreateDirectory(targetDir);
        string source = ResolveRepoFile(RawFixtureRelative);
        string target = Path.Combine(targetDir, fileName);
        File.Copy(source, target, overwrite: true);
        return target;
    }

    private static string ResolveRepoFile(string relative)
    {
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("找不到夹具文件 " + relative);
    }

    private static byte[] Sha256(string path) => SHA256.HashData(File.ReadAllBytes(path));

    private static byte[] BuildSidecarPacket(string rawFileName, double exposure)
    {
        var baseline = new XmpDevelopBaseline("Adobe Color", "Adobe Color", 5400, 0);
        byte[] basePacket = XmpDevelopBaselineBuilder.BuildPacket(rawFileName, 0, baseline);
        var applied = XmpDevelopEditor.ApplyEdits(basePacket, new[]
        {
            XmpDevelopScalarEdit.Crs("Exposure2012", exposure.ToString("0.00", CultureInfo.InvariantCulture)),
        });
        if (!applied.Succeeded || applied.Packet == null)
            throw new InvalidOperationException("构造测试 sidecar 失败：" + applied.Error);
        return applied.Packet;
    }

    private static byte[] BuildPartialFidelitySidecar(string rawFileName)
    {
        string xml = $"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n" +
            $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            $"<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmlns:crs=\"{Crs}\" " +
            $"xmp:Rating=\"3\"   crs:HasSettings=\"True\" crs:AlreadyApplied=\"False\" crs:ProcessVersion=\"15.4\" " +
            $"crs:WhiteBalance=\"As Shot\" crs:Temperature=\"5550\" crs:Tint=\"+12\" crs:CameraProfile=\"Custom Profile P\" " +
            $"crs:Exposure2012=\"+0.50\" crs:Highlights2012=\"-20\">" +
            $"<crs:Look rdf:parseType=\"Resource\"><crs:Name>Custom Look L</crs:Name><crs:Amount>1</crs:Amount></crs:Look>" +
            $"</rdf:Description></rdf:RDF></x:xmpmeta>\n<?xpacket end=\"w\"?>";
        var bytes = Encoding.UTF8.GetBytes(xml);
        return XmpDevelopEditor.ApplyEdits(bytes, new[] { XmpDevelopScalarEdit.Crs("Exposure2012", "+0.50") }).Packet ?? bytes;
    }

    private static float ReadExposure(RawDevelopFrame frame) => BitConverter.ToSingle(frame.Pixels, 0);

    private sealed class FakeRefreshSink : IRawDevelopMetadataRefreshSink
    {
        private readonly List<IReadOnlyList<StorageItemId>> _calls = new();
        public IReadOnlyList<IReadOnlyList<StorageItemId>> Calls { get { lock (_calls) return _calls.ToList(); } }
        public bool ThrowOnRefresh { get; init; }
        public int FanoutDelayMs { get; init; }
        public int CompletedFanoutCount { get; private set; }
        public CancellationToken? LastToken { get; private set; }
        public ManualResetEventSlim SinkEntered { get; } = new(false);

        public async Task RefreshAfterSidecarWriteAsync(IReadOnlyList<StorageItemId> storageIds, CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            lock (_calls) _calls.Add(storageIds);
            if (ThrowOnRefresh) throw new InvalidOperationException("模拟刷新端口失败");
            if (FanoutDelayMs > 0)
            {
                SinkEntered.Set();
                await Task.Delay(TimeSpan.FromMilliseconds(FanoutDelayMs), cancellationToken).ConfigureAwait(false);
            }
            CompletedFanoutCount++;
        }
    }

    private sealed class FakeMaterializer : IFileMaterializer
    {
        private readonly string _root;
        private int _requestCount;
        private int _materializeCancelledCount;

        public FakeMaterializer(string root) => _root = root;

        public bool BlockNextMaterializeUntilCancel { get; set; }
        public ManualResetEventSlim MaterializeEntered { get; } = new(false);
        public int MaterializeCancelledCount => Volatile.Read(ref _materializeCancelledCount);
        public FakeMaterializedFile? LastMaterialized { get; private set; }
        public int RequestCount => Volatile.Read(ref _requestCount);

        public async Task<IMaterializedFile> MaterializeAsync(IFileRef file, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requestCount);
            if (BlockNextMaterializeUntilCancel)
            {
                BlockNextMaterializeUntilCancel = false;
                MaterializeEntered.Set();
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < deadline)
                    await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                    throw new TimeoutException("物化未在超时内观察到令牌取消。");
                Interlocked.Increment(ref _materializeCancelledCount);
                cancellationToken.ThrowIfCancellationRequested();
            }

            string dir = Path.Combine(_root, "materialized-store", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, file.Name);
            await using (var src = await file.OpenReadAsync(cancellationToken).ConfigureAwait(false))
            await using (var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);

            var result = new FakeMaterializedFile(target);
            LastMaterialized = result;
            return result;
        }
    }

    private sealed class FakeMaterializedFile : IMaterializedFile
    {
        public FakeMaterializedFile(string localPath)
        {
            LocalPath = localPath;
            Size = new FileInfo(localPath).Length;
        }

        public int DisposeCount { get; private set; }
        public long DisposeOrder { get; private set; }
        public string LocalPath { get; }
        public long Size { get; }

        public Stream OpenRead() => File.OpenRead(LocalPath);
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(OpenRead());

        public void Dispose()
        {
            if (DisposeCount > 0) return;
            DisposeCount = 1;
            DisposeOrder = NextDisposeOrder();
        }
    }

    private sealed class TierWrappedFileRef : IFileRef
    {
        private readonly LocalFileRef _inner;
        private readonly StorageProfile _profile;
        public TierWrappedFileRef(string localPath, StorageProfile profile)
        {
            _inner = new LocalFileRef(localPath);
            _profile = profile;
        }

        public string Name => _inner.Name;
        public Uri Path => _inner.Path;
        public StorageItemId StorageId => _inner.StorageId;
        public string? TryGetLocalPath() => _inner.TryGetLocalPath();
        public StorageProfile Profile => _profile;
        public StorageCapabilities Capabilities => StorageCapabilities.Local;
        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) => _inner.OpenReadAsync(cancellationToken);
        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default) => _inner.GetBasicPropertiesAsync(cancellationToken);
        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default) => _inner.GetParentAsync(cancellationToken);
    }

    private sealed class RemoteFileRef : IFileRef
    {
        private readonly string _backingPath;
        private readonly Uri _uri = new("https://example.invalid/remote/" + Guid.NewGuid().ToString("N"));

        public RemoteFileRef(string backingPath, StorageProfile profile)
        {
            _backingPath = backingPath;
            Profile = profile;
        }

        public string Name => System.IO.Path.GetFileName(_backingPath);
        public Uri Path => _uri;
        public StorageItemId StorageId => StorageItemId.FromProvider("test-remote", _uri.AbsoluteUri);
        public string? TryGetLocalPath() => null;
        public StorageProfile Profile { get; }
        public StorageCapabilities Capabilities => new()
        {
            AtomicReplace = StorageCapability.Unsupported,
            CreateChild = StorageCapability.Unsupported,
            Delete = StorageCapability.Unsupported,
        };

        public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<Stream>(new FileStream(_backingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        public Task<StorageItemBasicProperties> GetBasicPropertiesAsync(CancellationToken cancellationToken = default)
        {
            var info = new FileInfo(_backingPath);
            return Task.FromResult(new StorageItemBasicProperties(info.Exists ? (ulong)info.Length : null, info.LastWriteTimeUtc));
        }

        public Task<IFolderRef?> GetParentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IFolderRef?>(new RemoteFolderRef(System.IO.Path.GetDirectoryName(_backingPath)!, Profile));
    }

    private sealed class RemoteFolderRef : IFolderRef
    {
        private readonly string _dir;
        public RemoteFolderRef(string dir, StorageProfile profile) { _dir = dir; Profile = profile; }
        public string Name => System.IO.Path.GetFileName(_dir);
        public Uri Path => new("https://example.invalid/folder/" + Guid.NewGuid().ToString("N"));
        public StorageItemId StorageId => StorageItemId.FromUri(Path);
        public string? TryGetLocalPath() => null;
        public StorageProfile Profile { get; }
        public StorageCapabilities Capabilities => new() { CreateChild = StorageCapability.Unsupported };
        public async IAsyncEnumerable<IStorageItemRef> GetItemsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var f in Directory.EnumerateFiles(_dir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new RemoteFileRef(f, Profile);
            }
            await Task.CompletedTask.ConfigureAwait(false);
        }
        public Task<IFileRef?> FindFileAsync(string name, CancellationToken cancellationToken = default)
        {
            string path = System.IO.Path.Combine(_dir, name);
            return Task.FromResult<IFileRef?>(File.Exists(path) ? new RemoteFileRef(path, Profile) : null);
        }
    }

    private sealed record ExportRecord(string TargetPath, double Exposure, RawDevelopExportOptions Options);

    private sealed class FakeRawDevelopEngine : IRawDevelopEngine
    {
        public List<(string Path, string? DataDirectory, bool UseGpu)> OpenCalls { get; } = new();
        public List<FakePhoto> AllPhotos { get; } = new();
        public FakePhoto? LastOpenedPhoto { get; private set; }
        public ConcurrentQueue<RawDevelopApplyResult> PendingApplyResults { get; } = new();
        public List<ExportRecord> ExportRecords { get; } = new();
        public int LastExportDelayMs { get; set; }
        public bool ForceNullBaseline { get; init; }

        public bool BlockNextOpenUntilCancel { get; set; }
        public ManualResetEventSlim OpenEntered { get; } = new(false);
        public bool LastOpenTokenCanBeCanceled { get; private set; }
        private bool _openCancelableBeforeRender;

        public void ArmOpenCancelableBeforeRender() => _openCancelableBeforeRender = true;

        public IRawDevelopEnginePhoto OpenPhoto(string engineLocalPath, string? dataDirectory, bool useGpu, CancellationToken cancellationToken = default)
        {
            OpenCalls.Add((engineLocalPath, dataDirectory, useGpu));
            LastOpenTokenCanBeCanceled = cancellationToken.CanBeCanceled;

            if (BlockNextOpenUntilCancel)
            {
                BlockNextOpenUntilCancel = false;
                OpenEntered.Set();
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < deadline)
                    Thread.Sleep(10);
                if (!cancellationToken.IsCancellationRequested)
                    throw new TimeoutException("OpenPhoto 未观察到令牌取消。");
                throw new RawDevelopEngineException(1, 0, "PV_STATUS_CANCELLED", "open cancelled");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var photo = new FakePhoto(this, Path.GetFileName(engineLocalPath)) { ForceNullBaseline = ForceNullBaseline };
            if (_openCancelableBeforeRender)
            {
                _openCancelableBeforeRender = false;
                photo.ArmCancelableSnapshotRender();
            }
            AllPhotos.Add(photo);
            LastOpenedPhoto = photo;
            return photo;
        }
    }

    private sealed class FakePhoto : IRawDevelopEnginePhoto
    {
        private readonly FakeRawDevelopEngine _engine;
        private readonly string _rawFileName;
        private readonly Dictionary<string, float> _params = new(StringComparer.Ordinal) { ["exposure"] = 0f, ["ai_denoise_amount"] = 0.5f, ["midtone_nonscalar"] = 1.0f };
        private List<XmpDevelopScalarEdit> _recipeEdits;
        private bool _usesAiDenoiseEnabled;
        private readonly List<Dictionary<string, float>> _undo = new();
        private readonly List<Dictionary<string, float>> _redo = new();
        private bool _held;
        private bool _rendererAlive = true;
        private bool _disposed;
        private int _activeCalls;
        private int _renderSeq;
        private int _cancelFlag;
        private int _cancelCount;
        private int _resetCount;
        private int _workStartedWithCancelFlagCount;
        private int _nativeCancelledExports;
        private bool _armSlowNextRender;
        private bool _cancelRenderArmed;
        private bool _cancelSnapshotRenderArmed;
        private bool _failNextSnapshotRender;
        private bool _blockNextExportUntilCancel;
        private bool _manualExportArmed;
        private ManualResetEventSlim? _dropBlockRelease;
        private ManualResetEventSlim? _setParameterBlockRelease;

        public FakePhoto(FakeRawDevelopEngine engine, string photoTag)
        {
            _engine = engine;
            PhotoTag = photoTag;
            _rawFileName = photoTag;
            byte[] basePacket = DefaultBasePacket();
            _recipeEdits = new List<XmpDevelopScalarEdit>(XmpDevelopScalarReader.ReadEdits(basePacket));
        }

        public bool ForceNullBaseline { get; init; }
        public string PhotoTag { get; }
        public int DisposeCount { get; private set; }
        public long DisposeOrder { get; private set; }
        public int ActiveCallsAtDispose { get; private set; }
        public int MaxConcurrentCalls { get; private set; }
        public int ApplyXmpCount { get; private set; }
        public bool LastLenient { get; private set; }
        public int RenderCount { get; private set; }
        public int DropRendererCount { get; private set; }
        public int LastDropThreadId { get; private set; }
        public bool RendererAlive => _rendererAlive;
        public float CurrentExposure => _params["exposure"];
        public int CancelCount => Volatile.Read(ref _cancelCount);
        public int ResetCount => Volatile.Read(ref _resetCount);
        public int WorkStartedWithCancelFlagCount => Volatile.Read(ref _workStartedWithCancelFlagCount);
        public int NativeCancelledExports => Volatile.Read(ref _nativeCancelledExports);

        public uint ImageWidth { get { EnsureNotDisposed(); return 6000; } }
        public uint ImageHeight { get { EnsureNotDisposed(); return 4000; } }
        public bool CanUndo { get { using var s = Enter(); return _undo.Count > 0; } }
        public bool CanRedo { get { using var s = Enter(); return _redo.Count > 0; } }
        public bool UsesAiDenoise { get { using var s = Enter(); return _usesAiDenoiseEnabled; } }

        public ManualResetEventSlim SlowRenderEntered { get; private set; } = new(false);
        public ManualResetEventSlim SlowRenderRelease { get; private set; } = new(false);
        public ManualResetEventSlim CancelRenderEntered { get; } = new(false);
        public ManualResetEventSlim CancelSnapshotRenderEntered { get; } = new(false);
        public ManualResetEventSlim DropStarted { get; private set; } = new(false);
        public ManualResetEventSlim DropRelease { get; private set; } = new(false);
        public ManualResetEventSlim SetParameterEntered { get; } = new(false);
        public ManualResetEventSlim SetParameterRelease { get; private set; } = new(false);
        public ManualResetEventSlim ExportBlockEntered { get; private set; } = new(false);
        public ManualResetEventSlim ExportManualEntered { get; } = new(false);
        public ManualResetEventSlim ManualExportRelease { get; } = new(false);

        public void ArmSlowNextRender()
        {
            SlowRenderEntered = new ManualResetEventSlim(false);
            SlowRenderRelease = new ManualResetEventSlim(false);
            _armSlowNextRender = true;
        }

        public void ArmCancelableRender() => _cancelRenderArmed = true;
        public void ArmCancelableSnapshotRender() => _cancelSnapshotRenderArmed = true;
        public void ArmFailNextSnapshotRender() => _failNextSnapshotRender = true;

        public void ArmBlockingFirstExport()
        {
            _blockNextExportUntilCancel = true;
            ExportBlockEntered = new ManualResetEventSlim(false);
        }

        public void ArmManualBlockingExport() => _manualExportArmed = true;

        public void ArmBlockingSetParameter()
        {
            _setParameterBlockRelease = new ManualResetEventSlim(false);
            SetParameterRelease = _setParameterBlockRelease;
        }

        public void ArmBlockingDrop()
        {
            _dropBlockRelease = new ManualResetEventSlim(false);
            DropRelease = _dropBlockRelease;
            DropStarted = new ManualResetEventSlim(false);
        }

        public void CancelOutstanding()
        {
            Interlocked.Increment(ref _cancelCount);
            Volatile.Write(ref _cancelFlag, 1);
        }

        public void ResetCancellation()
        {
            EnsureNotDisposed();
            Interlocked.Increment(ref _resetCount);
            Volatile.Write(ref _cancelFlag, 0);
        }

        public void Dispose()
        {
            if (_disposed) return;
            ActiveCallsAtDispose = Volatile.Read(ref _activeCalls);
            _disposed = true;
            DisposeCount = 1;
            DisposeOrder = NextDisposeOrder();
        }

        public RawDevelopApplyResult ApplyXmp(string packet, bool lenient)
        {
            using var scope = EnterWork();
            ApplyXmpCount++;
            LastLenient = lenient;
            _recipeEdits = new List<XmpDevelopScalarEdit>(XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes(packet)));
            _undo.Clear();
            _redo.Clear();
            _held = false;

            var result = _engine.PendingApplyResults.TryDequeue(out var queued)
                ? queued
                : new RawDevelopApplyResult(Array.Empty<string>(), Array.Empty<string>(), null);

            if (!string.IsNullOrEmpty(result.Substitute))
            {
                int idx = _recipeEdits.FindIndex(e => e.LocalName == "CameraProfile");
                if (idx >= 0) _recipeEdits[idx] = XmpDevelopScalarEdit.Crs("CameraProfile", result.Substitute);
                else _recipeEdits.Add(XmpDevelopScalarEdit.Crs("CameraProfile", result.Substitute));
            }
            if (result.Warnings.Count > 0 && !_recipeEdits.Any(e => e.LocalName == "Contrast2012"))
                _recipeEdits.Add(XmpDevelopScalarEdit.Crs("Contrast2012", "0"));

            SyncParamsFromEdits();
            return result;
        }

        public RawDevelopRecipeSnapshot GetRecipeSnapshot()
        {
            using var scope = EnterWork();
            byte[] basePacket = DefaultBasePacket();
            var applied = XmpDevelopEditor.ApplyEdits(basePacket, _recipeEdits);
            byte[] packet = applied.Succeeded && applied.Packet != null ? applied.Packet : basePacket;
            XmpDevelopBaseline? baseline = ForceNullBaseline
                ? null
                : (XmpDevelopScalarReader.TryReadBaseline(packet, _rawFileName, out var b) ? b : null);
            string recipeJson = JsonSerializer.Serialize(new
            {
                exposure = _params["exposure"],
                ai_denoise_amount = _params["ai_denoise_amount"],
                midtone = _params["midtone_nonscalar"],
            });
            return new RawDevelopRecipeSnapshot(packet, _recipeEdits.ToArray(), baseline, recipeJson);
        }

        public float GetParameter(string name)
        {
            using var scope = Enter();
            return _params.TryGetValue(name, out float v) ? v : 0f;
        }

        public void SetParameter(string name, float value, bool held)
        {
            using var scope = EnterWork();
            if (_setParameterBlockRelease != null)
            {
                SetParameterEntered.Set();
                _setParameterBlockRelease.Wait(TimeSpan.FromSeconds(10));
                _setParameterBlockRelease = null;
            }

            if (held)
            {
                if (!_held)
                {
                    _undo.Add(new Dictionary<string, float>(_params));
                    _redo.Clear();
                    _held = true;
                }
            }
            else
            {
                _undo.Add(new Dictionary<string, float>(_params));
                _redo.Clear();
                _held = false;
            }
            _params[name] = value;
            if (name == "ai_denoise_amount") _usesAiDenoiseEnabled = value > 0f;
            if (name == "exposure") SetEditValue("Exposure2012", value.ToString("0.00", CultureInfo.InvariantCulture));
        }

        public void ReleaseGesture()
        {
            using var scope = Enter();
            _held = false;
        }

        public bool Undo()
        {
            using var scope = EnterWork();
            _held = false;
            if (_undo.Count == 0) return false;
            _redo.Add(new Dictionary<string, float>(_params));
            var last = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            RestoreParams(last);
            return true;
        }

        public bool Redo()
        {
            using var scope = EnterWork();
            _held = false;
            if (_redo.Count == 0) return false;
            _undo.Add(new Dictionary<string, float>(_params));
            var next = _redo[^1];
            _redo.RemoveAt(_redo.Count - 1);
            RestoreParams(next);
            return true;
        }

        public RawDevelopFrame Render(RawDevelopView view, RawDevelopRenderOutputSpec spec)
        {
            using var scope = EnterWork();
            if (!_rendererAlive) _rendererAlive = true;
            RenderCount++;
            int seq = ++_renderSeq;
            float exposure = _params["exposure"];

            if (_armSlowNextRender)
            {
                _armSlowNextRender = false;
                SlowRenderEntered.Set();
                SlowRenderRelease.Wait(TimeSpan.FromSeconds(15));
            }
            if (_cancelRenderArmed)
            {
                _cancelRenderArmed = false;
                CancelRenderEntered.Set();
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref _cancelFlag) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
                if (Volatile.Read(ref _cancelFlag) != 0)
                    throw new RawDevelopEngineException(1, 0, "PV_STATUS_CANCELLED", "render cancelled");
                throw new TimeoutException("慢渲染未在超时内被 CancelOutstanding 取消。");
            }
            return MakeFrame(exposure, seq);
        }

        public int SnapshotRenderCount { get; private set; }

        public RawDevelopFrame RenderSnapshot(RawDevelopRecipeSnapshot snapshot, RawDevelopView view, RawDevelopRenderOutputSpec spec)
        {
            using var scope = EnterWork();
            SnapshotRenderCount++;
            if (_failNextSnapshotRender)
            {
                _failNextSnapshotRender = false;
                throw new InvalidOperationException("模拟 BeforeFrame RenderSnapshot 失败");
            }
            if (!_rendererAlive) _rendererAlive = true;
            if (_cancelSnapshotRenderArmed)
            {
                _cancelSnapshotRenderArmed = false;
                CancelSnapshotRenderEntered.Set();
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref _cancelFlag) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(5);
                if (Volatile.Read(ref _cancelFlag) != 0)
                    throw new RawDevelopEngineException(1, 0, "PV_STATUS_CANCELLED", "snapshot render cancelled");
                throw new TimeoutException("快照渲染未在超时内被取消。");
            }
            return MakeFrame((float)ReadSnapshotExposure(snapshot.RecipeJson), 999);
        }

        public RawDevelopExportResult Export(string target, RawDevelopExportOptions options)
        {
            var snapshot = GetRecipeSnapshot();
            return ExportSnapshot(snapshot, target, options);
        }

        public RawDevelopExportResult ExportSnapshot(RawDevelopRecipeSnapshot snapshot, string target, RawDevelopExportOptions options)
        {
            using var scope = EnterWork();
            double exposure = ReadSnapshotExposure(snapshot.RecipeJson);
            if (_blockNextExportUntilCancel)
            {
                _blockNextExportUntilCancel = false;
                File.WriteAllBytes(target, new byte[] { 0xFF, 0xD8 }); // 原生导出中途写出的半成品
                ExportBlockEntered.Set();
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (Volatile.Read(ref _cancelFlag) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(10);
                if (Volatile.Read(ref _cancelFlag) != 0)
                {
                    Thread.Sleep(150); // 模拟原生导出取消后的句柄/临时缓冲清理耗时
                    if (File.Exists(target)) File.Delete(target);
                    Interlocked.Increment(ref _nativeCancelledExports);
                    throw new RawDevelopEngineException(1, 0, "PV_STATUS_CANCELLED", "export cancelled");
                }
                if (File.Exists(target)) File.Delete(target);
                throw new TimeoutException("导出未在超时内被取消。");
            }
            lock (_engine.ExportRecords)
                _engine.ExportRecords.Add(new ExportRecord(target, exposure, options));
            if (_manualExportArmed)
            {
                _manualExportArmed = false;
                ExportManualEntered.Set();
                ManualExportRelease.Wait(TimeSpan.FromSeconds(15));
            }
            if (_engine.LastExportDelayMs > 0) Thread.Sleep(_engine.LastExportDelayMs);
            File.WriteAllBytes(target, Encoding.UTF8.GetBytes(snapshot.RecipeJson));
            return new RawDevelopExportResult(100, 100);
        }

        public void DropRenderer()
        {
            using var scope = Enter();
            LastDropThreadId = Environment.CurrentManagedThreadId;
            DropStarted.Set();
            _dropBlockRelease?.Wait(TimeSpan.FromSeconds(15));
            _dropBlockRelease = null;
            _rendererAlive = false;
            DropRendererCount++;
        }

        // ---- Fake 内部 ----

        private void SetEditValue(string localName, string value)
        {
            int idx = _recipeEdits.FindIndex(e => e.LocalName == localName);
            if (idx >= 0) _recipeEdits[idx] = XmpDevelopScalarEdit.Crs(localName, value);
            else _recipeEdits.Add(XmpDevelopScalarEdit.Crs(localName, value));
        }

        private void SyncParamsFromEdits()
        {
            var exp = _recipeEdits.FirstOrDefault(e => e.LocalName == "Exposure2012");
            _params["exposure"] = exp != null && float.TryParse(exp.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }

        private void RestoreParams(Dictionary<string, float> snapshot)
        {
            _params.Clear();
            foreach (var kv in snapshot) _params[kv.Key] = kv.Value;
            _usesAiDenoiseEnabled = _params.TryGetValue("ai_denoise_amount", out float ai) && ai > 0f;
            SetEditValue("Exposure2012", _params["exposure"].ToString("0.00", CultureInfo.InvariantCulture));
        }

        private static byte[] DefaultBasePacket() =>
            XmpDevelopBaselineBuilder.BuildPacket("Fake.ARW", null, new XmpDevelopBaseline("Adobe Color", "Adobe Color", 5400, 0));

        private static double ReadSnapshotExposure(string recipeJson)
        {
            using var doc = JsonDocument.Parse(recipeJson);
            return doc.RootElement.GetProperty("exposure").GetDouble();
        }

        private static RawDevelopFrame MakeFrame(float exposure, int seq)
        {
            byte[] pixels = new byte[8 * 8 * 4];
            BitConverter.GetBytes(exposure).CopyTo(pixels, 0);
            BitConverter.GetBytes(seq).CopyTo(pixels, 4);
            return new RawDevelopFrame(8, 8, 4, PvSampleFormat.U8, false, pixels);
        }

        private void EnsureNotDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(FakePhoto));
        }

        private CallScope EnterWork()
        {
            var scope = Enter();
            if (Volatile.Read(ref _cancelFlag) != 0)
                Interlocked.Increment(ref _workStartedWithCancelFlagCount);
            return scope;
        }

        private CallScope Enter()
        {
            EnsureNotDisposed();
            int active = Interlocked.Increment(ref _activeCalls);
            lock (this) MaxConcurrentCalls = Math.Max(MaxConcurrentCalls, active);
            return new CallScope(this);
        }

        private sealed class CallScope : IDisposable
        {
            private FakePhoto? _owner;
            public CallScope(FakePhoto owner) => _owner = owner;
            public void Dispose()
            {
                var o = Interlocked.Exchange(ref _owner, null);
                if (o != null) Interlocked.Decrement(ref o._activeCalls);
            }
        }
    }
}
