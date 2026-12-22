using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.App.ViewModels;

/// <summary>User-facing names for model values.</summary>
public static class Display
{
    public static string Action(BindingAction action) => action switch
    {
        BindingAction.Volume => "Volume",
        BindingAction.ToggleMute => "Toggle mute",
        BindingAction.PushToTalk => "Push to talk",
        BindingAction.PushToMute => "Push to mute",
        _ => action.ToString(),
    };

    public static string ActionDescription(BindingAction action) => action switch
    {
        BindingAction.Volume => "A fader or knob sets the volume of the targets.",
        BindingAction.ToggleMute => "Each press toggles mute. With several targets: if any is unmuted, all are muted; otherwise all are unmuted.",
        BindingAction.PushToTalk => "The targets stay muted, except while the button is held down.",
        BindingAction.PushToMute => "The targets are muted while the button is held down (cough button).",
        _ => "",
    };

    /// <param name="appNames">Optional process name → friendly name lookup.</param>
    public static string Target(AudioTarget target, IReadOnlyDictionary<string, string>? appNames = null) =>
        target.Kind == AudioTargetKind.App && target.ProcessName is { } p && appNames?.TryGetValue(p, out var name) == true
            ? name
            : target.ToString();

    public static string Targets(IEnumerable<AudioTarget> targets, IReadOnlyDictionary<string, string>? appNames = null)
    {
        var names = targets.Select(t => Target(t, appNames)).ToList();
        return names.Count == 0 ? "(no targets)" : string.Join(", ", names);
    }

    public static string MidiEvent(MidiInputEvent e) => e.Control.Kind switch
    {
        MidiControlKind.Note => e.RawValue > 0 ? $"{e.Control} on, velocity {e.RawValue}" : $"{e.Control} off",
        _ => $"{e.Control} = {e.RawValue}",
    };

    public static string ControlKind(MidiControlKind kind) => kind switch
    {
        MidiControlKind.ControlChange => "Control change (CC)",
        MidiControlKind.Note => "Note",
        MidiControlKind.PitchBend => "Pitch bend",
        _ => kind.ToString(),
    };
}

/// <summary>A value with a display name, for ComboBoxes.</summary>
public sealed record Option<T>(T Value, string Name)
{
    public override string ToString() => Name;
}
