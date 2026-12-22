using System.Windows.Controls;

namespace MidiControl.App.Views;

/// <summary>Shows a <see cref="ViewModels.ControlPickerViewModel"/>: current control, Learn/Cancel, optional Clear, manual entry.</summary>
public partial class ControlPicker : UserControl
{
    public ControlPicker() => InitializeComponent();
}
