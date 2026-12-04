using SkyNova.Core.Model;

namespace SkyNova.Security.Policy;

/// <summary>Operations subject to role-based access control.</summary>
public enum SecuredOperation
{
    ViewDashboard, ViewHistory, ViewReports, ViewAuditLog,
    RunBackupNow, CancelJob, ManagePlans, ManageServers, ManageDestinations, ManageNotifications,
    Restore, RunRestoreTest, DeleteBackups,
    ManageEncryptionKeys, ExportRecoveryKit, ManageUsers, ManageSettings, ExportDiagnostics,
}

/// <summary>Static mapping of <see cref="UserRole"/> to the operations it may perform.</summary>
public static class RolePolicy
{
    private static readonly HashSet<SecuredOperation> Viewer =
        [SecuredOperation.ViewDashboard, SecuredOperation.ViewHistory, SecuredOperation.ViewReports];

    private static readonly HashSet<SecuredOperation> RestoreOperator =
        [.. Viewer, SecuredOperation.Restore, SecuredOperation.RunRestoreTest];

    private static readonly HashSet<SecuredOperation> BackupOperator =
        [.. Viewer, SecuredOperation.RunBackupNow, SecuredOperation.CancelJob, SecuredOperation.RunRestoreTest];

    /// <summary>True when <paramref name="role"/> may perform <paramref name="operation"/>. Administrators may do everything.</summary>
    public static bool IsAllowed(UserRole role, SecuredOperation operation) => role switch
    {
        UserRole.Administrator => true,
        UserRole.BackupOperator => BackupOperator.Contains(operation),
        UserRole.RestoreOperator => RestoreOperator.Contains(operation),
        UserRole.ReadOnlyViewer => Viewer.Contains(operation),
        _ => false,
    };

    /// <summary>Throws <see cref="UnauthorizedAccessException"/> when the operation is not allowed.</summary>
    public static void Demand(UserRole role, SecuredOperation operation)
    {
        if (!IsAllowed(role, operation))
            throw new UnauthorizedAccessException($"Role {role} is not allowed to perform {operation}.");
    }
}
