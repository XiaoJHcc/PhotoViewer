using System.Collections.Concurrent;
using System.Globalization;
using System.Reactive.Concurrency;
using System.Text;
using System.Text.Json;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.RawDevelop;
using PhotoViewer.Core.RawDevelopSession;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using PhotoViewer.ViewModels.Hosting;
using PhotoViewer.ViewModels.RawDevelop;

namespace CoreContractCheck;

internal static class RawDevelopViewModelChecks
{
    public static async Task RunAsync(Checks c, string root)
    {
        c.Section("RAW 调色独立窗口 ViewModel（B3）与宿主端口");
        string directory = Path.Combine(root, "raw-develop-vm");
        Directory.CreateDirectory(directory);
        var previousDispatcher = UiDispatcher.CurrentOrNull;
        var dispatcher = new QueueingUiDispatcher();
        UiDispatcher.Initialize(dispatcher);
        try
        {
            var presenterMethods = typeof(IRawDevelopWindowPresenter).GetMethods();
            c.True("IRawDevelopWindowPresenter 归属 Hosting 且只含 IFileRef 方法",
                typeof(IRawDevelopWindowPresenter).Namespace == "PhotoViewer.ViewModels.Hosting" &&
                presenterMethods.Length == 1 &&
                presenterMethods[0].Name == "ShowOrActivateWindow" &&
                presenterMethods[0].ReturnType == typeof(void) &&
                presenterMethods[0].GetParameters() is [{ ParameterType: var p }] && p == typeof(IFileRef));

            string rawPath = Path.Combine(directory, "VmPhoto.ARW");
            File.Copy("Fixtures/raw/A7C01489.ARW", rawPath);
            var engine = new VmFakeEngine();
            await using (var session = new RawDevelopSession(engine, useGpu: false))
            await using (var vm = new RawDevelopWindowViewModel(session))
            {
                int mainThreadId = Environment.CurrentManagedThreadId;
                var propertyEvents = new List<(string? Name, int ThreadId)>();
                vm.PropertyChanged += (_, args) =>
                {
                    lock (propertyEvents) propertyEvents.Add((args.PropertyName, Environment.CurrentManagedThreadId));
                };

                c.True("打开前投影为空态且不可编辑/导出",
                    vm.CurrentFile == null && vm.CurrentFileName == null && vm.Frame == null &&
                    !vm.CanEdit && !vm.CanExport && !vm.IsDirty);

                var fileRef = new LocalFileRef(rawPath);
                await vm.OpenAsync(fileRef).ConfigureAwait(false);
                await vm.WaitForIdle().ConfigureAwait(false);

                c.True("OpenAsync 薄转发后投影文件名与编辑能力",
                    ReferenceEquals(vm.CurrentFile, fileRef) && vm.CurrentFileName == "VmPhoto.ARW" &&
                    vm.CanEdit && vm.CanExport && !vm.IsReadOnlyPreview && vm.BeforeFrame != null);
                c.True("会话事件只经 UiDispatcher.Post 投递而不直接触发属性通知",
                    dispatcher.PostCount > 0 && propertyEvents.Count == 0,
                    $"posts={dispatcher.PostCount}, notifications={propertyEvents.Count}");
                c.True("FrameReady 在后台渲染线程触发并封送投递", dispatcher.MaxPostThreadId != mainThreadId,
                    $"maxPostThread={dispatcher.MaxPostThreadId}, mainThread={mainThreadId}");

                int drainThreadId = Environment.CurrentManagedThreadId;
                dispatcher.Drain();
                c.True("Drain 后在 UI 线程补齐 CurrentFileName/Frame 等属性通知",
                    propertyEvents.Count > 0 && propertyEvents.All(item => item.ThreadId == drainThreadId) &&
                    propertyEvents.Any(item => item.Name == nameof(vm.CurrentFileName)) &&
                    propertyEvents.Any(item => item.Name == nameof(vm.Frame)));

                lock (propertyEvents) propertyEvents.Clear();
                await Task.WhenAll(
                    vm.SetParameterAsync("exposure", 0.2f, held: false),
                    vm.SetParameterAsync("exposure", 0.4f, held: false),
                    vm.SetParameterAsync("exposure", 0.6f, held: false)).ConfigureAwait(false);
                int drainThreadForBurst = Environment.CurrentManagedThreadId;
                dispatcher.Drain();
                lock (propertyEvents)
                {
                    c.True("StateChanged 突发三次在单飞合并后只发布一次状态属性批次",
                        propertyEvents.Count(item => item.Name == nameof(vm.IsDirty)) == 1 &&
                        propertyEvents.Count(item => item.Name == nameof(vm.CanUndo)) == 1 &&
                        propertyEvents.All(item => item.ThreadId == drainThreadForBurst),
                        string.Join(",", propertyEvents.Select(item => item.Name)));
                }

                lock (propertyEvents) propertyEvents.Clear();
                session.RequestRender();
                await vm.WaitForIdle().ConfigureAwait(false);
                dispatcher.Drain();
                c.True("FrameReady 即时投递独立于 StateChanged 单飞合并发布 Frame",
                    propertyEvents.Count(item => item.Name == nameof(vm.Frame)) >= 1);

                while (await vm.Undo().ConfigureAwait(false)) { }
                await vm.WaitForIdle().ConfigureAwait(false);
                dispatcher.Drain();
                lock (propertyEvents) propertyEvents.Clear();
                await vm.SetParameterAsync("exposure", 1.5f, held: true).ConfigureAwait(false);
                c.True("SetParameterAsync 投影 IsDirty/CanUndo", vm.IsDirty && vm.CanUndo && !vm.CanRedo);
                dispatcher.Drain();
                c.True("编辑状态通知经调度器发布", propertyEvents.Any(item => item.Name == nameof(vm.IsDirty)));

                c.True("Undo 薄转发", await vm.Undo().ConfigureAwait(false) && !vm.IsDirty && vm.CanRedo);
                c.True("Redo 薄转发", await vm.Redo().ConfigureAwait(false) && vm.IsDirty && vm.CanUndo);

                engine.LastPhoto!.Held = true;
                await vm.Release().ConfigureAwait(false);
                c.True("Release 薄转发结束手势", !engine.LastPhoto.Held);

                string exportPath = Path.Combine(directory, "vm-export.jpg");
                var exportResult = await vm.EnqueueExport(exportPath, new RawDevelopExportOptions()).ConfigureAwait(false);
                c.True("EnqueueExport 薄转发并产出文件", exportResult == new RawDevelopExportResult(2, 2) &&
                    File.Exists(exportPath) && engine.LastPhoto.ExportCount == 1);

                await vm.SetParameterAsync("ai_denoise_amount", 0.5f).ConfigureAwait(false);
                c.True("AI 降噪非零投影 CanExport=false", !vm.CanExport);
                await vm.SetParameterAsync("ai_denoise_amount", 0f).ConfigureAwait(false);
                c.True("AI 降噪归零恢复 CanExport=true", vm.CanExport);

                await vm.Save().ConfigureAwait(false);
                string sidecarPath = Path.Combine(directory, "VmPhoto.xmp");
                c.True("Save 薄转发写回 sidecar 并清理脏标记", File.Exists(sidecarPath) && vm.HasSidecar && !vm.IsDirty);

                dispatcher.Drain();
                dispatcher.ThrowOnNextPost = true;
                int postsBeforeThrow = dispatcher.PostCount;
                InvokeSessionEvent(session, "RaiseStateChanged");
                c.True("StateChanged 的 Post 同步抛错时不留下已投递假象", dispatcher.ThrowOnNextPost == false &&
                    dispatcher.PostCount == postsBeforeThrow);
                InvokeSessionEvent(session, "RaiseStateChanged");
                c.True("Post 同步抛错复位 _statePostPending 后续状态变化可重试投递", dispatcher.PostCount == postsBeforeThrow + 1);
                dispatcher.Drain();

                string failedSwitchRaw = Path.Combine(directory, "VmSwitchFail.ARW");
                File.Copy("Fixtures/raw/A7C01489.ARW", failedSwitchRaw);
                c.True("切图失败用例前置已有非空 Frame", vm.Frame != null);
                lock (propertyEvents) propertyEvents.Clear();
                engine.ThrowNextRender = true;
                await vm.OpenAsync(new LocalFileRef(failedSwitchRaw)).ConfigureAwait(false);
                await vm.WaitForIdle().ConfigureAwait(false);
                dispatcher.Drain();
                lock (propertyEvents)
                {
                    c.True("切图首帧渲染失败未发 FrameReady 时 StateChanged 仍通知清空旧 Frame",
                        vm.Frame == null && propertyEvents.Any(item => item.Name == nameof(vm.Frame)));
                }

                // 独立会话验证 D4 只读投影、Unlock 转发与释放退订
                string readOnlyRaw = Path.Combine(directory, "VmReadOnly.ARW");
                File.Copy("Fixtures/raw/A7C01489.ARW", readOnlyRaw);
                File.WriteAllBytes(Path.Combine(directory, "VmReadOnly.xmp"),
                    XmpDevelopBaselineBuilder.BuildPacket("VmReadOnly.ARW", null,
                        new XmpDevelopBaseline("Adobe Color", "Adobe Color", 5400, 0)));

                var readOnlyEngine = new VmFakeEngine();
                readOnlyEngine.PendingApplyResults.Enqueue(
                    new RawDevelopApplyResult(Array.Empty<string>(), new[] { "unsupported mask" }, null));
                var readOnlySession = new RawDevelopSession(readOnlyEngine, useGpu: false);
                var readOnlyVm = new RawDevelopWindowViewModel(readOnlySession);
                await readOnlyVm.OpenAsync(new LocalFileRef(readOnlyRaw)).ConfigureAwait(false);
                c.True("D4 告警投影 IsReadOnlyPreview=true 且 CanEdit=false",
                    readOnlyVm.IsReadOnlyPreview && !readOnlyVm.CanEdit && readOnlyVm.CanUnlockForEditing && readOnlyVm.CanExport);
                readOnlyVm.Unlock();
                c.True("Unlock 薄转发解除只读预览", !readOnlyVm.IsReadOnlyPreview && readOnlyVm.CanEdit);

                dispatcher.Drain();
                int pendingBeforeDispose = dispatcher.PostCount;
                await readOnlySession.SetParameterAsync("exposure", 2.5f).ConfigureAwait(false);
                c.True("释放前事件继续经 Post 排队", dispatcher.PostCount > pendingBeforeDispose);

                var firstPhoto = readOnlyEngine.LastPhoto!;
                await readOnlyVm.DisposeAsync().ConfigureAwait(false);
                c.True("DisposeAsync 释放底层会话与引擎 photo", firstPhoto.DisposeCount == 1);

                int queuedBeforePostDisposeEvents = dispatcher.PendingCount;
                InvokeSessionEvent(readOnlySession, "RaiseStateChanged");
                InvokeSessionEvent(readOnlySession, "RaiseFrameReady",
                    new RawDevelopFrame(2, 2, 1, PvSampleFormat.U8, false, new byte[4]));
                c.True("DisposeAsync 退订会话事件不再投递新通知", dispatcher.PendingCount == queuedBeforePostDisposeEvents);

                var eventsBeforeDrain = 0;
                readOnlyVm.PropertyChanged += (_, _) => eventsBeforeDrain++;
                dispatcher.Drain();
                c.True("DisposeAsync 后存量已投递回调不再发属性通知", eventsBeforeDrain == 0);
            }

            c.True("外层会话随 VM 释放完成", engine.Photos.All(photo => photo.DisposeCount == 1));

            string concurrentRaw = Path.Combine(directory, "ConcurrentDispose.ARW");
            File.Copy("Fixtures/raw/A7C01489.ARW", concurrentRaw);
            var concurrentEngine = new VmFakeEngine();
            var concurrentSession = new RawDevelopSession(concurrentEngine, useGpu: false);
            var concurrentVm = new RawDevelopWindowViewModel(concurrentSession);
            await concurrentVm.OpenAsync(new LocalFileRef(concurrentRaw)).ConfigureAwait(false);
            await concurrentVm.WaitForIdle().ConfigureAwait(false);
            dispatcher.Drain();

            int concurrentNotifications = 0;
            concurrentVm.PropertyChanged += (_, _) => Interlocked.Increment(ref concurrentNotifications);
            await concurrentSession.SetParameterAsync("exposure", 0.9f).ConfigureAwait(false);

            var disposeTasks = Enumerable.Range(0, 4)
                .Select(_ => Task.Run(async () => await concurrentVm.DisposeAsync()))
                .ToArray();
            await Task.WhenAll(disposeTasks).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            dispatcher.Drain();
            c.True("并发 DisposeAsync 全部等待释放完成且只释放一次引擎 photo",
                disposeTasks.All(task => task.IsCompletedSuccessfully) && concurrentEngine.LastPhoto!.DisposeCount == 1 &&
                concurrentNotifications == 0);
            await c.ThrowsAssignableAsync<ObjectDisposedException>("释放完成后会话拒绝新打开", async () =>
            {
                try { await concurrentSession.OpenAsync(new LocalFileRef(concurrentRaw)).ConfigureAwait(false); }
                catch (ObjectDisposedException) { throw; }
            }).ConfigureAwait(false);

            await VerifyDisposeFailureRetryAndBusinessGuardAsync(c, directory);
        }
        finally
        {
            if (previousDispatcher != null) UiDispatcher.Initialize(previousDispatcher);
        }
    }

