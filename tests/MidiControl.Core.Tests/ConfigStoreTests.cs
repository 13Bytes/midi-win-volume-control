using MidiControl.Core.Audio;
using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Tests;

public class ConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "midictl-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RoundTripsBindings()
    {
        var store = new ConfigStore(Path.Combine(_dir, "config.json"));
        var config = new AppConfig
        {
            MidiInputDevice = "nanoKONTROL2",
            Bindings =
            {
                new Binding
                {
                    Name = "Spotify",
                    Control = new MidiControlId(MidiControlKind.ControlChange, 0, 7),
                    Action = BindingAction.Volume,
                    Targets = { AudioTarget.App("Spotify.exe"), AudioTarget.Master },
                    CurveExponent = 2,
                },
                new Binding
                {
                    Name = "Mic",
                    Control = new MidiControlId(MidiControlKind.Note, 1, 40),
                    Action = BindingAction.ToggleMute,
                    Targets = { AudioTarget.Microphone },
                    FeedbackControl = new MidiControlId(MidiControlKind.Note, 1, 41),
                },
            },
        };

        store.Save(config);
        var loaded = store.Load();

        Assert.Equal("nanoKONTROL2", loaded.MidiInputDevice);
        Assert.Equal(2, loaded.Bindings.Count);
        Assert.Equal(config.Bindings[0].Id, loaded.Bindings[0].Id);
        Assert.Equal(config.Bindings[0].Control, loaded.Bindings[0].Control);
        Assert.Equal([AudioTarget.App("spotify"), AudioTarget.Master], loaded.Bindings[0].Targets);
        Assert.Equal(2, loaded.Bindings[0].CurveExponent);
        Assert.Equal(new MidiControlId(MidiControlKind.Note, 1, 41), loaded.Bindings[1].FeedbackControl);
        Assert.Equal(BindingAction.ToggleMute, loaded.Bindings[1].Action);
    }

    [Fact]
    public void MissingFileGivesDefaults()
    {
        var store = new ConfigStore(Path.Combine(_dir, "nope.json"));
        Assert.Empty(store.Load().Bindings);
    }

    [Fact]
    public void ProcessNamesAreNormalized()
    {
        Assert.Equal(AudioTarget.App("Discord"), AudioTarget.App(@"C:\Apps\discord.EXE"));
        Assert.Equal("discord", AudioTarget.App("Discord.exe").ProcessName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
