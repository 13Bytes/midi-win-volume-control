using System.Text.Json;
using System.Text.Json.Serialization;

namespace MidiControl.Core.Config;

/// <summary>Loads and saves <see cref="AppConfig"/> as JSON (default: %APPDATA%\MidiControl\config.json).</summary>
public sealed class ConfigStore(string? path = null)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string DefaultDirectory { get; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MidiControl");

    public string Path { get; } = path ?? System.IO.Path.Combine(DefaultDirectory, "config.json");

    /// <summary>Returns the stored config, or a new default one if the file is missing. A corrupt file is renamed to *.bad and defaults are returned.</summary>
    public AppConfig Load()
    {
        if (!File.Exists(Path))
        {
            return new AppConfig();
        }

        try
        {
            using var stream = File.OpenRead(Path);
            return JsonSerializer.Deserialize<AppConfig>(stream, JsonOptions) ?? new AppConfig();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            AppLog.Error($"Config file {Path} is invalid; starting with defaults", ex);
            File.Copy(Path, Path + ".bad", overwrite: true);
            return new AppConfig();
        }
    }

    /// <summary>Writes atomically (temp file + replace) so a crash can't leave a half-written config.</summary>
    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOptions));
        File.Move(tmp, Path, overwrite: true);
    }
}
