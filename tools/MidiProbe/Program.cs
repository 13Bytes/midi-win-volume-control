// Manual test harness for MidiControl.Midi.MidiService.
//
//   dotnet MidiProbe.dll [list]                       list input/output ports
//   dotnet MidiProbe.dll monitor "<input>" [seconds]  print normalized events from an input (default 30 s)
//   dotnet MidiProbe.dll loopback                     round-trip + hot-unplug test through a DryWetMIDI virtual loopback device
//                                                     (needs the Windows MIDI Services SDK runtime / macOS), or else through
//                                                     any port pair whose name contains "Loopback"
//   dotnet MidiProbe.dll loopback "<in>" "<out>"      round-trip test through an existing loopback pair (output -> input)
//   dotnet MidiProbe.dll selftest ["<in>" ["<out>"]]  no-loopback test: injects events/errors into the service's real callback
//                                                     methods, and (if given) opens/sends to a real controller
//
// AppLog output goes to MidiProbe.log next to the binary and is printed at the end.
// (Run via "dotnet MidiProbe.dll" if Application Control blocks the apphost exe.)

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Melanchall.DryWetMidi.Configuration;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;
using MidiControl.Core;
using MidiControl.Core.Midi;
using MidiControl.Midi;

AppLog.FilePath = Path.Combine(AppContext.BaseDirectory, "MidiProbe.log");
File.Delete(AppLog.FilePath);

var command = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
int exitCode;
try
{
    exitCode = command switch
    {
        "list" => List(),
        "monitor" when args.Length >= 2 => Monitor(args[1], args.Length >= 3 ? int.Parse(args[2]) : 30),
        "loopback" when args.Length >= 3 => Loopback(args[1], args[2], virtualDeviceName: null),
        "loopback" => LibraryConfiguration.IsVirtualDeviceApiAvailable()
            ? Loopback(null, null, virtualDeviceName: "MidiProbe Loopback")
            : LoopbackFromExistingPair(),
        "selftest" => SelfTest(args.Length >= 2 ? args[1] : null, args.Length >= 3 ? args[2] : args.Length >= 2 ? args[1] : null),
        _ => Usage(),
    };
}
finally
{
    if (File.Exists(AppLog.FilePath))
    {
        Console.WriteLine();
        Console.WriteLine("---- AppLog ----");
        Console.WriteLine(File.ReadAllText(AppLog.FilePath).TrimEnd());
    }
}

return exitCode;

static int Usage()
{
    Console.WriteLine("usage: MidiProbe [list | monitor <input> [seconds] | loopback [<input> <output>] | selftest [<input> [<output>]]]");
    return 2;
}

static int List()
{
    Console.WriteLine(LibraryConfiguration.GetConfigurationSummary());
    using var midi = new MidiService();
    Console.WriteLine("Inputs:");
    foreach (var name in midi.GetInputDeviceNames()) Console.WriteLine($"  '{name}'");
    Console.WriteLine("Outputs:");
    foreach (var name in midi.GetOutputDeviceNames()) Console.WriteLine($"  '{name}'");
    return 0;
}

static int Monitor(string input, int seconds)
{
    using var midi = new MidiService();
    midi.ConnectionChanged += (_, _) => Console.WriteLine($"[conn] input connected={midi.IsInputConnected}");
    midi.MessageReceived += (_, e) => Console.WriteLine($"[msg] {e.Control,-24} raw={e.RawValue,5} value={e.Value:0.000} pressed={e.IsPressed}");
    midi.SelectDevices(input, null);
    Console.WriteLine($"Monitoring '{input}' for {seconds} s (connected={midi.IsInputConnected})...");
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
    return 0;
}

