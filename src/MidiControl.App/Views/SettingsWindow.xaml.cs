using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MidiControl.App.ViewModels;

namespace MidiControl.App.Views;

public partial class SettingsWindow : Window
{
    private readonly MainViewModel _viewModel;

    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.ShowEditor = ShowEditor;
        viewModel.Confirm = message =>
            MessageBox.Show(this, message, "MidiControl", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        IsVisibleChanged += (_, _) => _viewModel.SetActive(IsVisible);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing only hides the window; the app keeps running in the tray.
        if (!App.IsShuttingDown)
        {
            e.Cancel = true;
            Hide();
        }

        base.OnClosing(e);
    }

    private bool ShowEditor(BindingEditorViewModel editor)
    {
        var dialog = new BindingEditorWindow(editor) { Owner = this };
        return dialog.ShowDialog() == true;
    }

    private void OnBindingDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListViewItem { DataContext: BindingItemViewModel row } && e.ChangedButton == MouseButton.Left)
        {
            // Don't treat double-clicking the enabled checkbox as "edit".
            if (e.OriginalSource is DependencyObject source && FindParent<CheckBox>(source) is not null)
            {
                return;
            }

            _viewModel.EditCommand.Execute(row);
            e.Handled = true;
        }
    }

    private static T? FindParent<T>(DependencyObject? d)
        where T : DependencyObject
    {
        while (d is not null and not ListViewItem)
        {
            if (d is T match)
            {
                return match;
            }

            d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }

        return null;
    }
}
