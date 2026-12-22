using MidiControl.Audio.Interop;
using MidiControl.Core;
using MidiControl.Core.Audio;
using static MidiControl.Audio.Interop.CoreAudioConstants;

namespace MidiControl.Audio;

/// <summary>
/// <see cref="IAudioService"/> on Windows Core Audio (WASAPI sessions + endpoint volume), via our own COM interop.
/// <para>
/// Threading: a dedicated MTA worker (<see cref="AudioWorker"/>) owns every COM object; all fields in the
/// "worker-owned state" section are only touched there. Public setters post (coalesced per target) and return;
/// getters block on the worker (or run inline when called from the worker, e.g. from our own event handlers).
/// COM callbacks only post work. Events are raised on the worker thread.
/// </para>
/// <para>
/// Known limitations: FocusedApp for UWP apps only works while the app's CoreWindow is a child of its
/// ApplicationFrameHost frame (normally true for visible, non-suspended apps). Volume of a multi-session app is
/// reported from its first session (default device first). Sessions whose process exited before we could resolve
/// its name are ignored.
/// </para>
/// </summary>
public sealed class AudioService : IAudioService
{
    private const string SystemSoundsKey = "|system sounds|"; // can't collide with a process name ('|' is invalid in file names)
    private const int GetterTimeoutMs = 3000;
    private const int AppsChangedDebounceMs = 200;
    private const int DeviceSyncDebounceMs = 150;

    /// <summary>Passed as event context on every change we make, to recognize our own changes in notifications.</summary>
    private readonly Guid _eventContext = Guid.NewGuid();

    private readonly AudioWorker _worker;
    private readonly Timer _appsChangedTimer;
    private readonly Timer _deviceSyncTimer;

    // Cross-thread coalescing state, guarded by _pendingGate.
    private readonly Lock _pendingGate = new();
    private readonly Dictionary<AudioTarget, float> _pendingVolumes = [];
    private readonly Dictionary<AudioTarget, bool> _pendingMutes = [];
    private readonly Dictionary<AudioTarget, AudioTargetStateChangedEventArgs> _pendingEvents = [];
    private bool _fullRebuildRequested;
    private volatile bool _disposed;

    private const int FocusDebounceMs = 150;

    /// <summary>
    /// Foreground processes that never count as "the focused app": shell surfaces you pass through while switching
    /// (taskbar, Alt-Tab, Start, search, desktop, File Explorer) and this app itself (its settings window).
    /// While one of them is in front, the previously focused app stays the FocusedApp target.
    /// </summary>
    private static readonly HashSet<string> IgnoredFocusProcesses = new(StringComparer.Ordinal)
    {
        "explorer", "startmenuexperiencehost", "searchhost", "searchapp", "shellexperiencehost", "shellhost",
        "textinputhost", "lockapp", "applicationframehost",
        AudioTarget.NormalizeProcessName(Environment.ProcessPath) ?? "midicontrol",
    };

    private readonly ForegroundWatcher _foregroundWatcher;
    private readonly Timer _focusTimer; // trailing debounce: one check once the foreground has settled

    // ---- Worker-owned state ----
    private IMMDeviceEnumerator? _enumerator;
    private DeviceNotificationSink? _deviceSink;
    private readonly Dictionary<string, DeviceEntry> _devices = new(StringComparer.Ordinal);
    private string? _defaultRenderId;
    private EndpointEntry? _master;
    private EndpointEntry? _microphone;
    private readonly Dictionary<string, float> _rememberedVolumes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _rememberedMutes = new(StringComparer.Ordinal);
    private string? _lastAppsSignature;

    // Focused app as last reported through StateChanged(FocusedApp); also what FocusedApp resolves to.
    private string? _focusedName;
    private (float Volume, bool Muted) _focusedState;

    // Last volume/mute seen for each app's sessions, kept after its sessions end, so an app that isn't playing
    // can report the level it will get when it starts again (Windows restores it).
    private readonly Dictionary<string, (float Volume, bool Muted)> _lastSeen = new(StringComparer.Ordinal);

    public AudioService()
    {
        _appsChangedTimer = new Timer(_ => _worker!.Post(RaiseAppsChangedIfNeeded));
        _deviceSyncTimer = new Timer(_ => _worker!.Post(RunRequestedDeviceSync));
        _worker = new AudioWorker("AudioService", TeardownAll);
        _focusTimer = new Timer(_ => _worker!.Post(CheckFocus));
        _worker.Post(() => Initialize(raiseEndpointEvents: false));
        _foregroundWatcher = new ForegroundWatcher(RequestFocusCheck);
    }

