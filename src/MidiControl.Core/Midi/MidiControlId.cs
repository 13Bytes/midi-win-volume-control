namespace MidiControl.Core.Midi;

public enum MidiControlKind
{
    /// <summary>Control Change message. <see cref="MidiControlId.Number"/> is the CC number (0-127).</summary>
    ControlChange,

    /// <summary>Note On/Off message. <see cref="MidiControlId.Number"/> is the note number (0-127).</summary>
    Note,

    /// <summary>Pitch bend (14-bit, often used by motorized faders in Mackie Control mode). <see cref="MidiControlId.Number"/> is always 0.</summary>
    PitchBend,
}

/// <summary>
/// Identifies a physical control on a MIDI controller (a fader, knob or button).
/// </summary>
/// <param name="Kind">Message type the control sends.</param>
/// <param name="Channel">MIDI channel, zero-based (0-15).</param>
/// <param name="Number">CC or note number (0-127). 0 for pitch bend.</param>
public readonly record struct MidiControlId(MidiControlKind Kind, int Channel, int Number)
{
    public override string ToString() => Kind switch
    {
        MidiControlKind.ControlChange => $"CC {Number} (ch {Channel + 1})",
        MidiControlKind.Note => $"Note {Number} (ch {Channel + 1})",
        MidiControlKind.PitchBend => $"Pitch bend (ch {Channel + 1})",
        _ => $"{Kind} {Number} (ch {Channel + 1})",
    };
}
