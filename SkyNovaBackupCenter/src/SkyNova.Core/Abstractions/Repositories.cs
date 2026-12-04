using SkyNova.Core.Model;

namespace SkyNova.Core.Abstractions;

public interface IServerRepository
{
    Task<IReadOnlyList<SqlServerRegistration>> GetAllAsync(CancellationToken ct = default);
    Task<SqlServerRegistration?> GetAsync(Guid id, CancellationToken ct = default);
    Task UpsertAsync(SqlServerRegistration server, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    Task SaveSnapshotAsync(ServerSnapshot snapshot, CancellationToken ct = default);
    Task<ServerSnapshot?> GetSnapshotAsync(Guid serverId, CancellationToken ct = default);
    Task<IReadOnlyList<ServerSnapshot>> GetSnapshotsAsync(CancellationToken ct = default);
    Task ReplaceDatabasesAsync(Guid serverId, IReadOnlyList<DatabaseInfo> databases, CancellationToken ct = default);
    Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(Guid? serverId = null, CancellationToken ct = default);
    Task<IReadOnlyList<DatabaseSettings>> GetDatabaseSettingsAsync(CancellationToken ct = default);
    Task UpsertDatabaseSettingsAsync(DatabaseSettings settings, CancellationToken ct = default);
}

public interface IPlanRepository
{
    Task<IReadOnlyList<BackupPlan>> GetAllAsync(CancellationToken ct = default);
    Task<BackupPlan?> GetAsync(Guid id, CancellationToken ct = default);
    Task UpsertAsync(BackupPlan plan, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IDestinationRepository
{
    Task<IReadOnlyList<StorageDestination>> GetAllAsync(CancellationToken ct = default);
    Task<StorageDestination?> GetAsync(Guid id, CancellationToken ct = default);
    Task UpsertAsync(StorageDestination destination, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<CloudAccount>> GetCloudAccountsAsync(CancellationToken ct = default);
    Task<CloudAccount?> GetCloudAccountAsync(Guid id, CancellationToken ct = default);
    Task UpsertCloudAccountAsync(CloudAccount account, CancellationToken ct = default);
    Task DeleteCloudAccountAsync(Guid id, CancellationToken ct = default);
}

public interface IJobRepository
{
    /// <summary>Inserts the job unless a job with the same (PlanId, ScheduleRuleId, ServerId, DatabaseName, ScheduledForUtc) exists. Returns false on duplicate.</summary>
    Task<bool> TryInsertAsync(BackupJob job, CancellationToken ct = default);
    Task UpdateAsync(BackupJob job, CancellationToken ct = default);
    Task<BackupJob?> GetAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<BackupJob>> GetActiveAsync(CancellationToken ct = default);
    Task<IReadOnlyList<BackupJob>> GetRecentAsync(int take, DateTimeOffset? sinceUtc = null, CancellationToken ct = default);
    Task<IReadOnlyList<BackupJob>> QueryAsync(JobQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<JobTransfer>> GetTransfersAsync(Guid jobId, CancellationToken ct = default);
    Task<IReadOnlyList<JobTransfer>> GetPendingTransfersAsync(CancellationToken ct = default);
    Task UpsertTransferAsync(JobTransfer transfer, CancellationToken ct = default);
    Task AppendLogAsync(JobLogEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<JobLogEntry>> GetLogAsync(Guid jobId, CancellationToken ct = default);
}

public sealed class JobQuery
{
    public Guid? ServerId { get; init; }
    public string? DatabaseName { get; init; }
    public IReadOnlyCollection<JobStatus>? Statuses { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public int Take { get; init; } = 500;
}

public interface ICatalogRepository
{
    Task InsertAsync(BackupRecord record, CancellationToken ct = default);
    Task UpdateAsync(BackupRecord record, CancellationToken ct = default);
    Task<BackupRecord?> GetAsync(Guid id, CancellationToken ct = default);
    Task<bool> ExistsAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<BackupRecord>> QueryAsync(CatalogQuery query, CancellationToken ct = default);
    Task UpsertLocationAsync(BackupLocation location, CancellationToken ct = default);
    Task<IReadOnlyList<RestoreOperation>> GetRestoreOperationsAsync(int take, CancellationToken ct = default);
    Task UpsertRestoreOperationAsync(RestoreOperation op, CancellationToken ct = default);
}

public sealed class CatalogQuery
{
    public Guid? ServerId { get; init; }
    public string? DatabaseName { get; init; }
    public BackupType? BackupType { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public bool IncludeDeleted { get; init; }
    public int Take { get; init; } = 1000;
}

public interface IAuditLog
{
    Task WriteAsync(string user, string action, string? target, string? detail, bool success = true, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEntry>> QueryAsync(DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int take, CancellationToken ct = default);
    /// <summary>Recomputes the hash chain; returns the id of the first tampered entry or null.</summary>
    Task<long?> VerifyChainAsync(CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);
    Task SetAsync<T>(string key, T value, CancellationToken ct = default);
}

public interface IUserRepository
{
    Task<IReadOnlyList<AppUser>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(AppUser user, CancellationToken ct = default);
    Task DeleteAsync(string accountName, CancellationToken ct = default);
}

public interface INotificationChannelRepository
{
    Task<IReadOnlyList<NotificationChannel>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(NotificationChannel channel, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}
