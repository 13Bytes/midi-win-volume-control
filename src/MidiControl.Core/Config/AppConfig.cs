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

/// <summary>How a button-style control reports presses.</summary>
public enum ButtonMode
{
    /// <summary>Sends "on" when pressed and "off" when released (most buttons and pads).</summary>
    Momentary,

    /// <summary>
    /// Latching: the controller itself alternates "on" and "off" on successive presses (e.g. a Launchpad
    /// custom-mode pad set to Toggle). For <see cref="BindingAction.ToggleMute"/> every message counts as a press.
    /// </summary>
    Toggle,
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

    /// <summary>Buttons only: how the control reports presses.</summary>
    public ButtonMode ButtonMode { get; set; } = ButtonMode.Momentary;

    /// <summary>
    /// Buttons only: raw value sent to light the LED. Null = the maximum (127, or 16383 for pitch bend).
    /// Many controllers pick a colour from the value (Launchpad palette: 5 = red, 21 = green).
    /// </summary>
    public int? FeedbackOnValue { get; set; }

    /// <summary>Buttons only: raw value sent for the "off" LED state. Null = 0.</summary>
    public int? FeedbackOffValue { get; set; }

    /// <summary>Copy with its own <see cref="Targets"/> list (the other members are immutable values).</summary>
    public Binding Clone()
    {
        var copy = (Binding)MemberwiseClone();
        copy.Targets = [.. Targets ?? []];
        return copy;
    }
}

public sealed class AppConfig
{
    public int Version { get; set; } = 1;

    public string? MidiInputDevice { get; set; }

    public string? MidiOutputDevice { get; set; }

    public bool StartWithWindows { get; set; }

    /// <summary>Minimum level written to the log file. <c>--log-level=</c> on the command line overrides it.</summary>
    public LogLevel LogLevel { get; set; } = LogLevel.Info;

    public List<Binding> Bindings { get; set; } = [];
}
