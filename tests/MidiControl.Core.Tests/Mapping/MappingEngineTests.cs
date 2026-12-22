using System.Diagnostics;
using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Mapping;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Tests.Mapping;

public sealed class MappingEngineTests : IDisposable
{
    private static readonly MidiControlId Fader1 = new(MidiControlKind.ControlChange, 0, 1);
    private static readonly MidiControlId Fader2 = new(MidiControlKind.ControlChange, 0, 2);
    private static readonly MidiControlId Knob5 = new(MidiControlKind.ControlChange, 0, 5);
    private static readonly MidiControlId Button1 = new(MidiControlKind.Note, 0, 40);
    private static readonly MidiControlId Led1 = new(MidiControlKind.Note, 0, 41);
    private static readonly MidiControlId Led2 = new(MidiControlKind.Note, 0, 42);
    private static readonly MidiControlId Pitch = new(MidiControlKind.PitchBend, 0, 0);

    private static readonly AudioTarget Spotify = AudioTarget.App("spotify");
    private static readonly AudioTarget Discord = AudioTarget.App("discord");
    private static readonly AudioTarget Ghost = AudioTarget.App("not-running");
    private static readonly AudioTarget Mic = AudioTarget.Microphone;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly FakeMidiService _midi = new();
    private readonly FakeAudioService _audio = new();
    private readonly ManualTimeProvider _time = new();
    private readonly MappingEngine _engine;

    public MappingEngineTests()
    {
        _engine = new MappingEngine(_midi, _audio, _time);
    }

    public void Dispose()
    {
        _engine.Dispose();
        _audio.Dispose();
    }

    // ------------------------------------------------------------------ helpers

    private Task Idle() => _engine.WhenIdleAsync().WaitAsync(Timeout);

    /// <summary>Starts the engine with the bindings, drains it, then clears recorded calls and sends.</summary>
    private async Task StartWith(params Binding[] bindings)
    {
        _engine.UpdateBindings(bindings);
        _engine.Start();
        await Idle();
        _midi.ClearSent();
        _audio.ClearCalls();
    }

    private async Task Fader(MidiControlId control, double value)
    {
        _midi.CcValue(control.Number, value, control.Channel);
        await Idle();
    }

    private async Task Press(MidiControlId button)
    {
        _midi.NoteOn(button.Number, button.Channel);
        await Idle();
    }

    private async Task Release(MidiControlId button)
    {
        _midi.NoteOff(button.Number, button.Channel);
        await Idle();
    }

    private static Binding Vol(MidiControlId control, params AudioTarget[] targets) =>
        new() { Name = "vol", Control = control, Action = BindingAction.Volume, Targets = [.. targets] };

    private static Binding Btn(MidiControlId control, BindingAction action, params AudioTarget[] targets) =>
        new() { Name = "btn", Control = control, Action = action, Targets = [.. targets] };

    private float[] VolumesSetOn(AudioTarget target) =>
        [.. _audio.VolumeCalls.Where(c => c.Target == target).Select(c => c.Volume)];

    private bool[] MutesSetOn(AudioTarget target) =>
        [.. _audio.MuteCalls.Where(c => c.Target == target).Select(c => c.Muted)];

    // ------------------------------------------------------------------ routing & volume

    [Fact]
    public async Task Fader_SetsVolumeOnEveryTarget()
    {
        _audio.Add(Spotify).Add(Discord);
        await StartWith(Vol(Fader1, Spotify, Discord));

        await Fader(Fader1, 0.3);

        Assert.Equal(0.3, _audio.Volume(Spotify), 4);
        Assert.Equal(0.3, _audio.Volume(Discord), 4);
    }

    [Fact]
    public async Task SeveralBindingsOnOneControl_AreAllApplied()
    {
        _audio.Add(Spotify).Add(Discord);
        var inverted = Vol(Fader1, Discord);
        inverted.Invert = true;
        await StartWith(Vol(Fader1, Spotify), inverted);

        await Fader(Fader1, 0.25);

        Assert.Equal(0.25, _audio.Volume(Spotify), 4);
        Assert.Equal(0.75, _audio.Volume(Discord), 4);
    }

