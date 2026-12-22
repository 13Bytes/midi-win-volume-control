using MidiControl.Audio.Interop;
using MidiControl.Core;

namespace MidiControl.Audio;

/// <summary>
/// A dedicated MTA thread that runs queued work items in order. All Core Audio COM objects of
/// <see cref="AudioService"/> are created, used and released on this thread only.
/// </summary>
internal sealed class AudioWorker : IDisposable
{
    private const int StopTimeoutMs = 5000;

    private readonly object _gate = new();
    private readonly Queue<Action> _queue = new();
    private readonly Thread _thread;
    private readonly Action _onStopping;
    private readonly CancellationTokenSource _stopping = new();
    private bool _stopRequested;

    /// <param name="onStopping">Runs on the worker thread as the very last thing (release COM objects).</param>
    public AudioWorker(string name, Action onStopping)
    {
        _onStopping = onStopping;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public bool IsCurrentThread => Thread.CurrentThread == _thread;

    /// <summary>Queues an action. Returns false if the worker is stopping.</summary>
    public bool Post(Action action)
    {
        lock (_gate)
        {
            if (_stopRequested)
            {
                return false;
            }

            _queue.Enqueue(action);
            Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>
    /// Runs <paramref name="func"/> on the worker and waits for the result. Runs inline when already on the worker
    /// (so our own event handlers can call getters). Returns <paramref name="fallback"/> if it throws, times out, or
    /// the worker stops.
    /// </summary>
    public T Invoke<T>(Func<T> func, T fallback, int timeoutMs)
    {
        if (IsCurrentThread)
        {
            return RunSafely(func, fallback);
        }

        var result = fallback;
        var done = new ManualResetEventSlim(); // not disposed: the item may still run after a timeout
        if (!Post(() =>
            {
                try
                {
                    result = RunSafely(func, fallback);
                }
                finally
                {
                    done.Set();
                }
            }))
        {
            return fallback;
        }

        try
        {
            if (!done.Wait(timeoutMs, _stopping.Token))
            {
                AppLog.Warn($"Audio worker did not answer within {timeoutMs} ms.");
                return fallback;
            }
        }
        catch (OperationCanceledException)
        {
            return fallback;
        }

        return result;
    }

    private static T RunSafely<T>(Func<T> func, T fallback)
    {
        try
        {
            return func();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Audio query failed", ex);
            return fallback;
        }
    }

    private void Run()
    {
        // The runtime already joined the MTA because of SetApartmentState, but be explicit (and balanced).
        var hr = NativeMethods.CoInitializeEx(0, NativeMethods.COINIT_MULTITHREADED);
        try
        {
            while (true)
            {
                Action item;
                lock (_gate)
                {
                    while (_queue.Count == 0 && !_stopRequested)
                    {
                        Monitor.Wait(_gate);
                    }

                    if (_stopRequested)
                    {
                        _queue.Clear(); // pending work is dropped; waiting getters are released via _stopping
                        break;
                    }

                    item = _queue.Dequeue();
                }

                try
                {
                    item();
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Audio work item failed", ex);
                }
            }
        }
        finally
        {
            try
            {
                _onStopping();
            }
            catch (Exception ex)
            {
                AppLog.Warn("Audio worker shutdown failed", ex);
            }

            if (hr >= 0)
            {
                NativeMethods.CoUninitialize();
            }
        }
    }

    /// <summary>Stops the worker (after the current item) and waits for it, unless called from the worker itself.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopRequested)
            {
                return;
            }

            _stopRequested = true;
            Monitor.PulseAll(_gate);
        }

        _stopping.Cancel();
        if (!IsCurrentThread && !_thread.Join(StopTimeoutMs))
        {
            AppLog.Warn("Audio worker thread did not stop in time.");
        }
    }
}
