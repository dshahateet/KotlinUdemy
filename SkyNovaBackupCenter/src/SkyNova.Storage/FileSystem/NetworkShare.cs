using System.Collections.Concurrent;
using SkyNova.Storage.Interop;

namespace SkyNova.Storage.FileSystem;

/// <summary>Establishes SMB sessions to a share root (\\server\share) with explicit credentials.</summary>
public interface INetworkShareConnector
{
    /// <summary>Connects (or re-connects when <paramref name="force"/>) to <paramref name="shareRoot"/>. A null user means "use the service identity".</summary>
    Task ConnectAsync(string shareRoot, string? userName, string? password, bool force, CancellationToken ct);
}

/// <summary>UNC validation helpers.</summary>
public static class NetworkPath
{
    /// <summary>
    /// Validates a UNC folder path and returns its share root (\\server\share). Mapped drive letters are rejected:
    /// drive mappings belong to an interactive logon session and are invisible to the Windows service.
    /// </summary>
    public static string GetShareRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A network destination needs a UNC path such as \\\\server\\share\\Backups.");
        var p = path.Trim().Replace('/', '\\');
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
            throw new ArgumentException(
                $"'{path}' uses a drive letter. Mapped network drives exist only in a user's logon session and are not visible to the " +
                "SkyNova Windows service. Use the UNC path instead (for example \\\\fileserver\\backups\\sql).");
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Device paths are not supported for network destinations; use \\\\server\\share\\folder.");
        if (!p.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException($"'{path}' is not a UNC path. Use the form \\\\server\\share\\folder.");

        var parts = p[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            throw new ArgumentException($"'{path}' must include both a server and a share name (\\\\server\\share).");
        if (parts.Skip(2).Any(s => s is "." or ".."))
            throw new ArgumentException("'.' and '..' are not allowed in the network path.");
        return $@"\\{parts[0]}\{parts[1]}";
    }

    /// <summary>Normalized UNC folder (backslashes, no trailing separator).</summary>
    public static string Normalize(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        return p.TrimEnd('\\');
    }

    /// <summary>Maps a WNet / Win32 error code to an actionable, secret-free message.</summary>
    public static string DescribeError(int code, string shareRoot, string? userName) => code switch
    {
        5 => $"Access to {shareRoot} was denied. Grant the account {(userName ?? "used by the service")} share and NTFS modify permissions.",
        53 => $"The network path {shareRoot} was not found. Check the server name, DNS, that the server is online, and that SMB (TCP 445) is allowed by the firewall.",
        64 => $"The connection to {shareRoot} was dropped by the network (the specified network name is no longer available).",
        67 => $"The share name in {shareRoot} does not exist on the server. Check the share name.",
        86 => $"The password for {userName} was rejected by {shareRoot}. Update the stored network credential.",
        1203 => $"No network provider accepted {shareRoot}. Check the path and that the Workstation (LanmanWorkstation) service is running.",
        1219 => $"Windows already has a connection to this server with different credentials in the service's logon session (error 1219). " +
                "Windows allows only one set of credentials per server per logon session: use the same account for every share on this server, " +
                "or address the other destination by a different server name (FQDN or IP address).",
        1222 => "The network is not present or not started.",
        1311 => "No logon servers are available to validate the credentials (domain controller unreachable).",
        1326 => $"Logon failure for {userName} at {shareRoot}: unknown user name or bad password. Use DOMAIN\\user or SERVER\\user format.",
        1327 => $"The account {userName} has a logon restriction (time or workstation restriction).",
        1330 => $"The password of {userName} has expired.",
        1331 => $"The account {userName} is disabled.",
        1385 => $"The account {userName} has not been granted network logon rights on the file server.",
        1909 => $"The account {userName} is locked out.",
        2202 => $"The user name '{userName}' is invalid.",
        1244 => $"The request to {shareRoot} was not authenticated.",
        _ => $"Connecting to {shareRoot} failed with Windows error {code}.",
    };
}

/// <summary>Windows implementation using WNetAddConnection2 (no local device, CONNECT_TEMPORARY). No-op on other platforms.</summary>
public sealed class WNetShareConnector : INetworkShareConnector
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _connected = new(StringComparer.OrdinalIgnoreCase);

    public async Task ConnectAsync(string shareRoot, string? userName, string? password, bool force, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!force && _connected.ContainsKey(shareRoot)) return;

        var gate = _locks.GetOrAdd(shareRoot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && _connected.ContainsKey(shareRoot)) return;
            await Task.Run(() => Connect(shareRoot, userName, password, force), ct).ConfigureAwait(false);
            _connected[shareRoot] = true;
        }
        finally
        {
            gate.Release();
        }
    }

    private static void Connect(string shareRoot, string? userName, string? password, bool force)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (force) NativeMethods.WNetCancelConnection2(shareRoot, 0, true);

        var resource = new NativeMethods.NETRESOURCE { dwType = NativeMethods.RESOURCETYPE_DISK, lpRemoteName = shareRoot };
        var rc = NativeMethods.WNetAddConnection2(ref resource, password, userName, NativeMethods.CONNECT_TEMPORARY);
        if (rc == 1219 && !force)
        {
            // A stale connection of our own (same remote name) may hold other credentials: drop it and retry once.
            NativeMethods.WNetCancelConnection2(shareRoot, 0, true);
            rc = NativeMethods.WNetAddConnection2(ref resource, password, userName, NativeMethods.CONNECT_TEMPORARY);
        }
        if (rc is not 0 and not 85) // 85 = ERROR_ALREADY_ASSIGNED
            throw new NetworkShareException(NetworkPath.DescribeError(rc, shareRoot, userName), rc);
    }
}
