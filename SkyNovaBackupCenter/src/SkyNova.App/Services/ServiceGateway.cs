using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using SkyNova.Core.Abstractions;
using SkyNova.Ipc.Transport;

namespace SkyNova.App.Services;

/// <summary>
/// The single entry point to SkyNova.Backup.Service. Owns the <see cref="PipeClient"/>, tracks connection state,
/// reconnects every 5 seconds while disconnected, marshals service events to the UI thread and maps authorization
/// failures to <see cref="InsufficientPermissionsException"/> carrying the required role.
/// </summary>
public sealed partial class ServiceGateway : ObservableObject, IAsyncDisposable
{
    private readonly PipeClient _client = new();
    private readonly DispatcherTimer _reconnectTimer;
    private readonly Dispatcher _dispatcher;
    private int _connecting;

    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isConnecting;
    [ObservableProperty] private CallerInfo? _caller;
    [ObservableProperty] private string? _lastConnectionError;
    [ObservableProperty] private DateTimeOffset? _lastAttemptUtc;

    public ServiceGateway()
    {
        _dispatcher = Application.Current.Dispatcher;
        Api = GatewayApiProxy.Create(_client.Api);
        _client.EventReceived += OnEventReceived;
        _client.ConnectionChanged += OnConnectionChanged;
        _reconnectTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(5) };
        _reconnectTimer.Tick += async (_, _) => { if (!IsConnected) await ConnectAsync(); };
    }

    /// <summary>The service API. Calls throw when the service is not reachable; check <see cref="IsConnected"/> first.</summary>
    public IBackupCenterApi Api { get; }

    public event Action<JobProgress>? ProgressReceived;
    public event Action<BackupJob>? JobChanged;
    public event Action<NotificationMessage>? NotificationReceived;
    public event Action<RestoreOperation>? RestoreChanged;
    /// <summary>Raised on the UI thread after a (re)connection and the caller identity have been established.</summary>
    public event Action? Connected;
    public event Action? Disconnected;

    public UserRole Role => Caller?.Role ?? UserRole.ReadOnlyViewer;
    public bool HasRole(UserRole role) => Caller is not null && Caller.Role >= role;
    public bool IsAdministrator => HasRole(UserRole.Administrator);

    partial void OnCallerChanged(CallerInfo? value)
    {
        OnPropertyChanged(nameof(Role));
        OnPropertyChanged(nameof(IsAdministrator));
    }

    public void Start()
    {
        _reconnectTimer.Start();
        _ = ConnectAsync();
    }

    /// <summary>Tries to connect once (no-op when already connected or a connection attempt is in progress).</summary>
    public async Task<bool> ConnectAsync()
    {
        if (IsConnected) return true;
        if (Interlocked.Exchange(ref _connecting, 1) == 1) return false;
        IsConnecting = true;
        LastAttemptUtc = DateTimeOffset.UtcNow;
        try
        {
            await _client.ConnectAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
            var caller = await Api.WhoAmIAsync().ConfigureAwait(true);
            Caller = caller;
            LastConnectionError = null;
            IsConnected = true;
            UiLog.Info($"Connected to service as {caller.AccountName} ({caller.Role}).");
            Connected?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            LastConnectionError = ex is TimeoutException ? Loc.T("Service.NotReachable") : ex.Message;
            IsConnected = false;
            return false;
        }
        finally
        {
            IsConnecting = false;
            Interlocked.Exchange(ref _connecting, 0);
        }
    }

    private void OnConnectionChanged(bool connected)
    {
        if (connected) return; // the "connected" state is set once WhoAmI succeeded
        _dispatcher.BeginInvoke(() =>
        {
            if (!IsConnected) return;
            IsConnected = false;
            UiLog.Warn("Connection to the service was lost.");
            Disconnected?.Invoke();
        });
    }

    private void OnEventReceived(ServiceEvent e)
    {
        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (e.Progress is not null) ProgressReceived?.Invoke(e.Progress);
                if (e.Job is not null) JobChanged?.Invoke(e.Job);
                if (e.Notification is not null) NotificationReceived?.Invoke(e.Notification);
                if (e.Restore is not null) RestoreChanged?.Invoke(e.Restore);
            }
            catch (Exception ex)
            {
                UiLog.Error("Event handler failed", ex);
            }
        }, DispatcherPriority.Background);
    }

    public async ValueTask DisposeAsync()
    {
        _reconnectTimer.Stop();
        await _client.DisposeAsync();
    }
}

/// <summary>Thrown when the service refuses a call because the caller's role is too low.</summary>
public sealed class InsufficientPermissionsException(UserRole requiredRole, string serviceMessage)
    : Exception(serviceMessage)
{
    public UserRole RequiredRole { get; } = requiredRole;
}

/// <summary>Wraps the pipe proxy so every call maps IpcUnauthorizedException to <see cref="InsufficientPermissionsException"/>.</summary>
public class GatewayApiProxy : DispatchProxy
{
    private static readonly MethodInfo WrapGeneric = typeof(GatewayApiProxy).GetMethod(nameof(WrapAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
    private IBackupCenterApi _inner = null!;

    internal static IBackupCenterApi Create(IBackupCenterApi inner)
    {
        var proxy = Create<IBackupCenterApi, GatewayApiProxy>();
        ((GatewayApiProxy)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var role = targetMethod.GetCustomAttribute<RequiresRoleAttribute>()?.Role ?? UserRole.ReadOnlyViewer;
        object? result;
        try
        {
            result = targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            throw Map(tie.InnerException, role);
        }
        if (result is not Task task) return result;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!targetMethod.ReturnType.IsGenericType) return WrapVoidAsync(task, role, targetMethod.Name, sw);
        var t = targetMethod.ReturnType.GetGenericArguments()[0];
        return WrapGeneric.MakeGenericMethod(t).Invoke(null, new object[] { task, role, targetMethod.Name, sw });
    }

    private static Exception Map(Exception ex, UserRole role) =>
        ex is SkyNova.Ipc.Transport.IpcUnauthorizedException ? new InsufficientPermissionsException(role, ex.Message) : ex;

    private static async Task WrapVoidAsync(Task task, UserRole role, string name, System.Diagnostics.Stopwatch sw)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) when (ex is SkyNova.Ipc.Transport.IpcUnauthorizedException) { throw Map(ex, role); }
        finally { LogIfSlow(name, sw); }
    }

    private static async Task<T> WrapAsync<T>(Task task, UserRole role, string name, System.Diagnostics.Stopwatch sw)
    {
        try { return await ((Task<T>)task).ConfigureAwait(false); }
        catch (Exception ex) when (ex is SkyNova.Ipc.Transport.IpcUnauthorizedException) { throw Map(ex, role); }
        finally { LogIfSlow(name, sw); }
    }

    /// <summary>Round trips (app → service → app) slower than this are logged, to find the cause of a sluggish UI.</summary>
    private const int SlowCallMs = 500;

    private static void LogIfSlow(string name, System.Diagnostics.Stopwatch sw)
    {
        if (sw.ElapsedMilliseconds >= SlowCallMs) UiLog.Warn($"Slow service call: {name} took {sw.ElapsedMilliseconds} ms (round trip).");
    }
}
