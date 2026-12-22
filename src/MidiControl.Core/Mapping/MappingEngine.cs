using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Mapping;

/// <summary>
/// Applies MIDI input to audio according to the bindings and drives LED / motorized-fader feedback.
/// <para>
/// Threading: event handlers (MIDI callback thread, audio notification threads) never call into the audio
/// service; they only post work to a single background worker. All per-binding state (soft takeover,
/// last feedback values, ...) is owned by that worker, so it needs no locking.
/// Fader messages are coalesced per binding (only the newest pending value is applied); button messages
/// are queued in order and never dropped.
/// </para>
/// </summary>
public sealed class MappingEngine : IMappingEngine
{
    /// <summary>Soft takeover engages when the fader is this close (in fader space) to the current volume.</summary>
    internal const double TakeoverTolerance = 0.03;

    /// <summary>Volume feedback for a binding is suppressed for this long after its own fader moved.</summary>
    internal static readonly TimeSpan FeedbackHoldOff = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan ErrorLogInterval = TimeSpan.FromSeconds(10);

    private readonly IMidiService _midi;
    private readonly IAudioService _audio;
    private readonly TimeProvider _time;
    private readonly SerialWorker _worker;

    // Guards per-binding pending fader values and pending audio state changes (coalescing).
    private readonly Lock _pendingGate = new();
    private readonly Dictionary<AudioTarget, bool> _pendingStateChanges = []; // target -> any change was external
    private bool _stateFlushQueued;

    private readonly Lock _learnGate = new();
    private TaskCompletionSource<MidiControlId>? _learn;
    private MidiControlId? _swallowReleaseOf;

    private readonly Lock _errorLogGate = new();
    private readonly Dictionary<string, long> _lastErrorLog = [];

    private volatile Snapshot _snapshot = Snapshot.Empty;
    private int _started;
    private int _disposed;

    // Worker-thread only.
    private readonly Dictionary<MidiControlId, int> _lastSent = [];

    public MappingEngine(IMidiService midi, IAudioService audio, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(midi);
        ArgumentNullException.ThrowIfNull(audio);
        _midi = midi;
        _audio = audio;
        _time = timeProvider ?? TimeProvider.System;
        _worker = new SerialWorker("MidiControl mapping worker");

        _midi.MessageReceived += OnMidiMessage;
        _midi.ConnectionChanged += OnMidiConnectionChanged;
        _audio.StateChanged += OnAudioStateChanged;
    }

    public event EventHandler<MidiInputEvent>? MidiActivity;

