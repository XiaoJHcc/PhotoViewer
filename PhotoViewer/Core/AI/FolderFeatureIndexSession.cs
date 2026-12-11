using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 全文件夹批量特征索引的会话协调器（B2）：一轮提取的目录租赁、退后台取消与代际进度汇总。
/// 目录租赁在入口（UI 线程）建立并在收尾后归还；取消源链接会话生命周期、应用活跃代际与目录访问令牌，
/// 只有应用进入后台或宿主释放才终止，已入库部分保留、回前台不隐式续跑（SIM-03）。
/// 覆盖率统计单飞并按代际丢弃旧目录结果；进度按批次合并投递，迟到批次直接丢弃。
/// 界面层只绑定 <see cref="IsRunning"/> / <see cref="Completed"/> / <see cref="Total"/> /
/// <see cref="UnindexedCount"/> / <see cref="Error"/> 并触发命令，不持有编排状态。
/// </summary>
public sealed class FolderFeatureIndexSession : IDisposable
{
    private static readonly ILogger Log = AppLog.For<FolderFeatureIndexSession>();

    private readonly IStorageAccessSessionFactory _storageAccess;
    private readonly Func<IReadOnlyList<ImageFile>> _currentFiles;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly object _coverageGate = new();
    private readonly object _progressGate = new();

    private TaskCompletionSource<bool>? _coverageRun;
    private int _coverageVersion;
    private int _coverageCommitted;

    private IndexProgress? _pendingProgress;
    private int _pendingProgressBatch;
    private bool _progressPostScheduled;

    private int _batch;
    private bool _disposed;

    /// <param name="storageAccess">根存储访问会话工厂（目录租赁）。</param>
    /// <param name="currentFiles">当前目录快照读取器，只在 UI 线程调用。</param>
    public FolderFeatureIndexSession(
        IStorageAccessSessionFactory storageAccess,
        Func<IReadOnlyList<ImageFile>> currentFiles)
    {
        _storageAccess = storageAccess ?? throw new ArgumentNullException(nameof(storageAccess));
        _currentFiles = currentFiles ?? throw new ArgumentNullException(nameof(currentFiles));
    }

    /// <summary>是否正在批量提取。</summary>
    public bool IsRunning { get; private set; }

    /// <summary>已收尾的指纹组数（含失败组）。</summary>
    public int Completed { get; private set; }

    /// <summary>本轮总指纹组数；0 表示尚未统计完成（不定态）。</summary>
    public int Total { get; private set; }

    /// <summary>本轮失败/中断原因（已按语境格式化）；无错误为 null。</summary>
    public string? Error { get; private set; }

    /// <summary>最近一次已提交的未提取特征张数。</summary>
    public int UnindexedCount { get; private set; }

    /// <summary>状态或进度提交时触发（UI 线程）。</summary>
    public event Action? StateChanged;

    /// <summary>一轮提取收尾后触发（UI 线程），供界面按最新覆盖率重算展示。</summary>
    public event Action? RunCompleted;

    /// <summary>目录变化：使在途覆盖率统计失效，旧目录结果不得提交。</summary>
    public void InvalidateCoverage() => Interlocked.Increment(ref _coverageVersion);

    /// <summary>
    /// 请求未提取特征统计：单飞（在途一轮复用）。<paramref name="invalidate"/> 只用于目录变化与提取落库，
    /// 面板正常打开复用已提交或正在跑的一轮，不触发无谓重扫。
    /// </summary>
    public Task<bool> RefreshCoverageAsync(CancellationToken folderToken, bool invalidate = false)
    {
        if (_disposed) return Task.FromResult(false);
        if (invalidate) InvalidateCoverage();

        lock (_coverageGate)
        {
            if (_coverageRun != null) return _coverageRun.Task;
            if (_coverageCommitted == Volatile.Read(ref _coverageVersion)) return Task.FromResult(true);

            var run = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _coverageRun = run;
            _ = RunCoverageAsync(run, folderToken);
            return run.Task;
        }
    }

