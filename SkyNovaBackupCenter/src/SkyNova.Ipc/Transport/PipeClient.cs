using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
using SkyNova.Ipc.Contracts;

namespace SkyNova.Ipc.Transport;

/// <summary>
/// Client for the service pipe. Exposes a strongly-typed <see cref="IBackupCenterApi"/> proxy and an event stream.
/// Reconnects automatically when the service restarts.
/// </summary>
public sealed class PipeClient : IServiceEventSink, IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<IpcResponse>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private long _nextId;

    public event Action<ServiceEvent>? EventReceived;
    public event Action<bool>? ConnectionChanged;
    public bool IsConnected => _pipe?.IsConnected == true;
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromMinutes(10);

    public PipeClient(string? pipeName = null)
    {
        _pipeName = pipeName ?? IpcConstants.PipeName;
        Api = ApiProxy.Create(this);
    }

    public IBackupCenterApi Api { get; }

    public async Task ConnectAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected) return;
            _pipe?.Dispose();
            var options = PipeOptions.Asynchronous;
            if (!OperatingSystem.IsWindows()) options |= PipeOptions.CurrentUserOnly;
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, options, System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds, ct).ConfigureAwait(false);
            _pipe = pipe;
            _readCts = new CancellationTokenSource();
            _ = Task.Run(() => ReadLoopAsync(pipe, _readCts.Token));
            ConnectionChanged?.Invoke(true);
        }
        finally { _connectLock.Release(); }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var resp = await Framing.ReadAsync<IpcResponse>(pipe, ct).ConfigureAwait(false);
                if (resp is null) break;
                if (resp.Id == 0 && resp.Event is { } ev)
                {
                    var e = ev.Deserialize<ServiceEvent>(IpcJson.Options);
                    if (e is not null) EventReceived?.Invoke(e);
                    continue;
                }
                if (_pending.TryRemove(resp.Id, out var tcs)) tcs.TrySetResult(resp);
            }
        }
        catch { /* fall through to disconnect */ }
        foreach (var kv in _pending)
            if (_pending.TryRemove(kv.Key, out var t)) t.TrySetException(new IpcException("The connection to SkyNova Backup Service was lost."));
        ConnectionChanged?.Invoke(false);
    }

    internal async Task<JsonElement?> CallAsync(string method, object?[] args, Type[] argTypes)
    {
        if (!IsConnected) await ConnectAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var id = Interlocked.Increment(ref _nextId);
        var req = new IpcRequest
        {
            Id = id, Method = method,
            Args = args.Select((a, i) => JsonSerializer.SerializeToElement(a, argTypes[i], IpcJson.Options)).ToArray(),
        };
        var tcs = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await Framing.WriteAsync(_pipe!, req, _writeLock, CancellationToken.None).ConfigureAwait(false);
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(CallTimeout)).ConfigureAwait(false);
        if (completed != tcs.Task) { _pending.TryRemove(id, out _); throw new TimeoutException($"'{method}' timed out."); }
        var resp = await tcs.Task.ConfigureAwait(false);
        if (!resp.Ok)
        {
            if (resp.ErrorType == "Unauthorized") throw new IpcUnauthorizedException(resp.Error ?? "Access denied.");
            throw new IpcException(resp.Error ?? "Service error.", resp.ErrorType);
        }
        return resp.Result;
    }

    public async ValueTask DisposeAsync()
    {
        _readCts?.Cancel();
        if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>DispatchProxy-based implementation of the API interface.</summary>
    public class ApiProxy : DispatchProxy
    {
        private PipeClient _client = null!;

        internal static IBackupCenterApi Create(PipeClient client)
        {
            var proxy = Create<IBackupCenterApi, ApiProxy>();
            ((ApiProxy)(object)proxy)._client = client;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            var types = targetMethod.GetParameters().Select(p => p.ParameterType).ToArray();
            var call = _client.CallAsync(targetMethod.Name, args ?? Array.Empty<object?>(), types);
            if (!targetMethod.ReturnType.IsGenericType) return call;
            var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
            var convert = typeof(ApiProxy).GetMethod(nameof(Convert), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(resultType);
            return convert.Invoke(null, new object[] { call });
        }

        private static async Task<T> Convert<T>(Task<JsonElement?> call)
        {
            var el = await call.ConfigureAwait(false);
            if (el is null || el.Value.ValueKind == JsonValueKind.Null) return default!;
            return el.Value.Deserialize<T>(IpcJson.Options)!;
        }
    }
}
