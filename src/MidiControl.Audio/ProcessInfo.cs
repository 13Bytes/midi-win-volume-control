using System.Diagnostics;
using System.Runtime.InteropServices;
using MidiControl.Audio.Interop;
using MidiControl.Core.Audio;

namespace MidiControl.Audio;

/// <summary>Process name / path / friendly-name lookups. Thread-safe, never throws.</summary>
internal static class ProcessInfo
{
    // FileDescription lookups hit the disk; cache them per executable path.
    private static readonly Dictionary<string, string?> DescriptionCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock CacheGate = new();

    /// <summary>
    /// Full image path of a process, using PROCESS_QUERY_LIMITED_INFORMATION so it also works for elevated
    /// processes (Process.GetProcessById(...).MainModule fails for those). Null if it can't be read.
    /// </summary>
    public static unsafe string? GetExecutablePath(uint pid)
    {
        if (pid == 0)
        {
            return null;
        }

        var handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == 0)
        {
            return null;
        }

        try
        {
            const int Capacity = 1024;
            var buffer = stackalloc char[Capacity];
            uint size = Capacity;
            return NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    /// <summary>Normalized process name for a PID, falling back to Process.ProcessName. Null if the process is gone.</summary>
    public static string? GetProcessName(uint pid, out string? exePath)
    {
        exePath = GetExecutablePath(pid);
        if (exePath is not null)
        {
            return AudioTarget.NormalizeProcessName(exePath);
        }

        try
        {
            using var p = Process.GetProcessById((int)pid);
            return AudioTarget.NormalizeProcessName(p.ProcessName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The exe's FileVersionInfo.FileDescription, or null.</summary>
    public static string? GetFileDescription(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            return null;
        }

        lock (CacheGate)
        {
            if (DescriptionCache.TryGetValue(exePath, out var cached))
            {
                return cached;
            }
        }

        string? description = null;
        try
        {
            description = FileVersionInfo.GetVersionInfo(exePath).FileDescription?.Trim();
            if (string.IsNullOrEmpty(description))
            {
                description = null;
            }
        }
        catch
        {
            // Unreadable file: fall back to the process name.
        }

        lock (CacheGate)
        {
            DescriptionCache[exePath] = description;
        }

        return description;
    }

    /// <summary>
    /// PID of the process owning the foreground window. For UWP apps the foreground window belongs to
    /// ApplicationFrameHost.exe; in that case we look for a child window owned by a different process (the actual
    /// app's CoreWindow). That child only exists while the app is not suspended/minimized, so this is best effort.
    /// </summary>
    public static uint GetForegroundProcessId()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == 0)
        {
            return 0;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
        {
            return 0;
        }

        var name = GetProcessName(pid, out _);
        if (name == "applicationframehost")
        {
            var childPid = FindChildWindowOfOtherProcess(hwnd, pid);
            if (childPid != 0)
            {
                return childPid;
            }
        }

        return pid;
    }

    private sealed class EnumState(uint framePid)
    {
        public uint FramePid { get; } = framePid;

        public uint FoundPid { get; set; }
    }

    private static unsafe uint FindChildWindowOfOtherProcess(nint hwnd, uint framePid)
    {
        var state = new EnumState(framePid);
        var handle = GCHandle.Alloc(state);
        try
        {
            NativeMethods.EnumChildWindows(hwnd, &EnumChildProc, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return state.FoundPid;
    }

    [UnmanagedCallersOnly]
    private static int EnumChildProc(nint child, nint lParam)
    {
        try
        {
            var state = (EnumState)GCHandle.FromIntPtr(lParam).Target!;
            NativeMethods.GetWindowThreadProcessId(child, out var pid);
            if (pid != 0 && pid != state.FramePid)
            {
                state.FoundPid = pid;
                return 0; // stop
            }
        }
        catch
        {
            return 0;
        }

        return 1; // continue
    }
}
