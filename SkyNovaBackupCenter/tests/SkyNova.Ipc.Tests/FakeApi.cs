using System.Collections.Concurrent;
using System.Reflection;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Ipc.Tests;

/// <summary>
/// Fake <see cref="IBackupCenterApi"/> built on DispatchProxy: every call is recorded; behaviour per method name is configurable.
/// Unconfigured methods return a completed task with default(T).
/// </summary>
public class FakeApi : DispatchProxy
{
    public ConcurrentQueue<(string Method, object?[] Args, CallerContext? Caller)> Calls { get; } = new();
    public Dictionary<string, Func<object?[], object?>> Handlers { get; } = new();

    public static (IBackupCenterApi Api, FakeApi Fake) Create()
    {
        var api = Create<IBackupCenterApi, FakeApi>();
        return (api, (FakeApi)(object)api);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        args ??= Array.Empty<object?>();
        Calls.Enqueue((targetMethod.Name, args, CallerScope.Current));
        var ret = targetMethod.ReturnType;
        if (Handlers.TryGetValue(targetMethod.Name, out var handler))
        {
            var value = handler(args); // may throw synchronously
            if (value is Task t) return t;
            return FromResult(ret, value);
        }
        return FromResult(ret, null);
    }

    private static object FromResult(Type taskType, object? value)
    {
        if (!taskType.IsGenericType) return Task.CompletedTask;
        var t = taskType.GetGenericArguments()[0];
        var v = value ?? (t.IsValueType ? Activator.CreateInstance(t) : null);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(t).Invoke(null, new[] { v })!;
    }
}
