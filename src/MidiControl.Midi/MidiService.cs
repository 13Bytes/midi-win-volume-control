using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Configuration;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;
using MidiControl.Core;
using MidiControl.Core.Midi;

namespace MidiControl.Midi;

/// <summary>
/// <see cref="IMidiService"/> implementation on top of DryWetMIDI 9 endpoints
/// (<see cref="InputEndpoint"/>/<see cref="OutputEndpoint"/>; the 8.x InputDevice/OutputDevice API no longer exists).
/// </summary>
/// <remarks>
/// <para>
/// Connection management is "desired state" based: <see cref="SelectDevices"/> only records which ports are wanted,
/// and <see cref="Reconcile"/> makes reality match (open what is wanted and present, close what is unwanted, gone or
/// faulted). Reconcile runs synchronously from <see cref="SelectDevices"/>, every <see cref="RetryIntervalMs"/> from
/// a timer, and shortly after any <see cref="EndpointsWatcher"/> notification or endpoint error. So an unplugged or
/// busy controller is picked up again automatically, whether or not the watcher API is available.
/// </para>
/// <para>
/// Threading: <c>_gate</c> guards the state fields and is only ever held briefly (never while opening/closing an
/// endpoint or raising events). <c>_reconcileGate</c> serializes reconcile passes, which are the only place endpoints
/// get opened. Endpoints are always disposed outside <c>_gate</c>: a native close may wait for an in-flight receive
/// callback, and that callback's subscriber may well call <see cref="Send"/>, which needs <c>_gate</c>.
/// </para>
/// </remarks>
public sealed class MidiService : IMidiService
{
    /// <summary>Period of the background reconcile (reconnect / device list refresh) timer.</summary>
    private const int RetryIntervalMs = 2000;

    /// <summary>Delay before reconciling after a watcher/error notification (they often come in bursts).</summary>
    private const int NotificationDebounceMs = 250;

    /// <summary>Upper bound on how long <see cref="Dispose"/> waits for native endpoint teardown.</summary>
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>True while the current thread is inside a DryWetMIDI receive callback (see <see cref="SelectDevices"/>).</summary>
    [ThreadStatic]
    private static bool t_inMidiCallback;

    private readonly Lock _gate = new();
    private readonly Lock _reconcileGate = new();
    private readonly Timer _timer;

    // ---- State guarded by _gate ----
    private string? _inputName;
    private string? _outputName;
    private OpenEndpoint<InputEndpoint>? _input;
    private OpenEndpoint<OutputEndpoint>? _output;

    // Set when an open endpoint reported an error or was reported removed by the watcher: forces a close + reopen
    // on the next reconcile even if the endpoint still shows up in the list (e.g. a quick unplug/replug).
    private bool _inputFaulted;
    private bool _outputFaulted;

    private IReadOnlyList<string> _knownInputs = [];
    private IReadOnlyList<string> _knownOutputs = [];
    private bool _deviceListsKnown;
    private bool _watcherActive;
    private volatile bool _disposed;

    // ---- Only touched inside _reconcileGate (log de-duplication, so a 2 s retry loop doesn't spam the log) ----
    private string? _lastInputProblem;
    private string? _lastOutputProblem;
    private string? _lastEnumerationProblem;
    private bool _configurationLogged;
    private bool _watcherAttempted;

    public MidiService()
    {
        // First pass runs right away on a pool thread: the first native call initializes DryWetMIDI's backend
        // (~1 s with Windows MIDI Services), which the constructor's caller (likely the UI thread) shouldn't pay for.
        _timer = new Timer(_ => OnTimer(), null, 0, RetryIntervalMs);
    }

    public event EventHandler<MidiInputEvent>? MessageReceived;

    public event EventHandler? ConnectionChanged;

    public string? InputDeviceName
    {
        get { lock (_gate) return _inputName; }
    }

    public string? OutputDeviceName
    {
        get { lock (_gate) return _outputName; }
    }

    public bool IsInputConnected
    {
        get { lock (_gate) return _input is not null; }
    }

    public bool IsOutputConnected
    {
        get { lock (_gate) return _output is not null; }
    }

    public IReadOnlyList<string> GetInputDeviceNames()
    {
        var names = TryEnumerateNames(InputEndpoint.GetAll);
        if (names is not null) return names;
        lock (_gate) return _knownInputs;
    }