    private bool IsStarted => Volatile.Read(ref _started) != 0;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _worker.Post(ApplyInitialStateAndSync);
    }

    public void UpdateBindings(IReadOnlyList<Binding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (IsDisposed)
        {
            return;
        }

        var runtimes = new List<BindingRuntime>();
        foreach (var b in bindings)
        {
            if (b is { Enabled: true })
            {
                runtimes.Add(new BindingRuntime(Clone(b)));
            }
        }

        var old = Interlocked.Exchange(ref _snapshot, new Snapshot([.. runtimes]));
        foreach (var rt in old.All)
        {
            rt.Retired = true;
        }

        if (IsStarted)
        {
            _worker.Post(ApplyInitialStateAndSync);
        }
    }

    public Task<MidiControlId> LearnAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<MidiControlId>(cancellationToken);
        }

        var tcs = new TaskCompletionSource<MidiControlId>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<MidiControlId>? previous;
        lock (_learnGate)
        {
            previous = _learn;
            _learn = tcs;
            _swallowReleaseOf = null;
        }

        previous?.TrySetCanceled();

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(() =>
            {
                lock (_learnGate)
                {
                    if (_learn == tcs)
                    {
                        _learn = null;
                    }
                }

                tcs.TrySetCanceled(cancellationToken);
            });

            // Dispose the registration outside any lock once the learn finishes, whichever way.
            _ = tcs.Task.ContinueWith(
                static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                registration,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return tcs.Task;
    }

    /// <summary>Test hook: completes when every queued work item has been processed.</summary>
    internal Task WhenIdleAsync() => _worker.WhenIdleAsync();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _midi.MessageReceived -= OnMidiMessage;
            _midi.ConnectionChanged -= OnMidiConnectionChanged;
            _audio.StateChanged -= OnAudioStateChanged;
        }
        catch (Exception ex)
        {
            AppLog.Warn("MappingEngine: failed to unsubscribe from events", ex);
        }

        TaskCompletionSource<MidiControlId>? learn;
        lock (_learnGate)
        {
            learn = _learn;
            _learn = null;
        }

        learn?.TrySetCanceled();
        _worker.Dispose();
    }

    // ---------------------------------------------------------------- event handlers (any thread)

    private void OnMidiMessage(object? sender, MidiInputEvent e)
    {
        if (IsDisposed)
        {
            return;
        }

        if (AppLog.IsEnabled(LogLevel.Debug))
        {
            AppLog.Debug($"MIDI in: {e.Control} = {e.RawValue}");
        }

        try
        {
            MidiActivity?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            LogThrottled("MidiActivity handler", ex);
        }

        if (ConsumedByLearn(e) || !IsStarted)
        {
            return;
        }

        if (!_snapshot.ByControl.TryGetValue(e.Control, out var targets))
        {
            return;
        }

        foreach (var rt in targets)
        {
            if (rt.Binding.Action == BindingAction.Volume)
            {
                QueueVolume(rt, e.Value);
            }
            else
            {
                var pressed = e.IsPressed;
                _worker.Post(() => ApplyButton(rt, pressed));
            }
        }
    }

    private static bool IsRelease(MidiInputEvent e) => e.Control.Kind == MidiControlKind.Note && e.Value <= 0;

    /// <summary>Returns true if the message was consumed by MIDI learn and must not be applied.</summary>
    private bool ConsumedByLearn(MidiInputEvent e)
    {
        TaskCompletionSource<MidiControlId> learn;
        lock (_learnGate)
        {
            if (_learn is null)
            {
                // After learning a note button, swallow its release so it doesn't trigger a binding.
                if (_swallowReleaseOf is { } swallow && swallow == e.Control)
                {
                    _swallowReleaseOf = null;
                    return IsRelease(e);
                }

                return false;
            }

            if (IsRelease(e))
            {
                return true;
            }

            learn = _learn;
            _learn = null;
            _swallowReleaseOf = e.Control.Kind == MidiControlKind.Note ? e.Control : null;
        }

        learn.TrySetResult(e.Control);
        return true;
    }

    private void QueueVolume(BindingRuntime rt, double value)
    {
        lock (_pendingGate)
        {
            rt.PendingValue = value;
            if (rt.VolumeQueued)
            {
                return; // Coalesced into the already-queued item.
            }

            rt.VolumeQueued = true;
        }

        _worker.Post(() => ApplyVolume(rt));
    }

    private void OnAudioStateChanged(object? sender, AudioTargetStateChangedEventArgs e)
    {
        if (IsDisposed || !IsStarted || e?.Target is null)
        {
            return;
        }

        lock (_pendingGate)
        {
            _pendingStateChanges[e.Target] = e.IsExternal || _pendingStateChanges.GetValueOrDefault(e.Target);
            if (_stateFlushQueued)
            {
                return;
            }

            _stateFlushQueued = true;
        }

        _worker.Post(FlushStateChanges);
    }

    private void OnMidiConnectionChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsStarted)
        {
            return;
        }

        bool connected;
        try
        {
            connected = _midi.IsOutputConnected;
        }
        catch (Exception ex)
        {
            LogThrottled("IsOutputConnected", ex);
            return;
        }

        if (connected)
        {
            _worker.Post(() => FullSync(_snapshot));
        }
    }

    // ---------------------------------------------------------------- worker thread

    private void ApplyInitialStateAndSync()
    {
        var snapshot = _snapshot;
        foreach (var rt in snapshot.All)
        {
            if (rt.Binding.Action == BindingAction.PushToTalk)
            {
                foreach (var target in rt.Binding.Targets)
                {
                    SafeSetMute(target, true);
                }
            }
        }

        FullSync(snapshot);
    }

    private void FullSync(Snapshot snapshot)
    {
        foreach (var rt in snapshot.All)
        {
            SendFeedback(rt, force: true);
        }
    }

    private void ApplyVolume(BindingRuntime rt)
    {
        double value;
        lock (_pendingGate)
        {
            value = VolumeCurve.Clamp01(rt.PendingValue);
            rt.VolumeQueued = false;
        }

        if (rt.Retired || IsDisposed)
        {
            return;
        }

        var binding = rt.Binding;
        rt.LastInputTimestamp = _time.GetTimestamp();

        if (binding.SoftTakeover && !rt.Engaged)
        {
            rt.Engaged = ShouldEngage(rt, value);
        }

        rt.LastFaderValue = value;
        if (binding.SoftTakeover && !rt.Engaged)
        {
            return;
        }

        var volume = VolumeCurve.ToVolume(value, binding);
        foreach (var target in binding.Targets)
        {
            SafeSetVolume(target, volume);
        }
    }

    private bool ShouldEngage(BindingRuntime rt, double value)
    {
        var current = FirstExistingVolume(rt.Binding);
        if (current is null)
        {
            return true; // Nothing to jump from.
        }

        var currentFader = VolumeCurve.ToFader(current.Value, rt.Binding);
        if (Math.Abs(value - currentFader) <= TakeoverTolerance)
        {
            return true;
        }

        // Crossed the current volume since the previous message?
        return rt.LastFaderValue is { } previous && Math.Sign(previous - currentFader) != Math.Sign(value - currentFader);
    }

    private void ApplyButton(BindingRuntime rt, bool pressed)
    {
        if (rt.Retired || IsDisposed)
        {
            return;
        }

        var binding = rt.Binding;
        bool mute;
        switch (binding.Action)
        {
            case BindingAction.ToggleMute:
                // Momentary buttons: act on press only. Toggle (latching) controls send on/off on alternate
                // presses, so every message is a press.
                if (!pressed && binding.ButtonMode == ButtonMode.Momentary)
                {
                    // The controller may have changed the LED itself on release (pads that light while held):
                    // restore the LED to the real state.
                    SendFeedback(rt, force: true);
                    return;
                }

                // Any (existing) target unmuted -> mute all; otherwise unmute all.
                mute = false;
                foreach (var target in binding.Targets)
                {
                    if (SafeGetMute(target) == false)
                    {
                        mute = true;
                        break;
                    }
                }

                break;
            case BindingAction.PushToTalk:
                mute = !pressed;
                break;
            case BindingAction.PushToMute:
                mute = pressed;
                break;
            default:
                return;
        }

        foreach (var target in binding.Targets)
        {
            SafeSetMute(target, mute);
        }

        AppLog.Debug($"Button '{binding.Name}' ({binding.Control}, {(pressed ? "on" : "off")}): {(mute ? "mute" : "unmute")} {string.Join(", ", binding.Targets)}");

        // Refresh feedback right away for this binding and any other binding that shares a target, rather than
        // waiting for StateChanged. This binding's LED is always re-sent: many controllers change a pad's LED
        // themselves when it's pressed, so the value we last sent may no longer be what the pad shows.
        foreach (var other in _snapshot.All)
        {
            if (other == rt || SharesTarget(other.Binding, binding))
            {
                SendFeedback(other, force: other == rt);
            }
        }
    }

    private static bool SharesTarget(Binding a, Binding b)
    {
        foreach (var t in a.Targets)
        {
            if (b.Targets.Contains(t))
            {
                return true;
            }
        }

        return false;
    }

    private void FlushStateChanges()
    {
        KeyValuePair<AudioTarget, bool>[] changes;
        lock (_pendingGate)
        {
            changes = [.. _pendingStateChanges];
            _pendingStateChanges.Clear();
            _stateFlushQueued = false;
        }

        if (IsDisposed)
        {
            return;
        }

        foreach (var rt in _snapshot.All)
        {
            var affected = false;
            var external = false;
            foreach (var (target, isExternal) in changes)
            {
                if (rt.Binding.Targets.Contains(target))
                {
                    affected = true;
                    external |= isExternal;
                }
            }

            if (!affected)
            {
                continue;
            }

            if (external && rt.Binding.Action == BindingAction.Volume)
            {
                rt.Engaged = false; // Soft takeover: the fader must catch the new volume first.
            }

            SendFeedback(rt, force: false);
        }
    }

    private void SendFeedback(BindingRuntime rt, bool force)
    {
        if (ComputeFeedback(rt) is not { } feedback)
        {
            return;
        }

        var (control, value) = feedback;

        if (!force && _lastSent.TryGetValue(control, out var last) && last == value)
        {
            return;
        }

        try
        {
            _midi.Send(control, value);
            _lastSent[control] = value;
            if (rt.Binding.Action != BindingAction.Volume)
            {
                AppLog.Debug($"LED '{rt.Binding.Name}': {control} = {value}");
            }
        }
        catch (Exception ex)
        {
            LogThrottled("MIDI send", ex);
        }
    }

    private (MidiControlId Control, int Value)? ComputeFeedback(BindingRuntime rt)
    {
        var binding = rt.Binding;
        if (binding.Action == BindingAction.Volume)
        {
            if (binding.FeedbackControl is not { } fader)
            {
                return null;
            }

            // Don't fight the user's hand on a motorized fader.
            if (rt.LastInputTimestamp is { } ts && _time.GetElapsedTime(ts) < FeedbackHoldOff)
            {
                return null;
            }

            // No target exists (e.g. no default output device): show the fader at the bottom rather than leaving
            // the previous level, which would belong to something else. (Apps that aren't playing do report a
            // volume: the level they will start with.)
            var volume = FirstExistingVolume(binding) ?? 0f;
            return (fader, VolumeCurve.ToRaw(VolumeCurve.ToFader(volume, binding), fader.Kind));
        }

        var control = binding.FeedbackControl ?? binding.Control;
        var existing = 0;
        var allMuted = true;
        foreach (var target in binding.Targets)
        {
            if (SafeGetMute(target) is { } m)
            {
                existing++;
                allMuted &= m;
            }
        }

        var muted = existing > 0 && allMuted;
        var on = muted == binding.FeedbackOnWhenMuted;
        var value = on ? binding.FeedbackOnValue ?? VolumeCurve.MaxRaw(control.Kind) : binding.FeedbackOffValue ?? 0;
        return (control, Math.Clamp(value, 0, VolumeCurve.MaxRaw(control.Kind)));
    }

    private float? FirstExistingVolume(Binding binding)
    {
        foreach (var target in binding.Targets)
        {
            if (SafeGetVolume(target) is { } v)
            {
                return v;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- safe wrappers

    private float? SafeGetVolume(AudioTarget target)
    {
        try
        {
            return _audio.GetVolume(target);
        }
        catch (Exception ex)
        {
            LogThrottled($"GetVolume({target})", ex);
            return null;
        }
    }

    private bool? SafeGetMute(AudioTarget target)
    {
        try
        {
            return _audio.GetMute(target);
        }
        catch (Exception ex)
        {
            LogThrottled($"GetMute({target})", ex);
            return null;
        }
    }

    private void SafeSetVolume(AudioTarget target, float volume)
    {
        try
        {
            _audio.SetVolume(target, volume);
        }
        catch (Exception ex)
        {
            LogThrottled($"SetVolume({target})", ex);
        }
    }

    private void SafeSetMute(AudioTarget target, bool muted)
    {
        try
        {
            _audio.SetMute(target, muted);
        }
        catch (Exception ex)
        {
            LogThrottled($"SetMute({target})", ex);
        }
    }

    /// <summary>Logs an error, at most once per <see cref="ErrorLogInterval"/> per operation (faders fire ~100/s).</summary>
    private void LogThrottled(string operation, Exception ex)
    {
        var now = _time.GetTimestamp();
        lock (_errorLogGate)
        {
            if (_lastErrorLog.TryGetValue(operation, out var last) && _time.GetElapsedTime(last, now) < ErrorLogInterval)
            {
                return;
            }

            _lastErrorLog[operation] = now;
        }

        AppLog.Error($"MappingEngine: {operation} failed", ex);
    }

    private static Binding Clone(Binding b)
    {
        var copy = b.Clone();
        copy.Targets.RemoveAll(t => t is null);
        return copy;
    }

    // ---------------------------------------------------------------- state types

    /// <summary>Immutable set of active (enabled) bindings, indexed by control.</summary>
    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new([]);

        public Snapshot(BindingRuntime[] all)
        {
            All = all;
            ByControl = all
                .GroupBy(rt => rt.Binding.Control)
                .ToDictionary(g => g.Key, g => g.ToArray());
        }

        public BindingRuntime[] All { get; }

        public Dictionary<MidiControlId, BindingRuntime[]> ByControl { get; }
    }

    /// <summary>A private copy of a binding plus its runtime state.</summary>
    private sealed class BindingRuntime(Binding binding)
    {
        public Binding Binding { get; } = binding;

        /// <summary>Set when the binding set is replaced; queued work for it is then dropped.</summary>
        public volatile bool Retired;

        // Guarded by _pendingGate.
        public double PendingValue;
        public bool VolumeQueued;

        // Worker thread only.
        public bool Engaged;
        public double? LastFaderValue;
        public long? LastInputTimestamp;
    }
}
