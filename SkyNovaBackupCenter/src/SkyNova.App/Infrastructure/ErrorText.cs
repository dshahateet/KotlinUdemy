using SkyNova.Ipc.Transport;

namespace SkyNova.App.Infrastructure;

/// <summary>Turns exceptions into a friendly, localized headline while keeping the real error message visible.</summary>
public static class ErrorText
{
    public static string Title(Exception ex) => ex switch
    {
        InsufficientPermissionsException => Loc.T("Error.PermissionTitle"),
        TimeoutException => Loc.T("Error.TimeoutTitle"),
        IpcException => Loc.T("Error.ServiceTitle"),
        OperationCanceledException => Loc.T("Error.CancelledTitle"),
        _ => Loc.T("Error.GenericTitle"),
    };

    public static string From(Exception ex)
    {
        ex = Unwrap(ex);
        return ex switch
        {
            InsufficientPermissionsException p => Loc.F("Error.Permission", Loc.Enum(p.RequiredRole)),
            TimeoutException => Loc.T("Error.Timeout") + " " + ex.Message,
            _ => ex.Message,
        };
    }

    public static Exception Unwrap(Exception ex)
    {
        while (ex is AggregateException { InnerException: not null } ag) ex = ag.InnerException!;
        while (ex is System.Reflection.TargetInvocationException { InnerException: not null } ti) ex = ti.InnerException!;
        return ex;
    }
}