    [Fact]
    public async Task OtherControlsAndChannels_AreIgnored()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));

        _midi.CcValue(Fader1.Number, 0.9, channel: 3);
        _midi.CcValue(Fader2.Number, 0.9);
        _midi.NoteOn(Fader1.Number);
        await Idle();

        Assert.Empty(_audio.VolumeCalls);
    }

    [Fact]
    public async Task SetsVolumeOnTargetsThatDoNotExist()
    {
        await StartWith(Vol(Fader1, Ghost));

        await Fader(Fader1, 0.4);

        Assert.Equal([0.4f], VolumesSetOn(Ghost));
    }

    [Theory]
    [InlineData(0.5, 1.0, false, 0.5)]
    [InlineData(0.5, 2.0, false, 0.25)]
    [InlineData(0.25, 2.0, true, 0.5625)]
    [InlineData(1.0, 2.0, true, 0.0)]
    [InlineData(0.0, 3.0, true, 1.0)]
    [InlineData(0.5, 0.0, false, 0.5)] // exponent <= 0 -> linear
    [InlineData(0.5, -2.0, false, 0.5)]
    public async Task CurveAndInvert(double fader, double exponent, bool invert, double expectedVolume)
    {
        _audio.Add(Spotify);
        var b = Vol(Fader1, Spotify);
        b.CurveExponent = exponent;
        b.Invert = invert;
        await StartWith(b);

        await Fader(Fader1, fader);

        Assert.Equal(expectedVolume, _audio.Volume(Spotify), 4);
    }

    [Fact]
    public async Task DisabledBinding_IsIgnored()
    {
        _audio.Add(Spotify).Add(Mic, muted: true);
        var vol = Vol(Fader1, Spotify);
        vol.Enabled = false;
        var btn = Btn(Button1, BindingAction.ToggleMute, Mic);
        btn.Enabled = false;
        _engine.UpdateBindings([vol, btn]);
        _engine.Start();
        await Idle();

        await Fader(Fader1, 0.9);
        await Press(Button1);

        Assert.Empty(_audio.VolumeCalls);
        Assert.Empty(_audio.MuteCalls);
        Assert.Empty(_midi.Sent);
    }

    [Fact]
    public async Task BeforeStart_MessagesAreNotApplied_ButActivityIsRaised()
    {
        _audio.Add(Spotify);
        var activity = 0;
        _engine.MidiActivity += (_, _) => Interlocked.Increment(ref activity);
        _engine.UpdateBindings([Vol(Fader1, Spotify)]);

        _midi.CcValue(Fader1.Number, 0.9);
        await Idle();

        Assert.Equal(1, activity);
        Assert.Empty(_audio.VolumeCalls);
    }

    [Fact]
    public async Task MidiActivity_RaisedForEveryMessage_IncludingUnbound()
    {
        var events = new List<MidiInputEvent>();
        _engine.MidiActivity += (_, e) => { lock (events) { events.Add(e); } };
        await StartWith();

        _midi.Cc(7, 100);
        _midi.NoteOn(1);
        _midi.NoteOff(1);

        Assert.Equal(3, events.Count);
        Assert.Equal(new MidiControlId(MidiControlKind.ControlChange, 0, 7), events[0].Control);
        Assert.Equal(100, events[0].RawValue);
    }

    [Fact]
    public async Task UpdateBindings_CopiesTheList()
    {
        _audio.Add(Spotify).Add(Discord);
        var b = Vol(Fader1, Spotify);
        var list = new List<Binding> { b };
        await StartWith([.. list]);
        _engine.UpdateBindings(list);
        await Idle();

        b.Targets.Add(Discord);
        b.Control = Fader2;
        list.Add(Vol(Fader2, Discord));
        await Fader(Fader1, 0.2);
        await Fader(Fader2, 0.2);

        Assert.Equal([0.2f], VolumesSetOn(Spotify));
        Assert.Empty(VolumesSetOn(Discord));
    }

    [Fact]
    public async Task UpdateBindings_ReplacesBindings()
    {
        _audio.Add(Spotify).Add(Discord);
        await StartWith(Vol(Fader1, Spotify));

        _engine.UpdateBindings([Vol(Fader1, Discord)]);
        await Idle();
        await Fader(Fader1, 0.6);

        Assert.Empty(VolumesSetOn(Spotify));
        Assert.Equal([0.6f], VolumesSetOn(Discord));
    }

    // ------------------------------------------------------------------ worker: coalescing & ordering

    [Fact]
    public async Task FaderMessages_AreCoalesced_LatestValueWins()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));
        using var gate = new ManualResetEventSlim(false);
        _audio.SetVolumeGate = gate;

        _midi.CcValue(Fader1.Number, 0.01);
        Assert.True(_audio.SetVolumeEntered.Wait(Timeout)); // worker is now blocked inside SetVolume
        for (var i = 1; i <= 100; i++)
        {
            _midi.CcValue(Fader1.Number, i / 100.0);
        }

        gate.Set();
        await Idle();

        var calls = VolumesSetOn(Spotify);
        Assert.Equal(2, calls.Length); // the first value, then only the latest of the 100 queued ones
        Assert.Equal(1.0f, calls[^1]);
        Assert.Equal(1.0, _audio.Volume(Spotify), 4);
    }

    [Fact]
    public async Task MidiCallback_IsNotBlockedByAudioCalls()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));
        using var gate = new ManualResetEventSlim(false);
        _audio.SetVolumeGate = gate;

        _midi.CcValue(Fader1.Number, 0.5);
        Assert.True(_audio.SetVolumeEntered.Wait(Timeout));

        // The worker is blocked; pushing more messages must return immediately.
        var sw = Stopwatch.StartNew();
        _midi.CcValue(Fader1.Number, 0.6);
        _midi.NoteOn(Button1.Number);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1));

        gate.Set();
        await Idle();
    }

    [Fact]
    public async Task ButtonMessages_AreNeitherDroppedNorReordered()
    {
        _audio.Add(Spotify).Add(Mic);
        await StartWith(Vol(Fader1, Spotify), Btn(Button1, BindingAction.PushToMute, Mic));
        using var gate = new ManualResetEventSlim(false);
        _audio.SetVolumeGate = gate;

        _midi.CcValue(Fader1.Number, 0.5);
        Assert.True(_audio.SetVolumeEntered.Wait(Timeout));
        _midi.NoteOn(Button1.Number);
        _midi.NoteOff(Button1.Number);
        _midi.NoteOn(Button1.Number);
        _midi.NoteOff(Button1.Number);
        _midi.NoteOn(Button1.Number);

        gate.Set();
        await Idle();

        Assert.Equal([true, false, true, false, true], MutesSetOn(Mic));
        Assert.True(_audio.Muted(Mic));
    }

    // ------------------------------------------------------------------ soft takeover

    private static Binding Soft(MidiControlId control, params AudioTarget[] targets)
    {
        var b = Vol(control, targets);
        b.SoftTakeover = true;
        return b;
    }

    [Fact]
    public async Task SoftTakeover_IgnoresFaderUntilItCrossesCurrentVolume_Upwards()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Soft(Fader1, Spotify));

        await Fader(Fader1, 0.1);
        await Fader(Fader1, 0.2);
        Assert.Empty(_audio.VolumeCalls);
        Assert.Equal(0.5, _audio.Volume(Spotify), 4);

        await Fader(Fader1, 0.6); // crossed 0.5
        await Fader(Fader1, 0.7);

        Assert.Equal([0.6f, 0.7f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task SoftTakeover_CrossingDownwards()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Soft(Fader1, Spotify));

        await Fader(Fader1, 0.9);
        Assert.Empty(_audio.VolumeCalls);

        await Fader(Fader1, 0.1);

        Assert.Equal([0.1f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task SoftTakeover_EngagesWhenCloseEnough()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Soft(Fader1, Spotify));

        await Fader(Fader1, 0.52);

        Assert.Equal([0.52f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task SoftTakeover_ComparesInFaderSpace_WithCurveAndInvert()
    {
        _audio.Add(Spotify, volume: 0.25f).Add(Discord, volume: 0.25f);
        var curved = Soft(Fader1, Spotify);
        curved.CurveExponent = 2; // volume 0.25 <-> fader 0.5
        var inverted = Soft(Fader2, Discord);
        inverted.Invert = true; // volume 0.25 <-> fader 0.75
        await StartWith(curved, inverted);

        await Fader(Fader1, 0.3); // would be volume 0.09 - far from fader 0.5
        await Fader(Fader2, 0.3); // fader space 0.3 vs 0.75
        Assert.Empty(_audio.VolumeCalls);

        await Fader(Fader1, 0.49);
        await Fader(Fader2, 0.76);

        Assert.Equal(0.49 * 0.49, VolumesSetOn(Spotify).Single(), 4);
        Assert.Equal(0.24, VolumesSetOn(Discord).Single(), 4);
    }

    [Fact]
    public async Task SoftTakeover_UsesFirstExistingTarget_AndEngagesImmediatelyIfNoneExists()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Soft(Fader1, Ghost, Spotify), Soft(Fader2, Ghost));

        await Fader(Fader1, 0.1); // compared against Spotify (0.5): ignored
        await Fader(Fader2, 0.9); // no target exists: applied

        Assert.Empty(VolumesSetOn(Spotify));
        Assert.Equal([0.9f], VolumesSetOn(Ghost));
    }

    [Fact]
    public async Task SoftTakeover_DisengagesOnExternalChange()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Soft(Fader1, Spotify));
        await Fader(Fader1, 0.5);
        Assert.Equal([0.5f], VolumesSetOn(Spotify));

        _audio.ExternalChange(Spotify, volume: 0.9f);
        await Idle();
        _audio.ClearCalls();

        await Fader(Fader1, 0.55);
        await Fader(Fader1, 0.6);
        Assert.Empty(_audio.VolumeCalls);
        Assert.Equal(0.9, _audio.Volume(Spotify), 4);

        await Fader(Fader1, 0.95); // crossed 0.9

        Assert.Equal([0.95f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task SoftTakeover_StaysEngagedOnOwnChanges()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Soft(Fader1, Spotify));
        await Fader(Fader1, 0.5);

        _audio.RaiseUnchanged(Spotify, isExternal: false);
        await Idle();
        await Fader(Fader1, 0.1);
        await Fader(Fader1, 0.9);

        Assert.Equal([0.5f, 0.1f, 0.9f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task SoftTakeover_ExternalChangeOnOtherTarget_DoesNotDisengage()
    {
        _audio.Add(Spotify, volume: 0.5f).Add(Discord);
        await StartWith(Soft(Fader1, Spotify));
        await Fader(Fader1, 0.5);

        _audio.ExternalChange(Discord, volume: 0.1f);
        await Idle();
        await Fader(Fader1, 0.9);

        Assert.Equal([0.5f, 0.9f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task WithoutSoftTakeover_FaderJumpsImmediately()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(Vol(Fader1, Spotify));

        await Fader(Fader1, 0.1);

        Assert.Equal([0.1f], VolumesSetOn(Spotify));
    }

    // ------------------------------------------------------------------ buttons

    [Fact]
    public async Task ToggleMute_TogglesOnPress_IgnoresRelease()
    {
        _audio.Add(Mic, muted: false);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Mic));

        await Press(Button1);
        Assert.True(_audio.Muted(Mic));
        await Release(Button1);
        Assert.True(_audio.Muted(Mic));
        await Press(Button1);
        Assert.False(_audio.Muted(Mic));

        Assert.Equal([true, false], MutesSetOn(Mic));
    }

    [Fact]
    public async Task ToggleMute_CcButton_UsesPressThreshold()
    {
        _audio.Add(Mic, muted: false);
        await StartWith(Btn(Knob5, BindingAction.ToggleMute, Mic));

        _midi.Cc(Knob5.Number, 127);
        _midi.Cc(Knob5.Number, 0);
        _midi.Cc(Knob5.Number, 30); // < 0.5: not pressed
        await Idle();

        Assert.Equal([true], MutesSetOn(Mic));
    }

    [Fact]
    public async Task ToggleMute_ToggleModeButton_EveryMessageToggles()
    {
        // A latching pad sends 127 on one press and 0 on the next.
        _audio.Add(Mic, muted: false);
        var b = Btn(Knob5, BindingAction.ToggleMute, Mic);
        b.ButtonMode = ButtonMode.Toggle;
        await StartWith(b);

        _midi.Cc(Knob5.Number, 127);
        await Idle();
        Assert.True(_audio.Muted(Mic));
        _midi.Cc(Knob5.Number, 0);
        await Idle();
        Assert.False(_audio.Muted(Mic));
        _midi.Cc(Knob5.Number, 127);
        await Idle();

        Assert.Equal([true, false, true], MutesSetOn(Mic));
        Assert.Equal([(Knob5, 127), (Knob5, 0), (Knob5, 127)], _midi.Sent);
    }

    [Fact]
    public async Task ToggleMute_MomentaryRelease_ResendsLedWithoutActing()
    {
        // Pads that light while held turn their LED off on release; the LED must be restored.
        _audio.Add(Mic, muted: false);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Mic));

        await Press(Button1);
        await Release(Button1);

        Assert.Equal([true], MutesSetOn(Mic));
        Assert.Equal([(Button1, 127), (Button1, 127)], _midi.Sent);
    }

    [Fact]
    public async Task ButtonFeedback_CustomOnOffValues()
    {
        _audio.Add(Mic, muted: false);
        var b = Btn(Button1, BindingAction.ToggleMute, Mic);
        b.FeedbackOnValue = 5;   // red
        b.FeedbackOffValue = 21; // green
        _engine.UpdateBindings([b]);
        _engine.Start();
        await Idle();
        Assert.Equal([(Button1, 21)], _midi.Sent);

        _midi.ClearSent();
        await Press(Button1);

        Assert.Equal([(Button1, 5)], _midi.Sent);
    }

    [Fact]
    public async Task ButtonFeedback_ValuesClampedToControlRange()
    {
        _audio.Add(Mic, muted: true);
        var b = Btn(Button1, BindingAction.ToggleMute, Mic);
        b.FeedbackOnValue = 500;
        _engine.UpdateBindings([b]);
        _engine.Start();
        await Idle();

        Assert.Equal([(Button1, 127)], _midi.Sent);
    }

    [Fact]
    public async Task ToggleMute_AnyUnmuted_MutesAll()
    {
        _audio.Add(Spotify, muted: true).Add(Discord, muted: false);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Spotify, Discord));

        await Press(Button1);
        Assert.True(_audio.Muted(Spotify));
        Assert.True(_audio.Muted(Discord));

        await Press(Button1);
        Assert.False(_audio.Muted(Spotify));
        Assert.False(_audio.Muted(Discord));
    }

    [Fact]
    public async Task ToggleMute_MissingTargetsSkippedInDecision_ButStillSet()
    {
        _audio.Add(Mic, muted: true);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Ghost, Mic));

        await Press(Button1);

        Assert.False(_audio.Muted(Mic));
        Assert.Equal([false], MutesSetOn(Ghost));
    }

    [Fact]
    public async Task PushToTalk_MutedOnStart_UnmutedWhileHeld()
    {
        _audio.Add(Mic, muted: false).Add(Discord, muted: false);
        var disabled = Btn(Fader2, BindingAction.PushToTalk, Discord);
        disabled.Enabled = false;
        await StartWith(Btn(Button1, BindingAction.PushToTalk, Mic), disabled);

        Assert.True(_audio.Muted(Mic));
        Assert.False(_audio.Muted(Discord)); // disabled binding: untouched

        await Press(Button1);
        Assert.False(_audio.Muted(Mic));
        await Release(Button1);
        Assert.True(_audio.Muted(Mic));
    }

    [Fact]
    public async Task PushToTalk_UpdateBindings_MutesNewTargets()
    {
        _audio.Add(Mic, muted: false);
        await StartWith();
        Assert.False(_audio.Muted(Mic));

        _engine.UpdateBindings([Btn(Button1, BindingAction.PushToTalk, Mic)]);
        await Idle();

        Assert.True(_audio.Muted(Mic));
    }

    [Fact]
    public async Task PushToMute_MutedWhileHeld()
    {
        _audio.Add(Mic, muted: false);
        await StartWith(Btn(Button1, BindingAction.PushToMute, Mic));
        Assert.False(_audio.Muted(Mic));

        await Press(Button1);
        Assert.True(_audio.Muted(Mic));
        await Release(Button1);
        Assert.False(_audio.Muted(Mic));
    }

    // ------------------------------------------------------------------ feedback: buttons

    [Fact]
    public async Task ButtonFeedback_SyncedOnStart_AndUpdatedAfterAction()
    {
        _audio.Add(Mic, muted: true);
        _engine.UpdateBindings([Btn(Button1, BindingAction.ToggleMute, Mic)]);
        _engine.Start();
        await Idle();
        Assert.Equal([(Button1, 127)], _midi.Sent);

        _midi.ClearSent();
        await Press(Button1); // unmute; action feedback + StateChanged must yield a single send

        Assert.Equal([(Button1, 0)], _midi.Sent);
    }

    [Theory]
    [InlineData(true, true, 127)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 127)]
    public async Task ButtonFeedback_Polarity(bool onWhenMuted, bool muted, int expected)
    {
        _audio.Add(Mic, muted: muted);
        var b = Btn(Button1, BindingAction.ToggleMute, Mic);
        b.FeedbackOnWhenMuted = onWhenMuted;
        b.FeedbackControl = Led1;
        _engine.UpdateBindings([b]);
        _engine.Start();
        await Idle();

        Assert.Equal([(Led1, expected)], _midi.Sent);
    }

    [Fact]
    public async Task ButtonFeedback_PitchBendUsesFullRange()
    {
        _audio.Add(Mic, muted: true);
        var b = Btn(Button1, BindingAction.ToggleMute, Mic);
        b.FeedbackControl = Pitch;
        _engine.UpdateBindings([b]);
        _engine.Start();
        await Idle();

        Assert.Equal([(Pitch, 16383)], _midi.Sent);
    }

    [Fact]
    public async Task ButtonFeedback_MutedOnlyIfAllExistingTargetsMuted()
    {
        _audio.Add(Spotify, muted: true).Add(Discord, muted: false).Add(Mic, muted: true);
        var mixed = Btn(Button1, BindingAction.ToggleMute, Spotify, Discord);
        mixed.FeedbackControl = Led1;
        var withMissing = Btn(Button1, BindingAction.ToggleMute, Mic, Ghost);
        withMissing.FeedbackControl = Led2;
        _engine.UpdateBindings([mixed, withMissing]);
        _engine.Start();
        await Idle();

        Assert.Contains((Led1, 0), _midi.Sent);
        Assert.Contains((Led2, 127), _midi.Sent);
    }

    [Fact]
    public async Task ButtonFeedback_NoExistingTargets_CountsAsNotMuted()
    {
        _engine.UpdateBindings([Btn(Button1, BindingAction.ToggleMute, Ghost)]);
        _engine.Start();
        await Idle();

        Assert.Equal([(Button1, 0)], _midi.Sent);
    }

    [Fact]
    public async Task ButtonFeedback_SentAfterAction_EvenWithoutStateChanged()
    {
        // FocusedApp never raises StateChanged.
        _audio.Add(AudioTarget.FocusedApp, muted: false);
        var a = Btn(Button1, BindingAction.ToggleMute, AudioTarget.FocusedApp);
        var b = Btn(Led2, BindingAction.ToggleMute, AudioTarget.FocusedApp); // shares the target
        await StartWith(a, b);

        await Press(Button1);

        Assert.Equal(2, _midi.Sent.Count);
        Assert.Contains((Button1, 127), _midi.Sent);
        Assert.Contains((Led2, 127), _midi.Sent);
    }

    [Fact]
    public async Task Feedback_OnExternalChange_IsDeduplicated()
    {
        _audio.Add(Mic, muted: true);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Mic));

        _audio.RaiseUnchanged(Mic, isExternal: true);
        await Idle();
        Assert.Empty(_midi.Sent);

        _audio.ExternalChange(Mic, muted: false);
        await Idle();
        _audio.ExternalChange(Mic, muted: false);
        await Idle();
        _audio.ExternalChange(Mic, volume: 0.2f);
        await Idle();

        Assert.Equal([(Button1, 0)], _midi.Sent);
    }

    [Fact]
    public async Task Feedback_OnlyForAffectedBindings()
    {
        _audio.Add(Mic, muted: true).Add(Spotify, muted: false);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Mic), Btn(Led2, BindingAction.ToggleMute, Spotify));

        _audio.ExternalChange(Spotify, muted: true);
        await Idle();

        Assert.Equal([(Led2, 127)], _midi.Sent);
    }

    [Fact]
    public async Task FullSync_OnOutputConnected_IgnoresDedupe()
    {
        _audio.Add(Mic, muted: true);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Mic));

        _midi.IsOutputConnected = false;
        _midi.RaiseConnectionChanged();
        await Idle();
        Assert.Empty(_midi.Sent);

        _midi.IsOutputConnected = true;
        _midi.RaiseConnectionChanged();
        await Idle();
        Assert.Equal([(Button1, 127)], _midi.Sent);
    }

    [Fact]
    public async Task FullSync_OnUpdateBindings()
    {
        _audio.Add(Mic, muted: true);
        var b = Btn(Button1, BindingAction.ToggleMute, Mic);
        await StartWith(b);

        _engine.UpdateBindings([b]);
        await Idle();

        Assert.Equal([(Button1, 127)], _midi.Sent);
    }

    [Fact]
    public async Task ConnectionChanged_BeforeStart_DoesNothing()
    {
        _audio.Add(Mic, muted: true);
        _engine.UpdateBindings([Btn(Button1, BindingAction.ToggleMute, Mic)]);

        _midi.RaiseConnectionChanged();
        await Idle();

        Assert.Empty(_midi.Sent);
    }

    // ------------------------------------------------------------------ feedback: volume

    private static Binding VolWithFeedback(MidiControlId control, MidiControlId feedback, AudioTarget target)
    {
        var b = Vol(control, target);
        b.FeedbackControl = feedback;
        return b;
    }

    [Fact]
    public async Task VolumeFeedback_MappedBackToFaderSpace()
    {
        _audio.Add(Spotify, volume: 0.25f).Add(Discord, volume: 0.25f).Add(Mic, volume: 0.5f);
        var curved = VolWithFeedback(Fader1, Fader1, Spotify);
        curved.CurveExponent = 2; // fader 0.5 -> 63.5 -> 64
        var inverted = VolWithFeedback(Fader2, Fader2, Discord);
        inverted.Invert = true; // fader 0.75 -> 95.25 -> 95
        var pitch = VolWithFeedback(Knob5, Pitch, Mic); // 0.5 * 16383 = 8191.5 -> 8192
        _engine.UpdateBindings([curved, inverted, pitch]);
        _engine.Start();
        await Idle();

        Assert.Equal(3, _midi.Sent.Count);
        Assert.Contains((Fader1, 64), _midi.Sent);
        Assert.Contains((Fader2, 95), _midi.Sent);
        Assert.Contains((Pitch, 8192), _midi.Sent);
    }

    [Fact]
    public async Task VolumeFeedback_NotSentWithoutFeedbackControl()
    {
        _audio.Add(Spotify, volume: 0.25f);
        _engine.UpdateBindings([Vol(Fader1, Spotify)]);
        _engine.Start();
        await Idle();
        _audio.ExternalChange(Spotify, volume: 0.8f);
        await Idle();

        Assert.Empty(_midi.Sent);
    }

    [Fact]
    public async Task VolumeFeedback_NoExistingTarget_SendsZero()
    {
        _engine.UpdateBindings([VolWithFeedback(Fader2, Fader2, Ghost)]);
        _engine.Start();
        await Idle();

        Assert.Equal([(Fader2, 0)], _midi.Sent);
    }

    [Fact]
    public async Task FocusSwitch_UpdatesFaderAndDisengagesSoftTakeover()
    {
        // The focused app (as the fake resolves it) starts at 0.5; the fader is in sync.
        _audio.Add(AudioTarget.FocusedApp, volume: 0.5f);
        var binding = VolWithFeedback(Fader1, Fader1, AudioTarget.FocusedApp);
        binding.SoftTakeover = true;
        await StartWith(binding);
        await Fader(Fader1, 0.5);
        _midi.ClearSent();
        _audio.ClearCalls();
        _time.Advance(TimeSpan.FromSeconds(1)); // past the motorized-fader hold-off

        // Focus moves to an app at 0.2: the audio service reports it as an external FocusedApp change.
        _audio.ExternalChange(AudioTarget.FocusedApp, volume: 0.2f);
        await Idle();
        Assert.Equal([(Fader1, VolumeCurve.ToRaw(0.2, Fader1.Kind))], _midi.Sent);

        // The fader is still physically at 0.5: nudging it must not jump the new app's volume.
        await Fader(Fader1, 0.52);
        Assert.Empty(_audio.VolumeCalls);

        // Focus moves to an app without audio: the fader drops to 0.
        _audio.Remove(AudioTarget.FocusedApp);
        _audio.RaiseUnchanged(AudioTarget.FocusedApp, isExternal: true);
        _time.Advance(TimeSpan.FromSeconds(1));
        await Idle();
        Assert.Equal((Fader1, 0), _midi.Sent[^1]);
    }

    [Fact]
    public async Task VolumeFeedback_OnExternalChange()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(VolWithFeedback(Fader1, Fader1, Spotify));

        _audio.ExternalChange(Spotify, volume: 1.0f);
        await Idle();

        Assert.Equal([(Fader1, 127)], _midi.Sent);
    }

    [Fact]
    public async Task VolumeFeedback_SuppressedWhileOwnFaderMoves()
    {
        _audio.Add(Spotify, volume: 0.5f);
        await StartWith(VolWithFeedback(Fader1, Fader1, Spotify), VolWithFeedback(Fader2, Fader2, Spotify));

        await Fader(Fader1, 0.3);
        // Fader 2's motor follows; fader 1 (being moved) is left alone.
        Assert.Equal([(Fader2, 38)], _midi.Sent);

        _time.Advance(TimeSpan.FromMilliseconds(100));
        _audio.ExternalChange(Spotify, volume: 0.8f);
        await Idle();
        Assert.DoesNotContain(_midi.Sent, s => s.Control == Fader1);

        _time.Advance(TimeSpan.FromMilliseconds(300));
        _audio.ExternalChange(Spotify, volume: 0.9f);
        await Idle();
        Assert.Contains((Fader1, 114), _midi.Sent);
    }

    // ------------------------------------------------------------------ learn

    [Fact]
    public async Task Learn_CompletesWithNextControl_IgnoringRelease()
    {
        await StartWith();
        var learn = _engine.LearnAsync();

        _midi.NoteOff(Button1.Number);
        Assert.False(learn.IsCompleted);

        _midi.NoteOn(Button1.Number);
        Assert.Equal(Button1, await learn.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Learn_CcAtZeroCounts()
    {
        await StartWith();
        var learn = _engine.LearnAsync();

        _midi.Cc(Knob5.Number, 0);

        Assert.Equal(Knob5, await learn.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Learn_SuppressesActions_AndSwallowsTheLearnedButtonsRelease()
    {
        _audio.Add(Mic, muted: false).Add(Spotify);
        await StartWith(Btn(Button1, BindingAction.PushToMute, Mic), Vol(Fader1, Spotify));
        var activity = 0;
        _engine.MidiActivity += (_, _) => Interlocked.Increment(ref activity);

        var learn = _engine.LearnAsync();
        _midi.NoteOn(Button1.Number);
        Assert.Equal(Button1, await learn.WaitAsync(Timeout));
        await Release(Button1); // release of the learned press: swallowed

        learn = _engine.LearnAsync();
        await Fader(Fader1, 0.9);
        Assert.Equal(Fader1, await learn.WaitAsync(Timeout));

        Assert.Empty(_audio.MuteCalls);
        Assert.Empty(_audio.VolumeCalls);
        Assert.Equal(3, activity);

        // Back to normal afterwards.
        await Press(Button1);
        await Fader(Fader1, 0.2);
        Assert.True(_audio.Muted(Mic));
        Assert.Equal([0.2f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task Learn_Cancellation_ThrowsAndResumesNormalProcessing()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));
        using var cts = new CancellationTokenSource();
        var learn = _engine.LearnAsync(cts.Token);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learn.WaitAsync(Timeout));
        await Fader(Fader1, 0.4);
        Assert.Equal([0.4f], VolumesSetOn(Spotify));
    }

    [Fact]
    public async Task Learn_AlreadyCanceledToken()
    {
        await StartWith();
        var learn = _engine.LearnAsync(new CancellationToken(canceled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learn);
    }

    [Fact]
    public async Task Learn_SecondLearnCancelsFirst()
    {
        await StartWith();
        var first = _engine.LearnAsync();
        var second = _engine.LearnAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Timeout));
        _midi.Cc(Knob5.Number, 64);
        Assert.Equal(Knob5, await second.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Learn_CanceledByDispose()
    {
        var learn = _engine.LearnAsync();

        _engine.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learn.WaitAsync(Timeout));
    }

    // ------------------------------------------------------------------ robustness

    [Fact]
    public async Task AudioExceptions_DoNotStopProcessing()
    {
        _audio.Add(Discord).Add(Spotify).Add(Mic, muted: false);
        _audio.Throwing.Add(Discord);
        await StartWith(Vol(Fader1, Discord, Spotify), Btn(Button1, BindingAction.ToggleMute, Discord, Mic));

        await Fader(Fader1, 0.3);
        await Fader(Fader1, 0.4);
        await Press(Button1);

        Assert.Equal(0.4, _audio.Volume(Spotify), 4);
        Assert.True(_audio.Muted(Mic));
    }

    [Fact]
    public async Task MidiSendExceptions_DoNotStopProcessing_AndAreNotDeduped()
    {
        _audio.Add(Mic, muted: false);
        await StartWith(Btn(Button1, BindingAction.ToggleMute, Mic));
        _midi.ThrowOnSend = true;

        await Press(Button1); // muted, LED send fails
        Assert.True(_audio.Muted(Mic));

        _midi.ThrowOnSend = false;
        _audio.RaiseUnchanged(Mic, isExternal: true);
        await Idle();

        Assert.Equal([(Button1, 127)], _midi.Sent);
    }

    [Fact]
    public async Task MidiActivityHandlerException_DoesNotStopRouting()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));
        _engine.MidiActivity += (_, _) => throw new InvalidOperationException("ui bug");

        await Fader(Fader1, 0.7);

        Assert.Equal(0.7, _audio.Volume(Spotify), 4);
    }

    [Fact]
    public async Task Dispose_UnsubscribesAndIgnoresLaterEvents()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));
        Assert.Equal(1, _midi.MessageSubscriberCount);
        Assert.Equal(1, _midi.ConnectionSubscriberCount);
        Assert.Equal(1, _audio.StateSubscriberCount);

        _engine.Dispose();
        _engine.Dispose(); // idempotent

        Assert.Equal(0, _midi.MessageSubscriberCount);
        Assert.Equal(0, _midi.ConnectionSubscriberCount);
        Assert.Equal(0, _audio.StateSubscriberCount);
        _midi.CcValue(Fader1.Number, 0.9);
        await _engine.WhenIdleAsync().WaitAsync(Timeout);
        Assert.Empty(_audio.VolumeCalls);
        Assert.Throws<ObjectDisposedException>(() => _engine.Start());
        Assert.Throws<ObjectDisposedException>(() => { _ = _engine.LearnAsync(); });
        _engine.UpdateBindings([]); // no-op, no throw
    }

    [Fact]
    public async Task Dispose_DoesNotHang_WhenWorkerIsStuckInAudioCall()
    {
        _audio.Add(Spotify);
        await StartWith(Vol(Fader1, Spotify));
        using var gate = new ManualResetEventSlim(false);
        _audio.SetVolumeGate = gate;
        _midi.CcValue(Fader1.Number, 0.5);
        Assert.True(_audio.SetVolumeEntered.Wait(Timeout));

        var sw = Stopwatch.StartNew();
        _engine.Dispose();
        sw.Stop();
        gate.Set();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Dispose took {sw.Elapsed}");
    }
}

