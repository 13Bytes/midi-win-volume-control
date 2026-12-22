using System.Windows;
using System.Windows.Controls;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using MidiControl.Core.Audio;

namespace MidiControl.App.Services;

/// <summary>
/// The notification-area icon: double-click opens settings; context menu with Open settings / Mute microphone / Exit.
/// The icon and tooltip reflect the microphone mute state and the MIDI connection. Must be used on the UI thread;
/// service events are marshalled onto the dispatcher.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly AppHost _host;
    private readonly Action _showSettings;
    private readonly Action _exit;
    private readonly TaskbarIcon _icon;
    private readonly MenuItem _muteItem;
    private bool? _micMuted;
    private TrayIconState? _iconState;
    private bool _disposed;

    public TrayIconController(AppHost host, Action showSettings, Action exit)
    {
        _host = host;
        _showSettings = showSettings;
        _exit = exit;

        var open = new MenuItem { Header = "Open settings", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => _showSettings();
        _muteItem = new MenuItem { Header = "Mute microphone" };
        _muteItem.Click += (_, _) => ToggleMic();
        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => _exit();

        var menu = new ContextMenu();
        menu.Items.Add(open);
        menu.Items.Add(_muteItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);
        menu.Opened += (_, _) => RefreshMic();

        _icon = new TaskbarIcon
        {
            ContextMenu = menu,
            MenuActivation = PopupActivationMode.RightClick,
            ToolTipText = "MidiControl",
        };
        _icon.TrayMouseDoubleClick += (_, _) => _showSettings();

        _host.Audio.StateChanged += OnAudioStateChanged;
        _host.Midi.ConnectionChanged += OnMidiConnectionChanged;
        _host.Problems.Changed += OnProblemsChanged;

        RefreshMic();
        UpdateVisuals();

        // Created from code (not in a visual tree), so it must be forced into existence.
        // No "efficiency mode": it would lower our priority and add MIDI latency.
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    public void ShowNotification(string title, string message)
    {
        try
        {
            _icon.ShowNotification(title, message, NotificationIcon.Warning);
        }
        catch (Exception ex)
        {
            Core.AppLog.Warn("Could not show tray notification", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.Audio.StateChanged -= OnAudioStateChanged;
        _host.Midi.ConnectionChanged -= OnMidiConnectionChanged;
        _host.Problems.Changed -= OnProblemsChanged;
        _icon.Dispose();
    }

    private void OnAudioStateChanged(object? sender, AudioTargetStateChangedEventArgs e)
    {
        if (e.Target.Kind != AudioTargetKind.Microphone)
        {
            return;
        }

        var muted = e.Muted;
        Post(() =>
        {
            _micMuted = muted;
            UpdateVisuals();
        });
    }

    private void OnMidiConnectionChanged(object? sender, EventArgs e) => Post(UpdateVisuals);

    private void OnProblemsChanged(object? sender, EventArgs e) => UpdateVisuals();

    private void RefreshMic()
    {
        _micMuted = _host.Problems.Try("mic", "Could not read the microphone mute state",
            () => _host.Audio.GetMute(AudioTarget.Microphone), null);
        UpdateVisuals();
    }

    private void ToggleMic()
    {
        var target = !(_micMuted ?? false);
        if (_host.Problems.Try("mic", "Could not change the microphone mute state",
                () => _host.Audio.SetMute(AudioTarget.Microphone, target)))
        {
            _micMuted = target;
        }

        UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        if (_disposed)
        {
            return;
        }

        _muteItem.IsChecked = _micMuted == true;

        var connection = StatusText.InputState(_host.Midi);
        var state = _micMuted == true ? TrayIconState.MicMuted
            : connection == StatusText.Connection.Disconnected ? TrayIconState.Disconnected
            : TrayIconState.Normal;
        if (state != _iconState)
        {
            _iconState = state;
            _icon.Icon = TrayIconRenderer.RenderIcon(state);
        }

        var tip = $"MidiControl{(_host.IsDemo ? " (demo)" : "")}\n{StatusText.MidiSummary(_host.Midi)}\n{StatusText.Mic(_micMuted)}";
        var problems = _host.Problems.Problems.Count;
        if (problems > 0)
        {
            tip += $"\n⚠ {problems} problem{(problems == 1 ? "" : "s")} — open settings";
        }

        // Shell limit for notification-icon tooltips is 127 characters.
        _icon.ToolTipText = tip.Length > 127 ? tip[..126] + "…" : tip;
    }

    private void Post(Action action)
    {
        var dispatcher = _icon.Dispatcher;
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
