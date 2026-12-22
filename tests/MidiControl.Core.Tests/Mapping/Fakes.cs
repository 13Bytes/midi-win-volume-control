using System.Runtime.CompilerServices;
using MidiControl.Core.Audio;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Tests.Mapping;

internal static class TestLogSetup
{
    /// <summary>Keep the engine's error logging out of the user's real log file.</summary>
    [ModuleInitializer]
    internal static void RedirectAppLog() =>
        AppLog.FilePath = Path.Combine(Path.GetTempPath(), "midictl-tests-log", "log.txt");
}

internal sealed class FakeMidiService : IMidiService
{
    private readonly Lock _gate = new();
    private readonly List<(MidiControlId Control, int Value)> _sent = [];

    public bool ThrowOnSend { get; set; }

    public IReadOnlyList<(MidiControlId Control, int Value)> Sent
    {
        get
        {
            lock (_gate)
            {
                return [.. _sent];
            }
        }
    }

    public void ClearSent()
    {
        lock (_gate)
        {
            _sent.Clear();
        }
    }

    public int MessageSubscriberCount => MessageReceived?.GetInvocationList().Length ?? 0;

    public int ConnectionSubscriberCount => ConnectionChanged?.GetInvocationList().Length ?? 0;

    public IReadOnlyList<string> GetInputDeviceNames() => ["In"];

    public IReadOnlyList<string> GetOutputDeviceNames() => ["Out"];

    public string? InputDeviceName => "In";

    public string? OutputDeviceName => "Out";

    public bool IsInputConnected { get; set; } = true;

    public bool IsOutputConnected { get; set; } = true;

    public void SelectDevices(string? inputName, string? outputName)
    {
    }

    public void Send(MidiControlId control, int rawValue)
    {
        if (ThrowOnSend)
        {
            throw new InvalidOperationException("send failed");
        }

        lock (_gate)
        {
            _sent.Add((control, rawValue));
        }
    }

    public void Push(MidiInputEvent e) => MessageReceived?.Invoke(this, e);

    public void Cc(int number, int raw, int channel = 0) =>
        Push(new MidiInputEvent(new MidiControlId(MidiControlKind.ControlChange, channel, number), raw, raw / 127.0));

    /// <summary>Pushes a CC with an exact normalized value (raw is derived, for realism only).</summary>
    public void CcValue(int number, double value, int channel = 0) =>
        Push(new MidiInputEvent(new MidiControlId(MidiControlKind.ControlChange, channel, number), (int)Math.Round(value * 127), value));

    public void NoteOn(int number, int channel = 0) =>
        Push(new MidiInputEvent(new MidiControlId(MidiControlKind.Note, channel, number), 127, 1.0));

    public void NoteOff(int number, int channel = 0) =>
        Push(new MidiInputEvent(new MidiControlId(MidiControlKind.Note, channel, number), 0, 0.0));

    public void RaiseConnectionChanged() => ConnectionChanged?.Invoke(this, EventArgs.Empty);

    public event EventHandler<MidiInputEvent>? MessageReceived;

    public event EventHandler? ConnectionChanged;

    public void Dispose()
    {
    }
}

