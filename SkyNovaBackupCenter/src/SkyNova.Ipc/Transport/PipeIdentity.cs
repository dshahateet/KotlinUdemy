using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace SkyNova.Ipc.Transport;

/// <summary>Reads the access token of a named-pipe client (Windows only).</summary>
[SupportedOSPlatform("windows")]
internal static class PipeIdentity
{
    private const uint TokenQuery = 0x0008;

    public static SafeAccessTokenHandle OpenClientToken(NamedPipeServerStream pipe)
    {
        // The whole impersonate / open / revert sequence runs on one dedicated thread so the impersonation can never leak
        // into a thread-pool thread.
        SafeAccessTokenHandle? token = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!ImpersonateNamedPipeClient(pipe.SafePipeHandle))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "ImpersonateNamedPipeClient failed");
                try
                {
                    if (!OpenThreadToken(GetCurrentThread(), TokenQuery, openAsSelf: true, out var t))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenThreadToken failed");
                    token = t;
                }
                finally
                {
                    if (!RevertToSelf()) Environment.FailFast("RevertToSelf failed after pipe impersonation.");
                }
            }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true, Name = "SkyNova pipe identity" };
        thread.Start();
        thread.Join();
        if (error is not null) throw error;
        return token!;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ImpersonateNamedPipeClient(SafePipeHandle hNamedPipe);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenThreadToken(IntPtr threadHandle, uint desiredAccess, bool openAsSelf, out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool RevertToSelf();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
}
