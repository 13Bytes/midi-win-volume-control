namespace MidiControl.Core.Audio;

public enum AudioTargetKind
{
    /// <summary>All audio sessions of a process, on every output device, matched by process name.</summary>
    App,

    /// <summary>The process that owns the current foreground window.</summary>
    FocusedApp,

    /// <summary>The default output (render) device's endpoint volume.</summary>
    Master,

    /// <summary>The default communications capture device (microphone) endpoint volume/mute.</summary>
    Microphone,

    /// <summary>The Windows "System sounds" session.</summary>
    SystemSounds,
}

/// <summary>
/// Something whose volume/mute can be controlled. Value equality; process names are normalized
/// (lower-case, no ".exe" suffix), so "Spotify.exe" and "spotify" are the same target.
/// </summary>
public sealed record AudioTarget
{
    private readonly string? _processName;

    public AudioTargetKind Kind { get; init; }

    /// <summary>Process name for <see cref="AudioTargetKind.App"/>; null for every other kind.</summary>
    public string? ProcessName
    {
        get => _processName;
        init => _processName = NormalizeProcessName(value);
    }

    public static AudioTarget App(string processName) => new() { Kind = AudioTargetKind.App, ProcessName = processName };

    public static AudioTarget FocusedApp { get; } = new() { Kind = AudioTargetKind.FocusedApp };

    public static AudioTarget Master { get; } = new() { Kind = AudioTargetKind.Master };

    public static AudioTarget Microphone { get; } = new() { Kind = AudioTargetKind.Microphone };

    public static AudioTarget SystemSounds { get; } = new() { Kind = AudioTargetKind.SystemSounds };

    /// <summary>Lower-cases and strips a trailing ".exe" and any directory part. Returns null for null/blank input.</summary>
    public static string? NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var n = Path.GetFileName(name.Trim()).ToLowerInvariant();
        return n.EndsWith(".exe", StringComparison.Ordinal) ? n[..^4] : n;
    }

    public override string ToString() => Kind switch
    {
        AudioTargetKind.App => ProcessName ?? "(app)",
        AudioTargetKind.FocusedApp => "Focused app",
        AudioTargetKind.Master => "Master volume",
        AudioTargetKind.Microphone => "Microphone",
        AudioTargetKind.SystemSounds => "System sounds",
        _ => Kind.ToString(),
    };
}
