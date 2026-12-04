using System.Diagnostics;
using System.Windows.Threading;

namespace SkyNova.App.Infrastructure;

/// <summary>
/// Logs every time the UI thread stops responding for longer than <see cref="ThresholdMs"/>: a background thread posts a
/// no-op to the dispatcher once a second and measures how long it takes to run. Used to find the cause of a sluggish UI.
/// </summary>
public static class UiWatchdog
{
    private const int ThresholdMs = 250;

    public static void Start(Dispatcher dispatcher)
    {
        var thread = new Thread(() =>
        {
            while (!dispatcher.HasShutdownStarted)
            {
                Thread.Sleep(1000);
                var sw = Stopwatch.StartNew();
                try { dispatcher.Invoke(static () => { }, DispatcherPriority.Input); }
                catch (TaskCanceledException) { return; }
                catch (InvalidOperationException) { return; }
                if (sw.ElapsedMilliseconds >= ThresholdMs)
                    UiLog.Warn($"UI thread was blocked for {sw.ElapsedMilliseconds} ms (page: {CurrentPage?.Invoke() ?? "?"}).");
            }
        }) { IsBackground = true, Name = "SkyNova UI watchdog", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    /// <summary>Optional: returns the current page name for the log line.</summary>
    public static Func<string?>? CurrentPage { get; set; }
}
