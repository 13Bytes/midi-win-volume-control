using MidiControl.Core.Config;

namespace MidiControl.App.Services;

public static class BindingExtensions
{
    /// <summary>
    /// Deep copy. The UI never mutates a <see cref="Binding"/> that has been handed to the mapping engine
    /// (the engine may read it on another thread); it edits a copy and swaps it in instead.
    /// </summary>
    public static Binding Clone(this Binding b) => new()
    {
        Id = b.Id,
        Name = b.Name,
        Enabled = b.Enabled,
        Control = b.Control,
        Action = b.Action,
        Targets = [.. b.Targets],
        CurveExponent = b.CurveExponent,
        Invert = b.Invert,
        SoftTakeover = b.SoftTakeover,
        FeedbackControl = b.FeedbackControl,
        FeedbackOnWhenMuted = b.FeedbackOnWhenMuted,
    };

    public static bool IsButtonAction(this BindingAction action) => action != BindingAction.Volume;
}