    public event EventHandler<AudioTargetStateChangedEventArgs>? StateChanged;

    public event EventHandler? AppsChanged;

    // =====================================================================================================
    // Public API
    // =====================================================================================================

    public IReadOnlyList<AudioAppInfo> GetAudioApps() => _worker.Invoke(BuildAppList, (IReadOnlyList<AudioAppInfo>)[], GetterTimeoutMs);

    public float? GetVolume(AudioTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _worker.Invoke(() => ReadVolume(target), null, GetterTimeoutMs);
    }

    public bool? GetMute(AudioTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _worker.Invoke(() => ReadMute(target), null, GetterTimeoutMs);
    }

    public void SetVolume(AudioTarget target, float volume)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (float.IsNaN(volume))
        {
            return;
        }

        volume = Math.Clamp(volume, 0f, 1f);

        // Coalesce: only one work item per target is queued; it applies whatever value is latest when it runs.
        bool post;
        lock (_pendingGate)
        {
            post = !_pendingVolumes.ContainsKey(target);
            _pendingVolumes[target] = volume;
        }

        if (post)
        {
            _worker.Post(() =>
            {
                float v;
                lock (_pendingGate)
                {
                    if (!_pendingVolumes.Remove(target, out v))
                    {
                        return;
                    }
                }

                ApplyVolume(target, v);
            });
        }
    }

    public void SetMute(AudioTarget target, bool muted)
    {
        ArgumentNullException.ThrowIfNull(target);
        bool post;
        lock (_pendingGate)
        {
            post = !_pendingMutes.ContainsKey(target);
            _pendingMutes[target] = muted;
        }

        if (post)
        {
            _worker.Post(() =>
            {
                bool m;
                lock (_pendingGate)
                {
                    if (!_pendingMutes.Remove(target, out m))
                    {
                        return;
                    }
                }

                ApplyMute(target, m);
            });
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _foregroundWatcher.Dispose();
        _focusTimer.Dispose();
        _appsChangedTimer.Dispose();
        _deviceSyncTimer.Dispose();
        _worker.Dispose(); // runs TeardownAll on the worker, then joins it
    }

    // =====================================================================================================
    // Setup / teardown (worker thread)
    // =====================================================================================================

    private void Initialize(bool raiseEndpointEvents)
    {
        try
        {
            _enumerator = ComHelpers.CreateDeviceEnumerator<IMMDeviceEnumerator>();
            _deviceSink = new DeviceNotificationSink(() => RequestDeviceSync(full: false));
            _enumerator.RegisterEndpointNotificationCallback(_deviceSink);
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not create the audio device enumerator", ex);
            ReleaseEnumerator();
            return;
        }

        SyncDevices(raiseEndpointEvents);
        CheckFocus();

        // The initial population is not a change: take it as the baseline (rebuilds keep the old baseline,
        // so anything that differs afterwards is reported).
        _lastAppsSignature ??= ComputeAppsSignature();
        AppLog.Info($"Audio: {_devices.Count} output device(s), {_devices.Values.Sum(d => d.Sessions.Count)} session(s), " +
                    $"master={(_master is null ? "none" : "ok")}, microphone={(_microphone is null ? "none" : "ok")}");
    }

    private void TeardownAll()
    {
        DetachEndpoint(ref _master);
        DetachEndpoint(ref _microphone);
        foreach (var device in _devices.Values.ToList())
        {
            RemoveDevice(device);
        }

        _defaultRenderId = null;
        ReleaseEnumerator();
    }

    private void ReleaseEnumerator()
    {
        if (_enumerator is not null && _deviceSink is not null)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(_deviceSink);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Could not unregister the device notification callback", ex);
            }
        }

        ComHelpers.Release(_enumerator);
        _enumerator = null;
        _deviceSink = null;
    }

    /// <summary>Called from any thread. Debounced: device changes arrive in bursts (several roles/flows at once).</summary>
    private void RequestDeviceSync(bool full)
    {
        lock (_pendingGate)
        {
            _fullRebuildRequested |= full;
        }

        TryChangeTimer(_deviceSyncTimer, DeviceSyncDebounceMs);
    }

    private void RunRequestedDeviceSync()
    {
        bool full;
        lock (_pendingGate)
        {
            full = _fullRebuildRequested;
            _fullRebuildRequested = false;
        }

        if (full || _enumerator is null)
        {
            AppLog.Info("Audio: rebuilding all devices and sessions");
            TeardownAll();
            Initialize(raiseEndpointEvents: true);
        }
        else
        {
            SyncDevices(raiseEndpointEvents: true);
        }
    }

    /// <summary>
    /// Incremental sync with the current device set: drops render devices that went away, adds new ones, and
    /// re-attaches Master/Microphone if the defaults changed.
    /// </summary>
    private void SyncDevices(bool raiseEndpointEvents)
    {
        if (_enumerator is null)
        {
            return;
        }

        Dictionary<string, IMMDevice> current;
        try
        {
            current = EnumerateActiveRenderDevices(_enumerator);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not enumerate output devices", ex);
            return;
        }

        foreach (var gone in _devices.Values.Where(d => !current.ContainsKey(d.Id)).ToList())
        {
            RemoveDevice(gone);
        }

        foreach (var (id, device) in current)
        {
            if (_devices.ContainsKey(id))
            {
                ComHelpers.Release(device);
            }
            else
            {
                AddDevice(id, device);
            }
        }

        _master = SyncEndpoint(_master, EDataFlow.Render, [ERole.Console, ERole.Multimedia], AudioTarget.Master, raiseEndpointEvents);
        _microphone = SyncEndpoint(_microphone, EDataFlow.Capture, [ERole.Communications, ERole.Console, ERole.Multimedia],
            AudioTarget.Microphone, raiseEndpointEvents);
        _defaultRenderId = _master?.DeviceId;
        RequestAppsChanged();
    }

    private static Dictionary<string, IMMDevice> EnumerateActiveRenderDevices(IMMDeviceEnumerator enumerator)
    {
        var result = new Dictionary<string, IMMDevice>(StringComparer.Ordinal);
        enumerator.EnumAudioEndpoints(EDataFlow.Render, DEVICE_STATE_ACTIVE, out var pCollection);
        var collection = ComHelpers.Wrap<IMMDeviceCollection>(pCollection);
        try
        {
            collection.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    collection.Item(i, out var pDevice);
                    device = ComHelpers.Wrap<IMMDevice>(pDevice);
                    device.GetId(out var id);
                    result[id] = device;
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Could not read an output device", ex);
                    ComHelpers.Release(device);
                }
            }
        }
        finally
        {
            ComHelpers.Release(collection);
        }

        return result;
    }

    // =====================================================================================================
    // Devices and sessions (worker thread)
    // =====================================================================================================

    /// <summary>Starts tracking sessions on a render device. Takes ownership of <paramref name="device"/>.</summary>
    private void AddDevice(string id, IMMDevice device)
    {
        var entry = new DeviceEntry(id);
        try
        {
            entry.Manager = ComHelpers.Activate<IAudioSessionManager2>(device, IID_IAudioSessionManager2);
            entry.Sink = new SessionNotificationSink(() => _worker.Post(() =>
            {
                if (_devices.TryGetValue(entry.Id, out var d) && d == entry)
                {
                    ScanSessions(entry);
                }
            }));
            entry.Manager.RegisterSessionNotification(entry.Sink);
            _devices.Add(id, entry);

            // Besides listing existing sessions, this matters for correctness: IAudioSessionNotification only
            // starts firing once a session enumerator has been obtained from the manager.
            ScanSessions(entry);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not track sessions of output device {id}", ex);
            RemoveDevice(entry);
        }
        finally
        {
            ComHelpers.Release(device); // the session manager keeps what it needs
        }
    }

    private void RemoveDevice(DeviceEntry device)
    {
        foreach (var session in device.Sessions.Values.ToList())
        {
            RemoveSession(session, raiseAppsChanged: false);
        }

        if (device.Manager is not null && device.Sink is not null)
        {
            try
            {
                device.Manager.UnregisterSessionNotification(device.Sink);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Could not unregister session notifications of device {device.Id}", ex);
            }
        }

        ComHelpers.Release(device.Manager);
        device.Manager = null;
        device.Sink = null;
        if (_devices.TryGetValue(device.Id, out var d) && d == device)
        {
            _devices.Remove(device.Id);
        }

        RequestAppsChanged();
    }

    /// <summary>Adds sessions of <paramref name="device"/> we don't know yet (de-duplicated by instance identifier).</summary>
    private void ScanSessions(DeviceEntry device)
    {
        if (device.Manager is null)
        {
            return;
        }

        IAudioSessionEnumerator? sessions = null;
        try
        {
            device.Manager.GetSessionEnumerator(out var pEnum);
            sessions = ComHelpers.Wrap<IAudioSessionEnumerator>(pEnum);
            sessions.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                try
                {
                    sessions.GetSession(i, out var pSession);
                    AddSession(device, ComHelpers.Wrap<IAudioSessionControl2>(pSession));
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Could not read an audio session", ex);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not enumerate sessions of device {device.Id}", ex);
            if (IsDeviceInvalidated(ex))
            {
                RequestDeviceSync(full: false);
            }
        }
        finally
        {
            ComHelpers.Release(sessions);
        }
    }

    /// <summary>Starts tracking a session. Takes ownership of <paramref name="control"/> (released if not kept).</summary>
    private void AddSession(DeviceEntry device, IAudioSessionControl2 control)
    {
        SessionEntry? entry = null;
        try
        {
            control.GetState(out var state);
            control.GetSessionInstanceIdentifier(out var instanceId);
            if (state == AudioSessionState.Expired || instanceId is null || device.Sessions.ContainsKey(instanceId))
            {
                ComHelpers.Release(control);
                return;
            }

            var isSystem = control.IsSystemSoundsSession() == S_OK;
            string? exePath = null;
            string? processName = null;
            if (!isSystem)
            {
                control.GetProcessId(out var pid); // may return AUDCLNT_S_NO_SINGLE_PROCESS (a success code)
                processName = ProcessInfo.GetProcessName(pid, out exePath);
                if (processName is null)
                {
                    ComHelpers.Release(control); // process already gone (or pid 0)
                    return;
                }
            }

            control.GetDisplayName(out var displayName);
            entry = new SessionEntry(device, instanceId, control, (ISimpleAudioVolume)control, isSystem, processName, exePath)
            {
                DisplayName = displayName,
            };

            var e = entry;
            entry.Sink = new SessionEventsSink(new SessionEventHandlers
            {
                VolumeChanged = (volume, muted, context) => QueueStateChanged(e.Target, volume, muted, context),
                DisplayNameChanged = name => _worker.Post(() =>
                {
                    e.DisplayName = name;
                    RequestAppsChanged();
                }),
                Gone = () => _worker.Post(() => RemoveSession(e, raiseAppsChanged: true)),
            });
            control.RegisterAudioSessionNotification(entry.Sink);
            device.Sessions.Add(instanceId, entry);
            AppLog.Debug($"Audio: session added: {entry.GroupKey}");
            ApplyRemembered(entry);
            RequestAppsChanged();
            RequestFocusCheck(); // the focused app may just have started playing
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not track an audio session", ex);
            if (entry is not null && device.Sessions.ContainsValue(entry))
            {
                RemoveSession(entry, raiseAppsChanged: true);
            }
            else
            {
                ComHelpers.Release(control);
            }
        }
    }

    private void RemoveSession(SessionEntry session, bool raiseAppsChanged)
    {
        if (session.Removed)
        {
            return;
        }

        session.Removed = true;
        session.Device.Sessions.Remove(session.InstanceId);
        AppLog.Debug($"Audio: session removed: {session.GroupKey}");
        RememberLastSeen(session);
        if (session.Sink is not null)
        {
            try
            {
                session.Control.UnregisterAudioSessionNotification(session.Sink);
            }
            catch (Exception ex)
            {
                // Expected when the device is gone.
                AppLog.Warn($"Could not unregister events of session {session}", ex);
            }
        }

        ComHelpers.Release(session.Control);
        if (raiseAppsChanged)
        {
            RequestAppsChanged();
            RequestFocusCheck(); // the focused app may just have stopped playing
        }
    }

    /// <summary>Applies a value previously requested for this app (or system sounds) to a newly seen session.</summary>
    private void ApplyRemembered(SessionEntry session)
    {
        if (_rememberedVolumes.TryGetValue(session.GroupKey, out var volume))
        {
            TryCom(() => session.Volume.SetMasterVolume(volume, _eventContext), $"apply remembered volume to {session}");
        }

        if (_rememberedMutes.TryGetValue(session.GroupKey, out var muted))
        {
            TryCom(() => session.Volume.SetMute(muted ? 1 : 0, _eventContext), $"apply remembered mute to {session}");
        }
    }

    // =====================================================================================================
    // Endpoints (Master / Microphone) (worker thread)
    // =====================================================================================================

    private EndpointEntry? SyncEndpoint(EndpointEntry? current, EDataFlow flow, ERole[] roles, AudioTarget target, bool raiseEvent)
    {
        IMMDevice? device = null;
        string? id = null;
        try
        {
            foreach (var role in roles)
            {
                var hr = _enumerator!.GetDefaultAudioEndpoint(flow, role, out var pDevice);
                if (hr >= 0 && pDevice != 0)
                {
                    device = ComHelpers.Wrap<IMMDevice>(pDevice);
                    device.GetId(out id);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not get the default device for {target}", ex);
            ComHelpers.Release(device);
            device = null;
            id = null;
        }

        if (current is not null && id == current.DeviceId)
        {
            ComHelpers.Release(device);
            return current; // unchanged
        }

        DetachEndpoint(ref current);
        if (device is null)
        {
            if (raiseEvent)
            {
                AppLog.Info($"Audio: no default device for {target}");
            }

            return null;
        }

        EndpointEntry? entry = new EndpointEntry(id!, target);
        try
        {
            entry.Volume = ComHelpers.Activate<IAudioEndpointVolume>(device, IID_IAudioEndpointVolume);
            entry.Sink = new EndpointVolumeSink((volume, muted, context) => QueueStateChanged(target, volume, muted, context));
            entry.Volume.RegisterControlChangeNotify(entry.Sink);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not attach to the {target} device", ex);
            DetachEndpoint(ref entry);
            return null;
        }
        finally
        {
            ComHelpers.Release(device);
        }

        if (raiseEvent)
        {
            // The default device changed: report its state so the UI/controller can follow.
            var ep = entry.Volume;
            TryCom(() =>
            {
                ep.GetMasterVolumeLevelScalar(out var v);
                ep.GetMute(out var m);
                RaiseStateChanged(new AudioTargetStateChangedEventArgs(target, v, m != 0, isExternal: true));
            }, $"read the new {target} device");
        }

        return entry;
    }

    private static void DetachEndpoint(ref EndpointEntry? endpoint)
    {
        if (endpoint is null)
        {
            return;
        }

        if (endpoint.Volume is not null && endpoint.Sink is not null)
        {
            try
            {
                endpoint.Volume.UnregisterControlChangeNotify(endpoint.Sink);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Could not unregister {endpoint.Target} notifications", ex);
            }
        }

        ComHelpers.Release(endpoint.Volume);
        endpoint = null;
    }

    // =====================================================================================================
    // Get / set (worker thread)
    // =====================================================================================================

    private void ApplyVolume(AudioTarget target, float volume)
    {
        switch (target.Kind)
        {
            case AudioTargetKind.App when target.ProcessName is { } name:
                _rememberedVolumes[name] = volume;
                SetSessionsVolume(name, volume);
                break;
            case AudioTargetKind.FocusedApp when FocusedKey() is { } name:
                if (SessionsOf(name).Count == 0)
                {
                    // Not playing: remember it, so the app starts at this level (and reports it meanwhile).
                    _rememberedVolumes[name] = volume;
                }

                SetSessionsVolume(name, volume);
                break;
            case AudioTargetKind.SystemSounds:
                _rememberedVolumes[SystemSoundsKey] = volume;
                SetSessionsVolume(SystemSoundsKey, volume);
                break;
            case AudioTargetKind.Master or AudioTargetKind.Microphone when Endpoint(target) is { Volume: { } ep }:
                TryCom(() => ep.SetMasterVolumeLevelScalar(volume, _eventContext), $"set {target} volume");
                break;
        }
    }

    private void ApplyMute(AudioTarget target, bool muted)
    {
        switch (target.Kind)
        {
            case AudioTargetKind.App when target.ProcessName is { } name:
                _rememberedMutes[name] = muted;
                SetSessionsMute(name, muted);
                break;
            case AudioTargetKind.FocusedApp when FocusedKey() is { } name:
                if (SessionsOf(name).Count == 0)
                {
                    _rememberedMutes[name] = muted;
                }

                SetSessionsMute(name, muted);
                break;
            case AudioTargetKind.SystemSounds:
                _rememberedMutes[SystemSoundsKey] = muted;
                SetSessionsMute(SystemSoundsKey, muted);
                break;
            case AudioTargetKind.Master or AudioTargetKind.Microphone when Endpoint(target) is { Volume: { } ep }:
                TryCom(() => ep.SetMute(muted ? 1 : 0, _eventContext), $"set {target} mute");
                break;
        }
    }

    private void SetSessionsVolume(string key, float volume)
    {
        foreach (var s in SessionsOf(key))
        {
            TryCom(() => s.Volume.SetMasterVolume(volume, _eventContext), $"set volume of {s}");
        }
    }

    private void SetSessionsMute(string key, bool muted)
    {
        foreach (var s in SessionsOf(key))
        {
            TryCom(() => s.Volume.SetMute(muted ? 1 : 0, _eventContext), $"set mute of {s}");
        }
    }

    private float? ReadVolume(AudioTarget target)
    {
        if (target.Kind is AudioTargetKind.Master or AudioTargetKind.Microphone)
        {
            var ep = Endpoint(target)?.Volume;
            return ep is null ? null : TryCom(() => { ep.GetMasterVolumeLevelScalar(out var v); return (float?)v; }, $"read {target} volume");
        }

        if (GroupKey(target) is not { } key)
        {
            return null;
        }

        return FirstSessionVolume(key) ?? (key == SystemSoundsKey ? null : IdleAppState(key).Volume);
    }

    /// <summary>
    /// The state an app that isn't playing will have once it starts: what we set for it, else what its sessions
    /// last had (Windows restores per-app levels), else the Windows default (100%, not muted).
    /// </summary>
    private (float Volume, bool Muted) IdleAppState(string key)
    {
        _lastSeen.TryGetValue(key, out var seen);
        var known = _lastSeen.ContainsKey(key);
        return (
            _rememberedVolumes.TryGetValue(key, out var v) ? v : known ? seen.Volume : 1f,
            _rememberedMutes.TryGetValue(key, out var m) ? m : known && seen.Muted);
    }

    private void RememberLastSeen(SessionEntry session)
    {
        if (session.IsSystem)
        {
            return;
        }

        try
        {
            session.Volume.GetMasterVolume(out var level);
            session.Volume.GetMute(out var muted);
            _lastSeen[session.GroupKey] = (level, muted != 0);
        }
        catch
        {
            // Session/device already gone: keep whatever we saw last.
        }
    }

    private bool? ReadMute(AudioTarget target)
    {
        if (target.Kind is AudioTargetKind.Master or AudioTargetKind.Microphone)
        {
            var ep = Endpoint(target)?.Volume;
            return ep is null ? null : TryCom(() => { ep.GetMute(out var m); return (bool?)(m != 0); }, $"read {target} mute");
        }

        if (GroupKey(target) is not { } key)
        {
            return null;
        }

        return AllSessionsMuted(key) ?? (key == SystemSoundsKey ? null : IdleAppState(key).Muted);
    }

    private float? FirstSessionVolume(string key)
    {
        foreach (var s in SessionsOf(key))
        {
            var v = TryCom(() => { s.Volume.GetMasterVolume(out var level); return (float?)level; }, $"read volume of {s}");
            if (v is not null)
            {
                return v;
            }
        }

        return null;
    }

    /// <summary>True if every (readable) session is muted; null if there is none.</summary>
    private bool? AllSessionsMuted(string key)
    {
        bool? result = null;
        foreach (var s in SessionsOf(key))
        {
            var m = TryCom(() => { s.Volume.GetMute(out var muted); return (bool?)(muted != 0); }, $"read mute of {s}");
            if (m is not null)
            {
                result = (result ?? true) && m.Value;
            }
        }

        return result;
    }

    private IReadOnlyList<AudioAppInfo> BuildAppList()
    {
        var apps = new List<AudioAppInfo>();
        foreach (var group in OrderedSessions().Where(s => !s.IsSystem).GroupBy(s => s.GroupKey))
        {
            var sessions = group.ToList();
            var exePath = sessions.Select(s => s.ExePath).FirstOrDefault(p => p is not null);
            var displayName = sessions.Select(s => s.DisplayName)
                                  .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n) && !n.StartsWith('@')) // "@dll,-123": resource ref
                              ?? ProcessInfo.GetFileDescription(exePath)
                              ?? group.Key;
            apps.Add(new AudioAppInfo(group.Key, displayName, exePath, FirstSessionVolume(group.Key) ?? 0f, AllSessionsMuted(group.Key) ?? false));
        }

        apps.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return apps;
    }

    private EndpointEntry? Endpoint(AudioTarget target) => target.Kind == AudioTargetKind.Master ? _master : _microphone;

    private string? GroupKey(AudioTarget target) => target.Kind switch
    {
        AudioTargetKind.App => target.ProcessName,
        AudioTargetKind.FocusedApp => FocusedKey(),
        AudioTargetKind.SystemSounds => SystemSoundsKey,
        _ => null,
    };

    /// <summary>
    /// The app FocusedApp refers to: the settled focus (see <see cref="CheckFocus"/>), so a fader moved while
    /// passing through the taskbar or Alt-Tab still controls the app the fader shows.
    /// </summary>
    private string? FocusedKey() => _focusedName ?? ResolveFocusedProcessName();

    /// <summary>The foreground process, or null if there is none or it's one of <see cref="IgnoredFocusProcesses"/>.</summary>
    private static string? ResolveFocusedProcessName()
    {
        var pid = ProcessInfo.GetForegroundProcessId();
        var name = pid == 0 ? null : ProcessInfo.GetProcessName(pid, out _);
        return name is null || IgnoredFocusProcesses.Contains(name) ? null : name;
    }

    /// <summary>All tracked sessions, those on the default output device first. Snapshot (safe to mutate during iteration).</summary>
    private List<SessionEntry> OrderedSessions() =>
        _devices.Values.OrderBy(d => d.Id == _defaultRenderId ? 0 : 1).SelectMany(d => d.Sessions.Values).ToList();

    private List<SessionEntry> SessionsOf(string key) => OrderedSessions().Where(s => s.GroupKey == key).ToList();

    // =====================================================================================================
    // Events
    // =====================================================================================================

    /// <summary>
    /// Called from COM callback threads. Coalesced per target: one fader move hits every session of the app,
    /// and faders move ~100 times/sec, so only the latest state per target is raised (IsExternal is sticky).
    /// </summary>
    private void QueueStateChanged(AudioTarget target, float volume, bool muted, Guid context)
    {
        var isExternal = context != _eventContext;
        bool post;
        lock (_pendingGate)
        {
            post = !_pendingEvents.TryGetValue(target, out var previous);
            isExternal |= previous?.IsExternal ?? false;
            _pendingEvents[target] = new AudioTargetStateChangedEventArgs(target, volume, muted, isExternal);
        }

        if (post)
        {
            _worker.Post(() =>
            {
                AudioTargetStateChangedEventArgs? args;
                lock (_pendingGate)
                {
                    _pendingEvents.Remove(target, out args);
                }

                if (args is not null)
                {
                    RaiseStateChanged(args);
                }
            });
        }
    }

    private void RaiseStateChanged(AudioTargetStateChangedEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            StateChanged?.Invoke(this, args);
        }
        catch (Exception ex)
        {
            AppLog.Warn("StateChanged handler failed", ex);
        }

        if (args.Target is { Kind: AudioTargetKind.App, ProcessName: { } name })
        {
            _lastSeen[name] = (args.Volume, args.Muted);

            // A change to the focused app is also a change to the FocusedApp target.
            if (name == _focusedName)
            {
                _focusedState = (args.Volume, args.Muted);
                RaiseStateChanged(new AudioTargetStateChangedEventArgs(AudioTarget.FocusedApp, args.Volume, args.Muted, args.IsExternal));
            }
        }
    }

    // =====================================================================================================
    // Focus tracking
    // =====================================================================================================

    /// <summary>
    /// Any thread. Debounced: the check runs once the foreground has been stable for <see cref="FocusDebounceMs"/>,
    /// so clicking through the taskbar or Alt-Tabbing past several windows doesn't make faders jump around.
    /// </summary>
    private void RequestFocusCheck()
    {
        if (!_disposed)
        {
            TryChangeTimer(_focusTimer, FocusDebounceMs);
        }
    }

    /// <summary>
    /// Worker thread. Raises StateChanged(FocusedApp) when the focused app changed, or its state changed without a
    /// session event (e.g. it started or stopped playing). IsExternal is true: the FocusedApp target now has a
    /// state we didn't set. Ignored foreground processes (shell, this app) keep the previous app.
    /// </summary>
    private void CheckFocus()
    {
        if (_disposed || ResolveFocusedProcessName() is not { } name)
        {
            return;
        }

        var state = (Volume: ReadVolume(AudioTarget.App(name)) ?? 1f, Muted: ReadMute(AudioTarget.App(name)) ?? false);
        if (name == _focusedName && state == _focusedState)
        {
            return;
        }

        if (name != _focusedName)
        {
            AppLog.Debug($"Focused app: {name} (volume {state.Volume:P0}{(state.Muted ? ", muted" : "")}{(SessionsOf(name).Count == 0 ? ", not playing" : "")})");
        }

        _focusedName = name;
        _focusedState = state;
        RaiseStateChanged(new AudioTargetStateChangedEventArgs(AudioTarget.FocusedApp, state.Volume, state.Muted, isExternal: true));
    }

    private void RequestAppsChanged() => TryChangeTimer(_appsChangedTimer, AppsChangedDebounceMs);

    /// <summary>Raises AppsChanged if the visible app list or the device set actually changed since last time.</summary>
    private void RaiseAppsChangedIfNeeded()
    {
        var signature = ComputeAppsSignature();
        if (signature == _lastAppsSignature || _disposed)
        {
            return;
        }

        _lastAppsSignature = signature;
        try
        {
            AppsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppLog.Warn("AppsChanged handler failed", ex);
        }
    }

    /// <summary>Identifies what AppsChanged subscribers can see: apps (and their names) plus the device set.</summary>
    private string ComputeAppsSignature()
    {
        var apps = OrderedSessions().Where(s => !s.IsSystem)
            .GroupBy(s => s.GroupKey)
            .Select(g => g.Key + "=" + g.Select(s => s.DisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)))
            .Order(StringComparer.Ordinal);
        return string.Join("\n", apps) + "\n#" + string.Join("|", _devices.Keys.Order(StringComparer.Ordinal)) +
               "\n#" + _master?.DeviceId + "|" + _microphone?.DeviceId;
    }

    // =====================================================================================================
    // Helpers
    // =====================================================================================================

    private static void TryChangeTimer(Timer timer, int dueMs)
    {
        try
        {
            timer.Change(dueMs, Timeout.Infinite); // restart: trailing-edge debounce
        }
        catch (ObjectDisposedException)
        {
            // Disposing.
        }
    }

    private void TryCom(Action action, string what) => TryCom<object?>(() =>
    {
        action();
        return null;
    }, what);

    /// <summary>Runs a COM call; on failure logs, schedules a rebuild (device likely invalidated) and returns default.</summary>
    private T? TryCom<T>(Func<T> func, string what)
    {
        try
        {
            return func();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Audio: could not {what}", ex);
            RequestDeviceSync(full: !IsDeviceInvalidated(ex));
            return default;
        }
    }

    private static bool IsDeviceInvalidated(Exception ex) => ex.HResult == AUDCLNT_E_DEVICE_INVALIDATED;

    // =====================================================================================================
    // Tracking records (worker-owned)
    // =====================================================================================================

    private sealed class DeviceEntry(string id)
    {
        public string Id { get; } = id;

        public IAudioSessionManager2? Manager { get; set; }

        public SessionNotificationSink? Sink { get; set; }

        /// <summary>Keyed by session instance identifier.</summary>
        public Dictionary<string, SessionEntry> Sessions { get; } = new(StringComparer.Ordinal);
    }

    private sealed class SessionEntry(
        DeviceEntry device,
        string instanceId,
        IAudioSessionControl2 control,
        ISimpleAudioVolume volume,
        bool isSystem,
        string? processName,
        string? exePath)
    {
        public DeviceEntry Device { get; } = device;

        public string InstanceId { get; } = instanceId;

        /// <summary>The COM wrapper; <see cref="Volume"/> is the same object cast to another interface.</summary>
        public IAudioSessionControl2 Control { get; } = control;

        public ISimpleAudioVolume Volume { get; } = volume;

        public bool IsSystem { get; } = isSystem;

        public string? ExePath { get; } = exePath;

        public string GroupKey { get; } = isSystem ? SystemSoundsKey : processName!;

        /// <summary>Immutable; read from COM callback threads.</summary>
        public AudioTarget Target { get; } = isSystem ? AudioTarget.SystemSounds : AudioTarget.App(processName!);

        public string? DisplayName { get; set; }

        public SessionEventsSink? Sink { get; set; }

        public bool Removed { get; set; }

        public override string ToString() => $"{GroupKey} [{InstanceId}]";
    }

    private sealed class EndpointEntry(string deviceId, AudioTarget target)
    {
        public string DeviceId { get; } = deviceId;

        public AudioTarget Target { get; } = target;

        public IAudioEndpointVolume? Volume { get; set; }

        public EndpointVolumeSink? Sink { get; set; }
    }
}