static int Loopback(string? inName, string? outName, string? virtualDeviceName)
{
    var failures = 0;
    void Check(bool ok, string what)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
        if (!ok) failures++;
    }

    var midi = new MidiService();
    var received = new BlockingCollection<MidiInputEvent>();
    var connectionChanges = 0;
    midi.ConnectionChanged += (_, _) => Interlocked.Increment(ref connectionChanges);
    midi.MessageReceived += (_, e) => received.Add(e);

    // 1. Nonexistent device: must not throw, must report disconnected.
    Console.WriteLine("1. Selecting nonexistent ports");
    try
    {
        midi.SelectDevices("No Such MIDI Device", "No Such MIDI Device");
        Check(true, "SelectDevices did not throw");
    }
    catch (Exception ex)
    {
        Check(false, "SelectDevices threw: " + ex);
    }

    Check(!midi.IsInputConnected && !midi.IsOutputConnected, "IsInputConnected/IsOutputConnected are false");
    Check(midi.InputDeviceName == "No Such MIDI Device", "selection is kept (sticky)");
    midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 1), 64); // must be a silent no-op
    Check(true, "Send with no output did not throw");

    VirtualDevice? virtualDevice = null;
    if (virtualDeviceName is not null)
    {
        Console.WriteLine($"2. Creating virtual loopback device '{virtualDeviceName}' (virtual API available: {LibraryConfiguration.IsVirtualDeviceApiAvailable()})");
        virtualDevice = VirtualDevice.Create(virtualDeviceName);
        (inName, outName) = WaitForVirtualEndpoints(midi, virtualDeviceName);
        if (inName is null || outName is null)
        {
            Console.WriteLine("  virtual device endpoints never appeared");
            virtualDevice.Dispose();
            midi.Dispose();
            return 1;
        }
    }

    Console.WriteLine($"3. Selecting input '{inName}', output '{outName}'");
    var sw = Stopwatch.StartNew();
    midi.SelectDevices(inName, outName);
    Console.WriteLine($"  SelectDevices took {sw.ElapsedMilliseconds} ms");
    Check(midi.IsInputConnected && midi.IsOutputConnected, $"connected (in={midi.IsInputConnected}, out={midi.IsOutputConnected})");

    Console.WriteLine("4. Round trip");
    RoundTrip(midi, received, Check);

    Console.WriteLine("5. Re-selecting the same ports");
    var before = Volatile.Read(ref connectionChanges);
    midi.SelectDevices(inName, outName);
    Thread.Sleep(300);
    Check(Volatile.Read(ref connectionChanges) == before, "no ConnectionChanged (ports not reopened)");
    Check(midi.IsInputConnected && midi.IsOutputConnected, "still connected");

    Console.WriteLine("6. Throwing subscriber");
    midi.MessageReceived += Thrower;
    midi.Send(new MidiControlId(MidiControlKind.ControlChange, 3, 20), 42);
    Check(received.TryTake(out var afterThrow, 2000) && afterThrow.RawValue == 42, "other subscriber still received the message");
    midi.MessageReceived -= Thrower;

    if (virtualDevice is not null)
    {
        Console.WriteLine("7. Hot-unplug: disposing the virtual device");
        virtualDevice.Dispose();
        sw.Restart();
        var gone = SpinWait.SpinUntil(() => !midi.IsInputConnected && !midi.IsOutputConnected, TimeSpan.FromSeconds(10));
        Check(gone, $"disconnect detected after {sw.ElapsedMilliseconds} ms (in={midi.IsInputConnected}, out={midi.IsOutputConnected})");
        Check(midi.InputDeviceName == inName && midi.OutputDeviceName == outName, "selection kept while disconnected");
        midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 1), 1);
        Check(true, "Send while disconnected did not throw");

        Console.WriteLine("8. Re-plug: recreating the virtual device");
        virtualDevice = VirtualDevice.Create(virtualDeviceName!);
        sw.Restart();
        var back = SpinWait.SpinUntil(() => midi.IsInputConnected && midi.IsOutputConnected, TimeSpan.FromSeconds(15));
        Check(back, $"reconnected after {sw.ElapsedMilliseconds} ms (in={midi.IsInputConnected}, out={midi.IsOutputConnected})");
        while (received.TryTake(out _)) { }
        RoundTrip(midi, received, Check);
    }

    Console.WriteLine("9. Dispose");
    sw.Restart();
    midi.Dispose();
    Check(sw.ElapsedMilliseconds < 3000, $"Dispose returned in {sw.ElapsedMilliseconds} ms");
    midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 1), 1);
    midi.SelectDevices(inName, outName);
    Check(true, "Send/SelectDevices after Dispose did not throw");
    virtualDevice?.Dispose();

    Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILURE(S)");
    return failures == 0 ? 0 : 1;

    static void Thrower(object? sender, MidiInputEvent e) => throw new InvalidOperationException("test subscriber exception");
}

