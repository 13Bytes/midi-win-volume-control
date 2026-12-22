namespace MidiControl.Core.Mapping;

/// <summary>
/// Runs posted work items one at a time, in order, on a dedicated background thread.
/// Exceptions thrown by a work item are logged and never stop the worker.
/// </summary>
internal sealed class SerialWorker : IDisposable
{
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly Queue<Action> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TaskCompletionSource> _idleWaiters = [];
    private readonly Thread _thread;
    private int _outstanding;
    private bool _disposed;

    public SerialWorker(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    public bool IsWorkerThread => Thread.CurrentThread == _thread;

    /// <summary>Queues a work item. Returns false (and drops it) after <see cref="Dispose"/>.</summary>
    public bool Post(Action work)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _queue.Enqueue(work);
            _outstanding++;
        }

        _signal.Release();
        return true;
    }

    /// <summary>
    /// Completes once every posted item has run, including items posted while draining
    /// (e.g. by event handlers triggered from inside a work item). Also completes on dispose.
    /// </summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
        {
            if (_outstanding == 0 || _disposed)
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _idleWaiters.Add(tcs);
            return tcs.Task;
        }
    }

    private void Run()
    {
        var token = _cts.Token;
        while (true)
        {
            try
            {
                _signal.Wait(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Action? work;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (!_queue.TryDequeue(out work))
                {
                    continue;
                }
            }

            try
            {
                work();
            }
            catch (Exception ex)
            {
                AppLog.Error("Mapping worker: unhandled error in work item", ex);
            }

            TaskCompletionSource[]? idle = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _outstanding--;
                if (_outstanding == 0 && _idleWaiters.Count > 0)
                {
                    idle = [.. _idleWaiters];
                    _idleWaiters.Clear();
                }
            }

            if (idle is not null)
            {
                foreach (var tcs in idle)
                {
                    tcs.TrySetResult();
                }
            }
        }
    }

    public void Dispose()
    {
        TaskCompletionSource[] waiters;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _queue.Clear();
            _outstanding = 0;
            waiters = [.. _idleWaiters];
            _idleWaiters.Clear();
        }

        _cts.Cancel();

        var stopped = true;
        if (!IsWorkerThread)
        {
            // Bounded wait: the worker may be stuck inside a slow audio call; never hang the caller.
            stopped = _thread.Join(JoinTimeout);
            if (!stopped)
            {
                AppLog.Warn("Mapping worker did not stop within the timeout; abandoning it.");
            }
        }

        foreach (var tcs in waiters)
        {
            tcs.TrySetResult();
        }

        if (stopped && !IsWorkerThread)
        {
            _cts.Dispose();
            _signal.Dispose();
        }
    }
}
