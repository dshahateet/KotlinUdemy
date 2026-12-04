namespace SkyNova.App.Infrastructure;

/// <summary>
/// Single-instance guard: a named mutex per user session plus a named event the second instance signals so the first
/// one brings its window to the front.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\SkyNova.Backup.Center.SingleInstance";
    private const string EventName = @"Local\SkyNova.Backup.Center.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly bool _owns;
    private RegisteredWaitHandle? _registration;

    public SingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out _owns);
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
    }

    public bool IsFirstInstance => _owns;

    /// <summary>Signals the running instance to activate its main window.</summary>
    public void SignalFirstInstance() => _activate.Set();

    public void ListenForActivation(Action onActivate)
    {
        _registration = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => onActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        if (_owns)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
        _activate.Dispose();
    }
}
