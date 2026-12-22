using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;
using MidiControl.Core.Mapping;

namespace MidiControl.App.Services;

// Inert stand-ins used when a real service cannot even be constructed, so the UI and tray keep working
// (and can report the problem) instead of the app crashing at startup.

internal sealed class UnavailableAudioService : IAudioService
{
    public event EventHandler<AudioTargetStateChangedEventArgs>? StateChanged { add { } remove { } }

    public event EventHandler? AppsChanged { add { } remove { } }

    public IReadOnlyList<AudioAppInfo> GetAudioApps() => [];

    public float? GetVolume(AudioTarget target) => null;

    public bool? GetMute(AudioTarget target) => null;

    public void SetVolume(AudioTarget target, float volume) => throw new InvalidOperationException("The audio service is unavailable.");

    public void SetMute(AudioTarget target, bool muted) => throw new InvalidOperationException("The audio service is unavailable.");

    public void Dispose()
    {
    }
}

internal sealed class UnavailableMidiService : IMidiService
{
    public event EventHandler<MidiInputEvent>? MessageReceived { add { } remove { } }

    public event EventHandler? ConnectionChanged { add { } remove { } }

    public string? InputDeviceName { get; private set; }

    public string? OutputDeviceName { get; private set; }

    public bool IsInputConnected => false;

    public bool IsOutputConnected => false;

    public IReadOnlyList<string> GetInputDeviceNames() => [];

    public IReadOnlyList<string> GetOutputDeviceNames() => [];

    public void SelectDevices(string? inputName, string? outputName)
    {
        InputDeviceName = inputName;
        OutputDeviceName = outputName;
    }

    public void Send(MidiControlId control, int rawValue)
    {
    }

    public void Dispose()
    {
    }
}

internal sealed class UnavailableMappingEngine : IMappingEngine
{
    public event EventHandler<MidiInputEvent>? MidiActivity { add { } remove { } }

    public void Start()
    {
    }

    public void UpdateBindings(IReadOnlyList<Binding> bindings)
    {
    }

    public Task<MidiControlId> LearnAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<MidiControlId>(new InvalidOperationException("The mapping engine is unavailable."));

    public void Dispose()
    {
    }
}
