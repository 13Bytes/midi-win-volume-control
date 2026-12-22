using System.Runtime.InteropServices.Marshalling;
using MidiControl.Core;

// COM callback implementations. Core Audio invokes these on its own threads (RPC/worker threads), sometimes while
// holding internal locks. They therefore only copy the arguments and hand them to a delegate that posts work to the
// AudioService worker thread; they never call into Core Audio synchronously and never let an exception escape.
namespace MidiControl.Audio.Interop;

[GeneratedComClass]
internal sealed partial class DeviceNotificationSink(Action onDevicesChanged) : IMMNotificationClient
{
    public int OnDeviceStateChanged(string? deviceId, uint newState) => Fire();

    public int OnDeviceAdded(string? deviceId) => Fire();

    public int OnDeviceRemoved(string? deviceId) => Fire();

    public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId) => Fire();

    // Fires constantly (names, formats, jack info...): not interesting for us.
    public int OnPropertyValueChanged(string? deviceId, PropertyKey key) => CoreAudioConstants.S_OK;

    private int Fire()
    {
        CallbackGuard.Run(onDevicesChanged);
        return CoreAudioConstants.S_OK;
    }
}

[GeneratedComClass]
internal sealed partial class EndpointVolumeSink(Action<float, bool, Guid> onChanged) : IAudioEndpointVolumeCallback
{
    public unsafe int OnNotify(nint notifyData)
    {
        if (notifyData != 0)
        {
            // Copy out now: the buffer is only valid for the duration of this call.
            var data = *(AudioVolumeNotificationData*)notifyData;
            CallbackGuard.Run(() => onChanged(data.MasterVolume, data.Muted != 0, data.EventContext));
        }

        return CoreAudioConstants.S_OK;
    }
}

[GeneratedComClass]
internal sealed partial class SessionNotificationSink(Action onSessionCreated) : IAudioSessionNotification
{
    // We don't keep the borrowed pointer: the worker re-enumerates the device's sessions instead, which also
    // de-duplicates and catches anything we might otherwise have missed.
    public int OnSessionCreated(nint newSession)
    {
        CallbackGuard.Run(onSessionCreated);
        return CoreAudioConstants.S_OK;
    }
}

internal sealed class SessionEventHandlers
{
    public required Action<float, bool, Guid> VolumeChanged { get; init; }

    public required Action<string?> DisplayNameChanged { get; init; }

    /// <summary>Session expired or was disconnected (device removed, server shut down, session logged off...).</summary>
    public required Action Gone { get; init; }
}

[GeneratedComClass]
internal sealed partial class SessionEventsSink(SessionEventHandlers handlers) : IAudioSessionEvents
{
    public int OnDisplayNameChanged(string? newDisplayName, nint eventContext)
    {
        CallbackGuard.Run(() => handlers.DisplayNameChanged(newDisplayName));
        return CoreAudioConstants.S_OK;
    }

    public int OnIconPathChanged(string? newIconPath, nint eventContext) => CoreAudioConstants.S_OK;

    public int OnSimpleVolumeChanged(float newVolume, int newMute, nint eventContext)
    {
        var context = ComHelpers.ReadGuid(eventContext);
        CallbackGuard.Run(() => handlers.VolumeChanged(newVolume, newMute != 0, context));
        return CoreAudioConstants.S_OK;
    }

    public int OnChannelVolumeChanged(uint channelCount, nint newChannelVolumeArray, uint changedChannel, nint eventContext) =>
        CoreAudioConstants.S_OK;

    public int OnGroupingParamChanged(nint newGroupingParam, nint eventContext) => CoreAudioConstants.S_OK;

    public int OnStateChanged(AudioSessionState newState)
    {
        if (newState == AudioSessionState.Expired)
        {
            CallbackGuard.Run(handlers.Gone);
        }

        return CoreAudioConstants.S_OK;
    }

    // Never unregister or release anything from here: doing so synchronously deadlocks inside Core Audio.
    public int OnSessionDisconnected(int disconnectReason)
    {
        CallbackGuard.Run(handlers.Gone);
        return CoreAudioConstants.S_OK;
    }
}

internal static class CallbackGuard
{
    public static void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Audio callback failed", ex);
        }
    }
}
