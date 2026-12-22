using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Binding = MidiControl.Core.Config.Binding;
using System.Windows.Input;
using System.Windows.Threading;
using MidiControl.App.Services;
using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.App.ViewModels;

/// <summary>Edits a copy of a <see cref="Binding"/>; <see cref="BuildResult"/> produces the new binding.</summary>
public sealed class BindingEditorViewModel : ObservableObject, IDisposable
{
    private readonly AppHost _host;
    private readonly Binding _original;
    private readonly Dispatcher _dispatcher;
    private readonly bool _isNew;
    private string _name;
    private BindingAction _action;
    private bool _actionChosenByUser;
    private Option<double> _curve;
    private bool _invert;
    private bool _softTakeover;
    private bool _ledOnWhenMuted;
    private ButtonMode _buttonMode;
    private string _ledOnValue;
    private string _ledOffValue;
    private string _newAppName = "";

    public BindingEditorViewModel(AppHost host, Binding binding, bool isNew)
    {
        _host = host;
        _original = binding.Clone();
        _dispatcher = Dispatcher.CurrentDispatcher;
        _isNew = isNew;
        _name = binding.Name;
        _action = binding.Action;
        _actionChosenByUser = !isNew;
        _invert = binding.Invert;
        _softTakeover = binding.SoftTakeover;
        _ledOnWhenMuted = binding.FeedbackOnWhenMuted;
        _buttonMode = binding.ButtonMode;
        _ledOnValue = binding.FeedbackOnValue?.ToString() ?? "";
        _ledOffValue = binding.FeedbackOffValue?.ToString() ?? "";

        Title = isNew ? "Add binding" : "Edit binding";
        Actions = [.. Enum.GetValues<BindingAction>().Select(a => new Option<BindingAction>(a, Display.Action(a)))];

        Curves = [new(1.0, "Linear"), new(2.0, "Audio taper (finer control at low volume)")];
        _curve = Curves.FirstOrDefault(c => Math.Abs(c.Value - binding.CurveExponent) < 1e-9)
                 ?? new Option<double>(binding.CurveExponent, $"Custom (exponent {binding.CurveExponent:0.##})");
        if (!Curves.Contains(_curve))
        {
            Curves = [.. Curves, _curve];
        }

        Control = new ControlPickerViewModel(host.Engine, isNew ? null : binding.Control, allowNone: false) { NoneText = "Not set — click Learn" };
        Feedback = new ControlPickerViewModel(host.Engine, binding.FeedbackControl, allowNone: true);
        Control.Learned += OnControlLearned;
        Control.ValueChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ValidationMessage));
            OnPropertyChanged(nameof(CanSave));
        };
        Control.LearningStarted += (_, _) => Feedback.CancelLearning();
        Feedback.LearningStarted += (_, _) => Control.CancelLearning();
        UpdateFeedbackText();

        // Built-in targets, then running apps, then apps the binding refers to that aren't running.
        Targets.Add(TargetOptionViewModel.BuiltIn(AudioTarget.Master, "Master volume", "Default output device", "\uE767", 0));
        Targets.Add(TargetOptionViewModel.BuiltIn(AudioTarget.Microphone, "Microphone", "Default communications microphone", "\uE720", 1));
        Targets.Add(TargetOptionViewModel.BuiltIn(AudioTarget.FocusedApp, "Focused app", "Whichever app is in the foreground", "\uE8A7", 2));
        Targets.Add(TargetOptionViewModel.BuiltIn(AudioTarget.SystemSounds, "System sounds", "Windows notification sounds", "\uEA8F", 3));
        RefreshApps();
        foreach (var t in binding.Targets)
        {
            (Find(t) ?? AddApp(t))?.IsSelected = true;
        }

        foreach (var t in Targets)
        {
            t.PropertyChanged += OnTargetPropertyChanged;
        }

        TargetsView = CollectionViewSource.GetDefaultView(Targets);
        TargetsView.SortDescriptions.Add(new SortDescription(nameof(TargetOptionViewModel.SortGroup), ListSortDirection.Ascending));
        TargetsView.SortDescriptions.Add(new SortDescription(nameof(TargetOptionViewModel.SortIndex), ListSortDirection.Ascending));
        TargetsView.SortDescriptions.Add(new SortDescription(nameof(TargetOptionViewModel.Title), ListSortDirection.Ascending));

        AddAppCommand = new RelayCommand(AddTypedApp, () => AudioTarget.NormalizeProcessName(NewAppName) is not null);
        _host.Audio.AppsChanged += OnAppsChanged;
    }

    public string Title { get; }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    /// <summary>Shown as a watermark when <see cref="Name"/> is empty; used as the name if left empty.</summary>
    public string SuggestedName => SuggestName();

    public ControlPickerViewModel Control { get; }

    public ControlPickerViewModel Feedback { get; }

    public IReadOnlyList<Option<BindingAction>> Actions { get; }

    public BindingAction Action
    {
        get => _action;
        set
        {
            if (SetProperty(ref _action, value))
            {
                _actionChosenByUser = true;
                OnActionChanged();
            }
        }
    }

    public string ActionDescription => Display.ActionDescription(_action);

    public bool IsVolume => _action == BindingAction.Volume;

    public bool IsButton => !IsVolume;

    public string FeedbackLabel => IsVolume ? "Feedback control (LED ring / motorized fader)" : "LED";

    public IReadOnlyList<Option<double>> Curves { get; }

    public Option<double> Curve
    {
        get => _curve;
        set => SetProperty(ref _curve, value);
    }

    public bool Invert
    {
        get => _invert;
        set => SetProperty(ref _invert, value);
    }

    public bool SoftTakeover
    {
        get => _softTakeover;
        set => SetProperty(ref _softTakeover, value);
    }

    public bool LedOnWhenMuted
    {
        get => _ledOnWhenMuted;
        set => SetProperty(ref _ledOnWhenMuted, value);
    }

    public IReadOnlyList<Option<ButtonMode>> ButtonModes { get; } =
    [
        new(ButtonMode.Momentary, "Momentary (sends on press and on release)"),
        new(ButtonMode.Toggle, "Toggle (the controller switches on/off itself)"),
    ];

    public ButtonMode ButtonMode
    {
        get => _buttonMode;
        set => SetProperty(ref _buttonMode, value);
    }

    /// <summary>Raw LED "on" value as typed; empty = default (127).</summary>
    public string LedOnValue
    {
        get => _ledOnValue;
        set
        {
            if (SetProperty(ref _ledOnValue, value))
            {
                OnValidationChanged();
            }
        }
    }

    /// <summary>Raw LED "off" value as typed; empty = default (0).</summary>
    public string LedOffValue
    {
        get => _ledOffValue;
        set
        {
            if (SetProperty(ref _ledOffValue, value))
            {
                OnValidationChanged();
            }
        }
    }

    public ObservableCollection<TargetOptionViewModel> Targets { get; } = [];

    public ICollectionView TargetsView { get; }

    public string NewAppName
    {
        get => _newAppName;
        set => SetProperty(ref _newAppName, value);
    }

    public ICommand AddAppCommand { get; }

    /// <summary>Why the binding can't be saved yet, or empty.</summary>
    public string ValidationMessage =>
        !Control.HasValue ? "Choose a control: click Learn and move a fader or press a button."
        : !Targets.Any(t => t.IsSelected) ? "Select at least one target."
        : IsButton && (!TryParseLedValue(LedOnValue, out _) || !TryParseLedValue(LedOffValue, out _))
            ? "LED values must be whole numbers from 0 to 16383, or empty for the default."
        : "";

    public bool CanSave => ValidationMessage.Length == 0;

    public Binding BuildResult()
    {
        var b = _original.Clone();
        b.Name = string.IsNullOrWhiteSpace(Name) ? SuggestName() : Name.Trim();
        b.Control = Control.Value ?? b.Control;
        b.Action = Action;
        b.Targets = [.. Targets.Where(t => t.IsSelected).OrderBy(t => t.SortGroup).ThenBy(t => t.SortIndex).ThenBy(t => t.Title).Select(t => t.Target)];
        b.CurveExponent = Curve.Value;
        b.Invert = Invert;
        b.SoftTakeover = SoftTakeover;
        b.FeedbackControl = Feedback.Value;
        b.FeedbackOnWhenMuted = LedOnWhenMuted;
        b.ButtonMode = ButtonMode;
        b.FeedbackOnValue = TryParseLedValue(LedOnValue, out var on) ? on : null;
        b.FeedbackOffValue = TryParseLedValue(LedOffValue, out var off) ? off : null;
        return b;
    }

    /// <summary>Empty text is valid and means "default" (null).</summary>
    private static bool TryParseLedValue(string text, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (int.TryParse(text.Trim(), out var v) && v is >= 0 and <= 16383)
        {
            value = v;
            return true;
        }

        return false;
    }

    private void OnValidationChanged()
    {
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanSave));
    }

    public void Dispose()
    {
        _host.Audio.AppsChanged -= OnAppsChanged;
        Control.Dispose();
        Feedback.Dispose();
    }

    private void OnControlLearned(object? sender, MidiControlId id)
    {
        // Sensible defaults: notes are buttons; CC / pitch bend are usually faders (but CC buttons exist,
        // so only override a button action the user didn't pick explicitly).
        if (id.Kind == MidiControlKind.Note)
        {
            if (_action == BindingAction.Volume)
            {
                SetActionDefault(BindingAction.ToggleMute);
            }
        }
        else if (!_actionChosenByUser)
        {
            SetActionDefault(BindingAction.Volume);
        }
    }

    private void SetActionDefault(BindingAction action)
    {
        if (SetProperty(ref _action, action, nameof(Action)))
        {
            OnActionChanged();
        }
    }

    private void OnActionChanged()
    {
        OnPropertyChanged(nameof(ActionDescription));
        OnPropertyChanged(nameof(IsVolume));
        OnPropertyChanged(nameof(IsButton));
        OnPropertyChanged(nameof(FeedbackLabel));
        OnPropertyChanged(nameof(SuggestedName));
        OnValidationChanged();
        UpdateFeedbackText();
    }

    private void UpdateFeedbackText() =>
        Feedback.NoneText = IsVolume ? "None" : "Same button";

    private void OnTargetPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TargetOptionViewModel.IsSelected))
        {
            OnPropertyChanged(nameof(ValidationMessage));
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(SuggestedName));
        }
    }

    private void OnAppsChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(RefreshApps);

    private void RefreshApps()
    {
        var apps = _host.Problems.Try("audio-apps", "Could not list the apps playing audio", _host.Audio.GetAudioApps, []);
        var running = apps.GroupBy(a => a.ProcessName).ToDictionary(g => g.Key, g => g.First());
        foreach (var option in Targets.Where(t => t.IsApp).ToList())
        {
            if (running.Remove(option.Target.ProcessName!, out var app))
            {
                option.UpdateFrom(app);
            }
            else if (option.IsSelected || _original.Targets.Contains(option.Target))
            {
                option.MarkNotRunning();
            }
            else
            {
                option.PropertyChanged -= OnTargetPropertyChanged;
                Targets.Remove(option);
            }
        }

        foreach (var app in running.Values)
        {
            var option = TargetOptionViewModel.ForApp(app.ProcessName);
            option.UpdateFrom(app);
            Add(option);
        }
    }

    private TargetOptionViewModel? Find(AudioTarget target) => Targets.FirstOrDefault(t => t.Target == target);

    private TargetOptionViewModel? AddApp(AudioTarget target) =>
        target.Kind == AudioTargetKind.App && target.ProcessName is { } p ? Add(TargetOptionViewModel.ForApp(p)) : null;

    private TargetOptionViewModel Add(TargetOptionViewModel option)
    {
        if (TargetsView is not null)
        {
            // Constructor adds before TargetsView exists and subscribes in bulk afterwards.
            option.PropertyChanged += OnTargetPropertyChanged;
        }

        Targets.Add(option);
        return option;
    }

    private void AddTypedApp()
    {
        if (AudioTarget.NormalizeProcessName(NewAppName) is not { } name)
        {
            return;
        }

        var target = AudioTarget.App(name);
        (Find(target) ?? AddApp(target))!.IsSelected = true;
        NewAppName = "";
    }

    private string SuggestName()
    {
        var selected = Targets.Where(t => t.IsSelected).OrderBy(t => t.SortGroup).ThenBy(t => t.SortIndex).ThenBy(t => t.Title).ToList();
        var what = selected.Count switch
        {
            0 => "New binding",
            1 => selected[0].Title,
            _ => $"{selected[0].Title} + {selected.Count - 1}",
        };
        return IsVolume || selected.Count == 0 ? what : $"{what} {Display.Action(_action).ToLowerInvariant()}";
    }
}