    private async Task RunCoverageAsync(TaskCompletionSource<bool> run, CancellationToken folderToken)
    {
        using var access = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, folderToken);
        var token = access.Token;
        try
        {
            while (!_disposed && !token.IsCancellationRequested)
            {
                var request = await UiDispatcher.InvokeAsync(() =>
                    (Version: Volatile.Read(ref _coverageVersion), Files: _currentFiles().ToArray()))
                    .ConfigureAwait(false);
                int count = await Task.Run(() => CountUnindexedAsync(request.Files, token), token)
                    .ConfigureAwait(false);
                bool committed = await UiDispatcher.InvokeAsync(() =>
                {
                    lock (_coverageGate)
                    {
                        if (!ReferenceEquals(_coverageRun, run)) return true;
                        if (_disposed || request.Version != Volatile.Read(ref _coverageVersion)) return false;
                        UnindexedCount = count;
                        _coverageCommitted = request.Version;
                        _coverageRun = null;
                    }

                    // 同一 UI 回合内先把状态交给绑定字段，再让等待方继续：
                    // 覆盖率提交不得滞后于 run 完成（界面在 await 返回后即读到最新计数）。
                    PublishStateOnUiThread();

                    run.TrySetResult(true);
                    return true;
                }).ConfigureAwait(false);
                if (committed) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[SimilarityPanel] 未提取统计失败");
        }
        finally
        {
            lock (_coverageGate)
            {
                run.TrySetResult(false);
                if (ReferenceEquals(_coverageRun, run)) _coverageRun = null;
            }
        }
    }

