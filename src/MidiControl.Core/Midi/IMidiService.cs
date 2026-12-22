namespace MidiControl.Core.Midi;

/// <summary>
/// Owns the connection to the MIDI controller (one input port, one optional output port for LED feedback).
/// All members are thread-safe.
/// </summary>
public interface IMidiService : IDisposable
{
    /// <summary>Names of the MIDI input ports currently present on the system.</summary>
    IReadOnlyList<string> GetInputDeviceNames();

    /// <summary>Names of the MIDI output ports currently present on the system.</summary>
    IReadOnlyList<string> GetOutputDeviceNames();

    /// <summary>The selected input port name (may be selected but currently disconnected). Null = none.</summary>
    string? InputDeviceName { get; }

    /// <summary>The selected output port name (may be selected but currently disconnected). Null = none.</summary>
    string? OutputDeviceName { get; }

    bool IsInputConnected { get; }

    bool IsOutputConnected { get; }

    /// <summary>
    /// Selects the ports to use, by name (null = none). Opens them immediately if present.
    /// The selection is sticky: if a selected port is missing or disappears (unplugged),
    /// the service keeps retrying in the background and reconnects when it reappears.
    /// Never throws because a device is missing or busy; failures surface through
    /// <see cref="IsInputConnected"/>/<see cref="IsOutputConnected"/> and <see cref="ConnectionChanged"/>.
    /// </summary>
    void SelectDevices(string? inputName, string? outputName);

    /// <summary>
    /// Sends a value to the controller (LED feedback / motorized faders). No-op when no output is connected.
    /// ControlChange: CC message with <paramref name="rawValue"/> (0-127).
    /// Note: Note On with velocity <paramref name="rawValue"/> (0 = off).
    /// PitchBend: pitch bend with <paramref name="rawValue"/> (0-16383).
    /// Values are clamped to the valid range.
    /// </summary>
    void Send(MidiControlId control, int rawValue);

    /// <summary>Raised for every CC, Note On/Off and pitch bend message received. May be raised on any thread.</summary>
    event EventHandler<MidiInputEvent>? MessageReceived;

    /// <summary>Raised when the connection state or the available device list changes. May be raised on any thread.</summary>
    event EventHandler? ConnectionChanged;
}
