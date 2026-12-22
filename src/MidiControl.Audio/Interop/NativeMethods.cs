using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace MidiControl.Audio.Interop;

internal static partial class NativeMethods
{
    public const uint COINIT_MULTITHREADED = 0x0;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid clsid, nint outer, uint clsContext, in Guid iid, out nint instance);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool QueryFullProcessImageName(nint process, uint flags, char* exeName, ref uint size);

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool EnumChildWindows(nint parent, delegate* unmanaged<nint, nint, int> callback, nint lParam);

    [LibraryImport("user32.dll")]
    public static unsafe partial nint SetWinEventHook(
        uint eventMin, uint eventMax, nint hmodWinEventProc,
        delegate* unmanaged<nint, uint, nint, int, int, uint, uint, void> callback,
        uint idProcess, uint idThread, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWinEvent(nint hook);

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    public static partial int GetMessage(out MSG msg, nint hwnd, uint filterMin, uint filterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TranslateMessage(in MSG msg);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    public static partial nint DispatchMessage(in MSG msg);

    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostThreadMessage(uint threadId, uint msg, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetCurrentThreadId();
}

/// <summary>Helpers to own source-generated COM wrappers deterministically.</summary>
internal static class ComHelpers
{
    private static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>
    /// Wraps a raw interface pointer returned through an out parameter (which carries one reference that we own)
    /// in a new, uncached wrapper of type <typeparamref name="T"/>. The wrapper takes its own reference and ours is
    /// released, so the wrapper is the single owner. The cast performs a QueryInterface for T.
    /// </summary>
    public static T Wrap<T>(nint ptr)
        where T : class
    {
        if (ptr == 0)
        {
            throw new ArgumentNullException(nameof(ptr), "COM call returned a null interface pointer.");
        }

        try
        {
            var obj = Wrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
            try
            {
                return (T)obj;
            }
            catch
            {
                Release(obj);
                throw;
            }
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    /// <summary>Releases the wrapper's COM references now (instead of at finalization). Never throws.</summary>
    public static void Release(object? comObject)
    {
        try
        {
            if (comObject is ComObject c)
            {
                c.FinalRelease();
            }
        }
        catch
        {
            // Best effort.
        }
    }

    public static T CreateDeviceEnumerator<T>()
        where T : class
    {
        Marshal.ThrowExceptionForHR(NativeMethods.CoCreateInstance(
            CoreAudioConstants.CLSID_MMDeviceEnumerator, 0, CoreAudioConstants.CLSCTX_ALL,
            CoreAudioConstants.IID_IMMDeviceEnumerator, out var ptr));
        return Wrap<T>(ptr);
    }

    /// <summary>Activates an interface on an endpoint device (IMMDevice::Activate).</summary>
    public static T Activate<T>(IMMDevice device, Guid iid)
        where T : class
    {
        device.Activate(iid, CoreAudioConstants.CLSCTX_ALL, 0, out var ptr);
        return Wrap<T>(ptr);
    }

    /// <summary>Reads an LPCGUID event-context argument (may be null) from a callback.</summary>
    public static unsafe Guid ReadGuid(nint pGuid) => pGuid == 0 ? Guid.Empty : *(Guid*)pGuid;
}
