using MidiControl.Core.Config;

namespace MidiControl.App.ViewModels;

/// <summary>A row of the bindings list. Wraps an immutable snapshot of a <see cref="Binding"/> (replaced on every change).</summary>
public sealed class BindingItemViewModel(Binding binding, IReadOnlyDictionary<string, string> appNames, Action<BindingItemViewModel, bool> setEnabled)
    : ObservableObject
{
    private bool _isActive;
    private IReadOnlyDictionary<string, string> _appNames = appNames;

    public Binding Binding { get; private set; } = binding;

    public Guid Id => Binding.Id;

    public string Name => string.IsNullOrWhiteSpace(Binding.Name) ? "(unnamed)" : Binding.Name;

    public string Control => Binding.Control.ToString();

    public string Action => Display.Action(Binding.Action);

    public string Targets => Display.Targets(Binding.Targets, _appNames);

    public bool IsEnabled
    {
        get => Binding.Enabled;
        set
        {
            if (value != Binding.Enabled)
            {
                setEnabled(this, value);
            }
        }
    }

    /// <summary>True briefly after its control sent a message (live activity indicator).</summary>
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public void Update(Binding binding, IReadOnlyDictionary<string, string> appNames)
    {
        Binding = binding;
        _appNames = appNames;
        OnPropertyChanged(string.Empty); // all properties
    }
}
