using MidiControl.Core.Audio;

namespace MidiControl.App.Services.Demo;

/// <summary>In-memory audio service for demo mode. A fake game starts and stops every 15 s to exercise AppsChanged.</summary>
internal sealed class FakeAudioService : IAudioService
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AudioTarget, (float Volume, bool Muted)> _state = [];
    private readonly Timer _timer;
    private bool _gameRunning = true;

    private static readonly AudioAppInfo[] Apps =
    [
        new("spotify", "Spotify", null, 0.6f, false),
        new("discord", "Discord", null, 0.8f, false),
        new("chrome", "Google Chrome", null, 1f, false),
        new("notepad", "Notepad (real icon)", @"C:\Windows\System32\notepad.exe", 1f, false),
    ];

    private static readonly AudioAppInfo Game = new("eldenring", "ELDEN RING™", null, 0.9f, false);

    public FakeAudioService()
    {
        foreach (var app in Apps.Append(Game))
        {
            _state[AudioTarget.App(app.ProcessName)] = (app.Volume, app.Muted);
        }

        _state[AudioTarget.Master] = (0.5f, false);
        _state[AudioTarget.Microphone] = (0.8f, false);
        _state[AudioTarget.SystemSounds] = (1f, false);
        _timer = new Timer(_ =>
        {
            lock (_gate)
            {
                _gameRunning = !_gameRunning;
            }

            AppsChanged?.Invoke(this, EventArgs.Empty);
        }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public event EventHandler<AudioTargetStateChangedEventArgs>? StateChanged;

    public event EventHandler? AppsChanged;

    public IReadOnlyList<AudioAppInfo> GetAudioApps()
    {
        lock (_gate)
        {
            var apps = _gameRunning ? Apps.Append(Game) : Apps;
            return [.. apps.Select(a =>
            {
                var s = _state[AudioTarget.App(a.ProcessName)];
                return a with { Volume = s.Volume, Muted = s.Muted };
            })];
        }
    }

    public float? GetVolume(AudioTarget target)
    {
        lock (_gate)
        {
            return Exists(target) && _state.TryGetValue(Resolve(target), out var s) ? s.Volume : null;
        }
    }

    public bool? GetMute(AudioTarget target)
    {
        lock (_gate)
        {
            return Exists(target) && _state.TryGetValue(Resolve(target), out var s) ? s.Muted : null;
        }
    }

    public void SetVolume(AudioTarget target, float volume) => Update(target, s => (Math.Clamp(volume, 0f, 1f), s.Muted));

    public void SetMute(AudioTarget target, bool muted) => Update(target, s => (s.Volume, muted));

    public void Dispose() => _timer.Dispose();

    private void Update(AudioTarget target, Func<(float Volume, bool Muted), (float Volume, bool Muted)> change)
    {
        var resolved = Resolve(target);
        (float Volume, bool Muted) next;
        lock (_gate)
        {
            _state.TryGetValue(resolved, out var current);
            next = change(current);
            if (next == current)
            {
                return;
            }

            _state[resolved] = next;
        }

        StateChanged?.Invoke(this, new AudioTargetStateChangedEventArgs(resolved, next.Volume, next.Muted, isExternal: false));
    }

    // Demo: the "focused app" is always Spotify.
    private static AudioTarget Resolve(AudioTarget t) => t.Kind == AudioTargetKind.FocusedApp ? AudioTarget.App("spotify") : t;

    private bool Exists(AudioTarget t) =>
        t.Kind != AudioTargetKind.App || Apps.Any(a => a.ProcessName == t.ProcessName) || (_gameRunning && t.ProcessName == Game.ProcessName);
}