public class VolumeCurveTests
{
    [Theory]
    [InlineData(1.0, false)]
    [InlineData(2.0, false)]
    [InlineData(3.0, true)]
    [InlineData(0.5, true)]
    public void ToFader_IsInverseOfToVolume(double exponent, bool invert)
    {
        var b = new Binding { CurveExponent = exponent, Invert = invert };
        for (var x = 0.0; x <= 1.0; x += 0.05)
        {
            Assert.Equal(x, VolumeCurve.ToFader(VolumeCurve.ToVolume(x, b), b), 4);
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void InvalidExponent_IsLinear(double exponent)
    {
        var b = new Binding { CurveExponent = exponent };
        Assert.Equal(0.3, VolumeCurve.ToVolume(0.3, b), 4);
    }

    [Fact]
    public void ToVolume_ClampsOutOfRangeInput()
    {
        var b = new Binding();
        Assert.Equal(0f, VolumeCurve.ToVolume(-0.5, b));
        Assert.Equal(1f, VolumeCurve.ToVolume(1.5, b));
        Assert.Equal(0f, VolumeCurve.ToVolume(double.NaN, b));
    }

    [Theory]
    [InlineData(MidiControlKind.ControlChange, 0.5, 64)]
    [InlineData(MidiControlKind.Note, 1.0, 127)]
    [InlineData(MidiControlKind.PitchBend, 1.0, 16383)]
    [InlineData(MidiControlKind.PitchBend, 0.0, 0)]
    public void ToRaw(MidiControlKind kind, double value, int expected) =>
        Assert.Equal(expected, VolumeCurve.ToRaw(value, kind));
}