    /// <summary>
    /// 按指纹分组统计待提取张数：同次曝光的 RAW/HEIF/JPG 只计一张，三路齐备才算已提取。
    /// 纯后台执行（不触碰界面字段），取消按文件边界透传。
    /// </summary>
    private static async Task<int> CountUnindexedAsync(IReadOnlyList<ImageFile> files, CancellationToken ct)
    {
        var groups = await FolderFeatureIndexer.GroupByFingerprintAsync(files, ct).ConfigureAwait(false);

        int unindexed = 0;

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                // 无拍摄时间或加载异常的孤立文件也算"未提取"以保持按钮可见
                if (string.IsNullOrEmpty(group.Fingerprint))
                {
                    unindexed++;
                    continue;
                }

                // 三路齐备才算已提取:DINO CLS + patch + CV grid 任一缺失即需补齐。
                var missing = await FolderFeatureIndexer.EvaluateMissingPartsAsync(group.Fingerprint).ConfigureAwait(false);
                if (missing.AnyMissing) unindexed++;
            }
            catch (Exception ex)
            {
                Log.LogDebug($"[SimilarityPanel] EvaluateUnindexed skip {group.Representative.Name}: {ex.Message}");
                unindexed++;
            }
        }

        return unindexed;
    }

    /// <summary>
    /// 启动一轮批量特征提取（入口在 UI 线程）：入口快照 + 根存储租约；取消源链接应用活跃代际与会话生命周期。
    /// 应用在后台、已有在途一轮或无文件时直接拒绝。
    /// </summary>
    public bool TryStart(IReadOnlyList<ImageFile> files, IStorageItemRef? root, CancellationToken folderToken)
    {
        if (_disposed || IsRunning || files.Count == 0) return false;

        // 应用在后台时系统会立刻取消本轮:入口直接拒绝,不留"提取中"假状态。
        if (!BatchAnalysisContext.IsApplicationActive) return false;

        IStorageAccessSession? lease;
        try
        {
            // 租约在 UI 线程同步建立,必须早于换目录释放旧会话。
            lease = AcquireLease(root, files);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[SimilarityPanel] 存储访问租约建立失败");
            Error = $"{StatusMessages.FolderUnavailable}：{StatusMessages.ReasonFor(ex)}";
            PublishState();
            return false;
        }

        int batch = ++_batch;
        ResetPendingProgress();
        Completed = 0;
        Total = 0; // 分组总数尚未统计:先按不定态显示,由首个进度事件给出
        Error = null;
        IsRunning = true;
        PublishState();

        var snapshot = files.ToArray();
        _ = Task.Run(() => RunAsync(batch, snapshot, lease, folderToken));
        return true;
    }

    private async Task RunAsync(
        int batch,
        ImageFile[] snapshot,
        IStorageAccessSession? lease,
        CancellationToken folderToken)
    {
        try
        {
            var indexer = new FolderFeatureIndexer();
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetime.Token, BatchAnalysisContext.ApplicationToken, folderToken);
            var token = runCts.Token;

            void OnProgress(IndexProgress progress) => QueueProgress(batch, progress);
            indexer.ProgressChanged += OnProgress;

            string? error = null;
            try
            {
                // Attach 是平台权限准入(binder 调用),放后台;未附加成功的文件不进本轮。
                var attached = await Task.Run(() => AttachAll(lease, snapshot, token), token)
                    .ConfigureAwait(false);
                error = attached.Error;

                if (attached.Files.Count > 0)
                    await indexer.RunAsync(attached.Files, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 取消语境在下面按令牌来源判定短原因,不保留异常原文。
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[SimilarityPanel] 批量提取异常");
                error = StatusMessages.ReasonFor(ex);
            }
            finally
            {
                indexer.ProgressChanged -= OnProgress;
                error ??= token.IsCancellationRequested
                    ? folderToken.IsCancellationRequested ? StatusMessages.FolderUnavailable : CancelReason()
                    : indexer.LastError;
            }

            // 已入库特征先失效重扫覆盖度:等待最新计数提交之后才结束"提取中"。
            await RefreshCoverageAsync(folderToken, invalidate: true).ConfigureAwait(false);

            // 结束动作在同一次 UI 回合:后台不触碰界面字段与批次计数器。
            try
            {
                await UiDispatcher.InvokeAsync(() =>
                {
                    FlushProgress();
                    if (_disposed) return;

                    if (batch != _batch) return;

                    IsRunning = false;
                    Error = FormatIndexError(error);
                    PublishStateOnUiThread();
                    RunCompleted?.Invoke();
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[SimilarityPanel] 提取收尾失败");
            }
        }
        finally
        {
            // 根租约持到收尾之后:RunAsync、统计与 UI 投递任一步失败都在这里归还。
            lease?.Dispose();
        }
    }

    /// <summary>取消语境的短原因:系统后台限制与宿主释放都不是成功（SIM-03）。</summary>
    private string CancelReason()
        => _lifetime.IsCancellationRequested
            ? Strings.Similarity.ErrorInterruptedExit
            : Strings.Similarity.ErrorInterruptedBackground;

    /// <summary>本轮提取失败整句的动作前缀,由文案令牌本身派生,避免与译文各写一份。</summary>
    private static readonly string ExtractFailurePrefix = BuildExtractFailurePrefix();

    /// <summary>把本轮提取失败归并为可读整句；已有完整语境时不重复前缀。</summary>
    private static string? FormatIndexError(string? error)
    {
        if (string.IsNullOrEmpty(error)) return error;

        return error.StartsWith(ExtractFailurePrefix, StringComparison.Ordinal)
            || error.StartsWith(StatusMessages.FolderUnavailable, StringComparison.Ordinal)
            || error.StartsWith(Strings.Similarity.ErrorInterruptedExit, StringComparison.Ordinal)
            || error.StartsWith(Strings.Similarity.ErrorInterruptedBackground, StringComparison.Ordinal)
            ? error
            : Strings.Similarity.ErrorExtractFailed(error);
    }

    private static string BuildExtractFailurePrefix()
    {
        const char reasonMarker = '\u0000';
        string probe = Strings.Similarity.ErrorExtractFailed(reasonMarker.ToString());
        int end = probe.IndexOf(reasonMarker);
        return end > 0 ? probe[..end] : probe;
    }

    /// <summary>建立本轮根存储访问租约(根取当前文件夹,单图模式回退首张文件);只有平台不支持的会话类型按无租约处理。</summary>
    private IStorageAccessSession? AcquireLease(IStorageItemRef? root, IReadOnlyList<ImageFile> files)
    {
        root ??= files.Count > 0 ? files[0].File : null;
        if (root == null) return null;

        try
        {
            return _storageAccess.Create(root);
        }
        catch (StorageException ex) when (ex.Error == StorageError.Unsupported)
        {
            return null;
        }
    }

    /// <summary>为本轮文件建立访问准入:只返回附加成功的项,首个失败原因一并返回,不在整批上假装通过。</summary>
    private static (IReadOnlyList<ImageFile> Files, string? Error) AttachAll(
        IStorageAccessSession? lease, IReadOnlyList<ImageFile> files, CancellationToken token)
    {
        if (lease == null) return (files, null);

        string? error = null;
        var attached = new List<ImageFile>(files.Count);

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                lease.Attach(file.File);
                attached.Add(file);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[SimilarityPanel] Attach 失败 {FileName}", file.Name);
                error ??= StatusMessages.ReasonFor(ex);
            }
        }

        return (attached, error);
    }

    /// <summary>清空上一轮遗留的待投递进度(新批次从 0 开始)。</summary>
    private void ResetPendingProgress()
    {
        lock (_progressGate)
        {
            _pendingProgress = null;
            _progressPostScheduled = false;
        }
    }

    /// <summary>登记最新进度并合并投递:一轮里 UI 线程最多排一次落字段,迟到批次直接丢弃。</summary>
    private void QueueProgress(int batch, IndexProgress progress)
    {
        if (_disposed) return;

        lock (_progressGate)
        {
            if (_disposed || batch != Volatile.Read(ref _batch)) return;

            _pendingProgress = progress;
            _pendingProgressBatch = batch;
            if (_progressPostScheduled) return;
            _progressPostScheduled = true;
        }

        UiDispatcher.Post(FlushProgress);
    }

    /// <summary>把最新的待投递进度落到公开字段;不属于当前批次的迟到值丢弃。</summary>
    private void FlushProgress()
    {
        IndexProgress? pending;
        int pendingBatch;
        lock (_progressGate)
        {
            pending = _pendingProgress;
            pendingBatch = _pendingProgressBatch;
            _pendingProgress = null;
            _progressPostScheduled = false;
        }

        if (pending == null || _disposed || pendingBatch != _batch) return;

        Completed = pending.Value.Completed;
        Total = pending.Value.Total;
        PublishState();
    }

    /// <summary>已确定位于 UI 线程时直接提交状态（调度器回调内部使用）。</summary>
    private void PublishStateOnUiThread()
    {
        if (!_disposed) StateChanged?.Invoke();
    }

    /// <summary>状态提交统一在 UI 线程；当前已在该线程时直接触发，否则投递一次。</summary>
    private void PublishState()
    {
        if (_disposed) return;
        if (UiDispatcher.CheckAccess())
        {
            StateChanged?.Invoke();
            return;
        }

        UiDispatcher.Post(() =>
        {
            if (!_disposed) StateChanged?.Invoke();
        });
    }

    /// <summary>释放会话：取消在途统计与提取；在途任务自己收尾并归还租约，UI 线程不等任务结束。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();

        lock (_coverageGate)
        {
            _coverageRun?.TrySetResult(false);
            _coverageRun = null;
        }
        lock (_progressGate)
        {
            _pendingProgress = null;
            _progressPostScheduled = false;
        }
    }
}
