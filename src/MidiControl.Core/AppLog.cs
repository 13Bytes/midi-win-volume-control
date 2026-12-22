using System.Diagnostics;

namespace MidiControl.Core;

/// <summary>
/// Minimal thread-safe logger: writes to the debugger and to %APPDATA%\MidiControl\log.txt
/// (rolled over to log.old.txt at 1 MB). Never throws.
/// </summary>
public static class AppLog
{
    private static readonly Lock Gate = new();
    private const long MaxBytes = 1024 * 1024;

    public static string FilePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MidiControl", "log.txt");

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{(ex is null ? "" : Environment.NewLine + ex)}";
        Debug.WriteLine(line);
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
