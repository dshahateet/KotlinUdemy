using SkyNova.Core.Model;

namespace SkyNova.Core.Abstractions;

public sealed record AvailabilitySample(Guid ServerId, DateTimeOffset TimestampUtc, bool Online, double? LatencyMs, string? Error);
public sealed record StorageSample(Guid DestinationId, DateTimeOffset TimestampUtc, long? UsedBytes, long? FreeBytes, long? TotalBytes);

public sealed class BenchmarkRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BenchmarkId { get; set; }
    public Guid BackupId { get; set; }
    public string DatabaseName { get; set; } = "";
    public long InputBytes { get; set; }
    public ArchiveFormat Format { get; set; }
    public CompressionLevel Level { get; set; }
    public long OutputBytes { get; set; }
    public double Seconds { get; set; }
    public double? CpuPercent { get; set; }
    public long? PeakMemoryBytes { get; set; }
    public bool Verified { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CompletedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Time-series and history data used by the dashboard, reports and Compression Center.</summary>
public interface IMetricsRepository
{
    Task AddAvailabilityAsync(AvailabilitySample sample, CancellationToken ct = default);
    Task<IReadOnlyList<AvailabilitySample>> GetAvailabilityAsync(DateTimeOffset fromUtc, Guid? serverId = null, CancellationToken ct = default);
    Task AddStorageSampleAsync(StorageSample sample, CancellationToken ct = default);
    Task<IReadOnlyList<StorageSample>> GetStorageSamplesAsync(DateTimeOffset fromUtc, CancellationToken ct = default);
    Task AddNotificationAsync(NotificationMessage message, CancellationToken ct = default);
    Task<IReadOnlyList<NotificationMessage>> GetNotificationsAsync(int take, CancellationToken ct = default);
    Task AddBenchmarkAsync(BenchmarkRecord record, CancellationToken ct = default);
    Task<IReadOnlyList<BenchmarkRecord>> GetBenchmarksAsync(Guid? backupId, CancellationToken ct = default);
    /// <summary>Deletes samples/history older than the cutoff (never touches the backup catalog).</summary>
    Task PruneAsync(DateTimeOffset olderThanUtc, CancellationToken ct = default);
}
