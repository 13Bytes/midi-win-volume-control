namespace MidiControl.Core.Tests;

/// <summary>AppLog is static: these tests change the global level and file, so they must not run in parallel with others.</summary>
[CollectionDefinition(nameof(AppLogTests), DisableParallelization = true)]
public sealed class AppLogCollection;

[Collection(nameof(AppLogTests))]
public sealed class AppLogTests : IDisposable
{
    private readonly string _originalPath = AppLog.FilePath;
    private readonly LogLevel _originalLevel = AppLog.MinimumLevel;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "midictl-applog-" + Guid.NewGuid().ToString("N"));

    public AppLogTests() => AppLog.FilePath = Path.Combine(_dir, "log.txt");

    public void Dispose()
    {
        AppLog.FilePath = _originalPath;
        AppLog.MinimumLevel = _originalLevel;
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void DropsLinesBelowTheMinimumLevel()
    {
        AppLog.MinimumLevel = LogLevel.Warning;
        AppLog.Debug("d-line");
        AppLog.Info("i-line");
        AppLog.Warn("w-line");
        AppLog.Error("e-line");

        var text = File.ReadAllText(AppLog.FilePath);
        Assert.DoesNotContain("d-line", text);
        Assert.DoesNotContain("i-line", text);
        Assert.Contains("[WARN] w-line", text);
        Assert.Contains("[ERROR] e-line", text);
        Assert.False(AppLog.IsEnabled(LogLevel.Info));
        Assert.True(AppLog.IsEnabled(LogLevel.Error));
    }

    [Fact]
    public void DebugLevelWritesEverything()
    {
        AppLog.MinimumLevel = LogLevel.Debug;
        AppLog.Debug("d-line");
        AppLog.Info("i-line");

        var text = File.ReadAllText(AppLog.FilePath);
        Assert.Contains("[DEBUG] d-line", text);
        Assert.Contains("[INFO] i-line", text);
    }

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("INFO", LogLevel.Info)]
    [InlineData("warn", LogLevel.Warning)]
    [InlineData(" Warning ", LogLevel.Warning)]
    [InlineData("error", LogLevel.Error)]
    public void ParsesLevelNames(string text, LogLevel expected)
    {
        Assert.True(AppLog.TryParseLevel(text, out var level));
        Assert.Equal(expected, level);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("verbose")]
    [InlineData("1")]
    [InlineData("7")]
    public void RejectsUnknownLevels(string? text) => Assert.False(AppLog.TryParseLevel(text, out _));
}
