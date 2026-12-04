using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using SkyNova.Core.Model;
using SkyNova.Ipc.Contracts;

namespace SkyNova.Ipc.Transport;

/// <summary>Identity of the process on the other side of the pipe, resolved by the server.</summary>
public sealed record CallerContext(string AccountName, UserRole Role, bool IsLocalAdministrator);

/// <summary>Resolves the role of the connected Windows user.</summary>
public interface ICallerAuthorizer
{
    Task<CallerContext> AuthorizeAsync(string accountName, IReadOnlyList<string> groupSids, bool isLocalAdministrator, CancellationToken ct);
}

/// <summary>Ambient caller for the duration of one API call (used by the API implementation for auditing).</summary>
public static class CallerScope
{
    private static readonly AsyncLocal<CallerContext?> _current = new();
    public static CallerContext? Current { get => _current.Value; set => _current.Value = value; }
    public static string UserName => Current?.AccountName ?? "system";
}

/// <summary>Maps IPC requests to <see cref="IBackupCenterApi"/> methods with role checks.</summary>
public sealed class ApiDispatcher(IBackupCenterApi implementation)
{
    private static readonly ConcurrentDictionary<string, MethodInfo> Methods = new(
        typeof(IBackupCenterApi).GetMethods().ToDictionary(m => m.Name, m => m));

    public static IReadOnlyCollection<string> MethodNames => Methods.Keys.ToList();

    public static UserRole RequiredRole(MethodInfo m) =>
        m.GetCustomAttribute<RequiresRoleAttribute>()?.Role ?? UserRole.Administrator; // default deny-to-admin

    public async Task<IpcResponse> DispatchAsync(IpcRequest request, CallerContext caller)
    {
        // A malformed frame ("method":null / "args":null) must still get an error response, not an exception.
        if (request.Method is null || !Methods.TryGetValue(request.Method, out var method))
            return new IpcResponse { Id = request.Id, Ok = false, Error = $"Unknown method '{request.Method}'.", ErrorType = "NotFound" };

        var required = RequiredRole(method);
        if (caller.Role < required)
            return new IpcResponse { Id = request.Id, Ok = false, Error = $"Access denied: '{request.Method}' requires the {required} role (you are {caller.Role}).", ErrorType = "Unauthorized" };

        var parameters = method.GetParameters();
        if (request.Args is null || request.Args.Length != parameters.Length)
            return new IpcResponse { Id = request.Id, Ok = false, Error = $"'{request.Method}' expects {parameters.Length} argument(s).", ErrorType = "BadRequest" };

        object?[] args;
        try
        {
            args = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
                args[i] = request.Args[i].ValueKind == JsonValueKind.Null ? null : request.Args[i].Deserialize(parameters[i].ParameterType, IpcJson.Options);
        }
        catch (JsonException ex)
        {
            return new IpcResponse { Id = request.Id, Ok = false, Error = "Invalid arguments: " + ex.Message, ErrorType = "BadRequest" };
        }

        CallerScope.Current = caller;
        try
        {
            var task = (Task)method.Invoke(implementation, args)!;
            await task.ConfigureAwait(false);
            JsonElement? result = null;
            if (method.ReturnType.IsGenericType)
            {
                var value = method.ReturnType.GetProperty("Result")!.GetValue(task);
                result = JsonSerializer.SerializeToElement(value, method.ReturnType.GetGenericArguments()[0], IpcJson.Options);
            }
            return new IpcResponse { Id = request.Id, Ok = true, Result = result };
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException { InnerException: { } ie } ? ie : ex;
            return new IpcResponse { Id = request.Id, Ok = false, Error = inner.Message, ErrorType = inner.GetType().Name };
        }
        finally { CallerScope.Current = null; }
    }
}
