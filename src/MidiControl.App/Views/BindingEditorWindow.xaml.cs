using System.Windows;
using MidiControl.App.ViewModels;

namespace MidiControl.App.Views;

public partial class BindingEditorWindow : Window
{
    private readonly BindingEditorViewModel _viewModel;

    public BindingEditorWindow(BindingEditorViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Closed += (_, _) =>
        {
            _viewModel.Control.CancelLearning();
            _viewModel.Feedback.CancelLearning();
        };
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CanSave)
        {
            DialogResult = true;
        }
    }
}