internal sealed class FakeAudioService : IAudioService
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AudioTarget, (float Volume, bool Muted)> _state = [];
    private readonly List<(AudioTarget Target, float Volume)> _volumeCalls = [];
    private readonly List<(AudioTarget Target, bool Muted)> _muteCalls = [];

    /// <summary>Raise StateChanged (IsExternal = false) when a setter changes an existing target, like the real service.</summary>
    public bool RaiseOnSet { get; set; } = true;

    /// <summary>Targets whose setters/getters throw.</summary>
    public HashSet<AudioTarget> Throwing { get; } = [];

    /// <summary>If set, SetVolume signals <see cref="SetVolumeEntered"/> and then blocks until this is set.</summary>
    public ManualResetEventSlim? SetVolumeGate { get; set; }

    public ManualResetEventSlim SetVolumeEntered { get; } = new();

    public int StateSubscriberCount => StateChanged?.GetInvocationList().Length ?? 0;

    public IReadOnlyList<(AudioTarget Target, float Volume)> VolumeCalls
    {
        get
        {
            lock (_gate)
            {
                return [.. _volumeCalls];
            }
        }
    }

    public IReadOnlyList<(AudioTarget Target, bool Muted)> MuteCalls
    {
        get
        {
            lock (_gate)
            {
                return [.. _muteCalls];
            }
        }
    }

    public void ClearCalls()
    {
        lock (_gate)
        {
            _volumeCalls.Clear();
            _muteCalls.Clear();
        }
    }

    public FakeAudioService Add(AudioTarget target, float volume = 0.5f, bool muted = false)
    {
        lock (_gate)
        {
            _state[target] = (volume, muted);
        }

        return this;
    }

    public void Remove(AudioTarget target)
    {
        lock (_gate)
        {
            _state.Remove(target);
        }
    }

    /// <summary>Simulates a change made outside the app (e.g. Windows volume mixer).</summary>
    public void ExternalChange(AudioTarget target, float? volume = null, bool? muted = null)
    {
        (float Volume, bool Muted) s;
        lock (_gate)
        {
            s = _state[target];
            s = (volume ?? s.Volume, muted ?? s.Muted);
            _state[target] = s;
        }

        StateChanged?.Invoke(this, new AudioTargetStateChangedEventArgs(target, s.Volume, s.Muted, isExternal: true));
    }

    /// <summary>Raises StateChanged without changing anything. A target that doesn't exist reports volume 0, not muted.</summary>
    public void RaiseUnchanged(AudioTarget target, bool isExternal)
    {
        (float Volume, bool Muted) s;
        lock (_gate)
        {
            s = _state.GetValueOrDefault(target);
        }

        StateChanged?.Invoke(this, new AudioTargetStateChangedEventArgs(target, s.Volume, s.Muted, isExternal));
    }

    public IReadOnlyList<AudioAppInfo> GetAudioApps() => [];

    public float? GetVolume(AudioTarget target)
    {
        ThrowIfConfigured(target);
        lock (_gate)
        {
            return _state.TryGetValue(target, out var s) ? s.Volume : null;
        }
    }

    public bool? GetMute(AudioTarget target)
    {
        ThrowIfConfigured(target);
        lock (_gate)
        {
            return _state.TryGetValue(target, out var s) ? s.Muted : null;
        }
    }

    public float Volume(AudioTarget target)
    {
        lock (_gate)
        {
            return _state[target].Volume;
        }
    }

    public bool Muted(AudioTarget target)
    {
        lock (_gate)
        {
            return _state[target].Muted;
        }
    }

    public void SetVolume(AudioTarget target, float volume)
    {
        if (SetVolumeGate is { } gate)
        {
            SetVolumeEntered.Set();
            gate.Wait();
        }

        ThrowIfConfigured(target);
        (float Volume, bool Muted)? raise = null;
        lock (_gate)
        {
            _volumeCalls.Add((target, volume));
            if (_state.TryGetValue(target, out var s))
            {
                _state[target] = (volume, s.Muted);
                raise = _state[target];
            }
        }

        RaiseInternal(target, raise);
    }

    public void SetMute(AudioTarget target, bool muted)
    {
        ThrowIfConfigured(target);
        (float Volume, bool Muted)? raise = null;
        lock (_gate)
        {
            _muteCalls.Add((target, muted));
            if (_state.TryGetValue(target, out var s))
            {
                _state[target] = (s.Volume, muted);
                raise = _state[target];
            }
        }

        RaiseInternal(target, raise);
    }

    private void RaiseInternal(AudioTarget target, (float Volume, bool Muted)? state)
    {
        // Like the real service: never raised for FocusedApp.
        if (RaiseOnSet && state is { } s && target.Kind != AudioTargetKind.FocusedApp)
        {
            StateChanged?.Invoke(this, new AudioTargetStateChangedEventArgs(target, s.Volume, s.Muted, isExternal: false));
        }
    }

    private void ThrowIfConfigured(AudioTarget target)
    {
        bool shouldThrow;
        lock (_gate)
        {
            shouldThrow = Throwing.Contains(target);
        }

        if (shouldThrow)
        {
            throw new InvalidOperationException($"audio failure for {target}");
        }
    }

    public event EventHandler<AudioTargetStateChangedEventArgs>? StateChanged;

    public event EventHandler? AppsChanged
    {
        add { }
        remove { }
    }

    public void Dispose() => SetVolumeEntered.Dispose();
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks = 1_000_000_000;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}