    private static async Task VerifyDisposeFailureRetryAndBusinessGuardAsync(Checks c, string directory)
    {
        string rawPath = Path.Combine(directory, "DisposeRetry.ARW");
        File.Copy("Fixtures/raw/A7C01489.ARW", rawPath);

        var engine = new VmFakeEngine();
        var session = new RawDevelopSession(engine, useGpu: false);
        var vm = new RawDevelopWindowViewModel(session);
        await vm.OpenAsync(new LocalFileRef(rawPath)).ConfigureAwait(false);
        await vm.WaitForIdle().ConfigureAwait(false);

        var photo = engine.LastPhoto!;
        photo.BlockNextDispose = true;
        var firstDispose = Task.Run(async () => await vm.DisposeAsync());
        c.True("首趟释放进入引擎 photo.Dispose", photo.DisposeEntered.Wait(TimeSpan.FromSeconds(5)));

        var secondDispose = Task.Run(async () => await vm.DisposeAsync());
        await Task.Delay(80).ConfigureAwait(false);
        c.True("首趟释放未完成时并发第二路 DisposeAsync 在闸门后等待", !secondDispose.IsCompleted);

        var businessCalls = new (string Name, Func<Task> Call)[]
        {
            ("OpenAsync", () => vm.OpenAsync(new LocalFileRef(rawPath))),
            ("SetParameterAsync", () => vm.SetParameterAsync("exposure", 1f)),
            ("Undo", async () => { await vm.Undo(); }),
            ("Redo", async () => { await vm.Redo(); }),
            ("Release", () => vm.Release()),
            ("Save", () => vm.Save()),
            ("Unlock", () => { vm.Unlock(); return Task.CompletedTask; }),
            ("EnqueueExport", async () => { await vm.EnqueueExport(Path.Combine(directory, "blocked.jpg"), new RawDevelopExportOptions()); }),
            ("WaitForIdle", () => vm.WaitForIdle()),
        };
        foreach (var (name, call) in businessCalls)
        {
            bool blockedByVm = false;
            try { await call().ConfigureAwait(false); }
            catch (ObjectDisposedException ex) when (ex.ObjectName == nameof(RawDevelopWindowViewModel)) { blockedByVm = true; }
            catch (ObjectDisposedException) { }
            c.True($"disposeStarted 阶段阻止业务调用 {name}", blockedByVm);
        }

        photo.DisposeRelease.Set();
        await Task.WhenAll(firstDispose, secondDispose).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        c.True("首趟成功后并发后续 DisposeAsync 均正常完成", GetVmDisposed(vm));

        string retryRaw = Path.Combine(directory, "DisposeRetryFail.ARW");
        File.Copy("Fixtures/raw/A7C01489.ARW", retryRaw);
        var retryEngine = new VmFakeEngine();
        var retrySession = new RawDevelopSession(retryEngine, useGpu: false);
        var retryVm = new RawDevelopWindowViewModel(retrySession);
        await retryVm.OpenAsync(new LocalFileRef(retryRaw)).ConfigureAwait(false);
        await retryVm.WaitForIdle().ConfigureAwait(false);

        var retryPhoto = retryEngine.LastPhoto!;
        retryPhoto.ThrowOnNextDispose = true;
        bool failedCallThrew = false;
        try { await retryVm.DisposeAsync().ConfigureAwait(false); }
        catch (InvalidOperationException) { failedCallThrew = true; }
        c.True("底层 session.DisposeAsync 抛错时本次 DisposeAsync 上抛失败而非返回成功",
            failedCallThrew && retryPhoto.DisposeAttempts == 1);
        c.True("释放失败未提前置 _disposed 成功标记", !GetVmDisposed(retryVm));
        bool stillBlockedAfterFailure = false;
        try { await retryVm.SetParameterAsync("exposure", 0.5f).ConfigureAwait(false); }
        catch (ObjectDisposedException ex) when (ex.ObjectName == nameof(RawDevelopWindowViewModel)) { stillBlockedAfterFailure = true; }
        c.True("释放失败后 disposeStarted 仍阻止业务调用", stillBlockedAfterFailure);

        bool retryThrew = false;
        try { await retryVm.DisposeAsync().ConfigureAwait(false); }
        catch (InvalidOperationException) { retryThrew = true; }
        c.True("失败后再次调用 DisposeAsync 重新调用会话释放且不伪报成功",
            retryThrew && !GetVmDisposed(retryVm));
        await vm.DisposeAsync().ConfigureAwait(false);
        c.True("成功后重复 DisposeAsync 幂等返回", GetVmDisposed(vm));

        static bool GetVmDisposed(RawDevelopWindowViewModel target)
            => (bool)typeof(RawDevelopWindowViewModel)
                .GetField("_disposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(target)!;
    }

    private static void InvokeSessionEvent(RawDevelopSession session, string name, params object[] args)
        => typeof(RawDevelopSession)
            .GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(session, args);

    private sealed class QueueingUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private int _postCount;
        private int _maxPostThreadId;

        public int PostCount => Volatile.Read(ref _postCount);
        public int MaxPostThreadId => Volatile.Read(ref _maxPostThreadId);
        public int PendingCount => _queue.Count;
        public bool ThrowOnNextPost;
        public bool CheckAccess() => true;
        public IScheduler MainThreadScheduler => ImmediateScheduler.Instance;

        public void Post(Action action, UiPriority priority = UiPriority.Normal)
        {
            if (ThrowOnNextPost)
            {
                ThrowOnNextPost = false;
                throw new InvalidOperationException("simulated Post failure");
            }

            int threadId = Environment.CurrentManagedThreadId;
            Volatile.Write(ref _maxPostThreadId, Math.Max(MaxPostThreadId, threadId));
            Interlocked.Increment(ref _postCount);
            _queue.Enqueue(action);
        }

        public Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> action, UiPriority priority = UiPriority.Normal)
            => Task.FromResult(action());

