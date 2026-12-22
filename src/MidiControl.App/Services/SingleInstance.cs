using System.Runtime.InteropServices;
using MidiControl.Core;

namespace MidiControl.App.Services;

/// <summary>
/// Ensures only one instance runs per user session. A second launch signals the first one
/// (through named events) to show itself or to exit, and should then exit.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly EventWaitHandle _exitEvent;
    private RegisteredWaitHandle? _registration;
    private RegisteredWaitHandle? _exitRegistration;
    private bool _ownsMutex;

    private SingleInstance(Mutex mutex, EventWaitHandle activateEvent, EventWaitHandle exitEvent, bool ownsMutex)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        _exitEvent = exitEvent;
        _ownsMutex = ownsMutex;
    }

    public bool IsFirstInstance => _ownsMutex;

    /// <param name="id">Distinguishes independent instance groups (e.g. demo mode vs. normal).</param>
    public static SingleInstance Create(string id)
    {
        var mutex = new Mutex(initiallyOwned: true, $@"Local\{id}.SingleInstance", out var createdNew);
        var evt = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{id}.Activate");
        var exit = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{id}.Exit");
        return new SingleInstance(mutex, evt, exit, createdNew);
    }

    /// <summary>
    /// First instance: invokes <paramref name="onActivate"/> / <paramref name="onExit"/> (on a thread-pool thread)
    /// whenever another launch asks us to show ourselves / to exit.
    /// </summary>
    public void ListenForActivation(Action onActivate, Action onExit)
    {
        _registration = Listen(_activateEvent, onActivate, "Activation");
        _exitRegistration = Listen(_exitEvent, onExit, "Exit request");
    }

    private static RegisteredWaitHandle Listen(WaitHandle handle, Action callback, string what) =>
        ThreadPool.RegisterWaitForSingleObject(
            handle,
            (_, _) =>
            {
                try
                {
                    callback();
                }
                catch (Exception ex)
                {
                    AppLog.Error($"{what} callback failed", ex);
                }
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

    /// <summary>
    /// Second instance: asks the first instance to exit and waits until it has (its mutex is released).
    /// Returns false if it is still running after <paramref name="timeout"/>.
    /// </summary>
    public bool RequestFirstInstanceExit(TimeSpan timeout)
    {
        _exitEvent.Set();
        try
        {
            if (!_mutex.WaitOne(timeout))
            {
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
            // It ended without releasing the mutex (killed or crashed): it's gone all the same. We own it now.
        }

        _ownsMutex = true;
        return true;
    }

    /// <summary>Second instance: asks the first instance to show itself.</summary>
    public void SignalFirstInstance()
    {
        // Let the running instance take the foreground (we got it because the user just launched us).
        AllowSetForegroundWindow(ASFW_ANY);
        _activateEvent.Set();
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _registration = null;
        _exitRegistration?.Unregister(null);
        _exitRegistration = null;
        if (_ownsMutex)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Released from a different thread than the one that acquired it; disposing frees it anyway.
            }

            _ownsMutex = false;
        }

        _mutex.Dispose();
        _activateEvent.Dispose();
        _exitEvent.Dispose();
    }

    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