    public IReadOnlyList<string> GetOutputDeviceNames()
    {
        var names = TryEnumerateNames(OutputEndpoint.GetAll);
        if (names is not null) return names;
        lock (_gate) return _knownOutputs;
    }

    public void SelectDevices(string? inputName, string? outputName)
    {
        inputName = string.IsNullOrWhiteSpace(inputName) ? null : inputName;
        outputName = string.IsNullOrWhiteSpace(outputName) ? null : outputName;
        if (_disposed) return;

        if (t_inMidiCallback)
        {
            // Called from a MessageReceived handler. Reconciling here could close the very input whose callback we
            // are in, and a native close may wait for this callback to return: defer to a pool thread instead.
            if (SetSelection(inputName, outputName))
            {
                RaiseConnectionChanged();
                RequestReconcile(0);
            }

            return;
        }

        using (_reconcileGate.EnterScope())
        {
            bool changed = SetSelection(inputName, outputName);
            if (changed)
            {
                // A new selection deserves fresh logging even if it fails the same way as before.
                _lastInputProblem = null;
                _lastOutputProblem = null;
            }

            // Also runs when nothing changed: it doesn't touch ports that are already open, and gives an
            // immediate retry for ports that aren't.
            Reconcile(forceNotify: changed);
        }
    }

    public void Send(MidiControlId control, int rawValue)
    {
        if (_disposed) return;

        MidiEvent midiEvent = CreateEvent(control, rawValue);
        OpenEndpoint<OutputEndpoint> failed;
        Exception error;

        lock (_gate)
        {
            if (_output is null) return;
            try
            {
                // Sent under the lock: serializes concurrent senders, since DryWetMIDI endpoints aren't documented
                // as thread-safe. Sending a short message is fast, so holding the lock is fine.
                _output.Endpoint.SendEvent(midiEvent);
                return;
            }
            catch (Exception ex)
            {
                failed = _output;
                error = ex;
                _output = null;
            }
        }

        AppLog.Warn($"MIDI: sending {control} = {rawValue} to '{failed.Name}' failed; output marked disconnected", error);
        CloseQuietly(failed);
        RaiseConnectionChanged();
        RequestReconcile(NotificationDebounceMs);
    }

    public void Dispose()
    {
        OpenEndpoint<InputEndpoint>? input;
        OpenEndpoint<OutputEndpoint>? output;
        bool unsubscribeWatcher;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            input = _input;
            output = _output;
            _input = null;
            _output = null;
            unsubscribeWatcher = _watcherActive;
            _watcherActive = false;
        }

        _timer.Dispose(); // does not wait for a running callback; Reconcile() re-checks _disposed before publishing

        // Native teardown (watcher unsubscription, closing ports) runs on a pool thread with a timeout so that a
        // misbehaving driver can't hang application shutdown.
        var teardown = Task.Run(() =>
        {
            if (unsubscribeWatcher) UnsubscribeWatcher();
            CloseQuietly(input);
            CloseQuietly(output);
        });
        if (!teardown.Wait(DisposeTimeout))
        {
            AppLog.Warn($"MIDI: closing ports did not finish within {DisposeTimeout.TotalSeconds:0} s; abandoning");
        }

