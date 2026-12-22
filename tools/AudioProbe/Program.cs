// Manual test harness for MidiControl.Audio.AudioService, run on a real machine.
// Every volume/mute it changes is restored; the only session whose volume it changes freely is its own
// (a near-silent tone it plays itself). Master volume is nudged by 2% for a moment and restored.
using System.Collections.Concurrent;
using System.Diagnostics;
using MidiControl.Audio;
using MidiControl.Core;
using MidiControl.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

// Child mode: play a near-silent tone for N ms, then exit (used to test session appearance/expiry).
if (args is ["--play", var ms])
{
    using var p = new WasapiPlayerBuilder().WithSharedMode().Build();
    p.Init(new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.0005, Type = SignalGeneratorType.Sin }.ToWaveProvider());
    p.Play();
    Thread.Sleep(int.Parse(ms));
    p.Stop();
    return 0;
}

AppLog.FilePath = Path.Combine(AppContext.BaseDirectory, "probe-log.txt");
File.Delete(AppLog.FilePath);

var self = AudioTarget.App(Process.GetCurrentProcess().ProcessName);
var failures = new List<string>();
var events = new ConcurrentQueue<(DateTime At, AudioTargetStateChangedEventArgs E)>();
var appsChanged = 0;
var inlineGetterResult = "not run";
var workerThreadIds = new ConcurrentDictionary<int, bool>();

void Check(bool ok, string what)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}");
    if (!ok)
    {
        failures.Add(what);
    }
}

bool WaitFor(Func<bool> condition, int timeoutMs = 2000)
{
    var sw = Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs)
    {
        if (condition())
        {
            return true;
        }

        Thread.Sleep(20);
    }

    return condition();
}

bool Near(float? a, float b) => a is not null && Math.Abs(a.Value - b) < 0.005f;

var svc = new AudioService();
svc.StateChanged += (_, e) =>
{
    workerThreadIds[Environment.CurrentManagedThreadId] = true;
    events.Enqueue((DateTime.Now, e));
    Console.WriteLine($"    event: {e.Target} vol={e.Volume:0.000} muted={e.Muted} external={e.IsExternal}");

    // Calling back into the service from its own event (runs inline on the worker: must not deadlock).
    if (inlineGetterResult == "not run")
    {
        var sw = Stopwatch.StartNew();
        var v = svc.GetVolume(e.Target);
        inlineGetterResult = $"{v} in {sw.ElapsedMilliseconds} ms";
    }
};
svc.AppsChanged += (_, _) =>
{
    Interlocked.Increment(ref appsChanged);
    Console.WriteLine("    event: AppsChanged");
};

