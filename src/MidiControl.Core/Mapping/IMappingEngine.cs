using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Mapping;

/// <summary>
/// Connects MIDI input to audio actions according to the configured <see cref="Binding"/>s,
/// and sends LED/fader feedback back to the controller.
/// </summary>
public interface IMappingEngine : IDisposable
{
    /// <summary>Starts processing MIDI messages. Applies initial state (e.g. mutes push-to-talk targets) and syncs all feedback LEDs.</summary>
    void Start();

    /// <summary>Replaces the active bindings (thread-safe; the list is copied). Re-syncs feedback LEDs.</summary>
    void UpdateBindings(IReadOnlyList<Binding> bindings);

    /// <summary>
    /// "MIDI learn": completes with the next control that is moved or pressed (Note Off / release messages are ignored).
    /// While learning, incoming messages are not applied to any binding. Cancel via the token.
    /// </summary>
    Task<MidiControlId> LearnAsync(CancellationToken cancellationToken = default);

    /// <summary>Raised for every incoming MIDI message (for a live monitor in the UI). May be raised on any thread.</summary>
    event EventHandler<MidiInputEvent>? MidiActivity;
}
