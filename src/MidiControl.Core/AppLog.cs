namespace MidiControl.Core;

/// <summary>Severity of a log line. The log file only receives lines at or above <see cref="AppLog.MinimumLevel"/>.</summary>
public enum LogLevel
{
    /// <summary>Detailed tracing: every MIDI message, LED update, button action, focus change, session change.</summary>
    Debug,

    /// <summary>Lifecycle and configuration: startup, devices connected/selected, settings changes.</summary>
    Info,

    /// <summary>Something failed but the app recovered (a device dropped, a callback threw).</summary>
    Warning,

    /// <summary>A feature is broken or an unexpected exception happened.</summary>
    Error,
}

/// <summary>
/// Minimal thread-safe logger: writes to the debugger and to %APPDATA%\MidiControl\log.txt
/// (rolled over to log.old.txt at 1 MB). Never throws.
/// </summary>
public static class AppLog
{
    private static readonly Lock Gate = new();
    private const long MaxBytes = 1024 * 1024;
    private static volatile int s_minimumLevel = (int)LogLevel.Info;

    public static string FilePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MidiControl", "log.txt");

    /// <summary>Lines below this level are dropped. Default <see cref="LogLevel.Info"/>.</summary>
    public static LogLevel MinimumLevel
    {
        get => (LogLevel)s_minimumLevel;
        set => s_minimumLevel = (int)value;
    }

    /// <summary>Check this before building an expensive message on a hot path.</summary>
    public static bool IsEnabled(LogLevel level) => (int)level >= s_minimumLevel;

    public static void Debug(string message) => Write(LogLevel.Debug, message, null);

    public static void Info(string message) => Write(LogLevel.Info, message, null);

    public static void Warn(string message, Exception? ex = null) => Write(LogLevel.Warning, message, ex);

    public static void Error(string message, Exception? ex = null) => Write(LogLevel.Error, message, ex);

    /// <summary>Parses "debug", "info", "warning"/"warn", "error" (case-insensitive).</summary>
    public static bool TryParseLevel(string? text, out LogLevel level)
    {
        if (string.Equals(text?.Trim(), "warn", StringComparison.OrdinalIgnoreCase))
        {
            level = LogLevel.Warning;
            return true;
        }

        return Enum.TryParse(text?.Trim(), ignoreCase: true, out level)
               && !int.TryParse(text, out _) // reject "1", "7"...
               && Enum.IsDefined(level);
    }

    private static void Write(LogLevel level, string message, Exception? ex)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var label = level switch
        {
            LogLevel.Debug => "DEBUG",
            LogLevel.Info => "INFO",
            LogLevel.Warning => "WARN",
            _ => "ERROR",
        };
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{label}] {message}{(ex is null ? "" : Environment.NewLine + ex)}";
        System.Diagnostics.Debug.WriteLine(line);
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                {
                    File.Move(FilePath, Path.ChangeExtension(FilePath, ".old.txt"), overwrite: true);
                }

                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
