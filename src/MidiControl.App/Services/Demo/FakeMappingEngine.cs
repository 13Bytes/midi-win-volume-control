using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Mapping;
using MidiControl.Core.Midi;

namespace MidiControl.App.Services.Demo;

/// <summary>Simplified mapping engine for demo mode (volume + toggle/push-to-talk/push-to-mute, no feedback).</summary>
internal sealed class FakeMappingEngine : IMappingEngine
{
    private readonly IMidiService _midi;
    private readonly IAudioService _audio;
    private readonly Lock _gate = new();
    private IReadOnlyList<Binding> _bindings = [];
    private TaskCompletionSource<MidiControlId>? _learn;
    private bool _started;

    public FakeMappingEngine(IMidiService midi, IAudioService audio)
    {
        _midi = midi;
        _audio = audio;
        _midi.MessageReceived += OnMessage;
    }

    public event EventHandler<MidiInputEvent>? MidiActivity;

    public void Start() => _started = true;

    public void UpdateBindings(IReadOnlyList<Binding> bindings)
    {
        lock (_gate)
        {
            _bindings = [.. bindings];
        }
    }

    public Task<MidiControlId> LearnAsync(CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<MidiControlId>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _learn?.TrySetCanceled();
            _learn = tcs;
        }

        cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return tcs.Task;
    }

    public void Dispose() => _midi.MessageReceived -= OnMessage;

    private void OnMessage(object? sender, MidiInputEvent e)
    {
        MidiActivity?.Invoke(this, e);
        IReadOnlyList<Binding> bindings;
        lock (_gate)
        {
            if (_learn is { } learn)
            {
                if (e.Control.Kind != MidiControlKind.Note || e.IsPressed)
                {
                    _learn = null;
                    learn.TrySetResult(e.Control);
                }

                return;
            }

            bindings = _bindings;
        }

        if (!_started)
        {
            return;
        }

        foreach (var b in bindings.Where(b => b.Enabled && b.Control == e.Control))
        {
            switch (b.Action)
            {
                case BindingAction.Volume:
                    var v = (float)Math.Pow(b.Invert ? 1 - e.Value : e.Value, b.CurveExponent);
                    b.Targets.ForEach(t => _audio.SetVolume(t, v));
                    break;
                case BindingAction.ToggleMute when e.IsPressed:
                    var mute = b.Targets.Any(t => _audio.GetMute(t) == false);
                    b.Targets.ForEach(t => _audio.SetMute(t, mute));
                    break;
                case BindingAction.PushToTalk:
                    b.Targets.ForEach(t => _audio.SetMute(t, !e.IsPressed));
                    break;
                case BindingAction.PushToMute:
                    b.Targets.ForEach(t => _audio.SetMute(t, e.IsPressed));
                    break;
            }
        }
    }
}
