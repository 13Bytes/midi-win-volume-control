using System.Windows.Media;
using MidiControl.App.Services;
using MidiControl.Core.Audio;

namespace MidiControl.App.ViewModels;

/// <summary>One selectable target in the binding editor.</summary>
public sealed class TargetOptionViewModel : ObservableObject
{
    private bool _isSelected;
    private string _title;
    private string _subtitle = "";
    private bool _isRunning;
    private string? _exePath;

    private TargetOptionViewModel(AudioTarget target, string title, string glyph, int sortGroup)
    {
        Target = target;
        _title = title;
        Glyph = glyph;
        SortGroup = sortGroup;
    }

    public AudioTarget Target { get; }

    /// <summary>0 = built-in targets (fixed order), 1 = apps (alphabetical).</summary>
    public int SortGroup { get; }

    /// <summary>Order within the built-in group.</summary>
    public int SortIndex { get; init; }

    /// <summary>Segoe Fluent Icons glyph shown when there is no app icon.</summary>
    public string Glyph { get; }

    public bool IsApp => Target.Kind == AudioTargetKind.App;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set => SetProperty(ref _isRunning, value);
    }

    public ImageSource? Icon => AppIconCache.Get(_exePath);

    public static TargetOptionViewModel BuiltIn(AudioTarget target, string title, string subtitle, string glyph, int index) =>
        new(target, title, glyph, 0) { Subtitle = subtitle, IsRunning = true, SortIndex = index };

    public static TargetOptionViewModel ForApp(string processName)
    {
        var vm = new TargetOptionViewModel(AudioTarget.App(processName), processName, "\uE71D", 1);
        vm.MarkNotRunning();
        return vm;
    }

    public void UpdateFrom(AudioAppInfo app)
    {
        Title = app.DisplayName;
        Subtitle = $"{app.ProcessName}.exe";
        IsRunning = true;
        if (app.ExecutablePath != _exePath)
        {
            _exePath = app.ExecutablePath;
            OnPropertyChanged(nameof(Icon));
        }
    }

    public void MarkNotRunning()
    {
        IsRunning = false;
        Subtitle = $"{Target.ProcessName}.exe · not running";
    }
}
