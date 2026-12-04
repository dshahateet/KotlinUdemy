using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Engine;

/// <summary>Builds human-readable notifications with the real failure reason and routes them to channels, history and the UI.</summary>
public sealed class NotificationService(EngineContext ctx)
{
    private readonly ILogger _log = ctx.LoggerFactory.CreateLogger<NotificationService>();

    public async Task PublishAsync(NotificationMessage message, IReadOnlyCollection<Guid>? channels = null)
    {
        message = message with { WhenUtc = message.WhenUtc ?? ctx.Clock.UtcNow };
        try { await ctx.Metrics.AddNotificationAsync(message).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not store notification history"); }
        ctx.Events.Notification(message);
        try { await ctx.Notifications.PublishAsync(message, channels, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning(ex, "Notification dispatch failed"); }
    }

    private async Task<(string Server, IReadOnlyCollection<Guid>? Channels, BackupPlan? Plan)> ContextFor(BackupJob job)
    {
        var server = await ctx.Servers.GetAsync(job.ServerId).ConfigureAwait(false);
        var plan = job.PlanId is { } pid ? await ctx.Plans.GetAsync(pid).ConfigureAwait(false) : null;
        IReadOnlyCollection<Guid>? channels = plan?.Notifications.ChannelIds is { Count: > 0 } ids ? ids : null;
        return (server?.DisplayName ?? job.ServerId.ToString(), channels, plan);
    }

    public async Task JobFinishedAsync(BackupJob job)
    {
        var (server, channels, plan) = await ContextFor(job).ConfigureAwait(false);
        var settings = plan?.Notifications ?? new NotificationSettings();
        var type = job.BackupType == BackupType.Full ? (job.CopyOnly ? "Full (copy-only)" : "Full") : job.BackupType.ToString();
        var when = job.FinishedUtc ?? ctx.Clock.UtcNow;
        var duration = job.StartedUtc is { } s ? when - s : TimeSpan.Zero;
        switch (job.Status)
        {
            case JobStatus.Completed when settings.NotifyOnSuccess:
                var saved = (job.DatabaseSizeBytes ?? 0) - (job.ArtifactSizeBytes ?? 0);
                await PublishAsync(new NotificationMessage(NotificationEvent.BackupSucceeded, Severity.Success,
                    $"Backup succeeded: {job.DatabaseName}",
                    $"{type} backup of {job.DatabaseName} on {server} completed in {duration:hh\\:mm\\:ss}. " +
                    $"Database {Format.Bytes(job.DatabaseSizeBytes ?? 0)} → final {Format.Bytes(job.ArtifactSizeBytes ?? 0)} ({job.ArchiveFormatUsed}); saved {Format.Bytes(Math.Max(0, saved))}.",
                    server, job.DatabaseName, when), channels).ConfigureAwait(false);
                break;
            case JobStatus.PartialSuccess when settings.NotifyOnPartialSuccess:
                await PublishAsync(new NotificationMessage(NotificationEvent.BackupPartialSuccess, Severity.Warning,
                    $"Backup partially succeeded: {job.DatabaseName}",
                    $"{type} backup of {job.DatabaseName} on {server} was created and verified, but not every destination succeeded: {job.ErrorMessage}. Failed destinations are retried automatically.",
                    server, job.DatabaseName, when), channels).ConfigureAwait(false);
                break;
            case JobStatus.Failed when settings.NotifyOnFailure:
                var ev = job.ErrorCategory switch
                {
                    "Integrity" => NotificationEvent.VerificationFailed,
                    "Encryption" => NotificationEvent.EncryptionFailed,
                    _ when job.Stage is JobStage.Compressing or JobStage.VerifyingArchive => NotificationEvent.CompressionFailed,
                    _ when job.Stage is JobStage.Transferring or JobStage.VerifyingDestinations => NotificationEvent.TransferFailed,
                    _ => NotificationEvent.BackupFailed,
                };
                await PublishAsync(new NotificationMessage(ev, Severity.Error,
                    $"Backup FAILED: {job.DatabaseName} on {server}",
                    $"{type} backup of {job.DatabaseName} on {server} failed at stage {job.Stage} after {job.Attempt} attempt(s). Reason: {job.ErrorMessage}",
                    server, job.DatabaseName, when), channels).ConfigureAwait(false);
                break;
        }
    }

    public async Task TransferFailedAsync(BackupJob job, StorageDestination dest, string reason, bool authExpired)
    {
        var (server, channels, _) = await ContextFor(job).ConfigureAwait(false);
        var cloud = dest.Kind is DestinationKind.GoogleDrive or DestinationKind.OneDrive;
        var ev = authExpired ? NotificationEvent.CloudAuthExpired : cloud ? NotificationEvent.CloudUploadFailed : NotificationEvent.TransferFailed;
        await PublishAsync(new NotificationMessage(ev, Severity.Error,
            authExpired ? $"Cloud authorization expired: {dest.Name}" : $"Transfer failed: {job.DatabaseName} → {dest.Name}",
            authExpired
                ? $"The {dest.Kind} account used by '{dest.Name}' must be re-authorized in Storage Destinations. Backups remain in the other destinations and staging; the upload resumes after re-authorization. Detail: {reason}"
                : $"Copying {job.ArtifactFileName} to '{dest.Name}' failed: {reason}. The backup itself is intact; other destinations are unaffected.",
            server, job.DatabaseName), channels).ConfigureAwait(false);
    }

    public async Task UsbMissingAsync(BackupJob job, string destinationName, string reason)
    {
        var (server, channels, _) = await ContextFor(job).ConfigureAwait(false);
        await PublishAsync(new NotificationMessage(NotificationEvent.UsbNotConnected, Severity.Warning,
            $"USB disk not connected: {destinationName}",
            $"{reason}. The copy of {job.ArtifactFileName} is waiting and will continue automatically when the disk is connected (drive letter changes are detected).",
            server, job.DatabaseName), channels).ConfigureAwait(false);
    }

    public Task ServerUnreachableAsync(SqlServerRegistration server, string reason) =>
        PublishAsync(new NotificationMessage(NotificationEvent.ServerUnreachable, Severity.Error, $"SQL Server unreachable: {server.DisplayName}",
            $"{server.DisplayName} ({server.DataSource}) did not respond: {reason}", server.DisplayName));

    public Task LowStorageAsync(StorageDestination dest, long free, long minimum) =>
        PublishAsync(new NotificationMessage(NotificationEvent.LowStorage, Severity.Warning, $"Low storage: {dest.Name}",
            $"'{dest.Name}' has {Format.Bytes(free)} free, below the configured minimum of {Format.Bytes(minimum)}."));

    public Task RpoExceededAsync(string server, string database, TimeSpan age, TimeSpan rpo) =>
        PublishAsync(new NotificationMessage(NotificationEvent.RpoExceeded, Severity.Error, $"RPO exceeded: {database}",
            $"The newest verified backup of {database} on {server} is {age.TotalHours:0.#} h old; the recovery point objective is {rpo.TotalHours:0.#} h.", server, database));

    public Task RestoreTestFailedAsync(string server, string database, string reason) =>
        PublishAsync(new NotificationMessage(NotificationEvent.RestoreTestFailed, Severity.Error, $"Restore test FAILED: {database}",
            $"The automated restore test of {database} (from {server}) failed: {reason}", server, database));
}
