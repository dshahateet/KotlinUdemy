using System.Security.Principal;
using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Engine;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Backup.Service.Hosting;

/// <summary>Well-known locations. Data lives in %ProgramData%\SkyNova (survives upgrades and uninstall).</summary>
public sealed class ServicePaths
{
    public string DataDirectory { get; }
    public string DatabaseFile => Path.Combine(DataDirectory, "skynova.db");
    public string LogDirectory => Path.Combine(DataDirectory, "logs");
    public string SecretsDirectory => Path.Combine(DataDirectory, "secrets");
    public string ToolsDirectory => Path.Combine(AppContext.BaseDirectory, "tools");

    public ServicePaths(string? overrideDir = null)
    {
        DataDirectory = overrideDir
                        ?? Environment.GetEnvironmentVariable("SKYNOVA_DATA_DIR")
                        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SkyNova");
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(SecretsDirectory);
    }
}

/// <summary>Bridges engine events to connected desktop clients.</summary>
public sealed class PipeEngineEvents : IEngineEvents
{
    private PipeServer? _server;
    public void Attach(PipeServer server) => _server = server;
    public void JobProgress(JobProgress progress) => _server?.Broadcast(new ServiceEvent { Kind = "progress", Progress = progress });
    public void JobChanged(BackupJob job) => _server?.Broadcast(new ServiceEvent { Kind = "job", Job = job });
    public void Notification(NotificationMessage message) => _server?.Broadcast(new ServiceEvent { Kind = "notification", Notification = message });
    public void RestoreChanged(RestoreOperation operation) => _server?.Broadcast(new ServiceEvent { Kind = "restore", Restore = operation });
}

/// <summary>
/// RBAC: resolves the role of the Windows account connected to the pipe.
///  * Members of BUILTIN\Administrators are always Administrator (bootstrap and break-glass; also audited).
///  * Otherwise the highest role among entries matching the account name or one of its groups ("group:DOMAIN\Group").
///  * Accounts with no matching entry are refused.
/// </summary>
public sealed class CallerAuthorizer(IUserRepository users, IAuditLog audit, ILogger<CallerAuthorizer> log) : ICallerAuthorizer
{
    public async Task<CallerContext> AuthorizeAsync(string accountName, IReadOnlyList<string> groupSids, bool isLocalAdministrator, CancellationToken ct)
    {
        if (isLocalAdministrator) return new CallerContext(accountName, UserRole.Administrator, true);
        var entries = await users.GetAllAsync(ct).ConfigureAwait(false);
        UserRole? best = null;
        foreach (var e in entries)
        {
            var matches = e.AccountName.StartsWith("group:", StringComparison.OrdinalIgnoreCase)
                ? GroupMatches(e.AccountName[6..], groupSids)
                : string.Equals(e.AccountName, accountName, StringComparison.OrdinalIgnoreCase);
            if (matches && (best is null || e.Role > best)) best = e.Role;
        }
        if (best is null)
        {
            await audit.WriteAsync(accountName, "AccessDenied", "pipe", "Account has no SkyNova role", false, ct).ConfigureAwait(false);
            log.LogWarning("Refused pipe connection from {Account}: no role assigned", accountName);
            throw new UnauthorizedAccessException($"'{accountName}' has no role in SkyNova Backup Center. Ask an administrator to add you in Security.");
        }
        return new CallerContext(accountName, best.Value, false);
    }

    private static bool GroupMatches(string groupName, IReadOnlyList<string> sids)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var sid = ((SecurityIdentifier)new NTAccount(groupName).Translate(typeof(SecurityIdentifier))).Value;
            return sids.Contains(sid, StringComparer.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
