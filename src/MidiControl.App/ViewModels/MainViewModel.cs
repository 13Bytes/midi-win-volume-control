using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Threading;
using MidiControl.App.Services;
using MidiControl.Core;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.App.ViewModels;

/// <summary>View model of the settings window. UI thread only; service events are marshalled onto the dispatcher.</summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan ActivityHighlight = TimeSpan.FromMilliseconds(350);

    private readonly AppHost _host;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _monitorTimer;
    private readonly ConcurrentDictionary<MidiControlId, long> _lastSeen = new();
    private object? _pendingEvent; // boxed MidiInputEvent, swapped atomically
    private volatile bool _active;
    private bool _suppressDeviceApply;
    private bool _deviceRefreshQueued;

    private IReadOnlyList<DeviceOption> _inputDevices = [DeviceOption.None];
    private IReadOnlyList<DeviceOption> _outputDevices = [DeviceOption.None];
    private DeviceOption? _selectedInput = DeviceOption.None;
    private DeviceOption? _selectedOutput = DeviceOption.None;
    private StatusText.Connection _inputConnection;
    private StatusText.Connection _outputConnection;
    private string _lastMessage = "Nothing received yet";
    private DateTime _lastMessageAt;
    private bool _hasRecentActivity;
    private BindingItemViewModel? _selectedBinding;
    private Dictionary<string, string> _appNames = [];

    public MainViewModel(AppHost host)
    {
        _host = host;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _monitorTimer = new DispatcherTimer(MonitorInterval, DispatcherPriority.Background, (_, _) => OnMonitorTick(), _dispatcher);
        _monitorTimer.Stop();

        AddCommand = new RelayCommand(Add);
        EditCommand = new RelayCommand(p => Edit(Row(p)), p => Row(p) is not null);
        DuplicateCommand = new RelayCommand(p => Duplicate(Row(p)), p => Row(p) is not null);
        DeleteCommand = new RelayCommand(p => Delete(Row(p)), p => Row(p) is not null);
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        DismissProblemCommand = new RelayCommand(p =>
        {
            if (p is Problem problem)
            {
                _host.Problems.Clear(problem.Key);
            }
        });
        OpenConfigFolderCommand = new RelayCommand(() => OpenInShell(Directory.CreateDirectory(Path.GetDirectoryName(_host.Store.Path)!).FullName));
        OpenLogCommand = new RelayCommand(() => OpenInShell(AppLog.FilePath), () => File.Exists(AppLog.FilePath));

        _host.Midi.ConnectionChanged += OnConnectionChanged;
        _host.Engine.MidiActivity += OnMidiActivity;
        _host.Audio.AppsChanged += OnAppsChanged;
        _host.BindingsChanged += OnBindingsChanged;
        _host.Problems.Changed += OnProblemsChanged;

        SyncRows();
        RefreshDevices();
    }

    /// <summary>Set by the view: shows the binding editor modally; returns true if the user saved.</summary>
    public Func<BindingEditorViewModel, bool>? ShowEditor { get; set; }

    /// <summary>Set by the view: asks a yes/no question.</summary>
    public Func<string, bool>? Confirm { get; set; }

    public bool IsDemo => _host.IsDemo;

    public string WindowTitle => IsDemo ? "MidiControl — demo mode" : "MidiControl";

    public ObservableCollection<Problem> Problems => _host.Problems.Problems;

    public bool HasProblems => Problems.Count > 0;

    public string ConfigPath => _host.Store.Path;

    // ---- MIDI devices ----

    public IReadOnlyList<DeviceOption> InputDevices
    {
        get => _inputDevices;
        private set => SetProperty(ref _inputDevices, value);
    }

    public IReadOnlyList<DeviceOption> OutputDevices
    {
        get => _outputDevices;
        private set => SetProperty(ref _outputDevices, value);
    }

    public DeviceOption? SelectedInput
    {
        get => _selectedInput;
        set
        {
            if (SetProperty(ref _selectedInput, value) && !_suppressDeviceApply && value is not null)
            {
                ApplyDevices();
            }
        }
    }

    public DeviceOption? SelectedOutput
    {
        get => _selectedOutput;
        set
        {
            if (SetProperty(ref _selectedOutput, value) && !_suppressDeviceApply && value is not null)
            {
                ApplyDevices();
            }
        }
    }

    public StatusText.Connection InputConnection
    {
        get => _inputConnection;
        private set
        {
            if (SetProperty(ref _inputConnection, value))
            {
                OnPropertyChanged(nameof(InputStatus));
            }
        }
    }

    public StatusText.Connection OutputConnection
    {
        get => _outputConnection;
        private set
        {
            if (SetProperty(ref _outputConnection, value))
            {
                OnPropertyChanged(nameof(OutputStatus));
            }
        }
    }

    public string InputStatus => StatusText.Describe(InputConnection);

    public string OutputStatus => OutputConnection == StatusText.Connection.NoDevice
        ? "No device selected (optional, for LED feedback)"
        : StatusText.Describe(OutputConnection);

    public string LastMessage
    {
        get => _lastMessage;
        private set => SetProperty(ref _lastMessage, value);
    }

    /// <summary>True while messages are arriving (drives the activity dot).</summary>
    public bool HasRecentActivity
    {
        get => _hasRecentActivity;
        private set => SetProperty(ref _hasRecentActivity, value);
    }

    public ICommand RefreshDevicesCommand { get; }

    // ---- Bindings ----

    public ObservableCollection<BindingItemViewModel> Bindings { get; } = [];

    public BindingItemViewModel? SelectedBinding
    {
        get => _selectedBinding;
        set => SetProperty(ref _selectedBinding, value);
    }

    public bool HasNoBindings => Bindings.Count == 0;

    public ICommand AddCommand { get; }

    public ICommand EditCommand { get; }

    public ICommand DuplicateCommand { get; }

    public ICommand DeleteCommand { get; }

    // ---- General ----

    public bool StartWithWindows
    {
        get
        {
            try
            {
                return _host.Startup.IsEnabled;
            }
            catch (Exception ex)
            {
                _host.Problems.Report("startup", "Could not read the \"Start with Windows\" setting", ex);
                return false;
            }
        }
        set
        {
            _host.SetStartWithWindows(value);
            OnPropertyChanged(); // reflect the actual registry state
        }
    }

    public IReadOnlyList<Option<LogLevel>> LogLevels { get; } =
    [
        new(LogLevel.Debug, "Debug (every MIDI message, LED and focus change)"),
        new(LogLevel.Info, "Info (default)"),
        new(LogLevel.Warning, "Warnings and errors"),
        new(LogLevel.Error, "Errors only"),
    ];

    public LogLevel LogLevel
    {
        get => AppLog.MinimumLevel;
        set
        {
            _host.SetLogLevel(value);
            OnPropertyChanged();
        }
    }

    public ICommand OpenConfigFolderCommand { get; }

    public ICommand OpenLogCommand { get; }

    public ICommand DismissProblemCommand { get; }

    /// <summary>Called by the view when the window is shown/hidden: the live monitor only runs while visible.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active)
        {
            RefreshDevices();
            RefreshAppNames();
            OnPropertyChanged(nameof(StartWithWindows));
            _monitorTimer.Start();
        }
        else
        {
            _monitorTimer.Stop();
            _lastSeen.Clear();
            foreach (var row in Bindings)
            {
                row.IsActive = false;
            }
        }
    }

    public void Dispose()
    {
        _monitorTimer.Stop();
        _host.Midi.ConnectionChanged -= OnConnectionChanged;
        _host.Engine.MidiActivity -= OnMidiActivity;
        _host.Audio.AppsChanged -= OnAppsChanged;
        _host.BindingsChanged -= OnBindingsChanged;
        _host.Problems.Changed -= OnProblemsChanged;
    }

    // ---- Event handlers (any thread) ----

    private void OnMidiActivity(object? sender, MidiInputEvent e)
    {
        if (!_active)
        {
            return;
        }

        // Cheap, lock-free: the UI picks up the latest message on its own timer (throttled).
        Interlocked.Exchange(ref _pendingEvent, e);
        _lastSeen[e.Control] = Environment.TickCount64;
    }

    private void OnConnectionChanged(object? sender, EventArgs e)
    {
        // Coalesce bursts (e.g. a device enumerating several ports).
        _dispatcher.BeginInvoke(() =>
        {
            if (_deviceRefreshQueued)
            {
                return;
            }

            _deviceRefreshQueued = true;
            _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _deviceRefreshQueued = false;
                RefreshDevices();
            });
        });
    }

    private void OnAppsChanged(object? sender, EventArgs e)
    {
        if (_active)
        {
            _dispatcher.BeginInvoke(RefreshAppNames);
        }
    }

    private void OnBindingsChanged(object? sender, EventArgs e) => SyncRows();

    private void OnProblemsChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(HasProblems));

    private void OnMonitorTick()
    {
        var now = Environment.TickCount64;
        if (Interlocked.Exchange(ref _pendingEvent, null) is MidiInputEvent e)
        {
            LastMessage = Display.MidiEvent(e);
            _lastMessageAt = DateTime.UtcNow;
        }

        HasRecentActivity = DateTime.UtcNow - _lastMessageAt < ActivityHighlight;
        foreach (var row in Bindings)
        {
            row.IsActive = _lastSeen.TryGetValue(row.Binding.Control, out var seen) && now - seen < ActivityHighlight.TotalMilliseconds;
        }
    }

    // ---- MIDI devices ----

    private void RefreshDevices()
    {
        var inputs = _host.Problems.Try("midi-list", "Could not list the MIDI devices", _host.Midi.GetInputDeviceNames, []);
        var outputs = _host.Problems.Try("midi-list", "Could not list the MIDI devices", _host.Midi.GetOutputDeviceNames, []);
        var config = _host.Config;

        _suppressDeviceApply = true;
        try
        {
            InputDevices = DeviceOption.Build(inputs, config.MidiInputDevice);
            OutputDevices = DeviceOption.Build(outputs, config.MidiOutputDevice);
            SelectedInput = InputDevices.First(d => d.Name == config.MidiInputDevice);
            SelectedOutput = OutputDevices.First(d => d.Name == config.MidiOutputDevice);
        }
        finally
        {
            _suppressDeviceApply = false;
        }

        InputConnection = StatusText.InputState(_host.Midi);
        OutputConnection = StatusText.OutputState(_host.Midi);
    }

    private void ApplyDevices()
    {
        _host.SelectDevices(SelectedInput?.Name, SelectedOutput?.Name);

        // Rebuild the lists outside of the ComboBox selection change (drops stale "(disconnected)" entries).
        _dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshDevices);
    }

    // ---- Bindings ----

    private static BindingItemViewModel? Row(object? parameter) => parameter as BindingItemViewModel;

    private void RefreshAppNames()
    {
        var apps = _host.Problems.Try("audio-apps", "Could not list the apps playing audio", _host.Audio.GetAudioApps, []);
        foreach (var app in apps)
        {
            _appNames[app.ProcessName] = app.DisplayName; // remembered even after the app exits
        }

        SyncRows();
    }

    /// <summary>Makes the rows match the config's bindings (by Id), updating rows in place to keep selection and scroll.</summary>
    private void SyncRows()
    {
        var bindings = _host.Config.Bindings;
        var ids = bindings.Select(b => b.Id).ToHashSet();
        foreach (var stale in Bindings.Where(r => !ids.Contains(r.Id)).ToList())
        {
            Bindings.Remove(stale);
        }

        for (var i = 0; i < bindings.Count; i++)
        {
            var b = bindings[i];
            var existing = Bindings.FirstOrDefault(r => r.Id == b.Id);
            if (existing is null)
            {
                Bindings.Insert(i, new BindingItemViewModel(b, _appNames, SetEnabled));
                continue;
            }

            existing.Update(b, _appNames);
            var index = Bindings.IndexOf(existing);
            if (index != i)
            {
                Bindings.Move(index, i);
            }
        }

        OnPropertyChanged(nameof(HasNoBindings));
    }

    private void Add()
    {
        var binding = new Binding { Action = BindingAction.Volume };
        if (RunEditor(binding, isNew: true) is { } result)
        {
            _host.SetBindings([.. _host.Config.Bindings, result]);
            SelectedBinding = Bindings.FirstOrDefault(r => r.Id == result.Id);
        }
    }

    private void Edit(BindingItemViewModel? row)
    {
        if (row is not null && RunEditor(row.Binding, isNew: false) is { } result)
        {
            _host.SetBindings(_host.Config.Bindings.Select(b => b.Id == result.Id ? result : b));
        }
    }

    private void Duplicate(BindingItemViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        var copy = row.Binding.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = $"{row.Name} (copy)";
        var list = _host.Config.Bindings.ToList();
        list.Insert(list.FindIndex(b => b.Id == row.Id) + 1, copy);
        _host.SetBindings(list);
        SelectedBinding = Bindings.FirstOrDefault(r => r.Id == copy.Id);
    }

    private void Delete(BindingItemViewModel? row)
    {
        if (row is null || Confirm?.Invoke($"Delete the binding \"{row.Name}\"?") == false)
        {
            return;
        }

        var index = Bindings.IndexOf(row);
        _host.SetBindings(_host.Config.Bindings.Where(b => b.Id != row.Id));
        SelectedBinding = Bindings.Count == 0 ? null : Bindings[Math.Min(index, Bindings.Count - 1)];
    }

    private void SetEnabled(BindingItemViewModel row, bool enabled) =>
        _host.SetBindings(_host.Config.Bindings.Select(b =>
        {
            if (b.Id != row.Id)
            {
                return b;
            }

            var copy = b.Clone();
            copy.Enabled = enabled;
            return copy;
        }));

    private Binding? RunEditor(Binding binding, bool isNew)
    {
        if (ShowEditor is null)
        {
            return null;
        }

        using var editor = new BindingEditorViewModel(_host, binding, isNew);
        return ShowEditor(editor) ? editor.BuildResult() : null;
    }

    private static void OpenInShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not open {path}", ex);
        }
    }
}
