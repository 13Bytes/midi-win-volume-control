using System.Windows.Input;
using MidiControl.Core;
using MidiControl.Core.Mapping;
using MidiControl.Core.Midi;

namespace MidiControl.App.ViewModels;

/// <summary>
/// Picks a MIDI control, either by "MIDI learn" (engine.LearnAsync, with cancel and timeout) or by entering
/// type / channel / number manually.
/// </summary>
public sealed class ControlPickerViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan LearnTimeout = TimeSpan.FromSeconds(20);

    private readonly IMappingEngine _engine;
    private MidiControlId? _value;
    private string _noneText = "Not set";
    private bool _isLearning;
    private string _learnStatus = "";
    private CancellationTokenSource? _learnCts;
    private bool _userCancelled;

    // Manual entry fields (kept even while Value is null, so typing restores sensible values).
    private MidiControlKind _kind = MidiControlKind.ControlChange;
    private int _channel = 1;
    private int _number;

    public ControlPickerViewModel(IMappingEngine engine, MidiControlId? initial, bool allowNone)
    {
        _engine = engine;
        AllowNone = allowNone;
        LearnCommand = new RelayCommand(StartLearning, () => !IsLearning);
        CancelLearnCommand = new RelayCommand(CancelLearning, () => IsLearning);
        ClearCommand = new RelayCommand(() => Value = null, () => AllowNone && HasValue);
        Value = initial;
    }

    /// <summary>Raised (on the UI thread) when a control was learned.</summary>
    public event EventHandler<MidiControlId>? Learned;

    /// <summary>Raised whenever <see cref="Value"/> changes.</summary>
    public event EventHandler? ValueChanged;

    /// <summary>Another picker started learning: cancel ours (only one learn at a time).</summary>
    public event EventHandler? LearningStarted;

    public bool AllowNone { get; }

    public ICommand LearnCommand { get; }

    public ICommand CancelLearnCommand { get; }

    public ICommand ClearCommand { get; }

    public IReadOnlyList<Option<MidiControlKind>> Kinds { get; } =
        [.. Enum.GetValues<MidiControlKind>().Select(k => new Option<MidiControlKind>(k, Display.ControlKind(k)))];

    public MidiControlId? Value
    {
        get => _value;
        set
        {
            if (!SetProperty(ref _value, value))
            {
                return;
            }

            if (value is { } v)
            {
                _kind = v.Kind;
                _channel = v.Channel + 1;
                _number = v.Number;
                OnPropertyChanged(nameof(ManualKind));
                OnPropertyChanged(nameof(ManualChannel));
                OnPropertyChanged(nameof(ManualNumber));
                OnPropertyChanged(nameof(IsNumberEditable));
            }

            OnPropertyChanged(nameof(HasValue));
            OnPropertyChanged(nameof(DisplayText));
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool HasValue => _value.HasValue;

    /// <summary>What "no value" means in context, e.g. "None" or "Same button".</summary>
    public string NoneText
    {
        get => _noneText;
        set
        {
            if (SetProperty(ref _noneText, value))
            {
                OnPropertyChanged(nameof(DisplayText));
            }
        }
    }

    public string DisplayText => IsLearning ? "Move a fader or press a button…" : _value?.ToString() ?? NoneText;

    public bool IsLearning
    {
        get => _isLearning;
        private set
        {
            if (SetProperty(ref _isLearning, value))
            {
                OnPropertyChanged(nameof(DisplayText));
                RelayCommand.Refresh();
            }
        }
    }

    /// <summary>Result of the last learn attempt when it didn't succeed (timeout, error); empty otherwise.</summary>
    public string LearnStatus
    {
        get => _learnStatus;
        private set => SetProperty(ref _learnStatus, value);
    }

    public MidiControlKind ManualKind
    {
        get => _kind;
        set
        {
            if (_kind != value)
            {
                _kind = value;
                if (value == MidiControlKind.PitchBend)
                {
                    _number = 0;
                }

                ApplyManual();
            }
        }
    }

    public int ManualChannel
    {
        get => _channel;
        set
        {
            _channel = Math.Clamp(value, 1, 16);
            ApplyManual();
        }
    }

    public int ManualNumber
    {
        get => _number;
        set
        {
            _number = _kind == MidiControlKind.PitchBend ? 0 : Math.Clamp(value, 0, 127);
            ApplyManual();
        }
    }

    public bool IsNumberEditable => _kind != MidiControlKind.PitchBend;

    public void CancelLearning()
    {
        if (_learnCts is { } cts)
        {
            _userCancelled = true;
            cts.Cancel();
        }
    }

    public void Dispose() => CancelLearning();

    private void ApplyManual()
    {
        Value = new MidiControlId(_kind, _channel - 1, _number);
        OnPropertyChanged(nameof(ManualKind));
        OnPropertyChanged(nameof(ManualChannel));
        OnPropertyChanged(nameof(ManualNumber));
        OnPropertyChanged(nameof(IsNumberEditable));
    }

    private async void StartLearning()
    {
        if (IsLearning)
        {
            return;
        }

        LearningStarted?.Invoke(this, EventArgs.Empty);
        using var cts = new CancellationTokenSource(LearnTimeout);
        _learnCts = cts;
        _userCancelled = false;
        LearnStatus = "";
        IsLearning = true;
        try
        {
            var learned = await _engine.LearnAsync(cts.Token);
            IsLearning = false;
            Value = learned;
            Learned?.Invoke(this, learned);
        }
        catch (OperationCanceledException)
        {
            LearnStatus = _userCancelled ? "" : $"No MIDI message received within {LearnTimeout.TotalSeconds:0} seconds.";
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI learn failed", ex);
            LearnStatus = ex is NotImplementedException ? "MIDI learn failed: not implemented yet." : $"MIDI learn failed: {ex.Message}";
        }
        finally
        {
            _learnCts = null;
            IsLearning = false;
        }
    }
}
