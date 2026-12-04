using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;

namespace SkyNova.App.Services;

public sealed record WindowsServiceState(bool Installed, ServiceControllerStatus? Status, ServiceStartMode? StartType, string? DisplayName);

/// <summary>
/// Controls the "SkyNova.Backup.Service" Windows service. Start/Stop need administrative rights; when the current
/// process is not elevated, an elevated <c>sc.exe</c> helper is launched (UAC prompt) after the user agrees.
/// </summary>
public sealed class WindowsServiceManager
{
    public const string ServiceName = "SkyNova.Backup.Service";

    public WindowsServiceState Query()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            var status = sc.Status; // throws InvalidOperationException when not installed
            return new WindowsServiceState(true, status, sc.StartType, sc.DisplayName);
        }
        catch (InvalidOperationException)
        {
            return new WindowsServiceState(false, null, null, null);
        }
        catch (PlatformNotSupportedException)
        {
            return new WindowsServiceState(false, null, null, null);
        }
    }

    /// <summary>Tries the operation directly. Returns false when access is denied (caller may then offer elevation).</summary>
    public async Task<bool> TryControlAsync(string action, CancellationToken ct = default)
    {
        try
        {
            await Task.Run(() =>
            {
                using var sc = new ServiceController(ServiceName);
                switch (action)
                {
                    case "start":
                        if (sc.Status != ServiceControllerStatus.Running) { sc.Start(); sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60)); }
                        break;
                    case "stop":
                        if (sc.Status != ServiceControllerStatus.Stopped) { sc.Stop(); sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(90)); }
                        break;
                    case "restart":
                        if (sc.Status != ServiceControllerStatus.Stopped) { sc.Stop(); sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(90)); }
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
                        break;
                }
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 5 })
        {
            return false; // ERROR_ACCESS_DENIED
        }
    }

    /// <summary>Runs the action through an elevated helper (UAC). Throws when the user declines the prompt.</summary>
    public async Task RunElevatedAsync(string action)
    {
        var args = action switch
        {
            "start" => $"/c sc.exe start \"{ServiceName}\"",
            "stop" => $"/c sc.exe stop \"{ServiceName}\"",
            _ => $"/c sc.exe stop \"{ServiceName}\" & timeout /t 5 /nobreak >nul & sc.exe start \"{ServiceName}\"",
        };
        var psi = new ProcessStartInfo("cmd.exe", args)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the elevated helper.");
            await p.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException(Loc.T("ServiceMgmt.ElevationDeclined"));
        }
    }
}