        public void Drain()
        {
            while (_queue.TryDequeue(out var action)) action();
        }
    }

    private sealed class VmFakeEngine : IRawDevelopEngine
    {
        public List<VmFakePhoto> Photos { get; } = new();
        public VmFakePhoto? LastPhoto { get; private set; }
        public bool ThrowNextRender;
        public ConcurrentQueue<RawDevelopApplyResult> PendingApplyResults { get; } = new();

        public IRawDevelopEnginePhoto OpenPhoto(string engineLocalPath, string? dataDirectory, bool useGpu, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var photo = new VmFakePhoto(this, Path.GetFileName(engineLocalPath));
            Photos.Add(photo);
            LastPhoto = photo;
            return photo;
        }
    }

    private sealed class VmFakePhoto : IRawDevelopEnginePhoto
    {
        private readonly VmFakeEngine _engine;
        private readonly string _rawFileName;
        private readonly Dictionary<string, float> _parameters = new(StringComparer.Ordinal)
        {
            ["exposure"] = 0f,
            ["ai_denoise_amount"] = 0f,
        };
        private readonly List<Dictionary<string, float>> _undo = new();
        private readonly List<Dictionary<string, float>> _redo = new();
        private bool _disposed;
        private int _renderSequence;

        public VmFakePhoto(VmFakeEngine engine, string rawFileName)
        {
            _engine = engine;
            _rawFileName = rawFileName;
        }

        public bool Held { get; set; }
        public bool BlockNextDispose { get; set; }
        public bool ThrowOnNextDispose { get; set; }
        public ManualResetEventSlim DisposeEntered { get; } = new(false);
        public ManualResetEventSlim DisposeRelease { get; } = new(false);
        public int DisposeAttempts { get; private set; }
        public int DisposeCount { get; private set; }
        public int ExportCount { get; private set; }
        public uint ImageWidth => 6000;
        public uint ImageHeight => 4000;
        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;
        public bool UsesAiDenoise => _parameters["ai_denoise_amount"] > 0f;

        public void CancelOutstanding()
        {
        }

        public void ResetCancellation()
        {
        }

        public void Dispose()
        {
            if (_disposed) return;
            DisposeAttempts++;
            if (BlockNextDispose)
            {
                DisposeEntered.Set();
                DisposeRelease.Wait(TimeSpan.FromSeconds(15));
            }
            if (ThrowOnNextDispose)
            {
                ThrowOnNextDispose = false;
                throw new InvalidOperationException("simulated photo dispose failure");
            }
            _disposed = true;
            DisposeCount = 1;
        }

        public RawDevelopApplyResult ApplyXmp(string packet, bool lenient)
        {
            var edit = XmpDevelopScalarReader.ReadEdits(Encoding.UTF8.GetBytes(packet))
                .FirstOrDefault(item => item.LocalName == "Exposure2012");
            if (edit != null && float.TryParse(edit.Value, CultureInfo.InvariantCulture, out float exposure))
                _parameters["exposure"] = exposure;
            _undo.Clear();
            _redo.Clear();
            return _engine.PendingApplyResults.TryDequeue(out var queued)
                ? queued
                : new RawDevelopApplyResult(Array.Empty<string>(), Array.Empty<string>(), null);
        }

        public RawDevelopRecipeSnapshot GetRecipeSnapshot()
        {
            EnsureAlive();
            var baseline = new XmpDevelopBaseline("Adobe Color", "Adobe Color", 5400, 0);
            var edits = new[] { XmpDevelopScalarEdit.Crs("Exposure2012",
                _parameters["exposure"].ToString("0.00", CultureInfo.InvariantCulture)) };
            return new RawDevelopRecipeSnapshot(Array.Empty<byte>(), edits, baseline, JsonSerializer.Serialize(_parameters));
        }

        public float GetParameter(string name)
            => _parameters.TryGetValue(name, out float value) ? value : throw new KeyNotFoundException(name);

        public void SetParameter(string name, float value, bool held)
        {
            EnsureAlive();
            if (!held || !Held)
            {
                _undo.Add(new Dictionary<string, float>(_parameters));
                _redo.Clear();
            }
            Held = held;
            _parameters[name] = value;
        }

        public void ReleaseGesture() => Held = false;

        public bool Undo()
        {
            EnsureAlive();
            if (_undo.Count == 0) return false;
            _redo.Add(new Dictionary<string, float>(_parameters));
            Restore(_undo[^1]);
            _undo.RemoveAt(_undo.Count - 1);
            return true;
        }

        public bool Redo()
        {
            EnsureAlive();
            if (_redo.Count == 0) return false;
            _undo.Add(new Dictionary<string, float>(_parameters));
            Restore(_redo[^1]);
            _redo.RemoveAt(_redo.Count - 1);
            return true;
        }

        public RawDevelopFrame Render(RawDevelopView view, RawDevelopRenderOutputSpec spec)
        {
            EnsureAlive();
            if (_engine.ThrowNextRender)
            {
                _engine.ThrowNextRender = false;
                throw new InvalidOperationException("simulated render failure");
            }
            return MakeFrame(_parameters["exposure"], ++_renderSequence);
        }

        public RawDevelopFrame RenderSnapshot(RawDevelopRecipeSnapshot snapshot, RawDevelopView view, RawDevelopRenderOutputSpec spec)
        {
            EnsureAlive();
            using var document = JsonDocument.Parse(snapshot.RecipeJson);
            float exposure = (float)document.RootElement.GetProperty("exposure").GetDouble();
            return MakeFrame(exposure, 0);
        }

        public RawDevelopExportResult Export(string target, RawDevelopExportOptions options)
            => ExportSnapshot(GetRecipeSnapshot(), target, options);

        public RawDevelopExportResult ExportSnapshot(RawDevelopRecipeSnapshot snapshot, string target, RawDevelopExportOptions options)
        {
            EnsureAlive();
            ExportCount++;
            File.WriteAllBytes(target, Encoding.UTF8.GetBytes(snapshot.RecipeJson));
            return new RawDevelopExportResult(2, 2);
        }

        public void DropRenderer() { }

        private void Restore(Dictionary<string, float> snapshot)
        {
            _parameters.Clear();
            foreach (var pair in snapshot) _parameters[pair.Key] = pair.Value;
        }

        private static RawDevelopFrame MakeFrame(float exposure, int sequence)
        {
            byte[] pixels = new byte[16];
            BitConverter.GetBytes(exposure).CopyTo(pixels, 0);
            BitConverter.GetBytes(sequence).CopyTo(pixels, 4);
            return new RawDevelopFrame(2, 2, 4, PvSampleFormat.U8, false, pixels);
        }

        private void EnsureAlive()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VmFakePhoto));
        }
    }
}
