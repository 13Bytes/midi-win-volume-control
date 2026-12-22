using System.Runtime.InteropServices;
using MidiControl.Audio.Interop;
using MidiControl.Core;

namespace MidiControl.Audio;

/// <summary>
/// Notifies when the foreground window may have changed, using a WinEvent hook (EVENT_SYSTEM_FOREGROUND and
/// EVENT_SYSTEM_MINIMIZEEND) on a dedicated thread with its own message loop, as out-of-context hooks require.
/// A slow poll backs it up for cases the hook misses: UWP apps whose CoreWindow attaches to
/// ApplicationFrameHost after the foreground event, or a hook that could not be installed.
/// The callback only signals; consumers decide whether the focused process actually changed.
/// </summary>
internal sealed class ForegroundWatcher : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WM_QUIT = 0x0012;
    private const int PollIntervalMs = 1000;

    // The hook callback is static (UnmanagedCallersOnly), so it reaches the instance through this field.
    // Only one watcher exists per process (one AudioService).
    private static ForegroundWatcher? s_current;

    private readonly Action _onChanged;
    private readonly Thread _thread;
    private readonly Timer _poll;
    private readonly ManualResetEventSlim _started = new();
    private uint _threadId;
    private volatile bool _disposed;

    public ForegroundWatcher(Action onChanged)
    {
        _onChanged = onChanged;
        s_current = this;
        _thread = new Thread(Run) { IsBackground = true, Name = "MidiControl foreground watcher" };
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(2));
        _poll = new Timer(_ => Signal(), null, PollIntervalMs, PollIntervalMs);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _poll.Dispose();
        if (_threadId != 0)
        {
            NativeMethods.PostThreadMessage(_threadId, WM_QUIT, 0, 0);
        }

        _thread.Join(TimeSpan.FromSeconds(2));
        Interlocked.CompareExchange(ref s_current, null, this);
        _started.Dispose();
    }

    private unsafe void Run()
    {
        _threadId = NativeMethods.GetCurrentThreadId();
        nint hookForeground = 0, hookRestore = 0;
        try
        {
            hookForeground = NativeMethods.SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, &OnWinEvent, 0, 0, WINEVENT_OUTOFCONTEXT);
            hookRestore = NativeMethods.SetWinEventHook(EVENT_SYSTEM_MINIMIZEEND, EVENT_SYSTEM_MINIMIZEEND, 0, &OnWinEvent, 0, 0, WINEVENT_OUTOFCONTEXT);
            if (hookForeground == 0)
            {
                AppLog.Warn("Could not install the foreground window hook; falling back to polling");
            }
        }
        finally
        {
            _started.Set();
        }

        try
        {
            // Out-of-context WinEvent callbacks are delivered through this thread's message queue.
            NativeMethods.MSG msg;
            while (NativeMethods.GetMessage(out msg, 0, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(msg);
                NativeMethods.DispatchMessage(msg);
            }
        }
        finally
        {
            if (hookForeground != 0)
            {
                NativeMethods.UnhookWinEvent(hookForeground);
            }

            if (hookRestore != 0)
            {
                NativeMethods.UnhookWinEvent(hookRestore);
            }
        }
    }

    private void Signal()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _onChanged();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Foreground change handler failed", ex);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            s_current?.Signal();
        }
        catch
        {
            // Never let an exception cross into native code.
        }
    }
}
