using SkyNova.Compression;
using SkyNova.Data;
using SkyNova.Engine;

namespace SkyNova.Backup.Service.Hosting;

/// <summary>Adapts the static sampler of SkyNova.Compression to the engine's <see cref="ICompressionSampler"/>.</summary>
public sealed class SamplerAdapter : ICompressionSampler
{
    public Task<double> EstimateSavingsPercentAsync(string file, CancellationToken ct) =>
        CompressionSampler.EstimateSavingsPercentAsync(file, ct: ct);
}

/// <summary>
/// Protects the Backup Center's own state: a consistent copy of skynova.db (VACUUM INTO) is written daily to
/// %ProgramData%\SkyNova\db-backups, keeping the last 14. Together with the manifests on every destination this
/// allows the catalog to be recovered after corruption.
/// </summary>
public sealed class CatalogDatabaseBackupWorker(SqliteDatabase db, ServicePaths paths, ILogger<CatalogDatabaseBackupWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var folder = Path.Combine(paths.DataDirectory, "db-backups");
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var newest = new DirectoryInfo(folder).EnumerateFiles("skynova-*.db").OrderByDescending(f => f.CreationTimeUtc).FirstOrDefault();
                if (newest is null || DateTime.UtcNow - newest.CreationTimeUtc > TimeSpan.FromHours(23))
                {
                    var target = Path.Combine(folder, $"skynova-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
                    await db.BackupToAsync(target, stoppingToken);
                    log.LogInformation("Catalog database copied to {File}", target);
                    // These are the service's own internal copies (not user backups), pruned to the newest 14.
                    foreach (var old in new DirectoryInfo(folder).EnumerateFiles("skynova-*.db").OrderByDescending(f => f.CreationTimeUtc).Skip(14))
                        old.Delete();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Catalog database copy failed"); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
