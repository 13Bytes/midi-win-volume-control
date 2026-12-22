using MidiControl.App.Services.Demo;
using MidiControl.Audio;
using MidiControl.Core;
using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Mapping;
using MidiControl.Core.Midi;
using MidiControl.Midi;

namespace MidiControl.App.Services;

/// <summary>
/// Owns the configuration and the core services, and applies configuration changes to them.
/// Every call into a service is guarded: failures are logged and surfaced through <see cref="ProblemReporter"/>
/// instead of crashing the app. Config members must only be used on the UI thread.
/// </summary>
public sealed class AppHost : IDisposable
{
    /// <param name="simulateFailures">Demo only: every service fails to construct (to develop/test the error UI).</param>
    public AppHost(ProblemReporter problems, bool demoMode, bool simulateFailures = false)
    {
        _simulateFailures = demoMode && simulateFailures;
        Problems = problems;
        IsDemo = demoMode;
        Store = demoMode ? new ConfigStore(DemoData.ConfigPath) : new ConfigStore();
        Startup = demoMode ? new InMemoryStartupRegistration() : new RegistryStartupRegistration();
    }

    private readonly bool _simulateFailures;

    public ProblemReporter Problems { get; }

    public bool IsDemo { get; }

    public ConfigStore Store { get; }

    public IStartupRegistration Startup { get; }

    public AppConfig Config { get; private set; } = new();

    /// <summary>Set from <c>--log-level=</c>: wins over the configured level until the user picks one in the UI.</summary>
    public LogLevel? LogLevelOverride { get; init; }

    public IAudioService Audio { get; private set; } = new UnavailableAudioService();

    public IMidiService Midi { get; private set; } = new UnavailableMidiService();

    public IMappingEngine Engine { get; private set; } = new UnavailableMappingEngine();

    /// <summary>Raised (on the UI thread) after <see cref="Config"/>'s bindings were replaced.</summary>
    public event EventHandler? BindingsChanged;

    /// <summary>Loads the config, creates the services and starts the engine. Never throws.</summary>
    public void Start()
    {
        Config = Problems.Try("config", "Could not load settings", Store.Load, new AppConfig());
        if (LogLevelOverride is null)
        {
            AppLog.MinimumLevel = Config.LogLevel;
        }
        if (IsDemo && Config.Bindings.Count == 0 && !File.Exists(Store.Path))
        {
            DemoData.Seed(Config);
        }

        Audio = Create<IAudioService>("audio", "The audio service failed to start",
            () => IsDemo ? new FakeAudioService() : new AudioService(), () => new UnavailableAudioService());
        Midi = Create<IMidiService>("midi", "The MIDI service failed to start",
            () => IsDemo ? new FakeMidiService() : new MidiService(), () => new UnavailableMidiService());
        Engine = Create<IMappingEngine>("engine", "The mapping engine failed to start",
            () => IsDemo ? new FakeMappingEngine(Midi, Audio) : new MappingEngine(Midi, Audio), () => new UnavailableMappingEngine());

        Problems.Try("devices", "Could not select the MIDI devices",
            () => Midi.SelectDevices(Config.MidiInputDevice, Config.MidiOutputDevice));
        Problems.Try("bindings", "Could not apply the bindings",
            () => Engine.UpdateBindings([.. Config.Bindings]));
        Problems.Try("engine-start", "The mapping engine failed to start", Engine.Start);

        if (Startup is RegistryStartupRegistration reg)
        {
            Problems.Try("startup", "Could not update the \"Start with Windows\" entry", reg.RepairIfStale);
        }

        AppLog.Info($"Started{(IsDemo ? " (demo mode)" : "")}; {Config.Bindings.Count} binding(s), " +
                    $"input '{Config.MidiInputDevice}', output '{Config.MidiOutputDevice}', log level {AppLog.MinimumLevel}");
    }

    public void SaveConfig() =>
        Problems.Try("save", $"Could not save settings to {Store.Path}", () => Store.Save(Config));

    /// <summary>Replaces all bindings, pushes them to the engine and saves.</summary>
    public void SetBindings(IEnumerable<Binding> bindings)
    {
        Config.Bindings = [.. bindings];
        Problems.Try("bindings", "Could not apply the bindings", () => Engine.UpdateBindings([.. Config.Bindings]));
        SaveConfig();
        BindingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectDevices(string? input, string? output)
    {
        if (Config.MidiInputDevice == input && Config.MidiOutputDevice == output)
        {
            return;
        }

        Config.MidiInputDevice = input;
        Config.MidiOutputDevice = output;
        AppLog.Info($"MIDI devices: input '{input}', output '{output}'");
        Problems.Try("devices", "Could not select the MIDI devices", () => Midi.SelectDevices(input, output));
        SaveConfig();
    }

    public void SetStartWithWindows(bool enabled)
    {
        if (Problems.Try("startup", "Could not change the \"Start with Windows\" setting", () => Startup.SetEnabled(enabled)))
        {
            Config.StartWithWindows = enabled;
            SaveConfig();
        }
    }

    public void SetLogLevel(LogLevel level)
    {
        if (Config.LogLevel == level && AppLog.MinimumLevel == level)
        {
            return;
        }

        Config.LogLevel = level;
        AppLog.MinimumLevel = level;
        AppLog.Info($"Log level: {level}");
        SaveConfig();
    }

    public void Dispose()
    {
        // Engine first: it uses the other two.
        DisposeQuietly(Engine, "mapping engine");
        DisposeQuietly(Midi, "MIDI service");
        DisposeQuietly(Audio, "audio service");
    }

    private T Create<T>(string key, string message, Func<T> create, Func<T> fallback)
    {
        try
        {
            if (_simulateFailures)
            {
                throw new InvalidOperationException("Simulated failure (--demo-broken)");
            }

            return create();
        }
        catch (Exception ex)
        {
            Problems.Report(key, message, ex);
            return fallback();
        }
    }

    private static void DisposeQuietly(IDisposable d, string name)
    {
        try
        {
            d.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Error($"Disposing the {name} failed", ex);
        }
    }
}
