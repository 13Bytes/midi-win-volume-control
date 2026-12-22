using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

// Minimal Windows Core Audio (MMDevice / WASAPI session / endpoint volume) COM definitions.
//
// Why our own interop instead of NAudio's wrappers: NAudio.Wasapi 3.x exposes no way to pass an event-context
// GUID to SetMasterVolume/SetMute (needed to tell our own changes from external ones), does not expose
// IAudioSessionNotification registration with control over threading, and caches RCWs in ways that make
// deterministic release awkward. These source-generated ([GeneratedComInterface]) definitions are small and give
// full control. Rules followed here:
//  * Vtable order must match the Windows SDK headers exactly. Interfaces are "flattened" (base-interface methods are
//    redeclared in order) so no generated-interface inheritance is needed. Methods we never call still occupy their slot.
//  * COM objects we keep are returned as raw pointers (out nint) and wrapped by ComHelpers.Wrap with
//    CreateObjectFlags.UniqueInstance, so every wrapper owns exactly one reference and can be released
//    deterministically with ComHelpers.Release, without ComWrappers identity caching surprises.
//  * LPCGUID parameters we receive in callbacks are raw pointers (may be null).
namespace MidiControl.Audio.Interop;

internal enum EDataFlow
{
    Render = 0,
    Capture = 1,
    All = 2,
}

internal enum ERole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}

internal enum AudioSessionState
{
    Inactive = 0,
    Active = 1,
    Expired = 2,
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid FormatId;
    public int PropertyId;
}

/// <summary>Layout of AUDIO_VOLUME_NOTIFICATION_DATA (only the fixed part; channel volumes follow).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AudioVolumeNotificationData
{
    public Guid EventContext;
    public int Muted; // BOOL
    public float MasterVolume;
    public uint Channels;
}

internal static class CoreAudioConstants
{
    public const uint DEVICE_STATE_ACTIVE = 0x1;
    public const uint CLSCTX_ALL = 0x17; // INPROC_SERVER | INPROC_HANDLER | LOCAL_SERVER | REMOTE_SERVER

    public const int S_OK = 0;
    public const int S_FALSE = 1;
    public const int E_NOTFOUND = unchecked((int)0x80070490);
    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);

    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    public static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
internal partial interface IMMDeviceEnumerator
{
    void EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out nint devices);

    // Returns E_NOTFOUND when there is no default device for that flow/role.
    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out nint endpoint);

    void GetDevice(string id, out nint device);

    void RegisterEndpointNotificationCallback(IMMNotificationClient client);

    void UnregisterEndpointNotificationCallback(IMMNotificationClient client);
}

[GeneratedComInterface]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
internal partial interface IMMDeviceCollection
{
    void GetCount(out uint count);

    void Item(uint index, out nint device);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
internal partial interface IMMDevice
{
    void Activate(in Guid iid, uint clsCtx, nint activationParams, out nint instance);

    void OpenPropertyStore(uint access, out nint properties);

    void GetId(out string id);

    void GetState(out uint state);
}

/// <summary>Implemented by us. Callbacks arrive on arbitrary threads; must not block or call back into Core Audio.</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
internal partial interface IMMNotificationClient
{
    [PreserveSig]
    int OnDeviceStateChanged(string? deviceId, uint newState);

    [PreserveSig]
    int OnDeviceAdded(string? deviceId);

    [PreserveSig]
    int OnDeviceRemoved(string? deviceId);

    [PreserveSig]
    int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId);

    [PreserveSig]
    int OnPropertyValueChanged(string? deviceId, PropertyKey key);
}

[GeneratedComInterface]
[Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
internal partial interface IAudioEndpointVolume
{
    void RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);

    void UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);

    void GetChannelCount(out uint count);

    void SetMasterVolumeLevel(float levelDb, in Guid eventContext);

    void SetMasterVolumeLevelScalar(float level, in Guid eventContext);

    void GetMasterVolumeLevel(out float levelDb);

    void GetMasterVolumeLevelScalar(out float level);

    void SetChannelVolumeLevel(uint channel, float levelDb, in Guid eventContext);

    void SetChannelVolumeLevelScalar(uint channel, float level, in Guid eventContext);

    void GetChannelVolumeLevel(uint channel, out float levelDb);

    void GetChannelVolumeLevelScalar(uint channel, out float level);

    void SetMute(int mute, in Guid eventContext);

    void GetMute(out int mute);

    // (GetVolumeStepInfo, VolumeStepUp, VolumeStepDown, QueryHardwareSupport, GetVolumeRange follow; unused.)
}