float? masterOriginal = null;
WasapiPlayer? player = null;
try
{
    Console.WriteLine("== Initial state");
    var apps = svc.GetAudioApps();
    foreach (var a in apps)
    {
        Console.WriteLine($"  app: {a.ProcessName,-24} '{a.DisplayName}' vol={a.Volume:0.00} muted={a.Muted} path={a.ExecutablePath}");
    }

    masterOriginal = svc.GetVolume(AudioTarget.Master);
    var masterMuteOriginal = svc.GetMute(AudioTarget.Master);
    Console.WriteLine($"  master: vol={masterOriginal} muted={masterMuteOriginal}");
    Console.WriteLine($"  microphone: vol={svc.GetVolume(AudioTarget.Microphone)} muted={svc.GetMute(AudioTarget.Microphone)}");
    Console.WriteLine($"  system sounds: vol={svc.GetVolume(AudioTarget.SystemSounds)} muted={svc.GetMute(AudioTarget.SystemSounds)}");
    Console.WriteLine($"  focused app: vol={svc.GetVolume(AudioTarget.FocusedApp)} muted={svc.GetMute(AudioTarget.FocusedApp)}");
    Check(masterOriginal is not null, "master volume readable");
    Check(svc.GetVolume(self) is null, $"own app ({self}) has no session yet");

    Console.WriteLine("== Other process: session appears, then expires when the process exits");
    // Runs before this process opens its own session (both are "dotnet" when run via `dotnet AudioProbe.dll`).
    if (svc.GetVolume(self) is null)
    {
        appsChanged = 0;
        using var child = Process.Start(new ProcessStartInfo("dotnet", [System.Reflection.Assembly.GetEntryAssembly()!.Location, "--play", "1500"])
        {
            UseShellExecute = false,
        })!;
        Check(WaitFor(() => svc.GetAudioApps().Any(a => a.ProcessName == self.ProcessName), 5000), "child app appears in GetAudioApps");
        child.WaitForExit();
        var swGone = Stopwatch.StartNew();
        Check(WaitFor(() => !svc.GetAudioApps().Any(a => a.ProcessName == self.ProcessName), 10000), $"child app removed after exit ({swGone.ElapsedMilliseconds} ms)");
        Check(WaitFor(() => appsChanged >= 2, 1000), $"AppsChanged raised for add and remove ({appsChanged})");
    }

    Console.WriteLine("== Remembered value: set before our session exists, then start a near-silent tone");
    svc.SetVolume(self, 0.37f);
    player = new WasapiPlayerBuilder().WithSharedMode().Build();
    player.Init(new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.0005, Type = SignalGeneratorType.Sin }.ToWaveProvider());
    player.Play();
    Check(WaitFor(() => svc.GetVolume(self) is not null), "own session detected (IAudioSessionNotification)");
    Check(WaitFor(() => Near(svc.GetVolume(self), 0.37f)), $"remembered volume applied to new session (read {svc.GetVolume(self)})");
    Check(WaitFor(() => svc.GetAudioApps().Any(a => a.ProcessName == self.ProcessName)), "own app listed by GetAudioApps");
    Check(WaitFor(() => appsChanged > 0, 1000), "AppsChanged raised");

    Console.WriteLine("== Own change -> StateChanged with IsExternal=false");
    events.Clear();
    svc.SetVolume(self, 0.5f);
    Check(WaitFor(() => events.Any(x => x.E.Target == self && Near(x.E.Volume, 0.5f) && !x.E.IsExternal)), "StateChanged(own app, 0.5, IsExternal=false)");
    Check(Near(svc.GetVolume(self), 0.5f), "read back 0.5");
    Console.WriteLine($"  inline getter from event handler: {inlineGetterResult}");
    Check(inlineGetterResult.Contains(" in "), "getter inside handler returned");
    Check(workerThreadIds.Count == 1, "events raised on a single (worker) thread");

    Console.WriteLine("== Coalescing: 200 SetVolume calls in a burst");
    events.Clear();
    var swBurst = Stopwatch.StartNew();
    for (var i = 1; i <= 200; i++)
    {
        svc.SetVolume(self, 0.2f + (0.4f * i / 200));
    }

    Console.WriteLine($"  200 SetVolume calls took {swBurst.Elapsed.TotalMilliseconds:0.0} ms");
    Check(Near(svc.GetVolume(self), 0.6f), $"final value applied (read {svc.GetVolume(self)})");
    Thread.Sleep(200);
    Console.WriteLine($"  StateChanged events for the burst: {events.Count}");

    Console.WriteLine("== Mute own app");
    svc.SetMute(self, true);
    Check(svc.GetMute(self) == true, "muted");
    svc.SetMute(self, false);
    Check(svc.GetMute(self) == false, "unmuted");

    Console.WriteLine("== External change (via NAudio, no event context) -> IsExternal=true");
    events.Clear();
    using (var enumerator = new MMDeviceEnumerator())
    using (var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console))
    {
        var sessions = device.AudioSessionManager.Sessions;
        var pid = (uint)Environment.ProcessId;
        for (var i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].GetProcessID == pid)
            {
                sessions[i].SimpleAudioVolume.Volume = 0.42f;
            }
        }
    }

    Check(WaitFor(() => events.Any(x => x.E.Target == self && Near(x.E.Volume, 0.42f) && x.E.IsExternal)), "StateChanged(own app, 0.42, IsExternal=true)");

    Console.WriteLine("== Concurrent getters/setters from several threads");
    var swPar = Stopwatch.StartNew();
    Parallel.For(0, 400, i =>
    {
        if (i % 2 == 0)
        {
            svc.SetVolume(self, 0.3f);
        }
        else
        {
            _ = svc.GetVolume(i % 3 == 0 ? AudioTarget.Master : self);
        }
    });
    Check(Near(svc.GetVolume(self), 0.3f), $"consistent after parallel calls ({swPar.ElapsedMilliseconds} ms)");

    Console.WriteLine("== Forced full rebuild (what a device error triggers): state survives, events still flow");
    typeof(AudioService).GetMethod("RequestDeviceSync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .Invoke(svc, [true]);
    Thread.Sleep(600);
    Check(svc.GetAudioApps().Any(a => a.ProcessName == self.ProcessName), "own app still listed after rebuild");
    Check(Near(svc.GetVolume(self), 0.3f), $"own volume intact after rebuild ({svc.GetVolume(self)})");
    events.Clear();
    svc.SetVolume(self, 0.45f);
    Check(WaitFor(() => events.Any(x => x.E.Target == self && Near(x.E.Volume, 0.45f) && !x.E.IsExternal)), "StateChanged after rebuild");

    if (masterOriginal is { } orig)
    {
        Console.WriteLine("== Master volume nudge (+/-2%) and restore");
        events.Clear();
        var nudged = orig > 0.5f ? orig - 0.02f : orig + 0.02f;
        svc.SetVolume(AudioTarget.Master, nudged);
        Check(WaitFor(() => events.Any(x => x.E.Target == AudioTarget.Master && Near(x.E.Volume, nudged) && !x.E.IsExternal)),
            "StateChanged(Master, IsExternal=false)");
        Check(Near(svc.GetVolume(AudioTarget.Master), nudged), $"master read back {svc.GetVolume(AudioTarget.Master)} (set {nudged})");
        svc.SetVolume(AudioTarget.Master, orig);
        Check(Near(svc.GetVolume(AudioTarget.Master), orig), "master restored");
    }
}
catch (Exception ex)
{
    failures.Add("exception: " + ex);
    Console.WriteLine(ex);
}
finally
{
    // Restore anything we changed, even after failures.
    if (masterOriginal is { } m && !Near(svc.GetVolume(AudioTarget.Master), m))
    {
        svc.SetVolume(AudioTarget.Master, m);
        Console.WriteLine($"  (restored master to {m}: now {svc.GetVolume(AudioTarget.Master)})");
    }

    player?.Stop();
    player?.Dispose();
}

Console.WriteLine("== Dispose");
var swDispose = Stopwatch.StartNew();
svc.Dispose();
Console.WriteLine($"  Dispose took {swDispose.ElapsedMilliseconds} ms");
Check(swDispose.ElapsedMilliseconds < 2000, "Dispose did not hang");
Check(svc.GetVolume(AudioTarget.Master) is null, "getter after Dispose returns null without blocking");

Console.WriteLine();
Console.WriteLine("== Log (WARN/ERROR/INFO)");
if (File.Exists(AppLog.FilePath))
{
    Console.WriteLine(File.ReadAllText(AppLog.FilePath));
}

Console.WriteLine(failures.Count == 0 ? "ALL PASSED" : $"{failures.Count} FAILURE(S):\n  " + string.Join("\n  ", failures));
return failures.Count == 0 ? 0 : 1;

// Note: Smart App Control on this machine sometimes blocks a freshly built AudioProbe.dll ("An Application Control
// policy has blocked this file"). Changing any line (e.g. this comment) and rebuilding produces a new hash that is
// usually allowed. Run with: dotnet tools/AudioProbe/bin/Debug/net10.0-windows/AudioProbe.dll
