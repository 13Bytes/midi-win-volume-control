using Microsoft.Win32;
using MidiControl.Core;

namespace MidiControl.App.Services;

/// <summary>Controls whether the app is launched when the user signs in to Windows.</summary>
public interface IStartupRegistration
{
    /// <summary>Reads the actual current state (not a cached value).</summary>
    bool IsEnabled { get; }

    void SetEnabled(bool enabled);
}

/// <summary>
/// Uses HKCU\Software\Microsoft\Windows\CurrentVersion\Run, value "MidiControl" =
/// <c>"&lt;exe path&gt;" --minimized</c>.
/// </summary>
public sealed class RegistryStartupRegistration : IStartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MidiControl";

    public static string Command => $"\"{Environment.ProcessPath}\" {App.MinimizedArg}";

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (enabled)
        {
            key.SetValue(ValueName, Command, RegistryValueKind.String);
            AppLog.Info($"Start with Windows enabled: {Command}");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            AppLog.Info("Start with Windows disabled");
        }
    }

    /// <summary>Uninstall: removes the Run entry if it starts this executable (an entry for another copy is left alone).</summary>
    public void RemoveIfThisExe()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key?.GetValue(ValueName) is string current
            && ExtractExePath(current) is { } exe
            && string.Equals(Path.GetFullPath(exe), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            AppLog.Info("Removed the \"Start with Windows\" entry");
        }
    }

    /// <summary>
    /// If the Run entry points at an executable that no longer exists (the app was moved), rewrite it to this one.
    /// An entry pointing at another existing copy (e.g. an installed build while running a dev build) is left alone.
    /// </summary>
    public void RepairIfStale()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key?.GetValue(ValueName) is string current
            && !string.Equals(current, Command, StringComparison.OrdinalIgnoreCase)
            && ExtractExePath(current) is { } exe && !File.Exists(exe))
        {
            key.SetValue(ValueName, Command, RegistryValueKind.String);
            AppLog.Info($"Updated stale Run entry '{current}' -> '{Command}'");
        }
    }

    private static string? ExtractExePath(string command)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }

        var space = command.IndexOf(' ');
        return space < 0 ? command : command[..space];
    }
}

/// <summary>Demo mode: never touches the registry.</summary>
public sealed class InMemoryStartupRegistration : IStartupRegistration
{
    public bool IsEnabled { get; private set; }

    public void SetEnabled(bool enabled) => IsEnabled = enabled;
}
