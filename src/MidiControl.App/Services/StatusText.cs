using MidiControl.Core.Midi;

namespace MidiControl.App.Services;

/// <summary>Human-readable status strings shared by the tray and the settings window.</summary>
public static class StatusText
{
    public enum Connection
    {
        NoDevice,
        Connected,
        Disconnected,
    }

    public static Connection InputState(IMidiService midi) => SafeRead(() =>
        string.IsNullOrEmpty(midi.InputDeviceName) ? Connection.NoDevice
        : midi.IsInputConnected ? Connection.Connected
        : Connection.Disconnected, Connection.Disconnected);

    public static Connection OutputState(IMidiService midi) => SafeRead(() =>
        string.IsNullOrEmpty(midi.OutputDeviceName) ? Connection.NoDevice
        : midi.IsOutputConnected ? Connection.Connected
        : Connection.Disconnected, Connection.Disconnected);

    public static string Describe(Connection c) => c switch
    {
        Connection.Connected => "Connected",
        Connection.Disconnected => "Not connected — waiting for the device",
        _ => "No device selected",
    };

    public static string MidiSummary(IMidiService midi)
    {
        var name = SafeRead(() => midi.InputDeviceName, null);
        return InputState(midi) switch
        {
            Connection.Connected => $"MIDI: {name}",
            Connection.Disconnected => $"MIDI: {name} (not connected)",
            _ => "MIDI: no device selected",
        };
    }

    public static string Mic(bool? muted) => muted switch
    {
        true => "Microphone: muted",
        false => "Microphone: live",
        null => "Microphone: unknown",
    };

    private static T SafeRead<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch
        {
            return fallback;
        }
    }
}
