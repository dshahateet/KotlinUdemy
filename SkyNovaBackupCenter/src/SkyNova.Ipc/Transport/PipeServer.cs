using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using SkyNova.Ipc.Contracts;

namespace SkyNova.Ipc.Transport;

/// <summary>
/// Local named-pipe server. Security:
///  * The pipe ACL allows only interactive/authenticated local users and SYSTEM; network logons are denied
///    (NT AUTHORITY\NETWORK deny ACE) so the pipe is not reachable remotely.
///  * Each request's caller identity is taken from the pipe (impersonation), never from the payload.
///  * Each method carries a minimum role (RBAC) checked by <see cref="ApiDispatcher"/>.
/// </summary>
public sealed class PipeServer(ApiDispatcher dispatcher, ICallerAuthorizer authorizer, ILogger<PipeServer> logger) : IAsyncDisposable
{
    private readonly ApiDispatcher _dispatcher = dispatcher;
    private readonly ILogger _logger = logger;
    private readonly List<Connection> _connections = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    public string PipeName { get; init; } = IpcConstants.PipeName;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Pushes an event to all connected clients (best effort).</summary>
    public void Broadcast(ServiceEvent ev)
    {
        List<Connection> snapshot;
        lock (_gate) snapshot = _connections.ToList();
        foreach (var c in snapshot) _ = c.SendEventAsync(ev);
    }

    private NamedPipeServerStream CreatePipe()
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough, 0, 0, security);
        }
        // Non-Windows (tests): unix domain socket with current-user permissions.
        return new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                // The caller is identified after the first request frame has been read: Windows refuses to impersonate a
                // pipe client before data has been read from it (ERROR_CANNOT_IMPERSONATE).
                var conn = new Connection(pipe, this);
                lock (_gate) _connections.Add(conn);
                _ = Task.Run(() => conn.RunAsync(ct), ct);
                pipe = null;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Pipe accept failed");
                pipe?.Dispose();
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<CallerContext> ResolveCallerAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return await authorizer.AuthorizeAsync(Environment.UserName, Array.Empty<string>(), true, ct).ConfigureAwait(false);

        // Only valid after at least one read from the pipe (see AcceptLoopAsync). The client connects with
        // TokenImpersonationLevel.Identification, so the thread token is opened "as self" (with the service's own access
        // rights): opening an identification-level token from the impersonated context fails with ERROR_BAD_IMPERSONATION_LEVEL.
        using var token = PipeIdentity.OpenClientToken(pipe);
        using var id = new WindowsIdentity(token.DangerousGetHandle());
        var name = id.Name;
        var groups = id.Groups?.Select(g => g.Value).ToList() ?? new List<string>();
        var isAdmin = groups.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value);
        return await authorizer.AuthorizeAsync(name, groups, isAdmin, ct).ConfigureAwait(false);
    }

    private void Remove(Connection c) { lock (_gate) _connections.Remove(c); }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch { /* shutting down */ } }
        List<Connection> snapshot;
        lock (_gate) snapshot = _connections.ToList();
        foreach (var c in snapshot) c.Dispose();
    }

    private sealed class Connection(NamedPipeServerStream pipe, PipeServer owner) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private CallerContext? _caller;

        public async Task RunAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    var req = await Framing.ReadAsync<IpcRequest>(pipe, ct).ConfigureAwait(false);
                    if (req is null) break;
                    if (_caller is null)
                    {
                        try { _caller = await owner.ResolveCallerAsync(pipe, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Tell the client why instead of silently dropping the connection, then close it.
                            owner._logger.LogWarning(ex, "Could not identify the pipe client");
                            var fail = new IpcResponse { Id = req.Id, Ok = false, ErrorType = "Unauthorized",
                                Error = $"The service could not identify the caller: {ex.GetType().Name}: {ex.Message}" };
                            try { await Framing.WriteAsync(pipe, fail, _writeLock, ct).ConfigureAwait(false); } catch (IOException) { }
                            break;
                        }
                    }
                    var caller = _caller;
                    // Process concurrently so a long call does not block progress pushes or other calls.
                    _ = Task.Run(async () =>
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var resp = await owner._dispatcher.DispatchAsync(req, caller!).ConfigureAwait(false);
                        if (sw.ElapsedMilliseconds >= 500)
                            owner._logger.LogWarning("Slow API call {Method} took {ElapsedMs} ms in the service", req.Method, sw.ElapsedMilliseconds);
                        try { await Framing.WriteAsync(pipe, resp, _writeLock, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* client gone */ }
                    }, ct);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex) { owner._logger.LogWarning(ex, "Pipe connection error"); }
            finally { owner.Remove(this); Dispose(); }
        }

        public async Task SendEventAsync(ServiceEvent ev)
        {
            if (_caller is null) return; // not identified yet: no events before the first authorized request
            try
            {
                var resp = new IpcResponse { Id = 0, Ok = true, Event = System.Text.Json.JsonSerializer.SerializeToElement(ev, IpcJson.Options) };
                await Framing.WriteAsync(pipe, resp, _writeLock, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* disconnected clients are cleaned up by the read loop */ }
        }

        public void Dispose()
        {
            try { pipe.Dispose(); } catch { /* ignore */ }
        }
    }
}
