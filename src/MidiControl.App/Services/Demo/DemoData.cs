using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.App.Services.Demo;

/// <summary>Demo mode (<c>--demo</c>): fake services for UI development; settings go to a temp file, never the real config.</summary>
internal static class DemoData
{
    public static string ConfigPath { get; } = Path.Combine(Path.GetTempPath(), "MidiControl-demo", "config.json");

    public const string Controller = "Demo Controller";
    public const string FlakyController = "X-Touch Mini (plugs in and out)";

    public static void Seed(AppConfig config)
    {
        config.MidiInputDevice = Controller;
        config.MidiOutputDevice = Controller;
        config.Bindings =
        [
            new Binding
            {
                Name = "Spotify",
                Control = new MidiControlId(MidiControlKind.ControlChange, 0, 7),
                Action = BindingAction.Volume,
                Targets = [AudioTarget.App("spotify")],
                CurveExponent = 2.0,
            },
            new Binding
            {
                Name = "Chat",
                Control = new MidiControlId(MidiControlKind.ControlChange, 0, 8),
                Action = BindingAction.Volume,
                Targets = [AudioTarget.App("discord"), AudioTarget.App("teams")],
                SoftTakeover = true,
            },
            new Binding
            {
                Name = "Mic mute",
                Control = new MidiControlId(MidiControlKind.Note, 0, 36),
                Action = BindingAction.ToggleMute,
                Targets = [AudioTarget.Microphone],
            },
        ];
    }
}
