using System.Runtime.InteropServices;
using MidiControl.Core;

namespace MidiControl.App.Services;

/// <summary>
/// Ensures only one instance runs per user session. A second launch signals the first one
/// (through a named event) and should then exit.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private RegisteredWaitHandle? _registration;
    private bool _ownsMutex;

    private SingleInstance(Mutex mutex, EventWaitHandle activateEvent, bool ownsMutex)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        _ownsMutex = ownsMutex;
    }

    public bool IsFirstInstance => _ownsMutex;

    /// <param name="id">Distinguishes independent instance groups (e.g. demo mode vs. normal).</param>
    public static SingleInstance Create(string id)
    {
        var mutex = new Mutex(initiallyOwned: true, $@"Local\{id}.SingleInstance", out var createdNew);
        var evt = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{id}.Activate");
        return new SingleInstance(mutex, evt, createdNew);
    }

    /// <summary>First instance: invokes <paramref name="onActivate"/> (on a thread-pool thread) whenever another launch signals us.</summary>
    public void ListenForActivation(Action onActivate)
    {
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) =>
            {
                try
                {
                    onActivate();
                }
                catch (Exception ex)
                {
                    AppLog.Error("Activation callback failed", ex);
                }
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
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
    }

    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
