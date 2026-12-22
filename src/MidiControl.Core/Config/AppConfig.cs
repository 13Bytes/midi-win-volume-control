using MidiControl.Core.Audio;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Config;

public enum BindingAction
{
    /// <summary>Fader/knob sets the volume of the targets.</summary>
    Volume,

    /// <summary>Button press toggles mute. With several targets: if any is unmuted, mute all; otherwise unmute all.</summary>
    ToggleMute,

    /// <summary>Targets are muted except while the button is held (push-to-talk). Targets are muted when the engine starts.</summary>
    PushToTalk,

    /// <summary>Targets are muted while the button is held, unmuted on release (cough button).</summary>
    PushToMute,
}

public sealed class Binding
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>User-visible label, e.g. "Spotify fader".</summary>
    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>The physical control that triggers this binding.</summary>
    public MidiControlId Control { get; set; }

    public BindingAction Action { get; set; }

    /// <summary>What the binding controls. One control can drive several targets.</summary>
    public List<AudioTarget> Targets { get; set; } = [];

    /// <summary>Volume only: volume = value ^ CurveExponent. 1 = linear, 2 = "audio taper" (finer control at low volume).</summary>
    public double CurveExponent { get; set; } = 1.0;

    /// <summary>Volume only: reverse the fader direction.</summary>
    public bool Invert { get; set; }

    /// <summary>
    /// Volume only: for non-motorized faders. After the volume changed elsewhere, the fader is ignored
    /// until it is moved past the current volume, so the volume doesn't jump.
    /// </summary>
    public bool SoftTakeover { get; set; }

    /// <summary>
    /// Where to send feedback. Buttons: null means "the same control" (LED on the button itself).
    /// Volume: null means no feedback; set it to drive LED rings or motorized faders.
    /// </summary>
    public MidiControlId? FeedbackControl { get; set; }

    /// <summary>Buttons only: if true the LED is lit while the targets are muted; if false, lit while unmuted.</summary>
    public bool FeedbackOnWhenMuted { get; set; } = true;
}

public sealed class AppConfig
{
    public int Version { get; set; } = 1;

    public string? MidiInputDevice { get; set; }

    public string? MidiOutputDevice { get; set; }

    public bool StartWithWindows { get; set; }

    public List<Binding> Bindings { get; set; } = [];
}
