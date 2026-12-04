using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Core.Naming;

namespace SkyNova.Engine;

public sealed record TransferState(bool AllRequiredSucceeded, bool AllSucceeded, bool AnySucceeded, bool AllTerminal, string Summary);

/// <summary>
/// Distributes the single, already verified artifact to every destination of the plan. The SQL backup and the
/// compression happen exactly once; each destination has its own persisted status, retry counter and verification,
/// so a failing cloud upload is retried without touching SQL Server again.
/// </summary>
public sealed class TransferService(EngineContext ctx, NotificationService notify)
{
    private static readonly TimeSpan DevicePollInterval = TimeSpan.FromMinutes(2);

    public static bool IsSucceeded(JobTransfer t) => t.Status is TransferStatus.Verified or TransferStatus.Completed;
    public static bool IsTerminal(JobTransfer t) => t.Status is TransferStatus.Verified or TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Skipped;

    public async Task<IReadOnlyList<JobTransfer>> EnsureTransfersAsync(BackupJob job, BackupPlan plan, CancellationToken ct)
    {
        var existing = (await ctx.Jobs.GetTransfersAsync(job.Id, ct).ConfigureAwait(false)).ToList();
        foreach (var pd in plan.Destinations.Where(d => existing.All(e => e.DestinationId != d.DestinationId)))
        {
            var t = new JobTransfer { JobId = job.Id, DestinationId = pd.DestinationId, Role = pd.Role };
            await ctx.Jobs.UpsertTransferAsync(t, ct).ConfigureAwait(false);
            existing.Add(t);
        }
        return existing;
    }

    public async Task RunForJobAsync(BackupJob job, BackupPlan plan, SqlServerRegistration server, CancellationToken ct)
    {
        if (plan.Destinations.Count == 0) throw new PlanViolationException("The plan has no storage destination.");
        var transfers = await EnsureTransfersAsync(job, plan, ct).ConfigureAwait(false);
        var todo = transfers.Where(t => !IsTerminal(t)).OrderByDescending(t => plan.Destinations.FirstOrDefault(d => d.DestinationId == t.DestinationId)?.IsPrimary == true).ToList();
        if (plan.TransferMode == TransferMode.Parallel)
            await Task.WhenAll(todo.Select(t => TransferOneAsync(job, plan, server, t, ct))).ConfigureAwait(false);
        else
            foreach (var t in todo) await TransferOneAsync(job, plan, server, t, ct).ConfigureAwait(false);
    }

