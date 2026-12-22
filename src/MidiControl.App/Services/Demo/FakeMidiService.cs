using MidiControl.Core.Midi;

namespace MidiControl.App.Services.Demo;

/// <summary>
/// Fake MIDI controller for demo mode. While connected it plays a 5 s loop: a fader sweep on CC 7,
/// a button press on note 36, and a pitch-bend sweep. One device is unplugged/replugged every 20 s.
/// </summary>
internal sealed class FakeMidiService : IMidiService
{
    private readonly Lock _gate = new();
    private readonly Timer _messageTimer;
    private readonly Timer _plugTimer;
    private bool _flakyPresent = true;
    private int _tick;

    public FakeMidiService()
    {
        _messageTimer = new Timer(_ => Tick(), null, 50, 50);
        _plugTimer = new Timer(_ =>
        {
            lock (_gate)
            {
                _flakyPresent = !_flakyPresent;
            }

            ConnectionChanged?.Invoke(this, EventArgs.Empty);
        }, null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
    }

    public event EventHandler<MidiInputEvent>? MessageReceived;

    public event EventHandler? ConnectionChanged;

    public string? InputDeviceName { get; private set; }

    public string? OutputDeviceName { get; private set; }

    public bool IsInputConnected => IsPresent(InputDeviceName);

    public bool IsOutputConnected => IsPresent(OutputDeviceName);

    public IReadOnlyList<string> GetInputDeviceNames() => Devices();

    public IReadOnlyList<string> GetOutputDeviceNames() => Devices();

    public void SelectDevices(string? inputName, string? outputName)
    {
        InputDeviceName = inputName;
        OutputDeviceName = outputName;
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Send(MidiControlId control, int rawValue)
    {
    }

    public void Dispose()
    {
        _messageTimer.Dispose();
        _plugTimer.Dispose();
    }

    private string[] Devices()
    {
        lock (_gate)
        {
            return _flakyPresent ? [DemoData.Controller, DemoData.FlakyController] : [DemoData.Controller];
        }
    }

    private bool IsPresent(string? name) => name is not null && Devices().Contains(name);

    private void Tick()
    {
        if (!IsInputConnected)
        {
            return;
        }

        var t = Interlocked.Increment(ref _tick) % 100;
        MidiInputEvent? e = t switch
        {
            < 40 => Cc(7, (int)Math.Round(63.5 + 63.5 * Math.Sin(t / 40.0 * 2 * Math.PI))),
            50 => new MidiInputEvent(new MidiControlId(MidiControlKind.Note, 0, 36), 127, 1),
            53 => new MidiInputEvent(new MidiControlId(MidiControlKind.Note, 0, 36), 0, 0),
            >= 60 and < 80 => PitchBend((t - 60) * 16383 / 19),
            _ => null,
        };
        if (e is { } ev)
        {
            MessageReceived?.Invoke(this, ev);
        }

        static MidiInputEvent Cc(int n, int v) => new(new MidiControlId(MidiControlKind.ControlChange, 0, n), v, v / 127.0);

        static MidiInputEvent PitchBend(int v) => new(new MidiControlId(MidiControlKind.PitchBend, 0, 0), v, v / 16383.0);
    }
}
