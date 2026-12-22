using MidiControl.Core.Config;

namespace MidiControl.App.Services;

public static class BindingExtensions
{
    // Note: the UI never mutates a Binding that has been handed to the mapping engine; it edits a copy
    // (Binding.Clone) and swaps it in instead.
    public static bool IsButtonAction(this BindingAction action) => action != BindingAction.Volume;
}