    /// <summary>Uploads + verifies one destination. Never throws for destination failures: the status records them.</summary>
    public async Task TransferOneAsync(BackupJob job, BackupPlan plan, SqlServerRegistration server, JobTransfer t, CancellationToken ct)
    {
        var dest = await ctx.Destinations.GetAsync(t.DestinationId, ct).ConfigureAwait(false);
        if (dest is null || !dest.Enabled)
        {
            t.Status = TransferStatus.Skipped;
            t.ErrorMessage = dest is null ? "Destination was deleted." : "Destination is disabled.";
            await ctx.Jobs.UpsertTransferAsync(t, ct).ConfigureAwait(false);
            await ctx.LogAsync(job, Severity.Warning, $"Destination skipped: {t.ErrorMessage}", ct).ConfigureAwait(false);
            return;
        }
        if (job.StagedArtifactPath is null || !File.Exists(job.StagedArtifactPath))
        {
            t.Status = TransferStatus.Failed;
            t.ErrorMessage = "The staged artifact is no longer available.";
            await ctx.Jobs.UpsertTransferAsync(t, ct).ConfigureAwait(false);
            return;
        }

        await ctx.Limits.Transfers.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var provider = ctx.Storage.Get(dest.Kind);
            var cap = ctx.Limits.EffectiveBandwidthKBps(dest.MaxBandwidthKBps);
            if (cap != dest.MaxBandwidthKBps)
            {
                // Apply the global bandwidth cap without mutating the stored destination.
                dest = System.Text.Json.JsonSerializer.Deserialize<StorageDestination>(System.Text.Json.JsonSerializer.Serialize(dest))!;
                dest.MaxBandwidthKBps = cap;
            }
            var naming = new NamingContext(server.DisplayName, server.InstanceLabel, job.DatabaseName,
                job.BackupTimestampLocal ?? ctx.Clock.UtcNow, job.BackupType, job.CopyOnly, job.NativeCompressionUsed, job.ShortId);
            var folder = FolderTemplate.Render(dest.FolderTemplate, naming);
            var size = FileOps.SizeOrZero(job.StagedArtifactPath);

            // Space check (where the provider can tell).
            var space = await provider.GetSpaceAsync(dest, ct).ConfigureAwait(false);
            if (space.FreeBytes is { } free && free - size < dest.MinimumFreeBytes)
                throw new InsufficientSpaceException($"'{dest.Name}' has {Format.Bytes(free)} free; {Format.Bytes(size)} + minimum {Format.Bytes(dest.MinimumFreeBytes)} required.");

            t.Status = TransferStatus.InProgress;
            t.StartedUtc ??= ctx.Clock.UtcNow;
            t.Attempt++;
            await ctx.Jobs.UpsertTransferAsync(t, ct).ConfigureAwait(false);
            var stage = dest.Kind is DestinationKind.GoogleDrive or DestinationKind.OneDrive ? "Uploading" : "Transferring";
            ctx.Progress.Stage(job.Id, JobStage.Transferring, $"{stage} to {dest.Name}", size, dest.Name);
            await ctx.LogAsync(job, Severity.Info, $"{stage} {job.ArtifactFileName} ({Format.Bytes(size)}) to {dest.Name} [{dest.Kind}] /{folder}", ct).ConfigureAwait(false);

            var resumeRef = $"transfer:{t.Id:N}:resume";
            var resume = await ctx.Secrets.GetAsync(resumeRef, ct).ConfigureAwait(false);
            var upload = await provider.UploadAsync(dest, job.StagedArtifactPath, folder, job.ArtifactFileName!, resume,
                async state =>
                {
                    if (state is null) await ctx.Secrets.DeleteAsync(resumeRef, CancellationToken.None).ConfigureAwait(false);
                    else await ctx.Secrets.SetAsync(resumeRef, state, CancellationToken.None).ConfigureAwait(false);
                },
                new Progress<long>(b => { t.BytesTransferred = b; ctx.Progress.Bytes(job.Id, b, dest.Name); }), ct).ConfigureAwait(false);
            await ctx.Secrets.DeleteAsync(resumeRef, CancellationToken.None).ConfigureAwait(false);
            t.RemotePath = upload.Remote.Path;
            t.RemoteId = upload.Remote.Id;
            t.Status = TransferStatus.Completed;
            await ctx.Jobs.UpsertTransferAsync(t, ct).ConfigureAwait(false);

            // Sidecar manifest (small; makes the backup self-describing for catalog rebuild / DR).
            var manifest = job.StagedArtifactPath + BackupManifest.Extension;
            if (File.Exists(manifest))
            {
                try
                {
                    var m = await provider.UploadAsync(dest, manifest, folder, job.ArtifactFileName + BackupManifest.Extension, null, _ => Task.CompletedTask, null, ct).ConfigureAwait(false);
                    t.ManifestRemotePath = m.Remote.Path;
                    t.ManifestRemoteId = m.Remote.Id;
                }
                catch (IOException ex) when (ex.Message.Contains("exists", StringComparison.OrdinalIgnoreCase))
                {
                    // manifest already uploaded by an earlier attempt
                }
            }

            if (plan.Verification.VerifyDestinations)
            {
                ctx.Progress.Stage(job.Id, JobStage.VerifyingDestinations, $"Verifying copy on {dest.Name}", size, dest.Name);
                var verify = await provider.VerifyAsync(dest, upload.Remote, size, job.ArtifactSha256!, plan.Verification.DownloadVerifyCloudWithoutChecksum, ct).ConfigureAwait(false);
                t.VerificationDetail = $"{verify.Method}: {verify.Detail}";
                if (!verify.Success)
                {
                    throw new IntegrityException($"Verification on '{dest.Name}' failed ({verify.Method}): {verify.Detail}");
                }
                t.Status = TransferStatus.Verified;
                job.Verification |= BackupVerificationState.BackupTransferred | BackupVerificationState.DestinationVerified;
                await ctx.LogAsync(job, Severity.Success, $"Copy on {dest.Name} verified ({verify.Method}).", ct).ConfigureAwait(false);
            }
            else
            {
                job.Verification |= BackupVerificationState.BackupTransferred;
                await ctx.LogAsync(job, Severity.Success, $"Copy on {dest.Name} completed (destination verification disabled in plan).", ct).ConfigureAwait(false);
            }
            t.FinishedUtc = ctx.Clock.UtcNow;
            t.ErrorMessage = null;
            t.NextAttemptUtc = null;
            await ctx.Jobs.UpsertTransferAsync(t, CancellationToken.None).ConfigureAwait(false);
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            t.Status = TransferStatus.Pending; // resumable on next start
            await ctx.Jobs.UpsertTransferAsync(t, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (DeviceNotAvailableException ex)
        {
            var firstTime = t.Status != TransferStatus.WaitingForDevice;
            t.Status = TransferStatus.WaitingForDevice;
            t.ErrorMessage = ex.Message;
            t.NextAttemptUtc = ctx.Clock.UtcNow + DevicePollInterval;
            if (t.Attempt > 0) t.Attempt--; // waiting for a device does not consume retries
            await ctx.Jobs.UpsertTransferAsync(t, CancellationToken.None).ConfigureAwait(false);
            await ctx.LogAsync(job, Severity.Warning, $"Waiting for device: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            if (firstTime) await notify.UsbMissingAsync(job, dest.Name, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var (transient, category) = ErrorClassifier.Classify(ex);
            t.ErrorMessage = ex.Message;
            if (transient && t.Attempt < plan.Retry.MaxAttempts)
            {
                t.Status = TransferStatus.WaitingForRetry;
                t.NextAttemptUtc = ctx.Clock.UtcNow + plan.Retry.DelayForAttempt(t.Attempt);
                await ctx.LogAsync(job, Severity.Warning, $"Transfer to {dest.Name} failed (attempt {t.Attempt}/{plan.Retry.MaxAttempts}), retrying at {t.NextAttemptUtc:u}: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                t.Status = TransferStatus.Failed;
                t.FinishedUtc = ctx.Clock.UtcNow;
                await ctx.LogAsync(job, Severity.Error, $"Transfer to {dest.Name} failed permanently ({category}): {ex.Message}", CancellationToken.None).ConfigureAwait(false);
                await notify.TransferFailedAsync(job, dest, ex.Message, category == "CloudAuth").ConfigureAwait(false);
            }
            await ctx.Jobs.UpsertTransferAsync(t, CancellationToken.None).ConfigureAwait(false);
        }
        finally { ctx.Limits.Transfers.Exit(); }
    }

    public async Task<TransferState> EvaluateAsync(BackupJob job, BackupPlan? plan, CancellationToken ct)
    {
        var transfers = await ctx.Jobs.GetTransfersAsync(job.Id, ct).ConfigureAwait(false);
        var required = transfers.Where(t => t.Role == DestinationRole.Required).ToList();
        var allRequired = required.All(IsSucceeded) && (required.Count > 0 || transfers.Any(IsSucceeded));
        var all = transfers.All(t => IsSucceeded(t) || t.Status == TransferStatus.Skipped) && transfers.Any(IsSucceeded);
        var any = transfers.Any(IsSucceeded);
        var terminal = transfers.All(IsTerminal);
        var names = new List<string>();
        foreach (var t in transfers.Where(t => !IsSucceeded(t)))
        {
            var d = await ctx.Destinations.GetAsync(t.DestinationId, ct).ConfigureAwait(false);
            names.Add($"{d?.Name ?? t.DestinationId.ToString()}: {t.Status}{(t.ErrorMessage is null ? "" : " – " + t.ErrorMessage)}");
        }
        return new TransferState(allRequired, all, any, terminal, names.Count == 0 ? "All destinations verified." : string.Join("; ", names));
    }
}