static void RoundTrip(MidiService midi, BlockingCollection<MidiInputEvent> received, Action<bool, string> check)
{
    var cases = new (MidiControlId Control, int Sent, MidiInputEvent Expected)[]
    {
        (new(MidiControlKind.ControlChange, 0, 7), 100, new(new(MidiControlKind.ControlChange, 0, 7), 100, 100 / 127.0)),
        (new(MidiControlKind.ControlChange, 15, 127), 500, new(new(MidiControlKind.ControlChange, 15, 127), 127, 1.0)), // clamped
        (new(MidiControlKind.ControlChange, 0, 0), -5, new(new(MidiControlKind.ControlChange, 0, 0), 0, 0.0)), // clamped
        (new(MidiControlKind.Note, 1, 60), 127, new(new(MidiControlKind.Note, 1, 60), 127, 1.0)),
        (new(MidiControlKind.Note, 1, 61), 1, new(new(MidiControlKind.Note, 1, 61), 1, 1.0)),
        (new(MidiControlKind.Note, 1, 60), 0, new(new(MidiControlKind.Note, 1, 60), 0, 0.0)), // Note On vel 0 = off
        (new(MidiControlKind.PitchBend, 2, 0), 16383, new(new(MidiControlKind.PitchBend, 2, 0), 16383, 1.0)),
        (new(MidiControlKind.PitchBend, 2, 0), 8192, new(new(MidiControlKind.PitchBend, 2, 0), 8192, 8192 / 16383.0)),
        (new(MidiControlKind.PitchBend, 9, 0), 0, new(new(MidiControlKind.PitchBend, 9, 0), 0, 0.0)),
    };

    foreach (var (control, sent, expected) in cases)
    {
        midi.Send(control, sent);
        if (received.TryTake(out var got, 2000))
        {
            var ok = got.Control == expected.Control && got.RawValue == expected.RawValue && Math.Abs(got.Value - expected.Value) < 1e-9;
            check(ok, $"sent {control} = {sent} -> got {got.Control} raw={got.RawValue} value={got.Value:0.0000}");
        }
        else
        {
            check(false, $"sent {control} = {sent} -> nothing received within 2 s");
        }
    }

    check(!received.TryTake(out var extra, 300), extra == default ? "no unexpected extra messages" : $"unexpected extra message {extra}");
}

