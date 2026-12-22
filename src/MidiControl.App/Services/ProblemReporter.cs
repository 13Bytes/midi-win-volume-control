using System.Collections.ObjectModel;
using System.Windows.Threading;
using MidiControl.Core;

namespace MidiControl.App.Services;

/// <summary>A user-visible problem (e.g. a service that failed to start), keyed so it can be cleared once fixed.</summary>
public sealed record Problem(string Key, string Message);

/// <summary>
/// Collects problems to show in the settings window's error banner and in the tray tooltip.
/// Can be called from any thread; <see cref="Problems"/> is only modified on the UI thread.
/// Every new problem is logged once (repeats of the same message for the same key are not re-logged).
/// </summary>
public sealed class ProblemReporter(Dispatcher dispatcher)
{
    public ObservableCollection<Problem> Problems { get; } = [];

    public event EventHandler? Changed;

    public void Report(string key, string message, Exception? ex = null)
    {
        var text = ex is null ? message : $"{message}: {Describe(ex)}";
        Run(() =>
        {
            var existing = Problems.FirstOrDefault(p => p.Key == key);
            if (existing?.Message == text)
            {
                return;
            }

            AppLog.Error($"[{key}] {message}", ex);
            if (existing is not null)
            {
                Problems[Problems.IndexOf(existing)] = new Problem(key, text);
            }
            else
            {
                Problems.Add(new Problem(key, text));
            }

            Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    public void Clear(string key) => Run(() =>
    {
        var existing = Problems.FirstOrDefault(p => p.Key == key);
        if (existing is not null)
        {
            Problems.Remove(existing);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    });

    /// <summary>Runs <paramref name="action"/>; on failure reports it under <paramref name="key"/>, on success clears that key.</summary>
    public bool Try(string key, string failureMessage, Action action)
    {
        try
        {
            action();
            Clear(key);
            return true;
        }
        catch (Exception ex)
        {
            Report(key, failureMessage, ex);
            return false;
        }
    }

    /// <summary>Like <see cref="Try(string,string,Action)"/> but returns a value, or <paramref name="fallback"/> on failure.</summary>
    public T Try<T>(string key, string failureMessage, Func<T> func, T fallback)
    {
        try
        {
            var result = func();
            Clear(key);
            return result;
        }
        catch (Exception ex)
        {
            Report(key, failureMessage, ex);
            return fallback;
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        NotImplementedException => "not implemented yet",
        _ => ex.Message,
    };

    private void Run(Action action)
    {
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