/// <summary>Implemented by us. <paramref name="notifyData"/> points to AUDIO_VOLUME_NOTIFICATION_DATA, valid only during the call.</summary>
[GeneratedComInterface]
[Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
internal partial interface IAudioEndpointVolumeCallback
{
    [PreserveSig]
    int OnNotify(nint notifyData);
}

/// <summary>IAudioSessionManager2, flattened (first two methods belong to IAudioSessionManager).</summary>
[GeneratedComInterface]
[Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
internal partial interface IAudioSessionManager2
{
    void GetAudioSessionControl(nint sessionGuid, uint streamFlags, out nint sessionControl);

    void GetSimpleAudioVolume(nint sessionGuid, uint streamFlags, out nint audioVolume);

    void GetSessionEnumerator(out nint sessionEnum);

    void RegisterSessionNotification(IAudioSessionNotification sessionNotification);

    void UnregisterSessionNotification(IAudioSessionNotification sessionNotification);

    // (RegisterDuckNotification, UnregisterDuckNotification follow; unused.)
}

[GeneratedComInterface]
[Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
internal partial interface IAudioSessionEnumerator
{
    void GetCount(out int count);

    void GetSession(int index, out nint session);
}

/// <summary>IAudioSessionControl2, flattened (first nine methods belong to IAudioSessionControl).</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
internal partial interface IAudioSessionControl2
{
    void GetState(out AudioSessionState state);

    void GetDisplayName(out string? name);

    void SetDisplayName(string value, in Guid eventContext);

    void GetIconPath(out string? path);

    void SetIconPath(string value, in Guid eventContext);

    void GetGroupingParam(out Guid groupingId);

    void SetGroupingParam(in Guid groupingId, in Guid eventContext);

    void RegisterAudioSessionNotification(IAudioSessionEvents newNotifications);

    void UnregisterAudioSessionNotification(IAudioSessionEvents newNotifications);

    void GetSessionIdentifier(out string? id);

    void GetSessionInstanceIdentifier(out string? id);

    void GetProcessId(out uint pid);

    /// <summary>S_OK = system sounds session, S_FALSE = not.</summary>
    [PreserveSig]
    int IsSystemSoundsSession();

    void SetDuckingPreference(int optOut);
}

[GeneratedComInterface]
[Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
internal partial interface ISimpleAudioVolume
{
    void SetMasterVolume(float level, in Guid eventContext);

    void GetMasterVolume(out float level);

    void SetMute(int mute, in Guid eventContext);

    void GetMute(out int mute);
}

/// <summary>Implemented by us. Callbacks arrive on arbitrary threads; must not block or call back into Core Audio.</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8")]
internal partial interface IAudioSessionEvents
{
    [PreserveSig]
    int OnDisplayNameChanged(string? newDisplayName, nint eventContext);

    [PreserveSig]
    int OnIconPathChanged(string? newIconPath, nint eventContext);

    [PreserveSig]
    int OnSimpleVolumeChanged(float newVolume, int newMute, nint eventContext);

    [PreserveSig]
    int OnChannelVolumeChanged(uint channelCount, nint newChannelVolumeArray, uint changedChannel, nint eventContext);

    [PreserveSig]
    int OnGroupingParamChanged(nint newGroupingParam, nint eventContext);

    [PreserveSig]
    int OnStateChanged(AudioSessionState newState);

    [PreserveSig]
    int OnSessionDisconnected(int disconnectReason);
}

/// <summary>Implemented by us. <paramref name="newSession"/> is an IAudioSessionControl* (borrowed, not AddRef'd for us).</summary>
[GeneratedComInterface]
[Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08")]
internal partial interface IAudioSessionNotification
{
    [PreserveSig]
    int OnSessionCreated(nint newSession);
}
