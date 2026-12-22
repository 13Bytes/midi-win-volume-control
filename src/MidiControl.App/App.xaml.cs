using System.Windows;
using System.Windows.Threading;
using MidiControl.App.Services;
using MidiControl.App.ViewModels;
using MidiControl.App.Views;
using MidiControl.Core;

namespace MidiControl.App;

/// <summary>
/// Composition root and lifetime: single instance, global exception handling, service creation,
/// tray icon, settings window, clean shutdown.
/// </summary>
public partial class App : Application
{
    /// <summary>Start hidden in the tray (used by the "Start with Windows" entry).</summary>
    public const string MinimizedArg = "--minimized";

    /// <summary>Use fake audio/MIDI services and a temp config (for UI development).</summary>
    public const string DemoArg = "--demo";

    /// <summary>With <see cref="DemoArg"/>: all services fail to start (to see the error UI).</summary>
    public const string DemoBrokenArg = "--demo-broken";

    /// <summary><c>--log-level=debug|info|warning|error</c>: overrides the log level from the settings.</summary>
    public const string LogLevelArgPrefix = "--log-level=";

    private SingleInstance? _instance;
    private ProblemReporter? _problems;
    private AppHost? _host;
    private TrayIconController? _tray;
    private MainViewModel? _mainViewModel;
    private SettingsWindow? _settingsWindow;

    /// <summary>True once an explicit exit started; until then closing the settings window only hides it.</summary>
    public static bool IsShuttingDown { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RegisterGlobalExceptionHandlers();

        ApplyThemeOverride(e.Args);
        var demoBroken = HasArg(e.Args, DemoBrokenArg);
        var demo = demoBroken || HasArg(e.Args, DemoArg);
        var minimized = HasArg(e.Args, MinimizedArg);
        if (demo)
        {
            AppLog.FilePath = Path.Combine(Path.GetTempPath(), "MidiControl-demo", "log.txt");
        }

        var logLevelOverride = ParseLogLevelArg(e.Args);
        if (logLevelOverride is { } level)
        {
            AppLog.MinimumLevel = level;
        }

        _instance = SingleInstance.Create(demo ? "MidiControl.Demo" : "MidiControl");
        if (!_instance.IsFirstInstance)
        {
            if (minimized)
            {
                AppLog.Info("Another instance is already running; exiting");
            }
            else
            {
                AppLog.Info("Another instance is already running; asking it to show its settings window");
                _instance.SignalFirstInstance();
            }

            _instance.Dispose();
            _instance = null;
            IsShuttingDown = true;
            Shutdown();
            return;
        }

        try
        {
            AppLog.Info($"Starting MidiControl {typeof(App).Assembly.GetName().Version} (args: {string.Join(' ', e.Args)})");
            _problems = new ProblemReporter(Dispatcher);
            _host = new AppHost(_problems, demo, simulateFailures: demoBroken) { LogLevelOverride = logLevelOverride };
            _host.Start();
            _mainViewModel = new MainViewModel(_host);

            try
            {
                _tray = new TrayIconController(_host, ShowSettings, ExitApp);
            }
            catch (Exception ex)
            {
                // Without a tray icon the app would be unreachable when hidden: report it and show the window.
                _problems.Report("tray", "Could not create the notification area icon", ex);
                minimized = false;
            }

            _instance.ListenForActivation(() => Dispatcher.BeginInvoke(ShowSettings));

            if (!minimized || _host.Config.Bindings.Count == 0)
            {
                ShowSettings();
            }
            else if (_problems.Problems.Count > 0)
            {
                _tray?.ShowNotification("MidiControl started with problems", "Some features are unavailable. Open the settings for details.");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Fatal error during startup", ex);
            MessageBox.Show($"MidiControl could not start:\n\n{ex.Message}\n\nSee the log at {AppLog.FilePath}.",
                "MidiControl", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApp();
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsShuttingDown = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsShuttingDown = true;
        Cleanup("tray icon", () => _tray?.Dispose());
        Cleanup("settings window", () => _settingsWindow?.Close());
        Cleanup("view model", () => _mainViewModel?.Dispose());
        Cleanup("services", () => _host?.Dispose());
        Cleanup("single-instance lock", () => _instance?.Dispose());
        AppLog.Info($"Exited (code {e.ApplicationExitCode})");
        base.OnExit(e);
    }

    public void ShowSettings()
    {
        if (IsShuttingDown || _mainViewModel is null)
        {
            return;
        }

        _settingsWindow ??= new SettingsWindow(_mainViewModel);
        if (!_settingsWindow.IsVisible)
        {
            _settingsWindow.Show();
        }

        if (_settingsWindow.WindowState == WindowState.Minimized)
        {
            _settingsWindow.WindowState = WindowState.Normal;
        }

        // Reliably bring it to the front (e.g. when activated from a second launch).
        _settingsWindow.Activate();
        _settingsWindow.Topmost = true;
        _settingsWindow.Topmost = false;
        _settingsWindow.Focus();
    }

    public void ExitApp()
    {
        IsShuttingDown = true;
        Shutdown();
    }

    /// <summary>Development aid: <c>--theme=light|dark</c> overrides the Windows app theme.</summary>
    private void ApplyThemeOverride(string[] args)
    {
        var theme = args.FirstOrDefault(a => a.StartsWith("--theme=", StringComparison.OrdinalIgnoreCase))?["--theme=".Length..];
        if (string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase))
        {
            ThemeMode = ThemeMode.Light;
        }
        else if (string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase))
        {
            ThemeMode = ThemeMode.Dark;
        }
    }

    private static LogLevel? ParseLogLevelArg(string[] args)
    {
        var text = args.LastOrDefault(a => a.StartsWith(LogLevelArgPrefix, StringComparison.OrdinalIgnoreCase))?[LogLevelArgPrefix.Length..];
        if (text is null)
        {
            return null;
        }

        if (AppLog.TryParseLevel(text, out var level))
        {
            return level;
        }

        AppLog.Warn($"Ignoring unknown log level '{text}' (use debug, info, warning or error)");
        return null;
    }

    private static bool HasArg(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error($"Unhandled exception (terminating: {args.IsTerminating})", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep running: a bug in one UI action shouldn't take the mixer down.
        e.Handled = true;
        if (_problems is not null)
        {
            _problems.Report("unexpected", "Unexpected error", e.Exception);
        }
        else
        {
            AppLog.Error("Unhandled UI exception", e.Exception);
        }
    }

    private static void Cleanup(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLog.Error($"Shutdown: disposing the {what} failed", ex);
        }
    }
}
