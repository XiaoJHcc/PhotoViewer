using PhotoViewer.Core.Storage;

namespace PhotoViewer.ViewModels.Hosting;

public enum OpenRequestSource
{
    Picker,
    CommandLine,
    SystemOpen,
    Share,
    DragDrop,
    Automation,
}

public sealed record OpenRequest(IReadOnlyList<IStorageItemRef> Items, OpenRequestSource Source)
{
    public TaskCompletionSource? Completion { get; init; }

    public bool HasSameTargets(OpenRequest other)
    {
        if (Items.Count != other.Items.Count) return false;
        for (var index = 0; index < Items.Count; index++)
        {
            if (Items[index].StorageId != other.Items[index].StorageId) return false;
            if ((Items[index] is IFolderRef) != (other.Items[index] is IFolderRef)) return false;
        }
        return true;
    }
}

public sealed class OpenRequestChannel
{
    private readonly object _syncRoot = new();
    private readonly Queue<OpenRequest> _pending = new();
    private readonly SemaphoreSlim _available = new(0);
    private bool _completed;
    private Task? _activeConsumer;
    private CancellationToken _activeConsumerToken;

    /// <summary>创建请求通道。</summary>
    /// <param name="completeOnCoordinatorDispose">
    /// 工作区协调器释放时是否完成并关闭通道：桌面端随主窗释放关闭；
    /// Android 同进程销毁重进时通道保持开放，由下一轮工作区的消费者接管已排队请求。
    /// </param>
    public OpenRequestChannel(bool completeOnCoordinatorDispose = true)
    {
        CompleteOnCoordinatorDispose = completeOnCoordinatorDispose;
    }

    /// <summary>工作区协调器释放时是否关闭通道（关闭后拒绝新请求）。</summary>
    public bool CompleteOnCoordinatorDispose { get; }

    public bool Publish(OpenRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items.Count == 0) return false;
        TaskCompletionSource? canceledCompletion = null;
        bool accepted = false;
        lock (_syncRoot)
        {
            if (_completed)
            {
                canceledCompletion = request.Completion;
            }
            else if (request.Completion is null
                && _pending.Any(item => item.Completion is null && request.HasSameTargets(item)))
            {
                return false;
            }
            else
            {
                _pending.Enqueue(request);
                accepted = true;
            }
        }
        if (!accepted)
        {
            canceledCompletion?.TrySetCanceled();
            return false;
        }
        _available.Release();
        return true;
    }

    public async Task RunAsync(
        Func<OpenRequest, CancellationToken, Task> handler,
        Action<OpenRequest, Exception> onError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(onError);

        var lifetime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            Task previous;
            lock (_syncRoot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_activeConsumer is null)
                {
                    _activeConsumer = lifetime.Task;
                    _activeConsumerToken = cancellationToken;
                    break;
                }

                if (CompleteOnCoordinatorDispose || !_activeConsumerToken.IsCancellationRequested)
                    throw new InvalidOperationException("打开请求只允许一个消费者");
                previous = _activeConsumer;
            }

            // 只等待真正持有队列的消费者。等待者自身被取消时不能替换交接信号。
            await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            while (true)
            {
                await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
                OpenRequest request;
                lock (_syncRoot)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        // 消费者卸任而非通道完成：尚未取出的请求留在队列交给下一轮消费者，并归还已取的信号量许可。
                        if (!_completed && _pending.Count > 0) _available.Release();
                        throw new OperationCanceledException(cancellationToken);
                    }

                    if (_pending.Count == 0)
                    {
                        if (_completed) return;
                        continue;
                    }
                    request = _pending.Dequeue();
                }

                try
                {
                    await handler(request, cancellationToken).ConfigureAwait(false);
                    request.Completion?.TrySetResult();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    request.Completion?.TrySetCanceled(cancellationToken);
                    throw;
                }
                catch (Exception exception)
                {
                    request.Completion?.TrySetException(exception);
                    onError(request, exception);
                }
            }
        }
        finally
        {
            List<TaskCompletionSource>? canceled = null;
            lock (_syncRoot)
            {
                _activeConsumerToken = default;
                _activeConsumer = null;
                // 仅通道完成才取消排队请求的完成句柄；消费者卸任时队列原样留给下一轮消费者。
                if (_completed)
                {
                    foreach (var pending in _pending)
                    {
                        if (pending.Completion is not null)
                            (canceled ??= []).Add(pending.Completion);
                    }
                }
            }
            if (canceled is not null)
            {
                foreach (var completion in canceled) completion.TrySetCanceled();
            }
            lifetime.TrySetResult();
        }
    }

    public void Complete()
    {
        List<TaskCompletionSource>? canceled = null;
        lock (_syncRoot)
        {
            _completed = true;
            if (_activeConsumer is null)
            {
                foreach (var pending in _pending)
                {
                    if (pending.Completion is not null)
                        (canceled ??= []).Add(pending.Completion);
                }
            }
        }
        if (canceled is not null)
        {
            foreach (var completion in canceled) completion.TrySetCanceled();
        }
        _available.Release();
    }
}