        AppLog.Info("MIDI: service disposed");
    }

    // ------------------------------------------------------------------------------------------------------------
    // Reconcile
    // ------------------------------------------------------------------------------------------------------------

    private void OnTimer()
    {
        // Never let an exception escape a timer callback: it would take the process down.
        try
        {
            if (_disposed) return;

            // Skip this tick if a pass is already running (e.g. SelectDevices); the next tick will catch up.
            if (!_reconcileGate.TryEnter()) return;
            try
            {
                Reconcile(forceNotify: false);
            }
            finally
            {
                _reconcileGate.Exit();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("MIDI: unexpected error in background reconcile", ex);
        }
    }

    /// <summary>Schedules a reconcile pass soon, keeping the periodic retry cadence afterwards.</summary>
    private void RequestReconcile(int delayMs)
    {
        if (_disposed) return;
        try
        {
            _timer.Change(delayMs, RetryIntervalMs);
        }
        catch (ObjectDisposedException)
        {
            // Raced with Dispose.
        }
    }

    /// <summary>Records the desired ports. Returns true if the selection changed.</summary>
    private bool SetSelection(string? inputName, string? outputName)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            bool changed = !string.Equals(_inputName, inputName, StringComparison.Ordinal)
                || !string.Equals(_outputName, outputName, StringComparison.Ordinal);
            if (changed)
            {
                AppLog.Info($"MIDI: selected input '{inputName ?? "(none)"}', output '{outputName ?? "(none)"}'");
            }

            _inputName = inputName;
            _outputName = outputName;
            return changed;
        }
    }

    /// <summary>
    /// Makes the open ports match the selection. Must be called with <c>_reconcileGate</c> held.
    /// Raises <see cref="ConnectionChanged"/> if connection state or the device lists changed (or if
    /// <paramref name="forceNotify"/>).
    /// </summary>
    private void Reconcile(bool forceNotify)
    {
        // One-time setup, done here rather than in the constructor because it initializes the native backend.
        if (!_configurationLogged)
        {
            _configurationLogged = true;
            LogConfiguration();
        }

        EnsureWatcherSubscribed();

        // 1. Snapshot what exists. Enumerated endpoint objects we don't keep are disposed at the end.
        ICollection<InputEndpoint> inputs;
        ICollection<OutputEndpoint> outputs;
        try
        {
            inputs = InputEndpoint.GetAll();
            outputs = OutputEndpoint.GetAll();
            _lastEnumerationProblem = null;
        }
        catch (Exception ex)
        {
            // Can't tell what's present: leave open ports alone and try again next tick.
            if (_lastEnumerationProblem != ex.Message)
            {
                _lastEnumerationProblem = ex.Message;
                AppLog.Error("MIDI: enumerating ports failed", ex);
            }

            if (forceNotify) RaiseConnectionChanged();
            return;
        }

        var toClose = new List<IDisposableEndpoint>(2);
        InputEndpoint? newInput = null;
        OutputEndpoint? newOutput = null;
        try
        {
            var inputNames = DistinctNames(inputs);
            var outputNames = DistinctNames(outputs);
            bool changed = forceNotify;
            string? wantInput, wantOutput;

            // 2. Detach ports that are no longer wanted, vanished, or faulted.
            lock (_gate)
            {
                if (_disposed) return;

                if (_input is { } i && (i.Name != _inputName || _inputFaulted || !ContainsId(inputs, i.Id)))
                {
                    AppLog.Info($"MIDI: input '{i.Name}' {DetachReason(i.Name, _inputName, _inputFaulted)}");
                    toClose.Add(i);
                    _input = null;
                    changed = true;
                }

                if (_output is { } o && (o.Name != _outputName || _outputFaulted || !ContainsId(outputs, o.Id)))
                {
                    AppLog.Info($"MIDI: output '{o.Name}' {DetachReason(o.Name, _outputName, _outputFaulted)}");
                    toClose.Add(o);
                    _output = null;
                    changed = true;
                }

                _inputFaulted = false;
                _outputFaulted = false;
                wantInput = _input is null ? _inputName : null;
                wantOutput = _output is null ? _outputName : null;

                if (!_deviceListsKnown
                    || !_knownInputs.SequenceEqual(inputNames, StringComparer.Ordinal)
                    || !_knownOutputs.SequenceEqual(outputNames, StringComparer.Ordinal))
                {
                    changed |= _deviceListsKnown; // the very first enumeration isn't a "change"
                    _deviceListsKnown = true;
                    _knownInputs = inputNames;
                    _knownOutputs = outputNames;
                }
            }

            // Close outside _gate (see class remarks). Done before reopening so a single-client driver frees the port.
            foreach (var endpoint in toClose) endpoint.Close();
            toClose.Clear();

            // 3. Open ports that are wanted and present.
            if (wantInput is not null)
            {
                newInput = TryOpenInput(inputs, wantInput);
            }

            if (wantOutput is not null)
            {
                newOutput = TryOpenOutput(outputs, wantOutput);
            }

            // 4. Publish, unless the selection changed or we were disposed meanwhile (then just drop them).
            lock (_gate)
            {
                if (newInput is not null)
                {
                    var opened = new OpenEndpoint<InputEndpoint>(newInput, wantInput!, SafeId(newInput), this);
                    if (_disposed || _input is not null || _inputName != wantInput)
                    {
                        toClose.Add(opened);
                    }
                    else
                    {
                        _input = opened;
                        changed = true;
                    }

                    newInput = null; // ownership transferred
                }

                if (newOutput is not null)
                {
                    var opened = new OpenEndpoint<OutputEndpoint>(newOutput, wantOutput!, SafeId(newOutput), this);
                    if (_disposed || _output is not null || _outputName != wantOutput)
                    {
                        toClose.Add(opened);
                    }
                    else
                    {
                        _output = opened;
                        changed = true;
                    }

                    newOutput = null;
                }
            }

            foreach (var endpoint in toClose) endpoint.Close();

            if (changed && !_disposed) RaiseConnectionChanged();
        }
        finally
        {
            // Dispose the enumerated instances we didn't keep. (Kept ones are referenced by _input/_output.)
            foreach (var e in inputs)
            {
                if (!IsCurrent(e)) DisposeQuietly(e);
            }

            foreach (var e in outputs)
            {
                if (!IsCurrent(e)) DisposeQuietly(e);
            }
        }
    }

    private bool IsCurrent(MidiEndpoint endpoint)
    {
        lock (_gate)
        {
            return ReferenceEquals(_input?.Endpoint, endpoint) || ReferenceEquals(_output?.Endpoint, endpoint);
        }
    }

    private InputEndpoint? TryOpenInput(ICollection<InputEndpoint> inputs, string name)
    {
        var endpoint = inputs.FirstOrDefault(e => SafeName(e) == name);
        if (endpoint is null)
        {
            ReportProblem(ref _lastInputProblem, "absent", $"MIDI: input '{name}' not present; will keep retrying");
            return null;
        }

        try
        {
            // Default SilentNoteOnPolicy delivers Note On velocity 0 as NoteOnEvent; MapEvent handles both forms.
            endpoint.EventReceived += OnInputEventReceived;
            endpoint.ErrorOccurred += OnInputError;
            endpoint.StartEventsListening();
            _lastInputProblem = null;
            AppLog.Info($"MIDI: input '{name}' connected");
            return endpoint;
        }
        catch (Exception ex)
        {
            endpoint.EventReceived -= OnInputEventReceived;
            endpoint.ErrorOccurred -= OnInputError;
            ReportProblem(ref _lastInputProblem, "open:" + ex.Message, $"MIDI: opening input '{name}' failed (busy?); will keep retrying", ex);
            return null; // the instance is disposed with the other enumerated ones
        }
    }

    private OutputEndpoint? TryOpenOutput(ICollection<OutputEndpoint> outputs, string name)
    {
        var endpoint = outputs.FirstOrDefault(e => SafeName(e) == name);
        if (endpoint is null)
        {
            ReportProblem(ref _lastOutputProblem, "absent", $"MIDI: output '{name}' not present; will keep retrying");
            return null;
        }

        try
        {
            endpoint.ErrorOccurred += OnOutputError;
            endpoint.PrepareForEventsSending(); // opens the port now, so "busy" is detected here rather than on first Send
            _lastOutputProblem = null;
            AppLog.Info($"MIDI: output '{name}' connected");
            return endpoint;
        }
        catch (Exception ex)
        {
            endpoint.ErrorOccurred -= OnOutputError;
            ReportProblem(ref _lastOutputProblem, "open:" + ex.Message, $"MIDI: opening output '{name}' failed (busy?); will keep retrying", ex);
            return null;
        }
    }

    private static void ReportProblem(ref string? last, string key, string message, Exception? ex = null)
    {
        if (last == key) return;
        last = key;
        AppLog.Warn(message, ex);
    }

    private static string DetachReason(string name, string? wanted, bool faulted) =>
        name != wanted ? "closed (deselected)" : faulted ? "reported an error or was removed; reconnecting" : "disappeared; disconnected";

    // ------------------------------------------------------------------------------------------------------------
    // Endpoint callbacks (DryWetMIDI threads)
    // ------------------------------------------------------------------------------------------------------------

    private void OnInputEventReceived(object? sender, MidiEventReceivedEventArgs e)
    {
        t_inMidiCallback = true;
        try
        {
            if (_disposed || !TryMapEvent(e.Event, out var inputEvent)) return;

            var handlers = MessageReceived;
            if (handlers is null) return;

            // Invoke subscribers one by one so a throwing subscriber neither starves the others nor
            // propagates into the MIDI driver callback.
            foreach (EventHandler<MidiInputEvent> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this, inputEvent);
                }
                catch (Exception ex)
                {
                    AppLog.Error($"MIDI: MessageReceived subscriber threw while handling {inputEvent.Control}", ex);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("MIDI: error handling incoming message", ex);
        }
        finally
        {
            t_inMidiCallback = false;
        }
    }

    private void OnInputError(object? sender, ErrorOccurredEventArgs e) => OnEndpointError(sender, e, isInput: true);

    private void OnOutputError(object? sender, ErrorOccurredEventArgs e) => OnEndpointError(sender, e, isInput: false);

    private void OnEndpointError(object? sender, ErrorOccurredEventArgs e, bool isInput)
    {
        try
        {
            lock (_gate)
            {
                // Ignore late errors from endpoints we've already let go of.
                if (isInput && ReferenceEquals(_input?.Endpoint, sender)) _inputFaulted = true;
                else if (!isInput && ReferenceEquals(_output?.Endpoint, sender)) _outputFaulted = true;
                else return;
            }

            AppLog.Warn($"MIDI: {(isInput ? "input" : "output")} '{SafeName(sender as MidiEndpoint)}' reported an error; reconnecting", e.Exception);
            RequestReconcile(NotificationDebounceMs);
        }
        catch (Exception ex)
        {
            AppLog.Error("MIDI: error handling endpoint error", ex);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Endpoints watcher (optional accelerator; the periodic timer is the fallback)
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Subscribes to <see cref="EndpointsWatcher"/> once, if available. Called with <c>_reconcileGate</c> held.</summary>
    private void EnsureWatcherSubscribed()
    {
        if (_watcherAttempted) return;
        _watcherAttempted = true; // only attempt once, whatever the outcome

        try
        {
            if (!LibraryConfiguration.IsEndpointsWatcherApiAvailable())
            {
                AppLog.Info("MIDI: endpoints watcher not available; relying on polling");
                return;
            }

            var watcher = EndpointsWatcher.Instance;
            watcher.EndpointAdded += OnEndpointAdded;
            watcher.EndpointRemoved += OnEndpointRemoved;
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI: subscribing to endpoints watcher failed; relying on polling", ex);
            return;
        }

        lock (_gate)
        {
            if (!_disposed)
            {
                _watcherActive = true;
                return;
            }
        }

        // Dispose ran while we were subscribing.
        UnsubscribeWatcher();
    }

    private void UnsubscribeWatcher()
    {
        try
        {
            var watcher = EndpointsWatcher.Instance;
            watcher.EndpointAdded -= OnEndpointAdded;
            watcher.EndpointRemoved -= OnEndpointRemoved;
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI: unsubscribing from endpoints watcher failed", ex);
        }
    }

    private void OnEndpointAdded(object? sender, EndpointAddedRemovedEventArgs e) => RequestReconcile(NotificationDebounceMs);

    private void OnEndpointRemoved(object? sender, EndpointAddedRemovedEventArgs e)
    {
        try
        {
            // If one of our open ports was removed, force a reopen even if it's back by the time we reconcile:
            // the old handle is dead after an unplug/replug.
            var id = SafeId(e.Endpoint);
            lock (_gate)
            {
                if (id is not null && e.Endpoint is InputEndpoint && _input?.Id == id) _inputFaulted = true;
                if (id is not null && e.Endpoint is OutputEndpoint && _output?.Id == id) _outputFaulted = true;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI: error handling endpoint removal", ex);
        }

        RequestReconcile(NotificationDebounceMs);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Message mapping
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Maps a received DryWetMIDI event to a <see cref="MidiInputEvent"/>; false for message types we ignore.</summary>
    internal static bool TryMapEvent(MidiEvent midiEvent, out MidiInputEvent result)
    {
        switch (midiEvent)
        {
            case ControlChangeEvent cc:
                result = new MidiInputEvent(
                    new MidiControlId(MidiControlKind.ControlChange, cc.Channel, cc.ControlNumber),
                    cc.ControlValue,
                    cc.ControlValue / 127.0);
                return true;

            case NoteOnEvent on:
                // Note On with velocity 0 is a Note Off by MIDI convention.
                result = on.Velocity > 0
                    ? new MidiInputEvent(new MidiControlId(MidiControlKind.Note, on.Channel, on.NoteNumber), on.Velocity, 1.0)
                    : new MidiInputEvent(new MidiControlId(MidiControlKind.Note, on.Channel, on.NoteNumber), 0, 0.0);
                return true;

            case NoteOffEvent off:
                result = new MidiInputEvent(new MidiControlId(MidiControlKind.Note, off.Channel, off.NoteNumber), 0, 0.0);
                return true;

            case PitchBendEvent pb:
                result = new MidiInputEvent(
                    new MidiControlId(MidiControlKind.PitchBend, pb.Channel, 0),
                    pb.PitchValue,
                    pb.PitchValue / (double)PitchBendEvent.MaxPitchValue);
                return true;

            default:
                result = default;
                return false;
        }
    }

    /// <summary>Builds the outgoing event for <see cref="Send"/>, clamping every field to its valid range.</summary>
    internal static MidiEvent CreateEvent(MidiControlId control, int rawValue)
    {
        var channel = (FourBitNumber)(byte)Math.Clamp(control.Channel, 0, 15);
        var number = (SevenBitNumber)(byte)Math.Clamp(control.Number, 0, 127);
        return control.Kind switch
        {
            MidiControlKind.ControlChange => new ControlChangeEvent(number, (SevenBitNumber)(byte)Math.Clamp(rawValue, 0, 127)) { Channel = channel },
            MidiControlKind.Note => new NoteOnEvent(number, (SevenBitNumber)(byte)Math.Clamp(rawValue, 0, 127)) { Channel = channel },
            MidiControlKind.PitchBend => new PitchBendEvent((ushort)Math.Clamp(rawValue, 0, PitchBendEvent.MaxPitchValue)) { Channel = channel },
            _ => throw new ArgumentOutOfRangeException(nameof(control), control.Kind, "Unknown control kind"),
        };
    }

    // ------------------------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------------------------

    private void RaiseConnectionChanged()
    {
        var handlers = ConnectionChanged;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                AppLog.Error("MIDI: ConnectionChanged subscriber threw", ex);
            }
        }
    }

    private IReadOnlyList<string>? TryEnumerateNames<T>(Func<ICollection<T>> getAll)
        where T : MidiEndpoint
    {
        ICollection<T> endpoints;
        try
        {
            endpoints = getAll();
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI: enumerating ports failed", ex);
            return null;
        }

        try
        {
            return DistinctNames(endpoints);
        }
        finally
        {
            foreach (var e in endpoints) DisposeQuietly(e);
        }
    }

    /// <summary>Endpoint names in system order, without duplicates (two identical controllers share a name; the first wins).</summary>
    private static IReadOnlyList<string> DistinctNames<T>(IEnumerable<T> endpoints)
        where T : MidiEndpoint =>
        endpoints.Select(SafeName).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static bool ContainsId<T>(IEnumerable<T> endpoints, string? id)
        where T : MidiEndpoint =>
        id is not null && endpoints.Any(e => SafeId(e) == id);

    private static string? SafeName(MidiEndpoint? endpoint)
    {
        try
        {
            return endpoint?.Name;
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeId(MidiEndpoint? endpoint)
    {
        try
        {
            return endpoint?.Id;
        }
        catch
        {
            return null;
        }
    }

    private static void DisposeQuietly(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI: disposing endpoint failed", ex);
        }
    }

    private static void CloseQuietly(IDisposableEndpoint? endpoint) => endpoint?.Close();

    private interface IDisposableEndpoint
    {
        /// <summary>Detaches our handlers, stops listening and disposes the endpoint. Never throws.</summary>
        void Close();
    }

    /// <summary>An endpoint we opened, with the name it was selected by and its (stable) system id.</summary>
    private sealed class OpenEndpoint<T>(T endpoint, string name, string? id, MidiService owner) : IDisposableEndpoint
        where T : MidiEndpoint
    {
        public T Endpoint { get; } = endpoint;

        /// <summary>The selected name this endpoint was opened for.</summary>
        public string Name { get; } = name;

        public string? Id { get; } = id;

        private MidiService Owner { get; } = owner;

        public void Close()
        {
            try
            {
                if (Endpoint is InputEndpoint input)
                {
                    input.EventReceived -= Owner.OnInputEventReceived;
                    input.ErrorOccurred -= Owner.OnInputError;
                    if (input.IsListeningForEvents) input.StopEventsListening();
                }
                else
                {
                    Endpoint.ErrorOccurred -= Owner.OnOutputError;
                }
            }
            catch (Exception ex)
            {
                // Expected when the device has been unplugged.
                AppLog.Info($"MIDI: stopping '{Name}' failed (device gone?): {ex.Message}");
            }

            DisposeQuietly(Endpoint);
        }
    }

    private static void LogConfiguration()
    {
        try
        {
            AppLog.Debug("MIDI: DryWetMIDI configuration:" + Environment.NewLine + LibraryConfiguration.GetConfigurationSummary());
        }
        catch (Exception ex)
        {
            AppLog.Warn("MIDI: reading DryWetMIDI configuration failed", ex);
        }
    }
}
