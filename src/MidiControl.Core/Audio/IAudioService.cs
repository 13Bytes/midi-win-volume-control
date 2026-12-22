namespace MidiControl.Core.Audio;

/// <summary>An application that currently has at least one audio session.</summary>
/// <param name="ProcessName">Normalized process name (see <see cref="AudioTarget.NormalizeProcessName"/>).</param>
/// <param name="DisplayName">Friendly name (session display name, file description, or process name).</param>
/// <param name="ExecutablePath">Full path of the executable if it could be read (for icons), else null.</param>
/// <param name="Volume">Current volume 0..1 (of the first session found).</param>
/// <param name="Muted">True if all sessions are muted.</param>
public sealed record AudioAppInfo(string ProcessName, string DisplayName, string? ExecutablePath, float Volume, bool Muted);

public sealed class AudioTargetStateChangedEventArgs(AudioTarget target, float volume, bool muted, bool isExternal) : EventArgs
{
    public AudioTarget Target { get; } = target;

    /// <summary>Volume 0..1.</summary>
    public float Volume { get; } = volume;

    public bool Muted { get; } = muted;

    /// <summary>True when the change was made by something other than this app (e.g. the Windows volume mixer).</summary>
    public bool IsExternal { get; } = isExternal;
}

/// <summary>
/// Controls Windows audio: per-app session volume, master volume and microphone mute.
/// <para>
/// Threading: every member is thread-safe and may be called from any thread, including from inside
/// this service's own event handlers (implementations must not deadlock in that case).
/// Setters must be cheap/non-blocking enough to be called ~100 times per second.
/// </para>
/// </summary>
public interface IAudioService : IDisposable
{
    /// <summary>Apps that currently have audio sessions (on any active output device), one entry per process name.</summary>
    IReadOnlyList<AudioAppInfo> GetAudioApps();

    /// <summary>
    /// Current volume 0..1, or null if the target doesn't exist right now (no default device, no focused app yet).
    /// An App / FocusedApp that isn't playing reports the volume it will start with: the last value set through
    /// this service, else the last value its sessions had, else 1.0 (the Windows default).
    /// </summary>
    float? GetVolume(AudioTarget target);

    /// <summary>Current mute state, or null if the target doesn't exist right now. Idle apps: as for <see cref="GetVolume"/> (default false).</summary>
    bool? GetMute(AudioTarget target);

    /// <summary>
    /// Sets volume (clamped to 0..1). For <see cref="AudioTargetKind.App"/> it applies to every session of that
    /// process on every output device, and is remembered so it is also applied to sessions that appear later.
    /// </summary>
    void SetVolume(AudioTarget target, float volume);

    /// <summary>Sets mute. Same scoping and "remembered for later sessions" behavior as <see cref="SetVolume"/>.</summary>
    void SetMute(AudioTarget target, bool muted);

    /// <summary>
    /// Raised when a target's volume or mute changes, whether we caused it or something external did
    /// (see <see cref="AudioTargetStateChangedEventArgs.IsExternal"/>). Raised for App (by process name),
    /// Master, Microphone and SystemSounds targets.
    /// <para>
    /// Also raised for <see cref="AudioTargetKind.FocusedApp"/>: with IsExternal = true when focus settles on a
    /// different app (debounced; shell surfaces such as the taskbar or Alt-Tab, and this app, don't count), or
    /// the focused app's state changes without a session event (it starts or stops playing); and whenever the
    /// focused app's own volume/mute changes (IsExternal as for the App event). An app that isn't playing is
    /// reported with the level it will start with (see <see cref="GetVolume"/>).
    /// </para>
    /// </summary>
    event EventHandler<AudioTargetStateChangedEventArgs>? StateChanged;

    /// <summary>Raised when the set of apps with audio sessions (or the set of devices) changes.</summary>
    event EventHandler? AppsChanged;
}