static (string? In, string? Out) WaitForVirtualEndpoints(MidiService midi, string name)
{
    // Endpoints of a freshly created virtual device can take a moment to show up (documented DryWetMIDI behavior).
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed < TimeSpan.FromSeconds(10))
    {
        var ins = midi.GetInputDeviceNames().Where(n => n.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        var outs = midi.GetOutputDeviceNames().Where(n => n.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (ins.Count > 0 && outs.Count > 0)
        {
            Console.WriteLine($"  appeared after {sw.ElapsedMilliseconds} ms: inputs [{string.Join(", ", ins)}], outputs [{string.Join(", ", outs)}]");
            return (ins[0], outs[0]);
        }

        Thread.Sleep(100);
    }

    return (null, null);
}

static int LoopbackFromExistingPair()
{
    Console.WriteLine("Virtual device API not available; looking for an existing loopback port pair...");
    using (var midi = new MidiService())
    {
        var ins = midi.GetInputDeviceNames().Where(n => n.Contains("Loopback", StringComparison.OrdinalIgnoreCase)).ToList();
        var outs = midi.GetOutputDeviceNames().Where(n => n.Contains("Loopback", StringComparison.OrdinalIgnoreCase)).ToList();
        if (ins.Count == 0 || outs.Count == 0)
        {
            Console.WriteLine("No loopback ports found. Pass explicit names: loopback \"<in>\" \"<out>\", or use selftest.");
            return 3;
        }

        // Windows MIDI Services loopbacks come in A/B pairs: what is sent to A's output arrives on B's input.
        var outName = outs[0];
        var inName = ins.FirstOrDefault(n => n != outName) ?? ins[0];
        Console.WriteLine($"Using output '{outName}' -> input '{inName}'");
        return Loopback(inName, outName, virtualDeviceName: null);
    }
}

// Exercises everything that doesn't need a loopback cable: the real receive callback (invoked by reflection with
// events built by the same code Send uses), subscriber isolation, error/reconnect handling, and, if a real port
// is named, opening it, sending to it and surviving background reconcile passes.
static int SelfTest(string? inName, string? outName)
{
    var failures = 0;
    void Check(bool ok, string what)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
        if (!ok) failures++;
    }

    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    var onReceived = typeof(MidiService).GetMethod("OnInputEventReceived", Flags)!;
    var onInputError = typeof(MidiService).GetMethod("OnInputError", Flags)!;
    var onOutputError = typeof(MidiService).GetMethod("OnOutputError", Flags)!;
    var createEvent = typeof(MidiService).GetMethod("CreateEvent", Flags)!;
    var inputField = typeof(MidiService).GetField("_input", Flags)!;
    var outputField = typeof(MidiService).GetField("_output", Flags)!;
    static object? EndpointOf(object? open) => open?.GetType().GetProperty("Endpoint")!.GetValue(open);

    var midi = new MidiService();
    var received = new BlockingCollection<MidiInputEvent>();
    var connectionChanges = 0;
    midi.ConnectionChanged += (_, _) => Interlocked.Increment(ref connectionChanges);
    midi.MessageReceived += (_, e) => received.Add(e);

    Console.WriteLine("1. Nonexistent ports");
    try
    {
        midi.SelectDevices("No Such MIDI Device", "No Such MIDI Device");
        Check(true, "SelectDevices did not throw");
    }
    catch (Exception ex)
    {
        Check(false, "SelectDevices threw: " + ex);
    }

    Check(!midi.IsInputConnected && !midi.IsOutputConnected, "IsInputConnected/IsOutputConnected are false");
    Check(midi.InputDeviceName == "No Such MIDI Device" && midi.OutputDeviceName == "No Such MIDI Device", "selection kept (sticky)");
    midi.Send(new MidiControlId(MidiControlKind.Note, 0, 1), 127);
    Check(true, "Send with no output is a silent no-op");

    Console.WriteLine("2. Send-side event construction -> receive callback -> MessageReceived");
    void Inject(MidiEvent e) => onReceived.Invoke(midi, [null, new MidiEventReceivedEventArgs(e, 0)]);
    var cases = new (MidiControlId Control, int Sent, MidiInputEvent Expected)[]
    {
        (new(MidiControlKind.ControlChange, 0, 7), 100, new(new(MidiControlKind.ControlChange, 0, 7), 100, 100 / 127.0)),
        (new(MidiControlKind.ControlChange, 15, 127), 500, new(new(MidiControlKind.ControlChange, 15, 127), 127, 1.0)),
        (new(MidiControlKind.ControlChange, 0, 0), -5, new(new(MidiControlKind.ControlChange, 0, 0), 0, 0.0)),
        (new(MidiControlKind.ControlChange, 99, 300), 64, new(new(MidiControlKind.ControlChange, 15, 127), 64, 64 / 127.0)),
        (new(MidiControlKind.Note, 1, 60), 127, new(new(MidiControlKind.Note, 1, 60), 127, 1.0)),
        (new(MidiControlKind.Note, 1, 61), 1, new(new(MidiControlKind.Note, 1, 61), 1, 1.0)),
        (new(MidiControlKind.Note, 1, 60), 0, new(new(MidiControlKind.Note, 1, 60), 0, 0.0)),
        (new(MidiControlKind.PitchBend, 2, 0), 16383, new(new(MidiControlKind.PitchBend, 2, 0), 16383, 1.0)),
        (new(MidiControlKind.PitchBend, 2, 0), 99999, new(new(MidiControlKind.PitchBend, 2, 0), 16383, 1.0)),
        (new(MidiControlKind.PitchBend, 2, 0), 8192, new(new(MidiControlKind.PitchBend, 2, 0), 8192, 8192 / 16383.0)),
        (new(MidiControlKind.PitchBend, 9, 0), 0, new(new(MidiControlKind.PitchBend, 9, 0), 0, 0.0)),
    };
    foreach (var (control, sent, expected) in cases)
    {
        var midiEvent = (MidiEvent)createEvent.Invoke(null, [control, sent])!;
        Inject(midiEvent);
        var ok = received.TryTake(out var got, 1000);
        Check(ok && got == expected, $"Send({control}, {sent}) builds [{midiEvent}] -> {(ok ? $"{got.Control} raw={got.RawValue} value={got.Value:0.0000}" : "nothing")}");
    }

    Inject(new NoteOffEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)64, (Melanchall.DryWetMidi.Common.SevenBitNumber)90) { Channel = (Melanchall.DryWetMidi.Common.FourBitNumber)3 });
    Check(received.TryTake(out var off, 1000) && off == new MidiInputEvent(new(MidiControlKind.Note, 3, 64), 0, 0.0), $"Note Off (vel 90) -> {off.Control} raw={off.RawValue} value={off.Value}");

    Inject(new TimingClockEvent());
    Inject(new ActiveSensingEvent());
    Inject(new NormalSysExEvent([0x7E, 0x7F, 0x06, 0x01, 0xF7]));
    Inject(new ProgramChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)5));
    Inject(new ChannelAftertouchEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)5));
    Check(!received.TryTake(out var ignored, 200), ignored == default ? "clock/active sensing/sysex/program change/aftertouch ignored" : $"unexpected {ignored}");

    Console.WriteLine("3. Throwing subscriber");
    midi.MessageReceived += Thrower;
    try
    {
        Inject(new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)1, (Melanchall.DryWetMidi.Common.SevenBitNumber)42));
        Check(true, "exception did not escape the receive callback");
    }
    catch (Exception ex)
    {
        Check(false, "exception escaped: " + ex.InnerException?.Message);
    }

    Check(received.TryTake(out var afterThrow, 1000) && afterThrow.RawValue == 42, "other subscriber still got the message");
    midi.MessageReceived -= Thrower;

    if (inName is not null)
    {
        Console.WriteLine($"4. Real ports: input '{inName}', output '{outName}'");
        var sw = Stopwatch.StartNew();
        midi.SelectDevices(inName, outName);
        Console.WriteLine($"  SelectDevices took {sw.ElapsedMilliseconds} ms");
        Check(midi.IsInputConnected && (outName is null || midi.IsOutputConnected), $"connected (in={midi.IsInputConnected}, out={midi.IsOutputConnected})");

        var inputBefore = EndpointOf(inputField.GetValue(midi));
        var outputBefore = EndpointOf(outputField.GetValue(midi));
        var changesBefore = Volatile.Read(ref connectionChanges);
        midi.SelectDevices(inName, outName);
        Console.WriteLine("  waiting 4.5 s for background reconcile passes...");
        Thread.Sleep(4500);
        Check(ReferenceEquals(inputBefore, EndpointOf(inputField.GetValue(midi))) && ReferenceEquals(outputBefore, EndpointOf(outputField.GetValue(midi))),
            "re-select + 2 timer passes kept the same open endpoints");
        Check(Volatile.Read(ref connectionChanges) == changesBefore, "no spurious ConnectionChanged");

        if (outName is not null)
        {
            // Light the first pads (Launchpad: note 11.. in programmer/DAW layouts), then turn them off again.
            foreach (var note in new[] { 11, 12, 13 }) midi.Send(new MidiControlId(MidiControlKind.Note, 0, note), 21);
            midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 19), 5);
            midi.Send(new MidiControlId(MidiControlKind.PitchBend, 0, 0), 8192);
            Thread.Sleep(500);
            foreach (var note in new[] { 11, 12, 13 }) midi.Send(new MidiControlId(MidiControlKind.Note, 0, note), 0);
            midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 19), 0);
            Check(midi.IsOutputConnected, "CC/Note/PitchBend sends succeeded (output still connected)");
        }

        Console.WriteLine("5. Simulated endpoint errors (as raised by DryWetMIDI on unplug) -> reconnect");
        var errorArgs = Activator.CreateInstance(typeof(ErrorOccurredEventArgs), Flags | BindingFlags.Public, null, [new Exception("simulated device error")], null)!;
        changesBefore = Volatile.Read(ref connectionChanges);
        onInputError.Invoke(midi, [EndpointOf(inputField.GetValue(midi)), errorArgs]);
        if (outName is not null) onOutputError.Invoke(midi, [EndpointOf(outputField.GetValue(midi)), errorArgs]);
        sw.Restart();
        var reopened = SpinWait.SpinUntil(() =>
            midi.IsInputConnected && !ReferenceEquals(inputBefore, EndpointOf(inputField.GetValue(midi)))
            && (outName is null || (midi.IsOutputConnected && !ReferenceEquals(outputBefore, EndpointOf(outputField.GetValue(midi))))),
            TimeSpan.FromSeconds(5));
        Check(reopened, $"ports closed and reopened after {sw.ElapsedMilliseconds} ms");
        Check(Volatile.Read(ref connectionChanges) > changesBefore, "ConnectionChanged raised");

        if (outName is not null)
        {
            Console.WriteLine("6. Send failure -> output marked disconnected -> reconnect");
            // Dispose the open endpoint behind the service's back so the next SendEvent throws (like a vanished device).
            var victim = (IDisposable)EndpointOf(outputField.GetValue(midi))!;
            victim.Dispose();
            midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 19), 0);
            Check(!midi.IsOutputConnected || !ReferenceEquals(victim, EndpointOf(outputField.GetValue(midi))), "failed send dropped the broken endpoint without throwing");
            sw.Restart();
            Check(SpinWait.SpinUntil(() => midi.IsOutputConnected, TimeSpan.FromSeconds(5)), $"output reconnected after {sw.ElapsedMilliseconds} ms");
        }

        Console.WriteLine("7. Deselect");
        midi.SelectDevices(null, null);
        Check(!midi.IsInputConnected && !midi.IsOutputConnected && midi.InputDeviceName is null, "closed");
        midi.SelectDevices(inName, outName);
        Check(midi.IsInputConnected, "reselected and reopened");
    }

    Console.WriteLine("8. Dispose");
    var disposeWatch = Stopwatch.StartNew();
    midi.Dispose();
    Check(disposeWatch.ElapsedMilliseconds < 3000, $"Dispose returned in {disposeWatch.ElapsedMilliseconds} ms");
    midi.Send(new MidiControlId(MidiControlKind.ControlChange, 0, 1), 1);
    midi.SelectDevices(inName, outName);
    midi.Dispose();
    Check(!midi.IsInputConnected && !midi.IsOutputConnected, "Send/SelectDevices/Dispose after Dispose are harmless no-ops");

    Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILURE(S)");
    return failures == 0 ? 0 : 1;

    static void Thrower(object? sender, MidiInputEvent e) => throw new InvalidOperationException("test subscriber exception");
}
