namespace MidiControl.Core.Midi;

/// <summary>
/// A normalized message received from the MIDI controller.
/// </summary>
/// <param name="Control">Which control produced the message.</param>
/// <param name="RawValue">
/// Raw value: CC value (0-127), note velocity (0-127, 0 for Note Off),
/// or pitch bend value (0-16383).
/// </param>
/// <param name="Value">
/// Normalized value in [0, 1]: CC = raw/127, pitch bend = raw/16383,
/// Note On with velocity &gt; 0 = 1.0, Note Off (or Note On velocity 0) = 0.0.
/// </param>
public readonly record struct MidiInputEvent(MidiControlId Control, int RawValue, double Value)
{
    /// <summary>For button-style handling: a value of 0.5 or higher counts as "pressed".</summary>
    public bool IsPressed => Value >= 0.5;
}
